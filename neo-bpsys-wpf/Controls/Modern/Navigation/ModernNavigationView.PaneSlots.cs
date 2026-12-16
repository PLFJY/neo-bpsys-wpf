#nullable enable
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace neo_bpsys_wpf.Controls.Modern.Navigation;

public partial class ModernNavigationView
{
    private readonly Dictionary<DependencyProperty, (Border? Left, Border? Top, ContentPresenter Presenter)> _paneSlots = [];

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
        ScheduleTopNavigationLayout();
    }

    private static void OnPaneSlotContentChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var view = (ModernNavigationView)d;
        view.UpdatePaneSlots();
        view.UpdateTemplateVisualStates();
    }

    private void TopPaneSlot_OnSizeChanged(object sender, SizeChangedEventArgs e) => ScheduleTopNavigationLayout();
}
