using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using UnityEngine;

namespace SevenDaysDevReload
{
	/// <summary>
	/// Lets development tools on this computer control the reloader. One JSON object per line in each direction.
	/// Reloading a mod runs code, so it only listens on the loopback interface, and every request needs a token that
	/// is different for each start and only written to the profile folder of the user.
	/// </summary>
	internal static class Bridge
	{
		const int MaxRequestLength = 16 * 1024 * 1024; // run_code sends a DLL
		const int MaxErrors = 100;
		const int MaxLog = 3000;

		static TcpListener listener;
		static string token, infoFile;
		static readonly List<JObject> errors = new List<JObject>();
		static readonly Queue<JObject> log = new Queue<JObject>();
		static int errorCount, logCount;

		public static void Start()
		{
			try
			{
				var bytes = new byte[32];
				using (var random = RandomNumberGenerator.Create()) random.GetBytes(bytes);
				token = Convert.ToBase64String(bytes);
				listener = new TcpListener(IPAddress.Loopback, 0);
				listener.Start();

				var process = Process.GetCurrentProcess();
				var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SevenDaysDevReload", "games");
				_ = Directory.CreateDirectory(folder);
				infoFile = Path.Combine(folder, process.Id + ".json");
				File.WriteAllText(infoFile, new JObject
				{
					["pid"] = process.Id,
					["port"] = ((IPEndPoint)listener.LocalEndpoint).Port,
					["token"] = token,
					["dedicated"] = GameManager.IsDedicatedServer
				}.ToString());

				Log.LogCallbacksExtendedData += OnLog;
				new Thread(Listen) { IsBackground = true, Name = "DevReloadBridge" }.Start();
				Log.Out("[DevReload] Ready for development tools on this computer");
			}
			catch (Exception ex)
			{
				Log.Error("[DevReload] Development tools can't connect: " + ex);
			}
		}

		public static void Stop()
		{
			try
			{
				listener?.Stop();
				if (infoFile != null) File.Delete(infoFile);
			}
			catch (Exception ex)
			{
				Log.Warning("[DevReload] " + ex.Message);
			}
		}

		static void OnLog(string formatted, string plain, string trace, LogType type, DateTime time, long uptime, in LoggerData data)
		{
			lock (log)
			{
				log.Enqueue(new JObject { ["number"] = ++logCount, ["time"] = time.ToString("HH:mm:ss"), ["type"] = type.ToString(), ["message"] = plain });
				if (log.Count > MaxLog) _ = log.Dequeue();
			}
			if (type == LogType.Log || type == LogType.Warning) return;
			lock (errors)
			{
				// Errors in Update() come every frame and would push out everything else
				var same = errors.Skip(errors.Count - 5).FirstOrDefault(error => (string)error["message"] == plain && (string)error["trace"] == trace);
				if (same != null)
				{
					same["number"] = ++errorCount;
					same["count"] = ((int?)same["count"] ?? 1) + 1;
					return;
				}
				errors.Add(new JObject { ["number"] = ++errorCount, ["time"] = time.ToString("HH:mm:ss"), ["message"] = plain, ["trace"] = trace });
				if (errors.Count > MaxErrors) errors.RemoveAt(0);
			}
		}

		static void Listen()
		{
			while (true)
			{
				TcpClient client;
				try
				{
					client = listener.AcceptTcpClient();
				}
				catch (Exception)
				{
					return; // stopped
				}
				_ = ThreadPool.QueueUserWorkItem(_ => Serve(client));
			}
		}

		static string ReadLine(Stream stream)
		{
			var line = new MemoryStream();
			for (var b = stream.ReadByte(); b >= 0 && b != '\n'; b = stream.ReadByte())
			{
				if (line.Length >= MaxRequestLength) return null;
				line.WriteByte((byte)b);
			}
			return Encoding.UTF8.GetString(line.ToArray());
		}

		static bool IsTokenValid(string value)
		{
			if (value == null || value.Length != token.Length) return false;
			var difference = 0;
			for (var i = 0; i < token.Length; i++) difference |= value[i] ^ token[i];
			return difference == 0;
		}

		static void Serve(TcpClient client)
		{
			using (client)
				try
				{
					client.ReceiveTimeout = 5000;
					var stream = client.GetStream();
					var line = ReadLine(new BufferedStream(stream, 64 * 1024));
					if (string.IsNullOrEmpty(line)) return;
					var request = JObject.Parse(line);
					if (!IsTokenValid((string)request["token"])) return;

					JObject response = null;
					using var done = new ManualResetEvent(false);
					void Finish(JObject result)
					{
						response = result;
						try { _ = done.Set(); } catch (ObjectDisposedException) { }
					}
					ThreadManager.AddSingleTaskMainThread("DevReload", () =>
					{
						try
						{
							ConsolePopup.Suppress();
							if (GameTools.Commands.TryGetValue((string)request["command"] ?? "", out var command)) CommandRunner.Start(command, request, Finish);
							else Finish(Execute(request));
						}
						catch (Exception ex)
						{
							Finish(new JObject { ["error"] = ex.Message });
						}
					});
					if (!done.WaitOne(TimeSpan.FromMinutes(2)))
						response = new JObject { ["error"] = "The game is busy, for example loading a world. The request may still be executed later" };

					var bytes = Encoding.UTF8.GetBytes(response.ToString(Formatting.None) + "\n");
					stream.Write(bytes, 0, bytes.Length);
				}
				catch (Exception ex) when (ex is IOException || ex is SocketException || ex is JsonException)
				{
					// The other side is gone or not one of our tools
				}
		}

