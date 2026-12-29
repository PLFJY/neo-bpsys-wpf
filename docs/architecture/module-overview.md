# 模块总览

## V4 当前编译边界

- [Core](../../neo-bpsys-wpf.Core/neo-bpsys-wpf.Core.csproj) 包含 V4 的 Match、Game、Team、GameTeam、Member、Player 和 ScoreV3，以及沿用的 V3 布局、包格式、行为运行时和注册契约。比分行的旧显示模型已排除。比赛对象关系见[共享数据](shared-data-and-state.md)。
- [主 WPF 项目](../../neo-bpsys-wpf/neo-bpsys-wpf.csproj) 当前启动 Modern MainWindow 与 Home，注册简化的 SharedDataService、设置、布局包服务和导航。以项目文件的 `V4 pending modules` 及 `App.Services.xaml.cs` 实际注册项判断可用入口。
- 旧业务页及 ViewModel、Classic、Designer、前台窗口、插件宿主、SmartBP 宿主接入、Spout2 和 3D 后台集成已纳入主项目编译。3D 模块未注册，保留共用的 ASP.NET Core 运行时服务。编译恢复不代表 Host/DI、页面导航和运行时绑定已接通。TeamInfoPage 及相关 ViewModel 暂不参与编译，历史启动和共享逻辑继续保存在 *.V4Pending.cs。
- 主程序已拆离 ProductTour 项目引用、教程导航接口、页面教程触发和 SmartBP 教程注册。公告中心仅链接 TutorialActivity.cs，当前宿主不启动教程。Tutorial、*.Tutorials.cs、*.TutorialRuntime.cs 与 App.Tour.xaml.cs 保留源码但不参与主项目编译。
- 旧 ScoreV2 模型与 MatchScoreService 已删除。队伍库、比赛库、比赛生命周期、全局 BP 编排及业务界面待维护者完成，见[当前能力边界](../known-limitations-and-roadmap.md)。

## 项目与主要入口

| 任务 | 源码入口 |
| --- | --- |
| 后台 WPF、Host/DI | `neo-bpsys-wpf/Views`、`ViewModels`、`Controls`、`App*.cs` |
| 公共模型、注册、布局与行为 | `neo-bpsys-wpf.Core/Models`、`Abstractions`、`Extensions/Registry`、`Services/FrontedLayout` |
| 前台输出与编辑器 | 主项目 `FrontedWindowService`、`Services/FrontedDesigner`、`Views/FrontedDesigner`，及 Core 的 renderer、包管理器与行为宿主 |
| BP 引导 | 主项目 `GameGuidanceService` 和 `GameRule.json` |
| SmartBP 识别、赛后 OCR 和原生依赖 | `neo-bpsys-wpf.SmartBp.Module`；主项目 `Services/SmartBpModule` 保存安装与加载逻辑 |
| 插件、打包与公开契约 | `neo-bpsys-wpf.PluginSdk`、`neo-bpsys-wpf.V3SourceGenerator`、`neo-bpsys-wpf.ExamplePlugin`、`Built-inPlugins` 及主项目 `PluginService` |
| Spout2 与 3D | 主项目 `Services/Spout2`、`Services/Scene3D`；`neo-bpsys-wpf.Scene3D.Host` 为独立渲染 Host 和 Web 客户端 |
| 教程与导览 | `neo-bpsys-wpf.ProductTour` 和主项目 `Tutorial` |
| 调试工具和回归 | `neo-bpsys-wpf.CropDebugger`、`neo-bpsys-wpf.ModernControlsGallery`、`neo-bpsys-wpf.Tests`；测试入口见[验证与调试](../build/testing-and-debugging.md) |

项目集合见 [Solution](../../neo-bpsys-wpf.slnx)。按任务选择主文档见[内部索引](../README.md)。
