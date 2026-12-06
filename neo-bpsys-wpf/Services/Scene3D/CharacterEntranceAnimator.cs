using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using System.Windows.Threading;

namespace neo_bpsys_wpf.Services.Scene3D;

/// <summary>
/// 角色入场动画：倒放"火烧纸"。算法移植自 GitHub ritamx287/Paper-Burn-Shader（Three.js GLSL），
/// 把像素着色器逐像素计算搬到 CPU 位图合成：
/// 燃烧前线 = UV.y + 双层值噪声（有机波浪），像素按 mask 分为
/// 透明（未出现）→ 发光火星带（橙黄闪烁）→ 碳化黑边 → 原始贴图。
/// 部件不移动；alpha 硬边（0/255），发光直接烘进 RGB，无半透明叠影。
/// </summary>
public static class CharacterEntranceAnimator
{
    private const int MaskSize = 256;
    private const double DurationMs = 2000;
    private const double EdgeWidth = 0.08;
    private const double EmberWidth = 0.025;

    private sealed class PartState
    {
        public required GeometryModel3D Model { get; init; }
        public required Material Original { get; init; }
        public required Material? OriginalBack { get; init; }
        public required WriteableBitmap Bitmap { get; init; }
        public required byte[] BasePixels { get; init; }
        public required byte[] FramePixels { get; init; }
    }

    /// <summary>对角色可视组播放烧纸入场动画，结束后恢复各部件原始材质。</summary>
    public static void Start(Model3DGroup group, Action? onCompleted = null)
    {
        var geometries = new List<GeometryModel3D>();
        Collect(group, geometries);
        if (geometries.Count == 0)
        {
            onCompleted?.Invoke();
            return;
        }

        var random = new Random();

        // 燃烧前线：UV.y + snoise(uv*4)*0.15 + snoise(uv*8)*0.05（与原 shader 一致，值噪声替代 simplex）。
        var low = CreateNoiseLayer(4, random);
        var high = CreateNoiseLayer(8, random);
        var burnValue = new double[MaskSize * MaskSize];
        for (var y = 0; y < MaskSize; y++)
        for (var x = 0; x < MaskSize; x++)
        {
            var i = y * MaskSize + x;
            burnValue[i] = (double)y / MaskSize + low[i] * 0.15 + high[i] * 0.05;
        }

        var rect = new Int32Rect(0, 0, MaskSize, MaskSize);
        var parts = new List<PartState>(geometries.Count);
        foreach (var geometry in geometries)
        {
            var bitmap = new WriteableBitmap(MaskSize, MaskSize, 96, 96, PixelFormats.Bgra32, null);
            var basePixels = CreateBasePixels(FindDiffuseBrush(geometry.Material));

            parts.Add(new PartState
            {
                Model = geometry,
                Original = geometry.Material,
                OriginalBack = geometry.BackMaterial,
                Bitmap = bitmap,
                BasePixels = basePixels,
                FramePixels = new byte[basePixels.Length]
            });
            // 正背面必须同时隐藏，否则透明正面会露出保留原贴图的背面，形成残缺模型首帧。
            // 发光已烘进位图 RGB，仅需替换漫反射材质，无需额外发光材质。
            var animatedMaterial = new DiffuseMaterial(CreateTileBrush(bitmap));
            geometry.Material = animatedMaterial;
            geometry.BackMaterial = animatedMaterial;
        }

        var timer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(16)
        };
        var elapsed = TimeSpan.Zero;

        void Restore()
        {
            timer.Stop();
            foreach (var part in parts)
            {
                part.Model.Material = part.Original;
                part.Model.BackMaterial = part.OriginalBack;
            }
            onCompleted?.Invoke();
        }

        void Apply(double t)
        {
            // 阈值推进：t=0 时全部 mask<0（角色不存在）；t=1 时全部越过碳化带（完整）。
            var threshold = t * 1.6 - 0.3;
            var seconds = elapsed.TotalSeconds;

            foreach (var part in parts)
            {
                Array.Copy(part.BasePixels, part.FramePixels, part.BasePixels.Length);
                var frame = part.FramePixels;
                var basePx = part.BasePixels;

                for (var i = 0; i < burnValue.Length; i++)
                {
                    var mask = threshold - burnValue[i];
                    var index = i * 4;
                    if (mask < 0)
                    {
                        frame[index + 3] = 0; // 尚未烧到：透明
                        continue;
                    }

                    if (mask >= EdgeWidth)
                        continue; // 已完全成型：保留原贴图

                    // 碳化色：焦黑 → 原色（与原 shader 的 charFactor 一致）。
                    var charFactor = SmoothStep(mask / EdgeWidth);
                    double cr = 13 * (1 - charFactor) + basePx[index + 2] * charFactor;
                    double cg = 5 * (1 - charFactor) + basePx[index + 1] * charFactor;
                    double cb = basePx[index] * charFactor;

                    if (mask < EmberWidth)
                    {
                        // 发光火星带：超亮橙 × 闪烁，向碳化色过渡。
                        var flicker = 0.85 + 0.3 * Math.Sin(seconds * 25 + burnValue[i] * 40);
                        var emberFactor = SmoothStep(mask / EmberWidth);
                        var er = 255 * flicker;
                        var eg = 110 * flicker;
                        var eb = 10 * flicker;
                        cr = er * (1 - emberFactor) + cr * emberFactor;
                        cg = eg * (1 - emberFactor) + cg * emberFactor;
                        cb = eb * (1 - emberFactor) + cb * emberFactor;
                    }

                    frame[index] = ClampByte(cb);
                    frame[index + 1] = ClampByte(cg);
                    frame[index + 2] = ClampByte(cr);
                    frame[index + 3] = 255; // 硬边：烧到的像素不透明，无半透明叠影
                }

                part.Bitmap.WritePixels(rect, frame, MaskSize * 4, 0);
            }
        }

