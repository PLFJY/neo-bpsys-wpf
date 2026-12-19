using System.Text;
using System.Text.Json.Nodes;

namespace neo_bpsys_wpf.Helix3D.Services;

/// <summary>Normalizes embedded image data URIs so the glTF importer can stream textures from disk.</summary>
internal static class GltfPreprocessor
{
    /// <summary>Returns a glTF path with its embedded images extracted beside the file.</summary>
    public static string Prepare(string path)
    {
        if (!string.Equals(Path.GetExtension(path), ".gltf", StringComparison.OrdinalIgnoreCase)) return path;
        string source;
        try { source = File.ReadAllText(path); }
        catch { return path; }
        if (!source.Contains("data:image/", StringComparison.OrdinalIgnoreCase)) return path;

        var directory = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(directory)) return path;
        var stem = Path.GetFileNameWithoutExtension(path);
        var output = Path.Combine(directory, stem + ".helix.gltf");
        try
        {
            if (File.Exists(output) && File.GetLastWriteTimeUtc(output) >= File.GetLastWriteTimeUtc(path))
                return output;
            if (JsonNode.Parse(source) is not JsonObject root || root["images"] is not JsonArray images)
                return path;
            var changed = false;
            for (var index = 0; index < images.Count; index++)
            {
                if (images[index] is not JsonObject image || image["uri"]?.GetValue<string>() is not { } uri)
                    continue;
                if (!uri.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)) continue;
                var comma = uri.IndexOf(',');
                if (comma < 0) continue;
                var header = uri[..comma];
                if (!header.Contains(";base64", StringComparison.OrdinalIgnoreCase)) continue;
                var extension = header.Contains("png", StringComparison.OrdinalIgnoreCase) ? ".png" : ".jpg";
                var name = $"{stem}.helix_tex{index}{extension}";
                var bytes = Convert.FromBase64String(uri[(comma + 1)..]);
                File.WriteAllBytes(Path.Combine(directory, name), bytes);
                image["uri"] = name;
                changed = true;
            }
            if (!changed) return path;
            File.WriteAllText(output, root.ToJsonString(), new UTF8Encoding(false));
            return output;
        }
        catch
        {
            return path;
        }
    }
}
