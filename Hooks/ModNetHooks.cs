using System;
using System.IO;
using System.Reflection;
using LocalBossSim.Core;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace LocalBossSim.Hooks
{
	internal static class ModNetHooks
	{
		private delegate void HandleModPacketOrig(BinaryReader reader, int whoAmI, int len);
		private delegate void HandleModPacketHook(HandleModPacketOrig orig, BinaryReader reader, int whoAmI, int len);

		private delegate void SendOrig(ModPacket self, int toClient, int ignoreClient);
		private delegate void SendHook(SendOrig orig, ModPacket self, int toClient, int ignoreClient);

		private static Mod own;
		private static Func<int> netModCount;
		private static Func<int, Mod> getMod;

		public static int NarrowTo = -1;

		public static int BroadcastNpc = -1;

		private static readonly bool[] Recipients = new bool[Main.maxPlayers + 1];

		public static void Register(Mod mod)
		{
			own = mod;
			const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
			MethodInfo count = typeof(ModNet).GetProperty("NetModCount", flags)?.GetGetMethod(true);
			MethodInfo lookup = typeof(ModNet).GetMethod("GetMod", flags, null, new[] { typeof(int) }, null);
			if (count != null && lookup != null) {
				netModCount = count.CreateDelegate<Func<int>>();
				getMod = lookup.CreateDelegate<Func<int, Mod>>();
			}

			MethodInfo handle = typeof(ModNet).GetMethod("HandleModPacket", flags, null, new[] { typeof(BinaryReader), typeof(int), typeof(int) }, null);
			if (handle == null || getMod == null)
				throw new InvalidOperationException("ModNet.HandleModPacket: method or mod lookup not found with the expected signature");
			MonoModHooks.Add(handle, (HandleModPacketHook)HandleModPacket);

			MethodInfo send = typeof(ModPacket).GetMethod("Send", BindingFlags.Instance | BindingFlags.Public, null, new[] { typeof(int), typeof(int) }, null)
				?? throw new InvalidOperationException("ModPacket.Send: method not found with the expected signature");
			MonoModHooks.Add(send, (SendHook)Send);
		}

		public static void Unload()
		{
			own = null;
			netModCount = null;
			getMod = null;
			NarrowTo = -1;
			BroadcastNpc = -1;
		}

		private static void HandleModPacket(HandleModPacketOrig orig, BinaryReader reader, int whoAmI, int len)
		{
			Mod mod = SimContext.IsClient && ClientSim.HasLiveSimulation ? PeekMod(reader) : null;
			if (mod == null || mod == own) {
				orig(reader, whoAmI, len);
				return;
			}

			try {
				PacketShield.Enter();
				orig(reader, whoAmI, len);
			}
			finally {
				PacketShield.Exit();
			}
		}

		private static Mod PeekMod(BinaryReader reader)
		{
			try {
				Stream stream = reader.BaseStream;
				long position = stream.Position;
				int id = netModCount() < 256 ? reader.ReadByte() : reader.ReadInt16();
				stream.Position = position;
				return getMod(id);
			}
			catch (Exception) {
				return null;
			}
		}

		private static void Send(SendOrig orig, ModPacket self, int toClient, int ignoreClient)
		{
			if (toClient < 0 && Main.netMode == NetmodeID.Server) {
				if (NarrowTo >= 0) {
					if (ignoreClient == NarrowTo)
						return;
					orig(self, NarrowTo, -1);
					return;
				}

				if (BroadcastNpc >= 0 && SendToSyncRecipients(orig, self, ignoreClient))
					return;
			}

			orig(self, toClient, ignoreClient);
		}

		private static bool SendToSyncRecipients(SendOrig orig, ModPacket self, int ignoreClient)
		{
			NPC npc = Main.npc[BroadcastNpc];
			bool skipped = false;
			for (int c = 0; c < Recipients.Length; c++) {
				Recipients[c] = false;
				if (c == ignoreClient || !Netplay.Clients[c].IsConnected() || !NetMessage.buffer[c].broadcast)
					continue;

				if (SimRules.GetsSyncNPC(npc, c))
					Recipients[c] = true;
				else
					skipped = true;
			}
			if (!skipped)
				return false;
			for (int c = 0; c < Recipients.Length; c++) {
				if (Recipients[c])
					orig(self, c, -1);
			}
			return true;
		}
	}
}
