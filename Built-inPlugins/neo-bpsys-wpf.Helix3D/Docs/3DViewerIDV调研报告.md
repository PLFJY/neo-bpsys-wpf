# 3DViewerIDV 调研报告

调研日期：2026-12-20。范围为本机已有的 3DViewerIDV 发布包，以及上游 `jefcrb/3DViewerIDV` 与 `jefcrb/3DViewerIDVPlugin` 的公开源码。本轮只做调研，不修改 Helix3D 的加载方案。

## 结论

3DViewerIDV 是一个运行在 WebView2 里的 Three.js 查看器，靠 Blender 场景中的命名占位物定位角色，再通过 WebView 的 JavaScript 入口替换为角色模型。角色 glTF 由插件按角色目录下载到本地，待机动画来自 glTF 内烘焙的第一段动画，并非在运行时读取游戏客户端。它适合做固定机位的 BP 展示，但资产管理和编辑能力有限。Helix3D 保留原生桌面渲染与可编辑数据，不采用 WebView 路线。

## 实现概况

- 发布包位于 `D:\bpsys\3DViewerIDV`，包含 WebView2、已编译入口程序集、`template.blend`、`wwwroot` 资源；上游地址为 `github.com/jefcrb/3DViewerIDV`，清单版本 0.01。
- 场景来自 `wwwroot/assets/scene.glb`。五个网格占位物 `_HUNTER`、`_SURVIVOR_1` 至 `_SURVIVOR_4` 决定角色位置，默认点位为监管者 `(0, 0, 4)`，求生者 `(-3, -1)`、`(-1, -1)`、`(1, -1)`、`(3, -1)`（y 为 0）。占位物随后隐藏。
- 场景灯光在载入时统一乘 `0.05`。方向光、点光、聚光灯都会打开阴影；方向光阴影贴图 2048，点光与聚光灯 1024。相机取 Blender 场景第一台相机。
- 角色为 glTF 角色包，放在 `wwwroot/hunters`、`wwwroot/survivors` 分类目录。模型加载后按包围盒把高度缩放到 2.5，再建立 `AnimationMixer`。
- 待机动画直接取 `gltf.animations[0]` 并用 `AnimationMixer` 循环播放，前端每帧推进 `mixer.update(delta)`；模型加载时用 `SkeletonUtils.clone` 克隆，避免同角色实例共享骨骼导致串动画。
- 前台交互使用 WebGLRenderer、PCF 软阴影与 ACESFilmic 色调映射。OrbitControls 在发布模式关闭；角色列表、位置和切换逻辑写在前端脚本内，默认监管者列表与求生者列表为硬编码。
- C# 通过 `window.loadCharactersJson` 注入监管者和最多四名求生者；旧入口 `window.loadHunterFromJson` 仅作兼容别名。

## 角色模型下载

