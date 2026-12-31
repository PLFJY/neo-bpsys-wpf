using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media.Media3D;
using neo_bpsys_wpf.Core.Enums;
using neo_bpsys_wpf.Core.Abstractions.Services;
using neo_bpsys_wpf.Core.Models.Scene3D;
using neo_bpsys_wpf.Services.Scene3D;

namespace neo_bpsys_wpf.ViewModels.Pages;

/// <summary>
/// 3D 场景工作台视图模型。
/// <para>相机控制统一走共享服务 <see cref="Scene3DCameraService"/>：
/// 工作台编辑 / WASD / 鼠标运镜 → 服务广播 → 工作台预览与前台输出窗口同步。</para>
/// <para>保留原有公共接口（场景预设、角色选择 / 变换、运镜时间轴、出场动画），
/// 确保 <c>Scene3DPage.xaml</c> 与 <c>Scene3DPage.xaml.cs</c> 的绑定与事件订阅不被破坏。</para>
/// </summary>
public partial class Scene3DPageViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly Scene3DCameraService? _camera;
    private readonly Scene3DContentService? _sceneContent;
    private readonly ISettingsHostService? _settings;
    private readonly CharacterModelCatalog? _catalog;
    private readonly Scene3DCharacterService? _characters;
    private readonly Scene3DLightingService? _lighting;
    private readonly Scene3DRenderSettingsService? _renderSettings;
    private readonly Scene3DSkyService? _sky;
    private readonly Scene3DGuideCameraService? _guide;
    private readonly Scene3DWebStateService? _webState;
    private bool _disposed;
    private bool _isDragging;

    // 角色模型状态
    private string _objFilePath = "";
    private CharacterSlotViewModel? _selectedSlot;

    // 相机坐标显示
    private string _cameraPositionText = "(0, 0, 0)";
    private string _cameraFovText = "60°";
    private string _cameraModeText = "";

    // 自由机位数值编辑与播放控制
    private string _cameraPosX = "0", _cameraPosY = "0", _cameraPosZ = "0";
    private string _cameraLookX = "0", _cameraLookY = "0", _cameraLookZ = "1";
    private string _cameraFieldOfView = "60";
    private double _movementSpeed = 5;
    private double _playbackSpeed = 1;
    private bool _isLooping = true;
    private bool _cameraEditDirty;
    private bool _suppressCameraEditTracking;
    private bool _hasCameraEditError;
    private bool _isRebuildingKeyframes;

    // 关键帧编辑
    private CameraKeyframe? _selectedKeyframe;
    // 关键帧编辑缓冲（Point3D/Vector3D 是 struct，子属性双向绑定不回写源，故用字符串缓冲）
    private string _editLabel = "";
    private string _editTimeMs = "0";
    private string _editPosX = "0", _editPosY = "0", _editPosZ = "0";
    private string _editLookX = "0", _editLookY = "0", _editLookZ = "1";
    private string _editFov = "";
    private EasingType _editEasing = EasingType.Linear;

    // 路径持久化
    private string _pathName = ModelText("Scene3DNewPathName");
    private string? _selectedSavedPath;

    // 输出窗口

    // 灯光设置
    private double _lightAmbient = 1;
    private double _lightKey = 1;
    private double _lightFill = 1;
    private double _lightRim = 1;
    private double _lightSpot = 1;
    private double _lightWarmth;

    // 多机位镜头
    private CameraShot? _selectedCameraShot;
    private CameraShotEffect? _selectedShotEffect;
    private CameraShotKeyframe? _selectedShotKeyframe;
    private string _shotName = ModelText("Scene3DNewShotName");

    /// <summary>设计时无参构造函数（不连接服务，避免设计器崩溃）。</summary>
    public Scene3DPageViewModel()
    {
        ScenePresets = [];
        AvailableCharacters = [];
        Keyframes = [];
        SavedPaths = [];
        EasingOptions = Enum.GetValues<EasingType>().ToList();
        BuildScenePresets();
    }

    /// <summary>运行时构造函数（DI 注入）。</summary>
    public Scene3DPageViewModel(
        Scene3DCameraService camera,
        Scene3DContentService sceneContent,
        ISettingsHostService settings,
        CharacterModelCatalog catalog,
        Scene3DCharacterService characters,
        Scene3DLightingService lighting,
        Scene3DRenderSettingsService renderSettings,
        Scene3DSkyService sky,
        Scene3DGuideCameraService guide,
        Scene3DCharacterDownloadService modelDownloader,
        Scene3DWebStateService webState)
        : this()
    {
        _camera = camera;
        _sceneContent = sceneContent;
        _settings = settings;
        _catalog = catalog;
        settings.LanguageSettingChanged += OnSceneLanguageChanged;
        sceneContent.SceneChanged += OnSceneSelectionChanged;
        sceneContent.ConfigurationReloaded += OnSceneSelectionChanged;
        sceneContent.ConfigurationStatusChanged += OnConfigurationStatusChanged;
        _modelDownloader = modelDownloader;
        _characters = characters;
        _lighting = lighting;
        _renderSettings = renderSettings;
        renderSettings.Changed += OnRenderingSettingsChanged;
        renderSettings.PresetsChanged += OnEnvironmentPresetsChanged;
        RefreshEnvironmentPresets();
        RefreshLightList();
        _sky = sky;
        _guide = guide;
        _webState = webState;
        InitializeShotPreview();
        webState.DraftChanged += OnDraftChanged;
        webState.NativeLightInfoChanged += OnNativeLightInfoChanged;
        webState.RendererStatusChanged += OnRendererStatusChanged;
        RefreshNativeLightList();
        webState.CameraDraftEdited += OnCameraDraftEdited;
        _playbackSpeed = camera.CurrentSpeed;
        _isLooping = camera.Timeline.Loop;

        var lightingSettings = lighting.Settings;
        _lightAmbient = lightingSettings.Ambient;
        _lightKey = lightingSettings.Key;
        _lightFill = lightingSettings.Fill;
        _lightRim = lightingSettings.Rim;
        _lightSpot = lightingSettings.Spot;
        _lightWarmth = lightingSettings.Warmth;

        if (_sky != null) _sky.Changed += OnSkyChanged;

        foreach (var c in catalog.All) AvailableCharacters.Add(c);
        foreach (var state in characters.Slots) CharacterSlots.Add(new CharacterSlotViewModel(characters, state));

        SelectedSlot = CharacterSlots.FirstOrDefault();

        RebuildKeyframes();
        RefreshSavedPaths();
        RefreshCameraShots();

        _camera.CameraStateChanged += OnCameraStateChanged;
        _camera.TimelineChanged += OnTimelineChanged;
        _camera.PlaybackStateChanged += OnPlaybackStateChanged;
        _camera.ShotsChanged += OnCameraShotsChanged;
        _camera.DirectorPlanChanged += OnDirectorBindingsChanged;
        RefreshDirectorBindings();
        _camera.ShotsStorageErrorChanged += OnShotsStorageErrorChanged;
        _characters.SlotModelChanged += OnSlotModelChanged;
        _characters.SlotProjectionStatusChanged += OnSlotModelChanged;
        _characters.SlotTransformsChanged += OnSlotTransformsChanged;
        _characters.CalibrationStateChanged += OnCalibrationStateChanged;

        var s = _camera.GetCurrentState();
        UpdateCameraText(s);
    }

    /// <summary>共享 3D 相机状态总线（code-behind 直接订阅以更新预览相机 / 鼠标运镜写回）。</summary>
    public Scene3DCameraService? Camera => _camera;

    /// <summary>共享场景内容服务（供 View 导入模型与订阅场景变更）。</summary>
    public Scene3DContentService? SceneContent => _sceneContent;

    /// <summary>共享角色阵容服务（供 View 渲染 5 个槽位并同步输出窗口）。</summary>
    public Scene3DCharacterService? CharacterService => _characters;

    /// <summary>对局引导运镜服务（选角 / 等待时自动运镜的开关与播放时机设置）。</summary>
    public Scene3DGuideCameraService? GuideCamera => _guide;

    /// <summary>是否启用 3D；默认地面和相机不依赖任何角色资源。</summary>
    public bool IsScene3DEnabled
    {
        get => _settings?.Settings.IsScene3DEnabled ?? true;
        set
        {
            if (_settings == null || IsScene3DEnabled == value) return;
            _settings.Settings.IsScene3DEnabled = value;
            if (value) _characters?.RefreshFromBp();
            _guide?.RefreshFeatureState();
            _ = SaveFeatureSettingAsync();
            RefreshScene3DSetupState();
        }
    }

    private async Task SaveFeatureSettingAsync()
    {
        try { await _settings!.SaveConfigAsync(); }
        catch (Exception ex)
        {
            _modelDownloadStatus = string.Format(ModelText("Scene3DSettingsError"), ex.Message);
            OnPropertyChanged(nameof(ModelDownloadStatus));
        }
    }

    /// <summary>整个模块只由功能开关门控。</summary>
    public bool IsScene3DReady => IsScene3DEnabled;
    /// <summary>当前场景名称。</summary>
    public string CurrentSceneName => _sceneContent?.SceneName ?? ModelText("Scene3DDefaultScene");
    /// <summary>持久化场景恢复失败时显示的错误。</summary>
    public string SceneRestoreError => (_sceneContent?.ConfigurationError ?? _sceneContent?.RestoreError) is { } error
        ? string.Format(ModelText("Scene3DSceneRestoreError"), error) : "";

    private void OnSceneLanguageChanged(object? sender, neo_bpsys_wpf.Core.Events.LanguageChangedEventArgs e)
    {
        _ = _catalog?.All;
        OnPropertyChanged(nameof(CurrentSceneName));
        OnPropertyChanged(nameof(SceneRestoreError));
        OnPropertyChanged(nameof(WorkbenchModeLabel));
        OnPropertyChanged(nameof(ShotMotionOptions));
        OnPropertyChanged(nameof(LocalizedGameActionOptions)); OnPropertyChanged(nameof(LocalizedEasingOptions)); OnPropertyChanged(nameof(ShotTargetOptions));
        OnPropertyChanged(nameof(EnterButtonLabel)); OnPropertyChanged(nameof(CharacterAnimationModeHint));
        OnPropertyChanged(nameof(ShotPreviewPlayLabel)); OnPropertyChanged(nameof(ShotPreviewTimeLabel)); OnPropertyChanged(nameof(ShotPlaybackStatus));
        OnPropertyChanged(nameof(DirectorTransitionOptions)); OnPropertyChanged(nameof(DirectorEndOptions)); OnPropertyChanged(nameof(DirectorRecoveryOptions));
        OnPropertyChanged(nameof(ShotSaveActionLabel));
        if (_camera != null) UpdateCameraText(_camera.GetCurrentState());
        RefreshModelDownloadState();
    }

    private void OnConfigurationStatusChanged(object? sender, EventArgs e) => OnPropertyChanged(nameof(SceneRestoreError));
    private void OnSceneSelectionChanged(object? sender, EventArgs e)
    {
        OnPropertyChanged(nameof(NumericEditScope));
        if (_lighting is { } lighting)
        {
            var settings = lighting.Settings;
            _lightAmbient = settings.Ambient; _lightKey = settings.Key; _lightFill = settings.Fill;
            _lightRim = settings.Rim; _lightSpot = settings.Spot; _lightWarmth = settings.Warmth;
            OnPropertyChanged(nameof(LightAmbient)); OnPropertyChanged(nameof(LightKey)); OnPropertyChanged(nameof(LightFill));
            OnPropertyChanged(nameof(LightRim)); OnPropertyChanged(nameof(LightSpot)); OnPropertyChanged(nameof(LightWarmth));
        }
        RefreshCameraShots();
        RefreshInitialCameraProperties();
        RefreshDirectorBindings();
        OnPropertyChanged(nameof(CurrentSceneName));
        OnPropertyChanged(nameof(SceneRestoreError));
    }

    private void ReloadCharacterModels()
    {
        AvailableCharacters.Clear();
        if (_catalog != null)
            foreach (var character in _catalog.All) AvailableCharacters.Add(character);
        _characters?.ReloadCatalogModels();
        OnPropertyChanged(nameof(ModelCountText));
    }

    private void RefreshScene3DSetupState()
    {
        OnPropertyChanged(nameof(IsScene3DEnabled));
        OnPropertyChanged(nameof(IsScene3DReady));
        OnPropertyChanged(nameof(CanDownloadModels));
    }

    // ======== 事件（code-behind 订阅，保持原接口） ========

    /// <summary>相机状态变化（转发自共享服务）。</summary>
    public event EventHandler<CameraState>? CameraStateChanged;

    /// <summary>角色变换属性变化（位置 / 旋转 / 缩放）。</summary>
    public event EventHandler? CharacterTransformChanged;

    /// <summary>请求播放角色出场动画。</summary>
    public event EventHandler? CharacterEnterAnimationRequested;

    // ======== 场景预设 ========

    /// <summary>可选场景预设列表。</summary>
    public ObservableCollection<ScenePreset> ScenePresets { get; }

    private ScenePreset? _selectedScene;
    /// <summary>当前选中的场景预设。</summary>
    public ScenePreset? SelectedScene
    {
        get => _selectedScene;
        set
        {
            _selectedScene = value;
            OnPropertyChanged();
            if (value != null) ApplyScenePreset(value);
        }
    }

    private void BuildScenePresets()
    {
        ScenePresets.Add(new ScenePreset(ModelText("Scene3DViewFront"), 1.5, 3, -13, 0, -0.15, 1));
        ScenePresets.Add(new ScenePreset(ModelText("Scene3DViewLeft"), -9, 4, -10, 1, -0.25, 1));
        ScenePresets.Add(new ScenePreset(ModelText("Scene3DViewRight"), 11, 4, -10, -1, -0.25, 1));
        ScenePresets.Add(new ScenePreset(ModelText("Scene3DViewAbove"), 1.5, 14, -4, 0, -1, 0.3));
        ScenePresets.Add(new ScenePreset(ModelText("Scene3DViewWide"), 1.5, 4, -18, 0, -0.15, 1));
        if (ScenePresets.Count > 0) SelectedScene = ScenePresets[0];
    }

    private void ApplyScenePreset(ScenePreset preset)
    {
        if (_camera == null) return;
        var dir = new System.Windows.Media.Media3D.Vector3D(preset.LookX, preset.LookY, preset.LookZ);
        if (dir.LengthSquared < 1e-8) dir = new System.Windows.Media.Media3D.Vector3D(0, 0, 1);
        _camera.SetFreeCamera(new CameraState
        {
            Position = new System.Windows.Media.Media3D.Point3D(preset.CamX, preset.CamY, preset.CamZ),
            LookDirection = dir,
            UpDirection = new System.Windows.Media.Media3D.Vector3D(0, 1, 0),
            FieldOfView = 60
        });
    }

    /// <summary>场景预设定义。</summary>
    public class ScenePreset
    {
        /// <summary>预设显示名。</summary>
        public string Name { get; }
        /// <summary>相机 X。</summary>
        public double CamX { get; }
        /// <summary>相机 Y。</summary>
        public double CamY { get; }
        /// <summary>相机 Z。</summary>
        public double CamZ { get; }
        /// <summary>朝向 X。</summary>
        public double LookX { get; }
        /// <summary>朝向 Y。</summary>
        public double LookY { get; }
        /// <summary>朝向 Z。</summary>
        public double LookZ { get; }

        /// <summary>构造预设。</summary>
        public ScenePreset(string name, double camX, double camY, double camZ, double lookX, double lookY, double lookZ)
        {
            Name = name; CamX = camX; CamY = camY; CamZ = camZ;
            LookX = lookX; LookY = lookY; LookZ = lookZ;
        }

        /// <inheritdoc/>
        public override string ToString() => Name;
    }

    // ======== 角色阵容（4 求生 + 1 监管） ========

    /// <summary>可用角色列表（来自 <see cref="CharacterModelCatalog"/>）。</summary>
    public ObservableCollection<CharacterModelCatalog.CharacterEntry> AvailableCharacters { get; }

    /// <summary>5 个角色槽位：BP 自动跟随，也可手动选择临时覆盖。</summary>
    public ObservableCollection<CharacterSlotViewModel> CharacterSlots { get; } = [];

    /// <summary>当前选中的槽位；角色位置滑杆与导入按钮作用于该槽位。</summary>
    public CharacterSlotViewModel? SelectedSlot
    {
        get => _selectedSlot;
        set
        {
            if (ReferenceEquals(_selectedSlot, value)) return;
            _selectedSlot = value;
            OnPropertyChanged(nameof(NumericEditScope));
            OnPropertyChanged();
            RefreshSlotProperties();
            RaiseTransformProperties();
        }
    }

    /// <summary>是否跟随 BP 自动加载对应角色模型。</summary>
    public bool AutoFollowBp
    {
        get => _characters?.AutoFollowBp ?? true;
        set
        {
            if (_characters == null || _characters.AutoFollowBp == value) return;
            _characters.AutoFollowBp = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ManualCharacterControl));
        }
    }

    /// <summary>手动模式下允许独立编辑角色选择。</summary>
    public bool ManualCharacterControl => !AutoFollowBp;

    /// <summary>是否处于人物位置校准模式（替换场景模型后自动进入）。</summary>
    public bool IsCalibrating => _characters?.IsCalibrating ?? false;

    /// <summary>开始人物校准：放入 4 名幸运儿 + 1 名厂长并暂停 BP 跟随，等待手动调整。</summary>
    public void BeginCharacterCalibration()
    {
        _characters?.BeginCalibration();
        RefreshSlotProperties();
    }

    /// <summary>重新校准：重新放入 4 名幸运儿 + 1 名厂长并重置站位。</summary>
    public void RecalibrateCharacters()
    {
        _characters?.BeginCalibration();
        RefreshSlotProperties();
    }

    /// <summary>完成校准：保存人物位置并恢复 BP 自动跟随。</summary>
    public void FinishCharacterCalibration()
    {
        _characters?.FinishCalibration();
        RefreshSlotProperties();
    }

    /// <summary>顶部覆盖层显示的阵容摘要。</summary>
    public string LineupSummary
    {
        get
        {
            var loaded = CharacterSlots.Count(slot => slot.IsLoaded);
            return loaded == 0 ? "未放置角色" : $"已放置 {loaded} / 5 角色";
        }
    }

    /// <summary>选中槽位的角色状态文本。</summary>
    public string SelectedCharacterName => _selectedSlot?.ModelStatus ?? ModelText("Scene3DNoCharacter");

    /// <summary>最近一次手动导入的模型文件路径。</summary>
    public string ObjFilePath
    {
        get => _objFilePath;
        set { _objFilePath = value; OnPropertyChanged(); OnPropertyChanged(nameof(ObjStatus)); }
    }

    /// <summary>选中槽位是否已放置角色模型。</summary>
    public bool ObjLoaded => _selectedSlot?.IsLoaded ?? false;

    /// <summary>选中槽位的模型状态文本。</summary>
    public string ObjStatus => _selectedSlot?.ModelStatus ?? ModelText("Scene3DNoSlot");

    // ======== 角色变换（作用于选中槽位） ========

    /// <summary>选中槽位的角色位置 X。</summary>
    public double CharPosX { get => SelectedDraft?.X ?? _selectedSlot?.PosX ?? 0; set => ApplySlotTransform(x: value); }
    /// <summary>选中槽位的角色位置 Y。</summary>
    public double CharPosY { get => SelectedDraft?.Y ?? _selectedSlot?.PosY ?? 0; set => ApplySlotTransform(y: value); }
    /// <summary>选中槽位的角色位置 Z。</summary>
    public double CharPosZ { get => SelectedDraft?.Z ?? _selectedSlot?.PosZ ?? 0; set => ApplySlotTransform(z: value); }
    /// <summary>选中槽位绕 Y 轴旋转（度）。</summary>
    public double CharYaw { get => SelectedDraft?.Yaw ?? _selectedSlot?.Yaw ?? 0; set => ApplySlotTransform(yaw: value); }
    /// <summary>选中槽位缩放。</summary>
    public double CharScale { get => SelectedDraft?.Scale ?? _selectedSlot?.Scale ?? 1; set => ApplySlotTransform(scale: value); }

    /// <summary>重置选中槽位变换为默认站位。</summary>
    public void ResetCharacterTransform()
    {
        if (_selectedSlot == null) return;
        if (_webState?.IsEditing == true)
        {
            var slot = _selectedSlot.Slot;
            if (_characters == null) return;
            var defaults = _characters.CreateDefault(slot);
            _webState.SetDraft(slot, new Scene3DWebStateService.DraftTransform(defaults.OffsetX,
                defaults.OffsetY, defaults.OffsetZ, defaults.Yaw, defaults.Scale));
        }
        else _selectedSlot.ResetTransform();
        RaiseTransformProperties();
    }

    /// <summary>清空选中槽位。</summary>
    public void ClearSelectedSlot()
    {
        if (_selectedSlot == null) return;
        _selectedSlot.Clear();
        RefreshSlotProperties();
    }

    /// <summary>导入用户选择的 glTF / GLB 角色模型。</summary>
    /// <param name="path">模型文件路径。</param>
    /// <returns>导入任务。</returns>
    public async Task ImportIntoSelectedSlotAsync(string path)
    {
        if (_characters == null || _selectedSlot == null) return;
        await _characters.ImportModelAsync(_selectedSlot.Slot, path);
        ObjFilePath = path;
        RefreshSlotProperties();
    }

    /// <summary>把选中槽位的当前状态捕获为出场动画起点。</summary>
    public Scene3DCharacterSlotState? SelectedSlotState => _characters?.GetSlot(_selectedSlot?.Slot ?? Scene3DCharacterSlot.Survivor1);

    private void ApplySlotTransform(double? x = null, double? y = null, double? z = null, double? yaw = null, double? scale = null)
    {
        if (_selectedSlot == null) return;
        if (SelectedDraft is { } draft)
            _webState!.SetDraft(_selectedSlot.Slot, draft with { X = x ?? draft.X, Y = y ?? draft.Y, Z = z ?? draft.Z,
                Yaw = yaw ?? draft.Yaw, Scale = scale ?? draft.Scale });
        else _selectedSlot.SetTransform(x, y, z, yaw, scale);
        RaiseTransformProperties();
    }

    private Scene3DWebStateService.DraftTransform? SelectedDraft => _selectedSlot == null ? null : _webState?.GetDraft(_selectedSlot.Slot);
    /// <summary>数值编辑所属会话与对象标识，避免失焦时写入已切换的对象。</summary>
    public object NumericEditScope => new NumericInputScope(_webState?.EditEpoch ?? 0, _sceneContent?.CurrentSceneId,
        _selectedSlot, _selectedCameraShot, _selectedShotKeyframe, _selectedShotEffect);
    private sealed record NumericInputScope(long Epoch, string? SceneId, object? Slot, object? Shot, object? Frame, object? Effect);
    /// <summary>当前工作台模式名称。</summary>
    public string WorkbenchModeLabel => ModelText(_webState?.IsEditing == true ? "Scene3DWorkbenchEditMode" : "Scene3DWorkbenchDirectorMode");
    /// <summary>是否可直接操作直播摄像机。</summary>
    public bool CanControlLiveCamera => _webState?.IsEditing != true;
    /// <summary>是否可在直播机位中编辑原引导预设。</summary>
    public bool CanEditLegacyCamera => UsesLegacyDirector && CanControlLiveCamera;
    /// <summary>将选中槽位的一项变换恢复为其默认值。</summary>
    /// <param name="property">X、Y、Z、Yaw 或 Scale。</param>
    public void ResetCharacterProperty(string property)
    {
        if (_selectedSlot == null || _characters == null) return;
        var defaults = _characters.CreateDefault(_selectedSlot.Slot);
        switch (property)
        {
            case "X": ApplySlotTransform(x: defaults.OffsetX); break;
            case "Y": ApplySlotTransform(y: defaults.OffsetY); break;
            case "Z": ApplySlotTransform(z: defaults.OffsetZ); break;
            case "Yaw": ApplySlotTransform(yaw: defaults.Yaw); break;
            case "Scale": ApplySlotTransform(scale: defaults.Scale); break;
        }
    }

    private bool _showingShotDraft;
    private void OnDraftChanged(object? sender, EventArgs e)
    {
        InvalidateShotPreview();
        OnPropertyChanged(nameof(NumericEditScope));
        OnPropertyChanged(nameof(SkyImageName));
        RaiseTransformProperties();
        if (!Nullable.Equals(_lastInitialPose, CurrentInitialPose))
        { _lastInitialPose = CurrentInitialPose; RefreshInitialCameraProperties(); }
        var editing = _webState?.IsEditing == true;
        RefreshNativeLightList();
        RefreshRenderingEditor();
        if (_showingShotDraft == editing) return;
        _showingShotDraft = editing;
        RefreshLightList();
        RefreshLightingEditor();
        OnPropertyChanged(nameof(EnvironmentModeLabel)); OnPropertyChanged(nameof(WeatherApplyLabel)); OnPropertyChanged(nameof(SkyApplyLabel));
        OnPropertyChanged(nameof(WorkbenchModeLabel)); OnPropertyChanged(nameof(CanControlLiveCamera)); OnPropertyChanged(nameof(CanEditLegacyCamera));
        RefreshDirectorBindings();
        OnPropertyChanged(nameof(CanActivateCameraShot));
        OnPropertyChanged(nameof(ShotSaveActionLabel));
        RefreshCameraShots();
    }

    private void RaiseTransformProperties()
    {
        OnPropertyChanged(nameof(CharPosX));
        OnPropertyChanged(nameof(CharPosY));
        OnPropertyChanged(nameof(CharPosZ));
        OnPropertyChanged(nameof(CharYaw));
        OnPropertyChanged(nameof(CharScale));
        CharacterTransformChanged?.Invoke(this, EventArgs.Empty);
    }

    private void RefreshSlotProperties()
    {
        foreach (var slot in CharacterSlots) slot.Refresh();
        OnPropertyChanged(nameof(ObjLoaded));
        OnPropertyChanged(nameof(ObjStatus));
        OnPropertyChanged(nameof(SelectedCharacterName));
        OnPropertyChanged(nameof(LineupSummary));
        OnPropertyChanged(nameof(EnterButtonLabel)); OnPropertyChanged(nameof(CharacterAnimationModeHint));
    }

    private void OnSlotModelChanged(object? sender, Scene3DCharacterSlot slot)
    {
        var target = CharacterSlots.FirstOrDefault(item => item.Slot == slot);
        target?.Refresh();
        OnPropertyChanged(nameof(LineupSummary));
        if (ReferenceEquals(target, _selectedSlot)) RefreshSlotProperties();
    }

    private void OnSlotTransformsChanged(object? sender, EventArgs e)
    {
        RaiseTransformProperties();
        OnPropertyChanged(nameof(LineupSummary));
    }

    private void OnCalibrationStateChanged(object? sender, EventArgs e)
    {
        OnPropertyChanged(nameof(IsCalibrating));
        OnPropertyChanged(nameof(AutoFollowBp));
        RefreshSlotProperties();
        RaiseTransformProperties();
    }

    // ======== 出场动画 ========

    /// <summary>角色入场重播操作的本地化文字，区分编辑预览与直播重播。</summary>
    public string EnterButtonLabel => ModelText(_webState?.IsEditing == true ? "Scene3DPreviewEntrance" : "Scene3DReplayEntrance");
    /// <summary>编辑期间的角色动画草稿说明。</summary>
    public string CharacterAnimationModeHint => _webState?.IsEditing == true ? ModelText("Scene3DAnimationDraftHint") : "";

    /// <summary>触发角色出场动画。</summary>
    public void TriggerEnterAnimation()
    {
        if (!ObjLoaded) return;
        CharacterEnterAnimationRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <inheritdoc/>
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>触发属性变更通知。</summary>
    protected void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    /// <inheritdoc/>
    public void Dispose()
    {
        DisposeShotPreview();
        if (_selectedCameraShot?.Playback is { } playback) playback.PropertyChanged -= OnShotPlaybackChanged;
        if (_disposed) return;
        _disposed = true;
        if (_settings != null) _settings.LanguageSettingChanged -= OnSceneLanguageChanged;
        if (_sceneContent != null) { _sceneContent.SceneChanged -= OnSceneSelectionChanged; _sceneContent.ConfigurationReloaded -= OnSceneSelectionChanged; _sceneContent.ConfigurationStatusChanged -= OnConfigurationStatusChanged; }
        if (_webState != null) { _webState.DraftChanged -= OnDraftChanged; _webState.CameraDraftEdited -= OnCameraDraftEdited; _webState.NativeLightInfoChanged -= OnNativeLightInfoChanged; _webState.RendererStatusChanged -= OnRendererStatusChanged; }
        if (_renderSettings != null) { _renderSettings.Changed -= OnRenderingSettingsChanged; _renderSettings.PresetsChanged -= OnEnvironmentPresetsChanged; }
        _modelDownloadCancellation?.Cancel();
        if (_camera != null)
        {
            _camera.CameraStateChanged -= OnCameraStateChanged;
            _camera.TimelineChanged -= OnTimelineChanged;
            _camera.PlaybackStateChanged -= OnPlaybackStateChanged;
            _camera.ShotsChanged -= OnCameraShotsChanged;
            _camera.DirectorPlanChanged -= OnDirectorBindingsChanged;
            _camera.ShotsStorageErrorChanged -= OnShotsStorageErrorChanged;
        }
        if (_characters != null)
        {
            _characters.SlotModelChanged -= OnSlotModelChanged;
            _characters.SlotProjectionStatusChanged -= OnSlotModelChanged;
            _characters.SlotTransformsChanged -= OnSlotTransformsChanged;
            _characters.CalibrationStateChanged -= OnCalibrationStateChanged;
        }
        if (_sky != null) _sky.Changed -= OnSkyChanged;
        GC.SuppressFinalize(this);
    }

    // ======== 多机位镜头 ========

    /// <summary>已保存的镜头列表。</summary>
    public ObservableCollection<CameraShot> CameraShots { get; } = [];

    /// <summary>镜头文件读取或保存错误；空字符串表示没有错误。</summary>
    public string ShotsStorageError => _camera?.ShotsStorageError is { } error
        ? string.Format(neo_bpsys_wpf.Helpers.I18nHelper.GetLocalizedString(
            neo_bpsys_wpf.Helpers.AppI18nDictionaries.Scene3D, "Scene3DShotStorageError"), error)
        : string.Empty;

    private void OnShotsStorageErrorChanged(object? sender, EventArgs e) => OnPropertyChanged(nameof(ShotsStorageError));

    /// <summary>当前选中的镜头。</summary>
    public CameraShot? SelectedCameraShot
    {
        get => _selectedCameraShot;
        set
        {
            if (ReferenceEquals(_selectedCameraShot, value)) return;
            if (_selectedCameraShot?.Playback is { } oldPlayback) oldPlayback.PropertyChanged -= OnShotPlaybackChanged;
            _selectedCameraShot = value;
            if (value?.Playback is { } playback) playback.PropertyChanged += OnShotPlaybackChanged;
            OnPropertyChanged(nameof(NumericEditScope));
            RefreshCameraEditorProperties();
            InvalidateShotPreview();
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasSelectedCameraShot));
            OnPropertyChanged(nameof(CanActivateCameraShot));
            OnPropertyChanged(nameof(ShotPositionX));
            OnPropertyChanged(nameof(ShotPositionY));
            OnPropertyChanged(nameof(ShotPositionZ));
            OnPropertyChanged(nameof(ShotFieldOfView));
            OnPropertyChanged(nameof(UseShotKeyframes));
            OnPropertyChanged(nameof(ShotKeyframeLoop));
            OnPropertyChanged(nameof(ShotKeyframeSphericalRotation));
            OnPropertyChanged(nameof(CanEditShotEffects));
            RefreshShotEffects();
            RefreshShotKeyframes();
        }
    }

    /// <summary>是否启用关键帧动画（启用后运镜效果不可用）。</summary>
    public bool UseShotKeyframes
    {
        get => _selectedCameraShot?.UseKeyframes ?? false;
        set
        {
            if (_selectedCameraShot == null || _selectedCameraShot.UseKeyframes == value) return;
            _selectedCameraShot.UseKeyframes = value;
            RefreshCameraEditorProperties();
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanEditShotEffects));
            SaveSelectedCameraShot();
        }
    }

    /// <summary>关键帧模式下是否允编辑运镜效果。</summary>
    public bool CanEditShotEffects => !(_selectedCameraShot?.UseKeyframes ?? false);

    /// <summary>选中镜头的关键帧路径是否循环。</summary>
    public bool ShotKeyframeLoop
    {
        get => _selectedCameraShot?.KeyframeLoop ?? false;
        set
        {
            if (_selectedCameraShot == null || _selectedCameraShot.KeyframeLoop == value) return;
            _selectedCameraShot.KeyframeLoop = value;
            OnPropertyChanged();
            SaveSelectedCameraShot();
        }
    }

    /// <summary>选中镜头的关键帧是否使用完整姿态球面插值。</summary>
    public bool ShotKeyframeSphericalRotation
    {
        get => _selectedCameraShot?.KeyframeSphericalRotation ?? false;
        set
        {
            if (_selectedCameraShot == null || _selectedCameraShot.KeyframeSphericalRotation == value) return;
            _selectedCameraShot.KeyframeSphericalRotation = value;
            OnPropertyChanged(); SaveSelectedCameraShot();
        }
    }

    /// <summary>选中镜头的关键帧列表。</summary>
    public ObservableCollection<CameraShotKeyframe> ShotKeyframes { get; } = [];

    /// <summary>当前选中的关键帧。</summary>
    public CameraShotKeyframe? SelectedShotKeyframe
    {
        get => _selectedShotKeyframe;
        set
        {
            if (ReferenceEquals(_selectedShotKeyframe, value)) return;
            _selectedShotKeyframe = value;
            OnPropertyChanged(nameof(NumericEditScope));
            RefreshCameraEditorProperties();
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasSelectedShotKeyframe));
        }
    }

    /// <summary>是否有选中的关键帧。</summary>
    public bool HasSelectedShotKeyframe => _selectedShotKeyframe != null;

    private void RefreshShotKeyframes()
    {
        var selectedId = _selectedShotKeyframe?.Id;
        ShotKeyframes.Clear();
        if (_selectedCameraShot != null)
        {
            var index = 0;
            foreach (var frame in _selectedCameraShot.Keyframes)
            {
                frame.Index = index++;
                ShotKeyframes.Add(frame);
            }
        }

        SelectedShotKeyframe = ShotKeyframes.FirstOrDefault(frame => frame.Id == selectedId)
                               ?? ShotKeyframes.FirstOrDefault();
        RefreshCameraEditorProperties();
    }

    /// <summary>把当前机位追加为选中镜头的关键帧。</summary>
    public void AddShotKeyframe()
    {
        if (_camera == null || _selectedCameraShot == null) return;

        var state = _camera.GetCurrentState();
        var frame = new CameraShotKeyframe
        {
            Position = state.Position,
            LookDirection = state.LookDirection,
            UpDirection = state.UpDirection,
            FieldOfView = state.FieldOfView,
            DurationMs = 2000,
            Easing = EasingType.CubicInOut
        };

        // 第一帧同时作为镜头的起始机位，并自动启用关键帧模式。
        if (_selectedCameraShot.Keyframes.Count == 0)
        {
            _selectedCameraShot.UseKeyframes = true;
            _selectedCameraShot.Position = state.Position;
            _selectedCameraShot.LookDirection = state.LookDirection;
            _selectedCameraShot.UpDirection = state.UpDirection;
            _selectedCameraShot.FieldOfView = state.FieldOfView;
            OnPropertyChanged(nameof(UseShotKeyframes));
            OnPropertyChanged(nameof(CanEditShotEffects));
        }

        _selectedCameraShot.Keyframes.Add(frame);
        RefreshShotKeyframes();
        SelectedShotKeyframe = frame;
        SaveSelectedCameraShot();
    }

    /// <summary>删除当前选中的关键帧。</summary>
    public void RemoveSelectedShotKeyframe()
    {
        if (_selectedCameraShot == null || _selectedShotKeyframe == null) return;
        _selectedCameraShot.Keyframes.Remove(_selectedShotKeyframe);
        RefreshShotKeyframes();
        SelectedShotKeyframe = ShotKeyframes.FirstOrDefault();
        SaveSelectedCameraShot();
    }

    /// <summary>在选中关键帧之后插入当前摄像机姿态。</summary>
    public void InsertShotKeyframe()
    {
        if (_camera == null || _selectedCameraShot == null || _selectedShotKeyframe == null) return;
        var index = _selectedCameraShot.Keyframes.IndexOf(_selectedShotKeyframe);
        if (index < 0) return;
        var state = _camera.GetCurrentState();
        var frame = new CameraShotKeyframe { Position = state.Position, LookDirection = state.LookDirection,
            UpDirection = state.UpDirection, FieldOfView = state.FieldOfView, DurationMs = 2000, Easing = EasingType.CubicInOut };
        _selectedCameraShot.Keyframes.Insert(index + 1, frame);
        RefreshShotKeyframes(); SelectedShotKeyframe = frame; SaveSelectedCameraShot();
    }

    /// <summary>复制选中关键帧并在其后插入独立副本。</summary>
    public void DuplicateShotKeyframe()
    {
        if (_selectedCameraShot == null || _selectedShotKeyframe == null) return;
        var index = _selectedCameraShot.Keyframes.IndexOf(_selectedShotKeyframe);
        if (index < 0) return;
        var copy = _selectedShotKeyframe.Clone();
        copy.Id = Guid.NewGuid().ToString("N");
        _selectedCameraShot.Keyframes.Insert(index + 1, copy);
        RefreshShotKeyframes(); SelectedShotKeyframe = copy; SaveSelectedCameraShot();
    }

    /// <summary>将选中的关键帧前移或后移一个位置。</summary>
    /// <param name="offset">移动方向；仅允许 -1 或 1。</param>
    public void MoveShotKeyframe(int offset)
    {
        if (offset is not (-1 or 1) || _selectedCameraShot == null || _selectedShotKeyframe == null) return;
        var frames = _selectedCameraShot.Keyframes;
        var frame = _selectedShotKeyframe;
        var index = frames.IndexOf(frame);
        var target = index + offset;
        if (index < 0 || target < 0 || target >= frames.Count) return;
        frames.RemoveAt(index); frames.Insert(target, frame);
        RefreshShotKeyframes(); SelectedShotKeyframe = frame; SaveSelectedCameraShot();
    }

    /// <summary>将共享摄像机切换到选中关键帧的姿态。</summary>
    public void JumpToShotKeyframe()
    {
        if (_camera == null || _selectedShotKeyframe == null) return;
        var frame = _selectedShotKeyframe;
        _camera.SetFreeCamera(new CameraState { Position = frame.Position, LookDirection = frame.LookDirection,
            UpDirection = frame.UpDirection, FieldOfView = frame.FieldOfView });
    }

    /// <summary>是否有选中的镜头。</summary>
    public bool HasSelectedCameraShot => _selectedCameraShot != null;

    /// <summary>当前是否可将选中镜头播放到直播输出。</summary>
    public bool CanActivateCameraShot => _selectedCameraShot != null && _webState?.IsEditing != true && _camera?.CanPlayShotDirectly(_selectedCameraShot) == true;

    /// <summary>当前镜头保存入口的操作名称。</summary>
    public string ShotSaveActionLabel => ModelText(_webState?.IsEditing == true ? "Scene3DApplySceneDraft" : "Scene3DWorkbenchSaveShot");

    /// <summary>选中镜头叠加的运镜效果（可同时启用多个）。</summary>
    public ObservableCollection<CameraShotEffect> ShotEffects { get; } = [];

    /// <summary>当前选中的运镜效果。</summary>
    public CameraShotEffect? SelectedShotEffect
    {
        get => _selectedShotEffect;
        set
        {
            if (ReferenceEquals(_selectedShotEffect, value)) return;
            _selectedShotEffect = value;
            OnPropertyChanged(nameof(NumericEditScope));
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasSelectedShotEffect));
        }
    }

    /// <summary>是否有选中的运镜效果。</summary>
    public bool HasSelectedShotEffect => _selectedShotEffect != null;

    /// <summary>镜头起始机位 X 坐标。</summary>
    public double ShotPositionX
    {
        get => EditedPose(false)?.Position.X ?? 0;
        set => SetShotPosition(x: value);
    }

    /// <summary>镜头起始机位 Y 坐标。</summary>
    public double ShotPositionY
    {
        get => EditedPose(false)?.Position.Y ?? 0;
        set => SetShotPosition(y: value);
    }

    /// <summary>镜头起始机位 Z 坐标。</summary>
    public double ShotPositionZ
    {
        get => EditedPose(false)?.Position.Z ?? 0;
        set => SetShotPosition(z: value);
    }

    /// <summary>镜头起始视场角。</summary>
    public double ShotFieldOfView
    {
        get => EditedPose(false)?.FieldOfView ?? 60;
        set
        {
            if (!double.IsFinite(value) || EditedPose(false) is not { } pose) return;
            pose.FieldOfView = Math.Clamp(value, 5, 150); SetEditedShotPose(pose, false);
        }
    }

    private void SetShotPosition(double? x = null, double? y = null, double? z = null)
    {
        if (EditedPose(false) is not { } pose) return;
        var position = new Point3D(x ?? pose.Position.X, y ?? pose.Position.Y, z ?? pose.Position.Z);
        if (!double.IsFinite(position.X) || !double.IsFinite(position.Y) || !double.IsFinite(position.Z) ||
            Math.Abs(position.X) > 100000 || Math.Abs(position.Y) > 100000 || Math.Abs(position.Z) > 100000) return;
        pose.Position = position; SetEditedShotPose(pose, false);
    }

    private void RefreshShotEffects()
    {
        var selectedId = _selectedShotEffect?.Id;
        ShotEffects.Clear();
        if (_selectedCameraShot != null)
        {
            foreach (var effect in _selectedCameraShot.Effects) ShotEffects.Add(effect);
        }

        SelectedShotEffect = ShotEffects.FirstOrDefault(effect => effect.Id == selectedId)
                             ?? ShotEffects.FirstOrDefault();
    }

    /// <summary>给选中镜头添加一个运镜效果。</summary>
    public void AddShotEffect()
    {
        if (_selectedCameraShot == null) return;
        var effect = new CameraShotEffect();
        _selectedCameraShot.Effects.Add(effect);
        ShotEffects.Add(effect);
        SelectedShotEffect = effect;
        SaveSelectedCameraShot();
    }

    /// <summary>移除当前选中的运镜效果。</summary>
    public void RemoveSelectedShotEffect()
    {
        if (_selectedCameraShot == null || _selectedShotEffect == null) return;
        _selectedCameraShot.Effects.Remove(_selectedShotEffect);
        ShotEffects.Remove(_selectedShotEffect);
        SelectedShotEffect = ShotEffects.FirstOrDefault();
        SaveSelectedCameraShot();
    }

    /// <summary>用当前机位覆盖选中镜头的起始位置 / 朝向 / 视场角。</summary>
    public void UpdateSelectedShotStart()
    {
        if (_camera == null || _selectedCameraShot == null) return;
        if (_webState?.IsEditing == true) SetEditedShotPose(_camera.GetCurrentState(), false);
        else _camera.UpdateShotStartFromCurrent(_selectedCameraShot);
        OnPropertyChanged(nameof(ShotPositionX));
        OnPropertyChanged(nameof(ShotPositionY));
        OnPropertyChanged(nameof(ShotPositionZ));
        OnPropertyChanged(nameof(ShotFieldOfView));
    }

    /// <summary>新镜头名称输入框。</summary>
    public string ShotName
    {
        get => _shotName;
        set
        {
            if (_shotName == value) return;
            _shotName = value ?? string.Empty;
            OnPropertyChanged();
        }
    }

    /// <summary>运镜类型选项（带中文标签）。</summary>
    public IReadOnlyList<ShotMotionOption> ShotMotionOptions =>
        Enum.GetValues<CameraShotMotion>().Select(motion => new ShotMotionOption(motion,
            neo_bpsys_wpf.Helpers.I18nHelper.GetLocalizedString(neo_bpsys_wpf.Helpers.AppI18nDictionaries.Scene3D,
                $"Scene3DShotMotion{motion}"))).ToArray();

    /// <summary>把当前机位保存为新镜头。</summary>
    public void CaptureCameraShot()
    {
        if (_camera == null) return;
        if (_webState?.IsEditing == true) { CaptureObserverShot(_camera.GetCurrentState()); return; }
        var shot = _camera.AddShotFromCurrent(ShotName);
        RefreshCameraShots();
        SelectedCameraShot = CameraShots.FirstOrDefault(s => s.Id == shot.Id);
    }

    /// <summary>将编辑观察相机姿态保存为新镜头。</summary>
    /// <param name="state">已校验的观察相机姿态。</param>
    public void CaptureObserverShot(CameraState state)
    {
        if (_camera == null) return;
        var shot = new CameraShot { Name = string.IsNullOrWhiteSpace(ShotName) ? CurrentSceneName : ShotName.Trim(),
            Position = state.Position, LookDirection = state.LookDirection, UpDirection = state.UpDirection, FieldOfView = state.FieldOfView };
        if (_webState?.IsEditing == true) _webState.AddDraftShot(shot); else _camera.AddShots([shot]);
        RefreshCameraShots();
        SelectedCameraShot = CameraShots.FirstOrDefault(item => item.Id == shot.Id);
    }

    /// <summary>复制选中镜头，生成新的镜头及子项标识。</summary>
    public void DuplicateSelectedCameraShot()
    {
        if (_camera == null || SelectedCameraShot == null) return;
        var copy = SelectedCameraShot.Clone();
        copy.Id = Guid.NewGuid().ToString("N");
        foreach (var effect in copy.Effects) effect.Id = Guid.NewGuid().ToString("N");
        foreach (var frame in copy.Keyframes) frame.Id = Guid.NewGuid().ToString("N");
        // 旧触发动作属于绑定；复制资源不会自动建立第二个事件绑定。
        copy.TriggerAction = neo_bpsys_wpf.Core.Enums.GameAction.None;
        copy.Name = string.Format(neo_bpsys_wpf.Helpers.I18nHelper.GetLocalizedString(
            neo_bpsys_wpf.Helpers.AppI18nDictionaries.Scene3D, "Scene3DShotCopyName"), copy.Name);
        if (_webState?.IsEditing == true) _webState.AddDraftShot(copy); else _camera.AddShots([copy]);
        RefreshCameraShots();
        SelectedCameraShot = CameraShots.FirstOrDefault(shot => shot.Id == copy.Id);
    }

    /// <summary>切换到选中镜头并播放其运镜动画。</summary>
    public void ActivateSelectedCameraShot()
    {
        if (_camera == null || SelectedCameraShot == null) return;
        // 用户手动点击自定义镜头：视为「接管」运镜，5s 内无操作再由预设运镜接管。
        if (_webState?.IsEditing == true) return;
        _camera.ActivateShot(SelectedCameraShot, userInitiated: true);
    }

    /// <summary>停止当前镜头的运镜。</summary>
    public void StopCameraShot() => _camera?.StopShot();

    /// <summary>删除选中镜头。</summary>
    public void DeleteSelectedCameraShot()
    {
        if (_camera == null || SelectedCameraShot == null) return;
        if (_webState?.IsEditing == true) _webState.RemoveDraftShot(SelectedCameraShot.Id); else _camera.RemoveShot(SelectedCameraShot);
        RefreshCameraShots();
        SelectedCameraShot = CameraShots.FirstOrDefault();
    }

    /// <summary>把选中镜头的参数（名称 / 运镜 / 时长 / 幅度 / 缓动 / 循环）保存到磁盘。</summary>
    public void SaveSelectedCameraShot()
    {
        OnPropertyChanged(nameof(CanActivateCameraShot)); OnPropertyChanged(nameof(ShotPlaybackStatus)); OnPropertyChanged(nameof(DirectorBindingStatus));
        if (_webState?.IsEditing != true) _camera?.NotifyShotChanged();
        else _webState.NotifyDraftChanged();
    }

    private void RefreshCameraShots()
    {
        if (_camera == null) return;
        var selectedId = SelectedCameraShot?.Id;
        var frameId = SelectedShotKeyframe?.Id;
        var effectId = SelectedShotEffect?.Id;
        CameraShots.Clear();
        foreach (var shot in _webState?.DraftShots ?? _camera.Shots) CameraShots.Add(shot);
        SelectedCameraShot = CameraShots.FirstOrDefault(s => s.Id == selectedId)
                             ?? CameraShots.FirstOrDefault();
        if (frameId != null) SelectedShotKeyframe = ShotKeyframes.FirstOrDefault(frame => frame.Id == frameId) ?? ShotKeyframes.FirstOrDefault();
        if (effectId != null) SelectedShotEffect = ShotEffects.FirstOrDefault(effect => effect.Id == effectId) ?? ShotEffects.FirstOrDefault();
        OnPropertyChanged(nameof(SelectedDirectorBinding));
        OnPropertyChanged(nameof(DirectorBindingStatus));
    }

    private void OnCameraShotsChanged(object? sender, EventArgs e)
    {
        if (_camera == null || _webState?.IsEditing == true) return;
        var shots = _camera.Shots;
        if (shots.Count == CameraShots.Count && shots.Select((shot, index) => ReferenceEquals(shot, CameraShots[index])).All(equal => equal))
            return;
        RefreshCameraShots();
    }


}