		static Mod GetMod(JObject request)
		{
			var name = (string)request["mod"];
			var withCode = ModManager.GetLoadedMods().Where(m => m.allAssemblies.Count > 0).ToList();
			return withCode.FirstOrDefault(m => m.Name.EqualsCaseInsensitive(name) || m.FolderName.EqualsCaseInsensitive(name))
				?? throw new ArgumentException($"There is no active mod '{name}' with a DLL. Active: {string.Join(", ", withCode.Select(m => m.Name))}");
		}

		static JObject Execute(JObject request)
		{
			switch ((string)request["command"])
			{
				case "status":
					return new JObject
					{
						["game"] = Constants.cVersionInformation.LongString,
						["harmony"] = typeof(HarmonyLib.Harmony).Assembly.GetName().Version.ToString(),
						["canReloadMods"] = ModReloader.IsSupported,
						["worldRunning"] = GameManager.Instance?.World != null,
						["ready"] = GameTools.IsReady,
						["atMainMenu"] = GameTools.IsAtMainMenu,
						["dedicated"] = GameManager.IsDedicatedServer,
						["gameFolder"] = Path.GetFullPath(Path.Combine(Application.dataPath, "..")),
						["userDataFolder"] = Path.GetFullPath(GameIO.GetDeviceLocalUserGameDataDir()),
						["errorCount"] = errorCount,
						["changedXml"] = new JArray(XmlChanges.Find()),
						["mods"] = new JArray(ModManager.GetLoadedMods().Select(mod => new JObject
						{
							["name"] = mod.Name,
							["path"] = Path.GetFullPath(mod.Path),
							["assemblies"] = new JArray(mod.allAssemblies.Select(assembly => assembly.GetName().Name))
						}))
					};
				case "reload_mod":
					return ToJson(ModReloader.Reload(GetMod(request), (string)request["class"], (bool?)request["all"] ?? false));
				case "update_mod":
					return ToJson(ModReloader.Update(GetMod(request)));
				case "rollback":
					return ToJson(ModReloader.Rollback(GetMod(request)));
				case "list_patches":
					return new JObject { ["patches"] = new JArray(ModReloader.ListPatches(request["mod"] == null ? null : GetMod(request))) };
				case "reload_xml":
					return ReloadXml(request["names"]?.Values<string>().ToList(), (bool?)request["force"] ?? false);
				case "errors":
					var after = (int?)request["after"] ?? 0;
					lock (errors) return new JObject { ["errors"] = new JArray(errors.Where(error => (int)error["number"] > after)) };
				case "log":
					var text = (string)request["contains"];
					var afterLine = (int?)request["after"] ?? 0;
					lock (log)
						return new JObject
						{
							["last"] = logCount,
							["lines"] = new JArray(log.Where(line => (int)line["number"] > afterLine && (text == null || ((string)line["message"]).ContainsCaseInsensitive(text)))
								.Reverse().Take((int?)request["limit"] ?? 100).Reverse())
						};
				default:
					throw new ArgumentException("Unknown command, the mod in the game may be older than this tool");
			}
		}

		static JObject ToJson(ModReloadResult result) => new JObject
		{
			["success"] = result.Success,
			["nothingNew"] = result.NothingNew,
			["message"] = result.Message,
			["details"] = new JArray(result.Details)
		};

		static JObject ReloadXml(List<string> names, bool force)
		{
			var needRestart = new List<string>();
			if (names == null || names.Count == 0)
			{
				var possible = new HashSet<string>(XmlReloader.Reloadable.Concat(new[] { XmlReloader.Localization }), StringComparer.OrdinalIgnoreCase);
				var changed = XmlChanges.Find();
				names = changed.Where(possible.Contains).ToList();
				needRestart = changed.Where(name => !possible.Contains(name)).ToList();
				if (names.Count == 0)
					return new JObject { ["success"] = true, ["nothingNew"] = true, ["message"] = "No reloadable XML was changed", ["needRestart"] = new JArray(needRestart) };
			}
			var result = XmlReloader.Reload(names, force);
			return new JObject
			{
				["success"] = result.Success,
				["message"] = result.Message,
				["reloaded"] = new JArray(result.Reloaded),
				["added"] = new JArray(result.Added),
				["removed"] = new JArray(result.Removed),
				["problems"] = new JArray(result.Problems.Distinct().Take(20)),
				["needRestart"] = new JArray(needRestart)
			};
		}
	}
}
