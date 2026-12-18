using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.ModLoader;

namespace LocalBossSim.Core
{
	public enum ServerFightState : byte
	{
		Pending = 0,
		Active = 1,
		Dying = 2,
		Ended = 3,
	}

	public sealed class ServerParticipant
	{
		public int Player;
		public uint JoinedTick;
		public bool HasPosition;
		public Vector2 LastPosition;
		public readonly Dictionary<int, (int life, int lifeMax, uint tick)> PoolLife = new();
		public bool HasLootPlace;
		public Rectangle LootPlace;
		public int LootPlaceType;
	}

	public sealed class ServerPool
	{
		public int Key;
		public ServerLedger Ledger;
		public bool Dirty = true;
	}

	public sealed class ServerFight
	{
		public int Id;
		public int RootIndex;
		public NPC RootObj;
		public int RootType;
		public readonly List<int> Satellites = new();
		public readonly List<NPC> SatelliteObjs = new();
		public ServerFightState State;
		public uint CreatedTick;
		public uint DyingSince;
		public uint NoParticipantsSince;
		public uint LastBossesReport;
		public readonly Dictionary<int, ServerPool> Pools = new();
		public ServerPool RootPool;
		public readonly Dictionary<int, ServerParticipant> Participants = new();
		public Vector2 LastPosition;
		public bool Dirty;
		public bool AnnounceWindow;
		public readonly float[] AiSnapshot = new float[NPC.maxAI];
		public readonly float[] LocalAiSnapshot = new float[NPC.maxAI];
		public readonly Dictionary<NPC, ModState> SpawnModStates = new();
		internal readonly List<PublishedStatic> PublishedStatics = new();
		public int PeakParticipants;
		public int Summoner = -1;
		public int SpawnAnchor = -1;
		public Vector2 SpawnAnchorOffset;
		public bool RootFlaggedBoss;
		public bool SatellitesChanged;
		public bool LeftAfterPlaying;
		public bool VictoryPending;
		public bool SummonedForPlayer;
		public uint VictoryTick;
		public int VictoryPlayer;
		public Vector2 VictoryPosition;
		public RootDeathState VictoryRootState;

		public bool Live => State == ServerFightState.Active || State == ServerFightState.Dying;

		public ServerLedger Ledger => RootPool.Ledger;

		public bool AllPoolsDepleted => Pools.Values.All(p => p.Ledger.Depleted);
	}

	public static class ServerSim
	{
		private const int InstantDespawnTicks = 60;

		private static readonly Dictionary<int, ServerFight> Fights = new();
		private static readonly ServerFight[] ByIndex = new ServerFight[Main.maxNPCs + 1];
		private static readonly InstantDespawnTracker InstantDespawns = new();
		private static readonly List<List<int>> SpawnScopes = new();
		private static int spawnDepth;
		private static int nextFightId;
		private static int allowSyncDepth;
		private static uint reservationUntil;

		public static ServerFight Finalizing { get; private set; }

		public static bool SyncAllowed => allowSyncDepth > 0;

		public static bool ReservationActive => Fights.Count > 0 || (reservationUntil != 0 && Main.GameUpdateCount < reservationUntil);

		public static void Reset()
		{
			Fights.Clear();
			Array.Clear(ByIndex);
			InstantDespawns.Clear();
			LocalSlots.Reset();
			spawnDepth = 0;
			nextFightId = 0;
			allowSyncDepth = 0;
			reservationUntil = 0;
			Finalizing = null;
			PendingDisconnects.Clear();
		}

		public static bool IsProxy(NPC npc) => npc != null && (uint)npc.whoAmI < (uint)Main.maxNPCs && ReferenceEquals(Main.npc[npc.whoAmI], npc) && TryGetByIndex(npc.whoAmI, out _);

		public static bool IsNewProxy(NPC npc) => IsProxy(npc) && ByIndex[npc.whoAmI].State == ServerFightState.Pending;

		public static bool AnyRoot(Func<NPC, bool> match)
		{
			foreach (var fight in Fights.Values) {
				if (fight.State != ServerFightState.Ended && fight.RootObj.active && ReferenceEquals(Main.npc[fight.RootIndex], fight.RootObj) && match(fight.RootObj))
					return true;
			}
			return false;
		}

		public static bool TryGetByIndex(int index, out ServerFight fight)
		{
			fight = (uint)index < (uint)Main.maxNPCs ? ByIndex[index] : null;
			if (fight == null || fight.State == ServerFightState.Ended)
				return false;

			NPC npc = Main.npc[index];
			if (index == fight.RootIndex)
				return ReferenceEquals(npc, fight.RootObj);

			return fight.SatelliteObjs.Contains(npc);
		}

