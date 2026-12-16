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

3D 工作台的独立 Host 位于 `neo-bpsys-wpf.Scene3D.Host`。主项目 Build/Publish 会构建它并复制到 `Scene3DHost`，包括 `wwwroot` 及本地解码器。Web 客户端使用 pnpm frozen lockfile 构建；`Scene3DSkipWebBuild=true` 仅允许 Debug 复用已有产物，正式发布禁止跳过。运行时不捆绑 ASP.NET Core Runtime 或 Chromium，用户通过页面按需安装系统运行时。`build.ps1` 在打包前检查 Host、入口 HTML、JS 和解码器是否齐全。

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
3. 按 `win-x64`、`SelfContained=false` 执行主应用 `dotnet restore`。
4. 按同一 RID 和 self-contained 配置执行内置插件 `TeamJsonMaker` 的 `dotnet restore`。
5. 按同一 RID 和 self-contained 配置执行主应用 `dotnet publish`。
6. 检查 `neo-bpsys-wpf.exe` 是否存在。
7. 从 `neo-bpsys-wpf.exe` 的 `ProductVersion` 读取本次 tag。
8. 调用 `Installer\Inno Setup 6\ISCC.exe` 构建 lite 安装包。
9. 计算 `neo-bpsys-wpf_Installer.exe.sha256`。
10. 按 `win-x64`、`SelfContained=false` 执行 SmartBP 模块项目 `dotnet restore`。
11. 按同一 RID 和 self-contained 配置执行 SmartBP 模块项目 `dotnet publish` 到 `build\SmartBpModule`。
12. 读取模块 staging 的 `component.json` 版本，在剔除宿主已提供的文件后生成 `Integrity.Version = 1` 文件清单并写回 staging 清单。
13. 用仓库内官方 x64 7-Zip（`third_party/7zip/win-x64/7z.exe`）从同一 staging 目录生成 `SmartBpModule.7z` 和 `SmartBpModuleManifest.json`。
14. 调用 `Installer/build_Installer_full.iss` 构建 full 安装包。
15. 计算 `neo-bpsys-wpf_Installer_full.exe.sha256`。

所有配置预期产物：

```text
neo-bpsys-wpf_Installer.exe
neo-bpsys-wpf_Installer.exe.sha256
neo-bpsys-wpf_Installer_full.exe
neo-bpsys-wpf_Installer_full.exe.sha256
SmartBpModule.7z
SmartBpModuleManifest.json
```

`neo-bpsys-wpf_Installer.exe` 是 lite 默认安装包，也是旧 updater 固定目标。它不包含 SmartBP 的 OpenCvSharp、PaddleOCR、PaddleInference 和具体实现 DLL。`neo-bpsys-wpf_Installer_full.exe` 是首次安装便利包，包含 lite 应用和 SmartBP 模块归档；安装时调用宿主现有归档导入方法完成身份及完整性校验、目录替换和状态写入。

`SmartBpModule.7z` 和 full 安装包必须来自同一个 `build\SmartBpModule` staging 目录，避免 release 模块包与 full installer 内置模块不一致。官方 SmartBP 模块 release artifact 是 `SmartBpModule.7z`；运行时仍兼容旧 `SmartBpModule.zip` 包。

`build.ps1` 的 `Write-SmartBpModuleIntegrity` 根据最终 staging 文件自动生成 `Integrity.Files`：每项包含 `/` 分隔的相对 `Path`、字节 `Size` 和 `Sha256`。同一份清单同时嵌入包内 `component.json`、full 安装器文件和远程 `SmartBpModuleManifest.json`。清单不包含 `component.json` 自身，也不包含可变资产 `OCRModels/`、`tessdata/`、`AI/`、`Runtime/Paddle/cuda/`、`Runtime/Paddle/Dependencies/`、`Runtime/Paddle/Downloads/`、`PaddleRuntimeDownload/`。不要手工把生成的清单写进模块项目源码中的 `component.json`；普通开发构建仍使用旧包关键文件探针。

清单大小随发布文件数量增长，与 DLL、模型的容量无关。本地及远端清单上限为 8 MiB（`SmartBpModuleConstants.MaxManifestBytes`），构建时对包内和远端清单执行相同字节数限制。运行时直接从 UTF-8 流反序列化，不先构造整份 UTF-16 字符串；本地清单在读取前检查长度，网络响应的缓冲上限同样覆盖无 Content-Length 的响应。网络 I/O 异步执行，JSON 解析和本地校验在后台执行；UI 版本标签复用成功加载时的版本，不重新读取或校验整份清单。

加载、解压导入及目标卷副本切换前在后台验证清单中的文件大小和 SHA-256，缺失、截断或等长内容损坏都不能进入模块运行时。页面路径检查只验证大小，不重复读取大型 DLL。旧包没有 `Integrity` 时保留旧格式，执行关键托管依赖、CPU native 库和内置区域配置探针；不生成伪摘要，也不改写旧清单。旧包探针不等价于完整逐文件校验，修复安装的新包才提供发布文件全量摘要。

SmartBP 模块通过在线下载、设置页导入或 SmartBP 页面手动导入 `.7z` / `.zip` 升级时，只替换模块程序文件；模块目录下的托管 OCR 资产根目录 `OCRModels/` 和 `tessdata/` 会原地保留。这里包含 PaddleOCR、RapidOCR 模型和 Tesseract traineddata。`Runtime/Paddle/cuda/`、`Runtime/Paddle/Dependencies/`、`Runtime/Paddle/Downloads/` 和 `PaddleRuntimeDownload/` 也作为已安装资产保留，覆盖 Paddle CUDA、CUDA/cuDNN 依赖和下载缓存；升级包带有同名文件时仍保留原有内容。lite/full 安装器使用相同的目录排除规则，full 更新默认复用已记录的模块位置。即使归档包误带同名资产目录，也不得覆盖用户已经下载好的 OCR 资产。

