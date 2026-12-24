using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using UnityEngine.Scripting;

namespace SevenDaysDevReload
{
	[Preserve]
	public class ConsoleCmdReloadMod : ConsoleCmdAbstract
	{
		public override bool AllowedInMainMenu => true;

		public override string[] getCommands() => new[] { "reloadmod", "rmod" };

		public override string getDescription() => "Replaces the Harmony patches of a mod with the ones from a new build of its DLL";

		public override string getHelp() =>
			"Usage:\n" +
			"  reloadmod <mod>              switch all patches of the mod to the newest DLL in its folder or in <mod folder>/" + ModReloader.BuildFolder + "\n" +
			"  reloadmod <mod> <class>      switch only one patch class\n" +
			"  reloadmod <mod> all          also apply patch classes that the mod did not apply before\n" +
			"  reloadmod <mod> update       EXPERIMENTAL: update all changed methods of the running mod and keep its data\n" +
			"  reloadmod <mod> rollback     go back to the patches from before the last reload\n" +
			"  reloadmod <mod> list         show the active patches of the mod ('reloadmod list' for all mods)\n" +
			"If anything is wrong with the new build, all old patches stay active.";

		public override void Execute(List<string> _params, CommandSenderInfo _senderInfo)
		{
			var console = SingletonMonoBehaviour<SdtdConsole>.Instance;
			if (_params.Count == 1 && _params[0].EqualsCaseInsensitive("list"))
			{
				foreach (var line in ModReloader.ListPatches()) console.Output(line);
				return;
			}
			if (_params.Count < 1 || _params.Count > 2)
			{
				console.Output(getHelp());
				return;
			}

			var mod = ModManager.GetLoadedMods().FirstOrDefault(m => m.Name.EqualsCaseInsensitive(_params[0]) || m.FolderName.EqualsCaseInsensitive(_params[0]));
			if (mod == null || mod.allAssemblies.Count == 0)
			{
				console.Output($"FAILED: There is no mod '{_params[0]}' with a DLL. Mods: " +
					string.Join(", ", ModManager.GetLoadedMods().Where(m => m.allAssemblies.Count > 0).Select(m => m.Name)));
				return;
			}

			var option = _params.Count > 1 ? _params[1] : null;
			if ("list".Equals(option, StringComparison.OrdinalIgnoreCase))
			{
				foreach (var line in ModReloader.ListPatches(mod)) console.Output(line);
				return;
			}

			var watch = Stopwatch.StartNew();
			var all = "all".Equals(option, StringComparison.OrdinalIgnoreCase);
			var result = "rollback".Equals(option, StringComparison.OrdinalIgnoreCase)
				? ModReloader.Rollback(mod)
				: "update".Equals(option, StringComparison.OrdinalIgnoreCase) ? ModReloader.Update(mod)
				: ModReloader.Reload(mod, all ? null : option, all);
			console.Output($"{(result.Success ? "OK" : "FAILED")} ({watch.ElapsedMilliseconds} ms): {result.Message}");
			foreach (var detail in result.Details) console.Output("  " + detail);
		}
	}
}
