using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace DevReloadMcp;

/// <summary>Creates new mods and copies complete mods to the profile the game is started with</summary>
public static partial class ModInstaller
{
	/// <summary>Marks mod folders that were created by this program, so that others are never overwritten</summary>
	public const string Marker = ".devreload";

	[GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$")]
	private static partial Regex NameRegex();

	static readonly HashSet<string> notContent = new(StringComparer.OrdinalIgnoreCase) { "bin", "obj", "packages", "node_modules", "Properties", "HotReload" };

	public static string? NameOf(string folder)
	{
		var file = Path.Combine(folder, "ModInfo.xml");
		return File.Exists(file) ? (string?)XDocument.Load(file).Descendants("Name").FirstOrDefault()?.Attribute("value") : null;
	}

	/// <summary>The folders of a project that belong to the finished mod</summary>
	public static IEnumerable<string> ContentFolders(string folder) => Directory.GetDirectories(folder).Where(content =>
		!Path.GetFileName(content).StartsWith('.') && !notContent.Contains(Path.GetFileName(content)) && !Directory.EnumerateFiles(content, "*.cs", SearchOption.AllDirectories).Any());

	public static async Task<string> Install(string path, string configuration, CancellationToken cancellation)
	{
		var project = ProjectBuilder.FindProject(path);
		var folder = project == null ? Path.GetFullPath(path) : Path.GetDirectoryName(project)!;
		var name = NameOf(folder) ?? throw new ToolException($"There is no ModInfo.xml with a name in '{folder}'");
		if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Trim('.', ' ').Length == 0) throw new ToolException("The name in ModInfo.xml is not valid");
		var target = Path.Combine(GameLauncher.ModsFolder, name);
		if (Directory.Exists(target) && !File.Exists(Path.Combine(target, Marker))) throw new ToolException($"'{target}' was not installed by this tool and is not changed");

		var output = "";
		if (project != null)
		{
			output = ProjectBuilder.OutputFolder(project);
			// Without DLLs of references that were removed
			if (Directory.Exists(output)) Directory.Delete(output, true);
			var (built, diagnostics) = await ProjectBuilder.Build(project, output, configuration, cancellation);
			if (!built) return "BUILD FAILED, nothing was installed\n" + diagnostics;
		}
		try
		{
			if (Directory.Exists(target)) Directory.Delete(target, true);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			throw new ToolException("The mod is in use. Use apply_changes for a running game, or stop_game first");
		}
		_ = Directory.CreateDirectory(target);
		File.WriteAllText(Path.Combine(target, Marker), "Installed by SevenDaysDevReload from " + folder);
		File.Copy(Path.Combine(folder, "ModInfo.xml"), Path.Combine(target, "ModInfo.xml"), true);
		var copied = new List<string> { "ModInfo.xml" };
		foreach (var content in ContentFolders(folder))
		{
			GameLauncher.CopyFolder(content, Path.Combine(target, Path.GetFileName(content)));
			copied.Add(Path.GetFileName(content) + "/");
		}
		if (project != null)
		{
			var game = GameFiles.RequireGameFolder();
			var provided = new[] { GameFiles.ManagedFolder(game), Path.Combine(game, "Mods", "0_TFP_Harmony"), GameFiles.HarmonyFolder() }.Where(Directory.Exists)
				.SelectMany(from => Directory.GetFiles(from, "*.dll")).Select(Path.GetFileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
			foreach (var dll in Directory.GetFiles(output, "*.dll").Where(dll => !provided.Contains(Path.GetFileName(dll))))
			{
				File.Copy(dll, Path.Combine(target, Path.GetFileName(dll)), true);
				copied.Add(Path.GetFileName(dll));
				var pdb = Path.ChangeExtension(dll, ".pdb");
				if (File.Exists(pdb)) File.Copy(pdb, Path.Combine(target, Path.GetFileName(pdb)), true);
			}
		}
		return $"Installed '{name}' to {target}: {string.Join(", ", copied)}\n" + (GameConnection.IsRunning ? "The running game has to be restarted to load it (stop_game, start_game)" : "Use start_game to load it");
	}

	public static string Create(string folder, string name, string author, bool code)
	{
		if (!NameRegex().IsMatch(name)) throw new ToolException("The name can only contain letters, digits and _");
		folder = Path.GetFullPath(folder);
		if (Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any()) throw new ToolException($"'{folder}' is not empty");
		_ = Directory.CreateDirectory(Path.Combine(folder, "Config"));
		new XDocument(new XElement("xml", new[] { ("Name", name), ("DisplayName", name), ("Description", ""), ("Author", author), ("Version", "1.0.0") }
			.Select(entry => new XElement(entry.Item1, new XAttribute("value", entry.Item2))))).Save(Path.Combine(folder, "ModInfo.xml"));
		File.WriteAllText(Path.Combine(folder, "Config", "items.xml"), $"""
			<{name}>
				<!-- XPath patches for the items.xml of the game. Other files have the same names as in Data/Config, for example
				<append xpath="/items">
					<item name="{name}Item">
						<property name="Extends" value="resourceWood"/>
					</item>
				</append>
				<set xpath="/items/item[@name='resourceWood']/property[@name='Stacknumber']/@value">1000</set>
				-->
			</{name}>
			""");
		File.WriteAllText(Path.Combine(folder, "Config", "Localization.csv"), "Key,File,Type,UsedInMainMenu,NoTranslate,english\n");
		if (!code) return $"Created {folder}. Edit the files, then use install_mod";

		File.WriteAllText(Path.Combine(folder, ".gitignore"), "bin/\nobj/\n");
		File.WriteAllText(Path.Combine(folder, name + ".csproj"), $"""
			<Project Sdk="Microsoft.NET.Sdk">
			  <PropertyGroup>
			    <TargetFramework>net48</TargetFramework>
			    <LangVersion>latest</LangVersion>
			    <DebugType>portable</DebugType>
			    <GameDir Condition="'$(GameDir)' == ''">{GameFiles.RequireGameFolder()}</GameDir>
			    <Managed>$(GameDir)\7DaysToDie_Data\Managed</Managed>
			  </PropertyGroup>
			  <ItemGroup>
			    <PackageReference Include="Microsoft.NETFramework.ReferenceAssemblies" Version="1.0.3" PrivateAssets="all" />
			    <Reference Include="$(Managed)\Assembly-CSharp*.dll;$(Managed)\LogLibrary.dll;$(Managed)\UnityEngine*.dll;$(Managed)\Unity.Addressables.dll;$(Managed)\Unity.ResourceManager.dll;$(Managed)\NGUI.dll;$(Managed)\InControl.dll;$(Managed)\netstandard.dll" Private="false" />
			    <Reference Include="$(GameDir)\Mods\0_TFP_Harmony\0Harmony.dll" Private="false" />
			  </ItemGroup>
			</Project>
			""");
		File.WriteAllText(Path.Combine(folder, "ModApi.cs"), $$"""
			using HarmonyLib;

			namespace {{name}}
			{
				public class ModApi : IModApi
				{
					public void InitMod(Mod _modInstance)
					{
						new Harmony("{{name}}").PatchAll(typeof(ModApi).Assembly);
						Log.Out("[{{name}}] Loaded");
					}
				}
			}
			""");
		return $"Created {folder}. Edit the files, then use install_mod. Afterwards apply_changes updates the running game";
	}
}
