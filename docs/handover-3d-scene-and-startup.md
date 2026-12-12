# 接手文档：3D 场景融合

> 适用项目：`neo-bpsys-wpf-dev`（`neo-bpsys-wpf` 主程序 + Core + SmartBp + 内置插件）
> 整理方式：按源码搜索与已完成变更记录汇总，未逐文件做 diff。
> 说明：仓库当前没有 Git 历史，文件行号可能随后续改动变化；本文以“文件 + 关键符号”为准，便于直接搜索定位。

***

## 1. 改动内容、

| 关注点        | 搜索关键词 / 路径                                                                   |
| ---------- | ---------------------------------------------------------------------------- |
| 3D 服务全集    | 目录 `neo-bpsys-wpf/Services/Scene3D/`                                         |
| 模型包与功能开关   | `Scene3DModelPackageService`、`PackageFormat`、`InstallRoot`                   |
| 3D 页面启用/导入 | `IsScene3DEnabled`、`IsModelPackageInstalled`、`ImportModelPackageAsync`       |
| BP 选人联动 3D | `BpCharacterSelectedMessage`、`BpCharacterSelectionPayload`                   |
| 运镜自动切换     | `Scene3DGuideCameraService`、`_userTakenOver`、`_autoSwitchingPaused`          |
| 3D 服务注册    | `App.Services.xaml.cs` 中 `AddBackendPage<Scene3DPage`、`AddSingleton<Scene3D` |
| 本地化文案      | `Locales/Common*.resx` 中 `Scene3D`                                           |

***

## 2. 3D 场景

### 2.1 Core 层（模型、播放、联动消息等等）

| 文件                                                                                | 改动内容                         |
| --------------------------------------------------------------------------------- | ---------------------------- |
| `neo-bpsys-wpf.Core/Models/Scene3D/CameraKeyframe.cs`                             | 镜头关键帧数据模型，供时间轴和预设运镜使用        |
| `neo-bpsys-wpf.Core/Models/Scene3D/CameraShot.cs`                                 | 镜头片段/机位定义                    |
| `neo-bpsys-wpf.Core/Models/Scene3D/CameraTimeline.cs`                             | 运镜时间轴容器                      |
| `neo-bpsys-wpf.Core/Models/Scene3D/Scene3DLightingSettings.cs`                    | 3D 场景灯光配置模型                  |
| `neo-bpsys-wpf.Core/Services/Scene3D/CameraPlaybackService.cs`                    | 时间轴播放服务，支撑预览与输出窗口同步          |
| `neo-bpsys-wpf.Core/Messages/BpCharacterSelectedMessage.cs`                       | BP 角色选择消息，用于把选人结果推给 3D 角色槽位  |
| `neo-bpsys-wpf.Core/Models/FrontedLayout/Designer/V3/FrontedV3DesignSelection.cs` | V3 设计选择模型，支撑 3D 场景与前台布局的阶段桥接 |
| `.../FrontedV3DesignSelectionKind.cs`                                             | 选择类型枚举                       |
| `.../FrontedV3DesignSubTarget.cs`                                                 | 子目标模型                        |
| `.../FrontedV3DesignSubTargetKind.cs`                                             | 子目标类型枚举                      |
| `neo-bpsys-wpf.Core/Services/FrontedLayout/V3/FrontedV3DesignSelectionBuilder.cs` | 适配 dev 的 V3 布局设计选择构建逻辑       |
| `neo-bpsys-wpf.Tests/Services/FrontedV3DesignerDespecializationTest.cs`           | 覆盖 V3 设计选择去特化行为的测试           |

### 2.2 Host 层 3D 服务（`neo-bpsys-wpf/Services/Scene3D/`）

共 19 个文件：18 个从 pvg 移植，1 个为本阶段新增。

