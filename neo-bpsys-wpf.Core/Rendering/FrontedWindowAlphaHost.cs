using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using Microsoft.Extensions.Logging;

namespace neo_bpsys_wpf.Core.Rendering;

/// <summary>
/// A8 硬件透明窗口宿主的升级状态。
/// </summary>
internal enum FrontedWindowAlphaHostState
{
    /// <summary>尚未开始升级。</summary>
    Idle,

    /// <summary>已安装 WindowChrome，等待渲染层把 X8 目标重建为 A8 目标。</summary>
    Upgrading,

    /// <summary>已切换到 A8 硬件透明路径并应用 <c>WS_EX_LAYERED</c>。</summary>
    AlphaModeApplied,

    /// <summary>升级失败，窗口保持不透明（后续窗口回退旧路径）。</summary>
    Faulted
}

/// <summary>
/// 在不使用 <c>AllowsTransparency=true</c> 的前提下，把前台窗口升级为 A8 硬件透明窗口。
/// </summary>
/// <remarks>
/// 顺序是硬约束：
/// <list type="number">
/// <item>保持 <c>AllowsTransparency=false</c>（否则 WPF 会进入应用管理型分层窗口的 GDI 路径）。</item>
/// <item>安装完整 <see cref="WindowChrome"/> 玻璃边框，让 <c>HwndTarget</c> 以透明 clear color 重建 A8 渲染目标。</item>
/// <item>等待一次渲染边界并确认 <c>CompositionTarget.BackgroundColor.A == 0</c>。</item>
/// <item>给窗口加 <c>WS_EX_LAYERED</c>，并用 <c>WM_STYLECHANGING</c> 钩子保证该样式不被 WPF 清掉。</item>
/// </list>
/// 升级单向不可逆：本窗口生命周期内不回到 X8。
/// </remarks>
internal sealed class FrontedWindowAlphaHost
{
    private const int GwlExStyle = -20;
    private const int WmStyleChanging = 0x007C;
    private const int WsExLayered = 0x00080000;

    private readonly Window _window;
    private readonly HwndSource _source;
    private readonly ILogger? _logger;
    private readonly Func<string>? _windowIdProvider;
    private readonly HwndSourceHook _wndProcHook;

    private WindowChrome? _previousChrome;
    private bool _keepLayeredStyle;
    private int _finalizeAttempts;
    private const int MaxFinalizeAttempts = 120;
    private const int FramesBeforeFinalize = 2;
    private int _frameWaits;
    private bool _waitingForFrames;
    private bool _forceChromeOnNextFinalize;
    private bool _chromeInstalled;
    private long _upgradeStarted;
    private FrontedWindowAlphaHostState _state = FrontedWindowAlphaHostState.Idle;

    /// <summary>
    /// 创建一个 A8 透明窗口宿主。
    /// </summary>
    /// <param name="window">目标窗口，必须已创建 HWND 且 <c>AllowsTransparency=false</c>。</param>
    /// <param name="source">窗口的 <see cref="HwndSource"/>。</param>
    /// <param name="logger">可选日志。</param>
    /// <param name="windowIdProvider">可选窗口标识，用于日志定位。</param>
    internal FrontedWindowAlphaHost(
        Window window,
        HwndSource source,
        ILogger? logger = null,
        Func<string>? windowIdProvider = null)
    {
        _window = window;
        _source = source;
        _logger = logger;
        _windowIdProvider = windowIdProvider;
        _wndProcHook = WndProc;
    }

    /// <summary>升级失败时触发，参数为失败原因。</summary>
    internal event EventHandler<string>? Failed;

    /// <summary>获取当前状态。</summary>
    internal FrontedWindowAlphaHostState State => _state;

    /// <summary>获取升级失败的原因，成功时为 <see langword="null"/>。</summary>
    internal string? FaultReason { get; private set; }

    /// <summary>获取是否已成功运行在 A8 硬件透明路径。</summary>
    internal bool IsApplied => _state == FrontedWindowAlphaHostState.AlphaModeApplied;

    /// <summary>获取从开始升级到完成所用的时间。</summary>
    internal TimeSpan UpgradeDuration { get; private set; }

