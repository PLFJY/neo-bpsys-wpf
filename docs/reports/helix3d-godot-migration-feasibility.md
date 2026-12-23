# Helix3D 渲染库从 Helix Toolkit Nex 迁移到 Godot 的可行性评估

- 报告日期：2026-12-23（Australia/Sydney）
- 评估对象：`Built-inPlugins/neo-bpsys-wpf.Helix3D` 当前全部渲染、3D 编辑、素材与宿主交互功能
- 版本基线：Helix Toolkit Nex 1.4.0；Godot 4.8 stable（2026-12-10 发布）；.NET 10
- 约束：只读代码审查与公开资料核对，未运行 3D 窗口、未切换角色、未做 GPU/性能测试，未改动代码、配置或资源
- 相关报告：[Helix3D 编辑器切换角色后 GPU MMU Fault、进程锁死与整机死机排查报告](helix3d-deadlock-investigation.md)
- 行号说明：除特别注明外，源码行号对应本次评估时的工作区

## 0. 结论

1. **只替换渲染库不足以完成这次迁移。** 当前 3D 视口、编辑器和 WPF 宿主绑定在一起：`SceneRenderer.Initialize` 先取 D3D11 适配器 LUID，再创建启用 `EnableExternalMemoryWin32` 的 Vulkan 上下文，并通过 `WithInteropTarget(EngineInteropTarget.WPF)` 把画面接入 WPF（`Controls/SceneRenderer.cs:189-210`）；视口由 WPF `hx:HelixViewport` 承载，网格、坐标轴、轮廓、灯光、相机和状态提示是叠在上面的 WPF Canvas，颜色分级是 WPF `ShaderEffect`。迁移是否可行，首先取决于这条集成链路。
2. **Godot 4.8 没有官方支持的 WPF 嵌入与零拷贝表面共享路径。** LibGodot 自 4.6 起以实验性库形式提供，只有 C API，没有官方 C# 封装；与宿主窗口、共享纹理相关的提案仍处于 Open 状态。官方文档与提案明确说明，Windows 下没有向 DisplayServer 提供宿主 HWND 的标准入口。能落地的方案只有独立进程加窗口托管、CPU 回读、第三方嵌入框架或自研原生桥接，四种方案都会改变现有架构或交付方式。
3. **在 Godot 引擎能力层面，多数 3D 渲染功能可以完整或部分实现。** glTF 加载、PBR 材质、三种光源、蒙皮与骨骼动画、相机、拾取计算、SSAO、Bloom、ACES 色调映射、SMAA/FXAA 等都有直接或接近的能力；模型/节点/场景数据、资源包格式、资产库、目录这些与引擎无关的数据层可以复用。关节数量不构成格式层面的障碍：目录中 23 个模型超过 64 个关节，最大 301 个关节（牙医），Godot 侧仍需专门验证。
4. **不能完整保留的部分集中在 WPF 交互层、编辑器 UI 和宿主集成。** 约 3000 行 WPF 后置代码与约 3200 行 XAML 构成的编辑器、Canvas 叠加层、关键帧时间线、Shader Graph 画布、Gizmo、WPF `ShaderEffect`、Spout2 输出、宿主事件与多窗口生命周期，都不能随渲染引擎一起搬过去。若"更换"指保留现有 WPF 插件形态只替换渲染后端，在 Godot 4.8 的官方能力范围内**不可实现**；若"更换"指把整个 3D 编辑器与前台窗口改写成 Godot 应用并接受宿主改造，则功能上大体可实现，但属于重写项目，不是引擎替换。
5. **对当前 neo-bpsys-wpf 插件，不建议现在更换 Godot。** 收益主要是 Godot 的游戏引擎能力与跨平台潜力，但当前宿主是 Windows 专用 WPF 插件，跨平台收益在宿主迁移前拿不到；成本则覆盖嵌入、UI、编辑工具、素材管线、测试和发布全链路。更合适的近期路线是继续使用 Nex 1.4.0 并保留已有修复，把渲染器边界划清，等 Godot 的 WPF 嵌入与共享纹理能力达到可用状态后再评估。
6. **如果出于长期战略确实要换引擎，先做时限明确的 PoC，不要直接立项迁移。** 在已核实的候选中，Evergine 的 `Evergine.WPF` 与 .NET 10 配合最接近当前需求，但闭源；Stride 与 WebView2 + Three.js/Babylon.js 次之，各有明显集成缺口；Unity 与 Unreal 不适合作为 WPF 插件的内嵌渲染后端。若目标是彻底重做成 Godot 独立应用，需按"重写 + 双轨验证"管理。
7. **证据强度：** 本文对官方文档、源码、版本发布日期使用【事实】；对能力映射、视觉/性能影响和成本使用【推断】或【待验证】。没有做任何本机运行验证，所有性能、体积、内存、兼容性数字均需按第 6 节与 7.5 节的方法实测后才能用于承诺。

## 1. 评估范围、口径与假设

### 1.1 评估对象

评估对象是当前工作区的 Helix3D 插件，不是两个引擎的泛泛对比。主要代码与职责如下：

| 部分 | 位置 | 说明 |
| --- | --- | --- |
| 插件入口 | `Built-inPlugins/neo-bpsys-wpf.Helix3D/Plugin.cs`、`manifest.yml` | `id: top.plfjy.bpsys.Helix3D`、`apiVersion: 3.0.0.0`、`version: 1.0.0.0`；注册后台页、前台窗口、编辑器启动器与相关服务 |
| 数据模型 | `Models.cs` | `SceneConfig`、`ModelInstance`、`LightConfig`、`CameraShotConfig`、`KeyframeClip`、`ShaderConfig`、`RenderQualitySettings` 等 |
| 渲染核心 | `Controls/SceneRenderer.cs`（约 2578 行） | Nex 引擎初始化、场景加载、模型/灯光/材质/动画/关键帧、拾取、GPU 资源回收 |
| 视口与叠加层 | `Controls/HelixSceneView.xaml(.cs)` | `hx:HelixViewport`、网格叠加、Gizmo/灯光/相机/轮廓 Canvas |
| 颜色分级 | `Controls/HelixRendererEffect.cs`、`Controls/ColorGrade.ps` | WPF `ShaderEffect`，15 个浮点参数、2 个采样器、256×1 LUT |
| 编辑器 | `Views/Helix3DEditorWindow.xaml(.cs)` | 约 3195 行 XAML / 3021 行后置代码；场景树、Inspector、关键帧、Shader Graph、资源、撤销重做等 |
| 后页面与前台 | `Views/Helix3DPage.xaml(.cs)`、`Views/Helix3DFrontWindow.xaml(.cs)` | 素材与配置管理、预览槽、前台播放、宿主事件同步 |
| 素材管线 | `Services/AssetLibraryService.cs`、`ModelFilePreprocessor.cs`、`GltfPreprocessor.cs` | 资源包、目录、下载、缓存、格式转 glb、纹理处理 |
| 设计记录 | `Docs/3DViewerIDV调研报告.md` | 既有路线评估：WebView + Three.js 与原生 Nex 的比较 |

现有插件的渲染初始化、后处理与资源规避都直接写在 `SceneRenderer.cs` 中，包括：ACES 色调映射（`:204`）、SMAA/FXAA 开关（`:206-207`）、Bloom 与 SSAO（`:208-233`）、共享 PBR 池锚点 2048（`:250-299`）、模型延迟释放（`:1389-1466`）、纹理就绪超时 45 秒（`:131`），以及视口分离后跳过 Nex 原生 teardown 的退出路径（`:2549-2565`）。这些代码说明当前渲染器与 Nex 的互操作细节、PBR 池、资源回收强耦合；迁移时不能把这些规避原样带过去，相关稳定性工作要在 Godot 生命周期模型下重做。

### 1.2 "更换"的两种口径

同一次评估需要同时回答两个问题，结论差别很大：

- **口径 A：保留 WPF 编辑器与宿主，只把 3D 渲染后端从 Nex 换成 Godot。** 需要把 Godot 画面接入 WPF 的可视树、叠加层与输入，并保留现有 WPF 编辑器。评估重点是嵌入、共享表面、叠加层、输入、宿主接口。
- **口径 B：把 3D 视口、编辑器和前后台 3D 窗口整体改为 Godot 应用，宿主只保留数据、设置与插件壳。** 评估重点是功能对照、编辑器 UI 重写、数据/资源复用、打包发布。

本文第 2 至 4 节逐项对照两种口径，第 7 节给出分别对应口径 A、B 的建议。

### 1.3 版本与环境假设

原始需求没有指定 Godot 版本、渲染后端或运行环境，以下假设需要优先确认：

| 项目 | 本报告假设 | 依据与影响 |
| --- | --- | --- |
| Godot 版本 | 4.8 stable（2026-12-10 发布） | 截至 2026-12-23 的最新稳定版；4.8 要求 .NET 10；若实际采用 4.6/4.7，需重查 LibGodot、.NET 版本与 API；4.7.2 是 2026-08-18 的补丁版本 |
| 渲染后端 | Forward+，Windows 下走 Vulkan；或按 4.6 以后默认新建项目用 D3D12 | Forward+ 才能使用 TAA/FSR2 等；D3D12 需要 Feature Level 12_0；Compatibility（OpenGL）缺少部分后处理与 AA |
| 运行环境 | Windows 10/11 x64，.NET 10，WPF 插件宿主 | 现有插件目标为 `net10.0-windows`，`win-x64`；Windows 10 是最低支持，Windows 11 是推荐配置 |
| GPU | 支持 Vulkan 1.0/D3D12 12_0 的独立显卡，不预设 NVIDIA | 现有事故报告也不能证明问题只发生在 NVIDIA；跨厂商结果待验证 |
| 典型场景 | 1080p/1440p、60/120 帧；前台 5 个角色（4 求生者 + 1 监管者），编辑器 4+1 预览槽，开启 SSAO/Bloom/AA | 用于性能、内存、包体评估；实际分辨率/帧率以插件设置与用户机器为准 |
| 输入与输出 | 插件在 WPF 中运行；前台窗口可能经 Spout2 输出，并被 OBS 捕获 | Spout2 桥接是宿主能力，前台窗口默认 `SupportsSpoutBridge = true` |
| 本次不做 | 不改代码、不运行插件、不做 GPU/性能测量、不做用户 UI 改版 | 所有运行期结论标为待验证 |

Godot 的 C# 平台支持需要单独看：官方文档说明 C# 不支持 Web，Android/iOS 的 C# 支持仍为实验性质；Windows、Linux、macOS 的桌面 C# 是主要支持平台。当前插件的宿主是 WPF，因此 Godot 的 Linux/macOS 能力只有在宿主整体迁移后才有意义。

