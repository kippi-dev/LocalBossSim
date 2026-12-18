using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ModLoader;

namespace LocalBossSim.Core
{
	public static class SystemDrivers
	{
		public enum HookKind : byte
		{
			PreUpdateEntities = 0,
			PreUpdateNPCs = 1,
			PostUpdateNPCs = 2,
		}

		private const int DriverStreak = 10;

		private sealed class State
		{
			public int Streak;
			public bool Driver;
			public int FightId;
		}

		private static readonly Dictionary<(ModSystem, HookKind), State> States = new();

		private static readonly List<int> SimNpcs = new();
		private static readonly NPC[] Seen = new NPC[Main.maxNPCs + 1];
		private static readonly Vector2[] Positions = new Vector2[Main.maxNPCs + 1];
		private static readonly Vector2[] Velocities = new Vector2[Main.maxNPCs + 1];

		private static Mod own;

		public static void Init(Mod mod) => own = mod;

		public static void Unload()
		{
			own = null;
			Reset();
		}

		public static void Reset()
		{
			States.Clear();
			SimNpcs.Clear();
			Array.Clear(Seen);
		}

		public static void Idle()
		{
			if (States.Count > 0)
				Reset();
		}

		public static bool IsDriver(ModSystem system, HookKind kind) => States.TryGetValue((system, kind), out var state) && state.Driver;

		public static void BeginPass()
		{
			SimNpcs.Clear();
			for (int i = 0; i < Main.maxNPCs; i++) {
				NPC npc = Main.npc[i];
				if (npc.active && ClientSim.TryGetLiveSim(npc, out _, out _))
					SimNpcs.Add(i);
			}
			Refresh();
		}

		private static void Refresh()
		{
			foreach (int i in SimNpcs) {
				NPC npc = Main.npc[i];
				Seen[i] = npc;
				Positions[i] = npc.position;
				Velocities[i] = npc.velocity;
			}
		}

		public static void Call(HookKind kind, ModSystem system, List<NPC> unstarted)
		{
			if (system.Mod == own) {
				Invoke(kind, system);
				Refresh();
				return;
			}

			if (!States.TryGetValue((system, kind), out var state))
				States[(system, kind)] = state = new State();

			if (state.Driver) {
				if (ClientSim.TryGet(state.FightId, out var fight) && (fight.State == ClientFightState.Participant || fight.State == ClientFightState.Ending)) {
					using (SimContext.EnterSim(state.FightId, SubjectKind.None, -1))
						InvokeHiding(kind, system, unstarted);
					Refresh();
					return;
				}

				state.Driver = false;
				state.Streak = 0;
			}

			InvokeHiding(kind, system, unstarted);

			int movedFight = 0;
			foreach (int i in SimNpcs) {
				NPC npc = Main.npc[i];
				if (!ReferenceEquals(npc, Seen[i]) || !npc.active)
					continue;

				if (movedFight == 0 && (npc.position != Positions[i] || npc.velocity != Velocities[i]) && ClientSim.TryGetLiveSim(npc, out var data, out _))
					movedFight = data.FightId;
				Positions[i] = npc.position;
				Velocities[i] = npc.velocity;
			}

			state.Streak = movedFight != 0 ? state.Streak + 1 : 0;
			if (state.Streak >= DriverStreak) {
				state.Driver = true;
				state.FightId = movedFight;
			}
		}

		public static void CallBeforeStart(HookKind kind, ModSystem system, List<NPC> unstarted)
		{
			if (system.Mod == own)
				Invoke(kind, system);
			else
				InvokeHiding(kind, system, unstarted);
		}

		private static void InvokeHiding(HookKind kind, ModSystem system, List<NPC> unstarted)
		{
			if (unstarted.Count == 0) {
				Invoke(kind, system);
				return;
			}

			foreach (NPC npc in unstarted)
				npc.active = false;
			try {
				Invoke(kind, system);
			}
			finally {
				foreach (NPC npc in unstarted)
					npc.active = true;
			}
		}

		private static void Invoke(HookKind kind, ModSystem system)
		{
			switch (kind) {
				case HookKind.PreUpdateEntities:
					system.PreUpdateEntities();
					break;
				case HookKind.PreUpdateNPCs:
					system.PreUpdateNPCs();
					break;
				default:
					system.PostUpdateNPCs();
					break;
			}
		}
	}
}
