using System.Collections.ObjectModel;
using neo_bpsys_wpf.Core.Enums;
using neo_bpsys_wpf.Core.Models.Scene3D;
using neo_bpsys_wpf.Services.Scene3D;

namespace neo_bpsys_wpf.ViewModels.Pages;

/// <summary>本地化的导演选项。</summary>
/// <param name="Value">实际选项值。</param>
/// <param name="Label">用户可见名称。</param>
public sealed record DirectorChoice<T>(T Value, string Label);

/// <summary>事件绑定编辑项。</summary>
/// <param name="Binding">独立的方案草稿绑定。</param>
/// <param name="Label">本地化事件名称。</param>
public sealed record DirectorBindingEditorItem(DirectorEventBinding Binding, string Label);

public partial class Scene3DPageViewModel
{
    private DirectorPlan? _directorPlanEditor;
    private DirectorBindingEditorItem? _selectedDirectorBinding;
    /// <summary>当前方案的绑定编辑列表。</summary>
    public ObservableCollection<DirectorBindingEditorItem> DirectorBindings { get; } = [];
    /// <summary>是否具有可编辑的新事件方案。</summary>
    public bool HasDirectorPlan => _directorPlanEditor != null;
    /// <summary>是否仍使用旧触发配置。</summary>
    public bool UsesLegacyDirector => !HasDirectorPlan;
    /// <summary>事件方案模式说明。</summary>
    public string DirectorPlanModeLabel => ModelText(HasDirectorPlan ? "Scene3DDirectorPlanMode" : "Scene3DLegacyDirectorMode");
    /// <summary>保存入口的当前操作名称。</summary>
    public string DirectorPlanSaveLabel => ModelText(_webState?.IsEditing == true ? "Scene3DApplySceneDraft" : "Scene3DSaveDirectorBindings");
    /// <summary>当前选中的事件绑定。</summary>
    public DirectorBindingEditorItem? SelectedDirectorBinding
    {
        get => _selectedDirectorBinding;
        set { _selectedDirectorBinding = value; OnPropertyChanged(); OnPropertyChanged(nameof(DirectorBindingStatus)); OnPropertyChanged(nameof(CanTriggerDirectorBinding)); }
    }
    /// <summary>当前目标引用的可用状态。</summary>
    public string DirectorBindingStatus => SelectedDirectorBinding?.Binding is not { } binding ? ""
        : !binding.IsEnabled ? ModelText("Scene3DBindingDisabled")
        : !CameraShots.Any(shot => shot.Id == binding.ShotId && Scene3DCameraService.IsShotDataValid(shot)) || binding.EndBehavior == DirectorShotEnd.ReturnShot && !CameraShots.Any(shot => shot.Id == binding.ReturnShotId && Scene3DCameraService.IsShotDataValid(shot))
            ? ModelText("Scene3DBindingUnavailable") : "";
    /// <summary>当前是否允许将已保存绑定手动触发到直播输出。</summary>
    public bool CanTriggerDirectorBinding => HasDirectorPlan && _webState?.IsEditing != true && SelectedDirectorBinding != null;
    /// <summary>主动触发选中事件的已保存绑定；未保存的编辑不用于直播。</summary>
    /// <returns>触发成功时返回 true。</returns>
    public bool TriggerSelectedDirectorBinding() => CanTriggerDirectorBinding && SelectedDirectorBinding is { } item && _guide?.TriggerEventManually(item.Binding.Event) == true;
    /// <summary>旧触发字段的本地化动作选项，保留实际 GameAction 值。</summary>
    public IReadOnlyList<DirectorChoice<GameAction>> LocalizedGameActionOptions => Enum.GetValues<GameAction>()
        .Select(action => new DirectorChoice<GameAction>(action, ModelText(action == GameAction.None ? "Scene3DTriggerNone" : "Scene3DDirectorEvent" + action))).ToArray();
    /// <summary>供镜头、关键帧和转场共用的本地化缓动选项。</summary>
    public IReadOnlyList<DirectorChoice<EasingType>> LocalizedEasingOptions => Enum.GetValues<EasingType>()
        .Select(value => new DirectorChoice<EasingType>(value, ModelText("Scene3DEasing" + value))).ToArray();
    /// <summary>转场方式选项。</summary>
    public IReadOnlyList<DirectorChoice<DirectorTransition>> DirectorTransitionOptions => Enum.GetValues<DirectorTransition>()
        .Select(value => new DirectorChoice<DirectorTransition>(value, ModelText("Scene3DTransition" + value))).ToArray();
    /// <summary>镜头结束行为选项。</summary>
    public IReadOnlyList<DirectorChoice<DirectorShotEnd>> DirectorEndOptions => Enum.GetValues<DirectorShotEnd>()
        .Select(value => new DirectorChoice<DirectorShotEnd>(value, ModelText("Scene3DShotEnd" + value))).ToArray();
    /// <summary>手动接管恢复策略选项。</summary>
    public IReadOnlyList<DirectorChoice<DirectorManualRecovery>> DirectorRecoveryOptions => Enum.GetValues<DirectorManualRecovery>()
        .Select(value => new DirectorChoice<DirectorManualRecovery>(value, ModelText("Scene3DRecovery" + value))).ToArray();
    /// <summary>手动接管恢复策略草稿。</summary>
    public DirectorManualRecovery DirectorRecovery
    {
        get => _directorPlanEditor?.ManualRecovery ?? DirectorManualRecovery.AfterCompletion;
        set { if (_directorPlanEditor == null) return; _directorPlanEditor.ManualRecovery = value; OnPropertyChanged(); }
    }
    private void RefreshDirectorBindings()
    {
        var selected = SelectedDirectorBinding?.Binding.Event;
        _directorPlanEditor = _webState?.IsEditing == true ? _webState.DraftDirectorPlan : _camera?.DirectorPlan;
        DirectorBindings.Clear();
        if (_directorPlanEditor != null)
            foreach (var binding in _directorPlanEditor.Bindings)
                DirectorBindings.Add(new(binding, ModelText("Scene3DDirectorEvent" + binding.Event)));
        SelectedDirectorBinding = DirectorBindings.FirstOrDefault(item => item.Binding.Event == selected) ?? DirectorBindings.FirstOrDefault();
        OnPropertyChanged(nameof(HasDirectorPlan)); OnPropertyChanged(nameof(UsesLegacyDirector)); OnPropertyChanged(nameof(CanEditLegacyCamera));
        OnPropertyChanged(nameof(DirectorPlanModeLabel)); OnPropertyChanged(nameof(DirectorRecovery)); OnPropertyChanged(nameof(DirectorPlanSaveLabel)); OnPropertyChanged(nameof(CanTriggerDirectorBinding));
    }
    private void OnDirectorBindingsChanged(object? sender, EventArgs e)
    { if (_webState?.IsEditing != true) RefreshDirectorBindings(); }

