using Microsoft.Win32;
using System.Text.RegularExpressions;

namespace DevBridgeMcp;

/// <summary>Finds the installed game and the files of this project</summary>
public static partial class GameFiles
{
	const string DefaultFolder = @"C:\Program Files (x86)\Steam\steamapps\common\7 Days To Die";

	[GeneratedRegex("\"path\"\\s+\"(?<path>[^\"]+)\"")]
	private static partial Regex LibraryRegex();

	/// <summary>The folder of the installed game. DEVBRIDGE_GAME_DIR overrides it</summary>
	public static string GameFolder { get; } = Find();

	static string Find()
	{
		var candidates = new List<string>();
		if (Environment.GetEnvironmentVariable("DEVBRIDGE_GAME_DIR") is { Length: > 0 } wanted) candidates.Add(wanted);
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
		GameFolder.Length > 0 ? GameFolder : throw new ToolException("7 Days to Die was not found. Set the environment variable DEVBRIDGE_GAME_DIR to its folder");

	/// <summary>DLL folder of the client or of a dedicated server</summary>
	public static string ManagedFolder(string gameFolder) =>
		new[] { "7DaysToDie_Data", "7DaysToDieServer_Data" }.Select(data => Path.Combine(gameFolder, data, "Managed")).FirstOrDefault(Directory.Exists)
			?? throw new ToolException($"There are no game DLLs in '{gameFolder}'");

	/// <summary>The folder of the project, or of an unpacked release</summary>
	public static string ProjectFolder()
	{
		for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder != null; folder = folder.Parent)
			if (File.Exists(Path.Combine(folder.FullName, "DevBridge.csproj")) || File.Exists(Path.Combine(folder.FullName, ReleasedMod, "DevBridge.dll"))) return folder.FullName;
		throw new ToolException("DevBridge.dll was not found. The McpServer folder has to stay next to the Mods and Harmony folders of the DevBridge release");
	}

	static readonly string ReleasedMod = Path.Combine("Mods", "DevBridge");

	/// <summary>The folder with the reload mod, built from source or from a release</summary>
	public static string ReloadMod() =>
		new[] { Path.Combine("bin", "DevBridge"), ReleasedMod }.Select(mod => Path.Combine(ProjectFolder(), mod)).FirstOrDefault(mod => File.Exists(Path.Combine(mod, "DevBridge.dll")))
			?? throw new ToolException("The reload mod is not built yet: dotnet build DevBridge.csproj -c Release");

	const string HarmonyHelp = "See docs/harmony.md: the 0Harmony.dll of a DevBridge release has to be in the 'Harmony' folder of DevBridge";

	/// <summary>Our 0Harmony.dll with hot reload support. DEVBRIDGE_HARMONY_DIR overrides where it is</summary>
	public static string HarmonyFile(string game)
	{
		var shipped = Path.Combine(game, "Mods", "0_TFP_Harmony", "0Harmony.dll");
		var folders = Environment.GetEnvironmentVariable("DEVBRIDGE_HARMONY_DIR") is { Length: > 0 } wanted ? [wanted] : new[]
		{
			Path.Combine(ProjectFolder(), "Harmony"),
			Path.GetFullPath(Path.Combine(ProjectFolder(), "..", "HarmonyX", "Harmony", "bin", "Release", "net452")),
			Path.GetDirectoryName(shipped)!
		};
		var file = folders.Select(folder => Path.Combine(folder, "0Harmony.dll")).FirstOrDefault(File.Exists);
		if (file == null) throw new ToolException($"0Harmony.dll was not found in {string.Join(" or ", folders)}. {HarmonyHelp}");

		using var module = Mono.Cecil.ModuleDefinition.ReadModule(file);
		if (module.GetType("HarmonyLib.PatchTransaction") == null) throw new ToolException($"{file} is the normal HarmonyX, which can't reload code. {HarmonyHelp}");
		using var original = Mono.Cecil.ModuleDefinition.ReadModule(shipped);
		// It works together with the other DLLs of the game's version
		if (module.Assembly.Name.Version != original.Assembly.Name.Version)
			throw new ToolException($"{file} is made for HarmonyX {module.Assembly.Name.Version}, but the game has {original.Assembly.Name.Version}. A DevBridge release for this version of the game is needed");
		return file;
	}
}
