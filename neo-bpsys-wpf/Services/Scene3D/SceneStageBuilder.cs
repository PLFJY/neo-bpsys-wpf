using System;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using neo_bpsys_wpf.Core.Models.Scene3D;

namespace neo_bpsys_wpf.Services.Scene3D;

/// <summary>
/// 场景舞台构建器。
/// 统一管理 3D 场景的灯光与材质，供「3D 场景」工作台与输出窗口复用，
/// 保证两处画面风格一致（无贴图资源时也能有体积感与层次）。
/// </summary>
public static class SceneStageBuilder
{
    /// <summary>
    /// 按天空贴图路径创建铺满视口的图片画笔；路径为空或文件缺失时返回 <see langword="null"/>。
    /// 天空作为视口下层的 2D 背景渲染，Viewport3D 自身背景保持透明，
    /// 无需在 3D 中逐帧计算，是开销最小的天空方案。
    /// </summary>
    /// <param name="imagePath">天空贴图完整路径。</param>
    /// <returns>已冻结的图片画笔；无法加载时返回 <see langword="null"/>。</returns>
    public static ImageBrush? CreateSkyBrush(string? imagePath)
    {
        if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath)) return null;

        try
        {
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.UriSource = new Uri(imagePath, UriKind.Absolute);
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
            bitmap.EndInit();
            bitmap.Freeze();

            var brush = new ImageBrush(bitmap) { Stretch = Stretch.UniformToFill };
            brush.Freeze();
            return brush;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// 构建一套舞台灯光：环境光 + 主光 + 补光 + 轮廓光 + 舞台点光。
    /// WPF 的 3D 光照按顶点计算，多灯位叠加可以显著改善大面片发灰的问题。
    /// </summary>
    /// <param name="settings">可选的灯光强度设置；为 <see langword="null"/> 时使用默认亮度。</param>
    public static Model3DGroup CreateLighting(Scene3DLightingSettings? settings = null)
    {
        var group = new Model3DGroup();
        var warmth = Math.Clamp(settings?.Warmth ?? 0, -1, 1);

        // 环境光：压得很低，避免整场发灰
        group.Children.Add(new AmbientLight(
            Scale(Color.FromRgb(0x12, 0x16, 0x1A), settings?.Ambient ?? 1)));

        // 主光：左上前方射入的暖白光，决定主要明暗关系
        group.Children.Add(new DirectionalLight(
            Scale(Warm(Color.FromRgb(0xB4, 0xA6, 0x92), warmth), settings?.Key ?? 1),
            new Vector3D(0.55, -0.72, 0.62)));

        // 补光：右前方的冷蓝光，压低阴影的死黑区域
        group.Children.Add(new DirectionalLight(
            Scale(Warm(Color.FromRgb(0x1C, 0x28, 0x36), -warmth), settings?.Fill ?? 1),
            new Vector3D(-0.65, -0.18, 0.55)));

        // 轮廓光：从场景后方打回来，勾出建筑边缘
        group.Children.Add(new DirectionalLight(
            Scale(Color.FromRgb(0x24, 0x33, 0x48), settings?.Rim ?? 1),
            new Vector3D(-0.15, 0.32, -0.92)));

        // 舞台点光：场景中心偏后的暖色聚光，营造演出氛围
        group.Children.Add(new PointLight(
            Scale(Warm(Color.FromRgb(0x3E, 0x28, 0x18), warmth), settings?.Spot ?? 1),
            new Point3D(0, 9, -6))
        {
            Range = 30
        });

        return group;
    }

    /// <summary>按倍率缩放颜色亮度。</summary>
    private static Color Scale(Color color, double factor) => Color.FromRgb(
        (byte)Math.Clamp(color.R * factor, 0, 255),
        (byte)Math.Clamp(color.G * factor, 0, 255),
        (byte)Math.Clamp(color.B * factor, 0, 255));

    /// <summary>按色温偏移调整颜色：正值偏暖，负值偏冷。</summary>
    private static Color Warm(Color color, double warmth)
    {
        if (Math.Abs(warmth) < 1e-3) return color;
        var r = color.R * (1 + 0.18 * warmth);
        var g = color.G * (1 + 0.04 * warmth);
        var b = color.B * (1 - 0.18 * warmth);
        return Color.FromRgb(
            (byte)Math.Clamp(r, 0, 255),
            (byte)Math.Clamp(g, 0, 255),
            (byte)Math.Clamp(b, 0, 255));
    }


    /// <summary>优先使用模型灯光；没有有效模型灯时回退默认舞台灯（可叠加灯光设置）。</summary>
    public static Model3DGroup CreateLighting(
        IReadOnlyList<Light>? modelLights, Scene3DLightingSettings? settings = null)
    {
        if (modelLights is not { Count: > 0 }) return CreateLighting(settings);
        var group = new Model3DGroup();
        foreach (var light in modelLights) group.Children.Add(light);
        return group;
    }

    /// <summary>场景模型正面材质：垂直渐变 + 高光，模拟石材/涂装的明暗过渡。</summary>
    public static Material CreateSceneMaterial()
    {
        var gradient = new LinearGradientBrush
        {
            StartPoint = new Point(0.5, 1),
            EndPoint = new Point(0.5, 0),
            MappingMode = BrushMappingMode.RelativeToBoundingBox
        };
        gradient.GradientStops.Add(new GradientStop(Color.FromRgb(0x26, 0x2A, 0x2E), 0.0));
        gradient.GradientStops.Add(new GradientStop(Color.FromRgb(0x4C, 0x52, 0x57), 0.4));
        gradient.GradientStops.Add(new GradientStop(Color.FromRgb(0x70, 0x76, 0x7C), 0.8));
        gradient.GradientStops.Add(new GradientStop(Color.FromRgb(0x82, 0x89, 0x90), 1.0));
        gradient.Freeze();

        var group = new MaterialGroup();
        group.Children.Add(new DiffuseMaterial(gradient));
        group.Children.Add(new SpecularMaterial(new SolidColorBrush(Color.FromRgb(0x1E, 0x20, 0x23)), 24));
        group.Freeze();
        return group;
    }

    /// <summary>场景模型背面材质（避免穿模时出现纯黑）。</summary>
    public static Material CreateSceneBackMaterial()
    {
        var gradient = new LinearGradientBrush
        {
            StartPoint = new Point(0.5, 1),
            EndPoint = new Point(0.5, 0),
            MappingMode = BrushMappingMode.RelativeToBoundingBox
        };
        gradient.GradientStops.Add(new GradientStop(Color.FromRgb(0x19, 0x1C, 0x1F), 0.0));
        gradient.GradientStops.Add(new GradientStop(Color.FromRgb(0x2E, 0x32, 0x36), 1.0));
        gradient.Freeze();

        var group = new MaterialGroup();
        group.Children.Add(new DiffuseMaterial(gradient));
        group.Freeze();
        return group;
    }

    /// <summary>角色/道具材质：带纵向渐变的暖橙色 + 高光。</summary>
    public static Material CreateCharacterMaterial(Color top, Color bottom)
    {
        var gradient = new LinearGradientBrush
        {
            StartPoint = new Point(0.5, 1),
            EndPoint = new Point(0.5, 0),
            MappingMode = BrushMappingMode.RelativeToBoundingBox
        };
        gradient.GradientStops.Add(new GradientStop(bottom, 0.0));
        gradient.GradientStops.Add(new GradientStop(top, 1.0));
        gradient.Freeze();

        var group = new MaterialGroup();
        group.Children.Add(new DiffuseMaterial(gradient));
        group.Children.Add(new SpecularMaterial(new SolidColorBrush(Color.FromRgb(0x60, 0x40, 0x28)), 24));
        group.Freeze();
        return group;
    }

    /// <summary>
    /// 地面材质：中心亮、四周暗的径向渐变，模拟演播厅顶光在地面的光斑。
    /// </summary>
    public static Material CreateFloorMaterial()
    {
        var brush = new RadialGradientBrush
        {
            Center = new Point(0.5, 0.5),
            GradientOrigin = new Point(0.5, 0.5),
            RadiusX = 0.62,
            RadiusY = 0.62
        };
        brush.GradientStops.Add(new GradientStop(Color.FromRgb(0x3A, 0x42, 0x3D), 0.0));
        brush.GradientStops.Add(new GradientStop(Color.FromRgb(0x1A, 0x1F, 0x1E), 0.55));
        brush.GradientStops.Add(new GradientStop(Color.FromRgb(0x0C, 0x0E, 0x0E), 1.0));
        brush.Freeze();

        var group = new MaterialGroup();
        group.Children.Add(new DiffuseMaterial(brush));
        group.Freeze();
        return group;
    }

    /// <summary>用已加载的网格构建默认材质场景 GeometryModel3D。</summary>
    public static GeometryModel3D CreateSceneModel(MeshGeometry3D mesh) => new()
    {
        Geometry = mesh,
        Material = CreateSceneMaterial(),
        BackMaterial = CreateSceneBackMaterial()
    };

    /// <summary>用场景快照部件构建模型，保留原材质、背面材质及节点世界变换。</summary>
    public static GeometryModel3D CreateSceneModel(Scene3DPart part) => new()
    {
        Geometry = part.Geometry,
        Material = part.Material ?? CreateSceneMaterial(),
        BackMaterial = part.Material ?? CreateSceneBackMaterial(),
        Transform = part.Transform
    };

    /// <summary>构建带灯光的完整场景 Model3DGroup（灯光在最前，保证先参与计算）。</summary>
    public static Model3DGroup CreateSceneGroup(MeshGeometry3D? mesh)
    {
        var group = CreateLighting();
        if (mesh != null) group.Children.Add(CreateSceneModel(mesh));
        return group;
    }
}
