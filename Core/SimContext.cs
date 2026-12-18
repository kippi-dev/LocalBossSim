using System;
using Terraria;
using Terraria.ID;

namespace LocalBossSim.Core
{
	public enum FrameKind : byte
	{
		Real = 0,
		Sim = 1,
		View = 2,
	}

	public enum SubjectKind : byte
	{
		None = 0,
		NPC = 1,
		Projectile = 2,
	}

	public struct SimFrame
	{
		public FrameKind Kind;
		public int FightId;
		public SubjectKind Subject;
		public int SubjectIndex;
	}

	public static class SimContext
	{
		private const int MaxDepth = 64;

		private static readonly SimFrame[] Frames = new SimFrame[MaxDepth];
		private static int depth;

		private static bool netMasked;
		private static bool playersHidden;
		private static int savedNetMode;
		private static int savedActivePlayers;
		private static readonly bool[] HiddenByMask = new bool[Main.maxPlayers + 1];

		public static int StandInPlayer = -1;

		public static int Depth => depth;

		public static int RealNetMode => netMasked ? savedNetMode : Main.netMode;
		public static bool IsClient => RealNetMode == NetmodeID.MultiplayerClient;
		public static bool IsServer => RealNetMode == NetmodeID.Server;

		public static bool InSim => depth > 0 && Frames[depth - 1].Kind == FrameKind.Sim;
		public static int CurrentFightId => InSim ? Frames[depth - 1].FightId : 0;
		public static SimFrame Top => depth > 0 ? Frames[depth - 1] : default;

		public readonly struct Scope : IDisposable
		{
			private readonly bool pushed;

			internal Scope(bool pushed)
			{
				this.pushed = pushed;
			}

			public void Dispose()
			{
				if (pushed)
					Pop();
			}
		}

		public static Scope EnterSim(int fightId, SubjectKind subject, int subjectIndex)
		{
			if (fightId <= 0 || !IsClient)
				return default;

			return Push(new SimFrame { Kind = FrameKind.Sim, FightId = fightId, Subject = subject, SubjectIndex = subjectIndex });
		}

		public static Scope EnterReal()
		{
			if (depth == 0)
				return default;

			return Push(new SimFrame { Kind = FrameKind.Real });
		}

		public static Scope EnterView()
		{
			if (!IsClient)
				return default;

			return Push(new SimFrame { Kind = FrameKind.View });
		}

		private static Scope Push(SimFrame frame)
		{
			if (depth >= MaxDepth)
				return default;

			Frames[depth++] = frame;
			if (frame.Kind == FrameKind.Sim && depth == 1)
				ActionWatch.OnSimEnter();
			ApplyFor(frame.Kind);
			return new Scope(true);
		}

		private static void Pop()
		{
			if (depth <= 0)
				return;

			depth--;
			ApplyFor(depth > 0 ? Frames[depth - 1].Kind : FrameKind.Real);
			if (depth == 0 && Frames[0].Kind == FrameKind.Sim)
				ActionWatch.OnSimExit();
		}

		private static void ApplyFor(FrameKind kind)
		{
			bool hide = kind != FrameKind.Real;
			bool singlePlayer = kind == FrameKind.Sim;
			if (hide && !playersHidden)
				HidePlayers();
			if (singlePlayer && !netMasked)
				MaskNetMode();
			else if (!singlePlayer && netMasked)
				UnmaskNetMode();
			if (!hide && playersHidden)
				ShowPlayers();
		}

		private static void HidePlayers()
		{
			savedActivePlayers = Main.CurrentFrameFlags.ActivePlayersCount;
			playersHidden = true;
			Main.CurrentFrameFlags.ActivePlayersCount = 1;

			int me = Main.myPlayer;
			for (int i = 0; i < Main.maxPlayers; i++) {
				Player p = Main.player[i];
				if (i != me && i != StandInPlayer && p != null && p.active) {
					p.active = false;
					HiddenByMask[i] = true;
				}
			}
		}

		private static void ShowPlayers()
		{
			for (int i = 0; i < Main.maxPlayers; i++) {
				if (!HiddenByMask[i])
					continue;

				HiddenByMask[i] = false;
				if (Main.player[i] != null)
					Main.player[i].active = true;
			}

			Main.CurrentFrameFlags.ActivePlayersCount = savedActivePlayers;
			playersHidden = false;
		}

		private static void MaskNetMode()
		{
			savedNetMode = Main.netMode;
			netMasked = true;
			Main.netMode = NetmodeID.SinglePlayer;
		}

		private static void UnmaskNetMode()
		{
			Main.netMode = savedNetMode;
			netMasked = false;
		}

		public static void EnsureClean()
		{
			if (depth == 0 && !netMasked && !playersHidden)
				return;

			depth = 0;
			if (netMasked)
				UnmaskNetMode();
			if (playersHidden)
				ShowPlayers();
		}
	}
}
