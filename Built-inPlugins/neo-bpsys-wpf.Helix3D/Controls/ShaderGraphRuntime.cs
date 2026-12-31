using neo_bpsys_wpf.Helix3D;

namespace neo_bpsys_wpf.Helix3D.Controls;

/// <summary>节点图求值中的值：数值或 RGBA 颜色。</summary>
internal readonly record struct ShaderGraphValue(float Scalar, ColorValue Color, bool IsColor)
{
    /// <summary>创建数值。</summary>
    public static ShaderGraphValue FromScalar(float value) => new(value, new ColorValue(value, value, value, 1f), false);
    /// <summary>创建颜色。</summary>
    public static ShaderGraphValue FromColor(ColorValue value) => new(0f, value, true);
    /// <summary>按灰度规则转为颜色。</summary>
    public ColorValue AsColor() => IsColor ? Color : new ColorValue(Scalar, Scalar, Scalar, 1f);
    /// <summary>按 Rec.709 亮度权重转为数值。</summary>
    public float AsScalar() => IsColor ? Color.R * .2126f + Color.G * .7152f + Color.B * .0722f : Scalar;
}

/// <summary>节点图一次求值的结果。</summary>
internal sealed class ShaderGraphResult
{
    /// <summary>是否存在可用的输出节点。</summary>
    public bool HasOutput { get; init; }
    /// <summary>当前输出节点各端口的求值结果，键为端口 ID（忽略大小写）。</summary>
    public Dictionary<string, ShaderGraphValue> Outputs { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>读取端口值。</summary>
    public bool TryGet(string port, out ShaderGraphValue value) => Outputs.TryGetValue(port, out value);
}

/// <summary>节点图的共享规则：输出选择、连线校验、环检测与求值。</summary>
internal static class ShaderGraphRuntime
{
    /// <summary>返回当前生效的输出节点：优先显式选择的节点，否则取节点列表中的第一个输出节点。</summary>
    public static ShaderNode? FindOutput(ShaderConfig shader)
    {
        if (!string.IsNullOrEmpty(shader.ActiveOutputNodeId))
        {
            var selected = shader.Nodes.FirstOrDefault(n =>
                n.Type == ShaderNodeType.Output && n.Id == shader.ActiveOutputNodeId);
            if (selected is not null) return selected;
        }
        return shader.Nodes.FirstOrDefault(n => n.Type == ShaderNodeType.Output);
    }

    /// <summary>
    /// 判断当前生效的输出节点是否通过 Image 端口连接了有效来源（来源非输出/注释、非自身且类型兼容）。
    /// 采用求值器“最后一条匹配连线生效”的规则；空图、无输出节点或无有效连线时返回 <see langword="false"/>。
    /// </summary>
    public static bool IsImageMode(ShaderConfig shader)
    {
        if (shader is null) return false;
        var output = FindOutput(shader);
        if (output is null) return false;
        var link = ShaderGraphSemantics.FindInputLink(shader.Links, output.Id, "Image");
        if (link is null || link.FromNode == output.Id) return false;
        ShaderNode? source = null;
        foreach (var node in shader.Nodes)
        {
            if (node is not null && node.Id == link.FromNode) source = node;
        }
        if (source is null || !ShaderGraphSemantics.IsUsableSource(source, output.Id)) return false;
        return ShaderNodeCatalog.IsCompatible(ShaderNodeCatalog.OutputKind(source.Type), ShaderPortValueKind.Color);
    }

