# Helix3D 插件性能审查与优化报告

- 日期：2027-01-01（UTC 数据窗口 10:56–12:08）
- 对象：`neo-bpsys-wpf` 内置插件 Helix3D（manifest `top.plfjy.bpsys.Helix3D`，版本 1.0.0.0，apiVersion 3.0.0.0）
- 基线提交：`4ba4f75fb4660e8d05b9eb7cad76eb71808412b8`（分支 `helix-3d`）
- 验收条件：本机、插件最高画质档（界面标签「超高」= `QualityLevel.Ultra`）、2560×1440 输出
- 证据目录：[`docs/reports/evidence/helix3d-perf-2027-01-01/`](evidence/helix3d-perf-2027-01-01/)（下文的 `evidence/…` 均指该目录）

> **验收结论：未达标。** 优化后同条件 60s 复测平均 38.28 FPS、1% low 19.29 FPS、GPU 平均占用 93.40%。三项硬指标（平均 FPS ≥ 60、1% low ≥ 50、GPU 平均 < 50%）均未达成。本次交付 3 项不改变画质/分辨率/关键特性的代码优化（帧调度、非交互视图定时器门控、MaxFps 设置实时同步）；其在当前场景中未带来可测的性能提升，原因与证据见第 4、6、7 节。报告如实记录未完成目标及后续方向。

---

## 1. 执行摘要

### 1.1 结论表（Ultra/2560×1440，60s 测量窗口，同 harness/配置/采样）

| 指标 | 目标 | 基线（优化前） | 优化后 | 优化后重复 | 基线→优化后 | 判定 |
| --- | --- | --- | --- | --- | --- | --- |
| 平均 FPS | ≥ 60 | 38.69 | 38.28 | 34.74 | −1.07% | 未达标（差 21.7） |
| 1% low FPS | ≥ 50 | 20.33 | 19.29 | 18.70 | −5.14% | 未达标（差 30.7） |
| 帧时间均值 ms | — | 25.85 | 26.12 | 28.78 | +1.08% | — |
| 帧时间 P95 ms | 无明显持续抖动 | 29.44 | 31.52 | 33.04 | +7.08% | 未达标 |
| 帧时间 P99 ms | 无明显持续抖动 | 45.65 | 48.32 | 49.96 | +5.85% | 未达标 |
| GPU 利用率均值 % | < 50 | 94.22 | 93.40 | 93.33 | −0.87% | 未达标（差 43.4pp） |
| GPU 利用率峰值 % | 报告 | 98 | 99 | 98 | +1.02% | — |
| 显存均值 MiB | 报告 | 2417.1 | 2462.8 | 2439.8 | +1.89% | — |
| 显存峰值 MiB | 报告 | 2453 | 2510 | 2471 | +2.32% | — |
| 显存稳定值（末 30s）MiB | 报告 | 2411.0 | 2460.5 | 2432.3 | +2.05% | — |
| Draw Call | 报告 | 276 | 276 | 276 | 0% | — |
| 三角形数（场景加载） | 报告 | 148,334 | 148,334 | 148,334 | 0% | — |
| GPU 时钟均值 MHz | 报告 | 890.3 | 903.3 | 806.3 | +1.46% | — |
| GPU 功耗均值 W | 报告 | 48.23 | 48.14 | 45.65 | −0.19% | — |
| GPU 温度均值 °C | 报告 | 63.57 | 61.48 | 60.24 | −3.29% | — |

- 测量窗口：基线 `10:56:55.277–10:57:55.291Z`（2321 帧）；优化后 `12:03:06.045–12:04:06.055Z`（2296 帧）；优化后重复 `12:07:18.414–12:08:18.438Z`（2084 帧）。预热统一 10s。
- 所有数据来自同一 harness（相同基准场景、相机、设置）、同一采集脚本（`sample.ps1` 实际约 259ms 一次 nvidia-smi，232 个窗口样本；`thread_sampler.ps1` 500ms 一次）和同一统计脚本 [`scripts/analyze.py`](evidence/helix3d-perf-2027-01-01/scripts/analyze.py)。
- 重复运行的离散度（34.74–38.28 FPS）与 GPU 时钟（806–903 MHz）高度一致：FPS/SM MHz 比值 43.46 / 42.38 / 43.09，差异 ≤ 2.5%。**3 项改动没有改变 GPU 侧渲染成本**；相对基线的数值波动由 GPU 时钟/运行间方差主导，不是优化带来的提升或回归。

### 1.2 本次交付

1. **帧率上限接入与帧调度**（`HelixSceneView.xaml.cs`，+115/−2 行）：把已有但从未生效的 `MaxFps` 设置真正接入渲染循环——反射接管 `HelixToolkit.Nex.Wpf` 1.5.0 的私有 `OnCompositionRendering`，按 `MaxFps` 以 Stopwatch 节流并转发给原处理器；失败时自动回退旧行为。
2. **非交互视图定时器门控**（`HelixSceneView.xaml.cs`）：33ms 的 `_axesTimer` 只在 `IsInteractive=true` 时启动，前台输出/基准窗口（`IsInteractive=false`）不再以 30Hz 唤醒 UI 线程做早退工作。
3. **MaxFps 设置实时同步**（`Helix3DFrontWindow.xaml.cs`、`Helix3DEditorWindow.xaml.cs`）：窗口构造时读取 MaxFps 并订阅 `SettingsService.Saved`，设置修改立即生效，关闭时退订。
4. **可复现基准与证据**：benchmark harness、固定配置、固定包快照、采样与分析脚本、三次 60s 运行（基线/优化后/重复）及诊断试验的全部原始数据，均在 [`evidence/helix3d-perf-2027-01-01/`](evidence/helix3d-perf-2027-01-01/)。
5. **未改动**：`SceneRenderer.cs`、画质预设、分辨率/超采样、阴影/SSAO/Bloom/AA 参数、线程池、资源/显存管理逻辑均未修改；未改动任何渲染质量设置。插件 `dotnet build -c Release` 通过（0 errors）。

### 1.3 未达标一句话原因

Ultra/1440p 基准在整段测量内 **GPU-bound**（GPU 利用率 93–94%，每帧 GPU 忙碌约 24.4 ms），而本机在该负载下 GPU 只运行在 780–975 MHz / 45–48 W（功耗上限 175 W、温度 61–64 °C；同机 FurMark 参照达到 1846–2160 MHz / 95% 利用率，见第 4.1 节）。在不降低画质、分辨率、超采样的前提下，本次的 CPU/调度类优化无法把 24 ms/帧的 GPU 成本压到 60 FPS 所需的 16.67 ms（更达不到 GPU<50% 所需的约 8.33 ms/帧）。详见第 4、7 节。

---

## 2. 测试环境

| 项目 | 值 |
| --- | --- |
| 机型 | ASUS ROG Strix G634JZ 笔记本 |
| CPU | Intel Core i9-13980HX，24 核（8P+16E）/32 线程，基础 2.2 GHz |
| GPU | NVIDIA GeForce RTX 4080 Laptop GPU，12282 MiB（12 GB）显存（另有 Intel UHD 核显及 MuMu/Oray/Parsec/GameViewer 虚拟显示适配器） |
| 驱动 | NVIDIA 621.47；Windows 驱动 32.0.16.2147（2026-11-28） |
| GPU 功耗/时钟 | 默认 150 W，上限 175 W；最大 SM 3105 MHz / 显存 9001 MHz；运行期显存时钟恒定 9101 MHz |
| 内存 | 32 GB（SK Hynix DDR5-4800） |
| 操作系统 | Windows 11 专业版，10.0.26300 |
| 显示 | 2560×1600 @ 240 Hz，DPI 缩放 150% |
| .NET | SDK 11.0.101；插件目标 `net10.0-windows`，WPF，x64 |
| 引擎版本 | 宿主 `neo-bpsys-wpf`，`Directory.Build.props` 版本 3.46.2.1000；Git `4ba4f75f`（branch `helix-3d`，干净工作区 + 本次改动） |
| Helix3D 插件 | 版本 1.0.0.0，apiVersion 3.0.0.0，id `top.plfjy.bpsys.Helix3D` |
| 渲染库 | HelixToolkit.Nex.Wpf / Nex.glTF / Nex.Textures.SkiaSharp / Nex.Textures.Tiff 1.5.0；AssimpNetter 6.0.6；PixiEditor.ColorPicker 3.4.2.3 |
| 资产库 | `C:\Users\wszwb\AppData\Local\neo-bpsys-wpf\Helix3D\Library`（含 107 个模型条目） |
| 基准包 | 默认 3D 包 `aca2a442f36b41f7a721c4696114c098`（快照见 `evidence/package-aca2a442f36b41f7a721c4696114c098.bp3d.json`） |
| 环境快照 | 完整文本见 [`evidence/environment.txt`](evidence/helix3d-perf-2027-01-01/environment.txt) |

### 2.1 画质档位映射与关键渲染设置

插件 `QualityLevel` 枚举为 Low/Medium/High/Ultra（`Models.cs:84`），设置页中文标签为「低 / 中 / 高 / **超高**」（`Helix3DPage.xaml.cs:75,215`）。用户要求的「极高画质」在本插件中对应最高档 **Ultra（界面名「超高」）**。本次验收使用 `settings.json` 中 `Graphics.Quality = Ultra`（冻结配置 `evidence/config/settings.json`），插件据此展开的参数（`Models.cs:146` 与 `SceneRenderer.ApplyNativeShadowSettings`）为：

| 参数 | 值 |
| --- | --- |
| 输出分辨率 | 2560×1440（`Resolution = P1440`） |
| 内部渲染缩放 | RenderScale 1.25 → 渲染目标 **3200×1800** |
| 抗锯齿 | SMAA |
| 阴影 | Ultra：4 级联、4096、32 过滤采样、softness 0.09、maxDistance 40、depthBias 1.25、slope 2、normalBias 1.5、strength 0.9、fade 0.15 |
| SSAO | 开启，Ultra：32 采样、全分辨率（`SsaHalfResolution=false`） |
| Bloom | 开启：强度 0.18、阈值 1、5 个模糊 pass、downsample 2 |
| 曝光 | 0.95；TransparentMode 0（Opaque） |
| 背景色 | (0.035, 0.045, 0.065, 1) |
| 阴影开关 | ShadowEnabled = true |
| 帧率设置 | `MaxFps = 60`（基线代码中该设置存在但未接入渲染循环） |

渲染后端：Nex Engine（Vulkan）通过 D3D11 共享纹理与 WPF `D3DImage` 互操作；`requiresCopy=false`（运行期由 harness 读取 `Viewport.RequiresCopy` 证实，三条运行均一致），即 Vulkan→D3D11 直接导入路径，无 KeyedMutex 拷贝回退路径。

---

## 3. 基准场景与测量方法

### 3.1 基准场景（固定、冻结）

- 包：默认 3D 包 `aca2a442f36b41f7a721c4696114c098`（「默认3D包」），组件数据完整快照为 `evidence/package-aca2a442f36b41f7a721c4696114c098.bp3d.json`。
- 场景内容与实体（运行时由插件正常加载逻辑创建）：

| 实例 | 资产/来源 | 几何 | 说明 |
| --- | --- | --- | --- |
| builtin-stage | `Resources/Scene3D/DefaultStage/scene.glb`（5.65 MB） | 79,569 tris / 121,490 verts / 29 mesh 节点 / 19 材质 / 27 图像（内嵌） | 舞台 |
| 明晦炉 | asset `70e47f51…`（glTF + bin 10.22 MB，另有 helix10 预处理变体） | 11,440 tris / 14,926 verts / 2 mesh / 2 材质 / 8 图像 | 道具，位于 (−0.987, −0.712, −2.766) |
| 逃脱大师（sur:0） | `23cb7c83…`（model.helix10.glb 10.99 MB） | 17,067 tris / 51,201 verts / 5 mesh / 4 材质 / 4 图像 | 求生者位置 0（x=4.15） |
| 野人（sur:1） | `fa415e8e…`（glTF 0.15 MB + bin 1.39 MB + 4 jpg 0.44 MB） | 9,996 tris / 7,191 verts / 4 mesh / 4 材质 / 4 图像 | 求生者位置 1（x=3.10） |
| 佣兵（sur:2） | `768a30b8…`（model.helix10.gltf 0.72 MB） | 5,269 tris / 3,976 verts / 4 mesh / 3 材质 / 3 图像 | 求生者位置 2（x=2.05） |
| 邮差（sur:3） | `d4145cd9…`（glTF 0.07 MB + bin 1.23 MB + 4 png 3.1 MB） | 11,575 tris / 8,176 verts / 4 mesh / 4 材质 / 4 图像 | 求生者位置 3（x=1.00） |
| 宿伞之魂（hunter） | `886562d7…`（glTF 0.12 MB + bin 1.63 MB + 6 png 5.15 MB） | 13,418 tris / 9,710 verts / 10 mesh / 10 材质 / 6 图像 | 监管者位置（x=−0.55） |
| **合计** | 7 个模型实例 | **148,334 tris** / 56 张图像 | 运行时 Draw Call 恒定 **276** |

