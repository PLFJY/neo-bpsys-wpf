using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using HelixToolkit.Nex.Wpf;
using neo_bpsys_wpf.Helix3D.Services;
using System.Numerics;

namespace neo_bpsys_wpf.Helix3D.Controls;

/// <summary>Hardware accelerated Nex viewport shared by the editor and live output.</summary>
public partial class HelixSceneView : UserControl
{
    private SceneRenderer _renderer = new();
    private readonly HelixRendererEffect _rendererEffect = new();
    private readonly DispatcherTimer _axesTimer = new(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(33) };
    private string _axesKey = "";
    private readonly List<(Point Center, Vector3 Direction)> _viewAxisTargets = [];
    private bool _axesDragging;
    private EventHandler? _viewportCompositionHandler;
    private bool _framePacingAttached;
    private long _lastPacedFrameTimestamp;
    private TimeSpan _lastPacedRenderingTime = TimeSpan.MinValue;
    private int _framePacingLimit;
    private readonly DispatcherTimer _debugTimer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly Dictionary<string, PerformanceCounter> _gpuCounters = new(StringComparer.Ordinal);
    private bool _showDebugOverlay;
    private long _debugFrameCount;
    private long _debugLastFrameCount;
    private long _debugLastTimestamp;
    private readonly object _gpuCounterLock = new();
    private int _debugSampling;
    private long _debugGpuBits = BitConverter.DoubleToInt64Bits(double.NaN);
    private long _debugCpuBits;
    private long _debugMemoryBits;
    private long _sampleCpuTimestamp;
    private TimeSpan _sampleCpuTime;
    private long _debugLastGpuRefresh;
    private string _gpuInstancesKey = "";
    private bool _debugGpuUnavailable;

    /// <summary>
    /// 最高渲染帧率（0 表示不限制）。该限制通过接管 <see cref="HelixViewport"/> 自身的合成帧回调实现，
    /// 不改变其会话、引擎与故障恢复流程。
    /// </summary>
    public int MaxFps
    {
        get => _framePacingLimit;
        set
        {
            var limit = value < 0 ? 0 : value;
            if (_framePacingLimit == limit) return;
            _framePacingLimit = limit;
            _lastPacedFrameTimestamp = 0;
            _lastPacedRenderingTime = TimeSpan.MinValue;
        }
    }
    private Point _axesLast;
    private bool _initialized;
    private bool _disposed;
    private int _dragMode;
    private bool _leftDragMoved;
    private Point _downPoint;
    private Point _lastPoint;
    private SceneConfig? _lastScene;
    private AssetLibraryService? _lastAssets;
    private RenderQualitySettings? _lastGraphics;
    private bool _recovering;
    private bool _faultDuringRecovery;
    private int _faultRecoveryAttempts;
    private string? _gizmoModelId;
    private string? _gizmoNodeName;
    private string _gizmoMode = "Move";
    private string _gizmoBuiltKey = "";
    private Vector2 _gizmoBuiltCenter;
    private Vector2 _gizmoScreenCenter;
    private int _gizmoDragAxis = -1;
    private Vector2 _gizmoDragDirection;
    private Point _gizmoDragStart;
    private float _gizmoApplied;
    private float _gizmoLastAngle;
    private bool _gizmoUseScreenAngle;
    private float _gizmoAngularRadius = 60f;
    private Vector2 _gizmoDragEllipseA;
    private Vector2 _gizmoDragEllipseB;
    private readonly HashSet<string> _outlineTargets = new(StringComparer.Ordinal);
    private string _outlineSignature = "";
    private string _lightOverlaySignature = "";
    private string? _selectedLightId;
    private string _cameraOverlaySignature = "";
    private string? _selectedCameraId;

    /// <summary>The active renderer, used by the editor for camera and action controls.</summary>
    public SceneRenderer Renderer => _renderer;

    /// <summary>Overrides the graphics settings used when the viewport initializes.</summary>
    public RenderQualitySettings? GraphicsSettings { get; set; }

    /// <summary>Shows the short model and light counters in editor views.</summary>
    public bool ShowStatusOverlay { get; set; } = true;

    /// <summary>Shows the live FPS, frame time, memory and resource usage panel on top of the viewport.</summary>
    public bool ShowDebugOverlay
    {
        get => _showDebugOverlay;
        set
        {
            if (_showDebugOverlay == value) return;
            _showDebugOverlay = value;
            if (_disposed) return;
            DebugPanel.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
            if (value)
            {
                UpdateDebugTimerState();
            }
            else
            {
                _debugTimer.Stop();
                StopDebugSampling();
            }
        }
    }

    /// <summary>Enables pointer orbit, pan and zoom. Live output disables user camera input.</summary>
    public bool IsInteractive
    {
        get => _isInteractive;
        set
        {
            if (_isInteractive == value) return;
            _isInteractive = value;
            // 非交互视图（前台输出窗口）不需要 33ms 的编辑器叠加层刷新定时器；
            // 交互视图才启动它，避免无意义的主线程唤醒。
            if (value)
            {
                if (!_disposed) _axesTimer.Start();
            }
            else
            {
                _axesTimer.Stop();
            }
            if (_initialized && !_disposed) Viewport.IsHitTestVisible = value;
        }
    }
    private bool _isInteractive = true;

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
    /// <summary>Raised when the user clicks an editable node (such as a bone) of the selected model.</summary>
    public event Action<string, string>? NodePicked;
    /// <summary>Raised when the user clicks a light position marker in the viewport.</summary>
    public event Action<LightConfig>? LightPicked;
    /// <summary>Raised when the user clicks a camera marker in the viewport.</summary>
    public event Action<string>? CameraPicked;
    /// <summary>Raised when the user clicks empty viewport space and no object is picked.</summary>
    public event Action? SelectionCleared;
    /// <summary>Raised for a click on the viewport with coordinates in viewport pixels.</summary>
    public event Action<Vector2>? SceneClicked;

