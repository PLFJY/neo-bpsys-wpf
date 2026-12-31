# 更新与下载

## 应用更新服务

`UpdaterService` 实现应用更新检查、安装包下载、SHA-256 校验和静默安装启动。它不是插件市场下载器，也不是 OCR 模型下载器。

更新是否可用按远端 Release Tag 与本地 `AppVersion` 的字符串不等判断，采用 `StringComparison.OrdinalIgnoreCase`。不按数字大小拒绝降级，也不重排 Release；发布旧 tag 可让用户回滚。Tag、下载 URL 和资产身份仍使用远端原始值。

更新信息先从 GitHub Releases API 获取：

```text
https://api.github.com/repos/PLFJY/neo-bpsys-wpf/releases
```

请求失败时使用现有备用 Release API：

```text
https://gh-releases.plfjy.top/?repo=PLFJY/neo-bpsys-wpf&ua=neo-bpsys-wpf
```

当 `IsFindPreRelease` 为 false，主线路追加 `/latest`，备用线路追加 `&latest=true`，并按单个 `ReleaseInfo` 解析；如果为 true，两条线路都按 `ReleaseInfo[]` 解析并取第一个。资产下载随后独立按 tag 路由，简体中文优先 GitCode，不需要客户端直连 GitHub API 成功才能开始下载。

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

应用更新仍固定以两个兼容名称定位 Lite installer 及其旧式摘要：

| 文件 | 用途 |
| --- | --- |
| `neo-bpsys-wpf_Installer.exe` | lite 默认安装包，也是 updater 固定目标 |
| `neo-bpsys-wpf_Installer.exe.sha256` | lite 默认安装包哈希，只对应 `neo-bpsys-wpf_Installer.exe`；当前 updater 下载并校验此文件 |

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

`SmartBpModuleManifest.json` 只用于 SmartBP 模块安装/加载，不参与主 installer 的 SHA-256 校验。在线安装、Full Installer 离线安装和归档导入均按清单中的归档名称、大小及 SHA-256 校验 SmartBP 包；Debug 开发目录加载沿用开发目录校验。
manifest 中的 `Asset.Name`、`Asset.Url`、`Asset.Size` 和 `Asset.Sha256` 指向同次构建生成的 `SmartBpModule.7z`。运行时仍接受旧 `SmartBpModule.zip` 包，用户不需要单独安装 7-Zip；应用随包携带官方 x64 `7z.exe` 和 `7z.dll`（位于 `<AppBase>/Tools/7Zip/`）。

应用更新按候选来源下载同 tag 的 installer 与 `.sha256`，验证摘要后才移动到安装位置。来源缺件、无效摘要或校验不匹配时会尝试下一来源；失败来源的断点文件独立保留或在校验失败时清理。GitCode、用户镜像和 GitHub 使用同一 `.sha256` 完整性流程。

下载位置在系统临时目录：

```text
%TEMP%\neo-bpsys-wpf_Installer.exe
```

安装包与 `.sha256` partial 位于 `%TEMP%\neo-bpsys-update\partials\{source-hash}`，来源身份包含 installer 与摘要 URL；不同来源不会共用 partial。只有 `.sha256` 格式正确且 installer 的 SHA-256 匹配后，才移动到安装位置。

流程：

1. 对当前 tag 的候选来源下载 installer `.sha256` 文件。
2. 下载 installer 并检查 `.sha256` 中的 SHA-256。
3. 来源缺件、摘要格式错误或摘要不匹配时自动尝试下一条线路。
4. SHA-256 校验通过后标记下载完成并询问是否安装。
5. 用户确认安装后，客户端重新打开 installer 并在禁止写入/删除的文件句柄下再次校验摘要，随后通过 Windows Shell 的 `runas` 请求 UAC 提升，以 `/silent` 启动安装器，再关闭当前应用。

构造 `UpdaterService` 时会清理残留 installer 和 sha256 文件。

