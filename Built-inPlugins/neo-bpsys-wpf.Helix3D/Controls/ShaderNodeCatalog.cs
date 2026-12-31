using System.Windows.Media;
using Wpf.Ui.Controls;

namespace neo_bpsys_wpf.Helix3D.Controls;

internal enum ShaderPortValueKind
{
    Scalar,
    Color,
    /// <summary>中转/布局端口：连接时兼容任意类型，求值时保留源值类型。</summary>
    Any
}

internal enum ShaderColorFallback
{
    Fixed,
    NodeColor,
    NodeColor2
}

internal sealed record ShaderPortSpec(
    string Id,
    string Label,
    ShaderPortValueKind Kind,
    float DefaultScalar,
    float Min,
    float Max,
    bool UsesNodeValue,
    ColorValue DefaultColor,
    ShaderColorFallback ColorFallback);

internal sealed record ShaderNodeDefinition(
    ShaderNodeType Type,
    string Label,
    string Category,
    SymbolRegular Icon,
    Color Accent,
    string Description,
    float DefaultValue,
    bool HasValueField = false,
    bool HasColorField = false,
    bool HasColor2Field = false,
    bool HasCurveEditor = false,
    bool HasTextEditor = false,
    bool HasSizeFields = false);

/// <summary>Drives the node palette and parameter inspector from the shader node model and its evaluators.</summary>
internal static class ShaderNodeCatalog
{
    public const string CategoryInput = "输入";
    public const string CategoryMath = "数学运算";
    public const string CategoryLogic = "条件与逻辑";
    public const string CategoryColor = "颜色运算";
    public const string CategoryAdjust = "图像调整";
    public const string CategoryOutput = "输出";
    public const string CategoryUtility = "布局与中转";
    public const string CategoryOther = "其他";

    private static readonly ColorValue Black = new(0, 0, 0, 1);

