# 设置、路径与用户数据

共享比赛状态见 [shared-data-and-state.md](../architecture/shared-data-and-state.md)。资源、字体、本地化和默认布局文件见 [resources-localization-and-assets.md](resources-localization-and-assets.md)。

源码入口：[AppConstants](../../neo-bpsys-wpf.Core/AppConstants.cs)、[Settings](../../neo-bpsys-wpf.Core/Models/Settings.cs)、[SettingsHostService](../../neo-bpsys-wpf/Services/SettingsHostService.cs)。

插件配置的 [ConfigureFileHelper](../../neo-bpsys-wpf.Core/Helpers/ConfigureFileHelper.cs) 使用显式 JSON 选项，初始化时还通过反射设置进程的默认选项。修改该兼容行为时需要核对依赖默认选项的宿主与插件调用方。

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
| `IsScene3DEnabled` | 3D 功能开关，不依赖角色资源安装 |
| `Scene3DPort` | 独立 3D Web Host 回环端口，默认 `19528`，启用新 Host 时校验范围 `1024–65535` |
| `Scene3DTransparentBackground` | Web 输出透明背景，默认关闭 |
| `Scene3DPreviewFps` / `Scene3DOutputFps` | 预览与输出目标帧率，默认 `30` / `60`，设置范围 `1–120` |
| `Scene3DPreviewPixelRatio` / `Scene3DOutputPixelRatio` | 预览与输出像素倍率上限，默认 `1` / `2`，设置范围 `0.25–2`；实际倍率不超过设备 DPI |
| `Scene3DSceneFile` / `Scene3DSceneName` | 托管 GLB 选择和原始名称；空选择使用默认地面 |
| `Scene3DSceneId` | 场景目录稳定 ID；旧配置及默认场景为空 |
| `Scene3DConfigurationVersion` | `0` 保留原全局配置路径；首次场景切换复制旧配置后保存为 `1`，以稳定场景 ID 定位独立配置目录 |
| `Scene3DSimplifyScene` | 保留旧配置字段；Three.js 直接加载原始 GLB，不再使用 CPU 简化 |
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

3D 场景选择使用 `SaveConfigCheckedAsync`：先完整写入同目录临时文件再替换配置，失败时抛出异常，场景服务撤销本次选择且保留当前快照。既有 `SaveConfigAsync` 的错误提示与调用语义不变。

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
| SmartBP 模块状态 | `%APPDATA%\neo-bpsys-wpf\SmartBpModuleState.json` |
| 教程与导览状态 | `%APPDATA%\neo-bpsys-wpf\TutorialState.json` |
| SmartBP 模块目录迁移标记 | `%APPDATA%\neo-bpsys-wpf\SmartBpModuleMovePending.json` |
| SmartBP 模块卸载路径记录 | `HKCU\Software\neo-bpsys-wpf\SmartBpModule\ModuleRoot` |
| SmartBP 模块默认安装目录 | `%LOCALAPPDATA%\neo-bpsys-wpf\Components\SmartBpModule` |
| OCR 模型 | `{SmartBpModuleRoot}\OCRModels` |
| 插件配置 | `%APPDATA%\neo-bpsys-wpf\PluginConfigs\{pluginId}` |
| 插件市场临时下载 | `%TEMP%\neo-bpsys-wpf\PluginMarket\...` |

SmartBP 模块加载/安装目录可在设置页修改。若当前已有可用模块目录，保存时会先复制旧目录到新目录的 staging，验证复制结果后移动到目标目录，再写入 `SmartBpModuleMovePending.json` 标记和 `SmartBpModuleState.json` 的目标 `ModuleRoot`，同时把目标路径写入 `HKCU\Software\neo-bpsys-wpf\SmartBpModule\ModuleRoot` 供卸载器清理。下一次从目标目录成功加载模块并写回状态后，会尝试删除旧目录；如果删除失败，迁移标记保留并记录 cleanup 错误，后续成功加载目标目录时继续清理。路径校验沿用模块安装安全规则，拒绝系统目录、驱动器根目录、不可写目录、源目录父子路径，以及包含非 SmartBP 内容的目标目录。

SmartBP 下载页“高级选项”的路径输入不走设置页的迁移询问，也不会立即复制模块程序文件；它会直接保存新的 `ModuleRoot`，并用 `SmartBpModuleMovePending.json` 记录旧目录与新目录。应用重启后先把旧目录中的 `OCRModels/`、`AI/` 合并复制到新目录（新目录已有文件优先），确认新模块加载成功后再删除整个旧目录。损坏、缺失或已被新操作取代的 pending 暂存不会阻止后续下载/迁移：管理器会放弃失效标记，并在安全范围内尽力清理旧暂存目录。

教程文件的 CompletedFlows/CompletedPackages、版本、会话跳过及永久跳过的准确语义见[ProductTour](../backend/product-tour-and-onboarding.md)。不要在设置路径文档复制另一份状态机。

