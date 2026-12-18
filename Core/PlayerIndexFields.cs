using System;
using System.Collections.Generic;
using Terraria;
using Terraria.ModLoader;

namespace LocalBossSim.Core
{
	internal static class PlayerIndexFields
	{
		public static readonly EntityShape ProjectileShape = new() {
			ModBaseType = "Terraria.ModLoader.ModProjectile",
			EntityGetter = "get_Projectile",
			EntityType = "Terraria.Projectile",
			ArrayFields = new[] { "ai", "localAI" },
			Slots = 3,
		};

		public static readonly EntityShape NpcShape = new() {
			ModBaseType = "Terraria.ModLoader.ModNPC",
			EntityGetter = "get_NPC",
			EntityType = "Terraria.NPC",
			ArrayFields = new[] { "ai", "localAI" },
			Slots = 4,
		};

		private static readonly Dictionary<int, IndexFieldReport> Projectiles = new();
		private static readonly Dictionary<int, IndexFieldReport> Npcs = new();

		public static void Unload()
		{
			Projectiles.Clear();
			Npcs.Clear();
		}

		public static void Translate(ref float value, int me)
		{
			if (value >= 0f && value < Main.maxPlayers && value == MathF.Floor(value))
				value = me;
		}

		public static void OnNewProjectile(ClientFight fight, int type, ref float ai0, ref float ai1, ref float ai2)
		{
			IndexFieldReport report = ProjectileReport(type);
			if (report == null || (report.Mask & 0b111) == 0)
				return;

			int me = ClientSim.TargetPlayer(fight);
			if ((report.Mask & 1) != 0)
				Translate(ref ai0, me);
			if ((report.Mask & 2) != 0)
				Translate(ref ai1, me);
			if ((report.Mask & 4) != 0)
				Translate(ref ai2, me);
		}

		private static IndexFieldReport ProjectileReport(int type)
		{
			if (Projectiles.TryGetValue(type, out var report))
				return report;

			ModProjectile template = ProjectileLoader.GetProjectile(type);
			report = template == null ? null : IndexFieldAnalysis.Analyze(template.GetType(), ProjectileShape);
			Projectiles[type] = report;
			return report;
		}

		internal static IndexFieldReport NpcReport(int type)
		{
			if (Npcs.TryGetValue(type, out var report))
				return report;

			ModNPC template = NPCLoader.GetNPC(type);
			report = template == null ? null : IndexFieldAnalysis.Analyze(template.GetType(), NpcShape);
			Npcs[type] = report;
			return report;
		}
	}
}
