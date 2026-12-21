using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using neo_bpsys_wpf.Helix3D.Controls;
using Path = System.Windows.Shapes.Path;
using SymbolIcon = Wpf.Ui.Controls.SymbolIcon;
using SymbolRegular = Wpf.Ui.Controls.SymbolRegular;

namespace neo_bpsys_wpf.Helix3D.Controls;

/// <summary>Edits the node graph stored in a shader or in a post-process renderer.</summary>
public partial class ShaderGraphView : UserControl
{
    private readonly ShaderConfig _shader;
    private readonly List<ShaderNode> _nodes;
    private readonly List<ShaderLink> _links;
    private readonly ColorCurveConfig _curve;
    private readonly Dictionary<string, Border> _nodeBorders = new();
    private readonly List<Path> _edgePaths = new();
    private readonly Dictionary<string, ShaderNode> _byId = new();
    private readonly Dictionary<string, FrameworkElement> _outputAnchors = new();
    private readonly Dictionary<(string Node, string Port), FrameworkElement> _inputAnchors = new();
    private readonly Dictionary<string, Point> _outputOffsets = new();
    private readonly Dictionary<(string Node, string Port), Point> _inputOffsets = new();
    private readonly Dictionary<(string Node, string Key), List<Action<object?>>> _inlineFields = new();
    private readonly Dictionary<(string Node, string Key), List<Action<object?>>> _inspectorFields = new();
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
    private float _rendererBrightness;
    private float _rendererContrast;
    private float _rendererSaturation;
    private float _rendererHueShift;
    private float _rendererHighlight;
    private static readonly ShaderNode RendererSettingsNode = new() { Id = "__renderer__" };

    private sealed record InputPortRef(ShaderNode Node, string Port);

    /// <summary>Raised after the edited graph has been written back to the shader.</summary>
    public event EventHandler? Saved;

