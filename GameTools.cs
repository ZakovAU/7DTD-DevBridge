using Newtonsoft.Json.Linq;
using Platform;
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Xml.Linq;
using System.Xml.XPath;
using UnityEngine;

namespace SevenDaysDevReload
{
	/// <summary>Commands that look at the running game or change something in it. Everything runs on the main thread</summary>
	internal static class GameTools
	{
		public static readonly Dictionary<string, Command> Commands = new Dictionary<string, Command>
		{
			["get_state"] = Now(GetState),
			["find_objects"] = Now(FindObjects),
			["teleport"] = Teleport,
			["look_at"] = LookAt,
			["reload_assets"] = ReloadAssets,
			["move_to"] = MoveTo,
			["press_key"] = PressKey,
			["spawn"] = Now(Spawn),
			["checkpoint"] = Now(SaveCheckpoint),
			["reset"] = Reset,
			["screenshot"] = Screenshot,
			["run_command"] = Now(RunConsoleCommand),
			["run_code"] = RunCode,
			["query_xml"] = Now(QueryXml),
			["ui"] = Ui,
			["open_world"] = Now(OpenWorld),
			["close_world"] = CloseWorld,
			["quit"] = Quit,
		};

		static Command Now(Action<JObject, JObject> action)
		{
			IEnumerator Run(JObject request, JObject response)
			{
				action(request, response);
				yield break;
			}
			return Run;
		}

		#region Common

		public static bool IsReady => GameManager.Instance?.World != null && GameManager.Instance.gameStateManager.IsGameStarted()
			&& (GameManager.IsDedicatedServer || GameManager.Instance.World.GetPrimaryPlayer() is { Spawned: true });

		public static bool IsAtMainMenu => !GameManager.IsDedicatedServer && GameManager.Instance != null && GameManager.Instance.World == null
			&& !SingletonMonoBehaviour<ConnectionManager>.Instance.IsServer && !SingletonMonoBehaviour<ConnectionManager>.Instance.IsClient && LocalPlayerUI.primaryUI?.xui is { IsReady: true };

		static World World => GameManager.Instance?.World ?? throw new CommandException("No world is running, use open_world first");

		static EntityPlayerLocal LocalPlayer => World.GetPrimaryPlayer() ?? throw new CommandException(GameManager.IsDedicatedServer
			? "This is a dedicated server without a local player" : "The player is not in the world yet");

		static EntityPlayer FindPlayer() => World.GetPrimaryPlayer() ?? World.Players.list.FirstOrDefault();

		static void NeedServer()
		{
			if (!SingletonMonoBehaviour<ConnectionManager>.Instance.IsServer) throw new CommandException("Only possible in a game that is hosted here");
		}

		static JArray Json(Vector3 vector) => new JArray(Math.Round(vector.x, 2), Math.Round(vector.y, 2), Math.Round(vector.z, 2));

		static Vector3? Position(JObject request)
		{
			if (request["x"] == null || request["z"] == null) return null;
			return new Vector3((float)request["x"], (float?)request["y"] ?? float.NaN, (float)request["z"]);
		}

		static Vector3 WithHeight(Vector3 position)
		{
			if (float.IsNaN(position.y)) position.y = World.GetHeightAt(position.x, position.z) + 1;
			return position;
		}

		static Vector3 PositionOrPlayer(JObject request) => Position(request) is { } position ? WithHeight(position)
			: FindPlayer()?.position ?? throw new CommandException("There is no player, x and z are needed");

		static JObject Json(ItemStack stack) => new JObject
		{
			["name"] = stack.itemValue.ItemClass?.GetItemName(),
			["count"] = stack.count,
			["quality"] = stack.itemValue.HasQuality ? stack.itemValue.Quality : (JToken)null
		};

		static JObject Describe(Entity entity, Vector3 from)
		{
			var result = new JObject
			{
				["id"] = entity.entityId,
				["class"] = EntityClass.GetEntityClassName(entity.entityClass),
				["type"] = entity.GetType().Name,
				["position"] = Json(entity.position),
				["distance"] = Math.Round(Vector3.Distance(from, entity.position), 1)
			};
			if (entity is EntityAlive alive)
			{
				result["name"] = alive.EntityName;
				result["health"] = $"{alive.Health}/{alive.GetMaxHealth()}";
				if (alive.IsDead()) result["dead"] = true;
			}
			else if (entity is EntityItem item) result["item"] = Json(item.itemStack);
			return result;
		}

		static JObject Describe(BlockValue block, Vector3i position) => new JObject
		{
			["name"] = block.Block.GetBlockName(),
			["position"] = new JArray(position.x, position.y, position.z),
			["rotation"] = block.rotation,
			["damage"] = block.damage > 0 ? block.damage : (JToken)null
		};

		#endregion

		#region Information

