# 更新与下载

## 应用更新服务

`UpdaterService` 实现应用更新检查、安装包下载、SHA-256 校验和静默安装启动。它不是插件市场下载器，也不是 OCR 模型下载器。

更新信息来源当前写死为：

```text
https://gh-releases.plfjy.top/?repo=PLFJY/neo-bpsys-wpf&ua=neo-bpsys-wpf
```

如果 `IsFindPreRelease` 为 false，请求会追加 `&latest=true`，并按单个 `ReleaseInfo` 解析；如果为 true，会按 `ReleaseInfo[]` 解析并取第一个。

## 启动检查与手动检查

`App.OnStartup` 中的启动更新检查受条件编译控制。当前源码条件写作：

```csharp
#if !DEBUG && !PREVIEW
```

csproj 中 Preview 配置定义 `PREVIEW` 编译常量，因此 Debug 和 Preview 构建都会跳过启动自动检查；Release 和 Beta 构建会在启动后自动检查更新。

手动检查由设置页触发：

```csharp
await UpdaterService.UpdateCheck(false, Mirror);
```

启动检查发现新版本时使用 InfoBar 提示；手动检查发现新版本时弹确认框，确认后下载。成功检查的结果通过既有 `NewVersionInfoChanged` 事件同步到主窗口和设置页：设置导航入口使用 WPF-UI `NavigationViewItem.InfoBadge` 显示数字 1，检查更新按钮改为“待更新”并使用 `ui:InfoBadge` 显示相同数字。稍后打开设置页时从更新服务的现有结果初始化；成功确认当前版本已是最新时恢复普通按钮并隐藏角标。

## 下载流程

应用更新下载固定寻找两个 release asset：

| 文件 | 用途 |
| --- | --- |
| `neo-bpsys-wpf_Installer.exe` | lite 默认安装包，也是旧 updater 固定目标 |
| `neo-bpsys-wpf_Installer.exe.sha256` | lite 默认安装包哈希，只对应 `neo-bpsys-wpf_Installer.exe` |

为保持旧 updater 兼容，不得重命名这两个 asset，也不得让 `neo-bpsys-wpf_Installer.exe.sha256` 指向 full 安装包或 SmartBP 模块。

校验顺序：

1. 优先使用 GitHub Release API 为 asset 提供的 `digest`（形如 `sha256:...`）。它随 release JSON 经 TLS 来自 `api.github.com`，与安装包下载通道（可经 GhProxy 镜像）相互独立。
2. 仅当 `digest` 缺失时才下载 `neo-bpsys-wpf_Installer.exe.sha256`；该文件直接从 GitHub release 资源地址获取，不经镜像，避免镜像同时替换安装包与哈希。
3. 安装包与哈希地址必须是 https，且主机为 `github.com` 或 `*.githubusercontent.com`；不满足时拒绝下载。哈希不匹配则删除临时文件并提示校验失败。

Release 中还会发布：

| 文件 | 用途 |
| --- | --- |
| `neo-bpsys-wpf_Installer_full.exe` | 首次安装便利包，包含 lite 应用和 SmartBP 模块 staging 文件 |
| `neo-bpsys-wpf_Installer_full.exe.sha256` | full 安装包哈希，只对应 `neo-bpsys-wpf_Installer_full.exe` |
| `SmartBpModule.7z` | SmartBP 重型运行时模块官方 release artifact |
| `SmartBpModuleManifest.json` | SmartBP 模块兼容性、版本、大小和 SHA-256 信息 |

`SmartBpModuleManifest.json` 只用于 SmartBP 模块安装/加载，不参与主 installer 的 SHA-256 校验。
manifest 中的 `Asset.Name`、`Asset.Url`、`Asset.Size` 和 `Asset.Sha256` 指向同次构建生成的 `SmartBpModule.7z`。运行时仍接受旧 `SmartBpModule.zip` 包，用户不需要单独安装 7-Zip；应用随包携带官方 x64 `7z.exe` 和 `7z.dll`（位于 `<AppBase>/Tools/7Zip/`）。

下载位置在系统临时目录：

