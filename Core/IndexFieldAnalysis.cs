using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;

namespace LocalBossSim.Core
{
	internal sealed class EntityShape
	{
		public string ModBaseType;
		public string EntityGetter;
		public string EntityType;
		public string[] ArrayFields;
		public int Slots;
	}

	internal readonly struct FieldDesc
	{
		public readonly string DeclaringType;
		public readonly string Name;
		public readonly string FieldType;
		public readonly bool IsArray;
		public readonly object Member;

		public FieldDesc(string declaringType, string name, string fieldType, bool isArray, object member = null)
		{
			DeclaringType = declaringType;
			Name = name;
			FieldType = fieldType;
			IsArray = isArray;
			Member = member;
		}
	}

	internal readonly struct MethodDesc
	{
		public readonly string DeclaringType;
		public readonly string Name;
		public readonly string ReturnType;
		public readonly int Parameters;
		public readonly bool IsStatic;
		public readonly MethodKey Key;

		public MethodDesc(string declaringType, string name, string returnType, int parameters, bool isStatic, MethodKey key)
		{
			DeclaringType = declaringType;
			Name = name;
			ReturnType = returnType;
			Parameters = parameters;
			IsStatic = isStatic;
			Key = key;
		}
	}

	internal readonly record struct MethodKey(Guid Module, int Token);

	internal interface ITokenResolver
	{
		FieldDesc Field(MethodBase context, int token);
		MethodDesc Method(MethodBase context, int token);
	}

	internal sealed class ReflectionTokenResolver : ITokenResolver
	{
		public static readonly ReflectionTokenResolver Instance = new();

		private static Type[] TypeArgs(MethodBase context)
			=> context.DeclaringType != null && context.DeclaringType.IsGenericType ? context.DeclaringType.GetGenericArguments() : null;

		private static Type[] MethodArgs(MethodBase context) => context.IsGenericMethod ? context.GetGenericArguments() : null;

		public FieldDesc Field(MethodBase context, int token)
		{
			FieldInfo field = context.Module.ResolveField(token, TypeArgs(context), MethodArgs(context));
			return new FieldDesc(field.DeclaringType?.FullName, field.Name, field.FieldType.FullName, field.FieldType.IsArray, field);
		}

		public MethodDesc Method(MethodBase context, int token)
		{
			MethodBase method = context.Module.ResolveMethod(token, TypeArgs(context), MethodArgs(context));
			string returnType = method is MethodInfo info ? info.ReturnType.FullName : "System.Void";
			return new MethodDesc(method.DeclaringType?.FullName, method.Name, returnType, method.GetParameters().Length, method.IsStatic, IndexFieldAnalysis.KeyOf(method));
		}
	}

	internal sealed class SlotUses
	{
		public int PlayerIndexReads;
		public bool Disqualified;
	}

	internal sealed class IndexFieldReport
	{
		public int Mask;
		public bool Failed;
		public readonly SortedDictionary<int, SlotUses> Slots = new();
		public readonly List<FieldDesc> SlotStatics = new();

		public SlotUses Slot(int bit)
		{
			if (!Slots.TryGetValue(bit, out var uses))
				Slots[bit] = uses = new SlotUses();
			return uses;
		}
	}

	internal static class IndexFieldAnalysis
	{
		private const BindingFlags Declared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
		private const int MaxIlBytes = 64 * 1024;

		private static readonly OpCode[] OneByte = new OpCode[0x100];
		private static readonly OpCode[] TwoByte = new OpCode[0x100];

		static IndexFieldAnalysis()
		{
			foreach (var field in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static)) {
				if (field.GetValue(null) is not OpCode op)
					continue;

				ushort value = (ushort)op.Value;
				if (op.Size == 1)
					OneByte[value] = op;
				else if ((value & 0xFF00) == 0xFE00)
					TwoByte[value & 0xFF] = op;
			}
		}

		public static IndexFieldReport Analyze(Type type, EntityShape shape, ITokenResolver resolver = null)
		{
			var report = new IndexFieldReport();
			try {
				new Context(type, shape, report, resolver ?? ReflectionTokenResolver.Instance).Run();
			}
			catch (Exception) {
				report.Failed = true;
			}

			int mask = 0;
			if (report.Failed) {
				report.SlotStatics.Clear();
			}
			else {
				foreach (var pair in report.Slots) {
					if (pair.Value.PlayerIndexReads > 0 && !pair.Value.Disqualified)
						mask |= 1 << pair.Key;
				}
			}
			report.Mask = mask;
			return report;
		}

