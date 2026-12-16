using neo_bpsys_wpf.Core.Enums;

namespace neo_bpsys_wpf.Controls.Modern.Motion;

/// <summary>设置服务投影的应用 Motion 策略；所有导航宿主在启动动画时读取，运行中的动画自然收尾。</summary>
internal static class ApplicationMotion
{
    internal static PageTransitionAnimationMode Mode { get; set; } = PageTransitionAnimationMode.Fast;
    internal static bool IsEnabled => Mode != PageTransitionAnimationMode.Disabled;
    internal static double SelectionIndicatorTimeScale => Mode == PageTransitionAnimationMode.Fast ? 5d / 9 : 1;
}