		private struct SyncPermit : IDisposable
		{
			public static SyncPermit Open()
			{
				allowSyncDepth++;
				return default;
			}

			public void Dispose() => allowSyncDepth--;
		}

		public static int OnNewNPC(On_NPC.orig_NewNPC orig, IEntitySource source, int x, int y, int type, int start, float ai0, float ai1, float ai2, float ai3, int target)
		{
			int level = spawnDepth;
			while (SpawnScopes.Count <= level)
				SpawnScopes.Add(new List<int>());

			List<int> children = SpawnScopes[level];
			children.Clear();

			int index;
			spawnDepth++;
			try {
				index = orig(source, x, y, type, start, ai0, ai1, ai2, ai3, target);
			}
			finally {
				spawnDepth--;
			}

			if ((uint)index >= (uint)Main.maxNPCs)
				return index;

			if (level > 0)
				SpawnScopes[level - 1].Add(index);

			NPC npc = Main.npc[index];
			if (ShouldBecomeRoot(npc, source)) {
				CreateFight(index, npc, children, source, new Vector2(x, y - npc.height / 2f));
			}

			return index;
		}

		private static bool ShouldBecomeRoot(NPC npc, IEntitySource source)
		{
			return npc.active && SimRules.IsRootCandidate(npc, source) && !TryGetByIndex(npc.whoAmI, out _) && !InstantDespawns.IsFallback(npc.type);
		}

		private static void PublishSlots(ServerFight fight)
		{
			if (ReferenceEquals(Main.npc[fight.RootIndex], fight.RootObj) && fight.RootObj.active)
				SlotStatics.Publish(fight, fight.RootObj);
			for (int i = 0; i < fight.Satellites.Count; i++) {
				NPC satellite = fight.SatelliteObjs[i];
				if (ReferenceEquals(Main.npc[fight.Satellites[i]], satellite) && satellite.active)
					SlotStatics.Publish(fight, satellite);
			}
		}

		private static int SummonerOf(IEntitySource source, NPC npc)
		{
			Player player = source switch {
				EntitySource_BossSpawn { Target: Player p } => p,
				EntitySource_Parent { Entity: Player p } => p,
				_ => null,
			};
			if (player != null && player.active)
				return player.whoAmI;

			if (npc.target >= 0 && npc.target < Main.maxPlayers && Main.player[npc.target].active)
				return npc.target;

			int closest = Player.FindClosest(npc.position, npc.width, npc.height);
			return closest >= 0 && closest < Main.maxPlayers && Main.player[closest].active ? closest : -1;
		}

		internal const float SpawnAnchorRange = 2000f;

		internal static void FindSpawnAnchor(ServerFight fight, NPC npc, Vector2 created)
		{
			if (Vector2.Distance(npc.Center, created) <= 2f || (uint)npc.target >= (uint)Main.maxPlayers || !Main.player[npc.target].active)
				return;

			Vector2 offset = npc.Center - Main.player[npc.target].Center;
			if (offset.Length() > SpawnAnchorRange)
				return;

			fight.SpawnAnchor = npc.target;
			fight.SpawnAnchorOffset = offset;
		}

		private static void CreateFight(int index, NPC npc, List<int> children, IEntitySource source, Vector2 created)
		{
			var fight = new ServerFight {
				Id = ++nextFightId,
				RootIndex = index,
				RootObj = npc,
				RootType = npc.type,
				State = ServerFightState.Pending,
				CreatedTick = Main.GameUpdateCount,
				LastPosition = npc.Center,
				AnnounceWindow = true,
				Summoner = SummonerOf(source, npc),
				SummonedForPlayer = source is EntitySource_BossSpawn { Target: Player } or EntitySource_ItemUse { Entity: Player } or EntitySource_Parent { Entity: Player },
			};
			fight.RootPool = new ServerPool { Key = PoolKeys.Root, Ledger = new ServerLedger(npc.lifeMax) };
			fight.Pools[PoolKeys.Root] = fight.RootPool;

			if (!ReservationActive)
				LocalSlots.Set(LocalSlots.Compute(SimSettings.ReservedSlotStart));

			foreach (int child in children) {
				if ((uint)child >= (uint)Main.maxNPCs || child == index || !Main.npc[child].active || TryGetByIndex(child, out _))
					continue;

				fight.Satellites.Add(child);
				fight.SatelliteObjs.Add(Main.npc[child]);
				ByIndex[child] = fight;
			}

			ByIndex[index] = fight;
			Fights[fight.Id] = fight;
			FindSpawnAnchor(fight, npc, created);
			SendFightStart(fight, -1);

			PublishSlots(fight);
		}

