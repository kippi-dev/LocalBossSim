using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Terraria;

namespace LocalBossSim.Core
{
	internal sealed class PublishedStatic
	{
		public FieldInfo Field;
		public int Slot;
		public int Before;
	}

	internal static class SlotStatics
	{
		private static readonly Dictionary<int, FieldInfo[]> ByType = new();

		public static void Unload() => ByType.Clear();

		public static FieldInfo[] For(int type)
		{
			if (ByType.TryGetValue(type, out var fields))
				return fields;

			fields = Array.Empty<FieldInfo>();
			IndexFieldReport report = PlayerIndexFields.NpcReport(type);
			if (report != null && !report.Failed && report.SlotStatics.Count > 0) {
				fields = report.SlotStatics.Select(f => f.Member as FieldInfo)
					.Where(f => f != null && f.IsStatic && !f.IsLiteral && !f.IsInitOnly && f.FieldType == typeof(int))
					.ToArray();
			}
			ByType[type] = fields;
			return fields;
		}

		public static void Publish(ServerFight fight, NPC npc)
		{
			FieldInfo[] fields = For(npc.type);
			for (int i = 0; i < fields.Length; i++) {
				FieldInfo field = fields[i];
				try {
					int value = (int)field.GetValue(null);
					if (value == npc.whoAmI)
						continue;

					field.SetValue(null, npc.whoAmI);
					if (!fight.PublishedStatics.Exists(p => p.Field == field && p.Slot == npc.whoAmI))
						fight.PublishedStatics.Add(new PublishedStatic { Field = field, Slot = npc.whoAmI, Before = value });
				}
				catch (Exception) {
				}
			}
		}

		public static void MoveTo(ServerFight from, ServerFight to)
		{
			to.PublishedStatics.AddRange(from.PublishedStatics);
			from.PublishedStatics.Clear();
		}

		public static void Withdraw(ServerFight fight)
		{
			foreach (var records in fight.PublishedStatics.GroupBy(p => p.Field)) {
				FieldInfo field = records.Key;
				try {
					var slots = records.Select(p => p.Slot).ToHashSet();
					int current = (int)field.GetValue(null);
					if (!slots.Contains(current))
						continue;

					int before = records.Select(p => p.Before).Where(b => !slots.Contains(b)).DefaultIfEmpty(records.First().Before).First();
					field.SetValue(null, before);
				}
				catch (Exception) {
				}
			}
			fight.PublishedStatics.Clear();
		}
	}
}
