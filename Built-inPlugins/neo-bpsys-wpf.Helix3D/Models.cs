using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;
using neo_bpsys_wpf.Helix3D.Controls;

namespace neo_bpsys_wpf.Helix3D;

/// <summary>三维向量，用作文档与界面的稳定序列化边界。</summary>
public record struct Vec3Value(float X, float Y, float Z)
{
    /// <summary>转换为渲染向量。</summary>
    public Vector3 ToVector3() => new(X, Y, Z);
    /// <summary>由渲染向量创建。</summary>
    public static Vec3Value From(Vector3 v) => new(v.X, v.Y, v.Z);
    /// <summary>零向量。</summary>
    public static Vec3Value Zero => new(0, 0, 0);
    /// <summary>单位缩放。</summary>
    public static Vec3Value One => new(1, 1, 1);
}

/// <summary>RGBA 颜色值。</summary>
public record struct ColorValue(float R, float G, float B, float A)
{
    /// <summary>白色。</summary>
    public static ColorValue White => new(1, 1, 1, 1);
    /// <summary>由十六进制字符串解析。</summary>
    public static ColorValue Parse(string? text, ColorValue? fallback = null)
    {
        var s = (text ?? "").Trim().TrimStart('#');
        if (s.Length is not (6 or 8) || !uint.TryParse(s, System.Globalization.NumberStyles.HexNumber, null, out var n))
            return fallback ?? White;
        return s.Length == 6
            ? new(((n >> 16) & 255) / 255f, ((n >> 8) & 255) / 255f, (n & 255) / 255f, 1)
            : new(((n >> 24) & 255) / 255f, ((n >> 16) & 255) / 255f, ((n >> 8) & 255) / 255f, (n & 255) / 255f);
    }
    /// <summary>转为界面输入可用的十六进制值。</summary>
    public string ToHex() =>
        $"#{(int)Math.Clamp(R * 255, 0, 255):X2}{(int)Math.Clamp(G * 255, 0, 255):X2}{(int)Math.Clamp(B * 255, 0, 255):X2}";
}

/// <summary>位置、欧拉角（度）与缩放。</summary>
public sealed class TransformValue
{
    /// <summary>位置。</summary>
    public Vec3Value Position { get; set; } = new(0, 0, 0);
    /// <summary>XYZ 欧拉角，单位为度。</summary>
    public Vec3Value Rotation { get; set; } = new(0, 0, 0);
    /// <summary>缩放。</summary>
    public Vec3Value Scale { get; set; } = Vec3Value.One;
    /// <summary>复制变换。</summary>
    public TransformValue Clone() => new() { Position = Position, Rotation = Rotation, Scale = Scale };
    /// <summary>转换为四元数。</summary>
    public static Quaternion ToQuaternion(Vec3Value d)
    {
        const float k = MathF.PI / 180f;
        return Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(d.Y * k, d.X * k, d.Z * k));
    }

    /// <summary>把四元数转换为与 <see cref="ToQuaternion"/> 一致的 XYZ 欧拉角（度）。</summary>
    public static Vec3Value FromQuaternion(Quaternion q)
    {
        var m = Matrix4x4.CreateFromQuaternion(Quaternion.Normalize(q));
        var pitch = MathF.Asin(Math.Clamp(-m.M32, -1f, 1f));
        var yaw = MathF.Atan2(m.M31, m.M33);
        var roll = MathF.Atan2(m.M12, m.M22);
        const float k = 180f / MathF.PI;
        return new Vec3Value(pitch * k, yaw * k, roll * k);
    }

    /// <summary>Rotates an Euler rotation around a world-space axis and converts the result back to Euler degrees.</summary>
    public static Vec3Value RotateWorld(Vec3Value euler, Vector3 worldAxis, float degrees)
    {
        var q = Quaternion.Normalize(Quaternion.CreateFromAxisAngle(worldAxis, degrees * MathF.PI / 180f) * ToQuaternion(euler));
        var m = Matrix4x4.CreateFromQuaternion(q);
        var pitch = MathF.Asin(Math.Clamp(-m.M32, -1f, 1f));
        var yaw = MathF.Atan2(m.M31, m.M33);
        var roll = MathF.Atan2(m.M12, m.M22);
        const float k = 180f / MathF.PI;
        return new Vec3Value(pitch * k, yaw * k, roll * k);
    }
}

/// <summary>可用渲染质量档位。</summary>
public enum QualityLevel { Low, Medium, High, Ultra }
/// <summary>输出分辨率档位。</summary>
public enum ResolutionPreset { P720, P1080, P1440 }
/// <summary>抗锯齿模式。</summary>
public enum AntiAliasingMode { Off, Fxaa, Smaa }
/// <summary>阴影档位。</summary>
public enum ShadowQuality { Off, Low, Medium, High, Ultra }

