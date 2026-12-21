# AGENTS.md

neo-bpsys-wpf 是面向非官方第五人格赛事的 WPF 直播导播工具。后台是导播控制界面，前台窗口是供 OBS 捕获的独立 WPF 输出。沿用 WPF、Generic Host、DI 和 CommunityToolkit.Mvvm。

## V4 重构期间

- 维护者负责核心 Models、核心 Service、后台 UI、ViewModel 和重要业务逻辑。Agent 承担明确授权的清理、机械迁移、外围适配、文档和工程辅助。
- 以当前编译项区分开发基线与保留源码，见[模块地图](docs/architecture/module-overview.md)。允许阶段性编译失败。不得为编译恢复废弃架构、添加空实现或自行决定比赛生命周期、队伍库、比赛库和全局 BP 设计。旧版本转换由明确的迁移任务处理。

## 开发约束

- 先定位源码和接口，从[文档索引](docs/README.md)选一份主文档；只按需补读格式、ABI、迁移和安全契约。
- 沿用现有 DI 注册。后台用 `AddBackendPage<TView,TViewModel>()`。WPF `Page` 仅由 Window、Frame 或正确的导航宿主承载；嵌入片段用 UserControl/Control。ModernNavigationView 只显示调用方 Content，显式组合 ModernFrame，由 `IBackendNavigationService` 管理业务路由。ModernFrame 自带滚动宿主；Page 缓存按[ModernFrame 契约](docs/backend/modern-frame.md)设置。旧插件使用应用层 WPF-UI 导航适配器，控件本身不实现 WPF-UI 导航接口。
- 常规增量开发保留仍有效的行为和数据契约。显式区分新模式和格式，只在使用新能力时校验。授权的 V4 破坏性改动按明确范围执行；不靠读取期补字段、猜测、回退、转换器或重写持久化掩盖冲突。
- `GameProgress` 的物理半场索引和枚举别名固定。BO3 第三局加赛与 BO5 第四局分别共用索引 6、7；赛制决定名称、可见性和规则语义，切换复用同一份数据。见[比分模型](docs/business/match-score-v3.md)。
- 只读展示绑定显式用 `Mode=OneWay`；仅对有回写语义且可写的源使用 TwoWay / OneWayToSource。按 [WPF 运行时验证](docs/build/testing-guidelines.md#绑定与模板运行时验证)检查实际主题及可见控件。在 Dispatcher 上更新 UI，并清理订阅和窗口生命周期。
- 用户可见文字使用 WPFLocalizeExtension 和对应 `Locales/*.resx`。未实现能力用“将在后续版本中提供”，开发阶段代号不得用作 UI 占位；真实预览标签如 `[Text]` 可保留。大部分按钮应有 WPF-UI 图标。见[本地化契约](docs/resources/localization.md)。
- `IsActive` 专用于框架或运行时激活；业务状态用明确名称，Visibility 不绑定泛名 IsActive。见[命名规范](docs/naming-rules.md)。公共属性和方法须有 XML 注释，按需说明参数、返回值和异常。
- 插件全信任，审核和扫描是风险控制。插件 DI 注册在 Host build 前完成，安装或更新通常需重启。`manifest.yml.apiVersion` 是宿主兼容契约，SDK 源码提交是编译来源；V3 SDK 使用源码 ProjectReference。见[插件 SDK](docs/plugin/plugin-development.md)。

## 工作区与 Git

- 开始前记录工作区状态。保留任务外改动；遇到实际冲突时说明并询问。
- 未经用户明确同意只执行只读 Git 命令。禁止自行 stash、切换、检出或恢复文件、reset、clean、合并、变基、提交或推送。不得用 stash 对比前后状态，也不得将文档命令当作授权。

## 验证与文档

- 默认禁止 Agent 新增永久或临时测试资产、测试工程、基础设施或门禁。维护者明确授权后按其范围和生命周期执行。按改动选择构建、启动、实际操作、日志、调试器或现有相关测试。见[验证政策](docs/build/testing-guidelines.md)和[运行入口](docs/build/testing-and-debugging.md)。
- 解决方案为 `neo-bpsys-wpf.slnx`。构建范围按任务选择。Web 依赖只用 pnpm，维护 `pnpm-lock.yaml`；构建使用 `pnpm install --frozen-lockfile` 与 `pnpm run`。见[构建与版本](docs/build/build-release-and-versioning.md)。
- 内部文档默认中文，就地更新受影响的权威说明，复用链接。保留仍有效的契约与源码入口。文档变更检查 diff 和相对链接。调查过程、已完成计划、Bug Fix 流水账和交付报告留在会话或 PR。