		static void GetState(JObject request, JObject response)
		{
			var world = World;
			var time = world.GetWorldTime();
			response["world"] = GamePrefs.GetString(EnumGamePrefs.GameWorld);
			response["save"] = GamePrefs.GetString(EnumGamePrefs.GameName);
			response["mode"] = GamePrefs.GetString(EnumGamePrefs.GameMode);
			response["time"] = $"day {GameUtils.WorldTimeToDays(time)}, {GameUtils.WorldTimeToHours(time):00}:{GameUtils.WorldTimeToMinutes(time):00}";
			response["bloodMoon"] = world.aiDirector?.BloodMoonComponent?.BloodMoonActive;
			response["ready"] = IsReady;
			response["entities"] = world.Entities.Count;
			response["fps"] = Math.Round(1 / Math.Max(Time.smoothDeltaTime, 0.0001f));
			var local = world.GetPrimaryPlayer();
			response["players"] = new JArray(world.Players.list.Select(player => Describe(player, player.position)));
			var target = local ?? FindPlayer();
			if (target == null) return;

			var details = new HashSet<string>(request["details"]?.Values<string>() ?? new string[0], StringComparer.OrdinalIgnoreCase);
			var state = new JObject
			{
				["id"] = target.entityId,
				["position"] = Json(target.position),
				["rotation"] = Json(target.rotation),
				["health"] = $"{target.Health}/{target.GetMaxHealth()}",
				["stamina"] = $"{target.Stamina:0}/{target.GetMaxStamina()}",
				["food"] = $"{target.Stats.Food.Value:0}/{target.Stats.Food.Max:0}",
				["water"] = $"{target.Stats.Water.Value:0}/{target.Stats.Water.Max:0}",
				["dead"] = target.IsDead(),
				["level"] = target.Progression.Level,
				["gameStage"] = target.gameStage,
				["biome"] = target.biomeStandingOn?.m_sBiomeName,
				["onGround"] = target.onGround,
				["vehicle"] = target.AttachedToEntity == null ? null : Describe(target.AttachedToEntity, target.position),
				["holding"] = Json(target.inventory.GetItemStack(target.inventory.holdingItemIdx)),
				["selectedSlot"] = target.inventory.holdingItemIdx,
				["buffs"] = new JArray(target.Buffs.ActiveBuffs.Select(buff => buff.BuffName))
			};
			if (local != null)
			{
				var hit = local.HitInfo;
				if (hit != null && hit.bHitValid)
				{
					var entity = hit.transform == null ? null : hit.transform.GetComponentInParent<Entity>();
					var lookingAt = entity != null ? Describe(entity, target.position) : Describe(world.GetBlock(hit.hit.blockPos), hit.hit.blockPos);
					lookingAt["distance"] = Math.Round(Mathf.Sqrt(hit.hit.distanceSq), 1);
					state["lookingAt"] = lookingAt;
				}
				response["openWindows"] = new JArray(OpenGroups(local.PlayerUI.xui).Select(group => group.Id));
			}
			if (details.Contains("inventory"))
			{
				state["toolbelt"] = new JArray(Toolbelt(target).Where(stack => !stack.IsEmpty()).Select(Json));
				state["backpack"] = new JArray(target.bag.itemGrid.items.Where(stack => !stack.IsEmpty()).Select(Json));
				state["equipment"] = new JArray(Enumerable.Range(0, target.equipment.GetSlotCount()).Select(i => target.equipment.GetSlotItem(i))
					.Where(item => item != null && !item.IsEmpty()).Select(item => item.ItemClass?.GetItemName()));
			}
			if (details.Contains("cvars")) state["cvars"] = new JObject(target.Buffs.CVars.OrderBy(pair => pair.Key).Select(pair => new JProperty(pair.Key, pair.Value)));
			if (details.Contains("quests"))
				state["quests"] = new JArray(target.QuestJournal.quests.Select(quest => new JObject { ["id"] = quest.ID, ["state"] = quest.CurrentState.ToString() }));
			if (details.Contains("progression"))
				state["progression"] = new JObject(target.Progression.ProgressionValues.Dict.Values.Where(value => value.Level > 0).Select(value => new JProperty(value.Name, value.Level)));
			response["player"] = state;
		}

		static ItemStack[] Toolbelt(EntityAlive entity) => Enumerable.Range(0, entity.inventory.Length).Select(i => entity.inventory.GetItemStack(i)).ToArray();

