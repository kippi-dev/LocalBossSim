using System;
using System.Collections.Generic;
using System.Reflection;
using LocalBossSim.Core;
using Terraria;
using Terraria.ModLoader;
using Terraria.ModLoader.Core;
using HookKind = LocalBossSim.Core.SystemDrivers.HookKind;

namespace LocalBossSim.Hooks
{
	internal static class SystemHooks
	{
		private delegate void Orig();
		private delegate void Hook(Orig orig);

		private static readonly FieldInfo[] HookLists = new FieldInfo[3];
		private static FieldInfo instancesField;
		private static readonly List<NPC> Unstarted = new();

		public static void Register()
		{
			const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
			instancesField = typeof(HookList<ModSystem>).GetField("defaultInstances", BindingFlags.NonPublic | BindingFlags.Instance);
			HookLists[(int)HookKind.PreUpdateEntities] = typeof(SystemLoader).GetField("HookPreUpdateEntities", flags);
			HookLists[(int)HookKind.PreUpdateNPCs] = typeof(SystemLoader).GetField("HookPreUpdateNPCs", flags);
			HookLists[(int)HookKind.PostUpdateNPCs] = typeof(SystemLoader).GetField("HookPostUpdateNPCs", flags);

			Add(nameof(SystemLoader.PreUpdateEntities), orig => Run(HookKind.PreUpdateEntities, orig));
			Add(nameof(SystemLoader.PreUpdateNPCs), orig => Run(HookKind.PreUpdateNPCs, orig));
			Add(nameof(SystemLoader.PostUpdateNPCs), orig => Run(HookKind.PostUpdateNPCs, orig));
		}

		private static void Add(string name, Hook hook)
		{
			MethodInfo method = typeof(SystemLoader).GetMethod(name, BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null)
				?? throw new InvalidOperationException($"SystemLoader.{name}: method not found with the expected signature");
			MonoModHooks.Add(method, hook);
		}

		private static ModSystem[] SystemsOf(HookKind kind)
		{
			FieldInfo list = HookLists[(int)kind];
			return list != null && instancesField != null && list.GetValue(null) is HookList<ModSystem> hookList ? instancesField.GetValue(hookList) as ModSystem[] : null;
		}

		private static void Run(HookKind kind, Orig orig)
		{
			if (kind == HookKind.PreUpdateEntities)
				SimContext.EnsureClean();

			bool live = SimContext.IsClient && ClientSim.HasLiveSimulation;
			Unstarted.Clear();
			if (SimContext.IsClient)
				ClientSim.CollectUnstarted(Unstarted);
			ModSystem[] systems = live || Unstarted.Count > 0 ? SystemsOf(kind) : null;
			if (systems == null) {
				SystemDrivers.Idle();
				using (live ? SimContext.EnterView() : default)
					RunGuarded(kind, orig);
				return;
			}

			if (!live) {
				SystemDrivers.Idle();
				bool guardedOnly = kind == HookKind.PostUpdateNPCs;
				if (guardedOnly)
					DeferredWriteGuard.Before();
				try {
					foreach (ModSystem system in systems)
						SystemDrivers.CallBeforeStart(kind, system, Unstarted);
				}
				finally {
					if (guardedOnly)
						DeferredWriteGuard.After();
				}
				return;
			}

			using (SimContext.EnterView()) {
				List<ModSystem> drivers = null;
				bool guarded = kind == HookKind.PostUpdateNPCs;
				if (guarded)
					DeferredWriteGuard.Before();
				try {
					SystemDrivers.BeginPass();
					foreach (ModSystem system in systems) {
						if (guarded && SystemDrivers.IsDriver(system, kind))
							(drivers ??= new List<ModSystem>()).Add(system);
						else
							SystemDrivers.Call(kind, system, Unstarted);
					}
				}
				finally {
					if (guarded)
						DeferredWriteGuard.After();
				}

				if (drivers != null) {
					foreach (ModSystem system in drivers)
						SystemDrivers.Call(kind, system, Unstarted);
				}
			}
		}

		private static void RunGuarded(HookKind kind, Orig orig)
		{
			if (kind != HookKind.PostUpdateNPCs) {
				orig();
				return;
			}

			try {
				DeferredWriteGuard.Before();
				orig();
			}
			finally {
				DeferredWriteGuard.After();
			}
		}
	}
}
