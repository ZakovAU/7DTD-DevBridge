# Reference

The details of what can be reloaded, and the limits. For installation see the [README](../README.md).

## reloadmod

| Console command | |
|---|---|
| `reloadmod MyMod` | switch all patches to the newest build |
| `reloadmod MyMod MyPatchClass` | switch only one patch class |
| `reloadmod MyMod all` | also apply patch classes the mod did not apply before |
| `reloadmod MyMod rollback` | back to the patches from before the last reload, can be repeated |
| `reloadmod MyMod list` | active patches (`reloadmod list` for all mods) |

Needs [our version of 0Harmony.dll](harmony.md).

From code: `ModReloader.Reload(mod, className, all)`, `Rollback(mod)`, `ListPatches(mod)`, on the main thread.

**Put new builds (DLL and PDB) into `Mods/MyMod/HotReload/`.** The game client keeps the original DLL locked while it is running and ignores this folder.
The newest file wins, so copy the final build to the mod folder itself before the next start and delete `HotReload`.

If a build can't be loaded or one of its patches is invalid, all old patches stay active.

Only patches move to the new build:

- Static fields start with their initial values. A single reloaded class also gets its own copy of the static fields of the whole mod.
- Existing objects and components, event handlers, console commands and classes used by XML stay on the old build. A mod can handle this with
  static methods `OnHotUnload()` and `OnHotReload(Assembly previous)` in its `IModApi` class, see [`samples/HotReloadSample`](../samples/HotReloadSample).
  These are not called when a single class is reloaded.
- Patches of the mod on its own classes move to the classes of the new build, which nothing else uses yet. `update` doesn't have this problem.
- Old builds stay in memory until the game is closed.
- Patching a method waits until no other thread is running it, so methods with an endless loop on another thread can't be patched.

### reloadmod MyMod update (experimental)

Compares the new build with the one that is running and replaces only the changed methods, in patches and in all other classes.
Static fields, existing objects, event handlers and components keep working with their data and use the new code. `rollback` works too.

- Refused, with the reason: changes of existing classes that need a different memory layout or method table, such as new instance fields or new overrides.
  Also changed methods with several `catch` blocks for one `try`, or with `catch when`: Harmony changes their behavior when they have a transpiler. A normal reload is possible.
  Nothing is changed then.
- New classes, static fields and normal methods are possible. Changed initial values of existing static fields are only used after a restart.
- Coroutines and lambdas that are already running can finish with the old code.
- After an update, use `update` again or `rollback`. A normal `reloadmod` is refused until then.
- Only tested with small test mods so far.

## reloadxml

| Console command | |
|---|---|
| `reloadxml` | items, buffs, progression, localization and what depends on them |
| `reloadxml items localization` | only these (and what depends on them) |
| `reloadxml blocks` | blocks and shapes, only on request |
| `reloadxml items force` | continue even if items or blocks no longer exist |
| `reloadxml entityclasses sounds windows` | more files, only on request or if they changed: entityclasses, entitygroups, gamestages, dialogs, sounds, utilityai, spawning, quests, and the XUi files |
| `reloadxml list` | what can be reloaded |

From code: `XmlReloader.Reload(names, allowRemoval)`, on the main thread.

- All files are read and patched before anything changes. A file that is not valid changes nothing, and if loading fails the previous data is loaded again.
- Existing items and blocks keep their numeric ids, so inventories stay correct.
- Only for the host, with no other players connected.
- Entities that already exist keep the values they were created with.
- Active quests keep the old version. Remove and start them again to test changes (`removequest`, `givequest`).
- Still needs a restart: new mod folders, biomes.

## Asset bundles and icons

`apply_changes` and `watch` compare all folders of the project that belong to the mod (such as `Resources` and `UIAtlases`) with the installed mod and replace what changed.

- **Shaders and textures** are switched in every material that is in use, also in copies made at runtime. Values, keywords and the render queue of the materials stay.
  This also works for bundles a mod loads itself with `AssetBundle.LoadFromFile`.
- Fields of mod classes that refer to assets of the bundle, or to the bundle itself, get the new ones. Not found: local variables, captured variables, native plugins,
  and global textures or buffers set with `Shader.SetGlobal...`.
- Materials in use don't get changed colors or numbers from the bundle, only materials that are loaded afterwards.
- **Prefabs** are used for everything that is spawned or placed afterwards: entities, block models, particle effects. What already exists keeps the old one, the report
  lists the ids of these entities. It also warns if an entity class refers to a prefab that is no longer in the bundle.
