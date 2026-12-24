using HarmonyLib;
using InControl;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEngine;

namespace SevenDaysDevReload
{
	/// <summary>The game opens its console for every exception, which blocks the controls and covers screenshots. Not useful for agents, they have recent_errors</summary>
	[HarmonyPatch(typeof(GUIWindowConsole), nameof(GUIWindowConsole.openConsole))]
	internal static class ConsolePopup
	{
		static bool suppressed;

		public static void Suppress()
		{
			if (suppressed || GameManager.IsDedicatedServer) return;
			suppressed = true;
			if (LocalPlayerUI.primaryUI != null && GUIWindowConsole.IsOpen()) GUIWindowConsole.Close();
		}

		static bool Prefix() => !suppressed;
	}

	/// <summary>Walks the local player in a straight line</summary>
	[HarmonyPatch(typeof(EntityPlayerLocal), nameof(EntityPlayerLocal.MoveByInput))]
	internal static class AutoWalk
	{
		public static Vector3? Target;
		public static bool Run, Jump;

		static void Prefix(EntityPlayerLocal __instance)
		{
			if (Target == null) return;
			var direction = Target.Value - __instance.position;
			__instance.SetRotation(new Vector3(0, Mathf.Atan2(direction.x, direction.z) * Mathf.Rad2Deg, 0));
			__instance.movementInput.Clear();
			__instance.movementInput.moveForward = 1;
			__instance.movementInput.running = Run;
			__instance.movementInput.jump = Jump;
		}
	}

	/// <summary>Makes key bindings of the game act as if they were pressed, independent of which keys are assigned</summary>
	[HarmonyPatch(typeof(OneAxisInputControl), nameof(OneAxisInputControl.Commit))]
	internal static class KeyPresses
	{
		static readonly Dictionary<OneAxisInputControl, float> until = new Dictionary<OneAxisInputControl, float>();

		static void Prefix(OneAxisInputControl __instance)
		{
			if (until.Count == 0 || !until.TryGetValue(__instance, out var end)) return;
			if (Time.realtimeSinceStartup > end) _ = until.Remove(__instance);
			else _ = __instance.UpdateWithValue(1, InputManager.CurrentTick, Time.unscaledDeltaTime);
		}

		public static void Press(IEnumerable<PlayerAction> actions, float seconds)
		{
			foreach (var action in actions) until[action] = Time.realtimeSinceStartup + seconds;
		}

		public static bool AnyPressed => until.Count > 0;

		static Dictionary<string, PlayerActionsBase> Sets(PlayerActionsLocal local) => new Dictionary<string, PlayerActionsBase>(StringComparer.OrdinalIgnoreCase)
		{
			[""] = local, ["Permanent."] = local.PermanentActions, ["GUI."] = local.GUIActions, ["Vehicle."] = local.VehicleActions
		};

		static IEnumerable<FieldInfo> Fields(object set) => set.GetType().GetFields().Where(field => field.FieldType == typeof(PlayerAction) && field.GetValue(set) != null);

		public static IEnumerable<string> Names(PlayerActionsLocal local) =>
			Sets(local).SelectMany(set => Fields(set.Value).Select(field => set.Key + field.Name));

		public static PlayerAction Find(PlayerActionsLocal local, string name)
		{
			foreach (var set in Sets(local))
				foreach (var field in Fields(set.Value))
					if ((set.Key + field.Name).EqualsCaseInsensitive(name)) return (PlayerAction)field.GetValue(set.Value);
			throw new CommandException($"There is no key binding '{name}'. Possible: {string.Join(", ", Names(local))}");
		}
	}
}
