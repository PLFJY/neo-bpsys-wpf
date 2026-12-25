# Geometry and instancing events are process-global while resource IDs and subscribers are per engine

## Summary

`GeometryManager`, `StaticMeshIndexData`, `MeshInfoData`, and `InstancingManager` publish/subscribe through the static singleton `EventBus.Instance`. Their event payloads carry engine-local numeric IDs (`GeometryId`, geometry/instancing pool indices). Subscribers call back into the **receiving engine's** `ResourceManager`/`GeometryManager` and use that numeric ID to look up a completely different resource in the other engine.

This is the same class of defect as the PBR material event issue, but affects the shared static-mesh index buffer and mesh-info buffer. It is independently reachable in multi-window hosts (for example, a Helix3D editor plus the front 3D window, or a reloaded editor engine).

## Environment

- HelixToolkit.Nex 1.4.0, commit `3876748883007972abdde61651f32e20cafd8ee7`
- Multi-engine WPF host: `neo-bpsys-wpf` Helix3D creates separate editor and front engines in one process
- Evidence: Host workaround code in `SceneRenderer.RequestMeshDrawStreamRebuild` toggles a PBR anchor property specifically to force a global material event; reviewers found the same singleton bus used by geometry/instancing data. Static analysis only; no runtime reproduction was performed for this issue.

## Problem code

All links point to commit `3876748883007972abdde61651f32e20cafd8ee7`.

1. Publication uses the static bus ([`GeometryManager.cs` line 22](https://github.com/helix-toolkit/helix-toolkit-nex/blob/3876748883007972abdde61651f32e20cafd8ee7/Source/HelixToolkit-Nex/HelixToolkit.Nex.Geometry/GeometryManager.cs#L22), publish at lines 82, 114, 151, 284):

```csharp
private static readonly EventBus _eventBus = EventBus.Instance;
...
_eventBus.PublishAsync(new GeometryUpdatedEvent(geometry.Id, GeometryChangeOp.Added));
```

2. `StaticMeshIndexData` subscribes on the same static bus and resolves the ID in its own engine ([`StaticMeshIndexData.cs` lines 6-50](https://github.com/helix-toolkit/helix-toolkit-nex/blob/3876748883007972abdde61651f32e20cafd8ee7/Source/HelixToolkit-Nex/HelixToolkit.Nex.Engine/Data/StaticMeshIndexData.cs#L6-L50)):

```csharp
private static readonly EventBus _eventBus = EventBus.Instance;
...
_sub = _eventBus.Subscribe<GeometryUpdatedEvent>((e) =>
{
    var geometry = _resourceManager.Geometries.GetGeometryById(e.GeometryId);
    if (geometry is not null && !geometry.IsDynamic && e.ChangeType == GeometryChangeOp.Added)
        _lastDataUpdateTicks = Stopwatch.GetTimestamp();
});
```

3. `MeshInfoData` subscribes to the same event and unconditionally marks its buffer dirty ([`MeshInfoData.cs` lines 6-38](https://github.com/helix-toolkit/helix-toolkit-nex/blob/3876748883007972abdde61651f32e20cafd8ee7/Source/HelixToolkit-Nex/HelixToolkit.Nex.Engine/Data/MeshInfoData.cs#L6-L38)):

```csharp
private static readonly EventBus _eventBus = EventBus.Instance;
...
_sub = _eventBus.Subscribe<GeometryUpdatedEvent>((e) =>
{
    _lastDataUpdateTicks = Stopwatch.GetTimestamp();
});
```

The update then uploads the full mesh-info table for this engine, even if the event came from another engine.

4. Geometry/instancing pool IDs are engine-local: every `GeometryManager` has its own `Pool<GeometryResourceType, Geometry>` starting from index 0 ([`GeometryManager.cs` lines 28-29](https://github.com/helix-toolkit/helix-toolkit-nex/blob/3876748883007972abdde61651f32e20cafd8ee7/Source/HelixToolkit-Nex/HelixToolkit.Nex.Geometry/GeometryManager.cs#L28-L29)).

5. The host creates at least two engines (editor and front); when engine A adds/removes/updates a geometry, engine B's `StaticMeshIndexData`/`MeshInfoData` receive the event. `StaticMeshIndexData` may read engine B's slot with the same numeric ID (or `null`), and engine B's static index buffer can be rebuilt at an unrelated time; with the stale `FirstIndex` defect this amplifies reconciliation races. The same global bus also carries `InstancingUpdatedEvent` consumed by `DrawStreamBase`/`InstancingManager`.

## Trigger conditions

1. The process has two or more Nex engines alive at the same time (two viewports/windows, or a closed engine not fully disposed while a new one is created).
2. Engine A adds, updates, or removes a static geometry (or an instancing), causing a `GeometryUpdatedEvent` / `InstancingUpdatedEvent` with its engine-local numeric ID to be published on `EventBus.Instance`.
3. Engine B has a subscriber registered for that event type. Engine B looks up the ID in its own pool, finds either another geometry with the same slot number or `null`, and schedules spurious or missing/incorrect static-index rebuilds; it may also throw from out-of-range pool access during concurrent import (see the unsynchronized pool issue).

## Impact

- Cross-engine interference: unrelated engine's static index buffer / mesh info buffer / draw streams are rebuilt on every event, and the true owner engine may rely on an event ordering that gets interleaved with other engines' processing.
- Wrong ID resolution can mark the incorrect engine's buffer dirty, contributing to stale `FirstIndex` values or out-of-range accesses when geometry pools shrink/grow.
- With the `MaxFrameInFlight` and disposal workarounds this becomes an additional source of GPU buffer churn; in the worst case a rebuild/resize occurs while a frame is in flight and produces an MMU Fault.

## Suggested fix

- Make event delivery per-engine instead of a process-wide static `EventBus.Instance`: inject an `EventBus` per `IContext`/engine and pass it to `GeometryManager`, data streams, PBR/instancing managers, and all subscribers.
- If a global bus must remain for compatibility, include an engine/context identity in every event payload and have subscribers ignore events from other contexts; do not use a bare engine-local index as a cross-engine identifier.
- Use generation-checked handles (`Handle<T>`) rather than raw indices for event/update references, so recycled pool slots cannot alias old events.
- Add a two-engine test that adds/removes geometry in engine A and verifies engine B receives no rebuild and no state change.
