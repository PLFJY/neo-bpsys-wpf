using Microsoft.Extensions.FileProviders;
using System.Security.Cryptography;
using neo_bpsys_wpf.WebRenderer.Host;
using neo_bpsys_wpf.WebRenderer.Protocol;
using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;

var settings = SidecarSettings.Parse(args);
using var cancellation = new CancellationTokenSource();
try
{
    var staticRoot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
    var client = StaticClientVerifier.Verify(staticRoot);
    var builder = WebApplication.CreateBuilder(args);
    builder.WebHost.ConfigureKestrel(options => options.Listen(settings.Address, settings.Port));
    builder.Services.AddSingleton<RemoteAssetAddressPolicy>();
    builder.Services.AddHttpClient("RemoteAssets", client => client.Timeout = Timeout.InfiniteTimeSpan)
        .ConfigurePrimaryHttpMessageHandler(() =>
        {
            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                ConnectTimeout = TimeSpan.FromSeconds(5),
                // Respect the OS proxy and routing table. This is required for Clash TUN/Fake-IP
                // and keeps sidecar traffic consistent with browser/WPF networking.
                UseProxy = true
            };
            // 无系统代理时，把 DNS 解析与 TCP 连接合并到同一次解析结果，防止 DNS 重绑定绕过地址校验。
            // 配置系统代理时连接目标是代理，源站解析由代理完成，客户端无法固定源站 IP，
            // 此时仍保留每次请求（含重定向）的地址预校验。
            if (!RemoteAssetAddressPolicy.IsSystemProxyConfigured())
                handler.ConnectCallback = RemoteAssetAddressPolicy.ConnectPinnedAsync;
            return handler;
        });
    builder.Services.AddSingleton<RemoteAssetFetcher>();
    var app = builder.Build();
    var state = new WebRendererHostState(settings, client.BuildId,
        app.Services.GetRequiredService<RemoteAssetFetcher>());
    state.Start(cancellation.Token);
    state.ShutdownRequested += (_, _) => app.Lifetime.StopApplication();
    app.Use(async (context, next) =>
    {
        // 拒绝 DNS 重绑定：攻击者页面把任意域名解析到本机回环地址时，Host 头仍是外部域名。
        // 只接受 localhost、本机网卡地址或显式配置的监听地址，数据路由与 /ws 一视同仁。
        if (!SidecarRequestHostPolicy.IsAllowed(context.Request.Host.Host, settings.Address))
        {
            context.Response.StatusCode = StatusCodes.Status421MisdirectedRequest;
            return;
        }

        // 非回环监听（局域网模式）必须携带启动时生成的访问令牌：
        // 局域网内任何人都能访问该端口，仅靠 Host/Origin 校验不足以保护实时布局数据。
        if (!string.IsNullOrEmpty(context.Request.Path.Value)
            && (context.Request.Path.StartsWithSegments("/api") || context.Request.Path.StartsWithSegments("/ws"))
            && !SidecarAccessTokenPolicy.IsAuthorized(context, settings.Token))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        // 本地页面只加载自身资源：禁止外部脚本、插件对象与被嵌入，降低布局文本被注入后的影响面。
        context.Response.Headers["Content-Security-Policy"] =
            "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; " +
            "img-src 'self' data: blob:; font-src 'self' data:; worker-src 'self'; " +
            "connect-src 'self' ws: wss:; object-src 'none'; base-uri 'none'; " +
            "form-action 'none'; frame-ancestors 'none'";
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        context.Response.Headers["X-Frame-Options"] = "DENY";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        if (context.Request.Path == "/" || context.Request.Path == "/index.html" || context.Request.Path.StartsWithSegments("/render"))
            context.Response.Headers.CacheControl = "no-store";
        else if (context.Request.Path.StartsWithSegments("/assets") &&
                 (context.Request.Path.Value?.EndsWith(".js", StringComparison.OrdinalIgnoreCase) == true || context.Request.Path.Value?.EndsWith(".css", StringComparison.OrdinalIgnoreCase) == true))
            context.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
        await next();
    });
    app.UseWebSockets();
    app.UseStaticFiles(new StaticFileOptions { FileProvider = new PhysicalFileProvider(staticRoot) });
    app.MapGet("/health", () => Results.Json(state.Health()));
    app.MapGet("/", () => Results.File(client.IndexPath, "text/html"));
    app.MapGet("/render/{encodedFullWindowType}", (string encodedFullWindowType) => state.Render(encodedFullWindowType, client.IndexPath));
    app.MapGet("/api/windows", () => state.Windows());
    app.MapGet("/api/bootstrap/{encodedFullWindowType}", (string encodedFullWindowType) => state.Bootstrap(encodedFullWindowType));
    app.MapGet("/bpui-assets/{resourceToken}", (string resourceToken) => state.Asset(resourceToken));
    app.MapGet("/runtime-assets/{token}", (string token, HttpContext context) => state.RuntimeAsset(token, context));
    app.MapGet("/remote-assets/{token}", (string token, HttpContext context) => state.RemoteAsset(token, context));
    app.Map("/ws", async context =>
    {
        if (!context.WebSockets.IsWebSocketRequest) { context.Response.StatusCode = StatusCodes.Status400BadRequest; return; }
        // WebSocket 不受同源策略保护，必须校验握手 Origin，拒绝被恶意网页跨站读取实时数据。
        if (!WebSocketOriginPolicy.IsAllowed(context.Request.Headers.Origin, settings.Address, settings.Port))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        await state.AttachAsync(socket, context.RequestAborted);
        await state.WaitForCloseAsync(socket, context.RequestAborted);
    });
    app.Lifetime.ApplicationStopping.Register(cancellation.Cancel);
    _ = StopWhenParentExitsAsync(settings.ParentProcessId, settings.ParentProcessStartTicks, app.Lifetime, cancellation.Token);
    await app.RunAsync(cancellation.Token);
}
catch (Exception ex) { Console.Error.WriteLine($"Web Renderer sidecar failed: {ex}"); Environment.ExitCode = 1; }