    /// <summary>Creates a graph editor for a copy of the shader's nodes and curves.</summary>
    /// <param name="shader">Shader whose graph is edited.</param>
    /// <param name="scene">Scene used to determine whether the shader is a post-process renderer.</param>
    public ShaderGraphView(ShaderConfig shader, SceneConfig? scene = null)
    {
        _shader = shader;
        _scene = scene ?? new SceneConfig();
        _isRenderer = _scene.Renderers.Any(r => r.Id == shader.Id);
        _rendererBrightness = shader.Brightness;
        _rendererContrast = shader.Contrast;
        _rendererSaturation = shader.Saturation;
        _rendererHueShift = shader.HueShift;
        _rendererHighlight = shader.Highlight;
        _curve = CloneCurve(shader.Curve);
        _nodes = shader.Nodes.Select(n => new ShaderNode
        {
            Id = n.Id, Type = n.Type, X = n.X, Y = n.Y, Value = n.Value,
            Color = new ColorValue(n.Color.R, n.Color.G, n.Color.B, n.Color.A),
            Color2 = new ColorValue(n.Color2.R, n.Color2.G, n.Color2.B, n.Color2.A),
            InputValues = new Dictionary<string, float>(n.InputValues, StringComparer.OrdinalIgnoreCase),
            InputColors = new Dictionary<string, ColorValue>(n.InputColors, StringComparer.OrdinalIgnoreCase)
        }).ToList();
        _links = shader.Links.Select(l => new ShaderLink { FromNode = l.FromNode, ToNode = l.ToNode, ToPort = l.ToPort }).ToList();
        if (_nodes.Count == 0) _nodes.Add(new ShaderNode { Type = ShaderNodeType.Output, X = 550, Y = 120 });
        _spawnIndex = _nodes.Count;
        InitializeComponent();
        var title = _isRenderer ? "画面渲染节点图" : "着色器节点图";
        HeaderTitle.Text = title;
        BuildPalette();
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

    private static ColorCurveConfig CloneCurve(ColorCurveConfig? source)
    {
        source ??= new ColorCurveConfig();
        return new ColorCurveConfig
        {
            Master = ClonePoints(source.Master),
            Red = ClonePoints(source.Red),
            Green = ClonePoints(source.Green),
            Blue = ClonePoints(source.Blue)
        };
    }

    private static List<CurvePoint> ClonePoints(List<CurvePoint>? points)
    {
        if (points is null)
            return [new() { X = 0, Y = 0 }, new() { X = 0.5f, Y = 0.5f }, new() { X = 1, Y = 1 }];
        return points.Select(p => new CurvePoint { X = p.X, Y = p.Y }).ToList();
    }

    private void BuildPalette()
    {
        PalettePanel.Children.Clear();
        var definitions = ShaderNodeCatalog.All.ToList();
        var known = definitions.Select(d => d.Type).ToHashSet();
        definitions.AddRange(Enum.GetValues<ShaderNodeType>().Where(t => !known.Contains(t)).Select(ShaderNodeCatalog.Get));
        foreach (var group in definitions.GroupBy(d => d.Category))
        {
            var header = new TextBlock
            {
                Text = group.Key, FontSize = 11, FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(2, group.Key == ShaderNodeCatalog.CategoryInput ? 0 : 10, 0, 6)
            };
            ShaderUiTheme.ThemeText(header, secondary: true);
            PalettePanel.Children.Add(header);
            var grid = new UniformGrid { Columns = 2 };
            foreach (var def in group)
            {
                var icon = new SymbolIcon
                {
                    Symbol = def.Icon, FontSize = 15, Foreground = new SolidColorBrush(def.Accent),
                    Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center
                };
                var label = new TextBlock { Text = def.Label, FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center };
                ShaderUiTheme.ThemeText(label);
                var content = new StackPanel { Orientation = Orientation.Horizontal };
                content.Children.Add(icon);
                content.Children.Add(label);
                var button = new Button
                {
                    Content = content, Style = (Style)FindResource("PaletteButton"), Tag = def.Type,
                    ToolTip = def.Description, Margin = new Thickness(0, 0, 0, 4)
                };
                button.Click += (_, _) => AddNode(def.Type);
                grid.Children.Add(button);
            }
            PalettePanel.Children.Add(grid);
        }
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
        GraphPan.X += p.X - _panStart.X;
        GraphPan.Y += p.Y - _panStart.Y;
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
        var anchor = e.GetPosition(GraphScroll);
        var viewport = e.GetPosition(GraphScroll);
        var next = Math.Clamp(_zoom * (e.Delta > 0 ? 1.1 : 1 / 1.1), 0.35, 2.5);
        if (Math.Abs(next - _zoom) < 0.0001) return;
        var world = new Point((anchor.X - GraphPan.X) / _zoom, (anchor.Y - GraphPan.Y) / _zoom);
        _zoom = next;
        GraphZoom.ScaleX = _zoom;
        GraphZoom.ScaleY = _zoom;
        // Keep the scene point under the cursor fixed while zooming.
        GraphPan.X = viewport.X - world.X * _zoom;
        GraphPan.Y = viewport.Y - world.Y * _zoom;
        e.Handled = true;
    }

    private static string TypeLabel(ShaderNodeType type) => ShaderNodeCatalog.Get(type).Label;

    private static string NodeLabel(ShaderNode node) => TypeLabel(node.Type);

    private static float EffectiveScalar(ShaderNode node, ShaderPortSpec port)
    {
        if (node.InputValues.TryGetValue(port.Id, out var value)) return value;
        if (port.UsesNodeValue) return node.Value;
        if (node.Type == ShaderNodeType.If)
        {
            var legacy = port.Id switch { "True" => "A", "False" => "B", _ => null };
            if (legacy is not null && node.InputValues.TryGetValue(legacy, out var legacyValue)) return legacyValue;
        }
        return port.DefaultScalar;
    }

    private static ColorValue EffectiveColor(ShaderNode node, ShaderPortSpec port)
    {
        if (node.InputColors.TryGetValue(port.Id, out var value)) return value;
        return port.ColorFallback switch
        {
            ShaderColorFallback.NodeColor => node.Color,
            ShaderColorFallback.NodeColor2 => node.Color2,
            _ => port.DefaultColor
        };
    }

    private static Color PortAccent(ShaderPortValueKind kind, bool active) => kind == ShaderPortValueKind.Color
        ? (active ? Color.FromRgb(255, 184, 107) : Color.FromRgb(190, 135, 78))
        : (active ? Color.FromRgb(121, 214, 190) : Color.FromRgb(86, 146, 134));

    private static string KindName(ShaderPortValueKind kind) => kind == ShaderPortValueKind.Color ? "颜色" : "数值";

    private void RegisterField(Dictionary<(string Node, string Key), List<Action<object?>>> registry, ShaderNode node, string key, Action<object?> refresh)
    {
        var mapKey = (node.Id, key);
        if (!registry.TryGetValue(mapKey, out var list)) registry[mapKey] = list = [];
        list.Add(refresh);
    }

    private void NotifyFieldChanged(ShaderNode node, string key, object? source)
    {
        var mapKey = (node.Id, key);
        if (_inlineFields.TryGetValue(mapKey, out var inline))
            foreach (var refresh in inline) refresh(source);
        if (_inspectorFields.TryGetValue(mapKey, out var inspector))
            foreach (var refresh in inspector) refresh(source);
    }

    private void RenderGraph()
    {
        GraphCanvas.Children.Clear();
        _nodeBorders.Clear();
        _edgePaths.Clear();
        _outputOffsets.Clear();
        _inputOffsets.Clear();
        _outputAnchors.Clear();
        _inputAnchors.Clear();
        _byId.Clear();
        _inlineFields.Clear();
        _inspectorFields.Clear();
        _edgeCanvas = null;
        _linkPreview = null;
        foreach (var n in _nodes) _byId[n.Id] = n;

        _edgeCanvas = new Canvas { IsHitTestVisible = false };
        GraphCanvas.Children.Add(_edgeCanvas);
        foreach (var link in _links)
        {
            if (!_byId.TryGetValue(link.FromNode, out var from) || from.Type == ShaderNodeType.Output) continue;
            if (!_byId.TryGetValue(link.ToNode, out var to)) continue;
            var port = ShaderNodeCatalog.Inputs(to.Type, _isRenderer)
                .FirstOrDefault(p => string.Equals(p.Id, link.ToPort, StringComparison.OrdinalIgnoreCase));
            if (port is null) continue;
            var edge = new Path
            {
                Tag = link, StrokeThickness = 2.5, IsHitTestVisible = false,
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round
            };
            edge.Stroke = new SolidColorBrush(PortAccent(ShaderNodeCatalog.OutputKind(from.Type), true));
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
            Panel.SetZIndex(border, node == _selected ? 10 : 1);
            border.PreviewMouseLeftButtonDown += (_, _) => SelectNode(node);
            border.Child = BuildNodeContent(node);
            GraphCanvas.Children.Add(border);
        }
        CountText.Text = $"{_nodes.Count} 个节点 · {_links.Count} 条连线";
        GraphCanvas.UpdateLayout();
        GraphCanvas.UpdateLayout();
        CaptureAnchorOffsets();
        UpdateEdges();
        UpdateInspector();
    }

    private void FitCanvasToNodes()
    {
        // The node canvas is an unbounded plane rendered through GraphCanvas.RenderTransform;
        // nodes may live at negative coordinates and are reachable by panning.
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
        ShaderUiTheme.UseTheme(border, Border.BorderBrushProperty, selected ? "AccentFillColorDefaultBrush" : "ControlStrokeColorDefaultBrush",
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
        var targets = new List<string>();
        foreach (var link in _links)
        {
            if (link.FromNode != node.Id || !_byId.TryGetValue(link.ToNode, out var to)) continue;
            var portLabel = ShaderNodeCatalog.Inputs(to.Type, _isRenderer)
                .FirstOrDefault(p => string.Equals(p.Id, link.ToPort, StringComparison.OrdinalIgnoreCase))?.Label ?? link.ToPort;
            targets.Add(to.Type == ShaderNodeType.Output ? portLabel : $"{TypeLabel(to.Type)}.{portLabel}");
        }
        targets = targets.Distinct(StringComparer.Ordinal).ToList();
        return targets.Count == 0 ? "输出尚未连接。" : "输出去向：" + string.Join("、", targets);
    }

    private void UpdateInspector()
    {
        _inspectorFields.Clear();
        InspectorParams.Children.Clear();
        if (_selected is null)
        {
            if (_isRenderer)
            {
                InspectorKind.Text = "画面渲染器";
                InspectorTitle.Text = string.IsNullOrWhiteSpace(_shader.Name) ? "渲染器" : _shader.Name;
                InspectorSummary.Text = "选择节点可编辑节点参数；以下全局调整作用于最终画面。";
                AppendRendererGlobals();
                return;
            }
            InspectorKind.Text = "未选择";
            InspectorTitle.Text = "选择一个节点";
            InspectorSummary.Text = "点击画布上的节点，查看参数、输入端口与连线。";
            return;
        }
        var node = _selected;
        var def = ShaderNodeCatalog.Get(node.Type);
        InspectorKind.Text = def.Category + "节点";
        InspectorTitle.Text = def.Label;
        InspectorSummary.Text = node.Type == ShaderNodeType.Output
            ? (_isRenderer ? "画面渲染器的最终输出，包含 12 个调节通道。" : "最终材质输出，包含 6 个通道。")
            : def.Description + "\n" + OutgoingSummary(node);

        var hasNodeFields = def.HasValueField || def.HasColorField || def.HasColor2Field;
        if (hasNodeFields)
        {
            InspectorParams.Children.Add(new TextBlock { Text = "节点参数", Style = (Style)FindResource("SectionLabel") });
            if (def.HasValueField)
                InspectorParams.Children.Add(BuildValueField(node, "数值", inline: false, _inspectorFields));
            if (def.HasColorField)
                InspectorParams.Children.Add(BuildColorField(node, second: false, "起始色", inline: false, _inspectorFields));
            if (def.HasColor2Field)
                InspectorParams.Children.Add(BuildColorField(node, second: true, "结束色", inline: false, _inspectorFields));
        }

        var ports = ShaderNodeCatalog.Inputs(node.Type, _isRenderer);
        if (ports.Count > 0)
        {
            var section = new TextBlock
            {
                Text = node.Type == ShaderNodeType.Output ? "输出通道" : "输入端口",
                Style = (Style)FindResource("SectionLabel"),
                Margin = new Thickness(2, hasNodeFields ? 8 : 0, 0, 6)
            };
            InspectorParams.Children.Add(section);
            foreach (var port in ports)
            {
                var link = _links.FirstOrDefault(l => l.ToNode == node.Id && string.Equals(l.ToPort, port.Id, StringComparison.OrdinalIgnoreCase));
                InspectorParams.Children.Add(link is null ? BuildPortEditorRow(node, port) : BuildConnectedRow(node, port, link));
            }
        }

        if (def.HasCurveEditor)
        {
            var curveHeader = new TextBlock
            {
                Text = "颜色曲线", Style = (Style)FindResource("SectionLabel"),
                Margin = new Thickness(2, hasNodeFields || ports.Count > 0 ? 8 : 0, 0, 4)
            };
            InspectorParams.Children.Add(curveHeader);
            var curveNote = new TextBlock
            {
                Text = "白、红、绿、蓝四条曲线由节点图中的所有颜色曲线节点共用。",
                FontSize = 11, TextWrapping = TextWrapping.Wrap, LineHeight = 16, Margin = new Thickness(1, 0, 0, 8)
            };
            ShaderUiTheme.ThemeText(curveNote, secondary: true);
            InspectorParams.Children.Add(curveNote);
            var curveButton = new Button
            {
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Children =
                    {
                        new SymbolIcon { Symbol = SymbolRegular.DataLine24, FontSize = 14, VerticalAlignment = VerticalAlignment.Center },
                        new TextBlock { Text = "打开颜色曲线编辑器", Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center }
                    }
                },
                HorizontalAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(14, 8, 14, 8),
                Margin = new Thickness(0, 0, 0, 6),
                ToolTip = "在独立窗口中编辑亮度、红、绿、蓝四条颜色曲线"
            };
            ShaderUiTheme.UseTheme(curveButton, Control.BackgroundProperty, "ControlFillColorSecondaryBrush", Color.FromRgb(46, 56, 72));
            ShaderUiTheme.UseTheme(curveButton, Control.ForegroundProperty, "TextFillColorPrimaryBrush", Color.FromRgb(238, 243, 250));
            ShaderUiTheme.UseTheme(curveButton, Control.BorderBrushProperty, "ControlStrokeColorDefaultBrush", Color.FromRgb(66, 80, 100));
            curveButton.Click += (_, _) =>
            {
                if (Window.GetWindow(this) is { } owner) new ColorCurveWindow(_curve, owner).ShowDialog();
            };
            InspectorParams.Children.Add(curveButton);
        }

        if (_isRenderer && node.Type == ShaderNodeType.Output) AppendRendererGlobals();
    }

    private void AppendRendererGlobals()
    {
        InspectorParams.Children.Add(new TextBlock
        {
            Text = "渲染器全局调整", Style = (Style)FindResource("SectionLabel"),
            Margin = new Thickness(2, 8, 0, 6)
        });
        AddRendererGlobalRow("亮度倍率", "Brightness", () => _rendererBrightness, v => _rendererBrightness = v, 0.1f, 4f);
        AddRendererGlobalRow("对比度倍率", "Contrast", () => _rendererContrast, v => _rendererContrast = v, 0.1f, 4f);
        AddRendererGlobalRow("饱和度倍率", "Saturation", () => _rendererSaturation, v => _rendererSaturation = v, 0.1f, 4f);
        AddRendererGlobalRow("色相偏移", "HueShift", () => _rendererHueShift, v => _rendererHueShift = v, -180f, 180f);
        AddRendererGlobalRow("高光倍率", "Highlight", () => _rendererHighlight, v => _rendererHighlight = v, 0f, 4f);
    }

    private void AddRendererGlobalRow(string label, string key, Func<float> getter, Action<float> setter, float min, float max)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8), MinHeight = 26 };
        var caption = new TextBlock
        {
            Text = label, Width = 80, VerticalAlignment = VerticalAlignment.Center, FontSize = 11,
            TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = label
        };
        ShaderUiTheme.ThemeText(caption, secondary: true);
        row.Children.Add(caption);
        row.Children.Add(CreateScalarEditor(RendererSettingsNode, key, getter, setter, min, max, 92, inline: false, _inspectorFields));
        InspectorParams.Children.Add(row);
    }

    private FrameworkElement BuildNodeContent(ShaderNode node)
    {
        var panel = new StackPanel();
        var def = ShaderNodeCatalog.Get(node.Type);
        var accent = def.Accent;
        var header = new Grid { Background = Brushes.Transparent, Cursor = Cursors.SizeAll, Margin = new Thickness(0, 0, 0, 7) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var titlePanel = new StackPanel { Orientation = Orientation.Horizontal };
        var iconBadge = new Border
        {
            Width = 20, Height = 20, CornerRadius = new CornerRadius(5),
            Background = new SolidColorBrush(Color.FromArgb(42, accent.R, accent.G, accent.B)),
            Margin = new Thickness(0, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center,
            Child = new SymbolIcon
            {
                Symbol = def.Icon, FontSize = 12, Foreground = new SolidColorBrush(accent),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
            }
        };
        var title = new TextBlock { Text = NodeLabel(node), FontWeight = FontWeights.SemiBold, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        ShaderUiTheme.ThemeText(title);
        titlePanel.Children.Add(iconBadge);
        titlePanel.Children.Add(title);
        var remove = new Button
        {
            Content = new SymbolIcon { Symbol = SymbolRegular.Dismiss24, FontSize = 12 }, Width = 22, Height = 22,
            Padding = new Thickness(0), BorderThickness = new Thickness(0), Background = Brushes.Transparent,
            Focusable = false, ToolTip = "删除节点"
        };
        ShaderUiTheme.UseTheme(remove, Control.ForegroundProperty, "TextFillColorSecondaryBrush", Color.FromRgb(168, 181, 203));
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
            node.X = (float)(_dragOrigin.X + p.X - _dragStart.X);
            node.Y = (float)(_dragOrigin.Y + p.Y - _dragStart.Y);
            if (_nodeBorders.TryGetValue(node.Id, out var b))
            {
                Canvas.SetLeft(b, node.X);
                Canvas.SetTop(b, node.Y);
            }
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
            var outputKind = ShaderNodeCatalog.OutputKind(node.Type);
            var outRow = new Grid { Height = 25, Margin = new Thickness(0, 0, 0, 5), Cursor = Cursors.Cross, Background = Brushes.Transparent };
            ShaderUiTheme.UseTheme(outRow, Panel.BackgroundProperty, "ControlFillColorDefaultBrush", Color.FromRgb(30, 38, 51));
            outRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            outRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var outLabel = new TextBlock { Text = pending ? "输出 · 请选择输入" : "输出", FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
            ShaderUiTheme.ThemeText(outLabel, secondary: !pending);
            var outDot = new Ellipse { Width = 12, Height = 12, StrokeThickness = 2, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 1, 0) };
            outDot.Fill = new SolidColorBrush(PortAccent(outputKind, true));
            outDot.Stroke = new SolidColorBrush(PortAccent(outputKind, true));
            outRow.ToolTip = $"输出 · {KindName(outputKind)}";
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

        foreach (var input in ShaderNodeCatalog.Inputs(node.Type, _isRenderer))
        {
            var link = _links.FirstOrDefault(l => l.ToNode == node.Id && string.Equals(l.ToPort, input.Id, StringComparison.OrdinalIgnoreCase));
            panel.Children.Add(BuildInputRow(node, input, link));
        }

        if (def.HasValueField)
            panel.Children.Add(BuildValueField(node, "数值", inline: true, _inlineFields));
        if (def.HasColorField)
            panel.Children.Add(BuildColorField(node, second: false, "起始色", inline: true, _inlineFields));
        if (def.HasColor2Field)
            panel.Children.Add(BuildColorField(node, second: true, "结束色", inline: true, _inlineFields));
        if (def.HasCurveEditor)
        {
            var hint = new TextBlock { Text = "曲线在右侧属性面板编辑。", FontSize = 10.5, Margin = new Thickness(0, 6, 0, 0), TextWrapping = TextWrapping.Wrap };
            ShaderUiTheme.ThemeText(hint, secondary: true);
            panel.Children.Add(hint);
        }
        return panel;
    }

    private FrameworkElement BuildInputRow(ShaderNode node, ShaderPortSpec input, ShaderLink? link)
    {
        var frame = new Border
        {
            Height = 26, CornerRadius = new CornerRadius(5), Padding = new Thickness(4, 2, 4, 2),
            Margin = new Thickness(0, 2, 0, 0), Tag = new InputPortRef(node, input.Id), Cursor = Cursors.Hand
        };
        ShaderUiTheme.UseTheme(frame, Border.BackgroundProperty, link is null ? "ControlFillColorDefaultBrush" : "ControlFillColorSecondaryBrush",
            link is null ? Color.FromRgb(28, 35, 46) : Color.FromRgb(48, 67, 93));
        ShaderUiTheme.UseTheme(frame, Border.BorderBrushProperty, link is null ? "ControlStrokeColorDefaultBrush" : "AccentFillColorDefaultBrush",
            link is null ? Color.FromRgb(62, 77, 98) : Color.FromRgb(104, 162, 245));
        frame.BorderThickness = new Thickness(link is null ? 1 : 1.5);
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var portDot = new Ellipse { Width = 10, Height = 10, StrokeThickness = 1.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 5, 0) };
        portDot.Fill = new SolidColorBrush(PortAccent(input.Kind, link is not null));
        portDot.Stroke = new SolidColorBrush(PortAccent(input.Kind, link is not null));
        grid.Children.Add(portDot);
        _inputAnchors[(node.Id, input.Id)] = portDot;

        ShaderNode? source = null;
        if (link is not null) _byId.TryGetValue(link.FromNode, out source);
        var label = new TextBlock
        {
            Text = source is null ? input.Label : $"{input.Label}  ←  {NodeLabel(source)}",
            FontSize = 11, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
            FontWeight = link is null ? FontWeights.Normal : FontWeights.SemiBold,
            ToolTip = $"{input.Label} · {KindName(input.Kind)}"
        };
        ShaderUiTheme.ThemeText(label);
        Grid.SetColumn(label, 1);
        grid.Children.Add(label);

        if (link is null)
        {
            var editor = input.Kind == ShaderPortValueKind.Color
                ? CreateColorEditor(node, "InputColors:" + input.Id, () => EffectiveColor(node, input), v => node.InputColors[input.Id] = v,
                    68, showSwatch: true, inline: true, _inlineFields)
                : CreateScalarEditor(node, "InputValues:" + input.Id, () => EffectiveScalar(node, input), v => node.InputValues[input.Id] = v,
                    input.Min, input.Max, 46, inline: true, _inlineFields);
            Grid.SetColumn(editor, 2);
            grid.Children.Add(editor);
        }
        frame.Child = grid;
        frame.MouseLeftButtonUp += (_, e) => OnInputRowClick(node, input, link, e);
        return frame;
    }

    private FrameworkElement BuildPortEditorRow(ShaderNode node, ShaderPortSpec port)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8), MinHeight = 26 };
        var caption = new TextBlock { Text = port.Label, Width = 80, VerticalAlignment = VerticalAlignment.Center, FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = port.Label };
        ShaderUiTheme.ThemeText(caption, secondary: true);
        row.Children.Add(caption);
        row.Children.Add(port.Kind == ShaderPortValueKind.Color
            ? CreateColorEditor(node, "InputColors:" + port.Id, () => EffectiveColor(node, port), v => node.InputColors[port.Id] = v,
                92, showSwatch: true, inline: false, _inspectorFields)
            : CreateScalarEditor(node, "InputValues:" + port.Id, () => EffectiveScalar(node, port), v => node.InputValues[port.Id] = v,
                port.Min, port.Max, 92, inline: false, _inspectorFields));
        return row;
    }

    private FrameworkElement BuildConnectedRow(ShaderNode node, ShaderPortSpec port, ShaderLink link)
    {
        _byId.TryGetValue(link.FromNode, out var source);
        var row = new Grid { Margin = new Thickness(0, 0, 0, 8), MinHeight = 26 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(80) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var caption = new TextBlock { Text = port.Label, VerticalAlignment = VerticalAlignment.Center, FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = port.Label };
        ShaderUiTheme.ThemeText(caption, secondary: true);
        row.Children.Add(caption);
        var sourceLabel = new TextBlock
        {
            Text = "← " + (source is null ? "未知节点" : NodeLabel(source)), VerticalAlignment = VerticalAlignment.Center,
            FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 4, 0),
            ToolTip = "已连接，点击右侧按钮断开"
        };
        ShaderUiTheme.ThemeText(sourceLabel);
        Grid.SetColumn(sourceLabel, 1);
        row.Children.Add(sourceLabel);
        var unlink = new Button
        {
            Content = new SymbolIcon { Symbol = SymbolRegular.LinkDismiss24, FontSize = 13 }, Width = 24, Height = 24,
            Padding = new Thickness(0), BorderThickness = new Thickness(0), Background = Brushes.Transparent,
            Focusable = false, ToolTip = $"断开 {port.Label}"
        };
        ShaderUiTheme.UseTheme(unlink, Control.ForegroundProperty, "TextFillColorSecondaryBrush", Color.FromRgb(168, 181, 203));
        unlink.Click += (_, e) =>
        {
            e.Handled = true;
            _links.RemoveAll(l => l.ToNode == node.Id && string.Equals(l.ToPort, port.Id, StringComparison.OrdinalIgnoreCase));
            HintText.Text = $"已断开 {port.Label}。";
            RenderGraph();
        };
        Grid.SetColumn(unlink, 2);
        row.Children.Add(unlink);
        return row;
    }

    private FrameworkElement CreateScalarEditor(ShaderNode node, string key, Func<float> getter, Action<float> setter,
        float min, float max, double boxWidth, bool inline, Dictionary<(string Node, string Key), List<Action<object?>>> registry)
    {
        var box = new TextBox
        {
            Width = boxWidth, Text = getter().ToString("0.###", CultureInfo.InvariantCulture),
            VerticalAlignment = VerticalAlignment.Center, ToolTip = inline ? "未连接时使用此数值" : null
        };
        ShaderUiTheme.ThemeInput(box);
        var syncing = false;
        box.TextChanged += (_, _) =>
        {
            if (syncing) return;
            if (!float.TryParse(box.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)) return;
            setter(Math.Clamp(value, min, max));
            NotifyFieldChanged(node, key, box);
        };
        box.LostFocus += (_, _) =>
        {
            if (float.TryParse(box.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
            {
                setter(Math.Clamp(value, min, max));
                NotifyFieldChanged(node, key, box);
            }
            Refresh(null);
        };
        void Refresh(object? source)
        {
            if (ReferenceEquals(box, source) || box.IsKeyboardFocused) return;
            var text = getter().ToString("0.###", CultureInfo.InvariantCulture);
            if (box.Text == text) return;
            syncing = true;
            try { box.Text = text; }
            finally { syncing = false; }
        }
        RegisterField(registry, node, key, Refresh);
        return box;
    }

    private FrameworkElement CreateColorEditor(ShaderNode node, string key, Func<ColorValue> getter, Action<ColorValue> setter,
        double boxWidth, bool showSwatch, bool inline, Dictionary<(string Node, string Key), List<Action<object?>>> registry)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        Border? swatch = null;
        if (showSwatch)
        {
            swatch = new Border
            {
                Width = 18, Height = 18, CornerRadius = new CornerRadius(4), Margin = new Thickness(0, 0, 6, 0),
                BorderThickness = new Thickness(1), VerticalAlignment = VerticalAlignment.Center,
                Background = new SolidColorBrush(ShaderUiTheme.ToMediaColor(getter()))
            };
            ShaderUiTheme.UseTheme(swatch, Border.BorderBrushProperty, "ControlStrokeColorDefaultBrush", Color.FromRgb(66, 80, 100));
            panel.Children.Add(swatch);
            swatch.Cursor = Cursors.Hand;
            swatch.ToolTip = "点击打开颜色选择器";
            swatch.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                ColorPickerPopup? picker = null;
                picker = new ColorPickerPopup(getter(), value =>
                {
                    setter(value);
                    NotifyFieldChanged(node, key, picker);
                })
                {
                    PlacementTarget = swatch,
                    IsOpen = true
                };
            };
        }
        var box = new TextBox
        {
            Width = boxWidth, Text = ShaderUiTheme.ToHex(getter()), VerticalAlignment = VerticalAlignment.Center,
            ToolTip = inline ? "未连接时使用此颜色" : null
        };
        ShaderUiTheme.ThemeInput(box);
        var syncing = false;
        box.TextChanged += (_, _) =>
        {
            if (syncing) return;
            if (!ShaderUiTheme.TryParseHex(box.Text, out var parsed)) return;
            setter(parsed);
            if (swatch is not null) swatch.Background = new SolidColorBrush(ShaderUiTheme.ToMediaColor(parsed));
            NotifyFieldChanged(node, key, box);
        };
        box.LostFocus += (_, _) => Refresh(null);
        void Refresh(object? source)
        {
            var current = getter();
            if (swatch is not null) swatch.Background = new SolidColorBrush(ShaderUiTheme.ToMediaColor(current));
            if (ReferenceEquals(box, source) || box.IsKeyboardFocused) return;
            var text = ShaderUiTheme.ToHex(current);
            if (box.Text == text) return;
            syncing = true;
            try { box.Text = text; }
            finally { syncing = false; }
        }
        RegisterField(registry, node, key, Refresh);
        panel.Children.Add(box);
        return panel;
    }

    private FrameworkElement BuildValueField(ShaderNode node, string label, bool inline, Dictionary<(string Node, string Key), List<Action<object?>>> registry)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = inline ? new Thickness(0, 5, 0, 0) : new Thickness(0, 0, 0, 8) };
        var caption = new TextBlock { Text = label, Width = inline ? 48 : 80, VerticalAlignment = VerticalAlignment.Center, FontSize = 11 };
        ShaderUiTheme.ThemeText(caption, secondary: true);
        row.Children.Add(caption);
        row.Children.Add(CreateScalarEditor(node, "Value", () => node.Value, v => node.Value = v, -10f, 10f,
            inline ? 108 : 92, inline, registry));
        return row;
    }

    private FrameworkElement BuildColorField(ShaderNode node, bool second, string label, bool inline, Dictionary<(string Node, string Key), List<Action<object?>>> registry)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = inline ? new Thickness(0, 5, 0, 0) : new Thickness(0, 0, 0, 8) };
        var caption = new TextBlock { Text = label, Width = inline ? 48 : 80, VerticalAlignment = VerticalAlignment.Center, FontSize = 11 };
        ShaderUiTheme.ThemeText(caption, secondary: true);
        row.Children.Add(caption);
        row.Children.Add(CreateColorEditor(node, second ? "Color2" : "Color",
            () => second ? node.Color2 : node.Color,
            v => { if (second) node.Color2 = v; else node.Color = v; },
            inline ? 108 : 92, showSwatch: true, inline, registry));
        return row;
    }

    private static bool IsEditingControl(DependencyObject? source)
    {
        for (var current = source; current is not null; current = current is Visual or System.Windows.Media.Media3D.Visual3D
                     ? VisualTreeHelper.GetParent(current) : LogicalTreeHelper.GetParent(current))
        {
            if (current is TextBoxBase or ComboBox or ComboBoxItem or ColorCurveEditor) return true;
        }
        return false;
    }

    private void OnInputRowClick(ShaderNode node, ShaderPortSpec input, ShaderLink? link, MouseButtonEventArgs e)
    {
        if (IsEditingControl(e.OriginalSource as DependencyObject)) return;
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
            _linkPreview.Stroke = new SolidColorBrush(PortAccent(ShaderNodeCatalog.OutputKind(_dragLinkFrom.Type), true));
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
        var targetPort = ShaderNodeCatalog.Inputs(to.Type, _isRenderer)
            .FirstOrDefault(p => string.Equals(p.Id, port, StringComparison.OrdinalIgnoreCase));
        if (targetPort is null) { HintText.Text = "目标输入端口不存在。"; _pendingSource = null; return; }
        var outputKind = ShaderNodeCatalog.OutputKind(from.Type);
        if (targetPort.Kind != outputKind)
        {
            HintText.Text = $"端口类型不匹配：{NodeLabel(from)} 输出{KindName(outputKind)}，"
                + $"{NodeLabel(to)} 的“{targetPort.Label}”需要{KindName(targetPort.Kind)}。";
            _pendingSource = null;
            RenderGraph();
            return;
        }
        _links.RemoveAll(l => l.ToNode == to.Id && string.Equals(l.ToPort, targetPort.Id, StringComparison.OrdinalIgnoreCase));
        _links.Add(new ShaderLink { FromNode = from.Id, ToNode = to.Id, ToPort = targetPort.Id });
        HintText.Text = $"已连接 {NodeLabel(from)} → {(to.Type == ShaderNodeType.Output ? targetPort.Label : NodeLabel(to) + "." + targetPort.Label)}。";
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
            _dragNode = null;
            GraphCanvas.ReleaseMouseCapture();
            HintText.Text = "已取消连接。";
            RenderGraph();
            e.Handled = true;
        }
        else if (e.Key == Key.Delete && !IsEditingControl(e.OriginalSource as DependencyObject) && _selected is not null)
        {
            RemoveNode(_selected);
            e.Handled = true;
        }
    }

    private void SelectNode(ShaderNode node)
    {
        _selected = node;
        foreach (var pair in _nodeBorders)
        {
            ApplyNodeBorder(pair.Value, pair.Key == node.Id);
            Panel.SetZIndex(pair.Value, pair.Key == node.Id ? 10 : 1);
        }
        UpdateInspector();
    }

    private double EstimateNodeHeight(ShaderNodeType type)
    {
        var def = ShaderNodeCatalog.Get(type);
        var ports = ShaderNodeCatalog.Inputs(type, _isRenderer).Count;
        var fields = (def.HasValueField ? 1 : 0) + (def.HasColorField ? 1 : 0) + (def.HasColor2Field ? 1 : 0);
        return 42 + (type == ShaderNodeType.Output ? 0 : 30) + ports * 28 + fields * 30 + (def.HasCurveEditor ? 24 : 0) + 18;
    }

    private Point NextSpawnPoint(ShaderNodeType type)
    {
        var height = EstimateNodeHeight(type);
        for (var attempt = 0; attempt < 200; attempt++)
        {
            var index = _spawnIndex + attempt;
            var x = 24 + (index % 4) * 224;
            var y = 24 + (index / 4) * 150;
            var candidate = new Rect(x, y, 200, height);
            if (!_nodes.Any(n => new Rect(n.X, n.Y, 200, EstimateNodeHeight(n.Type)).IntersectsWith(candidate)))
                return new Point(x, y);
        }
        return new Point(24 + (_spawnIndex % 4) * 224, 24 + (_spawnIndex / 4) * 150);
    }

    private void AddNode(ShaderNodeType type)
    {
        var def = ShaderNodeCatalog.Get(type);
        var position = NextSpawnPoint(type);
        var node = new ShaderNode
        {
            Type = type,
            X = (float)position.X,
            Y = (float)position.Y,
            Value = def.DefaultValue
        };
        _spawnIndex++;
        _nodes.Add(node);
        _selected = node;
        _pendingSource = null;
        HintText.Text = $"已添加{def.Label}节点。";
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
        _shader.Curve = _curve;
        if (_isRenderer)
        {
            _shader.Brightness = _rendererBrightness;
            _shader.Contrast = _rendererContrast;
            _shader.Saturation = _rendererSaturation;
            _shader.HueShift = _rendererHueShift;
            _shader.Highlight = _rendererHighlight;
        }
        Saved?.Invoke(this, EventArgs.Empty);
        HintText.Text = "节点图已写回，可在主编辑器保存 3D 包。";
    }
}
