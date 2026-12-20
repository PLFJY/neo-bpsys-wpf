using System.Numerics;

namespace neo_bpsys_wpf.Helix3D;

/// <summary>关键帧的缓动/插值曲线。枚举顺序按曲线类别分组，界面也按组展示。</summary>
public enum KeyframeEasing
{
    /// <summary>线性。</summary>
    Linear,
    PowerIn, PowerOut, PowerInOut, PowerCubicIn, PowerCubicOut, PowerCubicInOut, PowerQuintIn, PowerQuintOut, PowerQuintInOut,
    SineIn, SineOut, SineInOut,
    ExponentialIn, ExponentialOut, ExponentialInOut,
    CircularIn, CircularOut, CircularInOut,
    OvershootIn, OvershootOut, OvershootInOut,
    ElasticIn, ElasticOut, ElasticInOut,
    BounceIn, BounceOut, BounceInOut,
    StepHold, StepStart, StepEnd,
    BezierIn, BezierOut, BezierInOut,
    SmoothStep, SmootherStep,
    Spring, SpringStiff, SpringSoft, CriticallyDamped, UnderDamped, OverDamped
}

/// <summary>关键帧曲线元数据，供界面分组展示。</summary>
public static class KeyframeEasingCatalog
{
    /// <summary>按类别分组的可读名称。</summary>
    public static readonly IReadOnlyList<(string Group, (KeyframeEasing Easing, string Name)[] Items)> Groups =
    [
        ("线性", [(KeyframeEasing.Linear, "线性")]),
        ("幂函数", [(KeyframeEasing.PowerIn, "缓入"), (KeyframeEasing.PowerOut, "缓出"), (KeyframeEasing.PowerInOut, "缓入缓出"),
            (KeyframeEasing.PowerCubicIn, "三次方缓入"), (KeyframeEasing.PowerCubicOut, "三次方缓出"), (KeyframeEasing.PowerCubicInOut, "三次方缓入缓出"),
            (KeyframeEasing.PowerQuintIn, "五次方缓入"), (KeyframeEasing.PowerQuintOut, "五次方缓出"), (KeyframeEasing.PowerQuintInOut, "五次方缓入缓出")]),
        ("三角函数", [(KeyframeEasing.SineIn, "正弦缓入"), (KeyframeEasing.SineOut, "正弦缓出"), (KeyframeEasing.SineInOut, "正弦缓入缓出")]),
        ("指数", [(KeyframeEasing.ExponentialIn, "指数缓入"), (KeyframeEasing.ExponentialOut, "指数缓出"), (KeyframeEasing.ExponentialInOut, "指数缓入缓出")]),
        ("圆形", [(KeyframeEasing.CircularIn, "圆形缓入"), (KeyframeEasing.CircularOut, "圆形缓出"), (KeyframeEasing.CircularInOut, "圆形缓入缓出")]),
        ("过冲", [(KeyframeEasing.OvershootIn, "过冲缓入"), (KeyframeEasing.OvershootOut, "过冲缓出"), (KeyframeEasing.OvershootInOut, "过冲缓入缓出")]),
        ("弹性", [(KeyframeEasing.ElasticIn, "弹性缓入"), (KeyframeEasing.ElasticOut, "弹性缓出"), (KeyframeEasing.ElasticInOut, "弹性缓入缓出")]),
        ("弹跳", [(KeyframeEasing.BounceIn, "弹跳缓入"), (KeyframeEasing.BounceOut, "弹跳缓出"), (KeyframeEasing.BounceInOut, "弹跳缓入缓出")]),
        ("阶梯/保持", [(KeyframeEasing.StepHold, "保持到下一帧"), (KeyframeEasing.StepStart, "起始跳变"), (KeyframeEasing.StepEnd, "末尾跳变")]),
        ("贝塞尔", [(KeyframeEasing.BezierIn, "贝塞尔缓入"), (KeyframeEasing.BezierOut, "贝塞尔缓出"), (KeyframeEasing.BezierInOut, "贝塞尔缓入缓出")]),
        ("平滑阶跃", [(KeyframeEasing.SmoothStep, "平滑阶跃"), (KeyframeEasing.SmootherStep, "更平滑阶跃")]),
        ("弹簧/阻尼", [(KeyframeEasing.Spring, "弹簧"), (KeyframeEasing.SpringStiff, "刚硬弹簧"), (KeyframeEasing.SpringSoft, "柔和弹簧"),
            (KeyframeEasing.CriticallyDamped, "临界阻尼"), (KeyframeEasing.UnderDamped, "欠阻尼"), (KeyframeEasing.OverDamped, "过阻尼")])
    ];

