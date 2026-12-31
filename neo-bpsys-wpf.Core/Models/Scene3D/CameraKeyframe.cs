using System.Windows.Media.Animation;
using System.Windows.Media.Media3D;

namespace neo_bpsys_wpf.Core.Models.Scene3D;

/// <summary>
/// 缓动函数类型（对应 WPF IEasingFunction）。
/// </summary>
public enum EasingType
{
    Linear,
    SineIn, SineOut, SineInOut,
    CubicIn, CubicOut, CubicInOut,
    BackIn, BackOut, BackInOut,
    QuadraticIn, QuadraticOut, QuadraticInOut,
    QuinticIn, QuinticOut, QuinticInOut
}

/// <summary>
/// 单个相机关键帧。
/// 定义相机在某个时间点的位置、看向方向和 up 方向。
/// </summary>
public class CameraKeyframe
{
    /// <summary>时间点（毫秒，从 0 开始）。</summary>
    public int TimeMs { get; set; }

    /// <summary>相机位置（世界坐标）。</summary>
    public Point3D Position { get; set; } = new(0, 5, -10);

    /// <summary>看向方向（向量，会自动归一化）。</summary>
    public Vector3D LookDirection { get; set; } = new Vector3D(0, -0.3, 1);

    /// <summary>上方向。</summary>
    public Vector3D UpDirection { get; set; } = new Vector3D(0, 1, 0);

    /// <summary>该帧到下一帧的缓动类型。</summary>
    public EasingType Easing { get; set; } = EasingType.Linear;

    /// <summary>
    /// 视场角（度，可选）。<c>null</c> 表示该帧不覆盖 FOV，沿用上一帧或默认值；
    /// 非 null 时相邻帧之间会做线性插值，实现「放大 / 缩小」运镜。
    /// </summary>
    public double? FieldOfView { get; set; }

    /// <summary>字段标签（用于 UI 显示）。</summary>
    public string Label { get; set; } = "";

    /// <summary>克隆当前关键帧。</summary>
    public CameraKeyframe Clone() => new()
    {
        TimeMs = TimeMs,
        Position = Position,
        LookDirection = LookDirection,
        UpDirection = UpDirection,
        Easing = Easing,
        FieldOfView = FieldOfView,
        Label = Label
    };
}

/// <summary>
/// 缓动函数工厂——根据 EasingType 返回 WPF IEasingFunction。
/// 统一入口，避免各模块各自创建缓动函数。
/// </summary>
public static class EasingFactory
{
    /// <summary>
    /// 构造一个指定类型和 EaseInOut 模式的缓动函数。
    /// </summary>
    public static IEasingFunction Create(EasingType type)
    {
        return type switch
        {
            EasingType.Linear => null, // WPF 默认线性
            EasingType.SineIn => new SineEase { EasingMode = EasingMode.EaseIn },
            EasingType.SineOut => new SineEase { EasingMode = EasingMode.EaseOut },
            EasingType.SineInOut => new SineEase { EasingMode = EasingMode.EaseInOut },
            EasingType.CubicIn => new CubicEase { EasingMode = EasingMode.EaseIn },
            EasingType.CubicOut => new CubicEase { EasingMode = EasingMode.EaseOut },
            EasingType.CubicInOut => new CubicEase { EasingMode = EasingMode.EaseInOut },
            EasingType.BackIn => new BackEase { EasingMode = EasingMode.EaseIn },
            EasingType.BackOut => new BackEase { EasingMode = EasingMode.EaseOut },
            EasingType.BackInOut => new BackEase { EasingMode = EasingMode.EaseInOut },
            EasingType.QuadraticIn => new QuadraticEase { EasingMode = EasingMode.EaseIn },
            EasingType.QuadraticOut => new QuadraticEase { EasingMode = EasingMode.EaseOut },
            EasingType.QuadraticInOut => new QuadraticEase { EasingMode = EasingMode.EaseInOut },
            EasingType.QuinticIn => new QuinticEase { EasingMode = EasingMode.EaseIn },
            EasingType.QuinticOut => new QuinticEase { EasingMode = EasingMode.EaseOut },
            EasingType.QuinticInOut => new QuinticEase { EasingMode = EasingMode.EaseInOut },
            _ => null // 默认线性
        };
    }

    /// <summary>
    /// 用缓动函数对归一化进度 (0-1) 做变换。
    /// </summary>
    public static double Apply(EasingType type, double normalizedProgress)
    {
        if (normalizedProgress <= 0) return 0;
        if (normalizedProgress >= 1) return 1;
        var fn = Create(type);
        return fn?.Ease(normalizedProgress) ?? normalizedProgress;
    }
}
