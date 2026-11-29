using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;

namespace CLI.Viewer;

/// <summary>
/// Serves a report (viewer + data, with HTTP range requests) and the live channel between the viewer in the
/// user's browser and the user's agent (MCP tools in <see cref="McpServer"/>).
/// </summary>
sealed class TraceServer : IAsyncDisposable
{
    readonly WebApplication _app;
    readonly ConcurrentDictionary<Guid, Channel<string>> _clients = new();
    readonly Channel<JsonObject> _messages = Channel.CreateUnbounded<JsonObject>();
    int _waitingAgents;

    public string ReportDirectory { get; }
    public string? ParquetDirectory { get; }
    public string Url { get; private set; } = string.Empty;
    public JsonObject? LastState { get; private set; }
    public JsonObject Manifest { get; }
    public int ViewerCount => _clients.Count;
    public McpServer Mcp { get; }

    TraceServer(string reportDirectory, string? parquetDirectory, int port, bool publicBind)
    {
        ReportDirectory = reportDirectory;
        ParquetDirectory = parquetDirectory;
        Manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(reportDirectory, "data", "manifest.json")))!.AsObject();
        Mcp = new McpServer(this);

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls($"http://{(publicBind ? "0.0.0.0" : "127.0.0.1")}:{port}");
        _app = builder.Build();

        // The viewer may be embedded in a sandboxed iframe (origin "null", e.g. behind a reverse proxy that serves
        // apps that way): module scripts, fetch() with Range, POSTs and EventSource are then cross-origin requests.
        // The server only serves a local trace report, so allowing any origin is fine.
        _app.Use(async (context, next) =>
        {
            var headers = context.Response.Headers;
            headers.AccessControlAllowOrigin = "*";
            headers.AccessControlExposeHeaders = "Content-Range, Content-Length, Accept-Ranges";
            if (HttpMethods.IsOptions(context.Request.Method))
            {
                headers.AccessControlAllowMethods = "GET, POST, OPTIONS";
                headers.AccessControlAllowHeaders = context.Request.Headers.AccessControlRequestHeaders.ToString() is { Length: > 0 } requested ? requested : "Range, Content-Type";
                headers.AccessControlMaxAge = "86400";
                context.Response.StatusCode = StatusCodes.Status204NoContent;
                return;
            }

            await next(context);
        });

        _app.MapGet("/api/info", () => Results.Json(new JsonObject
        {
            ["live"] = true,
            ["report"] = ReportDirectory,
            ["parquet"] = ParquetDirectory,
            ["mcp"] = Url + "mcp",
        }, ViewerJson.Default.JsonObject));

        _app.MapPost("/api/state", async (HttpContext context) =>
        {
            LastState = (await JsonNode.ParseAsync(context.Request.Body))?.AsObject();
            return Results.NoContent();
        });

        _app.MapPost("/api/messages", async (HttpContext context) =>
        {
            var message = (await JsonNode.ParseAsync(context.Request.Body))?.AsObject() ?? [];
            message["receivedAt"] = DateTimeOffset.UtcNow.ToString("O");
            await _messages.Writer.WriteAsync(message);
            return Results.Json(new JsonObject { ["agentWaiting"] = Volatile.Read(ref _waitingAgents) > 0 }, ViewerJson.Default.JsonObject);
        });

        _app.MapGet("/api/events", async (HttpContext context) =>
        {
            context.Response.Headers.ContentType = "text/event-stream";
            context.Response.Headers.CacheControl = "no-cache";
            var id = Guid.NewGuid();
            var channel = Channel.CreateUnbounded<string>();
            _clients[id] = channel;
            try
            {
                await WriteEvent(context.Response, new JsonObject { ["type"] = "hello", ["clients"] = _clients.Count }.ToJsonString(), context.RequestAborted);
                while (!context.RequestAborted.IsCancellationRequested)
                {
                    using var keepAlive = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
                    keepAlive.CancelAfter(TimeSpan.FromSeconds(20));
                    try
                    {
                        var payload = await channel.Reader.ReadAsync(keepAlive.Token);
                        await WriteEvent(context.Response, payload, context.RequestAborted);
                    }
                    catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
                    {
                        await context.Response.WriteAsync(": keep-alive\n\n", context.RequestAborted);
                        await context.Response.Body.FlushAsync(context.RequestAborted);
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                _clients.TryRemove(id, out _);
            }
        });

        _app.MapPost("/mcp", async (HttpContext context) =>
        {
            var request = await JsonNode.ParseAsync(context.Request.Body);
            var response = request is null ? null : await Mcp.HandleAsync(request, context.RequestAborted);
            if (response is null)
                return Results.Accepted();
            return Results.Text(response.ToJsonString(), "application/json");
        });
        _app.MapGet("/mcp", () => Results.StatusCode(StatusCodes.Status405MethodNotAllowed));

        // Static report: index.html, viewer assets and data/*.bin (range requests are supported).
        var files = new PhysicalFileProvider(Path.GetFullPath(reportDirectory));
        _app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = files });
        _app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = files,
            ServeUnknownFileTypes = true,
            OnPrepareResponse = context => context.Context.Response.Headers.CacheControl = "no-cache",
        });
    }

    public static async Task<TraceServer> StartAsync(string reportDirectory, string? parquetDirectory, int port, bool publicBind = false)
    {
        var server = new TraceServer(reportDirectory, parquetDirectory, port, publicBind);
        await server._app.StartAsync();
        var address = server._app.Services.GetService(typeof(IServer)) is IServer s
            ? s.Features.Get<IServerAddressesFeature>()?.Addresses.FirstOrDefault()
            : null;
        server.Url = (address ?? $"http://127.0.0.1:{port}").Replace("0.0.0.0", "127.0.0.1").Replace("[::]", "127.0.0.1").TrimEnd('/') + "/";
        return server;
    }

    static async Task WriteEvent(HttpResponse response, string payload, CancellationToken cancellationToken)
    {
        await response.WriteAsync($"data: {payload}\n\n", cancellationToken);
        await response.Body.FlushAsync(cancellationToken);
    }

    /// <summary>Sends a command to every open viewer; returns how many received it.</summary>
    public int Broadcast(JsonObject command)
    {
        var payload = command.ToJsonString();
        foreach (var client in _clients.Values)
            client.Writer.TryWrite(payload);
        return _clients.Count;
    }

    /// <summary>Next message the user typed in the viewer's Agent tab, or null after the timeout.</summary>
    public async Task<JsonObject?> WaitForMessageAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _waitingAgents);
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(timeout);
            return await _messages.Reader.ReadAsync(cts.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            Interlocked.Decrement(ref _waitingAgents);
        }
    }

    /// <summary>Finds a frame by id in the report's frame files: (tid, start, duration, depth, nameId).</summary>
    public (uint Tid, double Start, double Duration, int Depth, uint NameId)? FindFrame(uint frameId)
    {
        const int recordSize = 32;
        var buffer = new byte[recordSize * 8192];
        foreach (var thread in Manifest["threads"]!.AsArray())
        {
            var path = Path.Combine(ReportDirectory, "data", thread!["frameFile"]!.GetValue<string>());
            using var stream = File.OpenRead(path);
            int read;
            while ((read = stream.ReadAtLeast(buffer, recordSize, throwOnEndOfStream: false)) >= recordSize)
            {
                for (var offset = 0; offset + recordSize <= read; offset += recordSize)
                {
                    var record = buffer.AsSpan(offset, recordSize);
                    if (BinaryPrimitives.ReadUInt32LittleEndian(record[20..]) != frameId)
                        continue;

                    return (thread["tid"]!.GetValue<uint>(),
                        BinaryPrimitives.ReadDoubleLittleEndian(record),
                        BinaryPrimitives.ReadDoubleLittleEndian(record[8..]),
                        BinaryPrimitives.ReadUInt16LittleEndian(record[28..]),
                        BinaryPrimitives.ReadUInt32LittleEndian(record[16..]));
                }

                var remainder = read % recordSize;
                if (remainder != 0)
                    stream.Seek(-remainder, SeekOrigin.Current);
            }
        }

        return null;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var client in _clients.Values)
            client.Writer.TryComplete();
        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    public Task WaitForShutdownAsync() => Microsoft.Extensions.Hosting.HostingAbstractionsHostExtensions.WaitForShutdownAsync(_app);
}

[System.Text.Json.Serialization.JsonSerializable(typeof(JsonObject))]
partial class ViewerJson : System.Text.Json.Serialization.JsonSerializerContext;
