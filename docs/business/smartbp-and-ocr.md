# SmartBP 与 OCR

线程和后台任务注意事项见 [threading-dispatcher-and-async.md](../architecture/threading-dispatcher-and-async.md)。SmartBP 默认配置和资源文件见 [resources-localization-and-assets.md](../resources/resources-localization-and-assets.md)。

本文负责 OCR/识别、状态协调与应用契约；模块资产发布见[构建发布](../build/build-release-and-versioning.md)，用户目录见[设置路径](../resources/settings-paths-and-data.md)。源码入口：[模块服务](../../neo-bpsys-wpf.SmartBp.Module/Services)、[模块加载器](../../neo-bpsys-wpf/Services/SmartBpModule)、[共享角色操作接口](../../neo-bpsys-wpf.Core/Abstractions/Services/ICharacterSelectionService.cs)。

## 架构概览

SmartBP 是面向第五人格赛事的直播导播辅助系统中的智能 BP 识别与赛后数据回填子系统。它采用**模块分离架构**：主应用只保留 SmartBP 页面壳、安装覆盖层、模块加载器、状态模型和功能命令抽象；真正的 SmartBP UI、OCR 引擎、OpenCvSharp 等重型依赖全部位于 `neo-bpsys-wpf.SmartBp.Module` 独立项目中。

```text
neo-bpsys-wpf (主应用)
├── Views/Pages/SmartBpPage.xaml          ← 页面壳 + 模块未加载覆盖层
├── ViewModels/Pages/SmartBpPageViewModel  ← 模块加载/安装/版本管理
├── ../neo-bpsys-wpf.Core/Models/SmartBpModule/             ← 模块 manifest、状态、命令抽象
└── ../neo-bpsys-wpf.Core/Abstractions/Services/ISmartBpService.cs  ← 服务契约（宿主侧）

neo-bpsys-wpf.SmartBp.Module (SmartBP 模块)
├── SmartBpModuleEntryPoint.cs             ← 模块入口，实现 ISmartBpModuleEntryPoint
│   ├── CreateSmartBpContent() → 构建 DI 容器并返回 SmartBpModuleContentView
│   └── GetFeatureCommands()   → 暴露 AutoFillGameData 命令
├── Services/
│   ├── SmartBpService.cs                  ← 模块内赛后数据 OCR 回填
│   ├── Recognition/
│   │   ├── SmartBpOcrRecognitionServices.cs  ← OCR BP 识别全流程
│   │   ├── SmartBpSceneGateService.cs        ← 场景门禁
│   │   ├── SmartBpAutoRecognitionCoordinator ← 自动循环主控
│   │   └── ... (更多识别/状态/应用管线)
│   └── OcrService.cs / PaddleOcrProvider.cs / TesseractOcrProvider.cs / RapidOcrNetProvider.cs
├── ViewModels/SmartBpModuleContentViewModel.cs ← 模块 UI 主 ViewModel
├── Abstractions/                          ← 模块内部接口
└── Models/Recognition/                    ← 识别数据模型
```

### 两条能力线

SmartBP 包含两条独立的能力线：

| 能力线 | 入口 | 引擎 | 产出 | 成熟度 |
| --- | --- | --- | --- | --- |
| 赛后数据 OCR 回填 | `ISmartBpService.AutoFillGameDataAsync` | PaddleOCR | 直接写 `CurrentGame` | 成熟可用 |
| BP 状态自动识别 | `SmartBpAutoRecognitionCoordinator` | OCR-only | 候选操作 → 应用管线 → `CurrentGame` | BP 状态 OCR 可用 |

两条线共享同一套窗口捕获和 OCR 模型管理基础设施。赛后数据回填直接基于完整捕获帧的 OCR 坐标重建表格；全流程 BP 状态识别则使用可编辑的粗裁剪区域。

### 宿主侧接口

宿主侧在 `Core.Abstractions.Services` 中定义 `ISmartBpService`：

```csharp
public interface ISmartBpService
{
    bool IsSmartBpRunning { get; }
    void StartSmartBp();
    void StopSmartBp();
    Task AutoFillGameDataAsync(CancellationToken cancellationToken = default);
}
```

实际实现 `SmartBpService` 位于 SmartBP 模块，依赖模块提供的 `IOcrService`、角色解析和捕获服务等。

### 模块入口与 DI

`SmartBpModuleEntryPoint` 是模块的单一入口点，实现 `ISmartBpModuleEntryPoint`：

- `CreateSmartBpContent(hostServices)`：构建独立的 `ServiceProvider`，注入模块服务，并把共享数据、捕获、设置、下载、重启和角色队列等宿主服务桥接为宿主拥有的单例实例，再创建 `SmartBpModuleContentView` 并绑定 `SmartBpModuleContentViewModel`
- `GetFeatureCommands()`：返回宿主可调用的功能命令，目前只有 `AutoFillGameData`（赛后数据回填）

模块 DI 容器注册了 OCR Provider（Paddle、Tesseract、RapidOCR）、BP 识别管线、场景门禁、候选操作和唯一的 Reconciliation 服务。SmartBP 不注册 Ban/Pick StateStore、进度评分器、回填服务或操作 ledger。

容器启用 `ValidateOnBuild` 和 `ValidateScopes`，并在 Paddle/CUDA Native Runtime 初始化前显式解析 `ISmartBpReconciliationService`，覆盖工厂注册的真实构造依赖。缺少宿主桥接服务时会记录服务类型、宿主版本/构建、模块版本、ABI、RID、模块目录和失败阶段。模块 `ServiceProvider` 只释放模块自行创建的服务；以实例方式注入的宿主服务（含 `ICharacterTransitionQueue`）仍由宿主拥有。复核显式桥接项和模块注册后，未发现其他遗漏的宿主依赖。

## 当前边界

| 能力 | 当前状态 |
| --- | --- |
| 赛后数据 OCR 自动回填 | 已经成熟且可用 |
| PaddleOCR BP 状态识别 | 默认 OCR Provider；读取文字与边界框，本地解析阶段、禁用、选择与玩家 ID |
| Tesseract BP 状态识别 | 可选 OCR Provider；可在 SmartBP 页面下载 `chi_sim`/`eng`/`jpn`。当前首选 Provider 未就绪或识别失败时会临时尝试其他已启用且就绪的 Provider |
| RapidOCR BP 状态识别 | 可选本地 OCR Provider；使用 SmartBP 托管的 det/cls/rec/dict 资产；首选 Provider 未就绪或识别失败时会临时尝试其他已启用且就绪的 Provider |
| 本地视觉模型 + llama.cpp BP 状态识别 | 已从 SmartBP 模块移除；BP 状态识别仅支持 OCR Provider |
| GameGuidance 自动追赶 | 可选；按工作流槽位逐步前进，不跨过未完成的 Ban/Pick 步骤 |
| 识别结果自动应用 | 可选；仅通过 `ICharacterSelectionService` 应用高置信度且已解析的当前帧角色证据，或在引导落后时由同局短时帧安全补充的遗漏证据 |
| 手动强制同步 | 对当前帧执行独立全量 OCR；立即写入主程序，前台只播放最终槽位的选角动画，再直接定位到当前画面对应步骤 |
| 全流程自动 BP 画面切换 | TODO。当前识别结果只进入现有候选操作/应用管线，不实现自动切屏 |
| MapBP 识别 | 不识别 |
| 天赋角色操作识别 | 不识别 |

不要在文档、UI 或提交说明中把"全流程自动 BP"或 MapBP 识别描述为已完成。

## SmartBP UI 页面

SmartBP 后台页面 (`SmartBpPage.xaml`) 是一个 WPF `Page`，包含两层结构：

1. **模块未加载层**：当 SmartBP 模块尚未安装或加载失败时，显示覆盖层，包含模块路径选择、在线安装/导入压缩包/选择本地目录等按钮
2. **模块内容层**：通过 `ContentControl` 承载 `SmartBpModuleEntryPoint.CreateSmartBpContent()` 返回的 `SmartBpModuleContentView`

