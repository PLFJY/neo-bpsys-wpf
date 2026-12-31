using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;

namespace neo_bpsys_wpf.Core.Rendering;

/// <summary>
/// 前台窗口的呈现模式快照，用于性能测试报告。
/// </summary>
/// <param name="WindowId">窗口标识。</param>
/// <param name="Width">窗口逻辑宽度。</param>
/// <param name="Height">窗口逻辑高度。</param>
/// <param name="PresentationMode">当前呈现模式。</param>
/// <param name="AlphaState">A8 宿主状态。</param>
/// <param name="UpgradeMs">A8 升级耗时（毫秒）。</param>
/// <param name="DpiScale">窗口当前 DPI 缩放。</param>
internal sealed record FrontedWindowPerfDescriptor(
    string WindowId,
    double Width,
    double Height,
    string PresentationMode,
    string AlphaState,
    double UpgradeMs,
    double DpiScale = 1D,
    string BackgroundText = "",
    bool AllowsTransparency = false,
    string ChromeText = "");

/// <summary>
/// 前台窗口渲染性能诊断：仅在显式开启时记录帧节奏与窗口呈现模式。
/// </summary>
/// <remarks>
/// 开启方式：设置环境变量 <c>BPSYS_FRONTED_PERF=1</c>，可选 <c>BPSYS_FRONTED_PERF_DIR</c>
/// 指定输出目录（默认 <c>%TEMP%\neo-bpsys-wpf-perf</c>）。记录单位为"一段可见期"：
/// 从第一个前台窗口可见开始，到所有前台窗口隐藏/关闭结束，结束后写出一个 JSON 文件。
/// 关闭时不注册任何全局事件，运行期开销为零。
/// </remarks>
internal static class FrontedRenderDiagnostics
{
    /// <summary>开启诊断的环境变量名。</summary>
    internal const string EnableVariable = "BPSYS_FRONTED_PERF";

    /// <summary>输出目录的环境变量名。</summary>
    internal const string DirectoryVariable = "BPSYS_FRONTED_PERF_DIR";

    private static readonly object Gate = new();
    private static readonly Dictionary<string, Entry> Entries = new();
    private static readonly Dictionary<string, FrontedWindowPerfDescriptor> LastDescriptors = new();
    private static readonly List<double> Intervals = new();
    private static readonly System.Collections.Concurrent.ConcurrentQueue<string> EventQueue = new();
    private static readonly object EventFileGate = new();
    private static Timer? _eventFlushTimer;

    private static readonly bool Enabled = ResolveEnabled();
    private static readonly string OutputDirectory = ResolveOutputDirectory();

    private static bool _renderingHooked;
    private static bool _exitHooked;
    private static bool _segmentActive;
    private static DateTime _segmentStartUtc;
    private static long _lastTimestamp;
    private static long _frames;
    private static TimeSpan _cpuAtStart;
    private static long _workingSetAtStart;
    private static long _privateBytesAtStart;

    /// <summary>获取诊断是否开启。</summary>
    internal static bool IsEnabled => Enabled;

    /// <summary>
    /// 注册一个前台窗口参与诊断。
    /// </summary>
    /// <param name="windowId">窗口标识。</param>
    /// <param name="window">窗口实例。</param>
    /// <param name="descriptorProvider">读取当前窗口呈现模式快照的方法。</param>
    internal static void Register(string windowId, Window window, Func<FrontedWindowPerfDescriptor> descriptorProvider)
    {
        if (!Enabled || string.IsNullOrWhiteSpace(windowId))
        {
            return;
        }

        lock (Gate)
        {
            if (Entries.ContainsKey(windowId))
            {
                return;
            }

            var entry = new Entry(window, descriptorProvider);
            entry.VisibilityChanged = (_, _) =>
            {
                CaptureDescriptor(windowId);
                RecomputeSegment();
            };
            window.IsVisibleChanged += entry.VisibilityChanged;
            Entries[windowId] = entry;
        }

        CaptureDescriptor(windowId);
        RecomputeSegment();
    }

    /// <summary>
    /// 注销一个前台窗口。
    /// </summary>
    /// <param name="windowId">窗口标识。</param>
    internal static void Unregister(string windowId)
    {
        if (!Enabled || string.IsNullOrWhiteSpace(windowId))
        {
            return;
        }

        lock (Gate)
        {
            if (!Entries.Remove(windowId, out var entry))
            {
                return;
            }

            entry.Window.IsVisibleChanged -= entry.VisibilityChanged;
            LastDescriptors.Remove(windowId);
        }

        RecomputeSegment();
    }

