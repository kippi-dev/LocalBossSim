using System;
using Terraria;

namespace LocalBossSim.Core
{
	public static class PacketShield
	{
		private static readonly NPC[] Saved = new NPC[Main.maxNPCs];
		private static readonly NPC[] Decoys = new NPC[Main.maxNPCs];
		private static readonly ModState[] Baselines = new ModState[Main.maxNPCs];
		private static readonly int[] Swapped = new int[Main.maxNPCs];
		private static int swappedCount;
		private static int depth;

		public static void Reset()
		{
			Array.Clear(Saved);
			Array.Clear(Decoys);
			Array.Clear(Baselines);
			swappedCount = 0;
			depth = 0;
		}

		public static void Enter()
		{
			if (depth++ > 0)
				return;

			swappedCount = 0;
			for (int i = 0; i < Main.maxNPCs; i++) {
				NPC npc = Main.npc[i];
				if (!npc.active || ClientSim.GuardOf(i) != GuardMode.None || !ClientSim.TryGetLiveSim(npc, out var data, out var fight))
					continue;

				NPC decoy;
				try {
					decoy = DecoyFor(i, npc, data, fight);
				}
				catch (Exception) {
					Decoys[i] = null;
					Baselines[i] = null;
					continue;
				}
				if (decoy == null)
					continue;

				Saved[i] = npc;
				Main.npc[i] = decoy;
				Swapped[swappedCount++] = i;
			}
		}

		public static void Exit()
		{
			if (--depth > 0)
				return;

			for (int k = 0; k < swappedCount; k++) {
				int i = Swapped[k];
				NPC inSlot = Main.npc[i];
				NPC original = Saved[i];
				Main.npc[i] = original;
				Saved[i] = null;
				bool written;
				try {
					written = WrittenTo(i, original, inSlot);
				}
				catch (Exception) {
					written = true;
				}
				if (written) {
					Decoys[i] = null;
					Baselines[i] = null;
				}
			}
			swappedCount = 0;
		}

		private static NPC DecoyFor(int index, NPC npc, SimNPC data, ClientFight fight)
		{
			NPC decoy = Decoys[index];
			if (decoy == null || decoy.type != npc.type) {
				decoy = Create(index, npc.type);
				Decoys[index] = decoy;
				Baselines[index] = null;
				if (decoy == null)
					return null;
			}

			SimNPC.Of(decoy)?.CopyMembership(fight.Id, SimRole.Dormant, 0);
			if (Baselines[index] == null && Watched(data))
				Baselines[index] = ModState.Capture(decoy);

			CopyVanilla(npc, decoy, index);
			return decoy;
		}

		private static bool Watched(SimNPC data) => data.Role == SimRole.Root || data.Role == SimRole.Satellite || data.PoolKey != 0;

		private static NPC Create(int index, int type)
		{
			try {
				var decoy = new NPC { whoAmI = index };
				decoy.SetDefaults(type);
				decoy.whoAmI = index;
				return decoy;
			}
			catch (Exception) {
				return null;
			}
		}

		private static void CopyVanilla(NPC from, NPC to, int index)
		{
			to.whoAmI = index;
			to.active = true;
			to.netID = from.netID;
			to.position = from.position;
			to.velocity = from.velocity;
			to.width = from.width;
			to.height = from.height;
			to.life = from.life;
			to.lifeMax = from.lifeMax;
			to.realLife = from.realLife;
			to.target = from.target;
			to.direction = from.direction;
			to.spriteDirection = from.spriteDirection;
			to.boss = from.boss;
			to.friendly = from.friendly;
			to.dontTakeDamage = from.dontTakeDamage;
			to.alpha = from.alpha;
			to.scale = from.scale;
			to.rotation = from.rotation;
			to.timeLeft = from.timeLeft;
			Array.Copy(from.ai, to.ai, NPC.maxAI);
			Array.Copy(from.localAI, to.localAI, NPC.maxAI);
		}

		private static bool WrittenTo(int index, NPC original, NPC inSlot)
		{
			NPC decoy = Decoys[index];
			if (!ReferenceEquals(inSlot, decoy) || VanillaChanged(original, decoy))
				return true;

			return Baselines[index] != null && Baselines[index].Differs(decoy);
		}

		private static bool VanillaChanged(NPC before, NPC after)
		{
			if (before.active != after.active || before.life != after.life || before.lifeMax != after.lifeMax || before.realLife != after.realLife
				|| before.target != after.target || before.dontTakeDamage != after.dontTakeDamage || before.position != after.position || before.velocity != after.velocity)
				return true;

			for (int i = 0; i < NPC.maxAI; i++) {
				if (!before.ai[i].Equals(after.ai[i]) || !before.localAI[i].Equals(after.localAI[i]))
					return true;
			}
			return false;
		}
	}
}
