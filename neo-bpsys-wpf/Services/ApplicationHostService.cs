using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using neo_bpsys_wpf.Core.Abstractions.Services;
using neo_bpsys_wpf.Views.Pages;
using neo_bpsys_wpf.Views.Windows;
using System.Windows;
using System.Diagnostics;
using System.Windows.Threading;

namespace neo_bpsys_wpf.Services;

/// <summary>
/// 应用程序启动服务，包含导航页面预加载
/// </summary>
/// <param name="serviceProvider"></param>
public class ApplicationHostService(IServiceProvider serviceProvider) : IHostedService
{
    private MainWindow? _navigationWindow;
    private ClassicBackendWindow? _classicBackendWindow;

    /// <inheritdoc />
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await HandleActivationAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await Task.CompletedTask;
    }

    private async Task HandleActivationAsync(CancellationToken cancellationToken)
    {
        await Task.CompletedTask;

        var settingsHostService = serviceProvider.GetRequiredService<ISettingsHostService>();
        try
        {
            _ = serviceProvider.GetRequiredService<ProductTourRegistrationMarker>();
        }
        catch (Exception ex)
        {
            // 教程注册属于非关键展示功能；作者笔误不能让整个应用启动失败。
            serviceProvider.GetService<ILogger<ApplicationHostService>>()?.LogError(ex, "教程注册失败，已跳过 ProductTour 初始化");
        }
        if (settingsHostService.Settings.IsClassicMode)
        {
            if (!Application.Current.Windows.OfType<ClassicBackendWindow>().Any()
                && !Application.Current.Windows.OfType<MainWindow>().Any())
            {
                _classicBackendWindow = serviceProvider.GetRequiredService<ClassicBackendWindow>();
                _classicBackendWindow.Show();
            }

            return;
        }

        if (!Application.Current.Windows.OfType<MainWindow>().Any()
            && !Application.Current.Windows.OfType<ClassicBackendWindow>().Any())
        {
            _navigationWindow = serviceProvider.GetRequiredService<MainWindow>();
            // Warm singleton views and their templates before accepting navigation input.
            // Detached Measure/Arrange does not publish Loaded or navigate the application route.
            await PreloadBackendPagesAsync(cancellationToken);
            _navigationWindow.Show();
            _ = _navigationWindow.Navigate(typeof(HomePage));
        }
        await Task.CompletedTask;
    }

    private async Task PreloadBackendPagesAsync(CancellationToken cancellationToken)
    {
        var dispatcher = Application.Current.Dispatcher;
        var viewport = new Size(_navigationWindow!.Width, _navigationWindow.Height);
        foreach (var pageType in new[]
        {
            typeof(HomePage), typeof(TeamInfoPage), typeof(MapBpPage), typeof(BanHunPage), typeof(BanSurPage),
            typeof(PickPage), typeof(TalentPage), typeof(ScorePage), typeof(GameDataPage), typeof(SettingPage)
        })
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (dispatcher.HasShutdownStarted) return;
            await dispatcher.InvokeAsync(() =>
            {
                var started = Stopwatch.GetTimestamp();
                try
                {
                    if (serviceProvider.GetService(pageType) is not System.Windows.Controls.Page page) return;
                    page.Measure(viewport);
                    page.Arrange(new Rect(viewport));
                    serviceProvider.GetService<ILogger<ApplicationHostService>>()?.LogDebug(
                        "Backend page preloaded: {PageType}, {Elapsed:F1}ms, loaded={IsLoaded}",
                        pageType.Name, Stopwatch.GetElapsedTime(started).TotalMilliseconds, page.IsLoaded);
                }
                catch (Exception ex)
                {
                    serviceProvider.GetService<ILogger<ApplicationHostService>>()?.LogWarning(ex,
                        "Failed to preload backend page {PageType}.", pageType.Name);
                }
            }, DispatcherPriority.Background, cancellationToken);
        }
    }
}
