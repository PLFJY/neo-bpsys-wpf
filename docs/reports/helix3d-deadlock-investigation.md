# Helix3D 编辑器切换角色后 GPU MMU Fault、进程锁死与整机死机排查报告

- 报告日期：2026-12-22（Australia/Sydney）
- 范围：`Built-inPlugins/neo-bpsys-wpf.Helix3D`、Helix Toolkit Nex 1.4.0、neo-bpsys-wpf 宿主中与 3D 窗口/插件相关的部分
- 约束：全程静态审计，未在本机运行插件、加载斗牛士/喧嚣、触发 GPU 或结束进程
- 证据目录：`C:\Users\wszwb\Documents\Helix3D-deadlock-evidence\`
- 相关报告：初步报告 [helix3d-model-switch-gpu-deadlock-report.md](helix3d-model-switch-gpu-deadlock-report.md)
- 行号说明：除标明“修复前”的行号外，本报告的行号对应本次修复后的工作区

## 0. 结论速览

1. 现场直接观测到的故障是 GPU 层的错误：`nvlddmkm` 在 06:28:15.121–.123 记录多个 SM 的 `MMU Fault` 和 `Multiple Warp Errors`，此前 06:28:14.626 已有一条 `id=153`、`GPUID: 100`。预览包写入 `sur:2=斗牛士.png` 的时间是 06:28:14.592，两者相隔 34 毫秒，是时间锚点，不能据此证明因果关系。【事实 + 推断】
2. MMU Fault 的初始触发源没有在静态审计中得到证实。Nex 源码审计已核实 Nex 1.4.0 的蒙皮实现正确：`>64` 关节只改变 palette compute 的 workgroup 数量，dispatch、BDA、push constant、边界检查与 barrier 均无缺口；因此不能归因于模型或关节数。PBR 缺陷与 MMU Fault 之间的因果同样没有证据。【事实】
3. 进程无响应的机制可以用代码解释（推断，高置信）：GPU 发生异常后，Nex 在渲染路径上执行没有超时的等待，例如 `PBRPropertyData.Update` 中的 `WaitAll`、WPF 互操作拷贝路径的 `WaitForIdle`、`vkWaitForFences(..., ulong.MaxValue)`。渲染与 UI 共用线程，UI 线程因此停住。现场 41 个线程全部处于等待、`Responding=False`、CPU 时间停在 45.984 秒，与这一机制一致；没有托管堆栈，无法进一步定位具体停在哪个等待点。【推断】
4. 代码审计确认了插件自身的缺陷，本次已在插件内修复：`SetRuntimeCharacterAsync` 没有进入 `_loadGate`，也没有丢弃陈旧请求；PBR 锚点只预留 64 个槽位，双引擎同时存活材质超过 63 个时，另一引擎的 `PBRPropertyData` 会在部分上传时越界抛异常；失败、超时、灯光切换和首次加载的释放顺序不正确，并有资源泄漏；编辑器多处 fire-and-forget 的 `CommitAsync` 可以并发重载。Nex 侧另有已确认的上游缺陷：PBR 进程级事件总线没有引擎标识、越界异常后状态不清、渲染中途抛异常导致命令缓冲与锁泄漏、等待没有超时与设备丢失处理、WPF 渲染回调缺少异常保护、teardown 死锁等。【事实】
5. 三个问题的回答见第 10 节：GPU 高占用有代码层面的机制，但 99.7–99.8% 的计数器数据没有时间戳，又与 06:33:57 的 `nvidia-smi` 结果（33%，进程表中没有 PID 38804）冲突，不能断言 GPU 曾持续 99.8%；现有证据不能得出“只出现在 NVIDIA 显卡”的结论；结束进程后整机死机无法由静态代码证明，事件日志只能证明发生过 KP41/6008 与一次由 `shutdown.exe` 发起的重启，没有结束进程的动作记录或崩溃转储。【事实 + 推断 + 待验证】
6. 本次修复只改插件内的两个文件。MMU Fault 的根因修复属于 Nex 上游与驱动层，插件侧修复不能替代；PBR 池扩容到 2048 是针对 Nex 缺陷的缓解措施。

## 1. 证据口径

本报告用三种标记区分结论强度：

- 【事实】：源码、文档、事件日志或文件内容直接读到，可在文中给出的位置核对。
- 【推断】：代码路径或时间关系支持，但没有运行期 trace、堆栈或转储。
- 【待验证】：需要运行期、上游源码对照、跨驱动/跨厂商测试或额外日志才能确认。

现场没有托管异常日志、没有崩溃转储，插件默认也不写导入与渲染诊断日志。因此“哪个资源、哪条命令、哪一帧触发了 MMU Fault”无法从现有材料重建。

## 2. 证据基线

### 2.1 时间线

| 时间（本地） | 事件 | 来源 | 层级 |
| --- | --- | --- | --- |
| 06:26:48 | `neo-bpsys-wpf.exe` 启动，PID 38804 | `process.txt`、`app-latest.txt` | 事实 |
| 06:27:33 | 应用日志最后一条（教程播放），此后无托管异常 | `app-latest.txt` | 事实 |
| 06:28:14.592 | 活动包写入，`PreviewCharacters` 为 `sur:1=幸运儿.png`、`sur:2=斗牛士.png`（`UpdatedUtc=2026-12-21T19:28:14.5923275Z`） | `aca2-package-before-fix.json` | 事实 |
| 06:28:14.626 | `nvlddmkm id=153`：`Error occurred on GPUID: 100`（第 26 行） | `system-gpu-events-full.txt` | 事实 |
| 06:28:15.121–.123 | 多个 SM 出现 `MMU Fault` / `Multiple Warp Errors` 与 ESR 数据 | `system-gpu-events-full.txt` | 事实 |
| 06:28:15.133 | `nvlddmkm id=153`：`Error occurred on GPUID: 100` | `system-gpu-events-full.txt` | 事实 |
| 06:33:57 | `nvidia-smi`：GPU-Util 33%，进程表中没有 PID 38804 | `nvidia-smi.txt` | 事实 |
| 06:35:05 | `gpu-counters.txt` 文件修改时间；内容为 99.8 / 99.7，无文件内时间戳 | 文件属性、`gpu-counters.txt` | 事实 |
| 06:39:09 | `User32 1074`：`shutdown.exe` 发起重启 | `System.evtx` | 事实 |
| 06:43:02 | 系统重新启动 | `System.evtx` | 事实 |
| 06:43:14 | `Kernel-Power 41` | `System.evtx` | 事实 |
| 06:43:48 | `EventLog 6008`：上次关机意外，记录时间为 06:33:59 | `System.evtx` | 事实 |

先前的同类故障：04:37:01.560–04:37:02.071、05:41:24.404–05:41:24.905 两组 `nvlddmkm` 事件与 06:28 同型。用户口述这两次对应切换喧嚣，日志本身不含进程名或窗口信息，关联只能算用户陈述。【事实 + 待验证】

渲染调试日志 `helix3d-render-debug.log` 共 1121 行。最后一条 tick 是 02:53:23.416（tick=129841，`models=6 imported=6 lights=2`）；03:46:54.652 记录 `character bp:sur:3 -> 斗牛士.png`，03:46:58.188 记录切回 `调香师.png`。该日志来自前台窗口 `Helix3DFrontWindow.xaml.cs:431`，只在 `SetRuntimeCharacterAsync` 返回 true 后写入，所以“斗牛士在 03:46 于前台窗口成功加载”成立。日志的 tick 仅在 `DebugLogging` 打开且 `_frameCount % 120 == 1` 时抽样写入（`SceneRenderer.cs:1993`），02:53 之后没有 tick 不能证明 06:28 时前台窗口未渲染。

### 2.2 GPU 事件

`system-gpu-events-full.txt` 06:28 段的原文示例：

```
06:28:14.626 nvlddmkm id=153 \Device\Video3 Error occurred on GPUID: 100
06:28:15.121 nvlddmkm id=13  \Device\Video3 Graphics SM Warp Exception on (GPC 1, TPC 1, SM 0): MMU Fault
06:28:15.122 nvlddmkm id=13  \Device\Video3 Graphics SM Global Exception on (GPC 2, TPC 2, SM 0): Multiple Warp Errors
06:28:15.123 nvlddmkm id=13  \Device\Video3 Graphics SM Global Exception on (GPC 4, TPC 5, SM 0): Multiple Warp Errors
```

本次出错位置包括 GPC 0 TPC 3、GPC 1 TPC 1、GPC 1 TPC 4、GPC 2 TPC 2、GPC 3 TPC 0、GPC 3 TPC 4、GPC 4 TPC 1、GPC 4 TPC 5 等 SM。初步报告里的“GPC 3 TPC 5”取自 05:41 段，不是 06:28 的事件。【事实】

全部 87 条相关事件中，`nvlddmkm` 79 条（id 13 共 73 条、id 153 共 6 条），`Kernel-Power` 8 条（521 两条、125 两条、41 四条）。事件日志到 07:43:55 为止，06:28:15.133 之后没有新的 `nvlddmkm` 记录；06:28 也没有 BugCheck、WER、4689、1000、1001 事件。【事实】

### 2.3 进程与计数器

`process.txt` 与 `threads.txt` 的数据：

| 项目 | 数值 |
| --- | --- |
| PID / 启动时间 | 38804 / 06:26:48 |
| Responding | False |
| CPU 时间 | 45.984 s |
| 工作集 / 私有内存 | 752.06 MB / 995.24 MB |
| 句柄 | 1506 |
| 线程 | 41 个，全部为 Wait；CPU 最高的四个线程为 20.0156、8.9531、2.5313、1.5781 s |

`gpu-counters.txt` 第 1 行 `pid_38804` 的 graphics 引擎为 99.8，第 7 行为 99.7，其余引擎为 0.0。文件内没有时间戳，06:33 与 06:35 两次采样的对应关系来自初步报告的推断，文件修改时间是 06:35:05。【事实 + 推断】

`nvidia-smi.txt` 的头行时间为 06:33:57：NVIDIA-SMI/KMD 621.40、CUDA UMD 13.5、RTX 4080、57.44 °C、43.47 W、显存 2294/12282 MiB、GPU-Util 33%，进程表中没有 PID 38804。它与 99.7/99.8% 的计数器同时出现，报告需要保留这处矛盾，不能只引用 99.8%。【事实】

### 2.4 模型与包状态

| 角色（catalog 条目） | 结构 |
| --- | --- |
| 斗牛士.png（Sur） | 3 个材质，doubleSided=true，baseColor + normal，6 张 1024² RGB；1 个 skin，88 个关节，无 skeleton |
| 喧嚣.png（Hun） | 4 张 1024² RGBA，无 normal，4 个材质含 KHR_materials_specular；2 个 skin（114 与 3 个关节），无 skeleton；1 个 prim 含 COLOR_0/1 |
| 幸运儿.png（Sur） | 2 个 skin，skeleton=2（40 与 15 个关节）；1024² + 512² RGB；含 TANGENT |

`skin-catalog.txt` 共 86 条，51 个模型至少有一个 skin 缺 skeleton，35 个模型的 skin 全部有 skeleton。按 catalog 统计，关节数大于 64 的模型有 23 个，包括斗牛士（88）、喧嚣（114）、女王蜂（101）、牙医（301）、台球手（143）、愚人金（115）、跛脚羊（170）。所以“超过 64 关节”不是斗牛士与喧嚣独有的结构特征。【事实】

事故包 `aca2-package-before-fix.json` 与事故时复制的 `aca2-package.json` SHA256 相同。修复后的 `after-fix.json` 与当前活动包 SHA256 同为 `1EF1922F...`，`sur:2=幸运儿.png`，活动包修改时间为 06:34:19。斗牛士归 Sur、喧嚣归 Hun 由 catalog 的 camp 字段决定；把 `sur:2` 改成 `斗牛士.png` 是编辑器的保存动作，不是模型与槽位错配。【事实】

### 2.5 与进程终止、系统死机有关的证据缺口

事件日志能读到的是：06:39:09 由 `shutdown.exe` 发起重启，06:43:02 开机，06:43:14 出现 KP41，06:43:48 的 6008 记录上一次意外关机时间为 06:33:59。日志里没有“结束进程”的动作记录，没有崩溃转储，也没有死机瞬间的驱动日志。6008 记录的 06:33:59 又早于证据文件与修复后活动包的修改时间（06:34:19、06:34:37、06:34:46、06:35:05），原因尚未解释，可能来自最后心跳时间。【事实 + 待验证】

## 3. 代码架构与文档核对

### 3.1 解决方案与项目结构

解决方案为 `neo-bpsys-wpf.slnx`。宿主工程 `neo-bpsys-wpf/neo-bpsys-wpf.csproj` 使用 WPF、Generic Host 与 DI。v3 起插件 SDK 不再发布 NuGet 包，插件通过 `ProjectReference` 和显式导入 `PluginSdk.targets` 编译。Helix3D 工程位于 `Built-inPlugins/neo-bpsys-wpf.Helix3D/`，目标框架 `net10.0-windows`、x64，依赖 `HelixToolkit.Nex.Wpf 1.4.0`、`HelixToolkit.Nex.glTF 1.4.0`、`AssimpNetter 6.0.6`、`SixLabors.ImageSharp 3.2.1`、`PixiEditor.ColorPicker 3.4.2.3`。主要文件：

- 插件入口与清单：`Plugin.cs`、`manifest.yml`
- 数据模型与目录：`Models.cs`、`Assets/characters_catalog.json`
- 服务：`Services/{GltfPreprocessor,ModelFilePreprocessor,AssetLibraryService,PackageService,VulkanStartupGuard,Helix3DSettingsService}.cs`
- 渲染：`Controls/{SceneRenderer.cs,HelixSceneView.xaml.cs,HelixRendererEffect.cs}`
- 窗口：`Views/{Helix3DPage,Helix3DEditorWindow,Helix3DFrontWindow,Helix3DEditorLauncherWindow}.xaml.cs`

`manifest.yml` 声明 `id: top.plfjy.bpsys.Helix3D`、`entranceAssembly: neo-bpsys-wpf.Helix3D.dll`、`apiVersion: 3.0.0.0`、`version: 1.0.0.0`。运行时角色目录来自宿主复制的 `neo-bpsys-wpf/Resources/Scene3D/characters_catalog.json`，共 87 条。【事实】

### 3.2 插件入口与生命周期

`Plugin.cs:15` 的 `Initialize(HostBuilderContext, IServiceCollection)` 先调用 `VulkanStartupGuard.TryRunProbe()`，再注册设置、资产库与包服务，随后用 `AddBackendPage<Helix3DPage, Helix3DPageViewModel>()` 注册后台页，用 `AddFrontedWindow<Helix3DFrontWindow, ...>()` 与 `AddFrontedWindow<Helix3DEditorLauncherWindow, ...>()` 注册前台窗口入口。

宿主在 `neo-bpsys-wpf/App.Services.xaml.cs:336` 调用 `PluginService.InitializePlugins(context, services)`，时点在 Host Build 之前。`neo-bpsys-wpf/Services/PluginService.cs:27` 起依次处理覆盖安装、枚举并校验清单、检查 apiVersion、加载程序集、创建插件实例，再在插件作用域内调用 `Initialize`。插件是全信任代码，没有沙箱与热加载，安装或更新后需要重启。插件配置位于 `%APPDATA%\neo-bpsys-wpf\PluginConfigs\{pluginId}`，与安装目录分离。【事实】

编辑器窗口不走宿主的前台窗口服务。`Views/Helix3DPage.xaml.cs:772-786` 的 `OnOpenEditor` 直接创建并 `Show()` 一个 `Helix3DEditorWindow`，窗体的创建与关闭由它自己管理。前台窗口由宿主 `FrontedWindowService` 创建。两个窗口都可见时会各自持有一个 `SceneRenderer`，也就各有一个 Nex `Engine`、`WorldDataProvider` 与独立的 PBR 材质池。【事实】

### 3.3 UI 线程、渲染线程与调度

`SceneRenderer.Initialize`（当前 `Controls/SceneRenderer.cs:189`）通过 `new D3D11DeviceManager()` 获取 AdapterLuid，用 `VulkanBuilder.CreateHeadless` 创建上下文，配置为 `EnableValidation=false`、`EnableExternalMemoryWin32=true`、`RequiredDeviceLuid` 指向 D3D 设备；随后构建 `Engine`，启用 WPF interop 目标、ACES 色调映射和可选的 SMAA/FXAA/Bloom/SSAO，再创建 world、根节点、相机与 `RenderClient`（构造见 `SceneRenderer.cs:246`）。

`RenderClient.Update` 调用 `owner.Tick(deltaTime)`，这个回调由 Nex 的 WPF interop 渲染循环在 WPF 控件所在的 Dispatcher（UI 线程）上驱动。`Tick` 里调用 `ProcessRetiredImports()` 与 `ApplyIdleClips()`（`SceneRenderer.cs:1989-1992`）。也就是说，插件的 GPU 场景操作、每帧 CPU 侧等待与 WPF 消息处理共享同一个 UI 线程。【事实】

模型导入分两段：解析与网格、纹理准备在 `Task.Run` 中完成；`Complete(world)` 通过 `ConfigureAwait(true)` 回到 UI 线程执行，`SceneRenderer` 的注释说明这是为了满足“拥有 UI/渲染线程”的约束。纹理就绪由 `result.WhenTexturesReadyAsync().WaitAsync(TextureUploadTimeout)` 等待，超时值为 45 秒。【事实】

`LoadSceneAsync` 用 `_loadGate`（`SemaphoreSlim(1,1)`）串行。修复前 `SetRuntimeCharacterAsync` 不取这把锁，这一点在本次修复中改变。`LoadSceneAsync` 首次加载拥有引擎生命周期，之后的场景变更走 `ApplySceneUpdatesAsync` 增量更新，不再整体释放场景；注释说明了原因：Nex 1.3 缓存贴图句柄与 mipmap 任务，同一引擎释放节点再导入同一文件可能永久等待 mipmap。`RemoveRuntimeModel` 将旧模型放入 `_retiredImports`，经过 3 帧并在 `ProcessRetiredImports` 中先 `WaitForIdle()` 再释放。这些规避措施在本次修复中保留。【事实】

### 3.4 场景加载与角色映射

编辑器 `ReloadAsync`（`Views/Helix3DEditorWindow.xaml.cs:316`）先调用 `ApplyCharacterTransformToPreviews()`，再 `await Scene.LoadSceneAsync(_package.Scene, _assets)`，随后遍历 `_editorPreview`，逐个 `await Scene.Renderer.SetRuntimeCharacterAsync(key, preview.AssetId, preview.Transform, true)`。`LoadSceneAsync` 在未加载过场景时做全量加载：清场景、按可见模型 `ResolveModel`、准备并导入、等待纹理、`CreateModelSlot`、同步灯光、设置镜头与 Idle 动作、更新阴影。已加载时进入 `ApplySceneUpdatesAsync`，它移除不在目标列表且不带 `editor-preview:` 前缀的槽位，对同一资产复用节点，否则删除后重新导入，再同步灯光、镜头与阴影。【事实】

预览槽固定为 `editor-preview:sur:0..3`（x = 4.15 - i × 1.05）与 `editor-preview:hunter`（x = -0.55）。默认角色为幸运儿.png 与厂长.png。`PreviewCharacters[key]` 存在、catalog 命中且 `IsHunterCamp(entry.Camp)` 与槽位匹配时才使用所选角色，否则回落到默认值。`IsHunterCamp` 接受中文“监管”以及 `hun`/`hunter`。切换角色时 `ChangePreviewCharacterAsync`（`Helix3DEditorWindow.xaml.cs:401-435`）校验 camp、确认槽位存在、下载资产、写入 `_package.Scene.PreviewCharacters[previewKey]`、更新预览并 `await CommitAsync`。`CommitAsync`（当前 `:2462-2478`）的顺序是保存包、重载场景、刷新状态。【事实】

前台窗口 `SyncCharactersCoreAsync` 使用 `bp:sur:0..3` 与 `bp:hunter`，传入 `overrideKey` 以复用编辑器的每槽位偏移。角色为空、目录缺项或未安装时移除对应模型并按需自动下载。`RequestSync` 用 `_syncVersion` 合并请求，用 `_syncGate` 串行自己的同步流程（`Views/Helix3DFrontWindow.xaml.cs:313-458`）。【事实】

### 3.5 GPU 资源创建与释放

创建路径：`SceneRenderer.Initialize` 建立 Vulkan 上下文、Engine、World 与根节点；`InstallSharedPbrPoolAnchor`（当前 `SceneRenderer.cs:265-286`）一次性创建 PBR 材质对象，只保留 `Index` 最大的那个作为 `_pbrEventAnchor`，其余立即释放，目的是防止另一引擎通过进程级事件总线发出的 index 超过本引擎材质池的上限。每个模型经 `CreateModelSlot`（当前 `:528`）把 wrapper、fit、根节点加入场景，记录 `ImportResult`、材质默认值与槽位；`CreateShadowLayers`（当前 `:564-630`）为每个模型按阴影质量创建 1、5 或 9 层椭圆投影，每层都新建 `Geometry` 和 PBR 材质，挂到根节点并记录在 `slot.ShadowLayers`。

释放路径：`RemoveRuntimeModel`（当前 `:1363` 起）从 `_models` 与场景树摘除节点和阴影层，把 `ImportResult` 连同阴影层放入 `_retiredImports`，3 帧后在 `ProcessRetiredImports`（`:1428`）中 `WaitForIdle()` 再释放。`ReleaseSceneNodes`（`:2489-2528`）只由 `ClearScene`（`:2531`）调用，也就是首次加载或显式清空时。`Dispose`（`:2549`）故意跳过 Nex 原生 teardown，原因是 Nex 1.3 起在 viewport 分离后调用 `Engine.Teardown`/`ImportResult.Dispose` 曾观测到死锁或崩溃；原生资源留给进程回收。这一规避保留不变，不应把它当成缺陷“修掉”。【事实】

### 3.6 异常处理与日志

插件通过 `SceneRenderer.Dbg`（`SceneRenderer.cs:169`）输出诊断日志，加载与导入路径区分 `IOException`/`InvalidDataException`/`NotSupportedException` 与一般异常；释放路径多数用空 catch 吞掉原生 Dispose 异常。编辑器各异步入口把异常写入 `StatusText`，`CommitAsync` 捕获后显示“保存失败：”。前台同步失败写入 `Log` 并更新 `RendererStatus`。宿主 `FrontedWindowService.ShowWindowSafelyAsync` 捕获异常后弹错误框，`LoadFrontedContentAfterShowAsync` 记录 warning。`neo-bpsys-wpf/App.xaml.cs:483-490` 的 `OnDispatcherUnhandledException` 只记录诊断，不设置 `e.Handled`，未处理异常若出现在该路径，预期表现是进程崩溃而非无响应。【事实】

应用日志在 06:27:33 之后没有业务记录，也没有异常。插件默认不写导入与渲染诊断日志，因此 06:28 前后的模型导入、材质分配、等待耗时都没有记录。【事实】

### 3.7 文档核对

1. 在线插件文档 `https://docs.bpsys.plfjy.top/dev/plugin/plugin-development` 返回 HTTP 200，页脚对应仓库 `main/src/dev/plugin/plugin-development.md`，内容范围是 v3 契约。与仓库 `docs/plugin/plugin-development.md`、`docs/plugin/plugin-system.md` 一致：v3 不再发布 SDK NuGet 包，使用 `ProjectReference` 与 `PluginSdk.targets`，apiVersion 为 `3.0.0.0`，插件在前台窗口需继承 `FrontedWindowBase` 并标注 `[FrontedWindowInfo]`，窗口 id 形如 `plugin:{PackageId}/{AttributeId}`，缺失插件保留 `ExtensionData` 并在运行时跳过，安装或更新需要重启。页面没有 Helix3D 或 Nex 的专属说明。
2. Helix Toolkit NEX API 文档 `https://helix-toolkit.github.io/helix-toolkit-nex/api/index.html` 返回 HTTP 200。页面是程序集与命名空间索引，列出 `HelixToolkit.Nex`、`Engine`、`Rendering`、`Material`、`Wpf`、`Graphics.Vulkan` 等 21 个程序集，没有版本号、提交标识或源码链接。它只能用来确认 API 分组，无法回答 PBR 事件是否进程级、等待是否可取消、teardown 如何处理等实现问题。
3. 仓库 `docs/scene3d/rendering.md` 描述的是 Web/Three.js 渲染器（`EnvironmentPreset`、`SceneConfigurations/<scene-id>/rendering.json`、PCF 阴影、`EffectComposer` 顺序等），与 Helix3D 的 Nex/Vulkan 渲染不是同一套实现，不能作为本次判断的依据。这属于文档缺口。`docs/architecture/threading-dispatcher-and-async.md` 中“UI 更新回 Dispatcher、持锁不做长等待、async void 必须捕获异常、订阅必须退订”等规则适用于本插件。

