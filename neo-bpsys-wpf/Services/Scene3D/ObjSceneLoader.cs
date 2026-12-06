using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace neo_bpsys_wpf.Services.Scene3D;

/// <summary>
/// 运行时 OBJ 场景加载器。
/// 支持 3d66 等工具导出的「OBJ + MTL + 外部贴图目录」结构：
/// 读取 mtllib / usemtl / v / vt / vn / f（含负索引与多边形），按材质合并为多个部件，
/// 并把整个场景归一化到与内置场景一致的尺寸、朝向和地面高度。
/// </summary>
public static class ObjSceneLoader
{
    /// <summary>归一化后的水平跨度上限，与内置 changjing 场景的进深（约 28.8）一致。</summary>
    private const double TargetHorizontalExtent = 28.8;

    /// <summary>
    /// 归一化后的高度上限。角色统一缩放到约 1.7 高，
    /// 场景高度不设上限时，高瘦的立面模型（如 3d66 背景板）会把角色压得几乎看不见。
    /// </summary>
    private const double TargetVerticalExtent = 11.0;

    /// <summary>从 OBJ 文件及其 MTL、贴图加载场景部件。</summary>
    /// <param name="objPath">OBJ 文件完整路径。</param>
    /// <returns>按材质拆分的场景部件；没有可见三角面时返回空列表。</returns>
    /// <exception cref="FileNotFoundException">OBJ 文件不存在。</exception>
    public static IReadOnlyList<Scene3DPart> Load(string objPath)
    {
        if (!File.Exists(objPath))
            throw new FileNotFoundException("OBJ 文件不存在", objPath);

        var fullPath = Path.GetFullPath(objPath);
        var objDir = Path.GetDirectoryName(fullPath)!;

        var positions = new List<float>();
        var normals = new List<float>();
        var uvs = new List<float>();

        var builders = new Dictionary<string, MeshBuilder>(StringComparer.OrdinalIgnoreCase);
        var order = new List<string>();
        var mtlFiles = new List<string>();
        var currentName = string.Empty;

        using (var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20))
        using (var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, 1 << 20))
        {
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                var span = line.AsSpan().Trim();
                if (span.Length < 2) continue;

                if (span[0] == 'v' && char.IsWhiteSpace(span[1]))
                {
                    var offset = 2;
                    if (TryReadFloat(span, ref offset, out var x) &&
                        TryReadFloat(span, ref offset, out var y) &&
                        TryReadFloat(span, ref offset, out var z))
                    {
                        positions.Add(x);
                        positions.Add(y);
                        positions.Add(z);
                    }

                    continue;
                }

                if (span[0] == 'v' && span.Length > 2 && span[1] == 't')
                {
                    var offset = 3;
                    if (TryReadFloat(span, ref offset, out var u) &&
                        TryReadFloat(span, ref offset, out var v))
                    {
                        uvs.Add(u);
                        uvs.Add(v);
                    }

                    continue;
                }

                if (span[0] == 'v' && span.Length > 2 && span[1] == 'n')
                {
                    var offset = 3;
                    if (TryReadFloat(span, ref offset, out var x) &&
                        TryReadFloat(span, ref offset, out var y) &&
                        TryReadFloat(span, ref offset, out var z))
                    {
                        normals.Add(x);
                        normals.Add(y);
                        normals.Add(z);
                    }

                    continue;
                }

                if (span[0] == 'f' && char.IsWhiteSpace(span[1]))
                {
                    var builder = GetBuilder(builders, order, currentName);
                    ParseFace(span[2..], positions, normals, uvs, builder);
                    continue;
                }

                if (span.StartsWith("usemtl", StringComparison.Ordinal))
                {
                    currentName = span[6..].Trim().ToString();
                    continue;
                }

                if (span.StartsWith("mtllib", StringComparison.Ordinal))
                {
                    var name = span[6..].Trim().ToString();
                    if (name.Length > 0) mtlFiles.Add(name);
                    continue;
                }
            }
        }

        var materials = LoadMaterials(objDir, mtlFiles);
        var parts = new List<Scene3DPart>(order.Count);

        foreach (var name in order)
        {
            var builder = builders[name];
            if (builder.Indices.Count == 0) continue;

            var mesh = builder.Build();
            var material = materials.TryGetValue(name, out var definition)
                ? definition.CreateMaterial()
                : null;
            parts.Add(new Scene3DPart(mesh, material, CreateIdentityTransform()));
        }

        if (parts.Count == 0) return parts;

        var transform = CreateNormalizeTransform(parts);
        if (!transform.Value.IsIdentity)
        {
            var normalized = new List<Scene3DPart>(parts.Count);
            foreach (var part in parts)
                normalized.Add(part with { Transform = transform });
            parts = normalized;
        }

        return parts;
    }

    private static MeshBuilder GetBuilder(
        Dictionary<string, MeshBuilder> builders,
        List<string> order,
        string name)
    {
        if (builders.TryGetValue(name, out var existing)) return existing;
        var builder = new MeshBuilder();
        builders[name] = builder;
        order.Add(name);
        return builder;
    }

    private static void ParseFace(
        ReadOnlySpan<char> value,
        List<float> positions,
        List<float> normals,
        List<float> uvs,
        MeshBuilder builder)
    {
        // 多边形按扇形三角化；每个角点按 (v, vt, vn) 去重，保证 UV / 法线接缝不被破坏。
        Span<int> corner = stackalloc int[8];
        var cornerCount = 0;
        var offset = 0;
        while (offset < value.Length)
        {
            while (offset < value.Length && char.IsWhiteSpace(value[offset])) offset++;
            var start = offset;
            while (offset < value.Length && !char.IsWhiteSpace(value[offset])) offset++;
            if (offset <= start) break;

            var token = value[start..offset];
            var key = ParseCorner(token, positions.Count / 3, normals.Count / 3, uvs.Count / 2);
            var index = builder.Add(key, positions, normals, uvs);
            if (cornerCount >= corner.Length)
            {
                // 超过 8 边形的面按扇形继续追加。
                var expanded = new int[cornerCount + 1];
                corner[..cornerCount].CopyTo(expanded);
                corner = expanded;
            }

            corner[cornerCount++] = index;
        }

        for (var i = 1; i + 1 < cornerCount; i++)
        {
            builder.Indices.Add(corner[0]);
            builder.Indices.Add(corner[i]);
            builder.Indices.Add(corner[i + 1]);
        }
    }

    private static VertexKey ParseCorner(ReadOnlySpan<char> token, int vertexCount, int normalCount, int uvCount)
    {
        var first = token.IndexOf('/');
        var vi = ParseIndex(first < 0 ? token : token[..first], vertexCount);
        var ti = -1;
        var ni = -1;

        if (first >= 0)
        {
            var rest = token[(first + 1)..];
            var second = rest.IndexOf('/');
            if (second < 0)
            {
                ti = ParseIndex(rest, uvCount);
            }
            else
            {
                ti = ParseIndex(rest[..second], uvCount);
                ni = ParseIndex(rest[(second + 1)..], normalCount);
            }
        }

        return new VertexKey(vi, ti, ni);
    }

    private static int ParseIndex(ReadOnlySpan<char> text, int count)
    {
        if (text.Length == 0 || count == 0) return -1;
        if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)) return -1;
        // OBJ 负索引：-1 表示最后一个顶点。
        return value > 0 ? Math.Min(value - 1, count - 1) : Math.Max(0, count + value);
    }

    private static bool TryReadFloat(ReadOnlySpan<char> text, ref int offset, out float value)
    {
        while (offset < text.Length && char.IsWhiteSpace(text[offset])) offset++;
        var start = offset;
        while (offset < text.Length && !char.IsWhiteSpace(text[offset])) offset++;
        return float.TryParse(text[start..offset], NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }

    private static Dictionary<string, MaterialDefinition> LoadMaterials(string objDir, List<string> mtlFiles)
    {
        var result = new Dictionary<string, MaterialDefinition>(StringComparer.OrdinalIgnoreCase);
        foreach (var mtlFile in mtlFiles)
        {
            var mtlPath = ResolveRelative(objDir, mtlFile);
            if (mtlPath == null || !File.Exists(mtlPath)) continue;

            var mtlDir = Path.GetDirectoryName(mtlPath)!;
            MaterialDefinition? current = null;
            foreach (var rawLine in File.ReadLines(mtlPath))
            {
                var line = rawLine.AsSpan().Trim();
                if (line.Length == 0 || line[0] == '#') continue;

                if (line.StartsWith("newmtl", StringComparison.Ordinal))
                {
                    current = new MaterialDefinition(line[6..].Trim().ToString(), mtlDir, objDir);
                    result[current.Name] = current;
                }
                else if (current == null)
                {
                    continue;
                }
                else if (line.StartsWith("Kd", StringComparison.Ordinal))
                {
                    var offset = 2;
                    if (TryReadFloat(line, ref offset, out var r) &&
                        TryReadFloat(line, ref offset, out var g) &&
                        TryReadFloat(line, ref offset, out var b))
                    {
                        current.Diffuse = Color.FromRgb(ToByte(r), ToByte(g), ToByte(b));
                    }
                }
                else if (line.StartsWith("map_Kd", StringComparison.Ordinal))
                {
                    var path = ExtractTexturePath(line[6..]);
                    if (path.Length > 0) current.TexturePath = path;
                }
            }
        }

        return result;
    }

    private static string ExtractTexturePath(ReadOnlySpan<char> value)
    {
        // 跳过 -o / -s / -mm 等映射选项，取最后一个像文件名的参数。
        var parts = new List<string>();
        var offset = 0;
        while (offset < value.Length)
        {
            while (offset < value.Length && value[offset] == ' ') offset++;
            var start = offset;
            while (offset < value.Length && value[offset] != ' ') offset++;
            if (offset > start) parts.Add(value[start..offset].ToString());
        }

        for (var i = parts.Count - 1; i >= 0; i--)
        {
            var candidate = parts[i];
            if (candidate.Contains('.') || candidate.Contains('/') || candidate.Contains('\\'))
                return candidate;
        }

        return parts.Count > 0 ? parts[^1] : string.Empty;
    }

    private static string? ResolveRelative(string baseDir, string relative)
    {
        if (string.IsNullOrWhiteSpace(relative)) return null;
        var cleaned = relative.Replace('\\', Path.DirectorySeparatorChar)
            .Replace('/', Path.DirectorySeparatorChar)
            .Trim().Trim('"');
        try
        {
            return Path.GetFullPath(Path.Combine(baseDir, cleaned));
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>解析贴图路径：优先 MTL 相对路径，其次 OBJ 同级 textures 目录。</summary>
    internal static string? ResolveTexture(string? texturePath, string mtlDir, string objDir)
    {
        if (string.IsNullOrWhiteSpace(texturePath)) return null;

        var candidates = new List<string>();
        foreach (var baseDir in new[] { mtlDir, objDir })
        {
            var direct = ResolveRelative(baseDir, texturePath);
            if (direct != null) candidates.Add(direct);
            candidates.Add(Path.Combine(baseDir, "textures", Path.GetFileName(texturePath)));
            candidates.Add(Path.Combine(baseDir, Path.GetFileName(texturePath)));
        }

        foreach (var candidate in candidates)
            if (File.Exists(candidate)) return candidate;

        return null;
    }

    private static MatrixTransform3D CreateNormalizeTransform(IReadOnlyList<Scene3DPart> parts)
    {
        double minX = double.MaxValue, minY = double.MaxValue, minZ = double.MaxValue;
        double maxX = double.MinValue, maxY = double.MinValue, maxZ = double.MinValue;

        foreach (var part in parts)
        {
            foreach (var point in part.Geometry.Positions)
            {
                minX = Math.Min(minX, point.X);
                maxX = Math.Max(maxX, point.X);
                minY = Math.Min(minY, point.Y);
                maxY = Math.Max(maxY, point.Y);
                minZ = Math.Min(minZ, point.Z);
                maxZ = Math.Max(maxZ, point.Z);
            }
        }

        if (minX > maxX) return CreateIdentityTransform();

        var sizeX = maxX - minX;
        var sizeY = maxY - minY;
        var sizeZ = maxZ - minZ;

        // 3ds Max / 3d66 导出常见 Z 轴向上，而 WPF 3D 为 Y 轴向上。
        var rotateUp = sizeZ > sizeY * 1.15 && sizeZ > sizeX * 1.15;
        if (rotateUp)
        {
            (minY, maxY) = (minZ, maxZ);
            (minZ, maxZ) = (-maxY, -minY);
            (sizeY, sizeZ) = (maxY - minY, maxZ - minZ);
        }

        var horizontal = Math.Max(sizeX, sizeZ);
        var scale = horizontal > 1e-6 ? TargetHorizontalExtent / horizontal : 1d;
        if (sizeY > 1e-6) scale = Math.Min(scale, TargetVerticalExtent / sizeY);
        if (double.IsNaN(scale) || double.IsInfinity(scale) || scale <= 0) scale = 1d;
        var centerX = (minX + maxX) / 2;
        var centerZ = (minZ + maxZ) / 2;

        var matrix = Matrix3D.Identity;
        if (rotateUp)
            matrix.RotateAt(new System.Windows.Media.Media3D.Quaternion(new Vector3D(1, 0, 0), -90), new Point3D(0, 0, 0));
        matrix.ScaleAt(new Vector3D(scale, scale, scale), new Point3D(0, 0, 0));
        matrix.Translate(new Vector3D(-centerX * scale, -minY * scale, -centerZ * scale));

        var transform = new MatrixTransform3D(matrix);
        transform.Freeze();
        return transform;
    }

    private static MatrixTransform3D CreateIdentityTransform()
    {
        var transform = new MatrixTransform3D(Matrix3D.Identity);
        transform.Freeze();
        return transform;
    }

    private static byte ToByte(float value) =>
        (byte)Math.Clamp((int)Math.Round(value * 255f), 0, 255);

    /// <summary>一个面角点的来源索引；用于按 (v, vt, vn) 去重。</summary>
    private readonly record struct VertexKey(int Position, int Texture, int Normal);

    /// <summary>按材质累积顶点与三角形。</summary>
    private sealed class MeshBuilder
    {
        private readonly Dictionary<VertexKey, int> _lookup = new();
        private readonly List<float> _positions = new();
        private readonly List<float> _normals = new();
        private readonly List<float> _uvs = new();
        private bool _hasNormals = true;
        private bool _hasUvs = true;

        public List<int> Indices { get; } = new();

        public int Add(VertexKey key, List<float> positions, List<float> normals, List<float> uvs)
        {
            if (_lookup.TryGetValue(key, out var existing)) return existing;

            var index = _positions.Count / 3;
            _lookup[key] = index;

            if (key.Position >= 0 && key.Position * 3 + 2 < positions.Count)
            {
                _positions.Add(positions[key.Position * 3]);
                _positions.Add(positions[key.Position * 3 + 1]);
                _positions.Add(positions[key.Position * 3 + 2]);
            }
            else
            {
                _positions.Add(0);
                _positions.Add(0);
                _positions.Add(0);
            }

            if (key.Normal >= 0 && key.Normal * 3 + 2 < normals.Count)
            {
                _normals.Add(normals[key.Normal * 3]);
                _normals.Add(normals[key.Normal * 3 + 1]);
                _normals.Add(normals[key.Normal * 3 + 2]);
            }
            else
            {
                _hasNormals = false;
            }

            if (key.Texture >= 0 && key.Texture * 2 + 1 < uvs.Count)
            {
                _uvs.Add(uvs[key.Texture * 2]);
                // OBJ 的 V 轴原点在左下，WPF 贴图坐标原点在左上，需要垂直翻转。
                _uvs.Add(1f - uvs[key.Texture * 2 + 1]);
            }
            else
            {
                _hasUvs = false;
            }

            return index;
        }

        public MeshGeometry3D Build()
        {
            var mesh = new MeshGeometry3D
            {
                Positions = new Point3DCollection(_positions.Count / 3),
                TriangleIndices = new Int32Collection(Indices)
            };

            for (var i = 0; i < _positions.Count; i += 3)
                mesh.Positions.Add(new Point3D(_positions[i], _positions[i + 1], _positions[i + 2]));

            if (_hasNormals && _normals.Count == _positions.Count)
            {
                mesh.Normals = new Vector3DCollection(_normals.Count / 3);
                for (var i = 0; i < _normals.Count; i += 3)
                    mesh.Normals.Add(new Vector3D(_normals[i], _normals[i + 1], _normals[i + 2]));
            }

            if (_hasUvs && _uvs.Count == (_positions.Count / 3) * 2)
            {
                mesh.TextureCoordinates = new PointCollection(_uvs.Count / 2);
                for (var i = 0; i < _uvs.Count; i += 2)
                    mesh.TextureCoordinates.Add(new System.Windows.Point(_uvs[i], _uvs[i + 1]));
            }

            return mesh;
        }
    }

    /// <summary>MTL 中的一个材质定义。</summary>
    private sealed class MaterialDefinition
    {
        private readonly string _mtlDir;
        private readonly string _objDir;

        public MaterialDefinition(string name, string mtlDir, string objDir)
        {
            Name = name;
            _mtlDir = mtlDir;
            _objDir = objDir;
        }

        public string Name { get; }

        public Color Diffuse { get; set; } = Color.FromRgb(0x88, 0x88, 0x88);

        public string? TexturePath { get; set; }

        public Material CreateMaterial()
        {
            var resolved = ResolveTexture(TexturePath, _mtlDir, _objDir);
            if (resolved != null)
            {
                var textured = SceneMeshLoader.CreateTextureMaterial(resolved);
                if (textured != null) return textured;
            }

            var brush = new SolidColorBrush(Diffuse);
            brush.Freeze();
            var material = new DiffuseMaterial(brush);
            material.Freeze();
            return material;
        }
    }
}
