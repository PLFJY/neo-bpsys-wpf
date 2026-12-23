using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Extensions.Logging;
using neo_bpsys_wpf.Helix3D.Controls;
using neo_bpsys_wpf.Helix3D.Services;

namespace neo_bpsys_wpf.Helix3D.Controls;

/// <summary>Timeline editor for camera, light, model and bone keyframe clips with a live 3D preview.</summary>
public partial class KeyframeEditorView : UserControl
{
    private readonly ILogger<KeyframeEditorView> _log = PluginLogger.For<KeyframeEditorView>();

    private void LogWarning(string message, Exception? exception = null) =>
        _log.LogWarning(exception, "[Helix3D] {Message}", message);

    private void LogError(string message, Exception exception) =>
        _log.LogError(exception, "[Helix3D] {Message}", message);

    private const double TimelineRowHeight = 28;
    private const double TimelineRulerHeight = 26;
    private const double TimelineLeftPad = 12;
    private const double TimelineRightPad = 28;

    private readonly PackageService _packages;
    private readonly AssetLibraryService _assets;
    private readonly Helix3DSettingsService _settings;
    private readonly Helix3DPackage _package;
    private readonly HelixSceneView _scene;
    private readonly Func<Task>? _save;
    private readonly DispatcherTimer _timer = new(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(16) };
    private readonly Dictionary<string, TextBox> _fields = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TextBox> _easingFields = new(StringComparer.Ordinal);
    private readonly Dictionary<KeyframeEasing, ComboBoxItem> _easingItems = [];
    private readonly List<TrackRow> _rows = [];
    private KeyframeClip? _clip;
    private KeyframeTrack? _track;
    private Keyframe? _selectedKey;
    private string _target = "";
    private string _property = "position";
    private string _bone = "";
    private float _time;
    private bool _playing;
    private bool _updating;
    private bool _dragging;
    private string _dragMode = "";
    private DateTime _lastTick;
    private double _zoom = 1.0;
    private bool _panning;
    private Point _panStart;
    private double _panStartOffset;
    private bool _closed;
    private bool _saving;
    private bool _saveAgain;
    private string _headerSignature = "";
    private string? _initialTarget;
    private string? _initialClipId;
    private bool _showBones = true;
    private string _framedCameraTarget = "";
    private Keyframe? _keyClipboard;
    private string _keyClipboardProperty = "";

    /// <summary>参数面板；选中动作时由编辑器停靠到右侧边栏。</summary>
    public FrameworkElement ParamsPanel => ParamsCard;

    private sealed class TrackRow
    {
        public string Property { get; init; } = "";
        public string DisplayName { get; init; } = "";
        public bool IsBone { get; init; }
        public string BoneName { get; init; } = "";
        public KeyframeTrack? Track { get; set; }
    }

    /// <summary>Raised when the user asks to collapse the embedded editor panel.</summary>
    public event EventHandler? CloseRequested;

    /// <summary>Create a keyframe editor bound to a package and an optional save delegate.</summary>
    public KeyframeEditorView(PackageService packages, AssetLibraryService assets,
        Helix3DSettingsService settings, Helix3DPackage package, HelixSceneView scene, Func<Task>? save = null,
        string? initialTarget = null, string? initialClipId = null)
    {
        _packages = packages;
        _assets = assets;
        _settings = settings;
        _package = package;
        _scene = scene;
        _save = save;
        _initialTarget = initialTarget;
        _initialClipId = initialClipId;
        InitializeComponent();
        BuildEasingItems();
        _timer.Tick += OnTimerTick;
        Loaded += OnLoaded;
        IsVisibleChanged += OnIsVisibleChanged;
        _scene.GizmoDragged += OnPreviewGizmoDragged;
        _scene.GizmoDragCompleted += OnPreviewGizmoDragCompleted;
    }

    /// <summary>Detaches the shared canvas from keyframe preview without disposing the main renderer.</summary>
    public void Deactivate()
    {
        _playing = false;
        _timer.Stop();
        BtnPlay.Content = "播放";
        _dragging = false;
        _dragMode = "";
        try
        {
            if (TimelineCanvas.IsMouseCaptured) TimelineCanvas.ReleaseMouseCapture();
            if (TrackHeaderScroll.IsMouseCaptured) TrackHeaderScroll.ReleaseMouseCapture();
            EndPan();
        }
        catch (Exception ex) { LogWarning("关键帧编辑器释放鼠标捕获失败", ex); }
        try
        {
            _scene.ResetInteraction();
            _scene.SetGizmoTarget(null, null);
            _scene.SetOutlineTargets(null);
            _scene.ShowLightMarkers = false;
            _scene.SelectedLightId = null;
            _scene.ShowCameraMarkers = false;
            _scene.SelectedCameraId = null;
            var renderer = _scene.Renderer;
            if (renderer is not null)
            {
                renderer.KeyframePreviewTarget = null;
                renderer.KeyframePreviewTime = null;
            }
        }
        catch (Exception ex) { LogWarning("关键帧编辑器重置预览状态失败", ex); }
    }

    /// <summary>Reattaches the shared canvas to this keyframe clip.</summary>
    public void Activate()
    {
        if (_closed) return;
        UpdatePreviewTarget();
        SetTime(_time);
    }

    /// <summary>Releases the timers and event handlers owned by this embedded editor.</summary>
    public void Shutdown()
    {
        if (_closed) return;
        _closed = true;
        _playing = false;
        _timer.Stop();
        _timer.Tick -= OnTimerTick;
        try
        {
            if (_selectedKey is not null && _track is not null) UpdateSelectedKeyFromFields();
        }
        catch (Exception ex) { LogWarning("关键帧编辑器提交字段失败", ex); }
        Deactivate();
        _scene.GizmoDragged -= OnPreviewGizmoDragged;
        _scene.GizmoDragCompleted -= OnPreviewGizmoDragCompleted;
    }

    /// <summary>Selects the edited camera, light or model and optionally one of its keyframe clips.</summary>
    public void SelectTarget(string target, string? clipId = null)
    {
        _initialTarget = target;
        _initialClipId = clipId;
        if (!IsLoaded || _closed) return;
        ApplyTargetSelection(target, clipId);
    }

