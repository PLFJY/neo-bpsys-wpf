# GeometryManager exposes half-uploaded geometries and iterates its pool without synchronization during async import

## Summary

`GeometryManager` documents itself as thread-safe, but only its mutating methods take `_lock`. Read APIs such as `GetGeometryById`, `GetEnumerator`, `GetDirtyCount`, and the `Objects`/`Count` properties access the pool without any lock. `GetEnumerator` returns the pool's live enumerator, not a snapshot.

`AddAsync(Geometry geometry)` makes a new geometry visible in the pool (inside `_lock`) but publishes `Added` only after awaiting its GPU uploads outside the lock. During that window the render thread's `ResourceManager.Update()` can enumerate the pool, read the half-initialised geometry, call `UpdateBuffers`/`TryCompletePendingBufferUpdate`, and race with the background `WaitForPendingUploadsAsync()` continuation.

The documented two-phase importer uses this exact pattern: `Importer.PrepareImportAsync` runs on a background thread and calls `GeometryManager.AddAsync`, while the same process keeps rendering its WPF viewport on the UI thread. No user code misuse is required.

## Environment

- HelixToolkit.Nex 1.4.0, commit `3876748883007972abdde61651f32e20cafd8ee7`
- Windows 11 / WDDM, .NET 10 WPF host (`HelixToolkit.Nex.Wpf`)
- Host imports glTF characters on a background task with `Importer.PrepareImportAsync` while an editor viewport renders continuously
- Triggering evidence: 2026-12-25 04:48:54 `nvlddmkm` Event ID 153 and Event ID 13 MMU Fault occurred 39 ms after a background glTF preprocessor step and while a new character preview was being imported/switched; the UI thread was blocked in `HelixViewport.OnRender -> Engine.WaitForIdle`

## Problem code

All links point to commit `3876748883007972abdde61651f32e20cafd8ee7`.

1. Class contract claims thread safety (lines 14-18): [`GeometryManager.cs`](https://github.com/helix-toolkit/helix-toolkit-nex/blob/3876748883007972abdde61651f32e20cafd8ee7/Source/HelixToolkit-Nex/HelixToolkit.Nex.Geometry/GeometryManager.cs#L14-L18).

2. `AddAsync` inserts into `_pool` under `_lock`, then awaits uploads **outside** the lock and only then publishes the event (lines 45-84):

```csharp
public async Task<(bool Success, Handle<GeometryResourceType>)> AddAsync(Geometry geometry)
{
    ...
    lock (_lock)
    {
        var handle = _pool.Create(geometry);
        ...
        geometry.Handle = handle;
        geometry.Manager = this;
        ...
        geometry.ScheduleBufferUploadsInternal(_context, geometry.BufferDirty).CheckResult();
    }

    // Await GPU completion outside the lock so other threads aren't blocked.
    await geometry.WaitForPendingUploadsAsync();
    _eventBus.PublishAsync(new GeometryUpdatedEvent(geometry.Id, GeometryChangeOp.Added));
    return (true, geometry.Handle);
}
```

3. Read paths do not take `_lock`:

- `GetGeometryById` (lines 130-137) reads `_pool.Objects.Count` and `_pool.Objects[(int)index].Obj`.
- `GetEnumerator` (lines 257-260) returns `_pool.GetEnumerator()` directly.
- `GetDirtyCount` (lines 334-345) runs `foreach (var geometry in this)` without locking.
- `Objects`, `Count`, and `LastIndex` properties expose live pool storage.

4. The render loop enumerates the pool every frame in [`ResourceManager.cs` lines 171-186](https://github.com/helix-toolkit/helix-toolkit-nex/blob/3876748883007972abdde61651f32e20cafd8ee7/Source/HelixToolkit-Nex/HelixToolkit.Nex.Engine/ResourceManager.cs#L171-L186):

```csharp
foreach (var geometry in Geometries)
{
    if (geometry.BufferDirty != GeometryBufferType.None)
        geometry.UpdateBuffers(Context);
    geometry.TryCompletePendingBufferUpdate();
}
```

5. Event subscribers such as `StaticMeshIndexData` call `_resourceManager.Geometries.GetGeometryById(e.GeometryId)` from the event callback, also without locking ([`StaticMeshIndexData.cs` lines 32-50](https://github.com/helix-toolkit/helix-toolkit-nex/blob/3876748883007972abdde61651f32e20cafd8ee7/Source/HelixToolkit-Nex/HelixToolkit.Nex.Engine/Data/StaticMeshIndexData.cs#L32-L50)).

6. A background importer calls `AddAsync` concurrently with rendering; the documented async scene import is exactly this pattern in `Importer.PrepareImportAsync` / `SceneBuilder.RecordScene`.

## Trigger conditions

1. A host imports a model asynchronously on a worker thread while a viewport is actively rendering (the API's intended usage).
2. At least one geometry is added with `AddAsync`, so the geometry is in `_pool` before its uploads finish.
3. The render thread executes `ResourceManager.Update()` (or a geometry/static-index/PBR subscriber reads an engine-local ID) while the worker thread is mutating or awaiting the geometry.
4. A second engine in the same process makes the unsynchronized event lookup additionally apply `GeometryUpdatedEvent` from one engine to another engine's pool; see the companion global-EventBus issue.

## Impact

- `List<T>`/pool modification during enumeration on the render thread can throw `InvalidOperationException` inside the frame loop or yield torn reads of pool entries and `Geometry` fields.
- The render thread can observe a geometry whose buffers are still being uploaded and call `TryCompletePendingBufferUpdate`/`UpdateBuffers` concurrently with the worker continuation; combined with the unsynchronized `_pendingBufferUpdate`/`BufferDirty` state in `Geometry` (see `helix-toolkit-nex-issue-geometry-async-upload-state-race.md`), this can swap or free buffers while a submitted frame still references them, leading to invalid GPU addresses/`MMU Fault` or lost uploads.
- The symptom observed by the host is a render-thread/GPU fault that later makes `HelixViewport.OnRender` block forever in `Engine.WaitForIdle` (Event ID 153/13 + unresponsive process).

## Suggested fix

- Protect every pool read with `_lock`, or return immutable snapshots from `GetEnumerator`/`Objects` and copy values for `Count`/`LastIndex`/`GetGeometryById`.
- Do not expose a geometry to the render loop until all async uploads are applied: insert the geometry into the pool in a non-visible state, await uploads, then publish it under `_lock` in one step; never hold `_lock` across `await`.
- Give `Geometry` an explicit state machine or lock around `_pendingBufferUpdate`, `BufferDirty`, and buffer fields so background continuations and the render loop have a single owner for each transition.
- Add a stress test that runs `AddAsync` on worker threads while a render loop enumerates/updates geometry every frame and asserts there are no collection-modified exceptions, torn fields, double-applied pending buffers, or buffer UAFs.

## Host-side observations and mitigations

In `neo-bpsys-wpf` the Helix3D plugin calls `Importer.PrepareImportAsync` via `Task.Run` and renders on the WPF UI thread. As a temporary mitigation the host pins `GraphicsSettings.MaxFrameInFlight = 1`, defers disposal of retired imports, and rebuilds the MeshDraw stream after slot changes. Those mitigations do **not** synchronize `GeometryManager`'s unlocked reads or `Geometry`'s async state fields.