### 1.4 证据标记

- 【事实】：直接来自源码、官方文档、版本页面或仓库提案，文中给出路径、行号或链接。
- 【推断】：由源码、官方能力或结构关系推导，尚未运行验证。
- 【待验证】：需要原型、基准或用户确认，不能作为决策中的确定结论使用。

## 2. 当前插件功能清单与 Godot 对照

### 2.1 判定口径

每一项给一个主要判定；同一项若跨多个状态，在说明里补充。

- **可完整实现**：Godot 4.8 有直接对应能力，工程上完成移植/接口重写即可。
- **可部分实现**：有相近能力，但算法、参数、视觉或行为不等价，需要降级、调参或自行补齐。
- **需额外开发**：Godot 无现成能力，但可在 Godot 或 .NET 侧自行实现；工作量可能很大，不等同于"不能做"。
- **需第三方方案**：依赖社区扩展或第三方产品，不属于 Godot 核心能力。
- **不可实现**：在 Godot 4.8 官方能力加当前 WPF 宿主边界内无可行实现；必须修改架构或换路线。

### 2.2 场景、模型与资源包

| ID | 功能 | 当前实现 | Godot 对应与差异 | 判定 |
| --- | --- | --- | --- | --- |
| F01 | glTF/GLB 模型加载与显示 | `ModelFilePreprocessor` 直接处理 `.gltf/.glb`，Nex 导入 | `GLTFDocument` + `GLTFState` 官方支持运行期加载 `.gltf/.glb`；二进制 GLB 优先；需重新处理材质、贴图、坐标和动画映射 | 可完整实现 |
| F02 | OBJ、FBX、STL、PLY、DAE、3DS 导入 | 通过 `AssimpNetter` 转为 glb 缓存后交给 Nex | 运行期官方文档列出 glTF 与 FBX（4.3 起 `FBXDocument`/`FBXState`）；OBJ/STL/PLY/DAE/3DS 需保留外部转换或使用编辑器导入，不能直接走运行期加载 | 可部分实现 |
| F03 | 多模型、插槽、节点树与 2.4 米拟合 | `SceneRenderer.CreateModelSlot`、`FitCharacter`、`NodeState`；编辑器 4+1 预览槽，前台 5 个角色 | Godot `Node3D` 子树、`AABB`/包围盒拟合；逻辑可以移植，需重建槽位管理与节点命名规则 | 可完整实现 |
| F04 | 角色目录、标签、分组、ShaderMix 与持久化 | `characters_catalog.json`（目录 87 条）、`SceneConfig`、分组和标签编辑 | 纯数据模型，与引擎无关；可保留 JSON/数据契约，映射到 Godot 节点属性 | 可完整实现 |
| F05 | `.bp3d` 资源包导入导出与完整性校验 | ZIP + JSON v0、SHA-256 校验、包内模型/贴图/配置 | Godot 有 `ZIPReader`/`ZIPPacker`，或继续在 .NET 侧处理；ZIP 内模型运行期加载 | 可完整实现 |
| F06 | 资产库、下载、缓存与目录 | `AssetLibraryService` 访问本地/远程资源与包 | 可继续用 .NET HTTP/缓存，或 Godot `HTTPRequest`；与渲染引擎解耦 | 可完整实现 |

### 2.3 相机与视图

| ID | 功能 | 当前实现 | Godot 对应与差异 | 判定 |
| --- | --- | --- | --- | --- |
| F07 | 轨道、平移、缩放、视角预设、轴对齐视角 | `SceneRenderer.OrbitCamera/PanCamera/ZoomCamera`、`SetEditorView` | `Camera3D` 加自定义控制器；数学可移植 | 可完整实现 |
| F08 | 镜头配置：焦距、光圈、对焦、景深、白平衡、放大倍率等 | `CameraShotConfig`、`ApplyShotOptics`、`SetShotFocus`，编辑器可直接调参 | Godot 有 `CameraAttributesPhysical/Practical` 与景深，但白平衡、镜头风格和参数单位不同；部分需改用环境调整或自定义后处理 | 可部分实现 |
| F09 | 分辨率、帧率、渲染缩放、曝光、背景模式 | `RenderQualitySettings`、`SetBackgroundMode`、`Engine.max_fps`（若迁移后的对应设置） | 视口尺寸、`Engine.max_fps`、3D 分辨率缩放、`WorldEnvironment`；网格背景需要自绘 | 可完整实现 |
| F10 | 角色入场、总览、镜头摇摆、事件推镜 | `ActionConfig`/`ShotConfig` 加关键帧与自定义代码 | `AnimationPlayer` 或 `_Process` 中的自定义逻辑；可重建 | 可完整实现 |

### 2.4 光照、材质与后处理

| ID | 功能 | 当前实现 | Godot 对应与差异 | 判定 |
| --- | --- | --- | --- | --- |
| F11 | 方向光、点光、聚光及颜色/强度/范围/角度/阴影参数 | `SyncLights`、`ApplyLightProperties` | `DirectionalLight3D`、`OmniLight3D`、`SpotLight3D`；能量单位、衰减、阴影质量需要标定 | 可完整实现 |
| F12 | 灯光关键帧与亮度/颜色动画 | `ApplyLightKeyframes` | `AnimationPlayer` 或代码；可重建 | 可完整实现 |
| F13 | PBR 材质参数覆写、材质快照、ShaderMix | `ShaderOverrides`、`ApplyAppearance`、`MaterialSnapshot`，参数含金属度、粗糙度、环境光、不透明度、自发光、色调等 | `StandardMaterial3D`/`ORMMaterial3D` 覆盖大部分参数；自定义混合权重与贴图通道需映射 | 可完整实现 |
| F14 | 自定义着色器参数（`key=value`）、节点图与 12 个渲染通道/6 个材质通道 | `ParseShaderOverrides`、`EvaluateGraph`；约 40 种节点，CPU 求值后写入渲染器与材质参数，不生成 HLSL | 节点图逻辑可在 C# 复用，输出改写到 Godot 材质/着色器参数；Godot 不提供这类运行时节点编辑 UI；若要把数值输出变成 Godot 着色器，需新增生成层 | 需额外开发 |
| F15 | 透明模式 0/1（WBOIT 与无序透明） | 字段 `Models.cs:133`、编辑器 `Helix3DPage.xaml.cs:226`；**当前 `SceneRenderer.cs` 中没有使用点**（静态搜索只在模型与页面出现） | Godot 内置 Alpha Blend/Hash/Scissor；没有内置 OIT/WBOIT；需自定义 `CompositorEffect` 或改行为 | 可部分实现 |
| F16 | 阴影：角色 blob 阴影层（1/5/9 层）与灯光阴影 | `CreateShadowLayers`、`UpdateShadowLayers`；当前以几何/材质生成软阴影层 | Godot 有真实阴影贴图与软阴影，但没有等价的 blob 层系统；真实阴影会改变画面，严格复刻需自建网格/材质 | 可部分实现 |
| F17 | 色调映射与曝光（ACES） | `ToneMappingMode.ACESFilm`、`ToneMappingNode.Exposure` | `Environment` 的色调映射器、曝光、亮度/对比度/饱和度调整；ACES 算法版本与色彩空间需对齐 | 可完整实现 |
| F18 | SSAO | Nex `SsaoPostEffect`：质量、半径、强度、偏移、幂、采样数、半分辨率、模糊 | Godot 有 SSAO，但参数体系与视觉不同；可通过 `Environment.ssao_*` 调参，或用 `CompositorEffect` 自写 | 可部分实现 |
| F19 | Bloom/辉光 | Nex `BloomNode`：强度、阈值、模糊次数、降采样 | Godot Glow 有强度、阈值、模糊等参数，算法不同，不能像素级复现 | 可部分实现 |
| F20 | 抗锯齿：FXAA、SMAA | `AntiAliasingMode.Fxaa/Smaa`；`SceneRenderer.cs:206-207` | 官方 4.8 文档：MSAA/SSAA 全渲染器；FXAA 与 SMAA 1x 支持 Forward+/Mobile，不支持 Compatibility；TAA/FSR2 仅 Forward+ | 可完整实现 |

### 2.5 网格、几何与动画

| ID | 功能 | 当前实现 | Godot 对应与差异 | 判定 |
| --- | --- | --- | --- | --- |
| F21 | glTF 网格、法线、切线、顶点色剥离、蒙皮权重 | `GltfPreprocessor`、Nex 导入与蒙皮；目录中 23 个模型超过 64 关节，最大 301 | Godot `MeshInstance3D`/`ArrayMesh`/`Skin`/`Skeleton3D`；glTF 标准支持。需验证 301 关节模型、每顶点 >4/8 权重、非标准扩展 | 可完整实现（需用极端模型验证） |
| F22 | 骨骼动画、程序化待机、动作触发 | glTF 动画动作、`ApplyPose`、`AnimationTrigger` 与自定义选择逻辑 | `AnimationPlayer`/`AnimationTree`、`Skeleton3D`；动作选择、过渡与触发逻辑需移植 | 可完整实现 |
| F23 | 轮廓与拾取用凸包/包络 | `GetModelOutlinePoints`、`PointInPolygon`，CPU 投影 | 算法可移植到 C#/Godot 数学类型，或使用 `MeshDataTool`；不依赖引擎 | 可完整实现 |
| F24 | 角色姿态、模型变换、骨骼局部变换 | `ApplyPose`、`ApplyTransform`、节点姿态保存 | `Node3D`/`BoneAttachment3D`/`Skeleton3D`；可重建 | 可完整实现 |

### 2.6 纹理与 GPU 资源

| ID | 功能 | 当前实现 | Godot 对应与差异 | 判定 |
| --- | --- | --- | --- | --- |
| F25 | 图片/纹理加载、WebP 转 PNG、贴图上限 1024、mipmap | `ModelFilePreprocessor`/`GltfPreprocessor` 与 ImageSharp；Nex 纹理上传 | Godot `Image`/`ImageTexture`/压缩纹理，支持运行期加载 WebP；mipmap、sRGB、过滤、压缩格式需重新配置 | 可完整实现 |
| F26 | 纹理异步上传、45 秒超时、失败回退与重试 | `TextureUploadTimeout`（`:131`）与异步加载流程 | Godot 资源加载/线程策略不同；需要重新设计异步、超时与重试，不能照搬 | 可完整实现 |
| F27 | PBR 材质池、GPU 资源释放、跨引擎互操作 | Nex `PBRPropertyManager`，`SharedPbrPoolSize = 2048`（`:258`），延迟 3 帧释放，`ProcessRetiredImports`（`:1428`）、`Dispose` 跳过原生 teardown（`:2553-2558`） | Godot 有 `Resource`/RID/`RenderingServer` 生命周期，没有这些 Nex 特定缺陷和补丁；但需要重新设计资源创建、持有、释放与线程规则 | 可完整实现（需新实现） |
| F28 | 资产库、资源包、下载、缓存与完整性校验 | `AssetLibraryService`、ZIP/JSON/SHA-256 | 可保留 .NET 实现或使用 Godot ZIP；数据契约不变 | 可完整实现 |

