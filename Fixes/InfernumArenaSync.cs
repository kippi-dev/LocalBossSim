using System.IO;
using System.Reflection;
using Microsoft.Xna.Framework;
using Terraria.ModLoader;

namespace LocalBossSim.Fixes
{
	public class InfernumArenaSync : ModSystem
	{
		private static PropertyInfo archiveCenter;
		private static PropertyInfo providenceArena;

		public override void PostSetupContent()
		{
			if (!ModLoader.TryGetMod("InfernumMode", out Mod infernum))
				return;

			const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
			var worldSave = infernum.Code?.GetType("InfernumMode.Core.GlobalInstances.Systems.WorldSaveSystem");
			archiveCenter = worldSave?.GetProperty("ForbiddenArchiveCenter", flags);
			providenceArena = worldSave?.GetProperty("ProvidenceArena", flags);
			if (archiveCenter?.PropertyType != typeof(Point))
				archiveCenter = null;
			if (providenceArena?.PropertyType != typeof(Rectangle))
				providenceArena = null;
		}

		public override void Unload()
		{
			archiveCenter = null;
			providenceArena = null;
		}

		public override void NetSend(BinaryWriter writer)
		{
			Point center = archiveCenter?.GetValue(null) is Point point ? point : Point.Zero;
			Rectangle arena = providenceArena?.GetValue(null) is Rectangle rectangle ? rectangle : Rectangle.Empty;
			writer.Write(FixesConfig.Enabled);
			writer.Write(center.X);
			writer.Write(center.Y);
			writer.Write(arena.X);
			writer.Write(arena.Y);
			writer.Write(arena.Width);
			writer.Write(arena.Height);
		}

		public override void NetReceive(BinaryReader reader)
		{
			bool enabled = reader.ReadBoolean();
			var center = new Point(reader.ReadInt32(), reader.ReadInt32());
			var arena = new Rectangle(reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32());
			if (!enabled)
				return;

			archiveCenter?.SetValue(null, center);
			providenceArena?.SetValue(null, arena);
		}
	}
}
