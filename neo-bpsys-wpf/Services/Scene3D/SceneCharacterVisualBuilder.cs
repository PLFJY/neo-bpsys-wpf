using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace neo_bpsys_wpf.Services.Scene3D;

/// <summary>
/// 角色阵容可视对象构建器。
/// 工作台与前台输出窗口各自构建 <see cref="Model3DGroup"/>，共享已冻结的网格与材质。
/// </summary>
public static class SceneCharacterVisualBuilder
{
    private static readonly Material SurvivorMaterial =
        SceneStageBuilder.CreateCharacterMaterial(Color.FromRgb(0xFF, 0x7F, 0x24), Color.FromRgb(0xDD, 0x6F, 0x1F));

    private static readonly Material SurvivorBackMaterial =
        SceneStageBuilder.CreateCharacterMaterial(Color.FromRgb(0xDD, 0x6F, 0x1F), Color.FromRgb(0xFF, 0x7F, 0x24));

    private static readonly Material HunterMaterial =
        SceneStageBuilder.CreateCharacterMaterial(Color.FromRgb(0xE0, 0x52, 0x3C), Color.FromRgb(0xB3, 0x3A, 0x2A));

    private static readonly Material HunterBackMaterial =
        SceneStageBuilder.CreateCharacterMaterial(Color.FromRgb(0xB3, 0x3A, 0x2A), Color.FromRgb(0xE0, 0x52, 0x3C));

    /// <summary>
    /// 为槽位创建一个可渲染的模型组，并输出其变换组以便后续原位更新。
    /// </summary>
    /// <param name="state">槽位状态。</param>
    /// <param name="transform">槽位的变换组。</param>
    /// <returns>包含该槽位全部网格的模型组。</returns>
    public static Model3DGroup CreateSlotVisual(
        Scene3DCharacterSlotState state,
        out Transform3DGroup transform)
    {
        // 顺序必须是“缩放 → 旋转 → 平移”：先让模型在原点就位，再移动到槽位；
        // 若先平移，槽位偏移会被后续旋转带偏。
        transform = new Transform3DGroup();
        transform.Children.Add(new ScaleTransform3D(1, 1, 1));
        transform.Children.Add(new RotateTransform3D(new AxisAngleRotation3D(new Vector3D(0, 1, 0), 0)));
        transform.Children.Add(new TranslateTransform3D());

        var group = new Model3DGroup { Transform = transform };
        var isHunter = state.Slot == Scene3DCharacterSlot.Hunter;
        var material = isHunter ? HunterMaterial : SurvivorMaterial;
        var backMaterial = isHunter ? HunterBackMaterial : SurvivorBackMaterial;

        foreach (var part in state.Skinned?.Parts ?? state.Parts)
        {
            group.Children.Add(new GeometryModel3D
            {
                Geometry = part.Geometry,
                Material = part.Material ?? material,
                BackMaterial = part.Material ?? backMaterial
            });
        }

        ApplyTransform(transform, state);
        return group;
    }

    /// <summary>把槽位状态写入已有变换组，避免重建可视对象。</summary>
    /// <param name="transform">目标变换组。</param>
    /// <param name="state">槽位状态。</param>
    public static void ApplyTransform(Transform3DGroup transform, Scene3DCharacterSlotState state)
    {
        if (transform.Children.Count < 3) return;

        var scale = (ScaleTransform3D)transform.Children[0];
        scale.ScaleX = state.Scale;
        scale.ScaleY = state.Scale;
        scale.ScaleZ = state.Scale;

        var rotate = (RotateTransform3D)transform.Children[1];
        if (rotate.Rotation is AxisAngleRotation3D axis) axis.Angle = state.Yaw + state.ModelYawOffset;

        var translate = (TranslateTransform3D)transform.Children[2];
        translate.OffsetX = state.OffsetX;
        translate.OffsetY = state.OffsetY;
        translate.OffsetZ = state.OffsetZ;
    }
}