		internal static MethodKey KeyOf(MethodBase method)
		{
			if (method is MethodInfo info && info.IsGenericMethod && !info.IsGenericMethodDefinition)
				method = info.GetGenericMethodDefinition();
			return new MethodKey(method.Module.ModuleVersionId, method.MetadataToken);
		}

		private enum K : byte
		{
			Unknown,
			ModSelf,
			Closure,
			Self,
			MaybeSelf,
			Arr,
			OtherArr,
			Elem,
			ElemRef,
			Int,
			PlayerArr,
			Const,
			Index,
			PlayerCount,
			Player,
			SetterArg,
			SelfSlot,
		}

		private enum Rel : byte
		{
			Equal,
			Less,
			LessOrEqual,
			Greater,
			GreaterOrEqual,
		}

		private struct V
		{
			public K Kind;
			public int Bit;
			public double Num;
			public int Taint;
			public bool Maybe;

			public static readonly V Unknown = default;

			public static V Of(K kind) => new() { Kind = kind };

			public bool IsSlot => Kind is K.Elem or K.ElemRef or K.Int;

			public bool IsCleanSlot => Kind is K.Elem or K.Int && Taint == 0;

			public int Slots => Taint | (IsSlot ? 1 << Bit : 0);
		}

		private static V Join(V a, V b)
		{
			if (a.Kind == b.Kind && a.Bit == b.Bit && a.Num.Equals(b.Num) && a.Maybe == b.Maybe)
				return a.Taint == b.Taint ? a : new V { Kind = a.Kind, Bit = a.Bit, Num = a.Num, Maybe = a.Maybe, Taint = a.Taint | b.Taint };
			return new V { Kind = K.Unknown, Taint = a.Slots | b.Slots };
		}

		private static Rel Flip(Rel rel) => rel switch {
			Rel.Less => Rel.Greater,
			Rel.LessOrEqual => Rel.GreaterOrEqual,
			Rel.Greater => Rel.Less,
			Rel.GreaterOrEqual => Rel.LessOrEqual,
			_ => rel,
		};

		private sealed class MethodFacts
		{
			public MethodBase Method;
			public V[] Args;
			public V? Returns;
			public bool IsSetter;
			public int SetterBit = -1;
		}

		private sealed class Frame
		{
			public readonly List<V> Stack = new();

			public V Pop()
			{
				if (Stack.Count == 0)
					throw new InvalidOperationException("IL stack underflow");
				V v = Stack[^1];
				Stack.RemoveAt(Stack.Count - 1);
				return v;
			}

			public void Push(V v) => Stack.Add(v);
		}

		private sealed class Context
		{
			private readonly Type type;
			private readonly EntityShape shape;
			private readonly IndexFieldReport report;
			private readonly ITokenResolver resolver;
			private readonly List<MethodFacts> methods = new();
			private readonly Dictionary<MethodKey, MethodFacts> byMethod = new();
			private readonly List<Type> ownTypes = new();
			private readonly Dictionary<MethodKey, V[]> callArgs = new();
			private readonly Dictionary<string, (FieldDesc Field, bool Slot, bool Other)> staticStores = new();
			private bool collect;
			private MethodFacts current;

			public Context(Type type, EntityShape shape, IndexFieldReport report, ITokenResolver resolver)
			{
				this.type = type;
				this.shape = shape;
				this.report = report;
				this.resolver = resolver;
			}

			public void Run()
			{
				for (Type t = type; t.FullName != shape.ModBaseType; t = t.BaseType) {
					if (t.BaseType == null) {
						report.Failed = true;
						return;
					}
					AddOwnType(t);
				}

				foreach (Type t in ownTypes) {
					foreach (var method in t.GetMethods(Declared))
						AddMethod(method);
					foreach (var ctor in t.GetConstructors(Declared))
						AddMethod(ctor);
				}

				for (int pass = 0; pass < 3; pass++) {
					collect = pass == 2;
					if (pass > 0) {
						foreach (var facts in methods)
							BindArgs(facts);
					}
					foreach (var facts in methods) {
						Interpret(facts);
						if (report.Failed)
							return;
					}
				}

				foreach (var (field, slot, other) in staticStores.Values) {
					if (slot && !other)
						report.SlotStatics.Add(field);
				}
			}

