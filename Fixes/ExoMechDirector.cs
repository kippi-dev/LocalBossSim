using System;
using System.Collections;
using System.IO;
using System.Reflection;
using LocalBossSim.Core;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;

namespace LocalBossSim.Fixes
{
	public sealed class ExoMechDirector : GlobalNPC
	{
		private static Type managerType;
		private static FieldInfo behaviorField;
		private static FieldInfo justSpawnedField;
		private static FieldInfo relationshipField;
		private static MethodInfo cloneMethod;
		private static MethodInfo onSpawnMethod;
		private static int artemisType = -1;
		private static int apolloType = -1;

		public override void Load()
		{
			if (!ModLoader.TryGetMod("WoTM", out Mod wotm) || wotm.Code == null)
				return;

			const BindingFlags instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
			const BindingFlags statics = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
			Type manager = wotm.Code.GetType("WoTM.Core.BehaviorOverrides.NPCOverrideGlobalManager");
			Type behavior = wotm.Code.GetType("WoTM.Core.BehaviorOverrides.NPCBehaviorOverride");
			behaviorField = manager?.GetField("BehaviorOverride", instance);
			justSpawnedField = manager?.GetField("justSpawned", instance);
			relationshipField = manager?.GetField("NPCOverrideRelationship", statics);
			cloneMethod = behavior?.GetMethod("Clone", BindingFlags.Instance | BindingFlags.Public, null, new[] { typeof(NPC) }, null);
			onSpawnMethod = behavior?.GetMethod("OnSpawn", BindingFlags.Instance | BindingFlags.Public, null, new[] { typeof(IEntitySource) }, null);
			if (behaviorField == null || relationshipField == null || cloneMethod == null || onSpawnMethod == null) {
				Unload();
				return;
			}
			managerType = manager;

			MethodInfo sendExtraAI = manager.GetMethod("SendExtraAI", BindingFlags.Instance | BindingFlags.Public, null, new[] { typeof(NPC), typeof(BitWriter), typeof(BinaryWriter) }, null);
			if (sendExtraAI != null)
				MonoModHooks.Modify(sendExtraAI, il => ReturnIf(il, nameof(SkipExtraAI), passNpc: true));

			foreach (string name in new[] { "WoTM.Content.NPCs.ExoMechs.ArtemisAndApollo.ExoTwinsStateManager", "WoTM.Content.NPCs.ExoMechs.ComboAttacks.ExoMechComboAttackManager" }) {
				MethodInfo postUpdateNPCs = wotm.Code.GetType(name)?.GetMethod("PostUpdateNPCs", BindingFlags.Instance | BindingFlags.Public, null, Type.EmptyTypes, null);
				if (postUpdateNPCs != null)
					MonoModHooks.Modify(postUpdateNPCs, il => ReturnIf(il, nameof(SkipMechDrivers), passNpc: false));
			}
		}

		public override void Unload()
		{
			managerType = null;
			behaviorField = null;
			justSpawnedField = null;
			relationshipField = null;
			cloneMethod = null;
			onSpawnMethod = null;
			artemisType = -1;
			apolloType = -1;
		}

		private static void ReturnIf(ILContext il, string condition, bool passNpc)
		{
			var cursor = new ILCursor(il);
			ILLabel run = cursor.DefineLabel();
			if (passNpc)
				cursor.Emit(OpCodes.Ldarg_1);
			cursor.Emit(OpCodes.Call, typeof(ExoMechDirector).GetMethod(condition, BindingFlags.Public | BindingFlags.Static));
			cursor.Emit(OpCodes.Brfalse, run);
			cursor.Emit(OpCodes.Ret);
			cursor.MarkLabel(run);
		}

		public static bool SkipExtraAI(NPC npc) => Main.netMode == NetmodeID.Server && ServerSim.IsProxy(npc);

		public static bool SkipMechDrivers()
		{
			if (Main.netMode != NetmodeID.Server || !FixesConfig.Enabled || relationshipField?.GetValue(null) is not IDictionary overrides)
				return false;

			return ServerSim.AnyRoot(npc => npc.boss && overrides.Contains(npc.type));
		}

		public override void OnSpawn(NPC npc, IEntitySource source)
		{
			if (Main.netMode != NetmodeID.Server || managerType == null || !npc.boss || !FixesConfig.Enabled)
				return;

			if (relationshipField.GetValue(null) is not IDictionary overrides || !overrides.Contains(npc.type))
				return;

			PairTwins(npc);
			foreach (GlobalNPC global in npc.Globals) {
				if (global.GetType() != managerType)
					continue;

				if (behaviorField.GetValue(global) != null)
					return;

				try {
					object created = cloneMethod.Invoke(overrides[npc.type], new object[] { npc });
					behaviorField.SetValue(global, created);
					onSpawnMethod.Invoke(created, new object[] { source });
					justSpawnedField?.SetValue(global, true);
				}
				catch (Exception) {
				}
				return;
			}
		}

		private static void PairTwins(NPC npc)
		{
			if (artemisType < 0) {
				artemisType = ModContent.TryFind("CalamityMod/Artemis", out ModNPC artemisNpc) ? artemisNpc.Type : 0;
				apolloType = ModContent.TryFind("CalamityMod/Apollo", out ModNPC apolloNpc) ? apolloNpc.Type : 0;
			}

			NPC artemis = npc.type == artemisType ? npc : npc.type == apolloType ? NewFrozenCopy(artemisType) : null;
			NPC apollo = npc.type == apolloType ? npc : npc.type == artemisType ? NewFrozenCopy(apolloType) : null;
			if (artemis == null || apollo == null || artemisType <= 0 || artemis.realLife >= 0)
				return;

			artemis.realLife = apollo.whoAmI;
		}

		private static NPC NewFrozenCopy(int type)
		{
			for (int i = 0; i < Main.maxNPCs; i++) {
				NPC other = Main.npc[i];
				if (other.active && other.type == type && ServerSim.IsNewProxy(other))
					return other;
			}
			return null;
		}
	}
}
