using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.ModLoader;

namespace LocalBossSim.Core
{
	public enum ClientFightState : byte
	{
		Pending = 0,
		Participant = 1,
		Dormant = 2,
		Left = 3,
		Ending = 4,
	}

	public enum GuardMode : byte
	{
		None = 0,
		Pending = 1,
		Dormant = 2,
	}

	public sealed class ClientPool
	{
		public int Key;
		public int Slot = -1;
		public int LifeMax;
		public bool Announced;
		public bool KnownToServer;
		public bool LifeDropped;
		public bool HooksRan;

		public readonly RemoteDamageTracker Remote = new();
		public readonly OutgoingDamage Outgoing = new();
		public long LastTotal;
		public long LastAck;
		public double LocalPerUnit = 1.0;
		public double OutCarry;
		public bool ApplyBacklog = true;
	}

	public struct WatchedLife
	{
		public ClientPool Pool;
		public NPC Owner;
		public int Life;
	}

	public readonly struct PoolWatch : IDisposable
	{
		internal readonly bool Entered;
		internal readonly NPC SubjectOwner;
		internal readonly int SubjectOwnerLife;
		internal readonly bool SubjectDeathSeen;
		internal readonly int SubjectDeathRuns;
		internal readonly List<WatchedLife> Lives;

		internal PoolWatch(NPC subjectOwner, List<WatchedLife> lives)
		{
			Entered = true;
			SubjectOwner = subjectOwner;
			SubjectOwnerLife = subjectOwner?.life ?? 0;
			var data = subjectOwner != null ? SimNPC.Of(subjectOwner) : null;
			SubjectDeathSeen = data?.DeathSeen ?? false;
			SubjectDeathRuns = data?.DeathRuns ?? 0;
			Lives = lives;
		}

		internal bool SubjectDied
		{
			get {
				if (SubjectOwner == null || SubjectOwnerLife <= 0)
					return false;

				var data = SimNPC.Of(SubjectOwner);
				bool deathSeen = data?.DeathSeen ?? false;
				int deathRuns = data?.DeathRuns ?? 0;
				return SubjectOwner.life <= 0 || !SubjectOwner.active || (deathSeen && !SubjectDeathSeen) || deathRuns != SubjectDeathRuns;
			}
		}

		public void Dispose()
		{
			if (Entered)
				ClientSim.EndWatch(this);
		}
	}

	public sealed class ClientFight
	{
		public int Id;
		public int RootIndex;
		public int RootType;
		public int LifeMax;
		public int[] Satellites = Array.Empty<int>();
		public ClientFightState State;
		public uint StateSince;
		public uint ForkTick;
		public uint LastReforkRequest;

		public int ScalePlayers = 1;

		public readonly Dictionary<int, ClientPool> Pools = new();
		public ClientPool RootPool = new() { Key = PoolKeys.Root };
		public readonly Dictionary<int, int> Ordinals = new();
		public readonly HashSet<int> StartPoolTypes = new();
		public readonly HashSet<int> ObjectiveTypes = new();
		public readonly HashSet<int> PendingObjectives = new();
		public readonly List<(int Slot, NPC Npc)> UnpooledParts = new();
		public readonly List<(int slot, SimNPC data)> PendingPromotion = new();
		public readonly HashSet<int> PendingSuccessors = new();
		public readonly List<int> PendingSatellites = new();

		public readonly OutcomeTracker Outcome = new();
		public Vector2 LastDeathPos;
		public int BossesAlive;
		public int BossesDying;
		public int FocusIndex = -1;
		public int BossSignature;
		public bool BossesChanged;
		public uint BossesGoneSince;
		public uint EndingActivity;

		public bool VictoryReported;
		public bool EndedByServer;
		public RootDeathState RootDeath;
		public bool RootBossReported;

		public bool HasStatus;
		public Vector2 StatusPosition;
		public byte ServerState;
		public int ServerParticipants;

		public readonly HashSet<int> ConflictSlots = new();

		public bool CleanedUp;
		public readonly List<(short x, short y)> SectionQueue = new();

		public int QuickDespawns;

		public int ServerScalePlayers = 1;
		public float ServerStrength = 1f;

		public int Summoner = -1;

		public int SpawnAnchor = -1;
		public Vector2 SpawnAnchorOffset;

		public int StandIn = -1;
		public int StandInCandidate = -1;
	}

	public static class ClientSim
	{
		private const uint StructureWindowTicks = 60;

		private const uint SatellitePoolDelayTicks = 5;

		private const uint QuickDespawnTicks = 900;

		private const int MaxQuickDespawns = 3;

		private const float SegmentedPartShare = 0.05f;

		private const int StuckDyingTicks = SimSettings.VictoryTimeoutSeconds * 60;

		private const int MaxDyingTicks = 5 * 60 * 60;

		private const uint SectionRetryTicks = 120;

		private static readonly Dictionary<int, uint> RequestedSections = new();

		private static int watchDepth;
		private static readonly Stack<List<WatchedLife>> WatchLists = new();

		public static int AllocFight;

		public static int ProjAllocFight;

		private static bool probing;

		private static readonly Dictionary<int, ClientFight> Fights = new();
		private static readonly GuardMode[] Guard = new GuardMode[Main.maxNPCs + 1];
		private static readonly int[] GuardFight = new int[Main.maxNPCs + 1];

		public static IEnumerable<ClientFight> AllFights => Fights.Values;

		private static Vector2 HiddenPosition => new(Main.leftWorld + 320f, Main.topWorld + 320f);

		public static void Reset()
		{
			Fights.Clear();
			Array.Clear(Guard);
			Array.Clear(GuardFight);
			AllocFight = 0;
			ProjAllocFight = 0;
			RequestedSections.Clear();
			watchDepth = 0;
			SimContext.StandInPlayer = -1;
			PacketShield.Reset();
			DeferredWriteGuard.Reset();
			ActionWatch.Reset();
		}

		public static bool TryGet(int fightId, out ClientFight fight) => Fights.TryGetValue(fightId, out fight);

		public static bool HasLiveSimulation {
			get {
				foreach (var fight in Fights.Values) {
					if (fight.State == ClientFightState.Participant || fight.State == ClientFightState.Ending)
						return true;
				}
				return false;
			}
		}

		private const uint SatelliteGuardDelayTicks = 60;

		public static void ForEachGuarded(Action<NPC> add)
		{
			foreach (var fight in Fights.Values) {
				NPC prepared = Main.npc[fight.RootIndex];
				if (fight.State == ClientFightState.Pending && prepared.active && prepared.type == fight.RootType)
					add(prepared);
			}

			if (!HasLiveSimulation)
				return;

			uint now = Main.GameUpdateCount;
			for (int i = 0; i < Main.maxNPCs; i++) {
				NPC npc = Main.npc[i];
				if (!npc.active || Guard[i] != GuardMode.None || !TryGetLiveSim(npc, out var data, out var fight))
					continue;
				if (fight.State != ClientFightState.Participant && fight.State != ClientFightState.Ending)
					continue;

				if (data.Role == SimRole.Root || data.PoolKey != 0 || (data.Role == SimRole.Satellite && now - fight.ForkTick >= SatelliteGuardDelayTicks))
					add(npc);
			}
		}