`SmartBpModuleContentViewModel` 是模块 UI 的主 ViewModel，管理：
- 窗口捕获（WGC / Bitblt）和窗口选择
- OCR 模型下载/切换/删除
- 赛后数据区域配置编辑器（通过 `RegionEditorWindow`）
- OCR BP 自动识别启停、设置与 debug 日志展示

## OCR 模型管理

模型与 native runtime 由独立模块拥有；官方发布资产生成、安装器排除目录及版本体系见[构建发布](../build/build-release-and-versioning.md)。

模块安装状态保存到：

```text
%APPDATA%\neo-bpsys-wpf\SmartBpModuleState.json
```

状态中的 `ModuleRoot` 指向 SmartBP 模块目录。Debug 构建可以直接加载 `neo-bpsys-wpf.SmartBp.Module\bin\Debug\net10.0-windows10.0.20348\`，并以 `DevelopmentDirectory` 记录，不要求 `component.json` 或版本比较。

`OcrService` 负责 PaddleOCR 模型和推理实例：

| 功能 | 代码位置 |
| --- | --- |
| 模型枚举 | `SmartBpOcrModelRegistry.Models` |
| 模型本地根目录 | `{SmartBpModuleRoot}\OCRModels` |
| 下载 | `DownloadModelAsync`，分 det/cls/rec 三步 |
| 删除 | `TryDeleteModel` |
| 切换 | `TrySwitchOcrModel` |
| 推理 | `RecognizeText(Mat img)` |
| 推理失败重建 | `RecognizeTextCore` 中捕获异常后 `TryRebuildCurrentOcrUnsafe()` |

可用模型键包括 `zh-cn-v5-mobile`、`en-v4-mobile`、`ja-v4-mobile`、`zh-cn-v4`、`zh-cn-v3-slim`。是否安装通过 det/cls/rec 目录下的 `inference.pdiparams` 和 `inference.pdmodel` 或 `inference.json` 判断。

OCR 下载失败会清理本次创建的模型暂存；切换成功会把 `Settings.OcrModelKey` 持久化到配置文件。旧版本已经下载到 `Documents\neo-bpsys-wpf\OCRModels` 的模型会在模块首次安装或首次成功加载后复制到 `{SmartBpModuleRoot}\OCRModels` 并校验。为避免误删用户文件，迁移不自动删除 Documents 下的来源模型目录，会把未清理项记录为 `LegacyModelsRetainedForSafety`；不会删除 `Documents\neo-bpsys-wpf` 根目录。

## 模块加载与安装

SmartBP 页面先显示宿主侧页面壳。模块未加载时，内容区域显示覆盖层；模块加载成功后，模块入口实现 `ISmartBpModuleEntryPoint` 并返回真实 SmartBP 内容。

模块目录通过 `component.json` 校验：

1. `ComponentId` 必须是 `SmartBpModule`。
2. `Rid` 必须匹配 `win-x64`。
3. `RuntimeAbiVersion` 必须匹配宿主 ABI。
4. 必须存在模块入口程序集 `neo-bpsys-wpf.SmartBp.Module.dll`。
5. 发布包声明 `Integrity.Version = 1` 时，按 `Integrity.Files` 校验所有不可变发布文件的存在性、大小和 SHA-256；拒绝空清单、未知版本、重复路径、越界路径、可变模型资产以及漏掉入口程序集的清单。加载、导入和副本切换的完整校验在后台执行；页面路径检查只检查大小。

旧包未声明完整性清单时，不补写或猜测摘要，只探测既有核心 OCR 托管依赖、CPU native 库和内置区域配置。该探针能识别常见残缺包，但无法证明所有旧文件的内容正确。发现模块残缺、清单损坏或恢复失败时，未加载状态提供“重新下载并修复”；已有 OCR 模型和用户配置保留，完整下载归档仍可按摘要复用，不会因为残缺目录存在就阻止重装。

宿主使用独立、不可卸载的 `AssemblyLoadContext` 加载模块。`AssemblyDependencyResolver` 按入口程序集的依赖清单解析模块私有依赖；宿主共享程序集来自显式共享清单，并逐项校验程序集身份。缺少私有依赖时不再无边界探测默认上下文。OpenCvSharp、PaddleInference 等原生依赖从模块的 `runtimes/{Rid}/native/` 目录解析，并兼容 Tesseract `x64` 和模块根目录中的原生 DLL。模块发布和迁移时必须保留 `runtimes` 目录结构，否则托管包装程序集存在也无法初始化对应 native runtime。

模块可以与主程序位于不同磁盘，加载时先把模块根目录标准化为绝对路径，后续程序集、OCR 模型和资源都基于实际模块根目录解析，不修改进程工作目录。通用 native 搜索只注册支持的 `runtimes/win-x64/native`、Tesseract `x64` 和模块根目录；Paddle Bootstrapper 只注册本次选定的 CPU 或 CUDA Runtime 及对应 CUDA/cuDNN 依赖，不枚举历史 CPU 版本、不预加载 ONNX DLL，也不修改进程 `PATH`。`AddDllDirectory` cookie 与已加载 native 句柄保留到进程结束；显式加载库时使用所在目录解析传递依赖。Tesseract 通过 `CustomSearchPath` 指向模块根目录，由包装库追加 `x64`；模型注册表在模块服务构建前绑定宿主提供的模块模型路径。识别设置仍属于用户配置，保存在 APPDATA，与模块所在盘无关。

Paddle 文件路径接口依赖 ANSI 编码，模型目录含中文等非 ASCII 字符时，可能在 `PD_ConfigSetModel` 抛出原生异常。此时由 .NET 从原目录读取模型，通过 Paddle 官方内存接口创建 det/cls/rec Predictor，保留原来的版本、输入 Shape、识别字典及 PIR executor 设置；不复制到另一个模型缓存，也不重写用户路径或模型内容。ASCII 路径继续采用原文件加载流程。

模块加载使用进程级、不可卸载的 ALC。加载进行中不接受第二次加载；已创建 ALC 后，无论成功、版本过旧或后续初始化失败，都不能在当前进程再创建另一份模块运行时，安装替换仍须重启。目录校验失败发生在创建 ALC 前，可以修正目录后重试。失败及宿主退出时释放模块内部 ServiceProvider；页面普通 Unloaded 只表示导航，不释放模块单例。ViewModel 退出清理解订阅、停止采样/识别/日志计时器，并取消识别与 CUDA 下载；OCR Provider 仅在模块容器结束时释放。原生预加载句柄和 DLL 搜索目录仍按进程生命周期保留，不能在 native runtime 尚被使用时提前卸载。

历史帧缓冲同时受时间窗口、帧数和 192 MiB 估算像素预算限制，超过预算先淘汰最旧帧。估算包括 CroppedBitmap 等对象保留的源位图，可能保守地高估共享图像的占用；始终允许保留当前一帧，即使单帧超过预算。停止/完成自动识别、停止捕获和切换捕获源时清空旧缓冲，不改变当前对局上下文过滤与历史补偿识别规则。

Release 构建只检查当前应用版本对应的 tag，不会获取最新 release。GitHub 是正式构建和发布来源；开发者需把同 tag 的 `SmartBpModuleManifest.json`、`SmartBpModuleManifest.json.sig` 与 `SmartBpModule.7z` 字节一致地手动同步到 GitCode。Manifest 签名使用宿主嵌入的固定 P-256 公钥离线验证。GitCode 和 GitHub 地址分别由宿主集中构造为 `https://gitcode.com/PLFJY/neo-bpsys-wpf/releases/download/{tag}/{assetName}` 与 `https://github.com/PLFJY/neo-bpsys-wpf/releases/download/{tag}/{assetName}`；tag 与文件名各自进行一次 URI 路径段编码，`+` 编为 `%2B`，不会读取 latest 或其他 tag。

