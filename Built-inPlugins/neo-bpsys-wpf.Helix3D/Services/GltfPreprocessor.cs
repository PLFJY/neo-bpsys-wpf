using System.Buffers.Binary;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using SkiaSharp;

namespace neo_bpsys_wpf.Helix3D.Services;

/// <summary>Normalizes embedded image data URIs so the glTF importer can stream textures from disk.</summary>
internal static class GltfPreprocessor
{
    private static ILogger Log => PluginLogger.For("neo_bpsys_wpf.Helix3D.Services.GltfPreprocessor");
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
        var fileExtension = Path.GetExtension(path);
        if (string.Equals(fileExtension, ".glb", StringComparison.OrdinalIgnoreCase)) return PrepareGlb(path, ct);
        if (!string.Equals(fileExtension, ".gltf", StringComparison.OrdinalIgnoreCase)) return path;
        var sourceInfo = new FileInfo(path);
        if (!sourceInfo.Exists || sourceInfo.Length > MaxGltfBytes) return path;
        string source;
        try { source = File.ReadAllText(path); }
        catch (Exception ex)
        {
            Log.LogDebug(ex, "[Helix3D] glTF 读取失败，跳过预处理：{Path}", path);
            return path;
        }

        var directory = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(directory)) return path;
        var stem = Path.GetFileNameWithoutExtension(path);
        // The version suffix keeps caches produced by older preprocessors from
        // shadowing fixes for the generated glTF.
        var output = Path.Combine(directory, stem + ".helix10.gltf");
        try
        {
            if (JsonNode.Parse(source) is not JsonObject root) return path;
            // The downstream glTF importer resolves external URIs on its own, so reject
            // escaping references before they can be read by either side.
            ValidateExternalUris(root, directory);
            if (File.Exists(output) && File.GetLastWriteTimeUtc(output) >= LatestInputWrite(path, root, directory))
            {
                Log.LogDebug("[Helix3D] glTF 使用已有预处理缓存：{Output}", output);
                return output;
            }
            var colorsStripped = StripVertexColors(root);
            var geometryNormalized = NormalizeGeometryNodes(root, out var windingFlips);
            var changed = colorsStripped || geometryNormalized;
            var images = root["images"] as JsonArray;
            if (images is null)
            {
                if (!changed) return path;
                if (windingFlips.Count > 0) RewriteBuffersForWinding(root, windingFlips, directory, stem, null, out _);
                WriteAllTextAtomic(output, root.ToJsonString());
                Log.LogInformation("[Helix3D] glTF 预处理完成：source={Source} output={Output} colorsStripped={Colors}", path, output, colorsStripped);
                return output;
            }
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
            // Decoding and re-encoding 30-40 WebP textures is the dominant cost when a
            // character is imported for the first time. Process independent images in
            // parallel on the thread pool; each index writes its own cache file, and the
            // shared JSON tree is only mutated sequentially afterwards.
            var imageObjects = images.Select(n => n as JsonObject).ToArray();
            var handled = new bool[imageObjects.Length];
            var parallelOptions = new ParallelOptions
            {
                CancellationToken = ct,
                MaxDegreeOfParallelism = Math.Max(2, Math.Min(Environment.ProcessorCount, 8))
            };
            Parallel.For(0, imageObjects.Length, parallelOptions, index =>
            {
                if (imageObjects[index] is not { } image) return;
                var name = $"{stem}.helix_tex{index}.png";
                byte[]? output = null;
                if (image["uri"] is JsonValue uriValue && uriValue.TryGetValue<string>(out var uri))
                {
                    if (!uri.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
                    {
                        // Blender/glTF exporters routinely reference WebP textures beside the
                        // glTF. HelixToolkit's image loader does not decode WebP, so normalize
                        // external image files to PNG as well.
                        var isWebp = IsWebp(uri, image);
                        if (!Helix3DUtils.TryResolveUnderRoot(directory, uri, out var externalPath) ||
                            !File.Exists(externalPath)) return;
                        var externalInfo = new FileInfo(externalPath);
                        if (externalInfo.Length > MaxImageBytes)
                        {
                            Log.LogWarning("[Helix3D] 贴图超过大小限制，已替换为占位图：{Path}", externalPath);
                            output = PlaceholderPng;
                        }
                        else
                        {
                            var externalBytes = File.ReadAllBytes(externalPath);
                            if (!isWebp && !NeedsNormalization(externalBytes)) return;
                            var png = ToPng(externalBytes, ct);
                            if (png is null) Log.LogWarning("[Helix3D] 外部贴图解码失败，已使用占位图：{Path}", externalPath);
                            output = png ?? PlaceholderPng;
                        }
                    }
                    else
                    {
                        var comma = uri.IndexOf(',');
                        if (comma < 0) return;
                        var header = uri[..comma];
                        if (!header.Contains(";base64", StringComparison.OrdinalIgnoreCase)) return;
                        var payload = uri[(comma + 1)..];
                        // Base64 expands by 4/3; reject huge payloads before allocating the decoded buffer.
                        byte[]? bytes = payload.Length > MaxImageBytes * 4L / 3L + 8L ? null : Convert.FromBase64String(payload);
                        var png = bytes is null ? null : ToPng(bytes, ct);
                        if (png is null) Log.LogWarning("[Helix3D] 内嵌贴图解码失败，已使用占位图：{Path} index={Index}", path, index);
                        output = png ?? PlaceholderPng;
                    }
                }
                else
                {
                    // glTF 2.0 images may be stored in a bufferView (often WebP via
                    // EXT_texture_webp). HelixToolkit's importer expects a decodable
                    // uri, so extract and convert those images next to the source file.
                    if (image["bufferView"] is not JsonValue viewValue || !viewValue.TryGetValue<int>(out var viewIndex))
                        return;
                    if (bufferViews is null || buffers is null || viewIndex < 0 || viewIndex >= bufferViews.Count ||
                        bufferViews[viewIndex] is not JsonObject view ||
                        view["buffer"] is not JsonValue bufferValue || !bufferValue.TryGetValue<int>(out var bufferIndex) ||
                        bufferIndex < 0 || bufferIndex >= buffers.Count ||
                        buffers[bufferIndex] is not JsonObject buffer ||
                        buffer["uri"] is not JsonValue bufferUriValue || !bufferUriValue.TryGetValue<string>(out var bufferUri) ||
                        bufferUri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                        return;
                    if (!Helix3DUtils.TryResolveUnderRoot(directory, bufferUri, out var bufferPath) ||
                        !File.Exists(bufferPath)) return;
                    var offset = view["byteOffset"] is JsonValue offsetValue && offsetValue.TryGetValue<int>(out var o) ? o : 0;
                    var length = view["byteLength"] is JsonValue lengthValue && lengthValue.TryGetValue<int>(out var l) ? l : 0;
                    if (offset < 0 || length <= 0) return;
                    if (length > MaxImageBytes)
                    {
                        output = PlaceholderPng;
                    }
                    else
                    {
                        using var stream = File.OpenRead(bufferPath);
                        if (offset + length > stream.Length) return;
                        stream.Position = offset;
                        var raw = new byte[length];
                        if (stream.Read(raw, 0, length) != length) return;
                        output = ToPng(raw, ct) ?? PlaceholderPng;
                    }
                }
                if (output is null) return;
                WriteAllBytesAtomic(Path.Combine(directory, name), output);
                handled[index] = true;
            });
            for (var index = 0; index < imageObjects.Length; index++)
            {
                if (!handled[index] || imageObjects[index] is not { } image) continue;
                image["uri"] = $"{stem}.helix_tex{index}.png";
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
            if (windingFlips.Count > 0) RewriteBuffersForWinding(root, windingFlips, directory, stem, null, out _);
            WriteAllTextAtomic(output, root.ToJsonString());
            Log.LogInformation("[Helix3D] glTF 预处理完成：source={Source} output={Output} colorsStripped={Colors}", path, output, colorsStripped);
            return output;
        }
        catch (OperationCanceledException) { throw; }
        catch (InvalidDataException ex)
        {
            Log.LogWarning(ex, "[Helix3D] glTF 预处理被拒绝：{Path}", path);
            throw;
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "[Helix3D] glTF 预处理失败，使用原文件：{Path}", path);
            return path;
        }
    }

    private static bool NeedsNormalization(byte[] bytes)
    {
        try
        {
            var size = ReadImageSize(bytes);
            return size is not null && (size.Value.Width > MaxOutputDimension || size.Value.Height > MaxOutputDimension ||
                                        (long)size.Value.Width * size.Value.Height > 16_000_000L);
        }
        catch { return false; }
    }

    private static SKSizeI? ReadImageSize(byte[] bytes)
    {
        if (bytes.Length == 0 || bytes.Length > MaxImageBytes) return null;
        using var stream = new MemoryStream(bytes, writable: false);
        using var codec = SKCodec.Create(stream);
        if (codec is null) return null;
        var info = codec.Info;
        if (info.Width <= 0 || info.Height <= 0) return null;
        return new SKSizeI(info.Width, info.Height);
    }

    private static byte[]? ToPng(byte[] bytes, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        // WebP and other formats are decoded and normalized to PNG because the
        // HelixToolkit image loader only understands the common PNG/JPEG codecs.
        try
        {
            if (bytes.Length == 0 || bytes.Length > MaxImageBytes) return null;
            var size = ReadImageSize(bytes);
            if (size is null) return null;
            var width = size.Value.Width;
            var height = size.Value.Height;
            if (width > MaxSourceDimension || height > MaxSourceDimension ||
                (long)width * height > MaxSourcePixels) return null;
            var scale = Math.Min(1f, MaxOutputDimension / (float)Math.Max(width, height));
            var target = scale < 1f
                ? new SKSizeI(Math.Max(1, (int)MathF.Round(width * scale)), Math.Max(1, (int)MathF.Round(height * scale)))
                : new SKSizeI(width, height);
            ct.ThrowIfCancellationRequested();
            SKBitmap? bitmap;
            using (var input = new MemoryStream(bytes, writable: false))
            using (var codec = SKCodec.Create(input))
            {
                if (codec is null) return null;
                var targetInfo = new SKImageInfo(target.Width, target.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
                bitmap = SKBitmap.Decode(codec, targetInfo);
                if (bitmap is null)
                {
                    // Some codecs cannot scale while decoding; decode at full size and scale after.
                    using var fullStream = new MemoryStream(bytes, writable: false);
                    using var fullCodec = SKCodec.Create(fullStream);
                    if (fullCodec is null) return null;
                    using var full = SKBitmap.Decode(fullCodec);
                    if (full is null) return null;
                    bitmap = full.Resize(targetInfo, SKSamplingOptions.Default);
                }
            }
            if (bitmap is null) return null;
            using (bitmap)
            {
                using var output = new MemoryStream();
                if (!bitmap.Encode(output, SKEncodedImageFormat.Png, 100)) return null;
                return output.ToArray();
            }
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

    /// <summary>
    /// Removes vertex-color attributes that make the Nex glTF importer stall the GPU
    /// for some models (COLOR_0/COLOR_1 are not used by any of our materials).
    /// </summary>
    private static bool StripVertexColors(JsonObject root)
    {
        var changed = false;
        if (root["meshes"] is not JsonArray meshes) return false;
        foreach (var mesh in meshes.OfType<JsonObject>())
        {
            if (mesh["primitives"] is not JsonArray primitives) continue;
            foreach (var primitive in primitives.OfType<JsonObject>())
            {
                if (primitive["attributes"] is not JsonObject attributes) continue;
                foreach (var name in new[] { "COLOR_0", "COLOR_1", "COLOR_2", "COLOR_3" })
                {
                    if (attributes.Remove(name)) changed = true;
                }
            }
        }
        return changed;
    }

    /// <summary>
    /// Repairs model structures that the Nex glTF importer handles incorrectly: skinned mesh
    /// nodes ignore their local transform per the glTF skinning specification, duplicated
    /// character forms in the same file are reduced to the prefixed primary form, and
    /// non-skinned mirrored meshes are marked double sided so culling does not drop them.
    /// </summary>
    private static bool NormalizeGeometryNodes(JsonObject root, out HashSet<int> windingFlips)
    {
        windingFlips = new HashSet<int>();
        if (root["nodes"] is not JsonArray nodes) return false;
        var changed = false;
        var jointIndices = new HashSet<int>();
        if (root["skins"] is JsonArray skins)
        {
            foreach (var skin in skins.OfType<JsonObject>())
            {
                if (skin["joints"] is not JsonArray joints) continue;
                foreach (var joint in joints)
                    if (joint is JsonValue value && value.TryGetValue<int>(out var jointIndex)) jointIndices.Add(jointIndex);
            }
        }

        // Some official exports contain both a prefixed primary form (for example
        // B_heiwuchang_body, the white form) and an unprefixed duplicate form bound to the
        // same skeleton. Keeping both renders two overlapping characters; drop the
        // unprefixed duplicate mesh nodes from the scene graph.
        var prefixedBases = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < nodes.Count; i++)
        {
            if (nodes[i] is not JsonObject node || node["mesh"] is null) continue;
            var name = node["name"] is JsonValue nameValue && nameValue.TryGetValue<string>(out var n) ? n : null;
            if (name is { Length: > 2 } && char.IsLetter(name[0]) && name[1] == '_')
                prefixedBases.Add(name[2..]);
        }
        var duplicates = new HashSet<int>();
        for (var i = 0; i < nodes.Count; i++)
        {
            if (nodes[i] is not JsonObject node || node["mesh"] is null) continue;
            var name = node["name"] is JsonValue nameValue && nameValue.TryGetValue<string>(out var n) ? n : null;
            if (name is not null && prefixedBases.Contains(name)) duplicates.Add(i);
        }
        if (duplicates.Count > 0)
        {
            if (root["scenes"] is JsonArray scenes)
            {
                foreach (var scene in scenes.OfType<JsonObject>())
                    RemoveNodeReferences(scene, duplicates);
            }
            foreach (var node in nodes.OfType<JsonObject>())
                RemoveNodeReferences(node, duplicates);
            changed = true;
        }

        var materials = root["materials"] as JsonArray;
        for (var i = 0; i < nodes.Count; i++)
        {
            if (nodes[i] is not JsonObject node || node["mesh"] is null) continue;
            if (node["skin"] is not null)
            {
                // glTF specifies that a skinned mesh node's transform is ignored. Nex 1.4
                // instead computes meshWorld * jointWorld * inverse(meshWorld) * IBM, so any
                // remaining node rotation/scale conjugates and distorts the skeleton (wrong
                // pose, mirrored/inside-out geometry, UVs sampled against rotated vertices).
                // Strip the transform from every skinned mesh node; height fitting now
                // measures skinned bounds from the skeleton joints instead of node bounds.
                if (jointIndices.Contains(i) || duplicates.Contains(i)) continue;
                if (HasNegativeDeterminant(node) && node["mesh"] is JsonValue skinnedMeshValue &&
                    skinnedMeshValue.TryGetValue<int>(out var skinnedMeshIndex))
                    windingFlips.Add(skinnedMeshIndex);
                if (node.Remove("matrix")) changed = true;
                if (node.Remove("translation")) changed = true;
                if (node.Remove("rotation")) changed = true;
                if (node.Remove("scale")) changed = true;
            }
            else if (materials is not null && HasNegativeDeterminant(node) &&
                     root["meshes"] is JsonArray meshes && node["mesh"] is JsonValue meshValue &&
                     meshValue.TryGetValue<int>(out var meshIndex) && meshIndex >= 0 && meshIndex < meshes.Count &&
                     meshes[meshIndex] is JsonObject mesh && mesh["primitives"] is JsonArray primitives)
            {
                foreach (var primitive in primitives.OfType<JsonObject>())
                {
                    if (primitive["material"] is not JsonValue materialValue ||
                        !materialValue.TryGetValue<int>(out var materialIndex) ||
                        materialIndex < 0 || materialIndex >= materials.Count ||
                        materials[materialIndex] is not JsonObject material) continue;
                    if (material["doubleSided"] is JsonValue existing && existing.TryGetValue<bool>(out var ds) && ds) continue;
                    material["doubleSided"] = true;
                    changed = true;
                }
            }
        }
        return changed;
    }

    /// <summary>
    /// Reverses triangle winding for meshes whose skinned node transform was stripped while
    /// carrying a negative determinant. Removing a mirroring transform without reversing the
    /// winding turns the outside of the mesh into back faces, which single-sided PBR materials
    /// then cull, leaving holes that reveal the opposite side of the model.
    /// </summary>
    private static void RewriteBuffersForWinding(JsonObject root, HashSet<int> meshes, string directory,
        string stem, byte[]? glbBuffer, out byte[]? newGlbBuffer)
    {
        newGlbBuffer = null;
        if (root["buffers"] is not JsonArray buffers || root["bufferViews"] is not JsonArray views ||
            root["accessors"] is not JsonArray accessors) return;
        var loaded = new Dictionary<int, byte[]>();
        var dirty = new HashSet<int>();

        byte[]? LoadBuffer(int index)
        {
            if (index < 0 || index >= buffers.Count || buffers[index] is not JsonObject buffer) return null;
            if (loaded.TryGetValue(index, out var existing)) return existing;
            if (glbBuffer is not null && index == 0 && buffer["uri"] is null)
            {
                var glbCopy = (byte[])glbBuffer.Clone();
                loaded[index] = glbCopy;
                return glbCopy;
            }
            if (buffer["uri"] is not JsonValue uriValue || !uriValue.TryGetValue<string>(out var uri)) return null;
            byte[]? bytes = null;
            if (uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                var comma = uri.IndexOf(',');
                if (comma < 0 || !uri[..comma].Contains(";base64", StringComparison.OrdinalIgnoreCase)) return null;
                try { bytes = Convert.FromBase64String(uri[(comma + 1)..]); }
                catch (FormatException) { return null; }
            }
            else if (Helix3DUtils.TryResolveUnderRoot(directory, uri, out var bufferPath) && File.Exists(bufferPath))
            {
                bytes = File.ReadAllBytes(bufferPath);
            }
            if (bytes is null) return null;
            loaded[index] = bytes;
            return bytes;
        }

        foreach (var meshIndex in meshes)
        {
            if (root["meshes"] is not JsonArray meshArray || meshIndex < 0 || meshIndex >= meshArray.Count ||
                meshArray[meshIndex] is not JsonObject mesh || mesh["primitives"] is not JsonArray primitives) continue;
            foreach (var primitive in primitives.OfType<JsonObject>())
            {
                var mode = 4;
                if (primitive["mode"] is JsonValue modeValue && !modeValue.TryGetValue<int>(out mode)) continue;
                if (mode != 4) continue;
                if (primitive["indices"] is not JsonValue indicesValue || !indicesValue.TryGetValue<int>(out var accessorIndex) ||
                    accessorIndex < 0 || accessorIndex >= accessors.Count ||
                    accessors[accessorIndex] is not JsonObject accessor ||
                    accessor["bufferView"] is not JsonValue viewValue || !viewValue.TryGetValue<int>(out var viewIndex) ||
                    viewIndex < 0 || viewIndex >= views.Count || views[viewIndex] is not JsonObject view ||
                    view["buffer"] is not JsonValue bufferValue || !bufferValue.TryGetValue<int>(out var bufferIndex) ||
                    accessor["componentType"] is not JsonValue componentValue || !componentValue.TryGetValue<int>(out var componentType) ||
                    accessor["count"] is not JsonValue countValue || !countValue.TryGetValue<int>(out var count)) continue;
                var elementSize = componentType switch { 5121 => 1, 5123 => 2, 5125 => 4, _ => 0 };
                if (elementSize == 0 || count < 3 || count % 3 != 0) continue;
                var stride = elementSize;
                if (view["byteStride"] is JsonValue strideValue && strideValue.TryGetValue<int>(out var declaredStride) &&
                    declaredStride != elementSize) continue;
                var viewOffset = view["byteOffset"] is JsonValue viewOffsetValue && viewOffsetValue.TryGetValue<int>(out var vo) ? vo : 0;
                var accessorOffset = accessor["byteOffset"] is JsonValue accessorOffsetValue && accessorOffsetValue.TryGetValue<int>(out var ao) ? ao : 0;
                var data = LoadBuffer(bufferIndex);
                if (data is null) continue;
                var start = (long)viewOffset + accessorOffset;
                var required = (long)count * stride;
                if (start < 0 || required < 0 || start + required > data.Length) continue;
                for (var triangle = 0; triangle < count; triangle += 3)
                {
                    var first = (int)(start + (long)(triangle + 1) * stride);
                    var second = first + stride;
                    for (var b = 0; b < elementSize; b++)
                        (data[first + b], data[second + b]) = (data[second + b], data[first + b]);
                }
                dirty.Add(bufferIndex);
            }
        }

        foreach (var index in dirty)
        {
            if (buffers[index] is not JsonObject buffer) continue;
            var data = loaded[index];
            if (glbBuffer is not null && index == 0 && buffer["uri"] is null)
            {
                newGlbBuffer = data;
                continue;
            }
            var name = $"{stem}.helix10.buf{index}.bin";
            WriteAllBytesAtomic(Path.Combine(directory, name), data);
            buffer["uri"] = name;
            buffer["byteLength"] = data.Length;
        }
    }

    private static void RemoveNodeReferences(JsonObject owner, HashSet<int> removed)
    {
        foreach (var key in new[] { "children", "nodes" })
        {
            if (owner[key] is not JsonArray list) continue;
            for (var i = list.Count - 1; i >= 0; i--)
            {
                if (list[i] is JsonValue value && value.TryGetValue<int>(out var index) && removed.Contains(index))
                    list.RemoveAt(i);
            }
        }
    }

    private static bool HasNegativeDeterminant(JsonObject node)
    {
        if (node["matrix"] is JsonArray matrix && matrix.Count == 16)
        {
            var m = new double[16];
            for (var i = 0; i < 16; i++)
                if (matrix[i] is not JsonValue value || !value.TryGetValue<double>(out m[i])) return false;
            var det = m[0] * (m[5] * m[10] - m[6] * m[9])
                      - m[4] * (m[1] * m[10] - m[2] * m[9])
                      + m[8] * (m[1] * m[6] - m[2] * m[5]);
            return det < 0;
        }
        if (node["scale"] is not JsonArray scale || scale.Count != 3) return false;
        var product = 1d;
        foreach (var component in scale)
        {
            if (component is not JsonValue value || !value.TryGetValue<double>(out var s)) return false;
            product *= s;
        }
        return product < 0;
    }

    /// <summary>Strips unsupported vertex-color attributes from a binary glTF file into a cached counterpart.</summary>
    public static string PrepareGlb(string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var sourceInfo = new FileInfo(path);
        if (!sourceInfo.Exists || sourceInfo.Length > MaxGltfBytes || sourceInfo.Length < 20) return path;
        var directory = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(directory)) return path;
        var stem = Path.GetFileNameWithoutExtension(path);
        var output = Path.Combine(directory, stem + ".helix10.glb");
        try
        {
            var bytes = File.ReadAllBytes(path);
            if (BitConverter.ToUInt32(bytes, 0) != 0x46546C67 || BitConverter.ToUInt32(bytes, 4) != 2) return path;
            var declared = (int)Math.Min((uint)bytes.Length, BitConverter.ToUInt32(bytes, 8));
            if (declared < 20) return path;
            var jsonLength = BitConverter.ToInt32(bytes, 12);
            var jsonType = BitConverter.ToUInt32(bytes, 16);
            if (jsonType != 0x4E4F534A || jsonLength <= 0 || 20 + jsonLength > declared) return path;
            var json = Encoding.UTF8.GetString(bytes, 20, jsonLength);
            if (JsonNode.Parse(json) is not JsonObject root) return path;
            ValidateExternalUris(root, directory);
            if (File.Exists(output) && File.GetLastWriteTimeUtc(output) >= sourceInfo.LastWriteTimeUtc)
            {
                Log.LogDebug("[Helix3D] GLB 使用已有预处理缓存：{Output}", output);
                return output;
            }
            var changed = StripVertexColors(root);
            changed |= NormalizeGeometryNodes(root, out var windingFlips);
            if (!changed) return path;
            var newJson = Encoding.UTF8.GetBytes(root.ToJsonString());
            var paddedLength = (newJson.Length + 3) & ~3;
            var tailOffset = 20 + jsonLength;
            var tailLength = declared - tailOffset;
            var tail = new byte[tailLength];
            Buffer.BlockCopy(bytes, tailOffset, tail, 0, tailLength);
            if (windingFlips.Count > 0)
                RewriteBuffersForWinding(root, windingFlips, directory, stem, tail, out tail);
            var newTotal = 12 + 8 + paddedLength + tailLength;
            var result = new byte[newTotal];
            BitConverter.GetBytes(0x46546C67u).CopyTo(result, 0);
            BitConverter.GetBytes(2u).CopyTo(result, 4);
            BitConverter.GetBytes((uint)newTotal).CopyTo(result, 8);
            BitConverter.GetBytes(paddedLength).CopyTo(result, 12);
            BitConverter.GetBytes(0x4E4F534Au).CopyTo(result, 16);
            newJson.CopyTo(result, 20);
            for (var i = newJson.Length; i < paddedLength; i++) result[20 + i] = 0x20;
            tail.CopyTo(result, 20 + paddedLength);
            WriteAllBytesAtomic(output, result);
            Log.LogInformation("[Helix3D] GLB 预处理完成：source={Source} output={Output}", path, output);
            return output;
        }
        catch (OperationCanceledException) { throw; }
        catch (InvalidDataException ex)
        {
            Log.LogWarning(ex, "[Helix3D] GLB 预处理被拒绝：{Path}", path);
            throw;
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "[Helix3D] GLB 预处理失败，使用原文件：{Path}", path);
            return path;
        }
    }

    private static void ValidateExternalUris(JsonObject root, string directory)
    {
        foreach (var buffer in (root["buffers"] as JsonArray)?.OfType<JsonObject>() ?? [])
            ValidateExternalUri(buffer["uri"], directory);
        foreach (var image in (root["images"] as JsonArray)?.OfType<JsonObject>() ?? [])
            ValidateExternalUri(image["uri"], directory);
    }

    /// <summary>Writes a cache file atomically so another reader never observes a partial file.</summary>
    private static void WriteAllTextAtomic(string path, string contents)
    {
        var temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temporary, contents, new UTF8Encoding(false));
            File.Move(temporary, path, true);
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); } catch (IOException) { }
        }
    }

    /// <summary>Writes a cache file atomically so another reader never observes a partial file.</summary>
    private static void WriteAllBytesAtomic(string path, byte[] contents)
    {
        var temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(temporary, contents);
            File.Move(temporary, path, true);
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); } catch (IOException) { }
        }
    }

    private static void ValidateExternalUri(JsonNode? node, string directory)
    {
        if (node is not JsonValue value || !value.TryGetValue<string>(out var uri) || string.IsNullOrEmpty(uri)) return;
        if (uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return;
        if (!Helix3DUtils.TryResolveUnderRoot(directory, uri, out _))
            throw new InvalidDataException("模型引用了模型目录之外的资源，已拒绝导入。");
    }

    private static DateTime LatestInputWrite(string path, JsonObject root, string directory)
    {
        var latest = File.GetLastWriteTimeUtc(path);
        foreach (var buffer in (root["buffers"] as JsonArray)?.OfType<JsonObject>() ?? [])
        {
            if (buffer["uri"] is not JsonValue value || !value.TryGetValue<string>(out var uri) ||
                uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) continue;
            if (Helix3DUtils.TryResolveUnderRoot(directory, uri, out var file) && File.Exists(file))
                latest = latest > File.GetLastWriteTimeUtc(file) ? latest : File.GetLastWriteTimeUtc(file);
        }
        foreach (var image in (root["images"] as JsonArray)?.OfType<JsonObject>() ?? [])
        {
            if (image["uri"] is not JsonValue value || !value.TryGetValue<string>(out var uri) ||
                uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) continue;
            if (Helix3DUtils.TryResolveUnderRoot(directory, uri, out var file) && File.Exists(file))
                latest = latest > File.GetLastWriteTimeUtc(file) ? latest : File.GetLastWriteTimeUtc(file);
        }
        return latest;
    }
}