		public static void CollectUnstarted(List<NPC> into)
		{
			foreach (var fight in Fights.Values) {
				if (fight.State != ClientFightState.Pending && fight.State != ClientFightState.Participant)
					continue;

				ConsiderUnstarted(fight, fight.RootIndex, into);
				foreach (int satellite in fight.Satellites)
					ConsiderUnstarted(fight, satellite, into);
			}
		}

		private static void ConsiderUnstarted(ClientFight fight, int slot, List<NPC> into)
		{
			if ((uint)slot >= (uint)Main.maxNPCs)
				return;

			NPC npc = Main.npc[slot];
			if (!npc.active)
				return;

			bool placeholder = Guard[slot] == GuardMode.Pending && GuardFight[slot] == fight.Id;
			var data = SimNPC.Of(npc);
			bool notUpdated = data != null && data.FightId == fight.Id && data.Role != SimRole.Dormant && !data.Updated;
			if (placeholder || notUpdated)
				into.Add(npc);
		}

		public static GuardMode GuardOf(int index) => (uint)index < (uint)Main.maxNPCs ? Guard[index] : GuardMode.None;

		public static bool TryGetSim(NPC npc, out SimNPC data, out ClientFight fight)
		{
			fight = null;
			data = null;
			if (npc == null || !npc.active)
				return false;

			data = SimNPC.Of(npc);
			if (data == null || data.FightId == 0)
				return false;

			return Fights.TryGetValue(data.FightId, out fight);
		}

		public static bool TryGetLiveSim(NPC npc, out SimNPC data, out ClientFight fight)
			=> TryGetSim(npc, out data, out fight) && data.Role != SimRole.Dormant;

		public static bool TryGetSimEntity(NPC npc, out SimNPC data, out ClientFight fight)
		{
			fight = null;
			data = SimNPC.Of(npc);
			return data != null && data.FightId != 0 && data.Role != SimRole.Dormant && Fights.TryGetValue(data.FightId, out fight);
		}

		public static bool TryGetSimProjectile(Projectile projectile, out ClientFight fight)
		{
			fight = null;
			if (projectile == null || !projectile.active)
				return false;

			var data = SimProjectile.Of(projectile);
			return data != null && data.FightId != 0 && Fights.TryGetValue(data.FightId, out fight);
		}

		public static bool IsProtectedNpcSlot(int index)
		{
			if ((uint)index >= (uint)Main.maxNPCs)
				return false;

			if (Guard[index] != GuardMode.None)
				return true;

			NPC npc = Main.npc[index];
			return npc.active ? TryGetSim(npc, out _, out _) : TryGetSimEntity(npc, out _, out _);
		}

		public static int AttributeNewEntity(IEntitySource source, out bool explicitlyReal)
		{
			explicitlyReal = false;
			if (source is EntitySource_Parent parent && parent.Entity != null) {
				switch (parent.Entity) {
					case NPC npc:
						if (TryGetLiveSim(npc, out var npcData, out _))
							return npcData.FightId;
						break;
					case Projectile projectile:
						if (TryGetSimProjectile(projectile, out var projectileFight))
							return projectileFight.Id;
						explicitlyReal = true;
						break;
					case Player:
						explicitlyReal = true;
						break;
				}
			}

			if (!explicitlyReal && SimContext.InSim)
				return SimContext.CurrentFightId;

			return 0;
		}

		public static ClientPool PoolOf(ClientFight fight, NPC npc)
		{
			int owner = npc.realLife >= 0 ? npc.realLife : npc.whoAmI;
			if ((uint)owner >= (uint)Main.maxNPCs)
				return null;

			var data = SimNPC.Of(Main.npc[owner]);
			if (data == null || data.FightId != fight.Id)
				return null;

			if (data.Role == SimRole.Root)
				return owner == fight.RootIndex ? fight.RootPool : null;

			return data.PoolKey != PoolKeys.Root && fight.Pools.TryGetValue(data.PoolKey, out var pool) && pool.Slot == owner ? pool : null;
		}

		private static bool TryGetPoolOwner(ClientFight fight, ClientPool pool, out NPC npc)
		{
			npc = null;
			int slot = pool.Key == PoolKeys.Root ? fight.RootIndex : pool.Slot;
			if ((uint)slot >= (uint)Main.maxNPCs)
				return false;

			NPC candidate = Main.npc[slot];
			if (!TryGetLiveSim(candidate, out var data, out _) || data.FightId != fight.Id)
				return false;

			bool owns = pool.Key == PoolKeys.Root ? data.Role == SimRole.Root : data.PoolKey == pool.Key;
			if (!owns)
				return false;

			if (pool.Key != PoolKeys.Root && !SimRules.OwnsLife(candidate))
				return false;

			npc = candidate;
			return true;
		}

		public static void OnFightStart(int fightId, int rootIndex, int rootType, int lifeMax, int scalePlayers, float strength, int summoner, int[] satellites,
			int spawnAnchor, Vector2 spawnAnchorOffset)
		{
			if ((uint)rootIndex >= (uint)Main.maxNPCs)
				return;

			if (Fights.TryGetValue(fightId, out var fight)) {
				HardCleanup(fight);
				ClearGuards(fight.Id);
			}
			else {
				fight = new ClientFight { Id = fightId };
				Fights[fightId] = fight;
			}

			fight.RootIndex = rootIndex;
			fight.RootType = rootType;
			fight.LifeMax = lifeMax;
			fight.ServerScalePlayers = Math.Max(1, scalePlayers);
			fight.ServerStrength = strength;
			fight.Summoner = summoner;
			fight.SpawnAnchor = spawnAnchor;
			fight.SpawnAnchorOffset = spawnAnchorOffset;
			fight.Satellites = satellites;
			fight.State = ClientFightState.Pending;
			fight.StateSince = Main.GameUpdateCount;
			fight.VictoryReported = false;
			fight.EndedByServer = false;
			fight.CleanedUp = false;

			PrepareRootSlot(fight);
			foreach (int satellite in satellites)
				PrepareSlot(satellite, fightId);
		}