- 实体与前台窗口一致：4 个求生者 + 1 个监管者按 `BpStart` 状态以 `SetRuntimeCharacterAsync` 应用到 `bp:sur:0..3`、`bp:hunter` 槽位；每帧 Draw Call 276、场景三角形 148,334（Nex 的 `RenderStatistics` 只给 DrawCall，不提供三角形数；三角形数为对源资产 mesh primitive 的离线统计，脚本与明细见 `evidence/environment.txt` 生成过程）。
- 光照：包内定义 3 盏灯——Directional「主光」（enabled、castShadow、intensity 1.8）、Point「环境补光」（disabled）、Spot「新光源」（disabled）。渲染器同步 1 盏投影方向光，其余关闭。包内 `Lights.Count` 为 3，运行日志 `lights=1` 指启用的投影光。
- 动画：`SetAction(null)`；未触发出场/锁定动画（包内有两个未绑定动画片段）。相机使用固定 `Orbit` 镜头：`Speed=0.25`、`Amplitude=28`、`Trigger=Idle`。
- 相机路径：自写 `benchmark-orbit` 镜头，Position (1.9, 2.05, −10.2)、Target (1.9, 1.25, 0)、Fov 38°；`SceneRenderer.cs:2283-2292` 的 Orbit 运动：`a = elapsed × Speed × 2π`，水平方向绕目标以 `Amp×π/180×sin(a)` 旋转 (X,Z) 分量，另有 X 方向 `sin(elapsed × Speed × 2π) × Amplitude × 0.08` 漂移；周期 4 s，绕固定目标连续摆动。
- 质量设置：`Graphics.Quality = Ultra`，参数同 2.1 节；`SetAction(null)` 后通过 `Renderer.SetShot` 应用上述镜头。

### 3.2 窗口与呈现设置

- 基准窗口 2560×1440 物理像素（WindowStyle None、无边框、左上角 (0,0)、ShowInTaskbar=false、不置顶；DPI 150% 下 DIP 尺寸 1706.667×960）。
- 窗口结构复刻前台输出窗口：`Viewbox Stretch=Fill` 包住 `ResolutionRoot`（宽高 = 2560×RenderScale × 1440×RenderScale = 3200×1800 DIP），其中为 `HelixSceneView`（`IsInteractive=false`、`ShowStatusOverlay=false`）。渲染目标 3200×1800（`renderTargetPx` 见 results.json），以 2560×1440 呈现。
- `Scene.MaxFps = settings.MaxFps`（60），或由环境变量 `HELIX3D_MAX_FPS` 覆盖（仅用于功能验证，如 30fps 验证）。
- 基准加载使用与前台窗口相同的 API 路径：`HelixSceneView.LoadSceneAsync`、`ApplyBackground`、`Renderer.Trigger(BpStart)`、`SetRuntimeCharacterAsync` 应用预览角色，再设置基准镜头。

### 3.3 时长、预热与采样

- **预热 10 s**，随后**测量 60 s**（`HELIX3D_WARMUP_SEC=10`、`HELIX3D_MEASURE_SEC=60`）；基线、优化后、重复三次均如此。预热帧数分别为 372 / 448 / 370。
- 运行前等待窗口与视口会话就绪；测量全程窗口处于前台可见。采样脚本（nvidia-smi 单次约 0.24–0.26s 开销，实际约 259ms/样本）与渲染无耦合；采样是否干扰已用无采样运行排除（诊断阶段 nosample 与带采样差异在噪声内）。
- 三次正式运行使用相同 exe 构建（优化后）与优化前提交构建；基线运行与后续运行共用同一基准 harness 与配置；基线 harness 的 `frames.csv` 只有 `index,t_ms,dt_ms,draw_calls` 四列，优化后追加了 `prev_comp_end_ms,submit_ms,gc0,gc1,gc2` 诊断列（采集逻辑不影响帧时间戳定义）。

### 3.4 性能分析工具与统计口径

| 指标 | 采集工具/来源 | 口径定义 |
| --- | --- | --- |
| 帧时间、FPS、分位数 | `Helix3DBench`（harness）订阅 `HelixViewport.BeforeRender`，Stopwatch 时间戳 | 每帧 `dt = t_i − t_{i−1}`（首帧只建基准）；平均 FPS = (N−1)×1000/(t_last − t_first)；P50/P95/P99 用排序后 nearest-rank `ceil(p×N)−1`；**1% low FPS** = 取最差 `Round(N×1%, ToEven)` 帧（本次 23 帧 / 重复 21 帧）的平均帧时间，再取倒数；每秒分桶 FPS 另存 `perSecond` |
| GPU 利用率/显存/功耗/温度/时钟 | NVIDIA `nvidia-smi` 每轮 `--query-gpu=utilization.gpu,memory.used,memory.total,power.draw,temperature.gpu,clocks.sm,clocks.mem`，由 PowerShell 循环约 200ms 一次（实测约 259ms） | 设备级指标（整卡，包含系统其他进程；测量窗口内取均值/中位/最小/最大/P95/末 30 样本均值）；峰值 = 窗口样本最大值（非瞬时采样峰值，分辨率为 ~259ms） |
| 显存“稳定值” | 同上 | 测量窗口**最后 30 个样本**的均值（约最后 7.8 s）；“峰值”为窗口样本最大值 |
| Draw Call | Nex `RenderContext.Statistics.DrawCalls`（harness 每帧记录） | 窗口均值/min/max；`renderStatistics` 无三角形计数，三角形数用几何离线统计 |
| 三角形数量 | 对 glTF/GLB 源资产的 mesh primitive 统计（见 3.1 表） | 场景加载时的静态几何总量；不随 LOD/剔除变化（本场景无 LOD） |
| CPU/线程占用 | `thread_sampler.ps1`（500ms；进程 CPU ms/s、线程数、每线程 Top1/Top2 CPU ms/0.5s、工作集）与基线 `proc.csv`（约 220ms 的进程线程数/工作集/私有字节） | 进程 CPU ms/s = 两次采样间进程 CPU 时间增量 / 墙钟时间；线程采样为 0.5s 窗口的 CPU 时间（ms/0.5s，除以 5 即约 % of one core）；“work_points” 为采样遍历到的正在工作线程计数 |
| CPU–GPU 同步 | 源码/反编译证据 + harness 帧内分解 | `submit_ms` = `BeforeRender` → 本次 `CompositionTarget.Rendering` 回调结束（含 `RenderContext.Update`、`Engine.BeginFrame`（MaxFrameInFlight=1 时等待上一帧提交）、`RenderOffscreen`、`Submit`）；`prev_comp_end_ms` = 上一回调结束 → 本帧 `BeforeRender`（包含 WPF `OnRender` 中的 `WaitForIdle` + `D3DImage.DrawImage` 与 GPU 帧执行/呈现） |
| 反编译/源码分析 | ilspycmd 反编译 HelixToolkit.Nex.Wpf 1.5.0（`HelixViewport.OnCompositionRendering/Render/OnRender/TryWaitForIdle/HandleEngineFault`）与 Nex Engine API | 用于定位渲染循环与同步点 |
| 硬件参照 | FurMark（小型 1440p 测试） | 用于确认 GPU 可达到的功耗/时钟上限与负载响应 |
| 诊断变体 | `diag.py` + 独立 `config-diag/*` 配置（25 s 测量） | 仅用于成本敏感性分析，**不属于验收运行**，见 4.3 |
| 统计复核 | `evidence/scripts/analyze.py` | 读取原始 results/frames/gpu/threads CSV，生成 `evidence/metrics.json` |

---

## 4. 瓶颈分析

### 4.1 总体：全程 GPU-bound；GPU 时钟低且被外部条件限制在 ~0.8–1.1 GHz

- 三次 60s 运行 GPU 利用率均值 **93.3–94.2%**（P95 97–98%，峰值 98–99%），GPU 功耗仅 45.7–48.2 W，温度 60.2–63.6 °C，SM 时钟 806–903 MHz（范围 780–1125 MHz；优化后运行有 2 个 ~2.1 GHz 的瞬时样本，随后回落）。功耗远未触及 175 W 上限，温度远低于降频线。
- 同机 FurMark 参照（`evidence/diagnostics/furmark.txt`：Vulkan、1920×1080、12 s）：平均 204 FPS，GPU 最大利用率 95%，核心时钟 1846–2160 MHz，最高温度 86 °C；`furmark_small.txt`（50 s 小窗口）又记录到 780–1020 MHz / 63 °C / 83%，说明本机的时钟状态在不同负载与时段之间会变化。可以确认的是：RTX 4080 Laptop 在本机具备 ~1.85–2.16 GHz 运行能力，Helix3D 基准运行时的 ~0.8–1.1 GHz 不是硬件最高能力限制。Helix3D 基准帧循环下 GPU 利用率 93% 但功耗/时钟始终在低档——期间无 CUDA/计算负载（GPU 引擎活动为渲染），说明该负载形态触发的是当前驱动/平台的功耗-时钟状态策略，而不是热墙或功耗墙。**该低时钟行为本身是当前 FPS 偏低的首要限制因素**（FPS 与 SM 时钟同向：38.69@890 / 38.28@903 / 34.74@806 FPS/MHz 43.5/42.4/43.1）。
- 本报告没有、也无法通过插件代码修改 GPU 时钟策略；系统电源计划为 Turbo、接通电源（电池 84%）、NVIDIA 当前电源模式 P0/P5 均在运行期确认过（P5 空闲/低负载）。早期在 22:17 左右曾出现 2.2–2.4 GHz / 126–160 W / 81–94 FPS 的短窗口，随后同一程序回落至 ~0.8–1.1 GHz / 45–50 W / 37–41 FPS（证据见 `evidence/diag-variants.json` 的 ultra2 与 ultra/ultra3/ultra4 记录），说明同一场景存在“高/低时钟”两种状态；其切换原因未在本次审查中定位到具体子系统（驱动策略、WPF 同步节奏、呈现模式均为候选）。

### 4.2 每帧时间构成与 CPU–GPU 同步（反编译 + 帧内分解）

反编译 HelixToolkit.Nex.Wpf 1.5.0 的 `HelixViewport`：

```
CompositionTarget.Rendering → OnCompositionRendering
    → Render(): BeforeRender 事件 → RenderContext.Update
      → Engine.BeginFrame()   // MaxFrameInFlight=1，等待上一帧提交完成
      → Engine.RenderOffscreen() → Engine.Submit()
      → InvalidateVisual()
WPF 绘制阶段 → OnRender()
    → TryWaitForIdle()        // Engine.WaitForIdle()：等待所有 submit handle
    → D3DImage.Lock / AddDirtyRect / Unlock / DrawImage
```

即**每帧存在两处 CPU–GPU 同步**：`BeginFrame` 等待上一帧提交 + `OnRender` 的 `WaitForIdle` 整帧同步，且 `SceneRenderer` 设置 `MaxFrameInFlight=1`（`SceneRenderer.cs` 构建 `GraphicsSettings` 处，注释说明因 NexShaderGraphPass 管线延迟释放与序列化提交需要）。当 `session.RequiresCopy` 为真时还有 KeyedMutex+spin 等待（本机 `requiresCopy=false`，不适用）。

