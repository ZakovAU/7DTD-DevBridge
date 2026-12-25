using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Animations.Rigging;

namespace SevenDaysDevReload
{
	/// <summary>Switches animations of what already exists, such as the first person arms, to the clips and controllers of a new bundle.
	/// Clips move bones by name, so this doesn't need new models</summary>
	static class AnimationReloader
	{
		/// <summary>Assigning a controller resets the animator</summary>
		sealed class SavedState
		{
			readonly Animator animator;
			readonly bool active;
			readonly RigBuilder rig;
			readonly List<(string name, AnimatorControllerParameterType type, float value)> parameters = new List<(string, AnimatorControllerParameterType, float)>();
			readonly List<(string name, float weight, int state, float time)> layers = new List<(string, float, int, float)>();

			public SavedState(Animator animator)
			{
				this.animator = animator;
				active = animator.isActiveAndEnabled && animator.isInitialized;
				if (!active) return;
				foreach (var parameter in animator.parameters)
				{
					if (animator.IsParameterControlledByCurve(parameter.nameHash)) continue;
					var value = parameter.type switch
					{
						AnimatorControllerParameterType.Float => animator.GetFloat(parameter.nameHash),
						AnimatorControllerParameterType.Int => animator.GetInteger(parameter.nameHash),
						_ => animator.GetBool(parameter.nameHash) ? 1 : 0
					};
					parameters.Add((parameter.name, parameter.type, value));
				}
				for (var i = 0; i < animator.layerCount; i++)
				{
					var state = animator.GetCurrentAnimatorStateInfo(i);
					layers.Add((animator.GetLayerName(i), animator.GetLayerWeight(i), state.fullPathHash, state.normalizedTime));
				}
				// Its constraints are bound to the animator and have to be released first
				var builder = animator.GetComponent<RigBuilder>();
				if (builder == null || !builder.graph.IsValid()) return;
				rig = builder;
				rig.Clear();
				animator.UnbindAllStreamHandles();
			}

			public void Restore()
			{
				if (!active) return;
				var known = animator.parameters.ToDictionary(parameter => parameter.name, parameter => parameter.type);
				foreach (var (name, type, value) in parameters)
				{
					if (!known.TryGetValue(name, out var current) || current != type) continue;
					if (type == AnimatorControllerParameterType.Float) animator.SetFloat(name, value);
					else if (type == AnimatorControllerParameterType.Int) animator.SetInteger(name, (int)value);
					else if (type == AnimatorControllerParameterType.Bool) animator.SetBool(name, value != 0);
					else if (value != 0) animator.SetTrigger(name);
				}
				for (var i = 0; i < layers.Count && i < animator.layerCount; i++)
				{
					var (name, weight, state, time) = layers[i];
					if (animator.GetLayerName(i) != name) continue;
					animator.SetLayerWeight(i, weight);
					if (animator.HasState(i, state)) animator.Play(state, i, time);
				}
				if (rig != null) _ = rig.Build();
				animator.Update(0);
			}
		}

