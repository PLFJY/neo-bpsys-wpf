using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using neo_bpsys_wpf.Controls.FrontedLayout;
using neo_bpsys_wpf.Core.Abstractions.Services;
using neo_bpsys_wpf.Core.Extensions.Registry;
using neo_bpsys_wpf.Core.Models.FrontedLayout;
using neo_bpsys_wpf.Core.Models.FrontedLayout.Behaviors;
using neo_bpsys_wpf.Core.Services;
using neo_bpsys_wpf.Core.Services.Archives;
using neo_bpsys_wpf.Core.Services.FrontedLayout;
using neo_bpsys_wpf.Core.Services.FrontedLayout.V3;
using neo_bpsys_wpf.Core.Services.FrontedLayout.V3.StyleTransfer;
using neo_bpsys_wpf.Core.Services.Runtime;
using neo_bpsys_wpf.ProductTour;
using neo_bpsys_wpf.Services;
using neo_bpsys_wpf.Services.Abstractions;
using neo_bpsys_wpf.Services.FrontedDesigner;
using neo_bpsys_wpf.Services.SmartBpModule;
using neo_bpsys_wpf.ViewModels;
using neo_bpsys_wpf.ViewModels.Pages;
using neo_bpsys_wpf.ViewModels.Windows;
using neo_bpsys_wpf.Views.Pages;
using neo_bpsys_wpf.Views.Windows;
using neo_bpsys_wpf.Views.Workspaces;
using System.Net.Http;
using Wpf.Ui.DependencyInjection;

namespace neo_bpsys_wpf;

public partial class App
{
    private static void ConfigureServices(HostBuilderContext context, IServiceCollection services)
    {
        ConfigureFrontedServices(services);
        ConfigureSmartBpServices(services);
        services.AddAspNetCoreRuntime();

        services.AddSingleton<ISettingsMigrationService, SettingsMigrationService>();
        services.AddSingleton<ILegacyV2ConfigDetector, LegacyV2ConfigDetector>();
        services.AddSingleton<ILegacyV2StartupMigrationService, LegacyV2StartupMigrationService>();
        services.AddSingleton<ISettingsHostService, SettingsHostService>();
        services.AddSingleton<ISharedDataService, SharedDataService>();

        services.AddHttpClient("FileDownloads", client => client.Timeout = Timeout.InfiniteTimeSpan);
        services.AddSingleton<IFileDownloadService>(sp =>
        {
            var factory = sp.GetRequiredService<IHttpClientFactory>();
            return new FileDownloadService(() => factory.CreateClient("FileDownloads"));
        });
        services.AddSingleton<IArchiveService, SevenZipArchiveService>();
        services.AddSingleton<IGitHubDownloadUrlResolver, GitHubDownloadUrlResolver>();
        services.AddHttpClient("RemoteAnnouncements", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(6);
            client.DefaultRequestHeaders.UserAgent.ParseAdd(
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        })
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler());
        services.AddSingleton<IRemoteAnnouncementService, RemoteAnnouncementService>();
        services.AddSingleton<TutorialActivity>();
        services.AddSingleton<AnnouncementCenterViewModel>();
        services.AddSingleton<IUpdaterService, UpdaterService>();
        services.AddSingleton<IGlobalRestartService, GlobalRestartService>();
        services.AddSingleton<IElevationService, ElevationService>();
        services.AddSingleton<IFilePickerService, FilePickerService>();
        services.AddSingleton<IBpuiFileAssociationService, BpuiFileAssociationService>();

        services.AddSingleton<IPluginService, PluginService>();
        services.AddSingleton<IPluginMarketService, PluginMarketService>();
        services.AddSingleton<IPluginMarketCatalogCache, PluginMarketCatalogCache>();
        services.AddSingleton<IPluginInstallService, PluginInstallService>();

        services.AddSingleton<Wpf.Ui.IThemeService, Wpf.Ui.ThemeService>();
        services.AddSingleton<Wpf.Ui.ITaskBarService, Wpf.Ui.TaskBarService>();
        services.AddSingleton<IInfoBarService, InfoBarService>();
        services.AddSingleton<ISnackbarService, SnackbarService>();
        services.AddSingleton<IContentDialogService, ContentDialogService>();
        services.AddSingleton<IWindowCaptureService, WindowCaptureService>();
        services.AddNavigationViewPageProvider();
        services.AddSingleton<Wpf.Ui.INavigationService, WpfUiNavigationServiceAdapter>();
        services.AddSingleton<NavigationService>();
        services.AddSingleton<IBackendNavigationService>(sp => sp.GetRequiredService<NavigationService>());
        services.AddSingleton<MainWindow>();
        services.AddSingleton<MainWindowViewModel>();
        services.AddSingleton<ISharedDataService, SharedDataService>();

