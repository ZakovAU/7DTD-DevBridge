using DevBridgeMcp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

if (args.Length >= 2 && args[0] is "apply" or "watch")
{
	var mod = args.Length > 2 ? args[2] : null;
	using var stop = new CancellationTokenSource();
	Console.CancelKeyPress += (_, e) =>
	{
		e.Cancel = true;
		stop.Cancel();
	};
	try
	{
		if (args[0] == "watch") await Watcher.Run(args[1], mod, stop.Token);
		else return await Watcher.Apply(args[1], mod, stop.Token) ? 0 : 1;
	}
	catch (OperationCanceledException) { }
	catch (ToolException ex)
	{
		Console.Error.WriteLine(ex.Message);
		return 1;
	}
	return 0;
}
if (args.Length > 0)
{
	Console.Error.WriteLine("""
		DevBridgeMcp                          MCP server on stdin/stdout
		DevBridgeMcp watch <project> [mod]    build and apply whenever a file is saved
		DevBridgeMcp apply <project> [mod]    build and apply once
		""");
	return 1;
}

var builder = Host.CreateApplicationBuilder();
// stdout is only for the protocol
_ = builder.Logging.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace).SetMinimumLevel(LogLevel.Warning);
_ = builder.Services.AddMcpServer().WithStdioServerTransport().WithToolsFromAssembly();
// In case the last test game was closed after its agent
WindowSettings.Restore();
await builder.Build().RunAsync();
return 0;
