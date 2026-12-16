using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace neo_bpsys_wpf.Controls.Modern.Scrolling;

// Inspired by iNKORE.UI.WPF.Modern ScrollViewerEx smooth wheel scrolling.
// This local control keeps only the project-needed behavior and avoids iNKORE theme/control dependencies.
/// <summary>
/// 现代滚动查看器控件，提供平滑滚轮滚动动画支持。
/// </summary>
public class ModernScrollViewer : ScrollViewer
{
    private const int WmSettingChange = 0x001A;
    private const string AccessibilitySettingsName = "Accessibility";

    private static readonly DependencyPropertyKey IsScrollIndicatorVisiblePropertyKey =
        DependencyProperty.RegisterReadOnly(
            nameof(IsScrollIndicatorVisible),
            typeof(bool),
            typeof(ModernScrollViewer),
            new PropertyMetadata(false));

    /// <summary>
    /// <see cref="IsScrollIndicatorVisible"/> 只读依赖属性的标识符。
    /// </summary>
    public static readonly DependencyProperty IsScrollIndicatorVisibleProperty =
        IsScrollIndicatorVisiblePropertyKey.DependencyProperty;

    private static readonly DependencyPropertyKey IsScrollIndicatorAutoHideEnabledPropertyKey =
        DependencyProperty.RegisterReadOnly(
            nameof(IsScrollIndicatorAutoHideEnabled),
            typeof(bool),
            typeof(ModernScrollViewer),
            new PropertyMetadata(true));

    /// <summary>
    /// <see cref="IsScrollIndicatorAutoHideEnabled"/> 只读依赖属性的标识符。
    /// </summary>
    public static readonly DependencyProperty IsScrollIndicatorAutoHideEnabledProperty =
        IsScrollIndicatorAutoHideEnabledPropertyKey.DependencyProperty;

    /// <summary>
    /// <see cref="IsSmoothScrollingEnabled"/> 依赖属性的标识符。
    /// </summary>
    public static readonly DependencyProperty IsSmoothScrollingEnabledProperty =
        DependencyProperty.Register(
            nameof(IsSmoothScrollingEnabled),
            typeof(bool),
            typeof(ModernScrollViewer),
            new PropertyMetadata(true));

    /// <summary>
    /// <see cref="WheelScrollMultiplier"/> 依赖属性的标识符。
    /// </summary>
    public static readonly DependencyProperty WheelScrollMultiplierProperty =
        DependencyProperty.Register(
            nameof(WheelScrollMultiplier),
            typeof(double),
            typeof(ModernScrollViewer),
            new PropertyMetadata(1.0));

    /// <summary>
    /// <see cref="ScrollAnimationDuration"/> 依赖属性的标识符。
    /// </summary>
    public static readonly DependencyProperty ScrollAnimationDurationProperty =
        DependencyProperty.Register(
            nameof(ScrollAnimationDuration),
            typeof(int),
            typeof(ModernScrollViewer),
            new PropertyMetadata((int)ScrollAnimationHelper.DefaultDuration.TotalMilliseconds));

    /// <summary>
    /// <see cref="ScrollEasingFunction"/> 依赖属性的标识符。
    /// </summary>
    public static readonly DependencyProperty ScrollEasingFunctionProperty =
        DependencyProperty.Register(
            nameof(ScrollEasingFunction),
            typeof(IEasingFunction),
            typeof(ModernScrollViewer),
            new PropertyMetadata(null));

    /// <summary>
    /// <see cref="IsShiftWheelHorizontalScrollingEnabled"/> 依赖属性的标识符。
    /// </summary>
    public static readonly DependencyProperty IsShiftWheelHorizontalScrollingEnabledProperty =
        DependencyProperty.Register(
            nameof(IsShiftWheelHorizontalScrollingEnabled),
            typeof(bool),
            typeof(ModernScrollViewer),
            new PropertyMetadata(false));

