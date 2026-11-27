using System.Data.Common;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DuckDB.NET.Data;

namespace CLI.Viewer;

/// <summary>
/// Model Context Protocol server (tools only) that lets the user's agent work in the trace viewer with the user:
/// see what the user selected, receive the questions they type in the viewer, answer there, drive the view and
/// query the trace with SQL. Transports: stdio (<c>perfconverter mcp</c>) and HTTP POST (<c>/mcp</c> of <c>view</c>).
/// </summary>
sealed class McpServer
{
    const string ProtocolVersion = "2025-06-18";
    TraceServer? _server;
    DuckDBConnection? _sql;
    readonly SemaphoreSlim _sqlGate = new(1, 1);

    public McpServer(TraceServer? server) => _server = server;

    const string Instructions = """
        Trace viewer for Intel PT traces converted by PerfConverter (perf_converter). Typical loop:
        open_trace (once) -> give the URL to the user -> wait_for_user_message -> look at the attached
        view/selection, query with sql, answer with reply (and goto/show_frame/highlight/annotate to show
        it in the viewer) -> wait_for_user_message again.
        Times in goto/annotate are viewer times: nanoseconds since trace start (what the viewer shows in ms * 1e6).
        SQL tables/views (DuckDB, from views.sql): frames, frame_times, function_profile, call_edges, branches,
        locations, decode_errors, aux_loss. SQL times are perf clock ns; viewer time ~= perf time - timeOrigin
        (timeOrigin is in get_view). Prefer show_frame(frame_id) to point at a frame found with SQL.
        """;

