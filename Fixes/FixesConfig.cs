using System.ComponentModel;
using Terraria.ModLoader.Config;

namespace LocalBossSim.Fixes
{
	public class FixesConfig : ModConfig
	{
		public override ConfigScope Mode => ConfigScope.ServerSide;

		public static FixesConfig Instance;

		public static bool Enabled => Instance?.ModFixes ?? true;

		[DefaultValue(true)]
		public bool ModFixes;

		public override void OnLoaded() => Instance = this;
	}
}
