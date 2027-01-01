using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using neo_bpsys_wpf.Helix3D;

namespace neo_bpsys_wpf.Helix3D.Controls;

/// <summary>节点图编译诊断。</summary>
/// <param name="NodeId">相关节点 ID；全局错误时为空字符串。</param>
/// <param name="PortId">相关端口 ID；与具体端口无关时为空字符串。</param>
/// <param name="Message">中文诊断文本（包含节点名/端口名）。</param>
public sealed record ShaderCompileDiagnostic(string NodeId, string PortId, string Message);

/// <summary>节点图 GLSL 编译结果。</summary>
internal sealed class ShaderCompileResult
{
    /// <summary>是否编译成功。</summary>
    public bool Success { get; init; }

    /// <summary>
    /// 编译成功时为完整 GLSL 450 片段着色器源码（Preamble + 编译器生成的辅助函数与 evalGraph + Epilogue）；
    /// 失败时为空字符串，不输出半成品。
    /// </summary>
    public string FragmentSource { get; init; } = "";

    /// <summary>基于图数据、输出选择、编译器版本与 prelude 版本计算的确定性缓存键（SHA-256 小写十六进制）。</summary>
    public string CacheKey { get; init; } = "";

    /// <summary>编译诊断；成功时为空。</summary>
    public IReadOnlyList<ShaderCompileDiagnostic> Diagnostics { get; init; } = [];
}

/// <summary>
/// 由 GPU 端提供的 GLSL 450 片段着色器外壳。
/// Preamble 需包含 <c>#version 450</c>、所需 layout/uniform，并声明或定义 <c>vec4 sampleScene(vec2 uv)</c>；
/// Epilogue 需包含 <c>void main()</c>，调用 <c>vec4 evalGraph(vec2 uv)</c> 并写出输出（evalGraph 返回已 clamp 到 [0,1] 的 RGBA）。
/// 编译器生成的辅助函数统一使用 <c>sg_</c> 前缀，外壳不应定义同前缀符号。
/// </summary>
internal sealed class ShaderGlslPrelude
{
    /// <summary>拼接在编译器生成代码之前的 GLSL 文本。</summary>
    public string Preamble { get; init; } = "";

    /// <summary>拼接在编译器生成代码之后的 GLSL 文本。</summary>
    public string Epilogue { get; init; } = "";

    /// <summary>外壳版本标识，参与缓存键计算。</summary>
    public string Version { get; init; } = "";
}

/// <summary>把节点图编译为逐像素 GLSL 450 代码的纯 CPU 编译器（不依赖 WPF/Nex）。</summary>
internal static class ShaderGraphCompiler
{
    /// <summary>编译器实现版本；生成语义或文本变化时递增。</summary>
    public const string CompilerVersion = "1";

    private const string ImagePortId = "Image";
    private const string HelperFunctionsRaw = """
float sg_clamp01(float x) {
    return (x < 0.0) ? 0.0 : ((x > 1.0) ? 1.0 : x);
}

float sg_clampScalar(float x, float lo, float hi) {
    if (lo > hi) {
        float t = lo;
        lo = hi;
        hi = t;
    }
    return (x < lo) ? lo : ((x > hi) ? hi : x);
}

vec4 sg_clampColor(vec4 c, float lo, float hi) {
    return vec4(sg_clampScalar(c.r, lo, hi), sg_clampScalar(c.g, lo, hi), sg_clampScalar(c.b, lo, hi), c.a);
}

float sg_luminance(vec4 c) {
    return c.r * 0.2126 + c.g * 0.7152 + c.b * 0.0722;
}

float sg_mixScalar(float a, float b, float f) {
    f = (f < 0.0) ? 0.0 : ((f > 1.0) ? 1.0 : f);
    return a + (b - a) * f;
}

vec4 sg_mixColor(vec4 a, vec4 b, float f) {
    f = (f < 0.0) ? 0.0 : ((f > 1.0) ? 1.0 : f);
    return vec4(a.r + (b.r - a.r) * f, a.g + (b.g - a.g) * f, a.b + (b.b - a.b) * f, a.a + (b.a - a.a) * f);
}

float sg_smoothFactor(float f) {
    f = (f < 0.0) ? 0.0 : ((f > 1.0) ? 1.0 : f);
    return f * f * (3.0 - 2.0 * f);
}

vec4 sg_addColor(vec4 a, vec4 b) {
    return vec4(a.r + b.r, a.g + b.g, a.b + b.b, max(a.a, b.a));
}

vec4 sg_subtractColor(vec4 a, vec4 b) {
    return vec4(a.r - b.r, a.g - b.g, a.b - b.b, a.a);
}

vec4 sg_invertColor(vec4 c) {
    return vec4(1.0 - c.r, 1.0 - c.g, 1.0 - c.b, c.a);
}

float sg_adjustScalar(float x, float hue, float contrast, float highlight, float saturation, float brightness, float gamma) {
    float s = pow(max(0.0, x), 1.0 / max(0.01, gamma));
    s = sg_clamp01((s - 0.5) * contrast + 0.5) * brightness;
    return s;
}

vec4 sg_adjustColor(vec4 c, float hue, float contrast, float highlight, float saturation, float brightness, float gamma) {
    float l = sg_luminance(c);
    float sat = max(0.0, saturation);
    float r = l + (c.r - l) * sat;
    float g = l + (c.g - l) * sat;
    float b = l + (c.b - l) * sat;
    r = sg_clamp01((r - 0.5) * contrast + 0.5);
    g = sg_clamp01((g - 0.5) * contrast + 0.5);
    b = sg_clamp01((b - 0.5) * contrast + 0.5);
    float invGamma = 1.0 / max(0.01, gamma);
    r = pow(max(0.0, r), invGamma) * brightness * highlight;
    g = pow(max(0.0, g), invGamma) * brightness * highlight;
    b = pow(max(0.0, b), invGamma) * brightness * highlight;
    float angle = hue * 3.14159265358979323846 / 180.0;
    if (abs(angle) > 0.00001) {
        float co = cos(angle);
        float si = sin(angle);
        float nr = (0.213 + co * 0.787 - si * 0.213) * r + (0.715 - co * 0.715 - si * 0.715) * g + (0.072 - co * 0.072 + si * 0.928) * b;
        float ng = (0.213 - co * 0.213 + si * 0.143) * r + (0.715 + co * 0.285 + si * 0.140) * g + (0.072 - co * 0.072 - si * 0.283) * b;
        float nb = (0.213 - co * 0.213 - si * 0.787) * r + (0.715 - co * 0.715 + si * 0.715) * g + (0.072 + co * 0.928 + si * 0.072) * b;
        r = nr;
        g = ng;
        b = nb;
    }
    return vec4(sg_clamp01(r), sg_clamp01(g), sg_clamp01(b), c.a);
}
""";