实测（优化后运行）：`submit_ms` 均值 **0.65 ms**（中位 0.61，P95 0.89，max 3.74），`prev_comp_end_ms` 均值 **25.43 ms**（中位 25.68，P95 30.70，max 57.90）——引擎侧的 Update/BeginFrame/RenderOffscreen/Submit 总耗时不足 1 ms，而帧与帧之间的间隔（WPF `OnRender` 的 `WaitForIdle`/呈现 + GPU 执行）占 ~25.4 ms。结合 GPU 利用率 93.4%，帧时间基本等于 GPU 帧执行时间被同步路径串行化。这意味着：

- 线程侧不是瓶颈：进程 CPU 约 **140–142 ms/s**（约 0.14 核），Top 线程在 0.5 s 采样窗口内中位 31.3 ms（≈6% 单核），线程数稳定 66–83；UI 线程绝大多数时间处于等待 GPU（反编译结论）。
- 帧提交/命令生成不是瓶颈：Draw Call 恒定 276、`submit_ms` <1 ms，暂不需要批处理/合批改造来救当前 FPS；这些方向只可能在 GPU 时钟/帧成本问题解决后成为下一层瓶颈。

### 4.3 画质成本敏感性（诊断变体，非验收）

同一 harness/包/视图设置下 25s 诊断（低时钟组，除 ultra2 外；详细 `evidence/diag-variants.json`、runs/diag-*）：

| 变体 | 平均 FPS | 相对 ultra（40.13） | 结论 |
| --- | --- | --- | --- |
| ultra（基准档，完整） | 40.13 | — | — |
| no-shadow（关闭阴影） | 74.13 | +84.7% | 阴影是最大成本项 |
| no-ssao | 51.28 | +27.8% | 全分辨率 32 采样 SSAO 次之 |
| scale1（RenderScale 1.25→1.0，仅诊断） | 49.38 | +23.0% | 1.25× 超采样成本显著 |
| shadowHigh（Ultra→High 阴影，仅诊断） | 44.52 | +10.9% | 4×4096/32 采样 vs 2048/16 |
| ssaoHalf（半分辨率 SSAO） | 45.89 | +14.4% | 全分辨率 SSAO 较贵 |
| ssao16（16 采样） | 43.51 | +8.4% | 采样数有影响 |
| no-bloom | 39.90 | −0.6% | 在噪声内 |
| no-aa | 40.12 | ≈0% | 在噪声内 |
| shadowHigh + ssao16 + half | 59.80 | +49.0% | 组合仍为诊断，不采用 |
| scale0.5 / scale0.25 | 138.54 / 239.08 | — | 仅用于确认分辨率敏感度 |
| baseonly-scale1（仅舞台，无明晦炉/角色） | 150.49 | — | 场景实体数量敏感度参考 |

所有会改善 FPS 的变体都改变了 Ultra 的既定画质/分辨率/效果，因此**不能作为验收优化**（见 5.4）。这也定量说明：在 Ultra 档内做纯 CPU/调度优化，上限受 GPU 帧成本压制。

### 4.4 帧时间抖动与周期尖峰

| 统计（60s） | 基线 | 优化后 | 重复 |
| --- | --- | --- | --- |
| 帧数 | 2321 | 2296 | 2084 |
| 帧时间 stdev / CV | 3.86 ms / 14.94% | 5.11 ms / 19.55% | 4.41 ms / 15.31% |
| >20 ms | 2288 (98.6%) | 2142 (93.3%) | 2083 (100%) |
| >25 ms | 1421 (61.2%) | 1399 (60.9%) | 1928 (92.5%) |
| >30 ms | 98 (4.2%) | 207 (9.0%) | 253 (12.1%) |
| >33.34 ms | 69 (3.0%) | 92 (4.0%) | 104 (5.0%) |
| >40 ms | 42 (1.8%) | 62 (2.7%) | 79 (3.8%) |
| >50 ms | 8 (0.3%) | 15 (0.7%) | 20 (1.0%) |
| max | 60.79 ms | 58.46 ms | 60.51 ms |
| 每秒平均 FPS 范围 | 33.52–47.06 | 32.95–52.34 | 33.47–39.51 |
| 最差 1% 帧均值 | 49.19 ms (23 帧) | 51.85 ms (23 帧) | 53.47 ms (21 帧) |

- 尖峰呈**周期性**：>33 ms 帧间隔的众数间隔为 **545–548 ms**（基线 545×8、559×5、546×4、548×4…；优化后 548×7、546×5、541×5、550×4…；重复 552×12、556×8…），即大约每 0.55 s 一次 20–35 ms 的超长帧。GC 已排除：优化后 60s 内 `gc0` 仅 +1 次、`gc1/gc2` 0 次（基线 `frames.csv` 无 GC 列，但早期 dotnet-counters 观察同样无 gen1/2）。
- 采样工具已排除（无采样 nosample 运行 `evidence/diagnostics/nosample-frames.csv`：2053 帧、平均 82.12 FPS，仍有 7 次 >33 ms 的尖峰，间隔为 ~532–538 ms 及其 2×/4× 倍数）；引擎提交已排除（`submit_ms` max ≤3.7 ms）；`prev_comp_end_ms` 的 P95 30.7 ms、max 57.9 ms 覆盖了尖峰。未最终定位到具体子系统：与 WPF 合成/DWM 呈现节奏或 `OnRender` 中 `WaitForIdle` 的阻塞时机相关是当前证据支持的方向，但在不引入引擎侧追踪（GPU timestamp query / ETW D3D 呈现事件）前不作定论。该尖峰直接导致 1% low 停留在 19–20 FPS（最差 1% = 23 帧 × ~49–53 ms）。

### 4.5 多线程调度

| 指标（优化后 / 重复，500ms 采样窗口内） | 值 |
| --- | --- |
| 进程 CPU | 142.5 / 140.2 ms/s（中位 120.8 / 119.6，P95 325.8 / 329.5，max 385.7 / 415.1） |
| 线程数 | 66.6 / 66.4（中位 66，max 82–83） |
| Top 线程 CPU | 44.7 / 42.8 ms/s（中位 31.3，max 125 / 93.8） |
| Top2 线程 CPU | 17.1 / 18.0 ms/s（中位 15.6 / 15.6） |
| work_points（采样时正在工作的线程计数） | 均值 0.11 / 0.12（中位 0，max 2） |
| 工作集 | 447.8 / 440.8 MB（max 450.6 / 444.0） |

基线进程采样（`proc.csv`，约 220ms 间隔，包含启动/退出阶段）：线程数 69.3 均值（采样窗口内 66–83），工作集均值 456.4 MB。基线未采集逐线程 CPU 分解（`proc.csv` 的 cpu 列编码损坏），因此 CPU 侧“优化前后”只能对比进程/线程/工作集形态，逐线程 CPU 以优化后两次运行与代码分析为准，是本次测量口径的一个缺口（见第 9 节）。

结论：调度侧不构成瓶颈。线程池规模稳定、几乎无工作线程处于运行态；UI/渲染主线程等待 GPU；`SetRuntimeCharacterAsync` 的 `_loadGate` 与 `ModelFilePreprocessor` 并行加载只发生在一开始的场景/角色载入阶段（属于启动过程，不在 60s 测量内，且缓存后 ≤1 s）。`SceneRenderer` 的每帧工作为相机/世界变换/阴影层同步等轻量更新。未发现锁竞争或原子操作热点。

### 4.6 显存与资源

- 设备级显存（nvidia-smi，整卡）：基线 2417.1 MiB（峰值 2453），优化后 2462.8 MiB（峰值 2510），重复 2439.8 MiB（峰值 2471）；窗口内末 30s 稳定值 2411.0 / 2460.5 / 2432.3 MiB。峰值与稳定值差 ≤ 50 MiB，60s 内没有单调上升趋势（无泄漏迹象），窗口期波动主要由 WPF/驱动缓存与系统其他进程（浏览器、Obsidian 等位图占用）及启动残留造成，**不是 Helix3D 本次改动带来的增长**（改动不触碰渲染资源）。
- 进程工作集 441–450 MB（优化后运行）；私有字节（基线 proc.csv）约 1036 MB。
- 资源现状（源码审阅，未改动）：`SceneRenderer` 管理 7 个模型实例的纹理（56 张图像）、RT（3200×1800 主目标/后处理链）、阴影级联（4×4096，深度目标）、延迟释放（`ReleaseSceneNodes`/`_retiredImports`/`_retiredNodes` 等引擎空闲时释放）、每帧临时资源复用；后处理链在 `SceneRenderer` 构建（SSAO、Bloom、SMAA、NexShaderGraphPass 终段）。**本次未对 SceneRenderer 做任何改动**，也未做纹理压缩/流送、RT 复用、阴影缓存等显存优化（原因与后续方向见第 7 节）。
- 显存验收没有自定义阈值（用户只要求“报告峰值与稳定值”），报告中已给出；未对“优化前后显存降低”声明任何结论：三次运行显存差异在 ±2.3% 内，属噪声范围。

### 4.7 其他审查项

- **Draw Call / 批处理**：276，恒定；基线→优化后无变化。Nex 以网格实例为单位提交；本场景 7 模型/约 58 个 mesh（29+2+5+4+4+4+10），276 次 draw（含阴影级联与后处理/合成）。批处理/合批存在理论空间，但当前帧成本由 GPU 执行主导（`submit_ms`<1 ms），收益上限受 GPU 限制，未实施。
- **LOD/剔除**：场景无 LOD 资产；角色/道具全在视野内，视锥剔除收益有限；阴影级联每帧重绘 4 张 4096 映射是成本热点（no-shadow +84.7% 佐证），可探索静态/低频更新阴影缓存，但相机持续运动导致级联视野变化，且涉及阴影质量一致性，未实施。
- **材质/着色器**：Ultra 使用 NexShaderGraphPass（替换 RenderToFinalNode）；未对节点图或 shader 做简化/特化（保画质前提下需逐节点 profiling，本次未做）。
- **后处理**：Bloom 5 pass/SSAO 32 采样为 Ultra 规格；诊断显示 Bloom/AA 在当前场景成本可忽略（−0.6% / ≈0），SSAO 与阴影是主要项。
- **过度绘制**：未单独测量 GPU 带宽/overdraw；可作为后续 RenderDoc/Nsight 测量方向。
- **CPU–GPU 同步**：见 4.2——每帧 `BeginFrame` 等待 + `OnRender` 的 `WaitForIdle` 是结构性同步；移除/放宽（如 MaxFrameInFlight 提高、避免 OnRender 每帧全同步）需改 Nex WPF 内部（库/源码），本次未做；并需谨慎（NexShaderGraphPass 延迟释放依赖序列化提交，源码注释）。
- **帧提交开销**：`submit_ms` 0.65 ms（P95 0.89）可忽略。
- **帧率上限**：基线 `MaxFps=60` 未接入渲染循环，WPF 合成每 240Hz/显示器刷新回调都可能驱动渲染（反编译：`OnCompositionRendering` 每次 `CompositionTarget.Rendering` 都调用 Render，没有帧率限制）；本次已接入（优化项 1）。当前场景运行在 34–39 FPS，上限 60 未实际触发；在 30 FPS 功能验证中有效（见第 6 节）。

---

## 5. 优化清单

> 说明：本次只修改了 3 个文件（`HelixSceneView.xaml.cs`、`Helix3DFrontWindow.xaml.cs`、`Helix3DEditorWindow.xaml.cs`），共 +139/−2 行；未修改渲染器、画质、分辨率、场景、资源逻辑。逐项数据如无特别说明，均为 3.1 节同一场景/设置/口径的 60s 运行（基线 vs 优化后 60b；重复运行 60c 用于方差说明）。

### 优化 1：帧率上限接入渲染循环（MaxFps 帧调度）

