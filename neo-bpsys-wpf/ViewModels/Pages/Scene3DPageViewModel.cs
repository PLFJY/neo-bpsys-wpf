using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media.Media3D;
using neo_bpsys_wpf.Core.Enums;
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
public class Scene3DPageViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly Scene3DCameraService? _camera;
    private readonly Scene3DContentService? _sceneContent;
    private readonly Scene3DModelPackageService? _modelPackages;
    private readonly Scene3DCharacterService? _characters;
    private readonly Scene3DLightingService? _lighting;
    private readonly Scene3DSkyService? _sky;
    private readonly Scene3DGuideCameraService? _guide;
    private readonly Scene3DOutputWindowService? _outputWindow;
    private bool _disposed;
    private bool _isDragging;
    private bool _isImportingModelPackage;

    // 角色模型状态
    private string _objFilePath = "";
    private bool _isCharacterEntering;
    private CharacterSlotViewModel? _selectedSlot;

    // 相机坐标显示
    private string _cameraPositionText = "(0, 0, 0)";
    private string _cameraFovText = "60°";
    private string _cameraModeText = "自由机位";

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
    private string _pathName = "我的运镜路径";
    private string? _selectedSavedPath;

    // 输出窗口
    private bool _isOutputWindowOpen;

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
    private string _shotName = "我的镜头";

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
        Scene3DModelPackageService modelPackages,
        Scene3DCharacterService characters,
        Scene3DLightingService lighting,
        Scene3DSkyService sky,
        Scene3DGuideCameraService guide,
        Scene3DOutputWindowService outputWindow)
        : this()
    {
        _camera = camera;
        _sceneContent = sceneContent;
        _modelPackages = modelPackages;
        _characters = characters;
        _lighting = lighting;
        _sky = sky;
        _guide = guide;
        _outputWindow = outputWindow;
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

        foreach (var c in CharacterModelCatalog.Instance.All) AvailableCharacters.Add(c);
        foreach (var state in characters.Slots) CharacterSlots.Add(new CharacterSlotViewModel(characters, state));

        SelectedSlot = CharacterSlots.FirstOrDefault();

        RebuildKeyframes();
        RefreshSavedPaths();
        RefreshCameraShots();

        _camera.CameraStateChanged += OnCameraStateChanged;
        _camera.TimelineChanged += OnTimelineChanged;
        _camera.PlaybackStateChanged += OnPlaybackStateChanged;
        _camera.ShotsChanged += OnCameraShotsChanged;
        _characters.SlotModelChanged += OnSlotModelChanged;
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

    /// <summary>是否启用 3D 场景功能；启用和模型安装均完成后才加载场景。</summary>
    public bool IsScene3DEnabled
    {
        get => _modelPackages?.IsEnabled ?? true;
        set
        {
            if (_modelPackages == null || _modelPackages.IsEnabled == value) return;
            _modelPackages.SetEnabled(value);
            ReloadInstalledModels();
            _guide?.RefreshFeatureState();
            RefreshScene3DSetupState();
        }
    }

    public bool IsModelPackageInstalled => _modelPackages?.IsInstalled ?? false;
    public bool IsScene3DReady => _modelPackages?.IsReady ?? true;
    public bool ShowScene3DSetup => _modelPackages != null && !_modelPackages.IsReady;
    public bool IsImportingModelPackage => _isImportingModelPackage;
    public string ModelPackageInstallPath => Scene3DModelPackageService.InstallRoot;

    public string Scene3DSetupMessage
    {
        get
        {
            if (_isImportingModelPackage) return "正在校验并安装模型包，请稍候……";
            if (!IsScene3DEnabled && !IsModelPackageInstalled)
                return "首次使用需要启用 3D 场景功能，并导入独立的模型安装包（.pvg3d）。";
            if (!IsScene3DEnabled) return "模型包已安装，请启用 3D 场景功能。";
            return "3D 场景功能已启用，请导入模型安装包后开始使用。";
        }
    }

    /// <summary>导入模型包并刷新默认场景、角色目录和当前 BP 阵容。</summary>
    public async Task ImportModelPackageAsync(string packagePath)
    {
        if (_modelPackages == null || _isImportingModelPackage) return;
        _isImportingModelPackage = true;
        RefreshScene3DSetupState();
        try
        {
            await _modelPackages.ImportAsync(packagePath);
            ReloadInstalledModels();
            _guide?.RefreshFeatureState();
        }
        finally
        {
            _isImportingModelPackage = false;
            RefreshScene3DSetupState();
        }
    }

    private void ReloadInstalledModels()
    {
        CharacterModelCatalog.Instance.Reload();
        AvailableCharacters.Clear();
        foreach (var character in CharacterModelCatalog.Instance.All)
            AvailableCharacters.Add(character);

        if (_modelPackages?.IsReady != true)
        {
            _sceneContent?.RestoreDefault();
            _outputWindow?.Hide();
            return;
        }
        _sceneContent?.RestoreDefault();
        _characters?.RefreshFromBp();
    }

    private void RefreshScene3DSetupState()
    {
        OnPropertyChanged(nameof(IsScene3DEnabled));
        OnPropertyChanged(nameof(IsModelPackageInstalled));
        OnPropertyChanged(nameof(IsScene3DReady));
        OnPropertyChanged(nameof(ShowScene3DSetup));
        OnPropertyChanged(nameof(IsImportingModelPackage));
        OnPropertyChanged(nameof(Scene3DSetupMessage));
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
        ScenePresets.Add(new ScenePreset("正面全景", 0, 5, -16, 0, 0, 1));
        ScenePresets.Add(new ScenePreset("左侧 45°", -12, 5, -12, 1, 0, 1));
        ScenePresets.Add(new ScenePreset("右侧 45°", 12, 5, -12, -1, 0, 1));
        ScenePresets.Add(new ScenePreset("舞台俯视角", 0, 14, -2, 0, -1, 0));
        ScenePresets.Add(new ScenePreset("观众视角", 0, 4, -20, 0, 0, 1));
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
        }
    }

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
    public string SelectedCharacterName => _selectedSlot?.ModelStatus ?? "未选择角色";

    /// <summary>最近一次手动导入的模型文件路径。</summary>
    public string ObjFilePath
    {
        get => _objFilePath;
        set { _objFilePath = value; OnPropertyChanged(); OnPropertyChanged(nameof(ObjStatus)); }
    }

    /// <summary>选中槽位是否已放置角色模型。</summary>
    public bool ObjLoaded => _selectedSlot?.IsLoaded ?? false;

    /// <summary>选中槽位的模型状态文本。</summary>
    public string ObjStatus => _selectedSlot?.ModelStatus ?? "未选择槽位";

    // ======== 角色变换（作用于选中槽位） ========

    /// <summary>选中槽位的角色位置 X。</summary>
    public double CharPosX { get => _selectedSlot?.PosX ?? 0; set => ApplySlotTransform(x: value); }
    /// <summary>选中槽位的角色位置 Y。</summary>
    public double CharPosY { get => _selectedSlot?.PosY ?? 0; set => ApplySlotTransform(y: value); }
    /// <summary>选中槽位的角色位置 Z。</summary>
    public double CharPosZ { get => _selectedSlot?.PosZ ?? 0; set => ApplySlotTransform(z: value); }
    /// <summary>选中槽位绕 Y 轴旋转（度）。</summary>
    public double CharYaw { get => _selectedSlot?.Yaw ?? 0; set => ApplySlotTransform(yaw: value); }
    /// <summary>选中槽位缩放。</summary>
    public double CharScale { get => _selectedSlot?.Scale ?? 1; set => ApplySlotTransform(scale: value); }

    /// <summary>重置选中槽位变换为默认站位。</summary>
    public void ResetCharacterTransform()
    {
        if (_selectedSlot == null) return;
        _selectedSlot.ResetTransform();
        RaiseTransformProperties();
    }

    /// <summary>清空选中槽位。</summary>
    public void ClearSelectedSlot()
    {
        if (_selectedSlot == null) return;
        _selectedSlot.Clear();
        RefreshSlotProperties();
    }

    /// <summary>用外部导入的网格及原始材质填充选中槽位。</summary>
    /// <param name="parts">已解析的网格及材质。</param>
    /// <param name="displayName">显示名（通常是文件名）。</param>
    /// <param name="path">模型文件路径。</param>
    public void ImportIntoSelectedSlot(
        IReadOnlyList<Scene3DCharacterPart> parts,
        string displayName,
        string path)
    {
        if (_characters == null || _selectedSlot == null) return;
        _characters.SetCustomMeshes(_selectedSlot.Slot, parts, displayName);
        ObjFilePath = path;
        RefreshSlotProperties();
    }

    /// <summary>把选中槽位的当前状态捕获为出场动画起点。</summary>
    public Scene3DCharacterSlotState? SelectedSlotState => _characters?.GetSlot(_selectedSlot?.Slot ?? Scene3DCharacterSlot.Survivor1);

    private void ApplySlotTransform(double? x = null, double? y = null, double? z = null, double? yaw = null, double? scale = null)
    {
        if (_selectedSlot == null) return;
        _selectedSlot.SetTransform(x, y, z, yaw, scale);
        RaiseTransformProperties();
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
        OnPropertyChanged(nameof(EnterButtonLabel));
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

    /// <summary>是否正在播出场动画。</summary>
    public bool IsCharacterEntering
    {
        get => _isCharacterEntering;
        set { _isCharacterEntering = value; OnPropertyChanged(); OnPropertyChanged(nameof(EnterButtonLabel)); }
    }

    /// <summary>出场动画按钮文本。</summary>
    public string EnterButtonLabel => _isCharacterEntering ? "出场中..." : "播放出场动画";

    /// <summary>触发角色出场动画。</summary>
    public void TriggerEnterAnimation()
    {
        if (!ObjLoaded) return;
        IsCharacterEntering = true;
        CharacterEnterAnimationRequested?.Invoke(this, EventArgs.Empty);
    }

    // ======== 运镜时间轴（原接口，底层走共享服务） ========

    /// <summary>底层播放服务（code-behind 用于拖动滑块时暂停）。</summary>
    public Scene3DCameraService? PlaybackService => _camera;

    /// <summary>是否正在播放（由共享播放服务驱动，只读）。</summary>
    public bool IsPlaying => _camera?.IsPlaying ?? false;

    /// <summary>播放 / 暂停按钮文本。</summary>
    public string PlayButtonLabel => IsPlaying ? "暂停运镜" : "播放运镜";

    /// <summary>播放倍速（0.1～10 倍）。</summary>
    public double PlaybackSpeed
    {
        get => _playbackSpeed;
        set
        {
            if (!double.IsFinite(value)) return;
            _camera?.SetSpeed(value);
            _playbackSpeed = _camera?.CurrentSpeed ?? Math.Clamp(value, 0.1, 10);
            OnPropertyChanged();
        }
    }

    /// <summary>是否循环播放当前时间轴。</summary>
    public bool IsLooping
    {
        get => _isLooping;
        set
        {
            _isLooping = value;
            if (_camera != null) _camera.Timeline.Loop = value;
            OnPropertyChanged();
        }
    }

    /// <summary>当前播放时间（毫秒），修改时立即定位并预览。</summary>
    public int PlaybackTimeMs
    {
        get => _camera?.CurrentTimeMs ?? 0;
        set
        {
            if (_camera == null) return;
            if (_camera.CurrentTimeMs == value && _camera.Mode == CameraControlMode.Path) return;
            _camera.Seek(value);
            OnPropertyChanged();
        }
    }

    /// <summary>时间轴总时长（毫秒）。</summary>
    public int PlaybackTotalMs => _camera?.Timeline.TotalDurationMs ?? 0;

    /// <summary>滑块是否正在拖动。</summary>
    public bool IsDragging
    {
        get => _isDragging;
        set { _isDragging = value; OnPropertyChanged(); }
    }

    /// <summary>切换播放 / 暂停。</summary>
    public void TogglePlayback()
    {
        if (_camera == null) return;
        if (_camera.IsPlaying) _camera.Pause();
        else _camera.Play();
    }

    /// <summary>停止播放并回到起点。</summary>
    public void StopPlayback() => _camera?.Stop();

    /// <summary>重新加载默认演示运镜路径。</summary>
    public void ReloadDemoTimeline() => _camera?.ReloadDemoTimeline();

    // ======== 相机坐标显示（新） ========

    /// <summary>当前相机位置文本。</summary>
    public string CameraPositionText { get => _cameraPositionText; set { _cameraPositionText = value; OnPropertyChanged(); } }
    /// <summary>当前视场角文本。</summary>
    public string CameraFovText { get => _cameraFovText; set { _cameraFovText = value; OnPropertyChanged(); } }
    /// <summary>当前控制模式文本。</summary>
    public string CameraModeText { get => _cameraModeText; set { _cameraModeText = value; OnPropertyChanged(); } }

    /// <summary>自由机位移动速度（单位/秒）。</summary>
    public double MovementSpeed
    {
        get => _movementSpeed;
        set
        {
            if (!double.IsFinite(value)) return;
            _movementSpeed = Math.Clamp(value, 0.1, 100);
            OnPropertyChanged();
        }
    }

    /// <summary>数值编辑：相机位置 X。</summary>
    public string CameraPosX { get => _cameraPosX; set => SetCameraEditValue(ref _cameraPosX, value); }
    /// <summary>数值编辑：相机位置 Y。</summary>
    public string CameraPosY { get => _cameraPosY; set => SetCameraEditValue(ref _cameraPosY, value); }
    /// <summary>数值编辑：相机位置 Z。</summary>
    public string CameraPosZ { get => _cameraPosZ; set => SetCameraEditValue(ref _cameraPosZ, value); }
    /// <summary>数值编辑：看向方向 X。</summary>
    public string CameraLookX { get => _cameraLookX; set => SetCameraEditValue(ref _cameraLookX, value); }
    /// <summary>数值编辑：看向方向 Y。</summary>
    public string CameraLookY { get => _cameraLookY; set => SetCameraEditValue(ref _cameraLookY, value); }
    /// <summary>数值编辑：看向方向 Z。</summary>
    public string CameraLookZ { get => _cameraLookZ; set => SetCameraEditValue(ref _cameraLookZ, value); }
    /// <summary>数值编辑：视场角（度）。</summary>
    public string CameraFieldOfView { get => _cameraFieldOfView; set => SetCameraEditValue(ref _cameraFieldOfView, value); }

    /// <summary>当前数值输入是否未通过校验。</summary>
    public bool HasCameraEditError
    {
        get => _hasCameraEditError;
        private set { _hasCameraEditError = value; OnPropertyChanged(); }
    }

    /// <summary>校验并应用数值机位，同时接管为自由模式。</summary>
    /// <returns>所有输入合法并已应用时返回 <c>true</c>。</returns>
    public bool ApplyCameraEdit()
    {
        if (_camera == null) return false;
        if (!TryParseFinite(CameraPosX, out var px) || !TryParseFinite(CameraPosY, out var py) ||
            !TryParseFinite(CameraPosZ, out var pz) || !TryParseFinite(CameraLookX, out var lx) ||
            !TryParseFinite(CameraLookY, out var ly) || !TryParseFinite(CameraLookZ, out var lz) ||
            !TryParseFinite(CameraFieldOfView, out var fov) || fov <= 0 || fov >= 180)
        {
            HasCameraEditError = true;
            return false;
        }

        var look = new System.Windows.Media.Media3D.Vector3D(lx, ly, lz);
        if (look.LengthSquared < 1e-8)
        {
            HasCameraEditError = true;
            return false;
        }

        HasCameraEditError = false;
        _cameraEditDirty = false;
        _camera.SetFreeCamera(new CameraState
        {
            Position = new System.Windows.Media.Media3D.Point3D(px, py, pz),
            LookDirection = look,
            UpDirection = new System.Windows.Media.Media3D.Vector3D(0, 1, 0),
            FieldOfView = fov
        });
        return true;
    }

    private void SetCameraEditValue(ref string field, string value, [CallerMemberName] string? name = null)
    {
        if (field == value) return;
        field = value;
        if (!_suppressCameraEditTracking)
        {
            _cameraEditDirty = true;
            HasCameraEditError = false;
        }
        OnPropertyChanged(name);
    }

    private static bool TryParseFinite(string text, out double value)
    {
        return (double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out value) ||
                double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value)) &&
               double.IsFinite(value);
    }

    private void UpdateCameraEditBuffer(CameraState state)
    {
        if (_cameraEditDirty) return;
        _suppressCameraEditTracking = true;
        CameraPosX = state.Position.X.ToString("G9", CultureInfo.CurrentCulture);
        CameraPosY = state.Position.Y.ToString("G9", CultureInfo.CurrentCulture);
        CameraPosZ = state.Position.Z.ToString("G9", CultureInfo.CurrentCulture);
        CameraLookX = state.LookDirection.X.ToString("G9", CultureInfo.CurrentCulture);
        CameraLookY = state.LookDirection.Y.ToString("G9", CultureInfo.CurrentCulture);
        CameraLookZ = state.LookDirection.Z.ToString("G9", CultureInfo.CurrentCulture);
        CameraFieldOfView = state.FieldOfView.ToString("G9", CultureInfo.CurrentCulture);
        _suppressCameraEditTracking = false;
    }

    // ======== 关键帧路径编辑（新） ========

    /// <summary>时间轴关键帧集合（UI 列表绑定）。</summary>
    public ObservableCollection<CameraKeyframe> Keyframes { get; }

    /// <summary>当前选中的关键帧（编辑表单绑定）。</summary>
    public CameraKeyframe? SelectedKeyframe
    {
        get => _selectedKeyframe;
        set
        {
            if (ReferenceEquals(_selectedKeyframe, value)) return;
            _selectedKeyframe = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasSelectedKeyframe));
            LoadEditFromSelected();
            if (value != null && _camera != null && !_isRebuildingKeyframes)
            {
                _camera.Pause();
                _camera.Seek(value.TimeMs);
            }
        }
    }

    /// <summary>是否有选中关键帧。</summary>
    public bool HasSelectedKeyframe => _selectedKeyframe != null;

    // ===== 关键帧编辑缓冲（绑定到编辑表单） =====
    /// <summary>编辑缓冲：标签。</summary>
    public string EditLabel { get => _editLabel; set { _editLabel = value; OnPropertyChanged(); } }
    /// <summary>编辑缓冲：时间（毫秒）。</summary>
    public string EditTimeMs { get => _editTimeMs; set { _editTimeMs = value; OnPropertyChanged(); } }
    /// <summary>编辑缓冲：位置 X。</summary>
    public string EditPosX { get => _editPosX; set { _editPosX = value; OnPropertyChanged(); } }
    /// <summary>编辑缓冲：位置 Y。</summary>
    public string EditPosY { get => _editPosY; set { _editPosY = value; OnPropertyChanged(); } }
    /// <summary>编辑缓冲：位置 Z。</summary>
    public string EditPosZ { get => _editPosZ; set { _editPosZ = value; OnPropertyChanged(); } }
    /// <summary>编辑缓冲：朝向 X。</summary>
    public string EditLookX { get => _editLookX; set { _editLookX = value; OnPropertyChanged(); } }
    /// <summary>编辑缓冲：朝向 Y。</summary>
    public string EditLookY { get => _editLookY; set { _editLookY = value; OnPropertyChanged(); } }
    /// <summary>编辑缓冲：朝向 Z。</summary>
    public string EditLookZ { get => _editLookZ; set { _editLookZ = value; OnPropertyChanged(); } }
    /// <summary>编辑缓冲：FOV（空表示不覆盖）。</summary>
    public string EditFov { get => _editFov; set { _editFov = value; OnPropertyChanged(); } }
    /// <summary>编辑缓冲：缓动曲线。</summary>
    public EasingType EditEasing { get => _editEasing; set { _editEasing = value; OnPropertyChanged(); } }

    private void LoadEditFromSelected()
    {
        var k = _selectedKeyframe;
        if (k == null) return;
        EditLabel = k.Label;
        EditTimeMs = k.TimeMs.ToString();
        EditPosX = k.Position.X.ToString("F2");
        EditPosY = k.Position.Y.ToString("F2");
        EditPosZ = k.Position.Z.ToString("F2");
        EditLookX = k.LookDirection.X.ToString("F2");
        EditLookY = k.LookDirection.Y.ToString("F2");
        EditLookZ = k.LookDirection.Z.ToString("F2");
        EditFov = k.FieldOfView.HasValue ? k.FieldOfView.Value.ToString("F1") : "";
        EditEasing = k.Easing;
    }

    /// <summary>可选缓动类型列表。</summary>
    public IReadOnlyList<EasingType> EasingOptions { get; }

    /// <summary>可选对局触发动作列表（自定义镜头绑定到该动作时自动播放）。</summary>
    public IReadOnlyList<GameAction> GameActionOptions { get; } = Enum.GetValues<GameAction>().ToList();

    /// <summary>把当前相机视角捕获为新关键帧并选中预览。</summary>
    public void AddKeyframeFromCurrent()
    {
        var kf = _camera?.AddKeyframeFromCurrent();
        if (kf != null) SelectedKeyframe = kf;
    }

    /// <summary>删除当前选中的关键帧。</summary>
    public void DeleteSelectedKeyframe() { if (_selectedKeyframe != null) _camera?.RemoveKeyframe(_selectedKeyframe); }

    /// <summary>应用对选中关键帧的编辑（从编辑缓冲写回）并跳转到该帧预览。</summary>
    public void ApplyKeyframeEdit()
    {
        var k = _selectedKeyframe;
        if (k == null || _camera == null) return;

        k.Label = EditLabel;
        if (int.TryParse(EditTimeMs, out var t)) k.TimeMs = Math.Max(0, t);

        double px = k.Position.X, py = k.Position.Y, pz = k.Position.Z;
        if (double.TryParse(EditPosX, out var vx)) px = vx;
        if (double.TryParse(EditPosY, out var vy)) py = vy;
        if (double.TryParse(EditPosZ, out var vz)) pz = vz;
        k.Position = new System.Windows.Media.Media3D.Point3D(px, py, pz);

        double lx = k.LookDirection.X, ly = k.LookDirection.Y, lz = k.LookDirection.Z;
        if (double.TryParse(EditLookX, out var dx)) lx = dx;
        if (double.TryParse(EditLookY, out var dy)) ly = dy;
        if (double.TryParse(EditLookZ, out var dz)) lz = dz;
        k.LookDirection = new System.Windows.Media.Media3D.Vector3D(lx, ly, lz);

        k.FieldOfView = TryParseFinite(EditFov, out var fov) && fov is > 0 and < 180 ? fov : null;
        k.Easing = EditEasing;

        _camera.NotifyKeyframesChanged();
        _camera.Seek(k.TimeMs);
    }

    /// <summary>提交时间轴拖动结果，一次完成时间修改、重排序、表单刷新与定位。</summary>
    public void CommitKeyframeTime(CameraKeyframe keyframe, int timeMs)
    {
        if (_camera == null || !_camera.Timeline.Keyframes.Contains(keyframe)) return;
        SelectedKeyframe = keyframe;
        keyframe.TimeMs = Math.Max(0, timeMs);
        _camera.NotifyKeyframesChanged();
        _camera.Seek(keyframe.TimeMs);
        EditTimeMs = keyframe.TimeMs.ToString();
    }

    /// <summary>跳转到选中关键帧所在时间。</summary>
    public void SeekToSelectedKeyframe() { if (_selectedKeyframe != null) _camera?.Seek(_selectedKeyframe.TimeMs); }

    /// <summary>移动选中关键帧顺序（交换相邻时间）。</summary>
    public void MoveSelectedKeyframe(bool up)
    {
        if (_camera == null || _selectedKeyframe == null) return;
        var list = _camera.Timeline.Keyframes;
        int idx = list.IndexOf(_selectedKeyframe);
        int swapWith = up ? idx - 1 : idx + 1;
        if (swapWith < 0 || swapWith >= list.Count) return;
        var other = list[swapWith];
        (_selectedKeyframe.TimeMs, other.TimeMs) = (other.TimeMs, _selectedKeyframe.TimeMs);
        _camera.NotifyKeyframesChanged();
        _camera.Seek(_selectedKeyframe.TimeMs);
    }

    /// <summary>清空所有关键帧。</summary>
    public void ClearKeyframes() => _camera?.ClearKeyframes();

    // ======== 路径持久化（新） ========

    /// <summary>已保存路径名列表。</summary>
    public ObservableCollection<string> SavedPaths { get; }

    /// <summary>选中的已保存路径名。</summary>
    public string? SelectedSavedPath { get => _selectedSavedPath; set { _selectedSavedPath = value; OnPropertyChanged(); } }

    /// <summary>保存 / 另存为时使用的路径名。</summary>
    public string PathName { get => _pathName; set { _pathName = value; OnPropertyChanged(); } }

    /// <summary>保存当前时间轴为命名路径。</summary>
    public void SaveCurrentPath()
    {
        if (string.IsNullOrWhiteSpace(_pathName)) return;
        _camera?.SavePath(_pathName.Trim());
        RefreshSavedPaths();
    }

    /// <summary>加载选中的已保存路径。</summary>
    public void LoadSelectedPath() { if (_selectedSavedPath != null) _camera?.LoadPath(_selectedSavedPath); }

    /// <summary>删除选中的已保存路径。</summary>
    public void DeleteSelectedPath()
    {
        if (_selectedSavedPath != null) { _camera?.DeletePath(_selectedSavedPath); RefreshSavedPaths(); }
    }

    private void RefreshSavedPaths()
    {
        if (_camera == null) return;
        SavedPaths.Clear();
        foreach (var p in _camera.ListSavedPaths()) SavedPaths.Add(p);
    }

    // ======== 前台输出窗口（新） ========

    /// <summary>3D 前台输出窗口是否已打开。</summary>
    public bool IsOutputWindowOpen
    {
        get => _isOutputWindowOpen;
        set { _isOutputWindowOpen = value; OnPropertyChanged(); OnPropertyChanged(nameof(OutputWindowButtonLabel)); }
    }

    /// <summary>输出窗口开关按钮文本。</summary>
    public string OutputWindowButtonLabel => IsOutputWindowOpen ? "关闭 3D 输出窗口" : "打开 3D 输出窗口";

    /// <summary>切换 3D 输出窗口显示（独立无边框窗口，不随页面切换销毁）。</summary>
    public void ToggleOutputWindow()
    {
        if (_outputWindow == null) return;
        _outputWindow.Toggle();
        IsOutputWindowOpen = _outputWindow.IsOpen;
    }

    private double _outputWindowWidth = 960;
    private double _outputWindowHeight = 540;

    /// <summary>3D 输出窗口宽度，可无极调节，实时生效。</summary>
    public double OutputWindowWidth
    {
        get => _outputWindowWidth;
        set
        {
            if (Math.Abs(_outputWindowWidth - value) < 0.5) return;
            _outputWindowWidth = value;
            OnPropertyChanged();
            _outputWindow?.SetSize(_outputWindowWidth, _outputWindowHeight);
        }
    }

    /// <summary>3D 输出窗口高度，可无极调节，实时生效。</summary>
    public double OutputWindowHeight
    {
        get => _outputWindowHeight;
        set
        {
            if (Math.Abs(_outputWindowHeight - value) < 0.5) return;
            _outputWindowHeight = value;
            OnPropertyChanged();
            _outputWindow?.SetSize(_outputWindowWidth, _outputWindowHeight);
        }
    }

    /// <summary>从输出窗口宿主同步真实的显示状态（页面加载时调用）。</summary>
    public void RefreshOutputWindowState()
    {
        if (_outputWindow == null) return;
        IsOutputWindowOpen = _outputWindow.IsOpen;
    }

    // ======== 服务事件处理 ========

    private void OnCameraStateChanged(object? sender, CameraState state)
    {
        Application.Current?.Dispatcher.Invoke(() =>
        {
            UpdateCameraText(state);
            UpdateCameraEditBuffer(state);
            CameraStateChanged?.Invoke(this, state);
            OnPropertyChanged(nameof(PlaybackTimeMs));
            OnPropertyChanged(nameof(IsPlaying));
            OnPropertyChanged(nameof(PlayButtonLabel));
        });
    }

    private void OnTimelineChanged(object? sender, EventArgs e)
    {
        Application.Current?.Dispatcher.Invoke(() =>
        {
            _isLooping = _camera?.Timeline.Loop ?? _isLooping;
            RebuildKeyframes();
            OnPropertyChanged(nameof(PlaybackTotalMs));
            OnPropertyChanged(nameof(PlaybackTimeMs));
            OnPropertyChanged(nameof(IsLooping));
        });
    }

    private void OnPlaybackStateChanged(object? sender, EventArgs e)
    {
        Application.Current?.Dispatcher.Invoke(() =>
        {
            OnPropertyChanged(nameof(IsPlaying));
            OnPropertyChanged(nameof(PlayButtonLabel));
            OnPropertyChanged(nameof(PlaybackTimeMs));
        });
    }

    private void UpdateCameraText(CameraState s)
    {
        CameraPositionText = $"({s.Position.X:F1}, {s.Position.Y:F1}, {s.Position.Z:F1})";
        CameraFovText = $"{s.FieldOfView:F0}°";
        CameraModeText = _camera?.Mode == CameraControlMode.Path ? "路径播放" : "自由机位";
    }

    private void RebuildKeyframes()
    {
        if (_camera == null) return;
        var keep = _selectedKeyframe;
        _isRebuildingKeyframes = true;
        Keyframes.Clear();
        foreach (var k in _camera.Timeline.Keyframes) Keyframes.Add(k);
        if (keep != null && Keyframes.Contains(keep)) SelectedKeyframe = keep;
        else SelectedKeyframe = Keyframes.FirstOrDefault();
        _isRebuildingKeyframes = false;
    }

    /// <inheritdoc/>
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>触发属性变更通知。</summary>
    protected void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_camera != null)
        {
            _camera.CameraStateChanged -= OnCameraStateChanged;
            _camera.TimelineChanged -= OnTimelineChanged;
            _camera.PlaybackStateChanged -= OnPlaybackStateChanged;
            _camera.ShotsChanged -= OnCameraShotsChanged;
        }
        if (_characters != null)
        {
            _characters.SlotModelChanged -= OnSlotModelChanged;
            _characters.SlotTransformsChanged -= OnSlotTransformsChanged;
            _characters.CalibrationStateChanged -= OnCalibrationStateChanged;
        }
        if (_sky != null) _sky.Changed -= OnSkyChanged;
        GC.SuppressFinalize(this);
    }

    // ======== 多机位镜头 ========

    /// <summary>已保存的镜头列表。</summary>
    public ObservableCollection<CameraShot> CameraShots { get; } = [];

    /// <summary>当前选中的镜头。</summary>
    public CameraShot? SelectedCameraShot
    {
        get => _selectedCameraShot;
        set
        {
            if (ReferenceEquals(_selectedCameraShot, value)) return;
            _selectedCameraShot = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasSelectedCameraShot));
            OnPropertyChanged(nameof(ShotPositionX));
            OnPropertyChanged(nameof(ShotPositionY));
            OnPropertyChanged(nameof(ShotPositionZ));
            OnPropertyChanged(nameof(ShotFieldOfView));
            OnPropertyChanged(nameof(UseShotKeyframes));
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
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanEditShotEffects));
            SaveSelectedCameraShot();
        }
    }

    /// <summary>关键帧模式下是否允编辑运镜效果。</summary>
    public bool CanEditShotEffects => !(_selectedCameraShot?.UseKeyframes ?? false);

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

    /// <summary>是否有选中的镜头。</summary>
    public bool HasSelectedCameraShot => _selectedCameraShot != null;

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
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasSelectedShotEffect));
        }
    }

    /// <summary>是否有选中的运镜效果。</summary>
    public bool HasSelectedShotEffect => _selectedShotEffect != null;

    /// <summary>镜头起始机位 X 坐标。</summary>
    public double ShotPositionX
    {
        get => _selectedCameraShot?.Position.X ?? 0;
        set => SetShotPosition(x: value);
    }

    /// <summary>镜头起始机位 Y 坐标。</summary>
    public double ShotPositionY
    {
        get => _selectedCameraShot?.Position.Y ?? 0;
        set => SetShotPosition(y: value);
    }

    /// <summary>镜头起始机位 Z 坐标。</summary>
    public double ShotPositionZ
    {
        get => _selectedCameraShot?.Position.Z ?? 0;
        set => SetShotPosition(z: value);
    }

    /// <summary>镜头起始视场角。</summary>
    public double ShotFieldOfView
    {
        get => _selectedCameraShot?.FieldOfView ?? 60;
        set
        {
            if (_selectedCameraShot == null || !double.IsFinite(value)) return;
            _selectedCameraShot.FieldOfView = Math.Clamp(value, 5, 150);
            OnPropertyChanged();
        }
    }

    private void SetShotPosition(double? x = null, double? y = null, double? z = null)
    {
        if (_selectedCameraShot == null) return;
        var p = _selectedCameraShot.Position;
        var nx = x ?? p.X;
        var ny = y ?? p.Y;
        var nz = z ?? p.Z;
        if (!double.IsFinite(nx) || !double.IsFinite(ny) || !double.IsFinite(nz)) return;
        _selectedCameraShot.Position = new Point3D(nx, ny, nz);
        OnPropertyChanged(nameof(ShotPositionX));
        OnPropertyChanged(nameof(ShotPositionY));
        OnPropertyChanged(nameof(ShotPositionZ));
    }

    private void RefreshShotEffects()
    {
        var selectedId = _selectedShotEffect?.Id;
        ShotEffects.Clear();
        if (_selectedCameraShot != null)
        {
            // 没有运镜效果时补一个默认动画：否则「动画」下拉绑定的源对象为 null，
            // 用户选了类型也写不进镜头，激活后会被判定为无动画而静止不动。
            if (_selectedCameraShot.Effects.Count == 0 && !_selectedCameraShot.UseKeyframes)
                _selectedCameraShot.Effects.Add(new CameraShotEffect());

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
        _camera.UpdateShotStartFromCurrent(_selectedCameraShot);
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
    public IReadOnlyList<ShotMotionOption> ShotMotionOptions { get; } =
    [
        new(CameraShotMotion.None, "无（静止）"),
        new(CameraShotMotion.Dolly, "位移（推拉）"),
        new(CameraShotMotion.Orbit, "旋转（环绕）"),
        new(CameraShotMotion.Zoom, "缩放（变焦）"),
        new(CameraShotMotion.Pan, "固定旋转（摇镜）")
    ];

    /// <summary>把当前机位保存为新镜头。</summary>
    public void CaptureCameraShot()
    {
        if (_camera == null) return;
        var shot = _camera.AddShotFromCurrent(ShotName);
        RefreshCameraShots();
        SelectedCameraShot = CameraShots.FirstOrDefault(s => s.Id == shot.Id);
    }

    /// <summary>切换到选中镜头并播放其运镜动画。</summary>
    public void ActivateSelectedCameraShot()
    {
        if (_camera == null || SelectedCameraShot == null) return;
        // 用户手动点击自定义镜头：视为「接管」运镜，5s 内无操作再由预设运镜接管。
        _camera.ActivateShot(SelectedCameraShot, userInitiated: true);
    }

    /// <summary>停止当前镜头的运镜。</summary>
    public void StopCameraShot() => _camera?.StopShot();

    /// <summary>删除选中镜头。</summary>
    public void DeleteSelectedCameraShot()
    {
        if (_camera == null || SelectedCameraShot == null) return;
        _camera.RemoveShot(SelectedCameraShot);
        RefreshCameraShots();
        SelectedCameraShot = CameraShots.FirstOrDefault();
    }

    /// <summary>把选中镜头的参数（名称 / 运镜 / 时长 / 幅度 / 缓动 / 循环）保存到磁盘。</summary>
    public void SaveSelectedCameraShot() => _camera?.NotifyShotChanged();

    private void RefreshCameraShots()
    {
        if (_camera == null) return;
        var selectedId = SelectedCameraShot?.Id;
        CameraShots.Clear();
        foreach (var shot in _camera.Shots) CameraShots.Add(shot);
        SelectedCameraShot = CameraShots.FirstOrDefault(s => s.Id == selectedId)
                             ?? CameraShots.FirstOrDefault();
    }

    private void OnCameraShotsChanged(object? sender, EventArgs e)
    {
        if (_camera == null) return;
        var ids = _camera.Shots.Select(s => s.Id).ToList();
        if (ids.Count == CameraShots.Count &&
            ids.Select((id, i) => CameraShots[i].Id == id).All(x => x))
            return;
        RefreshCameraShots();
    }

    // ======== 灯光设置 ========

    /// <summary>共享灯光设置服务（供 View 订阅变化并重建灯光）。</summary>
    public Scene3DLightingService? Lighting => _lighting;

    // ======== 天空贴图 ========

    /// <summary>共享天空贴图设置服务（供 View 订阅变化并更新背景）。</summary>
    public Scene3DSkyService? Sky => _sky;

    /// <summary>当前天空贴图文件名；未设置时为提示文本。</summary>
    public string SkyImageName
    {
        get
        {
            var path = _sky?.ImagePath;
            return string.IsNullOrWhiteSpace(path) ? "未设置天空贴图" : Path.GetFileName(path);
        }
    }

    private void OnSkyChanged(object? sender, EventArgs e) => OnPropertyChanged(nameof(SkyImageName));

    /// <summary>环境光强度。</summary>
    public double LightAmbient
    {
        get => _lightAmbient;
        set { _lightAmbient = value; OnPropertyChanged(); PushLighting(); }
    }

    /// <summary>主光强度。</summary>
    public double LightKey
    {
        get => _lightKey;
        set { _lightKey = value; OnPropertyChanged(); PushLighting(); }
    }

    /// <summary>补光强度。</summary>
    public double LightFill
    {
        get => _lightFill;
        set { _lightFill = value; OnPropertyChanged(); PushLighting(); }
    }

    /// <summary>轮廓光强度。</summary>
    public double LightRim
    {
        get => _lightRim;
        set { _lightRim = value; OnPropertyChanged(); PushLighting(); }
    }

    /// <summary>舞台点光强度。</summary>
    public double LightSpot
    {
        get => _lightSpot;
        set { _lightSpot = value; OnPropertyChanged(); PushLighting(); }
    }

    /// <summary>色温：-1 偏冷，0 默认，+1 偏暖。</summary>
    public double LightWarmth
    {
        get => _lightWarmth;
        set { _lightWarmth = value; OnPropertyChanged(); PushLighting(); }
    }

    /// <summary>恢复默认灯光。</summary>
    public void ResetLighting()
    {
        _lightAmbient = 1;
        _lightKey = 1;
        _lightFill = 1;
        _lightRim = 1;
        _lightSpot = 1;
        _lightWarmth = 0;
        OnPropertyChanged(nameof(LightAmbient));
        OnPropertyChanged(nameof(LightKey));
        OnPropertyChanged(nameof(LightFill));
        OnPropertyChanged(nameof(LightRim));
        OnPropertyChanged(nameof(LightSpot));
        OnPropertyChanged(nameof(LightWarmth));
        PushLighting();
    }

    private void PushLighting()
    {
        _lighting?.Update(new Scene3DLightingSettings
        {
            Ambient = _lightAmbient,
            Key = _lightKey,
            Fill = _lightFill,
            Rim = _lightRim,
            Spot = _lightSpot,
            Warmth = _lightWarmth
        });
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
            if (!string.IsNullOrEmpty(state.Error)) return state.Error;
            return state.IsLoaded ? state.ModelName : "未选择";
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
