using System;
using System.Collections.Generic;
using System.Reflection;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ModLoader;

namespace LocalBossSim.Core
{
	public sealed class ModState
	{
		private sealed class Part
		{
			public object Owner;
			public FieldInfo[] Fields;
			public object[] Values;
		}

		private static readonly Dictionary<Type, FieldInfo[]> FieldCache = new();
		private static readonly Dictionary<Type, FieldInfo[]> ArrayFieldCache = new();
		private static readonly Assembly LoaderAssembly = typeof(GlobalNPC).Assembly;

		private readonly List<Part> parts = new();

		public static void ClearCache()
		{
			FieldCache.Clear();
			ArrayFieldCache.Clear();
		}

		public static ModState Capture(NPC npc, bool arraysOnly = false)
		{
			var state = new ModState();
			if (npc.ModNPC != null)
				state.Add(npc.ModNPC, arraysOnly);
			foreach (GlobalNPC global in npc.Globals) {
				if (global.InstancePerEntity)
					state.Add(global, arraysOnly);
			}
			return state;
		}

		private void Add(object owner, bool arraysOnly = false)
		{
			if (owner.GetType().Assembly == typeof(ModState).Assembly)
				return;

			FieldInfo[] fields = arraysOnly ? ArrayFieldsOf(owner.GetType()) : FieldsOf(owner.GetType());
			if (fields.Length == 0)
				return;

			var values = new object[fields.Length];
			for (int i = 0; i < fields.Length; i++)
				values[i] = Copy(fields[i].GetValue(owner));
			parts.Add(new Part { Owner = owner, Fields = fields, Values = values });
		}

		public bool Differs(NPC npc)
		{
			foreach (var part in parts) {
				object owner = FindOwner(npc, part.Owner);
				if (owner == null)
					return true;

				for (int i = 0; i < part.Fields.Length; i++) {
					if (!Same(part.Values[i], part.Fields[i].GetValue(owner)))
						return true;
				}
			}
			return false;
		}

		public void RestoreTo(NPC npc)
		{
			foreach (var part in parts) {
				object owner = FindOwner(npc, part.Owner);
				if (owner == null)
					continue;

				for (int i = 0; i < part.Fields.Length; i++) {
					FieldInfo field = part.Fields[i];
					object saved = part.Values[i];
					object current = field.GetValue(owner);
					if (Same(saved, current))
						continue;

					if (saved is Array savedArray && current is Array currentArray && savedArray.Length == currentArray.Length)
						Array.Copy(savedArray, currentArray, savedArray.Length);
					else if (!field.IsInitOnly)
						field.SetValue(owner, Copy(saved));
				}
			}
		}

		private static bool Same(object saved, object current)
			=> saved is Array a && current is Array b && a.Length == b.Length ? SameArray(a, b) : Equals(saved, current);

		public List<StateChange> ArrayChanges(NPC npc)
		{
			var changes = new List<StateChange>();
			foreach (var part in parts) {
				object owner = FindOwner(npc, part.Owner);
				if (owner == null)
					continue;

				for (int i = 0; i < part.Fields.Length; i++) {
					if (part.Values[i] is not Array before || part.Fields[i].GetValue(owner) is not Array after || before.Length != after.Length || before.GetType() != after.GetType())
						continue;

					for (int j = 0; j < before.Length; j++) {
						object x = before.GetValue(j);
						object y = after.GetValue(j);
						if (!Equals(x, y) && TryNumber(y, out double value))
							changes.Add(new StateChange { Owner = part.Owner.GetType().FullName, Field = part.Fields[i].Name, Index = j, Value = value });
					}
				}
			}
			return changes;
		}

		public List<StateChange> ArrayElements()
		{
			var elements = new List<StateChange>();
			foreach (var part in parts) {
				for (int i = 0; i < part.Fields.Length; i++) {
					if (part.Values[i] is not Array array)
						continue;

					for (int j = 0; j < array.Length; j++) {
						if (TryNumber(array.GetValue(j), out double value))
							elements.Add(new StateChange { Owner = part.Owner.GetType().FullName, Field = part.Fields[i].Name, Index = j, Value = value });
					}
				}
			}
			return elements;
		}

