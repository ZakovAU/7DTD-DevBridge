using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using System.ComponentModel;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DevBridgeMcp;

/// <summary>Tools to look at the running game, to act in it, and to look things up in its code and data</summary>
[McpServerToolType]
public static class GameTools
{
	static readonly JsonSerializerOptions readable = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

	/// <summary>Arguments without the ones that were not given</summary>
	static JsonObject With(params (string Name, JsonNode? Value)[] arguments)
	{
		var result = new JsonObject();
		foreach (var (name, value) in arguments)
			if (value != null) result[name] = value;
		return result;
	}

	static JsonArray? Array(string[]? values) => values == null ? null : new JsonArray([.. values.Select(value => (JsonNode)value)]);

	static void RemoveEmpty(JsonNode? node)
	{
		if (node is JsonArray array)
			foreach (var item in array) RemoveEmpty(item);
		if (node is not JsonObject value) return;
		foreach (var name in value.Where(pair => pair.Value == null).Select(pair => pair.Key).ToList()) _ = value.Remove(name);
		foreach (var pair in value) RemoveEmpty(pair.Value);
	}

	static Task<string> Send(string command, JsonObject? arguments, CancellationToken cancellation) => Tools.Run(async () =>
	{
		var result = await GameConnection.Send(command, arguments, cancellation);
		RemoveEmpty(result);
		return result.Count == 0 ? "OK" : result.ToJsonString(readable);
	});

	#region Starting the game and mods

	[McpServerTool(Name = "start_game"), Description("Starts 7 Days to Die without EAC, with a separate profile that has its own saves, settings and mods, so that the normal ones of the user are not touched. Can also open a world right away. Takes a few minutes. Opens a window on the user's screen.")]
	public static Task<string> StartGame(
		[Description("World to open, for example Pregen06k01 or Navezgane. Empty only is a thin layer of ground for the prefab editor, without path finding. By default the game stays at the main menu")] string? world = null,
		[Description("Name of the save, created if it does not exist")] string? save = null,
		[Description("Creative mode for a new save")] bool creative = false,
		int width = 1280, int height = 720, CancellationToken cancellation = default) =>
		Tools.Run(() => GameLauncher.Start(world, save, creative, width, height, cancellation));

	[McpServerTool(Name = "stop_game"), Description("Saves the world and closes the running game. Needed before install_mod if the mod is already loaded.")]
	public static Task<string> StopGame(CancellationToken cancellation = default) => Tools.Run(() => GameLauncher.Stop(cancellation));

	[McpServerTool(Name = "open_world"), Description("Opens a save from the main menu and waits until the player is in the world.")]
	public static Task<string> OpenWorld(
		[Description("For example Pregen06k01 or Navezgane")] string world,
		[Description("Name of the save, created if it does not exist")] string save = "DevBridge",
		[Description("Creative mode for a new save")] bool creative = false, CancellationToken cancellation = default) =>
		Tools.Run(() => GameLauncher.OpenWorld(world, save, creative, cancellation));

	[McpServerTool(Name = "close_world"), Description("Saves the world and goes back to the main menu. All XML configs are read again when a world is opened, so this is enough for XML that can't be reloaded.")]
	public static Task<string> CloseWorld(CancellationToken cancellation = default) => Send("close_world", null, cancellation);

	[McpServerTool(Name = "create_mod"), Description("Creates the files of a new mod: ModInfo.xml, Config with examples and, for mods with code, a C# project with Harmony that references the game.")]
	public static Task<string> CreateMod([Description("Absolute path of a new or empty folder")] string folder, [Description("Letters, digits and _")] string name, string author = "",
		[Description("false for a mod that only has XML and assets")] bool code = true) => Tools.Run(() => Task.FromResult(ModInstaller.Create(folder, name, author, code)));

