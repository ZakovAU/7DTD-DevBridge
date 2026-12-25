using Noemax.GZip;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using UnityEngine;

namespace SevenDaysDevReload
{
	public class XmlReloadResult
	{
		public bool Success;
		public string Message;
		public readonly List<string> Reloaded = new List<string>();
		public readonly List<string> Added = new List<string>();
		public readonly List<string> Removed = new List<string>();
		/// <summary>Errors and warnings the game logged during the reload</summary>
		public readonly List<string> Problems = new List<string>();
		public long Milliseconds;
	}

	/// <summary>
	/// Reloads XML configs of a running game. Unlike WorldStaticData.ReloadInGameXML this includes the Config/*.xml patches of mods,
	/// keeps item and block ids, and goes back to the previous data if something fails.
	/// </summary>
	public static class XmlReloader
	{
		public const string Localization = "localization";
		const string WarningPrefix = "Warning: ";

		class Entry
		{
			public WorldStaticData.XmlLoadInfo Info;
			public XmlFile Xml;
			public byte[] Compressed;
			public byte[] PreviousCompressed;
		}

		// What needs to be loaded again because it refers to objects that get recreated
		static readonly Dictionary<string, string[]> dependents = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
		{
			["shapes"] = new[] { "blocks" },
			// shape definitions are freed once the blocks are loaded, blocks can't be loaded again without them
			["blocks"] = new[] { "shapes", "items" },
			["items"] = new[] { "item_modifiers", "recipes", "loot", "traders" },
			// modifiers are items too: loading them again needs a clean item list
			["item_modifiers"] = new[] { "items" },
		};

		// The game does not offer to reload these, but nothing keeps references to their old data that matter:
		// they are looked up by name or id whenever they are used
		static readonly HashSet<string> alsoReloadable = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "entityclasses", "entitygroups", "gamestages", "dialogs", "sounds", "utilityai", "spawning", "quests" };

		public static IEnumerable<string> Reloadable => WorldStaticData.xmlsToLoad.Where(info => info.AllowReloadDuringGame || alsoReloadable.Contains(info.XmlName)).Select(info => info.XmlName)
			.Concat(GameManager.IsDedicatedServer ? new string[0] : uiFiles);

		const string UiPrefix = "XUi_";
		static readonly string[] uiFiles = { "XUi_Common/styles", "XUi_Common/templates", "XUi_InGame/styles", "XUi_InGame/templates", "XUi_InGame/windows", "XUi_InGame/xui" };

		/// <summary>Builds the UI of the current player, or of the main menu, again from its XML files</summary>
		public static void ReloadUi()
		{
			var ui = LocalPlayerUI.GetUIForPrimaryPlayer() ?? LocalPlayerUI.primaryUI;
			ui.windowManager.CloseAllOpenModalWindows();
			XUi.Reload(ui);
			ui.xui.SetDataConnections();
		}

		/// <summary>Reloads the given configs and everything that depends on them. Needs to be called on the main thread</summary>
		/// <param name="names">Config names without .xml, or "localization"</param>
		/// <param name="allowRemoval">Continue if items or blocks no longer exist. Existing ones in the world or in inventories become invalid</param>
		public static XmlReloadResult Reload(IEnumerable<string> names, bool allowRemoval = false)
		{
			var result = new XmlReloadResult();
			var watch = Stopwatch.StartNew();
			void OnLog(string formatted, string plain, string trace, LogType type, DateTime time, long uptime, in LoggerData data)
			{
				if (type != LogType.Log && ThreadManager.IsMainThread()) result.Problems.Add((type == LogType.Warning ? WarningPrefix : "Error: ") + plain);
			}

			if (!ThreadManager.IsMainThread()) return Fail(result, "XML can only be reloaded on the main thread");
			if (GameManager.Instance?.World == null) return Fail(result, "No game is running. XML is read again when a game is started");
			var connections = SingletonMonoBehaviour<ConnectionManager>.Instance;
			if (!connections.IsServer) return Fail(result, "XML can only be reloaded by the host");
			if (connections.ClientCount() > 0) return Fail(result, "Other players are connected and would keep the old XML");

			Log.LogCallbacksExtendedData += OnLog;
			try
			{
				var setLoaded = XmlChanges.PrepareReload();
				ReloadInternal(result, names, allowRemoval);
				if (result.Success) setLoaded(result.Reloaded);
			}
			catch (Exception ex)
			{
				_ = Fail(result, ex.ToString());
			}
			finally
			{
				Log.LogCallbacksExtendedData -= OnLog;
				result.Milliseconds = watch.ElapsedMilliseconds;
			}
			return result;
		}

