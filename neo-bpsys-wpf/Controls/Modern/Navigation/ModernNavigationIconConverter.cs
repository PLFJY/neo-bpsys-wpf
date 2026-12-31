#nullable enable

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
                return CreateBoundSymbolIcon(symbolIcon);
            case ImageIcon imageIcon:
                var image = new ImageIcon { Width = 16, Height = 16 };
                image.SetBinding(ImageIcon.SourceProperty, new Binding(nameof(ImageIcon.Source)) { Source = imageIcon, Mode = BindingMode.OneWay });
                return image;
            case FontIcon fontIcon:
                var font = new FontIcon { Width = 16, Height = 16 };
                foreach (var (property, name) in new[] { (FontIcon.GlyphProperty, nameof(FontIcon.Glyph)), (FontIcon.FontFamilyProperty, nameof(FontIcon.FontFamily)), (FontIcon.FontSizeProperty, nameof(FontIcon.FontSize)), (FontIcon.FontWeightProperty, nameof(FontIcon.FontWeight)), (FontIcon.FontStyleProperty, nameof(FontIcon.FontStyle)) })
                    font.SetBinding(property, new Binding(name) { Source = fontIcon, Mode = BindingMode.OneWay });
                return font;
            case IconElement iconElement:
                return CreateVisualIcon(iconElement);
            case FrameworkElement frameworkElement:
                // Icons are decorative. A VisualBrush preserves arbitrary WPF icon content without
                // assigning the same UIElement to both a measurement probe and a visible container.
                return CreateVisualIcon(frameworkElement);
            default:
                throw new ArgumentException($"Unsupported navigation icon type '{icon.GetType().FullName}'.", nameof(icon));
        }
    }

    private static FrameworkElement CreateVisualIcon(FrameworkElement source)
    {
        // AutoLayoutContent supplies layout for an unparented decorative visual.
        // The brush observes the source without transferring visual ownership.
        return new Rectangle
        {
            Width = 16, Height = 16,
            Fill = new VisualBrush(source) { Stretch = Stretch.Uniform, AutoLayoutContent = true }
        };
    }

    private static SymbolIcon CreateBoundSymbolIcon(SymbolIcon source)
    {
        var icon = CreateSymbolIcon(source.Symbol, source.FontSize, source.Filled);
        icon.SetBinding(SymbolIcon.SymbolProperty, new Binding(nameof(SymbolIcon.Symbol)) { Source = source, Mode = BindingMode.OneWay });
        icon.SetBinding(SymbolIcon.FilledProperty, new Binding(nameof(SymbolIcon.Filled)) { Source = source, Mode = BindingMode.OneWay });
        icon.SetBinding(FontIcon.FontSizeProperty, new Binding(nameof(SymbolIcon.FontSize)) { Source = source, Mode = BindingMode.OneWay });
        return icon;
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
