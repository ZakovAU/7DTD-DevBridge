using HarmonyLib;
using Mono.Cecil;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;

namespace DevBridge
{
	public class ModReloadResult
	{
		public bool Success;
		public string Message;
		/// <summary>It was not successful because there is no build that is newer than the active one</summary>
		public bool NothingNew;
		public readonly List<string> Details = new List<string>();
	}

	/// <summary>
	/// Replaces the Harmony patches of a mod with the ones from a newer build of its DLL while the game is running.
	/// Either all new patches become active or all old ones stay active.
	/// </summary>
	/// <remarks>
	/// Assemblies can't be unloaded, so every build is loaded next to the old ones under a unique name. Only patches move over to it. A mod can have these
	/// static methods in its IModApi class to take care of everything else:
	/// <c>void OnHotUnload()</c> is called in the old build and <c>void OnHotReload(Assembly previous)</c> in the new one after the patches were switched.
	/// </remarks>
	public static class ModReloader
	{
		const string Suffix = "-hot";

		/// <summary>Optional subfolder of a mod for new builds. The game does not load DLLs from there and can keep the original file open</summary>
		public const string BuildFolder = "HotReload";

		class Applied
		{
			public MethodBase Original;
			public Patch Patch;
			public string Kind;
			public Type Class => Patch.PatchMethod.DeclaringType;
		}

		class State
		{
			// By original assembly name
			public Dictionary<string, Assembly> Current = new Dictionary<string, Assembly>();
			public Dictionary<string, Guid> Mvids = new Dictionary<string, Guid>();
			// Single classes were reloaded, so not everything is from Current
			public bool Mixed;
			public List<Applied> Patches;
			public LiveUpdate Update;
			// Patches of the running build that were replaced by the update
			public List<Applied> Replaced = new List<Applied>();
		}

		class ModData
		{
			public State State = new State();
			public readonly HashSet<Assembly> Assemblies = new HashSet<Assembly>();
			public readonly Stack<State> Previous = new Stack<State>();
		}

		// Content of the DLLs, needed for comparing
		static readonly Dictionary<Assembly, byte[]> images = new Dictionary<Assembly, byte[]>();

		static readonly Dictionary<Mod, ModData> mods = new Dictionary<Mod, ModData>();
		static int counter;

		static ModReloader()
		{
			// Builds are loaded from memory, the runtime does not find references between them on its own
			AppDomain.CurrentDomain.AssemblyResolve += (_, args) => args.Name.Contains(Suffix)
				? AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(assembly => assembly.FullName == args.Name)
				: null;
		}

		/// <summary>Whether the installed HarmonyX has the features needed for reloading</summary>
		public static bool IsSupported => typeof(Harmony).Assembly.GetType("HarmonyLib.PatchTransaction") != null;

		static ModData GetData(Mod mod)
		{
			if (mods.TryGetValue(mod, out var data)) return data;
			data = new ModData();
			foreach (var assembly in mod.allAssemblies)
			{
				data.State.Current[assembly.GetName().Name] = assembly;
				data.State.Mvids[assembly.GetName().Name] = assembly.ManifestModule.ModuleVersionId;
				_ = data.Assemblies.Add(assembly);
			}
			return mods[mod] = data;
		}

		static string CheckPossible() =>
			!ThreadManager.IsMainThread() ? "Mods can only be reloaded on the main thread"
			: !IsSupported ? $"The installed HarmonyX {typeof(Harmony).Assembly.GetName().Version} can't reload code. Replace 0Harmony.dll in Mods/0_TFP_Harmony with the one from the DevBridge release (make a backup first)"
			: null;