| 文件                               | 类型     | 改动内容                                                                     |
| -------------------------------- | ------ | ------------------------------------------------------------------------ |
| `Scene3DModelPackageService.cs`  | **新增** | 3D 功能开关 + `.pvg3d` 模型包校验、暂存解压、安装、失败回滚；提供安装根目录与清单路径                       |
| `Scene3DContentService.cs`       | -      | 场景/角色资源加载改为从模型包安装目录读取，并以 `IsReady` 作为前置条件                                |
| `Scene3DGuideCameraService.cs`   | -      | 对局引导运镜；自动播放门控加入 `_modelPackages.IsReady`；保留接管、暂停、场景禁用等状态                 |
| `CharacterModelCatalog.cs`       | -      | 角色清单路径改为 `Scene3DModelPackageService.CharacterManifestPath`              |
| `SceneMeshLoader.cs`             | -      | 场景网格从 `Scene3DModelPackageService.SceneRoot` 加载（`cjnew/scene.wpfmesh` 等） |
| `Scene3DCameraService.cs`        | -      | 3D 视口相机控制                                                                |
| `Scene3DCharacterService.cs`     | -      | 角色实例与槽位管理                                                                |
| `Scene3DLightingService.cs`      | -      | 灯光应用与更新                                                                  |
| `Scene3DSkyService.cs`           | -      | 天空/环境渲染                                                                  |
| `Scene3DOutputWindowService.cs`  | -      | 3D 输出窗口的创建、显示与生命周期管理                                                     |
| `GltfParser.cs`                  | -      | GLTF/GLB 解析                                                              |
| `GltfSkinnedModel.cs`            | -      | 骨骼蒙皮模型数据                                                                 |
| `SkinnedCharacterRuntime.cs`     | -      | 蒙皮角色运行时与动画驱动                                                             |
| `ObjParser.cs`                   | -      | OBJ 解析                                                                   |
| `ObjSceneLoader.cs`              | -      | OBJ 场景加载                                                                 |
| `MeshDecimator.cs`               | -      | 网格简化，控制大模型开销                                                             |
| `SceneStageBuilder.cs`           | -      | 场景舞台几何构建                                                                 |
| `SceneCharacterVisualBuilder.cs` | -      | 角色可视化对象构建                                                                |
| `CharacterEntranceAnimator.cs`   | -      | 角色入场动画                                                                   |

辅助改动：

| 文件                                          | 改动内容                 |
| ------------------------------------------- | -------------------- |
| `neo-bpsys-wpf/Helpers/Direct3D11Helper.cs` | 适配 dev 的渲染初始化与设备创建流程 |

### 2.3 页面、窗口与导航

| 文件                                                        | 类型   | 改动内容                                                                                                                                                         |
| --------------------------------------------------------- | ---- | ------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| `neo-bpsys-wpf/Views/Pages/Scene3DPage.xaml`              | -    | 3D 页面完整 UI：启用开关、模型包状态、导入按钮、镜头参数、时间轴、角色阵容、灯光/天空等                                                                                                              |
| `neo-bpsys-wpf/Views/Pages/Scene3DPage.xaml.cs`           | -    | 视口宿主尺寸同步、模型包文件选择与导入、相机/角色交互                                                                                                                                  |
| `neo-bpsys-wpf/ViewModels/Pages/Scene3DPageViewModel.cs`  | -    | 新增 `IsScene3DEnabled`、`IsModelPackageInstalled`、`IsImportingModelPackage`、`ModelPackageInstallPath`、`ImportModelPackageAsync` 及状态提示文案                        |
| `neo-bpsys-wpf/Views/Windows/Scene3DOutputWindow.xaml`    | -    | 3D 输出窗口 UI                                                                                                                                                   |
| `neo-bpsys-wpf/Views/Windows/Scene3DOutputWindow.xaml.cs` | -    | 改为直接继承 WPF `Window`，规避与 dev 新版 `FrontedWindowBase` 的不兼容                                                                                                      |
| `neo-bpsys-wpf/ViewModels/Pages/PickPageViewModel.cs`     | 合并修改 | 角色选择时发送 `BpCharacterSelectedMessage`，驱动 3D 角色槽位自动加载                                                                                                          |
| `neo-bpsys-wpf/App.Services.xaml.cs`                      | 修改   | 引入 `Scene3D` 命名空间；以单例注册 8 个 3D 服务（`CameraPlaybackService` 由 `Scene3DCameraService` 内部创建，不走 DI）；通过 `AddBackendPage<Scene3DPage, Scene3DPageViewModel>()` 接入页面 |
| `neo-bpsys-wpf/Locales/Common.resx`                       | 修改   | 新增 21 条 `Scene3D*` 中文文案                                                                                                                                      |
| `neo-bpsys-wpf/Locales/Common.en-us.resx`                 | 修改   | 同步英文文案                                                                                                                                                       |
| `neo-bpsys-wpf/Locales/Common.ja-jp.resx`                 | 修改   | 同步日文文案                                                                                                                                                       |

### 2.4 模型包分离方案（重点）

代码位置：`neo-bpsys-wpf/Services/Scene3D/Scene3DModelPackageService.cs`

- 包格式：`neo-bpsys-wpf.scene3d-models`
- 格式版本：`1`
- 包根清单：`scene3d-package.json`
- 安装目录：`%LOCALAPPDATA%\neo-bpsys-wpf\Components\Scene3DModels`
- 场景资源：`Resources/Scene/`
- 角色资源：`Resources/Models/`
- 功能开关持久化：`%APPDATA%\neo-bpsys-wpf\Scene3D\feature.json`
- 就绪判断：`IsReady = IsEnabled && IsInstalled`（默认场景网格 + 角色清单同时存在）
- 导入策略：先解压到 `*.installing-*` 暂存目录，校验通过后备份旧目录再替换；失败回滚，不破坏已有可用安装
- 解压上限：8 GiB（防压缩炸弹）

