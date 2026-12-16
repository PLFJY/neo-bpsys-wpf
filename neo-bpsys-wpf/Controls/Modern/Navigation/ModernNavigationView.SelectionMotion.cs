// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License. Adapted from NavigationView.cpp, PlayIndicatorAnimations.
#nullable enable
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace neo_bpsys_wpf.Controls.Modern.Navigation;

public partial class ModernNavigationView
{
    private double _indicatorTimeScale = 1;
    private int _indicatorAnimationVersion;
    private int _indicatorRequestVersion;
    private FrameworkElement? _activeSelectionIndicator;

    private void OnTopOverflowSelectionLayoutUpdated(object? sender, EventArgs e)
    {
        if (!_pendingTopOverflowSelectionAnimation || !IsLoaded || !ReferenceEquals(_selectedEntry, _pendingTopOverflowSelectedEntry))
        {
            LayoutUpdated -= OnTopOverflowSelectionLayoutUpdated;
            ClearPendingTopOverflowSelectionAnimation();
            return;
        }
        var selected = _pendingTopOverflowSelectedEntry;
        if (GetTopSelectionIndicator(selected) is null) return;
        LayoutUpdated -= OnTopOverflowSelectionLayoutUpdated;
        var previous = _pendingTopOverflowPreviousSelectionEntry;
        ClearPendingTopOverflowSelectionAnimation();
        AnimateIndicators(previous, selected);
    }

    private void ClearPendingTopOverflowSelectionAnimation()
    {
        _pendingTopOverflowPreviousSelectionEntry = null;
        _pendingTopOverflowSelectedEntry = null;
        _pendingTopOverflowSelectionAnimation = false;
    }