			private void AddOwnType(Type t)
			{
				if (ownTypes.Contains(t))
					return;

				ownTypes.Add(t);
				foreach (Type nested in t.GetNestedTypes(Declared)) {
					if (nested.Name.StartsWith("<", StringComparison.Ordinal))
						AddOwnType(nested);
				}
			}

			private void AddMethod(MethodBase method)
			{
				var key = KeyOf(method);
				if (method.IsAbstract || byMethod.ContainsKey(key))
					return;

				var facts = new MethodFacts { Method = method, Args = InitialArgs(method) };
				facts.IsSetter = !method.IsStatic && method.Name.StartsWith("set_", StringComparison.Ordinal) && method.GetParameters().Length == 1;
				if (facts.IsSetter)
					facts.Args[1] = V.Of(K.SetterArg);
				methods.Add(facts);
				byMethod[key] = facts;
			}

			private V[] InitialArgs(MethodBase method)
			{
				var parameters = method.GetParameters();
				int offset = method.IsStatic ? 0 : 1;
				var args = new V[parameters.Length + offset];
				if (!method.IsStatic) {
					Type declaring = method.DeclaringType;
					bool generated = declaring != null && declaring.Name.StartsWith("<", StringComparison.Ordinal);
					args[0] = V.Of(generated ? K.Closure : K.ModSelf);
				}
				for (int i = 0; i < parameters.Length; i++)
					args[i + offset] = OfType(parameters[i].ParameterType, maybeSelf: true);
				return args;
			}

			private V OfType(Type valueType, bool maybeSelf) => OfType(valueType.FullName, valueType.IsArray, maybeSelf);

			private V OfType(string name, bool isArray, bool maybeSelf)
			{
				if (name == "Terraria.Player")
					return V.Of(K.Player);
				if (maybeSelf && name == shape.EntityType)
					return V.Of(K.MaybeSelf);
				if (isArray)
					return V.Of(K.OtherArr);
				return V.Unknown;
			}

			private void BindArgs(MethodFacts facts)
			{
				if (!callArgs.TryGetValue(KeyOf(facts.Method), out var passed))
					return;

				int offset = facts.Method.IsStatic ? 0 : 1;
				for (int i = offset; i < facts.Args.Length && i < passed.Length; i++) {
					if (facts.Args[i].Kind == K.MaybeSelf && passed[i].Kind == K.Self)
						facts.Args[i] = V.Of(K.Self);
					else if (passed[i].Kind == K.SelfSlot)
						facts.Args[i] = passed[i];
					else if (passed[i].IsCleanSlot && !passed[i].Maybe)
						facts.Args[i] = passed[i];
					else if (passed[i].Slots != 0)
						facts.Args[i] = new V { Kind = K.Unknown, Taint = passed[i].Slots };
				}
			}

			private void Fail() => report.Failed = true;

			private void Evidence(V index)
			{
				if (!collect)
					return;

				if (index.Kind == K.Int && !index.Maybe && index.Taint == 0)
					report.Slot(index.Bit).PlayerIndexReads++;
			}

			private void Exclude(int slots)
			{
				if (!collect)
					return;

				for (int bit = 0; slots != 0; bit++, slots >>= 1) {
					if ((slots & 1) != 0)
						report.Slot(bit).Disqualified = true;
				}
			}

			private void Exclude(V value) => Exclude(value.Slots);

			private void ExcludeArray(int firstBit)
			{
				int slots = 0;
				for (int slot = 0; slot < shape.Slots; slot++)
					slots |= 1 << (firstBit + slot);
				Exclude(slots);
			}

			private static bool IsIndexComparison(V other, Rel rel)
			{
				switch (other.Kind) {
					case K.Const:
						if (other.Num == -1 || other.Num == 255)
							return true;
						return other.Num == 0 && rel is Rel.Less or Rel.GreaterOrEqual;
					case K.Index:
					case K.PlayerCount:
						return true;
					default:
						return false;
				}
			}