`SmartBpReleaseAssetCoordinator` 按清单与归档分别应用来源顺序。明确简体中文文化（`zh-CN`、`zh-Hans`、`zh-Hans-*`、`zh-CHS`、`zh-SG`、`zh-MY`）依次尝试 GitCode、用户配置的 GitHub 镜像、预设镜像、GitHub；其他语言先尝试 GitHub、GitCode，再尝试备用镜像。所有公开清单来源失败后才访问现有 Workers 清单兜底。新发布的清单与分离签名都来自同一来源，签名无效、缺失或 tag 不符时拒绝该来源；未签名的旧清单仅允许从 GitHub 正式直连来源走兼容路径。清单请求限时 6 秒、最大 8 MiB；有效结果在进程内缓存 2 分钟并合并并发请求。清单必须匹配组件 ID、当前 ABI/RID/入口、应用版本要求、归档名称、正大小与 SHA-256，资产 URL 必须是当前 tag 对应的 GitHub 正式地址。

归档每个来源最多尝试 3 次：首次使用 4 分片并发，失败后改为单连接重试，并按 500/1000 ms 退避；用户取消会结束清单、重试等待、来源切换、下载、校验、解压与安装准备。每个来源有独立 partial 目录，缓存身份包含 tag、文件名、大小和 SHA-256。完整归档只有大小和 SHA-256 均通过后才进入已验证缓存。下载缓存与解压工作区位于所选模块目标的同卷私有兄弟目录，不进入活动模块或所有权清单。解压前估算目标卷空间，候选目录准备时再按实际大小校验空间。

下载页面显示当前阶段、来源和速度。事务提交开始前可以取消下载与准备；提交过程完成后，若取消阻止后续激活，则记录待激活目标，保留一致的事务供重启恢复。成功激活后的目录清理独立于 Runtime 激活；清理异常不释放已加载模块。安装失败且无兼容备份时，保留事务和诊断，下一次新候选完整准备后才能替换旧记录；目录迁移失败会校验并恢复原 `SourceRoot`。OCR 模型按 Provider 的资产契约同步：Paddle 以模型 bundle 为单位，RapidOCR 以带完整安装清单的 profile 为单位，Tesseract 按语言文件独立合并。损坏的旧资产不会覆盖完整目标；已加载 RapidOCR profile 持有租约期间禁止替换或删除。

远程版本检查只作为更新提示，不阻塞本地模块加载：ABI 兼容性由 `component.json` 的 `RuntimeAbiVersion` 硬性校验保证，本地模块通过目录、RID、ABI、入口程序集及本地完整性校验后加载显示。加载成功后异步拉取远端 manifest，仅在本地版本低于要求版本时通过 `ModuleVersionOutdated` 事件触发 `IInfoBarService` 警告提示用户更新；拉取失败或网络不可达时静默跳过，不影响已加载模块使用。Preview 构建不进行在线检查，主要支持选择本地模块目录或导入 `SmartBpModule.7z` / 旧 `SmartBpModule.zip`。

SmartBP 模块在线安装和手动导入支持 `.7z` 与旧 `.zip` 包，归档格式通过文件内容探测，不只依赖扩展名。运行时解压使用随应用发布的官方 x64 7-Zip（位于 `<AppBase>/Tools/7Zip/`），用户不需要单独安装 7-Zip。这只影响 SmartBP 模块包；`.bpui` / Designer v3 布局包导入导出行为不变。

当进程中已经加载过 SmartBP 模块时，在线更新或归档导入只完成下载、校验和解压暂存，不在当前进程替换程序集；页面主按钮切换为“重启应用”，同时设置全局重启状态。下次启动会在模块加载前完成替换。首次安装且进程尚未加载模块时仍可直接安装并加载，无需强制重启。

归档导入只接受不存在、空目录或有 SmartBP 所有权证据的目标；拒绝归属不明的非空目录。替换时不重命名或递归删除整个目标目录，而是把已校验的模块文件逐项写入，保留未知文件及 OCR、AI、CUDA 等用户资产。路径重叠、路径别名和 reparse point 会在操作前拒绝。清理旧模块或 pending 暂存目录时，只有所有权清单能证明目录中的每个非可变文件均归模块管理、且目录树没有 reparse point，才递归删除；旧版无清单目录保留以供用户处理。暂存使用应用管理的私有 GUID 目录，跨盘导入会复制完整文件后才发布 pending 标记。

设置页的目录迁移复用同一目标目录归属校验和逐文件写入规则，不从系统临时目录直接跨卷 `Directory.Move`。候选模块先复制到目标卷的私有暂存目录，校验通过后才发布事务与 pending 记录。下次启动按事务阶段恢复；目标暂时被占用或提交失败时保留候选及诊断信息，并继续尝试加载上次活动目录。事务 JSON、状态 JSON 和兼容旧版的 pending JSON 都通过同目录临时文件加原子替换写入，避免中断留下半份状态。目标中未知文件和托管资产会保留。单纯编辑路径不写状态或 pending；用户明确执行迁移、下载、导入或加载时才提交相应路径。

安装、更新、归档导入和目录迁移共用持久化事务记录 `SmartBpModuleTransaction.json`。记录包含操作 ID、操作类型、阶段、来源/目标/暂存/备份路径、候选版本、ABI、RID、内容指纹、激活尝试次数及错误与清理结果。事务先在目标卷准备并验证候选，再以同卷目录重命名提交；进程已加载模块时等待重启。阶段记录支持在下次启动时继续提交或回滚。新模块首次初始化失败时，若备份仍完整且兼容则恢复上次安装；目录迁移还校验原 `SourceRoot` 并优先恢复兼容源目录。没有可恢复安装时保留失败事务和诊断，允许下一次候选完整准备后替换事务记录，不会仅删除 JSON 或让失败事务永久阻塞重装。模块已成功激活后，备份清理与 Runtime 激活分离；未知文件进入终态保留，暂时性清理失败有限重试，不会把已可用模块报告为加载失败。

生命周期操作以操作 ID 记录开始、结束和失败阶段，并向页面暴露 `Running`、`Busy`、`PendingRestart`、`Ready`、`RepairRequired` 等状态；被拒绝请求有独立请求 ID 和结果，不覆盖实际操作进度；重复的同目录加载请求会合并为同一任务。管理器的 `SemaphoreSlim` 约束本进程内操作；宿主在正常运行、离线安装和 Runtime 验证入口中持有 `Global\neo-bpsys-wpf.SmartBpModuleLifecycle.v1`，Lite/Full 安装器及卸载器也使用同一跨进程互斥。它采用允许已登录用户、SYSTEM 和管理员访问的 ACL，Abandoned Mutex 视为获得锁；最多等待 120 秒，超时会中止并保留模块数据。该锁按机器全局串行，即使不同 Windows 账户使用不同模块目录，也不能同时运行应用或安装模块。托管资产目录由 `Resources/SmartBpManagedAssets.json` 集中定义；事务准备时将现有 OCR 模型、Tesseract 数据、AI 资源、识别日志及 CUDA/runtime 下载资产合并至候选目录。OCR 模型按子目录整体选择：完整模型不会被不完整模型覆盖，两个完整目录不根据修改时间推断兼容性，目录级选择后不再合并内部文件；并更新迁移后的 CUDA 安装路径记录。

CUDA 依赖管理按 Paddle 包声明的版本工作：现有显卡使用 CUDA 11.8/cuDNN 8.9.6.50，RTX 50 系列（sm120）使用 CUDA 12.9/cuDNN 9.10.2.21。安装、状态检测与启动 DLL 搜索都传递明确的目标包，不再用 11.8 的全局状态判断 12.9 是否就绪。未知版本组合直接报告包名与要求版本，不猜测替代版本。

优先复用系统依赖：从版本化的 CUDA_PATH_V11_8 / CUDA_PATH_V12_9、CUDA_PATH、CUDNN_PATH 和系统、用户、进程 PATH 中读取明确发布的绝对目录。CUDA DLL 组必须完整且 cudart 的实际 Win32 文件版本匹配；cuDNN DLL 组必须完整、版本一致、位于相同主次版本且不低于对应私有分发版本。NVIDIA cudart 的文件版本是 6.14.11.11080 / 6.14.11.12090，不能把它当成 Toolkit 的 11.8 / 12.9 比较。CUDA 与 cuDNN 可以位于不同目录；不满足条件的系统安装不会被改写，也不与私有 DLL 混装。