		private static void PrepareRootSlot(ClientFight fight)
		{
			int index = fight.RootIndex;
			Guard[index] = GuardMode.Pending;
			GuardFight[index] = fight.Id;

			NPC npc = Main.npc[index];

			if (fight.RootType <= NPCID.None || fight.RootType >= Terraria.ModLoader.NPCLoader.NPCCount) {
				npc.active = false;
				return;
			}

			npc.active = true;
			npc.SetDefaults(fight.RootType, new NPCSpawnParams {
				playerCountForMultiplayerDifficultyOverride = fight.ServerScalePlayers,
				strengthMultiplierOverride = fight.ServerStrength,
			});
			npc.position = HiddenPosition;
			npc.velocity = Vector2.Zero;
		}

		private static void PrepareSlot(int index, int fightId)
		{
			if ((uint)index >= (uint)Main.maxNPCs)
				return;

			Guard[index] = GuardMode.Pending;
			GuardFight[index] = fightId;

			Main.npc[index].active = false;
		}

		private static void ClearGuards(int fightId)
		{
			for (int i = 0; i < Main.maxNPCs; i++) {
				if (GuardFight[i] == fightId) {
					Guard[i] = GuardMode.None;
					GuardFight[i] = 0;
				}
			}
		}

		public static void OnFightReady(int fightId)
		{
			if (!Fights.TryGetValue(fightId, out var fight) || fight.State != ClientFightState.Pending)
				return;

			ClearGuards(fightId);
			NPC root = Main.npc[fight.RootIndex];
			if (!(root.active && root.type == fight.RootType)) {
				fight.State = ClientFightState.Left;
				fight.StateSince = Main.GameUpdateCount;
				return;
			}

			Player me = Main.LocalPlayer;
			bool near = IsNear(me, root.Center);
			Player summoner = fight.Summoner >= 0 ? Main.player[fight.Summoner] : null;
			bool isSummoner = fight.Summoner == Main.myPlayer;
			bool nearSummoner = summoner != null && summoner.active && IsNear(me, summoner.Center);
			if (me.active && !me.dead && (near || isSummoner || nearSummoner))
				Fork(fight, root);
			else
				MakeDormant(fight, root);
		}

		private static bool IsNear(Player me, Vector2 center) => Vector2.Distance(me.Center, center) <= SimSettings.ParticipationRadius && SimRules.WithinActiveRange(center, me);

		private static void ResetSimulationState(ClientFight fight, NPC root)
		{
			fight.Pools.Clear();
			fight.RootPool = new ClientPool { Key = PoolKeys.Root, Slot = fight.RootIndex, LifeMax = fight.LifeMax, Announced = true };
			fight.Pools[PoolKeys.Root] = fight.RootPool;
			fight.Ordinals.Clear();
			fight.StartPoolTypes.Clear();
			fight.ObjectiveTypes.Clear();
			fight.PendingObjectives.Clear();
			fight.UnpooledParts.Clear();
			fight.PendingPromotion.Clear();
			fight.PendingSuccessors.Clear();
			fight.Outcome.Reset();
			fight.Outcome.StuckDyingTicks = StuckDyingTicks;
			fight.Outcome.MaxDyingTicks = MaxDyingTicks;
			fight.RootDeath = default;
			fight.RootBossReported = false;
			fight.LastDeathPos = root.Center;
			fight.BossesAlive = 1;
			fight.BossesDying = 0;
			fight.FocusIndex = fight.RootIndex;
			fight.VictoryReported = false;
		}

		private static void Fork(ClientFight fight, NPC root)
		{
			var data = SimNPC.Of(root);
			if (data == null)
				return;

			data.CopyMembership(fight.Id, SimRole.Root, PoolKeys.Root);
			data.DeathSeen = false;

			root.life = root.lifeMax;
			root.target = Main.myPlayer;
			root.netOffset = Vector2.Zero;
			fight.ScalePlayers = Math.Max(1, root.statsAreScaledForThisManyPlayers);
			ResetSimulationState(fight, root);

			var satellites = new List<NPC>();
			foreach (int index in fight.Satellites) {
				NPC npc = Main.npc[index];
				var satelliteData = SimNPC.Of(npc);
				if (!npc.active || satelliteData == null)
					continue;

				satelliteData.CopyMembership(fight.Id, SimRole.Satellite, PoolKeys.Root);
				if (npc.target >= 0 && npc.target < Main.maxPlayers)
					npc.target = Main.myPlayer;
				satellites.Add(npc);
			}
			AnchorToLocalPlayer(fight, root, satellites);

			fight.State = ClientFightState.Participant;
			fight.ForkTick = Main.GameUpdateCount;
			fight.StateSince = fight.ForkTick;

			var packet = Net.Begin(PacketType.Join);
			packet.Write(fight.Id);
			Net.Send(packet);

			fight.PendingSatellites.Clear();
			fight.PendingSatellites.AddRange(satellites.Select(npc => npc.whoAmI));
		}

		private static void AnchorToLocalPlayer(ClientFight fight, NPC root, List<NPC> satellites)
		{
			Player me = Main.LocalPlayer;
			if (fight.SpawnAnchor < 0 || fight.SpawnAnchor == Main.myPlayer || !me.active)
				return;

			Vector2 delta = me.Center + fight.SpawnAnchorOffset - root.Center;
			if (delta.LengthSquared() < 1f)
				return;

			root.position += delta;
			foreach (NPC npc in satellites)
				npc.position += delta;
		}

		private static void MakeDormant(ClientFight fight, NPC root)
		{
			Hide(root, fight.Id);
			foreach (int index in fight.Satellites)
				Hide(Main.npc[index], fight.Id);

			fight.State = ClientFightState.Dormant;
			fight.StateSince = Main.GameUpdateCount;

			void Hide(NPC npc, int id)
			{
				var data = SimNPC.Of(npc);
				if (!npc.active || data == null)
					return;

				data.FightId = id;
				data.Role = SimRole.Dormant;
				npc.position = HiddenPosition;
				npc.velocity = Vector2.Zero;
			}
		}

		public static void OnPoolUpdate(int fightId, PoolState[] states)
		{
			if (!Fights.TryGetValue(fightId, out var fight) || fight.State != ClientFightState.Participant)
				return;

			foreach (var state in states) {
				if (!fight.Pools.TryGetValue(state.Key, out var pool)) {
					pool = new ClientPool { Key = state.Key, LifeMax = state.LifeMax };
					fight.Pools[state.Key] = pool;
				}

				pool.KnownToServer = true;
				pool.LastTotal = Math.Max(pool.LastTotal, state.Total);
				pool.LastAck = Math.Max(pool.LastAck, state.Ack);
				pool.LifeMax = state.LifeMax;

				if (pool.Key == PoolKeys.Root)
					fight.LifeMax = state.LifeMax;
			}
		}

		public static void OnFightStatus(int fightId, byte state, Vector2 position, int participants)
		{
			if (!Fights.TryGetValue(fightId, out var fight))
				return;

			fight.HasStatus = true;
			fight.StatusPosition = position;
			fight.ServerState = state;
			fight.ServerParticipants = participants;
		}

