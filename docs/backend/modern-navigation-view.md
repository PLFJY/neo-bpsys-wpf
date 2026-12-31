# ModernNavigationView

`ModernNavigationView` 是项目自有的模板化 `ContentControl`，默认模板在 [ModernNavigationView.xaml](../../neo-bpsys-wpf/Controls/Modern/Navigation/ModernNavigationView.xaml)。控件负责菜单呈现、选择、调用、层级和 Pane；`Content` 由调用方提供。它不创建或查找 Frame，不负责 DI 页面创建、应用路由或历史。

应用路由注册及调用见[后台页面与导航](backend-pages-and-navigation.md)；合法 Page 承载、缓存和转场见 [ModernFrame](modern-frame.md)；独立面板见 [ModernSplitView](modern-split-view.md)。

## 组合与兼容边界

```xml
<modern:ModernNavigationView x:Name="Navigation" PaneDisplayMode="Left">
    <frame:ModernFrame x:Name="ContentFrame" ContentScrollHostMode="Auto" />
</modern:ModernNavigationView>
```

`NavigationItemInvoked` 是应用适配事件，提供目标类型及推荐转场。MainWindow 通过 `IBackendNavigationService.AttachNavigationHost(Navigation, ContentFrame)` 接入应用路由。插件管理、前台管理和动画编辑器的局部标签使用小型应用适配器 `LocalTabNavigation`，保留原有父 ViewModel 继承、显式滚动归属和标签布局；这些标签不进入应用历史。控件没有 `NavigationBehavior`、`Navigate`、`GoBack` 或 Frame 转发事件。

控件不继承 WPF-UI `INavigationView`。自有 `IBackendNavigationView` 仅暴露应用连接所需的菜单、选择和调用事件。旧插件输入的 WPF-UI `NavigationViewItem` 由数据适配器读取；新代码使用 `ModernNavigationViewItem`。旧 WPF-UI 导航服务调用由外围 `WpfUiNavigationServiceAdapter` 转发，控件自身不依赖该接口。其他 WPF-UI 控件、图标、主题与 Dialog 继续使用。

## 菜单、选择及容器

- `MenuItems` / `FooterMenuItems` 是独立集合；设置相应 `ItemsSource` 后使用数据源，清空数据源后恢复原集合，不将数据源复制进集合。
- 新导航项提供 `Icon`、`InfoBadge`、`SelectsOnInvoked`、`MenuItems` / `MenuItemsSource`、`HasUnrealizedChildren`、`IsExpanded`、`IsChildSelected`。`CompactPaneLength` 由所属控件同步。Header 和 Separator 使用不可选择的专用模板。
- `SelectedItem` 是原始源项；`SelectedEntry` 为归一化适配条目。一个选择模型同步源项、实际容器和祖先 `IsChildSelected`。程序化选择子项不自动展开祖先。`Expand` / `Collapse` 显式控制展开，`Expanding` 支持同步填充懒加载子项。
- `ItemInvoked` 在实际调用时发布，包括再次调用已选项和 `SelectsOnInvoked=false` 的操作项；选择变化独立发布 `SelectionChanged`。事件提供 Settings 标记、实际已生成的容器及推荐转场，未生成的容器返回 `null`。
- `MenuItemTemplate` / `MenuItemTemplateSelector` 接收原始数据项，用于生成导航项；显式 `ModernNavigationViewItem` 保留自身内容。`ItemTemplate` 是同一属性的兼容别名。容器样式选择器接收原始源项及真正的 `ModernNavigationViewItem`；Left / Top 使用相同公共容器类型。
- `ContainerFromMenuItem` / `MenuItemFromContainer` 映射可视容器与源项。集合变化保留未移除条目的身份；观察使用弱事件，释放条目时解除依赖属性观察。

默认模板使用 WPF `ItemContainerGenerator`、有界 `ListBox` 与 Recycling `VirtualizingStackPanel` 适配 WinUI ItemsRepeater。Left 展开的层级扁平化到同一个滚动视口；紧凑收起模式和 Top 的子项使用 `Popup` 层级 Flyout。只激活当前呈现方式的容器，避免任意 WPF UIElement 被两个视觉树同时承载。更换 Top / Left 呈现方式会收起旧层级弹窗。

字符串内容沿用本项目本地化 key 约定；其他 WPF 内容保持原对象。语言变化刷新显示文本并使 Top 宽度缓存失效。图标支持 `SymbolRegular`、克隆的 `SymbolIcon`，FontIcon / ImageIcon 按描述创建独立实例并以单向绑定跟随更新；其他 FrameworkElement 以 VisualBrush 呈现，空图标保持为空；不使用猜测图标补齐。VisualBrush 保留源视觉自身的绘制与颜色，不自动将任意多色视觉染色为导航项 Foreground；常用字体图标通过独立实例继承容器 Foreground。

