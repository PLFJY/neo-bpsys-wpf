using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace neo_bpsys_wpf.Helix3D.Controls;

/// <summary>编辑器与前台共用的 GPU 画面渲染器（曝光、调色、暗角、颗粒、像素化、扫描线等）。</summary>
public sealed class HelixRendererEffect : ShaderEffect
{
    /// <summary>输入画面。</summary>
    public static readonly DependencyProperty InputProperty = RegisterPixelShaderSamplerProperty("Input", typeof(HelixRendererEffect), 0);
    /// <summary>曝光（档）。</summary>
    public static readonly DependencyProperty ExposureProperty = Float("Exposure", 0);
    /// <summary>对比度。</summary>
    public static readonly DependencyProperty ContrastProperty = Float("Contrast", 1);
    /// <summary>饱和度。</summary>
    public static readonly DependencyProperty SaturationProperty = Float("Saturation", 1);
    /// <summary>色温。</summary>
    public static readonly DependencyProperty TemperatureProperty = Float("Temperature", 0);
    /// <summary>色调。</summary>
    public static readonly DependencyProperty TintProperty = Float("Tint", 0);
    /// <summary>暗角。</summary>
    public static readonly DependencyProperty VignetteProperty = Float("Vignette", 0);
    /// <summary>颗粒。</summary>
    public static readonly DependencyProperty GrainProperty = Float("Grain", 0);
    /// <summary>像素化。</summary>
    public static readonly DependencyProperty PixelateProperty = Float("Pixelate", 0);
    /// <summary>反相。</summary>
    public static readonly DependencyProperty InvertProperty = Float("Invert", 0);
    /// <summary>棕褐。</summary>
    public static readonly DependencyProperty SepiaProperty = Float("Sepia", 0);
    /// <summary>扫描线。</summary>
    public static readonly DependencyProperty ScanlineProperty = Float("Scanline", 0);
    /// <summary>伽马。</summary>
    public static readonly DependencyProperty GammaProperty = Float("Gamma", 1);
    /// <summary>颗粒相位。</summary>
    public static readonly DependencyProperty PhaseProperty = Float("Phase", 0);

    private static DependencyProperty Float(string name, double value) =>
        DependencyProperty.Register(name, typeof(double), typeof(HelixRendererEffect),
            new UIPropertyMetadata(value, PixelShaderConstantCallback(0)));

    static HelixRendererEffect()
    {
        // The constant callback index is assigned in declaration order when the class is created.
        var fields = typeof(HelixRendererEffect).GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
        var properties = fields.Where(f => f.FieldType == typeof(DependencyProperty) && f.Name != nameof(InputProperty))
            .Select(f => (DependencyProperty)f.GetValue(null)!).ToArray();
        for (var i = 0; i < properties.Length; i++) properties[i].OverrideMetadata(typeof(HelixRendererEffect), new UIPropertyMetadata(0.0, PixelShaderConstantCallback(i)));
    }

    /// <summary>创建效果实例。</summary>
    public HelixRendererEffect()
    {
        var index = 0;
        foreach (var field in typeof(HelixRendererEffect).GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
                     .Where(f => f.FieldType == typeof(DependencyProperty) && f.Name != nameof(InputProperty)))
            SetValue((DependencyProperty)field.GetValue(null)!, field.Name switch
            {
                nameof(ContrastProperty) => 1.0, nameof(SaturationProperty) => 1.0, nameof(GammaProperty) => 1.0,
                _ => 0.0
            });
        PixelShader = new PixelShader { UriSource = new Uri("pack://application:,,,/neo-bpsys-wpf.Helix3D;component/Controls/ColorGrade.ps") };
        UpdateShaderValue(InputProperty);
        UpdateValues();
    }

    /// <summary>用渲染节点参数更新着色阶段。</summary>
    public void Apply(float exposure, float contrast, float saturation, float temperature, float tint,
        float vignette, float grain, float pixelate, float invert, float sepia, float scanline, float gamma, float phase)
    {
        SetValue(ExposureProperty, (double)exposure); SetValue(ContrastProperty, (double)contrast);
        SetValue(SaturationProperty, (double)saturation); SetValue(TemperatureProperty, (double)temperature);
        SetValue(TintProperty, (double)tint); SetValue(VignetteProperty, (double)vignette);
        SetValue(GrainProperty, (double)grain); SetValue(PixelateProperty, (double)pixelate);
        SetValue(InvertProperty, (double)invert); SetValue(SepiaProperty, (double)sepia);
        SetValue(ScanlineProperty, (double)scanline); SetValue(GammaProperty, (double)gamma);
        SetValue(PhaseProperty, (double)phase);
        UpdateValues();
    }

    private void UpdateValues()
    {
        foreach (var dp in new[] { ExposureProperty, ContrastProperty, SaturationProperty, TemperatureProperty, TintProperty,
                     VignetteProperty, GrainProperty, PixelateProperty, InvertProperty, SepiaProperty, ScanlineProperty, GammaProperty, PhaseProperty })
            UpdateShaderValue(dp);
    }
}