/// <summary>所有涉及渲染质量的参数。</summary>
public sealed class RenderQualitySettings
{
    /// <summary>质量档位。</summary>
    public QualityLevel Quality { get; set; } = QualityLevel.High;
    /// <summary>内部渲染比例，独立于输出分辨率。</summary>
    public float RenderScale { get; set; } = 1f;
    /// <summary>抗锯齿模式。</summary>
    public AntiAliasingMode AntiAliasing { get; set; } = AntiAliasingMode.Fxaa;
    /// <summary>阴影档位；新建设置默认使用低档位，不生成阴影。</summary>
    public ShadowQuality Shadows { get; set; } = ShadowQuality.Low;
    /// <summary>SSAO 开关。</summary>
    public bool SsaoEnabled { get; set; } = true;
    /// <summary>SSAO 采样质量。</summary>
    public QualityLevel SsaoQuality { get; set; } = QualityLevel.Medium;
    /// <summary>SSAO 强度。</summary>
    public float SsaoIntensity { get; set; } = 1f;
    /// <summary>SSAO 半径。</summary>
    public float SsaoRadius { get; set; } = 0.55f;
    /// <summary>SSAO 偏移。</summary>
    public float SsaoBias { get; set; } = 0.015f;
    /// <summary>SSAO 幂次。</summary>
    public float SsaoPower { get; set; } = 1.5f;
    /// <summary>SSAO 采样数。</summary>
    public int SsaoSamples { get; set; } = 16;
    /// <summary>半分辨率 SSAO。</summary>
    public bool SsaoHalfResolution { get; set; } = true;
    /// <summary>SSAO 模糊。</summary>
    public bool SsaoBlur { get; set; } = true;
    /// <summary>辉光开关。</summary>
    public bool BloomEnabled { get; set; } = true;
    /// <summary>辉光强度。</summary>
    public float BloomIntensity { get; set; } = 0.18f;
    /// <summary>辉光阈值。</summary>
    public float BloomThreshold { get; set; } = 1f;
    /// <summary>辉光模糊轮数。</summary>
    public int BloomBlurPasses { get; set; } = 4;
    /// <summary>辉光降采样倍率。</summary>
    public int BloomDownsample { get; set; } = 2;
    /// <summary>曝光。</summary>
    public float Exposure { get; set; } = 1f;
    /// <summary>透明物体渲染模式，0 为 WBOIT，1 为无序透明。</summary>
    public int TransparentMode { get; set; }
    /// <summary>深色背景。</summary>
    public ColorValue Background { get; set; } = new(0.035f, 0.045f, 0.065f, 1f);
    /// <summary>按档位应用推荐值。</summary>
    public void Apply(QualityLevel quality)
    {
        Quality = quality;
        switch (quality)
        {
            case QualityLevel.Low: RenderScale = 0.67f; AntiAliasing = AntiAliasingMode.Off; Shadows = ShadowQuality.Low; SsaoEnabled = false; BloomEnabled = false; SsaoSamples = 8; BloomBlurPasses = 2; break;
            case QualityLevel.Medium: RenderScale = 0.85f; AntiAliasing = AntiAliasingMode.Fxaa; Shadows = ShadowQuality.Medium; SsaoEnabled = true; SsaoQuality = QualityLevel.Low; SsaoSamples = 12; BloomBlurPasses = 3; break;
            case QualityLevel.High: RenderScale = 1f; AntiAliasing = AntiAliasingMode.Fxaa; Shadows = ShadowQuality.High; SsaoEnabled = true; SsaoQuality = QualityLevel.Medium; SsaoSamples = 16; BloomBlurPasses = 4; break;
            case QualityLevel.Ultra: RenderScale = 1.25f; AntiAliasing = AntiAliasingMode.Smaa; Shadows = ShadowQuality.Ultra; SsaoEnabled = true; SsaoQuality = QualityLevel.Ultra; SsaoSamples = 32; SsaoHalfResolution = false; BloomBlurPasses = 5; break;
        }
    }
    /// <summary>复制。</summary>
    public RenderQualitySettings Clone() => (RenderQualitySettings)MemberwiseClone();
}

/// <summary>插件全局设置。</summary>
public sealed class Helix3DSettings
{
    /// <summary>资产库根目录。</summary>
    public string AssetLibraryPath { get; set; } = DefaultLibraryPath();
    /// <summary>输出分辨率。</summary>
    public ResolutionPreset Resolution { get; set; } = ResolutionPreset.P1080;
    /// <summary>最高帧率。</summary>
    public int MaxFps { get; set; } = 60;
    /// <summary>前台3D窗口是否显示实时性能调试信息。</summary>
    public bool DebugMode { get; set; }
    /// <summary>全局阴影开关。</summary>
    public bool ShadowEnabled { get; set; } = true;
    /// <summary>全局渲染质量。</summary>
    public RenderQualitySettings Graphics { get; set; } = new();
    /// <summary>当前使用的3D包。</summary>
    public string ActivePackageId { get; set; } = "";
    /// <summary>前台窗口是否置顶。</summary>
    public bool AlwaysOnTop { get; set; }
    /// <summary>默认资产库位置。</summary>
    public static string DefaultLibraryPath() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "neo-bpsys-wpf", "Helix3D", "Library");
    /// <summary>输出像素尺寸。</summary>
    public (int Width, int Height) GetResolution() => Resolution switch
    {
        ResolutionPreset.P720 => (1280, 720),
        ResolutionPreset.P1440 => (2560, 1440),
        _ => (1920, 1080)
    };
}

/// <summary>资产类别。</summary>
public enum AssetKind { Model, Scene, Shader, Lighting, Animation, Texture }

