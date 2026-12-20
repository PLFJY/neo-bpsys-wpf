using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using SymbolRegular = Wpf.Ui.Controls.SymbolRegular;
using SymbolIcon = Wpf.Ui.Controls.SymbolIcon;
using Button = System.Windows.Controls.Button;

namespace neo_bpsys_wpf.Helix3D.Controls;

/// <summary>Edits one of the four shared shader color curves (master/red/green/blue).</summary>
internal sealed class ColorCurveEditor : UserControl
{
    private const double CanvasWidth = 240;
    private const double CanvasHeight = 156;
    private const double Pad = 6;
    private const double PlotWidth = CanvasWidth - Pad * 2;
    private const double PlotHeight = CanvasHeight - Pad * 2;

    private readonly ColorCurveConfig _curve;
    private readonly Canvas _plot;
    private readonly List<Button> _channelButtons = [];
    private readonly TextBlock _status;
    private int _channel;
    private int _selectedIndex = -1;
    private int _dragIndex = -1;
    private readonly Action? _changed;
    private readonly Action? _committed;

    public ColorCurveEditor(ColorCurveConfig curve, Action? changed = null, Action? committed = null)
    {
        _curve = curve;
        _changed = changed;
        _committed = committed;
        Normalize(_curve);
        SortChannel(_curve.Master);
        SortChannel(_curve.Red);
        SortChannel(_curve.Green);
        SortChannel(_curve.Blue);

        var root = new StackPanel();
        var top = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var channels = new StackPanel { Orientation = Orientation.Horizontal };
        var labels = new[] { "L", "R", "G", "B" };
        var names = new[] { "亮度（总曲线）", "红色通道", "绿色通道", "蓝色通道" };
        for (var i = 0; i < labels.Length; i++)
        {
            var index = i;
            var button = new Button
            {
                Content = labels[i], Width = 27, Height = 24, Padding = new Thickness(0),
                Margin = new Thickness(0, 0, 4, 0), FontSize = 11, FontWeight = FontWeights.SemiBold,
                BorderThickness = new Thickness(1.5), ToolTip = names[i]
            };
            AutomationProperties.SetName(button, names[i]);
            button.Click += (_, _) =>
            {
                _channel = index;
                _selectedIndex = -1;
                UpdateChannelButtons();
                Redraw();
            };
            _channelButtons.Add(button);
            channels.Children.Add(button);
        }
        top.Children.Add(channels);

        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        var pick = new Button
        {
            Content = new SymbolIcon { Symbol = SymbolRegular.Eyedropper24, FontSize = 14 },
            Width = 28, Height = 24, Padding = new Thickness(0), Margin = new Thickness(0, 0, 4, 0),
            ToolTip = "拾取颜色，并在红、绿、蓝通道上添加对应控制点"
        };
        AutomationProperties.SetName(pick, "拾取颜色");
        ShaderUiTheme.UseTheme(pick, Control.BackgroundProperty, "ControlFillColorSecondaryBrush", Color.FromRgb(46, 56, 72));
        ShaderUiTheme.UseTheme(pick, Control.ForegroundProperty, "TextFillColorPrimaryBrush", Color.FromRgb(238, 243, 250));
        ShaderUiTheme.UseTheme(pick, Control.BorderBrushProperty, "ControlStrokeColorDefaultBrush", Color.FromRgb(66, 80, 100));
        pick.Click += (_, _) => OpenColorPicker(pick);
        actions.Children.Add(pick);

        var reset = new Button
        {
            Content = new SymbolIcon { Symbol = SymbolRegular.ArrowReset24, FontSize = 14 },
            Width = 28, Height = 24, Padding = new Thickness(0), ToolTip = "重置当前通道的曲线"
        };
        AutomationProperties.SetName(reset, "重置当前通道的曲线");
        ShaderUiTheme.UseTheme(reset, Control.BackgroundProperty, "ControlFillColorSecondaryBrush", Color.FromRgb(46, 56, 72));
        ShaderUiTheme.UseTheme(reset, Control.ForegroundProperty, "TextFillColorPrimaryBrush", Color.FromRgb(238, 243, 250));
        ShaderUiTheme.UseTheme(reset, Control.BorderBrushProperty, "ControlStrokeColorDefaultBrush", Color.FromRgb(66, 80, 100));
        reset.Click += (_, _) => ResetChannel();
        actions.Children.Add(reset);
        Grid.SetColumn(actions, 1);
        top.Children.Add(actions);
        root.Children.Add(top);

        var host = new Border
        {
            CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1), Padding = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Center
        };
        ShaderUiTheme.UseTheme(host, Border.BackgroundProperty, "ControlFillColorDefaultBrush", Color.FromRgb(24, 30, 41));
        ShaderUiTheme.UseTheme(host, Border.BorderBrushProperty, "ControlStrokeColorDefaultBrush", Color.FromRgb(66, 80, 100));
        _plot = new Canvas
        {
            Width = CanvasWidth, Height = CanvasHeight, Background = Brushes.Transparent,
            Focusable = true, ClipToBounds = true
        };
        _plot.MouseLeftButtonDown += OnPlotMouseDown;
        _plot.MouseMove += OnPlotMouseMove;
        _plot.MouseLeftButtonUp += OnPlotMouseUp;
        _plot.MouseRightButtonDown += OnPlotRightButtonDown;
        _plot.LostMouseCapture += (_, _) => _dragIndex = -1;
        _plot.KeyDown += OnPlotKeyDown;
        host.Child = _plot;
        root.Children.Add(host);