			private void Compare(V a, V b, Rel rel)
			{
				if (a.Slots != 0 && !(a.IsCleanSlot && (IsIndexComparison(b, rel) || b.IsCleanSlot && b.Bit == a.Bit)))
					Exclude(a);
				if (b.Slots != 0 && !(b.IsCleanSlot && (IsIndexComparison(a, Flip(rel)) || a.IsCleanSlot && a.Bit == b.Bit)))
					Exclude(b);
			}

			private void Store(int bit, V value)
			{
				if (value.Kind == K.SetterArg) {
					if (!collect && current.IsSetter)
						current.SetterBit = current.SetterBit < 0 || current.SetterBit == bit ? bit : int.MaxValue;
					return;
				}

				bool indexLike = value.Kind switch {
					K.Const => value.Num == -1 || value.Num == 0 || value.Num == 255,
					K.Index => true,
					K.Elem or K.Int => value.IsCleanSlot && value.Bit == bit,
					_ => false,
				};
				if (!indexLike || value.Taint != 0)
					Exclude((1 << bit) | value.Slots);
			}

			private void Interpret(MethodFacts facts)
			{
				current = facts;
				MethodBase method = facts.Method;
				MethodBody body = method.GetMethodBody();
				if (body == null)
					return;

				byte[] il = body.GetILAsByteArray();
				if (il == null || il.Length == 0)
					return;
				if (il.Length > MaxIlBytes) {
					Fail();
					return;
				}

				var localTypes = body.LocalVariables;
				var locals = new V[localTypes.Count];
				var stored = new bool[localTypes.Count];
				for (int i = 0; i < locals.Length; i++)
					locals[i] = OfType(localTypes[i].LocalType, maybeSelf: false);

				if (!collect) {
					facts.Returns = null;
					if (facts.IsSetter)
						facts.SetterBit = -1;
				}

				bool collecting = collect;
				for (int run = 0; run < 2; run++) {
					collect = collecting && run == 1;
					bool learn = !collecting && run == 1;
					var atTarget = new Dictionary<int, List<V>>();
					foreach (var clause in body.ExceptionHandlingClauses) {
						bool catches = clause.Flags is ExceptionHandlingClauseOptions.Clause or ExceptionHandlingClauseOptions.Filter;
						atTarget[clause.HandlerOffset] = catches ? new List<V> { V.Unknown } : new List<V>();
						if (clause.Flags == ExceptionHandlingClauseOptions.Filter)
							atTarget[clause.FilterOffset] = new List<V> { V.Unknown };
					}

					var frame = new Frame();
					bool fallsThrough = true;
					int pos = 0;
					while (pos < il.Length) {
						int offset = pos;
						if (atTarget.TryGetValue(offset, out var recorded)) {
							if (!fallsThrough) {
								frame.Stack.Clear();
								frame.Stack.AddRange(recorded);
							}
							else if (recorded.Count == frame.Stack.Count) {
								for (int i = 0; i < recorded.Count; i++)
									frame.Stack[i] = Join(frame.Stack[i], recorded[i]);
							}
						}
						else if (!fallsThrough) {
							frame.Stack.Clear();
						}

						OpCode op;
						byte first = il[pos++];
						if (first == 0xFE) {
							if (pos >= il.Length) {
								Fail();
								return;
							}
							op = TwoByte[il[pos++]];
						}
						else {
							op = OneByte[first];
						}
						if (op.Size == 0) {
							Fail();
							return;
						}

						long operand = 0;
						int[] switchTargets = null;
						switch (op.OperandType) {
							case OperandType.InlineNone:
								break;
							case OperandType.ShortInlineBrTarget:
							case OperandType.ShortInlineI:
								operand = (sbyte)il[pos];
								pos += 1;
								break;
							case OperandType.ShortInlineVar:
								operand = il[pos];
								pos += 1;
								break;
							case OperandType.InlineVar:
								operand = BitConverter.ToUInt16(il, pos);
								pos += 2;
								break;
							case OperandType.InlineI8:
							case OperandType.InlineR:
								operand = BitConverter.ToInt64(il, pos);
								pos += 8;
								break;
							case OperandType.InlineSwitch: {
								int count = BitConverter.ToInt32(il, pos);
								pos += 4;
								int end = pos + 4 * count;
								switchTargets = new int[count];
								for (int i = 0; i < count; i++)
									switchTargets[i] = end + BitConverter.ToInt32(il, pos + 4 * i);
								pos = end;
								break;
							}
							default:
								operand = BitConverter.ToInt32(il, pos);
								pos += 4;
								break;
						}

						fallsThrough = true;
						Step(facts, op, operand, switchTargets, pos, frame, locals, stored, atTarget, learn, ref fallsThrough);
						if (report.Failed)
							return;
					}
				}
				collect = collecting;
			}

