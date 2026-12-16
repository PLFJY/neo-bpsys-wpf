#nullable enable

using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Automation.Peers;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace neo_bpsys_wpf.Controls.Modern.SplitView;

/// <summary>Defines how a <see cref="ModernSplitView"/> lays out its pane.</summary>
public enum ModernSplitViewDisplayMode
{
    /// <summary>The pane overlays the content and is hidden while closed.</summary>
    Overlay,
    /// <summary>The pane and content occupy separate layout columns.</summary>
    Inline,
    /// <summary>The pane overlays content when open and uses compact width when closed.</summary>
    CompactOverlay,
    /// <summary>The pane and content remain in separate columns at open or compact width.</summary>
    CompactInline
}

/// <summary>Defines the side on which the pane is arranged.</summary>
public enum ModernSplitViewPanePlacement
{
    /// <summary>Place the pane at the left edge.</summary>
    Left,
    /// <summary>Place the pane at the right edge.</summary>
    Right
}

/// <summary>Provides cancellation for a pane close request.</summary>
public sealed class ModernSplitViewPaneClosingEventArgs : EventArgs
{
    /// <summary>Gets or sets whether the close request is cancelled.</summary>
    public bool Cancel { get; set; }
}

/// <summary>A reusable split layout with inline and overlay pane modes.</summary>
[TemplatePart(Name = RootPartName, Type = typeof(Grid))]
[TemplatePart(Name = PanePartName, Type = typeof(FrameworkElement))]
[TemplatePart(Name = ContentPresenterPartName, Type = typeof(ContentPresenter))]
[TemplatePart(Name = LightDismissPartName, Type = typeof(ButtonBase))]
public class ModernSplitView : ContentControl
{
    private const string PanePartName = "PART_Pane";
    private const string RootPartName = "PART_Root";
    private const string ContentPresenterPartName = "PART_ContentPresenter";
    private const string LightDismissPartName = "PART_LightDismiss";
    private FrameworkElement? _panePart;
    private ButtonBase? _lightDismissPart;
    private Grid? _rootPart;
    private ContentPresenter? _contentPresenterPart;
    private Window? _inputWindow;
    private TranslateTransform? _contentTranslateTransform;
    private TranslateTransform? _paneTranslateTransform;
    private RectangleGeometry? _paneClip;
    private TranslateTransform? _paneClipTransform;
    private KeyboardNavigationMode? _paneOriginalTabNavigationMode;
    private bool _restoringCanceledClose;
    private bool _isPaneAnimationActive;
    private IInputElement? _focusBeforePaneOpened;
    private int _paneAnimationVersion;
    private bool? _pendingPaneTransitionEventOpen;

    static ModernSplitView()
    {
        DefaultStyleKeyProperty.OverrideMetadata(typeof(ModernSplitView), new FrameworkPropertyMetadata(typeof(ModernSplitView)));
    }

