using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Extensions.Logging;
using neo_bpsys_wpf.Core.Abstractions.Services;
using neo_bpsys_wpf.Core.Events;
using neo_bpsys_wpf.Core.Enums;
using neo_bpsys_wpf.Core.Helpers;
using neo_bpsys_wpf.Core.Models.FrontedLayout;
using neo_bpsys_wpf.Core.Models.FrontedLayout.Behaviors;
using neo_bpsys_wpf.Core.Rendering;
using neo_bpsys_wpf.Core.Services.FrontedLayout;
using Wpf.Ui.Appearance;

namespace neo_bpsys_wpf.Core.Controls;

/// <summary>
/// 前台窗口基类
/// </summary>
public class FrontedWindowBase : Window
{
    private string? _v3CanonicalWindowId;
    private string? _v3DisplayName;
    private Func<string>? _v3DisplayNameFallbackFactory;
    private IFrontedLayoutService? _layoutService;
    private IFrontedRenderer? _renderer;
    private ISharedDataService? _sharedDataService;
    private ISettingsHostService? _settingsHostService;
    private IFrontedBehaviorRuntime? _behaviorRuntime;
    private ILogger? _logger;
    private Canvas? _baseCanvas;
    private Viewbox? _viewbox;
    private bool _isOffscreenMode;
    private bool _offscreenWasVisibleBefore;
    private double _offscreenSavedLeft = double.NaN;
    private double _offscreenSavedTop = double.NaN;
    private double _offscreenSavedOpacity = 1D;
    private bool _offscreenSavedShowInTaskbar = true;
    private bool _offscreenSavedShowActivated = true;
    private bool _offscreenExStyleSaved;
    private IntPtr _offscreenSavedExStyle;
    private bool _isV3LayoutHost;
    private bool _isBoModeSubscribed;
    private bool _isApplicationThemeSubscribed;
    private bool _hasInitialWindowSettingsApplied;
    private bool _allowServiceClose;
    private bool _requestedAllowsTransparency;
    private bool _useHardwareAlpha;
    private bool _alphaUpgradeStarted;
    private HwndSource? _hwndSource;
    private Brush? _layoutBackgroundBrush;
    private FrontedWindowAlphaHost? _alphaHost;
    private FrontedWindowConfig? _lastRenderedConfig;
    private FrontedWindowConfig? _initialConfig;
    private readonly SemaphoreSlim _layoutLoadGate = new(1, 1);
    private readonly SemaphoreSlim _behaviorLifecycleGate = new(1, 1);
    private readonly CancellationTokenSource _windowLifetime = new();
    private CancellationTokenSource? _behaviorAttachCancellation;
    private Task _pendingBehaviorDetach = Task.CompletedTask;
    private int _behaviorGeneration;
    private bool _isClosed;

    private bool _isInternalContentChange = false;

    /// <summary>
    /// 获取 v3 内容控件是否已至少渲染过一次。
    /// </summary>
    public bool IsContentRendered { get; private set; }

    /// <summary>
    /// 获取已加载的 v3 布局在复用前是否需要重新渲染。
    /// </summary>
    public bool IsLayoutDirty { get; private set; }

    /// <summary>
    /// 获取窗口是否以 A8 硬件透明方式呈现。
    /// </summary>
    /// <remarks>
    /// 该模式下 <see cref="Window.AllowsTransparency"/> 恒为 <see langword="false"/>，
    /// 透明由 DWM 合成实现。布局重新加载时不应因透明度属性差异重建窗口。
    /// </remarks>
    public bool UsesHardwareAlphaPresentation => _useHardwareAlpha;

    /// <summary>
    /// 获取行为运行时是否已附加到此窗口。
    /// </summary>
    public bool IsBehaviorAttached { get; private set; }

    /// <summary>
    /// 获取窗口是否处于离屏渲染模式。离屏模式下窗口保持可见但移动到屏幕外，
    /// 以便 DWM / Windows Graphics Capture 以硬件合成方式捕获，用户不可见。
    /// </summary>
    public bool IsOffscreenMode => _isOffscreenMode;

    /// <summary>
    /// 前台窗口基类构造
    /// </summary>
    public FrontedWindowBase()
    {
        MouseLeftButtonDown += OnMouseLeftButtonDown;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.Manual;
        WindowStyle = WindowStyle.None;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        // 前台窗口的背景由布局 WindowSettings.BackgroundColor 决定，不能让 WPF
        // Window 的默认主题背景参与渲染。布局设置是异步加载的，先固定透明背景，
        // 避免深浅主题切换时默认主题资源把透明前台窗口变成不透明底色。
        SetValue(BackgroundProperty, Brushes.Transparent);
    }

