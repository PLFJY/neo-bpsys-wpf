# 后台页面与导航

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

## 分类

`BackendPageCategory` 用于区分页面出现在内部导航还是外部/设置区域。内置页面在 `App.Services.xaml.cs` 中按注释分为：

| 分类注释 | 页面 |
| --- | --- |
| Internal | Home、队伍、地图 BP、Ban、Pick、天赋、比分、赛后数据 |
| External | 设置、前台管理、插件、SmartBP |

插件页面通常用 `External`，除非明确要进入某个宿主内部区域。

## 导航宿主与创建

MainWindow 的 RootNavigation 使用项目自定义 [ModernNavigationView](modern-navigation-view.md)，并将独立 `RootFrame` 作为 Content。控件是模板化 ContentControl，不再实现 WPF-UI INavigationView；根业务路由由 `IBackendNavigationService` 直接驱动 RootFrame，通过 `AttachNavigationHost` 连接。ModernNavigationView 默认模板不创建 Frame；局部 LocalTabs 也会显式组合各自的 `ModernFrame`。全局导航菜单由 DI 注册表创建项目自有 `ModernNavigationViewItem`；WPF-UI `NavigationViewItem` 输入适配仅用于旧插件或未迁移调用方，WPF-UI 其他控件仍按原方案使用。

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

`Navigate(Type, object)` 保留 V3 的 DataContext 替换语义；`NavigateAsync` 的 parameter 是导航参数，不覆盖 DI ViewModel。已注册类型必须由 DI 提供；未注册根页面保留旧 Type 导航的 Activator 路径。Classic 模式 `IsNavigationEnabled=false`，导航调用返回 false，原有独立窗口流程不变。

应用服务以完整路由拥有 Back / Forward 历史。注册的 Frame 禁用自己的 Journal；独立使用的 Frame 仍可以拥有历史。一次跨多级跳转只记录一条路由，返回时恢复原深层目标和 Frame 所有的滚动/有效焦点。每个 Navigation 节点记住最后子路由；首次进入使用 DefaultChildId 或第一个子项。编辑文档、时间轴、选中对象及画布视口属于业务 VM / 编辑会话，不放入通用路由对象。导航离开前允许最深页面取消跨工作空间跳转。

`IBackendNavigationService` 与 `IBackendNavigationView` 不继承 WPF-UI 接口。旧插件调用经 `WpfUiNavigationServiceAdapter` 转发到同一服务；adapter 不拥有历史，Get/SetNavigationControl 不支持。不得将 WPF-UI INavigationView 作为新控件基类或路由宿主。

不要导航时手动 new Page，页面与 VM 已由 DI 以 singleton 注册。ApplicationHostService 根据 IsClassicMode 选择 ClassicBackendWindow 或 Modern MainWindow；Modern 显示后导航 Home。启动遮罩结束后，ApplicationHostService 在 Dispatcher 空闲优先级从 DI 预取 Pick/Ban 等含 CharacterSelector 的页面实例，仅创建缓存、不切换页面，以降低首次导航的同步控件创建卡顿。Classic 页管理弹窗与共享状态边界见[classic-mode.md](classic-mode.md)。

插件市场首次查询与布局包首次枚举在所属视图及祖先导航完成呈现后启动，不在 ViewModel 构造中发起。离页前未完成呈现的视图不启动查询，返回时可再次等待呈现；既有显式刷新和业务命令不延后。市场同源查询防重入，切源期间串行请求最新源，旧源响应不覆盖当前列表；布局包仅发布最新刷新请求的结果。

主窗口 InfoBar 由 `BannerPresenter` 在现有浮层位置呈现，250 ms 入场、167 ms 退场，不参与主页面布局；关闭立即停止接收输入，退场完成后折叠，快速反向从当前状态继续。揭示进度使用持久的内部基值，移除动画时钟后仍保持打开时的完整高度与透明度，关闭后可再次打开。公告层同样支持中断与反向，卸载清除动画及订阅。主题透明度过渡由最近启用的祖先统一执行，避免父子层重复叠加。自有动效遵从已持久化的应用 Motion 配置（Windows 偏好只参与首次初始化），WPF-UI 自带按钮、Snackbar 和 ContentDialog 不叠加额外动画。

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

## 首次导航预热

`ApplicationHostService` 在现代后台窗口显示前，逐页从现有 DI 解析内置 Home、队伍、地图、Ban、Pick、天赋、比分、赛后数据和设置页，并在 UI Dispatcher 执行脱离视觉树的 Measure / Arrange。预热构造、绑定和常用模板布局，复用随后导航的 singleton 实例；不临时导航页面，不把 Page 放进非法宿主，不触发 Loaded、教程、GameGuidance 或 NavigationCompleted。每页之间让 Dispatcher 处理已排队的绑定任务；异常按页记录，继续正常启动。代价是将这些页面的首次构造及模板成本前移至启动阶段，不能消除首次真实 Loaded 时业务查询或外部资源加载的成本。

经典模式保持原流程。插件、SmartBP 模块、3D WebView 和其他外部工作区继续按真实激活加载，避免预热启动外部运行时或改变插件生命周期。预热不重写 Frame 缓存模式及 DI 生命周期。