| 项 | 内容 |
| --- | --- |
| 问题描述 | 设置项 `Helix3DSettings.MaxFps`（默认 60，设置页提供的 24/30/60/120 选项）在基线代码中**只有定义，没有任何消费点**：`Models.cs:161` 定义后从未接入渲染循环。Nex 的 `HelixViewport` 在每次 `CompositionTarget.Rendering`（显示器 240 Hz）都执行 `Render()`，没有内置帧率限制；即用户设置 60/30 FPS 不会生效。高刷新率显示器下 UI 线程/GPU 会产出大量超出目标帧率的帧，浪费 GPU 时间与功耗，并可能改变 GPU 时钟/功耗状态。 |
| 证据/定位依据 | 源码 grep：`MaxFps` 仅出现在 `Models.cs`（属性）与 `Helix3DPage.xaml.cs`（绑定/下拉框）；反编译 `HelixToolkit.Nex.Wpf` 1.5.0 的 `HelixViewport.OnCompositionRendering/Render` 无帧率门控；60s 基线运行 `avgFps=38.69`（当前场景受 GPU 限制未达 60），但在 GPU 成本较低的诊断场景（baseonly-scale1）可到 150 FPS，说明上限缺失在轻负载场景确实会无意义超发。 |
| 修改的文件/参数 | `Built-inPlugins/neo-bpsys-wpf.Helix3D/Controls/HelixSceneView.xaml.cs`（新增 `MaxFps` 属性与依赖属性、帧调度字段/Attach/Detach/OnPacedCompositionRendering，+115/−2 行）；`Views/Helix3DFrontWindow.xaml.cs` 与 `Views/Helix3DEditorWindow.xaml.cs` 在构造时把 `settings.Settings.MaxFps` 赋给 `Scene.MaxFps`。关键参数：节流间隔 = `1000 / MaxFps` ms（`MaxFps<=0` 时不节流），提前容差 10%（允许以不超过 `1/0.9 × 目标` 的间隔接受帧）；使用 `Stopwatch.GetTimestamp()` 单调时钟；通过反射获取私有 `OnCompositionRendering`（`HelixToolkit.Nex.Wpf.HelixViewport`），失败时保留原渲染路径并记录一次诊断；`Loaded/EnsureInitialized` 安装，`Unloaded/Dispose` 卸载；对 `RenderingTime` 相同的重复回调只转发一次。 |
| 优化方案 | 不在每帧渲染内部休眠，而是在 `CompositionTarget.Rendering` 入口根据时间戳决定是否转发给原处理器，不满足间隔就跳过该回调（下一回调再判断），避免阻塞 WPF 组合线程；通过反射拿到私有的原始处理器，保持与库版本一致的行为；反射失败/字段缺失时自动回退不操作（行为与基线一致，仅上限不生效）。 |
| 影响范围 | 所有使用 `HelixSceneView` 的实例（前台输出窗口、编辑器预览、基准 harness）。对画质、分辨率、相机、光照、后处理无任何影响；`MaxFps` 默认值 60 使默认行为由“跟随合成器刷新率”变为“不高于 60 FPS”。 |
| 优化前后量化数据 | 正式 60s Ultra/1440p：当前场景运行在 34–39 FPS < 上限 60，上限未触发。avgFps 38.69→38.28（−1.07%）、1% low 20.33→19.29（−5.14%）、GPU 均值 94.22→93.40%（−0.87%）、帧时间 P95 29.44→31.52 ms（+7.08%）、P99 45.65→48.32（+5.85%）。**这些变化是运行间 GPU 时钟差异（890→903 MHz）与噪声，不可归因于本优化。** 功能验证：以 `HELIX3D_MAX_FPS=30` 覆盖运行 15s（`evidence/cap30-validation/`，帧数 445，measure 11:58:03.438–11:58:18.446Z）：avgFps=29.71（上限 30 生效）、帧时间均值 33.65 ms、P50 30.03 ms、P95 50.89 ms、P99 56.41 ms、max 62.46 ms、GPU 均值 84.0%（P95 97%、峰值 97%）、显存 2465.9 MiB、SM 780 MHz。上限生效的同时该场景仍受 GPU 限制（30 FPS 时 GPU 84%），进一步使用 60 上限的轻负载收益需在更高 GPU 时钟/更轻场景验证，本次未测得。 |
| 提升百分比 | 对本次验收指标：0%（无统计学提升；三次运行的 GPU 时钟归一化 FPS 差异 ≤2.5%，与改动前一致）。功能覆盖：原本完全不生效的 60fps 设置在上限实际触发时才会产生收益；本机 240Hz 显示器 + Ultra 1440p 场景下未触发。 |
| 是否可能引入副作用 | 是（低–中）：① 反射绑定库私有方法，Nex 1.5.0 升级可能失效（已做失败回退，但需在升级时重新验证）；② 后台/被遮挡场景下 WPF `CompositionTarget.Rendering` 触发频率可能下降（对前台输出窗口的捕获有理论风险：若上限生效且合成分帧，OBS 捕获可能看到输出帧率跟随上限而非合成器刷新，这也是设置语义所要求的）；③ 在 `MaxFps` 生效时，两个渲染回调合并成一个节拍内的“接受帧”，遇到窗口尺寸变化/会话重建时可能出现一次帧间隔加倍（已接受容差，非持续）；④ 默认 60 FPS 上限对低负载编辑器预览场景是行为变化（默认设置本身为 60，符合用户预期）。 |

### 优化 2：非交互视图的 33 ms 定时器门控

| 项 | 内容 |
| --- | --- |
| 问题描述 | `HelixSceneView` 构造函数无条件启动 `DispatcherTimer`（间隔 33 ms，~30 Hz），每次 Tick 调用 `UpdateViewAxes/UpdateLightOverlay/UpdateCameraOverlay/UpdateGizmo`，这些方法在 `IsInteractive=false` 时立即返回（前台输出窗口 XAML 设为 `IsInteractive=False`，基准 harness 同）。这导致前台输出窗口即使不可交互也每 33 ms 唤醒一次 UI 线程做无用工作（Dispatcher 回调 + 早退判断），增加 UI 线程锁/调度占用和唤醒次数。 |
| 证据/定位依据 | `HelixSceneView.xaml.cs`：`_axesTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) }; _axesTimer.Tick += OnAxesTimerTick; _axesTimer.Start();`（基线构造函数）；`OnAxesTimerTick` 开头 `if (!IsInteractive) return;`；`Views/Helix3DFrontWindow.xaml` 中 `IsInteractive="False"`；诊断阶段在进程上采样线程唤醒/CPU 时 UI 线程虽主要等待 GPU，但该定时器是唯一固定周期的 UI 任务。 |
| 修改的文件/参数 | `HelixSceneView.xaml.cs`：构造函数改为按 `IsInteractive` 决定是否 Start（新增/修改 `IsInteractive` 属性的 setter：值变化且已初始化时同步 Start/Stop；`EnsureInitialized` 中按当前值设置）；`OnAxesTimerTick` 保留早退防御。无参数/配置改变。 |
| 优化方案 | 定时器只在交互视图（编辑器/预览）中运行；非交互视图不再以 30 Hz 触发 UI 调度。切换 `IsInteractive` 时同步启停，不改变任何绘制/相机/光照行为。 |
| 影响范围 | 所有 `HelixSceneView`；默认 `IsInteractive=true`（编辑器/预览）行为不变；仅 `IsInteractive=false`（前台输出/基准窗口）停止无用的定时器 Tick。 |
| 优化前后量化数据 | 60s 正式运行：进程 CPU（优化后 140–142 ms/s）无基线逐线程对照（基线只采到进程形态）；线程数 66.6（基线 66.7）；工作集 448 MB（基线 456 MB，采样脚本不同）。UI 线程主要时间仍在等待 GPU（`prev_comp_end_ms` 25.4 ms），该 30 Hz 回调在 16.7/25 ms 帧预算中占比很小，FPS/GPU 无可见变化：avgFps −1.07%（同优化 1，噪声内）、GPU −0.87%。 |
| 提升百分比 | 对验收指标 0%（无统计显著变化）。作用在于消除每帧固定周期性 UI 唤醒（代码路径确定消失，无法在当前 GPU-bound 场景中量化为 FPS）；在 UI 线程繁忙/多窗口场景可降低调度开销。 |
| 是否可能引入副作用 | 低：若 `IsInteractive` 在已初始化视图上从 false 切 true，setter 会重启定时器（已实现）；若在构造后直接改字段绕属性则不会（内部字段私有，无此路径）；编辑器/预览默认 true 不变。 |

### 优化 3：MaxFps 设置修改实时生效（两个宿主窗口）

| 项 | 内容 |
| --- | --- |
| 问题描述 | 基线 `Helix3DFrontWindow`/`Helix3DEditorWindow` 只在构造时把 `MaxFps` 应用到 `Scene`（实际上基线连这一步都没有，见优化 1）；即使用户在设置页修改 MaxFps，当前会话也不会生效，必须重开窗口。 |
| 证据/定位依据 | 两个窗口构造函数只读 `_settings.Settings.Graphics` 等；`Helix3DSettingsService.Saved` 事件已存在（设置保存时触发）；`Helix3DPage.xaml.cs` 中 MaxFps 下拉框绑定 `Settings.MaxFps` 并保存。 |
| 修改的文件/参数 | `Helix3DFrontWindow.xaml.cs`、`Helix3DEditorWindow.xaml.cs`：构造时 `Scene.MaxFps = settings.Settings.MaxFps;` + `_settings.Saved += OnSettingsSaved;`；`OnSettingsSaved` 在 `Dispatcher.BeginInvoke` 中（窗口未关闭时）赋值 `Scene.MaxFps`；`OnClosed` 退订。无配置格式/参数变化。 |
| 优化方案 | 复用现有 `Saved` 事件，把新值即时下发到视图的帧调度属性（调度逻辑见优化 1）。 |
| 影响范围 | 前台输出窗口与编辑器窗口（真正使用 HelixSceneView 的两个宿主）。不影响其他设置项。 |
| 优化前后量化数据 | 属功能性修复，不改变渲染成本；60s 数据同优化 1（上限未触发）。验证：`cap30-validation` 通过环境变量（`HELIX3D_MAX_FPS=30`）验证了 `Scene.MaxFps` 属性→调度链路有效；**未**构造 UI 操作验证 `Saved` 事件路径的端到端行为（代码审阅确认退订/关闭保护与 Dispatcher 派发，风险低）。 |
| 提升百分比 | 0%（功能项，不参与性能指标）；避免“设置不生效需重开”的体验问题。 |
| 是否可能引入副作用 | 低：窗口关闭后事件已退订；跨线程通过 Dispatcher 排队；若 `Saved` 在窗口被关闭后到达，`IsLoaded`/`_closed` 保护；两个窗口独立订阅，不互相影响。 |

### 5.4 已评估但未采用的优化（不能以降低画质/不满足原条件换取指标）

| 尝试/方向 | 证据（诊断或参照） | 结果与结论 |
| --- | --- | --- |
| 关闭阴影（ShadowEnabled=false） | diag no-shadow：40.13→74.13 FPS（+84.7%） | 会关闭 Ultra 关键画质特性，**不采用**，且只是诊断上界 |
| 关闭 SSAO / 半分辨率 / 16 采样 | +27.8% / +14.4% / +8.4% | 改变 Ultra 后处理规格，不采用 |
| 阴影 Ultra→High 或组合 shadowHigh+ssao16+half | +10.9% / +49.0% | 降低画质档，不采用 |
| RenderScale 1.25→1.0 或更低 | +23.0% / +245%（scale0.5）/ +496%（scale0.25） | 改变内部超采样/分辨率设置，不采用（且明确违背“不得降分辨率/画质”约束） |
| 关闭 Bloom / 关闭 AA | −0.6% / ≈0% | 无收益，且会改变画质，不采用，保留现状 |
| 清除 Viewport 的 WPF `Effect`（宿主效果） | `diagnostics/noeffect-results.json`（15s 诊断，低时钟档）：37.87 FPS，帧时间均值 26.40 ms，P95 29.79 ms | 与同档 run 无差异，无收益，不采用 |
| 把基准窗口设为 Topmost（改 WPF 合成路径） | `diagnostics/topmost-results.json` / `topmost2-results.json`（15s 诊断，低时钟档）：37.55 / 40.28 FPS，帧时间均值 26.63 / 24.83 ms，P95 29.16 / 31.54 ms | 与同档 ~38–40 FPS 无差异，无收益且置顶会影响前台层叠，不采用 |
| 关闭阴影/降低分辨率类优化 | 同 diag 变体 | 违反验收条件，全部不采用 |
| 修改 SceneRenderer 内部（阴影缓存、SSAO 重构、后处理合并、RT 复用） | 源码审阅 + 4.3 敏感性：阴影/SSAO/超采样为主成本；`submit_ms`<1 ms 表明提交侧非瓶颈 | 理论上可能在不降 Ultra 规格前提下减少成本（如级联阴影的视锥裁剪/缓存、SSAO 更高效实现、消除冗余全屏 pass/Z-prepass 或节点图终段合并），但涉及 2999 行渲染器、NexShaderGraphPass/Nex 内部管线与画质等价性验证，本次未实施；作为后续方向（见第 7 节），风险与投入较高 |
| 显存优化（纹理压缩/流送/RT 复用/阴影图缓存） | 显存证据受系统噪声主导（2417–2510 MiB，峰值差 ≤50 MiB）；当前分辨率/画质下显存并非瓶颈，60s 无泄漏；更细的分配追踪未做 | 本次未实施；属于后续审计方向 |
| 批处理/实例化/合批 | Draw Call 276 恒定，`submit_ms` 0.65 ms、CPU 140 ms/s | 当前不是瓶颈，未实施；待 GPU 瓶颈解除后再评估 |
| 线程池规模/任务粒度改造 | 线程 66–83、work_points≈0.1、UI 线程等待 GPU | 无证据支持有收益，未实施 |
| 解除每帧 `WaitForIdle`/提高 `MaxFrameInFlight`（改 Nex WPF 库内部或替换渲染循环） | 反编译显示 `OnCompositionRendering` 每帧 `BeginFrame` 等待 + `OnRender` 的 `WaitForIdle`；`MaxFrameInFlight=1`；帧间隔 25.4 ms 中引擎提交 <1 ms | 需改 HelixToolkit.Nex.Wpf 内部或自带渲染循环，并规避 NexShaderGraphPass 延迟释放/资源生命周期风险，本次未实施（后续方向） |

