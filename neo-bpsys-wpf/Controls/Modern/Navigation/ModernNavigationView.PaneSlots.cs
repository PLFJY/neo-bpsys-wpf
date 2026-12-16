#nullable enable
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using Wpf.Ui.Controls;
using TextBlock = System.Windows.Controls.TextBlock;

namespace neo_bpsys_wpf.Controls.Modern.Navigation;

public partial class ModernNavigationView
{
    private TextBlock? _paneTitleText;
    private Border? _paneTitleHost;
    private readonly Dictionary<DependencyProperty, (Border? Left, Border? Top, ContentPresenter Presenter)> _paneSlots = [];
    private AutoSuggestBox? _subscribedAutoSuggestBox;
    private System.Windows.Controls.ListView? _suggestionsList;
    private object? _lastSuggestedItem;
    private Rect? _suggestionPressedBounds;

    private static void OnAutoSuggestBoxChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var view = (ModernNavigationView)d;
        view.DetachAutoSuggestBox();
        if (view.IsLoaded) view.UpdateAutoSuggestBoxSubscription();
        OnTemplateStatePropertyChanged(d, e);
    }

    private void UpdateAutoSuggestBoxSubscription()
    {
        if (ReferenceEquals(_subscribedAutoSuggestBox, AutoSuggestBox)) return;
        DetachAutoSuggestBox();
        if (AutoSuggestBox is not { } box) return;
        _subscribedAutoSuggestBox = box;
        box.Loaded += OnAutoSuggestBoxLoaded;
        box.Unloaded += OnAutoSuggestBoxUnloaded;
        box.SuggestionChosen += OnSuggestionChosen;
        box.PreviewKeyDown += OnSuggestionsPreviewKeyDown;
        box.TextChanged += OnSuggestTextChanged;
        if (box.IsLoaded) AttachSuggestionsList(box);
    }

    private void DetachAutoSuggestBox()
    {
        DetachSuggestionsList();
        if (_subscribedAutoSuggestBox is { } box)
        {
            box.Loaded -= OnAutoSuggestBoxLoaded;
            box.Unloaded -= OnAutoSuggestBoxUnloaded;
            box.SuggestionChosen -= OnSuggestionChosen;
            box.PreviewKeyDown -= OnSuggestionsPreviewKeyDown;
            box.TextChanged -= OnSuggestTextChanged;
        }
        _subscribedAutoSuggestBox = null;
        _lastSuggestedItem = null;
    }

    private void OnAutoSuggestBoxLoaded(object sender, RoutedEventArgs e) => AttachSuggestionsList((AutoSuggestBox)sender);
    private void OnAutoSuggestBoxUnloaded(object sender, RoutedEventArgs e) => DetachSuggestionsList();

    private void AttachSuggestionsList(AutoSuggestBox box)
    {
        DetachSuggestionsList();
        box.ApplyTemplate();
        _suggestionsList = box.Template?.FindName("PART_SuggestionsList", box) as System.Windows.Controls.ListView;
        if (_suggestionsList is null) return;
        _suggestionsList.PreviewKeyDown += OnSuggestionsPreviewKeyDown;
        _suggestionsList.PreviewMouseLeftButtonDown += OnSuggestionsPreviewMouseLeftButtonDown;
    }

    private void DetachSuggestionsList()
    {
        if (_suggestionsList is null) return;
        _suggestionsList.PreviewKeyDown -= OnSuggestionsPreviewKeyDown;
        _suggestionsList.PreviewMouseLeftButtonDown -= OnSuggestionsPreviewMouseLeftButtonDown;
        _suggestionsList = null;
        CancelSuggestionMousePress();
    }

    // WPF-UI raises SuggestionChosen as the selection moves, including on arrow keys;
    // only Enter or a click commits it, unlike WinUI's QuerySubmitted.ChosenSuggestion.
    private void OnSuggestionChosen(AutoSuggestBox sender, AutoSuggestBoxSuggestionChosenEventArgs e) => _lastSuggestedItem = e.SelectedItem;
    private void OnSuggestTextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs e)
    {
        if (e.Reason == AutoSuggestionBoxTextChangeReason.UserInput) _lastSuggestedItem = null;
    }

    private void OnSuggestionsPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && (_suggestionsList?.SelectedItem is not null || _lastSuggestedItem is not null))
            ClosePaneAfterSuggestion();
    }

    private void OnSuggestionsPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_suggestionsList is not null && e.OriginalSource is DependencyObject source
            && ItemsControl.ContainerFromElement(_suggestionsList, source) is System.Windows.Controls.ListViewItem item)
        {
            CancelSuggestionMousePress();
            _suggestionPressedBounds = new Rect(item.PointToScreen(new Point()), item.PointToScreen(new Point(item.ActualWidth, item.ActualHeight)));
            InputManager.Current.PostProcessInput += OnSuggestionMouseInput;
        }
    }

    private void OnSuggestionMouseInput(object sender, ProcessInputEventArgs e)
    {
        if (e.StagingItem.Input is not MouseButtonEventArgs { ChangedButton: MouseButton.Left, ButtonState: MouseButtonState.Released } mouse)
            return;
        var bounds = _suggestionPressedBounds;
        CancelSuggestionMousePress();
        if (bounds is { } rect && IsLoaded && rect.Contains(PointToScreen(mouse.GetPosition(this))))
            ClosePaneAfterSuggestion();
    }

    private void CancelSuggestionMousePress()
    {
        InputManager.Current.PostProcessInput -= OnSuggestionMouseInput;
        _suggestionPressedBounds = null;
    }

    private void ClosePaneAfterSuggestion()
    {
        var box = _subscribedAutoSuggestBox;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (IsLoaded && ReferenceEquals(box, AutoSuggestBox)
                && PaneDisplayMode != ModernNavigationViewPaneDisplayMode.Top
                && DisplayMode != ModernNavigationViewDisplayMode.Expanded)
                SetCurrentValue(IsPaneOpenProperty, false);
        }));
    }

    private void InitializePaneSlotHosts()
    {
        foreach (var slot in _paneSlots.Values)
        {
            if (slot.Left is not null) { slot.Left.SizeChanged -= TopPaneSlot_OnSizeChanged; slot.Left.Child = null; }
            if (slot.Top is not null) { slot.Top.SizeChanged -= TopPaneSlot_OnSizeChanged; slot.Top.Child = null; }
            BindingOperations.ClearAllBindings(slot.Presenter);
            slot.Presenter.Content = null;
        }
        _paneSlots.Clear();
        Add(PaneHeaderProperty, nameof(PaneHeader));
        Add(PaneCustomContentProperty, nameof(PaneCustomContent));
        Add(AutoSuggestBoxProperty, nameof(AutoSuggestBox));
        Add(PaneFooterProperty, nameof(PaneFooter));
        UpdatePaneSlots();

        void Add(DependencyProperty property, string name)
        {
            var left = GetTemplateChild($"PART_Left{name}Host") as Border;
            var top = GetTemplateChild($"PART_Top{name}Host") as Border;
            var presenter = new ContentPresenter { SnapsToDevicePixels = true };
            presenter.SetBinding(ContentPresenter.ContentProperty, new Binding(name) { Source = this, Mode = BindingMode.OneWay });
            _paneSlots.Add(property, (left, top, presenter));
            if (left is not null) left.SizeChanged += TopPaneSlot_OnSizeChanged;
            if (top is not null) top.SizeChanged += TopPaneSlot_OnSizeChanged;
        }
    }

    private void UpdatePaneSlots()
    {
        var isTop = PaneDisplayMode == ModernNavigationViewPaneDisplayMode.Top;
        foreach (var (property, slot) in _paneSlots)
        {
            var destination = isTop ? slot.Top : slot.Left;
            var previous = isTop ? slot.Left : slot.Top;
            // Move the same presenter, as upstream swaps Pane content between its two template hosts.
            // Duplicating bindings in both trees would parent a WPF UIElement twice.
            if (previous is not null && ReferenceEquals(previous.Child, slot.Presenter)) previous.Child = null;
            if (destination is not null && !ReferenceEquals(destination.Child, slot.Presenter)) destination.Child = slot.Presenter;
            if (slot.Left is not null) slot.Left.Visibility = !isTop && GetValue(property) is not null ? Visibility.Visible : Visibility.Collapsed;
            if (slot.Top is not null) slot.Top.Visibility = isTop && GetValue(property) is not null ? Visibility.Visible : Visibility.Collapsed;
        }
        UpdatePaneTitleHost();
        ScheduleTopNavigationLayout();
    }

    private void UpdatePaneTitleHost()
    {
        var isTop = PaneDisplayMode == ModernNavigationViewPaneDisplayMode.Top;
        var name = isTop ? "PART_TopPaneTitleHost"
            : TemplateSettings.PaneToggleButtonVisibility == Visibility.Visible ? "PART_TogglePaneTitleHost" : "PART_LeftPaneTitleHost";
        var host = (isTop ? GetTemplateChild(name) : FindNamedDescendant(_splitView?.Pane as DependencyObject, name)) as Border;
        if (!ReferenceEquals(host, _paneTitleHost))
        {
            if (_paneTitleHost is not null) _paneTitleHost.Child = null;
            _paneTitleHost = host;
            if (host is not null)
            {
                _paneTitleText ??= new TextBlock { FontSize = 16, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
                _paneTitleText.SetBinding(TextBlock.TextProperty, new Binding(nameof(PaneTitle)) { Source = this, Mode = BindingMode.OneWay });
                host.Child = _paneTitleText;
            }
        }
        if (host is not null)
        {
            host.Margin = isTop ? new Thickness(16, 0, 16, 0) : new Thickness(12, 4, 8, 6);
            host.Visibility = !string.IsNullOrEmpty(PaneTitle) && (isTop ? !IsPaneToggleVisible : IsPaneOpen)
                ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private static void OnPaneSlotContentChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var view = (ModernNavigationView)d;
        view.UpdatePaneSlots();
        view.UpdateTemplateVisualStates();
    }

    private void TopPaneSlot_OnSizeChanged(object sender, SizeChangedEventArgs e) => ScheduleTopNavigationLayout();
}
