namespace neo_bpsys_wpf.Core.Models.Scene3D;

/// <summary>场景资源根节点的整体校准变换。</summary>
public sealed class Scene3DSceneTransformSettings
{
    /// <summary>场景在 X 轴上的平移。</summary>
    public double X { get; set; }
    /// <summary>场景在 Y 轴上的平移。</summary>
    public double Y { get; set; }
    /// <summary>场景在 Z 轴上的平移。</summary>
    public double Z { get; set; }
    /// <summary>场景绕 X 轴的旋转角度，单位为度。</summary>
    public double Pitch { get; set; }
    /// <summary>场景绕 Y 轴的旋转角度，单位为度。</summary>
    public double Yaw { get; set; }
    /// <summary>场景绕 Z 轴的旋转角度，单位为度。</summary>
    public double Roll { get; set; }
    /// <summary>场景的统一缩放倍率。</summary>
    public double Scale { get; set; } = 1;

    /// <summary>创建独立副本。</summary>
    /// <returns>设置副本。</returns>
    public Scene3DSceneTransformSettings Clone() => (Scene3DSceneTransformSettings)MemberwiseClone();
}
