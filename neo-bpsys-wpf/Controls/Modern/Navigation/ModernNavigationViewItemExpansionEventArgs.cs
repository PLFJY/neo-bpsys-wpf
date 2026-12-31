#nullable enable

using System;

namespace neo_bpsys_wpf.Controls.Modern.Navigation;

/// <summary>Provides the navigation item that is expanding.</summary>
public sealed class ModernNavigationViewItemExpandingEventArgs : EventArgs
{
    /// <summary>Initializes expanding event data for a navigation entry.</summary>
    /// <param name="entry">The entry whose child items are opening.</param>
    public ModernNavigationViewItemExpandingEventArgs(ModernNavigationEntry entry) => Entry = entry;

    /// <summary>Gets the normalized entry whose child items are opening.</summary>
    public ModernNavigationEntry Entry { get; }

    /// <summary>Gets the original source item represented by the expanding entry.</summary>
    public object SourceItem => Entry.SourceItem;
    /// <summary>Gets the original item being expanded; mirrors WinUI's <c>ExpandingItem</c> property.</summary>
    public object ExpandingItem => Entry.SourceItem;

    /// <summary>Gets the realized navigation item, or null when no visual container exists.</summary>
    public object? ExpandingItemContainer => Entry.NavigationView?.ContainerFromMenuItem(Entry.SourceItem);
}

/// <summary>Provides the navigation item that has collapsed.</summary>
public sealed class ModernNavigationViewItemCollapsedEventArgs : EventArgs
{
    /// <summary>Initializes collapsed event data for a navigation entry.</summary>
    /// <param name="entry">The entry whose child items closed.</param>
    public ModernNavigationViewItemCollapsedEventArgs(ModernNavigationEntry entry) => Entry = entry;

    /// <summary>Gets the normalized entry whose child items closed.</summary>
    public ModernNavigationEntry Entry { get; }

    /// <summary>Gets the original source item represented by the collapsed entry.</summary>
    public object CollapsedItem => Entry.SourceItem;

    /// <summary>Gets the realized navigation item, or null when no visual container exists.</summary>
    public object? CollapsedItemContainer => Entry.NavigationView?.ContainerFromMenuItem(Entry.SourceItem);
}