		static void FindObjects(JObject request, JObject response)
		{
			var name = (string)request["name"];
			var limit = (int?)request["limit"] ?? 30;
			var center = PositionOrPlayer(request);
			var kind = (string)request["kind"] ?? "entity";
			bool Matches(params string[] names) => string.IsNullOrEmpty(name) || names.Any(value => value != null && value.ContainsCaseInsensitive(name));

			if (kind == "entity")
			{
				var radius = (float?)request["radius"] ?? 100;
				var found = World.Entities.list.Where(entity => entity != null && Vector3.Distance(center, entity.position) <= radius
					&& Matches(EntityClass.GetEntityClassName(entity.entityClass), entity.GetType().Name, (entity as EntityAlive)?.EntityName,
						(entity as EntityItem)?.itemStack.itemValue.ItemClass?.GetItemName())).ToList();
				response["count"] = found.Count;
				response["found"] = new JArray(found.OrderBy(entity => Vector3.Distance(center, entity.position)).Take(limit).Select(entity => Describe(entity, center)));
				return;
			}
			if (kind != "block") throw new CommandException("kind has to be 'entity' or 'block'");
			if (string.IsNullOrEmpty(name)) throw new CommandException("A name is needed to search for blocks");

			var size = Mathf.Clamp((int?)request["radius"] ?? 20, 1, 60);
			var matching = new HashSet<int>(Block.list.Where(block => block != null && Matches(block.GetBlockName())).Select(block => block.blockID));
			var blocks = new List<(float Distance, Vector3i Position, BlockValue Value)>();
			var middle = World.worldToBlockPos(center);
			for (var x = middle.x - size; x <= middle.x + size; x++)
				for (var z = middle.z - size; z <= middle.z + size; z++)
				{
					if (!(World.GetChunkFromWorldPos(x, z) is Chunk)) continue;
					for (var y = Math.Max(0, middle.y - size); y <= Math.Min(255, middle.y + size); y++)
					{
						var value = World.GetBlock(x, y, z);
						if (value.isair || value.ischild || !matching.Contains(value.type)) continue;
						var position = new Vector3i(x, y, z);
						blocks.Add((Vector3.Distance(center, position.ToVector3Center()), position, value));
					}
				}
			response["count"] = blocks.Count;
			response["found"] = new JArray(blocks.OrderBy(block => block.Distance).Take(limit).Select(block => Describe(block.Value, block.Position)));
		}

		static void QueryXml(JObject request, JObject response)
		{
			var name = ((string)request["file"]).Replace('\\', '/');
			if (name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)) name = name.Substring(0, name.Length - 4);
			if (name.Split('/').Contains("..") || !File.Exists(Path.Combine(GameIO.GetGameDir("Data/Config"), name + ".xml")))
				throw new CommandException($"The game has no config '{name}'. Examples: items, blocks, XUi_InGame/windows");
			XmlFile xml = null;
			var problems = new JArray();
			using (new LogCapture((type, message) =>
			{
				if (type != LogType.Log) problems.Add(message);
			}))
				ThreadManager.RunCoroutineSync(XmlPatcher.LoadAndPatchConfig(name, file => xml = file));
			response["problems"] = problems;
			if (xml == null) throw new CommandException("Could not be loaded: " + string.Join("\n", problems));

			var xpath = (string)request["xpath"];
			if (string.IsNullOrEmpty(xpath)) return;
			object result;
			try
			{
				result = xml.XmlDoc.XPathEvaluate(xpath);
			}
			catch (XPathException ex)
			{
				throw new CommandException("Invalid XPath: " + ex.Message);
			}
			if (!(result is IEnumerable nodes) || result is string)
			{
				response["value"] = Convert.ToString(result, System.Globalization.CultureInfo.InvariantCulture);
				return;
			}
			var limit = (int?)request["limit"] ?? 10;
			var found = nodes.Cast<XObject>().ToList();
			response["count"] = found.Count;
			response["found"] = new JArray(found.Take(limit).Select(node => node is XAttribute attribute ? $"{attribute.Parent.Name}[{attribute.Parent.Attribute("name")?.Value}] {attribute}" : node.ToString())
				.Select(text => text.Length > 6000 ? text.Substring(0, 6000) + "... (cut)" : text));
		}

		#endregion

		#region Player

		static IEnumerator Teleport(JObject request, JObject response)
		{
			NeedServer();
			var player = LocalPlayer;
			Vector3 target;
			if (request["entity"] != null)
			{
				var entity = World.GetEntity((int)request["entity"]) ?? throw new CommandException($"There is no entity {request["entity"]}");
				target = entity.position + new Vector3(2, 0.5f, 0);
			}
			else target = Position(request) ?? throw new CommandException("x and z, or an entity are needed");
			if (player.IsDead()) throw new CommandException("The player is dead");

			// Without a height the game puts the player on the ground
			player.TeleportToPosition(new Vector3(target.x, float.IsNaN(target.y) ? -1 : target.y, target.z));
			yield return null;
			for (var end = Time.realtimeSinceStartup + 60; !player.Spawned || !(World.GetChunkFromWorldPos((int)player.position.x, (int)player.position.z) is Chunk);)
			{
				if (Time.realtimeSinceStartup > end) throw new CommandException("The area was not loaded within a minute");
				yield return null;
			}
			for (var i = 0; i < 10; i++) yield return null;
			response["position"] = Json(player.position);
		}

		static IEnumerator ReloadAssets(JObject request, JObject response)
		{
			var report = new JArray();
			response["report"] = report;
			var problems = new JArray();
			response["problems"] = problems;
			foreach (var bundle in request["bundles"] ?? new JArray())
			{
				var steps = AssetReloader.Reload((string)bundle["source"], (string)bundle["target"], report);
				while (true)
				{
					// One broken bundle does not stop the others
					try
					{
						if (!steps.MoveNext()) break;
					}
					catch (CommandException ex)
					{
						problems.Add(ex.Message);
						break;
					}
					yield return steps.Current;
				}
			}
			if (GameManager.IsDedicatedServer) yield break;
			var rebuild = false;
			foreach (var folder in request["icons"] ?? new JArray())
				try
				{
					rebuild |= IconReloader.Reload((string)folder, report);
				}
				catch (CommandException ex)
				{
					problems.Add(ex.Message);
				}
			if (rebuild && IsReady) XmlReloader.ReloadUi();
		}