        _status = new TextBlock { FontSize = 10.5, Margin = new Thickness(1, 7, 0, 0), TextWrapping = TextWrapping.Wrap, LineHeight = 15 };
        ShaderUiTheme.ThemeText(_status, secondary: true);
        _status.Text = "点击空白处添加控制点，拖动调整；右键或 Delete 删除选中点。";
        root.Children.Add(_status);
        Content = root;
        UpdateChannelButtons();
        Redraw();
    }

    private List<CurvePoint> Points => _channel switch
    {
        1 => _curve.Red,
        2 => _curve.Green,
        3 => _curve.Blue,
        _ => _curve.Master
    };

    private static void Normalize(ColorCurveConfig curve)
    {
        curve.Master ??= DefaultPoints();
        curve.Red ??= DefaultPoints();
        curve.Green ??= DefaultPoints();
        curve.Blue ??= DefaultPoints();
    }

    private static List<CurvePoint> DefaultPoints() =>
        [new() { X = 0, Y = 0 }, new() { X = 0.5f, Y = 0.5f }, new() { X = 1, Y = 1 }];

    private static void SortChannel(List<CurvePoint> points) => points.Sort((a, b) => a.X.CompareTo(b.X));

    private static float EvalChannel(List<CurvePoint> points, float x)
    {
        if (points.Count == 0) return x;
        if (x <= points[0].X) return points[0].Y;
        if (x >= points[^1].X) return points[^1].Y;
        for (var i = 0; i < points.Count - 1; i++)
        {
            if (x > points[i + 1].X) continue;
            var span = MathF.Max(0.00001f, points[i + 1].X - points[i].X);
            var u = (x - points[i].X) / span;
            return points[i].Y + (points[i + 1].Y - points[i].Y) * (u * u * (3 - 2 * u));
        }
        return points[^1].Y;
    }

    private static double Px(float x) => Pad + x * PlotWidth;

    private static double Py(float y) => Pad + (1 - y) * PlotHeight;

    private static (float X, float Y) ToCurve(Point point)
    {
        var x = (float)Math.Clamp((point.X - Pad) / PlotWidth, 0, 1);
        var y = (float)Math.Clamp(1 - (point.Y - Pad) / PlotHeight, 0, 1);
        return (x, y);
    }

    private static Color ChannelColor(int channel) => channel switch
    {
        1 => Color.FromRgb(255, 107, 107),
        2 => Color.FromRgb(107, 232, 150),
        3 => Color.FromRgb(107, 156, 255),
        _ => Color.FromRgb(232, 238, 248)
    };

    private void UpdateChannelButtons()
    {
        for (var i = 0; i < _channelButtons.Count; i++)
        {
            var background = ChannelColor(i);
            var foreground = i == 0 ? Color.FromRgb(20, 24, 32) : Colors.White;
            var active = i == _channel;
            var button = _channelButtons[i];
            button.Background = new SolidColorBrush(background);
            button.Foreground = new SolidColorBrush(foreground);
            button.BorderBrush = new SolidColorBrush(active ? Colors.White : Color.FromArgb(120, 255, 255, 255));
            button.Opacity = active ? 1 : 0.62;
        }
    }

    private void OpenColorPicker(Button anchor)
    {
        var picked = (ColorValue?)null;
        var popup = new ColorPickerPopup(new ColorValue(1, 1, 1, 1), color => picked = color)
        {
            PlacementTarget = anchor,
            Placement = PlacementMode.Bottom
        };
        popup.Closed += (_, _) =>
        {
            if (picked is not { } color) return;
            AddChannelAnchor(_curve.Red, color.R);
            AddChannelAnchor(_curve.Green, color.G);
            AddChannelAnchor(_curve.Blue, color.B);
            _status.Text = "已把拾取的颜色设为红、绿、蓝通道的控制点，拖动即可调整。";
            Redraw();
            _changed?.Invoke();
            _committed?.Invoke();
        };
        popup.IsOpen = true;
    }

    private static void AddChannelAnchor(List<CurvePoint> points, float value)
    {
        value = Math.Clamp(value, 0f, 1f);
        var existing = points.FirstOrDefault(p => MathF.Abs(p.X - value) < 0.004f);
        if (existing is null)
        {
            points.Add(new CurvePoint { X = value, Y = value });
            SortChannel(points);
        }
    }

    private void Redraw()
    {
        _plot.Children.Clear();
        var points = Points;
        var accent = ChannelColor(_channel);
        var accentBrush = new SolidColorBrush(accent);
        var gridBrush = (Application.Current?.TryFindResource("ControlStrokeColorDefaultBrush") as Brush)
                        ?? new SolidColorBrush(Color.FromArgb(90, 160, 180, 205));
        var gridPen = new SolidColorBrush(Color.FromArgb(70, 160, 180, 205));

        for (var i = 1; i <= 3; i++)
        {
            var gx = Pad + PlotWidth * i / 4.0;
            var gy = Pad + PlotHeight * i / 4.0;
            _plot.Children.Add(new Line { X1 = gx, Y1 = Pad, X2 = gx, Y2 = Pad + PlotHeight, Stroke = gridPen, StrokeThickness = 1 });
            _plot.Children.Add(new Line { X1 = Pad, Y1 = gy, X2 = Pad + PlotWidth, Y2 = gy, Stroke = gridPen, StrokeThickness = 1 });
        }
        _plot.Children.Add(new Line
        {
            X1 = Pad, Y1 = Pad + PlotHeight, X2 = Pad + PlotWidth, Y2 = Pad,
            Stroke = gridBrush, StrokeThickness = 1, StrokeDashArray = new DoubleCollection { 3, 3 }, Opacity = 0.55
        });

        var polyline = new Polyline { Stroke = accentBrush, StrokeThickness = 2, StrokeLineJoin = PenLineJoin.Round };
        for (var i = 0; i <= 56; i++)
        {
            var x = i / 56f;
            polyline.Points.Add(new Point(Px(x), Py(EvalChannel(points, x))));
        }
        _plot.Children.Add(polyline);

        for (var i = 0; i < points.Count; i++)
        {
            var selected = i == _selectedIndex;
            var size = selected ? 11 : 9;
            var dot = new Ellipse
            {
                Width = size, Height = size,
                Fill = accentBrush,
                Stroke = selected ? Brushes.White : new SolidColorBrush(Color.FromRgb(24, 30, 41)),
                StrokeThickness = selected ? 2 : 1.5
            };
            Canvas.SetLeft(dot, Px(points[i].X) - size / 2);
            Canvas.SetTop(dot, Py(points[i].Y) - size / 2);
            _plot.Children.Add(dot);
        }
    }

    private static int FindPointAt(List<CurvePoint> points, Point position)
    {
        for (var i = 0; i < points.Count; i++)
        {
            var dx = Px(points[i].X) - position.X;
            var dy = Py(points[i].Y) - position.Y;
            if (dx * dx + dy * dy <= 9 * 9) return i;
        }
        return -1;
    }

    private void OnPlotMouseDown(object sender, MouseButtonEventArgs e)
    {
        _plot.Focus();
        var position = e.GetPosition(_plot);
        var points = Points;
        var hit = FindPointAt(points, position);
        if (hit >= 0)
        {
            _selectedIndex = hit;
            _dragIndex = hit;
            _plot.CaptureMouse();
            Redraw();
            e.Handled = true;
            return;
        }
        var (x, y) = ToCurve(position);
        var inserted = new CurvePoint { X = x, Y = y };
        points.Add(inserted);
        SortChannel(points);
        _selectedIndex = points.IndexOf(inserted);
        _dragIndex = _selectedIndex;
        _plot.CaptureMouse();
        _status.Text = "点击空白处添加控制点，拖动调整；右键或 Delete 删除选中点。";
        Redraw();
        _changed?.Invoke();
        e.Handled = true;
    }

    private void OnPlotMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragIndex < 0 || e.LeftButton != MouseButtonState.Pressed) return;
        var points = Points;
        if (_dragIndex >= points.Count) { _dragIndex = -1; return; }
        var (x, y) = ToCurve(e.GetPosition(_plot));
        var point = points[_dragIndex];
        var minX = _dragIndex > 0 ? points[_dragIndex - 1].X : 0f;
        var maxX = _dragIndex < points.Count - 1 ? points[_dragIndex + 1].X : 1f;
        point.X = Math.Clamp(x, minX, maxX);
        point.Y = y;
        Redraw();
        _changed?.Invoke();
        e.Handled = true;
    }

    private void OnPlotMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragIndex < 0) return;
        _dragIndex = -1;
        _plot.ReleaseMouseCapture();
        _committed?.Invoke();
        e.Handled = true;
    }

    private void OnPlotRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        var hit = FindPointAt(Points, e.GetPosition(_plot));
        if (hit < 0) return;
        _selectedIndex = hit;
        RemoveSelectedPoint();
        e.Handled = true;
    }

    private void OnPlotKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Delete or Key.Back) || _selectedIndex < 0) return;
        RemoveSelectedPoint();
        e.Handled = true;
    }

    private void RemoveSelectedPoint()
    {
        var points = Points;
        if (points.Count <= 2)
        {
            _status.Text = "每个通道至少保留两个控制点。";
            return;
        }
        if (_selectedIndex >= 0 && _selectedIndex < points.Count) points.RemoveAt(_selectedIndex);
        if (_selectedIndex >= points.Count) _selectedIndex = points.Count - 1;
        Redraw();
        _changed?.Invoke();
    }

    private void ResetChannel()
    {
        var fresh = DefaultPoints();
        switch (_channel)
        {
            case 1: _curve.Red = fresh; break;
            case 2: _curve.Green = fresh; break;
            case 3: _curve.Blue = fresh; break;
            default: _curve.Master = fresh; break;
        }
        _selectedIndex = -1;
        _status.Text = "已重置当前通道的曲线。";
        Redraw();
        _changed?.Invoke();
        _committed?.Invoke();
    }
}