/// <summary>资产库中的一项。</summary>
public sealed class AssetEntry
{
    /// <summary>稳定 ID。</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    /// <summary>显示名称。</summary>
    public string Name { get; set; } = "";
    /// <summary>类别。</summary>
    public AssetKind Kind { get; set; }
    /// <summary>相对资产库的路径。目录用正斜杠。</summary>
    public string RelativePath { get; set; } = "";
    /// <summary>是否为随插件提供的只读资产。</summary>
    public bool IsBuiltin { get; set; }
    /// <summary>来源说明或 URL。</summary>
    public string Source { get; set; } = "";
    /// <summary>导入或更新时间，UTC。</summary>
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>资产库索引。</summary>
public sealed class AssetLibraryIndex
{
    /// <summary>格式版本。</summary>
    public int FormatVersion { get; set; }
    /// <summary>资产。</summary>
    public List<AssetEntry> Assets { get; set; } = [];
}

/// <summary>角色目录条目。</summary>
public sealed class CharacterCatalogEntry
{
    /// <summary>角色名（即 ID）。</summary>
    public string CharacterId { get; set; } = "";
    /// <summary>阵营。</summary>
    public string Camp { get; set; } = "";
    /// <summary>模型地址。</summary>
    public string ModelUrl { get; set; } = "";
    /// <summary>资源修订号。</summary>
    public string Revision { get; set; } = "";
    /// <summary>目录中显示的角色名，不带图标文件扩展名。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string DisplayName
    {
        get
        {
            var name = Path.GetFileNameWithoutExtension(CharacterId);
            return string.IsNullOrWhiteSpace(name) ? CharacterId : name;
        }
    }
}

/// <summary>随插件分发的角色目录。</summary>
public sealed class CharacterCatalog
{
    /// <summary>目录格式版本。</summary>
    public int FormatVersion { get; set; }
    /// <summary>校准身高。</summary>
    public double CalibrationReferenceHeight { get; set; } = 2.5;
    /// <summary>文件级校准参数。</summary>
    public Dictionary<string, CharacterCalibration> Calibrations { get; set; } = [];
    /// <summary>角色。</summary>
    public List<CharacterCatalogEntry> Characters { get; set; } = [];
}

/// <summary>角色校准参数。</summary>
public sealed class CharacterCalibration
{
    /// <summary>模型 Y 偏移。</summary>
    public double ModelYOffset { get; set; }
    /// <summary>模型偏航角。</summary>
    public double ModelYawOffset { get; set; }
    /// <summary>模型缩放倍率（相对自动归一化后的角色高度）。</summary>
    public double ModelScaleMultiplier { get; set; } = 1;
}

/// <summary>场景中可独立变换的模型。</summary>
public sealed class ModelInstance
{
    /// <summary>实例 ID。</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    /// <summary>显示名称。</summary>
    public string Name { get; set; } = "";
    /// <summary>资产 ID。</summary>
    public string AssetId { get; set; } = "";
    /// <summary>变换。</summary>
    public TransformValue Transform { get; set; } = new();
    /// <summary>是否显示。</summary>
    public bool Visible { get; set; } = true;
    /// <summary>是否生成阴影。</summary>
    public bool CastShadow { get; set; } = true;
    /// <summary>是否接收其他模型产生的阴影。</summary>
    public bool ReceiveShadow { get; set; } = true;
    /// <summary>是否使用自发光。</summary>
    public bool EmissiveEnabled { get; set; }
    /// <summary>自发光颜色。</summary>
    public ColorValue EmissiveColor { get; set; } = new(1f, 0.72f, 0.34f, 1f);
    /// <summary>自发光强度。</summary>
    public float EmissiveStrength { get; set; } = 1f;
    /// <summary>基础亮度偏移（-1–1，默认 0）：小于 0 压暗环境光，大于 0 提升暗部补光。</summary>
    public float BaseBrightness { get; set; }
    /// <summary>作为角色参与动作与朝向校准。</summary>
    public bool IsCharacter { get; set; }
    /// <summary>加载后自动贴合场景比例；用于新导入的未知尺度模型。</summary>
    public bool AutoFit { get; set; }
    /// <summary>模型使用的着色器及混合系数。</summary>
    public List<ShaderBinding> ShaderMix { get; set; } = [];
    /// <summary>旧版标签数据；仅为兼容已有代码保留，不参与着色器匹配或序列化。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public List<string> Tags { get; set; } = [];
    /// <summary>可编辑节点/关节的局部变换。</summary>
    public Dictionary<string, TransformValue> Nodes { get; set; } = [];
}

/// <summary>编辑器内的场景分组，成员可来自模型、光照、相机或着色器。</summary>
public sealed class SceneGroup
{
    /// <summary>组 ID。</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    /// <summary>组名称。</summary>
    public string Name { get; set; } = "新分组";
    /// <summary>所属页签：models、lights、cameras 或 shaders。</summary>
    public string Category { get; set; } = "models";
    /// <summary>父分组 ID；空为顶层分组。</summary>
    public string ParentId { get; set; } = "";
    /// <summary>直接成员的项目 ID。</summary>
    public List<string> MemberIds { get; set; } = [];
    /// <summary>组变换；写入时把变化量传给成员。</summary>
    public TransformValue Transform { get; set; } = new();
    /// <summary>模型的统一着色器混合。</summary>
    public List<ShaderBinding> ShaderMix { get; set; } = [];
}

/// <summary>模型上的一条着色器绑定。</summary>
public sealed class ShaderBinding
{
    /// <summary>着色器 ID。</summary>
    public string ShaderId { get; set; } = "";
    /// <summary>混合系数（0–1）。同模型多条绑定按权重归一化后混合。</summary>
    public float Weight { get; set; } = 1f;
}

/// <summary>光源种类。</summary>
public enum LightKind { Directional, Point, Spot }

/// <summary>场景光源。</summary>
public sealed class LightConfig
{
    /// <summary>ID。</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    /// <summary>名称。</summary>
    public string Name { get; set; } = "光源";
    /// <summary>种类。</summary>
    public LightKind Kind { get; set; } = LightKind.Directional;
    /// <summary>启用。</summary>
    public bool Enabled { get; set; } = true;
    /// <summary>位置。</summary>
    public Vec3Value Position { get; set; } = new(2, 3, 3);
    /// <summary>方向。</summary>
    public Vec3Value Direction { get; set; } = new(-0.4f, -1f, -0.5f);
    /// <summary>颜色。</summary>
    public ColorValue Color { get; set; } = ColorValue.White;
    /// <summary>强度。</summary>
    public float Intensity { get; set; } = 2.5f;
    /// <summary>范围。</summary>
    public float Range { get; set; } = 10f;
    /// <summary>聚光灯内锥角（度）。</summary>
    public float InnerAngle { get; set; } = 18f;
    /// <summary>聚光灯外锥角（度）。</summary>
    public float OuterAngle { get; set; } = 32f;
    /// <summary>投射阴影。</summary>
    public bool CastShadows { get; set; } = true;
}

/// <summary>相机运动模式。</summary>
public enum CameraMotionMode { Static, Orbit, Sway, EventPush }

/// <summary>一套相机机位与运动参数。</summary>
public sealed class CameraShotConfig
{
    /// <summary>ID。</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    /// <summary>名称。</summary>
    public string Name { get; set; } = "正面";
    /// <summary>运动模式。</summary>
    public CameraMotionMode Mode { get; set; }
    /// <summary>位置或轨道半径基准点。</summary>
    public Vec3Value Position { get; set; } = new(0, 1.2f, -4.2f);
    /// <summary>观察目标。</summary>
    public Vec3Value Target { get; set; } = new(0, 1.05f, 0);
    /// <summary>视场角。</summary>
    public float Fov { get; set; } = 38f;
    /// <summary>等效 35mm 焦距（毫米）；0 表示由视场角决定。</summary>
    public float FocalLength { get; set; }
    /// <summary>曝光补偿（档）。</summary>
    public float Exposure { get; set; }
    /// <summary>白平衡色温（开尔文），6500 为中性。</summary>
    public float WhiteBalance { get; set; } = 6500f;
    /// <summary>光圈 F 值。</summary>
    public float Aperture { get; set; } = 2.8f;
    /// <summary>放大倍率（1 为正常）。</summary>
    public float Magnification { get; set; } = 1f;
    /// <summary>循环速度。</summary>
    public float Speed { get; set; } = 0.25f;
    /// <summary>幅度：轨道角度(度)、摆动幅度(米)或推进距离(米)。</summary>
    public float Amplitude { get; set; } = 28f;
    /// <summary>触发事件：Idle、Entrance、SelectionStart、SelectionLock、BpEnd。</summary>
    public string Trigger { get; set; } = "Idle";
    /// <summary>单次运镜时长（秒），0 表示持续。</summary>
    public float Duration { get; set; }
    /// <summary>是否允许运行时使用。</summary>
    public bool Enabled { get; set; } = true;
}

/// <summary>动画触发类型。</summary>
public enum AnimationTrigger
{
    Idle, Entrance, SelectionStart, SelectionLock, BpEnd,
    BpStart, CountdownStart, CountdownEnd, CurrentGameChanged, BanCountChanged,
    TeamSwapped, TraitVisibilityChanged, ModeChanged, MapPickedChanged, MapV2Changed,
    Countdown10, Countdown5, Countdown3, CharacterBanned, GameProgressChanged,
    MapV2BreathingChanged, MapV2PickingBorderChanged, MapV2CampVisibilityChanged
}

/// <summary>模型节点动作。运行时按动画曲线驱动模型根变换与已保存的节点局部旋转。</summary>
public sealed class AnimationActionConfig
{
    /// <summary>ID。</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    /// <summary>名称。</summary>
    public string Name { get; set; } = "待机";
    /// <summary>动作绑定的目标 ID；空表示应用于所有兼容模型。</summary>
    public string TargetId { get; set; } = "";
    /// <summary>触发时机。</summary>
    public AnimationTrigger Trigger { get; set; } = AnimationTrigger.Idle;
    /// <summary>是否循环；事件动作通常为单次。</summary>
    public bool Loop { get; set; } = true;
    /// <summary>时长（秒）。</summary>
    public float Duration { get; set; } = 4f;
    /// <summary>播放速度。</summary>
    public float Speed { get; set; } = 1f;
    /// <summary>呼吸缩放幅度。</summary>
    public float Breath { get; set; } = 0.012f;
    /// <summary>上下浮动幅度（米）。</summary>
    public float Bob { get; set; } = 0.02f;
    /// <summary>左右摆动角度（度）。</summary>
    public float Sway { get; set; } = 2.5f;
    /// <summary>出场位移（米）。</summary>
    public float EntranceDistance { get; set; } = 0.8f;
    /// <summary>节点骨骼动作：节点名、轴、最大角度。为空时使用内置呼吸和摆动。</summary>
    public Dictionary<string, Vec3Value> NodeRotations { get; set; } = [];
    /// <summary>启用。</summary>
    public bool Enabled { get; set; } = true;
}

/// <summary>着色器观感预设。</summary>
public enum ShaderPreset { Natural, Soft, Bronze, Night, Pearl }

/// <summary>着色器节点类型。</summary>
public enum ShaderNodeType
{
    Color, Scalar, Ramp, Multiply, Mix, Output, Add, Subtract, Power, Sine,
    GreaterThan, GreaterEqual, LessThan, LessEqual, Equal, NotEqual, And, Or, Not, If,
    Clamp, Lerp, Smooth, Threshold, Luminance, Invert,
    ColorMix, ColorAdd, ColorMultiply, ColorSubtract, ColorRamp, ColorCurve,
    HueShift, Contrast, Highlight, Saturation, Brightness, Gamma,
    Reroute, Comment, Image
}

/// <summary>颜色曲线控制点。</summary>
public sealed class CurvePoint
{
    /// <summary>横坐标（0–1）。</summary>
    public float X { get; set; }
    /// <summary>纵坐标（0–1）。</summary>
    public float Y { get; set; }
}

/// <summary>白、红、绿、蓝四条颜色曲线。</summary>
public sealed class ColorCurveConfig
{
    /// <summary>主曲线。</summary>
    public List<CurvePoint> Master { get; set; } = [new() { X = 0, Y = 0 }, new() { X = 0.5f, Y = 0.5f }, new() { X = 1, Y = 1 }];
    /// <summary>红色曲线。</summary>
    public List<CurvePoint> Red { get; set; } = [new() { X = 0, Y = 0 }, new() { X = 0.5f, Y = 0.5f }, new() { X = 1, Y = 1 }];
    /// <summary>绿色曲线。</summary>
    public List<CurvePoint> Green { get; set; } = [new() { X = 0, Y = 0 }, new() { X = 0.5f, Y = 0.5f }, new() { X = 1, Y = 1 }];
    /// <summary>蓝色曲线。</summary>
    public List<CurvePoint> Blue { get; set; } = [new() { X = 0, Y = 0 }, new() { X = 0.5f, Y = 0.5f }, new() { X = 1, Y = 1 }];

