using System;
using System.Collections;
using System.Reflection;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace LocalBossSim.Fixes
{
	public class WallOfFleshTeleport : ModSystem
	{
		private static FieldInfo bossRushActive;
		private static FieldInfo bossRushStage;
		private static FieldInfo bosses;
		private static PropertyInfo currentlyFoughtBoss;
		private static FieldInfo anyBosses;
		private static MethodInfo underworldPosition;
		private static MethodInfo teleport;

		public override void PostSetupContent()
		{
			if (!ModLoader.TryGetMod("CalamityMod", out Mod calamity) || calamity.Code == null)
				return;

			const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
			Type bossRush = calamity.Code.GetType("CalamityMod.Events.BossRushEvent");
			Type calamityPlayer = calamity.Code.GetType("CalamityMod.CalPlayer.CalamityPlayer");
			bossRushActive = bossRush?.GetField("BossRushActive", flags);
			bossRushStage = bossRush?.GetField("BossRushStage", flags);
			bosses = bossRush?.GetField("Bosses", flags);
			currentlyFoughtBoss = bossRush?.GetProperty("CurrentlyFoughtBoss", flags);
			anyBosses = calamityPlayer?.GetField("areThereAnyDamnBosses", flags);
			underworldPosition = calamityPlayer?.GetMethod("GetUnderworldPosition", flags, null, new[] { typeof(Player) }, null);
			teleport = calamityPlayer?.GetMethod("ModTeleport", flags, null, new[] { typeof(Player), typeof(Vector2), typeof(bool), typeof(int) }, null);
			if (bossRushActive == null || bossRushStage == null || bosses == null || currentlyFoughtBoss == null || anyBosses == null || underworldPosition == null || teleport == null)
				Unload();
		}

		public override void Unload()
		{
			bossRushActive = null;
			bossRushStage = null;
			bosses = null;
			currentlyFoughtBoss = null;
			anyBosses = null;
			underworldPosition = null;
			teleport = null;
		}

		public override void PostUpdateEverything()
		{
			if (Main.netMode != NetmodeID.Server || teleport == null || Main.GameUpdateCount % 30 != 0 || !FixesConfig.Enabled)
				return;

			if (!(bool)bossRushActive.GetValue(null) || (bool)anyBosses.GetValue(null))
				return;

			int stage = (int)bossRushStage.GetValue(null);
			if (bosses.GetValue(null) is not IList list || stage < 0 || stage >= list.Count || (int)currentlyFoughtBoss.GetValue(null) != NPCID.WallofFlesh)
				return;

			foreach (Player player in Main.ActivePlayers) {
				if (player.dead || player.position.Y / 16f >= Main.maxTilesY - 205)
					continue;

				if (underworldPosition.Invoke(null, new object[] { player }) is Vector2 position)
					teleport.Invoke(null, new object[] { player, position, false, TeleportationStyleID.TeleportationPotion });
			}
		}
	}
}
