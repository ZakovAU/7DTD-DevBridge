# Why DevBridge has its own Harmony

7 Days to Die comes with [HarmonyX](https://github.com/BepInEx/HarmonyX) 2.13.0, the library mods use to patch the game. It's in `Mods/0_TFP_Harmony`. DevBridge needs a slightly changed version of one file in there, `0Harmony.dll`.

You only need it to reload **code**. XML, icons and asset bundles reload fine with the game's own file. Your finished mod doesn't need it, and your players never have to install it.

One thing to know when you use the game's file with `watch` or `apply`: as long as there are code changes it can't load, XML isn't reloaded either. Restart the game to pick up the code.

## What was the problem?

Harmony is made for patches that are applied once when the game starts and then stay. Reloading a mod means replacing patches over and over while the game is running, and the normal version has some trouble with that:

- To change a patch it takes the old one off first and then applies the new one. For a moment the method runs without any patches.
- If the new patch turns out to be broken, the old one is already gone.
- A mod usually has many patches. If number 20 fails, the first 19 are new and the rest are old.
- When the last patch is removed, the game keeps running a copy of the method instead of the original.

## What we changed

- **Patches are swapped in place.** The new version is built first, then the method switches over to it. If building it fails, the old patch keeps running.
- **All or nothing.** All patches of a mod are switched together. If one of them fails, everything goes back to how it was.
- **Unpatching is real.** Without any patches left, the original method runs again.
- Removing all patches of a class now includes its IL manipulators, which were left behind before.

New for code that uses Harmony: `PatchTransaction`, `Harmony.ReplacePatch`, `Harmony.ReplacePatchClass` and `Harmony.Reload`.

How prefixes, postfixes, transpilers and finalizers work is not changed. Our file is built from the same version of the source as the game's, and the other DLLs in the folder stay as they are. The source is in the [`hot-reload-7dtd`](https://github.com/ZakovAU/HarmonyX/tree/hot-reload-7dtd) branch of our fork, and every release has the changes as a patch file in `source`.

## Installing it

If an agent or `start_game` runs your test games, **you don't have to replace anything in the game**. The server finds our `0Harmony.dll` in the `Harmony` folder of the release and only uses it in the separate test profile. If you built DevBridge from source, copy it into a folder called `harmony` inside the project.

To reload code in your normal game:

1. Close the game.
2. Go to `7 Days To Die/Mods/0_TFP_Harmony`.
3. **Make a backup:** copy `0Harmony.dll` to a folder outside of `Mods`. Don't leave the copy in the `Mods` folder, the game could try to load it.
4. Copy `Harmony/0Harmony.dll` from the release over the one in `0_TFP_Harmony`.
5. Start the game without EAC.

Only replace that one file. `TfpHarmony.dll`, `System.ValueTuple.dll` and the rest have to stay.

To check which one you have, right-click `0Harmony.dll` → Properties → Details. The product version of ours starts with `2.13.0-devbridge`.

## Going back

Close the game and copy your backup back. If you lost it, delete `0Harmony.dll` and let Steam verify the game files, it downloads the original again.

## After a game update

An update can put the original file back, then you need to copy ours again. If the game moves to a newer HarmonyX, **don't use the old file**, wait for a DevBridge release that matches. `start_game` checks this and tells you.

## Building it yourself

```
git clone -b hot-reload-7dtd https://github.com/ZakovAU/HarmonyX.git
dotnet build HarmonyX/Harmony -c Release -f net452
```

Without access to that branch, apply the patch file from the release to HarmonyX 2.13.0 (commit `ef84f6e4`).

The result is `HarmonyX/Harmony/bin/Release/net452/0Harmony.dll`. If the `HarmonyX` folder is next to the DevBridge folder, it is found there without copying it. You don't need the other DLLs from that build.

HarmonyX and Harmony are available under the MIT license, the license files are included in the release.