			private static void Record(Dictionary<int, List<V>> atTarget, int target, Frame frame)
			{
				if (atTarget.TryGetValue(target, out var existing)) {
					if (existing.Count == frame.Stack.Count) {
						for (int i = 0; i < existing.Count; i++)
							existing[i] = Join(existing[i], frame.Stack[i]);
					}
					return;
				}
				atTarget[target] = new List<V>(frame.Stack);
			}

			private void Step(MethodFacts facts, OpCode op, long operand, int[] switchTargets, int next, Frame frame, V[] locals, bool[] stored,
				Dictionary<int, List<V>> atTarget, bool learn, ref bool fallsThrough)
			{
				string name = op.Name;
				switch (name) {
					case "nop":
					case "break":
					case "constrained.":
					case "readonly.":
					case "tail.":
					case "volatile.":
					case "unaligned.":
						return;

					case "ldarg.0":
					case "ldarg.1":
					case "ldarg.2":
					case "ldarg.3":
						frame.Push(Arg(facts, name[^1] - '0'));
						return;
					case "ldarg.s":
					case "ldarg":
						frame.Push(Arg(facts, (int)operand));
						return;
					case "ldarga.s":
					case "ldarga":
						frame.Push(V.Unknown);
						return;
					case "starg.s":
					case "starg":
						frame.Pop();
						return;
					case "ldloc.0":
					case "ldloc.1":
					case "ldloc.2":
					case "ldloc.3":
						frame.Push(Local(locals, name[^1] - '0'));
						return;
					case "ldloc.s":
					case "ldloc":
						frame.Push(Local(locals, (int)operand));
						return;
					case "stloc.0":
					case "stloc.1":
					case "stloc.2":
					case "stloc.3":
						SetLocal(locals, stored, name[^1] - '0', frame.Pop());
						return;
					case "stloc.s":
					case "stloc":
						SetLocal(locals, stored, (int)operand, frame.Pop());
						return;
					case "ldloca.s":
					case "ldloca": {
						int index = (int)operand;
						if (index < locals.Length) {
							V v = locals[index];
							if (v.Slots != 0)
								Exclude(v);
							locals[index] = new V { Kind = K.Unknown, Taint = v.Slots };
							stored[index] = true;
						}
						frame.Push(V.Unknown);
						return;
					}

					case "ldc.i4.m1":
						frame.Push(new V { Kind = K.Const, Num = -1 });
						return;
					case "ldc.i4.0":
					case "ldc.i4.1":
					case "ldc.i4.2":
					case "ldc.i4.3":
					case "ldc.i4.4":
					case "ldc.i4.5":
					case "ldc.i4.6":
					case "ldc.i4.7":
					case "ldc.i4.8":
						frame.Push(new V { Kind = K.Const, Num = name[^1] - '0' });
						return;
					case "ldc.i4.s":
					case "ldc.i4":
					case "ldc.i8":
						frame.Push(new V { Kind = K.Const, Num = operand });
						return;
					case "ldc.r4":
						frame.Push(new V { Kind = K.Const, Num = BitConverter.Int32BitsToSingle((int)operand) });
						return;
					case "ldc.r8":
						frame.Push(new V { Kind = K.Const, Num = BitConverter.Int64BitsToDouble(operand) });
						return;
					case "ldnull":
					case "ldstr":
					case "ldtoken":
					case "ldftn":
					case "sizeof":
					case "arglist":
					case "ldsflda":
						frame.Push(V.Unknown);
						return;

					case "dup": {
						V v = frame.Pop();
						frame.Push(v);
						frame.Push(v);
						return;
					}
					case "pop":
						frame.Pop();
						return;

					case "ldfld": {
						V obj = frame.Pop();
						frame.Push(LoadField(resolver.Field(facts.Method, (int)operand), obj));
						return;
					}
					case "ldflda":
						frame.Pop();
						frame.Push(V.Unknown);
						return;
					case "stfld":
						frame.Pop();
						frame.Pop();
						return;
					case "ldsfld":
						frame.Push(LoadStatic(resolver.Field(facts.Method, (int)operand)));
						return;
					case "stsfld": {
						V value = frame.Pop();
						if (collect)
							RecordStaticStore(resolver.Field(facts.Method, (int)operand), value.Kind == K.SelfSlot);
						return;
					}

					case "ldlen": {
						V array = frame.Pop();
						frame.Push(array.Kind == K.PlayerArr ? V.Of(K.PlayerCount) : V.Unknown);
						return;
					}
					case "ldelema": {
						V index = frame.Pop();
						V array = frame.Pop();
						frame.Push(LoadElement(array, index, address: true));
						return;
					}
					case "ldobj": {
						V address = frame.Pop();
						frame.Push(address.Kind == K.ElemRef ? new V { Kind = K.Elem, Bit = address.Bit, Maybe = address.Maybe } : V.Unknown);
						return;
					}
					case "stobj": {
						V value = frame.Pop();
						V address = frame.Pop();
						if (address.Kind == K.ElemRef)
							Store(address.Bit, value);
						return;
					}
					case "box":
					case "castclass":
					case "isinst":
					case "ckfinite":
						frame.Push(frame.Pop());
						return;
					case "unbox":
					case "unbox.any":
					case "newarr":
					case "ldvirtftn":
					case "localloc":
					case "refanytype":
					case "refanyval":
					case "mkrefany": {
						V v = frame.Pop();
						if (v.Slots != 0)
							Exclude(v);
						frame.Push(V.Unknown);
						return;
					}
					case "initobj":
						frame.Pop();
						return;
					case "cpobj":
						frame.Pop();
						frame.Pop();
						return;
					case "cpblk":
					case "initblk":
						frame.Pop();
						frame.Pop();
						frame.Pop();
						return;

					case "neg":
					case "not": {
						V v = frame.Pop();
						if (v.Slots != 0)
							Exclude(v);
						frame.Push(V.Unknown);
						return;
					}
					case "ceq":
					case "cgt":
					case "cgt.un":
					case "clt":
					case "clt.un": {
						V b = frame.Pop();
						V a = frame.Pop();
						Rel rel = name == "ceq" ? Rel.Equal : name.StartsWith("cgt", StringComparison.Ordinal) ? Rel.Greater : Rel.Less;
						Compare(a, b, rel);
						frame.Push(V.Unknown);
						return;
					}

					case "ret":
						if (facts.Method is MethodInfo info && info.ReturnType.FullName != "System.Void") {
							V v = frame.Pop();
							if (learn)
								facts.Returns = facts.Returns.HasValue ? Join(facts.Returns.Value, v) : v;
						}
						fallsThrough = false;
						return;
					case "throw":
						frame.Pop();
						fallsThrough = false;
						return;
					case "rethrow":
					case "endfinally":
						fallsThrough = false;
						return;
					case "endfilter":
						frame.Pop();
						fallsThrough = false;
						return;
					case "leave":
					case "leave.s":
						frame.Stack.Clear();
						Record(atTarget, next + (int)operand, frame);
						fallsThrough = false;
						return;
					case "br":
					case "br.s":
						Record(atTarget, next + (int)operand, frame);
						fallsThrough = false;
						return;
					case "brtrue":
					case "brtrue.s":
					case "brfalse":
					case "brfalse.s": {
						V v = frame.Pop();
						Compare(v, new V { Kind = K.Const, Num = 0 }, Rel.Equal);
						Record(atTarget, next + (int)operand, frame);
						return;
					}
					case "switch": {
						V v = frame.Pop();
						if (v.Slots != 0)
							Exclude(v);
						foreach (int target in switchTargets)
							Record(atTarget, target, frame);
						return;
					}
					case "call":
					case "callvirt":
					case "newobj":
						Call(resolver.Method(facts.Method, (int)operand), name == "newobj", frame);
						return;
					case "calli":
					case "jmp":
						Fail();
						return;
				}

				if (name.StartsWith("ldind.", StringComparison.Ordinal)) {
					V address = frame.Pop();
					frame.Push(address.Kind == K.ElemRef ? new V { Kind = K.Elem, Bit = address.Bit, Maybe = address.Maybe } : V.Unknown);
					return;
				}
				if (name.StartsWith("stind.", StringComparison.Ordinal)) {
					V value = frame.Pop();
					V address = frame.Pop();
					if (address.Kind == K.ElemRef)
						Store(address.Bit, value);
					return;
				}
				if (name.StartsWith("ldelem", StringComparison.Ordinal)) {
					V index = frame.Pop();
					V array = frame.Pop();
					frame.Push(LoadElement(array, index, address: false));
					return;
				}
				if (name.StartsWith("stelem", StringComparison.Ordinal)) {
					V value = frame.Pop();
					V index = frame.Pop();
					V array = frame.Pop();
					StoreElement(array, index, value);
					return;
				}
				if (name.StartsWith("conv.", StringComparison.Ordinal)) {
					V v = frame.Pop();
					if (v.Kind == K.Elem && !name.StartsWith("conv.r", StringComparison.Ordinal))
						v.Kind = K.Int;
					frame.Push(v);
					return;
				}
				if (op.FlowControl == FlowControl.Cond_Branch) {
					V b = frame.Pop();
					V a = frame.Pop();
					string bare = name.Split('.')[0];
					Rel rel = bare switch {
						"bge" => Rel.GreaterOrEqual,
						"bgt" => Rel.Greater,
						"ble" => Rel.LessOrEqual,
						"blt" => Rel.Less,
						_ => Rel.Equal,
					};
					Compare(a, b, rel);
					Record(atTarget, next + (int)operand, frame);
					return;
				}
				if (op.StackBehaviourPop == StackBehaviour.Pop1_pop1 && op.StackBehaviourPush == StackBehaviour.Push1) {
					V b = frame.Pop();
					V a = frame.Pop();
					if ((a.Slots | b.Slots) != 0)
						Exclude(a.Slots | b.Slots);
					frame.Push(V.Unknown);
					return;
				}

				Fail();
			}