		/// <summary>Loads the newest build of a mod and switches its patches over</summary>
		/// <param name="mod">The mod</param>
		/// <param name="className">Only reload this patch class (name, or full name if it is ambiguous), or null for everything</param>
		/// <param name="all">Also apply patch classes which existed before but were not applied by the mod</param>
		public static ModReloadResult Reload(Mod mod, string className = null, bool all = false) => Run(result =>
		{
			var data = GetData(mod);
			if (data.State.Update != null) throw new ReloadException("The running code was updated in place. Go back with 'rollback' first, or keep using 'update'");
			var before = data.State;
			var next = new State { Mixed = className != null, Patches = null };
			foreach (var pair in before.Current) next.Current[pair.Key] = pair.Value;
			foreach (var pair in before.Mvids) next.Mvids[pair.Key] = pair.Value;

			var builds = LoadBuilds(mod, before, className != null, result);
			result.NothingNew = builds.Count == 0;
			if (builds.Count == 0) throw new ReloadException("There is no new build, the newest DLL is the one that is already active");
			foreach (var build in builds) _ = data.Assemblies.Add(build.Value);

			before.Patches = GetPatches(data);
			SwitchPatches(mod, before, builds, className, all, result);

			// A single class does not change which build the mod in general is from
			if (className == null)
				foreach (var pair in builds)
				{
					next.Current[pair.Key] = pair.Value;
					next.Mvids[pair.Key] = lastMvids[pair.Key];
				}
			data.Previous.Push(before);
			data.State = next;
			if (className == null)
				foreach (var pair in builds) CallHooks(before.Current[pair.Key], pair.Value, result);
		});

		/// <summary>
		/// EXPERIMENTAL: Lets all code of the mod that is already running, not only patches, continue with the methods of the newest build. Static fields and
		/// existing objects are kept. Does nothing if there are changes that are not possible this way, like new fields in existing classes
		/// </summary>
		public static ModReloadResult Update(Mod mod) => Run(result =>
		{
			var data = GetData(mod);
			var before = data.State;
			if (before.Mixed) throw new ReloadException("Single classes were reloaded. Reload the whole mod first");
			var next = new State { Current = before.Current, Mvids = new Dictionary<string, Guid>(before.Mvids) };

			// Always relative to the build the classes are from, not to the previous update
			var running = new State { Current = before.Current, Mvids = before.Current.ToDictionary(pair => pair.Key, pair => GetFileMvid(mod, pair.Value)) };
			var builds = LoadBuilds(mod, running, false, result);
			var mvids = before.Current.Keys.ToDictionary(name => name, name => builds.ContainsKey(name) ? lastMvids[name] : running.Mvids[name]);
			result.NothingNew = mvids.All(pair => before.Mvids[pair.Key] == pair.Value);
			if (result.NothingNew) throw new ReloadException("There is no new build, the newest DLL is the one that is already active");
			next.Mvids = mvids;

			next.Update = new LiveUpdate();
			var changes = new Dictionary<string, BuildComparer>();
			foreach (var pair in builds)
			{
				using var oldModule = ModuleDefinition.ReadModule(new MemoryStream(images[before.Current[pair.Key]]));
				using var newModule = ModuleDefinition.ReadModule(new MemoryStream(images[pair.Value]));
				var comparer = changes[pair.Key] = new BuildComparer(oldModule, newModule);
				if (comparer.Problems.Count > 0) throw new ReloadException($"This can't be updated in place, reload the mod or restart the game: {string.Join("; ", comparer.Problems)}");
				next.Update.Add(before.Current[pair.Key], pair.Value, comparer);
			}

			before.Patches = GetPatches(data);
			// What is active without the previous update
			var basePatches = before.Patches.Where(patch => before.Current.ContainsValue(patch.Class.Assembly)).Concat(before.Replaced).ToList();
			var mainOwner = basePatches.GroupBy(patch => patch.Patch.owner).OrderByDescending(group => group.Count()).FirstOrDefault()?.Key ?? mod.Name;

			using (var transaction = new PatchTransaction())
			{
				RemoveUpdate(before);
				next.Update.Apply();
				foreach (var pair in changes)
				{
					foreach (var name in pair.Value.PatchClasses.Concat(pair.Value.RemovedPatchClasses))
					{
						var old = basePatches.Where(patch => patch.Class.Assembly == before.Current[pair.Key] && patch.Class.FullName == name).ToList();
						Unpatch(old);
						next.Replaced.AddRange(old);
						var type = builds[pair.Key].GetType(name);
						if (type == null)
						{
							result.Details.Add($"Removed patch class {name}");
							continue;
						}
						if (old.Count == 0 && before.Current[pair.Key].GetType(name) != null)
						{
							result.Details.Add($"Skipped patch class {name}, it was not active before");
							continue;
						}
						foreach (var owner in old.Select(patch => patch.Patch.owner).DefaultIfEmpty(mainOwner).Distinct()) _ = new Harmony(owner).CreateClassProcessor(type, true).Patch();
						result.Details.Add($"Applied patch class {name}");
					}
					// Patched methods can contain an inlined copy of a small patch method, this makes Harmony build them again
					var inlined = pair.Value.Changed.Concat(pair.Value.Callers).Where(method => pair.Value.Inlined.Contains(method.FullName))
						.Select(method => (BuildComparer.ReflectionName(method.DeclaringType), method.Name)).ToHashSet();
					var again = basePatches.Where(patch => patch.Class.Assembly == before.Current[pair.Key] && !next.Replaced.Contains(patch)
						&& inlined.Contains((patch.Class.FullName, patch.Patch.PatchMethod.Name))).ToList();
					Unpatch(again);
					Repatch(again);
					// Patches the mod applied with its own code
					foreach (var patch in basePatches.Where(patch => patch.Class.Assembly == before.Current[pair.Key] && !next.Replaced.Contains(patch)))
						if (builds[pair.Key].GetType(patch.Class.FullName)?.GetMethods(AccessTools.allDeclared).Any(m => m.ToString() == patch.Patch.PatchMethod.ToString()) != true)
							throw new ReloadException($"Active patch {patch.Patch.PatchMethod.FullDescription()} no longer exists in the new build, reload the mod instead");
					result.Details.AddRange(pair.Value.Changed.Select(method => $"Updated {BuildComparer.ReflectionName(method.DeclaringType)}.{method.Name}"));
					result.Details.AddRange(pair.Value.NewTypes.Where(name => !name.Contains("<")).Select(name => $"New class {name}"));
					result.Details.AddRange(pair.Value.Notes.Select(note => "Note: " + note));
				}
				transaction.Commit();
			}

			foreach (var build in builds.Values) _ = data.Assemblies.Add(build);
			data.Previous.Push(before);
			data.State = next;
		});

