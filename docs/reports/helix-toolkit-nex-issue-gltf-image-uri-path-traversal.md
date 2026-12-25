# glTF image URI path traversal allows arbitrary file read via `TextureLoader.ResolveUri`

## Summary

- **Severity:** High
- **CWE:** CWE-22 (Improper Limitation of a Pathname to a Restricted Directory / Path Traversal)
- **Affected version:** HelixToolkit.Nex 1.4.0 (`3876748883007972abdde61651f32e20cafd8ee7`)
- **Affected file:** `Source/HelixToolkit-Nex/HelixToolkit.Nex.glTF/Internal/TextureLoader.cs:459-557`

Attacker-controlled `images[i].uri` values are URL-decoded and combined with the glTF base directory via `Path.Combine`, then normalized with `Path.GetFullPath`. There is no rooted-path rejection and no containment check. If the URI is absolute (or uses `..`), `Path.Combine` discards the base directory or escapes it, and the resulting path is passed to `File.Exists`/`File.OpenRead` (sync and async paths). This allows a malicious `.gltf`/`.glb` to make the importer read arbitrary local files as image textures.

## Root cause

```csharp
// TextureLoader.cs:552-557
private string ResolveUri(string uri)
{
    // Decode percent-encoded characters in the URI
    string decodedUri = Uri.UnescapeDataString(uri);
    return Path.GetFullPath(Path.Combine(_baseDirectory, decodedUri));
}
```

Consumers then open the resolved path directly:

```csharp
// TextureLoader.cs:465-480
if (!File.Exists(absolutePath)) { ... }
using var stream = File.OpenRead(absolutePath);
```

The async path (`LoadExternalImageAsync`, around lines 513-540) behaves the same.

On Windows, `C:\Windows\win.ini` becomes rooted after decoding; on Unix, `/etc/passwd` is rooted; both bypass `_baseDirectory` entirely. Relative sequences such as `..\..\secret.png` also resolve outside the base directory. The difference between "file not found" and "failed to decode" also acts as a file-existence oracle.

## Trigger conditions

- Victim imports an attacker-supplied `.gltf`/`.glb` with an image URI pointing to an absolute path, a drive-relative path (`C:foo`), a UNC path, or `..` traversal.
- Importer runs with normal file-system permissions of the host process.
- No authentication or other precondition.

## Impact

Arbitrary readable-file disclosure to the texture decoder/processor (local file read); possible denial of service or memory exposure via decoding arbitrary files, plus a file-existence oracle through diagnostics.

## Suggested fix

- Add a single helper that rejects rooted URIs (`Path.IsPathRooted`), resolves with `Path.GetFullPath(Path.Combine(root, decodedUri))`, and requires the result to start with `root + DirectorySeparatorChar` (with `StringComparison.Ordinal` on Unix / `OrdinalIgnoreCase` on Windows).
- Reject any `decodedUri` that fails this check (as an import error diagnostic or exception) before `File.Exists` / `File.OpenRead`.
- Reuse the helper for all external file URIs (images and buffers), and reject `file:`/absolute URIs in non-file importers if external files are not intended.

## Verification

Statically confirmed against the Nex 1.4.0 source; no live execution or exploit was performed.
