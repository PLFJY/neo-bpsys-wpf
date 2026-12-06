using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Input;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using neo_bpsys_wpf.Core;
using neo_bpsys_wpf.Core.Abstractions.Services;
using neo_bpsys_wpf.Core.Enums;
using neo_bpsys_wpf.Core.Events;
using neo_bpsys_wpf.Core.Models.Scene3D;

namespace neo_bpsys_wpf.Services.Scene3D;

/// <summary>
/// 对局引导运镜：
/// <list type="bullet">
/// <item>BP 选出求生 1-4 / 监管者时，自动播放对应关键帧运镜（SineInOut，默认 10000ms）；</item>
/// <item>等待 / 空闲时，从预设运镜池中随机轮播；</item>
/// <item>播放默认运镜时，用户手动切换自定义镜头 / 自由操控即「接管」，超过 5s 未操作则预设运镜从起点重新接管；</item>
/// <item>对局进入「选择区域及以后」（优先用 SmartBP 识别阶段，未启用时回退到引导结束）时，停止所有运镜自动切换；</item>
/// <item>自定义镜头可设置触发动作：对局引导到达该动作时自动播放；</item>
/// <item>更换场景后自动禁用并常驻提示，待用户在编辑器里调整任一预设关键帧参数并应用后恢复；</item>
/// <item>所有开关、时长与预设保存在 %AppData%/Scene3D/guide_camera.json，可自定义播放时机与位置。</item>
/// </list>
/// </summary>
public sealed class Scene3DGuideCameraService : INotifyPropertyChanged
{
    private readonly Scene3DCameraService _camera;
    private readonly Scene3DCharacterService _characters;
    private readonly Scene3DContentService _sceneContent;
    private readonly IGameGuidanceService _guidance;
    private readonly Scene3DModelPackageService _modelPackages;
    private readonly ISmartBpLivePhaseProvider? _phaseProvider;
    private readonly Dispatcher _dispatcher;

    private readonly Dictionary<Scene3DCharacterSlot, string> _lastModelNames = new();
    private readonly DispatcherTimer _idleTimer;
    private readonly DispatcherTimer _takeoverTimer;
    private readonly Random _rng = new();

    private bool _enabled;
    private bool _idleEnabled;
    private int _idleDelayMs;
    private int _pickDurationMs;
    private int _idleDurationMs;
    private int _takeoverTimeoutMs = 5000;

    private bool _moveActive;
    private int _lastIdleIndex = -1;
    private bool _disabledByScene;
    private bool _userTakenOver;
    private bool _autoSwitchingPaused;
    private bool _guidanceWasStarted;
    private bool _showHint;
    private GuideClipEditModel? _directEditClip;
    private bool _directEditStart;
    private DateTime _startupGraceUntil = DateTime.UtcNow.AddSeconds(3);

    private List<GuideClip> _pickClips = [];
    private List<GuideClip> _idleClips = [];

    /// <summary>SmartBP 阶段中代表「选择区域及以后」的集合（命中即停止运镜自动切换）。</summary>
    private static readonly HashSet<string> AreaSelectionAndLaterPhases = new(StringComparer.Ordinal)
    {
        "即将进入区域选择", "区域选择", "求生者选择区域中", "监管者选择区域中",
        "等待游戏开始", "加载中", "对局中"
    };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    /// <summary>初始化服务：加载配置、快照当前角色、订阅选角 / 场景 / 相机 / 引导 / 阶段事件。</summary>
    public Scene3DGuideCameraService(
        Scene3DCameraService camera,
        Scene3DCharacterService characters,
        Scene3DContentService sceneContent,
        IGameGuidanceService guidance,
        Scene3DModelPackageService modelPackages,
        ISmartBpLivePhaseProvider? phaseProvider = null)
    {
        _camera = camera;
        _characters = characters;
        _sceneContent = sceneContent;
        _guidance = guidance;
        _modelPackages = modelPackages;
        _phaseProvider = phaseProvider;
        _dispatcher = Dispatcher.CurrentDispatcher;

        _idleTimer = new DispatcherTimer(DispatcherPriority.Background);
        _idleTimer.Tick += OnIdleTick;
        _takeoverTimer = new DispatcherTimer(DispatcherPriority.Background);
        _takeoverTimer.Tick += OnTakeoverTick;

        ApplyClipEditCommand = new DelegateCommand(ApplyClipEdit);
        EditClipStartCommand = new DelegateCommand(p => ToggleDirectClipEdit(p, true));
        EditClipEndCommand = new DelegateCommand(p => ToggleDirectClipEdit(p, false));

        LoadConfig();
        BuildEditors();

        // 快照当前已加载角色，避免启动 / 换局时的批量加载误触发选角动画。
        foreach (var slot in Enum.GetValues<Scene3DCharacterSlot>())
            _lastModelNames[slot] = _characters.GetSlot(slot).ModelName ?? "";

        _characters.SlotModelChanged += OnSlotModelChanged;
        _sceneContent.SceneChanged += OnSceneChanged;
        _camera.CameraControlTakenOver += OnCameraControlTakenOver;
        _camera.CameraStateChanged += OnDirectEditCameraStateChanged;
        _guidance.GuidanceStepChanged += OnGuidanceStepChanged;
        _guidance.GuidanceStateChanged += OnGuidanceStateChanged;
        if (_phaseProvider != null)
            _phaseProvider.PhaseChanged += OnPhaseChanged;

        RecomputePaused();
        if (CanAutoPlay) ScheduleIdle();
    }