```text
%TEMP%\neo-bpsys-wpf_Installer.exe
%TEMP%\neo-bpsys-wpf_Installer.exe.sha256
```

流程：

1. 下载 installer。
2. 下载 `.sha256`。
3. 读取 `.sha256` 第一个 token，规范化为 64 位十六进制。
4. 计算 installer SHA-256。
5. 匹配后标记下载完成，并询问是否安装。
6. 安装时以 `/silent` 启动 installer，然后关闭当前应用。

构造 `UpdaterService` 时会清理残留 installer 和 sha256 文件。

软件更新保留已安装的 CUDA 依赖：自动更新运行 lite 安装包，不先卸载模块；lite 与 full 安装脚本均显式排除任意层级的 `Runtime/Paddle/cuda`、`Runtime/Paddle/Dependencies`、`Runtime/Paddle/Downloads` 和 `PaddleRuntimeDownload`，即使发布目录误带同名内容，也不通过安装包写入这些目录。

full 安装包优先沿用状态文件中已有、可写且安全的模块根目录，其次读取宿主注册表记录，最后才使用默认目录；静默更新同样遵循此规则。状态文件按 UTF-8 读取并解析标准 JSON 字符串转义（含 Unicode 代理对），full 安装器也以 UTF-8 写入，避免中文或其他非 ASCII 模块路径被误判为不存在。这样不会因为默认路径重置而让已有 CUDA 依赖失去引用。模块内更新由模块管理器保留整组目录，即使新归档携带冲突文件，也以已安装内容为准。系统 CUDA/cuDNN 不属于应用安装器的文件范围。

## 镜像设置

应用更新、插件市场和 SmartBP 模块下载都使用 `DownloadMirrorPresets.GhProxyMirrorList` 作为 UI 候选；空字符串表示直连。设置页、插件市场设置和 SmartBP 模块下载高级选项共用 `Settings.GhProxyMirror` 持久化字段，切换后会重置插件市场镜像缓存。三个入口均可测试候选镜像延迟；测试完成后自动选中延迟最低的成功项，全部失败时保留原选择。

应用更新下载会把 `mirror` 直接拼在 release asset URL 前。插件市场则只在中文环境且目标 URL 是 GitHub/GitHubusercontent 时自动应用镜像，并会探测候选镜像可用性。

## 三类下载的差异

| 类型 | 服务 | 下载内容 | 校验 |
| --- | --- | --- | --- |
| 应用更新 | `UpdaterService` | 安装包和 `.sha256` | 必须校验 installer SHA-256 |
| 插件市场 | `PluginMarketService` + `PluginPageViewModel` | 插件 `.zip` 或 `.7z` | 市场条目有 `Sha256` 时校验归档文件 |
| SmartBP 模块 | `SmartBpModuleManager` | `SmartBpModuleManifest.json` 和 `SmartBpModule.7z`，兼容旧 `.zip` | manifest asset 有 `Sha256` 时校验归档文件 |
| OCR 模型 | 模块内 `OcrService` | PaddleOCR det/cls/rec 模型归档 | 依赖下载/解压和模型文件完整性检查 |

不要把这些下载的临时目录、状态字段或重启语义混在一起。插件安装/更新需要重启进入 DI；应用更新会运行安装包并关闭当前应用；SmartBP 模块在页面内动态加载；OCR 模型切换不需要重启。

SmartBP 模块和插件包的 `.zip` / `.7z` 解压由运行时共享归档服务完成，会拒绝绝对路径、`..` 遍历和规范化后逃逸目标目录的条目。`.bpui` / Designer v3 布局包行为不在这里改变，仍使用 BPUI 专用导入导出链路。

## 常见失败点

1. 更新 API 不可达或返回结构变化。
2. release 中缺少 installer 或 `.sha256` asset。
3. 镜像不可用，导致下载失败。
4. `.sha256` 内容为空、格式不合法或与 installer 不匹配。
5. 临时目录文件被占用，残留清理失败。
6. 安装包启动失败或被安全软件拦截。

相关日志写入 `%APPDATA%\neo-bpsys-wpf\Log`。设置页会显示下载进度、速度和下载完成状态。