		// Needs an open transaction
		static void RemoveUpdate(State state)
		{
			if (state.Update == null) return;
			var assemblies = new HashSet<Assembly>(state.Update.Assemblies);
			Unpatch(GetPatches(assemblies));
			state.Update.Remove();
			Repatch(state.Replaced);
		}

		static Guid GetFileMvid(Mod mod, Assembly assembly)
		{
			if (!images.ContainsKey(assembly))
				foreach (var path in Directory.GetFiles(mod.Path, "*.dll"))
				{
					var bytes = File.ReadAllBytes(path);
					using var module = ModuleDefinition.ReadModule(new MemoryStream(bytes));
					if (module.Mvid == assembly.ManifestModule.ModuleVersionId) images[assembly] = bytes;
				}
			if (!images.TryGetValue(assembly, out var image)) throw new ReloadException($"The DLL of {assembly.GetName().Name} in the mod folder is no longer the one that was loaded. Put new builds into the {BuildFolder} folder instead");
			using var loaded = ModuleDefinition.ReadModule(new MemoryStream(image));
			return loaded.Mvid;
		}

		/// <summary>Goes back to the patches from before the last successful <see cref="Reload"/>. Can be repeated</summary>
		public static ModReloadResult Rollback(Mod mod) => Run(result =>
		{
			var data = GetData(mod);
			if (data.Previous.Count == 0) throw new ReloadException("There is nothing to go back to");
			var target = data.Previous.Peek();
			using (var transaction = new PatchTransaction())
			{
				data.State.Update?.Remove();
				Unpatch(GetPatches(data));
				Repatch(target.Patches);
				target.Update?.Apply();
				transaction.Commit();
			}
			_ = data.Previous.Pop();
			var left = data.State;
			data.State = target;
			result.Details.Add($"{target.Patches.Count} patches active again");
			foreach (var pair in target.Current)
				if (left.Current[pair.Key] != pair.Value) CallHooks(left.Current[pair.Key], pair.Value, result);
		});