    /// <summary>显式启用并迁移旧触发配置，或恢复按当前站位构图的默认方案。</summary>
    /// <param name="restore">是否恢复全部默认事件绑定及内置机位。</param>
    /// <returns>成功时返回 true；场景编辑期间只暂存。</returns>
    public bool EnableDirectorBindings(bool restore)
    {
        if (_webState?.IsEditing == true && _characters != null)
        {
            var plan = restore ? Scene3DDefaultDirectorPlan.Create() : Scene3DDefaultDirectorPlan.CreateMigrated(CameraShots);
            var poses = _characters.Slots.Select(state => _webState.GetDraft(state.Slot) is { } draft
                ? new Scene3DCharacterSlotState(state.Slot, state.DisplayName, draft.X, draft.Y, draft.Z, draft.Yaw, draft.Scale)
                : state).ToArray();
            _webState.SetDirectorPlanDraft(plan, Scene3DDefaultDirectorPlan.CreateShots(poses), restore);
            RefreshCameraShots(); RefreshDirectorBindings(); return true;
        }
        var result = _guide?.EnableEventDirector(restore) == true;
        if (result) { RefreshCameraShots(); RefreshDirectorBindings(); }
        return result;
    }
    /// <summary>保存独立编辑的事件方案。</summary>
    /// <returns>保存成功时返回 true。</returns>
    public bool SaveDirectorBindings() => _webState?.IsEditing != true && _directorPlanEditor != null && _camera?.SaveDirectorPlan(_directorPlanEditor) == true;

    /// <summary>将有效的镜头选择写入当前事件绑定；列表刷新造成的空选中不清除已有引用。</summary>
    /// <param name="shotId">已列出的镜头稳定 ID。</param>
    /// <param name="returnShot">是否更新结束后返回镜头。</param>
    public void SelectDirectorBindingShot(string shotId, bool returnShot)
    {
        if (SelectedDirectorBinding is not { } item || !CameraShots.Any(shot => shot.Id == shotId)) return;
        if (returnShot) item.Binding.ReturnShotId = shotId;
        else item.Binding.ShotId = shotId;
        OnPropertyChanged(nameof(DirectorBindingStatus));
    }
}