		public static void PostUpdate()
		{
			ApplyDisconnects();
			if (Fights.Count == 0)
				return;

			MergeLifeLinkedRoots();

			uint now = Main.GameUpdateCount;
			const uint victoryTimeout = SimSettings.VictoryTimeoutSeconds * 60;

			foreach (var fight in Fights.Values.ToList()) {
				if (fight.State == ServerFightState.Ended)
					continue;

				if (fight.VictoryPending) {
					TryFinishVictory(fight);
					continue;
				}

				if (!ReferenceEquals(Main.npc[fight.RootIndex], fight.RootObj) || !fight.RootObj.active || fight.RootObj.type != fight.RootType) {
					End(fight, EndReason.External);
					continue;
				}

				PublishSlots(fight);

				if (fight.State == ServerFightState.Pending) {
					if (!WaitsForSummoningItem(fight, now))
						MakeReady(fight, now);
					continue;
				}

				PruneParticipants(fight);

				if (fight.Participants.Count == 0) {
					if (fight.NoParticipantsSince == 0)
						fight.NoParticipantsSince = now;
					else if (now - fight.NoParticipantsSince > (uint)(AbandonGraceSeconds(fight) * 60)) {
						End(fight, EndReason.Abandoned);
						continue;
					}
				}
				else {
					fight.NoParticipantsSince = 0;
				}

				if (fight.Dirty) {
					SendPoolUpdates(fight);
					fight.Dirty = false;
				}

				UpdateDepletion(fight, now);

				if (fight.State == ServerFightState.Dying) {
					uint since = Math.Max(fight.DyingSince, fight.LastBossesReport);
					if (now - since > victoryTimeout) {
						Finalize(fight, EndReason.VictoryTimeout, fight.LastPosition, -1);
						continue;
					}
				}

				fight.RootObj.life = (int)Math.Max(1, fight.Ledger.Remaining);

				if ((now + (uint)fight.Id) % 60 == 0)
					SendStatus(fight);
			}
		}

		private static void MergeLifeLinkedRoots()
		{
			for (int pass = 0; pass < 8; pass++) {
				ServerFight part = null;
				ServerFight owner = null;
				foreach (var fight in Fights.Values) {
					if (fight.State != ServerFightState.Pending)
						continue;

					int link = fight.RootObj.realLife;
					if (link < 0 || link == fight.RootIndex || link >= Main.maxNPCs || !TryGetByIndex(link, out var other) || other == fight || other.State != ServerFightState.Pending)
						continue;

					part = fight;
					owner = other;
					break;
				}

				if (part == null)
					return;

				MergeInto(part, owner);
			}
		}

		private static void MergeInto(ServerFight part, ServerFight owner)
		{
			var moved = new List<(int index, NPC obj)> { (part.RootIndex, part.RootObj) };
			for (int i = 0; i < part.Satellites.Count; i++)
				moved.Add((part.Satellites[i], part.SatelliteObjs[i]));

			part.State = ServerFightState.Ended;
			SendEnded(part, EndReason.Merged);
			SlotStatics.MoveTo(part, owner);
			Unregister(part);

			foreach (var (index, obj) in moved) {
				if (!ReferenceEquals(Main.npc[index], obj) || !obj.active || owner.SatelliteObjs.Contains(obj))
					continue;

				owner.Satellites.Add(index);
				owner.SatelliteObjs.Add(obj);
				ByIndex[index] = owner;
			}
			owner.SatellitesChanged = true;
		}

		private const uint MaxSummonSettleTicks = 15;

		private static bool WaitsForSummoningItem(ServerFight fight, uint now)
		{
			if (!fight.SummonedForPlayer || (uint)fight.Summoner >= Main.maxPlayers || now - fight.CreatedTick >= MaxSummonSettleTicks)
				return false;

			Player player = Main.player[fight.Summoner];
			return player.active && player.itemAnimation > 0 && player.ItemTimeIsZero;
		}

		private static int AbandonGraceSeconds(ServerFight fight)
			=> fight.PeakParticipants == 0 ? SimSettings.UnjoinedAbandonGraceSeconds : SimSettings.AbandonGraceSeconds;

