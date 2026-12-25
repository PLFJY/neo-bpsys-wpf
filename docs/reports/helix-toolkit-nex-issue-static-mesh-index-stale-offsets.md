# StaticMeshIndexData ignores geometry removals and MeshDrawStream keeps stale FirstIndex offsets

## Summary

In HelixToolkit.Nex 1.4.0 (`3876748883007972abdde61651f32e20cafd8ee7`), the shared static index buffer is rebuilt only when a `GeometryUpdatedEvent` with `GeometryChangeOp.Added` is observed. `GeometryManager.Remove`, `GeometryManager.Add`, and reindexing all repack `Geometry.IndexOffset` through `GeometryManager.UploadStaticMeshIndices`, while every already-built `MeshDraw` contains a **copy** of that offset in `FirstIndex`. `MeshDrawStream` never subscribes to `GeometryUpdatedEvent` and is not marked for rebuild when the static buffer is repacked. Existing draw commands therefore keep draw indexes from an older pool layout and can index beyond the bound static index buffer after models or geometry layers are removed and added.

The combination below produced a GPU MMU Fault and an application-wide UI deadlock during model switching in a WPF host. The model switch removed a character, created a new character, and created shadow-layer geometries in the same live viewport.

## Environment

- HelixToolkit.Nex 1.4.0, commit `3876748883007972abdde61651f32e20cafd8ee7`
- Windows / WDDM, NVIDIA GeForce RTX 4080, driver 621.40
- Host: WPF application using `HelixToolkit.Nex.Wpf` on .NET 10
- Trigger: switching an editor preview character on a live viewport while multiple models (stage, other preview characters) were already loaded; shadow layers create 9 extra static geometries per model

## Observed behavior

1. `editor preview ... -> 野人.png` was logged and `scene updated models=6 lights=3` completed.
2. About 10–25 ms later Windows logged `nvlddmkm` Event ID 153 (`Error occurred on GPUID: 100`) followed by Event ID 13 entries containing `MMU Fault` and `Graphics SM Warp Exception`.
3. The application stopped responding. The WPF UI thread was blocked in `Engine.WaitForIdle()` called from `HelixViewport.OnRender(DrawingContext)`, waiting for a submission whose fence never completed.

The same failure path is reachable whenever geometry is added/removed and the pool layout changes while existing models remain drawn.

## Problem code

### 1. The static index buffer only notices Added events

`Source/HelixToolkit-Nex/HelixToolkit.Nex.Engine/Data/StaticMeshIndexData.cs` lines 30–45:

```csharp
_sub = _eventBus.Subscribe<GeometryUpdatedEvent>(
    (e) =>
    {
        var geometry = _resourceManager.Geometries.GetGeometryById(e.GeometryId);
        if (
            geometry is not null
            && !geometry.IsDynamic
            && (e.ChangeType == GeometryChangeOp.Added)
        )
        {
            _lastDataUpdateTicks = Stopwatch.GetTimestamp();
        }
    }
);
```

`Removed` and `Updated` events are ignored. `GeometryManager.Remove` publishes `GeometryChangeOp.Removed` at `HelixToolkit.Nex.Geometry/GeometryManager.cs:284`, after subtracting the geometry from `TotalStaticIndexCount` and releasing it.

### 2. Every static geometry's IndexOffset is rewritten when the buffer is rebuilt

`GeometryManager.UploadStaticMeshIndices` (`GeometryManager.cs` lines 156–183):

```csharp
uint currentOffset = 0;
foreach (var entry in _pool.Objects)
{
    var geometry = entry.Obj;
    if (geometry is not null && !geometry.IsDynamic)
    {
        var result = ctx.Write(geometry.Indices);
        ...
        geometry.IndexOffset = currentOffset;
        currentOffset += geometry.IndexCount;
    }
}
```

The order is the pool slot order, so reusing a freed slot (which happens on character/model switches and shadow-layer creation) moves later geometries to different offsets. Removal alone shrinks the logical pool and buffer size, but because `StaticMeshIndexData` ignores `Removed`, the rebuild is delayed until the next `Added` event, at which point old draw commands already carry stale `FirstIndex` values.