### 2.7 关键帧、编辑器与交互

| ID | 功能 | 当前实现 | Godot 对应与差异 | 判定 |
| --- | --- | --- | --- | --- |
| F29 | 关键帧数据模型：相机/灯光/模型/骨骼；标量/向量/颜色；缓动与 Bézier；静态保持 | `KeyframeClip`、`ApplyKeyframes`、`PreviewKeyframeClip`、`_staticKeyframeHold` | 可保留 .NET 数据模型并映射到 Godot `Animation`/代码；运行时 `AnimationPlayer` 没有现成的同等编辑语义，但数据和求值逻辑可复用 | 可完整实现（数据与运行） |
| F30 | 关键帧时间线编辑器：16ms 预览、曲线、复制粘贴、撤销重做 | `KeyframeEditorView` 与 WPF 画布、16ms 定时器 | Godot 导出的游戏没有内置时间线编辑器；需用 `Control` 节点重写或让 WPF 编辑器通过 IPC 驱动 Godot | 需额外开发 |
| F31 | 编辑器预览槽、即时切换角色、静态关键帧保持 | `PreviewCharacters`（4 求生者 + 1 监管者）、`SetRuntimeCharacterAsync`（`:1197`） | 在 Godot 中为各槽位创建节点并切换模型；逻辑可重建。当前多引擎/延迟释放问题在 Godot 中不再是同一形态 | 可完整实现 |
| F32 | 模型/节点/灯光拾取与屏幕投影 | `PickModelAt`、`PickNodeAt`、`PickLightAt`、`ProjectToScreen`、`ScreenPointToGround`、`ScreenScaleAt` | `Camera3D.project_ray_origin/normal`、`unproject_position`/`project_position` 可用；CPU 凸包与 20px 判定移植后需对照验证 | 可完整实现 |
| F33 | Gizmo（平移/旋转/缩放）、轴向约束、锚点、拖拽 | WPF `GizmoLayer`、`GizmoMode`、`GetGizmoAnchor` | Godot 只有编辑器内的 Node3D Gizmo，导出的运行时不提供；需要在 3D 中自绘操作器，或在嵌层中自建；与叠加层约束相同 | 需额外开发 |
| F34 | 鼠标、键盘、快捷键、拖拽与焦点 | WPF 输入事件与编辑器快捷键 | Godot `InputEvent`/`Control` 可做；但嵌入 WPF 时的焦点、输入转发与多窗口需要额外验证 | 可完整实现 |
| F35 | 编辑器与前台实时联动、选中项同步 | 编辑器与前台通过事件/定时刷新共享数据 | 可用 Godot 信号/自定义消息总线；需要重新实现 | 可完整实现 |

### 2.8 叠加层与 UI 渲染

| ID | 功能 | 当前实现 | Godot 对应与差异 | 判定 |
| --- | --- | --- | --- | --- |
| F36 | 网格、坐标轴、模型轮廓、灯光/相机图标、状态与序列叠加 | `Controls/HelixSceneView.xaml:7-26`：`GridOverlay`、`GizmoLayer`、`LightLayer`、`CameraLayer`、`OutlineLayer`、`ViewAxes` 等 WPF Canvas，33ms 刷新 | Godot 可用 `CanvasLayer`/`Control` 重绘，或用 3D `ImmediateMesh`；**无法把 WPF 控件叠在原生 Godot 子窗口上**，除非用额外透明覆盖窗口或整层迁移到 Godot | 需额外开发（Godot 内）；当前 WPF 叠加方式不可实现 |
| F37 | 颜色分级：15 个参数、LUT、像素级效果 | `HelixRendererEffect`（`ShaderEffect`）+ `ColorGrade.ps`，采样 `Input` 与 `CurveLut`；处理顺序：像素化→曝光→对比度→饱和度→色相→高光→色温/色调→LUT→棕褐→反相→暗角→颗粒→扫描线→gamma | 需把 `ColorGrade.ps` 逻辑改写为 Godot 画布/后处理着色器；WPF 的 `ShaderEffect` 不可复用，改写着色器后需逐项比对参数与画面 | 可完整实现（重写着色器） |
| F38 | 编辑器主界面：菜单、场景树、Inspector、资源面板、撤销重做（24 步）、复制粘贴、对话框 | `Helix3DEditorWindow.xaml(.cs)`；WPF 控件、MVVM、`Helix3DEditorWindow` 约 3 千行后置代码 | Godot 可用 `Control`/`Window`/`Tree`/`ItemList`/主题系统重写；没有 WPF 控件复用，MVVM/DI 需重新适配 | 需额外开发 |
| F39 | 关键帧曲线/取色/Shader Graph/ColorCurveEditor/模型着色器窗口/标签管理器 | WPF 自定义画布、`ColorPicker`、`ShaderGraphView`、`ColorCurveEditor` 等 | 可在 Godot 中重写为 `Control` 图/线/取色器；逻辑可复用，UI 重写量大 | 需额外开发 |
| F40 | 后端设置页、资源包页、本地化（resx/WPFLocalizeExtension） | `Helix3DPage.xaml(.cs)`、`Locales/*.resx` | 若全部改 Godot，需要重建设置页与本地化；若保留 WPF 壳，需要桥接。Godot 支持系统字体/主题，但 `.resx` 机制不能直接用 | 需额外开发 |
| F41 | 中文字体、DPI 缩放、窗口样式 | WPF 字体渲染与 DPI 感知 | Godot `Theme`/`SystemFont` 能显示中文；嵌入窗口后的 DPI、字体渲染、焦点、鼠标坐标需验证 | 可完整实现（验证项） |

### 2.9 生命周期、宿主集成与导出

| ID | 功能 | 当前实现 | Godot 对应与差异 | 判定 |
| --- | --- | --- | --- | --- |
| F42 | 插件入口、生命周期、DI 注册、后台页/前台窗口/编辑器启动器 | `Plugin.cs` 在宿主构建前注册；`FrontedWindowInfo` 声明窗口；宿主负责窗口创建/关闭 | Godot 不是 WPF 插件；宿主插件 SDK 注入的是 WPF Page/窗口。需改造宿主或增加进程桥接；不能按现有插件接口注册 Godot 窗口 | 需额外开发（宿主改造） |
| F43 | 宿主共享数据与事件：选人/禁用、进度、倒计时、阵营、特质、模式、地图与地图 V2 状态 | `Helix3DFrontWindow.xaml.cs:211-310` 等事件处理；`ISharedDataService`、`ICharacterSelectionService` | 数据层可继续用 .NET 事件；Godot 侧通过消息桥接收；需定义同步协议与线程边界 | 需额外开发 |
| F44 | 多窗口：前台、编辑器、多个预览同时存在 | 多个 WPF 窗口共享一台渲染器与数据 | Godot 可在一个引擎内创建多个 `Window`；LibGodot 每进程一个实例；2dog 也限制同一时间一个活动引擎；多个宿主窗口如何共享渲染上下文需验证 | 需额外开发（结构变化） |
| F45 | Spout2 输出与 OBS 窗口捕获 | 宿主 `Spout2WindowBridgeService` 捕获支持 Spout 桥接的窗口；前台窗口默认 `SupportsSpoutBridge = true`（`Helix3DFrontWindow.xaml.cs:16`），编辑器启动器显式关闭 | Godot 没有官方 Spout2；社区 `godot-spout` GDExtension、Asset Store 的 Spectator Stream Exporter 可作候选；OBS 也可捕获独立窗口，但嵌入子窗口/透明覆盖会改变捕获方式 | 需第三方方案 |
| F46 | 退出、Dispose、失败回退、日志与诊断 | `SceneRenderer.Dispose` 跳过 Nex 原生 teardown；插件使用宿主日志与临时调试日志；纹理等待超时 | Godot 有自己的节点/资源释放、异常和日志机制；需要重做关闭顺序、超时、失败恢复与日志收集；Godot 的日志可接入 .NET 日志 | 可完整实现（重新设计） |
| F47 | 插件打包与升级 | 插件 DLL + 原生依赖 + `manifest.yml`，由宿主插件机制加载 | Godot 需要导出模板、导出包（`.pck`）与 .NET 产物；若嵌在 WPF 插件内，需要随插件分发引擎库与项目数据；升级方式随之变化 | 需额外开发 |
| F48 | `.bp3d` 包、目录与用户数据兼容 | ZIP/JSON、SHA-256、`characters_catalog.json`、配置目录 | 可保持数据格式与目录；Godot 消费转换后的 glb/贴图或原生资源；无需改变用户数据契约（需逐字段验证） | 可完整实现 |
| F49 | 跨平台 | 当前宿主为 WPF，插件只支持 Windows x64 | Godot 支持 Windows/Linux/macOS 桌面，但 WPF 宿主阻断；Spout2、窗口互操作、插件 SDK 也会影响 Linux/macOS；C# 在 Web 不支持 | 需宿主迁移后才可实现 |

## 3. 无法完整实现或需要额外工作的功能

第 3.1–3.10 节逐项说明这些功能：当前实现、Godot 限制或差异、对插件的影响、原因、替代方案与风险。第 2 节中判定为可完整实现的项目在第 4 节给出实现路径。

### 3.1 WPF 内嵌 Godot 视口与零拷贝表面

