namespace neo_bpsys_wpf.Core.Models.Scene3D;

/// <summary>场景美术渲染设置；设备质量档位由客户端单独管理。</summary>
public sealed class Scene3DRenderSettings
{
    /// <summary>光照来源：Auto、Custom、Native 或 Mixed。</summary>
    public string LightingMode { get; set; } = "Auto";
    /// <summary>自定义光源列表。</summary>
    public List<Scene3DLightSettings> Lights { get; set; } = [];
    /// <summary>按场景原生灯光稳定标识保存的覆盖列表。</summary>
    public List<Scene3DLightSettings> NativeLightOverrides { get; set; } = [];
    /// <summary>是否启用实时阴影。</summary>
    public bool ShadowsEnabled { get; set; }
    /// <summary>阴影贴图尺寸，运行端还会按设备能力限制。</summary>
    public int ShadowMapSize { get; set; } = 1024;
    /// <summary>阴影偏移。</summary>
    public double ShadowBias { get; set; } = -0.0002;
    /// <summary>阴影法线偏移。</summary>
    public double ShadowNormalBias { get; set; } = 0.02;
    /// <summary>软阴影采样半径。</summary>
    public double ShadowRadius { get; set; } = 4;
    /// <summary>阴影强度，0 到 1。</summary>
    public double ShadowIntensity { get; set; } = 1;
    /// <summary>方向光阴影相机覆盖范围的边长，场景单位。</summary>
    public double ShadowCoverage { get; set; } = 24;
    /// <summary>阴影覆盖中心模式：Auto 跟随当前角色阵容，Manual 使用显式坐标。</summary>
    public string ShadowCenterMode { get; set; } = "Auto";
    /// <summary>手动阴影覆盖中心，场景世界坐标。</summary>
    public double[] ShadowCenter { get; set; } = [0, 1, 0];
    /// <summary>阴影相机近裁剪距离。</summary>
    public double ShadowNear { get; set; } = 0.1;
    /// <summary>阴影相机远裁剪距离。</summary>
    public double ShadowFar { get; set; } = 500;
    /// <summary>场景雾效类型：None、Linear 或 Exponential。</summary>
    public string FogMode { get; set; } = "None";
    /// <summary>雾颜色。</summary>
    public string FogColor { get; set; } = "#808080";
    /// <summary>线性雾起始距离。</summary>
    public double FogNear { get; set; } = 10;
    /// <summary>线性雾结束距离。</summary>
    public double FogFar { get; set; } = 100;
    /// <summary>指数雾密度。</summary>
    public double FogDensity { get; set; } = 0.01;
    /// <summary>Three.js 色调映射名称。</summary>
    public string ToneMapping { get; set; } = "ACESFilmic";
    /// <summary>渲染曝光倍率。</summary>
    public double Exposure { get; set; } = 1;
    /// <summary>线性空间对比度倍率。</summary>
    public double Contrast { get; set; } = 1;
    /// <summary>线性空间饱和度倍率。</summary>
    public double Saturation { get; set; } = 1;
    /// <summary>色温偏移，-1 偏冷，+1 偏暖。</summary>
    public double ColorTemperature { get; set; }
    /// <summary>色调环绕偏移，-0.5 到 +0.5 表示色相旋转的半圈范围。</summary>
    public double HueShift { get; set; }
    /// <summary>是否启用暗角。</summary>
    public bool VignetteEnabled { get; set; }
    /// <summary>暗角强度。</summary>
    public double VignetteStrength { get; set; } = 0.25;
    /// <summary>暗角影响范围，值越小越早进入暗角。</summary>
    public double VignetteRadius { get; set; } = 0.45;
    /// <summary>暗角边缘柔和度。</summary>
    public double VignetteSoftness { get; set; } = 0.42;
    /// <summary>是否启用 Bloom。</summary>
    public bool BloomEnabled { get; set; }
    /// <summary>Bloom 强度。</summary>
    public double BloomStrength { get; set; } = 0.25;
    /// <summary>Bloom 阈值。</summary>
    public double BloomThreshold { get; set; } = 1;
    /// <summary>Bloom 扩散半径。</summary>
    public double BloomRadius { get; set; } = 0.4;
    /// <summary>是否启用 GTAO 环境遮蔽。</summary>
    public bool AoEnabled { get; set; }
    /// <summary>GTAO 混合强度。</summary>
    public double AoIntensity { get; set; } = 1;
    /// <summary>GTAO 采样半径。</summary>
    public double AoRadius { get; set; } = 0.5;
    /// <summary>是否启用景深；透明背景时客户端自动停用以保留 Alpha。</summary>
    public bool DofEnabled { get; set; }
    /// <summary>景深焦点距离，单位为场景单位。</summary>
    public double DofFocusDistance { get; set; } = 8;
    /// <summary>景深光圈系数。</summary>
    public double DofAperture { get; set; } = 0.0001;
    /// <summary>景深最大模糊程度。</summary>
    public double DofMaxBlur { get; set; } = 0.01;
    /// <summary>是否跟随指定角色槽位自动对焦。</summary>
    public bool DofAutoFocus { get; set; }
    /// <summary>景深焦点模式；Manual、ShotTarget、Survivors、Lineup、Slot 或 CustomPoint。</summary>
    public string DofFocusMode { get; set; } = "Manual";
    /// <summary>自动对焦角色槽位，空值表示使用当前焦点距离。</summary>
    public int? DofFocusSlot { get; set; }
    /// <summary>自定义空间焦点。</summary>
    public double[] DofFocusPoint { get; set; } = [0, 1, 0];
}

/// <summary>一个软件自定义 Three.js 光源。</summary>
public sealed class Scene3DLightSettings
{
    /// <summary>稳定标识。</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    /// <summary>显示名称。</summary>
    public string Name { get; set; } = "Light";
    /// <summary>Ambient、Hemisphere、Directional、Point 或 Spot。</summary>
    public string Type { get; set; } = "Directional";
    /// <summary>是否启用。</summary>
    public bool Enabled { get; set; } = true;
    /// <summary>颜色。</summary>
    public string Color { get; set; } = "#ffffff";
    /// <summary>半球光地面颜色；其他光源忽略该值。</summary>
    public string GroundColor { get; set; } = "#444444";
    /// <summary>Three.js 光源强度。</summary>
    public double Intensity { get; set; } = 1;
    /// <summary>场景位置。</summary>
    public double[] Position { get; set; } = [5, 8, 5];
    /// <summary>目标点。</summary>
    public double[] Target { get; set; } = [0, 0, 0];
    /// <summary>光照距离。</summary>
    public double Distance { get; set; }
    /// <summary>衰减系数。</summary>
    public double Decay { get; set; } = 2;
    /// <summary>Spot 光锥角度（度）。</summary>
    public double Angle { get; set; } = 30;
    /// <summary>Spot 光锥边缘过渡。</summary>
    public double Penumbra { get; set; } = 0.2;
    /// <summary>该灯是否参与阴影投射。</summary>
    public bool CastShadow { get; set; }
}

/// <summary>保存的整体环境美术预设，不包含设备质量配置和外部天空资源。</summary>
public sealed class Scene3DEnvironmentPreset
{
    /// <summary>稳定标识。</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    /// <summary>用户可读名称。</summary>
    public string Name { get; set; } = "Environment";
    /// <summary>预设渲染美术参数。</summary>
    public Scene3DRenderSettings Rendering { get; set; } = new();
    /// <summary>预设的兼容布光参数。</summary>
    public Scene3DLightingSettings Lighting { get; set; } = new();
}
