using System;
using LocalBossSim.Core;
using Terraria;
using Terraria.ID;
using Terraria.Localization;

namespace LocalBossSim.Hooks
{
	internal static class NetHooks
	{
		public static void Register()
		{
			On_NetMessage.SendData += SendData;
			On_MessageBuffer.GetData += GetData;
		}

		private static void SendData(On_NetMessage.orig_SendData orig, int msgType, int remoteClient, int ignoreClient, NetworkText text,
			int number, float number2, float number3, float number4, int number5, int number6, int number7)
		{
			int mode = Main.netMode;
			if (mode == NetmodeID.MultiplayerClient) {
				if (msgType == MessageID.SyncItem && number == Main.maxItems)
					LootDelivery.OnTempItemSent();
				if (ClientBlocks(msgType, number, number2))
					return;
			}
			else if (mode == NetmodeID.Server) {
				if (ServerBlocks(msgType, remoteClient, number))
					return;

				int narrowTo = -1, broadcastNpc = -1;
				if (msgType == MessageID.SyncNPC) {
					if (remoteClient >= 0)
						narrowTo = remoteClient;
					else if ((uint)number < (uint)Main.maxNPCs)
						broadcastNpc = number;
				}
				if (narrowTo != ModNetHooks.NarrowTo || broadcastNpc != ModNetHooks.BroadcastNpc) {
					int previousTo = ModNetHooks.NarrowTo;
					int previousNpc = ModNetHooks.BroadcastNpc;
					ModNetHooks.NarrowTo = narrowTo;
					ModNetHooks.BroadcastNpc = broadcastNpc;
					try {
						orig(msgType, remoteClient, ignoreClient, text, number, number2, number3, number4, number5, number6, number7);
					}
					finally {
						ModNetHooks.NarrowTo = previousTo;
						ModNetHooks.BroadcastNpc = previousNpc;
					}
					return;
				}
			}

			orig(msgType, remoteClient, ignoreClient, text, number, number2, number3, number4, number5, number6, number7);
		}

		private static bool ClientBlocks(int msgType, int number, float number2)
		{
			switch (msgType) {
				case MessageID.SyncNPC:
				case MessageID.DamageNPC:
				case MessageID.AddNPCBuff:
				case MessageID.NPCBuffs:
					return (uint)number < (uint)Main.maxNPCs && ClientSim.IsProtectedNpcSlot(number);

				case MessageID.SyncProjectile:
					return (uint)number < (uint)Main.maxProjectiles && ClientSim.TryGetSimProjectile(Main.projectile[number], out _);

				case MessageID.KillProjectile: {
					int owner = (int)number2;
					for (int i = 0; i < Main.maxProjectiles; i++) {
						Projectile p = Main.projectile[i];
						if (p.active && p.owner == owner && p.identity == number && ClientSim.TryGetSimProjectile(p, out _))
							return true;
					}
					return false;
				}
			}
			return false;
		}

		private static bool ServerBlocks(int msgType, int remoteClient, int number)
		{
			if (msgType != MessageID.SyncNPC && msgType != MessageID.NPCBuffs && msgType != MessageID.DamageNPC)
				return false;

			if ((uint)number >= (uint)Main.maxNPCs || !ServerSim.TryGetByIndex(number, out var fight))
				return false;

			return msgType != MessageID.SyncNPC || !(ServerSim.SyncAllowed || fight.AnnounceWindow || remoteClient >= 0 || !Main.npc[number].active);
		}

		private static void GetData(On_MessageBuffer.orig_GetData orig, MessageBuffer self, int start, int length, out int messageType)
		{
			byte type = self.readBuffer[start];
			int mode = Main.netMode;

			if (mode == NetmodeID.MultiplayerClient) {
				if (type == MessageID.NetModules) {
					ChatHooks.FromNetwork = true;
					try {
						orig(self, start, length, out messageType);
					}
					finally {
						ChatHooks.FromNetwork = false;
					}
					return;
				}

				switch (type) {
					case MessageID.SyncNPC:
					case MessageID.DamageNPC:
					case MessageID.AddNPCBuff:
					case MessageID.NPCBuffs:
						if (ClientDropsNpcPacket(type, BitConverter.ToInt16(self.readBuffer, start + 1))) {
							messageType = type;
							return;
						}
						break;

					case MessageID.SyncProjectile:
					case MessageID.KillProjectile: {
						int identity = BitConverter.ToInt16(self.readBuffer, start + 1);
						int owner = type == MessageID.SyncProjectile ? self.readBuffer[start + 19] : self.readBuffer[start + 3];
						int masked = MaskSimProjectile(owner, identity);
						try {
							orig(self, start, length, out messageType);
						}
						finally {
							if (masked >= 0)
								Main.projectile[masked].identity = identity;
						}
						if (type == MessageID.SyncProjectile && owner == Main.myPlayer)
							LootDelivery.OnOwnProjectileReceived(identity);
						return;
					}
				}
			}
			else if (mode == NetmodeID.Server) {
				if (type == MessageID.DamageNPC || type == MessageID.AddNPCBuff) {
					int index = BitConverter.ToInt16(self.readBuffer, start + 1);
					if (((uint)index < (uint)Main.maxNPCs && ServerSim.TryGetByIndex(index, out _)) || ServerDropsLocalSlotPacket(index)) {
						messageType = type;
						return;
					}
				}
			}

			orig(self, start, length, out messageType);
		}

		private static bool ServerDropsLocalSlotPacket(int index)
		{
			return ServerSim.ReservationActive && index >= LocalSlots.Start && index < Main.maxNPCs && !Main.npc[index].active;
		}

		private static bool ClientDropsNpcPacket(byte type, int index)
		{
			if ((uint)index >= (uint)Main.maxNPCs)
				return false;

			GuardMode guard = ClientSim.GuardOf(index);
			if (guard == GuardMode.Pending)
				return type != MessageID.SyncNPC;

			if (guard == GuardMode.Dormant)
				return true;

			if (!ClientSim.TryGetSim(Main.npc[index], out _, out var fight))
				return false;

			if (type == MessageID.SyncNPC)
				ClientSim.OnServerUpdateDropped(fight, index);
			return true;
		}

		private static int MaskSimProjectile(int owner, int identity)
		{
			for (int i = 0; i < Main.maxProjectiles; i++) {
				Projectile p = Main.projectile[i];
				if (!p.active || p.owner != owner || p.identity != identity)
					continue;

				if (!ClientSim.TryGetSimProjectile(p, out _))
					return -1;

				p.identity = -1;
				return i;
			}
			return -1;
		}
	}
}
