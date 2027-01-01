using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using HelixToolkit.Nex.Wpf;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using neo_bpsys_wpf.Core;
using neo_bpsys_wpf.Helix3D;
using neo_bpsys_wpf.Helix3D.Controls;
using neo_bpsys_wpf.Helix3D.Services;

namespace Helix3DBench;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        // Mirror the real app's plugin.Initialize: the Vulkan probe child process enters here.
        var guard = typeof(neo_bpsys_wpf.Helix3D.Plugin).Assembly.GetType("neo_bpsys_wpf.Helix3D.Services.VulkanStartupGuard");
        var tryRunProbe = guard?.GetMethod("TryRunProbe", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        if (tryRunProbe?.Invoke(null, null) is true) return 0;
        var outDir = args.Length > 0 ? args[0] : Path.Combine(AppContext.BaseDirectory, "run");
        var configDir = args.Length > 1 ? args[1] : Path.Combine(AppContext.BaseDirectory, "..", "..", "config");
        Directory.CreateDirectory(outDir);
        var hostBuilder = Host.CreateApplicationBuilder();
        hostBuilder.Logging.ClearProviders();
        hostBuilder.Logging.SetMinimumLevel(LogLevel.Trace);
        hostBuilder.Logging.AddSimpleConsole(o => { o.SingleLine = false; o.TimestampFormat = "HH:mm:ss.fff "; });
        var host = hostBuilder.Build();
        IAppHost.Host = host;
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var window = new BenchWindow(outDir, Path.GetFullPath(configDir));
        app.Run(window);
        return BenchWindow.ExitCode;
    }
}

internal sealed class FrameSample
{
    public double TMs { get; set; }
    public double DtMs { get; set; }
    public long DrawCalls { get; set; }
    public double PrevCompEndMs { get; set; } = double.NaN;
    public double SubmitMs { get; set; } = double.NaN;
    public double CompGapMs { get; set; } = double.NaN;
    public int Gc0 { get; set; }
    public int Gc1 { get; set; }
    public int Gc2 { get; set; }
}

internal sealed class BenchWindow : Window
{
    public static int ExitCode = 1;
    private readonly string _outDir;
    private readonly string _configDir;
    private readonly StringBuilder _log = new();
    private HelixSceneView _scene = null!;
    private HelixViewport _viewport = null!;
    private SceneRenderer Renderer => _scene.Renderer;
    private AssetLibraryService _assets = null!;
    private PackageService _packages = null!;
    private Helix3DSettingsService _settingsService = null!;

    private readonly List<FrameSample> _frames = new();
    private long _measureStartTs;
    private long _measureEndTs;
    private bool _measuring;
    private Task? _loadTask;
    private long _lastTs;
    private int _warmupFrames;
    private readonly List<long> _warmupFrameTs = new();
    private bool _recordWarmup;
    private long _lastCompEndTs;
    private long _beforeTs;
    private long _lastCompTickTs;
    private int _compCount;
    private bool? _requiresCopy;
    private double _windowDpiX, _windowDpiY;
    private DateTimeOffset _warmStartUtc, _warmEndUtc, _measureStartUtc, _measureEndUtc;

    private static readonly (int W, int H) BenchPixels = Environment.GetEnvironmentVariable("HELIX3D_BENCH_RES") switch
    {
        "720" => (1280, 720),
        "1080" => (1920, 1080),
        _ => (2560, 1440)
    };
    private static double RenderWidthPx => BenchPixels.W;
    private static double RenderHeightPx => BenchPixels.H;
    private static readonly int WarmupSeconds = int.TryParse(Environment.GetEnvironmentVariable("HELIX3D_WARMUP_SEC"), out var w) ? w : 10;
    private static readonly int MeasureSeconds = int.TryParse(Environment.GetEnvironmentVariable("HELIX3D_MEASURE_SEC"), out var m) ? m : 60;