    private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsVisible || _closed) return;
        Deactivate();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_closed) return;
            InitializeTarget();
            BuildEasingItemsIfNeeded();
            UpdatePreviewTarget();
            SetPreviewGizmoMode("Move");
            SetTime(_time);
            StatusText.Text = "关键帧编辑器已就绪";
        }
        catch (Exception ex)
        {
            LogError("关键帧编辑器预览加载失败", ex);
            if (!_closed) StatusText.Text = "预览加载失败：" + ex.Message;
        }
    }

    private void BuildEasingItems()
    {
        _easingItems.Clear();
        CmbEasing.Items.Clear();
        var itemStyle = TryFindResource("EasingItemStyle") as Style;
        foreach (var (group, items) in KeyframeEasingCatalog.Groups)
        {
            var header = new ComboBoxItem
            {
                Content = group,
                IsEnabled = false,
                IsHitTestVisible = false
            };
            if (itemStyle is not null) header.Style = itemStyle;
            CmbEasing.Items.Add(header);
            foreach (var (easing, name) in items)
            {
                var item = new ComboBoxItem { Content = name, Tag = easing };
                if (itemStyle is not null) item.Style = itemStyle;
                _easingItems[easing] = item;
                CmbEasing.Items.Add(item);
            }
        }
    }

    private void BuildEasingItemsIfNeeded()
    {
        if (CmbEasing.Items.Count > 0) return;
        BuildEasingItems();
    }

    private void InitializeTarget()
    {
        var target = _initialTarget ?? "";
        var valid = target switch
        {
            _ when target.StartsWith("camera:", StringComparison.Ordinal) =>
                _package.Scene.CameraShots.Any(c => "camera:" + c.Id == target),
            _ when target.StartsWith("light:", StringComparison.Ordinal) =>
                _package.Scene.Lights.Any(l => "light:" + l.Id == target),
            _ when target.StartsWith("model:", StringComparison.Ordinal) =>
                _package.Scene.Models.Any(m => "model:" + m.Id == target),
            _ => false
        };
        if (!valid)
        {
            var shot = _package.Scene.CameraShots.FirstOrDefault();
            var light = _package.Scene.Lights.FirstOrDefault();
            var model = _package.Scene.Models.FirstOrDefault();
            target = shot is not null ? "camera:" + shot.Id
                : light is not null ? "light:" + light.Id
                : model is not null ? "model:" + model.Id
                : "";
        }
        ApplyTargetSelection(target, target == _initialTarget ? _initialClipId : null);
    }

    private void ApplyTargetSelection(string target, string? clipId)
    {
        var prev = _updating;
        _updating = true;
        try
        {
            _target = target;
            ChkShowBones.Visibility = target.StartsWith("model:", StringComparison.Ordinal)
                ? Visibility.Visible
                : Visibility.Collapsed;
            _property = PropertyOptions(TargetKind()).FirstOrDefault().Tag ?? "position";
            _bone = "";
            _track = null;
            _selectedKey = null;
            _clip = ResolveClip(target, clipId);
            SelectTrack();
            RefreshTracks();
            RebuildFields();
            UpdateTimelineLabel();
        }
        finally
        {
            _updating = prev;
        }
        UpdatePreviewTarget();
        SetTime(_time);
        UpdateTimelineLabel();
    }

    private KeyframeClip? ResolveClip(string target, string? clipId)
    {
        var clips = _package.Scene.Keyframes.Where(k => k.Target == target).ToList();
        if (!string.IsNullOrEmpty(clipId))
        {
            var byId = clips.FirstOrDefault(c => c.Id == clipId);
            if (byId is not null) return byId;
        }
        return clips.FirstOrDefault();
    }

    private string TargetDisplayName()
    {
        return TargetKind() switch
        {
            "camera" => "相机 · " + Display(CurrentCamera()?.Name, "未命名相机"),
            "light" => "光源 · " + Display(CurrentLight()?.Name, "未命名光源"),
            "model" => "模型 · " + Display(CurrentModel()?.Name, "未命名模型"),
            _ => "关键帧动画"
        };
    }

    private static List<(string Tag, string Name)> PropertyOptions(string kind) => kind switch
    {
        "camera" =>
        [
            ("position", "位置"), ("target", "观察目标"), ("fov", "视场角"), ("focalLength", "焦距"),
            ("magnification", "放大倍率"), ("exposure", "曝光"), ("whiteBalance", "白平衡"), ("aperture", "光圈 F 值")
        ],
        "light" =>
        [
            ("position", "位置"), ("direction", "方向"), ("color", "颜色"), ("intensity", "强度"),
            ("range", "范围"), ("innerAngle", "内锥角"), ("outerAngle", "外锥角")
        ],
        _ =>
        [
            ("position", "位置"), ("rotation", "旋转"), ("scale", "缩放")
        ]
    };

    private string TargetKind()
    {
        var i = _target.IndexOf(':');
        return i > 0 ? _target[..i] : "";
    }

    private string TargetId() => _target[(TargetIdStart())..];

    private int TargetIdStart()
    {
        var i = _target.IndexOf(':');
        return i > 0 ? i + 1 : 0;
    }

    private LightConfig? CurrentLight() =>
        TargetKind() == "light" ? _package.Scene.Lights.FirstOrDefault(l => l.Id == TargetId()) : null;

    private ModelInstance? CurrentModel() =>
        TargetKind() == "model" ? _package.Scene.Models.FirstOrDefault(m => m.Id == TargetId()) : null;

    private CameraShotConfig? CurrentCamera() =>
        TargetKind() == "camera" ? _package.Scene.CameraShots.FirstOrDefault(c => c.Id == TargetId()) : null;

    private string TrackProperty =>
        _property == "boneRotation" && !string.IsNullOrEmpty(_bone) ? $"bone:{_bone}:rotation" : _property;

    private static string ValueTypeOf(string property)
    {
        if (property.Equals("color", StringComparison.OrdinalIgnoreCase)) return "color";
        if (property is "position" or "target" or "direction" or "rotation" or "scale") return "vector";
        return property.StartsWith("bone:", StringComparison.OrdinalIgnoreCase) ? "vector" : "scalar";
    }

    private static bool TryParseBoneProperty(string property, out string bone)
    {
        bone = "";
        if (!property.StartsWith("bone:", StringComparison.OrdinalIgnoreCase)) return false;
        var parts = property.Split(':', 3);
        if (parts.Length < 2) return false;
        bone = parts[1];
        return true;
    }

    private void ApplyTrackProperty(string property)
    {
        if (TryParseBoneProperty(property, out var bone))
        {
            _property = "boneRotation";
            _bone = bone;
        }
        else
        {
            _property = property;
            _bone = "";
        }
    }

    private void SelectTrack()
    {
        _track = _clip?.Tracks.FirstOrDefault(t => string.Equals(t.Property, TrackProperty, StringComparison.OrdinalIgnoreCase));
        _selectedKey = _track?.Keys.FirstOrDefault(k => MathF.Abs(k.Time - _time) < 0.02f);
    }

    private void RefreshTracks()
    {
        RebuildRows();
        UpdateTimelineLabel();
    }

    private static string FriendlyProperty(string property) => property switch
    {
        "position" => "位置",
        "target" => "观察目标",
        "direction" => "方向",
        "rotation" => "旋转",
        "scale" => "缩放",
        "color" => "颜色",
        "fov" => "视场角",
        "focalLength" => "焦距",
        "magnification" => "放大倍率",
        "exposure" => "曝光",
        "whiteBalance" => "白平衡",
        "aperture" => "光圈 F 值",
        "intensity" => "强度",
        "range" => "范围",
        "innerAngle" => "内锥角",
        "outerAngle" => "外锥角",
        _ when TryParseBoneProperty(property, out var bone) => "骨骼 " + bone + " 旋转",
        _ => property
    };

    private static string Display(string? value, string fallback) => string.IsNullOrWhiteSpace(value) ? fallback : value;

    private (float Scalar, Vec3Value Vector, ColorValue Color) CaptureCurrentValue()
    {
        var property = _property;
        var vector = new Vec3Value(0, 0, 0);
        var scalar = 0f;
        var color = ColorValue.White;
        var kind = TargetKind();
        if (kind == "camera")
        {
            var shot = CurrentCamera();
            // 预览视口为便于观察会移动观察相机（FrameCameras/拖拽视角），它不等同于镜头配置；
            // 记录关键帧必须取镜头自身的值，否则会把编辑视角误写成相机位置/目标。
            var fov = shot?.Fov ?? 40f;
            scalar = property switch
            {
                "fov" => fov,
                "focalLength" => shot?.FocalLength > 0 ? shot.FocalLength : 36f / (2f * MathF.Tan(fov * MathF.PI / 360f)),
                "magnification" => shot?.Magnification ?? 1f,
                "exposure" => shot?.Exposure ?? 0f,
                "whiteBalance" => shot?.WhiteBalance ?? 6500f,
                "aperture" => shot?.Aperture ?? 2.8f,
                _ => 0f
            };
            if (shot is not null)
                vector = property == "target" ? shot.Target : shot.Position;
        }
        else if (kind == "light")
        {
            var light = CurrentLight();
            if (light is not null)
            {
                vector = property switch
                {
                    "direction" => light.Direction,
                    _ => light.Position
                };
                color = light.Color;
                scalar = property switch
                {
                    "intensity" => light.Intensity,
                    "range" => light.Range,
                    "innerAngle" => light.InnerAngle,
                    "outerAngle" => light.OuterAngle,
                    _ => scalar
                };
            }
        }
        else if (kind == "model")
        {
            var model = CurrentModel();
            if (model is not null)
            {
                vector = property switch
                {
                    "rotation" => model.Transform.Rotation,
                    "scale" => model.Transform.Scale,
                    _ => model.Transform.Position
                };
                if (property == "boneRotation" && model.Nodes.TryGetValue(_bone, out var node))
                    vector = node.Rotation;
            }
        }
        return (scalar, vector, color);
    }

    private KeyframeClip EnsureClip()
    {
        var clip = _clip is not null && _clip.Target == _target
            ? _clip
            : _package.Scene.Keyframes.FirstOrDefault(k => k.Target == _target);
        if (clip is null)
        {
            clip = new KeyframeClip
            {
                Target = _target,
                Name = TargetDisplayName(),
                Duration = MathF.Max(0.1f, ParseDuration()),
                Loop = ChkLoop.IsChecked == true,
                BlendWeight = Math.Clamp(ParseFloat(TxtBlend, 1f), 0f, 1f)
            };
            _package.Scene.Keyframes.Add(clip);
        }
        _clip = clip;
        return clip;
    }

    private static KeyframeTrack EnsureTrack(KeyframeClip clip, string property, string? displayName = null)
    {
        var track = clip.Tracks.FirstOrDefault(t => string.Equals(t.Property, property, StringComparison.OrdinalIgnoreCase));
        if (track is null)
        {
            track = new KeyframeTrack
            {
                Property = property,
                DisplayName = string.IsNullOrWhiteSpace(displayName) ? FriendlyProperty(property) : displayName,
                ValueType = ValueTypeOf(property)
            };
            clip.Tracks.Add(track);
        }
        return track;
    }

    private void OnCaptureKey(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_target)) { StatusText.Text = "请先选择目标"; return; }
        RebuildRows();
        var row = SelectedRow();
        if (row is null)
        {
            var property = TrackProperty;
            var isBone = TryParseBoneProperty(property, out var bone);
            row = new TrackRow
            {
                Property = property,
                DisplayName = FriendlyProperty(property),
                IsBone = isBone,
                BoneName = isBone ? bone : ""
            };
        }
        AddKeyframe(row, _time);
    }

    private void AddKeyframe(TrackRow row, float time)
    {
        try
        {
            if (string.IsNullOrEmpty(_target)) { StatusText.Text = "请先选择目标"; return; }
            var clip = EnsureClip();
            time = Math.Clamp(time, 0, MathF.Max(0.1f, clip.Duration));
            var track = EnsureTrack(clip, row.Property, row.DisplayName);
            ApplyTrackProperty(row.Property);
            _clip = clip;
            _track = track;
            var key = track.GetOrCreate(time);
            key.Time = time;
            var (scalar, vector, color) = CaptureCurrentValue();
            key.Value = scalar;
            key.Vector = vector;
            key.Color = color;
            _selectedKey = key;
            _time = time;
            TxtTime.Text = _time.ToString("0.###", CultureInfo.InvariantCulture);
            UpdateRendererPreview();
            RefreshTracks();
            RebuildFields();
            KeyStatus.Text = $"已记录 {FriendlyProperty(row.Property)} @ {key.Time:0.##} 秒";
            StatusText.Text = "关键帧已记录；保存后写回 3D 包";
        }
        catch (Exception ex)
        {
            LogError("记录关键帧失败", ex);
            StatusText.Text = "记录失败：" + ex.Message;
        }
    }

    private void RebuildFields()
    {
        var prev = _updating;
        _updating = true;
        try
        {
            _fields.Clear();
            FieldsPanel.Children.Clear();
            EasingPanel.Children.Clear();
            _easingFields.Clear();
            var prop = _track?.Property ?? TrackProperty;
            var valueType = ValueTypeOf(prop);
            var (scalar, vector, color) = CaptureCurrentValue();
            var key = _selectedKey;
            TxtKeyTime.Text = (key?.Time ?? _time).ToString("0.###", CultureInfo.InvariantCulture);
            if (valueType == "scalar")
            {
                AddField("value", "数值", (key?.Value ?? scalar).ToString("0.####", CultureInfo.InvariantCulture));
            }
            else if (valueType == "color")
            {
                var v = key?.Color ?? color;
                AddField("r", "红", v.R.ToString("0.####", CultureInfo.InvariantCulture));
                AddField("g", "绿", v.G.ToString("0.####", CultureInfo.InvariantCulture));
                AddField("b", "蓝", v.B.ToString("0.####", CultureInfo.InvariantCulture));
                AddField("a", "透明度", v.A.ToString("0.####", CultureInfo.InvariantCulture));
            }
            else
            {
                var v = key?.Vector ?? vector;
                var suffix = IsAngleVector(prop) ? "(°)" : "";
                AddField("x", "X" + suffix, v.X.ToString("0.####", CultureInfo.InvariantCulture));
                AddField("y", "Y" + suffix, v.Y.ToString("0.####", CultureInfo.InvariantCulture));
                AddField("z", "Z" + suffix, v.Z.ToString("0.####", CultureInfo.InvariantCulture));
            }
            AddEasingField("bx1", "贝塞尔 X1", key?.BezierX1 ?? 0.25f);
            AddEasingField("by1", "贝塞尔 Y1", key?.BezierY1 ?? 0.1f);
            AddEasingField("bx2", "贝塞尔 X2", key?.BezierX2 ?? 0.75f);
            AddEasingField("by2", "贝塞尔 Y2", key?.BezierY2 ?? 0.9f);
            AddEasingField("amplitude", "振幅", key?.Amplitude ?? 1f);
            AddEasingField("frequency", "频率", key?.Frequency ?? 3f);
            AddEasingField("damping", "阻尼", key?.Damping ?? 0.35f);
            if (key is not null && _easingItems.TryGetValue(key.Easing, out var item))
            {
                CmbEasing.SelectedItem = item;
                CmbEasing.IsEnabled = true;
            }
            else
            {
                CmbEasing.SelectedItem = null;
                CmbEasing.IsEnabled = _selectedKey is not null;
            }
        }
        finally
        {
            _updating = prev;
        }
        DrawTimeline();
        DrawEasingPreview();
    }

    private void AddField(string id, string label, string value)
    {
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 5) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(88) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
        var box = new TextBox { Text = value };
        Grid.SetColumn(box, 1);
        box.LostFocus += OnKeyFieldCommitted;
        box.KeyDown += OnKeyFieldKeyDown;
        grid.Children.Add(box);
        FieldsPanel.Children.Add(grid);
        _fields[id] = box;
    }

    private static bool IsAngleVector(string property) =>
        property.Equals("rotation", StringComparison.OrdinalIgnoreCase)
        || (property.StartsWith("bone:", StringComparison.OrdinalIgnoreCase)
            && property.EndsWith(":rotation", StringComparison.OrdinalIgnoreCase));

    private void AddEasingField(string id, string label, float value)
    {
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 4) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(88) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
        var box = new TextBox { Text = value.ToString("0.####", CultureInfo.InvariantCulture) };
        Grid.SetColumn(box, 1);
        box.LostFocus += OnKeyFieldCommitted;
        box.KeyDown += OnKeyFieldKeyDown;
        grid.Children.Add(box);
        EasingPanel.Children.Add(grid);
        _easingFields[id] = box;
    }

    private void OnEasingPreviewSizeChanged(object sender, SizeChangedEventArgs e) => DrawEasingPreview();

    private void DrawEasingPreview()
    {
        if (EasingPreviewCanvas is null) return;
        var canvas = EasingPreviewCanvas;
        var width = canvas.ActualWidth;
        var height = canvas.ActualHeight;
        if (width < 24 || height < 24) return;
        canvas.Children.Clear();

        var gridBrush = new SolidColorBrush(Color.FromRgb(42, 52, 66));
        var baselinePen = new Pen(new SolidColorBrush(Color.FromRgb(74, 86, 106)), 1) { DashStyle = new DashStyle([3, 3], 0) };
        const double pad = 10;
        var plotWidth = width - pad * 2;
        var plotHeight = height - pad * 2;

        for (var i = 1; i < 4; i++)
        {
            var x = pad + plotWidth * i / 4.0;
            canvas.Children.Add(new Line
            {
                X1 = x, X2 = x, Y1 = pad, Y2 = height - pad, Stroke = gridBrush, StrokeThickness = 1
            });
        }
        for (var i = 1; i < 3; i++)
        {
            var y = pad + plotHeight * i / 3.0;
            canvas.Children.Add(new Line
            {
                X1 = pad, X2 = width - pad, Y1 = y, Y2 = y, Stroke = gridBrush, StrokeThickness = 1
            });
        }
        canvas.Children.Add(new Line
        {
            X1 = pad, X2 = width - pad, Y1 = height - pad, Y2 = height - pad, Stroke = gridBrush, StrokeThickness = 1
        });

        if (_selectedKey is null)
        {
            var hint = new TextBlock
            {
                Text = "选择关键帧后显示缓动曲线",
                Foreground = new SolidColorBrush(Color.FromRgb(130, 143, 165)),
                FontSize = 12
            };
            canvas.Children.Add(hint);
            hint.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Canvas.SetLeft(hint, Math.Max(0, (width - hint.DesiredSize.Width) / 2));
            Canvas.SetTop(hint, Math.Max(0, (height - hint.DesiredSize.Height) / 2));
            return;
        }

        const int sampleCount = 96;
        var values = new float[sampleCount + 1];
        var min = 0f;
        var max = 1f;
        for (var i = 0; i <= sampleCount; i++)
        {
            values[i] = KeyframeEvaluator.EvaluateEasing(_selectedKey, i / (float)sampleCount);
            if (values[i] < min) min = values[i];
            if (values[i] > max) max = values[i];
        }
        var span = MathF.Max(0.001f, max - min);
        min -= span * 0.08f;
        max += span * 0.08f;
        span = max - min;

        // 标记 0 与 1 两条基准线，过冲、弹性与阻尼曲线超出时仍能直观看出偏离。
        foreach (var level in new[] { 0f, 1f })
        {
            var y = pad + (1 - (level - min) / span) * plotHeight;
            canvas.Children.Add(new Line
            {
                X1 = pad, X2 = width - pad, Y1 = y, Y2 = y, Stroke = baselinePen.Brush,
                StrokeThickness = 1, StrokeDashArray = new DoubleCollection { 3, 3 }
            });
        }

        var curve = new Polyline
        {
            Stroke = new SolidColorBrush(Color.FromRgb(122, 162, 247)),
            StrokeThickness = 2.2,
            StrokeLineJoin = PenLineJoin.Round,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round
        };
        for (var i = 0; i <= sampleCount; i++)
        {
            var x = pad + plotWidth * i / sampleCount;
            var y = pad + (1 - (values[i] - min) / span) * plotHeight;
            curve.Points.Add(new Point(x, y));
        }
        canvas.Children.Add(curve);

        var label = new TextBlock
        {
            Text = KeyframeEasingCatalog.NameOf(_selectedKey.Easing),
            Foreground = new SolidColorBrush(Color.FromRgb(180, 191, 208)),
            FontSize = 11
        };
        canvas.Children.Add(label);
        Canvas.SetLeft(label, pad);
        Canvas.SetTop(label, 2);
    }

    private static float ParseFloat(TextBox box, float fallback) =>
        float.TryParse(box.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : fallback;

    private void OnKeyFieldCommitted(object sender, RoutedEventArgs e) => UpdateSelectedKeyFromFields();

    private void OnKeyFieldKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        UpdateSelectedKeyFromFields();
        e.Handled = true;
    }

    private void UpdateSelectedKeyFromFields()
    {
        if (_selectedKey is null || _track is null) return;
        var key = _selectedKey;
        if (float.TryParse(TxtKeyTime.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var t))
            key.Time = Math.Clamp(t, 0, _clip?.Duration ?? 5f);
        var valueType = ValueTypeOf(_track.Property);
        if (valueType == "scalar")
        {
            key.Value = ParseFloat(_fields["value"], key.Value);
        }
        else if (valueType == "color")
        {
            key.Color = new ColorValue(
                ParseFloat(_fields["r"], key.Color.R), ParseFloat(_fields["g"], key.Color.G),
                ParseFloat(_fields["b"], key.Color.B), ParseFloat(_fields["a"], key.Color.A));
        }
        else
        {
            key.Vector = new Vec3Value(
                ParseFloat(_fields["x"], key.Vector.X), ParseFloat(_fields["y"], key.Vector.Y),
                ParseFloat(_fields["z"], key.Vector.Z));
        }
        key.BezierX1 = ParseFloat(_easingFields["bx1"], key.BezierX1);
        key.BezierY1 = ParseFloat(_easingFields["by1"], key.BezierY1);
        key.BezierX2 = ParseFloat(_easingFields["bx2"], key.BezierX2);
        key.BezierY2 = ParseFloat(_easingFields["by2"], key.BezierY2);
        key.Amplitude = ParseFloat(_easingFields["amplitude"], key.Amplitude);
        key.Frequency = ParseFloat(_easingFields["frequency"], key.Frequency);
        key.Damping = ParseFloat(_easingFields["damping"], key.Damping);
        _track.Keys.Sort((a, b) => a.Time.CompareTo(b.Time));
        DrawTimeline();
        DrawEasingPreview();
    }

    private void OnUpdateKey(object sender, RoutedEventArgs e)
    {
        if (_selectedKey is null) { KeyStatus.Text = "请先在时间线上选择一个关键帧"; return; }
        UpdateSelectedKeyFromFields();
        KeyStatus.Text = "关键帧已更新";
        StatusText.Text = "关键帧已更新；保存后写回 3D 包";
    }

    private void OnDeleteKey(object sender, RoutedEventArgs e)
    {
        if (_selectedKey is null || _track is null) { KeyStatus.Text = "请先选择一个关键帧"; return; }
        _track.Keys.Remove(_selectedKey);
        _selectedKey = null;
        if (_clip is not null && _track.Keys.Count == 0) _clip.Tracks.Remove(_track);
        RefreshTracks();
        RebuildFields();
        StatusText.Text = "关键帧已删除";
    }

    private async void OnEasingChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updating || _selectedKey is null || CmbEasing.SelectedItem is not ComboBoxItem { Tag: KeyframeEasing easing }) return;
        if (_selectedKey.Easing == easing) return;
        try
        {
            UpdateSelectedKeyFromFields();
            _selectedKey.Easing = easing;
            KeyStatus.Text = "插值：" + KeyframeEasingCatalog.NameOf(easing);
            DrawTimeline();
            DrawEasingPreview();
            await PersistAsync("插值已更新并保存");
        }
        catch (Exception ex)
        {
            LogError("更新关键帧插值失败", ex);
            KeyStatus.Text = "插值更新失败：" + ex.Message;
        }
    }

    private async Task PersistAsync(string message)
    {
        if (_saving) { _saveAgain = true; return; }
        _saving = true;
        try
        {
            do
            {
                _saveAgain = false;
                await _packages.SaveAsync(_package);
            } while (_saveAgain && !_closed);
            if (!_closed) StatusText.Text = message;
        }
        catch (Exception ex)
        {
            LogError("保存关键帧片段失败", ex);
            if (!_closed) StatusText.Text = "保存失败：" + ex.Message;
        }
        finally
        {
            _saving = false;
        }
    }

    private void OnTimeCommitted(object sender, RoutedEventArgs e)
    {
        if (float.TryParse(TxtTime.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var t)) SetTime(t);
    }

    private void OnTimeKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { OnTimeCommitted(sender, e); e.Handled = true; }
    }

    private float Duration() => MathF.Max(0.1f, _clip?.Duration ?? ParseDuration());

    private void SetTime(float time)
    {
        var duration = Duration();
        _time = Math.Clamp(time, 0, duration);
        TxtTime.Text = _time.ToString("0.###", CultureInfo.InvariantCulture);
        UpdateRendererPreview();
        DrawTimeline();
    }

    private float ParseDuration() =>
        float.TryParse(TxtDuration.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && d > 0.1f ? d : 5f;

    private void OnDurationCommitted(object sender, RoutedEventArgs e)
    {
        var duration = ParseDuration();
        if (_clip is not null) _clip.Duration = duration;
        SetTime(Math.Min(_time, duration));
        UpdateTimelineLabel();
    }

    private void OnDurationKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        OnDurationCommitted(sender, e);
        e.Handled = true;
    }

    private void OnLoopChanged(object sender, RoutedEventArgs e)
    {
        if (_clip is not null) _clip.Loop = ChkLoop.IsChecked == true;
        DrawTimeline();
    }

    private void OnBlendCommitted(object sender, RoutedEventArgs e)
    {
        var value = Math.Clamp(ParseFloat(TxtBlend, 1f), 0f, 1f);
        TxtBlend.Text = value.ToString("0.###", CultureInfo.InvariantCulture);
        if (_clip is null) return;
        _clip.BlendWeight = value;
        UpdateRendererPreview();
    }

    private void OnBlendKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        OnBlendCommitted(sender, e);
        e.Handled = true;
    }

    private async void OnPlayPause(object sender, RoutedEventArgs e)
    {
        if (_playing)
        {
            _playing = false;
            _timer.Stop();
            BtnPlay.Content = "播放";
            return;
        }
        if (_clip is null) { StatusText.Text = "当前目标还没有关键帧"; return; }
        if (_time >= _clip.Duration - 0.01f) _time = 0;
        _playing = true;
        _lastTick = DateTime.UtcNow;
        _timer.Start();
        BtnPlay.Content = "暂停";
    }

    private void OnStop(object sender, RoutedEventArgs e)
    {
        _playing = false;
        _timer.Stop();
        BtnPlay.Content = "播放";
        SetTime(0);
    }

    private void OnTimerTick(object? sender, EventArgs e)
    {
        if (!_playing || _clip is null) return;
        var now = DateTime.UtcNow;
        var delta = (float)(now - _lastTick).TotalSeconds;
        _lastTick = now;
        var next = _time + delta;
        if (next >= _clip.Duration)
        {
            if (_clip.Loop || ChkLoop.IsChecked == true) next = _clip.Duration <= 0 ? 0 : next % _clip.Duration;
            else
            {
                next = _clip.Duration;
                _playing = false;
                _timer.Stop();
                BtnPlay.Content = "播放";
            }
        }
        SetTime(next);
    }

    // ---------------------------------------------------------------- Preview target / renderer state

    private void UpdatePreviewTarget()
    {
        if (_closed) return;
        var kind = TargetKind();
        var id = TargetId();
        _scene.ShowLightMarkers = false;
        _scene.SelectedLightId = null;
        _scene.ShowCameraMarkers = false;
        _scene.SelectedCameraId = null;
        _scene.SetOutlineTargets(null);
        _scene.SetGizmoTarget(null, null);
        switch (kind)
        {
            case "light":
                if (_package.Scene.Lights.Any(l => l.Id == id))
                {
                    _scene.ShowLightMarkers = true;
                    _scene.SelectedLightId = id;
                    _scene.SetGizmoTarget("light:" + id, null);
                }
                break;
            case "model":
                if (_package.Scene.Models.Any(m => m.Id == id))
                {
                    _scene.SetOutlineTargets([id]);
                    _scene.SetGizmoTarget(id, null);
                }
                break;
            case "camera":
                if (_package.Scene.CameraShots.Any(c => c.Id == id))
                {
                    _scene.ShowCameraMarkers = true;
                    _scene.SelectedCameraId = id;
                    _scene.SetGizmoTarget("camera:" + id, null);
                    if (!string.Equals(_framedCameraTarget, _target, StringComparison.Ordinal))
                    {
                        _framedCameraTarget = _target;
                        _scene.Renderer?.FrameCameras();
                        _scene.RefreshGizmo();
                    }
                }
                break;
            default:
                break;
        }
        if (kind != "camera") _framedCameraTarget = "";
        UpdateRendererPreview();
    }

    private void OnPreviewGizmoDragged(string modelId, string? nodeName, int axis, float amount)
    {
        if (_updating || _closed || !IsVisible) return;
        var kind = TargetKind();
        var id = TargetId();
        if ((kind == "camera" && modelId != "camera:" + id)
            || (kind == "light" && modelId != "light:" + id)
            || (kind == "model" && modelId != id)) return;
        if (!string.IsNullOrEmpty(nodeName)) return;
        var mode = _scene.GizmoMode;
        var clip = EnsureClip();
        if (kind == "camera")
        {
            var camera = CurrentCamera();
            if (camera is null) return;
            if (mode == "Move")
            {
                var track = EnsureTrack(clip, "position", "位置");
                var next = AddAxis(KeyframeEvaluator.EvaluateVector(track, _time, camera.Position), axis, amount);
                WriteVectorKey(track, next);
                camera.Position = next;
                ActivateDragTrack(track);
            }
            else if (mode == "Rotate")
            {
                var track = EnsureTrack(clip, "target", "观察目标");
                var current = KeyframeEvaluator.EvaluateVector(track, _time, camera.Target);
                var offset = new Vec3Value(current.X - camera.Position.X, current.Y - camera.Position.Y, current.Z - camera.Position.Z);
                var rotated = RotateVector(offset, axis, amount);
                var next = new Vec3Value(camera.Position.X + rotated.X, camera.Position.Y + rotated.Y, camera.Position.Z + rotated.Z);
                WriteVectorKey(track, next);
                camera.Target = next;
                ActivateDragTrack(track);
            }
            else
            {
                var track = EnsureTrack(clip, "fov", "视场角");
                var current = KeyframeEvaluator.EvaluateScalar(track, _time, camera.Fov <= 0 ? 40f : camera.Fov);
                var next = Math.Clamp(current * MathF.Exp(amount), 5f, 140f);
                WriteScalarKey(track, next);
                camera.Fov = next;
                ActivateDragTrack(track);
            }
            _scene.RefreshGizmo();
            KeyStatus.Text = $"{(_track?.DisplayName ?? "位置")} @ {_time:0.##} 秒已更新";
            return;
        }
        if (kind == "light")
        {
            var light = CurrentLight();
            if (light is null) return;
            if (mode == "Move")
            {
                var track = EnsureTrack(clip, "position", "位置");
                var next = AddAxis(KeyframeEvaluator.EvaluateVector(track, _time, light.Position), axis, amount);
                WriteVectorKey(track, next);
                light.Position = next;
                ActivateDragTrack(track);
            }
            else if (mode == "Rotate")
            {
                var track = EnsureTrack(clip, "direction", "方向");
                var next = RotateVector(KeyframeEvaluator.EvaluateVector(track, _time, light.Direction), axis, amount);
                WriteVectorKey(track, next);
                light.Direction = next;
                ActivateDragTrack(track);
            }
            else
            {
                var track = EnsureTrack(clip, "range", "范围");
                var current = KeyframeEvaluator.EvaluateScalar(track, _time, light.Range <= 0 ? 10f : light.Range);
                var next = Math.Clamp(current * MathF.Exp(amount), 0.2f, 500f);
                WriteScalarKey(track, next);
                light.Range = next;
                ActivateDragTrack(track);
            }
            _scene.Renderer.RefreshLight(light.Id);
            _scene.RefreshGizmo();
            KeyStatus.Text = $"{(_track?.DisplayName ?? "位置")} @ {_time:0.##} 秒已更新";
            return;
        }
        if (kind == "model")
        {
            var model = CurrentModel();
            if (model is null) return;
            if (mode == "Move")
            {
                var track = EnsureTrack(clip, "position", "位置");
                var next = AddAxis(KeyframeEvaluator.EvaluateVector(track, _time, model.Transform.Position), axis, amount);
                WriteVectorKey(track, next);
                model.Transform.Position = next;
                ActivateDragTrack(track);
            }
            else if (mode == "Rotate")
            {
                var track = EnsureTrack(clip, "rotation", "旋转");
                var current = KeyframeEvaluator.EvaluateVector(track, _time, model.Transform.Rotation);
                var next = RotateEuler(current, axis, amount);
                WriteVectorKey(track, next);
                model.Transform.Rotation = next;
                ActivateDragTrack(track);
            }
            else
            {
                var track = EnsureTrack(clip, "scale", "缩放");
                var current = KeyframeEvaluator.EvaluateVector(track, _time, model.Transform.Scale);
                var factor = MathF.Exp(amount);
                var next = new Vec3Value(
                    Math.Clamp(current.X * (axis == 0 ? factor : 1f), 0.05f, 20f),
                    Math.Clamp(current.Y * (axis == 1 ? factor : 1f), 0.05f, 20f),
                    Math.Clamp(current.Z * (axis == 2 ? factor : 1f), 0.05f, 20f));
                WriteVectorKey(track, next);
                model.Transform.Scale = next;
                ActivateDragTrack(track);
            }
            _scene.Renderer.ApplyModelTransform(model.Id);
            _scene.RefreshGizmo();
            KeyStatus.Text = $"{(_track?.DisplayName ?? "位置")} @ {_time:0.##} 秒已更新";
        }
    }

    private void OnPreviewGizmoDragCompleted()
    {
        if (_closed || !IsVisible) return;
        _playing = false;
        _timer.Stop();
        BtnPlay.Content = "播放";
        RefreshTracks();
        RebuildFields();
        DrawTimeline();
        StatusText.Text = "关键帧已更新；保存后写回 3D 包";
    }

    private void OnGizmoModeClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string mode }) SetPreviewGizmoMode(mode);
    }

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.OriginalSource is TextBoxBase || Keyboard.Modifiers != ModifierKeys.None) return;
        if (e.Key == Key.G) { SetPreviewGizmoMode("Move"); e.Handled = true; }
        else if (e.Key == Key.R) { SetPreviewGizmoMode("Rotate"); e.Handled = true; }
        else if (e.Key == Key.S) { SetPreviewGizmoMode("Scale"); e.Handled = true; }
    }

    private void SetPreviewGizmoMode(string mode)
    {
        _scene.GizmoMode = mode;
    }

    private void ActivateDragTrack(KeyframeTrack track)
    {
        var prev = _updating;
        _updating = true;
        try
        {
            ApplyTrackProperty(track.Property);
            _track = track;
            _selectedKey = track.Keys.FirstOrDefault(k => MathF.Abs(k.Time - _time) < 0.02f);
        }
        finally
        {
            _updating = prev;
        }
    }

    private void WriteVectorKey(KeyframeTrack track, Vec3Value value)
    {
        var key = track.GetOrCreate(_time);
        key.Time = _time;
        key.Vector = value;
    }

    private void WriteScalarKey(KeyframeTrack track, float value)
    {
        var key = track.GetOrCreate(_time);
        key.Time = _time;
        key.Value = value;
    }

    private static Vec3Value AddAxis(Vec3Value value, int axis, float amount) => axis switch
    {
        0 => new Vec3Value(value.X + amount, value.Y, value.Z),
        1 => new Vec3Value(value.X, value.Y + amount, value.Z),
        _ => new Vec3Value(value.X, value.Y, value.Z + amount)
    };

    private static Vec3Value RotateVector(Vec3Value vector, int axis, float degrees)
    {
        var radians = degrees * MathF.PI / 180f;
        var cos = MathF.Cos(radians);
        var sin = MathF.Sin(radians);
        return axis switch
        {
            0 => new Vec3Value(vector.X, vector.Y * cos - vector.Z * sin, vector.Y * sin + vector.Z * cos),
            1 => new Vec3Value(vector.X * cos + vector.Z * sin, vector.Y, -vector.X * sin + vector.Z * cos),
            _ => new Vec3Value(vector.X * cos - vector.Y * sin, vector.X * sin + vector.Y * cos, vector.Z)
        };
    }

    private static Vec3Value RotateEuler(Vec3Value rotation, int axis, float degrees) => TransformValue.RotateWorld(
        rotation,
        axis == 0 ? System.Numerics.Vector3.UnitX : axis == 1 ? System.Numerics.Vector3.UnitY : System.Numerics.Vector3.UnitZ,
        degrees);

    private void UpdateRendererPreview()
    {
        if (_closed) return;
        var renderer = _scene.Renderer;
        if (renderer is null) return;
        renderer.KeyframePreviewTarget = _target;
        renderer.KeyframePreviewTime = _time;
    }

    // ---------------------------------------------------------------- Per-parameter timeline rows

    private void RebuildRows()
    {
        _rows.Clear();
        var handled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var kind = TargetKind();
        foreach (var (tag, name) in PropertyOptions(kind))
        {
            if (!handled.Add(tag)) continue;
            _rows.Add(new TrackRow { Property = tag, DisplayName = name });
        }
        if (kind == "model" && CurrentModel() is { } model)
        {
            if (_showBones)
            {
                foreach (var bone in model.Nodes.Keys.OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
                {
                    var property = $"bone:{bone}:rotation";
                    if (!handled.Add(property)) continue;
                    _rows.Add(new TrackRow
                    {
                        Property = property,
                        DisplayName = "骨骼 " + bone + " 旋转",
                        IsBone = true,
                        BoneName = bone
                    });
                }
            }
        }
        if (_clip is not null)
        {
            foreach (var track in _clip.Tracks)
            {
                if (TryParseBoneProperty(track.Property, out _) && !_showBones) continue;
                if (!handled.Add(track.Property)) continue;
                var isBone = TryParseBoneProperty(track.Property, out var bone);
                _rows.Add(new TrackRow
                {
                    Property = track.Property,
                    DisplayName = string.IsNullOrWhiteSpace(track.DisplayName) ? FriendlyProperty(track.Property) : track.DisplayName,
                    IsBone = isBone,
                    BoneName = isBone ? bone : ""
                });
            }
        }
        foreach (var row in _rows)
            row.Track = _clip?.Tracks.FirstOrDefault(t => string.Equals(t.Property, row.Property, StringComparison.OrdinalIgnoreCase));
    }

    private TrackRow? SelectedRow() =>
        _rows.FirstOrDefault(r => string.Equals(r.Property, TrackProperty, StringComparison.OrdinalIgnoreCase));

    private bool IsSelectedRow(TrackRow row) =>
        string.Equals(row.Property, TrackProperty, StringComparison.OrdinalIgnoreCase);

    private void SelectRow(TrackRow row)
    {
        ApplyTrackProperty(row.Property);
        SelectTrack();
        RebuildFields();
    }

    private void OnTrackHeaderMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        if (sender is not FrameworkElement { Tag: TrackRow row }) return;
        SelectRow(row);
        e.Handled = true;
    }

    private void BuildTrackHeaders()
    {
        var signature = _target + "|" + TrackProperty + "|" +
            string.Join("|", _rows.Select(r => $"{r.Property}:{r.DisplayName}:{r.Track?.Keys.Count ?? 0}"));
        if (signature == _headerSignature && TrackHeaderPanel.Children.Count > 0) return;
        _headerSignature = signature;
        TrackHeaderPanel.Children.Clear();
        TrackHeaderPanel.Children.Add(new Border
        {
            Height = TimelineRulerHeight,
            Background = new SolidColorBrush(Color.FromRgb(20, 26, 36)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(42, 51, 66)),
            BorderThickness = new Thickness(0, 0, 0, 1)
        });
        for (var i = 0; i < _rows.Count; i++)
        {
            var row = _rows[i];
            var selected = IsSelectedRow(row);
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.Children.Add(new TextBlock
            {
                Text = row.DisplayName,
                Margin = new Thickness(10, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                FontSize = 12,
                Foreground = selected ? Brushes.White : new SolidColorBrush(Color.FromRgb(199, 207, 219)),
                FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal,
                TextTrimming = TextTrimming.CharacterEllipsis,
                ToolTip = row.DisplayName
            });
            var border = new Border
            {
                Height = TimelineRowHeight,
                Background = selected
                    ? new SolidColorBrush(Color.FromRgb(28, 42, 61))
                    : new SolidColorBrush(i % 2 == 0 ? Color.FromRgb(16, 23, 34) : Color.FromRgb(15, 21, 32)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(27, 37, 48)),
                BorderThickness = new Thickness(0, 0, 0, 1),
                Child = grid,
                Tag = row,
                Cursor = Cursors.Hand
            };
            border.MouseLeftButtonDown += OnTrackHeaderMouseDown;
            TrackHeaderPanel.Children.Add(border);
        }
        TrackHeaderPanel.Children.Add(new Border { Height = 10, Background = Brushes.Transparent });
    }

    // ---------------------------------------------------------------- Timeline geometry / drawing

    private double PixelsPerSecond()
    {
        var duration = Duration();
        var viewport = Math.Max(200, TimelineScroll.ActualWidth - 24);
        var fit = (viewport - TimelineLeftPad - TimelineRightPad) / duration;
        return Math.Max(60, fit) * _zoom;
    }

    private double TimeToX(float time) => TimelineLeftPad + Math.Clamp(time, 0, Duration()) * PixelsPerSecond();

    private float XToTime(double x)
    {
        var duration = Duration();
        return (float)Math.Clamp((x - TimelineLeftPad) / Math.Max(1e-6, PixelsPerSecond()), 0, duration);
    }

    private static double ChooseStep(double minPixels, double pixelsPerSecond)
    {
        double[] steps = [0.01, 0.02, 0.05, 0.1, 0.2, 0.5, 1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 1800, 3600];
        foreach (var step in steps)
            if (step * pixelsPerSecond >= minPixels) return step;
        return steps[^1];
    }

    private TrackRow? RowAtY(double y)
    {
        if (y < TimelineRulerHeight) return null;
        var index = (int)((y - TimelineRulerHeight) / TimelineRowHeight);
        return index >= 0 && index < _rows.Count ? _rows[index] : null;
    }

    private void DrawTimeline()
    {
        if (_closed || !IsLoaded) return;
        RebuildRows();
        var duration = Duration();
        var pps = PixelsPerSecond();
        var viewportWidth = Math.Max(160, TimelineScroll.ActualWidth);
        var viewportHeight = Math.Max(120, TimelineScroll.ActualHeight);
        var contentWidth = Math.Max(viewportWidth - 2, TimelineLeftPad + duration * pps + TimelineRightPad);
        var contentHeight = Math.Max(viewportHeight - 2, TimelineRulerHeight + _rows.Count * TimelineRowHeight + 10);
        if (double.IsNaN(TimelineCanvas.Width) || Math.Abs(TimelineCanvas.Width - contentWidth) > 0.5)
            TimelineCanvas.Width = contentWidth;
        if (double.IsNaN(TimelineCanvas.Height) || Math.Abs(TimelineCanvas.Height - contentHeight) > 0.5)
            TimelineCanvas.Height = contentHeight;
        TimelineCanvas.Children.Clear();

        // Row backgrounds and lane lines.
        for (var i = 0; i < _rows.Count; i++)
        {
            var row = _rows[i];
            var y = TimelineRulerHeight + i * TimelineRowHeight;
            var selected = IsSelectedRow(row);
            var background = new Rectangle
            {
                Width = contentWidth,
                Height = TimelineRowHeight,
                Fill = new SolidColorBrush(selected
                    ? Color.FromRgb(28, 42, 61)
                    : (i % 2 == 0 ? Color.FromRgb(15, 21, 32) : Color.FromRgb(13, 18, 26))),
                IsHitTestVisible = false
            };
            Canvas.SetLeft(background, 0);
            Canvas.SetTop(background, y);
            TimelineCanvas.Children.Add(background);
            TimelineCanvas.Children.Add(new Line
            {
                X1 = TimelineLeftPad, X2 = contentWidth - TimelineRightPad,
                Y1 = y + TimelineRowHeight / 2, Y2 = y + TimelineRowHeight / 2,
                Stroke = new SolidColorBrush(selected ? Color.FromRgb(42, 62, 88) : Color.FromRgb(24, 34, 48)),
                StrokeThickness = 1,
                IsHitTestVisible = false
            });
            var separator = new Line
            {
                X1 = 0, X2 = contentWidth,
                Y1 = y + TimelineRowHeight - 0.5, Y2 = y + TimelineRowHeight - 0.5,
                Stroke = new SolidColorBrush(Color.FromRgb(27, 37, 48)),
                StrokeThickness = 1,
                IsHitTestVisible = false
            };
            TimelineCanvas.Children.Add(separator);
        }
        if (_rows.Count == 0)
        {
            var empty = new TextBlock
            {
                Text = "当前场景没有可制作动画的相机、光源或模型",
                FontSize = 12,
                Foreground = new SolidColorBrush(Color.FromRgb(140, 150, 165)),
                IsHitTestVisible = false
            };
            Canvas.SetLeft(empty, 16);
            Canvas.SetTop(empty, TimelineRulerHeight + 14);
            TimelineCanvas.Children.Add(empty);
        }

        // Ruler background.
        var ruler = new Rectangle
        {
            Width = contentWidth,
            Height = TimelineRulerHeight,
            Fill = new SolidColorBrush(Color.FromRgb(20, 26, 36)),
            IsHitTestVisible = false
        };
        Canvas.SetLeft(ruler, 0);
        Canvas.SetTop(ruler, 0);
        TimelineCanvas.Children.Add(ruler);

        // Ticks and grid lines.
        var major = ChooseStep(70, pps);
        var minor = major / 5;
        if (minor * pps >= 6)
        {
            var minorCount = (int)Math.Floor(duration / minor + 1e-4);
            for (var i = 1; i <= minorCount; i++)
            {
                var x = TimelineLeftPad + i * minor * pps;
                TimelineCanvas.Children.Add(new Line
                {
                    X1 = x, X2 = x,
                    Y1 = TimelineRulerHeight - 5, Y2 = TimelineRulerHeight,
                    Stroke = new SolidColorBrush(Color.FromRgb(56, 68, 86)),
                    StrokeThickness = 1,
                    IsHitTestVisible = false
                });
            }
        }
        var majorCount = (int)Math.Floor(duration / major + 1e-4);
        for (var i = 0; i <= majorCount; i++)
            DrawMajorTick((float)(i * major), contentHeight);
        if (duration - majorCount * major > major * 0.001)
            DrawMajorTick(duration, contentHeight);

        // Keyframe diamonds on every track row.
        for (var i = 0; i < _rows.Count; i++)
        {
            var row = _rows[i];
            if (row.Track is null) continue;
            var cy = TimelineRulerHeight + i * TimelineRowHeight + TimelineRowHeight / 2;
            foreach (var key in row.Track.Keys.OrderBy(k => k.Time))
            {
                var x = TimeToX(key.Time);
                var selected = ReferenceEquals(row.Track, _track) && ReferenceEquals(key, _selectedKey);
                const double half = 6.5;
                TimelineCanvas.Children.Add(new Polygon
                {
                    Points = new PointCollection
                    {
                        new(x, cy - half), new(x + half, cy), new(x, cy + half), new(x - half, cy)
                    },
                    Fill = new SolidColorBrush(selected ? Color.FromRgb(255, 200, 87) : Color.FromRgb(111, 177, 255)),
                    Stroke = selected ? Brushes.White : new SolidColorBrush(Color.FromRgb(12, 18, 26)),
                    StrokeThickness = selected ? 1.5 : 1,
                    IsHitTestVisible = false
                });
            }
        }

        // Playhead.
        var timeX = TimeToX(_time);
        TimelineCanvas.Children.Add(new Line
        {
            X1 = timeX, X2 = timeX,
            Y1 = TimelineRulerHeight - 1, Y2 = contentHeight,
            Stroke = new SolidColorBrush(Color.FromRgb(255, 96, 96)),
            StrokeThickness = 1.6,
            IsHitTestVisible = false
        });
        TimelineCanvas.Children.Add(new Polygon
        {
            Points = new PointCollection { new(timeX - 5, 0), new(timeX + 5, 0), new(timeX, 7) },
            Fill = new SolidColorBrush(Color.FromRgb(255, 96, 96)),
            IsHitTestVisible = false
        });
        var playLabel = new TextBlock
        {
            Text = _time.ToString("0.##", CultureInfo.InvariantCulture) + " 秒",
            FontSize = 10,
            Foreground = Brushes.White,
            Background = new SolidColorBrush(Color.FromRgb(255, 96, 96)),
            IsHitTestVisible = false
        };
        Canvas.SetLeft(playLabel, Math.Min(timeX + 4, Math.Max(0, contentWidth - 48)));
        Canvas.SetTop(playLabel, Math.Max(TimelineRulerHeight, contentHeight - 16));
        TimelineCanvas.Children.Add(playLabel);

        BuildTrackHeaders();
    }

    private void DrawMajorTick(float time, double contentHeight)
    {
        var x = TimeToX(time);
        TimelineCanvas.Children.Add(new Line
        {
            X1 = x, X2 = x,
            Y1 = TimelineRulerHeight, Y2 = contentHeight,
            Stroke = new SolidColorBrush(Color.FromRgb(26, 36, 50)),
            StrokeThickness = 1,
            IsHitTestVisible = false
        });
        TimelineCanvas.Children.Add(new Line
        {
            X1 = x, X2 = x,
            Y1 = 18, Y2 = TimelineRulerHeight,
            Stroke = new SolidColorBrush(Color.FromRgb(90, 104, 125)),
            StrokeThickness = 1.2,
            IsHitTestVisible = false
        });
        var label = new TextBlock
        {
            Text = time.ToString("0.##", CultureInfo.InvariantCulture),
            FontSize = 10,
            Foreground = new SolidColorBrush(Color.FromRgb(140, 150, 165)),
            IsHitTestVisible = false
        };
        Canvas.SetLeft(label, x + 3);
        Canvas.SetTop(label, 2);
        TimelineCanvas.Children.Add(label);
    }

    // ---------------------------------------------------------------- Timeline input

    private (TrackRow Row, Keyframe Key)? HitKeyAt(Point p)
    {
        var row = RowAtY(p.Y);
        if (row?.Track is null) return null;
        var index = _rows.IndexOf(row);
        var cy = TimelineRulerHeight + index * TimelineRowHeight + TimelineRowHeight / 2;
        if (Math.Abs(p.Y - cy) > TimelineRowHeight / 2) return null;
        foreach (var key in row.Track.Keys)
            if (Math.Abs(TimeToX(key.Time) - p.X) <= 8) return (row, key);
        return null;
    }

    private void OnTimelineDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        var p = e.GetPosition(TimelineCanvas);
        if (e.ClickCount == 2)
        {
            HandleTimelineDoubleClick(p);
            e.Handled = true;
            return;
        }
        var hit = HitKeyAt(p);
        if (hit is not null)
        {
            var (row, key) = hit.Value;
            if (!IsSelectedRow(row))
            {
                ApplyTrackProperty(row.Property);
                SelectTrack();
            }
            _track = row.Track;
            _selectedKey = key;
            _time = Math.Clamp(key.Time, 0, Duration());
            TxtTime.Text = _time.ToString("0.###", CultureInfo.InvariantCulture);
            UpdateRendererPreview();
            _dragMode = "key";
            _dragging = true;
            RebuildFields();
            TimelineCanvas.CaptureMouse();
            e.Handled = true;
            return;
        }
        var rowAt = RowAtY(p.Y);
        if (rowAt is not null && !IsSelectedRow(rowAt))
        {
            ApplyTrackProperty(rowAt.Property);
            SelectTrack();
        }
        var clickedTime = XToTime(p.X);
        _selectedKey = _track?.Keys.FirstOrDefault(k => MathF.Abs(k.Time - clickedTime) < 0.03f);
        _dragMode = "scrub";
        _dragging = true;
        TimelineCanvas.CaptureMouse();
        SetTime(clickedTime);
        RebuildFields();
        e.Handled = true;
    }

    private void HandleTimelineDoubleClick(Point p)
    {
        if (_dragging)
        {
            _dragging = false;
            _dragMode = "";
            if (TimelineCanvas.IsMouseCaptured) TimelineCanvas.ReleaseMouseCapture();
        }
        if (string.IsNullOrEmpty(_target)) { StatusText.Text = "请先选择目标"; return; }
        RebuildRows();
        var row = RowAtY(p.Y) ?? SelectedRow();
        if (row is null) { StatusText.Text = "当前没有可添加关键帧的属性轨道"; return; }
        AddKeyframe(row, XToTime(p.X));
    }

    private void OnTimelineMove(object sender, MouseEventArgs e)
    {
        if (!_dragging) return;
        var p = e.GetPosition(TimelineCanvas);
        if (_dragMode == "key" && _selectedKey is not null && _track is not null)
        {
            _selectedKey.Time = Math.Clamp(XToTime(p.X), 0, Duration());
            _track.Keys.Sort((a, b) => a.Time.CompareTo(b.Time));
            _time = _selectedKey.Time;
            TxtTime.Text = _time.ToString("0.###", CultureInfo.InvariantCulture);
            TxtKeyTime.Text = _time.ToString("0.###", CultureInfo.InvariantCulture);
            UpdateRendererPreview();
            DrawTimeline();
            TimelineLabel.Text = $"移动关键帧 · {_time:0.##} 秒";
        }
        else if (_dragMode == "scrub")
        {
            SetTime(XToTime(p.X));
        }
    }

    private void OnTimelineUp(object sender, MouseButtonEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        _dragMode = "";
        if (TimelineCanvas.IsMouseCaptured) TimelineCanvas.ReleaseMouseCapture();
        UpdateTimelineLabel();
        e.Handled = true;
    }

    private void OnTimelineLostCapture(object sender, MouseEventArgs e)
    {
        _dragging = false;
        _dragMode = "";
        if (!_closed) UpdateTimelineLabel();
    }

    private void OnTimelineViewportSizeChanged(object sender, SizeChangedEventArgs e) => DrawTimeline();

    private void OnTimelineScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (Math.Abs(TrackHeaderScroll.VerticalOffset - TimelineScroll.VerticalOffset) > 0.1)
            TrackHeaderScroll.ScrollToVerticalOffset(TimelineScroll.VerticalOffset);
    }

    private void OnTimelineMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
        {
            e.Handled = true;
            TimelineScroll.ScrollToHorizontalOffset(Math.Max(0, TimelineScroll.HorizontalOffset - e.Delta));
        }
        else
        {
            e.Handled = true;
            ZoomTimeline(e.Delta > 0 ? 1.2 : 1 / 1.2, e.GetPosition(TimelineScroll).X);
        }
    }

    private void OnTimelineRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        var p = e.GetPosition(TimelineCanvas);
        _time = Math.Clamp(XToTime(p.X), 0, Duration());
        TxtTime.Text = _time.ToString("0.###", CultureInfo.InvariantCulture);
        var row = RowAtY(p.Y) ?? SelectedRow();
        var menu = new ContextMenu();
        var add = new MenuItem { Header = "在此处添加关键帧" };
        add.Click += (_, _) =>
        {
            RebuildRows();
            var targetRow = row ?? SelectedRow();
            if (targetRow is null) { StatusText.Text = "当前没有可添加关键帧的属性轨道"; return; }
            AddKeyframe(targetRow, _time);
        };
        menu.Items.Add(add);
        var delete = new MenuItem { Header = "删除选中的关键帧", IsEnabled = _selectedKey is not null };
        delete.Click += (_, _) => OnDeleteKey(sender, e);
        menu.Items.Add(delete);
        var copy = new MenuItem { Header = "复制选中的关键帧", IsEnabled = _selectedKey is not null && _track is not null };
        copy.Click += (_, _) =>
        {
            if (_selectedKey is null || _track is null) return;
            _keyClipboard = _selectedKey.Clone();
            _keyClipboardProperty = _track.Property;
            StatusText.Text = "已复制关键帧";
        };
        menu.Items.Add(copy);
        var paste = new MenuItem { Header = "粘贴关键帧", IsEnabled = _keyClipboard is not null };
        paste.Click += (_, _) => PasteKeyframe(row, _time);
        menu.Items.Add(paste);
        menu.PlacementTarget = TimelineCanvas;
        menu.IsOpen = true;
    }

    private void PasteKeyframe(TrackRow? row, float time)
    {
        if (_keyClipboard is null) { StatusText.Text = "剪贴板中没有关键帧"; return; }
        try
        {
            if (string.IsNullOrEmpty(_target)) { StatusText.Text = "请先选择目标"; return; }
            var clip = EnsureClip();
            var property = row?.Property ?? (string.IsNullOrEmpty(_keyClipboardProperty) ? _property : _keyClipboardProperty);
            var track = EnsureTrack(clip, property, row?.DisplayName ?? FriendlyProperty(property));
            var copy = _keyClipboard.Clone();
            copy.Time = Math.Clamp(time, 0, MathF.Max(0.1f, clip.Duration));
            var existing = track.Keys.FirstOrDefault(k => MathF.Abs(k.Time - copy.Time) < 0.001f);
            if (existing is not null) track.Keys.Remove(existing);
            track.Keys.Add(copy);
            track.Keys.Sort((a, b) => a.Time.CompareTo(b.Time));
            _clip = clip;
            _track = track;
            _selectedKey = copy;
            _time = copy.Time;
            TxtTime.Text = _time.ToString("0.###", CultureInfo.InvariantCulture);
            UpdateRendererPreview();
            RefreshTracks();
            RebuildFields();
            KeyStatus.Text = $"{FriendlyProperty(property)} @ {copy.Time:0.##} 秒";
            StatusText.Text = "已粘贴关键帧；保存后写回 3D 包";
        }
        catch (Exception ex)
        {
            LogError("粘贴关键帧失败", ex);
            StatusText.Text = "粘贴失败：" + ex.Message;
        }
    }

    private void OnHeaderMouseWheel(object sender, MouseWheelEventArgs e)
    {
        TimelineScroll.ScrollToVerticalOffset(Math.Max(0, TimelineScroll.VerticalOffset - e.Delta * 0.4));
        e.Handled = true;
    }

    private void OnTimelineScrollPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Middle) return;
        _panning = true;
        _panStart = e.GetPosition(TimelineScroll);
        _panStartOffset = TimelineScroll.HorizontalOffset;
        TimelineScroll.CaptureMouse();
        TimelineScroll.Cursor = Cursors.SizeWE;
        e.Handled = true;
    }

    private void OnTimelineScrollPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_panning) return;
        if (e.MiddleButton != MouseButtonState.Pressed) { EndPan(); return; }
        var p = e.GetPosition(TimelineScroll);
        TimelineScroll.ScrollToHorizontalOffset(Math.Max(0, _panStartOffset - (p.X - _panStart.X)));
        e.Handled = true;
    }

    private void OnTimelineScrollPreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_panning || e.ChangedButton != MouseButton.Middle) return;
        EndPan();
        e.Handled = true;
    }

    private void EndPan()
    {
        if (!_panning) return;
        _panning = false;
        TimelineScroll.Cursor = Cursors.Arrow;
        if (TimelineScroll.IsMouseCaptured) TimelineScroll.ReleaseMouseCapture();
    }

    private void OnZoomIn(object sender, RoutedEventArgs e) => ZoomTimeline(1.25, null);
    private void OnZoomOut(object sender, RoutedEventArgs e) => ZoomTimeline(1 / 1.25, null);

    private void OnZoomFit(object sender, RoutedEventArgs e)
    {
        _zoom = 1.0;
        TimelineScroll.ScrollToHorizontalOffset(0);
        DrawTimeline();
    }

    private void ZoomTimeline(double factor, double? anchorX)
    {
        var oldPps = PixelsPerSecond();
        var newZoom = Math.Clamp(_zoom * factor, 0.25, 12);
        if (Math.Abs(newZoom - _zoom) < 0.0001) return;
        var anchorTime = 0.0;
        if (anchorX is { } ax && TimelineScroll.ActualWidth > 0)
            anchorTime = Math.Clamp((ax + TimelineScroll.HorizontalOffset - TimelineLeftPad) / Math.Max(1e-6, oldPps), 0, Duration());
        _zoom = newZoom;
        DrawTimeline();
        if (anchorX is not null)
            TimelineScroll.ScrollToHorizontalOffset(Math.Max(0, TimelineLeftPad + anchorTime * PixelsPerSecond() - anchorX.Value));
    }

    private void OnSetKeyTime(object sender, RoutedEventArgs e)
    {
        if (_selectedKey is null) { KeyStatus.Text = "请先选择关键帧"; return; }
        _selectedKey.Time = _time;
        _track?.Keys.Sort((a, b) => a.Time.CompareTo(b.Time));
        RebuildFields();
        KeyStatus.Text = $"关键帧已移动到 {_time:0.##} 秒";
    }

    private void UpdateTimelineLabel()
    {
        RebuildRows();
        TimelineLabel.Text = FriendlyProperty(TrackProperty);
        if (_clip is not null)
        {
            if (Math.Abs(ParseDuration() - _clip.Duration) > 0.001f)
                TxtDuration.Text = _clip.Duration.ToString("0.###", CultureInfo.InvariantCulture);
            ChkLoop.IsChecked = _clip.Loop;
            TxtBlend.Text = _clip.BlendWeight.ToString("0.###", CultureInfo.InvariantCulture);
        }
    }

    private void OnBonesVisibilityChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        _showBones = ChkShowBones.IsChecked == true;
        if (IsSelectedRowBone())
        {
            _property = PropertyOptions(TargetKind()).FirstOrDefault().Tag ?? "position";
            _bone = "";
            SelectTrack();
        }
        _headerSignature = "";
        RefreshTracks();
        RebuildFields();
    }

    private bool IsSelectedRowBone() => TrackProperty.StartsWith("bone:", StringComparison.OrdinalIgnoreCase);

    private async void OnSave(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_save is not null) await _save();
            else await _packages.SaveAsync(_package);
            if (!_closed) StatusText.Text = "已保存到 3D 包";
        }
        catch (Exception ex)
        {
            LogError("保存关键帧编辑结果失败", ex);
            if (!_closed) StatusText.Text = "保存失败：" + ex.Message;
        }
    }

    private void OnClose(object sender, RoutedEventArgs e) => CloseRequested?.Invoke(this, EventArgs.Empty);
}