    /// <summary>
    /// 启动升级流程。所有 WPF 操作都在窗口 UI 线程上以渲染优先级执行。
    /// </summary>
    /// <returns>升级流程已启动时返回 <see langword="true"/>。</returns>
    internal bool BeginUpgrade()
    {
        if (_state != FrontedWindowAlphaHostState.Idle)
        {
            return false;
        }

        var compositionTarget = _source.CompositionTarget;
        if (compositionTarget is null)
        {
            Fault("NoCompositionTarget");
            return false;
        }

        _state = FrontedWindowAlphaHostState.Upgrading;
        _upgradeStarted = Stopwatch.GetTimestamp();
        FrontedOpenTrace.Mark(GetWindowId(), "upgradeStarted");

        // 必须先装钩子：WindowChrome 的创建与后续渲染都可能触发样式改写，
        // 钩子负责在升级完成后把 WS_EX_LAYERED 保留下来。
        _source.AddHook(_wndProcHook);

        try
        {
            _previousChrome = WindowChrome.GetWindowChrome(_window);
            EnsureChromeInstalled();
        }
        catch (Exception ex)
        {
            Fault($"WindowChromeFailed:{ex.GetType().Name}", ex);
            return false;
        }

        // 帧驱动的完成校验：CompositionTarget.Rendering 在每次呈现后触发，
        // 正好对应"chrome 生效后的渲染已经提交"，避免把校验排到 ContextIdle
        // 而与后续窗口的 Show/内容加载互相排队（曾导致 1 s 级延迟）。
        _window.InvalidateVisual();
        StartFrameWait();

        return true;
    }

    /// <summary>
    /// 重新发起一次完成校验。主题切换会在同一帧内改写窗口背景，导致首次校验读到
    /// 不透明的 clear color；窗口在重新断言透明背景后调用本方法再校验一次。
    /// </summary>
    internal void RequestRetry()
    {
        if (_state != FrontedWindowAlphaHostState.Upgrading)
        {
            return;
        }

        _forceChromeOnNextFinalize = true;
        _frameWaits = 0;
        _window.InvalidateVisual();
        StartFrameWait();
    }

    private void StartFrameWait()
    {
        if (_waitingForFrames)
        {
            return;
        }

        _waitingForFrames = true;
        CompositionTarget.Rendering += OnCompositionRendering;
    }

    private void StopFrameWait()
    {
        if (!_waitingForFrames)
        {
            return;
        }

        _waitingForFrames = false;
        CompositionTarget.Rendering -= OnCompositionRendering;
    }

    private void OnCompositionRendering(object? sender, EventArgs e)
    {
        if (_state != FrontedWindowAlphaHostState.Upgrading)
        {
            StopFrameWait();
            return;
        }

        // 升级后至少等两帧再校验，确保 chrome 生效后的渲染已经提交到合成器。
        if (++_frameWaits < FramesBeforeFinalize)
        {
            return;
        }

        FinalizeUpgrade();
    }

    /// <summary>
    /// 移除钩子（窗口关闭时调用）。
    /// </summary>
    internal void Detach()
    {
        StopFrameWait();
        _source.RemoveHook(_wndProcHook);
        _keepLayeredStyle = false;
    }

    private void EnsureChromeInstalled(bool force = false)
    {
        // 主题字典切换会通过样式重新设置 WindowChrome，必须按当前生效值判断，
        // 不能只信一次性的 _chromeInstalled 标记，否则升级会带着不透明 chrome 失败。
        var current = WindowChrome.GetWindowChrome(_window);
        if (!force && _chromeInstalled
            && current is not null
            && current.GlassFrameThickness.Equals(WindowChrome.GlassFrameCompleteThickness)
            && current.CaptionHeight == 0)
        {
            return;
        }

        WindowChrome.SetWindowChrome(_window, new WindowChrome
        {
            GlassFrameThickness = WindowChrome.GlassFrameCompleteThickness,
            CaptionHeight = 0,
            CornerRadius = new CornerRadius(0),
            ResizeBorderThickness = new Thickness(0),
            UseAeroCaptionButtons = false
        });
        _chromeInstalled = true;
    }