/// <summary>运镜类型选项（用于下拉框显示中文标签）。</summary>
public sealed record ShotMotionOption(CameraShotMotion Value, string Label);

/// <summary>
/// 角色槽位视图模型：桥接共享角色服务，供阵容列表与变换滑杆绑定。
/// </summary>
public sealed class CharacterSlotViewModel : INotifyPropertyChanged
{
    private readonly Scene3DCharacterService _service;

    /// <summary>创建槽位视图模型。</summary>
    /// <param name="service">共享角色服务。</param>
    /// <param name="state">槽位初始状态。</param>
    public CharacterSlotViewModel(Scene3DCharacterService service, Scene3DCharacterSlotState state)
    {
        _service = service;
        Slot = state.Slot;
        DisplayName = state.DisplayName;
    }

    /// <summary>槽位标识。</summary>
    public Scene3DCharacterSlot Slot { get; }

    /// <summary>槽位显示名（求生者 1 / 监管者）。</summary>
    public string DisplayName { get; }

    /// <summary>槽位是否已放置角色。</summary>
    public bool IsLoaded => State.IsLoaded;

    /// <summary>槽位状态文本（角色名 / 加载失败原因 / 未选择）。</summary>
    public string ModelStatus
    {
        get
        {
            var state = State;
            if (!string.IsNullOrEmpty(state.Error)) return string.IsNullOrEmpty(state.ModelName) ? state.Error : $"{state.ModelName} · {state.Error}";
            if (state.ProjectionErrorGeneration == state.ModelGeneration && !string.IsNullOrEmpty(state.ProjectionError))
            {
                var format = neo_bpsys_wpf.Helpers.I18nHelper.GetLocalizedString(neo_bpsys_wpf.Helpers.AppI18nDictionaries.Scene3D, "Scene3DCharacterLoadError");
                return $"{state.ModelName} · {string.Format(format, state.ProjectionError)}";
            }
            if (state.RenderStatusGeneration == state.ModelGeneration && state.FailedRenderClients > 0)
            {
                var format = neo_bpsys_wpf.Helpers.I18nHelper.GetLocalizedString(neo_bpsys_wpf.Helpers.AppI18nDictionaries.Scene3D, "Scene3DRenderClientError");
                return $"{state.ModelName} · {string.Format(format, state.FailedRenderClients, state.ReadyRenderClients)}";
            }
            return state.IsLoaded ? state.ModelName : neo_bpsys_wpf.Helpers.I18nHelper.GetLocalizedString(neo_bpsys_wpf.Helpers.AppI18nDictionaries.Scene3D, "Scene3DNoCharacter");
        }
    }