- **功能名称**：在现有 WPF 窗口/控件树中显示 Godot 3D 画面，并保持 GPU 直通与低延迟。
- **当前实现**：`HelixSceneView.xaml:20-21` 用 `hx:HelixViewport` 承载 WPF 控件；`SceneRenderer.cs:194-203` 通过 D3D11 适配器 LUID 创建 Vulkan 上下文，启用 Win32 外部内存，并设置 `EngineInteropTarget.WPF`。Nex 原生承担 WPF 互操作。
- **Godot 限制或差异**：Godot 4.8 没有官方 WPF 控件；没有官方 C# 绑定用于 `GodotInstance`；LibGodot 为实验性嵌入式库；Windows 下没有标准的宿主 HWND 注入路径（提案 #14435 仍为 Open）；Godot 原生 Vulkan 设备未启用 `VK_KHR_external_memory_win32` 等宿主共享所需扩展；D3D12 的 native handle 互操作在现有资料中主要用于外部纹理导入 Godot（外部→Godot），不是 Godot→WPF；WPF `D3DImage.SetBackBuffer` 需要 D3D9 surface。共享纹理/外部内存相关提案仍为 Open。
- **对插件的影响**：口径 A 下无法用官方支持的方式把 Godot 视口嵌进当前 XAML 布局，无法保持当前 GPU 直通与叠加层；采用窗口托管时，编辑器中的 WPF 叠加层、Gizmo、鼠标交互与多窗口会成为主要问题。
- **原因**：Godot 的窗口、渲染设备、输入和 UI 都围绕自己的场景树和 DisplayServer 设计；嵌入其他应用的宿主表面不是 4.8 的正式能力。2dog 等第三方嵌入框架在 WPF 上也只能走 CPU 回读，或只对 Avalonia/Qt/MAUI 提供零拷贝。
- **替代方案与风险**：
  1. 独立 Godot 进程 + Win32 `SetParent`/`WinFormsHost` 托管。风险是 airspace、焦点/输入转发、DPI 缩放、OBS 捕获、窗口层级和剪裁；编辑器叠加层仍须迁入 Godot 或改用额外覆盖窗口。
  2. CPU 回读（`ViewportTexture`/`get_image`）到 WPF `WriteableBitmap`。1080p60 的理论原始带宽约 475 MiB/s，1440p60 约 844 MiB/s，另有格式转换、拷贝和额外延迟；不建议作为 60/120 帧主路径。
  3. 自研原生桥（共享纹理、WPF 端 D3D 互操作）或等待 Godot 上游提案落地。研发与维护成本高，上游 API 可能变化。
  4. 使用 2dog 等第三方嵌入框架。其 WPF 宿主不在官方支持的宿主列表内，WinForms 宿主也不支持控件叠加；许可证/维护/升级/性能均需评估。

### 3.2 WPF 编辑器 UI 与 Canvas 叠加层

- **功能名称**：场景树、Inspector、资源面板、菜单、快捷键、撤销重做、复制粘贴、标签管理、对话框；网格/坐标轴/轮廓/灯光/相机/状态叠加。
- **当前实现**：`Helix3DEditorWindow.xaml(.cs)`（约 3195 行 XAML、3021 行代码）以及 `HelixSceneView.xaml` 的多个 WPF Canvas；叠层按 33ms 定时刷新，点击/拖拽走 WPF 输入。
- **Godot 限制或差异**：Godot 有 `Control`/`CanvasLayer`/`Tree`/`ItemList`/`Theme`，可在 Godot 内重写；但全部 WPF 控件、数据绑定、MVVM/DI、`resx` 本地化、布局与样式不能复用。在口径 A 下，WPF 控件无法可靠叠在原生 Godot 子窗口之上。
- **对插件的影响**：编辑器是现有产品差异化程度最高的部分，迁移后需要重写全部交互；若保留 WPF 编辑器，则必须设计进程间协议，把编辑操作、选中、拖动、撤销等传给 Godot，复杂度和延迟都上升。
- **原因**：UI 工具链不同；WPF 的 XAML/控件树与 Godot 的节点/主题体系不等价；嵌入式原生渲染表面与 WPF 控件的 airspace 冲突。
- **替代方案与风险**：口径 B 下在 Godot 中重写 UI（工作量最大，但交互一致、可跨平台）；口径 A 下保留 WPF 作为编辑器壳，Godot 只负责输出画面，并用“透明覆盖窗口 + 同步位置/尺寸/DPI”模拟叠层（容易错位、输入穿透/焦点问题多）；或把编辑器叠层也搬进 Godot，使编辑器只剩 Godot 窗口。主要风险是交互回归、DPI/多屏、OBS 捕获和用户习惯变化。

### 3.3 Gizmo、关键帧编辑器、Shader Graph 与取色/曲线工具

- **功能名称**：3D Gizmo（平移/旋转/缩放）、关键帧时间线、Shader Graph 节点画布、ColorCurveEditor、模型着色器窗口、标签管理器、取色弹窗。
- **当前实现**：WPF 画布/控件与事件代码，关键帧 16ms 定时预览；Shader Graph 的求值逻辑在 `SceneRenderer`（约 40 种节点，输出 12 个渲染通道与 6 个材质通道）。
- **Godot 限制或差异**：Godot 编辑器中的 Node3D Gizmo、AnimationPlayer 编辑界面在导出的运行时不提供；运行时的 `AnimationPlayer` 可以播放，不等于有时间线编辑器。Godot 没有内置的 Shader Graph 编辑器；可用 `Control` 自建节点画布，但节点类型、曲线、撤销和布局都需开发。
- **对插件的影响**：编辑器可用性取决于这些工具；若要在 Godot 内保持同等能力，需要投入明显的 UI 与编辑逻辑开发；若保留 WPF 侧工具，需要通过 IPC 同步场景/关键帧/材质状态，实时性和一致性需要设计。
- **原因**：编辑工具属于宿主应用层，不是渲染引擎 API；当前实现深度依赖 WPF 数据绑定、画布和输入模型。
- **替代方案与风险**：方案一是将编辑层全部迁入 Godot；方案二是保持 WPF 编辑层、Godot 只做渲染并用进程间协议同步；方案三是引入商业/开源 DCC 工具（Blender 等）替代部分编辑，但不符合插件内即时编辑的交互目标。风险主要是开发周期、编辑器性能、撤销/重做一致性和用户重新学习成本。

### 3.4 WPF 像素着色器颜色分级

- **功能名称**：渲染器颜色分级与曲线 LUT。
- **当前实现**：`HelixRendererEffect : ShaderEffect` 使用 `pack://application:,,,/neo-bpsys-wpf.Helix3D;component/Controls/ColorGrade.ps`，参数包括曝光、对比度、饱和度、色相、高光、色温/色调、LUT、棕褐、反相、暗角、颗粒、扫描线、gamma 等；由 WPF 对视口输出做像素处理。
- **Godot 限制或差异**：不存在可复用的 WPF `ShaderEffect` 链路；需要把 `ColorGrade.ps` 重写为 Godot 画布/后处理着色器，或在 `SubViewport` 输出上执行等价后处理。参数顺序、LUT 采样、gamma 与色彩空间需要逐项核对。
- **对插件的影响**：画面风格会受影响，因此必须重写着色器并做视觉验证。
- **原因**：两套渲染管线的后处理位置、颜色空间和合成方式不同。
- **替代方案与风险**：按 `ColorGrade.ps` 逐段移植；准备一组固定场景/参数生成基准截图，与当前版本比对；风险是色温、gamma、扫描线/颗粒等细节出现可见差异，或 Godot 叠加层与 WPF 输出之间有二次色彩转换。

### 3.5 关键帧、动画与动作触发

- **功能名称**：相机/灯光/模型/骨骼关键帧数据、关键帧预览、待机动画与角色动作触发。
- **当前实现**：`KeyframeClip` 数据模型、`ApplyKeyframes`、`PreviewKeyframeClip`、`ApplyIdleClips`、`AnimationClip`/`Trigger` 逻辑，以及 Godot 迁移后的 `AnimationPlayer` 可播放。
- **Godot 限制或差异**：运行期可播放/混合动画，但没有与当前 WPF 编辑器等价的编辑界面；动作触发、idle 选择、骨骼属性路径、静态关键帧保持等逻辑需重写。
- **对插件的影响**：前台动画和编辑器关键帧功能必须重新实现；若只迁移前台，编辑仍留在 WPF，需要明确"哪一侧是数据权威"。
- **原因**：关键帧系统的一半是编辑器、一半是运行时求值；当前求值逻辑和界面强绑定。
- **替代方案与风险**：将数据模型保留在 .NET，定义关键帧数据到 Godot `Animation`/属性动画的映射；用自动对比工具检查每个轨道在关键时间点的结果。风险是关键帧插值（Bézier/缓动）、骨骼路径、模型缩放/旋转顺序不同造成偏差。

### 3.6 透明、阴影与后处理的视觉一致性

- **功能名称**：透明模式/OIT、blob 阴影、SSAO、Bloom、景深/镜头与 ACES 输出。
- **当前实现**：透明模式字段与编辑器项存在但未在 `SceneRenderer.cs` 使用（F15）；阴影由 `CreateShadowLayers`/`UpdateShadowLayers` 生成；SSAO/Bloom 参数见 `SceneRenderer.cs:214-233`；ACES 与曝光见 `:204`。
- **Godot 限制或差异**：Godot 没有内置 WBOIT/OIT 透明；没有与 blob 阴影相同的层系统；SSAO/Bloom 的算法、采样、降采样与模糊方式不同；Godot 阴影是真实阴影贴图；景深、镜头参数不同。
- **对插件的影响**：迁移后画面不会自动与现版本一致；依赖精细调色的直播/展示效果需要重新调参。透明模式当前未接线，可作为"不迁移/丢弃"或"在 Godot 中补齐"的独立决策项。
- **原因**：后处理和阴影是渲染器实现相关算法，不是格式标准；当前插件的视觉效果针对 Nex 的参数调过。
- **替代方案与风险**：接受视觉升级（真实阴影、Godot 的 SSAO/Bloom）并重新做视觉验收；或者在 Godot `CompositorEffect` / 自定义着色器中复刻算法。风险是画面风格变化、GPU 开销变化、需要新增回归基线。

### 3.7 模型格式与素材导入管线

- **功能名称**：OBJ/FBX/STL/PLY/DAE/3DS 导入、Draco 压缩 glTF、贴图预处理（WebP→PNG、上限、顶点色剥离）。
- **当前实现**：`ModelFilePreprocessor` 用 `AssimpNetter` 转 glb 缓存；`GltfPreprocessor` 处理贴图与顶点；运行时直接加载 glb；`.bp3d` 包分发预处理结果。
- **Godot 限制或差异**：运行期文档列出 glTF 与 FBX（4.3 起）；OBJ/STL/PLY/DAE/3DS 不在运行期加载清单，通常走编辑器导入管线；Godot 核心不支持 KHR_draco_mesh_compression，第三方 GDExtension（如 GDDraco）或上游导入补丁仍在演进，需按实际版本验证。
- **对插件的影响**：最终用户导入非 glTF 模型可能仍要保留现有 .NET 预处理（Assimp）再交给 Godot；Draco 压缩模型要么先解压转存，要么引入扩展。格式支持范围会收缩，或预处理链继续存在。
- **原因**：Godot 的运行期加载与编辑器导入是两套路径，核心导入器覆盖的格式有限。
- **替代方案与风险**：保留 .NET 预处理，把 Godot 当作 glTF/FBX 运行期渲染器；对 Draco 做解压/转 glb 或评测 GDDraco；风险是引入双格式转换链、额外磁盘缓存与导入延迟，压缩包和贴图处理需重新验证。