    /// <inheritdoc/>
    protected override void OnContentChanged(object oldContent, object newContent)
    {
        if (_isV3LayoutHost)
        {
            base.OnContentChanged(oldContent, newContent);
            return;
        }

        // 防止递归调用：如果是我们自己包装 Viewbox 导致的 Content 改变，直接返回
        if (_isInternalContentChange || newContent is Viewbox vb && vb.Name == "InternalAutoViewbox")
        {
            base.OnContentChanged(oldContent, newContent);
            return;
        }

        _isInternalContentChange = true;

        try
        {
            // 1. 创建 Viewbox 并配置属性
            var viewbox = new Viewbox
            {
                Name = "InternalAutoViewbox",
                Stretch = Stretch.Fill
            };
            ApplyFrontedRenderQualityOptions(viewbox);

            // 2. 创建 Binding (等价于你 XAML 里的 RelativeSource Binding)
            Binding widthBinding = new("Width")
            {
                Source = this, // 直接指向当前 Window
                Mode = BindingMode.OneWay
            };
            Binding heightBinding = new("Height")
            {
                Source = this,
                Mode = BindingMode.OneWay
            };

            viewbox.SetBinding(Viewbox.WidthProperty, widthBinding);
            viewbox.SetBinding(Viewbox.HeightProperty, heightBinding);

            // 3. 将原本的内容移交给 Viewbox
            // 注意：需要先将 Content 置空，否则 newContent 仍然属于 Window 的 Logical Tree，
            // 直接赋值给 Viewbox.Child 会报错
            this.Content = null;
            viewbox.Child = newContent as UIElement;

            // 4. 重新将 Viewbox 设为 Window 的 Content
            this.Content = viewbox;
        }
        finally
        {
            _isInternalContentChange = false;
        }

        base.OnContentChanged(oldContent, this.Content);
    }

    /// <summary>
    /// 将此窗口初始化为由配置驱动的 v3 布局宿主。
    /// </summary>
    /// <param name="canonicalWindowId">窗口 Canonical ID，用于布局加载、行为运行时上下文和缓存键。</param>
    /// <param name="displayName">窗口显示名称，用于窗口标题。</param>
    /// <param name="layoutService">布局服务。</param>
    /// <param name="renderer">前台渲染器。</param>
    /// <param name="sharedDataService">共享数据服务。</param>
    /// <param name="behaviorRuntime">可选的行为运行时。</param>
    /// <param name="logger">可选的日志记录器。</param>
    /// <param name="settingsHostService">可选的设置宿主服务，用于刷新本地化的窗口标题。</param>
    /// <param name="displayNameFallbackFactory">布局未声明 <c>DisplayNames</c> 时，按当前语言获取兼容显示名称的工厂。</param>
    /// <exception cref="ArgumentNullException">当 <paramref name="canonicalWindowId"/>、<paramref name="displayName"/>
    /// 或其他必选参数为 null 时抛出。</exception>
    /// <remarks>
    /// 渲染层只接收渲染所需的最小信息（Canonical ID 和显示名），不持有整个 registration，
    /// 避免 Registry/UI 元数据（PackageId、IsBuiltIn、Kind、WindowType 等）泄漏到渲染层。
    /// </remarks>
    public void InitializeV3LayoutHost(
        string canonicalWindowId,
        string displayName,
        IFrontedLayoutService layoutService,
        IFrontedRenderer renderer,
        ISharedDataService sharedDataService,
        IFrontedBehaviorRuntime? behaviorRuntime,
        ILogger? logger,
        ISettingsHostService? settingsHostService = null,
        Func<string>? displayNameFallbackFactory = null)
    {
        ArgumentNullException.ThrowIfNull(canonicalWindowId);
        ArgumentNullException.ThrowIfNull(displayName);
        ArgumentNullException.ThrowIfNull(layoutService);
        ArgumentNullException.ThrowIfNull(renderer);
        ArgumentNullException.ThrowIfNull(sharedDataService);

        _v3CanonicalWindowId = canonicalWindowId;
        _v3DisplayName = displayName;
        _v3DisplayNameFallbackFactory = displayNameFallbackFactory;
        _layoutService = layoutService;
        _renderer = renderer;
        _sharedDataService = sharedDataService;
        _settingsHostService = settingsHostService;
        _behaviorRuntime = behaviorRuntime;
        _logger = logger;
        _isV3LayoutHost = true;

        RefreshV3WindowTitle();

        _baseCanvas = new Canvas
        {
            Name = FrontedLayoutConstants.BaseCanvasName
        };
        ApplyFrontedRenderQualityOptions(_baseCanvas);

        var viewbox = new Viewbox
        {
            Name = "InternalAutoViewbox",
            Stretch = Stretch.Fill,
            Child = _baseCanvas
        };
        _viewbox = viewbox;
        ApplyFrontedRenderQualityOptions(viewbox);

        Content = viewbox;

        Loaded += OnV3HostLoaded;
        Unloaded += OnV3HostUnloaded;
        Closed += OnV3HostClosed;
        IsVisibleChanged += OnV3HostIsVisibleChanged;

        FrontedRenderDiagnostics.Register(_v3CanonicalWindowId, this, CreatePerfDescriptor);
        if (_settingsHostService is not null)
        {
            _settingsHostService.LanguageSettingChanged += OnLanguageSettingChanged;
        }
    }

    /// <summary>
    /// 重新加载以窗口为中心的 v3 布局和行为运行时。
    /// </summary>
    /// <returns>布局重新加载完成后完成的任务。</returns>
    public async Task ReloadFrontedLayoutAsync()
    {
        await ReloadWindowSettingsAsync();
        await LoadOrReloadContentAsync(force: true);
    }

    /// <summary>
    /// 获取当前活动 v3 布局所请求的透明度值。
    /// </summary>
    /// <returns>请求的透明度值；当没有可用的 v3 布局时返回 <c>null</c>。</returns>
    public async Task<bool?> GetRequestedAllowsTransparencyAsync()
    {
        if (!_isV3LayoutHost || _v3CanonicalWindowId is null || _layoutService is null)
        {
            return null;
        }

        var config = await _layoutService.LoadWindowConfigAsync(_v3CanonicalWindowId);
        return config?.WindowSettings.AllowsTransparency;
    }

