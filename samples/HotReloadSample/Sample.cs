using HarmonyLib;
using System.Diagnostics;
using System.Reflection;

namespace HotReloadSample
{
	public class ModApi : IModApi
	{
		public static int Counter;

		public void InitMod(Mod _modInstance)
		{
			var harmony = new Harmony("HotReloadSample");
			harmony.PatchAll(typeof(ModApi).Assembly);
			// Patches without attributes can be reloaded as well
			_ = harmony.Patch(AccessTools.Method(typeof(ConsoleCmdListItems), "Execute"), postfix: new HarmonyMethod(typeof(ManualPatch), nameof(ManualPatch.After)));
		}

		// Optional: called in the old build after its patches were replaced. Remove event handlers, objects etc. here
		static void OnHotUnload() => Log.Out("[Sample] unload 1");

		// Optional: called in the new build. Take over state and register event handlers again here
		static void OnHotReload(Assembly previous)
		{
			Counter = (int)previous.GetType(typeof(ModApi).FullName).GetField(nameof(Counter)).GetValue(null);
			Log.Out($"[Sample] loaded 1, counter was {Counter}");
		}
	}

	[HarmonyPatch(typeof(ConsoleCmdListItems), "Execute")]
	static class ListItemsPatch
	{
		static void Prefix() => SingletonMonoBehaviour<SdtdConsole>.Instance.Output($"SAMPLE list 1 counter={ModApi.Counter} {new StackTrace(true).GetFrame(0).GetFileLineNumber()}");
	}

	// This method is running while the console executes a command
	[HarmonyPatch(typeof(GameManager), "Update")]
	static class UpdatePatch
	{
		static void Postfix() => ModApi.Counter += 1;
	}

	static class ManualPatch
	{
		public static void After() => SingletonMonoBehaviour<SdtdConsole>.Instance.Output("SAMPLE manual 1");
	}
}