		/// <summary>Describes the active patches of a mod, or of all mods</summary>
		public static List<string> ListPatches(Mod mod = null)
		{
			var assemblies = mod == null ? null : GetData(mod).Assemblies;
			return GetPatches(assemblies)
				.Select(p => $"{p.Original.FullDescription()}: {p.Kind} {p.Class?.FullName}.{p.Patch.PatchMethod.Name} (owner {p.Patch.owner}, priority {p.Patch.priority}, {p.Class?.Assembly.GetName().Name})")
				.OrderBy(line => line).ToList();
		}

		class ReloadException : Exception
		{
			public ReloadException(string message) : base(message) { }
		}

		static ModReloadResult Run(Action<ModReloadResult> action)
		{
			var result = new ModReloadResult();
			result.Message = CheckPossible();
			if (result.Message != null) return result;
			try
			{
				action(result);
				result.Success = true;
				result.Message = "Patches were switched";
			}
			catch (Exception ex)
			{
				result.Details.Clear();
				result.Message = "The old patches are still active. " + Describe(ex);
			}
			return result;
		}

		static string Describe(Exception ex)
		{
			if (ex is ReloadException) return ex.Message;
			var messages = new List<string>();
			for (var e = ex; e != null; e = e.InnerException)
			{
				if (!(e is TargetInvocationException)) messages.Add($"{e.GetType().Name}: {e.Message}");
				if (e is ReflectionTypeLoadException load) messages.AddRange(load.LoaderExceptions.Where(l => l != null).Select(l => l.Message).Distinct().Take(5));
			}
			return string.Join(" <- ", messages.Distinct());
		}

		#region Loading

		static readonly Dictionary<string, Guid> lastMvids = new Dictionary<string, Guid>();

		// Returns the new assemblies by original name
		static Dictionary<string, Assembly> LoadBuilds(Mod mod, State state, bool includeUnchanged, ModReloadResult result)
		{
			var files = new List<string>(Directory.GetFiles(mod.Path, "*.dll"));
			var buildFolder = Path.Combine(mod.Path, BuildFolder);
			if (Directory.Exists(buildFolder)) files.AddRange(Directory.GetFiles(buildFolder, "*.dll"));

			var modules = new Dictionary<string, ModuleDefinition>();
			var loaded = new Dictionary<string, Assembly>();
			try
			{
				foreach (var path in files.OrderByDescending(File.GetLastWriteTimeUtc))
				{
					var bytes = File.ReadAllBytes(path);
					var module = ReadModule(path, bytes);
					var name = module.Assembly?.Name.Name;
					if (name == null || !state.Current.ContainsKey(name) || modules.ContainsKey(name))
					{
						module.Dispose();
						continue;
					}
					modules[name] = module;
				}

				foreach (var name in modules.Keys.ToList())
				{
					if (modules[name].Mvid != state.Mvids[name] || state.Mixed || includeUnchanged) continue;
					modules[name].Dispose();
					_ = modules.Remove(name);
				}

				// Unique names, otherwise the runtime can return the assembly that is already loaded
				var newNames = modules.Keys.ToDictionary(name => name, name => $"{name}{Suffix}{++counter}");
				foreach (var pair in modules)
				{
					var module = pair.Value;
					lastMvids[pair.Key] = module.Mvid;
					module.Assembly.Name.Name = newNames[pair.Key];
					module.Assembly.Name.HasPublicKey = false;
					module.Assembly.Name.PublicKey = null;
					foreach (var reference in module.AssemblyReferences)
						if (newNames.TryGetValue(reference.Name, out var newName)) reference.Name = newName;
						else if (state.Current.TryGetValue(reference.Name, out var current)) reference.Name = current.GetName().Name;
				}
				foreach (var pair in modules)
				{
					using var dll = new MemoryStream();
					using var pdb = new MemoryStream();
					if (pair.Value.HasSymbols)
						pair.Value.Write(dll, new WriterParameters { WriteSymbols = true, SymbolStream = pdb, SymbolWriterProvider = new Mono.Cecil.Cil.PortablePdbWriterProvider() });
					else
						pair.Value.Write(dll);
					images[loaded[pair.Key] = pdb.Length > 0 ? Assembly.Load(dll.ToArray(), pdb.ToArray()) : Assembly.Load(dll.ToArray())] = dll.ToArray();
				}
			}
			finally
			{
				foreach (var module in modules.Values) module.Dispose();
			}

			// Finds missing references before anything is changed
			foreach (var pair in loaded)
			{
				_ = pair.Value.GetTypes();
				result.Details.Add($"Loaded {pair.Value.GetName().Name}");
			}
			return loaded;
		}