这些文档没有覆盖 Nex 1.4.0 的 PBR 进程级事件总线、无限等待、WPF 互操作等待、mipmap 缓存、teardown 死锁和延迟释放设计。平台文档只能证明插件接入方式符合契约，Helix3D 最关键的约束只存在于源码和 `SceneRenderer.cs` 的注释里。本次审计因此以 v1.4.0 源码（tag `v1.4.0`，commit `3876748883007972abdde61651f32e20cafd8ee7`，审计副本 `%TEMP%\nex-repo\Source\HelixToolkit-Nex`）为准，并把源码注释中的规避视为不得回退的行为基线。

## 4. 完整触发链

以下按用户操作到系统症状的顺序列出，能确认的写为事实，由代码路径推出的写为推断。

1. 用户在编辑器中把预览角色选为斗牛士。`ChangePreviewCharacterAsync` 校验 camp 与槽位、下载资产、写入 `PreviewCharacters.sur:2=斗牛士.png`，随后 `CommitAsync` 保存包并调用 `ReloadAsync`。包在 06:28:14.592 落盘。【事实】
2. `ReloadAsync` 调用 `LoadSceneAsync`。编辑器已经做过首次加载，因此走 `ApplySceneUpdatesAsync` 增量路径；之后循环调用 `SetRuntimeCharacterAsync` 重建预览槽。首次加载时已经创建了 headless Vulkan 上下文、Engine 和 PBR 锚点。【事实】
3. `SetRuntimeCharacterAsync` 先移除旧模型。旧模型进入 `_retiredImports`，等到 3 帧后的 `ProcessRetiredImports` 才 `WaitForIdle` 并释放。随后准备并导入斗牛士的 glTF：解析在线程池，`Complete(world)` 回到 UI 线程，等待纹理就绪（最长 45 秒），`CreateModelSlot` 挂接节点，`CreateShadowLayers` 为它创建阴影几何与 PBR 材质。修复前这些步骤与 `LoadSceneAsync` 之间没有共同互斥，也没有陈旧请求检查，快速切换或保存触发的重载可以交错。【事实】
4. 渲染循环每帧驱动 `Tick`：`ProcessRetiredImports` 回收到期资源，`ApplyIdleClips` 更新动画，`RenderClient` 驱动 Nex 渲染。Nex 对所有蒙皮/变形实体每帧无条件执行 palette 与 vertex 两个 compute pass，并插入全阶段 barrier；材质变更会触发 `PBRPropertyData.Update` 的 `WaitAll`；WPF 互操作在需要拷贝时还会调用 `WaitForIdle` 并复制整帧。编辑器与前台窗口同时可见时，两个引擎各自执行一遍。【事实代码路径；GPU 负载表现属推断】
5. 若前台窗口同时存在，它会响应共享数据事件并同步角色。两个引擎的 PBR 池彼此独立，却订阅同一个静态 `EventBus`。修复前锚点只预留 64 个槽位（index 0–63），保留 index 63，其余 63 个释放后由后续分配按后进先出复用。同一引擎同时存活的非锚点材质达到 64 个，或者 glTF 自带材质叠加后越过 63，新材质就会拿到 index 64 及以上。若此时另一引擎的池更小，后者的 `PBRPropertyData.Update` 会把越界索引交给 `UploadDynamic` 并抛出 `ArgumentOutOfRangeException`。该异常发生在 `Renderer.Render` 已取得命令缓冲之后，提交不会执行，命令缓冲和 `SubmitLock` 无法归还，异常还会让 `_updatedProps` 不被清空、下次更新继续抛。【事实代码路径】
6. 06:28:14.626 到 06:28:15.133，驱动记录了 `GPUID: 100` 以及多个 SM 的 `MMU Fault` 和 `Multiple Warp Errors`。GPU 错误本身是直接观测结果；初始触发源没有定位。与切换时间接近的可疑机制有三类：并发重载期间对仍可能被 GPU 使用或上传的资源执行释放；当前驱动 621.40 下 Win32 external memory 与 D3D11/WPF `D3DImage` 互操作的问题；PBR 越界异常造成的帧半提交与状态污染叠加。三者都无法用现有证据证实，蒙皮 >64 关节的实现已被核实正确，模型数据也未见非法。【事实 + 推断 + 待验证】
7. GPU 异常后，相关 Vulkan fence 不再有信号。UI 线程上的渲染路径可能停在 `PBRPropertyData.Update` 的 `WaitAll`、WPF 拷贝的 `WaitForIdle`，或者 `VulkanImmediateCommands` 中带 `ulong.MaxValue` 的 `vkWaitForFences`。现场 41 个线程全部处于 Wait、`Responding=False`、CPU 时间停在 45.984 秒，与 UI 渲染线程被无限等待阻塞的表现一致。没有堆栈，具体等待点未证实。【推断】
8. 用户结束进程后，06:39:09 由 `shutdown.exe` 触发重启，随后记录 KP41 与 6008。结束进程本身没有日志，系统在 GPU 处于异常状态时的设备上下文回收失败或驱动恢复挂起可以解释整机无响应，但这属于操作系统与驱动的行为，静态代码不能证明，而且 06:33:59 与 06:34:19 的时序冲突没有解决。【推断 + 待验证】

