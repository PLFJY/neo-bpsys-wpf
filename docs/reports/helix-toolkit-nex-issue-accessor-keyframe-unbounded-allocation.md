# Unbounded allocation from untrusted glTF `accessor.count` in `AccessorReader.ReadKeyframeTimes` / `ReadKeyframeValues`

## Summary

- **Severity:** Medium
- **CWE:** CWE-789 (Memory Allocation with Excessive Size Value)
- **Affected version:** HelixToolkit.Nex 1.4.0 (`3876748883007972abdde61651f32e20cafd8ee7`)
- **Affected file:** `Source/HelixToolkit-Nex/HelixToolkit.Nex.glTF/Internal/AccessorReader.cs:605-633, 655-670` (callers `AnimationConverter.cs:162-163`)

Animation keyframe readers allocate arrays directly from the JSON-declared `accessor.count` without first validating the accessor's buffer bounds or capping the count. For a bufferless accessor (where `ValidateAccessor` also returns `true`), a small glTF can request huge `float[]`/`Vector4[]` arrays and exhaust process memory.

## Root cause

```csharp
// AccessorReader.cs:621
output = new float[accessor.Count];
var buffer = GetBuffer(accessorIndex);
if (buffer != null)
{
    int byteOffset = GetByteOffset(accessorIndex);
    int stride = GetStride(accessorIndex);
    for (int i = 0; i < output.Length; i++)
    {
        output[i] = BitConverter.ToSingle(buffer, byteOffset + i * stride);
    }
}
```

```csharp
// AccessorReader.cs ~664
output = new Vector4[accessor.Count];
```

Neither method calls `ValidateAccessor(accessorIndex, out error)`. Even if it did, `ValidateAccessor` returns `true` early for `accessor.BufferView == null` (`AccessorReader.cs:121-125`), so bufferless accessors have no length bound.

## Trigger conditions

- Attacker imports a glTF/GLB with an animation sampler input/output accessor whose `count` is huge (e.g. `1_000_000_000`) and either:
  - has no `bufferView` (all-zero data per spec), or
  - has a bufferView and the method is reached before any buffer-length validation.
- Default importer configuration (no global accessor limit).

## Impact

Large memory allocation / `OutOfMemoryException` during model import (denial of service) from a tiny glTF JSON. Buffer-backed overloads with wrong strides can also throw `ArgumentException` during `BitConverter` reads before validation.

## Suggested fix

- Call `ValidateAccessor(accessorIndex, out error)` at the start of both `ReadKeyframeTimes` and `ReadKeyframeValues`, before allocating.
- Add a shared hard cap for bufferless accessors (e.g. `MaxBufferlessAccessorCount = 1 << 20`) and check it whenever `accessor.BufferView == null`; optionally add a global `ImporterConfig.MaxAccessorCount`.
- Return a diagnostic error instead of allocating when the cap is exceeded.

## Verification

Statically confirmed against the Nex 1.4.0 source; no live execution or exploit was performed.
