# 构建、发布与版本

应用更新检查、安装包下载和 SHA-256 校验见 [updater-and-downloads.md](updater-and-downloads.md)。

## .NET 要求

主应用目标框架：

```xml
<TargetFramework>net10.0-windows10.0.20348</TargetFramework>
```

构建前需要 .NET 10 SDK。安装包脚本中会检查并安装 .NET 10 Desktop Runtime，当前依赖脚本阈值是 10.0.9。SmartBP 模块打包工具同样运行在 .NET 10 下。

## 手动 publish

README 中的基础构建命令：

```powershell
dotnet publish ".\neo-bpsys-wpf\neo-bpsys-wpf.csproj" -c Release -o ".\build\neo-bpsys-wpf"
```

主项目 csproj 会在 Build/Publish 后构建并复制内置插件到输出目录的 `Plugins\...`。发布目录不保留 PDB 和 XML 文档，避免调试符号与 API 文档进入安装包；本地 Build 输出仍保留这些文件。SmartBP 模块发布时同时移除仅用于 32 位 Tesseract 的 `x86` 目录与 PDB，模块仍只支持 x64。

## WebRenderer 前端构建

WebRenderer 插件的前端由 Host sidecar 的 MSBuild target 调用 `pnpm` 构建（`pnpm install --frozen-lockfile` + `pnpm run build`），构建机需要 pnpm + Node.js。

普通 Debug Build 在 pnpm 不可用或前端失败时警告并省略整个 WebRenderer 插件。Release、Beta、Preview Build 以及默认 Publish 必须具备完整前端与 sidecar 产物，否则失败。

显式传入 `-p:WebRendererSkipWebBuild=true` 可省略整个 WebRenderer，包括直接 Publish 的精简产物；不会复用旧前端或旧插件输出。该选项适用于本地业务调试。`RequireWebRenderer=true` 表示必须包含 WebRenderer，与显式跳过同时设置时报错。

官方 `build.ps1`（含 Beta/Preview wrapper）强制 `RequireWebRenderer=true`、`WebRendererSkipWebBuild=false`，并在调用安装器前检查最终插件 DLL、manifest、Host 程序、前端 index 和 JS。Actions 使用同一脚本，不能将缺件发布降级为成功。仅检查 `wwwroot` 目录存在不足以证明构建完整。

## 构建脚本

根目录脚本：

| 脚本 | 配置 |
| --- | --- |
| `build.ps1` / `build.bat` | Release，默认配置 |
| `build.ps1 -Configuration Beta` / `build_beta.bat` | Beta |
| `build.ps1 -Configuration Preview` / `build_preview.bat` | Preview |
| `build_beta.ps1` / `build_preview.ps1` | 兼容 wrapper，只转调 `build.ps1 -Configuration ...` |

`build.ps1` 是唯一真实构建实现，`-Configuration` 可选 `Release`、`Beta`、`Preview`，默认 `Release`。三种配置都会执行完整产物流程：

1. 切到仓库根目录。
2. 创建 `build\neo-bpsys-wpf`。
3. 用 `git rev-parse --short=7 HEAD` 获取 `BuildMeta`。
4. 按 `win-x64`、`SelfContained=false` 执行主应用 `dotnet restore`。
5. 按同一 RID 和 self-contained 配置执行内置插件 `TeamJsonMaker` 的 `dotnet restore`。
6. 按同一 RID 和 self-contained 配置执行主应用 `dotnet publish`。
7. 检查 `neo-bpsys-wpf.exe` 是否存在。
8. 从 `neo-bpsys-wpf.exe` 的 `ProductVersion` 读取本次 tag。
9. 调用 `Installer\Inno Setup 6\ISCC.exe` 构建 lite 安装包。
10. 计算 `neo-bpsys-wpf_Installer.exe.sha256`。
11. 按 `win-x64`、`SelfContained=false` 执行 SmartBP 模块项目 `dotnet restore`。
12. 按同一 RID 和 self-contained 配置执行 SmartBP 模块项目 `dotnet publish` 到 `build\SmartBpModule`。
13. 读取模块 staging 的 `component.json` 版本和 ABI；按 `SmartBpModuleAssemblyOwnership.json` 仅裁剪实际身份匹配且宿主版本兼容的共享托管程序集，保留模块私有和 Native 文件，并生成 `SmartBpModuleOwnership.txt` 与 `Integrity.Version = 1`。
14. 用仓库内官方 x64 7-Zip（`third_party/7zip/win-x64/7z.exe`）从同一 staging 目录生成 `SmartBpModule.7z` 和 `SmartBpModuleManifest.json`，使用发布私钥生成模块清单的 P-256 ECDSA/SHA-256 分离签名。
15. 调用 `Installer/build_Installer_full.iss` 构建 full 安装包。
16. 计算 full 安装包 SHA-256，并生成包含其余七项发布资产大小与摘要的 `ReleaseAssets.json`，再生成其分离签名。
17. Release 工作流运行 `tools/Verify-ReleaseArtifacts.ps1`，校验签名、来源提交、版本、指纹、摘要、归档清单及 Full Installer 事务安装结果。

