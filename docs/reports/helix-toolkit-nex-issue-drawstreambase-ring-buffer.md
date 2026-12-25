# DrawStreamBase incremental updates overwrite the active ring-buffer slot while previous frames may still read it

## Summary

`DrawStreamBase` creates a `RingElementBuffer<DRAW_TYPE>` with `GraphicsSettings.MaxFrameInFlight` slots (2 by default), but the ring only advances in `UploadToGpu()` during a full rebuild. The incremental update path writes the current slot directly on every update. It never advances the ring and never waits for the GPU, so consecutive frames reuse one slot while an earlier submitted frame can still be reading it.

`MeshDraw` contains 64-bit device addresses (`instancingBufferAddress`, `instancingIndexBufferAddress`, `skinnedVertexBufferAddress`, `skinnedVertexPropsBufferAddress`). A host write to a slot that is still in flight can leave a shader reading a partially updated draw struct. With an address field, that means an invalid GPU address and an MMU fault. I have not reduced this to a standalone sample yet, but the overwrite happens in the code path I hit while switching skinned models in a WPF app.

## Environment

- HelixToolkit.Nex 1.4.0, commit `3876748883007972abdde61651f32e20cafd8ee7`
- Windows / WDDM
- NVIDIA GeForce RTX 4080 (12 GB), driver 621.40
- Host: WPF application using HelixToolkit.Nex.Wpf on .NET 10
- Scene: glTF character with five skinned meshes and two skins (103 and 1 joints); the geometry, skinning, and animation data passed static range checks

## Observed behavior

While switching a character model on a live viewport, the new scene data was attached at time T. About 25 ms later Windows logged `nvlddmkm` Event ID 153, followed by Event ID 13 entries with `Graphics SM Warp Exception` and `MMU Fault`. The application stopped responding. The main thread was blocked in `Engine.WaitForIdle()` called from `HelixViewport.OnRender`, waiting for a GPU submission that never completed.

Not every model switch produced the fault. The failing case was the first frame after the new skinned meshes were attached and their skinning output buffers were created.

## Code locations

All links point to commit `3876748883007972abdde61651f32e20cafd8ee7`.