    private void AnimateSelectionIndicator(ModernNavigationEntry? previous, ModernNavigationEntry? next)
    {
        if (!IsLoaded) return;
        var version = ++_indicatorRequestVersion;
        if (!IsAnimationEnabled || !Motion.ApplicationMotion.IsEnabled || next is null)
        {
            StopSelectionIndicatorMotion();
            return;
        }
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (version == _indicatorRequestVersion && IsLoaded) AnimateIndicators(previous, next);
        }));
    }

    private void AnimateIndicators(ModernNavigationEntry? previous, ModernNavigationEntry? next)
    {
        var horizontal = PaneDisplayMode == ModernNavigationViewPaneDisplayMode.Top;
        var oldIndicator = _activeSelectionIndicator is { IsVisible: true } active ? active
            : horizontal ? GetTopSelectionIndicator(previous) : GetSideSelectionIndicator(previous);
        var newIndicator = horizontal ? GetTopSelectionIndicator(next) : GetSideSelectionIndicator(next);
        if (newIndicator is not null && ReferenceEquals(newIndicator, _animatedNextSelectionIndicator)) return;
        StopSelectionIndicatorMotion();
        _activeSelectionIndicator = newIndicator;
        if (newIndicator is null || ReferenceEquals(oldIndicator, newIndicator) || !IsAnimationEnabled || !neo_bpsys_wpf.Controls.Modern.Motion.ApplicationMotion.IsEnabled) return;
        if (oldIndicator is null) return; // Upstream reveals the first selection without a separate appear animation.
        var root = horizontal ? (FrameworkElement?)_topNavigationRoot : _paneContentGrid;
        if (root is null) return;
        Point from, to;
        try { from = oldIndicator.TranslatePoint(new Point(), root); to = newIndicator.TranslatePoint(new Point(), root); }
        catch (InvalidOperationException)
        {
            // Popup content has a separate presentation source. Compare both
            // indicators in screen coordinates before choosing the animation.
            if (PresentationSource.FromVisual(oldIndicator) is null || PresentationSource.FromVisual(newIndicator) is null) return;
            from = root.PointFromScreen(oldIndicator.PointToScreen(new Point()));
            to = root.PointFromScreen(newIndicator.PointToScreen(new Point()));
        }
        _indicatorTimeScale = Motion.ApplicationMotion.SelectionIndicatorTimeScale;
        _animatedPreviousSelectionIndicator = oldIndicator;
        _animatedNextSelectionIndicator = newIndicator;
        var sameDepth = horizontal ? Math.Abs(from.Y - to.Y) < .5 : Math.Abs(from.X - to.X) < .5;
        if (PresentationSource.FromVisual(oldIndicator) != PresentationSource.FromVisual(newIndicator)) sameDepth = false;
        var offset = horizontal ? to.X - from.X : to.Y - from.Y;
        var oldDimension = Math.Max(1, horizontal ? oldIndicator.ActualWidth : oldIndicator.ActualHeight);
        var newDimension = Math.Max(1, horizontal ? newIndicator.ActualWidth : newIndicator.ActualHeight);
        var oldContainer = oldIndicator.TemplatedParent as FrameworkElement;
        var newContainer = newIndicator.TemplatedParent as FrameworkElement;
        var itemSpan = Math.Max(horizontal ? oldContainer?.ActualWidth ?? oldDimension : oldContainer?.ActualHeight ?? oldDimension,
            horizontal ? newContainer?.ActualWidth ?? newDimension : newContainer?.ActualHeight ?? newDimension);
        if (sameDepth && Math.Abs(offset) > 2 * itemSpan)
        {
            PlayDistantSelectionIndicatorMotion(oldIndicator, newIndicator, horizontal, offset);
            return;
        }
        // Nearby selections retain WinUI's stretch / contract timeline.
        oldIndicator.BeginAnimation(OpacityProperty, Frames(600, (0, 1, null)));
        newIndicator.BeginAnimation(OpacityProperty, Frames(600, (0, 1, null)));
        Play(oldIndicator, 0, offset, oldDimension, newDimension, true);
        Play(newIndicator, -offset, 0, oldDimension, newDimension, false);

        void Play(FrameworkElement indicator, double start, double end, double beginSize, double endSize, bool outgoing)
        {
            EnsureMutableIndicatorTransform(indicator);
            var group = (TransformGroup)indicator.RenderTransform;
            var scale = group.Children.OfType<ScaleTransform>().First();
            var translation = group.Children.OfType<TranslateTransform>().First();
            indicator.RenderTransformOrigin = new Point();
            var indicatorHorizontal = sameDepth ? horizontal : indicator.ActualWidth >= indicator.ActualHeight;
            var dimension = Math.Max(1, indicatorHorizontal ? indicator.ActualWidth : indicator.ActualHeight);
            var beginScale = horizontal ? beginSize / dimension : 1;
            var endScale = horizontal ? endSize / dimension : 1;
            DoubleAnimationUsingKeyFrames scaleAnimation;
            if (sameDepth)
            {
                var positive = start < end;
                var position = Frames(600, (0, positive ? start : start + dimension * (beginScale - 1), null),
                    (200, positive ? end + dimension * (endScale - 1) : end, null));
                translation.BeginAnimation(horizontal ? TranslateTransform.XProperty : TranslateTransform.YProperty, position);
                scaleAnimation = Frames(600, (0, beginScale, null),
                    (200, Math.Abs(end - start) / dimension + (positive ? endScale : beginScale), new KeySpline(.9, .1, 1, .2)),
                    (600, endScale, new KeySpline(.1, .9, .2, 1)));
                scale.BeginAnimation(horizontal ? ScaleTransform.CenterXProperty : ScaleTransform.CenterYProperty,
                    Frames(600, (0, positive ? 0 : dimension, null), (200, positive ? dimension : 0, null)));
                if (outgoing) indicator.BeginAnimation(OpacityProperty, Frames(600, (0, 1, null), (200, 1, null), (600, 0, new KeySpline(.1, .9, .2, 1))));
            }
            else
            {
                if (indicatorHorizontal) scale.CenterX = dimension / 2;
                else scale.CenterY = (outgoing ? from.Y >= to.Y : from.Y < to.Y) ? 0 : dimension;
                scaleAnimation = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(600 * _indicatorTimeScale), FillBehavior = FillBehavior.HoldEnd };
                scaleAnimation.KeyFrames.Add(new LinearDoubleKeyFrame(outgoing ? 1 : 0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
                scaleAnimation.KeyFrames.Add(new LinearDoubleKeyFrame(outgoing ? 0 : 1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(600 * _indicatorTimeScale))));
            }
            if (!outgoing)
            {
                var generation = _indicatorAnimationVersion;
                scaleAnimation.Completed += (_, _) => { if (generation == _indicatorAnimationVersion) StopSelectionIndicatorMotion(); };
            }
            scale.BeginAnimation(indicatorHorizontal ? ScaleTransform.ScaleXProperty : ScaleTransform.ScaleYProperty, scaleAnimation);
        }
    }

    private void PlayDistantSelectionIndicatorMotion(FrameworkElement previous, FrameworkElement next, bool horizontal, double distance)
    {
        // Application adaptation: a remote selection must not stretch a line across the whole pane.
        // Keep WinUI's destination easing, but reveal locally on the side facing the previous item.
        var duration = TimeSpan.FromMilliseconds(Motion.ApplicationMotion.Mode == Core.Enums.PageTransitionAnimationMode.Fast ? 400 : 600);
        var generation = _indicatorAnimationVersion;
        EnsureMutableIndicatorTransform(next);
        var translation = ((TransformGroup)next.RenderTransform).Children.OfType<TranslateTransform>().First();
        var offset = -Math.Sign(distance) * 24d;
        next.RenderTransformOrigin = new Point();
        if (horizontal) translation.X = offset;
        else translation.Y = offset;
        var motion = Animate(offset, 0);
        motion.Completed += (_, _) => { if (generation == _indicatorAnimationVersion) StopSelectionIndicatorMotion(); };
        // Temporary clocks leave final opacity owned by the current template selection triggers.
        previous.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 0, duration) { FillBehavior = FillBehavior.HoldEnd });
        next.BeginAnimation(OpacityProperty, Animate(0, 1));
        translation.BeginAnimation(horizontal ? TranslateTransform.XProperty : TranslateTransform.YProperty, motion);

        DoubleAnimationUsingKeyFrames Animate(double from, double to) => new()
        {
            Duration = duration,
            FillBehavior = FillBehavior.HoldEnd,
            KeyFrames =
            {
                new DiscreteDoubleKeyFrame(from, TimeSpan.Zero),
                new SplineDoubleKeyFrame(to, duration, new KeySpline(.1, .9, .2, 1))
            }
        };
    }

    private DoubleAnimationUsingKeyFrames Frames(int duration, params (int Time, double Value, KeySpline? Spline)[] frames)
    {
        var animation = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(duration * _indicatorTimeScale), FillBehavior = FillBehavior.HoldEnd };
        foreach (var frame in frames)
            animation.KeyFrames.Add(frame.Spline is { } spline
                ? new SplineDoubleKeyFrame(frame.Value, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(frame.Time * _indicatorTimeScale)), spline)
                : new DiscreteDoubleKeyFrame(frame.Value, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(frame.Time * _indicatorTimeScale))));
        return animation;
    }

    private FrameworkElement? GetTopSelectionIndicator(ModernNavigationEntry? entry)
    {
        // A visible child in a hierarchy popup has its own vertical indicator.
        // When its popup is closed, the primary ancestor represents selection.
        if (entry?.Parent is not null && FindNavigationButton(this, entry) is { IsVisible: true } childButton)
        {
            childButton.ApplyTemplate();
            if (childButton.Template?.FindName("SelectionIndicator", childButton) is FrameworkElement childIndicator)
                return childIndicator;
        }
        while (entry?.Parent is { } parent) entry = parent;
        if (entry is null || !PrimaryMenuEntries.Contains(entry) && !FooterMenuEntries.Contains(entry) && !SettingsMenuEntries.Contains(entry)) return null;
        var button = FindNavigationButton(this, entry);
        button?.ApplyTemplate();
        return button?.Template?.FindName("SelectionIndicator", button) as FrameworkElement;
    }

    private FrameworkElement? GetSideSelectionIndicator(ModernNavigationEntry? entry)
    {
        if (entry is null) return null;
        for (var parent = entry.Parent; parent is not null; parent = parent.Parent)
            if (!parent.IsExpanded) entry = parent;
        var button = FindNavigationButton(this, entry);
        button?.ApplyTemplate();
        return button?.Template?.FindName("SelectionIndicator", button) as FrameworkElement;
    }

    private static void EnsureMutableIndicatorTransform(FrameworkElement indicator)
    {
        if (indicator.RenderTransform is TransformGroup group)
        {
            if (group.IsFrozen || group.Children.Any(transform => transform.IsFrozen)) indicator.RenderTransform = group.CloneCurrentValue();
        }
        else indicator.RenderTransform = new TransformGroup { Children = { new ScaleTransform(), new TranslateTransform() } };
    }

    private void StopSelectionIndicatorMotion()
    {
        _indicatorAnimationVersion++;
        _indicatorRequestVersion++;
        foreach (var indicator in new[] { _animatedPreviousSelectionIndicator, _animatedNextSelectionIndicator }.OfType<FrameworkElement>())
        {
            // The current selection model and template triggers own final opacity.
            // Do not retain a SetCurrentValue override for a stale animation target.
            EnsureMutableIndicatorTransform(indicator);
            var group = (TransformGroup)indicator.RenderTransform;
            foreach (var scale in group.Children.OfType<ScaleTransform>())
            {
                foreach (var property in new[] { ScaleTransform.ScaleXProperty, ScaleTransform.ScaleYProperty, ScaleTransform.CenterXProperty, ScaleTransform.CenterYProperty }) scale.BeginAnimation(property, null);
                scale.ScaleX = scale.ScaleY = 1;
                scale.CenterX = scale.CenterY = 0;
            }
            foreach (var translation in group.Children.OfType<TranslateTransform>())
            {
                translation.BeginAnimation(TranslateTransform.XProperty, null);
                translation.BeginAnimation(TranslateTransform.YProperty, null);
                translation.X = translation.Y = 0;
            }
            indicator.RenderTransformOrigin = new Point();
            indicator.BeginAnimation(OpacityProperty, null);
        }
        _animatedPreviousSelectionIndicator = _animatedNextSelectionIndicator = null;
        _activeSelectionIndicator = PaneDisplayMode == ModernNavigationViewPaneDisplayMode.Top
            ? GetTopSelectionIndicator(_selectedEntry) : GetSideSelectionIndicator(_selectedEntry);
    }
}