    private static readonly string HelperFunctions = HelperFunctionsRaw.Replace("\r\n", "\n");

    /// <summary>
    /// 编译渲染器节点图：从当前输出节点的 Image 端口反向收集可达节点并生成 GLSL 450 片段着色器。
    /// 任意校验失败都会返回 <see cref="ShaderCompileResult.Success"/> 为 false 且 FragmentSource 为空的结果。
    /// </summary>
    /// <param name="shader">待编译的渲染器着色器配置。</param>
    /// <param name="prelude">GPU 端提供的 GLSL 外壳（前导与结尾）。</param>
    /// <returns>编译结果，包含完整源码、确定性缓存键与中文诊断。</returns>
    public static ShaderCompileResult CompileRenderer(ShaderConfig shader, ShaderGlslPrelude? prelude) =>
        CompileGraph(shader, prelude, isRenderer: true);

    /// <summary>
    /// 编译模型材质节点图：从输出节点的底色、金属度、粗糙度、环境光、透明度和自发光端口反向收集可达节点，
    /// 生成可注入 PBR 片元着色器的 GLSL 代码片段。
    /// </summary>
    /// <param name="shader">待编译的模型着色器配置。</param>
    /// <returns>编译结果；成功时 FragmentSource 为不含版本声明的 GLSL 函数片段。</returns>
    public static ShaderCompileResult CompileModel(ShaderConfig shader) =>
        CompileGraph(shader, new ShaderGlslPrelude(), isRenderer: false);