		static IEnumerator LookAt(JObject request, JObject response)
		{
			var player = LocalPlayer;
			if (request["yaw"] != null || request["pitch"] != null)
				player.SetRotation(new Vector3((float?)request["pitch"] ?? 0, (float?)request["yaw"] ?? player.rotation.y, 0));
			else
			{
				Vector3 target;
				if (request["entity"] != null) target = (World.GetEntity((int)request["entity"]) ?? throw new CommandException("There is no such entity")).getHeadPosition();
				else target = WithHeight(Position(request) ?? throw new CommandException("A position, an entity, or yaw and pitch are needed"));
				var direction = target - player.getHeadPosition();
				player.SetRotation(new Vector3(Mathf.Atan2(direction.y, new Vector2(direction.x, direction.z).magnitude) * Mathf.Rad2Deg, Mathf.Atan2(direction.x, direction.z) * Mathf.Rad2Deg, 0));
			}
			for (var i = 0; i < 5; i++) yield return null;
			response["rotation"] = Json(player.rotation);
		}

		static IEnumerator MoveTo(JObject request, JObject response)
		{
			var player = LocalPlayer;
			var target = Position(request) ?? throw new CommandException("x and z are needed");
			if (AutoWalk.Target != null) throw new CommandException("The player is already walking");
			float Distance() => new Vector2(target.x - player.position.x, target.z - player.position.z).magnitude;

			var seconds = Mathf.Clamp((float?)request["timeout"] ?? 30, 1, 100);
			var start = player.position;
			var end = Time.time + seconds;
			AutoWalk.Run = (bool?)request["run"] ?? false;
			AutoWalk.Target = target;
			string result = null;
			try
			{
				var lastPosition = player.position;
				var lastCheck = Time.time;
				var jumps = 0;
				while (result == null)
				{
					yield return null;
					if (player == null || GameManager.Instance.World == null) throw new CommandException("The world was closed");
					if (player.IsDead()) result = "The player died";
					else if (Distance() < 1) result = "Arrived";
					else if (Time.time > end) result = "Timeout";
					else if (Time.time - lastCheck > 0.7f)
					{
						// Jumps over single blocks, there is no path finding
						var stuck = new Vector2(player.position.x - lastPosition.x, player.position.z - lastPosition.z).magnitude < 0.3f;
						AutoWalk.Jump = stuck;
						jumps = stuck ? jumps + 1 : 0;
						if (jumps > 6) result = "Stuck, something is in the way";
						lastPosition = player.position;
						lastCheck = Time.time;
					}
				}
			}
			finally
			{
				AutoWalk.Target = null;
				AutoWalk.Jump = false;
			}
			response["result"] = result;
			response["position"] = Json(player.position);
			response["walked"] = Math.Round(Vector3.Distance(start, player.position), 1);
			response["remaining"] = Math.Round(Distance(), 1);
		}

		static IEnumerator PressKey(JObject request, JObject response)
		{
			var actions = request["keys"].Values<string>().Select(name => KeyPresses.Find(LocalPlayer.playerInput, name)).ToList();
			var seconds = Mathf.Clamp(((float?)request["milliseconds"] ?? 100) / 1000, 0.02f, 60);
			KeyPresses.Press(actions, seconds);
			for (var end = Time.realtimeSinceStartup + seconds + 0.1f; Time.realtimeSinceStartup < end;) yield return null;
			response["openWindows"] = new JArray(OpenGroups(LocalPlayer.PlayerUI.xui).Select(group => group.Id));
		}

		#endregion

		#region World

		class Checkpoint
		{
			public World World;
			public Vector3 Position, Rotation;
			public float Health, Stamina, Food, Water;
			public ItemStack[] Toolbelt, Backpack;
			public ItemValue[] Equipment;
			public HashSet<string> Buffs;
			public ulong Time;
		}

		static Checkpoint checkpoint;
		static World changedWorld;
		static readonly List<int> spawned = new List<int>();
		static readonly Dictionary<Vector3i, (BlockValue Value, sbyte Density)> replaced = new Dictionary<Vector3i, (BlockValue, sbyte)>();

		static void ForgetOtherWorld()
		{
			if (changedWorld == World) return;
			changedWorld = World;
			spawned.Clear();
			replaced.Clear();
			checkpoint = null;
		}

		static string Similar(string name, IEnumerable<string> all)
		{
			var similar = all.Where(value => value != null && value.ContainsCaseInsensitive(name)).Take(15).ToList();
			return similar.Count > 0 ? ". Similar: " + string.Join(", ", similar) : "";
		}