	[McpServerTool(Name = "install_mod"), Description("Builds a mod and copies it completely, including Config, UIAtlases, Resources and other folders, to the profile that start_game uses. Needed for new mods and for changed assets. The game must not be running with this mod.")]
	public static Task<string> InstallMod([Description("Absolute path of the .csproj file, or of the mod folder")] string project, string configuration = "Debug", CancellationToken cancellation = default) =>
		Tools.Run(() => ModInstaller.Install(project, configuration, cancellation));

	#endregion

	#region Looking at the game

	[McpServerTool(Name = "get_state", ReadOnly = true), Description("World, time, fps, open windows, and the player: position, rotation, health, food, biome, held item, active buffs, vehicle and what the crosshair points at.")]
	public static Task<string> GetState([Description("Any of: inventory, cvars, quests, progression")] string[]? details = null, CancellationToken cancellation = default) =>
		Send("get_state", With(("details", Array(details))), cancellation);

	[McpServerTool(Name = "find_objects", ReadOnly = true), Description("Finds loaded entities (zombies, animals, vehicles, dropped items, players) or placed blocks around the player or a position, nearest first.")]
	public static Task<string> FindObjects(
		[Description("entity or block")] string kind = "entity",
		[Description("Part of the name, class or item. Required for blocks")] string? name = null,
		[Description("In blocks. Default 100 for entities, 20 for blocks (at most 60)")] int? radius = null,
		float? x = null, float? y = null, float? z = null, int limit = 30, CancellationToken cancellation = default) =>
		Send("find_objects", With(("kind", kind), ("name", name), ("radius", radius), ("x", x), ("y", y), ("z", z), ("limit", limit)), cancellation);

	[McpServerTool(Name = "screenshot", ReadOnly = true), Description("Shows what is on the screen of the game.")]
	public static async Task<CallToolResult> Screenshot([Description("Width in pixels")] int width = 1280, CancellationToken cancellation = default)
	{
		try
		{
			var result = await GameConnection.Send("screenshot", With(("width", width)), cancellation);
			return new() { Content = [ImageContentBlock.FromBytes(Convert.FromBase64String((string)result["jpg"]!), "image/jpeg")] };
		}
		catch (ToolException ex)
		{
			return new() { IsError = true, Content = [new TextContentBlock { Text = "FAILED: " + ex.Message }] };
		}
	}

	[McpServerTool(Name = "read_log", ReadOnly = true), Description("Reads the log of the game, also after it was closed or crashed.")]
	public static Task<string> ReadLog([Description("Only lines with this text")] string? contains = null, int lines = 60,
		[Description("Only lines after this number")] int after = 0, CancellationToken cancellation = default) =>
		Tools.Run(async () =>
		{
			if (!GameConnection.IsRunning) return "The game is not running. Its last log:\n" + GameLauncher.LogTail(lines, contains);
			var result = await GameConnection.Send("log", With(("contains", contains), ("limit", lines), ("after", after)), cancellation);
			return string.Join("\n", result["lines"]!.AsArray().Select(line => $"#{line!["number"]} {line["time"]} {((string)line["type"]! == "Log" ? "" : (string)line["type"]! + ": ")}{line["message"]}")) is { Length: > 0 } text ? text : "Nothing found";
		});

	[McpServerTool(Name = "query_xml", ReadOnly = true), Description("Evaluates an XPath expression on a game config as it is after the patches of all active mods, read from the current files. Also returns the warnings of patches that did not apply. Use it to check the XPath of a patch and its result.")]
	public static Task<string> QueryXml([Description("Config without .xml, for example items or XUi_InGame/windows")] string file,
		[Description("For example /items/item[@name='gunPistol']/property[@name='Stacknumber']/@value. Without it only problems are returned")] string? xpath = null,
		int limit = 10, CancellationToken cancellation = default) =>
		Send("query_xml", With(("file", file), ("xpath", xpath), ("limit", limit)), cancellation);

	#endregion

	#region Acting in the game