    /// <summary>
    /// 重新加载在 WPF 源创建后可安全更改的窗口设置。
    /// </summary>
    /// <returns>设置应用完成后完成的任务。</returns>
    public async Task ReloadWindowSettingsAsync()
    {
        if (!_isV3LayoutHost || _v3CanonicalWindowId is null || _layoutService is null)
        {
            return;
        }

        var config = await _layoutService.LoadWindowConfigAsync(_v3CanonicalWindowId);
        if (config is null)
        {
            return;
        }

        await RunOnDispatcherAsync(() =>
        {
            ApplyWindowSettings(config.WindowSettings, includeSourceAffectingSettings: false);
            return Task.CompletedTask;
        });
    }

    /// <summary>
    /// 仅应用在 WPF 源创建前所需的 v3 窗口设置。
    /// </summary>
    /// <returns>初始窗口设置应用完成后完成的任务。</returns>
    public async Task EnsureInitialWindowSettingsAppliedAsync()
    {
        if (!_isV3LayoutHost
            || _v3CanonicalWindowId is null
            || _layoutService is null
            || _hasInitialWindowSettingsApplied)
        {
            return;
        }

        try
        {
            var config = await _layoutService.LoadWindowConfigAsync(_v3CanonicalWindowId);
            if (config is null)
            {
                _logger?.LogWarning(
                    "Fronted v3 window layout config not found. Window: {WindowTypeName}",
                    _v3CanonicalWindowId);
                return;
            }

            _initialConfig = config;
            await RunOnDispatcherAsync(() =>
            {
                ApplyWindowSettings(config.WindowSettings, includeSourceAffectingSettings: true);
                _hasInitialWindowSettingsApplied = true;
                return Task.CompletedTask;
            });
        }
        catch (Exception ex)
        {
            _logger?.LogError(
                ex,
                "Failed to apply initial fronted v3 window settings. Window: {WindowTypeName}",
                _v3CanonicalWindowId);
        }
    }

    /// <summary>
    /// 加载并渲染 v3 布局内容，或在已渲染控件仍然可用时复用它们。
    /// </summary>
    /// <param name="force">是否强制完整重新加载，即使已渲染内容仍然可用。</param>
    /// <returns>内容渲染或复用完成后完成的任务。</returns>
    public async Task LoadOrReloadContentAsync(bool force = false)
    {
        if (_isClosed || !_isV3LayoutHost
            || _v3CanonicalWindowId is null
            || _layoutService is null
            || _renderer is null
            || _sharedDataService is null
            || _baseCanvas is null)
        {
            return;
        }

        FrontedRenderDiagnostics.AssertUiThread("FrontedWindowBase.LoadOrReloadContentAsync");

        var token = _windowLifetime.Token;
        var entered = false;
        try
        {
            await _layoutLoadGate.WaitAsync(token);
            entered = true;
            token.ThrowIfCancellationRequested();
            if (!force && IsContentRendered && !IsLayoutDirty)
            {
                if (!IsBehaviorAttached)
                {
                    await AttachBehaviorRuntimeAsync();
                }

                return;
            }

            var initialConfig = _initialConfig;
            _initialConfig = null;
            var config = !force && initialConfig is not null
                ? initialConfig
                : await _layoutService.LoadWindowConfigAsync(_v3CanonicalWindowId, token);
            FrontedOpenTrace.Mark(_v3CanonicalWindowId, "configLoaded");
            if (config is null)
            {
                _logger?.LogWarning(
                    "Fronted v3 window layout config not found. Window: {WindowTypeName}",
                    _v3CanonicalWindowId);
                return;
            }

            // 预解码在线程池完成后再渲染：图片解码（大背景图约 15 ms、控件图各数 ms）
            // 不再阻塞 UI 线程的首帧，避免开窗瞬间的界面停顿。失败时渲染路径会同步兜底。
            try
            {
                await _renderer.PrewarmImagesAsync(config, token);
                FrontedOpenTrace.Mark(_v3CanonicalWindowId, "imagesPrewarmed");
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger?.LogDebug(ex, "Fronted v3 图片预解码失败，回退为渲染时同步解码。Window: {WindowTypeName}", _v3CanonicalWindowId);
            }

            await RunOnDispatcherAsync(async () =>
            {
                token.ThrowIfCancellationRequested();
                ApplyCanvasSettings(config.CanvasSettings);
                var settings = _settingsHostService?.Settings;
                _v3DisplayName = FrontedWindowDisplayNameResolver.ResolveDisplayName(
                    config.DisplayNames,
                    settings?.Language ?? LanguageKey.System,
                    settings?.CultureInfo,
                    GetV3DisplayNameFallback());
                RefreshV3WindowTitle();
                await DetachBehaviorRuntimeAsync(FrontedBehaviorStopReason.LayoutReloaded);
                token.ThrowIfCancellationRequested();
                _renderer.RenderToCanvas(_baseCanvas, config, new FrontedRenderContext
                {
                    WindowId = _v3CanonicalWindowId,
                    WindowTypeName = _v3CanonicalWindowId,
                    CanvasName = FrontedLayoutConstants.BaseCanvasName
                });

                FrontedOpenTrace.Mark(_v3CanonicalWindowId, "rendered");
                _lastRenderedConfig = config;
                IsContentRendered = true;
                IsLayoutDirty = false;
                await AttachBehaviorRuntimeAsync();
                FrontedOpenTrace.Mark(_v3CanonicalWindowId, "behaviorsAttached");
            });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger?.LogError(
                ex,
                "Failed to reload fronted v3 window layout. Window: {WindowTypeName}",
                _v3CanonicalWindowId);
        }
        finally
        {
            if (entered) _layoutLoadGate.Release();
        }
    }