		static void Spawn(JObject request, JObject response)
		{
			NeedServer();
			ForgetOtherWorld();
			var name = (string)request["name"];
			var count = Mathf.Clamp((int?)request["count"] ?? 1, 1, 50000);
			switch ((string)request["kind"])
			{
				case "entity":
					var id = EntityClass.FromString(name);
					if (!EntityClass.list.ContainsKey(id))
						throw new CommandException($"There is no entity class '{name}'" + Similar(name, EntityClass.list.Dict.Values.Select(entityClass => entityClass.entityClassName)));
					var player = FindPlayer();
					var center = Position(request) is { } given ? WithHeight(given)
						: WithHeight((player ?? throw new CommandException("x and z are needed")).position + Quaternion.Euler(0, player.rotation.y, 0) * Vector3.forward * 5 + new Vector3(0, float.NaN, 0));
					var ids = new JArray();
					for (var i = 0; i < Math.Min(count, 100); i++)
					{
						// In rows, so that they are not inside of each other
						var offset = new Vector3(i % 10 * 1.5f, 0, i / 10 * 1.5f);
						var entity = EntityFactory.CreateEntity(id, center + offset, new Vector3(0, (float?)request["rotation"] ?? 0, 0));
						entity.SetSpawnerSource(EnumSpawnerSource.StaticSpawner);
						World.SpawnEntityInWorld(entity);
						spawned.Add(entity.entityId);
						ids.Add(entity.entityId);
					}
					response["ids"] = ids;
					response["position"] = Json(center);
					break;
				case "item":
					var item = ItemClass.GetItem(name, true);
					if (item.type == ItemValue.None.type) throw new CommandException($"There is no item '{name}'" + Similar(name, ItemClass.list.Where(value => value != null).Select(value => value.GetItemName())));
					item = new ItemValue(item.type, true);
					if (item.HasQuality) item.Quality = (ushort)Mathf.Clamp((int?)request["quality"] ?? 1, 1, 6);
					var stack = new ItemStack(item, count);
					if (World.GetPrimaryPlayer() is { } local && Position(request) == null)
					{
						if (!local.PlayerUI.xui.PlayerInventory.AddItem(stack)) throw new CommandException($"The inventory is full, {stack.count} left");
						response["result"] = "Added to the inventory";
					}
					else
					{
						GameManager.Instance.ItemDropServer(stack, PositionOrPlayer(request), Vector3.zero);
						response["result"] = "Dropped";
					}
					break;
				case "block":
					var block = Block.GetBlockValue(name, true);
					if (block.isair && !name.EqualsCaseInsensitive("air")) throw new CommandException($"There is no block '{name}'" + Similar(name, Block.list.Where(value => value != null).Select(value => value.GetBlockName())));
					var position = World.worldToBlockPos(Position(request) is { } where ? WithHeight(where) : throw new CommandException("x and z are needed"));
					if (!(World.GetChunkFromWorldPos(position.x, position.z) is Chunk)) throw new CommandException("This area is not loaded, teleport there first");
					var before = World.GetBlock(position);
					if (before.ischild) throw new CommandException("There already is a part of a larger block: " + before.Block.GetBlockName());
					if (!replaced.ContainsKey(position)) replaced[position] = (before, World.GetDensity(position));
					block.rotation = (byte)((int?)request["rotation"] ?? 0);
					World.SetBlockRPC(new BlockValueRef(position), block, block.isair || !block.Block.shape.IsTerrain() ? MarchingCubes.DensityAir : MarchingCubes.DensityTerrain);
					response["position"] = new JArray(position.x, position.y, position.z);
					response["replaced"] = before.Block.GetBlockName();
					break;
				default:
					throw new CommandException("kind has to be 'entity', 'item' or 'block'");
			}
		}

		static void SaveCheckpoint(JObject request, JObject response)
		{
			NeedServer();
			ForgetOtherWorld();
			var player = LocalPlayer;
			checkpoint = new Checkpoint
			{
				World = World,
				Position = player.position,
				Rotation = player.rotation,
				Health = player.Stats.Health.Value,
				Stamina = player.Stats.Stamina.Value,
				Food = player.Stats.Food.Value,
				Water = player.Stats.Water.Value,
				Toolbelt = Toolbelt(player).Select(stack => stack.Clone()).ToArray(),
				Backpack = player.bag.itemGrid.CloneItems(),
				Equipment = Enumerable.Range(0, player.equipment.GetSlotCount()).Select(i => player.equipment.GetSlotItem(i)?.Clone()).ToArray(),
				Buffs = new HashSet<string>(player.Buffs.ActiveBuffs.Select(buff => buff.BuffName)),
				Time = World.GetWorldTime()
			};
			spawned.Clear();
			replaced.Clear();
			response["position"] = Json(player.position);
		}

		/// <summary>Answers the window that asks where to spawn, both for new and for dead players</summary>
		static IEnumerator ConfirmSpawn(SpawnMethod method, float seconds, Func<bool> done)
		{
			for (var end = Time.realtimeSinceStartup + seconds; Time.realtimeSinceStartup < end && !done();)
			{
				var ui = LocalPlayerUI.primaryUI;
				var playerUi = GameManager.Instance.World?.GetPrimaryPlayer()?.PlayerUI;
				foreach (var candidate in new[] { ui, playerUi })
					if (candidate != null && candidate.xui != null && XUiC_SpawnSelectionWindow.IsOpenInUI(candidate))
						XUiC_SpawnSelectionWindow.GetWindow(candidate).SpawnButtonPressed(method);
				yield return new WaitForSeconds(0.5f);
			}
		}