### 3.8 多窗口、宿主事件与 Spout2/OBS

- **功能名称**：前台窗口、编辑器、多个预览窗口同时工作；宿主事件驱动画面；Spout2 输出；OBS 捕获。
- **当前实现**：前台与编辑器为 WPF 顶层窗口，共用 `SceneRenderer` 数据；`Helix3DFrontWindow.xaml.cs` 监听十余个宿主事件；编辑器和前台窗口通过 `SupportsSpoutBridge` 暴露给宿主 Spout2 桥；OBS 捕获窗口。
- **Godot 限制或差异**：LibGodot/2dog 都强调每进程一个活动引擎实例（2dog 可顺序重启）；一个 Godot 引擎可以创建多个 `Window`，但与 WPF 多窗口共享同一渲染器、宿主事件、Spout 桥的组合仍需重新设计。Godot 无官方 Spout2；第三方扩展或独立窗口捕获影响可用性。
- **对插件的影响**：直播工作流的观众输出路径（Spout2、OBS 捕获）和编辑器/前台联动必须重新验证；不能假设现有 "窗口即输出" 的方式在 Godot 中保持不变。
- **原因**：窗口、渲染设备、输入和插件生命周期都绑定宿主/WPF；Spout2 是 Windows 原生桥接能力，不是 Godot 内置功能。
- **替代方案与风险**：每个窗口一个 Godot 进程（隔离好但资源开销大、多引擎数据同步复杂）；一个 Godot 进程多窗口（需验证多窗口输入/捕获）；只把前台输出给 Godot，编辑器保留 WPF + IPC；Spout2 用第三方 GDExtension 或保留宿主侧桥接。风险是资源成倍增长、OBS 捕获兼容性、延迟与音视频同步。

### 3.9 跨平台与产品形态

- **功能名称**：跨平台渲染能力。
- **当前实现**：WPF + Windows x64；使用 D3D11 LUID、Win32 外部内存、WPF 互操作、Spout2 窗口桥。
- **Godot 限制或差异**：Godot 引擎本身支持 Windows/Linux/macOS；但 WPF 宿主只支持 Windows；Spout2 与部分窗口互操作是 Windows 特定；C# 在 Web 不支持，移动端 C# 为实验性。
- **对插件的影响**：在 neo-bpsys-wpf 未迁移宿主前，Godot 的跨平台收益无法兑现；若把 3D 编辑器做成 Godot 独立应用，则可获得跨平台，但那是产品形态变化。
- **原因**：平台限制来自宿主和原生互操作，不是渲染器本身。
- **替代方案与风险**：短期不把跨平台作为更换理由；若战略目标确为跨平台，需要同时评估宿主迁移、插件 SDK、OBS/Spout 的替代方案，成本远高于渲染替换。

### 3.10 性能、内存与启动时间

- **功能名称**：帧率、GPU 占用、内存、启动与加载时间、包体。
- **当前实现**：Nex 1.4.0 的 headless Vulkan + WPF 互操作；场景中 5 个角色、SSAO/Bloom/AA；当前实测数据未建立（仅有构建产物体积）。
- **Godot 限制或差异**：没有同一场景下的 Godot/Nex 基准数据；Godot 引擎初始化、导出包挂载、着色器编译、托管启动都可能改变延迟；若采用嵌入/回读，额外拷贝与同步会降低帧率。
- **对插件的影响**：性能不能靠"游戏引擎通常更快"来推断；当前插件的瓶颈、GPU 行为与驱动交互有独立风险（见已完成的死锁排查），更换引擎不能自动消除。
- **原因**：渲染架构、场景规模、驱动、互操作和测量条件都影响结果。
- **替代方案与风险**：在 PoC 中用同一场景做 A/B 基准测试（见 6.2 与 7.5）；未测前不要承诺性能提升。风险是 PoC 场景无法代表 87 个角色与直播多窗口负载。

## 4. 可完整实现项的实现路径与注意事项

以下列出判定为可完整实现项目的实现路径与注意事项。这里的"可完整实现"只在 Godot 引擎层面成立，不包含嵌入 WPF 的成本。

| 功能（ID） | 实现路径 | 关键注意事项 |
| --- | --- | --- |
| 模型加载与场景管理（F01、F03、F04） | 用 `GLTFDocument`/`GLTFState` 在运行期加载 glb，每个模型一个 `Node3D` 子树；用 AABB 拟合到 2.4 米；将目录、插槽、标签、分组、ShaderMix 保留为 .NET 数据并映射到节点属性 | 材质/贴图/坐标/骨骼映射要逐角色核对；加载失败必须回滚已加入的节点；当前 4+1 预览槽在编辑器中是同一引擎的多个模型，迁移后仍可这样组织 |
| 资源包与资产库（F05、F06、F28、F48） | 保留 `.bp3d` ZIP+JSON 与 SHA-256 校验（.NET `ZipArchive` 或 Godot `ZIPReader`/`ZIPPacker`）；下载/缓存留在 .NET 层，Godot 只接收已校验的 glb/贴图与清单 | 不要改用户数据格式；包内路径大小写、ZIP 条目顺序、临时目录和并发下载；Godot 消费 glb 时需重新生成索引，不能再依赖 Nex 缓存 |
| 相机与视图（F07、F09、F10） | `Camera3D` + 自定义控制器；视口尺寸、3D 缩放、`Engine.max_fps`；`WorldEnvironment` 背景；网格背景用 `CanvasLayer` 或着色器 | 编辑器的轨道/平移/缩放数学保留，但注意 Godot 坐标系、Y 向上、视口像素与 DPI；推镜/摇摆用 `AnimationPlayer` 或 `_Process` 复现节奏 |
| 灯光与 PBR（F11、F12、F13、F17） | `DirectionalLight3D`/`OmniLight3D`/`SpotLight3D`；`StandardMaterial3D`/`ORMMaterial3D`；ACES + 曝光用环境属性；关键帧用 `Animation`/代码 | 颜色空间、光强单位、衰减、阴影距离和 PBR 贴图通道需标定；当前 `ShaderOverrides` 的每个字段要给出 Godot 映射表；`MaterialSnapshot` 语义保留用于恢复默认值 |
| 网格、蒙皮与动画（F21、F22、F24） | `MeshInstance3D`、`Skeleton3D`、`Skin`、`AnimationPlayer`/`AnimationTree`；glTF 导入或运行期构造；姿态/变换用 `Node3D` 属性 | 用目录中的极端角色（301 关节）验证关节上限、每顶点权重和 GPU/CPU 蒙皮；检查根运动、骨骼重定向、动画名称与路径；`ApplyPose` 的程序化逻辑需重写 |
| 轮廓与拾取（F23、F32） | 沿用 CPU 凸包/投影逻辑，改用 Godot 数学类型；屏幕-世界转换用 `Camera3D.unproject_position`/`project_position`/`project_ray_origin` | 拾取半径、遮挡、DPI 与视口缩放；当前以 20px 半径选节点，迁移后需做交互回归；不要误把物理碰撞体当作现有拾取语义 |
| 纹理与资源生命周期（F25、F26、F27） | Godot `Image`/`ImageTexture`/压缩纹理；.NET 侧可继续做 WebP→PNG 与尺寸上限；资源加载、上传和释放按 Godot 规则重写；移除 Nex 的 2048 锚点、3 帧延迟释放和跳过 teardown 的规避 | 301 关节与多角色场景下纹理/骨骼/材质内存要重新测；Godot 资源释放需保证在渲染线程/主线程正确时机；不要把 Nex 的 PBR 池补丁原样移植 |
| 颜色分级（F37） | 把 `ColorGrade.ps` 改写为 Godot 画布/后处理着色器；保留 15 参数与 256×1 LUT；在固定测试场景中逐项比对 | 参数默认值、LUT 采样过滤、sRGB/线性空间、gamma、叠加层顺序；考虑把分级放到 `SubViewport` 输出上，避免作用于 UI 层 |
| 运行期关键帧、预览与联动（F29、F31、F35、F46、F49） | 关键帧数据留在 .NET，运行时用 `Animation`/`AnimationPlayer` 或代码应用；预览槽用 `Node3D` 模型切换；联动/日志实现为新的事件与日志接口；跨平台只在宿主迁移后评估 | 当前编辑器/前台的共享渲染器变成多进程/多节点后，需要定义"谁是权威数据"；撤销/重做和历史快照保留在数据层；关闭顺序要重新验证 |

## 5. 未来开发的优点与缺点