    private static ShaderCompileResult CompileGraph(ShaderConfig shader, ShaderGlslPrelude? prelude, bool isRenderer)
    {
        prelude ??= new ShaderGlslPrelude();
        var cacheKey = ComputeCacheKey(shader, prelude, isRenderer);
        var diagnostics = new List<ShaderCompileDiagnostic>();
        var diagnosticKeys = new HashSet<string>(StringComparer.Ordinal);

        void AddDiagnostic(string nodeId, string portId, string message)
        {
            if (diagnosticKeys.Add(nodeId + "\u0000" + portId + "\u0000" + message))
                diagnostics.Add(new ShaderCompileDiagnostic(nodeId, portId, message));
        }

        ShaderCompileResult Failed() => new()
        {
            Success = false,
            FragmentSource = "",
            CacheKey = cacheKey,
            Diagnostics = diagnostics
        };

        if (shader is null)
        {
            AddDiagnostic("", "", "节点图为空，无法编译。");
            return Failed();
        }

        var output = ShaderGraphRuntime.FindOutput(shader);
        if (output is null)
        {
            AddDiagnostic("", "", "节点图中没有输出节点。");
            return Failed();
        }

        var nodes = new Dictionary<string, ShaderNode>(StringComparer.Ordinal);
        if (shader.Nodes is not null)
        {
            foreach (var node in shader.Nodes)
            {
                if (node is not null && !string.IsNullOrWhiteSpace(node.Id)) nodes[node.Id] = node;
            }
        }

        IReadOnlyList<ShaderLink> links = shader.Links ?? new List<ShaderLink>();

        static string KindLabel(ShaderPortValueKind kind) => kind switch
        {
            ShaderPortValueKind.Color => "颜色",
            ShaderPortValueKind.Scalar => "数值",
            _ => "任意"
        };

        void CheckUnknownPorts(ShaderNode node, IReadOnlyList<ShaderPortSpec> ports)
        {
            var nodeLabel = ShaderNodeCatalog.Get(node.Type).Label;
            foreach (var link in links)
            {
                if (link is null || link.ToNode != node.Id) continue;
                if (ports.Any(p => string.Equals(p.Id, link.ToPort, StringComparison.OrdinalIgnoreCase))) continue;
                AddDiagnostic(node.Id, link.ToPort ?? "",
                    $"节点“{nodeLabel}”({node.Id}) 不存在输入端口“{link.ToPort}”。");
            }
        }

        ShaderNode? ValidateLink(ShaderNode target, ShaderPortSpec port, ShaderLink link)
        {
            var targetLabel = ShaderNodeCatalog.Get(target.Type).Label;
            if (link.FromNode == target.Id)
            {
                AddDiagnostic(target.Id, port.Id,
                    $"节点“{targetLabel}”({target.Id}) 的端口“{port.Label}”不能连接到自身。");
                return null;
            }
            if (!nodes.TryGetValue(link.FromNode, out var source))
            {
                AddDiagnostic(target.Id, port.Id,
                    $"节点“{targetLabel}”({target.Id}) 的端口“{port.Label}”连线来源节点“{link.FromNode}”不存在。");
                return null;
            }
            var sourceLabel = ShaderNodeCatalog.Get(source.Type).Label;
            if (source.Type is ShaderNodeType.Output or ShaderNodeType.Comment)
            {
                AddDiagnostic(target.Id, port.Id,
                    $"节点“{targetLabel}”({target.Id}) 的端口“{port.Label}”连线来源不能是“{sourceLabel}”节点。");
                return null;
            }
            var sourceKind = ShaderNodeCatalog.OutputKind(source.Type);
            if (!ShaderNodeCatalog.IsCompatible(sourceKind, port.Kind))
            {
                AddDiagnostic(target.Id, port.Id,
                    $"节点“{targetLabel}”({target.Id}) 的端口“{port.Label}”类型不兼容：来源“{sourceLabel}”输出{KindLabel(sourceKind)}，端口需要{KindLabel(port.Kind)}。");
                return null;
            }
            return source;
        }

        var outputPorts = ShaderNodeCatalog.Inputs(ShaderNodeType.Output, isRenderer);
        CheckUnknownPorts(output, outputPorts);

        ShaderNode? rootSource = null;
        if (isRenderer)
        {
            var imageSpec = ShaderGraphSemantics.FindPort(output, ImagePortId, isRenderer);
            if (imageSpec is null)
            {
                AddDiagnostic(output.Id, ImagePortId, $"输出节点({output.Id}) 缺少“画面”输入端口。");
                return Failed();
            }

            var imageLink = ShaderGraphSemantics.FindInputLink(links, output.Id, ImagePortId);
            if (imageLink is null)
            {
                AddDiagnostic(output.Id, imageSpec.Id, "输出节点的“画面”端口未连接。");
                return Failed();
            }

            rootSource = ValidateLink(output, imageSpec, imageLink);
            if (rootSource is null) return Failed();
        }

        var states = new Dictionary<string, int>(StringComparer.Ordinal); // 1=visiting, 2=done
        var kinds = new Dictionary<string, ShaderPortValueKind>(StringComparer.Ordinal);
        var ordered = new List<ShaderNode>();

        ShaderPortValueKind ResolveInputKind(ShaderNode node, ShaderPortSpec spec)
        {
            var link = ShaderGraphSemantics.FindInputLink(links, node.Id, spec.Id);
            if (link is not null && link.FromNode != node.Id &&
                nodes.TryGetValue(link.FromNode, out var source) &&
                ShaderGraphSemantics.IsUsableSource(source, node.Id) &&
                kinds.TryGetValue(source.Id, out var sourceKind))
            {
                return ShaderGraphSemantics.CoercedKind(sourceKind, spec.Kind);
            }
            var fallback = ShaderGraphSemantics.Coerce(ShaderGraphSemantics.DefaultInput(node, spec), spec.Kind);
            return fallback.IsColor ? ShaderPortValueKind.Color : ShaderPortValueKind.Scalar;
        }

        ShaderPortValueKind AnyInputKind(ShaderNode node, string portId)
        {
            var spec = ShaderGraphSemantics.FindPort(node, portId, isRenderer);
            return spec is null ? ShaderPortValueKind.Scalar : ResolveInputKind(node, spec);
        }

        ShaderPortValueKind InferKind(ShaderNode node)
        {
            switch (node.Type)
            {
                case ShaderNodeType.Reroute:
                    return AnyInputKind(node, "A");
                case ShaderNodeType.Multiply:
                case ShaderNodeType.Add:
                case ShaderNodeType.Subtract:
                case ShaderNodeType.Mix:
                case ShaderNodeType.Lerp:
                case ShaderNodeType.Smooth:
                    return AnyInputKind(node, "A") == ShaderPortValueKind.Color ||
                           AnyInputKind(node, "B") == ShaderPortValueKind.Color
                        ? ShaderPortValueKind.Color
                        : ShaderPortValueKind.Scalar;
                case ShaderNodeType.Clamp:
                case ShaderNodeType.Invert:
                    return AnyInputKind(node, "A");
                default:
                    var declared = ShaderNodeCatalog.OutputKind(node.Type);
                    return declared == ShaderPortValueKind.Any ? ShaderPortValueKind.Scalar : declared;
            }
        }

        void Resolve(ShaderNode node)
        {
            if (states.TryGetValue(node.Id, out var state))
            {
                if (state == 2) return;
                if (state == 1)
                {
                    var label = ShaderNodeCatalog.Get(node.Type).Label;
                    AddDiagnostic(node.Id, "", $"节点图中存在环（节点“{label}”({node.Id})）。");
                    return;
                }
            }
            states[node.Id] = 1;
            var ports = ShaderNodeCatalog.Inputs(node.Type, isRenderer);
            CheckUnknownPorts(node, ports);
            foreach (var port in ports)
            {
                var link = ShaderGraphSemantics.FindInputLink(links, node.Id, port.Id);
                if (link is null) continue;
                var source = ValidateLink(node, port, link);
                if (source is not null) Resolve(source);
            }
            var kind = InferKind(node);
            states[node.Id] = 2;
            kinds[node.Id] = kind;
            ordered.Add(node);
        }

        if (rootSource is not null)
        {
            Resolve(rootSource);
        }
        else
        {
            foreach (var port in outputPorts)
            {
                var link = ShaderGraphSemantics.FindInputLink(links, output.Id, port.Id);
                if (link is null) continue;
                var source = ValidateLink(output, port, link);
                if (source is not null) Resolve(source);
            }
        }
        if (diagnostics.Count > 0) return Failed();

        // ---- 代码生成（所有依赖已按拓扑序在 ordered 中，且校验通过） ----
        var varNames = new Dictionary<string, string>(StringComparer.Ordinal);
        var nodeLines = new List<string>();
        var curveDefinitions = new List<string>();
        var curveCount = 0;

        (string Expr, ShaderPortValueKind Kind) Input(ShaderNode node, string portId)
        {
            var spec = ShaderGraphSemantics.FindPort(node, portId, isRenderer);
            if (spec is null) return ("0.0", ShaderPortValueKind.Scalar);
            var link = ShaderGraphSemantics.FindInputLink(links, node.Id, spec.Id);
            if (link is not null && link.FromNode != node.Id &&
                nodes.TryGetValue(link.FromNode, out var source) &&
                ShaderGraphSemantics.IsUsableSource(source, node.Id) &&
                varNames.TryGetValue(source.Id, out var sourceVar) &&
                kinds.TryGetValue(source.Id, out var sourceKind))
            {
                return CoerceExpression(sourceVar, sourceKind, spec.Kind);
            }
            var fallback = ShaderGraphSemantics.Coerce(ShaderGraphSemantics.DefaultInput(node, spec), spec.Kind);
            return (Literal(fallback), fallback.IsColor ? ShaderPortValueKind.Color : ShaderPortValueKind.Scalar);
        }

        static (string Expr, ShaderPortValueKind Kind) CoerceExpression(string expr,
            ShaderPortValueKind sourceKind, ShaderPortValueKind targetKind)
        {
            var target = ShaderGraphSemantics.CoercedKind(sourceKind, targetKind);
            if (target == sourceKind) return (expr, sourceKind);
            if (target == ShaderPortValueKind.Scalar && sourceKind == ShaderPortValueKind.Color)
                return ($"sg_luminance({expr})", ShaderPortValueKind.Scalar);
            if (target == ShaderPortValueKind.Color && sourceKind == ShaderPortValueKind.Scalar)
                return ($"vec4({expr}, {expr}, {expr}, 1.0)", ShaderPortValueKind.Color);
            return (expr, target);
        }

        string EmitNode(ShaderNode node)
        {
            switch (node.Type)
            {
                case ShaderNodeType.Color:
                    return ColorLiteral(node.Color);
                case ShaderNodeType.Scalar:
                    return FloatLiteral(node.Value);
                case ShaderNodeType.Ramp:
                {
                    var factor = Input(node, "Factor");
                    return $"sg_mixColor({ColorLiteral(node.Color)}, {ColorLiteral(node.Color2)}, {factor.Expr})";
                }
                case ShaderNodeType.Image:
                    return isRenderer ? "sampleScene(uv)" : "sampleModelAlbedo(uv)";
                case ShaderNodeType.Reroute:
                    return Input(node, "A").Expr;
                case ShaderNodeType.Multiply:
                {
                    var a = Input(node, "A");
                    var b = Input(node, "B");
                    var isColor = kinds[node.Id] == ShaderPortValueKind.Color;
                    return isColor
                        ? $"({AsColor(a.Expr, a.Kind)} * {AsColor(b.Expr, b.Kind)})"
                        : $"({a.Expr} * {b.Expr})";
                }
                case ShaderNodeType.Add:
                {
                    var a = Input(node, "A");
                    var b = Input(node, "B");
                    return kinds[node.Id] == ShaderPortValueKind.Color
                        ? $"sg_addColor({AsColor(a.Expr, a.Kind)}, {AsColor(b.Expr, b.Kind)})"
                        : $"({a.Expr} + {b.Expr})";
                }
                case ShaderNodeType.Subtract:
                {
                    var a = Input(node, "A");
                    var b = Input(node, "B");
                    return kinds[node.Id] == ShaderPortValueKind.Color
                        ? $"sg_subtractColor({AsColor(a.Expr, a.Kind)}, {AsColor(b.Expr, b.Kind)})"
                        : $"({a.Expr} - {b.Expr})";
                }
                case ShaderNodeType.Mix:
                case ShaderNodeType.Lerp:
                {
                    var a = Input(node, "A");
                    var b = Input(node, "B");
                    var factor = Input(node, "Factor");
                    return kinds[node.Id] == ShaderPortValueKind.Color
                        ? $"sg_mixColor({AsColor(a.Expr, a.Kind)}, {AsColor(b.Expr, b.Kind)}, {factor.Expr})"
                        : $"sg_mixScalar({a.Expr}, {b.Expr}, {factor.Expr})";
                }
                case ShaderNodeType.Smooth:
                {
                    var a = Input(node, "A");
                    var b = Input(node, "B");
                    var factor = Input(node, "Factor");
                    var smooth = $"sg_smoothFactor({factor.Expr})";
                    return kinds[node.Id] == ShaderPortValueKind.Color
                        ? $"sg_mixColor({AsColor(a.Expr, a.Kind)}, {AsColor(b.Expr, b.Kind)}, {smooth})"
                        : $"sg_mixScalar({a.Expr}, {b.Expr}, {smooth})";
                }
                case ShaderNodeType.Power:
                {
                    var a = Input(node, "A");
                    var b = Input(node, "B");
                    return $"pow(max(0.0, {a.Expr}), {b.Expr})";
                }
                case ShaderNodeType.Sine:
                {
                    var a = Input(node, "A");
                    return $"sin({a.Expr} * 1.5707964)";
                }
                case ShaderNodeType.GreaterThan:
                case ShaderNodeType.GreaterEqual:
                case ShaderNodeType.LessThan:
                case ShaderNodeType.LessEqual:
                {
                    var a = Input(node, "A");
                    var b = Input(node, "B");
                    var op = node.Type switch
                    {
                        ShaderNodeType.GreaterThan => ">",
                        ShaderNodeType.GreaterEqual => ">=",
                        ShaderNodeType.LessThan => "<",
                        _ => "<="
                    };
                    return $"(({a.Expr} {op} {b.Expr}) ? 1.0 : 0.0)";
                }
                case ShaderNodeType.Equal:
                {
                    var a = Input(node, "A");
                    var b = Input(node, "B");
                    return $"(abs({a.Expr} - {b.Expr}) < 0.0001 ? 1.0 : 0.0)";
                }
                case ShaderNodeType.NotEqual:
                {
                    var a = Input(node, "A");
                    var b = Input(node, "B");
                    return $"(abs({a.Expr} - {b.Expr}) >= 0.0001 ? 1.0 : 0.0)";
                }
                case ShaderNodeType.And:
                {
                    var a = Input(node, "A");
                    var b = Input(node, "B");
                    return $"(({a.Expr} > 0.5 && {b.Expr} > 0.5) ? 1.0 : 0.0)";
                }
                case ShaderNodeType.Or:
                {
                    var a = Input(node, "A");
                    var b = Input(node, "B");
                    return $"(({a.Expr} > 0.5 || {b.Expr} > 0.5) ? 1.0 : 0.0)";
                }
                case ShaderNodeType.Not:
                {
                    var a = Input(node, "A");
                    return $"(({a.Expr} > 0.5) ? 0.0 : 1.0)";
                }
                case ShaderNodeType.If:
                {
                    var condition = Input(node, "Condition");
                    var whenTrue = Input(node, "True");
                    var whenFalse = Input(node, "False");
                    return $"(({condition.Expr} > 0.5) ? {whenTrue.Expr} : {whenFalse.Expr})";
                }
                case ShaderNodeType.Clamp:
                {
                    var a = Input(node, "A");
                    var lo = Input(node, "Min");
                    var hi = Input(node, "Max");
                    return kinds[node.Id] == ShaderPortValueKind.Color
                        ? $"sg_clampColor({AsColor(a.Expr, a.Kind)}, {lo.Expr}, {hi.Expr})"
                        : $"sg_clampScalar({a.Expr}, {lo.Expr}, {hi.Expr})";
                }
                case ShaderNodeType.Threshold:
                {
                    var a = Input(node, "A");
                    var threshold = Input(node, "Threshold");
                    return $"(({a.Expr} >= {threshold.Expr}) ? 1.0 : 0.0)";
                }
                case ShaderNodeType.Luminance:
                {
                    var a = Input(node, "A");
                    return $"sg_luminance({AsColor(a.Expr, a.Kind)})";
                }
                case ShaderNodeType.Invert:
                {
                    var a = Input(node, "A");
                    return kinds[node.Id] == ShaderPortValueKind.Color
                        ? $"sg_invertColor({AsColor(a.Expr, a.Kind)})"
                        : $"(1.0 - {a.Expr})";
                }
                case ShaderNodeType.ColorMix:
                {
                    var a = Input(node, "A");
                    var b = Input(node, "B");
                    var factor = Input(node, "Factor");
                    return $"sg_mixColor({AsColor(a.Expr, a.Kind)}, {AsColor(b.Expr, b.Kind)}, {factor.Expr})";
                }
                case ShaderNodeType.ColorAdd:
                {
                    var a = Input(node, "A");
                    var b = Input(node, "B");
                    return $"sg_addColor({AsColor(a.Expr, a.Kind)}, {AsColor(b.Expr, b.Kind)})";
                }
                case ShaderNodeType.ColorMultiply:
                {
                    var a = Input(node, "A");
                    var b = Input(node, "B");
                    return $"({AsColor(a.Expr, a.Kind)} * {AsColor(b.Expr, b.Kind)})";
                }
                case ShaderNodeType.ColorSubtract:
                {
                    var a = Input(node, "A");
                    var b = Input(node, "B");
                    return $"sg_subtractColor({AsColor(a.Expr, a.Kind)}, {AsColor(b.Expr, b.Kind)})";
                }
                case ShaderNodeType.ColorRamp:
                {
                    var factor = Input(node, "Factor");
                    return $"sg_mixColor({ColorLiteral(node.Color)}, {ColorLiteral(node.Color2)}, {factor.Expr})";
                }
                case ShaderNodeType.ColorCurve:
                {
                    var a = Input(node, "A");
                    var index = curveCount++;
                    var curve = node.Curve ?? shader.Curve ?? new ColorCurveConfig();
                    EmitCurveFunctions(curveDefinitions, $"sg_curve{index}", $"sg_applyCurve{index}", curve);
                    return $"sg_applyCurve{index}({AsColor(a.Expr, a.Kind)})";
                }
                case ShaderNodeType.HueShift:
                {
                    var a = Input(node, "A");
                    var value = Input(node, "Value");
                    return AdjustColorCall(a, value.Expr, "hue");
                }
                case ShaderNodeType.Contrast:
                {
                    var a = Input(node, "A");
                    var value = Input(node, "Value");
                    return AdjustColorCall(a, value.Expr, "contrast");
                }
                case ShaderNodeType.Highlight:
                {
                    var a = Input(node, "A");
                    var value = Input(node, "Value");
                    return AdjustColorCall(a, value.Expr, "highlight");
                }
                case ShaderNodeType.Saturation:
                {
                    var a = Input(node, "A");
                    var value = Input(node, "Value");
                    return AdjustColorCall(a, value.Expr, "saturation");
                }
                case ShaderNodeType.Brightness:
                {
                    var a = Input(node, "A");
                    var value = Input(node, "Value");
                    return AdjustColorCall(a, value.Expr, "brightness");
                }
                case ShaderNodeType.Gamma:
                {
                    var a = Input(node, "A");
                    var value = Input(node, "Value");
                    return AdjustColorCall(a, value.Expr, "gamma");
                }
                default:
                    return "0.0";
            }
        }

        static string AdjustColorCall((string Expr, ShaderPortValueKind Kind) a, string value, string field)
        {
            var hue = field == "hue" ? value : "0.0";
            var contrast = field == "contrast" ? value : "1.0";
            var highlight = field == "highlight" ? value : "1.0";
            var saturation = field == "saturation" ? value : "1.0";
            var brightness = field == "brightness" ? value : "1.0";
            var gamma = field == "gamma" ? value : "1.0";
            return a.Kind == ShaderPortValueKind.Color
                ? $"sg_adjustColor({a.Expr}, {hue}, {contrast}, {highlight}, {saturation}, {brightness}, {gamma})"
                : $"sg_adjustScalar({a.Expr}, {hue}, {contrast}, {highlight}, {saturation}, {brightness}, {gamma})";
        }

        for (var i = 0; i < ordered.Count; i++)
        {
            var node = ordered[i];
            var variable = "v" + i.ToString(CultureInfo.InvariantCulture);
            var kind = kinds[node.Id];
            var expr = EmitNode(node);
            nodeLines.Add($"    {(kind == ShaderPortValueKind.Color ? "vec4" : "float")} {variable} = {expr};");
            varNames[node.Id] = variable;
        }

        string rootColor;
        if (isRenderer)
        {
            var rootInput = Input(output, ImagePortId);
            rootColor = AsColor(rootInput.Expr, rootInput.Kind);
        }
        else
        {
            rootColor = "";
        }

        var generated = new StringBuilder();
        generated.Append("// Generated by ShaderGraphCompiler v").Append(CompilerVersion).Append('\n');
        generated.Append(HelperFunctions);
        if (!HelperFunctions.EndsWith('\n')) generated.Append('\n');
        if (!isRenderer)
        {
            generated.Append("vec4 sampleModelAlbedo(vec2 uv) {\n");
            generated.Append("    PBRProperties props = getPBRProperties();\n");
            generated.Append("    if (props.albedoTexIndex == 0) return vec4(1.0);\n");
            generated.Append("    return textureBindless2D(props.albedoTexIndex, props.samplerIndex, selectTexCoord(props.texCoordSets, UV_SLOT_ALBEDO));\n");
            generated.Append("}\n");
        }
        foreach (var definition in curveDefinitions)
        {
            generated.Append('\n').Append(definition);
            if (!definition.EndsWith('\n')) generated.Append('\n');
        }
        generated.Append('\n');
        if (isRenderer)
        {
            generated.Append("vec4 evalGraphBase(vec2 uv) {\n");
            foreach (var line in nodeLines) generated.Append(line).Append('\n');
            generated.Append("    vec4 sgOut = ").Append(rootColor).Append(";\n");
            generated.Append("    return clamp(sgOut, vec4(0.0), vec4(1.0));\n");
            generated.Append("}\n");
            generated.Append("vec4 evalGraph(vec2 uv) {\n");
            generated.Append("    float sgPixelate = ").Append(Input(output, "Pixelate").Expr).Append(";\n");
            generated.Append("    vec2 sgSampleUv = uv;\n");
            generated.Append("    if (sgPixelate > 0.001) {\n");
            generated.Append("        float sgCells = mix(360.0, 42.0, clamp(sgPixelate, 0.0, 1.0));\n");
            generated.Append("        sgSampleUv = (floor(uv * sgCells) + 0.5) / sgCells;\n");
            generated.Append("    }\n");
            generated.Append("    vec4 sgC = evalGraphBase(sgSampleUv);\n");
            generated.Append("    sgC.rgb *= pow(2.0, ").Append(Input(output, "Exposure").Expr).Append(");\n");
            generated.Append("    sgC.rgb = (sgC.rgb - 0.5) * ").Append(Input(output, "Contrast").Expr).Append(" + 0.5;\n");
            generated.Append("    float sgL = dot(sgC.rgb, vec3(0.2126, 0.7152, 0.0722));\n");
            generated.Append("    sgC.rgb = mix(vec3(sgL), sgC.rgb, ").Append(Input(output, "Saturation").Expr).Append(");\n");
            generated.Append("    float sgTemperature = ").Append(Input(output, "Temperature").Expr).Append(";\n");
            generated.Append("    float sgTint = ").Append(Input(output, "Tint").Expr).Append(";\n");
            generated.Append("    sgC.r += sgTemperature * 0.18 * (1.0 + sgL);\n");
            generated.Append("    sgC.b -= sgTemperature * 0.22 * (1.0 + sgL);\n");
            generated.Append("    sgC.g += sgTint * 0.18;\n");
            generated.Append("    sgC.r -= sgTint * 0.08;\n");
            generated.Append("    sgC.rgb = clamp(sgC.rgb, vec3(0.0), vec3(1.0));\n");
            generated.Append("    float sgSepia = clamp(").Append(Input(output, "Sepia").Expr).Append(", 0.0, 1.0);\n");
            generated.Append("    vec3 sgWarm = vec3(sgL * 1.07, sgL * 0.97, sgL * 0.78);\n");
            generated.Append("    sgC.rgb = mix(sgC.rgb, sgWarm, sgSepia);\n");
            generated.Append("    sgC.rgb = mix(sgC.rgb, vec3(1.0) - sgC.rgb, clamp(").Append(Input(output, "Invert").Expr).Append(", 0.0, 1.0));\n");
            generated.Append("    sgC.rgb *= ").Append(AsColor(Input(output, "ColorFilter").Expr, Input(output, "ColorFilter").Kind)).Append(".rgb;\n");
            generated.Append("    vec2 sgQ = (uv - vec2(0.5)) * vec2(1.0, 0.75);\n");
            generated.Append("    float sgVig = smoothstep(0.28, 0.78, length(sgQ));\n");
            generated.Append("    sgC.rgb *= 1.0 - clamp(").Append(Input(output, "Vignette").Expr).Append(", 0.0, 1.0) * sgVig * 0.75;\n");
            generated.Append("    float sgNoise = fract(sin(dot(uv * 715.0, vec2(12.9898, 78.233))) * 43758.5453) - 0.5;\n");
            generated.Append("    sgC.rgb += sgNoise * ").Append(Input(output, "Grain").Expr).Append(" * 0.22;\n");
            generated.Append("    sgC.rgb *= 1.0 - ").Append(Input(output, "Scanline").Expr).Append(" * (0.5 + 0.5 * sin(uv.y * 720.0));\n");
            generated.Append("    sgC.rgb = pow(clamp(sgC.rgb, vec3(0.0), vec3(1.0)), vec3(1.0 / max(0.2, ").Append(Input(output, "Gamma").Expr).Append(")));\n");
            generated.Append("    return vec4(clamp(sgC.rgb, vec3(0.0), vec3(1.0)), clamp(sgC.a, 0.0, 1.0));\n");
            generated.Append("}\n");
        }
        else
        {
            generated.Append("struct ModelGraphOutput {\n")
                .Append("    vec4 BaseColor;\n")
                .Append("    float Metallic;\n")
                .Append("    float Roughness;\n")
                .Append("    float Ambient;\n")
                .Append("    float Opacity;\n")
                .Append("    vec4 Emissive;\n")
                .Append("};\n");
            generated.Append("ModelGraphOutput evalGraph(vec2 uv) {\n");
            foreach (var line in nodeLines) generated.Append(line).Append('\n');
            generated.Append("    ModelGraphOutput sgOut;\n");
            foreach (var port in outputPorts)
            {
                var value = Input(output, port.Id);
                var expression = port.Kind == ShaderPortValueKind.Color
                    ? $"clamp({AsColor(value.Expr, value.Kind)}, vec4(0.0), vec4(1.0))"
                    : $"clamp({value.Expr}, 0.0, 1.0)";
                generated.Append("    sgOut.").Append(port.Id).Append(" = ").Append(expression).Append(";\n");
            }
            generated.Append("    return sgOut;\n");
            generated.Append("}\n");
        }

        var fragmentSource = isRenderer
            ? (prelude.Preamble ?? "") + "\n" + generated + "\n" + (prelude.Epilogue ?? "")
            : generated.ToString();
        return new ShaderCompileResult
        {
            Success = true,
            FragmentSource = fragmentSource,
            CacheKey = cacheKey,
            Diagnostics = []
        };
    }