    /// <summary>对输入颜色执行四条曲线映射。</summary>
    public ColorValue Apply(ColorValue c)
    {
        float Eval(List<CurvePoint> points, float x)
        {
            var p = points.OrderBy(v => v.X).ToList();
            if (p.Count == 0) return x;
            if (x <= p[0].X) return p[0].Y;
            if (x >= p[^1].X) return p[^1].Y;
            for (var i = 0; i < p.Count - 1; i++)
            {
                if (x > p[i + 1].X) continue;
                var span = MathF.Max(0.00001f, p[i + 1].X - p[i].X);
                var u = (x - p[i].X) / span;
                return p[i].Y + (p[i + 1].Y - p[i].Y) * (u * u * (3 - 2 * u));
            }
            return p[^1].Y;
        }
        var r = Eval(Master, Eval(Red, Math.Clamp(c.R, 0, 1)));
        var g = Eval(Master, Eval(Green, Math.Clamp(c.G, 0, 1)));
        var b = Eval(Master, Eval(Blue, Math.Clamp(c.B, 0, 1)));
        return new(Math.Clamp(r, 0, 1), Math.Clamp(g, 0, 1), Math.Clamp(b, 0, 1), c.A);
    }
}

/// <summary>着色器图节点。</summary>
public sealed class ShaderNode
{
    /// <summary>节点 ID。</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    /// <summary>节点类型。</summary>
    public ShaderNodeType Type { get; set; } = ShaderNodeType.Scalar;
    /// <summary>画布横坐标。</summary>
    public float X { get; set; } = 30;
    /// <summary>画布纵坐标。</summary>
    public float Y { get; set; } = 30;
    /// <summary>数值参数。</summary>
    public float Value { get; set; } = 0.5f;
    /// <summary>主颜色。</summary>
    public ColorValue Color { get; set; } = new(1, 1, 1, 1);
    /// <summary>渐变终色。</summary>
    public ColorValue Color2 { get; set; } = new(0.2f, 0.45f, 1f, 1);
    /// <summary>未连接输入的常量值（按输入端口名保存）。</summary>
    public Dictionary<string, float> InputValues { get; set; } = [];
    /// <summary>未连接颜色输入的默认色（按输入端口名保存）。</summary>
    public Dictionary<string, ColorValue> InputColors { get; set; } = [];
    /// <summary>颜色曲线节点独占的曲线；为空时沿用所属着色器的共享曲线，旧数据无需迁移。</summary>
    public ColorCurveConfig? Curve { get; set; }
    /// <summary>注释节点的文本内容。</summary>
    public string Text { get; set; } = "";
    /// <summary>注释节点的面板宽度与高度（画布像素）；其他节点忽略。</summary>
    public float Width { get; set; } = 220f;
    /// <summary>注释节点的面板高度（画布像素）。</summary>
    public float Height { get; set; } = 120f;
    /// <summary>旧版标签数据；不参与渲染或序列化。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public List<string> TargetTags { get; set; } = [];
}

/// <summary>着色器图中的有向连线。</summary>
public sealed class ShaderLink
{
    /// <summary>源节点。</summary>
    public string FromNode { get; set; } = "";
    /// <summary>目标节点。</summary>
    public string ToNode { get; set; } = "";
    /// <summary>目标输入端口。</summary>
    public string ToPort { get; set; } = "";
}

/// <summary>着色器与材质覆盖。</summary>
public sealed class ShaderConfig
{
    /// <summary>着色器实例 ID。</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    /// <summary>显示名称。</summary>
    public string Name { get; set; } = "主着色器";
    /// <summary>是否启用。</summary>
    public bool Enabled { get; set; } = true;
    /// <summary>旧版标签数据；不参与渲染或序列化。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public List<string> TargetTags { get; set; } = [];
    /// <summary>节点图节点。</summary>
    public List<ShaderNode> Nodes { get; set; } = [];
    /// <summary>节点图连线。</summary>
    public List<ShaderLink> Links { get; set; } = [];
    /// <summary>多输出节点图中显式选中的输出节点 ID；为空时使用节点列表中的第一个输出节点。</summary>
    public string ActiveOutputNodeId { get; set; } = "";
    /// <summary>旧版参数是否已迁移到节点图；新创建的节点图直接标记为已迁移。</summary>
    public bool LegacyMigrated { get; set; }
    /// <summary>预设。</summary>
    public ShaderPreset Preset { get; set; } = ShaderPreset.Natural;
    /// <summary>资产库中自定义着色器源码的资产 ID；为空时使用预设。</summary>
    public string AssetId { get; set; } = "";
    /// <summary>可编辑的片段着色器文本。</summary>
    public string Source { get; set; } = "";
    /// <summary>着色器文件名。</summary>
    public string FileName { get; set; } = "material.frag";
    /// <summary>主色调。</summary>
    public ColorValue Tint { get; set; } = ColorValue.White;
    /// <summary>金属度。</summary>
    public float Metallic { get; set; } = 0.05f;
    /// <summary>粗糙度。</summary>
    public float Roughness { get; set; } = 0.55f;
    /// <summary>环境光强度。</summary>
    public float Ambient { get; set; } = 0.35f;
    /// <summary>贴图资产 ID，可留空。</summary>
    public string TextureAssetId { get; set; } = "";
    /// <summary>颜色曲线（白/红/绿/蓝）。</summary>
    public ColorCurveConfig Curve { get; set; } = new();
    /// <summary>色相偏移（度）。</summary>
    public float HueShift { get; set; }
    /// <summary>对比度。</summary>
    public float Contrast { get; set; } = 1f;
    /// <summary>高光亮度。</summary>
    public float Highlight { get; set; } = 1f;
    /// <summary>饱和度。</summary>
    public float Saturation { get; set; } = 1f;
    /// <summary>亮度。</summary>
    public float Brightness { get; set; } = 1f;
}

/// <summary>已求值的画面渲染器参数。</summary>
public readonly record struct RendererEffectParameters(
    float Exposure, float Contrast, float Saturation, float Temperature, float Tint,
    float Vignette, float Grain, float Pixelate, float Invert, float Sepia, float Scanline, float Gamma)
{
    /// <summary>色相偏移（度）。</summary>
    public float Hue { get; init; }
    /// <summary>高光亮度。</summary>
    public float Highlight { get; init; } = 1f;
    /// <summary>画面调色曲线（白/红/绿/蓝）；为空时使用恒等映射。</summary>
    public ColorCurveConfig? Curve { get; init; }
    /// <summary>逐通道颜色滤镜（RGB 乘子），默认白色不改变画面。</summary>
    public ColorValue ColorFilter { get; init; } = ColorValue.White;
    /// <summary>默认（不改变画面）。</summary>
    public static readonly RendererEffectParameters Identity = new(0, 1, 1, 0, 0, 0, 0, 0, 0, 0, 0, 1);
}

/// <summary>完整3D场景。</summary>
public sealed class SceneConfig
{
    /// <summary>场景 ID。</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    /// <summary>名称。</summary>
    public string Name { get; set; } = "新场景";
    /// <summary>旧版标签数据；不参与渲染或序列化。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public List<string> Tags { get; set; } = [];
    /// <summary>前台画面渲染器；同一时间只启用一个。</summary>
    public List<ShaderConfig> Renderers { get; set; } = [];
    /// <summary>当前渲染器 ID。</summary>
    public string ActiveRendererId { get; set; } = "";
    /// <summary>模型。</summary>
    public List<ModelInstance> Models { get; set; } = [];
    /// <summary>编辑器分组（按页签分类，可嵌套）。</summary>
    public List<SceneGroup> Groups { get; set; } = [];
    /// <summary>光源。</summary>
    public List<LightConfig> Lights { get; set; } = [];
    /// <summary>镜头。</summary>
    public List<CameraShotConfig> CameraShots { get; set; } = [];
    /// <summary>当前镜头 ID。</summary>
    public string ActiveCameraShotId { get; set; } = "";
    /// <summary>动作。</summary>
    public List<AnimationActionConfig> Animations { get; set; } = [];
    /// <summary>相机、光源、模型与动作的关键帧动画片段。</summary>
    public List<KeyframeClip> Keyframes { get; set; } = [];
    /// <summary>着色器列表；首项为主着色器，也同步到 <see cref="Shader"/>。</summary>
    public List<ShaderConfig> Shaders { get; set; } = [];
    /// <summary>着色设置。</summary>
    public ShaderConfig Shader { get; set; } = new();
    /// <summary>当前用于渲染的着色器 ID；空时使用首个着色器。</summary>
    public string ActiveShaderId { get; set; } = "";
    /// <summary>BP 人物的统一位置、缩放与朝向模板；各角色再叠加自身校准。</summary>
    public TransformValue CharacterTransform { get; set; } = new();
    /// <summary>编辑器预览角色的单人变换偏移，键为运行时模型 ID。</summary>
    public Dictionary<string, TransformValue> CharacterOverrides { get; set; } = [];
    /// <summary>Per BP slot shader mixes. Keys: survivor:0..3, hunter.</summary>
    public Dictionary<string, List<ShaderBinding>> CharacterShaderMixes { get; set; } = [];
    /// <summary>编辑器预览角色的基础亮度倍率，键为运行时模型 ID。</summary>
    public Dictionary<string, float> CharacterBaseBrightness { get; set; } = [];
    /// <summary>基础亮度数据版本；0 为旧版 [0,3] 默认 1 的倍率语义，1 为 [-1,1] 默认 0 的偏移语义。</summary>
    public int BaseBrightnessVersion { get; set; }