SmartBP 模块版本由 GitHub Actions 在构建时注入，不跟随宿主程序版本自动递增。`tools/PrepareRelease.cs` 读取上一次有效 Release 的模块 manifest，并只比较 SmartBP 模块源码及 Core 模块契约相关路径；有变化时使用当天日期版本，同日重复发布递增修订号，无相关变化时沿用上次版本。`build.ps1 -SmartBpModuleVersion` 将该值传给模块构建，模块项目源码的 `component.json.template` 不保存发布状态。更新检查继续使用模块 `component.json` 的版本，以 .NET `Version` 做数值比较，支持 `26.10.19` 和 `26.10.19.1` 这样的三段、四段版本号。full 安装器通过宿主归档导入写入 `SmartBpModuleState`，使用模块清单中的实际模块版本。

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

安装包允许 x64 compatible 架构，lite 安装包复制 publish 目录全部内容和 LICENSE。两个安装脚本对应用文件使用 Inno Setup `ignoreversion`，允许覆盖安装较低版本以支持更新回滚。full 安装包额外携带 `SmartBpModule.7z`，安装后通过 `--install-smartbp-offline` 调用现有归档导入方法，并提供模块安装路径页面。模块路径会阻止 Program Files、Program Files (x86)、Windows、System32、驱动器根目录等不适合写入或维护的位置。`InitializeSetup` 调用 `Dependency_AddDotNet100Desktop`，依赖脚本检查 `Microsoft.WindowsDesktop.App` 10.0.9 或更高修订。卸载时默认保留可独立复用的 SmartBP 模块，并分别询问是否删除模块和 `%APPDATA%\neo-bpsys-wpf` 用户数据。

## 构建配置

主项目定义：

```xml
<Configurations>Debug;Release;Beta;Preview</Configurations>
```

| 配置 | 行为 |
| --- | --- |
| Release | 默认正式构建 |
| Beta | 定义 `BETA`，产品版本使用 `beta-` 前缀和 Git 短提交号，`IsFindPreRelease` 默认 true |
| Preview | 定义 `PREVIEW`，产品版本使用 `preview-` 前缀和 Git 短提交号，优化关闭、调试符号开启 |
| Debug | 开发调试 |

`App.xaml.cs` 的启动更新检查条件为 `#if !DEBUG && !PREVIEW`，与项目定义的 `PREVIEW` 一致。Debug 和 Preview 不编译该检查分支。

## 版本概念

| 概念 | 位置 | 说明 |
| --- | --- | --- |
| 主程序版本 | 根目录 `Directory.Build.props` 的 `Major`、`Season`、`Essence`、`Feature`、`Patch` | 主程序版本号唯一手动维护入口，组合为四段数字版本 |
| 插件 API 版本 | 插件 `manifest.yml` 的 `apiVersion` | 宿主加载兼容性判断 |
| PluginSdk 源码引用版本 | 插件项目引用的 `neo-bpsys-wpf.PluginSdk` 仓库提交 | 编译和打包 SDK 来源 |
| 插件自身版本 | 插件 `manifest.yml` 的 `version` | 市场更新比较 |

主程序版本格式为 `v{Major}.{Season}.{Essence}.{Revision}`，其中 `Revision = Feature × 1000 + Patch`。初始值为 Major=3、Season=46、Essence=1、Feature=1、Patch=0，生成 `v3.46.1.1000`。Patch 固定占用 Revision 的后三位（0–999）；Feature 从 1 开始且可超过 9，Revision 不超过 Windows FileVersion 单段上限 65535。Revision、VersionPrefix、Version、FileVersion 和 InformationalVersion 均自动派生，不手动维护；AssemblyVersion 保持 `3.0.0.0`。

| 更新类型 | 版本变化 |
| --- | --- |
| Bug Fix、小型改进、常规维护 | Patch++ |
| 功能更新 | Feature++，Patch=0 |
| 新精华 | Essence 更新，Feature=1，Patch=0 |
| 新赛季 | Season 和 Essence 更新，Feature=1，Patch=0 |
| 架构代际升级或标志性重大更新 | 由维护者决定是否递增 Major |

Release 产品版本为 `v3.46.1.1000`；Beta 和 Preview 分别为 `beta-v3.46.1.1000.{Git短提交号}` 和 `preview-v3.46.1.1000.{Git短提交号}`。官方构建脚本通过 `git rev-parse --short=7 HEAD` 注入提交号，普通直接构建未指定 `BuildMeta` 时使用 `local`。数字 FileVersion 不包含通道或提交号。Release 标题分别为 `Release-v...`、`Beta-v...` 和 `Preview-v...`，发布 tag 取主程序 `ProductVersion`。主程序更新器按 tag 字符串是否相等判断更新，允许通过发布旧 tag 回滚。正式版本每次对外发布的新构建都必须更新数字版本；Feature 与 Major 根据更新内容由维护者决定，不按提交数或 Commit 类型自动递增。

v3 起不再发布 PluginSdk NuGet 包，也不再通过 GitHub Actions 推送 PluginSdk nupkg。插件开发应 clone 本仓库并用 `ProjectReference` 引用 `neo-bpsys-wpf.PluginSdk`，必要时固定到具体 git 提交。
