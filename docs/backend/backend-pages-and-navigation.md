# 后台页面与导航

## V4 开发基线

[ConfigureServices](../../neo-bpsys-wpf/App.Services.xaml.cs) 当前注册 HomePage、SettingsPage 与各自的 ViewModel，以及比赛管理、比赛控制、输出、设计和插件工作区。设置页使用更新、下载、归档、文件选择、文件关联、重启状态和 SmartBP 模块管理服务。设计时保留无参构造函数，运行时由 DI 解析有参构造函数。宿主还注册 MainWindow、MainWindowViewModel 和 IBackendNavigationService。MainWindow 将独立 RootFrame 放在 RootNavigation 的 Content 中，用 AttachNavigationHost 连接根宿主；主窗口 ViewModel 从注册树生成菜单，App 启动后导航到 Home。核心业务页（TeamInfoPage 除外）、Classic 模式和插件导航适配器已恢复编译，Host 注册与运行入口仍按当前 ConfigureServices 判断。主程序不再接入 ProductTour 页面教程与导航接口。见[模块总览](../architecture/module-overview.md)。

## 后台页面注册

后台页面是 WPF `Page`，通过 `BackendPageInfo` 标注：

```csharp
[BackendPageInfo(
    "page-id",
    "LocalizationOrDisplayName",
    SymbolRegular.Settings24,
    BackendPageCategory.External)]
public partial class MyPage : Page
{
}
```

注册使用：

```csharp
services.AddBackendPage<MyPage, MyPageViewModel>();
```

`AddBackendPage` 会读取特性、检查 ID 重复、写入 `BackendPagesRegistryService.Registered`，并以 singleton 注册页面和 ViewModel。

BackendPageCategory 的 Internal 和 External 决定根菜单与页脚菜单。ModernNavigationView 是呈现 Content 的模板化控件；使用历史时显式组合 ModernFrame，局部 LocalTabs 同样拥有自己的 Frame。见[导航控件](modern-navigation-view.md)。

## 树状静态注册

旧页面不增加字段时仍直接属于 `root`，原 `AddBackendPage<TView,TViewModel>()` 保持 Page / ViewModel 的 singleton 生命周期和 DataContext 注入。页面可显式声明所属节点及同级 `Order`：

```csharp
[BackendPageInfo("pick", "PickPage", SymbolRegular.Person24, NavigationId = "live")]
public partial class PickPage : Page { }

[BackendNavigationInfo("live", "LiveWorkspace", ParentId = "root", DefaultChildId = "pick")]
public partial class LiveWorkspace : UserControl { }

services.AddBackendNavigation<LiveWorkspace>();
services.AddBackendPage<PickPage, PickPageViewModel>();
```

Navigation 节点使用 UserControl，可混合包含子 Navigation 与 Page；普通 Page 仍可直接属于根。`BuildTree()` 在 Host 注册后验证父节点、重复 ID / 类型、循环及默认直接子项。ID 不区分大小写，`root` 保留给根导航。节点按 Order 排列，同序保留两种注册扩展的实际调用顺序。Registry 只保存元数据，不保存运行时视觉控件；菜单的名称、图标和目标类型由该树生成，不再手写第二份路由表。

## 运行时宿主与路由

MainWindow 用 `AttachNavigationHost(RootNavigation, RootFrame)` 连接根。子节点在自身 Loaded 中注册已有的 NavigationView / Frame，在 Unloaded 中释放 lease；重新 Loaded 时重新注册：

```csharp
private IDisposable? _navigationLease;

private void OnLoaded(object sender, RoutedEventArgs e) =>
    _navigationLease ??= navigationService.RegisterNavigationHost("live", LocalNavigation, LocalFrame);

private void OnUnloaded(object sender, RoutedEventArgs e)
{
    _navigationLease?.Dispose();
    _navigationLease = null;
}
```

