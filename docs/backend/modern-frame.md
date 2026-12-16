# ModernFrame

`ModernFrame` 是项目本地的现代内容宿主，位于 `neo-bpsys-wpf/Controls/Modern/Frame/`，命名空间为 `neo_bpsys_wpf.Controls.Modern.Frame`。它参考了 iNKORE.UI.WPF.Modern 的 Frame / NavigationTransitionInfo 设计，但不依赖 iNKORE 包，也不导入完整控件库。

## 目标

- 为 `ModernNavigationView` Left 模式承载后台主导航页面。
- 为 `ModernNavigationView` Top 模式承载类标签页内容。
- 为 `PluginPage`、`FrontManagePage` 等局部内容切换提供带动画的轻量宿主。

MainWindow、PluginPage 和 FrontManagePage 显式将 ModernFrame 组合为 ModernNavigationView.Content；导航控件不创建或操作 Frame。

## 内容与创建

`ModernFrame` 支持：

- `Navigate(Type pageType)` / `Navigate(Type pageType, object? parameter)`
- `Navigate(FrameworkElement content)`
- `Navigate(Func<FrameworkElement> contentFactory)`
- `Navigate(object content)`
- `GoBack()`、`ClearJournal()`、`CanGoBack`、`CurrentContent`
- `GoForward()`、`CanGoForward`、`BackStackDepth`、`IsNavigationStackEnabled`
- `CacheSize`、页面附加属性 `NavigationCacheMode`（`Disabled`、`Enabled`、`Required`）
- `HorizontalScrollBarVisibility`：配置 frame 页面滚动宿主的水平滚动条；默认 `Disabled`，以保留 V3 页面布局语义。需要横向 viewport 的 frame 可显式设为 `Auto` 或 `Visible`。

当通过 `Type` 导航时，`ModernFrame.ServiceProvider` 非空则优先从 DI 解析；解析不到时使用 `Activator.CreateInstance`。创建结果必须是 `FrameworkElement`，因此普通 WPF `Page`、`UserControl` 和其他 `FrameworkElement` 都可以承载，不要求继承 iNKORE Page。可在页面构造函数中用 `ModernFrame.SetNavigationCacheMode(this, ModernNavigationCacheMode.Enabled)` 设置缓存策略，也可在 XAML 中设置 `ModernFrame.NavigationCacheMode` 附加属性。

```xml
<Page xmlns:modernFrame="clr-namespace:neo_bpsys_wpf.Controls.Modern.Frame"
      modernFrame:ModernFrame.NavigationCacheMode="Enabled">
    <!-- 页面内容 -->
</Page>
```

`ModernFrame` 不主动覆盖内容的 `DataContext`。DI 创建的页面可以保留自身注入或设置的上下文；局部内容如果没有设置 `DataContext`，会按 WPF 视觉/逻辑树继承宿主上下文。

## 导航历史

Frame 持有 BackStack 和 ForwardStack。新导航（包含从历史页面回退后再次前往新目标）清空 ForwardStack；关闭 `IsNavigationStackEnabled` 后，新导航不记录历史。`BackStackDepth` 只统计可回退条目。

`GoBack()` / `GoForward()` 先请求导航并引发可取消的 `Navigating`。只有导航被接受后才移动历史条目；取消不会弹出或丢失历史。`ClearJournal()` 同时清除两个方向的历史。`Navigated` 的 `NavigationMode` 分别为 `New`、`Back`、`Forward`。每个历史项保留该页最近一次导航参数，因此回退和前进事件会收到与目标页对应的原参数。

宿主路由可以通过 `NavigationContentFactory` 将 `Type` 和参数交给应用级导航服务解析，再由 Frame 自己提交内容、历史和转场。工厂也用于回退到 `NavigationCacheMode.Disabled` 的页面，因此返回时仍按历史项传递原参数。`IModernFrameNavigationAware` 为页面提供可取消的 `OnNavigatingFrom` 和已接受后的 `OnNavigatedFrom` / `OnNavigatedTo` 生命周期回调；独立 Frame 的显式重复导航仍发布一次完整生命周期，应用服务负责同目标去重，取消不发布已离开或已到达。NavigationView 不负责 Frame 创建和历史，组合方式见[后台页面与导航](backend-pages-and-navigation.md)。

