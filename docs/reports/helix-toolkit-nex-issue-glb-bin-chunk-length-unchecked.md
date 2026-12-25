# GLB BIN chunk length is used unchecked as an allocation/read count in `Importer.LoadGlbBinaryChunk`

## Summary

- **Severity:** Medium
- **CWE:** CWE-190 (Unchecked narrowing conversion) / CWE-789 (Uncontrolled allocation)
- **Affected version:** HelixToolkit.Nex 1.4.0 (`3876748883007972abdde61651f32e20cafd8ee7`)
- **Affected file:** `Source/HelixToolkit-Nex/HelixToolkit.Nex.glTF/Importer.cs:747-779`

`LoadGlbBinaryChunk` re-parses a GLB file for buffer data, validates only the magic number, and uses untrusted `jsonChunkLength`, `totalLength`, and `binChunkLength` fields: it seeks with an unchecked length, compares the stream position against the file-declared total length rather than the real file size, does not validate chunk types, and casts `binChunkLength` to `int` unchecked before `BinaryReader.ReadBytes`. This allows a tiny GLB to trigger a ~2 GB allocation, a negative read count, or a truncated buffer that later accessors are resolved against.

## Root cause

```csharp
// Importer.cs:752-777
uint magic = reader.ReadUInt32();
if (magic != 0x46546C67) { throw new InvalidDataException("Invalid GLB magic number."); }
uint version = reader.ReadUInt32();
uint totalLength = reader.ReadUInt32();
uint jsonChunkLength = reader.ReadUInt32();
uint jsonChunkType = reader.ReadUInt32(); // 0x4E4F534A = "JSON"
stream.Seek(jsonChunkLength, SeekOrigin.Current); // Skip JSON data

if (stream.Position >= totalLength) { return []; }

uint binChunkLength = reader.ReadUInt32();
uint binChunkType = reader.ReadUInt32(); // 0x004E4942 = "BIN\0"
var binData = reader.ReadBytes((int)binChunkLength);
```

- No validation of `version`, `totalLength` vs `stream.Length`, JSON/BIN chunk types, or chunk length alignment.
- `jsonChunkLength` may point anywhere in the file and `stream.Seek` silently succeeds beyond EOF; subsequent reads return garbage/throw.
- `(int)binChunkLength` wraps to negative for values ≥ `0x80000000` (negative count throws `ArgumentOutOfRangeException`, caught and converted to a diagnostic by caller), while values below `0x80000000` cause `ReadBytes` to allocate up to ~2 GB regardless of remaining bytes.
- `binChunkLength` is not checked against remaining file bytes, producing silently truncated buffers.

## Trigger conditions

- Attacker supplies a `.glb` imported through `Importer.Import` / `ImportAsync` / `PrepareImport` whose glTF declares a buffer without a URI (the normal GLB BIN buffer) and whose chunk headers contain crafted lengths.

## Impact

Denial of service via large managed allocation or exception paths; malformed buffers passed to later bufferView/accessor resolution. Managed `ReadBytes` prevents native memory corruption.

## Suggested fix

- Validate GLB header: magic, `version == 2`, `totalLength <= stream.Length` and `>= 20`.
- Validate both chunk headers: type values (`0x4E4F534A` JSON, `0x004E4942` BIN), length ≤ remaining bytes and 4-byte alignment padding handling.
- Reject `binChunkLength > int.MaxValue`; read at most the validated remaining length.
- Return a diagnostic (`InvalidDataException`) instead of allocating; unify with the GLB container validation used elsewhere.

## Verification

Statically confirmed against the Nex 1.4.0 source; no live execution or exploit was performed.