## 5. 问题代码位置

### 5.1 插件

| 位置 | 方法 / 符号 | 修复前行号 | 修复后行号 | 作用与问题 |
| --- | --- | --- | --- | --- |
| `Built-inPlugins/neo-bpsys-wpf.Helix3D/Controls/SceneRenderer.cs` | `SetRuntimeCharacterAsync` | 1146-1210 | 1197-1268 | 角色导入入口；修复前不取 `_loadGate`，没有 per-key 请求版本，旧请求可覆盖新槽位 |
| 同上 | `InstallSharedPbrPoolAnchor` | 251-271 | 265-286 | 每引擎 PBR 锚点；64 个槽位面对双引擎与多阴影模型时余量不足 |
| 同上 | `LogPbrPoolHeadroom` | 无 | 287-299 | 本次新增；存活材质接近 2032 时写 Dbg 警告 |
| 同上 | `LoadSceneAsync` | 282-343 | 310-368 | 首次加载；修复前 `result` 在纹理超时或 `CreateModelSlot` 异常时既不释放也不入 `_imports` |
| 同上 | `ApplySceneUpdatesAsync` | 345-410 | 381-435 | 增量更新；修复前失败路径可能立即释放或泄漏导入结果 |
| 同上 | `SyncLights` | 412-465 | 447-486 | 灯光同步；修复前旧灯在 `old.Dispose()` 前没有停等 |
| 同上 | `CreateModelSlot` | 493-525 | 528 起 | 槽位创建；修复前直接覆盖 `_models[key]`；修复后先移除旧槽位 |
| 同上 | `CreateShadowLayers` | 527-580 | 564-630 | 阴影层；修复前中途异常会泄漏已创建的 Geometry 与 PBR 材质 |
| 同上 | `RemoveModelSlot` / `RemoveRuntimeModel` | 1277 起 | 1371 / 1363 起 | 移除槽位；修复后 `RemoveRuntimeModel` 先失效同 key 的请求 |
| 同上 | `RetireImport` / `RetireNode` / `DisposeModelNode` / `ProcessRetiredImports` | 1295-1314 | 1389-1466 | 延迟回收；修复后统一 import、阴影层与节点，`MeshNode.Dispose` 不释放的 Geometry/材质显式释放 |
| 同上 | `UpdateRuntimeCharacterTransform` | 1824-1834 | 1976-1980 | 预览变换更新；修复后加 `_disposed`/`_world` 保护 |
| 同上 | `ReleaseSceneNodes` | 2337-2373 | 2489-2528 | 清空场景；修复前在 `WaitForIdle` 之前释放 `_imports` |
| 同上 | `Dispose` | 2393-2409 | 2549 | 故意跳过 Nex teardown，保留 |
| `Built-inPlugins/neo-bpsys-wpf.Helix3D/Views/Helix3DEditorWindow.xaml.cs` | `ReloadAsync` | 314-337 | 316-341 | 重载；修复后持 `_reloadGate` 并检查 `_closed` |
| 同上 | `CommitAsync` 与 `_ = CommitAsync(...)` 调用点 | 2457-2470、2070/2131/2165/2231/2242/2303/3148 | 2462-2478 | 保存并重载；修复后持 `_commitGate`，调用点保持 fire-and-forget |
| `Built-inPlugins/neo-bpsys-wpf.Helix3D/Views/Helix3DPage.xaml.cs` | `OnOpenEditor` | 772-786 | 未变 | 编辑器窗口由页面直接创建，不受宿主窗口服务管理 |
| `Built-inPlugins/neo-bpsys-wpf.Helix3D/Views/Helix3DFrontWindow.xaml.cs` | `RequestSync` / `SyncCharactersCoreAsync` | 313-458 | 未变 | 前台同步用 `_syncVersion`、`_syncGate` 串行；与另一个引擎共享 PBR 事件总线 |

