using ICSharpCode.Decompiler;
using ICSharpCode.Decompiler.CSharp;
using ICSharpCode.Decompiler.Metadata;
using Mono.Cecil;
using Mono.Cecil.Cil;
using EntityHandle = System.Reflection.Metadata.EntityHandle;
using MetadataTokens = System.Reflection.Metadata.Ecma335.MetadataTokens;

namespace DevBridgeMcp;

/// <summary>Looks things up in the code of the game or of other mods. Works without a running game</summary>
public static class CodeIndex
{
	static readonly Dictionary<string, (DateTime Time, ModuleDefinition Module)> modules = new(StringComparer.OrdinalIgnoreCase);

	static List<string> Files(string? dll)
	{
		if (dll != null)
		{
			if (File.Exists(dll)) return [Path.GetFullPath(dll)];
			var inGame = Path.Combine(GameFiles.ManagedFolder(GameFiles.RequireGameFolder()), Path.GetFileName(dll));
			return File.Exists(inGame) ? [inGame] : throw new ToolException($"There is no DLL '{dll}'");
		}
		var managed = GameFiles.ManagedFolder(GameFiles.RequireGameFolder());
		return new[] { "Assembly-CSharp.dll", "Assembly-CSharp-firstpass.dll" }.Select(name => Path.Combine(managed, name)).Where(File.Exists).ToList();
	}

	static ModuleDefinition Load(string file)
	{
		var time = File.GetLastWriteTimeUtc(file);
		lock (modules)
		{
			if (modules.TryGetValue(file, out var known) && known.Time == time) return known.Module;
			var resolver = new DefaultAssemblyResolver();
			resolver.AddSearchDirectory(Path.GetDirectoryName(file));
			if (GameFiles.GameFolder.Length > 0) resolver.AddSearchDirectory(GameFiles.ManagedFolder(GameFiles.GameFolder));
			var module = ModuleDefinition.ReadModule(new MemoryStream(File.ReadAllBytes(file)), new ReaderParameters { AssemblyResolver = resolver });
			modules[file] = (time, module);
			return module;
		}
	}

	static bool IsGenerated(IMemberDefinition member) => member.Name.Contains('<') || member.DeclaringType != null && IsGenerated(member.DeclaringType);

	static string Name(TypeReference type) => type.FullName.Replace('/', '.');

	static string Signature(IMemberDefinition member) => member switch
	{
		TypeDefinition type => (type.IsInterface ? "interface " : type.IsEnum ? "enum " : type.IsValueType ? "struct " : "class ") + Name(type)
			+ (type.BaseType is { } parent && parent.FullName is not ("System.Object" or "System.ValueType" or "System.Enum") ? " : " + parent.Name : ""),
		MethodDefinition method => $"{Name(method.DeclaringType)}.{method.Name}({string.Join(", ", method.Parameters.Select(parameter => parameter.ParameterType.Name + " " + parameter.Name))}) : {method.ReturnType.Name}{(method.IsStatic ? " [static]" : "")}",
		FieldDefinition field => $"{Name(field.DeclaringType)}.{field.Name} : {field.FieldType.Name}{(field.IsStatic ? " [static]" : "")}",
		PropertyDefinition property => $"{Name(property.DeclaringType)}.{property.Name} : {property.PropertyType.Name} [property]",
		_ => member.FullName
	};

