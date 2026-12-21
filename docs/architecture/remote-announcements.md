# 远程公告中心

本文中的宿主集成描述适用于保留的 V3 实现。当前 V4 主程序接入范围见[模块总览](../architecture/module-overview.md)。

远程公告是 WPF 后台的独立运行数据。客户端访问 GitHub 和 Gitee 的公开 Raw JSON，两个镜像仓库均为 `PLFJY/neo-bpsys-announce-source`，使用 `main` 分支且文件结构相同。基础地址集中定义在 `AppConstants.GitHubAnnouncementRawBaseUrl`（`https://raw.githubusercontent.com/PLFJY/neo-bpsys-announce-source/main/`）和 `AppConstants.GiteeAnnouncementRawBaseUrl`（`https://gitee.com/PLFJY/neo-bpsys-announce-source/raw/main/`）。客户端不使用平台 REST API、Token 或中间服务。

每次刷新按 `WPFLocalizeExtension` 当前应用语言选择源：简体中文（包括 `zh-Hans`、`zh-CN` 等简体中文文化）优先 Gitee，其他语言优先 GitHub；跟随系统时使用应用当前解析后的文化。首选源请求失败、超时、清单格式不支持、正文哈希或内容校验失败时，使用备用源从清单开始重新同步。单次源同步的清单与正文始终使用同一基础地址；两个源都失败时保留最近成功的清单与缓存。用户取消不触发备用源请求。

V3 的 `App.OnStartup` 在主窗口显示后启动受异常保护的异步任务：先读取本地 `manifest.json`、`state.json` 和有效正文缓存，再请求 Raw 基础地址下的 `manifest.json`。正文 URL 优先由同一基础地址与 manifest entry 的相对 `path` 拼接；缺失或空白 `path` 时使用 `announcements/{id}.json`。显式填写但不安全的路径会被拒绝。公告 HttpClient 使用 Chrome User-Agent 请求 Raw JSON。初始相对路径按所选源校验，但 App.Services.V4Pending.cs 当前使用默认 HttpClientHandler，未关闭 AllowAutoRedirect（默认 true）；不能据此保证重定向后的实际请求仍同源。该实现边界见[已知事项](../known-limitations-and-roadmap.md)。每次启动只自动检查一次，不定时轮询；主页按钮打开公告层时会触发一次联网刷新，公告层右上角的刷新按钮也可手动同步。`RemoteAnnouncementService` 是 HTTP、过滤、SHA-256 校验及文件持久化的唯一责任方；公告 UI 通过共享的 `AnnouncementCenterViewModel` 观察它。更新服务不参与公告流程。

缓存位于 `%APPDATA%/neo-bpsys-wpf/RemoteAnnouncements/`，包含 `manifest.json`、`state.json` 和 `cache/{id}.json`。路径由 `AppConstants` 集中定义。正文原始字节的 SHA-256 必须匹配清单；仅缺失或 hash 变化的适用公告需要下载。新正文先完成校验，必要下载全部成功后才写入正文缓存和最近成功的 manifest。文件采用同目录临时文件与覆盖移动，失败时保留上次成功的 manifest 与可用缓存。远端停用或删除公告不清理缓存文件。

首选源正常响应时，启动只请求一次 Raw manifest；失败回退时备用源会重新请求 manifest。缓存 hash 全部匹配时不请求正文；每条新增或 hash 变化的适用公告各增加一次 Raw 正文请求。

适用性由 `enabled` 和编译通道（`BETA`、`PREVIEW`、其它为 `release`）决定，不按主程序版本过滤。旧 Manifest 或缓存中的 `MinAppVersion`、`MaxAppVersion` 字段会作为未知 JSON 字段忽略，无需提升 Manifest 格式版本。`state.json` 只保存已读公告 ID。正文修订或 hash 改变不会再次提示同一个 ID。

`MainWindow.xaml` 的根 Grid 承载 `AnnouncementOverlay` UserControl；启动同步结束且有未读公告时，等待启动遮罩 Storyboard 完成后尝试自动打开。欢迎界面或教程播放期间取消本次自动弹出，已打开的公告按「稍后阅读」关闭并立即释放鼠标交互。同步及未读提示保留，教程结束后可手动打开，本次启动不再补弹。主页公告入口或公告层内的刷新按钮发起同步时显示 ProgressRing；本机没有可显示缓存且正在同步时，公告列表区域显示居中进度环，已有缓存则继续显示原列表。公告开启期间主应用内容使用轻量 BlurEffect，公告层本身不模糊。公告按发布时间倒序，打开时最新一条及全部未读条目展开，其他条目折叠；未读条目显示主题色提示点，主页公告入口显示未读数。点击「已读」写入当前可显示公告 ID、折叠全部条目并关闭；点击「稍后阅读」只关闭，保留未读数。背景和 ESC 不关闭。正文沿用 `WPF-UI.Markdown`。网络或缓存错误仅记录日志，不向用户弹出错误提示。

源码入口：[RemoteAnnouncementService](../../neo-bpsys-wpf/Services/RemoteAnnouncementService.cs)、[公告模型](../../neo-bpsys-wpf/Models/RemoteAnnouncements/RemoteAnnouncementModels.cs)、[源与缓存路径常量](../../neo-bpsys-wpf.Core/AppConstants.cs)。网络源与缓存校验以该服务为准，不与 updater 流程合并。

公告正文在条目展开时创建；HTTP/HTTPS 图片使用共享在线图片加载器在后台下载并解码，完成后回到 UI 线程显示，条目卸载时取消未完成的加载。在线图片沿用地址安全检查、重定向和大小限制。
