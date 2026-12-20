using System.Text;
using System.Text.Json.Nodes;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats;
using SixLabors.ImageSharp.Formats.Png;

namespace neo_bpsys_wpf.Helix3D.Services;

/// <summary>Normalizes embedded image data URIs so the glTF importer can stream textures from disk.</summary>
internal static class GltfPreprocessor
{
    private const long MaxImageBytes = 64L * 1024 * 1024;
    private const long MaxGltfBytes = 64L * 1024 * 1024;
    private const int MaxSourceDimension = 8192;
    private const long MaxSourcePixels = 64_000_000;
    // Several characters can be on stage at once.  2048² RGBA textures multiply into
    // hundreds of megabytes and can stall the GPU driver while uploading, so cap the
    // working copy at 1024 (the source file is never modified).
    private const int MaxOutputDimension = 1024;
    // A 1x1 transparent PNG used instead of an undecodable or dangerously large embedded texture.
    private static readonly byte[] PlaceholderPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");

    /// <summary>Returns a glTF path with its embedded images extracted beside the file.</summary>
    public static string Prepare(string path, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!string.Equals(Path.GetExtension(path), ".gltf", StringComparison.OrdinalIgnoreCase)) return path;
        var sourceInfo = new FileInfo(path);
        if (!sourceInfo.Exists || sourceInfo.Length > MaxGltfBytes) return path;
        string source;
        try { source = File.ReadAllText(path); }
        catch { return path; }

