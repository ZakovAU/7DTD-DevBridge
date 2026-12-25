using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

namespace DevReloadMcp;

/// <summary>
/// Starts the game with a separate folder for saves, settings and mods. The normal saves, settings and the files of the
/// installed game are not used or changed: mods from this folder are loaded before the ones of the game, so it can also
/// contain another version of Harmony.
/// </summary>
public static class GameLauncher
{
	/// <summary>DEVRELOAD_PROFILE overrides it</summary>
	public static string ProfileFolder => Environment.GetEnvironmentVariable("DEVRELOAD_PROFILE") is { Length: > 0 } wanted ? Path.GetFullPath(wanted) : Path.Combine(GameConnection.DataFolder, "profile");
	public static string ModsFolder => Path.Combine(ProfileFolder, "Mods");
	public static string LogFile => Path.Combine(ProfileFolder, "game.log");

	public static async Task<string> Start(string? world, string? save, bool creative, int width, int height, CancellationToken cancellation)
	{
		var report = new StringBuilder();
		if (GameConnection.IsRunning) _ = report.AppendLine("The game is already running");
		else
		{
			await StartProcess(width, height, cancellation);
			_ = report.AppendLine($"The game was started with the profile '{ProfileFolder}'");
		}
		if (world != null) _ = report.AppendLine(await OpenWorld(world, save ?? "DevReload", creative, cancellation));
		return report.ToString();
	}

	static async Task StartProcess(int width, int height, CancellationToken cancellation)
	{
		var game = GameFiles.RequireGameFolder();
		if (OperatingSystem.IsWindows() && Process.GetProcessesByName("steam").Length == 0) throw new ToolException("Steam is not running. The game needs it");
		if (Process.GetProcessesByName("7DaysToDie").Length > 0)
			throw new ToolException("7 Days to Die is already running without the reload mod. It has to be closed first, ask the user");

		PrepareProfile(game);
		WindowSettings.Restore();
		WindowSettings.Remember();
		var start = new ProcessStartInfo(Path.Combine(game, "7DaysToDie.exe")) { WorkingDirectory = game, UseShellExecute = false };
		foreach (var argument in new[]
		{
			"-noeac", "-skipintro", "-SkipNewsScreen=true", "-PlayerPrefsFile=true", "-UserDataFolder=" + ProfileFolder, "-logfile", LogFile,
			"-screen-fullscreen", "0", "-screen-width", width.ToString(), "-screen-height", height.ToString()
		}) start.ArgumentList.Add(argument);
		start.Environment["SteamAppId"] = start.Environment["SteamGameId"] = "251570";
		using var process = Process.Start(start)!;
		GameConnection.PreferredProcess = process.Id;
		_ = WindowSettings.RestoreAfter(process.Id);

		var end = DateTime.UtcNow.AddMinutes(5);
		while (true)
		{
			await Task.Delay(1000, cancellation);
			if (process.HasExited) throw new ToolException($"The game closed again. Log: {LogFile}\n{LogTail(30)}");
			if (GameConnection.IsRunning)
				try
				{
					if ((bool?)(await GameConnection.Send("status", null, cancellation))["atMainMenu"] == true) return;
				}
				catch (ToolException) { } // still starting
			if (DateTime.UtcNow > end) throw new ToolException($"The game runs, but did not reach the main menu within 5 minutes. A window may need the user, for example the license agreement at the first start. Log: {LogFile}\n{LogTail(15)}");
		}
	}