- `CharacterDownloadService` 读取程序集旁的 `characters_catalog.json`，维护 `hunters` 与 `survivors` 两个目录的条目；条目包含角色 id、显示名和 `modelUrl`（例如 `https://id5.res.netease.com/pc/gw/20220408094220/data/role/changzhang/changzhang.gltf?1`）。
- 下载使用有限并发（`SemaphoreSlim`，10 并发）的 HTTP GET，直接保存原始字节。若文件头为 `glTF` 魔数则按 GLB 写盘；否则按 UTF-8 写入 `.gltf`，再解析其中的 `buffers` 与 `images` 相对 URI，把 `.bin` 和贴图下载到 `%APPDATA%\neo-bpsys-wpf\Plugins\3DViewerIDV\wwwroot\{hunters|survivors}\<角色目录>\`，以保留 glTF 的相对资源路径。
- 角色目录名来自条目对应的本地文件夹（如 `changzhang`），下载后的 `.gltf`、`.bin`、贴图放在同一目录，前端通过 `modelUrl` 的本地路径加载。发布包本身不包含在线下载逻辑的说明，上述流程以当前上游 `CharacterDownloadService.cs` 为准。

## 原版待机动画的加载方式

- 下载的 glTF 由游戏角色工具链烘焙，文件内带有若干 `animations`。查看器没有另外下载动作文件，也没有调用游戏运行时；`loader.js` 的 `processAndAddModel` 在 `gltf.animations.length > 0` 时取第一段 `gltf.animations[0]` 作为待机/默认动作并循环播放。
- `main.js` 为每个模型保存 `AnimationMixer`，渲染循环里对所有角色调用 `mixer.update(delta)`。切换角色时重新创建模型与 mixer，旧模型释放；`SkeletonUtils.clone` 负责保留骨骼层级。
- 因此所谓“原版待机动画”取决于角色 glTF 的导出质量与第一段 animation 的顺序；若导出时未烘焙动画或首段不是待机动作，查看器不会自动纠正。

## 角度与尺寸异常的来源和处理

- **尺寸**：模型载入后计算包围盒，按 `TARGET_HEIGHT / box.size.y` 统一缩放到目标高度（上游为 2.5），无关模型原始单位为米还是厘米。该归一化只保证高度一致，不修正胖瘦比例，也不改变角色原点。
- **角度**：角色朝向不靠运行时猜测。Blender 模板中的 `_HUNTER`、`_SURVIVOR_n` 占位物提供位置和旋转；角色在占位物坐标系内显示。上游另有 `custom_scales.json`，可按角色目录或名称配置缩放倍率、`yOffset` 与 `rotationY`，用于修正个别角色导出时的轴向、脚底偏移或朝向错误。未命中的角色使用默认归一化。
- **绕过归一化**：上游为个别特殊模型提供 `bypassNormalization` 一类的开关，使其跳过统一高度缩放，按自身尺寸显示；这类模型通常需要在定制参数里同时给出缩放与偏移。
- 这些修正都是**按角色资产维护的显式白名单**，不是对几何或骨骼的自动修复。Helix3D 若未来采用相同思路，也应把朝向、缩放、脚底偏移持久化到资产元数据中，而不是在加载时猜。

## 对本项目的实现参考（本轮不修改）

- 角色资产可沿用“按类别/角色目录存放 + 相对路径资源”的布局，下载时同时拉取 `.bin` 与贴图；Helix3D 已有资产库与完整性校验，可在此基础上增加增量下载和缺失资源报告。
- 待机动作若由 glTF 首段动画提供，需要先确认目标资产的动画数量与命名，再把首段动画映射为独立的“待机”动作条目，避免把首段误当作通用动作。
- 统一高度归一化能解决大部分大小异常，但必须在资产元数据中提供按角色的缩放/朝向/脚底偏移覆盖；否则姿态差异大的角色仍会显得角度或比例异常。
- 不引入 WebView/Three.js 运行时；上述处理方式只作为 Helix3D 导入与动画数据模型的参考。

## 对 Helix3D 的参考

- 保留 Blender 模板和“空物体占位”的思路，降低美术制作门槛。
- 角色资产按类别存放，适合离线管理；Helix3D 已有资产库和完整性校验，可做得更完整。
- 发布包没有公开可维护的编辑界面，参数散在脚本里；Helix3D 的差异应放在结构化 3D 包、可视化属性与节点编辑上。
- WebView + Three.js 的跨平台和大生态值得参考，但会引入另一套渲染、同步与输入链路；原生 HelixToolkit.Nex 路线更适合本项目的 WPF、Spout2 与离屏能力。

## 已知限制

- 该版本仅使用一个场景文件，场景替换靠覆盖文件。
- 占位物缺失时退回固定位置；没有标签、资产去重、渲染质量档位、可编辑相机关键帧或 3D 包格式。
- 下载地址依赖官方 CDN，接口与资源版本可能变化；角色目录中缺失的贴图或 `.bin` 会导致 glTF 加载失败。上游的 `custom_scales.json` 只覆盖手工维护过的角色。