		public static void OnFightEnded(int fightId, EndReason reason)
		{
			if (!Fights.TryGetValue(fightId, out var fight))
				return;

			fight.EndedByServer = true;

			switch (fight.State) {
				case ClientFightState.Participant:
					if (reason == EndReason.Victory || reason == EndReason.VictoryTimeout) {
						fight.VictoryReported = true;
						ForceRemainingBossDeaths(fight);
						EnterEnding(fight, Main.GameUpdateCount);
					}
					else {
						HardCleanup(fight);
						Remove(fight);
					}
					break;
				case ClientFightState.Ending:
					break;
				case ClientFightState.Pending:
					foreach (int slot in fight.Satellites.Append(fight.RootIndex)) {
						if ((uint)slot < (uint)Main.maxNPCs && GuardFight[slot] == fight.Id)
							Main.npc[slot].active = false;
					}
					HardCleanup(fight);
					Remove(fight);
					break;
				default:
					HardCleanup(fight);
					Remove(fight);
					break;
			}
		}

		public static void OnLocalNpcCreated(ClientFight fight, NPC npc, SimNPC data, NPC dyingParent = null)
		{
			if (fight.State != ClientFightState.Participant || data == null)
				return;

			fight.PendingPromotion.Add((npc.whoAmI, data));
			if (dyingParent != null && dyingParent != npc && PoolOf(fight, dyingParent) != null)
				fight.PendingSuccessors.Add(npc.whoAmI);
		}

		private static void ProcessPromotions(ClientFight fight)
		{
			if (fight.PendingSatellites.Count > 0 && Main.GameUpdateCount - fight.ForkTick >= SatellitePoolDelayTicks) {
				foreach (int slot in fight.PendingSatellites) {
					NPC npc = Main.npc[slot];
					var data = SimNPC.Of(npc);
					if (data != null && data.Role == SimRole.Satellite && CanGetPool(fight, npc, data) && (SimRules.IsBossLike(npc) || SimRules.IsPart(npc))
						&& Promote(fight, npc, data))
						fight.StartPoolTypes.Add(npc.type);
				}
				fight.PendingSatellites.Clear();
			}

			if (fight.PendingPromotion.Count == 0) {
				ProcessObjectives(fight);
				return;
			}

			bool structureWindow = Main.GameUpdateCount - fight.ForkTick <= StructureWindowTicks;
			int rootLifeMax = LocalRootLifeMax(fight);
			float segmentedLife = rootLifeMax * SegmentedPartShare;

			List<int> segmentOwners = null;
			foreach (var (slot, _) in fight.PendingPromotion) {
				NPC npc = Main.npc[slot];
				if (npc.active && !SimRules.OwnsLife(npc) && (uint)npc.realLife < (uint)Main.maxNPCs && !(segmentOwners?.Contains(npc.realLife) ?? false))
					(segmentOwners ??= new List<int>()).Add(npc.realLife);
			}

			var seen = new HashSet<int>();
			foreach (var (slot, _) in fight.PendingPromotion) {
				seen.Add(slot);
				NPC npc = Main.npc[slot];
				var data = SimNPC.Of(npc);
				if (!CanGetPool(fight, npc, data))
					continue;

				if (SimRules.IsBossLike(npc)) {
					Promote(fight, npc, data);
					continue;
				}

				if (!SimRules.IsPart(npc))
					continue;

				if (structureWindow) {
					if (Promote(fight, npc, data))
						fight.StartPoolTypes.Add(npc.type);
				}
				else if (SimRules.HasBossIcon(npc)) {
					Promote(fight, npc, data);
				}
				else if (fight.PendingSuccessors.Contains(slot)) {
					Promote(fight, npc, data);
				}
				else if (fight.StartPoolTypes.Contains(npc.type)) {
					Promote(fight, npc, data);
				}
				else if (segmentOwners != null && segmentOwners.Contains(slot) && npc.lifeMax >= segmentedLife) {
					Promote(fight, npc, data);
				}
				else if (fight.ObjectiveTypes.Contains(npc.type)) {
					Promote(fight, npc, data);
				}

				if (data.PoolKey == PoolKeys.Root && SimRules.OwnsLife(npc))
					fight.UnpooledParts.Add((slot, npc));
			}
			fight.PendingPromotion.Clear();
			fight.PendingSuccessors.Clear();

			if (segmentOwners != null && !structureWindow) {
				foreach (int slot in segmentOwners) {
					NPC npc = Main.npc[slot];
					var data = SimNPC.Of(npc);
					if (seen.Contains(slot) || !CanGetPool(fight, npc, data) || SimRules.IsBossLike(npc) || !SimRules.IsPart(npc) || npc.lifeMax < segmentedLife)
						continue;

					Promote(fight, npc, data);
				}
			}

			ProcessObjectives(fight);
		}

		private const int MaxUnpooledParts = 512;

		public static void OnNpcsCounted(int type)
		{
			SimFrame frame = SimContext.Top;
			if (frame.Kind != FrameKind.Sim || frame.Subject != SubjectKind.NPC || (uint)frame.SubjectIndex >= (uint)Main.maxNPCs || type <= NPCID.None)
				return;
			if (!Fights.TryGetValue(frame.FightId, out var fight) || fight.State != ClientFightState.Participant)
				return;
			if (fight.ObjectiveTypes.Contains(type) || fight.PendingObjectives.Contains(type))
				return;

			NPC caller = Main.npc[frame.SubjectIndex];
			if (caller.type == type || SimRules.IsVulnerable(caller))
				return;
			if (!TryGetLiveSim(caller, out var data, out var callerFight) || callerFight != fight)
				return;
			if (data.Role != SimRole.Root && !(SimRules.IsBossLike(caller) && data.PoolKey != PoolKeys.Root))
				return;

			fight.PendingObjectives.Add(type);
		}

		private static void ProcessObjectives(ClientFight fight)
		{
			if (fight.UnpooledParts.Count > MaxUnpooledParts)
				fight.UnpooledParts.RemoveAll(e => !ReferenceEquals(Main.npc[e.Slot], e.Npc) || !e.Npc.active);
			if (fight.PendingObjectives.Count == 0)
				return;

			foreach (int type in fight.PendingObjectives) {
				fight.ObjectiveTypes.Add(type);
				foreach (var (slot, created) in fight.UnpooledParts) {
					NPC npc = Main.npc[slot];
					if (!ReferenceEquals(npc, created) || npc.type != type)
						continue;

					var data = SimNPC.Of(npc);
					if (CanGetPool(fight, npc, data) && SimRules.IsPart(npc))
						Promote(fight, npc, data);
				}
				fight.UnpooledParts.RemoveAll(e => e.Npc.type == type || !ReferenceEquals(Main.npc[e.Slot], e.Npc));
			}
			fight.PendingObjectives.Clear();
		}