		// Everything is read into memory, so that the next build can overwrite the files
		static ModuleDefinition ReadModule(string path, byte[] bytes)
		{
			var pdbPath = Path.ChangeExtension(path, ".pdb");
			if (File.Exists(pdbPath))
				try
				{
					return ModuleDefinition.ReadModule(new MemoryStream(bytes), new ReaderParameters
					{
						ReadSymbols = true,
						SymbolStream = new MemoryStream(File.ReadAllBytes(pdbPath)),
						SymbolReaderProvider = new Mono.Cecil.Cil.PortablePdbReaderProvider()
					});
				}
				catch (Exception)
				{
					// Not portable or from another build, only line numbers are lost
				}
			return ModuleDefinition.ReadModule(new MemoryStream(bytes));
		}

		#endregion

		#region Patches

		static List<Applied> GetPatches(ModData data) => GetPatches(data.Assemblies);

		static List<Applied> GetPatches(HashSet<Assembly> assemblies)
		{
			var result = new List<Applied>();
			foreach (var original in Harmony.GetAllPatchedMethods().ToList())
			{
				var info = Harmony.GetPatchInfo(original);
				if (info == null) continue;
				void Add(string kind, IEnumerable<Patch> patches) => result.AddRange(patches
					.Where(patch => assemblies == null || (patch.PatchMethod.DeclaringType is Type type && assemblies.Contains(type.Assembly)))
					.Select(patch => new Applied { Original = original, Patch = patch, Kind = kind }));
				Add("prefix", info.Prefixes);
				Add("postfix", info.Postfixes);
				Add("transpiler", info.Transpilers);
				Add("finalizer", info.Finalizers);
				Add("ilmanipulator", info.ILManipulators);
			}
			return result;
		}

		static bool IsClassAnnotated(Type type) => HarmonyMethodExtensions.GetFromType(type).Count > 0;

		// Harmony can also apply classes where only the methods have attributes, but only if it is told to
		static bool IsAnnotated(Type type) => IsClassAnnotated(type)
			|| AccessTools.GetDeclaredMethods(type).Any(method => HarmonyMethodExtensions.GetFromMethod(method).Count > 0);

		static void Unpatch(IEnumerable<Applied> patches)
		{
			foreach (var patch in patches) new Harmony(patch.Patch.owner).Unpatch(patch.Original, patch.Patch.PatchMethod);
		}

