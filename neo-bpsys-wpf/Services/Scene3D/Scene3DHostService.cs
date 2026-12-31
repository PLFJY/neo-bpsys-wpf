using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using System.Windows;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Hosting;
using neo_bpsys_wpf.Core;
using neo_bpsys_wpf.Core.Abstractions.Services;
using neo_bpsys_wpf.Core.Services.Runtime;

namespace neo_bpsys_wpf.Services.Scene3D;

/// <summary>按需启动独立 3D Web Host，串行发送业务状态并转发受控编辑请求。</summary>
public sealed class Scene3DHostService : IDisposable, IHostedService
{
    private readonly AspNetCoreRuntimeDetector _runtime;
    private readonly ISettingsHostService _settings;
    private readonly ILogger<Scene3DHostService> _logger;
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly SemaphoreSlim _writes = new(1, 1);
    private StreamWriter? _activeWriter;
    private readonly object _stateGate = new();
    private readonly Channel<bool> _changed = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest });
    private JsonObject? _state;
    private JsonObject _assets = new();
    private CancellationTokenSource? _cancellation;
    private Task? _session;
    private Process? _process;
    private WebHostProcessJob? _job;
    private string _previewToken = "";
    private int _port;
    private bool _disposed;

    /// <summary>创建按需 Host 管理器；构造时不启动进程。</summary>
    /// <param name="runtime">共享运行时检测器。</param>
    /// <param name="settings">主配置。</param>
    /// <param name="logger">日志。</param>
    public Scene3DHostService(AspNetCoreRuntimeDetector runtime, ISettingsHostService settings, ILogger<Scene3DHostService> logger)
    { _runtime = runtime; _settings = settings; _logger = logger; }

    /// <summary>已确认状态可用的输出地址；启动前为空。</summary>
    public string? OutputUrl { get; private set; }
    /// <summary>含当前会话编辑凭据的工作台地址，不应用于 OBS。</summary>
    public string? PreviewUrl => OutputUrl == null ? null : $"http://127.0.0.1:{_port}/scene3d/preview#token={_previewToken}";
    /// <summary>最近一次启动或会话失败的原因。</summary>
    public string? Error { get; private set; }
    /// <summary>输出可用性变化；在 UI Dispatcher 上触发。</summary>
    public event EventHandler? StatusChanged;
    /// <summary>已授权预览端的编辑请求；业务层仍须校验数值及应用权限。</summary>
    public event EventHandler<JsonObject>? EditRequested;

    /// <summary>替换权威状态及资源表；合并排队通知，避免无节制积压。</summary>
    /// <param name="state">完整业务状态，不包含顶点或骨骼矩阵。</param>
    /// <param name="assets">随机资源 token 至物理路径的 IPC 专用表。</param>
    public void Publish(JsonObject state, JsonObject assets)
    {
        lock (_stateGate) { _state = (JsonObject)state.DeepClone(); _assets = (JsonObject)assets.DeepClone(); }
        _changed.Writer.TryWrite(true);
    }

    /// <summary>功能已启用时启动 Host；失败后可以再次调用重试。</summary>
    /// <returns>进程与通信后台循环启动完成的任务；Ready 由状态事件通知。</returns>
    public async Task StartAsync()
    {
        await _lifecycle.WaitAsync();
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_settings.Settings.IsScene3DEnabled || _session is { IsCompleted: false }) return;
            Cleanup();
            var runtime = await _runtime.DetectAsync();
            if (!runtime.IsAvailable) { Error = runtime.ErrorMessage; Notify(); return; }
            _port = _settings.Settings.Scene3DPort;
            if (_port is < 1024 or > 65535) throw new InvalidOperationException("Invalid Scene3D port.");
            var dll = Path.Combine(AppContext.BaseDirectory, "Scene3DHost", "neo-bpsys-wpf.Scene3D.Host.dll");
            if (!File.Exists(dll)) throw new FileNotFoundException("Scene3D Host is missing.", dll);
            var pipe = "neo-scene3d-" + Guid.NewGuid().ToString("N");
            _previewToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            var start = new ProcessStartInfo(runtime.DotnetPath!) { UseShellExecute = false, CreateNoWindow = true };
            foreach (var argument in new[] { dll, "--pipe", pipe, "--port", _port.ToString(), "--parent", Environment.ProcessId.ToString(),
                "--parent-start", Process.GetCurrentProcess().StartTime.ToUniversalTime().Ticks.ToString(), "--preview-token", _previewToken,
                "--asset-root", Path.Combine(AppConstants.AppDataPath, "Scene3D"),
                "--default-stage", Path.Combine(AppContext.BaseDirectory, "Resources", "Scene3D", "DefaultStage", "scene.glb") }) start.ArgumentList.Add(argument);
            _job = new WebHostProcessJob();
            _process = Process.Start(start) ?? throw new IOException("Could not start Scene3D Host.");
            _job.Assign(_process);
            _cancellation = new CancellationTokenSource();
            Error = null; Notify();
            var sessionToken = _cancellation.Token;
            _session = Task.Run(() => RunAsync(pipe, sessionToken), sessionToken);
        }
        catch (Exception ex) { Cleanup(); Error = ex.Message; _logger.LogError(ex, "Scene3D Host start failed"); Notify(); }
        finally { _lifecycle.Release(); }
    }

    private async Task RunAsync(string pipeName, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(token).WaitAsync(TimeSpan.FromSeconds(15), token);
                using var reader = new StreamReader(pipe, Encoding.UTF8, false, 4096, true);
                await using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, true) { AutoFlush = true };
                _activeWriter = writer;
                var hello = JsonNode.Parse(await reader.ReadLineAsync(token).AsTask().WaitAsync(TimeSpan.FromSeconds(10), token) ?? "{}");
                if (hello?["type"]?.GetValue<string>() != "ready" || hello["protocolVersion"]?.GetValue<int>() != 1)
                    throw new InvalidDataException("Invalid Scene3D handshake.");
                using var connection = CancellationTokenSource.CreateLinkedTokenSource(token);
                var connectionToken = connection.Token;
                var sending = SendAsync(writer, connection.Token);
                _ = sending.ContinueWith(_ => connection.Cancel(), CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                try
                {
                    while (await reader.ReadLineAsync(connection.Token) is { } line)
                    {
                        if (line.Length > 16384) throw new InvalidDataException("Scene3D edit exceeds limit.");
                        if (JsonNode.Parse(line) is JsonObject command)
                            OnUi(() => { if (!connectionToken.IsCancellationRequested && ReferenceEquals(_activeWriter, writer)) EditRequested?.Invoke(this, command); });
                    }
                }
                finally
                {
                    _activeWriter = null;
                    connection.Cancel();
                    try { await sending; } catch (OperationCanceledException) { }
                    OutputUrl = null; Notify();
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { Error = ex.Message; _logger.LogError(ex, "Scene3D Host connection failed"); }
        finally { OutputUrl = null; Notify(); }
    }

    private async Task SendAsync(StreamWriter writer, CancellationToken token)
    {
        JsonObject? previous = null;
        JsonObject? previousAssets = null;
        long revision = 0;
        _changed.Writer.TryWrite(true);
        while (await _changed.Reader.WaitToReadAsync(token))
        {
            while (_changed.Reader.TryRead(out _)) { }
            JsonObject? state; JsonObject assets;
            lock (_stateGate) { state = (JsonObject?)_state?.DeepClone(); assets = (JsonObject)_assets.DeepClone(); }
            if (state == null) continue;
            var delta = new JsonObject();
            foreach (var section in state)
                if (previous == null || !JsonNode.DeepEquals(previous[section.Key], section.Value)) delta[section.Key] = section.Value?.DeepClone();
            var assetsChanged = !JsonNode.DeepEquals(previousAssets, assets);
            if (previous != null && delta.Count == 0 && !assetsChanged) continue;
            var message = new JsonObject { ["type"] = previous == null ? "snapshot" : "update", ["protocolVersion"] = 1,
                ["revision"] = ++revision, ["state"] = delta };
            if (assetsChanged) message["assets"] = assets.DeepClone();
            await _writes.WaitAsync(token);
            try { await writer.WriteLineAsync(message.ToJsonString().AsMemory(), token); }
            finally { _writes.Release(); }
            previous = state;
            previousAssets = assets;
            if (OutputUrl == null)
            {
                using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(2) };
                for (var attempt = 0; attempt < 20; attempt++)
                {
                    try
                    {
                        var health = JsonNode.Parse(await http.GetStringAsync($"http://127.0.0.1:{_port}/health", token));
                        if (health?["ready"]?.GetValue<bool>() == true) { OutputUrl = $"http://127.0.0.1:{_port}/scene3d/output"; Notify(); break; }
                    }
                    catch (System.Net.Http.HttpRequestException) { }
                    await Task.Delay(100, token);
                }
                if (OutputUrl == null) throw new IOException("Scene3D Host did not confirm Ready.");
            }
            await Task.Delay(33, token);
        }
    }

    private static void OnUi(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.CheckAccess()) action(); else dispatcher.BeginInvoke(action);
    }
    private void Notify() => OnUi(() => StatusChanged?.Invoke(this, EventArgs.Empty));
    /// <summary>关闭 3D 功能时停止通信和独立 Host，保留业务快照供下次启动恢复。</summary>
    /// <returns>通信任务和进程资源清理完成的任务。</returns>
    public async Task StopAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            // 正常退出先通知 Kestrel 关闭，再用 Job Object 清理未退出的异常进程。
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try
            {
                await _writes.WaitAsync(timeout.Token).ConfigureAwait(false);
                try
                {
                    if (_activeWriter is { } writer)
                        await writer.WriteLineAsync("{\"type\":\"shutdown\",\"protocolVersion\":1}".AsMemory(), timeout.Token).ConfigureAwait(false);
                }
                finally { _writes.Release(); }
                if (_process is { HasExited: false } process) await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
            { _logger.LogDebug(ex, "Scene3D graceful shutdown did not finish before cleanup"); }
            _cancellation?.Cancel();
            if (_session != null) await _session.ConfigureAwait(false);
            _session = null;
            Cleanup();
            OutputUrl = null;
            Notify();
        }
        finally { _lifecycle.Release(); }
    }
    private void Cleanup() { _job?.Dispose(); _job = null; _process?.Dispose(); _process = null; _cancellation?.Dispose(); _cancellation = null; }
    /// <summary>Generic Host 启动时不创建 3D 进程，保持按需启动。</summary>
    /// <param name="cancellationToken">宿主启动取消令牌。</param>
    /// <returns>已完成任务。</returns>
    Task IHostedService.StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    /// <summary>Generic Host 停止时正常关闭独立 3D 进程。</summary>
    /// <param name="cancellationToken">宿主停止取消令牌。</param>
    /// <returns>关闭任务。</returns>
    Task IHostedService.StopAsync(CancellationToken cancellationToken) => StopAsync();
    /// <summary>终止通信与受 Job Object 管理的 Host；不影响其他业务服务。</summary>
    public void Dispose() { _disposed = true; _cancellation?.Cancel(); Cleanup(); }
}
