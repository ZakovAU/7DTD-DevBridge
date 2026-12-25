using System.Text;
using System.Text.Json.Nodes;

namespace DevBridgeMcp;

/// <summary>Brings changed asset bundles, icons and other files of a project into the mod folder of the running game</summary>
public static class AssetSync
{
	const string Icons = "UIAtlases";

	public static async Task<bool> Apply(string folder, string modPath, StringBuilder report, CancellationToken cancellation)
	{
		if (string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(modPath)), StringComparison.OrdinalIgnoreCase)) return true;
		var bundles = new JsonArray();
		var icons = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		foreach (var content in ModInstaller.ContentFolders(folder))
		{
			// Has its own rules, see ProjectBuilder
			if (Path.GetFileName(content).Equals("Config", StringComparison.OrdinalIgnoreCase)) continue;
			var isIcons = Path.GetFileName(content).Equals(Icons, StringComparison.OrdinalIgnoreCase);
			foreach (var source in Directory.GetFiles(content, "*", SearchOption.AllDirectories))
			{
				// Written by Unity next to each bundle, not used by the game
				if (source.EndsWith(".manifest", StringComparison.OrdinalIgnoreCase) || source.EndsWith(".meta", StringComparison.OrdinalIgnoreCase)) continue;
				await WaitUntilWritten(source, cancellation);
				var relative = Path.GetRelativePath(folder, source);
				var target = Path.Combine(modPath, relative);
				if (File.Exists(target))
				{
					if (SameContent(source, target)) continue;
					if (File.GetLastWriteTimeUtc(target) > File.GetLastWriteTimeUtc(source))
					{
						_ = report.AppendLine($"NOT copied: {relative} is newer in the mod folder of the game than in the project");
						continue;
					}
				}
				if (IsBundle(source))
				{
					// The game has to release the old file first
					bundles.Add(new JsonObject { ["source"] = source, ["target"] = target });
					continue;
				}
				_ = Directory.CreateDirectory(Path.GetDirectoryName(target)!);
				File.Copy(source, target, true);
				_ = report.AppendLine($"Copied {relative}" + (isIcons ? "" : ", used when it is read the next time"));
				if (isIcons) _ = icons.Add(Path.GetDirectoryName(target)!);
			}
			var installed = Path.Combine(modPath, Icons);
			if (!isIcons || !Directory.Exists(installed) || !File.Exists(Path.Combine(modPath, ModInstaller.Marker))) continue;
			foreach (var target in Directory.GetFiles(installed, "*", SearchOption.AllDirectories))
			{
				var relative = Path.GetRelativePath(modPath, target);
				if (File.Exists(Path.Combine(folder, relative))) continue;
				File.Delete(target);
				_ = report.AppendLine("Deleted " + relative);
				_ = icons.Add(Path.GetDirectoryName(target)!);
			}
		}
		if (bundles.Count == 0 && icons.Count == 0) return true;

		var result = await GameConnection.Send("reload_assets", new() { ["bundles"] = bundles, ["icons"] = new JsonArray([.. icons.Select(icon => (JsonNode)icon)]) }, cancellation);
		var problems = result["problems"]!.AsArray();
		_ = report.AppendLine(problems.Count == 0 ? "Assets: OK" : "Assets: FAILED");
		foreach (var line in problems.Concat(result["report"]!.AsArray())) _ = report.AppendLine("  " + (string)line!);
		return problems.Count == 0;
	}

	/// <summary>Unity can still be building the bundle</summary>
	static async Task WaitUntilWritten(string file, CancellationToken cancellation)
	{
		for (var end = DateTime.UtcNow.AddSeconds(30); ;)
			try
			{
				using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
				return;
			}
			catch (IOException ex)
			{
				if (DateTime.UtcNow > end) throw new ToolException($"{file} can't be read: {ex.Message}");
				await Task.Delay(300, cancellation);
			}
	}

	static bool IsBundle(string file)
	{
		using var stream = Open(file);
		var start = new byte[7];
		return stream.ReadAtLeast(start, start.Length, false) == start.Length && Encoding.ASCII.GetString(start) == "UnityFS";
	}

	// The game keeps bundles open
	static FileStream Open(string file) => new(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

	static bool SameContent(string first, string second)
	{
		using var a = Open(first);
		using var b = Open(second);
		if (a.Length != b.Length) return false;
		byte[] x = new byte[1 << 16], y = new byte[1 << 16];
		while (true)
		{
			var read = a.ReadAtLeast(x, x.Length, false);
			if (read != b.ReadAtLeast(y, y.Length, false) || !x.AsSpan(0, read).SequenceEqual(y.AsSpan(0, read))) return false;
			if (read < x.Length) return true;
		}
	}
}
