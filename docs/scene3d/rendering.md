# Scene3D 渲染环境设置

本文中的宿主集成描述适用于保留的 V3 实现。当前 V4 主程序接入范围见[模块总览](../architecture/module-overview.md)。

Scene3D 将场景美术设置按场景身份保存在 `SceneConfigurations/<scene-id>/rendering.json`。自定义整体环境预设保存到同目录的 `environment_presets.json`，最多 32 个；其契约见 [environment-presets-v1.schema.json](environment-presets-v1.schema.json)。未带渲染文件的旧场景继续使用旧版灯光倍率、ACES Filmic 和不启用阴影的画面。渲染质量属于设备端配置，不写入场景配置或环境预设。

配置模型及 JSON Schema：[`Scene3DRenderSettings.cs`](../../neo-bpsys-wpf.Core/Models/Scene3D/Scene3DRenderSettings.cs)、[rendering-settings-v1.schema.json](rendering-settings-v1.schema.json)。坐标使用 Three.js 右手 Y-up 世界坐标；位置和目标单位为场景单位，Spot 角度用度，色彩使用 sRGB 十六进制（Hemisphere 另存 `groundColor`），光源强度遵循 Three.js 对应光源类型的强度语义。

工作台“导入环境配置 / 导出环境配置”使用版本 1 `environment.json`。字段契约见 [environment-package-v1.schema.json](environment-package-v1.schema.json)，内容组合渲染配置、旧式灯光倍率与天空选项。导出天空资源会复制到同级随机命名的 `<文件名>.assets-<标识>/` 目录，JSON 使用正斜线相对路径；渲染质量不导出。导入只接受版本 1、相对资源路径及限定大小的本地资源，并经现有图片、HDR、立方体天空校验后复制到应用的天空资源目录。导入结果遵循工作台当前草稿和应用/取消机制。导入 GLB/PMX 时会发现源目录中的 `environment.json` 并询问是否应用。

支持 `Auto`、`Custom`、`Native` 与 `Mixed` 光照模式。Auto 在场景含有效 GLB 灯光时使用 Native，否则使用软件默认光源；手动选择的三种模式会按场景持久化。可配置环境光、半球光、方向光、点光源和聚光灯。预览端按节点层级路径、节点名、同级序号和光源类型生成原生灯稳定 ID，并向 Host 反馈原生光源列表。用户可在工作台改启用状态、颜色、强度、位置、目标、作用距离、衰减、聚光参数及阴影，覆盖保存在 `nativeLightOverrides` 中而不改写 GLB；“恢复全部原生参数”会移除所有覆盖。Custom 模式隐藏原生灯；自定义灯通过独立配置创建。

工作台提供六套整体环境预设和五套单独布光预设。整体预设组合自定义灯光、曝光、色调映射、雾、Bloom、色彩调整及阴影，并按当前环境草稿的应用/取消机制提交。原生灯列表支持逐灯恢复，也保留恢复全部的操作。

阴影使用 WebGLRenderer 的 PCF soft shadow map。分辨率由配置档位选择，并受 GPU 最大纹理尺寸限制。可分别配置 bias、normal bias、软阴影半径、强度和方向光覆盖边长；方向灯与软件聚光灯使用所选软阴影设置。场景几何、角色与软件方向灯/聚光灯可参与阴影。天气雾密度会叠加到场景雾：指数雾密度相加，线性雾保持范围并按天气密度缩短结束距离；天气状态不改写保存的基础雾参数。

GTAO、景深、Bloom、色彩调整或暗角启用时使用官方 EffectComposer；顺序为 RenderPass、GTAOPass、BokehPass、UnrealBloomPass、色彩 ShaderPass 和 OutputPass。GTAO、Bloom、色彩分级在透明背景下仍可用；为避免 BokehPass 把透明区域合成为不透明颜色，透明背景模式会停用景深。全部效果关闭时保留直接 WebGLRenderer 渲染路径。渲染目标使用 RGBA 半浮点线性空间，由末尾 OutputPass 执行色调映射和输出颜色空间转换。

GTAO 与景深可独立启用；景深支持手动距离、镜头目标、阵容中心、角色槽位和自定义点。自动焦点按当前摄像机空间深度计算并阻尼跟随。镜头覆盖可继承、关闭、自动对焦或固定为手动焦点。预览编辑时景深关闭，辅助对象通过独立图层在后处理中重绘，保持清晰。GTAO 半径和混合强度可通过配置接口设置。色彩分级还支持色调环绕偏移；暗角支持强度、范围和边缘柔和度。

