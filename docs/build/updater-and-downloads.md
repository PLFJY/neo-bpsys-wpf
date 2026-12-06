# 更新与下载

## 应用更新服务

`UpdaterService` 实现应用更新检查、安装包下载、SHA-256 校验和静默安装启动。它不是插件市场下载器，也不是 OCR 模型下载器。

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
| `neo-bpsys-wpf_Installer.exe` | lite 默认安装包，也是旧 updater 固定目标 |
| `neo-bpsys-wpf_Installer.exe.sha256` | lite 默认安装包哈希，只对应 `neo-bpsys-wpf_Installer.exe` |

为保持旧 updater 兼容，不得重命名这两个 asset，也不得让 `neo-bpsys-wpf_Installer.exe.sha256` 指向 full 安装包或 SmartBP 模块。

Release 中还会发布：

| 文件 | 用途 |
| --- | --- |
| `neo-bpsys-wpf_Installer_full.exe` | 首次安装便利包，包含 lite 应用和 SmartBP 模块 staging 文件 |
| `neo-bpsys-wpf_Installer_full.exe.sha256` | full 安装包哈希，只对应 `neo-bpsys-wpf_Installer_full.exe` |
| `SmartBpModule.7z` | SmartBP 重型运行时模块官方 release artifact |
| `SmartBpModuleManifest.json` | SmartBP 模块兼容性、版本、大小和 SHA-256 信息 |
| `SmartBpModuleManifest.json.sig` | SmartBP 模块 Manifest 的发布者分离签名 |
| `ReleaseAssets.json` | 当前 tag 所有七项主要发布资产的签名摘要清单 |
| `ReleaseAssets.json.sig` | `ReleaseAssets.json` 的发布者分离签名 |

`SmartBpModuleManifest.json` 只用于 SmartBP 模块安装/加载，不参与主 installer 的 SHA-256 校验。当前宿主的在线安装和 Full Installer 离线入口必须验证同 tag 的 `.sig`。旧版未签名 Release 不会作为当前宿主的在线可信发布；手动选择归档导入是独立的用户操作，只校验模块结构、ABI 和包内完整性，不能视为发布者身份认证。Debug 开发目录加载也沿用开发目录校验，不走正式发布信任链。
manifest 中的 `Asset.Name`、`Asset.Url`、`Asset.Size` 和 `Asset.Sha256` 指向同次构建生成的 `SmartBpModule.7z`。运行时仍接受旧 `SmartBpModule.zip` 包，用户不需要单独安装 7-Zip；应用随包携带官方 x64 `7z.exe` 和 `7z.dll`（位于 `<AppBase>/Tools/7Zip/`）。

应用更新先获取 `ReleaseAssets.json` 和 `.sig`，用宿主嵌入的固定 P-256 公钥离线验证清单及当前 tag，再按签名的 installer 大小和 SHA-256 验证下载文件。GitCode 与用户镜像只作为字节来源；它们返回的 Manifest、签名和 installer 均须通过固定公钥及已签名摘要校验。当前宿主不把历史 `.sha256` 当发布者信任依据：签名清单或签名返回 404、403、5xx、超时或无效内容时会尝试下一来源，所有来源失败则停止更新。历史未签名 Release 只保留给仍运行旧版客户端的原有行为；不要在新客户端增加按 HTTP 错误状态放宽签名要求的回退。

下载位置在系统临时目录：

```text
%TEMP%\neo-bpsys-wpf_Installer.exe
```

安装包 partial 位于 `%TEMP%\neo-bpsys-update\partials\{source-hash}`，来源身份包含 tag、安装包、摘要、签名清单和签名 URL；不同来源不会共用 partial。客户端只下载 installer 本体，签名清单中的大小和 SHA-256 均通过后才移动到安装位置。`neo-bpsys-wpf_Installer.exe.sha256` 仍随 Release 发布以兼容旧客户端，但当前客户端不会单独信任它。

流程：

1. 对当前 tag 的候选来源请求签名清单及分离签名，校验签名、版本和 installer 条目。
2. 下载 installer 并检查签名条目中的字节数及 SHA-256。
3. 来源缺件、签名错误或摘要不匹配时清理该来源的 partial 并自动尝试下一条线路。
4. 只有受信 installer 才会标记下载完成并询问是否安装。
5. 用户确认安装后，客户端重新打开 installer 并在禁止写入/删除的文件句柄下再次校验签名摘要，随后以 `/silent` 启动安装器，再关闭当前应用。

