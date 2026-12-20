using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace neo_bpsys_wpf.Helix3D.Services;

/// <summary>One parsed glTF animation channel. Values are floats in glTF local axes.</summary>
internal sealed class GltfAnimationChannel
{
    /// <summary>Target node name from the glTF file.</summary>
    public string NodeName { get; init; } = "";
    /// <summary>One of translation, rotation, scale.</summary>
    public string Path { get; init; } = "";
    /// <summary>Interpolation mode (LINEAR, STEP or CUBICSPLINE).</summary>
    public string Interpolation { get; init; } = "LINEAR";
    /// <summary>Key times in seconds.</summary>
    public float[] Times { get; init; } = [];
    /// <summary>Flattened output values. CUBICSPLINE stores in-tangent, value and out-tangent per key.</summary>
    public float[] Values { get; init; } = [];
    /// <summary>Components per value (3 for translation/scale, 4 for rotation).</summary>
    public int Components { get; init; }
}

/// <summary>First (idle) glTF animation baked into a character model.</summary>
internal sealed class GltfAnimationClip
{
    /// <summary>Animation name from the glTF file.</summary>
    public string Name { get; init; } = "";
    /// <summary>Length in seconds.</summary>
    public float Duration { get; init; }
    /// <summary>Channels bound to node names.</summary>
    public IReadOnlyList<GltfAnimationChannel> Channels { get; init; } = [];

