# 验证与调试

验证方式和新增资产授权见[开发验证与测试资产政策](testing-guidelines.md)。

## 构建入口

| 范围 | PowerShell 命令 |
| --- | --- |
| 核心模型及 Core 服务 | `dotnet build .\neo-bpsys-wpf.Core\neo-bpsys-wpf.Core.csproj` |
| V4 WPF 启动基线 | `dotnet build .\neo-bpsys-wpf\neo-bpsys-wpf.csproj` |
| Core 现有回归测试 | `dotnet build .\neo-bpsys-wpf.Tests\neo-bpsys-wpf.Tests.csproj` |

启动 WPF 基线可在 IDE 中以主项目调试，或使用 `dotnet run --project .\neo-bpsys-wpf\neo-bpsys-wpf.csproj --no-build` 启动已构建的 Debug 版本。主项目仍会构建 Scene3D Host，其 Web 依赖和 Debug 复用选项见[构建文档](build-release-and-versioning.md#3d-工作台前端构建)。待迁移模块的编译范围见[模块总览](../architecture/module-overview.md)。

## 现有测试 runner

Tests 只引用 Core。xUnit v3 直接运行程序集，按改动选相关类：

```powershell
dotnet build .\neo-bpsys-wpf.Tests\neo-bpsys-wpf.Tests.csproj
dotnet .\neo-bpsys-wpf.Tests\bin\Debug\net10.0-windows10.0.20348\neo-bpsys-wpf.Tests.dll -class '*FrontedLayoutPackageImporterTest'
```

省略 `-class` 可运行整个精简后的工程。若 `dotnet test` 的 VSTest/MTP 入口失败，可直接使用上述 runner。构建完成后再运行以免锁定输出。归档测试使用随项目复制的 x64 7-Zip。

## 调试入口

- 启动或导航问题先检查 `App.OnStartup`、已注册页面与 WPF 调试输出。V4 基线的异常入口和 V3 文件日志链见[运行时架构](../architecture/runtime-architecture.md)。V3 故障复现可补充版本、构建类型、插件列表、日志和操作步骤；配置可能包含本机路径。
- SmartBP 恢复接入后，先核对 OCR 模型、显式 Provider、捕获帧、文本坐标和列归属。模块和原生依赖诊断见 [SmartBP/OCR](../business/smartbp-and-ocr.md)。`OpenCvSharpExtern` 缺失时检查运行时及架构是否与 native DLL 匹配。
- 前台恢复接入后，先核对窗口注册、活动包、窗口 JSON 和模板加载。插件控件还要核对 `plugin:{PackageId}/{ControlTypeName}`、manifest、插件加载和安装后的重启状态。见[窗口源码入口](../frontend/fronted-window-system-deep-dive.md)及[插件宿主](../plugin/plugin-system.md)。