		private static int LocalRootLifeMax(ClientFight fight)
		{
			NPC root = Main.npc[fight.RootIndex];
			return TryGetLiveSim(root, out var data, out _) && data.FightId == fight.Id && data.Role == SimRole.Root ? root.lifeMax : fight.LifeMax;
		}

		private static bool CanGetPool(ClientFight fight, NPC npc, SimNPC data)
			=> npc.active && data != null && data.FightId == fight.Id && data.Role != SimRole.Root && data.Role != SimRole.Dormant
				&& data.PoolKey == PoolKeys.Root && SimRules.OwnsLife(npc) && !SimRules.IsDecoy(npc);

		private static bool Promote(ClientFight fight, NPC npc, SimNPC data)
		{
			fight.Ordinals.TryGetValue(npc.type, out int ordinal);
			if (!PoolKeys.CanMake(npc.type, ordinal))
				return false;

			if (fight.Pools.Count >= PoolKeys.MaxPoolsPerFight && !fight.Pools.ContainsKey(PoolKeys.Make(npc.type, ordinal)))
				return false;

			fight.Ordinals[npc.type] = ordinal + 1;
			int key = PoolKeys.Make(npc.type, ordinal);
			if (!fight.Pools.TryGetValue(key, out var pool)) {
				pool = new ClientPool { Key = key, LifeMax = npc.lifeMax };
				fight.Pools[key] = pool;
			}

			pool.Slot = npc.whoAmI;
			data.PoolKey = key;

			if (!pool.Announced) {
				pool.Announced = true;
				var packet = Net.Begin(PacketType.PoolAnnounce);
				packet.Write(fight.Id);
				packet.Write(key);
				packet.Write(npc.lifeMax);
				Net.Send(packet);
			}
			return true;
		}

		public static void OnLocalDeath(ClientFight fight, NPC npc, SimNPC data)
		{
			bool running = fight.State == ClientFightState.Participant;
			if (data.Role == SimRole.Dormant || (!running && fight.State != ClientFightState.Ending))
				return;

			bool root = data.Role == SimRole.Root;
			if (!root && (!SimRules.IsBossLike(npc) || !SimRules.OwnsLife(npc)))
				return;

			if (root && running)
				fight.RootDeath = RootDeathState.Capture(npc);

			data.DeathSeen = true;
			if (!running)
				return;

			fight.Outcome.OnDeath(Main.GameUpdateCount);
			fight.LastDeathPos = npc.Center;
		}

		public static void OnLocalLootPlace(ClientFight fight, NPC npc, SimNPC data)
		{
			if (fight.State != ClientFightState.Participant || data.Role == SimRole.Dormant)
				return;
			if (data.Role != SimRole.Root && (!SimRules.IsBossLike(npc) || !SimRules.OwnsLife(npc)))
				return;

			Vector2 before = npc.position;
			try {
				using (SimContext.EnterSim(fight.Id, SubjectKind.NPC, npc.whoAmI))
					NPCLoader.SpecialOnKill(npc);
			}
			catch (Exception) {
			}
			Rectangle place = npc.Hitbox;
			npc.position = before;

			var packet = Net.Begin(PacketType.LootPlace);
			packet.Write(fight.Id);
			packet.Write(npc.type);
			packet.Write(place.X);
			packet.Write(place.Y);
			packet.Write(place.Width);
			packet.Write(place.Height);
			Net.Send(packet);
		}

		private static void ReportVictory(ClientFight fight)
		{
			if (fight.VictoryReported || fight.EndedByServer || fight.State != ClientFightState.Participant)
				return;

			FlushDamage(fight);
			var packet = Net.Begin(PacketType.LocalVictory);
			packet.Write(fight.Id);
			packet.Write(fight.LastDeathPos.X);
			packet.Write(fight.LastDeathPos.Y);
			fight.RootDeath.Write(packet);
			Net.Send(packet);
			fight.VictoryReported = true;
		}

		public static void ForceLocalDeath(ClientFight fight, NPC npc)
		{
			using (SimContext.EnterSim(fight.Id, SubjectKind.NPC, npc.whoAmI)) {
				npc.life = 0;
				npc.HitEffect(0, 10.0);
				npc.checkDead();
			}
		}

		public static void CheckDeathSequence(ClientFight fight, ClientPool pool, NPC npc, int lifeBefore, bool vulnerableBefore, int ownBefore)
		{
			if (fight.State != ClientFightState.Participant || fight.VictoryReported || !npc.active || !SimRules.DeathSequenceStarted(npc, lifeBefore, vulnerableBefore))
				return;

			int rest = lifeBefore - Math.Max(0, pool.Outgoing.Accumulated - ownBefore);
			if (rest <= 0)
				return;

			pool.Outgoing.Add(rest);
			OnPoolLifeDropped(pool);
		}

		private static void ForceRemainingBossDeaths(ClientFight fight)
		{
			for (int i = 0; i < Main.maxNPCs; i++) {
				NPC npc = Main.npc[i];
				if (!TryGetLiveSim(npc, out var data, out _) || data.FightId != fight.Id || npc.life <= 0)
					continue;

				if (data.DeathSeen && (data.ForcedAtEnd || !SimRules.IsVulnerable(npc)))
					continue;

				if (data.Role == SimRole.Root || (SimRules.IsBossLike(npc) && SimRules.OwnsLife(npc))) {
					data.ForcedAtEnd |= data.DeathSeen;
					ForceLocalDeath(fight, npc);
				}
			}
		}

		private static void FlushDamage(ClientFight fight)
		{
			List<PoolReport> reports = null;
			foreach (var pool in fight.Pools.Values) {
				if (pool.Key != PoolKeys.Root && !pool.KnownToServer)
					continue;

				if (!pool.Outgoing.TryFlush(out int seq, out int amount))
					continue;

				long units = PoolUnits.ToUnits(amount, pool.LocalPerUnit, ref pool.OutCarry);
				if (units > 0)
					(reports ??= new List<PoolReport>()).Add(new PoolReport { Key = pool.Key, Seq = seq, Amount = (int)Math.Min(units, int.MaxValue) });
			}

			if (reports == null)
				return;

			for (int start = 0; start < reports.Count; start += Net.MaxBatch) {
				int count = Math.Min(Net.MaxBatch, reports.Count - start);
				var packet = Net.Begin(PacketType.DamageReport);
				packet.Write(fight.Id);
				packet.Write((byte)count);
				for (int i = start; i < start + count; i++) {
					packet.Write(reports[i].Key);
					packet.Write(reports[i].Seq);
					packet.Write(reports[i].Amount);
				}
				Net.Send(packet);
			}
		}