系统依赖不完整时，下载 NVIDIA 官方可再发行 ZIP，将 CUDA Runtime、cuBLAS、cuFFT、cuRAND、cuSOLVER、cuSPARSE、NVRTC、cuDNN，以及 CUDA 12.9 所需的 nvJitLink 解压到模块目录 Runtime/Paddle/Dependencies/{ProfileId}/native/。只提取所需 DLL 与许可证，不安装编译器、开发头文件或显卡驱动，不启动系统安装器、不提权、不改写系统或用户 PATH。NVIDIA 驱动仍须由 Windows 提供；私有部署仅隔离模块文件和当前应用进程的搜索路径，不是插件或原生库沙箱。

固定下载地址、大小、SHA-256 和 x64 DLL 白名单位于模块嵌入的 PaddleRuntime/PaddleCudaDependencies.json，来源为 NVIDIA CUDA 11.8.0 / 12.9.0 和 cuDNN 8.9.6 / 9.10.2 的 redistrib JSON。ZIP 缓存每次复用前校验大小与 SHA-256，只提取白名单 DLL 并保留许可证，拒绝路径穿越和重复 DLL。全部组件在临时目录完成校验后才替换正式目录；失败不覆盖现有目录，取消保留统一下载服务的断点续传文件。私有 install.json 只保存格式版本、依赖契约指纹及 DLL 相对名称和大小，读取时校验清单与文件，不补写缺失记录；因此目录迁移无需重写该记录。

CUDA 11.8 / 12.9 分别顺序处理 8 / 9 个归档，并非重复下载同一运行库。安装界面显示当前组件序号、名称和文件名，同时区分总下载进度与当前文件进度。总进度按固定清单大小加权，切换组件、校验和解压时不归零；已有归档在校验通过后计入已完成部分。需要先下载 Paddle runtime 时，为其保留前 10% 的进度，后续 NVIDIA 组件使用剩余区间。统一下载服务仍原样报告单文件进度，累计计算只在 CUDA 业务层进行。模块通过自己的 IPaddleCudaPrerequisiteProgressSource 发布一致的状态与组件快照，不改变宿主 Core 的状态 ABI。日志记录每个归档的序号、地址、缓存复用、实际校验差异及失败文件，便于区分组件切换与真正重下。

启动时只注册所选系统或私有依赖目录，不同时加入两套 CUDA；注册失败则保持 CPU。是否真正可用仍须在有 NVIDIA 显卡的机器上通过现有 Predictor probe 和实际 OCR 验证，虚拟机上的下载与安装逻辑验证不能替代 GPU 推理验证。

更新与目录迁移还保留用户下载的 `Runtime/Paddle/cuda`、`Runtime/Paddle/Dependencies`、`Runtime/Paddle/Downloads` 和 `PaddleRuntimeDownload`（含断点续传文件），不会覆盖归档自带的 `Runtime/Paddle/cpu`。显式目录迁移会在副本中更新 CUDA `install.json` 的 `NativeDirectory` 绝对路径，旧目录在新模块成功加载后才清理；不在读取安装记录时猜测或修补路径。CUDA 安装状态同时检查记录中的 native 目录、验证标记和必需 DLL，残留的 `install.json` 不代表依赖已安装。

模块下载完成但安装失败时保留已验证完整归档；重试时重新核对大小和 SHA-256 后复用。缓存位于所选目标同卷的私有兄弟目录，供重装使用。目录复制、归档哈希、重启替换及旧目录清理在后台执行，模块内容仍在 UI 线程创建。

CUDA/NVIDIA 安装服务在后台启动工作，包括缓存命中后的大文件哈希校验；Paddle runtime 下载也从后台启动。下载服务继续原样转发进度事件，CUDA ViewModel 以后台优先级的 100 ms DispatcherTimer 采样最新状态，避免每个分片回调都排队 UI 刷新；退出时停止计时器并解除订阅。

## SmartBpService 赛后数据流程

`AutoFillGameDataAsync` 的主流程：

1. 检查 OCR 模型是否已选择且已安装。
2. 检查 `IWindowCaptureService.IsCapturing`。
3. 通过窗口捕获服务读取当前帧。
4. 先对赛后表格 ROI 执行带边界框的 OCR；有效玩家行不足时再识别一次完整画面。数字缺失时先尝试整块数字网格识别，再进入单格补救。
5. 从“玩家 ID（角色名）”文本按 Y 坐标建立五个有效行；取角色文本右侧的数字和空值标记，按 X 坐标推断五个统计列，再按最近 Y 坐标归属。
6. 对整表 OCR 漏掉的数据格，按推断出的行列中心紧密裁剪小区域，并生成原图放大、CLAHE 对比度增强、Otsu 二值反色加粗三种变体。Paddle 模式下直接调用字符识别器而跳过文本位置检测，避免细窄数字 `1` 因没有检测框而消失；结果只有在多个变体一致，或单一变体置信度足够高时才并回整表重新解析。低置信度的干净 `1` 以及类似 `1r`、`1A` 的“数字加一个尾随噪声字符”都会触发排除底部表格线的窄中心裁剪识别，并检查中心高窄亮色笔画；它们和图像形态证据都不能各自单独回填，必须形成至少两份相互确认的证据。
7. 名称左侧的等级、天赋数字、徽章和其他残留文字不会参与名称、角色或数据列解析。
8. 将监管者字段直接写回 `CurrentGame.HunPlayer.Data`。
9. 将求生者数据按角色名匹配后写回 `CurrentGame.SurPlayerList`。

赛后识别的不同页面入口由服务统一防重复；任务固定使用点击时的捕获帧及对局上下文。预热和 OCR 在后台执行，弹窗、调试快照与数据回填在 UI Dispatcher 执行，避免 CPU 模式同样会触发的跨线程 WPF 异常；底层模型缺失提示也异步投递到 UI，并在自身内部处理弹窗异常。识别期间取消、切局或换边时不会继续写入旧结果。Paddle 模型切换的 Predictor 创建与推理、重建、释放使用同一把锁，防止原生生命周期竞争。每个赛后识别阶段写入常规日志，帮助定位无法由托管异常捕获的进程退出发生在预热、表格识别、数字补救还是数据回填阶段。

求生者匹配先做规范化精确匹配，再用 Jaro-Winkler 模糊匹配兜底，阈值当前为 `0.50`。

## BP 状态 OCR 识别流程

BP 状态识别和赛后数据 OCR 是两条不同流程。BP 识别先生成仅代表当前帧的 `SmartBpBusinessStateRecognitionResult`，再由统一 Reconciliation 读取主程序槽位状态并通过 `ICharacterSelectionService` 提交；SmartBP 不合并或持久化第二份 Ban/Pick 业务状态。

默认引擎是 PaddleOCR：

1. 从当前捕获帧裁剪 `phase_top` 和 planner 请求的内容区域。
2. 默认把裁剪图按纵向拼成无文字标签的 OCR contact sheet，只运行一次 PaddleOCR。
3. 读取 `PaddleOcrResult.Regions` 中的文本、置信度和 `RotatedRect`，转换为按 `CenterY`、`CenterX` 排序的文本行与轴对齐边界框。
4. 按 contact sheet 坐标把文本行映射回 `phase_top`、`left_top`、`right_top`、`left_bottom`、`right_bottom`。
5. 本地规则根据 `phase_top` 文本和左右侧 X 坐标判断阶段；非活动侧 `等待中` 不覆盖活动阶段。
6. 本地解析四个粗区域：`right_top -> banned_sur`、`left_top -> banned_hun`、`left_bottom -> picked_sur`、`right_bottom -> picked_hun`。
7. 角色名只从 `ISharedDataService.SurCharaDict` / `HunCharaDict` 匹配；无法明确解析的 OCR 文本只进入诊断，不会应用为角色。

`picked_sur` 的结构化解析先按 Y 坐标聚类，再选择角色行下方最近的有效玩家名称候选行；槽位覆盖数更高的下方天赋行不能替代该名称行。角色行提供四个明确角色或未选择锚点时，按实际角色中心确定 X 槽位，其他行的文字宽度、偏移不改变槽位。独立名称框直接按最近角色中心归槽，不追加 OCR；多个框争用同一槽位时留空，不把重复候选移到其他空槽。