		static XmlReloadResult Fail(XmlReloadResult result, string message)
		{
			result.Success = false;
			result.Message = message;
			return result;
		}

		static void ReloadInternal(XmlReloadResult result, IEnumerable<string> names, bool allowRemoval)
		{
			var selected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			void Select(string name)
			{
				if (!selected.Add(name) || !dependents.TryGetValue(name, out var others)) return;
				foreach (var other in others) Select(other);
			}
			var available = new HashSet<string>(Reloadable, StringComparer.OrdinalIgnoreCase) { Localization };
			foreach (var name in names)
			{
				if (!available.Contains(name))
				{
					_ = Fail(result, $"'{name}' can't be reloaded while a game is running. Possible: {string.Join(", ", available)}");
					return;
				}
				Select(name);
			}

			var ui = selected.Where(name => name.StartsWith(UiPrefix, StringComparison.OrdinalIgnoreCase)).ToList();
			selected.ExceptWith(ui);
			if (ui.Count > 0)
				foreach (var name in uiFiles)
				{
					var errors = result.Problems.Count;
					XmlFile xml = null;
					ThreadManager.RunCoroutineSync(XmlPatcher.LoadAndPatchConfig(name, file => xml = file));
					if (xml != null && !result.Problems.Skip(errors).Any(IsFatal)) continue;
					_ = Fail(result, $"{name}.xml is not valid, nothing was changed: {result.Problems.Skip(errors).FirstOrDefault(IsFatal) ?? "see log"}");
					return;
				}

			// Step 1: read and patch all files. Nothing is changed until every one of them is fine
			var entries = new List<Entry>();
			foreach (var info in WorldStaticData.xmlsToLoad.Where(info => selected.Contains(info.XmlName)))
			{
				var errors = result.Problems.Count;
				var entry = Prepare(info);
				// The game skips a mod's file if it is not valid, which would silently drop everything the mod adds
				var failed = result.Problems.Skip(errors).FirstOrDefault(IsFatal);
				if (entry == null || failed != null)
				{
					_ = Fail(result, $"{info.XmlName}.xml is not valid, nothing was changed: {failed ?? "see log"}");
					return;
				}
				entries.Add(entry);
			}

			// Names are looked up while loading the rest, so this has to be first
			if (selected.Contains(Localization))
			{
				if (!global::Localization.ReloadBaseLocalization()) throw new InvalidDataException("Could not load Localization.csv");
				ThreadManager.RunCoroutineSync(ModManager.LoadLocalizations(false));
				result.Reloaded.Add(Localization);
			}

			// Step 2: replace the data
			var itemsBefore = IdPinning.CurrentItems();
			var blocksBefore = IdPinning.CurrentBlocks();
			var invalid = IdPinning.FindInvalid();
			if (invalid != null)
			{
				_ = Fail(result, $"The current data is already damaged ('{invalid}' has no valid id), restart the game WITHOUT saving");
				return;
			}
			// quests.xml creates them itself
			var questItems = selected.Contains("items") && !selected.Contains("quests") ? IdPinning.QuestItems() : new List<ItemClass>();
			string failure = null;
			IdPinning.Begin();
			try
			{
				foreach (var entry in entries) Apply(entry.Info, entry.Xml);
				IdPinning.RestoreQuestItems(questItems);
				Compare(result, itemsBefore, IdPinning.CurrentItems());
				Compare(result, blocksBefore, IdPinning.CurrentBlocks());
				if (result.Removed.Count > 0 && !allowRemoval)
					failure = $"These would no longer exist: {string.Join(", ", result.Removed)}. Use 'force' to do it anyway";
			}
			catch (Exception ex)
			{
				failure = ex.ToString();
			}

			try
			{
				if (failure != null)
				{
					foreach (var entry in entries) Apply(entry.Info, Decompress(entry));
					IdPinning.RestoreQuestItems(questItems);
					result.Added.Clear();
					_ = Fail(result, "The previous data was restored. " + failure);
				}
				else
				{
					// Used for players who join later
					foreach (var entry in entries) entry.Info.CompressedXmlData = entry.Compressed;
					result.Reloaded.AddRange(entries.Select(entry => entry.Info.XmlName));
					result.Success = true;
					result.Message = "Reloaded";
				}
			}
			catch (Exception ex)
			{
				_ = Fail(result, $"The previous data could not be restored, restart the game WITHOUT saving. {ex}\nOriginal problem: {failure}");
			}
			finally
			{
				IdPinning.End();
			}

			foreach (var entity in GameManager.Instance.World.Entities.list.ToArray()) entity.OnXMLChanged();
			if (result.Success && selected.Contains("quests"))
			{
				var active = GameManager.Instance.World.Players.list.SelectMany(player => player.QuestJournal.quests)
					.Where(quest => quest.CurrentState == Quest.QuestState.InProgress || quest.CurrentState == Quest.QuestState.ReadyForTurnIn).Select(quest => quest.ID).Distinct().ToList();
				if (active.Count > 0) result.Problems.Add(WarningPrefix + "Active quests keep the old version, remove and start them again to test changes: " + string.Join(", ", active));
			}

			if (ui.Count == 0 || !result.Success) return;
			var before = result.Problems.Count;
			ReloadUi();
			result.Reloaded.AddRange(ui);
			if (result.Problems.Skip(before).FirstOrDefault(IsFatal) is { } problem)
				_ = Fail(result, "The UI has errors. Fix the XML and reload it again: " + problem);
		}