		public static void PreUpdateNPCs()
		{
			foreach (var fight in Fights.Values) {
				if (fight.State != ClientFightState.Participant || fight.VictoryReported)
					continue;

				foreach (var pool in fight.Pools.Values) {
					if (!TryGetPoolOwner(fight, pool, out NPC npc))
						continue;

					pool.LocalPerUnit = PoolUnits.LocalPerUnit(npc.lifeMax, pool.LifeMax);
					if (!pool.KnownToServer)
						continue;

					pool.Remote.OnPoolUpdate(pool.LastTotal, pool.LastAck, pool.LocalPerUnit);

					bool backlog = pool.ApplyBacklog;
					pool.ApplyBacklog = false;
					if (pool.Remote.Pending <= 0) {
						FinishEmptyPool(fight, pool, npc);
						continue;
					}

					bool vulnerable = !npc.dontTakeDamage && !npc.immortal;
					var simData = SimNPC.Of(npc);
					bool deathSeen = simData.DeathSeen || simData.DeathRuns > 0;
					if (npc.life <= 0 || (deathSeen && !vulnerable))
						continue;

					long amount;
					if (backlog && !deathSeen) {
						amount = pool.Remote.Take(vulnerable: true, npc.life - 1);
					}
					else {
						amount = deathSeen ? pool.Remote.Take(vulnerable, npc.life - 1) : pool.Remote.TakeForLife(npc.life, vulnerable);
					}

					if (amount > 0) {
						npc.life -= (int)amount;
						pool.LifeDropped = true;
					}

					if (npc.life <= 0)
						ForceLocalDeath(fight, npc);
				}
			}
		}

		private static void FinishEmptyPool(ClientFight fight, ClientPool pool, NPC npc)
		{
			if (pool.LifeMax <= 0 || pool.LastTotal < pool.LifeMax || npc.life <= 0 || !SimRules.IsVulnerable(npc))
				return;

			var data = SimNPC.Of(npc);
			if (data.DeathSeen || data.DeathRuns > 0)
				return;

			if (npc.life > 1) {
				npc.life = 1;
				pool.LifeDropped = true;
			}
			else {
				ForceLocalDeath(fight, npc);
			}
		}

		private static void ProbeHitHooks(ClientFight fight, NPC npc)
		{
			probing = true;
			try {
				using (SimContext.EnterSim(fight.Id, SubjectKind.NPC, npc.whoAmI))
					npc.GetIncomingStrikeModifiers(Terraria.ModLoader.DamageClass.Default, 0);
			}
			finally {
				probing = false;
			}
		}

		public static void PostUpdate()
		{
			if (Fights.Count > 0)
				UpdateFights();
			ClearDeadLifeLinks();
		}

		private static void ClearDeadLifeLinks()
		{
			for (int i = 0; i < Main.maxNPCs; i++) {
				NPC npc = Main.npc[i];
				if (!npc.active && npc.realLife >= 0)
					npc.realLife = -1;
			}
		}

		private static void UpdateFights()
		{
			uint now = Main.GameUpdateCount;
			const uint grace = SimSettings.EndCleanupGraceSeconds * 60;

			foreach (var fight in Fights.Values.ToList()) {
				switch (fight.State) {
					case ClientFightState.Participant:
						UpdateParticipant(fight, now);
						break;
					case ClientFightState.Ending:
						UpdateEnding(fight, now, grace);
						break;
					case ClientFightState.Left:
						if (!fight.CleanedUp && now - fight.StateSince >= grace) {
							HardCleanup(fight);
							fight.CleanedUp = true;
						}
						TryRejoin(fight, now);
						break;
					case ClientFightState.Dormant:
						TryRejoin(fight, now);
						break;
					case ClientFightState.Pending:
						if (now - fight.StateSince > 600) {
							ClearGuards(fight.Id);
							fight.State = ClientFightState.Left;
							fight.StateSince = now;
						}
						break;
				}
			}
			SyncStandInPlayer();
		}

		public static void OnIncomingHitHooks(NPC npc)
		{
			if (probing || !TryGetLiveSim(npc, out var data, out var fight) || !SimRules.OwnsLife(npc))
				return;

			var pool = PoolOf(fight, npc);
			if (pool != null)
				pool.HooksRan = true;
		}

		public static void OnPoolLifeDropped(ClientPool pool) => pool.LifeDropped = true;

		public static PoolWatch WatchPools(ClientFight fight, NPC subject, ClientPool exclude)
		{
			if (watchDepth++ > 0 || fight.State != ClientFightState.Participant || fight.VictoryReported)
				return new PoolWatch(null, null);

			var lives = WatchLists.Count > 0 ? WatchLists.Pop() : new List<WatchedLife>();
			foreach (var pool in fight.Pools.Values) {
				if (pool != exclude && TryGetPoolOwner(fight, pool, out NPC owner) && owner.life > 0)
					lives.Add(new WatchedLife { Pool = pool, Owner = owner, Life = owner.life });
			}

			ClientPool own = PoolOf(fight, subject);
			NPC ownOwner = own != null && TryGetPoolOwner(fight, own, out NPC found) ? found : null;
			return new PoolWatch(ownOwner, lives);
		}

		internal static void EndWatch(in PoolWatch watch)
		{
			watchDepth = Math.Max(0, watchDepth - 1);
			if (watch.Lives == null)
				return;

			try {
				if (watch.SubjectDied)
					return;

				foreach (var watched in watch.Lives) {
					NPC owner = watched.Owner;
					int loss = watched.Life - Math.Max(0, owner.life);
					if (loss <= 0 || !ReferenceEquals(Main.npc[owner.whoAmI], owner))
						continue;

					watched.Pool.Outgoing.Add(loss);
					OnPoolLifeDropped(watched.Pool);
				}
			}
			finally {
				watch.Lives.Clear();
				WatchLists.Push(watch.Lives);
			}
		}

		public static void NeedTiles(ClientFight fight, NPC npc)
		{
			if (fight.State != ClientFightState.Participant)
				return;

			const float range = SimSettings.ParticipationRadius * 2f;
			NPC focus = (uint)fight.FocusIndex < (uint)Main.maxNPCs ? Main.npc[fight.FocusIndex] : null;
			if (!npc.Center.WithinRange(Main.LocalPlayer.Center, range) && !(focus != null && focus.active && npc.Center.WithinRange(focus.Center, range)))
				return;

			int left = (int)(npc.position.X / 16f) - 3;
			int top = (int)(npc.position.Y / 16f) - 3;
			int right = (int)((npc.position.X + npc.width) / 16f) + 3;
			int bottom = (int)((npc.position.Y + npc.height) / 16f) + 3;
			if (right < 0 || bottom < 0 || left >= Main.maxTilesX || top >= Main.maxTilesY)
				return;

			int x0 = Netplay.GetSectionX(Math.Max(0, left));
			int x1 = Netplay.GetSectionX(Math.Min(Main.maxTilesX - 1, right));
			int y0 = Netplay.GetSectionY(Math.Max(0, top));
			int y1 = Netplay.GetSectionY(Math.Min(Main.maxTilesY - 1, bottom));
			for (int x = x0; x <= x1; x++) {
				for (int y = y0; y <= y1; y++) {
					if (Main.sectionManager.SectionLoaded(x, y))
						continue;

					int id = y * Main.maxSectionsX + x;
					uint now = Main.GameUpdateCount;
					if (RequestedSections.TryGetValue(id, out uint at) && now - at < SectionRetryTicks)
						continue;

					RequestedSections[id] = now;
					fight.SectionQueue.Add(((short)x, (short)y));
				}
			}
		}