		internal static void UpdateDepletion(ServerFight fight, uint now)
		{
			bool depleted = fight.AllPoolsDepleted;
			if (fight.State == ServerFightState.Active && depleted) {
				fight.State = ServerFightState.Dying;
				fight.DyingSince = now;
			}
			else if (fight.State == ServerFightState.Dying && !depleted) {
				fight.State = ServerFightState.Active;
			}
		}

		private static void CompleteSpawnTick(ServerFight fight)
		{
			try {
				NPCLoader.PostAI(fight.RootObj);
				for (int i = 0; i < fight.Satellites.Count; i++) {
					if (ReferenceEquals(Main.npc[fight.Satellites[i]], fight.SatelliteObjs[i]))
						NPCLoader.PostAI(fight.SatelliteObjs[i]);
				}
			}
			catch (Exception) {
			}
		}

		private static void CaptureSpawnModStates(ServerFight fight)
		{
			fight.SpawnModStates.Clear();
			try {
				fight.SpawnModStates[fight.RootObj] = ModState.Capture(fight.RootObj);
				for (int i = 0; i < fight.Satellites.Count; i++) {
					if (ReferenceEquals(Main.npc[fight.Satellites[i]], fight.SatelliteObjs[i]))
						fight.SpawnModStates[fight.SatelliteObjs[i]] = ModState.Capture(fight.SatelliteObjs[i]);
				}
			}
			catch (Exception) {
			}
		}

		public static void ForEachGuarded(Action<NPC> add)
		{
			foreach (var fight in Fights.Values) {
				if (fight.State == ServerFightState.Ended)
					continue;

				if (ReferenceEquals(Main.npc[fight.RootIndex], fight.RootObj) && fight.RootObj.active)
					add(fight.RootObj);
				for (int i = 0; i < fight.Satellites.Count; i++) {
					NPC satellite = fight.SatelliteObjs[i];
					if (ReferenceEquals(Main.npc[fight.Satellites[i]], satellite) && satellite.active)
						add(satellite);
				}
			}
		}

		private static void RestoreSpawnModStates(ServerFight fight)
		{
			foreach (var (npc, state) in fight.SpawnModStates) {
				if (!npc.active || !(ReferenceEquals(npc, fight.RootObj) || fight.SatelliteObjs.Contains(npc)))
					continue;

				try {
					state.RestoreTo(npc);
				}
				catch (Exception) {
				}
			}
		}

		private static void RestoreRootAi(ServerFight fight)
		{
			NPC npc = fight.RootObj;
			if (fight.State == ServerFightState.Pending || !ReferenceEquals(Main.npc[fight.RootIndex], npc))
				return;

			Array.Copy(fight.AiSnapshot, npc.ai, NPC.maxAI);
			Array.Copy(fight.LocalAiSnapshot, npc.localAI, NPC.maxAI);
		}

		private static void MakeReady(ServerFight fight, uint now)
		{
			if (fight.SatellitesChanged) {
				fight.SatellitesChanged = false;
				SendFightStart(fight, -1);
			}
			fight.Ledger.SetLifeMax(fight.RootObj.lifeMax);
			fight.RootObj.life = fight.RootObj.lifeMax;
			CompleteSpawnTick(fight);
			CaptureSpawnModStates(fight);
			SendProxySync(fight, -1);
			SendFightReady(fight, -1);

			fight.AnnounceWindow = false;
			fight.State = ServerFightState.Active;
			fight.NoParticipantsSince = now;
			Array.Copy(fight.RootObj.ai, fight.AiSnapshot, NPC.maxAI);
			Array.Copy(fight.RootObj.localAI, fight.LocalAiSnapshot, NPC.maxAI);
		}

		private static void PruneParticipants(ServerFight fight)
		{
			if (fight.Participants.Count == 0)
				return;

			List<int> gone = null;
			foreach (int player in fight.Participants.Keys) {
				if (!Main.player[player].active)
					(gone ??= new List<int>()).Add(player);
			}

			if (gone == null)
				return;

			foreach (int player in gone)
				RemoveParticipant(fight, player);
		}

		public static void OnJoin(int player, int fightId)
		{
			if (!Fights.TryGetValue(fightId, out var fight) || !fight.Live)
				return;

			fight.Participants[player] = new ServerParticipant { Player = player, JoinedTick = Main.GameUpdateCount };
			foreach (var pool in fight.Pools.Values) {
				if (TryGetReportedLife(fight, pool.Key, player, out int reported))
					pool.Ledger.ResetAccount(player, reported);
				else
					pool.Ledger.ResetAccount(player);
				pool.Dirty = true;
			}
			fight.Dirty = true;
			fight.PeakParticipants = Math.Max(fight.PeakParticipants, fight.Participants.Count);
		}