			private static V Arg(MethodFacts facts, int index) => index < facts.Args.Length ? facts.Args[index] : V.Unknown;

			private static V Local(V[] locals, int index) => index < locals.Length ? locals[index] : V.Unknown;

			private static void SetLocal(V[] locals, bool[] stored, int index, V value)
			{
				if (index >= locals.Length)
					return;

				locals[index] = stored[index] ? Join(locals[index], value) : value;
				stored[index] = true;
			}

			private bool IsEntityMember(string declaring) => declaring == shape.EntityType || declaring == "Terraria.Entity";

			private V LoadField(FieldDesc field, V obj)
			{
				string declaring = field.DeclaringType;
				string fieldName = field.Name;
				int array = IsEntityMember(declaring) ? Array.IndexOf(shape.ArrayFields, fieldName) : -1;
				if (array >= 0) {
					if (obj.Kind is K.Self or K.MaybeSelf)
						return new V { Kind = K.Arr, Bit = array * shape.Slots, Maybe = obj.Kind == K.MaybeSelf };
					return V.Of(K.OtherArr);
				}

				if (declaring == "Terraria.NPC" && fieldName == "target" || declaring == "Terraria.Projectile" && fieldName == "owner")
					return V.Of(K.Index);
				if (fieldName == "whoAmI" && obj.Kind == K.Player)
					return V.Of(K.Index);
				if (fieldName == "whoAmI" && obj.Kind == K.Self && IsEntityMember(declaring))
					return V.Of(K.SelfSlot);
				if (obj.Kind == K.Closure && fieldName.EndsWith("4__this", StringComparison.Ordinal))
					return V.Of(K.ModSelf);

				return OfType(field.FieldType, field.IsArray, maybeSelf: obj.Kind == K.Closure);
			}

