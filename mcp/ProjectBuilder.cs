using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace DevReloadMcp;

/// <summary>Builds the project of a mod and applies the result to the running game</summary>
public static partial class ProjectBuilder
{
	[GeneratedRegex(@"^\s*(?<text>.*?(?:error|warning) [A-Z]+\d+: .*?)(?: \[[^\]]*\])?\s*$")]
	private static partial Regex DiagnosticRegex();

	static readonly SemaphoreSlim oneAtATime = new(1);

	public static string OutputFolder(string project) =>
		Path.Combine(GameConnection.DataFolder, "build", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(project.ToLowerInvariant())))[..16]);

	/// <returns>null for a mod without code</returns>
	public static string? FindProject(string path)
	{
		path = Path.GetFullPath(path);
		if (File.Exists(path) && path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)) return path;
		if (!Directory.Exists(path)) throw new ToolException($"There is no project '{path}'");
		var projects = Directory.GetFiles(path, "*.csproj");
		if (projects.Length == 0 && File.Exists(Path.Combine(path, "ModInfo.xml"))) return null;
		return projects.Length == 1 ? projects[0] : throw new ToolException($"Expected one .csproj file in '{path}' but there are {projects.Length}. Pass the path of the file");
	}

	/// <returns>Whether everything was applied, and a report</returns>
	public static async Task<(bool Success, string Report)> Apply(string path, string? modName, string? patchClass, string configuration, bool keepState, CancellationToken cancellation)
	{
		await oneAtATime.WaitAsync(cancellation);
		try
		{
			if (keepState && patchClass != null) throw new ToolException("keepState can't be used for a single patch class");
			var project = FindProject(path);
			var status = await GameConnection.Send("status", null, cancellation);
			var report = new StringBuilder();

			var folder = project == null ? Path.GetFullPath(path) : Path.GetDirectoryName(project)!;
			var mod = FindMod(status, project, folder, modName);
			var modPath = (string)mod["path"]!;
			var errorCount = (int)status["errorCount"]!;

			string? output = null;
			if (project != null)
			{
				output = OutputFolder(project);
				var watch = Stopwatch.StartNew();
				var (built, diagnostics) = await Build(project, output, configuration, cancellation);
				if (!built) return (false, "BUILD FAILED, the game was not changed\n" + diagnostics);
				_ = report.AppendLine($"Build OK ({watch.ElapsedMilliseconds} ms)");
				if (diagnostics.Length > 0) _ = report.AppendLine(diagnostics);
			}

			// New code and XML can already refer to them
			var success = await AssetSync.Apply(folder, modPath, report, cancellation);

			if (project != null)
			{
				CopyBuild(output!, Path.Combine(modPath, "HotReload"), mod["assemblies"]!.AsArray().Select(name => (string)name!));
				var arguments = new JsonObject { ["mod"] = (string)mod["name"]! };
				if (patchClass != null) arguments["class"] = patchClass;
				var result = await GameConnection.Send(keepState ? "update_mod" : "reload_mod", arguments, cancellation);
				var nothingNew = (bool)result["nothingNew"]!;
				_ = report.AppendLine(nothingNew ? "Code: no changes" : Reports.Reload("Code", result));
				if (!nothingNew && !(bool)result["success"]!) return (false, report.ToString());
			}

			foreach (var file in CopyConfig(Path.Combine(folder, "Config"), Path.Combine(modPath, "Config"))) _ = report.AppendLine(file);
			if ((bool)status["worldRunning"]!)
			{
				var xml = await GameConnection.Send("reload_xml", null, cancellation);
				success &= (bool)xml["success"]!;
				_ = report.AppendLine(Reports.Xml(xml));
			}
			else
				_ = report.AppendLine("XML: read when a world is started");

			// Problems of new code usually show up in the first frames
			await Task.Delay(500, cancellation);
			var errors = Reports.Errors(await GameConnection.Send("errors", new JsonObject { ["after"] = errorCount }, cancellation));
			if (errors.Length > 0) _ = report.AppendLine("Errors in the game since the reload started:").AppendLine(errors);
			return (success, report.ToString());
		}
		finally
		{
			_ = oneAtATime.Release();
		}
	}

	public static async Task<(bool Success, string Diagnostics)> Build(string project, string output, string configuration, CancellationToken cancellation)
	{
		var start = new ProcessStartInfo("dotnet")
		{
			// stdin and stdout of this process belong to the MCP connection
			RedirectStandardInput = true,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			WorkingDirectory = Path.GetDirectoryName(project)!
		};
		foreach (var argument in new[] { "build", project, "-c", configuration, "-o", output, "--nologo", "-v", "q", "-nodeReuse:false", "-p:DebugType=portable" }) start.ArgumentList.Add(argument);

		var lines = new List<string>();
		void Add(string? line)
		{
			if (line != null) lock (lines) lines.Add(line);
		}
		using var process = new Process { StartInfo = start };
		process.OutputDataReceived += (_, e) => Add(e.Data);
		process.ErrorDataReceived += (_, e) => Add(e.Data);
		_ = process.Start();
		process.StandardInput.Close();
		process.BeginOutputReadLine();
		process.BeginErrorReadLine();
		using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
		{
			timeout.CancelAfter(TimeSpan.FromMinutes(5));
			try
			{
				await process.WaitForExitAsync(timeout.Token);
			}
			catch (OperationCanceledException)
			{
				process.Kill(true);
				if (cancellation.IsCancellationRequested) throw;
				throw new ToolException("The build took longer than 5 minutes");
			}
		}

		string[] all;
		lock (lines) all = [.. lines];
		var diagnostics = all.Select(line => DiagnosticRegex().Match(line)).Where(match => match.Success).Select(match => match.Groups["text"].Value).Distinct().ToList();
		var errors = diagnostics.Where(line => line.Contains("error ")).ToList();
		if (process.ExitCode != 0) return (false, string.Join("\n", errors.Count > 0 ? errors.Take(30) : all.TakeLast(20)));
		return (true, string.Join("\n", diagnostics.Take(10)));
	}

	static JsonObject FindMod(JsonObject status, string? project, string folder, string? modName)
	{
		var mods = status["mods"]!.AsArray().Select(mod => mod!.AsObject()).ToList();
		modName ??= ModInstaller.NameOf(folder);
		var assembly = Path.GetFileNameWithoutExtension(project);
		return (modName != null
				? mods.FirstOrDefault(mod => string.Equals((string)mod["name"]!, modName, StringComparison.OrdinalIgnoreCase))
				: mods.FirstOrDefault(mod => mod["assemblies"]!.AsArray().Any(name => (string)name! == assembly)))
			?? throw new ToolException($"The game has no active mod '{modName ?? assembly}'. Active: {string.Join(", ", mods.Select(mod => mod["name"]))}. For a new mod use stop_game, install_mod and start_game");
	}

	static void CopyBuild(string output, string target, IEnumerable<string> assemblies)
	{
		var copied = false;
		foreach (var name in assemblies)
		{
			var dll = Path.Combine(output, name + ".dll");
			if (!File.Exists(dll)) continue;
			_ = Directory.CreateDirectory(target);
			// The mod reads the DLL and then the PDB that belongs to it
			foreach (var extension in new[] { ".pdb", ".dll" })
			{
				var source = Path.Combine(output, name + extension);
				if (!File.Exists(source)) continue;
				var destination = Path.Combine(target, name + extension);
				File.Copy(source, destination, true);
				// The newest file is used, an incremental build can leave an old time
				File.SetLastWriteTimeUtc(destination, DateTime.UtcNow);
			}
			copied = true;
		}
		if (!copied) throw new ToolException("The build has none of the DLLs of the mod: " + string.Join(", ", assemblies));
	}

	static List<string> CopyConfig(string source, string target)
	{
		var report = new List<string>();
		if (!Directory.Exists(source)) return report;
		foreach (var file in Directory.GetFiles(source, "*.*", SearchOption.AllDirectories))
		{
			var relative = Path.GetRelativePath(source, file);
			var destination = Path.Combine(target, relative);
			if (File.Exists(destination))
			{
				if (File.ReadAllBytes(file).AsSpan().SequenceEqual(File.ReadAllBytes(destination))) continue;
				if (File.GetLastWriteTimeUtc(destination) > File.GetLastWriteTimeUtc(file))
				{
					report.Add($"NOT copied: Config/{relative} is newer in the mod folder of the game than in the project");
					continue;
				}
			}
			_ = Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
			File.Copy(file, destination, true);
			report.Add($"Copied Config/{relative}");
		}
		return report;
	}
}
