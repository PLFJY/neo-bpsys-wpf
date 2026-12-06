# 设置、路径与用户数据

共享比赛状态见 [shared-data-and-state.md](../architecture/shared-data-and-state.md)。资源、字体、本地化和默认布局文件见 [resources-localization-and-assets.md](resources-localization-and-assets.md)。

源码入口：[AppConstants](../../neo-bpsys-wpf.Core/AppConstants.cs)、[Settings](../../neo-bpsys-wpf.Core/Models/Settings.cs)、[SettingsHostService](../../neo-bpsys-wpf/Services/SettingsHostService.cs)。

## AppConstants 路径

| 常量 | 路径 |
| --- | --- |
| `AppDataPath` | `%APPDATA%\neo-bpsys-wpf` |
| `AppOutputPath` | `%USERPROFILE%\Documents\neo-bpsys-wpf` |
| `ConfigFilePath` | `%APPDATA%\neo-bpsys-wpf\Config.json` |
| `AppTempPath` | `%TEMP%\neo-bpsys-wpf` |
| `FrontedLayoutsPath` | `%APPDATA%\neo-bpsys-wpf\FrontedLayouts`（保留路径常量，普通 runtime 不读写） |
| `FrontedLayoutPackagesPath` | `%APPDATA%\neo-bpsys-wpf\FrontedLayoutPackages` |
| `FrontedLayoutLocalPackagePath` | `%APPDATA%\neo-bpsys-wpf\FrontedLayoutPackages\local` |
| `FrontedLayoutLocalImagesPath` | `%APPDATA%\neo-bpsys-wpf\FrontedLayoutPackages\local\resources\images` |
| `FrontedLayoutLocalFontsPath` | `%APPDATA%\neo-bpsys-wpf\FrontedLayoutPackages\local\resources\fonts` |
| `LogPath` | `%APPDATA%\neo-bpsys-wpf\Log` |
| `ResourcesPath` | `{AppBaseDirectory}\Resources` |
| `PluginPath` | `%APPDATA%\neo-bpsys-wpf\Plugins` |
| `BuiltInPluginPath` | `{AppBaseDirectory}\Plugins` |
| `PluginConfigsPath` | `%APPDATA%\neo-bpsys-wpf\PluginConfigs` |
| `PluginMarketCachePath` | `%APPDATA%\neo-bpsys-wpf\Cache\PluginMarket`（[目录缓存](../plugin/plugin-market.md#目录本地缓存与刷新)） |

用户可修改或运行时生成的状态主要在 AppData、Documents 输出目录和 Temp 中。安装目录下的 `Resources` 和内置插件通常来自构建/发布产物。

## Settings 顶层字段

| 字段 | 说明 |
| --- | --- |
| `Version` | 主设置配置版本；当前为 `3`，缺失或 `null` 表示 legacy 配置 |
| `ShowAfterUpdateTip` | 更新后提示是否显示 |
| `IsRecordGlobalBan` | 是否记录全局 Ban |
| `OcrModelKey` | 当前 OCR 模型键 |
| `GhProxyMirror` | GitHub 镜像前缀 |
| `PluginMarketSource` | 插件市场索引源 |
| `IsFindPreRelease` | 是否查找预发布版本，Beta 构建默认 true |
| `LogLevel` | 正式构建的 `FileLoggerProvider` 动态日志级别，默认 `Warning`；Debug 与 Preview 构建固定为 `Information`，设置页不可修改 |
| `Language` | `System` 或具体语言枚举 |
| `CultureInfo` | 由 `Language` 推导，JSON 忽略 |

active `Settings.cs` 不再包含旧前台窗口设置。旧 `BpWindowSettings`、`CutSceneWindowSettings`、`ScoreWindowSettings`、`GameDataWindowSettings`、`WidgetsWindowSettings` 只由 legacy DTO 在迁移 / `.bpui` 转换流程读取。

启动加载 `Config.json` 时会先检查 raw JSON root：`Version` 缺失或为 `null` 时按 legacy 配置处理，先备份为 `Config.json.v2.backup` 或带时间戳的同类文件。启动迁移会把旧前台窗口设置转换为 `FrontedLayoutPackages/converted-v2-{hash}/` 普通 Designer v3 包，激活该包，然后写回干净的 `Version = 3` Settings。迁移后的主设置不再包含旧前台窗口字段。

## 前台配置归属

活动 Settings 不再保存各前台窗口的图片、TextSettings、尺寸和透明度。它们属于 FrontedWindowConfig.WindowSettings / CanvasSettings / ControlLayout；旧 BpWindowSettings 等 DTO 仅供显式迁移。旧 TextSettings 的颜色、字体、字重和序列化泄漏见[迁移规则](../frontend/legacy-fronted-layout-migration.md)。

SettingsHostService.SaveConfigAsync 仍会将 AppData 实际路径替换为 %APPDATA%。无参数重置保存应用默认设置，不改变活动布局包；旧窗口级重置/迁移入口是 Obsolete 空壳，不应据旧 UI 说明删除用户图片。

## 其他用户数据

| 数据 | 路径 | 说明 |
| --- | --- | --- |
| v3 活动用户包布局 | `%APPDATA%\neo-bpsys-wpf\FrontedLayoutPackages\{PackageId}\FrontedLayouts\...` | 普通读写目标 |
| v3 内置默认布局 | `{AppBaseDirectory}\Resources\FrontedLayouts\{WindowTypeName}.json` | 应用内置布局（只读） |
| v3 布局包根目录 | `%APPDATA%\neo-bpsys-wpf\FrontedLayoutPackages\` |
| v3 editor-local 资源 | `%APPDATA%\neo-bpsys-wpf\FrontedLayoutPackages\local\` |
| v3 已安装布局包 | `%APPDATA%\neo-bpsys-wpf\FrontedLayoutPackages\{PackageId}\` |
| v3 活动包状态 | `%APPDATA%\neo-bpsys-wpf\FrontedLayoutPackages\active-package.json` |
| SmartBP 模块状态（活动目录、首选目录、待激活目录、最近成功安装） | `%APPDATA%\neo-bpsys-wpf\SmartBpModuleState.json` |
| SmartBP 安装/迁移事务与恢复阶段 | `%APPDATA%\neo-bpsys-wpf\SmartBpModuleTransaction.json` |
| 教程与导览状态 | `%APPDATA%\neo-bpsys-wpf\TutorialState.json` |
| SmartBP 模块目录迁移标记 | `%APPDATA%\neo-bpsys-wpf\SmartBpModuleMovePending.json` |
| SmartBP 模块卸载路径记录 | `HKCU\Software\neo-bpsys-wpf\SmartBpModule\ModuleRoot` |
| SmartBP 模块默认安装目录 | `%LOCALAPPDATA%\neo-bpsys-wpf\Components\SmartBpModule` |
| OCR 模型 | `{SmartBpModuleRoot}\OCRModels` |
| 插件配置 | `%APPDATA%\neo-bpsys-wpf\PluginConfigs\{pluginId}` |
| 插件市场临时下载 | `%TEMP%\neo-bpsys-wpf\PluginMarket\...` |

SmartBP 模块加载/安装目录可在设置页修改。`SmartBpModuleState.json` 的 `ModuleRoot` 是当前活动目录，`PreferredModuleRoot` 仅记录用户首选位置，`PendingModuleRoot` 记录已准备但尚未激活的目标；最近成功安装身份用于恢复与兼容回滚。文本框和文件夹选择器只更新候选路径，不改变这些持久化字段、注册表卸载路径或 pending 操作。用户明确执行迁移、下载、导入或从该目录加载时才提交对应路径。事务阶段和目标卷暂存/备份路径保存在 `SmartBpModuleTransaction.json`，兼容旧版操作仍使用 `SmartBpModuleMovePending.json`。目标必须不存在、为空，或能通过模块所有权证据识别；归属不明的非空目录会被拒绝。迁移不会整体替换目标目录，并保留其中的未知文件和托管资产。来源目录只有在所有权清单证明全部文件均归模块管理且不存在 reparse point 时才会递归清理；旧版没有完整所有权清单时保留来源。

SmartBP 下载页“高级选项”的路径输入同样只更新候选值。点击下载或导入时才提交所选路径；纯编辑不会写 `ModuleRoot` 或 `SmartBpModuleMovePending.json`。迁移保留目标中的未知文件与 `OCRModels/`、`AI/` 等用户资产。pending 暂存必须是应用管理根目录下的直接 GUID 子目录且路径链无 reparse point；放弃或完成操作时，只有所有权清单证明目录内容可安全删除才会递归清理，否则保留文件并记录原因。

SmartBP 在线归档缓存与解压工作区位于所选模块目标的同卷兄弟目录，目录名包含目标路径摘要并用所有权标记关联目标。partial 再按来源和发布身份隔离；完整归档经大小与 SHA-256 验证后保存在 `verified` 子目录，失败或取消不会污染活动模块目录与所有权清单。

教程文件的 CompletedFlows/CompletedPackages、版本、会话跳过及永久跳过的准确语义见[ProductTour](../backend/product-tour-and-onboarding.md)。不要在设置路径文档复制另一份状态机。

Debug 构建下编辑 SmartBP 模块目录不复制模块文件，也不写迁移标记；显式加载通过开发模块目录校验后，才以 `InstallKind = DevelopmentDirectory` 写入状态和注册表。

旧版本 OCR 模型目录 `Documents\neo-bpsys-wpf\OCRModels` 只作为迁移来源。SmartBP 模块首次安装或首次成功加载后会把已就绪模型复制到模块根下的 `OCRModels` 并校验；来源目录为安全起见保留，迁移状态会标记 `LegacyModelsRetainedForSafety`。

## 布局方案与资源路径

当前活动包状态位于 FrontedLayoutPackages/active-package.json，缺失时默认 builtin。builtin 映射运行目录资源；local 仅为编辑器资源命名空间；普通可编辑包位于 FrontedLayoutPackages/{PackageId}。加载优先级、首次保存复制、激活/删除及内置回退的唯一完整说明见[布局读取契约](../frontend/fronted-layout-v3-window-centric.md)和 [BPUI](../frontend/bpui-package-v3.md)。

正常运行时没有“无包管理器时回退 loose store”的构造路径；旧 *Config-*.json、CustomUi 和缺版本 Config 只进入[启动迁移](../frontend/legacy-fronted-layout-migration.md)，源文件不能因普通切包而清空。已安装资源与字体隔离、URI、安全大小与解压限制以 BPUI 为准。

卸载器以当前执行账户的 `%APPDATA%\neo-bpsys-wpf\SmartBpModuleState.json` 为模块路径来源；HKCU 注册表值仅在与该状态一致时作为诊断，不会回退到注册表或默认目录。安装器会记录执行账户和 AppData，管理员提升时该账户上下文可能与应用日常运行账户不同。卸载在取得跨进程 SmartBP 生命周期锁后，按所有权清单删除已确认的程序文件；用户选择保留数据时继续保留 OCR 模型、CUDA Runtime、配置、模块身份及所有未知文件。只有用户明确选择删除时，才清理托管资产清单所列资产及已知应用数据路径；reparse point、未知文件、旧版无清单模块和无法确认的目录会保留。静默卸载固定采用保留用户数据策略。若锁等待超时，模块目录和应用数据都会保留。卸载提示说明删除范围包括日志、自定义 UI、设置、插件、OCR 模型和 Runtime。