			private void RecordStaticStore(FieldDesc field, bool selfSlot)
			{
				if (field.FieldType != "System.Int32")
					return;

				string key = field.DeclaringType + "." + field.Name;
				staticStores.TryGetValue(key, out var known);
				staticStores[key] = (known.Field.Name == null ? field : known.Field, known.Slot || selfSlot, known.Other || !selfSlot);
			}

			private V LoadStatic(FieldDesc field)
			{
				if (field.DeclaringType == "Terraria.Main") {
					if (field.Name == "player")
						return V.Of(K.PlayerArr);
					if (field.Name == "myPlayer")
						return V.Of(K.Index);
				}
				return OfType(field.FieldType, field.IsArray, maybeSelf: false);
			}

			private bool IsSlotIndex(V index) => index.Kind == K.Const && index.Num >= 0 && index.Num < shape.Slots && index.Num == Math.Floor(index.Num);

			private V LoadElement(V array, V index, bool address)
			{
				if (array.Kind == K.Arr) {
					if (IsSlotIndex(index))
						return new V { Kind = address ? K.ElemRef : K.Elem, Bit = array.Bit + (int)index.Num, Maybe = array.Maybe };
					ExcludeArray(array.Bit);
					return V.Unknown;
				}

				if (array.Kind == K.PlayerArr) {
					Evidence(index);
					return V.Of(K.Player);
				}

				if (index.Slots != 0)
					Exclude(index);
				return V.Unknown;
			}

