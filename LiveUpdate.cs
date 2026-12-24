using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;

namespace SevenDaysDevReload
{
	/// <summary>For generated code, which can only call public methods</summary>
	public static class LiveUpdateInstructions
	{
		public static IEnumerable<CodeInstruction> Get(int index, ILGenerator generator, MethodBase original) => LiveUpdate.GetInstructions(index, generator, original);
	}

	/// <summary>
	/// Makes methods of a running assembly execute the code of a newer build, while everything keeps using the classes and data that already exist.
	/// This is done by a transpiler that returns the new instructions, so patches of other mods on these methods stay active.
	/// </summary>
	internal class LiveUpdate
	{
		public const string Owner = "SevenDaysDevReload.LiveUpdate";

		class Pair
		{
			public Assembly Running;
			public HashSet<string> NewTypes;
		}

		static readonly List<LiveUpdate> updates = new List<LiveUpdate>();

		readonly Dictionary<Assembly, Pair> pairs = new Dictionary<Assembly, Pair>();
		readonly MethodInfo transpiler;

		/// <summary>Methods that get a new body, with the method that has it</summary>
		public readonly Dictionary<MethodBase, MethodBase> Bodies = new Dictionary<MethodBase, MethodBase>();

		public IEnumerable<Assembly> Assemblies => pairs.Keys;

		public LiveUpdate()
		{
			// Every update needs its own transpiler method. When a transaction fails, the transpiler of the previous update runs again
			var index = updates.Count;
			updates.Add(this);
			var name = "DevReloadLiveUpdate" + index;
			var type = AppDomain.CurrentDomain.DefineDynamicAssembly(new AssemblyName(name), AssemblyBuilderAccess.Run).DefineDynamicModule(name).DefineType(name, TypeAttributes.Public);
			var method = type.DefineMethod("Transpiler", MethodAttributes.Public | MethodAttributes.Static, typeof(IEnumerable<CodeInstruction>),
				new[] { typeof(IEnumerable<CodeInstruction>), typeof(ILGenerator), typeof(MethodBase) });
			_ = method.DefineParameter(1, ParameterAttributes.None, "instructions");
			_ = method.DefineParameter(2, ParameterAttributes.None, "generator");
			_ = method.DefineParameter(3, ParameterAttributes.None, "original");
			var il = method.GetILGenerator();
			il.Emit(OpCodes.Ldc_I4, index);
			il.Emit(OpCodes.Ldarg_1);
			il.Emit(OpCodes.Ldarg_2);
			il.Emit(OpCodes.Call, typeof(LiveUpdateInstructions).GetMethod(nameof(LiveUpdateInstructions.Get)));
			il.Emit(OpCodes.Ret);
			transpiler = type.CreateType().GetMethod("Transpiler");
		}

		public void Add(Assembly running, Assembly build, BuildComparer changes)
		{
			pairs[build] = new Pair { Running = running, NewTypes = changes.NewTypes };
			MethodBase Find(Mono.Cecil.MethodDefinition method) => build.ManifestModule.ResolveMethod(method.MetadataToken.ToInt32());
			foreach (var method in changes.Added.Where(method => method.HasBody))
			{
				var found = Find(method);
				Bodies[found] = found;
			}
			foreach (var method in changes.Changed.Concat(changes.Callers).Where(method => method.HasBody))
			{
				var found = Find(method);
				var target = Map(found);
				if (target == found) throw new MissingMethodException($"{found.FullDescription()} was not found in the running mod");
				Bodies[target] = found;
			}
		}

		/// <summary>Needs an open transaction</summary>
		public void Apply()
		{
			// This has to happen before any of them is compiled again
			foreach (var target in Bodies.Keys) DisableInlining(target);
			var harmony = new Harmony(Owner);
			// Before the transpilers of other mods, they would have seen this code after a restart as well
			foreach (var target in Bodies.Keys) _ = harmony.Patch(target, transpiler: new HarmonyMethod(transpiler) { priority = int.MaxValue });
		}

		// MonoMod does this for every patched method, but only at the time it is patched
		static readonly object platform = AccessTools.TypeByName("MonoMod.Core.Platforms.PlatformTriple")?.GetProperty("Current", AccessTools.all)?.GetValue(null);
		static readonly MethodInfo disableInlining = platform?.GetType().GetMethod("TryDisableInlining", new[] { typeof(MethodBase) });

		static void DisableInlining(MethodBase method) => disableInlining?.Invoke(platform, new object[] { method });

		/// <summary>Needs an open transaction</summary>
		public void Remove()
		{
			var harmony = new Harmony(Owner);
			foreach (var target in Bodies.Keys) harmony.Unpatch(target, transpiler);
		}

