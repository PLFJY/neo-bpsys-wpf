using System.Security.Cryptography;
using System.Text;

namespace neo_bpsys_wpf.Helix3D.Services;

/// <summary>Converts supported interchange meshes to a cached glTF 2 binary for the Nex importer.</summary>
internal static class ModelFilePreprocessor
{
    private static readonly HashSet<string> NativeExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".gltf", ".glb" };

    /// <summary>Returns a glTF path the Nex importer can load. Non-glTF files are converted into the local cache.</summary>
    public static string Prepare(string path, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (NativeExtensions.Contains(Path.GetExtension(path))) return GltfPreprocessor.Prepare(path, ct);
        var fullPath = Path.GetFullPath(path);
        var info = new FileInfo(fullPath);
        if (!info.Exists) throw new FileNotFoundException("找不到模型文件。", fullPath);
        var cache = Path.Combine(Path.GetTempPath(), "Helix3D", "converted");
        Directory.CreateDirectory(cache);
        var stamp = $"{fullPath}|{info.Length}|{info.LastWriteTimeUtc.Ticks}|{typeof(ModelFilePreprocessor).Assembly.GetName().Version}";
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(stamp)))[..24];
        var output = Path.Combine(cache, key + ".glb");
        if (File.Exists(output) && new FileInfo(output).Length > 20) return output;

        var temporary = output + ".tmp-" + Guid.NewGuid().ToString("N");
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
            return output;
        }
        catch (Assimp.AssimpException ex)
        {
            throw new InvalidDataException("无法转换模型文件：" + Path.GetFileName(path), ex);
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); } catch (IOException) { }
        }
    }
}