| 维度 | 优点与依据 | 缺点与依据 |
| --- | --- | --- |
| 长期维护 | Godot 是 MIT 开源引擎，发布活跃：4.6（2026-01-26）、4.7.2（2026-08-18）、4.8（2026-12-10）；GitHub 约 122,706 星、3,057 名贡献者（2026-12-22），修复和新功能持续进入。 | 当前代码中为 Nex 1.4.0 写的 PBR 池、资源回收和 teardown 规避都需要替换为 Godot 生命周期；Godot 4.8 要求 .NET 10，C# API 随版本演进，升级要重新编译和回归；LibGodot/2dog 等嵌入层仍属实验或第三方，升级风险更高。 |
| 开发效率 | 场景树、资源系统、`AnimationPlayer`、材质/灯光节点、内置后处理降低基础的 3D 开发量；MIT 许可无商业授权阻碍；C# 与现有 .NET 技能可以衔接。 | 现有 WPF 工具链、MVVM/DI、XAML、resx 本地化不能复用；编辑器、叠加层、Gizmo、关键帧和 Shader Graph 必须重写或通过 IPC 桥接，前期效率反而下降；嵌入层没有官方支持，调试跨进程问题更复杂。 |
| 生态与社区 | 长期使用 Godot 的教程、插件、资产和问题解答丰富；glTF、PBR、动画、粒子、后处理有成熟路径；开源可审计、可改。 | WPF 嵌入相关的生态很窄，官方之外主要是 LibGodot 样例、2dog 和少数 GDExtension；C# 侧生态弱于 C++/GDScript；当前项目的需求量（WPF 编辑器、Spout2、OBS、内部数据事件）很少有现成方案。 |
| 跨平台能力 | Godot 本身支持 Windows、Linux、macOS，桌面 C# 主要支持平台；若产品未来做跨平台独立应用，引擎层可复用。 | 当前宿主是 Windows-only WPF；Spout2、Win32 互操作、插件 SDK 和 OBS 依赖仍会限制跨平台；C# 不支持 Web，移动端为实验性。短期拿不到跨平台收益。 |
| 调试与测试 | Godot 有远程调试器、性能分析器、场景检查器，可检查引擎内部节点/资源；开源便于定位引擎问题。 | 嵌入 WPF 后需要同时调试 WPF、Godot、桥接层与 GPU 互操作；现有 WPF 自动化与日志习惯不能直接用于 Godot 节点/资源；多进程、CPU 回读场景会给性能分析和问题复现增加变量。 |
| 团队学习成本 | 团队已有 C#/.NET 经验，学习 Godot API、场景树和 GDScript 的曲线相对可控；需要时可阅读引擎源码。 | WPF 与 Godot 的 UI/渲染/输入模型差异大；要掌握 `RenderingServer`、资源生命周期、画布/着色器、窗口与线程规则；为了迁移还要学习 LibGodot/2dog 的非标准嵌入方式，知识面从"WPF + 一个渲染库"扩展到"WPF + 两个引擎/窗口系统"。 |
| 版本升级风险 | Godot 社区大，问题容易被发现和修复；版本节奏稳定（每年两个 minor 分支）。 | 4.6 引入 LibGodot、4.8 要求 .NET 10，说明嵌入和宿主相关接口仍在变化；2dog 的版本需追踪 Godot 与 .NET；当前 Nex 1.4.0 是相对稳定的固定依赖。若采用非官方嵌入，Godot 升级可能导致无法跟随。 |
| 与现有架构契合度 | Godot 的场景/节点模型适合 3D 编辑器/游戏式功能；与 .NET 数据层可以通过进程边界或 C# 互操作结合。 | 当前架构是 WPF 页面 + MVVM + DI + 插件 SDK + 共享宿主服务；Godot 的 `Node`/场景/窗口/输入与这些边界不匹配。口径 A 需要自研宿主互操作，口径 B 需要重写编辑器与宿主集成；两种都比继续使用 Nex 1.4.0 更远离现有架构。 |

## 6. 更换 Godot 的影响评估

### 6.1 渲染效果与视觉一致性

当前插件的视觉基线由以下因素共同决定：ACES 色调映射、曝光、Nex SSAO/Bloom 参数、FXAA/SMAA、模型 PBR 覆盖、blob 阴影层、WPF `ColorGrade.ps` 的 15 参数与 LUT、WPF 字体/叠加层抗锯齿。Godot 的对应实现不是同一套算法：

- ACES：Godot 的 tonemapper 选项与 Nex 的 `ACESFilm` 都叫 ACES，但实现/参数可能需要调校；曝光、颜色空间与 sRGB/线性转换都可能改变结果。
- SSAO/Bloom：参数含义、采样、降采样和模糊不同，换到 Godot 后需要逐项调参；不能把这称为"同样效果"。
- 阴影：Nex 用几何/材质 blob 阴影层；Godot 使用真实阴影贴图。真实阴影可能更接近物理，但画面会不同，性能特征也不同。
- 颜色分级：`ColorGrade.ps` 可重写，但为 WPF 视口编写的像素着色器不能直接运行；需要验证 LUT 采样、gamma、扫描线/颗粒和叠加顺序。
- 字体与 UI：WPF 文本渲染与 Godot 主题/字体渲染不同；如果编辑器 UI 重写，布局和文字抗锯齿都会变化。
- 抗锯齿：4.8 支持 SMAA 1x 与 FXAA（Forward+/Mobile），但算法实现与 Nex 不同，画面会有差异。

**验证建议（【待验证】）**：准备固定场景与相机，覆盖 5 个角色的代表性镜头、不同材质/透明、SSAO/Bloom/AA/颜色分级开关；对同一时刻截取当前版本和 Godot 版本，采用逐像素差异、SSIM 或 CIEDE2000 指标，并人工查看肤色、暗部、高光、透明边缘与文字。先设定可接受的阈值和例外清单，再做迁移决策。当前没有任何基准截图与阈值，不能先给出"视觉一致"的承诺。

### 6.2 性能与帧率

**已核实的数据**：当前插件没有正式的性能基线；`SceneRenderer.cs:214-233` 的参数显示 SSAO 采样可在 4–32 之间、Bloom 可做 1–8 次模糊与 1–4 降采样，这些都会显著影响 GPU 时间。当前渲染链路包含渲染引擎、互操作和延迟释放逻辑，不能只用"引擎帧率"比较。

**量化方法（【待验证】）**：

1. 固定硬件、驱动、分辨率（1920×1080、2560×1440）、帧率上限（60/120）、5 个角色与同一组关键帧/镜头；分别记录空闲、单角色、5 角色、开启 SSAO/Bloom/AA/颜色分级的 GPU 时间。
2. 用 PresentMon/GPUView/厂商工具记录 p50、p95、p99 帧时间与 GPU 利用率；同时记录 CPU 主线程、拷贝线程和进程内存。Godot 侧用内置剖析器与 `RenderingServer` 指标交叉验证。
3. 若采用窗口嵌入或 CPU 回读，额外记录输入延迟与合成开销。仅讨论"GPU 占用高低"不够，需要看帧时间与卡顿。
4. 对 1080p 与 1440p 给出结论；当前 4.8 的后台渲染器可选 Forward+，不能把 Compatibility 的结果外推到 Forward+。

**回读带宽的理论下限**（仅用于排除明显不可行的方案）：1920×1080×4 字节×60 帧约 475 MiB/s，×120 帧约 950 MiB/s；2560×1440×4 字节×60 帧约 844 MiB/s，×120 帧约 1.69 GiB/s。实际还要加上格式转换、拷贝、颜色空间处理和同步等待，帧时间目标的实现难度会更高。该计算不是基准结果。

### 6.3 内存、存储与包体

**当前可测量项**：本次从工作区读取到构建输出的大小，仅用于量级参考，不是正式发布包：

| 项目 | 大小/数量 | 说明 |
| --- | --- | --- |
| 插件 `bin/x64/Debug/net10.0-windows` | 88 个文件，约 48.97 MB | Debug 输出，排除 PDB；包含宿主共享的 WPF 库等，不代表 Release 安装包 |
| 其中原生库 | 约 27.3 MB | SkiaSharp 约 13.27 MB、glslang 约 7.46 MB、Assimp 约 5.95 MB、Draco 约 0.28 MB、SPIRV-Reflect 约 0.16 MB、VMA 约 0.20 MB |
| 插件程序集 | 约 509 KB | `neo-bpsys-wpf.Helix3D.dll` |
| 插件自有资源 | 8 个文件，约 0.61 MB | 模型与贴图 |
| 宿主 `Resources/Scene3D` | 约 5.40 MB | 目录、场景与说明文件等 |

**Godot 侧官方基线**：导出的项目最低存储约 150 MB、内存约 2 GB（官方系统要求页面给出的最低值，不是实际值；实际会随引擎、.NET、导出模板、平台和资源变化）。**社区数据**：2dog 单文件方案首次运行需解压约 110 MB 的原生库（2dog 文档，非官方基线）。WebView2 固定版运行时安装包约 196–207 MB（Microsoft Update Catalog/官方文档；安装后占用更大），仅作替代路线参考。D3D12 导出可能附带 Agility SDK/PIX 运行库（取决于导出设置），会额外增加包体；C# 导出还需要 .NET 10 运行时或相应发布配置。**结论**：Godot 方案几乎肯定比当前插件的 48.97 MB Debug 输出大；但这不是同口径比较，必须做 Release 导出后测量。正式测量应报告：安装包/ZIP 体积、首次解压后磁盘占用、启动后工作集/私有内存、5 角色场景的显存/进程内存、前台+编辑器同时开的峰值。

### 6.4 启动与加载时间

当前插件在纹理上传路径有 45 秒超时（`SceneRenderer.cs:131`），说明最坏情况下存在长时间等待；素材管线还涉及 Assimp 转换、glb 缓存与 ImageSharp 处理。Godot 方案的启动包含：引擎/渲染设备初始化、导出包挂载、托管运行时加载、glTF 解析、纹理上传、着色器编译/管线缓存。若用独立进程或嵌入，还要加上进程启动/IPC 握手。当前没有测量值，建议分别测冷启动（重启后第一次）、热启动（进程/系统缓存已热）、首次打开某个角色、切换角色、导入 8 个格式样本的耗时，并记录分位值；不要在未测前判断 Godot 一定更快或更慢。

### 6.5 跨平台兼容性

Godot 在引擎层面支持 Windows、Linux、macOS；Windows 10 为最低支持，Windows 11 为推荐。渲染后端要求：Forward+/Mobile 需 Vulkan 1.0 或 D3D12 12_0，Compatibility 需 OpenGL 3.3/D3D11；4.6 起新 Windows 项目默认 D3D12，旧项目可继续 Vulkan，需区分项目设置与导出配置。这些是 Godot 的要求，不等于 neo-bpsys-wpf 能跨平台：WPF 宿主、WPF 插件 SDK、Spout2 桥、Win32 外部内存与窗口互操作都仍是 Windows 约束。C# 在 Web 不支持，Android/iOS 的 C# 属于实验性支持，不能作为当前插件未来可用的"免费跨平台"依据。

### 6.6 开发与迁移成本

成本主要发生在三处，且彼此耦合：

1. **宿主与嵌入**：口径 A 需要自研桥/窗口托管、输入/DPI/OBS 验证；口径 B 需要重做主窗口、插件入口、设置与数据事件桥。即使只迁移前台输出，也要重新设计窗口生命周期和 OBS/Spout 路径。
2. **渲染移植**：模型/节点/相机/灯光/PBR/蒙皮/动画/关键帧/拾取/后处理可以移植，但每个都要按 Godot API 重写并做视觉/行为回归；现有 Nex 规避代码不适用。
3. **编辑器重写**：这是最大块。`Helix3DEditorWindow` 的 XAML 与后置代码、WPF 叠加层、关键帧编辑器、Shader Graph、取色器、撤销/重做，都要在 Godot 中重建，或通过 IPC 让 WPF 继续驱动 Godot，后者又要处理实时同步。

**估算方法与暂定区间（不是报价）**：建议先做 2–4 周的 PoC（1 名熟悉 Godot 与 WPF 的工程师，明确验证嵌入、输入/叠加、性能、OBS/Spout、视觉对比）。只有在 PoC 通过后，才按模块做 WBS 估算；没有 PoC 前，任何"几周即可替换"的说法都不可靠。按经验，完整口径 B 的迁移以人月计，编辑器与宿主占比最高；口径 A 的下限取决于自研原生桥能否成功，如果只能 CPU 回读，则性能验收很可能先否决。这里的工期是【推断】，不作为承诺。

