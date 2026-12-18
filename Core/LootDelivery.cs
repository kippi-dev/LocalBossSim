using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;

namespace LocalBossSim.Core
{
	public static class LootDelivery
	{
		private struct Pending
		{
			public Item Item;
			public Rectangle Area;
			public bool NoGrabDelay;
		}

		private static readonly List<Pending> Queue = new();
		private static readonly bool[] UsedIdentities = new bool[Main.maxProjectiles];

		public static void Reset() => Queue.Clear();

		public static void OnServerProjectile(int index, IEntitySource source)
		{
			if ((uint)index >= (uint)Main.maxProjectiles || source is not EntitySource_Parent { Entity: NPC })
				return;

			Projectile projectile = Main.projectile[index];
			int owner = projectile.owner;
			if (!projectile.active || (uint)owner >= (uint)Main.maxPlayers || owner == Main.myPlayer || !Main.player[owner].active
				|| !Netplay.Clients[owner].IsConnected())
				return;

			int identity = FreeIdentity(owner, index);
			if (identity < 0)
				return;

			int before = projectile.identity;
			projectile.identity = identity;
			if (ProjectileID.Sets.NeedsUUID[projectile.type] && projectile.projUUID == before) {
				projectile.projUUID = identity;
				Main.projectileIdentity[owner, identity] = index;
			}

			NetMessage.SendData(MessageID.SyncProjectile, -1, -1, null, index);
		}

		private static int FreeIdentity(int owner, int self)
		{
			Array.Clear(UsedIdentities);
			for (int i = 0; i < Main.maxProjectiles; i++) {
				Projectile other = Main.projectile[i];
				if (i != self && other.active && other.owner == owner && (uint)other.identity < (uint)Main.maxProjectiles)
					UsedIdentities[other.identity] = true;
			}

			for (int identity = Main.maxProjectiles - 1; identity >= 0; identity--) {
				if (!UsedIdentities[identity])
					return identity;
			}
			return -1;
		}

		public static void OnLootItems(int sender, BinaryReader reader)
		{
			int count = reader.ReadByte();
			for (int n = 0; n < count; n++) {
				var item = new Item();
				ItemIO.Receive(item, reader, readStack: true);
				var area = new Rectangle(reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt16(), reader.ReadInt16());
				bool noGrabDelay = reader.ReadBoolean();
				if ((uint)sender >= (uint)Main.maxPlayers || !Main.player[sender].active || item.IsAir || item.type >= ItemLoader.ItemCount)
					continue;

				area.X = Math.Clamp(area.X, 0, Main.maxTilesX * 16 - 16);
				area.Y = Math.Clamp(area.Y, 0, Main.maxTilesY * 16 - 16);
				int index = Item.NewItem(new EntitySource_Sync(), area.X, area.Y, Math.Max(1, area.Width), Math.Max(1, area.Height), item, noBroadcast: true, noGrabDelay: noGrabDelay);
				if ((uint)index >= (uint)Main.maxItems)
					continue;

				Main.timeItemSlotCannotBeReusedFor[index] = 54000;
				NetMessage.SendData(MessageID.InstancedItem, sender, -1, null, index);
				Main.item[index].active = false;
			}
		}

		public static void OnOwnProjectileReceived(int identity)
		{
			for (int i = 0; i < Main.maxProjectiles; i++) {
				Projectile projectile = Main.projectile[i];
				if (!projectile.active || projectile.owner != Main.myPlayer || projectile.identity != identity || ClientSim.TryGetSimProjectile(projectile, out _))
					continue;

				var data = SimProjectile.Of(projectile);
				if (data != null)
					data.Handed = true;
				return;
			}
		}

		public static bool IsLoot(IEntitySource source, bool inSim)
		{
			if (source is not EntitySource_Parent parent)
				return false;

			if (inSim)
				return true;

			return parent.Entity is Projectile projectile && projectile.active && projectile.owner == Main.myPlayer && SimProjectile.Of(projectile)?.Handed == true;
		}

		public static void Capture(Item before, Rectangle area, bool noGrabDelay)
		{
			Item item = Main.item[Main.maxItems];
			if (ReferenceEquals(item, before) || item == null || !item.active || item.IsAir)
				return;

			Queue.Add(new Pending { Item = item, Area = area, NoGrabDelay = noGrabDelay });
		}

		public static void OnTempItemSent()
		{
			Item temp = Main.item[Main.maxItems];
			for (int i = Queue.Count - 1; i >= 0; i--) {
				if (ReferenceEquals(Queue[i].Item, temp))
					Queue.RemoveAt(i);
			}
		}

		public static void Flush()
		{
			if (Queue.Count == 0)
				return;

			Queue.RemoveAll(pending => !pending.Item.active || pending.Item.IsAir);
			int sent = 0;
			while (sent < Queue.Count) {
				int count = Math.Min(Queue.Count - sent, byte.MaxValue);
				var packet = Net.Begin(PacketType.LootItem);
				packet.Write((byte)count);
				for (int i = sent; i < sent + count; i++) {
					Pending pending = Queue[i];
					ItemIO.Send(pending.Item, packet, writeStack: true);
					packet.Write(pending.Area.X);
					packet.Write(pending.Area.Y);
					packet.Write((short)Math.Clamp(pending.Area.Width, 0, short.MaxValue));
					packet.Write((short)Math.Clamp(pending.Area.Height, 0, short.MaxValue));
					packet.Write(pending.NoGrabDelay);
				}
				Net.Send(packet);
				sent += count;
			}
			Queue.Clear();
		}
	}
}
