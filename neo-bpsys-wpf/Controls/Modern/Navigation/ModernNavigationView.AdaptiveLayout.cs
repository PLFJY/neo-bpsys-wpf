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
    private void UpdateAdaptiveDisplayMode(double width)
    {
        var nextMode = PaneDisplayMode switch
        {
            ModernNavigationViewPaneDisplayMode.Auto when width >= ExpandedModeThresholdWidth => ModernNavigationViewDisplayMode.Expanded,
            ModernNavigationViewPaneDisplayMode.Auto when width > 0 && width < CompactModeThresholdWidth => ModernNavigationViewDisplayMode.Minimal,
            ModernNavigationViewPaneDisplayMode.Auto => ModernNavigationViewDisplayMode.Compact,
            ModernNavigationViewPaneDisplayMode.Left => ModernNavigationViewDisplayMode.Expanded,
            ModernNavigationViewPaneDisplayMode.LeftCompact => ModernNavigationViewDisplayMode.Compact,
            ModernNavigationViewPaneDisplayMode.LeftMinimal => ModernNavigationViewDisplayMode.Minimal,
            ModernNavigationViewPaneDisplayMode.Top => ModernNavigationViewDisplayMode.Minimal,
            _ => throw new ArgumentOutOfRangeException(nameof(PaneDisplayMode), PaneDisplayMode, "Unknown navigation pane display mode.")
        };

        if (!_hasResolvedDisplayMode)
        {
            _hasResolvedDisplayMode = true;
            SetEffectiveDisplayMode(nextMode);
            UpdateAdaptiveTemplateLayout();
            if (nextMode != ModernNavigationViewDisplayMode.Expanded)
                SetPaneOpenFromLayout(false);
            else if (IsPaneVisible && !_wasPaneManuallyClosed)
                SetPaneOpenFromLayout(true);
            return;
        }

        var oldMode = DisplayMode;
        if (oldMode != nextMode)
        {
            SetEffectiveDisplayMode(nextMode);
            UpdateAdaptiveTemplateLayout();
            if (nextMode == ModernNavigationViewDisplayMode.Minimal
                || oldMode == ModernNavigationViewDisplayMode.Expanded && nextMode == ModernNavigationViewDisplayMode.Compact)
            {
                SetPaneOpenFromLayout(false);
            }
            else if (nextMode == ModernNavigationViewDisplayMode.Expanded && IsPaneVisible && !_wasPaneManuallyClosed)
            {
                SetPaneOpenFromLayout(true);
            }
        }

        UpdateAdaptiveTemplateLayout();
    }

    private void SetEffectiveDisplayMode(ModernNavigationViewDisplayMode displayMode)
    {
        var oldDisplayMode = DisplayMode;
        SetValue(DisplayModePropertyKey, displayMode);
        UpdateHeaderVisibility();
        DisplayModeChanged?.Invoke(this, new ModernNavigationViewDisplayModeChangedEventArgs(oldDisplayMode, displayMode));
    }

    private void SetPaneOpenFromLayout(bool isOpen)
    {
        if (IsPaneOpen == isOpen)
            return;

        _isPaneOpenChangingFromLayout = true;
        try
        {
            SetCurrentValue(IsPaneOpenProperty, isOpen);
        }
        finally
        {
            _isPaneOpenChangingFromLayout = false;
        }
    }

    private void UpdateAdaptiveTemplateLayout()
    {
        var isTop = PaneDisplayMode == ModernNavigationViewPaneDisplayMode.Top;
        var isMinimal = !isTop && DisplayMode == ModernNavigationViewDisplayMode.Minimal;
        // Only one set of containers may own arbitrary WPF Content at a time.
        if (!isTop) SetTopNavigationEntries([], []);
        if (_topFooterSelector is not null) _topFooterSelector.ItemsSource = isTop ? FooterMenuEntries : null;
        if (_topSettingsSelector is not null) _topSettingsSelector.ItemsSource = isTop ? SettingsMenuEntries : null;
        SetValue(IsMinimalModePropertyKey, isMinimal);
        foreach (var entry in AllEntries()) entry.NotifyPanePresentationChanged();
        RefreshVisibleSideEntries();
        TemplateSettings.Update(this);
        UpdatePaneSlots();

        SyncSplitViewState(isMinimal, isTop);
        _paneContentGrid ??= GetTemplateChild("PART_PaneContentGrid") as Grid;
        if (_minimalPaneToggleButton is not null)
            _minimalPaneToggleButton.Visibility = isMinimal && IsPaneToggleVisible ? Visibility.Visible : Visibility.Collapsed;
        UpdateTemplateVisualStates();
        UpdatePaneButtonAutomation();
        ScheduleTopNavigationLayout();
    }

    private void UpdatePaneOpenPresentation()
    {
        var isTop = PaneDisplayMode == ModernNavigationViewPaneDisplayMode.Top;
        var isMinimal = !isTop && DisplayMode == ModernNavigationViewDisplayMode.Minimal;
        // Only Compact switches children between the inline list and flyouts.
        if (!isTop && DisplayMode == ModernNavigationViewDisplayMode.Compact)
        {
            foreach (var entry in AllEntries()) entry.NotifyPanePresentationChanged();
            RefreshVisibleSideEntries();
        }
        TemplateSettings.Update(this);
        UpdatePaneTitleHost();
        SyncSplitViewState(isMinimal, isTop);
        UpdateTemplateVisualStates();
        UpdatePaneButtonAutomation();
    }

    private void UpdatePaneButtonAutomation()
    {
        if (_paneSearchButton is not null)
        {
            var searchLabel = I18nHelper.GetLocalizedString(AppI18nDictionaries.Common, "NavigationSearch");
            AutomationProperties.SetName(_paneSearchButton, searchLabel);
            _paneSearchButton.ToolTip = searchLabel;
        }
        var label = I18nHelper.GetLocalizedString(AppI18nDictionaries.Common, IsPaneOpen ? "NavigationClosePane" : "NavigationOpenPane");
        var regular = FindNamedDescendant(_splitView?.Pane as DependencyObject, "PART_RegularPaneToggleButton") as System.Windows.Controls.Button;
        foreach (var button in new[] { regular, _minimalPaneToggleButton }.OfType<System.Windows.Controls.Button>())
        {
            AutomationProperties.SetName(button, label);
            button.ToolTip = label;
        }
        if (FindNamedDescendant(_splitView?.Pane as DependencyObject, "PART_CloseButton") is System.Windows.Controls.Button close)
        {
            var closeLabel = I18nHelper.GetLocalizedString(AppI18nDictionaries.Common, "Close");
            AutomationProperties.SetName(close, closeLabel);
            close.ToolTip = closeLabel;
        }
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateAdaptiveDisplayMode(e.NewSize.Width);
        ScheduleTopNavigationLayout();
    }

    private void OnMinimalPaneToggleClick(object sender, RoutedEventArgs e) => SetCurrentValue(IsPaneOpenProperty, !IsPaneOpen);

    private void OnBackButtonClick(object sender, RoutedEventArgs e)
    {
        var args = new ModernNavigationViewBackRequestedEventArgs();
        BackRequested?.Invoke(this, args);
    }


    private static FrameworkElement? FindNamedDescendant(DependencyObject? root, string name)
    {
        if (root is null)
            return null;
        if (root is FrameworkElement element && element.Name == name)
            return element;

        var visualChildCount = root is Visual or System.Windows.Media.Media3D.Visual3D
            ? VisualTreeHelper.GetChildrenCount(root)
            : 0;
        for (var index = 0; index < visualChildCount; index++)
        {
            var match = FindNamedDescendant(VisualTreeHelper.GetChild(root, index), name);
            if (match is not null)
                return match;
        }

        foreach (var logicalChild in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            var match = FindNamedDescendant(logicalChild, name);
            if (match is not null)
                return match;
        }
        return null;
    }

    /// <inheritdoc />
    public bool EnsureNavigationTargetVisible(string targetKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetKey);
        var entry = AllEntries().FirstOrDefault(candidate =>
            candidate.IsEnabled
            && (candidate.TargetPageType?.FullName == targetKey
                || IsTagMatch(candidate, targetKey)
                || string.Equals(candidate.DisplayText, targetKey, StringComparison.Ordinal)));
        if (entry is null)
            return false;

        for (var parent = entry.Parent; parent is not null; parent = parent.Parent)
            parent.IsExpanded = true;
        if (IsPaneInOverlayMode() && !IsPaneOpen)
            SetCurrentValue(IsPaneOpenProperty, true);
        if (PaneDisplayMode == ModernNavigationViewPaneDisplayMode.Top
            && OverflowMenuEntries.Contains(entry)
            && _topOverflowPopup is not null)
        {
            _topOverflowPopup.IsOpen = true;
        }

        ApplyTemplate();
        UpdateAdaptiveTemplateLayout();
        if (ContainerFromMenuItem(entry) is FrameworkElement container)
            container.BringIntoView();
        return true;
    }

    private void SyncSplitViewState(bool isMinimal, bool isTop)
    {
        if (_splitView is null)
        {
            SetCurrentValue(ActualPaneLengthProperty, GetTargetPaneLength());
            return;
        }

        _isSynchronizingSplitView = true;
        try
        {
            _splitView.DisplayMode = isMinimal || isTop || !IsPaneVisible
                ? ModernSplitViewDisplayMode.Overlay
                : DisplayMode == ModernNavigationViewDisplayMode.Compact
                    ? ModernSplitViewDisplayMode.CompactOverlay
                    : ModernSplitViewDisplayMode.CompactInline;
            _splitView.OpenPaneLength = ActualWidth > 0 ? Math.Min(OpenPaneLength, ActualWidth) : OpenPaneLength;
            _splitView.CompactPaneLength = CompactPaneLength;
            _splitView.IsAnimationEnabled = IsAnimationEnabled;
            _splitView.IsLightDismissEnabled = IsPaneInOverlayMode() && IsLightDismissEnabled;
            var targetIsPaneOpen = IsPaneOpen && IsPaneVisible && !isTop;
            _splitView.IsPaneOpen = targetIsPaneOpen;
            SetCurrentValue(ActualPaneLengthProperty, _splitView.ActualPaneLength);
            if (IsPaneOpen != _splitView.IsPaneOpen && IsPaneVisible && !isTop)
                SetCurrentValue(IsPaneOpenProperty, _splitView.IsPaneOpen);
        }
        finally
        {
            _isSynchronizingSplitView = false;
        }
    }

    private void AttachSplitViewEvents()
    {
        if (_splitView is null)
            return;
        _splitView.PaneOpening += SplitView_OnPaneOpening;
        _splitView.PaneClosing += SplitView_OnPaneClosing;
        _splitView.PaneOpened += SplitView_OnPaneOpened;
        _splitView.PaneClosed += SplitView_OnPaneClosed;
    }

    private void DetachSplitViewEvents()
    {
        if (_splitView is null)
            return;
        _splitView.PaneOpening -= SplitView_OnPaneOpening;
        _splitView.PaneClosing -= SplitView_OnPaneClosing;
        _splitView.PaneOpened -= SplitView_OnPaneOpened;
        _splitView.PaneClosed -= SplitView_OnPaneClosed;
        _splitView = null;
    }

    private void SplitView_OnPaneOpening(object? sender, EventArgs e) => PaneOpening?.Invoke(this, e);

    private void SplitView_OnPaneClosing(object? sender, ModernSplitViewPaneClosingEventArgs e)
    {
        var args = new ModernNavigationViewPaneClosingEventArgs();
        PaneClosing?.Invoke(this, args);
        e.Cancel = args.Cancel;
        if (!args.Cancel && !_isSynchronizingSplitView)
        {
            _isSynchronizingSplitView = true;
            try { SetCurrentValue(IsPaneOpenProperty, false); }
            finally { _isSynchronizingSplitView = false; }
        }
    }

    private void SplitView_OnPaneOpened(object? sender, EventArgs e)
    {
        SetCurrentValue(ActualPaneLengthProperty, _splitView?.ActualPaneLength ?? GetTargetPaneLength());
        PaneOpened?.Invoke(this, e);
    }

    private void SplitView_OnPaneClosed(object? sender, EventArgs e)
    {
        SetCurrentValue(ActualPaneLengthProperty, _splitView?.ActualPaneLength ?? GetTargetPaneLength());
        PaneClosed?.Invoke(this, e);
    }

    /// <inheritdoc />
    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (!e.Handled && e.Key == Key.Escape && _topOverflowPopup?.IsOpen == true)
        {
            _topOverflowPopup.IsOpen = false;
            _topOverflowButton?.Focus();
            e.Handled = true;
            return;
        }

        if (!e.Handled && e.Key == Key.Escape && IsPaneInOverlayMode() && IsPaneOpen && IsLightDismissEnabled)
        {
            SetCurrentValue(IsPaneOpenProperty, false);
            e.Handled = true;
        }
    }


}