    private static string AsColor(string expr, ShaderPortValueKind kind) =>
        kind == ShaderPortValueKind.Color ? expr : $"vec4({expr}, {expr}, {expr}, 1.0)";

    private static string FloatLiteral(float value)
    {
        if (float.IsNaN(value)) return "0.0";
        if (float.IsPositiveInfinity(value)) return "3.4028235e38";
        if (float.IsNegativeInfinity(value)) return "-3.4028235e38";
        var text = value.ToString("R", CultureInfo.InvariantCulture);
        if (text.IndexOf('.') < 0 && text.IndexOf('E') < 0 && text.IndexOf('e') < 0) text += ".0";
        return text;
    }

    private static string ColorLiteral(ColorValue color) =>
        $"vec4({FloatLiteral(color.R)}, {FloatLiteral(color.G)}, {FloatLiteral(color.B)}, {FloatLiteral(color.A)})";

    private static string Literal(ShaderGraphValue value) =>
        value.IsColor ? ColorLiteral(value.Color) : FloatLiteral(value.Scalar);

    private static List<CurvePoint> SortedPoints(IEnumerable<CurvePoint>? points) =>
        (points ?? []).Where(p => p is not null).OrderBy(p => p.X).ToList();

    private static void EmitCurveFunctions(List<string> definitions, string prefix, string applyName,
        ColorCurveConfig curve)
    {
        definitions.Add(CurveFunction($"{prefix}_master", SortedPoints(curve.Master)));
        definitions.Add(CurveFunction($"{prefix}_red", SortedPoints(curve.Red)));
        definitions.Add(CurveFunction($"{prefix}_green", SortedPoints(curve.Green)));
        definitions.Add(CurveFunction($"{prefix}_blue", SortedPoints(curve.Blue)));
        var sb = new StringBuilder();
        sb.Append("vec4 ").Append(applyName).Append("(vec4 c) {\n");
        sb.Append("    float r = ").Append(prefix).Append("_master(").Append(prefix)
            .Append("_red(sg_clamp01(c.r)));\n");
        sb.Append("    float g = ").Append(prefix).Append("_master(").Append(prefix)
            .Append("_green(sg_clamp01(c.g)));\n");
        sb.Append("    float b = ").Append(prefix).Append("_master(").Append(prefix)
            .Append("_blue(sg_clamp01(c.b)));\n");
        sb.Append("    return vec4(sg_clamp01(r), sg_clamp01(g), sg_clamp01(b), c.a);\n");
        sb.Append("}\n");
        definitions.Add(sb.ToString());
    }

