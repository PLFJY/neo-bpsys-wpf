using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media.Media3D;

namespace neo_bpsys_wpf.Services.Scene3D;

/// <summary>
/// Wavefront OBJ 格式解析器（WPF 主项目版，依赖 WPF Media3D）。
/// 读取 .obj 文件，返回 MeshGeometry3D。
/// 支持 v / vn / vt / f 语法；不依赖第三方库。
/// </summary>
public static class ObjParser
{
    /// <summary>
    /// 从文件加载 OBJ 并生成 MeshGeometry3D。
    /// </summary>
    public static MeshGeometry3D Load(string filePath)
    {
        if (!File.Exists(filePath))
            throw new FileNotFoundException("OBJ 文件不存在", filePath);

        var lines = File.ReadAllLines(filePath);
        return Parse(lines);
    }

    /// <summary>
    /// 直接解析字符串行（方便测试 / 内嵌数据）。
    /// </summary>
    public static MeshGeometry3D Parse(string[] lines)
    {
        var vertices = new List<Point3D>();
        var normals = new List<Vector3D>();
        var texCoords = new List<Point>();
        var indices = new List<int>();

        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;

            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) continue;

            switch (parts[0])
            {
                case "v":
                    if (TryParseVec3(parts, 1, out var v))
                        vertices.Add(new Point3D(v.X, v.Y, v.Z));
                    break;
                case "vn":
                    if (TryParseVec3(parts, 1, out var n))
                        normals.Add(n);
                    break;
                case "vt":
                    if (TryParseVec2(parts, 1, out var t))
                        texCoords.Add(new Point(t.X, t.Y));
                    break;
                case "f":
                    ParseFace(parts, vertices.Count, indices);
                    break;
            }
        }

        var mesh = new MeshGeometry3D
        {
            Positions = new Point3DCollection(vertices)
        };
        foreach (var idx in indices)
            mesh.TriangleIndices.Add(idx);

        if (normals.Count > 0)
        {
            mesh.Normals = new Vector3DCollection(normals);
        }

        if (texCoords.Count > 0)
        {
            foreach (var t in texCoords)
                mesh.TextureCoordinates.Add(t);
        }

        return mesh;
    }

    private static void ParseFace(string[] faceParts, int vertexCount, List<int> indices)
    {
        var vertexIndices = new List<int>();
        for (int i = 1; i < faceParts.Length; i++)
        {
            var token = faceParts[i];
            var vStr = token.Split('/')[0];
            if (int.TryParse(vStr, out var idx))
            {
                if (idx > 0)
                    vertexIndices.Add(idx - 1);
                else
                    vertexIndices.Add(vertexCount + idx);
            }
        }

        for (int i = 1; i < vertexIndices.Count - 1; i++)
        {
            indices.Add(vertexIndices[0]);
            indices.Add(vertexIndices[i]);
            indices.Add(vertexIndices[i + 1]);
        }
    }

    private static bool TryParseVec3(string[] parts, int startIndex, out Vector3D result)
    {
        result = default;
        if (parts.Length < startIndex + 3) return false;
        var ci = CultureInfo.InvariantCulture;
        if (!double.TryParse(parts[startIndex], NumberStyles.Float, ci, out var x)) return false;
        if (!double.TryParse(parts[startIndex + 1], NumberStyles.Float, ci, out var y)) return false;
        if (!double.TryParse(parts[startIndex + 2], NumberStyles.Float, ci, out var z)) return false;
        result = new Vector3D(x, y, z);
        return true;
    }

    private static bool TryParseVec2(string[] parts, int startIndex, out Vector result)
    {
        result = default;
        if (parts.Length < startIndex + 2) return false;
        var ci = CultureInfo.InvariantCulture;
        if (!double.TryParse(parts[startIndex], NumberStyles.Float, ci, out var x)) return false;
        if (!double.TryParse(parts[startIndex + 1], NumberStyles.Float, ci, out var y)) return false;
        result = new Vector(x, y);
        return true;
    }
}
