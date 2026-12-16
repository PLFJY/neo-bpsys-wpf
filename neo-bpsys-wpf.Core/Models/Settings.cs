using CommunityToolkit.Mvvm.ComponentModel;
using neo_bpsys_wpf.Core.Abstractions;
using neo_bpsys_wpf.Core.Abstractions.Services;
using neo_bpsys_wpf.Core.Enums;
using neo_bpsys_wpf.Core.Helpers;
using System.Globalization;
using System.Text.Json.Serialization;

namespace neo_bpsys_wpf.Core.Models;

/// <summary>
/// 设置
/// </summary>
public partial class Settings : ObservableObjectBase
{
    private static readonly CultureInfo SystemCulture = CultureInfo.CurrentUICulture;

    /// <summary>
    /// 主设置配置版本
    /// </summary>
    public int? Version { get; set; } = SettingsConfigVersionHelper.CurrentSettingsVersion;

    /// <summary>
    /// 是否在更新后显示提示信息。
    /// </summary>
    public bool ShowAfterUpdateTip { get; set; } = true;

    /// <summary>
    /// 是否记录全局禁用角色。
    /// </summary>
    public bool IsRecordGlobalBan { get; set; } = true;

    /// <summary>
    /// 是否允许角色复选（在 Pick 选择器中允许已 Pick 的角色被再次选择）。
    /// 已 Ban 角色的禁用规则不受此开关影响。
    /// </summary>
    public bool IsAllowCharacterReselect { get; set; } = false;

    /// <summary>
    /// 是否启用经典模式（旧版 BP 流程）。
    /// </summary>
    public bool IsClassicMode { get; set; } = false;

    /// <summary>是否启用 3D 工作台及对局联动；无需预先安装角色资源。</summary>
    public bool IsScene3DEnabled { get; set; }

    /// <summary>独立 3D Web Host 的回环监听端口。</summary>
    public int Scene3DPort { get; set; } = 19528;

    /// <summary>Web 输出是否使用透明背景。</summary>
    public bool Scene3DTransparentBackground { get; set; }

    /// <summary>工作台预览目标帧率。</summary>
    public int Scene3DPreviewFps { get; set; } = 30;

    /// <summary>OBS 输出目标帧率。</summary>
    public int Scene3DOutputFps { get; set; } = 60;

    /// <summary>工作台预览渲染质量档位；Custom 保持单独的帧率与像素倍率配置。</summary>
    public string Scene3DPreviewQualityPreset { get; set; } = "Balanced";

    /// <summary>OBS 输出渲染质量档位；Custom 保持单独的帧率与像素倍率配置。</summary>
    public string Scene3DOutputQualityPreset { get; set; } = "Balanced";

    /// <summary>预览渲染像素倍率上限（0.25 至 2）。</summary>
    public double Scene3DPreviewPixelRatio { get; set; } = 1;

    /// <summary>输出渲染像素倍率上限（0.25 至 2）。</summary>
    public double Scene3DOutputPixelRatio { get; set; } = 2;
    /// <summary>工作台自定义渲染质量参数。</summary>
    public Scene3DCustomRenderQuality Scene3DPreviewCustomQuality { get; set; } = new();
    /// <summary>OBS 输出自定义渲染质量参数。</summary>
    public Scene3DCustomRenderQuality Scene3DOutputCustomQuality { get; set; } = new() { ShadowMapSize = 2048, ShadowLightLimit = 2, PostProcessingScale = 0.85 };

    /// <summary>当前托管 GLB 场景文件名；空值表示程序化默认场景。</summary>
    public string? Scene3DSceneFile { get; set; }

    /// <summary>场景目录的稳定 ID；旧配置和默认场景为空。</summary>
    public string? Scene3DSceneId { get; set; }

    /// <summary>场景导演配置版本：0 为原全局文件，1 为按稳定场景身份独立保存。</summary>
    public int Scene3DConfigurationVersion { get; set; }


    /// <summary>当前导入场景的原始名称。</summary>
    public string? Scene3DSceneName { get; set; }

    /// <summary>保留旧配置中的简化选项；Three.js 后端直接加载原始 GLB，不应用 CPU 简化。</summary>
    public bool Scene3DSimplifyScene { get; set; }

    /// <summary>
    /// 是否将 <c>.bpui</c> 布局包文件关联到本应用。
    /// </summary>
    public bool AssociateBpuiFiles { get; set; } = true;

    /// <summary>页面转场速度及应用自有装饰动画开关；首次初始化由设置服务持久化。</summary>
    [ObservableProperty]
    public partial PageTransitionAnimationMode PageTransitionAnimationMode { get; set; } = PageTransitionAnimationMode.Standard;

    /// <summary>
    /// 对局状态文件的输出目录。为空时，保存前需要由用户选择目录。
    /// </summary>
    public string? GameStateSaveDirectory { get; set; }

    /// <summary>
    /// 是否在保存对局状态时沿用 <see cref="GameStateSaveDirectory"/>，不再询问保存路径。
    /// </summary>
    public bool IsGameStateSaveDirectoryPromptSuppressed { get; set; }

    /// <summary>
    /// 是否在点击下一局时不再显示确认对话框。
    /// </summary>
    public bool IsNextGameConfirmationSuppressed { get; set; }

