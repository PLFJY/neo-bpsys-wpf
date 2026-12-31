using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace neo_bpsys_wpf.Core.Services.Runtime;

/// <summary>注册独立 Web Host 共用的运行时管理服务。</summary>
public static class AspNetCoreRuntimeServiceCollectionExtensions
{
    /// <summary>幂等注册检测、版本发现及安装单例，所有模块共享安装状态。</summary>
    /// <param name="services">宿主服务集合。</param>
    /// <returns>原服务集合。</returns>
    public static IServiceCollection AddAspNetCoreRuntime(this IServiceCollection services)
    {
        services.TryAddSingleton<AspNetCoreRuntimeDetector>();
        services.TryAddSingleton<AspNetCoreRuntimeReleaseFeed>();
        services.TryAddSingleton<AspNetCoreRuntimeSetupService>();
        return services;
    }
}
