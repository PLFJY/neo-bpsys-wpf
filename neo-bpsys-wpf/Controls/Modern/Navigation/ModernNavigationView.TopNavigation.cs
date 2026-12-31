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
    private readonly ModernTopNavigationLayout _topLayout = new();
    private readonly Dictionary<ModernNavigationEntry, double> _topMeasuredWidths = [];
    private bool _topWidthsInvalid = true;
    private readonly HashSet<ModernNavigationEntry> _topDirtyWidths = [];
    private double _topPrimaryChromeWidth;
    private void ScheduleTopNavigationLayout()
    {
        if (_topNavigationRoot is null)
        {
            return;
        }

        if (!IsLoaded || PaneDisplayMode != ModernNavigationViewPaneDisplayMode.Top)
        {
            SetTopNavigationEntries([], []);
            if (_topOverflowButton is not null)
                _topOverflowButton.Visibility = Visibility.Collapsed;
            if (_topOverflowPopup is not null)
                _topOverflowPopup.IsOpen = false;
            return;
        }

        if (_topNavigationLayoutOperation?.Status == DispatcherOperationStatus.Pending)
        {
            return;
        }

        _topNavigationLayoutOperation = Dispatcher.BeginInvoke(
            DispatcherPriority.Loaded,
            new Action(() =>
            {
                _topNavigationLayoutOperation = null;
                UpdateTopNavigationLayout();
            }));
    }

    private void UpdateTopNavigationLayout()
    {
        if (_topNavigationRoot is null
            || PART_TopItemsSelector is null
            || _topOverflowButton is null
            || PaneDisplayMode != ModernNavigationViewPaneDisplayMode.Top)
        {
            return;
        }

        if (_topNavigationRoot.ActualWidth <= 0 || MenuEntries.Count == 0)
        {
            SetTopNavigationEntries(MenuEntries, Array.Empty<ModernNavigationEntry>());
            _topOverflowButton.Visibility = Visibility.Collapsed;
            return;
        }

        foreach (var entry in _topDirtyWidths)
        {
            if (!MenuEntries.Contains(entry)) continue;
            if (PART_TopItemsSelector.ItemContainerGenerator.ContainerFromItem(entry) is not FrameworkElement container)
            {
                _topWidthsInvalid = true;
                break;
            }
            container.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            _topMeasuredWidths[entry] = container.DesiredSize.Width;
        }
        _topDirtyWidths.Clear();
        if (_topWidthsInvalid || MenuEntries.Any(entry => !_topMeasuredWidths.ContainsKey(entry)))
        {
            // Like the upstream width-cache invalidation, realize the full primary list first.
            // Measuring its actual containers also preserves arbitrary WPF content and inherited resources.
            StopSelectionIndicatorMotion();
            SetTopNavigationEntries(MenuEntries, []);
            PART_TopItemsSelector.UpdateLayout();
            _topMeasuredWidths.Clear();
            foreach (var entry in MenuEntries)
            {
                if (PART_TopItemsSelector.ItemContainerGenerator.ContainerFromItem(entry) is not FrameworkElement container)
                    return;
                container.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                _topMeasuredWidths.Add(entry, container.DesiredSize.Width);
            }
            PART_TopItemsSelector.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            _topPrimaryChromeWidth = Math.Max(0, PART_TopItemsSelector.DesiredSize.Width - _topMeasuredWidths.Values.Sum());
            _topWidthsInvalid = false;
        }
        var itemWidths = MenuEntries.Select(entry => _topMeasuredWidths[entry]).ToArray();
        var oldOverflowButtonVisibility = _topOverflowButton.Visibility;
        _topOverflowButton.Visibility = Visibility.Visible;
        _topOverflowButton.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var overflowButtonWidth = Math.Max(0, _topOverflowButton.DesiredSize.Width);
        _topOverflowButton.Visibility = oldOverflowButtonVisibility;
        var customContentWidth = 0D;
        foreach (var slot in _paneSlots.Values)
            if (slot.Top is { Visibility: Visibility.Visible } top)
            {
                top.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                customContentWidth += top.DesiredSize.Width;
            }
        if (GetTemplateChild("PART_TopPaneTitleHost") is FrameworkElement { Visibility: Visibility.Visible } title)
        {
            title.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            customContentWidth += title.DesiredSize.Width;
        }
        var auxiliaryWidth = GetSelectorDesiredWidth(_topFooterSelector) + GetSelectorDesiredWidth(_topSettingsSelector);
        var selectedRoot = _selectedEntry;
        while (selectedRoot?.Parent is { } parent) selectedRoot = parent;
        var partition = _topLayout.Partition(
            MenuEntries, itemWidths,
            Math.Max(0, _topNavigationRoot.ActualWidth - customContentWidth - auxiliaryWidth - _topPrimaryChromeWidth),
            overflowButtonWidth,
            selectedRoot);

        SetTopNavigationEntries(
            partition.Primary.Select(index => MenuEntries[index]),
            partition.Overflow.Select(index => MenuEntries[index]));
        if (_pendingTopOverflowSelectionAnimation
            && ReferenceEquals(_selectedEntry, _pendingTopOverflowSelectedEntry)
            && _pendingTopOverflowSelectedEntry is { } pendingEntry
            && selectedRoot is not null && PrimaryMenuEntries.Contains(selectedRoot))
        {
            LayoutUpdated -= OnTopOverflowSelectionLayoutUpdated;
            LayoutUpdated += OnTopOverflowSelectionLayoutUpdated;
        }
        TemplateSettings.Update(this);
        _topOverflowButton.Visibility = OverflowMenuEntries.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (OverflowMenuEntries.Count == 0 && _topOverflowPopup is not null)
            _topOverflowPopup.IsOpen = false;
    }

    private static double GetSelectorDesiredWidth(ListBox? selector)
    {
        if (selector is null || selector.Visibility != Visibility.Visible || selector.Items.Count == 0)
            return 0;
        selector.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return Math.Max(0, selector.DesiredSize.Width);
    }

    private void SetTopNavigationEntries(
        IEnumerable<ModernNavigationEntry> primaryEntries,
        IEnumerable<ModernNavigationEntry> overflowEntries)
    {
        var primary = primaryEntries.ToArray();
        var overflow = overflowEntries.ToArray();
        foreach (var removed in PrimaryMenuEntries.Where(entry => !primary.Contains(entry)).ToArray()) PrimaryMenuEntries.Remove(removed);
        foreach (var removed in OverflowMenuEntries.Where(entry => !overflow.Contains(entry)).ToArray()) OverflowMenuEntries.Remove(removed);
        ReconcileEntries(primary.Cast<object?>(), PrimaryMenuEntries, isFooter: false);
        ReconcileEntries(overflow.Cast<object?>(), OverflowMenuEntries, isFooter: false);
        TemplateSettings?.Update(this);
    }

    internal DataTemplate? GetMenuEntryTemplate() =>
        TryFindResource("ModernNavigationMenuEntryTemplate") as DataTemplate
        ?? (GetTemplateChild("PART_MenuItemsControl") as ItemsControl)?.ItemTemplate;

    internal DataTemplate? GetNavigationItemTemplate(object item, DependencyObject container) =>
        ItemTemplateSelector?.SelectTemplate(item, container) ?? ItemTemplate;

    internal Style? GetNavigationItemContainerStyle(object item, DependencyObject container, object? parameter = null)
    {
        if (parameter is string { } styleSlot && styleSlot.Equals("PaneToggle", StringComparison.Ordinal))
            return PaneToggleButtonStyle;
        var source = item is ModernNavigationEntry entry ? entry.SourceItem : item;
        return ItemContainerStyleSelector?.SelectStyle(source, container) ?? ItemContainerStyle
            ?? (item as ModernNavigationEntry)?.SourceModernNavigationViewItem?.Style;
    }

    private static void SetCurrentAutomationName(FrameworkElement element, string localizationKey) =>
        AutomationProperties.SetName(
            element,
            I18nHelper.GetLocalizedString(AppI18nDictionaries.Team, localizationKey));

    private static void OnHeaderVisibilityInputChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((ModernNavigationView)d).UpdateHeaderVisibility();

    private void UpdateHeaderVisibility()
    {
        var isTopNavigation = PaneDisplayMode == ModernNavigationViewPaneDisplayMode.Top;
        var isMinimalSidePane = !isTopNavigation && DisplayMode == ModernNavigationViewDisplayMode.Minimal;
        SetValue(
            HeaderVisibilityProperty,
            Header is not null && (AlwaysShowHeader || isMinimalSidePane) ? Visibility.Visible : Visibility.Collapsed);
        UpdateTemplateVisualStates();
    }

    private static void OnTemplateStatePropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var navigationView = (ModernNavigationView)d;
        navigationView.TemplateSettings.Update(navigationView);
        navigationView.UpdatePaneSlots();
        navigationView.UpdateTemplateVisualStates();
    }

    private void UpdateTemplateVisualStates()
    {
        var isTop = PaneDisplayMode == ModernNavigationViewPaneDisplayMode.Top;
        var displayModeState = isTop
            ? "TopNavigationMinimal"
            : DisplayMode switch
            {
                ModernNavigationViewDisplayMode.Expanded => "Expanded",
                ModernNavigationViewDisplayMode.Compact => "Compact",
                _ when TemplateSettings.BackButtonVisibility == Visibility.Visible => "MinimalWithBackButton",
                _ => "Minimal"
            };
        VisualStateManager.GoToState(this, displayModeState, useTransitions: true);
        VisualStateManager.GoToState(this,
            HeaderVisibility == Visibility.Visible ? "HeaderVisible" : "HeaderCollapsed",
            useTransitions: false);
    }

    internal void InvokeTopContainer(ModernNavigationEntry entry, DependencyObject container)
    {
        if (PaneDisplayMode == ModernNavigationViewPaneDisplayMode.Top && OverflowMenuEntries.Contains(entry))
        {
            if (_topOverflowPopup is not null) _topOverflowPopup.IsOpen = false;
            var old = _selectionInvocationFromTopOverflow;
            _selectionInvocationFromTopOverflow = true;
            try { QueueTopOverflowSelectionFocusRestore(entry, InvokeEntry(entry)); }
            finally { _selectionInvocationFromTopOverflow = old; }
            ScheduleTopNavigationLayout();
        }
        else InvokeEntry(entry);
    }

    private void TopOverflowButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (_topOverflowPopup is null || OverflowMenuEntries.Count == 0)
            return;

        _topOverflowPopup.IsOpen = !_topOverflowPopup.IsOpen;
        if (_topOverflowPopup.IsOpen)
            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
            {
                if (_topOverflowPopup?.IsOpen == true
                    && OverflowMenuEntries.FirstOrDefault(IsKeyboardFocusableEntry) is { } first)
                    FocusNavigationEntry(first);
            }));
    }

    private void TopNavigationAuxiliarySelector_OnSizeChanged(object sender, SizeChangedEventArgs e) =>
        ScheduleTopNavigationLayout();

    private void TopOverflowSelector_OnKeyDown(object sender, KeyEventArgs e)
    {
        if (_topOverflowPopup?.IsOpen != true)
            return;

        if (e.Key == Key.Escape)
        {
            _topOverflowPopup.IsOpen = false;
            _topOverflowButton?.Focus();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Tab && (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) == ModifierKeys.None)
        {
            _topOverflowPopup.IsOpen = false;
            if (_topOverflowButton is { IsVisible: true, IsEnabled: true } overflowButton)
            {
                var direction = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)
                    ? FocusNavigationDirection.Previous
                    : FocusNavigationDirection.Next;
                if (direction == FocusNavigationDirection.Previous)
                {
                    // WPF restores focus from a Popup asynchronously. MoveFocus from the
                    // Popup tree can therefore land on the Window before its owner is ready.
                    Dispatcher.BeginInvoke(
                        DispatcherPriority.ContextIdle,
                        new Action(FocusPreviousTopNavigationTarget));
                }
                else
                {
                    overflowButton.Focus();
                    overflowButton.MoveFocus(new TraversalRequest(direction));
                }
            }
            e.Handled = true;
        }
    }

    private void FocusPreviousTopNavigationTarget()
    {
        foreach (var slot in _paneSlots.Values.Reverse())
            if (FindLastTabStop(slot.Top) is { } target && target.Focus()) return;

        if (FocusLastListBoxItem(_topSettingsSelector)
            || FocusLastListBoxItem(_topFooterSelector)
            || FocusLastListBoxItem(PART_TopItemsSelector))
        {
            return;
        }
    }

    private static bool FocusLastListBoxItem(ListBox? selector)
    {
        if (selector is null || !selector.IsVisible || !selector.IsEnabled)
            return false;

        if (selector.Items.Count > 0
            && selector.ItemContainerGenerator.ContainerFromIndex(selector.Items.Count - 1) is Control container
            && container.IsTabStop
            && container.IsEnabled
            && container.IsVisible
            && container.Focus())
        {
            return true;
        }

        return selector.Focus();
    }

    private static Control? FindLastTabStop(DependencyObject? root)
    {
        if (root is null)
            return null;

        Control? lastFocusable = null;
        var pending = new Stack<DependencyObject>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            if (current is Control control
                && control.IsTabStop
                && control.Focusable
                && control.IsEnabled
                && control.IsVisible)
            {
                lastFocusable = control;
            }

            for (var index = VisualTreeHelper.GetChildrenCount(current) - 1; index >= 0; index--)
                pending.Push(VisualTreeHelper.GetChild(current, index));
        }

        return lastFocusable;
    }

    private void QueueTopOverflowSelectionFocusRestore(ModernNavigationEntry entry, bool navigationSucceeded)
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (_topOverflowPopup?.IsOpen == true)
                return;

            if (navigationSucceeded)
            {
                if (FindNavigationButton(this, entry) is { IsEnabled: true, IsVisible: true } button)
                {
                    button.Focus();
                    return;
                }

                if (FindNavigationContainer(this, entry) is UIElement container && container.IsEnabled && container.IsVisible)
                {
                    container.Focus();
                    return;
                }
            }

            if (_topOverflowButton is { IsEnabled: true, IsVisible: true } overflowButton)
                overflowButton.Focus();
        }));
    }


}
