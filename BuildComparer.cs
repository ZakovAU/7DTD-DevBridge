using Mono.Cecil;
using Mono.Cecil.Cil;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace SevenDaysDevReload
{
	/// <summary>Finds out which methods are different in a new build of an assembly, and whether the running one can be updated in place</summary>
	internal class BuildComparer
	{
		/// <summary>Reasons why it is not possible</summary>
		public readonly List<string> Problems = new List<string>();
		public readonly List<string> Notes = new List<string>();

		/// <summary>Full names (reflection syntax) of types whose new version is used instead of the running one, or that did not exist</summary>
		public readonly HashSet<string> NewTypes = new HashSet<string>();
		/// <summary>Methods of existing types with a different body</summary>
		public readonly List<MethodDefinition> Changed = new List<MethodDefinition>();
		/// <summary>Unchanged methods that can contain a copy of a small changed method, because the runtime inlined it</summary>
		public readonly List<MethodDefinition> Callers = new List<MethodDefinition>();
		/// <summary>Full names of small changed methods</summary>
		public readonly HashSet<string> Inlined = new HashSet<string>();
		/// <summary>Methods which only exist in the new build but need to work with the types that are already running</summary>
		public readonly List<MethodDefinition> Added = new List<MethodDefinition>();
		/// <summary>Annotated patch classes that have to be applied again from the new build, or were removed from it</summary>
		public readonly List<string> PatchClasses = new List<string>();
		public readonly List<string> RemovedPatchClasses = new List<string>();

		readonly Dictionary<string, TypeDefinition> oldTypes, newTypes;
		readonly ModuleDefinition newModule;

		public BuildComparer(ModuleDefinition oldModule, ModuleDefinition newModule)
		{
			this.newModule = newModule;
			oldTypes = oldModule.GetTypes().Where(type => type.Name != "<Module>").ToDictionary(type => type.FullName);
			newTypes = newModule.GetTypes().Where(type => type.Name != "<Module>").ToDictionary(type => type.FullName);
			FindNewTypes();
			foreach (var type in newTypes.Values) Compare(type);
			FindCallers();
			foreach (var method in Changed.Concat(Added).Where(HasSpecialCatch))
				Problems.Add($"{ReflectionName(method.DeclaringType)}.{method.Name} has several catch blocks for one try, or \"catch when\"");
			RemovedPatchClasses.AddRange(oldTypes.Values.Where(type => IsPatchClass(type) && !newTypes.ContainsKey(type.FullName)).Select(ReflectionName));
		}

		public static string ReflectionName(TypeReference type) => type.FullName.Replace('/', '+');

		static bool IsGenerated(TypeDefinition type) => type.Name.StartsWith("<") || (type.DeclaringType != null && IsGenerated(type.DeclaringType));

		static bool IsData(TypeDefinition type) => type.FullName.StartsWith("<PrivateImplementationDetails>");

		static bool IsStateMachine(TypeDefinition type) => type.Methods.Any(method => method.Name == "MoveNext");

		bool IsNew(TypeReference type) => NewTypes.Contains(ReflectionName(type.GetElementType()));

		static string Key(MethodReference method) => method.FullName + "`" + method.GenericParameters.Count;

		#region Text versions for comparing

		static string Text(MethodDefinition method)
		{
			if (!method.HasBody) return "";
			var body = method.Body;
			var index = new Dictionary<Instruction, int>();
			foreach (var instruction in body.Instructions) index[instruction] = index.Count;
			string At(Instruction instruction) => instruction == null ? "end" : index[instruction].ToString();

			var text = new StringBuilder();
			_ = text.Append(body.InitLocals).Append('|').Append(string.Join(",", body.Variables.Select(variable => variable.VariableType.FullName))).Append('\n');
			foreach (var instruction in body.Instructions)
			{
				_ = text.Append(instruction.OpCode.Code).Append(' ');
				_ = instruction.Operand switch
				{
					null => text,
					Instruction target => text.Append(At(target)),
					Instruction[] targets => text.Append(string.Join(",", targets.Select(At))),
					VariableDefinition variable => text.Append(variable.Index),
					ParameterDefinition parameter => text.Append(parameter.Index),
					float number => text.Append(number.ToString("R")),
					double number => text.Append(number.ToString("R")),
					var other => text.Append(other)
				};
				_ = text.Append('\n');
			}
			foreach (var handler in body.ExceptionHandlers)
				_ = text.Append($"{handler.HandlerType} {At(handler.TryStart)} {At(handler.TryEnd)} {At(handler.HandlerStart)} {At(handler.HandlerEnd)} {At(handler.FilterStart)} {handler.CatchType?.FullName}\n");
			return text.ToString();
		}

		static string Fields(TypeDefinition type, bool isStatic) =>
			string.Join("\n", type.Fields.Where(field => field.IsStatic == isStatic && !field.HasConstant).Select(field => field.FullName));

		static string Shape(TypeDefinition type) => string.Join("\n",
			type.Methods.Select(Key).OrderBy(key => key, StringComparer.Ordinal).Concat(new[] { Fields(type, false), Fields(type, true), type.BaseType?.FullName }));

		static string HarmonyAttributes(ICustomAttributeProvider provider)
		{
			string Value(CustomAttributeArgument argument) => argument.Value switch
			{
				CustomAttributeArgument[] items => "[" + string.Join(",", items.Select(Value)) + "]",
				CustomAttributeArgument item => Value(item),
				var value => value + ""
			};
			return string.Join("\n", provider.CustomAttributes.Where(attribute => attribute.AttributeType.Namespace == "HarmonyLib")
				.Select(attribute => attribute.AttributeType.Name + "(" + string.Join(",", attribute.ConstructorArguments.Select(Value)) + ")"));
		}

		static bool IsPatchClass(TypeDefinition type) => HarmonyAttributes(type).Length > 0 || type.Methods.Any(method => HarmonyAttributes(method).Length > 0);

		// Everything that decides what is patched and how
		static string PatchShape(TypeDefinition type) => HarmonyAttributes(type) + string.Join("\n", type.Methods.Where(method => !method.Name.StartsWith("<"))
			.Select(method => Key(method) + string.Join(",", method.Parameters.Select(parameter => parameter.Name + HarmonyAttributes(parameter))) + HarmonyAttributes(method)));

		#endregion

		// All types from the same assembly that are part of a reference
		IEnumerable<TypeReference> OwnTypes(TypeReference type)
		{
			switch (type)
			{
				case null:
				case GenericParameter _:
					break;
				case GenericInstanceType generic:
					foreach (var part in generic.GenericArguments.Append(generic.ElementType).SelectMany(OwnTypes)) yield return part;
					break;
				case TypeSpecification specification:
					foreach (var part in OwnTypes(specification.ElementType)) yield return part;
					break;
				default:
					if (type.Scope == newModule) yield return type;
					break;
			}
		}

		IEnumerable<TypeReference> OwnTypes(MethodDefinition method)
		{
			if (!method.HasBody) return Enumerable.Empty<TypeReference>();
			IEnumerable<TypeReference> Operand(object operand) => operand switch
			{
				TypeReference type => OwnTypes(type),
				FieldReference field => OwnTypes(field.DeclaringType).Concat(OwnTypes(field.FieldType)),
				MethodReference called => OwnTypes(called.DeclaringType).Concat(OwnTypes(called.ReturnType))
					.Concat(called.Parameters.SelectMany(parameter => OwnTypes(parameter.ParameterType)))
					.Concat(called is GenericInstanceMethod generic ? generic.GenericArguments.SelectMany(OwnTypes) : Enumerable.Empty<TypeReference>()),
				_ => Enumerable.Empty<TypeReference>()
			};
			return method.Body.Instructions.SelectMany(instruction => Operand(instruction.Operand))
				.Concat(method.Body.Variables.SelectMany(variable => OwnTypes(variable.VariableType)))
				.Concat(method.Body.ExceptionHandlers.SelectMany(handler => OwnTypes(handler.CatchType)));
		}

		void FindNewTypes()
		{
			foreach (var type in newTypes.Values)
			{
				if (IsData(type)) continue;
				if (!oldTypes.TryGetValue(type.FullName, out var old)) _ = NewTypes.Add(ReflectionName(type));
				// The compiler numbers lambdas, so with a different set of them the same name can mean another one. Existing delegates keep the old code
				else if (IsGenerated(type) && Shape(type) != Shape(old)) _ = NewTypes.Add(ReflectionName(type));
				// Coroutines that are running can't continue in the middle of different code
				else if (IsGenerated(type) && IsStateMachine(type) && type.Methods.Any(method => Text(method) != Text(old.Methods.First(m => Key(m) == Key(method)))))
					_ = NewTypes.Add(ReflectionName(type));
			}
			// Coroutines and closures that use one of these need to be new as well
			bool found;
			do
			{
				found = false;
				foreach (var type in newTypes.Values.Where(type => IsGenerated(type) && !IsData(type) && !IsNew(type)))
					if (type.Fields.Any(field => OwnTypes(field.FieldType).Any(IsNew)) || (IsStateMachine(type) && type.Methods.Any(method => OwnTypes(method).Any(IsNew))))
						found |= NewTypes.Add(ReflectionName(type));
			} while (found);
		}

		void Compare(TypeDefinition type)
		{
			if (IsData(type) || type.IsEnum || type.IsInterface && !oldTypes.ContainsKey(type.FullName)) return;
			var name = ReflectionName(type);
			if (IsNew(type))
			{
				if (OwnTypes(type.BaseType).Concat(type.Interfaces.SelectMany(i => OwnTypes(i.InterfaceType))).Any(used => !IsNew(used)))
					Problems.Add($"{name} is new and derives from another class of the mod");
				foreach (var method in type.Methods) AddNew(method);
				if (!IsGenerated(type) && IsPatchClass(type)) PatchClasses.Add(name);
				return;
			}

			var old = oldTypes[type.FullName];
			if (type.BaseType?.FullName != old.BaseType?.FullName) Problems.Add($"{name} has a different base class");
			if (string.Join(",", type.Interfaces.Select(i => i.InterfaceType.FullName)) != string.Join(",", old.Interfaces.Select(i => i.InterfaceType.FullName))) Problems.Add($"{name} has different interfaces");
			if (Fields(type, false) != Fields(old, false)) Problems.Add($"{name} has different instance fields");
			foreach (var field in type.Fields.Where(field => field.IsStatic && !field.HasConstant && !IsGenerated(type)))
			{
				var before = old.Fields.FirstOrDefault(f => f.Name == field.Name);
				if (before != null && (before.FullName != field.FullName || !before.IsStatic || before.HasConstant)) Problems.Add($"Static field {name}.{field.Name} has a different type");
				if (before == null && OwnTypes(field.FieldType).Any(used => !IsNew(used))) Problems.Add($"New static field {name}.{field.Name} uses another class of the mod");
			}

			// Such a class is applied again as a whole, with code that uses the existing static fields
			var applyAgain = !IsGenerated(type) && (IsPatchClass(type) || IsPatchClass(old)) && PatchShape(type) != PatchShape(old);
			if (applyAgain) PatchClasses.Add(name);

			var oldMethods = old.Methods.ToDictionary(Key);
			foreach (var method in type.Methods)
			{
				if (!oldMethods.TryGetValue(Key(method), out var before))
				{
					if (method.IsVirtual) Problems.Add($"{name}.{method.Name} is a new virtual method or override");
					else if (method.Name != ".cctor") AddNew(method);
					continue;
				}
				if (method.IsVirtual != before.IsVirtual || method.IsStatic != before.IsStatic) Problems.Add($"{name}.{method.Name} has different modifiers");
				if (applyAgain && method.Name != ".cctor") AddNew(method);
				if (Text(method) == Text(before) && !OwnTypes(method).Any(IsNew)) continue;
				if (method.Name == ".cctor")
				{
					if (!IsGenerated(type)) Notes.Add($"Static fields of {name} keep their values, changed initial values are only used after a restart");
				}
				else if (IsGeneric(method)) Problems.Add($"{name}.{method.Name} is generic");
				else Changed.Add(method);
			}
			foreach (var before in old.Methods.Where(method => method.IsVirtual && !type.Methods.Any(m => Key(m) == Key(method)))) Problems.Add($"{name}.{before.Name} was virtual and no longer exists");
		}

		// The limit of Mono is lower, but this only costs a bit of time
		static bool CanBeInlined(MethodDefinition method) => method.HasBody && !method.NoInlining && (method.Body.CodeSize <= 64 || method.AggressiveInlining);

		void FindCallers()
		{
			var done = new HashSet<string>(Changed.Concat(Added).Select(method => method.FullName));
			foreach (var method in Changed)
				if (oldTypes[method.DeclaringType.FullName].Methods.Any(old => Key(old) == Key(method) && CanBeInlined(old))) _ = Inlined.Add(method.FullName);

			var candidates = newTypes.Values.Where(type => !IsNew(type) && !IsData(type)).SelectMany(type => type.Methods)
				.Where(method => method.HasBody && method.Name != ".cctor" && !done.Contains(method.FullName) && oldTypes[method.DeclaringType.FullName].Methods.Any(old => Key(old) == Key(method))).ToList();
			bool found;
			do
			{
				found = false;
				foreach (var method in candidates.ToList())
				{
					if (!method.Body.Instructions.Any(i => i.Operand is MethodReference called && Inlined.Contains(called.FullName))) continue;
					_ = candidates.Remove(method);
					if (IsGeneric(method) || HasSpecialCatch(method))
					{
						Notes.Add($"{ReflectionName(method.DeclaringType)}.{method.Name} {(IsGeneric(method) ? "is generic" : "has several catch blocks or \"catch when\"")} and may keep using old versions of small methods");
						continue;
					}
					Callers.Add(method);
					// The caller can be inlined as well
					if (CanBeInlined(method)) found |= Inlined.Add(method.FullName);
				}
			} while (found);
		}

		/// <summary>Harmony doesn't keep the behavior of these when a method has a transpiler</summary>
		static bool HasSpecialCatch(MethodDefinition method) => method.HasBody && (method.Body.ExceptionHandlers.Any(handler => handler.HandlerType == ExceptionHandlerType.Filter)
			|| method.Body.ExceptionHandlers.GroupBy(handler => (handler.TryStart, handler.TryEnd)).Any(group => group.Count() > 1));

		static bool IsGeneric(MethodDefinition method)
		{
			if (method.HasGenericParameters) return true;
			for (var type = method.DeclaringType; type != null; type = type.DeclaringType)
				if (type.HasGenericParameters) return true;
			return false;
		}

		void AddNew(MethodDefinition method)
		{
			// Code that has nothing to do with existing classes can stay as it is
			if (!OwnTypes(method).Any(used => !IsNew(used))) return;
			if (IsGeneric(method)) Problems.Add($"{ReflectionName(method.DeclaringType)}.{method.Name} is generic and uses other classes of the mod");
			else if (method.Name == ".cctor") Problems.Add($"Static fields of {ReflectionName(method.DeclaringType)} use other classes of the mod");
			else Added.Add(method);
		}
	}
}