    private static void RecomputeSegment()
    {
        if (!Enabled)
        {
            return;
        }

        bool anyVisible;
        lock (Gate)
        {
            anyVisible = Entries.Values.Any(x => x.Window.IsVisible);
        }

        if (anyVisible)
        {
            StartSegmentIfNeeded();
        }
        else
        {
            EndSegment("all-hidden");
        }
    }

    private static void StartSegmentIfNeeded()
    {
        lock (Gate)
        {
            if (_segmentActive)
            {
                return;
            }

            _segmentActive = true;
            _segmentStartUtc = DateTime.UtcNow;
            _lastTimestamp = 0;
            _frames = 0;
            Intervals.Clear();

            var process = Process.GetCurrentProcess();
            _cpuAtStart = process.TotalProcessorTime;
            _workingSetAtStart = process.WorkingSet64;
            _privateBytesAtStart = process.PrivateMemorySize64;

            if (!_renderingHooked)
            {
                CompositionTarget.Rendering += OnRendering;
                _renderingHooked = true;
            }

            if (!_exitHooked && Application.Current is { } application)
            {
                application.Exit += OnApplicationExit;
                _exitHooked = true;
            }
        }
    }

    private static void EndSegment(string reason)
    {
        string? path = null;
        lock (Gate)
        {
            if (!_segmentActive)
            {
                return;
            }

            _segmentActive = false;
            if (_renderingHooked)
            {
                CompositionTarget.Rendering -= OnRendering;
                _renderingHooked = false;
            }

            try
            {
                path = WriteReport(reason);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[FrontedPerf] write failed: {ex}");
            }

            Intervals.Clear();
            _frames = 0;
            _lastTimestamp = 0;
        }

        if (path is not null)
        {
            Debug.WriteLine($"[FrontedPerf] wrote {path}");
        }
    }

    private static void OnRendering(object? sender, EventArgs e)
    {
        lock (Gate)
        {
            if (!_segmentActive)
            {
                return;
            }

            var timestamp = Stopwatch.GetTimestamp();
            if (_lastTimestamp != 0)
            {
                Intervals.Add((timestamp - _lastTimestamp) * 1000D / Stopwatch.Frequency);
            }

            _lastTimestamp = timestamp;
            _frames++;

            ApplyStress();

            // 每秒抓一次窗口呈现状态，避免窗口隐藏后无法读取。
            if (_frames % 120 == 0)
            {
                foreach (var windowId in Entries.Keys.ToArray())
                {
                    CaptureDescriptor(windowId);
                }
            }
        }
    }

    private const string StressVariable = "BPSYS_FRONTED_PERF_STRESS";

    private static readonly bool StressEnabled =
        Environment.GetEnvironmentVariable(StressVariable) is "1" or "true" or "TRUE";

    private static int _stressAppliedWindows;

    /// <summary>
    /// 压测模式：为每个可见前台窗口施加连续位移，制造每帧脏区；
    /// 仅当 <c>BPSYS_FRONTED_PERF_STRESS=1</c> 时启用，用于对比不同呈现模式的持续重绘代价。
    /// </summary>
    private static void ApplyStress()
    {
        if (!StressEnabled)
        {
            return;
        }

        foreach (var entry in Entries.Values)
        {
            if (!entry.Window.IsVisible || entry.Window.Content is not FrameworkElement content)
            {
                continue;
            }

            if (content.RenderTransform is TranslateTransform existing && existing.HasAnimatedProperties)
            {
                continue;
            }

            var transform = new TranslateTransform();
            content.RenderTransform = transform;
            var animX = new System.Windows.Media.Animation.DoubleAnimation(0, 18, TimeSpan.FromSeconds(1))
            {
                AutoReverse = true,
                RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever
            };
            System.Windows.Media.Animation.Timeline.SetDesiredFrameRate(animX, 240);
            transform.BeginAnimation(TranslateTransform.XProperty, animX);
            var animY = new System.Windows.Media.Animation.DoubleAnimation(0, 9, TimeSpan.FromSeconds(1.3))
            {
                AutoReverse = true,
                RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever
            };
            System.Windows.Media.Animation.Timeline.SetDesiredFrameRate(animY, 240);
            transform.BeginAnimation(TranslateTransform.YProperty, animY);
            _stressAppliedWindows++;
        }
    }

