using System.Collections.Generic;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using Numerics = System.Numerics;

namespace neo_bpsys_wpf.Services.Scene3D;

/// <summary>动画通道作用的属性。</summary>
public enum GltfAnimationPath
{
    /// <summary>平移。</summary>
    Translation,
    /// <summary>旋转（四元数）。</summary>
    Rotation,
    /// <summary>缩放。</summary>
    Scale
}

/// <summary>单个 skin 的关节列表与逆绑定矩阵。</summary>
public sealed class GltfSkinData
{
    /// <summary>关节对应的节点索引。</summary>
    public int[] JointNodes { get; init; } = [];

    /// <summary>与 <see cref="JointNodes"/> 一一对应的逆绑定矩阵。</summary>
    public Numerics.Matrix4x4[] InverseBindMatrices { get; init; } = [];
}

/// <summary>骨架节点（局部 TRS + 父子关系）。</summary>
public sealed class GltfSkeletonNode
{
    /// <summary>节点名（仅用于调试）。</summary>
    public string Name { get; init; } = "";

    /// <summary>子节点索引。</summary>
    public int[] Children { get; init; } = [];

    /// <summary>父节点索引；根节点为 -1。</summary>
    public int Parent { get; set; } = -1;

    /// <summary>默认局部平移。</summary>
    public Numerics.Vector3 Translation { get; init; } = Numerics.Vector3.Zero;

    /// <summary>默认局部旋转。</summary>
    public Numerics.Quaternion Rotation { get; init; } = Numerics.Quaternion.Identity;

    /// <summary>默认局部缩放。</summary>
    public Numerics.Vector3 Scale { get; init; } = Numerics.Vector3.One;
}

/// <summary>单条动画通道：目标节点 + 关键帧时间/数值。</summary>
public sealed class GltfAnimationChannel
{
    /// <summary>目标节点索引。</summary>
    public int NodeIndex { get; init; }

    /// <summary>作用属性。</summary>
    public GltfAnimationPath Path { get; init; }

    /// <summary>关键帧时间（秒）。</summary>
    public float[] Times { get; init; } = [];

    /// <summary>关键帧数值：平移/缩放为 3 分量，旋转为 4 分量（x,y,z,w）。</summary>
    public float[] Values { get; init; } = [];

    /// <summary>是否为 STEP 插值。</summary>
    public bool Step { get; init; }
}

/// <summary>一条动画（待机动作）。</summary>
public sealed class GltfAnimationData
{
    /// <summary>动画名。</summary>
    public string Name { get; init; } = "";

    /// <summary>时长（秒）。</summary>
    public float Duration { get; init; }

    /// <summary>全部通道。</summary>
    public IReadOnlyList<GltfAnimationChannel> Channels { get; init; } = [];
}

/// <summary>带蒙皮权重的网格数据（绑定姿态，未做任何节点变换）。</summary>
public sealed class GltfSkinnedMeshData
{
    /// <summary>顶点坐标，每顶点 3 个分量。</summary>
    public float[] Positions { get; init; } = [];

    /// <summary>法线，每顶点 3 个分量；可能为空。</summary>
    public float[] Normals { get; init; } = [];

    /// <summary>UV，每顶点 2 个分量。</summary>
    public float[] TexCoords { get; init; } = [];

    /// <summary>三角形索引。</summary>
    public int[] Indices { get; init; } = [];

    /// <summary>每顶点 4 个关节索引（指向 skin 的 joints 顺序）。</summary>
    public int[] Joints { get; init; } = [];

    /// <summary>每顶点 4 个权重。</summary>
    public float[] Weights { get; init; } = [];

    /// <summary>网格所在节点索引。</summary>
    public int NodeIndex { get; init; }

    /// <summary>引用的 skin 索引。</summary>
    public int SkinIndex { get; init; }

    /// <summary>网格材质；未定义时为 <see langword="null"/>。</summary>
    public Material? Material { get; init; }
}

/// <summary>可蒙皮角色的完整数据：网格、骨架与待机动画。</summary>
public sealed class GltfSkinnedModelData
{
    /// <summary>全部蒙皮网格。</summary>
    public IReadOnlyList<GltfSkinnedMeshData> Meshes { get; init; } = [];

    /// <summary>全部 skin。</summary>
    public IReadOnlyList<GltfSkinData> Skins { get; init; } = [];

    /// <summary>骨架节点。</summary>
    public IReadOnlyList<GltfSkeletonNode> Nodes { get; init; } = [];

    /// <summary>待机动画；没有动画时为 <see langword="null"/>。</summary>
    public GltfAnimationData? Animation { get; init; }
}
