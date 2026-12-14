using System.IO;
using neo_bpsys_wpf.Core;

namespace neo_bpsys_wpf.Services.Scene3D;

/// <summary>创建原始模型与相对依赖的隔离托管副本，不解析渲染数据。</summary>
internal static class Scene3DModelFiles
{
    internal static Task<string> ImportSceneAsync(string path, string resourceDirectory) => Task.Run(() =>
    {
        var extension = Path.GetExtension(path).ToLowerInvariant();
        if (extension is not (".glb" or ".pmx")) throw new NotSupportedException("Only GLB and PMX scenes are supported.");
        if (extension == ".glb") throw new InvalidOperationException("GLB scenes use the glTF import path.");

        var sourceRoot = Path.GetFullPath(resourceDirectory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var sourcePath = Path.GetFullPath(path);
        if (!sourcePath.StartsWith(sourceRoot, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The PMX file must be inside the selected resource directory.");
        GltfResourceManifest.ValidateLocalFile(sourcePath);
        var root = Path.GetFullPath(Path.Combine(AppConstants.AppDataPath, "Scene3D", "Scenes")) + Path.DirectorySeparatorChar;
        var directory = Path.Combine(root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            long total = 0;
            var files = Directory.EnumerateFiles(sourceRoot, "*", SearchOption.AllDirectories).ToArray();
            if (files.Length > 4096) throw new InvalidDataException("The selected PMX resource directory contains too many files.");
            foreach (var source in files)
            {
                var relative = Path.GetRelativePath(sourceRoot, source).Replace('\\', '/');
                var destination = GltfResourceManifest.GetResourcePath(directory, relative);
                var extensionName = Path.GetExtension(source).ToLowerInvariant();
                if (extensionName is not (".pmx" or ".png" or ".jpg" or ".jpeg" or ".webp" or ".bmp" or ".tga" or ".dds" or ".spa" or ".sph")) continue;
                GltfResourceManifest.ValidateLocalFile(source);
                var length = new FileInfo(source).Length;
                total += length;
                if (total > 2L * 1024 * 1024 * 1024) throw new InvalidDataException("PMX resources exceed 2 GiB.");
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(source, destination);
            }
            var relativeModel = Path.GetRelativePath(root, GltfResourceManifest.GetResourcePath(directory,
                Path.GetRelativePath(sourceRoot, sourcePath).Replace('\\', '/'))).Replace('\\', '/');
            return Path.Combine(root, relativeModel.Replace('/', Path.DirectorySeparatorChar));
        }
        catch
        {
            if (Path.GetFullPath(directory).StartsWith(root, StringComparison.OrdinalIgnoreCase)) Directory.Delete(directory, true);
            throw;
        }
    });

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