---

## 6. 验收结果

### 6.1 硬指标（同条件，Ultra/2560×1440，60s，预热 10s）

| 指标 | 目标 | 基线 | 优化后（60b） | 优化后重复（60c） | 基线→优化后 | 结论 |
| --- | --- | --- | --- | --- | --- | --- |
| 平均 FPS | ≥60 | 38.693 | 38.280 | 34.738 | −1.07% | ❌ 差 21.72 |
| 1% low FPS | ≥50 | 20.331 | 19.287 | 18.701 | −5.14% | ❌ 差 30.71 |
| 帧时间均值 ms | — | 25.846 | 26.125 | 28.783 | +1.08% | — |
| P50 ms | — | 25.654 | 26.334 | 28.294 | +2.64% | — |
| P95 ms | 无明显持续抖动 | 29.437 | 31.521 | 33.042 | +7.08% | ❌ |
| P99 ms | 同上 | 45.648 | 48.317 | 49.956 | +5.85% | ❌ |
| max ms | — | 60.792 | 58.459 | 60.506 | −3.84% | — |
| GPU 利用率均值 % | <50 | 94.22 | 93.40 | 93.33 | −0.87% | ❌ 差 43.4pp |
| GPU 利用率峰值 % | 报告 | 98（P95 97，min 66） | 99（P95 98，min 46） | 98（P95 97，min 68） | +1.02% | 采样窗口：测量段内 232 个 nvidia-smi 样本，约 259 ms/样本，覆盖 60s；峰值是样本最大值 |
| 显存均值 / 峰值 / 稳定值 MiB | 报告 | 2417.1 / 2453 / 2411.0 | 2462.8 / 2510 / 2460.5 | 2439.8 / 2471 / 2432.3 | +1.89% / +2.32% / +2.05% | 稳定值=末 30 样本均值；设备级显存 |
| Draw Call | 报告 | 276（min=max=276） | 276 | 276 | 0% | — |
| 三角形数 | 报告 | 148,334（静态几何统计） | 148,334 | 148,334 | 0% | — |
| GPU 平均时钟 MHz | 报告 | 890.3 | 903.3 | 806.3 | +1.46% | 中位 885 / 840 / 795 |
| GPU 功耗均值 W | 报告 | 48.23 | 48.14 | 45.65 | −0.19% | 上限 175 W |
| GPU 温度均值 °C | 报告 | 63.57 | 61.48 | 60.24 | −3.29% | — |
| 进程 CPU | 报告 | 基线仅 proc.csv 线程/工作集（cpu 列损坏） | 142.5 ms/s | 140.2 ms/s | 不可比 | 优化后线程采样 |
| 线程数均值 | 报告 | 66.7 | 66.6 | 66.4 | −0.1% | — |
| 工作集均值 MiB | 报告 | 456.4 | 447.8 | 440.8 | −1.9%（采样脚本不同，参考） | 基线 proc.csv / 优化后 threads.csv |

### 6.2 时钟归一化与运行间方差

| 运行 | SM MHz | 平均 FPS | FPS/MHz | 帧时间×MHz/1000 |
| --- | --- | --- | --- | --- |
| 基线 | 890.3 | 38.693 | 43.46 | 23.01 |
| 优化后 60b | 903.3 | 38.280 | 42.38 | 23.60 |
| 优化后 60c | 806.3 | 34.738 | 43.09 | 23.21 |

- FPS/MHz 在三次运行间 42.4–43.5（±1.3%），表明**每 MHz 的有效产出在改动前后无变化**——优化 1–3 没有改变渲染成本，也没有引入可测的回退；相对基线的 FPS 波动由 GPU 工作时钟主导（60c 时钟比基线低 9.4%，FPS 低 10.2%）。
- 重复 60c 的显存均值 2439.8 MiB 与基线 2417.1 差 +0.94%，进一步说明 60b 的 +1.89% 是会话间差异。功耗、温度差异同理。
- 60b 运行中 SM 时钟出现 2 个 >1500 MHz 的孤立样本（2145、2160 MHz），其余 780–1425 MHz，P95 1140；中位 840 MHz。均值被这两个样本抬高，因此本报告同时给出中位数。

### 6.3 帧时间稳定性

- 60s 内每秒平均 FPS 在 32.95–52.34（60b）/33.47–39.51（60c）/33.52–47.06（基线）之间变化，存在每秒之间的明显波动；帧时间 CV 14.9%–19.6%。
- >33.34 ms 的帧 69/92/104 帧（3.0%/4.0%/5.0%），>50 ms 的帧 8/15/20 帧；最差 1% 帧（23/21 帧）均值 49.19/51.85/53.47 ms。周期尖峰每 ~0.55 s 出现（4.4 节），属于持续抖动，未达到“无明显持续抖动”。
- P95/P99：基线 29.44/45.65 ms；优化后 31.52/48.32 ms；重复 33.04/49.96 ms。目标里没有 P95/P99 具体阈值，只要求“无明显持续抖动”并报告数值；从数值和尖峰形态看，未达成该定性要求。

### 6.4 验收口径说明

- 全部正式数据用同一 harness（`evidence/harness/Program.cs`）、同一冻结配置（`evidence/config/settings.json`：Ultra/1.25/SMAA/Shadows Ultra/SSAO 32 全分辨率/Bloom 5/P1440/MaxFps 60）、同一冻结包（`aca2…` 快照）和同一资产库。基线构建来自提交 `4ba4f75f`，优化后构建含 3 个文件的改动。
- 计时定义完全相同（`BeforeRender` 时间戳；预热 10s、测量 60s；1% low 定义一致）。GPU/显存采样脚本基线为 `sample.ps1`（200ms），优化后为同一脚本；重复运行为同一脚本。差异仅在：基线 harness 的 `frames.csv` 没有 submit/prev_comp/gc 诊断列（不影响帧时间），基线进程采样是 `proc.csv`（无逐线程 CPU），优化后为 `thread_sampler.ps1`。
- 测量设备为设备级 nvidia-smi（包含桌面其他进程）；“GPU 利用率均值”按样本平均；“稳定值”按末 30 样本平均。
- 环境为单机、非独占（有浏览器/聊天工具等后台），但测量窗口内没有主动运行其他 GPU 负载；三次运行的时钟/功耗变化已如实列示并用于归一化。

---

## 7. 未完成目标说明

### 7.1 目标：GPU 利用率平均值 < 50%（同时报告峰值与采样窗口）

- **当前实测**：基线 94.22%（峰值 98%）、优化后 93.40%（峰值 99%）、重复 93.33%（峰值 98%）；采样窗口 60s 内 232 个 nvidia-smi 样本（约 259ms/样本）。目标差 43.4 个百分点。
- **瓶颈定位证据**：GPU-bound（93–94% 利用率），每帧 GPU 忙碌 ≈ 0.94×25.85 ms ≈ **24.4 ms**，而 60 FPS 的帧预算 16.67 ms、其 50% 仅 8.33 ms；当前 GPU 时钟仅 806–903 MHz、功耗 45–48 W（功耗上限 175 W、温度 60–64 °C，未热降频），同期 FurMark 记录到 1846–2160 MHz / 95% 利用率（`evidence/diagnostics/furmark.txt`），说明时钟受负载形态/平台策略限制而非硬件上限。诊断变体显示成本主要来自阴影（关阴影 +84.7% FPS，即阴影本身占每帧主要时间）、SSAO（+27.8%）与 1.25× 超采样（RenderScale=1.0 时 +23.0%）——它们都是 Ultra 档的定义参数，属于“关键画质特性/分辨率/超采样”，不可关闭或降低。
- **已尝试方案及结果**：① 帧率上限接入（60）：当前运行 34–39 FPS < 60，上限不触发，对 GPU 无影响；30fps 验证运行 GPU 84%（仍 >50%），说明单纯限帧在该成本下无法达到 <50%。② 定时器/设置同步：不触及 GPU 负载，无变化。③ 诊断性画质降级（阴影/SSAO/分辨率/Bloom/AA）已量化但违反验收条件，全部未采用。④ 清除 WPF Effect、Topmost 呈现路径：无收益或变慢。
- **剩余差距**：需要把每帧 GPU 成本从 ~24.4 ms 降到 ≤8.33 ms（约 −66%），或在 60 FPS 下让 GPU 平均活跃 <8.33 ms/帧；当前单机/插件条件下未达成。即使帧率锁到 60，如果单帧成本仍 ~24 ms，利用率反而会接近 93%–100%（或帧率掉到 ~40）。
- **无法继续优化的原因**：在不改变 Ultra 画质、2560×1440 与 1.25× 内部渲染的前提下，剩余可行的方向都在渲染引擎内部（见下），不属于本次已实施的低风险调度优化；且本机负载下 GPU 低时钟状态本身（780–1065 MHz）使任何 GPU 侧改动的收益都被进一步压制。时钟策略的根因（驱动对 WPF 同步呈现负载的功耗状态管理 vs 场景帧形态）尚未定位，属于平台/驱动层，不在插件可改范围内。
- **后续可行方向与风险**：① 对 Nex 渲染管线做 GPU 级 profiling（Nsight/RenderDoc，GPU timestamp 分解阴影、SSAO、各全屏 pass）。② 在不降低 Ultra 规格的前提下做等价优化：级联阴影视锥裁剪/静态缓存、SSAO 更高效实现、消除/合并冗余全屏 pass 与节点图终段、减少 overdraw/深度预通道。风险：涉及 `SceneRenderer` 2999 行与 NexShaderGraphPass/延迟释放机制，画质一致性需逐像素验证，回归风险高。③ 调整每帧同步（`MaxFrameInFlight`、去掉 `OnRender` 的 `WaitForIdle`）以允许 GPU 更连续工作、可能抬高时钟/降低功耗依赖；风险是资源生命周期/管线释放竞态，且需修改 Nex WPF 内部（或 fork 渲染循环）。④ 与渲染库/驱动/平台侧确认 WPF D3DImage 互操作下的 GPU 功耗状态行为。

### 7.2 目标：平均 FPS ≥ 60