    /// <inheritdoc/>
    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private void RunOnUi(Action a)
    {
        if (_dispatcher.CheckAccess()) a();
        else _dispatcher.InvokeAsync(a);
    }

    // ============ 可绑定设置 ============

    /// <summary>是否启用对局引导运镜。</summary>
    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (_enabled == value) return;
            _enabled = value;
            // 用户手动启用后，清掉「场景切换禁用」标记与提示。
            if (value)
            {
                _disabledByScene = false;
                ShowSceneRecalibrationHint = false;
            }
            SaveConfig();
            OnPropertyChanged();
            if (value)
            {
                RecomputePaused();
                if (CanAutoPlay) ScheduleIdle();
            }
            else StopEverything();
        }
    }

    /// <summary>等待 / 空闲时是否随机轮播运镜。</summary>
    public bool IdleEnabled
    {
        get => _idleEnabled;
        set
        {
            if (_idleEnabled == value) return;
            _idleEnabled = value;
            SaveConfig();
            OnPropertyChanged();
            if (_enabled)
            {
                if (value && CanAutoPlay) ScheduleIdle(); else StopIdle();
            }
        }
    }

    /// <summary>空闲多久（毫秒）后开始播放下一段随机运镜。</summary>
    public int IdleDelayMs
    {
        get => _idleDelayMs;
        set
        {
            var v = Math.Clamp(value, 500, 600000);
            if (_idleDelayMs == v) return;
            _idleDelayMs = v;
            SaveConfig();
            OnPropertyChanged();
        }
    }

    /// <summary>选角运镜播放时长（毫秒）。</summary>
    public int PickDurationMs
    {
        get => _pickDurationMs;
        set
        {
            var v = Math.Clamp(value, 100, 30000);
            if (_pickDurationMs == v) return;
            _pickDurationMs = v;
            SaveConfig();
            OnPropertyChanged();
        }
    }

    /// <summary>空闲随机运镜每段播放时长（毫秒）。</summary>
    public int IdleDurationMs
    {
        get => _idleDurationMs;
        set
        {
            var v = Math.Clamp(value, 100, 30000);
            if (_idleDurationMs == v) return;
            _idleDurationMs = v;
            SaveConfig();
            OnPropertyChanged();
        }
    }

    /// <summary>用户接管后，多少毫秒无操作则预设运镜重新接管。</summary>
    public int TakeoverTimeoutMs
    {
        get => _takeoverTimeoutMs;
        set
        {
            var v = Math.Clamp(value, 1000, 600000);
            if (_takeoverTimeoutMs == v) return;
            _takeoverTimeoutMs = v;
            SaveConfig();
            OnPropertyChanged();
        }
    }

    /// <summary>是否处于「用户已手动接管」状态（接管期间暂停预设自动轮播）。</summary>
    public bool IsUserTakenOver => _userTakenOver;

    /// <summary>是否已停止所有运镜自动切换（对局进入选择区域及以后）。</summary>
    public bool IsAutoSwitchingPaused => _autoSwitchingPaused;

    /// <summary>是否显示「更换场景后需重新校准预设位置」的常驻提示。</summary>
    public bool ShowSceneRecalibrationHint
    {
        get => _showHint;
        private set
        {
            if (_showHint == value) return;
            _showHint = value;
            OnPropertyChanged();
        }
    }

    /// <summary>选角预设运镜的可编辑项（绑定到右侧面板）。</summary>
    public ObservableCollection<GuideClipEditModel> PickClipEditors { get; } = new();

    /// <summary>等待随机运镜的可编辑项（绑定到右侧面板）。</summary>
    public ObservableCollection<GuideClipEditModel> IdleClipEditors { get; } = new();

    /// <summary>应用某个预设运镜的参数编辑（CommandParameter 为 <see cref="GuideClipEditModel"/>）。</summary>
    public ICommand ApplyClipEditCommand { get; }

    /// <summary>开始/结束用 WASD、QE、鼠标直接编辑预设起点。</summary>
    public ICommand EditClipStartCommand { get; }

    /// <summary>开始/结束用 WASD、QE、鼠标直接编辑预设终点。</summary>
    public ICommand EditClipEndCommand { get; }

    /// <summary>是否正在通过视口直接编辑预设关键帧。</summary>
    public bool IsDirectClipEditing => _directEditClip != null;

    /// <summary>当前直接编辑的预设与端点说明。</summary>
    public string DirectClipEditDescription => _directEditClip == null
        ? string.Empty
        : $"正在编辑：{_directEditClip.Label} · {(_directEditStart ? "起点" : "终点")}";

    private bool CanAutoPlay => _modelPackages.IsReady && _enabled && !_disabledByScene && !_autoSwitchingPaused && !_userTakenOver && _directEditClip == null;

    /// <summary>功能开关或模型包状态变化后，重新计算自动运镜状态。</summary>
    public void RefreshFeatureState()
    {
        if (!CanAutoPlay)
        {
            StopEverything();
            return;
        }
        RecomputePaused();
        if (CanAutoPlay) ScheduleIdle();
    }

    // ============ 事件处理 ============

    private void OnSlotModelChanged(object? sender, Scene3DCharacterSlot slot)
    {
        RunOnUi(() =>
        {
            var state = _characters.GetSlot(slot);
            var name = state.ModelName ?? "";
            var prev = _lastModelNames.TryGetValue(slot, out var p) ? p : "";
            _lastModelNames[slot] = name;

            // 启动宽限期：忽略进入页面时的批量加载。
            if (DateTime.UtcNow < _startupGraceUntil) return;
            if (string.IsNullOrEmpty(name) || name == prev) return;
            if (!_modelPackages.IsReady || !_enabled || _disabledByScene || _autoSwitchingPaused || _directEditClip != null) return;
            if (!TryGetPickClip(slot, out var clip)) return;

            // 选角事件是引导动作：清除接管状态并从预设起点播放。
            _userTakenOver = false;
            OnPropertyChanged(nameof(IsUserTakenOver));
            StopTakeoverTimer();
            StopIdle();
            _camera.StopGuideMove();
            _moveActive = true;
            _camera.PlayGuideMove(clip.From, clip.To, _pickDurationMs, OnMoveCompleted);
        });
    }

    private void OnSceneChanged(object? sender, System.EventArgs e)
    {
        // 更换场景后预设位置可能不再匹配：禁用并常驻提示，待用户手动调整预设后恢复。
        _disabledByScene = true;
        ShowSceneRecalibrationHint = true;
        EndDirectClipEdit();
        if (_enabled)
        {
            _enabled = false;
            OnPropertyChanged(nameof(Enabled));
        }
        SaveConfig();
        StopEverything();
    }

    private void OnCameraControlTakenOver(object? sender, System.EventArgs e)
    {
        RunOnUi(() =>
        {
            if (_directEditClip != null)
            {
                StopIdle();
                StopTakeoverTimer();
                return;
            }
            // 用户手动切换自定义镜头或自由操控：接管，暂停预设自动轮播，5s 后恢复。
            _userTakenOver = true;
            OnPropertyChanged(nameof(IsUserTakenOver));
            StopIdle();
            RestartTakeoverTimer();
        });
    }

    private void OnDirectEditCameraStateChanged(object? sender, CameraState state)
    {
        if (_directEditClip == null) return;
        RunOnUi(() =>
        {
            var clip = _directEditClip;
            if (clip == null) return;
            var pose = FromState(state);
            if (_directEditStart)
            {
                clip.Sx = pose.X; clip.Sy = pose.Y; clip.Sz = pose.Z;
                clip.Syaw = pose.Yaw; clip.Spitch = pose.Pitch; clip.Sfov = pose.Fov;
            }
            else
            {
                clip.Ex = pose.X; clip.Ey = pose.Y; clip.Ez = pose.Z;
                clip.Eyaw = pose.Yaw; clip.Epitch = pose.Pitch; clip.Efov = pose.Fov;
            }
        });
    }

    private void OnGuidanceStepChanged(object? sender, GameGuidanceStepChangedEventArgs e)
    {
        RunOnUi(() =>
        {
            _guidanceWasStarted = true;
            RecomputePaused();
            TryActivateTriggeredShot(e.Action);
        });
    }

    private void OnGuidanceStateChanged(object? sender, GameGuidanceStateChangedEventArgs e)
    {
        RunOnUi(() =>
        {
            if (e.IsStarted) _guidanceWasStarted = true;
            RecomputePaused();
        });
    }

    private void OnPhaseChanged(object? sender, string? phase)
    {
        // SmartBP 识别循环在后台线程触发，需切回 UI 线程操作运镜。
        RunOnUi(RecomputePaused);
    }

    private void OnIdleTick(object? sender, System.EventArgs e)
    {
        StopIdle();
        if (!CanAutoPlay) return;
        if (_moveActive) { ScheduleIdle(); return; }
        PlayRandomIdle();
    }

    private void OnTakeoverTick(object? sender, System.EventArgs e)
    {
        _takeoverTimer.Stop();
        _userTakenOver = false;
        OnPropertyChanged(nameof(IsUserTakenOver));
        if (CanAutoPlay) PlayRandomIdle();
    }

    private void OnMoveCompleted()
    {
        _moveActive = false;
        if (CanAutoPlay) ScheduleIdle();
    }

    // ============ 核心逻辑 ============

    /// <summary>根据 SmartBP 阶段 / 引导状态，重新计算是否应停止运镜自动切换。</summary>
    private void RecomputePaused()
    {
        bool paused;
        var phase = _phaseProvider?.CurrentPhase;
        if (!string.IsNullOrEmpty(phase))
        {
            // 优先使用 SmartBP 识别到的阶段。
            paused = AreaSelectionAndLaterPhases.Contains(phase);
        }
        else
        {
            // 回退：引导结束（到达最后一步或启动后又停止）即视为进入选择区域及以后。
            var snap = _guidance.GetRuntimeSnapshot();
            paused = snap.CurrentAction == GameAction.EndGuidance
                     || (_guidanceWasStarted && !_guidance.IsGuidanceStarted);
        }

        if (_autoSwitchingPaused == paused) return;
        _autoSwitchingPaused = paused;
        OnPropertyChanged(nameof(IsAutoSwitchingPaused));
        if (paused) StopEverything();
        else if (CanAutoPlay) ScheduleIdle();
    }

    /// <summary>引导到达某个动作时，若有自定义镜头设置了该触发动作则自动播放。</summary>
    private void TryActivateTriggeredShot(GameAction action)
    {
        if (action == GameAction.None) return;
        if (!CanAutoPlay) return;
        var shot = _camera.Shots.FirstOrDefault(s => s.TriggerAction == action);
        if (shot == null) return;

        _userTakenOver = false;
        OnPropertyChanged(nameof(IsUserTakenOver));
        StopTakeoverTimer();
        StopIdle();
        _camera.ActivateShot(shot, userInitiated: false);
    }

    private void PlayRandomIdle()
    {
        if (!CanAutoPlay || _moveActive) return;
        if (DateTime.UtcNow < _startupGraceUntil) { ScheduleIdle(); return; }
        if (_idleClips.Count == 0) return;

        // 随机选一段，尽量不与上一段相同。
        var index = _rng.Next(_idleClips.Count);
        if (_idleClips.Count > 1 && index == _lastIdleIndex)
            index = (index + 1) % _idleClips.Count;
        _lastIdleIndex = index;
        var clip = _idleClips[index];

        StopIdle();
        _moveActive = true;
        _camera.PlayGuideMove(clip.From, clip.To, _idleDurationMs, OnMoveCompleted);
    }

    private bool TryGetPickClip(Scene3DCharacterSlot slot, out GuideClip clip)
    {
        var index = slot switch
        {
            Scene3DCharacterSlot.Survivor1 => 0,
            Scene3DCharacterSlot.Survivor2 => 1,
            Scene3DCharacterSlot.Survivor3 => 2,
            Scene3DCharacterSlot.Survivor4 => 3,
            Scene3DCharacterSlot.Hunter => 4,
            _ => -1
        };
        if (index >= 0 && index < _pickClips.Count)
        {
            clip = _pickClips[index];
            return true;
        }
        clip = default;
        return false;
    }

    private void ScheduleIdle()
    {
        if (!CanAutoPlay || !_idleEnabled) { StopIdle(); return; }
        _idleTimer.Stop();
        _idleTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(100, _idleDelayMs));
        _idleTimer.Start();
    }

    private void StopIdle() => _idleTimer.Stop();

    private void RestartTakeoverTimer()
    {
        _takeoverTimer.Stop();
        _takeoverTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(1000, _takeoverTimeoutMs));
        _takeoverTimer.Start();
    }

    private void StopTakeoverTimer() => _takeoverTimer.Stop();

    private void StopEverything()
    {
        StopIdle();
        StopTakeoverTimer();
        _camera.StopGuideMove();
        _moveActive = false;
    }

    /// <summary>切换到视口直接编辑某个预设端点；再次点击同一端点则结束编辑。</summary>
    private void ToggleDirectClipEdit(object? parameter, bool start)
    {
        if (parameter is not GuideClipEditModel m) return;
        if (ReferenceEquals(_directEditClip, m) && _directEditStart == start)
        {
            EndDirectClipEdit();
            return;
        }

        if (_directEditClip != null)
        {
            _directEditClip.IsEditingStart = false;
            _directEditClip.IsEditingEnd = false;
        }

        _directEditClip = m;
        _directEditStart = start;
        m.IsEditingStart = start;
        m.IsEditingEnd = !start;
        OnPropertyChanged(nameof(IsDirectClipEditing));
        OnPropertyChanged(nameof(DirectClipEditDescription));

        // 直接编辑期间禁止预设轮播和接管恢复；先把相机定位到待编辑端点。
        StopEverything();
        var state = start
            ? Pose(m.Sx, m.Sy, m.Sz, m.Syaw, m.Spitch, m.Sfov)
            : Pose(m.Ex, m.Ey, m.Ez, m.Eyaw, m.Epitch, m.Efov);
        _camera.SetFreeCamera(state);
        StopTakeoverTimer();
        if (_userTakenOver)
        {
            _userTakenOver = false;
            OnPropertyChanged(nameof(IsUserTakenOver));
        }
    }

    private void EndDirectClipEdit()
    {
        if (_directEditClip == null) return;
        _directEditClip.IsEditingStart = false;
        _directEditClip.IsEditingEnd = false;
        _directEditClip = null;
        OnPropertyChanged(nameof(IsDirectClipEditing));
        OnPropertyChanged(nameof(DirectClipEditDescription));
        StopTakeoverTimer();
        if (_userTakenOver)
        {
            _userTakenOver = false;
            OnPropertyChanged(nameof(IsUserTakenOver));
        }
        RecomputePaused();
        if (CanAutoPlay) ScheduleIdle();
    }

    /// <summary>应用某个预设运镜的参数编辑；若因换场景被禁用，则一并恢复启用。</summary>
    public void ApplyClipEdit(object? parameter)
    {
        if (parameter is not GuideClipEditModel m) return;
        var list = m.Category == "选角" ? _pickClips : _idleClips;
        if (m.Index < 0 || m.Index >= list.Count) return;

        list[m.Index] = new GuideClip(
            Pose(m.Sx, m.Sy, m.Sz, m.Syaw, m.Spitch, m.Sfov),
            Pose(m.Ex, m.Ey, m.Ez, m.Eyaw, m.Epitch, m.Efov));
        SaveConfig();
        if (ReferenceEquals(_directEditClip, m)) EndDirectClipEdit();

        if (_disabledByScene)
        {
            // 用户已手动调整预设关键帧位置：恢复启用并隐藏提示。
            _disabledByScene = false;
            ShowSceneRecalibrationHint = false;
            if (!_enabled)
            {
                _enabled = true;
                OnPropertyChanged(nameof(Enabled));
            }
            RecomputePaused();
            if (CanAutoPlay) ScheduleIdle();
        }
    }

    // ============ 编辑器集合构建 ============

    private void BuildEditors()
    {
        PickClipEditors.Clear();
        for (var i = 0; i < _pickClips.Count; i++)
            PickClipEditors.Add(MakeEditor("选角", i, _pickClips[i]));

        IdleClipEditors.Clear();
        for (var i = 0; i < _idleClips.Count; i++)
            IdleClipEditors.Add(MakeEditor("等待", i, _idleClips[i]));
    }

    private static GuideClipEditModel MakeEditor(string category, int index, GuideClip clip)
    {
        var f = FromState(clip.From);
        var t = FromState(clip.To);
        var label = category == "选角"
            ? (index < 4 ? $"求生{index + 1}选角" : "监管者选角")
            : $"等待运镜 {index + 1}";
        return new GuideClipEditModel(label, category, index,
            f.X, f.Y, f.Z, f.Yaw, f.Pitch, f.Fov,
            t.X, t.Y, t.Z, t.Yaw, t.Pitch, t.Fov);
    }

    // ============ 预设与持久化 ============

    private string ConfigPath => Path.Combine(AppConstants.AppDataPath, "Scene3D", "guide_camera.json");

    private void LoadConfig()
    {
        var def = DefaultConfig();
        GuideCameraConfig? cfg = null;
        try
        {
            if (File.Exists(ConfigPath))
                cfg = JsonSerializer.Deserialize<GuideCameraConfig>(File.ReadAllText(ConfigPath), JsonOptions);
        }
        catch
        {
            cfg = null;
        }

        cfg ??= def;
        _enabled = cfg.Enabled;
        _idleEnabled = cfg.IdleEnabled;
        _idleDelayMs = Math.Clamp(cfg.IdleDelayMs, 500, 600000);
        // 旧默认 2500/4000 迁移到新默认 10000（用户自定义值不受影响）。
        _pickDurationMs = cfg.PickDurationMs == 2500 ? 10000 : Math.Clamp(cfg.PickDurationMs, 100, 30000);
        _idleDurationMs = cfg.IdleDurationMs == 4000 ? 10000 : Math.Clamp(cfg.IdleDurationMs, 100, 30000);
        _takeoverTimeoutMs = Math.Clamp(cfg.TakeoverTimeoutMs == 0 ? 5000 : cfg.TakeoverTimeoutMs, 1000, 600000);
        _disabledByScene = cfg.DisabledByScene;
        // 提示框本身不持久化，启动时按「换场景禁用」标记恢复显示，避免重启后提示丢失。
        ShowSceneRecalibrationHint = _disabledByScene;
        _pickClips = (cfg.PickClips.Count > 0 ? cfg.PickClips : def.PickClips).Select(ToClip).ToList();
        _idleClips = (cfg.IdleClips.Count > 0 ? cfg.IdleClips : def.IdleClips).Select(ToClip).ToList();

        // 首次运行写出默认配置，便于用户自定义位置与播放时机。
        if (!File.Exists(ConfigPath)) SaveConfig();
    }

    private void SaveConfig()
    {
        try
        {
            var cfg = new GuideCameraConfig
            {
                Enabled = _enabled,
                IdleEnabled = _idleEnabled,
                IdleDelayMs = _idleDelayMs,
                PickDurationMs = _pickDurationMs,
                IdleDurationMs = _idleDurationMs,
                TakeoverTimeoutMs = _takeoverTimeoutMs,
                DisabledByScene = _disabledByScene,
                PickClips = _pickClips.Select(ToDto).ToList(),
                IdleClips = _idleClips.Select(ToDto).ToList()
            };
            var dir = Path.GetDirectoryName(ConfigPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(ConfigPath, JsonSerializer.Serialize(cfg, JsonOptions));
        }
        catch
        {
            // 持久化失败不影响运行时功能。
        }
    }

    /// <summary>把 (x,y,z, 偏航°, 俯仰°, 视场角) 换算成相机状态，与页面 yaw/pitch 定义一致。</summary>
    private static CameraState Pose(double x, double y, double z, double yawDeg, double pitchDeg, double fov)
    {
        var yaw = yawDeg * Math.PI / 180.0;
        var pitch = pitchDeg * Math.PI / 180.0;
        var cp = Math.Cos(pitch);
        var look = new Vector3D(-cp * Math.Sin(yaw), -Math.Sin(pitch), -cp * Math.Cos(yaw));
        if (look.LengthSquared < 1e-6) look = new Vector3D(0, 0, 1); else look.Normalize();
        return new CameraState
        {
            Position = new Point3D(x, y, z),
            LookDirection = look,
            UpDirection = new Vector3D(0, 1, 0),
            FieldOfView = fov
        };
    }

    private static (double X, double Y, double Z, double Yaw, double Pitch, double Fov) FromState(CameraState s)
    {
        var yaw = Math.Atan2(-s.LookDirection.X, -s.LookDirection.Z) * 180.0 / Math.PI;
        var pitch = Math.Asin(Math.Clamp(-s.LookDirection.Y, -1.0, 1.0)) * 180.0 / Math.PI;
        return (s.Position.X, s.Position.Y, s.Position.Z, yaw, pitch, s.FieldOfView);
    }

    private static GuideClip ToClip(GuideClipDto d) =>
        new(Pose(d.Sx, d.Sy, d.Sz, d.Syaw, d.Spitch, d.Sfov),
            Pose(d.Ex, d.Ey, d.Ez, d.Eyaw, d.Epitch, d.Efov));

    private static GuideClipDto ToDto(GuideClip c)
    {
        var f = FromState(c.From);
        var t = FromState(c.To);
        return new GuideClipDto(f.X, f.Y, f.Z, f.Yaw, f.Pitch, f.Fov, t.X, t.Y, t.Z, t.Yaw, t.Pitch, t.Fov);
    }

    private static GuideCameraConfig DefaultConfig()
    {
        static GuideClipDto D(double sx, double sy, double sz, double syaw, double sp, double sf,
                              double ex, double ey, double ez, double eyaw, double ep, double ef)
            => new(sx, sy, sz, syaw, sp, sf, ex, ey, ez, eyaw, ep, ef);

        var pick = new List<GuideClipDto>
        {
            D(-4.28, 3.15, -11.14, -73.2, 2.9, 45.0,  -1.04, 3.15, -10.95, -88.3, 6.9, 45.0),
            D(-3.36, 3.15, -9.7,   -91.0, -0.9, 45.0, -1.05, 3.15, -9.78,  -95.0, 6.7, 45.0),
            D(-4.88, 3.19, -7.95,  -89.5, 21.4, 45.0, -1.33, 2.42, -8.02,  -95.4, -3.8, 45.0),
            D(-3.55, 4.4,  -9.49,  -139.6, -0.7, 45.0, -1.94, 3.07, -6.49, -95.2, 3.7, 45.0),
            D(-0.31, 4.69, -8.88,  -89.1, -18.9, 45.0, 1.68, 4.06, -8.38,  -87.5, -5.6, 45.0),
        };
        var idle = new List<GuideClipDto>
        {
            D(-4.28, 3.15, -11.14, -73.2, 2.9, 45.0,  -1.04, 3.15, -10.95, -88.3, 6.9, 45.0),
            D(-3.36, 3.15, -9.7,   -91.0, -0.9, 45.0, -1.05, 3.15, -9.78,  -95.0, 6.7, 45.0),
            D(-4.88, 3.19, -7.95,  -89.5, 21.4, 45.0, -1.33, 2.42, -8.02,  -95.4, -3.8, 45.0),
            D(-3.55, 4.4,  -9.49,  -139.6, -0.7, 45.0, -1.94, 3.07, -6.49, -95.2, 3.7, 45.0),
            D(-0.31, 4.69, -8.88,  -89.1, -18.9, 45.0, 1.68, 4.06, -8.38,  -87.5, -5.6, 45.0),
            D(-7.61, 2.26, -8.3,   -89.3, -9.2, 45.0, -5.49, 4.11, -8.51,  -90.2, 2.7, 45.0),
            D(-3.52, 3.33, -8.49,  -88.9, -9.7, 45.0,  1.69, 4.61, -8.56,  -88.9, -0.7, 45.0),
            D(-1.39, 2.69, -11.08, -88.9, -0.7, 45.0, -1.94, 2.69, -7.69,  -106.3, 0.9, 45.0),
            D( 1.17, 6.48, -3.46,   15.0, 25.2, 45.0, -3.5,  5.59, -5.06,  -64.7, 21.1, 45.0),
            D(-5.87, 5.59, -8.3,   -47.3,  4.6, 45.0, -4.29, 4.84, -8.32,  -88.7, 13.3, 45.0),
            D(-4.29, 4.84, -8.32,  -87.2, -1.9, 45.0,  3.49, 4.84, -8.35,  -87.2, -1.9, 45.0),
        };
        return new GuideCameraConfig
        {
            Enabled = true,
            IdleEnabled = true,
            IdleDelayMs = 8000,
            PickDurationMs = 10000,
            IdleDurationMs = 10000,
            TakeoverTimeoutMs = 5000,
            PickClips = pick,
            IdleClips = idle
        };
    }

    private sealed class DelegateCommand : ICommand
    {
        private readonly Action<object?> _execute;
        public DelegateCommand(Action<object?> execute) => _execute = execute;
        public bool CanExecute(object? parameter) => true;
        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public void Execute(object? parameter) => _execute(parameter);
    }
}

