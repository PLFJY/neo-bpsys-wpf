using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using neo_bpsys_wpf.Helix3D.Services;
using System.Numerics;

namespace neo_bpsys_wpf.Helix3D.Controls;

/// <summary>Hardware accelerated Nex viewport shared by the editor and live output.</summary>
public partial class HelixSceneView : UserControl
{
    private SceneRenderer _renderer = new();
    private bool _initialized;
    private bool _disposed;
    private int _dragMode;
    private Point _downPoint;
    private Point _lastPoint;
    private string? _gizmoModelId;
    private string? _gizmoNodeName;
    private string _gizmoMode = "Move";
    private string _gizmoBuiltKey = "";
    private Vector2 _gizmoBuiltCenter;
    private int _gizmoDragAxis = -1;
    private Vector2 _gizmoDragDirection;
    private Point _gizmoDragStart;
    private float _gizmoApplied;
    private readonly HashSet<string> _outlineTargets = new(StringComparer.Ordinal);
    private string _outlineSignature = "";

    /// <summary>The active renderer, used by the editor for camera and action controls.</summary>
    public SceneRenderer Renderer => _renderer;

    /// <summary>Overrides the graphics settings used when the viewport initializes.</summary>
    public RenderQualitySettings? GraphicsSettings { get; set; }

    /// <summary>Shows the short model and light counters in editor views.</summary>
    public bool ShowStatusOverlay { get; set; } = true;

    /// <summary>Enables pointer orbit, pan and zoom. Live output disables user camera input.</summary>
    public bool IsInteractive { get; set; } = true;

