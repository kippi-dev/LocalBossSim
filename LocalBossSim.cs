using System.IO;
using LocalBossSim.Core;
using LocalBossSim.Hooks;
using Terraria.ModLoader;

namespace LocalBossSim
{
	public class LocalBossSim : Mod
	{
		public override void Load()
		{
			Net.Init(this);
			SystemDrivers.Init(this);

			EntityHooks.Register();
			NetHooks.Register();
			LoaderHooks.Register();
			ModNetHooks.Register(this);
			SystemHooks.Register();
			ChatHooks.Register();
		}

		public override void Unload()
		{
			ClientSim.Reset();
			ServerSim.Reset();
			ModNetHooks.Unload();
			ModState.ClearCache();
			PlayerIndexFields.Unload();
			SlotStatics.Unload();
			SystemDrivers.Unload();
			Net.Unload();
		}

		public override void HandlePacket(BinaryReader reader, int whoAmI) => Net.Handle(reader, whoAmI);
	}
}