- Bundles with scenes can't be replaced. If a new bundle can't be loaded, the previous one is used again.
- **Icons** in `UIAtlases` change right away. If icons were added or removed, the UI is built again.
- Tested with shaders, textures, materials, item icons, and prefabs of entities and blocks. Not tested: particle effects, static meshes, third person and
  zombie animations.

### Animations and first person arms

New versions of animation clips and animator controllers are switched in everything that plays them, including the first person arms. The animators continue at the same
state, time and parameters. Works with `AnimatorOverrideController`s that the mod creates, controllers from the bundle, and `Animation` components.
Items in the hand and worn equipment are created again if their XML refers to the bundle, for example with `Meshfile`.

- The game always uses its own controller for the arms. A mod has to add its clips to it, for example with a postfix for the getter of `SDCSUtils.FPAnimController`
  that returns an `AnimatorOverrideController`.
- The arms are a generic rig (`baseRigFP`), clips move the bones by path. The hands follow inverse kinematics: animate `Origin/IKWeapon` and its children `IKHandR` and
  `IKHandL` to move them, rotating only the arm bones is not visible at the hands.
- Clips are matched by name. A renamed clip is a new one, the old one stays active until the mod loads the new one.
- Clips that a mod plays with Unity's `Playables` can't be found. They change when the mod creates its graph again.
- The base rig of the arms itself (`baseRigFPPrefab`) needs a restart if a mod replaces it.

To iterate in Unity, build the bundle into the project folder of the mod while `watch` is running, then spawn the entity again.
Put this in an `Editor` folder of the Unity project (same version as the game, 2022.3.62):

```csharp
using UnityEditor;

public static class BuildModBundle
{
    [MenuItem("7DTD/Build bundle %#b")]
    static void Build() => BuildPipeline.BuildAssetBundles(@"C:\path\to\MyMod\Resources", new[]
    {
        new AssetBundleBuild { assetBundleName = "mymod.unity3d", assetNames = new[] { "Assets/MyEntity.prefab" } }
    }, BuildAssetBundleOptions.None, BuildTarget.StandaloneWindows64);
}
```

## MCP tools

| Tools | |
|---|---|
| `search_code`, `decompile`, `find_usages` | read the code of the game, also without a running game |
| `create_mod`, `install_mod` | new mod project (code or only XML); build a mod into the test profile |
| `start_game`, `stop_game`, `open_world`, `close_world` | the game with the test profile, see below |
| `apply_changes` | after changing code, XML, bundles or icons: build, switch the patches, reload what changed, return compiler and game errors. `keepState` uses `update` (experimental) |
| `reload_mod`, `reload_patch`, `rollback`, `reload_xml` | like the console commands, `reload_xml` by default only for changed files |
| `game_status`, `list_patches`, `recent_errors`, `read_log` | information about the running game |
| `get_state`, `find_objects`, `query_xml`, `screenshot` | world, player, inventory, entities, blocks, XML after all patches, picture |
| `teleport`, `move_to`, `look_at`, `press_key`, `ui` | control the player and the windows. `move_to` walks in a straight line, without path finding |
| `spawn`, `save_checkpoint`, `reset` | create entities, items and blocks; go back to the checkpoint |
| `run_command`, `run_code` | console commands and any C# code in the running game, for everything else |

`reset` removes what was made with `spawn` and restores the player (also if dead), inventory, buffs and time. It does not undo other changes of the world, for example
destroyed blocks. On a dedicated server the tools for the local player, windows and screenshots are not available.

### Test profile

`start_game` uses `%LOCALAPPDATA%/DevBridge/profile` for saves, settings and mods, with its own copy of Harmony and this mod. The installed game, its `Mods` folder
and the normal saves and settings are not changed. Mods in the `Mods` folder of the game are loaded too.

- Steam has to run, and the game must not be open already.
- The game shows its license agreement once in a new profile. Agents don't accept it, that is up to you. Local worlds also work without an answer.
- Use a normal world such as `Pregen06k01`. In `Empty` there is no real ground and no path finding.
- The window size in the registry is shared with the normal game, it is restored after the test game was closed.
- After a tool was used, the console no longer opens by itself for errors. They are in `recent_errors`.

| Environment variable of the MCP server | |
|---|---|
| `DEVBRIDGE_GAME_DIR` | game folder, if it is not found |
| `DEVBRIDGE_HARMONY_DIR` | folder with our `0Harmony.dll`, see [harmony.md](harmony.md) |
| `DEVBRIDGE_PROFILE` | another folder for the test profile |
| `DEVBRIDGE_PID` | process id of the game to use, if several are running |
