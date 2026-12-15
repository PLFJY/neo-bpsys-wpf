using System.Windows.Media;

namespace neo_bpsys_wpf.Core.Rendering;

/// <summary>
/// 前台窗口的呈现模式。决定窗口内容如何进入 DWM 合成。
/// </summary>
internal enum FrontedWindowPresentationMode
{
    /// <summary>不透明窗口：布局未请求透明背景。</summary>
    Opaque,

    /// <summary>应用管理型分层窗口：<c>AllowsTransparency=true</c>，每帧经 GDI 位块合成。</summary>
    LegacyLayeredWindow,

    /// <summary>A8 硬件透明窗口：WindowChrome 完整玻璃 + <c>WS_EX_LAYERED</c>，由 DWM 硬件合成。</summary>
    HardwareAlpha
}

/// <summary>
/// 前台窗口渲染策略：解析 A8 硬件透明窗口的开关与前置条件。
/// </summary>
/// <remarks>
/// 由前台管理页「前台窗口」页签底部的「启用 WPF-A8 优化」控制，默认开启；环境变量 <c>BPSYS_FRONTED_HARDWARE_ALPHA=0/1</c>
/// 可强制关闭/开启，便于支持与排查。运行期一旦出现无法升级的窗口，会通过
/// <see cref="DisableHardwareAlphaForSession"/> 在本次进程内整体回退，避免每个窗口重复失败。
/// </remarks>
internal static class FrontedRenderPolicy
{
    /// <summary>关闭 A8 硬件透明窗口的环境变量名。</summary>
    internal const string HardwareAlphaSwitchVariable = "BPSYS_FRONTED_HARDWARE_ALPHA";

    private static readonly bool? EnvironmentOverride = ResolveSwitch();
    private static Func<bool>? _settingProvider;
    private static volatile bool _disabledForSession;

    /// <summary>
    /// 注册“启用 WPF-A8 优化”设置的读取委托；由宿主在读取配置后调用。
    /// </summary>
    /// <param name="provider">返回设置当前值的委托。</param>
    internal static void ConfigureHardwareAlphaSetting(Func<bool>? provider)
    {
        _settingProvider = provider;
    }

    /// <summary>
    /// 清除本次进程内的失败回退标记，使设置切换后可以重新尝试 A8 升级。
    /// </summary>
    internal static void ResetHardwareAlphaForSession()
    {
        _disabledForSession = false;
    }

    /// <summary>
    /// 获取当前进程是否启用 A8 硬件透明窗口。
    /// </summary>
    internal static bool IsHardwareAlphaEnabled =>
        !_disabledForSession
        && (EnvironmentOverride ?? (_settingProvider?.Invoke() ?? true));

    /// <summary>
    /// 在本次进程内禁用 A8 硬件透明窗口，后续窗口回退到 <c>AllowsTransparency=true</c>。
    /// </summary>
    internal static void DisableHardwareAlphaForSession()
    {
        _disabledForSession = true;
    }

    /// <summary>
    /// 判断当前环境是否具备 A8 硬件透明窗口的前置条件。
    /// </summary>
    /// <returns>可以尝试升级时返回 <see langword="true"/>。</returns>
    internal static bool CanUseHardwareAlpha()
    {
        if (!IsHardwareAlphaEnabled)
        {
            return false;
        }

        // Windows 10 1803（17134）起 DWM 始终合成顶层窗口；更早的系统缺少稳定的
        // 分层窗口合成行为，直接走旧路径。
        if (Environment.OSVersion.Version.Build < 17134)
        {
            return false;
        }

        // 渲染 Tier 0 表示没有可用的硬件渲染，A8 目标无法建立。
        return RenderCapability.Tier >> 16 >= 1;
    }

    /// <summary>
    /// 解析 <see cref="HardwareAlphaSwitchVariable"/> 开关。
    /// </summary>
    private static bool? ResolveSwitch()
    {
        var raw = Environment.GetEnvironmentVariable(HardwareAlphaSwitchVariable);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        return !(raw.Equals("0", StringComparison.OrdinalIgnoreCase)
                 || raw.Equals("false", StringComparison.OrdinalIgnoreCase)
                 || raw.Equals("off", StringComparison.OrdinalIgnoreCase));
    }
}