预览、输出质量档位独立保存在客户端设备配置中。Performance 关闭阴影及 GTAO/Bloom/景深；Balanced 限制阴影贴图至 1024、同时最多一盏阴影灯，AO 与景深关闭；Quality 使用最高 2048 阴影、两盏阴影灯及较低采样 AO；Extreme 可使用 4096 阴影、四盏阴影灯、高采样 AO，并允许点光源阴影。Custom 档可分别配置阴影尺寸和光源上限、AO 与降噪采样、后处理比例以及 Bloom/景深/点光源阴影开关；实际阴影尺寸仍受 GPU 纹理上限约束。像素比例与帧率可独立输入，编辑后会切换到 Custom。场景提出启用的效果保存在美术设置中，档位只限制其实际生效状态；工作台会显示预览端报告的实际像素比、阴影尺寸、GPU 纹理上限及受限效果。基础场景保持完整输出像素比，AO、景深及 Bloom 的内部缓冲区按档位降采样。BokehPass 的采样核固定，景深质量随内部渲染比例调整。HDR 目标格式不受支持时回退到直接渲染，并在工作台显示状态。

方向光阴影范围可自动跟随已加载角色阵容中心，也可改用手动 XYZ 中心。自动中心按阴影纹素对齐，减少角色移动时的阴影游动；近、远裁剪距离及覆盖边长可在高级设置调整。性能档完全停用阴影，其他档位按可用光源数量限制实时阴影；点光源阴影仅在 Extreme 和 Custom 档开放。

单场景 `rendering.json` 不包含文件引用。便携环境包的资源路径必须相对其 JSON 文件，路径穿越、绝对路径、网络 URL、链接文件及超限资源会被拒绝；导入资源通过现有天空资源服务复制并托管。包引用的可选图片、HDR 或立方体天空资源缺失时，对应天空效果回退到纯色背景，其他有效灯光和渲染设置仍可导入。

## 配置示例

```json
{
  "lightingMode": "Mixed",
  "lights": [
    {
      "id": "key-light-01",
      "name": "Key",
      "type": "Directional",
      "enabled": true,
      "color": "#fff1dc",
      "intensity": 2.2,
      "position": [-5, 8, 4],
      "target": [0, 1, 0],
      "distance": 0,
      "decay": 2,
      "angle": 30,
      "penumbra": 0.2,
      "castShadow": true
    }
  ],
  "nativeLightOverrides": [],
  "shadowsEnabled": true,
  "shadowMapSize": 2048,
  "shadowBias": -0.0002,
  "shadowNormalBias": 0.02,
  "shadowRadius": 4,
  "shadowIntensity": 1,
    "shadowCoverage": 24,
    "shadowCenterMode": "Auto",
    "shadowCenter": [0, 1, 0],
    "shadowNear": 0.1,
    "shadowFar": 500,
  "fogMode": "None",
  "fogColor": "#808080",
  "fogNear": 10,
  "fogFar": 100,
  "fogDensity": 0.01,
  "toneMapping": "ACESFilmic",
  "exposure": 1,
  "contrast": 1,
  "saturation": 1,
  "colorTemperature": 0,
  "hueShift": 0,
  "vignetteEnabled": false,
  "vignetteStrength": 0.25,
  "vignetteRadius": 0.45,
  "vignetteSoftness": 0.42,
  "bloomEnabled": false,
  "bloomStrength": 0.25,
  "bloomThreshold": 1,
  "bloomRadius": 0.4,
  "aoEnabled": false,
  "aoIntensity": 1,
  "aoRadius": 0.5,
  "dofEnabled": false,
  "dofFocusDistance": 8,
  "dofAperture": 0.0001,
  "dofMaxBlur": 0.01,
  "dofAutoFocus": false,
  "dofFocusMode": "Manual",
  "dofFocusSlot": null,
  "dofFocusPoint": [0, 1, 0]
}
```

景深默认关闭。开启后可用手动距离、当前镜头目标、求生者阵容中心、全部阵容中心、指定角色槽位或自定义空间点作为焦点；自动焦点按实际渲染摄像机的相机空间深度计算，并用阻尼平滑跟随运镜。镜头可分别继承场景设置、关闭景深、自动对焦到镜头目标或使用场景的手动焦点距离。旧配置仍按 `dofAutoFocus` 与 `dofFocusSlot` 的原语义工作。编辑观察相机禁用景深，透明输出也会停用景深以保护 Alpha。