		private static bool TryGetReportedLife(ServerFight fight, int key, int except, out int life)
		{
			life = int.MaxValue;
			if (!fight.Pools.TryGetValue(key, out var pool))
				return false;

			uint now = Main.GameUpdateCount;
			foreach (var participant in fight.Participants.Values) {
				if (participant.Player == except || !participant.PoolLife.TryGetValue(key, out var report) || now - report.tick > 120)
					continue;

				long units = PoolUnits.LifeInUnits(report.life, report.lifeMax, pool.Ledger.LifeMax);
				life = (int)Math.Min(life, Math.Clamp(units, 0, int.MaxValue));
			}
			return life != int.MaxValue;
		}

		public static void OnLeave(int player, int fightId, LeaveReason reason)
		{
			if (!Fights.TryGetValue(fightId, out var fight))
				return;

			if (fight.Participants.TryGetValue(player, out var participant)
				&& (reason != LeaveReason.LocalDespawn || Main.GameUpdateCount - participant.JoinedTick > InstantDespawnTicks))
				fight.LeftAfterPlaying = true;

			RemoveParticipant(fight, player);
			if (reason != LeaveReason.LocalDespawn || fight.Participants.Count > 0 || !fight.Live)
				return;
			End(fight, EndReason.Despawned);
			NoteDespawn(fight);
		}

		private static void NoteDespawn(ServerFight fight)
		{
			bool instant = fight.PeakParticipants > 0 && !fight.LeftAfterPlaying && fight.Pools.Values.All(p => p.Ledger.TotalDamage == 0);
			InstantDespawns.OnFightEnded(fight.RootType, instant);
		}

		private static readonly ConcurrentQueue<int> PendingDisconnects = new();

		public static void OnPlayerDisconnect(int player) => PendingDisconnects.Enqueue(player);

		private static void ApplyDisconnects()
		{
			while (PendingDisconnects.TryDequeue(out int player)) {
				foreach (var fight in Fights.Values)
					RemoveParticipant(fight, player);
			}
		}

		private static void RemoveParticipant(ServerFight fight, int player)
		{
			if (!fight.Participants.Remove(player))
				return;

			foreach (var pool in fight.Pools.Values)
				pool.Ledger.RemoveAccount(player);
		}

		public static void OnPoolAnnounce(int player, int fightId, int key, int lifeMax)
		{
			if (!Fights.TryGetValue(fightId, out var fight) || !fight.Live || !fight.Participants.ContainsKey(player))
				return;

			int type = PoolKeys.TypeOf(key);
			if (key == PoolKeys.Root || lifeMax <= 0 || type <= 0 || type >= NPCLoader.NPCCount)
				return;

			if (fight.Pools.TryGetValue(key, out var pool)) {
				if (!pool.Ledger.HasAccount(player))
					pool.Ledger.ResetAccount(player);
				return;
			}

			if (fight.Pools.Count >= PoolKeys.MaxPoolsPerFight)
				return;

			pool = new ServerPool { Key = key, Ledger = new ServerLedger(lifeMax) };
			foreach (int participant in fight.Participants.Keys)
				pool.Ledger.ResetAccount(participant);
			fight.Pools[key] = pool;
			fight.Dirty = true;
		}

		public static void OnDamageReport(int player, int fightId, PoolReport[] reports)
		{
			if (!Fights.TryGetValue(fightId, out var fight) || !fight.Live)
				return;

			foreach (var report in reports) {
				if (!fight.Pools.TryGetValue(report.Key, out var pool) || pool.Ledger.ApplyReport(player, report.Seq, report.Amount) != LedgerResult.Applied)
					continue;

				pool.Dirty = true;
				fight.Dirty = true;
				fight.RootObj.PlayerInteraction(player);
			}
		}

		public static void OnLocalVictory(int player, int fightId, Vector2 position, RootDeathState rootState)
		{
			if (!Fights.TryGetValue(fightId, out var fight) || !fight.Live || !fight.Participants.ContainsKey(player) || fight.VictoryPending)
				return;

			fight.VictoryPending = true;
			fight.VictoryTick = Main.GameUpdateCount;
			fight.VictoryPlayer = player;
			fight.VictoryPosition = position;
			fight.VictoryRootState = rootState;
			TryFinishVictory(fight);
		}

		private const uint VictoryPlaceWaitTicks = 120;

