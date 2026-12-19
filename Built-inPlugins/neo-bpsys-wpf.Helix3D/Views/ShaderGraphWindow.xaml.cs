using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Path = System.Windows.Shapes.Path;

namespace neo_bpsys_wpf.Helix3D.Views;

/// <summary>Edits the procedural material graph stored in a shader.</summary>
public partial class ShaderGraphWindow : Window
{
    private readonly ShaderConfig _shader;
    private readonly List<ShaderNode> _nodes;
    private readonly List<ShaderLink> _links;
    private readonly Dictionary<string, Border> _nodeBorders = new();
    private readonly List<Path> _edgePaths = new();
    private readonly Dictionary<string, ShaderNode> _byId = new();
    private readonly Dictionary<string, FrameworkElement> _outputAnchors = new();
    private readonly Dictionary<(string Node, string Port), FrameworkElement> _inputAnchors = new();
    private readonly Dictionary<string, Point> _outputOffsets = new();
    private readonly Dictionary<(string Node, string Port), Point> _inputOffsets = new();
    private readonly Dictionary<(string Node, string Port), TextBox> _defaultEditors = new();
    private Canvas? _edgeCanvas;
    private Path? _linkPreview;
    private ShaderNode? _selected;
    private ShaderNode? _pendingSource;
    private ShaderNode? _dragLinkFrom;
    private bool _dragLinkMoved;
    private Point _dragLinkStart;
    private ShaderNode? _dragNode;
    private Point _dragStart;
    private Point _dragOrigin;
    private int _spawnIndex;
    private Point _panStart;
    private bool _panning;
    private double _zoom = 1;
    private readonly SceneConfig _scene;
    private readonly bool _isRenderer;

    private sealed record PortSpec(string Id, string Label);
    private sealed record InputPortRef(ShaderNode Node, string Port);

    /// <summary>Creates a graph editor for a copy of the shader's nodes.</summary>
    /// <param name="shader">Shader whose graph is edited.</param>
    public ShaderGraphWindow(ShaderConfig shader, SceneConfig? scene = null)
    {
        _shader = shader;
        _scene = scene ?? new SceneConfig();
        _isRenderer = _scene.Renderers.Any(r => r.Id == shader.Id);
        _nodes = shader.Nodes.Select(n => new ShaderNode
        {
            Id = n.Id, Type = n.Type, X = n.X, Y = n.Y, Value = n.Value,
            Color = new ColorValue(n.Color.R, n.Color.G, n.Color.B, n.Color.A),
            Color2 = new ColorValue(n.Color2.R, n.Color2.G, n.Color2.B, n.Color2.A),
            InputValues = new Dictionary<string, float>(n.InputValues, StringComparer.OrdinalIgnoreCase),
            InputColors = new Dictionary<string, ColorValue>(n.InputColors, StringComparer.OrdinalIgnoreCase)
        }).ToList();
        _links = shader.Links.Select(l => new ShaderLink { FromNode = l.FromNode, ToNode = l.ToNode, ToPort = l.ToPort }).ToList();
        foreach (var node in _nodes)
        {
            node.X = Math.Clamp(node.X, 0, 980);
            node.Y = Math.Clamp(node.Y, 0, 700);
        }
        if (_nodes.Count == 0) _nodes.Add(new ShaderNode { Type = ShaderNodeType.Output, X = 550, Y = 120 });
        _spawnIndex = _nodes.Count;
        InitializeComponent();
        GraphCanvas.MouseMove += OnLinkMouseMove;
        GraphCanvas.MouseLeftButtonUp += OnLinkMouseUp;
        GraphScroll.PreviewMouseDown += OnGraphPanStart;
        GraphScroll.PreviewMouseMove += OnGraphPanMove;
        GraphScroll.PreviewMouseUp += OnGraphPanEnd;
        GraphScroll.PreviewMouseWheel += OnGraphWheel;
        PreviewKeyDown += OnGraphKeyDown;
        Loaded += (_, _) =>
        {
            _selected = _nodes.FirstOrDefault(n => n.Type == ShaderNodeType.Output) ?? _nodes[0];
            RenderGraph();
        };
    }