    /// <summary>判断在现有连线上新增 from → to 是否会形成有向环。</summary>
    public static bool WouldCreateCycle(IEnumerable<ShaderLink> links, string fromNode, string toNode)
    {
        if (fromNode == toNode) return true;
        var adjacency = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var link in links)
        {
            if (string.IsNullOrEmpty(link.FromNode) || string.IsNullOrEmpty(link.ToNode)) continue;
            if (!adjacency.TryGetValue(link.FromNode, out var list))
                adjacency[link.FromNode] = list = [];
            list.Add(link.ToNode);
        }
        var stack = new Stack<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        stack.Push(toNode);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (!seen.Add(current)) continue;
            if (current == fromNode) return true;
            if (!adjacency.TryGetValue(current, out var next)) continue;
            foreach (var target in next) stack.Push(target);
        }
        return false;
    }

    /// <summary>
    /// 清理节点图中的无效连线（悬空节点、未知端口、重复目标端口、类型不兼容、自连与环），
    /// 并规范化输出选择。仅在确实改动数据时返回 <see langword="true"/>。
    /// </summary>
    public static bool Sanitize(ShaderConfig shader, bool isRenderer)
    {
        var changed = false;
        // 重复节点 ID 只保留最后一个，与求值器的取值规则一致。
        var unique = new List<ShaderNode>(shader.Nodes.Count);
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        for (var i = shader.Nodes.Count - 1; i >= 0; i--)
        {
            var node = shader.Nodes[i];
            if (node is null || string.IsNullOrWhiteSpace(node.Id)) { changed = true; continue; }
            if (!seenIds.Add(node.Id)) { changed = true; continue; }
            unique.Add(node);
        }
        unique.Reverse();
        if (unique.Count != shader.Nodes.Count) shader.Nodes = unique;
        var nodes = shader.Nodes.ToDictionary(n => n.Id, StringComparer.Ordinal);

        var keptReversed = new List<ShaderLink>(shader.Links.Count);
        var seenTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = shader.Links.Count - 1; i >= 0; i--)
        {
            var link = shader.Links[i];
            if (link is null) { changed = true; continue; }
            if (!nodes.TryGetValue(link.FromNode, out var from) || !nodes.TryGetValue(link.ToNode, out var to))
            {
                changed = true; continue;
            }
            if (from.Id == to.Id || from.Type is ShaderNodeType.Output or ShaderNodeType.Comment ||
                to.Type == ShaderNodeType.Comment)
            {
                changed = true; continue;
            }
            var port = ShaderNodeCatalog.Inputs(to.Type, isRenderer)
                .FirstOrDefault(p => string.Equals(p.Id, link.ToPort, StringComparison.OrdinalIgnoreCase));
            if (port is null || !ShaderNodeCatalog.IsCompatible(ShaderNodeCatalog.OutputKind(from.Type), port.Kind))
            {
                changed = true; continue;
            }
            var targetKey = to.Id + "\u0000" + port.Id.ToLowerInvariant();
            if (!seenTargets.Add(targetKey)) { changed = true; continue; }
            if (WouldCreateCycle(keptReversed, from.Id, to.Id)) { changed = true; continue; }
            if (!string.Equals(link.ToPort, port.Id, StringComparison.Ordinal))
            {
                link.ToPort = port.Id;
                changed = true;
            }
            keptReversed.Add(link);
        }
        if (changed || keptReversed.Count != shader.Links.Count)
        {
            keptReversed.Reverse();
            // 顺序未变且仅内容规范化时，长度相等也要确认是否真的变化。
            if (keptReversed.Count != shader.Links.Count ||
                shader.Links.Where((l, i) => !ReferenceEquals(l, keptReversed[i])).Any())
            {
                shader.Links = keptReversed;
                changed = true;
            }
        }

        if (!string.IsNullOrEmpty(shader.ActiveOutputNodeId))
        {
            var active = shader.Nodes.Any(n => n.Type == ShaderNodeType.Output && n.Id == shader.ActiveOutputNodeId);
            if (!active)
            {
                shader.ActiveOutputNodeId = "";
                changed = true;
            }
        }
        return changed;
    }

    /// <summary>对节点图求值并返回输出节点各端口的值。</summary>
    public static ShaderGraphResult Evaluate(ShaderConfig shader, bool isRenderer)
    {
        var result = new ShaderGraphResult { HasOutput = false };
        if (shader.Nodes.Count == 0) return result;
        var nodes = new Dictionary<string, ShaderNode>(StringComparer.Ordinal);
        foreach (var n in shader.Nodes)
            if (n is not null && !string.IsNullOrWhiteSpace(n.Id)) nodes[n.Id] = n;
        var output = FindOutput(shader);
        if (output is null) return result;
        var links = shader.Links;

        ShaderGraphValue Input(ShaderNode node, string port, HashSet<string> visiting, ShaderGraphValue fallback)
        {
            var spec = ShaderGraphSemantics.FindPort(node, port, isRenderer);
            if (spec is null) return fallback;
            var link = ShaderGraphSemantics.FindInputLink(links, node.Id, port);
            if (link is not null && link.FromNode != node.Id && nodes.TryGetValue(link.FromNode, out var source) &&
                ShaderGraphSemantics.IsUsableSource(source, node.Id))
            {
                return ShaderGraphSemantics.Coerce(Eval(link.FromNode, visiting), spec.Kind);
            }
            return ShaderGraphSemantics.Coerce(ShaderGraphSemantics.DefaultInput(node, spec), spec.Kind);
        }

        static ColorValue MixColor(ColorValue a, ColorValue b, float factor)
        {
            factor = Math.Clamp(factor, 0f, 1f);
            return new(a.R + (b.R - a.R) * factor, a.G + (b.G - a.G) * factor,
                a.B + (b.B - a.B) * factor, a.A + (b.A - a.A) * factor);
        }

        ShaderGraphValue Mix(ShaderGraphValue a, ShaderGraphValue b, float factor)
        {
            factor = Math.Clamp(factor, 0f, 1f);
            if (a.IsColor || b.IsColor)
                return ShaderGraphValue.FromColor(MixColor(a.AsColor(), b.AsColor(), factor));
            return ShaderGraphValue.FromScalar(a.Scalar + (b.Scalar - a.Scalar) * factor);
        }

        ShaderGraphValue Multiply(ShaderGraphValue a, ShaderGraphValue b)
        {
            if (a.IsColor || b.IsColor)
            {
                var ca = a.AsColor(); var cb = b.AsColor();
                return ShaderGraphValue.FromColor(new(ca.R * cb.R, ca.G * cb.G, ca.B * cb.B, ca.A * cb.A));
            }
            return ShaderGraphValue.FromScalar(a.Scalar * b.Scalar);
        }

        ShaderGraphValue Add(ShaderGraphValue a, ShaderGraphValue b)
        {
            if (a.IsColor || b.IsColor)
            {
                var ca = a.AsColor(); var cb = b.AsColor();
                return ShaderGraphValue.FromColor(new(ca.R + cb.R, ca.G + cb.G, ca.B + cb.B, MathF.Max(ca.A, cb.A)));
            }
            return ShaderGraphValue.FromScalar(a.Scalar + b.Scalar);
        }

        ShaderGraphValue Subtract(ShaderGraphValue a, ShaderGraphValue b)
        {
            if (a.IsColor || b.IsColor)
            {
                var ca = a.AsColor(); var cb = b.AsColor();
                return ShaderGraphValue.FromColor(new(ca.R - cb.R, ca.G - cb.G, ca.B - cb.B, ca.A));
            }
            return ShaderGraphValue.FromScalar(a.Scalar - b.Scalar);
        }

        ShaderGraphValue ClampValue(ShaderGraphValue value, float min, float max)
        {
            if (min > max) (min, max) = (max, min);
            if (!value.IsColor) return ShaderGraphValue.FromScalar(Math.Clamp(value.Scalar, min, max));
            var c = value.Color;
            return ShaderGraphValue.FromColor(new(Math.Clamp(c.R, min, max), Math.Clamp(c.G, min, max),
                Math.Clamp(c.B, min, max), c.A));
        }

        ShaderGraphValue InvertValue(ShaderGraphValue value)
        {
            if (!value.IsColor) return ShaderGraphValue.FromScalar(1f - value.Scalar);
            var c = value.Color;
            return ShaderGraphValue.FromColor(new(1f - c.R, 1f - c.G, 1f - c.B, c.A));
        }

        ShaderGraphValue AdjustColor(ShaderGraphValue value, float hue = 0, float contrast = 1,
            float highlight = 1, float saturation = 1, float brightness = 1, float gamma = 1)
        {
            if (!value.IsColor)
            {
                var s = MathF.Pow(MathF.Max(0f, value.Scalar), 1f / MathF.Max(0.01f, gamma));
                s = Math.Clamp((s - .5f) * contrast + .5f, 0, 1) * brightness;
                return ShaderGraphValue.FromScalar(s);
            }
            var c = value.Color;
            var l = c.R * .2126f + c.G * .7152f + c.B * .0722f;
            var sat = MathF.Max(0f, saturation);
            var r = l + (c.R - l) * sat; var g = l + (c.G - l) * sat; var b = l + (c.B - l) * sat;
            r = Math.Clamp((r - .5f) * contrast + .5f, 0, 1);
            g = Math.Clamp((g - .5f) * contrast + .5f, 0, 1);
            b = Math.Clamp((b - .5f) * contrast + .5f, 0, 1);
            r = MathF.Pow(MathF.Max(0f, r), 1f / MathF.Max(0.01f, gamma)) * brightness * highlight;
            g = MathF.Pow(MathF.Max(0f, g), 1f / MathF.Max(0.01f, gamma)) * brightness * highlight;
            b = MathF.Pow(MathF.Max(0f, b), 1f / MathF.Max(0.01f, gamma)) * brightness * highlight;
            var angle = hue * MathF.PI / 180f;
            if (MathF.Abs(angle) > 1e-5f)
            {
                var cos = MathF.Cos(angle); var sin = MathF.Sin(angle);
                var nr = (.213f + cos * .787f - sin * .213f) * r + (.715f - cos * .715f - sin * .715f) * g + (.072f - cos * .072f + sin * .928f) * b;
                var ng = (.213f - cos * .213f + sin * .143f) * r + (.715f + cos * .285f + sin * .140f) * g + (.072f - cos * .072f - sin * .283f) * b;
                var nb = (.213f - cos * .213f - sin * .787f) * r + (.715f - cos * .715f + sin * .715f) * g + (.072f + cos * .928f + sin * .072f) * b;
                r = nr; g = ng; b = nb;
            }
            return ShaderGraphValue.FromColor(new(Math.Clamp(r, 0, 1), Math.Clamp(g, 0, 1), Math.Clamp(b, 0, 1), c.A));
        }

        ShaderGraphValue Eval(string id, HashSet<string> visiting)
        {
            if (!nodes.TryGetValue(id, out var node) || !visiting.Add(id))
                return ShaderGraphValue.FromScalar(0f);
            try
            {
                var S = ShaderGraphValue.FromScalar;
                var C = ShaderGraphValue.FromColor;
                switch (node.Type)
                {
                    case ShaderNodeType.Color: return C(node.Color);
                    case ShaderNodeType.Scalar: return S(node.Value);
                    case ShaderNodeType.Ramp:
                        return Mix(C(node.Color), C(node.Color2), Input(node, "Factor", visiting, S(node.Value)).AsScalar());
                    case ShaderNodeType.Multiply:
                        return Multiply(Input(node, "A", visiting, S(1f)), Input(node, "B", visiting, S(1f)));
                    case ShaderNodeType.Mix:
                        return Mix(Input(node, "A", visiting, S(0f)), Input(node, "B", visiting, S(1f)),
                            Input(node, "Factor", visiting, S(node.Value)).AsScalar());
                    case ShaderNodeType.Add:
                        return Add(Input(node, "A", visiting, S(0f)), Input(node, "B", visiting, S(0f)));
                    case ShaderNodeType.Subtract:
                        return Subtract(Input(node, "A", visiting, S(0f)), Input(node, "B", visiting, S(0f)));
                    case ShaderNodeType.Power:
                        return S(MathF.Pow(MathF.Max(0f, Input(node, "A", visiting, S(1f)).AsScalar()),
                            Input(node, "B", visiting, S(1f)).AsScalar()));
                    case ShaderNodeType.Sine:
                        return S(MathF.Sin(Input(node, "A", visiting, S(0f)).AsScalar() * MathF.PI * 0.5f));
                    case ShaderNodeType.GreaterThan:
                        return S(Input(node, "A", visiting, S(0f)).AsScalar() > Input(node, "B", visiting, S(0f)).AsScalar() ? 1f : 0f);
                    case ShaderNodeType.GreaterEqual:
                        return S(Input(node, "A", visiting, S(0f)).AsScalar() >= Input(node, "B", visiting, S(0f)).AsScalar() ? 1f : 0f);
                    case ShaderNodeType.LessThan:
                        return S(Input(node, "A", visiting, S(0f)).AsScalar() < Input(node, "B", visiting, S(0f)).AsScalar() ? 1f : 0f);
                    case ShaderNodeType.LessEqual:
                        return S(Input(node, "A", visiting, S(0f)).AsScalar() <= Input(node, "B", visiting, S(0f)).AsScalar() ? 1f : 0f);
                    case ShaderNodeType.Equal:
                        return S(MathF.Abs(Input(node, "A", visiting, S(0f)).AsScalar() - Input(node, "B", visiting, S(0f)).AsScalar()) < 0.0001f ? 1f : 0f);
                    case ShaderNodeType.NotEqual:
                        return S(MathF.Abs(Input(node, "A", visiting, S(0f)).AsScalar() - Input(node, "B", visiting, S(0f)).AsScalar()) >= 0.0001f ? 1f : 0f);
                    case ShaderNodeType.And:
                        return S(Input(node, "A", visiting, S(0f)).AsScalar() > .5f && Input(node, "B", visiting, S(0f)).AsScalar() > .5f ? 1f : 0f);
                    case ShaderNodeType.Or:
                        return S(Input(node, "A", visiting, S(0f)).AsScalar() > .5f || Input(node, "B", visiting, S(0f)).AsScalar() > .5f ? 1f : 0f);
                    case ShaderNodeType.Not:
                        return S(Input(node, "A", visiting, S(0f)).AsScalar() > .5f ? 0f : 1f);
                    case ShaderNodeType.If:
                        return Input(node, "Condition", visiting, S(0f)).AsScalar() > .5f
                            ? Input(node, "True", visiting, S(0f))
                            : Input(node, "False", visiting, S(0f));
                    case ShaderNodeType.Clamp:
                        return ClampValue(Input(node, "A", visiting, S(node.Value)),
                            Input(node, "Min", visiting, S(0f)).AsScalar(),
                            Input(node, "Max", visiting, S(1f)).AsScalar());
                    case ShaderNodeType.Lerp:
                        return Mix(Input(node, "A", visiting, S(0f)), Input(node, "B", visiting, S(1f)),
                            Input(node, "Factor", visiting, S(node.Value)).AsScalar());
                    case ShaderNodeType.Smooth:
                        var smoothFactor = Math.Clamp(Input(node, "Factor", visiting, S(node.Value)).AsScalar(), 0f, 1f);
                        smoothFactor = smoothFactor * smoothFactor * (3 - 2 * smoothFactor);
                        return Mix(Input(node, "A", visiting, S(0f)), Input(node, "B", visiting, S(1f)), smoothFactor);
                    case ShaderNodeType.Threshold:
                        return S(Input(node, "A", visiting, S(0f)).AsScalar() >=
                                 Input(node, "Threshold", visiting, S(node.Value)).AsScalar() ? 1f : 0f);
                    case ShaderNodeType.Luminance:
                        return S(Input(node, "A", visiting, C(node.Color)).AsScalar());
                    case ShaderNodeType.Invert:
                        return InvertValue(Input(node, "A", visiting, S(0f)));
                    case ShaderNodeType.ColorMix:
                        return Mix(Input(node, "A", visiting, C(node.Color)), Input(node, "B", visiting, C(node.Color2)),
                            Input(node, "Factor", visiting, S(node.Value)).AsScalar());
                    case ShaderNodeType.ColorAdd:
                        return Add(Input(node, "A", visiting, C(node.Color)), Input(node, "B", visiting, C(node.Color2)));
                    case ShaderNodeType.ColorMultiply:
                        return Multiply(Input(node, "A", visiting, C(node.Color)), Input(node, "B", visiting, C(node.Color2)));
                    case ShaderNodeType.ColorSubtract:
                        return Subtract(Input(node, "A", visiting, C(node.Color)), Input(node, "B", visiting, C(node.Color2)));
                    case ShaderNodeType.ColorRamp:
                        return Mix(C(node.Color), C(node.Color2), Input(node, "Factor", visiting, S(node.Value)).AsScalar());
                    case ShaderNodeType.ColorCurve:
                        return C((node.Curve ?? shader.Curve ?? new ColorCurveConfig())
                            .Apply(Input(node, "A", visiting, C(node.Color)).AsColor()));
                    case ShaderNodeType.HueShift:
                        return AdjustColor(Input(node, "A", visiting, C(node.Color)),
                            hue: Input(node, "Value", visiting, S(node.Value)).AsScalar());
                    case ShaderNodeType.Contrast:
                        return AdjustColor(Input(node, "A", visiting, C(node.Color)),
                            contrast: Input(node, "Value", visiting, S(node.Value)).AsScalar());
                    case ShaderNodeType.Highlight:
                        return AdjustColor(Input(node, "A", visiting, C(node.Color)),
                            highlight: Input(node, "Value", visiting, S(node.Value)).AsScalar());
                    case ShaderNodeType.Saturation:
                        return AdjustColor(Input(node, "A", visiting, C(node.Color)),
                            saturation: Input(node, "Value", visiting, S(node.Value)).AsScalar());
                    case ShaderNodeType.Brightness:
                        return AdjustColor(Input(node, "A", visiting, C(node.Color)),
                            brightness: Input(node, "Value", visiting, S(node.Value)).AsScalar());
                    case ShaderNodeType.Gamma:
                        return AdjustColor(Input(node, "A", visiting, C(node.Color)),
                            gamma: Input(node, "Value", visiting, S(node.Value)).AsScalar());
                    case ShaderNodeType.Reroute:
                        return Input(node, "A", visiting, S(0f));
                    case ShaderNodeType.Image:
                        return C(ColorValue.White);
                    default:
                        return S(0f);
                }
            }
            finally { visiting.Remove(id); }
        }

        foreach (var port in ShaderNodeCatalog.Inputs(ShaderNodeType.Output, isRenderer))
        {
            var visiting = new HashSet<string>(StringComparer.Ordinal) { output.Id };
            result.Outputs[port.Id] = Input(output, port.Id, visiting,
                ShaderGraphSemantics.Coerce(ShaderGraphSemantics.DefaultInput(output, port), port.Kind));
        }
        return new ShaderGraphResult { HasOutput = true }.CopyOutputs(result);
    }

    private static ShaderGraphResult CopyOutputs(this ShaderGraphResult target, ShaderGraphResult source)
    {
        foreach (var pair in source.Outputs) target.Outputs[pair.Key] = pair.Value;
        return target;
    }

    /// <summary>把旧版着色参数一次性迁移为节点图节点与连线，并清空旧字段，旧场景和新默认场景都因此只走节点图。</summary>
    public static void MigrateLegacyShader(ShaderConfig shader, bool isRenderer)
    {
        if (shader.LegacyMigrated) return;
        shader.Nodes ??= [];
        shader.Links ??= [];
        var output = FindOutput(shader);
        if (output is null)
        {
            output = new ShaderNode { Type = ShaderNodeType.Output, X = 560, Y = 140 };
            shader.Nodes.Add(output);
        }
        var legacyCurve = shader.Curve ?? new ColorCurveConfig();
        var hasCurve = !IsIdentityCurve(legacyCurve);
        float nextX = 40;
        var nextY = 80f;

        ShaderNode Add(ShaderNodeType type, float? value = null, ColorValue? color = null)
        {
            var node = new ShaderNode { Type = type, X = nextX, Y = nextY };
            nextX += 180;
            if (value is { } scalar) node.Value = scalar;
            if (color is { } c) node.Color = c;
            if (type == ShaderNodeType.ColorCurve) node.Curve = CloneCurve(legacyCurve);
            shader.Nodes.Add(node);
            return node;
        }

        ShaderLink Connect(ShaderNode from, ShaderNode to, string port)
        {
            var link = new ShaderLink { FromNode = from.Id, ToNode = to.Id, ToPort = port };
            shader.Links.Add(link);
            return link;
        }

        if (isRenderer)
        {
            var imageLink = ShaderGraphSemantics.FindInputLink(shader.Links, output.Id, "Image");
            var originalTailId = imageLink?.FromNode;
            ShaderNode? tail = imageLink is null ? null : shader.Nodes.FirstOrDefault(n => n.Id == imageLink.FromNode);
            if (tail is null)
            {
                var image = Add(ShaderNodeType.Image);
                image.X = 40;
                image.Y = 120;
                tail = image;
            }
            if (MathF.Abs(shader.HueShift) > 0.0001f)
            {
                var node = Add(ShaderNodeType.HueShift, shader.HueShift);
                Connect(tail, node, "A");
                tail = node;
            }
            if (MathF.Abs(shader.Highlight - 1f) > 0.0001f)
            {
                var node = Add(ShaderNodeType.Highlight, shader.Highlight);
                Connect(tail, node, "A");
                tail = node;
            }
            if (hasCurve)
            {
                var node = Add(ShaderNodeType.ColorCurve);
                Connect(tail, node, "A");
                tail = node;
            }
            if (imageLink is null || tail.Id != originalTailId)
            {
                if (imageLink is not null) shader.Links.Remove(imageLink);
                Connect(tail, output, "Image");
            }
            void MultiplyOutput(string port, float factor)
            {
                if (MathF.Abs(factor - 1f) <= 0.0001f) return;
                var current = output.InputValues.TryGetValue(port, out var v) ? v : 1f;
                output.InputValues[port] = current * factor;
            }
            void AddOutput(string port, float delta)
            {
                if (MathF.Abs(delta) <= 0.0001f) return;
                var current = output.InputValues.TryGetValue(port, out var v) ? v : 0f;
                output.InputValues[port] = current + delta;
            }
            MultiplyOutput("Contrast", shader.Contrast);
            MultiplyOutput("Saturation", shader.Saturation);
            AddOutput("Exposure", MathF.Log2(MathF.Max(0.01f, shader.Brightness)));
        }
        else
        {
            var overrides = ParseLegacyOverrides(shader.Source);
            var tint = MultiplyColor(shader.Tint, overrides.Tint ?? ColorValue.White);
            if (ShaderGraphSemantics.FindInputLink(shader.Links, output.Id, "BaseColor") is null)
            {
                var color = Add(ShaderNodeType.Color, color: tint);
                var tail = color;
                void Chain(ShaderNodeType type, float value)
                {
                    var node = Add(type, value);
                    Connect(tail, node, "A");
                    tail = node;
                }
                if (MathF.Abs(shader.Saturation - 1f) > 0.0001f) Chain(ShaderNodeType.Saturation, shader.Saturation);
                if (MathF.Abs(shader.Contrast - 1f) > 0.0001f) Chain(ShaderNodeType.Contrast, shader.Contrast);
                if (MathF.Abs(shader.Brightness - 1f) > 0.0001f) Chain(ShaderNodeType.Brightness, shader.Brightness);
                if (MathF.Abs(shader.Highlight - 1f) > 0.0001f) Chain(ShaderNodeType.Highlight, shader.Highlight);
                if (MathF.Abs(shader.HueShift) > 0.0001f) Chain(ShaderNodeType.HueShift, shader.HueShift);
                if (hasCurve)
                {
                    var node = Add(ShaderNodeType.ColorCurve);
                    Connect(tail, node, "A");
                    tail = node;
                }
                Connect(tail, output, "BaseColor");
            }
            void ScalarPort(string port, float value)
            {
                if (ShaderGraphSemantics.FindInputLink(shader.Links, output.Id, port) is not null) return;
                var node = Add(ShaderNodeType.Scalar, value);
                Connect(node, output, port);
            }
            ScalarPort("Metallic", overrides.Metallic ?? shader.Metallic);
            ScalarPort("Roughness", overrides.Roughness ?? shader.Roughness);
            ScalarPort("Ambient", overrides.Ambient ?? shader.Ambient);
            ScalarPort("Opacity", overrides.Opacity ?? 1f);
            if (ShaderGraphSemantics.FindInputLink(shader.Links, output.Id, "Emissive") is null && overrides.Emissive is { } emissive)
            {
                var strength = overrides.EmissiveStrength ?? 1f;
                var node = Add(ShaderNodeType.Color,
                    color: new ColorValue(emissive.R * strength, emissive.G * strength, emissive.B * strength, 1f));
                Connect(node, output, "Emissive");
            }
        }

        shader.Tint = ColorValue.White;
        shader.Metallic = 0.05f;
        shader.Roughness = 0.55f;
        shader.Ambient = 0.35f;
        shader.Source = "";
        shader.Curve = new ColorCurveConfig();
        shader.HueShift = 0f;
        shader.Contrast = 1f;
        shader.Highlight = 1f;
        shader.Saturation = 1f;
        shader.Brightness = 1f;
        shader.LegacyMigrated = true;
    }

    private sealed class LegacyOverrides
    {
        public float? Metallic;
        public float? Roughness;
        public float? Ambient;
        public float? Opacity;
        public float? EmissiveStrength;
        public ColorValue? Tint;
        public ColorValue? Emissive;
    }

    private static LegacyOverrides ParseLegacyOverrides(string source)
    {
        var result = new LegacyOverrides();
        if (string.IsNullOrWhiteSpace(source)) return result;
        foreach (var raw in source.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = raw.Trim();
            if (line.StartsWith("//", StringComparison.Ordinal) || line.StartsWith("/*", StringComparison.Ordinal) ||
                line.StartsWith("#version", StringComparison.Ordinal) || line.StartsWith("precision", StringComparison.Ordinal)) continue;
            line = line.Replace(";", " ", StringComparison.Ordinal).Trim();
            if (line.StartsWith("#define", StringComparison.OrdinalIgnoreCase)) line = line[7..].Trim();
            if (line.StartsWith("uniform ", StringComparison.OrdinalIgnoreCase)) line = line[8..].Trim();
            if (line.StartsWith("float ", StringComparison.OrdinalIgnoreCase)) line = line[6..].Trim();
            if (line.StartsWith("const ", StringComparison.OrdinalIgnoreCase)) line = line[6..].Trim();
            var parts = line.Split(['=', ' ', '\t'], 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) continue;
            var value = parts[1].Trim();
            switch (parts[0].ToLowerInvariant())
            {
                case "metallic": if (TryFloat(value, out var metallic)) result.Metallic = metallic; break;
                case "roughness": if (TryFloat(value, out var roughness)) result.Roughness = roughness; break;
                case "ambient": if (TryFloat(value, out var ambient)) result.Ambient = ambient; break;
                case "opacity": if (TryFloat(value, out var opacity)) result.Opacity = opacity; break;
                case "emissive_strength": if (TryFloat(value, out var strength)) result.EmissiveStrength = strength; break;
                case "tint": result.Tint = ColorValue.Parse(value); break;
                case "emissive": result.Emissive = ColorValue.Parse(value); break;
            }
        }
        return result;
    }

    private static bool TryFloat(string value, out float number) =>
        float.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out number);

    private static ColorValue MultiplyColor(ColorValue a, ColorValue b) =>
        new(a.R * b.R, a.G * b.G, a.B * b.B, a.A * b.A);

    private static bool IsIdentityCurve(ColorCurveConfig curve)
    {
        static bool Linear(List<CurvePoint>? points)
        {
            if (points is null || points.Count != 3) return false;
            var ordered = points.OrderBy(p => p.X).ToList();
            return MathF.Abs(ordered[0].X) < 0.0001f && MathF.Abs(ordered[0].Y) < 0.0001f &&
                   MathF.Abs(ordered[1].X - 0.5f) < 0.0001f && MathF.Abs(ordered[1].Y - 0.5f) < 0.0001f &&
                   MathF.Abs(ordered[2].X - 1f) < 0.0001f && MathF.Abs(ordered[2].Y - 1f) < 0.0001f;
        }
        return Linear(curve.Master) && Linear(curve.Red) && Linear(curve.Green) && Linear(curve.Blue);
    }

    private static ColorCurveConfig CloneCurve(ColorCurveConfig curve) => new()
    {
        Master = curve.Master.Select(p => new CurvePoint { X = p.X, Y = p.Y }).ToList(),
        Red = curve.Red.Select(p => new CurvePoint { X = p.X, Y = p.Y }).ToList(),
        Green = curve.Green.Select(p => new CurvePoint { X = p.X, Y = p.Y }).ToList(),
        Blue = curve.Blue.Select(p => new CurvePoint { X = p.X, Y = p.Y }).ToList()
    };
}
