using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;

var options = args.Chunk(2).ToDictionary(pair => pair[0], pair => pair[1]);
var pipeName = options["--pipe"];
var port = int.Parse(options.GetValueOrDefault("--port", "19528"));
var parentId = int.Parse(options["--parent"]);
var parentTicks = long.Parse(options["--parent-start"]);
var previewToken = options["--preview-token"];
if (previewToken.Length < 32) throw new ArgumentException("Preview token is too short.");
var staticClient = neo_bpsys_wpf.WebHosting.StaticClientVerifier.Verify(
    Path.Combine(AppContext.BaseDirectory, "wwwroot"), "scene3d-client-build-id",
    "/decoders/draco/draco_wasm_wrapper.js", "/decoders/draco/draco_decoder.wasm",
    "/decoders/basis/basis_transcoder.js", "/decoders/basis/basis_transcoder.wasm");
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    ContentRootPath = AppContext.BaseDirectory,
    WebRootPath = Path.Combine(AppContext.BaseDirectory, "wwwroot")
});
builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, port));
var app = builder.Build();
var state = new SceneState(options["--asset-root"]);
var stopping = app.Lifetime.ApplicationStopping;
app.Use(async (context, next) =>
{
    if (context.Request.Host.Port != port || context.Request.Host.Host is not ("127.0.0.1" or "localhost"))
    { context.Response.StatusCode = 403; return; }
    context.Response.Headers["Content-Security-Policy"] = "default-src 'self'; script-src 'self' 'wasm-unsafe-eval'; style-src 'self' 'unsafe-inline'; img-src 'self' data: blob:; worker-src 'self' blob:; connect-src 'self'; object-src 'none'; base-uri 'none'; frame-ancestors 'none'";
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers.CacheControl = "no-store";
    await next();
});
app.UseWebSockets();
app.UseStaticFiles();
app.MapGet("/health", () => Results.Json(new { ready = state.Ready, protocolVersion = 1, clientBuildId = staticClient.BuildId }));
app.MapGet("/scene-assets/{token}", (string token) => state.Asset(token));
app.MapGet("/scene3d/{mode}", (string mode) => mode is "preview" or "output"
    ? Results.File(Path.Combine(app.Environment.WebRootPath, "index.html"), "text/html") : Results.NotFound());
app.Map("/ws", async context =>
{
    if (!context.WebSockets.IsWebSocketRequest || context.Request.Headers.Origin != $"http://{context.Request.Host}")
    { context.Response.StatusCode = 403; return; }
    // 输出连接仅接收状态；编辑权限来自主程序生成的会话随机凭据。
    var editable = context.Request.Query["token"] == previewToken;
    using var socket = await context.WebSockets.AcceptWebSocketAsync();
    await state.AttachAsync(socket, editable, context.RequestAborted);
});
_ = Task.Run(async () =>
{
    try
    {
        using var parent = Process.GetProcessById(parentId);
        if (parent.StartTime.ToUniversalTime().Ticks != parentTicks) { app.Lifetime.StopApplication(); return; }
        await parent.WaitForExitAsync(stopping);
        app.Lifetime.StopApplication();
    }
    catch (OperationCanceledException) { }
    catch (ArgumentException) { app.Lifetime.StopApplication(); }
});
_ = Task.Run(async () =>
{
    while (!stopping.IsCancellationRequested)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(5000, stopping);
            using var reader = new StreamReader(pipe, Encoding.UTF8, false, 4096, true);
            await using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, true) { AutoFlush = true };
            await writer.WriteLineAsync("{\"type\":\"ready\",\"protocolVersion\":1}");
            using var session = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            var commands = Task.Run(async () =>
            {
                await foreach (var command in state.Commands.Reader.ReadAllAsync(session.Token))
                    await writer.WriteLineAsync(command.AsMemory(), session.Token);
            }, session.Token);
            try
            {
                while (await ReadLineAsync(reader, session.Token) is { } line)
                {
                    var message = JsonNode.Parse(line)?.AsObject() ?? throw new InvalidDataException("Invalid state.");
                    if (message["type"]?.GetValue<string>() == "shutdown" && message["protocolVersion"]?.GetValue<int>() == 1)
                    { app.Lifetime.StopApplication(); break; }
                    state.Apply(message);
                }
            }
            finally
            {
                session.Cancel();
                try { await commands; } catch (OperationCanceledException) { }
                state.Disconnect();
            }
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or System.Text.Json.JsonException or InvalidDataException)
        { Console.Error.WriteLine(ex.Message); }
        try { await Task.Delay(1000, stopping); } catch (OperationCanceledException) { break; }
    }
});
await app.RunAsync();