    /// <summary>Initializes a new split view that does not take keyboard focus.</summary>
    public ModernSplitView()
    {
        Focusable = false;
        IsTabStop = false;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    /// <summary>Identifies the <see cref="Pane"/> dependency property.</summary>
    public static readonly DependencyProperty PaneProperty = DependencyProperty.Register(nameof(Pane), typeof(object), typeof(ModernSplitView));
    /// <summary>Identifies the <see cref="DisplayMode"/> dependency property.</summary>
    public static readonly DependencyProperty DisplayModeProperty = DependencyProperty.Register(nameof(DisplayMode), typeof(ModernSplitViewDisplayMode), typeof(ModernSplitView), new FrameworkPropertyMetadata(ModernSplitViewDisplayMode.Overlay, OnLayoutPropertyChanged));
    /// <summary>Identifies the <see cref="PanePlacement"/> dependency property.</summary>
    public static readonly DependencyProperty PanePlacementProperty = DependencyProperty.Register(nameof(PanePlacement), typeof(ModernSplitViewPanePlacement), typeof(ModernSplitView), new FrameworkPropertyMetadata(ModernSplitViewPanePlacement.Left, OnLayoutPropertyChanged));
    /// <summary>Identifies the <see cref="IsPaneOpen"/> dependency property.</summary>
    public static readonly DependencyProperty IsPaneOpenProperty = DependencyProperty.Register(nameof(IsPaneOpen), typeof(bool), typeof(ModernSplitView), new FrameworkPropertyMetadata(false, OnIsPaneOpenChanged));
    /// <summary>Identifies the <see cref="OpenPaneLength"/> dependency property.</summary>
    public static readonly DependencyProperty OpenPaneLengthProperty = DependencyProperty.Register(nameof(OpenPaneLength), typeof(double), typeof(ModernSplitView), new FrameworkPropertyMetadata(320d, OnLayoutPropertyChanged), IsValidLength);
    /// <summary>Identifies the <see cref="CompactPaneLength"/> dependency property.</summary>
    public static readonly DependencyProperty CompactPaneLengthProperty = DependencyProperty.Register(nameof(CompactPaneLength), typeof(double), typeof(ModernSplitView), new FrameworkPropertyMetadata(48d, OnLayoutPropertyChanged), IsValidLength);
    /// <summary>Identifies the <see cref="PaneBackground"/> dependency property.</summary>
    public static readonly DependencyProperty PaneBackgroundProperty = DependencyProperty.Register(nameof(PaneBackground), typeof(Brush), typeof(ModernSplitView));
    /// <summary>Identifies the <see cref="IsLightDismissEnabled"/> dependency property.</summary>
    public static readonly DependencyProperty IsLightDismissEnabledProperty = DependencyProperty.Register(nameof(IsLightDismissEnabled), typeof(bool), typeof(ModernSplitView), new FrameworkPropertyMetadata(true, OnLayoutPropertyChanged));
    /// <summary>Identifies the <see cref="IsAnimationEnabled"/> dependency property.</summary>
    public static readonly DependencyProperty IsAnimationEnabledProperty = DependencyProperty.Register(nameof(IsAnimationEnabled), typeof(bool), typeof(ModernSplitView), new FrameworkPropertyMetadata(true, OnLayoutPropertyChanged));
    /// <summary>Identifies the open pane animation duration dependency property.</summary>
    public static readonly DependencyProperty OpenPaneAnimationDurationProperty = DependencyProperty.Register(nameof(OpenPaneAnimationDuration), typeof(TimeSpan), typeof(ModernSplitView), new FrameworkPropertyMetadata(TimeSpan.FromMilliseconds(350), OnLayoutPropertyChanged), IsValidDuration);
    /// <summary>Identifies the close pane animation duration dependency property.</summary>
    public static readonly DependencyProperty ClosePaneAnimationDurationProperty = DependencyProperty.Register(nameof(ClosePaneAnimationDuration), typeof(TimeSpan), typeof(ModernSplitView), new FrameworkPropertyMetadata(TimeSpan.FromMilliseconds(120), OnLayoutPropertyChanged), IsValidDuration);
    /// <summary>Identifies the <see cref="IsPaneVisible"/> read-only dependency property.</summary>
    private static readonly DependencyPropertyKey IsPaneVisiblePropertyKey = DependencyProperty.RegisterReadOnly(nameof(IsPaneVisible), typeof(bool), typeof(ModernSplitView), new FrameworkPropertyMetadata(true));
    /// <summary>Identifies the <see cref="IsPaneVisible"/> dependency property.</summary>
    public static readonly DependencyProperty IsPaneVisibleProperty = IsPaneVisiblePropertyKey.DependencyProperty;
    /// <summary>Identifies the <see cref="ActualPaneLength"/> read-only dependency property.</summary>
    private static readonly DependencyPropertyKey ActualPaneLengthPropertyKey = DependencyProperty.RegisterReadOnly(nameof(ActualPaneLength), typeof(double), typeof(ModernSplitView), new FrameworkPropertyMetadata(320d));
    /// <summary>Identifies the <see cref="ActualPaneLength"/> dependency property.</summary>
    public static readonly DependencyProperty ActualPaneLengthProperty = ActualPaneLengthPropertyKey.DependencyProperty;

    /// <summary>Occurs before the pane starts opening.</summary>
    public event EventHandler<EventArgs>? PaneOpening;

    /// <summary>Occurs before a pane close request is applied.</summary>
    public event EventHandler<ModernSplitViewPaneClosingEventArgs>? PaneClosing;
    /// <summary>Occurs after the pane opens.</summary>
    public event EventHandler? PaneOpened;
    /// <summary>Occurs after the pane closes.</summary>
    public event EventHandler? PaneClosed;

    /// <inheritdoc />
    protected override AutomationPeer OnCreateAutomationPeer() => new ModernSplitViewAutomationPeer(this);

    /// <summary>Gets or sets the pane content.</summary>
    public object? Pane { get => GetValue(PaneProperty); set => SetValue(PaneProperty, value); }
    /// <summary>Gets or sets the pane layout mode.</summary>
    public ModernSplitViewDisplayMode DisplayMode { get => (ModernSplitViewDisplayMode)GetValue(DisplayModeProperty); set => SetValue(DisplayModeProperty, value); }
    /// <summary>Gets or sets the pane edge.</summary>
    public ModernSplitViewPanePlacement PanePlacement { get => (ModernSplitViewPanePlacement)GetValue(PanePlacementProperty); set => SetValue(PanePlacementProperty, value); }
    /// <summary>Gets or sets whether the pane is open.</summary>
    public bool IsPaneOpen { get => (bool)GetValue(IsPaneOpenProperty); set => SetValue(IsPaneOpenProperty, value); }
    /// <summary>Gets or sets the open pane width in device independent pixels.</summary>
    public double OpenPaneLength { get => (double)GetValue(OpenPaneLengthProperty); set => SetValue(OpenPaneLengthProperty, value); }
    /// <summary>Gets or sets the compact pane width in device independent pixels.</summary>
    public double CompactPaneLength { get => (double)GetValue(CompactPaneLengthProperty); set => SetValue(CompactPaneLengthProperty, value); }
    /// <summary>Gets or sets the pane background.</summary>
    public Brush? PaneBackground { get => (Brush?)GetValue(PaneBackgroundProperty); set => SetValue(PaneBackgroundProperty, value); }
    /// <summary>Gets or sets whether clicking outside an open overlay closes the pane.</summary>
    public bool IsLightDismissEnabled { get => (bool)GetValue(IsLightDismissEnabledProperty); set => SetValue(IsLightDismissEnabledProperty, value); }
    /// <summary>Gets or sets whether pane transitions are animated when system animations are enabled.</summary>
    public bool IsAnimationEnabled { get => (bool)GetValue(IsAnimationEnabledProperty); set => SetValue(IsAnimationEnabledProperty, value); }
    /// <summary>Gets or sets the overlay pane open animation duration.</summary>
    public TimeSpan OpenPaneAnimationDuration { get => (TimeSpan)GetValue(OpenPaneAnimationDurationProperty); set => SetValue(OpenPaneAnimationDurationProperty, value); }
    /// <summary>Gets or sets the overlay pane close animation duration.</summary>
    public TimeSpan ClosePaneAnimationDuration { get => (TimeSpan)GetValue(ClosePaneAnimationDurationProperty); set => SetValue(ClosePaneAnimationDurationProperty, value); }
    /// <summary>Gets whether the pane is currently visible.</summary>
    public bool IsPaneVisible => (bool)GetValue(IsPaneVisibleProperty);
    /// <summary>Gets the current pane width.</summary>
    public double ActualPaneLength => (double)GetValue(ActualPaneLengthProperty);

    /// <inheritdoc />
    public override void OnApplyTemplate()
    {
        StopPaneAnimations();
        if (_lightDismissPart is not null)
            _lightDismissPart.Click -= OnLightDismissClick;

        if (_panePart is not null) _panePart.SizeChanged -= OnPaneSizeChanged;
        base.OnApplyTemplate();
        _rootPart = GetTemplateChild(RootPartName) as Grid;
        _panePart = GetTemplateChild(PanePartName) as FrameworkElement;
        if (_panePart is not null)
        {
            _paneOriginalTabNavigationMode = KeyboardNavigation.GetTabNavigation(_panePart);
            _paneTranslateTransform = AddTranslateTransform(_panePart);
            _paneClipTransform = new TranslateTransform();
            _paneClip = new RectangleGeometry { Transform = _paneClipTransform };
            _panePart.Clip = _paneClip;
            _panePart.SizeChanged += OnPaneSizeChanged;
        }
        _contentPresenterPart = GetTemplateChild(ContentPresenterPartName) as ContentPresenter;
        if (_contentPresenterPart is not null)
            _contentTranslateTransform = AddTranslateTransform(_contentPresenterPart);
        _lightDismissPart = GetTemplateChild(LightDismissPartName) as ButtonBase;
        if (_lightDismissPart is not null)
            _lightDismissPart.Click += OnLightDismissClick;
        UpdateTemplateState();
    }

    /// <inheritdoc />
    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (!e.Handled && e.Key == Key.Escape && IsPaneOpen && IsOverlayMode(DisplayMode) && IsLightDismissEnabled)
        {
            SetCurrentValue(IsPaneOpenProperty, false);
            e.Handled = true;
        }
    }