### 5.2 Helix Toolkit Nex 1.4.0

审计副本位于 `%TEMP%\nex-repo\Source\HelixToolkit-Nex\`，未修改。

| 文件 | 位置 | 问题 |
| --- | --- | --- |
| `HelixToolkit.Nex.Engine/Data/PBRPropertyData.cs` | 5、38-44、45-69、80-114 | 每引擎订阅静态 `EventBus` 的 `MaterialPropsUpdatedEvent`，事件只含 `Index/Operation`，没有引擎标识；缓冲初始 64；每次更新先 `WaitAll(reset:false)`；越界时 `UploadDynamic` 抛异常，`_updatedProps` 与 `_lastBufferUpdateTicks` 没有清理 |
| `HelixToolkit.Nex.Material/PBRMaterialPropertyManager.cs` | 20-139（`UploadDynamic` 92-124，越界 112-118） | `index > _pool.LastObjectIndex` 抛 `ArgumentOutOfRangeException` |
| `HelixToolkit.Nex.Material/PBRMaterialProperties.cs` | Create、属性 setter、Dispose | 向静态总线发布 Create/Update/TypeChange/Destroy |
| `HelixToolkit.Nex.Rendering/Renderer.cs` | 102-133 | 104 行取得命令缓冲后，114 行 `RenderContext.BeginFrame` → `PBRPropertyData.Update` 抛异常，127 行 Submit 不执行 |
| `HelixToolkit.Nex.Engine/RenderContext.cs` | 383-392 | `BeginFrame` 调 `Data.Update`，异常不吞 |
| `HelixToolkit.Nex.Graphics.Vulkan/VulkanImmediateCommands.cs` | 21、191-298、779、813 | `Acquire` 用 `Monitor.Enter(SubmitLock)`，只有 Submit 释放；`KMaxCommandBuffers=32`；`vkWaitForFences(..., ulong.MaxValue)` 无超时 |
| `HelixToolkit.Nex.Engine/Engine.cs` | 379-590 | `WaitForIdle`、`vkDeviceWaitIdle` 无设备丢失处理 |
| `HelixToolkit.Nex.Wpf/HelixViewport.cs` | 65-86、234-318 | OnRender 与 RequiresCopy 路径调用 `WaitForIdle`；`Render` 的 252 行在 try 之外，只有 258-313 的拷贝在 try 内 |
| `HelixToolkit.Nex.Graphics/ElementBuffer.cs` | 568-575、660-665 | 扩容时立即 Dispose 旧 VkBuffer；PBR 全量上传前有 `WaitAll`，其他扩容点没有统一停等 |
| `HelixToolkit.Nex.Engine/Data/SkinningData.cs` | 135-240 | 所有蒙皮/变形实体每帧无条件进入 dispatch 列表 |
| `HelixToolkit.Nex.Rendering/ComputeNodes/SkinningNode.cs` | 70-74、104-138 | 每帧 palette + vertex compute 与全阶段 barrier |
| `HelixToolkit.Nex.Shaders/GpuSkinning.cs` / `Compute/SkinPalette.glsl` | 11、47-50 / 4、18-25 | `>64` 关节分组正确，`idx >= jointCount` 有边界保护 |
| `HelixToolkit.Nex.Rendering/Skinning.cs` | 114-147、169-202 | `GetPalette` 用 `inverseBind * joint`，GLSL 用 `joint * inverseBind`，只影响 CPU 拾取 |
| `HelixToolkit.Nex.Engine`（`Teardown`） | — | 历史观测：viewport 分离后 `Engine.Teardown`/`ImportResult.Dispose` 可能死锁或崩溃；1.4.0 未见根治 |

### 5.3 宿主与文档

| 文件 | 位置 | 结论 |
| --- | --- | --- |
| `neo-bpsys-wpf/App.Services.xaml.cs` | 336 | 插件在 Host Build 前完成 DI 注入 |
| `neo-bpsys-wpf/Services/PluginService.cs` | 27-197 | 插件加载与作用域；无 Helix3D 专属问题 |
| `neo-bpsys-wpf/App.xaml.cs` | 483-490 | `OnDispatcherUnhandledException` 只记录，不设 `e.Handled` |
| `docs/scene3d/rendering.md` | 全文 | 描述 Web/Three.js 渲染，不适用于 Helix3D |
| `docs/architecture/threading-dispatcher-and-async.md` | — | 线程与 async 规则适用 |

## 6. 根因分析

### 6.1 直接原因

直接观测到的故障是 GPU 层的 MMU Fault 与多个 SM 的 Warp Exception。从 06:28:14.592 的包写入、14.626 的首条驱动错误到 15.121–.123 的多 SM 报错，间隔在 1 秒内。驱动报错是事实，初始触发源未定位。静态审计排除了两类说法：蒙皮实现没有 `>64` 关节越界；模型与 skin 数据没有非法值。PBR 越界异常能解释渲染线程异常、命令缓冲泄漏和卡死，但没有机制能把它直接变成 GPU MMU Fault，因此不能写成“PBR 缺陷导致 MMU Fault”。【事实 + 推断】

### 6.2 进程未响应的机制

Nex 的多个等待点没有超时：`PBRPropertyData.Update` 的 `WaitAll(reset:false)`、`Engine.WaitForIdle`、WPF `HelixViewport` 的 `WaitForIdle`、`VulkanImmediateCommands` 的 `vkWaitForFences(..., ulong.MaxValue)`。设备丢失或 fence 不再有信号时，这些调用不会返回，也没有 `VK_ERROR_DEVICE_LOST` 分支。插件在 UI 线程驱动渲染，`Tick` 又在每帧处理回收与动画，因此 UI 线程停住后窗口无法处理消息。现场 41 个线程全部 Wait、`Responding=False`、CPU 45.984 秒不再增长，与上述机制一致；没有堆栈，不能确认具体停在哪个调用。【推断，高置信】

### 6.3 插件侧已确认的缺陷

P-1，角色切换没有串行化。`SetRuntimeCharacterAsync` 不取 `_loadGate`，与 `LoadSceneAsync`、`ApplySceneUpdatesAsync` 以及其他 `SetRuntimeCharacterAsync` 调用可以在多个 await 点交错；`CreateModelSlot` 直接覆盖 `_models[key]`，先后完成的导入可能出现节点挂在 `_root` 下却不在 `_models`、也不在 `_retiredImports` 中的孤儿。快速连点角色、保存触发的重载、关闭窗口与进行中的导入都会扩大交错窗口。现有日志不能证明 06:28 时发生过这种交错。【事实代码路径；是否发生待验证】

P-2，PBR 锚点余量不足。锚点方案假设单引擎同时存活的非锚点材质不会超过 63 个，双引擎下这个假设很容易被打破：一个模型在 Soft 阴影下有 9 个阴影材质，7 个这样的模型就是 63 个；再加载一个模型或带多个材质的 glTF 就会越过 63。此时 index 更高的引擎发出的 Update 或 TypeChange 会在 index 更低的另一个引擎触发 N-2 的越界异常。这是已确认缺陷，属于对 Nex 缺陷的规避措施本身不完整。【事实】

P-3，失败与超时路径的资源处理。修复前 `SetRuntimeCharacterAsync` 在纹理超时或异常时对 `result.Dispose()` 立即释放，没有先停等上传与 mipmap 任务；`LoadSceneAsync` 在纹理超时或 `CreateModelSlot` 异常时不释放 `result`，也没有加入 `_imports`，资源泄漏。【事实】

P-4，释放顺序。修复前 `SyncLights` 对不兼容的旧灯直接 `old.Dispose()`，没有停等或延迟；`ReleaseSceneNodes` 在 `WaitForIdle` 之前就释放全部 `_imports`。前者在灯光切换时可能对仍在使用的资源执行释放，后者主要影响首次加载或显式清空，首次加载时 `_imports` 通常为空，风险较低，但顺序不对。【事实】

P-5，编辑器提交并发。`CommitAsync` 内部是保存、重载、刷新状态，没有互斥；多处 fire-and-forget 的 `_ = CommitAsync(...)` 会叠加保存与重载。`ChangePreviewCharacterAsync` 本身是 `await CommitAsync`，但其他入口不受它约束。【事实】

P-6，双引擎共享 PBR 事件总线。编辑器窗口由页面直接创建，前台窗口由宿主创建，两者各自初始化一个 Engine，却订阅同一个静态总线。PBR 事件不带引擎标识，这是 Nex 缺陷在插件使用方式下必然暴露的前提。【事实】

P-7，`Dispose` 跳过 teardown 属于针对 Nex 1.3 历史死锁的规避，不是本次要修复的缺陷。跳过它会让原生资源留到进程退出，但不能把它列为故障原因。【事实】

P-8，插件已经做对的部分，修复中保留：`LoadSceneAsync` 持锁；`ApplySceneUpdatesAsync` 不整场景释放；`RemoveRuntimeModel` 延迟 3 帧并在停等后释放；首次加载的 `Complete(world)` 在 UI 线程执行；快速路径对同资产同变换不重建。【事实】

### 6.4 Nex 侧已确认的上游缺陷

N-1，PBR 进程级广播。每个引擎的 `PBRPropertyData` 都订阅静态 `EventBus` 的 `MaterialPropsUpdatedEvent`，事件只带 `Index` 与 `Operation`。`PBRMaterialProperties` 在创建、设置属性、切换类型、释放时发布事件。别的引擎的索引会被当成自己的索引处理。【事实】

N-2，越界异常与状态污染。`PBRPropertyData.Update` 在非全量更新时直接调用 `PBRMaterialPropertyManager.UploadDynamic(_buffer, _updatedProps)`；`UploadDynamic` 对 `index > _pool.LastObjectIndex` 抛 `ArgumentOutOfRangeException`。异常使 `_updatedProps` 清空与 `_lastBufferUpdateTicks` 推进都不执行，下一帧继续抛，直到收到 Create 事件触发全量上传。异常还会从 `RenderContext.BeginFrame` 冒到 `Renderer.Render`。【事实】

N-3，全量上传与缓冲扩容。PBR 缓冲初始容量 64，全量上传写入 `LastObjectIndex + 1` 个元素，超出容量时 `ElementBuffer.ResizeBuffer` 立即释放旧缓冲。PBR 路径在 `Update` 前有 `WaitAll`，旧缓冲释放发生在 GPU 空闲后，不能直接认定为在飞释放；其他扩容点缺少统一停等，仍是隐患。这次 PBR 扩容到 2048 会把首帧全量上传的容量一次扩大，避免运行期在这个路径上反复扩容。【事实 + 待验证】

N-4，命令缓冲与锁泄漏。`Renderer.Render` 在 104 行从池中取得命令缓冲，随后 `RenderContext.BeginFrame` 调用 `PBRPropertyData.Update`；异常抛出后 127 行的提交不执行。命令缓冲已经取出但没有归还，`VulkanImmediateCommands.Acquire` 持有的 `SubmitLock` 只有在 Submit 时才释放。命令缓冲上限是 32，泄漏耗尽后 `WaitAndRecycleFront` 会在队列为空时断言或抛异常，帧状态也失去一致。【事实】

N-5，无限等待。`vkWaitForFences(..., ulong.MaxValue)`、`vkDeviceWaitIdle`、`Engine.WaitForIdle`、`PBRPropertyData.Update` 的 `WaitAll` 都没有超时、取消或设备丢失分支。`Engine.WaitForIdle` 只等已记录的提交句柄，不含 `Renderer.Render` 帧内提交的句柄，但同队列 FIFO 仍排在其后。设备异常或 GPU 挂起时，UI 线程可能永久阻塞。【事实】

N-6，WPF 渲染回调缺少异常保护。`HelixViewport.cs:252` 的 `Render` 位于 try 之外，只有拷贝路径有 try。若该路径抛出托管异常，宿主不设 `e.Handled`，预期表现是崩溃；本次现象是无响应，说明现场更可能停在 N-5 的等待里。这条不是死机的原因，但属于异常安全缺口。【事实 + 推断】

N-7，GPU 负载。所有蒙皮或变形实体每帧无条件执行 palette 与 vertex 两个 compute pass，并插入全阶段 barrier；每次材质变更触发 `WaitAll`；WPF 互操作需要拷贝时还调用 `WaitForIdle`。双引擎同时可见会把工作量翻倍。这是代码层面的高负载机制。【事实】

N-8，CPU 蒙皮矩阵顺序与 GPU 不一致。`GetPalette` 使用 `inverseBind * joint`，GLSL 使用 `joint * inverseBind`。它只影响 CPU 拾取与位置查询，不会导致 GPU MMU Fault。【事实】

N-9，teardown 未根治。`Engine.Teardown`/`ImportResult.Dispose` 在视图分离后可能死锁或崩溃，从 Nex 1.3 起有历史观测。插件跳过 teardown 是对它的规避，真正修复属于上游。【事实】

### 6.5 资源生命周期、线程同步、异常处理与驱动交互

资源生命周期：切换角色把“导入新资源”和“释放旧资源”放在几帧之内完成，旧资源经 3 帧延迟释放，新资源要上传纹理、mipmap 与 PBR 材质。修复前释放路径中有的立即 Dispose、有的在停等前 Dispose，还有一些失败分支漏释放；PBR 池的 64 槽锚点限制了可承受的并发材质数量。双引擎让同一进程内的材质索引互相影响，风险在编辑器与前台同时运行时最高。

线程同步：场景操作集中在 UI 线程，但通过 await 切成多段；`_loadGate` 只保护加载入口，`SetRuntimeCharacterAsync` 与编辑器提交在锁外运行。修复在渲染器层把加载、增量更新与角色切换统一到一把锁，并为每个 key 加请求版本，使最终状态等于最后一次请求。

异常处理：Nex 的 PBR 越界异常在 `Renderer.Render` 已取命令缓冲后抛出，失败后没有回滚；WPF `Render` 回调在 try 外调用 `WaitForIdle`；宿主不把未处理异常标记为已处理。插件侧多个 catch 把异常写进状态文字，但一些释放路径空 catch 吞掉异常，现场没有留下可供定位的托管日志。

驱动交互：现场只有一台 RTX 4080、KMD 621.40、CUDA UMD 13.5 的 Windows 机器。插件用 `EnableExternalMemoryWin32=true` 和 D3D11AdapterLuid 建 headless Vulkan 上下文，再通过 WPF `D3DImage` 呈现，这条路径涉及 Vulkan external memory 与 D3D11/WPF 共享表面的驱动实现。驱动 621.40 在这条路径上的行为没有对照验证；事件日志的 `GPU MMU Fault` 文案也不能排除驱动、固件或硬件参与。【待验证】

### 6.6 已排除或证据不足的说法

| 说法 | 结论 |
| --- | --- |
| `skin.skeleton == null` 导致 Nex 蒙皮越界 | 不成立。`CreateSkeleton` 不读取该字段，蒙皮着色器有边界检查，51 个模型含缺失 skeleton 也是常见特征 |
| `>64` 关节的 Palette 多 workgroup 路径有实现错误 | 不成立。Nex 源码审计核实 group 数、dispatch、BDA、push constant、barrier 与 `idx >= jointCount` 保护均正确 |
| 模型数据或蒙皮索引非法 | 未发现。斗牛士、喧嚣、幸运儿的 glTF 结构已离线核对 |
| PBR 缺陷直接造成 MMU Fault | 未证实。能确认的是异常、命令缓冲泄漏与状态污染 |
| 只在 NVIDIA 显卡出现 | 不能得出。证据只有一台 NVIDIA 机器 |
| GPU 持续占用 99.8% | 不能断言。计数器无时间戳，且与 `nvidia-smi` 的 33%、无 PID 矛盾 |
| 结束进程必然导致整机死机 | 不能证明。没有结束进程记录与转储 |

### 6.7 责任边界

| 归属 | 已确认的问题 | 处理 |
| --- | --- | --- |
| Helix3D 插件（neo-bpsys-wpf） | 角色切换不串行、陈旧请求无保护；PBR 锚点余量只有 64；失败/超时/灯光/首载释放顺序错误与泄漏；编辑器提交并发 | 本次在插件内修复 |
| Helix Toolkit Nex 1.4.0 | PBR 进程级广播、越界异常与状态污染、命令缓冲与锁泄漏、无限等待、WPF 回调异常安全、扩容释放、每帧蒙皮/全同步、teardown 未根治 | 上游修复；插件只能缓解 |
| neo-bpsys-wpf 宿主 | 未发现确认缺陷。`OnDispatcherUnhandledException` 只记录不 `Handled` 属设计选择；`docs/scene3d/rendering.md` 与 Helix3D 不对应属文档债 | 不改宿主；建议补文档 |
| NVIDIA 驱动 / 操作系统 | MMU Fault 由驱动报告；621.40 与 Win32 external memory/WPF 互操作的兼容性未知；杀进程后的系统行为无法从代码证明 | 待跨版本、跨厂商验证 |
| 用户操作与资产 | 保存 `sur:2=斗牛士.png` 是时间锚点；模型未见已证实缺陷 | 不据此归因 |

## 7. 触发条件与影响范围

已观察到的触发点：编辑器预览槽切到斗牛士。斗牛士与喧嚣的两次先前事件由用户口述对应，事件日志没有进程归属。两者在结构上都有超过 64 个关节，但目录中 23/86 个模型都超过 64，且蒙皮实现正确；03:46:54 斗牛士还在前台窗口成功加载过。可以推断触发条件与当时的窗口组合、场景模型数量、阴影层数、切换时机、驱动状态有关，不能认定为角色专属缺陷。【事实 + 推断】

可能扩展的范围：同时打开编辑器与前台窗口、使用 Soft 阴影且模型较多的场景、快速连续切换角色或保存、纹理加载超时的模型。PBR 越界异常只要双引擎的材质数量达到阈值就可能出现，与角色名无关。编辑器单独运行时也会积累材质，但需要更多模型或阴影层才会越过 64。【推断】

受影响模块：`Built-inPlugins/neo-bpsys-wpf.Helix3D` 的编辑器、前台 3D 窗口与渲染器。宿主的其他页面、插件加载流程与数据配置未见受损。平台方面，现有证据来自 Windows x64、RTX 4080、KMD 621.40、CUDA UMD 13.5 的一台机器；其他显卡、其他驱动版本、其他系统版本的表现未知。

## 8. 修复与兼容性

### 8.1 范围与原则

修复限定在 `Built-inPlugins/neo-bpsys-wpf.Helix3D/` 的两个文件：`Controls/SceneRenderer.cs` 与 `Views/Helix3DEditorWindow.xaml.cs`。未修改宿主、Nex 源码或二进制，没有添加测试工程或永久测试，没有执行 git 写操作。原则是只修复插件已确认的缺陷与对 Nex 缺陷的安全缓解，不改变角色、模型、场景、动画、阴影、设置与持久化契约。MMU Fault 的根因修复不在插件能完成的范围内。

### 8.2 实际修改

**串行化与陈旧请求。** `SetRuntimeCharacterAsync`（`SceneRenderer.cs:1197-1268`）入口检查就绪状态，生成 per-key 请求版本，再 `await _loadGate.WaitAsync()`，全程 try/finally 释放，与 `LoadSceneAsync`、`ApplySceneUpdatesAsync` 共用同一把锁。取得锁后、准备后、导入后与纹理就绪后都检查 `_disposed`、`_world`、`_root` 与 `IsCurrentCharacterRequest`；过期结果走 `RetireImport`，不进入场景。失败与异常记录后返回 false。`CreateModelSlot`（`:528`）覆盖已有 key 前先 `RemoveModelSlot(key)`。`RemoveRuntimeModel` 先 `InvalidateCharacterRequest(key)`。`UpdateRuntimeCharacterTransform`（`:1976-1980`）增加 `_disposed || _world is null` 保护。快速路径与同资产复用逻辑保留。

**PBR 池余量。** `InstallSharedPbrPoolAnchor`（`:265-286`）的池大小从 64 提高到 `SharedPbrPoolSize = 2048`（`:258`），仍只保留 index 最大的锚点，其余立即释放；新增 `LogPbrPoolHeadroom`（`:287-299`），存活材质达到 `2032` 时写 Dbg 警告。注释写明依据：150 个模型 ×（4 个 glTF 材质 + 9 个 SOFT 阴影层）= 1950，加锚点与余量。该改动是对 Nex 的缓解，不是根因修复；若某引擎同时存活材质超过 2048，Nex 的缺陷仍会暴露。初始化会多创建 2048 个材质对象再释放除锚点外的对象，首帧 PBR 全量上传容量也相应增大，属于一次性启动成本。

**失败、超时与释放顺序。** `LoadSceneAsync`（`:310-368`）与 `ApplySceneUpdatesAsync`（`:381-435`）用局部 `ImportResult? result` 跟踪所有权：`_disposed`、失败或异常时统一走 `RetireImport`，成功挂接后置空；删除路径走 `RemoveModelSlot`。`RetireImport`（`:1389`）跳过 `_imports` 已经持有的结果与重复项，`_disposed` 时直接释放，否则进入 3 帧退休列表。`SyncLights`（`:447-486`）把旧灯交给 `RetireNode`，3 帧后停等再释放。`CreateShadowLayers`（`:564-630`）用局部变量与 try/finally 管理每一层的 Geometry 和 PBR 材质，只有成功加入节点与列表后才交接所有权。`ProcessRetiredImports`（`:1428`）统一处理退休的导入与节点，每帧最多一次 `WaitForIdle`，且只等到期资源。`ReleaseSceneNodes`（`:2489-2528`）先收集并清空 `_imports`，在根节点释放后停等，再释放导入、退休导入与退休节点。

**编辑器提交串行化。** `_reloadGate` 与 `_commitGate`（`Helix3DEditorWindow.xaml.cs:45-46`）让 `ReloadAsync`（`:316-341`）与 `CommitAsync`（`:2462-2478`）串行；开始、`LoadSceneAsync` 之后、保存后、重载后与写状态前都检查 `_closed`。保存与重载的队列语义保留，快速连续提交会排队执行，最终状态仍是最后一次提交的结果；异常仍写入状态栏，不吞掉用户可见的错误。

### 8.3 未修改的部分

`SceneRenderer.Dispose` 仍跳过 Nex teardown；首次加载后仍只做增量更新，不整体释放场景；`RemoveRuntimeModel` 的 3 帧延迟与 `WaitForIdle` 保留；阴影层数、外观与透明度、模型导入与缓存、动画、变换公式、目录与包格式、设置持久化均未改；宿主与 Nex 未改。旧 `RemoveModelSlot` 仍不为已摘除的 wrapper 节点额外 Dispose，保持原有所有权行为。

### 8.4 残留风险

1. MMU Fault 的初始触发源未定位，Nex 的无限等待仍在。GPU 再次异常时，插件层无法解除阻塞，窗口仍可能无响应。
2. PBR 锚点 2048 是基于 150 个模型、每模型 4 个材质与 9 层 Soft 阴影的估算。超过该值仍会触发 Nex 的越界异常，只有 Dbg 警告。
3. `SyncLights` 的旧灯延迟 3 帧，期间 ECS 灯光查询会同时看到旧灯与新灯，形成短暂的两个灯；如果 Tick 停止，旧实体可能保留（独立审查记录）。
4. `CreateModelSlot` 若在 `_imports.Add` 之后、`_models[key]` 写入前抛异常，wrapper/fit 可能成为孤儿节点；该路径按原约定不重复释放已在 `_imports` 中的 import（独立审查记录）。
5. 45 秒纹理超时返回后，底层 mipmap 任务可能在 3 帧加 `WaitForIdle` 完成之前还在运行，超时后的延迟回收是否足够仍需运行期确认（独立审查记录）。
6. 2048 个材质对象的初始化与首帧全量上传成本没有实测数据。

### 8.5 不得影响软件原有功能的兼容性与回归关注点

本次改动不得改变软件原有功能。以下基线在修改中保留，并作为回归检查项：

- 编辑器的默认预览仍是 4 个求生者槽 `editor-preview:sur:0..3`（x = 4.15 - i × 1.05）与 1 个监管槽 `editor-preview:hunter`（x = -0.55），默认角色仍是幸运儿.png 与厂长.png。`PreviewCharacters` 的命中与 camp 匹配规则不变，`IsHunterCamp` 仍接受中文“监管”和 `hun`/`hunter`。
- 角色切换的保存与重载语义不变：`ChangePreviewCharacterAsync` 仍校验槽位与阵营、下载资产、写入 `PreviewCharacters`、保存并重载。目录映射不变：斗牛士.png 为 Sur，喧嚣.png 为 Hun。
- 场景加载仍是首次全量、之后增量；同一资产复用节点并刷新外观、变换与阴影；`editor-preview:` 键不参与 `scene.Models` 的删除差值；`RemoveRuntimeModel` 仍延迟 3 帧并在停等后释放。
- 前台窗口的槽位、override key、`CharacterTransform` + `Calibration` + `CharacterOverrides` 的变换公式、猎人的 1.35 倍与 yaw +12、缺失角色移除与自动下载、Entrance/SelectionStart/SelectionLock 的触发与 `_syncVersion`/`_syncGate` 合并串行都保持。
- 渲染参数与表现不变：`RenderQualitySettings` 的 SMAA/FXAA 互斥、Bloom、SSAO、ACES、曝光、阴影质量与层数、材质外观、透明度、动画播放。
- `SceneRenderer.Dispose` 仍不调用原生 teardown；关闭路径仍是 `Viewport.Dispose()` 后 `_renderer.Dispose()`；`ImportPreparedAsync` 的 `Complete(world)` 仍在 UI 线程。
- 数据契约不变：`manifest.yml` 的 id、apiVersion、entranceAssembly，`SceneConfig` 全部字段与持久化格式，`characters_catalog.json` 的 87 条目录，`PluginConfigFolder` 与包/资产文件布局。
- 公开方法签名不变，没有新增永久测试，没有修改宿主、Nex 或其他插件。

回归关注点（未运行，需要在允许测试的环境执行）：编辑器初次加载；切换同一角色、同资产不同槽、不同阵营；快速连续切换与切回；关闭窗口或切页时正在进行的导入；保存触发的重载；前台窗口切换角色与自动下载后再次同步；多模型加 Soft 阴影时检查 Dbg 中是否出现 PBR 池告警；导入失败、纹理超时、损坏 glTF 后不残留半成品槽位且下一次加载正常；灯光增删、阴影开关与质量切换、动画播放、设置读写保持原行为。

## 9. 证据与验证

### 9.1 证据文件

| 文件 | 用途 |
| --- | --- |
| `process.txt`、`threads.txt` | 进程状态、CPU、内存、句柄、线程等待状态 |
| `nvidia-smi.txt` | 06:33:57 的 GPU 利用率、显存、驱动版本，以及缺少 PID 38804 的矛盾 |
| `gpu-counters.txt` | 99.8/99.7 的 GPU 引擎计数器；无文件内时间戳 |
| `gpu-events.txt`、`system-gpu-events-full.txt` | 06:28:14.626–15.133 的 GPU 事件，以及 04:37、05:41 同型事件与 KP41/6008 |
| `System.evtx` | 06:39:09 `shutdown.exe` 重启、06:43 的 KP41/6008、缺少结束进程记录 |
| `app-latest.txt` | 启动、上次未正常退出、最后业务日志时间、无异常 |
| `helix3d-render-debug.log` | 最后 tick、03:46:54 斗牛士成功加载与切回、tick 抽样机制 |
| `aca2-package-before-fix.json`、`aca2-package.json`、`aca2-package-after-fix.json` | 包写入时间、`sur:2` 的值、修复后的包哈希 |
| `asset-compare.txt`、`skin-catalog.txt` | 模型结构对比、86 个模型的 skin 统计、23 个 >64 关节模型 |
| `run-state.json` | 应用运行状态记录 |

对初步报告 [helix3d-model-switch-gpu-deadlock-report.md](helix3d-model-switch-gpu-deadlock-report.md) 的核对结论：其事故时间线、06:28 的 GPU 事件类型、无响应状态、PBR 锚点与释放顺序缺陷、编辑器并发提交缺陷可以保留；其中的数字、个别事件归属、对“强制结束导致 KP41”和“持续 99.8%”的表述需要更正，对 `>64` 关节的假设应撤回，详见第 11 节。

### 9.2 已执行的静态与编译验证

- 实现阶段运行 `dotnet build Built-inPlugins/neo-bpsys-wpf.Helix3D/neo-bpsys-wpf.Helix3D.csproj -c Debug`，退出码 0，0 个错误，737 个既有警告（含 nullable、CS1717、ImageSharp 许可提示、CS9057）。
- 实现阶段运行 `git diff --check`，退出码 0，只有 core.autocrlf 的 LF→CRLF 提示；`git diff --stat` 为 2 个文件、269 行插入、104 行删除；`git status --short` 只有两个插件文件被修改。
- 独立审查通过（verdict=pass），无阻断问题。审查阶段独立运行 `dotnet build ... -c Debug --no-incremental`，退出码 0，0 个错误，737 个警告；`git diff --check` 退出码 0。审查核对了无重复 Dispose（`ImportResult.Dispose` 幂等，`Node.Dispose` 不持有 Geometry/Material，插件打包释放顺序正确，`_imports.Contains` 防重复）、快速路径、同资产复用、动画与阴影、目录与包契约保持，工作区只有两个插件文件。审查记录了 3 项低风险残留：瞬态双灯、`CreateModelSlot` 异常时的孤儿 wrapper/fit、纹理超时后的 mipmap 任务（见 8.4）。
- 未运行 Release 构建。实现阶段的记录显示 Release 受 ImageSharp 许可约束，契约只要求 Debug 通过。
- 没有运行插件、应用、模型或渲染器，没有触发 GPU，没有复现结束进程，也没有做运行期验证。因此本报告不宣称 MMU Fault 已修复，也不宣称运行期行为已经验证。

### 9.3 验证覆盖的分析与未覆盖项

静态覆盖了：角色切换、保存重载、首次与增量加载、延迟回收、灯光同步、阴影层创建、编辑器提交、宿主插件加载与未处理异常。编译与独立审查覆盖了代码正确性、锁的配对、释放顺序与重复释放。未覆盖：GPU 行为、驱动交互、长时间运行的内存与显存增长、实际窗口并发、真实模型快速切换、纹理超时后的任务完成顺序。这些需要一台可承受故障的测试机和运行期验证。

## 10. 三个问题的回答

### 10.1 进程的 GPU 占用为什么极高

代码确实有制造高负载的路径（N-7）：所有蒙皮与变形实体每帧无条件执行 palette 与 vertex 两个 compute pass，并插入全阶段 barrier；材质变更触发 PBR 全 GPU 同步；WPF 互操作在拷贝路径上每帧停等并复制整帧；编辑器与前台窗口同时存在时两个引擎各自渲染。`>64` 关节只会让 palette 从 1 个 workgroup 变为 2 个，不是负载的主要来源。另一方面，`gpu-counters.txt` 的 99.8/99.7 没有时间戳，`nvidia-smi` 在 06:33:57 显示 33% 且进程表中没有 PID 38804，两者矛盾。只能说明 GPU 引擎计数器曾记录接近 100% 的数值，不能断言持续 99.8%，也不能把 GPU 满载当作 MMU Fault 的原因。GPU 接近满载更可能是重负载与挂起状态下的表现。【事实 + 推断 + 待验证】

### 10.2 是否只出现在 NVIDIA 显卡

不能得出这个结论。现有证据来自一台 RTX 4080、KMD 621.40、CUDA UMD 13.5 的 Windows 机器。插件没有按显卡厂商分支，`VulkanStartupGuard` 只做设备探测；`nvlddmkm` 的 id 13/153 与“GPU MMU Fault”文案是 NVIDIA 驱动的日志格式，不代表 AMD、Intel 或其他驱动不会以别的形式出错。要判断是否与厂商或驱动有关，需要跨厂商、跨驱动版本的对照。现有的“MMU Fault 与 621.40 的 external memory/WPF 互操作有关”也只是待验证的候选。【事实 + 待验证】

### 10.3 为什么结束进程后出现整机死机

能确认的是：06:28 时进程已无响应、线程全部等待；Nex 在 GPU 异常下没有带超时的等待；06:39:09 由 `shutdown.exe` 发起重启，06:43 出现 KP41，6008 记录了一次意外关机（时间显示 06:33:59）。不能确认的是“结束进程”这个动作本身与整机死机的因果：事件日志没有结束进程的记录，没有崩溃转储，也没有死机瞬间的驱动日志。一个合理的推断是：GPU 已处于故障状态时，强制结束进程要求驱动销毁整个设备上下文，驱动的异常恢复若卡住，系统随之挂起，用户只能断电。这属于操作系统与驱动的恢复行为，静态代码无法证明。另外，06:33:59 的关机时间与 06:34:19 修复后包写入、06:34:37 之后的证据文件修改时间冲突，需要另行解释。【事实 + 推断 + 待验证】

## 11. 对初步报告的勘误

| 初步报告的表述 | 核对结果 |
| --- | --- |
| CPU 时间 46.20 s | 应为 45.984 s（`process.txt`） |
| 线程 71 | 应为 41（`threads.txt`） |
| 句柄 1501 | 应为 1506（`process.txt`） |
| 工作集 752.1 MB、私有内存 995.2 MB | 精确值为 752.06 MB、995.24 MB |
| 06:28 缺少 id153 的起始记录 | 补 06:28:14.626 id=153 GPUID:100；06:28:15.133 还有一条 id153 |
| 06:28 包含 GPC 3 TPC 5 | 该条来自 05:41 段；06:28 的 SM 列表见 2.2 |
| 99.7/99.8% 为 06:33 与 06:35 采样 | 文件无时间戳，采样时点只能推断为文件修改时间 06:35:05 前后 |
| 只引用 99.8% | 还需写明 06:33:57 的 `nvidia-smi` 为 33% 且进程表无 PID 38804 |
| 强制结束进程导致 Kernel-Power 41 与整机卡死 | 事件日志无结束进程记录、无转储；应改为推断，并补 06:39:09 的 `shutdown.exe` 重启 |
| 报告“07:45 更新” | 文件修改时间为 07:38:22 |
| `>64` 关节是优先验证的根因候选 | Nex 源码审计核实蒙皮实现正确；撤回该假设，目录中 23/86 个模型都超过 64 |
| 可考虑剥离蒙皮与动画做静态回退 | 未采用。该方案会改变现有角色的动画与外观，且 Nex 源码审计已排除蒙皮实现缺陷 |
| 结束进程后死机只由应用层解释 | 应归为驱动/系统恢复行为，列为待验证 |
| 包内 `sur:2=斗牛士.png` 是槽位错配 | 斗牛士归 Sur，槽位是 sur:2；写入是保存动作，不是模型与槽位错配 |
| 02:53 后无 tick 说明前台未渲染 | tick 为每 120 帧抽样且要求 DebugLogging；不能据此判断 06:28 前台未渲染 |

初步报告仍然成立的部分：06:28 的 GPU 事件类型与时间相关性、进程无响应与全部线程等待、PBR 锚点 64 的不足、插件缺少串行化与失败路径清理、`ReleaseSceneNodes` 的释放顺序问题、编辑器 fire-and-forget 提交、`docs/scene3d/rendering.md` 不适用于 Helix3D、蒙皮 `skeleton` 字段说法已撤回。

## 12. 待验证与后续建议

1. 在离线测试机与独立驱动环境复现，并使用 Vulkan Validation Layer、RenderDoc、驱动调试通道或 `nvidia-smi -q` 采集；禁止在当前机器再次复现。
2. 对 PBR 越界与命令缓冲泄漏做最小复现，向 Helix Toolkit Nex 提交：事件按引擎隔离、`index > LastObjectIndex` 防御与 `_updatedProps` 的 finally 清理、`Renderer.Render` 异常时回收命令缓冲与锁、可取消或带超时的等待与设备丢失处理、扩容延迟释放、WPF `Render` 异常保护、teardown 死锁，以及蒙皮 dirty 优化与 CPU 矩阵顺序。
3. 跨显卡与跨驱动版本测试，判断 621.40 与 Win32 external memory/WPF 互操作的相关性；对比 AMD、Intel 与其他 NVIDIA 驱动。
4. 继续分析事件日志与系统时间线，解释 6008 的 06:33:59 与 06:34:19 的矛盾，并核对结束进程动作与系统挂起之间的时间关系。
5. 运行期验证本次修复的回归矩阵，重点观察 PBR 池告警、纹理超时后的资源回收、双引擎同时运行、灯光切换的瞬态双灯与 `CreateModelSlot` 的孤儿节点。
6. 在文档中补充 Helix3D 与 Nex 的约束说明，明确 `docs/scene3d/rendering.md` 只适用于 Web 渲染，减少后续按错误文档推断的风险。
7. 如果取得运行期证据证明 `>64` 关节或其他模型特征与故障相关，再评估在导入前做静态回退；当前证据不支持这样做。

## 13. Commit 文案

标题：

```
fix(Helix3D): 串行化角色切换并补齐 GPU 资源回收与 PBR 池余量
```

正文：

```
Helix3D 编辑器切换预览角色后出现 GPU MMU Fault，进程随后无响应。静态审计确认
MMU Fault 的初始触发源尚未定位，蒙皮实现与模型数据未见缺陷；进程卡死可以由
Nex 在 GPU 异常后的无限等待解释。插件侧存在角色切换未串行化、PBR 锚点余量
不足、失败与超时路径资源处理不当、编辑器提交并发等已确认缺陷。

