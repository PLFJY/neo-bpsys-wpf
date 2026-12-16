using neo_bpsys_wpf.Core.Enums;
using Wpf.Ui.Controls;

namespace neo_bpsys_wpf.Core.Services.Registry;

/// <summary>从 Attribute 注册信息投影的导航树节点，不保存运行时控件。</summary>
public sealed class BackendNavigationNode
{
    private readonly List<BackendNavigationNode> _children = [];

    internal BackendNavigationNode(string id, string name, Type? contentType, string? parentId, int order,
        SymbolRegular icon, BackendPageCategory category, string? defaultChildId, bool isPage = false)
    {
        Id = id; Name = name; ContentType = contentType; ParentId = parentId;
        Order = order; Icon = icon; Category = category; DefaultChildId = defaultChildId; IsPage = isPage;
    }

    /// <summary>全局唯一 ID。</summary>
    public string Id { get; }
    /// <summary>显示名或本地化资源键。</summary>
    public string Name { get; }
    /// <summary>页面或嵌入宿主类型；根节点为空。</summary>
    public Type? ContentType { get; }
    /// <summary>是否为叶页面。</summary>
    public bool IsPage { get; }
    /// <summary>父节点 ID。</summary>
    public string? ParentId { get; }
    /// <summary>父节点。</summary>
    public BackendNavigationNode? Parent { get; internal set; }
    /// <summary>排序后的直接子节点；同序保持注册顺序。</summary>
    public IReadOnlyList<BackendNavigationNode> Children => _children;
    /// <summary>同级顺序。</summary>
    public int Order { get; }
    /// <summary>菜单图标。</summary>
    public SymbolRegular Icon { get; }
    /// <summary>根菜单分类。</summary>
    public BackendPageCategory Category { get; }
    /// <summary>默认直接子项 ID。</summary>
    public string? DefaultChildId { get; }

    internal void AddChild(BackendNavigationNode child)
    {
        var index = _children.FindIndex(existing => existing.Order > child.Order);
        _children.Insert(index < 0 ? _children.Count : index, child);
    }
}