### 6.7 现有功能回归风险

- **交互回归**：叠加层位置、选中/拖拽、Gizmo 轴、快捷键、焦点、DPI 与多屏窗口；CPU 回读或覆盖窗口会放大坐标误差。
- **渲染回归**：SSAO/Bloom/ACES/AA/颜色分级/透明/阴影的视觉变化；不同 GPU 驱动与 Godot 版本的表现差异；还有当前已修复的 PBR 池、资源释放和关闭顺序问题，迁移后要重新验证新的资源生命周期。
- **编辑数据回归**：关键帧缓动、骨骼路径、Shader Graph 输出、撤销/重做、预览槽、分组/标签、ShaderMix 权重。
- **直播链路回归**：Spout2 输出、OBS 捕获、前台+编辑器同时运行、长时直播的显存/内存增长、窗口关闭/重启。
- **数据兼容**：`.bp3d`、`characters_catalog.json`、`SceneConfig`、用户设置路径与包完整性校验不能变；转换后的 glb/纹理可能改变模型或贴图哈希，需核对。
- **测试基线缺失**：本次查阅未发现 Helix3D 已有系统化的渲染/交互自动化回归测试；迁移前应先建立基线截图、性能录制与关键交互用例，否则回归风险无法量化。

## 7. 结论与建议

### 7.1 "当前插件全部功能能否在 Godot 中完整实现？"

**要分口径回答：**

- **口径 A（保留当前 WPF 插件，只替换渲染后端）：不能完整实现。** 核心缺口不是 3D 功能，而是 Godot 4.8 没有官方 WPF 控件嵌入、没有官方零拷贝共享表面、没有可用的 WPF 叠加层方案；再加上 WPF 编辑器、`ShaderEffect`、Spout2、宿主事件与多窗口耦合。官方能力范围内，这条路线不成立。用独立窗口、CPU 回读或第三方嵌入可以做出原型，但不再是"保留现有形态直接替换"。
- **口径 B（把 3D 编辑器/前台重写为 Godot 应用）：大部分功能可以实现，但不能说"全部原样实现"。** 模型/场景/相机/灯光/PBR/蒙皮/动画/拾取/后处理/纹理/资源包这些可以完整或部分实现；核心缺口是：
  1. WPF 编辑器 UI 与叠加层需要重写为 Godot 的 `Control`/`CanvasLayer`（或采用 IPC 桥），不是引擎已有能力；
  2. 关键帧编辑器、Shader Graph、Gizmo 等编辑工具需要自建；
  3. 透明 OIT、blob 阴影、SSAO/Bloom/镜头后处理的像素级一致性与当前版本不同；
  4. OBJ/STL/PLY/DAE/3DS 等格式仍需外部预处理，Draco 需额外方案；
  5. Spout2 只有第三方扩展或改走独立窗口捕获；
  6. 宿主事件、设置与本地化需要桥接或重写。

因此，**"全部功能完整实现"的答案是：仅在一个全新的 Godot 应用（连同 UI、宿主、输出链路一起重写）里，经过逐项验证后接近可行；在现有 neo-bpsys-wpf 插件的交付形态下不可行。** 如果只能在"保持当前 WPF 插件"与"彻底重写"之间选，当前插件这套功能无法无痛迁移到 Godot。

### 7.2 是否建议更换 Godot？

**不建议现在更换。** 对当前项目，继续保留 Helix Toolkit Nex 1.4.0 是成本更低、风险更小的选择。理由：

- 当前痛点中的一部分来自 Nex 特定缺陷与互操作问题，此前已做插件侧修复（见[排查报告](helix3d-deadlock-investigation.md)）；Nex 1.4.0 stable 于 2026-12-21 发布，包含 GPU skinning、glTF 骨骼动画、morph、WPF/Avalonia GPU 互操作等更新，说明上游仍在改进。应先用 1.4.0 复测，再判断是否需要换引擎。
- Godot 的优势（场景能力、开源生态、跨平台）与当前 WPF 插件的约束（Windows-only、WPF 编辑器、Spout2、OBS）不匹配；在宿主迁移前，优势无法兑现。
- 迁移不会自动解决图形稳定性问题：Godot 与显卡驱动、Vulkan/D3D12、窗口互操作也有自己的风险和调试成本；在没有基准和 PoC 前，不能用迁移替代对现有故障的定位。

### 7.3 适用条件

如果以下条件同时成立，可以重新考虑 Godot：

1. 产品方向改为独立应用或跨平台应用，愿意重写 WPF 编辑器/宿主，而不是把它继续作为 WPF 插件的渲染库；
2. 接受 Godot 窗口由自身管理，或 OBS/直播链路可以改用独立窗口捕获/其他输出，不再强依赖当前的 WPF 内嵌与 Spout 桥；
3. 时限明确的 PoC 证明嵌入/输入/DPI/叠加、5 角色性能、视觉对比和包体生命周期可接受；
4. 团队具备 Godot 或愿意投入学习，且能承担多个版本的升级回归；
5. 有明确的长期收益（例如多平台、引擎能力、招聘/生态），足以抵消编辑器与宿主重写成本。

### 7.4 推荐迁移策略（若决定做 PoC）

1. **阶段 0：范围与基线（数天）**。固定当前 Nex 版本与构建产物，录制 5 角色场景的性能、内存、启动、截图与 OBS/Spout 行为；明确验收指标。不要用当前修改中的实验状态做对比。
2. **阶段 1：嵌入与交互 PoC（2–4 周，估算）**。用最小 Godot 项目加载一个现有 glb，验证：独立进程窗口/2dog/LibGodot 中的哪条路径能在 WPF 中显示；输入、焦点、DPI、多屏、叠加层、OBS 捕获；关闭与重启。记录 CPU 回读/共享纹理的实际帧时间与延迟。若这一步失败，停止，不要进入全量迁移。
3. **阶段 2：渲染等价 PoC（2–4 周，估算）**。同一角色与 5 角色场景，覆盖 PBR、蒙皮、301 关节样本、动画、SSAO、Bloom、ACES、SMAA/FXAA、颜色分级、阴影/透明；对照截图与 GPU 时间。确定哪些允许视觉变化、哪些必须复刻。
4. **阶段 3：产品化（人月计）**。重写编辑器 UI/叠加层/关键帧/Shader Graph/Gizmo，迁移数据与资源包，桥接宿主事件，重建发布与测试。建议保留现有 Nex 路径作为回退开关，直到新路径通过完整回归。
5. **阶段 4：发布与切换**。按角色/功能灰度；保留用户数据兼容；制定回滚与故障处理。
6. **替代路线**：若只是要换掉 Nex 的 WPF 渲染后端，优先做 `Evergine.WPF` PoC（见 7.6），而不是 Godot；若只是要换个前台输出方式，评估独立窗口 + OBS 捕获/Spout2 的方案，改动范围可能小于整个编辑器重写。

### 7.5 关键未知项与验证清单

| 未知项 | 为什么关键 | 验证方法与通过条件 |
| --- | --- | --- |
| Godot 4.8 能否稳定嵌入 WPF（官方/2dog/LibGodot） | 口径 A 的前提；影响全部交互与叠加层 | 在干净 Windows 10/11 机器上做最小 PoC，覆盖启动、输入、焦点、DPI、多屏、关闭/重启；要求没有未处理崩溃、可接受帧率和输入延迟 |
| 是否有可维护的零拷贝 Godot→WPF 路径 | 决定 GPU 直通是否可能 | 核对 4.8/后续版本 API、提案与引擎源码；如没有，评估 CPU 回读帧时间（见 6.2 带宽下限）；不通过就不能宣称可保持当前渲染质量 |
| 5 角色 + SSAO/Bloom/AA/颜色分级的性能 | 迁移后不能牺牲直播帧率 | 同场景 A/B 基准，记录 p50/p95/p99 GPU/CPU 帧时间、显存、输入延迟；目标阈值需在阶段 0 定义 |
| 视觉一致性 | 用户会察觉角色/阴影/色调变化 | 固定机位/参数，逐像素差异 + SSIM/CIEDE2000 + 人工检查；形成允许变化清单 |
| 301 关节角色、每顶点权重和非标准 glTF 扩展 | 现有素材中有关节数极端样本；可能影响 87 个角色的可用性 | 用目录中极端关节模型与 8 种格式样本做加载/动画/性能测试；记录失败项与替代处理 |
| 编辑器 UI、Gizmo、关键帧、Shader Graph 的重写成本与可用性 | 这是最大工作量；决定产品体验 | 选 3–5 个高频编辑任务做可用性原型与计时；对比现有操作步数和对齐/拖动/撤销表现 |
| 多窗口、宿主事件与 Spout2/OBS | 直播工作流的核心路径 | 做前台 + 编辑器 + 预览同时运行测试；OBS 版本/捕获模式矩阵；测试 Spout 扩展或独立窗口输出 |
| 包体、内存、启动 | 用户安装/运行成本与最低配置 | Release 导出后测安装包、解压后磁盘、峰值内存、冷/热启动、切换角色耗时；与 6.3/6.4 基线比较 |
| Godot/.NET/C# 版本升级成本 | 4.8 已要求 .NET 10，嵌入层还在演进 | 在 PoC 中升级到下一补丁/次版本重新构建；记录 API 编译错误与工作量；2dog/LibGodot 的兼容策略 |
| 当前 `TransparentMode` 是否应继续保留 | 字段存在但当前渲染器未使用；迁移时容易误认为已有 OIT 能力 | 与产品确认该设置是否对用户有效；如无用户依赖，删除/隐藏比迁移一个未实现功能更合理 |

### 7.6 Godot 之外的引擎

以下候选的版本、许可与能力来自本次核对的官方页面/文档；"是否适合本插件"是【推断】，需要 PoC。

