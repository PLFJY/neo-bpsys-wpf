namespace neo_bpsys_wpf.Core.Enums;

/// <summary>应用页面转场速度；关闭同时禁用自有装饰动画，平滑滚动独立。</summary>
public enum PageTransitionAnimationMode
{
    /// <summary>Windows 原版时间线。</summary>
    Standard,
    /// <summary>400ms、小位移的单阶段页面入场；选择指示器使用独立时间线。</summary>
    Fast,
    /// <summary>立即提交最终视觉状态。</summary>
    Disabled
}
