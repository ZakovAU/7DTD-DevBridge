using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace DevReloadMcp;

/// <summary>An error with a message that is meant for the user</summary>
public class ToolException(string message) : Exception(message);

/// <summary>Talks to the SevenDaysDevReload mod in a running game</summary>
public static class GameConnection
{
	public static string DataFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SevenDaysDevReload");

	/// <summary>The game that was started by this program</summary>
	public static int? PreferredProcess { get; set; }

	public static bool IsRunning
	{
		get
		{
			try
			{
				return FindGame() != null;
			}
			catch (ToolException)
			{
				return false;
			}
		}
	}

	public static int ProcessId => (int)FindGame()["pid"]!;

	static JsonObject FindGame()
	{
		var folder = Path.Combine(DataFolder, "games");
		var games = new List<JsonObject>();
		foreach (var file in Directory.Exists(folder) ? Directory.GetFiles(folder, "*.json") : [])
			try
			{
				var info = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
				using var process = Process.GetProcessById((int)info["pid"]!);
				if (process.ProcessName.StartsWith("7DaysToDie", StringComparison.OrdinalIgnoreCase)) games.Add(info);
			}
			catch (Exception ex) when (ex is ArgumentException or IOException or System.Text.Json.JsonException)
			{
				// The game was closed or crashed
			}

		return games.Count switch
		{
			1 => games[0],
			0 => throw new ToolException("No running game with the SevenDaysDevReload mod was found. Use start_game"),
			_ => PickGame(games)
		};
	}

	static JsonObject PickGame(List<JsonObject> games)
	{
		var wanted = Environment.GetEnvironmentVariable("DEVRELOAD_PID");
		return games.FirstOrDefault(game => game["pid"]!.ToString() == wanted) ?? games.FirstOrDefault(game => (int)game["pid"]! == PreferredProcess)
			?? throw new ToolException($"More than one game is running (process ids {string.Join(", ", games.Select(game => game["pid"]))}). Close the others or set DEVRELOAD_PID");
	}

	public static async Task<JsonObject> Send(string command, JsonObject? arguments = null, CancellationToken cancellation = default)
	{
		var game = FindGame();
		var request = arguments ?? [];
		request["command"] = command;
		request["token"] = (string)game["token"]!;
		try
		{
			using var client = new TcpClient();
			await client.ConnectAsync(IPAddress.Loopback, (int)game["port"]!, cancellation);
			var stream = client.GetStream();
			await stream.WriteAsync(Encoding.UTF8.GetBytes(request.ToJsonString() + "\n"), cancellation);
			using var reader = new StreamReader(stream, Encoding.UTF8);
			var line = await reader.ReadLineAsync(cancellation) ?? throw new ToolException("The game closed the connection");
			var response = JsonNode.Parse(line)!.AsObject();
			return response["error"] is { } error ? throw new ToolException((string)error!) : response;
		}
		catch (Exception ex) when (ex is IOException or SocketException)
		{
			throw new ToolException("The connection to the game failed: " + ex.Message);
		}
	}
}
