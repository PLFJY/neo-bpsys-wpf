using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using ColorPicker;
using Microsoft.Extensions.Logging;
using neo_bpsys_wpf.Helix3D.Controls;
using neo_bpsys_wpf.Helix3D.Services;
using MessageBox = System.Windows.MessageBox;

namespace neo_bpsys_wpf.Helix3D.Views;

/// <summary>Scene, light, camera and animation editor for a single 3D package.</summary>
public partial class Helix3DEditorWindow : Window
{
    private readonly PackageService _packages;
    private readonly AssetLibraryService _assets;
    private readonly Helix3DSettingsService _settings;
    private Helix3DPackage _package;
    private object? _selected;
    private bool _refreshing;
    private bool _closed;
    private bool _previewPrepared;
    private bool _initialized;
    private bool _updatingShaderPicker;
    private string? _activeBoneName;
    private string? _actionModelId;
    private string _actionTarget = "";
    private string? _pickedPreviewId;
    private string? _lastGizmoModelId;
    private string? _lastGizmoPreviewId;
    private string? _placementModelId;
    private bool _suppressNextPick;
    private KeyframeEditorView? _keyframeView;
    private ShaderGraphView? _shaderGraphView;
    private Helix3DPackage? _keyframeViewPackage;
    private ShaderConfig? _graphShader;
    private SceneRenderer? _statusRenderer;
    private string? _keyframeTarget;
    private string? _keyframeClipId;
    private bool IsKeyframeDockActive => _keyframeView is not null && KeyframeHost.Visibility == Visibility.Visible;
    private bool _syncingNavigation;
    private string _gizmoMode = "Move";
    private readonly Dictionary<string, (string AssetId, TransformValue Transform)> _editorPreview = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TransformValue> _previewBase = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _reloadGate = new(1, 1);
    private readonly SemaphoreSlim _commitGate = new(1, 1);
    private CharacterCatalog? _characterCatalog;
    private readonly Stack<string> _undoStack = new();
    private readonly Stack<string> _redoStack = new();
    private string _historySnapshot = "";
    private (string Kind, string Json)? _clipboard;
    private const string RowDragFormat = "Helix3D.Row";
    private TreeItem? _rowDragItem;
    private ListBox? _rowDragList;
    private Point _rowDragStart;
    private bool _rowDragStarted;
    private readonly List<Action> _liveFieldUpdates = new();
    private readonly System.Windows.Threading.DispatcherTimer _angleTimer = new(System.Windows.Threading.DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(24) };
    private readonly HashSet<string> _collapsedGroups = new(StringComparer.Ordinal);
    private readonly System.Windows.Threading.DispatcherTimer _actionPreviewTimer = new(System.Windows.Threading.DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(33) };
    private string _actionPreviewTarget = "";
    private float _actionPreviewTime;
    private float _actionPreviewDuration = 5f;
    private bool _actionPreviewLoop;
    private readonly ILogger<Helix3DEditorWindow> _log = PluginLogger.For<Helix3DEditorWindow>();

    private void LogInfo(string message) => _log.LogInformation("[Helix3D] {Message}", message);

    private void LogError(string message, Exception exception) =>
        _log.LogError(exception, "[Helix3D] {Message}", message);

