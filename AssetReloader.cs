using HarmonyLib;
using Newtonsoft.Json.Linq;
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using UnityEngine;
using Object = UnityEngine.Object;

namespace SevenDaysDevReload
{
	/// <summary>
	/// Replaces an asset bundle while the game is running. Shaders, textures and meshes are switched for everything that is already loaded.
	/// Prefabs are used for what is spawned or placed afterwards, for example entities.
	/// </summary>
	internal static class AssetReloader
	{
		/// <summary>Bundles that mods load on their own are not known to the game</summary>
		static readonly Dictionary<string, AssetBundle> loadedByPath = new Dictionary<string, AssetBundle>(StringComparer.OrdinalIgnoreCase);

		[HarmonyPatch]
		static class LoadFromFile
		{
			static IEnumerable<MethodBase> TargetMethods() => typeof(AssetBundle).GetMethods(BindingFlags.Public | BindingFlags.Static).Where(method => method.Name == nameof(AssetBundle.LoadFromFile));

			static void Postfix(string path, AssetBundle __result)
			{
				if (__result != null) loadedByPath[Normalize(path)] = __result;
			}
		}

		static string Normalize(string path)
		{
			try { return Path.GetFullPath(path); }
			catch (Exception) { return path; }
		}

		static AssetBundle Find(string path)
		{
			foreach (var reference in AssetBundleManager.Instance.dictAssetBundleRefs.Values)
				if (reference.assetBundle != null && Normalize(reference.url).EqualsCaseInsensitive(path)) return reference.assetBundle;
			if (loadedByPath.TryGetValue(path, out var known) && known != null) return known;
			// Loaded from memory, or before this mod was active
			var used = new HashSet<AssetBundle>(AssetBundleManager.Instance.dictAssetBundleRefs.Values.Select(reference => reference.assetBundle).Concat(loadedByPath.Values).Where(bundle => bundle != null));
			var names = new[] { Path.GetFileName(path), Path.GetFileNameWithoutExtension(path) };
			var matches = AssetBundle.GetAllLoadedAssetBundles().Where(bundle => !used.Contains(bundle) && names.Any(name => Path.GetFileName(bundle.name).EqualsCaseInsensitive(name))).ToList();
			return matches.Count == 1 ? matches[0] : null;
		}

