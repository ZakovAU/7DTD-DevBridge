using System.Threading.Channels;

namespace DevReloadMcp;

public static class Watcher
{
	static readonly string[] extensions = [".cs", ".csproj", ".xml", ".csv", ".png", ".jpg", ".tga", ".unity3d", ".bundle", ".assetbundle"];

	public static async Task<bool> Apply(string project, string? mod, CancellationToken cancellation)
	{
		try
		{
			var (success, report) = await ProjectBuilder.Apply(project, mod, null, "Debug", false, cancellation);
			Console.WriteLine(report.TrimEnd());
			return success;
		}
		catch (ToolException ex)
		{
			Console.WriteLine("FAILED: " + ex.Message);
			return false;
		}
	}

	public static async Task Run(string path, string? mod, CancellationToken cancellation)
	{
		var folder = ProjectBuilder.FindProject(path) is { } project ? Path.GetDirectoryName(project)! : Path.GetFullPath(path);
		var changes = Channel.CreateUnbounded<string>();
		using var watcher = new FileSystemWatcher(folder) { IncludeSubdirectories = true, InternalBufferSize = 64 * 1024 };
		void OnChange(object sender, FileSystemEventArgs e)
		{
			var relative = Path.GetRelativePath(folder, e.FullPath);
			var first = relative.Split(Path.DirectorySeparatorChar)[0];
			if (first is "bin" or "obj" || !extensions.Contains(Path.GetExtension(relative).ToLowerInvariant())) return;
			_ = changes.Writer.TryWrite(relative);
		}
		watcher.Changed += OnChange;
		watcher.Created += OnChange;
		watcher.Deleted += OnChange;
		watcher.Renamed += OnChange;
		watcher.EnableRaisingEvents = true;
		Console.WriteLine($"Watching {folder}, press Ctrl+C to stop");

		while (await changes.Reader.WaitToReadAsync(cancellation))
		{
			// Editors write files in several steps, and often several files at once
			var files = new SortedSet<string>();
			do
			{
				while (changes.Reader.TryRead(out var file)) _ = files.Add(file);
				await Task.Delay(300, cancellation);
			} while (changes.Reader.TryPeek(out _));

			Console.WriteLine($"\n[{DateTime.Now:HH:mm:ss}] {string.Join(", ", files)}");
			_ = await Apply(path, mod, cancellation);
		}
	}
}