    /// <summary>枚举值对应的中文名称。</summary>
    public static string NameOf(KeyframeEasing easing)
    {
        foreach (var (_, items) in Groups)
            foreach (var item in items)
                if (item.Easing == easing) return item.Name;
        return easing.ToString();
    }
}

/// <summary>一条属性轨道上的单个关键帧。标量、向量、颜色分别取值，按轨道类型使用。</summary>
public sealed class Keyframe
{
    /// <summary>时间（秒）。</summary>
    public float Time { get; set; }
    /// <summary>标量值。</summary>
    public float Value { get; set; }
    /// <summary>向量值。</summary>
    public Vec3Value Vector { get; set; }
    /// <summary>颜色值。</summary>
    public ColorValue Color { get; set; } = ColorValue.White;
    /// <summary>从该关键帧到下一关键帧的插值曲线。</summary>
    public KeyframeEasing Easing { get; set; } = KeyframeEasing.Linear;
    /// <summary>贝塞尔控制点 1。</summary>
    public float BezierX1 { get; set; } = 0.25f;
    /// <summary>贝塞尔控制点 1 纵坐标。</summary>
    public float BezierY1 { get; set; } = 0.1f;
    /// <summary>贝塞尔控制点 2。</summary>
    public float BezierX2 { get; set; } = 0.75f;
    /// <summary>贝塞尔控制点 2 纵坐标。</summary>
    public float BezierY2 { get; set; } = 0.9f;
    /// <summary>弹簧/弹性振幅。</summary>
    public float Amplitude { get; set; } = 1f;
    /// <summary>弹簧/弹性频率。</summary>
    public float Frequency { get; set; } = 3f;
    /// <summary>阻尼比。</summary>
    public float Damping { get; set; } = 0.35f;
    /// <summary>复制关键帧。</summary>
    public Keyframe Clone() => (Keyframe)MemberwiseClone();
}

/// <summary>一个属性的关键帧轨道。</summary>
public sealed class KeyframeTrack
{
    /// <summary>属性名，例如 position、rotation、fov、intensity、bone:Head:rotation。</summary>
    public string Property { get; set; } = "position";
    /// <summary>轨道值类型：scalar、vector、color。</summary>
    public string ValueType { get; set; } = "vector";
    /// <summary>关键帧，按时间排序。</summary>
    public List<Keyframe> Keys { get; set; } = [];
    /// <summary>该轨道的显示名称。</summary>
    public string DisplayName { get; set; } = "";
    /// <summary>获取/创建指定时间的帧。</summary>
    public Keyframe GetOrCreate(float time)
    {
        var key = Keys.FirstOrDefault(k => MathF.Abs(k.Time - time) < 0.001f);
        if (key is not null) return key;
        key = new Keyframe { Time = time };
        Keys.Add(key);
        Keys.Sort((a, b) => a.Time.CompareTo(b.Time));
        return key;
    }
}

/// <summary>一组针对某个对象（相机、光源、模型或动作）的关键帧轨道。</summary>
public sealed class KeyframeClip
{
    /// <summary>ID。</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    /// <summary>名称。</summary>
    public string Name { get; set; } = "关键帧动画";
    /// <summary>目标，格式 camera:ID / light:ID / model:ID / action:ID。</summary>
    public string Target { get; set; } = "";
    /// <summary>是否启用。</summary>
    public bool Enabled { get; set; } = true;
    /// <summary>总时长（秒）。</summary>
    public float Duration { get; set; } = 5f;
    /// <summary>是否循环。</summary>
    public bool Loop { get; set; }
    /// <summary>关键帧结果与底层动作姿势的融合权重（0–1）。1 表示完全使用关键帧，0 表示保留基础姿势。</summary>
    public float BlendWeight { get; set; } = 1f;
    /// <summary>轨道。</summary>
    public List<KeyframeTrack> Tracks { get; set; } = [];
}

/// <summary>关键帧求值器：负责返回任意时刻的标量、向量与颜色。</summary>
public static class KeyframeEvaluator
{
    /// <summary>对轨道在指定时间求值，返回标量。</summary>
    public static float EvaluateScalar(KeyframeTrack track, float time, float fallback)
    {
        var keys = track.Keys.OrderBy(k => k.Time).ToList();
        if (keys.Count == 0) return fallback;
        if (time <= keys[0].Time) return keys[0].Value;
        if (time >= keys[^1].Time) return keys[^1].Value;
        for (var i = 0; i < keys.Count - 1; i++)
        {
            var a = keys[i]; var b = keys[i + 1];
            if (time < a.Time || time > b.Time) continue;
            var span = MathF.Max(0.00001f, b.Time - a.Time);
            var u = EvaluateEasing(a, (time - a.Time) / span);
            return a.Value + (b.Value - a.Value) * u;
        }
        return keys[^1].Value;
    }

