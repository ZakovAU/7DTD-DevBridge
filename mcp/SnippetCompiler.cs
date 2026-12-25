using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace DevBridgeMcp;

/// <summary>Compiles C# statements against the DLLs of the running game</summary>
public static partial class SnippetCompiler
{
	const string Usings = """
		using System; using System.Collections; using System.Collections.Generic; using System.Linq; using System.Reflection; using System.Text;
		using HarmonyLib; using UnityEngine; using Object = UnityEngine.Object; using Random = UnityEngine.Random;
		""";

	[GeneratedRegex(@"\A(?:\s*using\s+[\w.= <>]+;)+")]
	private static partial Regex UsingRegex();
	[GeneratedRegex(@"\byield\s+(?:return|break)\b")]
	private static partial Regex YieldRegex();

	static readonly Dictionary<string, (DateTime Time, MetadataReference Reference)> cache = [];

	static MetadataReference Load(string file)
	{
		var time = File.GetLastWriteTimeUtc(file);
		lock (cache)
		{
			if (cache.TryGetValue(file, out var known) && known.Time == time) return known.Reference;
			// Not CreateFromFile, that would lock the file
			var reference = MetadataReference.CreateFromImage(File.ReadAllBytes(file), filePath: file);
			cache[file] = (time, reference);
			return reference;
		}
	}

	public static byte[] Compile(string code, JsonObject status)
	{
		var managed = GameFiles.ManagedFolder((string)status["gameFolder"]!);
		var files = Directory.GetFiles(managed, "*.dll").ToList();
		foreach (var mod in status["mods"]!.AsArray())
			files.AddRange(mod!["assemblies"]!.AsArray().Select(name => Path.Combine((string)mod["path"]!, (string)name! + ".dll"))
				.Where(file => File.Exists(file) && !Path.GetFileName(file).StartsWith("System.") && !File.Exists(Path.Combine(managed, Path.GetFileName(file)))));
		var references = files.DistinctBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase).Select(Load).ToList();

		var usings = UsingRegex().Match(code).Value;
		var body = code[usings.Length..];
		// Most calls are a single expression
		if (!body.TrimEnd().EndsWith(';') && TryCompile(usings, $"return (object)(\n#line 1\n{body}\n);", "object", references, out var expression, out _)) return expression;
		var isCoroutine = YieldRegex().IsMatch(body);
		var statements = $"\n#line 1\n{body}" + (body.TrimEnd().EndsWith(';') || body.TrimEnd().EndsWith('}') ? "" : ";") + (isCoroutine ? "" : "\nreturn null;");
		return TryCompile(usings, statements, isCoroutine ? "IEnumerator" : "object", references, out var result, out var errors) ? result : throw new ToolException("Does not compile:\n" + errors);
	}

	static bool TryCompile(string usings, string body, string type, List<MetadataReference> references, out byte[] result, out string errors)
	{
		var source = $"{Usings}\n{usings}\npublic static class DevBridgeSnippet {{ public static {type} Run() {{ {body}\n}} }}";
		var compilation = CSharpCompilation.Create("DevBridgeSnippet" + Guid.NewGuid().ToString("N"), [CSharpSyntaxTree.ParseText(source, new(LanguageVersion.Latest))], references,
			new(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release, allowUnsafe: true));
		using var stream = new MemoryStream();
		var emitted = compilation.Emit(stream, options: new EmitOptions());
		result = stream.ToArray();
		errors = string.Join("\n", emitted.Diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Take(15)
			.Select(diagnostic => $"line {diagnostic.Location.GetMappedLineSpan().StartLinePosition.Line + 1}: {diagnostic.Id} {diagnostic.GetMessage()}"));
		return emitted.Success;
	}
}