static async Task StopWhenParentExitsAsync(int parentProcessId, long parentProcessStartTicks, IHostApplicationLifetime lifetime, CancellationToken cancellationToken)
{
    try
    {
        using var parent = Process.GetProcessById(parentProcessId);
        if (parent.StartTime.ToUniversalTime().Ticks != parentProcessStartTicks)
        {
            Console.Error.WriteLine("Web Renderer parent PID identity no longer matches; stopping sidecar.");
            lifetime.StopApplication();
            return;
        }
        await parent.WaitForExitAsync(cancellationToken);
        lifetime.StopApplication();
    }
    catch (ArgumentException) { lifetime.StopApplication(); }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
}

internal sealed record SidecarSettings(string PipeName, int ParentProcessId, long ParentProcessStartTicks, IPAddress Address, int Port, string PluginVersion, string Token)
{
    public static SidecarSettings Parse(string[] args)
    {
        string? pipe = null; var parentProcessId = 0; long parentProcessStartTicks = 0; var address = "127.0.0.1"; var port = 19527; var pluginVersion = "unknown"; var token = string.Empty;
        for (var index = 0; index < args.Length; index++)
        {
            if (index + 1 >= args.Length) continue;
            switch (args[index]) { case "--pipe": pipe = args[++index]; break; case "--parent-pid": parentProcessId = int.Parse(args[++index], System.Globalization.CultureInfo.InvariantCulture); break; case "--parent-start-ticks": parentProcessStartTicks = long.Parse(args[++index], System.Globalization.CultureInfo.InvariantCulture); break; case "--address": address = args[++index]; break; case "--port": port = int.Parse(args[++index], System.Globalization.CultureInfo.InvariantCulture); break; case "--plugin-version": pluginVersion = args[++index]; break; case "--token": token = args[++index]; break; }
        }
        if (string.IsNullOrWhiteSpace(pipe) || parentProcessId <= 0 || parentProcessStartTicks <= 0 || !IPAddress.TryParse(address, out var parsedAddress) || parsedAddress.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork || port is < 1 or > 65535) throw new ArgumentException("Invalid Web Renderer sidecar arguments.");
        return new(pipe, parentProcessId, parentProcessStartTicks, parsedAddress, port, pluginVersion, token);
    }
}

/// <summary>
/// sidecar 的 Host 校验：本机 Kestrel 只应服务 localhost、本机网卡地址或显式配置的监听地址。
/// 这样即便恶意域名被解析到 127.0.0.1，浏览器发出的 Host 头也会被拒绝（DNS 重绑定防护）。
/// </summary>
internal static class SidecarRequestHostPolicy
{
    // 网卡地址会随 VPN 连接、网线插拔和 DHCP 续租变化。缓存带 TTL 并在网络地址变化时失效，
    // 避免进程启动后新接入的本机地址被永久判为“非本机”，让局域网 OBS 页面无法连接。
    private static readonly TimeSpan LocalAddressTtl = TimeSpan.FromSeconds(30);
    private static readonly object LocalAddressGate = new();
    private static HashSet<string>? _localAddresses;
    private static DateTimeOffset _localAddressesRefreshedAt;
    private static int _networkChangeSubscribed;
    private static long _localAddressGeneration;

    /// <summary>时钟；测试可替换为手动时钟以验证 TTL 过期刷新。</summary>
    internal static TimeProvider Clock { get; set; } = TimeProvider.System;

    /// <summary>本机地址已重新枚举的次数（测试用）。</summary>
    internal static long LocalAddressGeneration => Interlocked.Read(ref _localAddressGeneration);

    /// <summary>
    /// 判断请求 Host 是否允许访问 sidecar。
    /// </summary>
    /// <param name="host"><c>Host</c> 请求头中的主机名（不含端口）。</param>
    /// <param name="listenAddress">sidecar 监听地址。</param>
    /// <returns>允许时返回 <see langword="true"/>。</returns>
    public static bool IsAllowed(string? host, IPAddress listenAddress)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;

        if (IPAddress.TryParse(host.Trim('[', ']'), out var parsed))
        {
            if (IPAddress.IsLoopback(parsed)) return true;
            if (!listenAddress.Equals(IPAddress.Any) && !listenAddress.Equals(IPAddress.IPv6Any)
                && parsed.Equals(listenAddress))
                return true;
            return GetLocalAddresses().Contains(parsed.ToString());
        }

