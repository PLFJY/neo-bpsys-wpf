using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Extensions.Logging;
using neo_bpsys_wpf.Core.Abstractions.Services;
using neo_bpsys_wpf.Core.Controls;
using neo_bpsys_wpf.Models.Spout2;

namespace neo_bpsys_wpf.Services.Spout2;

/// <summary>
/// 在 UI 线程轮询前台窗口生命周期，并为每个已启用窗口维护一个原生 SpoutBridge 会话。
/// 支持可见窗口捕获与离屏输出（屏幕外可见窗口 + WGC 硬件捕获）。
/// </summary>
public sealed class Spout2WindowBridgeService : ISpout2WindowBridgeService
{
    private const int DefaultTargetFps = 60;
    private const int MinTargetFps = 1;
    private const int MaxTargetFps = 120;
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(3);
    private static readonly int[] FpsOptions = [30, 60, 120];
    private static readonly Spout2OutputResolution[] ResolutionOptions =
    [
        new(1280, 720, "720p"),
        new(1920, 1080, "1080p"),
        new(2560, 1440, "1440p")
    ];
    private static readonly Spout2OutputResolution DefaultResolution = ResolutionOptions[1];

    private readonly IFrontedWindowService _frontedWindowService;
    private readonly IFrontedWindowRegistry _registry;
    private readonly ILogger<Spout2WindowBridgeService>? _logger;
    private readonly Dispatcher _dispatcher;
    private readonly string _settingsPath;
    private readonly Spout2WindowBridgeSettings _settings;
    private readonly HashSet<string> _enabledIds;
    private readonly Dictionary<string, Session> _sessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _offscreenWindowIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTime> _retryAfter = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _unsupportedIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly DispatcherTimer _timer;
    private bool _started;
    private bool _stopped;
    private bool _isOutputEnabled;
    private bool _bulkUpdate;
    private bool _tickInProgress;
    private bool _modeChangeInProgress;
    private bool _nativeLoadFailed;
    private bool _disposed;
    private int _targetFps;
    private Spout2OutputResolution _outputResolution;
    private bool _useOffscreenRendering;
    private string _summaryText = string.Empty;
    private string? _lastError;
    private string? _fatalLoadError;

    /// <summary>
    /// 创建桥接服务。
    /// </summary>
    /// <param name="frontedWindowService">前台窗口服务。</param>
    /// <param name="registry">前台窗口注册表。</param>
    /// <param name="logger">日志记录器。</param>
    /// <param name="settingsPath">设置文件完整路径。</param>
    public Spout2WindowBridgeService(
        IFrontedWindowService frontedWindowService,
        IFrontedWindowRegistry registry,
        ILogger<Spout2WindowBridgeService>? logger,
        string settingsPath)
    {
        ArgumentNullException.ThrowIfNull(frontedWindowService);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentException.ThrowIfNullOrWhiteSpace(settingsPath);

        _frontedWindowService = frontedWindowService;
        _registry = registry;
        _logger = logger;
        _settingsPath = settingsPath;
        _dispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        _settings = LoadSettings(settingsPath);
        _targetFps = Math.Clamp(_settings.TargetFps, MinTargetFps, MaxTargetFps);
        _outputResolution = ResolutionOptions.FirstOrDefault(
            option => option.Height == _settings.OutputResolutionHeight) ?? DefaultResolution;
        _useOffscreenRendering = _settings.UseOffscreenRendering;
        _enabledIds = new HashSet<string>(
            _settings.EnabledWindowIds.Where(id => !string.IsNullOrWhiteSpace(id)),
            StringComparer.OrdinalIgnoreCase);

        _timer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = PollInterval
        };
        _timer.Tick += OnTimerTick;

