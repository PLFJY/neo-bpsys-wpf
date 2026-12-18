using Microsoft.Extensions.Logging;
using neo_bpsys_wpf.Core.Abstractions.Services;
using neo_bpsys_wpf.Core.Models.FrontedLayout.Behaviors;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace neo_bpsys_wpf.Core.Services.FrontedLayout;

public sealed class FrontedAnimationRuntime(
    IFrontedAnimationTargetResolver targetResolver,
    IAnimatablePropertyAdapterRegistry adapterRegistry) : IFrontedAnimationRuntime
{
    private readonly object _gate = new();
    private readonly Dictionary<FrameworkElement, RuntimeSession> _sessions = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<FrameworkElement, int> _activeAnimationsByRoot = new(ReferenceEqualityComparer.Instance);
    private EventHandler? _animationActivityChanged;
    private int _activeAnimations;

    public event EventHandler? AnimationActivityChanged
    {
        add => _animationActivityChanged += value;
        remove => _animationActivityChanged -= value;
    }

    public bool HasActiveAnimations => Volatile.Read(ref _activeAnimations) > 0;

    public bool IsAnimating(FrameworkElement root)
    {
        lock (_gate)
        {
            return _activeAnimationsByRoot.TryGetValue(root, out var count) && count > 0;
        }
    }

    private void IncrementActiveAnimation(FrameworkElement root)
    {
        Interlocked.Increment(ref _activeAnimations);
        lock (_gate)
        {
            _activeAnimationsByRoot[root] = _activeAnimationsByRoot.GetValueOrDefault(root) + 1;
        }
    }

    private void DecrementActiveAnimation(FrameworkElement root)
    {
        lock (_gate)
        {
            if (_activeAnimationsByRoot.TryGetValue(root, out var count))
            {
                if (count <= 1)
                {
                    _activeAnimationsByRoot.Remove(root);
                }
                else
                {
                    _activeAnimationsByRoot[root] = count - 1;
                }
            }
        }
        Interlocked.Decrement(ref _activeAnimations);
    }

    private void NotifyAnimationActivityChanged()
    {
        try
        {
            _animationActivityChanged?.Invoke(this, EventArgs.Empty);
        }
        catch
        {
            // 消费者回调异常不应破坏动画执行。
        }
    }

    public FrontedAnimationRuntime()
        : this(new FrontedAnimationTargetResolver(), new FrontedAnimatablePropertyAdapterRegistry())
    {
    }

    public async Task ExecuteAsync(
        IReadOnlyList<FrontedGraphActionRequest> actions,
        FrontedAnimationExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        foreach (var action in actions)
        {
            await ExecuteAsync(action, context, cancellationToken);
        }
    }

    public Task ExecuteAsync(
        FrontedGraphActionRequest action,
        FrontedAnimationExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        return InvokeOnDispatcherAsync(context.Root, () => ExecuteOnDispatcherAsync(action, context, cancellationToken));
    }

    public void ResetTarget(Guid behaviorGuid, FrontedAnimationExecutionContext context)
    {
        InvokeOnDispatcher(context.Root, () =>
        {
            var session = GetSession(context.Root);
            var changed = false;
            foreach (var entry in session.BaseValues.Values
                         .Where(entry => entry.Target.BehaviorGuid == behaviorGuid)
                         .ToArray())
            {
                CancelConflict(session, entry.Target.Element, entry.PropertyName);
                entry.Adapter.ResetValue(entry.Target, entry.PropertyName, entry.BaseValue, context);
                session.BaseValues.Remove(new RuntimePropertyKey(entry.Target.Element, Normalize(entry.PropertyName)));
                changed = true;
            }
            if (changed)
            {
                NotifyAnimationActivityChanged();
            }
        });
    }

    public void ResetAll(FrontedAnimationExecutionContext context)
    {
        InvokeOnDispatcher(context.Root, () =>
        {
            var session = GetSession(context.Root);
            var changed = false;
            foreach (var entry in session.BaseValues.Values.ToArray())
            {
                CancelConflict(session, entry.Target.Element, entry.PropertyName);
                entry.Adapter.ResetValue(entry.Target, entry.PropertyName, entry.BaseValue, context);
                changed = true;
            }

            session.BaseValues.Clear();
            if (changed)
            {
                NotifyAnimationActivityChanged();
            }
        });
    }

    public void Release(FrameworkElement root)
    {
        InvokeOnDispatcher(root, () =>
        {
            lock (_gate)
            {
                if (!_sessions.Remove(root, out var session))
                {
                    return;
                }

                // Cancel all in-flight animations
                foreach (var (key, cts) in session.Conflicts.ToArray())
                {
                    try
                    {
                        try { cts.Cancel(); }
                        finally { cts.Dispose(); }
                    }
                    catch (ObjectDisposedException)
                    {
                        // Already disposed
                    }
                }

                foreach (var overlay in session.Overlays.Values.ToArray())
                {
                    if (overlay.Parent is Panel panel)
                    {
                        panel.Children.Remove(overlay);
                    }
                }

                session.Conflicts.Clear();
                session.BaseValues.Clear();
                session.Overlays.Clear();
            }
        });
    }

    private async Task ExecuteOnDispatcherAsync(
        FrontedGraphActionRequest action,
        FrontedAnimationExecutionContext context,
        CancellationToken cancellationToken)
    {
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken, cancellationToken);
        linkedCts.Token.ThrowIfCancellationRequested();
        var effectiveContext = context.WithCancellationToken(linkedCts.Token);
        var controlTarget = targetResolver.Resolve(FrontedAnimationTargetReference.Parse(action.Target), effectiveContext);
        if (controlTarget is null)
        {
            effectiveContext.Logger?.LogWarning("Fronted animation action skipped because target {Target} was not resolved.", action.Target);
            return;
        }

        var target = ResolveTargetLayer(controlTarget, action.TargetLayer, action.PropertyName, effectiveContext);
        if (target is null)
        {
            effectiveContext.Logger?.LogWarning(
                "Fronted animation property {PropertyName} is unsupported for target layer {TargetLayer} on target {Target}.",
                action.PropertyName,
                action.TargetLayer,
                controlTarget.Name ?? controlTarget.BehaviorGuid.ToString());
            return;
        }

        if (action.RequestType == FrontedGraphActionRequestType.ResetProperty)
        {
            ResetActionTarget(target, action.PropertyName, effectiveContext);
            return;
        }

        var adapter = adapterRegistry.Resolve(target, action.PropertyName);
        if (adapter is null)
        {
            effectiveContext.Logger?.LogWarning(
                "Fronted animation property {PropertyName} is unsupported for target layer {TargetLayer} on target {Target}.",
                action.PropertyName,
                target.TargetLayer,
                target.Name ?? target.BehaviorGuid.ToString());
            return;
        }

        CaptureBaseValue(target, action.PropertyName, adapter, effectiveContext);
        var session = GetSession(effectiveContext.Root);
        CancelConflict(session, target.Element, action.PropertyName);

        if (action.RequestType == FrontedGraphActionRequestType.SetProperty)
        {
            adapter.SetValue(target, action.PropertyName, action.Values.GetValueOrDefault("Value"), effectiveContext);
            NotifyAnimationActivityChanged();
            return;
        }

        var conflictKey = new RuntimePropertyKey(target.Element, Normalize(action.PropertyName));
        var conflictCts = CancellationTokenSource.CreateLinkedTokenSource(effectiveContext.CancellationToken);
        session.Conflicts[conflictKey] = conflictCts;
        IncrementActiveAnimation(effectiveContext.Root);
        NotifyAnimationActivityChanged();
        try
        {
            effectiveContext.Logger?.LogDebug(
                "Fronted animation {Target}.{PropertyName} started.",
                target.Name ?? target.BehaviorGuid.ToString(),
                action.PropertyName);
            await adapter.AnimateAsync(
                target,
                action.PropertyName,
                action.Values.GetValueOrDefault("From"),
                action.Values.GetValueOrDefault("To"),
                Math.Max(0, action.DurationMs ?? 0),
                action.Values.GetValueOrDefault("Easing"),
                effectiveContext.WithCancellationToken(conflictCts.Token));
            effectiveContext.Logger?.LogDebug(
                "Fronted animation {Target}.{PropertyName} completed.",
                target.Name ?? target.BehaviorGuid.ToString(),
                action.PropertyName);
        }
        catch (OperationCanceledException)
        {
            effectiveContext.Logger?.LogDebug(
                "Fronted animation {Target}.{PropertyName} was cancelled.",
                target.Name ?? target.BehaviorGuid.ToString(),
                action.PropertyName);
        }
        finally
        {
            // Only remove if we still own the conflict entry.
            // If a newer animation for the same property has replaced our CTS,
            // we must not remove the new entry.
            if (session.Conflicts.TryGetValue(conflictKey, out var current)
                && ReferenceEquals(current, conflictCts))
            {
                session.Conflicts.Remove(conflictKey);
            }
            conflictCts.Dispose();
            DecrementActiveAnimation(effectiveContext.Root);
            NotifyAnimationActivityChanged();
        }
    }

    private void ResetActionTarget(
        FrontedAnimationTarget target,
        string propertyName,
        FrontedAnimationExecutionContext context)
    {
        var session = GetSession(context.Root);
        var entries = string.Equals(propertyName, "All", StringComparison.OrdinalIgnoreCase)
            ? session.BaseValues.Values.Where(entry => ReferenceEquals(entry.Target.Element, target.Element)).ToArray()
            : session.BaseValues.Values
                .Where(entry => ReferenceEquals(entry.Target.Element, target.Element)
                                && string.Equals(entry.PropertyName, propertyName, StringComparison.OrdinalIgnoreCase))
                .ToArray();

        foreach (var entry in entries)
        {
            CancelConflict(session, entry.Target.Element, entry.PropertyName);
            entry.Adapter.ResetValue(entry.Target, entry.PropertyName, entry.BaseValue, context);
            session.BaseValues.Remove(new RuntimePropertyKey(entry.Target.Element, Normalize(entry.PropertyName)));
        }
        if (entries.Length > 0)
        {
            NotifyAnimationActivityChanged();
        }
    }

    private FrontedAnimationTarget? ResolveTargetLayer(
        FrontedAnimationTarget controlTarget,
        FrontedAnimationTargetLayer requestedLayer,
        string propertyName,
        FrontedAnimationExecutionContext context)
    {
        var layer = requestedLayer == FrontedAnimationTargetLayer.Auto
            ? ResolveAutoLayer(controlTarget.Element, propertyName)
            : requestedLayer;

        var element = layer switch
        {
            FrontedAnimationTargetLayer.Control => controlTarget.Element,
            FrontedAnimationTargetLayer.Content => ResolveContentElement(controlTarget.Element),
            FrontedAnimationTargetLayer.OverlayAbove => EnsureOverlay(controlTarget, true, context),
            FrontedAnimationTargetLayer.OverlayBelow => EnsureOverlay(controlTarget, false, context),
            _ => controlTarget.Element
        };

        if (element is null)
        {
            return null;
        }

        return new FrontedAnimationTarget
        {
            Element = element,
            BehaviorGuid = controlTarget.BehaviorGuid,
            Name = controlTarget.Name,
            DisplayName = controlTarget.DisplayName,
            TargetLayer = layer,
            ControlElement = controlTarget.Element
        };
    }

    private static FrontedAnimationTargetLayer ResolveAutoLayer(FrameworkElement controlElement, string propertyName)
    {
        if (AnimationAdapterHelpers.Is(
            propertyName,
            "Opacity",
            "Visibility",
            "Width",
            "Height",
            "VisualOffsetX",
            "VisualOffsetY",
            "ClipInsetLeft",
            "ClipInsetTop",
            "ClipInsetRight",
            "ClipInsetBottom",
            "ScaleX",
            "ScaleY",
            "Rotation",
            "TintColor",
            "TintStrength",
            "TextureStrength"))
        {
            return FrontedAnimationTargetLayer.Control;
        }

        if (AnimationAdapterHelpers.Is(propertyName, "TextColor", "Foreground", "FontSize"))
        {
            return ResolveContentElement(controlElement) is not null
                ? FrontedAnimationTargetLayer.Content
                : FrontedAnimationTargetLayer.Control;
        }

        if (AnimationAdapterHelpers.Is(propertyName, "FillColor", "StrokeColor", "StrokeThickness"))
        {
            return ResolveContentElement(controlElement) is Shape
                ? FrontedAnimationTargetLayer.Content
                : FrontedAnimationTargetLayer.OverlayAbove;
        }

        return FrontedAnimationTargetLayer.Control;
    }

    private static FrameworkElement? ResolveContentElement(FrameworkElement controlElement)
    {
        if (FindPrimaryContentElement(controlElement) is { } primaryContent)
        {
            return primaryContent;
        }

        if (controlElement is Shape or BackgroundTintControlHost)
        {
            return controlElement;
        }

        if (controlElement is Border { Child: TextBlock textBlock })
        {
            return textBlock;
        }

        if (controlElement is Border { Child: Grid borderedImageContent })
        {
            return FindFirstDescendant<Image>(borderedImageContent);
        }

        if (controlElement is Grid grid)
        {
            return (FrameworkElement?)grid.Children.OfType<Image>().FirstOrDefault()
                   ?? (FrameworkElement?)FindFirstDescendant<Image>(grid)
                   ?? FindFirstDescendant<TextBlock>(grid);
        }

        return (FrameworkElement?)FindFirstDescendant<TextBlock>(controlElement)
               ?? FindFirstDescendant<Image>(controlElement)
               ?? (controlElement is Control ? controlElement : null);
    }

    private static FrameworkElement? FindPrimaryContentElement(DependencyObject root)
    {
        var children = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < children; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is FrameworkElement element
                && FrontedRendererProperties.GetIsPrimaryContentElement(element))
            {
                return element;
            }

            var descendant = FindPrimaryContentElement(child);
            if (descendant is not null)
            {
                return descendant;
            }
        }

        return null;
    }

    private Rectangle? EnsureOverlay(
        FrontedAnimationTarget controlTarget,
        bool above,
        FrontedAnimationExecutionContext context)
    {
        var canvas = GetOrCreateOverlayLayer(controlTarget.Element, above);
        if (canvas is null)
        {
            context.Logger?.LogWarning(
                "Fronted animation overlay layer cannot be created because target {Target} is not on a Canvas.",
                controlTarget.Name ?? controlTarget.BehaviorGuid.ToString());
            return null;
        }

        var session = GetSession(context.Root);
        var key = new RuntimeOverlayKey(controlTarget.Element, above);
        if (!session.Overlays.TryGetValue(key, out var overlay))
        {
            overlay = new Rectangle
            {
                Fill = Brushes.Transparent,
                Stroke = Brushes.Transparent,
                StrokeThickness = 0D,
                IsHitTestVisible = false
            };
            FrontedRendererProperties.SetIsAnimationAuxiliaryElement(overlay, true);
            canvas.Children.Add(overlay);
            session.Overlays[key] = overlay;
        }

        SyncOverlay(controlTarget.Element, overlay, above);
        return overlay;
    }

    private static void SyncOverlay(FrameworkElement target, Rectangle overlay, bool above)
    {
        var isBehaviorLayer = overlay.Parent is Canvas layer
                              && VisualTreeHelper.GetParent(layer) is Grid overlayHost
                              && FrontedEffectHostFactory.FindEffectHost(target) is { } effectHost
                              && overlayHost.Children.Contains(effectHost);
        var carrier = FrontedEffectHostFactory.ResolveLayoutCarrier(target);
        Canvas.SetLeft(overlay, isBehaviorLayer ? 0D : NormalizeCanvasCoordinate(Canvas.GetLeft(carrier)));
        Canvas.SetTop(overlay, isBehaviorLayer ? 0D : NormalizeCanvasCoordinate(Canvas.GetTop(carrier)));
        overlay.Width = ResolveSize(target.Width, target.ActualWidth);
        overlay.Height = ResolveSize(target.Height, target.ActualHeight);
        overlay.Visibility = target.Visibility;
        Panel.SetZIndex(overlay, isBehaviorLayer ? 0 : Panel.GetZIndex(carrier) + (above ? 1 : -1));
    }

    private static double NormalizeCanvasCoordinate(double value) => double.IsNaN(value) ? 0D : value;

    private static Canvas? GetOrCreateOverlayLayer(FrameworkElement target, bool above)
    {
        var effectHost = FrontedEffectHostFactory.FindEffectHost(target);
        if (effectHost is null)
        {
            return FindAncestorOrSelf<Canvas>(target);
        }

        if (VisualTreeHelper.GetParent(effectHost) is Grid existing
            && existing.Children.Contains(effectHost))
        {
            return existing.Children.OfType<Canvas>().FirstOrDefault(item => item.Name == (above
                ? "PART_BehaviorAnimationAbove"
                : "PART_BehaviorAnimationBelow"));
        }

        if (VisualTreeHelper.GetParent(effectHost) is not Panel owner)
        {
            return null;
        }

        var index = owner.Children.IndexOf(effectHost);
        if (index < 0)
        {
            return null;
        }

        var overlayHost = new Grid { ClipToBounds = false };
        FrontedEffectHostFactory.TransferAttachedLayout(effectHost, overlayHost);
        var below = CreateOverlayLayer("PART_BehaviorAnimationBelow");
        var aboveLayer = CreateOverlayLayer("PART_BehaviorAnimationAbove");
        owner.Children.RemoveAt(index);
        overlayHost.Children.Add(below);
        overlayHost.Children.Add(effectHost);
        overlayHost.Children.Add(aboveLayer);
        owner.Children.Insert(index, overlayHost);
        return above ? aboveLayer : below;
    }

    private static Canvas CreateOverlayLayer(string name) => new()
    {
        Name = name,
        HorizontalAlignment = HorizontalAlignment.Stretch,
        VerticalAlignment = VerticalAlignment.Stretch,
        IsHitTestVisible = false
    };

    private static double ResolveSize(double configured, double actual) =>
        configured > 0D && double.IsFinite(configured)
            ? configured
            : actual > 0D && double.IsFinite(actual) ? actual : 1D;

    private static T? FindFirstDescendant<T>(DependencyObject root)
        where T : FrameworkElement
    {
        var children = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < children; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match && !FrontedRendererProperties.GetIsAnimationAuxiliaryElement(match))
            {
                return match;
            }

            var descendant = FindFirstDescendant<T>(child);
            if (descendant is not null)
            {
                return descendant;
            }
        }

        return null;
    }

    private static T? FindAncestorOrSelf<T>(DependencyObject element)
        where T : DependencyObject
    {
        var current = element;
        while (current is not null)
        {
            if (current is T match)
            {
                return match;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return null;
    }

    private void CaptureBaseValue(
        FrontedAnimationTarget target,
        string propertyName,
        IAnimatablePropertyAdapter adapter,
        FrontedAnimationExecutionContext context)
    {
        var session = GetSession(context.Root);
        var key = new RuntimePropertyKey(target.Element, Normalize(propertyName));
        if (session.BaseValues.ContainsKey(key))
        {
            return;
        }

        session.BaseValues[key] = new RuntimeBaseValue(
            target,
            propertyName,
            adapter,
            adapter.CaptureBaseValue(target, propertyName));
    }

    private RuntimeSession GetSession(FrameworkElement root)
    {
        lock (_gate)
        {
            if (!_sessions.TryGetValue(root, out var session))
            {
                session = new RuntimeSession();
                _sessions[root] = session;
            }

            return session;
        }
    }

    private static void CancelConflict(RuntimeSession session, FrameworkElement target, string propertyName)
    {
        var key = new RuntimePropertyKey(target, Normalize(propertyName));
        if (session.Conflicts.TryGetValue(key, out var cts))
        {
            cts.Cancel();
            // Note: cleanup (remove + dispose) is handled by the animation's finally block.
            // This avoids races where a new animation's CTS replaces ours before we clean up.
        }
    }

    private static string Normalize(string propertyName) =>
        propertyName.Trim().ToUpperInvariant();

    private static async Task InvokeOnDispatcherAsync(FrameworkElement root, Func<Task> action)
    {
        if (root.Dispatcher.CheckAccess())
        {
            await action();
            return;
        }

        await await root.Dispatcher.InvokeAsync(action);
    }

    private static void InvokeOnDispatcher(FrameworkElement root, Action action)
    {
        if (root.Dispatcher.CheckAccess())
        {
            action();
            return;
        }

        // 后台线程调用重置/释放时不再同步等待 UI：UI 线程若正好在等待调用方持有的锁，
        // 同步 Invoke 会形成死锁。排队到下一个 DataBind 时机执行，语义仍是"尽快重置"。
        Rendering.FrontedRenderDiagnostics.RecordEvent("animationInvokeMarshaled", 0);
        root.Dispatcher.BeginInvoke(DispatcherPriority.DataBind, action);
    }

    private sealed class RuntimeSession
    {
        public Dictionary<RuntimePropertyKey, RuntimeBaseValue> BaseValues { get; } = [];
        public Dictionary<RuntimePropertyKey, CancellationTokenSource> Conflicts { get; } = [];
        public Dictionary<RuntimeOverlayKey, Rectangle> Overlays { get; } = [];
    }

    private sealed record RuntimePropertyKey(FrameworkElement Element, string PropertyName);

    private sealed record RuntimeOverlayKey(FrameworkElement Element, bool Above);

    private sealed record RuntimeBaseValue(
        FrontedAnimationTarget Target,
        string PropertyName,
        IAnimatablePropertyAdapter Adapter,
        object? BaseValue);
}