## 布局和输入

`PaneDisplayMode` 默认 `Auto`；按控件自身宽度在 641 / 1008 DIP 阈值间选择 Minimal / Compact / Expanded。`Left` 固定 Expanded，`LeftCompact` 固定 Compact，`LeftMinimal` 固定 Minimal，`Top` 使用横向导航。展开宽度默认 320 DIP，紧凑宽度默认 48 DIP。用户手动关闭状态保留到显式重设模式或打开 Pane。

NavigationView 将显示模式映射到独立 SplitView：Expanded → CompactInline，Compact → CompactOverlay，Minimal → Overlay。开关、可取消的关闭、light dismiss、焦点循环与动画完成由 SplitView 统一处理；没有第二套 Pane 状态机。

`PaneHeader`、`AutoSuggestBox`、`PaneCustomContent`、`PaneFooter` 在 Left / Top 的对应宿主间移动同一个 Presenter。`Header` / `HeaderTemplate` 和 `AlwaysShowHeader` 控制内容标题；`ContentOverlay` 覆盖整个内容区。Footer 与 Settings 在两种呈现方式下均存在；Top Settings 显示图标及文字提示。Back 的 Auto 在桌面显示，禁用状态由 `IsBackEnabled` 控制；Minimal 打开时切换到 Close。Back 只发布请求，不隐式后退。

主菜单和 Footer 使用独立滚动视口。有限高度下按内容需求分配空间，双方都超出一半时平分，较短的一组优先获得所需高度。Settings 与 Footer 共用底部滚动视口，自定义 PaneFooter 的实测高度参与底部分组分配。无高度约束时清除限制。虚拟化列表通过滚动视口的范围估算需求，避免生成全部容器。收起的 Compact Pane 显示搜索按钮，点击展开并聚焦输入框。WPF-UI 在方向键移动时也触发建议事件，因此仅在点击或 Enter 确认建议后收起非 Expanded 面板。替换搜索框及卸载时解除订阅。

PaneTitle 在 Toggle、Left 和 Top 三个宿主之间移动同一个文本元素；Top 仅在未显示 Toggle 时占用标题宽度，空标题不保留 Margin。Pane 可见性由 TemplateSettings 统一控制，模式 VSM 不覆写 Top Visibility。

Top 分区按实际容器的 `DesiredSize` 缓存宽度，扣除溢出按钮、Footer、Settings 和 Pane 插槽的实测宽度。源编辑、模板、字体、语言和 DPI 改变会重新测量。收缩、选中溢出项迁移、恢复和顺序重排对照 `NavigationView.cpp`，完整恢复包含 5 DIP grace period；不以项目数量或固定条目宽度分区。

Left 支持 Up / Down、Home / End、Left / Right 层级操作；Top 支持水平焦点移动、RTL 和 Down 展开。`SelectionFollowsFocus` 默认 Disabled，方向键仅移动焦点；Enabled 时调用并选择。Flyout 支持方向键、Escape 及返回入口焦点。AutomationPeer 在实际导航项上提供 `SelectionItem` / `ExpandCollapse`，NavigationView 提供单选 `Selection`；自动化选择走与用户调用相同的路径。

`ShoulderNavigationEnabled` 通过 WPF HWND 接收 Gamepad shoulder 虚拟键，按 `Never` / `Always` / `WhenSelectionFollowsFocus` 决定是否移动选择。`IsTitleBarAutoPaddingEnabled` 在位于 Window 顶端的根导航中读取 WPF WindowChrome CaptionHeight；普通原生标题栏和局部导航不附加非客户区高度。

Left 的 Selected / SelectedPointerOver / SelectedPressed 独立组合触发器分别映射到现有动态主题的 Secondary / Tertiary / Secondary Brush；Top 三者均透明，按各自状态更新 Foreground。直接引用现有动态 Brush，避免跨资源继承上下文共享 Color 表达式画刷而锁定初始主题。

## WinUI 源码对等性清单

