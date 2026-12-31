using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using neo_bpsys_wpf.Core;
using neo_bpsys_wpf.Core.Enums;
using neo_bpsys_wpf.Core.Models.Scene3D;
using neo_bpsys_wpf.Core.Services.Scene3D;

namespace neo_bpsys_wpf.Services.Scene3D;

/// <summary>相机控制模式。</summary>
public enum CameraControlMode
{
    /// <summary>自由机位：WASD / 鼠标手动控制。</summary>
    Free,
    /// <summary>路径播放：按关键帧时间轴自动运镜。</summary>
    Path,
    /// <summary>镜头模式：播放某个已保存机位自带的运镜动画。</summary>
    Shot
}

/// <summary>
/// 3D 相机状态总线：在「工作台」与「前台输出窗口」之间共享相机状态。
/// 持有当前时间轴与自由相机状态；播放路径或手动调节都会通过
/// <see cref="CameraStateChanged"/> 广播，订阅者（预览 / 输出窗口）同步更新。
/// 注册为 Singleton。
/// </summary>
public partial class Scene3DCameraService : IDisposable
{
    private readonly Scene3DSceneConfigurations _configurations;
    private readonly Scene3DCharacterService _characters;
    private readonly CameraPlaybackService _playback = new();

    private CameraShot? _pendingShot;
    private DispatcherTimer? _shotSwitchTimer;

    /// <summary>镜头切换开始时触发，供预览与输出窗口播放淡出淡入过渡。</summary>
    public event EventHandler? ShotSwitched;

    /// <summary>用户手动接管相机（自由操控或切换自定义镜头）时触发。</summary>
    public event EventHandler? CameraControlTakenOver;

    /// <summary>用户请求播放镜头后触发；用于区分手动镜头与自由操控。</summary>
    public event EventHandler<CameraShot>? ManualShotRequested;

    /// <summary>有限时长镜头正常播放结束时触发；取消或替换不触发。</summary>
    public event EventHandler<CameraShot>? ShotPlaybackCompleted;
    /// <summary>用户开始播放时间轴时触发。</summary>
    public event EventHandler? ManualPathStarted;
    /// <summary>非循环时间轴自然播放完成时触发。</summary>
    public event EventHandler? ManualPathCompleted;
    private readonly object _gate = new();
    private readonly List<CameraShot> _shots = new();
    private readonly Stopwatch _shotClock = new();

    private CameraTimeline _timeline;
    private CameraControlMode _mode = CameraControlMode.Free;
    private CameraShot? _activeShot;
    private DispatcherTimer? _shotTimer;
    private bool _disposed;
    private bool _shotsLoadFailed;
    private string? _shotsStorageError;

    // 引导运镜：瞬态、不持久化、不进镜头列表。完成回调与标志位。
    private Action? _guideMoveCompleted;
    private bool _isGuideMoveActive;
    private CameraShot? _pendingGuideShot;
    private DispatcherTimer? _guideSwitchTimer;

    /// <summary>初始化服务：加载默认演示时间轴作为初始路径。</summary>
    /// <param name="configurations">场景配置存储。</param>
    /// <param name="characters">目标槽位的当前站位。</param>
    public Scene3DCameraService(Scene3DSceneConfigurations configurations, Scene3DCharacterService characters)
    {
        _configurations = configurations; _characters = characters;
        characters.SlotTransformsChanged += OnShotTargetsChanged;
        configurations.RegisterValidator("camera_shots.json", json =>
        {
            var value = JsonSerializer.Deserialize<ShotsFileDto>(json);
            if (value?.Shots == null || value.Shots.Any(shot => shot == null || string.IsNullOrWhiteSpace(shot.Id)) ||
                value.Shots.Select(shot => shot.Id).Distinct(StringComparer.Ordinal).Count() != value.Shots.Count)
                throw new InvalidDataException("Invalid camera shot identities.");
            foreach (var shot in value.Shots) _ = shot.ToShot();
            if (value.InitialCamera != null) _ = value.InitialCamera.ToState();
            ValidateDirectorPlan(value.DirectorPlan);
        });
        configurations.Flushing += FlushSceneConfiguration;
        configurations.Reloading += ReloadSceneConfiguration;
        _timeline = CameraPlaybackService.CreateDemoTimeline();
        _playback.Load(_timeline);
        _playback.FrameUpdated += OnPlaybackFrame;
        _playback.PlaybackCompleted += (_, _) => { BroadcastPlaybackState(); ManualPathCompleted?.Invoke(this, EventArgs.Empty); };

        CurrentState = _timeline.Sample(0);
        LoadShots();
        if (_savedInitialCamera is { } initial) { CurrentState = initial; HasExplicitCameraState = true; }
    }

    /// <summary>当前时间轴（关键帧集合）。</summary>
    public CameraTimeline Timeline
    {
        get { lock (_gate) return _timeline; }
    }

    /// <summary>当前模式：自由机位 / 路径播放。</summary>
    public CameraControlMode Mode
    {
        get { lock (_gate) return _mode; }
        set { lock (_gate) _mode = value; }
    }

    /// <summary>是否正在播放路径。</summary>
    public bool IsPlaying => _playback.IsPlaying;

    /// <summary>当前播放时间（毫秒）。</summary>
    public int CurrentTimeMs => _playback.CurrentTimeMs;