    private static string CurveFunction(string name, List<CurvePoint> points)
    {
        var sb = new StringBuilder();
        sb.Append("float ").Append(name).Append("(float x) {\n");
        if (points.Count == 0)
        {
            sb.Append("    return x;\n");
        }
        else if (points.Count == 1)
        {
            sb.Append("    return ").Append(FloatLiteral(points[0].Y)).Append(";\n");
        }
        else
        {
            sb.Append("    if (x <= ").Append(FloatLiteral(points[0].X)).Append(") return ")
                .Append(FloatLiteral(points[0].Y)).Append(";\n");
            sb.Append("    if (x >= ").Append(FloatLiteral(points[^1].X)).Append(") return ")
                .Append(FloatLiteral(points[^1].Y)).Append(";\n");
            for (var i = 0; i < points.Count - 1; i++)
            {
                var x0 = FloatLiteral(points[i].X);
                var y0 = FloatLiteral(points[i].Y);
                var x1 = FloatLiteral(points[i + 1].X);
                var y1 = FloatLiteral(points[i + 1].Y);
                sb.Append("    if (x <= ").Append(x1).Append(") {\n");
                sb.Append("        float u = (x - ").Append(x0).Append(") / max(0.00001, ")
                    .Append(x1).Append(" - ").Append(x0).Append(");\n");
                sb.Append("        return ").Append(y0).Append(" + (").Append(y1).Append(" - ")
                    .Append(y0).Append(") * (u * u * (3.0 - 2.0 * u));\n");
                sb.Append("    }\n");
            }
            sb.Append("    return ").Append(FloatLiteral(points[^1].Y)).Append(";\n");
        }
        sb.Append("}\n");
        return sb.ToString();
    }