    /// <summary>Which object family the current page allows selecting: model, light, camera or none.</summary>
    public string PickMode { get; set; } = "model";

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
        UpdateLightOverlay();
        UpdateCameraOverlay();
    }

    /// <summary>Sets which scene models receive the cyan selection outline. An empty set clears it.</summary>
    public void SetOutlineTargets(IEnumerable<string>? modelIds)
    {
        _outlineTargets.Clear();
        if (modelIds is not null) foreach (var id in modelIds) if (!string.IsNullOrWhiteSpace(id)) _outlineTargets.Add(id);
        UpdateOutline();
    }

    /// <summary>Shows light markers on the viewport when the light page is active.</summary>
    public bool ShowLightMarkers
    {
        get => _showLightMarkers;
        set { _showLightMarkers = value; _lightOverlaySignature = ""; UpdateLightOverlay(); }
    }

    private bool _showLightMarkers;

    /// <summary>Light id drawn with the selection highlight, or null for none.</summary>
    public string? SelectedLightId
    {
        get => _selectedLightId;
        set { _selectedLightId = value; _lightOverlaySignature = ""; UpdateLightOverlay(); }
    }

    /// <summary>Shows authored camera bodies, frustums and animation paths on the viewport.</summary>
    public bool ShowCameraMarkers
    {
        get => _showCameraMarkers;
        set { _showCameraMarkers = value; _cameraOverlaySignature = ""; UpdateCameraOverlay(); }
    }

    private bool _showCameraMarkers;

    /// <summary>Camera shot id drawn with the selection highlight, or null for none.</summary>
    public string? SelectedCameraId
    {
        get => _selectedCameraId;
        set { _selectedCameraId = value; _cameraOverlaySignature = ""; UpdateCameraOverlay(); }
    }

    private void UpdateCameraOverlay()
    {
        if (_disposed || !IsInteractive || !_renderer.IsReady || !ShowCameraMarkers || _renderer.Scene is not { } scene)
        {
            if (CameraLayer.Children.Count > 0) CameraLayer.Children.Clear();
            CameraLayer.Visibility = Visibility.Collapsed;
            _cameraOverlaySignature = "";
            return;
        }
        var width = (float)Viewport.ActualWidth;
        var height = (float)Viewport.ActualHeight;
        if (width <= 0 || height <= 0) return;
        CameraLayer.Visibility = Visibility.Visible;
        var key = new System.Text.StringBuilder(_selectedCameraId ?? "");
        var (yaw, pitch) = _renderer.GetCameraAngles();
        var cameraPosition = _renderer.GetCameraPosition();
        key.Append(FormattableString.Invariant($"|{yaw:0.0}|{pitch:0.0}|{cameraPosition.X:0.###},{cameraPosition.Y:0.###},{cameraPosition.Z:0.###}|{width:0}x{height:0}|{_renderer.KeyframePreviewTime?.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) ?? ""}"));
        foreach (var shot in scene.CameraShots)
            key.Append(FormattableString.Invariant($"|s:{shot.Id}:{shot.Enabled}:{shot.Position.X:0.##},{shot.Position.Y:0.##},{shot.Position.Z:0.##}:{shot.Target.X:0.##},{shot.Target.Y:0.##},{shot.Target.Z:0.##}:{shot.Fov:0.##}"));
        foreach (var clip in scene.Keyframes.Where(c => c.Target.StartsWith("camera:", StringComparison.OrdinalIgnoreCase)))
            foreach (var track in clip.Tracks)
                foreach (var frame in track.Keys)
                    key.Append(FormattableString.Invariant($"|k:{clip.Target}:{track.Property}:{frame.Time:0.###}:{frame.Vector.X:0.##},{frame.Vector.Y:0.##},{frame.Vector.Z:0.##}"));
        if (key.ToString() == _cameraOverlaySignature) return;
        _cameraOverlaySignature = key.ToString();
        CameraLayer.Children.Clear();
        foreach (var shot in scene.CameraShots.Where(c => c.Enabled))
        {
            var selected = string.Equals(shot.Id, _selectedCameraId, StringComparison.Ordinal);
            var color = selected ? Color.FromRgb(125, 235, 255) : Color.FromRgb(150, 170, 195);
            var brush = new SolidColorBrush(color);
            var position = new Vector3(shot.Position.X, shot.Position.Y, shot.Position.Z);
            var target = new Vector3(shot.Target.X, shot.Target.Y, shot.Target.Z);
            var clip = scene.Keyframes.FirstOrDefault(c => string.Equals(c.Target, "camera:" + shot.Id, StringComparison.OrdinalIgnoreCase));
            var positionTrack = clip?.Tracks.FirstOrDefault(t => string.Equals(t.Property, "position", StringComparison.OrdinalIgnoreCase));
            if (positionTrack is not null && positionTrack.Keys.Count > 0)
            {
                var points = new PointCollection();
                var samples = Math.Max(24, positionTrack.Keys.Count * 12);
                var duration = MathF.Max(0.01f, clip!.Duration);
                for (var i = 0; i <= samples; i++)
                {
                    var time = duration * i / samples;
                    var value = KeyframeEvaluator.EvaluateVector(positionTrack, time, shot.Position);
                    if (_renderer.ProjectToScreen(new Vector3(value.X, value.Y, value.Z), width, height) is Vector2 p)
                        points.Add(new Point(p.X, p.Y));
                }
                if (points.Count > 1)
                    CameraLayer.Children.Add(new Polyline
                    {
                        Points = points, Stroke = new SolidColorBrush(Color.FromArgb(selected ? (byte)230 : (byte)130, color.R, color.G, color.B)),
                        StrokeThickness = selected ? 2 : 1.3, StrokeDashArray = new DoubleCollection { 4, 3 }
                    });
                foreach (var frame in positionTrack.Keys)
                {
                    var value = frame.Vector;
                    if (_renderer.ProjectToScreen(new Vector3(value.X, value.Y, value.Z), width, height) is not Vector2 p) continue;
                    var size = selected ? 9 : 7;
                    var diamond = new Polygon
                    {
                        Points = new PointCollection { new(p.X, p.Y - size), new(p.X + size, p.Y), new(p.X, p.Y + size), new(p.X - size, p.Y) },
                        Fill = new SolidColorBrush(selected ? Color.FromRgb(255, 206, 94) : color),
                        Stroke = Brushes.Black, StrokeThickness = 0.8
                    };
                    CameraLayer.Children.Add(diamond);
                }
            }
            if (_renderer.ProjectToScreen(position, width, height) is not Vector2 screen) continue;
            if (_renderer.ProjectToScreen(target, width, height) is not Vector2 targetScreen) continue;
            var forward = target - position;
            if (forward.LengthSquared() < 1e-6f) forward = -Vector3.UnitZ;
            forward = Vector3.Normalize(forward);
            var reference = MathF.Abs(Vector3.Dot(forward, Vector3.UnitY)) > 0.95f ? Vector3.UnitX : Vector3.UnitY;
            var right = Vector3.Normalize(Vector3.Cross(forward, reference));
            var up = Vector3.Normalize(Vector3.Cross(right, forward));
            var distance = MathF.Max(0.6f, Vector3.Distance(position, target));
            var halfHeight = MathF.Tan(shot.Fov * MathF.PI / 360f) * distance;
            var halfWidth = halfHeight * width / MathF.Max(1f, height);
            var corners = new[]
            {
                target + right * halfWidth + up * halfHeight,
                target - right * halfWidth + up * halfHeight,
                target - right * halfWidth - up * halfHeight,
                target + right * halfWidth - up * halfHeight
            };
            PointCollection frustum = new();
            foreach (var corner in corners)
            {
                if (_renderer.ProjectToScreen(corner, width, height) is { } c) frustum.Add(new Point(c.X, c.Y));
            }
            if (frustum.Count == 4)
            {
                CameraLayer.Children.Add(new Polygon
                {
                    Points = frustum, Stroke = brush, StrokeThickness = selected ? 1.8 : 1.1,
                    Fill = selected ? new SolidColorBrush(Color.FromArgb(22, color.R, color.G, color.B)) : Brushes.Transparent
                });
                foreach (var corner in frustum)
                    CameraLayer.Children.Add(new Line
                    {
                        X1 = screen.X, Y1 = screen.Y, X2 = corner.X, Y2 = corner.Y,
                        Stroke = brush, StrokeThickness = selected ? 1.5 : 1, Opacity = selected ? 0.9 : 0.5
                    });
            }
            CameraLayer.Children.Add(new Line
            {
                X1 = screen.X, Y1 = screen.Y, X2 = targetScreen.X, Y2 = targetScreen.Y,
                Stroke = brush, StrokeThickness = selected ? 1.5 : 1, Opacity = selected ? 0.8 : 0.4,
                StrokeDashArray = new DoubleCollection { 3, 3 }
            });
            var body = new Rectangle
            {
                Width = selected ? 22 : 17, Height = selected ? 14 : 11, Fill = selected ? new SolidColorBrush(Color.FromArgb(95, color.R, color.G, color.B)) : new SolidColorBrush(Color.FromArgb(55, color.R, color.G, color.B)),
                Stroke = brush, StrokeThickness = selected ? 2 : 1.2
            };
            Canvas.SetLeft(body, screen.X - body.Width / 2);
            Canvas.SetTop(body, screen.Y - body.Height / 2);
            CameraLayer.Children.Add(body);
            if (selected)
            {
                var ring = new Ellipse { Width = 30, Height = 30, Stroke = Brushes.White, StrokeThickness = 1.6, StrokeDashArray = new DoubleCollection { 2, 1.5 } };
                Canvas.SetLeft(ring, screen.X - 15);
                Canvas.SetTop(ring, screen.Y - 15);
                CameraLayer.Children.Add(ring);
            }
        }
    }

    private void UpdateLightOverlay()
    {
        if (_disposed || !IsInteractive || !_renderer.IsReady || !ShowLightMarkers || _renderer.Scene is not { } scene)
        {
            if (LightLayer.Children.Count > 0) LightLayer.Children.Clear();
            LightLayer.Visibility = Visibility.Collapsed;
            _lightOverlaySignature = "";
            return;
        }
        LightLayer.Visibility = Visibility.Visible;
        var width = (float)Viewport.ActualWidth;
        var height = (float)Viewport.ActualHeight;
        if (width <= 0 || height <= 0) return;
        var key = new System.Text.StringBuilder(_selectedLightId ?? "");
        var (yaw, pitch) = _renderer.GetCameraAngles();
        var cameraPosition = _renderer.GetCameraPosition();
        key.Append(FormattableString.Invariant($"|{yaw:0.0}|{pitch:0.0}|{cameraPosition.X:0.###},{cameraPosition.Y:0.###},{cameraPosition.Z:0.###}|{width:0}x{height:0}"));
        foreach (var l in scene.Lights)
            key.Append(FormattableString.Invariant($"|{l.Id}:{l.Enabled}:{l.Kind}:{l.Position.X:0.##},{l.Position.Y:0.##},{l.Position.Z:0.##}:{l.Direction.X:0.##},{l.Direction.Y:0.##},{l.Direction.Z:0.##}:{l.OuterAngle:0.#}:{l.InnerAngle:0.#}:{l.Range:0.#}"));
        if (key.ToString() == _lightOverlaySignature) return;
        _lightOverlaySignature = key.ToString();
        LightLayer.Children.Clear();
        foreach (var light in scene.Lights.Where(l => l.Enabled))
        {
            var world = new Vector3(light.Position.X, light.Position.Y, light.Position.Z);
            if (_renderer.ProjectToScreen(world, width, height) is not Vector2 screen) continue;
            var selected = string.Equals(light.Id, _selectedLightId, StringComparison.Ordinal);
            var color = light.Kind switch
            {
                LightKind.Directional => Color.FromRgb(255, 214, 102),
                LightKind.Spot => Color.FromRgb(120, 211, 255),
                _ => Color.FromRgb(255, 159, 110)
            };
            var brush = new SolidColorBrush(color);
            if (selected)
            {
                var ring = new Ellipse
                {
                    Width = 30, Height = 30, Stroke = Brushes.White, StrokeThickness = 2,
                    StrokeDashArray = new DoubleCollection { 2, 1.5 },
                    Fill = new SolidColorBrush(Color.FromArgb(42, 255, 255, 255))
                };
                Canvas.SetLeft(ring, screen.X - 15);
                Canvas.SetTop(ring, screen.Y - 15);
                LightLayer.Children.Add(ring);
            }
            var direction = new Vector3(light.Direction.X, light.Direction.Y, light.Direction.Z);
            if (direction.LengthSquared() < 1e-6f) direction = -Vector3.UnitY;
            direction = Vector3.Normalize(direction);
            if (light.Kind == LightKind.Point)
            {
                AddLightDisc(screen, brush, selected ? 13 : 10);
                foreach (var radius in new[] { 15f, 23f })
                {
                    var halo = new Ellipse
                    {
                        Width = radius * 2, Height = radius * 2, Stroke = brush, StrokeThickness = 1,
                        Opacity = 0.55, StrokeDashArray = new DoubleCollection { 3, 3 }
                    };
                    Canvas.SetLeft(halo, screen.X - radius);
                    Canvas.SetTop(halo, screen.Y - radius);
                    LightLayer.Children.Add(halo);
                }
                continue;
            }
            var basisRight = Vector3.Zero;
            var basisUp = Vector3.Zero;
            if (light.Kind == LightKind.Spot)
            {
                var reference = MathF.Abs(Vector3.Dot(direction, Vector3.UnitY)) > 0.95f ? Vector3.UnitX : Vector3.UnitY;
                basisRight = Vector3.Normalize(Vector3.Cross(direction, reference));
                basisUp = Vector3.Normalize(Vector3.Cross(basisRight, direction));
            }
            var rayLength = light.Kind == LightKind.Spot ? Math.Clamp(light.Range, 0.2f, 500f) : 1.1f;
            var sides = light.Kind == LightKind.Spot
                ? new[] { light.OuterAngle * 0.5f, -light.OuterAngle * 0.5f, light.InnerAngle * 0.5f, -light.InnerAngle * 0.5f }
                : [0f];
            for (var i = 0; i < sides.Length; i++)
            {
                var radians = sides[i] * MathF.PI / 180f;
                var side = direction;
                if (light.Kind == LightKind.Spot)
                {
                    side = Vector3.Normalize(direction * MathF.Cos(radians) + basisUp * MathF.Sin(radians));
                }
                if (_renderer.ProjectToScreen(world + side * rayLength, width, height) is not Vector2 rayEnd) continue;
                var line = new Line
                {
                    X1 = screen.X, Y1 = screen.Y, X2 = rayEnd.X, Y2 = rayEnd.Y,
                    Stroke = brush, StrokeThickness = selected ? 2 : 1.4, Opacity = i >= 2 ? 0.85 : 0.65
                };
                LightLayer.Children.Add(line);
                if (i == 0)
                {
                    var dx = rayEnd.X - screen.X;
                    var dy = rayEnd.Y - screen.Y;
                    if (dx * dx + dy * dy > 25f)
                    {
                        var angle = MathF.Atan2(dy, dx);
                        foreach (var spread in new[] { 2.6f, -2.6f })
                        {
                            var head = new Line
                            {
                                X1 = rayEnd.X, Y1 = rayEnd.Y,
                                X2 = rayEnd.X + MathF.Cos(angle + spread) * 8f,
                                Y2 = rayEnd.Y + MathF.Sin(angle + spread) * 8f,
                                Stroke = brush, StrokeThickness = selected ? 2 : 1.4
                            };
                            LightLayer.Children.Add(head);
                        }
                    }
                }
            }
            if (light.Kind == LightKind.Spot)
            {
                // Draw the outer and inner cone circles at the light's range, like Blender's
                // spot light gizmo, so range and both cone angles are visible at a glance.
                foreach (var (angle, dashed) in new[] { (light.OuterAngle * 0.5f, false), (light.InnerAngle * 0.5f, true) })
                {
                    var radians = angle * MathF.PI / 180f;
                    var radius = MathF.Tan(radians) * rayLength;
                    var center = world + direction * rayLength;
                    var ringPoints = new PointCollection(48);
                    for (var step = 0; step < 48; step++)
                    {
                        var theta = MathF.Tau * step / 48;
                        var point3 = center + (basisRight * MathF.Cos(theta) + basisUp * MathF.Sin(theta)) * radius;
                        if (_renderer.ProjectToScreen(point3, width, height) is Vector2 projected) ringPoints.Add(new Point(projected.X, projected.Y));
                    }
                    if (ringPoints.Count >= 3)
                    {
                        var ring = new Polyline
                        {
                            Points = ringPoints, Stroke = brush, StrokeThickness = selected ? 1.6 : 1.1,
                            Opacity = dashed ? 0.45 : 0.65
                        };
                        if (dashed) ring.StrokeDashArray = new DoubleCollection { 3, 3 };
                        LightLayer.Children.Add(ring);
                    }
                }
            }
            AddLightDisc(screen, brush, selected ? 13 : 10, light.Kind == LightKind.Directional);
        }
    }

    private void AddLightDisc(Vector2 screen, Brush brush, double size, bool ringOnly = false)
    {
        var disc = new Ellipse
        {
            Width = size, Height = size, Stroke = brush, StrokeThickness = 2,
            Fill = ringOnly ? new SolidColorBrush(Color.FromArgb(110, 255, 255, 255)) : brush
        };
        Canvas.SetLeft(disc, screen.X - size / 2);
        Canvas.SetTop(disc, screen.Y - size / 2);
        LightLayer.Children.Add(disc);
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
            // Never feed a viewport-spanning hull to WPF: huge polygons clip inconsistently
            // and leave thick accent seams around the panel border. A selection that fills the
            // whole frame does not need an extra contour anyway.
            if (hull.Any(p => !float.IsFinite(p.X) || !float.IsFinite(p.Y) ||
                              p.X < -4 || p.Y < -4 || p.X > width + 4 || p.Y > height + 4)) continue;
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
        if (!IsInteractive || !_renderer.IsReady || string.IsNullOrEmpty(_gizmoModelId)
            || _renderer.GetGizmoAnchor(_gizmoModelId, _gizmoNodeName) is not Vector3 anchor)
        {
            _gizmoBuiltKey = "";
            _gizmoScreenCenter = default;
            GizmoLayer.Visibility = Visibility.Collapsed;
            return;
        }
        var width = (float)Viewport.ActualWidth;
        var height = (float)Viewport.ActualHeight;
        if (_renderer.ProjectToScreen(anchor, width, height) is not Vector2 projected) { _gizmoBuiltKey = ""; _gizmoScreenCenter = default; GizmoLayer.Visibility = Visibility.Collapsed; return; }
        _gizmoScreenCenter = projected;
        var buildKey = $"{_gizmoModelId}|{_gizmoNodeName}|{_gizmoMode}|{width:0.##}x{height:0.##}";
        if (_gizmoBuiltKey == buildKey)
        {
            // Keep the captured handle alive while dragging: move the existing
            // handles instead of rebuilding them every frame. A render transform
            // moves lines, polygons and labels alike, not only Canvas children.
            var shift = projected - _gizmoBuiltCenter;
            foreach (FrameworkElement child in GizmoLayer.Children)
            {
                if (child.RenderTransform is TranslateTransform translate)
                {
                    translate.X = shift.X;
                    translate.Y = shift.Y;
                }
                else
                {
                    child.RenderTransform = new TranslateTransform(shift.X, shift.Y);
                }
            }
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
        void AttachDrag(FrameworkElement handle, int axisIndex, Vector2 dir, bool angular = false, float radiusPixels = 60f, Vector2 ellipseA = default, Vector2 ellipseB = default)
        {
            handle.MouseLeftButtonDown += (_, e) =>
            {
                _gizmoDragAxis = axisIndex; _gizmoDragDirection = dir; _gizmoDragStart = e.GetPosition(Viewport); _gizmoApplied = 0f;
                var down = e.GetPosition(Viewport);
                _gizmoUseScreenAngle = false;
                _gizmoLastAngle = 0f;
                _gizmoAngularRadius = MathF.Max(12f, radiusPixels);
                if (angular)
                {
                    var dragCenter = _gizmoScreenCenter;
                    var local = new Vector2((float)(down.X - dragCenter.X), (float)(down.Y - dragCenter.Y)) / _gizmoAngularRadius;
                    _gizmoDragEllipseA = ellipseA;
                    _gizmoDragEllipseB = ellipseB;
                    var det = ellipseA.X * ellipseB.Y - ellipseA.Y * ellipseB.X;
                    if (MathF.Abs(det) >= 0.12f)
                    {
                        // The ring is a screen-space ellipse
                        // centre + (A cos(theta) + B sin(theta)) * R.
                        // Recover that parameter theta from the grabbed point
                        // so the rotation follows the ring itself, not the
                        // pointer's angle around the screen centre. This keeps
                        // every ring (tilted, face-on or oblique) aligned with
                        // the dragged handle and the rotation it produces.
                        var cos = (local.X * ellipseB.Y - local.Y * ellipseB.X) / det;
                        var sin = (ellipseA.X * local.Y - ellipseA.Y * local.X) / det;
                        _gizmoLastAngle = MathF.Atan2(sin, cos);
                        _gizmoUseScreenAngle = true;
                    }
                    else
                    {
                        // Nearly edge-on ring: the ellipse collapses to a line
                        // and solving for theta is ill-conditioned. Drag along
                        // the ring's tangent direction and convert the travel
                        // with the same angular radius as a normal ring.
                        var major = ellipseA.LengthSquared() >= ellipseB.LengthSquared() ? ellipseA : ellipseB;
                        if (major.LengthSquared() < 1e-6f) major = new Vector2(1, 0);
                        _gizmoDragDirection = Vector2.Normalize(new Vector2(-major.Y, major.X));
                    }
                }
                handle.CaptureMouse(); e.Handled = true;
            };
            handle.MouseMove += (_, e) =>
            {
                if (_gizmoDragAxis != axisIndex || string.IsNullOrEmpty(_gizmoModelId)) return;
                if (e.LeftButton != MouseButtonState.Pressed) return;
                var p = e.GetPosition(Viewport);
                float amount;
                if (angular)
                {
                    if (_gizmoUseScreenAngle)
                    {
                        var dragCenter = _gizmoScreenCenter;
                        var local = new Vector2((float)(p.X - dragCenter.X), (float)(p.Y - dragCenter.Y)) / _gizmoAngularRadius;
                        var det = _gizmoDragEllipseA.X * _gizmoDragEllipseB.Y - _gizmoDragEllipseA.Y * _gizmoDragEllipseB.X;
                        if (MathF.Abs(det) < 1e-6f) return;
                        var cos = (local.X * _gizmoDragEllipseB.Y - local.Y * _gizmoDragEllipseB.X) / det;
                        var sin = (_gizmoDragEllipseA.X * local.Y - _gizmoDragEllipseA.Y * local.X) / det;
                        if (cos * cos + sin * sin < 0.01f) return;
                        var theta = MathF.Atan2(sin, cos);
                        var delta = MathF.IEEERemainder(theta - _gizmoLastAngle, MathF.Tau);
                        _gizmoLastAngle = theta;
                        amount = delta * 180f / MathF.PI;
                        if (MathF.Abs(amount) < 0.01f) return;
                    }
                    else
                    {
                        var dragVector = new Vector2((float)(p.X - _gizmoDragStart.X), (float)(p.Y - _gizmoDragStart.Y));
                        var along = Vector2.Dot(dragVector, _gizmoDragDirection);
                        var incremental = along - _gizmoApplied;
                        if (MathF.Abs(incremental) < 0.01f) return;
                        _gizmoApplied = along;
                        amount = incremental / _gizmoAngularRadius * 180f / MathF.PI;
                        if (MathF.Abs(amount) < 0.01f) return;
                    }
                }
                else
                {
                    var deltaVec = new Vector2((float)(p.X - _gizmoDragStart.X), (float)(p.Y - _gizmoDragStart.Y));
                    var along = Vector2.Dot(deltaVec, _gizmoDragDirection);
                    var incremental = along - _gizmoApplied;
                    if (MathF.Abs(incremental) < 0.01f) return;
                    _gizmoApplied = along;
                    var worldDelta = incremental * _renderer.ScreenScaleAt(anchor, height);
                    amount = _gizmoMode == "Move" ? worldDelta : _gizmoMode == "Rotate" ? incremental * 0.6f : incremental * 0.01f;
                }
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
                // Rings are built in screen space with a fixed pixel radius: a world
                // sized ring becomes enormous when the target is the active camera
                // itself (the ring centre sits almost on the near plane).
                var e1 = axis == 0 ? Vector3.UnitY : axis == 1 ? Vector3.UnitZ : Vector3.UnitX;
                var e2 = axis == 0 ? Vector3.UnitZ : axis == 1 ? Vector3.UnitX : Vector3.UnitY;
                const float ringRadiusPixels = 64f;
                const int segments = 48;
                var cameraBasis = _renderer.GetCameraBasis();
                var ellipseA = new Vector2(Vector3.Dot(e1, cameraBasis.Right), -Vector3.Dot(e1, cameraBasis.Up));
                var ellipseB = new Vector2(Vector3.Dot(e2, cameraBasis.Right), -Vector3.Dot(e2, cameraBasis.Up));
                var points = new PointCollection(segments + 1);
                for (var i = 0; i <= segments; i++)
                {
                    var angle = MathF.Tau * i / segments;
                    var point = center + (ellipseA * MathF.Cos(angle) + ellipseB * MathF.Sin(angle)) * ringRadiusPixels;
                    points.Add(new Point(point.X, point.Y));
                }
                var hit = new Polygon
                {
                    Points = points, Stroke = Brushes.Transparent, StrokeThickness = 18,
                    Fill = null, Cursor = Cursors.Hand
                };
                var ring = new Polygon
                {
                    Points = points, Stroke = new SolidColorBrush(color), StrokeThickness = 3.2,
                    StrokeLineJoin = PenLineJoin.Round, Fill = null, Cursor = Cursors.Hand,
                    IsHitTestVisible = false
                };
                AttachDrag(hit, axis, direction, true, ringRadiusPixels, ellipseA, ellipseB);
                GizmoLayer.Children.Add(hit);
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
        // Handle input at the control root and with handled-events-too so the
        // embedded viewport cannot swallow the wheel or drag gestures.
        AddHandler(PreviewMouseDownEvent, new MouseButtonEventHandler(OnViewportMouseDown), true);
        AddHandler(PreviewMouseMoveEvent, new MouseEventHandler(OnViewportMouseMove), true);
        AddHandler(PreviewMouseUpEvent, new MouseButtonEventHandler(OnViewportMouseUp), true);
        AddHandler(PreviewMouseWheelEvent, new MouseWheelEventHandler(OnViewportMouseWheel), true);
        LostMouseCapture += (_, _) => { if (!IsMouseCaptured) { _dragMode = 0; _leftDragMoved = false; } };
        _axesTimer.Tick += (_, _) => UpdateViewAxes();
        _axesTimer.Tick += (_, _) => UpdateLightOverlay();
        _axesTimer.Tick += (_, _) => UpdateCameraOverlay();
        _axesTimer.Tick += (_, _) => UpdateGizmo();
        if (IsInteractive) _axesTimer.Start();
        Viewport.BeforeRender += OnDebugBeforeRender;
        _debugTimer.Tick += (_, _) => OnDebugTimerTick();
        Loaded += (_, _) => { AttachFramePacing(); UpdateDebugTimerState(); };
        Unloaded += (_, _) => { DetachFramePacing(); _debugTimer.Stop(); StopDebugSampling(); };
    }

    private void OnDebugBeforeRender(object? sender, object? e)
    {
        if (_showDebugOverlay) _debugFrameCount++;
    }

    private void UpdateDebugTimerState()
    {
        if (_disposed || !_showDebugOverlay || !IsLoaded)
        {
            _debugTimer.Stop();
            return;
        }
        _debugLastFrameCount = _debugFrameCount;
        _debugLastTimestamp = Stopwatch.GetTimestamp();
        _debugLastGpuRefresh = 0;
        Interlocked.Exchange(ref _debugGpuBits, BitConverter.DoubleToInt64Bits(double.NaN));
        Interlocked.Exchange(ref _debugCpuBits, 0);
        Interlocked.Exchange(ref _debugMemoryBits, 0);
        _sampleCpuTimestamp = 0;
        _debugTimer.Start();
    }

    private void StopDebugSampling()
    {
        lock (_gpuCounterLock)
        {
            _gpuInstancesKey = "";
            foreach (var counter in _gpuCounters.Values) counter.Dispose();
            _gpuCounters.Clear();
            _debugGpuUnavailable = false;
        }
    }

    private void OnDebugTimerTick()
    {
        if (_disposed || !_showDebugOverlay) return;
        try
        {
            var now = Stopwatch.GetTimestamp();
            var elapsed = (now - _debugLastTimestamp) / (double)Stopwatch.Frequency;
            if (elapsed <= 0) return;
            var frames = _debugFrameCount - _debugLastFrameCount;
            _debugLastFrameCount = _debugFrameCount;
            _debugLastTimestamp = now;
            var fps = frames / elapsed;
            var frameMs = frames > 0 ? 1000.0 / fps : 0.0;
            var drawCalls = Viewport.RenderContext?.Statistics.DrawCalls ?? 0;
            var gpu = BitConverter.Int64BitsToDouble(Interlocked.Read(ref _debugGpuBits));
            var cpu = BitConverter.Int64BitsToDouble(Interlocked.Read(ref _debugCpuBits));
            var memoryMb = BitConverter.Int64BitsToDouble(Interlocked.Read(ref _debugMemoryBits));
            var inv = CultureInfo.InvariantCulture;
            var gpuText = double.IsNaN(gpu) ? "—" : gpu.ToString("0", inv) + "%";
            DebugText.Text =
                $"FPS {fps.ToString("0.0", inv)}   帧时间 {frameMs.ToString("0.0", inv)} ms   Draw Call {drawCalls}\n" +
                $"GPU {gpuText}   CPU {cpu.ToString("0.0", inv)}%   内存 {memoryMb.ToString("0", inv)} MB";
            if (Interlocked.CompareExchange(ref _debugSampling, 1, 0) == 0)
                _ = Task.Run(SampleDebugStats);
        }
        catch
        {
            // 调试浮层失败不能影响渲染主流程。
        }
    }

    private void SampleDebugStats()
    {
        try
        {
            if (_disposed || !_showDebugOverlay) return;
            var now = Stopwatch.GetTimestamp();
            try
            {
                using var process = Process.GetCurrentProcess();
                process.Refresh();
                var memoryMb = process.WorkingSet64 / (1024.0 * 1024.0);
                var cpuNow = process.TotalProcessorTime;
                var cpu = 0.0;
                if (_sampleCpuTimestamp != 0)
                {
                    var cpuElapsed = (now - _sampleCpuTimestamp) / (double)Stopwatch.Frequency;
                    if (cpuElapsed > 0)
                        cpu = (cpuNow - _sampleCpuTime).TotalSeconds / cpuElapsed / Math.Max(1, Environment.ProcessorCount) * 100.0;
                }
                _sampleCpuTime = cpuNow;
                _sampleCpuTimestamp = now;
                Interlocked.Exchange(ref _debugCpuBits, BitConverter.DoubleToInt64Bits(Math.Clamp(cpu, 0.0, 100.0)));
                Interlocked.Exchange(ref _debugMemoryBits, BitConverter.DoubleToInt64Bits(Math.Max(0.0, memoryMb)));
            }
            catch
            {
                // 进程采样失败时保留上一次值。
            }
            var gpu = ProbeGpuUsage(now);
            Interlocked.Exchange(ref _debugGpuBits, BitConverter.DoubleToInt64Bits(gpu));
        }
        finally
        {
            Interlocked.Exchange(ref _debugSampling, 0);
        }
    }

    private double ProbeGpuUsage(long now)
    {
        lock (_gpuCounterLock)
        {
            if (_debugGpuUnavailable) return double.NaN;
            try
            {
                if (now - _debugLastGpuRefresh > Stopwatch.Frequency * 2)
                {
                    _debugLastGpuRefresh = now;
                    RefreshGpuCounters();
                }
                if (_gpuCounters.Count == 0) return double.NaN;
                var max = 0.0;
                foreach (var counter in _gpuCounters.Values)
                {
                    var value = counter.NextValue();
                    if (value > max) max = value;
                }
                return Math.Clamp(max, 0.0, 100.0);
            }
            catch (Exception ex)
            {
                _debugGpuUnavailable = true;
                SceneRenderer.DbgWarning("GPU 占用采样不可用，调试浮层将隐藏该指标", ex);
                _gpuInstancesKey = "";
                foreach (var counter in _gpuCounters.Values) counter.Dispose();
                _gpuCounters.Clear();
                return double.NaN;
            }
        }
    }

    private void RefreshGpuCounters()
    {
        var category = new PerformanceCounterCategory("GPU Engine");
        var pidTag = $"pid_{Environment.ProcessId}_";
        var names = category.GetInstanceNames()
            .Where(name => name.Contains(pidTag, StringComparison.Ordinal))
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
        var key = string.Join("|", names);
        if (key == _gpuInstancesKey) return;
        foreach (var counter in _gpuCounters.Values) counter.Dispose();
        _gpuCounters.Clear();
        _gpuInstancesKey = key;
        foreach (var name in names)
        {
            try { _gpuCounters[name] = new PerformanceCounter("GPU Engine", "Utilization Percentage", name, true); }
            catch { }
        }
    }

    /// <summary>
    /// 把视口在 CompositionTarget.Rendering 上的回调改为由本控件按 MaxFps 节流转发。反射目标为
    /// HelixToolkit.Nex.Wpf 1.5.0 的私有方法；找不到时保持上游原有行为，不影响渲染。
    /// </summary>
    private void AttachFramePacing()
    {
        if (_disposed || _framePacingAttached) return;
        try
        {
            var method = typeof(HelixViewport).GetMethod("OnCompositionRendering", BindingFlags.Instance | BindingFlags.NonPublic);
            if (method is null || method.GetParameters().Length != 2) return;
            _viewportCompositionHandler = (EventHandler)Delegate.CreateDelegate(typeof(EventHandler), Viewport, method);
            CompositionTarget.Rendering -= _viewportCompositionHandler;
            CompositionTarget.Rendering += OnPacedCompositionRendering;
            _framePacingAttached = true;
        }
        catch (Exception ex)
        {
            _viewportCompositionHandler = null;
            SceneRenderer.DbgWarning("帧率限制初始化失败，回退到无限制渲染", ex);
        }
    }

    private void DetachFramePacing()
    {
        if (!_framePacingAttached) return;
        _framePacingAttached = false;
        CompositionTarget.Rendering -= OnPacedCompositionRendering;
        if (_viewportCompositionHandler is not null)
            CompositionTarget.Rendering -= _viewportCompositionHandler;
        _viewportCompositionHandler = null;
        _lastPacedFrameTimestamp = 0;
        _lastPacedRenderingTime = TimeSpan.MinValue;
    }

    private void OnPacedCompositionRendering(object? sender, EventArgs e)
    {
        if (_disposed || _viewportCompositionHandler is null) return;
        // 会话重建时上游会重新订阅自己的回调，这里持续移除，保证只有一个入口在节流。
        CompositionTarget.Rendering -= _viewportCompositionHandler;
        var limit = _framePacingLimit;
        if (limit <= 0)
        {
            _lastPacedFrameTimestamp = 0;
            _viewportCompositionHandler(sender, e);
            return;
        }
        if (e is RenderingEventArgs args)
        {
            if (args.RenderingTime == _lastPacedRenderingTime) return;
        }
        var now = Stopwatch.GetTimestamp();
        var interval = (long)(Stopwatch.Frequency / (double)limit);
        // 以“上一实际渲染帧”为基准判断是否超过帧率上限；容差用于吸收合成帧落点与调度抖动。
        var tolerance = Math.Max((long)(Stopwatch.Frequency * 0.001), interval / 10);
        if (_lastPacedFrameTimestamp != 0 && now - _lastPacedFrameTimestamp < interval - tolerance)
        {
            // 不能只是丢弃合成帧：HelixViewport 在上游回调里调用 InvalidateVisual 维持 WPF 的
            // 渲染循环，跳过上游后若也不标记脏区，WPF 将停止派发 Rendering，造成周期性的长帧。
            // 这里只重新呈现上一帧（不重绘 3D），保持循环与呈现节奏。
            Viewport.InvalidateVisual();
            return;
        }
        _lastPacedFrameTimestamp = now;
        if (e is RenderingEventArgs accepted) _lastPacedRenderingTime = accepted.RenderingTime;
        _viewportCompositionHandler(sender, e);
    }

    private bool EnsureInitialized()
    {
        if (_disposed) return false;
        if (_initialized) return _renderer.IsReady && !_renderer.IsFaulted;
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
            _renderer.EngineFaulted -= OnRendererEngineFault;
            _renderer.EngineFaulted += OnRendererEngineFault;
            Viewport.EngineFaulted -= OnViewportEngineFault;
            Viewport.EngineFaulted += OnViewportEngineFault;
            Viewport.Engine = _renderer.Engine;
            Viewport.ViewportClient = _renderer.ViewportClient;
            Viewport.CameraController = null;
            AttachFramePacing();
            Viewport.IsHitTestVisible = IsInteractive;
            if (IsInteractive) _axesTimer.Start(); else _axesTimer.Stop();
            _renderer.RendererChanged -= ApplyRendererEffect;
            _renderer.RendererChanged += ApplyRendererEffect;
            _renderer.ShaderStatusChanged -= OnShaderStatusChanged;
            _renderer.ShaderStatusChanged += OnShaderStatusChanged;
            ViewportHost.Effect = _rendererEffect;
            ApplyShaderMode();
            StatusPanel.Visibility = ShowStatusOverlay ? Visibility.Visible : Visibility.Collapsed;
            if (ShowStatusOverlay) StatusText.Text = "中键拖动旋转视角 · 右键拖动平移 · 滚轮缩放 · 左键单击选择";
            UpdateViewAxes();
            return true;
        }
        catch (Exception ex)
        {
            SceneRenderer.DbgWarning("渲染器初始化失败", ex);
            DetachViewport();
            UnwireRenderer();
            try { _renderer.Dispose(); } catch { }
            _initialized = false;
            StatusText.Text = "渲染器不可用：" + ex.Message;
            StatusPanel.Visibility = Visibility.Visible;
            return false;
        }
    }

    private void UnwireRenderer()
    {
        _renderer.EngineFaulted -= OnRendererEngineFault;
        _renderer.RendererChanged -= ApplyRendererEffect;
        _renderer.ShaderStatusChanged -= OnShaderStatusChanged;
    }

    private void OnViewportEngineFault(object? sender, Exception error)
    {
        if (_disposed || _recovering) return;
        _renderer.NotifyEngineFault(error);
    }

    private void OnRendererEngineFault(Exception error)
    {
        if (_disposed) return;
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(() => OnRendererEngineFault(error)));
            return;
        }
        if (_recovering)
        {
            _faultDuringRecovery = true;
            return;
        }
        if (_faultRecoveryAttempts >= 1)
        {
            ShowFaultStatus(error);
            return;
        }
        _ = RecoverRendererAsync(error);
    }

    private void ShowFaultStatus(Exception error)
    {
        StatusText.Text = "渲染器不可用：GPU 停止响应（" + error.Message + "）";
        StatusPanel.Visibility = Visibility.Visible;
    }

    private async Task RecoverRendererAsync(Exception error)
    {
        _recovering = true;
        _faultDuringRecovery = false;
        _faultRecoveryAttempts++;
        SceneRenderer.DbgWarning("GPU 渲染器故障，尝试重新初始化视图", error);
        StatusText.Text = "渲染器不可用：GPU 停止响应，正在重新初始化渲染器…";
        StatusPanel.Visibility = Visibility.Visible;
        try
        {
            if (_lastScene is null)
            {
                ShowFaultStatus(error);
                return;
            }
            try { Viewport.Engine = null; } catch { }
            UnwireRenderer();
            _renderer.Dispose();
            _renderer = new SceneRenderer();
            _initialized = false;
            await LoadSceneAsync(_lastScene, _lastAssets!, _lastGraphics, CancellationToken.None);
            if (_faultDuringRecovery || _renderer.IsFaulted)
                throw new InvalidOperationException("GPU 仍未恢复");
        }
        catch (Exception ex)
        {
            SceneRenderer.DbgWarning("渲染器故障恢复失败", ex);
            ShowFaultStatus(ex);
        }
        finally
        {
            _recovering = false;
        }
    }

    private void OnViewportMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!IsInteractive || !_renderer.IsReady) return;
        // Left clicks on the view widget/overlay controls belong to those controls;
        // navigation buttons work anywhere on the canvas.
        if (IsOverlaySource(e.OriginalSource) && e.ChangedButton == MouseButton.Left) return;
        var point = e.GetPosition(Viewport);
        _downPoint = point;
        _lastPoint = point;
        // Middle drag orbits the view, right drag pans, and a left click selects.
        // Plain left drag on the canvas does not navigate; object handles use the left button.
        if (e.ChangedButton == MouseButton.Middle)
            _dragMode = 1;
        else if (e.ChangedButton == MouseButton.Right)
            _dragMode = 2;
        else if (e.ChangedButton == MouseButton.Left)
        {
            _dragMode = 3;
            _leftDragMoved = false;
        }
        else return;
        CaptureMouse();
        e.Handled = true;
    }

    private bool IsOverlaySource(object? source)
    {
        for (var current = source as DependencyObject; current is not null && !ReferenceEquals(current, this);
             current = VisualTreeHelper.GetParent(current))
        {
            if (ReferenceEquals(current, ViewAxes) || ReferenceEquals(current, GizmoLayer)) return true;
        }
        return false;
    }

    private void OnViewportMouseMove(object sender, MouseEventArgs e)
    {
        if (!IsInteractive || _dragMode == 0 || !_renderer.IsReady) return;
        var point = e.GetPosition(Viewport);
        var dx = (float)(point.X - _lastPoint.X);
        var dy = (float)(point.Y - _lastPoint.Y);
        if (_dragMode == 1) _renderer.OrbitCamera(dx * 0.25f, dy * 0.25f);
        else if (_dragMode == 2) _renderer.PanCamera(dx, dy, (float)Viewport.ActualHeight);
        else if (_dragMode == 3)
        {
            if (!_leftDragMoved && Math.Abs(point.X - _downPoint.X) + Math.Abs(point.Y - _downPoint.Y) > 5)
                _leftDragMoved = true;
        }
        _lastPoint = point;
        UpdateViewAxes();
        UpdateLightOverlay();
        UpdateCameraOverlay();
        UpdateGizmo();
        UpdateOutline();
        e.Handled = true;
    }

    private void OnViewportMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragMode == 0) return;
        if (_dragMode == 3 && _renderer.IsReady)
        {
            var point = e.GetPosition(Viewport);
            if (!_leftDragMoved && Math.Abs(point.X - _downPoint.X) + Math.Abs(point.Y - _downPoint.Y) < 6)
            {
                var clicked = new Vector2((float)point.X, (float)point.Y);
                SceneClicked?.Invoke(clicked);
                var width = (float)Viewport.ActualWidth;
                var height = (float)Viewport.ActualHeight;
                if (PickMode == "model")
                {
                    var picked = _renderer.PickModelAt(clicked, width, height);
                    if (!string.IsNullOrEmpty(picked) && string.Equals(picked, _gizmoModelId, StringComparison.Ordinal)
                        && _renderer.PickNodeAt(picked, clicked, width, height, 18f) is { } node)
                    {
                        NodePicked?.Invoke(node.ModelId, node.NodeName);
                    }
                    else
                    {
                        ModelPicked?.Invoke(picked);
                    }
                }
                else if (PickMode == "light")
                {
                    if (_renderer.PickLightAt(clicked, width, height) is { } light) LightPicked?.Invoke(light);
                    else SelectionCleared?.Invoke();
                }
                else if (PickMode == "camera" && _renderer.Scene is { } scene)
                {
                    string? picked = null;
                    var best = 20f;
                    foreach (var shot in scene.CameraShots.Where(c => c.Enabled))
                    {
                        if (_renderer.ProjectToScreen(new Vector3(shot.Position.X, shot.Position.Y, shot.Position.Z), width, height) is not Vector2 screen) continue;
                        var distance = Vector2.Distance(clicked, screen);
                        if (distance <= best) { best = distance; picked = shot.Id; }
                    }
                    if (picked is not null) CameraPicked?.Invoke(picked);
                    else SelectionCleared?.Invoke();
                }
            }
        }
        _dragMode = 0;
        if (IsMouseCaptured) ReleaseMouseCapture();
        e.Handled = true;
    }

    private void OnViewportMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (!IsInteractive || !_renderer.IsReady) return;
        if (IsOverlaySource(e.OriginalSource)) return;
        _renderer.ZoomCamera(e.Delta > 0 ? 0.9f : 1.1f);
        UpdateViewAxes();
        UpdateLightOverlay();
        UpdateCameraOverlay();
        UpdateGizmo();
        e.Handled = true;
    }

    private void UpdateViewAxes()
    {
        if (_disposed || !_renderer.IsReady || !IsInteractive)
        {
            ViewAxes.Visibility = Visibility.Collapsed;
            return;
        }
        ViewAxes.Visibility = Visibility.Visible;
        var (yaw, pitch) = _renderer.GetCameraAngles();
        var key = FormattableString.Invariant($"{yaw:0.0}|{pitch:0.0}");
        if (key == _axesKey && ViewAxes.Children.Count > 0) return;
        _axesKey = key;
        ViewAxes.Children.Clear();
        _viewAxisTargets.Clear();
        var basis = _renderer.GetCameraBasis();
        const float cx = 48, cy = 48, length = 25;
        var axes = new (Vector3 Dir, string Label, Color Color)[]
        {
            (Vector3.UnitX, "X", Color.FromRgb(247, 96, 96)),
            (-Vector3.UnitX, "-X", Color.FromRgb(247, 96, 96)),
            (Vector3.UnitY, "Y", Color.FromRgb(82, 222, 128)),
            (-Vector3.UnitY, "-Y", Color.FromRgb(82, 222, 128)),
            (Vector3.UnitZ, "Z", Color.FromRgb(96, 165, 250))
            , (-Vector3.UnitZ, "-Z", Color.FromRgb(96, 165, 250))
        };
        foreach (var (dir, label, color) in axes.OrderByDescending(a => Vector3.Dot(a.Dir, basis.Forward)))
        {
            var dx = Vector3.Dot(dir, basis.Right) * length;
            var dy = -Vector3.Dot(dir, basis.Up) * length;
            var brush = new SolidColorBrush(color);
            var isNegative = label.StartsWith("-", StringComparison.Ordinal);
            ViewAxes.Children.Add(new Line
            {
                X1 = cx, Y1 = cy, X2 = cx + dx, Y2 = cy + dy,
                Stroke = brush, StrokeThickness = isNegative ? 1.8 : 2.4, Opacity = isNegative ? 0.65 : 1,
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round
            });
            var dot = new Ellipse { Width = 18, Height = 18, Fill = brush, Stroke = Brushes.Black, StrokeThickness = 0.7 };
            Canvas.SetLeft(dot, cx + dx - 9);
            Canvas.SetTop(dot, cy + dy - 9);
            ViewAxes.Children.Add(dot);
            var text = new TextBlock { Text = label, FontSize = 10, FontWeight = FontWeights.Bold, Foreground = Brushes.White };
            Canvas.SetLeft(text, cx + dx - 4);
            Canvas.SetTop(text, cy + dy - 7);
            ViewAxes.Children.Add(text);
            _viewAxisTargets.Add((new Point(cx + dx, cy + dy), dir));
        }
        var center = new Ellipse { Width = 7, Height = 7, Fill = Brushes.White };
        Canvas.SetLeft(center, cx - 3.5);
        Canvas.SetTop(center, cy - 3.5);
        ViewAxes.Children.Add(center);
    }

    private void OnViewAxesDown(object sender, MouseButtonEventArgs e)
    {
        if (!IsInteractive || !_renderer.IsReady) return;
        var p = e.GetPosition(ViewAxes);
        foreach (var target in _viewAxisTargets)
        {
            if ((p - target.Center).Length > 11) continue;
            _renderer.SetEditorViewDirection(target.Direction);
            _axesKey = "";
            UpdateViewAxes();
            e.Handled = true;
            return;
        }
        if ((p - new Point(48, 48)).Length <= 13)
        {
            _renderer.SnapToNearestAxisView();
            _axesKey = "";
            UpdateViewAxes();
            e.Handled = true;
            return;
        }
        _axesDragging = true;
        _axesLast = p;
        ViewAxes.CaptureMouse();
        e.Handled = true;
    }

    private void OnViewAxesMove(object sender, MouseEventArgs e)
    {
        if (!_axesDragging || !_renderer.IsReady) return;
        var p = e.GetPosition(ViewAxes);
        var dx = (float)(p.X - _axesLast.X);
        var dy = (float)(p.Y - _axesLast.Y);
        if (Math.Abs(dx) + Math.Abs(dy) > 0.01f) _renderer.OrbitCamera(dx * 0.35f, dy * 0.35f);
        _axesLast = p;
        e.Handled = true;
    }

    private void OnViewAxesUp(object sender, MouseEventArgs e)
    {
        _axesDragging = false;
        if (ViewAxes.IsMouseCaptured) ViewAxes.ReleaseMouseCapture();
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
        if (!_recovering) _faultRecoveryAttempts = 0;
        _lastScene = scene;
        _lastAssets = assets;
        _lastGraphics = graphics;
        if (_renderer.IsFaulted || Viewport.IsEngineFaulted)
        {
            try { Viewport.Engine = null; } catch { }
            UnwireRenderer();
            _renderer.Dispose();
            _renderer = new SceneRenderer();
            _initialized = false;
        }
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
                UnwireRenderer();
                try { _renderer.Dispose(); } catch { }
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
        _rendererEffect.Apply(p.Exposure, p.Contrast, p.Saturation, p.Temperature, p.Tint,
            p.Vignette, p.Grain, p.Pixelate, p.Invert, p.Sepia, p.Scanline, p.Gamma, 0f, p.Hue, p.Highlight, p.Curve, p.ColorFilter);
        ApplyShaderMode();
    }

    private void OnShaderStatusChanged(object? sender, EventArgs e)
    {
        if (_disposed) return;
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(ApplyShaderMode));
            return;
        }
        ApplyShaderMode();
    }

    /// <summary>
    /// Image 模式（节点图 GPU 通道生效）时移除旧 WPF 调色效果，避免重复调色；
    /// 非 Image 模式或节点图通道无可用画面时恢复旧 WPF 效果。
    /// </summary>
    private void ApplyShaderMode()
    {
        if (_disposed) return;
        bool imageMode = _renderer.ShaderStatus.IsImageMode;
        var effect = ViewportHost.Effect;
        if (imageMode)
        {
            if (effect is not null)
            {
                ViewportHost.Effect = null;
                ViewportHost.InvalidateVisual();
                Viewport.InvalidateVisual();
            }
        }
        else if (!ReferenceEquals(effect, _rendererEffect))
        {
            ViewportHost.Effect = _rendererEffect;
            ViewportHost.InvalidateVisual();
            Viewport.InvalidateVisual();
        }
    }

    /// <summary>Releases any drag capture so a closed editor cannot leave the mouse stuck.</summary>
    public void ResetInteraction()
    {
        _dragMode = 0;
        _leftDragMoved = false;
        _axesDragging = false;
        _gizmoDragAxis = -1;
        if (Viewport.IsMouseCaptured) Viewport.ReleaseMouseCapture();
        if (ViewAxes.IsMouseCaptured) ViewAxes.ReleaseMouseCapture();
        foreach (UIElement child in GizmoLayer.Children)
            if (child.IsMouseCaptured) child.ReleaseMouseCapture();
        if (GizmoLayer.IsMouseCaptured) GizmoLayer.ReleaseMouseCapture();
        if (Mouse.Captured is DependencyObject captured && (ReferenceEquals(captured, this) || IsAncestorOf(captured)))
            Mouse.Capture(null);
    }

    /// <summary>Release the viewport before its engine and world.</summary>
    public void DisposeRenderer()
    {
        if (_disposed) return;
        _disposed = true;
        DetachFramePacing();
        _axesTimer.Stop();
        ResetInteraction();
        Viewport.EngineFaulted -= OnViewportEngineFault;
        UnwireRenderer();
        // Let the viewport release its WPF interop resources while it still owns a live
        // render context (the same order as the upstream WPF sample). Detaching the engine
        // first rebuilds the viewport session during WPF shutdown and can deadlock the GPU.
        SceneRenderer.Dbg("viewport dispose begin");
        try { Viewport.Dispose(); }
        catch (Exception ex) { SceneRenderer.DbgWarning("viewport dispose 失败", ex); }
        SceneRenderer.Dbg("viewport dispose end");
        _renderer.Dispose();
    }
}
