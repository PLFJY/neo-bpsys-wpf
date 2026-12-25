# Unbounded allocation from untrusted `EXT_mesh_gpu_instancing` accessor count in `InstanceTransformReader.TryReadTranslations`

## Summary

- **Severity:** Medium
- **CWE:** CWE-789 (Memory Allocation with Excessive Size Value)
- **Affected version:** HelixToolkit.Nex 1.4.0 (`3876748883007972abdde61651f32e20cafd8ee7`)
- **Affected file:** `Source/HelixToolkit-Nex/HelixToolkit.Nex.glTF/Internal/InstanceTransformReader.cs:238-246` (also `TryReadScales`, `TryReadRotations`, and the `FastList<InstanceTransform>` composition loop)

The importer reads the instance count for `EXT_mesh_gpu_instancing` directly from the JSON accessor's `count`, then allocates `new Vector3[count]` (and analogous `float[count]`/`Quaternion[count]` arrays) **before** checking whether the accessor has a buffer view. A bufferless accessor with a huge `count` is accepted because `AccessorReader.ValidateAccessor` returns `true` for accessors without a `bufferView`, so a tiny glTF file can request multi-gigabyte allocations and throw `OutOfMemoryException` during import.

## Root cause

```csharp
// InstanceTransformReader.cs:238-246
var result = new Vector3[count];
var buffer = _accessorReader.GetBuffer(accessorIndex);

if (buffer is null)
{
    // Accessor without a buffer view yields all-zero data per the glTF spec.
    translations = result;
    return true;
}
```

- `count` is taken from the glTF JSON (`Accessor.Count`) via the instancing parser; it is not bounded by any buffer byte size for a bufferless accessor.
- `AccessorReader.ValidateAccessor` (lines 121-125) returns `true` immediately when `accessor.BufferView == null`.
- `ImporterConfig.EnableMeshGpuInstancing` defaults to `true` (`ImporterConfig.cs:57`).
- `TryReadRotations` also emits per-instance warnings for degenerate quaternions, amplifying the cost.

## Trigger conditions

- Attacker provides a glTF/GLB containing a node with a valid `mesh` and `EXT_mesh_gpu_instancing` whose `attributes.TRANSLATION` / `ROTATION` / `SCALE` references an accessor with `type: "VEC3"` / `FLOAT`, **no `bufferView`**, and a very large JSON `count` (e.g. `1000000000`).
- Victim imports the file with default `ImporterConfig` (`EnableMeshGpuInstancing = true`).

## Impact

Uncontrolled memory allocation and CPU burn during model import, leading to `OutOfMemoryException` / process termination (denial of service) from a very small input file.

## Suggested fix

- Enforce a hard upper bound on `InstanceCount` in `InstanceTransformReader.TryRead` before any count-sized allocation (new `InstanceReadError.InstanceCountTooLarge`), optionally configurable (default e.g. 1,000,000), and report one error diagnostic so `SceneBuilder` can fall back to a non-instanced path.
- Additionally bound any bufferless accessor's `count` (shared `MaxBufferlessAccessorCount` helper in `AccessorReader`), and reuse the same check in `TryReadTranslations`, `TryReadRotations`, and `TryReadScales`.
- Do not allocate the result array until after validating accessor type/component/count and buffer availability.

## Verification

Statically confirmed against the Nex 1.4.0 source; no live execution or exploit was performed.
