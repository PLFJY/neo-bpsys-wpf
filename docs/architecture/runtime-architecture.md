# 运行时架构

## V4 开发基线

主应用以 `net10.0-windows10.0.20348` 为目标，沿用 WPF、WPF-UI、Generic Host、DI 和 WPFLocalizeExtension。主程序当前提供 [MainWindow](../../neo-bpsys-wpf/Views/Windows/MainWindow.xaml) 与 Home；外围模块的编译状态见[模块总览](module-overview.md)。

[App.OnStartup](../../neo-bpsys-wpf/App.xaml.cs) 按下列顺序启动：

1. 通过 `Host.CreateDefaultBuilder` 和 [ConfigureServices](../../neo-bpsys-wpf/App.Services.xaml.cs) 构建 Host，发布到 `IAppHost.Host`。当前注册设置与启动迁移服务、Core 布局包服务、共享状态、后台导航、MainWindow 及 Home。
2. 加载配置，使用 Settings 提供的 CultureInfo 设置本地化及 `CurrentLanguage`。启动应用深色主题；主题事件同步图标字典。资源规则见[本地化](../resources/localization.md)。
3. 启动 Host，从 DI 解析并显示 MainWindow，调用 `IBackendNavigationService` 导航 Home，设置 `Running` 并发出 `AppStarted`。
4. 退出时先发出 `AppStopping`，再停止、释放并清空 Host。Dispatcher 未处理异常入口当前将异常写到调试输出。

`SettingsHostService` 仍处理 Config.json、设置重置与语言通知。文件路径、路径占位及访问方式见[设置与用户数据](../resources/settings-paths-and-data.md)。

## 保留的 V3 宿主实现

[App.V4Pending.cs](../../neo-bpsys-wpf/App.V4Pending.cs) 和 [App.Services.V4Pending.cs](../../neo-bpsys-wpf/App.Services.V4Pending.cs) 保留旧启动和注册链，当前从主项目编译排除。该链曾处理单实例与 BPUI 文件激活、日志与运行状态、Modern/Classic Shell 选择、公告、更新和插件扫描。模块细节见 [故障收集](../diagnostics/crash-collection.md)、[公告](remote-announcements.md)、[插件宿主](../plugin/plugin-system.md)及[后台导航](../backend/backend-pages-and-navigation.md)。

插件恢复接入时仍需在 Host build 前完成其 DI 注册。SmartBP 的模块加载、原生依赖和页面接入由[模块文档](../business/smartbp-and-ocr.md)说明。