本次修复：
- SetRuntimeCharacterAsync 纳入 _loadGate，按 key 增加请求版本，过期结果不入
  场景；CreateModelSlot 覆盖前先移除旧槽；RemoveRuntimeModel 失效同 key 请求。
- 每个引擎的 PBR 锚点从 64 个槽位提升到 2048，保留最高 index 锚点，并在存活
  材质接近阈值时写 Dbg 警告。这是对 Nex 进程级 PBR 事件总线的缓解。
- 统一失败、超时、关闭与灯光切换路径的释放顺序：RetireImport/RetireNode 延迟
  3 帧并在 WaitForIdle 后释放；阴影层异常时回滚；ReleaseSceneNodes 先停等再
  释放导入。
- 编辑器 ReloadAsync 与 CommitAsync 分别用 _reloadGate、_commitGate 串行，
  并在关闭后跳过 UI 状态更新。
- 保留 Dispose 跳过 Nex teardown、首次加载后的增量更新、3 帧延迟回收、快速
  路径、动画、阴影、变换、目录与包契约，不改变原有功能。

验证：
- dotnet build Built-inPlugins/neo-bpsys-wpf.Helix3D/neo-bpsys-wpf.Helix3D.csproj -c Debug
  （0 error，737 warnings）；独立审查使用 --no-incremental 再次通过。