    /// <summary>
    /// 当前选择的 OCR 模型标识键。
    /// </summary>
    public string? OcrModelKey { get; set; }

    /// <summary>
    /// 用户偏好的 Paddle OCR 推理后端。实际加载的后端由 Bootstrap 根据硬件和组件状态决定。
    /// </summary>
    public OcrInferenceBackend PreferredOcrBackend { get; set; } = OcrInferenceBackend.Cpu;

    /// <summary>
    /// 用户偏好的 CUDA 设备 ID；为 <see langword="null"/> 时自动选择。
    /// </summary>
    public int? PreferredCudaDeviceId { get; set; }

    /// <summary>
    /// 最近一次 CUDA 故障描述；仅用于诊断展示，不参与后端决策。
    /// 后端短路由 <see cref="ForceCpuForNextLaunch"/> 一次性消费控制。
    /// </summary>
    public string? LastCudaFailure { get; set; }

    /// <summary>
    /// 最近一次 CUDA 故障发生时的 PaddleInference runtime 版本。
    /// 用于版本升级后清除旧故障诊断信息。
    /// </summary>
    public string? LastCudaFailureRuntimeVersion { get; set; }

    /// <summary>
    /// 一次性 CPU 强制标记。CUDA 推理失败时设置为 <see langword="true"/>，
    /// 下次启动 Bootstrap 检测到此标记后强制使用 CPU 并立即消费（置回 <see langword="false"/>），
    /// 避免永久锁死 CPU。与 <see cref="LastCudaFailure"/>（仅诊断）分离。
    /// </summary>
    public bool ForceCpuForNextLaunch { get; set; }

    /// <summary>主程序更新和 SmartBP 模块下载的首选发布源。</summary>
    [ObservableProperty]
    public partial string PreferredDownloadSource { get; set; } = string.Empty;

    /// <summary>主程序更新和 SmartBP 模块下载使用的 GitHub 代理镜像；空值表示尚未从旧设置迁移。</summary>
    [ObservableProperty]
    public partial string? ReleaseAssetGhProxyMirror { get; set; }

    [ObservableProperty]
    public partial string GhProxyMirror { get; set; } = "https://ghproxy.net/";

    [ObservableProperty]
    public partial string PluginMarketSource { get; set; } = "https://bpsys-plugin-index.plfjy.top/";

    [ObservableProperty]
    public partial bool IsFindPreRelease { get; set; } =
#if BETA
        true;
#else
        false;
#endif

    [ObservableProperty]
    public partial AppLogLevel LogLevel { get; set; } = AppLogLevel.Warning;

    /// <summary>
    /// 是否启用产品导览调试队列窗口。DEBUG 构建默认开启，其余构建默认关闭，用户可在设置调试区切换。
    /// 运行期以持久化值（或缺省值）为准。
    /// </summary>
    public bool IsProductTourDebugEnabled { get; set; } =
#if DEBUG
        true;
#else
        false;
#endif

    /// <summary>
    /// 是否启用 WPF-A8 硬件透明窗口（仅作用于 v3 前台窗口）。默认开启。
    /// 开关位于前台管理页「前台窗口」页签底部；切换后自动重建已打开的前台窗口使其生效。
    /// </summary>
    public bool IsHardwareAlphaFrontedEnabled { get; set; } = true;

    private LanguageKey _language = LanguageKey.System;

    private CultureInfo _cultureInfo = SystemCulture;

    /// <summary>
    /// 应用程序界面语言。
    /// </summary>
    public LanguageKey Language
    {
        get => _language;
        set => SetPropertyWithAction(ref _language, value, _ =>
        {
            if (value == LanguageKey.System)
            {
                CultureInfo = SystemCulture;
                return;
            }

            CultureInfo = CultureInfo.GetCultureInfo(value.ToString().Replace("_", "-"));
        });
    }

    /// <summary>
    /// 语言
    /// </summary>
    [JsonIgnore]
    public CultureInfo CultureInfo
    {
        get => _cultureInfo;
        private set => SetProperty(ref _cultureInfo, value);
    }
}

/// <summary>设备端 Custom 渲染质量上限；场景美术设置与此参数独立。</summary>
public sealed class Scene3DCustomRenderQuality
{
    /// <summary>阴影贴图边长，须为支持的 2 次幂大小。</summary>
    public int ShadowMapSize { get; set; } = 1024;
    /// <summary>允许同时产生阴影的光源数量。</summary>
    public int ShadowLightLimit { get; set; } = 1;
    /// <summary>GTAO 主采样数。</summary>
    public int AoSamples { get; set; } = 8;
    /// <summary>GTAO 降噪采样数。</summary>
    public int AoDenoiseSamples { get; set; } = 8;
    /// <summary>后处理内部渲染比例，基础场景仍按输出像素比绘制。</summary>
    public double PostProcessingScale { get; set; } = 0.75;
    /// <summary>允许 Bloom 效果生效。</summary>
    public bool BloomAllowed { get; set; } = true;
    /// <summary>允许景深效果生效。</summary>
    public bool DofAllowed { get; set; } = true;
    /// <summary>允许点光源阴影。</summary>
    public bool PointShadowAllowed { get; set; }
}
