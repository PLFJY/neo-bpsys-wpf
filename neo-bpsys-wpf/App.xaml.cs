using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using neo_bpsys_wpf.Core;
using neo_bpsys_wpf.Core.Abstractions.Services;
using neo_bpsys_wpf.Core.Extensions.Registry;
using neo_bpsys_wpf.Core.Services.FrontedLayout;
using neo_bpsys_wpf.Services;
using neo_bpsys_wpf.ViewModels.Pages;
using neo_bpsys_wpf.ViewModels.Windows;
using neo_bpsys_wpf.Views.Pages;
using neo_bpsys_wpf.Views.Windows;
using System.Diagnostics;
using System.Windows;
using Wpf.Ui.Appearance;
using WPFLocalizeExtension.Engine;

namespace neo_bpsys_wpf;

public partial class App : AppBase
{
    private void OnDispatcherUnhandledException(object sender, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e)
        => Debug.WriteLine(e.Exception);

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        IAppHost.Host = Host.CreateDefaultBuilder(e.Args).ConfigureServices(ConfigureServices).Build();
        var services = IAppHost.Host.Services;
        var settings = services.GetRequiredService<ISettingsHostService>();
        await settings.LoadConfig();
        LocalizeDictionary.Instance.Culture = settings.Settings.CultureInfo;
        Application.Current.Resources["CurrentLanguage"] = System.Windows.Markup.XmlLanguage.GetLanguage(settings.Settings.CultureInfo.Name);
        ApplicationThemeManager.Changed += (theme, _) =>
        {
            foreach (var dictionary in Application.Current.Resources.MergedDictionaries)
                if (dictionary is Themes.IconThemesDictionary icons) icons.Theme = theme;
        };
        ApplicationThemeManager.Apply(ApplicationTheme.Dark);
        await IAppHost.Host.StartAsync();
        MainWindow = services.GetRequiredService<MainWindow>();
        MainWindow.Show();
        services.GetRequiredService<IBackendNavigationService>().Navigate(typeof(HomePage));
        CurrentLifetime = neo_bpsys_wpf.Core.Enums.ApplicationLifetime.Running;
        AppStarted?.Invoke(this, EventArgs.Empty);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        AppStopping?.Invoke(this, EventArgs.Empty);
        if (IAppHost.Host is { } host)
        {
            host.StopAsync().GetAwaiter().GetResult();
            host.Dispose();
            IAppHost.Host = null;
        }
        base.OnExit(e);
    }

    public override void Restart()
    {
        var path = Environment.ProcessPath;
        if (path is not null) Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        ShutDown();
    }

    public override void ShutDown() => Shutdown();
    public override event EventHandler? AppStarted;
    public override event EventHandler? AppStopping;
}
