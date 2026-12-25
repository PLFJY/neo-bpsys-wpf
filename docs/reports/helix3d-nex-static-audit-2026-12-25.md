# Helix3D 与 HelixToolkit.Nex 静态安全/稳定性审计报告（2026-12-25）

- 范围：`Built-inPlugins/neo-bpsys-wpf.Helix3D` 以及上游 HelixToolkit.Nex 1.4.0（commit `3876748883007972abdde61651f32e20cafd8ee7`）。
- 约束：仅做静态分析，未在实机上复现、未启动/结束任何卡死中的进程（2026-12-24 的 PID 25232 与 2026-12-25 的 PID 43764 保持原状）。
- 依据：`docs/reports/evidence/helix3d-mercenary-deadlock-2026-12-25/` 的现场日志、线程栈、Windows 事件日志与模型统计，以及 `C:\Users\wszwb\AppData\Local\Temp\nex-repo` 中的 Nex 1.4.0 源码。

## 1. 最新证据摘要

2026-12-25 04:48（本地时间），“佣兵”模型预览触发新的 GPU MMU Fault：

- 04:48:54.398：编辑器预览切换为 `佣兵.png`；04:48:54.406：`scene updated models=7 lights=3`。
- 04:48:54.710：`GltfPreprocessor glTF 预处理完成`（模型 `768a30b8e9d74afea266aa941e2abd79`）；**约 39 ms 后**（04:48:54.749）`nvlddmkm` Event ID 153（GPUID: 100），随后多条 Event ID 13 `Graphics SM Warp Exception ... MMU Fault`。
- 04:51:07 采集时进程 43764 `Responding=False`、CPU 172.8 s、75 线程；UI 线程栈为 `HelixViewport.OnRender(DrawingContext)` → `Engine.WaitForIdle()`（详见 [helix3d-mercenary-deadlock-evidence-2026-12-25.md](helix3d-mercenary-deadlock-evidence-2026-12-25.md) 与证据目录）。
- 本次运行的插件 DLL 已包含 `MaxFrameInFlight = 1` 与 `RequestMeshDrawStreamRebuild` 绕过修复；模型预处理输出 `model.helix8.gltf` 与旧缓存 `model.helix5.gltf` 字节相同。因此该事故**无法**只用旧的 DrawStreamBase 环形缓冲问题或 helix8 几何改动解释。
- “佣兵”模型：4 meshes、4 skins（12 / 34 / 1 / 1 joints）、3 materials、3 张内嵌 base64 JPEG 纹理（含 ICC Profile）；104 个节点；各蒙皮网格索引/权重在静态检查范围内。与之前成功预览记录相比，其特殊点在于 4 个 skins 与多图片模型导入过程中新的几何/材质/纹理与渲染循环同时活动。

## 2. 上游 HelixToolkit.Nex 缺陷

### 2.1 本次新确认（已写入独立英文 issue 文案）

| 编号 | 缺陷 | 位置 | 严重度 | 说明 |
| --- | --- | --- | --- | --- |
| N5 | `GeometryManager` 声称线程安全，但读 API 无锁；`AddAsync` 在 `await` 前把几何体暴露给渲染循环 | `GeometryManager.cs:45-84,130-137,257-260,334-345`；`ResourceManager.cs:171-186` | 高 | 后台 `Importer.PrepareImportAsync` 与渲染线程并发时可能集合修改异常/读到半初始化几何体/数据竞争。Issue：[helix-toolkit-nex-issue-geometry-manager-unsynchronized-async-import.md](helix-toolkit-nex-issue-geometry-manager-unsynchronized-async-import.md) |
| N6 | `Geometry` 的异步上传状态（`_pendingBufferUpdate`、`BufferDirty`）无锁，后台 `WaitForPendingUploadsAsync` 与渲染线程 `TryCompletePendingBufferUpdate`/`UpdateBuffers` 并发 | `Geometry.cs:138,560-740,786-860`；`ResourceManager.cs:171-186` | 高 | 可重复 `ApplyPendingBuffers`、双重释放旧缓冲、丢失上传或在 GPU 仍使用时换掉缓冲，触发 MMU Fault。Issue：[helix-toolkit-nex-issue-geometry-async-upload-state-race.md](helix-toolkit-nex-issue-geometry-async-upload-state-race.md) |
| N7 | 几何/实例化事件走进程级静态 `EventBus.Instance`，但事件 ID 与接收池是引擎本地的 | `GeometryManager.cs:22,82,114,151,284`；`StaticMeshIndexData.cs:6-50`；`MeshInfoData.cs:6-38`；`HelixToolkit.Nex/EventBus.cs` | 高 | 多引擎（编辑器+前台）互相触发静态索引/网格信息重建，可能产生过期/错位索引；与 PBR 跨引擎事件同类但影响几何。Issue：[helix-toolkit-nex-issue-global-eventbus-cross-engine-ids.md](helix-toolkit-nex-issue-global-eventbus-cross-engine-ids.md) |

