using Microsoft.Extensions.DependencyInjection;
using neo_bpsys_wpf.Core.Attributes;
using neo_bpsys_wpf.Core.Services.Registry;
using System.Windows.Controls;

namespace neo_bpsys_wpf.Core.Extensions.Registry;

/// <summary>
/// 后台页面注册扩展
/// </summary>
public static class BackendPagesRegistryExtensions
{
    /// <summary>
    /// 注册后台页面
    /// </summary>
    /// <param name="services">服务容器</param>
    /// <typeparam name="TView">页面类型</typeparam>
    /// <typeparam name="TViewModel">页面视图模型类型</typeparam>
    /// <exception cref="ArgumentException">添加失败</exception>
    public static void AddBackendPage<TView, TViewModel>(this IServiceCollection services)
        where TView : Page where TViewModel : class
    {
        var type = typeof(TView);
        if (type.GetCustomAttributes(false).FirstOrDefault(x => x is BackendPageInfo) is not BackendPageInfo info)
        {
            throw new ArgumentException($"无法注册设置页面 {type.FullName}，因为设置页面没有注册信息。");
        }

        BackendPagesRegistryService.ValidateNewId(info.Id);

        info.PageType = type;
        info.RegistrationOrder = BackendPagesRegistryService.NextRegistrationOrder();
        BackendPagesRegistryService.Registered.Add(info);

        services.AddSingleton<TViewModel>();
        services.AddSingleton<TView>(sp =>
        {
            var view = ActivatorUtilities.CreateInstance<TView>(sp);
            view.DataContext = sp.GetRequiredService<TViewModel>();
            return view;
        });
    }

    /// <summary>读取导航节点元数据并以 singleton 注册宿主控件。</summary>
    /// <typeparam name="TView">包含局部 NavigationView 和 Frame 的嵌入控件类型。</typeparam>
    /// <param name="services">服务容器。</param>
    /// <exception cref="ArgumentException">缺少特性或 ID 已注册。</exception>
    public static void AddBackendNavigation<TView>(this IServiceCollection services) where TView : UserControl
    {
        var type = typeof(TView);
        var info = type.GetCustomAttributes(false).OfType<BackendNavigationInfo>().SingleOrDefault()
            ?? throw new ArgumentException($"导航宿主 {type.FullName} 没有注册信息。");
        BackendPagesRegistryService.ValidateNewId(info.Id);
        info.HostType = type;
        info.RegistrationOrder = BackendPagesRegistryService.NextRegistrationOrder();
        BackendPagesRegistryService.Navigations.Add(info);
        services.AddSingleton<TView>();
    }
}
