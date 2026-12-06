using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using Numerics = System.Numerics;

namespace neo_bpsys_wpf.Services.Scene3D;

/// <summary>
/// 角色待机动画运行时。
/// 在 UI 线程按帧做 CPU 蒙皮，写入本身持有的可写网格；
/// 归一化方式与静态角色一致（1.7 高、脚底 y=0、自动扶正 Z-up 模型）。
/// </summary>
public sealed class SkinnedCharacterRuntime
{
    private const double TargetHeight = 1.7;

    private readonly GltfSkinnedModelData _data;
    private readonly Numerics.Matrix4x4[][] _meshJointMatrices;
    private readonly bool[] _meshHidden;
    private readonly Numerics.Vector3[] _translations;
    private readonly Numerics.Quaternion[] _rotations;
    private readonly Numerics.Vector3[] _scales;
    private readonly Numerics.Matrix4x4[] _globals;
    private readonly bool[] _globalReady;
    private readonly MeshGeometry3D[] _geometries;
    private readonly Point3D[][] _pointBuffers;
    private readonly Vector3D[][] _normalBuffers;
    private readonly bool[] _normalsReady;
    private readonly bool[] _normalPending;
    private readonly Numerics.Matrix4x4 _normalize;
    private readonly Numerics.Matrix4x4 _normalizeRotation;
    private readonly float _duration;
    private readonly bool _hasAnimation;
    private readonly string _roleDir;
    private int _skinFrame;

    private SkinnedCharacterRuntime(GltfSkinnedModelData data, string roleDir)
    {
        _data = data;
        _roleDir = roleDir;
        var nodeCount = data.Nodes.Count;
        var meshCount = data.Meshes.Count;

        _translations = new Numerics.Vector3[nodeCount];
        _rotations = new Numerics.Quaternion[nodeCount];
        _scales = new Numerics.Vector3[nodeCount];
        _globals = new Numerics.Matrix4x4[nodeCount];
        _globalReady = new bool[nodeCount];
        _meshJointMatrices = new Numerics.Matrix4x4[meshCount][];
        _meshHidden = new bool[meshCount];

        _geometries = new MeshGeometry3D[meshCount];
        _pointBuffers = new Point3D[meshCount][];
        _normalBuffers = new Vector3D[meshCount][];
        _normalsReady = new bool[meshCount];
        _normalPending = new bool[meshCount];

        for (var meshIndex = 0; meshIndex < meshCount; meshIndex++)
        {
            var mesh = data.Meshes[meshIndex];
            var skin = mesh.SkinIndex >= 0 && mesh.SkinIndex < data.Skins.Count
                ? data.Skins[mesh.SkinIndex]
                : null;
            _meshJointMatrices[meshIndex] = skin == null
                ? []
                : new Numerics.Matrix4x4[skin.JointNodes.Length];
            var vertexCount = mesh.Positions.Length / 3;
            _pointBuffers[meshIndex] = new Point3D[vertexCount];
            _normalBuffers[meshIndex] = mesh.Normals.Length >= vertexCount * 3
                ? new Vector3D[vertexCount]
                : [];

            // 每帧整块替换集合（单次变更通知），避免逐顶点赋值产生海量通知阻塞 UI 线程。
            var geometry = new MeshGeometry3D
            {
                TriangleIndices = new Int32Collection(mesh.Indices)
            };
            if (mesh.TexCoords.Length >= vertexCount * 2)
            {
                var uvs = new PointCollection(vertexCount);
                for (var i = 0; i < vertexCount; i++)
                    uvs.Add(GltfParser.WrapTextureCoordinate(
                        mesh.TexCoords[i * 2], mesh.TexCoords[i * 2 + 1]));
                geometry.TextureCoordinates = uvs;
            }

            _geometries[meshIndex] = geometry;
        }

        // 用节点默认姿态（标准蒙皮即绑定姿态）确定轮廓、隐藏错位道具并归一化。
        _duration = data.Animation?.Duration ?? 0;
        BuildPose(0, animate: false);
        UpdateSkinMatrices();
        ResolveHiddenMeshes();
        var (min, max) = ComputeBounds();

        // 大裙摆、尾巴、技能道具会让整体包围盒的高度轴失真，个别模型需要按角色修正。
        var rotateUpAxis = !AlreadyYUpRoles.Contains(_roleDir) &&
                           (max.Z - min.Z) > (max.Y - min.Y) * 1.05 &&
                           (max.Z - min.Z) > (max.X - min.X);
        var rotate = rotateUpAxis
            ? Numerics.Matrix4x4.CreateRotationX(-MathF.PI / 2)
            : Numerics.Matrix4x4.Identity;
        _normalize = BuildNormalize(min, max, rotate);
        _normalizeRotation = rotate;

        _hasAnimation = _duration > 1e-6f;
        // 极个别模型动画数据异常（蒙皮顶点出现 NaN/Inf），退回静态绑定姿态避免花屏。
        if (_hasAnimation && !HasFiniteAnimatedFrames()) _hasAnimation = false;

        // 隐藏判定基于绑定姿态；个别模型在绑定姿态下部件看似散开，动画时实际组装在一起。
        // 这里在动画姿态复核，仅取消隐藏「动画时已归位」的网格，从不新增隐藏。
        if (_hasAnimation) UnHideWellPlacedMeshes();

        // 用实际会显示的姿态（动画采样帧包围盒的并集）重算归一化，
        // 让绑定姿态与动画姿态不一致的模型也能居中、脚底落地。
        if (_hasAnimation)
        {
            var (displayedMin, displayedMax) = ComputeDisplayedBounds();
            if (IsFinite(displayedMin) && IsFinite(displayedMax) &&
                (displayedMax - displayedMin).LengthSquared() > 1e-12f)
            {
                _normalize = BuildNormalize(displayedMin, displayedMax, _normalizeRotation);
            }
        }

        if (_hasAnimation)
        {
            Update(0);
        }
        else
        {
            BuildPose(0, animate: false);
            UpdateSkinMatrices();
            SkinAllMeshes();
        }

        Parts = BuildParts();
    }