| 候选 | 与本项目的匹配点 | 主要问题 | 建议 |
| --- | --- | --- | --- |
| Evergine（2026.11.12） | 有 `Evergine.WPF` NuGet（目标 `net10.0-windows`）与官方 WPF 示例（UIWindowSystemsDemo，演示渲染表面与 WPF 控件交互）；glTF 加载器支持蒙皮/动画/morph；后处理包含 SSAO、TAA、Bloom、Tone mapping 等 | 闭源专有许可、禁止反编译，不是 MIT；免费商用与授权条款需法务确认；WPF 集成属于"渲染表面 + 控件组合"，不是原生控件，叠加/DPI/性能不明确；包体、内存、启动未核实 | 在这批替代项里匹配度最高，优先做 PoC；先核实许可、嵌入方式、性能与长期维护 |
| Stride（4.4.4，4.5 beta） | MIT、C# 14/.NET 10，Vulkan/D3D12 大修，4.4 支持 glTF/骨骼/动画（4.5 beta 才补 glTF PBR、morph、compute skinning）；有社区 `StrideEmbedding` WIP | 无官方 WPF 控件；社区资料称不借助窗口分层难以在 Stride 上叠加 WPF 控件；稳定版 glTF 蒙皮完整性未核实；嵌入/DPI/OBS 需验证 | 可作为 C# 开源替代候选，但先做 WPF 嵌入与控制叠加 PoC；不要在完成验证前承诺迁移 |
| WebView2 + Three.js/Babylon.js | WPF 有标准 WebView2 控件与 `WebView2CompositionControl`；three.js r187、Babylon.js 9.40.0 生态成熟，glTF/蒙皮/动画/后处理方案多；固定版 Runtime 约 196–207 MB（安装包） | 标准控件由 HwndHost 承载，仍有 airspace；CompositionControl 使用 GraphicsCaptureSession，可能降低帧率或影响受保护内容；自建编辑器与 3D 编辑逻辑工作量大；OBS 对 WebView2 的捕获需 WGC，存在版本/行为差异（OBS issue #13359）；WebView2 多进程内存开销 | 适合"先做编辑器/预览"的快速原型；要验证性能、OBS、离线和 Runtime 分发；不适合对输入延迟/图形一致性要求极高的实时输出 |
| Unity 6.7 LTS | 游戏引擎能力强，glTFast、蒙皮、URP/HDRP 后处理成熟 | 无官方 WPF 控件/共享纹理；Unity as a Library 支持 `-parentHWND`/SetParent 或加载 `UnityPlayer.dll`，本质仍是独立运行时/窗口托管；6.7 的 CoreCLR 仍为实验性，运行时不是 .NET 10 宿主；Personal 许可仅限游戏与娱乐类应用（官方套餐页），Pro 约 $210/月，授权合规需确认 | 不适合作为当前 WPF 插件的内嵌渲染后端；只有在接受进程外、独立窗口和重架构时才评估 |
| Unreal Engine 5.9 | 引擎/后处理/角色管线强，支持 glTF 导入 | 无官方 WPF 嵌入；C++/Blueprint 为主，C# 非第一方；包体、启动、内存重；游戏 5% 超额分成/非游戏条款需确认；与 WPF 实时插件目标相去甚远 | 直接排除本项目当前形态 |
| Veldrid / Silk.NET / SharpDX / WPF D3DImage | Veldrid 是 .NET 图形 API 抽象（MIT），Silk.NET 是绑定库；适合完全自研渲染器 | Veldrid 上游在 2023-02 后停止公开更新，ppy fork 2026.322.0 仍活跃；Silk.NET 2.23.0 是绑定不是引擎；SharpDX 2019 年归档；这些库不提供 glTF/蒙皮/动画/PBR/后处理/编辑器，全部需自建；WPF D3DImage 是 D3D9Ex 互操作链 | 仅适合长期自研渲染器路线；不是短期替代方案 |
| 保持 Helix Toolkit Nex 1.4.0 | 现有 WPF 互操作、编辑器、Spout2/OBS 链路已经打通；上一轮已修复插件侧问题；Nex 1.4.0 仍有更新 | 需要继续跟踪/规避 Nex 上游缺陷（PBR 池、无限等待、资源回收等），并做插件侧维护 | 当前推荐的默认路线；把渲染器接口抽象出来，保留未来替换可能 |

**结论：** 若目标是"换掉 Nex 的渲染后端但保留 WPF 软件形态"，Evergine 是已核实材料中最接近的候选，但需要先确认许可与 PoC；Godot 在嵌入/共享表面上的官方支持仍不够。若目标是把 3D 编辑器做成跨平台独立应用，Godot 值得评估，但要按重写项目立项。若目标是现状风险最小，继续使用并跟进 Nex 1.4.0 是更稳妥的路径。

## 8. 证据、限制与来源

### 8.1 本次核对的范围与限制

- 已读取当前插件的源码、项目文件、模型/资源目录、既有设计记录与上一轮调查报告；未修改任何源码、配置或资源，只新增本报告。
- 未运行 Helix3D 窗口、未加载角色、未做 GPU/Vulkan/D3D 实验、未测帧率/内存/启动、未导出 Godot 项目；所有版本能力来自官方文档/发布页，所有第三方能力来自其官方页面/仓库。
- 版本与页面状态截至 2026-12-23；Godot 与第三方项目更新频繁，决策前应重新核对版本、提案状态和许可条款。
- 对当前插件中 `TransparentMode` 的"未使用"结论来自静态搜索：字段在 `Models.cs:133`，UI 在 `Helix3DPage.xaml.cs:226`，`SceneRenderer.cs` 无使用点；若另有动态/反射/未包含文件使用，需再确认。这表示该字段目前不能作为"当前已实现的 OIT 能力"计入。

### 8.2 主要来源

**Godot 官方文档与发布页**

- Godot 4.8 发布说明：https://godotengine.org/releases/4.8/
- Godot 4.6 发布说明（LibGodot、渲染器相关内容）：https://godotengine.org/releases/4.6/
- C# 基础与平台支持：https://docs.godotengine.org/en/stable/tutorials/scripting/c_sharp/c_sharp_basics.html
- 系统要求：https://docs.godotengine.org/en/stable/about/system_requirements.html
- 渲染器比较：https://docs.godotengine.org/en/stable/tutorials/rendering/renderers.html
- 3D 抗锯齿（SMAA 1x、FXAA、TAA、FSR2 的支持范围）：https://docs.godotengine.org/en/stable/tutorials/3d/3d_antialiasing.html
- 运行期文件加载与保存（glTF/FBX 与支持格式）：https://docs.godotengine.org/en/stable/tutorials/io/runtime_file_loading_and_saving.html
- FAQ（Godot as a library、平台说明）：https://docs.godotengine.org/en/stable/about/faq.html
- `GodotInstance` 类：https://docs.godotengine.org/en/stable/classes/class_godotinstance.html
- 导出项目/导出模板：https://docs.godotengine.org/en/stable/tutorials/export/exporting_projects.html

**Godot 提案与引擎仓库**

- 提案 #14435（宿主窗口/平台表面 API）：https://github.com/godotengine/godot-proposals/issues/14435
- 提案 #13969（外部内存/共享纹理相关）：https://github.com/godotengine/godot-proposals/issues/13969
- 提案 #15210（共享纹理相关）：https://github.com/godotengine/godot-proposals/issues/15210
- 提案 #8576（Draco 压缩支持）：https://github.com/godotengine/godot-proposals/issues/8576
- 上游 PR #120205（Draco/相关导入能力，状态需复核）：https://github.com/godotengine/godot/pull/120205
- LibGodot 示例仓库：https://github.com/migeran/libgodot

**第三方嵌入/候选引擎**

- 2dog（第三方 Godot 嵌入，MIT，非 Godot 官方）：https://2dog.dev
- 2dog NuGet：https://www.nuget.org/packages/2dog.engine
- Evergine WPF 包：https://www.nuget.org/packages/Evergine.WPF
- Evergine WPF 示例：https://github.com/EvergineTeam/UIWindowSystemsDemo
- Evergine 2026 版本：https://evergine.com/evergine-2026-major-release/
- Stride 4.4 发布说明：https://www.stride3d.net/blog/announcing-stride-4-4/
- Stride 嵌入社区资源：https://doc.stride3d.net/en/community-resources/embedded-stride.html
- Stride 讨论 #2211：https://github.com/stride3d/stride/discussions/2211
- Unity 6.7 LTS：https://unity.com/cn/blog/unity-6.7-lts-is-now-available
- Unity as a Library（Windows）：https://docs.unity3d.com/6000.0/Documentation/Manual/UnityasaLibrary-Windows.html
- Unreal Engine 5.9：https://www.unrealengine.com/en-US/news/unreal-engine-5-9-is-now-available
- Unreal 5.9 硬件要求：https://dev.epicgames.com/documentation/en-us/unreal-engine/hardware-and-software-specifications-for-unreal-engine?application_version=5.9
- WebView2 SDK 发布说明：https://learn.microsoft.com/en-us/microsoft-edge/webview2/release-notes/sdk/1-0-4402-50
- WebView2 WPF 文档：https://learn.microsoft.com/en-us/microsoft-edge/webview2/platforms/wpf
- WebView2 固定版/常青版：https://learn.microsoft.com/en-us/microsoft-edge/webview2/concepts/evergreen-vs-fixed-version
- OBS WebView2 捕获问题：#13359 https://github.com/obsproject/obs-studio/issues/13359
- three.js r187：https://github.com/mrdoob/three.js/releases/tag/r187
- Babylon.js glTF：https://doc.babylonjs.com/features/featuresDeepDive/importers/glTF
- Babylon.js 默认后处理：https://doc.babylonjs.com/features/featuresDeepDive/postProcesses/defaultRenderingPipeline
- Veldrid fork：https://github.com/ppy/veldrid
- Silk.NET：https://www.nuget.org/packages/Silk.NET
- SharpDX：https://github.com/sharpdx/SharpDX
- WPF 图形互操作：https://learn.microsoft.com/en-us/dotnet/desktop/wpf/advanced/graphics-rendering-overview

**Helix Toolkit Nex 与当前仓库**

- Nex v1.4.0 release：https://github.com/helix-toolkit/helix-toolkit-nex/releases/tag/v1.4.0
- Nex v1.4.0 NuGet：https://www.nuget.org/packages/HelixToolkit.Nex.Wpf/1.4.0
- 本次死锁排查报告：`docs/reports/helix3d-deadlock-investigation.md`
- 插件既有设计记录：`Built-inPlugins/neo-bpsys-wpf.Helix3D/Docs/3DViewerIDV调研报告.md`
- 当前插件：`Built-inPlugins/neo-bpsys-wpf.Helix3D/`（`Plugin.cs`、`Models.cs`、`Controls/SceneRenderer.cs`、`Controls/HelixSceneView.xaml(.cs)`、`Controls/HelixRendererEffect.cs`、`Controls/ColorGrade.ps`、`Views/Helix3DEditorWindow.xaml(.cs)`、`Views/Helix3DFrontWindow.xaml(.cs)`、`Views/Helix3DPage.xaml(.cs)`、`Services/`、`manifest.yml`、`neo-bpsys-wpf.Helix3D.csproj`）
