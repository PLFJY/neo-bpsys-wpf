# Unbounded recursion over glTF node hierarchy in `SceneBuilder.RecordNode` can cause `StackOverflowException`

## Summary

- **Severity:** Medium
- **CWE:** CWE-674 (Uncontrolled Recursion)
- **Affected version:** HelixToolkit.Nex 1.4.0 (`3876748883007972abdde61651f32e20cafd8ee7`)
- **Affected file:** `Source/HelixToolkit-Nex/HelixToolkit.Nex.glTF/Internal/SceneBuilder.cs:333, 494, 607-614`

`SceneBuilder.RecordNode` (and its async twin `RecordNodeAsync`) recursively walks `gltfNode.Children` with no visited set and no depth limit. A crafted glTF with a self-referencing/cyclic node graph or an extremely deep hierarchy triggers unbounded recursion and a `StackOverflowException`, which cannot be caught in .NET and terminates the entire process.

## Root cause

```csharp
// SceneBuilder.cs:606-614
// Recursively process children, preserving order
if (gltfNode.Children != null)
{
    foreach (int childIndex in gltfNode.Children)
    {
        RecordNode(buffer, model, childIndex, handle);
    }
}
```

`RecordNode` has no `_visiting`/visited set for node indices and no maximum depth or total node budget. The glTF node graph comes straight from attacker-controlled JSON; cycles (`node A child of B` and `B child of A`) and chains of thousands of nodes are valid JSON and pass any structural parse. The synchronous `Importer.Import` call cannot convert a stack overflow into an `ImportResult` diagnostic even if callers wrap the call in `try/catch`.

## Trigger conditions

- Victim imports a crafted `.gltf`/`.glb` whose `nodes[].children` contains a cycle or a chain deep enough to exhaust the thread stack (typically tens of thousands of nested nodes), through `Importer.Import` / `ImportAsync` / `PrepareImport` with default configuration.

## Impact

Process-terminating stack overflow (denial of service) during import; no managed exception handler can recover.

## Suggested fix

- Track the active ancestor path / visited node indices (e.g. `HashSet<int>` per recording or iterative traversal) and reject any cycle as an `ImportDiagnostic` error.
- Enforce a configurable maximum hierarchy depth (e.g. 512/1024) and total nodes; skip the offending subtree and emit a diagnostic.
- Prefer converting both `RecordNode` and `RecordNodeAsync` to an explicit iterative stack/queue traversal with depth and visited bookkeeping.

## Verification

Statically confirmed against the Nex 1.4.0 source; no live execution or exploit was performed.
