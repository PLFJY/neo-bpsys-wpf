# glTF buffer URI path traversal allows arbitrary file read via `Importer.LoadBufferData`

## Summary

- **Severity:** High
- **CWE:** CWE-22 (Path Traversal)
- **Affected version:** HelixToolkit.Nex 1.4.0 (`3876748883007972abdde61651f32e20cafd8ee7`)
- **Affected file:** `Source/HelixToolkit-Nex/HelixToolkit.Nex.glTF/Importer.cs:524-542` (sync) and the async twin near line 640

External glTF buffer URIs are URL-decoded and passed directly to `Path.Combine(baseDirectory, decodedUri)` + `Path.GetFullPath`, without rejecting rooted paths or verifying containment inside the glTF's directory. A malicious `.gltf`/`.glb` can therefore reference arbitrary files as binary buffers; the importer reads them with `File.ReadAllBytes` / `ReadAllBytesAsync`.

## Root cause

```csharp
// Importer.cs:523-542
// External .bin file
string decodedUri = Uri.UnescapeDataString(uri);
string binPath = Path.GetFullPath(Path.Combine(baseDirectory, decodedUri));

if (!File.Exists(binPath))
{
    ...
    return null;
}

try
{
    bufferData[i] = File.ReadAllBytes(binPath);
}
```

`Path.Combine` returns `decodedUri` unchanged when it is rooted, and `Path.GetFullPath` does not enforce any root directory. `..` segments escape the base directory. The async path uses the same path construction and `File.ReadAllBytesAsync`.

## Trigger conditions

- Attacker provides a `.gltf`/`.glb` whose `buffers[i].uri` contains an absolute path, drive-relative path, UNC path, or `../` traversal to any readable file.
- Host imports the file through `Importer.Import` / `ImportAsync` / `PrepareImport` with default configuration.

## Impact

Arbitrary file read into the import data buffers (local information disclosure, up to and including large/sensitive files being loaded into memory); denial of service via large files or special device files (e.g. `/dev/zero` on Unix). Error diagnostics also leak file existence.

## Suggested fix

- Implement one shared URI resolution helper:
  - reject `Path.IsPathRooted(decodedUri)` and non-`file` schemes;
  - compute `root = Path.GetFullPath(baseDirectory)` with a trailing separator;
  - compute `candidate = Path.GetFullPath(Path.Combine(root, decodedUri))`;
  - return `false` unless `candidate.StartsWith(root, Ordinal/OrdinalIgnoreCase)`.
- Apply the helper to both sync and async buffer loading and to `TextureLoader.ResolveUri` (see the related image-URI issue).
- Reject invalid URIs as an import error diagnostic rather than silently falling back.

## Verification

Statically confirmed against the Nex 1.4.0 source; no live execution or exploit was performed.