    private static bool IsValidLength(object value) => value is double length && double.IsFinite(length) && length >= 0;
    private static bool IsValidDuration(object value) => value is TimeSpan duration && duration >= TimeSpan.Zero;
    private static bool IsOverlayMode(ModernSplitViewDisplayMode mode) => mode is ModernSplitViewDisplayMode.Overlay or ModernSplitViewDisplayMode.CompactOverlay;

    private static void OnLayoutPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var splitView = (ModernSplitView)d;
        // Duration changes affect the next transition. They do not change the
        // geometry of the transition already in flight.
        if (e.Property == OpenPaneAnimationDurationProperty || e.Property == ClosePaneAnimationDurationProperty)
            return;

        // Light dismiss can be toggled while the pane moves without replacing
        // its geometry clocks or completing PaneOpened/PaneClosed early.
        if (e.Property == IsLightDismissEnabledProperty && splitView._isPaneAnimationActive)
        {
            if (splitView._lightDismissPart is not null)
                splitView._lightDismissPart.Visibility = splitView.IsLightDismissEnabled
                    && IsOverlayMode(splitView.DisplayMode) && (splitView.IsPaneOpen || splitView._isPaneAnimationActive)
                    ? Visibility.Visible : Visibility.Collapsed;
            return;
        }
        if (splitView._isPaneAnimationActive)
        {
            splitView.StopPaneAnimations();
            if (splitView._contentTranslateTransform is not null)
                splitView._contentTranslateTransform.X = 0;
            if (splitView._lightDismissPart is not null)
                splitView._lightDismissPart.Opacity = splitView.IsPaneOpen ? 1 : 0;
        }