		/// <summary>Installs the new file and replaces the loaded bundle</summary>
		public static IEnumerator Reload(string source, string target, JArray report)
		{
			target = Normalize(target);
			var name = Path.GetFileName(target);
			var old = Find(target);
			if (old == null)
			{
				_ = Directory.CreateDirectory(Path.GetDirectoryName(target));
				try { File.Copy(source, target, true); }
				catch (IOException ex) { throw new CommandException($"{name} could not be replaced, and the bundle that uses it was not found: {ex.Message}"); }
				report.Add($"{name}: copied. It is not loaded yet, the new file is used from now on");
				yield break;
			}
			if (old.isStreamedSceneAssetBundle) throw new CommandException($"{name} contains scenes, they can't be replaced while the game is running");

			var before = Load(old);
			// The file is in use until the bundle is unloaded. Everything that was loaded from it stays
			old.Unload(false);
			var backup = Path.Combine(Application.temporaryCachePath, "devreload-" + Guid.NewGuid().ToString("N"));
			_ = Directory.CreateDirectory(Path.GetDirectoryName(backup));
			AssetBundle current = null;
			string problem = null;
			try
			{
				File.Copy(target, backup, true);
				File.Copy(source, target, true);
				current = AssetBundle.LoadFromFile(target);
				if (current == null) problem = "Unity can't load the new file. It has to be built with the Unity version of the game (" + Application.unityVersion + ") for Windows";
				else if (current.isStreamedSceneAssetBundle) problem = "The new file contains scenes";
			}
			catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
			{
				problem = ex.Message;
			}
			if (problem != null)
			{
				if (current != null) current.Unload(true);
				if (File.Exists(backup)) File.Copy(backup, target, true);
				current = AssetBundle.LoadFromFile(target);
			}
			if (File.Exists(backup)) File.Delete(backup);

			foreach (var reference in AssetBundleManager.Instance.dictAssetBundleRefs.Values)
				if (ReferenceEquals(reference.assetBundle, old)) reference.assetBundle = current;
			loadedByPath[target] = current;
			if (current == null) throw new CommandException($"{name}: {problem}. The previous file could not be loaded again either, restart the game");

			var map = new Dictionary<Object, Object>();
			var after = Load(current);
			foreach (var pair in before)
				if (after.TryGetValue(pair.Key, out var replacement)) AddPair(map, pair.Value, replacement);
			// Assets that were moved in the Unity project
			var shaders = after.Values.OfType<Shader>().GroupBy(shader => shader.name).ToDictionary(group => group.Key, group => group.First());
			foreach (var shader in before.Values.OfType<Shader>())
				if (!map.ContainsKey(shader) && shaders.TryGetValue(shader.name, out var replacement)) AddPair(map, shader, replacement);

			var materials = ReplaceInMaterials(map);
			ReplaceMeshes(map);
			ReplacePrefabs(map, target);
			var fields = new FieldReplacer(map, old, current).Run();
			var animations = new JArray();
			AnimationReloader.Replace(map, animations);
			AnimationReloader.RebuildEquipment(asset => IsIn(asset, target), animations);
			if (problem != null) throw new CommandException($"{name}: {problem}. The previous bundle is active again");

			var unsupported = after.Values.OfType<Shader>().Where(shader => !shader.isSupported).Select(shader => shader.name).ToList();
			if (unsupported.Count > 0) report.Add("Warning: These shaders have errors or don't support this graphics card: " + string.Join(", ", unsupported));
			report.Add($"{name}: replaced. {map.Keys.Count(key => key is Shader)} shaders, {map.Keys.Count(key => key is Texture)} textures, {map.Keys.Count(key => key is Mesh)} meshes; {materials} materials in use and {fields} references in mods were switched");
			foreach (var line in animations) report.Add(line);
			var removed = before.Keys.Where(key => !after.ContainsKey(key)).ToList();
			if (removed.Count > 0) report.Add("  No longer in the bundle: " + string.Join(", ", removed.Take(10)));
			var prefabs = before.Values.OfType<GameObject>().Count();
			if (prefabs > 0) report.Add($"  {prefabs} prefabs: used for everything that is spawned or placed from now on");
			var classes = EntityClass.list.Dict.Values.Where(entityClass => new[] { entityClass.prefabPath, entityClass.meshPath }.Any(asset => IsIn(asset, target))).ToList();
			if (classes.Count > 0)
			{
				report.Add("  Entity classes with this bundle: " + string.Join(", ", classes.Select(entityClass => entityClass.entityClassName).Take(20)));
				foreach (var entityClass in classes)
					foreach (var asset in new[] { entityClass.prefabPath, entityClass.meshPath })
						if (IsIn(asset, target) && DataLoader.LoadAsset<GameObject>(asset) == null) report.Add($"Warning: {entityClass.entityClassName} can't be spawned, there is no '{asset}' in the new bundle");
				var spawned = GameManager.Instance.World?.Entities.list.Where(entity => classes.Contains(entity.EntityClass)).Select(entity => entity.entityId).ToList();
				if (spawned?.Count > 0) report.Add("  Already spawned with the old prefab, spawn them again to see the new one: " + string.Join(", ", spawned.Take(20)));
			}
			if (before.Values.Any(asset => asset is Material)) report.Add("  Materials in use keep their values (colors, numbers), only their shader and textures were switched");

			before = after = null;
			map = null;
			// Otherwise Shader.Find could return the old one
			yield return Resources.UnloadUnusedAssets();
		}

		static Dictionary<string, Object> Load(AssetBundle bundle)
		{
			var result = new Dictionary<string, Object>();
			foreach (var path in bundle.GetAllAssetNames())
				foreach (var asset in bundle.LoadAssetWithSubAssets(path))
					if (asset != null) result[$"{path} {asset.GetType().Name} {asset.name}"] = asset;
			return result;
		}

