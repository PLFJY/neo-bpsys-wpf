using System.IO;
using System.Windows.Media.Media3D;
using neo_bpsys_wpf.Core.Enums;
using neo_bpsys_wpf.Core.Models.Scene3D;

namespace neo_bpsys_wpf.Services.Scene3D;

// ============ 持久化 DTO（Point3D/Vector3D 不可直接可靠反序列化，用扁平 DTO） ============

internal sealed class TimelineDto
{
    /// <summary>是否循环。</summary>
    public bool Loop { get; set; }

    /// <summary>关键帧列表。</summary>
    public List<KeyframeDto> Keyframes { get; set; } = new();

    /// <summary>从运行时时间轴构造 DTO。</summary>
    public static TimelineDto FromTimeline(CameraTimeline t) => new()
    {
        Loop = t.Loop,
        Keyframes = t.Keyframes.Select(k => new KeyframeDto
        {
            TimeMs = k.TimeMs,
            Label = k.Label,
            Easing = k.Easing.ToString(),
            Fov = k.FieldOfView,
            Pos = new Vec3Dto(k.Position.X, k.Position.Y, k.Position.Z),
            Look = new Vec3Dto(k.LookDirection.X, k.LookDirection.Y, k.LookDirection.Z),
            Up = new Vec3Dto(k.UpDirection.X, k.UpDirection.Y, k.UpDirection.Z)
        }).ToList()
    };

    /// <summary>还原为运行时时间轴。</summary>
    public CameraTimeline ToTimeline()
    {
        var t = new CameraTimeline { Loop = Loop };
        foreach (var k in Keyframes)
        {
            t.AddKeyframe(new CameraKeyframe
            {
                TimeMs = k.TimeMs,
                Label = k.Label ?? string.Empty,
                Easing = Enum.TryParse<EasingType>(k.Easing, out var e) ? e : EasingType.Linear,
                FieldOfView = k.Fov,
                Position = k.Pos.ToPoint3D(),
                LookDirection = k.Look.ToVector3D(),
                UpDirection = k.Up.ToVector3D()
            });
        }
        return t;
    }
}

internal sealed class KeyframeDto
{
    /// <summary>时间（毫秒）。</summary>
    public int TimeMs { get; set; }
    /// <summary>标签。</summary>
    public string Label { get; set; } = string.Empty;
    /// <summary>缓动类型名。</summary>
    public string Easing { get; set; } = "Linear";
    /// <summary>视场角（可选）。</summary>
    public double? Fov { get; set; }
    /// <summary>位置。</summary>
    public Vec3Dto Pos { get; set; } = new();
    /// <summary>朝向。</summary>
    public Vec3Dto Look { get; set; } = new();
    /// <summary>上方向。</summary>
    public Vec3Dto Up { get; set; } = new();
}

// ============ 镜头持久化 DTO ============

internal sealed class ShotsFileDto
{
    /// <summary>显式事件导演方案；缺省保留旧触发流程。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DirectorPlan? DirectorPlan { get; set; }
    /// <summary>镜头列表。</summary>
    public List<ShotDto> Shots { get; set; } = new();

    /// <summary>显式配置的场景初始摄像机；缺省保持原有初始机位语义。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public SceneInitialCameraDto? InitialCamera { get; set; }

    /// <summary>从运行时镜头列表及可选初始机位建立 DTO。</summary>
    /// <param name="shots">镜头定义。</param>
    /// <param name="initial">显式初始机位。</param>
    /// <returns>可持久化的摄像机配置。</returns>
    public static ShotsFileDto From(IEnumerable<CameraShot> shots, CameraState? initial = null) => new()
    {
        Shots = shots.Select(ShotDto.From).ToList(),
        InitialCamera = initial is { } state ? SceneInitialCameraDto.From(state) : null
    };
}

internal sealed class ShotDto
{
    /// <summary>标识。</summary>
    public string Id { get; set; } = string.Empty;
    /// <summary>名称。</summary>
    public string Name { get; set; } = string.Empty;
    /// <summary>触发动作名（对局引导到达该动作时自动播放；None 表示不触发）。</summary>
    public GameAction TriggerAction { get; set; } = GameAction.None;
    /// <summary>位置。</summary>
    public Vec3Dto Pos { get; set; } = new();
    /// <summary>朝向。</summary>
    public Vec3Dto Look { get; set; } = new(0, 0, 1);
    /// <summary>上方向。</summary>
    public Vec3Dto Up { get; set; } = new(0, 1, 0);
    /// <summary>视场角。</summary>
    public double Fov { get; set; } = 60;
    /// <summary>直接播放的显式默认行为；缺省保持旧语义。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public CameraShotPlayback? Playback { get; set; }
    /// <summary>显式目标，缺省保留旧镜头语义。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public CameraShotTarget? Target { get; set; }
    /// <summary>显式坐标目标。</summary>
    public Vec3Dto TargetPoint { get; set; } = new();
    /// <summary>是否持续跟踪。</summary>
    public bool TrackTarget { get; set; }
    /// <summary>显式镜头景深覆盖；缺省时继承场景设置。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public CameraShotDofMode? DofMode { get; set; }
    /// <summary>运镜类型名。</summary>
    public string Motion { get; set; } = nameof(CameraShotMotion.None);
    /// <summary>时长（毫秒）。</summary>
    public int DurationMs { get; set; } = 6000;
    /// <summary>是否循环。</summary>
    public bool Loop { get; set; } = true;
    /// <summary>幅度。</summary>
    public double Amplitude { get; set; } = 1.0;
    /// <summary>缓动类型名。</summary>
    public string Easing { get; set; } = nameof(EasingType.CubicInOut);