所有配置预期产物：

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

`ReleaseAssets.json` 对 Lite/Full 安装器、两份 `.sha256`、SmartBP 归档和模块 Manifest（含其签名）记录名称、字节大小和 SHA-256；自身及自身签名不纳入摘要表。`ReleaseAssets.json.sig` 与 `SmartBpModuleManifest.json.sig` 使用 P-256 ECDSA/SHA-256 签名，运行时公钥位于仓库 `SmartBpReleaseSigningPublicKey.pem` 并嵌入宿主。私钥只存放在开发者安全位置与 GitHub Actions Secret 中，不提交至仓库。

`neo-bpsys-wpf_Installer.exe` 是 lite 默认安装包，也是 updater 固定目标。它不包含 SmartBP 的 OpenCvSharp、PaddleOCR、PaddleInference 和具体实现 DLL。`neo-bpsys-wpf_Installer_full.exe` 是首次安装便利包，携带与独立发布归档完全相同的已签名 SmartBP `.7z` 和 Manifest。安装后由宿主原用户上下文调用事务安装入口，不直接复制模块文件或覆盖 `SmartBpModuleState.json`，不激活模块或启动 OCR；既有模型、CUDA、事务、Pending 和 LastKnownGood 状态由模块管理器按原契约保留。

`SmartBpModule.7z` 和 full 安装包必须来自同一个 `build\SmartBpModule` staging 目录，避免 release 模块包与 full installer 内置模块不一致。官方 SmartBP 模块 release artifact 是 `SmartBpModule.7z`；运行时仍兼容旧 `SmartBpModule.zip` 包。

`Directory.Build.props` 中的 `SmartBpRuntimeAbiVersion` 是 ABI 唯一可编辑来源。`Directory.Build.targets` 用该属性生成 Core ABI 常量，并从 `component.json.template` 生成每次构建使用的 `component.json`；本地 Debug 与发布使用同一值。`build.ps1` 从发布后的组件清单读取真实 `ModuleVersion` 和 ABI，写入 `SmartBpModuleManifest.json`、所有权清单及 Full Installer 预处理宏。Full Installer 的 ABI 与模块版本因此来自实际发布模块，而不是手工常量或宿主版本。

`SmartBpModuleAssemblyOwnership.json` 是加载器与发布裁剪共用的共享托管程序集规则。只从明确共享清单裁剪 Managed DLL，并比对程序集名称、公钥标记、文化和版本兼容性；Framework DLL 仅从 `Microsoft.NETCore.App` 与同级 `Microsoft.WindowsDesktop.App` runtime 路径共享。未列入规则的同名依赖、模块私有 DLL、Satellite 资源和 Native DLL按模块发布结果保留；不得按路径或文件名去重 Native runtime。`System.Drawing.Common` 由 SmartBP 自己保留 11.0.0 包版本，不再有冲突的 10.0.0 显式引用。

`neo-bpsys-wpf/Resources/SmartBpManagedAssets.json` 是托管/可变资产目录的单一清单，供模块完整性、更新/迁移保留规则和安装器排除规则共同读取。`build.ps1` 校验该清单并生成 `Installer/SmartBpManagedAssetDefines.generated.issinc` 与 `Installer/SmartBpManagedAssetCode.generated.issinc`；不要手工在代码和 Lite/Full 安装脚本中维护第二份目录列表。`Write-SmartBpModuleIntegrity` 根据最终 staging 文件自动生成 `Integrity.Files`：每项包含 `/` 分隔的相对 `Path`、字节 `Size` 和 `Sha256`。同一份清单同时嵌入包内 `component.json`、full 安装器文件和远程 `SmartBpModuleManifest.json`。清单不包含 `component.json` 自身，也不包含资产清单标注为用户数据、缓存、运行时或诊断数据的路径。所有权清单同样记录 ABI、模块版本、入口程序集和每个发布文件路径，卸载和旧目录清理以它证明删除边界。不要手工把生成的完整性清单写进模块项目源码；普通开发构建使用旧包关键文件探针。

