using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;

namespace neo_bpsys_wpf.Services.Scene3D;

/// <summary>
/// 场景网格加载器。
/// 支持两种二进制场景格式：
/// <list type="bullet">
/// <item>WFM1：单网格（顶点/法线 float32 + 索引 uint32），旧版纯几何场景。</item>
/// <item>WFM2：多部件 + 每部件 UV 与贴图相对路径，用于带材质的场景（如 cjnew）。</item>
/// </list>
/// </summary>
public static class SceneMeshLoader
{
    private const string MagicV1 = "WFM1";
    private const string MagicV2 = "WFM2";

    /// <summary>
    /// 场景贴图解码时限制的最大边长。
    /// 场景通常有数十种材质，1024 会让显存占用接近 300MB；512 在 720p/1080p 输出下已足够，
    /// 同时明显缩短启动解码时间。
    /// </summary>
    private const int MaxTextureSize = 512;

    /// <summary>独立模型包中的默认场景：优先 cjnew，缺失时回退旧版 changjing。</summary>
    public static string? DefaultScenePath
    {
        get
        {
            var names = new[]
            {
                Path.Combine(Scene3DModelPackageService.SceneRoot, "cjnew", "scene.wpfmesh"),
                Path.Combine(Scene3DModelPackageService.SceneRoot, "changjing.wpfmesh")
            };
            return names.FirstOrDefault(File.Exists);
        }
    }

    /// <summary>加载场景为多个部件（带材质）；文件缺失或格式无效时返回空列表。</summary>
    public static IReadOnlyList<Scene3DPart> LoadScene(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
        using var br = new BinaryReader(fs, Encoding.UTF8, leaveOpen: false);

        var magic = new string(br.ReadChars(4));
        if (magic == MagicV1)
        {
            var mesh = ReadV1(br);
            var transform = new MatrixTransform3D(Matrix3D.Identity);
            transform.Freeze();
            return [new Scene3DPart(mesh, null, transform)];
        }

        if (magic != MagicV2)
            throw new InvalidDataException($"不是有效的场景网格文件: {path}");

        var baseDir = Path.GetDirectoryName(path)!;
        var partCount = br.ReadInt32();
        var parts = new List<Scene3DPart>(partCount);

        for (var i = 0; i < partCount; i++)
        {
            var mesh = ReadV2Mesh(br);
            var texturePath = ReadString(br);
            var material = string.IsNullOrEmpty(texturePath)
                ? null
                : CreateTextureMaterial(Path.Combine(baseDir, texturePath));

            var transform = new MatrixTransform3D(Matrix3D.Identity);
            transform.Freeze();
            parts.Add(new Scene3DPart(mesh, material, transform));
        }

        return parts;
    }