    /// <summary>叠加的运镜效果。</summary>
    public List<ShotEffectDto> Effects { get; set; } = [];

    /// <summary>是否启用关键帧动画。</summary>
    public bool UseKeyframes { get; set; }

    /// <summary>关键帧路径独立的循环开关。</summary>
    public bool KeyframeLoop { get; set; }
    /// <summary>关键帧使用完整姿态球面插值。</summary>
    public bool KeyframeSphericalRotation { get; set; }

    /// <summary>关键帧列表。</summary>
    public List<ShotKeyframeDto> Keyframes { get; set; } = [];

    /// <summary>由运行时镜头建立 DTO。</summary>
    public static ShotDto From(CameraShot shot) => new()
    {
        Id = shot.Id,
        Playback = shot.Playback?.Clone(), Target = shot.Target, TrackTarget = shot.TrackTarget, TargetPoint = new(shot.TargetPoint.X, shot.TargetPoint.Y, shot.TargetPoint.Z), DofMode = shot.DofMode,
        Name = shot.Name,
        TriggerAction = shot.TriggerAction,
        Pos = new Vec3Dto(shot.Position.X, shot.Position.Y, shot.Position.Z),
        Look = new Vec3Dto(shot.LookDirection.X, shot.LookDirection.Y, shot.LookDirection.Z),
        Up = new Vec3Dto(shot.UpDirection.X, shot.UpDirection.Y, shot.UpDirection.Z),
        Fov = shot.FieldOfView,
        Effects = shot.Effects.Select(ShotEffectDto.From).ToList(),
        UseKeyframes = shot.UseKeyframes,
        KeyframeLoop = shot.KeyframeLoop,
        KeyframeSphericalRotation = shot.KeyframeSphericalRotation,
        Keyframes = shot.Keyframes.Select(ShotKeyframeDto.From).ToList(),
        Motion = shot.Motion.ToString(),
        DurationMs = shot.DurationMs,
        Loop = shot.Loop,
        Amplitude = shot.Amplitude,
        Easing = shot.Easing.ToString()
    };

    /// <summary>还原为运行时镜头。</summary>
    public CameraShot ToShot()
    {
        Scene3DCameraService.ValidateShotPlayback(Playback);
        if (DofMode.HasValue && !Enum.IsDefined(DofMode.Value)) throw new InvalidDataException("Invalid camera depth-of-field mode.");
        if (Target.HasValue && (!Enum.IsDefined(Target.Value) || TargetPoint == null ||
            !double.IsFinite(TargetPoint.X) || !double.IsFinite(TargetPoint.Y) || !double.IsFinite(TargetPoint.Z)))
            throw new InvalidDataException("Invalid camera target.");
        var shot = new CameraShot
        {
            Id = string.IsNullOrWhiteSpace(Id) ? Guid.NewGuid().ToString("N") : Id,
            Name = Name ?? string.Empty,
            TriggerAction = TriggerAction,
            Playback = Playback?.Clone(), Target = Target, TrackTarget = TrackTarget, TargetPoint = TargetPoint.ToPoint3D(), DofMode = DofMode,
            Position = Pos.ToPoint3D(),
            LookDirection = Look.ToVector3D(),
            UpDirection = Up.ToVector3D(),
            FieldOfView = Fov,
            Effects = Effects.Select(effect => effect.ToEffect()).ToList(),
            UseKeyframes = UseKeyframes,
            KeyframeLoop = KeyframeLoop,
            KeyframeSphericalRotation = KeyframeSphericalRotation,
            Keyframes = Keyframes.Select(frame => frame.ToKeyframe()).ToList(),
            Motion = Enum.TryParse<CameraShotMotion>(Motion, out var m) ? m : CameraShotMotion.None,
            DurationMs = DurationMs,
            Loop = Loop,
            Amplitude = Amplitude,
            Easing = Enum.TryParse<EasingType>(Easing, out var e) ? e : EasingType.CubicInOut
        };

        // 旧版镜头没有 Effects 字段，把单个运镜迁移成一个效果，便于在列表中继续编辑。
        if (shot.Effects.Count == 0 && shot.Motion != CameraShotMotion.None && shot.DurationMs > 0)
        {
            shot.Effects.Add(new CameraShotEffect
            {
                Motion = shot.Motion,
                DurationMs = shot.DurationMs,
                Loop = shot.Loop,
                Amplitude = shot.Amplitude,
                Easing = shot.Easing
            });
        }

        Scene3DCameraService.ValidateShotNumbers(shot);
        return shot;
    }
}