		/// <summary>Also finds what is only in the bundle because a material or prefab needs it</summary>
		static void AddPair(Dictionary<Object, Object> map, Object old, Object current)
		{
			if (old == null || current == null || old == current || old.GetType() != current.GetType() || map.ContainsKey(old)) return;
			map[old] = current;
			void AddSameName(Object a, Object b)
			{
				if (a != null && b != null && a.name == b.name) AddPair(map, a, b);
			}
			if (old is Material oldMaterial)
			{
				var currentMaterial = (Material)current;
				AddSameName(oldMaterial.shader, currentMaterial.shader);
				foreach (var property in oldMaterial.GetTexturePropertyNames())
					if (currentMaterial.HasProperty(property)) AddSameName(oldMaterial.GetTexture(property), currentMaterial.GetTexture(property));
			}
			else if (old is GameObject oldObject)
			{
				var currentObject = (GameObject)current;
				void AddAll(Func<GameObject, IEnumerable<Object>> get)
				{
					var others = get(currentObject).Where(item => item != null).GroupBy(item => item.name).ToDictionary(group => group.Key, group => group.First());
					foreach (var item in get(oldObject))
						if (item != null && others.TryGetValue(item.name, out var other)) AddPair(map, item, other);
				}
				AddAll(root => root.GetComponentsInChildren<Renderer>(true).SelectMany(renderer => renderer.sharedMaterials));
				AddAll(root => root.GetComponentsInChildren<MeshFilter>(true).Select(filter => filter.sharedMesh));
				AddAll(root => root.GetComponentsInChildren<SkinnedMeshRenderer>(true).Select(renderer => renderer.sharedMesh));
				AddAll(root => root.GetComponentsInChildren<Animator>(true).Select(animator => animator.runtimeAnimatorController));
				AddAll(root => root.GetComponentsInChildren<Animation>(true).SelectMany(animation => animation.Cast<AnimationState>().Select(state => state.clip)));
			}
			else if (old is RuntimeAnimatorController oldController)
			{
				var clips = ((RuntimeAnimatorController)current).animationClips.Where(clip => clip != null).GroupBy(clip => clip.name).ToDictionary(group => group.Key, group => group.First());
				foreach (var clip in oldController.animationClips)
					if (clip != null && clips.TryGetValue(clip.name, out var other)) AddPair(map, clip, other);
			}
		}

		static int ReplaceInMaterials(Dictionary<Object, Object> map)
		{
			var count = 0;
			var hasTextures = map.Keys.Any(key => key is Texture);
			foreach (var material in Resources.FindObjectsOfTypeAll<Material>())
			{
				var changed = false;
				if (material.shader != null && map.TryGetValue(material.shader, out var shader))
				{
					var keywords = material.shaderKeywords;
					// -1 is the default of the shader, which can be different in the new one
					var queue = material.renderQueue == material.shader.renderQueue ? -1 : material.renderQueue;
					material.shader = (Shader)shader;
					material.shaderKeywords = keywords;
					material.renderQueue = queue;
					changed = true;
				}
				if (hasTextures)
					foreach (var property in material.GetTexturePropertyNames())
						if (material.GetTexture(property) is Texture texture && texture != null && map.TryGetValue(texture, out var replacement))
						{
							material.SetTexture(property, (Texture)replacement);
							changed = true;
						}
				if (changed) count++;
			}
			return count;
		}

		/// <summary>Not for skinned meshes and entities: a new mesh does not fit to the bones and colliders of the old prefab</summary>
		static void ReplaceMeshes(Dictionary<Object, Object> map)
		{
			if (!map.Keys.Any(key => key is Mesh)) return;
			foreach (var filter in Resources.FindObjectsOfTypeAll<MeshFilter>())
				if (filter.sharedMesh != null && map.TryGetValue(filter.sharedMesh, out var mesh) && filter.GetComponentInParent<Entity>() == null) filter.sharedMesh = (Mesh)mesh;
		}

		static bool IsIn(string asset, string bundle)
		{
			if (string.IsNullOrEmpty(asset)) return false;
			var identifier = DataLoader.ParseDataPathIdentifier(asset);
			return identifier.IsBundle && Normalize(identifier.BundlePath).EqualsCaseInsensitive(bundle);
		}