    public async Task<JsonNode?> HandleAsync(JsonNode request, CancellationToken cancellationToken)
    {
        var id = request["id"]?.DeepClone();
        var method = request["method"]?.GetValue<string>() ?? string.Empty;
        if (id is null)
            return null; // notification (notifications/initialized, cancelled, …)

        try
        {
            JsonNode result = method switch
            {
                "initialize" => new JsonObject
                {
                    ["protocolVersion"] = request["params"]?["protocolVersion"]?.GetValue<string>() ?? ProtocolVersion,
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
                    ["serverInfo"] = new JsonObject { ["name"] = "perfconverter-trace-viewer", ["version"] = "1.0.0" },
                    ["instructions"] = Instructions,
                },
                "ping" => new JsonObject(),
                "tools/list" => new JsonObject { ["tools"] = ToolList() },
                "tools/call" => await CallToolAsync(
                    request["params"]?["name"]?.GetValue<string>() ?? string.Empty,
                    request["params"]?["arguments"] as JsonObject ?? [],
                    cancellationToken),
                _ => throw new McpException(-32601, $"Method not found: {method}"),
            };
            return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result };
        }
        catch (McpException ex)
        {
            return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = new JsonObject { ["code"] = ex.Code, ["message"] = ex.Message } };
        }
    }

    /// <summary>stdio transport: one JSON-RPC message per line on stdin/stdout. Logs must go to stderr.</summary>
    public async Task RunStdioAsync(CancellationToken cancellationToken)
    {
        using var stdin = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8);
        await using var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        var writeGate = new SemaphoreSlim(1, 1);
        var running = new List<Task>();
        while (await stdin.ReadLineAsync(cancellationToken) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;

            JsonNode? request;
            try { request = JsonNode.Parse(line); }
            catch (JsonException) { continue; }
            if (request is null)
                continue;

            // Tools can block (wait_for_user_message): handle requests concurrently.
            running.Add(Task.Run(async () =>
            {
                var response = await HandleAsync(request, cancellationToken);
                if (response is null)
                    return;
                await writeGate.WaitAsync(cancellationToken);
                try { await stdout.WriteLineAsync(response.ToJsonString()); }
                finally { writeGate.Release(); }
            }, cancellationToken));
            running.RemoveAll(static t => t.IsCompleted);
        }

        await Task.WhenAll(running);
    }

    static JsonArray ToolList()
    {
        return
        [
            Tool("open_trace", "Open a trace in the web viewer and return its URL (give it to the user). Accepts a report directory, a converted parquet directory, or a 'record' output directory; builds the report if needed.",
                Props(("path", "string", "Report, parquet or record output directory"), ("port", "integer", "HTTP port (default 7300, 0 = any)")), "path"),
            Tool("get_view", "What the user currently sees in the viewer: visible time range, selected frame or instruction, highlight. Call it when the user refers to 'this'.", Props()),
            Tool("wait_for_user_message", "Wait for the next message the user types in the viewer's Agent tab. Returns the text with the view/selection at the time it was sent, or a timeout notice (call again to keep listening).",
                Props(("timeout_seconds", "integer", "How long to wait (default 120, max 900)"))),
            Tool("reply", "Show a message to the user in the viewer's Agent tab (plain text).", Props(("text", "string", "Message")), "text"),
            Tool("goto", "Zoom the viewer to a time range (viewer ns since trace start; or perf clock ns with perf_clock=true).",
                Props(("start", "number", "Range start"), ("end", "number", "Range end"), ("tid", "integer", "Thread to scroll to"), ("perf_clock", "boolean", "start/end are perf timestamps (as in SQL)")), "start", "end"),
            Tool("show_frame", "Select and zoom to a frame by frame_id (from SQL: frames.frame_id).", Props(("frame_id", "integer", "Frame id")), "frame_id"),
            Tool("highlight", "Highlight every frame of functions whose name contains the text (or /regex/); empty clears.", Props(("pattern", "string", "Substring or /regex/")), "pattern"),
            Tool("annotate", "Add a labelled range marker on the timeline (viewer ns since trace start, or perf_clock=true).",
                Props(("start", "number", "Start"), ("end", "number", "End (default = start)"), ("text", "string", "Label"), ("tid", "integer", "Thread (default: all)"), ("perf_clock", "boolean", "Times are perf timestamps")), "start", "text"),
            Tool("clear_annotations", "Remove all annotations.", Props()),
            Tool("sql", "Run a read-only DuckDB SQL query over the trace (views from views.sql: frames, frame_times, function_profile, call_edges, branches, locations, decode_errors, aux_loss). Returns up to max_rows rows as a table.",
                Props(("query", "string", "SQL"), ("max_rows", "integer", "Default 100")), "query"),
        ];
    }

    async Task<JsonNode> CallToolAsync(string name, JsonObject args, CancellationToken cancellationToken)
    {
        try
        {
            var text = name switch
            {
                "open_trace" => await OpenTraceAsync(Str(args, "path")!, Int(args, "port") ?? 7300),
                "get_view" => GetView(),
                "wait_for_user_message" => await WaitAsync(Math.Clamp(Int(args, "timeout_seconds") ?? 120, 1, 900), cancellationToken),
                "reply" => Send(new JsonObject { ["type"] = "message", ["text"] = Str(args, "text") }),
                "goto" => Send(new JsonObject { ["type"] = "goto", ["start"] = Time(args, "start"), ["end"] = Time(args, "end"), ["tid"] = Int(args, "tid") }),
                "show_frame" => ShowFrame((uint)(Int(args, "frame_id") ?? 0)),
                "highlight" => Send(new JsonObject { ["type"] = "highlight", ["pattern"] = Str(args, "pattern") ?? string.Empty }),
                "annotate" => Send(new JsonObject
                {
                    ["type"] = "annotate", ["start"] = Time(args, "start"), ["end"] = args.ContainsKey("end") ? Time(args, "end") : Time(args, "start"),
                    ["text"] = Str(args, "text"), ["tid"] = Int(args, "tid"),
                }),
                "clear_annotations" => Send(new JsonObject { ["type"] = "clear_annotations" }),
                "sql" => await SqlAsync(Str(args, "query")!, Int(args, "max_rows") ?? 100),
                _ => throw new McpException(-32602, $"Unknown tool: {name}"),
            };
            return ToolResult(text, isError: false);
        }
        catch (McpException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return ToolResult(ex.Message, isError: true);
        }
    }

    TraceServer Server => _server ?? throw new InvalidOperationException("No trace is open: call open_trace first.");

    async Task<string> OpenTraceAsync(string path, int port)
    {
        if (_server is not null)
            return $"Already serving {_server.ReportDirectory} at {_server.Url} (one trace per server).";

        var (report, parquet) = ViewCommand.ResolveReport(path, Console.Error);
        _server = await TraceServer.StartAsync(report, parquet, port);
        return $"Viewer: {_server.Url}\nGive this URL to the user (open it in a browser). Report: {report}\n{Summary()}";
    }

    string Summary()
    {
        var manifest = Server.Manifest;
        var sb = new StringBuilder();
        foreach (var thread in manifest["threads"]!.AsArray().Take(12))
            sb.AppendLine(CultureInfo.InvariantCulture, $"  tid {thread!["tid"]} {thread["name"]}: {thread["frames"]} frames, {thread["branches"]} branches, {(thread["end"]!.GetValue<double>() - thread["start"]!.GetValue<double>()) / 1e6:F2} ms");
        return $"Threads:\n{sb}";
    }

    string GetView()
    {
        var state = Server.LastState;
        if (state is null)
            return Server.ViewerCount == 0 ? $"No viewer is open. Ask the user to open {Server.Url}" : "The viewer has not reported its state yet.";
        return $"Viewers open: {Server.ViewerCount}\n{Describe(state)}";
    }

    string Describe(JsonObject state)
    {
        var sb = new StringBuilder();
        var view = state["view"];
        if (view is not null)
            sb.AppendLine(CultureInfo.InvariantCulture, $"Visible: {Ms(view["start"])} .. {Ms(view["end"])} ms since trace start ({view["nsPerPx"]?.GetValue<double>():G3} ns/px)");
        if (state["highlight"] is JsonValue highlight)
            sb.AppendLine($"Highlight: {highlight}");
        sb.AppendLine($"timeOrigin (perf ns at viewer time 0): {state["timeOrigin"]}");
        sb.AppendLine($"Selection: {(state["selection"] is JsonObject s ? s.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) : "none")}");
        return sb.ToString();
    }

    static string Ms(JsonNode? ns) => ns is null ? "?" : (ns.GetValue<double>() / 1e6).ToString("F6", CultureInfo.InvariantCulture);

    async Task<string> WaitAsync(int timeoutSeconds, CancellationToken cancellationToken)
    {
        var message = await Server.WaitForMessageAsync(TimeSpan.FromSeconds(timeoutSeconds), cancellationToken);
        if (message is null)
            return $"No message from the user in {timeoutSeconds}s (viewers open: {Server.ViewerCount}). Call wait_for_user_message again to keep listening.";

        var state = message["state"] as JsonObject;
        return $"User: {message["text"]}\n\n{(state is null ? string.Empty : Describe(state))}";
    }

    string Send(JsonObject command)
    {
        var viewers = Server.Broadcast(command);
        return viewers == 0 ? $"No viewer is open; the user must open {Server.Url}" : $"Sent to {viewers} viewer(s).";
    }

    string ShowFrame(uint frameId)
    {
        var frame = Server.FindFrame(frameId) ?? throw new InvalidOperationException($"Frame {frameId} not found in the report.");
        var names = JsonNode.Parse(File.ReadAllText(Path.Combine(Server.ReportDirectory, "data", "names.json")))!.AsArray();
        var sent = Send(new JsonObject
        {
            ["type"] = "select", ["frameId"] = frameId, ["tid"] = frame.Tid, ["start"] = frame.Start,
            ["duration"] = frame.Duration, ["depth"] = frame.Depth,
        });
        return $"{names[(int)frame.NameId]} on tid {frame.Tid} at {frame.Start / 1e6:F6} ms (viewer time), {frame.Duration:F0} ns, depth {frame.Depth}. {sent}";
    }

    double Time(JsonObject args, string name)
    {
        var value = args[name]?.GetValue<double>() ?? throw new McpException(-32602, $"Missing {name}");
        if (args["perf_clock"]?.GetValue<bool>() == true)
            value -= Server.Manifest["timeOrigin"]!.GetValue<double>();
        return value;
    }

    async Task<string> SqlAsync(string query, int maxRows)
    {
        var parquet = Server.ParquetDirectory ?? throw new InvalidOperationException("The parquet directory of this report is unknown (open it from the parquet or record directory).");
        await _sqlGate.WaitAsync();
        try
        {
            if (_sql is null)
            {
                _sql = new DuckDBConnection("DataSource=:memory:");
                _sql.Open();
                using var setup = _sql.CreateCommand();
                setup.CommandText = $"SET file_search_path = '{parquet.Replace("'", "''")}';\n" +
                                    File.ReadAllText(Path.Combine(parquet, "views.sql"));
                setup.ExecuteNonQuery();
            }

            using var command = _sql.CreateCommand();
            command.CommandText = query;
            using var reader = command.ExecuteReader();
            return FormatTable(reader, Math.Clamp(maxRows, 1, 5000));
        }
        finally
        {
            _sqlGate.Release();
        }
    }

    static string FormatTable(DbDataReader reader, int maxRows)
    {
        var sb = new StringBuilder();
        var columns = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToArray();
        sb.AppendLine(string.Join(" | ", columns));
        sb.AppendLine(string.Join("-|-", columns.Select(static c => new string('-', Math.Max(3, c.Length)))));
        var rows = 0;
        while (reader.Read())
        {
            if (rows++ >= maxRows)
            {
                sb.AppendLine($"… (more rows; raise max_rows or add LIMIT)");
                break;
            }

            sb.AppendLine(string.Join(" | ", Enumerable.Range(0, reader.FieldCount).Select(i => reader.IsDBNull(i) ? "NULL" : Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture))));
        }

        if (rows == 0)
            sb.AppendLine("(no rows)");
        return sb.ToString();
    }

    static JsonObject ToolResult(string text, bool isError) => new()
    {
        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
        ["isError"] = isError,
    };

    static JsonObject Tool(string name, string description, JsonObject properties, params string[] required) => new()
    {
        ["name"] = name,
        ["description"] = description,
        ["inputSchema"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = properties,
            ["required"] = new JsonArray(required.Select(static r => (JsonNode?)r).ToArray()),
        },
    };

    static JsonObject Props(params (string Name, string Type, string Description)[] properties)
    {
        var result = new JsonObject();
        foreach (var (name, type, description) in properties)
            result[name] = new JsonObject { ["type"] = type, ["description"] = description };
        return result;
    }

    static string? Str(JsonObject args, string name) => args[name]?.GetValue<string>();

    static int? Int(JsonObject args, string name)
        => args[name] is JsonValue v ? (v.TryGetValue<int>(out var i) ? i : (int)v.GetValue<double>()) : null;

    sealed class McpException(int code, string message) : Exception(message)
    {
        public int Code { get; } = code;
    }
}
