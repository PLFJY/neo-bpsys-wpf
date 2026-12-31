using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace neo_bpsys_wpf.Controls.Modern.Scrolling;

/// <summary>同一实际滚动宿主的输入流状态；触摸和卸载只取消滚轮动画。</summary>
internal static class WheelScrollInput
{
    private static readonly ConditionalWeakTable<ScrollViewer, WheelInputSequences> Sequences = new();

    internal static void Initialize(ScrollViewer viewer)
    {
        Sequences.GetValue(viewer, CreateSequence);
        EnableNativePanning(viewer);
    }

    internal static void EnableNativePanning(DependencyObject target)
    {
        if (DependencyPropertyHelper.GetValueSource(target, ScrollViewer.PanningModeProperty).BaseValueSource
            == BaseValueSource.Default && ScrollViewer.GetPanningMode(target) == PanningMode.None)
        {
            target.SetCurrentValue(ScrollViewer.PanningModeProperty, PanningMode.VerticalOnly);
        }
    }

    internal static bool Observe(ScrollViewer viewer, MouseWheelEventArgs e) =>
        Sequences.GetValue(viewer, CreateSequence).Vertical.Observe(e.Delta, e.Timestamp);

    internal static bool ObserveHorizontal(ScrollViewer viewer, MouseWheelEventArgs e) =>
        Sequences.GetValue(viewer, CreateSequence).Horizontal.Observe(e.Delta, e.Timestamp);

    internal static void ResetHorizontal(ScrollViewer viewer)
    {
        if (Sequences.TryGetValue(viewer, out var sequences))
        {
            sequences.Horizontal.Reset();
        }
        ScrollAnimationHelper.CancelHorizontalAnimation(viewer);
    }

    internal static void Reset(ScrollViewer viewer)
    {
        if (Sequences.TryGetValue(viewer, out var sequence))
        {
            sequence.Vertical.Reset();
            sequence.Horizontal.Reset();
        }
        ScrollAnimationHelper.CancelVerticalAnimation(viewer);
        ScrollAnimationHelper.CancelHorizontalAnimation(viewer);
    }

    private static WheelInputSequences CreateSequence(ScrollViewer viewer)
    {
        viewer.Unloaded += OnUnloaded;
        viewer.AddHandler(UIElement.ManipulationStartingEvent,
            new EventHandler<ManipulationStartingEventArgs>(OnManipulationStarting), handledEventsToo: true);
        return new WheelInputSequences();
    }

    private static void OnUnloaded(object sender, RoutedEventArgs e) => Reset((ScrollViewer)sender);

    private static void OnManipulationStarting(object? sender, ManipulationStartingEventArgs e) =>
        Reset((ScrollViewer)sender!);
}

internal sealed class WheelInputSequences
{
    internal WheelInputSequence Vertical { get; } = new();
    internal WheelInputSequence Horizontal { get; } = new();
}