    /// <summary>
    /// 配置可由 XAML 覆盖的原生纵向触摸默认值。
    /// </summary>
    static ModernScrollViewer()
    {
        PanningModeProperty.OverrideMetadata(typeof(ModernScrollViewer),
            new FrameworkPropertyMetadata(PanningMode.VerticalOnly));
    }

    /// <summary>
    /// 初始化支持原生纵向触摸平移与有界滚轮动画的滚动宿主。
    /// </summary>
    public ModernScrollViewer()
    {
        _scrollIndicatorTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromSeconds(2)
        };
        _scrollIndicatorTimer.Tick += OnScrollIndicatorTimerTick;
        WheelScrollInput.Initialize(this);
        PreviewMouseWheel += OnPreviewMouseWheel;
        PreviewMouseMove += OnPreviewMouseMove;
        PreviewMouseDown += OnPreviewMouseDown;
        PreviewTouchDown += (_, _) => ShowScrollIndicator();
        GotKeyboardFocus += OnGotKeyboardFocus;
        LostKeyboardFocus += OnLostKeyboardFocus;
        LostMouseCapture += OnLostMouseCapture;
        MouseLeave += OnMouseLeave;
        ScrollChanged += OnScrollChanged;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private readonly DispatcherTimer _scrollIndicatorTimer;
    private HwndSource? _settingsSource;

    /// <summary>
    /// 获取或设置一个值，指示是否启用平滑滚动。
    /// </summary>
    public bool IsSmoothScrollingEnabled
    {
        get => (bool)GetValue(IsSmoothScrollingEnabledProperty);
        set => SetValue(IsSmoothScrollingEnabledProperty, value);
    }

    /// <summary>
    /// 获取或设置滚轮滚动倍率。
    /// </summary>
    public double WheelScrollMultiplier
    {
        get => (double)GetValue(WheelScrollMultiplierProperty);
        set => SetValue(WheelScrollMultiplierProperty, value);
    }

    /// <summary>
    /// 获取或设置滚动动画持续时间（毫秒）。
    /// </summary>
    public int ScrollAnimationDuration
    {
        get => (int)GetValue(ScrollAnimationDurationProperty);
        set => SetValue(ScrollAnimationDurationProperty, value);
    }

    /// <summary>
    /// 获取或设置滚动动画的缓动函数。
    /// </summary>
    public IEasingFunction? ScrollEasingFunction
    {
        get => (IEasingFunction?)GetValue(ScrollEasingFunctionProperty);
        set => SetValue(ScrollEasingFunctionProperty, value);
    }

    /// <summary>
    /// 获取或设置是否将 Shift+滚轮输入交给本控件的水平平滑滚动策略；默认关闭并保留 WPF 原生行为。
    /// </summary>
    public bool IsShiftWheelHorizontalScrollingEnabled
    {
        get => (bool)GetValue(IsShiftWheelHorizontalScrollingEnabledProperty);
        set => SetValue(IsShiftWheelHorizontalScrollingEnabledProperty, value);
    }

    /// <summary>
    /// 获取一个值，指示最近是否有滚动输入或指针活动，供模板显示滚动指示器。
    /// </summary>
    public bool IsScrollIndicatorVisible => (bool)GetValue(IsScrollIndicatorVisibleProperty);