static async Task<string?> ReadLineAsync(StreamReader reader, CancellationToken token)
{
    // ReadLineAsync 无大小上限，按字符读取受限 IPC 帧，避免异常发送方耗尽内存。
    var result = new StringBuilder();
    var buffer = new char[1];
    while (await reader.ReadAsync(buffer.AsMemory(), token) > 0)
    {
        if (buffer[0] == '\n') return result.ToString();
        if (result.Length >= 4 * 1024 * 1024) throw new InvalidDataException("IPC frame exceeds 4 MiB.");
        result.Append(buffer[0]);
    }
    return null;
}

internal sealed class SceneState
{
    private readonly string _assetRoot;
    private Dictionary<string, string> _assets = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private readonly HashSet<Channel<string>> _clients = [];
    private JsonObject? _snapshot;
    private long _revision;
    internal SceneState(string assetRoot) => _assetRoot = Path.GetFullPath(assetRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
    internal bool Ready { get { lock (_gate) return _snapshot != null; } }
    internal Channel<string> Commands { get; } = Channel.CreateBounded<string>(new BoundedChannelOptions(32) { FullMode = BoundedChannelFullMode.DropOldest });

    internal void Disconnect()
    {
        lock (_gate)
        {
            _snapshot = null; _assets.Clear();
            while (Commands.Reader.TryRead(out _)) { }
        }
    }

    internal IResult Asset(string token)
    {
        lock (_gate)
        {
            if (!_assets.TryGetValue(token, out var path) || !IsSafeAsset(path)) return Results.NotFound();
            var contentType = Path.GetExtension(path).ToLowerInvariant() switch
            {
                ".gltf" => "model/gltf+json", ".glb" => "model/gltf-binary", ".png" => "image/png",
                ".jpg" or ".jpeg" => "image/jpeg", ".webp" => "image/webp", ".bmp" => "image/bmp", _ => "application/octet-stream"
            };
            return Results.File(path, contentType, enableRangeProcessing: true);
        }
    }

    private bool IsSafeAsset(string path)
    {
        if (!Path.GetFullPath(path).StartsWith(_assetRoot, StringComparison.OrdinalIgnoreCase) || !File.Exists(path)) return false;
        if (Path.GetExtension(path).ToLowerInvariant() is not (".glb" or ".gltf" or ".bin" or ".png" or ".jpg" or ".jpeg" or ".webp" or ".bmp" or ".ktx2")) return false;
        if (new FileInfo(path).Length > 512L * 1024 * 1024) return false;
        for (FileSystemInfo? entry = new FileInfo(path); entry != null; entry = entry is FileInfo file ? file.Directory : ((DirectoryInfo)entry).Parent)
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) return false;
        return true;
    }

