using System.Buffers.Binary;
using System.IO;
using System.Text.Json;

namespace neo_bpsys_wpf.Services.Scene3D;

/// <summary>仅检查 glTF 容器和外部资源清单；几何、材质及动画由 GLTFLoader 解析。</summary>
internal static class GltfResourceManifest
{
    internal static void ValidateLocalFile(string path)
    {
        if (Path.GetExtension(path).ToLowerInvariant() is not (".glb" or ".gltf" or ".bin" or ".png" or ".jpg" or ".jpeg" or ".webp" or ".bmp" or ".tga" or ".dds" or ".spa" or ".sph" or ".pmx" or ".ktx2"))
            throw new InvalidDataException("Unsupported model resource type.");
        var file = new FileInfo(path);
        if (file.Length > 512L * 1024 * 1024) throw new InvalidDataException("Resource exceeds 512 MiB.");
        for (FileSystemInfo? entry = file; entry != null; entry = entry is FileInfo item ? item.Directory : ((DirectoryInfo)entry).Parent)
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Model resources cannot follow reparse points.");
    }

    internal static JsonDocument ReadDocument(string path)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length > 512L * 1024 * 1024) throw new InvalidDataException("Model exceeds 512 MiB.");
        Span<byte> header = stackalloc byte[12];
        stream.ReadExactly(header);
        JsonDocument document;
        if (BinaryPrimitives.ReadUInt32LittleEndian(header) == 0x46546C67)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(header[4..]) != 2 || BinaryPrimitives.ReadUInt32LittleEndian(header[8..]) != stream.Length)
                throw new InvalidDataException("Invalid GLB header.");
            Span<byte> chunk = stackalloc byte[8]; stream.ReadExactly(chunk);
            var length = BinaryPrimitives.ReadUInt32LittleEndian(chunk);
            if (BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]) != 0x4E4F534A || length > 16 * 1024 * 1024 || length > stream.Length - 20)
                throw new InvalidDataException("Invalid GLB JSON chunk.");
            var json = new byte[length]; stream.ReadExactly(json);
            document = JsonDocument.Parse(json);
        }
        else
        {
            if (stream.Length > 16 * 1024 * 1024) throw new InvalidDataException("glTF JSON exceeds 16 MiB.");
            stream.Position = 0; document = JsonDocument.Parse(stream);
        }
        try
        {
            if (document.RootElement.GetProperty("asset").GetProperty("version").GetString() != "2.0")
                throw new InvalidDataException("Only glTF 2.0 is supported.");
            return document;
        }
        catch { document.Dispose(); throw; }
    }

    internal static IEnumerable<string> GetExternalResources(JsonElement document)
    {
        foreach (var section in new[] { "buffers", "images" })
            if (document.TryGetProperty(section, out var items))
                foreach (var item in items.EnumerateArray())
                    if (item.TryGetProperty("uri", out var value) && value.GetString() is { Length: > 0 } uri &&
                        !uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) yield return uri;
    }

    internal static string GetResourcePath(string root, string relative)
    {
        var decoded = Uri.UnescapeDataString(relative);
        if (decoded.Contains('\\') || decoded.Contains('?') || decoded.Contains('#') || decoded.Contains(':') || decoded.StartsWith('/'))
            throw new InvalidDataException("Resource must be a relative local path.");
        foreach (var segment in decoded.Split('/'))
            if (segment.Length == 0 || (segment != "." && segment != ".." &&
                (segment.EndsWith('.') || segment.EndsWith(' ') || segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)))
                throw new InvalidDataException("Unsafe resource path.");
        var directory = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var path = Path.GetFullPath(Path.Combine(directory, decoded.Replace('/', Path.DirectorySeparatorChar)));
        if (!path.StartsWith(directory, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Resource escapes model directory.");
        return path;
    }
}