只有名称框包含多个角色中心、且涉及的槽位没有其他名称候选时，才启动局部补识别。以相邻角色中心中点切分原始合并框，裁剪仅限该框的宽高；通过 `Mat.Clone()` 隔离父图像，不再额外加边或放大。调用当前 Provider 的 `RecognizeSingleText`：Paddle 直接运行字符识别器，不重复运行文本位置检测；其他 Provider 使用现有单文本接口，传入单行模式（Tesseract PSM 7）并关闭预处理变体。

补识别结果必须非空、无换行、不是未选择状态，且置信度为有限值并达到 0.90。各槽结果按 X 顺序拼回，经过 Unicode 兼容归一化、仅忽略空白后，必须与原始合并文本完全一致，才整组写入；不使用模糊匹配删除符号或放宽字符差异。任何一项失败、裁剪越界或原文不一致，整组名称保持空值，日志记录候选、置信度及拒绝原因，后续帧继续按同一规则识别。该规则也会保守拒绝与原始 OCR 错字不同的正确补识别结果，以减少串行和幻觉写入。合并文本只保留为原始诊断，不按字数或空格猜测拆分，不使用天赋文字补齐。角色锚点不足时不执行局部补识别，保留原有解析行为；选定名称行之后的附加行只记录诊断；没有解析上下文的旧物理行解析保持原有语义。

`UseOcrContactSheet = false` 时会逐区域 OCR，主要用于排查 contact sheet 映射问题。OCR 识别默认间隔较短；短时回看窗口由帧缓冲长度、OCR 周期、最低 OCR 周期和 `RecognitionTransitionLookBehindMilliseconds` 共同限定。

自动 BP 循环使用 `SmartBpRecognitionScene` 场景门禁。角色 BP 场景才允许生成和应用 Ban/Pick 操作；求生者/监管者天赋阶段只允许同步引导；大厅、规则、禁选顺序、转场不写入。区域选择、等待开始、加载和对局内会阻断当前帧的内容识别与新操作生成，并停止调度后续 tick；已经排队或正在应用的角色 BP 操作会继续完成，队列排空后才以 `SmartBpCharacterBpEnded` 正常完成 GameGuidance 和自动识别，不触发取消事件。区域选择不属于 MapBP 或角色 BP 识别范围。用户手动停止仍会立即取消当前识别。

PaddleOCR 模型、RapidOCR 模型和 Tesseract 语言文件统一经 `SmartBpParallelDownload` 适配到宿主 `IFileDownloadService`：文件按顺序处理，单个文件支持暂停、继续、取消后保留分片，以及由 `Downloader` 管理的 HTTP Range 续传；百分比和速度直接采用 `Downloader` 原生进度回调。服务端不支持 Range 时会安全地从头下载。瞬时网络错误最多重试 5 次。多个安装资源仍按顺序处理，避免同时下载模型造成网络、内存与磁盘争抢。

当前不识别 MapBP，不识别天赋结果，不直接修改 `CurrentGame`。

### 自动识别循环全流程

BP 状态自动识别的完整循环由 `SmartBpAutoRecognitionCoordinator` 协调。业务状态只存在于主程序；一次 tick 的 OCR 结果只代表当前帧：

```text
捕获帧
  ├─ 高频轻量采样 → SmartBpFrameRingBuffer（有界、绑定 Game Guid + GameProgress）
  ├─ OCR TopCenterStatus / TopLeftStatus → 生命周期和结束门禁
  ├─ OCR PhaseTop → 得到本帧权威 phase
  ├─ 当前 phase 确认后识别四类角色槽位
  │    └─ SmartBpOcrRegionParser → 固定几何槽位、名称解析、置信度和安全元数据
  ├─ SmartBpSceneGateService → 决定本帧能否处理角色
  ├─ SmartBpCatchUpTriggerEvaluator
  │    ├─ 值比较 Action + 规范化 Indexes
  │    └─ 仅在位置不一致、前置 Pending 槽位洞或 Pending 目标槽已有新角色证据时触发
  ├─ 触发落后追赶时 SmartBpHistoricalFrameReviewService
  │    ├─ 默认只看目标之前 2 个工作流步骤，每步最多 1 张代表帧
  │    ├─ Phase/Action 必须和所补步骤严格对齐
  │    └─ 只补 Pending 且当前帧未明确选择的历史角色证据
  └─ SmartBpReconciliationService
       ├─ IGameGuidanceService.GetRuntimeSnapshot() → 工作流 Action/Indexes
       ├─ ICharacterSelectionService.GetCurrentBpSlotCommitState() → 主程序槽位真值
       ├─ SmartBpCandidateOperationBuilder → 当前帧安全候选
       ├─ ICharacterSelectionService → 角色或明确空操作提交
       └─ IGameGuidanceService → 自动逐步追赶或手动直接定位
```

### 场景门禁详解

`SmartBpSceneGateService.Classify()` 根据识别到的 phase 文本、业务状态和原始引擎响应，将当前画面分为以下场景：

| 场景 | 枚举值 | 角色操作 | 引导同步 | 暂停循环 | 触发条件 |
| --- | --- | --- | --- | --- | --- |
| 角色 BP | `CharacterBp` | 允许 | 允许 | 否 | 检测到屏蔽/选择/角色选择中等文本 |
| 求生者天赋 | `SurvivorTalent` | 允许补齐仍可见槽位 | 允许 | 否 | 检测到"求生者天赋特质调整" |
| 监管者天赋 | `HunterTalent` | 允许补齐仍可见槽位 | 允许 | 否 | 检测到"监管者天赋特质调整"/"监管者选择天赋中" |
| 天赋已锁定 | `TalentLocked` | 禁止 | 允许 | 是 | 检测到"天赋已锁定" |
| 区域选择-求生者 | `AreaSelectionSurvivor` | 禁止 | 禁止 | 是 | 检测到"求生者选择区域中" |
| 区域选择-监管者 | `AreaSelectionHunter` | 禁止 | 禁止 | 是 | 检测到"监管者选择区域中" |
| 等待开始 | `WaitingGameStart` | 禁止 | 禁止 | 是 | 检测到"等待游戏开始" |
| 加载中 | `Loading` | 禁止 | 禁止 | 是 | 检测到"加载中"/"正在加载" |
| 对局中 | `InGame` | 禁止 | 禁止 | 是 | 检测到对局内 HUD 文本 |
| 大厅 | `Lobby` | 禁止 | 禁止 | 否 | 检测到"大厅" |
| 规则设置 | `RulesDialog` | 禁止 | 禁止 | 否 | 检测到"规则设置" |
| 禁选顺序 | `BanPickOrderDialog` | 禁止 | 禁止 | 否 | 检测到"查看禁选顺序"/"选择禁用数量" |
| 转场 | `Transition` | 禁止 | 禁止 | 否 | 检测到"开始案件还原"/"阵容选择中"等 |

### 自动逐步追赶与手动强制同步

两种行为共享 `SmartBpReconciliationService` 和主程序槽位真值，但执行语义不同，禁止混用。

#### 自动逐步追赶

自动追赶用当前帧 phase 确定 Action 类别，用 `IGameGuidanceService.GetRuntimeSnapshot()` 中每个步骤的 `Indexes` 区分同一 Action 的多次出现，并将当前帧已识别槽位与主程序已提交槽位合并判断。`SmartBpWorkflowPosition` 对 `Action + 排序去重后的 Indexes` 实现值相等；相同 Action 但槽位集合不同仍然是不相等的位置。仅识别到前一组槽位刚刚选满时不会擅自跳到同 Action 的下一组；必须识别到下一组的槽位证据，或由两次同 Action 之间的其他业务步骤已经完成来证明阶段确实越过。例如画面为第二次 `PickSur` 且已经识别到求生者槽位 2，而引导尚未开始时，目标是 `PickSur[2]`，追赶顺序必须是：

```text
BanSur[0,1] → PickSur[0,1] → BanSur[2] → PickSur[2]
```

具体约束如下：

