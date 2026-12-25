# Untrusted image data overflows the capped Vulkan staging buffer in `VulkanStagingDevice.ImageData2D`

## Summary

- **Severity:** High
- **CWE:** CWE-787 (Out-of-bounds Write)
- **Affected version:** HelixToolkit.Nex 1.4.0 (`3876748883007972abdde61651f32e20cafd8ee7`)
- **Affected file:** `Source/HelixToolkit-Nex/HelixToolkit.Nex.Graphics.Vulkan/VulkanStagingDevice.cs:174-251, 935-950`

`VulkanStagingDevice.ImageData2D` computes the upload size for all layers/mips and then calls `BufferSubData(desc.Offset, storageSize, data)`. The staging buffer is silently capped at `min(maxStorageBufferRange, 128 MiB)` by `EnsureStagingBufferSize`, while `storageSize` is neither capped nor checked against the actual backing buffer. A decoded image larger than the staging limit (for example an 8192×8192 RGBA image = 256 MiB) makes the native `MemoryCopy` write beyond the mapped staging buffer.

## Root cause

```csharp
// VulkanStagingDevice.cs:935-942
uint32_t alignedSize = Math.Max(
    Alignment.GetAlignedSize(sizeNeeded, KStagingBufferAlignment),
    KMinBufferSize
);
sizeNeeded = alignedSize < _maxBufferSize ? alignedSize : _maxBufferSize;
```

`_maxBufferSize` is bounded to 128 MiB (`Math.Min(limits.maxStorageBufferRange, 128u * 1024u * 1024u)` at line 31), so oversized requests are truncated silently. In `ImageData2D`:

```csharp
// VulkanStagingDevice.cs:225-251
ulong storageSize = (ulong)layerStorageSize * (ulong)numLayers;
...
HxDebug.Assert(storageSize <= _stagingBufferSize, "...");
...
var result = stagingBuffer!.BufferSubData(desc.Offset, storageSize, data);
```

`HxDebug.Assert` only logs by default and does not stop execution unless `HxDebug.EnableDebugAssertions` is manually enabled; it is not a runtime validation. `BufferSubData` then copies `storageSize` bytes into the mapped staging buffer whose allocation is capped at 128 MiB.

The `dataSize` parameter is also not validated against the `storageSize` computed from the image descriptor.

## Trigger conditions

- Attacker supplies a GLTF/GLB with a referenced/embedded image that decodes to a texture larger than the 128 MiB staging cap (for example an 8192×8192 RGBA PNG, 256 MiB), imported through `TextureLoader`/`TextureRepository`/`TextureCreator` and uploaded by `VulkanStagingDevice.ImageData2D`.
- Default importer configuration allows the image; `ContextImpl.CreateTexture` only validates device `maxImageDimension2D`, not total byte size for the staging path.

## Impact

Native heap/mapped-memory out-of-bounds write during texture upload. Likely process crash and GPU device loss (TDR), with potential memory corruption in the host process.

## Suggested fix

- In `ImageData2D` (and the other staging upload entry points), replace debug assertions with real checks: return `ResultCode.OutOfMemory`/`InvalidArgument` or split the upload into bounded chunks, and never call `BufferSubData` with `offset + size` beyond the actual staging buffer size.
- Have `EnsureStagingBufferSize` report/log when the requested size exceeds the cap instead of silently clamping; validate `storageSize <= dataSize` when `dataSize` is provided.
- Validate texture dimensions and byte size in `TextureCreator`/`Image.Load` before building the GPU upload descriptor.

## Verification

Statically confirmed against the Nex 1.4.0 source; no live execution or exploit was performed.