		/// <summary>Entities load their prefab each time they are spawned, but the game keeps these</summary>
		static void ReplacePrefabs(Dictionary<Object, Object> map, string target)
		{
			Transform New(Transform old) => old != null && map.TryGetValue(old.gameObject, out var prefab) ? ((GameObject)prefab).transform : null;

			foreach (var id in ParticleEffect.loadedTs.Keys.ToList())
				if (New(ParticleEffect.loadedTs[id]) is { } particles) ParticleEffect.loadedTs[id] = particles;
			// Models of blocks. By path, because an earlier version of the bundle may not have contained the model
			var models = new HashSet<string>();
			foreach (var shape in Block.list.Where(block => block != null).Select(block => block.shape).OfType<BlockShapeModelEntity>())
				if (IsIn(shape.modelNameWithPath, target) && models.Add(shape.modelName) && GameObjectPool.Instance.pool.TryGetValue(shape.modelName, out var item))
				{
					foreach (var unused in item.objs)
						if (unused != null) GameObjectPool.Instance.DestroyObject(unused);
					item.objs.Clear();
					if (item.loadCallback() is Transform model && model != null) GameObjectPool.Instance.setItemPrefab(item, model.gameObject);
				}
		}

		/// <summary>Mods usually keep their shaders and bundles in fields. Looks through everything that is reachable from the classes of mods</summary>
		sealed class FieldReplacer
		{
			const int MaxObjects = 50000;
			const BindingFlags Fields = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

			sealed class ByReference : IEqualityComparer<object>
			{
				bool IEqualityComparer<object>.Equals(object a, object b) => ReferenceEquals(a, b);
				int IEqualityComparer<object>.GetHashCode(object value) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(value);
			}

			readonly Dictionary<object, object> map = new Dictionary<object, object>(new ByReference());
			readonly HashSet<object> seen = new HashSet<object>(new ByReference());
			readonly Queue<object> queue = new Queue<object>();
			readonly HashSet<Assembly> assemblies;
			int count;

			public FieldReplacer(Dictionary<Object, Object> assets, AssetBundle oldBundle, AssetBundle newBundle)
			{
				// Prefabs and materials that mods keep are replaced as well, they are used for new objects
				foreach (var pair in assets) map[pair.Key] = pair.Value;
				map[oldBundle] = newBundle;
				var modAssemblies = ModManager.GetLoadedMods().Where(mod => mod.Name != "TFP_Harmony").SelectMany(mod => mod.allAssemblies).ToList();
				var names = modAssemblies.Select(assembly => assembly.GetName().Name + "-hot").ToList();
				assemblies = new HashSet<Assembly>(modAssemblies.Concat(AppDomain.CurrentDomain.GetAssemblies().Where(assembly => names.Any(name => assembly.GetName().Name.StartsWith(name)))));
				_ = assemblies.Remove(typeof(AssetReloader).Assembly);
			}

			public int Run()
			{
				foreach (var type in assemblies.SelectMany(assembly => AccessTools.GetTypesFromAssembly(assembly)))
					if (!type.ContainsGenericParameters && !type.IsEnum) Visit(type, null, BindingFlags.Static);
				foreach (var behaviour in Resources.FindObjectsOfTypeAll<MonoBehaviour>())
					if (assemblies.Contains(behaviour.GetType().Assembly)) Add(behaviour);
				while (queue.Count > 0 && seen.Count < MaxObjects)
				{
					var item = queue.Dequeue();
					if (item is IDictionary dictionary)
					{
						foreach (var key in dictionary.Keys.Cast<object>().ToList())
							if (Replacement(dictionary[key]) is { } value) dictionary[key] = value;
					}
					else if (item is IList list)
					{
						for (var i = 0; i < list.Count; i++)
							if (Replacement(list[i]) is { } value) list[i] = value;
					}
					else
						for (var type = item.GetType(); type != null && assemblies.Contains(type.Assembly); type = type.BaseType) Visit(type, item, BindingFlags.Instance);
				}
				return count;
			}

			void Add(object value)
			{
				var type = value.GetType();
				if (type.IsValueType || value is string || value is Delegate) return;
				if (assemblies.Contains(type.Assembly) || CanContainAssets(type)) if (seen.Add(value)) queue.Enqueue(value);
			}

			/// <summary>Large collections of numbers are not interesting</summary>
			static bool CanContainAssets(Type type)
			{
				if (type.IsArray) return type.GetArrayRank() == 1 && !type.GetElementType().IsValueType && type.GetElementType() != typeof(string);
				return type.IsGenericType && (typeof(IList).IsAssignableFrom(type) || typeof(IDictionary).IsAssignableFrom(type)) && !type.GetGenericArguments().Last().IsValueType;
			}