1. 先执行廉价触发判定。只有以下任一条件成立才安排 Reconciliation：Guidance 尚未启动但允许自动同步；当前 `Action + Indexes` 与槽位推导目标不同；目标之前仍有 `Pending` 业务步骤；`Pending` 或 `CommittedEmpty` 槽位已有新的安全 `Selected` 证据；或 `DistributeChara` 有安全的分配证据需要恢复/交换。全部不成立时本 Tick 不调用 Reconciliation，也不调度历史 OCR。宿主槽位已经写入只表示该业务操作已提交，不能单独证明画面已进入同 Action 的下一组槽位。
2. 引导未启动或没有有效当前步骤时，调用 `StartGuidance()` 进入工作流首步。
3. 只有引导未超过槽位推导目标，且位置不一致或目标之前存在 Pending 槽位洞时才回看。`OcrBackfillLookBehindSteps` 默认 2，表示只考虑目标之前两个工作流步骤；每个待补步骤最多选择一张当前对局上下文中的历史代表帧，并只请求 Phase 加该 Action 对应的一个角色区域，避免旧实现每 Tick 最多 16 次四区域完整 OCR。引导已经在目标之后时，本轮优先依据当前帧决定等待或纠偏，不额外用历史 OCR 放大回跳判断。
4. 历史帧识别出的 Phase 必须映射为被补步骤的同一 Action，否则整帧拒绝。回看结果采用“补充合并”：宿主必须仍为 `Pending` 或 `CommittedEmpty`，当前帧已有明确角色时禁止覆盖，历史 Empty 不补入，也不把某槽候选顺延到相邻槽位。当前帧已经给出安全角色时直接进入 Reconciliation，不再额外调度历史 OCR。
5. 每次只处理当前 Guidance 步骤的 `Indexes`，且只写主程序中的可补槽位。安全角色允许把同槽 `Pending` 或 `CommittedEmpty` 升级为 `CommittedCharacter`，但绝不覆盖已有 `CommittedCharacter`。若 Guidance 已经越过该槽，安全角色以 `AutomaticSupplement` 模式补入同一固定槽位，仍播放正常角色动画，但补入本身不移动 Guidance。回看角色和当前帧角色进入同一候选校验与正常业务服务，不存在直接改集合的强行填入。
6. 普通 Ban/Pick 严格按视觉槽位 Index 写入。一个多槽 Ban 步骤中，若较早槽位具有明确、安全的 Empty 证据，且同一步骤更后槽位已经明确选择角色，则该空洞可提交为 `CommittedEmpty`；没有后续选择证明的当前/未来“未选择”仍保持 `Pending`。`CommittedEmpty` 会保留为空，除非同一固定槽位后来出现安全、明确的角色证据；这种证据只升级该空槽，不会移动角色或覆盖其他槽位。
7. 角色写入使用 `CurrentStep` 模式，向 `ICharacterSelectionService` 传 `playAnimation=true`；这就是识别选角应出现入场动画的路径。
8. 写入后重新读取 `BpSlotCommitState`。当前业务步骤仍未完成时立即停止，不能跨越。
9. 当前步骤完成且尚未到目标时，只调用一次 `NextStepAsync()`；循环逐步执行，自动路径禁止 `MoveToStepAsync()` 跳步。目标定位遵循“当前槽位证据 → 已完成的跨 Action 前置步骤 → 原地等待”的优先级：例如 `PickSur[0,1]` 已出现但 `BanSur[2]` 仍为 `Pending` 时，不能仅因 `PickSur[2]` 为空而前进；只有画面真正识别到槽位 2，才能据此证明中间 Ban 可能为空，并按 `BanSur[2] → PickSur[2]` 逐步追上。若中间 Ban 已由宿主确认完成，则停在 `PickSur[2]` 等待其角色出现，不回退。
10. 原地等待的优先级高于自动回退。同一 Action 的相邻出现即使 Indexes 不同，也不会自动回跳；较早 `CommittedEmpty` 槽位出现角色时只做同槽补充。只有 Guidance 至少领先槽位目标两个工作流步骤、当前 Action 已与目标 Action 不同，且目标槽位存在安全 `Selected` 强证据时，才认为引导明显超前。此时逐次调用 `PrevStepAsync()` 回到最早未满足的前置步骤，再按正常 `NextStepAsync()` 走到画面目标；仍禁止直接定位。

回看只服务真正触发的自动落后追赶。`OcrBackfillLookBehindSteps`、`RecognitionTransitionLookBehindMilliseconds`、`RecognitionTransitionReplayMinimumConfidence` 保留在高级参数中，默认分别为 2、800ms、0.95。切换捕获源会清空缓冲，对局 Guid 或进度不匹配的帧不会被读取。手动强制同步始终只使用用户触发时的当前帧，不读取回看结果。

#### 手动强制同步

强制同步由用户显式触发，对当前捕获帧执行一次独立、完整的四区域 OCR，不读写 SmartBP 累计业务状态：

1. 将本帧明确识别到的四类角色槽位直接通过 `ICharacterSelectionService` 写入主程序。
2. 角色选择、交换操作仍传 `playAnimation=false`，先立即提交主程序状态。整次手动同步通过角色展示队列的显式批量入口压缩动画：丢弃积压的中间交换，仅对前台展示值与最终状态不同的槽位运行既有选角 ExitGraph 和 EnterGraph；纯换位也按两个槽位的选角动画显示。自动追赶仍按正常角色动画入队。
3. 当前或未来的“未选择”保持 `Pending`；仅目标步骤之前的明确 Empty 可提交为空，避免把尚未选择的后续槽位误判为空操作。
4. 角色写入后重新读取主程序槽位状态，在当前 phase 对应的同 Action 步骤中寻找最早未完成步骤。例如已选 2 名求生者、已 Ban 3 名求生者、已 Ban 2 名监管者，phase 为 `BanSur`，目标就是 `BanSur[3]`。
5. Guidance 对齐可直接调用 `MoveToStepAsync()`，不播放逐步追赶过程。角色同步和 Guidance 对齐分别返回结果；phase 无法解析时，明确角色仍保留在主程序中，Guidance 原位保持。

这里的“完整四区域 OCR”同时约束请求层与解析层。强制同步固定请求 `banned_sur`、`banned_hun`、`picked_sur`、`picked_hun`，并使用 `GlobalSnapshot` 字段解析上下文；当前 phase 和当前 Guidance Action 只参与最后的步骤定位，不得把非当前 Action 的区域过滤掉，也不得改变这些区域的行语义。例如当前画面为 `BanSur` 时，左下角已经可见的求生者选择仍按角色行/选手 ID 行解析，天赋或附加行只作为噪声忽略，然后与另外三个区域一起对账。只有本帧确实为 `Unknown` 的槽位才保持主程序原值。

旧的 `SmartBpRecognitionStateStore`、启发式进度评分、`WorkflowBackfill`、`TransitionReplay`、操作 ledger 和 `FreeFullSync` 自动模式均已移除，不存在隐藏 fallback。

在角色分配画面中，视觉槽位永远不直接当作内部 Pick 槽位覆盖 `SurPlayerList`。进入 `DistributeChara` 后采用唯一的“空位补充”例外：任一当前帧高置信、安全、名称唯一的角色证据，只要主程序尚未持有该角色且仍有空求生者槽，就依画面顺序填入第一个空槽，不要求四个分配槽全部齐全；之后只有具备安全玩家 ID 匹配的证据才按玩家身份交换到固定内部玩家位。普通 Ban/Pick 不使用这个策略，仍严格按原视觉槽位 Index。重复角色、低置信角色、无空位或玩家 ID 冲突都保持原状态。

### OCR Provider

SmartBP 支持三种相互独立的 OCR Provider。每次请求按用户首选 Provider 排序，首选未启用、模型/Runtime 未就绪或识别抛错时，尝试其他已启用且就绪的 Provider；回退不会改写用户首选设置，也不会把结果拼成跨 Provider ensemble。成功识别时记录实际 Provider，BP 调试诊断包含首选、实际 Provider 和是否发生回退。失败 Provider 进入短时冷却，同一故障状态只记录一次，避免逐帧重复错误。