普通版、完整版和静默更新共用 [ApplicationFiles.iss](../../Installer/ApplicationFiles.iss)。安装器按本次发布的 `BuiltinPlugins.txt` 逐个替换 `{app}\Plugins` 中的内置插件目录，清理旧版 WebRenderer 和已并入主程序的 Spout2WindowBridge 插件目录。其他插件目录、用户插件、启用状态及配置保留。内置插件删除或改目录名时，需在该脚本的 `[InstallDelete]` 中列出退役目录。

软件更新保留已安装的 CUDA 依赖：自动更新运行 lite 安装包，不先卸载模块；lite 与 full 安装脚本均显式排除任意层级的 `Runtime/Paddle/cuda`、`Runtime/Paddle/Dependencies`、`Runtime/Paddle/Downloads` 和 `PaddleRuntimeDownload`，即使发布目录误带同名内容，也不通过安装包写入这些目录。

full 安装包优先沿用状态文件中已有、可写且安全的模块根目录，其次读取宿主注册表记录，最后才使用默认目录；静默更新同样遵循此规则。状态文件按 UTF-8 读取并解析标准 JSON 字符串转义（含 Unicode 代理对），full 安装器也以 UTF-8 写入，避免中文或其他非 ASCII 模块路径被误判为不存在。这样不会因为默认路径重置而让已有 CUDA 依赖失去引用。模块内更新由模块管理器保留整组目录，即使新归档携带冲突文件，也以已安装内容为准。系统 CUDA/cuDNN 不属于应用安装器的文件范围。

## 镜像设置

应用更新和 SmartBP 模块下载共用 `ReleaseAssetUrlBuilder` 的发布资产地址与镜像候选；模块管理器在下载失败或 SHA-256 不匹配时继续尝试其他来源。简体中文优先 GitCode、用户镜像、GitHub，再尝试内置镜像；其他语言优先用户镜像、GitHub、GitCode，再尝试内置镜像。公开 Manifest 均不可用时保留 Workers Manifest 兜底。设置页和插件市场仍使用 `DownloadMirrorPresets.GhProxyMirrorList` 作为 UI 候选。

应用更新仍通过 GitHub API 或现有备用 API 获取 Release 元数据；资产下载使用该 Release 的 `TagName` 和固定资产名，不会改为 latest 资产路径。简体中文顺序为 GitCode、当前设置镜像、GitHub；其他语言保留已选镜像优先（该设置现仅在中文环境可用），再尝试 GitHub 和 GitCode。`.sha256` 与安装包均从同一来源获取；下载 partial 按来源及 tag 分开存放，失败来源自动切换且不弹中间错误框。GitCode 与 GitHub 附件分别使用 `https://gitcode.com/PLFJY/neo-bpsys-wpf/releases/download/{tag}/{assetName}` 和 `https://github.com/PLFJY/neo-bpsys-wpf/releases/download/{tag}/{assetName}`；tag 和文件名作为独立路径段各编码一次。

发布者手动同步 GitCode Release 时，同 tag 上传以下六个资产：

```text
neo-bpsys-wpf_Installer.exe
neo-bpsys-wpf_Installer.exe.sha256
neo-bpsys-wpf_Installer_full.exe
neo-bpsys-wpf_Installer_full.exe.sha256
SmartBpModule.7z
SmartBpModuleManifest.json
```

客户端不需要账号、Token 或修改模块 Manifest 中的 GitHub 地址。应用更新会验证主安装包 `.sha256`，SmartBP 会验证 Manifest 声明的归档大小和 SHA-256。

## 各类下载的差异