`NavigationCompleted` 在内容 Loaded 且转场完成后引发。尚未完成的导航被后续导航、卸载或模板重应用中止时会引发 `NavigationStopped`。创建目标内容工厂抛出异常时会引发 `NavigationFailed`；宿主可设置事件参数 `Handled=true` 并让 `Navigate` 返回 `false`，未处理时原异常继续传播。

未显式设置 `NavigationCacheMode` 的旧页面继续由历史项保留实例，维持现有 V3 行为。显式设置 `Disabled` 时，Frame 不保留独立页面缓存，回退到该类型会重新创建；`Enabled` 页面进入按页面类型索引的 LRU 缓存，`Required` 页面进入不受限缓存。`CacheSize` 默认 10，收缩或设为 0 时立即淘汰最久未使用的 Enabled 页面；Required 页面不受该上限影响。缓存按 Frame 隔离，导航历史仍各自保留参数、转场及页面条目。WPF Page 在切换时先从旧 Frame host 脱离，再由新 host 承载，不会同时出现在两棵视觉树中。通过 DI 注册为 singleton 的类型仍由 DI 控制实例身份，即使页面声明 Disabled 也无法要求容器创建新实例；需要 Disabled 生命周期的页面应注册为 transient。

当两个 ModernFrame 解析到同一个 DI singleton `Page` 时，Frame 会在提交导航历史前检查 Page host 所属权；另一个 Frame 的导航引发 `NavigationFailed`，可由处理程序标记为已处理并保持原历史状态。原 Frame 离开该页面并释放 Page host 后，实例可以由另一个 Frame 承载。此保护避免延迟到内部 WPF Frame 加载后才发生父级冲突。

## 模板与 Page 承载

`ModernFrame` 是标准模板化控件，默认模板包含：

- `PART_Root`
- `PART_OldContentPresenter`
- `PART_NewContentPresenter`
- `PART_DirectContentPresenter`
- `PART_ContentScrollHost`

当前活动内容会挂到模板部件中，而不是通过 `AddVisualChild` / `AddLogicalChild` 手工维护根视觉树。这样可以保持父级资源查找、`DataContext` 继承、Loaded / Unloaded 行为和在其他自定义控件内部使用时的 WPF 常规行为。

WPF `Page` 不能直接作为普通 `ContentPresenter` 的子元素。`ModernFrame` 遇到 `Page` 时会创建内部 `ModernFramePageHost`，用 WPF `Frame` 作为合法承载容器，并在 host `Loaded` 后通过正常的 `Frame.Navigate(page)` 承载页面。外层 `ModernFrame` 仍负责导航日志和转场，`CurrentContent` 仍返回原始 `Page` 实例。

## 转场

本地转场类型包括：

- `EntranceNavigationTransitionInfo`
- `FadeNavigationTransitionInfo`
- `SlideNavigationTransitionInfo`
- `SuppressNavigationTransitionInfo`

`DefaultTransitionInfo` 默认使用 Entrance；单次 `Navigate` 可以传入转场覆盖。应用持久化的三档 Motion 配置决定动画开关和默认速度；`IsAnimationEnabled=false` 或 `SuppressNavigationTransitionInfo` 始终禁用该宿主的转场。Windows 动画偏好只在首次配置初始化时读取。快速连续导航会先停止当前转场并释放旧内容引用，再进入下一次导航。

`ModernFrame.TransitionDuration` 的类型是 `TimeSpan?`，默认 `null` 表示使用当前应用档位对应的 Transition Profile。显式值始终覆盖实际总时长（包括纵向 Slide 的前进和返回），不再乘应用速度；零或负值禁用转场。XAML 中清除覆盖可使用 `{x:Null}`。其非空值为 `TimeSpan`，XAML 需使用 `0:0:0.333` 这样的明确时长格式；纯数字会被解析为天数。NavigationView 不提供 Frame 转场时长属性。

