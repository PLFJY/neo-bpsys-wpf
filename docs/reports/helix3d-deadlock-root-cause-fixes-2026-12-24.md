# Helix3D 进程死锁根因分析与修复报告（2026-12-24）

- 范围：Helix3D 编辑器/前台窗口在切换模型时进程无响应、GPU `nvlddmkm` MMU Fault。
- 约束：本轮**未做任何实机复现或运行验证**，仅根据既有日志、线程栈、Windows 事件日志与 HelixToolkit.Nex 1.4.0（commit `3876748883007972abdde61651f32e20cafd8ee7`）源码做静态分析；此前已卡死的 PID 25232 进程保持原状，未结束。
- 上游问题文案：
  - [DrawStreamBase 环形缓冲增量写入](helix-toolkit-nex-issue-drawstreambase-ring-buffer.md)
  - [StaticMeshIndexData 忽略删除且 MeshDraw 缓存过期 FirstIndex](helix-toolkit-nex-issue-static-mesh-index-stale-offsets.md)
  - [WPF HelixViewport 在 UI 线程无限等待 GPU fence](helix-toolkit-nex-issue-wpf-viewport-unbounded-wait-deadlock.md)
  - [PBR 材质事件跨引擎全局广播](helix-toolkit-nex-issue-pbr-cross-engine-material-events.md)

## 1. 现象与证据

两次独立的卡死（均在切换 Helix3D 预览角色后触发）：

| 时间（本地） | 触发操作 | 日志/证据 | 结果 |
| --- | --- | --- | --- |
| 2026-12-24 16:03:59 | 预览 `editor-preview:sur:1 -> 野人.png` | `%APPDATA%\neo-bpsys-wpf\Log\latest.txt`；`deadlock-20261224-1605.txt`；`deadlock-stack-44552.txt`；`run-state-deadlock-44552.json` | 进程 44552 `Responding=False`，UI 线程停在 `HelixViewport.OnRender -> Engine.WaitForIdle`；系统日志 16:03:59 `nvlddmkm` Event ID 153（GPUID: 100）与多条 Event ID 13 `MMU Fault`；随后强制结束导致 16:07:41 `Kernel-Power` 41 重启 |
| 2026-12-24 16:48:54 | 预览 `editor-preview:sur:0 -> 野人.png`（此时 `GraphicsSettings.MaxFrameInFlight=1` 已生效） | `%APPDATA%\neo-bpsys-wpf\Log\latest.txt`；`deadlock2-20261224-1649.txt`；`deadlock2-stack-25232.txt` | 进程 25232 `Responding=False`，UI 线程同样停在 `HelixViewport.OnRender -> Engine.WaitForIdle`；16:48:54 `nvlddmkm` Event ID 153 / Event ID 13 `MMU Fault`（ESR `0x5257b0=0x82f0017` 等）；本轮保持进程未结束 |

两次事故中，模型切换对应的日志顺序一致：

```
16:48:53.508 character download start id=野人.png
16:48:53.549 character preview editor-preview:sur:0 -> 野人.png
16:48:53.553 asset library ready root=...
16:48:53.559 scene updated models=6 lights=3
（约 0.5 s 后 GPU MMU Fault）
```

线程栈显示 WPF UI 线程调用 `HelixViewport.OnRender(DrawingContext)`，随后进入 `HelixToolkit.Nex.Engine.Engine.WaitForIdle()`；该等待进入 `VulkanImmediateCommands.Wait()` 的 `vkWaitForFences(..., UInt64.MaxValue)`，GPU 发生 MMU 故障后该 fence 不再完成，UI 线程永久阻塞。

## 2. 根因链

死锁不是单一缺陷，而是“GPU 故障触发 + UI 同步无限等待放大”的链条：

### 2.1 触发：静态索引缓冲重排后 MeshDraw 仍使用旧 FirstIndex（本轮新定位）

1. 模型切换会删除旧模型、创建新模型，并在 `CreateShadowLayers` 中同步创建 9 个静态阴影几何体（`SceneRenderer.cs` 中 `CreateShadowLayers` 的 `_world.ResourceManager.Geometries.Add(geometry)`）。几何体池的空洞会被复用。
2. `GeometryManager.UploadStaticMeshIndices()` 按池槽位顺序重算每个静态几何体的 `geometry.IndexOffset`（`GeometryManager.cs:156-183`）。
3. `StaticMeshIndexData.OnInitializing` 中的 `GeometryUpdatedEvent` 订阅只处理 `GeometryChangeOp.Added`（`StaticMeshIndexData.cs:38-45`），忽略 `Removed`/`Updated`；`GeometryManager.Remove` 发布 Removed（`GeometryManager.cs:284`）后静态索引缓冲不会及时重建/缩小。
4. `MeshDrawStream.CreateDrawInfo` 在 `MeshDraw.FirstIndex` 中**快照**了 `geometry.IndexOffset`（`MeshDrawStream.cs:73`），而 `MeshDrawStream` 不订阅 `GeometryUpdatedEvent`，只在 `EntityAdded/Removed` 或 `MaterialPropsChanged(TypeChange)` 时重建。
5. 下一次 `Added` 触发 `StaticMeshIndexData.Update()`：`_context.WaitAll(false)` 后用 `ElementBuffer.WriteDynamic` 重写静态索引缓冲并按池顺序重排偏移，但既有模型的 `MeshDraw.FirstIndex` 仍是旧值；缓存偏移可能超过缩小后的索引缓冲，或指向被重排的别处索引。着色器按 `firstIndex` 取索引时越界，GPU 报 MMU Fault（`Graphics SM Warp Exception`/`MMU Fault`）。