    /// <summary>最近一次广播的相机状态（自由 / 路径采样）。</summary>
    public CameraState CurrentState { get; private set; }

    /// <summary>
    /// 相机是否已被用户实际设置过（手动调节 / 镜头 / 路径）。
    /// 工作台重新进入页面时据此恢复机位，而不是重置为初始取景。
    /// </summary>
    public bool HasExplicitCameraState { get; private set; }

    /// <summary>相机状态变化（任何来源：自由调节 / 路径采样 / 跳转）。订阅者在 UI 线程收到。</summary>
    public event EventHandler<CameraState>? CameraStateChanged;

    /// <summary>时间轴结构变化（增删改关键帧 / 加载新路径），订阅者刷新列表。</summary>
    public event EventHandler? TimelineChanged;

    /// <summary>播放状态变化（开始 / 暂停 / 停止）。</summary>
    public event EventHandler? PlaybackStateChanged;

    /// <summary>已保存机位列表或当前激活镜头变化。</summary>
    public event EventHandler? ShotsChanged;

    /// <summary>镜头文件读取或保存错误；读取失败时禁止覆盖原文件。</summary>
    public string? ShotsStorageError => _shotsStorageError;

    /// <summary>镜头文件错误状态变化。</summary>
    public event EventHandler? ShotsStorageErrorChanged;

    /// <summary>已保存的机位（镜头）列表快照。</summary>
    public IReadOnlyList<CameraShot> Shots
    {
        get { lock (_gate) return _shots.ToArray(); }
    }

    /// <summary>当前正在播放动画的镜头；未处于镜头模式时为 <see langword="null"/>。</summary>
    public CameraShot? ActiveShot
    {
        get { lock (_gate) return _activeShot ?? (_requestedTransition.HasValue ? _pendingShot : null); }
    }

    /// <summary>当前有限镜头的播放进度；静态、循环或尚未开始的镜头返回空值。</summary>
    public double? ActiveShotProgress
    {
        get
        {
            var shot = ActiveShot;
            if (shot == null || _shotTimer?.IsEnabled != true || _transitionMoving) return null;
            double duration;
            if (shot.UseKeyframes)
            {
                if (shot.KeyframeLoop) return null;
                duration = KeyframeSequenceDuration(shot);
            }
            else
            {
                var effects = GetEffects(shot).Where(e => e.Motion != CameraShotMotion.None && e.DurationMs > 0).ToArray();
                if (effects.Length == 0 || effects.Any(e => e.Loop)) return null;
                duration = effects.Max(e => Math.Max(0.2, e.DurationMs / 1000.0));
            }
            return duration > 0 ? Math.Clamp(_shotClock.Elapsed.TotalSeconds / duration, 0, 1) : null;
        }
    }

    /// <summary>当前镜头是否有正在循环的运镜效果。</summary>
    public bool ActiveShotIsLooping => !_transitionMoving && _shotTimer?.IsEnabled == true && ActiveShot is { } shot &&
        (shot.UseKeyframes ? shot.KeyframeLoop && HasMotion(shot) :
            GetEffects(shot).Any(effect => effect.Motion != CameraShotMotion.None && effect.DurationMs > 0 && effect.Loop));

    /// <summary>将具有稳定 ID 的新镜头加入共享镜头资源；已有 ID 保持不变。</summary>
    /// <param name="shots">待添加的镜头。</param>
    public void AddShots(IEnumerable<CameraShot> shots)
    {
        var added = false;
        lock (_gate)
            foreach (var shot in shots)
                if (!string.IsNullOrWhiteSpace(shot.Id) && _shots.All(existing => existing.Id != shot.Id))
                { _shots.Add(shot); added = true; }
        if (!added) return;
        SaveShots();
        RaiseShotsChanged();
    }