	[McpServerTool(Name = "teleport"), Description("Teleports the player to a position or next to an entity and waits until the area is loaded.")]
	public static Task<string> Teleport(float? x = null, [Description("Height, by default on the ground")] float? y = null, float? z = null,
		[Description("Id of an entity instead of a position")] int? entity = null, CancellationToken cancellation = default) =>
		Send("teleport", With(("x", x), ("y", y), ("z", z), ("entity", entity)), cancellation);

	[McpServerTool(Name = "move_to"), Description("Lets the player walk in a straight line with the normal movement of the game, jumping over single blocks. There is no path finding. Returns when it arrived, is stuck or the time is over.")]
	public static Task<string> MoveTo(float x, float z, bool run = false, [Description("In seconds, at most 100")] float timeout = 30, CancellationToken cancellation = default) =>
		Send("move_to", With(("x", x), ("z", z), ("run", run), ("timeout", timeout)), cancellation);

	[McpServerTool(Name = "look_at"), Description("Turns the view of the player to a position, an entity, or a direction.")]
	public static Task<string> LookAt(float? x = null, float? y = null, float? z = null, int? entity = null,
		[Description("Direction in degrees, 0 is north")] float? yaw = null, [Description("Degrees up (positive) or down")] float? pitch = null, CancellationToken cancellation = default) =>
		Send("look_at", With(("x", x), ("y", y), ("z", z), ("entity", entity), ("yaw", yaw), ("pitch", pitch)), cancellation);

	[McpServerTool(Name = "press_key"), Description("Presses or holds keys by the name of their function, together if there are several: Primary (attack, use), Secondary (aim, place), Activate (interact), Reload, Jump, Crouch, Run, MoveForward, InventorySlot1..10, Inventory, Menu, Permanent.Map, Vehicle.HonkHorn, GUI.Submit... An unknown name returns the whole list.")]
	public static Task<string> PressKey(string[] keys, [Description("How long the keys are held")] int milliseconds = 100, CancellationToken cancellation = default) =>
		Send("press_key", With(("keys", Array(keys)), ("milliseconds", milliseconds)), cancellation);

	[McpServerTool(Name = "spawn"), Description("Spawns entities (by default 5 blocks in front of the player), gives items (dropped if a position is given), or places a block. Wrong names return similar ones. reset undoes spawned entities and placed blocks.")]
	public static Task<string> Spawn([Description("entity, item or block")] string kind, [Description("For example zombieArlene, vehicleMinibike, gunPistol, air")] string name,
		int count = 1, [Description("Of an item, 1 to 6")] int? quality = null, [Description("Degrees for entities, 0 to 27 for blocks")] int? rotation = null,
		float? x = null, float? y = null, float? z = null, CancellationToken cancellation = default) =>
		Send("spawn", With(("kind", kind), ("name", name), ("count", count), ("quality", quality), ("rotation", rotation), ("x", x), ("y", y), ("z", z)), cancellation);

	[McpServerTool(Name = "save_checkpoint"), Description("Remembers position, health, food, inventory, equipment, buffs and world time for reset. Only one, and only until the world is closed.")]
	public static Task<string> SaveCheckpoint(CancellationToken cancellation = default) => Send("checkpoint", null, cancellation);

	[McpServerTool(Name = "reset"), Description("Undoes a test: removes entities and restores blocks that were spawned with the spawn tool since the last checkpoint, and puts the player back to the checkpoint. Other changes in the world stay.")]
	public static Task<string> Reset(CancellationToken cancellation = default) => Send("reset", null, cancellation);

	[McpServerTool(Name = "ui"), Description("Lists or uses the windows of the game (XUi). 'list' shows the visible texts and pressable elements of the open windows, 'press' clicks an element, 'set_text' fills a text input, 'open' and 'close' use window groups, 'reload' builds the UI again from its XML.")]
	public static Task<string> Ui([Description("list, press, set_text, open, close or reload")] string action,
		[Description("Window group, for example backpack or crafting")] string? window = null,
		[Description("Element from the list, the end of its path is enough")] string? element = null,
		[Description("Number of the element if several match, from 0")] int? index = null,
		string? text = null, [Description("Only list elements with this text")] string? contains = null, [Description("Right click")] bool right = false, CancellationToken cancellation = default) =>
		Send("ui", With(("action", action), ("window", window), ("element", element), ("index", index), ("text", text), ("contains", contains), ("right", right)), cancellation);