    private static void OnApplicationExit(object? sender, ExitEventArgs e)
    {
        EndSegment("application-exit");
    }

    private static string? WriteReport(string reason)
    {
        if (_frames == 0 || Intervals.Count == 0)
        {
            return null;
        }

        var endedUtc = DateTime.UtcNow;
        var duration = endedUtc - _segmentStartUtc;
        var durationMs = Math.Max(1D, duration.TotalMilliseconds);
        var ordered = Intervals.OrderBy(x => x).ToArray();

        var process = Process.GetCurrentProcess();
        var cpuDelta = process.TotalProcessorTime - _cpuAtStart;

        var windows = LastDescriptors.Values
            .OrderBy(x => x.WindowId, StringComparer.Ordinal)
            .Select(x => new
            {
                x.WindowId,
                x.Width,
                x.Height,
                x.PresentationMode,
                x.AlphaState,
                x.UpgradeMs,
                x.DpiScale,
                x.BackgroundText,
                x.AllowsTransparency,
                x.ChromeText,
                openTrace = FrontedOpenTrace.Take(x.WindowId)
            })
            .ToArray();

        var payload = new
        {
            schemaVersion = 1,
            reason,
            startedAtUtc = _segmentStartUtc.ToString("O", CultureInfo.InvariantCulture),
            endedAtUtc = endedUtc.ToString("O", CultureInfo.InvariantCulture),
            durationMs = Math.Round(durationMs, 1),
            frames = _frames,
            fps = Math.Round(_frames / (durationMs / 1000D), 2),
            meanMs = Math.Round(Intervals.Average(), 3),
            p50Ms = Math.Round(Percentile(ordered, 50), 3),
            p95Ms = Math.Round(Percentile(ordered, 95), 3),
            p99Ms = Math.Round(Percentile(ordered, 99), 3),
            maxMs = Math.Round(ordered[^1], 3),
            cpuPercentSingleCore = Math.Round(cpuDelta.TotalMilliseconds / durationMs * 100D, 2),
            stressEnabled = StressEnabled,
            stressAppliedWindows = _stressAppliedWindows,
            renderTier = RenderCapability.Tier >> 16,
            processorCount = Environment.ProcessorCount,
            osBuild = Environment.OSVersion.Version.Build,
            frameMilestones = new
            {
                under16_7ms = Intervals.Count(x => x <= 1000D / 60D),
                under8_3ms = Intervals.Count(x => x <= 1000D / 120D),
                under4_2ms = Intervals.Count(x => x <= 1000D / 240D)
            },
            process = new
            {
                workingSetStartMb = Math.Round(_workingSetAtStart / 1048576D, 1),
                workingSetEndMb = Math.Round(process.WorkingSet64 / 1048576D, 1),
                privateStartMb = Math.Round(_privateBytesAtStart / 1048576D, 1),
                privateEndMb = Math.Round(process.PrivateMemorySize64 / 1048576D, 1)
            },
            windows
        };

        Directory.CreateDirectory(OutputDirectory);
        var fileName = $"fronted-perf-{_segmentStartUtc.ToLocalTime():yyyyMMdd-HHmmss}.json";
        var path = Path.Combine(OutputDirectory, fileName);
        File.WriteAllText(path, JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
        return path;
    }

    private static DispatcherTimer? _heartbeatTimer;
    private static long _lastHeartbeatTimestamp;

    /// <summary>
    /// 启动 UI 线程心跳，用于定位主题切换/批量开窗这类"整段卡住"的问题：
    /// 心跳间隔超过 50 ms 就记一条 <c>uiStall</c> 事件。
    /// </summary>
    internal static void StartUiHeartbeat()
    {
        if (!Enabled || _heartbeatTimer is not null)
        {
            return;
        }

        var dispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        _lastHeartbeatTimestamp = Stopwatch.GetTimestamp();
        _heartbeatTimer = new DispatcherTimer(DispatcherPriority.Input, dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(8)
        };
        _heartbeatTimer.Tick += (_, _) =>
        {
            var now = Stopwatch.GetTimestamp();
            var gapMs = Stopwatch.GetElapsedTime(_lastHeartbeatTimestamp, now).TotalMilliseconds;
            _lastHeartbeatTimestamp = now;
            if (gapMs > 50D)
            {
                RecordEvent("uiStall", gapMs);
            }
        };
        _heartbeatTimer.Start();
    }

    /// <summary>
    /// 把一条带耗时的离散事件追加到性能目录下的 <c>fronted-events.log</c>。
    /// </summary>
    /// <param name="name">事件名。</param>
    /// <param name="elapsedMs">耗时（毫秒）。</param>
    internal static void RecordEvent(string name, double elapsedMs)
    {
        if (!Enabled)
        {
            return;
        }

        // 同步写盘会自我放大被观测的卡顿（Defender 实时扫描时单次可达 100 ms），
        // 这里只入队，由后台定时器批量落盘。
        EventQueue.Enqueue($"{DateTime.Now:HH:mm:ss.fff}	{name}	{elapsedMs:F1}");
        EnsureEventFlusher();
    }

    /// <summary>
    /// 断言当前线程持有应用 Dispatcher；仅在诊断开启时记录违规点，不改变生产行为。
    /// </summary>
    /// <param name="site">调用点名称。</param>
    internal static void AssertUiThread(string site)
    {
        if (!Enabled)
        {
            return;
        }

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            return;
        }

        RecordEvent("threadViolation:" + site, 0);
        Debug.WriteLine($"[FrontedPerf] UI thread violation at {site} (thread {Environment.CurrentManagedThreadId}).");
    }

