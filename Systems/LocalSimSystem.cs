using LocalBossSim.Core;
using LocalBossSim.Hooks;
using Terraria.ModLoader;

namespace LocalBossSim.Systems
{
	public sealed class LocalSimSystem : ModSystem
	{
		public override void OnWorldLoad() => ResetSession();

		public override void OnWorldUnload() => ResetSession();

		private static void ResetSession()
		{
			SimContext.EnsureClean();
			ClientSim.Reset();
			ServerSim.Reset();
			SystemDrivers.Reset();
			LootDelivery.Reset();
			ChatHooks.ResetEcho();
		}

		public override void PreUpdateNPCs()
		{
			if (SimContext.IsClient)
				ClientSim.PreUpdateNPCs();
		}

		public override void PostUpdateEverything()
		{
			SimContext.EnsureClean();
			if (SimContext.IsServer)
				ServerSim.PostUpdate();
			else if (SimContext.IsClient) {
				ClientSim.PostUpdate();
				LootDelivery.Flush();
			}
		}
	}

	public sealed class LocalSimPlayer : ModPlayer
	{
		public override void OnEnterWorld()
		{
			if (SimContext.IsClient)
				Net.Send(Net.Begin(PacketType.RequestSync));
		}

		public override void PlayerDisconnect()
		{
			if (SimContext.IsServer)
				ServerSim.OnPlayerDisconnect(Player.whoAmI);
		}
	}
}
