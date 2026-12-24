using System.Collections.Generic;
using System.Linq;
using UnityEngine.Scripting;

namespace SevenDaysDevReload
{
	[Preserve]
	public class ConsoleCmdReloadXml : ConsoleCmdAbstract
	{
		public override string[] getCommands() => new[] { "reloadxml", "rxml" };

		public override string getDescription() => "Reloads XML configs including the patches of mods while a game is running";

		public override string getHelp() =>
			"Usage:\n" +
			"  reloadxml                      reload items, buffs, progression and everything that depends on them, and localization\n" +
			"  reloadxml <name> [<name>...]   reload only these configs and what depends on them, e.g. 'reloadxml items localization'\n" +
			"  reloadxml <name>... force      also continue if items or blocks no longer exist\n" +
			"  reloadxml list                 show what can be reloaded\n" +
			"Blocks are only reloaded by name. Chunks are processed in the background meanwhile, so use a test world for that.\n" +
			"If a file is not valid the current data stays active. New mod folders and new icons still need a restart.";

		static readonly string[] defaults = { XmlReloader.Localization, "items", "buffs", "progression" };

		public override void Execute(List<string> _params, CommandSenderInfo _senderInfo)
		{
			var console = SingletonMonoBehaviour<SdtdConsole>.Instance;
			if (_params.Count == 1 && _params[0].EqualsCaseInsensitive("list"))
			{
				console.Output(string.Join(", ", XmlReloader.Reloadable.Concat(new[] { XmlReloader.Localization })));
				return;
			}

			var force = _params.Any(p => p.EqualsCaseInsensitive("force"));
			var names = _params.Where(p => !p.EqualsCaseInsensitive("force")).ToArray();
			var result = XmlReloader.Reload(names.Length > 0 ? names : defaults, force);

			console.Output($"{(result.Success ? "OK" : "FAILED")} ({result.Milliseconds} ms): {result.Message}");
			if (result.Reloaded.Count > 0) console.Output("Reloaded: " + string.Join(", ", result.Reloaded));
			if (result.Added.Count > 0) console.Output("Added: " + string.Join(", ", result.Added));
			if (result.Success && result.Removed.Count > 0) console.Output("Removed: " + string.Join(", ", result.Removed));
			foreach (var problem in result.Problems.Take(20)) console.Output(problem);
			if (result.Problems.Count > 20) console.Output($"... and {result.Problems.Count - 20} more, see log");
		}
	}
}
