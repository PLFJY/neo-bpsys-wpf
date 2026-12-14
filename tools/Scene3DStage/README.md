# The Mourning Theatre — neo-bpsys 默认 3D 赛事舞台

《The Mourning Theatre / 哀悼剧院》是 `neo-bpsys-wpf` 的内置默认 3D 舞台。
它用哥特式尖拱、维多利亚木作、低饱和墨绿墙面、暗红丝绒、旧黄铜与冷暖对置的舞台光，
构成一个适合第五人格赛事直播的庄园剧场。场景只提供舞台、灯光氛围与构图标记，
角色模型在运行时由软件动态加载。

本目录包含原始的可编辑工程、程序化建模/贴图脚本与静态预览；实际运行资源位于：

```text
neo-bpsys-wpf/Resources/Scene3D/DefaultStage/scene.glb
```

## 预览

Blender 舞台全景（灰色人形为构图参照）：

![Wide preview](previews/preview_wide.jpg)

建筑细节：

![Architecture preview](previews/preview_architecture.jpg)

Three.js 运行时验证截图（相同 Three.js 版本、ACES 色调映射、软件默认环境灯光；
灰色人形为网页 QA 临时参照，不包含在 GLB 中）：

![Three.js runtime preview](previews/runtime_threejs.jpg)

其他机位：[舞台三分之四视角](previews/preview_threequarter.jpg) ·
[监管者高台特写](previews/preview_hunter.jpg)

实际 `Scene3DHost /scene3d/output` 输出（应用内嵌贴图加载修复后）：

![Actual app output](previews/runtime_app_output.jpg)

## 美术与空间设计

- **视觉概念**：荒废庄园中的私人剧场。中央尖拱玫瑰窗作为主背景，两侧双尖拱窗、
  簇柱、铁艺吊灯、悬挂旗帜与高背座椅形成纵深和对称轴线。
- **前景**：象牙色木镶板舞池、深色胡桃木拼花舞台、黄铜星盘镶嵌；左侧庄园落地钟，
  右侧石座与渡鸦鸟笼，前缘有绒毯与铁艺烛台。
- **中景**：四名求生者围绕中央黄铜星盘依次站位，监管者站在右侧高台上、
  身后是高背王座。角色之间保留独立特写和环视所需的空间。
- **背景**：三组彩色玻璃尖窗、带石质窗棂的玫瑰窗、壁柱与墙裙、墨绿锦缎墙、
  两幅庄园先祖画像、暖金烛火和冷蓝窗光。
- **摄影机空间**：舞台前缘至前景留出约 8–14 米纵深，左右两侧无遮挡，可执行低角度
  横移、推拉、升降、环绕和人物特写。默认摄影机朝向为舞台中心偏右的阵容焦点。

## 标记与站位

GLB 保留所有标记节点，节点采用 glTF 的 Y-up 右手坐标：

| 节点 | glTF 世界坐标 (x, y, z) | 用途 |
| --- | --- | --- |
| `_SURVIVOR_1` | `-3.45, 0.505, -0.55` | 求生者 1 脚底 |
| `_SURVIVOR_2` | `-1.15, 0.505, -0.55` | 求生者 2 脚底 |
| `_SURVIVOR_3` | `1.15, 0.505, -0.55` | 求生者 3 脚底 |
| `_SURVIVOR_4` | `3.45, 0.505, -0.55` | 求生者 4 脚底 |
| `_HUNTER` | `6.12, 1.06, 0.22` | 监管者脚底，位于高台 |
| `_CAMERA_INITIAL` | `0.95, 6.20, -13.30` | 默认机位（默认水平 FOV 60°） |
| `_CAMERA_TARGET` | `0.95, 2.75, -0.10` | 默认构图焦点 |

求生者朝向观众；监管者向舞台中心偏转 12°。程序首次加载时按既有逻辑读取这些锚点。
如果本机已有自定义 `character_calibration.json`，请按软件既有规则使用站位重置，
不要把旧舞台的校准数据直接套用到新舞台。

> 预览图中的灰色人形仅为构图和尺度参照，不属于 `scene.blend` / `scene.glb`。

## 资源预算

| 项目 | 结果 |
| --- | --- |
| GLB 体积 | 约 **5.39 MiB** |
| 三角面 | **79,569** |
| 材质 | **19** |
| 网格对象 | 29 |
| 主贴图 | 1024 × 1024；黄铜、铁艺、烛台等 256–512 |
| 法线贴图 | 512–1024，按材质细节分配 |
| 烘焙 AO 图集 | 2048 × 2048，单张共享，第二套 UV |
| 角色 / 摄影机标记 | 7 个 Empty 节点，全部保留 |
| 纹理 | 全部内嵌，无外部 URI |
| 压缩 | glTF `KHR_draco_mesh_compression` |

