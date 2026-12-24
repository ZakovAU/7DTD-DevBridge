using HarmonyLib;
using System;
using System.Collections.Generic;

namespace SevenDaysDevReload
{
	/// <summary>
	/// Keeps the numeric ids of all items and blocks the same while they are recreated.
	/// The game only remembers ids of things that were saved once and numbers everything else in file order, so adding a single
	/// item would otherwise turn items that players are carrying into different ones.
	/// </summary>
	internal static class IdPinning
	{
		static bool active;
		static Dictionary<string, int> items, blocks;

		// Blocks have their own ids. Quest items come from quests.xml, are all represented by a single item and have no id at all
		static bool HasItemId(ItemClass item) => !item.IsBlock() && !(item is ItemClassQuest);

		/// <summary>
		/// Quest items are only created by quests.xml, so they need to be carried over. They replace the item from items.xml that has the same name
		/// </summary>
		public static List<ItemClass> QuestItems()
		{
			var result = new List<ItemClass>();
			foreach (var item in ItemClass.nameToItem.Values)
				if (item is ItemClassQuest) result.Add(item);
			return result;
		}

		public static void RestoreQuestItems(List<ItemClass> questItems)
		{
			foreach (var item in questItems)
			{
				var name = item.GetItemName();
				ItemClass.nameToItem[name] = item;
				ItemClass.nameToItemCaseInsensitive[name] = item;
				ItemClass.itemNames.Add(name);
			}
		}

		public static Dictionary<string, int> CurrentItems()
		{
			var result = new Dictionary<string, int>();
			// Not nameToItem, quest items hide the item with the same name there
			for (var id = 0; id < ItemClass.list.Length; id++)
				if (ItemClass.list[id] is ItemClass item && HasItemId(item)) result[item.GetItemName()] = id;
			return result;
		}

		public static Dictionary<string, int> CurrentBlocks()
		{
			var result = new Dictionary<string, int>();
			foreach (var pair in Block.nameToBlock) result[pair.Key] = pair.Value.blockID;
			return result;
		}

		/// <summary>Returns the name of an item or block that is not registered under its own id, or null if everything is fine</summary>
		public static string FindInvalid()
		{
			foreach (var pair in ItemClass.nameToItem)
				if (HasItemId(pair.Value) && ItemClass.GetForId(pair.Value.Id) != pair.Value) return pair.Key;
			foreach (var pair in Block.nameToBlock)
				if (Block.list[pair.Value.blockID] != pair.Value) return pair.Key;
			return null;
		}

		// Names are remembered for the whole game session, so that the id of something that was removed is not given to something else
		static object session;
		static readonly Dictionary<string, int> knownItems = new Dictionary<string, int>(), knownBlocks = new Dictionary<string, int>();

		public static void Begin()
		{
			if (!ReferenceEquals(session, GameManager.Instance.World))
			{
				session = GameManager.Instance.World;
				knownItems.Clear();
				knownBlocks.Clear();
			}
			items = knownItems;
			blocks = knownBlocks;
			foreach (var pair in CurrentItems()) items[pair.Key] = pair.Value;
			foreach (var pair in CurrentBlocks()) blocks[pair.Key] = pair.Value;
			active = true;
		}

		public static void End() => active = false;

		static NameIdMapping CreateMapping(int size, Dictionary<string, int> pinned, NameIdMapping saved, IEnumerable<string> names, Func<string, int> firstId)
		{
			var mapping = new NameIdMapping(null, size);
			foreach (var pair in pinned) mapping.AddMapping(pair.Value, pair.Key);
			// Ids in the save game that belong to things which don't exist right now are taken as well
			if (saved != null)
				for (var id = 0; id < size; id++)
				{
					var name = saved.GetNameForId(id);
					if (name != null && mapping.GetIdForName(name) < 0) mapping.AddMapping(id, name);
				}

			foreach (var name in names)
			{
				if (mapping.GetIdForName(name) >= 0) continue;
				var id = firstId(name);
				while (id < size && mapping.GetNameForId(id) != null) id++;
				if (id >= size) throw new InvalidOperationException($"No free id left for '{name}'");
				mapping.AddMapping(id, name);
				pinned[name] = id;
			}
			return mapping;
		}

		[HarmonyPatch(typeof(ItemClass), nameof(ItemClass.AssignIds))]
		static class Items
		{
			static void Prefix(out NameIdMapping __state)
			{
				__state = ItemClass.nameIdMapping;
				if (!active) return;
				var names = new List<string>();
				foreach (var pair in ItemClass.nameToItem)
					if (HasItemId(pair.Value)) names.Add(pair.Key);
				ItemClass.nameIdMapping = CreateMapping(ItemClass.MAX_ITEMS, items, __state, names, _ => Block.ItemsStartHere + 1);
			}

			static void Finalizer(NameIdMapping __state)
			{
				if (active) ItemClass.nameIdMapping = __state;
			}
		}

		[HarmonyPatch(typeof(Block), nameof(Block.AssignIds))]
		static class Blocks
		{
			static void Prefix(out NameIdMapping __state)
			{
				__state = Block.nameIdMapping;
				if (!active) return;
				Block.nameIdMapping = CreateMapping(Block.MAX_BLOCKS, blocks, __state, new List<string>(Block.nameToBlock.Keys),
					name => Block.nameToBlock[name].shape.IsTerrain() ? 1 : 256);
			}

			static void Finalizer(NameIdMapping __state)
			{
				if (active) Block.nameIdMapping = __state;
			}
		}
	}
}
