using System.CommandLine;
using System.Text.Json.Nodes;

namespace CLI.Viewer;

/// <summary>
/// <c>view &lt;dir&gt;</c>: serve the web viewer (and the agent channel + MCP endpoint) for a trace;
/// <c>mcp [dir]</c>: the same as a stdio MCP server, for agents that launch their tools themselves.
/// </summary>
static class ViewCommand
{
    public static Command CreateView()
    {
        var command = new Command("view", "Open a trace in the web viewer (builds the report if needed). Serves the viewer, the live agent channel and an MCP endpoint at /mcp.");
        var path = new Argument<string>("path", "Report directory, parquet directory, or 'record' output directory");
        var port = new Option<int>("--port", () => 7300, "HTTP port (0 = any free port)");
        var publicBind = new Option<bool>("--public", "Listen on all interfaces instead of 127.0.0.1");
        command.AddArgument(path);
        command.AddOption(port);
        command.AddOption(publicBind);
        command.SetHandler(async context =>
        {
            var (report, parquet) = ResolveReport(context.ParseResult.GetValueForArgument(path), Console.Error);
            await using var server = await TraceServer.StartAsync(report, parquet, context.ParseResult.GetValueForOption(port), context.ParseResult.GetValueForOption(publicBind));
            Console.Error.WriteLine($"""
                Viewer:  {server.Url}
                MCP:     {server.Url}mcp   (streamable HTTP; e.g. claude mcp add --transport http trace {server.Url}mcp)
                Press Ctrl+C to stop.
                """);
            await server.WaitForShutdownAsync();
        });
        return command;
    }

    public static Command CreateMcp()
    {
        var command = new Command("mcp", "Run the trace viewer MCP server on stdio (tools: open_trace, get_view, wait_for_user_message, reply, goto, show_frame, highlight, annotate, sql).");
        var path = new Argument<string?>("path", () => null, "Optional trace to open immediately");
        var port = new Option<int>("--port", () => 7300, "HTTP port of the viewer");
        command.AddArgument(path);
        command.AddOption(port);
        command.SetHandler(async context =>
        {
            TraceServer? server = null;
            var target = context.ParseResult.GetValueForArgument(path);
            if (target is not null)
            {
                var (report, parquet) = ResolveReport(target, Console.Error);
                server = await TraceServer.StartAsync(report, parquet, context.ParseResult.GetValueForOption(port));
                Console.Error.WriteLine($"Viewer: {server.Url}");
            }

            var mcp = server?.Mcp ?? new McpServer(null);
            await mcp.RunStdioAsync(context.GetCancellationToken());
            if (server is not null)
                await server.DisposeAsync();
        });
        return command;
    }

    /// <summary>Accepts a report, parquet or record directory; builds the report when it is missing or stale.</summary>
    public static (string Report, string? Parquet) ResolveReport(string path, TextWriter log)
    {
        path = Path.GetFullPath(path);
        if (File.Exists(Path.Combine(path, "data", "manifest.json")))
        {
            var source = JsonNode.Parse(File.ReadAllText(Path.Combine(path, "data", "manifest.json")))?["source"]?.GetValue<string>();
            return (path, source is not null && File.Exists(Path.Combine(source, "views.sql")) ? source : null);
        }

        var parquet = File.Exists(Path.Combine(path, "stack_frames.parquet")) ? path
            : File.Exists(Path.Combine(path, "parquet", "stack_frames.parquet")) ? Path.Combine(path, "parquet")
            : throw new DirectoryNotFoundException($"{path} is not a report, a parquet directory or a 'record' output directory.");

        var report = ReportCommand.DefaultReportDirectory(parquet).FullName;
        var manifest = Path.Combine(report, "data", "manifest.json");
        if (!File.Exists(manifest) || File.GetLastWriteTimeUtc(manifest) < File.GetLastWriteTimeUtc(Path.Combine(parquet, "stack_frames.parquet")))
        {
            log.WriteLine($"Building report {report}…");
            if (ReportCommand.Build(parquet, report) != 0)
                throw new InvalidOperationException($"Could not build the report for {parquet}.");
        }

        return (report, parquet);
    }
}
