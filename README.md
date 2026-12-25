# 7DTD DevBridge

DevBridge reloads your 7 Days to Die mod while the game is running. Change some code, an XML file, an icon or an asset bundle, and a moment later it's in the game you already have open.

It also comes with an MCP server, so Claude Code and other coding agents can build your mod, start a test game, walk around in it, spawn things, take screenshots and read the errors.

> **This is a development tool.** It lets programs on your computer run code inside the game. Don't install it on a public server and don't ship it with your mod.

> **This is a pre-release and there may be bugs.** It has only been tested on one PC so far, mostly with small mods. Back up your mod and use a save you don't mind losing. If something breaks, please [open an issue](https://github.com/ZakovAU/7DTD-DevBridge/issues).

## What can be reloaded

| | |
|---|---|
| Harmony patches | From a new DLL, or straight from your `.cs` files |
| XML | Items, blocks, buffs, recipes, loot, quests, entity classes, UI and more, including the patches in your mod's `Config` folder |
| Asset bundles | Shaders, textures, prefabs, animations, first person arms |
| Icons | Everything in `UIAtlases` |

Some things still need a restart, biomes and new mod folders for example. An entity that is already standing in the world keeps its old model until you spawn it again. The [reference](docs/reference.md) has the full list of limits.

## Our version of Harmony

To reload code, DevBridge needs a changed copy of `0Harmony.dll`. The one that comes with the game removes a patch before it applies the new version, and if that one is broken you're left with half a mod. Ours swaps patches in place, and puts everything back if something goes wrong. It's built from the same HarmonyX version the game uses, and patches work the same as before.

It's included in every [release](https://github.com/ZakovAU/7DTD-DevBridge/releases). [Why DevBridge has its own Harmony](docs/harmony.md) explains the changes, how to install it and how to go back.

You don't need it for XML, icons and asset bundles, and your players don't need it at all.

## Getting up and running

You need Windows, the Steam version of the game and the [.NET 10 SDK](https://dotnet.microsoft.com/download).

1. Download the zip from the latest [release](https://github.com/ZakovAU/7DTD-DevBridge/releases) and unpack it to a folder of its own, not into the game folder. Keep the folders in it together.

2. Add the server to your agent. For Claude Code:

   ```
   claude mcp add 7dtd -- dotnet "C:\path\to\DevBridge\McpServer\DevBridgeMcp.dll"
   ```

3. Start Steam, then ask the agent to make a mod and try it in the game. The first start shows the game's license agreement, which you have to answer yourself.

You don't have to copy anything into the game folder. Test games run in their own profile with separate saves, settings and mods, so your normal game stays as it is. If the game isn't found, set the environment variable `DEVBRIDGE_GAME_DIR` to its folder. Mods that are already in the game's `Mods` folder are loaded as well.

## Working without an agent

`watch` builds your mod and updates the running game every time you save a file:

```
dotnet McpServer/DevBridgeMcp.dll watch C:\path\to\MyMod
```

Use `apply` instead of `watch` to do it once.

This needs a game that is already running with DevBridge and your mod. To set up your own game for that:

1. Turn EAC off, and use a save you don't mind losing.
2. Copy `Mods/DevBridge` from the release into the game's `Mods` folder.
3. To reload code, go to `Mods/0_TFP_Harmony`, **back up `0Harmony.dll`** somewhere outside of `Mods`, and replace it with `Harmony/0Harmony.dll` from the release. Leave the other files alone. [More about this](docs/harmony.md#installing-it)

You also get two console commands, `reloadmod` and `reloadxml`.

## Iterating on assets in Unity

Build your bundle straight into the mod's `Resources` folder while `watch` is running. Entities show the new version the next time you spawn them. Animations change right away, even on the arms you are looking at. There is a small editor script for this, and some notes on how the first person arms work, in the [reference](docs/reference.md#asset-bundles-and-icons).

## Building from source

Clone this repository and copy `Harmony/0Harmony.dll` from a release into a new folder called `harmony` in it, or [build that one yourself](docs/harmony.md#building-it-yourself) too. Then:

```
dotnet build DevBridge.csproj -c Release
dotnet build mcp -c Release
```

If the game isn't in the default Steam folder, add `"-p:GameDir=D:\Games\7 Days To Die"` to the first build. The server is then `mcp/bin/Release/net10.0/DevBridgeMcp.dll`. `make-release.ps1` creates the zip.

## What it does on your computer

- Builds your mod with `dotnet build`, and starts and stops the test game.
- Writes to `%LOCALAPPDATA%\DevBridge`. New mods go wherever you tell it to create them.
- Puts the game's window size in the registry back after a test game, because the game shares it between profiles.
- The mod listens on a random port on `127.0.0.1`. It can't be reached from other computers, and only answers requests that have the token it creates at each start.

## Before you release your mod

Test it once in the normal game. The test profile uses our Harmony, your players have the one that comes with the game. Your mod doesn't need either DevBridge or our Harmony to run.

## Good to know

- So far this has been tested on Windows with version 3.5 of the game, mostly with small test mods. Reports from bigger mods are very welcome.
- `keepState` is experimental. It updates running code without losing its data, but refuses some kinds of changes.
- XML can only be reloaded by the host, with no other players connected.

Found a bug? Open an issue with the game version, what you changed, and the output of `recent_errors` or the log.
