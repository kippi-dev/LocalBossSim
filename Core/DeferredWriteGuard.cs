using System;
using System.Collections.Generic;
using Terraria;

namespace LocalBossSim.Core
{
	public static class DeferredWriteGuard
	{
		private struct Guarded
		{
			public NPC Npc;
			public ModState State;
			public int RealLife;
		}

		private static readonly List<Guarded> Items = new();
		private static readonly Action<NPC> AddItem = Add;
		private static int depth;

		public static void Reset()
		{
			Items.Clear();
			depth = 0;
		}

		public static void Before()
		{
			if (depth++ > 0)
				return;

			Items.Clear();
			try {
				if (SimContext.IsClient)
					ClientSim.ForEachGuarded(AddItem);
				else if (SimContext.IsServer)
					ServerSim.ForEachGuarded(AddItem);
			}
			catch (Exception) {
				Items.Clear();
			}
		}

		private static void Add(NPC npc) => Items.Add(new Guarded { Npc = npc, State = ModState.Capture(npc), RealLife = npc.realLife });

		public static void After()
		{
			if (--depth > 0)
				return;

			foreach (var item in Items) {
				NPC npc = item.Npc;
				if (!npc.active)
					continue;

				try {
					npc.realLife = item.RealLife;
					item.State.RestoreTo(npc);
				}
				catch (Exception) {
				}
			}
			Items.Clear();
		}
	}
}