    /// <summary>
    /// 获取系统是否允许自动隐藏滚动条；系统设置要求始终显示时返回 <see langword="false"/>。
    /// </summary>
    public bool IsScrollIndicatorAutoHideEnabled => (bool)GetValue(IsScrollIndicatorAutoHideEnabledProperty);

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        RefreshAutoHidePreference();
        AttachSettingsHook();
    }

    private void AttachSettingsHook()
    {
        DetachSettingsHook();
        _settingsSource = PresentationSource.FromVisual(this) as HwndSource;
        _settingsSource?.AddHook(OnWindowMessage);
    }

    private void DetachSettingsHook()
    {
        if (_settingsSource is not null)
        {
            _settingsSource.RemoveHook(OnWindowMessage);
            _settingsSource = null;
        }
    }

    private IntPtr OnWindowMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == WmSettingChange
            && (lParam == IntPtr.Zero
                || string.Equals(Marshal.PtrToStringUni(lParam), AccessibilitySettingsName, StringComparison.OrdinalIgnoreCase)))
        {
            RefreshAutoHidePreference();
        }

        return IntPtr.Zero;
    }

    private void RefreshAutoHidePreference()
    {
        var shouldAutoHide = true;
        try
        {
            var configuredValue = Registry.GetValue(
                @"HKEY_CURRENT_USER\Control Panel\Accessibility",
                "DynamicScrollbars",
                null);
            if (configuredValue is int value)
                shouldAutoHide = value != 0;
        }
        catch (System.Security.SecurityException)
        {
            // Match WinUI's default when the preference cannot be read.
        }
        catch (System.IO.IOException)
        {
            // Match WinUI's default when the preference cannot be read.
        }

        SetValue(IsScrollIndicatorAutoHideEnabledPropertyKey, shouldAutoHide);
        if (!shouldAutoHide && (ScrollableHeight > 0 || ScrollableWidth > 0))
            SetValue(IsScrollIndicatorVisiblePropertyKey, true);
        else if (shouldAutoHide && !IsMouseOver && !IsMouseCaptureWithin && !IsKeyboardFocusWithin)
            SetValue(IsScrollIndicatorVisiblePropertyKey, false);
    }

    private void OnScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.HorizontalChange != 0 || e.VerticalChange != 0)
        {
            ShowScrollIndicator();
        }
    }

    private void OnPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (IsMouseOver)
        {
            ShowScrollIndicator();
        }
    }

    private void OnPreviewMouseDown(object sender, MouseButtonEventArgs e) => ShowScrollIndicator();

    private void OnGotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) => ShowScrollIndicator();

    private void OnLostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) => ScheduleScrollIndicatorHide();

    private void OnLostMouseCapture(object sender, MouseEventArgs e) => ScheduleScrollIndicatorHide();

    private void OnMouseLeave(object sender, MouseEventArgs e) => ScheduleScrollIndicatorHide();

    private void OnScrollIndicatorTimerTick(object? sender, EventArgs e)
    {
        _scrollIndicatorTimer.Stop();
        if (!IsScrollIndicatorAutoHideEnabled)
            return;
        if (!IsMouseOver && !IsMouseCaptureWithin && !IsKeyboardFocusWithin)
        {
            SetValue(IsScrollIndicatorVisiblePropertyKey, false);
        }
    }

    private void ShowScrollIndicator()
    {
        if (ScrollableHeight <= 0 && ScrollableWidth <= 0)
        {
            return;
        }

        SetValue(IsScrollIndicatorVisiblePropertyKey, true);
        if (!IsScrollIndicatorAutoHideEnabled)
        {
            _scrollIndicatorTimer.Stop();
            return;
        }

        _scrollIndicatorTimer.Stop();
        _scrollIndicatorTimer.Start();
    }

    private void ScheduleScrollIndicatorHide()
    {
        if (!IsScrollIndicatorAutoHideEnabled)
            return;

        _scrollIndicatorTimer.Stop();
        _scrollIndicatorTimer.Start();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        DetachSettingsHook();
        _scrollIndicatorTimer.Stop();
        SetValue(IsScrollIndicatorVisiblePropertyKey, !IsScrollIndicatorAutoHideEnabled
            && (ScrollableHeight > 0 || ScrollableWidth > 0));
        ScrollAnimationHelper.CancelVerticalAnimation(this);
        ScrollAnimationHelper.CancelHorizontalAnimation(this);
    }

    private void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (TryHandleShiftHorizontalWheel(this, e, Keyboard.Modifiers, IsShiftWheelHorizontalScrollingEnabled,
                WheelScrollMultiplier, ScrollAnimationDuration, IsSmoothScrollingEnabled, ScrollEasingFunction))
        {
            return;
        }

        TryHandleSmoothVerticalWheelScroll(
            this,
            e,
            WheelScrollMultiplier,
            ScrollAnimationDuration,
            IsSmoothScrollingEnabled,
            ScrollEasingFunction,
            e.OriginalSource as DependencyObject,
            respectExplicitSelfOwnership: true);
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        if (e.Handled)
        {
            return;
        }

        if (TryHandleShiftHorizontalWheel(this, e, Keyboard.Modifiers, IsShiftWheelHorizontalScrollingEnabled,
                WheelScrollMultiplier, ScrollAnimationDuration, IsSmoothScrollingEnabled, ScrollEasingFunction))
        {
            return;
        }

        if (TryHandleSmoothVerticalWheelScroll(
                this,
                e,
                WheelScrollMultiplier,
                ScrollAnimationDuration,
                IsSmoothScrollingEnabled,
                ScrollEasingFunction,
                e.OriginalSource as DependencyObject,
                respectExplicitSelfOwnership: false))
        {
            return;
        }

        base.OnMouseWheel(e);
    }

    internal static bool TryHandleShiftHorizontalWheel(
        ScrollViewer scrollViewer,
        MouseWheelEventArgs e,
        ModifierKeys modifiers,
        bool isEnabled,
        double wheelScrollMultiplier,
        int scrollAnimationDuration,
        bool isSmoothScrollingEnabled,
        IEasingFunction? easingFunction)
    {
        if (!isEnabled || e.Handled || modifiers != ModifierKeys.Shift)
        {
            return false;
        }

        if (WheelScrollEventGuard.ShouldSuppressOwnerScroll(
                scrollViewer, e, e.OriginalSource as DependencyObject, respectExplicitSelfOwnership: true))
        {
            return false;
        }

        if (e.Delta == 0)
        {
            e.Handled = true;
            return true;
        }

        if (!CanScrollHorizontallyInWheelDirection(scrollViewer, e.Delta))
        {
            WheelScrollInput.ResetHorizontal(scrollViewer);
            return false;
        }

        var continuous = WheelScrollInput.ObserveHorizontal(scrollViewer, e);
        var targetOffset = WheelScrollPolicy.CalculateTarget(scrollViewer.HorizontalOffset,
            ScrollAnimationHelper.GetCurrentHorizontalAnimationTarget(scrollViewer), e.Delta,
            scrollViewer.ScrollableWidth, scrollViewer.ViewportWidth,
            SystemParameters.WheelScrollLines, wheelScrollMultiplier, continuous);
        var effectiveDuration = continuous
            ? Math.Min(scrollAnimationDuration, WheelScrollPolicy.ContinuousDurationMilliseconds)
            : scrollAnimationDuration;

        ScrollAnimationHelper.SmoothScrollToHorizontalOffset(
            scrollViewer,
            targetOffset,
            TimeSpan.FromMilliseconds(Math.Max(0, effectiveDuration)),
            animated: isSmoothScrollingEnabled && effectiveDuration > 0,
            easingFunction);
        e.Handled = true;
        return true;
    }

    private static bool CanScrollHorizontallyInWheelDirection(ScrollViewer scrollViewer, int wheelDelta) => wheelDelta switch
    {
        < 0 => scrollViewer.HorizontalOffset < scrollViewer.ScrollableWidth,
        > 0 => scrollViewer.HorizontalOffset > 0,
        _ => false
    };

    internal static bool TryHandleSmoothVerticalWheelScroll(
        ScrollViewer scrollViewer,
        MouseWheelEventArgs e,
        double wheelScrollMultiplier,
        int scrollAnimationDuration,
        bool isSmoothScrollingEnabled,
        IEasingFunction? easingFunction)
    {
        return TryHandleSmoothVerticalWheelScroll(
            scrollViewer,
            e,
            wheelScrollMultiplier,
            scrollAnimationDuration,
            isSmoothScrollingEnabled,
            easingFunction,
            explicitSource: null);
    }

    internal static bool TryHandleSmoothVerticalWheelScroll(
        ScrollViewer scrollViewer,
        MouseWheelEventArgs e,
        double wheelScrollMultiplier,
        int scrollAnimationDuration,
        bool isSmoothScrollingEnabled,
        IEasingFunction? easingFunction,
        DependencyObject? explicitSource)
    {
        return TryHandleSmoothVerticalWheelScroll(
            scrollViewer,
            e,
            wheelScrollMultiplier,
            scrollAnimationDuration,
            isSmoothScrollingEnabled,
            easingFunction,
            explicitSource,
            respectExplicitSelfOwnership: true);
    }

    internal static bool TryHandleSmoothVerticalWheelScroll(
        ScrollViewer scrollViewer,
        MouseWheelEventArgs e,
        double wheelScrollMultiplier,
        int scrollAnimationDuration,
        bool isSmoothScrollingEnabled,
        IEasingFunction? easingFunction,
        DependencyObject? explicitSource,
        bool respectExplicitSelfOwnership)
    {
        if (!isSmoothScrollingEnabled)
        {
            WheelScrollInput.Reset(scrollViewer);
            return false;
        }

        if (WheelScrollEventGuard.ShouldSkipSmoothScroll(scrollViewer, e, explicitSource, respectExplicitSelfOwnership))
        {
            return false;
        }

        return ScrollVerticalWheel(
            scrollViewer,
            e,
            wheelScrollMultiplier,
            scrollAnimationDuration,
            useSmoothScrolling: true,
            easingFunction);
    }

    internal static bool ScrollVerticalWheel(
        ScrollViewer scrollViewer,
        MouseWheelEventArgs e,
        double wheelScrollMultiplier,
        int scrollAnimationDuration,
        bool useSmoothScrolling,
        IEasingFunction? easingFunction)
    {
        if (e.Handled)
        {
            return false;
        }

        if (e.Delta == 0)
        {
            e.Handled = true; // 原生 WPF 将 zero delta 当作 WheelUp，不能交回原生路径。
            return true;
        }

        if (!CanScrollVerticallyInWheelDirection(scrollViewer, e.Delta))
        {
            WheelScrollInput.Reset(scrollViewer);
            return false;
        }

        var continuous = WheelScrollInput.Observe(scrollViewer, e);
        var targetOffset = WheelScrollPolicy.CalculateTarget(scrollViewer.VerticalOffset,
            ScrollAnimationHelper.GetCurrentVerticalAnimationTarget(scrollViewer), e.Delta,
            scrollViewer.ScrollableHeight, scrollViewer.ViewportHeight,
            SystemParameters.WheelScrollLines, wheelScrollMultiplier, continuous);
        var effectiveDuration = continuous
            ? Math.Min(scrollAnimationDuration, WheelScrollPolicy.ContinuousDurationMilliseconds)
            : scrollAnimationDuration;

        ScrollAnimationHelper.SmoothScrollToVerticalOffset(
            scrollViewer,
            targetOffset,
            TimeSpan.FromMilliseconds(Math.Max(0, effectiveDuration)),
            animated: useSmoothScrolling && effectiveDuration > 0,
            easingFunction);

        e.Handled = true;
        return true;
    }

    internal static bool CanScrollVerticallyInWheelDirection(ScrollViewer scrollViewer, int wheelDelta)
    {
        ArgumentNullException.ThrowIfNull(scrollViewer);

        var currentOffset = scrollViewer.VerticalOffset;
        return wheelDelta switch
        {
            < 0 => currentOffset < scrollViewer.ScrollableHeight,
            > 0 => currentOffset > 0,
            _ => false
        };
    }
}