    private void OnGraphPanStart(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Middle) return;
        _panning = true;
        _panStart = e.GetPosition(GraphScroll);
        GraphScroll.CaptureMouse();
        e.Handled = true;
    }

    private void OnGraphPanMove(object sender, MouseEventArgs e)
    {
        if (!_panning || e.MiddleButton != MouseButtonState.Pressed) return;
        var p = e.GetPosition(GraphScroll);
        GraphScroll.ScrollToHorizontalOffset(GraphScroll.HorizontalOffset - (p.X - _panStart.X));
        GraphScroll.ScrollToVerticalOffset(GraphScroll.VerticalOffset - (p.Y - _panStart.Y));
        _panStart = p;
        e.Handled = true;
    }

    private void OnGraphPanEnd(object sender, MouseButtonEventArgs e)
    {
        if (!_panning || e.ChangedButton != MouseButton.Middle) return;
        _panning = false;
        GraphScroll.ReleaseMouseCapture();
        e.Handled = true;
    }

    private void OnGraphWheel(object sender, MouseWheelEventArgs e)
    {
        var anchor = e.GetPosition(GraphCanvas);
        var viewport = e.GetPosition(GraphScroll);
        var next = Math.Clamp(_zoom * (e.Delta > 0 ? 1.1 : 1 / 1.1), 0.35, 2.5);
        if (Math.Abs(next - _zoom) < 0.0001) return;
        _zoom = next;
        GraphZoom.ScaleX = _zoom;
        GraphZoom.ScaleY = _zoom;
        GraphScroll.UpdateLayout();
        GraphScroll.ScrollToHorizontalOffset(anchor.X * _zoom - viewport.X);
        GraphScroll.ScrollToVerticalOffset(anchor.Y * _zoom - viewport.Y);
        e.Handled = true;
    }

    private static string TypeLabel(ShaderNodeType type) => type switch
    {
        ShaderNodeType.Color => "颜色", ShaderNodeType.Scalar => "数值", ShaderNodeType.Ramp => "渐变",
        ShaderNodeType.Multiply => "相乘", ShaderNodeType.Mix => "混合", ShaderNodeType.Add => "相加",
        ShaderNodeType.Subtract => "相减", ShaderNodeType.Power => "幂运算", ShaderNodeType.Sine => "正弦", _ => "输出"
    };

    private static string NodeLabel(ShaderNode node) => TypeLabel(node.Type);

    private static void UseTheme(FrameworkElement element, DependencyProperty property, string key, Color fallback)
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

    private static void ThemeText(TextBlock text, bool secondary = false, bool selected = false)
    {
        UseTheme(text, TextBlock.ForegroundProperty,
            selected ? "TextOnAccentFillColorPrimaryBrush" : secondary ? "TextFillColorSecondaryBrush" : "TextFillColorPrimaryBrush",
            selected ? Color.FromRgb(255, 255, 255) : secondary ? Color.FromRgb(156, 166, 184) : Color.FromRgb(238, 243, 250));
    }

    private static void ThemeInput(TextBox box)
    {
        UseTheme(box, Control.BackgroundProperty, "ControlFillColorDefaultBrush", Color.FromRgb(32, 39, 51));
        UseTheme(box, Control.ForegroundProperty, "TextFillColorPrimaryBrush", Color.FromRgb(238, 243, 250));
        UseTheme(box, Control.BorderBrushProperty, "ControlStrokeColorDefaultBrush", Color.FromRgb(66, 80, 100));
        UseTheme(box, TextBox.CaretBrushProperty, "TextFillColorPrimaryBrush", Color.FromRgb(238, 243, 250));
        box.BorderThickness = new Thickness(1);
        box.Padding = new Thickness(4, 1, 4, 1);
        box.FontSize = 11;
    }

    private IReadOnlyList<PortSpec> InputsFor(ShaderNodeType type) => type switch
    {
        ShaderNodeType.Ramp => [new("Factor", "系数")],
        ShaderNodeType.Multiply => [new("A", "A"), new("B", "B")],
        ShaderNodeType.Mix => [new("A", "A"), new("B", "B"), new("Factor", "系数")],
        ShaderNodeType.Add => [new("A", "A"), new("B", "B")],
        ShaderNodeType.Subtract => [new("A", "A"), new("B", "B")],
        ShaderNodeType.Power => [new("A", "底数"), new("B", "指数")],
        ShaderNodeType.Sine => [new("A", "角度")],
        ShaderNodeType.Output when _isRenderer =>
        [
            new("Exposure", "曝光"), new("Contrast", "对比度"), new("Saturation", "饱和度"),
            new("Temperature", "色温"), new("Tint", "色调"), new("Vignette", "暗角"),
            new("Grain", "颗粒"), new("Pixelate", "像素化"), new("Invert", "反色"),
            new("Sepia", "怀旧"), new("Scanline", "扫描线"), new("Gamma", "伽马")
        ],
        ShaderNodeType.Output =>
        [
            new("BaseColor", "底色"), new("Metallic", "金属度"), new("Roughness", "粗糙度"),
            new("Ambient", "环境光"), new("Opacity", "透明度"), new("Emissive", "自发光")
        ],
        _ => []
    };

    private static bool IsColorInput(ShaderNodeType type, string port) =>
        type == ShaderNodeType.Output && (port == "BaseColor" || port == "Emissive");

    private static float FallbackScalar(ShaderNode node, string port) => (node.Type, port) switch
    {
        (ShaderNodeType.Output, "Metallic") => 0.05f,
        (ShaderNodeType.Output, "Roughness") => 0.55f,
        (ShaderNodeType.Output, "Ambient") => 0.35f,
        (ShaderNodeType.Output, "Opacity") => 1f,
        (ShaderNodeType.Multiply, _) => 1f,
        (ShaderNodeType.Mix, "B") => 1f,
        (ShaderNodeType.Add, _) => 0f,
        (ShaderNodeType.Subtract, "B") => 0f,
        (ShaderNodeType.Power, _) => 1f,
        _ => node.Value
    };

    private static (float Min, float Max) ScalarRange(ShaderNodeType type, string port) => (type, port) switch
    {
        (_, "Opacity") or (_, "Metallic") or (_, "Roughness") or (_, "Ambient") or (_, "Factor") => (0f, 1f),
        _ => (0f, 4f)
    };

    private void RenderGraph()
    {
        GraphCanvas.Children.Clear();
        _nodeBorders.Clear();
        _edgePaths.Clear();
        _outputOffsets.Clear();
        _inputOffsets.Clear();
        _outputAnchors.Clear();
        _inputAnchors.Clear();
        _defaultEditors.Clear();
        _byId.Clear();
        _edgeCanvas = null;
        _linkPreview = null;
        foreach (var n in _nodes) _byId[n.Id] = n;

        _edgeCanvas = new Canvas { IsHitTestVisible = false };
        GraphCanvas.Children.Add(_edgeCanvas);
        foreach (var link in _links)
        {
            if (!_byId.ContainsKey(link.FromNode) || !_byId.TryGetValue(link.ToNode, out var to) ||
                !InputsFor(to.Type).Any(p => p.Id == link.ToPort)) continue;
            var edge = new Path { Tag = link, StrokeThickness = 2.5, IsHitTestVisible = false, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round };
            UseTheme(edge, Shape.StrokeProperty, "AccentFillColorDefaultBrush", Color.FromRgb(98, 160, 255));
            _edgePaths.Add(edge);
            _edgeCanvas.Children.Add(edge);
        }
        foreach (var node in _nodes)
        {
            var border = new Border
            {
                Width = 200, CornerRadius = new CornerRadius(9), Padding = new Thickness(10, 8, 10, 9),
                Tag = node, Effect = null
            };
            Canvas.SetLeft(border, node.X);
            Canvas.SetTop(border, node.Y);
            _nodeBorders[node.Id] = border;
            ApplyNodeBorder(border, node == _selected);
            border.PreviewMouseLeftButtonDown += (_, _) => SelectNode(node);
            border.Child = BuildNodeContent(node);
            GraphCanvas.Children.Add(border);
        }
        CountText.Text = $"{_nodes.Count} 个节点 · {_links.Count} 条连线";
        GraphCanvas.UpdateLayout();
        CaptureAnchorOffsets();
        UpdateEdges();
        UpdateInspector();
    }

    private void ApplyNodeBorder(Border border, bool selected)
    {
        var fallback = Color.FromRgb(32, 36, 44);
        var baseColor = (Application.Current?.TryFindResource("ApplicationBackgroundBrush") as SolidColorBrush)?.Color ?? fallback;
        if (Application.Current?.TryFindResource("CardBackgroundFillColorDefaultBrush") is SolidColorBrush cardBrush)
        {
            var a = cardBrush.Color.A / 255.0;
            fallback = Color.FromRgb(
                (byte)Math.Round(cardBrush.Color.R * a + baseColor.R * (1 - a)),
                (byte)Math.Round(cardBrush.Color.G * a + baseColor.G * (1 - a)),
                (byte)Math.Round(cardBrush.Color.B * a + baseColor.B * (1 - a)));
        }
        // Nodes are layered canvases: an opaque fill keeps the underlay from showing through on overlap.
        border.Background = new SolidColorBrush(fallback);
        UseTheme(border, Border.BorderBrushProperty, selected ? "AccentFillColorDefaultBrush" : "ControlStrokeColorDefaultBrush",
            selected ? Color.FromRgb(111, 166, 255) : Color.FromRgb(67, 78, 94));
        border.BorderThickness = new Thickness(selected ? 2 : 1);
    }

    private void CaptureAnchorOffsets()
    {
        foreach (var (id, anchor) in _outputAnchors)
        {
            if (!_nodeBorders.TryGetValue(id, out var border)) continue;
            _outputOffsets[id] = anchor.TranslatePoint(new Point(anchor.ActualWidth / 2, anchor.ActualHeight / 2), border);
        }
        foreach (var (key, anchor) in _inputAnchors)
        {
            if (!_nodeBorders.TryGetValue(key.Node, out var border)) continue;
            _inputOffsets[key] = anchor.TranslatePoint(new Point(anchor.ActualWidth / 2, anchor.ActualHeight / 2), border);
        }
    }

    private Point OutputPoint(ShaderNode node)
    {
        var offset = _outputOffsets.TryGetValue(node.Id, out var value) ? value : new Point(184, 48);
        return new Point(node.X + offset.X, node.Y + offset.Y);
    }

    private Point InputPoint(ShaderNode node, string port)
    {
        var offset = _inputOffsets.TryGetValue((node.Id, port), out var value) ? value : new Point(4, 70);
        return new Point(node.X + offset.X, node.Y + offset.Y);
    }

    private static Geometry LinkGeometry(Point from, Point to)
    {
        var bend = Math.Max(42, Math.Abs(to.X - from.X) * 0.45);
        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            context.BeginFigure(from, false, false);
            context.BezierTo(new Point(from.X + bend, from.Y), new Point(to.X - bend, to.Y), to, true, true);
        }
        geometry.Freeze();
        return geometry;
    }

    private void UpdateEdges()
    {
        foreach (var edge in _edgePaths)
        {
            if (edge.Tag is not ShaderLink link || !_byId.TryGetValue(link.FromNode, out var fromNode) ||
                !_byId.TryGetValue(link.ToNode, out var toNode)) continue;
            edge.Data = LinkGeometry(OutputPoint(fromNode), InputPoint(toNode, link.ToPort));
        }
        if (_linkPreview is not null && _dragLinkFrom is not null)
            _linkPreview.Data = LinkGeometry(OutputPoint(_dragLinkFrom), _linkPreview.Tag is Point p ? p : OutputPoint(_dragLinkFrom));
    }

    private string OutgoingSummary(ShaderNode node)
    {
        var targets = _links.Where(l => l.FromNode == node.Id && _byId.TryGetValue(l.ToNode, out var to) && _byId.ContainsKey(l.FromNode))
            .Select(l => _byId[l.ToNode] is var to && TypeLabel(to.Type) == "输出"
                ? InputsFor(ShaderNodeType.Output).FirstOrDefault(p => p.Id == l.ToPort)?.Label ?? l.ToPort
                : TypeLabel(to.Type) + "." + (InputsFor(to.Type).FirstOrDefault(p => p.Id == l.ToPort)?.Label ?? l.ToPort))
            .Distinct(StringComparer.Ordinal).ToList();
        return targets.Count == 0 ? "输出尚未连接。" : "输出去向：" + string.Join("、", targets);
    }

    private void UpdateInspector()
    {
        if (_selected is null)
        {
            InspectorKind.Text = "未选择";
            InspectorTitle.Text = "选择一个节点";
            InspectorId.Text = "点击节点查看连接与生效范围。";
            return;
        }
        InspectorKind.Text = TypeLabel(_selected.Type) + "节点";
        InspectorTitle.Text = NodeLabel(_selected);
        InspectorId.Text = _selected.Type == ShaderNodeType.Output
            ? (_isRenderer ? "前台画面渲染输出，包含 12 个调节通道。" : "最终材质输出，包含 6 个通道。")
            : OutgoingSummary(_selected);
    }

    private static Color NodeAccent(ShaderNodeType type) => type switch
    {
        ShaderNodeType.Color => Color.FromRgb(164, 137, 255),
        ShaderNodeType.Scalar => Color.FromRgb(83, 205, 194),
        ShaderNodeType.Ramp => Color.FromRgb(255, 165, 92),
        ShaderNodeType.Multiply => Color.FromRgb(97, 190, 255),
        ShaderNodeType.Mix => Color.FromRgb(211, 134, 255),
        _ => Color.FromRgb(255, 184, 133)
    };

    private UIElement BuildNodeContent(ShaderNode node)
    {
        var panel = new StackPanel();
        var accent = NodeAccent(node.Type);
        var header = new Grid { Background = Brushes.Transparent, Cursor = Cursors.SizeAll, Margin = new Thickness(0, 0, 0, 7) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var titlePanel = new StackPanel { Orientation = Orientation.Horizontal };
        var dot = new Border { Width = 6, Height = 16, CornerRadius = new CornerRadius(3), Background = new SolidColorBrush(accent), Margin = new Thickness(0, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center };
        var title = new TextBlock { Text = NodeLabel(node), FontWeight = FontWeights.SemiBold, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        ThemeText(title);
        titlePanel.Children.Add(dot);
        titlePanel.Children.Add(title);
        var remove = new Button { Content = "×", Width = 22, Height = 22, Padding = new Thickness(0), BorderThickness = new Thickness(0), Background = Brushes.Transparent, Focusable = false, ToolTip = "删除节点" };
        UseTheme(remove, Control.ForegroundProperty, "TextFillColorSecondaryBrush", Color.FromRgb(168, 181, 203));
        remove.Click += (_, e) => { e.Handled = true; RemoveNode(node); };
        Grid.SetColumn(remove, 1);
        header.Children.Add(titlePanel);
        header.Children.Add(remove);
        header.MouseLeftButtonDown += (_, e) =>
        {
            _dragNode = node; _dragStart = e.GetPosition(GraphCanvas); _dragOrigin = new Point(node.X, node.Y);
            header.CaptureMouse(); e.Handled = true;
        };
        header.MouseMove += (_, e) =>
        {
            if (_dragNode != node || e.LeftButton != MouseButtonState.Pressed) return;
            var p = e.GetPosition(GraphCanvas);
            var maxX = Math.Max(0, GraphCanvas.ActualWidth - 200 - 10);
            var maxY = Math.Max(0, GraphCanvas.ActualHeight - (node.Y + 0) - 10);
            if (_nodeBorders.TryGetValue(node.Id, out var dragged)) maxY = Math.Max(0, GraphCanvas.ActualHeight - dragged.ActualHeight - 10);
            node.X = Math.Clamp((float)(_dragOrigin.X + p.X - _dragStart.X), 0, (float)maxX);
            node.Y = Math.Clamp((float)(_dragOrigin.Y + p.Y - _dragStart.Y), 0, (float)maxY);
            if (_nodeBorders.TryGetValue(node.Id, out var b)) { Canvas.SetLeft(b, node.X); Canvas.SetTop(b, node.Y); }
            UpdateEdges();
            e.Handled = true;
        };
        header.MouseLeftButtonUp += (_, e) =>
        {
            if (_dragNode != node) return;
            _dragNode = null; header.ReleaseMouseCapture(); e.Handled = true;
            UpdateInspector();
        };
        panel.Children.Add(header);

        if (node.Type != ShaderNodeType.Output)
        {
            var pending = node == _pendingSource;
            var outRow = new Grid { Height = 25, Margin = new Thickness(0, 0, 0, 5), Cursor = Cursors.Cross, Background = Brushes.Transparent };
            UseTheme(outRow, Panel.BackgroundProperty, "ControlFillColorDefaultBrush", Color.FromRgb(30, 38, 51));
            outRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            outRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var outLabel = new TextBlock { Text = pending ? "输出 · 请选择输入" : "输出", FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
            ThemeText(outLabel, secondary: !pending);
            var outDot = new Ellipse { Width = 12, Height = 12, StrokeThickness = 2, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 1, 0) };
            UseTheme(outDot, Shape.FillProperty, "AccentFillColorDefaultBrush", Color.FromRgb(103, 174, 255));
            UseTheme(outDot, Shape.StrokeProperty, "AccentFillColorDefaultBrush", Color.FromRgb(103, 174, 255));
            Grid.SetColumn(outDot, 1);
            outRow.Children.Add(outLabel);
            outRow.Children.Add(outDot);
            outRow.PreviewMouseLeftButtonDown += (_, e) =>
            {
                if (e.ChangedButton != MouseButton.Left) return;
                e.Handled = true;
                SelectNode(node);
                BeginLinkDrag(node, e);
            };
            panel.Children.Add(outRow);
            _outputAnchors[node.Id] = outDot;
        }

        foreach (var input in InputsFor(node.Type))
        {
            var link = _links.FirstOrDefault(l => l.ToNode == node.Id && string.Equals(l.ToPort, input.Id, StringComparison.OrdinalIgnoreCase));
            panel.Children.Add(BuildInputRow(node, input, link));
        }

        switch (node.Type)
        {
            case ShaderNodeType.Color:
                panel.Children.Add(ColorField(node, false, "颜色"));
                break;
            case ShaderNodeType.Ramp:
                panel.Children.Add(ValueField(node, "系数"));
                panel.Children.Add(ColorField(node, false, "起始色"));
                panel.Children.Add(ColorField(node, true, "结束色"));
                break;
            case ShaderNodeType.Scalar:
                panel.Children.Add(ValueField(node, "数值"));
                break;
        }
        return panel;
    }

    private FrameworkElement BuildInputRow(ShaderNode node, PortSpec input, ShaderLink? link)
    {
        var frame = new Border
        {
            Height = 26, CornerRadius = new CornerRadius(5), Padding = new Thickness(4, 2, 4, 2),
            Margin = new Thickness(0, 2, 0, 0), Tag = new InputPortRef(node, input.Id), Cursor = Cursors.Hand
        };
        UseTheme(frame, Border.BackgroundProperty, link is null ? "ControlFillColorDefaultBrush" : "ControlFillColorSecondaryBrush",
            link is null ? Color.FromRgb(28, 35, 46) : Color.FromRgb(48, 67, 93));
        UseTheme(frame, Border.BorderBrushProperty, link is null ? "ControlStrokeColorDefaultBrush" : "AccentFillColorDefaultBrush",
            link is null ? Color.FromRgb(62, 77, 98) : Color.FromRgb(104, 162, 245));
        frame.BorderThickness = new Thickness(link is null ? 1 : 1.5);
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var portDot = new Ellipse { Width = 10, Height = 10, StrokeThickness = 1.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 5, 0) };
        UseTheme(portDot, Shape.FillProperty, link is null ? "ControlFillColorSecondaryBrush" : "AccentFillColorDefaultBrush",
            link is null ? Color.FromRgb(33, 43, 57) : Color.FromRgb(104, 162, 245));
        UseTheme(portDot, Shape.StrokeProperty, link is null ? "ControlStrokeColorDefaultBrush" : "AccentFillColorDefaultBrush",
            link is null ? Color.FromRgb(113, 132, 159) : Color.FromRgb(104, 162, 245));
        grid.Children.Add(portDot);
        _inputAnchors[(node.Id, input.Id)] = portDot;

        ShaderNode? source = null;
        if (link is not null) _byId.TryGetValue(link.FromNode, out source);
        var label = new TextBlock
        {
            Text = source is null ? input.Label : $"{input.Label}  ←  {NodeLabel(source)}",
            FontSize = 11, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
            FontWeight = link is null ? FontWeights.Normal : FontWeights.SemiBold
        };
        ThemeText(label);
        Grid.SetColumn(label, 1);
        grid.Children.Add(label);

        if (link is null)
        {
            var editor = CreateDefaultEditor(node, input);
            Grid.SetColumn(editor, 2);
            grid.Children.Add(editor);
        }
        frame.Child = grid;
        frame.MouseLeftButtonUp += (_, e) => OnInputRowClick(node, input, link, e);
        return frame;
    }

    private FrameworkElement CreateDefaultEditor(ShaderNode node, PortSpec input)
    {
        if (IsColorInput(node.Type, input.Id))
        {
            var fallback = input.Id == "Emissive" ? new ColorValue(0, 0, 0, 1) : ColorValue.White;
            var current = node.InputColors.TryGetValue(input.Id, out var c) ? c : fallback;
            string Format(ColorValue value) => $"#{ToByte(value.R):X2}{ToByte(value.G):X2}{ToByte(value.B):X2}";
            var box = new TextBox { Width = 68, Text = Format(current), ToolTip = "未连接时使用此颜色" };
            ThemeInput(box);
            box.TextChanged += (_, _) =>
            {
                var text = box.Text.Trim().TrimStart('#');
                if (text.Length != 6 || !uint.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value)) return;
                node.InputColors[input.Id] = new ColorValue(((value >> 16) & 0xFF) / 255f, ((value >> 8) & 0xFF) / 255f, (value & 0xFF) / 255f, 1f);
            };
            box.LostFocus += (_, _) =>
            {
                var value = node.InputColors.TryGetValue(input.Id, out var saved) ? saved : fallback;
                box.Text = Format(value);
            };
            _defaultEditors[(node.Id, input.Id)] = box;
            return box;
        }
        var scalarFallback = FallbackScalar(node, input.Id);
        var range = ScalarRange(node.Type, input.Id);
        var value0 = node.InputValues.TryGetValue(input.Id, out var savedValue) ? savedValue : scalarFallback;
        var numeric = new TextBox { Width = 46, Text = value0.ToString("0.###", CultureInfo.InvariantCulture), ToolTip = "未连接时使用此数值（双击可编辑）" };
        ThemeInput(numeric);
        numeric.TextChanged += (_, _) =>
        {
            if (float.TryParse(numeric.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
                node.InputValues[input.Id] = Math.Clamp(v, range.Min, range.Max);
        };
        numeric.LostFocus += (_, _) =>
        {
            var value = node.InputValues.TryGetValue(input.Id, out var saved) ? saved : scalarFallback;
            numeric.Text = value.ToString("0.###", CultureInfo.InvariantCulture);
        };
        _defaultEditors[(node.Id, input.Id)] = numeric;
        return numeric;

        static byte ToByte(float f) => (byte)Math.Clamp((int)MathF.Round(f * 255f), 0, 255);
    }

    private static bool IsInsideTextBox(DependencyObject? source)
    {
        for (var current = source; current is not null; current = current is Visual or System.Windows.Media.Media3D.Visual3D
                     ? VisualTreeHelper.GetParent(current) : LogicalTreeHelper.GetParent(current))
        {
            if (current is TextBoxBase) return true;
        }
        return false;
    }

    private void OnInputRowClick(ShaderNode node, PortSpec input, ShaderLink? link, MouseButtonEventArgs e)
    {
        if (IsInsideTextBox(e.OriginalSource as DependencyObject)) return;
        e.Handled = true;
        if (_pendingSource is not null) { TryConnect(_pendingSource, node, input.Id); return; }
        if (link is not null)
        {
            _links.Remove(link);
            HintText.Text = $"已断开 {input.Label}。";
            RenderGraph();
            return;
        }
        HintText.Text = $"“{input.Label}”未连接。拖动源节点的输出圆点到这一行。";
    }

    private void BeginLinkDrag(ShaderNode node, MouseButtonEventArgs e)
    {
        _pendingSource = null;
        _dragLinkFrom = node;
        _dragLinkMoved = false;
        _dragLinkStart = e.GetPosition(GraphCanvas);
        GraphCanvas.CaptureMouse();
    }

    private void OnLinkMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragLinkFrom is null) return;
        var point = e.GetPosition(GraphCanvas);
        if (!_dragLinkMoved && (point - _dragLinkStart).Length > 5) _dragLinkMoved = true;
        if (!_dragLinkMoved || _edgeCanvas is null) return;
        if (_linkPreview is null)
        {
            _linkPreview = new Path { StrokeThickness = 2, IsHitTestVisible = false, StrokeDashArray = new DoubleCollection { 4, 3 } };
            UseTheme(_linkPreview, Shape.StrokeProperty, "AccentFillColorDefaultBrush", Color.FromRgb(104, 162, 245));
            _edgeCanvas.Children.Add(_linkPreview);
        }
        _linkPreview.Tag = point;
        _linkPreview.Data = LinkGeometry(OutputPoint(_dragLinkFrom), point);
        e.Handled = true;
    }

    private void OnLinkMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragLinkFrom is null) return;
        var source = _dragLinkFrom;
        _dragLinkFrom = null;
        GraphCanvas.ReleaseMouseCapture();
        if (_linkPreview is not null)
        {
            _edgeCanvas?.Children.Remove(_linkPreview);
            _linkPreview = null;
        }
        e.Handled = true;
        if (!_dragLinkMoved)
        {
            _pendingSource = _pendingSource == source ? null : source;
            HintText.Text = _pendingSource is null ? "已取消连接。" : $"已选择 {NodeLabel(source)}，点击目标输入行完成连接。";
            RenderGraph();
            return;
        }
        var target = FindInputAt(e.GetPosition(GraphCanvas));
        if (target is null || target.Node == source)
        {
            HintText.Text = target?.Node == source ? "节点不能连接自身。" : "未连接到输入端口。";
            return;
        }
        TryConnect(source, target.Node, target.Port);
    }

    private InputPortRef? FindInputAt(Point point)
    {
        var current = GraphCanvas.InputHitTest(point) as DependencyObject;
        while (current is not null && current != GraphCanvas)
        {
            if (current is FrameworkElement { Tag: InputPortRef reference }) return reference;
            current = current is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(current) : LogicalTreeHelper.GetParent(current);
        }
        return null;
    }

    private void TryConnect(ShaderNode from, ShaderNode to, string port)
    {
        if (from.Id == to.Id) { HintText.Text = "节点不能连接自身。"; _pendingSource = null; return; }
        if (from.Type == ShaderNodeType.Output) { HintText.Text = "输出节点没有可用输出端。"; _pendingSource = null; return; }
        _links.RemoveAll(l => l.ToNode == to.Id && string.Equals(l.ToPort, port, StringComparison.OrdinalIgnoreCase));
        _links.Add(new ShaderLink { FromNode = from.Id, ToNode = to.Id, ToPort = port });
        var label = InputsFor(to.Type).FirstOrDefault(p => p.Id == port)?.Label ?? port;
        HintText.Text = $"已连接 {NodeLabel(from)} → {to.Type switch { ShaderNodeType.Output => label, _ => NodeLabel(to) + "." + label }}。";
        _pendingSource = null;
        _selected = to;
        RenderGraph();
    }

    private void OnGraphKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            _pendingSource = null;
            _dragLinkFrom = null;
            GraphCanvas.ReleaseMouseCapture();
            HintText.Text = "已取消连接。";
            RenderGraph();
            e.Handled = true;
        }
        else if (e.Key == Key.Delete && e.OriginalSource is not TextBoxBase && _selected is not null)
        {
            RemoveNode(_selected);
            e.Handled = true;
        }
    }

    private UIElement ValueField(ShaderNode node, string label)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 5, 0, 0) };
        var caption = new TextBlock { Text = label, Width = 48, VerticalAlignment = VerticalAlignment.Center, FontSize = 11 };
        ThemeText(caption, true);
        row.Children.Add(caption);
        var box = new TextBox { Width = 108, Text = node.Value.ToString("0.###", CultureInfo.InvariantCulture) };
        ThemeInput(box);
        box.LostFocus += (_, _) =>
        {
            if (float.TryParse(box.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
                node.Value = Math.Clamp(value, 0, 4);
            else box.Text = node.Value.ToString("0.###", CultureInfo.InvariantCulture);
        };
        box.TextChanged += (_, _) =>
        {
            if (float.TryParse(box.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
                node.Value = Math.Clamp(value, 0, 4);
        };
        row.Children.Add(box);
        return row;
    }

    private UIElement ColorField(ShaderNode node, bool second, string label)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 5, 0, 0) };
        var color = second ? node.Color2 : node.Color;
        string Hex(ColorValue c) => $"#{ToByte(c.R):X2}{ToByte(c.G):X2}{ToByte(c.B):X2}";
        var caption = new TextBlock { Text = label, Width = 48, VerticalAlignment = VerticalAlignment.Center, FontSize = 11 };
        ThemeText(caption, true);
        row.Children.Add(caption);
        var box = new TextBox { Width = 108, Text = Hex(color) };
        ThemeInput(box);
        box.LostFocus += (_, _) =>
        {
            var text = box.Text.Trim().TrimStart('#');
            if (text.Length != 6 || !uint.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value))
            { box.Text = Hex(second ? node.Color2 : node.Color); return; }
            var parsed = new ColorValue(((value >> 16) & 0xFF) / 255f, ((value >> 8) & 0xFF) / 255f, (value & 0xFF) / 255f, 1f);
            if (second) node.Color2 = parsed; else node.Color = parsed;
            box.Text = Hex(parsed);
        };
        box.TextChanged += (_, _) =>
        {
            var text = box.Text.Trim().TrimStart('#');
            if (text.Length != 6 || !uint.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value)) return;
            var parsed = new ColorValue(((value >> 16) & 0xFF) / 255f, ((value >> 8) & 0xFF) / 255f, (value & 0xFF) / 255f, 1f);
            if (second) node.Color2 = parsed; else node.Color = parsed;
        };
        row.Children.Add(box);
        return row;
        static byte ToByte(float f) => (byte)Math.Clamp((int)MathF.Round(f * 255f), 0, 255);
    }

    private void SelectNode(ShaderNode node)
    {
        _selected = node;
        foreach (var pair in _nodeBorders) ApplyNodeBorder(pair.Value, pair.Key == node.Id);
        UpdateInspector();
    }

    private void AddNode(ShaderNodeType type)
    {
        var node = new ShaderNode
        {
            Type = type,
            X = 24 + (_spawnIndex % 2) * 230,
            Y = 24 + ((_spawnIndex / 2) % 4) * 155
        };
        _spawnIndex++;
        _nodes.Add(node);
        _selected = node;
        _pendingSource = null;
        HintText.Text = $"已添加{TypeLabel(type)}节点。";
        RenderGraph();
    }

    private void RemoveNode(ShaderNode node)
    {
        if (node.Type == ShaderNodeType.Output && _nodes.Count(n => n.Type == ShaderNodeType.Output) <= 1)
        {
            HintText.Text = "节点图至少保留一个输出节点。"; return;
        }
        _nodes.Remove(node);
        _links.RemoveAll(l => l.FromNode == node.Id || l.ToNode == node.Id);
        if (_pendingSource == node) _pendingSource = null;
        if (_selected == node) _selected = null;
        HintText.Text = $"已删除 {NodeLabel(node)} 节点。";
        RenderGraph();
    }

    private void OnAddColor(object sender, RoutedEventArgs e) => AddNode(ShaderNodeType.Color);
    private void OnAddScalar(object sender, RoutedEventArgs e) => AddNode(ShaderNodeType.Scalar);
    private void OnAddRamp(object sender, RoutedEventArgs e) => AddNode(ShaderNodeType.Ramp);
    private void OnAddMultiply(object sender, RoutedEventArgs e) => AddNode(ShaderNodeType.Multiply);
    private void OnAddMix(object sender, RoutedEventArgs e) => AddNode(ShaderNodeType.Mix);
    private void OnAddAdd(object sender, RoutedEventArgs e) => AddNode(ShaderNodeType.Add);
    private void OnAddSubtract(object sender, RoutedEventArgs e) => AddNode(ShaderNodeType.Subtract);
    private void OnAddPower(object sender, RoutedEventArgs e) => AddNode(ShaderNodeType.Power);
    private void OnAddSine(object sender, RoutedEventArgs e) => AddNode(ShaderNodeType.Sine);
    private void OnAddOutput(object sender, RoutedEventArgs e) => AddNode(ShaderNodeType.Output);

    private void OnDeleteSelected(object sender, RoutedEventArgs e)
    {
        if (_selected is null) { HintText.Text = "请先点击一个节点。"; return; }
        RemoveNode(_selected);
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        if (_nodes.All(n => n.Type != ShaderNodeType.Output))
        {
            HintText.Text = "节点图需要至少一个输出节点。"; return;
        }
        var ids = _nodes.Select(n => n.Id).ToHashSet();
        _links.RemoveAll(l => !ids.Contains(l.FromNode) || !ids.Contains(l.ToNode) || l.FromNode == l.ToNode);
        _shader.Nodes = _nodes;
        _shader.Links = _links;
        DialogResult = true;
        Close();
    }
}