    /// <summary>对轨道在指定时间求值，返回向量。</summary>
    public static Vec3Value EvaluateVector(KeyframeTrack track, float time, Vec3Value fallback)
    {
        var keys = track.Keys.OrderBy(k => k.Time).ToList();
        if (keys.Count == 0) return fallback;
        if (time <= keys[0].Time) return keys[0].Vector;
        if (time >= keys[^1].Time) return keys[^1].Vector;
        for (var i = 0; i < keys.Count - 1; i++)
        {
            var a = keys[i]; var b = keys[i + 1];
            if (time < a.Time || time > b.Time) continue;
            var span = MathF.Max(0.00001f, b.Time - a.Time);
            var u = EvaluateEasing(a, (time - a.Time) / span);
            return new Vec3Value(a.Vector.X + (b.Vector.X - a.Vector.X) * u,
                a.Vector.Y + (b.Vector.Y - a.Vector.Y) * u,
                a.Vector.Z + (b.Vector.Z - a.Vector.Z) * u);
        }
        return keys[^1].Vector;
    }

    /// <summary>对轨道在指定时间求值，返回颜色。</summary>
    public static ColorValue EvaluateColor(KeyframeTrack track, float time, ColorValue fallback)
    {
        var keys = track.Keys.OrderBy(k => k.Time).ToList();
        if (keys.Count == 0) return fallback;
        if (time <= keys[0].Time) return keys[0].Color;
        if (time >= keys[^1].Time) return keys[^1].Color;
        for (var i = 0; i < keys.Count - 1; i++)
        {
            var a = keys[i]; var b = keys[i + 1];
            if (time < a.Time || time > b.Time) continue;
            var span = MathF.Max(0.00001f, b.Time - a.Time);
            var u = EvaluateEasing(a, (time - a.Time) / span);
            return new ColorValue(a.Color.R + (b.Color.R - a.Color.R) * u,
                a.Color.G + (b.Color.G - a.Color.G) * u,
                a.Color.B + (b.Color.B - a.Color.B) * u,
                a.Color.A + (b.Color.A - a.Color.A) * u);
        }
        return keys[^1].Color;
    }