### 2.2 放大器：DrawStreamBase 环形缓冲增量写入

`DrawStreamBase` 以 `GraphicsSettings.MaxFrameInFlight`（默认 2）建 `RingElementBuffer`，但 `ApplyIncrementalUpdates()` 直接 `_buffer.WriteElement(newDraw, drawIndex)`，不 `Advance()`、不等待、不检查容量/返回值；只有重建路径才调用 `Advance()`/`EnsureCapacity()`。GPU 仍读取上一帧槽位时 CPU 可覆写同一槽位，`MeshDraw` 中 64 位 GPU 地址被撕裂后同样会触发 MMU Fault（详见已有 issue）。插件已在 `SceneRenderer.Initialize` 设置 `GraphicsSettings.MaxFrameInFlight = 1` 使提交串行化；但第二轮事故证明还有其他触发路径（即 2.1）。

### 2.3 死锁：WPF viewport 在 UI 线程无超时等待 GPU fence

`HelixViewport.OnRender`（`HelixViewport.cs:65-85`）和 `OnCompositionRendering`（`HelixViewport.cs:234-265`）均在 WPF UI 线程上无超时调用 `Engine.WaitForIdle()`；`Engine.WaitForIdle` 对所有提交句柄调用 `Context.Wait`，最终 `VulkanImmediateCommands.Wait` 调用 `vkWaitForFences(..., UINT64_MAX)` 并持有 `SubmitLock`（`VulkanImmediateCommands.cs:740-790`）。一旦 GPU 因上述缺陷发生 MMU Fault 且 fence 不再完成，UI 线程永久阻塞、消息循环停止；其他尝试提交的线程也会阻塞在 `SubmitLock` 上。插件此前在 `Tick` 中为环形缓冲加的“变更后 4 帧 `WaitForIdle`”和 `ProcessRetiredImports` 等待进一步增加了 UI 线程阻塞点。

### 2.4 次要上游缺陷：PBR 材质事件跨引擎广播

`PBRMaterialProperties`/`PBRPropertyData` 使用进程级静态 `EventBus.Instance`，每个引擎维护自己的 `PBRPropertyManager` 池；外引擎的材质索引若超过本引擎 `LastObjectIndex`，`PBRMaterialPropertyManager.UploadDynamic` 抛 `ArgumentOutOfRangeException`，且 `_updatedProps.Clear()` 被跳过，可能导致后续帧持续异常。插件的 2048 槽位锚点只是权宜之计。

## 3. 上游 issue 文案

已为每个上游缺陷提供英文 Markdown issue，含缺陷描述、触发条件、问题代码/行号与建议修复：

1. `docs/reports/helix-toolkit-nex-issue-drawstreambase-ring-buffer.md`（增补第二次事故与 `MaxFrameInFlight=1` 后的复现事实）
2. `docs/reports/helix-toolkit-nex-issue-static-mesh-index-stale-offsets.md`（本轮核心新缺陷）
3. `docs/reports/helix-toolkit-nex-issue-wpf-viewport-unbounded-wait-deadlock.md`（UI 线程无限等待导致死锁）
4. `docs/reports/helix-toolkit-nex-issue-pbr-cross-engine-material-events.md`（跨引擎 PBR 事件池越界）

## 4. 本仓库修复

改动文件：`Built-inPlugins/neo-bpsys-wpf.Helix3D/Controls/SceneRenderer.cs`

1. **几何变更后强制所有 MeshDrawStream 重建**（`RequestMeshDrawStreamRebuild`）：
   - Nex 1.4 的 `IDrawStream<T>` 接口没有公开的 `MarkRebuildNeeded()`；唯一公开且能触发全流重建的事件是 PBR 材质的 `MaterialPropertyOp.TypeChange`（`MeshDrawStream.OnInitializing` 订阅）。
   - 新增方法将已持有的 PBR 锚点材质 `MaterialTypeName` 依次设为 `Unlit`、再设回 `PBR`，在下一个 `BeginFrame` 的 `ProcessEvents` 中触发 `MeshDrawStream.MarkRebuildNeeded()`；随后 `WorldDataProvider.Update` 顺序为 `ResourceManager.Update()`（先处理延迟几何删除并 `StaticMeshIndexData.Update()` 重排索引）→ `SceneState.Update()` → `SkinningData.Update()` → `MeshDrawStreamRegistry.Update()`，重建时读取最新的 `Geometry.IndexOffset`/`IndexCount`，刷新 `FirstIndex`。
   - 调用点：
     - `CreateModelSlot` 末尾（模型导入及 `CreateShadowLayers` 的 9 个几何体全部注册后）；
     - `ProcessRetiredImports` 实际释放了已退役 GPU 资源后（延迟几何删除在下一帧 `ResourceManager.Update()` 生效，重建与重排同帧完成）；
     - `ReleaseSceneNodes` 结束处（非 `Dispose` 路径），清场后把剩余绘制命令与几何状态对齐。
   - 重建在模型创建/删除时各触发一次全流重建，代价为一次 draw 重建；相比 GPU 越界故障是可接受的。
