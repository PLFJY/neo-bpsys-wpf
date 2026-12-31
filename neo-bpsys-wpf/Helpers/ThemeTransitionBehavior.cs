using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace neo_bpsys_wpf.Helpers;

/// <summary>
/// 主题切换开始时通知页面级过渡动画。
/// 主窗口的主题遮罩动画只覆盖其自身内容层，独立页面/子视图需要单独参与淡入淡出。
/// </summary>
internal static class ThemeTransitionBus
{
    /// <summary>两次通知的最小间隔；主题按钮的绑定回写与显式广播可能在同一轮切换中重复触发。</summary>
    private static readonly TimeSpan DuplicateWindow = TimeSpan.FromMilliseconds(250);

    private static long _lastStartedTicks;

    /// <summary>
    /// 主题切换开始事件。
    /// </summary>
    public static event EventHandler? Started;

    /// <summary>
    /// 通知所有订阅者主题切换开始；250 ms 内的重复通知会被忽略，避免重复播放过渡动画。
    /// </summary>
    public static void NotifyStarted()
    {
        var now = DateTime.UtcNow.Ticks;
        var previous = Interlocked.Read(ref _lastStartedTicks);
        if (now - previous < DuplicateWindow.Ticks)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _lastStartedTicks, now, previous) != previous)
        {
            return;
        }

        Started?.Invoke(null, EventArgs.Empty);
    }
}

/// <summary>
/// 让页面或子视图在主题切换时执行一次轻微的透明度过渡。
/// </summary>
internal static class ThemeTransitionBehavior
{
    private static readonly ConditionalWeakTable<FrameworkElement, EventHandler> Handlers = new();
    private static readonly ConditionalWeakTable<FrameworkElement, DoubleAnimationUsingKeyFrames> Animations = new();

    /// <summary>
    /// 标识是否启用主题切换过渡的附加属性。
    /// </summary>
    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled",
        typeof(bool),
        typeof(ThemeTransitionBehavior),
        new PropertyMetadata(false, OnIsEnabledChanged));

    /// <summary>
    /// 设置是否启用主题切换过渡。
    /// </summary>
    /// <param name="element">目标元素。</param>
    /// <param name="value">是否启用。</param>
    public static void SetIsEnabled(DependencyObject element, bool value)
    {
        element.SetValue(IsEnabledProperty, value);
    }

    /// <summary>
    /// 获取是否启用主题切换过渡。
    /// </summary>
    /// <param name="element">目标元素。</param>
    /// <returns>是否启用。</returns>
    public static bool GetIsEnabled(DependencyObject element)
    {
        return (bool)element.GetValue(IsEnabledProperty);
    }

    private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element)
        {
            return;
        }

        if (e.NewValue is true)
        {
            element.Loaded += Element_OnLoaded;
            element.Unloaded += Element_OnUnloaded;
            if (element.IsLoaded)
            {
                Attach(element);
            }
        }
        else
        {
            Detach(element);
            element.Loaded -= Element_OnLoaded;
            element.Unloaded -= Element_OnUnloaded;
        }
    }

    private static void Element_OnLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement element)
        {
            Attach(element);
        }
    }

    private static void Element_OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement element)
        {
            Detach(element);
        }
    }

    private static void Attach(FrameworkElement element)
    {
        if (Handlers.TryGetValue(element, out _))
        {
            return;
        }

        void Handler(object? sender, EventArgs args) => Animate(element);
        Handlers.Add(element, Handler);
        ThemeTransitionBus.Started += Handler;
    }

    private static void Detach(FrameworkElement element)
    {
        element.BeginAnimation(UIElement.OpacityProperty, null);
        Animations.Remove(element);
        if (!Handlers.TryGetValue(element, out var handler))
        {
            return;
        }

        ThemeTransitionBus.Started -= handler;
        Handlers.Remove(element);
    }

    private static void Animate(FrameworkElement element)
    {
        if (!element.IsVisible || !neo_bpsys_wpf.Controls.Modern.Motion.ApplicationMotion.IsEnabled)
        {
            element.BeginAnimation(UIElement.OpacityProperty, null);
            return;
        }

        // 由最近启用的祖先统一呈现，避免父子两层透明度相乘。
        for (var parent = VisualTreeHelper.GetParent(element); parent is not null; parent = VisualTreeHelper.GetParent(parent))
            if (parent is FrameworkElement ancestor && GetIsEnabled(ancestor)) return;

        // 页面级内容在主题切换时轻微淡出再恢复，使不透明卡片/列表也参与过渡。
        var animation = new DoubleAnimationUsingKeyFrames
        {
            Duration = TimeSpan.FromMilliseconds(500),
            FillBehavior = FillBehavior.Stop
        };
        animation.KeyFrames.Add(new LinearDoubleKeyFrame(1D, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        animation.KeyFrames.Add(new LinearDoubleKeyFrame(0.72D, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(250))));
        animation.KeyFrames.Add(new LinearDoubleKeyFrame(1D, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(500))));
        animation.Completed += (_, _) =>
        {
            if (!Animations.TryGetValue(element, out var current) || !ReferenceEquals(current, animation)) return;
            element.BeginAnimation(UIElement.OpacityProperty, null);
            Animations.Remove(element);
        };
        Animations.Remove(element);
        Animations.Add(element, animation);
        element.BeginAnimation(UIElement.OpacityProperty, animation, HandoffBehavior.SnapshotAndReplace);
    }
}
