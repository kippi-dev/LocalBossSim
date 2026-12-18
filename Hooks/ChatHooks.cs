using LocalBossSim.Core;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.Chat;
using Terraria.ID;
using Terraria.Localization;

namespace LocalBossSim.Hooks
{
	internal static class ChatHooks
	{
		public static bool FromNetwork;

		public static int PredictingNpc = -1;

		private static readonly ChatEcho Echo = new(600);

		public static void Register()
		{
			On_ChatHelper.BroadcastChatMessageAs += BroadcastChatMessageAs;
			On_ChatHelper.DisplayMessage += DisplayMessage;
		}

		public static void ResetEcho()
		{
			Echo.Clear();
			PredictingNpc = -1;
		}

		private static void BroadcastChatMessageAs(On_ChatHelper.orig_BroadcastChatMessageAs orig, byte messageAuthor, NetworkText text, Color color, int excludedPlayer)
		{
			if (PredictingNpc >= 0 && Main.netMode == NetmodeID.MultiplayerClient && !Main.dedServ && excludedPlayer != Main.myPlayer && text != null
				&& Echo.OnPrediction(text.ToString(), color.PackedValue, messageAuthor, Main.GameUpdateCount) != ChatEcho.Verdict.Show)
				return;

			orig(messageAuthor, text, color, excludedPlayer);
		}

		private static void DisplayMessage(On_ChatHelper.orig_DisplayMessage orig, NetworkText text, Color color, byte messageAuthor)
		{
			if (FromNetwork && Main.netMode == NetmodeID.MultiplayerClient && text != null
				&& Echo.OnServer(text.ToString(), color.PackedValue, messageAuthor, Main.GameUpdateCount) == ChatEcho.Verdict.ShownByPrediction)
				return;

			orig(text, color, messageAuthor);
		}
	}
}