上游：[microsoft-ui-xaml](https://github.com/microsoft/microsoft-ui-xaml/tree/05009fb8fe064d9d002195bc9a53cdbd2eef3046)，本地只读目录 `E:\Codes\microsoft-ui-xaml`，`main`，commit `05009fb8fe064d9d002195bc9a53cdbd2eef3046`。移植声明见 [THIRD-PARTY-NOTICES.md](../../THIRD-PARTY-NOTICES.md)。

| 上游能力与源码（controls/dev 下） | WPF 对应及平台适配 |
| --- | --- |
| `NavigationView/NavigationView.idl` 公开属性、插槽与事件 | `ModernNavigationView.xaml.cs`、TemplateSettings、事件参数；WPF EventHandler / DependencyProperty 代替 WinRT 类型。`SettingsItem` 保留项目可替换扩展，应用路由字段为本项目扩展 |
| `NavigationView.cpp` adaptive / pane / back-close | `AdaptiveLayout`、默认模板和独立 SplitView；WPF 焦点循环与 Popup 适配 HWND / XamlRoot 差异 |
| `NavigationViewItem*.{cpp,xaml}`、`Repeater/SelectionModel.*` | 适配条目、单个选择模型、实际 Item / Presenter / AutomationPeer；WPF 虚拟化列表代替 ItemsRepeater，不移植通用 Repeater API |
| `TopNavigationViewDataProvider.*`、`ShrinkTopNavigationSize`、`SelectOverflowItem`、`FindMovableItemsRecoverToPrimaryList` | `TopNavigation` 实测容器及宽度缓存、`ModernTopNavigationLayout` 分区；WPF 布局就绪通知代替 WinUI 测量阶段 |
| `NavigationView.cpp::PlayIndicatorAnimations` | `SelectionMotion`：标准 600 ms 时间线、200 ms 中间关键帧（快速统一乘 5/9）、两段 spline 与缩放中心；Active Indicator 保留当前选择的视觉所有权，同目标通知不重启动画，旧新视觉在跨层级缩放期间均可见；WPF Storyboard/ScaleTransform 代替 Composition |
| `NavigationView.xaml`、`NavigationView_themeresources.xaml` | 默认 WPF ControlTemplate 的 DisplayMode/Header VSM、项状态触发器、36 DIP 项高度、侧边 3×16 / Top 16×3 DIP 指示器、31 DIP 层级缩进、16 DIP 图标和动态主题资源；主题资源由现有 WPF-UI 主题提供，非 WinUI ThemeResource 引擎 |
| `SplitView/SplitView_themeresources.xaml` | 独立 `ModernSplitView` 的模式 VSM、固定宽度裁剪、内容位移；时间线与 spline 见 SplitView 文档 |
| WinUI CoreTitleBar / Gamepad | WindowChrome / HWND 虚拟键适配；不创建 WinRT XamlRoot，也不接管窗口标题栏或游戏手柄设备栈 |

## 运行验证入口

独立 [ModernControlsGallery](../../neo-bpsys-wpf.ModernControlsGallery/MainWindow.xaml) 仅用于控件验证，不加入正式业务布局。包含五种 NavigationView 模式、插槽与动态项、独立 SplitView、Frame 缓存/历史/转场、滚动及虚拟化，以及使用真实注册服务的 `A / inner / deep` 与 `B / page` 多层路由示例。

```powershell
dotnet run --project .\neo-bpsys-wpf.ModernControlsGallery\neo-bpsys-wpf.ModernControlsGallery.csproj
```

硬件相关的真实触控板、触摸屏、Gamepad、多显示器 DPI，以及 Windows 高对比度主题仍需对应设备/系统环境验收。可见模板的绑定验证应遵守[测试策略](../build/testing-guidelines.md#绑定与模板运行时验证)，不能用仅构造控件或读取源码代替实际呈现。

导航选择动画结束或取消时，移除透明度与几何时钟，将最终选中视觉交回当前 SelectionModel 对应的模板 Trigger，不给旧目标保留 Opacity 当前值覆盖。滚动条通过目标透明度附加属性从实际呈现值执行 83 ms 可反向过渡，关闭 Motion 时直接提交；平滑滚动独立。Top 主列表中的动态文字、图标及 InfoBadge 优先直接重测已有容器，无法取得主列表容器或 DPI、字体、本地化等全局缓存失效时仍完整重测；不为了重测主动关闭 Overflow Popup。Pane 高度估算只对 Item 逻辑单位换算，Pixel extent 与物理滚动直接使用 DIP。

远距离选择采用应用适配：同层级两个指示器相隔超过两倍实际项目跨度时，旧条立即隐去，新条从目标朝向旧项的一侧 24 DIP 处淡入并归位；使用 WinUI 的 `(0.1,0.9,0.2,1)` 缓出曲线，Fast 为 400 ms，Standard 为 600 ms。近距离保留原伸缩时间线（Fast 约 333 ms），跨层级保留原缩放逻辑。此距离分支是本应用的观感调整，并非上游 WinUI 存在同样的距离阈值。中断、卸载、清空选择仍由现有代次及模板 Trigger 收尾。