		public static void Replace(Dictionary<Object, Object> map, JArray report)
		{
			var clips = map.Keys.Count(key => key is AnimationClip);
			var controllers = map.Keys.Count(key => key is RuntimeAnimatorController);
			if (clips + controllers == 0) return;

			T New<T>(T old) where T : Object => old != null && map.TryGetValue(old, out var current) ? (T)current : null;

			// Mods usually change animations of the game with these
			var overrides = Resources.FindObjectsOfTypeAll<AnimatorOverrideController>()
				.Where(controller => !map.ContainsKey(controller))
				.Select(controller =>
				{
					var pairs = new List<KeyValuePair<AnimationClip, AnimationClip>>(controller.overridesCount);
					controller.GetOverrides(pairs);
					return (controller, pairs);
				})
				.Where(item => New(item.controller.runtimeAnimatorController) != null || item.pairs.Any(pair => New(pair.Value) != null))
				.ToList();
			var changed = new HashSet<RuntimeAnimatorController>(overrides.Select(item => (RuntimeAnimatorController)item.controller));

			var animators = Resources.FindObjectsOfTypeAll<Animator>()
				.Where(animator => animator.gameObject.scene.IsValid() && animator.runtimeAnimatorController is { } controller && controller != null && (map.ContainsKey(controller) || changed.Contains(controller)))
				.Select(animator => (animator, state: new SavedState(animator)))
				.ToList();
			foreach (var (controller, pairs) in overrides)
			{
				if (New(controller.runtimeAnimatorController) is { } newBase) controller.runtimeAnimatorController = newBase;
				var originals = controller.animationClips.Length == 0 ? new List<KeyValuePair<AnimationClip, AnimationClip>>() : new List<KeyValuePair<AnimationClip, AnimationClip>>(controller.overridesCount);
				controller.GetOverrides(originals);
				var values = pairs.Where(pair => pair.Key != null && pair.Value != null).GroupBy(pair => pair.Key.name).ToDictionary(group => group.Key, group => New(group.First().Value) ?? group.First().Value);
				controller.ApplyOverrides(originals.Where(pair => pair.Key != null && values.ContainsKey(pair.Key.name)).Select(pair => new KeyValuePair<AnimationClip, AnimationClip>(pair.Key, values[pair.Key.name])).ToList());
			}
			foreach (var (animator, state) in animators)
			{
				if (New(animator.runtimeAnimatorController) is { } controller) animator.runtimeAnimatorController = controller;
				state.Restore();
			}

			var legacy = 0;
			foreach (var animation in Resources.FindObjectsOfTypeAll<Animation>())
			{
				if (!animation.gameObject.scene.IsValid()) continue;
				var states = animation.Cast<AnimationState>().Where(state => New(state.clip) != null)
					.Select(state => (state.name, clip: New(state.clip), state.enabled, state.time, state.speed, state.weight, state.layer, state.wrapMode)).ToList();
				if (states.Count == 0) continue;
				legacy++;
				if (New(animation.clip) is { } main) animation.clip = main;
				foreach (var old in states)
				{
					animation.RemoveClip(old.name);
					animation.AddClip(old.clip, old.name);
					var state = animation[old.name];
					(state.speed, state.layer, state.wrapMode, state.time, state.weight, state.enabled) = (old.speed, old.layer, old.wrapMode, old.time, old.weight, old.enabled);
				}
			}

			var names = animators.Select(item => item.animator.name).Distinct().Select(name => name == "baseRigFP" ? "baseRigFP (first person arms)" : name).ToList();
			report.Add($"  {clips} animation clips, {controllers} controllers: {animators.Count + legacy} animated objects were switched and continue where they were" + (names.Count > 0 ? ": " + string.Join(", ", names.Take(10)) : ""));
		}

		/// <summary>Creates held items and worn equipment again whose XML refers to the bundle. Their models are only loaded when they are created</summary>
		public static void RebuildEquipment(System.Func<string, bool> isInBundle, JArray report)
		{
			bool Uses(ItemValue item)
			{
				if (item?.ItemClass == null) return false;
				if (item.ItemClass.Properties.Values.Values.Any(value => value != null && value.Contains("?") && isInBundle(value))) return true;
				return item.HasMods() && Enumerable.Range(0, item.ModificationCount).Any(i => Uses(item.GetModification(i)));
			}

			var rebuilt = new List<string>();
			foreach (var entity in GameManager.Instance.World?.Entities.list.OfType<EntityAlive>().ToList() ?? new List<EntityAlive>())
			{
				if (entity.emodel is EModelSDCS model && entity.equipment != null && Enumerable.Range(0, entity.equipment.GetSlotCount()).Any(slot => Uses(entity.equipment.GetSlotItem(slot))))
				{
					model.UpdateEquipment();
					rebuilt.Add($"equipment of {entity.entityId}");
				}
				var hand = entity.Hand;
				if (hand?.slotDatas == null) continue;
				foreach (var slot in hand.slotDatas.Append(hand.bareHandData))
				{
					if (slot.item == null || !Uses(slot.itemValue)) continue;
					// The game creates it again when it is held the next time
					if (hand.equipped == slot)
					{
						hand.Unequip();
						rebuilt.Add($"{slot.item.GetItemName()} in the hand of {entity.entityId}");
					}
					if (hand.holstering == slot) hand.holstering = null;
					slot.Teardown();
				}
				hand.Reconcile();
			}
			if (rebuilt.Count > 0) report.Add("  Created again: " + string.Join(", ", rebuilt.Take(20)));
		}
	}
}
