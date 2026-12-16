#nullable enable

using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Shapes;
using Wpf.Ui.Controls;

namespace neo_bpsys_wpf.Controls.Modern.Navigation;

/// <summary>
/// 将导航项图标转换为 <see cref="FrameworkElement"/> 的值转换器。
/// </summary>
public sealed class ModernNavigationIconConverter : IValueConverter
{
    /// <inheritdoc />
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        return CreateIcon(value);
    }

    /// <inheritdoc />
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;

    /// <summary>
    /// 根据图标对象创建对应的 <see cref="FrameworkElement"/>。
    /// </summary>
    /// <param name="icon">图标对象，可以是 <see cref="SymbolRegular"/>、<see cref="SymbolIcon"/>、<see cref="IconElement"/> 或 <see cref="FrameworkElement"/>。</param>
    /// <returns>创建的图标元素。</returns>
    public static FrameworkElement? CreateIcon(object? icon)
    {
        switch (icon)
        {
            case null:
                return null;
            case SymbolRegular symbol:
                return CreateSymbolIcon(symbol);
            case SymbolIcon symbolIcon:
                return CreateSymbolIcon(symbolIcon.Symbol, symbolIcon.FontSize, symbolIcon.Filled);
            case IconElement iconElement:
                return TryCloneIconElement(iconElement) ?? new Rectangle { Width = 16, Height = 16, Fill = new VisualBrush(iconElement) { Stretch = Stretch.Uniform } };
            case FrameworkElement frameworkElement:
                // Icons are decorative. A VisualBrush preserves arbitrary WPF icon content without
                // assigning the same UIElement to both a measurement probe and a visible container.
                return new Rectangle { Width = 16, Height = 16, Fill = new VisualBrush(frameworkElement) { Stretch = Stretch.Uniform } };
            default:
                throw new ArgumentException($"Unsupported navigation icon type '{icon.GetType().FullName}'.", nameof(icon));
        }
    }

    private static FrameworkElement? TryCloneIconElement(IconElement iconElement)
    {
        if (iconElement is SymbolIcon symbolIcon)
        {
            return CreateSymbolIcon(symbolIcon.Symbol, symbolIcon.FontSize, symbolIcon.Filled);
        }

        return null;
    }

    private static SymbolIcon CreateSymbolIcon(
        SymbolRegular symbol,
        double fontSize = 16D,
        bool filled = false)
    {
        var icon = new SymbolIcon(symbol, fontSize <= 0 ? 16D : fontSize, filled)
        {
            Width = 16,
            Height = 16,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        return icon;
    }

}