	[McpServerTool(Name = "run_command"), Description("Runs a command of the game console and returns its output, for example 'help', 'settime day', 'buffplayer', 'weather rain 1', 'debugmenu'. Commands of mods work too.")]
	public static Task<string> RunCommand(string command, CancellationToken cancellation = default) => Tools.Run(async () =>
	{
		var result = await GameConnection.Send("run_command", With(("text", command)), cancellation);
		var output = result["output"]!.AsArray().Concat(result["log"]!.AsArray()).Select(line => (string)line!).ToList();
		return output.Count == 0 ? "No output" : string.Join("\n", output.Take(300)) + (output.Count > 300 ? $"\n... {output.Count - 300} more lines" : "");
	});

	[McpServerTool(Name = "run_code"), Description("Compiles C# and runs it inside of the game on the main thread. Can read and change everything, so it covers what no other tool does. Either one expression (GameManager.Instance.World.Entities.Count) or statements with 'return'. With 'yield return' it runs as a coroutine: null waits a frame, new WaitForSeconds(1) waits, other values are added to the output. The result is shown with its fields. Usings for System, Linq, UnityEngine and HarmonyLib are there, others can be at the top. Private members of the game are accessible. An endless loop freezes the game.")]
	public static Task<string> RunCode(string code, [Description("How deep the result is shown, 0 to 5")] int depth = 2, CancellationToken cancellation = default) => Tools.Run(async () =>
	{
		var status = await GameConnection.Send("status", null, cancellation);
		var assembly = SnippetCompiler.Compile(code, status);
		var result = await GameConnection.Send("run_code", With(("assembly", Convert.ToBase64String(assembly)), ("depth", depth)), cancellation);
		var lines = result["output"]!.AsArray().Select(line => (string)line!).ToList();
		if (result["result"] is { } value) lines.Add("Result: " + value);
		if (result["error_text"] is { } error) lines.Add("EXCEPTION: " + error);
		return lines.Count == 0 ? "OK" : string.Join("\n", lines);
	});

	#endregion

	#region Code of the game

	[McpServerTool(Name = "search_code", ReadOnly = true), Description("Searches the code of the game (or of another mod's DLL) for types, methods, fields, properties or string literals. Does not need a running game.")]
	public static Task<string> SearchCode([Description("Part of the name")] string query, [Description("any, type, member or string")] string kind = "any",
		[Description("Path of another DLL, or the name of a DLL of the game such as UnityEngine.CoreModule.dll")] string? dll = null, int limit = 50) =>
		Tools.Run(() => Task.Run(() => CodeIndex.Search(query, kind, dll, limit)));

	[McpServerTool(Name = "decompile", ReadOnly = true), Description("Shows the C# source of a type or member of the game, for example EntityAlive.DamageEntity. For large types it lists the members. Check a method with this before patching it.")]
	public static Task<string> Decompile([Description("Type or Type.Member")] string name, string? dll = null, int startLine = 1, int maxLines = 300) =>
		Tools.Run(() => Task.Run(() => CodeIndex.Decompile(name, dll, startLine, maxLines)));

	[McpServerTool(Name = "find_usages", ReadOnly = true), Description("Finds which methods of the game call, read or write a member, or use or derive from a type.")]
	public static Task<string> FindUsages([Description("Type or Type.Member of the game")] string name, [Description("Search in this DLL instead of the code of the game")] string? dll = null, int limit = 80) =>
		Tools.Run(() => Task.Run(() => CodeIndex.FindUsages(name, dll, limit)));

	#endregion
}