清单大小随发布文件数量增长，与 DLL、模型的容量无关。本地及远端清单上限为 8 MiB（`SmartBpModuleConstants.MaxManifestBytes`），构建时对包内和远端清单执行相同字节数限制。运行时直接从 UTF-8 流反序列化，不先构造整份 UTF-16 字符串；本地清单在读取前检查长度，网络响应的缓冲上限同样覆盖无 Content-Length 的响应。网络 I/O 异步执行，JSON 解析和本地校验在后台执行；UI 版本标签复用成功加载时的版本，不重新读取或校验整份清单。

加载、解压导入及目标卷副本切换前在后台验证清单中的文件大小和 SHA-256，缺失、截断或等长内容损坏都不能进入模块运行时。页面路径检查只验证大小，不重复读取大型 DLL。旧包没有 `Integrity` 时保留旧格式，执行关键托管依赖、CPU native 库和内置区域配置探针；不生成伪摘要，也不改写旧清单。旧包探针不等价于完整逐文件校验，修复安装的新包才提供发布文件全量摘要。

SmartBP 模块通过在线下载、设置页导入或 SmartBP 页面手动导入 `.7z` / `.zip` 升级时，只替换模块程序文件；模块目录下的托管 OCR 资产根目录 `OCRModels/` 和 `tessdata/` 会原地保留。这里包含 PaddleOCR、RapidOCR 模型和 Tesseract traineddata。`Runtime/Paddle/cuda/`、`Runtime/Paddle/Dependencies/`、`Runtime/Paddle/Downloads/` 和 `PaddleRuntimeDownload/` 也作为已安装资产保留，覆盖 Paddle CUDA、CUDA/cuDNN 依赖和下载缓存；升级包带有同名文件时仍保留原有内容。lite/full 安装器使用相同的目录排除规则，full 更新默认复用已记录的模块位置。即使归档包误带同名资产目录，也不得覆盖用户已经下载好的 OCR 资产。

SmartBP 模块版本独立维护在模块源码的 `component.json.template`，`build.ps1` 从发布后的组件清单读取 `ModuleVersion` 并写入 `SmartBpModuleManifest.json`。更新检查使用已加载模块的 `component.json` 版本，通过 .NET `Version` 做数值比较，支持三段、四段日期版本；应用版本、模块版本和 Runtime ABI 是三个独立契约。

`tools/prepare_release.py` 以 GitHub 历史中含 `SmartBpModule.7z` 的 Release、Beta、Preview 和 Draft 为比较基线，解析每项资产实际 tag commit，并兼容旧提交中的 `component.json`。`tools/Get-SmartBpInputFingerprint.ps1` 对模块项目、ProductTour、Core 对外模型/接口、构建依赖及资产/程序集所有权契约做 Git blob 指纹；仅把模板的 `ModuleVersion` 替换为占位值，所以只改版本不会误触发下一次递增。源码输入变化、历史版本冲突或当前版本低于历史时，按上海日期 `yy.M.d` 递增；同日已有更高第四段时递增第四段。手动提高到高于历史的版本会保留；相同版本与相同输入重跑保持幂等。Release/Beta/Preview 共用版本空间。

## 自动版本与 Draft Release

GitHub Actions 的 `Build and draft` 只允许从 `main` 或 `dev` 手动触发。Release 准备作业与 `Sync dev branch with main` 使用同一 concurrency group，先刷新目标分支与 tags，再比较指纹。需要递增时，工作流通过 GitHub App 创建或更新只修改 `component.json.template` 的 PR，等待检查并按仓库规则使用 merge commit 合并；当前 `main` 规则集只允许该合并方式，不会绕过保护规则。检查、创建或合并失败时停止，不进入构建。合并成功后，后续作业重新 checkout 实际 merge commit SHA，确认最终源码指纹与版本仍匹配，再确认签名密钥及 tag，构建/验证资产并创建或更新 Draft Release。自动流程止于 Draft，不正式发布。

一次性配置：