构造 `UpdaterService` 时会清理残留 installer 和 sha256 文件。

软件更新保留已安装的 CUDA 依赖：自动更新运行 lite 安装包，不先卸载模块；lite 与 full 安装脚本均显式排除任意层级的 `Runtime/Paddle/cuda`、`Runtime/Paddle/Dependencies`、`Runtime/Paddle/Downloads` 和 `PaddleRuntimeDownload`，即使发布目录误带同名内容，也不通过安装包写入这些目录。

full 安装包优先沿用状态文件中已有、可写且安全的模块根目录，其次读取宿主注册表记录，最后才使用默认目录；静默更新同样遵循此规则。状态文件按 UTF-8 读取并解析标准 JSON 字符串转义（含 Unicode 代理对），full 安装器也以 UTF-8 写入，避免中文或其他非 ASCII 模块路径被误判为不存在。这样不会因为默认路径重置而让已有 CUDA 依赖失去引用。模块内更新由模块管理器保留整组目录，即使新归档携带冲突文件，也以已安装内容为准。系统 CUDA/cuDNN 不属于应用安装器的文件范围。

## 镜像设置

应用更新和插件市场继续使用 `DownloadMirrorPresets.GhProxyMirrorList` 作为 UI 候选；SmartBP 在线发布下载由 `SmartBpReleaseAssetCoordinator` 自动按语言及故障状态选择来源。设置页、插件市场和 SmartBP 下载仍共用 `Settings.GhProxyMirror` 字段；SmartBP 简体中文来源序列为 GitCode、用户镜像、预设镜像、GitHub，其他语言为 GitHub、GitCode、备用镜像。空镜像不形成重复候选。

应用更新仍通过 GitHub API 或现有备用 API 获取 Release 元数据；资产下载使用该 Release 的 `TagName` 和固定资产名，不会改为 latest 资产路径。简体中文顺序为 GitCode、当前设置镜像、GitHub；其他语言保留已选镜像优先（该设置现仅在中文环境可用），再尝试 GitHub 和 GitCode。签名清单、签名和安装包均从同一来源获取；下载 partial 按来源及 tag 分开存放，失败来源自动切换且不弹中间错误框。GitCode 与 GitHub 附件分别使用 `https://gitcode.com/PLFJY/neo-bpsys-wpf/releases/download/{tag}/{assetName}` 和 `https://github.com/PLFJY/neo-bpsys-wpf/releases/download/{tag}/{assetName}`；tag 和文件名作为独立路径段各编码一次。

发布者手动同步 GitCode Release 时，必须将同 tag、字节一致的以下九个资产全部上传，应用更新与 SmartBP 才能分别验证：

```text
neo-bpsys-wpf_Installer.exe
neo-bpsys-wpf_Installer.exe.sha256
neo-bpsys-wpf_Installer_full.exe
neo-bpsys-wpf_Installer_full.exe.sha256
SmartBpModule.7z
SmartBpModuleManifest.json
SmartBpModuleManifest.json.sig
ReleaseAssets.json
ReleaseAssets.json.sig
```

客户端不需要账号、Token 或修改模块 Manifest 中的 GitHub 地址。GitCode 缺少任何签名资产时，应用更新会自动尝试下一来源。

## 三类下载的差异

| 类型 | 服务 | 下载内容 | 校验 |
| --- | --- | --- | --- |
| 应用更新 | `UpdaterService` | Lite 安装包、签名摘要清单及其签名 | 验证固定公钥签名、签名大小和 SHA-256；确认安装时对同一文件句柄再次校验 |
| 插件市场 | `PluginMarketService` + `PluginPageViewModel` | 插件 `.zip` 或 `.7z` | 市场条目有 `Sha256` 时校验归档文件 |
| SmartBP 模块 | `SmartBpModuleManager` + `SmartBpReleaseAssetCoordinator` | 当前 tag 的已签名 `SmartBpModuleManifest.json` 和 `SmartBpModule.7z`；另有明确的手动归档导入入口 | 正式在线/Full 离线安装先验证固定公钥签名，再校验 Manifest、归档大小和 SHA-256；签名缺失或无效时切换来源，Workers 裸 Manifest 不作为可信兜底；手动导入只代表用户主动选择文件，不代表发布者认证；已验证归档可复用 |
| OCR 模型 | 模块内 `OcrService` | PaddleOCR det/cls/rec 模型归档 | 依赖下载/解压和模型文件完整性检查 |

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