- **当前实测**：优化后 38.28 FPS（基线 38.69），差 21.72 FPS（−36%）。重复 34.74（SM 806 MHz）。
- **瓶颈定位**：见 4.1/4.2/7.1；GPU 帧时间 ~24.4 ms 而 60 FPS 预算 16.67 ms；GPU 时钟与 FPS 强相关（FPS/MHz 恒定 ≈43），CPU/调度不是瓶颈（进程 CPU 0.14 核、提交 <1 ms）。
- **已尝试及结果**：帧率上限、定时器门控、设置同步均不改变 GPU 成本；画质降级诊断（no-shadow 74.13 FPS 是唯一越过 60 的单项，但关闭了 Ultra 阴影；shadowHigh+ssao16+half 59.80 仍低于 60 且降低画质）都违反验收条件。
- **剩余差距/原因**：同 7.1；当前 Ultra 全特效下每帧 GPU 成本为 24 ms 量级，受 GPU 时钟限制（0.8–1.1 GHz）。即使按 FurMark 的 ~1.9 GHz 时钟理论估算，性能可提升约 2 倍（~80 FPS 量级），基线早期确实出现过 85–94 FPS（60b 之前 22:17 的 boost 窗口），但这依赖外部时钟状态、不属于代码可控，且不能作为可靠验收。
- **后续方向与风险**：同 7.1 的 GPU 级优化与同步路径调整；先解决 GPU 低时钟/每帧同步问题，再谈渲染成本削减。风险：改渲染管线可能影响画面与稳定性，需要完整回归（窗口资源释放、角色切换、材质编译、尺寸变化等）。

### 7.3 目标：1% low FPS ≥ 50

- **当前实测**：优化后 19.29（最差 23 帧平均 51.85 ms），基线 20.33（49.19 ms），重复 18.70（21 帧平均 53.47 ms）；目标差 30.7。
- **瓶颈定位证据**：1% low 被周期尖峰主导：>33 ms 帧每 ~0.55 s 出现一次（间隔众数 545–552 ms），>50 ms 帧 8–20 帧/60s，最大 ~60 ms；同时平均帧时间 26 ms 本身已使中位帧 >16.67 ms（60 FPS）。排除项：GC（60s 内 1 次 gen0，0 次 gen1/2）、采样工具（nosample 同样有尖峰）、引擎提交（submit_ms max ≤3.7 ms）。`prev_comp_end_ms`（含 WPF `OnRender` 的 `WaitForIdle` 与呈现/GPU 执行）的 P95 30.7 ms、max 57.9 ms 覆盖了尖峰与长帧；反编译显示 `OnRender` 每帧 `WaitForIdle` + `D3DImage.DrawImage`，且 `OnCompositionRendering` 每帧 `BeginFrame` 等待上一帧（MaxFrameInFlight=1）。
- **已尝试**：帧率上限 60 不触发（34–39 FPS < 60），无法削峰；30fps 验证中 P95/P99 也升高（50.89/56.41 ms），说明限帧不解决提交/同步尖峰。定时器门控/设置同步不影响。
- **剩余差距/原因**：需要同时把平均帧时间降到 ≤20 ms（至少 50 FPS 且 1% low≥50 需 P99 级帧时间 ≤20 ms）并消除周期尖峰；当前平均 26 ms、P99 48 ms。根因未最终定位到具体子系统（WPF 呈现/DWM 合成节律 vs `WaitForIdle` 阻塞 vs 引擎资源释放/着色器编译），需要加入 GPU timestamp/D3D 呈现 ETW 追踪；插件运行期没有出现 shader 编译失败，现场也没有资源重载（角色/场景在测量前已加载完成），所以尖峰更可能来自呈现/同步路径。该跟踪本次未做。
- **后续方向与风险**：在 `OnRender`/`WaitForIdle`/`D3DImage` 呈现前后加时间戳分解（仅诊断构建），区分“等待 GPU 完成”与“等待 WPF/DWM”；如确认是每帧全同步 + 单帧在飞导致，需评估 `MaxFrameInFlight>1` 或替换 Nex WPF 渲染循环的可行性（资源生命周期风险见 7.1）。风险：改动呈现路径会触及窗口捕获/OBS 兼容性与帧顺序。

### 7.4 目标：帧时间无明显持续抖动，并报告 P95/P99

- **当前实测**：P95 31.52 ms、P99 48.32 ms（基线 29.44/45.65；重复 33.04/49.96）；CV 14.9%–19.6%，每秒平均 FPS 波动 32.95–52.34，存在周期性 >33/50 ms 长帧。**未达成**。原因与 7.3 同源。

### 7.5 显存/多线程方向（审查范围，无量化验收目标）

- 显存：无降低（三次运行均值 2417–2463 MiB，差异在噪声和整卡其他进程波动内）；无泄漏（60s 内末 30s 稳定值接近窗口均值）。本次未实施纹理压缩/流送、RT/阴影图复用等优化；原因是当前显存并非瓶颈（~2.5 GiB 远低于 12 GiB），且更细的分配追踪（RenderDoc/ETW）与纹理压缩会改变画质/资源格式，需要单独评估与验证。
- 多线程：无池规模/调度改动（无证据支持收益）；仅消除非交互视图 33 ms 定时器唤醒（优化 2）与接入帧调度（优化 1）。CPU 采样显示进程 ~0.14 核、UI 线程主要等 GPU，线程池与工作线程近空闲；无锁竞争证据（未做 ETW 级争用测量）。基线缺少逐线程 CPU 数据是测量缺口，已在第 9 节注明。

---

## 8. 复现步骤

### 8.1 前置条件

- Windows 11 x64，.NET SDK 11.0.101；Python 3（仅用标准库）用于分析；PowerShell 7/5 用于采样；NVIDIA 驱动带 `nvidia-smi`。
- 仓库：`neo-bpsys-wpf` 工作区 `D:\bpsys\neo-bpsys-wpf`（当前分支 `helix-3d`）。
- 资产库：`C:\Users\wszwb\AppData\Local\neo-bpsys-wpf\Helix3D\Library`，其中必须包含默认 3D 包 `aca2a442f36b41f7a721c4696114c098` 及包内引用的 7 个模型资产（资产 ID 与规格见 3.1 节；包 JSON 快照：`evidence/package-aca2a442f36b41f7a721c4696114c098.bp3d.json`）。
- 冻结配置：`evidence/config/settings.json`（Ultra / P1440 / MaxFps 60 / 阴影开启；`AssetLibraryPath` 指向本机资产库）。
- 基准程序源码：`evidence/harness/Program.cs` 与 `Helix3DBench.csproj`。其 csproj 通过相对路径引用插件项目，需将其放回 `build/perf-helix3d/harness/`（见 8.2）或修改 ProjectReference；`build/` 为本地构建产物目录（不入库）。

### 8.2 构建

```powershell
# 1) 插件
dotnet build .\Built-inPlugins\neo-bpsys-wpf.Helix3D\neo-bpsys-wpf.Helix3D.csproj -c Release -p:Platform=x64

# 2) 基准 harness（把 evidence/harness 复制到 build/perf-helix3d/harness）
dotnet build .\build\perf-helix3d\harness\Helix3DBench.csproj -c Release -p:Platform=x64
```

- 测量的是基准窗口（复刻前台输出窗口的 Viewbox/ResolutionRoot/HelixSceneView 结构），不是完整应用；插件侧加载/渲染/角色/镜头逻辑与前台相同。完整应用中的 UI 交互与 OBS 捕获不在本基准内（呈现路径使用 WPF D3DImage，与前台一致）。

### 8.3 运行一次 60s 正式测量（与报告同口径）

```powershell
# 在仓库根下、build/perf-helix3d 目录执行；outDir 与 config 为目录
cd .\build\perf-helix3d
$out = "runs\my-run"
New-Item -ItemType Directory -Force $out | Out-Null
# 采样器：GPU（200ms 间隔）与线程（500ms，含进程 CPU/线程/工作集/每线程 top）
Start-Process powershell -ArgumentList @("-NoProfile","-File","..\..\docs\reports\evidence\helix3d-perf-2027-01-01\scripts\sample.ps1","-OutDir",$out,"-DurationSec","110") -WindowStyle Hidden
# （或用复制到 build/perf-helix3d 的 sample.ps1；参数名以脚本为准）
Start-Process powershell -ArgumentList @("-NoProfile","-File","..\..\docs\reports\evidence\helix3d-perf-2027-01-01\scripts\thread_sampler.ps1","-OutFile","$out\threads.csv","-DurationSec","100") -WindowStyle Hidden
# 预热 10s + 测量 60s；MaxFps 取冻结配置（60）
$env:HELIX3D_WARMUP_SEC = "10"; $env:HELIX3D_MEASURE_SEC = "60"; $env:HELIX3D_MAX_FPS = "60"
.\harness\bin\x64\Release\net10.0-windows\win-x64\Helix3DBench.exe runs\my-run ..\..\docs\reports\evidence\helix3d-perf-2027-01-01\config
```

- 说明：`sample.ps1` 在各证据运行中均以 `OutDir`/`DurationSec` 参数启动（原调用：`sample.ps1 -DurationSec 110 -OutDir runs/<name>`），线程采样为 `thread_sampler.ps1 -OutFile runs/<name>/threads.csv -DurationSec 100`；以脚本内 Param 定义为准。
- 运行前关闭其他 GPU 负载并保持电源接通；`nvidia-smi` 可先记录空闲态（本机空闲 ~4%、~1.8 GiB、210 MHz）作为参照。
- 要求：`results.json` 的 `renderTargetPx` 应为 {3200,1800}、`requiresCopy=false`、`graphics.Quality=Ultra`、`resolution=P1440`、`maxFpsSetting=60`，否则配置被改过，不可与报告对比。
- 输出：`results.json`（frameStats、warmup/measure 时间窗口、drawCalls、perSecond）、`frames.csv`（每帧 t/dt/drawCalls/诊断列）、`harness.log`、`console.txt`；采样器写 `gpu.csv`、`threads.csv`。
- 基线复现：使用基线提交 `4ba4f75fb4660e8d05b9eb7cad76eb71808412b8` 的代码构建插件与 harness（优化前无帧调度/定时器门控/设置同步逻辑），配置/场景/采样完全相同。注意基线 harness 的 `program.cs` 若使用证据中版本，`frames.csv` 会多出诊断列（不影响统计）；基线证据中 `frames.csv` 为早期 4 列版本。
- 功能验证（帧率上限）：以 `HELIX3D_MAX_FPS=30` 运行 15s（warmup 5s）可复现“avgFps≈29.7、GPU 84%”的验证运行（见 `evidence/cap30-validation/`，本次 `results.json` 的 `maxFpsSetting` 仍显示 60 是因为覆盖用环境变量而非改配置）。

### 8.4 统计与复核

```powershell
# 生成 metrics.json 并打印
cd .\docs\reports\evidence\helix3d-perf-2027-01-01
python scripts\analyze.py .
```

`analyze.py` 从 `results.json`/`frames.csv`/`gpu.csv`/`threads.csv` 计算：帧时间统计与分位数、1% low、周期尖峰间隔众数、>20/25/30/33/40/50 ms 计数、每秒 FPS 范围、GPU/显存/时钟/功耗窗口均值/峰值/末 30 样本均值、线程统计等，输出到 `metrics.json`。

### 8.5 诊断变体复现（可选）

- 变体配置在 `build/perf-helix3d/config-diag/*`（本次 `diag.py` 自动创建）：通过改 settings 的 `Graphics` 字段得到 no-ssao/no-shadow/no-bloom/no-aa/RenderScale 1.0 等；同一 harness 25s 运行，结果存 `runs/diag-*`，汇总 `runs/diag-summary.json`（已复制到 `evidence/diag-variants.json`）。这些仅用于成本定位，**不满足验收条件**。

### 8.6 工具与源码

- 反编译：`ilspycmd` 对 `HelixToolkit.Nex.Wpf` 1.5.0（NUget 包）输出 `build/perf-helix3d/decomp/nexwpf/HelixToolkit.Nex.Wpf.decompiled.cs`（未入证据，可按包重新生成）。
- 硬件参照：FurMark 1440p 小窗口 60s（`build/perf-helix3d/runs/furmark.txt`），仅作 GPU 时钟/功耗上限参照。
- 源码定位（本次改动/分析涉及）：`Built-inPlugins/neo-bpsys-wpf.Helix3D/Controls/HelixSceneView.xaml.cs`、`Views/Helix3DFrontWindow.xaml.cs`、`Views/Helix3DEditorWindow.xaml.cs`、`Controls/SceneRenderer.cs`（审查，未改）、`Models.cs`（画质档位、MaxFps 定义）。