    /// <summary>Character selected for each editor preview slot (key: editor-preview:*).</summary>
    public Dictionary<string, string> PreviewCharacters { get; set; } = [];
    /// <summary>此包专用的渲染质量覆盖；为空时使用全局设置。</summary>
    public RenderQualitySettings? GraphicsOverride { get; set; }
    /// <summary>渐变背景选项：Black、Grid、White 或 Gray。</summary>
    public string BackgroundMode { get; set; } = "Black";
    /// <summary>标准重力方向提示，仅供编辑参考。</summary>
    public Vec3Value Up { get; set; } = new(0, 1, 0);
    /// <summary>已有内容默认场景。</summary>
    public static SceneConfig CreateDefault(string defaultStageAssetId)
    {
        var s = new SceneConfig();
        s.BaseBrightnessVersion = 1;
        s.Lights.Add(new LightConfig { Name = "主光", Kind = LightKind.Directional, Position = new(3, 5, 2), Direction = new(-0.45f, -1f, 0.55f), Intensity = 2.8f, Color = new(1f, 0.94f, 0.84f, 1) });
        s.Lights.Add(new LightConfig { Name = "轮廓光", Kind = LightKind.Spot, Position = new(0.8f, 2.8f, 1.8f), Direction = new(-0.2f, -1f, -0.7f), Intensity = 3.5f, Range = 9f, InnerAngle = 18f, OuterAngle = 34f, Color = new(0.55f, 0.72f, 1f, 1) });
        s.Lights.Add(new LightConfig { Name = "环境补光", Kind = LightKind.Point, Position = new(-1.5f, 1.5f, -1.6f), Intensity = 1.8f, Range = 7f, Color = new(1f, 0.64f, 0.48f, 1) });
        s.CameraShots.Add(new CameraShotConfig { Name = "正面", Mode = CameraMotionMode.Static, Position = new(1.9f, 1.9f, -11.2f), Target = new(1.9f, 1.25f, 0), Fov = 40 });
        s.CameraShots.Add(new CameraShotConfig { Name = "环形巡游", Mode = CameraMotionMode.Orbit, Position = new(1.9f, 2.05f, -10.2f), Target = new(1.9f, 1.25f, 0), Fov = 38, Speed = 0.25f, Amplitude = 28 });
        s.CameraShots.Add(new CameraShotConfig { Name = "出场推进", Mode = CameraMotionMode.EventPush, Position = new(1.9f, 1.8f, -11.8f), Target = new(1.9f, 1.25f, 0), Fov = 40, Amplitude = 0.12f, Duration = 1.8f, Trigger = "Entrance" });
        s.CameraShots.Add(new CameraShotConfig { Name = "求生者特写", Mode = CameraMotionMode.Static, Position = new(2.575f, 1.45f, -6.2f), Target = new(2.575f, 1.15f, 0), Fov = 36, Trigger = "SelectionStart" });
        s.CameraShots.Add(new CameraShotConfig { Name = "监管者特写", Mode = CameraMotionMode.Static, Position = new(-0.1f, 1.5f, -5.2f), Target = new(-0.1f, 1.2f, 0), Fov = 32, Trigger = "SelectionLock" });
        s.CameraShots.Add(new CameraShotConfig { Name = "BP 全景", Mode = CameraMotionMode.Static, Position = new(1.9f, 1.9f, -11.2f), Target = new(1.9f, 1.25f, 0), Fov = 40, Trigger = "BpEnd" });
        s.ActiveCameraShotId = s.CameraShots[0].Id;
        s.Animations.Add(new AnimationActionConfig { Name = "出场", Trigger = AnimationTrigger.Entrance, Loop = false, Duration = 1.6f, Speed = 1f, Breath = 0f, Bob = 0f, Sway = 0f, EntranceDistance = 0.8f });
        s.Animations.Add(new AnimationActionConfig { Name = "选定亮相", Trigger = AnimationTrigger.SelectionLock, Loop = false, Duration = 1f, Breath = 0.025f, Bob = 0.04f, Sway = 4f, EntranceDistance = 0.15f });
        s.Shader.Name = "Natural";
        s.Shaders.Add(s.Shader);
        s.ActiveShaderId = s.Shader.Id;
        AddBuiltInShader(s, "Soft", 0.02f, 0.82f, ColorValue.White, 0.3675f);
        AddBuiltInShader(s, "Bronze", 0.68f, 0.28f, new(0.78f, 0.56f, 0.36f, 1f), 0.315f);
        AddBuiltInShader(s, "Night", 0.2f, 0.45f, new(0.42f, 0.55f, 0.82f, 1f), 0.2275f);
        AddBuiltInShader(s, "Pearl", 0.35f, 0.18f, new(1f, 0.92f, 0.95f, 1f), 0.378f);
        s.Renderers.Add(CreateRenderer("原片", 0, 1, 1, 0, 0, 0, 0, 0, 0, 0, 0, 1));
        s.Renderers.Add(CreateRenderer("电影", 0.08f, 1.15f, 0.80f, -0.08f, 0.02f, 0.35f, 0.05f, 0, 0, 0, 0, 1.02f));
        s.Renderers.Add(CreateRenderer("暖阳", 0.12f, 1.05f, 1.12f, 0.18f, 0.04f, 0.25f, 0.03f, 0, 0, 0.04f, 0, 1));
        s.Renderers.Add(CreateRenderer("冷调", 0.02f, 1.12f, 0.88f, -0.18f, -0.03f, 0.3f, 0.02f, 0, 0, 0, 0, 1));
        s.Renderers.Add(CreateRenderer("复古", 0.04f, 0.95f, 0.70f, 0.12f, 0, 0.48f, 0.12f, 0, 0, 0.65f, 0.2f, 1));
        s.Renderers.Add(CreateRenderer("像素", 0.02f, 1.08f, 1.05f, 0.03f, 0, 0.22f, 0.04f, 0.25f, 0, 0, 0, 1));
        s.ActiveRendererId = s.Renderers[0].Id;
        EnsureBuiltInShaders(s);
        return s;
    }

