using Microsoft.Extensions.Hosting;

namespace neo_bpsys_wpf.Services.Spout2;

/// <summary>
/// 随宿主启动桥接服务，并在应用停止时释放全部 Spout 会话。
/// </summary>
public sealed class Spout2WindowBridgeHostedService : IHostedService
{
    private readonly ISpout2WindowBridgeService _service;
    private readonly IHostApplicationLifetime _lifetime;
    private CancellationTokenRegistration _registration;
    private int _stopped;

    /// <summary>
    /// 创建托管服务。
    /// </summary>
    /// <param name="service">桥接服务。</param>
    /// <param name="lifetime">应用生命周期。</param>
    /// <exception cref="ArgumentNullException">参数为 <see langword="null"/>。</exception>
    public Spout2WindowBridgeHostedService(
        ISpout2WindowBridgeService service,
        IHostApplicationLifetime lifetime)
    {
        ArgumentNullException.ThrowIfNull(service);
        ArgumentNullException.ThrowIfNull(lifetime);
        _service = service;
        _lifetime = lifetime;
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _service.Start();
        _registration = _lifetime.ApplicationStopping.Register(StopOnce, this);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        StopOnce();
        return Task.CompletedTask;
    }

    private static void StopOnce(object? state)
    {
        var hostedService = (Spout2WindowBridgeHostedService)state!;
        hostedService.StopOnce();
    }

    private void StopOnce()
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0)
        {
            return;
        }

        try
        {
            _registration.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }

        try
        {
            _service.Stop();
        }
        catch
        {
            // 退出阶段不再向主程序抛出清理异常。
        }
    }
}
