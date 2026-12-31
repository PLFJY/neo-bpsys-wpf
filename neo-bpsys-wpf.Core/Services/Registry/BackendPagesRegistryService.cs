using neo_bpsys_wpf.Core.Attributes;

namespace neo_bpsys_wpf.Core.Services.Registry;

/// <summary>
/// 后台页面注册服务，维护所有已注册的后台页面信息列表。
/// </summary>
public static class BackendPagesRegistryService
{
    /// <summary>
    /// 已注册的后台页面信息列表。
    /// </summary>
    internal static List<BackendPageInfo> Registered { get; } = [];

    internal static List<BackendNavigationInfo> Navigations { get; } = [];
    private static long _registrationOrder;
    internal static long NextRegistrationOrder() => Interlocked.Increment(ref _registrationOrder);

    internal static void ValidateNewId(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (id.Equals("root", StringComparison.OrdinalIgnoreCase)
            || Registered.Any(info => info.Id.Equals(id, StringComparison.OrdinalIgnoreCase))
            || Navigations.Any(info => info.Id.Equals(id, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException($"后台导航 ID '{id}' 已经被占用。");
    }

    /// <summary>根据静态元数据构建树，并验证父节点、默认子项和循环引用。</summary>
    /// <returns>不持有视觉控件的根节点。</returns>
    /// <exception cref="InvalidOperationException">注册信息存在缺失父节点、循环、重复类型或无效默认子项。</exception>
    public static BackendNavigationNode BuildTree()
    {
        var root = new BackendNavigationNode("root", "", null, null, 0, default, default, null);
        var nodes = new Dictionary<string, BackendNavigationNode>(StringComparer.OrdinalIgnoreCase) { [root.Id] = root };
        var registrations = Navigations.Select(info => (info.RegistrationOrder, Node: new BackendNavigationNode(info.Id, info.Name, info.HostType, info.ParentId, info.Order, info.Icon, info.Category, info.DefaultChildId)))
            .Concat(Registered.Select(info => (info.RegistrationOrder, Node: new BackendNavigationNode(info.Id, info.Name, info.PageType, info.NavigationId, info.Order, info.Icon, info.Category, null, isPage: true))));
        foreach (var registration in registrations.OrderBy(item => item.RegistrationOrder))
            nodes.Add(registration.Node.Id, registration.Node);
        var types = new HashSet<Type>();
        foreach (var node in nodes.Values.Where(node => node != root))
        {
            if (node.ContentType is null || !types.Add(node.ContentType))
                throw new InvalidOperationException($"后台导航 '{node.Id}' 的类型缺失或重复。");
            if (node.ParentId is null || !nodes.TryGetValue(node.ParentId, out var parent) || parent.IsPage)
                throw new InvalidOperationException($"后台导航 '{node.Id}' 的父节点 '{node.ParentId}' 不存在或不是导航节点。");
            node.Parent = parent;
            parent.AddChild(node);
        }
        foreach (var node in nodes.Values)
        {
            var visited = new HashSet<BackendNavigationNode>();
            for (var ancestor = node; ancestor is not null; ancestor = ancestor.Parent)
                if (!visited.Add(ancestor))
                    throw new InvalidOperationException($"后台导航 '{node.Id}' 存在循环引用。");
            if (node.DefaultChildId is { } defaultId && !node.Children.Any(child => child.Id.Equals(defaultId, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException($"后台导航 '{node.Id}' 的默认子项 '{defaultId}' 不是直接子节点。");
        }
        return root;
    }
}
