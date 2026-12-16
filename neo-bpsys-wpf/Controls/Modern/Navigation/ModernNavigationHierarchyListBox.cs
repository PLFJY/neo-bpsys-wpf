#nullable enable

using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace neo_bpsys_wpf.Controls.Modern.Navigation;

/// <summary>Provides Escape dismissal and focus restoration for a navigation hierarchy list.</summary>
public sealed class ModernNavigationHierarchyListBox : ListBox
{
    /// <inheritdoc />
    protected override DependencyObject GetContainerForItemOverride() => new ModernNavigationEntryContainer();

    /// <inheritdoc />
    protected override bool IsItemItsOwnContainerOverride(object item) => item is ModernNavigationEntryContainer;
    /// <summary>Initializes a hierarchy list hosted in a navigation popup.</summary>
    public ModernNavigationHierarchyListBox()
    {
    }

    /// <inheritdoc />
    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (e.Handled) return;
        var current = FindAncestor<ModernNavigationViewItem>(e.OriginalSource as DependencyObject ?? this)?.DataContext as ModernNavigationEntry;
        var owner = current?.NavigationView ?? (DataContext as ModernNavigationEntry)?.NavigationView;
        if (e.Key is Key.Up or Key.Down or Key.Home or Key.End)
        {
            var entries = Items.OfType<ModernNavigationEntry>().Where(entry => entry.IsEnabled && !entry.IsHeader && !entry.IsSeparator).ToList();
            var index = current is null ? -1 : entries.IndexOf(current);
            index = e.Key == Key.Home ? 0 : e.Key == Key.End ? entries.Count - 1 : index + (e.Key == Key.Up ? -1 : 1);
            if (index >= 0 && index < entries.Count && owner?.FocusNavigationEntry(entries[index]) == true)
            {
                owner.FollowKeyboardFocus(entries[index]);
                e.Handled = true;
            }
            return;
        }
        if (e.Key == Key.Right && current?.HasChildren == true)
        {
            current.IsExpanded = true;
            e.Handled = true;
            return;
        }
        if (e.Key is not (Key.Escape or Key.Left)) return;
        if (DataContext is ModernNavigationEntry entry)
        {
            entry.IsExpanded = false;
            owner?.FocusNavigationEntry(entry);
            e.Handled = true;
        }

        var expandedRow = FindAncestor<ListBoxItem>(this);
        if (expandedRow is not null)
        {
            var expandButton = FindVisualChild<ToggleButton>(expandedRow);
            if (expandButton is not null)
            {
                e.Handled = true;
                Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() => expandButton.Focus()));
                return;
            }
        }

        var popup = FindAncestor<Popup>(this);
        var placementTarget = popup?.PlacementTarget as UIElement;
        if (placementTarget is not null)
        {
            e.Handled = true;
            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() => placementTarget.Focus()));
        }
    }

    private static T? FindAncestor<T>(DependencyObject element) where T : DependencyObject
    {
        var visited = new HashSet<DependencyObject>();
        DependencyObject? current = element;
        while (current is not null && visited.Add(current))
        {
            if (current is T match)
                return match;
            current = VisualTreeHelper.GetParent(current)
                ?? LogicalTreeHelper.GetParent(current)
                ?? (current as FrameworkElement)?.TemplatedParent;
        }
        return null;
    }

    private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T match)
                return match;
            if (FindVisualChild<T>(child) is { } descendant)
                return descendant;
        }
        return null;
    }
}

internal sealed class ModernNavigationEntryContainer : ListBoxItem
{
    protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        // This is a recycling layout wrapper. Selection belongs to the NavigationView item.
    }
    protected override AutomationPeer OnCreateAutomationPeer() => new ModernNavigationEntryContainerPeer(this);
}

internal sealed class ModernNavigationEntryContainerPeer(ModernNavigationEntryContainer owner) : FrameworkElementAutomationPeer(owner)
{
    protected override bool IsControlElementCore() => false;
    protected override bool IsContentElementCore() => false;
}