		// A patch that did not apply is only a warning, this is normal for some mods
		static bool IsFatal(string problem) => !problem.StartsWith(WarningPrefix);

		static Entry Prepare(WorldStaticData.XmlLoadInfo info)
		{
			XmlFile xml = null;
			ThreadManager.RunCoroutineSync(XmlPatcher.LoadAndPatchConfig(info.XmlName, file => xml = file));
			if (xml == null) return null;

			var failed = false;
			ThreadManager.RunCoroutineSync(XmlPatcher.ApplyConditionalXmlBlocks(info.XmlName, xml, new MicroStopwatch(true), XmlPatcher.EEvaluator.Host, () => failed = true));
			if (failed) return null;
			xml.RemoveComments();

			var entry = new Entry { Info = info, Xml = xml, PreviousCompressed = info.CompressedXmlData };
			try
			{
				using var memory = new MemoryStream();
				using var zip = new DeflateOutputStream(memory, 3);
				ThreadManager.RunCoroutineSync(WorldStaticData.cacheSingleXml(info, xml, memory, zip));
				entry.Compressed = info.CompressedXmlData;
			}
			finally
			{
				info.CompressedXmlData = entry.PreviousCompressed;
			}
			if (entry.PreviousCompressed == null) throw new InvalidOperationException($"There is no copy of the current {info.XmlName}.xml to go back to");
			return ApplyClientConditions(info, xml) ? entry : null;
		}

		static bool ApplyClientConditions(WorldStaticData.XmlLoadInfo info, XmlFile xml)
		{
			var failed = false;
			ThreadManager.RunCoroutineSync(XmlPatcher.ApplyConditionalXmlBlocks(info.XmlName, xml, new MicroStopwatch(true), XmlPatcher.EEvaluator.Client, () => failed = true));
			return !failed;
		}

		static XmlFile Decompress(Entry entry)
		{
			using var memory = new MemoryStream(entry.PreviousCompressed);
			using var zip = new DeflateInputStream(memory);
			var xml = new XmlFile(zip);
			if (!ApplyClientConditions(entry.Info, xml)) throw new InvalidDataException($"Previous {entry.Info.XmlName}.xml is not usable");
			return xml;
		}

		static void Apply(WorldStaticData.XmlLoadInfo info, XmlFile xml)
		{
			if (info.ReloadDuringGameMethod != null)
			{
				info.ReloadDuringGameMethod(xml);
				return;
			}
			// The cleanup of blocks also clears data that is only set up by materials. Loading blocks starts with new lists anyway
			if (info.XmlName == "blocks") TileEntityCompositeData.Cleanup();
			else info.CleanupMethod?.Invoke();
			if (info.XmlName == "sounds")
			{
				Audio.Manager.audioData?.Clear();
				// Only contains the noise of sounds
				AIDirectorData.Cleanup();
			}
			ThreadManager.RunCoroutineSync(info.LoadMethod(xml));
			if (info.ExecuteAfterLoad != null) ThreadManager.RunCoroutineSync(info.ExecuteAfterLoad());
		}

		static void Compare(XmlReloadResult result, Dictionary<string, int> before, Dictionary<string, int> after)
		{
			foreach (var pair in after)
				if (!before.TryGetValue(pair.Key, out var id)) result.Added.Add($"{pair.Key} ({pair.Value})");
				else if (id != pair.Value) throw new InvalidOperationException($"Id of {pair.Key} changed from {id} to {pair.Value}");
			result.Removed.AddRange(before.Keys.Where(name => !after.ContainsKey(name)));
		}
	}
}
