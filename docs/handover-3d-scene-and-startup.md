# 3D 场景模块

3D 工作台保留原生 WPF 管理面板，通过 WebView2CompositionControl 显示 Three.js 预览。独立 ASP.NET Core 10 x64 Host 向浏览器和 OBS Browser Source 提供同一渲染器；不再包含 WPF 3D 渲染或 CPU 骨骼蒙皮后端。

## 源码与通信

`Scene3DCharacterService` 管理 BP 槽位和校准，`Scene3DContentService` 管理 GLB 选择，`Scene3DModelFiles` 创建原始文件与依赖的托管副本。`GltfResourceManifest` 只读取容器元数据及 URI，不读取顶点、材质或骨骼。渲染解析使用客户端 GLTFLoader，实例使用 SkeletonUtils 克隆与 AnimationMixer。

`Scene3DWebStateService` 投影业务状态并校验编辑请求，`Scene3DHostService` 按需启动 Host、发送完整状态及顶层增量，并通过共享 Job Object 管理进程生命周期。Core 的 `Services/Runtime` 提供宿主与 WebRenderer 共用的检测、安装及进程基础设施。

Host 默认仅监听 `127.0.0.1:19528`，页面为 `/scene3d/preview` 和 `/scene3d/output`。协议版本为 1，Named Pipe 发送 `snapshot` 或 `update`，带递增 revision；客户端重连后接收完整快照。资源表仅在 IPC 中携带物理路径，网页使用 token 和显式相对资源映射。仅携带会话凭据的预览连接可请求编辑。坐标为右手系、Y 轴向上；相机水平 FOV 在浏览器按宽高比转换为垂直 FOV。动画以主程序 UTC 毫秒为基准。

构建执行 `pnpm install --frozen-lockfile` 和 `pnpm run build`。Vite 产物、本地 Draco 与 Basis 解码器复制至 Host/wwwroot，Meshopt 随 JS 打包。用户无需安装 Node.js 或 pnpm。

## 运行时边界

服务通过 `App.Services.xaml.cs` 以单例注册，页面使用 `AddBackendPage`。工作台与 OBS 输出接收相同业务状态，各自运行 GPU 渲染实例；业务编辑由 C# 校验和应用。

`Settings.IsScene3DEnabled` 控制功能启用，不依赖角色资源是否已下载。首次启用即显示默认地面，角色为空时仍能使用相机、灯光与运镜。角色只在用户主动操作时下载，BP 流程不发起网络请求，模型缺失或加载失败只影响对应槽位。

默认五个槽位位于 `y=0,z=0`，四名求生者的 `x=-3,-1,1,3`，监管者 `x=6`。默认机位与自动运镜匹配这组位置。已有手动保存的角色校准和运镜不会被重写，用户可按默认或导入场景自行调整。

场景切换后自动运镜暂停并显示提示，调整预设关键帧并应用后恢复；手动机位、时间轴及运镜编辑保持可用。选角与等待运镜保留 SineInOut 过渡、五秒手动接管宽限及对局阶段暂停。

资源目录、清单修订和下载契约见 [更新与下载](build/updater-and-downloads.md#3d-角色模型与场景资源)，配置字段见 [用户数据](resources/settings-paths-and-data.md)，用户操作见 [场景导入教程](user/scene3d-import.md)。