        RefreshCore();
    }

    /// <inheritdoc />
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <inheritdoc />
    public ObservableCollection<Spout2WindowBridgeItem> Windows { get; } = new();

    /// <inheritdoc />
    public IReadOnlyList<int> TargetFpsOptions => FpsOptions;

    /// <inheritdoc />
    public IReadOnlyList<Spout2OutputResolution> OutputResolutionOptions => ResolutionOptions;

    /// <inheritdoc />
    public Spout2OutputResolution OutputResolution
    {
        get => _outputResolution;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            var resolved = ResolutionOptions.FirstOrDefault(option => option.Height == value.Height);
            if (resolved is null || ReferenceEquals(resolved, _outputResolution))
            {
                return;
            }

            _outputResolution = resolved;
            _settings.OutputResolutionHeight = resolved.Height;
            OnPropertyChanged();
            SaveSettings();
            RestartAllSessions();
        }
    }

    /// <inheritdoc />
    public bool IsOutputEnabled
    {
        get => _isOutputEnabled;
        set
        {
            if (value == _isOutputEnabled)
            {
                return;
            }

            _isOutputEnabled = value;
            OnPropertyChanged();
            if (!_started || _stopped)
            {
                UpdateSummary();
                return;
            }

            if (value)
            {
                foreach (var item in Windows)
                {
                    if (item.IsEnabled)
                    {
                        item.SetState(Spout2WindowBridgeState.Starting);
                        item.SetError(null);
                    }
                }

                _timer.Start();
                Tick();
            }
            else
            {
                _timer.Stop();
                StopAllSessions();
                _ = DisableOutputAsync();
            }
        }
    }

    /// <inheritdoc />
    public int TargetFps
    {
        get => _targetFps;
        set
        {
            var fps = Math.Clamp(value, MinTargetFps, MaxTargetFps);
            if (fps == _targetFps)
            {
                return;
            }

            _targetFps = fps;
            _settings.TargetFps = fps;
            OnPropertyChanged();
            SaveSettings();
            RestartAllSessions();
        }
    }

    /// <inheritdoc />
    public bool UseOffscreenRendering
    {
        get => _useOffscreenRendering;
        set
        {
            if (value == _useOffscreenRendering)
            {
                return;
            }

            _useOffscreenRendering = value;
            _settings.UseOffscreenRendering = value;
            OnPropertyChanged();
            SaveSettings();
            if (_started && _isOutputEnabled)
            {
                _ = ApplyOffscreenModeChangeAsync();
            }
        }
    }

    /// <inheritdoc />
    public string SummaryText
    {
        get => _summaryText;
        private set
        {
            if (string.Equals(_summaryText, value, StringComparison.Ordinal))
            {
                return;
            }

            _summaryText = value;
            OnPropertyChanged();
        }
    }

    /// <inheritdoc />
    public string? ErrorMessage => _fatalLoadError ?? _lastError;

    /// <inheritdoc />
    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);

    /// <inheritdoc />
    public void Start()
    {
        if (!_dispatcher.CheckAccess())
        {
            _dispatcher.BeginInvoke(new Action(Start));
            return;
        }

        StartCore();
    }

    /// <inheritdoc />
    public void Stop()
    {
        if (!_dispatcher.CheckAccess())
        {
            try
            {
                _dispatcher.Invoke(StopCore);
            }
            catch (TaskCanceledException)
            {
            }
            catch (InvalidOperationException)
            {
            }

            return;
        }

        StopCore();
    }

    /// <inheritdoc />
    public void Refresh()
    {
        if (!_dispatcher.CheckAccess())
        {
            _dispatcher.BeginInvoke(new Action(Refresh));
            return;
        }

        RefreshCore();
        if (_started)
        {
            Tick();
        }
    }

    /// <inheritdoc />
    public void SetEnabled(string windowId, bool enabled)
    {
        if (!_dispatcher.CheckAccess())
        {
            _dispatcher.BeginInvoke(new Action(() => SetEnabled(windowId, enabled)));
            return;
        }

        var item = Windows.FirstOrDefault(i =>
            string.Equals(i.WindowId, windowId, StringComparison.OrdinalIgnoreCase));
        if (item is not null && item.IsEnabled != enabled)
        {
            item.IsEnabled = enabled;
        }
    }

    /// <inheritdoc />
    public void SetAllEnabled(bool enabled)
    {
        if (!_dispatcher.CheckAccess())
        {
            _dispatcher.BeginInvoke(new Action(() => SetAllEnabled(enabled)));
            return;
        }

        _bulkUpdate = true;
        try
        {
            foreach (var item in Windows)
            {
                if (item.IsEnabled != enabled)
                {
                    item.IsEnabled = enabled;
                }
            }
        }
        finally
        {
            _bulkUpdate = false;
        }

        SaveSettings();
        if (_started && _isOutputEnabled)
        {
            Tick();
        }
        else
        {
            UpdateSummary();
        }
    }

    /// <summary>
    /// 在界面语言变化后刷新摘要与窗口条目的本地化文本。
    /// </summary>
    public void RefreshLocalization()
    {
        foreach (var item in Windows)
        {
            item.RefreshLocalization();
        }

        UpdateSummary();
        OnPropertyChanged(nameof(ErrorMessage));
        OnPropertyChanged(nameof(HasError));
    }

    /// <summary>停止轮询并释放全部原生会话。</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Stop();
    }

    private void OnTimerTick(object? sender, EventArgs e) => Tick();

    private void StartCore()
    {
        if (_started || _stopped)
        {
            return;
        }

        _started = true;
        RefreshCore();
        if (_isOutputEnabled)
        {
            _timer.Start();
            Tick();
        }
        else
        {
            UpdateSummary();
        }
    }

    private void StopCore()
    {
        if (_stopped)
        {
            return;
        }

        _stopped = true;
        _started = false;
        _timer.Stop();
        StopAllSessions();
        foreach (var id in _offscreenWindowIds.ToList())
        {
            _ = DeactivateOffscreenWindowAsync(id);
        }

        foreach (var item in Windows)
        {
            item.SetState(item.IsEnabled
                ? (_isOutputEnabled ? Spout2WindowBridgeState.Stopped : Spout2WindowBridgeState.OutputDisabled)
                : Spout2WindowBridgeState.Disabled);
        }

        UpdateSummary();
    }

    private void RefreshCore()
    {
        var registrations = _registry.GetWindows().Where(r => r.SupportsSpoutBridge).ToList();
        var activeIds = new HashSet<string>(
            registrations.Select(r => r.Id),
            StringComparer.OrdinalIgnoreCase);

        foreach (var id in _sessions.Keys.Where(id => !activeIds.Contains(id)).ToList())
        {
            StopSession(id);
        }

        foreach (var id in _offscreenWindowIds.Where(id => !activeIds.Contains(id)).ToList())
        {
            _ = DeactivateOffscreenWindowAsync(id);
        }

        Windows.Clear();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var registration in registrations)
        {
            if (!seen.Add(registration.Id))
            {
                continue;
            }

            var displayName = _frontedWindowService.GetWindowName(registration.Id);
            if (string.IsNullOrWhiteSpace(displayName))
            {
                displayName = registration.DisplayName;
            }
            if (string.IsNullOrWhiteSpace(displayName))
            {
                displayName = registration.Id;
            }

            Windows.Add(new Spout2WindowBridgeItem(
                registration.Id,
                displayName,
                BuildSenderName(registration.Id),
                _enabledIds.Contains(registration.Id),
                OnItemEnabledChanged));
        }

        if (!_isOutputEnabled)
        {
            SetItemsOutputDisabled();
        }

        UpdateSummary();
    }

    private void OnItemEnabledChanged(Spout2WindowBridgeItem item, bool enabled)
    {
        if (enabled)
        {
            _enabledIds.Add(item.WindowId);
            _retryAfter.Remove(item.WindowId);
            _unsupportedIds.Remove(item.WindowId);
            if (!_isOutputEnabled)
            {
                item.SetState(Spout2WindowBridgeState.OutputDisabled);
                item.SetError(null);
            }
        }
        else
        {
            _enabledIds.Remove(item.WindowId);
            _retryAfter.Remove(item.WindowId);
            StopSession(item.WindowId);
            _ = DeactivateOffscreenWindowAsync(item.WindowId);
            item.SetState(Spout2WindowBridgeState.Disabled);
            item.SetError(null);
        }

        if (_bulkUpdate)
        {
            return;
        }

        SaveSettings();
        if (_started && _isOutputEnabled)
        {
            Tick();
        }
        else
        {
            UpdateSummary();
        }
    }

    private async void Tick()
    {
        if (!_started || _stopped || !_isOutputEnabled || _tickInProgress || _modeChangeInProgress)
        {
            return;
        }

        _tickInProgress = true;
        try
        {
            foreach (var item in Windows.ToList())
            {
                await UpdateItemAsync(item);
            }

            UpdateSummary();
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Spout2 window bridge tick failed.");
            SetLastError(Spout2Localization.Format("NativeFaultFormat", ex.Message));
        }
        finally
        {
            _tickInProgress = false;
        }
    }

    private async Task UpdateItemAsync(Spout2WindowBridgeItem item)
    {
        if (!_isOutputEnabled)
        {
            StopSession(item.WindowId);
            await DeactivateOffscreenWindowAsync(item.WindowId);
            item.SetPresence(false, false);
            item.SetState(item.IsEnabled
                ? Spout2WindowBridgeState.OutputDisabled
                : Spout2WindowBridgeState.Disabled);
            item.SetError(null);
            return;
        }

        if (!item.IsEnabled)
        {
            StopSession(item.WindowId);
            await DeactivateOffscreenWindowAsync(item.WindowId);
            item.SetPresence(false, false);
            item.SetState(Spout2WindowBridgeState.Disabled);
            item.SetError(null);
            return;
        }

        if (_nativeLoadFailed)
        {
            item.SetState(Spout2WindowBridgeState.Faulted);
            item.SetError(_fatalLoadError);
            return;
        }

        if (_useOffscreenRendering)
        {
            await UpdateOffscreenItemAsync(item);
            return;
        }

        if (_frontedWindowService.FrontedWindows.TryGetValue(item.WindowId, out var window) && window is not null)
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            var minimized = window.WindowState == WindowState.Minimized ||
                            (hwnd != IntPtr.Zero && NativeMethods.IsIconic(hwnd));
            var visible = window.IsVisible &&
                          hwnd != IntPtr.Zero &&
                          NativeMethods.IsWindow(hwnd) &&
                          NativeMethods.IsWindowVisible(hwnd);
            item.SetPresence(true, minimized);

            if (minimized)
            {
                StopSession(item.WindowId);
                item.SetState(Spout2WindowBridgeState.Minimized);
                item.SetError(null);
                return;
            }

            if (!visible)
            {
                StopSession(item.WindowId);
                item.SetState(Spout2WindowBridgeState.Hidden);
                item.SetError(null);
                return;
            }

            if (_unsupportedIds.Contains(item.WindowId))
            {
                item.SetState(Spout2WindowBridgeState.Unsupported);
                item.SetError(Spout2Localization.Get("StateUnsupported"));
                return;
            }

            if (_sessions.TryGetValue(item.WindowId, out var existing))
            {
                if (!existing.Offscreen && existing.Hwnd == hwnd)
                {
                    PollSession(item, existing);
                    return;
                }

                StopSession(item.WindowId);
            }

            if (_retryAfter.TryGetValue(item.WindowId, out var retryAt) &&
                DateTime.UtcNow < retryAt)
            {
                item.SetState(Spout2WindowBridgeState.WaitingRetry);
                return;
            }

            StartWgcSession(item, hwnd);
            return;
        }

        StopSession(item.WindowId);
        item.SetPresence(false, false);
        item.SetState(Spout2WindowBridgeState.NotOpened);
        item.SetError(null);
    }

    private async Task UpdateOffscreenItemAsync(Spout2WindowBridgeItem item)
    {
        FrontedWindowBase? window;
        try
        {
            window = await EnsureOffscreenWindowAsync(item);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to prepare offscreen window {WindowId}.", item.WindowId);
            Fail(item, Spout2Localization.Format("NativeFaultFormat", ex.Message));
            return;
        }

        if (!_isOutputEnabled)
        {
            StopSession(item.WindowId);
            await DeactivateOffscreenWindowAsync(item.WindowId);
            item.SetPresence(false, false);
            item.SetState(Spout2WindowBridgeState.OutputDisabled);
            item.SetError(null);
            return;
        }

        if (window is null)
        {
            return;
        }

        item.SetPresence(true, false);
        if (_unsupportedIds.Contains(item.WindowId))
        {
            item.SetState(Spout2WindowBridgeState.Unsupported);
            item.SetError(Spout2Localization.Get("StateUnsupported"));
            return;
        }

        var hwnd = new WindowInteropHelper(window).Handle;
        var minimized = window.WindowState == WindowState.Minimized ||
                        (hwnd != IntPtr.Zero && NativeMethods.IsIconic(hwnd));
        if (minimized)
        {
            StopSession(item.WindowId);
            item.SetState(Spout2WindowBridgeState.Minimized);
            item.SetError(null);
            return;
        }

        var visible = window.IsVisible &&
                      hwnd != IntPtr.Zero &&
                      NativeMethods.IsWindow(hwnd) &&
                      NativeMethods.IsWindowVisible(hwnd);
        if (!visible)
        {
            StopSession(item.WindowId);
            item.SetState(Spout2WindowBridgeState.Starting);
            item.SetError(null);
            return;
        }

        if (_sessions.TryGetValue(item.WindowId, out var existing))
        {
            if (existing.Offscreen && existing.Hwnd == hwnd)
            {
                PollSession(item, existing);
                return;
            }

            StopSession(item.WindowId);
        }

        if (_retryAfter.TryGetValue(item.WindowId, out var retryAt) &&
            DateTime.UtcNow < retryAt)
        {
            item.SetState(Spout2WindowBridgeState.WaitingRetry);
            return;
        }

        StartWgcSession(item, hwnd, offscreen: true);
    }

    private async Task<FrontedWindowBase?> EnsureOffscreenWindowAsync(Spout2WindowBridgeItem item)
    {
        if (!_frontedWindowService.FrontedWindows.TryGetValue(item.WindowId, out var window) || window is null)
        {
            window = _frontedWindowService.EnsureWindowCreated(item.WindowId);
        }

        if (window is null)
        {
            Fail(item, Spout2Localization.Get("ServiceErrorCreate"));
            return null;
        }

        if (window is not FrontedWindowBase frontedWindow)
        {
            Fail(item, Spout2Localization.Get("ServiceErrorCreate"));
            return null;
        }

        if (!_offscreenWindowIds.Contains(item.WindowId))
        {
            _offscreenWindowIds.Add(item.WindowId);
        }

        await frontedWindow.EnterOffscreenModeAsync();

        if (!frontedWindow.IsContentRendered)
        {
            // 部分插件窗口只注册了前台窗口壳而没有可渲染的 v3 布局。离屏模式没有
            // 可见窗口可供用户发现内容为空，因此在此明确标记为不可用，避免永久停在
            // “正在启动”并持续创建原生发送会话。
            _unsupportedIds.Add(item.WindowId);
            item.SetState(Spout2WindowBridgeState.Unsupported);
            item.SetError(Spout2Localization.Get("ContentUnavailable"));
            return null;
        }

        return frontedWindow;
    }

    private async Task DeactivateOffscreenWindowAsync(string windowId)
    {
        if (!_offscreenWindowIds.Remove(windowId))
        {
            return;
        }

        if (!_frontedWindowService.FrontedWindows.TryGetValue(windowId, out var window)
            || window is not FrontedWindowBase frontedWindow)
        {
            return;
        }

        try
        {
            await frontedWindow.ExitOffscreenModeAsync();
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to exit offscreen mode for {WindowId}.", windowId);
        }

    }

    private async Task ApplyOffscreenModeChangeAsync()
    {
        if (!_dispatcher.CheckAccess())
        {
            await _dispatcher.InvokeAsync(ApplyOffscreenModeChangeAsync).Task.Unwrap();
            return;
        }

        if (_modeChangeInProgress)
        {
            return;
        }

        _modeChangeInProgress = true;
        try
        {
            StopAllSessions();
            if (!_useOffscreenRendering)
            {
                foreach (var id in _offscreenWindowIds.ToList())
                {
                    await DeactivateOffscreenWindowAsync(id);
                }

                // Offscreen mode can create windows that were never visible. When it is
                // switched off, show the enabled outputs again so the normal capture
                // path can resume instead of leaving every window hidden.
                foreach (var item in Windows.ToList())
                {
                    if (!item.IsEnabled || _unsupportedIds.Contains(item.WindowId))
                    {
                        continue;
                    }

                    if (_frontedWindowService.FrontedWindows.ContainsKey(item.WindowId))
                    {
                        _frontedWindowService.ShowWindow(item.WindowId);
                    }
                }
            }

        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to apply offscreen mode change.");
            SetLastError(Spout2Localization.Format("NativeFaultFormat", ex.Message));
        }
        finally
        {
            _modeChangeInProgress = false;
        }

        if (_started && _isOutputEnabled)
        {
            Tick();
        }
    }

    private void StartWgcSession(Spout2WindowBridgeItem item, IntPtr hwnd, bool offscreen = false)
    {
        IntPtr handle;
        try
        {
            handle = NativeMethods.SpoutBridge_Create(
                BuildSenderName(item.WindowId),
                hwnd,
                _targetFps,
                _outputResolution.Width,
                _outputResolution.Height);
        }
        catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
        {
            _nativeLoadFailed = true;
            _fatalLoadError = Spout2Localization.Get("ServiceErrorDll");
            item.SetState(Spout2WindowBridgeState.Faulted);
            item.SetError(_fatalLoadError);
            OnPropertyChanged(nameof(ErrorMessage));
            OnPropertyChanged(nameof(HasError));
            return;
        }
        catch (Exception ex)
        {
            Fail(item, Spout2Localization.Format("NativeFaultFormat", ex.Message));
            return;
        }

        if (handle == IntPtr.Zero)
        {
            Fail(item, Spout2Localization.Get("ServiceErrorCreate"));
            return;
        }

        _sessions[item.WindowId] = new Session(item.WindowId, handle, hwnd, offscreen);
        _retryAfter.Remove(item.WindowId);
        item.SetState(Spout2WindowBridgeState.Starting);
        item.SetError(null);
    }

    private void PollSession(Spout2WindowBridgeItem item, Session session)
    {
        if (!NativeMethods.TryGetStatus(session.Handle, out var status))
        {
            StopSession(item.WindowId);
            Fail(item, Spout2Localization.Get("ServiceErrorStatus"));
            return;
        }

        var state = (SpoutBridgeNativeState)status.State;
        var senderName = NativeMethods.DecodeUtf8(status.SenderName);
        var adapterName = NativeMethods.DecodeUtf8(status.AdapterName);
        var message = NativeMethods.DecodeUtf8(status.Message);
        var width = (int)status.Width;
        var height = (int)status.Height;

        switch (state)
        {
            case SpoutBridgeNativeState.Idle:
            case SpoutBridgeNativeState.Starting:
                item.UpdateNativeStatus(
                    Spout2WindowBridgeState.Starting,
                    width,
                    height,
                    status.Fps,
                    senderName,
                    adapterName);
                item.SetError(null);
                break;

            case SpoutBridgeNativeState.Streaming:
                _retryAfter.Remove(item.WindowId);
                item.UpdateNativeStatus(
                    Spout2WindowBridgeState.Streaming,
                    width,
                    height,
                    status.Fps,
                    senderName,
                    adapterName);
                item.SetError(null);
                break;

            case SpoutBridgeNativeState.Faulted:
                StopSession(item.WindowId);
                item.UpdateNativeStatus(
                    Spout2WindowBridgeState.Faulted,
                    width,
                    height,
                    status.Fps,
                    senderName,
                    adapterName);
                Fail(item, string.IsNullOrWhiteSpace(message)
                    ? Spout2Localization.Get("ServiceErrorCreate")
                    : Spout2Localization.Format("NativeFaultFormat", message));
                break;

            case SpoutBridgeNativeState.Unsupported:
                StopSession(item.WindowId);
                _unsupportedIds.Add(item.WindowId);
                item.UpdateNativeStatus(
                    Spout2WindowBridgeState.Unsupported,
                    width,
                    height,
                    status.Fps,
                    senderName,
                    adapterName);
                item.SetError(string.IsNullOrWhiteSpace(message)
                    ? Spout2Localization.Get("NativeUnsupported")
                    : message);
                break;

            case SpoutBridgeNativeState.Stopped:
            default:
                StopSession(item.WindowId);
                item.SetState(Spout2WindowBridgeState.Stopped);
                Fail(item, string.IsNullOrWhiteSpace(message)
                    ? Spout2Localization.Get("ServiceErrorCreate")
                    : Spout2Localization.Format("NativeFaultFormat", message));
                break;
        }
    }

    private void Fail(Spout2WindowBridgeItem item, string message)
    {
        item.SetState(Spout2WindowBridgeState.Faulted);
        item.SetError(message);
        _retryAfter[item.WindowId] = DateTime.UtcNow + RetryInterval;
    }

    private void StopSession(string windowId)
    {
        if (!_sessions.Remove(windowId, out var session))
        {
            return;
        }

        DestroySession(session);
        Windows.FirstOrDefault(i => string.Equals(i.WindowId, windowId, StringComparison.OrdinalIgnoreCase))
            ?.ClearNativeMetrics();
    }

    private void StopAllSessions()
    {
        foreach (var session in _sessions.Values.ToList())
        {
            DestroySession(session);
        }

        _sessions.Clear();
        foreach (var item in Windows)
        {
            item.ClearNativeMetrics();
        }

    }

    private void DestroySession(Session session)
    {
        try
        {
            NativeMethods.SpoutBridge_Stop(session.Handle);
            NativeMethods.SpoutBridge_Destroy(session.Handle);
        }
        catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
        {
            if (!_nativeLoadFailed)
            {
                _nativeLoadFailed = true;
                _fatalLoadError = Spout2Localization.Get("ServiceErrorDll");
                SetLastError(null);
            }
        }
        catch (Exception ex)
        {
            SetLastError(ex.Message);
        }
    }

    private void RestartAllSessions()
    {
        if (!_started || _stopped || !_isOutputEnabled)
        {
            return;
        }

        StopAllSessions();
        foreach (var item in Windows)
        {
            if (item.IsEnabled)
            {
                item.SetState(Spout2WindowBridgeState.Starting);
            }
        }

        Tick();
    }

    private void UpdateSummary()
    {
        var enabled = Windows.Count(i => i.IsEnabled);
        if (!_isOutputEnabled)
        {
            SummaryText = Spout2Localization.Format("SummaryOutputOffFormat", enabled);
            return;
        }

        var running = Windows.Count(i => i.IsRunning);
        SummaryText = Spout2Localization.Format("SummaryFormat", enabled, running);
    }

    private void SetItemsOutputDisabled()
    {
        foreach (var item in Windows)
        {
            item.SetPresence(false, false);
            item.SetError(null);
            item.SetState(item.IsEnabled
                ? Spout2WindowBridgeState.OutputDisabled
                : Spout2WindowBridgeState.Disabled);
        }
    }

    private async Task DisableOutputAsync()
    {
        foreach (var id in _offscreenWindowIds.ToList())
        {
            await DeactivateOffscreenWindowAsync(id);
        }

        if (!_isOutputEnabled && _started && !_stopped)
        {
            SetItemsOutputDisabled();
            UpdateSummary();
        }
    }

    private void SetLastError(string? message)
    {
        if (string.Equals(_lastError, message, StringComparison.Ordinal))
        {
            return;
        }

        _lastError = message;
        OnPropertyChanged(nameof(ErrorMessage));
        OnPropertyChanged(nameof(HasError));
    }

    private void SaveSettings()
    {
        try
        {
            var directory = Path.GetDirectoryName(_settingsPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            _settings.TargetFps = _targetFps;
            _settings.OutputResolutionHeight = _outputResolution.Height;
            _settings.UseOffscreenRendering = _useOffscreenRendering;
            _settings.EnabledWindowIds = _enabledIds
                .OrderBy(id => id, StringComparer.OrdinalIgnoreCase)
                .ToList();
            var json = JsonSerializer.Serialize(_settings, new JsonSerializerOptions
            {
                WriteIndented = true
            });
            File.WriteAllText(_settingsPath, json);
        }
        catch (Exception ex)
        {
            SetLastError(Spout2Localization.Format("SettingsSaveError", ex.Message));
        }
    }

    private static Spout2WindowBridgeSettings LoadSettings(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return new Spout2WindowBridgeSettings();
            }

            var json = File.ReadAllText(path);
            var settings = JsonSerializer.Deserialize<Spout2WindowBridgeSettings>(json);
            if (settings is null)
            {
                return new Spout2WindowBridgeSettings();
            }

            settings.TargetFps = Math.Clamp(settings.TargetFps, MinTargetFps, MaxTargetFps);
            if (!ResolutionOptions.Any(option => option.Height == settings.OutputResolutionHeight))
            {
                settings.OutputResolutionHeight = DefaultResolution.Height;
            }
            settings.EnabledWindowIds ??= new List<string>();
            return settings;
        }
        catch
        {
            return new Spout2WindowBridgeSettings();
        }
    }

    private static string BuildSenderName(string windowId)
    {
        var chars = windowId
            .Select(c => char.IsAsciiLetterOrDigit(c) || c == '-' || c == '_' ? c : '_')
            .ToArray();
        var safe = new string(chars);
        if (safe.Length == 0)
        {
            safe = "Window";
        }

        if (safe.Length > 40)
        {
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(windowId)))[..8];
            safe = safe[..31] + "_" + hash;
        }

        return "BPSYS - " + safe;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    private sealed class Session
    {
        public Session(
            string windowId,
            IntPtr handle,
            IntPtr hwnd,
            bool offscreen)
        {
            WindowId = windowId;
            Handle = handle;
            Hwnd = hwnd;
            Offscreen = offscreen;
        }

        public string WindowId { get; }
        public IntPtr Handle { get; }
        public IntPtr Hwnd { get; }
        public bool Offscreen { get; }
    }
}
