using System.IO;
using neo_bpsys_wpf.Core;

namespace neo_bpsys_wpf.Services.Scene3D;

/// <summary>创建原始模型与相对依赖的隔离托管副本，不解析渲染数据。</summary>
internal static class Scene3DModelFiles
{
    internal static Task<string> ImportAsync(string path, string category, bool requireGlb) => Task.Run(() =>
    {
        var extension = Path.GetExtension(path).ToLowerInvariant();
        if (requireGlb ? extension != ".glb" : extension is not (".gltf" or ".glb"))
            throw new NotSupportedException("Only glTF 2.0 / GLB is supported.");
        GltfResourceManifest.ValidateLocalFile(path);
        var root = Path.GetFullPath(Path.Combine(AppConstants.AppDataPath, "Scene3D", category)) + Path.DirectorySeparatorChar;
        var directory = Path.Combine(root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var target = Path.Combine(directory, "model" + extension);
            using var document = GltfResourceManifest.ReadDocument(path);
            var dependencies = GltfResourceManifest.GetExternalResources(document.RootElement).Distinct().ToArray();
            if (dependencies.Length > 4096) throw new InvalidDataException("Too many model dependencies.");
            long total = new FileInfo(path).Length;
            File.Copy(path, target);
            foreach (var relative in dependencies)
            {
                var source = GltfResourceManifest.GetResourcePath(Path.GetDirectoryName(Path.GetFullPath(path))!, relative);
                GltfResourceManifest.ValidateLocalFile(source);
                var destination = GltfResourceManifest.GetResourcePath(directory, relative);
                if (destination.Equals(target, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Dependency overwrites model.");
                var length = new FileInfo(source).Length;
                total += length;
                if (length > 512L * 1024 * 1024 || total > 2L * 1024 * 1024 * 1024) throw new InvalidDataException("Model resource size limit exceeded.");
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                if (!File.Exists(destination)) File.Copy(source, destination);
            }
            return target;
        }
        catch
        {
            if (Path.GetFullPath(directory).StartsWith(root, StringComparison.OrdinalIgnoreCase)) Directory.Delete(directory, true);
            throw;
        }
    });
}