    /// <summary>Open the editor on a package.</summary>
    public Helix3DEditorWindow(PackageService packages, AssetLibraryService assets, Helix3DSettingsService settings, Helix3DPackage package)
    {
        _packages = packages;
        _assets = assets;
        _settings = settings;
        _package = package;
        InitializeComponent();
        NavTabs.SelectedIndex = 0;
        SyncCategoryButtons();
        Scene.Renderer.ContinuousKeyframePlayback = false;
        Scene.Renderer.StaticKeyframePreview = true;
        CenterPane.SizeChanged += (_, _) => UpdateCanvasAspect();
        Loaded += (_, _) => UpdateCanvasAspect();
        _initialized = true;
        AttachContextMenus();
        Scene.GraphicsSettings = package.Scene.GraphicsOverride ?? settings.Settings.Graphics;
        Loaded += OnLoaded;
        Loaded += (_, _) =>
        {
            var area = SystemParameters.WorkArea;
            if (Width > area.Width) Width = area.Width;
            if (Height > area.Height) Height = area.Height;
            Left = area.Left + (area.Width - Width) / 2;
            Top = area.Top + (area.Height - Height) / 2;
        };
        Closed += OnClosed;
        Activated += (_, _) => Scene.ResetInteraction();
        PreviewKeyDown += OnPreviewKeyDown;
        Scene.ModelPicked += OnModelPicked;
        Scene.NodePicked += OnNodePicked;
        Scene.LightPicked += OnLightPicked;
        Scene.CameraPicked += OnCameraPicked;
        Scene.SelectionCleared += OnSelectionCleared;
        Scene.SceneClicked += OnSceneClicked;
        Scene.GizmoDragged += OnGizmoDragged;
        Scene.GizmoDragCompleted += OnGizmoDragCompleted;
        foreach (var list in RowLists())
        {
            list.PreviewMouseLeftButtonDown += OnRowPreviewMouseDown;
            list.PreviewMouseMove += OnRowPreviewMouseMove;
            list.PreviewMouseLeftButtonUp += OnRowPreviewMouseUp;
            list.AllowDrop = true;
            list.DragOver += OnRowDragOver;
            list.Drop += OnRowDrop;
        }
        _angleTimer.Tick += (_, _) =>
        {
            if (_closed) return;
            var (yaw, pitch) = Scene.Renderer.GetCameraAngles();
            AngleHud.Text = $"偏航 {yaw:0}° · 俯仰 {pitch:0}°";
            Scene.RefreshGizmo();
        };
        _angleTimer.Start();
        _actionPreviewTimer.Tick += OnActionPreviewTick;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            LogInfo($"editor loading package={_package.Id} models={_package.Scene.Models.Count}");
            await _assets.InitializeAsync();
            if (_closed) return;
            await PrepareDefaultCharacterPreviewAsync();
            if (_closed) return;
            EnsureCharacterGroup();
            try { await _packages.SaveAsync(_package); } catch { }
            EnsureShaders();
            _selected ??= (object?)_package.Scene.Models.FirstOrDefault() ?? _package.Scene.CharacterTransform;
            await ReloadAsync();
            ResetHistory();
            await Task.Delay(120);
            if (!_closed)
            {
                var panorama = _package.Scene.CameraShots.FirstOrDefault(c => c.Name == "正面")
                    ?? _package.Scene.CameraShots.FirstOrDefault(c => c.Trigger == "Idle");
                if (panorama is not null)
                {
                    _package.Scene.ActiveCameraShotId = panorama.Id;
                    Scene.Renderer.SetShot(panorama);
                    Scene.Renderer.ResetCamera();
                }
                LogInfo($"editor loaded package={_package.Id} previews={_editorPreview.Count}");
            }
        }
        catch (Exception ex)
        {
            LogError("编辑器场景加载失败", ex);
            StatusText.Text = "场景加载失败：" + ex.Message;
        }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        LogInfo($"editor closed package={_package.Id}");
        _closed = true;
        _angleTimer.Stop();
        _actionPreviewTimer.Stop();
        DisposeDockViews();
        Scene.DisposeRenderer();
    }

    private void DisposeDockViews()
    {
        DetachRendererStatus();
        DetachKeyframeParams();
        try { _keyframeView?.Shutdown(); } catch { }
        _keyframeView = null;
        _keyframeViewPackage = null;
        _keyframeTarget = null;
        _keyframeClipId = null;
        KeyframeHost.Content = null;
        _shaderGraphView = null;
        _graphShader = null;
        ShaderGraphHost.Content = null;
        if (DockPlaceholder is not null)
        {
            ShaderGraphHost.Visibility = Visibility.Collapsed;
            KeyframeHost.Visibility = Visibility.Collapsed;
            DockPlaceholder.Visibility = Visibility.Visible;
        }
    }

    private void UpdateCanvasAspect()
    {
        var width = CenterPane.ActualWidth;
        var height = CenterPane.ActualHeight;
        if (width <= 0 || height <= 0) return;
        const double aspect = 16.0 / 9.0;
        double canvasWidth = width, canvasHeight = width / aspect;
        if (canvasHeight > height)
        {
            canvasHeight = height;
            canvasWidth = height * aspect;
        }
        CanvasHost.Width = Math.Max(1, Math.Floor(canvasWidth));
        CanvasHost.Height = Math.Max(1, Math.Floor(canvasHeight));
    }

    private void OnCategoryClick(object sender, RoutedEventArgs e)
    {
        if (_closed || sender is not Button button || !int.TryParse(button.Tag as string, out var index)) return;
        if (index < 0 || index >= NavTabs.Items.Count) return;
        NavTabs.SelectedIndex = index;
    }

    private void SyncCategoryButtons()
    {
        var buttons = new[] { BtnNavModels, BtnNavLights, BtnNavCameras, BtnNavShaders, BtnNavRenderers };
        var activeBrush = TryFindResource("ControlFillColorSecondaryBrush") as Brush
            ?? new SolidColorBrush(Color.FromArgb(40, 255, 255, 255));
        for (var i = 0; i < buttons.Length; i++)
        {
            var active = NavTabs.SelectedIndex == i;
            buttons[i].Background = active
                ? activeBrush
                : Brushes.Transparent;
            buttons[i].FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        }
    }

    private void HideBottomEditor(string placeholder)
    {
        if (DockPlaceholder is null) return;
        DockPlaceholder.Text = placeholder;
        DetachKeyframeParams();
        var wasKeyframe = IsKeyframeDockActive;
        _keyframeView?.Deactivate();
        ShaderGraphHost.Visibility = Visibility.Collapsed;
        KeyframeHost.Visibility = Visibility.Collapsed;
        DockPlaceholder.Visibility = Visibility.Visible;
        if (wasKeyframe)
        {
            RestoreEditingCamera();
            Scene.ResetInteraction();
            Scene.RefreshGizmo();
        }
        SyncGizmoTarget();
    }

    private void AttachKeyframeParams()
    {
        if (_keyframeView is null) return;
        var panel = _keyframeView.ParamsPanel;
        if (!ReferenceEquals(KeyframeParamsHost.Content, panel))
        {
            if (panel.Parent is Panel parent) parent.Children.Remove(panel);
            KeyframeParamsHost.Content = panel;
        }
        panel.Visibility = Visibility.Visible;
        KeyframeParamsHost.Visibility = Visibility.Visible;
    }

    private void DetachKeyframeParams()
    {
        if (KeyframeParamsHost is null) return;
        if (KeyframeParamsHost.Content is FrameworkElement panel) panel.Visibility = Visibility.Collapsed;
        KeyframeParamsHost.Content = null;
        KeyframeParamsHost.Visibility = Visibility.Collapsed;
    }

    private void CloseDock()
    {
        _keyframeTarget = null;
        _keyframeClipId = null;
        _graphShader = null;
        HideBottomEditor("选择模型、光源或相机以编辑关键帧");
    }

    private void RestoreEditingCamera()
    {
        var renderer = Scene.Renderer;
        if (renderer is null) return;
        var shot = _package.Scene.CameraShots.FirstOrDefault(c => c.Id == _package.Scene.ActiveCameraShotId)
            ?? _package.Scene.CameraShots.FirstOrDefault();
        renderer.SetShot(shot);
    }

    private void SyncBottomEditor()
    {
        if (!_initialized || _closed || !IsLoaded) return;
        var page = NavTabs.SelectedItem;
        if (page == ShadersTab || page == RenderersTab)
        {
            if (_selected is ShaderConfig shader)
            {
                OpenShaderGraph(shader);
                return;
            }
            HideBottomEditor("选择着色器或渲染器以编辑节点图");
            return;
        }
        if (page == ModelsTab || page == LightsTab || page == CamerasTab)
        {
            if (_selected is KeyframeClip clip)
            {
                OpenKeyframeEditor(clip.Target, clip.Id);
                return;
            }
            HideBottomEditor("选择侧边栏中的动作以编辑关键帧");
            return;
        }
        HideBottomEditor("选择模型、光源或相机以编辑关键帧");
    }

    private void OnBackgroundChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_initialized || _closed || !Scene.Renderer.IsReady || CmbBackground is null) return;
        var mode = CmbBackground.SelectedIndex switch { 1 => "Grid", 2 => "White", 3 => "Gray", _ => "Black" };
        _package.Scene.BackgroundMode = mode;
        Scene.ApplyBackground(mode);
        StatusText.Text = CmbBackground.SelectedIndex switch { 1 => "背景：网格", 2 => "背景：白色", 3 => "背景：灰色", _ => "背景：黑色" };
    }

    private async Task ReloadAsync(object? select = null)
    {
        await _reloadGate.WaitAsync();
        try
        {
            if (_closed) return;
            if (_previewBase.Count > 0) ApplyCharacterTransformToPreviews();
            await Scene.LoadSceneAsync(_package.Scene, _assets);
            if (_closed) return;
            Scene.ApplyBackground(_package.Scene.BackgroundMode);
            if (CmbBackground is not null)
            {
                var index = _package.Scene.BackgroundMode switch { "Grid" => 1, "White" => 2, "Gray" => 3, _ => 0 };
                if (CmbBackground.SelectedIndex != index) CmbBackground.SelectedIndex = index;
            }
            foreach (var (key, preview) in _editorPreview)
            {
                await Scene.Renderer.SetRuntimeCharacterAsync(key, preview.AssetId, preview.Transform, true);
                if (_closed) return;
            }
            Scene.RefreshStatus();
            RefreshTree(select ?? _selected);
            SyncGizmoTarget();
            AttachRendererStatus();
            UpdateGraphRendererStatus();
            LogInfo($"editor scene updated models={_package.Scene.Models.Count} previews={_editorPreview.Count}");
        }
        catch (Exception ex)
        {
            LogError("编辑器场景更新失败", ex);
            if (!_closed) StatusText.Text = "场景更新失败：" + ex.Message;
        }
        finally { _reloadGate.Release(); }
    }

    private async Task PrepareDefaultCharacterPreviewAsync()
    {
        if (_previewPrepared) return;
        _previewPrepared = true;
        try
        {
            var catalog = _assets.LoadCatalog();
            _characterCatalog = catalog;
            var byId = catalog.Characters.GroupBy(c => c.CharacterId, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            if (!byId.TryGetValue("幸运儿.png", out var lucky) || !byId.TryGetValue("厂长.png", out var hunter))
                return;
            var entries = new Dictionary<string, AssetEntry>(StringComparer.OrdinalIgnoreCase);
            async Task<AssetEntry> ResolveAsync(CharacterCatalogEntry defaultEntry)
            {
                if (entries.TryGetValue(defaultEntry.CharacterId, out var cached)) return cached;
                var entry = await _assets.DownloadCharacterAsync(defaultEntry, null);
                entries[defaultEntry.CharacterId] = entry;
                return entry;
            }
            for (var i = 0; i < 4; i++)
            {
                var key = "editor-preview:sur:" + i;
                var selected = ResolvePreviewCharacter(key, isHunter: false, lucky, byId);
                var asset = await ResolveAsync(selected);
                var t = CreateCharacterTransform(selected, false, 4.15f - i * 1.05f, catalog);
                _editorPreview[key] = (asset.Id, t);
                _previewBase[key] = t.Clone();
            }
            var hunterSelected = ResolvePreviewCharacter("editor-preview:hunter", isHunter: true, hunter, byId);
            var hunterAsset = await ResolveAsync(hunterSelected);
            var hunterTransform = CreateCharacterTransform(hunterSelected, true, -0.55f, catalog);
            _editorPreview["editor-preview:hunter"] = (hunterAsset.Id, hunterTransform);
            _previewBase["editor-preview:hunter"] = hunterTransform.Clone();
            if (_closed) return;
            ApplyCharacterTransformToPreviews();
            StatusText.Text = "已加载 4 名求生者与 1 名监管者预览";
        }
        catch (Exception ex)
        {
            LogError("编辑器角色预览加载失败", ex);
            StatusText.Text = "角色预览加载失败：" + ex.Message;
        }
    }

    private CharacterCatalogEntry ResolvePreviewCharacter(string key, bool isHunter, CharacterCatalogEntry fallback,
        Dictionary<string, CharacterCatalogEntry> byId)
    {
        if (_package.Scene.PreviewCharacters.TryGetValue(key, out var selectedId)
            && byId.TryGetValue(selectedId, out var selected)
            && IsHunterCamp(selected.Camp) == isHunter)
            return selected;
        return fallback;
    }

    private static bool IsHunterCamp(string camp)
    {
        var value = camp.Trim();
        return value.Contains("监管", StringComparison.OrdinalIgnoreCase)
            || value.Equals("hun", StringComparison.OrdinalIgnoreCase)
            || value.Equals("hunter", StringComparison.OrdinalIgnoreCase);
    }

    private async Task ChangePreviewCharacterAsync(string previewKey, string characterId)
    {
        if (_characterCatalog is null) return;
        var isHunter = previewKey.EndsWith("hunter", StringComparison.OrdinalIgnoreCase);
        var entry = _characterCatalog.Characters
            .GroupBy(c => c.CharacterId, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .FirstOrDefault(c => string.Equals(c.CharacterId, characterId, StringComparison.OrdinalIgnoreCase));
        if (entry is null || IsHunterCamp(entry.Camp) != isHunter) return;
        if (!_editorPreview.TryGetValue(previewKey, out var current)) return;
        try
        {
            var asset = await _assets.DownloadCharacterAsync(entry, null);
            if (_closed) return;
            var index = previewKey.LastIndexOf("sur:", StringComparison.OrdinalIgnoreCase);
            var x = isHunter ? -0.55f : (index >= 0 && int.TryParse(previewKey[(index + 4)..], out var slot) ? 4.15f - slot * 1.05f : 4.15f);
            var t = CreateCharacterTransform(entry, isHunter, x, _characterCatalog);
            _package.Scene.PreviewCharacters[previewKey] = entry.CharacterId;
            _editorPreview[previewKey] = (asset.Id, t);
            _previewBase[previewKey] = t.Clone();
            ApplyCharacterTransformToPreviews();
            LogInfo($"editor preview {previewKey} -> {entry.CharacterId}");
            // Never swap GPU nodes on the live renderer while the viewport may be
            // presenting a frame; commit and let ReloadAsync rebuild in load order.
            await CommitAsync("已切换角色：" + entry.DisplayName);
            if (!_closed)
            {
                BuildInspector();
                Scene.RefreshGizmo();
            }
        }
        catch (Exception ex)
        {
            LogError($"编辑器切换角色失败：{previewKey} -> {characterId}", ex);
            StatusText.Text = "切换角色失败：" + ex.Message;
        }
    }

    private static TransformValue CreateCharacterTransform(CharacterCatalogEntry entry, bool isHunter, float x, CharacterCatalog catalog)
    {
        catalog.Calibrations.TryGetValue(entry.CharacterId, out var calibration);
        var multiplier = calibration?.ModelScaleMultiplier is > 0 and var value && double.IsFinite(value) ? (float)value : 1f;
        var scale = (isHunter ? 1.35f : 1f) * multiplier;
        return new TransformValue
        {
            Position = new Vec3Value(x, (float)(calibration?.ModelYOffset ?? 0), isHunter ? 0.22f : -0.55f),
            Rotation = new Vec3Value(0, (isHunter ? 12f : 0f) + (float)(calibration?.ModelYawOffset ?? 0), 0),
            Scale = new Vec3Value(scale, scale, scale)
        };
    }

    private void ApplyCharacterTransformToPreviews()
    {
        var c = _package.Scene.CharacterTransform;
        foreach (var key in _previewBase.Keys.ToArray())
        {
            if (!_editorPreview.TryGetValue(key, out var preview) || !_previewBase.TryGetValue(key, out var b)) continue;
            var t = new TransformValue
            {
                Position = new Vec3Value(b.Position.X + c.Position.X, b.Position.Y + c.Position.Y, b.Position.Z + c.Position.Z),
                Rotation = new Vec3Value(b.Rotation.X + c.Rotation.X, b.Rotation.Y + c.Rotation.Y, b.Rotation.Z + c.Rotation.Z),
                Scale = new Vec3Value(b.Scale.X * c.Scale.X, b.Scale.Y * c.Scale.Y, b.Scale.Z * c.Scale.Z)
            };
            if (_package.Scene.CharacterOverrides.TryGetValue(key, out var offset))
            {
                t.Position = new Vec3Value(t.Position.X + offset.Position.X, t.Position.Y + offset.Position.Y, t.Position.Z + offset.Position.Z);
                t.Rotation = new Vec3Value(t.Rotation.X + offset.Rotation.X, t.Rotation.Y + offset.Rotation.Y, t.Rotation.Z + offset.Rotation.Z);
                t.Scale = new Vec3Value(t.Scale.X * offset.Scale.X, t.Scale.Y * offset.Scale.Y, t.Scale.Z * offset.Scale.Z);
            }
            _editorPreview[key] = (preview.AssetId, t);
        }
    }

    private TransformValue GetCharacterOverride(string previewId)
    {
        if (!_package.Scene.CharacterOverrides.TryGetValue(previewId, out var offset))
        {
            offset = new TransformValue();
            _package.Scene.CharacterOverrides[previewId] = offset;
        }
        return offset;
    }

    private static string CharacterMixKey(string previewId)
    {
        if (previewId.EndsWith("hunter", StringComparison.OrdinalIgnoreCase)) return "hunter";
        var marker = previewId.LastIndexOf("sur:", StringComparison.OrdinalIgnoreCase);
        return marker >= 0 ? "survivor:" + previewId[(marker + 4)..] : previewId;
    }

    private sealed record TreeItem(string Label, object Value)
    {
        /// <inheritdoc />
        public override string ToString() => Label;
    }

    private sealed record PreviewRow(string Key)
    {
        public string Label
        {
            get
            {
                if (Key.EndsWith("hunter", StringComparison.OrdinalIgnoreCase)) return "角色 · 监管者";
                var suffix = Key[(Key.LastIndexOf("sur:", StringComparison.OrdinalIgnoreCase) + 4)..];
                return "角色 · 求生者 " + (int.TryParse(suffix, out var index) ? (index + 1).ToString() : suffix);
            }
        }
    }

    private static List<string> SplitTags(string? value) => (value ?? "")
        .Split([',', '，', ';', '；', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
        .Select(x => x.Trim()).Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    private static bool IsLockedModelTag(string tag) =>
        tag.Equals("Character", StringComparison.OrdinalIgnoreCase)
        || tag.Equals("Survivor", StringComparison.OrdinalIgnoreCase)
        || tag.Equals("Hunter", StringComparison.OrdinalIgnoreCase);
    private void EnsureShaders()
    {
        SceneConfig.EnsureBuiltInShaders(_package.Scene);
    }

    private IEnumerable<ListBox> RowLists()
    {
        yield return LstModels;
        yield return LstAnimations;
        yield return LstLights;
        yield return LstLightActions;
        yield return LstShots;
        yield return LstShotActions;
        yield return LstShaders;
        yield return LstRenderers;
    }

    private void RefreshTree(object? select = null)
    {
        _refreshing = true;
        try
        {
            EnsureShaders();
            var scene = _package.Scene;
            var characterRows = BuildGroupedRows("characters", _editorPreview.Keys
                .Select(k => new TreeItem(new PreviewRow(k).Label, new PreviewRow(k))));
            LstModels.ItemsSource = characterRows
                .Concat(BuildGroupedRows("models", scene.Models.Select(m => new TreeItem("模型 · " + Display(m.Name, "未命名模型"), m))))
                .ToList();
            RefreshAnimationsList();
            RefreshSideActionLists();
            LstLights.ItemsSource = BuildGroupedRows("lights", scene.Lights.Select(l => new TreeItem("光源 · " + Display(l.Name, "未命名光源"), l)));
            LstShots.ItemsSource = BuildGroupedRows("cameras", scene.CameraShots.Select(c => new TreeItem("相机 · " + Display(c.Name, "未命名镜头"), c)));
            LstShaders.ItemsSource = BuildGroupedRows("shaders", scene.Shaders.Select(s => new TreeItem("着色器 · " + Display(s.Name, "未命名着色器"), s)));
            LstRenderers.ItemsSource = scene.Renderers.Select(r => new TreeItem("渲染器 · " + Display(r.Name, "未命名渲染器"), r)).ToList();
            var target = select;
            foreach (var list in RowLists())
            {
                var row = (list.ItemsSource as IEnumerable<TreeItem>)?.FirstOrDefault(i => ReferenceEquals(i.Value, target));
                list.SelectedItems.Clear();
                if (row is not null) list.SelectedItems.Add(row);
            }
            if (target is not null)
            {
                _selected = target;
                if (target is ModelInstance targetModel)
                {
                    _actionModelId = targetModel.Id;
                    _actionTarget = "model:" + targetModel.Id;
                }
                else if (target is LightConfig targetLight) _actionTarget = "light:" + targetLight.Id;
                else if (target is CameraShotConfig targetShot) _actionTarget = "camera:" + targetShot.Id;
            }
        }
        finally { _refreshing = false; }
        RefreshShaderPicker();
        BuildInspector();
    }

    private IEnumerable<SceneGroup> DescendantGroups(SceneGroup root)
    {
        yield return root;
        foreach (var child in _package.Scene.Groups.Where(g => g.ParentId == root.Id).ToList())
            foreach (var nested in DescendantGroups(child)) yield return nested;
    }

    private int GroupDepth(SceneGroup group)
    {
        var depth = 0;
        var parent = group.ParentId;
        var seen = new HashSet<string>(StringComparer.Ordinal) { group.Id };
        while (!string.IsNullOrEmpty(parent) && seen.Add(parent))
        {
            var owner = _package.Scene.Groups.FirstOrDefault(g => g.Id == parent);
            if (owner is null) break;
            depth++;
            parent = owner.ParentId;
        }
        return depth;
    }

    private int GroupMemberCount(SceneGroup group)
    {
        var ids = DescendantGroups(group).SelectMany(g => g.MemberIds).ToHashSet(StringComparer.Ordinal);
        return group.Category switch
        {
            "models" => _package.Scene.Models.Count(m => ids.Contains(m.Id)),
            "characters" => ids.Count(id => _editorPreview.ContainsKey(id)),
            "lights" => _package.Scene.Lights.Count(l => ids.Contains(l.Id)),
            "cameras" => _package.Scene.CameraShots.Count(c => ids.Contains(c.Id)),
            "shaders" => _package.Scene.Shaders.Count(s => ids.Contains(s.Id)),
            _ => 0
        };
    }

    private List<TreeItem> BuildGroupedRows(string category, IEnumerable<TreeItem> itemRows)
    {
        var groups = _package.Scene.Groups.Where(g => g.Category == category).ToList();
        var items = itemRows.ToList();
        var byId = new Dictionary<string, TreeItem>(StringComparer.Ordinal);
        foreach (var row in items)
        {
            var id = RowId(row.Value);
            if (id is not null) byId.TryAdd(id, row);
        }
        var groupedIds = groups.SelectMany(g => g.MemberIds).ToHashSet(StringComparer.Ordinal);
        var emittedItems = new HashSet<string>(StringComparer.Ordinal);
        var orderedGroups = new HashSet<string>(StringComparer.Ordinal);
        var rows = new List<TreeItem>();

        void AddMembers(SceneGroup group, int depth)
        {
            var indent = new string(' ', Math.Min(12, depth * 2 + 4));
            foreach (var id in group.MemberIds)
            {
                if (!byId.TryGetValue(id, out var row) || !emittedItems.Add(id)) continue;
                rows.Add(new TreeItem(indent + row.Label, row.Value));
            }
        }

        void AddGroup(SceneGroup group, int depth)
        {
            if (!orderedGroups.Add(group.Id)) return;
            var indent = new string(' ', Math.Min(8, depth * 2));
            var collapsed = _collapsedGroups.Contains(group.Id);
            rows.Add(new TreeItem(indent + (collapsed ? "▸" : "▾") + " 分组 · "
                + Display(group.Name, "未命名分组") + "（" + GroupMemberCount(group) + "）", group));
            if (collapsed) return;
            foreach (var child in groups.Where(g => g.ParentId == group.Id)) AddGroup(child, depth + 1);
            AddMembers(group, depth);
        }

        bool HiddenByCollapsedAncestor(SceneGroup group)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal) { group.Id };
            var parent = group.ParentId;
            while (!string.IsNullOrEmpty(parent) && seen.Add(parent))
            {
                if (_collapsedGroups.Contains(parent)) return true;
                parent = groups.FirstOrDefault(g => g.Id == parent)?.ParentId ?? "";
            }
            return false;
        }

        foreach (var root in groups.Where(g => string.IsNullOrEmpty(g.ParentId) || groups.All(x => x.Id != g.ParentId)))
            AddGroup(root, 0);
        foreach (var rest in groups.Where(g => !orderedGroups.Contains(g.Id) && !HiddenByCollapsedAncestor(g)))
            AddGroup(rest, GroupDepth(rest));
        foreach (var row in items)
        {
            var id = RowId(row.Value);
            if (id is not null && groupedIds.Contains(id)) continue;
            rows.Add(row);
        }
        return rows;
    }

    private void ToggleGroupCollapsed(SceneGroup group)
    {
        if (!_package.Scene.Groups.Contains(group)) return;
        if (!_collapsedGroups.Add(group.Id)) _collapsedGroups.Remove(group.Id);
        RefreshTree(group);
    }

    private (ListBox List, string Category)? ActiveGroupList() => NavTabs.SelectedItem switch
    {
        _ when ReferenceEquals(NavTabs.SelectedItem, ModelsTab) => (LstModels, "models"),
        _ when ReferenceEquals(NavTabs.SelectedItem, LightsTab) => (LstLights, "lights"),
        _ when ReferenceEquals(NavTabs.SelectedItem, CamerasTab) => (LstShots, "cameras"),
        _ when ReferenceEquals(NavTabs.SelectedItem, ShadersTab) => (LstShaders, "shaders"),
        _ => null
    };

    private static readonly string[] DefaultPreviewKeys =
        ["editor-preview:sur:0", "editor-preview:sur:1", "editor-preview:sur:2", "editor-preview:sur:3", "editor-preview:hunter"];

    private void EnsureCharacterGroup()
    {
        if (_previewBase.Count == 0) return;
        if (_package.Scene.Groups.Any(g => g.Category == "characters")) return;
        _package.Scene.Groups.Insert(0, new SceneGroup
        {
            Name = "角色", Category = "characters",
            MemberIds = DefaultPreviewKeys.Where(_previewBase.ContainsKey).ToList()
        });
    }

    private static string? IdOf(object? item) => item switch
    {
        ModelInstance m => m.Id, LightConfig l => l.Id, CameraShotConfig c => c.Id, ShaderConfig s => s.Id, _ => null
    };

    private async void OnNewGroup(object sender, RoutedEventArgs e)
    {
        try
        {
            if (ActiveGroupList() is not { } active) return;
            var picked = active.List.SelectedItems.OfType<TreeItem>().Select(i => i.Value).ToList();
            var parentGroup = picked.OfType<SceneGroup>().FirstOrDefault();
            var isCharacters = picked.Any(v => v is TransformValue or PreviewRow) && active.Category == "models";
            var category = parentGroup?.Category ?? (isCharacters ? "characters" : active.Category);
            var selectedPreviewIds = picked.OfType<PreviewRow>().Select(p => p.Key).Where(_previewBase.ContainsKey).ToList();
            var characterMembers = isCharacters
                ? (selectedPreviewIds.Count > 0
                    ? selectedPreviewIds
                    : _pickedPreviewId is { } pickedKey && _previewBase.ContainsKey(pickedKey)
                        ? new List<string> { pickedKey }
                        : DefaultPreviewKeys.Where(_previewBase.ContainsKey).ToList())
                : new List<string>();
            var members = picked.Where(v => IdOf(v) is not null && v is not SceneGroup).ToList();
            if (members.Count == 0 && parentGroup is null && characterMembers.Count == 0)
            {
                StatusText.Text = "先选中要分组的项目，或选中分组后新建子组";
                return;
            }
            if (parentGroup is not null && !_package.Scene.Groups.Contains(parentGroup)) return;
            var index = 1;
            var prefix = category == "characters" ? "角色分组 " : "分组 ";
            while (_package.Scene.Groups.Any(g => g.Category == category && g.Name == prefix + index)) index++;
            var group = new SceneGroup { Category = category, ParentId = parentGroup?.Id ?? "", Name = prefix + index };
            group.MemberIds = characterMembers.Count > 0 ? characterMembers : members.Select(IdOf).OfType<string>().ToList();
            foreach (var other in _package.Scene.Groups.Where(g => g.Category == category && g != group))
                other.MemberIds.RemoveAll(id => group.MemberIds.Contains(id));
            _package.Scene.Groups.Add(group);
            await CommitAsync("已新建分组");
            if (_closed) return;
            RefreshTree(group);
            StatusText.Text = "已新建分组";
        }
        catch (Exception ex) { StatusText.Text = "新建分组失败：" + ex.Message; }
    }

    private bool RemoveGroup(SceneGroup group)
    {
        if (!_package.Scene.Groups.Contains(group)) return false;
        var ids = DescendantGroups(group).Select(g => g.Id).ToHashSet(StringComparer.Ordinal);
        _package.Scene.Groups.RemoveAll(g => ids.Contains(g.Id));
        return true;
    }

    private async Task OpenGroupShaderEditorAsync(SceneGroup group)
    {
        var dialog = new ModelShaderWindow(_package.Scene.Shaders, group.ShaderMix) { Owner = this };
        if (dialog.ShowDialog() != true || _closed) return;
        group.ShaderMix = dialog.SelectedBindings;
        var ids = DescendantGroups(group).SelectMany(g => g.MemberIds).ToHashSet(StringComparer.Ordinal);
        foreach (var model in _package.Scene.Models.Where(m => ids.Contains(m.Id)))
            model.ShaderMix = dialog.SelectedBindings.Select(b => new ShaderBinding { ShaderId = b.ShaderId, Weight = b.Weight }).ToList();
        foreach (var previewKey in ids.Where(k => _previewBase.ContainsKey(k)))
            _package.Scene.CharacterShaderMixes[CharacterMixKey(previewKey)] = dialog.SelectedBindings
                .Select(b => new ShaderBinding { ShaderId = b.ShaderId, Weight = b.Weight }).ToList();
        await CommitAsync("已更新分组着色器");
        if (!_closed) { RefreshTree(group); StatusText.Text = "已更新分组着色器"; }
    }

    private void BuildGroupInspector(SceneGroup group)
    {
        AddHeader(group.Category switch { "lights" => "光照分组", "cameras" => "相机分组", "shaders" => "着色器分组", "characters" => "角色分组", _ => "模型分组" });
        AddText("名称", () => group.Name, v => group.Name = v);
        var ids = DescendantGroups(group).SelectMany(g => g.MemberIds).ToHashSet(StringComparer.Ordinal);
        var models = _package.Scene.Models.Where(m => ids.Contains(m.Id)).ToList();
        var characters = ids.Where(_previewBase.ContainsKey).ToList();
        var lights = _package.Scene.Lights.Where(l => ids.Contains(l.Id)).ToList();
        var shots = _package.Scene.CameraShots.Where(c => ids.Contains(c.Id)).ToList();
        void RefreshCharacters()
        {
            ApplyCharacterTransformToPreviews();
            foreach (var key in characters)
                if (_editorPreview.TryGetValue(key, out var current)) Scene.Renderer.UpdateRuntimeCharacterTransform(key, current.Transform);
            Scene.RefreshGizmo();
        }
        if (group.Category == "shaders") return;
        AddVec3("位置", () => group.Transform.Position, v =>
        {
            var d = VecSub(v, group.Transform.Position);
            foreach (var m in models) { PrepareModelManualEdit(m); m.Transform.Position = VecAdd(m.Transform.Position, d); ApplyModelTransformLive(m.Id); }
            foreach (var l in lights) l.Position = VecAdd(l.Position, d);
            foreach (var c in shots) { c.Position = VecAdd(c.Position, d); c.Target = VecAdd(c.Target, d); }
            foreach (var key in characters)
            {
                var o = GetCharacterOverride(key);
                o.Position = VecAdd(o.Position, d);
            }
            RefreshCharacters();
            group.Transform.Position = v;
        });
        AddVec3("旋转角度(°)", () => group.Transform.Rotation, v =>
        {
            var d = VecSub(v, group.Transform.Rotation);
            foreach (var m in models) { PrepareModelManualEdit(m); m.Transform.Rotation = VecAdd(m.Transform.Rotation, d); ApplyModelTransformLive(m.Id); }
            foreach (var l in lights) { l.Position = RotateEuler(l.Position, d); l.Direction = RotateEuler(l.Direction, d); }
            foreach (var c in shots) { c.Position = RotateEuler(c.Position, d); c.Target = RotateEuler(c.Target, d); }
            foreach (var key in characters)
            {
                var o = GetCharacterOverride(key);
                o.Rotation = VecAdd(o.Rotation, d);
            }
            RefreshCharacters();
            group.Transform.Rotation = v;
        });
        AddVec3("缩放", () => group.Transform.Scale, v =>
        {
            var old = group.Transform.Scale;
            foreach (var m in models)
            {
                PrepareModelManualEdit(m);
                m.Transform.Scale = new Vec3Value(
                    m.Transform.Scale.X * (old.X == 0 ? 1 : v.X / old.X), m.Transform.Scale.Y * (old.Y == 0 ? 1 : v.Y / old.Y),
                    m.Transform.Scale.Z * (old.Z == 0 ? 1 : v.Z / old.Z));
                ApplyModelTransformLive(m.Id);
            }
            var sx = old.X == 0 ? 1 : v.X / old.X;
            var sy = old.Y == 0 ? 1 : v.Y / old.Y;
            var sz = old.Z == 0 ? 1 : v.Z / old.Z;
            foreach (var l in lights) l.Position = new Vec3Value(l.Position.X * sx, l.Position.Y * sy, l.Position.Z * sz);
            foreach (var c in shots)
            {
                c.Position = new Vec3Value(c.Position.X * sx, c.Position.Y * sy, c.Position.Z * sz);
                c.Target = new Vec3Value(c.Target.X * sx, c.Target.Y * sy, c.Target.Z * sz);
            }
            foreach (var key in characters)
            {
                var o = GetCharacterOverride(key);
                o.Scale = new Vec3Value(o.Scale.X * sx, o.Scale.Y * sy, o.Scale.Z * sz);
            }
            RefreshCharacters();
            group.Transform.Scale = v;
        });
        if (group.Category is "models" or "characters") AddActionButton("统一着色器混合", () => _ = OpenGroupShaderEditorAsync(group));
        AddActionButton("新建子组", () =>
        {
            _selected = group;
            var list = GroupListFor(group.Category);
            if (list is null) return;
            list.SelectedItems.Clear();
            var row = (list.ItemsSource as IEnumerable<TreeItem>)?.FirstOrDefault(i => ReferenceEquals(i.Value, group));
            if (row is not null) list.SelectedItems.Add(row);
            OnNewGroup(list, new RoutedEventArgs());
        });
    }

    private ListBox? GroupListFor(string category) => category switch
    {
        "models" or "characters" => LstModels, "lights" => LstLights, "cameras" => LstShots, "shaders" => LstShaders, _ => null
    };

    private static Vec3Value VecAdd(Vec3Value a, Vec3Value b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    private static Vec3Value VecSub(Vec3Value a, Vec3Value b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);

    private static Vec3Value RotateEuler(Vec3Value v, Vec3Value degrees)
    {
        var x = v.X; var y = v.Y; var z = v.Z;
        float ax = degrees.X * MathF.PI / 180f, ay = degrees.Y * MathF.PI / 180f, az = degrees.Z * MathF.PI / 180f;
        var y1 = y * MathF.Cos(ax) - z * MathF.Sin(ax);
        var z1 = y * MathF.Sin(ax) + z * MathF.Cos(ax);
        y = y1; z = z1;
        var x1 = x * MathF.Cos(ay) + z * MathF.Sin(ay);
        var z2 = -x * MathF.Sin(ay) + z * MathF.Cos(ay);
        x = x1; z = z2;
        var x2 = x * MathF.Cos(az) - y * MathF.Sin(az);
        var y2 = x * MathF.Sin(az) + y * MathF.Cos(az);
        return new Vec3Value(x2, y2, z);
    }

    private void RefreshShaderPicker()
    {
        if (CmbActiveShader is null || _package is null) return;
        _updatingShaderPicker = true;
        try
        {
            var scene = _package.Scene;
            CmbActiveShader.ItemsSource = null;
            CmbActiveShader.ItemsSource = scene.Renderers;
            var active = scene.Renderers.FirstOrDefault(s => s.Id == scene.ActiveRendererId) ?? scene.Renderers.FirstOrDefault();
            CmbActiveShader.SelectedItem = active;
        }
        finally { _updatingShaderPicker = false; }
    }

    private async void OnActiveShaderChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_initialized || _closed || _updatingShaderPicker || CmbActiveShader.SelectedItem is not ShaderConfig shader) return;
        if (_package.Scene.ActiveRendererId == shader.Id) return;
        _package.Scene.ActiveRendererId = shader.Id;
        await CommitAsync("渲染器：" + shader.Name);
    }

    private static string Display(string? value, string fallback) => string.IsNullOrWhiteSpace(value) ? fallback : value;

    private void OnRowSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // Row lists live inside the tab pages. Without stopping the routed event,
        // TabControl.SelectionChanged runs OnNavigationChanged again and reselects the
        // first row (sometimes a different model) while the user is editing a light.
        e.Handled = true;
        if (_refreshing) return;
        if (sender is not ListBox list) return;
        var item = list.SelectedItems.OfType<TreeItem>().LastOrDefault();
        if (item is null)
        {
            ClearSelection();
            return;
        }
        ApplyRowSelection(list, item, true);
    }

    private void OnActionSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        e.Handled = true;
        if (_refreshing) return;
        if (sender is not ListBox list) return;
        var item = list.SelectedItems.OfType<TreeItem>().LastOrDefault();
        if (item is null) return;
        // Selecting an action keeps its owning component selected; only the action drives the dock.
        _pickedPreviewId = null;
        _activeBoneName = null;
        _selected = item.Value;
        BuildInspector();
    }

    private void OnRowPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || sender is not ListBox list) return;
        if ((Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) != 0) return;
        var hit = e.OriginalSource as DependencyObject;
        while (hit is not null and not ListBoxItem) hit = VisualTreeHelper.GetParent(hit);
        if (hit is not ListBoxItem { DataContext: TreeItem item }) return;
        if (item.Value is SceneGroup group)
        {
            var indent = Math.Min(8, GroupDepth(group) * 2);
            var onArrow = e.ClickCount >= 2 || e.GetPosition((ListBoxItem)hit).X <= 26 + indent * 4.5;
            if (onArrow)
            {
                _rowDragItem = null;
                _rowDragList = null;
                _rowDragStarted = false;
                ToggleGroupCollapsed(group);
                list.Focus();
                e.Handled = true;
                return;
            }
        }
        _rowDragItem = item;
        _rowDragList = list;
        _rowDragStart = e.GetPosition(list);
        _rowDragStarted = false;
        ApplyRowSelection(list, item, false);
        list.Focus();
        e.Handled = true;
    }

    private void OnRowPreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_rowDragStarted) return;
        _rowDragItem = null;
        _rowDragList = null;
    }

    private void OnRowPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _rowDragStarted || _rowDragItem is null || _rowDragList is not ListBox list)
            return;
        if (!ReferenceEquals(sender, list)) return;
        var position = e.GetPosition(list);
        if (Math.Abs(position.X - _rowDragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(position.Y - _rowDragStart.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        _rowDragStarted = true;
        try
        {
            DragDrop.DoDragDrop(list, new DataObject(RowDragFormat, new RowDragItem(_rowDragItem)), DragDropEffects.Move);
        }
        finally
        {
            _rowDragStarted = false;
            _rowDragItem = null;
            _rowDragList = null;
        }
        e.Handled = true;
    }

    private void OnRowDragOver(object sender, DragEventArgs e)
    {
        e.Effects = sender is ListBox list &&
                    e.Data.GetData(RowDragFormat) is RowDragItem drag &&
                    ReferenceEquals(list, FindRowList(drag.Item)) &&
                    CanAcceptRowDrop(drag.Item, FindRowAt(list, e.GetPosition(list)))
            ? DragDropEffects.Move
            : DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnRowDrop(object sender, DragEventArgs e)
    {
        if (sender is not ListBox list || e.Data.GetData(RowDragFormat) is not RowDragItem drag) return;
        e.Handled = true;
        if (ReferenceEquals(list, FindRowList(drag.Item)) is false) return;
        var target = FindRowAt(list, e.GetPosition(list));
        try
        {
            var message = ApplyRowDrop(drag.Item, target);
            if (message is null) return;
            RecordHistory();
            await _packages.SaveAsync(_package);
            if (_closed) return;
            RefreshTree(_selected);
            StatusText.Text = message;
        }
        catch (Exception ex)
        {
            LogError("编辑器调整分组失败", ex);
            StatusText.Text = "调整分组失败：" + ex.Message;
        }
    }

    private ListBox? FindRowList(TreeItem item) =>
        RowLists().FirstOrDefault(list => list.Items.OfType<TreeItem>().Any(row => ReferenceEquals(row, item)));

    private static TreeItem? FindRowAt(ListBox list, Point position)
    {
        var hit = list.InputHitTest(position) as DependencyObject;
        while (hit is not null and not ListBoxItem) hit = VisualTreeHelper.GetParent(hit);
        return hit is ListBoxItem { DataContext: TreeItem item } ? item : null;
    }

    private bool CanAcceptRowDrop(TreeItem source, TreeItem? target)
    {
        var sourceValue = source.Value;
        var targetValue = target?.Value;
        if (sourceValue is SceneGroup sourceGroup)
        {
            if (targetValue is null) return !string.IsNullOrEmpty(sourceGroup.ParentId);
            return targetValue is SceneGroup targetGroup &&
                   targetGroup.Category == sourceGroup.Category &&
                   targetGroup != sourceGroup &&
                   DescendantGroups(sourceGroup).All(group => group != targetGroup);
        }
        var category = RowCategory(sourceValue);
        if (category is null || RowId(sourceValue) is null) return false;
        if (targetValue is null) return IsRowGrouped(category, RowId(sourceValue)!);
        if (targetValue is SceneGroup emptyGroup) return emptyGroup.Category == category;
        return RowCategory(targetValue) == category && targetValue != sourceValue && RowId(targetValue) is not null;
    }

    private string? ApplyRowDrop(TreeItem source, TreeItem? target)
    {
        var sourceValue = source.Value;
        var targetValue = target?.Value;
        if (sourceValue is SceneGroup sourceGroup)
        {
            if (targetValue is SceneGroup targetGroup)
            {
                if (targetGroup.Category != sourceGroup.Category ||
                    targetGroup == sourceGroup ||
                    DescendantGroups(sourceGroup).Any(group => group == targetGroup))
                {
                    StatusText.Text = "不能把分组拖入自身或子分组";
                    return null;
                }
                if (sourceGroup.ParentId == targetGroup.Id) return null;
                sourceGroup.ParentId = targetGroup.Id;
                return "已移入分组";
            }
            if (targetValue is not null || string.IsNullOrEmpty(sourceGroup.ParentId)) return null;
            sourceGroup.ParentId = "";
            return "已移出分组";
        }
        var category = RowCategory(sourceValue);
        var id = RowId(sourceValue);
        if (category is null || id is null) return null;
        var groups = _package.Scene.Groups.Where(group => group.Category == category).ToList();
        SceneGroup? destination = null;
        string? beforeId = null;
        if (targetValue is SceneGroup targetGroupValue)
        {
            if (targetGroupValue.Category != category) return null;
            destination = targetGroupValue;
        }
        else if (targetValue is not null)
        {
            if (RowCategory(targetValue) != category) return null;
            beforeId = RowId(targetValue);
            if (beforeId is null || beforeId == id) return null;
            destination = groups.Where(group => group.MemberIds.Contains(beforeId))
                .OrderByDescending(GroupDepth)
                .FirstOrDefault();
        }
        var wasGrouped = groups.Any(group => group.MemberIds.Contains(id));
        foreach (var group in groups) group.MemberIds.Remove(id);
        if (destination is null)
            return wasGrouped ? "已移出分组" : null;
        var index = beforeId is null ? -1 : destination.MemberIds.IndexOf(beforeId);
        if (index >= 0) destination.MemberIds.Insert(index, id);
        else destination.MemberIds.Add(id);
        return "已移入分组";
    }

    private bool IsRowGrouped(string category, string id) =>
        _package.Scene.Groups.Any(group => group.Category == category && group.MemberIds.Contains(id));

    private static string? RowCategory(object? value) => value switch
    {
        SceneGroup group => group.Category,
        PreviewRow => "characters",
        ModelInstance => "models",
        LightConfig => "lights",
        CameraShotConfig => "cameras",
        ShaderConfig => "shaders",
        _ => null
    };

    private static string? RowId(object? value) => value switch
    {
        PreviewRow preview => preview.Key,
        _ => IdOf(value)
    };

    private sealed record RowDragItem(TreeItem Item);

    private void ApplyRowSelection(ListBox list, TreeItem item, bool preserveSenderSelection)
    {
        _refreshing = true;
        try
        {
            foreach (var other in RowLists())
                if (!ReferenceEquals(other, list)) other.SelectedItems.Clear();
            if (!preserveSenderSelection)
            {
                list.SelectedItems.Clear();
                list.SelectedItems.Add(item);
            }
        }
        finally { _refreshing = false; }
        _pickedPreviewId = null;
        _activeBoneName = null;
        if (item.Value is PreviewRow preview)
        {
            _pickedPreviewId = preview.Key;
            _actionModelId = null;
            _actionTarget = "";
            _selected = GetCharacterOverride(preview.Key);
            RefreshSideActionLists();
        }
        else
        {
            if (item.Value is ModelInstance pickedModel)
            {
                _actionModelId = pickedModel.Id;
                _actionTarget = "model:" + pickedModel.Id;
                RefreshSideActionLists();
            }
            else if (item.Value is LightConfig pickedLight)
            {
                _actionModelId = null;
                _actionTarget = "light:" + pickedLight.Id;
                RefreshSideActionLists();
                RefreshAnimationsList();
            }
            else if (item.Value is CameraShotConfig pickedShot)
            {
                _actionModelId = null;
                _actionTarget = "camera:" + pickedShot.Id;
                RefreshSideActionLists();
                RefreshAnimationsList();
            }
            else
            {
                // A group/shader/renderer row has no action target; clear any stale
                // model target so new actions cannot be attached to the wrong object.
                _actionModelId = null;
                _actionTarget = "";
                RefreshSideActionLists();
                RefreshAnimationsList();
            }
            _selected = item.Value;
        }
        BuildInspector();
    }

    private void SelectAllInActiveList()
    {
        var active = ActiveRowList();
        if (active is null || active.Items.Count == 0) return;
        _refreshing = true;
        try
        {
            foreach (var list in RowLists()) if (!ReferenceEquals(list, active)) list.SelectedItems.Clear();
            active.SelectAll();
        }
        finally { _refreshing = false; }
        if (active.Items.OfType<TreeItem>().FirstOrDefault(i => active.SelectedItems.Contains(i)) is { } first)
        {
            _pickedPreviewId = null;
            _activeBoneName = null;
            _selected = first.Value;
            BuildInspector();
            StatusText.Text = $"已全选 {active.SelectedItems.Count} 项";
        }
    }

    private ListBox? ActiveRowList() => NavTabs.SelectedItem == ModelsTab ? LstModels
        : NavTabs.SelectedItem == LightsTab ? LstLights
        : NavTabs.SelectedItem == CamerasTab ? LstShots
        : NavTabs.SelectedItem == ShadersTab ? LstShaders
        : NavTabs.SelectedItem == RenderersTab ? LstRenderers
        : NavTabs.SelectedItem == TagsTab ? null
        : LstAnimations;

    private void AttachContextMenus()
    {
        foreach (var list in RowLists())
        {
            var menu = new ContextMenu { Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint };
            menu.Opened += (_, _) => PopulateContextMenu(menu);
            list.ContextMenu = menu;
            list.PreviewMouseRightButtonDown += (_, e) =>
            {
                var hit = e.OriginalSource as DependencyObject;
                while (hit is not null and not ListBoxItem) hit = VisualTreeHelper.GetParent(hit);
                if (hit is ListBoxItem { DataContext: TreeItem item })
                {
                    list.SelectedItem = item;
                    e.Handled = false;
                }
            };
        }
    }

    private static MenuItem MenuAction(string text, Action action, bool enabled = true)
    {
        var item = new MenuItem { Header = text, IsEnabled = enabled };
        item.Click += (_, _) => action();
        return item;
    }

    private void PopulateContextMenu(ContextMenu menu)
    {
        menu.Items.Clear();
        switch (_selected)
        {
            case ModelInstance model:
                var isBuiltInStage = model.Tags.Contains("BuiltIn", StringComparer.OrdinalIgnoreCase) || model.Name.StartsWith("内置");
                menu.Items.Add(MenuAction("复制模型", () => _ = CopyModelAsync(model)));
                menu.Items.Add(MenuAction("删除模型", () => _ = DeleteSelectedAsync(model, _package.Scene.Models), !isBuiltInStage));
                menu.Items.Add(new Separator());
                menu.Items.Add(MenuAction("编辑着色器", OpenShaderForSelected));
                break;
            case LightConfig light:
                menu.Items.Add(MenuAction("复制光源", () => _ = CopyLightAsync(light)));
                menu.Items.Add(MenuAction("删除光源", () => _ = DeleteSelectedAsync(light, _package.Scene.Lights)));
                break;
            case CameraShotConfig shot:
                menu.Items.Add(MenuAction("复制镜头", () => _ = CopyShotAsync(shot)));
                menu.Items.Add(MenuAction("应用此镜头", () => { _package.Scene.ActiveCameraShotId = shot.Id; Scene.Renderer.SetShot(shot); StatusText.Text = "已应用镜头"; }));
                menu.Items.Add(MenuAction("删除镜头", () => _ = DeleteSelectedAsync(shot, _package.Scene.CameraShots), _package.Scene.CameraShots.Count > 1));
                break;
            case ShaderConfig shader:
                menu.Items.Add(MenuAction("编辑节点图", () => OpenShaderGraph(shader)));
                menu.Items.Add(MenuAction("复制着色器", () => _ = CopyShaderAsync(shader)));
                menu.Items.Add(MenuAction("删除着色器", () => _ = DeleteSelectedAsync(shader, _package.Scene.Shaders), _package.Scene.Shaders.Count > 1));
                break;
            default:
                menu.Items.Add(MenuAction("模型", () => { NavTabs.SelectedItem = ModelsTab; }));
                menu.Items.Add(MenuAction("光源", () => { NavTabs.SelectedItem = LightsTab; }));
                menu.Items.Add(MenuAction("相机", () => { NavTabs.SelectedItem = CamerasTab; }));
                menu.Items.Add(MenuAction("着色器", () => { NavTabs.SelectedItem = ShadersTab; }));
                break;
        }
    }

    private void OpenShaderForSelected()
    {
        var shader = _package.Scene.Shaders.FirstOrDefault(s => s.Enabled) ?? _package.Scene.Shaders.FirstOrDefault();
        if (shader is null) return;
        NavTabs.SelectedItem = ShadersTab;
        var list = LstShaders.ItemsSource as IEnumerable<TreeItem>;
        LstShaders.SelectedItem = list?.FirstOrDefault(i => ReferenceEquals(i.Value, shader));
        _selected = shader;
        BuildInspector();
    }

    private static Vec3Value Copy(Vec3Value v) => new(v.X, v.Y, v.Z);
    private static ColorValue Copy(ColorValue c) => new(c.R, c.G, c.B, c.A);
    private static TransformValue Copy(TransformValue t) => new() { Position = Copy(t.Position), Rotation = Copy(t.Rotation), Scale = Copy(t.Scale) };
    private static Dictionary<string, TransformValue> CopyNodes(Dictionary<string, TransformValue> source) =>
        source.ToDictionary(p => p.Key, p => Copy(p.Value));

    private async Task CopyModelAsync(ModelInstance model)
    {
        var copy = new ModelInstance
        {
            Id = Guid.NewGuid().ToString("N"), Name = model.Name + " 副本", AssetId = model.AssetId,
            Transform = Copy(model.Transform), Visible = model.Visible, IsCharacter = model.IsCharacter,
            EmissiveEnabled = model.EmissiveEnabled, EmissiveColor = Copy(model.EmissiveColor), EmissiveStrength = model.EmissiveStrength,
            BaseBrightness = model.BaseBrightness,
            Tags = model.Tags.Where(t => !t.Equals("Character", StringComparison.OrdinalIgnoreCase)).ToList(), Nodes = CopyNodes(model.Nodes)
        };
        copy.Transform.Position = new Vec3Value(model.Transform.Position.X + 0.6f, model.Transform.Position.Y, model.Transform.Position.Z);
        _package.Scene.Models.Add(copy);
        await CommitAsync("已复制模型");
        RefreshTree(copy);
    }

    private async Task CopyLightAsync(LightConfig light)
    {
        var copy = new LightConfig
        {
            Id = Guid.NewGuid().ToString("N"), Name = light.Name + " 副本", Kind = light.Kind, Enabled = light.Enabled,
            Position = Copy(light.Position), Direction = Copy(light.Direction), Color = Copy(light.Color), Intensity = light.Intensity,
            Range = light.Range, InnerAngle = light.InnerAngle, OuterAngle = light.OuterAngle, CastShadows = light.CastShadows
        };
        copy.Position = new Vec3Value(light.Position.X + 0.8f, light.Position.Y, light.Position.Z);
        _package.Scene.Lights.Add(copy);
        await CommitAsync("已复制光源");
        RefreshTree(copy);
    }

    private async Task CopyShotAsync(CameraShotConfig shot)
    {
        var copy = new CameraShotConfig
        {
            Id = Guid.NewGuid().ToString("N"), Name = shot.Name + " 副本", Mode = shot.Mode, Position = Copy(shot.Position),
            Target = Copy(shot.Target), Fov = shot.Fov, Speed = shot.Speed, Amplitude = shot.Amplitude, Trigger = shot.Trigger,
            Duration = shot.Duration, Enabled = shot.Enabled,
            FocalLength = shot.FocalLength, Exposure = shot.Exposure, WhiteBalance = shot.WhiteBalance,
            Aperture = shot.Aperture, Magnification = shot.Magnification
        };
        copy.Position = new Vec3Value(shot.Position.X + 0.5f, shot.Position.Y, shot.Position.Z);
        _package.Scene.CameraShots.Add(copy);
        await CommitAsync("已复制镜头");
        RefreshTree(copy);
    }

    private async Task CopyShaderAsync(ShaderConfig shader)
    {
        var idMap = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var node in shader.Nodes) idMap[node.Id] = Guid.NewGuid().ToString("N");
        ShaderNode CloneNode(ShaderNode n) => new()
        {
            Id = idMap.TryGetValue(n.Id, out var id) ? id : Guid.NewGuid().ToString("N"),
            Type = n.Type, X = n.X, Y = n.Y, Value = n.Value, Color = Copy(n.Color), Color2 = Copy(n.Color2),
            InputValues = new Dictionary<string, float>(n.InputValues, StringComparer.OrdinalIgnoreCase),
            InputColors = new Dictionary<string, ColorValue>(n.InputColors, StringComparer.OrdinalIgnoreCase),
            Curve = n.Curve is null ? null : CopyCurve(n.Curve),
            Text = n.Text, Width = n.Width, Height = n.Height,
            TargetTags = [.. n.TargetTags]
        };
        var copy = new ShaderConfig
        {
            Name = shader.Name + " 副本", Enabled = shader.Enabled, Preset = shader.Preset,
            Tint = Copy(shader.Tint), Metallic = shader.Metallic, Roughness = shader.Roughness, Ambient = shader.Ambient,
            FileName = shader.FileName, TextureAssetId = shader.TextureAssetId, AssetId = shader.AssetId, Source = shader.Source,
            Curve = CopyCurve(shader.Curve), HueShift = shader.HueShift, Contrast = shader.Contrast,
            Highlight = shader.Highlight, Saturation = shader.Saturation, Brightness = shader.Brightness,
            ActiveOutputNodeId = idMap.TryGetValue(shader.ActiveOutputNodeId, out var activeId) ? activeId : "",
            TargetTags = [.. shader.TargetTags],
            Nodes = shader.Nodes.Select(CloneNode).ToList(),
            Links = shader.Links.Select(l => new ShaderLink
            {
                FromNode = idMap.TryGetValue(l.FromNode, out var from) ? from : l.FromNode,
                ToNode = idMap.TryGetValue(l.ToNode, out var to) ? to : l.ToNode,
                ToPort = l.ToPort
            }).ToList()
        };
        _package.Scene.Shaders.Add(copy);
        await CommitAsync("已复制着色器");
        RefreshTree(copy);
    }

    private static ColorCurveConfig CopyCurve(ColorCurveConfig? source)
    {
        source ??= new ColorCurveConfig();
        static List<CurvePoint> Points(List<CurvePoint>? points) =>
            points is null ? [new() { X = 0, Y = 0 }, new() { X = 0.5f, Y = 0.5f }, new() { X = 1, Y = 1 }]
                : points.Select(p => new CurvePoint { X = p.X, Y = p.Y }).ToList();
        return new ColorCurveConfig
        {
            Master = Points(source.Master), Red = Points(source.Red),
            Green = Points(source.Green), Blue = Points(source.Blue)
        };
    }

    private async Task DeleteSelectedAsync(object item, System.Collections.IList collection)
    {
        if (_package.Scene.ActiveCameraShotId is var active && ReferenceEquals(item, _package.Scene.CameraShots.FirstOrDefault(c => c.Id == active)) && collection == _package.Scene.CameraShots) return;
        collection.Remove(item);
        _selected = null;
        await CommitAsync("已删除");
        RefreshTree(null);
    }

    private async Task AddTagToModelAsync(ModelInstance model)
    {
        var text = PromptText("添加标签", "", "输入标签（多个标签用逗号分隔）");
        if (string.IsNullOrWhiteSpace(text)) return;
        var added = SplitTags(text).Where(t => !string.IsNullOrWhiteSpace(t));
        foreach (var tag in added)
            if (!model.Tags.Contains(tag, StringComparer.OrdinalIgnoreCase)) model.Tags.Add(tag);
        await CommitAsync("已添加标签");
    }

    private async Task ClearCustomTagsAsync(ModelInstance model)
    {
        model.Tags = model.Tags.Where(t => IsLockedModelTag(t) || t.Equals("BuiltIn", StringComparison.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        await CommitAsync("已清除自定义标签");
    }

    private string? PromptText(string title, string initial, string hint)
    {
        var dialog = new Window
        {
            Owner = this, Title = title, Width = 380, Height = 180, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
            Background = new SolidColorBrush(Color.FromRgb(20, 26, 36)), Foreground = Brushes.White
        };
        var root = new StackPanel { Margin = new Thickness(16) };
        root.Children.Add(new TextBlock { Text = hint, Foreground = new SolidColorBrush(Color.FromRgb(200, 212, 230)), Margin = new Thickness(0, 0, 0, 6) });
        var box = new TextBox { Text = initial, Padding = new Thickness(6, 4, 6, 4), Background = new SolidColorBrush(Color.FromRgb(32, 42, 58)), Foreground = Brushes.White, CaretBrush = Brushes.White };
        root.Children.Add(box);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        var ok = new Button { Content = "确定", Width = 72, Margin = new Thickness(0, 0, 8, 0), Background = new SolidColorBrush(Color.FromRgb(72, 110, 170)), Foreground = Brushes.White };
        var cancel = new Button { Content = "取消", Width = 72, Background = new SolidColorBrush(Color.FromRgb(44, 58, 78)), Foreground = Brushes.White };
        ok.Click += (_, _) => { dialog.DialogResult = true; dialog.Close(); };
        cancel.Click += (_, _) => dialog.Close();
        buttons.Children.Add(ok); buttons.Children.Add(cancel);
        root.Children.Add(buttons);
        dialog.Content = root;
        dialog.Loaded += (_, _) => { box.Focus(); box.SelectAll(); };
        return dialog.ShowDialog() == true ? box.Text : null;
    }

    private void OnNavigationChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.Source, NavTabs)) return;
        SyncCategoryButtons();
        if (_refreshing || !IsLoaded) return;
        if (NavTabs.SelectedItem == TagsTab)
        {
            RefreshTagsPage();
            return;
        }
        ListBox? active = NavTabs.SelectedItem == ModelsTab ? LstModels
            : NavTabs.SelectedItem == LightsTab ? LstLights
            : NavTabs.SelectedItem == CamerasTab ? LstShots
            : NavTabs.SelectedItem == ShadersTab ? LstShaders
            : NavTabs.SelectedItem == RenderersTab ? LstRenderers : null;
        if (active?.Items.Count > 0)
            ApplyRowSelection(active, (TreeItem)active.Items[0], false);
        else
        {
            ResetSelectionState();
            BuildInspector();
        }
        if (NavTabs.SelectedItem == CamerasTab)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_closed) return;
                Scene.Renderer.FrameCameras();
                Scene.RefreshGizmo();
            }));
        }
    }

    private void RefreshTagsPage(string? selectTag = null)
    {
        var scene = _package.Scene;
        TagManagerWindow.EnsureCatalog(scene);
        var keep = selectTag ?? (LstTags.SelectedItem as TreeItem)?.Value as string;
        _refreshing = true;
        try
        {
            var rows = scene.Tags.Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(t => new TreeItem(t, t)).ToList();
            LstTags.ItemsSource = rows;
            var chosen = rows.FirstOrDefault(r => string.Equals((string)r.Value, keep, StringComparison.OrdinalIgnoreCase))
                ?? rows.FirstOrDefault();
            LstTags.SelectedItem = chosen;
            RefreshTagModels(chosen?.Value as string);
        }
        finally { _refreshing = false; }
    }

    private void RefreshTagModels(string? tag)
    {
        _refreshing = true;
        try
        {
            TagNameBox.Text = tag ?? "";
            LstTagModels.ItemsSource = string.IsNullOrWhiteSpace(tag)
                ? null
                : _package.Scene.Models
                    .Where(m => m.Tags.Contains(tag, StringComparer.OrdinalIgnoreCase))
                    .Select(m => new TreeItem("模型 · " + Display(m.Name, "未命名模型"), m)).ToList();
            LstTagModels.SelectedItem = null;
        }
        finally { _refreshing = false; }
    }

    private void OnTagRowChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_refreshing) return;
        RefreshTagModels((LstTags.SelectedItem as TreeItem)?.Value as string);
    }

    private void OnTaggedModelSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_refreshing || LstTagModels.SelectedItem is not TreeItem { Value: ModelInstance model }) return;
        _pickedPreviewId = null;
        _activeBoneName = null;
        NavTabs.SelectedItem = ModelsTab;
        var row = (LstModels.ItemsSource as IEnumerable<TreeItem>)?.FirstOrDefault(i => ReferenceEquals(i.Value, model));
        if (row is null) return;
        // The tab change selects the first row. Re-apply the tagged model after that navigation settles.
        Dispatcher.BeginInvoke(new Action(() =>
        {
            ApplyRowSelection(LstModels, row, false);
            LstModels.ScrollIntoView(row);
            StatusText.Text = "已选中 " + Display(model.Name, "未命名模型");
        }), System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private async void OnTagCreate(object sender, RoutedEventArgs e)
    {
        var name = TagNameBox.Text.Trim();
        if (name.Length == 0) return;
        if (_package.Scene.Tags.Contains(name, StringComparer.OrdinalIgnoreCase))
        {
            StatusText.Text = "标签已存在";
            return;
        }
        _package.Scene.Tags.Add(name);
        await CommitAsync("已新建标签");
        RefreshTagsPage(name);
    }

    private async void OnTagRename(object sender, RoutedEventArgs e)
    {
        if ((LstTags.SelectedItem as TreeItem)?.Value is not string old) return;
        var next = TagNameBox.Text.Trim();
        if (next.Length == 0 || string.Equals(next, old, StringComparison.OrdinalIgnoreCase)) return;
        if (_package.Scene.Tags.Contains(next, StringComparer.OrdinalIgnoreCase)) { StatusText.Text = "标签已存在"; return; }
        var index = _package.Scene.Tags.FindIndex(t => t.Equals(old, StringComparison.OrdinalIgnoreCase));
        if (index < 0) return;
        _package.Scene.Tags[index] = next;
        foreach (var tags in AllTagLists())
            for (var i = 0; i < tags.Count; i++)
                if (tags[i].Equals(old, StringComparison.OrdinalIgnoreCase)) tags[i] = next;
        await CommitAsync("已重命名标签");
        RefreshTagsPage(next);
    }

    private async void OnTagDelete(object sender, RoutedEventArgs e)
    {
        if ((LstTags.SelectedItem as TreeItem)?.Value is not string old) return;
        _package.Scene.Tags.RemoveAll(t => t.Equals(old, StringComparison.OrdinalIgnoreCase));
        foreach (var tags in AllTagLists())
            tags.RemoveAll(t => t.Equals(old, StringComparison.OrdinalIgnoreCase));
        await CommitAsync("已删除标签");
        RefreshTagsPage();
    }

    private IEnumerable<List<string>> AllTagLists()
    {
        foreach (var model in _package.Scene.Models) yield return model.Tags;
        foreach (var shader in _package.Scene.Shaders)
            foreach (var node in shader.Nodes)
                yield return node.TargetTags;
    }

    private void OnModelPicked(string modelId)
    {
        if (_suppressNextPick) { _suppressNextPick = false; return; }
        if (NavTabs.SelectedItem != ModelsTab) return;
        if (string.IsNullOrEmpty(modelId))
        {
            ClearSelection();
            return;
        }
        var model = _package.Scene.Models.FirstOrDefault(m => m.Id == modelId);
        if (model is null)
        {
            if (!_editorPreview.ContainsKey(modelId)) return;
            _refreshing = true;
            try
            {
                foreach (var list in RowLists()) list.SelectedItems.Clear();
            }
            finally { _refreshing = false; }
            _selected = GetCharacterOverride(modelId);
            _pickedPreviewId = modelId;
            _activeBoneName = null;
            _actionModelId = null;
            _actionTarget = "";
            RefreshSideActionLists();
            RefreshAnimationsList();
            BuildInspector();
            return;
        }
        _refreshing = true;
        try
        {
            foreach (var list in RowLists()) if (!ReferenceEquals(list, LstModels)) list.SelectedItems.Clear();
            LstModels.SelectedItems.Clear();
            var row = (LstModels.ItemsSource as IEnumerable<TreeItem>)?.FirstOrDefault(i => ReferenceEquals(i.Value, model));
            if (row is not null) LstModels.SelectedItems.Add(row);
            _selected = model;
        }
        finally { _refreshing = false; }
        _pickedPreviewId = null;
        _activeBoneName = null;
        _actionModelId = model.Id;
        _actionTarget = "model:" + model.Id;
        RefreshSideActionLists();
        RefreshAnimationsList();
        BuildInspector();
    }

    private void OnNodePicked(string modelId, string nodeName)
    {
        if (_suppressNextPick) { _suppressNextPick = false; return; }
        if (NavTabs.SelectedItem != ModelsTab) return;
        var model = _package.Scene.Models.FirstOrDefault(m => m.Id == modelId);
        if (model is null)
        {
            if (!_editorPreview.ContainsKey(modelId)) return;
            _refreshing = true;
            try { foreach (var list in RowLists()) list.SelectedItems.Clear(); }
            finally { _refreshing = false; }
            _selected = GetCharacterOverride(modelId);
            _pickedPreviewId = modelId;
            _activeBoneName = nodeName;
            _actionModelId = null;
            _actionTarget = "";
            RefreshSideActionLists();
            RefreshAnimationsList();
            BuildInspector();
            StatusText.Text = "已选中角色预览节点：" + nodeName;
            return;
        }
        _refreshing = true;
        try
        {
            foreach (var list in RowLists()) if (!ReferenceEquals(list, LstModels)) list.SelectedItems.Clear();
            LstModels.SelectedItems.Clear();
            var row = (LstModels.ItemsSource as IEnumerable<TreeItem>)?.FirstOrDefault(i => ReferenceEquals(i.Value, model));
            if (row is not null) LstModels.SelectedItems.Add(row);
            _selected = model;
        }
        finally { _refreshing = false; }
        _pickedPreviewId = null;
        _activeBoneName = nodeName;
        _actionModelId = model.Id;
        _actionTarget = "model:" + model.Id;
        RefreshSideActionLists();
        RefreshAnimationsList();
        BuildInspector();
        StatusText.Text = "已选中节点：" + nodeName;
    }

    private void OnLightPicked(LightConfig light)
    {
        if (_suppressNextPick) { _suppressNextPick = false; return; }
        if (NavTabs.SelectedItem != LightsTab) return;
        var row = LstLights.Items.OfType<TreeItem>().FirstOrDefault(r => ReferenceEquals(r.Value, light));
        _refreshing = true;
        try
        {
            foreach (var list in RowLists()) list.SelectedItems.Clear();
            if (row is not null) LstLights.SelectedItems.Add(row);
            _selected = light;
        }
        finally { _refreshing = false; }
        _pickedPreviewId = null;
        _activeBoneName = null;
        _actionModelId = null;
        _actionTarget = "light:" + light.Id;
        RefreshSideActionLists();
        RefreshAnimationsList();
        BuildInspector();
        StatusText.Text = "已选中光源：" + light.Name;
    }

    private void OnCameraPicked(string id)
    {
        if (NavTabs.SelectedItem != CamerasTab || _refreshing) return;
        var row = LstShots.Items.OfType<TreeItem>().FirstOrDefault(r => r.Value is CameraShotConfig s && s.Id == id);
        if (row is not null) ApplyRowSelection(LstShots, row, false);
    }

    private void OnSelectionCleared()
    {
        if (_suppressNextPick) { _suppressNextPick = false; return; }
        if (!ReferenceEquals(NavTabs.SelectedItem, ModelsTab) && !ReferenceEquals(NavTabs.SelectedItem, LightsTab) && !ReferenceEquals(NavTabs.SelectedItem, CamerasTab)) return;
        ClearSelection();
    }

    private async void OnSceneClicked(System.Numerics.Vector2 point)
    {
        if (_closed || _placementModelId is not { } id) return;
        var model = _package.Scene.Models.FirstOrDefault(m => m.Id == id);
        if (model is null) { _placementModelId = null; return; }
        var ground = Scene.Renderer.ScreenPointToGround(point, (float)Scene.ActualWidth, (float)Scene.ActualHeight);
        if (ground is null) { StatusText.Text = "请在地面上点击放置模型"; return; }
        _placementModelId = null;
        _suppressNextPick = true;
        PrepareModelManualEdit(model);
        model.Transform.Position = new Vec3Value(ground.Value.X, 0f, ground.Value.Z);
        ApplyModelTransformLive(model.Id);
        await CommitAsync("模型已放到点击位置");
        RefreshTree(model);
        BuildInspector();
        StatusText.Text = "模型已放到点击位置";
    }

    private void ClearSelection()
    {
        var keyframeWasActive = IsKeyframeDockActive;
        _refreshing = true;
        try { foreach (var list in RowLists()) list.SelectedItems.Clear(); }
        finally { _refreshing = false; }
        ResetSelectionState();
        BuildInspector();
        _ = SaveAfterDeselectAsync(keyframeWasActive);
    }

    private void ResetSelectionState()
    {
        _selected = null;
        _pickedPreviewId = null;
        _activeBoneName = null;
        _actionModelId = null;
        _actionTarget = "";
        RefreshSideActionLists();
        RefreshAnimationsList();
    }

    private async Task SaveAfterDeselectAsync(bool keyframeWasActive)
    {
        try
        {
            await _packages.SaveAsync(_package);
            if (!_closed) StatusText.Text = keyframeWasActive ? "已取消选择，关键帧编辑已结束" : "已取消选择";
        }
        catch (Exception ex)
        {
            LogError("编辑器取消选择后保存失败", ex);
            if (!_closed) StatusText.Text = "保存失败：" + ex.Message;
        }
    }

    private void RefreshAnimationsList()
    {
        var prev = _refreshing;
        _refreshing = true;
        try
        {
            var rows = new List<TreeItem>();
            if (!string.IsNullOrEmpty(_actionModelId))
            {
                rows.AddRange(_package.Scene.Animations
                    .Where(a => string.IsNullOrEmpty(a.TargetId) || string.Equals(a.TargetId, _actionModelId, StringComparison.Ordinal))
                    .Select(a => new TreeItem("动作 · " + Display(a.Name, "未命名动作"), a)));
                rows.AddRange(ActionClips("model:" + _actionModelId));
            }
            LstAnimations.ItemsSource = rows;
        }
        finally { _refreshing = prev; }
    }

    private List<TreeItem> ActionClips(string target) =>
        _package.Scene.Keyframes
            .Where(k => string.Equals(k.Target, target, StringComparison.Ordinal))
            .Select(k => new TreeItem("动作 · " + Display(k.Name, "未命名动作"), k))
            .ToList();

    private void RefreshSideActionLists()
    {
        if (LstLightActions is null || LstShotActions is null) return;
        var prev = _refreshing;
        _refreshing = true;
        try
        {
            var lights = _actionTarget.StartsWith("light:", StringComparison.Ordinal) ? ActionClips(_actionTarget) : [];
            LstLightActions.ItemsSource = lights;
            var shots = _actionTarget.StartsWith("camera:", StringComparison.Ordinal) ? ActionClips(_actionTarget) : [];
            LstShotActions.ItemsSource = shots;
        }
        finally { _refreshing = prev; }
    }

    private async void OnAddObjectAction(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_actionTarget))
        {
            StatusText.Text = "请先选择模型、光源或相机";
            return;
        }
        var target = _actionTarget;
        var index = _package.Scene.Keyframes.Count(k => string.Equals(k.Target, target, StringComparison.Ordinal)) + 1;
        var clip = new KeyframeClip
        {
            Target = target,
            Name = SideActionLabel(target) + " " + index.ToString(CultureInfo.InvariantCulture),
            Duration = 5f,
            Loop = false
        };
        _package.Scene.Keyframes.Add(clip);
        await CommitAsync("已添加动作");
        if (_closed) return;
        RefreshAnimationsList();
        RefreshSideActionLists();
        OpenKeyframeEditor(target, clip.Id);
        StatusText.Text = "已添加动作并打开关键帧编辑器";
    }

    private string SideActionLabel(string target)
    {
        var id = target.Contains(':') ? target[(target.IndexOf(':') + 1)..] : target;
        return target.StartsWith("light:", StringComparison.Ordinal)
            ? "光源动作 · " + Display(_package.Scene.Lights.FirstOrDefault(l => l.Id == id)?.Name, "未命名光源")
            : target.StartsWith("camera:", StringComparison.Ordinal)
                ? "相机动作 · " + Display(_package.Scene.CameraShots.FirstOrDefault(c => c.Id == id)?.Name, "未命名镜头")
                : "模型动作 · " + Display(_package.Scene.Models.FirstOrDefault(m => m.Id == id)?.Name, "未命名模型");
    }

    private void BuildInspector()
    {
        _liveFieldUpdates.Clear();
        InspectorPanel.Children.Clear();
        switch (_selected)
        {
            case SceneGroup group:
                BuildGroupInspector(group);
                break;
            case ModelInstance model:
                AddHeader("模型");
                AddText("名称", () => model.Name, v => model.Name = v);
                AddCheck("显示", () => model.Visible, v => model.Visible = v);
                AddCheck("生成阴影贴图", () => model.CastShadow, v => { model.CastShadow = v; Scene.Renderer.RefreshShadows(); });
                AddCheck("显示阴影贴图", () => model.ReceiveShadow, v => { model.ReceiveShadow = v; Scene.Renderer.RefreshShadows(); });
                var modelShaderPanel = new StackPanel { Orientation = Orientation.Horizontal };
                modelShaderPanel.Children.Add(new TextBlock
                {
                    Text = model.ShaderMix.Count == 0 ? "基础外观" : string.Join(" · ", model.ShaderMix.Select(b =>
                        $"{( _package.Scene.Shaders.FirstOrDefault(s => s.Id == b.ShaderId)?.Name ?? "已删除")} {b.Weight:0.00}")),
                    VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 150
                });
                var modelShaderButton = new Button { Content = "配置", Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(6, 2, 6, 2) };
                modelShaderButton.Click += async (_, _) =>
                {
                    var dialog = new ModelShaderWindow(_package.Scene.Shaders, model.ShaderMix) { Owner = this };
                    if (dialog.ShowDialog() != true) return;
                    model.ShaderMix = dialog.SelectedBindings;
                    await CommitAsync("已更新模型着色器");
                };
                modelShaderPanel.Children.Add(modelShaderButton);
                AddRow("着色器混合", modelShaderPanel);
                AddVec3("位置", () => model.Transform.Position, v => { PrepareModelManualEdit(model); model.Transform.Position = v; ApplyModelTransformLive(model.Id); });
                AddVec3("旋转角度(°)", () => model.Transform.Rotation, v => { PrepareModelManualEdit(model); model.Transform.Rotation = v; ApplyModelTransformLive(model.Id); });
                AddVec3("缩放", () => model.Transform.Scale, v => { PrepareModelManualEdit(model); model.Transform.Scale = v; ApplyModelTransformLive(model.Id); });
                AddCheck("自发光", () => model.EmissiveEnabled, v => model.EmissiveEnabled = v);
                AddColor("发光颜色", () => model.EmissiveColor, v => model.EmissiveColor = v,
                    () => Scene.Renderer.RefreshAppearance());
                AddNumber("发光强度", () => model.EmissiveStrength, v => model.EmissiveStrength = v, 0.05f);
                AddNumber("基础亮度", () => model.BaseBrightness, v =>
                {
                    model.BaseBrightness = Math.Clamp(v, -1f, 1f);
                    Scene.Renderer.RefreshAppearance();
                }, 0.05f);
                AddHeader("节点旋转");
                var nodePanel = new StackPanel();
                var nodeNames = Scene.Renderer.GetModelNodeNames(model.Id);
                if (nodeNames.Count == 0)
                {
                    nodePanel.Children.Add(new TextBlock { Text = "加载后可编辑模型节点。", Opacity = 0.65, TextWrapping = TextWrapping.Wrap });
                }
                else
                {
                    var picker = new ComboBox { ItemsSource = nodeNames };
                    AddRow("节点", picker);
                    if (!string.IsNullOrEmpty(_activeBoneName) && nodeNames.Contains(_activeBoneName, StringComparer.OrdinalIgnoreCase))
                        picker.SelectedItem = nodeNames.First(n => n.Equals(_activeBoneName, StringComparison.OrdinalIgnoreCase));
                    else picker.SelectedIndex = 0;
                    picker.SelectionChanged += (_, _) =>
                    {
                        nodePanel.Children.Clear();
                        if (picker.SelectedItem is not string name) return;
                        _activeBoneName = name;
                        SyncGizmoTarget();
                        if (!model.Nodes.TryGetValue(name, out var nodeTransform))
                            nodeTransform = new TransformValue();
                        var selected = nodeTransform;
                        AddVec3("旋转角度(°)", () => selected.Rotation, v => { selected.Rotation = v; model.Nodes[name] = selected; }, nodePanel);
                        AddVec3("位置", () => selected.Position, v => { selected.Position = v; model.Nodes[name] = selected; }, nodePanel);
                    };
                }
                InspectorPanel.Children.Add(nodePanel);
                if (model.Nodes.Count > 0)
                {
                    AddHeader("已编辑节点");
                    foreach (var name in model.Nodes.Keys.ToArray())
                    {
                        var key = name;
                        AddVec3(key, () => model.Nodes[key].Rotation, v => model.Nodes[key].Rotation = v);
                    }
                }
                break;
            case TransformValue character:
                var individual = _pickedPreviewId is not null && _editorPreview.ContainsKey(_pickedPreviewId);
                AddHeader(individual ? "角色模型（BP）· 当前角色" : "角色模型（BP）· 全局变换");
                if (individual && _pickedPreviewId is { } previewKey)
                {
                    if (_characterCatalog is not null)
                    {
                        var isHunter = previewKey.EndsWith("hunter", StringComparison.OrdinalIgnoreCase);
                        var choices = _characterCatalog.Characters
                            .GroupBy(c => c.CharacterId, StringComparer.OrdinalIgnoreCase)
                            .Select(g => g.First())
                            .Where(c => IsHunterCamp(c.Camp) == isHunter)
                            .OrderBy(c => c.DisplayName, StringComparer.CurrentCulture)
                            .ToList();
                        var combo = new ComboBox
                        {
                            ItemsSource = choices,
                            DisplayMemberPath = nameof(CharacterCatalogEntry.DisplayName),
                            MaxDropDownHeight = 320,
                            Margin = new Thickness(0, 0, 0, 4)
                        };
                        var currentId = _package.Scene.PreviewCharacters.TryGetValue(previewKey, out var chosen)
                            ? chosen
                            : (isHunter ? "厂长.png" : "幸运儿.png");
                        var currentEntry = choices.FirstOrDefault(c => string.Equals(c.CharacterId, currentId, StringComparison.OrdinalIgnoreCase))
                            ?? choices.FirstOrDefault();
                        if (currentEntry is not null) combo.SelectedItem = currentEntry;
                        var suppress = true;
                        combo.SelectionChanged += async (_, _) =>
                        {
                            if (suppress || combo.SelectedItem is not CharacterCatalogEntry entry) return;
                            await ChangePreviewCharacterAsync(previewKey, entry.CharacterId);
                        };
                        suppress = false;
                        AddRow("角色", combo);
                    }
                    var mixKey = CharacterMixKey(previewKey);
                    if (!_package.Scene.CharacterShaderMixes.TryGetValue(mixKey, out var characterMix))
                        _package.Scene.CharacterShaderMixes[mixKey] = characterMix = [];
                    var characterShaderPanel = new StackPanel { Orientation = Orientation.Horizontal };
                    characterShaderPanel.Children.Add(new TextBlock
                    {
                        Text = characterMix.Count == 0 ? "基础外观" : string.Join(" · ", characterMix.Select(b =>
                            $"{(_package.Scene.Shaders.FirstOrDefault(s => s.Id == b.ShaderId)?.Name ?? "已删除")} {b.Weight:0.00}")),
                        VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 150
                    });
                    var characterShaderButton = new Button { Content = "配置", Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(6, 2, 6, 2) };
                    characterShaderButton.Click += async (_, _) =>
                    {
                        var dialog = new ModelShaderWindow(_package.Scene.Shaders, characterMix) { Owner = this };
                        if (dialog.ShowDialog() != true) return;
                        _package.Scene.CharacterShaderMixes[mixKey] = dialog.SelectedBindings;
                        await CommitAsync("已更新角色着色器");
                    };
                    characterShaderPanel.Children.Add(characterShaderButton);
                    AddRow("着色器混合", characterShaderPanel);
                    _package.Scene.CharacterBaseBrightness ??= [];
                    AddNumber("基础亮度", () => _package.Scene.CharacterBaseBrightness.TryGetValue(previewKey, out var brightness) ? brightness : 0f, v =>
                    {
                        var value = Math.Clamp(v, -1f, 1f);
                        _package.Scene.CharacterBaseBrightness[previewKey] = value;
                        Scene.Renderer.UpdateRuntimeCharacterBrightness(previewKey, value);
                    }, 0.05f);
                }
                AddVec3("位置", () => character.Position, v => character.Position = v);
                AddVec3("旋转角度(°)", () => character.Rotation, v => character.Rotation = v);
                AddVec3("缩放", () => character.Scale, v => character.Scale = v);
                InspectorPanel.Children.Add(new TextBlock
                {
                    Text = individual ? "调整当前角色的位置、大小和朝向，不影响其他角色。" : "调整 BP 中全部角色的位置、大小和朝向。",
                    Opacity = 0.65, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0)
                });
                break;
            case LightConfig light:
                AddHeader("光源");
                AddText("名称", () => light.Name, v => light.Name = v);
                AddCheck("启用", () => light.Enabled, v => light.Enabled = v);
                AddEnum("类型", () => light.Kind, v => light.Kind = v);
                AddVec3("位置", () => light.Position, v => { light.Position = v; Scene.Renderer.HoldStaticKeyframePreview("light:" + light.Id); Scene.Renderer.RefreshLight(light.Id); });
                AddVec3("方向", () => light.Direction, v => { light.Direction = v; Scene.Renderer.HoldStaticKeyframePreview("light:" + light.Id); Scene.Renderer.RefreshLight(light.Id); });
                AddColor("颜色", () => light.Color, v => light.Color = v,
                    () => Scene.Renderer.RefreshLight(light.Id));
                AddNumber("强度", () => light.Intensity, v => light.Intensity = Math.Max(0, v), 0.1f);
                AddNumber("范围", () => light.Range, v => light.Range = Math.Max(0.01f, v), 0.2f);
                AddNumber("内锥角", () => light.InnerAngle, v => light.InnerAngle = Math.Clamp(v, 1, 89), 1);
                AddNumber("外锥角", () => light.OuterAngle, v => light.OuterAngle = Math.Clamp(v, 1, 89), 1);
                AddCheck("投射阴影", () => light.CastShadows, v => light.CastShadows = v);
                break;
            case CameraShotConfig shot:
                AddHeader("相机镜头");
                AddText("名称", () => shot.Name, v => shot.Name = v);
                AddCheck("启用", () => shot.Enabled, v => shot.Enabled = v);
                AddEnum("运动", () => shot.Mode, v => shot.Mode = v);
                void Live(Vec3Value _) { if (NavTabs.SelectedItem == CamerasTab) Scene.RefreshGizmo(); }
                AddVec3("位置", () => shot.Position, v => { shot.Position = v; Live(v); });
                AddVec3("目标", () => shot.Target, v => { shot.Target = v; Live(v); });
                AddNumber("视场角", () => shot.Fov, v => { shot.Fov = Math.Clamp(v, 5, 120); Live(default); }, 1);
                AddNumber("焦距 (mm，0=使用视场角)", () => shot.FocalLength, v => { shot.FocalLength = Math.Clamp(v, 0, 300); Live(default); }, 1);
                AddNumber("曝光补偿 (档)", () => shot.Exposure, v => { shot.Exposure = Math.Clamp(v, -5, 5); }, 0.1f);
                AddNumber("白平衡 (K)", () => shot.WhiteBalance, v => { shot.WhiteBalance = Math.Clamp(v, 2000, 12000); }, 100);
                AddNumber("光圈 F 值", () => shot.Aperture, v => { shot.Aperture = Math.Clamp(v, 0.7f, 32); }, 0.1f);
                AddNumber("放大倍率", () => shot.Magnification, v => { shot.Magnification = Math.Clamp(v, 0.1f, 20); Live(default); }, 0.05f);
                AddNumber("速度", () => shot.Speed, v => shot.Speed = Math.Max(0, v), 0.05f);
                AddNumber("幅度", () => shot.Amplitude, v => shot.Amplitude = Math.Max(0, v), 1);
                AddEnum("触发事件", () => ParseTrigger(shot.Trigger), v => shot.Trigger = v.ToString());
                AddNumber("时长（秒）", () => shot.Duration, v => shot.Duration = Math.Max(0, v), 0.1f);
                AddActionButton("设为当前镜头", () => { _package.Scene.ActiveCameraShotId = shot.Id; Scene.Renderer.SetShot(shot); });
                break;
            case AnimationActionConfig action:
                AddHeader("动作");
                AddText("名称", () => action.Name, v => action.Name = v);
                AddCheck("启用", () => action.Enabled, v => action.Enabled = v);
                AddCheck("循环", () => action.Loop, v => action.Loop = v);
                AddEnum("触发事件", () => action.Trigger, v => action.Trigger = v);
                AddNumber("时长（秒）", () => action.Duration, v => action.Duration = Math.Max(0.01f, v), 0.1f);
                AddNumber("速度", () => action.Speed, v => action.Speed = Math.Max(0.01f, v), 0.05f);
                AddNumber("呼吸", () => action.Breath, v => action.Breath = v, 0.005f);
                AddNumber("浮动", () => action.Bob, v => action.Bob = v, 0.005f);
                AddNumber("摆动", () => action.Sway, v => action.Sway = v, 0.5f);
                AddNumber("出场位移", () => action.EntranceDistance, v => action.EntranceDistance = v, 0.05f);
                AddHeader("骨骼动作");
                var boneNames = _package.Scene.Models
                    .Where(m => m.IsCharacter)
                    .SelectMany(m => Scene.Renderer.GetModelNodeNames(m.Id))
                    .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n => n).ToList();
                if (boneNames.Count > 0)
                {
                    var bonePicker = new ComboBox { ItemsSource = boneNames };
                    AddRow("骨骼节点", bonePicker);
                    var addBone = new Button { Content = "添加骨骼动作", Margin = new Thickness(0, 4, 0, 2), HorizontalAlignment = HorizontalAlignment.Stretch };
                    addBone.Click += async (_, _) =>
                    {
                        if (bonePicker.SelectedItem is not string name) return;
                        if (!action.NodeRotations.ContainsKey(name)) action.NodeRotations[name] = new Vec3Value(12, 0, 0);
                        await CommitAsync("已添加骨骼动作");
                        BuildInspector();
                    };
                    InspectorPanel.Children.Add(addBone);
                }
                else
                {
                    InspectorPanel.Children.Add(new TextBlock { Text = "载入角色后可为动作添加骨骼摆幅。", Opacity = 0.65, TextWrapping = TextWrapping.Wrap });
                }
                foreach (var name in action.NodeRotations.Keys.ToArray())
                {
                    var key = name;
                    AddVec3("摆幅(°) " + key, () => action.NodeRotations[key], v => action.NodeRotations[key] = v);
                }
                AddActionButton("在编辑器中预览", () => Scene.Renderer.Trigger(action.Trigger));
                break;
            case KeyframeClip clip:
                AddHeader("关键帧动作");
                AddText("名称", () => clip.Name, v => clip.Name = v);
                AddCheck("启用", () => clip.Enabled, v => clip.Enabled = v);
                AddCheck("循环", () => clip.Loop, v => clip.Loop = v);
                AddNumber("时长（秒）", () => clip.Duration, v => clip.Duration = Math.Max(0.01f, v), 0.1f);
                AddRow("目标", new TextBlock
                {
                    Text = SideActionLabel(!string.IsNullOrEmpty(clip.Target) ? clip.Target : "model:"),
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
                break;
            case ShaderConfig shader:
                if (_package.Scene.Renderers.Contains(shader))
                {
                    AddHeader("画面渲染器");
                    AddText("名称", () => shader.Name, v => shader.Name = v);
                    AddCheck("启用", () => shader.Enabled, v => shader.Enabled = v);
                    AddActionButton("设为当前渲染器", () =>
                    {
                        _package.Scene.ActiveRendererId = shader.Id;
                        RefreshShaderPicker();
                        _ = CommitAsync("渲染器：" + shader.Name);
                    });
                    AddNumber("亮度", () => shader.Brightness, v => shader.Brightness = Math.Clamp(v, 0f, 3f), 0.05f);
                    AddNumber("对比度", () => shader.Contrast, v => shader.Contrast = Math.Clamp(v, 0f, 3f), 0.05f);
                    AddNumber("饱和度", () => shader.Saturation, v => shader.Saturation = Math.Clamp(v, 0f, 3f), 0.05f);
                    AddNumber("色相偏移（度）", () => shader.HueShift, v => shader.HueShift = Math.Clamp(v, -180f, 180f), 5f);
                    AddNumber("高光", () => shader.Highlight, v => shader.Highlight = Math.Clamp(v, 0f, 3f), 0.05f);
                    AddCurveEditor(shader.Curve, () => Scene.Renderer.RefreshRendererEffect());
                    break;
                }
                AddHeader("着色器");
                AddText("名称", () => shader.Name, v => shader.Name = v);
                AddColor("主色", () => shader.Tint, v => shader.Tint = v,
                    () => Scene.Renderer.RefreshAppearance());
                AddNumber("金属度", () => shader.Metallic, v => shader.Metallic = Math.Clamp(v, 0, 1), 0.05f);
                AddNumber("粗糙度", () => shader.Roughness, v => shader.Roughness = Math.Clamp(v, 0, 1), 0.05f);
                AddNumber("环境光", () => shader.Ambient, v => shader.Ambient = Math.Max(0, v), 0.05f);
                AddNumber("色相偏移（度）", () => shader.HueShift, v => shader.HueShift = Math.Clamp(v, -180f, 180f), 5f);
                AddNumber("对比度", () => shader.Contrast, v => shader.Contrast = Math.Clamp(v, 0f, 3f), 0.05f);
                AddNumber("高光", () => shader.Highlight, v => shader.Highlight = Math.Clamp(v, 0f, 3f), 0.05f);
                AddNumber("饱和度", () => shader.Saturation, v => shader.Saturation = Math.Clamp(v, 0f, 3f), 0.05f);
                AddNumber("亮度", () => shader.Brightness, v => shader.Brightness = Math.Clamp(v, 0f, 3f), 0.05f);
                AddCurveEditor(shader.Curve, () => Scene.Renderer.RefreshAppearance());
                AddText("文件名", () => shader.FileName, v => shader.FileName = v);
                AddText("贴图资产 ID", () => shader.TextureAssetId, v => shader.TextureAssetId = v);
                InspectorPanel.Children.Add(new TextBlock { Text = "片段着色器", Margin = new Thickness(0, 9, 0, 3) });
                var source = new TextBox
                {
                    Text = shader.Source, AcceptsReturn = true, AcceptsTab = true, Height = 180,
                    FontFamily = new FontFamily("Consolas"), TextWrapping = TextWrapping.NoWrap,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto
                };
                source.LostFocus += async (_, _) =>
                {
                    if (source.Text == shader.Source) return;
                    shader.Source = source.Text;
                    await CommitAsync("着色器已更新");
                };
                InspectorPanel.Children.Add(source);
                InspectorPanel.Children.Add(new TextBlock
                {
                    Text = "这段 GLSL 不会被编译，只读取 metallic、roughness、ambient、opacity、emissive_strength、tint、emissive 七个参数；节点图里的同名输出优先。",
                    Opacity = 0.65, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0)
                });
                break;
            default:
                InspectorPanel.Children.Add(new TextBlock { Text = "选择左侧的场景内容以编辑参数。", TextWrapping = TextWrapping.Wrap, Opacity = 0.7 });
                break;
        }
        SyncGizmoTarget();
        BuildActionBar();
        SyncBottomEditor();
    }

    private void AddHeader(string text)
    {
        InspectorPanel.Children.Add(new TextBlock { Text = text, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 8, 0, 4) });
    }

    private void AttachRendererStatus()
    {
        var renderer = Scene.Renderer;
        if (ReferenceEquals(_statusRenderer, renderer)) return;
        if (_statusRenderer is not null) _statusRenderer.ShaderStatusChanged -= OnRendererShaderStatusChanged;
        _statusRenderer = renderer;
        renderer.ShaderStatusChanged += OnRendererShaderStatusChanged;
    }

    private void DetachRendererStatus()
    {
        if (_statusRenderer is not null) _statusRenderer.ShaderStatusChanged -= OnRendererShaderStatusChanged;
        _statusRenderer = null;
    }

    private void OnRendererShaderStatusChanged(object? sender, EventArgs e)
    {
        if (_closed) return;
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(UpdateGraphRendererStatus);
            return;
        }
        UpdateGraphRendererStatus();
    }

    private void UpdateGraphRendererStatus()
    {
        if (_closed || _shaderGraphView is null || _graphShader is null) return;
        try
        {
            var status = Scene.Renderer.ShaderStatus;
            _shaderGraphView.UpdateRendererStatus(status is not null && status.RendererId == _graphShader.Id ? status : null);
        }
        catch (Exception ex) { LogError("节点图着色状态刷新失败", ex); }
    }

    private void OpenShaderGraph(ShaderConfig shader)
    {
        try
        {
            var wasKeyframe = IsKeyframeDockActive;
            _keyframeView?.Deactivate();
            if (wasKeyframe) RestoreEditingCamera();
            if (_shaderGraphView is null || !ReferenceEquals(_graphShader, shader))
            {
                var view = new ShaderGraphView(shader, _package.Scene);
                view.Saved += (_, _) => _ = CommitAsync("节点图已保存");
                view.PreviewChanged += (_, _) =>
                {
                    try
                    {
                        Scene.Renderer.RefreshAppearance();
                        Scene.Renderer.RefreshRendererEffect();
                    }
                    catch (Exception ex) { LogError("节点图预览刷新失败", ex); }
                };
                _shaderGraphView = view;
                _graphShader = shader;
                ShaderGraphHost.Content = view;
            }
            ShaderGraphHost.Visibility = Visibility.Visible;
            KeyframeHost.Visibility = Visibility.Collapsed;
            DockPlaceholder.Visibility = Visibility.Collapsed;
            Scene.ResetInteraction();
            SyncGizmoTarget();
            AttachRendererStatus();
            UpdateGraphRendererStatus();
            StatusText.Text = "已打开节点图（底部面板）";
        }
        catch (Exception ex) { StatusText.Text = "节点图保存失败：" + ex.Message; }
    }

    private void OnEditRendererGraph(object sender, RoutedEventArgs e)
    {
        var scene = _package.Scene;
        var renderer = scene.Renderers.FirstOrDefault(r => r.Id == scene.ActiveRendererId) ?? scene.Renderers.FirstOrDefault();
        if (renderer is not null) OpenShaderGraph(renderer);
        else StatusText.Text = "请先选择渲染器";
    }

    private void AddRow(string label, UIElement editor, Panel? host = null)
    {
        var grid = new Grid { Margin = new Thickness(0, 3, 0, 3) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(86) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var text = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        Grid.SetColumn(text, 0);
        Grid.SetColumn(editor, 1);
        grid.Children.Add(text);
        grid.Children.Add(editor);
        (host ?? InspectorPanel).Children.Add(grid);
    }

    private void AddText(string label, Func<string> get, Action<string> set)
    {
        var box = new TextBox { Text = get() ?? "" };
        box.LostFocus += async (_, _) =>
        {
            if (box.Text == get()) return;
            set(box.Text);
            await CommitAsync("已更新");
        };
        AddRow(label, box);
    }

    private void AddNumber(string label, Func<float> get, Action<float> set, float step)
    {
        var box = new TextBox { Text = get().ToString("0.###", CultureInfo.InvariantCulture) };
        void Commit()
        {
            if (!float.TryParse(box.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
            {
                box.Text = get().ToString("0.###", CultureInfo.InvariantCulture);
                return;
            }
            if (Math.Abs(value - get()) < 0.00001f) return;
            set(value);
            box.Text = get().ToString("0.###", CultureInfo.InvariantCulture);
            _ = CommitAsync("已更新");
        }
        box.LostFocus += (_, _) => Commit();
        box.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Commit(); box.SelectAll(); } };
        AddRow(label, box);
    }

    private void AddVec3(string label, Func<Vec3Value> get, Action<Vec3Value> set, Panel? host = null)
    {
        var panel = new Grid();
        for (var i = 0; i < 3; i++) panel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var boxes = new TextBox[3];
        for (var i = 0; i < 3; i++)
        {
            var initial = get();
            boxes[i] = new TextBox { Text = Component(initial, i).ToString("0.###", CultureInfo.InvariantCulture), Margin = new Thickness(1, 0, 1, 0) };
            Grid.SetColumn(boxes[i], i);
            panel.Children.Add(boxes[i]);
        }
        void Commit(int axis)
        {
            var current = get();
            var values = new[] { current.X, current.Y, current.Z };
            if (!float.TryParse(boxes[axis].Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
            {
                boxes[axis].Text = values[axis].ToString("0.###", CultureInfo.InvariantCulture);
                return;
            }
            if (Math.Abs(value - values[axis]) < 0.00001f) return;
            values[axis] = value;
            set(new Vec3Value(values[0], values[1], values[2]));
            var updated = get();
            for (var j = 0; j < 3; j++)
                boxes[j].Text = Component(updated, j).ToString("0.###", CultureInfo.InvariantCulture);
            _ = CommitAsync("已更新");
        }
        for (var i = 0; i < 3; i++)
        {
            var axis = i;
            boxes[i].LostFocus += (_, _) => Commit(axis);
            boxes[i].KeyDown += (_, e) => { if (e.Key == Key.Enter) { Commit(axis); boxes[axis].SelectAll(); } };
        }
        AddRow(label, panel, host);
        _liveFieldUpdates.Add(() =>
        {
            var updated = get();
            for (var j = 0; j < 3; j++)
            {
                var text = Component(updated, j).ToString("0.###", CultureInfo.InvariantCulture);
                if (!string.Equals(boxes[j].Text, text, StringComparison.Ordinal)) boxes[j].Text = text;
            }
        });
    }

    private static float Component(Vec3Value v, int axis) => axis == 0 ? v.X : axis == 1 ? v.Y : v.Z;

    private void AddColor(string label, Func<ColorValue> get, Action<ColorValue> set, Action? live = null)
    {
        var box = new TextBox { Text = FormatColor(get()) };
        var swatch = new Border
        {
            Width = 24, Height = 24, Margin = new Thickness(4, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(4), BorderThickness = new Thickness(1),
            Background = new SolidColorBrush(ToMediaColor(get())), Cursor = Cursors.Hand,
            ToolTip = "打开颜色选择器"
        };
        ShaderUiTheme.UseTheme(swatch, Border.BorderBrushProperty, "ControlStrokeColorDefaultBrush", Color.FromRgb(66, 80, 100));
        var changed = false;
        var syncing = false;

        void Apply(ColorValue color)
        {
            var current = get();
            if (Math.Abs(current.R - color.R) < 0.0001f && Math.Abs(current.G - color.G) < 0.0001f &&
                Math.Abs(current.B - color.B) < 0.0001f) return;
            set(color);
            box.Text = FormatColor(get());
            swatch.Background = new SolidColorBrush(ToMediaColor(get()));
            changed = true;
            live?.Invoke();
        }

        void CommitText()
        {
            if (syncing) return;
            var text = box.Text.Trim().TrimStart('#');
            if (text.Length is not (6 or 8) || !uint.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value))
            {
                box.Text = FormatColor(get());
                return;
            }
            byte a = 255, r, g, b;
            if (text.Length == 8) a = (byte)(value >> 24);
            r = (byte)(value >> 16);
            g = (byte)(value >> 8);
            b = (byte)value;
            Apply(new ColorValue(r / 255f, g / 255f, b / 255f, a / 255f));
            if (changed)
            {
                changed = false;
                _ = CommitAsync("已更新");
            }
        }

        swatch.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            _ = new ColorPickerPopup(get(), Apply, () =>
            {
                if (!changed) return;
                changed = false;
                _ = CommitAsync("已更新");
            })
            {
                PlacementTarget = swatch,
                IsOpen = true
            };
        };
        box.LostFocus += (_, _) => CommitText();
        box.KeyDown += (_, e) => { if (e.Key == Key.Enter) { CommitText(); box.SelectAll(); } };
        var panel = new Grid();
        panel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        panel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(box, 0);
        Grid.SetColumn(swatch, 1);
        panel.Children.Add(box);
        panel.Children.Add(swatch);
        AddRow(label, panel);
    }

    private static Color ToMediaColor(ColorValue c) =>
        Color.FromArgb(ToByte(c.A), ToByte(c.R), ToByte(c.G), ToByte(c.B));

    private static string FormatColor(ColorValue c) =>
        $"#{ToByte(c.R):X2}{ToByte(c.G):X2}{ToByte(c.B):X2}";
    private static byte ToByte(float f) => (byte)Math.Clamp((int)MathF.Round(f * 255f), 0, 255);

    private void AddCheck(string label, Func<bool> get, Action<bool> set)
    {
        var box = new CheckBox { IsChecked = get(), Content = label };
        box.Click += async (_, _) =>
        {
            set(box.IsChecked == true);
            await CommitAsync("已更新");
        };
        InspectorPanel.Children.Add(box);
    }

    private void AddEnum<T>(string label, Func<T> get, Action<T> set) where T : struct, Enum
    {
        var combo = new ComboBox { ItemsSource = Enum.GetValues<T>(), SelectedItem = get() };
        combo.SelectionChanged += async (_, _) =>
        {
            if (combo.SelectedItem is T value && !value.Equals(get()))
            {
                set(value);
                await CommitAsync("已更新");
            }
        };
        AddRow(label, combo);
    }

    private void AddActionButton(string text, Action action)
    {
        var button = new Button { Content = text, HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 8, 0, 0) };
        button.Click += (_, _) => { action(); StatusText.Text = text; };
        InspectorPanel.Children.Add(button);
    }

    private void AddCurveEditor(ColorCurveConfig curve, Action livePreview)
    {
        AddHeader("颜色曲线");
        var editor = new ColorCurveEditor(curve, livePreview, () => _ = CommitAsync("已更新颜色曲线"))
        {
            Margin = new Thickness(0, 2, 0, 4)
        };
        InspectorPanel.Children.Add(editor);
    }

    private static AnimationTrigger ParseTrigger(string? value) =>
        Enum.TryParse<AnimationTrigger>(value, true, out var trigger) ? trigger : AnimationTrigger.Idle;

    private string SerializePackage() => JsonSerializer.Serialize(_package, Helix3DUtils.JsonOptions);

    private void RecordHistory()
    {
        var snapshot = SerializePackage();
        if (snapshot == _historySnapshot) return;
        _undoStack.Push(_historySnapshot);
        while (_undoStack.Count > 24)
        {
            var items = _undoStack.ToArray();
            _undoStack.Clear();
            for (var i = 23; i >= 0; i--) _undoStack.Push(items[i]);
        }
        _redoStack.Clear();
        _historySnapshot = snapshot;
    }

    private void ResetHistory()
    {
        _undoStack.Clear();
        _redoStack.Clear();
        _historySnapshot = SerializePackage();
    }

    private async Task UndoAsync()
    {
        if (_undoStack.Count == 0) { StatusText.Text = "没有可撤回的操作"; return; }
        var target = _undoStack.Pop();
        _redoStack.Push(SerializePackage());
        await RestoreHistoryAsync(target, "已撤回");
    }

    private async Task RedoAsync()
    {
        if (_redoStack.Count == 0) { StatusText.Text = "没有可重做的操作"; return; }
        var target = _redoStack.Pop();
        _undoStack.Push(SerializePackage());
        await RestoreHistoryAsync(target, "已重做");
    }

    private async Task RestoreHistoryAsync(string snapshot, string message)
    {
        try
        {
            var restored = JsonSerializer.Deserialize<Helix3DPackage>(snapshot, Helix3DUtils.JsonOptions);
            if (restored is null) return;
            _package = restored;
            EnsureShaders();
            _pickedPreviewId = null;
            _activeBoneName = null;
            _selected = (object?)restored.Scene.Models.FirstOrDefault() ?? restored.Scene.CharacterTransform;
            await _packages.SaveAsync(_package);
            if (_closed) return;
            await ReloadAsync();
            _historySnapshot = SerializePackage();
            StatusText.Text = message;
        }
        catch (Exception ex) { StatusText.Text = "历史恢复失败：" + ex.Message; }
    }

    private void CopySelectedToClipboard()
    {
        if (_selected is null or TransformValue)
        {
            StatusText.Text = "未选择可复制的项目";
            return;
        }
        var json = _selected switch
        {
            ModelInstance m => JsonSerializer.Serialize(m, Helix3DUtils.JsonOptions),
            LightConfig l => JsonSerializer.Serialize(l, Helix3DUtils.JsonOptions),
            CameraShotConfig c => JsonSerializer.Serialize(c, Helix3DUtils.JsonOptions),
            ShaderConfig s => JsonSerializer.Serialize(s, Helix3DUtils.JsonOptions),
            AnimationActionConfig a => JsonSerializer.Serialize(a, Helix3DUtils.JsonOptions),
            _ => null
        };
        if (json is null) { StatusText.Text = "未选择可复制的项目"; return; }
        _clipboard = (_selected.GetType().Name, json);
        StatusText.Text = "已复制，按 Ctrl+V 粘贴";
    }

    private async Task PasteFromClipboardAsync()
    {
        if (_clipboard is not { } clip) { StatusText.Text = "剪贴板中没有场景项目"; return; }
        try
        {
            object? created = null;
            var newId = Guid.NewGuid().ToString("N");
            switch (clip.Kind)
            {
                case nameof(ModelInstance):
                    var model = JsonSerializer.Deserialize<ModelInstance>(clip.Json, Helix3DUtils.JsonOptions);
                    if (model is not null)
                    {
                        model.Id = newId;
                        model.Name += " 副本";
                        model.Transform.Position = new Vec3Value(model.Transform.Position.X + 0.6f, model.Transform.Position.Y, model.Transform.Position.Z);
                        model.IsCharacter = false;
                        _package.Scene.Models.Add(model);
                        created = model;
                    }
                    break;
                case nameof(LightConfig):
                    var light = JsonSerializer.Deserialize<LightConfig>(clip.Json, Helix3DUtils.JsonOptions);
                    if (light is not null)
                    {
                        light.Id = newId; light.Name += " 副本";
                        light.Position = new Vec3Value(light.Position.X + 0.8f, light.Position.Y, light.Position.Z);
                        _package.Scene.Lights.Add(light); created = light;
                    }
                    break;
                case nameof(CameraShotConfig):
                    var shot = JsonSerializer.Deserialize<CameraShotConfig>(clip.Json, Helix3DUtils.JsonOptions);
                    if (shot is not null)
                    {
                        shot.Id = newId; shot.Name += " 副本";
                        shot.Position = new Vec3Value(shot.Position.X + 0.5f, shot.Position.Y, shot.Position.Z);
                        _package.Scene.CameraShots.Add(shot); created = shot;
                    }
                    break;
                case nameof(ShaderConfig):
                    var shader = JsonSerializer.Deserialize<ShaderConfig>(clip.Json, Helix3DUtils.JsonOptions);
                    if (shader is not null)
                    {
                        shader.Name += " 副本";
                        _package.Scene.Shaders.Add(shader); created = shader;
                    }
                    break;
                case nameof(AnimationActionConfig):
                    var action = JsonSerializer.Deserialize<AnimationActionConfig>(clip.Json, Helix3DUtils.JsonOptions);
                    if (action is not null)
                    {
                        action.Id = newId; action.Name += " 副本";
                        _package.Scene.Animations.Add(action); created = action;
                    }
                    break;
            }
            if (created is null) return;
            await CommitAsync("已粘贴");
            if (!_closed) { RefreshTree(created); StatusText.Text = "已粘贴"; }
        }
        catch (Exception ex) { StatusText.Text = "粘贴失败：" + ex.Message; }
    }

    private async Task CommitAsync(string message)
    {
        await _commitGate.WaitAsync();
        try
        {
            if (_closed) return;
            RecordHistory();
            await _packages.SaveAsync(_package);
            if (_closed) return;
            await ReloadAsync();
            if (!_closed) StatusText.Text = message;
        }
        catch (Exception ex)
        {
            LogError("编辑器保存并重载失败", ex);
            if (!_closed) StatusText.Text = "保存失败：" + ex.Message;
        }
        finally { _commitGate.Release(); }
    }

    private void OnGizmoModeClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string mode }) return;
        SetGizmoMode(mode);
    }

    private void SetGizmoMode(string mode)
    {
        _gizmoMode = mode;
        Scene.GizmoMode = mode;
        StatusText.Text = mode switch { "Rotate" => "旋转工具", "Scale" => "缩放工具", _ => "移动工具" };
    }

    private void SyncGizmoTarget()
    {
        if (!_initialized || _closed) return;
        var lightPage = NavTabs.SelectedItem == LightsTab;
        var cameraPage = NavTabs.SelectedItem == CamerasTab;
        Scene.PickMode = NavTabs.SelectedItem == ModelsTab ? "model"
            : lightPage ? "light"
            : cameraPage ? "camera"
            : "none";
        Scene.ShowLightMarkers = lightPage;
        Scene.ShowCameraMarkers = cameraPage;
        Scene.SelectedCameraId = cameraPage && _selected is CameraShotConfig selectedShot ? selectedShot.Id : null;
        Scene.SelectedLightId = lightPage && _selected is LightConfig selectedLight ? selectedLight.Id : null;
        if (IsKeyframeDockActive)
        {
            // The keyframe dock owns its preview; never leave a gizmo or outline bound
            // to a previously selected model while it is open.
            Scene.SetGizmoTarget(null, null);
            Scene.SetOutlineTargets(null);
            return;
        }
        if (_selected is ModelInstance model)
        {
            if (NavTabs.SelectedItem == ModelsTab && model.Visible)
            {
                Scene.GizmoMode = _gizmoMode;
                Scene.SetGizmoTarget(model.Id, _activeBoneName);
                Scene.SetOutlineTargets([model.Id]);
            }
            else
            {
                Scene.SetGizmoTarget(null, null);
                Scene.SetOutlineTargets(null);
            }
        }
        else if (_selected is TransformValue)
        {
            if (NavTabs.SelectedItem == ModelsTab && _pickedPreviewId is { } previewId && _editorPreview.ContainsKey(previewId))
            {
                Scene.GizmoMode = _gizmoMode;
                Scene.SetGizmoTarget(previewId, null);
                Scene.SetOutlineTargets([previewId]);
            }
            else
            {
                Scene.SetGizmoTarget(null, null);
                Scene.SetOutlineTargets(NavTabs.SelectedItem == ModelsTab ? _editorPreview.Keys : null);
            }
        }
        else if (_selected is LightConfig light && lightPage)
        {
            Scene.GizmoMode = _gizmoMode;
            Scene.SetGizmoTarget("light:" + light.Id, null);
            Scene.SetOutlineTargets(null);
        }
        else if (_selected is CameraShotConfig shot && cameraPage)
        {
            Scene.GizmoMode = _gizmoMode;
            Scene.SetGizmoTarget("camera:" + shot.Id, null);
            Scene.SetOutlineTargets(null);
        }
        else
        {
            Scene.SetGizmoTarget(null, null);
            Scene.SetOutlineTargets(null);
        }
    }

    private void OnGizmoDragged(string modelId, string? nodeName, int axis, float amount)
    {
        if (IsKeyframeDockActive) return;
        if (modelId.StartsWith("camera:", StringComparison.Ordinal))
        {
            if (_selected is not CameraShotConfig shot || "camera:" + shot.Id != modelId) return;
            _lastGizmoModelId = null;
            _lastGizmoPreviewId = null;
            if (_gizmoMode == "Move")
            {
                shot.Position = AddAxis(shot.Position, axis, amount);
            }
            else if (_gizmoMode == "Rotate")
            {
                var radians = amount * MathF.PI / 180f;
                var cos = MathF.Cos(radians);
                var sin = MathF.Sin(radians);
                var offset = new Vec3Value(shot.Target.X - shot.Position.X, shot.Target.Y - shot.Position.Y, shot.Target.Z - shot.Position.Z);
                var rotated = axis switch
                {
                    0 => new Vec3Value(offset.X, offset.Y * cos - offset.Z * sin, offset.Y * sin + offset.Z * cos),
                    1 => new Vec3Value(offset.X * cos + offset.Z * sin, offset.Y, -offset.X * sin + offset.Z * cos),
                    _ => new Vec3Value(offset.X * cos - offset.Y * sin, offset.X * sin + offset.Y * cos, offset.Z)
                };
                shot.Target = new Vec3Value(shot.Position.X + rotated.X, shot.Position.Y + rotated.Y, shot.Position.Z + rotated.Z);
            }
            else
            {
                shot.Fov = Math.Clamp(shot.Fov * MathF.Exp(amount), 5f, 140f);
            }
            Scene.RefreshGizmo();
            RefreshLiveFields();
            return;
        }
        if (modelId.StartsWith("light:", StringComparison.Ordinal))
        {
            if (_selected is not LightConfig light || "light:" + light.Id != modelId) return;
            _lastGizmoModelId = null;
            _lastGizmoPreviewId = null;
            if (_gizmoMode == "Move")
            {
                light.Position = AddAxis(light.Position, axis, amount);
            }
            else if (_gizmoMode == "Rotate")
            {
                var radians = amount * MathF.PI / 180f;
                var cos = MathF.Cos(radians);
                var sin = MathF.Sin(radians);
                var d = light.Direction;
                light.Direction = axis switch
                {
                    0 => new Vec3Value(d.X, d.Y * cos - d.Z * sin, d.Y * sin + d.Z * cos),
                    1 => new Vec3Value(d.X * cos + d.Z * sin, d.Y, -d.X * sin + d.Z * cos),
                    _ => new Vec3Value(d.X * cos - d.Y * sin, d.X * sin + d.Y * cos, d.Z)
                };
            }
            else
            {
                light.Range = Math.Clamp(light.Range * MathF.Exp(amount), 0.2f, 500f);
            }
            Scene.Renderer.HoldStaticKeyframePreview("light:" + light.Id);
            Scene.Renderer.RefreshLight(light.Id);
            Scene.RefreshGizmo();
            RefreshLiveFields();
            return;
        }
        if (_pickedPreviewId is { } previewId && previewId == modelId && _editorPreview.ContainsKey(previewId)
            && _selected is TransformValue preview)
        {
            _lastGizmoModelId = null;
            _lastGizmoPreviewId = previewId;
            if (_gizmoMode == "Move") preview.Position = AddAxis(preview.Position, axis, amount);
            else if (_gizmoMode == "Rotate") preview.Rotation = RotateWorldAxis(preview.Rotation, axis, amount);
            else
            {
                var current = AxisValue(preview.Scale, axis);
                var next = Math.Clamp(current * MathF.Exp(amount), 0.05f, 8f);
                preview.Scale = AddAxis(preview.Scale, axis, next - current);
            }
            // The override is relative to the global BP transform and the preview base.
            // Send the composed transform to the renderer, otherwise a move snaps scale back to 1.
            ApplyCharacterTransformToPreviews();
            if (_editorPreview.TryGetValue(previewId, out var effective))
                Scene.Renderer.UpdateRuntimeCharacterTransform(previewId, effective.Transform);
            Scene.RefreshGizmo();
            RefreshLiveFields();
            return;
        }
        if (_selected is not ModelInstance model || model.Id != modelId) return;
        _lastGizmoModelId = model.Id;
        _lastGizmoPreviewId = null;
        PrepareModelManualEdit(model);
        if (!string.IsNullOrWhiteSpace(nodeName))
        {
            if (!model.Nodes.TryGetValue(nodeName, out var authored)) authored = new TransformValue();
            if (_gizmoMode == "Move")
                authored.Position = AddAxis(authored.Position, axis, amount);
            else if (_gizmoMode == "Rotate")
                authored.Rotation = AddAxis(authored.Rotation, axis, amount);
            else
            {
                var current = AxisValue(authored.Scale, axis);
                authored.Scale = AddAxis(authored.Scale, axis, Math.Clamp(current * MathF.Exp(amount), 0.05f, 20f) - current);
            }
            model.Nodes[nodeName] = authored;
            ApplyModelTransformLive(model.Id);
            RefreshLiveFields();
            return;
        }
        if (_gizmoMode == "Move") model.Transform.Position = AddAxis(model.Transform.Position, axis, amount);
        else if (_gizmoMode == "Rotate")
        {
            model.Transform.Rotation = RotateWorldAxis(model.Transform.Rotation, axis, amount);
        }
        else
        {
            var current = AxisValue(model.Transform.Scale, axis);
            var next = Math.Clamp(current * MathF.Exp(amount), 0.02f, 20f);
            model.Transform.Scale = AddAxis(model.Transform.Scale, axis, next - current);
        }
        ApplyModelTransformLive(model.Id);
        RefreshLiveFields();
    }

    private void ApplyModelTransformLive(string modelId)
    {
        Scene.Renderer.HoldStaticKeyframePreview("model:" + modelId);
        Scene.Renderer.ApplyModelTransform(modelId);
        Scene.RefreshGizmo();
    }

    /// <summary>开始手动编辑模型前，把当前预览显示的关键帧变换交接给基础变换，避免首帧跳变。</summary>
    private void PrepareModelManualEdit(ModelInstance model)
    {
        var target = "model:" + model.Id;
        if (Scene.Renderer.IsStaticKeyframeHeld(target)) return;
        var displayed = Scene.Renderer.GetDisplayedModelTransform(model.Id);
        if (displayed is not null) model.Transform = displayed;
        Scene.Renderer.HoldStaticKeyframePreview(target);
    }

    private void RefreshLiveFields()
    {
        foreach (var update in _liveFieldUpdates) update();
    }

    private static Vec3Value AddAxis(Vec3Value value, int axis, float amount) => axis switch
    {
        0 => new Vec3Value(value.X + amount, value.Y, value.Z),
        1 => new Vec3Value(value.X, value.Y + amount, value.Z),
        _ => new Vec3Value(value.X, value.Y, value.Z + amount)
    };
    private static float AxisValue(Vec3Value value, int axis) => axis switch { 0 => value.X, 1 => value.Y, _ => value.Z };

    private static Vec3Value RotateWorldAxis(Vec3Value rotation, int axis, float degrees)
    {
        var worldAxis = axis == 0 ? System.Numerics.Vector3.UnitX
            : axis == 1 ? System.Numerics.Vector3.UnitY
            : System.Numerics.Vector3.UnitZ;
        return TransformValue.RotateWorld(rotation, worldAxis, degrees);
    }

    private void OnGizmoDragCompleted()
    {
        if (IsKeyframeDockActive) return;
        // Run after the pointer handler returns. Reloading the renderer while a
        // handle still owns mouse capture can re-enter WPF input and stall the UI.
        _ = CommitGizmoAsync(_lastGizmoModelId, _lastGizmoPreviewId);
    }

    private async Task CommitGizmoAsync(string? modelId, string? previewId)
    {
        await Task.Delay(80);
        if (_closed) return;
        try
        {
            // Use the object that was actually dragged, not whatever happens to be
            // selected after the 80 ms delay: changing pages or selection during that
            // window used to commit the old drag onto the newly selected model.
            if (modelId is not null)
                Scene.Renderer.ApplyModelTransform(modelId);
            RecordHistory();
            await _packages.SaveAsync(_package);
            if (_closed) return;
            if (previewId is { } draggedPreview && _editorPreview.ContainsKey(draggedPreview))
            {
                ApplyCharacterTransformToPreviews();
                var preview = _editorPreview[draggedPreview];
                await Scene.Renderer.SetRuntimeCharacterAsync(draggedPreview, preview.AssetId, preview.Transform, true);
                if (_closed) return;
            }
            Scene.RefreshGizmo();
            BuildInspector();
            StatusText.Text = "已更新变换";
        }
        catch (Exception ex)
        {
            LogError("编辑器更新变换保存失败", ex);
            StatusText.Text = "保存失败：" + ex.Message;
        }
    }

    private void ShowError(string title, Exception ex)
    {
        LogError($"编辑器操作失败：{title}", ex);
        MessageBox.Show(this, ex.Message, title, MessageBoxButton.OK, MessageBoxImage.Error);
    }

    private void OnNewPackage(object sender, RoutedEventArgs e)
    {
        _ = CreateAndOpenAsync();
    }

    private async Task CreateAndOpenAsync()
    {
        try
        {
            OpenPackage(await _packages.CreateAsync("新3D包 " + DateTime.Now.ToString("MM-dd HH:mm")));
            if (_closed) return;
            await ReloadAsync();
            ResetHistory();
        }
        catch (Exception ex) { ShowError("新建失败", ex); }
    }

    private void OnOpenPackage(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "Helix3D 包 (*.bp3d)|*.bp3d" };
        if (dialog.ShowDialog(this) != true) return;
        _ = OpenFileAsync(dialog.FileName);
    }

    private async Task OpenFileAsync(string path)
    {
        try
        {
            var package = await _packages.ImportAsync(path);
            if (_closed) return;
            OpenPackage(package);
            await ReloadAsync();
            ResetHistory();
        }
        catch (Exception ex) { ShowError("打开失败", ex); }
    }

    private void OpenPackage(Helix3DPackage package)
    {
        if (!ReferenceEquals(_package, package))
        {
            DisposeDockViews();
            Scene.Renderer.ClearStaticKeyframeHold();
        }
        _package = package;
        EnsureShaders();
        _selected = (object?)package.Scene.Models.FirstOrDefault() ?? package.Scene.CharacterTransform;
        Scene.GraphicsSettings = package.Scene.GraphicsOverride ?? _settings.Settings.Graphics;
        RefreshTree();
        BuildInspector();
        Title = "Helix3D 编辑器 · " + package.Name;
        StatusText.Text = "已打开 " + package.Name;
    }

    private async void OnSavePackage(object sender, RoutedEventArgs e) => await CommitAsync("已保存");

    private void OpenKeyframeEditor(string? target)
    {
        OpenKeyframeEditor(target, null);
    }

    private void OpenKeyframeEditor(string? target, string? clipId)
    {
        if (string.IsNullOrEmpty(target))
        {
            SyncBottomEditor();
            return;
        }
        // Drop any capture owned by the main viewport before the docked panel takes focus.
        var wasActive = IsKeyframeDockActive;
        var samePackage = _keyframeView is not null && ReferenceEquals(_keyframeViewPackage, _package);
        var sameTarget = samePackage
            && string.Equals(_keyframeTarget, target, StringComparison.Ordinal)
            && string.Equals(_keyframeClipId, clipId, StringComparison.Ordinal);
        if (!sameTarget) Scene.ResetInteraction();
        if (!samePackage)
        {
            _keyframeView?.Shutdown();
            _keyframeView = new KeyframeEditorView(_packages, _assets, _settings, _package,
                Scene, async () => await CommitAsync("关键帧已保存"), target, clipId);
            _keyframeViewPackage = _package;
            _keyframeView.CloseRequested += (_, _) =>
            {
                HideBottomEditor("选择模型、光源或相机以编辑关键帧");
            };
            KeyframeHost.Content = _keyframeView;
        }
        else if (!sameTarget)
        {
            _keyframeView!.SelectTarget(target, clipId);
        }
        _keyframeTarget = target;
        _keyframeClipId = clipId;
        AttachKeyframeParams();
        ShaderGraphHost.Visibility = Visibility.Collapsed;
        KeyframeHost.Visibility = Visibility.Visible;
        DockPlaceholder.Visibility = Visibility.Collapsed;
        if (!wasActive || !sameTarget) _keyframeView?.Activate();
        StatusText.Text = "已打开关键帧编辑器（底部面板）";
    }

    private async void OnExportPackage(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.SaveFileDialog { Filter = "Helix3D 包 (*.bp3d)|*.bp3d", FileName = _package.Name + ".bp3d" };
        if (dialog.ShowDialog(this) != true) return;
        try { await _packages.SaveAsync(_package); await _packages.ExportAsync(_package, dialog.FileName); StatusText.Text = "已导出 " + Path.GetFileName(dialog.FileName); }
        catch (Exception ex) { ShowError("导出失败", ex); }
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();

    private async void OnImportAsset(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "支持的资产|*.glb;*.gltf;*.obj;*.fbx;*.stl;*.ply;*.dae;*.3ds;*.png;*.jpg;*.jpeg;*.bmp;*.webp;*.tga;*.glsl;*.hlsl;*.wgsl;*.frag;*.vert;*.fx;*.shader|所有文件|*.*"
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            var ext = Path.GetExtension(dialog.FileName).ToLowerInvariant();
            AssetKind kind;
            if (ext is ".glb" or ".gltf" or ".obj" or ".fbx" or ".stl" or ".ply" or ".dae" or ".3ds") kind = AssetKind.Model;
            else if (ext is ".glsl" or ".hlsl" or ".wgsl" or ".frag" or ".vert" or ".shader" or ".fx") kind = AssetKind.Shader;
            else kind = AssetKind.Texture;
            var entry = await _assets.ImportAsync(dialog.FileName, kind);
            EnsureShaders();
            if (kind == AssetKind.Model)
            {
                var model = new ModelInstance { Name = entry.Name, AssetId = entry.Id, IsCharacter = false, AutoFit = true,
                    Transform = new TransformValue { Position = new Vec3Value(0, 0, 0), Scale = new Vec3Value(1, 1, 1) } };
                _package.Scene.Models.Add(model);
                await CommitAsync("已导入模型");
                RefreshTree(model);
                BuildInspector();
                _placementModelId = model.Id;
                StatusText.Text = "在场景中点击放置模型";
            }
            else if (kind == AssetKind.Shader)
            {
                var shader = _selected as ShaderConfig ?? _package.Scene.Shaders.FirstOrDefault(s => s.Enabled) ?? _package.Scene.Shaders[0];
                shader.AssetId = entry.Id;
                shader.FileName = Path.GetFileName(dialog.FileName);
                shader.Source = await File.ReadAllTextAsync(dialog.FileName);
                if (!_package.Scene.Shaders.Contains(shader)) _package.Scene.Shaders.Add(shader);
                await CommitAsync("已导入着色器");
                RefreshTree(shader);
            }
            else
            {
                var shader = _selected as ShaderConfig ?? _package.Scene.Shaders[0];
                shader.TextureAssetId = entry.Id;
                await CommitAsync("已导入贴图");
                RefreshTree(shader);
            }
            StatusText.Text = "已导入 " + entry.Name;
        }
        catch (Exception ex) { ShowError("导入失败", ex); }
    }

    private async void OnAddLight(object sender, RoutedEventArgs e)
    {
        try
        {
            var light = new LightConfig { Name = "新光源" };
            _package.Scene.Lights.Add(light);
            await CommitAsync("已添加光源");
            if (_closed) return;
            RefreshTree(light);
        }
        catch (Exception ex) { StatusText.Text = "添加光源失败：" + ex.Message; }
    }

    private async void OnAddCamera(object sender, RoutedEventArgs e)
    {
        try
        {
            var shot = new CameraShotConfig { Name = "新镜头" };
            _package.Scene.CameraShots.Add(shot);
            await CommitAsync("已添加相机");
            if (_closed) return;
            RefreshTree(shot);
        }
        catch (Exception ex) { StatusText.Text = "添加相机失败：" + ex.Message; }
    }

    private async void OnAddAnimation(object sender, RoutedEventArgs e)
    {
        try
        {
            var targetModel = _package.Scene.Models.FirstOrDefault(m => m.Id == _actionModelId);
            if (targetModel is null)
            {
                StatusText.Text = "请先在模型页选中一个模型";
                return;
            }
            var action = new AnimationActionConfig
            {
                Name = "新动作", TargetId = targetModel.Id, Trigger = AnimationTrigger.SelectionStart, Loop = false
            };
            _package.Scene.Animations.Add(action);
            await CommitAsync("已添加动作");
            if (_closed) return;
            RefreshTree(action);
        }
        catch (Exception ex) { StatusText.Text = "添加动作失败：" + ex.Message; }
    }

    private async void OnAddShader(object sender, RoutedEventArgs e)
    {
        try
        {
            EnsureShaders();
            var shader = new ShaderConfig { Name = "着色器 " + (_package.Scene.Shaders.Count + 1) };
            _package.Scene.Shaders.Add(shader);
            await CommitAsync("已添加着色器");
            if (_closed) return;
            RefreshTree(shader);
            StatusText.Text = "已添加着色器";
        }
        catch (Exception ex) { StatusText.Text = "添加着色器失败：" + ex.Message; }
    }

    private async void OnDeleteSelected(object sender, RoutedEventArgs e) => await DeleteCurrentAsync();

    private async Task DeleteCurrentAsync()
    {
        try
        {
            var removed = _selected switch
            {
                SceneGroup group => RemoveGroup(group),
                ModelInstance model => _package.Scene.Models.Remove(model),
                LightConfig light => _package.Scene.Lights.Remove(light),
                CameraShotConfig shot => _package.Scene.CameraShots.Remove(shot),
                AnimationActionConfig action => _package.Scene.Animations.Remove(action),
                ShaderConfig renderer when _package.Scene.Renderers.Contains(renderer) && _package.Scene.Renderers.Count > 1
                    => RemoveRenderer(renderer),
                ShaderConfig shader when _package.Scene.Shaders.Count > 1 => _package.Scene.Shaders.Remove(shader),
                _ => false
            };
            if (!removed) { StatusText.Text = "该项不可删除"; return; }
            _selected = null;
            EnsureShaders();
            await CommitAsync("已删除");
            if (_closed) return;
            RefreshTree();
            StatusText.Text = "已删除";
        }
        catch (Exception ex) { StatusText.Text = "删除失败：" + ex.Message; }
    }

    private bool RemoveRenderer(ShaderConfig renderer)
    {
        if (!_package.Scene.Renderers.Remove(renderer)) return false;
        if (_package.Scene.ActiveRendererId == renderer.Id)
            _package.Scene.ActiveRendererId = _package.Scene.Renderers.FirstOrDefault()?.Id ?? "";
        return true;
    }

    private async void OnAddRenderer(object sender, RoutedEventArgs e)
    {
        try
        {
            var scene = _package.Scene;
            var renderer = new ShaderConfig
            {
                Name = "渲染器 " + (scene.Renderers.Count + 1),
                Nodes =
                [
                    new ShaderNode
                    {
                        Type = ShaderNodeType.Output, X = 550, Y = 120,
                        InputValues = new(StringComparer.Ordinal)
                        {
                            ["Exposure"] = 0f, ["Contrast"] = 1f, ["Saturation"] = 1f, ["Temperature"] = 0f,
                            ["Tint"] = 0f, ["Vignette"] = 0f, ["Grain"] = 0f, ["Pixelate"] = 0f,
                            ["Invert"] = 0f, ["Scanline"] = 0f, ["Sepia"] = 0f, ["Gamma"] = 1f
                        }
                    }
                ]
            };
            scene.Renderers.Add(renderer);
            scene.ActiveRendererId = renderer.Id;
            await CommitAsync("已新建渲染器");
            if (_closed) return;
            RefreshTree(renderer);
            StatusText.Text = "已新建渲染器";
        }
        catch (Exception ex) { StatusText.Text = "新建渲染器失败：" + ex.Message; }
    }

    private void OnEditSelectedRendererGraph(object sender, RoutedEventArgs e)
    {
        if (_selected is ShaderConfig renderer && _package.Scene.Renderers.Contains(renderer))
            OpenShaderGraph(renderer);
        else
            StatusText.Text = "请先选择一个渲染器";
    }

    private void OnResetCamera(object sender, RoutedEventArgs e) => Scene.Renderer.ResetCamera();
    private void OnViewFront(object sender, RoutedEventArgs e) => Scene.Renderer.SetEditorView(1);
    private void OnViewSide(object sender, RoutedEventArgs e) => Scene.Renderer.SetEditorView(3);
    private void OnViewTop(object sender, RoutedEventArgs e) => Scene.Renderer.SetEditorView(7);
    private void OnViewPerspective(object sender, RoutedEventArgs e) => Scene.Renderer.SetEditorView(0);
    private void OnPreviewIdle(object sender, RoutedEventArgs e) => Scene.Renderer.Trigger(AnimationTrigger.Idle);
    private void OnPreviewEntrance(object sender, RoutedEventArgs e) => Scene.Renderer.Trigger(AnimationTrigger.Entrance);
    private void OnPreviewSelectionStart(object sender, RoutedEventArgs e) => Scene.Renderer.Trigger(AnimationTrigger.SelectionStart);
    private void OnPreviewSelectionLock(object sender, RoutedEventArgs e) => Scene.Renderer.Trigger(AnimationTrigger.SelectionLock);
    private void OnPreviewBpEnd(object sender, RoutedEventArgs e) => Scene.Renderer.Trigger(AnimationTrigger.BpEnd);

    private void BuildActionBar()
    {
        if (ActionBar is null) return;
        StopActionPreview();
        ActionBar.Children.Clear();
        if (_package?.Scene is null || NavTabs.SelectedItem is null) return;
        if (NavTabs.SelectedItem == ModelsTab)
        {
            var modelId = (_selected as ModelInstance)?.Id ?? _pickedPreviewId;
            var actions = _package.Scene.Animations
                .Where(a => a.Enabled && (string.IsNullOrEmpty(a.TargetId) || (modelId is not null && string.Equals(a.TargetId, modelId, StringComparison.OrdinalIgnoreCase))))
                .ToList();
            foreach (var action in actions)
            {
                var item = action;
                AddActionBarButton(item.Name, () =>
                {
                    Scene.Renderer.SetAction(item, true);
                    StatusText.Text = "正在预览动作：" + item.Name;
                });
            }
            if (actions.Count > 0)
                AddActionBarButton("停止", () =>
                {
                    Scene.Renderer.SetAction(null);
                    StatusText.Text = "已停止动作预览";
                });
            return;
        }
        var kind = NavTabs.SelectedItem == LightsTab ? "light:" : NavTabs.SelectedItem == CamerasTab ? "camera:" : null;
        if (kind is null) return;
        var selectedId = kind == "light:"
            ? (_selected as LightConfig)?.Id
            : (_selected as CameraShotConfig)?.Id;
        var clips = _package.Scene.Keyframes
            .Where(k => k.Enabled && k.Tracks.Count > 0
                && k.Target.StartsWith(kind, StringComparison.OrdinalIgnoreCase)
                && (selectedId is null || string.Equals(k.Target, kind + selectedId, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        foreach (var clip in clips)
        {
            var item = clip;
            AddActionBarButton("预览 " + Display(item.Name, "关键帧动画"), () => StartActionPreview(item));
        }
        if (clips.Count > 0)
            AddActionBarButton("停止", StopActionPreview);
        if (NavTabs.SelectedItem == CamerasTab)
            AddActionBarButton("相机归位", () => Scene.Renderer.ResetCamera());
    }

    private void AddActionBarButton(string text, Action clicked)
    {
        var button = new Button { Content = text, Margin = new Thickness(0, 0, 4, 4) };
        button.Click += (_, _) => clicked();
        ActionBar.Children.Add(button);
    }

    private void StartActionPreview(KeyframeClip clip)
    {
        StopActionPreview();
        if (clip.Target.IndexOf(':') < 0) return;
        _actionPreviewTarget = clip.Target;
        _actionPreviewDuration = MathF.Max(0.01f, clip.Duration);
        _actionPreviewLoop = clip.Loop;
        _actionPreviewTime = 0f;
        Scene.Renderer.PreviewKeyframeClip(_actionPreviewTarget, 0f);
        Scene.RefreshGizmo();
        RefreshLiveFields();
        _actionPreviewTimer.Start();
        StatusText.Text = "正在预览动画：" + Display(clip.Name, "关键帧动画");
    }

    private void StopActionPreview()
    {
        _actionPreviewTimer.Stop();
        _actionPreviewTarget = "";
    }

    private void OnActionPreviewTick(object? sender, EventArgs e)
    {
        if (_closed || string.IsNullOrEmpty(_actionPreviewTarget)) { StopActionPreview(); return; }
        _actionPreviewTime += 0.033f;
        if (_actionPreviewTime > _actionPreviewDuration)
        {
            if (_actionPreviewLoop) _actionPreviewTime %= _actionPreviewDuration;
            else _actionPreviewTime = _actionPreviewDuration;
        }
        Scene.Renderer.PreviewKeyframeClip(_actionPreviewTarget, _actionPreviewTime);
        Scene.RefreshGizmo();
        RefreshLiveFields();
        if (!_actionPreviewLoop && _actionPreviewTime >= _actionPreviewDuration) StopActionPreview();
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        var ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        if (ctrl && e.Key == Key.S)
        {
            e.Handled = true;
            _ = CommitAsync("已保存");
            return;
        }
        if (e.OriginalSource is TextBox or ComboBox) return;
        if (ctrl)
        {
            switch (e.Key)
            {
                case Key.Z:
                    if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) _ = RedoAsync(); else _ = UndoAsync();
                    e.Handled = true; return;
                case Key.Y: _ = RedoAsync(); e.Handled = true; return;
                case Key.C: CopySelectedToClipboard(); e.Handled = true; return;
                case Key.X:
                    if (_selected is not TransformValue)
                    {
                        CopySelectedToClipboard();
                        if (_clipboard is not null) _ = DeleteCurrentAsync();
                    }
                    e.Handled = true; return;
                case Key.V: _ = PasteFromClipboardAsync(); e.Handled = true; return;
                case Key.A: SelectAllInActiveList(); e.Handled = true; return;
            }
        }
        switch (e.Key)
        {
            case Key.G: SetGizmoMode("Move"); e.Handled = true; break;
            case Key.R: SetGizmoMode("Rotate"); e.Handled = true; break;
            case Key.S: SetGizmoMode("Scale"); e.Handled = true; break;
            case Key.Home: Scene.Renderer.ResetCamera(); e.Handled = true; break;
            case Key.D1 or Key.NumPad1: Scene.Renderer.SetEditorView(1); e.Handled = true; break;
            case Key.D3 or Key.NumPad3: Scene.Renderer.SetEditorView(3); e.Handled = true; break;
            case Key.D7 or Key.NumPad7: Scene.Renderer.SetEditorView(7); e.Handled = true; break;
            case Key.D5 or Key.NumPad5: Scene.Renderer.SetEditorView(0); e.Handled = true; break;
            case Key.Delete: _ = DeleteCurrentAsync(); e.Handled = true; break;
            case Key.Escape: ClearSelection(); e.Handled = true; break;
        }
    }
}
