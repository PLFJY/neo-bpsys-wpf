using neo_bpsys_wpf.Helix3D;

namespace neo_bpsys_wpf.Helix3D.Controls;

/// <summary>CPU 节点图求值器与 GLSL 编译器共用的输入默认值、连线解析与类型强制规则。</summary>
internal static class ShaderGraphSemantics
{
    /// <summary>在端口 ID 映射中按忽略大小写读取值；精确匹配优先。</summary>
    public static bool TryGetValue<T>(IReadOnlyDictionary<string, T>? map, string key, out T value)
    {
        if (map is not null)
        {
            if (map.TryGetValue(key, out value!)) return true;
            foreach (var pair in map)
            {
                if (!string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase)) continue;
                value = pair.Value;
                return true;
            }
        }
        value = default!;
        return false;
    }

    /// <summary>按忽略大小写查找节点输入端口定义。</summary>
    public static ShaderPortSpec? FindPort(ShaderNode node, string portId, bool isRenderer) =>
        ShaderNodeCatalog.Inputs(node.Type, isRenderer)
            .FirstOrDefault(p => string.Equals(p.Id, portId, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 查找指向指定输入端口的最后一条匹配连线（忽略空项），与求值器“最后一条匹配连线生效”的规则一致。
    /// </summary>
    public static ShaderLink? FindInputLink(IReadOnlyList<ShaderLink>? links, string nodeId, string portId)
    {
        if (links is null) return null;
        for (var i = links.Count - 1; i >= 0; i--)
        {
            var link = links[i];
            if (link is null) continue;
            if (link.ToNode == nodeId && string.Equals(link.ToPort, portId, StringComparison.OrdinalIgnoreCase))
                return link;
        }
        return null;
    }

    /// <summary>判断来源节点是否可作为指定目标节点的连线来源（非自身、非输出、非注释）。</summary>
    public static bool IsUsableSource(ShaderNode source, string targetNodeId) =>
        source.Id != targetNodeId && source.Type is not (ShaderNodeType.Output or ShaderNodeType.Comment);

    /// <summary>计算输入端口未连线时的默认值（不包含端口类型强制）。</summary>
    public static ShaderGraphValue DefaultInput(ShaderNode node, ShaderPortSpec port)
    {
        if (port.Kind == ShaderPortValueKind.Color)
        {
            if (TryGetValue(node.InputColors, port.Id, out var color)) return ShaderGraphValue.FromColor(color);
            return port.ColorFallback switch
            {
                ShaderColorFallback.NodeColor => ShaderGraphValue.FromColor(node.Color),
                ShaderColorFallback.NodeColor2 => ShaderGraphValue.FromColor(node.Color2),
                _ => ShaderGraphValue.FromColor(port.DefaultColor)
            };
        }
        if (TryGetValue(node.InputValues, port.Id, out var stored)) return ShaderGraphValue.FromScalar(stored);
        if (port.UsesNodeValue) return ShaderGraphValue.FromScalar(node.Value);
        if (node.Type == ShaderNodeType.If)
        {
            var legacy = port.Id switch { "True" => "A", "False" => "B", _ => null };
            if (legacy is not null && TryGetValue(node.InputValues, legacy, out var legacyValue))
                return ShaderGraphValue.FromScalar(legacyValue);
        }
        if (port.Kind == ShaderPortValueKind.Any)
        {
            if (TryGetValue(node.InputColors, port.Id, out var anyColor)) return ShaderGraphValue.FromColor(anyColor);
            return ShaderGraphValue.FromScalar(port.DefaultScalar);
        }
        return ShaderGraphValue.FromScalar(port.DefaultScalar);
    }

    /// <summary>把值强制转换为指定端口类型：数值取 Rec.709 亮度，颜色把标量扩展为不透明灰度，Any 保留原类型。</summary>
    public static ShaderGraphValue Coerce(ShaderGraphValue value, ShaderPortValueKind kind) => kind switch
    {
        ShaderPortValueKind.Scalar => ShaderGraphValue.FromScalar(value.AsScalar()),
        ShaderPortValueKind.Color => ShaderGraphValue.FromColor(value.AsColor()),
        _ => value
    };

    /// <summary>计算值被强制转换到目标端口类型后的静态类型；Any 目标端口保留来源类型。</summary>
    public static ShaderPortValueKind CoercedKind(ShaderPortValueKind sourceKind, ShaderPortValueKind targetKind) =>
        targetKind == ShaderPortValueKind.Any ? sourceKind : targetKind;
}