| Provider | 接口 | 适用场景 | 依赖 |
| --- | --- | --- | --- |
| PaddleOCR | `PaddleOcrProvider : IOcrProvider` | 默认引擎，BP 状态识别 + 赛后数据回填 | PaddleInference 原生库 + det/cls/rec 模型 |
| Tesseract | `TesseractOcrProvider : IOcrProvider` | 可选引擎，手动切换 | Tesseract 原生库 + `traineddata` 语言文件 |
| RapidOCR | `RapidOcrNetProvider : IOcrProvider` | 可选引擎，手动切换 | RapidOcrNet + 托管中文 det/cls/rec/dict |

`SmartBpOcrProviderSelector` 根据 `SmartBpRecognitionSettings.OcrProviderMode` 固定首选 Provider 并产生回退顺序。Provider 和 native 引擎按需初始化；一个 Provider 的构造或 native 初始化失败会记录状态，不阻断模块或其他 Provider。Paddle 的 Predictor 创建、识别、模型切换和释放由同一运行锁串行。Tesseract 首次就绪检查会在需要时初始化本地引擎以验证 native 库和语言数据。RapidOCR 持有活动模型租约，profile 在 ONNX 会话释放前不能删除或替换。Tesseract 的 `traineddata` 通过 `ITesseractDataAssetManager` 管理。RapidOCR 资产由 `IRapidOcrModelAssetManager` 下载到 `{SmartBpModuleRoot}\OCRModels\RapidOCR\Models\{profileId}`；只有选中 profile 的 det、cls、rec、dict 完整、匹配 SHA-256 清单且 RapidOcrNet 能初始化时才为 ready，不隐式使用包内拉丁模型。

RapidOCR manifest 预置中、日、英三个官方组合。检测、分类、识别模型和匹配字典的完整 ModelScope URL 摘自 RapidOCR 官方 `python/rapidocr/default_models.yaml`，不在代码中推导或拼接；四个资产都要求 SHA-256。下载经 `SmartBpParallelDownload` 复用统一服务的暂停、续传、重试和取消能力；在私有 profile 暂存目录校验完整后，按同卷目录换名提交并保留失败恢复所需的旧目录。安装清单记录实际文件名、大小和 SHA-256；ONNX 会话持有期间，安装/删除该 profile 会被拒绝。

每次安装会在 profile 目录写入 `.smartbp-install.json`，记录 profile、上游版本、内置 manifest 指纹和实际安装文件摘要。普通状态刷新比较安装记录与当前内置 manifest；版本或任一资产 URL、文件名、SHA-256、转换声明变化时提示更新。创建 ONNX 会话前会复核新格式安装清单中的文件大小和 SHA-256。“检查模型更新”还会通过统一下载器临时读取 RapidOCR 官方 `default_models.yaml`，按当前识别模型的官方 ONNX URL 比较上游版本。若官方版本已领先内置 manifest，UI 会要求先更新 SmartBP 模块，不会把旧模型误标为可安装更新。旧版安装没有文件摘要清单时仍按四个文件完整性检查继续使用，并提示更新。

Paddle OCR 模型按一个完整 bundle 安装：det/cls/rec 归档和所需字典先写入独立暂存目录，检查每个推理组件后生成实际文件 SHA-256 清单，再在模型锁内提交目录。下载、解压、校验或提交失败时保留旧模型；如果旧模型正在作为活动 Predictor 使用，则拒绝覆盖，直到 Predictor 释放。Tesseract 每个语言文件独立安装：下载到语言专用暂存目录，检查文件长度并实际创建 Tesseract Engine 验证 native Runtime 与 traineddata，之后才原子替换目标语言，其他语言文件和配置不受影响。

RapidOCR 与其他 OCR Provider 没有资产依赖关系。SmartBP 自动识别按首选及就绪顺序选用一个 Provider 读取当前请求的文字与坐标；本地解释器负责当前帧证据，`CharacterSelectionService` 和主程序槽位提交状态负责业务语义，场景门禁与 Reconciliation 负责安全应用。

### 旧 AI 字段兼容

SmartBP 自动识别曾提供 Pure AI、AI+OCR、AI+AI OCR、业务 AI 融合和 AI OCR transcript 方案。这些路径及其对应的 Llama 服务器、Qwen 模型、融合模式、结构化输出、运行时更新检查等设置字段、相关枚举（`SmartBpRecognitionEngine` / `SmartBpRecognitionStrategy` / `AiStructuredOutputMode` / `SmartBpHybridFusionMode` 等）、守卫方法（`IsGameDataAiRecognitionSelected()`）和 UI 文本（`SmartBpGameDataAiRecognitionNotImplemented` 等）已彻底从代码库中删除。开发阶段无需向后兼容，不再保留任何旧配置 JSON 兼容代码。

### 识别设置总览

`SmartBpRecognitionSettings`（持久化到 `%APPDATA%\neo-bpsys-wpf\SmartBp\RecognitionSettings.json`）包含以下关键配置组：

| 配置组 | 关键字段 | 默认值 |
| --- | --- | --- |
| OCR BP | `EnableOcrBpRecognition`, `UseOcrContactSheet`, `OcrRecognitionIntervalMs` | true / true / 3000ms |
| OCR Provider | `SelectedOcrProviderMode`, `OcrProviderMode` | `Paddle` |
| Tesseract | `EnableTesseractOcr`, `TesseractLanguages`, `TesseractDefaultPsm` | true / "chi_sim+eng" / 6 |
| RapidOCR 模型 | `SelectedRapidOcrModelId` | "ppocr-v5-zh-mobile" |
| RapidOCR 推理 | `RapidOcrPadding`, `RapidOcrMaxSideLen`, `RapidOcrBoxScoreThreshold`, `RapidOcrBoxThreshold`, `RapidOcrUnclipRatio`, `RapidOcrUseAngleClassifier`, `RapidOcrUsePreprocessingVariants` | 0 / 1024 / 0.5 / 0.3 / 1.6 / true / false |
| 循环控制 | `RecognitionIntervalMs`, `OcrRecognitionIntervalMs` | 1200ms / 3000ms |
| 自动应用 | `EnableAutoApplyRecognition`, `EnableAutoGuidanceSync` | false / false |
| 稳定确认 | `RequiredStableSnapshots` | 1 |
| 图像编码 | `PhaseCropMaxImageWidth`, `ContentCropMaxImageWidth` | 640 / 768 |
| 有界采样与回看 | `RecognitionFrameBufferMilliseconds`, `RecognitionSamplingIntervalMilliseconds`, `OcrBackfillLookBehindSteps`, `RecognitionTransitionLookBehindMilliseconds`, `RecognitionTransitionReplayMinimumConfidence` | 1500ms / 150ms / 2 步 / 800ms / 0.95 |

## 区域配置

### 全流程 BP 识别粗区域配置（Recognition Layout）

用于 BP 状态识别，定义 5 个粗裁剪区域：

```text
%APPDATA%\neo-bpsys-wpf\SmartBp\BpRecognitionLayoutProfile.json
```

| 区域 ID | 枚举值 | 画面对应位置 | 识别内容 |
| --- | --- | --- | --- |
| `phase_top` | `PhaseTop` | 顶部操作栏 | BP 阶段文本（屏蔽/选择/天赋等） |
| `top_left_status` | `TopLeftStatus` | 画面绝对左上角 | 角色 BP 结束后的区域选择和等待开始标题；默认 16:9 区域为 `(0, 0, 0.36, 0.11)` |
| `left_top` | `LeftTop` | 左上角 | 监管者 Ban 位 |
| `right_top` | `RightTop` | 右上角 | 求生者 Ban 位 |
| `left_bottom` | `LeftBottom` | 左下角 | 求生者 Pick 位 |
| `right_bottom` | `RightBottom` | 右下角 | 监管者 Pick 位 |

默认配置来自 SmartBP 模块 `Resources` 中的 `BpRecognitionLayoutProfile.json`。用户可通过 `RegionEditorWindow` 在当前捕获帧或内置测试图上可视化调整六个粗区域（包括 `TopLeftStatus`）。保存后的同一份用户 profile 同时供编辑器预览和本地 OCR 状态检测读取。