### 2.2 此前已确认并已有英文 issue 文案（本轮复核仍成立）

| 编号 | 缺陷 | 位置 | 备注 |
| --- | --- | --- | --- |
| N1 | `DrawStreamBase` 增量更新只写当前环形槽，不 `Advance()`/等待；`UploadToGpu()` 仅在完整重建时推进环形槽 | `DrawStreamBase.cs:154-164,190-203,210-271,277-318,372-389` | [helix-toolkit-nex-issue-drawstreambase-ring-buffer.md](helix-toolkit-nex-issue-drawstreambase-ring-buffer.md)；`MaxFrameInFlight = 1` 只能关闭此路径，2026-12-24 第二次与 2026-12-25 事故证明还存在其他路径 |
| N2 | `StaticMeshIndexData` 只处理 `Added`，忽略 `Removed`/`Updated`；`GeometryManager.UploadStaticMeshIndices` 重排全部 `IndexOffset` 而 `MeshDrawStream` 缓存旧 `FirstIndex` | `StaticMeshIndexData.cs:32-70`；`GeometryManager.cs:158-183,284`；`MeshDrawStream.cs:52-83,123-180` | [helix-toolkit-nex-issue-static-mesh-index-stale-offsets.md](helix-toolkit-nex-issue-static-mesh-index-stale-offsets.md) |
| N3 | WPF `HelixViewport.OnRender`/`OnCompositionRendering` 在 UI 线程调用无超时的 `Engine.WaitForIdle()`；底层 `vkWaitForFences(..., UInt64.MaxValue)` 无设备丢失恢复 | `HelixViewport.cs`、`Engine.cs:579-590`、`VulkanImmediateCommands`/上下文 `Wait` 实现 | [helix-toolkit-nex-issue-wpf-viewport-unbounded-wait-deadlock.md](helix-toolkit-nex-issue-wpf-viewport-unbounded-wait-deadlock.md)；GPU MMU Fault 后 fence 永不完成是“卡死”放大链条 |
| N4 | PBR 材质事件为进程全局，材质属性池为每引擎本地；部分上传遇到越界索引抛 `ArgumentOutOfRangeException` 且 `_updatedProps.Clear()` 被跳过 | `PBRPropertyData.cs`、`PBRMaterialPropertyManager.cs`、`MeshDrawStream.cs` | [helix-toolkit-nex-issue-pbr-cross-engine-material-events.md](helix-toolkit-nex-issue-pbr-cross-engine-material-events.md) |

### 2.3 其他相关观察（尚属候选，未作为独立 issue）

- `ElementBuffer.ResizeBuffer` 直接销毁旧 `Buffer`，`BufferResource.Dispose` 通过 `BuffersPool.Destroy` 立即释放；若调用路径没有对全部在飞帧做过 fence 等待，会构成 UAF。当前 `GeometryManager.Add`/`AddAsync` 与 `ResourceManager.Update` 的同步契约需要上游统一澄清（与 N5/N6 同属资源生命周期问题）。
- `StaticMeshIndexData.Update` 未检查 `_buffer.WriteDynamic(...)` 的返回值，失败时仍推进 `_lastBufferUpdateTicks`，会把失败状态永久缓存为“已更新”。

## 3. 本项目内的问题与修复

### 3.1 已修复：预处理缓存非原子写入（Helix3D）