		static void SwitchPatches(Mod mod, State before, Dictionary<string, Assembly> builds, string className, bool all, ModReloadResult result)
		{
			// The assembly name is part of the key as different DLLs of a mod can have classes with the same name
			string OriginalName(Assembly assembly)
			{
				var name = assembly.GetName().Name;
				var index = name.LastIndexOf(Suffix, StringComparison.Ordinal);
				return index < 0 ? name : name.Substring(0, index);
			}

			var active = before.Patches.Where(patch => builds.ContainsKey(OriginalName(patch.Class.Assembly))).ToList();
			var mainOwner = before.Patches.GroupBy(patch => patch.Patch.owner).OrderByDescending(group => group.Count()).FirstOrDefault()?.Key ?? mod.Name;
			var activeClasses = active.GroupBy(patch => (OriginalName(patch.Class.Assembly), patch.Class.FullName)).ToDictionary(group => group.Key, group => group.ToList());

			var newClasses = builds
				.SelectMany(build => AccessTools.GetTypesFromAssembly(build.Value).Select(type => (build.Key, type)))
				.Where(item => IsClassAnnotated(item.type) || activeClasses.ContainsKey((item.Key, item.type.FullName)))
				.ToList();
			var removed = activeClasses.Keys.Where(key => !newClasses.Any(item => (item.Key, item.type.FullName) == key)).ToList();

			if (className != null)
			{
				newClasses = newClasses.Where(item => item.type.FullName == className).DefaultIfEmpty().First().type != null
					? newClasses.Where(item => item.type.FullName == className).ToList()
					: newClasses.Where(item => item.type.Name == className).ToList();
				if (newClasses.Count == 0) throw new ReloadException($"The new build has no patch class '{className}'");
				if (newClasses.Count > 1) throw new ReloadException($"'{className}' is ambiguous: {string.Join(", ", newClasses.Select(item => item.type.FullName))}");
				removed.Clear();
				all = true;
			}

			using var transaction = new PatchTransaction();
			foreach (var (name, type) in newClasses)
			{
				_ = activeClasses.TryGetValue((name, type.FullName), out var old);
				if (old == null && !all && before.Current[name].GetType(type.FullName) != null)
				{
					// The mod decided against it, for example because of its settings
					result.Details.Add($"Skipped {type.FullName}, it was not active before");
					continue;
				}

				var owners = old == null ? new List<string> { mainOwner } : old.Select(patch => patch.Patch.owner).Distinct().ToList();
				if (IsAnnotated(type))
				{
					if (old != null) Unpatch(old);
					foreach (var owner in owners) _ = new Harmony(owner).CreateClassProcessor(type, true).Patch();
				}
				else
				{
					// Applied by code of the mod with harmony.Patch(...), only the methods can be exchanged
					foreach (var owner in owners) _ = new Harmony(owner).ReplacePatchClass(type);
				}
				result.Details.Add($"{(old == null ? "New" : "Replaced")} {type.FullName}");
			}
			foreach (var key in removed)
			{
				Unpatch(activeClasses[key]);
				result.Details.Add($"Removed {key.FullName}");
			}
			transaction.Commit();
		}

		static void Repatch(IEnumerable<Applied> patches)
		{
			foreach (var patch in patches)
			{
				var method = new HarmonyMethod(patch.Patch.PatchMethod)
				{
					priority = patch.Patch.priority,
					before = patch.Patch.before,
					after = patch.Patch.after,
					debug = patch.Patch.debug,
					wrapTryCatch = patch.Patch.wrapTryCatch
				};
				HarmonyMethod If(string kind) => patch.Kind == kind ? method : null;
				_ = new Harmony(patch.Patch.owner).Patch(patch.Original, If("prefix"), If("postfix"), If("transpiler"), If("finalizer"), If("ilmanipulator"));
			}
		}

		#endregion

		static void CallHooks(Assembly previous, Assembly current, ModReloadResult result)
		{
			void Call(Assembly assembly, string name, params object[] arguments)
			{
				foreach (var type in AccessTools.GetTypesFromAssembly(assembly).Where(typeof(IModApi).IsAssignableFrom))
				{
					var method = type.GetMethod(name, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
					if (method == null) continue;
					try
					{
						_ = method.Invoke(null, arguments);
						result.Details.Add($"Called {name} in {assembly.GetName().Name}");
					}
					catch (Exception ex)
					{
						result.Details.Add($"Error: {name} in {assembly.GetName().Name} failed: {Describe(ex)}");
					}
				}
			}
			Call(previous, "OnHotUnload");
			Call(current, "OnHotReload", previous);
		}
	}
}