        return IsLocalHostName(host);
    }

    /// <summary>
    /// 判断主机名是否指向本机（localhost 或本机网卡地址的字面量）。
    /// </summary>
    /// <param name="host">主机名。</param>
    /// <returns>指向本机时返回 <see langword="true"/>。</returns>
    public static bool IsLocalHostName(string host)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)) return true;
        return IPAddress.TryParse(host.Trim('[', ']'), out var parsed) && GetLocalAddresses().Contains(parsed.ToString());
    }

    /// <summary>清空本机地址缓存；下次判定时重新枚举网卡。</summary>
    internal static void InvalidateLocalAddressCache()
    {
        lock (LocalAddressGate)
        {
            _localAddresses = null;
        }
    }

    /// <summary>返回当前缓存的本机地址快照（测试用）。</summary>
    /// <returns>本机地址字符串集合。</returns>
    internal static IReadOnlyCollection<string> SnapshotLocalAddresses()
    {
        lock (LocalAddressGate)
        {
            return GetLocalAddressesCore();
        }
    }

    private static HashSet<string> GetLocalAddresses()
    {
        lock (LocalAddressGate)
        {
            return GetLocalAddressesCore();
        }
    }

    private static HashSet<string> GetLocalAddressesCore()
    {
        EnsureNetworkChangeSubscription();
        var now = Clock.GetUtcNow();
        if (_localAddresses is not null && now - _localAddressesRefreshedAt < LocalAddressTtl)
            return _localAddresses;

        _localAddresses = LoadLocalAddresses();
        _localAddressesRefreshedAt = now;
        Interlocked.Increment(ref _localAddressGeneration);
        return _localAddresses;
    }

    private static void EnsureNetworkChangeSubscription()
    {
        if (Interlocked.Exchange(ref _networkChangeSubscribed, 1) == 1)
            return;

        try
        {
            System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged += (_, _) => InvalidateLocalAddressCache();
        }
        catch (Exception ex) when (ex is PlatformNotSupportedException or InvalidOperationException)
        {
            // 订阅失败时仍依赖 TTL 刷新，不影响功能。
        }
    }

    private static HashSet<string> LoadLocalAddresses()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
                    set.Add(unicast.Address.ToString());
            }
        }
        catch (System.Net.NetworkInformation.NetworkInformationException)
        {
            // 取不到网卡信息时退化为仅允许 localhost / 配置地址，宁可失败关闭。
        }

        return set;
    }
}

/// <summary>
/// sidecar 访问令牌校验：非回环监听时要求 <c>X-Bpsys-Token</c> 请求头或 <c>?token=</c> 查询参数匹配。
/// WebSocket 握手无法设置自定义头，浏览器端统一使用查询参数。
/// </summary>
internal static class SidecarAccessTokenPolicy
{
    /// <summary>
    /// 判断请求是否携带正确的访问令牌。
    /// </summary>
    /// <param name="context">当前 HTTP 上下文。</param>
    /// <param name="token">sidecar 启动时生成的令牌；为空表示不启用令牌校验。</param>
    /// <returns>令牌正确或未启用校验时返回 <see langword="true"/>。</returns>
    public static bool IsAuthorized(HttpContext context, string token)
    {
        if (string.IsNullOrEmpty(token)) return true;
        // 本机浏览器/本机采集器不需要令牌：回环地址等价于本机身份，局域网客户端才需要。
        var remote = context.Connection.RemoteIpAddress;
        if (remote is not null && IPAddress.IsLoopback(remote)) return true;
        var provided = context.Request.Headers["X-Bpsys-Token"].ToString();
        if (string.IsNullOrEmpty(provided)) provided = context.Request.Query["token"].ToString();
        if (string.IsNullOrEmpty(provided)) return false;
        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(provided), Encoding.UTF8.GetBytes(token));
    }
}

/// <summary>
/// 校验 WebSocket 握手 Origin，阻止任意网页跨站连接本地 sidecar 读取实时数据。
/// 非浏览器客户端不发送 Origin，保持放行；浏览器 Origin 必须与 sidecar 监听地址和端口一致。
/// </summary>
internal static class WebSocketOriginPolicy
{
    /// <summary>
    /// 判断指定 Origin 是否允许连接。
    /// </summary>
    /// <param name="origin">握手请求的 Origin 头；缺失或空白时视为非浏览器客户端。</param>
    /// <param name="listenAddress">sidecar 监听地址。</param>
    /// <param name="port">sidecar 监听端口。</param>
    /// <returns>允许连接时返回 <see langword="true"/>。</returns>
    public static bool IsAllowed(string? origin, IPAddress listenAddress, int port)
    {
        if (string.IsNullOrWhiteSpace(origin)) return true;
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var parsed)) return false;
        if (parsed.Scheme is not ("http" or "https") || parsed.Port != port) return false;

        // 通配绑定（局域网模式）下页面可能通过任意本机地址访问；仍要求目标主机是本机地址，
        // 否则任意站点（只要端口相同）都能连上 /ws 读取实时布局数据。
        if (listenAddress.Equals(IPAddress.Any) || listenAddress.Equals(IPAddress.IPv6Any))
            return SidecarRequestHostPolicy.IsLocalHostName(parsed.DnsSafeHost);

        var host = parsed.DnsSafeHost;
        if (string.Equals(host, listenAddress.ToString(), StringComparison.OrdinalIgnoreCase)) return true;
        if (!IPAddress.IsLoopback(listenAddress)) return false;

        return string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
               || IPAddress.TryParse(host, out var parsedHost) && IPAddress.IsLoopback(parsedHost);
    }
}

