using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using neo_bpsys_wpf.Core.Abstractions.Services;
using neo_bpsys_wpf.Core.Extensions.Registry;
using neo_bpsys_wpf.Core.Services.FrontedLayout;
using neo_bpsys_wpf.Services;
using neo_bpsys_wpf.ViewModels.Pages;
using neo_bpsys_wpf.ViewModels.Windows;
using neo_bpsys_wpf.Views.Pages;
using neo_bpsys_wpf.Views.Windows;
using neo_bpsys_wpf.Views.Workspaces;

namespace neo_bpsys_wpf;

public partial class App
{
    private static void ConfigureServices(HostBuilderContext context, IServiceCollection services)
    {
        services.AddSingleton<ISettingsMigrationService, SettingsMigrationService>();
        services.AddSingleton<ILegacyV2ConfigDetector, LegacyV2ConfigDetector>();
        services.AddSingleton<FrontedLayoutValidator>();
        services.AddSingleton<IFrontedLayoutPackageImporter, FrontedLayoutPackageImporter>();
        services.AddSingleton<FrontedLayoutPackageLegacyConverter>();
        services.AddSingleton<IFrontedLayoutPackageManager, FrontedLayoutPackageManager>();
        services.AddSingleton<ILegacyV2StartupMigrationService, LegacyV2StartupMigrationService>();
        services.AddSingleton<ISettingsHostService, SettingsHostService>();
        services.AddSingleton<ISharedDataService, SharedDataService>();
        services.AddSingleton<NavigationService>();
        services.AddSingleton<IBackendNavigationService>(sp => sp.GetRequiredService<NavigationService>());
        services.AddSingleton<MainWindow>();
        services.AddSingleton<MainWindowViewModel>();
        services.AddBackendPage<HomePage, HomePageViewModel>();

        services.AddBackendNavigation<MatchManagementWorkspace>();
        services.AddBackendNavigation<MatchControlWorkspace>();
        services.AddBackendNavigation<OutputWorkspace>();
        services.AddBackendNavigation<DesignWorkspace>();
        services.AddBackendNavigation<PluginsWorkspace>();
        services.AddBackendPage<SettingsPage, SettingsPageViewModel>();
    }
}
