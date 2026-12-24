# Helix3D 编辑器切换角色后 GPU MMU Fault / 进程卡死问题报告

- 报告生成时间：2026-12-22 06:35（Australia/Sydney）；**07:45 更新**（补充 Helix Toolkit Nex 1.4.0 源码级排查结论）
- 状态：事故进程结束后系统已重启；本轮仅做源码/资产静态分析与证据整理，未在本机复现、未加载“斗牛士”或“喧嚣”触发渲染
- 涉及插件：`Built-inPlugins/neo-bpsys-wpf.Helix3D`（HelixToolkit.Nex 1.4.0）
- 现场证据目录：`C:\Users\wszwb\Documents\Helix3D-deadlock-evidence\`
- Nex 参考源码：`%TEMP%\nex-repo\Source\HelixToolkit-Nex`（commit `3876748`，标签 `v1.4.0`，含 `origin/release-1.4` 提交 `4c208de`）

## 1. 事故摘要

用户把 3D 编辑器预览角色切换为“斗牛士”后，应用进程进入无响应：窗口不再响应，Windows 性能计数器显示该进程的 `engtype_graphics_1` GPU 引擎占用约 99.8%。同一时刻（2026-12-22 06:28:15）系统日志记录到 NVIDIA 驱动的 GPU SM MMU Fault / Multiple Warp Errors；此前切换“喧嚣”时（04:37、05:41）也记录了同类型错误。结论是：

> 直接原因是新切换的角色在 Nex 渲染管线（原生 glTF 动画 + 蒙皮）中触发 GPU 硬件级 MMU Fault，显卡/驱动随后挂起；应用的渲染线程和 UI 线程阻塞等待 GPU，进程显示无响应；若强制结束进程，驱动恢复过程中可能导致整机卡死。

**07:45 更新后的关键修正**：经逐行阅读 Helix Toolkit Nex 1.4.0 源码，旧版报告中“skin 缺少 `skeleton` 字段导致 Nex 蒙皮越界”的判断**不能成立**——Nex 的 `SceneBuilder.CreateSkeleton` 根本不读取 `skin.skeleton`，只使用 joints 与 inverseBindMatrices，而且蒙皮着色器对 joints、顶点、权重索引都有边界判断。现有证据能确认的只是“某些 GPU 渲染导致 SM MMU Fault”；代码级最值得优先验证的是 **>64 关节蒙皮的 Palette 计算着色器多 workgroup 调度** 以及**插件侧旧模型资源释放/异步切换与 PBR 材质池的并发与生命周期缺陷**。详见第 4 节。

## 2. 现场证据链

### 2.1 进程状态（06:33:57 / 06:35:02 两次采样）

- 进程：`neo-bpsys-wpf.exe`，PID **38804**，启动时间 2026-12-22 06:26:48
- `Responding = False`
- CPU 时间：46.20 s（06:35 采样）
- 工作集 752.1 MB，私有内存 995.2 MB，线程 71，句柄 1501
- GPU Engine 计数器（`\GPU Engine(*)\Utilization Percentage`）：
  - `pid_38804_luid_0x00000000_0x0001bb88_phys_0_eng_10_engtype_graphics_1 = 99.7%`（06:33 采样为 99.8%）
  - 其它引擎（3d/copy/compute 等）为 0.0%
- `nvidia-smi`（06:33:57）：NVIDIA GeForce RTX 4080，驱动 621.40，57°C，GPU-Util 33%（瞬时采样），显存 2294 MiB / 12282 MiB
- 线程快照（`threads.txt`）：CPU 时间最高的线程均处于 `Wait / UserRequest`，其中 4 个线程累计 CPU 20.0 s、8.95 s、2.53 s、1.58 s；未得到托管代码调用栈（为避免进一步影响已经挂起的 GPU，没有对进程做附加调试）

### 2.2 Windows 系统日志（GPU 故障）

`system-gpu-events-full.txt`（最近 2 小时共 87 条相关事件，包含 04:37、05:41、06:28 三次事故）中，**06:28:15** 的记录：

- `nvlddmkm id=153`：`Error occurred on GPUID: 100`
- `nvlddmkm id=13`：`Graphics SM Warp Exception on (GPC 4, TPC 5, SM 0): MMU Fault`
- `nvlddmkm id=13`：`Graphics SM Global Exception on (GPC 4, TPC 5, SM 0): Multiple Warp Errors`
- `nvlddmkm id=13`：`Graphics Exception: ESR 0x526f30=0x8290017 0x526f34=0x4 0x526f28=0xf812b60 0x526f2c=0x1104`
- 随后多条不同 SM（GPC 4 TPC 1、GPC 3 TPC 5 等）重复 `MMU Fault` / `Multiple Warp Errors`
- 04:37 与 05:41 的事故同样出现 `GPUID: 100`、`MMU Fault` 和 ESR 错误，说明不是偶发的窗口消息问题，而是同一类 GPU 故障
- 此前还出现过 `Kernel-Power 41`（系统未正常关机），与强制结束卡死进程后的整机失去响应一致
- 用户补充：Windows 重启过程中服务/驱动重新初始化也出现卡死、风扇转速异常（可能停转或低速）。这发生在进程已被结束之后，不能用应用层异常解释，属于驱动/固件/供电/散热层面的系统恢复问题（见 4.4）。

### 2.3 应用日志

- `%APPDATA%\neo-bpsys-wpf\Log\latest.txt`（已复制到证据目录 `app-latest.txt`）：
  - 06:26:49 本次启动；06:26:50 提示上一次运行（PID 17168，05:26 启动）未正常退出（Unclean shutdown）
  - 最后一条业务日志为 06:27:33 的教程播放记录，之后的切换角色、GPU 故障、卡死均没有任何托管异常或插件日志
- 插件默认不写导入/渲染诊断日志，因此日志中查不到 06:28 左右的模型导入信息
- **补充核对**：`helix3d-render-debug.log` 最后一条 tick 为 02:53:23（`models=6 imported=6 lights=2`）；其后 03:46:54 记录了 `character bp:sur:3 -> 斗牛士.png`，03:46:58 又切回 `调香师`。也就是说，在前台窗口的该次运行里，斗牛士至少成功存在了数秒（调试日志可能因窗口关闭/调试开关关闭而无后续 tick）。这提示“斗牛士在任何路径下必触发故障”的表述过强，故障与运行场景（编辑器/前台窗口、当前模型数量、阴影层、选中高亮、并发状态、驱动状态）有关，也进一步降低了“模型文件本身必定越界”的简单结论。

### 2.4 3D 包状态（事故发生时）

活动包：`aca2a442f36b41f7a721c4696114c098`
文件：`%LOCALAPPDATA%\neo-bpsys-wpf\Helix3D\Library\packages\aca2a442f36b41f7a721c4696114c098.bp3d.json`

事故时保存内容（修改前备份：`aca2-package-before-fix.json`，最后写入 2026-12-22 06:28:14）：

```json
"PreviewCharacters": {
  "editor-preview:sur:1": "幸运儿.png",
  "editor-preview:sur:2": "斗牛士.png"
}
```

时间线高度吻合：

| 时间 | 事件 |
| --- | --- |
| 06:26:49 | 应用启动（PID 38804） |
| 06:27:33 | 应用日志最后一条记录 |
| 06:28:14 | 3D 包文件写入（选择了“斗牛士”作为 `editor-preview:sur:2`） |
| 06:28:15 | 系统日志出现 GPU `MMU Fault` / `Multiple Warp Errors` |
| 06:33:44 | 用户反馈切换斗牛士后进程疑似死锁、GPU 占用满 |

**已做的现场保护**：在进程仍在运行、未结束进程的情况下，已将活动包中 `editor-preview:sur:2` 从 `斗牛士.png` 改回 `幸运儿.png`（写回后为 `sur:1=幸运儿`、`sur:2=幸运儿`），并保留了修改前备份，避免重启后编辑器一打开就自动加载“斗牛士”再次触发故障。当前活动包仍为安全状态（无临时测试模型/动作）。

### 2.5 相关模型静态特征对比

通过读取 `library.json` 与各模型 `model.gltf`（原始文件，不启动渲染器），并结合预处理后的 `.helix5.gltf`：

| 项目 | 斗牛士（本次触发） | 喧嚣（此前触发） | 幸运儿（当前正常） |
| --- | --- | --- | --- |
| 资产 ID | `54b3eb91cb6d4130ac0cc81829cd0192` | `36362fb247f549e1b7e4a582c2c5a1df` | `bbd92014fd4d41f28dc377a740b56abf` |
| nodes / meshes / materials | 91 / 1 / 3 | 125 / 5 / 4 | 50 / 2 / 2 |
| skins（joints） | 1 个：88 joints，**skeleton = null** | 2 个：114 joints 与 3 joints，**均 skeleton = null** | 2 个：40 joints 与 15 joints，skeleton = 2（已定义） |
| 动画通道数 | 264（88 translation + 88 rotation + 88 scale） | 355（119+119+117） | 117（39+39+39） |
| interpolation | 219 LINEAR + 45 STEP | 280 LINEAR + 75 STEP | 117 个默认值（未写 interpolation） |
| 顶点属性 | `JOINTS_0 NORMAL POSITION TEXCOORD_0 WEIGHTS_0`（无 TANGENT） | 含 `JOINTS_0 NORMAL POSITION TEXCOORD_0 WEIGHTS_0`，一个 prim 额外有 `COLOR_0 COLOR_1`（预处理会剥离） | 有 `TANGENT`，无关节色 |
| 材质/纹理 | 3 mats / 6 textures；每个材质 baseColor + normalTexture（RGB 1024），无 TANGENT | 4 mats / 4 textures；baseColor（RGBA 1024），无 normal | 2 mats / 2 textures；仅 baseColor（1024/512），无 normal |
| 材质扩展 / 双面 | 无 / doubleSided=true | `KHR_materials_specular`（全部 4 个材质） / 未 doubleSided | 无 / 未 doubleSided |
| morph target | 未发现 | 未发现 | 未发现 |

对 86 个已安装蒙皮角色/模型的离线检查结果：

1. 51 个至少有一个 skin 未声明 `skeleton`；但“幸运儿/厂长”等也有多个 skin，说明多 skin 本身不是充分条件。
2. 斗牛士 88、喧嚣 114、默剧艺人 89、盲女 87、女王蜂多 skin（11/82/32/12/99/101）、牙医 301 等均 >64 关节；**“任一 skin >64 关节”是斗牛士/喧嚣 相对幸运儿（40/15）唯一已确认的 GPU 执行结构差异**（见 3.3/4.3）。
3. 对已安装模型逐文件校验：所有蒙皮 primitive 的 `JOINTS_0` 均落在所属 skin 的 joint 数量范围内；权重和归一（含零权重回退 Joint0）；`inverseBindMatrices` 数量与 joints 匹配且所有值有限；索引全部在 [0, 顶点数) 内；未发现 >4 权重影响；未发现带 morph target 的蒙皮模型。
4. 材质/纹理差异较大但不形成共同特征：厂长（7 mats、KHR_materials_specular）在前台窗口可正常加载；盲女（无 normal、只有 specular+ior）和默剧艺人（有 normal、无 TANGENT、无扩展）大量存在。顶点色已在导入前被插件剥离；`KHR_materials_specular` 不是斗牛士的特征，因此两者都不像直接触发因素。

## 3. 代码调用链（源码级，含行号）

### 3.1 编辑器角色切换

`Built-inPlugins/neo-bpsys-wpf.Helix3D/Views/Helix3DEditorWindow.xaml.cs`

- `ChangePreviewCharacterAsync(previewKey, characterId)`（约 396–430 行）：下载资产 → 写 `_package.Scene.PreviewCharacters[previewKey]` → 更新 `_editorPreview`、`_previewBase` → `CommitAsync(...)`；提交路径最终调用 `ReloadAsync()`（约 2457–2463 行）。
- `ReloadAsync()`：`Scene.LoadSceneAsync(...)` 后对 5 个 `_editorPreview`（sur:0..3、hunter）逐个 `SetRuntimeCharacterAsync(...)`。默认预览角色 `PrepareDefaultCharacterPreviewAsync`（约 340–470 行）：sur 1/2 = 幸运儿，sur:3 = 厂长，hunter = 厂长。
- `IsHunterCamp` 已修复为识别 `Hun`/`hunter`/含“监管”的营地值；活动包 `PreviewCharacters` 只保存 `sur:1`、`sur:2`，当前均为幸运儿。

### 3.2 场景渲染器生命周期

`Built-inPlugins/neo-bpsys-wpf.Helix3D/Controls/SceneRenderer.cs`

- `Initialize`：创建 Nex 引擎/WPF 交换链；`InstallSharedPbrPoolAnchor`（约 251–271 行）在引擎初始化时创建 64 个 PBR 材质并只保留最大 index（63）作为锚点，避免 Nex 1.3 事件池越界；该锚点在 Nex 1.4 是否仍必要未验证。
- `LoadSceneAsync`（约 282–343 行）：首载创建 scene root、`ClearScene()`、逐个模型 `ModelFilePreprocessor.Prepare` → `ImportPreparedAsync` → `WhenTexturesReadyAsync().WaitAsync(TextureUploadTimeout)` → `CreateModelSlot`。首载完成后 `LoadSceneAsync` 直接转到 `ApplySceneUpdatesAsync`（约 345 行起），不再重建场景。
- `ApplySceneUpdatesAsync`：移除不在 `scene.Models` 且非 `editor-preview:` 的旧模型；对 AssetId 相同的普通模型原地更新外观/变换/可见性；`SyncLights`、`SetAction`、排序节点、刷新世界变换与阴影层。**预览角色 key 不在 `scene.Models`，故不会在此循环里被重建**。
- `CreateModelSlot`（493–525 行）：创建 wrapper/fit/root，追加 `result` 到 `_imports`，`FitCharacter`、`CaptureMaterialDefaults`、`ApplyAppearance`、`ApplyTransform`；若传入动画源路径则 `slot.NexClip = SelectIdleAnimation(result.Animations)`（否则回退 `GltfAnimationClip.Load`）；`_models[key] = slot`；`CreateShadowLayers(slot)`。
- `CreateShadowLayers`（527–572+ 行）：按阴影质量生成 1/5/9 个椭圆面片层；每层新建 `MeshBuilder.ToMesh().ToGeometry()` 和 `PBRPropertyManager.Create(PBRShadingMode.PBR)`，放在 `slot.ShadowLayers`。这些 Geometry/PBR 材质没有放进 `ImportResult` 的资源清单，也**没有显式 Dispose 路径**（`Node.Dispose` 不会释放 `Geometry`/`MaterialProperties`，见 4.3-B）。
- `SetRuntimeCharacterAsync`（约 1146–1210 行）：同 key 且 AssetId/角色类型/Transform/混合不变则直接复用；同 AssetId 仅变更变换时原地更新；否则 `RemoveRuntimeModel(key)` → 后台 `ModelFilePreprocessor.Prepare` → `ImportPreparedAsync` → `WhenTexturesReadyAsync` → `CreateModelSlot`。**该方法本身没有独立串行锁**，历史提交中 `CommitAsync` 的 `_ = CommitAsync("已更新")` 多处 fire-and-forget，而 `ReloadAsync`/`ChangePreviewCharacterAsync` 可能并发进入。`_ = CommitAsync("已更新")` 与在 `CommitAsync` 内的 `await ReloadAsync()` 形成可重入/并发链。
- `RemoveRuntimeModel`（约 1277–1293 行）：从 root 移除 wrapper 和阴影层节点、清理 `_materialDefaults`、从 `_imports` 移除、放入 `_retiredImports`（tuple: Import、Layers、Frames=3），注释明确写“在旧节点同帧销毁 GPU buffer 会与仍在执行的命令缓冲竞争并挂起部分 Vulkan 驱动”，所以延迟 3 帧并 `WaitForIdle` 后释放。
- `ProcessRetiredImports`（1295–1314 行）：每帧在 `Tick` 开头处理；Frames 递减到 1 时，先 `_engine?.WaitForIdle()`，再遍历 `entry.Layers` 调用 `layer.Dispose()`，最后 `entry.Import.Dispose()`。注意：`layer.Dispose()` 只是 Node 释放，不会释放层创建的 Geometry/PBR 材质；而且 `WaitForIdle()` 在 UI 线程的 Tick 中执行——当 GPU 已挂起时这里会成为卡死等待点（与旧堆栈位于 `Engine.WaitForIdle` 一致）。
- `ReleaseSceneNodes`（约 2337–2373 行）：清理 `_action/_shot/_models/_lights`，移除并 Dispose 根节点，然后**逐个 `_imports` 直接 `Dispose`（没有先 WaitForIdle）**，最后对 `_retiredImports` 才 WaitForIdle 后释放；`ClearScene` 只在首次 Load 或关闭时使用。
- `Dispose`（约 2393–2409 行）：为保护宿主，刻意不调用 `_engine?.Dispose()`/原生 teardown（注释：Nex 1.3 在视口分离后 `Engine.Teardown`/`ImportResult.Dispose` 可能死锁或崩溃），把原生资源留给进程退出；因此多次窗口开合不会释放整个引擎。
- `ImportPreparedAsync`（约 1329–1360 行）：`Task.Run(() => importer.PrepareImportAsync(path, world, ImporterConfig.Default, ct))`，`ConfigureAwait(true)` 回到 Dispatcher 后 `prepared.Complete(world)`；仅最终世界提交在 UI 线程执行；失败时 Dispose `prepared`/`result`（异常路径细节需确保不会重复 Dispose）。
- `ApplyIdleClips`（约 1904–1941 行）：当有动作正在播放（`_action is not null && Trigger != Idle`）时跳过待机；对可见且 `NexClip.Duration > 0` 的槽位计算 `nexTime=(now-IdleStarted)%Duration` 并 `nexClip.Apply(nexTime)`；否则退回旧的 `GltfAnimationClip` 逐节点变换。`CreateModelSlot` 只在传入 `animationSourcePath` 时设置 `NexClip`。

### 3.3 Nex 1.4.0 蒙皮/骨骼/动画实现核对

Nex 源码目录（`%TEMP%\nex-repo\Source\HelixToolkit-Nex`，v1.4.0）：

- **骨架构建**：`HelixToolkit.Nex.glTF\Internal\SceneBuilder.cs:1646 CreatePendingSkin` → `1682 GetOrCreateSkeleton` → `1694 CreateSkeleton` → `1770 RecordSkinBinding`。`CreateSkeleton` 只读取 `skin.Joints` 与 `skin.InverseBindMatrices`，**不读取 `skin.Skeleton`**；缺逆绑定矩阵则填 Identity；缺关节节点则用 `Entity.Null` 并警告。因此“skeleton=null 导致 Nex 异常”不成立。
- **蒙皮数据**：`HelixToolkit.Nex.Geometry\Geometry.cs` 的 `JointInfluences`、`ElementBuffer<GpuJointInfluence>` 仅在 `SkinningData.cs:353` 中同时满足 `geometry.IsSkinned && VertexBuffer.Valid && JointInfluenceBuffer.Valid && JointInfluences.Count == Vertices.Count` 才会被使用；`MeshConverter.cs:1496–1543` 只对同时具有 JOINTS_0 与 WEIGHTS_0 的 primitive 转换蒙皮，数量不匹配会清空影响并警告；`AccessorReader.cs:474–563` 对 JOINTS/WEIGHTS 逐元素读取并归一化，零权重回退 Joint0；不支持 Draco 蒙皮。
- **骨架着色器**：`HelixToolkit.Nex.Rendering\Compute\SkinPalette.glsl`（local_size 64）逐元素 `if (idx >= jointCount) return; palette[idx] = joint * inverseBind;`；`SkinVertices.glsl` 对 `<vertexCount>` 和 `joint < jointCount` 均有边界判断，取不到 palette 时回退 identity，权重线性混合写回；`hasProps` 要求 src/dst props 地址有效，`morphed=false` 时不进入 morph 分支（所有相关模型均无 morph target）。
- **Compute 调度与同步**：`HelixToolkit.Nex.Rendering\GpuSkinning.cs` 中 `WorkGroupSize=64`，`GetGroupSize(n)=(n+63)/64`；`ComputeNodes\SkinningNode.cs` 中 Palette pass（130–131 行）按 `GpuSkinning.GetGroupSize(jointCount)` 调度，Vertices pass（166–167 行）按 `GetGroupSize(vertexCount)` 调度；barrier 序列为 Palette 前 `ReadToComputeWrite`、Palette 后 `ComputeWriteToShaderRW`、output 前 `ReadToComputeWrite`、最后 `ComputeWriteToShaderRW`（112–173 行）。**当 jointCount ≤ 64 时 Palette pass 只有 1 个 workgroup；>64（斗牛士 88、喧嚣 114）时变为 ≥2 个 workgroup**；vertex pass 对幸运儿（2249 顶点）本来就有多 workgroup。Palette 使用设备端 `ElementBuffer<Matrix4x4>`（hostVisible=false）；joint 矩阵使用 `RingElementBuffer<Matrix4x4>(MaxFrameInFlight=2, hostVisible=true)`。
- **关节矩阵更新**：`HelixToolkit.Nex.Rendering\Skinning.cs` 中 `UpdateJointMatrices`（169–202 行）对每个 joint：有效且有 `WorldTransform` 时 `_jointMatrices[joint] = worldTransforms[joint].Value * worldMesh * inverseBindMatrices[joint]`（逆绑定在前/后见代码），不可用时按 `Invert(invBind)` 回退；随后 `_jointMatrixBuffer.Advance(); Upload(_jointMatrices)`；`EnsureBuffers` 中 JointMatrix ring 的 ringSize 取 `GraphicsSettings.MaxFrameInFlight`（=2）。`Skeleton.cs` 用设备端 `ElementBuffer<Matrix4x4>` 保存 inverseBind。CPU 侧 `GetPalette/SkinPosition` 使用 `inverseBind * joint`（与 GPU 的乘法顺序不同但行/列约定下等价，只用于射线/拾取）。
- **环形缓冲**：`RingElementBuffer.cs`：`Advance()` 只递增当前槽；`Upload` 写当前槽；`Current/Buffer/GpuAddress` 指向当前槽；`EnsureCapacity/WriteDynamic` 直接转当前槽；`Reset` 重置全部槽；`ElementBuffer.ResizeBuffer` 会**立即 Dispose 旧 buffer** 再创建新 buffer。
- **每帧更新顺序**：`HelixToolkit.Nex.Rendering\WorldDataProvider.cs:98–125`：`ResourceManager.Update()` → `_sceneState.Update()` → `_skinningData.Update()` → 其余 data → draw streams。`SkinningData.Update()` 遍历蒙皮实体，跳过未启用/几何未就绪/`HasPendingBufferUpdate`；`IsGeometrySkinReady` 校验要求同 3.3 第 2 点；`UpdateSkinning` 只有在 `_transformVersion` 变化时重新上传关节矩阵；`_transformVersion` 由世界变换变更事件递增。`SkinningDispatch.VertexCount` 在 Skinning 有效时取 `Skinning.VertexCount`，否则取 Morphing。`VisitOnce` 保证同一 Skinning 只处理首个实体。
- **动画**：`ImporterConfig.Default` 默认导入动画；`AnimationClip.Apply` 遍历 channels，对每个有效 target 写入 translation/rotation/scale 并通知变换版本变化；无托管异常的卡死发生在 GPU 故障之后，不是动画 C# 代码抛异常。斗牛士/喧嚣与幸运儿在动画通道数量、STEP/LINEAR 比例及通道目标节点数上不同，但正常模型（厂长 145 通道、盲女/默剧艺人 267 通道）也解释不了“为何只有这两类触发”。
- **PBR 材质属性池（插件多窗口相关）**：`PBRMaterialPropertyManager.cs:56–116`：`UploadDynamic(buffer, indices)` 逐个校验 `index <= _pool.LastObjectIndex`，否则抛 `ArgumentOutOfRangeException`（无 catch）；`PBRPropertyData.cs` 使用 `static EventBus` 向所有监听引擎广播 `MaterialPropsUpdatedEvent`，任何引擎都会收到其他引擎发出的 index 更新。`Pool.cs` 中 `Destroy` 会把 `LastObjectIndex` 向下回收到仍存活的最高索引。因此当**编辑器窗口与前台 3D 窗口同时存在**、其中一个引擎的材质 index 超过另一个引擎的 `LastObjectIndex` 时，另一引擎的属性更新会抛异常或被中断；单引擎下则表现为材质池持续增长。
- **上游状态**：`v1.4.0` 标签为 `3876748`（merge #174）；浅克隆下无法用 ancestry 证明其包含 `origin/release-1.4` 的 `4c208de`，但标签日期（2026-12-20）晚于该分支最新提交（2026-12-19），很可能包含其中 `733f461/fe9b260/7754aab/40a3120/88c2faa/c30bd2b` 等 1.4 周期提交。也就是说，**1.4.0 不是这些提交之后的修复版**，问题需在插件侧规避或反馈上游。

### 3.4 数据/执行层校验汇总

- 模型文件层面：索引范围、JOINTS 范围、权重归一、逆绑定数量/有限性、morph 缺失、无 Draco，均已通过离线校验。
- GPU 着色器层面：joints/顶点访问均有 guard，无直接越界即可证实的路径；`ElementBuffer` 设备/主机内存创建、上传、释放顺序符合 Vulkan 基本要求，JointMatrix ring 有 2 帧槽位。
- 插件运行层面：存在 4 个可验证的工程性缺陷：① 阴影层 PBR 材质/几何从未显式释放；② 插件没有串行化 `ReloadAsync`/`SetRuntimeCharacterAsync`/`CommitAsync`；③ `InstallSharedPbrPoolAnchor` 在 Nex 1.4 仍保留且跨引擎静态 EventBus 可越界；④ `ReleaseSceneNodes`（首载/关闭路径）未 WaitForIdle 就 Dispose `_imports`（虽然当前单次切换预览走 retired 队列，但多窗口/重载/退出仍可走到该路径）。

## 4. 根因分析

### 4.1 已证实的故障链（证据充分）

1. 选择“斗牛士”后，活动包写入 `PreviewCharacters["editor-preview:sur:2"] = 斗牛士.png`（06:28:14）。
2. 场景重载/角色创建进入 Nex 渲染路径（导入原生 glTF 动画，`SelectIdleAnimation` 选中动画，`ApplyIdleClips` 每帧调用 `nexClip.Apply`；GPU 蒙皮绘制由 `SkinningNode` 驱动）。
3. 06:28:15 NVIDIA 驱动记录 GPU SM `MMU Fault` / `Multiple Warp Errors`（GPUID 100）；此前“喧嚣”两次事故记录完全同类错误。
4. 该进程 GPU graphics 引擎占用 99.8%，`Responding = False`，所有高 CPU 线程停在等待状态，进程无法处理窗口消息。
5. 应用无托管异常日志；强制结束进程曾导致 Kernel-Power 41 和整机卡死；事故结束后用户再次启动/重启时出现整机卡死和风扇异常，说明 NVIDIA 驱动/固件在异常恢复中处于不稳定状态。

### 4.2 旧版报告中需要撤回的判断

| 旧判断 | 更新结论 |
| --- | --- |
| `skin.skeleton == null` 是 Nex 蒙皮/动画根因（中高置信） | **撤回**。Nex `CreateSkeleton` 不读取该字段，`skeleton=null` 只是 86 个模型中的常见特征（51 个模型有），不是充分条件。 |
| 顶点色（COLOR_0/1）与 KHR_materials_specular 是嫌疑 | **压低**。斗牛士无顶点色、无 KHR 扩展也触发；顶点色在导入前被剥离；KHR specular 在厂长等正常模型存在。 |
| 蒙皮索引/权重/逆绑定数据越界 | **未发现**。所有相关模型离线校验均合法，Nex 读取路径与着色器有边界检查。 |
| 任何加载斗牛士/喧嚣的路径都必崩 | **证据不支持**。日志显示 03:46:54 前台窗口曾加载斗牛士并存活到 03:46:58 切回；故障更依赖场景/窗口/资源/驱动状态。 |
| 应用层单纯死锁 | 排除为主因：先有 GPU MMU Fault，随后 UI 线程等待 GPU；但 `WaitForIdle` 与未串行化的重载/释放会把 GPU 故障放大成无限 UI 卡死。 |

### 4.3 当前最值得验证的根因候选（按优先级，均非已证实）

**A. 高关节数蒙皮 → Palette 计算 pass 跨多个 workgroup（高优先/SM MMU Fault 最贴合）**

- 事实：斗牛士 88、喧嚣 114，大于 64；幸运儿 40/15 小于 64。`SkinningNode` 中 Palette 的 `DispatchThreadGroups(GetGroupSize(jointCount))` 是唯一因 >64 而改变执行形态（1 → 2+ workgroup）的蒙皮步骤；vertex pass 对所有模型本来就多 workgroup。
- 为什么像 GPU MMU Fault：compute 着色器 `if (idx >= jointCount) return;` 在逻辑上足以保护越界索引，但若多 workgroup 路径存在驱动 bug、描述符/BDA 地址或 push constant 在 workgroup 间/多 pass 间的同步缺口，就可能表现为 SM Warp Exception + MMU Fault；`nvlddmkm` 报错精确指向 SM 级别。
- 反证/不确定：Palette 各 workgroup 独立写自己的索引，无需跨 workgroup 通信，源码 barrier 顺序看起来正确；仓库与本地驱动无法静态证明是驱动 bug。**若在离线测试机上用同样 glTF 只切换 “>64 joints” 这一变量（例如将 skin 截断为 64 个 joint 或去掉蒙皮）即可判定**，但严禁在当前机器直接测试斗牛士/喧嚣。

**B. GPU 资源释放/并发与 PBR 材质池生命周期（高优先/可解释“为什么有时卡死”）**

- 已证实缺陷：
  - `SetRuntimeCharacterAsync`/`ReloadAsync`/`CommitAsync` 没有统一串行化；`_ = CommitAsync("已更新")` 可并发；`_models`、`_imports`、`_retiredImports` 在并发异步续体中没有锁保护。
  - 阴影层每层新建 PBR 材质与 Geometry；`RemoveRuntimeModel` 只将 `MaterialProperties` 放入 Node 层随后 `layer.Dispose()`，但 `Node.Dispose` 不会释放 `Geometry` 和 PBR 材质，PBR 池 index 持续递增；同时旧材质还会触发静态 `PBRPropertyData.EventBus` 事件。
  - `InstallSharedPbrPoolAnchor` 只保留 index 63，无法阻止材料池超过 63；两个窗口同时存在时跨引擎 index 越界可抛 `ArgumentOutOfRangeException`，异常在渲染/UI 路径上可能中断帧循环或导致驱动状态异常。
  - `WaitForIdle` 在 UI 线程 Tick 中等待 GPU；GPU 一旦挂起，UI 也随之冻结（与 `Engine.WaitForIdle` 堆栈吻合）。
  - `ReleaseSceneNodes` / 退出路径对 `_imports` 没有 WaitForIdle 就 Dispose；若此时 GPU 命令仍引用资源，可能触发 use-after-free（ValVe 系 Vulkan 驱动常表现为 device lost/MMU fault）。
- 这条能解释“斗牛士在前台窗口曾成功但编辑器崩溃”：资源数量、阴影层数量、窗口数量、切换时机不同，竞争窗口不同；但不能单独解释为什么只有斗牛士/喧嚣（普通切换也可能积累同样问题）。

**C. 原生动画/材质/纹理的次要差异（中-低）**

- 斗牛士/喧嚣动画通道多（264/355）且 STEP 占比高（45/75），但幸运儿 117 通道、厂长 145、盲女/默剧艺人 267 都正常；动画 C# 写入节点变换不涉及 GPU 显存，很难产生 MMU Fault，除非与资源释放竞态叠加。
- 斗牛士有 normalTexture 但缺 TANGENT、doubleSided=true；喧嚣有 RGBA 纹理与 KHR_materials_specular；这些特征在其它可正常加载模型中也存在，不优先。
- 顶点色剥离、`GltfPreprocessor` 的 PNG 转换/缓存不是根因（斗牛士无顶点色）。

### 4.4 关于“重启过程中卡死、风扇异常”

- 应用进程已经退出后，Windows 重启阶段仍出现卡死/风扇转速异常，已超出应用进程范围。结合 `Kernel-Power 41` 与 `nvlddmkm` GPU 异常恢复记录，最合理的判断是 **NVIDIA 驱动/固件/硬件在 GPU 挂起后的恢复链路不稳定**（或供电/散热/主板 BIOS 与该驱动组合存在问题），不是 Helix3D 托管代码直接造成的。
- 不能仅凭现有日志断定电源/风扇硬件故障；建议先更新 GPU 驱动（当前 621.40）、主板 BIOS/芯片组与显卡 vBIOS，检查散热与风扇曲线/供电；再次发生前不要在挂起过程中强制结束进程（前面 Kernel-Power 41 即与强制处理一致），记录 `nvidia-smi -q`/系统事件后再安全重启。
- 若更新驱动后仍可复现，请在一台可承受整机挂起的测试机上用 Vulkan Validation Layer + RenderDoc/驱动调试通道隔离；当前主机器禁止再做复现。

## 5. 修复建议（按优先级）

1. **先保证安全启动（已完成）**：活动包 `aca2...` 的 `PreviewCharacters` 中 sur:1/sur:2 已恢复为“幸运儿”，原值备份在 `aca2-package-before-fix.json`。重启后先确认包里不含“斗牛士/喧嚣”，不要点击这两个角色做试探。
2. **立即止血（插件侧，可离线实现，不需触发故障）**：在 `GltfPreprocessor` 或导入前路径，对高危模型**剥离 `JOINTS_0/WEIGHTS_0`（及 skins、morph 目标）并关闭 Nex 原生动画导入**，让 Nex 以静态网格（bind pose）渲染，彻底绕开 GPU 蒙皮 Pass。建议先把所有 `jointCount > 64` 的蒙皮模型纳入“静态回退”规则（覆盖面有依据且可逆），确认安全后再逐步收窄到黑名单；这会让高危角色失去待机动画，但可避免当前机器死机风险。替代方案是仅关闭动画（不剥离蒙皮）——**不能排除** Palette compute 仍触发，故不如静态回退彻底。
3. **修复已证实的插件工程缺陷**：
   - `CreateShadowLayers` 创建的每个 `Geometry` 与 PBR 材质必须记录并在 `ProcessRetiredImports`（WaitForIdle 之后）显式释放；`MeshNode.Dispose` 不会释放它们。
   - 移除或按 Nex 1.4 重新评估 `InstallSharedPbrPoolAnchor`；若必须保留，给每个引擎的材质属性事件增加 index 范围校验/隔离，防止跨引擎越界抛异常。
   - 给 `SetRuntimeCharacterAsync`/`ReloadAsync`/`CommitAsync` 加串行调度（如一个 UI 线程的队列或异步互斥），禁止 `_ = CommitAsync(...)` 的重入；切角色时取消/等待上一次未完的导入和退休清理。
   - `ReleaseSceneNodes`/`Close` 路径在 Dispose `_imports` 前 `WaitForIdle`（并加超时保护/日志）；处理 `ProcessRetiredImports` 中 `WaitForIdle` 的 UI 阻塞，使其在 GPU 故障时不至于让窗口永久无响应。
4. **增加诊断落盘**：在 `ChangePreviewCharacterAsync`、`CreateModelSlot`（记录 asset/key、jointCount、skinCount、是否走静态回退、所选动画）、`SetRuntimeCharacterAsync` 入口/退出、`ProcessRetiredImports`（帧数、WaitForIdle 耗时）写插件日志，便于下次定位（默认关闭 debug tick 日志避免刷屏）。
5. **彻底修复/上游**：把 Nex 1.4.0 Palette 多 workgroup 场景、资源释放顺序与材质事件池问题整理成最小复现反馈 Helix Toolkit（附本报告与离线特征），或在 Nex 侧修复后再恢复原生蒙皮/动画；若上游无修复，保持高关节模型静态回退。
6. **系统层**：更新 NVIDIA 驱动（621.40 → 最新稳定版）、主板 BIOS/芯片组、显卡 vBIOS；检查风扇曲线/供电/散热。避免强制结束进程；正常退出使用应用关闭流程。

## 6. 证据文件清单

证据目录：`C:\Users\wszwb\Documents\Helix3D-deadlock-evidence\`

| 文件 | 内容 |
| --- | --- |
| `process.txt` | 进程 38804 采样（Responding=False、内存、线程数等） |
| `threads.txt` | 线程状态与 WaitReason（前 40 个线程） |
| `nvidia-smi.txt` | 06:33:57 显卡状态 |
| `gpu-counters.txt` | Windows GPU Engine 计数器（`pid_38804` graphics 99.8%） |
| `gpu-events.txt` | 06:28:15 起的关键 GPU 事件摘录 |
| `system-gpu-events-full.txt` | 最近 2 小时 87 条 `nvlddmkm` / Kernel-Power 事件 |
| `app-latest.txt` | 应用日志（最后记录 06:27:33，无托管异常） |
| `run-state.json` | 应用运行状态文件 |
| `aca2-package-before-fix.json` | 修改前活动包（`PreviewCharacters` 含 `sur:2=斗牛士.png`） |
| `aca2-package.json` | 06:33 复制的事故时活动包 |
| `helix3d-render-debug.log` | 渲染器调试日志（tick 最后 02:53:23；03:46:54 前台窗口曾切斗牛士，03:46:58 切回） |
| `asset-compare.txt` | 斗牛士 / 喧嚣 / 幸运儿的 glTF 结构对比 |
| `skin-catalog.txt` | 已安装 86 个蒙皮模型逐个 skin/skeleton 统计（51 个含缺失 skeleton） |

## 7. 后续需要修改的文件（建议，当前未改代码）

- `Built-inPlugins/neo-bpsys-wpf.Helix3D/Controls/SceneRenderer.cs`：高危模型静态回退、阴影层资源释放、移除/改造 PBR 锚点、切换/重载串行化、WaitForIdle 保护与日志
- `Built-inPlugins/neo-bpsys-wpf.Helix3D/Views/Helix3DEditorWindow.xaml.cs`：取消防抖并发提交、切换失败/高风险模型提示与回退
- `Built-inPlugins/neo-bpsys-wpf.Helix3D/Services/GltfPreprocessor.cs`（或导入前处理）：按特征（jointCount>64 / 指定模型）剥离蒙皮与动画，作为可逆止血开关
- `Built-inPlugins/neo-bpsys-wpf.Helix3D/Services/AssetLibraryService.cs`：角色模型导入/切换前校验与风险清单
- `docs/reports/helix3d-model-switch-gpu-deadlock-report.md`：本报告

## 8. 2026-12-24 复核更新：DrawStream 环形缓冲竞态与修复

本节更新并取代前文仅基于早期样本（斗牛士/喧嚣）的根因假设；前文保留为事故采样与调查过程记录。

### 8.1 新增现场

- 06:35:06 事故（进程 32940，切换监管者“时空之影”）：`.387` 角色图下载开始，`.414` `editor preview editor-preview:hunter -> 时空之影.png`，`.417` 资产库就绪，`.419` `scene updated models=6 lights=1`；随后没有 `editor scene updated`，`.444` `nvlddmkm` id=153，`.940-.943` 出现 25 条 id=13（Graphics SM Warp Exception / MMU Fault）。同会话此前 17 次角色预览切换均成功。
- 静态校验时空之影 glTF 全部通过：5 个蒙皮网格、skin [103, 1]、478 个动画通道、全部属性/索引/IBM/动画在缓冲区内且无 NaN/零缩放；其材质全部 `KHR_materials_ior=1` + `KHR_materials_specular`，但该组合仅影响 Reflectance=0，不是已验证根因。数据越界、关节数 >64 等旧假设均被排除为唯一条件。

### 8.2 根因（Nex 1.4.0 侧）

- 已提交之前的修复（Nex skin/资源释放 + Tick 中 `ProcessEvents` 补丁）使斗牛士/佣兵/园丁不再复现；复查 Nex 源码发现 `HelixToolkit.Nex.Engine/Data/DrawStreamBase.cs` 的环形缓冲只在 `Rebuild()` 时 `Advance()`，而 `ApplyIncrementalUpdates()` 直接 `_buffer.WriteElement(newDraw, drawIndex)` 写当前槽，不等待 GPU、不推进槽位。
- `RingElementBuffer<T>` 大小为 `GraphicsSettings.MaxFrameInFlight`（2），设计上要求每在飞帧独占槽位；模型切换/移除触发的 `MeshDrawInfo` 增量更新（尤其蒙皮输出缓冲首次分配或重分配通知）会在重建后的下一帧覆写仍被上一帧 GPU 读取的槽位，撕裂 64 位设备地址（如 `SkinnedVertexBufferAddress`），触发 SM Warp Exception + MMU Fault；主线程随后在 `Engine.WaitForIdle()` 无限等待。`PBRPropertyData` 每次写入前有 `Context.WaitAll(reset:false)`，而 DrawStream 没有，佐证该机制。
- 另核实 `HelixViewport.OnRender → Engine.WaitForIdle → Context.Wait` 是死锁后的无响应直接原因；`Engine.BeginFrame` 已在 `Context.BeginFrame → Data.Update` 之前执行 `ProcessEvents`，因此旧版 Tick 中的 `ProcessEvents` 调用是冗余的。

### 8.3 插件侧缓解（已应用，未提交）

- 仅修改 `Built-inPlugins/neo-bpsys-wpf.Helix3D/Controls/SceneRenderer.cs`：
  - 新增 `_gpuIdleUntilFrame` 与 `RequestGpuIdleWindow()`（设为 `_frameCount + 4`）；在 `CreateModelSlot`、`RemoveModelSlot`、`RetireImport`、`RetireNode` 以及 `ProcessRetiredImports` 每次释放后调用。
  - `Tick` 移除冗余的 `_engine?.ProcessEvents()`，改为在空闲窗口内或存在待退役 Import/Node 时调用 `_engine.WaitForIdle()`，再执行退休清理。确保结构变化后的若干帧内 CPU 不会覆写仍被 GPU 使用的 draw 槽位，并覆盖蒙皮缓冲首帧分配/增量更新窗口。
- 验证：`dotnet build Built-inPlugins/neo-bpsys-wpf.Helix3D/neo-bpsys-wpf.Helix3D.csproj -c Debug --no-restore` 与 `dotnet build neo-bpsys-wpf/neo-bpsys-wpf.csproj -c Debug --no-restore` 均 0 error；部署 DLL 已更新（2026-12-24 08:40:26，`neo-bpsys-wpf\bin\Debug\net10.0-windows10.0.20348\Plugins\top.plfjy.bpsys.Helix3D\`）。
- 未做本机运行时复现（用户明确禁止触发冻结）；需重启宿主后在安全环境验证时空之影及其他模型。插件侧为缓解，彻底修复仍需 Nex 上游让 DrawStream 每帧/每次增量写前处理环槽同步（或对增量写前 `WaitAll`）。