		static readonly List<OpCode> shortLoads = new List<OpCode> { OpCodes.Ldloc_0, OpCodes.Ldloc_1, OpCodes.Ldloc_2, OpCodes.Ldloc_3 };
		static readonly List<OpCode> shortStores = new List<OpCode> { OpCodes.Stloc_0, OpCodes.Stloc_1, OpCodes.Stloc_2, OpCodes.Stloc_3 };

		public static IEnumerable<CodeInstruction> GetInstructions(int index, ILGenerator generator, MethodBase original)
		{
			var update = updates[index];
			var source = update.Bodies[original];

			// The variables of the original method still exist, short forms like stloc.0 would use them
			var locals = (source.GetMethodBody()?.LocalVariables ?? new LocalVariableInfo[0]).OrderBy(local => local.LocalIndex)
				.Select(local => generator.DeclareLocal(update.Map(local.LocalType), local.IsPinned)).ToArray();
			// This declares its own variables next, in the same order
			var first = generator.DeclareLocal(typeof(object)).LocalIndex + 1;
			var instructions = PatchProcessor.GetOriginalInstructions(source, generator);
			foreach (var instruction in instructions)
			{
				if (instruction.operand is LocalBuilder used) instruction.operand = locals[used.LocalIndex - first];
				else if (shortLoads.IndexOf(instruction.opcode) is var load && load >= 0) SetLocal(OpCodes.Ldloc, load);
				else if (shortStores.IndexOf(instruction.opcode) is var store && store >= 0) SetLocal(OpCodes.Stloc, store);
				void SetLocal(OpCode opcode, int index)
				{
					instruction.opcode = opcode;
					instruction.operand = locals[index];
				}

				instruction.operand = instruction.operand switch
				{
					Type type => update.Map(type),
					FieldInfo field => update.Map(field),
					MethodBase method => update.Map(method),
					var other => other
				};
				foreach (var block in instruction.blocks)
					if (block.catchType != null) block.catchType = update.Map(block.catchType);
			}
			return instructions;
		}

		#region Mapping from the new build to the running classes

		Type Map(Type type)
		{
			if (type.IsGenericParameter) return type;
			if (type.HasElementType)
			{
				var element = type.GetElementType();
				var mapped = Map(element);
				if (mapped == element) return type;
				return type.IsByRef ? mapped.MakeByRefType() : type.IsPointer ? mapped.MakePointerType() : type.GetArrayRank() == 1 ? mapped.MakeArrayType() : mapped.MakeArrayType(type.GetArrayRank());
			}
			if (type.IsGenericType && !type.IsGenericTypeDefinition)
			{
				var definition = Map(type.GetGenericTypeDefinition());
				var arguments = type.GetGenericArguments();
				var mapped = arguments.Select(Map).ToArray();
				return definition == type.GetGenericTypeDefinition() && mapped.SequenceEqual(arguments) ? type : definition.MakeGenericType(mapped);
			}
			return pairs.TryGetValue(type.Assembly, out var pair) && !pair.NewTypes.Contains(type.FullName) ? pair.Running.GetType(type.FullName) ?? type : type;
		}

		// Types of both builds have the same names
		static string Signature(MethodBase method) =>
			$"{method.Name}`{(method.IsGenericMethod ? method.GetGenericArguments().Length : 0)}({string.Join(",", method.GetParameters().Select(p => p.ParameterType.ToString()))}){(method as MethodInfo)?.ReturnType}";

		FieldInfo Map(FieldInfo field)
		{
			var type = Map(field.DeclaringType);
			// A field that is not there is new, so the one of the new build is used
			return type == field.DeclaringType ? field : type.GetField(field.Name, AccessTools.allDeclared) ?? field;
		}

		MethodBase Map(MethodBase method)
		{
			if (method.DeclaringType == null) return method;
			var info = method as MethodInfo;
			var definition = info != null && info.IsGenericMethod && !info.IsGenericMethodDefinition ? info.GetGenericMethodDefinition() : method;
			var type = Map(method.DeclaringType);
			if (type != method.DeclaringType)
			{
				var candidates = method is ConstructorInfo ? type.GetConstructors(AccessTools.allDeclared).Cast<MethodBase>() : type.GetMethods(AccessTools.allDeclared);
				var mapped = pairs.ContainsKey(method.DeclaringType.Assembly)
					? candidates.FirstOrDefault(candidate => Signature(candidate) == Signature(definition))
					// for example List<T> with a class of the mod
					: candidates.First(candidate => candidate.MetadataToken == definition.MetadataToken);
				definition = mapped ?? definition;
			}
			if (definition == method || !(definition is MethodInfo { IsGenericMethodDefinition: true } generic)) return definition;
			return generic.MakeGenericMethod(info.GetGenericArguments().Select(Map).ToArray());
		}

		#endregion
	}
}
