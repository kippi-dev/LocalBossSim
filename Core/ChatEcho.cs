using System.Collections.Generic;

namespace LocalBossSim.Core
{
	internal sealed class ChatEcho
	{
		public enum Verdict
		{
			Show,
			SentByServer,
			Repeated,
			ShownByPrediction,
		}

		private sealed class Line
		{
			public string Text;
			public uint Color;
			public byte Author;
			public bool FromServer;
			public uint Tick;
			public bool Shown;
			public bool Settled;
		}

		public readonly uint WindowTicks;
		private readonly List<Line> recent = new();

		public ChatEcho(uint windowTicks) => WindowTicks = windowTicks;

		public void Clear() => recent.Clear();

		public Verdict OnPrediction(string text, uint color, byte author, uint tick)
		{
			Prune(tick);
			foreach (Line line in recent) {
				if (line.FromServer && Same(line, text, color, author)) {
					Add(text, color, author, fromServer: false, tick, shown: false, settled: true);
					return Verdict.SentByServer;
				}
			}
			foreach (Line line in recent) {
				if (!line.FromServer && line.Shown && !line.Settled && Same(line, text, color, author)) {
					Add(text, color, author, fromServer: false, tick, shown: false, settled: true);
					return Verdict.Repeated;
				}
			}
			Add(text, color, author, fromServer: false, tick, shown: true, settled: false);
			return Verdict.Show;
		}

		public Verdict OnServer(string text, uint color, byte author, uint tick)
		{
			Prune(tick);
			bool shown = false;
			foreach (Line line in recent) {
				if (line.FromServer || line.Settled || !Same(line, text, color, author))
					continue;

				line.Settled = true;
				shown |= line.Shown;
			}
			Add(text, color, author, fromServer: true, tick, shown: !shown, settled: true);
			return shown ? Verdict.ShownByPrediction : Verdict.Show;
		}

		private void Add(string text, uint color, byte author, bool fromServer, uint tick, bool shown, bool settled)
			=> recent.Add(new Line { Text = text, Color = color, Author = author, FromServer = fromServer, Tick = tick, Shown = shown, Settled = settled });

		private void Prune(uint tick) => recent.RemoveAll(line => tick - line.Tick > WindowTicks);

		private static bool Same(Line line, string text, uint color, byte author) => line.Color == color && line.Author == author && line.Text == text;
	}
}