		private static void TryFinishVictory(ServerFight fight)
		{
			bool allPlaces = fight.Participants.Values.All(p => p.HasLootPlace);
			bool timedOut = Main.GameUpdateCount - fight.VictoryTick >= VictoryPlaceWaitTicks;
			if (!allPlaces && !timedOut)
				return;

			Finalize(fight, EndReason.Victory, fight.VictoryPosition, fight.VictoryPlayer, fight.VictoryRootState);
		}

		public static void OnLootPlace(int player, int fightId, int npcType, Rectangle place)
		{
			if (!Fights.TryGetValue(fightId, out var fight) || !fight.Live || !fight.Participants.TryGetValue(player, out var participant))
				return;

			participant.HasLootPlace = true;
			participant.LootPlace = place;
			participant.LootPlaceType = npcType;
			if (fight.VictoryPending)
				TryFinishVictory(fight);
		}

		public static void OnBossAction(int player, int fightId, int slot, StateChange[] changes)
		{
			if (!Fights.TryGetValue(fightId, out var fight) || !fight.Live || !fight.Participants.ContainsKey(player) || changes.Length == 0)
				return;

			NPC npc = null;
			bool root = slot == fight.RootIndex && ReferenceEquals(Main.npc[slot], fight.RootObj);
			if (root)
				npc = fight.RootObj;
			else {
				int index = fight.Satellites.IndexOf(slot);
				if (index >= 0 && ReferenceEquals(Main.npc[slot], fight.SatelliteObjs[index]))
					npc = fight.SatelliteObjs[index];
			}
			if (npc == null || !npc.active)
				return;

			ActionWatch.Apply(npc, changes);
			fight.SpawnModStates.TryGetValue(npc, out var reference);
			foreach (var change in changes) {
				if (change.Owner != null)
					reference?.ApplyToCopy(change);
				else if (root && (uint)change.Index < NPC.maxAI)
					(change.Field == "ai" ? fight.AiSnapshot : fight.LocalAiSnapshot)[change.Index] = (float)change.Value;
			}

			bool untouched = fight.Pools.Values.All(p => p.Ledger.TotalDamage == 0);
			StateChange[] sent = changes;
			if (untouched) {
				if (root) {
					Array.Copy(fight.AiSnapshot, npc.ai, NPC.maxAI);
					Array.Copy(fight.LocalAiSnapshot, npc.localAI, NPC.maxAI);
				}
				reference?.RestoreTo(npc);
				var state = new List<StateChange>();
				for (int i = 0; i < NPC.maxAI; i++)
					state.Add(new StateChange { Field = "ai", Index = i, Value = npc.ai[i] });
				for (int i = 0; i < NPC.maxAI; i++)
					state.Add(new StateChange { Field = "localAI", Index = i, Value = npc.localAI[i] });
				state.AddRange((reference ?? ModState.Capture(npc, arraysOnly: true)).ArrayElements());
				sent = state.ToArray();
			}

			foreach (int other in fight.Participants.Keys) {
				if (other == player && !untouched)
					continue;

				var packet = Net.Begin(PacketType.BossActionRelay);
				packet.Write(fight.Id);
				packet.Write((short)slot);
				StateChange.WriteAll(packet, sent);
				Net.Send(packet, other);
			}
		}

		public static void OnHeartbeat(int player, int fightId, Vector2 position, int bossesPresent, PoolLife[] pools, bool rootBoss)
		{
			if (!Fights.TryGetValue(fightId, out var fight) || !fight.Live || !fight.Participants.TryGetValue(player, out var participant))
				return;

			if (rootBoss && !fight.RootFlaggedBoss && !fight.RootObj.boss) {
				fight.RootFlaggedBoss = true;
				fight.RootObj.boss = true;
			}

			uint now = Main.GameUpdateCount;
			foreach (var report in pools)
				participant.PoolLife[report.Key] = (report.Life, report.LifeMax, now);

			participant.HasPosition = true;
			participant.LastPosition = position;
			if (bossesPresent > 0)
				fight.LastBossesReport = now;

			fight.LastPosition = position;
			fight.RootObj.Center = position;
			fight.RootObj.velocity = Vector2.Zero;
		}

		public static void OnRequestSync(int player)
		{
			foreach (var fight in Fights.Values) {
				if (fight.Live)
					SendFullSnapshot(fight, player);
			}
		}

		public static void OnRequestRefork(int player, int fightId)
		{
			if (Fights.TryGetValue(fightId, out var fight) && fight.Live)
				SendFullSnapshot(fight, player);
		}

