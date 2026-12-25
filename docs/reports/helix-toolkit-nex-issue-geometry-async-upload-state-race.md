# Geometry async buffer upload state races between background continuations and the render loop

## Summary

`Geometry` maintains `_pendingBufferUpdate` and `BufferDirty` as plain fields with no lock, volatile, or atomic compare-and-swap. The documented asynchronous path (`ScheduleBufferUploadsInternal` on a worker thread, `WaitForPendingUploadsAsync` awaiting uploads, then `ApplyPendingBuffers`) runs concurrently with `ResourceManager.Update()` on the render thread, which reads and modifies the same fields and calls `TryCompletePendingBufferUpdate()`/`UpdateBuffers()` every frame.

Two independent race classes exist:

1. **Double apply / use-after-free**: `WaitForPendingUploadsAsync()` awaits `Task.WhenAll(...)` outside any lock and then calls `ApplyPendingBuffers()`. The render loop can observe the same pending update as completed (`TryCompletePendingBufferUpdate`) and call `ApplyPendingBuffers()` first. Both threads can read the same `_pendingBufferUpdate`, clear it, and dispose the same old buffers twice, or swap one buffer set while the other thread is still using its fields.
2. **Lost update / schedule race**: `ScheduleBufferUploadsInternal` checks `_pendingBufferUpdate != null` and assigns `_pendingBufferUpdate = pending` without synchronization. Concurrent schedules (or a schedule while the render thread is applying the previous pending update) can overwrite pending uploads, leak handles, or apply new buffers before their uploads finish.

The issue is reachable through public API use: `GeometryManager.AddAsync()` puts the geometry into its pool before awaiting `WaitForPendingUploadsAsync()`, so the render loop can call `TryCompletePendingBufferUpdate`/`UpdateBuffers` on that geometry while the worker thread is still awaiting the upload tasks.

## Environment

- HelixToolkit.Nex 1.4.0, commit `3876748883007972abdde61651f32e20cafd8ee7`
- Host: WPF .NET 10, background glTF import via `Importer.PrepareImportAsync` (`Task.Run`) with a live HelixViewport
- Evidence: 2026-12-25 04:48:54 character “佣兵” import; preprocessor finished at `.710`, GPU `nvlddmkm` Event ID 153/13 MMU Fault at `.749`, while UI thread later blocked in `Engine.WaitForIdle` (`HelixViewport.OnRender`). No managed exception was logged; frame-time race is the suspected trigger.

## Problem code

All links point to commit `3876748883007972abdde61651f32e20cafd8ee7`.