			private void StoreElement(V array, V index, V value)
			{
				if (array.Kind == K.Arr) {
					if (IsSlotIndex(index))
						Store(array.Bit + (int)index.Num, value);
					else
						ExcludeArray(array.Bit);
					return;
				}

				if (index.Slots != 0)
					Exclude(index);
			}

			private static bool TakesIndex(string declaring, string methodName)
			{
				switch (declaring) {
					case "Terraria.Utils":
						return methodName == "IndexInRange";
					case "Terraria.Projectile":
						return methodName is "NewProjectile" or "NewProjectileDirect";
					case "Terraria.NPC":
						return methodName is "NewNPC" or "NewNPCDirect";
					case "System.String":
						return true;
					default:
						return false;
				}
			}

			private void Call(MethodDesc method, bool isNew, Frame frame)
			{
				bool hasThis = !method.IsStatic && !isNew;
				int offset = hasThis ? 1 : 0;
				var args = new V[method.Parameters + offset];
				for (int i = args.Length - 1; i >= 0; i--)
					args[i] = frame.Pop();

				string declaring = method.DeclaringType;
				string methodName = method.Name;
				string returnType = method.ReturnType;
				bool returns = !isNew && returnType != null && returnType != "System.Void";

				if (!isNew && byMethod.TryGetValue(method.Key, out var callee)) {
					if (!collect)
						PassArgs(callee, args);

					bool onSelf = hasThis && args[0].Kind == K.ModSelf;
					if (onSelf && callee.IsSetter && callee.SetterBit >= 0 && callee.SetterBit != int.MaxValue) {
						Store(callee.SetterBit, args[1]);
						return;
					}
					if (returns && onSelf && callee.Returns is { } returned && (returned.IsSlot && returned.Taint == 0 || returned.Kind == K.SelfSlot)) {
						frame.Push(returned);
						return;
					}
					if (returns)
						frame.Push(OfType(returnType, IsArrayName(returnType), maybeSelf: false));
					return;
				}

				bool takesIndex = TakesIndex(declaring, methodName);
				for (int i = 0; i < args.Length; i++) {
					V arg = args[i];
					if (arg.Slots == 0)
						continue;
					if (arg.Kind == K.ElemRef)
						Exclude(arg);
					else if (!takesIndex)
						Exclude(arg);
				}

				if (!returns) {
					if (isNew)
						frame.Push(V.Unknown);
					return;
				}

				if ((methodName == shape.EntityGetter || methodName == "get_Entity") && hasThis && args[0].Kind == K.ModSelf) {
					frame.Push(V.Of(K.Self));
					return;
				}
				if (declaring == "Terraria.Player" && methodName == "FindClosest" || declaring == "Terraria.NPC" && methodName == "FindClosestPlayer") {
					frame.Push(V.Of(K.Index));
					return;
				}
				if (declaring == "Terraria.Main" && methodName == "get_LocalPlayer") {
					frame.Push(V.Of(K.Player));
					return;
				}

				frame.Push(OfType(returnType, IsArrayName(returnType), maybeSelf: false));
			}

			private static bool IsArrayName(string typeName) => typeName != null && typeName.EndsWith("[]", StringComparison.Ordinal);

			private void PassArgs(MethodFacts callee, V[] args)
			{
				var key = KeyOf(callee.Method);
				if (!callArgs.TryGetValue(key, out var passed)) {
					callArgs[key] = (V[])args.Clone();
					return;
				}
				if (passed.Length != args.Length)
					return;
				for (int i = 0; i < args.Length; i++)
					passed[i] = Join(passed[i], args[i]);
			}
		}
	}
}
