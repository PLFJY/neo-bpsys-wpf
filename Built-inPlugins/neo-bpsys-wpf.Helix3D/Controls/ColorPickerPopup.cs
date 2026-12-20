using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using ColorPicker;
using ColorPicker.Models;

namespace neo_bpsys_wpf.Helix3D.Controls;

/// <summary>Hosts the application's built-in color picker in a drop-down next to a color preview.</summary>
internal sealed class ColorPickerPopup : Popup
{
    private static ColorPickerPopup? _open;
    private Window? _owner;
    private readonly Action? _closed;

    /// <summary>Creates a picker initialized from an existing color.</summary>
    public ColorPickerPopup(ColorValue initial, Action<ColorValue> changed, Action? closed = null)
    {
        _closed = closed;
        // Keep the popup open while the user adjusts the color. StaysOpen=false lets
        // the picker's internal mouse capture dismiss the popup as soon as a color is
        // chosen; outside clicks and Escape are handled explicitly below instead.
        StaysOpen = true;
        AllowsTransparency = true;
        Placement = PlacementMode.Bottom;
        VerticalOffset = 4;
        Opened += (_, _) =>
        {
            if (_open is not null && !ReferenceEquals(_open, this))
            {
                // Closing the previous picker commits a pending color selection
                // (the curve eyedropper relies on Closed), then this one takes over.
                _open.IsOpen = false;
            }
            _open = this;
            AttachOwner();
        };
        Closed += (_, _) =>
        {
            if (ReferenceEquals(_open, this)) _open = null;
            DetachOwner();
            _closed?.Invoke();
        };
        var picker = new StandardColorPicker
        {
            Width = 460,
            Height = 520,
            ShowAlpha = false,
            SelectedColor = ToMediaColor(initial)
        };
        // Prefer the host application's themed picker style (it follows the active
        // application theme and is the same style used elsewhere in the app).
        if (Application.Current?.TryFindResource("DefaultColorPickerStyle") is Style hostStyle)
        {
            picker.Style = hostStyle;
        }
        else
        {
            var styleResources = new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/ColorPicker;component/Styles/DefaultColorPickerStyle.xaml",
                    UriKind.RelativeOrAbsolute)
            };
            if (styleResources["DefaultColorPickerStyle"] is Style fallbackStyle) picker.Style = fallbackStyle;
        }
        picker.ColorChanged += (_, _) =>
        {
            var c = picker.SelectedColor;
            changed(new ColorValue(c.R / 255f, c.G / 255f, c.B / 255f, c.A / 255f));
        };
        var border = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(6),
            Child = picker
        };
        ApplyThemeBrush(border, Border.BackgroundProperty, "ApplicationBackgroundBrush", Color.FromRgb(32, 33, 36));
        ApplyThemeBrush(border, Border.BorderBrushProperty, "ControlStrokeColorDefaultBrush", Color.FromRgb(70, 72, 78));
        Child = border;
    }

    private static void ApplyThemeBrush(FrameworkElement target, DependencyProperty property, string resourceKey, Color fallback)
    {
        if (Application.Current is { } app && app.TryFindResource(resourceKey) is Brush)
            target.SetResourceReference(property, resourceKey);
        else
            target.SetValue(property, new SolidColorBrush(fallback));
    }

    private void AttachOwner()
    {
        var owner = Window.GetWindow(PlacementTarget);
        if (ReferenceEquals(owner, _owner)) return;
        DetachOwner();
        _owner = owner;
        if (_owner is not null)
        {
            _owner.PreviewMouseDown += OnOwnerPreviewMouseDown;
            _owner.PreviewKeyDown += OnOwnerPreviewKeyDown;
            _owner.Closed += OnOwnerClosed;
        }
    }

    private void DetachOwner()
    {
        if (_owner is null) return;
        _owner.PreviewMouseDown -= OnOwnerPreviewMouseDown;
        _owner.PreviewKeyDown -= OnOwnerPreviewKeyDown;
        _owner.Closed -= OnOwnerClosed;
        _owner = null;
    }

    private void OnOwnerClosed(object? sender, EventArgs e)
    {
        if (IsOpen) IsOpen = false;
    }

    private void OnOwnerPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && IsOpen)
        {
            IsOpen = false;
            e.Handled = true;
        }
    }

    private void OnOwnerPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        // A click in the owning window is outside the popup (the popup lives in its
        // own HwndSource), so the next interaction with the graph, sidebar or another
        // color swatch commits and dismisses this picker.
        if (IsOpen) IsOpen = false;
    }

    private static Color ToMediaColor(ColorValue c) => Color.FromArgb(ToByte(c.A), ToByte(c.R), ToByte(c.G), ToByte(c.B));

    private static byte ToByte(float f) => (byte)Math.Clamp((int)MathF.Round(f * 255f), 0, 255);
}