    /// <summary>
    /// 将已渲染的 v3 布局内容标记为脏，以便下次加载时刷新控件。
    /// </summary>
    public void MarkLayoutDirty()
    {
        IsLayoutDirty = true;
    }

    /// <summary>
    /// 请求所属窗口服务执行真正的关闭，绕过正常的关闭即隐藏行为。
    /// </summary>
    public void RequestServiceClose()
    {
        _allowServiceClose = true;
        Close();
    }

    /// <summary>
    /// 将行为运行时附加到已渲染的 v3 内容。
    /// </summary>
    /// <returns>行为运行时附加完成后完成的任务。</returns>
    public async Task AttachBehaviorRuntimeAsync()
    {
        if (_isClosed || !_isV3LayoutHost
            || _v3CanonicalWindowId is null
            || _sharedDataService is null
            || _baseCanvas is null
            || _behaviorRuntime is null
            || _lastRenderedConfig is null
            || (!IsVisible && !_isOffscreenMode)
            || IsBehaviorAttached)
        {
            return;
        }

        await RunOnDispatcherAsync(async () =>
        {
            var generation = _behaviorGeneration;
            await _pendingBehaviorDetach;
            await _behaviorLifecycleGate.WaitAsync();
            try
            {
                if (_isClosed || (!IsVisible && !_isOffscreenMode) || generation != _behaviorGeneration || IsBehaviorAttached) return;
                using var cancellation = new CancellationTokenSource();
                _behaviorAttachCancellation = cancellation;
                try
                {
                    await _behaviorRuntime.AttachAsync(new FrontedBehaviorRuntimeContext
                    {
                        WindowId = _v3CanonicalWindowId,
                        WindowType = _v3CanonicalWindowId,
                        RootCanvas = _baseCanvas,
                        WindowConfig = _lastRenderedConfig,
                        SharedDataService = _sharedDataService,
                        IsDesignerPreview = false,
                        Logger = _logger
                    }, cancellation.Token);
                    IsBehaviorAttached = !_isClosed && (IsVisible || _isOffscreenMode) && generation == _behaviorGeneration;
                    if (!IsBehaviorAttached) await _behaviorRuntime.DetachAsync(_v3CanonicalWindowId);
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
                {
                    await _behaviorRuntime.DetachAsync(_v3CanonicalWindowId);
                }
                finally { _behaviorAttachCancellation = null; }
            }
            finally { _behaviorLifecycleGate.Release(); }
        });
    }

    /// <summary>
    /// 让窗口进入离屏渲染模式。窗口保持显示但移动到屏幕外，由 Windows Graphics Capture
    /// 以硬件合成方式捕获；内容仍会被加载并附加行为运行时。
    /// </summary>
    /// <remarks>
    /// 必须在 UI 线程调用。窗口被移动到屏幕外且不显示在任务栏、Alt+Tab 与 Win+Tab 中、不激活，
    /// 用户不可见；退出时会恢复进入前的可见性、位置、透明度、任务栏与窗口样式。
    /// </remarks>
    public async Task EnterOffscreenModeAsync()
    {
        FrontedRenderDiagnostics.AssertUiThread("FrontedWindowBase.EnterOffscreenModeAsync");
        if (_isOffscreenMode)
        {
            await EnsureOffscreenWindowShownAsync();
            return;
        }

        SaveOffscreenWindowState();
        _isOffscreenMode = true;

        try
        {
            await EnsureInitialWindowSettingsAppliedAsync();
            await EnsureOffscreenWindowShownAsync();
            await LoadOrReloadContentAsync();
        }
        catch
        {
            _isOffscreenMode = false;
            RestoreOffscreenWindowState();
            throw;
        }
    }

    /// <summary>
    /// 退出离屏渲染模式并恢复进入前的窗口状态。若窗口最终不可见，会停止行为运行时，
    /// 以便下次正常显示时重新附加。
    /// </summary>
    public Task ExitOffscreenModeAsync()
    {
        FrontedRenderDiagnostics.AssertUiThread("FrontedWindowBase.ExitOffscreenModeAsync");
        if (!_isOffscreenMode)
        {
            return Task.CompletedTask;
        }

        _isOffscreenMode = false;
        RestoreOffscreenWindowState();
        if (!IsVisible)
        {
            DetachBehaviorRuntime(FrontedBehaviorStopReason.WindowHidden);
        }

        return Task.CompletedTask;
    }

    private void SaveOffscreenWindowState()
    {
        _offscreenWasVisibleBefore = IsVisible;
        _offscreenSavedLeft = Left;
        _offscreenSavedTop = Top;
        _offscreenSavedOpacity = Opacity;
        _offscreenSavedShowInTaskbar = ShowInTaskbar;
        _offscreenSavedShowActivated = ShowActivated;
        _offscreenExStyleSaved = false;
        _offscreenSavedExStyle = IntPtr.Zero;
    }

    private async Task EnsureOffscreenWindowShownAsync()
    {
        var hwnd = new WindowInteropHelper(this).EnsureHandle();
        if (hwnd != IntPtr.Zero && !_offscreenExStyleSaved)
        {
            _offscreenSavedExStyle = GetWindowLongPtr(hwnd, GwlExStyle);
            _offscreenExStyleSaved = true;
        }

        bool needShow = PresentationSource.FromVisual(this) is null || !IsVisible;
        if (WindowState != WindowState.Normal) WindowState = WindowState.Normal;
        if (Left != -32000D) Left = -32000D;
        if (Top != -32000D) Top = -32000D;
        if (Opacity != 1D) Opacity = 1D;
        if (ShowInTaskbar) ShowInTaskbar = false;
        if (ShowActivated) ShowActivated = false;
        if (WindowStartupLocation != WindowStartupLocation.Manual) WindowStartupLocation = WindowStartupLocation.Manual;
        if (needShow)
        {
            Show();
            await Dispatcher.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
        }

        ApplyOffscreenWindowStyle();
        TryStartHardwareAlphaUpgrade();
    }

    private void RestoreOffscreenWindowState()
    {
        if (_isClosed)
        {
            return;
        }

        bool wasVisible = _offscreenWasVisibleBefore;
        Opacity = _offscreenSavedOpacity;
        ShowInTaskbar = _offscreenSavedShowInTaskbar;
        ShowActivated = _offscreenSavedShowActivated;
        WindowState = WindowState.Normal;

        double left = _offscreenSavedLeft;
        double top = _offscreenSavedTop;
        if (!double.IsFinite(left) || !double.IsFinite(top))
        {
            var settings = _lastRenderedConfig?.WindowSettings;
            if (settings?.WindowLeft is double layoutLeft && double.IsFinite(layoutLeft))
            {
                left = layoutLeft;
            }

            if (settings?.WindowTop is double layoutTop && double.IsFinite(layoutTop))
            {
                top = layoutTop;
            }
        }

        if (!double.IsFinite(left) || !double.IsFinite(top))
        {
            var workArea = SystemParameters.WorkArea;
            var windowWidth = double.IsFinite(Width) ? Width : 0;
            var windowHeight = double.IsFinite(Height) ? Height : 0;
            var slot = (StringComparer.Ordinal.GetHashCode(_v3CanonicalWindowId ?? string.Empty) & 0x7fffffff) % 8;
            left = workArea.Left + Math.Max(0, (workArea.Width - windowWidth) / 2) + (slot - 4) * 24;
            top = workArea.Top + Math.Max(0, (workArea.Height - windowHeight) / 2) + (slot - 4) * 16;
        }

        Left = left;
        Top = top;
        WindowStartupLocation = WindowStartupLocation.Manual;

        if (wasVisible)
        {
            if (!IsVisible)
            {
                Show();
            }
        }
        else if (IsVisible)
        {
            Hide();
        }

        RestoreOffscreenWindowStyle();
    }

    private void ApplyOffscreenWindowStyle()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        if (!_offscreenExStyleSaved)
        {
            _offscreenSavedExStyle = GetWindowLongPtr(hwnd, GwlExStyle);
            _offscreenExStyleSaved = true;
        }

        long style = GetWindowLongPtr(hwnd, GwlExStyle).ToInt64();
        style &= ~WsExAppWindow;
        style |= WsExToolWindow | WsExNoActivate;
        SetWindowLongPtr(hwnd, GwlExStyle, new IntPtr(style));
        SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, SwpFrameChanged | SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate);
    }

    private void RestoreOffscreenWindowStyle()
    {
        if (!_offscreenExStyleSaved)
        {
            return;
        }

        _offscreenExStyleSaved = false;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        // 离屏期间 AlphaHost 可能给窗口加上 WS_EX_LAYERED；恢复离屏前的样式时
        // 必须保留这个在离屏期间新增的位，否则 A8 硬件透明窗口会失去透明合成。
        const long wsExLayered = 0x00080000L;
        long restored = _offscreenSavedExStyle.ToInt64();
        long current = GetWindowLongPtr(hwnd, GwlExStyle).ToInt64();
        if ((current & wsExLayered) != 0)
        {
            restored |= wsExLayered;
        }

        SetWindowLongPtr(hwnd, GwlExStyle, new IntPtr(restored));
        SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, SwpFrameChanged | SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate);
        _offscreenSavedExStyle = IntPtr.Zero;
    }

    private IntPtr OffscreenWindowProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmStyleChanging && _isOffscreenMode && wParam.ToInt64() == GwlExStyle && lParam != IntPtr.Zero)
        {
            var style = Marshal.PtrToStructure<WindowStyleStruct>(lParam);
            style.NewStyle = (style.NewStyle & ~WsExAppWindow) | WsExToolWindow | WsExNoActivate;
            Marshal.StructureToPtr(style, lParam, false);
        }

        return IntPtr.Zero;
    }

    private void ApplyWindowSettings(FrontedWindowSettings settings, bool includeSourceAffectingSettings)
    {
        FrontedRenderDiagnostics.AssertUiThread("FrontedWindowBase.ApplyWindowSettings");
        if (IsPositiveFinite(settings.WindowWidth))
        {
            Width = settings.WindowWidth;
        }

        if (IsPositiveFinite(settings.WindowHeight))
        {
            Height = settings.WindowHeight;
        }

        Topmost = settings.Topmost;

        if (!_isOffscreenMode && settings.WindowLeft.HasValue)
        {
            Left = settings.WindowLeft.Value;
            WindowStartupLocation = WindowStartupLocation.Manual;
        }

        if (!_isOffscreenMode && settings.WindowTop.HasValue)
        {
            Top = settings.WindowTop.Value;
            WindowStartupLocation = WindowStartupLocation.Manual;
        }

        if (includeSourceAffectingSettings && PresentationSource.FromVisual(this) is null)
        {
            _requestedAllowsTransparency = settings.AllowsTransparency;

            // 请求透明时优先走 A8 硬件透明路径：窗口本身保持 AllowsTransparency=false，
            // 由 OnSourceInitialized 完成 X8→A8 的渲染目标重建与 WS_EX_LAYERED 升级。
            // 升级不可用或失败时回退到旧的 AllowsTransparency=true（GDI 合成）路径。
            if (settings.AllowsTransparency && FrontedRenderPolicy.CanUseHardwareAlpha())
            {
                _useHardwareAlpha = true;
                AllowsTransparency = false;
            }
            else
            {
                _useHardwareAlpha = false;
                AllowsTransparency = settings.AllowsTransparency;
            }
        }

        if (!TryCreateBackgroundBrush(settings.BackgroundColor, out var brush))
        {
            _logger?.LogWarning(
                "Fronted window background color is empty or invalid; falling back to Transparent. Window: {WindowTypeName}, BackgroundColor: {BackgroundColor}",
                _v3CanonicalWindowId,
                settings.BackgroundColor);
        }

        // 背景是布局窗口设置的所有权值，必须写入本地值，不能保留主题样式的
        // Background 来源，否则主题字典切换时样式会重新覆盖透明背景。
        SetValue(BackgroundProperty, brush);
        _layoutBackgroundBrush = brush;

        if (Content is Viewbox viewbox)
        {
            viewbox.Stretch = settings.ViewboxStretch;
        }
    }

    private void ApplyCanvasSettings(FrontedCanvasSettings settings)
    {
        if (_baseCanvas is null)
        {
            return;
        }

        _baseCanvas.Width = settings.CanvasWidth;
        _baseCanvas.Height = settings.CanvasHeight;
        ApplyFrontedRenderQualityOptions(_baseCanvas);
    }

    private static void ApplyFrontedRenderQualityOptions(FrameworkElement element)
    {
        element.UseLayoutRounding = true;
        element.SnapsToDevicePixels = true;
        TextOptions.SetTextFormattingMode(element, TextFormattingMode.Display);
        TextOptions.SetTextRenderingMode(element, TextRenderingMode.ClearType);
        RenderOptions.SetClearTypeHint(element, ClearTypeHint.Enabled);
        RenderOptions.SetBitmapScalingMode(element, BitmapScalingMode.HighQuality);
    }

    /// <inheritdoc/>
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        var hwnd = new WindowInteropHelper(this).Handle;
        var windowSource = PresentationSource.FromVisual(this) as HwndSource
            ?? (hwnd != IntPtr.Zero ? HwndSource.FromHwnd(hwnd) : null);
        if (windowSource is not null)
        {
            _hwndSource = windowSource;
            windowSource.AddHook(OffscreenWindowProc);
        }

        TryStartHardwareAlphaUpgrade();
    }

    /// <inheritdoc/>
    protected override void OnContentRendered(EventArgs e)
    {
        base.OnContentRendered(e);
        TryStartHardwareAlphaUpgrade();
    }

    private void TryStartHardwareAlphaUpgrade()
    {
        if (!_useHardwareAlpha || _isClosed || _alphaUpgradeStarted)
        {
            return;
        }

        // EnsureHandle()（离屏路径在 Show 之前）也会触发 OnSourceInitialized，
        // 此时窗口视觉尚未接入 PresentationSource，但可以通过 HWND 取得 HwndSource。
        // A8 升级必须等窗口真正显示、CompositionTarget 可用后再开始，否则会把
        // 尚不可用的状态误判为升级失败并让窗口以不透明背景显示成黑底。
        if (PresentationSource.FromVisual(this) is not HwndSource source || source.CompositionTarget is null)
        {
            return;
        }

        _alphaUpgradeStarted = true;

        try
        {
            _alphaHost = new FrontedWindowAlphaHost(
                this,
                source,
                _logger,
                () => _v3CanonicalWindowId ?? GetType().Name);
            _alphaHost.Failed += OnAlphaHostFailed;
            _alphaHost.BeginUpgrade();
        }
        catch (Exception ex)
        {
            _logger?.LogError(
                ex,
                "Fronted window hardware alpha setup threw; falling back to legacy transparency for this session. Window: {WindowId}",
                _v3CanonicalWindowId);
            FrontedRenderPolicy.DisableHardwareAlphaForSession();
            _alphaHost = null;
        }
    }

    private void OnAlphaHostFailed(object? sender, string reason)
    {
        _logger?.LogError(
            "Fronted window hardware alpha failed; legacy transparency will be used for later windows. Window: {WindowId}, Reason: {Reason}",
            _v3CanonicalWindowId,
            reason);
    }

    private FrontedWindowPerfDescriptor CreatePerfDescriptor()
    {
        return new FrontedWindowPerfDescriptor(
            _v3CanonicalWindowId ?? GetType().Name,
            double.IsNaN(Width) ? 0D : Width,
            double.IsNaN(Height) ? 0D : Height,
            ResolvePresentationMode(),
            DescribeAlphaState(),
            _alphaHost?.UpgradeDuration.TotalMilliseconds ?? 0D,
            1D,
            DescribeBackground(),
            AllowsTransparency,
            DescribeChrome());
    }

    private string DescribeAlphaState()
    {
        if (_alphaHost is null)
        {
            return "None";
        }

        return _alphaHost.FaultReason is { Length: > 0 } reason
            ? $"{_alphaHost.State}:{reason}"
            : _alphaHost.State.ToString();
    }

    private string DescribeBackground()
    {
        return Background switch
        {
            SolidColorBrush solid => solid.Color.ToString(),
            null => "null",
            _ => Background.GetType().Name
        };
    }

    private string DescribeChrome()
    {
        var chrome = System.Windows.Shell.WindowChrome.GetWindowChrome(this);
        return chrome is null
            ? "none"
            : $"glass={chrome.GlassFrameThickness},caption={chrome.CaptionHeight}";
    }

    private string ResolvePresentationMode()
    {
        if (_alphaHost is { IsApplied: true })
        {
            return "HardwareAlpha";
        }

        if (_useHardwareAlpha)
        {
            return "HardwareAlphaFailed";
        }

        return _requestedAllowsTransparency ? "LegacyLayered" : "Opaque";
    }

    private void OnV3HostLoaded(object sender, RoutedEventArgs e)
    {
        ApplyCurrentApplicationTheme();
        if (!_isApplicationThemeSubscribed && Application.Current is not null)
        {
            ApplicationThemeManager.Changed += OnApplicationThemeChanged;
            _isApplicationThemeSubscribed = true;
        }

        SubscribeBoModeChanged();
    }

    private void OnV3HostUnloaded(object sender, RoutedEventArgs e)
    {
        if (_isOffscreenMode)
        {
            return;
        }

        UnsubscribeBoModeChanged();
        DetachBehaviorRuntime(FrontedBehaviorStopReason.WindowHidden);
    }

    private void OnV3HostClosed(object? sender, EventArgs e)
    {
        _isClosed = true;
        _windowLifetime.Cancel();
        _windowLifetime.Dispose();
        UnsubscribeBoModeChanged();
        if (_isApplicationThemeSubscribed)
        {
            ApplicationThemeManager.Changed -= OnApplicationThemeChanged;
            _isApplicationThemeSubscribed = false;
        }

        if (_settingsHostService is not null)
        {
            _settingsHostService.LanguageSettingChanged -= OnLanguageSettingChanged;
        }

        DetachBehaviorRuntime(FrontedBehaviorStopReason.WindowHidden);
        IsVisibleChanged -= OnV3HostIsVisibleChanged;

        if (_v3CanonicalWindowId is not null)
        {
            FrontedRenderDiagnostics.Unregister(_v3CanonicalWindowId);
        }

        _alphaHost?.Detach();
        _alphaHost = null;
    }

    private void OnApplicationThemeChanged(ApplicationTheme currentApplicationTheme, Color systemAccent)
    {
        ApplyCurrentApplicationTheme();
    }

    private void ApplyCurrentApplicationTheme()
    {
        if (Application.Current is null || (!IsVisible && !_isOffscreenMode))
        {
            return;
        }

        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(new Action(ApplyCurrentApplicationTheme));
            return;
        }

        // 多个主题事件（以及多个前台窗口）在同一帧内只应用一次，避免重复扫描资源字典。
        FrontedRenderScheduler.Schedule(this, ApplyThemeOnDispatcher);
    }

    private void ApplyThemeOnDispatcher()
    {
        FrontedRenderDiagnostics.AssertUiThread("FrontedWindowBase.ApplyThemeOnDispatcher");
        if (Application.Current is null || (!IsVisible && !_isOffscreenMode))
        {
            return;
        }

        // 不再逐窗口调用 ApplicationThemeManager.Apply(this)：全局 Apply 已经替换了
        // Application 资源字典，窗口内的 DynamicResource 会自动更新；逐窗口再扫一遍
        // 资源字典会让每个前台窗口在主题切换时各阻塞一次 UI 线程（9 窗 = 数百 ms）。
        // 这里只需要把 A8 呈现依赖的透明背景重新断言回来。

        // 主题应用可能把窗口背景改回不透明画刷，A8 呈现下必须重新断言透明背景。
        if (_useHardwareAlpha)
        {
            SetValue(BackgroundProperty, _layoutBackgroundBrush ?? Brushes.Transparent);
            _alphaHost?.RequestRetry();
        }
    }

    private void OnLanguageSettingChanged(object? sender, LanguageChangedEventArgs e)
    {
        _ = RefreshV3WindowTitleAsync();
    }

    private void RefreshV3WindowTitle()
    {
        if (_v3DisplayName is null)
        {
            return;
        }

        Title = _v3DisplayName;
    }

    private async Task RefreshV3WindowTitleAsync()
    {
        if (_v3CanonicalWindowId is null || _layoutService is null)
        {
            return;
        }

        try
        {
            var config = await _layoutService.LoadWindowConfigAsync(_v3CanonicalWindowId);
            var settings = _settingsHostService?.Settings;
            _v3DisplayName = FrontedWindowDisplayNameResolver.ResolveDisplayName(
                config.DisplayNames,
                settings?.Language ?? LanguageKey.System,
                settings?.CultureInfo,
                GetV3DisplayNameFallback());
            await RunOnDispatcherAsync(() =>
            {
                RefreshV3WindowTitle();
                return Task.CompletedTask;
            });
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to refresh v3 window display name for {WindowId}.", _v3CanonicalWindowId);
        }
    }

    private string GetV3DisplayNameFallback()
    {
        var fallback = _v3DisplayNameFallbackFactory?.Invoke();
        return string.IsNullOrWhiteSpace(fallback)
            ? _v3DisplayName ?? _v3CanonicalWindowId ?? string.Empty
            : fallback;
    }

    private void OnV3HostIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (!_isV3LayoutHost)
        {
            return;
        }

        if (IsVisible)
        {
            SubscribeBoModeChanged();
            return;
        }

        if (_isOffscreenMode)
        {
            return;
        }

        UnsubscribeBoModeChanged();
        DetachBehaviorRuntime(FrontedBehaviorStopReason.WindowHidden);
    }

    private void SubscribeBoModeChanged()
    {
        if (_sharedDataService is null || _isBoModeSubscribed)
        {
            return;
        }

        _sharedDataService.IsBo3ModeChanged += OnBoModeChanged;
        _isBoModeSubscribed = true;
    }

    private void UnsubscribeBoModeChanged()
    {
        if (_sharedDataService is null || !_isBoModeSubscribed)
        {
            return;
        }

        _sharedDataService.IsBo3ModeChanged -= OnBoModeChanged;
        _isBoModeSubscribed = false;
    }

    private void OnBoModeChanged(object? sender, EventArgs args)
    {
        MarkLayoutDirty();

        if (!IsVisible && !_isOffscreenMode)
        {
            return;
        }

        if (Dispatcher.CheckAccess())
        {
            _ = LoadOrReloadContentAsync();
            return;
        }

        _ = Dispatcher.BeginInvoke(new Action(() => _ = LoadOrReloadContentAsync()));
    }

    private void DetachBehaviorRuntime(FrontedBehaviorStopReason reason = FrontedBehaviorStopReason.WindowHidden)
    {
        _ = DetachBehaviorRuntimeAsync(reason);
    }

    private Task DetachBehaviorRuntimeAsync(FrontedBehaviorStopReason reason = FrontedBehaviorStopReason.WindowHidden)
    {
        ++_behaviorGeneration;
        _behaviorAttachCancellation?.Cancel();
        return _pendingBehaviorDetach = DetachBehaviorRuntimeCoreAsync(reason);
    }

    private async Task DetachBehaviorRuntimeCoreAsync(FrontedBehaviorStopReason reason)
    {
        if (_v3CanonicalWindowId is null || _behaviorRuntime is null)
        {
            return;
        }
        await _behaviorLifecycleGate.WaitAsync();
        try
        {
            try
            {
                if (IsBehaviorAttached)
                    await _behaviorRuntime.StopLoopBehaviorsAsync(_v3CanonicalWindowId, reason);
            }
            finally
            {
                await _behaviorRuntime.DetachAsync(_v3CanonicalWindowId);
                IsBehaviorAttached = false;
            }
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to detach behavior runtime for {WindowId}.", _v3CanonicalWindowId);
        }
        finally { _behaviorLifecycleGate.Release(); }
    }

    private Task RunOnDispatcherAsync(Func<Task> action)
    {
        if (Dispatcher.CheckAccess())
        {
            return action();
        }

        return Dispatcher.InvokeAsync(action).Task.Unwrap();
    }

    private static bool TryCreateBackgroundBrush(string? colorText, out Brush brush)
    {
        brush = Brushes.Transparent;
        if (string.IsNullOrWhiteSpace(colorText))
        {
            return false;
        }

        try
        {
            brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(colorText)!);
            if (brush.CanFreeze)
            {
                brush.Freeze();
            }

            return true;
        }
        catch (FormatException)
        {
            return false;
        }
        catch (NotSupportedException)
        {
            return false;
        }
    }

    private static bool IsPositiveFinite(double value)
    {
        return double.IsFinite(value) && value > 0D;
    }

    private void OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        DragMove();
    }

    /// <inheritdoc/>
    protected override void OnClosing(CancelEventArgs e)
    {
        if (_allowServiceClose)
        {
            base.OnClosing(e);
            return;
        }

        e.Cancel = true;
        Hide();
        base.OnClosing(e);
    }

    private const int GwlExStyle = -20;
    private const int WmStyleChanging = 0x007C;
    private const uint WsExToolWindow = 0x00000080U;
    private const uint WsExAppWindow = 0x00040000U;
    private const uint WsExNoActivate = 0x08000000U;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpFrameChanged = 0x0020;

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowStyleStruct
    {
        public uint Style;
        public uint NewStyle;
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)]
    private static extern IntPtr GetWindowLongPtr32(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr32(IntPtr hWnd, int nIndex, IntPtr value);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr value);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(
        IntPtr hWnd,
        IntPtr hWndInsertAfter,
        int x,
        int y,
        int cx,
        int cy,
        uint flags);

    private static IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex) =>
        IntPtr.Size == 8 ? GetWindowLongPtr64(hWnd, nIndex) : GetWindowLongPtr32(hWnd, nIndex);

    private static IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr value) =>
        IntPtr.Size == 8 ? SetWindowLongPtr64(hWnd, nIndex, value) : SetWindowLongPtr32(hWnd, nIndex, value);
}
