using ModelContextProtocol.Server;
using System.ComponentModel;
using System.Text.Json.Nodes;

namespace DevBridgeMcp;

[McpServerToolType]
public static class Tools
{
	internal static async Task<string> Run(Func<Task<string>> action)
	{
		try
		{
			return await action();
		}
		catch (ToolException ex)
		{
			return "FAILED: " + ex.Message;
		}
	}

	static JsonObject ForMod(string mod) => new() { ["mod"] = mod };

	[McpServerTool(Name = "game_status", ReadOnly = true), Description("Shows whether 7 Days to Die is running with the reload mod, the active mods with their folders and DLLs, and changed XML files that were not reloaded yet.")]
	public static Task<string> GameStatus(CancellationToken cancellation) =>
		Run(async () => (await GameConnection.Send("status", null, cancellation)).ToJsonString(new() { WriteIndented = true }));

	[McpServerTool(Name = "apply_changes"), Description("Use this after changing code, XML, asset bundles or icons (UIAtlases) of a mod. Builds the project, and if that works switches the Harmony patches in the running game to the new build and reloads changed XML configs, bundles and icons. Shaders and textures of a bundle are switched for everything that uses them, prefabs (such as entities) are used for everything that is spawned afterwards. Animation clips and controllers are switched live, also in the first person arms; held items are created again. Returns compiler errors, what was replaced, and errors the game logged right after. If the build or a patch is not valid, the game keeps running the old code. Static fields of the mod start again with their initial values, and code outside of patches only changes for new patches.")]
	public static Task<string> ApplyChanges(
		[Description("Absolute path of the .csproj file, or of the mod folder")] string project,
		[Description("Name of the mod in the game, by default from the ModInfo.xml next to the project or the project name")] string? mod = null,
		[Description("Only switch this patch class, by default all")] string? patchClass = null,
		[Description("Build configuration")] string configuration = "Debug",
		[Description("EXPERIMENTAL: Update the changed methods of all code that is already running instead of only switching patches. Static fields and existing objects keep their data. Refuses changes that are not possible this way, such as new instance fields. After using this once, keep using it or roll back")] bool keepState = false,
		CancellationToken cancellation = default) =>
		Run(async () => (await ProjectBuilder.Apply(project, mod, patchClass, configuration, keepState, cancellation)).Report);

	[McpServerTool(Name = "reload_mod"), Description("Switches all patches of a mod to the newest DLL in the mod folder or its HotReload subfolder, without building anything.")]
	public static Task<string> ReloadMod(string mod,
		[Description("Also apply patch classes that the mod itself did not apply")] bool all = false, CancellationToken cancellation = default) =>
		Run(async () => Reports.Reload("Code", await GameConnection.Send("reload_mod", new() { ["mod"] = mod, ["all"] = all }, cancellation)));

	[McpServerTool(Name = "reload_patch"), Description("Switches a single patch class of a mod to the newest DLL. It gets its own copy of the static fields of the mod.")]
	public static Task<string> ReloadPatch(string mod, [Description("Class name, or full name if it is ambiguous")] string patchClass, CancellationToken cancellation = default) =>
		Run(async () => Reports.Reload("Code", await GameConnection.Send("reload_mod", new() { ["mod"] = mod, ["class"] = patchClass }, cancellation)));

	[McpServerTool(Name = "rollback"), Description("Goes back to the patches that were active before the last successful reload of a mod. Can be repeated. Does not affect XML.")]
	public static Task<string> Rollback(string mod, CancellationToken cancellation = default) =>
		Run(async () => Reports.Reload("Rollback", await GameConnection.Send("rollback", ForMod(mod), cancellation)));

	[McpServerTool(Name = "reload_xml"), Description("Reloads XML configs (items, blocks, recipes, loot, buffs, progression, entityclasses, entitygroups, gamestages, dialogs, sounds, quests, localization, XUi_InGame/windows, ...) including the patches of all mods, in the running world. Active quests keep the old version until they are started again. Biomes and a few others need a restart of the world. Keeps the old data if the new one is not valid.")]
	public static Task<string> ReloadXml(
		[Description("Config names without .xml. By default everything that was changed since it was loaded")] string[]? names = null,
		[Description("Continue if items or blocks no longer exist. Existing ones in inventories and in the world become invalid, so ask the user first")] bool force = false,
		CancellationToken cancellation = default) =>
		Run(async () =>
		{
			var arguments = new JsonObject { ["force"] = force };
			if (names is { Length: > 0 }) arguments["names"] = new JsonArray([.. names.Select(name => (JsonNode)name)]);
			return Reports.Xml(await GameConnection.Send("reload_xml", arguments, cancellation));
		});

	[McpServerTool(Name = "list_patches", ReadOnly = true), Description("Lists the active Harmony patches with the patched method, type, owner and priority.")]
	public static Task<string> ListPatches([Description("Only patches of this mod")] string? mod = null, CancellationToken cancellation = default) =>
		Run(async () => string.Join("\n", (await GameConnection.Send("list_patches", mod == null ? null : ForMod(mod), cancellation))["patches"]!.AsArray().Select(patch => (string)patch!)) is { Length: > 0 } text ? text : "No patches");

	[McpServerTool(Name = "recent_errors", ReadOnly = true), Description("Shows the latest errors and exceptions in the log of the running game.")]
	public static Task<string> RecentErrors([Description("Only errors after this number")] int after = 0, CancellationToken cancellation = default) =>
		Run(async () => Reports.Errors(await GameConnection.Send("errors", new() { ["after"] = after }, cancellation)) is { Length: > 0 } text ? text : "No errors");
}
