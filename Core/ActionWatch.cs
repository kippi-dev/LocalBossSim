using System.Collections.Generic;
using System.Linq;
using Terraria;

namespace LocalBossSim.Core
{
	internal static class ActionWatch
	{
		private sealed class Watched
		{
			public ClientFight Fight;
			public int Slot;
			public NPC Npc;
			public float[] Ai;
			public float[] LocalAi;
			public ModState Arrays;
		}

		private static readonly List<Watched> Items = new();
		private static readonly Dictionary<(int fight, int slot), Dictionary<(string, string, int), StateChange>> Found = new();
		private static bool active;

		public static void Reset()
		{
			Items.Clear();
			Found.Clear();
			active = false;
		}

		public static void Begin(Player player)
		{
			active = false;
			if (!SimContext.IsClient || SimContext.Depth != 0 || !ClientSim.HasLiveSimulation || !(player.controlUseItem || player.itemAnimation > 0))
				return;

			Capture();
			active = Items.Count > 0;
		}

		public static void OnSimEnter()
		{
			if (active)
				Collect();
		}

		public static void OnSimExit()
		{
			if (active)
				Capture();
		}

		public static void End()
		{
			if (!active)
				return;

			active = false;
			Collect();
			Items.Clear();
			if (Found.Count == 0)
				return;

			foreach (var ((fightId, slot), values) in Found) {
				if (!values.Values.Any(c => c.Owner == null && c.Field == "ai"))
					continue;

				var changes = values.Values.ToList();
				var packet = Net.Begin(PacketType.BossAction);
				packet.Write(fightId);
				packet.Write((short)slot);
				StateChange.WriteAll(packet, changes);
				Net.Send(packet);
			}
			Found.Clear();
		}

		private static void Capture()
		{
			Items.Clear();
			foreach (ClientFight fight in ClientSim.AllFights) {
				if (fight.State != ClientFightState.Participant)
					continue;

				Add(fight, fight.RootIndex);
				foreach (int slot in fight.Satellites)
					Add(fight, slot);
			}
		}

		private static void Add(ClientFight fight, int slot)
		{
			if ((uint)slot >= (uint)Main.maxNPCs)
				return;

			NPC npc = Main.npc[slot];
			if (!ClientSim.TryGetLiveSim(npc, out var data, out var owner) || owner != fight || data.Role is not (SimRole.Root or SimRole.Satellite))
				return;

			Items.Add(new Watched {
				Fight = fight, Slot = slot, Npc = npc, Ai = (float[])npc.ai.Clone(), LocalAi = (float[])npc.localAI.Clone(), Arrays = ModState.Capture(npc, arraysOnly: true),
			});
		}

		private static void Collect()
		{
			foreach (var item in Items) {
				NPC npc = item.Npc;
				if (!ReferenceEquals(Main.npc[item.Slot], npc) || !npc.active)
					continue;

				for (int i = 0; i < NPC.maxAI; i++) {
					if (!npc.ai[i].Equals(item.Ai[i]))
						Note(item, new StateChange { Field = "ai", Index = i, Value = npc.ai[i] });
					if (!npc.localAI[i].Equals(item.LocalAi[i]))
						Note(item, new StateChange { Field = "localAI", Index = i, Value = npc.localAI[i] });
				}
				foreach (var change in item.Arrays.ArrayChanges(npc))
					Note(item, change);
			}
		}

		private static void Note(Watched item, StateChange change)
		{
			var key = (item.Fight.Id, item.Slot);
			if (!Found.TryGetValue(key, out var values))
				Found[key] = values = new Dictionary<(string, string, int), StateChange>();
			values[(change.Owner, change.Field, change.Index)] = change;
		}

		public static void Apply(NPC npc, IReadOnlyList<StateChange> changes)
		{
			foreach (var change in changes) {
				if (change.Owner != null) {
					ModState.ApplyChange(npc, change);
					continue;
				}

				float[] array = change.Field == "ai" ? npc.ai : change.Field == "localAI" ? npc.localAI : null;
				if (array != null && (uint)change.Index < (uint)array.Length)
					array[change.Index] = (float)change.Value;
			}
		}

		public static void OnRelay(int fightId, int slot, StateChange[] changes)
		{
			if (!ClientSim.TryGet(fightId, out var fight) || fight.State != ClientFightState.Participant || (uint)slot >= (uint)Main.maxNPCs)
				return;

			NPC npc = Main.npc[slot];
			if (ClientSim.TryGetLiveSim(npc, out var data, out var owner) && owner == fight && data.Role is (SimRole.Root or SimRole.Satellite))
				Apply(npc, changes);
		}
	}
}