        var directory = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(directory)) return path;
        var stem = Path.GetFileNameWithoutExtension(path);
        // The version suffix keeps caches produced by older preprocessors from
        // shadowing fixes for the generated glTF.
        var output = Path.Combine(directory, stem + ".helix4.gltf");
        try
        {
            if (File.Exists(output) && File.GetLastWriteTimeUtc(output) >= LatestInputWrite(path, source, directory))
                return output;
            if (JsonNode.Parse(source) is not JsonObject root || root["images"] is not JsonArray images)
                return path;
            var changed = false;
            var buffers = root["buffers"] as JsonArray;
            var bufferViews = root["bufferViews"] as JsonArray;
            var textures = root["textures"] as JsonArray;
            foreach (var texture in textures?.OfType<JsonObject>() ?? [])
            {
                if (texture["extensions"] is JsonObject ext &&
                    ext["EXT_texture_webp"] is JsonObject webp &&
                    webp["source"] is JsonValue sourceValue &&
                    sourceValue.TryGetValue<int>(out var webpSource))
                {
                    texture["source"] = webpSource;
                    ext.Remove("EXT_texture_webp");
                    if (ext.Count == 0) texture.Remove("extensions");
                    changed = true;
                }
            }
            for (var index = 0; index < images.Count; index++)
            {
                ct.ThrowIfCancellationRequested();
                if (images[index] is not JsonObject image)
                    continue;
                var name = $"{stem}.helix_tex{index}.png";
                if (image["uri"] is JsonValue uriValue && uriValue.TryGetValue<string>(out var uri))
                {
                    if (!uri.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
                    {
                        // Blender/glTF exporters routinely reference WebP textures beside the
                        // glTF. HelixToolkit's image loader does not decode WebP, so normalize
                        // external image files to PNG as well.
                        var isWebp = IsWebp(uri, image);
                        var externalPath = Path.Combine(directory, Uri.UnescapeDataString(uri));
                        if (!File.Exists(externalPath)) continue;
                        var externalInfo = new FileInfo(externalPath);
                        if (externalInfo.Length > MaxImageBytes)
                        {
                            // Never hand an oversized texture to the GPU importer. Replace it
                            // with a tiny transparent image so the rest of the model still loads.
                            File.WriteAllBytes(Path.Combine(directory, name), PlaceholderPng);
                            image["uri"] = name;
                            image.Remove("bufferView");
                            image.Remove("mimeType");
                            changed = true;
                            continue;
                        }
                        var externalBytes = File.ReadAllBytes(externalPath);
                        if (!isWebp && !NeedsNormalization(externalBytes))
                            continue;
                        var externalPng = ToPng(externalBytes, ct) ?? PlaceholderPng;
                        File.WriteAllBytes(Path.Combine(directory, name), externalPng);
                        image["uri"] = name;
                        image.Remove("bufferView");
                        image.Remove("mimeType");
                        changed = true;
                        continue;
                    }
                    var comma = uri.IndexOf(',');
                    if (comma < 0) continue;
                    var header = uri[..comma];
                    if (!header.Contains(";base64", StringComparison.OrdinalIgnoreCase)) continue;
                    var payload = uri[(comma + 1)..];
                    // Base64 expands by 4/3; reject huge payloads before allocating the decoded buffer.
                    byte[]? bytes = payload.Length > MaxImageBytes * 4L / 3L + 8L ? null : Convert.FromBase64String(payload);
                    var decodedPng = bytes is null ? null : ToPng(bytes, ct);
                    if (decodedPng is null) decodedPng = PlaceholderPng;
                    File.WriteAllBytes(Path.Combine(directory, name), decodedPng);
                    image["uri"] = name;
                    image.Remove("bufferView");
                    image.Remove("mimeType");
                    changed = true;
                    continue;
                }

                // glTF 2.0 images may be stored in a bufferView (often WebP via
                // EXT_texture_webp). HelixToolkit's importer expects a decodable
                // uri, so extract and convert those images next to the source file.
                if (image["bufferView"] is not JsonValue viewValue || !viewValue.TryGetValue<int>(out var viewIndex))
                    continue;
                if (bufferViews is null || buffers is null || viewIndex < 0 || viewIndex >= bufferViews.Count ||
                    bufferViews[viewIndex] is not JsonObject view ||
                    view["buffer"] is not JsonValue bufferValue || !bufferValue.TryGetValue<int>(out var bufferIndex) ||
                    bufferIndex < 0 || bufferIndex >= buffers.Count ||
                    buffers[bufferIndex] is not JsonObject buffer ||
                    buffer["uri"] is not JsonValue bufferUriValue || !bufferUriValue.TryGetValue<string>(out var bufferUri) ||
                    bufferUri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                    continue;
                var bufferPath = Path.Combine(directory, Uri.UnescapeDataString(bufferUri));
                if (!File.Exists(bufferPath)) continue;
                var offset = view["byteOffset"] is JsonValue offsetValue && offsetValue.TryGetValue<int>(out var o) ? o : 0;
                var length = view["byteLength"] is JsonValue lengthValue && lengthValue.TryGetValue<int>(out var l) ? l : 0;
                if (offset < 0 || length <= 0) continue;
                if (length > MaxImageBytes) { File.WriteAllBytes(Path.Combine(directory, name), PlaceholderPng); image["uri"] = name; image.Remove("bufferView"); image.Remove("mimeType"); changed = true; continue; }
                using var stream = File.OpenRead(bufferPath);
                if (offset + length > stream.Length) continue;
                stream.Position = offset;
                var raw = new byte[length];
                if (stream.Read(raw, 0, length) != length) continue;
                var png = ToPng(raw, ct) ?? PlaceholderPng;
                File.WriteAllBytes(Path.Combine(directory, name), png);
                image["uri"] = name;
                image.Remove("bufferView");
                image.Remove("mimeType");
                changed = true;
            }
            if (changed)
            {
                foreach (var key in new[] { "extensionsRequired", "extensionsUsed" })
                {
                    if (root[key] is JsonArray extensions)
                    {
                        foreach (var extension in extensions.OfType<JsonValue>()
                                     .Where(v => v.TryGetValue<string>(out var name) && name == "EXT_texture_webp")
                                     .ToList())
                            extensions.Remove(extension);
                        if (extensions.Count == 0) root.Remove(key);
                    }
                }
            }
            if (!changed) return path;
            File.WriteAllText(output, root.ToJsonString(), new UTF8Encoding(false));
            return output;
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            return path;
        }
    }

    private static bool NeedsNormalization(byte[] bytes)
    {
        try
        {
            var info = Image.Identify(bytes);
            return info is not null && (info.Width > MaxOutputDimension || info.Height > MaxOutputDimension ||
                                        (long)info.Width * info.Height > 16_000_000L);
        }
        catch { return false; }
    }

    private static byte[]? ToPng(byte[] bytes, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        // WebP and other formats are decoded and normalized to PNG because the
        // HelixToolkit image loader only understands the common PNG/JPEG codecs.
        try
        {
            if (bytes.Length == 0 || bytes.Length > MaxImageBytes) return null;
            var info = Image.Identify(bytes);
            if (info is null || info.Width <= 0 || info.Height <= 0) return null;
            if (info.Width > MaxSourceDimension || info.Height > MaxSourceDimension ||
                (long)info.Width * info.Height > MaxSourcePixels) return null;
            var scale = Math.Min(1f, MaxOutputDimension / (float)Math.Max(info.Width, info.Height));
            var target = scale < 1f
                ? new Size(Math.Max(1, (int)MathF.Round(info.Width * scale)), Math.Max(1, (int)MathF.Round(info.Height * scale)))
                : (Size?)null;
            var options = new DecoderOptions { MaxFrames = 1, SkipMetadata = true, TargetSize = target };
            using var input = new MemoryStream(bytes, writable: false);
            using var image = Image.Load(options, input);
            ct.ThrowIfCancellationRequested();
            using var output = new MemoryStream();
            image.Save(output, new PngEncoder());
            return output.ToArray();
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            return null;
        }
    }

    private static bool IsWebp(string uri, JsonObject image)
    {
        if (uri.EndsWith(".webp", StringComparison.OrdinalIgnoreCase)) return true;
        if (image["mimeType"] is JsonValue mimeValue && mimeValue.TryGetValue<string>(out var mime) &&
            mime.Equals("image/webp", StringComparison.OrdinalIgnoreCase)) return true;
        var query = uri.IndexOfAny(['?', '#']);
        return query > 0 && uri[..query].EndsWith(".webp", StringComparison.OrdinalIgnoreCase);
    }

    private static DateTime LatestInputWrite(string path, string source, string directory)
    {
        var latest = File.GetLastWriteTimeUtc(path);
        if (JsonNode.Parse(source) is not JsonObject root) return latest;
        foreach (var buffer in (root["buffers"] as JsonArray)?.OfType<JsonObject>() ?? [])
        {
            if (buffer["uri"] is not JsonValue value || !value.TryGetValue<string>(out var uri) ||
                uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) continue;
            var file = Path.Combine(directory, Uri.UnescapeDataString(uri));
            if (File.Exists(file)) latest = latest > File.GetLastWriteTimeUtc(file) ? latest : File.GetLastWriteTimeUtc(file);
        }
        foreach (var image in (root["images"] as JsonArray)?.OfType<JsonObject>() ?? [])
        {
            if (image["uri"] is not JsonValue value || !value.TryGetValue<string>(out var uri) ||
                uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) continue;
            var file = Path.Combine(directory, Uri.UnescapeDataString(uri));
            if (File.Exists(file)) latest = latest > File.GetLastWriteTimeUtc(file) ? latest : File.GetLastWriteTimeUtc(file);
        }
        return latest;
    }
}