        splitView.UpdateTemplateState();
        if (splitView._pendingPaneTransitionEventOpen is not null)
            splitView.CompletePaneTransition();
    }

    private static void OnIsPaneOpenChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var splitView = (ModernSplitView)d;
        if (splitView._restoringCanceledClose)
        {
            splitView._restoringCanceledClose = false;
            splitView.UpdateTemplateState();
            return;
        }
        var oldIsPaneOpen = (bool)e.OldValue;
        var newIsPaneOpen = (bool)e.NewValue;
        var clipBeforeChange = splitView._paneClipTransform?.X ?? 0;
        var contentTranslationBeforeChange = splitView._contentTranslateTransform?.X ?? 0;
        var paneTranslationBeforeChange = splitView._paneTranslateTransform?.X ?? 0;
        if (!(bool)e.NewValue)
        {
            var args = new ModernSplitViewPaneClosingEventArgs();
            splitView.PaneClosing?.Invoke(splitView, args);
            if (args.Cancel)
            {
                splitView._restoringCanceledClose = true;
                splitView.SetCurrentValue(IsPaneOpenProperty, true);
                return;
            }
        }
        else
        {
            splitView._focusBeforePaneOpened = Keyboard.FocusedElement;
            splitView.PaneOpening?.Invoke(splitView, EventArgs.Empty);
        }
        splitView._pendingPaneTransitionEventOpen = newIsPaneOpen;
        var animate = splitView.IsLoaded && splitView.IsAnimationEnabled && neo_bpsys_wpf.Controls.Modern.Motion.ApplicationMotion.IsEnabled;
        splitView.UpdateTemplateState(keepPaneVisibleDuringClose:
            animate && oldIsPaneOpen && !newIsPaneOpen
            && splitView.DisplayMode is ModernSplitViewDisplayMode.Inline or ModernSplitViewDisplayMode.Overlay);
        splitView.AnimatePaneStateChange(
            newIsPaneOpen, clipBeforeChange, contentTranslationBeforeChange, paneTranslationBeforeChange);
        splitView.RaisePaneAutomationStateChanged(oldIsPaneOpen, newIsPaneOpen);
    }

    private void RaisePaneAutomationStateChanged(bool oldIsPaneOpen, bool newIsPaneOpen)
    {
        if (UIElementAutomationPeer.FromElement(this) is ModernSplitViewAutomationPeer peer)
        {
            peer.RaiseExpandCollapseStateChanged(oldIsPaneOpen, newIsPaneOpen);
        }
    }

    private void OnLightDismissClick(object sender, RoutedEventArgs e) => SetCurrentValue(IsPaneOpenProperty, false);

    private void OnLoaded(object sender, RoutedEventArgs e) => AttachWindowInputHandler();

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        DetachWindowInputHandler();
        StopPaneAnimations();
        UpdateTemplateState();
        CompletePaneTransition();
    }

    private void AttachWindowInputHandler()
    {
        var window = Window.GetWindow(this);
        if (ReferenceEquals(_inputWindow, window))
            return;

        DetachWindowInputHandler();
        _inputWindow = window;
        _inputWindow?.AddHandler(Mouse.PreviewMouseDownEvent, new MouseButtonEventHandler(OnWindowPreviewMouseDown), true);
    }

    private void DetachWindowInputHandler()
    {
        _inputWindow?.RemoveHandler(Mouse.PreviewMouseDownEvent, new MouseButtonEventHandler(OnWindowPreviewMouseDown));
        _inputWindow = null;
    }

    private void OnWindowPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left
            || !IsPaneOpen
            || !IsLightDismissEnabled
            || !IsOverlayMode(DisplayMode)
            || _panePart is null
            || _inputWindow is null
            || !_panePart.IsLoaded)
            return;

        var clickPoint = e.GetPosition(_inputWindow);
        var paneBounds = _panePart.TransformToAncestor(_inputWindow)
            .TransformBounds(new Rect(_panePart.RenderSize));
        if (paneBounds.Contains(clickPoint))
            return;

        SetCurrentValue(IsPaneOpenProperty, false);
    }

    private void RestoreFocusAfterPaneClosed()
    {
        var focusTarget = _focusBeforePaneOpened;
        _focusBeforePaneOpened = null;
        if (focusTarget is not UIElement element)
            return;

        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (!IsPaneOpen && element.IsVisible && element.IsEnabled && element.Focusable)
                element.Focus();
        }));
    }

    private void UpdateTemplateState(bool keepPaneVisibleDuringClose = false)
    {
        var open = IsPaneOpen;
        var mode = DisplayMode;
        var compact = mode is ModernSplitViewDisplayMode.CompactInline or ModernSplitViewDisplayMode.CompactOverlay;
        var overlay = IsOverlayMode(mode);
        var compactOverlay = mode == ModernSplitViewDisplayMode.CompactOverlay;
        var visible = open || compact;
        var paneLength = open ? OpenPaneLength : compact ? CompactPaneLength : 0;
        SetValue(IsPaneVisiblePropertyKey, visible);
        SetValue(ActualPaneLengthPropertyKey, paneLength);
        if (_panePart is not null)
        {
            var shouldCyclePaneFocus = overlay && open;
            var tabNavigationMode = shouldCyclePaneFocus
                ? KeyboardNavigationMode.Cycle
                : _paneOriginalTabNavigationMode ?? KeyboardNavigationMode.Continue;
            if (KeyboardNavigation.GetTabNavigation(_panePart) != tabNavigationMode)
                _panePart.SetCurrentValue(KeyboardNavigation.TabNavigationProperty, tabNavigationMode);
            _panePart.Visibility = visible || keepPaneVisibleDuringClose || _isPaneAnimationActive ? Visibility.Visible : Visibility.Collapsed;
            _panePart.Width = OpenPaneLength;
            Grid.SetColumn(_panePart, 0);
            Grid.SetColumnSpan(_panePart, 2);
            Panel.SetZIndex(_panePart, overlay ? 2 : 0);
            if (!_isPaneAnimationActive)
            {
                if (_paneClipTransform is not null) _paneClipTransform.X = GetClosedClipOffset(open);
                if (_paneTranslateTransform is not null) _paneTranslateTransform.X = GetPaneTranslation(open);
            }
            UpdatePaneClipBounds();
        }
        if (_contentPresenterPart is not null)
        {
            Grid.SetColumn(_contentPresenterPart, overlay && !compactOverlay
                ? 0
                : PanePlacement == ModernSplitViewPanePlacement.Left ? 1 : 0);
            Grid.SetColumnSpan(_contentPresenterPart, overlay && !compactOverlay ? 2 : 1);
        }
        if (_lightDismissPart is not null)
        {
            _lightDismissPart.Visibility = overlay && open && IsLightDismissEnabled ? Visibility.Visible : Visibility.Collapsed;
            Grid.SetColumnSpan(_lightDismissPart, 2);
            Panel.SetZIndex(_lightDismissPart, 1);
        }
        if (_rootPart is { ColumnDefinitions.Count: >= 2 })
        {
            var inlinePaneWidth = mode switch
            {
                ModernSplitViewDisplayMode.Inline => open ? OpenPaneLength : 0,
                ModernSplitViewDisplayMode.CompactInline => paneLength,
                ModernSplitViewDisplayMode.CompactOverlay => CompactPaneLength,
                _ => 0
            };
            _rootPart.ColumnDefinitions[0].Width = PanePlacement == ModernSplitViewPanePlacement.Left
                ? new GridLength(inlinePaneWidth)
                : new GridLength(1, GridUnitType.Star);
            _rootPart.ColumnDefinitions[1].Width = PanePlacement == ModernSplitViewPanePlacement.Right
                ? new GridLength(inlinePaneWidth)
                : new GridLength(1, GridUnitType.Star);
        }

        if (!keepPaneVisibleDuringClose)
            VisualStateManager.GoToState(this, GetDisplayModeStateName(), useTransitions: false);
        if (IsLoaded)
            InvalidateMeasure();
    }

    private string GetDisplayModeStateName()
    {
        var side = PanePlacement == ModernSplitViewPanePlacement.Left ? "Left" : "Right";
        if (!IsPaneOpen)
        {
            return DisplayMode is ModernSplitViewDisplayMode.CompactInline or ModernSplitViewDisplayMode.CompactOverlay
                ? $"ClosedCompact{side}"
                : "Closed";
        }

        var mode = DisplayMode switch
        {
            ModernSplitViewDisplayMode.Overlay => "OpenOverlay",
            ModernSplitViewDisplayMode.Inline => "OpenInline",
            ModernSplitViewDisplayMode.CompactOverlay => "OpenCompactOverlay",
            ModernSplitViewDisplayMode.CompactInline => "OpenInline",
            _ => throw new ArgumentOutOfRangeException(nameof(DisplayMode), DisplayMode, "Unknown split view display mode.")
        };
        return $"{mode}{side}";
    }

    private static TranslateTransform AddTranslateTransform(FrameworkElement element)
    {
        var transformGroup = new TransformGroup();
        var existingTransform = element.RenderTransform;
        if (existingTransform is not null && existingTransform != Transform.Identity)
            transformGroup.Children.Add(existingTransform);

        var translateTransform = new TranslateTransform();
        transformGroup.Children.Add(translateTransform);
        element.RenderTransform = transformGroup;
        return translateTransform;
    }

    private void OnPaneSizeChanged(object sender, SizeChangedEventArgs e) => UpdatePaneClipBounds();

    private void UpdatePaneClipBounds()
    {
        if (_paneClip is not null && _panePart is not null)
            _paneClip.Rect = new Rect(0, 0, OpenPaneLength, Math.Max(0, _panePart.ActualHeight));
    }

    private double GetClosedClipOffset(bool open)
    {
        if (open) return 0;
        var compact = DisplayMode is ModernSplitViewDisplayMode.CompactInline or ModernSplitViewDisplayMode.CompactOverlay;
        var side = PanePlacement == ModernSplitViewPanePlacement.Left ? -1 : 1;
        return compact ? side * (OpenPaneLength - CompactPaneLength) : -side * OpenPaneLength;
    }

    private double GetPaneTranslation(bool open) => open
        || DisplayMode is ModernSplitViewDisplayMode.CompactInline or ModernSplitViewDisplayMode.CompactOverlay
        ? 0 : (PanePlacement == ModernSplitViewPanePlacement.Left ? -1 : 1) * OpenPaneLength;

    private void AnimatePaneStateChange(bool opening, double clipBefore, double contentBefore, double paneBefore)
    {
        if (!IsLoaded || !IsAnimationEnabled || !neo_bpsys_wpf.Controls.Modern.Motion.ApplicationMotion.IsEnabled || _panePart is null || _paneClipTransform is null)
        {
            StopPaneAnimations();
            UpdateTemplateState();
            CompletePaneTransition();
            return;
        }
        // SplitView_themeresources.xaml animates the fixed-width pane's clip. Animating Width
        // would repeatedly reflow pane content and produce a different compact/overlay motion.
        var overlay = IsOverlayMode(DisplayMode);
        var compact = DisplayMode is ModernSplitViewDisplayMode.CompactInline or ModernSplitViewDisplayMode.CompactOverlay;
        var distance = OpenPaneLength - (compact ? CompactPaneLength : 0);
        var side = PanePlacement == ModernSplitViewPanePlacement.Left ? -1d : 1d;
        var reversing = _isPaneAnimationActive;
        var duration = overlay ? opening ? OpenPaneAnimationDuration : ClosePaneAnimationDuration
            : TimeSpan.FromMilliseconds(opening || compact && PanePlacement == ModernSplitViewPanePlacement.Left ? 200 : 100);
        var easing = overlay ? new KeySpline(.1, .9, .2, 1) : new KeySpline(0, .35, .15, 1);
        var target = GetClosedClipOffset(opening);
        var opacityBefore = _lightDismissPart?.Opacity ?? 0;
        StopPaneAnimations();
        // A reversal starts from the current animated position. Commit the new
        // destination as the base value before starting clocks with FillBehavior.Stop.
        _paneClipTransform.X = target;
        if (_paneTranslateTransform is not null)
            _paneTranslateTransform.X = GetPaneTranslation(opening);
        if (_contentTranslateTransform is not null)
            _contentTranslateTransform.X = 0;
        if (_lightDismissPart is not null)
            _lightDismissPart.Opacity = opening ? 1 : 0;
        var version = ++_paneAnimationVersion;
        _isPaneAnimationActive = true;
        _panePart.Visibility = Visibility.Visible;
        var clipAnimation = CreatePaneMotionAnimation(target, duration, clipBefore, easing);
        clipAnimation.Completed += (_, _) =>
        {
            if (version != _paneAnimationVersion) return;
            StopPaneAnimations();
            if (_contentTranslateTransform is not null) _contentTranslateTransform.X = 0;
            UpdateTemplateState();
            CompletePaneTransition();
        };
        _paneClipTransform.BeginAnimation(TranslateTransform.XProperty, clipAnimation, HandoffBehavior.SnapshotAndReplace);
        if (!compact && _paneTranslateTransform is not null)
            _paneTranslateTransform.BeginAnimation(TranslateTransform.XProperty,
                CreatePaneMotionAnimation(GetPaneTranslation(opening), duration, paneBefore, easing), HandoffBehavior.SnapshotAndReplace);
        if (!overlay && _contentTranslateTransform is not null)
        {
            var start = reversing ? contentBefore + (opening ? side : -side) * distance
                : (opening ? side : -side) * distance;
            _contentTranslateTransform.BeginAnimation(TranslateTransform.XProperty,
                CreatePaneMotionAnimation(0, duration, start, easing), HandoffBehavior.SnapshotAndReplace);
        }
        if (_lightDismissPart is not null && overlay && IsLightDismissEnabled)
        {
            _lightDismissPart.Visibility = Visibility.Visible;
            _lightDismissPart.BeginAnimation(OpacityProperty,
                CreatePaneMotionAnimation(opening ? 1 : 0, duration, reversing ? opacityBefore : opening ? 0 : 1, easing), HandoffBehavior.SnapshotAndReplace);
        }
    }

    private DoubleAnimationUsingKeyFrames CreatePaneMotionAnimation(
        double target,
        TimeSpan duration,
        double? start,
        KeySpline? keySpline = null)
    {
        var animation = new DoubleAnimationUsingKeyFrames { Duration = duration, FillBehavior = FillBehavior.Stop };
        if (start is double startValue)
            animation.KeyFrames.Add(new DiscreteDoubleKeyFrame(startValue, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        animation.KeyFrames.Add(new SplineDoubleKeyFrame(target, KeyTime.FromTimeSpan(duration))
        {
            KeySpline = keySpline ?? new KeySpline(0.1, 0.9, 0.2, 1.0)
        });
        return animation;
    }

    private void CompletePaneTransition()
    {
        if (_pendingPaneTransitionEventOpen is not bool isOpen
            || isOpen != IsPaneOpen)
        {
            return;
        }

        _pendingPaneTransitionEventOpen = null;
        if (isOpen)
        {
            PaneOpened?.Invoke(this, EventArgs.Empty);
            return;
        }

        PaneClosed?.Invoke(this, EventArgs.Empty);
        RestoreFocusAfterPaneClosed();
    }

    private void StopPaneAnimations()
    {
        _paneAnimationVersion++;
        _isPaneAnimationActive = false;
        _paneClipTransform?.BeginAnimation(TranslateTransform.XProperty, null);
        _paneTranslateTransform?.BeginAnimation(TranslateTransform.XProperty, null);
        _contentTranslateTransform?.BeginAnimation(TranslateTransform.XProperty, null);
        _lightDismissPart?.BeginAnimation(OpacityProperty, null);
    }
}