自动循环会先 OCR `TopCenterStatus` / `TopLeftStatus`。本地规则以“求生者选择区域中”“监管者选择区域中”“等待游戏开始”三个标题为强锚点，并使用关键词与编辑距离容忍少量 OCR 错字；“剩余…秒”和“前往【…】”只作为辅助证据。命中后设置 post-BP latch，并在任何角色内容区域识别和字段合并前进入排空队列停止流程。

## 图像预处理

赛后数据回填先对内置表格 ROI 执行一次可返回文本边界框的 OCR；名称行不足时才完整扫描捕获帧。解析器以 `玩家名（角色名）` 文本建立有效行，按 Y 坐标排序；再取角色文本右侧、且位于玩家行纵向范围内的数字/空值标记，按 X 坐标建立五列初始分组，用各组实际中心的中位数修正非等宽列，并按行内文字中心的中位数定位数据行。纵向范围由首行名称上边界和末行名称下方的实际行距确定，范围外的标题、角标及底部按钮数字不参与列中心计算。名称左侧的等级、天赋数字不会进入数据列，也不会参与玩家或角色解析。

建立几何布局后，对每个数据格切片复核，包括已经识别出数字或横杠的格子。切片大小取自本帧列距、行距和数字字高；图像前景定位排除分隔线，保留完整笔画及字符模型所需的留白，避免固定像素裁剪截断数字。局部图像固定来自当前显式选择的 OCR Provider，不会静默切换引擎；Paddle 使用不经过检测器的单区域字符识别，其他 Provider 使用各自的单文本区域模式。只有达到接受条件的数字才替换同格旧证据，改判已有数字还须至少两个变体支持；多变体投票也要求至少一份干净数字达到最低置信度。居中的短横杠只确认空值，不能独立推翻已有数字，也不会转换为零。

复核后仍缺失的数据格才进入数字网格二次 OCR 和渐进式单格补识别。每个变体的原始文本、规范化数字、置信度、投票数、切片范围及最终接受/拒绝结果都会写入统一识别日志窗口；性能汇总分别记录切片复核、网格扫描和单格补识别的耗时及调用数。

## 调试点

### 赛后数据 OCR

1. OCR 不工作先看是否已下载并切换模型。
2. 捕获不到数据先看窗口捕获服务是否处于 capturing。
3. 查看全流程 BP 调试选项中的赛后调试表格和统一识别日志窗口：其中列出 OCR 原始文本、边界框、行聚类、列归属、被排除的名称列文本，以及 `cell verification accepted/rejected` 切片复核和 `numeric fallback candidate/accepted/rejected` 补识别结果。
4. 角色匹配失败时看日志中的 `SmartBp Match failed` 和 OCR 原始名称。

### BP 状态识别

1. 自动识别不工作先检查 `EnableOcrBpRecognition`、捕获状态以及自动应用/Guidance 同步开关
2. 场景门禁阻断写入时查看 `SmartBpSceneGateResult` 的 `Reason` 字段
3. OCR contact sheet 映射异常时，可设置 `UseOcrContactSheet = false` 逐区域识别排查
4. 角色解析失败时查看日志中的 `ocr-match` 诊断行，包含 `raw`、`result`、`matchMode`、`score` 等信息
5. 可开启 `ISmartBpDebugLog.IsEnabled`，在 SmartBP 页面 UI 中查看当前帧 OCR、历史回看、槽位对账、逐步追赶和强制同步诊断
6. 追赶问题重点查看 `Historical review supplemented`、`merge_mode=supplement-only`、`Guided catch-up target`、逐步 `advanced one step` 和 `earliest incomplete step`；强制同步问题查看 `playAnimation=false` 与最终目标 Action/Indexes

### 通用

1. 模块加载失败时检查 `SmartBpModuleState.json` 中的 `ModuleRoot` 路径和 `component.json` 校验结果
2. 原生依赖缺失时确认 `runtimes/win-x64/native/` 目录结构完整
3. OCR 推理失败重建可通过日志 `OCR run failed, trying to rebuild OCR predictor and retry once.` 确认

### 常见日志关键词

| 关键词 | 含义 |
| --- | --- |
| `SmartBp AutoFill skipped: OCR model is not ready.` | 未选择或未安装 OCR 模型 |
| `SmartBp AutoFill skipped: capture is not running.` | 窗口捕获未启动 |
| `SmartBp OCR Survivor` / `SmartBp OCR Hunter` | 行识别结果和原始 OCR 文本 |
| `cell verification accepted/rejected` | 数据格切片复核的旧值、候选、裁剪范围和投票结果 |
| `post-game OCR summary` | 赛后 OCR 各阶段耗时、调用数和缺失格数 |
| `SmartBp Match success` | 求生者角色匹配成功，含 exact/fuzzy 模式 |
| `SmartBp Match failed` | 识别角色无法映射到当前对局求生者 |
| `OCR run failed, trying to rebuild OCR predictor and retry once.` | PaddleOCR 推理失败，正在重建后重试 |
| `OCR contact sheet: regions=[...]` | contact sheet 拼接信息，含区域列表和 unmapped 行数 |
| `phase line:` / `ocr-match` | BP 阶段文本行和 OCR 角色匹配诊断 |
| `OCR provider selected:` | 当前活跃的 OCR Provider |
| `Frame sequence N:` | 自动识别 tick 的帧序号和请求字段 |

## 关键数据模型速查

### 识别结果模型

| 模型 | 用途 |
| --- | --- |
| `SmartBpPhaseRecognitionResult` | 阶段识别结果（仅 `Phase` 字段） |
| `SmartBpBusinessStateRecognitionResult` | 合并后的业务状态（banned_sur/hun + picked_sur/hun） |
| `SmartBpFocusedBusinessExtractionResult` | 单个粗区域的业务提取结果 |
| `SmartBpSnapshotDeltaResult` | 增量识别 delta（仅含请求字段的更新） |
| `SmartBpSnapshotFieldUpdate` | 单个字段更新（banned_sur/banned_hun/picked_sur/picked_hun） |
| `SmartBpOcrRecognitionResult` | OCR BP 识别完整结果（阶段 + 业务状态 + 区域文本 + 诊断） |
| `SmartBpAutoRecognitionTickResult` | 一次自动识别 tick 的完整结果 |

### 槽位证据与宿主状态模型

| 模型 | 用途 |
| --- | --- |
| `SmartBpRecognizedCharacterSlot` | 单个角色槽位（含识别置信度、自动应用安全标记） |
| `SmartBpRecognizedPlayerCharacterSlot` | 绑定玩家 ID 的角色槽位（继承 `SmartBpRecognizedCharacterSlot`） |
| `SmartBpNormalizedCharacter` | 规范化角色解析结果（原始名 → 标准名 → 匹配模式） |
| `BpSlotCommitStateSnapshot` | 主程序权威槽位状态，区分 Pending / CommittedEmpty / CommittedCharacter |

### 操作与对账模型

| 模型 | 用途 |
| --- | --- |
| `SmartBpDetectedOperation` | 检测到的候选操作（Ban/Pick/Swap + 关联的 GameGuidance 步骤） |
| `SmartBpGuidanceSyncResult` | 引导同步结果（是否变更、是否接受、目标步骤） |
| `SmartBpReconciliationResult` | 角色、明确空操作与 Guidance 三部分独立结果 |

## 文件路径速查

| 路径 | 内容 |
| --- | --- |
| `%APPDATA%\neo-bpsys-wpf\SmartBpModuleState.json` | 模块安装状态（ModuleRoot 路径） |
| `%APPDATA%\neo-bpsys-wpf\SmartBp\BpRecognitionLayoutProfile.json` | BP 识别粗区域配置 |
| `%APPDATA%\neo-bpsys-wpf\SmartBp\RecognitionSettings.json` | 识别引擎设置 |
| `{SmartBpModuleRoot}\OCRModels\{modelKey}\` | PaddleOCR 模型文件（det/cls/rec） |
| `{SmartBpModuleRoot}\OCRModels\Tesseract\tessdata\` | Tesseract traineddata 语言文件 |
| `{SmartBpModuleRoot}\Resources\` | 内置默认配置、prompt、测试帧等资源 |