		static IEnumerator Reset(JObject request, JObject response)
		{
			NeedServer();
			ForgetOtherWorld();
			var removed = 0;
			foreach (var id in spawned)
				if (World.GetEntity(id) != null)
				{
					_ = World.RemoveEntity(id, EnumRemoveEntityReason.Despawned);
					removed++;
				}
			spawned.Clear();
			foreach (var pair in replaced) World.SetBlockRPC(new BlockValueRef(pair.Key), pair.Value.Value, pair.Value.Density);
			response["removedEntities"] = removed;
			response["restoredBlocks"] = replaced.Count;
			replaced.Clear();

			var saved = checkpoint;
			if (saved == null)
			{
				response["player"] = "There is no checkpoint, the player was not changed";
				yield break;
			}
			var player = LocalPlayer;
			if (player.IsDead() || !player.Spawned)
			{
				yield return ConfirmSpawn(SpawnMethod.NearDeath, 60, () => player == null || (!player.IsDead() && player.Spawned));
				if (player == null || player.IsDead() || !player.Spawned) throw new CommandException("Spawned things were removed, but the dead player did not respawn");
				response["respawned"] = true;
			}
			World.SetTime(saved.Time);
			foreach (var buff in player.Buffs.ActiveBuffs.Select(buff => buff.BuffName).Where(buff => !saved.Buffs.Contains(buff)).ToList()) player.Buffs.RemoveBuff(buff);
			player.inventory.SetSlots(saved.Toolbelt.Select(stack => stack.Clone()).ToArray());
			player.bag.SetSlots(saved.Backpack.Select(stack => stack.Clone()).ToArray(), false);
			for (var i = 0; i < saved.Equipment.Length; i++) player.equipment.SetSlotItem(i, saved.Equipment[i]?.Clone());
			var teleport = new JObject { ["x"] = saved.Position.x, ["y"] = saved.Position.y, ["z"] = saved.Position.z };
			yield return Teleport(teleport, response);
			player.SetRotation(saved.Rotation);
			player.Stats.Health.Value = saved.Health;
			player.Stats.Stamina.Value = saved.Stamina;
			player.Stats.Food.Value = saved.Food;
			player.Stats.Water.Value = saved.Water;
			response["player"] = "Restored";
		}

		static void OpenWorld(JObject request, JObject response)
		{
			if (GameManager.IsDedicatedServer) throw new CommandException("A dedicated server only has the world it was started with");
			if (!IsAtMainMenu) throw new CommandException(GameManager.Instance?.World != null ? "A world is already open, use close_world first" : "The game is not at the main menu yet");
			var world = (string)request["world"];
			var save = (string)request["save"];
			if (string.IsNullOrWhiteSpace(save) || save.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || save.Trim('.', ' ').Length == 0) throw new CommandException("The name of the save is not valid");
			var location = PathAbstractions.WorldsSearchPaths.GetLocation(world);
			if (location.Type == PathAbstractions.EAbstractedLocationType.None)
				throw new CommandException($"There is no world '{world}'. Possible: {string.Join(", ", PathAbstractions.WorldsSearchPaths.GetAvailablePathsList().Select(path => path.Name).Distinct())}");

			GamePrefs.Set(EnumGamePrefs.GameWorld, world);
			GamePrefs.Set(EnumGamePrefs.GameName, save);
			GamePrefs.Set(EnumGamePrefs.GameWorldLocationType, (int)location.Type);
			GamePrefs.Set(EnumGamePrefs.GameSaveStorageType, (int)UserDataStorageType.DeviceLocal);
			var options = GameIO.GetSaveGameDir() + "/gameOptions.sdf";
			var exists = SdFile.Exists(options);
			if (exists) GamePrefs.Instance.Load(options);
			else
			{
				var creative = (bool?)request["creative"] ?? false;
				var mode = creative ? (GameMode)new GameModeCreative() : new GameModeSurvival();
				mode.ResetGamePrefs();
				GamePrefs.Set(EnumGamePrefs.GameMode, mode.GetTypeName());
				// The menu writes this file for new games, without it the game would use other options the next time
				_ = Directory.CreateDirectory(Path.GetDirectoryName(options));
				GamePrefs.Instance.Save(options, mode.GetSupportedGamePrefsInfo().Select(info => info.GamePref)
					.Concat(new[] { EnumGamePrefs.GameMode, EnumGamePrefs.SandboxCode, EnumGamePrefs.SandboxPreset }).Distinct().ToList());
			}
			// Loading the options also sets these
			GamePrefs.Set(EnumGamePrefs.GameWorld, world);
			GamePrefs.Set(EnumGamePrefs.GameName, save);
			GamePrefs.Set(EnumGamePrefs.ServerEnabled, false);
			var error = SingletonMonoBehaviour<ConnectionManager>.Instance.StartServers("", true);
			if (error != NetworkConnectionError.NoError) throw new CommandException("Could not be started: " + error);
			response["existing"] = exists;
			// New characters are asked before they spawn
			_ = ThreadManager.StartCoroutine(ConfirmSpawn(SpawnMethod.Invalid, 600, () => IsReady || IsAtMainMenu && !SingletonMonoBehaviour<ConnectionManager>.Instance.IsServer));
		}