		public static void OnRequestNpcSync(int player, int[] slots)
		{
			foreach (int slot in slots) {
				if ((uint)slot < (uint)Main.maxNPCs && !TryGetByIndex(slot, out _))
					NetMessage.SendData(MessageID.SyncNPC, player, -1, null, slot);
			}
		}

		public static void OnRequestTiles(int player, int fightId, (int x, int y)[] sections)
		{
			if (!Fights.TryGetValue(fightId, out var fight) || !fight.Live || !fight.Participants.TryGetValue(player, out var participant) || !Main.player[player].active)
				return;

			const float range = SimSettings.ParticipationRadius * 2f;
			foreach (var (x, y) in sections) {
				if (x < 0 || y < 0 || x >= Main.maxSectionsX || y >= Main.maxSectionsY || Netplay.Clients[player].TileSections[x, y])
					continue;

				var center = new Vector2((x * 200 + 100) * 16f, (y * 150 + 75) * 16f);
				bool near = center.WithinRange(Main.player[player].Center, range) || center.WithinRange(fight.RootObj.Center, range)
					|| (participant.HasPosition && center.WithinRange(participant.LastPosition, range));
				if (near)
					RemoteClient.CheckSection(player, center, 0);
			}
		}

		private static void SendFullSnapshot(ServerFight fight, int player)
		{
			RestoreSpawnModStates(fight);
			RestoreRootAi(fight);
			SendFightStart(fight, player);
			SendProxySync(fight, player);
			SendFightReady(fight, player);
		}

		private static void Finalize(ServerFight fight, EndReason reason, Vector2 position, int victor, RootDeathState rootState = default)
		{
			fight.State = ServerFightState.Ended;
			fight.VictoryPending = false;
			NPC npc = fight.RootObj;
			if (fight.Participants.TryGetValue(victor, out var winner) && winner.HasLootPlace) {
				if (winner.LootPlaceType == npc.type)
					npc.position = winner.LootPlace.TopLeft();
				else
					npc.Center = winner.LootPlace.Center.ToVector2();
			}
			else if (position != Vector2.Zero) {
				npc.Center = position;
			}

			RestoreSpawnModStates(fight);

			if (rootState.Valid)
				rootState.ApplyTo(npc);

			if (SimRules.IsCountedAsBossOnly(npc))
				npc.boss = true;
			InstantDespawns.OnFightEnded(fight.RootType, instantDespawn: false);

			Finalizing = fight;
			try {
				npc.NPCLoot();
			}
			catch (Exception) {
			}
			finally {
				Finalizing = null;
			}

			SendEnded(fight, reason);
			DeactivateProxies(fight);
			Unregister(fight);
		}

		private static void End(ServerFight fight, EndReason reason)
		{
			fight.State = ServerFightState.Ended;
			SendEnded(fight, reason);
			DeactivateProxies(fight);
			Unregister(fight);
		}

		private static void DeactivateProxies(ServerFight fight)
		{
			SlotStatics.Withdraw(fight);
			using (SyncPermit.Open()) {
				Deactivate(fight.RootIndex, fight.RootObj);
				for (int i = 0; i < fight.Satellites.Count; i++)
					Deactivate(fight.Satellites[i], fight.SatelliteObjs[i]);
			}

			static void Deactivate(int index, NPC obj)
			{
				if (!ReferenceEquals(Main.npc[index], obj))
					return;

				obj.life = 0;
				obj.active = false;
				NetMessage.SendData(MessageID.SyncNPC, -1, -1, null, index);
			}
		}

		private static void Unregister(ServerFight fight)
		{
			Fights.Remove(fight.Id);
			for (int i = 0; i < ByIndex.Length; i++) {
				if (ReferenceEquals(ByIndex[i], fight))
					ByIndex[i] = null;
			}

			if (Fights.Count == 0) {
				const int graceTicks = (SimSettings.EndCleanupGraceSeconds + 2) * 60;
				reservationUntil = Main.GameUpdateCount + (uint)graceTicks;
			}
		}

