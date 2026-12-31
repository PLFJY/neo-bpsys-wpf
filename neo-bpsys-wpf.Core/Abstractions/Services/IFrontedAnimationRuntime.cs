using neo_bpsys_wpf.Core.Models.FrontedLayout.Behaviors;
using System.Windows;

namespace neo_bpsys_wpf.Core.Abstractions.Services;

/// <summary>
/// 前台动画运行时服务接口，负责执行动画动作请求并管理动画状态。
/// </summary>
public interface IFrontedAnimationRuntime
{
    /// <summary>
    /// 当动画开始、结束或属性被直接设置/重置时触发，供离屏渲染等消费者判断是否需要重绘。
    /// 该事件可能不在 UI 线程触发，订阅方应自行切换线程。
    /// </summary>
    event EventHandler? AnimationActivityChanged
    {
        add { }
        remove { }
    }

    /// <summary>
    /// 当前是否存在尚未结束的动画。默认实现返回 <see langword="false"/>。
    /// </summary>
    bool HasActiveAnimations => false;

    /// <summary>
    /// 判断指定前台根元素是否仍有尚未结束的动画。默认实现返回 <see langword="false"/>。
    /// </summary>
    /// <param name="root">前台窗口的根 <see cref="FrameworkElement"/>。</param>
    /// <returns>该根元素存在活动动画时返回 <see langword="true"/>。</returns>
    bool IsAnimating(FrameworkElement root) => false;

    /// <summary>
    /// 批量执行一组动画动作请求。
    /// </summary>
    /// <param name="actions">动画动作请求列表。</param>
    /// <param name="context">动画执行上下文。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task ExecuteAsync(
        IReadOnlyList<FrontedGraphActionRequest> actions,
        FrontedAnimationExecutionContext context,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 执行单个动画动作请求。
    /// </summary>
    /// <param name="action">动画动作请求。</param>
    /// <param name="context">动画执行上下文。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task ExecuteAsync(
        FrontedGraphActionRequest action,
        FrontedAnimationExecutionContext context,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 重置指定行为的所有动画目标到初始状态。
    /// </summary>
    /// <param name="behaviorGuid">行为唯一标识。</param>
    /// <param name="context">动画执行上下文。</param>
    void ResetTarget(Guid behaviorGuid, FrontedAnimationExecutionContext context);

    /// <summary>
    /// 重置当前上下文中所有动画目标到初始状态。
    /// </summary>
    /// <param name="context">动画执行上下文。</param>
    void ResetAll(FrontedAnimationExecutionContext context);

    /// <summary>
    /// 释放与指定根元素关联的运行时会话。
    /// 取消该会话中所有进行中的动画，并将其从内部跟踪中移除。
    /// </summary>
    /// <param name="root">要释放会话的根 <see cref="FrameworkElement"/>。</param>
    void Release(FrameworkElement root);
}