    /// <summary>Upgrades legacy single-shader packages to independent built-in shader entries.</summary>
    public static void EnsureBuiltInShaders(SceneConfig scene)
    {
        if (scene.Shaders.Count == 0) scene.Shaders.Add(scene.Shader);
        var first = scene.Shaders[0];
        if (first.Name == "主着色器")
        {
            switch (first.Preset)
            {
                case ShaderPreset.Soft: first.Name = "Soft"; first.Metallic = 0.02f; first.Roughness = 0.82f; first.Ambient = 0.3675f; break;
                case ShaderPreset.Bronze: first.Name = "Bronze"; first.Metallic = 0.68f; first.Roughness = 0.28f; first.Tint = new(0.78f, 0.56f, 0.36f, 1f); first.Ambient = 0.315f; break;
                case ShaderPreset.Night: first.Name = "Night"; first.Metallic = 0.2f; first.Roughness = 0.45f; first.Tint = new(0.42f, 0.55f, 0.82f, 1f); first.Ambient = 0.2275f; break;
                case ShaderPreset.Pearl: first.Name = "Pearl"; first.Metallic = 0.35f; first.Roughness = 0.18f; first.Tint = new(1f, 0.92f, 0.95f, 1f); first.Ambient = 0.378f; break;
                default: first.Name = "Natural"; break;
            }
            first.Preset = ShaderPreset.Natural;
        }
        if (!scene.Shaders.Any(s => s.Name == "Natural"))
            scene.Shaders.Insert(0, new ShaderConfig { Name = "Natural" });
        AddBuiltInShader(scene, "Soft", 0.02f, 0.82f, ColorValue.White, 0.3675f);
        AddBuiltInShader(scene, "Bronze", 0.68f, 0.28f, new(0.78f, 0.56f, 0.36f, 1f), 0.315f);
        AddBuiltInShader(scene, "Night", 0.2f, 0.45f, new(0.42f, 0.55f, 0.82f, 1f), 0.2275f);
        AddBuiltInShader(scene, "Pearl", 0.35f, 0.18f, new(1f, 0.92f, 0.95f, 1f), 0.378f);
        scene.Shaders.RemoveAll(s => !string.IsNullOrEmpty(s.Name) && s.Name == "未命名");
        if (scene.Renderers.Count == 0)
        {
            scene.Renderers.Add(CreateRenderer("原片", 0, 1, 1, 0, 0, 0, 0, 0, 0, 0, 0, 1));
            scene.ActiveRendererId = scene.Renderers[0].Id;
        }
        foreach (var model in scene.Models)
        {
            if (model.ShaderMix.Count > 0) continue;
            var legacy = scene.ActiveShaderId ?? "";
            if (string.IsNullOrEmpty(legacy) || !scene.Shaders.Any(s => s.Id == legacy)) legacy = scene.Shaders[0].Id;
            model.ShaderMix.Add(new ShaderBinding { ShaderId = legacy, Weight = 1f });
        }
        scene.Shader = scene.Shaders[0];
        if (string.IsNullOrEmpty(scene.ActiveShaderId) || !scene.Shaders.Any(s => s.Id == scene.ActiveShaderId))
            scene.ActiveShaderId = scene.Shaders[0].Id;
        foreach (var shader in scene.Shaders)
        {
            ShaderGraphRuntime.MigrateLegacyShader(shader, isRenderer: false);
            ShaderGraphRuntime.Sanitize(shader, isRenderer: false);
        }
        foreach (var renderer in scene.Renderers)
        {
            ShaderGraphRuntime.MigrateLegacyShader(renderer, isRenderer: true);
            ShaderGraphRuntime.Sanitize(renderer, isRenderer: true);
        }
    }