    public static IReadOnlyList<ShaderNodeDefinition> All { get; } =
    [
        new(ShaderNodeType.Color, "颜色", CategoryInput, SymbolRegular.ColorFill24, Color.FromRgb(0xA4, 0x89, 0xFF), "输出固定颜色。", 0.5f, HasColorField: true),
        new(ShaderNodeType.Scalar, "数值", CategoryInput, SymbolRegular.NumberSymbol24, Color.FromRgb(0x53, 0xCD, 0xC2), "输出固定数值。", 0.5f, HasValueField: true),
        new(ShaderNodeType.Ramp, "渐变", CategoryInput, SymbolRegular.ColorBackground24, Color.FromRgb(0xFF, 0xA5, 0x5C), "按系数在起始色与结束色之间渐变。", 0.5f, HasColorField: true, HasColor2Field: true),
        new(ShaderNodeType.Image, "画面输入", CategoryInput, SymbolRegular.ImageSparkle24, Color.FromRgb(0x7F, 0xD4, 0xFF), "当前像素的最终画面颜色，用于逐像素调色。", 0.5f),

        new(ShaderNodeType.Multiply, "相乘", CategoryMath, SymbolRegular.MathSymbols24, Color.FromRgb(0x61, 0xBE, 0xFF), "输入相乘；颜色逐通道相乘。", 0.5f),
        new(ShaderNodeType.Mix, "混合", CategoryMath, SymbolRegular.PaintBrush24, Color.FromRgb(0xD3, 0x86, 0xFF), "按系数在 A、B 之间线性插值。", 0.5f),
        new(ShaderNodeType.Add, "相加", CategoryMath, SymbolRegular.Add24, Color.FromRgb(0x9A, 0xD9, 0xFF), "输入相加。", 0.5f),
        new(ShaderNodeType.Subtract, "相减", CategoryMath, SymbolRegular.SubtractCircle24, Color.FromRgb(0xFF, 0xB3, 0xC1), "A 减去 B。", 0.5f),
        new(ShaderNodeType.Power, "幂运算", CategoryMath, SymbolRegular.ArrowTrending24, Color.FromRgb(0xFF, 0xE1, 0x9B), "以 A 为底、B 为指数求幂。", 0.5f),
        new(ShaderNodeType.Sine, "正弦", CategoryMath, SymbolRegular.SineWaveDots24, Color.FromRgb(0xB0, 0xF0, 0xC5), "计算 sin(A × π/2)。", 0.5f),
        new(ShaderNodeType.Clamp, "钳制", CategoryMath, SymbolRegular.Ruler24, Color.FromRgb(0x7F, 0xD4, 0xFF), "把输入限制在最小值与最大值之间。", 0.5f),
        new(ShaderNodeType.Lerp, "插值", CategoryMath, SymbolRegular.ArrowTrendingLines24, Color.FromRgb(0x9D, 0xC4, 0xFF), "按系数线性插值。", 0.5f),
        new(ShaderNodeType.Smooth, "平滑过渡", CategoryMath, SymbolRegular.ArrowCurveDownLeft24, Color.FromRgb(0x8A, 0xDB, 0xB5), "按系数做平滑阶梯插值。", 0.5f),
        new(ShaderNodeType.Threshold, "阈值", CategoryMath, SymbolRegular.Filter24, Color.FromRgb(0xFF, 0xC2, 0x7A), "输入达到阈值时输出 1，否则输出 0。", 0.5f),
        new(ShaderNodeType.Luminance, "亮度提取", CategoryMath, SymbolRegular.BrightnessHigh24, Color.FromRgb(0xFF, 0xE0, 0x8A), "提取颜色的亮度。", 0.5f),
        new(ShaderNodeType.Invert, "反相", CategoryMath, SymbolRegular.CircleHalfFill24, Color.FromRgb(0xB9, 0xB3, 0xFF), "颜色取反，或数值取 1 − x。", 0.5f),

        new(ShaderNodeType.GreaterThan, "大于", CategoryLogic, SymbolRegular.ItemCompare24, Color.FromRgb(0xFF, 0xD1, 0x66), "A 大于 B 时输出 1，否则输出 0。", 0.5f),
        new(ShaderNodeType.GreaterEqual, "大于等于", CategoryLogic, SymbolRegular.ItemCompare24, Color.FromRgb(0xFF, 0xD1, 0x66), "A 大于等于 B 时输出 1，否则输出 0。", 0.5f),
        new(ShaderNodeType.LessThan, "小于", CategoryLogic, SymbolRegular.ItemCompare24, Color.FromRgb(0xFF, 0xD1, 0x66), "A 小于 B 时输出 1，否则输出 0。", 0.5f),
        new(ShaderNodeType.LessEqual, "小于等于", CategoryLogic, SymbolRegular.ItemCompare24, Color.FromRgb(0xFF, 0xD1, 0x66), "A 小于等于 B 时输出 1，否则输出 0。", 0.5f),
        new(ShaderNodeType.Equal, "相等", CategoryLogic, SymbolRegular.EqualCircle24, Color.FromRgb(0xFF, 0xD1, 0x66), "A 与 B 相等时输出 1，否则输出 0。", 0.5f),
        new(ShaderNodeType.NotEqual, "不相等", CategoryLogic, SymbolRegular.EqualOff24, Color.FromRgb(0xFF, 0xD1, 0x66), "A 与 B 不相等时输出 1，否则输出 0。", 0.5f),
        new(ShaderNodeType.And, "逻辑与", CategoryLogic, SymbolRegular.Checkmark24, Color.FromRgb(0xF5, 0xC2, 0x6B), "A、B 都大于 0.5 时输出 1。", 0.5f),
        new(ShaderNodeType.Or, "逻辑或", CategoryLogic, SymbolRegular.Branch24, Color.FromRgb(0xF5, 0xC2, 0x6B), "A、B 任一大于 0.5 时输出 1。", 0.5f),
        new(ShaderNodeType.Not, "逻辑非", CategoryLogic, SymbolRegular.Dismiss24, Color.FromRgb(0xF5, 0xC2, 0x6B), "A 不大于 0.5 时输出 1。", 0.5f),
        new(ShaderNodeType.If, "条件选择", CategoryLogic, SymbolRegular.BranchFork24, Color.FromRgb(0xFF, 0xB8, 0x6B), "条件大于 0.5 时取“成立时”输入，否则取“不成立时”输入。", 0.5f),

        new(ShaderNodeType.ColorMix, "颜色混合", CategoryColor, SymbolRegular.Shapes24, Color.FromRgb(0xE3, 0x9B, 0xFF), "按系数混合两种颜色。", 0.5f),
        new(ShaderNodeType.ColorAdd, "颜色相加", CategoryColor, SymbolRegular.Color24, Color.FromRgb(0xD4, 0x8C, 0xFF), "两种颜色逐通道相加。", 0.5f),
        new(ShaderNodeType.ColorMultiply, "颜色相乘", CategoryColor, SymbolRegular.PaintBucket24, Color.FromRgb(0xBF, 0x86, 0xFF), "两种颜色逐通道相乘。", 0.5f),
        new(ShaderNodeType.ColorSubtract, "颜色相减", CategoryColor, SymbolRegular.ColorLine24, Color.FromRgb(0xE0, 0x8E, 0xD1), "颜色 A 减去颜色 B。", 0.5f),
        new(ShaderNodeType.ColorRamp, "颜色渐变", CategoryColor, SymbolRegular.ColorBackground24, Color.FromRgb(0xFF, 0xB0, 0x7A), "按系数在两种颜色之间渐变。", 0.5f, HasColorField: true, HasColor2Field: true),
        new(ShaderNodeType.ColorCurve, "颜色曲线", CategoryColor, SymbolRegular.DataLine24, Color.FromRgb(0xC5, 0xA3, 0xFF), "用节点独立或沿用共享的白、红、绿、蓝曲线调整颜色。", 0.5f, HasCurveEditor: true),
        new(ShaderNodeType.Reroute, "中转", CategoryUtility, SymbolRegular.ArrowRight24, Color.FromRgb(0x9D, 0xC4, 0xFF), "把任意类型的值原样转接到下一个端口，用于整理连线。", 0.5f),
        new(ShaderNodeType.Comment, "注释", CategoryUtility, SymbolRegular.Note24, Color.FromRgb(0xD8, 0xC5, 0x9A), "在画布上保留说明文字，不参与求值。", 0.5f, HasTextEditor: true, HasSizeFields: true),

        new(ShaderNodeType.HueShift, "色相偏移", CategoryAdjust, SymbolRegular.Eyedropper24, Color.FromRgb(0x7E, 0xDC, 0xF0), "按偏移角度旋转色相。", 0f),
        new(ShaderNodeType.Contrast, "对比度", CategoryAdjust, SymbolRegular.CircleHighlight24, Color.FromRgb(0x8F, 0xD4, 0xFF), "调整对比度。", 1f),
        new(ShaderNodeType.Highlight, "高光", CategoryAdjust, SymbolRegular.Sparkle24, Color.FromRgb(0xFF, 0xE0, 0x8A), "调整高光。", 1f),
        new(ShaderNodeType.Saturation, "饱和度", CategoryAdjust, SymbolRegular.Drop24, Color.FromRgb(0x7E, 0xDC, 0xB8), "调整饱和度。", 1f),
        new(ShaderNodeType.Brightness, "亮度", CategoryAdjust, SymbolRegular.BrightnessHigh24, Color.FromRgb(0xFF, 0xD2, 0x8A), "调整亮度。", 1f),
        new(ShaderNodeType.Gamma, "伽马", CategoryAdjust, SymbolRegular.ArrowTrending24, Color.FromRgb(0xB7, 0xD4, 0xFF), "调整伽马。", 1f),

        new(ShaderNodeType.Output, "输出", CategoryOutput, SymbolRegular.Cube24, Color.FromRgb(0xFF, 0xB2, 0x8A), "材质或画面渲染的最终输出。", 0.5f)
    ];

