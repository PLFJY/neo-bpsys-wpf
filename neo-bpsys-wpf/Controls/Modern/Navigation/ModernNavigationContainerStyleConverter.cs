#nullable enable

using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;

namespace neo_bpsys_wpf.Controls.Modern.Navigation;

/// <summary>为侧栏导航按钮解析所属导航视图配置的容器样式。</summary>
public sealed class ModernNavigationContainerStyleConverter : IValueConverter
{
    /// <inheritdoc />
    public object? Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not DependencyObject container)
            return DependencyProperty.UnsetValue;

        var item = (container as FrameworkElement)?.DataContext;
        if (item is ModernNavigationEntry { NavigationView: { } owner })
        {
            var styleKey = parameter is string { } styleSlot && styleSlot.Equals("PaneToggle", StringComparison.Ordinal)
                ? "ModernPaneToggleButtonStyle"
                : parameter is "Top" ? "ModernNavigationTopItemButtonStyle" : "ModernNavigationItemButtonStyle";
            return owner.GetNavigationItemContainerStyle(item, container, parameter)
                ?? owner.TryFindResource(styleKey)
                ?? DependencyProperty.UnsetValue;
        }

        var visited = new HashSet<DependencyObject>();
        DependencyObject? current = container;
        while (current is not null && visited.Add(current))
        {
            if (current is ModernNavigationView navigationView)
            {
                var styleKey = parameter is string { } slot && slot.Equals("PaneToggle", StringComparison.Ordinal)
                    ? "ModernPaneToggleButtonStyle"
                    : "ModernNavigationItemButtonStyle";
                return navigationView.GetNavigationItemContainerStyle(item!, container, parameter)
                    ?? navigationView.TryFindResource(styleKey)
                    ?? DependencyProperty.UnsetValue;
            }

            current = VisualTreeHelper.GetParent(current)
                ?? LogicalTreeHelper.GetParent(current)
                ?? (current as FrameworkElement)?.TemplatedParent;
        }

        return DependencyProperty.UnsetValue;
    }

    /// <inheritdoc />
    /// <exception cref="NotSupportedException">容器样式是单向呈现值，不能回写到多个源属性。</exception>
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException("Navigation container styles are one-way values.");
}