    /// <summary>可渲染部件；网格会随动画逐帧更新。</summary>
    public IReadOnlyList<Scene3DCharacterPart> Parts { get; }

    /// <summary>尝试为模型创建动画运行时；没有可用动画时返回 <see langword="null"/>。</summary>
    /// <param name="data">已解析的蒙皮模型。</param>
    /// <param name="roleDir">角色模型目录名（用于个别模型的姿态修正）。</param>
    public static SkinnedCharacterRuntime? TryCreate(GltfSkinnedModelData? data, string roleDir = "")
    {
        if (data?.Animation == null || data.Meshes.Count == 0 || data.Skins.Count == 0) return null;
        try
        {
            var runtime = new SkinnedCharacterRuntime(data, roleDir);
            return HasFiniteGeometry(runtime) ? runtime : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static bool HasFiniteGeometry(SkinnedCharacterRuntime runtime)
    {
        foreach (var part in runtime.Parts)
        {
            foreach (var point in part.Geometry.Positions)
            {
                if (!double.IsFinite(point.X) || !double.IsFinite(point.Y) || !double.IsFinite(point.Z))
                    return false;
            }
        }
        return true;
    }

    /// <summary>按全局时间更新一次网格顶点（循环播放待机动画）。</summary>
    /// <param name="seconds">开始的累计秒数。</param>
    public void Update(double seconds)
    {
        ComputePose(seconds);
        ApplyPose();
    }

    /// <summary>
    /// 在线程池计算一帧顶点：只读共享数据、只写本地缓冲，不触碰任何 WPF 对象，
    /// 因此可以安全地在后台线程执行，避免与相机动画抢占 UI 线程。
    /// </summary>
    public void ComputePose(double seconds)
    {
        if (!_hasAnimation) return;
        _skinFrame++;

        var animation = _data.Animation;
        if (animation == null) return;

        var time = _duration > 1e-6f ? (float)(seconds % _duration) : 0f;
        BuildPose(time, animate: true);
        UpdateSkinMatrices();

        for (var meshIndex = 0; meshIndex < _data.Meshes.Count; meshIndex++)
            if (!_meshHidden[meshIndex]) ComputeMeshVertices(meshIndex);
    }

    /// <summary>在 UI 线程把本地缓冲提交给 WPF 几何（每个网格一次变更通知）。</summary>
    public void ApplyPose()
    {
        for (var meshIndex = 0; meshIndex < _data.Meshes.Count; meshIndex++)
        {
            if (_meshHidden[meshIndex]) continue;

            _geometries[meshIndex].Positions = new Point3DCollection(_pointBuffers[meshIndex]);
            if (!_normalPending[meshIndex]) continue;

            _geometries[meshIndex].Normals = new Vector3DCollection(_normalBuffers[meshIndex]);
            _normalPending[meshIndex] = false;
            _normalsReady[meshIndex] = true;
        }
    }

    /// <summary>把网格恢复为动画首帧姿态（动画不可安全使用时作为静态显示）。</summary>
    private void SkinAllMeshes()
    {
        for (var meshIndex = 0; meshIndex < _data.Meshes.Count; meshIndex++)
            if (!_meshHidden[meshIndex]) ComputeMeshVertices(meshIndex);
        ApplyPose();
    }

    /// <summary>采样动画若干帧，确认所有可见网格的蒙皮顶点都是有限值。</summary>
    private bool HasFiniteAnimatedFrames()
    {
        float[] samples = [0.0f, 0.25f, 0.5f, 0.75f, 1.0f];
        var finite = true;
        foreach (var fraction in samples)
        {
            BuildPose(_duration * fraction, animate: true);
            UpdateSkinMatrices();
            for (var meshIndex = 0; meshIndex < _data.Meshes.Count && finite; meshIndex++)
            {
                if (_meshHidden[meshIndex]) continue;
                var mesh = _data.Meshes[meshIndex];
                var matrices = _meshJointMatrices[meshIndex];
                var count = mesh.Positions.Length / 3;
                for (var i = 0; i < count; i++)
                {
                    var point = SkinPoint(mesh, matrices, i);
                    if (!IsFinite(point)) { finite = false; break; }
                }
            }
            if (!finite) break;
        }

        BuildPose(0, animate: false);
        UpdateSkinMatrices();
        return finite;
    }

    private void BuildPose(float time, bool animate)    {
        var nodes = _data.Nodes;
        for (var i = 0; i < nodes.Count; i++)
        {
            _translations[i] = nodes[i].Translation;
            _rotations[i] = nodes[i].Rotation;
            _scales[i] = nodes[i].Scale;
        }

        if (animate && _data.Animation != null)
        {
            foreach (var channel in _data.Animation.Channels)
                ApplyChannel(channel, time);
        }

        Array.Clear(_globalReady);
        for (var i = 0; i < nodes.Count; i++)
            GetGlobal(i);
    }

    private Numerics.Matrix4x4 GetGlobal(int index)
    {
        if (_globalReady[index]) return _globals[index];

        var local = Numerics.Matrix4x4.CreateScale(_scales[index]) *
                    Numerics.Matrix4x4.CreateFromQuaternion(_rotations[index]) *
                    Numerics.Matrix4x4.CreateTranslation(_translations[index]);
        var parent = _data.Nodes[index].Parent;
        var global = parent >= 0 ? local * GetGlobal(parent) : local;
        _globals[index] = global;
        _globalReady[index] = true;
        return global;
    }

    private void UpdateSkinMatrices()
    {
        for (var meshIndex = 0; meshIndex < _data.Meshes.Count; meshIndex++)
        {
            var mesh = _data.Meshes[meshIndex];
            if (mesh.SkinIndex < 0 || mesh.SkinIndex >= _data.Skins.Count) continue;
            var skin = _data.Skins[mesh.SkinIndex];
            var target = _meshJointMatrices[meshIndex];
            if (skin.JointNodes.Length == 0) continue;

            for (var j = 0; j < skin.JointNodes.Length; j++)
            {
                var global = GetGlobalSafe(skin.JointNodes[j]);
                var bind = skin.InverseBindMatrices.Length > j
                    ? skin.InverseBindMatrices[j]
                    : Numerics.Matrix4x4.Identity;
                // 标准 glTF 蒙皮：关节矩阵 = 逆绑定矩阵 × 关节全局变换。
                target[j] = bind * global;
            }
        }
    }

    private Numerics.Matrix4x4 GetGlobalSafe(int node) =>
        node >= 0 && node < _globals.Length
            ? _globals[node]
            : Numerics.Matrix4x4.Identity;

    /// <summary>顶点数最多的蒙皮网格通常就是主体（躯干/四肢）。</summary>
    private int FindBodyMesh()
    {
        var body = -1;
        var maxVertices = 0;
        for (var meshIndex = 0; meshIndex < _data.Meshes.Count; meshIndex++)
        {
            var mesh = _data.Meshes[meshIndex];
            if (mesh.SkinIndex < 0) continue;
            var count = mesh.Positions.Length / 3;
            if (count <= maxVertices) continue;
            maxVertices = count;
            body = meshIndex;
        }

        return body;
    }

    /// <summary>隐藏远离主体、无法正确落位的道具网格（错位的手持物/装饰）。</summary>
    private void ResolveHiddenMeshes()
    {
        var body = FindBodyMesh();
        if (body < 0) return;

        var (bodyMin, bodyMax) = MeasureMeshBounds(body);
        if (!IsFinite(bodyMin) || !IsFinite(bodyMax)) return;
        var bodyCenter = (bodyMin + bodyMax) * 0.5f;
        var bodyDiagonal = Math.Max(1e-3f, (bodyMax - bodyMin).Length());

        for (var meshIndex = 0; meshIndex < _data.Meshes.Count; meshIndex++)
        {
            if (meshIndex == body) continue;
            var (min, max) = MeasureMeshBounds(meshIndex);
            if (!IsFinite(min) || !IsFinite(max))
            {
                _meshHidden[meshIndex] = true;
                continue;
            }

            var center = (min + max) * 0.5f;
            _meshHidden[meshIndex] = (center - bodyCenter).Length() > bodyDiagonal * 2f;
        }
    }

    /// <summary>
    /// 在动画中段姿态复核隐藏列表：把「静止姿态下看似远离主体、动画时实际已归位」的网格取消隐藏。
    /// 仅取消隐藏、从不新增隐藏，避免影响其它模型已正确隐藏的错位道具。
    /// </summary>
    private void UnHideWellPlacedMeshes()
    {
        BuildPose(_duration * 0.5f, animate: true);
        UpdateSkinMatrices();

        var body = FindBodyMesh();
        if (body >= 0)
        {
            var (bodyMin, bodyMax) = MeasureMeshBounds(body);
            if (IsFinite(bodyMin) && IsFinite(bodyMax))
            {
                var bodyCenter = (bodyMin + bodyMax) * 0.5f;
                var bodyDiagonal = Math.Max(1e-3f, (bodyMax - bodyMin).Length());
                var limit = bodyDiagonal * 2f;
                for (var meshIndex = 0; meshIndex < _data.Meshes.Count; meshIndex++)
                {
                    if (!_meshHidden[meshIndex]) continue;
                    var (min, max) = MeasureMeshBounds(meshIndex);
                    if (!IsFinite(min) || !IsFinite(max)) continue;
                    var center = (min + max) * 0.5f;
                    if ((center - bodyCenter).Length() <= limit)
                        _meshHidden[meshIndex] = false;
                }
            }
        }

        // 恢复默认姿态，后续首帧蒙皮以此为基准。
        BuildPose(0, animate: false);
        UpdateSkinMatrices();
    }

    /// <summary>按最终隐藏列表组装可渲染部件。</summary>
    private IReadOnlyList<Scene3DCharacterPart> BuildParts()
    {
        var list = new List<Scene3DCharacterPart>(_meshHidden.Length);
        for (var meshIndex = 0; meshIndex < _meshHidden.Length; meshIndex++)
        {
            if (_meshHidden[meshIndex]) continue;
            list.Add(new Scene3DCharacterPart(_geometries[meshIndex], _data.Meshes[meshIndex].Material));
        }

        return list.AsReadOnly();
    }

    private static bool IsFinite(Numerics.Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

    private (Numerics.Vector3 Min, Numerics.Vector3 Max) MeasureMeshBounds(int meshIndex)
    {
        var mesh = _data.Meshes[meshIndex];
        var matrices = _meshJointMatrices[meshIndex];
        var count = mesh.Positions.Length / 3;
        var min = new Numerics.Vector3(float.MaxValue);
        var max = new Numerics.Vector3(float.MinValue);
        for (var i = 0; i < count; i++)
        {
            var point = SkinPoint(mesh, matrices, i);
            min = Numerics.Vector3.Min(min, point);
            max = Numerics.Vector3.Max(max, point);
        }

        return (min, max);
    }

    private void ApplyChannel(GltfAnimationChannel channel, float time)
    {
        var nodes = _data.Nodes;
        if (channel.NodeIndex < 0 || channel.NodeIndex >= nodes.Count) return;

        var times = channel.Times;
        var count = times.Length;
        var components = channel.Path == GltfAnimationPath.Rotation ? 4 : 3;
        if (count == 0 || channel.Values.Length < count * components) return;

        int index;
        if (time <= times[0])
        {
            index = 0;
        }
        else if (time >= times[count - 1])
        {
            index = count - 1;
        }
        else
        {
            var low = 0;
            var high = count - 1;
            while (low + 1 < high)
            {
                var middle = (low + high) / 2;
                if (times[middle] <= time) low = middle;
                else high = middle;
            }
            index = low;
        }

        var blend = 0f;
        if (!channel.Step && index < count - 1)
        {
            var span = times[index + 1] - times[index];
            if (span > 1e-6f) blend = Math.Clamp((time - times[index]) / span, 0f, 1f);
        }

        var values = channel.Values;
        var current = index * components;
        var next = Math.Min(index + 1, count - 1) * components;
        var node = channel.NodeIndex;

        switch (channel.Path)
        {
            case GltfAnimationPath.Translation:
                _translations[node] = Numerics.Vector3.Lerp(
                    new Numerics.Vector3(values[current], values[current + 1], values[current + 2]),
                    new Numerics.Vector3(values[next], values[next + 1], values[next + 2]),
                    blend);
                break;
            case GltfAnimationPath.Scale:
                _scales[node] = Numerics.Vector3.Lerp(
                    new Numerics.Vector3(values[current], values[current + 1], values[current + 2]),
                    new Numerics.Vector3(values[next], values[next + 1], values[next + 2]),
                    blend);
                break;
            case GltfAnimationPath.Rotation:
                var rotation = Numerics.Quaternion.Slerp(
                    new Numerics.Quaternion(values[current], values[current + 1],
                        values[current + 2], values[current + 3]),
                    new Numerics.Quaternion(values[next], values[next + 1],
                        values[next + 2], values[next + 3]),
                    blend);
                // 个别模型存在长度为 0 的四元数，归一化会产生 NaN，直接忽略该帧。
                if (rotation.LengthSquared() > 1e-12f)
                    _rotations[node] = Numerics.Quaternion.Normalize(rotation);
                break;
        }
    }

    private (Numerics.Vector3 Min, Numerics.Vector3 Max) ComputeBounds()
    {
        var min = new Numerics.Vector3(float.MaxValue);
        var max = new Numerics.Vector3(float.MinValue);

        for (var meshIndex = 0; meshIndex < _data.Meshes.Count; meshIndex++)
        {
            // 已隐藏的错位道具不参与“脚底对齐 / 身高归一化”。
            if (_meshHidden[meshIndex]) continue;
            var (meshMin, meshMax) = MeasureMeshBounds(meshIndex);
            if (!IsFinite(meshMin) || !IsFinite(meshMax)) continue;
            min = Numerics.Vector3.Min(min, meshMin);
            max = Numerics.Vector3.Max(max, meshMax);
        }

        return (min, max);
    }

    /// <summary>
    /// 动画里已经完成 Z-up → Y-up 转换的模型：其待机姿态本身是直立的，
    /// 但绑定姿态包围盒仍呈 Z 轴更高，按包围盒再旋转会让角色躺倒 / 前倾。
    /// </summary>
    private static readonly HashSet<string> AlreadyYUpRoles = new(StringComparer.OrdinalIgnoreCase)
    {
        "mengzhinvwu", // 梦之女巫
        "xuanxiao",    // 喧嚣
        "zahuoshang"   // 杂货商
    };

    /// <summary>由模型空间包围盒构造归一化矩阵：按 up 轴旋转、居中、脚底对齐 y=0、缩放到目标身高。</summary>
    private Numerics.Matrix4x4 BuildNormalize(Numerics.Vector3 min, Numerics.Vector3 max, Numerics.Matrix4x4 rotate)
    {
        var rotateUpAxis = !rotate.Equals(Numerics.Matrix4x4.Identity);
        double rotatedMinY = rotateUpAxis ? min.Z : min.Y;
        double rotatedMaxY = rotateUpAxis ? max.Z : max.Y;
        double rotatedMinZ = rotateUpAxis ? -max.Y : min.Z;
        double rotatedMaxZ = rotateUpAxis ? -min.Y : max.Z;

        var centerX = (min.X + max.X) / 2;
        var centerZ = (rotatedMinZ + rotatedMaxZ) / 2;
        var height = rotatedMaxY - rotatedMinY;
        var scale = height > 1e-6 ? TargetHeight / height : 1.0;

        return rotate *
               Numerics.Matrix4x4.CreateTranslation(
                   (float)-centerX, (float)-rotatedMinY, (float)-centerZ) *
               Numerics.Matrix4x4.CreateScale((float)scale);
    }

    /// <summary>用选定公式采样动画若干帧，返回可见网格顶点在模型空间的并集包围盒。</summary>
    private (Numerics.Vector3 Min, Numerics.Vector3 Max) ComputeDisplayedBounds()
    {
        var min = new Numerics.Vector3(float.MaxValue);
        var max = new Numerics.Vector3(float.MinValue);
        float[] samples = [0f, 0.25f, 0.5f, 0.75f];
        foreach (var fraction in samples)
        {
            BuildPose(_duration * fraction, animate: true);
            UpdateSkinMatrices();
            for (var meshIndex = 0; meshIndex < _data.Meshes.Count; meshIndex++)
            {
                if (_meshHidden[meshIndex]) continue;
                var (meshMin, meshMax) = MeasureMeshBounds(meshIndex);
                if (!IsFinite(meshMin) || !IsFinite(meshMax)) continue;
                min = Numerics.Vector3.Min(min, meshMin);
                max = Numerics.Vector3.Max(max, meshMax);
            }
        }

        // 恢复默认姿态，后续首帧蒙皮以此为基准。
        BuildPose(0, animate: false);
        UpdateSkinMatrices();

        if (min.X > max.X) return (Numerics.Vector3.Zero, Numerics.Vector3.Zero);
        return (min, max);
    }

    private Numerics.Vector3 SkinPoint(
        GltfSkinnedMeshData mesh,
        Numerics.Matrix4x4[] matrices,
        int vertexIndex)
    {
        var matrix = ResolveVertexMatrix(mesh, matrices, vertexIndex);
        return Numerics.Vector3.Transform(
            new Numerics.Vector3(
                mesh.Positions[vertexIndex * 3],
                mesh.Positions[vertexIndex * 3 + 1],
                mesh.Positions[vertexIndex * 3 + 2]),
            matrix);
    }

    /// <summary>
    /// 计算顶点变换：蒙皮网格按关节权重混合；非蒙皮道具网格直接跟随其所在节点。
    /// </summary>
    private Numerics.Matrix4x4 ResolveVertexMatrix(
        GltfSkinnedMeshData mesh,
        Numerics.Matrix4x4[] matrices,
        int vertexIndex)
    {
        if (mesh.SkinIndex < 0) return GetGlobalSafe(mesh.NodeIndex);

        var matrix = default(Numerics.Matrix4x4);
        var baseIndex = vertexIndex * 4;
        for (var k = 0; k < 4; k++)
        {
            var weight = mesh.Weights[baseIndex + k];
            if (weight <= 0.0001f) continue;
            var joint = mesh.Joints[baseIndex + k];
            if (joint < 0 || joint >= matrices.Length) continue;
            matrix += matrices[joint] * weight;
        }

        if (matrix.Equals(default(Numerics.Matrix4x4))) matrix = Numerics.Matrix4x4.Identity;
        return matrix;
    }

    private void ComputeMeshVertices(int meshIndex)
    {
        var mesh = _data.Meshes[meshIndex];
        var matrices = _meshJointMatrices[meshIndex];
        var points = _pointBuffers[meshIndex];
        var normals = _normalBuffers[meshIndex];
        var hasNormals = normals.Length == points.Length && mesh.Normals.Length >= points.Length * 3;
        // 待机动画幅度很小，法线隔帧更新即可；省下的一半计算用于保证 60fps。
        var updateNormals = hasNormals && (!_normalsReady[meshIndex] || (_skinFrame & 1) == 0);
        _normalPending[meshIndex] = updateNormals;

        for (var i = 0; i < points.Length; i++)
        {
            var matrix = ResolveVertexMatrix(mesh, matrices, i);

            var point = Numerics.Vector3.Transform(
                new Numerics.Vector3(
                    mesh.Positions[i * 3],
                    mesh.Positions[i * 3 + 1],
                    mesh.Positions[i * 3 + 2]),
                matrix);
            point = Numerics.Vector3.Transform(point, _normalize);
            points[i] = new Point3D(point.X, point.Y, point.Z);

            if (!updateNormals) continue;
            var normal = Numerics.Vector3.TransformNormal(
                new Numerics.Vector3(
                    mesh.Normals[i * 3],
                    mesh.Normals[i * 3 + 1],
                    mesh.Normals[i * 3 + 2]),
                matrix);
            if (normal.LengthSquared() > 1e-12f) normal = Numerics.Vector3.Normalize(normal);
            normal = Numerics.Vector3.TransformNormal(normal, _normalizeRotation);
            normals[i] = new Vector3D(normal.X, normal.Y, normal.Z);
        }
    }
}