		static IEnumerator CloseWorld(JObject request, JObject response)
		{
			if (GameManager.IsDedicatedServer) throw new CommandException("Not possible on a dedicated server, use stop_game");
			_ = World;
			GameManager.Instance.Disconnect();
			for (var end = Time.realtimeSinceStartup + 90; !IsAtMainMenu;)
			{
				if (Time.realtimeSinceStartup > end) throw new CommandException("The main menu did not appear");
				yield return null;
			}
			yield return new WaitForSeconds(1);
		}

		static IEnumerator Quit(JObject request, JObject response)
		{
			IEnumerator QuitSoon()
			{
				yield return new WaitForSeconds(0.5f);
				// This also saves the world
				Application.Quit();
			}
			_ = ThreadManager.StartCoroutine(QuitSoon());
			yield break;
		}

		#endregion

		#region General

		sealed class LogCapture : IDisposable
		{
			readonly Action<LogType, string> add;

			public LogCapture(Action<LogType, string> add)
			{
				this.add = add;
				Log.LogCallbacksExtendedData += OnLog;
			}

			void OnLog(string formatted, string plain, string trace, LogType type, DateTime time, long uptime, in LoggerData data)
			{
				if (ThreadManager.IsMainThread()) add(type, plain);
			}

			public void Dispose() => Log.LogCallbacksExtendedData -= OnLog;
		}

		static void RunConsoleCommand(JObject request, JObject response)
		{
			var logged = new JArray();
			List<string> output;
			using (new LogCapture((type, message) => logged.Add(type == LogType.Log ? message : $"{type}: {message}")))
				output = SingletonMonoBehaviour<SdtdConsole>.Instance.ExecuteSync((string)request["text"], null)?.ToList() ?? new List<string>();
			response["output"] = new JArray(output);
			response["log"] = new JArray(logged.Where(line => !((string)line).StartsWith("Executing command")));
		}

		static IEnumerator RunCode(JObject request, JObject response)
		{
			var output = new JArray();
			response["output"] = output;
			using (new LogCapture((type, message) => output.Add(type == LogType.Log ? message : $"{type}: {message}")))
			{
				var assembly = Assembly.Load(Convert.FromBase64String((string)request["assembly"]));
				var method = assembly.GetType("DevReloadSnippet").GetMethod("Run", BindingFlags.Public | BindingFlags.Static);
				object result = null;
				string error = null;
				try
				{
					result = method.Invoke(null, null);
				}
				catch (TargetInvocationException ex)
				{
					error = ex.InnerException.ToString();
				}
				if (error == null && result is IEnumerator steps && method.ReturnType == typeof(IEnumerator))
				{
					result = null;
					while (error == null)
					{
						object current = null;
						try
						{
							if (!steps.MoveNext()) break;
							current = steps.Current;
						}
						catch (Exception ex)
						{
							error = ex.ToString();
						}
						if (current == null || current is YieldInstruction || current is IEnumerator) yield return current;
						else output.Add(Describer.Describe(current));
					}
				}
				response["error_text"] = error;
				if (method.ReturnType != typeof(IEnumerator)) response["result"] = Describer.Describe(result, Mathf.Clamp((int?)request["depth"] ?? 2, 0, 5));
			}
		}

		static IEnumerator Screenshot(JObject request, JObject response)
		{
			if (GameManager.IsDedicatedServer) throw new CommandException("A dedicated server has no screen");
			var width = Mathf.Min(Screen.width, Mathf.Clamp((int?)request["width"] ?? 1280, 160, 3840));
			var height = Mathf.RoundToInt((float)Screen.height * width / Screen.width);
			var path = Path.Combine(Path.GetTempPath(), "DevReload-" + Guid.NewGuid().ToString("N"));
			yield return GameUtils.TakeScreenshotEnum(GameUtils.EScreenshotMode.File, path, 0, false, width == Screen.width ? 0 : width, width == Screen.width ? 0 : height);
			try
			{
				response["jpg"] = Convert.ToBase64String(File.ReadAllBytes(path + ".jpg"));
			}
			finally
			{
				File.Delete(path + ".jpg");
			}
		}

		#endregion

		#region UI

		static IEnumerable<XUiWindowGroup> OpenGroups(XUi xui) => xui.WindowGroups.Where(group => group.isShowing);

		static XUi CurrentUi() => GameManager.IsDedicatedServer ? throw new CommandException("A dedicated server has no UI")
			: GameManager.Instance.World?.GetPrimaryPlayer()?.PlayerUI?.xui ?? LocalPlayerUI.primaryUI.xui;

		static string Text(XUiController controller) =>
			controller is XUiC_TextInput input ? input.Text : controller.ViewComponent is XUiV_Label label ? label.Text : null;

