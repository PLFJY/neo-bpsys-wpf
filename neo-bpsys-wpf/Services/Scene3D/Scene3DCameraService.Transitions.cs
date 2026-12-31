using neo_bpsys_wpf.Core.Enums;
using neo_bpsys_wpf.Core.Models.Scene3D;
using neo_bpsys_wpf.Core.Services.Scene3D;

namespace neo_bpsys_wpf.Services.Scene3D;

/// <summary>由共享 UTC 时间采样的淡出淡入转场。</summary>
/// <param name="StartedAt">开始 UTC 毫秒。</param>
/// <param name="DurationMs">完整转场时长。</param>
/// <param name="Easing">缓动。</param>
public sealed record Scene3DCameraFade(long StartedAt, int DurationMs, EasingType Easing)
{
    /// <summary>宿主缓动函数的均匀采样，供客户端按共同时间插值。</summary>
    public IReadOnlyList<double> Samples { get; } = Enumerable.Range(0, 65).Select(index => EasingFactory.Apply(Easing, index / 64.0)).ToArray();
}

public partial class Scene3DCameraService
{
    private Scene3DCameraFade? _fade;
    private DirectorTransition? _requestedTransition;
    private long _cameraCutRevision;
    /// <summary>显式直接或淡入淡出切换的机位代次，供客户端清空跨机位插值。</summary>
    public long CameraCutRevision => _cameraCutRevision;
    private bool _transitionMoving;
    private CameraShotKeyframe? _transitionFrom;
    private CameraShotKeyframe? _transitionTo;
    private int _transitionMs;
    private EasingType _transitionEasing;
    /// <summary>当前淡出淡入转场；客户端按统一时间计算透明度。</summary>
    public Scene3DCameraFade? Fade => _fade;
    /// <summary>转场开始或取消。</summary>
    public event EventHandler? TransitionChanged;
    /// <summary>目标镜头到达初始姿态，开始播放自身运镜。</summary>
    public event EventHandler<CameraShot>? ShotPlaybackStarted;
    private void CancelTransition()
    {
        _transitionMoving = false; _requestedTransition = null;
        if (_fade == null) return;
        _fade = null;
        RunOnUi(() => TransitionChanged?.Invoke(this, EventArgs.Empty));
    }
    private void BeginSmoothTransition(CameraShot shot, int durationMs, EasingType easing)
    {
        static CameraShotKeyframe Frame(CameraState state) => new() { Position = state.Position,
            LookDirection = state.LookDirection, UpDirection = state.UpDirection, FieldOfView = state.FieldOfView };
        _transitionFrom = Frame(GetCurrentState());
        _transitionTo = Frame(ComputeShotState(shot, 0));
        _transitionMs = durationMs; _transitionEasing = easing; _transitionMoving = true;
        _shotClock.Restart(); EnsureShotTimer(); _shotTimer!.Start();
    }
    private bool TickSmoothTransition()
    {
        if (!_transitionMoving) return false;
        var progress = Math.Clamp(_shotClock.Elapsed.TotalMilliseconds / _transitionMs, 0, 1);
        var pose = InterpolateKeyframes(_transitionFrom!, _transitionTo!, EasingFactory.Apply(_transitionEasing, progress), true);
        lock (_gate) { CurrentState = pose; HasExplicitCameraState = true; }
        BroadcastState(pose);
        if (progress >= 1) { _transitionMoving = false; OnShotSwitchTick(null, EventArgs.Empty); }
        return true;
    }
}