---

## 9. 风险与回归说明

### 9.1 本次代码改动

- **帧调度（优化 1）**
  - 风险点：反射绑定 `HelixViewport` 私有 `OnCompositionRendering`（HelixToolkit.Nex.Wpf 1.5.0）——库升级若方法改名/签名变化会失效；实现已做反射失败回退（记录诊断、保留原行为），但升级时须重新验证帧率上限。反射拿不到字段时不应崩溃（`try/catch` 包裹，`Detach` 幂等）。
  - 行为变化：`MaxFps` 现在真实生效；默认 60 意味着在 GPU 成本较低的场景（如基座预览、其他包）不再以显示器刷新率渲染，输出帧率上限 60。前台窗口若被声明为 OBS 捕获源，OBS 看到的是按上限节拍更新的 WPF 画面（与设置语义一致）；需要注意同步容差 10% 使实际节奏可在 0.9–1.0 目标间隔间浮动（对 60 目标即约 60–66.7 Hz 上限），未做固定相位/垂直同步对齐。
  - 尺寸变化/会话重建：视图在 `EnsureInitialized` 与 `Loaded` 时安装、`Unloaded/Dispose` 卸载；`RenderingTime` 去重避免同一组合帧重复渲染。参考库内部每次 `OnCompositionRendering` 都触发 `EnsureSize`，帧调度不改该路径；未观察到尺寸变化期间异常。
  - 未验证项：本次没有对编辑器 UI 实际修改 MaxFps 做端到端操作测试（`Saved` 路径仅代码审阅）；没有对遮挡/最小化窗口捕获场景做长时间测试。
- **定时器门控（优化 2）**：仅影响 `IsInteractive=false` 的非交互视图；交互视图默认 `true` 行为不变。`IsInteractive` setter 现在会同步启停定时器（若构造后属性变化）。无画质/相机行为变化。
- **设置同步（优化 3）**：窗口关闭后已退订 `Saved`；更新经 `Dispatcher.BeginInvoke`，避免跨线程访问；`Saved` 事件若在窗口关闭过程中触发，有 `_closed`/`IsLoaded` 保护。两个窗口独立，无共享状态冲突。

### 9.2 未改动但需要说明的现状风险

- **每帧全同步与单帧在飞**（`MaxFrameInFlight=1` + `OnRender` 的 `WaitForIdle`）是帧时间/尖峰的结构性根源，但改动需修改库内部/渲染循环，存在资源生命周期风险（`NexShaderGraphPass` 延迟释放依赖序列化提交）；本次未动，后续需专门设计与验证。
- **GPU 低时钟状态**：同一程序在相同配置下时钟可在 ~0.9 GHz 与 2.2–2.4 GHz 之间切换（早期 boost 窗口 FPS 85–94），验收结果对时钟状态敏感；本机无法通过插件保证时钟。复现时若时钟处于高态，数值会明显高于本报告（GPU 仍接近满载时约 85–94 FPS、GPU 90–97%），结论（GPU<50% 未达成）不变；若需要“同比较”，应在同一连续时段内采集基线与优化后并记录 SM 时钟（本报告已给出时钟归一化比值）。
- **测量口径缺口**：基线缺少逐线程 CPU（`proc.csv` 的 cpu 列编码损坏），只能对比进程/线程/工作集形态；基线 `frames.csv` 无 submit/prev/gc 列。若需更严格的线程 CPU 对比，建议用相同 `thread_sampler.ps1` 在同一时段重测基线。
- **系统噪声**：GPU 利用率/显存为整卡采样，后台程序（浏览器等）会占用显存/少量 GPU；三次运行显存均值差 ~2%，不能作为优化效果归因。GPU 采样约 259ms 一次（受 PowerShell 启动开销影响），峰值可能低于真实瞬时峰值；如需精确峰值需 GPU 侧硬件计数/更快采样。
- **基准代表性**：基准复刻前台渲染路径但不含实际 OBS 捕获负载、窗口遮挡、其他插件 UI；实际直播场景的呈现时序可能不同（尤其周期尖峰的频率/DWM 行为）。1% low 尖峰与 WPF/DWM 相关（推测未最终证实），未在实际 OBS 捕获下复测。
- **保留的测试/证据文件**：仓库新增 `docs/reports/evidence/helix3d-perf-2027-01-01/`（数据、脚本、harness 源码、冻结配置；不含模型库大文件）与本报告。`build/perf-helix3d/` 为本地临时构建/运行目录（未纳入 git）；如不需要可整体删除。
- **代码范围**：仅 3 个插件 UI/视图文件改动（合计 +139/−2 行）；`HelixSceneView.xaml.cs` +115/−2 行，diff --check 通过；未修改 `SceneRenderer.cs`、画质设置模型、资源和序列化；`git status` 中未提交（用户未要求提交）。

### 9.3 回归建议

- 回归：前台输出窗口角色切换（4 求生者+监管者，未选中→切换）、场景切换、窗口尺寸变化/最小化恢复、编辑器交互（旋转/选择/叠加层仍按 33ms 工作）、设置页修改 MaxFps 立即生效、OBS 捕获前台输出（背景/遮挡/多屏）。
- 升级 HelixToolkit.Nex 时验证帧调度反射是否仍有效（失败时回退不影响其它功能）。
- 性能回归：以 `evidence/harness` 与 `analyze.py` 复测，并按 SM 时钟归一化比较；GPU 低时钟状态下不要直接比较绝对 FPS。

---

## 10. 证据文件索引（`docs/reports/evidence/helix3d-perf-2027-01-01/`）

| 路径 | 内容 |
| --- | --- |
| `baseline/` | 优化前 60s 运行：`results.json`、`frames.csv`、`gpu.csv`、`proc.csv`、`console.txt`、`harness.log`（测量窗口 10:56:55.277–10:57:55.291Z） |
| `optimized/` | 优化后 60s 运行（60b）：同上 + `threads.csv`（12:03:06.045–12:04:06.055Z） |
| `optimized-repeat/` | 优化后重复 60s 运行（60c）：同上（12:07:18.414–12:08:18.438Z） |
| `cap30-validation/` | 30fps 帧率上限功能验证（15s，`results.json`/`frames.csv`/`summary.json`） |
| `diag-variants.json` | 诊断变体汇总（25s 各变体 avgFps，非验收） |
| `diagnostics/` | 补充诊断证据：`nosample-results.json`/`nosample-frames.csv`（无 GPU 采样运行）、`noeffect-results.json`、`topmost-results.json`/`topmost2-results.json`（合成路径/宿主效果试验）、`furmark.txt`/`furmark_small.txt`（硬件参照） |
| `config/settings.json` | 冻结基准配置（Ultra/P1440/MaxFps 60） |
| `package-aca2a442f36b41f7a721c4696114c098.bp3d.json` | 基准包快照（场景实体/镜头/灯光/特效） |
| `harness/Program.cs`、`harness/Helix3DBench.csproj` | 基准程序源码（复现用） |
| `scripts/run_once.py`、`diag.py`、`sample.ps1`、`thread_sampler.ps1`、`psample.ps1` | 运行与采样脚本 |
| `scripts/analyze.py`、`metrics.json` | 统计脚本与从原始文件推导的汇总指标 |
| `environment.txt` | 环境快照（硬件/软件/仓库状态） |

### 10.1 相关命令与证据对应

- 基线运行：命令同 8.3，`outDir=runs/baseline`，harness 来自改动前构建，`HELIX3D_MAX_FPS` 未设置（配置 60）；`proc.csv` 由进程采样脚本以约 220 ms 间隔采集。
- 优化后运行：`outDir=runs/optimized60b`（证据中 `optimized/`），`HELIX3D_MAX_FPS=60`，`sample.ps1` + `thread_sampler.ps1`；重复 `optimized60c` 同法。
- 分析：`python scripts/analyze.py .` → `metrics.json`（本报告第 6 节数字均来自该文件或直接来自各 run 的 `results.json`）。

---

### 附：术语

- **1% low FPS**：本报告采用最差 1% 帧（round-to-even，23 帧；重复运行 21 帧）平均帧时间的倒数。与“第 99 百分位帧时间”含义接近但非严格相等。
- **GPU 利用率**：`nvidia-smi utilization.gpu`（采样周期内 GPU 活跃时间占比），设备级。
- **显存稳定值**：测量窗口最后 30 个 nvidia-smi 样本的均值；**峰值**为窗口样本最大值。
- **画质档位**：`Ultra`，设置页中文「超高」（用户称“极高画质”）；本报告未降低该档任何参数/分辨率/超采样。

---

## 11. 追加修复与验证（2027-01-02，应用户追加反馈）

用户追加反馈：① 前台3D窗口 1080p 实测 GPU 功耗约 60 W、频率约 2280 MHz、利用率 30–50% 波动，但出现掉帧；② 切换3D前台窗口分辨率无法立即生效；③ 为前台3D窗口增加调试模式开关（默认关闭），开启时显示实时 FPS、内存、GPU 占用等信息；④ 检查是否剔除视野外模型，若无则启用。

### 11.1 优化 4：修复帧率上限导致 WPF 渲染循环停发（掉帧根因）

| 项 | 内容 |
| --- | --- |
| 问题描述 | 上一轮「优化 1」的帧调度在被节流的合成帧直接不转发原始回调。`HelixViewport` 只在原始 `OnCompositionRendering` 内调用 `Viewport.InvalidateVisual()`；跳过转发后 WPF 没有新的脏区，`CompositionTarget.Rendering` 事件随之停发或大幅降频，帧间隔跳到 31/45 ms 级别（约 2–3 个 60 Hz 周期）后再恢复，表现为**GPU 未饱和却周期性掉帧**。这与用户 1080p（GPU 30–50%）观测一致。 |
| 证据/定位依据 | 反编译 `HelixToolkit.Nex.Wpf` 1.5.0：`OnCompositionRendering` → `Render()` → `InvalidateVisual()`；修复前同配置运行 `tiny720`（Ultra/P720/上限 60）：avgFps 54.44、P99 37.36 ms、max 44.28 ms；修复后 `tiny720-60b`（同配置）：avgFps 59.83、P99 19.25 ms、max 30.57 ms。另用空白 WPF 探针确认本机 240 Hz 合成器下 Rendering 事件正常（~239 次/秒，平均 4.18 ms），排除显示器刷新率问题。 |
| 修改的文件/参数 | `Built-inPlugins/neo-bpsys-wpf.Helix3D/Controls/HelixSceneView.xaml.cs`（`OnPacedCompositionRendering`）：节流命中时调用 `Viewport.InvalidateVisual()` 后返回，保持 WPF 渲染循环；节拍算法改为 `_lastPacedFrameTimestamp` + `interval = Stopwatch.Frequency / MaxFps`、`tolerance = max(Frequency * 1 ms, interval / 10)`，仅当 `now - last >= interval - tolerance` 时转发原始回调。删除临时计数字段。 |
| 优化方案 | 被节流的合成帧只呈现上一帧（重呈现）并保持渲染循环存活，不重绘 3D；达到间隔时才转发给 `HelixViewport` 完成真实渲染。未改变上游会话/引擎/故障恢复流程。 |
| 影响范围 | 所有 `HelixSceneView`（前台输出、编辑器预览、基准 harness）。画质、分辨率、相机、场景与后处理均无变化。`MaxFps<=0`（不限制）行为不变。 |
| 优化前后量化数据 | 同配置 Ultra/P720/上限 60（`tiny720` → `tiny720-60b`，WARM 8 s / MEAS 25 s）：avgFps **54.44 → 59.83**；1% low **24.63 → 46.76**；P95 帧时间 **32.86 → 17.41 ms**；P99 **37.36 → 19.25 ms**；均值 **18.36 → 16.71 ms**；最大 **44.28 → 30.57 ms**。不节流对照 `tiny720-0`：avgFps 82.13、P99 27.17 ms（上限 60 现在确实生效）。等效中低负载对照 `light2-720-60`（Ultra 档构图但 baseonly + RenderScale 0.25，GPU 均值 43.7%、780 MHz、18.8 W）：avgFps 59.77、1% low 46.47、P50 16.67 ms、P95 17.15 ms、P99 20.69 ms、max 24.79 ms；不节流 `light2-720-0`：235.07 fps（240 Hz 合成器下上限 60 生效）。1080p/Ultra 低时钟 GPU-bound 对照 `f1080-60b`：avgFps 50.57、P99 43.03 ms、GPU 95.5%（受本机 GPU 低时钟限制，非节流问题）。 |
| 提升百分比 | 相对修复前：平均 FPS **+9.90%**；1% low **+89.85%**；P95 **−47.02%**；P99 **−48.48%**；均值 **−9.0%**；最大帧时间 **−30.9%**。 |
| 是否可能引入副作用 | 低：被节流帧做一次 `InvalidateVisual` 呈现，属预期且开销远小于重绘 3D；反射接管私有 `OnCompositionRendering` 的库升级风险同优化 1（失败自动回退原行为）。残余约 1% 帧 >18.5 ms（`light2-720-60` 的 716 帧中 10 帧，最大 24.8 ms），来自 WPF/DWM 合成 tick 偶发丢失（空白探针也有 4.18→33 ms 的偶发间隔），非本逻辑失控；`light2-720-0` 的 P99 7.94 ms 亦说明未节流时合成器本身存在偶发长 tick。 |

