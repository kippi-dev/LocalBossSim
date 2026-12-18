using System;
using System.IO;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace LocalBossSim.Core
{
	public enum PacketType : byte
	{
		FightStart = 1,
		FightReady = 2,
		PoolUpdate = 3,
		FightEnded = 4,
		FightStatus = 5,
		BossActionRelay = 6,

		Join = 10,
		Leave = 11,
		DamageReport = 12,
		LocalVictory = 13,
		Heartbeat = 14,
		RequestSync = 15,
		RequestRefork = 16,
		PoolAnnounce = 17,
		RequestNpcSync = 18,
		RequestTiles = 19,
		LootPlace = 20,
		BossAction = 21,
		LootItem = 22,
	}

	public enum EndReason : byte
	{
		Victory = 1,
		VictoryTimeout = 2,
		Abandoned = 3,
		External = 4,
		Despawned = 5,
		Merged = 6,
	}

	public enum LeaveReason : byte
	{
		LocalDespawn = 1,
		Disconnect = 2,
		RootMissing = 3,
	}

	public struct RootDeathState
	{
		public bool Valid;
		public float[] Ai;
		public float[] LocalAi;
		public Vector2 Velocity;
		public float Rotation;
		public int Direction;
		public int SpriteDirection;

		public static RootDeathState Capture(NPC npc) => new() {
			Valid = true,
			Ai = (float[])npc.ai.Clone(),
			LocalAi = (float[])npc.localAI.Clone(),
			Velocity = npc.velocity,
			Rotation = npc.rotation,
			Direction = npc.direction,
			SpriteDirection = npc.spriteDirection,
		};

		public void ApplyTo(NPC npc)
		{
			Array.Copy(Ai, npc.ai, Math.Min(Ai.Length, npc.ai.Length));
			Array.Copy(LocalAi, npc.localAI, Math.Min(LocalAi.Length, npc.localAI.Length));
			npc.velocity = Velocity;
			npc.rotation = Rotation;
			npc.direction = Direction;
			npc.spriteDirection = SpriteDirection;
		}

		public void Write(BinaryWriter writer)
		{
			writer.Write(Valid);
			if (!Valid)
				return;
			for (int i = 0; i < NPC.maxAI; i++)
				writer.Write(Ai[i]);
			for (int i = 0; i < NPC.maxAI; i++)
				writer.Write(LocalAi[i]);
			writer.Write(Velocity.X);
			writer.Write(Velocity.Y);
			writer.Write(Rotation);
			writer.Write((sbyte)Direction);
			writer.Write((sbyte)SpriteDirection);
		}

		public static RootDeathState Read(BinaryReader reader)
		{
			var state = new RootDeathState { Valid = reader.ReadBoolean() };
			if (!state.Valid)
				return state;
			state.Ai = new float[NPC.maxAI];
			state.LocalAi = new float[NPC.maxAI];
			for (int i = 0; i < NPC.maxAI; i++)
				state.Ai[i] = reader.ReadSingle();
			for (int i = 0; i < NPC.maxAI; i++)
				state.LocalAi[i] = reader.ReadSingle();
			state.Velocity = new Vector2(reader.ReadSingle(), reader.ReadSingle());
			state.Rotation = reader.ReadSingle();
			state.Direction = reader.ReadSByte();
			state.SpriteDirection = reader.ReadSByte();
			return state;
		}
	}

	public struct StateChange
	{
		public string Owner;
		public string Field;
		public int Index;
		public double Value;

		public static void WriteAll(BinaryWriter writer, System.Collections.Generic.IReadOnlyList<StateChange> changes)
		{
			var order = new System.Collections.Generic.List<(string Owner, string Field)>();
			var groups = new System.Collections.Generic.Dictionary<(string, string), System.Collections.Generic.List<StateChange>>();
			for (int i = 0; i < changes.Count && i < ushort.MaxValue; i++) {
				var key = (changes[i].Owner ?? "", changes[i].Field);
				if (!groups.TryGetValue(key, out var items)) {
					groups[key] = items = new System.Collections.Generic.List<StateChange>();
					order.Add(key);
				}
				items.Add(changes[i]);
			}

			writer.Write((ushort)order.Count);
			foreach (var key in order) {
				var items = groups[key];
				writer.Write(key.Owner);
				writer.Write(key.Field);
				writer.Write((ushort)items.Count);
				foreach (var item in items) {
					writer.Write((short)item.Index);
					writer.Write(item.Value);
				}
			}
		}

		public static StateChange[] ReadAll(BinaryReader reader)
		{
			var changes = new System.Collections.Generic.List<StateChange>();
			int groups = reader.ReadUInt16();
			for (int g = 0; g < groups; g++) {
				string owner = reader.ReadString();
				string field = reader.ReadString();
				int count = reader.ReadUInt16();
				for (int i = 0; i < count; i++)
					changes.Add(new StateChange { Owner = owner.Length == 0 ? null : owner, Field = field, Index = reader.ReadInt16(), Value = reader.ReadDouble() });
			}
			return changes.ToArray();
		}
	}

	public static class HeartbeatFlags
	{
		public const byte RootBoss = 1;
	}

	public struct PoolReport
	{
		public int Key;
		public int Seq;
		public int Amount;
	}

	public struct PoolLife
	{
		public int Key;
		public int Life;
		public int LifeMax;
	}

	public struct PoolState
	{
		public int Key;
		public long Total;
		public int LifeMax;
		public long Ack;
	}

	public static class Net
	{
		public const int MaxBatch = 255;

		private static Mod mod;

		public static void Init(Mod owner) => mod = owner;

		public static void Unload() => mod = null;

		public static ModPacket Begin(PacketType type)
		{
			ModPacket packet = mod.GetPacket();
			packet.Write((byte)type);
			return packet;
		}

		public static void Send(ModPacket packet, int toClient = -1, int ignoreClient = -1)
		{
			if (Main.netMode == NetmodeID.Server && toClient >= 0 && (toClient >= Netplay.Clients.Length || !Netplay.Clients[toClient].IsConnected()))
				return;

			using (SimContext.EnterReal())
				packet.Send(toClient, ignoreClient);
		}

		public static void Handle(BinaryReader reader, int whoAmI)
		{
			var type = (PacketType)reader.ReadByte();
			try {
				if (SimContext.IsServer)
					HandleOnServer(type, reader, whoAmI);
				else if (SimContext.IsClient)
					HandleOnClient(type, reader);
			}
			catch (Exception) {
			}
		}

		private static void HandleOnServer(PacketType type, BinaryReader reader, int sender)
		{
			switch (type) {
				case PacketType.Join:
					ServerSim.OnJoin(sender, reader.ReadInt32());
					break;
				case PacketType.Leave:
					ServerSim.OnLeave(sender, reader.ReadInt32(), (LeaveReason)reader.ReadByte());
					break;
				case PacketType.DamageReport: {
					int fightId = reader.ReadInt32();
					int count = reader.ReadByte();
					var reports = new PoolReport[count];
					for (int i = 0; i < count; i++)
						reports[i] = new PoolReport { Key = reader.ReadInt32(), Seq = reader.ReadInt32(), Amount = reader.ReadInt32() };
					ServerSim.OnDamageReport(sender, fightId, reports);
					break;
				}
				case PacketType.LocalVictory: {
					int fightId = reader.ReadInt32();
					var position = new Vector2(reader.ReadSingle(), reader.ReadSingle());
					var rootState = RootDeathState.Read(reader);
					ServerSim.OnLocalVictory(sender, fightId, position, rootState);
					break;
				}
				case PacketType.Heartbeat: {
					int fightId = reader.ReadInt32();
					var position = new Vector2(reader.ReadSingle(), reader.ReadSingle());
					int bossesPresent = reader.ReadByte();
					int count = reader.ReadByte();
					var pools = new PoolLife[count];
					for (int i = 0; i < count; i++)
						pools[i] = new PoolLife { Key = reader.ReadInt32(), Life = reader.ReadInt32(), LifeMax = reader.ReadInt32() };
					byte flags = reader.ReadByte();
					ServerSim.OnHeartbeat(sender, fightId, position, bossesPresent, pools, rootBoss: (flags & HeartbeatFlags.RootBoss) != 0);
					break;
				}
				case PacketType.PoolAnnounce: {
					int fightId = reader.ReadInt32();
					int key = reader.ReadInt32();
					int lifeMax = reader.ReadInt32();
					ServerSim.OnPoolAnnounce(sender, fightId, key, lifeMax);
					break;
				}
				case PacketType.RequestNpcSync: {
					int count = reader.ReadByte();
					var slots = new int[count];
					for (int i = 0; i < count; i++)
						slots[i] = reader.ReadInt16();
					ServerSim.OnRequestNpcSync(sender, slots);
					break;
				}
				case PacketType.RequestTiles: {
					int fightId = reader.ReadInt32();
					int count = reader.ReadByte();
					var sections = new (int x, int y)[count];
					for (int i = 0; i < count; i++)
						sections[i] = (reader.ReadInt16(), reader.ReadInt16());
					ServerSim.OnRequestTiles(sender, fightId, sections);
					break;
				}
				case PacketType.LootPlace: {
					int fightId = reader.ReadInt32();
					int npcType = reader.ReadInt32();
					var place = new Rectangle(reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32());
					ServerSim.OnLootPlace(sender, fightId, npcType, place);
					break;
				}
				case PacketType.BossAction: {
					int fightId = reader.ReadInt32();
					int slot = reader.ReadInt16();
					var changes = StateChange.ReadAll(reader);
					ServerSim.OnBossAction(sender, fightId, slot, changes);
					break;
				}
				case PacketType.LootItem:
					LootDelivery.OnLootItems(sender, reader);
					break;
				case PacketType.RequestSync:
					ServerSim.OnRequestSync(sender);
					break;
				case PacketType.RequestRefork:
					ServerSim.OnRequestRefork(sender, reader.ReadInt32());
					break;
			}
		}

		private static void HandleOnClient(PacketType type, BinaryReader reader)
		{
			switch (type) {
				case PacketType.FightStart: {
					int fightId = reader.ReadInt32();
					int rootIndex = reader.ReadInt16();
					int rootType = reader.ReadInt32();
					int lifeMax = reader.ReadInt32();
					int scalePlayers = reader.ReadByte();
					float strength = reader.ReadSingle();
					int summoner = reader.ReadByte();
					int count = reader.ReadByte();
					var satellites = new int[count];
					for (int i = 0; i < count; i++)
						satellites[i] = reader.ReadInt16();
					int localStart = reader.ReadInt16();
					int anchor = reader.ReadByte();
					var anchorOffset = new Vector2(reader.ReadSingle(), reader.ReadSingle());
					LocalSlots.Set(localStart);
					ClientSim.OnFightStart(fightId, rootIndex, rootType, lifeMax, scalePlayers, strength, summoner < Main.maxPlayers ? summoner : -1, satellites,
						anchor < Main.maxPlayers ? anchor : -1, anchorOffset);
					break;
				}
				case PacketType.FightReady:
					ClientSim.OnFightReady(reader.ReadInt32());
					break;
				case PacketType.PoolUpdate: {
					int fightId = reader.ReadInt32();
					int count = reader.ReadByte();
					var pools = new PoolState[count];
					for (int i = 0; i < count; i++)
						pools[i] = new PoolState { Key = reader.ReadInt32(), Total = reader.ReadInt64(), LifeMax = reader.ReadInt32(), Ack = reader.ReadInt64() };
					ClientSim.OnPoolUpdate(fightId, pools);
					break;
				}
				case PacketType.FightEnded:
					ClientSim.OnFightEnded(reader.ReadInt32(), (EndReason)reader.ReadByte());
					break;
				case PacketType.BossActionRelay: {
					int fightId = reader.ReadInt32();
					int slot = reader.ReadInt16();
					var changes = StateChange.ReadAll(reader);
					ActionWatch.OnRelay(fightId, slot, changes);
					break;
				}
				case PacketType.FightStatus: {
					int fightId = reader.ReadInt32();
					byte state = reader.ReadByte();
					var position = new Vector2(reader.ReadSingle(), reader.ReadSingle());
					int participants = reader.ReadByte();
					ClientSim.OnFightStatus(fightId, state, position, participants);
					break;
				}
			}
		}
	}
}
