using System;
using System.Reflection;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.ModLoader;

namespace LocalBossSim.Core
{
	public enum SimRole : byte
	{
		None = 0,
		Root = 1,
		Child = 2,
		Satellite = 3,
		Dormant = 4,
	}

	public sealed class SimNPC : GlobalNPC
	{
		public override bool InstancePerEntity => true;

		public int FightId;
		public SimRole Role;

		public int PoolKey;

		public bool DeathSeen;

		public int DeathRuns;

		public bool ForcedAtEnd;

		public bool Updated;

		public static SimNPC Of(NPC npc)
		{
			if (npc == null || npc.type <= NPCID.None)
				return null;

			return npc.TryGetGlobalNPC(out SimNPC data) ? data : null;
		}

		public void CopyMembership(int fightId, SimRole role, int poolKey)
		{
			FightId = fightId;
			Role = role;
			PoolKey = poolKey;
		}

		public override void OnSpawn(NPC npc, IEntitySource source)
		{
			int fight = ClientSim.AllocFight;
			if (fight > 0 && SimContext.IsClient) {
				FightId = fight;
				Role = SimRole.Child;
			}
		}
	}

	public sealed class SimProjectile : GlobalProjectile
	{
		public override bool InstancePerEntity => true;

		public int FightId;

		public bool Handed;

		public static SimProjectile Of(Projectile projectile)
		{
			if (projectile == null || projectile.type <= ProjectileID.None)
				return null;

			return projectile.TryGetGlobalProjectile(out SimProjectile data) ? data : null;
		}

		public override void OnSpawn(Projectile projectile, IEntitySource source)
		{
			int fight = ClientSim.ProjAllocFight;
			if (fight > 0 && SimContext.IsClient)
				FightId = fight;
		}
	}

	public static class LocalSlots
	{
		public const int ServerFreeSlots = 12;
		public const int MinStart = 20;

		private static int start;

		public static int Start => start > 0 ? start : SimSettings.ReservedSlotStart;

		public static void Set(int value) => start = Math.Clamp(value, 1, Main.maxNPCs - 1);

		public static void Reset() => start = 0;

		public static int Compute(int configured)
		{
			int floor = Math.Min(MinStart, configured);
			int free = 0;
			for (int i = 0; i < configured; i++) {
				if (!Main.npc[i].active && ++free >= ServerFreeSlots)
					return Math.Clamp(i + 1, floor, configured);
			}
			return configured;
		}
	}

	public static class SimRules
	{
		private static bool CountedAsBoss(int type)
		{
			bool[] set = NPCID.Sets.ShouldBeCountedAsBoss;
			return type >= 0 && type < set.Length && set[type];
		}

		public static bool IsBossLike(NPC npc) => npc.boss || (CountedAsBoss(npc.type) && npc.defDamage > 0);

		public static bool IsCountedAsBossOnly(NPC npc) => !npc.boss && CountedAsBoss(npc.type);

		public static bool IsRootCandidate(NPC npc, IEntitySource source)
		{
			if (npc.friendly || npc.townNPC || npc.lifeMax <= 5)
				return false;

			if (npc.boss)
				return true;

			if (npc.defDamage <= 0 || npc.dontTakeDamage)
				return false;

			if (CountedAsBoss(npc.type))
				return source is not EntitySource_WorldEvent;

			return IsBossSummon(npc, source);
		}

		public static bool IsBossSummon(NPC npc, IEntitySource source) => !npc.boss && source is EntitySource_BossSpawn && HasBossIcon(npc);

		public const int DecoyLife = 5;

		public static bool IsDecoy(NPC npc) => npc.lifeMax <= DecoyLife;

		public static bool IsPart(NPC npc)
		{
			int type = npc.type;
			if (npc.friendly || npc.townNPC || IsDecoy(npc) || type <= 0)
				return false;

			if (type < NPCID.Sets.ProjectileNPC.Length && NPCID.Sets.ProjectileNPC[type])
				return false;

			return !(type < NPCID.Sets.CountsAsCritter.Length && NPCID.Sets.CountsAsCritter[type]);
		}

		public static bool OwnsLife(NPC npc) => npc.realLife < 0 || npc.realLife == npc.whoAmI;

		public static bool IsVulnerable(NPC npc) => !npc.dontTakeDamage && !npc.immortal;

		public static bool DeathSequenceStarted(NPC npc, int lifeBefore, bool vulnerableBefore)
			=> vulnerableBefore && lifeBefore > 1 && npc.life == 1 && !IsVulnerable(npc);

		private static readonly FieldInfo ActiveRangeXField = typeof(NPC).GetField("activeRangeX", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
		private static readonly FieldInfo ActiveRangeYField = typeof(NPC).GetField("activeRangeY", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);

		public static int ActiveRangeX => ActiveRangeXField?.GetValue(null) is int value ? value : (int)(NPC.sWidth * 2.1);

		public static int ActiveRangeY => ActiveRangeYField?.GetValue(null) is int value ? value : (int)(NPC.sHeight * 2.1);

		public const float ActiveRangeShare = 0.9f;

		public static bool WithinActiveRange(Vector2 center, Player player)
		{
			float rangeX = ActiveRangeX * ActiveRangeShare;
			float rangeY = ActiveRangeY * ActiveRangeShare;
			var area = new Rectangle((int)(center.X - rangeX), (int)(center.Y - rangeY), (int)(rangeX * 2f), (int)(rangeY * 2f));
			return area.Intersects(player.Hitbox);
		}

		public const int SyncNPCRange = 2500;

		public static bool GetsSyncNPC(NPC npc, int client)
		{
			if (npc.boss || npc.netAlways || npc.townNPC || !npc.active)
				return true;

			if ((npc.life <= 0 ? 0 : npc.netSkip) > 0)
				return true;

			Rectangle area = npc.getRect();
			area.Inflate(SyncNPCRange, SyncNPCRange);
			return Main.player[client].getRect().Intersects(area);
		}

		public static bool HasBossIcon(NPC npc)
		{
			int index = npc.GetBossHeadTextureIndex();
			try {
				NPCLoader.BossHeadSlot(npc, ref index);
			}
			catch {
			}
			return index >= 0;
		}
	}
}
