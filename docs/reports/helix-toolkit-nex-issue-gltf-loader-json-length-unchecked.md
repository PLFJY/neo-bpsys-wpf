# GLB JSON chunk length is used unchecked as an allocation/read count in `GltfModelLoader.ReadJson`

## Summary

- **Severity:** Low
- **CWE:** CWE-190 (Unchecked narrowing conversion) / CWE-789 (Uncontrolled allocation)
- **Affected version:** HelixToolkit.Nex 1.4.0 (`3876748883007972abdde61651f32e20cafd8ee7`)
- **Affected file:** `Source/HelixToolkit-Nex/HelixToolkit.Nex.glTF/Internal/GltfModelLoader.cs:40-53`

`GltfModelLoader.ReadJson` reads the GLB JSON chunk by seeking 12 bytes without validating the GLB header (magic, version, total length) and then passes the attacker-controlled `uint` JSON chunk length through an unchecked `(int)` cast directly into `BinaryReader.ReadBytes`. A tiny file declaring a length up to `Int32.MaxValue` causes a large transient allocation; a negative wrapped length throws `ArgumentOutOfRangeException`. Callers catch exceptions and convert them to diagnostics, so this is mainly a transient allocation/DoS issue.

## Root cause

```csharp
// GltfModelLoader.cs:40-53
private static string ReadJson(string filePath)
{
    if (!Path.GetExtension(filePath).Equals(".glb", StringComparison.OrdinalIgnoreCase))
    {
        return File.ReadAllText(filePath, Encoding.UTF8);
    }
    using var stream = File.OpenRead(filePath);
    using var reader = new BinaryReader(stream);
    stream.Seek(12, SeekOrigin.Begin); // magic, version, length
    var jsonLength = reader.ReadUInt32();
    reader.ReadUInt32(); // chunk type
    return Encoding.UTF8.GetString(reader.ReadBytes((int)jsonLength));
}
```

- The GLB header magic (`glTF`), version, and `totalLength` are never validated here, unlike `Importer.LoadGlbBinaryChunk`, which at least checks the magic.
- The chunk type is discarded without checking for `0x4E4F534A` ("JSON").
- The JSON chunk length is not checked against the real file length or remaining bytes.
- The unchecked cast converts lengths ≥ `0x80000000` to negative counts (exception from `ReadBytes`); lengths below that cause `ReadBytes` to allocate a buffer of up to ~2 GB even for a short file.

## Trigger conditions

- Attacker supplies a `.glb` imported through `Importer.Import` / `ImportAsync` / `PrepareImport`, with a crafted JSON chunk length (e.g. `0x7FFFFFFF`) and a small actual file.

## Impact

Denial of service via large managed allocation/exceptions during GLB parsing; malformed framing accepted and passed to later parsing stages. Managed `ReadBytes` bounds prevent native memory corruption.

## Suggested fix

- Validate the 12-byte GLB header (`magic == 0x46546C67`, `version == 2`, `totalLength <= stream.Length`, minimum length 20) before reading chunks.
- Validate the first chunk header: `jsonLength` ≤ real remaining file bytes, chunk type `0x4E4F534A`, and 4-byte alignment/padding per GLB spec.
- Reject lengths > `int.MaxValue` and decode only from the bounded slice.
- Reuse a single validated GLB container parser shared with `Importer.LoadGlbBinaryChunk`.

## Verification

Statically confirmed against the Nex 1.4.0 source; no live execution or exploit was performed.
