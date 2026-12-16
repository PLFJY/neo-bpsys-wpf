#nullable enable

using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Animation;
using System.Windows.Media;
using System.Windows.Threading;
using neo_bpsys_wpf.Helpers;
using neo_bpsys_wpf.Controls.Modern.Frame;
using neo_bpsys_wpf.Controls.Modern.SplitView;
using neo_bpsys_wpf.ProductTour;
using WPFLocalizeExtension.Engine;
using Wpf.Ui.Animations;
using Wpf.Ui.Controls;

namespace neo_bpsys_wpf.Controls.Modern.Navigation;

public partial class ModernNavigationView
{
    private void SetItemsSource(object? oldSource, object? newSource, bool isFooter)
    {
        var handler = isFooter ? new EventHandler<NotifyCollectionChangedEventArgs>(OnFooterItemsSourceCollectionChanged)
            : OnMenuItemsSourceCollectionChanged;
        if (oldSource is INotifyCollectionChanged oldCollection) CollectionChangedEventManager.RemoveHandler(oldCollection, handler);
        if (newSource is INotifyCollectionChanged newCollection) CollectionChangedEventManager.AddHandler(newCollection, handler);
        if (isFooter) RebuildFooterMenuEntries();
        else RebuildMenuEntries();
    }

    private void OnMenuItemsSourceCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => RebuildMenuEntries();
    private void OnFooterItemsSourceCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => RebuildFooterMenuEntries();

    private void RebuildMenuEntries()
    {
        RebuildEntries(MenuItemsSource is null ? _menuItems : EnumerateItems(MenuItemsSource), MenuEntries, isFooter: false);
    }

    private void RebuildFooterMenuEntries()
    {
        RebuildEntries(FooterMenuItemsSource is null ? _footerMenuItems : EnumerateItems(FooterMenuItemsSource), FooterMenuEntries, isFooter: true);
        ScheduleTopNavigationLayout();
    }

    private void RebuildEntries(IEnumerable source, ObservableCollection<ModernNavigationEntry> target, bool isFooter)
    {
        _topWidthsInvalid = true;
        var previousEntries = target.ToArray();
        ReconcileEntries(source.Cast<object?>(), target, isFooter);
        foreach (var entry in target)
            entry.AttachTo(this);
        foreach (var removedEntry in previousEntries.Where(entry => !target.Contains(entry)))
            removedEntry.Dispose();

        if (_selectedEntry is not null)
        {
            var selected = AllEntries().FirstOrDefault(entry => IsSameEntry(entry, _selectedEntry));
            SetSelectedEntry(selected, raiseSelectionChanged: false);
        }

        RefreshEntryCommands();
        if (!isFooter)
            ScheduleTopNavigationLayout();
    }

    private void ReconcileEntries(
        IEnumerable<object?> desiredItems,
        ObservableCollection<ModernNavigationEntry> target,
        bool isFooter)
    {
        var desired = desiredItems.ToList();
        for (var targetIndex = 0; targetIndex < desired.Count; targetIndex++)
        {
            var desiredItem = desired[targetIndex];
            if (targetIndex < target.Count && IsEntryForItem(target[targetIndex], desiredItem))
            {
                continue;
            }

            var existingIndex = -1;
            for (var candidateIndex = targetIndex + 1; candidateIndex < target.Count; candidateIndex++)
            {
                if (IsEntryForItem(target[candidateIndex], desiredItem))
                {
                    existingIndex = candidateIndex;
                    break;
                }
            }

            if (existingIndex >= 0)
            {
                target.Move(existingIndex, targetIndex);
            }
            else
            {
                target.Insert(targetIndex, ModernNavigationEntry.FromSource(desiredItem!, isFooter, this));
            }
        }

        while (target.Count > desired.Count)
        {
            target.RemoveAt(target.Count - 1);
        }
    }

    private static bool IsEntryForItem(ModernNavigationEntry entry, object? item) =>
        item is ModernNavigationEntry existingEntry
            ? ReferenceEquals(entry, existingEntry)
            : AreSameSourceItem(entry.SourceItem, item);

    private static bool AreSameSourceItem(object? left, object? right)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }

        if (left is null || right is null)
        {
            return false;
        }

        var type = left.GetType();
        return type == right.GetType()
            && (type.IsValueType || left is string)
            && left.Equals(right);
    }


}
