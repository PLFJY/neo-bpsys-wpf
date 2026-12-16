#nullable enable

using System;
using System.Windows;

namespace neo_bpsys_wpf.Controls.Modern.Frame;

internal sealed class ModernFrameJournalEntry
{
    private readonly FrameworkElement? _content;
    private readonly Func<FrameworkElement>? _contentFactory;

    public ModernFrameJournalEntry(
        FrameworkElement content,
        Type? pageType,
        object? parameter,
        ModernNavigationTransitionInfo? transitionInfo,
        double horizontalOffset,
        double verticalOffset,
        WeakReference<UIElement>? focusedElement)
    {
        _content = content;
        PageType = pageType;
        Parameter = parameter;
        TransitionInfo = transitionInfo;
        HorizontalOffset = horizontalOffset;
        VerticalOffset = verticalOffset;
        FocusedElement = focusedElement;
    }

    public ModernFrameJournalEntry(
        Func<FrameworkElement> contentFactory,
        Type? pageType,
        object? parameter,
        ModernNavigationTransitionInfo? transitionInfo,
        double horizontalOffset,
        double verticalOffset,
        WeakReference<UIElement>? focusedElement)
    {
        _contentFactory = contentFactory;
        PageType = pageType;
        Parameter = parameter;
        TransitionInfo = transitionInfo;
        HorizontalOffset = horizontalOffset;
        VerticalOffset = verticalOffset;
        FocusedElement = focusedElement;
    }

    public Type? PageType { get; }

    public object? Parameter { get; }

    public ModernNavigationTransitionInfo? TransitionInfo { get; }

    public double HorizontalOffset { get; }

    public double VerticalOffset { get; }

    public WeakReference<UIElement>? FocusedElement { get; }

    public FrameworkElement CreateContent()
    {
        return _content ?? _contentFactory?.Invoke() ?? throw new InvalidOperationException("Journal entry does not contain content.");
    }
}