    /// <summary>当前角色条目；手动导入或清空后为 <see langword="null"/>。</summary>
    public CharacterModelCatalog.CharacterEntry? SelectedEntry
    {
        get => State.Entry;
        set
        {
            // 只响应明确选择，忽略列表刷新造成的 null，避免误清空 BP 或手动模型。
            if (value == null || ReferenceEquals(State.Entry, value)) return;
            _service.SetCharacter(Slot, value);
        }
    }

    /// <summary>槽位角色位置 X。</summary>
    public double PosX { get => State.OffsetX; set => SetTransform(x: value); }
    /// <summary>槽位角色位置 Y。</summary>
    public double PosY { get => State.OffsetY; set => SetTransform(y: value); }
    /// <summary>槽位角色位置 Z。</summary>
    public double PosZ { get => State.OffsetZ; set => SetTransform(z: value); }
    /// <summary>槽位角色绕 Y 轴旋转（度）。</summary>
    public double Yaw { get => State.Yaw; set => SetTransform(yaw: value); }
    /// <summary>槽位角色缩放。</summary>
    public double Scale { get => State.Scale; set => SetTransform(scale: value); }

    /// <summary>更新槽位变换。</summary>
    public void SetTransform(double? x = null, double? y = null, double? z = null, double? yaw = null, double? scale = null)
    {
        var state = State;
        _service.SetTransform(Slot, x ?? state.OffsetX, y ?? state.OffsetY, z ?? state.OffsetZ, yaw ?? state.Yaw, scale ?? state.Scale);
    }

    /// <summary>恢复该槽位的默认站位。</summary>
    public void ResetTransform() => _service.ResetTransform(Slot);

    /// <summary>清空该槽位。</summary>
    public void Clear() => _service.ClearSlot(Slot);

    /// <summary>从共享服务刷新全部绑定属性。</summary>
    public void Refresh()
    {
        OnPropertyChanged(nameof(IsLoaded));
        OnPropertyChanged(nameof(ModelStatus));
        OnPropertyChanged(nameof(SelectedEntry));
        OnPropertyChanged(nameof(PosX));
        OnPropertyChanged(nameof(PosY));
        OnPropertyChanged(nameof(PosZ));
        OnPropertyChanged(nameof(Yaw));
        OnPropertyChanged(nameof(Scale));
    }

    private Scene3DCharacterSlotState State => _service.GetSlot(Slot);

    /// <inheritdoc/>
    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
