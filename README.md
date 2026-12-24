# SevenDaysDevReload

Development mod for 7 Days to Die. While a game is running it can

- switch the Harmony patches of a mod to a new build of its DLL (`reloadmod`)
- reload XML configs, **including the `Config/*.xml` patches of mods** (`reloadxml`)
- build a mod project and apply changed `.cs` and XML files, on request of an agent (MCP server) or whenever a file is saved (`watch`)
- experimental: update the changed methods of the running mod and keep its data (`reloadmod MyMod update`)

## reloadmod

| Console command | |
|---|---|
| `reloadmod MyMod` | switch all patches to the newest build |
| `reloadmod MyMod MyPatchClass` | switch only one patch class |
| `reloadmod MyMod all` | also apply patch classes the mod did not apply before |
| `reloadmod MyMod rollback` | back to the patches from before the last reload, can be repeated |
| `reloadmod MyMod list` | active patches (`reloadmod list` for all mods) |

From code: `ModReloader.Reload(mod, className, all)`, `Rollback(mod)`, `ListPatches(mod)`, on the main thread.

**Put new builds (DLL and PDB) into `Mods/MyMod/HotReload/`.** The game client keeps the original DLL locked while it is running and ignores this folder.
The newest file wins, so copy the final build to the mod folder itself before the next start and delete `HotReload`.

If a build can't be loaded or one of its patches is invalid, all old patches stay active.

Only patches move to the new build:

- Static fields start with their initial values. A single reloaded class also gets its own copy of the static fields of the whole mod.
- Existing objects and components, event handlers, console commands and classes used by XML stay on the old build. A mod can handle this with
  static methods `OnHotUnload()` and `OnHotReload(Assembly previous)` in its `IModApi` class, see `samples/HotReloadSample`.
  These are not called when a single class is reloaded.
- Old builds stay in memory until the game is closed.
- Patching a method waits until no other thread is running it, so methods with an endless loop on another thread can't be patched.

### reloadmod MyMod update (experimental)

Compares the new build with the one that is running and replaces only the changed methods, in patches and in all other classes.
Static fields, existing objects, event handlers and components keep working with their data and use the new code. `rollback` works too.

- Refused, with the reason: changes of existing classes that need a different memory layout or method table, such as new instance fields or new overrides.
  Nothing is changed then.
- New classes, static fields and normal methods are possible. Changed initial values of existing static fields are only used after a restart.
- Coroutines and lambdas that are already running can finish with the old code.
- After an update, use `update` again or `rollback`. A normal `reloadmod` is refused until then.
- Only tested with a small test mod on a dedicated server so far.

### Required HarmonyX

`reloadmod` needs HarmonyX from the `hot-reload` branch. Build it with `dotnet build Harmony -c Release -f net452` and copy the DLLs from
`Harmony/bin/Release/net452` to `Mods/0_TFP_Harmony`, **except `System.ValueTuple.dll`**: keep the one from the game, otherwise no mod loads.
Make a backup first. `reloadxml` also works with the HarmonyX version of the game.

## reloadxml

| Console command | |
|---|---|
| `reloadxml` | items, buffs, progression, localization and what depends on them |
| `reloadxml items localization` | only these (and what depends on them) |
| `reloadxml blocks` | blocks and shapes, only on request |
| `reloadxml items force` | continue even if items or blocks no longer exist |
| `reloadxml list` | what can be reloaded |

From code: `XmlReloader.Reload(names, allowRemoval)`, on the main thread.

- All files are read and patched before anything changes. A file that is not valid changes nothing, and if loading fails the previous data is loaded again.
- Existing items and blocks keep their numeric ids, so inventories stay correct.
- Only for the host, with no other players connected.
- Still needs a restart: new mod folders, new icons/assets, entity classes, quests, XUi, biomes.

## MCP server and watch mode

`mcp/` contains a separate program (.NET 10) that builds projects and talks to the running game. Build it with `dotnet build mcp -c Release`.

For Claude Code: `claude mcp add 7dtd-reload -- <this folder>/mcp/bin/Release/net10.0/DevReloadMcp.exe`

| Tool | |
|---|---|
| `apply_changes` | after editing `.cs` or XML files: build, switch the patches, reload changed XML, return compiler and game errors. `keepState` uses `update` (experimental) |
| `reload_mod`, `reload_patch`, `rollback` | like `reloadmod` |
| `reload_xml` | like `reloadxml`, by default only changed files |
| `game_status`, `list_patches`, `recent_errors` | information about the running game |

Without an agent: `DevReloadMcp.exe watch <project> [mod]` applies changes on every save, `DevReloadMcp.exe apply <project> [mod]` once.

Builds are written to `%LOCALAPPDATA%/SevenDaysDevReload/build`, so the project's own output is not touched.
The mod listens on a random port of 127.0.0.1 only, and only answers requests with the token it writes to
`%LOCALAPPDATA%/SevenDaysDevReload/games` at each start. **Anyone with that token can load code into the game, so don't install this mod on a public server.**

## Setup

EAC has to be off. Use a test save.

Build with `dotnet build -c Release` (`-p:GameDir=...` and `-p:HarmonyDir=...` if they are somewhere else) and copy `bin/SevenDaysDevReload` to the `Mods` folder.
