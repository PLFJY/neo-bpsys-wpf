#nullable enable

namespace neo_bpsys_wpf.Controls.Modern.Frame;

/// <summary>Controls whether a page type's content instance is retained by <see cref="ModernFrame"/>.</summary>
public enum ModernNavigationCacheMode
{
    /// <summary>Create a new page instance for each type navigation, subject to the frame's navigation journal.</summary>
    Disabled,

    /// <summary>Keep the page instance in the unbounded required cache.</summary>
    Required,

    /// <summary>Keep the page instance in the bounded least-recently-used cache.</summary>
    Enabled
}
