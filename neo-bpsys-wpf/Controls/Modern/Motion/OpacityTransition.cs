using System.Windows;
using System.Windows.Media.Animation;

namespace neo_bpsys_wpf.Controls.Modern.Motion;

/// <summary>从当前呈现透明度切换至目标；用于导航滚动条的 83ms 可反向淡入淡出；启用后由本行为持有 Opacity 基值。</summary>
public static class OpacityTransition
{
    /// <summary>目标透明度的附加属性标识符。</summary>
    public static readonly DependencyProperty TargetProperty = DependencyProperty.RegisterAttached(
        "Target", typeof(double), typeof(OpacityTransition), new PropertyMetadata(0d, OnTargetChanged));

    /// <summary>读取目标透明度。</summary>
    /// <param name="element">动画元素。</param>
    /// <returns>最终透明度。</returns>
    public static double GetTarget(DependencyObject element) => (double)element.GetValue(TargetProperty);

    /// <summary>设置目标透明度。</summary>
    /// <param name="element">动画元素。</param>
    /// <param name="value">最终透明度。</param>
    public static void SetTarget(DependencyObject element, double value) => element.SetValue(TargetProperty, value);

    private static void OnTargetChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not FrameworkElement element) return;
        var from = element.Opacity;
        var target = (double)e.NewValue;
        element.BeginAnimation(UIElement.OpacityProperty, null);
        element.Unloaded -= OnUnloaded;
        if (!element.IsLoaded || !ApplicationMotion.IsEnabled || Math.Abs(from - target) < .001)
        {
            element.SetValue(UIElement.OpacityProperty, target);
            return;
        }
        // Keep the presented value as the base until WPF samples the first clock tick.
        // Committing the target here exposes a one-frame jump during reversal.
        element.SetValue(UIElement.OpacityProperty, from);
        element.Unloaded += OnUnloaded;
        var animation = new DoubleAnimation(from, target, TimeSpan.FromMilliseconds(83)) { FillBehavior = FillBehavior.HoldEnd };
        animation.Completed += (_, _) =>
        {
            // An interrupted clock cannot complete; only the current target owns cleanup.
            if (GetTarget(element) != target) return;
            element.BeginAnimation(UIElement.OpacityProperty, null);
            element.SetValue(UIElement.OpacityProperty, target);
            element.Unloaded -= OnUnloaded;
        };
        element.BeginAnimation(UIElement.OpacityProperty, animation, HandoffBehavior.SnapshotAndReplace);
    }

    private static void OnUnloaded(object sender, RoutedEventArgs e)
    {
        var element = (FrameworkElement)sender;
        element.BeginAnimation(UIElement.OpacityProperty, null);
        element.SetValue(UIElement.OpacityProperty, GetTarget(element));
        element.Unloaded -= OnUnloaded;
    }
}