| 类型 | 服务 | 下载内容 | 校验 |
| --- | --- | --- | --- |
| 应用更新 | `UpdaterService` | Lite 安装包及 `.sha256` | SHA-256 校验；确认安装时对同一文件句柄再次校验 |
| 插件市场 | `PluginMarketService` + `PluginPageViewModel` | 插件 `.zip` 或 `.7z` | 市场条目有 `Sha256` 时校验归档文件 |
| SmartBP 模块 | `SmartBpModuleManager` + `FileDownloadService` | 当前 tag 的 `SmartBpModuleManifest.json` 和 `SmartBpModule.7z`；另有明确的手动归档导入入口 | 校验模块身份、文件 SHA-256 与模块内 `Integrity.Files`；来源失败后自动切换并保留 Workers Manifest 兜底 |
| OCR 模型 | 模块内 `OcrService` | PaddleOCR det/cls/rec 模型归档 | 依赖下载/解压和模型文件完整性检查 |
| 3D 角色模型 | `Scene3DCharacterDownloadService` + `IFileDownloadService` | 官方 glTF/GLB、外部 buffers 和 images | 官方 HTTPS 主机、glTF 2.0/GLB 与依赖路径校验；按角色验证、独立发布 |

应用更新安装前保留文件句柄完成摘要复核，随后使用 Windows Shell 的 `runas` 请求 UAC 提升。用户取消 UAC（1223）时保留已验证安装包和摘要状态，可再次点击安装；再次安装仍会重新校验文件。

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

## 3D 角色模型与场景资源

3D 工作台启用后直接提供程序化默认地面，不依赖角色下载。用户主动点击「下载模型 / 更新模型」时，从 `https://id5.res.netease.com/` 获取资源；BP 流程只读本地文件，不触发网络。

官方模型 URL 参考 [3DViewerIDVPlugin 的资源目录](https://github.com/jefcrb/3DViewerIDVPlugin/blob/master/characters_catalog.json)，下载流程独立实现。

下载清单位于 [`characters_catalog.json`](../../neo-bpsys-wpf/Resources/Scene3D/characters_catalog.json)，随版本发布。每项显式包含 `characterId`（现有角色数据的 `ImageFileName` 稳定标识）、`camp`（`Sur` / `Hun`）、官方 `modelUrl` 和资源 `revision`。双阵营身份独立列项，显示名从当前语言角色字典获取，不做中文职业名模糊匹配。维护者增加角色前应核对项目角色数据与官方网站实际 URL；同 URL 内容变化时递增该条目的 `revision`，不需要改动其他角色。

`CharacterModelCatalog` 提供清单和离线地址，`Scene3DCharacterDownloadService` 复用统一下载服务，最多四个角色并发、每文件单连接，传输失败最多尝试三次。按文件头识别 JSON glTF / GLB，下载相对 buffers 和 images，内嵌资源无需额外请求。外部引用只允许当前官方模型目录内的安全相对路径，拒绝绝对路径和越界资源。

每个角色先下载到 `%APPDATA%\neo-bpsys-wpf\Scene3D\Characters\.downloading-{guid}`，经实际解析器验证后记录每个文件的 SHA-256，再通过同卷目录重命名发布。缓存键包含角色标识、阵营、URL 和 revision；单角色失败不影响其他角色发布。取消清理本次未发布的暂存文件，已经完成的角色保留；重试校验正式目录的摘要，完整且未变的条目不产生请求。更新不会覆盖其他角色或用户源文件，不扫描和删除以前的资源目录。下载结束或取消后刷新当前阵容，无需重启。

GLB 场景是独立用户资源，由 `Scene3DContentService` 复制到 `%APPDATA%\neo-bpsys-wpf\Scene3D\Scenes\{guid}`；主配置保存场景文件、名称及简化选项。加载和校验失败不替换当前快照；启动恢复失败会显示默认地面与错误提示，并保留已保存的选择供排查。工作台和输出窗口订阅同一冻结快照。恢复默认只清空场景选择，不删除已有文件。切换场景后沿用自动运镜暂停与重新配置机制。

用户操作、Blender 转换设置及渲染边界见 [3D 场景导入教程](../user/scene3d-import.md)。