- 问题：`GltfPreprocessor.cs` 对输出 `.helix8.gltf`/`.helix8.glb` 与提取的贴图文件直接 `File.WriteAllText`/`File.WriteAllBytes`；图像在 `Parallel.ForEach` 中并发写入。编辑器、前台窗口或多个异步导入同时处理同一模型时，另一个读取方可能看到半写入文件，导致加载失败或贴图内容异常。
- 修复：`GltfPreprocessor.cs` 新增 `WriteAllTextAtomic`/`WriteAllBytesAtomic`（同目录临时文件 + `File.Move(..., overwrite: true)`，异常时清理临时文件），替换 4 处缓存写入（JSON 输出、提取贴图输出、GLB 输出以及无图片分支）。
- 文件：`Built-inPlugins/neo-bpsys-wpf.Helix3D/Services/GltfPreprocessor.cs`。

### 3.2 已修复：转换模型缓存仅以文件长度校验

- 问题：`ModelFilePreprocessor.cs:31` 只判断 `File.Exists(output) && Length > 20`，截断或损坏的 `.glb` 缓存会被复用。
- 修复：新增 `IsCompleteGlb` 校验 GLB 魔数 `glTF`、版本 2、头部声明长度与实际文件长度一致、JSON chunk 类型/长度合法，再决定复用缓存；异常时视为缓存无效并重新转换。
- 文件：`Built-inPlugins/neo-bpsys-wpf.Helix3D/Services/ModelFilePreprocessor.cs`。

### 3.3 仍存在、受上游缺陷放大的项目侧风险（已记录，不在本轮盲改）

1. `SceneRenderer.ProcessRetiredImports`（`SceneRenderer.cs:1656-1701`）、`ReleaseSceneNodes`/`Dispose` 仍会在 UI 线程调用 `_engine.WaitForIdle()`。只要 GPU fence 因 N1/N2/N5/N6/N7 任一缺陷永不完成，编辑器/前台 UI 就会永久阻塞；项目侧只能避免触发 GPU 故障，或在获得上游带超时的等待 API 后改为非阻塞轮询/超时退出，无法用插件侧无限等待保证安全。
2. `SceneRenderer.RequestMeshDrawStreamRebuild`（`SceneRenderer.cs:1712-1720`）通过反复设置 PBR 锚点 `MaterialTypeName` 广播全局材质事件来强制重建；它依赖 N4/N7 所述进程级 EventBus 且会触发所有引擎的全量重建，属于临时绕过而非根治。
3. 插件在后台线程调用 `Importer.PrepareImportAsync`，而渲染循环与 UI 线程同时运行；N5/N6/N7 下该用法直接暴露数据竞争。建议在上游修复前，将导入准备与场景提交/资源释放串行化，或切换为上游提供的单线程安全提交路径。

## 4. 验证与限制

- 已执行：`dotnet build Built-inPlugins/neo-bpsys-wpf.Helix3D/neo-bpsys-wpf.Helix3D.csproj -c Debug --no-restore` → **0 个错误**（386 个既有警告，主要为可空性与 ImageSharp 许可提示）。
- 未执行：实机启动、模型切换复现、GPU/驱动运行时测试（按约束禁止）；因此 N5–N7 的触发时序与硬件 MMU Fault 关联是基于源码与既有现场证据的静态推断，尚待上游复现确认。
- 死锁/模型贴图/阴影/缩放等此前改动仍在工作区未提交；本次仅新增静态审计文档与两处缓存安全修复。

## 5. 建议的修复顺序

1. 上游优先修复 N5/N6（并发导入与 Geometry 状态机）以及 N7（按引擎隔离事件总线），这是“新模型导入中触发 GPU fault”的核心候选路径。
2. 上游为 N3 增加 `WaitForIdle(timeout)`/设备丢失检测，避免任何后续 GPU 故障把 WPF UI 永久卡死。
3. 上游修复 N1/N2/N4 的缓冲与索引生命周期问题，并补充并发导入 + 多引擎测试。
4. 项目侧保留本轮缓存原子写入与 GLB 校验修复，移除对进程级事件广播的 `RequestMeshDrawStreamRebuild` 依赖；在上游 API 就绪后替换 UI 线程 `WaitForIdle`。