    private void FinalizeUpgrade()
    {
        if (_state != FrontedWindowAlphaHostState.Upgrading)
        {
            return;
        }

        var compositionTarget = _source.CompositionTarget;
        if (compositionTarget is null)
        {
            Fault("CompositionTargetLost");
            return;
        }

        EnsureChromeInstalled(force: _forceChromeOnNextFinalize);
        _forceChromeOnNextFinalize = false;

        var clearColor = compositionTarget.BackgroundColor;
        if (clearColor.A != 0)
        {
            // 主题应用会短暂改写窗口背景，先重试若干帧，仍不透明才判定 A8 目标未建立
            //（此时加 WS_EX_LAYERED 只会得到"分层窗口 + 黑底"）。
            _finalizeAttempts++;
            if (_finalizeAttempts < MaxFinalizeAttempts)
            {
                // 下一帧由 OnCompositionRendering 继续校验。
                return;
            }

            Fault($"ClearColorNotTransparent:{clearColor}");
            return;
        }

        try
        {
            _keepLayeredStyle = true;
            var exStyle = GetExtendedStyle();
            SetExtendedStyle(exStyle | WsExLayered);
            if ((GetExtendedStyle() & WsExLayered) == 0)
            {
                Fault("LayeredStyleRejected");
                return;
            }
        }
        catch (Exception ex)
        {
            Fault($"LayeredStyleFailed:{ex.GetType().Name}", ex);
            return;
        }

        StopFrameWait();
        _state = FrontedWindowAlphaHostState.AlphaModeApplied;
        UpgradeDuration = Stopwatch.GetElapsedTime(_upgradeStarted);
        FrontedOpenTrace.Mark(GetWindowId(), $"upgradeApplied(attempts={_finalizeAttempts})");
        _logger?.LogInformation(
            "Fronted window upgraded to A8 hardware alpha. Window: {WindowId}, Duration: {DurationMs} ms",
            GetWindowId(),
            UpgradeDuration.TotalMilliseconds.ToString("F1"));
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmStyleChanging && (int)wParam == GwlExStyle && _keepLayeredStyle)
        {
            var style = Marshal.PtrToStructure<StyleStruct>(lParam);
            style.StyleNew |= WsExLayered;
            Marshal.StructureToPtr(style, lParam, false);
            handled = true;
        }

        return IntPtr.Zero;
    }

    private void Fault(string reason, Exception? exception = null)
    {
        StopFrameWait();
        _state = FrontedWindowAlphaHostState.Faulted;
        FaultReason = reason;
        FrontedOpenTrace.Mark(GetWindowId(), $"upgradeFaulted:{reason}");
        _keepLayeredStyle = false;

        if (exception is null)
        {
            _logger?.LogError(
                "Fronted window A8 alpha upgrade failed. Window: {WindowId}, Reason: {Reason}",
                GetWindowId(),
                reason);
        }
        else
        {
            _logger?.LogError(
                exception,
                "Fronted window A8 alpha upgrade failed. Window: {WindowId}, Reason: {Reason}",
                GetWindowId(),
                reason);
        }

        try
        {
            WindowChrome.SetWindowChrome(_window, _previousChrome);
        }
        catch
        {
            // 失败恢复只是尽力而为，不掩盖原始错误。
        }

        // 本次进程内后续窗口直接走 AllowsTransparency=true 旧路径，避免重复失败。
        FrontedRenderPolicy.DisableHardwareAlphaForSession();
        Failed?.Invoke(this, reason);
    }

    private string GetWindowId()
    {
        return _windowIdProvider?.Invoke() ?? _window.GetType().Name;
    }

    private int GetExtendedStyle()
    {
        return IntPtr.Size == 8
            ? unchecked((int)GetWindowLongPtr64(_source.Handle, GwlExStyle).ToInt64())
            : GetWindowLong32(_source.Handle, GwlExStyle);
    }

    private void SetExtendedStyle(int value)
    {
        if (IntPtr.Size == 8)
        {
            SetWindowLongPtr64(_source.Handle, GwlExStyle, new IntPtr(value));
        }
        else
        {
            SetWindowLong32(_source.Handle, GwlExStyle, value);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StyleStruct
    {
        public int StyleOld;
        public int StyleNew;
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)]
    private static extern int GetWindowLong32(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
    private static extern int SetWindowLong32(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);
}