- Ring-buffer contract: [`RingElementBuffer.cs` lines 3-14](https://github.com/helix-toolkit/helix-toolkit-nex/blob/3876748883007972abdde61651f32e20cafd8ee7/Source/HelixToolkit-Nex/HelixToolkit.Nex.Graphics/RingElementBuffer.cs#L3-L14) says the GPU reads the previous frame's buffer while the CPU writes the current frame's buffer, and every in-flight frame needs its own private buffer. Lines 105-112 say `Advance()` must be called once per frame before writing any data.
- Stream buffer creation: [`DrawStreamBase.cs` lines 154-164](https://github.com/helix-toolkit/helix-toolkit-nex/blob/3876748883007972abdde61651f32e20cafd8ee7/Source/HelixToolkit-Nex/HelixToolkit.Nex.Engine/Data/DrawStreamBase.cs#L154-L164) creates the ring buffer with `GraphicsSettings.MaxFrameInFlight` slots, which is 2 in [`Settings.cs` line 68](https://github.com/helix-toolkit/helix-toolkit-nex/blob/3876748883007972abdde61651f32e20cafd8ee7/Source/HelixToolkit-Nex/HelixToolkit.Nex.Graphics/Settings.cs#L68).
- Full rebuild: [`DrawStreamBase.cs` lines 210-271](https://github.com/helix-toolkit/helix-toolkit-nex/blob/3876748883007972abdde61651f32e20cafd8ee7/Source/HelixToolkit-Nex/HelixToolkit.Nex.Engine/Data/DrawStreamBase.cs#L210-L271) calls `UploadToGpu()`. [`UploadToGpu()` lines 372-389](https://github.com/helix-toolkit/helix-toolkit-nex/blob/3876748883007972abdde61651f32e20cafd8ee7/Source/HelixToolkit-Nex/HelixToolkit.Nex.Engine/Data/DrawStreamBase.cs#L372-L389) is the only place that calls `_buffer.Advance()`.
- Incremental update: [`Update()` lines 190-203](https://github.com/helix-toolkit/helix-toolkit-nex/blob/3876748883007972abdde61651f32e20cafd8ee7/Source/HelixToolkit-Nex/HelixToolkit.Nex.Engine/Data/DrawStreamBase.cs#L190-L203) selects `ApplyIncrementalUpdates()` when `_pendingUpdates` is non-empty and `_needsRebuild` is false. [`ApplyIncrementalUpdates()` lines 277-318](https://github.com/helix-toolkit/helix-toolkit-nex/blob/3876748883007972abdde61651f32e20cafd8ee7/Source/HelixToolkit-Nex/HelixToolkit.Nex.Engine/Data/DrawStreamBase.cs#L277-L318) writes the new draw with `_buffer!.WriteElement(newDraw, drawIndex);` at line 310. There is no `Advance()`, no wait, and no barrier before this write.
- Change queuing: [`EntityChanged()` lines 436-470](https://github.com/helix-toolkit/helix-toolkit-nex/blob/3876748883007972abdde61651f32e20cafd8ee7/Source/HelixToolkit-Nex/HelixToolkit.Nex.Engine/Data/DrawStreamBase.cs#L436-L470) adds entities to `_pendingUpdates` when the draw type and material are unchanged.
- Address fields in the draw: [`MeshDrawStream.cs` lines 52-83](https://github.com/helix-toolkit/helix-toolkit-nex/blob/3876748883007972abdde61651f32e20cafd8ee7/Source/HelixToolkit-Nex/HelixToolkit.Nex.Engine/Data/MeshDrawStream.cs#L52-L83) fills `SkinnedVertexBufferAddress` from `DeformedVertexBuffer.GpuAddress`. The struct layout is in [`MeshDraw.glsl` lines 1-23](https://github.com/helix-toolkit/helix-toolkit-nex/blob/3876748883007972abdde61651f32e20cafd8ee7/Source/HelixToolkit-Nex/HelixToolkit.Nex.Shaders/HxHeaders/MeshDraw.glsl#L1-L23).
- Host write: [`ElementBuffer.WriteElement` lines 542-556](https://github.com/helix-toolkit/helix-toolkit-nex/blob/3876748883007972abdde61651f32e20cafd8ee7/Source/HelixToolkit-Nex/HelixToolkit.Nex.Graphics/ElementBuffer.cs#L542-L556) calls `Context.Upload(...)`, which writes into the mapped host-visible memory. No fence or idle wait happens here.

The two write paths in one class:

```csharp
// Rebuild path
_buffer.Advance();
_buffer.EnsureCapacity((int)Count);
_buffer.Upload(list, byteOffset);

// Incremental path
list[localIndex] = newDraw;
_buffer!.WriteElement(newDraw, drawIndex); // no Advance(), no wait
```

## Trigger conditions

1. The draw stream has been built at least once, so `_needsRebuild` is false.
2. An entity change queues an incremental update. In my case this happened when `SkinningData` notified `MeshDrawInfo` after the skinning output buffers were allocated for the new meshes, which changed `SkinnedVertexBufferAddress`.
3. A previously submitted frame can still read the active ring slot when `ApplyIncrementalUpdates()` runs. This is the normal two-frames-in-flight case unless CPU and GPU happen to be synchronized. It is most likely right after a rebuild or when the CPU runs ahead of the GPU.
4. The update writes address fields. If the old address was freed or the new one is being written when the shader reads the struct, the result is an invalid address. Even without teardown, a torn 64-bit write can produce the same result.

`DrawStreamBase` subclasses that use incremental updates share this path, including `MeshDrawStream`.

## Suggested fix

The ring invariant needs to hold on every write path:

- Advance the ring per frame. Use `AdvanceWithCopy()` (or a CPU shadow copy) to bring the new slot up to date, then patch only the changed elements, and keep the existing pass barriers before draws. This matches the contract in `RingElementBuffer` and avoids the CPU/GPU overlap.
- If that is too large a change for now, make incremental updates safe by waiting for submissions that reference the active slot before calling `WriteElement`, or by forcing a rebuild into the next slot when a slot may still be in flight. This costs the zero-stall property, but fixes correctness first.
- Make slot rotation independent of `Count`. `UploadToGpu()` returns early when `Count == 0` and does not advance in that case, so transitions between empty and non-empty streams also skip a ring advance.

## Workaround in my application

The application using Nex now calls `Engine.WaitForIdle()` at frame start for a few frames after creating or removing scene nodes, and while retired imports are waiting to be disposed. That prevents the overlap by construction and keeps the viewport stable in the current build, at the cost of a short stall after model changes. It does not fix the stream for other callers.

I can share the glTF asset and the application logs if that helps reproduce the fault.

## Update 2026-12-24: second incident with MaxFrameInFlight = 1

After the host pinned `GraphicsSettings.MaxFrameInFlight = 1` (as suggested in the workaround above), a second identical stall occurred while switching a character preview to 野人. The UI thread was again blocked in `Engine.WaitForIdle()` from `HelixViewport.OnRender`, and the GPU logged `nvlddmkm` Event ID 153 / ID 13 `MMU Fault`. This new incident could not be explained by the ring-buffer overwrite alone because only one frame was in flight. Static analysis of the same Nex 1.4.0 source found a second independent cause: `StaticMeshIndexData` ignores geometry removals and `MeshDrawStream` caches `Geometry.IndexOffset` in `FirstIndex` without rebuilding after the shared static index buffer is repacked (see the companion issue document `helix-toolkit-nex-issue-static-mesh-index-stale-offsets.md`). Both defects should be fixed; `MaxFrameInFlight = 1` only closes the ring-buffer path.