1. Plain fields ([`Geometry.cs` lines 136-176](https://github.com/helix-toolkit/helix-toolkit-nex/blob/3876748883007972abdde61651f32e20cafd8ee7/Source/HelixToolkit-Nex/HelixToolkit.Nex.Geometry/Geometry.cs#L136-L176)):

```csharp
private PendingBufferUpdate? _pendingBufferUpdate;
...
public GeometryBufferType BufferDirty { get; private set; }
```

2. Background await/apply ([`Geometry.cs` lines 786-795](https://github.com/helix-toolkit/helix-toolkit-nex/blob/3876748883007972abdde61651f32e20cafd8ee7/Source/HelixToolkit-Nex/HelixToolkit.Nex.Geometry/Geometry.cs#L786-L795)):

```csharp
public async Task<ResultCode> WaitForPendingUploadsAsync()
{
    if (_pendingBufferUpdate is null) return ResultCode.Ok;
    var pending = _pendingBufferUpdate;
    await Task.WhenAll(pending.UploadHandles.Select(h => h.WhenCompleted));
    ApplyPendingBuffers();
    return ResultCode.Ok;
}
```

3. Render-thread check/apply ([`Geometry.cs` lines 807-855](https://github.com/helix-toolkit/helix-toolkit-nex/blob/3876748883007972abdde61651f32e20cafd8ee7/Source/HelixToolkit-Nex/HelixToolkit.Nex.Geometry/Geometry.cs#L807-L855)):

```csharp
public bool TryCompletePendingBufferUpdate()
{
    if (_pendingBufferUpdate is null) return false;
    if (!_pendingBufferUpdate.IsCompleted) return false;
    ApplyPendingBuffers();
    return true;
}

public void ApplyPendingBuffers()
{
    if (_pendingBufferUpdate is null) return;
    var pending = _pendingBufferUpdate;
    _pendingBufferUpdate = null;
    ...
    ApplyPendingBuffersInternal(pending);
}
```

Neither method uses `Interlocked.Exchange`/a lock. `ApplyPendingBuffersInternal` disposes the old buffers (see the function at lines 857+).

4. Scheduler overwrites state without checking concurrent callers ([`Geometry.cs` lines 538-745](https://github.com/helix-toolkit/helix-toolkit-nex/blob/3876748883007972abdde61651f32e20cafd8ee7/Source/HelixToolkit-Nex/HelixToolkit.Nex.Geometry/Geometry.cs#L538-L745)):

```csharp
public ResultCode ScheduleBufferUploadsInternal(IContext context, GeometryBufferType types)
{
    if (_pendingBufferUpdate != null) ... // plain check
    ...
    _pendingBufferUpdate = pending;       // plain assignment
}
```

5. Render loop every frame determines both fields ([`ResourceManager.cs` lines 171-186](https://github.com/helix-toolkit/helix-toolkit-nex/blob/3876748883007972abdde61651f32e20cafd8ee7/Source/HelixToolkit-Nex/HelixToolkit.Nex.Engine/ResourceManager.cs#L171-L186)):

```csharp
foreach (var geometry in Geometries)
{
    if (geometry.BufferDirty != GeometryBufferType.None)
        geometry.UpdateBuffers(Context);
    geometry.TryCompletePendingBufferUpdate();
}
```

6. `GeometryManager.AddAsync` adds the geometry to the visible pool before the await (see the companion issue `helix-toolkit-nex-issue-geometry-manager-unsynchronized-async-import.md`), making the race reachable during normal async import.

## Trigger conditions

1. A geometry is added through `GeometryManager.AddAsync` (or has an in-flight `UpdateBuffersAsync`) while rendering is active.
2. `ScheduleBufferUploadsInternal` creates a non-null `_pendingBufferUpdate` and the worker thread awaits `WaitForPendingUploadsAsync()`.
3. The render loop visits the same geometry in `ResourceManager.Update()` and calls `TryCompletePendingBufferUpdate()`/`UpdateBuffers()` before the worker continuation runs.
4. Uploads complete on the transfer thread; both the worker continuation and the render thread can race to apply or mutate the pending state. Concurrent resize/dispose of `ElementBuffer`s then occurs while the other thread may still be using them.

## Impact

- Double disposal/swap of old geometry buffers (`Disposer.DisposeAndRemove` / `ElementBuffer` resize destroys the old handle) → use-after-free of Vulkan buffers referenced by an in-flight command buffer → GPU reads freed memory (`nvlddmkm` Event ID 13 MMU Fault / Event ID 153), followed by AMD/NVIDIA fence never completing and WPF UI permanently blocked in `Engine.WaitForIdle`.
- Lost `PendingBufferUpdate` assignments or applying buffers whose uploads have not actually completed → corrupted vertex/index/skin data or missing geometry.
- `UpdateBuffers(Context)` on the render thread while `_pendingBufferUpdate` is concurrently set can also race on `BufferDirty` checks and clears.

## Suggested fix

- Move all pending-update state transitions under a per-geometry lock or a small state machine (`Idle → Uploading → ReadyToApply → Applied`) with exactly one applier. `WaitForPendingUploadsAsync` should complete the upload and mark ready, but only the render-thread owner (or an explicit `ApplyPendingBuffers` guarded by lock/Interlocked.Exchange) should swap active buffers.
- Use `Interlocked.Exchange(ref _pendingBufferUpdate, null)` and publish `BufferDirty` with `Volatile`/`Interlocked`; make `ScheduleBufferUploadsInternal` reject/chain a new schedule while one is pending instead of overwriting it.
- Do not insert a geometry into a render-visible pool before its initial buffers are applied (`GeometryManager.AddAsync`); add it under lock only after upload completion, or expose a `Ready` gate that `ResourceManager.Update` checks.
- Add a test that adds geometries asynchronously while a render loop runs and asserts one apply per upload, no double dispose, and valid draw data.
