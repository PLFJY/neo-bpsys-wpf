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
    private int _selectionGeneration;
    private bool InvokeEntry(ModernNavigationEntry entry)
    {
        if (!entry.IsEnabled || entry.IsHeader || entry.IsSeparator) return false;
        var generation = _selectionGeneration;
        var args = RaiseItemInvoked(entry);
        if (args.Handled && !args.NavigationSucceeded) return false;
        if (entry.SelectsOnInvoked && generation == _selectionGeneration) SetSelectedEntry(entry, raiseSelectionChanged: true);
        if (entry.HasChildren) entry.IsExpanded = !entry.IsExpanded;
        if (!entry.HasChildren && entry.SelectsOnInvoked)
        {
            ModernNavigationEntry? flyoutRoot = null;
            for (var parent = entry.Parent; parent is not null; parent = parent.Parent)
                if (parent.IsChildrenInFlyout) { parent.IsExpanded = false; flyoutRoot = parent; }
            if (flyoutRoot is { } focusEntry)
                Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
                {
                    if (IsLoaded && !focusEntry.IsExpanded) FocusNavigationEntry(focusEntry);
                }));
        }
        if (!entry.HasChildren && IsPaneInOverlayMode()) SetCurrentValue(IsPaneOpenProperty, false);
        return true;
    }

    private bool SelectEntryProgrammatically(ModernNavigationEntry entry)
    {
        if (entry.IsHeader || entry.IsSeparator) return false;
        SetSelectedEntry(entry, raiseSelectionChanged: true);
        return true;
    }

    private ModernNavigationViewItemInvokedEventArgs RaiseItemInvoked(ModernNavigationEntry entry)
    {
        var isSettingsInvoked = SettingsMenuEntries.Contains(entry);
        var args = new ModernNavigationViewItemInvokedEventArgs(entry, GetNavigationTransitionInfo(entry), isSettingsInvoked);
        ItemInvoked?.Invoke(this, args);
        if (isSettingsInvoked)
            SettingsInvoked?.Invoke(this, args);
        NavigationItemInvoked?.Invoke(this, args);
        return args;
    }

    private ModernNavigationTransitionInfo? GetNavigationTransitionInfo(ModernNavigationEntry? entry)
    {
        var rootEntry = entry;
        while (rootEntry?.Parent is { } parent) rootEntry = parent;
        if (PaneDisplayMode == ModernNavigationViewPaneDisplayMode.Top
            && (_selectionInvocationFromTopOverflow || rootEntry is not null && OverflowMenuEntries.Contains(rootEntry)))
        {
            return new SlideNavigationTransitionInfo
            {
                Effect = SlideNavigationTransitionEffect.FromRight
            };
        }

        if (PaneDisplayMode != ModernNavigationViewPaneDisplayMode.Top)
        {
            return new EntranceNavigationTransitionInfo();
        }

        if (_selectedEntry is null || entry is null)
        {
            return new EntranceNavigationTransitionInfo();
        }

        var entries = AllEntries().ToList();
        var oldIndex = entries.IndexOf(_selectedEntry);
        var newIndex = entries.IndexOf(entry);
        if (oldIndex < 0 || newIndex < 0 || oldIndex == newIndex)
        {
            return new EntranceNavigationTransitionInfo();
        }

        return new SlideNavigationTransitionInfo
        {
            Effect = newIndex > oldIndex
                ? SlideNavigationTransitionEffect.FromRight
                : SlideNavigationTransitionEffect.FromLeft
        };
    }

    private void SetSelectedEntry(ModernNavigationEntry? entry, bool raiseSelectionChanged)
    {
        if (ReferenceEquals(_selectedEntry, entry))
        {
            return;
        }

        var previousEntry = _selectedEntry;
        _selectionGeneration++;
        var selectedRoot = entry;
        while (selectedRoot?.Parent is { } parent) selectedRoot = parent;
        var isOverflowPromotion = PaneDisplayMode == ModernNavigationViewPaneDisplayMode.Top
            && selectedRoot is not null
            && OverflowMenuEntries.Contains(selectedRoot);
        if (isOverflowPromotion)
        {
            StopSelectionIndicatorMotion();
            _pendingTopOverflowPreviousSelectionEntry = previousEntry;
            _pendingTopOverflowSelectedEntry = entry;
            _pendingTopOverflowSelectionAnimation = true;
        }
        else
        {
            LayoutUpdated -= OnTopOverflowSelectionLayoutUpdated;
            ClearPendingTopOverflowSelectionAnimation();
        }

        var isSettingsSelected = entry is not null && SettingsMenuEntries.Contains(entry);
        var recommendedTransitionInfo = GetNavigationTransitionInfo(entry);
        _isUpdatingSelectionEntries = true;
        try
        {
            if (_selectedEntry is not null)
            {
                _selectedEntry.SourceNavigationViewItem?.SetCurrentValue(NavigationViewItem.IsActiveProperty, false);
            }

            _selectionModel.Select(entry, AllEntries());
            SyncSelectedEntryProperty(_selectedEntry);
            SyncSelectedItemProperty(_selectedEntry?.SourceItem);

            if (_selectedEntry is not null)
                _selectedEntry.SourceNavigationViewItem?.SetCurrentValue(NavigationViewItem.IsActiveProperty, true);
        }
        finally
        {
            _isUpdatingSelectionEntries = false;
        }

        UpdateSideNavigationTabStop();
        if (!isOverflowPromotion)
            AnimateSelectionIndicator(previousEntry, _selectedEntry);

        if (raiseSelectionChanged)
        {
            SelectionChanged?.Invoke(this, new ModernNavigationViewSelectionChangedEventArgs(
                previousEntry,
                _selectedEntry,
                isSettingsSelected,
                recommendedTransitionInfo));
        }

        ScheduleTopNavigationLayout();
    }


}