    private static void EnsureEventFlusher()
    {
        if (_eventFlushTimer is not null)
        {
            return;
        }

        lock (EventFileGate)
        {
            _eventFlushTimer ??= new Timer(_ => FlushEvents(), null, 400, 400);
        }
    }

    private static void FlushEvents()
    {
        if (EventQueue.IsEmpty)
        {
            return;
        }

        var builder = new System.Text.StringBuilder();
        while (EventQueue.TryDequeue(out var line))
        {
            builder.AppendLine(line);
        }

        if (builder.Length == 0)
        {
            return;
        }

        try
        {
            lock (EventFileGate)
            {
                Directory.CreateDirectory(OutputDirectory);
                File.AppendAllText(Path.Combine(OutputDirectory, "fronted-events.log"), builder.ToString());
            }
        }
        catch
        {
            // 诊断写入失败不影响业务。
        }
    }

    private static void CaptureDescriptor(string windowId)
    {
        try
        {
            if (!Entries.TryGetValue(windowId, out var entry) || !entry.Window.IsVisible)
            {
                return;
            }

            var dpi = VisualTreeHelper.GetDpi(entry.Window);
            var descriptor = entry.DescriptorProvider();
            LastDescriptors[windowId] = descriptor with
            {
                Width = Math.Round(descriptor.Width, 1),
                Height = Math.Round(descriptor.Height, 1),
                DpiScale = Math.Round(dpi.DpiScaleX, 3)
            };
        }
        catch
        {
            // 窗口正在关闭时读取属性可能失败，忽略该窗口。
        }
    }

    private static double Percentile(double[] ordered, double percentile)
    {
        if (ordered.Length == 0)
        {
            return 0D;
        }

        var rank = percentile / 100D * (ordered.Length - 1);
        var low = (int)Math.Floor(rank);
        var high = (int)Math.Ceiling(rank);
        if (low == high)
        {
            return ordered[low];
        }

        return ordered[low] + (ordered[high] - ordered[low]) * (rank - low);
    }

    private static bool ResolveEnabled()
    {
        var raw = Environment.GetEnvironmentVariable(EnableVariable);
        return raw is not null
               && (raw.Equals("1", StringComparison.OrdinalIgnoreCase)
                   || raw.Equals("true", StringComparison.OrdinalIgnoreCase)
                   || raw.Equals("on", StringComparison.OrdinalIgnoreCase));
    }

    private static string ResolveOutputDirectory()
    {
        var raw = Environment.GetEnvironmentVariable(DirectoryVariable);
        if (!string.IsNullOrWhiteSpace(raw))
        {
            return raw;
        }

        return Path.Combine(Path.GetTempPath(), "neo-bpsys-wpf-perf");
    }

    private sealed class Entry(Window window, Func<FrontedWindowPerfDescriptor> descriptorProvider)
    {
        internal Window Window { get; } = window;
        internal Func<FrontedWindowPerfDescriptor> DescriptorProvider { get; } = descriptorProvider;
        internal DependencyPropertyChangedEventHandler? VisibilityChanged { get; set; }
    }
}