    /// <summary>Loads the first animation from a .gltf or .glb file, or null when none exists.</summary>
    public static GltfAnimationClip? Load(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var bytes = File.ReadAllBytes(path);
            ReadOnlyMemory<byte> jsonBytes;
            ReadOnlyMemory<byte> bin = ReadOnlyMemory<byte>.Empty;
            if (bytes.Length >= 12 && BinaryPrimitives.ReadUInt32LittleEndian(bytes) == 0x46546C67)
            {
                var length = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4)), (uint)bytes.Length);
                var offset = 12;
                jsonBytes = ReadOnlyMemory<byte>.Empty;
                while (offset + 8 <= length)
                {
                    var chunkLength = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset));
                    var chunkType = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset + 4));
                    offset += 8;
                    if (chunkLength < 0 || offset + chunkLength > length) break;
                    var chunk = bytes.AsMemory(offset, chunkLength);
                    if (chunkType == 0x4E4F534A) jsonBytes = chunk;
                    else if (chunkType == 0x004E4942) bin = chunk;
                    offset += chunkLength;
                }
                if (jsonBytes.IsEmpty) return null;
            }
            else jsonBytes = bytes;
            using var document = JsonDocument.Parse(jsonBytes);
            var root = document.RootElement;
            if (!root.TryGetProperty("animations", out var animations) || animations.GetArrayLength() == 0) return null;
            var buffers = LoadBuffers(root, path, bin);
            var nodeNames = new List<string>();
            if (root.TryGetProperty("nodes", out var nodes))
            {
                foreach (var node in nodes.EnumerateArray())
                    nodeNames.Add(node.TryGetProperty("name", out var n) && n.GetString() is { Length: > 0 } nodeName ? nodeName : "");
            }
            // Prefer an explicitly named idle/stand clip; otherwise the first baked clip.
            var chosen = animations.EnumerateArray().FirstOrDefault(a =>
                a.TryGetProperty("name", out var n) && IsIdleName(n.GetString()));
            if (chosen.ValueKind == JsonValueKind.Undefined) chosen = animations[0];
            var name = chosen.TryGetProperty("name", out var clipName) ? clipName.GetString() ?? "" : "";
            var samplers = chosen.TryGetProperty("samplers", out var s) ? s : default;
            var channels = new List<GltfAnimationChannel>();
            float duration = 0f;
            if (chosen.TryGetProperty("channels", out var channelList) && samplers.ValueKind == JsonValueKind.Array)
            {
                foreach (var channel in channelList.EnumerateArray())
                {
                    if (!channel.TryGetProperty("target", out var target)) continue;
                    var pathName = target.TryGetProperty("path", out var p) ? p.GetString() ?? "" : "";
                    if (pathName is not ("translation" or "rotation" or "scale")) continue;
                    if (!target.TryGetProperty("node", out var nodeIndexElement) || !nodeIndexElement.TryGetInt32(out var nodeIndex)) continue;
                    if (nodeIndex < 0 || nodeIndex >= nodeNames.Count || string.IsNullOrWhiteSpace(nodeNames[nodeIndex])) continue;
                    if (!channel.TryGetProperty("sampler", out var samplerIndexElement) || !samplerIndexElement.TryGetInt32(out var samplerIndex)) continue;
                    if (samplerIndex < 0 || samplerIndex >= samplers.GetArrayLength()) continue;
                    var sampler = samplers[samplerIndex];
                    if (!sampler.TryGetProperty("input", out var input) || !input.TryGetInt32(out var inputAccessor)) continue;
                    if (!sampler.TryGetProperty("output", out var output) || !output.TryGetInt32(out var outputAccessor)) continue;
                    var times = ReadAccessor(root, buffers, inputAccessor, 1);
                    var values = ReadAccessor(root, buffers, outputAccessor, out var components);
                    if (times.Length == 0) continue;
                    duration = MathF.Max(duration, times[^1]);
                    channels.Add(new GltfAnimationChannel
                    {
                        NodeName = nodeNames[nodeIndex],
                        Path = pathName,
                        Interpolation = sampler.TryGetProperty("interpolation", out var interp) ? interp.GetString() ?? "LINEAR" : "LINEAR",
                        Times = times,
                        Values = values,
                        Components = components
                    });
                }
            }
            return channels.Count == 0 ? null : new GltfAnimationClip { Name = name, Duration = MathF.Max(duration, 0.001f), Channels = channels };
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    private static bool IsIdleName(string? name) =>
        !string.IsNullOrWhiteSpace(name) &&
        (name.Contains("idle", StringComparison.OrdinalIgnoreCase) || name.Contains("stand", StringComparison.OrdinalIgnoreCase) ||
         name.Contains("待机", StringComparison.OrdinalIgnoreCase));

    private static List<ReadOnlyMemory<byte>> LoadBuffers(JsonElement root, string modelPath, ReadOnlyMemory<byte> glbBin)
    {
        var list = new List<ReadOnlyMemory<byte>>();
        if (!root.TryGetProperty("buffers", out var buffers)) return list;
        foreach (var buffer in buffers.EnumerateArray())
        {
            var uri = buffer.TryGetProperty("uri", out var u) ? u.GetString() : null;
            if (string.IsNullOrEmpty(uri))
            {
                list.Add(glbBin);
                continue;
            }
            if (uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                var comma = uri.IndexOf(',');
                list.Add(comma >= 0 ? Convert.FromBase64String(uri[(comma + 1)..]) : ReadOnlyMemory<byte>.Empty);
                continue;
            }
            var decoded = Uri.UnescapeDataString(uri);
            var path = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(modelPath) ?? ".", decoded));
            list.Add(File.Exists(path) ? File.ReadAllBytes(path) : ReadOnlyMemory<byte>.Empty);
        }
        return list;
    }

    private static float[] ReadAccessor(JsonElement root, List<ReadOnlyMemory<byte>> buffers, int accessorIndex, int expectedComponents)
        => ReadAccessor(root, buffers, accessorIndex, out _, expectedComponents);

    private static float[] ReadAccessor(JsonElement root, List<ReadOnlyMemory<byte>> buffers, int accessorIndex, out int components, int expectedComponents = 0)
    {
        components = 0;
        if (!root.TryGetProperty("accessors", out var accessors) || accessorIndex < 0 || accessorIndex >= accessors.GetArrayLength()) return [];
        var accessor = accessors[accessorIndex];
        var count = accessor.TryGetProperty("count", out var c) ? c.GetInt32() : 0;
        var type = accessor.TryGetProperty("type", out var t) ? t.GetString() ?? "" : "";
        components = type switch { "SCALAR" => 1, "VEC2" => 2, "VEC3" => 3, "VEC4" => 4, _ => 0 };
        if (components == 0 || count <= 0) return [];
        if (expectedComponents > 0 && components != expectedComponents) return [];
        if (!root.TryGetProperty("bufferViews", out var views) || !accessor.TryGetProperty("bufferView", out var bv) ||
            !bv.TryGetInt32(out var viewIndex) || viewIndex < 0 || viewIndex >= views.GetArrayLength()) return [];
        var view = views[viewIndex];
        var bufferIndex = view.TryGetProperty("buffer", out var b) ? b.GetInt32() : -1;
        if (bufferIndex < 0 || bufferIndex >= buffers.Count) return [];
        var buffer = buffers[bufferIndex].Span;
        var viewOffset = view.TryGetProperty("byteOffset", out var vo) ? vo.GetInt32() : 0;
        var viewLength = view.TryGetProperty("byteLength", out var vl) ? vl.GetInt32() : 0;
        var stride = view.TryGetProperty("byteStride", out var bs) ? bs.GetInt32() : 0;
        var componentType = accessor.TryGetProperty("componentType", out var ct) ? ct.GetInt32() : 5126;
        var componentSize = componentType switch { 5120 or 5121 => 1, 5122 or 5123 => 2, 5125 or 5126 => 4, _ => 0 };
        if (componentSize == 0) return [];
        if (stride <= 0) stride = components * componentSize;
        var accessorOffset = accessor.TryGetProperty("byteOffset", out var ao) ? ao.GetInt32() : 0;
        var normalized = accessor.TryGetProperty("normalized", out var norm) && norm.GetBoolean();
        var result = new float[count * components];
        for (var i = 0; i < count; i++)
        {
            var baseOffset = viewOffset + accessorOffset + i * stride;
            if (baseOffset < 0 || baseOffset + components * componentSize > buffer.Length || baseOffset + components * componentSize > viewOffset + viewLength) return [];
            for (var j = 0; j < components; j++)
            {
                var o = baseOffset + j * componentSize;
                result[i * components + j] = componentType switch
                {
                    5126 => BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(buffer.Slice(o, 4))),
                    5125 => BinaryPrimitives.ReadUInt32LittleEndian(buffer.Slice(o, 4)),
                    5123 => normalized ? BinaryPrimitives.ReadUInt16LittleEndian(buffer.Slice(o, 2)) / 65535f : BinaryPrimitives.ReadUInt16LittleEndian(buffer.Slice(o, 2)),
                    5122 => normalized ? MathF.Max(BinaryPrimitives.ReadInt16LittleEndian(buffer.Slice(o, 2)) / 32767f, -1f) : BinaryPrimitives.ReadInt16LittleEndian(buffer.Slice(o, 2)),
                    5121 => normalized ? buffer[o] / 255f : buffer[o],
                    5120 => normalized ? MathF.Max((sbyte)buffer[o] / 127f, -1f) : (sbyte)buffer[o],
                    _ => 0f
                };
            }
        }
        return result;
    }

    /// <summary>Evaluates a channel at time and returns up to four components.</summary>
    public static void Evaluate(GltfAnimationChannel channel, float time, Span<float> destination)
    {
        var components = channel.Components;
        var times = channel.Times;
        var values = channel.Values;
        if (times.Length == 0 || components == 0 || destination.Length < components) return;
        var cubic = channel.Interpolation.Equals("CUBICSPLINE", StringComparison.OrdinalIgnoreCase);
        var stride = cubic ? components * 3 : components;
        var keys = times.Length;
        if (keys == 1 || time <= times[0])
        {
            var offset0 = cubic ? components : 0;
            if (offset0 + components <= values.Length)
                for (var j = 0; j < components; j++) destination[j] = values[offset0 + j];
            return;
        }
        if (time >= times[^1])
        {
            var offset1 = (keys - 1) * stride + (cubic ? components : 0);
            if (offset1 + components <= values.Length)
                for (var j = 0; j < components; j++) destination[j] = values[offset1 + j];
            return;
        }
        var low = 0;
        var high = keys - 1;
        while (high - low > 1)
        {
            var mid = (low + high) / 2;
            if (times[mid] <= time) low = mid; else high = mid;
        }
        var t0 = times[low];
        var t1 = times[high];
        var dt = MathF.Max(t1 - t0, 0.000001f);
        var u = Math.Clamp((time - t0) / dt, 0f, 1f);
        if (channel.Interpolation.Equals("STEP", StringComparison.OrdinalIgnoreCase))
        {
            var offsetStep = low * stride + (cubic ? components : 0);
            if (offsetStep + components <= values.Length)
                for (var j = 0; j < components; j++) destination[j] = values[offsetStep + j];
            return;
        }
        var i0 = low * stride;
        var i1 = high * stride;
        for (var j = 0; j < components; j++)
        {
            if (cubic)
            {
                var p0 = values[i0 + components + j];
                var m0 = values[i0 + j] * dt;
                var p1 = values[i1 + components + j];
                var m1 = values[i1 + components * 2 + j] * dt;
                var u2 = u * u;
                var u3 = u2 * u;
                destination[j] = (2 * u3 - 3 * u2 + 1) * p0 + (u3 - 2 * u2 + u) * m0 +
                                 (-2 * u3 + 3 * u2) * p1 + (u3 - u2) * m1;
            }
            else
            {
                destination[j] = values[i0 + j] + (values[i1 + j] - values[i0 + j]) * u;
            }
        }
    }
}
