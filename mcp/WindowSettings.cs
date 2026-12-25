using Microsoft.Win32;
using System.Diagnostics;
using System.Text.Json;

namespace DevBridgeMcp;

/// <summary>
/// Unity remembers the window size of the game in the registry, also when the game uses another profile.
/// Without this, the normal game would start with the small window of the test game afterwards.
/// </summary>
public static class WindowSettings
{
	const string Key = @"Software\The Fun Pimps\7 Days To Die", Prefix = "Screenmanager ";
	static string PendingFile => Path.Combine(GameConnection.DataFolder, "window-settings.json");

	public static void Remember()
	{
		if (!OperatingSystem.IsWindows() || File.Exists(PendingFile)) return;
		using var key = Registry.CurrentUser.OpenSubKey(Key);
		if (key == null) return;
#pragma warning disable CA1416 // The lambdas are only used after the check above
		var values = key.GetValueNames().Where(name => name.StartsWith(Prefix) && key.GetValueKind(name) == RegistryValueKind.DWord).ToDictionary(name => name, name => (int)key.GetValue(name)!);
#pragma warning restore CA1416
		_ = Directory.CreateDirectory(GameConnection.DataFolder);
		File.WriteAllText(PendingFile, JsonSerializer.Serialize(values));
	}

	/// <summary>Does nothing while a game is running, it writes the values when it closes</summary>
	public static void Restore()
	{
		if (!OperatingSystem.IsWindows() || !File.Exists(PendingFile) || Process.GetProcessesByName("7DaysToDie").Length > 0) return;
		try
		{
			var values = JsonSerializer.Deserialize<Dictionary<string, int>>(File.ReadAllText(PendingFile))!;
			using var key = Registry.CurrentUser.OpenSubKey(Key, true);
			if (key != null)
			{
				foreach (var name in key.GetValueNames().Where(name => name.StartsWith(Prefix) && !values.ContainsKey(name))) key.DeleteValue(name, false);
				foreach (var (name, value) in values) key.SetValue(name, value, RegistryValueKind.DWord);
			}
			File.Delete(PendingFile);
		}
		catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { } // tried again the next time
	}

	/// <summary>For a game that is closed by the user</summary>
	public static async Task RestoreAfter(int processId)
	{
		try
		{
			using var process = Process.GetProcessById(processId);
			await process.WaitForExitAsync();
		}
		catch (ArgumentException) { } // already closed
		await Task.Delay(500);
		Restore();
	}
}
