using System.Text.Json.Serialization;
using neo_bpsys_wpf.Core.Enums;

namespace neo_bpsys_wpf.Core.Models.Scene3D;

/// <summary>DirectorEvent 的业务选项。</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum DirectorEvent
{
    /// <summary>对局引导开始。</summary>
    GuidanceStarted,
    /// <summary>进入禁用地图。</summary>
    BanMap,
    /// <summary>进入选择地图。</summary>
    PickMap,
    /// <summary>进入选择阵营。</summary>
    PickCamp,
    /// <summary>进入禁用求生者。</summary>
    BanSur,
    /// <summary>进入禁用监管者。</summary>
    BanHun,
    /// <summary>进入选择求生者。</summary>
    PickSur,
    /// <summary>进入选择监管者。</summary>
    PickHun,
    /// <summary>进入求生者天赋选择。</summary>
    PickSurTalent,
    /// <summary>进入监管者天赋选择。</summary>
    PickHunTalent,
    /// <summary>分配角色。</summary>
    DistributeChara,
    /// <summary>对局引导结束。</summary>
    EndGuidance,
    /// <summary>求生者 1 完成选角。</summary>
    Survivor1Picked,
    /// <summary>求生者 2 完成选角。</summary>
    Survivor2Picked,
    /// <summary>求生者 3 完成选角。</summary>
    Survivor3Picked,
    /// <summary>求生者 4 完成选角。</summary>
    Survivor4Picked,
    /// <summary>监管者完成选角。</summary>
    HunterPicked,
    /// <summary>求生者阵容选定完成。</summary>
    SurvivorsCompleted,
    /// <summary>全部阵容选定完成。</summary>
    LineupCompleted,
    /// <summary>切换或重置对局。</summary>
    GameChanged,
    /// <summary>空闲。</summary>
    Idle,
    /// <summary>用户主动触发。</summary>
    Manual,
}

/// <summary>DirectorShotEnd 的业务选项。</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum DirectorShotEnd
{
    /// <summary>保持最终姿态。</summary>
    Hold,
    /// <summary>返回指定镜头。</summary>
    ReturnShot,
    /// <summary>恢复自动运镜。</summary>
    ResumeAutomatic,
    /// <summary>持续循环。</summary>
    Loop,
}

/// <summary>DirectorManualRecovery 的业务选项。</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum DirectorManualRecovery
{
    /// <summary>有限镜头结束后恢复。</summary>
    AfterCompletion,
    /// <summary>仅手动恢复。</summary>
    Manual,
    /// <summary>经过指定时间恢复。</summary>
    AfterTimeout,
    /// <summary>下一有效业务事件恢复。</summary>
    OnNextEvent,
}

/// <summary>DirectorTransition 的业务选项。</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum DirectorTransition
{
    /// <summary>直接切换。</summary>
    Cut,
    /// <summary>平滑移动。</summary>
    Smooth,
    /// <summary>淡出切换淡入。</summary>
    Fade,
}

/// <summary>独立于镜头资源的事件绑定。</summary>
public sealed class DirectorEventBinding
{
    /// <summary>业务事件。</summary>
    public DirectorEvent Event { get; set; }
    /// <summary>是否启用此绑定。</summary>
    public bool IsEnabled { get; set; } = true;
    /// <summary>目标镜头稳定 ID；资源丢失时保留引用。</summary>
    public string ShotId { get; set; } = "";
    /// <summary>转场方式。</summary>
    public DirectorTransition Transition { get; set; } = DirectorTransition.Fade;
    /// <summary>完整转场时长，毫秒。</summary>
    public int TransitionMs { get; set; } = 300;
    /// <summary>转场缓动。</summary>
    public EasingType TransitionEasing { get; set; } = EasingType.SineInOut;
    /// <summary>播放结束行为。</summary>
    public DirectorShotEnd EndBehavior { get; set; } = DirectorShotEnd.ResumeAutomatic;
    /// <summary>结束后返回的镜头稳定 ID。</summary>
    public string? ReturnShotId { get; set; }
    /// <summary>静态镜头完成前的展示时长。</summary>
    public int HoldDurationMs { get; set; } = 3000;
    /// <summary>复制独立绑定。</summary>
    /// <returns>绑定副本。</returns>
    public DirectorEventBinding Clone() => (DirectorEventBinding)MemberwiseClone();
}

/// <summary>显式版本 1 事件导演方案；缺省时保留原 TriggerAction 及引导运镜语义。</summary>
public sealed class DirectorPlan
{
    /// <summary>方案契约版本；当前仅支持 1。</summary>
    public int Version { get; set; }
    /// <summary>各业务事件的独立绑定；每种事件至多一条。</summary>
    public List<DirectorEventBinding> Bindings { get; set; } = [];
    /// <summary>手动接管恢复策略。</summary>
    public DirectorManualRecovery ManualRecovery { get; set; } = DirectorManualRecovery.AfterCompletion;
    /// <summary>复制方案及全部绑定。</summary>
    /// <returns>独立方案。</returns>
    public DirectorPlan Clone() => new() { Version = Version, ManualRecovery = ManualRecovery, Bindings = Bindings.Select(binding => binding.Clone()).ToList() };
}