	public static string Search(string query, string kind, string? dll, int limit)
	{
		query = query.Trim();
		var found = new List<(int Rank, string Text)>();
		void Add(string name, Func<string> text)
		{
			if (name.Contains(query, StringComparison.OrdinalIgnoreCase))
				found.Add((name.Equals(query, StringComparison.OrdinalIgnoreCase) ? 0 : name.StartsWith(query, StringComparison.OrdinalIgnoreCase) ? 1 : 2, text()));
		}
		foreach (var type in Files(dll).SelectMany(file => Load(file).GetTypes()))
		{
			if (kind == "string")
			{
				foreach (var method in type.Methods.Where(method => method.HasBody))
					foreach (var text in method.Body.Instructions.Select(instruction => instruction.Operand).OfType<string>().Distinct())
						Add(text, () => $"\"{(text.Length > 100 ? text[..100] + "..." : text)}\" in {Name(type)}.{method.Name}");
				continue;
			}
			if (IsGenerated(type)) continue;
			if (kind is "any" or "type") Add(query.Contains('.') ? Name(type) : type.Name, () => Signature(type));
			if (kind is not ("any" or "member")) continue;
			foreach (var member in type.Methods.Where(method => !method.IsGetter && !method.IsSetter && !method.IsConstructor).Cast<IMemberDefinition>().Concat(type.Fields).Concat(type.Properties).Where(member => !IsGenerated(member)))
				Add(query.Contains('.') ? $"{Name(type)}.{member.Name}" : member.Name, () => Signature(member));
		}
		if (found.Count == 0) return "Nothing found";
		var lines = found.OrderBy(entry => entry.Rank).ThenBy(entry => entry.Text.Length).Select(entry => entry.Text).Distinct().ToList();
		return string.Join("\n", lines.Take(limit)) + (lines.Count > limit ? $"\n... {lines.Count - limit} more" : "");
	}

	static (string File, TypeDefinition Type, string? Member) Find(string name, string? dll)
	{
		name = name.Trim().Replace('/', '.').Replace('+', '.');
		var files = Files(dll);
		TypeDefinition? FindType(string file, string typeName)
		{
			var types = Load(file).GetTypes().Where(type => Name(type).Equals(typeName, StringComparison.OrdinalIgnoreCase)).ToList();
			if (types.Count == 0) types = Load(file).GetTypes().Where(type => type.Name.Equals(typeName, StringComparison.OrdinalIgnoreCase) || Name(type).EndsWith("." + typeName, StringComparison.OrdinalIgnoreCase)).ToList();
			return types.FirstOrDefault(type => Name(type) == typeName || type.Name == typeName) ?? types.FirstOrDefault();
		}
		foreach (var file in files)
			if (FindType(file, name) is { } type) return (file, type, null);
		var dot = name.LastIndexOf('.');
		if (dot > 0)
			foreach (var file in files)
				if (FindType(file, name[..dot].TrimEnd('.')) is { } type) return (file, type, name[(dot + 1)..]);
		throw new ToolException($"There is no type '{name}'. Use search_code");
	}

	static IEnumerable<TypeDefinition> WithBases(TypeDefinition type)
	{
		for (var current = type; current != null; current = Resolve(current.BaseType)) yield return current;
	}

	static TypeDefinition? Resolve(TypeReference? type)
	{
		try
		{
			return type?.Resolve();
		}
		catch (AssemblyResolutionException)
		{
			return null;
		}
	}

	static List<IMemberDefinition> Members(TypeDefinition type, string name) =>
		[.. type.Methods.Where(method => method.Name == name || method.IsConstructor && !method.IsStatic && name is "ctor" or ".ctor").Cast<IMemberDefinition>()
			.Concat(type.Fields.Where(field => field.Name == name)).Concat(type.Properties.Where(property => property.Name == name)).Concat(type.Events.Where(e => e.Name == name))
			.DistinctBy(member => member.MetadataToken)];