- git diff --check 通过。
- 未运行应用、模型、GPU，也未复现结束进程。MMU Fault 根因修复仍需 Helix
  Toolkit Nex 上游与驱动层处理。
```

## 14. 主要源码链接

- [SceneRenderer.cs](../../Built-inPlugins/neo-bpsys-wpf.Helix3D/Controls/SceneRenderer.cs)
- [Helix3DEditorWindow.xaml.cs](../../Built-inPlugins/neo-bpsys-wpf.Helix3D/Views/Helix3DEditorWindow.xaml.cs)
- [Helix3DFrontWindow.xaml.cs](../../Built-inPlugins/neo-bpsys-wpf.Helix3D/Views/Helix3DFrontWindow.xaml.cs)
- [Helix3DPage.xaml.cs](../../Built-inPlugins/neo-bpsys-wpf.Helix3D/Views/Helix3DPage.xaml.cs)
- [Plugin.cs](../../Built-inPlugins/neo-bpsys-wpf.Helix3D/Plugin.cs)
- [PluginService.cs](../../neo-bpsys-wpf/Services/PluginService.cs)
- [App.xaml.cs](../../neo-bpsys-wpf/App.xaml.cs)
- [threading-dispatcher-and-async.md](../architecture/threading-dispatcher-and-async.md)
- [rendering.md](../scene3d/rendering.md)