internal sealed class ShotKeyframeDto
{
    /// <summary>关键帧稳定标识；旧文件缺失时使用新标识。</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    /// <summary>机位位置。</summary>
    public Vec3Dto Pos { get; set; } = new(0, 0, 0);
    /// <summary>看向方向。</summary>
    public Vec3Dto Look { get; set; } = new(0, 0, 1);
    /// <summary>上方向。</summary>
    public Vec3Dto Up { get; set; } = new(0, 1, 0);
    /// <summary>视场角。</summary>
    public double Fov { get; set; } = 60;
    /// <summary>过渡到下一帧的时长（毫秒）。</summary>
    public int DurationMs { get; set; } = 2000;
    /// <summary>缓动类型名。</summary>
    public string Easing { get; set; } = nameof(EasingType.CubicInOut);

    /// <summary>由运行时关键帧建立 DTO。</summary>
    public static ShotKeyframeDto From(CameraShotKeyframe frame) => new()
    {
        Id = frame.Id,
        Pos = new Vec3Dto(frame.Position.X, frame.Position.Y, frame.Position.Z),
        Look = new Vec3Dto(frame.LookDirection.X, frame.LookDirection.Y, frame.LookDirection.Z),
        Up = new Vec3Dto(frame.UpDirection.X, frame.UpDirection.Y, frame.UpDirection.Z),
        Fov = frame.FieldOfView,
        DurationMs = frame.DurationMs,
        Easing = frame.Easing.ToString()
    };

    /// <summary>还原为运行时关键帧。</summary>
    public CameraShotKeyframe ToKeyframe() => new()
    {
        Id = Id,
        Position = Pos.ToPoint3D(),
        LookDirection = Look.ToVector3D(),
        UpDirection = Up.ToVector3D(),
        FieldOfView = Fov,
        DurationMs = DurationMs,
        Easing = Enum.TryParse<EasingType>(Easing, out var e) ? e : EasingType.CubicInOut
    };
}

internal sealed class ShotEffectDto
{
    /// <summary>效果稳定标识；旧文件缺失时使用新标识。</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    /// <summary>运镜类型名。</summary>
    public string Motion { get; set; } = nameof(CameraShotMotion.Dolly);
    /// <summary>时长（毫秒）。</summary>
    public int DurationMs { get; set; } = 6000;
    /// <summary>是否循环。</summary>
    public bool Loop { get; set; } = true;
    /// <summary>幅度。</summary>
    public double Amplitude { get; set; } = 1.0;
    /// <summary>缓动类型名。</summary>
    public string Easing { get; set; } = nameof(EasingType.CubicInOut);

    /// <summary>由运行时效果建立 DTO。</summary>
    public static ShotEffectDto From(CameraShotEffect effect) => new()
    {
        Id = effect.Id,
        Motion = effect.Motion.ToString(),
        DurationMs = effect.DurationMs,
        Loop = effect.Loop,
        Amplitude = effect.Amplitude,
        Easing = effect.Easing.ToString()
    };

    /// <summary>还原为运行时效果。</summary>
    public CameraShotEffect ToEffect() => new()
    {
        Id = Id,
        Motion = Enum.TryParse<CameraShotMotion>(Motion, out var m) ? m : CameraShotMotion.Dolly,
        DurationMs = DurationMs,
        Loop = Loop,
        Amplitude = Amplitude,
        Easing = Enum.TryParse<EasingType>(Easing, out var e) ? e : EasingType.CubicInOut
    };
}

internal sealed class Vec3Dto
{
    /// <summary>X。</summary>
    public double X { get; set; }
    /// <summary>Y。</summary>
    public double Y { get; set; }
    /// <summary>Z。</summary>
    public double Z { get; set; }

    /// <summary>默认构造（反序列化用）。</summary>
    public Vec3Dto() { }

    /// <summary>用三分量构造。</summary>
    public Vec3Dto(double x, double y, double z) { X = x; Y = y; Z = z; }

    /// <summary>转为 <see cref="Point3D"/>。</summary>
    public Point3D ToPoint3D() => new(X, Y, Z);

    /// <summary>转为 <see cref="Vector3D"/>。</summary>
    public Vector3D ToVector3D() => new(X, Y, Z);
}
