#nullable enable
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace neo_bpsys_wpf.Controls.Modern.Navigation;

/// <summary>在有限高度内为导航菜单和底部菜单分配滚动视口。</summary>
public sealed class ModernNavigationPaneGrid : Grid
{
    /// <summary>初始化导航面板布局。</summary>
    public ModernNavigationPaneGrid()
    {
        AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(OnScrollChanged));
    }

    /// <inheritdoc />
    protected override Size MeasureOverride(Size constraint)
    {
        if (RowDefinitions.Count < 8 || double.IsPositiveInfinity(constraint.Height))
        {
            if (RowDefinitions.Count >= 6) RowDefinitions[5].MaxHeight = double.PositiveInfinity;
            var unboundedFooter = Children.OfType<ListBox>().FirstOrDefault(child => GetRow(child) == 5);
            unboundedFooter?.ClearValue(MaxHeightProperty);
            SetSeparatorVisible(false);
            return base.MeasureOverride(constraint);
        }

        var footerRow = RowDefinitions[5];
        if (double.IsPositiveInfinity(footerRow.MaxHeight))
            footerRow.MaxHeight = constraint.Height / 2;
        var desired = base.MeasureOverride(constraint);
        var menu = Children.OfType<ListBox>().FirstOrDefault(child => GetRow(child) == 4);
        var footer = Children.OfType<ListBox>().FirstOrDefault(child => GetRow(child) == 5);
        if (menu is null || footer is null) return desired;

        var fixedHeight = Children.Cast<UIElement>()
            .Where(child => GetRow(child) is < 4 or > 5 && child.Visibility != Visibility.Collapsed)
            .Sum(child => child.DesiredSize.Height);
        var paneFooterHeight = Children.Cast<UIElement>().Where(child => GetRow(child) == 7).Sum(child => child.DesiredSize.Height);
        var available = Math.Max(0, constraint.Height - fixedHeight + paneFooterHeight);
        var menuNeed = GetContentHeight(menu);
        var footerNeed = GetContentHeight(footer) + paneFooterHeight;
        var settings = Children.OfType<ListBox>().FirstOrDefault(child => GetRow(child) == 6);
        SetSeparatorVisible(menu.HasItems && (footer.HasItems || settings is { HasItems: true, Visibility: Visibility.Visible })
            && menuNeed + footerNeed > available + .5);
        double cap;
        if (!footer.HasItems) cap = 0;
        else if (!menu.HasItems) cap = available;
        else if (menuNeed <= 0 || footerNeed <= 0) cap = available / 2;
        else if (menuNeed + footerNeed <= available) cap = footerNeed;
        else if (menuNeed <= available / 2) cap = available - menuNeed;
        else if (footerNeed <= available / 2) cap = footerNeed;
        else cap = available / 2;

        cap = Math.Max(0, cap - paneFooterHeight);
        var footerCap = footer.HasItems ? Math.Max(0, cap - footer.Margin.Top - footer.Margin.Bottom) : double.PositiveInfinity;
        if (double.IsInfinity(footer.MaxHeight) != double.IsInfinity(footerCap)
            || double.IsFinite(footerCap) && Math.Abs(footer.MaxHeight - footerCap) > .5
            || Math.Abs(footerRow.MaxHeight - cap) > .5)
        {
            footer.MaxHeight = footerCap;
            footerRow.MaxHeight = cap;
            desired = base.MeasureOverride(constraint);
        }
        return desired;
    }

    private static double GetContentHeight(ListBox list)
    {
        if (!list.HasItems) return 0;
        var scroll = list.Template?.FindName("MenuItemsScrollViewer", list) as ScrollViewer;
        var extent = scroll?.ExtentHeight ?? 0;
        if (scroll is { ViewportHeight: > 0 } && extent <= scroll.ViewportHeight)
            return list.DesiredSize.Height;
        if (scroll is { CanContentScroll: true, ViewportHeight: > 0, ActualHeight: > 0 }
            && (FindItemsPanel(list) is not VirtualizingStackPanel panel
                || VirtualizingPanel.GetScrollUnit(panel) == ScrollUnit.Item && VirtualizingPanel.GetScrollUnit(list) == ScrollUnit.Item))
            extent *= scroll.ActualHeight / scroll.ViewportHeight;
        return Math.Max(list.DesiredSize.Height, extent + list.Margin.Top + list.Margin.Bottom);
    }

    private static Panel? FindItemsPanel(DependencyObject root)
    {
        if (root is Panel { IsItemsHost: true } panel) return panel;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            if (FindItemsPanel(VisualTreeHelper.GetChild(root, index)) is { } found) return found;
        return null;
    }

    private void SetSeparatorVisible(bool visible)
    {
        var separator = Children.OfType<Border>().FirstOrDefault(child => child.Name == "PART_PaneItemsSeparator");
        if (separator is not null) separator.Opacity = visible ? 1 : 0;
    }

    private void OnScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.OriginalSource is ScrollViewer { TemplatedParent: ListBox list }
            && ReferenceEquals(list.Parent, this)
            && GetRow(list) is 4 or 5
            && (e.ExtentHeightChange != 0 || e.ViewportHeightChange != 0))
        {
            InvalidateMeasure();
        }
    }
}