    public BenchWindow(string outDir, string configDir)
    {
        _outDir = outDir;
        _configDir = configDir;
        Title = "Helix3DBench";
        if (Environment.GetEnvironmentVariable("HELIX3D_TOPMOST") == "1") Topmost = true;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Background = Brushes.Black;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = 0;
        Top = 0;
        SourceInitialized += (_, _) =>
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            _windowDpiX = dpi.DpiScaleX;
            _windowDpiY = dpi.DpiScaleY;
            Width = RenderWidthPx / _windowDpiX;
            Height = RenderHeightPx / _windowDpiY;
        };
        Loaded += async (_, _) =>
        {
            if (Environment.GetEnvironmentVariable("HELIX3D_TOPMOST") == "1") { Activate(); Focus(); }
            try { await RunAsync(); }
            catch (Exception ex)
            {
                Log("FATAL " + ex);
                ExitCode = 2;
                try { _scene?.DisposeRenderer(); } catch { }
                Close();
            }
        };
        Closed += (_, _) => Application.Current?.Shutdown();
    }

    private void StartWatchdog()
    {
        var dispatcher = Dispatcher;
        string windowLoadTaskStatus() => _loadTask is null ? "<null>" : _loadTask.Status.ToString();
        Task.Run(async () =>
        {
            await Task.Delay(55000);
            Console.WriteLine($"[{DateTime.Now:HH:mm:ss.fff}] WATCHDOG post: loadTask={(windowLoadTaskStatus())}");
            dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
            {
                var pri = SynchronizationContext.Current?.GetType().GetField("_priority", BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(SynchronizationContext.Current);
                Console.WriteLine($"[{DateTime.Now:HH:mm:ss.fff}] WATCHDOG Normal ran thread={Environment.CurrentManagedThreadId} syncCtx={SynchronizationContext.Current?.GetType().Name ?? "<null>"} pri={pri} loadTask={windowLoadTaskStatus()}");
            }));
            await Task.Delay(15000);
            Console.WriteLine($"[{DateTime.Now:HH:mm:ss.fff}] WATCHDOG later: loadTask={(windowLoadTaskStatus())}");
        });
    }

    private void Log(string msg)
    {
        var line = $"[{DateTimeOffset.Now:HH:mm:ss.fff}] {msg}";
        Console.WriteLine(line);
        Console.Out.Flush();
        _log.AppendLine(line);
        try { File.AppendAllText(Path.Combine(_outDir, "harness.log"), line + Environment.NewLine, Encoding.UTF8); } catch { }
    }

    private async Task RunAsync()
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher, DispatcherPriority.Normal));
        Log($"pid={Environment.ProcessId} args out={_outDir} config={_configDir}");
        _settingsService = new Helix3DSettingsService(_configDir);
        _settingsService.Settings.Resolution = BenchPixels switch
        {
            (1920, 1080) => ResolutionPreset.P1080,
            (1280, 720) => ResolutionPreset.P720,
            _ => ResolutionPreset.P1440
        };
        var gfx = _settingsService.Settings.Graphics;
        Log($"settings: Resolution={_settingsService.Settings.Resolution} MaxFps={_settingsService.Settings.MaxFps} Quality={gfx.Quality} RenderScale={gfx.RenderScale} AA={gfx.AntiAliasing} Shadows={gfx.Shadows} Ssao={gfx.SsaoEnabled}/{gfx.SsaoQuality}/samples={gfx.SsaoSamples}/half={gfx.SsaoHalfResolution} Bloom={gfx.BloomEnabled}/{gfx.BloomBlurPasses} Exposure={gfx.Exposure} ActivePackage={_settingsService.Settings.ActivePackageId}");
        var diagMode = Environment.GetEnvironmentVariable("HELIX3D_DIAG") == "1";
        if (!diagMode && (gfx.Quality != QualityLevel.Ultra || Math.Abs(gfx.RenderScale - 1.25) > 1e-6 || gfx.AntiAliasing != AntiAliasingMode.Smaa ||
            gfx.Shadows != ShadowQuality.Ultra || !gfx.SsaoEnabled || gfx.SsaoSamples != 32 || gfx.SsaoHalfResolution ||
            !gfx.BloomEnabled || gfx.BloomBlurPasses != 5 || _settingsService.Settings.Resolution != ResolutionPreset.P1440))
            throw new InvalidOperationException("Frozen benchmark config is not the Ultra/2560x1440 configuration.");

        _assets = new AssetLibraryService(_settingsService);
        _packages = new PackageService(_assets, _settingsService);
        await _assets.InitializeAsync();
        var package = await _packages.GetActiveAsync();
        if (package.Id != "aca2a442f36b41f7a721c4696114c098")
            throw new InvalidOperationException("Unexpected active package: " + package.Id);
        Log($"package={package.Id} '{package.Name}' models={package.Scene.Models.Count} lights={package.Scene.Lights.Count} shots={package.Scene.CameraShots.Count} animations={package.Scene.Animations.Count} preview={package.Scene.PreviewCharacters.Count}");
        Log($"package graphicsOverride={(package.Scene.GraphicsOverride is null ? "null" : "set")} background={package.Scene.BackgroundMode}");

        var scale = gfx.RenderScale;
        var root = new Grid { Width = RenderWidthPx * scale, Height = RenderHeightPx * scale, Background = Brushes.Black };
        _scene = new HelixSceneView { IsInteractive = false, ShowStatusOverlay = false };
        if (Environment.GetEnvironmentVariable("HELIX3D_DEBUG_OVERLAY") == "1") _scene.ShowDebugOverlay = true;
        _scene.MaxFps = int.TryParse(Environment.GetEnvironmentVariable("HELIX3D_MAX_FPS"), out var capOverride)
            ? capOverride
            : _settingsService.Settings.MaxFps;
        Log($"frame pacing: MaxFps={_scene.MaxFps}");
        root.Children.Add(_scene);
        Content = new Viewbox { Stretch = Stretch.Fill, Child = root };
        // The window was already shown; the new content is loaded on the next layout pass.
        var loadWait = Stopwatch.StartNew();
        while (!_scene.IsLoaded && loadWait.ElapsedMilliseconds < 5000) await Task.Delay(20);
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher, DispatcherPriority.Normal));

        var graphics = package.Scene.GraphicsOverride?.Clone() ?? gfx;
        Log($"scene.IsLoaded={_scene.IsLoaded} calling LoadSceneAsync...");
        var sw = Stopwatch.StartNew();
        _loadTask = _scene.LoadSceneAsync(package.Scene, _assets, graphics, CancellationToken.None);
        Log($"loadTask created status={_loadTask.Status}");
        await _loadTask;
        Log($"loadTask awaited done status={_loadTask.Status}");
        Log($"scene loaded in {sw.ElapsedMilliseconds}ms rendererReady={Renderer.IsReady} faulted={Renderer.IsFaulted}");
        if (!Renderer.IsReady) throw new InvalidOperationException("Renderer not ready after LoadSceneAsync");

        _scene.ApplyBackground(package.Scene.BackgroundMode);
        Renderer.Trigger(AnimationTrigger.BpStart);
        var host = _scene.FindName("ViewportHost") as Border;
        var st = Renderer.ShaderStatus;
        Log($"shader status: imageMode={st.IsImageMode} compiled={st.IsCompiled} pending={st.IsPending} failed={st.IsFailed} rendererId={st.RendererId} failure={st.FailureSummary}; viewportHostEffect={(host?.Effect?.GetType().FullName ?? "null")}");
        if (Environment.GetEnvironmentVariable("HELIX3D_NO_WPF_EFFECT") == "1" && host is not null)
        {
            host.Effect = null;
            Log("diagnostic: WPF viewport host effect cleared");
        }

        await ApplyCharactersAsync(package.Scene);

        // Fixed benchmark camera: the built-in authored orbit shot ("环形巡游" defaults).
        var shot = new CameraShotConfig
        {
            Id = "benchmark-orbit",
            Name = "benchmark-orbit",
            Mode = CameraMotionMode.Orbit,
            Position = new Vec3Value(1.9f, 2.05f, -10.2f),
            Target = new Vec3Value(1.9f, 1.25f, 0f),
            Fov = 38f,
            Speed = 0.25f,
            Amplitude = 28f,
            Trigger = "Idle",
            Enabled = true
        };
        if (Environment.GetEnvironmentVariable("HELIX3D_LOOKAWAY") == "1")
        {
            shot.Mode = CameraMotionMode.Static;
            shot.Target = new Vec3Value(1.9f, 2.05f, -40f);
            Log("diagnostic: camera looks away from the scene (culling test)");
        }
        Renderer.SetAction(null);
        Renderer.SetShot(shot);
        Log($"fixed shot: Orbit pos=(1.9,2.05,-10.2) target=(1.9,1.25,0) fov=38 speed=0.25 amplitude=28 (period 4s) ; action=null");

        _viewport = FindVisualChild<HelixViewport>(_scene) ?? throw new InvalidOperationException("HelixViewport not found");
        _viewport.BeforeRender += OnBeforeRender;
        CompositionTarget.Rendering += OnCompositionTick;
        Log($"viewport found; engine={(_viewport.Engine is not null)} client={(_viewport.ViewportClient is not null)}");

        // Wait for the WPF interop session and the first rendered frames.
        var waitSw = Stopwatch.StartNew();
        while (waitSw.ElapsedMilliseconds < 20000 && (_viewport.RenderContext is null || _viewport.ActualWidth <= 0))
            await Task.Delay(50);
        _requiresCopy = ReflectRequiresCopy(_viewport);
        Log($"viewport actual={_viewport.ActualWidth:F2}x{_viewport.ActualHeight:F2} dip; window={ActualWidth:F2}x{ActualHeight:F2} dip dpi={_windowDpiX:F4} physical={ActualWidth * _windowDpiX:F1}x{ActualHeight * _windowDpiY:F1}; RequiresCopy={_requiresCopy}");

        // Warmup: wait until some frames have been submitted, then hold a fixed 10s window.
        await Task.Delay(3000);
        _warmStartUtc = DateTimeOffset.UtcNow;
        _recordWarmup = true;
        await Task.Delay(TimeSpan.FromSeconds(WarmupSeconds));
        _recordWarmup = false;
        _warmEndUtc = DateTimeOffset.UtcNow;
        Log($"warmup done frames={_warmupFrames}");

        _measureStartUtc = DateTimeOffset.UtcNow;
        _measureStartTs = Stopwatch.GetTimestamp();
        _lastTs = 0;
        _frames.Clear();
        _measuring = true;
        await Task.Delay(TimeSpan.FromSeconds(MeasureSeconds));
        _measuring = false;
        _measureEndTs = Stopwatch.GetTimestamp();
        _measureEndUtc = DateTimeOffset.UtcNow;
        OnBeforeRender(null, null); // flush
        _requiresCopy = ReflectRequiresCopy(_viewport) ?? _requiresCopy;
        Log($"measure done frames={_frames.Count} RequiresCopy={_requiresCopy}");

        WriteResults(package, graphics, shot);
        await Task.Delay(1000);
        try { _viewport.BeforeRender -= OnBeforeRender; } catch { }
        try { _scene.DisposeRenderer(); } catch (Exception ex) { Log("dispose renderer: " + ex.Message); }
        ExitCode = 0;
        Close();
    }

    private async Task ApplyCharactersAsync(SceneConfig scene)
    {
        var catalog = _assets.LoadCatalog();
        var entries = catalog.Characters
            .Where(c => !string.IsNullOrWhiteSpace(c.CharacterId))
            .GroupBy(c => c.CharacterId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var applied = new List<string>();
        for (var i = 0; i < 4; i++)
            await ApplyCharacterAsync("bp:sur:" + i, "editor-preview:sur:" + i, false, 4.15f - i * 1.05f, scene, catalog, entries, applied);
        await ApplyCharacterAsync("bp:hunter", "editor-preview:hunter", true, -0.55f, scene, catalog, entries, applied);
        Log("characters: " + string.Join(", ", applied));
        _scene.RefreshStatus();
    }

    private async Task ApplyCharacterAsync(string key, string overrideKey, bool isHunter, float x, SceneConfig scene,
        CharacterCatalog catalog, Dictionary<string, CharacterCatalogEntry> entries, List<string> applied)
    {
        if (!scene.PreviewCharacters.TryGetValue(overrideKey, out var fileName) || string.IsNullOrWhiteSpace(fileName)) return;
        if (!entries.TryGetValue(fileName, out var entry))
        {
            Log($"no catalog mapping for {overrideKey} -> {fileName}");
            return;
        }
        var asset = _assets.FindCharacter(entry.CharacterId);
        if (asset is null)
        {
            Log($"no asset for {entry.CharacterId} ({overrideKey})");
            return;
        }
        catalog.Calibrations.TryGetValue(entry.CharacterId, out var calibration);
        var template = scene.CharacterTransform ?? new TransformValue();
        var multiplier = calibration?.ModelScaleMultiplier is > 0 and var value && double.IsFinite(value) ? (float)value : 1f;
        var extra = (isHunter ? 1.35f : 1f) * multiplier;
        var transform = new TransformValue
        {
            Position = new Vec3Value(
                x + template.Position.X, template.Position.Y + (float)(calibration?.ModelYOffset ?? 0),
                template.Position.Z + (isHunter ? 0.22f : -0.55f)),
            Rotation = new Vec3Value(template.Rotation.X,
                template.Rotation.Y + (isHunter ? 12f : 0f) + (float)(calibration?.ModelYawOffset ?? 0),
                template.Rotation.Z),
            Scale = new Vec3Value(template.Scale.X * extra, template.Scale.Y * extra, template.Scale.Z * extra)
        };
        if (scene.CharacterOverrides.TryGetValue(overrideKey, out var offset) && offset is not null)
        {
            transform.Position = new Vec3Value(transform.Position.X + offset.Position.X,
                transform.Position.Y + offset.Position.Y, transform.Position.Z + offset.Position.Z);
            transform.Rotation = new Vec3Value(transform.Rotation.X + offset.Rotation.X,
                transform.Rotation.Y + offset.Rotation.Y, transform.Rotation.Z + offset.Rotation.Z);
            transform.Scale = new Vec3Value(transform.Scale.X * offset.Scale.X,
                transform.Scale.Y * offset.Scale.Y, transform.Scale.Z * offset.Scale.Z);
        }
        var brightness = scene.CharacterBaseBrightness is { } brightnessMap
                         && brightnessMap.TryGetValue(overrideKey, out var configuredBrightness) && float.IsFinite(configuredBrightness)
            ? Math.Clamp(configuredBrightness, -1f, 1f)
            : 0f;
        var ok = await Renderer.SetRuntimeCharacterAsync(key, asset.Id, transform, true, brightness);
        applied.Add($"{key}={entry.CharacterId}@{asset.Id}:{(ok ? "ok" : "fail")}");
        Log($"runtime character {key} -> {entry.CharacterId} ({asset.Id}) pos=({transform.Position.X:F3},{transform.Position.Y:F3},{transform.Position.Z:F3}) scale={transform.Scale.X:F3} bright={brightness} ok={ok}");
    }

    private void OnCompositionTick(object? sender, EventArgs e)
    {
        if (!_measuring || _viewport is null) return;
        var now = Stopwatch.GetTimestamp();
        var ms = (now - _measureStartTs) * 1000.0 / Stopwatch.Frequency;
        _compCount++;
        if (_frames.Count > 0 && double.IsNaN(_frames[^1].SubmitMs))
            _frames[^1].SubmitMs = ms - _frames[^1].TMs;
        if (_lastCompTickTs != 0)
            _compGap = ms;
        _lastCompTickTs = now;
        _lastCompEndTs = now;
    }
    private double _compGap;

    private void OnBeforeRender(object? sender, object? e)
    {
        if (_measuring && _viewport is not null)
        {
            var now = Stopwatch.GetTimestamp();
            if (_lastTs == 0)
            {
                _lastTs = now;
            }
            else
            {
                var dt = (now - _lastTs) * 1000.0 / Stopwatch.Frequency;
                _frames.Add(new FrameSample
                {
                    TMs = (now - _measureStartTs) * 1000.0 / Stopwatch.Frequency,
                    DtMs = dt,
                    DrawCalls = _viewport.RenderContext is null ? -1 : (long)_viewport.RenderContext.Statistics.DrawCalls,
                    PrevCompEndMs = _lastCompEndTs == 0 ? double.NaN : (now - _lastCompEndTs) * 1000.0 / Stopwatch.Frequency,
                    Gc0 = GC.CollectionCount(0), Gc1 = GC.CollectionCount(1), Gc2 = GC.CollectionCount(2)
                });
                _lastTs = now;
            }
            _beforeTs = now;
        }
        if (_recordWarmup && _viewport is not null)
        {
            var now = Stopwatch.GetTimestamp();
            _warmupFrameTs.Add(now);
            _warmupFrames++;
        }
    }

    private static T? FindVisualChild<T>(DependencyObject root) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            var inner = FindVisualChild<T>(child);
            if (inner is not null) return inner;
        }
        return null;
    }

    private static bool? ReflectRequiresCopy(HelixViewport viewport)
    {
        try
        {
            var lifecycle = typeof(HelixViewport).GetField("_lifecycle", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(viewport);
            if (lifecycle is null) return null;
            var session = lifecycle.GetType().GetProperty("Session")?.GetValue(lifecycle);
            if (session is null) return null;
            var value = session.GetType().GetProperty("RequiresCopy")?.GetValue(session);
            return value as bool?;
        }
        catch { return null; }
    }

    private void WriteResults(Helix3DPackage package, RenderQualitySettings graphics, CameraShotConfig shot)
    {
        var dts = _frames.Select(f => f.DtMs).OrderBy(v => v).ToArray();
        double Mean(IEnumerable<double> v) { double s = 0; int n = 0; foreach (var x in v) { s += x; n++; } return n == 0 ? 0 : s / n; }
        double Pct(double p) => dts.Length == 0 ? 0 : dts[Math.Min(dts.Length - 1, Math.Max(0, (int)Math.Ceiling(p / 100.0 * dts.Length) - 1))];
        long paceEvents = 0, paceAccepted = 0, paceRejected = 0;
        try
        {
            var f = typeof(HelixSceneView).GetField("_paceEvents", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            var fa = typeof(HelixSceneView).GetField("_paceAccepted", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            var fr = typeof(HelixSceneView).GetField("_paceRejected", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            paceEvents = (long)(f?.GetValue(_scene) ?? 0L);
            paceAccepted = (long)(fa?.GetValue(_scene) ?? 0L);
            paceRejected = (long)(fr?.GetValue(_scene) ?? 0L);
        }
        catch { }
        Log($"pacing counters: events={paceEvents} accepted={paceAccepted} rejected={paceRejected} frames={_frames.Count} compTicks={_compCount} compGapMs={_compGap:F2}");
        var totalMs = _frames.Count > 1 ? _frames[^1].TMs - _frames[0].TMs + _frames[0].DtMs : 0;
        var avgFps = totalMs > 0 ? (_frames.Count - 1) * 1000.0 / (_frames[^1].TMs - _frames[0].TMs) : 0;
        var worstCount = Math.Max(1, (int)Math.Round(dts.Length * 0.01, MidpointRounding.ToEven));
        var worstMean = dts.Length == 0 ? 0 : Mean(dts.Skip(dts.Length - worstCount));
        var low1 = worstMean > 0 ? 1000.0 / worstMean : 0;
        // per 1s window average fps
        var secBuckets = new Dictionary<int, List<double>>();
        foreach (var f in _frames)
        {
            var sec = (int)Math.Floor(f.TMs / 1000.0);
            if (!secBuckets.TryGetValue(sec, out var list)) secBuckets[sec] = list = new();
            list.Add(f.DtMs);
        }
        var perSec = secBuckets.OrderBy(kv => kv.Key).Select(kv => new
        {
            second = kv.Key,
            frames = kv.Value.Count,
            avgFps = 1000.0 / Mean(kv.Value),
            maxDtMs = kv.Value.Max(),
            p95DtMs = Sort(kv.Value)[Math.Min(kv.Value.Count - 1, (int)Math.Ceiling(kv.Value.Count * 0.95) - 1)]
        }).ToArray();
        var dc = _frames.Where(f => f.DrawCalls >= 0).Select(f => f.DrawCalls).ToArray();
        var result = new
        {
            generatedAtUtc = DateTimeOffset.UtcNow,
            pid = Environment.ProcessId,
            windowDip = new { width = ActualWidth, height = ActualHeight, dpiX = _windowDpiX, dpiY = _windowDpiY, physicalWidth = ActualWidth * _windowDpiX, physicalHeight = ActualHeight * _windowDpiY },
            viewportDip = new { width = _viewport.ActualWidth, height = _viewport.ActualHeight },
            renderScale = graphics.RenderScale,
            renderTargetPx = new { width = (uint)Math.Round(_viewport.ActualWidth), height = (uint)Math.Round(_viewport.ActualHeight) },
            packageId = package.Id,
            packageName = package.Name,
            resolution = _settingsService.Settings.Resolution.ToString(),
            maxFpsSetting = _settingsService.Settings.MaxFps,
            graphics = (object)graphics,
            settings = (object)_settingsService.Settings,
            shot = new { shot.Mode, shot.Position, shot.Target, shot.Fov, shot.Speed, shot.Amplitude, periodSeconds = 4.0 },
            previewCharacters = package.Scene.PreviewCharacters,
            requiresCopy = _requiresCopy,
            warmup = new { seconds = WarmupSeconds, startUtc = _warmStartUtc, endUtc = _warmEndUtc, frames = _warmupFrames },
            measure = new { seconds = MeasureSeconds, startUtc = _measureStartUtc, endUtc = _measureEndUtc, startTimestamp = _measureStartTs, endTimestamp = _measureEndTs, frequency = Stopwatch.Frequency, frameCount = _frames.Count },
            frameStats = new
            {
                avgFps,
                fps1Low = low1,
                frameTimeMeanMs = Mean(dts),
                frameTimeMinMs = dts.Length > 0 ? dts[0] : 0,
                frameTimeMaxMs = dts.Length > 0 ? dts[^1] : 0,
                p50Ms = Pct(50), p95Ms = Pct(95), p99Ms = Pct(99),
                worst1PercentFrames = worstCount,
                worst1PercentMeanMs = worstMean
            },
            drawCalls = dc.Length == 0 ? null : new { avg = dc.Average(), min = dc.Min(), max = dc.Max(), last = dc[^1], samples = dc.Length },
            rendererReportedFps = _viewport.RenderContext?.Statistics.FramesPerSecond,
            rendererAverageRenderDurationMs = _viewport.RenderContext?.Statistics.AverageRenderDurationMs,
            renderContextWindowSize = _viewport.RenderContext?.WindowSize,
            perSecond = perSec
        };
        var opts = new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        File.WriteAllText(Path.Combine(_outDir, "results.json"), JsonSerializer.Serialize(result, opts), Encoding.UTF8);
        using (var w = new StreamWriter(Path.Combine(_outDir, "frames.csv"), false, new UTF8Encoding(false)))
        {
            w.WriteLine("index,t_ms,dt_ms,draw_calls,prev_comp_end_ms,submit_ms,gc0,gc1,gc2");
            for (var i = 0; i < _frames.Count; i++)
                w.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{i},{_frames[i].TMs:F4},{_frames[i].DtMs:F4},{_frames[i].DrawCalls},{_frames[i].PrevCompEndMs:F4},{_frames[i].SubmitMs:F4},{_frames[i].Gc0},{_frames[i].Gc1},{_frames[i].Gc2}"));
        }
        File.WriteAllText(Path.Combine(_outDir, "harness.log"), _log.ToString(), Encoding.UTF8);
        Log($"RESULT avgFps={avgFps:F2} fps1Low={low1:F2} p95={Pct(95):F2}ms p99={Pct(99):F2}ms avg={Mean(dts):F2}ms max={dts.Max():F2}ms drawCalls={(dc.Length == 0 ? -1 : dc.Average()):F1} requiresCopy={_requiresCopy}");
        Log($"MEASURE_UTC {_measureStartUtc:O} .. {_measureEndUtc:O}");
        Log($"BENCH_DONE");
    }

    private static double[] Sort(List<double> v) { var a = v.ToArray(); Array.Sort(a); return a; }
}