1. 在 GitHub Actions Secret `SMARTBP_RELEASE_SIGNING_PRIVATE_KEY_PEM` 中配置发布 ECDSA 私钥 PEM。本机私钥文件保存在用户 `.codex/secrets/smartbp-release-signing-private.pem`；可在 PowerShell 中通过 `Get-Content -Raw (Join-Path $env:USERPROFILE '.codex\\secrets\\smartbp-release-signing-private.pem') | gh secret set SMARTBP_RELEASE_SIGNING_PRIVATE_KEY_PEM --repo PLFJY/neo-bpsys-wpf` 输入 Secret，不要复制或提交私钥。
2. 仅当自动版本 PR 需要写入分支时，配置 `SMARTBP_APP_ID` 与 `SMARTBP_APP_PRIVATE_KEY`。GitHub App 安装范围限于本仓库，权限为 Contents: Read and write、Pull requests: Read and write、Checks: Read、Commit statuses: Read。工作流生成仅持有这些权限的短期安装 token，并只等待必需检查；如果仓库要求的 review 或检查不允许该 App 合并，工作流应失败并由维护者按正常流程处理。
3. 不需要修改分支保护、自动合并或 Releases 设置，也不配置 GitCode 凭据。

创建 Draft 前的集中校验包含所有签名/摘要与来源信息；另会在 disposable Windows Actions runner 使用 Full Installer 的静默安装命令，将嵌入的模块归档送入生产事务入口，逐文件比对独立 `SmartBpModule.7z`，再由已安装宿主通过正式 `SmartBpModuleManager`、生产 ALC 和模块 DI 完成一次激活。安装器和 Runtime Probe 均有超时；校验运行在隔离的 AppData 下，失败时保留安装日志、应用日志和事务状态供 CI Artifact 下载，成功时清理隔离数据。该步骤不执行 OCR 推理或 GPU 硬件矩阵。

本机可对临时构建的已签名资产显式运行 `pwsh -File tools/Verify-ReleaseArtifacts.ps1 -BuildRoot <本地构建目录> -ExpectedCommit <40 位源码 SHA> -AllowLocalEndToEnd`。本地模式把应用、AppData 与临时文件放在 `%TEMP%` 验收目录下，并在 `%LOCALAPPDATA%` 创建唯一 SmartBP 模块验收目录（成功后清理，失败时保留）；该目录避开安装器禁止的 `%TEMP%` 模块目标。宿主通过进程环境变量 `NEO_BPSYS_APPDATA_ROOT` 显式选择本次隔离数据根，因为 Windows 的 `Environment.SpecialFolder.ApplicationData` 不随 `APPDATA` 环境变量重定向。它仍执行 Full Installer 事务入口、归档逐文件比对和生产 Runtime Probe；只应对隔离的本地测试包或一次性环境使用。制作本地测试安装包时可去掉安装器的注册表关联等机器范围动作。该校验不创建或发布 Release；CI 仍在 disposable Windows Actions runner 上运行，无需 `-AllowLocalEndToEnd`。

## Draft 发布与 GitCode 同步清单

1. 确认 `Build and draft` 按预期主程序版本和最终合并 SHA 完成，所有签名、清单和集中验证步骤通过。
2. 打开 Draft，确认 Tag 等于安装器 `ProductVersion`、目标 Commit 等于签名清单的 `SourceCommit`，补齐 Release Notes 后再手动正式发布。
3. 手动同步 GitCode 时使用相同 tag，并逐文件比对后上传上文九项资产；两份 `.sig`、`ReleaseAssets.json`、安装器及其 `.sha256` 均不能遗漏。
4. 确认 GitCode 的文件大小与 GitHub 完全相同。签名清单哈希和公钥验证用于发现遗漏、损坏或错误 tag；签名失败时客户端会降级到下一下载来源。

Phase 5 不触发真实自动 PR/合并，也不正式发布 Release；完整真实凭据流程和安装故障场景保留给明确授权的测试环境及 Phase 6。

模块下载 URL 使用本次构建确定的 release tag，也就是主程序 `ProductVersion`。正式 GitHub Actions 发布时同样读取安装包 `ProductVersion` 并作为 `tag_name`，因此 manifest 内不再保留 `{tag}` 占位。模块版本递增不会改变主程序版本或 release tag；在线更新仍查询当前主程序 tag 对应的模块 manifest。