/// <summary>一段引导运镜的起止相机状态。</summary>
internal readonly record struct GuideClip(CameraState From, CameraState To);

/// <summary>预设运镜的可编辑参数模型（绑定到右侧面板编辑器）。</summary>
public sealed partial class GuideClipEditModel : ObservableObject
{
    /// <summary>显示名称，如「求生1选角」「等待运镜 3」。</summary>
    public string Label { get; }
    /// <summary>分类：选角 / 等待。</summary>
    public string Category { get; }
    /// <summary>在所属分类中的索引。</summary>
    public int Index { get; }

    [ObservableProperty] private double _sx;
    [ObservableProperty] private double _sy;
    [ObservableProperty] private double _sz;
    [ObservableProperty] private double _syaw;
    [ObservableProperty] private double _spitch;
    [ObservableProperty] private double _sfov;
    [ObservableProperty] private double _ex;
    [ObservableProperty] private double _ey;
    [ObservableProperty] private double _ez;
    [ObservableProperty] private double _eyaw;
    [ObservableProperty] private double _epitch;
    [ObservableProperty] private double _efov;
    [ObservableProperty] private bool _isEditingStart;
    [ObservableProperty] private bool _isEditingEnd;

    public GuideClipEditModel(string label, string category, int index,
        double sx, double sy, double sz, double syaw, double spitch, double sfov,
        double ex, double ey, double ez, double eyaw, double epitch, double efov)
    {
        Label = label;
        Category = category;
        Index = index;
        _sx = sx; _sy = sy; _sz = sz; _syaw = syaw; _spitch = spitch; _sfov = sfov;
        _ex = ex; _ey = ey; _ez = ez; _eyaw = eyaw; _epitch = epitch; _efov = efov;
    }
}

/// <summary>引导运镜配置（持久化用）。</summary>
public sealed class GuideCameraConfig
{
    public bool Enabled { get; set; } = true;
    public bool IdleEnabled { get; set; } = true;
    public int IdleDelayMs { get; set; } = 8000;
    public int PickDurationMs { get; set; } = 10000;
    public int IdleDurationMs { get; set; } = 10000;
    public int TakeoverTimeoutMs { get; set; } = 5000;
    public bool DisabledByScene { get; set; }
    public List<GuideClipDto> PickClips { get; set; } = new();
    public List<GuideClipDto> IdleClips { get; set; } = new();
}

/// <summary>一段运镜的扁平 DTO：起/止各为 (x,y,z,偏航°,俯仰°,视场角)。</summary>
public sealed record GuideClipDto(
    double Sx, double Sy, double Sz, double Syaw, double Spitch, double Sfov,
    double Ex, double Ey, double Ez, double Eyaw, double Epitch, double Efov);