			object Replacement(object value)
			{
				if (value is null) return null;
				if (map.TryGetValue(value, out var replacement))
				{
					count++;
					return replacement;
				}
				Add(value);
				return null;
			}

			void Visit(Type type, object instance, BindingFlags kind)
			{
				foreach (var field in type.GetFields(Fields | kind))
				{
					if (field.IsLiteral || field.FieldType.IsValueType || field.FieldType == typeof(string) || field.FieldType.IsPointer) continue;
					try
					{
						if (Replacement(field.GetValue(instance)) is { } value) field.SetValue(instance, value);
					}
					catch (Exception ex) when (ex is TypeInitializationException || ex is FieldAccessException || ex is TargetInvocationException || ex is NotSupportedException || ex is ArgumentException) { }
				}
			}
		}
	}

	/// <summary>Reads the icons in the UIAtlases folders of mods again</summary>
	internal static class IconReloader
	{
		/// <summary>The packed texture for each folder. Several atlases can share it, item icons also have a grey version</summary>
		static readonly Dictionary<string, Texture> loaded = new Dictionary<string, Texture>(StringComparer.OrdinalIgnoreCase);

		[HarmonyPatch(typeof(UIAtlasFromFolder), nameof(UIAtlasFromFolder.CreateUiAtlasFromFolder))]
		static class Track
		{
			static void Prefix(string _folder, ref Action<UIAtlas> _resultHandler)
			{
				var original = _resultHandler;
				_resultHandler = atlas =>
				{
					loaded[Path.GetFullPath(_folder)] = atlas.texture;
					original(atlas);
				};
			}
		}

		/// <returns>Whether icons were added or removed. The UI only looks for them when it is built</returns>
		public static bool Reload(string folder, JArray report)
		{
			folder = Path.GetFullPath(folder);
			var name = Path.GetFileName(folder);
			_ = loaded.TryGetValue(folder, out var oldTexture);
			if (!ModManager.atlasManagers.TryGetValue(name, out var entry))
			{
				ModManager.RegisterAtlasManager(MultiSourceAtlasManager.Create(ModManager.atlasesParentGo, name), true, ModManager.defaultShader);
				entry = ModManager.atlasManagers[name];
			}

			UIAtlas created = null;
			ThreadManager.RunCoroutineSync(UIAtlasFromFolder.CreateUiAtlasFromFolder(folder, entry.Shader, atlas => created = atlas));
			if (created == null) throw new CommandException($"There are no usable images in {folder}, the icons were not changed");
			var files = Directory.GetFiles(folder).Where(file => new[] { ".png", ".jpg", ".tga" }.Contains(Path.GetExtension(file).ToLowerInvariant())).Select(Path.GetFileNameWithoutExtension);
			var sprites = new HashSet<string>(created.spriteList.Select(sprite => sprite.name));
			var broken = files.Where(file => !sprites.Contains(file)).ToList();
			if (broken.Count > 0) report.Add("Warning: These images could not be read: " + string.Join(", ", broken));

			var changedNames = true;
			if (oldTexture == null)
			{
				created.transform.parent = entry.Manager.transform;
				entry.Manager.AddAtlas(created, created.gameObject, false);
				entry.OnNewAtlasLoaded?.Invoke(created, false);
			}
			else
			{
				// The UI has references to the existing atlas objects, so they get the new content
				foreach (var manager in ModManager.atlasManagers.Values.Select(item => item.Manager))
				{
					var matches = manager.atlases.Where(atlas => atlas.Atlas.texture == oldTexture).ToList();
					if (matches.Count == 0) continue;
					foreach (var atlas in matches)
					{
						changedNames = !sprites.SetEquals(atlas.Atlas.spriteList.Select(sprite => sprite.name));
						atlas.Atlas.spriteList = created.spriteList.Select(Copy).ToList();
						atlas.Atlas.spriteMaterial.mainTexture = created.texture;
						atlas.Atlas.MarkAsChanged();
					}
					manager.atlasesForSprites.Clear();
					manager.recalcSpriteSources();
				}
				Object.Destroy(created.gameObject);
				Object.Destroy(oldTexture);
			}
			report.Add($"{name}: {sprites.Count} icons loaded");
			return changedNames;
		}

		static UISpriteData Copy(UISpriteData sprite)
		{
			var copy = new UISpriteData();
			copy.CopyFrom(sprite);
			return copy;
		}
	}
}