		private static void FlushSectionRequests(ClientFight fight)
		{
			if (fight.SectionQueue.Count == 0)
				return;

			int count = Math.Min(fight.SectionQueue.Count, Net.MaxBatch);
			var packet = Net.Begin(PacketType.RequestTiles);
			packet.Write(fight.Id);
			packet.Write((byte)count);
			for (int i = 0; i < count; i++) {
				packet.Write(fight.SectionQueue[i].x);
				packet.Write(fight.SectionQueue[i].y);
			}
			Net.Send(packet);
			fight.SectionQueue.RemoveRange(0, count);
		}

		private static void ProbePools(ClientFight fight)
		{
			foreach (var pool in fight.Pools.Values) {
				bool due = pool.LifeDropped && !pool.HooksRan;
				pool.LifeDropped = false;
				pool.HooksRan = false;
				if (!due || !TryGetPoolOwner(fight, pool, out NPC npc))
					continue;

				bool vulnerable = !npc.dontTakeDamage && !npc.immortal;
				if (vulnerable && npc.life > 0 && !SimNPC.Of(npc).DeathSeen)
					ProbeHitHooks(fight, npc);
			}
		}

		private static void UpdateParticipant(ClientFight fight, uint now)
		{
			UpdateStandIn(fight);
			ProcessPromotions(fight);
			ProbePools(fight);
			FlushDamage(fight);
			FlushSectionRequests(fight);
			CountBosses(fight);

			switch (fight.Outcome.Update(now, fight.BossesAlive, fight.BossesDying, fight.BossesChanged)) {
				case OutcomeDecision.Victory:
					ReportVictory(fight);
					EnterEnding(fight, now);
					return;
				case OutcomeDecision.Despawn: {
					bool quick = now - fight.ForkTick < QuickDespawnTicks;
					fight.QuickDespawns = quick ? fight.QuickDespawns + 1 : 0;
					FlushDamage(fight);
					var packet = Net.Begin(PacketType.Leave);
					packet.Write(fight.Id);
					packet.Write((byte)LeaveReason.LocalDespawn);
					Net.Send(packet);
					fight.State = ClientFightState.Left;
					fight.StateSince = now;
					fight.StandIn = -1;
					Guard[fight.RootIndex] = GuardMode.Dormant;
					GuardFight[fight.RootIndex] = fight.Id;
					return;
				}
			}

			if (now % 30 == (uint)(fight.Id % 30) || (!fight.RootBossReported && RootHasBossFlag(fight)))
				SendHeartbeat(fight);
		}

		public static int TargetPlayer(ClientFight fight) => fight.StandIn >= 0 ? fight.StandIn : Main.myPlayer;

		public static void BeforeLocalUpdate(ClientFight fight)
		{
			if (fight.StandIn < 0 && fight.State == ClientFightState.Participant && Main.LocalPlayer.dead && CanStandIn(fight.StandInCandidate))
				SetStandIn(fight, fight.StandInCandidate);
		}

		private static void UpdateStandIn(ClientFight fight)
		{
			Vector2 center = FightCenter(fight);
			fight.StandInCandidate = NearestLivingPlayer(fight, center);
			if (fight.StandIn < 0)
				return;

			if (!Main.LocalPlayer.dead)
				SetStandIn(fight, -1);
			else if (!CanStandIn(fight.StandIn) || !NearFight(fight, Main.player[fight.StandIn], center))
				SetStandIn(fight, fight.StandInCandidate);
		}

		private static void SetStandIn(ClientFight fight, int player)
		{
			int from = TargetPlayer(fight);
			fight.StandIn = player;
			int to = TargetPlayer(fight);
			for (int i = 0; i < Main.maxNPCs; i++) {
				NPC npc = Main.npc[i];
				if (npc.target == from && TryGetLiveSim(npc, out var data, out _) && data.FightId == fight.Id)
					npc.target = to;
			}
			SyncStandInPlayer();
		}

		private static bool CanStandIn(int player)
			=> (uint)player < (uint)Main.maxPlayers && player != Main.myPlayer && Main.player[player].active && !Main.player[player].dead && !Main.player[player].ghost;

		private static void SyncStandInPlayer()
		{
			int player = -1;
			foreach (var fight in Fights.Values) {
				if (fight.StandIn >= 0 && (fight.State == ClientFightState.Participant || fight.State == ClientFightState.Ending)) {
					player = fight.StandIn;
					break;
				}
			}
			SimContext.StandInPlayer = player;
		}

		private static Vector2 FightCenter(ClientFight fight)
		{
			if (IsFightNpc(fight, fight.FocusIndex))
				return Main.npc[fight.FocusIndex].Center;
			if (IsFightNpc(fight, fight.RootIndex))
				return Main.npc[fight.RootIndex].Center;
			return fight.HasStatus ? fight.StatusPosition : fight.LastDeathPos;
		}

		private static bool IsFightNpc(ClientFight fight, int index)
			=> (uint)index < (uint)Main.maxNPCs && TryGetLiveSim(Main.npc[index], out var data, out _) && data.FightId == fight.Id;

		private static bool NearFight(ClientFight fight, Player player, Vector2 center)
			=> player.WithinRange(center, SimSettings.ParticipationRadius) || (fight.HasStatus && player.WithinRange(fight.StatusPosition, SimSettings.ParticipationRadius));

		private static int NearestLivingPlayer(ClientFight fight, Vector2 center)
		{
			int best = -1;
			float bestDistance = float.MaxValue;
			for (int i = 0; i < Main.maxPlayers; i++) {
				if (!CanStandIn(i) || !NearFight(fight, Main.player[i], center))
					continue;

				float distance = Main.player[i].DistanceSQ(center);
				if (distance < bestDistance) {
					best = i;
					bestDistance = distance;
				}
			}
			return best;
		}

		private static void EnterEnding(ClientFight fight, uint now)
		{
			fight.State = ClientFightState.Ending;
			fight.StateSince = now;
			fight.EndingActivity = now;
			fight.BossesGoneSince = 0;
		}