	static void PrepareProfile(string game)
	{
		var harmony = GameFiles.HarmonyFolder();
		if (!File.Exists(Path.Combine(harmony, "0Harmony.dll"))) throw new ToolException($"HarmonyX was not found in '{harmony}'. Build it (dotnet build Harmony -c Release -f net452) or set DEVRELOAD_HARMONY_DIR");
		var mod = Path.Combine(GameFiles.ProjectFolder(), "bin", "SevenDaysDevReload");
		if (!File.Exists(Path.Combine(mod, "SevenDaysDevReload.dll"))) throw new ToolException("The reload mod is not built yet: dotnet build SevenDaysDevReload.csproj -c Release");

		const string harmonyMod = "0_TFP_Harmony";
		CopyFolder(Path.Combine(game, "Mods", harmonyMod), Path.Combine(ModsFolder, harmonyMod));
		foreach (var file in Directory.GetFiles(harmony, "*.dll"))
			// Mods do not load with the newer version of this one
			if (!Path.GetFileName(file).Equals("System.ValueTuple.dll", StringComparison.OrdinalIgnoreCase)) File.Copy(file, Path.Combine(ModsFolder, harmonyMod, Path.GetFileName(file)), true);
		CopyFolder(mod, Path.Combine(ModsFolder, "SevenDaysDevReload"));

		// The game ignores the builds that were loaded while it was running
		foreach (var folder in Directory.GetDirectories(ModsFolder))
		{
			var newer = Path.Combine(folder, "HotReload");
			if (!Directory.Exists(newer) || !File.Exists(Path.Combine(folder, ModInstaller.Marker))) continue;
			foreach (var file in Directory.GetFiles(newer)) File.Copy(file, Path.Combine(folder, Path.GetFileName(file)), true);
			Directory.Delete(newer, true);
		}
	}

	public static void CopyFolder(string source, string target)
	{
		_ = Directory.CreateDirectory(target);
		foreach (var file in Directory.GetFiles(source)) File.Copy(file, Path.Combine(target, Path.GetFileName(file)), true);
		foreach (var folder in Directory.GetDirectories(source)) CopyFolder(folder, Path.Combine(target, Path.GetFileName(folder)));
	}

	public static async Task<string> OpenWorld(string world, string save, bool creative, CancellationToken cancellation)
	{
		var errorCount = (int)(await GameConnection.Send("status", null, cancellation))["errorCount"]!;
		var result = await GameConnection.Send("open_world", new() { ["world"] = world, ["save"] = save, ["creative"] = creative }, cancellation);
		var end = DateTime.UtcNow.AddMinutes(8);
		var failed = 0;
		while (true)
		{
			await Task.Delay(2000, cancellation);
			var status = await GameConnection.Send("status", null, cancellation);
			if ((bool)status["ready"]!) return $"{((bool)result["existing"]! ? "Loaded" : "Created")} '{save}' in the world '{world}'";
			// The world never gets ready then, or is damaged
			var errors = await GameConnection.Send("errors", new() { ["after"] = errorCount }, cancellation);
			var broken = errors["errors"]!.AsArray().Where(error => ((string)error!["message"]!).Contains("XML loader: Loading and parsing")).Select(error => error!.DeepClone()).ToArray();
			if (broken.Length > 0)
				throw new ToolException("The world can't be loaded because of invalid XML. The first error usually causes the others. Use stop_game, fix it (install_mod) and start again:\n" + Reports.Errors(new() { ["errors"] = new JsonArray([broken[0]]) }));
			// The menu is still there for a moment after the start
			failed = (bool)status["atMainMenu"]! ? failed + 1 : 0;
			if (failed > 5) throw new ToolException("The world was not started:\n" + Reports.Errors(await GameConnection.Send("errors", null, cancellation)));
			if (DateTime.UtcNow > end) throw new ToolException("The world was not ready within 8 minutes. Look at a screenshot, a window may need an answer. Errors since then:\n" + Reports.Errors(errors));
		}
	}

	public static async Task<string> Stop(CancellationToken cancellation)
	{
		using var process = Process.GetProcessById(GameConnection.ProcessId);
		_ = await GameConnection.Send("quit", null, cancellation);
		using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
		timeout.CancelAfter(TimeSpan.FromMinutes(2));
		try
		{
			await process.WaitForExitAsync(timeout.Token);
		}
		catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
		{
			throw new ToolException("The game was asked to close, but is still running after 2 minutes");
		}
		WindowSettings.Restore();
		return "The world was saved and the game was closed";
	}

	/// <summary>For a game that does not answer anymore</summary>
	public static string LogTail(int lines, string? contains = null)
	{
		if (!File.Exists(LogFile)) return "There is no log";
		using var stream = new FileStream(LogFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
		using var reader = new StreamReader(stream);
		var all = new List<string>();
		while (reader.ReadLine() is { } line)
			if (line.Length > 0 && (contains == null || line.Contains(contains, StringComparison.OrdinalIgnoreCase))) all.Add(line);
		return string.Join("\n", all.TakeLast(lines));
	}
}