    /// <summary>用贴图创建单向光照材质；贴图缺失时返回 <see langword="null"/>。</summary>
    public static Material? CreateTextureMaterial(string texturePath)
    {
        if (!File.Exists(texturePath)) return null;

        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            image.UriSource = new Uri(texturePath, UriKind.Absolute);
            image.DecodePixelWidth = MaxTextureSize;
            image.EndInit();
            image.Freeze();

            var brush = new ImageBrush(image)
            {
                Stretch = Stretch.Fill,
                ViewportUnits = BrushMappingMode.Absolute,
                Viewport = new System.Windows.Rect(0, 0, 1, 1),
                // OBJ 场景的 UV 常超出 [0,1] 靠重复贴图铺满，必须允许平铺，否则越界区域会变透明。
                TileMode = TileMode.Tile
            };
            brush.Freeze();

            var material = new DiffuseMaterial(brush);
            material.Freeze();
            return material;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static MeshGeometry3D ReadV1(BinaryReader br)
    {
        var vertexCount = br.ReadInt32();
        var triangleCount = br.ReadInt32();

        var positions = new Point3DCollection(vertexCount);
        var normals = new Vector3DCollection(vertexCount);
        var indices = new Int32Collection(triangleCount * 3);

        var buffer = new byte[Math.Max(1, vertexCount) * 12];
        var values = new float[Math.Max(1, vertexCount) * 3];

        br.BaseStream.ReadExactly(buffer, 0, buffer.Length);
        Buffer.BlockCopy(buffer, 0, values, 0, buffer.Length);
        for (var i = 0; i < vertexCount; i++)
        {
            var j = i * 3;
            positions.Add(new Point3D(values[j], values[j + 1], values[j + 2]));
        }

        br.BaseStream.ReadExactly(buffer, 0, buffer.Length);
        Buffer.BlockCopy(buffer, 0, values, 0, buffer.Length);
        for (var i = 0; i < vertexCount; i++)
        {
            var j = i * 3;
            normals.Add(new Vector3D(values[j], values[j + 1], values[j + 2]));
        }

        var indexBuffer = new byte[Math.Max(1, triangleCount) * 12];
        var indexValues = new int[Math.Max(1, triangleCount) * 3];
        br.BaseStream.ReadExactly(indexBuffer, 0, indexBuffer.Length);
        Buffer.BlockCopy(indexBuffer, 0, indexValues, 0, indexBuffer.Length);
        for (var i = 0; i < triangleCount * 3; i++) indices.Add(indexValues[i]);

        return new MeshGeometry3D
        {
            Positions = positions,
            Normals = normals,
            TriangleIndices = indices
        };
    }

    private static MeshGeometry3D ReadV2Mesh(BinaryReader br)
    {
        var vertexCount = br.ReadInt32();
        var triangleCount = br.ReadInt32();

        var positions = new Point3DCollection(vertexCount);
        var normals = new Vector3DCollection(vertexCount);
        var uvs = new PointCollection(vertexCount);

        var buffer = new byte[Math.Max(1, vertexCount) * 12];
        var values = new float[Math.Max(1, vertexCount) * 3];

        br.BaseStream.ReadExactly(buffer, 0, buffer.Length);
        Buffer.BlockCopy(buffer, 0, values, 0, buffer.Length);
        for (var i = 0; i < vertexCount; i++)
        {
            var j = i * 3;
            positions.Add(new Point3D(values[j], values[j + 1], values[j + 2]));
        }

        br.BaseStream.ReadExactly(buffer, 0, buffer.Length);
        Buffer.BlockCopy(buffer, 0, values, 0, buffer.Length);
        for (var i = 0; i < vertexCount; i++)
        {
            var j = i * 3;
            normals.Add(new Vector3D(values[j], values[j + 1], values[j + 2]));
        }

        var uvBuffer = new byte[Math.Max(1, vertexCount) * 8];
        var uvValues = new float[Math.Max(1, vertexCount) * 2];
        br.BaseStream.ReadExactly(uvBuffer, 0, uvBuffer.Length);
        Buffer.BlockCopy(uvBuffer, 0, uvValues, 0, uvBuffer.Length);
        for (var i = 0; i < vertexCount; i++)
            uvs.Add(new System.Windows.Point(uvValues[i * 2], uvValues[i * 2 + 1]));

        var indexBuffer = new byte[Math.Max(1, triangleCount) * 12];
        var indexValues = new int[Math.Max(1, triangleCount) * 3];
        br.BaseStream.ReadExactly(indexBuffer, 0, indexBuffer.Length);
        Buffer.BlockCopy(indexBuffer, 0, indexValues, 0, indexBuffer.Length);

        var indices = new Int32Collection(triangleCount * 3);
        for (var i = 0; i < triangleCount * 3; i++) indices.Add(indexValues[i]);

        return new MeshGeometry3D
        {
            Positions = positions,
            Normals = normals,
            TextureCoordinates = uvs,
            TriangleIndices = indices
        };
    }

    private static string ReadString(BinaryReader br)
    {
        var length = br.ReadInt32();
        if (length <= 0) return string.Empty;
        var bytes = br.ReadBytes(length);
        return Encoding.UTF8.GetString(bytes);
    }
}
