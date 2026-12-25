# PBR material events are process-global while material property pools are per engine

## Summary

`PBRMaterialProperties` publishes `MaterialPropsUpdatedEvent` through the static process-wide `EventBus.Instance` (`_eventBus = EventBus.Instance`). Every `PBRPropertyData` instance (one per `Engine`/`ResourceManager`) subscribes to that same global bus and copies events into its own engine's `_updatedProps` set without any check that the event's `Index` belongs to its pool. `PBRPropertyData.Update()` then calls `PBRMaterialPropertyManager.UploadDynamic(buffer, _updatedProps)`, whose `WriteDynamic` callback throws `ArgumentOutOfRangeException` when `index > pool.LastObjectIndex`.

With two Nex engines alive in one process (for example the Helix3D editor and the Helix3D front window, or two editor windows), material creates/updates/type changes in engine A can address slots that do not exist in engine B's pool. This throws inside the render update path and can leave `_updatedProps` uncleared and the engine wedged. Cross-engine `TypeChange` events also mark every mesh draw stream in every engine for a full rebuild, causing avoidable stalls.

## Environment

- HelixToolkit.Nex 1.4.0 (`3876748883007972abdde61651f32e20cafd8ee7`)
- Any host creating two or more `Engine` instances in one process (HelixToolkit.Nex.Wpf or headless)
- Triggered/amplified by multi-window Helix3D usage with glTF models and shadow-layer materials

## Observed behavior (host workaround history)

In the host application each editor/front window owns an independent Nex engine and material pool. With multiple windows open, PBR material events from one window index into the other window's pool. The host previously worked around the symptom by creating 2048 material slots at startup and keeping the highest-index slot (`index = 2047`) alive as an "anchor" in every engine so that other engines' events remain in range (`SceneRenderer.InstallSharedPbrPoolAnchor`). This is fragile: once more than ~2047 live PBR materials exist in an engine, the pool grows beyond what another engine has, and the throw returns.

## Problem code

`Source/HelixToolkit-Nex/HelixToolkit.Nex.Engine/Data/PBRPropertyData.cs` lines 6–68:

```csharp
private static readonly EventBus _eventBus = EventBus.Instance;
private readonly HashSet<uint> _updatedProps = [];

_sub = _eventBus.Subscribe<MaterialPropsUpdatedEvent>(
    (e) =>
    {
        ...
        _lastDataUpdateTicks = Stopwatch.GetTimestamp();
        if (e.Operation == MaterialPropertyOp.Create)
        {
            _needFullUpdate = true;
        }
        if (!_needFullUpdate)
        {
            if (
                e.Operation == MaterialPropertyOp.Update
                || e.Operation == MaterialPropertyOp.TypeChange
            )
            {
                _updatedProps.Add(e.Index);   // no ownership check: index is from another pool
            }
        }
    }
);
```

`PBRMaterialProperties` publishes with the static bus (`Source/HelixToolkit-Nex/HelixToolkit.Nex.Material/PBRMaterialProperties.cs` lines 73, 875):

```csharp
private static readonly EventBus _eventBus = EventBus.Instance;
...
_eventBus.PublishAsync(new MaterialPropsUpdatedEvent(MaterialTypeId, Index, op));
```

`PBRMaterialPropertyManager.UploadDynamic(ElementBuffer<PBRProperties> buffer, IEnumerable<uint> indices)` lines 92–125:

```csharp
return buffer.WriteDynamic(
    _pool.LastObjectIndex + 1,
    (_pool, indices),
    static (ctx, values) =>
    {
        var (pool, indices) = values;
        foreach (var index in indices)
        {
            if (index > pool.LastObjectIndex)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(indices),
                    $"Index {index} is out of range. Valid range is 0 to {pool.LastObjectIndex}."
                );
            }
            ctx.WriteElement(ref pool.GetRef((int)index), (int)index);
        }
    }
);
```

`PBRPropertyData.Update()` calls this inside the frame update (`WorldDataProvider.Update -> ResourceManager.Update -> PBRPropertyData.Update`); the exception propagates out of the render path and `_updatedProps.Clear()` at line 108 is skipped, so every later update retries the same foreign index.

`MeshDrawStream` also subscribes globally to `MaterialPropsUpdatedEvent` and calls `MarkRebuildNeeded()` on every `TypeChange`; a single material type change in one engine therefore rebuilds all mesh draw streams in every engine on the next frame (a multi-window stutter and a cross-engine interference surface).

## Trigger conditions

1. Two or more Nex `Engine` instances exist in one process (multi-window editor/front output, or any host with two engines).
2. An engine creates/uses a PBR material at an object-pool index larger than another engine's `PBRPropertyManager` last object index (or the other engine has no high anchor).
3. Any PBR property update or type change is published by the larger-pool engine.
4. The smaller-pool engine's next `PBRPropertyData.Update()` iterates the foreign index and throws `ArgumentOutOfRangeException`.

## Suggested fix

- Scope material events to the owning engine/material manager: either put an engine/resource-manager id on `MaterialPropsUpdatedEvent` and have each `PBRPropertyData` filter, or make the event bus per `Engine`/`ResourceManager` instead of static process-global.
- Validate every incoming index against the local pool before adding it to `_updatedProps` (and never throw from the incremental upload path; ignore or log foreign indexes).
- Always clear pending update sets when an upload fails, and leave the engine in a full-update state so the next frame can recover.
- Scope `MeshDrawStream` material-type rebuild triggers the same way so a material change in one engine does not rebuild draw streams in another engine.

## Workaround in the host application

Until fixed upstream, the host keeps one high-index anchor PBR material per engine and monitors the pool size (`SceneRenderer.InstallSharedPbrPoolAnchor` / `LogPbrPoolHeadroom`). This avoids the foreign-index exception only while fewer than 2048 live PBR material slots exist in every engine; it does not fix the global event bus or cross-engine rebuilds.

I can provide the host scenario and stack traces if useful.