### 3. MeshDraw caches FirstIndex and never rebuilds on geometry changes

`MeshDrawStream.CreateDrawInfo` (`HelixToolkit.Nex.Engine/Data/MeshDrawStream.cs` lines 52–83):

```csharp
return new MeshDraw
{
    MeshId = meshComp.Geometry!.Id,
    ...
    FirstIndex = meshComp.Geometry!.IndexOffset,
    IndexCount = meshComp.Geometry!.IndexCount,
    ...
};
```

`MeshDrawStream.OnInitializing` only listens for `MaterialPropsUpdatedEvent` with `MaterialPropertyOp.TypeChange` (lines 24–43):

```csharp
_sub = _eventBus.Subscribe<MaterialPropsUpdatedEvent>(
    (e) =>
    {
        if (e.Operation == MaterialPropertyOp.TypeChange)
        {
            MarkRebuildNeeded();
        }
    }
);
```

There is no `GeometryUpdatedEvent` subscription and no rebuild when `MeshDrawInfo`'s geometry is unchanged. `DrawStreamBase` incremental updates only refresh the draw record when the entity/component changes; existing entities whose geometry offsets changed stay on the old `FirstIndex` until some unrelated full rebuild happens.

The shader consumes this field as an index-buffer start index (`HelixToolkit.Nex.Shaders/HxHeaders/MeshDraw.glsl` `firstIndex`), so an out-of-date value can point past the end of the bound static index buffer after the buffer has been resized for the new `TotalStaticIndexCount`.

## Trigger conditions

1. At least two static geometries exist and their `MeshDraw` records are built (normal scene with models and/or shadow layers).
2. A model is removed and/or new geometry is added, e.g. switching a character preview or rebuilding shadow layers. Geometry pool holes are reused, shifting `IndexOffset` values of existing geometries.
3. The next `GeometryChangeOp.Added` rebuilds `StaticMeshIndexData`: `_context.WaitAll(false)` then `UploadStaticMeshIndices` rewrites offsets and `ElementBuffer.WriteDynamic` shrinks/heaps the static index buffer.
4. Existing `MeshDraw` entries that were not structurally changed still hold the old `FirstIndex`; the next frame indexes with a stale offset. When the offset is greater than the new index-count, the index fetch is out of bounds and the GPU raises an MMU fault. Even in-range but shifted offsets draw the wrong indices.
5. If the GPU fault leaves the submission fence unsignaled, the WPF UI thread blocks indefinitely in `Engine.WaitForIdle()` (see the companion viewport-wait issue).

## Suggested fix

- Subscribe `MeshDrawStream` (or `StaticMeshIndexData`) to `GeometryUpdatedEvent` for `Added`, `Removed`, and `Updated` changes that alter `IndexOffset`/`IndexCount`, and call `MarkRebuildNeeded()` on all mesh draw streams.
- Better, make `MeshDrawStream` read the current `Geometry.IndexOffset`/`IndexCount` during draw streaming rather than copying them into `MeshDraw`, or increment a geometry revision and rebuild affected streams when it changes.
- Make `StaticMeshIndexData` react to removal/update events so the GPU index buffer size and offsets are always mutually consistent with the pool; otherwise keep the old buffer size until the next Added rebuild (as the plugin does) and ensure every draw recomputes its offset on that rebuild.

## Workaround in the host application

The host cannot call the internal `MarkRebuildNeeded()` (the `IDrawStream<T>` interface does not expose it). It toggles a PBR material's `MaterialTypeName` from `PBR` to `Unlit` and back after model/geometry changes; the resulting `MaterialPropsUpdatedEvent(TypeChange)` marks every `MeshDrawStream` for rebuild on the next frame. This is a public-API workaround and is applied after `CreateModelSlot`, after retired GPU resources are disposed, and after scene release. It also highlights that a public rebuild/invalidation API is missing from the draw-stream interface.

I can provide the model, the host logs, and the full crash timeline if useful.
