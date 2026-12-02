using neo_bpsys_wpf.Core.Models.FrontedLayout;
using System.Windows.Controls;

namespace neo_bpsys_wpf.Core.Abstractions.Services;

/// <summary>
/// v3 前台 Canvas 渲染器。
/// </summary>
public interface IFrontedRenderer
{
    /// <summary>
    /// 将以窗口为中心的 v3 布局渲染到内部的 BaseCanvas。
    /// </summary>
    /// <param name="canvas">内部的 BaseCanvas。</param>
    /// <param name="config">以窗口为中心的配置。</param>
    /// <param name="context">渲染上下文。</param>
    void RenderToCanvas(Canvas canvas, FrontedWindowConfig config, FrontedRenderContext context);

    /// <summary>
    /// 将 v3 控件布局渲染到内部的 BaseCanvas。
    /// </summary>
    /// <param name="canvas">内部的 BaseCanvas。</param>
    /// <param name="canvasSettings">画布设置。</param>
    /// <param name="controlLayout">控件布局。</param>
    /// <param name="context">渲染上下文。</param>
    void RenderToCanvas(
        Canvas canvas,
        FrontedCanvasSettings canvasSettings,
        FrontedControlLayout controlLayout,
        FrontedRenderContext context);

    /// <summary>
    /// 渲染以画布为中心的旧版 v3 配置，用于转换和过渡辅助。
    /// </summary>
    void RenderToCanvas(Canvas canvas, FrontedCanvasConfig config, FrontedRenderContext context);

    /// <summary>
    /// 在渲染前预解码布局引用的图片（背景与静态图片控件）。
    /// </summary>
    /// <remarks>
    /// 解码在线程池执行，命中资源解析器缓存后 <see cref="RenderToCanvas(Canvas, FrontedWindowConfig, FrontedRenderContext)"/>
    /// 不再在 UI 线程读盘与解码，从而避免开窗首帧的界面停顿。调用方应忽略失败：预解码是纯优化，
    /// 未命中时渲染路径仍会按原逻辑同步解码。
    /// </remarks>
    /// <param name="config">以窗口为中心的配置。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>预解码完成时结束的任务。</returns>
    Task PrewarmImagesAsync(FrontedWindowConfig config, CancellationToken cancellationToken = default);
}