    private static void AddBuiltInShader(SceneConfig scene, string name, float metallic, float roughness, ColorValue tint, float ambient)
    {
        if (scene.Shaders.Any(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase))) return;
        scene.Shaders.Add(new ShaderConfig
            { Name = name, Metallic = metallic, Roughness = roughness, Tint = tint, Ambient = ambient });
    }

    private static ShaderConfig CreateRenderer(string name, float exposure, float contrast, float saturation, float temperature, float tint, float vignette, float grain, float pixelate, float invert, float scanline, float sepia, float gamma) => new()
    {
        Name = name,
        Nodes =
        [
            new ShaderNode
            {
                Type = ShaderNodeType.Output, X = 550, Y = 120,
                InputValues = new(StringComparer.Ordinal)
                {
                    ["Exposure"] = exposure, ["Contrast"] = contrast, ["Saturation"] = saturation,
                    ["Temperature"] = temperature, ["Tint"] = tint, ["Vignette"] = vignette,
                    ["Grain"] = grain, ["Pixelate"] = pixelate, ["Invert"] = invert,
                    ["Scanline"] = scanline, ["Sepia"] = sepia, ["Gamma"] = gamma
                }
            }
        ]
    };
}

/// <summary>可移植的 Helix3D 包（.bp3d）。</summary>
public sealed class Helix3DPackage
{
    /// <summary>底层格式版本，当前固定为 v0。</summary>
    public string FormatVersion { get; set; } = "v0";
    /// <summary>包 ID。</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    /// <summary>名称。</summary>
    public string Name { get; set; } = "新3D包";
    /// <summary>说明。</summary>
    public string Description { get; set; } = "";
    /// <summary>创建时间。</summary>
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    /// <summary>更新时间。</summary>
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
    /// <summary>场景。</summary>
    public SceneConfig Scene { get; set; } = new();
    /// <summary>包内用到的所有资产 ID。</summary>
    public List<string> AssetIds { get; set; } = [];
    /// <summary>包附带的资产文件快照（相对路径以 assets/ 开头）。</summary>
    public Dictionary<string, string> AssetFiles { get; set; } = [];
}