2. **移除插件在 UI 线程上不必要的周期 `WaitForIdle`**：
   - 删除 `_gpuIdleUntilFrame` 与 `RequestGpuIdleWindow()`；
   - `MaxFrameInFlight = 1` 已使 `Engine.BeginFrame()` 在每帧 `Data.Update` 前等待上一提交完成，DrawStream 增量更新不再存在跨帧环槽并发，因此不再需要在 `Tick`、`CreateModelSlot`、`RemoveModelSlot`、`RetireImport/RetireNode` 中为环形缓冲做 4 帧等待；
   - `Tick` 不再每帧调用 `WaitForIdle`，只保留 `ProcessRetiredImports`；`ProcessRetiredImports` 仅在真正释放节点/导入的当帧调用一次 `WaitGpuIdle()`（在 `Tick` 中、`BeginFrame` 前释放，必须先等 GPU 空闲才安全释放 Vulkan 资源），释放完成后通过上述重建事件使延迟删除与新索引布局一致；
   - `ReleaseSceneNodes` 释放整场节点/导入前的 `WaitForIdle` 与 `Dispose` 中的等待保留（关闭/清场路径，资源释放前必须确保 GPU 空闲）。
3. 此前工作区已包含的修复（本轮未回退）：`GltfPreprocessor` helix8（去掉所有蒙皮节点变换并按 IBM×jointWorld 计算蒙皮包围盒，修复贴图与尺寸问题）、阴影层 `IsTransparent = true`、`ModelInstance.CastShadow/ReceiveShadow` 与属性面板开关、`CharacterCalibration.ModelScaleMultiplier` 及 3DViewerIDV 缩放表、`MaxFrameInFlight = 1`。这些属于同一未提交改动集。

## 5. 静态验证

- 插件构建：`dotnet build Built-inPlugins/neo-bpsys-wpf.Helix3D/neo-bpsys-wpf.Helix3D.csproj -c Debug -p:RunAnalyzers=false -v:q` → **0 errors**，1 warning（SixLabors.ImageSharp 许可提示）；完整构建日志另含既有可空/未使用字段等警告。
- `git diff --check` 通过；`git diff --stat` 显示 7 个已跟踪文件 +313/-60，`git status --short` 显示 6 个既有改动文件、更新后的 drawstreambase issue 与 4 个新增文档。未运行程序、未触发渲染、未结束 PID 25232。
- 由于用户明确要求“严禁实机测试 bug，仅作静态代码分析”，本轮未验证运行时 UI 行为；该修复的正确性依据 Nex 1.4.0 源码调用顺序静态推导（见第 2.1 节与第 4 节）。

## 6. 残余风险与后续

- 若 `vkWaitForFences` 因其他原因（驱动错误、设备丢失）永远不返回，`HelixViewport.OnRender`/`OnCompositionRendering` 内的上游无超时等待仍会让 UI 线程卡住；插件无法完全消除该路径，需要上游按 `helix-toolkit-nex-issue-wpf-viewport-unbounded-wait-deadlock.md` 修复。
- 插件通过切换 PBR 锚点 `MaterialTypeName` 触发全流重建依赖当前 Nex 公共行为；若上游为 `IDrawStream<T>` 增加公开重建接口或修复 `StaticMeshIndexData`/`MeshDrawStream`，应改用官方接口并移除本绕过。
- PBR 材质总量超过 2048 时，跨引擎 PBR 事件仍可能触发 `ArgumentOutOfRangeException`；需上游按 `helix-toolkit-nex-issue-pbr-cross-engine-material-events.md` 将事件范围限定到引擎/资源管理器。
- 模型贴图异常（用户 m28112 第二部分）待死锁修复验证后继续处理；该问题与 helix8 预处理/蒙皮变换相关，本轮为静态分析范围未做实机确认。

## 7. 现场保留

- 卡死进程 PID 25232 未结束；证据文件位于 `%APPDATA%\neo-bpsys-wpf\Log\`：
  - `deadlock-20261224-1605.txt`、`deadlock-stack-44552.txt`、`run-state-deadlock-44552.json`
  - `deadlock2-20261224-1649.txt`、`deadlock2-stack-25232.txt`
- Nex 源码快照：`%TEMP%\nex-repo\Source\HelixToolkit-Nex`（commit `3876748883007972abdde61651f32e20cafd8ee7`）。
