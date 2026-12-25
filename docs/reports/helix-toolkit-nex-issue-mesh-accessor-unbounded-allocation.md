# Unbounded `accessor.count` drives vertex zero-fill allocation in `MeshConverter.ConvertPrimitive`

## Summary

- **Severity:** Medium
- **CWE:** CWE-789 (Memory Allocation with Excessive Size Value)
- **Affected version:** HelixToolkit.Nex 1.4.0 (`3876748883007972abdde61651f32e20cafd8ee7`)
- **Affected file:** `Source/HelixToolkit-Nex/HelixToolkit.Nex.glTF/Internal/MeshConverter.cs:117`, `Source/HelixToolkit-Nex/HelixToolkit.Nex.glTF/Internal/AccessorReader.cs:277-293`

`MeshConverter.ConvertPrimitive` calls `AccessorReader.ReadPositions` without validating the accessor first. If the position accessor has no `bufferView`, `ReadPositions` zero-fills a `FastList<Vertex>` up to the raw JSON `accessor.Count`. The importer imposes no maximum on accessor counts, so a few-hundred-byte glTF can drive multi-gigabyte allocations and a multi-billion-iteration CPU loop.

## Root cause

```csharp
// MeshConverter.cs:113-117
var geometry = new Geometry(topology);

// Read positions (required)
_accessorReader.ReadPositions(positionAccessorIndex, geometry.Vertices);
```

```csharp
// AccessorReader.cs:277-293 (bufferless branch)
var accessor = _model.Accessors[accessorIndex];
var buffer = GetBuffer(accessorIndex);
if (buffer == null)
{
    // No buffer view — fill with zeros
    for (int i = 0; i < accessor.Count; i++)
    {
        output.Add(new Vertex(0, 0, 0, 1.0f));
    }
    return;
}
```

- `accessor.count` is untrusted glTF JSON with no maximum in the schema or code.
- `ValidateAccessor` is never called by `ConvertPrimitive`; for bufferless accessors it would return `true` without bounding count anyway.
- The same unbounded pattern exists in `ReadNormals`/`ReadTexCoords`/`ReadTangents`/`ReadColors`/`ReadIndices`/`ReadScalars`/`ReadVec4s`, which allocate arrays or fill lists from `accessor.Count`.
- `ImporterConfig` exposes no size/element limits.

## Trigger conditions

- Attacker supplies a glTF/GLB with a mesh primitive whose `POSITION` (or other attribute) accessor has `count` set to a huge value and no `bufferView` (or otherwise bypasses validation).
- Victim imports with default configuration.

## Impact

Uncontrolled memory allocation / `OutOfMemoryException` and severe CPU consumption (denial of service) from a tiny input file during import.

## Suggested fix

- Add a hard element-count cap in `AccessorReader` (e.g. `MaxAccessorCount`, optionally configurable via `ImporterConfig.MaxAccessorCount`) and a helper `EnsureCountWithinBudget(accessorIndex, accessor)` called before every allocation/zero-fill loop.
- Call `ValidateAccessor` in `MeshConverter.ConvertPrimitive` and all readers before allocating; ensure bufferless accessors are also capped.
- Return/track an import error diagnostic instead of throwing unhandled exceptions where possible.

## Verification

Statically confirmed against the Nex 1.4.0 source; no live execution or exploit was performed.