Standard 切换已有内容时，等待目标内容 Loaded 后，在 Loaded dispatcher 阶段同时启动退场和入场 Storyboard，由关键帧表达先退场再入场；不等待 ApplicationIdle。默认 Entrance 总时长为 450 ms（150 ms 退场、300 ms 入场），位移 140 DIP；Fade 使用相同分段，横向 Slide 使用 150/300 ms、退出 150 DIP/进入 200 DIP。纵向 Slide 按参考时间线使用 250 ms 等待、350 ms 入场、200 DIP 和指数缓动，原生总时长 600 ms。软件渲染不主动取消导航动画。

| Profile | 标准（WinUI 原版） | 快速（独立页面 Profile） |
| --- | --- | --- |
| Entrance | 450 ms，150/300 ms 分段，140 DIP | 400 ms，Y 30 → 0 DIP，同时 Opacity 0 → 1 |
| Fade | 450 ms，150/300 ms 分段 | 400 ms，Opacity 0 → 1，无位移 |
| 横向 Slide | 450 ms，150/300 ms 分段，退场 150 / 入场 200 DIP | 400 ms，X ±50 → 0 DIP，返回反向，保持不透明 |
| 纵向 Slide | 600 ms，250 ms 交接、350 ms 后续阶段，200 DIP | 400 ms，Y 30 → 0 DIP，保持不透明 |
| NavigationView Selection Indicator | 600 ms，200 ms 中间关键帧 | 近距 333.33 ms，111.11 ms 中间关键帧；远距 400 ms 局部重现 |

