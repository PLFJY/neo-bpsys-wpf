using System.IO;
using neo_bpsys_wpf.Core.Models.Scene3D;

namespace neo_bpsys_wpf.Services.Scene3D;

public partial class Scene3DCameraService
{
    private DirectorPlan? _directorPlan;
    internal bool HasCameraConfigurationFile { get; private set; }
    /// <summary>当前事件导演方案的独立快照；空值表示沿用原引导运镜。</summary>
    public DirectorPlan? DirectorPlan { get { lock (_gate) return _directorPlan?.Clone(); } }
    /// <summary>事件导演方案变更。</summary>
    public event EventHandler? DirectorPlanChanged;

    internal static void ValidateShotPlayback(CameraShotPlayback? playback)
    {
        if (playback == null) return;
        if (!Enum.IsDefined(playback.Transition) || !Enum.IsDefined(playback.TransitionEasing) || !Enum.IsDefined(playback.EndBehavior) ||
            playback.TransitionMs is < 0 or > 10000 || playback.HoldDurationMs is < 100 or > 600000)
            throw new InvalidDataException("Invalid shot playback settings.");
    }
    /// <summary>检查镜头直接播放的设置和返回镜头引用是否可用，不检查事件绑定的独立设置。</summary>
    /// <param name="shot">待播放的镜头。</param>
    /// <returns>镜头直接播放配置有效时返回 true。</returns>
    public bool CanPlayShotDirectly(CameraShot shot)
    {
        try { ValidateShotNumbers(shot); ValidateShotPlayback(shot.Playback); }
        catch (InvalidDataException) { return false; }
        return shot.Playback is not { EndBehavior: DirectorShotEnd.ReturnShot } playback ||
            Shots.Any(target => target.Id == playback.ReturnShotId);
    }
    internal static CameraShot ShotForDirectPlayback(CameraShot source)
    {
        var shot = source.Clone();
        if (shot.Playback?.EndBehavior == DirectorShotEnd.Loop)
        {
            if (shot.UseKeyframes) shot.KeyframeLoop = true;
            else { shot.Loop = true; foreach (var effect in shot.Effects) effect.Loop = true; }
        }
        return shot;
    }
    internal static DirectorEventBinding? ShotPlaybackBinding(CameraShot shot) => shot.Playback is not { } playback ? null : new()
    {
        Event = DirectorEvent.Manual, ShotId = shot.Id, Transition = playback.Transition, TransitionMs = playback.TransitionMs,
        TransitionEasing = playback.TransitionEasing, EndBehavior = playback.EndBehavior, ReturnShotId = playback.ReturnShotId,
        HoldDurationMs = playback.HoldDurationMs
    };

    internal static void ValidateDirectorPlan(DirectorPlan? plan)
    {
        if (plan == null) return;
        if (plan.Version != 1 || plan.Bindings == null || !Enum.IsDefined(plan.ManualRecovery) ||
            plan.Bindings.Any(binding => binding == null || !Enum.IsDefined(binding.Event) || !Enum.IsDefined(binding.Transition) ||
                !Enum.IsDefined(binding.EndBehavior) || !Enum.IsDefined(binding.TransitionEasing) || binding.TransitionMs is < 0 or > 10000 ||
                binding.HoldDurationMs is < 100 or > 600000 || (binding.IsEnabled && (string.IsNullOrWhiteSpace(binding.ShotId) ||
                (binding.EndBehavior == DirectorShotEnd.ReturnShot && string.IsNullOrWhiteSpace(binding.ReturnShotId))))) ||
            plan.Bindings.Select(binding => binding.Event).Distinct().Count() != plan.Bindings.Count)
            throw new InvalidDataException("Invalid director plan.");
    }

    /// <summary>显式启用或保存事件导演方案，并可增量添加默认镜头；保存失败保留旧配置。</summary>
    /// <param name="plan">完整方案。</param>
    /// <param name="shots">新增镜头；已有稳定 ID 不覆盖。</param>
    /// <returns>保存成功时返回 true。</returns>
    /// <exception cref="InvalidDataException">方案违反版本或绑定契约。</exception>
    /// <param name="replaceExistingShots">显式恢复默认时是否替换传入稳定 ID 的已有镜头。</param>
    public bool SaveDirectorPlan(DirectorPlan plan, IEnumerable<CameraShot>? shots = null, bool replaceExistingShots = false)
    {
        ValidateDirectorPlan(plan);
        lock (_gate)
        {
            if (_shotsLoadFailed) return false;
            var original = _directorPlan;
            var previous = _shots.ToArray();
            if (shots != null)
                foreach (var shot in shots)
                {
                    var index = _shots.FindIndex(existing => existing.Id == shot.Id);
                    if (index < 0) _shots.Add(shot.Clone()); else if (replaceExistingShots) _shots[index] = shot.Clone();
                }
            _directorPlan = plan.Clone();
            if (!SaveShots()) { _directorPlan = original; _shots.Clear(); _shots.AddRange(previous); return false; }
        }
        RaiseShotsChanged();
        DirectorPlanChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }
}