		private static void UpdateEnding(ClientFight fight, uint now, uint grace)
		{
			UpdateStandIn(fight);
			CountBosses(fight);
			if (fight.BossesAlive + fight.BossesDying == 0) {
				if (fight.BossesGoneSince == 0)
					fight.BossesGoneSince = now;
				if (now - fight.BossesGoneSince > grace) {
					HardCleanup(fight);
					Remove(fight);
				}
				return;
			}

			fight.BossesGoneSince = 0;
			if (fight.BossesChanged)
				fight.EndingActivity = now;

			if (fight.BossesAlive > 0 && (now - fight.StateSince) % 60 == 59)
				ForceRemainingBossDeaths(fight);

			bool stuck = now - fight.EndingActivity >= (uint)StuckDyingTicks;
			bool capped = now - fight.StateSince >= (uint)MaxDyingTicks;
			if (stuck || capped) {
				HardCleanup(fight);
				Remove(fight);
			}
		}

		private static void CountBosses(ClientFight fight)
		{
			int alive = 0;
			int dying = 0;
			int focus = -1;
			var signature = new HashCode();
			for (int i = 0; i < Main.maxNPCs; i++) {
				NPC npc = Main.npc[i];
				if (!npc.active)
					continue;

				var data = SimNPC.Of(npc);
				if (data == null || data.FightId != fight.Id || data.Role == SimRole.Dormant)
					continue;

				bool root = data.Role == SimRole.Root;
				if (!root && (!SimRules.IsBossLike(npc) || !SimRules.OwnsLife(npc)))
					continue;

				AddToSignature(ref signature, npc);
				bool vulnerable = !npc.dontTakeDamage && !npc.immortal;
				if (npc.life > 0 && (!data.DeathSeen || vulnerable)) {
					alive++;
					if (focus < 0 || root)
						focus = i;
				}
				else {
					dying++;
				}
			}

			fight.BossesAlive = alive;
			fight.BossesDying = dying;
			fight.FocusIndex = focus;
			int combined = signature.ToHashCode();
			fight.BossesChanged = combined != fight.BossSignature;
			fight.BossSignature = combined;
		}

		private static void AddToSignature(ref HashCode signature, NPC npc)
		{
			signature.Add(npc.whoAmI);
			for (int i = 0; i < NPC.maxAI; i++) {
				signature.Add(npc.ai[i]);
				signature.Add(npc.localAI[i]);
			}
			signature.Add((int)npc.position.X);
			signature.Add((int)npc.position.Y);
			signature.Add((int)(npc.rotation * 100f));
			signature.Add(npc.life);
			signature.Add(npc.alpha);
			signature.Add((int)(npc.scale * 100f));
			signature.Add(npc.dontTakeDamage);
		}

		private static void TryRejoin(ClientFight fight, uint now)
		{
			if (!fight.HasStatus || fight.EndedByServer || (now + (uint)fight.Id) % 60 != 0)
				return;

			bool live = fight.ServerState == (byte)ServerFightState.Active || fight.ServerState == (byte)ServerFightState.Dying;
			uint delay = 300u << Math.Min(fight.QuickDespawns, 4);
			if (!live || now - fight.LastReforkRequest < delay)
				return;

			if (fight.QuickDespawns >= MaxQuickDespawns)
				return;

			Player me = Main.LocalPlayer;
			if (!me.active || me.dead || !IsNear(me, fight.StatusPosition))
				return;

			fight.LastReforkRequest = now;
			var packet = Net.Begin(PacketType.RequestRefork);
			packet.Write(fight.Id);
			Net.Send(packet);
		}

		private static void SendHeartbeat(ClientFight fight)
		{
			NPC focus = (uint)fight.FocusIndex < (uint)Main.maxNPCs ? Main.npc[fight.FocusIndex] : null;
			Vector2 position = focus?.Center ?? Main.LocalPlayer.Center;
			var packet = Net.Begin(PacketType.Heartbeat);
			packet.Write(fight.Id);
			packet.Write(position.X);
			packet.Write(position.Y);
			packet.Write((byte)Math.Min(fight.BossesAlive + fight.BossesDying, 255));
			var lives = new List<PoolLife>();
			foreach (var pool in fight.Pools.Values) {
				if (lives.Count >= Net.MaxBatch || !TryGetPoolOwner(fight, pool, out NPC npc) || npc.life <= 0 || SimNPC.Of(npc).DeathSeen)
					continue;
				lives.Add(new PoolLife { Key = pool.Key, Life = npc.life, LifeMax = npc.lifeMax });
			}
			packet.Write((byte)lives.Count);
			foreach (var life in lives) {
				packet.Write(life.Key);
				packet.Write(life.Life);
				packet.Write(life.LifeMax);
			}
			bool rootBoss = RootHasBossFlag(fight);
			fight.RootBossReported |= rootBoss;
			packet.Write(rootBoss ? HeartbeatFlags.RootBoss : (byte)0);
			Net.Send(packet);
		}

		private static bool RootHasBossFlag(ClientFight fight)
		{
			NPC root = Main.npc[fight.RootIndex];
			var rootData = SimNPC.Of(root);
			return root.active && root.boss && rootData != null && rootData.FightId == fight.Id && rootData.Role == SimRole.Root;
		}

		public static void HardCleanup(ClientFight fight)
		{
			for (int i = 0; i < Main.maxNPCs; i++) {
				NPC npc = Main.npc[i];
				var data = SimNPC.Of(npc);
				if (data == null || data.FightId != fight.Id)
					continue;

				npc.active = false;
				data.CopyMembership(0, SimRole.None, PoolKeys.Root);
				data.DeathSeen = false;
				npc.realLife = -1;
			}

			for (int i = 0; i < Main.maxProjectiles; i++) {
				Projectile projectile = Main.projectile[i];
				var data = SimProjectile.Of(projectile);
				if (!projectile.active || data == null || data.FightId != fight.Id)
					continue;

				projectile.active = false;
				data.FightId = 0;
			}

			RequestConflictResync(fight);
		}

		public static void OnServerUpdateDropped(ClientFight fight, int index) => fight.ConflictSlots.Add(index);

		private static void RequestConflictResync(ClientFight fight)
		{
			if (fight.ConflictSlots.Count == 0)
				return;

			var slots = fight.ConflictSlots.Where(i => !Main.npc[i].active).Take(Net.MaxBatch).ToList();
			fight.ConflictSlots.Clear();
			if (slots.Count == 0)
				return;

			var packet = Net.Begin(PacketType.RequestNpcSync);
			packet.Write((byte)slots.Count);
			foreach (int slot in slots)
				packet.Write((short)slot);
			Net.Send(packet);
		}

		private static void Remove(ClientFight fight)
		{
			ClearGuards(fight.Id);
			Fights.Remove(fight.Id);
			SyncStandInPlayer();
		}
	}
}
