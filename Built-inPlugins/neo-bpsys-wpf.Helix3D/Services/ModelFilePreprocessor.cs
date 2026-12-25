using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;

namespace neo_bpsys_wpf.Helix3D.Services;

/// <summary>Converts supported interchange meshes to a cached glTF 2 binary for the Nex importer.</summary>
internal static class ModelFilePreprocessor
{
    private static readonly HashSet<string> NativeExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".gltf", ".glb" };
    private static ILogger Log => PluginLogger.For("neo_bpsys_wpf.Helix3D.Services.ModelFilePreprocessor");

    /// <summary>Returns a glTF path the Nex importer can load. Non-glTF files are converted into the local cache.</summary>
    public static string Prepare(string path, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (NativeExtensions.Contains(Path.GetExtension(path)))
        {
            Log.LogDebug("[Helix3D] 原生模型直接预处理：{Path}", path);
            return GltfPreprocessor.Prepare(path, ct);
        }
        var fullPath = Path.GetFullPath(path);
        var info = new FileInfo(fullPath);
        if (!info.Exists) throw new FileNotFoundException("找不到模型文件。", fullPath);
        var cache = Path.Combine(Path.GetTempPath(), "Helix3D", "converted");
        Directory.CreateDirectory(cache);
        var stamp = $"{fullPath}|{info.Length}|{info.LastWriteTimeUtc.Ticks}|{typeof(ModelFilePreprocessor).Assembly.GetName().Version}";
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(stamp)))[..24];
        var output = Path.Combine(cache, key + ".glb");
        if (IsCompleteGlb(output))
        {
            Log.LogDebug("[Helix3D] 使用已转换模型缓存：{Output}", output);
            return output;
        }

        var temporary = output + ".tmp-" + Guid.NewGuid().ToString("N");
        Log.LogInformation("[Helix3D] 开始转换模型：{Path}", fullPath);
        try
        {
            ct.ThrowIfCancellationRequested();
            using var context = new Assimp.AssimpContext();
            var scene = context.ImportFile(fullPath,
                Assimp.PostProcessSteps.Triangulate | Assimp.PostProcessSteps.GenerateSmoothNormals |
                Assimp.PostProcessSteps.JoinIdenticalVertices | Assimp.PostProcessSteps.ImproveCacheLocality);
            if (scene is null || scene.MeshCount == 0 || !context.ExportFile(scene, temporary, "glb2") || !File.Exists(temporary))
                throw new InvalidDataException("无法转换模型文件：" + Path.GetFileName(path));
            ct.ThrowIfCancellationRequested();
            // Assimp preserves source vertex colors; remove them from converted files too so
            // every model reaches Nex through the same sanitized path as native glTF files.
            var sanitized = GltfPreprocessor.PrepareGlb(temporary, ct);
            if (!string.Equals(sanitized, temporary, StringComparison.OrdinalIgnoreCase) && File.Exists(sanitized))
            {
                File.Move(sanitized, temporary, true);
            }
            File.Move(temporary, output, true);
            Log.LogInformation("[Helix3D] 模型转换完成：{Path} -> {Output}", fullPath, output);
            return output;
        }
        catch (Assimp.AssimpException ex)
        {
            Log.LogError(ex, "[Helix3D] 模型转换失败：{Path}", fullPath);
            throw new InvalidDataException("无法转换模型文件：" + Path.GetFileName(path), ex);
        }
        catch (Exception ex)
        {
            Log.LogError(ex, "[Helix3D] 模型预处理失败：{Path}", fullPath);
            throw;
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); } catch (IOException) { }
        }
    }

    /// <summary>Checks that a converted GLB cache file has a complete header and matching declared length.</summary>
    private static bool IsCompleteGlb(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length < 20) return false;
            var bytes = File.ReadAllBytes(path);
            if (BitConverter.ToUInt32(bytes, 0) != 0x46546C67 || BitConverter.ToUInt32(bytes, 4) != 2) return false;
            if (BitConverter.ToUInt32(bytes, 8) != bytes.Length) return false;
            var jsonLength = BitConverter.ToInt32(bytes, 12);
            var jsonType = BitConverter.ToUInt32(bytes, 16);
            return jsonType == 0x4E4F534A && jsonLength > 0 && 20 + jsonLength <= bytes.Length;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }
}
