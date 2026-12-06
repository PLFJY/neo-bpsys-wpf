using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using Numerics = System.Numerics;

namespace neo_bpsys_wpf.Services.Scene3D;

/// <summary>
/// GLTF 2.0 格式解析器（简化版，1145）
/// 读取 .gltf JSON 描述 + .bin 二进制数据，返回多个 MeshGeometry3D（每个 mesh 一个）
/// 支持 POSITION / NORMAL / TEXCOORD_0 / COLOR_0 / INDEX 访问器
/// 不处理 skin 蒙皮动画（WPF Media3D 本身不支持），但静态顶点位置完整可读
/// </summary>
public static class GltfParser
{
    /// <summary>单个 mesh 的加载结果。</summary>
    /// <param name="Geometry">三角网格。</param>
    /// <param name="Material">从基础色贴图或基础色因子创建的冻结材质；未定义时为 <see langword="null"/>。</param>
    public record MeshResult(MeshGeometry3D Geometry, Material? Material);

    /// <summary>场景加载结果，包含活动场景的节点实例及其实际引用的灯光。</summary>
    public record SceneLoadResult(IReadOnlyList<Scene3DPart> Parts, IReadOnlyList<Light> Lights);

    private static readonly MatrixTransform3D IdentityTransform = CreateIdentityTransform();

    /// <summary>从文件加载 GLTF 并返回所有 mesh，保持角色导入的原始几何与材质行为。</summary>
    public static List<MeshResult> Load(string gltfFilePath) => CreateContext(gltfFilePath).ReadAllMeshes();

    /// <summary>
    /// 加载带蒙皮和待机动画的角色数据。
    /// 模型没有 skin、JOINTS_0/WEIGHTS_0 或动画时返回 <see langword="null"/>。
    /// </summary>
    public static GltfSkinnedModelData? LoadSkinnedModel(string gltfFilePath) =>
        CreateContext(gltfFilePath).ReadSkinnedModel();

    /// <summary>加载活动 GLTF 场景，保留原材质、节点世界变换和 KHR_lights_punctual 灯光。</summary>
    public static SceneLoadResult LoadScene(string gltfFilePath)
    {
        var context = CreateContext(gltfFilePath);
        var document = context.Document;
        var parts = new List<Scene3DPart>();
        var lights = new List<Light>();

        if (!document.TryGetProperty("scenes", out var scenes) ||
            scenes.ValueKind != JsonValueKind.Array ||
            !document.TryGetProperty("nodes", out var nodes) ||
            nodes.ValueKind != JsonValueKind.Array)
        {
            foreach (var mesh in context.ReadAllMeshes())
                parts.Add(CreateScenePart(mesh, Numerics.Matrix4x4.Identity));
            return FreezeScene(parts, lights);
        }

        int sceneIndex = document.TryGetProperty("scene", out var sceneProperty)
            ? sceneProperty.GetInt32()
            : 0;
        if (sceneIndex < 0 || sceneIndex >= scenes.GetArrayLength()) sceneIndex = 0;

        var scene = scenes[sceneIndex];
        if (!scene.TryGetProperty("nodes", out var roots) || roots.ValueKind != JsonValueKind.Array)
            return FreezeScene(parts, lights);

        var punctualLights = GetPunctualLights(document);
        var recursionPath = new HashSet<int>();
        foreach (var root in roots.EnumerateArray())
            VisitNode(root.GetInt32(), Numerics.Matrix4x4.Identity, nodes, context, punctualLights,
                parts, lights, recursionPath);

        return FreezeScene(parts, lights);
    }

    private static GltfReadContext CreateContext(string gltfFilePath)
    {
        if (!File.Exists(gltfFilePath))
            throw new FileNotFoundException("GLTF 文件不存在", gltfFilePath);

        var fileBytes = File.ReadAllBytes(gltfFilePath);
        var (jsonText, glbBinChunk) = ReadGlbOrJson(fileBytes);
        var json = JsonSerializer.Deserialize<JsonElement>(jsonText,
            new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                AllowTrailingCommas = true,
                ReadCommentHandling = JsonCommentHandling.Skip
            });
        var baseDir = Path.GetDirectoryName(gltfFilePath)!;