    private static readonly Dictionary<ShaderNodeType, ShaderNodeDefinition> ByType = All.ToDictionary(d => d.Type);

    public static ShaderNodeDefinition Get(ShaderNodeType type) => ByType.TryGetValue(type, out var definition)
        ? definition
        : new ShaderNodeDefinition(type, type.ToString(), CategoryOther, SymbolRegular.Cube24,
            Color.FromRgb(0xB0, 0xB8, 0xC8), "尚未提供专用编辑界面的节点类型。", 0.5f);

    /// <summary>除注释外，节点图求值器支持全部节点类型；颜色节点在画面渲染器里保持 RGB。</summary>
    public static bool SupportsRendererScalar(ShaderNodeType type) => type != ShaderNodeType.Comment;

    /// <summary>判断输出端口的类型能否接入输入端口的类型。</summary>
    public static bool IsCompatible(ShaderPortValueKind output, ShaderPortValueKind input) =>
        output == ShaderPortValueKind.Any || input == ShaderPortValueKind.Any || output == input;

    /// <summary>Returns the data type produced by a node's output port.</summary>
    public static ShaderPortValueKind OutputKind(ShaderNodeType type) => type switch
    {
        ShaderNodeType.Reroute or ShaderNodeType.Multiply or ShaderNodeType.Mix or ShaderNodeType.Add
            or ShaderNodeType.Subtract or ShaderNodeType.Clamp or ShaderNodeType.Lerp or ShaderNodeType.Smooth
            or ShaderNodeType.Invert => ShaderPortValueKind.Any,
        ShaderNodeType.Color or ShaderNodeType.Ramp or ShaderNodeType.ColorMix or ShaderNodeType.ColorAdd
            or ShaderNodeType.ColorMultiply or ShaderNodeType.ColorSubtract or ShaderNodeType.ColorRamp
            or ShaderNodeType.ColorCurve or ShaderNodeType.HueShift or ShaderNodeType.Contrast
            or ShaderNodeType.Highlight or ShaderNodeType.Saturation or ShaderNodeType.Brightness
            or ShaderNodeType.Gamma or ShaderNodeType.Image => ShaderPortValueKind.Color,
        _ => ShaderPortValueKind.Scalar
    };

