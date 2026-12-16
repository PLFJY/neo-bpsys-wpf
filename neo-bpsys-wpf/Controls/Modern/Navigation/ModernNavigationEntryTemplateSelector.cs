#nullable enable

using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace neo_bpsys_wpf.Controls.Modern.Navigation;

/// <summary>为递归导航项子集合重用根菜单项数据模板。</summary>
public sealed class ModernNavigationEntryTemplateSelector : DataTemplateSelector
{
    /// <summary>Gets or sets the template used when the owning view is outside the popup's visual tree.</summary>
    public DataTemplate? FallbackTemplate { get; set; }

    /// <summary>Gets or sets the template used to display a nonselectable navigation group header.</summary>
    public DataTemplate? HeaderTemplate { get; set; }

    /// <summary>Gets or sets the template used to display a navigation separator.</summary>
    public DataTemplate? SeparatorTemplate { get; set; }

    /// <inheritdoc />
    public override DataTemplate? SelectTemplate(object item, DependencyObject container)
    {
        if (item is ModernNavigationEntry entry)
        {
            if (entry.IsHeader && HeaderTemplate is not null)
                return HeaderTemplate;
            if (entry.IsSeparator && SeparatorTemplate is not null)
                return SeparatorTemplate;

            if (entry.NavigationView is { } owner)
            {
                if (entry.IsHeader)
                    return owner.TryFindResource("ModernNavigationHeaderTemplate") as DataTemplate ?? HeaderTemplate;
                if (entry.IsSeparator)
                    return owner.TryFindResource("ModernNavigationSeparatorTemplate") as DataTemplate ?? SeparatorTemplate;
                return FallbackTemplate ?? owner.GetMenuEntryTemplate();
            }
        }

        var visited = new HashSet<DependencyObject>();
        DependencyObject? current = container;
        while (current is not null && visited.Add(current))
        {
            if (current is ModernNavigationView navigationView)
            {
                if (item is ModernNavigationEntry navigationEntry)
                {
                    if (navigationEntry.IsHeader)
                        return HeaderTemplate ?? navigationView.TryFindResource("ModernNavigationHeaderTemplate") as DataTemplate;
                    if (navigationEntry.IsSeparator)
                        return SeparatorTemplate ?? navigationView.TryFindResource("ModernNavigationSeparatorTemplate") as DataTemplate;
                }

                return FallbackTemplate ?? navigationView.GetMenuEntryTemplate();
            }

            current = VisualTreeHelper.GetParent(current)
                ?? LogicalTreeHelper.GetParent(current)
                ?? (current as FrameworkElement)?.TemplatedParent;
        }

        return FallbackTemplate ?? base.SelectTemplate(item, container);
    }
}
