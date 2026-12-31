using neo_bpsys_wpf.Core.Enums;
using Wpf.Ui.Controls;

namespace neo_bpsys_wpf.Core.Attributes;

/// <summary>声明一个由 DI 创建、包含局部导航宿主的嵌入控件。</summary>
/// <param name="id">全局唯一节点 ID。</param>
/// <param name="name">显示名或本地化资源键。</param>
[AttributeUsage(AttributeTargets.Class)]
public sealed class BackendNavigationInfo(string id, string name) : Attribute
{
    /// <summary>节点 ID。</summary>
    public string Id { get; } = id;
    /// <summary>显示名或本地化资源键。</summary>
    public string Name { get; } = name;
    /// <summary>父节点 ID；默认为根导航。</summary>
    public string ParentId { get; set; } = "root";
    /// <summary>首次进入时的默认直接子节点 ID；未指定时使用第一个子节点。</summary>
    public string? DefaultChildId { get; set; }
    /// <summary>菜单图标。</summary>
    public SymbolRegular Icon { get; set; } = SymbolRegular.Folder24;
    /// <summary>根菜单分类。</summary>
    public BackendPageCategory Category { get; set; } = BackendPageCategory.Internal;
    /// <summary>同一父节点内的排列顺序。</summary>
    public int Order { get; set; }
    /// <summary>承载导航区域的控件类型。</summary>
    public Type? HostType { get; internal set; }

    internal long RegistrationOrder { get; set; }
}
