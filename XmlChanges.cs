using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SevenDaysDevReload
{
	/// <summary>Knows which config files of mods were changed since the game read them</summary>
	public static class XmlChanges
	{
		static Dictionary<string, DateTime> loaded = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

		static Dictionary<string, DateTime> Scan()
		{
			var result = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
			foreach (var mod in ModManager.GetLoadedMods())
			{
				var config = Path.Combine(mod.Path, "Config");
				if (!Directory.Exists(config)) continue;
				foreach (var file in Directory.GetFiles(config, "*.*", SearchOption.AllDirectories))
					if (file.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) || Path.GetFileName(file).Equals("Localization.csv", StringComparison.OrdinalIgnoreCase))
						result[file] = File.GetLastWriteTimeUtc(file);
			}
			return result;
		}

		/// <summary>To be called before the game reads all configs</summary>
		internal static void SetAllLoaded() => loaded = Scan();

		static string NameOf(string file)
		{
			var parts = file.Replace('\\', '/').Split('/');
			var index = Array.FindLastIndex(parts, part => part.Equals("Config", StringComparison.OrdinalIgnoreCase));
			var name = string.Join("/", parts.Skip(index + 1));
			return name.Substring(0, name.LastIndexOf('.'));
		}

		/// <summary>Names of changed, new and deleted configs, as used by <see cref="XmlReloader.Reload"/></summary>
		public static List<string> Find()
		{
			var now = Scan();
			return now.Where(pair => !loaded.TryGetValue(pair.Key, out var time) || time != pair.Value).Select(pair => pair.Key)
				.Concat(loaded.Keys.Where(file => !now.ContainsKey(file)))
				.Select(NameOf).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
		}

		internal static Action<IEnumerable<string>> PrepareReload()
		{
			// Files can change again while they are being loaded
			var now = Scan();
			return names =>
			{
				var reloaded = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
				foreach (var file in loaded.Keys.Where(file => reloaded.Contains(NameOf(file))).ToList()) _ = loaded.Remove(file);
				foreach (var pair in now.Where(pair => reloaded.Contains(NameOf(pair.Key)))) loaded[pair.Key] = pair.Value;
			};
		}
	}
}
