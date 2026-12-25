using System.Text.Json.Nodes;

namespace DevBridgeMcp;

/// <summary>Turns responses of the game into text</summary>
public static class Reports
{
	static List<string> Strings(JsonNode? node) => node?.AsArray().Select(item => (string)item!).ToList() ?? [];

	public static string Reload(string title, JsonObject result) =>
		string.Join("\n", Strings(result["details"]).Select(line => "  " + line).Prepend($"{title}: {((bool)result["success"]! ? "OK" : "FAILED")}. {result["message"]}"));

	public static string Xml(JsonObject result)
	{
		var lines = new List<string> { $"XML: {((bool)result["success"]! ? "OK" : "FAILED")}. {result["message"]}" };
		foreach (var name in new[] { "reloaded", "added", "removed" })
			if (Strings(result[name]) is { Count: > 0 } items) lines.Add($"  {name}: {string.Join(", ", items)}");
		lines.AddRange(Strings(result["problems"]).Select(problem => "  " + problem));
		if (Strings(result["needRestart"]) is { Count: > 0 } restart) lines.Add($"  Changed, but only read when the game is restarted: {string.Join(", ", restart)}");
		return string.Join("\n", lines);
	}

	public static string Errors(JsonObject result) => string.Join("\n", result["errors"]!.AsArray().TakeLast(20).Select(error =>
		$"#{error!["number"]} {error["time"]} {(error["count"] is { } count ? $"({count} times) " : "")}{error["message"]}" + string.Concat(((string?)error["trace"] ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries).Take(6).Select(line => "\n    " + line.Trim()))));
}