        services.AddBackendPage<HomePage, HomePageViewModel>();
        services.AddBackendPage<MatchLibraryPage, MatchLibraryPageViewModel>();
        services.AddBackendPage<TeamLibraryPage, TeamLibraryPageViewModel>();

        services.AddBackendNavigation<MatchManagementWorkspace>();
        services.AddBackendNavigation<MatchControlWorkspace>();
        services.AddBackendNavigation<OutputWorkspace>();
        services.AddBackendNavigation<DesignWorkspace>();
        services.AddBackendNavigation<PluginsWorkspace>();
        services.AddBackendPage<SettingsPage, SettingsPageViewModel>();
    }

    private static void ConfigureSmartBpServices(IServiceCollection services)
    {
        services.AddSingleton<SmartBpModuleManager>();
        services.AddSingleton<ISmartBpFeatureService, SmartBpFeatureService>();
        services.AddSingleton<ISmartBpModuleStorageProvider, SmartBpModuleStorageProvider>();
        services.AddSingleton<ISmartBpOcrModelPathProvider, SmartBpOcrModelPathProvider>();
        services.AddSingleton<SmartBpAutoRecognitionGlobalControl>();
        services.AddSingleton<ISmartBpAutoRecognitionGlobalControl>(sp =>
            sp.GetRequiredService<SmartBpAutoRecognitionGlobalControl>());
        services.AddSingleton<ISmartBpAutoRecognitionGlobalControlSink>(sp =>
            sp.GetRequiredService<SmartBpAutoRecognitionGlobalControl>());
        services.AddSingleton<SmartBpLivePhaseService>();
        services.AddSingleton<ISmartBpLivePhaseProvider>(sp =>
            sp.GetRequiredService<SmartBpLivePhaseService>());
        services.AddSingleton<ISmartBpLivePhaseSink>(sp =>
            sp.GetRequiredService<SmartBpLivePhaseService>());
    }

    private static void ConfigureFrontedServices(IServiceCollection services)
    {
        services.AddSingleton<IFrontedWindowService, FrontedWindowService>();
        services.AddSingleton<IFrontedImageSafetyService, FrontedImageSafetyService>();
        services.AddSingleton<IFrontedResourceResolver, FrontedResourceResolver>();
        services.AddSingleton<IFrontedLocalResourceStore, FrontedLocalResourceStore>();
        services.AddSingleton<IFrontedUserLayoutStore, FrontedUserLayoutStore>();
        services.AddSingleton<IFrontedWindowLayoutOptionsService, FrontedWindowLayoutOptionsService>();
        services.AddSingleton<IFrontedWindowRegistry, neo_bpsys_wpf.Core.Services.Registry.FrontedWindowRegistryService>();
        services.AddSingleton<IFrontedLayoutPackageManager, FrontedLayoutPackageManager>();
        services.AddSingleton<IFrontedLayoutPackageExporter, FrontedLayoutPackageExporter>();
        services.AddSingleton<IFrontedLayoutPackageImporter, FrontedLayoutPackageImporter>();
        services.AddSingleton<FrontedCustomWindowRegistrySynchronizer>();
        services.AddSingleton<FrontedLayoutPackageLegacyConverter>();
        services.AddSingleton<IFrontedLayoutPackageLegacyConverter>(sp =>
            sp.GetRequiredService<FrontedLayoutPackageLegacyConverter>());
        services.AddSingleton<BpuiPackageImportState>();

        services.AddSingleton<IFrontedPluginMetadataProvider, FrontedPluginMetadataProvider>();
        services.AddSingleton<FrontedBehaviorEventCatalog>();
        services.AddSingleton<IFrontedBehaviorService, FrontedBehaviorService>();
        services.AddSingleton<IFrontedBehaviorClipboard, FrontedBehaviorClipboard>();
        services.AddSingleton<IFrontedBehaviorControlSemanticResolver, FrontedBehaviorControlSemanticResolver>();
        services.AddSingleton<FrontedBehaviorCopyPasteService>();
        services.AddSingleton<IFrontedEventBus, FrontedEventBus>();
        services.AddSingleton<IFrontedBehaviorEventDebugService, FrontedBehaviorEventDebugService>();
        services.AddSingleton<FrontedBehaviorTriggerEvaluator>();
        services.AddSingleton<FrontedBehaviorRuntimeHostManager>();
        services.AddSingleton<IFrontedBehaviorRuntime, FrontedBehaviorRuntime>();
        services.AddSingleton<IFrontedTransitionOrchestrator, FrontedTransitionOrchestrator>();
        services.AddSingleton<FrontedNodeCatalog>();
        services.AddSingleton<FrontedNodeGraphValidator>();
        services.AddSingleton<IFrontedGraphDelayProvider, FrontedGraphDelayProvider>();
        services.AddSingleton<IFrontedNodeGraphRuntime, FrontedNodeGraphRuntime>();
        services.AddSingleton<IFrontedAnimationTargetResolver, FrontedAnimationTargetResolver>();
        services.AddSingleton<IAnimatablePropertyAdapter, BackgroundTintAnimatablePropertyAdapter>();
        services.AddSingleton<IAnimatablePropertyAdapter, ShapeAnimatablePropertyAdapter>();
        services.AddSingleton<IAnimatablePropertyAdapter, TextAnimatablePropertyAdapter>();
        services.AddSingleton<IAnimatablePropertyAdapter, GaussianBlurAnimatablePropertyAdapter>();
        services.AddSingleton<IAnimatablePropertyAdapter, FrameworkElementCommonAdapter>();
        services.AddSingleton<IAnimatablePropertyAdapterRegistry, FrontedAnimatablePropertyAdapterRegistry>();
        services.AddSingleton<IFrontedAnimationRuntime, FrontedAnimationRuntime>();

        ConfigureFrontedControls(services);
        ConfigureFrontedDesigner(services);
        ConfigureFrontedWindows(services);
    }

    private static void ConfigureFrontedControls(IServiceCollection services)
    {
        services.AddBuiltInFrontedV3Control<TextFrontedControl, TextFrontedControlConfig>(() => new TextFrontedControlConfig { Text = "Text" });
        services.AddBuiltInFrontedV3Control<LocalizedTextFrontedControl, LocalizedTextControlConfig>(() => new LocalizedTextControlConfig { LocalizationKey = "Text", FallbackText = "Localized Text" });
        services.AddBuiltInFrontedV3Control<ImageFrontedControl, ImageFrontedControlConfig>(() => new ImageFrontedControlConfig());
        services.AddBuiltInFrontedV3Control<BorderedImageFrontedControl, BorderedImageFrontedControlConfig>(() => new BorderedImageFrontedControlConfig());
        services.AddBuiltInFrontedV3Control<RectangleFrontedControl, RectangleFrontedControlConfig>(() => new RectangleFrontedControlConfig());
        services.AddBuiltInFrontedV3Control<PolygonFrontedControl, PolygonFrontedControlConfig>(() => new PolygonFrontedControlConfig());
        services.AddBuiltInFrontedV3Control<BackgroundTintRectangleFrontedControl, BackgroundTintRectangleFrontedControlConfig>(() => new BackgroundTintRectangleFrontedControlConfig());
        services.AddBuiltInFrontedV3Control<BackgroundTintPolygonFrontedControl, BackgroundTintPolygonFrontedControlConfig>(() => new BackgroundTintPolygonFrontedControlConfig());
        services.AddBuiltInFrontedV3Control<GlobalScoreRowFrontedControl, GlobalScoreRowControlConfig>(() => new GlobalScoreRowControlConfig { Cells = GlobalScoreRowCellLayoutHelper.CreateCompleteCellTemplate() });
        services.AddBuiltInFrontedV3Control<TalentTraitDisplayFrontedControl, TalentTraitDisplayControlConfig>(() => new TalentTraitDisplayControlConfig { PlayerIndex = 0, IconSize = 36 });
        services.AddBuiltInFrontedV3Control<GameProgressTextFrontedControl, GameProgressTextControlConfig>(() => new GameProgressTextControlConfig());
        services.AddBuiltInFrontedV3Control<MapNameTextFrontedControl, MapNameTextControlConfig>(() => new MapNameTextControlConfig());
        services.AddBuiltInFrontedV3Control<MapV2DisplayFrontedControl, MapV2DisplayControlConfig>(() => new MapV2DisplayControlConfig { MapKey = "ArmsFactory" });
        services.AddSingleton<IFrontedV3ControlRegistry, FrontedV3ControlRegistry>();
        services.AddSingleton<IFrontedLayoutService, FrontedLayoutService>();
        services.AddSingleton<FrontedRenderer>();
        services.AddSingleton<IFrontedRenderer>(sp => sp.GetRequiredService<FrontedRenderer>());
        services.AddSingleton<IFrontedIncrementalRenderer>(sp => sp.GetRequiredService<FrontedRenderer>());
        services.AddSingleton<FrontedBehaviorAnimationPartRenderer>();
        services.AddSingleton<IFrontedBehaviorAnimationPartRenderer>(sp => sp.GetRequiredService<FrontedBehaviorAnimationPartRenderer>());
        services.AddSingleton<IFrontedFilteredBehaviorAnimationPartRenderer>(sp => sp.GetRequiredService<FrontedBehaviorAnimationPartRenderer>());
        services.AddSingleton<BackgroundImageTintProcessor>();
    }

    private static void ConfigureFrontedDesigner(IServiceCollection services)
    {
        services.AddSingleton<FrontedDesignerPreviewAnimationScope>();
        services.AddSingleton<IFrontedDesignerLocalizationService, FrontedDesignerI18nLocalizationService>();
        services.AddSingleton<FrontedV3StyleTransferService>();
        services.AddSingleton<FrontedLayoutReferenceScanner>();
        services.AddSingleton<FrontedLayoutDesignConverter>();
        services.AddSingleton<FrontedLayoutValidator>();
        services.AddSingleton<FrontedFontFamilyOptionProvider>();
        services.AddSingleton<FrontedPackageFontManager>();
        services.AddSingleton<FrontedPropertyGridBuilder>();
        services.AddSingleton<IFrontedBindingRootProvider, DefaultFrontedBindingRootProvider>();
        services.AddSingleton<IFrontedBindingCatalogProvider, FrontedBindingReflectionCatalogProvider>();
        services.AddSingleton<FrontedBindingBrowserProvider>();
        services.AddSingleton<FrontedResourceBrowserProvider>();
        services.AddSingleton<FrontedControlDefaultConfigFactory>();
        services.AddSingleton<FrontedControlNameGenerator>();
        services.AddSingleton<FrontedDesignerLayoutCatalog>(sp =>
            new FrontedDesignerLayoutCatalog(sp.GetRequiredService<IFrontedWindowRegistry>()));
        services.AddTransient<DesignerPreviewSharedDataService>();
        services.AddSingleton<ITextSettingsNavigationService, TextSettingsNavigationService>();
        services.AddTransient<FrontedDesignerWindowViewModel>();
        services.AddTransient<FrontedDesignerWindow>();
        services.AddTransient<FrontedBindingBrowserWindowViewModel>();
        services.AddTransient<FrontedBindingBrowserWindow>();
        services.AddTransient<FrontedResourceBrowserWindowViewModel>();
        services.AddTransient<FrontedResourceBrowserWindow>();
        services.AddTransient<FrontedPackageFontManagerWindowViewModel>();
        services.AddTransient<FrontedPackageFontManagerWindow>();
        services.AddTransient<FrontedLayoutPackageExportWindowViewModel>();
        services.AddTransient<FrontedLayoutPackageExportWindow>();
        services.AddTransient<FrontedBehaviorEventDebuggerViewModel>();
        services.AddTransient<FrontedBehaviorEventDebuggerWindow>();
    }

    private static void ConfigureFrontedWindows(IServiceCollection services)
    {
        services.AddFrontedV3LayoutWindow("BpWindow", isBuiltIn: true);
        services.AddFrontedV3LayoutWindow("CutSceneWindow", isBuiltIn: true);
        services.AddFrontedV3LayoutWindow("ScoreSurWindow", isBuiltIn: true);
        services.AddFrontedV3LayoutWindow("ScoreHunWindow", isBuiltIn: true);
        services.AddFrontedV3LayoutWindow("ScoreGlobalWindow", isBuiltIn: true);
        services.AddFrontedV3LayoutWindow("GameDataWindow", isBuiltIn: true);
        services.AddFrontedV3LayoutWindow("BpOverviewWindow", isBuiltIn: true);
        services.AddFrontedV3LayoutWindow("MapV2Window", isBuiltIn: true);
    }
}
