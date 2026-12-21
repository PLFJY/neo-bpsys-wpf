using neo_bpsys_wpf.Core.Enums;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Text;
using System.Windows.Media;

namespace neo_bpsys_wpf.Core.Abstractions;

/// <summary>
/// 只读选手信息接口
/// </summary>
public interface IReadonlyMember : INotifyPropertyChanged
{
    /// <summary>
    /// 唯一 GUID
    /// </summary>
    Guid Guid { get; }

    /// <summary>
    /// 选手名称
    /// </summary>
    string Name { get; }

    /// <summary>
    /// 所属阵营
    /// </summary>
    Camp Camp { get; }

    /// <summary>
    /// 定妆照
    /// </summary>
    ImageSource? Image { get; }

    /// <summary>
    /// 定妆照在线图床链接
    /// </summary>
    string? ImageUri { get; }

    /// <summary>
    /// 游戏 ID（用于 OCR 识别）
    /// </summary>
    string? GameId { get; }
}