/// <summary>JSON 与路径公共工具。</summary>
public static class Helix3DUtils
{
    /// <summary>稳定缩进的 JSON 选项。</summary>
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };
    /// <summary>读取 JSON 文件。</summary>
    public static async Task<T> ReadJsonAsync<T>(string path, CancellationToken ct = default)
    {
        await using var stream = File.OpenRead(path);
        return await JsonSerializer.DeserializeAsync<T>(stream, JsonOptions, ct)
               ?? throw new InvalidDataException($"无法解析 {Path.GetFileName(path)}");
    }
    /// <summary>以临时文件原子写入 JSON。</summary>
    public static async Task WriteJsonAsync<T>(string path, T value, CancellationToken ct = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            await using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
                await JsonSerializer.SerializeAsync(stream, value, JsonOptions, ct);
            // Windows can briefly hold the destination while another reader,
            // antivirus scan, or concurrent package save is active. Retry only
            // transient sharing/access failures; real ACL errors still surface.
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(tmp, path, true);
                    return;
                }
                catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < 5)
                {
                    await Task.Delay(20 * (attempt + 1), ct);
                }
            }
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }
    /// <summary>避免文件名中的非法字符。</summary>
    public static string SafeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var clean = new string(name.Select(c => invalid.Contains(c) || c == ':' ? '_' : c).ToArray()).Trim().TrimEnd('.');
        return string.IsNullOrWhiteSpace(clean) ? "asset" : clean;
    }
    /// <summary>确保路径在指定根目录内。</summary>
    public static string EnsureUnder(string root, string path)
    {
        var full = Path.GetFullPath(path);
        var rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("路径超出资产库范围。");
        return full;
    }
    /// <summary>解析来自外部文件的相对路径（可含 URL 转义），拒绝绝对路径和越出根目录的路径。</summary>
    /// <param name="root">允许访问的根目录。</param>
    /// <param name="relativeUri">来自外部文件的相对路径或 URI 路径。</param>
    /// <param name="fullPath">解析成功时为规范化后的绝对路径。</param>
    /// <returns>路径合法且位于根目录内时为 <see langword="true"/>。</returns>
    public static bool TryResolveUnderRoot(string root, string relativeUri, out string fullPath)
    {
        fullPath = "";
        if (string.IsNullOrWhiteSpace(root) || string.IsNullOrEmpty(relativeUri)) return false;
        string decoded;
        try { decoded = Uri.UnescapeDataString(relativeUri); }
        catch (UriFormatException) { return false; }
        if (string.IsNullOrEmpty(decoded) || decoded.IndexOf('\0') >= 0 || decoded.IndexOf(':') >= 0 ||
            Path.IsPathRooted(decoded)) return false;
        try
        {
            var rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
            var candidate = Path.GetFullPath(Path.Combine(rootFull, decoded));
            if (!candidate.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase)) return false;
            fullPath = candidate;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            return false;
        }
    }
    /// <summary>转成资产库相对路径。</summary>
    public static string ToRelative(string root, string path) =>
        Path.GetRelativePath(root, path).Replace('\\', '/');
    /// <summary>生成人类可读尺寸。</summary>
    public static string FormatBytes(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.##} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.##} MB",
        >= 1L << 10 => $"{bytes / 1024d:0.#} KB",
        _ => $"{bytes} B"
    };
}