    /// <summary>Shows a short status or error in the viewport overlay.</summary>
    public string RendererStatus
    {
        set
        {
            StatusText.Text = value;
            var isError = value.Contains("不可用", StringComparison.Ordinal) || value.Contains("失败", StringComparison.Ordinal);
            StatusPanel.Visibility = isError || ShowStatusOverlay ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    /// <summary>Raised when the user clicks a model in the editor viewport.</summary>
    public event Action<string>? ModelPicked;
    /// <summary>Raised for a click on the viewport with coordinates in viewport pixels.</summary>
    public event Action<Vector2>? SceneClicked;

    /// <summary>Raised while a transform gizmo axis is dragged: model id, node name, axis index, incremental amount.</summary>
    public event Action<string, string?, int, float>? GizmoDragged;

    /// <summary>Raised once when a gizmo drag ends so the editor can persist the result.</summary>
    public event Action? GizmoDragCompleted;

    /// <summary>Selects the gizmo mode: Move, Rotate or Scale.</summary>
    public string GizmoMode
    {
        get => _gizmoMode;
        set { _gizmoMode = value is "Rotate" or "Scale" ? value : "Move"; UpdateGizmo(); }
    }

    /// <summary>Shows transform handles for a model root, or for one authored bone when nodeName is set.</summary>
    public void SetGizmoTarget(string? modelId, string? nodeName)
    {
        _gizmoModelId = modelId;
        _gizmoNodeName = nodeName;
        UpdateGizmo();
    }

    /// <summary>Repositions the transform handles after the scene or camera changes.</summary>
    public void RefreshGizmo()
    {
        UpdateOutline();
        UpdateGizmo();
    }

    /// <summary>Sets which scene models receive the cyan selection outline. An empty set clears it.</summary>
    public void SetOutlineTargets(IEnumerable<string>? modelIds)
    {
        _outlineTargets.Clear();
        if (modelIds is not null) foreach (var id in modelIds) if (!string.IsNullOrWhiteSpace(id)) _outlineTargets.Add(id);
        UpdateOutline();
    }

    private void UpdateOutline()
    {
        OutlineLayer.Clip = new RectangleGeometry(new Rect(0, 0, Math.Max(0, OutlineLayer.ActualWidth), Math.Max(0, OutlineLayer.ActualHeight)));
        if (!IsInteractive || !_renderer.IsReady || _outlineTargets.Count == 0)
        {
            if (OutlineLayer.Children.Count > 0) OutlineLayer.Children.Clear();
            _outlineSignature = "";
            return;
        }
        var width = (float)Viewport.ActualWidth;
        var height = (float)Viewport.ActualHeight;
        var shapes = new List<(PointCollection Points, string Key)>();
        var keyBuilder = new System.Text.StringBuilder();
        foreach (var id in _outlineTargets)
        {
            var hull = _renderer.GetModelOutlinePoints(id, width, height);
            if (hull.Count < 3) continue;
            var points = new PointCollection(hull.Count);
            foreach (var p in hull) { points.Add(new Point(p.X, p.Y)); keyBuilder.Append((int)Math.Round(p.X * 4)).Append(',').Append((int)Math.Round(p.Y * 4)).Append(';'); }
            shapes.Add((points, id));
        }
        var signature = string.Join('|', _outlineTargets.OrderBy(x => x)) + "#" + keyBuilder;
        if (signature == _outlineSignature)
        {
            OutlineLayer.Visibility = Visibility.Visible;
            return;
        }
        _outlineSignature = signature;
        OutlineLayer.Children.Clear();
        if (shapes.Count == 0) { OutlineLayer.Visibility = Visibility.Collapsed; return; }
        OutlineLayer.Visibility = Visibility.Visible;
        foreach (var (points, _) in shapes)
        {
            OutlineLayer.Children.Add(new Polygon { Points = points, Stroke = new SolidColorBrush(Color.FromArgb(70, 84, 225, 255)), StrokeThickness = 8, StrokeLineJoin = PenLineJoin.Round, Fill = Brushes.Transparent });
            OutlineLayer.Children.Add(new Polygon { Points = points, Stroke = new SolidColorBrush(Color.FromRgb(84, 225, 255)), StrokeThickness = 2.2, StrokeLineJoin = PenLineJoin.Round, Fill = Brushes.Transparent });
        }
    }

    private static Color AxisColor(int axis) => axis switch
    {
        0 => Color.FromRgb(247, 96, 96),
        1 => Color.FromRgb(82, 222, 128),
        _ => Color.FromRgb(96, 165, 250)
    };

    private void UpdateGizmo()
    {
        if (_gizmoDragAxis >= 0) return;
        if (!IsInteractive || !_renderer.IsReady || string.IsNullOrEmpty(_gizmoModelId)
            || _renderer.GetGizmoAnchor(_gizmoModelId, _gizmoNodeName) is not Vector3 anchor)
        {
            _gizmoBuiltKey = "";
            GizmoLayer.Visibility = Visibility.Collapsed;
            return;
        }
        var width = (float)Viewport.ActualWidth;
        var height = (float)Viewport.ActualHeight;
        if (_renderer.ProjectToScreen(anchor, width, height) is not Vector2 projected) { _gizmoBuiltKey = ""; GizmoLayer.Visibility = Visibility.Collapsed; return; }
        var buildKey = $"{_gizmoModelId}|{_gizmoNodeName}|{_gizmoMode}|{width:0.##}x{height:0.##}";
        // While idle, the 150 ms overlay timer only repositions when the anchor moved.
        // Rebuilding the same three handles every tick churns WPF elements and handlers.
        if (_gizmoBuiltKey == buildKey && (projected - _gizmoBuiltCenter).LengthSquared() < 0.0625f)
        {
            GizmoLayer.Visibility = Visibility.Visible;
            return;
        }
        GizmoLayer.Children.Clear();
        _gizmoBuiltKey = buildKey;
        _gizmoBuiltCenter = projected;
        GizmoLayer.Visibility = Visibility.Visible;
        var center = new Vector2(projected.X, projected.Y);
        var axisWorld = new[] { Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ };
        var labels = new[] { "X", "Y", "Z" };
        var dot = new Ellipse { Width = 7, Height = 7, Fill = new SolidColorBrush(Color.FromRgb(240, 246, 255)), IsHitTestVisible = false };
        Canvas.SetLeft(dot, center.X - 3.5); Canvas.SetTop(dot, center.Y - 3.5);
        GizmoLayer.Children.Add(dot);
        void AttachDrag(FrameworkElement handle, int axisIndex, Vector2 dir)
        {
            handle.MouseLeftButtonDown += (_, e) =>
            {
                _gizmoDragAxis = axisIndex; _gizmoDragDirection = dir; _gizmoDragStart = e.GetPosition(Viewport); _gizmoApplied = 0f;
                handle.CaptureMouse(); e.Handled = true;
            };
            handle.MouseMove += (_, e) =>
            {
                if (_gizmoDragAxis != axisIndex || string.IsNullOrEmpty(_gizmoModelId)) return;
                var p = e.GetPosition(Viewport);
                var deltaVec = new Vector2((float)(p.X - _gizmoDragStart.X), (float)(p.Y - _gizmoDragStart.Y));
                var along = Vector2.Dot(deltaVec, _gizmoDragDirection);
                var incremental = along - _gizmoApplied;
                if (MathF.Abs(incremental) < 0.01f) return;
                _gizmoApplied = along;
                var worldDelta = incremental * _renderer.ScreenScaleAt(anchor, height);
                var amount = _gizmoMode == "Move" ? worldDelta : _gizmoMode == "Rotate" ? incremental * 0.6f : incremental * 0.01f;
                GizmoDragged?.Invoke(_gizmoModelId, _gizmoNodeName, axisIndex, amount);
                e.Handled = true;
            };
            handle.MouseLeftButtonUp += (_, e) =>
            {
                if (_gizmoDragAxis != axisIndex) return;
                _gizmoDragAxis = -1; handle.ReleaseMouseCapture(); e.Handled = true;
                GizmoDragCompleted?.Invoke();
                UpdateGizmo();
            };
        }
        for (var axis = 0; axis < 3; axis++)
        {
            var tip3D = anchor + axisWorld[axis] * 0.55f;
            if (_renderer.ProjectToScreen(tip3D, width, height) is not Vector2 tip)
            {
                var fallback = axis == 0 ? new Vector2(46, 0) : axis == 1 ? new Vector2(0, -46) : new Vector2(-26, 26);
                tip = center + fallback;
            }
            var direction = tip - center;
            if (direction.LengthSquared() < 1f) direction = axis == 0 ? new Vector2(1, 0) : axis == 1 ? new Vector2(0, -1) : new Vector2(-1, 1);
            direction = Vector2.Normalize(direction);
            var color = AxisColor(axis);
            if (_gizmoMode == "Rotate")
            {
                // Trace each ring around its actual rotation axis so it lies in the
                // same plane as the rotation it produces. Perspective turns the
                // circles into ellipses naturally when the camera orbits.
                var e1 = axis == 0 ? Vector3.UnitY : Vector3.UnitX;
                var e2 = axis == 2 ? Vector3.UnitY : Vector3.UnitZ;
                const float radius = 0.72f;
                const int segments = 48;
                var points = new PointCollection(segments + 1);
                var visible = true;
                for (var i = 0; i <= segments; i++)
                {
                    var angle = MathF.Tau * i / segments;
                    var worldPoint = anchor + (e1 * MathF.Cos(angle) + e2 * MathF.Sin(angle)) * radius;
                    if (_renderer.ProjectToScreen(worldPoint, width, height) is not Vector2 projectedPoint)
                    {
                        visible = false;
                        break;
                    }
                    points.Add(new Point(projectedPoint.X, projectedPoint.Y));
                }
                if (!visible || points.Count < 4) continue;
                var ring = new Polygon
                {
                    Points = points, Stroke = new SolidColorBrush(color), StrokeThickness = 3.2,
                    StrokeLineJoin = PenLineJoin.Round, Fill = Brushes.Transparent, Cursor = Cursors.Hand
                };
                AttachDrag(ring, axis, direction);
                GizmoLayer.Children.Add(ring);
                var label = new TextBlock { Text = labels[axis], Foreground = new SolidColorBrush(color), FontWeight = FontWeights.Bold, IsHitTestVisible = false };
                var anchorLabel = points.OrderByDescending(p => p.X).First();
                Canvas.SetLeft(label, anchorLabel.X + 3);
                Canvas.SetTop(label, anchorLabel.Y - 8);
                GizmoLayer.Children.Add(label);
                continue;
            }
            var end = center + direction * (_gizmoMode == "Move" ? 58f : 52f);
            var line = new Line { X1 = center.X, Y1 = center.Y, X2 = end.X, Y2 = end.Y, Stroke = new SolidColorBrush(color), StrokeThickness = 2.4, IsHitTestVisible = false };
            GizmoLayer.Children.Add(line);
            var handle = new Border
            {
                Width = _gizmoMode == "Scale" ? 18 : 24,
                Height = _gizmoMode == "Scale" ? 18 : 24,
                CornerRadius = new CornerRadius(_gizmoMode == "Scale" ? 2 : 12),
                Background = new SolidColorBrush(Color.FromArgb(215, color.R, color.G, color.B)),
                BorderBrush = Brushes.White, BorderThickness = new Thickness(1.5), Cursor = Cursors.SizeAll,
                Child = new TextBlock { Text = labels[axis], Foreground = Brushes.White, FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false }
            };
            Canvas.SetLeft(handle, end.X - handle.Width / 2); Canvas.SetTop(handle, end.Y - handle.Height / 2);
            AttachDrag(handle, axis, direction);
            GizmoLayer.Children.Add(handle);
        }
    }

    /// <summary>Applies a scene background mode and its editor grid overlay.</summary>
    public void ApplyBackground(string? mode)
    {
        Renderer.SetBackgroundMode(mode);
        GridOverlay.Visibility = Renderer.BackgroundMode == "Grid" ? Visibility.Visible : Visibility.Collapsed;
        if (Viewport.RenderContext is { } context)
            context.RenderParams.BackgroundColor = Renderer.BackgroundColor;
    }

    /// <summary>Create the viewport.</summary>
    public HelixSceneView()
    {
        InitializeComponent();
        Viewport.PreviewMouseDown += OnViewportMouseDown;
        Viewport.PreviewMouseMove += OnViewportMouseMove;
        Viewport.PreviewMouseUp += OnViewportMouseUp;
        Viewport.PreviewMouseWheel += OnViewportMouseWheel;
    }

    private bool EnsureInitialized()
    {
        if (_disposed) return false;
        if (_initialized) return _renderer.IsReady;
        _initialized = true;
        var settings = GraphicsSettings ?? (DataContext as Helix3DSettings)?.Graphics ?? new RenderQualitySettings();
        try
        {
            _renderer.Initialize(settings);
            if (_disposed)
            {
                _renderer.Dispose();
                return false;
            }
            Viewport.Engine = _renderer.Engine;
            Viewport.ViewportClient = _renderer.ViewportClient;
            Viewport.CameraController = null;
            Viewport.IsHitTestVisible = IsInteractive;
            StatusPanel.Visibility = ShowStatusOverlay ? Visibility.Visible : Visibility.Collapsed;
            if (ShowStatusOverlay) StatusText.Text = "左键旋转 · 右键平移 · 滚轮缩放";
            return true;
        }
        catch (Exception ex)
        {
            DetachViewport();
            try { _renderer.Dispose(); } catch { }
            _initialized = false;
            StatusText.Text = "渲染器不可用：" + ex.Message;
            StatusPanel.Visibility = Visibility.Visible;
            return false;
        }
    }

    private void OnViewportMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!IsInteractive || !_renderer.IsReady) return;
        var point = e.GetPosition(Viewport);
        _downPoint = point;
        _lastPoint = point;
        if (e.ChangedButton == MouseButton.Middle)
            _dragMode = (Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? 2 : 1;
        else if (e.ChangedButton == MouseButton.Right)
            _dragMode = 2;
        else if (e.ChangedButton == MouseButton.Left)
            _dragMode = 3;
        else return;
        Viewport.CaptureMouse();
        e.Handled = true;
    }

    private void OnViewportMouseMove(object sender, MouseEventArgs e)
    {
        if (!IsInteractive || _dragMode == 0 || !_renderer.IsReady) return;
        var point = e.GetPosition(Viewport);
        var dx = (float)(point.X - _lastPoint.X);
        var dy = (float)(point.Y - _lastPoint.Y);
        if (_dragMode == 1) _renderer.OrbitCamera(dx * 0.25f, dy * 0.25f);
        else if (_dragMode == 2) _renderer.PanCamera(dx, dy, (float)Viewport.ActualHeight);
        _lastPoint = point;
        e.Handled = true;
    }

    private void OnViewportMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragMode == 3 && _renderer.IsReady)
        {
            var point = e.GetPosition(Viewport);
            if (Math.Abs(point.X - _downPoint.X) + Math.Abs(point.Y - _downPoint.Y) < 6)
            {
                var clicked = new Vector2((float)point.X, (float)point.Y);
                SceneClicked?.Invoke(clicked);
                var hit = _renderer.PickModelAt(clicked, (float)Viewport.ActualWidth, (float)Viewport.ActualHeight);
                ModelPicked?.Invoke(hit);
            }
        }
        _dragMode = 0;
        if (Viewport.IsMouseCaptured) Viewport.ReleaseMouseCapture();
        e.Handled = true;
    }

    private void OnViewportMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (!IsInteractive || !_renderer.IsReady) return;
        _renderer.ZoomCamera(e.Delta > 0 ? 0.9f : 1.1f);
        e.Handled = true;
    }

    private void DetachViewport()
    {
        try { Viewport.Engine = null; } catch { }
        try { Viewport.ViewportClient = null; } catch { }
        try { Viewport.CameraController = null; } catch { }
    }

    /// <summary>Load a scene, replacing previously imported nodes.</summary>
    public async Task LoadSceneAsync(SceneConfig scene, AssetLibraryService assets, RenderQualitySettings? graphics = null, CancellationToken ct = default)
    {
        if (_disposed) return;
        if (!_initialized && graphics is not null) GraphicsSettings = graphics;
        // The owner always calls LoadSceneAsync with the final package settings.
        // Creating the WPF interop engine only here avoids a second native engine
        // initialization when WPF raises Loaded before the package is available.
        // GPU driver startup can fail transiently (or leave the native engine half-created).
        // Retry with a brand-new renderer instead of leaving the editor permanently unusable.
        for (var attempt = 0; attempt < 3 && !_disposed; attempt++)
        {
            if (attempt > 0)
            {
                _renderer = new SceneRenderer();
                await Task.Delay(250 * attempt, ct);
            }
            if (EnsureInitialized()) break;
        }
        if (_disposed) return;
        if (!_initialized || !_renderer.IsReady)
        {
            StatusText.Text = "渲染器不可用，无法加载场景";
            return;
        }
        await _renderer.LoadSceneAsync(scene, assets, ct);
        if (_disposed) return;
        // The WPF render context is created when the viewport is shown; push the clear
        // color again here so the very first presented frame already uses it.
        ApplyBackground(_renderer.BackgroundMode);
        RendererStatus = _renderer.ModelSummary;
    }

    /// <summary>Refresh the model and light counters after runtime changes.</summary>
    public void RefreshStatus() => RendererStatus = _renderer.ModelSummary;

    private void ApplyRendererEffect(RendererEffectParameters p)
    {
        if (_disposed) return;
        // Color grading is rendered by the native Nex post-effect; the WPF host stays unmodified.
        ViewportHost.Effect = null;
    }

    /// <summary>Release the viewport before its engine and world.</summary>
    public void DisposeRenderer()
    {
        if (_disposed) return;
        _disposed = true;
        // Let the viewport release its WPF interop resources while it still owns a live
        // render context (the same order as the upstream WPF sample). Detaching the engine
        // first rebuilds the viewport session during WPF shutdown and can deadlock the GPU.
        SceneRenderer.Dbg("viewport dispose begin");
        try { Viewport.Dispose(); } catch (Exception ex) { SceneRenderer.Dbg("viewport dispose: " + ex.Message); }
        SceneRenderer.Dbg("viewport dispose end");
        _renderer.Dispose();
    }
}