        var buffers = new List<byte[]>();
        if (json.TryGetProperty("buffers", out var buffersElement) &&
            buffersElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var buffer in buffersElement.EnumerateArray())
            {
                var uri = buffer.TryGetProperty("uri", out var uriProp) ? uriProp.GetString() : null;
                if (string.IsNullOrEmpty(uri))
                {
                    // GLB 的 BIN 块对应第一个不带 uri 的 buffer。
                    buffers.Add(buffers.Count == 0 && glbBinChunk != null ? glbBinChunk : []);
                    continue;
                }

                if (uri.StartsWith("data:"))
                {
                    var commaIdx = uri.IndexOf(',');
                    buffers.Add(commaIdx >= 0
                        ? DecodeBase64(uri[(commaIdx + 1)..])
                        : []);
                }
                else
                {
                    var bufferPath = Path.Combine(baseDir, Uri.UnescapeDataString(uri));
                    buffers.Add(File.Exists(bufferPath) ? File.ReadAllBytes(bufferPath) : []);
                }
            }
        }

        return new GltfReadContext(json, buffers.ToArray(), baseDir);
    }

    /// <summary>
    /// 读取 .gltf（JSON 文本）或 .glb（二进制容器，部分模型导出后仍使用 .gltf 扩展名）。
    /// GLB 返回 JSON 块文本与 BIN 块字节。
    /// </summary>
    private static (string Json, byte[]? Bin) ReadGlbOrJson(byte[] bytes)
    {
        // GLB 头：magic "glTF" + version + totalLength。
        if (bytes.Length < 20 ||
            bytes[0] != (byte)'g' || bytes[1] != (byte)'l' ||
            bytes[2] != (byte)'T' || bytes[3] != (byte)'F')
        {
            return (Encoding.UTF8.GetString(bytes), null);
        }

        string? jsonText = null;
        byte[]? binChunk = null;
        var offset = 12;
        while (offset + 8 <= bytes.Length)
        {
            var chunkLength = BitConverter.ToInt32(bytes, offset);
            var chunkType = BitConverter.ToInt32(bytes, offset + 4);
            offset += 8;
            if (chunkLength <= 0 || offset + chunkLength > bytes.Length) break;

            if (chunkType == 0x4E4F534A) // "JSON"
            {
                jsonText = Encoding.UTF8.GetString(bytes, offset, chunkLength).Trim('\0', ' ', '\t', '\r', '\n');
            }
            else if (chunkType == 0x004E4942) // "BIN\0"
            {
                binChunk = new byte[chunkLength];
                Buffer.BlockCopy(bytes, offset, binChunk, 0, chunkLength);
            }

            offset += chunkLength;
        }

        if (jsonText == null)
            throw new InvalidDataException("GLB 文件缺少 JSON 块");
        return (jsonText, binChunk);
    }

    /// <summary>解码 base64 数据块；格式异常时返回空数组而不是抛出。</summary>
    private static byte[] DecodeBase64(string text)
    {
        try
        {
            return Convert.FromBase64String(text);
        }
        catch (FormatException)
        {
            return [];
        }
    }

    private static void VisitNode(
        int nodeIndex,
        Numerics.Matrix4x4 parentWorld,
        JsonElement nodes,
        GltfReadContext context,
        JsonElement punctualLights,
        List<Scene3DPart> parts,
        List<Light> lights,
        HashSet<int> recursionPath)
    {
        if (nodeIndex < 0 || nodeIndex >= nodes.GetArrayLength() || !recursionPath.Add(nodeIndex)) return;

        var node = nodes[nodeIndex];
        var world = ReadNodeTransform(node) * parentWorld;
        if (node.TryGetProperty("mesh", out var meshProperty))
        {
            foreach (var mesh in context.ReadMesh(meshProperty.GetInt32()))
                parts.Add(CreateScenePart(mesh, world));
        }

        if (TryGetNodeLightIndex(node, out int lightIndex))
        {
            var light = CreatePunctualLight(punctualLights, lightIndex, ToWpf(world));
            if (light != null) lights.Add(light);
        }

        if (node.TryGetProperty("children", out var children) && children.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in children.EnumerateArray())
                VisitNode(child.GetInt32(), world, nodes, context, punctualLights,
                    parts, lights, recursionPath);
        }

        recursionPath.Remove(nodeIndex);
    }

    private static Numerics.Matrix4x4 ReadNodeTransform(JsonElement node)
    {
        if (node.TryGetProperty("matrix", out var matrix) &&
            matrix.ValueKind == JsonValueKind.Array && matrix.GetArrayLength() == 16)
        {
            var v = matrix.EnumerateArray().Select(value => value.GetSingle()).ToArray();
            // glTF 的列主序数据可直接映射到 System.Numerics 的行向量矩阵字段。
            return new Numerics.Matrix4x4(
                v[0], v[1], v[2], v[3], v[4], v[5], v[6], v[7],
                v[8], v[9], v[10], v[11], v[12], v[13], v[14], v[15]);
        }

        var scale = Numerics.Vector3.One;
        if (node.TryGetProperty("scale", out var scaleProperty) && scaleProperty.GetArrayLength() == 3)
        {
            var v = scaleProperty.EnumerateArray().Select(value => value.GetSingle()).ToArray();
            scale = new Numerics.Vector3(v[0], v[1], v[2]);
        }

        var rotation = Numerics.Quaternion.Identity;
        if (node.TryGetProperty("rotation", out var rotationProperty) && rotationProperty.GetArrayLength() == 4)
        {
            var v = rotationProperty.EnumerateArray().Select(value => value.GetSingle()).ToArray();
            rotation = new Numerics.Quaternion(v[0], v[1], v[2], v[3]);
        }

        var translation = Numerics.Vector3.Zero;
        if (node.TryGetProperty("translation", out var translationProperty) && translationProperty.GetArrayLength() == 3)
        {
            var v = translationProperty.EnumerateArray().Select(value => value.GetSingle()).ToArray();
            translation = new Numerics.Vector3(v[0], v[1], v[2]);
        }

        return Numerics.Matrix4x4.CreateScale(scale) *
               Numerics.Matrix4x4.CreateFromQuaternion(rotation) *
               Numerics.Matrix4x4.CreateTranslation(translation);
    }

    private static Matrix3D ToWpf(Numerics.Matrix4x4 value) => new(
        value.M11, value.M12, value.M13, value.M14,
        value.M21, value.M22, value.M23, value.M24,
        value.M31, value.M32, value.M33, value.M34,
        value.M41, value.M42, value.M43, value.M44);

    private static Scene3DPart CreateScenePart(MeshResult mesh, Numerics.Matrix4x4 world)
    {
        Transform3D transform = world.IsIdentity ? IdentityTransform : new MatrixTransform3D(ToWpf(world));
        if (!transform.IsFrozen) transform.Freeze();
        return new Scene3DPart(mesh.Geometry, mesh.Material, transform);
    }

    private static MatrixTransform3D CreateIdentityTransform()
    {
        var transform = new MatrixTransform3D(Matrix3D.Identity);
        transform.Freeze();
        return transform;
    }

    private static SceneLoadResult FreezeScene(List<Scene3DPart> parts, List<Light> lights)
    {
        foreach (var part in parts)
        {
            if (!part.Geometry.IsFrozen) part.Geometry.Freeze();
            if (part.Material is { IsFrozen: false } material) material.Freeze();
            if (!part.Transform.IsFrozen) part.Transform.Freeze();
        }
        foreach (var light in lights)
            if (!light.IsFrozen) light.Freeze();

        return new SceneLoadResult(parts.AsReadOnly(), lights.AsReadOnly());
    }

    private static JsonElement GetPunctualLights(JsonElement document)
    {
        if (document.TryGetProperty("extensions", out var extensions) &&
            extensions.TryGetProperty("KHR_lights_punctual", out var punctual) &&
            punctual.TryGetProperty("lights", out var lights) &&
            lights.ValueKind == JsonValueKind.Array)
        {
            return lights;
        }
        return default;
    }

    private static bool TryGetNodeLightIndex(JsonElement node, out int lightIndex)
    {
        lightIndex = -1;
        if (!node.TryGetProperty("extensions", out var extensions) ||
            !extensions.TryGetProperty("KHR_lights_punctual", out var punctual) ||
            !punctual.TryGetProperty("light", out var lightProperty)) return false;

        lightIndex = lightProperty.GetInt32();
        return lightIndex >= 0;
    }

    private static Light? CreatePunctualLight(JsonElement lights, int lightIndex, Matrix3D world)
    {
        if (lights.ValueKind != JsonValueKind.Array || lightIndex >= lights.GetArrayLength()) return null;
        var definition = lights[lightIndex];
        var type = definition.TryGetProperty("type", out var typeProperty)
            ? typeProperty.GetString()
            : null;
        float intensity = definition.TryGetProperty("intensity", out var intensityProperty)
            ? intensityProperty.GetSingle()
            : 1f;
        if (!float.IsFinite(intensity) || intensity <= 0) return null;

        var color = Colors.White;
        if (definition.TryGetProperty("color", out var colorProperty) &&
            colorProperty.ValueKind == JsonValueKind.Array && colorProperty.GetArrayLength() >= 3)
        {
            var rgb = colorProperty.EnumerateArray().Take(3).Select(value => value.GetSingle()).ToArray();
            color = Color.FromRgb(ToColorByte(rgb[0]), ToColorByte(rgb[1]), ToColorByte(rgb[2]));
        }
        float brightness = Math.Clamp(intensity, 0f, 1f);
        color = Color.FromRgb(ToColorByte(color.ScR * brightness),
            ToColorByte(color.ScG * brightness), ToColorByte(color.ScB * brightness));

        Light? light = null;
        if (type == "directional")
        {
            var direction = world.Transform(new Vector3D(0, 0, -1));
            if (direction.LengthSquared < 1e-12) return null;
            direction.Normalize();
            light = new DirectionalLight(color, direction);
        }
        else if (type is "point" or "spot")
        {
            var position = world.Transform(new Point3D(0, 0, 0));
            double? range = null;
            if (definition.TryGetProperty("range", out var rangeProperty))
            {
                double value = rangeProperty.GetDouble();
                if (double.IsFinite(value) && value > 0) range = value;
            }

            if (type == "point")
            {
                var point = new PointLight(color, position);
                if (range.HasValue) point.Range = range.Value;
                light = point;
            }
            else
            {
                var direction = world.Transform(new Vector3D(0, 0, -1));
                if (direction.LengthSquared < 1e-12) return null;
                direction.Normalize();
                double outer = definition.TryGetProperty("spot", out var spot) &&
                               spot.TryGetProperty("outerConeAngle", out var outerProperty)
                    ? outerProperty.GetDouble()
                    : Math.PI / 4;
                double inner = definition.TryGetProperty("spot", out spot) &&
                               spot.TryGetProperty("innerConeAngle", out var innerProperty)
                    ? innerProperty.GetDouble()
                    : 0;
                outer = Math.Clamp(outer, 0, Math.PI / 2);
                inner = Math.Clamp(inner, 0, outer);
                var spotLight = new SpotLight(color, position, direction, outer * 180 / Math.PI, inner * 180 / Math.PI);
                if (range.HasValue) spotLight.Range = range.Value;
                light = spotLight;
            }
        }

        light?.Freeze();
        return light;
    }

    private sealed class GltfReadContext
    {
        private readonly Dictionary<int, Material?> _materialCache = new();
        private readonly Dictionary<int, List<MeshResult>> _meshCache = new();
        private readonly JsonElement _bufferViews;
        private readonly JsonElement _accessors;
        private readonly JsonElement _meshes;
        private readonly JsonElement _images;
        private readonly JsonElement _textures;
        private readonly JsonElement _materials;
        private readonly byte[][] _binData;
        private readonly string _baseDir;

        public JsonElement Document { get; }

        public GltfReadContext(JsonElement document, byte[][] binData, string baseDir)
        {
            Document = document;
            _binData = binData;
            _baseDir = baseDir;
            _bufferViews = GetProperty(document, "bufferViews");
            _accessors = GetProperty(document, "accessors");
            _meshes = GetProperty(document, "meshes");
            _images = GetProperty(document, "images");
            _textures = GetProperty(document, "textures");
            _materials = GetProperty(document, "materials");
        }

        public List<MeshResult> ReadAllMeshes()
        {
            var results = new List<MeshResult>();
            if (_meshes.ValueKind != JsonValueKind.Array) return results;
            for (int index = 0; index < _meshes.GetArrayLength(); index++)
                results.AddRange(ReadMesh(index));
            return results;
        }

        public List<MeshResult> ReadMesh(int meshIndex)
        {
            if (_meshCache.TryGetValue(meshIndex, out var cached)) return cached;
            var results = new List<MeshResult>();
            _meshCache[meshIndex] = results;
            if (_meshes.ValueKind != JsonValueKind.Array || meshIndex < 0 ||
                meshIndex >= _meshes.GetArrayLength()) return results;

            var mesh = _meshes[meshIndex];
            if (!mesh.TryGetProperty("primitives", out var primitives) ||
                primitives.ValueKind != JsonValueKind.Array) return results;

            foreach (var primitive in primitives.EnumerateArray())
            {
                if (primitive.TryGetProperty("mode", out var mode) && mode.GetInt32() != 4) continue;
                var attributes = GetProperty(primitive, "attributes");
                int positionAccessor = attributes.TryGetProperty("POSITION", out var positionProperty)
                    ? positionProperty.GetInt32()
                    : -1;
                if (positionAccessor < 0) continue;

                var positions = ReadAccessorVec3(positionAccessor, _accessors, _bufferViews, _binData);
                if (positions == null || positions.Count == 0) continue;

                var geometry = new MeshGeometry3D
                {
                    Positions = new Point3DCollection(positions.Select(value =>
                        new Point3D(value.X, value.Y, value.Z)))
                };

                int normalAccessor = attributes.TryGetProperty("NORMAL", out var normalProperty)
                    ? normalProperty.GetInt32()
                    : -1;
                if (normalAccessor >= 0)
                {
                    var normals = ReadAccessorVec3(normalAccessor, _accessors, _bufferViews, _binData);
                    if (normals is { Count: > 0 })
                        geometry.Normals = new Vector3DCollection(normals.Select(value =>
                            new Vector3D(value.X, value.Y, value.Z)));
                }

                int uvAccessor = attributes.TryGetProperty("TEXCOORD_0", out var uvProperty)
                    ? uvProperty.GetInt32()
                    : -1;
                if (uvAccessor >= 0)
                {
                    var coordinates = ReadAccessorVec2(uvAccessor, _accessors, _bufferViews, _binData);
                    if (coordinates != null)
                        foreach (var value in coordinates)
                            geometry.TextureCoordinates.Add(WrapTextureCoordinate(value.X, value.Y));
                }

                int indexAccessor = primitive.TryGetProperty("indices", out var indicesProperty)
                    ? indicesProperty.GetInt32()
                    : -1;
                if (indexAccessor >= 0)
                {
                    foreach (int index in ReadAccessorScalarInt(indexAccessor, _accessors, _bufferViews, _binData))
                        geometry.TriangleIndices.Add(index);
                }
                else
                {
                    for (int index = 0; index < positions.Count; index++) geometry.TriangleIndices.Add(index);
                }

                int materialIndex = primitive.TryGetProperty("material", out var materialProperty)
                    ? materialProperty.GetInt32()
                    : -1;
                if (!_materialCache.TryGetValue(materialIndex, out var material))
                {
                    material = ReadMaterial(primitive, _materials, _textures, _images,
                        _bufferViews, _binData, _baseDir);
                    _materialCache[materialIndex] = material;
                }
                results.Add(new MeshResult(geometry, material));
            }
            return results;
        }

        private static JsonElement GetProperty(JsonElement element, string name) =>
            element.TryGetProperty(name, out var property) ? property : default;

        // ========== 蒙皮模型与动画 ==========

        /// <summary>读取蒙皮网格、骨架与待机动画；不满足条件时返回 <see langword="null"/>。</summary>
        public GltfSkinnedModelData? ReadSkinnedModel()
        {
            var skinsElement = GetProperty(Document, "skins");
            var nodesElement = GetProperty(Document, "nodes");
            var animationsElement = GetProperty(Document, "animations");
            if (skinsElement.ValueKind != JsonValueKind.Array || skinsElement.GetArrayLength() == 0 ||
                nodesElement.ValueKind != JsonValueKind.Array || nodesElement.GetArrayLength() == 0 ||
                animationsElement.ValueKind != JsonValueKind.Array || animationsElement.GetArrayLength() == 0)
            {
                return null;
            }

            var nodes = ReadSkeletonNodes(nodesElement);
            var skins = ReadSkins(skinsElement);
            if (skins.Count == 0) return null;

            var animation = ReadAnimation(animationsElement);
            if (animation == null) return null;

            var meshes = ReadSkinnedMeshes(nodesElement, skins.Count);
            if (meshes.Count == 0) return null;

            return new GltfSkinnedModelData
            {
                Meshes = meshes,
                Skins = skins,
                Nodes = nodes,
                Animation = animation
            };
        }

        private static List<GltfSkeletonNode> ReadSkeletonNodes(JsonElement nodesElement)
        {
            var nodes = new List<GltfSkeletonNode>(nodesElement.GetArrayLength());
            foreach (var node in nodesElement.EnumerateArray())
            {
                var children = node.TryGetProperty("children", out var childrenProperty) &&
                               childrenProperty.ValueKind == JsonValueKind.Array
                    ? childrenProperty.EnumerateArray().Select(value => value.GetInt32()).ToArray()
                    : [];

                var transform = ReadNodeTransform(node);
                if (!Numerics.Matrix4x4.Decompose(transform, out var scale, out var rotation, out var translation))
                {
                    scale = Numerics.Vector3.One;
                    rotation = Numerics.Quaternion.Identity;
                    translation = new Numerics.Vector3(transform.M41, transform.M42, transform.M43);
                }

                nodes.Add(new GltfSkeletonNode
                {
                    Name = node.TryGetProperty("name", out var nameProperty)
                        ? nameProperty.GetString() ?? ""
                        : "",
                    Children = children,
                    Translation = translation,
                    Rotation = rotation,
                    Scale = scale
                });
            }

            for (var parent = 0; parent < nodes.Count; parent++)
            {
                foreach (var child in nodes[parent].Children)
                {
                    if (child >= 0 && child < nodes.Count) nodes[child].Parent = parent;
                }
            }

            return nodes;
        }

        private List<GltfSkinData> ReadSkins(JsonElement skinsElement)
        {
            var skins = new List<GltfSkinData>(skinsElement.GetArrayLength());
            foreach (var skin in skinsElement.EnumerateArray())
            {
                var joints = skin.TryGetProperty("joints", out var jointsProperty) &&
                             jointsProperty.ValueKind == JsonValueKind.Array
                    ? jointsProperty.EnumerateArray().Select(value => value.GetInt32()).ToArray()
                    : [];
                var matrices = new Numerics.Matrix4x4[joints.Length];
                var raw = skin.TryGetProperty("inverseBindMatrices", out var ibmProperty)
                    ? ReadRawAccessor(ibmProperty.GetInt32(), _accessors, _bufferViews, _binData)
                    : [];

                for (var i = 0; i < joints.Length; i++)
                {
                    if (raw.Length < (i + 1) * 16)
                    {
                        matrices[i] = Numerics.Matrix4x4.Identity;
                        continue;
                    }

                    var offset = i * 16;
                    matrices[i] = new Numerics.Matrix4x4(
                        raw[offset], raw[offset + 1], raw[offset + 2], raw[offset + 3],
                        raw[offset + 4], raw[offset + 5], raw[offset + 6], raw[offset + 7],
                        raw[offset + 8], raw[offset + 9], raw[offset + 10], raw[offset + 11],
                        raw[offset + 12], raw[offset + 13], raw[offset + 14], raw[offset + 15]);
                }

                skins.Add(new GltfSkinData { JointNodes = joints, InverseBindMatrices = matrices });
            }

            return skins;
        }

        private GltfAnimationData? ReadAnimation(JsonElement animationsElement)
        {
            GltfAnimationData? fallback = null;
            foreach (var animation in animationsElement.EnumerateArray())
            {
                if (!animation.TryGetProperty("channels", out var channelsProperty) ||
                    channelsProperty.ValueKind != JsonValueKind.Array ||
                    !animation.TryGetProperty("samplers", out var samplersProperty) ||
                    samplersProperty.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                var samplers = samplersProperty.EnumerateArray().ToArray();
                var channels = new List<GltfAnimationChannel>();
                float duration = 0;

                foreach (var channel in channelsProperty.EnumerateArray())
                {
                    if (!channel.TryGetProperty("target", out var target) ||
                        !target.TryGetProperty("node", out var nodeProperty) ||
                        !target.TryGetProperty("path", out var pathProperty) ||
                        !channel.TryGetProperty("sampler", out var samplerProperty))
                    {
                        continue;
                    }

                    GltfAnimationPath path;
                    int components;
                    switch (pathProperty.GetString())
                    {
                        case "translation":
                            path = GltfAnimationPath.Translation;
                            components = 3;
                            break;
                        case "rotation":
                            path = GltfAnimationPath.Rotation;
                            components = 4;
                            break;
                        case "scale":
                            path = GltfAnimationPath.Scale;
                            components = 3;
                            break;
                        default:
                            continue;
                    }

                    int samplerIndex = samplerProperty.GetInt32();
                    if (samplerIndex < 0 || samplerIndex >= samplers.Length) continue;

                    var sampler = samplers[samplerIndex];
                    if (!sampler.TryGetProperty("input", out var inputProperty) ||
                        !sampler.TryGetProperty("output", out var outputProperty))
                    {
                        continue;
                    }

                    var times = ReadRawAccessor(inputProperty.GetInt32(), _accessors, _bufferViews, _binData);
                    var values = ReadRawAccessor(outputProperty.GetInt32(), _accessors, _bufferViews, _binData);
                    if (times.Length == 0 || values.Length < components) continue;

                    var interpolation = sampler.TryGetProperty("interpolation", out var interpolationProperty)
                        ? interpolationProperty.GetString()
                        : null;
                    var step = interpolation == "STEP";

                    // CUBICSPLINE 每个关键帧存 3 组值（入切线、值、出切线），这里只取中间的实际值。
                    if (interpolation == "CUBICSPLINE" && values.Length >= times.Length * components * 3)
                    {
                        var compact = new float[times.Length * components];
                        for (var i = 0; i < times.Length; i++)
                            Array.Copy(values, (i * 3 + 1) * components, compact, i * components, components);
                        values = compact;
                    }

                    var keyCount = Math.Min(times.Length, values.Length / components);
                    if (keyCount <= 0) continue;
                    if (times.Length != keyCount) Array.Resize(ref times, keyCount);

                    channels.Add(new GltfAnimationChannel
                    {
                        NodeIndex = nodeProperty.GetInt32(),
                        Path = path,
                        Times = times,
                        Values = values,
                        Step = step
                    });
                    duration = Math.Max(duration, times[keyCount - 1]);
                }

                if (channels.Count == 0) continue;

                var name = animation.TryGetProperty("name", out var nameProperty)
                    ? nameProperty.GetString() ?? ""
                    : "";
                var result = new GltfAnimationData
                {
                    Name = name,
                    Duration = duration,
                    Channels = channels
                };

                if (name.Contains("idle", StringComparison.OrdinalIgnoreCase)) return result;
                fallback ??= result;
            }

            return fallback;
        }

        private List<GltfSkinnedMeshData> ReadSkinnedMeshes(JsonElement nodesElement, int skinCount)
        {
            var results = new List<GltfSkinnedMeshData>();
            var nodeIndex = 0;
            foreach (var node in nodesElement.EnumerateArray())
            {
                if (node.TryGetProperty("mesh", out var meshProperty))
                {
                    if (node.TryGetProperty("skin", out var skinProperty))
                    {
                        int skinIndex = skinProperty.GetInt32();
                        if (skinIndex >= 0 && skinIndex < skinCount)
                            ReadSkinnedMesh(meshProperty.GetInt32(), nodeIndex, skinIndex, results);
                    }
                    else
                    {
                        // 非蒙皮网格（手持道具、挂件等）：跟随所在节点（通常是手部骨骼）运动。
                        ReadSkinnedMesh(meshProperty.GetInt32(), nodeIndex, -1, results);
                    }
                }

                nodeIndex++;
            }

            return results;
        }

        private void ReadSkinnedMesh(
            int meshIndex,
            int nodeIndex,
            int skinIndex,
            List<GltfSkinnedMeshData> results)
        {
            if (_meshes.ValueKind != JsonValueKind.Array || meshIndex < 0 ||
                meshIndex >= _meshes.GetArrayLength())
            {
                return;
            }

            if (!_meshes[meshIndex].TryGetProperty("primitives", out var primitives) ||
                primitives.ValueKind != JsonValueKind.Array)
            {
                return;
            }

            foreach (var primitive in primitives.EnumerateArray())
            {
                if (primitive.TryGetProperty("mode", out var mode) && mode.GetInt32() != 4) continue;

                var attributes = GetProperty(primitive, "attributes");
                if (!attributes.TryGetProperty("POSITION", out var positionProperty))
                {
                    continue;
                }

                var skinned = skinIndex >= 0;
                if (skinned &&
                    (!attributes.TryGetProperty("JOINTS_0", out var jointsProperty) ||
                     !attributes.TryGetProperty("WEIGHTS_0", out var weightsProperty)))
                {
                    continue;
                }

                var positions = ReadRawAccessor(positionProperty.GetInt32(), _accessors, _bufferViews, _binData);
                var vertexCount = positions.Length / 3;
                if (vertexCount == 0) continue;

                var joints = skinned
                    ? ReadRawAccessor(GetProperty(attributes, "JOINTS_0").GetInt32(), _accessors, _bufferViews, _binData)
                    : [];
                var weights = skinned
                    ? ReadRawAccessor(GetProperty(attributes, "WEIGHTS_0").GetInt32(), _accessors, _bufferViews, _binData)
                    : [];
                if (skinned && (joints.Length < vertexCount * 4 || weights.Length < vertexCount * 4))
                    continue;

                var normals = attributes.TryGetProperty("NORMAL", out var normalProperty)
                    ? ReadRawAccessor(normalProperty.GetInt32(), _accessors, _bufferViews, _binData)
                    : [];
                var uvs = attributes.TryGetProperty("TEXCOORD_0", out var uvProperty)
                    ? ReadRawAccessor(uvProperty.GetInt32(), _accessors, _bufferViews, _binData)
                    : [];
                var indices = primitive.TryGetProperty("indices", out var indexProperty)
                    ? ReadAccessorScalarInt(indexProperty.GetInt32(), _accessors, _bufferViews, _binData).ToArray()
                    : Enumerable.Range(0, vertexCount).ToArray();

                var jointArray = skinned ? new int[vertexCount * 4] : [];
                if (skinned)
                    for (var i = 0; i < jointArray.Length; i++)
                        jointArray[i] = (int)joints[i];

                var materialIndex = primitive.TryGetProperty("material", out var materialProperty)
                    ? materialProperty.GetInt32()
                    : -1;
                if (!_materialCache.TryGetValue(materialIndex, out var material))
                {
                    material = ReadMaterial(primitive, _materials, _textures, _images,
                        _bufferViews, _binData, _baseDir);
                    _materialCache[materialIndex] = material;
                }

                results.Add(new GltfSkinnedMeshData
                {
                    Positions = positions,
                    Normals = normals,
                    TexCoords = uvs,
                    Indices = indices,
                    Joints = jointArray,
                    Weights = weights,
                    NodeIndex = nodeIndex,
                    SkinIndex = skinIndex,
                    Material = material
                });
            }
        }

    }

    private static Material? ReadMaterial(
        JsonElement primitive,
        JsonElement materials,
        JsonElement textures,
        JsonElement images,
        JsonElement bufferViews,
        byte[][] binData,
        string baseDir)
    {
        int materialIndex = primitive.TryGetProperty("material", out var materialProperty)
            ? materialProperty.GetInt32()
            : -1;
        if (materialIndex < 0 || materials.ValueKind != JsonValueKind.Array ||
            materialIndex >= materials.GetArrayLength())
        {
            return null;
        }

        var material = materials[materialIndex];
        if (!material.TryGetProperty("pbrMetallicRoughness", out var pbr)) return null;

        ImageSource? texture = null;
        if (pbr.TryGetProperty("baseColorTexture", out var baseColorTexture) &&
            baseColorTexture.TryGetProperty("index", out var textureIndexProperty))
        {
            texture = ReadTexture(
                textureIndexProperty.GetInt32(), textures, images, bufferViews, binData, baseDir);
        }

        var baseColor = Colors.White;
        var hasBaseColorFactor = pbr.TryGetProperty("baseColorFactor", out var colorFactor) &&
                                 colorFactor.ValueKind == JsonValueKind.Array &&
                                 colorFactor.GetArrayLength() >= 4;
        if (hasBaseColorFactor)
        {
            baseColor = Color.FromArgb(
                ToColorByte(colorFactor[3].GetSingle()),
                ToColorByte(colorFactor[0].GetSingle()),
                ToColorByte(colorFactor[1].GetSingle()),
                ToColorByte(colorFactor[2].GetSingle()));
        }

        Brush brush;
        if (texture != null)
        {
            brush = new ImageBrush(texture) { Opacity = baseColor.A / 255d };
        }
        else if (hasBaseColorFactor)
        {
            brush = new SolidColorBrush(baseColor);
        }
        else
        {
            return null;
        }

        var result = new DiffuseMaterial(brush);
        result.Freeze();
        return result;
    }

    private static ImageSource? ReadTexture(
        int textureIndex,
        JsonElement textures,
        JsonElement images,
        JsonElement bufferViews,
        byte[][] binData,
        string baseDir)
    {
        if (textures.ValueKind != JsonValueKind.Array || textureIndex < 0 ||
            textureIndex >= textures.GetArrayLength())
        {
            return null;
        }

        var texture = textures[textureIndex];
        if (!texture.TryGetProperty("source", out var sourceProperty)) return null;

        int imageIndex = sourceProperty.GetInt32();
        if (images.ValueKind != JsonValueKind.Array || imageIndex < 0 ||
            imageIndex >= images.GetArrayLength())
        {
            return null;
        }

        var image = images[imageIndex];
        if (image.TryGetProperty("uri", out var uriProperty))
        {
            var uri = uriProperty.GetString();
            if (string.IsNullOrWhiteSpace(uri)) return null;

            if (uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                var separator = uri.IndexOf(',');
                return separator < 0 ? null : LoadEmbeddedImage(Convert.FromBase64String(uri[(separator + 1)..]));
            }

            var imagePath = Path.Combine(baseDir, Uri.UnescapeDataString(uri));
            return File.Exists(imagePath) ? LoadExternalImage(imagePath) : null;
        }

        if (!image.TryGetProperty("bufferView", out var bufferViewProperty) ||
            bufferViews.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        int bufferViewIndex = bufferViewProperty.GetInt32();
        if (bufferViewIndex < 0 || bufferViewIndex >= bufferViews.GetArrayLength()) return null;

        var bufferView = bufferViews[bufferViewIndex];
        var data = ResolveBuffer(bufferView, binData);
        int offset = bufferView.TryGetProperty("byteOffset", out var offsetProperty)
            ? offsetProperty.GetInt32()
            : 0;
        if (!bufferView.TryGetProperty("byteLength", out var lengthProperty)) return null;

        int length = lengthProperty.GetInt32();
        if (offset < 0 || length <= 0 || offset + length > data.Length) return null;
        return LoadEmbeddedImage(data.AsSpan(offset, length).ToArray());
    }

    private static BitmapImage LoadExternalImage(string path)
    {
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.UriSource = new Uri(path, UriKind.Absolute);
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    private static BitmapImage LoadEmbeddedImage(byte[] data)
    {
        using var stream = new MemoryStream(data, writable: false);
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.StreamSource = stream;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    private static byte ToColorByte(float value) =>
        (byte)Math.Round(Math.Clamp(value, 0f, 1f) * 255);

    /// <summary>
    /// 把超出 [0,1] 的纹理坐标按 REPEAT 采样规则折回 [0,1]。
    /// 部分模型（Maya 导出）使用负 V 或大于 1 的 U 依赖平铺，而 WPF 贴图刷默认不平铺，
    /// 会导致五官等细节采样到错误区域；0..1 内的坐标保持不变以避免接缝。
    /// </summary>
    /// <param name="u">纹理 U 坐标。</param>
    /// <param name="v">纹理 V 坐标。</param>
    internal static Point WrapTextureCoordinate(double u, double v) => new(
        u is >= 0 and <= 1 ? u : u - Math.Floor(u),
        v is >= 0 and <= 1 ? v : v - Math.Floor(v));

    // ========== 访问器读取工具 ==========

    private static float[] ReadRawAccessor(
        int accIdx, JsonElement accessors, JsonElement bufferViews, byte[][] binData)
    {
        if (accessors.ValueKind != JsonValueKind.Array || accIdx >= accessors.GetArrayLength())
            return [];

        var acc = accessors[accIdx];
        if (!acc.TryGetProperty("bufferView", out var bvP)) return [];
        int bvIdx = bvP.GetInt32();

        if (bufferViews.ValueKind != JsonValueKind.Array || bvIdx >= bufferViews.GetArrayLength())
            return [];

        var bv = bufferViews[bvIdx];
        var data = ResolveBuffer(bv, binData);
        int offset = bv.TryGetProperty("byteOffset", out var offP) ? offP.GetInt32() : 0;
        if (acc.TryGetProperty("byteOffset", out var accessorOffsetProperty))
            offset += accessorOffsetProperty.GetInt32();
        int stride = bv.TryGetProperty("byteStride", out var strideP) ? strideP.GetInt32() : 0;
        // 注意：byteStride=0 表示 tightly packed，需要根据 componentType + type 计算

        // 从 accessor 拿 count / componentType / type
        int count = acc.TryGetProperty("count", out var countP) ? countP.GetInt32() : 0;
        int componentType = acc.TryGetProperty("componentType", out var ctP) ? ctP.GetInt32() : 5126; // 默认 FLOAT
        string type = acc.TryGetProperty("type", out var typeP) ? typeP.GetString() ?? "SCALAR" : "SCALAR";

        int compCount = type switch
        {
            "SCALAR" => 1,
            "VEC2" => 2,
            "VEC3" => 3,
            "VEC4" => 4,
            "MAT2" => 4,
            "MAT3" => 9,
            "MAT4" => 16,
            _ => 1
        };

        int compSize = componentType switch
        {
            5120 => 1, // BYTE
            5121 => 1, // UNSIGNED_BYTE
            5122 => 2, // SHORT
            5123 => 2, // UNSIGNED_SHORT
            5125 => 4, // UNSIGNED_INT
            5126 => 4, // FLOAT
            _ => 4
        };

        if (stride == 0) stride = compCount * compSize;

        // 读取 + 解码数据
        var result = new float[count * compCount];
        if (data.Length == 0) return result;

        for (int i = 0; i < count; i++)
        {
            int srcOff = offset + i * stride;
            for (int c = 0; c < compCount; c++)
            {
                int byteOff = srcOff + c * compSize;
                if (byteOff + compSize > data.Length) continue;

                float val = componentType switch
                {
                    5120 => unchecked((sbyte)data[byteOff]),
                    5121 => data[byteOff],
                    5122 => BitConverter.ToInt16(data, byteOff),
                    5123 => BitConverter.ToUInt16(data, byteOff),
                    5125 => BitConverter.ToUInt32(data, byteOff),
                    5126 => BitConverter.ToSingle(data, byteOff),
                    _ => 0
                };

                // 归一化: signed/unsigned byte/short → -1..1 / 0..1
                if (acc.TryGetProperty("normalized", out var normP) && normP.GetBoolean())
                {
                    val = componentType switch
                    {
                        5120 => Math.Max(val / 127.0f, -1f),
                        5121 => val / 255.0f,
                        5122 => Math.Max(val / 32767.0f, -1f),
                        5123 => val / 65535.0f,
                        _ => val
                    };
                }

                result[i * compCount + c] = val;
            }
        }

        return result;
    }

    private static List<(float X, float Y, float Z)>? ReadAccessorVec3(
        int accIdx, JsonElement accessors, JsonElement bufferViews, byte[][] binData)
    {
        var raw = ReadRawAccessor(accIdx, accessors, bufferViews, binData);
        if (raw.Length == 0) return null;
        var list = new List<(float, float, float)>(raw.Length / 3);
        for (int i = 0; i < raw.Length; i += 3)
            list.Add((raw[i], raw[i + 1], raw[i + 2]));
        return list;
    }

    private static List<(float X, float Y)>? ReadAccessorVec2(
        int accIdx, JsonElement accessors, JsonElement bufferViews, byte[][] binData)
    {
        var raw = ReadRawAccessor(accIdx, accessors, bufferViews, binData);
        if (raw.Length == 0) return null;
        var list = new List<(float, float)>(raw.Length / 2);
        for (int i = 0; i < raw.Length; i += 2)
            list.Add((raw[i], raw[i + 1]));
        return list;
    }

    private static List<int> ReadAccessorScalarInt(
        int accIdx, JsonElement accessors, JsonElement bufferViews, byte[][] binData)
    {
        if (accessors.ValueKind != JsonValueKind.Array || accIdx < 0 || accIdx >= accessors.GetArrayLength())
            return [];

        var acc = accessors[accIdx];
        if (!acc.TryGetProperty("bufferView", out var bvP)) return [];
        int bvIdx = bvP.GetInt32();

        if (bufferViews.ValueKind != JsonValueKind.Array || bvIdx < 0 || bvIdx >= bufferViews.GetArrayLength())
            return [];

        var bv = bufferViews[bvIdx];
        var data = ResolveBuffer(bv, binData);
        int offset = bv.TryGetProperty("byteOffset", out var offP) ? offP.GetInt32() : 0;
        if (acc.TryGetProperty("byteOffset", out var accessorOffsetProperty))
            offset += accessorOffsetProperty.GetInt32();

        int count = acc.TryGetProperty("count", out var countP) ? countP.GetInt32() : 0;
        int componentType = acc.TryGetProperty("componentType", out var ctP) ? ctP.GetInt32() : 5123;
        int componentSize = componentType switch
        {
            5121 => 1,
            5123 => 2,
            5125 => 4,
            _ => 0
        };
        if (componentSize == 0) return [];
        int stride = bv.TryGetProperty("byteStride", out var strideProperty)
            ? strideProperty.GetInt32()
            : componentSize;
        if (stride < componentSize) return [];

        var result = new List<int>(count);
        for (int i = 0; i < count; i++)
        {
            int byteOff = offset + i * stride;
            if (byteOff < 0 || byteOff + componentSize > data.Length) break;

            int idx = componentType switch
            {
                5121 => data[byteOff],
                5123 => BitConverter.ToUInt16(data, byteOff),
                _ => (int)BitConverter.ToUInt32(data, byteOff)
            };
            result.Add(idx);
        }
        return result;
    }

    /// <summary>按 bufferView 的 buffer 索引取出对应的二进制缓冲。</summary>
    private static byte[] ResolveBuffer(JsonElement bufferView, byte[][] buffers)
    {
        var index = bufferView.TryGetProperty("buffer", out var bufferProperty)
            ? bufferProperty.GetInt32()
            : 0;
        return index >= 0 && index < buffers.Length ? buffers[index] : [];
    }
}