    private static string ComputeCacheKey(ShaderConfig? shader, ShaderGlslPrelude prelude, bool isRenderer = true)
    {
        var sb = new StringBuilder();
        sb.Append(isRenderer ? "renderer;" : "model;");

        void AppendText(string? text)
        {
            text ??= "";
            sb.Append(text.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(text).Append(';');
        }

        void AppendNumber(float value) =>
            AppendText(value.ToString("R", CultureInfo.InvariantCulture));

        void AppendColor(ColorValue color)
        {
            AppendNumber(color.R);
            sb.Append(',');
            AppendNumber(color.G);
            sb.Append(',');
            AppendNumber(color.B);
            sb.Append(',');
            AppendNumber(color.A);
            sb.Append(';');
        }

        void AppendCurve(ColorCurveConfig? curve)
        {
            if (curve is null)
            {
                AppendText("null-curve");
                return;
            }
            AppendText("curve");
            void AppendPoints(IEnumerable<CurvePoint>? points)
            {
                var sorted = SortedPoints(points);
                sb.Append(sorted.Count.ToString(CultureInfo.InvariantCulture)).Append('[');
                foreach (var point in sorted)
                {
                    AppendNumber(point.X);
                    sb.Append(',');
                    AppendNumber(point.Y);
                    sb.Append(';');
                }
                sb.Append(']');
            }
            AppendPoints(curve.Master);
            AppendPoints(curve.Red);
            AppendPoints(curve.Green);
            AppendPoints(curve.Blue);
        }

        AppendText("shader-graph-compiler");
        AppendText(CompilerVersion);
        AppendText(prelude.Version ?? "");
        AppendText(shader?.ActiveOutputNodeId ?? "");
        if (shader is null)
        {
            AppendText("null-shader");
        }
        else
        {
            var output = ShaderGraphRuntime.FindOutput(shader);
            AppendText(output?.Id ?? "");
            AppendText(output?.Type.ToString() ?? "");
            var nodes = shader.Nodes ?? new List<ShaderNode>();
            sb.Append('N').Append(nodes.Count.ToString(CultureInfo.InvariantCulture)).Append('{');
            foreach (var node in nodes)
            {
                if (node is null)
                {
                    AppendText("null-node");
                    continue;
                }
                AppendText(node.Id);
                AppendText(node.Type.ToString());
                AppendNumber(node.Value);
                AppendColor(node.Color);
                AppendColor(node.Color2);
                AppendCurve(node.Curve);
                if (node.InputValues is null)
                {
                    AppendText("null-values");
                }
                else
                {
                    sb.Append("IV{");
                    foreach (var pair in node.InputValues.OrderBy(p => p.Key, StringComparer.Ordinal))
                    {
                        AppendText(pair.Key);
                        AppendNumber(pair.Value);
                    }
                    sb.Append('}');
                }
                if (node.InputColors is null)
                {
                    AppendText("null-colors");
                }
                else
                {
                    sb.Append("IC{");
                    foreach (var pair in node.InputColors.OrderBy(p => p.Key, StringComparer.Ordinal))
                    {
                        AppendText(pair.Key);
                        AppendColor(pair.Value);
                    }
                    sb.Append('}');
                }
                sb.Append(';');
            }
            sb.Append('}');
            AppendCurve(shader.Curve);
            var links = shader.Links ?? new List<ShaderLink>();
            sb.Append('L').Append(links.Count.ToString(CultureInfo.InvariantCulture)).Append('{');
            foreach (var link in links)
            {
                if (link is null)
                {
                    AppendText("null-link");
                    continue;
                }
                AppendText(link.FromNode);
                AppendText(link.ToNode);
                AppendText(link.ToPort);
            }
            sb.Append('}');
        }
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
