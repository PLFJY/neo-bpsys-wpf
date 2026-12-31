using System.Windows.Media.Media3D;

namespace neo_bpsys_wpf.Core.Models.Scene3D;

/// <summary>
/// 相机时间轴——按时间排序的一组关键帧。
/// </summary>
public class CameraTimeline
{
    /// <summary>关键帧列表（自动按时间排序）。</summary>
    public List<CameraKeyframe> Keyframes { get; } = new();

    /// <summary>循环播放。</summary>
    public bool Loop { get; set; }

    /// <summary>总时长（毫秒）。</summary>
    public int TotalDurationMs => Keyframes.Count == 0 ? 0 : Keyframes[^1].TimeMs;

    /// <summary>添加关键帧（自动排序）。</summary>
    public void AddKeyframe(CameraKeyframe kf)
    {
        Keyframes.Add(kf);
        Keyframes.Sort((a, b) => a.TimeMs.CompareTo(b.TimeMs));
    }

    /// <summary>移除关键帧。</summary>
    public bool RemoveKeyframe(CameraKeyframe kf) => Keyframes.Remove(kf);

    /// <summary>清空所有关键帧。</summary>
    public void Clear() => Keyframes.Clear();

    /// <summary>获取插值后在指定时间点的相机状态。</summary>
    public CameraState Sample(int timeMs) => CameraPathInterpolator.Interpolate(this, timeMs);
}

/// <summary>
/// 插值后的相机状态。
/// </summary>
public struct CameraState
{
    public Point3D Position;
    public Vector3D LookDirection;
    public Vector3D UpDirection;
    public double FieldOfView;
}

/// <summary>
/// 相机路径插值器。
/// 位置用线性插值（Lerp），旋转方向用球面线性插值（Slerp），
/// 缓动由 EasingFactory 在归一化进度上应用。
/// </summary>
public static class CameraPathInterpolator
{
    /// <summary>关键帧未指定 FOV 时使用的默认视场角（度）。</summary>
    public const double DefaultFieldOfView = 60.0;

    /// <summary>
    /// 在时间轴上对给定时间点采样。
    /// </summary>
    public static CameraState Interpolate(CameraTimeline timeline, int timeMs)
    {
        var frames = timeline.Keyframes;

        if (frames.Count == 0)
            return new CameraState { Position = new Point3D(0, 5, -10), LookDirection = new Vector3D(0, -0.3, 1), UpDirection = new Vector3D(0, 1, 0), FieldOfView = DefaultFieldOfView };

        if (frames.Count == 1)
            return FrameToState(frames[0], ResolveFov(frames, 0));

        // 超出最后一帧 → 返回最后一帧
        if (timeMs >= frames[^1].TimeMs)
            return FrameToState(frames[^1], ResolveFov(frames, frames.Count - 1));

        // 早于第一帧 → 返回第一帧
        if (timeMs <= frames[0].TimeMs)
            return FrameToState(frames[0], ResolveFov(frames, 0));

        // 找到前后相邻帧
        for (int i = 0; i < frames.Count - 1; i++)
        {
            var a = frames[i];
            var b = frames[i + 1];
            if (timeMs >= a.TimeMs && timeMs <= b.TimeMs)
            {
                var segmentDuration = b.TimeMs - a.TimeMs;
                var rawProgress = segmentDuration == 0 ? 0 : (double)(timeMs - a.TimeMs) / segmentDuration;
                var easedProgress = EasingFactory.Apply(a.Easing, rawProgress);

                // 位置 Lerp
                var pos = LerpPoint(a.Position, b.Position, easedProgress);

                // 方向 Slerp（旋转在球面上插值，比 Lerp 更自然）
                var look = SlerpVector(Normalize(a.LookDirection), Normalize(b.LookDirection), easedProgress);
                var up = SlerpVector(Normalize(a.UpDirection), Normalize(b.UpDirection), easedProgress);
                var fov = InterpolateFov(ResolveFov(frames, i), ResolveFov(frames, i + 1), easedProgress);

                return new CameraState { Position = pos, LookDirection = look, UpDirection = up, FieldOfView = fov };
            }
        }

        return FrameToState(frames[^1], ResolveFov(frames, frames.Count - 1));
    }

    private static CameraState FrameToState(CameraKeyframe kf, double fieldOfView) => new()
    {
        Position = kf.Position,
        LookDirection = Normalize(kf.LookDirection),
        UpDirection = Normalize(kf.UpDirection),
        FieldOfView = fieldOfView
    };

    private static Vector3D Normalize(Vector3D v)
    {
        if (v.LengthSquared < 1e-8) return new Vector3D(0, 1, 0);
        v.Normalize();
        return v;
    }

    private static Point3D LerpPoint(Point3D a, Point3D b, double t) =>
        new(a.X + (b.X - a.X) * t,
            a.Y + (b.Y - a.Y) * t,
            a.Z + (b.Z - a.Z) * t);

    private static Vector3D SlerpVector(Vector3D a, Vector3D b, double t)
    {
        // 球面线性插值（简化版，方向向量）
        var dot = Vector3D.DotProduct(a, b);
        dot = Math.Clamp(dot, -1, 1);

        if (dot > 0.9995)
        {
            // 几乎同向，退化为 Lerp
            return Normalize(new Vector3D(
                a.X + (b.X - a.X) * t,
                a.Y + (b.Y - a.Y) * t,
                a.Z + (b.Z - a.Z) * t));
        }

        if (dot < -0.9995)
        {
            // 反向向量的相对方向为零，选择稳定垂直轴避免中途跳到默认 Up。
            var helper = Math.Abs(a.X) < 0.9 ? new Vector3D(1, 0, 0) : new Vector3D(0, 1, 0);
            var perpendicular = Normalize(Vector3D.CrossProduct(a, helper));
            var oppositeTheta = Math.PI * t;
            return Normalize(a * Math.Cos(oppositeTheta) + perpendicular * Math.Sin(oppositeTheta));
        }

        var theta = Math.Acos(dot) * t;
        var relative = Normalize(b - a * dot);
        return Normalize(a * Math.Cos(theta) + relative * Math.Sin(theta));
    }

    private static double ResolveFov(IReadOnlyList<CameraKeyframe> frames, int index)
    {
        if (frames[index].FieldOfView is { } current) return current;

        for (var i = index - 1; i >= 0; i--)
            if (frames[i].FieldOfView is { } previous) return previous;

        for (var i = index + 1; i < frames.Count; i++)
            if (frames[i].FieldOfView is { } next) return next;

        return DefaultFieldOfView;
    }

    /// <summary>在已解析继承值的两端 FOV 之间线性插值。</summary>
    private static double InterpolateFov(double a, double b, double t) => a + (b - a) * t;
}