Fast 页面入场参考 [WPF-UI 4.3.0](https://github.com/lepoco/wpfui/blob/4.3.0/src/Wpf.Ui/Animations/TransitionAnimationProvider.cs) 的位移和单阶段结构，页面默认时长按使用反馈从 200 ms 加倍为 400 ms（播放速度减半），但使用 WinUI Entrance 的 Decelerate Cubic Bezier `(0.1, 0.9, 0.2, 1.0)`，通过 `SplineDoubleKeyFrame` / `KeySpline` 实现，不使用 DecelerationRatio 近似。Fast 不再按 Standard × 5/9 缩放，不创建旧页退场 Storyboard，也没有等待、空白或缩放阶段；真实目标 Loaded 后直接解除旧页承载及引用，并立即启动入场。Standard 的阶段、位移、曲线、透明度和返回语义不变。

显式 `TransitionDuration` 同时覆盖 Standard 与 Fast 的实际总时长，不改变该档的位移和曲线。动画使用启动时的配置快照，切换设置后当前动画自然完成，后续使用新配置。关闭时不创建 Storyboard，不额外调度视觉交换；真实内容 Loaded 和完成生命周期仍保留。应用配置继承与迁移见[设置与数据路径](../resources/settings-paths-and-data.md)。Selection Indicator、SplitView、ScrollBar、平滑滚动、Designer 编辑器和 BPUI 前台动画不采用新页面 Profile。

动画期间新旧内容不可命中，导航本身仍可打断。每次导航以代次隔离待执行调度和完成回调；取消、卸载及模板重建解绑 Loaded/Completed，释放旧 PageHost，并移除其待执行导航。完成后恢复活动宿主的可见性、命中及 identity transform。`SuppressNavigationTransitionInfo` 和关闭动画仍立即交换内容。

`Navigated` 保持原有同步时序；新增 `NavigationCompleted` 仅在内容 Loaded 且转场完成后引发，首次及无动画导航同样等待内容就绪。被后续导航或卸载取消的导航不发布完成事件。嵌套 Frame 在祖先正在播放真实转场时抑制自己的重复动画；应用路由中间祖先使用 Suppress，最终一级播放推荐转场。非关键首次加载可以通过 `BackendPresentation` 等待嵌套宿主均完成；它核对实际视觉树和当前内容归属，避免 WPF 延后的 Unloaded 通知使已离页视图启动查询。导航调试 Trace 输出包含内容就绪至转场开始的阶段耗时。

## 默认滚动宿主

`ModernFrame` 默认用 `ModernScrollViewer` 包裹当前活动内容，避免每个后台页面都重复定义外层滚动容器。活动内容在视觉树中位于该 `ModernScrollViewer` 下，因此 `ScrollViewerSearchHelper.FindNearestScrollableAncestor(target)` 可以从页面内目标找到 frame 拥有的滚动宿主。

`Page` 经过内部 `Frame` 承载时，页面加载会经过 WPF dispatcher；需要在页面 Loaded 后或使用现有引导滚动重试机制查找目标。加载完成后，`GuidanceScrollHelper` 可以从页面内容发现 `ModernFrame` 的 `ModernScrollViewer` 滚动宿主。

`ResetScrollOnNavigation` 默认为 `true`。新页面导航会在新内容挂到活动宿主后立即把 frame 级滚动宿主重置到左上角，并在重置前分别取消该 `ModernScrollViewer` 上已有的水平和垂直滚动动画。该重置只作用于 `PART_ContentScrollHost`；如果当前内容使用直接 presenter，`ModernFrame` 不会递归查找或重置页面内部的 `ListView`、`ListBox`、`ComboBox`、`ScrollViewer` 或显式 self-scroll 区域。

新导航置顶发生在 `Navigated` 事件之前，不使用 `Dispatcher.BeginInvoke`、timer 或转场完成回调。这样 `GameGuidanceService` 导航后再发送 `HighlightMessage` 时，`GuidanceAutoScrollScope` 后续触发的目标滚动仍然可以覆盖 frame 的初始置顶。历史项会为 frame 拥有的滚动宿主记录水平和垂直偏移；`GoBack()` / `GoForward()` 在目标内容 Loaded 且转场完成后恢复该位置，并尝试恢复仍存活、可见且属于该页面的焦点元素。直接 presenter 模式下不记录或恢复页面内部滚动控件的状态。

`IsContentScrollHostEnabled` 是兼容性开关，设为 `false` 时会完全跳过外层 `ModernScrollViewer`，改用直接 presenter 承载内容。

`ContentScrollHostMode` 用于控制默认滚动宿主策略：

```csharp
public enum ModernFrameContentScrollHostMode
{
    Enabled,
    Disabled,
    Auto
}
```

- `Enabled` 是默认值，保持既有后台页面行为，使用外层 `ModernScrollViewer`。
- `Disabled` 使用直接 presenter，不创建外层滚动测量。
- `Auto` 保留外层 `ModernScrollViewer` 作为默认页面滚动宿主。只有内容根或承载根显式声明 `ModernScroll.Ownership="Self"` 时，才使用直接 presenter。

滚动归属是显式契约，不再按控件类型推断。普通 `ListView`、`ListBox`、`DataGrid`、`TreeView` 或 WPF-UI `DynamicScrollViewer` 出现在页面中，并不表示该列表一定拥有滚动；很多列表是非约束高度的页面内容，应继续由外层 frame/page 滚动。

可用 `ModernScroll.Ownership` 标记归属：

```xml
scrolling:ModernScroll.Ownership="Frame"
scrolling:ModernScroll.Ownership="Self"
```

`Frame` 强制保持外层 frame/page 滚动；`Self` 表示该区域拥有自己的滚动语义。显式 self-scroll 的控件仍应通过 `NestedSmoothScrollBehavior.IsEnabled="True"` 获得平滑滚动。frame 级 `ModernScrollViewer` 只处理页面级滚轮；滚轮来源位于已打开的 `ComboBox` 下拉框、`Popup` / `ContextMenu`、`PopupRoot` 或显式 self-scroll 区域时，frame 不会在预览环节抢占该事件，也不会滚动背后的页面。

滚轮策略和嵌套交接以[平滑滚动](modern-smooth-scrolling.md)为准；本文只规定内容宿主选择与导航置顶时序。源码入口：[ModernFrame.cs](../../neo-bpsys-wpf/Controls/Modern/Frame/ModernFrame.cs)。