    public static IReadOnlyList<ShaderPortSpec> Inputs(ShaderNodeType type, bool isRenderer) => type switch
    {
        ShaderNodeType.Reroute => [AnyPort("A", "输入")],
        ShaderNodeType.Comment or ShaderNodeType.Image => [],
        ShaderNodeType.Ramp => [Scalar("Factor", "系数", 0.5f, 0f, 1f, usesNodeValue: true)],
        ShaderNodeType.Multiply => [AnyPort("A", "A", 1f), AnyPort("B", "B", 1f)],
        ShaderNodeType.Mix => [AnyPort("A", "A", 0f), AnyPort("B", "B", 1f), Scalar("Factor", "系数", 0.5f, 0f, 1f, usesNodeValue: true)],
        ShaderNodeType.Add => [AnyPort("A", "A", 0f), AnyPort("B", "B", 0f)],
        ShaderNodeType.Subtract => [AnyPort("A", "A", 0f), AnyPort("B", "B", 0f)],
        ShaderNodeType.Power => [Scalar("A", "底数", 1f), Scalar("B", "指数", 1f)],
        ShaderNodeType.Sine => [Scalar("A", "角度", 0f)],
        ShaderNodeType.GreaterThan or ShaderNodeType.GreaterEqual or ShaderNodeType.LessThan or ShaderNodeType.LessEqual
            or ShaderNodeType.Equal or ShaderNodeType.NotEqual or ShaderNodeType.And or ShaderNodeType.Or =>
            [Scalar("A", "A", 0f), Scalar("B", "B", 0f)],
        ShaderNodeType.Not => [Scalar("A", "输入", 0f)],
        ShaderNodeType.If =>
        [
            Scalar("Condition", "条件", 0f),
            Scalar("True", "成立时", 0f),
            Scalar("False", "不成立时", 0f)
        ],
        ShaderNodeType.Clamp => [AnyPort("A", "数值", 0.5f, usesNodeValue: true), Scalar("Min", "最小值", 0f), Scalar("Max", "最大值", 1f)],
        ShaderNodeType.Lerp => [AnyPort("A", "起点", 0f), AnyPort("B", "终点", 1f), Scalar("Factor", "系数", 0.5f, 0f, 1f, usesNodeValue: true)],
        ShaderNodeType.Smooth => [AnyPort("A", "起点", 0f), AnyPort("B", "终点", 1f), Scalar("Factor", "系数", 0.5f, 0f, 1f, usesNodeValue: true)],
        ShaderNodeType.Threshold => [Scalar("A", "输入", 0f), Scalar("Threshold", "阈值", 0.5f, usesNodeValue: true)],
        ShaderNodeType.Luminance => [ColorPort("A", "颜色")],
        ShaderNodeType.Invert => [AnyPort("A", "输入", 0f)],
        ShaderNodeType.ColorMix =>
        [
            ColorPort("A", "颜色 A"),
            ColorPort("B", "颜色 B", ShaderColorFallback.NodeColor2),
            Scalar("Factor", "系数", 0.5f, 0f, 1f, usesNodeValue: true)
        ],
        ShaderNodeType.ColorAdd or ShaderNodeType.ColorMultiply or ShaderNodeType.ColorSubtract =>
            [ColorPort("A", "颜色 A"), ColorPort("B", "颜色 B", ShaderColorFallback.NodeColor2)],
        ShaderNodeType.ColorRamp => [Scalar("Factor", "系数", 0.5f, 0f, 1f, usesNodeValue: true)],
        ShaderNodeType.ColorCurve => [ColorPort("A", "颜色")],
        ShaderNodeType.HueShift => [ColorPort("A", "颜色"), Scalar("Value", "偏移角度", 0f, -180f, 180f, usesNodeValue: true)],
        ShaderNodeType.Contrast => [ColorPort("A", "颜色"), Scalar("Value", "对比度", 1f, 0f, 4f, usesNodeValue: true)],
        ShaderNodeType.Highlight => [ColorPort("A", "颜色"), Scalar("Value", "高光", 1f, 0f, 4f, usesNodeValue: true)],
        ShaderNodeType.Saturation => [ColorPort("A", "颜色"), Scalar("Value", "饱和度", 1f, 0f, 4f, usesNodeValue: true)],
        ShaderNodeType.Brightness => [ColorPort("A", "颜色"), Scalar("Value", "亮度", 1f, 0f, 4f, usesNodeValue: true)],
        ShaderNodeType.Gamma => [ColorPort("A", "颜色"), Scalar("Value", "伽马", 1f, 0.01f, 4f, usesNodeValue: true)],
        ShaderNodeType.Output when isRenderer =>
        [
            Scalar("Exposure", "曝光", 0f), Scalar("Contrast", "对比度", 1f), Scalar("Saturation", "饱和度", 1f),
            Scalar("Temperature", "色温", 0f), Scalar("Tint", "色调", 0f), Scalar("Vignette", "暗角", 0f),
            Scalar("Grain", "颗粒", 0f), Scalar("Pixelate", "像素化", 0f), Scalar("Invert", "反色", 0f),
            Scalar("Sepia", "怀旧", 0f), Scalar("Scanline", "扫描线", 0f), Scalar("Gamma", "伽马", 1f, 0.01f, 4f),
            ColorPort("ColorFilter", "颜色滤镜", ShaderColorFallback.Fixed, ColorValue.White),
            ColorPort("Image", "画面", ShaderColorFallback.Fixed, ColorValue.White)
        ],
        ShaderNodeType.Output =>
        [
            ColorPort("BaseColor", "底色", ShaderColorFallback.Fixed, ColorValue.White),
            Scalar("Metallic", "金属度", 0.05f, 0f, 1f),
            Scalar("Roughness", "粗糙度", 0.55f, 0f, 1f),
            Scalar("Ambient", "环境光", 0.35f, 0f, 1f),
            Scalar("Opacity", "透明度", 1f, 0f, 1f),
            ColorPort("Emissive", "自发光", ShaderColorFallback.Fixed, Black)
        ],
        _ => []
    };

    private static ShaderPortSpec Scalar(string id, string label, float defaultValue, float min = -10f, float max = 10f, bool usesNodeValue = false) =>
        new(id, label, ShaderPortValueKind.Scalar, defaultValue, min, max, usesNodeValue, ColorValue.White, ShaderColorFallback.Fixed);

    private static ShaderPortSpec ColorPort(string id, string label, ShaderColorFallback fallback = ShaderColorFallback.NodeColor, ColorValue? fixedColor = null) =>
        new(id, label, ShaderPortValueKind.Color, 0f, 0f, 4f, false, fixedColor ?? ColorValue.White, fallback);

    private static ShaderPortSpec AnyPort(string id, string label, float defaultValue = 0f, float min = -10f, float max = 10f,
        bool usesNodeValue = false) =>
        new(id, label, ShaderPortValueKind.Any, defaultValue, min, max, usesNodeValue, ColorValue.White, ShaderColorFallback.Fixed);
}