运行时资源不依赖外部纹理或外部 buffer。材质全部为 glTF 2.0 PBR：
`baseColor`、`normal`、`metallic/roughness`、`occlusion`、`emissive`；
没有依赖 Blender 特有节点的复杂 shader。

舞台石作、木作、锦缎、丝绒、拼花、黄铜与窗玻璃的纹理均由脚本程序化生成；
建筑细节、裂纹、铅条、木纹与 AO 都直接烘焙/绘制到贴图中。AO 图集按对象分格，
通过第二套 UV（`TEXCOORD_1`）作为 `occlusionTexture` 写入 GLB。

## 如果看起来全是灰白

- **打开 `scene.blend` 时**：文件已把 Layout / Modeling 视口设为 Material Preview。
  如果手动切回 Solid，Blender 不会显示贴图，只会显示材质视图颜色；按
  `Z → M`（或 `Z → Material Preview`）即可看到完整着色。
- **打开 `scene.glb` 时**：GLB 使用 `KHR_draco_mesh_compression`。请使用支持
  Draco 的查看器；本项目自带的 Three.js 渲染器已支持并验证通过。
- GLB 重新导入 Blender 4.5 后检测到 **29 个网格、19 个材质、27 张内嵌图片**，
  所有基础色/法线/AO/发光贴图均存在，不是白模。

### 应用侧内嵌贴图的 CSP 修复

应用内曾出现“舞台加载但全白”。实际原因是 Scene3D Host 的
`Content-Security-Policy` 只允许了 `img-src ... blob:`，而 Three.js
`ImageBitmapLoader` 使用 `fetch(blobUrl)` 加载 GLB 内嵌贴图，受
`connect-src` 限制；原来的 `connect-src 'self'` 拦截了所有内嵌贴图。
现在已加入 `connect-src 'self' blob: data:`，并在真实的
`http://127.0.0.1:19528/scene3d/output` 页面验证：控制台无贴图错误，舞台正常着色。

## 重建

需要 Blender **4.5 LTS** 与用于贴图生成的 Python 3 + Pillow + NumPy。

```powershell
# 1. 生成程序化贴图
python tools/Scene3DStage/generate_textures.py --out artifacts/3d-stage/textures

# 2. 建模、AO 烘焙、GLB 导出
blender -b --factory-startup --python tools/Scene3DStage/build_stage.py -- `
  --textures artifacts/3d-stage/textures `
  --out artifacts/3d-stage/output `
  --preview artifacts/3d-stage/previews `
  --render none --bake-samples 24

# 3. 结构、标记、材质和预算校验
python tools/Scene3DStage/validate_glb.py artifacts/3d-stage/output/scene.glb `
  --report artifacts/3d-stage/output/glb_validation.json

# 4. 可选：从最终 .blend 渲染演示图；预览人形只存在于临时渲染集合
blender -b artifacts/3d-stage/output/scene.blend `
  --python tools/Scene3DStage/render_previews.py -- `
  --preview artifacts/3d-stage/previews --mode final --samples 64
```

把校验通过的 `scene.glb` 复制到 `neo-bpsys-wpf/Resources/Scene3D/DefaultStage/scene.glb`
即可作为发行包内置舞台。`scene.blend` 保留在 `tools/Scene3DStage/`，是可继续编辑的源工程。

## 第三方资源与授权

- **未导入任何第三方图片、模型、字体或贴图。** 所有建筑、家具、纹章、窗玻璃、
  画像、钟面、星盘与纹理均由本目录脚本原创生成。
- **Blender** 4.5.3 LTS 仅作为建模/烘焙工具使用；Blender 本身是 GPL 软件，
  但不改变本场景输出资产的授权方式。
- 本舞台作为 `neo-bpsys-wpf` 项目资产，遵循仓库的 **GPL-3.0** 许可。
- 氛围与美术方向参考（仅作研究，未复制素材）：
  - [第五人格庄园主题舞美创意](https://www.xiaohongshu.com/discovery/item/6a1e750a000000002101bd30)
  - [《欧利蒂丝庄园调查报告》艺术设定集介绍](https://www.toutiao.com/article/6886259471207629323/)
  - [Gothic Winter Stage 氛围参考](https://stockcake.com/i/gothic-winter-stage_4081349_1762041)

《第五人格》及相关名称、角色与视觉元素的权利归其权利人所有。本项目是社区赛事工具，
本舞台是独立创作的哥特式剧院场景，不包含游戏官方模型、贴图或标识。

## 复现性与验证记录

- 贴图生成器：`generate_textures.py`
- 场景构建/AO 烘焙/导出：`build_stage.py`
- GLB 结构校验：`validate_glb.py`
- 预览渲染：`render_previews.py`
- 校验结果：无外部 buffer/image、7 个必需标记齐全、相机朝向对齐、AO 使用 UV1、
  Draco 压缩成功、三角面/材质/体积均在目标预算内。
