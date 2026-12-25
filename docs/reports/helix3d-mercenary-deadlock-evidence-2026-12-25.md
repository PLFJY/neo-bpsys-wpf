# Helix3D “佣兵”模型触发进程死锁现场数据（2026-12-25）

- 现场时间：2026-12-25 04:48（本地时间，Australia/Sydney）。采集完成后进程 PID 43764（`neo-bpsys-wpf`，窗口 `Helix3D 编辑器`）仍保持未响应状态，**未结束进程**。
- 证据目录：`docs/reports/evidence/helix3d-mercenary-deadlock-2026-12-25/`（原始日志、线程栈、线程列表、GPU 事件 XML/可读文本、显卡信息、库条目、包文件、模型统计）。

## 1. 触发序列（latest.txt）

- 04:48:23 进入 Helix3D 页；04:48:31 打开活动包 `aca2a442f36b41f7a721c4696114c098`（默认3D包）。
- 04:48:36 编辑器初始加载完成：`scene loaded models=2 lights=3`，`editor scene updated models=2 previews=5`。
- 04:48:46 预览 `editor-preview:sur:2 -> 幸运儿.png`；04:48:49 -> `野人.png`；04:48:51.968 -> `医生.png`（均正常，每次出现 `scene updated models=7 lights=3` 后紧随 `editor loaded`/`editor scene updated models=2 previews=5`）。
- 04:48:54.371 `character download start id=佣兵.png`
- 04:48:54.398 `editor preview editor-preview:sur:2 -> 佣兵.png`
- 04:48:54.406 `scene updated models=7 lights=3`
- 04:48:54.710 `GltfPreprocessor glTF 预处理完成：source=...\Library\models\768a30b8e9d74afea266aa941e2abd79\model.gltf`（之后无任何日志）
- 04:48:54.749 `nvlddmkm` Event ID 153（GPUID: 100）；04:48:55.235~55.239 多条 Event ID 13 `Graphics SM Warp Exception ...: MMU Fault` / `Multiple Warp Errors` / ESR 值；04:48:55.249 再次 Event ID 153。

## 2. 进程与线程状态

- 04:51:07 采集：`Responding=False`，CPU=172.8s，WorkingSet=871MB，Private=1.45GB，Threads=75，StartTime=04:48:01，MainWindowTitle=Helix3D 编辑器（`process.txt`、`threads.txt`）。
- `dotnet-stack report -p 43764`（`stack-43764.txt`）：UI 线程 0x209C 栈顶为
  `HelixToolkit.Nex.Engine.Engine.WaitForIdle()` ← `HelixToolkit.Nex.Wpf.HelixViewport.OnRender(DrawingContext)` ← WPF `MediaContext.FireInvokeOnRenderCallbacks` / `Dispatcher`。
- `VulkanTransferQueue.WorkerLoop()` 工作线程阻塞在 `BlockingCollection.Take`；其余线程多为 `WaitHandle`/线程池/VS WpfTap 等待。
- 与 2026-12-24 两次死锁（PID 44552、25232）栈一致：GPU MMU Fault 后 UI 线程阻塞在 `vkWaitForFences(UINT64_MAX)` 路径（见 `helix3d-deadlock-root-cause-fixes-2026-12-24.md`）。

## 3. 模型“佣兵”数据（库 ID `768a30b8e9d74afea266aa941e2abd79`）

- 库目录：`%LOCALAPPDATA%\neo-bpsys-wpf\Helix3D\Library\models\768a30b8e9d74afea266aa941e2abd79`（5.1MB；副本在采集临时目录 `%TEMP%\helix3d-deadlock-mercenary-20261225\mercenary-model`，原始目录未动）。
- 源 `model.gltf`：1,198,729 字节，SHA-256 `4800dfa533bed0191c89b52854156094a496ee644ee284291c35ee1e244c6410`，generator `Created using the official Cinema 4D glTF Exporter 1.000x284978`；1 scene、104 nodes、4 meshes、4 skins、3 materials、3 textures，3 张纹理以 base64 JPEG（含 ICC Profile）内嵌在 glTF 中。
- 预处理输出 `model.helix8.gltf`（04:48:54.709 生成）：718,933 字节，SHA-256 `7de6c6c0ab2a1d1b6157ee61f8d9f84cd305db408fb1763d3d60c803a29eca0a`，与旧缓存 `model.helix5.gltf` 完全相同；使用外部 `model.helix_tex0/1/2.png`（04:48:54.5~54.7 生成）。因此本次故障与 helix8 输出内容变化无关（输出与旧版相同）。
- 包文件：`...\Library\packages\aca2a442f36b41f7a721c4696114c098.bp3d.json`（04:48 修改；已复制到证据目录），其中包含 `佣兵` 预览项。`library.json` 条目见 `library-mercenary.json`。
- 详细模型统计见 `mercenary-model-stats.json`。

## 4. 待排查方向（供后续修复）

1. 与 2026-12-24 根因假设一致：静态索引池重排（`GeometryManager.UploadStaticMeshIndices`）+ `StaticMeshIndexData` 忽略 Removed/Updated + `MeshDrawStream` 缓存旧 `FirstIndex`，在特定模型（佣兵）的几何体数量/顺序/合并方式触发下出现 GPU 越界 MMU Fault。
2. 本次运行的插件 DLL（`neo-bpsys-wpf/bin/.../Plugins/top.plfjy.bpsys.Helix3D/neo-bpsys-wpf.Helix3D.dll`，2026-12-25 00:15，811008 字节）中已包含 `RequestMeshDrawStreamRebuild` 与 `MaxFrameInFlight` 修复符号，说明 2026-12-24 的绕过修复**未能阻止**“佣兵”触发 GPU fault；`佣兵` 预处理完成 0.04s 后即出现 MMU Fault，UI 线程仍停在 `WaitForIdle`。需要据此重新评估根因（可能有另一条索引/缓冲失效路径，或锚点重建事件时序仍不满足）。
3. 可对照 `佣兵` 的 4 skins/4 meshes 与已触发过事故的 `野人`（`fa415e8e...`）模型结构；检查模型切换删除旧预览 + 新建 9 个阴影几何体后静态索引偏移变化、锚点重建事件时序。

## 5. 证据文件清单

- `latest.txt`、`run-state.json`、`log-20261225_044807*.txt`（运行日志）
- `process.txt`、`threads.txt`、`stack-43764.txt`（进程/线程/dotnet-stack）
- `system-events.txt`、`nvlddmkm-events-xml.txt`、`nvlddmkm-events-readable.txt`、`gpu.txt`（Windows 事件日志与显卡）
- `library-mercenary.json`、`library-mercenary-excerpt.txt`、`aca2a442f36b41f7a721c4696114c098.bp3d.json`、`default.bp3d.json`（库与活动包）
- `mercenary-model-stats.json`（模型文件哈希、glTF 统计、helix8 统计）