    // 以持久化契约比较草稿，允许其他入口新增未涉及的镜头；同一资源冲突时拒绝覆盖。
    internal bool ApplyShotDraft(IReadOnlyList<CameraShot> baseline, IReadOnlyList<CameraShot> draft,
        CameraState? initialBaseline, CameraState? initialDraft, DirectorPlan? planBaseline, DirectorPlan? planDraft)
    {
        foreach (var shot in draft) ValidateShotNumbers(shot);
        static string Data(CameraShot shot) => JsonSerializer.Serialize(ShotDto.From(shot));
        string[] removed;
        lock (_gate)
        {
            if (_shotsLoadFailed) return false;
            var original = baseline.ToDictionary(shot => shot.Id);
            var desired = draft.ToDictionary(shot => shot.Id);
            var changed = original.Keys.Union(desired.Keys).Where(id =>
                !original.ContainsKey(id) || !desired.ContainsKey(id) || Data(original[id]) != Data(desired[id])).ToArray();
            var planChanged = JsonSerializer.Serialize(planBaseline) != JsonSerializer.Serialize(planDraft);
            if (planChanged && JsonSerializer.Serialize(_directorPlan) != JsonSerializer.Serialize(planBaseline)) return false;
            ValidateDirectorPlan(planDraft);
            var initialChanged = !Nullable.Equals(initialBaseline, initialDraft);
            if (initialChanged && !Nullable.Equals(_savedInitialCamera, initialBaseline)) return false;
            if (initialDraft is { } initial) ValidateCameraPose(initial);
            if (changed.Length == 0 && !initialChanged && !planChanged) return true;
            foreach (var id in changed)
            {
                var current = _shots.FirstOrDefault(shot => shot.Id == id);
                if (original.TryGetValue(id, out var previous)
                    ? current == null || Data(current) != Data(previous)
                    : current != null) return false;
            }
            var previousShots = _shots.ToArray();
            var previousInitial = _savedInitialCamera;
            var previousPlan = _directorPlan;
            var changedIds = changed.ToHashSet();
            var next = _shots.Where(shot => !changedIds.Contains(shot.Id) || desired.ContainsKey(shot.Id))
                .Select(shot => changedIds.Contains(shot.Id) ? desired[shot.Id].Clone() : shot).ToList();
            next.AddRange(draft.Where(shot => !original.ContainsKey(shot.Id)).Select(shot => shot.Clone()));
            _shots.Clear(); _shots.AddRange(next);
            if (initialChanged) _savedInitialCamera = initialDraft;
            if (planChanged) _directorPlan = planDraft?.Clone();
            if (!SaveShots())
            {
                _shots.Clear(); _shots.AddRange(previousShots);
                _savedInitialCamera = previousInitial;
                _directorPlan = previousPlan;
                return false;
            }
            removed = changed.Where(id => !desired.ContainsKey(id)).ToArray();
        }
        foreach (var id in removed) StopShotIfCurrent(id);
        RaiseShotsChanged();
        DirectorPlanChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    /// <summary>路径保存目录（{AppDataPath}/Scene3D/camera_paths），不存在则创建。</summary>
    public string PathsDirectory
    {
        get
        {
            var dir = Path.Combine(AppConstants.AppDataPath, "Scene3D", "camera_paths");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    // ============ 状态设置 ============

    /// <summary>设置自由相机状态并广播（WASD / 鼠标 Orbit 调用），自动切到自由模式。</summary>
    /// <param name="state">相机状态；方向向量会被归一化。</param>
    public void SetFreeCamera(CameraState state)
    {
        CancelTransition();
        if (state.LookDirection.LengthSquared < 1e-8) state.LookDirection = new Vector3D(0, 0, 1);
        else state.LookDirection.Normalize();
        if (state.UpDirection.LengthSquared < 1e-8) state.UpDirection = new Vector3D(0, 1, 0);
        else state.UpDirection.Normalize();

        // 先切模式再取消播放，避免取消途中的路径帧覆盖手动机位。
        _guideSwitchTimer?.Stop();
        _shotSwitchTimer?.Stop();
        _shotTimer?.Stop();
        _shotClock.Reset();
        Action? guideCb;
        lock (_gate)
        {
            guideCb = TakeGuideCallbackLocked();
            _pendingGuideShot = null;
            _pendingShot = null;
            _mode = CameraControlMode.Free;
            _activeShot = null;
        }
        CameraControlTakenOver?.Invoke(this, EventArgs.Empty);
        guideCb?.Invoke();
        var wasPlaying = _playback.IsPlaying;
        if (wasPlaying) _playback.Pause();

        CameraState snapshot;
        lock (_gate)
        {
            CurrentState = state;
            HasExplicitCameraState = true;
            snapshot = state;
        }
        BroadcastState(snapshot);
        RaiseShotsChanged();
        if (wasPlaying) BroadcastPlaybackState();
    }

    /// <summary>获取当前相机状态的副本（供「添加当前视角为关键帧」）。</summary>
    public CameraState GetCurrentState()
    {
        lock (_gate) return CurrentState;
    }

    // ============ 多机位镜头 ============

    /// <summary>把当前相机状态保存为一个新的镜头。</summary>
    /// <param name="name">镜头名称；为空时自动命名。</param>
    public CameraShot AddShotFromCurrent(string name)
    {
        var state = GetCurrentState();
        CameraShot shot;
        lock (_gate)
        {
            shot = new CameraShot
            {
                Name = string.IsNullOrWhiteSpace(name) ? $"镜头 {_shots.Count + 1}" : name.Trim(),
                Position = state.Position,
                LookDirection = state.LookDirection,
                UpDirection = state.UpDirection,
                FieldOfView = state.FieldOfView
            };
            _shots.Add(shot);
        }
        SaveShots();
        RaiseShotsChanged();
        return shot;
    }

    /// <summary>删除镜头。</summary>
    /// <returns>删除成功返回 <c>true</c>。</returns>
    public bool RemoveShot(CameraShot shot)
    {
        bool removed;
        lock (_gate) removed = _shots.RemoveAll(s => s.Id == shot.Id) > 0;
        if (!removed) return false;

        StopShotIfCurrent(shot.Id);
        SaveShots();
        RaiseShotsChanged();
        return true;
    }

    /// <summary>通知镜头参数已被编辑（保存到磁盘并刷新列表）。</summary>
    public void NotifyShotChanged()
    {
        SaveShots();
        RaiseShotsChanged();
    }

    private static int _debugTickCount;

    /// <summary>临时诊断输出：把镜头激活与运镜帧信息写入临时目录日志。</summary>
    internal static void Trace(string message)
    {
        try
        {
            var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "scene3d_camera_debug.log");
            System.IO.File.AppendAllText(path, $"{DateTime.Now:HH:mm:ss.fff} {message}{Environment.NewLine}");
        }
        catch
        {
            // 诊断日志失败不影响功能。
        }
    }

    /// <summary>切换到指定镜头：先让画面淡出，再应用新机位并播放运镜动画。</summary>
    /// <param name="userInitiated">是否由用户手动触发（用于判定「接管镜头」）。</param>
    /// <param name="shot">目标镜头。</param>
    /// <param name="transition">显式转场；空值保留原切换流程。</param>
    /// <param name="durationMs">完整转场时长。</param>
    /// <param name="easing">转场缓动。</param>
    public void ActivateShot(CameraShot shot, bool userInitiated = false, DirectorTransition? transition = null,
        int durationMs = 300, EasingType easing = EasingType.SineInOut)
    {
        if (!IsShotDataValid(shot) || userInitiated && transition == null && !CanPlayShotDirectly(shot)) return;
        shot = userInitiated && transition == null ? ShotForDirectPlayback(shot) : shot.Clone();
        if (userInitiated && transition == null && shot.Playback is { } playback)
        {
            ValidateShotPlayback(playback);
            transition = playback.Transition; durationMs = playback.TransitionMs; easing = playback.TransitionEasing;
        }
        if (transition.HasValue && (!Enum.IsDefined(transition.Value) || durationMs is < 0 or > 10000 || !Enum.IsDefined(easing)))
            throw new ArgumentOutOfRangeException(nameof(transition));
        CancelTransition();
        _requestedTransition = transition;
        var wasPlaying = _playback.IsPlaying;
        if (wasPlaying) _playback.Pause();
        if (wasPlaying) BroadcastPlaybackState();

        // 先标记手动接管，再通知被取消运镜的回调，防止回调启动待处理自动镜头。
        if (userInitiated) CameraControlTakenOver?.Invoke(this, EventArgs.Empty);
        // 取消进行中的引导运镜（若有），并通过回调通知调用方。
        _guideSwitchTimer?.Stop();
        Action? guideCb;
        lock (_gate)
        {
            guideCb = TakeGuideCallbackLocked();
            _pendingGuideShot = null;
        }
        guideCb?.Invoke();

        // 通知视图开始淡出；约 90ms 后再真正切机位，避免硬切。
        ShotSwitched?.Invoke(this, EventArgs.Empty);

        lock (_gate)
        {
            _pendingShot = shot;
            _mode = CameraControlMode.Shot;
            _activeShot = null;
        }
        _shotTimer?.Stop();
        _shotClock.Stop();
        if (transition.HasValue) _shotClock.Reset();

        _shotSwitchTimer ??= new DispatcherTimer(DispatcherPriority.Normal)
        {
            Interval = TimeSpan.FromMilliseconds(90)
        };
        if (userInitiated) ManualShotRequested?.Invoke(this, shot);
        if (transition == DirectorTransition.Cut || (transition.HasValue && durationMs == 0))
        { _shotSwitchTimer.Stop(); OnShotSwitchTick(null, EventArgs.Empty); return; }
        if (transition == DirectorTransition.Smooth)
        { _shotSwitchTimer.Stop(); BeginSmoothTransition(shot, durationMs, easing); return; }
        _shotSwitchTimer.Interval = TimeSpan.FromMilliseconds(transition == DirectorTransition.Fade ? Math.Max(1, durationMs / 2) : 90);
        if (transition == DirectorTransition.Fade)
        {
            _fade = new(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), durationMs, easing);
            TransitionChanged?.Invoke(this, EventArgs.Empty);
        }
        _shotSwitchTimer.Tick -= OnShotSwitchTick;
        _shotSwitchTimer.Tick += OnShotSwitchTick;
        _shotSwitchTimer.Start();
    }

    private void OnShotSwitchTick(object? sender, EventArgs e)
    {
        _shotSwitchTimer?.Stop();

        CameraShot? shot;
        lock (_gate)
        {
            shot = _pendingShot;
            _pendingShot = null;
        }
        if (shot == null) return;
        if (_requestedTransition is DirectorTransition.Cut or DirectorTransition.Fade) _cameraCutRevision++;

        CameraState state;
        lock (_gate)
        {
            _mode = CameraControlMode.Shot;
            _activeShot = shot;
            // 关键帧镜头从第一帧开始，其它镜头回到起始机位。
            CurrentState = ComputeShotState(shot, 0);
            HasExplicitCameraState = true;
            state = CurrentState;
            _shotClock.Restart();
        }
        BroadcastState(state);
        ShotPlaybackStarted?.Invoke(this, shot);

        Trace($"Activate name={shot.Name} useKf={shot.UseKeyframes} kf={shot.Keyframes.Count} " +
              $"fx={shot.Effects.Count} legacy={shot.Motion}/{shot.DurationMs} " +
              $"effects=[{string.Join("; ", shot.Effects.Select(e => $"{e.Motion}/{e.DurationMs}ms/A={e.Amplitude}/loop={e.Loop}"))}] " +
              $"hasMotion={HasMotion(shot)} mode={_mode}");

        if (!HasMotion(shot))
        {
            _shotTimer?.Stop();
            _shotClock.Stop();
            RaiseShotsChanged();
            return;
        }

        EnsureShotTimer();
        _shotTimer!.Start();
        RaiseShotsChanged();
    }

    /// <summary>镜头是否配置了可播放的动画（关键帧优先，启用后忽略运镜效果）。</summary>
    internal static bool HasMotion(CameraShot shot)
    {
        if (shot.UseKeyframes)
            return shot.Keyframes.Count >= 2 &&
                   shot.Keyframes.Take(shot.Keyframes.Count - 1).Any(frame => frame.DurationMs > 0);
        if (shot.Effects.Count > 0)
            return shot.Effects.Any(effect => effect.Motion != CameraShotMotion.None && effect.DurationMs > 0);
        return shot.Motion != CameraShotMotion.None && shot.DurationMs > 0;
    }

    /// <summary>取出镜头的全部运镜效果；旧版单运镜镜头会转换成一个等价效果。</summary>
    private static IReadOnlyList<CameraShotEffect> GetEffects(CameraShot shot)
    {
        if (shot.Effects.Count > 0) return shot.Effects;
        return
        [
            new CameraShotEffect
            {
                Motion = shot.Motion,
                DurationMs = shot.DurationMs,
                Loop = shot.Loop,
                Amplitude = shot.Amplitude,
                Easing = shot.Easing
            }
        ];
    }

    /// <summary>用当前相机状态覆盖镜头的起始机位（位置 / 朝向 / 视场角）。</summary>
    public void UpdateShotStartFromCurrent(CameraShot shot)
    {
        var state = GetCurrentState();
        lock (_gate)
        {
            if (shot.UseKeyframes && shot.Keyframes.Count > 0)
            {
                // 关键帧模式下，起始机位就是第一帧。
                var first = shot.Keyframes[0];
                first.Position = state.Position;
                first.LookDirection = state.LookDirection;
                first.UpDirection = state.UpDirection;
                first.FieldOfView = state.FieldOfView;
            }
            else
            {
                shot.Position = state.Position;
                shot.LookDirection = state.LookDirection;
                shot.UpDirection = state.UpDirection;
                shot.FieldOfView = state.FieldOfView;
            }
        }

        SaveShots();
        RaiseShotsChanged();
    }

    /// <summary>停止镜头运镜，保留当前画面。</summary>
    public void StopShot()
    {
        CancelTransition();
        _guideSwitchTimer?.Stop();
        _shotSwitchTimer?.Stop();
        _shotTimer?.Stop();
        _shotClock.Reset();
        Action? guideCb;
        lock (_gate)
        {
            guideCb = TakeGuideCallbackLocked();
            _pendingGuideShot = null;
            _pendingShot = null;
            _activeShot = null;
            if (_mode == CameraControlMode.Shot) _mode = CameraControlMode.Free;
        }
        guideCb?.Invoke();
        RaiseShotsChanged();
    }

    /// <summary>仅当指定镜头正在播放或等待切换时停止它。</summary>
    /// <param name="shotId">镜头稳定标识。</param>
    /// <returns>镜头匹配并已停止时返回 true。</returns>
    public bool StopShotIfCurrent(string shotId)
    {
        lock (_gate)
        {
            if (_pendingShot?.Id != shotId && _activeShot?.Id != shotId) return false;
        }
        StopShot();
        return true;
    }

    /// <summary>
    /// 播放一次引导运镜：从 <paramref name="from"/> 插值到 <paramref name="to"/>。
    /// 瞬态镜头，不持久化、不进镜头列表；切换时触发淡入淡出过渡（与 ActivateShot 一致）。
    /// </summary>
    public void PlayGuideMove(CameraState from, CameraState to, int durationMs, Action? onCompleted = null)
    {
        if (_disposed) return;
        CancelTransition();
        durationMs = Math.Max(100, durationMs);

        var fromState = NormalizeState(from);
        var toState = NormalizeState(to);
        var shot = new CameraShot
        {
            Name = "__guide__",
            UseKeyframes = true,
            Position = fromState.Position,
            LookDirection = fromState.LookDirection,
            UpDirection = fromState.UpDirection,
            FieldOfView = fromState.FieldOfView,
            Keyframes =
            {
                new CameraShotKeyframe
                {
                    Position = fromState.Position, LookDirection = fromState.LookDirection,
                    UpDirection = fromState.UpDirection, FieldOfView = fromState.FieldOfView,
                    DurationMs = durationMs, Easing = EasingType.SineInOut
                },
                new CameraShotKeyframe
                {
                    Position = toState.Position, LookDirection = toState.LookDirection,
                    UpDirection = toState.UpDirection, FieldOfView = toState.FieldOfView
                }
            }
        };

        StopGuideMove();
        _shotSwitchTimer?.Stop();
        _shotTimer?.Stop();
        lock (_gate) _pendingShot = null;
        _playback.Pause();
        // 与 ActivateShot 一致：先通知视图淡出，90ms 后再应用起点并开始插值。
        ShotSwitched?.Invoke(this, EventArgs.Empty);
        lock (_gate)
        {
            ClearGuideMoveLocked();
            _isGuideMoveActive = true;
            _guideMoveCompleted = onCompleted;
            _pendingGuideShot = shot;
        }
        _guideSwitchTimer ??= new DispatcherTimer(DispatcherPriority.Normal)
        {
            Interval = TimeSpan.FromMilliseconds(90)
        };
        _guideSwitchTimer.Tick -= OnGuideSwitchTick;
        _guideSwitchTimer.Tick += OnGuideSwitchTick;
        _guideSwitchTimer.Start();
    }

    private void OnGuideSwitchTick(object? sender, EventArgs e)
    {
        _guideSwitchTimer?.Stop();
        CameraShot? shot;
        CameraState start;
        lock (_gate)
        {
            shot = _pendingGuideShot;
            _pendingGuideShot = null;
            if (shot == null || _disposed) return;
            _mode = CameraControlMode.Shot;
            _activeShot = shot;
            CurrentState = ComputeShotState(shot, 0);
            HasExplicitCameraState = true;
            start = CurrentState;
            _shotClock.Restart();
        }
        BroadcastState(start);
        EnsureShotTimer();
        _shotTimer!.Start();
        RaiseShotsChanged();
    }

    /// <summary>停止当前引导运镜（若有），并触发其完成回调以通知调用方。</summary>
    public void StopGuideMove()
    {
        lock (_gate)
        {
            if (!_isGuideMoveActive) return;
        }
        _guideSwitchTimer?.Stop();
        _shotTimer?.Stop();
        Action? cb;
        lock (_gate)
        {
            cb = TakeGuideCallbackLocked();
            _pendingGuideShot = null;
            if (_activeShot?.Name == "__guide__") _activeShot = null;
            if (_mode == CameraControlMode.Shot) _mode = CameraControlMode.Free;
        }
        cb?.Invoke();
    }

    private void ClearGuideMoveLocked()
    {
        _guideMoveCompleted = null;
        _isGuideMoveActive = false;
    }

    /// <summary>取出并清除当前引导运镜的完成回调（用于在运镜结束/被取消时通知调用方）。</summary>
    private Action? TakeGuideCallbackLocked()
    {
        var cb = _guideMoveCompleted;
        _guideMoveCompleted = null;
        _isGuideMoveActive = false;
        return cb;
    }

    private static CameraState NormalizeState(CameraState s)
    {
        var look = s.LookDirection;
        if (look.LengthSquared < 1e-8) look = new Vector3D(0, 0, 1); else look.Normalize();
        var up = s.UpDirection;
        if (up.LengthSquared < 1e-8) up = new Vector3D(0, 1, 0); else up.Normalize();
        s.LookDirection = look;
        s.UpDirection = up;
        return s;
    }

    private void EnsureShotTimer()
    {
        if (_shotTimer != null) return;
        // 用 Normal 优先级（高于 Render）：运镜帧优先于其它渲染回调执行，避免被抢占导致掉帧。
        _shotTimer = new DispatcherTimer(DispatcherPriority.Normal)
        {
            Interval = TimeSpan.FromMilliseconds(16)
        };
        _shotTimer.Tick += OnShotTick;
    }

    private void OnShotTick(object? sender, EventArgs e)
    {
        if (TickSmoothTransition()) return;
        CameraShot? shot;
        double seconds;
        lock (_gate)
        {
            shot = _activeShot;
            seconds = _shotClock.Elapsed.TotalSeconds;
            if (shot == null || _mode != CameraControlMode.Shot)
            {
                _shotTimer?.Stop();
                return;
            }
        }

        var state = ComputeShotState(shot, seconds);

        if ((_debugTickCount++ % 30) == 0)
            Trace($"tick sec={seconds:F2} pos={state.Position.X:F2},{state.Position.Y:F2},{state.Position.Z:F2} fov={state.FieldOfView:F1}");

        lock (_gate) CurrentState = state;
        BroadcastState(state);

        // 关键帧动画与运镜效果互斥：启用关键帧后只播放关键帧序列。
        var finished = shot.UseKeyframes
            ? !shot.KeyframeLoop && seconds >= KeyframeSequenceDuration(shot)
            : GetEffects(shot)
                .Where(effect => effect.Motion != CameraShotMotion.None && effect.DurationMs > 0)
                .All(effect => !effect.Loop && seconds / Math.Max(0.2, effect.DurationMs / 1000.0) >= 1.0);
        if (finished)
        {
            _shotTimer?.Stop();
            Action? cb;
            bool guide;
            lock (_gate)
            {
                guide = _isGuideMoveActive;
                cb = TakeGuideCallbackLocked();
            }
            cb?.Invoke();
            if (!guide) ShotPlaybackCompleted?.Invoke(this, shot);
            RaiseShotsChanged();
        }
    }

    // ============ 关键帧编辑 ============

    /// <summary>追加一个关键帧（自动按时间排序）。</summary>
    public void AddKeyframe(CameraKeyframe kf)
    {
        lock (_gate) _timeline.AddKeyframe(kf);
        RaiseTimelineChanged();
    }

    /// <summary>把当前相机状态捕获为新关键帧。自由模式追加到末尾，路径模式插入当前时间点。</summary>
    /// <returns>新添加并已按时间排序的关键帧。</returns>
    public CameraKeyframe AddKeyframeFromCurrent()
    {
        _playback.Pause();
        var state = GetCurrentState();
        CameraKeyframe kf;
        lock (_gate)
        {
            var time = _timeline.Keyframes.Count == 0
                ? 0
                : _mode == CameraControlMode.Path
                    ? _playback.CurrentTimeMs
                    : _timeline.TotalDurationMs + 1000;
            while (_timeline.Keyframes.Any(k => k.TimeMs == time)) time++;

            kf = new CameraKeyframe
            {
                TimeMs = time,
                Position = state.Position,
                LookDirection = state.LookDirection,
                UpDirection = state.UpDirection,
                FieldOfView = state.FieldOfView,
                Easing = EasingType.CubicInOut,
                Label = $"关键帧 {_timeline.Keyframes.Count + 1}"
            };
            _timeline.AddKeyframe(kf);
        }
        RaiseTimelineChanged();
        Seek(kf.TimeMs);
        BroadcastPlaybackState();
        return kf;
    }

    /// <summary>删除指定关键帧。</summary>
    public bool RemoveKeyframe(CameraKeyframe kf)
    {
        _playback.Pause();
        bool ok;
        lock (_gate) ok = _timeline.RemoveKeyframe(kf);
        if (ok)
        {
            RaiseTimelineChanged();
            Seek(Math.Min(CurrentTimeMs, Timeline.TotalDurationMs));
        }
        BroadcastPlaybackState();
        return ok;
    }

    /// <summary>清空所有关键帧。</summary>
    public void ClearKeyframes()
    {
        _playback.Pause();
        lock (_gate) _timeline.Clear();
        _playback.Seek(0);
        RaiseTimelineChanged();
        BroadcastPlaybackState();
    }

    /// <summary>通知关键帧属性已被编辑（位置 / 朝向 / FOV / 时间 / 缓动），重新排序并刷新列表。</summary>
    public void NotifyKeyframesChanged()
    {
        _playback.Pause();
        // CameraTimeline 内部 List 顺序可能因时间改动而乱，重排一下
        lock (_gate)
        {
            var sorted = _timeline.Keyframes.OrderBy(k => k.TimeMs).ToList();
            _timeline.Clear();
            foreach (var k in sorted) _timeline.AddKeyframe(k);
        }
        RaiseTimelineChanged();
        BroadcastPlaybackState();
    }

    // ============ 播放控制 ============

    /// <summary>从当前位置开始播放路径。</summary>
    public void Play()
    {
        if (Timeline.Keyframes.Count == 0) return;
        CameraControlTakenOver?.Invoke(this, EventArgs.Empty);
        CancelShotForPath();
        lock (_gate)
        {
            _activeShot = null;
            _mode = CameraControlMode.Path;
        }
        _playback.Play();
        if (_playback.IsPlaying) ManualPathStarted?.Invoke(this, EventArgs.Empty);
        BroadcastPlaybackState();
    }

    /// <summary>暂停播放。</summary>
    public void Pause()
    {
        _playback.Pause();
        BroadcastPlaybackState();
    }

    /// <summary>停止并回到起点。</summary>
    public void Stop()
    {
        CameraControlTakenOver?.Invoke(this, EventArgs.Empty);
        CancelShotForPath();
        lock (_gate) _mode = CameraControlMode.Path;
        _playback.Stop();
        BroadcastPlaybackState();
    }

    /// <summary>跳转到指定时间并预览路径帧；空时间轴不改变当前相机。</summary>
    public void Seek(int timeMs)
    {
        if (Timeline.Keyframes.Count == 0)
        {
            _playback.Seek(0);
            BroadcastPlaybackState();
            return;
        }
        CameraControlTakenOver?.Invoke(this, EventArgs.Empty);
        CancelShotForPath();
        lock (_gate)
        {
            _activeShot = null;
            _mode = CameraControlMode.Path;
            HasExplicitCameraState = true;
        }
        _playback.Seek(timeMs);
        if (_playback.IsPlaying) ManualPathStarted?.Invoke(this, EventArgs.Empty);
        BroadcastPlaybackState();
    }

    private void CancelShotForPath()
    {
        CancelTransition();
        _shotSwitchTimer?.Stop();
        _guideSwitchTimer?.Stop();
        _shotTimer?.Stop();
        _shotClock.Reset();
        Action? callback;
        lock (_gate)
        {
            callback = TakeGuideCallbackLocked();
            _pendingShot = null;
            _pendingGuideShot = null;
            _activeShot = null;
        }
        callback?.Invoke();
        RaiseShotsChanged();
    }

    /// <summary>当前播放倍速。</summary>
    public double CurrentSpeed => _playback.Speed;

    /// <summary>设置倍速（0.1 ~ 10）。</summary>
    public void SetSpeed(double speed) => _playback.Speed = speed;

    /// <summary>重新加载默认演示时间轴。</summary>
    public void ReloadDemoTimeline()
    {
        var tl = CameraPlaybackService.CreateDemoTimeline();
        LoadTimeline(tl);
    }

    /// <summary>加载一个新的时间轴（停止当前播放并定位到首帧）。</summary>
    public void LoadTimeline(CameraTimeline tl)
    {
        _playback.Pause();
        _shotTimer?.Stop();
        _shotClock.Reset();
        lock (_gate)
        {
            _timeline = tl;
            _mode = CameraControlMode.Path;
            _activeShot = null;
        }
        _playback.Load(tl);
        RaiseTimelineChanged();
        BroadcastPlaybackState();
    }

    // ============ 路径持久化 ============

    /// <summary>列出已保存的路径名称（不含扩展名）。</summary>
    public IReadOnlyList<string> ListSavedPaths()
    {
        return Directory.GetFiles(PathsDirectory, "*.json")
            .Select(Path.GetFileNameWithoutExtension)
            .OrderBy(x => x)
            .ToArray();
    }

    /// <summary>把当前时间轴保存为命名路径（JSON）。</summary>
    /// <param name="name">路径名称，不含扩展名。</param>
    public void SavePath(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("路径名称不能为空", nameof(name));
        var file = Path.Combine(PathsDirectory, $"{name}.json");
        var dto = TimelineDto.FromTimeline(Timeline);
        var json = JsonSerializer.Serialize(dto, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(file, json);
    }

    /// <summary>加载命名路径。</summary>
    /// <returns>找到并加载成功返回 <c>true</c>。</returns>
    public bool LoadPath(string name)
    {
        var file = Path.Combine(PathsDirectory, $"{name}.json");
        if (!File.Exists(file)) return false;
        var json = File.ReadAllText(file);
        var dto = JsonSerializer.Deserialize<TimelineDto>(json);
        if (dto == null) return false;
        LoadTimeline(dto.ToTimeline());
        return true;
    }

    /// <summary>删除命名路径文件。</summary>
    public bool DeletePath(string name)
    {
        var file = Path.Combine(PathsDirectory, $"{name}.json");
        if (!File.Exists(file)) return false;
        File.Delete(file);
        return true;
    }

    // ============ 内部 ============

    private void OnPlaybackFrame(object? sender, CameraState state)
    {
        CameraState snapshot;
        lock (_gate)
        {
            if (_mode != CameraControlMode.Path) return;
            CurrentState = state;
            snapshot = state;
        }
        BroadcastState(snapshot);
    }

    private void RaiseTimelineChanged()
    {
        RunOnUi(() => TimelineChanged?.Invoke(this, EventArgs.Empty));
    }

    private void RaiseShotsChanged() => RunOnUi(() => ShotsChanged?.Invoke(this, EventArgs.Empty));

    // ============ 镜头持久化 ============

    private string ShotsFilePath => _configurations.PathFor("camera_shots.json");
    private void FlushSceneConfiguration(object? sender, EventArgs e) => SaveShots();
    private void ReloadSceneConfiguration(object? sender, EventArgs e)
    {
        StopShot(); StopGuideMove();
        if (_playback.IsPlaying) _playback.Pause();
        lock (_gate) { _shots.Clear(); _shotsLoadFailed = false; _savedInitialCamera = null; _directorPlan = null; HasCameraConfigurationFile = false; }
        SetShotsStorageError(null);
        LoadShots();
        SetFreeCamera(InitialCamera);
        RaiseShotsChanged();
        DirectorPlanChanged?.Invoke(this, EventArgs.Empty);
    }

    private void LoadShots()
    {
        try
        {
            var path = ShotsFilePath;
            if (!File.Exists(path)) return;
            HasCameraConfigurationFile = true;
            var json = File.ReadAllText(path);
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty(nameof(ShotsFileDto.Shots), out var storedShots) ||
                storedShots.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("Invalid camera shot file.");
            var dto = JsonSerializer.Deserialize<ShotsFileDto>(json);
            if (dto?.Shots == null) throw new InvalidDataException("Invalid camera shot file.");
            var shots = dto.Shots.Select(item => item.ToShot()).ToArray();
            lock (_gate)
            {
                _shots.Clear();
                _shots.AddRange(shots);
                _savedInitialCamera = dto.InitialCamera?.ToState();
                _directorPlan = dto.DirectorPlan?.Clone();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or NullReferenceException or NotSupportedException)
        {
            _configurations.ReadFailed("camera_shots.json", ex);
            _shotsLoadFailed = true;
            SetShotsStorageError(ex.Message);
        }
    }

    private bool SaveShots()
    {
        if (_shotsLoadFailed) return false;
        try
        {
            ShotsFileDto dto;
            lock (_gate) { foreach (var shot in _shots) ValidateShotNumbers(shot); dto = ShotsFileDto.From(_shots, _savedInitialCamera); dto.DirectorPlan = _directorPlan?.Clone(); }
            foreach (var shot in dto.Shots) ValidateShotPlayback(shot.Playback);
            _configurations.Write("camera_shots.json", JsonSerializer.Serialize(dto, new JsonSerializerOptions { WriteIndented = true }));
            SetShotsStorageError(null);
            HasCameraConfigurationFile = true;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or NotSupportedException)
        {
            SetShotsStorageError(ex.Message);
            return false;
        }
    }

    private void SetShotsStorageError(string? error)
    {
        if (_shotsStorageError == error) return;
        _shotsStorageError = error;
        RunOnUi(() => ShotsStorageErrorChanged?.Invoke(this, EventArgs.Empty));
    }

    private void BroadcastState(CameraState state) => RunOnUi(() => CameraStateChanged?.Invoke(this, state));

    private void BroadcastPlaybackState() => RunOnUi(() => PlaybackStateChanged?.Invoke(this, EventArgs.Empty));

    private static void RunOnUi(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.CheckAccess())
            dispatcher.InvokeAsync(action);
        else
            action();
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _characters.SlotTransformsChanged -= OnShotTargetsChanged;
        _configurations.Flushing -= FlushSceneConfiguration;
        _configurations.Reloading -= ReloadSceneConfiguration;
        if (_shotTimer != null)
        {
            _shotTimer.Stop();
            _shotTimer.Tick -= OnShotTick;
            _shotTimer = null;
        }
        _shotSwitchTimer?.Stop();
        _guideSwitchTimer?.Stop();
        _shotClock.Reset();
        _playback.FrameUpdated -= OnPlaybackFrame;
        _playback.Dispose();
        GC.SuppressFinalize(this);
    }
}