internal sealed class WebRendererHostState(SidecarSettings settings, string clientBuildId,
    RemoteAssetFetcher? remoteAssets = null)
{
    private readonly object _gate = new();
    private readonly List<WebSocket> _sockets = [];
    private readonly Channel<WebRendererOutbound> _outbound = Channel.CreateUnbounded<WebRendererOutbound>(new UnboundedChannelOptions { SingleReader = true });
    private long _sequence;
    private long _lastInboundSequence;
    private bool _connected;
    private WebRendererLifecycleState _state = WebRendererLifecycleState.WaitingForPipe;
    private string? _errorCode;
    private string? _errorMessage;
    private string _hostVersion = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";
    private long _generation;
    private JsonDocument? _bootstrap;
    private JsonDocument? _localization;
    private long _localizationRevision;
    private JsonDocument? _runtime;
    private long _runtimeGeneration;
    private long _runtimeSequence;

    /// <summary>主程序通过 IPC 请求 sidecar 完整停止时发生。</summary>
    public event EventHandler? ShutdownRequested;

    public void Start(CancellationToken cancellationToken) => _ = RunConnectionLoopAsync(cancellationToken);

    public object Health()
    {
        lock (_gate) return new { protocolVersion = WebRendererIpcProtocol.Version, status = _state.ToString(), ipcStatus = _connected ? "connected" : "IpcUnavailable", generation = _generation, localizationRevision = _localizationRevision, errorCode = _errorCode, errorMessage = _errorMessage, hostVersion = _hostVersion, pluginVersion = settings.PluginVersion, clientBuildId, activePackageId = ActivePackageIdLocked(), windowCount = WindowCountLocked(), listenAddress = settings.Address.ToString(), port = settings.Port };
    }

    public IResult Windows()
    {
        lock (_gate)
        {
            if (!_connected) return Problem("IpcUnavailable", "Named-pipe IPC is not connected.");
            if (_state == WebRendererLifecycleState.Faulted) return Problem(_errorCode ?? "BootstrapFailed", _errorMessage ?? "Bootstrap failed.");
            if (_state != WebRendererLifecycleState.Ready || _bootstrap is null) return Problem("BootstrapPending", "Web Renderer is waiting for the host layout bootstrap.");
            return Results.Json(WindowsLocked());
        }
    }

    public IResult Render(string encoded, string indexPath)
    {
        lock (_gate)
        {
            if (!_connected || _state != WebRendererLifecycleState.Ready || _bootstrap is null)
                return Results.Content("<!doctype html><title>Web Renderer</title><main>正在等待主程序布局数据。</main>", "text/html", Encoding.UTF8, StatusCodes.Status503ServiceUnavailable);
            var window = FindWindowLocked(encoded);
            if (window is null) return Results.NotFound(new { error = "UnknownWindow" });
            return window.Value.GetProperty("Layout").ValueKind == JsonValueKind.Null
                ? Results.Conflict(new { error = "LayoutUnavailable" })
                : Results.File(indexPath, "text/html");
        }
    }

    public IResult Bootstrap(string encoded)
    {
        lock (_gate)
        {
            if (!_connected) return Problem("IpcUnavailable", "Named-pipe IPC is not connected.");
            if (_state == WebRendererLifecycleState.Faulted) return Problem(_errorCode ?? "BootstrapFailed", _errorMessage ?? "Bootstrap failed.");
            if (_state != WebRendererLifecycleState.Ready || _bootstrap is null) return Problem("BootstrapPending", "Web Renderer is waiting for the host layout bootstrap.");
            var window = FindWindowLocked(encoded);
            if (window is null) return Results.NotFound(new { error = "UnknownWindow" });
            var node = JsonNode.Parse(window.Value.GetRawText()) as JsonObject;
            if (node is null) return Results.Problem("Bootstrap window is not an object.");
            if (_localization is not null) node["Localization"] = JsonNode.Parse(_localization.RootElement.GetRawText());
            return Results.Json(node);
        }
    }

    public IResult Asset(string token)
    {
        if (token.Length != 48 || token.Any(character => !Uri.IsHexDigit(character))) return Results.NotFound();
        JsonElement asset;
        lock (_gate)
        {
            if (_bootstrap is null || !_bootstrap.RootElement.GetProperty("Assets").TryGetProperty(token, out asset)) return Results.NotFound();
            asset = asset.Clone();
        }
        var contentType = asset.GetProperty("ContentType").GetString() ?? "application/octet-stream";
        if (asset.TryGetProperty("Data", out var data) && data.ValueKind == JsonValueKind.String) return Results.File(Convert.FromBase64String(data.GetString()!), contentType);
        var path = asset.TryGetProperty("FilePath", out var value) ? value.GetString() : null;
        return string.IsNullOrWhiteSpace(path) || !File.Exists(path) ? Results.NotFound() : Results.File(path, contentType);
    }

    /// <summary>返回由插件注册的动态图片；token 只能定位受控临时缓存。</summary>
    public IResult RuntimeAsset(string token, HttpContext context)
    {
        if (token.Length != 64 || token.Any(character => !Uri.IsHexDigit(character))) return Results.NotFound();
        var path = Path.Combine(Path.GetTempPath(), "neo-bpsys-wpf-web-runtime-assets", token.ToLowerInvariant() + ".png");
        if (!File.Exists(path)) return Results.NotFound();
        context.Response.Headers.CacheControl = "public,max-age=31536000,immutable";
        return Results.File(path, "image/png", enableRangeProcessing: false);
    }

    /// <summary>返回当前 generation 已授权并完成缓存的远程图片。</summary>
    public IResult RemoteAsset(string token, HttpContext context)
    {
        long generation;
        lock (_gate) generation = _generation;
        if (remoteAssets is null || !remoteAssets.TryGet(token, generation, out var entry))
            return Results.NotFound();
        context.Response.Headers.CacheControl = "public,max-age=31536000,immutable";
        return Results.File(entry.Bytes, entry.ContentType, enableRangeProcessing: false);
    }

    private async Task RunConnectionLoopAsync(CancellationToken cancellationToken)
    {
        var delay = TimeSpan.FromMilliseconds(250);
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await using var pipe = new NamedPipeClientStream(".", settings.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                Console.Error.WriteLine("Web Renderer IPC connecting to host.");
                await pipe.ConnectAsync(cancellationToken);
                lock (_gate) { _connected = true; _lastInboundSequence = 0; }
                Console.Error.WriteLine("Web Renderer pipe connected.");
                using var session = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var writer = Task.Run(() => WriteLoopAsync(pipe, session.Token), session.Token);
                await QueueAsync(WebRendererIpcProtocol.SidecarReady, new { hostVersion = _hostVersion }, cancellationToken);
                await ReadLoopAsync(pipe, session.Token);
                session.Cancel(); _outbound.Writer.TryWrite(WebRendererOutbound.Flush());
                try { await writer; } catch (OperationCanceledException) { }
                delay = TimeSpan.FromMilliseconds(250);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
            catch (Exception ex) { Console.Error.WriteLine($"Web Renderer IPC disconnected: {ex.Message}"); }
            lock (_gate) { _connected = false; if (_state != WebRendererLifecycleState.Stopping) _state = WebRendererLifecycleState.WaitingForPipe; }
            await BroadcastAsync(new { type = "status", payload = Health() });
            await Task.Delay(delay, cancellationToken);
            delay = TimeSpan.FromMilliseconds(Math.Min(delay.TotalMilliseconds * 2, 5000));
        }
    }

    private async Task ReadLoopAsync(Stream pipe, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(pipe, new UTF8Encoding(false), false, 1024, leaveOpen: true);
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            var message = JsonSerializer.Deserialize<WebRendererIpcMessage>(line);
            if (message is null || !AcceptInbound(message)) continue;
            switch (message.Type)
            {
                case WebRendererIpcProtocol.HostHello:
                    if (message.Payload.TryGetProperty("hostVersion", out var version)) _hostVersion = version.GetString() ?? _hostVersion;
                    Console.Error.WriteLine("Web Renderer host.hello received.");
                    break;
                case WebRendererIpcProtocol.SessionState:
                    ApplySessionState(message.Payload);
                    break;
                case WebRendererIpcProtocol.BootstrapReplace:
                    await ApplyBootstrapAsync(message.Payload, cancellationToken);
                    break;
                case WebRendererIpcProtocol.LocalizationReplace:
                    await ApplyLocalizationAsync(message.Payload, cancellationToken);
                    break;
                case WebRendererIpcProtocol.BootstrapFailed:
                    ApplyBootstrapFailure(message.Payload);
                    break;
                case WebRendererIpcProtocol.RuntimeSnapshot:
                    if (!TryApplyRuntime(message.Payload, true, out var runtimeFailure)) { Console.Error.WriteLine($"Web Renderer runtime rejected: {runtimeFailure}"); break; }
                    await BroadcastAsync(new { type = "snapshot", payload = message.Payload });
                    break;
                case WebRendererIpcProtocol.RuntimeBindingPatch:
                    if (!TryApplyRuntime(message.Payload, false, out runtimeFailure)) { Console.Error.WriteLine($"Web Renderer runtime rejected: {runtimeFailure}"); break; }
                    await BroadcastAsync(new { type = "bindingPatch", payload = message.Payload }); break;
                case WebRendererIpcProtocol.RemoteAssetFetch:
                    var request = message.Payload.Deserialize<WebRemoteAssetFetch>();
                    if (request is not null) _ = HandleRemoteAssetFetchAsync(request, cancellationToken);
                    break;
                case WebRendererIpcProtocol.BehaviorEvent:
                    await BroadcastAsync(new { type = "behavior.event", payload = message.Payload }); break;
                case WebRendererIpcProtocol.TransitionPrepare or WebRendererIpcProtocol.TransitionCommitted or WebRendererIpcProtocol.TransitionCancel:
                    await BroadcastAsync(new { type = message.Type, payload = message.Payload }); break;
                case WebRendererIpcProtocol.Shutdown:
                    lock (_gate) _state = WebRendererLifecycleState.Stopping;
                    ShutdownRequested?.Invoke(this, EventArgs.Empty);
                    return;
            }
        }
    }

    private bool AcceptInbound(WebRendererIpcMessage message)
    {
        lock (_gate)
        {
            if (message.ProtocolVersion != WebRendererIpcProtocol.Version || message.Sequence <= _lastInboundSequence) { Console.Error.WriteLine($"Web Renderer IPC rejected {message.Type}: protocol or sequence."); return false; }
            _lastInboundSequence = message.Sequence;
            return true;
        }
    }

    private async Task ApplyBootstrapAsync(JsonElement payload, CancellationToken cancellationToken)
    {
        if (!TryValidateBootstrap(payload, out var failure, out var generation, out var activePackageId, out var windowCount, out var renderableCount))
        {
            await QueueAsync(WebRendererIpcProtocol.BootstrapRejected, failure!, cancellationToken); return;
        }
        lock (_gate)
        {
            if (generation <= _generation) { failure = new WebRendererBootstrapFailure(generation, "StaleGeneration", "Bootstrap generation is not newer than the accepted generation."); }
            else { _bootstrap?.Dispose(); _bootstrap = JsonDocument.Parse(payload.GetRawText()); _generation = generation; _runtime?.Dispose(); _runtime = null; _runtimeGeneration = 0; _runtimeSequence = 0; _errorCode = null; _errorMessage = null; }
        }
        if (failure is not null) { await QueueAsync(WebRendererIpcProtocol.BootstrapRejected, failure, cancellationToken); return; }
        remoteAssets?.SetGeneration(generation);
        Console.Error.WriteLine($"Web Renderer bootstrap.replace applied: generation {generation}.");
        await QueueAsync(WebRendererIpcProtocol.BootstrapApplied, new WebRendererBootstrapApplied(generation, windowCount, renderableCount, activePackageId), cancellationToken);
        await BroadcastAsync(new { type = WebRendererIpcProtocol.BootstrapReplace, payload });
    }

    private async Task ApplyLocalizationAsync(JsonElement payload, CancellationToken cancellationToken)
    {
        if (!TryValidateLocalization(payload, out var revision, out var culture, out var failure))
        {
            Console.Error.WriteLine($"Web Renderer localization rejected: {failure}");
            await QueueAsync(WebRendererIpcProtocol.LocalizationRejected,
                new WebRendererLocalizationFailure(revision, "LocalizationValidationFailed", failure), cancellationToken);
            return;
        }

        var stale = false;
        lock (_gate)
        {
            if (revision <= _localizationRevision)
            {
                Console.Error.WriteLine($"Web Renderer localization rejected: stale revision {revision}; current={_localizationRevision}.");
                stale = true;
            }
            else
            {
                _localization?.Dispose();
                _localization = JsonDocument.Parse(payload.GetRawText());
                _localizationRevision = revision;
            }
        }
        if (stale)
        {
            await QueueAsync(WebRendererIpcProtocol.LocalizationRejected,
                new WebRendererLocalizationFailure(revision, "StaleLocalizationRevision", "Localization revision is not newer than the applied revision."), cancellationToken);
            return;
        }

        Console.Error.WriteLine($"Web Renderer sidecar applied localization revision {revision}, culture {culture}.");
        await QueueAsync(WebRendererIpcProtocol.LocalizationApplied,
            new WebRendererLocalizationApplied(revision, culture), cancellationToken);
        await BroadcastAsync(new { type = WebRendererIpcProtocol.LocalizationReplace, payload });
    }

    private static bool TryValidateLocalization(JsonElement payload, out long revision, out string culture, out string failure)
    {
        revision = 0;
        culture = string.Empty;
        failure = string.Empty;
        try
        {
            if (!payload.TryGetProperty("SchemaVersion", out var schema) || schema.GetInt32() != 1)
                throw new InvalidOperationException("UnknownLocalizationSchema");
            revision = payload.GetProperty("Revision").GetInt64();
            culture = payload.GetProperty("Culture").GetString() ?? string.Empty;
            if (revision <= 0 || string.IsNullOrWhiteSpace(culture)) throw new InvalidOperationException("InvalidLocalizationIdentity");
            if (payload.GetProperty("StaticTexts").ValueKind != JsonValueKind.Object || payload.GetProperty("MapV2Texts").ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException("InvalidLocalizationPayload");
            return true;
        }
        catch (Exception ex)
        {
            failure = ex.Message;
            return false;
        }
    }

    private bool TryApplyRuntime(JsonElement payload, bool isSnapshot, out string failure)
    {
        failure = string.Empty;
        try
        {
            if (!payload.TryGetProperty("SchemaVersion", out var schema) || schema.GetInt32() != 2) throw new InvalidOperationException("UnknownRuntimeSchema");
            var generation = payload.GetProperty("Generation").GetInt64();
            var sequence = payload.GetProperty("Sequence").GetInt64();
            if (generation != _generation || sequence <= 0) throw new InvalidOperationException("RuntimeIdentityMismatch");
            lock (_gate)
            {
                if (generation < _runtimeGeneration || generation == _runtimeGeneration && sequence <= _runtimeSequence)
                    throw new InvalidOperationException("StaleRuntimeRevision");
                if (isSnapshot)
                {
                    _runtime?.Dispose();
                    _runtime = JsonDocument.Parse(payload.GetRawText());
                }
                _runtimeGeneration = generation;
                _runtimeSequence = sequence;
            }
            return true;
        }
        catch (Exception ex) { failure = ex.Message; return false; }
    }

    private static bool TryValidateBootstrap(JsonElement payload, out WebRendererBootstrapFailure? failure, out long generation, out string activePackageId, out int windowCount, out int renderableCount)
    {
        failure = null; generation = 0; activePackageId = string.Empty; windowCount = 0; renderableCount = 0;
        try
        {
            if (!payload.TryGetProperty("ProtocolVersion", out var protocol) || protocol.GetInt32() != WebRendererIpcProtocol.Version) throw new InvalidOperationException("ProtocolVersionMismatch");
            if (!payload.TryGetProperty("SchemaVersion", out var schema) || schema.GetInt32() != 1) throw new InvalidOperationException("UnknownBootstrapSchema");
            generation = payload.GetProperty("Generation").GetInt64(); activePackageId = payload.GetProperty("ActivePackageId").GetString() ?? string.Empty;
            if (generation <= 0 || string.IsNullOrWhiteSpace(activePackageId)) throw new InvalidOperationException("InvalidBootstrapIdentity");
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var window in payload.GetProperty("Windows").EnumerateArray())
            {
                var name = window.GetProperty("FullWindowType").GetString();
                if (string.IsNullOrWhiteSpace(name) || !names.Add(name)) throw new InvalidOperationException("InvalidWindowStructure");
                var layout = window.GetProperty("Layout");
                if (layout.ValueKind != JsonValueKind.Null)
                {
                    if (!layout.TryGetProperty("WindowSettings", out _) || !layout.TryGetProperty("CanvasSettings", out _) || !layout.TryGetProperty("ControlLayout", out _)) throw new InvalidOperationException("InvalidLayoutStructure");
                    renderableCount++;
                }
                windowCount++;
            }
            if (!payload.TryGetProperty("Assets", out var assets) || assets.ValueKind != JsonValueKind.Object) throw new InvalidOperationException("InvalidAssets");
            return true;
        }
        catch (Exception ex) { failure = new WebRendererBootstrapFailure(generation, "BootstrapValidationFailed", ex.Message); return false; }
    }

    private void ApplySessionState(JsonElement payload)
    {
        try
        {
            var value = payload.Deserialize<WebRendererSessionState>();
            if (value is null) return;
            lock (_gate) { _state = value.State; _errorCode = value.ErrorCode; _errorMessage = value.ErrorMessage; }
            _ = BroadcastAsync(new { type = "status", payload = Health() });
        }
        catch (JsonException) { }
    }

    private async Task HandleRemoteAssetFetchAsync(WebRemoteAssetFetch request, CancellationToken cancellationToken)
    {
        if (remoteAssets is null) return;
        try
        {
            var entry = await remoteAssets.FetchAsync(request, cancellationToken);
            await QueueAsync(WebRendererIpcProtocol.RemoteAssetResolved,
                new WebRemoteAssetResult(request.Generation, request.Token, request.Revision, entry.ContentType),
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception ex)
        {
            var diagnostic = ex is RemoteAssetException remote
                ? remote.Diagnostic
                : ex is OperationCanceledException ? "RemoteAssetRequestTimeout" : "RemoteAssetDownloadFailed";
            var tokenSummary = request.Token.Length <= 8 ? request.Token : request.Token[..8];
            Console.Error.WriteLine($"Web Renderer remote asset failed: {diagnostic}; generation={request.Generation}; token={tokenSummary}.");
            try
            {
                await QueueAsync(WebRendererIpcProtocol.RemoteAssetFailed,
                    new WebRemoteAssetResult(request.Generation, request.Token, request.Revision, Diagnostic: diagnostic),
                    cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        }
    }

    private void ApplyBootstrapFailure(JsonElement payload)
    {
        try { var failure = payload.Deserialize<WebRendererBootstrapFailure>(); if (failure is not null) lock (_gate) { _errorCode = failure.Code; _errorMessage = failure.Message; _state = WebRendererLifecycleState.Faulted; } }
        catch (JsonException) { }
    }

    private async Task QueueAsync(string type, object payload, CancellationToken cancellationToken) => await _outbound.Writer.WriteAsync(new(type, payload), cancellationToken);
    private async Task WriteLoopAsync(Stream pipe, CancellationToken cancellationToken)
    {
        using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 1024, leaveOpen: true) { AutoFlush = true };
        await foreach (var item in _outbound.Reader.ReadAllAsync(cancellationToken))
        {
            if (item.IsFlush) continue;
            var message = new WebRendererIpcMessage { ProtocolVersion = WebRendererIpcProtocol.Version, Sequence = Interlocked.Increment(ref _sequence), Type = item.Type!, Payload = JsonSerializer.SerializeToElement(item.Payload) };
            await writer.WriteLineAsync(JsonSerializer.Serialize(message).AsMemory(), cancellationToken);
        }
    }

    public async Task AttachAsync(WebSocket socket, CancellationToken cancellationToken)
    {
        JsonElement? bootstrap = null; JsonElement? localization = null; JsonElement? runtime = null; int count;
        lock (_gate) { _sockets.Add(socket); count = _sockets.Count; if (_bootstrap is not null) bootstrap = _bootstrap.RootElement.Clone(); if (_localization is not null) localization = _localization.RootElement.Clone(); if (_runtime is not null) runtime = _runtime.RootElement.Clone(); }
        await SendSocketAsync(socket, new { type = "serverStatus", payload = Health() }, cancellationToken);
        if (bootstrap is not null) await SendSocketAsync(socket, new { type = WebRendererIpcProtocol.BootstrapReplace, payload = bootstrap.Value }, cancellationToken);
        if (localization is not null) await SendSocketAsync(socket, new { type = WebRendererIpcProtocol.LocalizationReplace, payload = localization.Value }, cancellationToken);
        if (runtime is not null) await SendSocketAsync(socket, new { type = "snapshot", payload = runtime.Value }, cancellationToken);
        // 只有完整快照送达后才让主程序开始状态重放，避免行为事件先于 DOM/runtime 到达浏览器。
        await QueueAsync(WebRendererIpcProtocol.SidecarClientsChanged, new { count }, cancellationToken);
    }

    public async Task WaitForCloseAsync(WebSocket socket, CancellationToken cancellationToken)
    {
        var buffer = new byte[4096];
        try
        {
            while (await socket.ReceiveAsync(buffer, cancellationToken) is { MessageType: not WebSocketMessageType.Close } received)
            {
                if (received.MessageType != WebSocketMessageType.Text || !received.EndOfMessage) continue;
                try
                {
                    using var message = JsonDocument.Parse(buffer.AsMemory(0, received.Count));
                    if (!message.RootElement.TryGetProperty("type", out var typeProperty) || !message.RootElement.TryGetProperty("correlationId", out var idProperty)) continue;
                    var type = typeProperty.GetString(); var id = idProperty.GetString();
                    if (type is WebRendererIpcProtocol.TransitionExitCompleted or WebRendererIpcProtocol.TransitionEnterCompleted && !string.IsNullOrWhiteSpace(id))
                        await QueueAsync(type, new { correlationId = id }, cancellationToken);
                }
                catch (JsonException) { }
            }
        }
        finally { int count; lock (_gate) { _sockets.Remove(socket); count = _sockets.Count; } try { await QueueAsync(WebRendererIpcProtocol.SidecarClientsChanged, new { count }, CancellationToken.None); } catch { } }
    }

    private async Task BroadcastAsync(object value)
    {
        WebSocket[] sockets; lock (_gate) sockets = _sockets.Where(socket => socket.State == WebSocketState.Open).ToArray();
        await Task.WhenAll(sockets.Select(socket => SendSocketAsync(socket, value, CancellationToken.None)));
    }
    private static Task SendSocketAsync(WebSocket socket, object value, CancellationToken cancellationToken) => socket.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value)), WebSocketMessageType.Text, true, cancellationToken);
    private JsonElement? FindWindowLocked(string encoded)
    {
        try
        {
            var value = Encoding.UTF8.GetString(Convert.FromBase64String(encoded.Replace('-', '+').Replace('_', '/') + new string('=', (4 - encoded.Length % 4) % 4)));
            if (_bootstrap is null) return null;
            foreach (var window in _bootstrap.RootElement.GetProperty("Windows").EnumerateArray()) if (string.Equals(window.GetProperty("FullWindowType").GetString(), value, StringComparison.Ordinal)) return window.Clone();
        }
        catch (FormatException) { }
        return null;
    }
    private object[] WindowsLocked() => _bootstrap!.RootElement.GetProperty("Windows").EnumerateArray().Select(window => new { fullWindowType = window.GetProperty("FullWindowType").GetString(), displayName = window.GetProperty("DisplayName").GetString(), available = window.GetProperty("Layout").ValueKind != JsonValueKind.Null, diagnostics = window.GetProperty("Diagnostics") }).Cast<object>().ToArray();
    private string? ActivePackageIdLocked() => _bootstrap?.RootElement.TryGetProperty("ActivePackageId", out var value) == true ? value.GetString() : null;
    private int WindowCountLocked() => _bootstrap?.RootElement.TryGetProperty("Windows", out var value) == true ? value.GetArrayLength() : 0;
    private static IResult Problem(string code, string detail) => Results.Problem(detail, statusCode: StatusCodes.Status503ServiceUnavailable, extensions: new Dictionary<string, object?> { ["error"] = code });
    private sealed record WebRendererOutbound(string? Type, object? Payload, bool IsFlush = false) { public static WebRendererOutbound Flush() => new(null, null, true); }
}