    internal void Apply(JsonObject message)
    {
        lock (_gate)
        {
            if (message["protocolVersion"] is not JsonValue protocol || !protocol.TryGetValue<int>(out var version) || version != 1)
                throw new InvalidDataException("Unsupported protocol.");
            if (message["revision"] is not JsonValue revisionValue || !revisionValue.TryGetValue<long>(out var revision) || revision <= 0 ||
                message["type"] is not JsonValue typeValue || !typeValue.TryGetValue<string>(out var type) || type is not ("snapshot" or "update") ||
                message["state"] is not JsonObject sections || (_snapshot != null && revision <= _revision) || (type == "update" && _snapshot == null))
                throw new InvalidDataException("Expected a valid snapshot or newer update.");
            var nextAssets = _assets;
            if (message.ContainsKey("assets") && message["assets"] is not JsonObject) throw new InvalidDataException("Invalid asset manifest.");
            if (message["assets"] is JsonObject manifest)
            {
                if (manifest.Count > 4096) throw new InvalidDataException("Too many assets.");
                var assets = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var item in manifest)
                {
                    if (item.Key.Length is < 16 or > 128 || item.Key.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-'))
                        throw new InvalidDataException("Invalid asset token.");
                    if (item.Value is not JsonValue pathValue || !pathValue.TryGetValue<string>(out var assetPath) || string.IsNullOrWhiteSpace(assetPath))
                        throw new InvalidDataException("Invalid asset path.");
                    var path = Path.GetFullPath(assetPath);
                    if (!IsSafeAsset(path)) throw new InvalidDataException("Asset is outside the authorized root or unsupported.");
                    assets.Add(item.Key, path);
                }
                nextAssets = assets;
            }
            var next = type == "snapshot" ? (JsonObject)sections.DeepClone() : (JsonObject)_snapshot!.DeepClone();
            if (type == "update") foreach (var section in sections) next[section.Key] = section.Value?.DeepClone();
            _snapshot = next;
            _assets = nextAssets;
            _revision = revision;
            var delta = new JsonObject
            {
                ["type"] = type, ["protocolVersion"] = 1, ["revision"] = revision,
                ["serverTime"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), ["state"] = message["state"]!.DeepClone()
            }.ToJsonString();
            foreach (var client in _clients)
            {
                // 队列已有待发送帧时用完整快照替换，避免慢客户端丢失增量。
                var missed = client.Reader.TryRead(out _);
                client.Writer.TryWrite(missed ? Snapshot() : delta);
            }
        }
    }

    private string Snapshot() => new JsonObject
    {
        ["type"] = "snapshot", ["protocolVersion"] = 1, ["revision"] = _revision,
        ["serverTime"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), ["state"] = _snapshot?.DeepClone()
    }.ToJsonString();

    internal async Task AttachAsync(WebSocket socket, bool editable, CancellationToken token)
    {
        var queue = Channel.CreateBounded<string>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest });
        lock (_gate) { _clients.Add(queue); if (_snapshot != null) queue.Writer.TryWrite(Snapshot()); }
        using var session = CancellationTokenSource.CreateLinkedTokenSource(token);
        var sending = Task.Run(async () =>
        {
            await foreach (var payload in queue.Reader.ReadAllAsync(session.Token))
                await socket.SendAsync(Encoding.UTF8.GetBytes(payload), WebSocketMessageType.Text, true, session.Token);
        }, session.Token);
        _ = sending.ContinueWith(_ => session.Cancel(), CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        try
        {
            var buffer = new byte[16384];
            while (!session.IsCancellationRequested)
            {
                var received = await socket.ReceiveAsync(buffer.AsMemory(), session.Token);
                if (received.MessageType == WebSocketMessageType.Close) break;
                if (!editable || !received.EndOfMessage || received.MessageType != WebSocketMessageType.Text) break;
                var command = JsonNode.Parse(buffer.AsSpan(0, received.Count))?.AsObject();
                if (command?["type"]?.GetValue<string>() is not ("camera" or "transform" or "select")) break;
                lock (_gate) { if (_snapshot != null) Commands.Writer.TryWrite(command.ToJsonString()); }
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or System.Text.Json.JsonException or InvalidOperationException) { }
        finally
        {
            lock (_gate) _clients.Remove(queue);
            session.Cancel();
            try { await sending; } catch (Exception ex) when (ex is WebSocketException or OperationCanceledException) { }
        }
    }
}