Debug 构建下修改 SmartBP 模块目录不复制模块文件，也不写迁移标记；目标目录只要通过开发模块目录校验，就直接以 `InstallKind = DevelopmentDirectory` 写入状态和注册表，并清理旧的迁移标记。

旧版本 OCR 模型目录 `Documents\neo-bpsys-wpf\OCRModels` 只作为迁移来源。SmartBP 模块首次安装或首次成功加载后会把已就绪模型复制到模块根下的 `OCRModels`，验证成功后再删除对应旧模型目录。

## 布局方案与资源路径

当前活动包状态位于 FrontedLayoutPackages/active-package.json，缺失时默认 builtin。builtin 映射运行目录资源；local 仅为编辑器资源命名空间；普通可编辑包位于 FrontedLayoutPackages/{PackageId}。加载优先级、首次保存复制、激活/删除及内置回退的唯一完整说明见[布局读取契约](../frontend/fronted-layout-v3-window-centric.md)和 [BPUI](../frontend/bpui-package-v3.md)。

正常运行时没有“无包管理器时回退 loose store”的构造路径；旧 *Config-*.json、CustomUi 和缺版本 Config 只进入[启动迁移](../frontend/legacy-fronted-layout-migration.md)，源文件不能因普通切包而清空。已安装资源与字体隔离、URI、安全大小与解压限制以 BPUI 为准。

卸载脚本总是尝试删除 SmartBP 模块目录，路径依次来自注册表 ModuleRoot、SmartBpModuleState.json、默认目录；再询问是否删除应用 AppData（含日志、设置）。拒绝删除磁盘根、系统目录、安装目录和整个 AppData 配置目录。

## 3D 场景配置路径

`Scene3D/scenes.json` 保存场景资源目录。按场景配置位于 `Scene3D/SceneConfigurations/{sceneId}/`，默认场景键为 `default`，目录内的 `profile.json` 使用版本 1 并记录相同的场景键。现有全局配置仅在首次实际切换场景时复制到原场景目录，原文件保留；读取时不补写或猜测其他场景的配置。目录内各配置文件可缺省，表示使用该项内置默认值；已有文件按对应格式校验，不从旧目录或其他场景补全。

当前独立保存站位校准、镜头及显式初始摄像机和事件导演方案、引导运镜、灯光、天空、天气、角色入场及动画片段选择，以及工作台网格和吸附偏好。托管 GLB、天空素材、控制台布局及窗口状态继续使用各自原目录；配置引用这些资源，不复制资源文件。配置复制产生的 `.backup-...` 保留原目标目录，重载失败产生的 `.rejected-...` 保留未采用的配置。操作与运行时边界见 [3D 模块](../handover-3d-scene-and-startup.md)。

`camera_shots.json.DirectorPlan.Version=1` 是事件导演模式契约，缺省保持旧触发语义；启用/迁移由实际使用新方案的操作完成。绑定、镜头与初始机位在同一摄像机文件中保存，格式及调度边界见 [3D 模块](../handover-3d-scene-and-startup.md)。

## 应用 Motion 配置

`Settings.PageTransitionAnimationMode` 持久化三档枚举（JSON 数值：Standard=0、Fast=1、Disabled=2）。设置页以本地化 ComboBox 显示「标准 / 快速 / 关闭」，即时保存、生效，无需重启。标准保留 Windows 原版页面时间线，快速页面使用独立的 400 ms 单阶段入场（纵向 30 DIP、横向 50 DIP，WinUI Decelerate 曲线）；导航选择指示器近距离独立保留约 333 ms，远距离使用 400 ms 的目标附近淡入归位；关闭立即切换页面，并禁用应用自有装饰动画。SplitView、Banner、滚动条等在启用时保留各自时长；输入平滑滚动独立。

加载时以 JSON 实际字段存在性迁移：新枚举优先；只有旧 `IsPageTransitionAnimationEnabled` 时，true → Fast，false → Disabled；两者都不存在时首次读取 Windows 动画偏好，开启 → Fast，关闭 → Disabled。首次结果及迁移结果写回现有配置，只保存新字段。此后系统设置变化不覆盖应用设置，也不在启动、主题切换或宿主重新注册时重新初始化。重置配置视为重新初始化。

`SettingsHostService` 在加载、替换设置及模式属性通知时，将模式同步至应用 Motion 策略（经 UI Dispatcher）。RootNavigation、RootFrame、局部及嵌套导航、插件后台页面和 Workspace 使用相同策略，在启动动画时读取当前值，无需逐宿主注册或手工读 Settings。独立控件继续允许本地 `IsAnimationEnabled=false`，Suppress 与 Classic 原有语义保持不变。运行中的动画按原时间线完成，后续使用新值。第三方内部动画不强行接管。

Frame Profile、时长覆盖和优先级见 [ModernFrame](../backend/modern-frame.md)。