### 11.2 优化 5：分辨率与调试开关设置保存即时生效

| 项 | 内容 |
| --- | --- |
| 问题描述 | 前台窗口只在 `OnLoaded`/`OnDpiChanged`/包切换时调用 `ApplyResolution()`；设置保存事件 `Saved` 原先只同步 `MaxFps`，修改分辨率后必须重开窗口才生效。 |
| 证据/定位依据 | `Helix3DFrontWindow.xaml.cs` 的 `OnSettingsSaved` 仅赋值 `Scene.MaxFps`；`ApplyResolution()` 读取 `_settings.Settings.GetResolution()` 与 `_graphics.RenderScale` 并设置窗口 DIP 尺寸与 `ResolutionRoot` 尺寸。 |
| 修改的文件/参数 | `Views/Helix3DFrontWindow.xaml.cs`：新增 `_resolutionApplied/_appliedPixelWidth/_appliedPixelHeight/_appliedRenderScale` 记录；`OnSettingsSaved` 中比较 `GetResolution()` 与应用值，变化时调用 `ApplyResolution()`；同时下发 `Scene.MaxFps` 与 `Scene.ShowDebugOverlay`。 |
| 优化方案 | 复用现有 `Saved` 事件在 Dispatcher 上即时应用分辨率（改变窗口大小与 `ResolutionRoot`，触发 `HelixViewport` 会话尺寸重建）。 |
| 影响范围 | 前台 3D 窗口。其他渲染项（画质/抗锯齿/阴影/SSAO/辉光/RenderScale）仍按页面提示在重开窗口后生效（`_graphics` 仅在加载/包切换时克隆）。 |
| 优化前后量化数据 | 非性能指标，属功能修复。逻辑测试（`evidence/helix3d-perf-2027-01-02/scripts/LogicTest.cs`，创建 `Helix3DFrontWindow` 并触发 `Saved`）：初始 P1080、DPI 1.5 → 窗口 1280×720 DIP、`ResolutionRoot` 1920×1080；改为 P1440 + `DebugMode=true` + `MaxFps=30` 保存后 → 1706.67×960 DIP、`ResolutionRoot` 2560×1440（默认 RenderScale=1；生产 Ultra 1.25 时相应为 3200×1800）、`Scene.MaxFps=30`、`ShowDebugOverlay=true`；重复保存无变化。未在真实主程序界面中人工点击验证（同一代码路径）。 |
| 提升百分比 | 不适用（功能修复）；分辨率切换无需重开窗口。 |
| 是否可能引入副作用 | 低：`ApplyResolution()` 改变窗口尺寸会触发 `HelixViewport` 会话重建（原有 resize 路径）；`_closed` 保护与事件退订已保留。 |

### 11.3 优化 6：前台调试信息开关与实时浮层（默认关闭）

| 项 | 内容 |
| --- | --- |
| 问题描述 | 需要可开关的调试模式，开启后在前台窗口显示实时 FPS、帧时间、内存、GPU/CPU 占用等；默认关闭、不影响正常渲染。 |
| 修改的文件/参数 | `Models.cs`：`Helix3DSettings.DebugMode`（默认 false）；`Views/Helix3DPage.xaml(.cs)`：新增“前台调试信息”CheckBox，读写 `DebugMode`，保存提示更新为“分辨率、帧率上限与调试信息立即生效”；`Views/Helix3DFrontWindow.xaml.cs`：构造与 `Saved` 时设置 `Scene.ShowDebugOverlay`；`Controls/HelixSceneView.xaml`：新增左上角 `DebugPanel`/`DebugText`（半透明、`IsHitTestVisible=false`、默认 Collapsed）；`Controls/HelixSceneView.xaml.cs`：新增 `ShowDebugOverlay` 属性、500 ms Background `DispatcherTimer`、`Viewport.BeforeRender` 帧计数、`RenderContext.Statistics.DrawCalls`、`Process` 内存/CPU、`PerformanceCounter("GPU Engine","Utilization Percentage", pid_* 实例)` 的 GPU 占用采样（实例列表每 2 s 刷新；采样失败时显示“—”并停用该指标，不影响渲染与其他指标）。 |
| 优化方案 | 仅当 `ShowDebugOverlay && IsLoaded` 时启动 500 ms 定时器；UI 线程只计算 FPS/帧时间并刷新文本，进程内存/CPU 与 GPU 计数器采样在后台 `Task` 中串行执行（结果经 `Interlocked` 缓存，不阻塞 UI）；关闭时停止定时器并释放计数器；浮层不参与命中测试与布局。 |
| 影响范围 | 仅前台 3D 窗口调试显示；默认关闭时仅保留一个空的 `BeforeRender` 委托，无定时器开销。 |
| 优化前后量化数据 | 1080p 运行截图（`evidence/helix3d-perf-2027-01-02/overlay-1080p.png`）：`FPS 53.6  帧时间 18.7 ms  Draw Call 276 / GPU 32%  CPU 8.8%  内存 478 MB`。**调试浮层本身的开销验证**：初版在 UI 线程直接采样 `PerformanceCounter("GPU Engine")`，在 `overlaycheck`（Ultra/P720/上限 60）中每 ~555 ms 引入一次 ~70 ms 长帧（P99 72.58 ms、max 84.18 ms），已重构为后台采样；重构后轻载对照 `light2-720-60-overlay` / `overlay2`（GPU ~45%）：avgFps 59.46 / 59.73、P99 20.74 / 20.78 ms、max 50.19（首跑一次性 2 帧，未复现）/ 22.47 ms，不再出现与 500 ms 定时器同步的周期长帧。 |
| 提升百分比 | 不适用（功能项）；无画质/性能目标影响。 |
| 是否可能引入副作用 | 低：`PerformanceCounter("GPU Engine")` 依赖 Windows GPU 计数器（缺失时自动隐藏 GPU 指标）；采样异常被捕获；不影响渲染失败恢复路径。 |

### 11.4 核查 7：视野外模型视锥剔除——默认已启用，无需修改

| 项 | 内容 |
| --- | --- |
| 问题描述 | 需确认视野外模型是否被剔除渲染，没有则启用。 |
| 证据/定位依据 | 反编译 `HelixToolkit.Nex`：`EngineBuilder.AddSelectedNodes` 无条件加入 `FrustumCullNode`（`RenderNode.Enabled` 默认 true，`OnRender` 设置 `cullView.CullingEnabled = Enabled`，`MinScreenSize=0.002`，`GpuCuller` 使用 GPU compute 对 mesh/line/point draw stream 剔除）；`ShadowMapNode` 另对级联视锥剔除。插件 `SceneRenderer.Initialize` 使用 `EngineBuilder.Create(_context).WithDefaultNodes().WithShadowMap()...`，全插件无禁用该节点的代码。 |
| 运行时验证 | 1080p/Ultra/上限 60：正常视角 `cull-normal` GPU 均值 91.0%、功耗 42.8 W；相机转向场景外（harness `HELIX3D_LOOKAWAY=1`，相机目标 (1.9, 2.05, -40)）`cull-lookaway` GPU 均值 27.8%、峰值 33%、功耗 21.7 W。`DrawCalls` 统计两者均 276 不变（该计数为 CPU 提交统计，不反映 GPU 剔除后的实际绘制）。 |
| 结论 | 视野外模型已由默认 GPU 视锥剔除排除，无需改动。未改动任何剔除参数（保持原行为与画质一致）。 |
| 是否可能引入副作用 | 无（未修改代码）。 |

### 11.5 对原验收目标的结论影响

- Ultra/2560×1440 的三项硬指标（GPU 均值 <50%、平均 FPS≥60、1% low≥50）**不因本次修复而改变**：本机当前 GPU 在该配置下仍受外部低时钟（约 0.8 GHz）限制而 GPU-bound（上一轮优化后 60s：38.28 fps / GPU 93.4%；本轮 1080p/Ultra 复核 `f1080-60b`：50.57 fps / GPU 95.5%）。第 7 节的未达标说明（GPU 时钟低档、每帧全同步/单帧在飞等结构性原因、已尝试方案与后续方向）继续有效。
- 本次修复解决的是「GPU 利用率未饱和/中低负载时，设置 60 FPS 上限反而掉帧」的问题：等效中低负载（`light2-720`，GPU 43.7%）下由修复前的周期性长帧变为 59.77 fps / P99 20.69 ms；用户报告的 1080p、GPU 30–50%、2280 MHz 场景即属此类。

### 11.6 追加证据与复现

- 证据目录：`docs/reports/evidence/helix3d-perf-2027-01-02/`（新增）。
  - `runs/{tiny720, tiny720-0, tiny720-60b, light2-720-60, light2-720-0, light2-720-60-overlay, light2-720-60-overlay2, overlaycheck, f1080-60b, cull-normal, cull-lookaway}/`：`results.json`、`frames.csv`、`summary.json`、`console.txt`、`harness.log`、`err.txt`。
  - `scripts/diag_light.py`（轻载/剔除变体运行，`python build/perf-helix3d/diag_light.py <name> <config> <res> <maxFps>`）、`scripts/LogicTest.cs`（前台窗口分辨率/调试/帧率同步逻辑测试）、`scripts/harness-Program.cs`（本轮 harness 源码，支持 `HELIX3D_BENCH_RES` / `HELIX3D_LOOKAWAY` / `HELIX3D_MAX_FPS` 等环境变量）、`config/light2-settings.json`。
- 复现（在仓库根目录）：
  - Ultra/P720/上限 60：`HELIX3D_BENCH_RES=720 HELIX3D_DIAG=1 HELIX3D_TOPMOST=1 WARM=8 MEAS=25 python build/perf-helix3d/run_once.py tiny720 60`（修复前 = 上一轮优化 1 的版本，即节流命中时直接返回、未调用 `Viewport.InvalidateVisual()` 的旧实现）。
  - 轻载等效（GPU ~44%）：`python build/perf-helix3d/diag_light.py light2-720-60 light2 720 60` 与 `... light2 720 0`（不限制对照）。
  - 剔除对照：`WARM=5 MEAS=10` 运行 harness，`HELIX3D_BENCH_RES=1080`，分别不设置/设置 `HELIX3D_LOOKAWAY=1`。
  - 构建：`dotnet build Built-inPlugins/neo-bpsys-wpf.Helix3D/neo-bpsys-wpf.Helix3D.csproj -c Release -p:Platform=x64`；`dotnet build build/perf-helix3d/harness/Helix3DBench.csproj -c Release -p:Platform=x64`。
- 本轮（两轮累计）生产代码改动文件：`HelixSceneView.xaml(.cs)`、`Models.cs`、`Helix3DFrontWindow.xaml.cs`、`Helix3DEditorWindow.xaml.cs`、`Helix3DPage.xaml(.cs)`，共 7 文件；相对基线提交 `4ba4f75f` 累计 +350/−4 行（含上一轮 3 项优化）。未修改 `SceneRenderer.cs`、画质档位映射、分辨率/场景/资源逻辑；未提交 git。