    /// <summary>计算关键帧的归一化插值系数（可能因过冲/弹性超出 0..1）。</summary>
    public static float EvaluateEasing(Keyframe key, float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        return key.Easing switch
        {
            KeyframeEasing.Linear => t,
            KeyframeEasing.PowerIn => t * t,
            KeyframeEasing.PowerOut => 1 - (1 - t) * (1 - t),
            KeyframeEasing.PowerInOut => t < .5f ? 2 * t * t : 1 - MathF.Pow(-2 * t + 2, 2) / 2,
            KeyframeEasing.PowerCubicIn => t * t * t,
            KeyframeEasing.PowerCubicOut => 1 - MathF.Pow(1 - t, 3),
            KeyframeEasing.PowerCubicInOut => t < .5f ? 4 * t * t * t : 1 - MathF.Pow(-2 * t + 2, 3) / 2,
            KeyframeEasing.PowerQuintIn => MathF.Pow(t, 5),
            KeyframeEasing.PowerQuintOut => 1 - MathF.Pow(1 - t, 5),
            KeyframeEasing.PowerQuintInOut => t < .5f ? 16 * MathF.Pow(t, 5) : 1 - MathF.Pow(-2 * t + 2, 5) / 2,
            KeyframeEasing.SineIn => 1 - MathF.Cos(t * MathF.PI / 2),
            KeyframeEasing.SineOut => MathF.Sin(t * MathF.PI / 2),
            KeyframeEasing.SineInOut => -(MathF.Cos(MathF.PI * t) - 1) / 2,
            KeyframeEasing.ExponentialIn => t <= 0 ? 0 : MathF.Pow(2, 10 * t - 10),
            KeyframeEasing.ExponentialOut => t >= 1 ? 1 : 1 - MathF.Pow(2, -10 * t),
            KeyframeEasing.ExponentialInOut => t <= 0 ? 0 : t >= 1 ? 1 : t < .5f ? MathF.Pow(2, 20 * t - 10) / 2 : (2 - MathF.Pow(2, -20 * t + 10)) / 2,
            KeyframeEasing.CircularIn => 1 - MathF.Sqrt(MathF.Max(0, 1 - t * t)),
            KeyframeEasing.CircularOut => MathF.Sqrt(MathF.Max(0, 1 - MathF.Pow(t - 1, 2))),
            KeyframeEasing.CircularInOut => t < .5f ? (1 - MathF.Sqrt(1 - MathF.Pow(2 * t, 2))) / 2 : (MathF.Sqrt(1 - MathF.Pow(-2 * t + 2, 2)) + 1) / 2,
            KeyframeEasing.OvershootIn => 1.70158f * t * t * t - 1.70158f * t * t,
            KeyframeEasing.OvershootOut => 1 + 2.70158f * MathF.Pow(t - 1, 3) + 1.70158f * MathF.Pow(t - 1, 2),
            KeyframeEasing.OvershootInOut => t < .5f ? MathF.Pow(2 * t, 2) * (7.189819f * 2 * t - 5.189819f) / 2 : (MathF.Pow(2 * t - 2, 2) * (7.189819f * (2 * t - 2) + 5.189819f) + 2) / 2,
            KeyframeEasing.ElasticIn => t <= 0 ? 0 : t >= 1 ? 1 : -MathF.Pow(2, 10 * t - 10) * MathF.Sin((t * 10 - 10.75f) * (MathF.Tau / 3)),
            KeyframeEasing.ElasticOut => t <= 0 ? 0 : t >= 1 ? 1 : MathF.Pow(2, -10 * t) * MathF.Sin((t * 10 - 0.75f) * (MathF.Tau / 3)) + 1,
            KeyframeEasing.ElasticInOut => t <= 0 ? 0 : t >= 1 ? 1 : t < .5f ? -(MathF.Pow(2, 20 * t - 10) * MathF.Sin((20 * t - 11.125f) * (MathF.Tau / 4.5f))) / 2 : (MathF.Pow(2, -20 * t + 10) * MathF.Sin((20 * t - 11.125f) * (MathF.Tau / 4.5f))) / 2 + 1,
            KeyframeEasing.BounceIn => 1 - BounceOut(1 - t),
            KeyframeEasing.BounceOut => BounceOut(t),
            KeyframeEasing.BounceInOut => t < .5f ? (1 - BounceOut(1 - 2 * t)) / 2 : (1 + BounceOut(2 * t - 1)) / 2,
            KeyframeEasing.StepHold => 0f,
            KeyframeEasing.StepStart => t > 0 ? 1f : 0f,
            KeyframeEasing.StepEnd => t >= 1 ? 1f : 0f,
            KeyframeEasing.BezierIn => Bezier(t, key.BezierX1, key.BezierY1, 0.5f, 0f),
            KeyframeEasing.BezierOut => Bezier(t, 0.5f, 1f, key.BezierX2, key.BezierY2),
            KeyframeEasing.BezierInOut => Bezier(t, key.BezierX1, key.BezierY1, key.BezierX2, key.BezierY2),
            KeyframeEasing.SmoothStep => t * t * (3 - 2 * t),
            KeyframeEasing.SmootherStep => t * t * t * (t * (t * 6 - 15) + 10),
            KeyframeEasing.Spring => (1 - MathF.Exp(-6 * t) * MathF.Cos(t * MathF.PI * 4)) / (1 - MathF.Exp(-6)),
            KeyframeEasing.SpringStiff => (1 - MathF.Exp(-14 * t) * MathF.Cos(t * MathF.PI * 7)) / (1 - MathF.Exp(-14)),
            KeyframeEasing.SpringSoft => (1 - MathF.Exp(-3 * t) * MathF.Cos(t * MathF.PI * 2.5f)) / (1 - MathF.Exp(-3)),
            KeyframeEasing.CriticallyDamped => 1 - (1 + 8 * t) * MathF.Exp(-8 * t),
            KeyframeEasing.UnderDamped => 1 - MathF.Exp(-3 * t) * (MathF.Cos(8 * t) + (3f / 8f) * MathF.Sin(8 * t)),
            KeyframeEasing.OverDamped => 1 - 1.25f * MathF.Exp(-2 * t) + 0.25f * MathF.Exp(-10 * t),
            _ => t
        };
    }

    private static float BounceOut(float t)
    {
        const float n1 = 7.5625f, d1 = 2.75f;
        if (t < 1 / d1) return n1 * t * t;
        if (t < 2 / d1) { t -= 1.5f / d1; return n1 * t * t + 0.75f; }
        if (t < 2.5f / d1) { t -= 2.25f / d1; return n1 * t * t + 0.9375f; }
        t -= 2.625f / d1; return n1 * t * t + 0.984375f;
    }

    private static float Bezier(float x, float x1, float y1, float x2, float y2)
    {
        // 二分求解 x(u) = x，再返回 y(u)。
        float lo = 0, hi = 1, u = x;
        for (var i = 0; i < 24; i++)
        {
            u = (lo + hi) * 0.5f;
            var bx = Cubic(u, 0, x1, x2, 1);
            if (bx < x) lo = u; else hi = u;
        }
        return Cubic(u, 0, y1, y2, 1);
    }

    private static float Cubic(float t, float p0, float p1, float p2, float p3)
    {
        var a = 1 - t;
        return a * a * a * p0 + 3 * a * a * t * p1 + 3 * a * t * t * p2 + t * t * t * p3;
    }
}
