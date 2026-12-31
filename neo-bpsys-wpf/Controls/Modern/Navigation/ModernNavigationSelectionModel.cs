#nullable enable

namespace neo_bpsys_wpf.Controls.Modern.Navigation;

/// <summary>Owns single-selection state and ancestor selection for a NavigationView entry tree.</summary>
internal sealed class ModernNavigationSelectionModel
{
    /// <summary>Gets the currently selected entry.</summary>
    public ModernNavigationEntry? SelectedEntry { get; private set; }

    /// <summary>Applies a selection and synchronizes the selected and selected-ancestor states.</summary>
    /// <param name="entry">The entry to select, or <see langword="null"/> to clear selection.</param>
    /// <param name="entries">All entries owned by the navigation view.</param>
    public void Select(ModernNavigationEntry? entry, IEnumerable<ModernNavigationEntry> entries)
    {
        SelectedEntry = entry;
        var allEntries = entries.ToArray();
        foreach (var candidate in allEntries)
        {
            candidate.IsSelected = ReferenceEquals(candidate, entry);
            candidate.IsChildSelected = IsAncestorOf(candidate, entry);
        }

    }

    private static bool IsAncestorOf(ModernNavigationEntry candidate, ModernNavigationEntry? entry)
    {
        for (var parent = entry?.Parent; parent is not null; parent = parent.Parent)
        {
            if (ReferenceEquals(parent, candidate))
                return true;
        }

        return false;
    }
}
