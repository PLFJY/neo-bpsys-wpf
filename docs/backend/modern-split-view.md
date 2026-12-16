# ModernSplitView

`ModernSplitView` 是独立的左右分栏容器，供侧边导航、属性面板和可选的前台预览复用。当前实现位于 `neo-bpsys-wpf/Controls/Modern/SplitView/`，默认模板由应用资源字典提供。

## 当前 API

- `Pane` 和继承自 `ContentControl` 的 `Content` 分别承载侧栏和主内容。
- `DisplayMode` 支持 `Overlay`、`Inline`、`CompactOverlay`、`CompactInline`。
- `PanePlacement` 支持 `Left` 和 `Right`。
- `IsPaneOpen`、`OpenPaneLength`、`CompactPaneLength` 控制展开状态及宽度；长度为非负设备无关像素。
- `PaneBackground` 设置 pane 背景。
- `IsAnimationEnabled` 控制是否播放面板动画；Overlay 的 `OpenPaneAnimationDuration` / `ClosePaneAnimationDuration` 可覆写默认 350 / 120 ms 时间线。
- Overlay 模式支持点击遮罩和 Escape 关闭；`IsLightDismissEnabled` 可以关闭这两种轻扫行为。pane 打开时 Tab / Shift+Tab 焦点在 pane 内循环，切回 Inline 或关闭 pane 后恢复模板原有的 Tab 导航模式。成功关闭后会恢复打开 pane 前的键盘焦点（目标仍可见、启用且可聚焦时）。
- `PaneOpening` 在打开前发布，`PaneClosing` 可取消关闭；`PaneOpened`、`PaneClosed` 在对应动画或即时状态切换完成后触发。连续反向时，已被新状态取代的转场不会发布完成事件。
- `IsPaneVisible`、`ActualPaneLength` 提供只读布局状态。
- 专用 AutomationPeer 将控件暴露为 Pane，并提供 `ExpandCollapse` 模式；自动化展开/折叠遵循同一关闭取消语义并发送 UIA 状态通知。可通过 WPF `AutomationProperties.Name` 指定可访问名称。

控件基于 WPF `Control` 生命周期和 `ControlTemplate`，模板包含 `PART_Root`、`PART_Pane`、`PART_ContentPresenter`、`PART_LightDismiss`。根模板公开 WinUI SplitView 对应的 `DisplayModeStates`，并随 pane 模式、左右位置及开合状态调用 `VisualStateManager`；自定义模板可在这些状态中提供 WPF Storyboard 转场。默认模板通过 WPF 布局代码与动画时钟实现 Motion：运行时固定 pane 宽度、裁剪和当前变换决定动画起点，支持连续反向操作，并遵从已持久化的应用 Motion 开关；这对应上游的动态 pane Motion，而不是静态拷贝 WinUI Storyboard。替换模板时应保留这些部件，或自行接管相同的布局和轻扫行为。

```xml
<modern:ModernSplitView DisplayMode="Inline" IsPaneOpen="True" PanePlacement="Left">
    <modern:ModernSplitView.Pane>
        <local:WorkspaceNavigation />
    </modern:ModernSplitView.Pane>
    <local:WorkspaceContent />
</modern:ModernSplitView>
```

## 上游对应与当前边界

参考基准为本地 WinUI 仓库 `E:\Codes\microsoft-ui-xaml`，分支 `main`，commit `05009fb8fe064d9d002195bc9a53cdbd2eef3046`。上游实现由 `controls/dev/SplitView/SplitView.vcxitems` 引入主题资源，交互参考 `controls/dev/SplitView/TestUI/SplitViewPage.xaml`；NavigationView 对 SplitView 模式的使用见 `controls/dev/NavigationView/NavigationView.cpp`。

| 能力 | 当前状态 |
| --- | --- |
| Inline / Overlay 及 compact 布局 | 已实现四种布局、左右 pane、CompactOverlay 的常驻 compact lane；无 WPF `SizeChanged` 自动模式选择 |
| 左右 pane | 已实现 |
| 打开、关闭及可取消关闭 | 已实现关闭取消和状态事件；事件参数为项目 WPF API |
| Overlay 轻扫关闭、Escape 与焦点 | 已实现；打开 Overlay 时将 pane 的 `KeyboardNavigation.TabNavigation` 临时设为 `Cycle`，切换布局或关闭时恢复模板原值；关闭后恢复打开前保存的可聚焦 WPF 元素 |
| 模板化及主题画刷 | 已实现默认可替换模板、pane 背景 DP 和同步的 `DisplayModeStates` WPF VSM 扩展点；颜色使用项目动态主题资源。WPF VisualState 通过 Storyboard 表达状态动画，默认 pane Motion 由动画时钟根据运行时尺寸驱动；Pane Visibility 仅由运行时状态控制，VSM 不对它施加动画优先级的值 |
| 动画与连续反向 | Overlay 默认使用 350/120 ms、`0.1,0.9 0.2,1.0` key spline，可通过打开/关闭时长属性调整；Inline / CompactInline 使用 200/100 ms、`0,0.35 0.15,1.0` spline，并协调固定宽度 pane 的裁剪及内容偏移（非 compact 面板同时平移 Pane 内容）；CompactOverlay 保留 compact lane，扩展 pane 并同步 light-dismiss 透明度。应用 Motion 关闭时直接到达目标状态，标准与快速均保持上述原生时长；同轴快速反向从当前动画值接续，布局属性在转场中变化时停止旧时钟并按新状态收敛。WPF 的 Grid 列重排和裁剪机制与 WinUI 模板不同，过渡以 RectangleGeometry 裁剪和 TranslateTransform 实现，内容在动画中不反复换行 |
| 命中测试与辅助功能 | 默认遮罩可命中；已提供 Pane AutomationPeer 与 `ExpandCollapse` 模式；Overlay pane 使用 WPF Tab 循环 |
| NavigationView 复用 | 已接入 NavigationView 模板；NavigationView 将响应式显示模式与事件映射到 SplitView，SplitView 管理 pane/content 布局、遮罩、转场及完成事件 |

NavigationView 和独立消费者共用同一 pane 布局及动画实现。导航专属的响应式模式和可取消 `PaneClosing` 由 NavigationView 适配到 SplitView；其余布局与 Motion 状态统一由 SplitView 管理。NavigationView 的总体适配状态见 [ModernNavigationView](modern-navigation-view.md)。

动画时长变更从下一次转场生效。转场期间切换轻扫关闭只更新遮罩可见性。快速反向时先记录当前变换，再提交目标基础值并启动新时钟，以免旧时钟释放后回到上一位置。