		public static bool ApplyChange(NPC npc, StateChange change)
		{
			object owner = FindOwner(npc, change.Owner);
			if (owner == null || ArrayField(owner.GetType(), change.Field)?.GetValue(owner) is not Array array)
				return false;

			return SetElement(array, change.Index, change.Value);
		}

		public void ApplyToCopy(StateChange change)
		{
			foreach (var part in parts) {
				if (part.Owner.GetType().FullName != change.Owner)
					continue;

				for (int i = 0; i < part.Fields.Length; i++) {
					if (part.Fields[i].Name == change.Field && part.Values[i] is Array array)
						SetElement(array, change.Index, change.Value);
				}
			}
		}

		private static bool SetElement(Array array, int index, double value)
		{
			if ((uint)index >= (uint)array.Length)
				return false;

			Type element = array.GetType().GetElementType();
			try {
				object converted = element == typeof(bool) ? value != 0
					: element.IsEnum ? Enum.ToObject(element, (long)value)
					: Convert.ChangeType(value, element);
				array.SetValue(converted, index);
				return true;
			}
			catch (Exception) {
				return false;
			}
		}

		private static bool TryNumber(object value, out double number)
		{
			switch (value) {
				case bool b:
					number = b ? 1 : 0;
					return true;
				case Enum e:
					number = Convert.ToInt64(e);
					return true;
				case IConvertible c when value.GetType().IsPrimitive:
					number = c.ToDouble(null);
					return true;
				default:
					number = 0;
					return false;
			}
		}

		private static object FindOwner(NPC npc, string typeName)
		{
			if (npc.ModNPC != null && npc.ModNPC.GetType().FullName == typeName)
				return npc.ModNPC;

			foreach (GlobalNPC global in npc.Globals) {
				if (global.GetType().FullName == typeName)
					return global;
			}
			return null;
		}

		private static FieldInfo ArrayField(Type type, string name) => Array.Find(ArrayFieldsOf(type), f => f.Name == name);

		private static object FindOwner(NPC npc, object original)
		{
			Type type = original.GetType();
			if (npc.ModNPC != null && npc.ModNPC.GetType() == type)
				return npc.ModNPC;

			foreach (GlobalNPC global in npc.Globals) {
				if (global.GetType() == type)
					return global;
			}
			return null;
		}

		private static bool SameArray(Array a, Array b)
		{
			if (a is float[] fa && b is float[] fb) {
				for (int i = 0; i < fa.Length; i++) {
					if (!fa[i].Equals(fb[i]))
						return false;
				}
				return true;
			}

			for (int i = 0; i < a.Length; i++) {
				if (!Equals(a.GetValue(i), b.GetValue(i)))
					return false;
			}
			return true;
		}

		private static object Copy(object value) => value is Array array ? array.Clone() : value;

		private static FieldInfo[] FieldsOf(Type type)
		{
			if (FieldCache.TryGetValue(type, out var cached))
				return cached;

			var fields = new List<FieldInfo>();
			for (Type t = type; t != null && t.Assembly != LoaderAssembly && t != typeof(object); t = t.BaseType) {
				foreach (FieldInfo field in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)) {
					if (IsCopied(field.FieldType))
						fields.Add(field);
				}
			}

			var result = fields.ToArray();
			FieldCache[type] = result;
			return result;
		}

		private static FieldInfo[] ArrayFieldsOf(Type type)
		{
			if (ArrayFieldCache.TryGetValue(type, out var cached))
				return cached;

			var result = Array.FindAll(FieldsOf(type), f => f.FieldType.IsArray);
			ArrayFieldCache[type] = result;
			return result;
		}

		private static bool IsCopied(Type type)
		{
			if (type.IsArray)
				return type.GetArrayRank() == 1 && IsPlain(type.GetElementType());

			Type underlying = Nullable.GetUnderlyingType(type);
			return IsPlain(underlying ?? type) || type == typeof(string);
		}

		private static bool IsPlain(Type type) => type.IsPrimitive || type.IsEnum || type == typeof(Vector2) || type == typeof(Rectangle) || type == typeof(Point) || type == typeof(Color);
	}
}