	public static string Decompile(string name, string? dll, int startLine, int maxLines)
	{
		var (file, type, memberName) = Find(name, dll);
		var declaring = type;
		var members = new List<IMemberDefinition>();
		if (memberName != null)
		{
			foreach (var candidate in WithBases(type).Where(candidate => candidate.Module == type.Module))
			{
				members = Members(candidate, memberName);
				declaring = candidate;
				if (members.Count > 0) break;
			}
			if (members.Count == 0) throw new ToolException($"{Name(type)} has no member '{memberName}'. Members:\n{Overview(type)}");
		}

		using var module = new PEFile(file, new MemoryStream(File.ReadAllBytes(file)));
		var resolver = new UniversalAssemblyResolver(file, false, module.DetectTargetFrameworkId());
		if (GameFiles.GameFolder.Length > 0) resolver.AddSearchDirectory(GameFiles.ManagedFolder(GameFiles.GameFolder));
		var decompiler = new CSharpDecompiler(module, resolver, new DecompilerSettings { ThrowOnAssemblyResolveErrors = false });
		EntityHandle Handle(IMemberDefinition member) => MetadataTokens.EntityHandle(member.MetadataToken.ToInt32());

		var text = members.Count > 0 ? $"// {Name(declaring)}\n" + decompiler.DecompileAsString(members.Select(Handle)) : decompiler.DecompileAsString(Handle(type));
		var lines = text.Replace("\r", "").Split('\n').Where(line => !line.TrimStart().StartsWith("[PublicizedFrom(")).ToList();
		if (members.Count == 0 && startLine <= 1 && lines.Count > maxLines)
			return $"{Signature(type)} has {lines.Count} lines. Use '{type.Name}.Member' for single members, or startLine to read everything. Members:\n{Overview(type)}";
		var selected = lines.Skip(Math.Max(0, startLine - 1)).Take(maxLines).ToList();
		return string.Join("\n", selected) + (startLine - 1 + selected.Count < lines.Count ? $"\n... {lines.Count} lines, continue with startLine {startLine + selected.Count}" : "");
	}

	static string Overview(TypeDefinition type) => string.Join("\n", type.NestedTypes.Where(nested => !IsGenerated(nested)).Cast<IMemberDefinition>().Concat(type.Fields).Concat(type.Properties)
		.Concat(type.Methods.Where(method => !method.IsGetter && !method.IsSetter)).Where(member => !IsGenerated(member)).Select(member => "  " + Signature(member).Replace(Name(type) + ".", "")));

	public static string FindUsages(string name, string? dll, int limit)
	{
		var (_, type, memberName) = Find(name, null);
		// Calls of an overridden method usually refer to the base class
		var owners = memberName == null ? [type.FullName] : WithBases(type).Where(owner => owner == type || Members(owner, memberName).Count > 0).Select(owner => owner.FullName).ToHashSet();
		var names = memberName == null ? null : new HashSet<string> { memberName, "get_" + memberName, "set_" + memberName, "add_" + memberName, "remove_" + memberName };
		if (memberName != null && owners.Count == 1 && Members(type, memberName).Count == 0) throw new ToolException($"{Name(type)} has no member '{memberName}'");

		var found = new List<string>();
		foreach (var user in Files(dll).SelectMany(file => Load(file).GetTypes()))
		{
			if (memberName == null)
			{
				if (user.BaseType?.FullName == type.FullName) found.Add($"{Name(user)} (derived class)");
				else if (user.Interfaces.Any(implemented => implemented.InterfaceType.FullName == type.FullName)) found.Add($"{Name(user)} (implements)");
				found.AddRange(user.Fields.Where(field => !IsGenerated(field) && field.FieldType.FullName == type.FullName).Select(field => $"{Name(user)}.{field.Name} (field)"));
			}
			foreach (var method in user.Methods.Where(method => method.HasBody))
			{
				var kinds = new HashSet<string>();
				foreach (var instruction in method.Body.Instructions)
				{
					var matches = instruction.Operand switch
					{
						TypeReference reference => names == null && reference.FullName == type.FullName,
						MemberReference reference => reference.DeclaringType != null && owners.Contains(reference.DeclaringType.GetElementType().FullName) && (names == null || names.Contains(reference.Name)),
						_ => false
					};
					if (matches) _ = kinds.Add(instruction.OpCode.Code switch
					{
						Code.Stfld or Code.Stsfld => "writes",
						Code.Ldfld or Code.Ldsfld or Code.Ldflda or Code.Ldsflda => "reads",
						Code.Newobj => "creates",
						Code.Call or Code.Callvirt => "calls",
						_ => "refers to it"
					});
				}
				if (kinds.Count > 0) found.Add($"{Name(user)}.{method.Name} ({string.Join(", ", kinds)})");
			}
		}
		if (found.Count == 0) return "Not used in this code. It may be used through reflection, Unity messages or XML class names";
		var lines = found.Distinct().ToList();
		return string.Join("\n", lines.Take(limit)) + (lines.Count > limit ? $"\n... {lines.Count - limit} more" : "");
	}
}
