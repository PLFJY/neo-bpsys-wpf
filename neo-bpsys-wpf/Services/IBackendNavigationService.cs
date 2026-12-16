#nullable enable

using neo_bpsys_wpf.Controls.Modern.Navigation;
using neo_bpsys_wpf.Controls.Modern.Frame;

namespace neo_bpsys_wpf.Services;

/// <summary>应用后台的导航服务契约，按已注册页面和活动导航宿主执行路由。</summary>
public interface IBackendNavigationService : IDisposable
{
    /// <summary>当前后台模式是否启用应用页面导航；Classic 模式为 false。</summary>
    bool IsNavigationEnabled { get; }
    /// <summary>获取当前显示的页面类型。</summary>
    Type? CurrentPageType { get; }

    /// <summary>获取当前显示的页面实例。</summary>
    object? CurrentPageContent { get; }

    /// <summary>在主导航页面更改后触发。</summary>
    event EventHandler<NavigationPageChangedEventArgs>? PageChanged;

    /// <summary>目标创建或宿主契约失败时触发；同步入口的异步失败也通过此事件通知。</summary>
    event EventHandler<BackendNavigationFailedEventArgs>? NavigationFailed;

    /// <summary>将现代导航控件连接为当前根导航宿主。</summary>
    /// <param name="navigation">要连接的导航控件。</param>
    /// <param name="frame">承载根业务页面的 Frame。</param>
    void AttachNavigationHost(IBackendNavigationView navigation, ModernFrame frame);

    /// <summary>注册已创建的局部宿主；在 Unloaded 时 Dispose，在 Loaded 时重新注册。</summary>
    /// <param name="navigationId">Attribute 中声明的导航节点 ID。</param>
    /// <param name="navigation">局部选择控件。</param>
    /// <param name="frame">对应内容宿主。</param>
    /// <returns>注册生命周期句柄。</returns>
    /// <exception cref="InvalidOperationException">节点不存在、重复注册或控件已被其他宿主占用。</exception>
    IDisposable RegisterNavigationHost(string navigationId, IBackendNavigationView navigation, ModernFrame frame);

    /// <summary>导航并等待最终页面 Loaded、转场及生命周期完成；参数不替换 DI ViewModel。</summary>
    /// <param name="pageType">页面或导航宿主类型。</param>
    /// <param name="parameter">传递给导航生命周期的参数。</param>
    /// <param name="cancellationToken">取消等待及后续路由步骤。</param>
    /// <returns>页面就绪为 true，取消或拒绝为 false。</returns>
    Task<bool> NavigateAsync(Type pageType, object? parameter = null, CancellationToken cancellationToken = default);

    /// <summary>按注册 ID、类型全名或原有菜单 Tag 导航并等待就绪。</summary>
    /// <param name="pageTag">目标标识。</param>
    /// <param name="parameter">导航参数。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>找到且成功就绪为 true。</returns>
    Task<bool> NavigateAsync(string pageTag, object? parameter = null, CancellationToken cancellationToken = default);

    /// <summary>导航到指定页面类型。</summary>
    /// <param name="pageType">目标页面类型。</param>
    /// <returns>导航成功或目标已是当前页面时为 <see langword="true"/>。</returns>
    bool Navigate(Type pageType);

    /// <summary>导航到指定页面类型并传入上下文。</summary>
    /// <param name="pageType">目标页面类型。</param>
    /// <param name="dataContext">要应用到目标页面的上下文。</param>
    /// <returns>导航成功或目标已是当前页面时为 <see langword="true"/>。</returns>
    bool Navigate(Type pageType, object? dataContext);

    /// <summary>按稳定页面标识导航。</summary>
    /// <param name="pageTag">页面标识。</param>
    /// <returns>找到并导航到目标时为 <see langword="true"/>。</returns>
    bool Navigate(string pageTag);

    /// <summary>按稳定页面标识导航并传入上下文。</summary>
    /// <param name="pageTag">页面标识。</param>
    /// <param name="dataContext">要应用到目标页面的上下文。</param>
    /// <returns>找到并导航到目标时为 <see langword="true"/>。</returns>
    bool Navigate(string pageTag, object? dataContext);

    /// <summary>返回到上一个页面。</summary>
    /// <returns>发生回退时为 <see langword="true"/>。</returns>
    bool GoBack();

    /// <summary>前进到下一个页面。</summary>
    /// <returns>发生前进时为 <see langword="true"/>。</returns>
    bool GoForward();

    /// <summary>导航到指定页面类型，保留层级导航的应用层入口。</summary>
    /// <param name="pageType">目标页面类型。</param>
    /// <returns>导航成功时为 <see langword="true"/>。</returns>
    bool NavigateWithHierarchy(Type pageType);

    /// <summary>导航到指定页面类型并传入上下文，保留层级导航的应用层入口。</summary>
    /// <param name="pageType">目标页面类型。</param>
    /// <param name="dataContext">要应用到目标页面的上下文。</param>
    /// <returns>导航成功时为 <see langword="true"/>。</returns>
    bool NavigateWithHierarchy(Type pageType, object? dataContext);
}
