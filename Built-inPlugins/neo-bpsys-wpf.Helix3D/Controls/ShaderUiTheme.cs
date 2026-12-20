using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace neo_bpsys_wpf.Helix3D.Controls;

/// <summary>Shared theme and color helpers for the shader graph editor controls.</summary>
internal static class ShaderUiTheme
{
    public static void UseTheme(FrameworkElement element, DependencyProperty property, string key, Color fallback)
    {
        try
        {
            if (Application.Current?.TryFindResource(key) is Brush) element.SetResourceReference(property, key);
            else element.SetValue(property, new SolidColorBrush(fallback));
        }
        catch (InvalidOperationException)
        {
            element.SetValue(property, new SolidColorBrush(fallback));
        }
    }

    public static void ThemeText(TextBlock text, bool secondary = false, bool selected = false) =>
        UseTheme(text, TextBlock.ForegroundProperty,
            selected ? "TextOnAccentFillColorPrimaryBrush" : secondary ? "TextFillColorSecondaryBrush" : "TextFillColorPrimaryBrush",
            selected ? Color.FromRgb(255, 255, 255) : secondary ? Color.FromRgb(156, 166, 184) : Color.FromRgb(238, 243, 250));

    public static void ThemeInput(TextBox box)
    {
        UseTheme(box, Control.BackgroundProperty, "ControlFillColorDefaultBrush", Color.FromRgb(32, 39, 51));
        UseTheme(box, Control.ForegroundProperty, "TextFillColorPrimaryBrush", Color.FromRgb(238, 243, 250));
        UseTheme(box, Control.BorderBrushProperty, "ControlStrokeColorDefaultBrush", Color.FromRgb(66, 80, 100));
        UseTheme(box, TextBox.CaretBrushProperty, "TextFillColorPrimaryBrush", Color.FromRgb(238, 243, 250));
        box.BorderThickness = new Thickness(1);
        box.Padding = new Thickness(4, 1, 4, 1);
        box.FontSize = 11;
    }

    public static Color ToMediaColor(ColorValue value) =>
        Color.FromArgb(ToByte(value.A), ToByte(value.R), ToByte(value.G), ToByte(value.B));

    public static string ToHex(ColorValue value) => $"#{ToByte(value.R):X2}{ToByte(value.G):X2}{ToByte(value.B):X2}";

    public static bool TryParseHex(string? text, out ColorValue color)
    {
        color = ColorValue.White;
        var hex = text?.Trim().TrimStart('#') ?? "";
        if (hex.Length != 6 || !uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value)) return false;
        color = new ColorValue(((value >> 16) & 0xFF) / 255f, ((value >> 8) & 0xFF) / 255f, (value & 0xFF) / 255f, 1f);
        return true;
    }

    private static byte ToByte(float f) => (byte)Math.Clamp((int)MathF.Round(f * 255f), 0, 255);
}