		static void ListElements(XUiController controller, string path, string filter, List<string> lines)
		{
			var view = controller.ViewComponent;
			if (view != null && !view.IsVisible) return;
			if (view != null) path = path.Length == 0 ? view.ID : path + "/" + view.ID;
			var text = Text(controller);
			var pressable = view != null && (view.EventOnPress || controller is XUiC_TextInput);
			if (view != null && (pressable || !string.IsNullOrEmpty(text)))
			{
				var line = path + (controller.GetType() == typeof(XUiController) ? "" : $" <{controller.GetType().Name}>")
					+ (string.IsNullOrEmpty(text) ? "" : $" \"{(text.Length > 150 ? text.Substring(0, 150) + "..." : text)}\"")
					+ (pressable ? view.Enabled ? " [press]" : " [disabled]" : "");
				if (string.IsNullOrEmpty(filter) || line.ContainsCaseInsensitive(filter)) lines.Add(line);
			}
			foreach (var child in controller.Children) ListElements(child, path, filter, lines);
		}

		static IEnumerable<(XUiController Controller, string Path)> Elements(XUiController controller, string path)
		{
			var view = controller.ViewComponent;
			if (view != null && !view.IsVisible) yield break;
			if (view != null)
			{
				path = path.Length == 0 ? view.ID : path + "/" + view.ID;
				yield return (controller, path);
			}
			foreach (var child in controller.Children)
				foreach (var element in Elements(child, path)) yield return element;
		}

		static XUiController FindElement(XUi xui, JObject request)
		{
			var wanted = (string)request["element"] ?? throw new CommandException("element is needed");
			var group = (string)request["window"];
			var all = OpenGroups(xui).Where(open => group == null || open.Id.EqualsCaseInsensitive(group)).SelectMany(open => Elements(open.Controller, "")).ToList();
			var found = all.Where(element => element.Path.EqualsCaseInsensitive(wanted) || element.Path.EndsWith("/" + wanted, StringComparison.OrdinalIgnoreCase)).ToList();
			var index = (int?)request["index"];
			if (found.Count == 0) throw new CommandException($"No visible element '{wanted}'. Use the action 'list'");
			if (found.Count > 1 && index == null)
				throw new CommandException($"{found.Count} elements match, use a longer path or index (from 0): {string.Join(", ", found.Take(20).Select(element => element.Path))}");
			return index is { } i && (i < 0 || i >= found.Count) ? throw new CommandException($"index has to be below {found.Count}") : found[index ?? 0].Controller;
		}

		static IEnumerator Ui(JObject request, JObject response)
		{
			var xui = CurrentUi();
			var window = (string)request["window"];
			XUiWindowGroup Group() => xui.WindowGroups.FirstOrDefault(group => group.Id.EqualsCaseInsensitive(window))
				?? throw new CommandException($"There is no window group '{window}'" + Similar(window ?? "", xui.WindowGroups.Select(group => group.Id)));
			switch ((string)request["action"])
			{
				case "list":
					break;
				case "open":
					xui.playerUI.windowManager.Open(Group(), true);
					break;
				case "close":
					xui.playerUI.windowManager.Close(Group());
					break;
				case "press":
					var pressed = FindElement(xui, request);
					if (pressed.WindowGroup.Controller.GetChildByType<XUiC_EulaWindow>() != null || pressed.GetParentByType<XUiC_EulaWindow>() != null)
						throw new CommandException("The license agreement has to be read and answered by the user. Local worlds can be opened without it");
					if (!pressed.ViewComponent.Enabled) throw new CommandException("This element is disabled");
					pressed.Pressed((bool?)request["right"] == true ? -2 : -1);
					break;
				case "set_text":
					var element = FindElement(xui, request);
					var input = element as XUiC_TextInput ?? element.GetChildByType<XUiC_TextInput>() ?? element.GetParentByType<XUiC_TextInput>() ?? throw new CommandException("This is not a text input");
					input.Text = (string)request["text"] ?? "";
					break;
				case "reload":
					if (GameManager.Instance.World != null && xui.playerUI.isPrimaryUI) throw new CommandException("The player is not in the world yet");
					if (window != null && !XUi.ReloadWindow(xui.playerUI, Group().Id)) throw new CommandException("The window group could not be loaded, see the log");
					if (window == null) XmlReloader.ReloadUi();
					xui = CurrentUi();
					break;
				default:
					throw new CommandException("action has to be list, open, close, press, set_text or reload");
			}
			for (var i = 0; i < 3; i++) yield return null;
			if (xui == null) xui = CurrentUi();
			response["openWindows"] = new JArray(OpenGroups(xui).Select(group => group.Id));
			if ((string)request["action"] != "list") yield break;
			if (window != null && !Group().isShowing) throw new CommandException($"'{window}' is not open. Open: {string.Join(", ", OpenGroups(xui).Select(group => group.Id))}");
			var lines = new List<string>();
			foreach (var group in OpenGroups(xui).Where(group => window == null || group.Id.EqualsCaseInsensitive(window))) ListElements(group.Controller, "", (string)request["contains"], lines);
			response["count"] = lines.Count;
			response["elements"] = new JArray(lines.Take(200));
		}

		#endregion
	}
}