SmartBP 模块打包使用仓库内官方 x64 7-Zip（`third_party/7zip/win-x64/7z.exe`），构建机器不需要安装 7-Zip。运行时解压由随应用发布的官方 7-Zip 完成（位于 `<AppBase>/Tools/7Zip/`），用户不需要单独安装 7-Zip。应用仅发布 `win-x64`。

插件包可以是 `.zip` 或 `.7z`，安装时同样由运行时归档服务探测并解压。`.bpui` / Designer v3 布局包导入导出行为不随 SmartBP/插件归档支持变化，仍按 BPUI 文档描述处理。

## Inno Setup

安装脚本：

```text
Installer/build_Installer.iss
```

lite 安装脚本从发布产物 exe 提取版本号，输出：

```text
build/neo-bpsys-wpf_Installer.exe
```

full 安装脚本：

```text
Installer/build_Installer_full.iss
```

输出：

```text
build/neo-bpsys-wpf_Installer_full.exe
```

安装包允许 x64 compatible 架构，lite 安装包复制 publish 目录全部内容和 LICENSE。full 安装包额外携带 SmartBP 压缩包、外部 Manifest 和签名，提供模块安装路径页面；安装完成后调用正在安装用户的宿主 CLI 事务入口。模块归档先暂存在所选模块目标卷，再由宿主复制到同卷已验证缓存并删除安装器副本；开始复制前按归档、缓存、解压与事务回滚需求预检目标卷空间，空间不足时明确停止。安装阶段沿用既有目录安全、Pending 恢复、模型/CUDA 资产和 LKG 保护。两份安装器共用 `SmartBpModuleOwnership.issinc`：拒绝系统目录、驱动器根目录、安装目录、AppData、Temp、reparse point 和不安全重叠；目标仅接受不存在、空目录或有 SmartBP 证据的目录。应用/离线安装/卸载共用跨进程 SmartBP 生命周期锁；等待超时会保留模块和数据并记录诊断。卸载仅删除所有权清单确认的程序文件；明确同意删除数据时再按托管资产清单清理 OCR/CUDA 资产。选择保留时留下用户资产和模块身份，未知文件、旧版无清单目录和路径别名始终保留。HKCU 路径不作为无状态文件时的删除回退，日志会记录安装/卸载账户及 AppData；卸载的数据删除提示明确指向当前 Windows 账户。`InitializeSetup` 调用 `Dependency_AddDotNet100Desktop`，依赖脚本检查 `Microsoft.WindowsDesktop.App` 10.0.9 或更高修订。

## 构建配置

主项目定义：

```xml
<Configurations>Debug;Release;Beta;Preview</Configurations>
```

| 配置 | 行为 |
| --- | --- |
| Release | 默认正式构建 |
| Beta | 定义 `BETA`，版本后缀 `-beta`，`IsFindPreRelease` 默认 true |
| Preview | 定义 `PREVIEW`，版本后缀 `-preview`，优化关闭、调试符号开启 |
| Debug | 开发调试 |

`App.xaml.cs` 的启动更新检查条件为 `#if !DEBUG && !PREVIEW`，与项目定义的 `PREVIEW` 一致。Debug 和 Preview 不编译该检查分支。

## 版本概念

| 概念 | 位置 | 说明 |
| --- | --- | --- |
| 应用版本 | `neo-bpsys-wpf.csproj` 的 `VersionPrefix/VersionSuffix` | 应用发布版本 |
| BuildMeta | 构建脚本传入 `/p:BuildMeta=$GitHash` | 写入 `InformationalVersion` |
| 插件 API 版本 | 插件 `manifest.yml` 的 `apiVersion` | 宿主加载兼容性判断 |
| PluginSdk 源码引用版本 | 插件项目引用的 `neo-bpsys-wpf.PluginSdk` 仓库提交 | 编译和打包 SDK 来源 |
| 插件自身版本 | 插件 `manifest.yml` 的 `version` | 市场更新比较 |

应用版本迭代：首位用于大型重构/重大更改（例如赛事规则或 UI 重构）；第二位用于重大模块更新或第三位满十跟进；第三位随新 Feature 递增；BuildMeta 使用 git 短 hash，本地构建为 local。此规则与主项目注释一致。

v3 起不再发布 PluginSdk NuGet 包，也不再通过 GitHub Actions 推送 PluginSdk nupkg。插件开发应 clone 本仓库并用 `ProjectReference` 引用 `neo-bpsys-wpf.PluginSdk`，必要时固定到具体 git 提交。