        timer.Tick += (_, _) =>
        {
            elapsed += timer.Interval;
            var t = elapsed.TotalMilliseconds / DurationMs;
            if (t >= 1.0)
            {
                Restore();
                return;
            }

            Apply(t);
        };

        Apply(0);
        timer.Start();
    }

    private static double SmoothStep(double x)
    {
        x = Math.Clamp(x, 0, 1);
        return x * x * (3 - 2 * x);
    }

    private static byte ClampByte(double value) => (byte)Math.Clamp(value, 0, 255);

    /// <summary>双线性 + smoothstep 插值的值噪声层，对应原 shader 的 snoise(uv*scale)。</summary>
    private static float[] CreateNoiseLayer(int gridSize, Random random)
    {
        var grid = new float[(gridSize + 1) * (gridSize + 1)];
        for (var i = 0; i < grid.Length; i++) grid[i] = (float)(random.NextDouble() * 2 - 1);

        var result = new float[MaskSize * MaskSize];
        for (var y = 0; y < MaskSize; y++)
        for (var x = 0; x < MaskSize; x++)
        {
            double gx = (double)x / MaskSize * gridSize;
            double gy = (double)y / MaskSize * gridSize;
            int x0 = (int)gx, y0 = (int)gy;
            double fx = SmoothStep(gx - x0), fy = SmoothStep(gy - y0);
            int x1 = Math.Min(x0 + 1, gridSize), y1 = Math.Min(y0 + 1, gridSize);

            var v00 = grid[y0 * (gridSize + 1) + x0];
            var v10 = grid[y0 * (gridSize + 1) + x1];
            var v01 = grid[y1 * (gridSize + 1) + x0];
            var v11 = grid[y1 * (gridSize + 1) + x1];
            var top = v00 + (v10 - v00) * fx;
            var bottom = v01 + (v11 - v01) * fx;
            result[y * MaskSize + x] = (float)(top + (bottom - top) * fy);
        }

        return result;
    }

    private static ImageBrush CreateTileBrush(ImageSource source) => new(source)
    {
        TileMode = TileMode.Tile,
        ViewportUnits = BrushMappingMode.Absolute,
        Viewport = new Rect(0, 0, 1, 1)
    };

    /// <summary>把原贴图/原色烘成 256×256 BGRA 基底，动画期间仅边缘带改写 RGB。</summary>
    private static byte[] CreateBasePixels(Brush? brush)
    {
        var pixels = new byte[MaskSize * MaskSize * 4];
        if (brush is ImageBrush { ImageSource: BitmapSource source } && source.PixelWidth > 0 && source.PixelHeight > 0)
        {
            var scaled = new TransformedBitmap(source, new ScaleTransform(
                (double)MaskSize / source.PixelWidth,
                (double)MaskSize / source.PixelHeight));
            var converted = new FormatConvertedBitmap(scaled, PixelFormats.Bgra32, null, 0);
            converted.CopyPixels(pixels, MaskSize * 4, 0);
            return pixels;
        }

        var color = brush is SolidColorBrush solid ? solid.Color : Colors.White;
        for (var i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = color.B;
            pixels[i + 1] = color.G;
            pixels[i + 2] = color.R;
            pixels[i + 3] = 255;
        }

        return pixels;
    }

    private static Brush? FindDiffuseBrush(Material material)
    {
        if (material is DiffuseMaterial diffuse) return diffuse.Brush;
        if (material is MaterialGroup group)
        {
            foreach (var child in group.Children)
                if (child is DiffuseMaterial childDiffuse)
                    return childDiffuse.Brush;
        }

        return null;
    }

    private static void Collect(Model3DGroup group, List<GeometryModel3D> output)
    {
        foreach (var child in group.Children)
        {
            switch (child)
            {
                case GeometryModel3D geometry:
                    output.Add(geometry);
                    break;
                case Model3DGroup nested:
                    Collect(nested, output);
                    break;
            }
        }
    }
}