用户流程：

1. 首次进入「3D 场景」页，显示未启用/未安装提示。
2. 打开功能开关并选择 `.pvg3d` 安装包。
3. 校验、安装完成后，页面解锁 3D 操作；未启用时仍可保留安装结果。

> 注意：本次 GitHub 清理时删除了 `build/` 目录，原 `build/Scene3DModels-1.0.0.pvg3d` 已不在工作区。接手后需要重新生成模型包，或从 GitHub Releases 下载。

此前验证记录（供回归对照）：

- 包体约 330.59 MiB，518 个文件，87 个角色
- SHA-256：`6A8AC3C07BD80208895C6A8B4E714830EC741B8E04F51E9F4C9D3564034E0AE7`
- 已验证：首次启用、导入、默认场景、角色 GLTF、输出窗口、自动运镜、发布版重启加载

### 2.5 运镜与对局引导行为（实现要点）

搜索入口：`neo-bpsys-wpf/Services/Scene3D/Scene3DGuideCameraService.cs`

- 默认过渡曲线 `SineInOut`，默认时长 `10000ms`；旧默认 `2500/4000` 在读取配置时迁移为 `10000`。
- BP 选出求生 1–4 / 监管者时，自动播放对应关键帧运镜。
- 手动镜头、WASDQE、鼠标操作视为用户接管（`_userTakenOver`），5 秒无操作后从预设起点恢复。
- 切换场景后自动运镜禁用并常驻提示；调整关键帧并应用后恢复。
- 预设运镜编辑器支持直接 WASDQE + 鼠标编辑，效果与关键帧编辑一致。
- “选择区域及以后”可停止自动切换（`_autoSwitchingPaused`）。
- 自定义镜头支持 `GameAction` 触发。
- 切换镜头使用淡入淡出过渡。

***

## 3. 关键设计决策

1. **3D 输出窗口直接继承 `Window`**：dev 新版 `FrontedWindowBase` 与 pvg 输出窗口假设不兼容，直接继承更稳妥，避免引入宿主窗口生命周期耦合。
2. **模型包与主程序分离**：主程序不再携带约 330 MiB 模型；通过功能开关 + 导入流程按需安装，便于发布与更新。
3. **3D 宿主服务单例注册**：状态（相机、角色、灯光、模型包）需要跨页面/输出窗口共享；`CameraPlaybackService` 由 `Scene3DCameraService` 内部持有。

***

## 4. 验证状态

已验证：

- Debug、Release 构建均为 **0 编译错误**。
- 3D 模型包：此前已实测导入、默认场景、角色模型、输出窗口、自动运镜及重启加载。

尚未完成/需回归：


***

## 5. 接手后的优先事项

1. **恢复模型包**：`build/` 已清理，需重新生成 `Scene3DModels-*.pvg3d`，或从 Releases 获取；不要提交进仓库。
2. **WebRenderer 依赖**：`node_modules` 已清理，若需构建 Web 渲染器，先在 `Built-inPlugins/neo-bpsys-wpf.WebRenderer/Web` 执行 `pnpm install`。
3. **构建命令**（在 `neo-bpsys-wpf-dev` 根目录）：

```powershell
dotnet build ".\neo-bpsys-wpf\neo-bpsys-wpf.csproj" -c Debug --nologo -v:minimal
dotnet build ".\neo-bpsys-wpf\neo-bpsys-wpf.csproj" -c Release --nologo -v:minimal
```

如需发布（跳过 Web 构建）：

```powershell
dotnet publish ".\neo-bpsys-wpf\neo-bpsys-wpf.csproj" -c Release -o ".\build\publish" `
  -p:WebRendererSkipWebBuild=true -p:RequireWebRenderer=false --nologo -v:minimal
```

4. **提交前检查**：确认 `git status` 中没有 `.pvg3d`、`bin/`、`obj/`、`node_modules/`、`.trae/`、用户配置文件。

***

## 6. 相关但未改动的文件（避免误判）

- `neo-bpsys-wpf/Services/ApplicationHostService.cs`：本阶段未改；仍负责普通模式显示主窗口 / 经典模式显示后台窗口。
- `neo-bpsys-wpf/App.xaml`：未改；`ShutdownMode` 仍为 `OnExplicitShutdown`。
- 3D 相关 Core 模型与服务中，标记为“移植”的文件与 pvg 当前实现一致；dev 侧差异主要集中在模型包路径、输出窗口基类和页面宿主适配。

***

*本文档由变更记录与源码搜索结果整理，若后续继续开发，建议同步更新第 1 节关键词和第 4 节验证状态。*
