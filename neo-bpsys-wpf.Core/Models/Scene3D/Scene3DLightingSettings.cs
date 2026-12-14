namespace neo_bpsys_wpf.Core.Models.Scene3D;

/// <summary>
/// 3D 场景灯光设置。
/// 各强度为倍率（1 = 默认亮度），色温用于整体调节主光冷暖。
/// </summary>
public class Scene3DLightingSettings
{
    /// <summary>环境光强度。</summary>
    public double Ambient { get; set; } = 0.72;

    /// <summary>主光强度。</summary>
    public double Key { get; set; } = 1.2;

    /// <summary>补光强度。</summary>
    public double Fill { get; set; } = 0.68;

    /// <summary>轮廓光强度。</summary>
    public double Rim { get; set; } = 1.25;

    /// <summary>舞台点光强度。</summary>
    public double Spot { get; set; } = 0.75;

    /// <summary>色温：-1 偏冷，0 默认，+1 偏暖。</summary>
    public double Warmth { get; set; } = -0.08;

    /// <summary>复制一份。</summary>
    public Scene3DLightingSettings Clone() => (Scene3DLightingSettings)MemberwiseClone();
}
