using System.Windows.Threading;
using neo_bpsys_wpf.Core.Enums;
using neo_bpsys_wpf.Core.Models.Scene3D;

namespace neo_bpsys_wpf.Services.Scene3D;

public sealed partial class Scene3DGuideCameraService
{
    private DirectorEventBinding? _activeBinding;
    private DirectorEventBinding? _manualBinding;
    private DirectorEventBinding? _pendingManualBinding;
    private DispatcherTimer? _bindingTimer;
    private DirectorEvent? _pendingLineupEvent;
    private bool _survivorsWereComplete;
    private bool _lineupWasComplete;
    private int _defaultIdleShotIndex = -1;
    private (int, GameAction)? _lastDirectorStep;
    private DirectorEvent? _lastSmartDirectorEvent;
    /// <summary>是否使用独立事件绑定；否则保持原引导运镜流程。</summary>
    public bool UsesEventDirector => _camera.DirectorPlan != null;

    /// <summary>启用事件导演并迁移旧触发设置，或显式恢复内置方案与机位。</summary>
    /// <param name="restoreDefaults">是否恢复默认并重新按当前站位构图。</param>
    /// <returns>方案保存成功时返回 true。</returns>
    public bool EnableEventDirector(bool restoreDefaults)
    {
        var plan = restoreDefaults ? Scene3DDefaultDirectorPlan.Create() : Scene3DDefaultDirectorPlan.CreateMigrated(_camera.Shots);
        return _camera.SaveDirectorPlan(plan, Scene3DDefaultDirectorPlan.CreateShots(_characters.Slots), restoreDefaults);
    }
    /// <summary>由用户主动触发已保存事件绑定，进入手动接管并执行该绑定的结束行为。</summary>
    /// <param name="kind">要触发的业务事件。</param>
    /// <returns>存在启用且可用的已保存绑定时返回 true。</returns>
    public bool TriggerEventManually(DirectorEvent kind)
    {
        var binding = _camera.DirectorPlan?.Bindings.FirstOrDefault(binding => binding.Event == kind && binding.IsEnabled);
        var resource = binding == null ? null : _camera.Shots.FirstOrDefault(shot => shot.Id == binding.ShotId);
        resource = SelectDefaultIdleShot(kind, binding, resource);
        if (binding == null || resource == null || !Scene3DCameraService.IsShotDataValid(resource) || !_settings.Settings.IsScene3DEnabled) return false;
        var shot = resource.Clone();
        MakeBindingLoop(shot, binding);
        _pendingManualBinding = binding.Clone();
        try { _camera.ActivateShot(shot, true, binding.Transition, binding.TransitionMs, binding.TransitionEasing); }
        finally { _pendingManualBinding = null; }
        return true;
    }
    private static void MakeBindingLoop(CameraShot shot, DirectorEventBinding binding)
    {
        if (binding.EndBehavior != DirectorShotEnd.Loop) return;
        if (shot.UseKeyframes) shot.KeyframeLoop = true;
        else { shot.Loop = true; foreach (var effect in shot.Effects) effect.Loop = true; }
    }
    private void CompleteManualBinding()
    {
        var binding = _manualBinding;
        if (binding == null) return;
        _manualBinding = null; _bindingTimer?.Stop();
        if (binding.EndBehavior == DirectorShotEnd.ResumeAutomatic) ResumeAutomatic();
        else if (binding.EndBehavior == DirectorShotEnd.ReturnShot && _camera.Shots.FirstOrDefault(shot => shot.Id == binding.ReturnShotId) is { } target && Scene3DCameraService.IsShotDataValid(target))
        {
            var returned = binding.Clone(); returned.ShotId = target.Id; returned.EndBehavior = DirectorShotEnd.Hold;
            _pendingManualBinding = returned;
            try { _camera.ActivateShot(target.Clone(), true, binding.Transition, binding.TransitionMs, binding.TransitionEasing); }
            finally { _pendingManualBinding = null; }
        }
    }
    private void EnsureNewSceneDirector()
    {
        if (_settings.Settings.IsScene3DEnabled && (_sceneContent.Configurations.IsSceneScoped || !_sceneContent.Configurations.HasExistingLegacyConfiguration) && !_camera.HasCameraConfigurationFile && _camera.ShotsStorageError == null)
            EnableEventDirector(false);
    }
    private void OnDirectorPlanChanged(object? sender, EventArgs e) => OnPropertyChanged(nameof(UsesEventDirector));
    private void UpdateLineupCompletionFlags()
    {
        var survivors = _characters.Slots.Where(slot => slot.Slot != Scene3DCharacterSlot.Hunter).All(slot => slot.Entry != null);
        var all = survivors && _characters.GetSlot(Scene3DCharacterSlot.Hunter).Entry != null;
        if (!survivors) _survivorsWereComplete = false;
        if (!all) _lineupWasComplete = false;
        if (_pendingLineupEvent == DirectorEvent.LineupCompleted && !all || _pendingLineupEvent == DirectorEvent.SurvivorsCompleted && !survivors)
            _pendingLineupEvent = null;
    }
    private void OnLineupResourceChanged(object? sender, Scene3DCharacterSlot slot) => UpdateLineupCompletionFlags();
    private void InitializeDirectorLineup()
    {
        _lastDirectorStep = null; _lastSmartDirectorEvent = null; _pendingLineupEvent = null;
        _survivorsWereComplete = _characters.Slots.Where(slot => slot.Slot != Scene3DCharacterSlot.Hunter).All(slot => slot.Entry != null);
        _lineupWasComplete = _survivorsWereComplete && _characters.GetSlot(Scene3DCharacterSlot.Hunter).Entry != null;
    }
    private void OnDirectorGameChanged(object? sender, EventArgs e) => RunOnUi(() =>
    {
        InitializeDirectorLineup();
        if (!UsesEventDirector) return;
        StopEverything(); _guidanceWasStarted = _guidance.IsGuidanceStarted; RecomputePaused();
        RequestDirectorEvent(DirectorEvent.GameChanged, AutomaticPriority.Guidance);
    });
    private void OnDirectorPick(Scene3DCharacterSlot slot)
    {
        var kind = slot switch
        {
            Scene3DCharacterSlot.Survivor1 => DirectorEvent.Survivor1Picked,
            Scene3DCharacterSlot.Survivor2 => DirectorEvent.Survivor2Picked,
            Scene3DCharacterSlot.Survivor3 => DirectorEvent.Survivor3Picked,
            Scene3DCharacterSlot.Survivor4 => DirectorEvent.Survivor4Picked, _ => DirectorEvent.HunterPicked
        };
        var binding = _camera.DirectorPlan?.Bindings.FirstOrDefault(item => item.Event == kind && item.IsEnabled);
        var alreadyFramingTarget = binding != null && _automaticShotId == binding.ShotId && _activeBinding?.Event == kind &&
            _activePriority == AutomaticPriority.Guidance;
        if (!alreadyFramingTarget) RequestDirectorEvent(kind, AutomaticPriority.Pick);
        var survivors = _characters.Slots.Where(s => s.Slot != Scene3DCharacterSlot.Hunter).All(s => s.Entry != null);
        var all = survivors && _characters.GetSlot(Scene3DCharacterSlot.Hunter).Entry != null;
        DirectorEvent? completed = all && !_lineupWasComplete ? DirectorEvent.LineupCompleted
            : survivors && !_survivorsWereComplete ? DirectorEvent.SurvivorsCompleted : null;
        _survivorsWereComplete = survivors; _lineupWasComplete = all;
        if (completed.HasValue && CanAutoPlay)
        {
            if (_activePriority == AutomaticPriority.Pick) _pendingLineupEvent = completed;
            else RequestDirectorEvent(completed.Value, AutomaticPriority.Pick);
        }
    }
    private bool RequestDirectorEvent(DirectorEvent kind, AutomaticPriority priority, bool final = false)
    {
        var plan = _camera.DirectorPlan;
        var binding = plan?.Bindings.FirstOrDefault(binding => binding.Event == kind && binding.IsEnabled);
        var resource = binding == null ? null : _camera.Shots.FirstOrDefault(shot => shot.Id == binding.ShotId);
        if (resource != null) resource = SelectDefaultIdleShot(kind, binding, resource);
        if (binding == null || resource == null || !Scene3DCameraService.IsShotDataValid(resource)) return false;
        if (_userTakenOver && priority >= AutomaticPriority.Guidance && plan!.ManualRecovery == DirectorManualRecovery.OnNextEvent) ResumeAutomatic();
        var phase = _phaseProvider?.CurrentPhase;
        var finalAllowed = final && _settings.Settings.IsScene3DEnabled && _enabled && !_disabledByScene && !_userTakenOver && _directEditClip == null &&
            (string.IsNullOrEmpty(phase) || !AreaSelectionAndLaterPhases.Contains(phase));
        if ((!CanAutoPlay && !finalAllowed) || (final && _finalShotId != null)) return false;
        if (_activePriority > priority)
        {
            if (final) _pendingFinalShot = true;
            return false;
        }
        StopIdle(); _bindingTimer?.Stop();
        _camera.StopGuideMove(); StopIdle();
        var shot = resource.Clone();
        MakeBindingLoop(shot, binding);
        _activeBinding = binding.Clone(); _activePriority = priority;
        _automaticShotId = shot.Id; _finalShotId = final ? shot.Id : null; _moveActive = false;
        _camera.ActivateShot(shot, false, binding.Transition, binding.TransitionMs, binding.TransitionEasing);
        return true;
    }
    private CameraShot? SelectDefaultIdleShot(DirectorEvent kind, DirectorEventBinding? binding, CameraShot? fallback)
    {
        if (kind != DirectorEvent.Idle || binding?.ShotId != "director.builtin.9" ||
            !Scene3DDefaultDirectorPlan.IsDefaultPlan(_camera.DirectorPlan)) return fallback;
        var idleShots = _camera.Shots.Select(shot => (Shot: shot,
                Id: int.TryParse(shot.Id.Replace("director.builtin.", "", StringComparison.Ordinal), out var id) ? id : -1))
            .Where(item => item.Id is >= 9 and <= 13).OrderBy(item => item.Id).Select(item => item.Shot).ToArray();
        if (idleShots.Length == 0) return fallback;
        _defaultIdleShotIndex = (_defaultIdleShotIndex + 1) % idleShots.Length;
        return idleShots[_defaultIdleShotIndex];
    }
    private void OnDirectorShotStarted(object? sender, CameraShot shot)
    {
        var binding = _userTakenOver && _manualShotId == shot.Id ? _manualBinding
            : _automaticShotId == shot.Id ? _activeBinding : null;
        if (binding == null || Scene3DCameraService.HasMotion(shot) || binding.EndBehavior == DirectorShotEnd.Loop) return;
        _bindingTimer ??= new DispatcherTimer(DispatcherPriority.Background);
        _bindingTimer.Tick -= OnBindingStaticCompleted; _bindingTimer.Tick += OnBindingStaticCompleted;
        _bindingTimer.Interval = TimeSpan.FromMilliseconds(binding.HoldDurationMs); _bindingTimer.Start();
    }
    private void OnBindingStaticCompleted(object? sender, EventArgs e)
    {
        _bindingTimer?.Stop();
        if (_userTakenOver && _manualBinding != null) CompleteManualBinding(); else CompleteDirectorBinding();
    }
    private void CompleteDirectorBinding()
    {
        var binding = _activeBinding;
        if (binding == null) return;
        _activeBinding = null; _bindingTimer?.Stop();
        var wasFinal = _finalShotId != null;
        _automaticShotId = null; _activePriority = AutomaticPriority.None;
        if (_pendingFinalShot)
        {
            _pendingFinalShot = false; _pendingLineupEvent = null;
            if (RequestDirectorEvent(DirectorEvent.EndGuidance, AutomaticPriority.Guidance, true)) return;
        }
        if (_pendingLineupEvent is { } completed)
        {
            _pendingLineupEvent = null;
            if (RequestDirectorEvent(completed, AutomaticPriority.Pick)) return;
        }
        if (binding.EndBehavior == DirectorShotEnd.ReturnShot && binding.ReturnShotId is { } id && _camera.Shots.FirstOrDefault(shot => shot.Id == id) is { } target && Scene3DCameraService.IsShotDataValid(target) && (CanAutoPlay || wasFinal && _settings.Settings.IsScene3DEnabled && _enabled && !_userTakenOver))
        {
            var returned = binding.Clone(); returned.EndBehavior = DirectorShotEnd.Hold; returned.ShotId = id;
            _activeBinding = returned; _automaticShotId = id; _activePriority = AutomaticPriority.Guidance;
            _finalShotId = wasFinal ? id : null;
            _camera.ActivateShot(target.Clone(), false, binding.Transition, binding.TransitionMs, binding.TransitionEasing);
        }
        else if (!wasFinal && binding.EndBehavior == DirectorShotEnd.ResumeAutomatic && CanAutoPlay) ScheduleIdle();
    }
}
