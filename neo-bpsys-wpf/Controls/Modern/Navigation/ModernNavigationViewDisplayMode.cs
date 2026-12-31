#nullable enable

using System;
using neo_bpsys_wpf.Controls.Modern.Frame;

namespace neo_bpsys_wpf.Controls.Modern.Navigation;

/// <summary>Defines the requested pane presentation for <see cref="ModernNavigationView"/>.</summary>
public enum ModernNavigationViewPaneDisplayMode
{
    /// <summary>Choose Expanded, Compact, or Minimal from the control's own available width.</summary>
    Auto,
    /// <summary>Keep the left pane expanded and inline.</summary>
    Left,
    /// <summary>Show navigation items in a horizontal top row.</summary>
    Top,
    /// <summary>Keep the left pane at compact width while closed.</summary>
    LeftCompact,
    /// <summary>Show a closed pane as a light-dismiss overlay when opened.</summary>
    LeftMinimal
}

/// <summary>Describes the effective navigation pane display state.</summary>
public enum ModernNavigationViewDisplayMode
{
    /// <summary>The full left pane is shown.</summary>
    Expanded = 2,
    /// <summary>The pane is shown at compact width while closed.</summary>
    Compact = 1,
    /// <summary>The closed pane is hidden and opens as an overlay.</summary>
    Minimal = 0
}

/// <summary>Controls whether keyboard focus movement also selects and invokes a navigation item.</summary>
public enum ModernNavigationViewSelectionFollowsFocus
{
    /// <summary>Arrow-key focus movement leaves selection and navigation unchanged.</summary>
    Disabled,
    /// <summary>Arrow-key focus movement selects and invokes the focused navigation item.</summary>
    Enabled
}

/// <summary>Controls whether the Top navigation overflow button displays its localized label.</summary>
public enum ModernNavigationViewOverflowLabelMode
{
    /// <summary>Show the localized “More” label beside the overflow icon.</summary>
    MoreLabel,
    /// <summary>Show only the overflow icon.</summary>
    NoLabel
}

/// <summary>Provides old and new effective display modes.</summary>
public sealed class ModernNavigationViewDisplayModeChangedEventArgs : EventArgs
{
    /// <summary>Initializes a display mode change event.</summary>
    /// <param name="oldDisplayMode">The previous effective display mode.</param>
    /// <param name="displayMode">The new effective display mode.</param>
    public ModernNavigationViewDisplayModeChangedEventArgs(ModernNavigationViewDisplayMode oldDisplayMode, ModernNavigationViewDisplayMode displayMode)
    {
        OldDisplayMode = oldDisplayMode;
        DisplayMode = displayMode;
    }

    /// <summary>Gets the previous effective display mode.</summary>
    public ModernNavigationViewDisplayMode OldDisplayMode { get; }
    /// <summary>Gets the new effective display mode.</summary>
    public ModernNavigationViewDisplayMode DisplayMode { get; }
}

/// <summary>Provides cancellation for a navigation pane close request.</summary>
public sealed class ModernNavigationViewPaneClosingEventArgs : EventArgs
{
    /// <summary>Gets or sets whether the pane close request is cancelled.</summary>
    public bool Cancel { get; set; }
}

/// <summary>Provides the items involved in a navigation selection change.</summary>
public sealed class ModernNavigationViewSelectionChangedEventArgs : EventArgs
{
    /// <summary>Initializes a selection change event.</summary>
    /// <param name="previousEntry">The previously selected entry, if any.</param>
    /// <param name="selectedEntry">The newly selected entry, if any.</param>
    /// <param name="isSettingsSelected">Whether the new selection is Settings.</param>
    /// <param name="recommendedNavigationTransitionInfo">The transition recommended for the change.</param>
    public ModernNavigationViewSelectionChangedEventArgs(
        ModernNavigationEntry? previousEntry,
        ModernNavigationEntry? selectedEntry,
        bool isSettingsSelected,
        ModernNavigationTransitionInfo? recommendedNavigationTransitionInfo)
    {
        PreviousEntry = previousEntry;
        SelectedEntry = selectedEntry;
        IsSettingsSelected = isSettingsSelected;
        RecommendedNavigationTransitionInfo = recommendedNavigationTransitionInfo;
    }

    /// <summary>Gets the previously selected entry.</summary>
    public ModernNavigationEntry? PreviousEntry { get; }
    /// <summary>Gets the newly selected entry.</summary>
    public ModernNavigationEntry? SelectedEntry { get; }
    /// <summary>Gets the original selected item object.</summary>
    public object? SelectedItem => SelectedEntry?.SourceItem;
    /// <summary>Gets whether the selected item is the Settings item.</summary>
    public bool IsSettingsSelected { get; }
    /// <summary>Gets the realized visual navigation item, or null if no container exists.</summary>
    public object? SelectedItemContainer => SelectedEntry?.NavigationView?.ContainerFromMenuItem(SelectedEntry.SourceItem);
    /// <summary>Gets the recommended transition for the selection change, if one is available.</summary>
    public ModernNavigationTransitionInfo? RecommendedNavigationTransitionInfo { get; }
}

/// <summary>Provides the item and route information for an invoked navigation entry.</summary>
public sealed class ModernNavigationViewItemInvokedEventArgs : EventArgs
{
    /// <summary>Initializes invocation event data from the selected navigation entry.</summary>
    /// <param name="entry">The invoked navigation entry.</param>
    /// <param name="recommendedNavigationTransitionInfo">The suggested transition, if one is available.</param>
    /// <param name="isSettingsInvoked">Whether Settings was invoked.</param>
    public ModernNavigationViewItemInvokedEventArgs(
        ModernNavigationEntry entry,
        ModernNavigationTransitionInfo? recommendedNavigationTransitionInfo,
        bool isSettingsInvoked)
    {
        Entry = entry;
        InvokedItem = entry.DisplayContent;
        InvokedItemContainer = entry.NavigationView?.ContainerFromMenuItem(entry.SourceItem);
        IsFooter = entry.IsFooter;
        IsSettingsInvoked = isSettingsInvoked;
        TargetPageType = entry.TargetPageType;
        RecommendedNavigationTransitionInfo = recommendedNavigationTransitionInfo;
    }

    /// <summary>Gets the normalized entry that was invoked.</summary>
    public ModernNavigationEntry Entry { get; }
    /// <summary>Gets the invoked item's displayed content.</summary>
    public object? InvokedItem { get; }
    /// <summary>Gets the realized visual navigation item, or null if no container exists.</summary>
    public object? InvokedItemContainer { get; }
    /// <summary>Gets whether the item came from the footer collection.</summary>
    public bool IsFooter { get; }
    /// <summary>Gets whether the invoked item is the Settings item.</summary>
    public bool IsSettingsInvoked { get; }
    /// <summary>Gets the registered target page type, if the item has one.</summary>
    public Type? TargetPageType { get; }
    /// <summary>Gets the transition recommended for the current navigation action.</summary>
    public ModernNavigationTransitionInfo? RecommendedNavigationTransitionInfo { get; }
    /// <summary>Gets or sets whether an external route host handled this invocation.</summary>
    public bool Handled { get; set; }
    /// <summary>Gets or sets whether the handled invocation completed successfully.</summary>
    public bool NavigationSucceeded { get; set; }
}