		public static bool TryDropInstancedPerParticipant(NPC npc, int itemId, int stack, bool interactionRequired)
		{
			var fight = Finalizing;
			if (fight == null || !ReferenceEquals(npc, fight.RootObj))
				return false;

			if (itemId <= 0 || itemId >= ItemLoader.ItemCount)
				return true;

			for (int i = 0; i < Main.maxPlayers; i++) {
				Player player = Main.player[i];
				if (!player.active || (interactionRequired && !npc.playerInteraction[i]))
					continue;

				fight.Participants.TryGetValue(i, out var participant);
				Rectangle area;
				if (participant != null && participant.HasLootPlace) {
					area = participant.LootPlace;
					if (participant.LootPlaceType == npc.type)
						area = new Rectangle(area.X, area.Y, npc.width, npc.height);
				}
				else {
					Vector2 at = participant != null && participant.HasPosition ? participant.LastPosition : player.Center;
					area = new Rectangle((int)at.X - npc.width / 2, (int)at.Y - npc.height / 2, npc.width, npc.height);
				}
				int item = Item.NewItem(new EntitySource_Loot(npc), area.X, area.Y, area.Width, area.Height, itemId, stack, noBroadcast: true, pfix: -1);
				Main.timeItemSlotCannotBeReusedFor[item] = 54000;
				NetMessage.SendData(MessageID.InstancedItem, i, -1, null, item);
				Main.item[item].active = false;
			}

			npc.value = 0f;
			return true;
		}

		private static void SendFightStart(ServerFight fight, int toClient)
		{
			var packet = Net.Begin(PacketType.FightStart);
			packet.Write(fight.Id);
			packet.Write((short)fight.RootIndex);
			packet.Write(fight.RootType);
			packet.Write(fight.Ledger.LifeMax);
			packet.Write((byte)Math.Clamp(fight.RootObj.statsAreScaledForThisManyPlayers, 1, 255));
			packet.Write(fight.RootObj.strengthMultiplier);
			packet.Write((byte)(fight.Summoner >= 0 ? fight.Summoner : 255));
			int count = Math.Min(fight.Satellites.Count, 255);
			packet.Write((byte)count);
			for (int i = 0; i < count; i++)
				packet.Write((short)fight.Satellites[i]);
			packet.Write((short)LocalSlots.Start);
			packet.Write((byte)(fight.SpawnAnchor >= 0 ? fight.SpawnAnchor : 255));
			packet.Write(fight.SpawnAnchorOffset.X);
			packet.Write(fight.SpawnAnchorOffset.Y);
			Net.Send(packet, toClient);
		}

		private static void SendProxySync(ServerFight fight, int toClient)
		{
			using (SyncPermit.Open()) {
				NetMessage.SendData(MessageID.SyncNPC, toClient, -1, null, fight.RootIndex);
				foreach (int satellite in fight.Satellites) {
					if (toClient >= 0) {
						NetMessage.SendData(MessageID.SyncNPC, toClient, -1, null, satellite);
						continue;
					}
					for (int c = 0; c < Main.maxPlayers; c++) {
						if (Netplay.Clients[c].IsConnected())
							NetMessage.SendData(MessageID.SyncNPC, c, -1, null, satellite);
					}
				}
			}
		}

		private static void SendFightReady(ServerFight fight, int toClient)
		{
			var packet = Net.Begin(PacketType.FightReady);
			packet.Write(fight.Id);
			Net.Send(packet, toClient);
		}

		private static void SendPoolUpdates(ServerFight fight)
		{
			var pools = fight.Pools.Values.Where(p => p.Dirty).ToList();
			foreach (var pool in pools)
				pool.Dirty = false;

			foreach (int player in fight.Participants.Keys) {
				for (int start = 0; start < pools.Count; start += Net.MaxBatch) {
					int count = Math.Min(Net.MaxBatch, pools.Count - start);
					var packet = Net.Begin(PacketType.PoolUpdate);
					packet.Write(fight.Id);
					packet.Write((byte)count);
					for (int i = start; i < start + count; i++) {
						var pool = pools[i];
						packet.Write(pool.Key);
						packet.Write(pool.Ledger.TotalDamage);
						packet.Write(pool.Ledger.LifeMax);
						packet.Write(pool.Ledger.AckFor(player));
					}
					Net.Send(packet, player);
				}
			}
		}

		private static void SendEnded(ServerFight fight, EndReason reason)
		{
			var packet = Net.Begin(PacketType.FightEnded);
			packet.Write(fight.Id);
			packet.Write((byte)reason);
			Net.Send(packet);
		}

		private static void SendStatus(ServerFight fight)
		{
			var packet = Net.Begin(PacketType.FightStatus);
			packet.Write(fight.Id);
			packet.Write((byte)fight.State);
			packet.Write(fight.LastPosition.X);
			packet.Write(fight.LastPosition.Y);
			packet.Write((byte)Math.Min(fight.Participants.Count, 255));
			Net.Send(packet);
		}
	}
}
