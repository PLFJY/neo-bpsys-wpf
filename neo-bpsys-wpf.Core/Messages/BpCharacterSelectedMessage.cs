using CommunityToolkit.Mvvm.Messaging.Messages;
using neo_bpsys_wpf.Core.Enums;

namespace neo_bpsys_wpf.Core.Messages;

/// <summary>
/// 当 BP 页面中选手选择/禁用了一个角色时发送的消息。
/// Scene3DPage 订阅此消息以在场景中放置/替换 3D 占位。
/// </summary>
public class BpCharacterSelectedMessage : ValueChangedMessage<BpCharacterSelectionPayload>
{
    /// <summary>
    /// 构造函数。
    /// </summary>
    public BpCharacterSelectedMessage(BpCharacterSelectionPayload value) : base(value) { }
}

/// <summary>
/// BP 选择角色的载荷数据。
/// </summary>
/// <param name="CharacterName">角色中文名（如 "先知"、"盲女"、"厂长"）。</param>
/// <param name="Camp">所属阵营（Sur 求生者 / Hun 监管者）。</param>
/// <param name="Action">动作类型。</param>
/// <param name="SlotIndex">槽位索引（0-3 求生者 / 0 监管者）。</param>
/// <param name="SlotName">槽位标签（如 "求生者1号"）。</param>
public record BpCharacterSelectionPayload(
    string CharacterName,
    Camp Camp,
    BpAction Action,
    int SlotIndex,
    string SlotName = "");

/// <summary>BP 动作类型。</summary>
public enum BpAction
{
    Pick,
    Ban,
    Clear
}
