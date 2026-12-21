using neo_bpsys_wpf.Core.Models;
using neo_bpsys_wpf.Core.Models.FrontedLayout.Binding;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Text;
using System.Text.Json.Serialization;
using System.Windows.Media;

namespace neo_bpsys_wpf.Core.Abstractions;

/// <summary>
/// 只读队伍信息接口
/// </summary>
public interface IReadonlyTeam : INotifyPropertyChanged
{
    /// <summary>
    /// 队伍 ID
    /// </summary>
    Guid TeamId { get; }

    /// <summary>
    /// 队伍名称
    /// </summary>
    string Name { get; }

    /// <summary>
    /// 队伍 LOGO
    /// </summary>
    ImageSource? Logo { get; }


    /// <summary>
    /// 队伍主题色
    /// </summary>
    string ColorHex { get; }

    /// <summary>
    /// 求生者选手列表
    /// </summary>
    IReadOnlyList<IReadonlyMember> SurMemberList { get; }

    /// <summary>
    /// 监管者选手列表
    /// </summary>
    IReadOnlyList<IReadonlyMember> HunMemberList { get; }
}
