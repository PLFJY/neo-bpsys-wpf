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
public class Scene3DCameraService : IDisposable
{
    private readonly CameraPlaybackService _playback = new();

    private CameraShot? _pendingShot;
    private DispatcherTimer? _shotSwitchTimer;

    /// <summary>镜头切换开始时触发，供预览与输出窗口播放淡出淡入过渡。</summary>
    public event EventHandler? ShotSwitched;

    /// <summary>用户手动接管相机（自由操控或切换自定义镜头）时触发。</summary>
    public event EventHandler? CameraControlTakenOver;
    private readonly object _gate = new();
    private readonly List<CameraShot> _shots = new();
    private readonly Stopwatch _shotClock = new();

    private CameraTimeline _timeline;
    private CameraControlMode _mode = CameraControlMode.Free;
    private CameraShot? _activeShot;
    private DispatcherTimer? _shotTimer;
    private bool _disposed;

    // 引导运镜：瞬态、不持久化、不进镜头列表。完成回调与标志位。
    private Action? _guideMoveCompleted;
    private bool _isGuideMoveActive;
    private CameraShot? _pendingGuideShot;
    private DispatcherTimer? _guideSwitchTimer;

    /// <summary>初始化服务：加载默认演示时间轴作为初始路径。</summary>
    public Scene3DCameraService()
    {
        _timeline = CameraPlaybackService.CreateDemoTimeline();
        _playback.Load(_timeline);
        _playback.FrameUpdated += OnPlaybackFrame;
        _playback.PlaybackCompleted += (_, _) => BroadcastPlaybackState();

        CurrentState = _timeline.Sample(0);
        LoadShots();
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

    /// <summary>已保存的机位（镜头）列表快照。</summary>
    public IReadOnlyList<CameraShot> Shots
    {
        get { lock (_gate) return _shots.ToArray(); }
    }

    /// <summary>当前正在播放动画的镜头；未处于镜头模式时为 <see langword="null"/>。</summary>
    public CameraShot? ActiveShot
    {
        get { lock (_gate) return _activeShot; }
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
        if (state.LookDirection.LengthSquared < 1e-8) state.LookDirection = new Vector3D(0, 0, 1);
        else state.LookDirection.Normalize();
        if (state.UpDirection.LengthSquared < 1e-8) state.UpDirection = new Vector3D(0, 1, 0);
        else state.UpDirection.Normalize();

        // 先切模式再取消播放，避免取消途中的路径帧覆盖手动机位。
        _guideSwitchTimer?.Stop();
        _shotTimer?.Stop();
        _shotClock.Reset();
        Action? guideCb;
        lock (_gate)
        {
            guideCb = TakeGuideCallbackLocked();
            _pendingGuideShot = null;
            _mode = CameraControlMode.Free;
            _activeShot = null;
        }
        guideCb?.Invoke();
        CameraControlTakenOver?.Invoke(this, EventArgs.Empty);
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

        if (ActiveShot?.Id == shot.Id) StopShot();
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
    public void ActivateShot(CameraShot shot, bool userInitiated = false)
    {
        var wasPlaying = _playback.IsPlaying;
        if (wasPlaying) _playback.Pause();
        if (wasPlaying) BroadcastPlaybackState();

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
        if (userInitiated) CameraControlTakenOver?.Invoke(this, EventArgs.Empty);

        lock (_gate)
        {
            _pendingShot = shot;
            _mode = CameraControlMode.Shot;
            _activeShot = null;
        }
        _shotTimer?.Stop();
        _shotClock.Stop();

        _shotSwitchTimer ??= new DispatcherTimer(DispatcherPriority.Normal)
        {
            Interval = TimeSpan.FromMilliseconds(90)
        };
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

        Trace($"Activate name={shot.Name} useKf={shot.UseKeyframes} kf={shot.Keyframes.Count} " +
              $"fx={shot.Effects.Count} legacy={shot.Motion}/{shot.DurationMs} " +
              $"effects=[{string.Join("; ", shot.Effects.Select(e => $"{e.Motion}/{e.DurationMs}ms/A={e.Amplitude}/loop={e.Loop}"))}] " +
              $"hasMotion={HasMotion(shot)} mode={_mode}");

        if (!HasMotion(shot))
        {
            _shotTimer?.Stop();
            _shotClock.Stop();
            return;
        }

        EnsureShotTimer();
        _shotTimer!.Start();
        RaiseShotsChanged();
    }

    /// <summary>镜头是否配置了可播放的动画（关键帧优先，启用后忽略运镜效果）。</summary>
    private static bool HasMotion(CameraShot shot)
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
        _guideSwitchTimer?.Stop();
        _shotTimer?.Stop();
        _shotClock.Reset();
        Action? guideCb;
        lock (_gate)
        {
            guideCb = TakeGuideCallbackLocked();
            _pendingGuideShot = null;
            _activeShot = null;
            if (_mode == CameraControlMode.Shot) _mode = CameraControlMode.Free;
        }
        guideCb?.Invoke();
        RaiseShotsChanged();
    }

    /// <summary>
    /// 播放一次引导运镜：从 <paramref name="from"/> 插值到 <paramref name="to"/>。
    /// 瞬态镜头，不持久化、不进镜头列表；切换时触发淡入淡出过渡（与 ActivateShot 一致）。
    /// </summary>
    public void PlayGuideMove(CameraState from, CameraState to, int durationMs, Action? onCompleted = null)
    {
        if (_disposed) return;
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
    }

    /// <summary>停止当前引导运镜（若有），并触发其完成回调以通知调用方。</summary>
    public void StopGuideMove()
    {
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
            ? seconds >= KeyframeSequenceDuration(shot)
            : GetEffects(shot)
                .Where(effect => effect.Motion != CameraShotMotion.None && effect.DurationMs > 0)
                .All(effect => !effect.Loop && seconds / Math.Max(0.2, effect.DurationMs / 1000.0) >= 1.0);
        if (finished)
        {
            _shotTimer?.Stop();
            Action? cb;
            lock (_gate)
            {
                cb = TakeGuideCallbackLocked();
            }
            cb?.Invoke();
        }
    }

    private static double KeyframeSequenceDuration(CameraShot shot) =>
        shot.Keyframes.Take(Math.Max(0, shot.Keyframes.Count - 1))
            .Sum(frame => Math.Max(0.05, frame.DurationMs / 1000.0));

    /// <summary>按关键帧序列插值：逐段用起始帧的时长与缓动，播完停在最后一帧。</summary>
    private static CameraState ComputeKeyframeState(CameraShot shot, double seconds)
    {
        var frames = shot.Keyframes;
        if (frames.Count == 0)
        {
            return new CameraState
            {
                Position = shot.Position,
                LookDirection = NormalizeVector(shot.LookDirection),
                UpDirection = NormalizeVector(shot.UpDirection),
                FieldOfView = shot.FieldOfView
            };
        }

        if (frames.Count == 1) return FromKeyframe(frames[0]);

        var elapsed = 0.0;
        for (var i = 0; i < frames.Count - 1; i++)
        {
            var segment = Math.Max(0.05, frames[i].DurationMs / 1000.0);
            if (seconds <= elapsed + segment)
            {
                var local = Math.Clamp((seconds - elapsed) / segment, 0, 1);
                return InterpolateKeyframes(frames[i], frames[i + 1], EasingFactory.Apply(frames[i].Easing, local));
            }

            elapsed += segment;
        }

        return FromKeyframe(frames[^1]);
    }

    private static CameraState FromKeyframe(CameraShotKeyframe frame) => new()
    {
        Position = frame.Position,
        LookDirection = NormalizeVector(frame.LookDirection),
        UpDirection = NormalizeVector(frame.UpDirection),
        FieldOfView = frame.FieldOfView
    };

    private static CameraState InterpolateKeyframes(CameraShotKeyframe from, CameraShotKeyframe to, double t)
    {
        var look = NormalizeVector(new Vector3D(
            from.LookDirection.X + (to.LookDirection.X - from.LookDirection.X) * t,
            from.LookDirection.Y + (to.LookDirection.Y - from.LookDirection.Y) * t,
            from.LookDirection.Z + (to.LookDirection.Z - from.LookDirection.Z) * t));
        var up = NormalizeVector(new Vector3D(
            from.UpDirection.X + (to.UpDirection.X - from.UpDirection.X) * t,
            from.UpDirection.Y + (to.UpDirection.Y - from.UpDirection.Y) * t,
            from.UpDirection.Z + (to.UpDirection.Z - from.UpDirection.Z) * t));

        return new CameraState
        {
            Position = new Point3D(
                from.Position.X + (to.Position.X - from.Position.X) * t,
                from.Position.Y + (to.Position.Y - from.Position.Y) * t,
                from.Position.Z + (to.Position.Z - from.Position.Z) * t),
            LookDirection = look,
            UpDirection = up,
            FieldOfView = from.FieldOfView + (to.FieldOfView - from.FieldOfView) * t
        };
    }

    /// <summary>按镜头起始机位依次叠加全部运镜效果，得到当前帧的相机状态。</summary>
    private static CameraState ComputeShotState(CameraShot shot, double seconds)
    {
        // 关键帧动画与运镜效果互斥：启用关键帧后只播放关键帧序列。
        if (shot.UseKeyframes) return ComputeKeyframeState(shot, seconds);

        var state = new CameraState
        {
            Position = shot.Position,
            LookDirection = NormalizeVector(shot.LookDirection),
            UpDirection = NormalizeVector(shot.UpDirection),
            FieldOfView = shot.FieldOfView
        };

        foreach (var effect in GetEffects(shot))
        {
            if (effect.Motion == CameraShotMotion.None || effect.DurationMs <= 0) continue;

            var duration = Math.Max(0.2, effect.DurationMs / 1000.0);
            var raw = seconds / duration;
            var progress = effect.Loop ? raw % 1.0 : Math.Min(raw, 1.0);
            var eased = EasingFactory.Apply(effect.Easing, progress);
            // 循环时用正弦做往返，单次播放时用缓动后的进度。
            var motionProgress = effect.Loop ? Math.Sin(progress * Math.PI * 2) : eased;
            ApplyEffect(ref state, effect, progress, eased, motionProgress);
        }

        return state;
    }

    private static void ApplyEffect(ref CameraState state, CameraShotEffect effect,
        double progress, double eased, double motionProgress)
    {
        switch (effect.Motion)
        {
            case CameraShotMotion.Dolly:
                state.Position += state.LookDirection * (effect.Amplitude * motionProgress);
                break;

            case CameraShotMotion.Orbit:
            {
                const double radius = 3.0;
                var target = state.Position + state.LookDirection * radius;
                var angle = effect.Amplitude * Math.PI / 180.0 * motionProgress;
                var offset = state.Position - target;
                var cos = Math.Cos(angle);
                var sin = Math.Sin(angle);
                state.Position = target + new Vector3D(
                    offset.X * cos - offset.Z * sin,
                    offset.Y,
                    offset.X * sin + offset.Z * cos);
                state.LookDirection = NormalizeVector(new Vector3D(
                    state.LookDirection.X * cos - state.LookDirection.Z * sin,
                    state.LookDirection.Y,
                    state.LookDirection.X * sin + state.LookDirection.Z * cos));
                break;
            }

            case CameraShotMotion.Zoom:
            {
                var factor = effect.Loop
                    ? 1 - 0.4 * effect.Amplitude * (0.5 - 0.5 * Math.Cos(progress * Math.PI * 2))
                    : 1 - 0.4 * effect.Amplitude * eased;
                state.FieldOfView = Math.Clamp(state.FieldOfView * factor, 5, 150);
                break;
            }

            case CameraShotMotion.Pan:
            {
                // 机位固定，只把朝向绕世界 Y 轴旋转：由正对目标逐渐转到斜侧。
                var angle = effect.Amplitude * Math.PI / 180.0 * motionProgress;
                var cos = Math.Cos(angle);
                var sin = Math.Sin(angle);
                state.LookDirection = NormalizeVector(new Vector3D(
                    state.LookDirection.X * cos + state.LookDirection.Z * sin,
                    state.LookDirection.Y,
                    -state.LookDirection.X * sin + state.LookDirection.Z * cos));
                state.UpDirection = NormalizeVector(new Vector3D(
                    state.UpDirection.X * cos + state.UpDirection.Z * sin,
                    state.UpDirection.Y,
                    -state.UpDirection.X * sin + state.UpDirection.Z * cos));
                break;
            }
        }
    }

    private static CameraState ToState(CameraShot shot) => new()
    {
        Position = shot.Position,
        LookDirection = NormalizeVector(shot.LookDirection),
        UpDirection = NormalizeVector(shot.UpDirection),
        FieldOfView = shot.FieldOfView
    };

    private static Vector3D NormalizeVector(Vector3D v)
    {
        if (v.LengthSquared < 1e-8) return new Vector3D(0, 0, 1);
        v.Normalize();
        return v;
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
        _shotTimer?.Stop();
        _shotClock.Reset();
        lock (_gate)
        {
            _activeShot = null;
            if (_timeline.Keyframes.Count == 0) return;
            _mode = CameraControlMode.Path;
        }
        _playback.Play();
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
        lock (_gate) _mode = CameraControlMode.Path;
        _playback.Stop();
        BroadcastPlaybackState();
    }

    /// <summary>跳转到指定时间并预览路径帧；空时间轴不改变当前相机。</summary>
    public void Seek(int timeMs)
    {
        _shotTimer?.Stop();
        _shotClock.Reset();
        lock (_gate)
        {
            _activeShot = null;
            if (_timeline.Keyframes.Count == 0)
            {
                _playback.Seek(0);
                BroadcastPlaybackState();
                return;
            }
            _mode = CameraControlMode.Path;
            HasExplicitCameraState = true;
        }
        _playback.Seek(timeMs);
        BroadcastPlaybackState();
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

    private static string ShotsFilePath
    {
        get
        {
            var dir = Path.Combine(AppConstants.AppDataPath, "Scene3D");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "camera_shots.json");
        }
    }

    private void LoadShots()
    {
        try
        {
            var path = ShotsFilePath;
            if (!File.Exists(path)) return;
            var dto = JsonSerializer.Deserialize<ShotsFileDto>(File.ReadAllText(path));
            if (dto == null) return;
            lock (_gate)
            {
                _shots.Clear();
                foreach (var item in dto.Shots) _shots.Add(item.ToShot());
            }
        }
        catch
        {
            // 镜头文件损坏时忽略，保持空列表。
        }
    }

    private void SaveShots()
    {
        try
        {
            ShotsFileDto dto;
            lock (_gate) dto = ShotsFileDto.From(_shots);
            File.WriteAllText(ShotsFilePath,
                JsonSerializer.Serialize(dto, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // 持久化失败不影响运行期。
        }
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

// ============ 持久化 DTO（Point3D/Vector3D 不可直接可靠反序列化，用扁平 DTO） ============

internal sealed class TimelineDto
{
    /// <summary>是否循环。</summary>
    public bool Loop { get; set; }

    /// <summary>关键帧列表。</summary>
    public List<KeyframeDto> Keyframes { get; set; } = new();

    /// <summary>从运行时时间轴构造 DTO。</summary>
    public static TimelineDto FromTimeline(CameraTimeline t) => new()
    {
        Loop = t.Loop,
        Keyframes = t.Keyframes.Select(k => new KeyframeDto
        {
            TimeMs = k.TimeMs,
            Label = k.Label,
            Easing = k.Easing.ToString(),
            Fov = k.FieldOfView,
            Pos = new Vec3Dto(k.Position.X, k.Position.Y, k.Position.Z),
            Look = new Vec3Dto(k.LookDirection.X, k.LookDirection.Y, k.LookDirection.Z),
            Up = new Vec3Dto(k.UpDirection.X, k.UpDirection.Y, k.UpDirection.Z)
        }).ToList()
    };

    /// <summary>还原为运行时时间轴。</summary>
    public CameraTimeline ToTimeline()
    {
        var t = new CameraTimeline { Loop = Loop };
        foreach (var k in Keyframes)
        {
            t.AddKeyframe(new CameraKeyframe
            {
                TimeMs = k.TimeMs,
                Label = k.Label ?? string.Empty,
                Easing = Enum.TryParse<EasingType>(k.Easing, out var e) ? e : EasingType.Linear,
                FieldOfView = k.Fov,
                Position = k.Pos.ToPoint3D(),
                LookDirection = k.Look.ToVector3D(),
                UpDirection = k.Up.ToVector3D()
            });
        }
        return t;
    }
}

internal sealed class KeyframeDto
{
    /// <summary>时间（毫秒）。</summary>
    public int TimeMs { get; set; }
    /// <summary>标签。</summary>
    public string Label { get; set; } = string.Empty;
    /// <summary>缓动类型名。</summary>
    public string Easing { get; set; } = "Linear";
    /// <summary>视场角（可选）。</summary>
    public double? Fov { get; set; }
    /// <summary>位置。</summary>
    public Vec3Dto Pos { get; set; } = new();
    /// <summary>朝向。</summary>
    public Vec3Dto Look { get; set; } = new();
    /// <summary>上方向。</summary>
    public Vec3Dto Up { get; set; } = new();
}

// ============ 镜头持久化 DTO ============

internal sealed class ShotsFileDto
{
    /// <summary>镜头列表。</summary>
    public List<ShotDto> Shots { get; set; } = new();

    /// <summary>从运行时镜头列表建立 DTO。</summary>
    public static ShotsFileDto From(IEnumerable<CameraShot> shots) => new()
    {
        Shots = shots.Select(ShotDto.From).ToList()
    };
}

internal sealed class ShotDto
{
    /// <summary>标识。</summary>
    public string Id { get; set; } = string.Empty;
    /// <summary>名称。</summary>
    public string Name { get; set; } = string.Empty;
    /// <summary>触发动作名（对局引导到达该动作时自动播放；None 表示不触发）。</summary>
    public GameAction TriggerAction { get; set; } = GameAction.None;
    /// <summary>位置。</summary>
    public Vec3Dto Pos { get; set; } = new();
    /// <summary>朝向。</summary>
    public Vec3Dto Look { get; set; } = new(0, 0, 1);
    /// <summary>上方向。</summary>
    public Vec3Dto Up { get; set; } = new(0, 1, 0);
    /// <summary>视场角。</summary>
    public double Fov { get; set; } = 60;
    /// <summary>运镜类型名。</summary>
    public string Motion { get; set; } = nameof(CameraShotMotion.None);
    /// <summary>时长（毫秒）。</summary>
    public int DurationMs { get; set; } = 6000;
    /// <summary>是否循环。</summary>
    public bool Loop { get; set; } = true;
    /// <summary>幅度。</summary>
    public double Amplitude { get; set; } = 1.0;
    /// <summary>缓动类型名。</summary>
    public string Easing { get; set; } = nameof(EasingType.CubicInOut);

    /// <summary>叠加的运镜效果。</summary>
    public List<ShotEffectDto> Effects { get; set; } = [];

    /// <summary>是否启用关键帧动画。</summary>
    public bool UseKeyframes { get; set; }

    /// <summary>关键帧列表。</summary>
    public List<ShotKeyframeDto> Keyframes { get; set; } = [];

    /// <summary>由运行时镜头建立 DTO。</summary>
    public static ShotDto From(CameraShot shot) => new()
    {
        Id = shot.Id,
        Name = shot.Name,
        TriggerAction = shot.TriggerAction,
        Pos = new Vec3Dto(shot.Position.X, shot.Position.Y, shot.Position.Z),
        Look = new Vec3Dto(shot.LookDirection.X, shot.LookDirection.Y, shot.LookDirection.Z),
        Up = new Vec3Dto(shot.UpDirection.X, shot.UpDirection.Y, shot.UpDirection.Z),
        Fov = shot.FieldOfView,
        Effects = shot.Effects.Select(ShotEffectDto.From).ToList(),
        UseKeyframes = shot.UseKeyframes,
        Keyframes = shot.Keyframes.Select(ShotKeyframeDto.From).ToList(),
        Motion = shot.Motion.ToString(),
        DurationMs = shot.DurationMs,
        Loop = shot.Loop,
        Amplitude = shot.Amplitude,
        Easing = shot.Easing.ToString()
    };

    /// <summary>还原为运行时镜头。</summary>
    public CameraShot ToShot()
    {
        var shot = new CameraShot
        {
            Id = string.IsNullOrWhiteSpace(Id) ? Guid.NewGuid().ToString("N") : Id,
            Name = Name ?? string.Empty,
            TriggerAction = TriggerAction,
            Position = Pos.ToPoint3D(),
            LookDirection = Look.ToVector3D(),
            UpDirection = Up.ToVector3D(),
            FieldOfView = Fov,
            Effects = Effects.Select(effect => effect.ToEffect()).ToList(),
            UseKeyframes = UseKeyframes,
            Keyframes = Keyframes.Select(frame => frame.ToKeyframe()).ToList(),
            Motion = Enum.TryParse<CameraShotMotion>(Motion, out var m) ? m : CameraShotMotion.None,
            DurationMs = DurationMs,
            Loop = Loop,
            Amplitude = Amplitude,
            Easing = Enum.TryParse<EasingType>(Easing, out var e) ? e : EasingType.CubicInOut
        };

        // 旧版镜头没有 Effects 字段，把单个运镜迁移成一个效果，便于在列表中继续编辑。
        if (shot.Effects.Count == 0 && shot.Motion != CameraShotMotion.None && shot.DurationMs > 0)
        {
            shot.Effects.Add(new CameraShotEffect
            {
                Motion = shot.Motion,
                DurationMs = shot.DurationMs,
                Loop = shot.Loop,
                Amplitude = shot.Amplitude,
                Easing = shot.Easing
            });
        }

        return shot;
    }
}

internal sealed class ShotKeyframeDto
{
    /// <summary>机位位置。</summary>
    public Vec3Dto Pos { get; set; } = new(0, 0, 0);
    /// <summary>看向方向。</summary>
    public Vec3Dto Look { get; set; } = new(0, 0, 1);
    /// <summary>上方向。</summary>
    public Vec3Dto Up { get; set; } = new(0, 1, 0);
    /// <summary>视场角。</summary>
    public double Fov { get; set; } = 60;
    /// <summary>过渡到下一帧的时长（毫秒）。</summary>
    public int DurationMs { get; set; } = 2000;
    /// <summary>缓动类型名。</summary>
    public string Easing { get; set; } = nameof(EasingType.CubicInOut);

    /// <summary>由运行时关键帧建立 DTO。</summary>
    public static ShotKeyframeDto From(CameraShotKeyframe frame) => new()
    {
        Pos = new Vec3Dto(frame.Position.X, frame.Position.Y, frame.Position.Z),
        Look = new Vec3Dto(frame.LookDirection.X, frame.LookDirection.Y, frame.LookDirection.Z),
        Up = new Vec3Dto(frame.UpDirection.X, frame.UpDirection.Y, frame.UpDirection.Z),
        Fov = frame.FieldOfView,
        DurationMs = frame.DurationMs,
        Easing = frame.Easing.ToString()
    };

    /// <summary>还原为运行时关键帧。</summary>
    public CameraShotKeyframe ToKeyframe() => new()
    {
        Position = Pos.ToPoint3D(),
        LookDirection = Look.ToVector3D(),
        UpDirection = Up.ToVector3D(),
        FieldOfView = Fov,
        DurationMs = DurationMs,
        Easing = Enum.TryParse<EasingType>(Easing, out var e) ? e : EasingType.CubicInOut
    };
}

internal sealed class ShotEffectDto
{
    /// <summary>运镜类型名。</summary>
    public string Motion { get; set; } = nameof(CameraShotMotion.Dolly);
    /// <summary>时长（毫秒）。</summary>
    public int DurationMs { get; set; } = 6000;
    /// <summary>是否循环。</summary>
    public bool Loop { get; set; } = true;
    /// <summary>幅度。</summary>
    public double Amplitude { get; set; } = 1.0;
    /// <summary>缓动类型名。</summary>
    public string Easing { get; set; } = nameof(EasingType.CubicInOut);

    /// <summary>由运行时效果建立 DTO。</summary>
    public static ShotEffectDto From(CameraShotEffect effect) => new()
    {
        Motion = effect.Motion.ToString(),
        DurationMs = effect.DurationMs,
        Loop = effect.Loop,
        Amplitude = effect.Amplitude,
        Easing = effect.Easing.ToString()
    };

    /// <summary>还原为运行时效果。</summary>
    public CameraShotEffect ToEffect() => new()
    {
        Motion = Enum.TryParse<CameraShotMotion>(Motion, out var m) ? m : CameraShotMotion.Dolly,
        DurationMs = DurationMs,
        Loop = Loop,
        Amplitude = Amplitude,
        Easing = Enum.TryParse<EasingType>(Easing, out var e) ? e : EasingType.CubicInOut
    };
}

internal sealed class Vec3Dto
{
    /// <summary>X。</summary>
    public double X { get; set; }
    /// <summary>Y。</summary>
    public double Y { get; set; }
    /// <summary>Z。</summary>
    public double Z { get; set; }

    /// <summary>默认构造（反序列化用）。</summary>
    public Vec3Dto() { }

    /// <summary>用三分量构造。</summary>
    public Vec3Dto(double x, double y, double z) { X = x; Y = y; Z = z; }

    /// <summary>转为 <see cref="Point3D"/>。</summary>
    public Point3D ToPoint3D() => new(X, Y, Z);

    /// <summary>转为 <see cref="Vector3D"/>。</summary>
    public Vector3D ToVector3D() => new(X, Y, Z);
}
