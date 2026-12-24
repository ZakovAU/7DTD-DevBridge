using Microsoft.Win32;
using System.Text.RegularExpressions;

namespace DevReloadMcp;

/// <summary>Finds the installed game and the files of this project</summary>
public static partial class GameFiles
{
	const string DefaultFolder = @"C:\Program Files (x86)\Steam\steamapps\common\7 Days To Die";

	[GeneratedRegex("\"path\"\\s+\"(?<path>[^\"]+)\"")]
	private static partial Regex LibraryRegex();

	/// <summary>The folder of the installed game. DEVRELOAD_GAME_DIR overrides it</summary>
	public static string GameFolder { get; } = Find();

	static string Find()
	{
		var candidates = new List<string>();
		if (Environment.GetEnvironmentVariable("DEVRELOAD_GAME_DIR") is { Length: > 0 } wanted) candidates.Add(wanted);
		else
		{
			if (OperatingSystem.IsWindows() && Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) is string steam)
			{
				var libraries = Path.Combine(steam, "steamapps", "libraryfolders.vdf");
				if (File.Exists(libraries))
					candidates.AddRange(LibraryRegex().Matches(File.ReadAllText(libraries)).Select(match => Path.Combine(match.Groups["path"].Value.Replace(@"\\", @"\"), "steamapps", "common", "7 Days To Die")));
			}
			candidates.Add(DefaultFolder);
		}
		return candidates.FirstOrDefault(folder => Directory.Exists(Path.Combine(folder, "7DaysToDie_Data"))) ?? "";
	}

	public static string RequireGameFolder() =>
		GameFolder.Length > 0 ? GameFolder : throw new ToolException("7 Days to Die was not found. Set the environment variable DEVRELOAD_GAME_DIR to its folder");

	/// <summary>DLL folder of the client or of a dedicated server</summary>
	public static string ManagedFolder(string gameFolder) =>
		new[] { "7DaysToDie_Data", "7DaysToDieServer_Data" }.Select(data => Path.Combine(gameFolder, data, "Managed")).FirstOrDefault(Directory.Exists)
			?? throw new ToolException($"There are no game DLLs in '{gameFolder}'");

	/// <summary>The folder of the reload mod's project</summary>
	public static string ProjectFolder()
	{
		for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder != null; folder = folder.Parent)
			if (File.Exists(Path.Combine(folder.FullName, "SevenDaysDevReload.csproj"))) return folder.FullName;
		throw new ToolException("This program has to stay in the folder of the SevenDaysDevReload project");
	}

	/// <summary>Build output of HarmonyX with hot reload support. DEVRELOAD_HARMONY_DIR overrides it</summary>
	public static string HarmonyFolder() =>
		Environment.GetEnvironmentVariable("DEVRELOAD_HARMONY_DIR") is { Length: > 0 } wanted ? wanted
			: Path.GetFullPath(Path.Combine(ProjectFolder(), "..", "HarmonyX", "Harmony", "bin", "Release", "net452"));
}
