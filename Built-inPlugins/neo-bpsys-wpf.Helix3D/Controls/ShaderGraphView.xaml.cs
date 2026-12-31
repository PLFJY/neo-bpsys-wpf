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
    private string _activeOutputId = "";
    private string _paletteQuery = "";
    private readonly Stack<GraphSnapshot> _undo = new();
    private readonly Stack<GraphSnapshot> _redo = new();
    private readonly List<ShaderNode> _clipboard = new();
    private bool _fieldEditOpen;
    private static readonly ShaderNode RendererSettingsNode = new() { Id = "__renderer__" };
    private const string ImagePortId = "Image";
    private const string NodeDragFormat = "Helix3D.ShaderNodeType";
    private const int MaxShownDiagnostics = 4;
    private RendererShaderStatus? _rendererStatus;
    private bool? _renderedLocalImage;
    private Point _paletteDragStart;
    private bool _paletteDragArmed;
    private static Color ImageAccent => Color.FromRgb(0x7F, 0xD4, 0xFF);

    private sealed record InputPortRef(ShaderNode Node, string Port);
    private sealed record GraphSnapshot(List<ShaderNode> Nodes, List<ShaderLink> Links, string ActiveOutputId);

    /// <summary>Raised after the edited graph has been written back to the shader.</summary>
    public event EventHandler? Saved;

    /// <summary>Raised after an edit so the host can refresh the viewport preview without saving.</summary>
    public event EventHandler? PreviewChanged;

    /// <summary>
    /// 更新状态条显示的编译/管线状态；仅当状态属于当前编辑的渲染器时采用，其他渲染器的状态会被忽略。
    /// </summary>
    /// <param name="status">主编辑器从 <see cref="SceneRenderer.ShaderStatus"/> 推送的最新状态；<see langword="null"/> 表示当前没有可用状态。</param>
    public void UpdateRendererStatus(RendererShaderStatus? status)
    {
        _rendererStatus = status is not null && string.Equals(status.RendererId, _shader.Id, StringComparison.Ordinal)
            ? status
            : null;
        if (!_isRenderer) return;
        if (_renderedLocalImage != IsImageModeLocal)
        {
            RenderGraph();
            return;
        }
        UpdateStatusStrip();
    }

    /// <summary>当前节点图工作副本是否已通过活动输出节点的 Image 端口连入有效颜色来源（与运行时判定规则一致）。</summary>
    private bool IsImageModeLocal
    {
        get
        {
            if (!_isRenderer) return false;
            var output = _nodes.FirstOrDefault(n => n.Id == _activeOutputId && n.Type == ShaderNodeType.Output)
                ?? _nodes.FirstOrDefault(n => n.Type == ShaderNodeType.Output);
            if (output is null) return false;
            var link = ShaderGraphSemantics.FindInputLink(_links, output.Id, ImagePortId);
            if (link is null) return false;
            var source = _nodes.FirstOrDefault(n => n.Id == link.FromNode);
            if (source is null || !ShaderGraphSemantics.IsUsableSource(source, output.Id)) return false;
            return ShaderNodeCatalog.IsCompatible(ShaderNodeCatalog.OutputKind(source.Type), ShaderPortValueKind.Color);
        }
    }

    /// <summary>当前编辑的节点图是否对应场景中的活动渲染器（活动渲染器为空时与实际求值一致，回落到第一个渲染器）。</summary>
    private bool IsActiveRenderer()
    {
        if (!_isRenderer) return false;
        var active = _scene.Renderers.FirstOrDefault(r => r.Id == _scene.ActiveRendererId) ?? _scene.Renderers.FirstOrDefault();
        return active is not null && string.Equals(active.Id, _shader.Id, StringComparison.Ordinal);
    }

    private static readonly Color StatusNeutralForeground = Color.FromRgb(190, 200, 214);
    private static readonly Color StatusAmberForeground = Color.FromRgb(236, 186, 112);
    private static readonly Color StatusGreenForeground = Color.FromRgb(126, 222, 160);
    private static readonly Color StatusRedForeground = Color.FromRgb(255, 130, 130);

    private void UpdateStatusStrip()
    {
        if (!_isRenderer)
        {
            StatusStrip.Visibility = Visibility.Collapsed;
            return;
        }
        StatusStrip.Visibility = Visibility.Visible;
        DiagnosticsPanel.Children.Clear();
        DiagnosticsPanel.Visibility = Visibility.Collapsed;
        var localImage = IsImageModeLocal;
        if (!localImage)
        {
            SetModeBadge("旧模式 · 参数调色", SymbolRegular.Color24, StatusNeutralForeground,
                Color.FromArgb(24, 220, 226, 236), Color.FromArgb(56, 220, 226, 236));
            CompileBadge.Visibility = Visibility.Collapsed;
            SetStatusSummary("旧参数端口与颜色曲线驱动画面；将颜色输出连到“画面”端口可启用逐像素着色。");
            return;
        }
        if (!IsActiveRenderer())
        {
            SetModeBadge("已连接画面输入 · 非当前渲染器", SymbolRegular.ImageSparkle24, ImageAccent,
                Color.FromArgb(40, 127, 212, 255), Color.FromArgb(140, 127, 212, 255));
            CompileBadge.Visibility = Visibility.Collapsed;
            SetStatusSummary("此节点图已连接“画面”端口，但当前不是活动渲染器；设为当前渲染器并保存后才会生效。旧参数端口不参与渲染。");
            return;
        }
        SetModeBadge("画面逐像素着色已启用", SymbolRegular.ImageSparkle24, ImageAccent,
            Color.FromArgb(40, 127, 212, 255), Color.FromArgb(140, 127, 212, 255));
        var status = _rendererStatus;
        if (status is null)
        {
            SetCompileBadge("编辑中…", SymbolRegular.ArrowSync24, StatusAmberForeground,
                Color.FromArgb(34, 236, 186, 112), Color.FromArgb(110, 236, 186, 112));
            SetStatusSummary("正在等待画面着色管线状态…");
            return;
        }
        if (status.IsFailed)
        {
            var retained = status.IsCompiled && status.IsImageMode;
            var summary = string.IsNullOrWhiteSpace(status.FailureSummary) ? "编译失败" : status.FailureSummary;
            SetCompileBadge("编译失败", SymbolRegular.ErrorCircle24, StatusRedForeground,
                Color.FromArgb(40, 255, 99, 99), Color.FromArgb(150, 255, 99, 99));
            SetStatusSummary(retained
                ? summary
                : summary + "（画面逐像素着色尚未生效，请修正诊断中的问题）");
            AppendDiagnostics(status.Diagnostics);
            return;
        }
        if (status.IsPending || !status.IsImageMode)
        {
            SetCompileBadge("编辑中…", SymbolRegular.ArrowSync24, StatusAmberForeground,
                Color.FromArgb(34, 236, 186, 112), Color.FromArgb(110, 236, 186, 112));
            SetStatusSummary(status.IsPending && status.IsImageMode
                ? "节点图修改已提交，约 0.1 秒后自动应用。"
                : "等待画面着色管线应用当前节点图…");
            return;
        }
        if (!status.IsCompiled)
        {
            SetCompileBadge("未生效", SymbolRegular.Info24, StatusNeutralForeground,
                Color.FromArgb(24, 220, 226, 236), Color.FromArgb(56, 220, 226, 236));
            SetStatusSummary("画面着色管线尚未就绪；如刚切换节点图，请稍候片刻。");
            return;
        }
        SetCompileBadge("生效中", SymbolRegular.CheckmarkCircle24, StatusGreenForeground,
            Color.FromArgb(34, 126, 222, 160), Color.FromArgb(120, 126, 222, 160));
        SetStatusSummary("最终画面已按当前节点图逐像素着色。");
    }

    private void SetModeBadge(string text, SymbolRegular icon, Color foreground, Color background, Color border)
    {
        ModeText.Text = text;
        ModeText.Foreground = new SolidColorBrush(foreground);
        ModeIcon.Symbol = icon;
        ModeIcon.Foreground = new SolidColorBrush(foreground);
        ModeBadge.Background = new SolidColorBrush(background);
        ModeBadge.BorderBrush = new SolidColorBrush(border);
        ModeBadge.BorderThickness = new Thickness(1);
    }

    private void SetCompileBadge(string text, SymbolRegular icon, Color foreground, Color background, Color border)
    {
        CompileBadge.Visibility = Visibility.Visible;
        CompileText.Text = text;
        CompileText.Foreground = new SolidColorBrush(foreground);
        CompileIcon.Symbol = icon;
        CompileIcon.Foreground = new SolidColorBrush(foreground);
        CompileBadge.Background = new SolidColorBrush(background);
        CompileBadge.BorderBrush = new SolidColorBrush(border);
        CompileBadge.BorderThickness = new Thickness(1);
    }

    private void SetStatusSummary(string text)
    {
        StatusSummaryText.Text = text;
        StatusSummaryText.ToolTip = string.IsNullOrEmpty(text) ? null : text;
        StatusSummaryText.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void AppendDiagnostics(IReadOnlyList<ShaderCompileDiagnostic>? diagnostics)
    {
        if (diagnostics is null || diagnostics.Count == 0) return;
        DiagnosticsPanel.Visibility = Visibility.Visible;
        var shown = Math.Min(MaxShownDiagnostics, diagnostics.Count);
        var header = new TextBlock
        {
            Text = $"共 {diagnostics.Count} 条诊断，显示前 {shown} 条；点击诊断项可定位到对应节点。",
            FontSize = 10.5, Margin = new Thickness(1, 0, 0, 4), TextTrimming = TextTrimming.CharacterEllipsis,
            ToolTip = $"编译诊断共 {diagnostics.Count} 条；点击带节点的诊断可选中并定位到画布上的对应节点。"
        };
        ShaderUiTheme.ThemeText(header, secondary: true);
        DiagnosticsPanel.Children.Add(header);
        for (var i = 0; i < shown; i++)
            DiagnosticsPanel.Children.Add(BuildDiagnosticButton(i + 1, diagnostics[i]));
    }

    private Button BuildDiagnosticButton(int index, ShaderCompileDiagnostic diagnostic)
    {
        var node = string.IsNullOrEmpty(diagnostic.NodeId)
            ? null
            : _nodes.FirstOrDefault(n => n.Id == diagnostic.NodeId);
        var text = new TextBlock
        {
            Text = $"{index}. {diagnostic.Message}",
            FontSize = 11, VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap,
            ToolTip = diagnostic.Message
        };
        ShaderUiTheme.ThemeText(text, secondary: node is null);
        var icon = new SymbolIcon
        {
            Symbol = node is null ? SymbolRegular.Info24 : SymbolRegular.ErrorCircle24,
            FontSize = 12, VerticalAlignment = VerticalAlignment.Center,
            Foreground = new SolidColorBrush(node is null ? StatusNeutralForeground : StatusRedForeground),
            Margin = new Thickness(0, 0, 6, 0)
        };
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(icon);
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);
        if (node is not null)
        {
            var locate = new TextBlock { Text = "定位", FontSize = 10.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
            ShaderUiTheme.ThemeText(locate, secondary: true);
            Grid.SetColumn(locate, 2);
            grid.Children.Add(locate);
        }
        var button = new Button
        {
            Style = (Style)FindResource("DiagnosticButton"),
            Content = grid,
            ToolTip = node is null
                ? diagnostic.Message + "\n该诊断未关联画布上的节点。"
                : diagnostic.Message + $"\n点击定位并选中“{NodeLabel(node)}”节点。"
        };
        button.Click += (_, _) => LocateDiagnosticNode(diagnostic);
        return button;
    }

    private void LocateDiagnosticNode(ShaderCompileDiagnostic diagnostic)
    {
        var node = string.IsNullOrEmpty(diagnostic.NodeId)
            ? null
            : _nodes.FirstOrDefault(n => n.Id == diagnostic.NodeId);
        if (node is null)
        {
            HintText.Text = "该诊断未关联画布上的节点，请检查节点图连线或参数。";
            return;
        }
        SelectNode(node);
        BringNodeIntoView(node);
        InspectorScroll?.ScrollToTop();
        HintText.Text = $"已定位到诊断节点：{NodeLabel(node)}。";
        FlashNode(node);
    }

    private async void FlashNode(ShaderNode node)
    {
        if (!_nodeBorders.TryGetValue(node.Id, out var border)) return;
        border.BorderBrush = new SolidColorBrush(Color.FromRgb(255, 176, 82));
        border.BorderThickness = new Thickness(3);
        try { await Task.Delay(900); } catch { return; }
        if (!IsLoaded) return;
        if (_nodeBorders.TryGetValue(node.Id, out var current) && ReferenceEquals(current, border))
            ApplyNodeBorder(border, node == _selected);
    }

    private void BringNodeIntoView(ShaderNode node)
    {
        if (!_nodeBorders.TryGetValue(node.Id, out var border)) return;
        var viewWidth = GraphScroll.ActualWidth;
        var viewHeight = GraphScroll.ActualHeight;
        if (viewWidth <= 0 || viewHeight <= 0) return;
        var width = border.ActualWidth > 0 ? border.ActualWidth : node.Type == ShaderNodeType.Comment ? Math.Max(160, node.Width) : 200;
        var height = border.ActualHeight > 0 ? border.ActualHeight : EstimateNodeHeight(node.Type);
        var left = node.X * _zoom + GraphPan.X;
        var top = node.Y * _zoom + GraphPan.Y;
        var right = left + width * _zoom;
        var bottom = top + height * _zoom;
        const double margin = 24;
        if (left >= margin && top >= margin && right <= viewWidth - margin && bottom <= viewHeight - margin) return;
        GraphPan.X = viewWidth / 2 - (node.X + width / 2) * _zoom;
        GraphPan.Y = viewHeight / 2 - (node.Y + height / 2) * _zoom;
    }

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
        _activeOutputId = shader.ActiveOutputNodeId ?? "";
        _curve = CloneCurve(shader.Curve);
        _nodes = shader.Nodes.Select(CloneNode).ToList();
        _links = shader.Links.Select(l => new ShaderLink { FromNode = l.FromNode, ToNode = l.ToNode, ToPort = l.ToPort }).ToList();
        if (_nodes.Count == 0) _nodes.Add(new ShaderNode { Type = ShaderNodeType.Output, X = 550, Y = 120 });
        if (_nodes.All(n => n.Type != ShaderNodeType.Output))
            _nodes.Add(new ShaderNode { Type = ShaderNodeType.Output, X = 550, Y = 120 });
        if (string.IsNullOrEmpty(_activeOutputId) || !_nodes.Any(n => n.Type == ShaderNodeType.Output && n.Id == _activeOutputId))
            _activeOutputId = _nodes.First(n => n.Type == ShaderNodeType.Output).Id;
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
        GraphCanvas.PreviewMouseDown += (_, _) => { if (!IsEditingControl(Mouse.DirectlyOver as DependencyObject)) Focus(); };
        Loaded += (_, _) =>
        {
            _selected = _nodes.FirstOrDefault(n => n.Type == ShaderNodeType.Output && n.Id == _activeOutputId)
                ?? _nodes.FirstOrDefault(n => n.Type == ShaderNodeType.Output) ?? _nodes[0];
            RenderGraph();
        };
    }

    private static ShaderNode CloneNode(ShaderNode n) => new()
    {
        Id = n.Id, Type = n.Type, X = n.X, Y = n.Y, Value = n.Value,
        Color = new ColorValue(n.Color.R, n.Color.G, n.Color.B, n.Color.A),
        Color2 = new ColorValue(n.Color2.R, n.Color2.G, n.Color2.B, n.Color2.A),
        InputValues = new Dictionary<string, float>(n.InputValues, StringComparer.OrdinalIgnoreCase),
        InputColors = new Dictionary<string, ColorValue>(n.InputColors, StringComparer.OrdinalIgnoreCase),
        Curve = n.Curve is null ? null : CloneCurve(n.Curve),
        Text = n.Text ?? "", Width = n.Width, Height = n.Height
    };

    private static ShaderLink CloneLink(ShaderLink l) => new() { FromNode = l.FromNode, ToNode = l.ToNode, ToPort = l.ToPort };

    private static string NewId() => Guid.NewGuid().ToString("N");

    private GraphSnapshot CaptureSnapshot() =>
        new(_nodes.Select(CloneNode).ToList(), _links.Select(CloneLink).ToList(), _activeOutputId);

    private void PushUndo()
    {
        _undo.Push(CaptureSnapshot());
        _redo.Clear();
    }

    private void BeginFieldEdit()
    {
        if (_fieldEditOpen) return;
        _fieldEditOpen = true;
        PushUndo();
    }

    private void EndFieldEdit() => _fieldEditOpen = false;

    private void RestoreSnapshot(GraphSnapshot snapshot)
    {
        _nodes.Clear();
        _nodes.AddRange(snapshot.Nodes.Select(CloneNode));
        _links.Clear();
        _links.AddRange(snapshot.Links.Select(CloneLink));
        _activeOutputId = snapshot.ActiveOutputId;
        _pendingSource = null;
        _dragLinkFrom = null;
        _dragNode = null;
        if (_selected is null || !_nodes.Any(n => n.Id == _selected.Id))
            _selected = _nodes.FirstOrDefault(n => n.Type == ShaderNodeType.Output) ?? _nodes.FirstOrDefault();
        else
            _selected = _nodes.First(n => n.Id == _selected.Id);
        RenderGraph();
        ApplyLive();
    }

    private void OnUndo(object? sender, RoutedEventArgs e)
    {
        if (_undo.Count == 0) { HintText.Text = "没有可撤销的操作。"; return; }
        _redo.Push(CaptureSnapshot());
        RestoreSnapshot(_undo.Pop());
        HintText.Text = "已撤销。";
    }

    private void OnRedo(object? sender, RoutedEventArgs e)
    {
        if (_redo.Count == 0) { HintText.Text = "没有可重做的操作。"; return; }
        _undo.Push(CaptureSnapshot());
        RestoreSnapshot(_redo.Pop());
        HintText.Text = "已重做。";
    }

    /// <summary>Writes the current graph into the shader and asks the host to refresh its preview.</summary>
    private void ApplyLive()
    {
        _shader.ActiveOutputNodeId = _activeOutputId;
        _shader.Nodes = _nodes.Select(CloneNode).ToList();
        _shader.Links = _links.Select(CloneLink).ToList();
        _shader.Curve = CloneCurve(_curve);
        if (_isRenderer)
        {
            _shader.Brightness = _rendererBrightness;
            _shader.Contrast = _rendererContrast;
            _shader.Saturation = _rendererSaturation;
            _shader.HueShift = _rendererHueShift;
            _shader.Highlight = _rendererHighlight;
        }
        ShaderGraphRuntime.Sanitize(_shader, _isRenderer);
        PreviewChanged?.Invoke(this, EventArgs.Empty);
    }

    private void CopySelected()
    {
        if (_selected is null)
        {
            HintText.Text = "请先点击一个节点。";
            return;
        }
        _clipboard.Clear();
        _clipboard.Add(CloneNode(_selected));
        HintText.Text = $"已复制 {NodeLabel(_selected)}。";
    }

    private void PasteClipboard()
    {
        if (_clipboard.Count == 0)
        {
            HintText.Text = "剪贴板为空。";
            return;
        }
        PushUndo();
        var added = new List<ShaderNode>();
        foreach (var source in _clipboard)
        {
            var copy = CloneNode(source);
            copy.Id = NewId();
            if (source.Type == ShaderNodeType.Comment)
            {
                copy.X += 24;
                copy.Y += 24;
            }
            else
            {
                var position = NextSpawnPoint(copy.Type);
                copy.X = (float)position.X;
                copy.Y = (float)position.Y;
            }
            _nodes.Add(copy);
            added.Add(copy);
        }
        _selected = added[^1];
        HintText.Text = $"已粘贴 {added.Count} 个节点。";
        RenderGraph();
        ApplyLive();
    }

    private void DuplicateSelected()
    {
        if (_selected is null)
        {
            HintText.Text = "请先点击一个节点。";
            return;
        }
        PushUndo();
        var source = _selected;
        var copy = CloneNode(source);
        copy.Id = NewId();
        if (source.Type == ShaderNodeType.Comment)
        {
            copy.X += 24;
            copy.Y += 24;
        }
        else
        {
            var position = NextSpawnPoint(copy.Type);
            copy.X = (float)position.X;
            copy.Y = (float)position.Y;
        }
        _nodes.Add(copy);
        _selected = copy;
        HintText.Text = $"已复制并选中 {NodeLabel(copy)} 节点。";
        RenderGraph();
        ApplyLive();
    }

    private void OnDuplicateSelected(object sender, RoutedEventArgs e) => DuplicateSelected();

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
        if (!string.IsNullOrWhiteSpace(_paletteQuery))
        {
            var query = _paletteQuery.Trim();
            definitions = definitions.Where(d =>
                d.Label.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                d.Category.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                d.Description.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
            if (definitions.Count == 0)
            {
                var empty = new TextBlock { Text = "没有匹配的节点。", FontSize = 11, Margin = new Thickness(2, 8, 0, 0), TextWrapping = TextWrapping.Wrap };
                ShaderUiTheme.ThemeText(empty, secondary: true);
                PalettePanel.Children.Add(empty);
                return;
            }
        }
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
                button.PreviewMouseLeftButtonDown += (_, e) =>
                {
                    _paletteDragArmed = true;
                    _paletteDragStart = e.GetPosition(this);
                };
                button.PreviewMouseLeftButtonUp += (_, _) => _paletteDragArmed = false;
                button.PreviewMouseMove += (_, e) => OnPaletteMouseMove(def.Type, button, e);
                grid.Children.Add(button);
            }
            PalettePanel.Children.Add(grid);
        }
    }

    private void OnPaletteMouseMove(ShaderNodeType type, Button source, MouseEventArgs e)
    {
        if (!_paletteDragArmed || e.LeftButton != MouseButtonState.Pressed)
        {
            _paletteDragArmed = false;
            return;
        }
        var current = e.GetPosition(this);
        if (Math.Abs(current.X - _paletteDragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(current.Y - _paletteDragStart.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }
        _paletteDragArmed = false;
        try
        {
            DragDrop.DoDragDrop(source, new DataObject(NodeDragFormat, (int)type), DragDropEffects.Copy);
        }
        catch (InvalidOperationException)
        {
            // 拖放被系统中断时忽略，节点仍可通过点击面板项添加。
        }
    }

    private void OnGraphDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(NodeDragFormat) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnGraphDrop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(NodeDragFormat)) return;
        if (e.Data.GetData(NodeDragFormat) is not int raw || !Enum.IsDefined(typeof(ShaderNodeType), raw)) return;
        var type = (ShaderNodeType)raw;
        var point = e.GetPosition(GraphCanvas);
        var viewWidth = GraphScroll.ActualWidth;
        var viewHeight = GraphScroll.ActualHeight;
        double x = point.X - 100, y = point.Y - 18;
        if (viewWidth > 0 && viewHeight > 0)
        {
            var minX = (10 - GraphPan.X) / _zoom;
            var maxX = (viewWidth - 210 - GraphPan.X) / _zoom;
            var minY = (10 - GraphPan.Y) / _zoom;
            var maxY = (viewHeight - 60 - GraphPan.Y) / _zoom;
            if (maxX >= minX) x = Math.Clamp(x, minX, maxX);
            if (maxY >= minY) y = Math.Clamp(y, minY, maxY);
        }
        AddNode(type, new Point(x, y));
        e.Handled = true;
    }

    private void OnPaletteSearchChanged(object sender, TextChangedEventArgs e)
    {
        _paletteQuery = PaletteSearch.Text ?? "";
        BuildPalette();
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

    private static Color PortAccent(ShaderPortValueKind kind, bool active) => kind switch
    {
        ShaderPortValueKind.Color => active ? Color.FromRgb(255, 184, 107) : Color.FromRgb(190, 135, 78),
        ShaderPortValueKind.Any => active ? Color.FromRgb(198, 170, 255) : Color.FromRgb(140, 120, 190),
        _ => active ? Color.FromRgb(121, 214, 190) : Color.FromRgb(86, 146, 134)
    };

    private static string KindName(ShaderPortValueKind kind) => kind switch
    {
        ShaderPortValueKind.Color => "颜色",
        ShaderPortValueKind.Any => "任意类型",
        _ => "数值"
    };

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
        ApplyLive();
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
            if (!_byId.TryGetValue(link.FromNode, out var from) || from.Type is ShaderNodeType.Output or ShaderNodeType.Comment) continue;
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
            var nodeWidth = node.Type == ShaderNodeType.Comment ? Math.Max(160, node.Width) : 200;
            var border = new Border
            {
                Width = nodeWidth, MinHeight = node.Type == ShaderNodeType.Comment ? Math.Max(60, node.Height) : 0d,
                CornerRadius = new CornerRadius(9), Padding = new Thickness(10, 8, 10, 9),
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
        _renderedLocalImage = IsImageModeLocal;
        UpdateStatusStrip();
    }

    private void FitCanvasToNodes()
    {
        if (_nodeBorders.Count == 0) return;
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        foreach (var (id, border) in _nodeBorders)
        {
            if (!_byId.TryGetValue(id, out var node)) continue;
            var width = border.ActualWidth > 0 ? border.ActualWidth : node.Type == ShaderNodeType.Comment ? Math.Max(160, node.Width) : 200;
            var height = border.ActualHeight > 0 ? border.ActualHeight : node.Type == ShaderNodeType.Comment ? Math.Max(60, node.Height) : 120;
            minX = Math.Min(minX, node.X);
            minY = Math.Min(minY, node.Y);
            maxX = Math.Max(maxX, node.X + width);
            maxY = Math.Max(maxY, node.Y + height);
        }
        var viewportWidth = GraphScroll.ActualWidth;
        var viewportHeight = GraphScroll.ActualHeight;
        if (viewportWidth <= 0 || viewportHeight <= 0) return;
        const double padding = 36;
        var spanX = Math.Max(1, maxX - minX);
        var spanY = Math.Max(1, maxY - minY);
        _zoom = Math.Clamp(Math.Min((viewportWidth - padding * 2) / spanX, (viewportHeight - padding * 2) / spanY), 0.35, 1.3);
        GraphZoom.ScaleX = _zoom;
        GraphZoom.ScaleY = _zoom;
        GraphPan.X = padding - minX * _zoom + Math.Max(0, (viewportWidth - padding * 2 - spanX * _zoom) / 2);
        GraphPan.Y = padding - minY * _zoom + Math.Max(0, (viewportHeight - padding * 2 - spanY * _zoom) / 2);
        HintText.Text = "已适配所有节点到画布。";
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
            ? (_isRenderer
                ? (IsImageModeLocal
                    ? "画面逐像素着色已启用：“画面”端口决定最终颜色，旧参数端口不参与渲染。"
                    : "画面渲染器的最终输出。将颜色输出连到“画面”端口可启用逐像素着色；未连接时由下方旧参数端口调色。")
                : "最终材质输出，包含 6 个通道。")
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

        var ports = OrderedPorts(node);
        var isRendererOutput = _isRenderer && node.Type == ShaderNodeType.Output;
        var imageModeLocal = isRendererOutput && IsImageModeLocal;
        if (ports.Count > 0)
        {
            var section = new TextBlock
            {
                Text = node.Type == ShaderNodeType.Output ? "输出通道" : "输入端口",
                Style = (Style)FindResource("SectionLabel"),
                Margin = new Thickness(2, hasNodeFields ? 8 : 0, 0, 6)
            };
            InspectorParams.Children.Add(section);
            var legacyNoteAdded = false;
            foreach (var port in ports)
            {
                if (isRendererOutput && string.Equals(port.Id, ImagePortId, StringComparison.OrdinalIgnoreCase))
                {
                    var imageLink = ShaderGraphSemantics.FindInputLink(_links, node.Id, port.Id);
                    InspectorParams.Children.Add(BuildImageInspectorRow(node, port, imageLink, imageModeLocal));
                    continue;
                }
                if (imageModeLocal && !legacyNoteAdded)
                {
                    var legacyNote = new TextBlock
                    {
                        Text = "旧参数端口（不生效）：以下端口与控件保留，但当前不参与渲染。",
                        FontSize = 10.5, TextWrapping = TextWrapping.Wrap, LineHeight = 15,
                        Margin = new Thickness(1, 0, 0, 6)
                    };
                    ShaderUiTheme.ThemeText(legacyNote, secondary: true);
                    InspectorParams.Children.Add(legacyNote);
                    legacyNoteAdded = true;
                }
                var link = _links.FirstOrDefault(l => l.ToNode == node.Id && string.Equals(l.ToPort, port.Id, StringComparison.OrdinalIgnoreCase));
                var row = link is null ? BuildPortEditorRow(node, port) : BuildConnectedRow(node, port, link);
                if (imageModeLocal)
                {
                    row.Opacity = 0.45;
                    row.ToolTip = "Image 模式已启用：此旧参数端口不参与渲染。断开“画面”连线后可恢复使用。";
                }
                InspectorParams.Children.Add(row);
            }
        }
        if (_isRenderer && node.Type == ShaderNodeType.Image && !IsImageNodeConnected(node, out _))
            AppendImageNodeHelper(node);

        if (def.HasTextEditor || def.HasSizeFields)
        {
            InspectorParams.Children.Add(new TextBlock
            {
                Text = "注释内容", Style = (Style)FindResource("SectionLabel"),
                Margin = new Thickness(2, hasNodeFields || ports.Count > 0 ? 8 : 0, 0, 6)
            });
            AppendCommentEditors(node, InspectorParams, inspector: true);
        }

        if (node.Type == ShaderNodeType.Output && _nodes.Count(n => n.Type == ShaderNodeType.Output) > 1)
        {
            var isActive = node.Id == _activeOutputId;
            var activeButton = new Button
            {
                Content = isActive ? "当前生效的输出节点" : "设为当前输出节点",
                IsEnabled = !isActive, HorizontalAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(10, 6, 10, 6), Margin = new Thickness(0, 4, 0, 4),
                ToolTip = "多输出节点图中，只有当前输出节点会驱动最终表面或画面。"
            };
            ShaderUiTheme.UseTheme(activeButton, Control.BackgroundProperty, "ControlFillColorSecondaryBrush", Color.FromRgb(46, 56, 72));
            ShaderUiTheme.UseTheme(activeButton, Control.ForegroundProperty, "TextFillColorPrimaryBrush", Color.FromRgb(238, 243, 250));
            activeButton.Click += (_, _) =>
            {
                PushUndo();
                _activeOutputId = node.Id;
                HintText.Text = $"已将 {NodeLabel(node)} 设为当前输出节点。";
                RenderGraph();
                ApplyLive();
            };
            InspectorParams.Children.Add(activeButton);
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
                Text = "本节点使用独立的颜色曲线；新建节点时初始为当前共享曲线。",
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
                node.Curve ??= CloneCurve(_curve);
                if (Window.GetWindow(this) is { } owner) new ColorCurveWindow(node.Curve, owner).ShowDialog();
                ApplyLive();
                HintText.Text = "已更新本节点的颜色曲线。";
            };
            InspectorParams.Children.Add(curveButton);
            var resetButton = new Button
            {
                Content = "改用共享曲线", HorizontalAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 0, 0, 6),
                ToolTip = "丢弃本节点的独立曲线，跟随节点图共享曲线"
            };
            ShaderUiTheme.UseTheme(resetButton, Control.BackgroundProperty, "ControlFillColorSecondaryBrush", Color.FromRgb(46, 56, 72));
            ShaderUiTheme.UseTheme(resetButton, Control.ForegroundProperty, "TextFillColorPrimaryBrush", Color.FromRgb(238, 243, 250));
            resetButton.Click += (_, _) =>
            {
                PushUndo();
                node.Curve = null;
                UpdateInspector();
                ApplyLive();
                HintText.Text = "本节点已改用共享颜色曲线。";
            };
            InspectorParams.Children.Add(resetButton);
        }

        if (_isRenderer && node.Type == ShaderNodeType.Output) AppendRendererGlobals();
    }

    private List<ShaderPortSpec> OrderedPorts(ShaderNode node)
    {
        var ports = ShaderNodeCatalog.Inputs(node.Type, _isRenderer).ToList();
        if (_isRenderer && node.Type == ShaderNodeType.Output)
        {
            var image = ports.FirstOrDefault(p => string.Equals(p.Id, ImagePortId, StringComparison.OrdinalIgnoreCase));
            if (image is not null)
            {
                ports.Remove(image);
                ports.Insert(0, image);
            }
        }
        return ports;
    }

    private bool IsImageNodeConnected(ShaderNode node, out ShaderNode? output)
    {
        output = null;
        foreach (var link in _links)
        {
            if (link.FromNode != node.Id || !string.Equals(link.ToPort, ImagePortId, StringComparison.OrdinalIgnoreCase)) continue;
            var target = _nodes.FirstOrDefault(n => n.Id == link.ToNode && n.Type == ShaderNodeType.Output);
            if (target is null) continue;
            output = target;
            return true;
        }
        return false;
    }

    private FrameworkElement BuildImageModeNote()
    {
        var note = new TextBlock
        {
            Text = "旧参数端口（不生效，不参与渲染）",
            FontSize = 10, Margin = new Thickness(1, 0, 0, 3),
            TextWrapping = TextWrapping.Wrap,
            ToolTip = "画面逐像素着色已启用：以下旧参数端口与控件仍保留，但不再影响最终画面。断开“画面”连线即可恢复旧模式。"
        };
        ShaderUiTheme.ThemeText(note, secondary: true);
        return note;
    }

    private FrameworkElement BuildImageInputRow(ShaderNode node, ShaderPortSpec input, ShaderLink? link, bool imageMode)
    {
        ShaderNode? source = null;
        if (link is not null) _byId.TryGetValue(link.FromNode, out source);
        var frame = new Border
        {
            Height = 30, CornerRadius = new CornerRadius(5), Padding = new Thickness(5, 2, 6, 2),
            Margin = new Thickness(0, 0, 0, 5), Tag = new InputPortRef(node, input.Id), Cursor = Cursors.Hand,
            Background = new SolidColorBrush(Color.FromArgb(imageMode ? (byte)58 : (byte)32, ImageAccent.R, ImageAccent.G, ImageAccent.B)),
            BorderBrush = new SolidColorBrush(imageMode ? ImageAccent : Color.FromArgb(130, ImageAccent.R, ImageAccent.G, ImageAccent.B)),
            BorderThickness = new Thickness(imageMode ? 1.5 : 1),
            ToolTip = imageMode
                ? "“画面”端口已连接：当前画面按节点图逐像素着色，下方旧参数端口不参与渲染。"
                : "“画面”端口：连入任意颜色输出后启用画面逐像素着色，下方旧参数端口不再参与渲染。"
        };
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var portDot = new Ellipse
        {
            Width = 10, Height = 10, StrokeThickness = 1.5, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 5, 0), Fill = new SolidColorBrush(ImageAccent), Stroke = new SolidColorBrush(ImageAccent)
        };
        grid.Children.Add(portDot);
        _inputAnchors[(node.Id, input.Id)] = portDot;
        var icon = new SymbolIcon
        {
            Symbol = SymbolRegular.ImageSparkle24, FontSize = 12, Foreground = new SolidColorBrush(ImageAccent),
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0)
        };
        Grid.SetColumn(icon, 1);
        grid.Children.Add(icon);
        var label = new TextBlock
        {
            Text = source is not null ? $"画面 ← {NodeLabel(source)}" : "画面 · 逐像素着色",
            FontSize = 11, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            ToolTip = source is not null ? $"已连接来源：{NodeLabel(source)}。" : "拖任意颜色输出到此，或点击此行选择来源节点。"
        };
        ShaderUiTheme.ThemeText(label);
        Grid.SetColumn(label, 2);
        grid.Children.Add(label);
        if (link is not null)
        {
            var unlink = new Button
            {
                Content = new SymbolIcon { Symbol = SymbolRegular.LinkDismiss24, FontSize = 12 },
                Width = 22, Height = 22, Padding = new Thickness(0), BorderThickness = new Thickness(0),
                Background = Brushes.Transparent, Focusable = false,
                ToolTip = "断开 画面连线，恢复旧参数端口调色"
            };
            ShaderUiTheme.UseTheme(unlink, Control.ForegroundProperty, "TextFillColorSecondaryBrush", Color.FromRgb(168, 181, 203));
            unlink.Click += (_, e) =>
            {
                e.Handled = true;
                DisconnectPort(node, input);
            };
            Grid.SetColumn(unlink, 3);
            grid.Children.Add(unlink);
        }
        else
        {
            var state = new TextBlock
            {
                Text = "未连接", FontSize = 10, VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(4, 0, 0, 0),
                Foreground = new SolidColorBrush(Color.FromRgb(160, 174, 196))
            };
            Grid.SetColumn(state, 3);
            grid.Children.Add(state);
        }
        frame.Child = grid;
        frame.MouseLeftButtonUp += (_, e) => OnInputRowClick(node, input, link, e);
        return frame;
    }

    private FrameworkElement BuildImageInspectorRow(ShaderNode node, ShaderPortSpec port, ShaderLink? link, bool imageMode)
    {
        ShaderNode? source = null;
        if (link is not null) _byId.TryGetValue(link.FromNode, out source);
        var panel = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
        var header = new StackPanel { Orientation = Orientation.Horizontal };
        header.Children.Add(new SymbolIcon
        {
            Symbol = SymbolRegular.ImageSparkle24, FontSize = 13, Foreground = new SolidColorBrush(ImageAccent),
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 5, 0)
        });
        var caption = new TextBlock
        {
            Text = "画面 · 逐像素着色", FontSize = 11, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center
        };
        ShaderUiTheme.ThemeText(caption);
        header.Children.Add(caption);
        panel.Children.Add(header);
        var detail = new TextBlock
        {
            Text = source is not null
                ? $"已连接来源：{NodeLabel(source)}（颜色）。" + (imageMode ? "画面按节点图逐像素着色；旧参数端口不参与渲染。" : "当前节点图不是活动输出，设为当前输出后生效。")
                : "将任意颜色输出连到“画面”端口后，画面将按节点图逐像素着色，旧参数端口不再参与渲染。",
            FontSize = 11, TextWrapping = TextWrapping.Wrap, LineHeight = 15, Margin = new Thickness(1, 2, 0, 5)
        };
        ShaderUiTheme.ThemeText(detail, secondary: true);
        panel.Children.Add(detail);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        if (link is not null)
        {
            var content = new StackPanel { Orientation = Orientation.Horizontal };
            content.Children.Add(new SymbolIcon { Symbol = SymbolRegular.LinkDismiss24, FontSize = 13, VerticalAlignment = VerticalAlignment.Center });
            content.Children.Add(new TextBlock { Text = "断开画面连线", Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
            var unlink = new Button
            {
                Content = content, Style = (Style)FindResource("ActionButton"), HorizontalAlignment = HorizontalAlignment.Left,
                ToolTip = "断开“画面”连线，恢复旧参数端口调色"
            };
            unlink.Click += (_, _) => DisconnectPort(node, port);
            buttons.Children.Add(unlink);
        }
        else
        {
            var content = new StackPanel { Orientation = Orientation.Horizontal };
            content.Children.Add(new SymbolIcon { Symbol = SymbolRegular.ImageSparkle24, FontSize = 13, VerticalAlignment = VerticalAlignment.Center });
            content.Children.Add(new TextBlock { Text = "添加画面输入并连接", Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
            var connect = new Button
            {
                Content = content, Style = (Style)FindResource("ActionButton"), HorizontalAlignment = HorizontalAlignment.Left,
                ToolTip = "添加（或复用已有的）“画面输入”节点并连接到“画面”端口"
            };
            connect.Click += (_, _) => ConnectImagePort(node);
            buttons.Children.Add(connect);
        }
        panel.Children.Add(buttons);
        return panel;
    }

    private void AppendImageNodeHelper(ShaderNode node)
    {
        InspectorParams.Children.Add(new TextBlock
        {
            Text = "连接画面端口", Style = (Style)FindResource("SectionLabel"), Margin = new Thickness(2, 0, 0, 6)
        });
        var note = new TextBlock
        {
            Text = "把本节点的颜色输出连到输出节点的“画面”端口后，画面会按节点图逐像素着色，旧参数端口不再参与渲染。",
            FontSize = 11, TextWrapping = TextWrapping.Wrap, LineHeight = 16, Margin = new Thickness(1, 0, 0, 8)
        };
        ShaderUiTheme.ThemeText(note, secondary: true);
        InspectorParams.Children.Add(note);
        var content = new StackPanel { Orientation = Orientation.Horizontal };
        content.Children.Add(new SymbolIcon { Symbol = SymbolRegular.ImageSparkle24, FontSize = 13, VerticalAlignment = VerticalAlignment.Center });
        content.Children.Add(new TextBlock { Text = "连接到当前输出", Margin = new Thickness(7, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
        var button = new Button
        {
            Content = content, HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(10, 5, 10, 5),
            ToolTip = "把本节点连接到当前输出节点的“画面”端口"
        };
        ShaderUiTheme.UseTheme(button, Control.BackgroundProperty, "ControlFillColorSecondaryBrush", Color.FromRgb(46, 56, 72));
        ShaderUiTheme.UseTheme(button, Control.ForegroundProperty, "TextFillColorPrimaryBrush", Color.FromRgb(238, 243, 250));
        ShaderUiTheme.UseTheme(button, Control.BorderBrushProperty, "ControlStrokeColorDefaultBrush", Color.FromRgb(66, 80, 100));
        button.Click += (_, _) => ConnectSelectedImageNode(node);
        InspectorParams.Children.Add(button);
    }

    private void DisconnectPort(ShaderNode node, ShaderPortSpec port)
    {
        PushUndo();
        _links.RemoveAll(l => l.ToNode == node.Id && string.Equals(l.ToPort, port.Id, StringComparison.OrdinalIgnoreCase));
        HintText.Text = $"已断开 {port.Label}。";
        RenderGraph();
        ApplyLive();
    }

    private void ConnectImagePort(ShaderNode output) =>
        ConnectImageInternal(_nodes.FirstOrDefault(n => n.Type == ShaderNodeType.Image), output);

    private void ConnectSelectedImageNode(ShaderNode imageNode)
    {
        var output = _nodes.FirstOrDefault(n => n.Id == _activeOutputId && n.Type == ShaderNodeType.Output)
            ?? _nodes.FirstOrDefault(n => n.Type == ShaderNodeType.Output);
        if (output is null)
        {
            HintText.Text = "节点图需要至少一个输出节点。";
            return;
        }
        ConnectImageInternal(imageNode, output);
    }

    private void ConnectImageInternal(ShaderNode? imageNode, ShaderNode output)
    {
        if (_nodes.All(n => n.Type != ShaderNodeType.Output))
        {
            HintText.Text = "节点图需要至少一个输出节点。";
            return;
        }
        PushUndo();
        if (imageNode is null)
        {
            imageNode = new ShaderNode
            {
                Type = ShaderNodeType.Image,
                X = (float)Math.Max(20, output.X - 250),
                Y = output.Y,
                Value = ShaderNodeCatalog.Get(ShaderNodeType.Image).DefaultValue
            };
            _nodes.Add(imageNode);
            _spawnIndex++;
        }
        _links.RemoveAll(l => l.ToNode == output.Id && string.Equals(l.ToPort, ImagePortId, StringComparison.OrdinalIgnoreCase));
        _links.Add(new ShaderLink { FromNode = imageNode.Id, ToNode = output.Id, ToPort = ImagePortId });
        _selected = imageNode;
        _pendingSource = null;
        var outputActive = output.Id == _activeOutputId;
        HintText.Text = outputActive
            ? $"已连接 {NodeLabel(imageNode)} → 画面，画面逐像素着色已启用。"
            : $"已连接到输出节点的“画面”端口；设为当前输出节点后生效。";
        RenderGraph();
        ApplyLive();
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
        var title = new TextBlock
        {
            Text = node.Type == ShaderNodeType.Output && node.Id == _activeOutputId ? NodeLabel(node) + " · 当前" : NodeLabel(node),
            FontWeight = FontWeights.SemiBold, FontSize = 12, VerticalAlignment = VerticalAlignment.Center
        };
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
            ApplyLive();
        };
        panel.Children.Add(header);

        if (node.Type is not (ShaderNodeType.Output or ShaderNodeType.Comment))
        {
            var pending = node == _pendingSource;
            var outputKind = ShaderNodeCatalog.OutputKind(node.Type);
            var outRow = new Grid { Height = 25, Margin = new Thickness(0, 0, 0, 5), Cursor = Cursors.Cross, Background = Brushes.Transparent };
            ShaderUiTheme.UseTheme(outRow, Panel.BackgroundProperty, "ControlFillColorDefaultBrush", Color.FromRgb(30, 38, 51));
            outRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            outRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var outLabel = new TextBlock
            {
                Text = pending ? "输出 · 请选择输入" : (node.Type == ShaderNodeType.Image ? "输出 · 画面颜色" : "输出"),
                FontSize = 11, VerticalAlignment = VerticalAlignment.Center
            };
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
            if (node.Type == ShaderNodeType.Image)
            {
                var imageHint = new TextBlock
                {
                    Text = "输出当前像素的画面颜色", FontSize = 10, Margin = new Thickness(0, 2, 0, 0),
                    TextWrapping = TextWrapping.Wrap, ToolTip = def.Description
                };
                ShaderUiTheme.ThemeText(imageHint, secondary: true);
                panel.Children.Add(imageHint);
            }
        }

        var orderedInputs = OrderedPorts(node);
        var isRendererOutput = _isRenderer && node.Type == ShaderNodeType.Output;
        var imageModeLocal = isRendererOutput && IsImageModeLocal;
        var legacyNoteAdded = false;
        foreach (var input in orderedInputs)
        {
            if (isRendererOutput && string.Equals(input.Id, ImagePortId, StringComparison.OrdinalIgnoreCase))
            {
                var imageLink = ShaderGraphSemantics.FindInputLink(_links, node.Id, input.Id);
                panel.Children.Add(BuildImageInputRow(node, input, imageLink, imageModeLocal));
                continue;
            }
            if (imageModeLocal && !legacyNoteAdded)
            {
                panel.Children.Add(BuildImageModeNote());
                legacyNoteAdded = true;
            }
            var link = _links.FirstOrDefault(l => l.ToNode == node.Id && string.Equals(l.ToPort, input.Id, StringComparison.OrdinalIgnoreCase));
            var inputRow = BuildInputRow(node, input, link, imageModeLocal);
            if (imageModeLocal)
            {
                inputRow.Opacity = 0.45;
                inputRow.ToolTip = "Image 模式已启用：此旧参数端口不参与渲染。断开“画面”连线后可恢复使用。";
            }
            panel.Children.Add(inputRow);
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
        if (def.HasTextEditor || def.HasSizeFields)
            AppendCommentEditors(node, panel);
        return panel;
    }

    private void AppendCommentEditors(ShaderNode node, Panel host, bool inspector = false)
    {
        var captionMargin = inspector ? new Thickness(0, 0, 0, 4) : new Thickness(0, 6, 0, 4);
        if (ShaderNodeCatalog.Get(node.Type).HasTextEditor)
        {
            var caption = new TextBlock { Text = "注释文字", FontSize = 11, Margin = captionMargin };
            ShaderUiTheme.ThemeText(caption, secondary: true);
            host.Children.Add(caption);
            var box = new TextBox
            {
                Text = node.Text ?? "", AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
                MinHeight = inspector ? 64 : 48, MaxHeight = inspector ? 150 : 120,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, FontSize = 11.5
            };
            ShaderUiTheme.ThemeInput(box);
            box.GotKeyboardFocus += (_, _) => BeginFieldEdit();
            box.TextChanged += (_, _) =>
            {
                node.Text = box.Text;
                ApplyLive();
            };
            host.Children.Add(box);
        }
        if (ShaderNodeCatalog.Get(node.Type).HasSizeFields)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
            var caption = new TextBlock { Text = "宽 / 高", Width = 48, FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
            ShaderUiTheme.ThemeText(caption, secondary: true);
            row.Children.Add(caption);
            row.Children.Add(CreateScalarEditor(node, "Width", () => node.Width, v =>
            {
                node.Width = v;
                if (_nodeBorders.TryGetValue(node.Id, out var border)) border.Width = Math.Max(160, v);
                ApplyLive();
                UpdateEdges();
            }, 80f, 640f, 52, inline: true, inspector ? _inspectorFields : _inlineFields));
            row.Children.Add(new TextBlock { Text = " × ", VerticalAlignment = VerticalAlignment.Center });
            row.Children.Add(CreateScalarEditor(node, "Height", () => node.Height, v =>
            {
                node.Height = v;
                if (_nodeBorders.TryGetValue(node.Id, out var border)) border.MinHeight = Math.Max(60, v);
                ApplyLive();
            }, 60f, 640f, 52, inline: true, inspector ? _inspectorFields : _inlineFields));
            host.Children.Add(row);
        }
    }

    private FrameworkElement BuildInputRow(ShaderNode node, ShaderPortSpec input, ShaderLink? link, bool inactive = false)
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
            Text = (source is null ? input.Label : $"{input.Label}  ←  {NodeLabel(source)}") + (inactive ? " · 不生效" : ""),
            FontSize = 11, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
            FontWeight = link is null ? FontWeights.Normal : FontWeights.SemiBold,
            ToolTip = inactive
                ? $"{input.Label} · {KindName(input.Kind)} · 画面逐像素着色已启用，此参数不生效"
                : $"{input.Label} · {KindName(input.Kind)}"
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
            if (inactive) editor.IsEnabled = false;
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
            PushUndo();
            _links.RemoveAll(l => l.ToNode == node.Id && string.Equals(l.ToPort, port.Id, StringComparison.OrdinalIgnoreCase));
            HintText.Text = $"已断开 {port.Label}。";
            RenderGraph();
            ApplyLive();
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
        box.GotKeyboardFocus += (_, _) => BeginFieldEdit();
        box.TextChanged += (_, _) =>
        {
            if (syncing) return;
            if (!float.TryParse(box.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)) return;
            setter(Math.Clamp(value, min, max));
            NotifyFieldChanged(node, key, box);
        };
        box.LostFocus += (_, _) =>
        {
            EndFieldEdit();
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
                BeginFieldEdit();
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
                picker.Closed += (_, _) => EndFieldEdit();
            };
        }
        var box = new TextBox
        {
            Width = boxWidth, Text = ShaderUiTheme.ToHex(getter()), VerticalAlignment = VerticalAlignment.Center,
            ToolTip = inline ? "未连接时使用此颜色" : null
        };
        ShaderUiTheme.ThemeInput(box);
        var syncing = false;
        box.GotKeyboardFocus += (_, _) => BeginFieldEdit();
        box.TextChanged += (_, _) =>
        {
            if (syncing) return;
            if (!ShaderUiTheme.TryParseHex(box.Text, out var parsed)) return;
            setter(parsed);
            if (swatch is not null) swatch.Background = new SolidColorBrush(ShaderUiTheme.ToMediaColor(parsed));
            NotifyFieldChanged(node, key, box);
        };
        box.LostFocus += (_, _) => { EndFieldEdit(); Refresh(null); };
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
            PushUndo();
            _links.Remove(link);
            HintText.Text = $"已断开 {input.Label}。";
            RenderGraph();
            ApplyLive();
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
        if (from.Type is ShaderNodeType.Output or ShaderNodeType.Comment) { HintText.Text = "该节点不能作为连线起点。"; _pendingSource = null; return; }
        if (to.Type == ShaderNodeType.Comment) { HintText.Text = "注释节点没有输入端口。"; _pendingSource = null; return; }
        var targetPort = ShaderNodeCatalog.Inputs(to.Type, _isRenderer)
            .FirstOrDefault(p => string.Equals(p.Id, port, StringComparison.OrdinalIgnoreCase));
        if (targetPort is null) { HintText.Text = "目标输入端口不存在。"; _pendingSource = null; return; }
        var outputKind = ShaderNodeCatalog.OutputKind(from.Type);
        if (!ShaderNodeCatalog.IsCompatible(outputKind, targetPort.Kind))
        {
            HintText.Text = $"端口类型不匹配：{NodeLabel(from)} 输出{KindName(outputKind)}，"
                + $"{NodeLabel(to)} 的“{targetPort.Label}”需要{KindName(targetPort.Kind)}。";
            _pendingSource = null;
            RenderGraph();
            return;
        }
        if (ShaderGraphRuntime.WouldCreateCycle(_links, from.Id, to.Id))
        {
            HintText.Text = "不能连接：这条连线会形成循环。";
            _pendingSource = null;
            RenderGraph();
            return;
        }
        PushUndo();
        _links.RemoveAll(l => l.ToNode == to.Id && string.Equals(l.ToPort, targetPort.Id, StringComparison.OrdinalIgnoreCase));
        _links.Add(new ShaderLink { FromNode = from.Id, ToNode = to.Id, ToPort = targetPort.Id });
        HintText.Text = $"已连接 {NodeLabel(from)} → {(to.Type == ShaderNodeType.Output ? targetPort.Label : NodeLabel(to) + "." + targetPort.Label)}。";
        _pendingSource = null;
        _selected = to;
        RenderGraph();
        ApplyLive();
    }

    private void OnGraphKeyDown(object sender, KeyEventArgs e)
    {
        var editing = IsEditingControl(e.OriginalSource as DependencyObject);
        var ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        var shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        if (ctrl && e.Key == Key.Z)
        {
            e.Handled = true;
            if (editing) return;
            if (shift) OnRedo(null, new RoutedEventArgs());
            else OnUndo(null, new RoutedEventArgs());
            return;
        }
        if (ctrl && (e.Key == Key.Y || (e.Key == Key.Z && shift)))
        {
            e.Handled = true;
            if (editing) return;
            OnRedo(null, new RoutedEventArgs());
            return;
        }
        if (ctrl && e.Key == Key.C)
        {
            if (editing) return;
            CopySelected();
            e.Handled = true;
            return;
        }
        if (ctrl && e.Key == Key.V)
        {
            if (editing) return;
            PasteClipboard();
            e.Handled = true;
            return;
        }
        if (ctrl && e.Key == Key.D)
        {
            if (editing) return;
            DuplicateSelected();
            e.Handled = true;
            return;
        }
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
        else if ((e.Key == Key.Home || e.Key == Key.O) && !ctrl && !editing)
        {
            FitCanvasToNodes();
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
        var imageExtra = type == ShaderNodeType.Output && _isRenderer ? 62 : 0;
        var imageNodeHint = type == ShaderNodeType.Image ? 18 : 0;
        return 42 + (type == ShaderNodeType.Output ? 0 : 30) + ports * 28 + fields * 30 + (def.HasCurveEditor ? 24 : 0) + imageExtra + imageNodeHint + 18;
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

    private void AddNode(ShaderNodeType type, Point? position = null)
    {
        PushUndo();
        var def = ShaderNodeCatalog.Get(type);
        var point = position ?? NextSpawnPoint(type);
        var node = new ShaderNode
        {
            Type = type,
            X = (float)point.X,
            Y = (float)point.Y,
            Value = def.DefaultValue,
            Curve = type == ShaderNodeType.ColorCurve ? CloneCurve(_curve) : null
        };
        _spawnIndex++;
        _nodes.Add(node);
        _selected = node;
        _pendingSource = null;
        HintText.Text = type == ShaderNodeType.Image
            ? "已添加画面输入节点：把它连到输出节点的“画面”端口即可启用逐像素着色。"
            : $"已添加{def.Label}节点。";
        RenderGraph();
        ApplyLive();
        if (position is not null) BringNodeIntoView(node);
    }

    private void RemoveNode(ShaderNode node)
    {
        if (node.Type == ShaderNodeType.Output && _nodes.Count(n => n.Type == ShaderNodeType.Output) <= 1)
        {
            HintText.Text = "节点图至少保留一个输出节点。"; return;
        }
        PushUndo();
        _nodes.Remove(node);
        _links.RemoveAll(l => l.FromNode == node.Id || l.ToNode == node.Id);
        if (_activeOutputId == node.Id)
            _activeOutputId = _nodes.FirstOrDefault(n => n.Type == ShaderNodeType.Output)?.Id ?? "";
        if (_pendingSource == node) _pendingSource = null;
        if (_selected == node) _selected = null;
        HintText.Text = $"已删除 {NodeLabel(node)} 节点。";
        RenderGraph();
        ApplyLive();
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
        _shader.ActiveOutputNodeId = _activeOutputId;
        _shader.Nodes = _nodes.Select(CloneNode).ToList();
        _shader.Links = _links.Select(CloneLink).ToList();
        _shader.Curve = CloneCurve(_curve);
        if (_isRenderer)
        {
            _shader.Brightness = _rendererBrightness;
            _shader.Contrast = _rendererContrast;
            _shader.Saturation = _rendererSaturation;
            _shader.HueShift = _rendererHueShift;
            _shader.Highlight = _rendererHighlight;
        }
        ShaderGraphRuntime.Sanitize(_shader, _isRenderer);
        _activeOutputId = _shader.ActiveOutputNodeId;
        if (string.IsNullOrEmpty(_activeOutputId) || !_nodes.Any(n => n.Id == _activeOutputId && n.Type == ShaderNodeType.Output))
            _activeOutputId = _nodes.FirstOrDefault(n => n.Type == ShaderNodeType.Output)?.Id ?? "";
        _shader.ActiveOutputNodeId = _activeOutputId;
        _nodes.Clear();
        _nodes.AddRange(_shader.Nodes.Select(CloneNode));
        _links.Clear();
        _links.AddRange(_shader.Links.Select(CloneLink));
        _selected = _selected is null ? _nodes.FirstOrDefault() : _nodes.FirstOrDefault(n => n.Id == _selected.Id) ?? _nodes.FirstOrDefault();
        RenderGraph();
        PreviewChanged?.Invoke(this, EventArgs.Empty);
        Saved?.Invoke(this, EventArgs.Empty);
        HintText.Text = "节点图已写回，可在主编辑器保存 3D 包。";
    }
}
