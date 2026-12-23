using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using neo_bpsys_wpf.Core;

namespace neo_bpsys_wpf.Helix3D.Services;

/// <summary>
/// 获取宿主原生日志服务；宿主尚未建立（如 Vulkan 探测子进程）时返回空日志器。
/// </summary>
internal static class PluginLogger
{
    /// <summary>
    /// 按日志类别解析宿主的 <see cref="ILogger{TCategoryName}"/>。
    /// </summary>
    /// <typeparam name="T">日志类别类型。</typeparam>
    /// <returns>宿主日志器或空日志器。</returns>
    public static ILogger<T> For<T>()
    {
        try
        {
            return IAppHost.TryGetService<ILogger<T>>() ?? NullLogger<T>.Instance;
        }
        catch
        {
            return NullLogger<T>.Instance;
        }
    }

    /// <summary>
    /// 为静态工具类按类别名解析宿主日志器。
    /// </summary>
    /// <param name="category">日志类别名。</param>
    /// <returns>宿主日志器或空日志器。</returns>
    public static ILogger For(string category)
    {
        try
        {
            return IAppHost.TryGetService<ILoggerFactory>()?.CreateLogger(category) ?? NullLogger.Instance;
        }
        catch
        {
            return NullLogger.Instance;
        }
    }
}