宿主必须与静态节点对应，根及各子节点使用不同控件和 Frame。嵌入宿主内容根显式声明 `ModernScroll.Ownership="Self"`，让其局部 Frame 拥有内容视口。注册时若菜单为空且无 ItemsSource，服务从该节点的直接子项自动生成菜单。现有自定义菜单可由调用方提供。单个 singleton Page 不能同时出现在两个 Frame 中。

业务调用仍为 `Navigate(typeof(PickPage))` 或 `Navigate("pick")`；需要等待呈现时使用 `await NavigateAsync(typeof(PickPage), parameter, cancellationToken)`。服务沿 Registry 路径激活尚未显示的祖先，等待其 Frame 的 Loaded / NavigationCompleted，然后从明确注册的局部宿主继续。已处于目标路径公共前缀的宿主不重复导航。祖先存在但未在 Loaded 注册宿主时报告明确失败，不通过固定延迟轮询。

同步 `Navigate` 返回请求是否接受，未完成的异常记入日志；异步方法等待最终内容 Loaded、转场完成并可接收消息后返回。取消返回 false；`NavigationFailed` 可通过 Handled 将失败转为 false，未处理异常由异步调用方观察。重复的同目标请求合并等待；后发请求取消前一个等待。`PageChanged` 仅在最终页面就绪后发布。手动点击与代码导航走同一服务路径。

`Navigate(Type, object)` 保留 V3 的 DataContext 替换语义；`NavigateAsync` 的 parameter 是导航参数，不覆盖 DI ViewModel。已注册类型必须由 DI 提供；未注册根页面保留旧 Type 导航的 Activator 路径。保留的 V3 Classic 模式 `IsNavigationEnabled=false`，导航调用返回 false，原有独立窗口流程不变。

应用服务以完整路由拥有 Back / Forward 历史。注册的 Frame 禁用自己的 Journal；独立使用的 Frame 仍可以拥有历史。一次跨多级跳转只记录一条路由，返回时恢复原深层目标和 Frame 所有的滚动/有效焦点。每个 Navigation 节点记住最后子路由；首次进入使用 DefaultChildId 或第一个子项。编辑文档、时间轴、选中对象及画布视口属于业务 VM / 编辑会话，不放入通用路由对象。导航离开前允许最深页面取消跨工作空间跳转。

`IBackendNavigationService` 与 `IBackendNavigationView` 不继承 WPF-UI 接口。保留的 V3 插件调用经 `WpfUiNavigationServiceAdapter` 转发到同一服务；adapter 不拥有历史，Get/SetNavigationControl 不支持。不得将 WPF-UI INavigationView 作为新控件基类或路由宿主。

## 图标

`BackendPageInfo.Icon` 类型是 WPF-UI 的 `SymbolRegular`，后台代码中需要创建图标对象时，当前安全模式可参考 `MainWindow.xaml.cs`：

```csharp
new SymbolIcon(SymbolRegular.Info24, 24D)
```

或：

```csharp
new SymbolIcon { Symbol = SymbolRegular.ArrowExit20 }
```

这些是 WPF UI 对象，必须在 UI 线程创建或访问。后台任务需要更新 UI 时应回到 `Application.Current.Dispatcher`。

## 常见坑

1. 页面和 ViewModel 当前默认是 singleton。把它们改成 transient 可能导致导航状态、事件订阅和绑定行为变化。
2. 页面显示名多数经 `lex:Loc` 本地化。新增用户可见文本时不要直接硬编码中文或英文。
3. 后台页面注册必须在 Host build 前完成；插件页面只能在插件 `Initialize` 中注册。
4. 页面 ID 和前台窗口 ID 都要全局唯一，插件也共享同一个注册表。

## V3 宿主集成参考

保留的 ApplicationHostService 按设置选择 Modern 或 [Classic](classic-mode.md)。Modern 预热逐页解析 DI singleton，在 Dispatcher 进行离树 Measure / Arrange，首次导航时复用这些页面。预热不触发 Loaded、教程或 GameGuidance；SmartBP、插件和 3D 工作区仍按激活加载。市场首次查询与布局包枚举由实际完成呈现的视图发起。当前 V4 启动入口直接显示 MainWindow。
