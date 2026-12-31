using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;

namespace neo_bpsys_wpf.Helix3D.Controls;

/// <summary>编辑器与前台共用的 GPU 画面渲染器（曝光、调色、暗角、颗粒、像素化、扫描线等）。</summary>
public sealed class HelixRendererEffect : ShaderEffect
{
    /// <summary>输入画面。</summary>
    public static readonly DependencyProperty InputProperty = RegisterPixelShaderSamplerProperty("Input", typeof(HelixRendererEffect), 0);
    /// <summary>曝光（档）。</summary>
    public static readonly DependencyProperty ExposureProperty = Float("Exposure", 0, 0);
    /// <summary>对比度。</summary>
    public static readonly DependencyProperty ContrastProperty = Float("Contrast", 1, 1);
    /// <summary>饱和度。</summary>
    public static readonly DependencyProperty SaturationProperty = Float("Saturation", 1, 2);
    /// <summary>色温。</summary>
    public static readonly DependencyProperty TemperatureProperty = Float("Temperature", 0, 3);
    /// <summary>色调。</summary>
    public static readonly DependencyProperty TintProperty = Float("Tint", 0, 4);
    /// <summary>暗角。</summary>
    public static readonly DependencyProperty VignetteProperty = Float("Vignette", 0, 5);
    /// <summary>颗粒。</summary>
    public static readonly DependencyProperty GrainProperty = Float("Grain", 0, 6);
    /// <summary>像素化。</summary>
    public static readonly DependencyProperty PixelateProperty = Float("Pixelate", 0, 7);
    /// <summary>反相。</summary>
    public static readonly DependencyProperty InvertProperty = Float("Invert", 0, 8);
    /// <summary>棕褐。</summary>
    public static readonly DependencyProperty SepiaProperty = Float("Sepia", 0, 9);
    /// <summary>扫描线。</summary>
    public static readonly DependencyProperty ScanlineProperty = Float("Scanline", 0, 10);
    /// <summary>伽马。</summary>
    public static readonly DependencyProperty GammaProperty = Float("Gamma", 1, 11);
    /// <summary>颗粒相位。</summary>
    public static readonly DependencyProperty PhaseProperty = Float("Phase", 0, 12);
    /// <summary>色相偏移（度）。</summary>
    public static readonly DependencyProperty HueProperty = Float("Hue", 0, 13);
    /// <summary>高光强度。</summary>
    public static readonly DependencyProperty HighlightProperty = Float("Highlight", 1, 14);
    /// <summary>颜色滤镜红色分量。</summary>
    public static readonly DependencyProperty FilterRProperty = Float("FilterR", 1, 15);
    /// <summary>颜色滤镜绿色分量。</summary>
    public static readonly DependencyProperty FilterGProperty = Float("FilterG", 1, 16);
    /// <summary>颜色滤镜蓝色分量。</summary>
    public static readonly DependencyProperty FilterBProperty = Float("FilterB", 1, 17);
    /// <summary>颜色曲线查找表（256×1，依次映射白、红、绿、蓝曲线）。</summary>
    public static readonly DependencyProperty CurveLutProperty =
        RegisterPixelShaderSamplerProperty("CurveLut", typeof(HelixRendererEffect), 1);

    private static DependencyProperty Float(string name, double value, int registerIndex) =>
        DependencyProperty.Register(name, typeof(double), typeof(HelixRendererEffect),
            new UIPropertyMetadata(value, PixelShaderConstantCallback(registerIndex)));

    /// <summary>创建效果实例。</summary>
    public HelixRendererEffect()
    {
        PixelShader = new PixelShader { UriSource = new Uri("pack://application:,,,/neo-bpsys-wpf.Helix3D;component/Controls/ColorGrade.ps") };
        UpdateShaderValue(InputProperty);
        SetValue(CurveLutProperty, new ImageBrush(BuildCurveLut(null)));
        UpdateValues();
    }

    /// <summary>用渲染节点参数更新着色阶段。</summary>
    public void Apply(float exposure, float contrast, float saturation, float temperature, float tint,
        float vignette, float grain, float pixelate, float invert, float sepia, float scanline, float gamma, float phase,
        float hue = 0, float highlight = 1, ColorCurveConfig? curve = null, ColorValue? colorFilter = null)
    {
        SetValue(ExposureProperty, (double)exposure); SetValue(ContrastProperty, (double)contrast);
        SetValue(SaturationProperty, (double)saturation); SetValue(TemperatureProperty, (double)temperature);
        SetValue(TintProperty, (double)tint); SetValue(VignetteProperty, (double)vignette);
        SetValue(GrainProperty, (double)grain); SetValue(PixelateProperty, (double)pixelate);
        SetValue(InvertProperty, (double)invert); SetValue(SepiaProperty, (double)sepia);
        SetValue(ScanlineProperty, (double)scanline); SetValue(GammaProperty, (double)gamma);
        SetValue(PhaseProperty, (double)phase);
        SetValue(HueProperty, (double)hue); SetValue(HighlightProperty, (double)highlight);
        var filter = colorFilter ?? ColorValue.White;
        SetValue(FilterRProperty, (double)filter.R); SetValue(FilterGProperty, (double)filter.G); SetValue(FilterBProperty, (double)filter.B);
        SetValue(CurveLutProperty, new ImageBrush(BuildCurveLut(curve)));
        UpdateValues();
    }

    private static BitmapSource BuildCurveLut(ColorCurveConfig? curve)
    {
        const int size = 256;
        var pixels = new byte[size * 4];
        for (var i = 0; i < size; i++)
        {
            var x = i / (float)(size - 1);
            var mapped = curve is null ? new ColorValue(x, x, x, 1f) : curve.Apply(new ColorValue(x, x, x, 1f));
            pixels[i * 4] = (byte)Math.Round(Math.Clamp(mapped.B, 0f, 1f) * 255f);
            pixels[i * 4 + 1] = (byte)Math.Round(Math.Clamp(mapped.G, 0f, 1f) * 255f);
            pixels[i * 4 + 2] = (byte)Math.Round(Math.Clamp(mapped.R, 0f, 1f) * 255f);
            pixels[i * 4 + 3] = 255;
        }
        var bitmap = BitmapSource.Create(size, 1, 96, 96, PixelFormats.Bgra32, null, pixels, size * 4);
        bitmap.Freeze();
        return bitmap;
    }

    private void UpdateValues()
    {
        foreach (var dp in new[] { ExposureProperty, ContrastProperty, SaturationProperty, TemperatureProperty, TintProperty,
                     VignetteProperty, GrainProperty, PixelateProperty, InvertProperty, SepiaProperty, ScanlineProperty, GammaProperty, PhaseProperty, HueProperty, HighlightProperty, FilterRProperty, FilterGProperty, FilterBProperty })
            UpdateShaderValue(dp);
    }
}
