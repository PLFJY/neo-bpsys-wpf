using neo_bpsys_wpf.Core.Services.Runtime;
using System.IO;
using System.Net.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using neo_bpsys_wpf.Core.Abstractions.Services;
using neo_bpsys_wpf.Core.Extensions.Registry;
using neo_bpsys_wpf.Core;
using neo_bpsys_wpf.Core.Models.FrontedLayout;
using neo_bpsys_wpf.Core.Models.FrontedLayout.Behaviors;
using neo_bpsys_wpf.Core.Services;
using neo_bpsys_wpf.Core.Services.Archives;
using neo_bpsys_wpf.Core.Services.FrontedLayout;
using neo_bpsys_wpf.Core.Services.FrontedLayout.V3;
using neo_bpsys_wpf.Controls.FrontedLayout;
using neo_bpsys_wpf.Services.Abstractions;
using neo_bpsys_wpf.Services;
using neo_bpsys_wpf.Services.FrontedDesigner;
using neo_bpsys_wpf.Services.Scene3D;
using neo_bpsys_wpf.Services.SmartBpModule;
using neo_bpsys_wpf.Services.Spout2;
using neo_bpsys_wpf.ProductTour;
using neo_bpsys_wpf.Tutorial;
using neo_bpsys_wpf.ViewModels;
using neo_bpsys_wpf.ViewModels.Pages;
using neo_bpsys_wpf.ViewModels.Windows;
using neo_bpsys_wpf.Views.Pages;
using neo_bpsys_wpf.Views.Windows;
using Wpf.Ui;
using Wpf.Ui.DependencyInjection;
using IContentDialogService = neo_bpsys_wpf.Core.Abstractions.Services.IContentDialogService;
using ISnackbarService = neo_bpsys_wpf.Core.Abstractions.Services.ISnackbarService;
using ContentDialogService = neo_bpsys_wpf.Services.ContentDialogService;
using SnackbarService = neo_bpsys_wpf.Services.SnackbarService;


namespace neo_bpsys_wpf;

public partial class App
{
    private static void ConfigureServices(HostBuilderContext context, IServiceCollection services)
    {
        services.AddNavigationViewPageProvider();
        services.AddProductTour();
        services.AddSingleton<ITutorialLanguageService, NeoBpsysTutorialLanguageService>();
        services.AddSingleton<ITutorialTextProvider, NeoBpsysTutorialTextProvider>();
        services.AddSingleton<ITutorialAvatarProvider, AliceTutorialAvatarProvider>();
        services.AddSingleton<ITutorialContentResolver, NeoBpsysTutorialContentResolver>();

        //App Host
        services.AddHostedService<ApplicationHostService>();

        // Theme manipulation
        services.AddSingleton<IThemeService, ThemeService>();

        // TaskBar manipulation
        services.AddSingleton<ITaskBarService, TaskBarService>();

        services.AddHttpClient("FileDownloads", client => client.Timeout = Timeout.InfiniteTimeSpan);
        services.AddHttpClient("RemoteAnnouncements", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(6);
            client.DefaultRequestHeaders.UserAgent.ParseAdd(
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        })
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler ());
        services.AddSingleton<IRemoteAnnouncementService, RemoteAnnouncementService>();
        services.AddSingleton<AnnouncementCenterViewModel>();
        services.AddSingleton<IFileDownloadService>(serviceProvider =>
        {
            var httpClientFactory = serviceProvider.GetRequiredService<IHttpClientFactory>();
            return new FileDownloadService(
                () => httpClientFactory.CreateClient("FileDownloads"));
        });

        //UpdaterService
        services.AddSingleton<IUpdaterService, UpdaterService>();
        services.AddSingleton<IGlobalRestartService, GlobalRestartService>();

        // 进程权限检测（供 FocusKeeper 等需要跨进程注入的插件使用）
        services.AddSingleton<IElevationService, ElevationService>();

        // App-owned navigation service, independent of WPF-UI's NavigationView contract.
        services.AddSingleton<Services.NavigationService>();
        services.AddSingleton<IBackendNavigationService>(sp => sp.GetRequiredService<Services.NavigationService>());
        services.AddSingleton<INavigationService, WpfUiNavigationServiceAdapter>();

        // SharedDataServices
        services.AddSingleton<ISharedDataService, SharedDataService>();

        //MatchScoreService
        services.AddSingleton<IMatchScoreService, MatchScoreService>();

        // HomeTeam window with navigation
        services.AddSingleton<MainWindow>(sp => new MainWindow(
            sp.GetRequiredService<IBackendNavigationService>(),
            sp.GetRequiredService<IInfoBarService>(),
            sp.GetRequiredService<ISnackbarService>(),
            sp.GetRequiredService<IContentDialogService>(),
            sp.GetRequiredService<ISettingsHostService>(),
            sp.GetRequiredService<IOnboardingCoordinator>(),
            sp.GetRequiredService<ITutorialRunner>(),
            sp.GetRequiredService<ILogger<MainWindow>>()
        )
        {
            DataContext = sp.GetRequiredService<MainWindowViewModel>(),
        });
        services.AddSingleton<MainWindowViewModel>();
        // ClassicMode Window
        services.AddSingleton<ClassicBackendWindow>();

        //FrontedWindowService
        services.AddSingleton<IFrontedWindowService, FrontedWindowService>();

        // 角色选择服务
        services.AddSingleton<FrontedCharacterTransitionQueue>();
        services.AddSingleton<ICharacterTransitionQueue>(sp => sp.GetRequiredService<FrontedCharacterTransitionQueue>());
        services.AddSingleton<IFrontedCharacterPresentationService>(sp => sp.GetRequiredService<FrontedCharacterTransitionQueue>());
        services.AddSingleton<CharacterSelectionService>();
        services.AddSingleton<ICharacterSelectionService>(sp => sp.GetRequiredService<CharacterSelectionService>());

        //Tool Services
        services.AddSingleton<IFilePickerService, FilePickerService>();
        services.AddSingleton<IGitHubDownloadUrlResolver, GitHubDownloadUrlResolver>();
        services.AddSingleton<IArchiveService, SevenZipArchiveService>();
        services.AddSingleton<IInfoBarService, InfoBarService>();
        services.AddSingleton<ISnackbarService, SnackbarService>();
        services.AddSingleton<IContentDialogService, ContentDialogService>();
        services.AddSingleton<IWindowCaptureService, WindowCaptureService>();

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

        //Additional Feature Services
        services.AddSingleton<IGameGuidanceService, GameGuidanceService>();
        services.AddSingleton<ISettingsMigrationService, SettingsMigrationService>();
        services.AddSingleton<ILegacyV2ConfigDetector, LegacyV2ConfigDetector>();
        services.AddSingleton<FrontedLayoutPackageLegacyConverter>();
        services.AddSingleton<ILegacyV2StartupMigrationService, LegacyV2StartupMigrationService>();
        services.AddSingleton<ISettingsHostService, SettingsHostService>();
        services.AddSingleton<ISpout2WindowBridgeService>(sp => new Spout2WindowBridgeService(
            sp.GetRequiredService<IFrontedWindowService>(),
            sp.GetRequiredService<IFrontedWindowRegistry>(),
            sp.GetRequiredService<ILogger<Spout2WindowBridgeService>>(),
            PrepareSpout2SettingsPath()));
        services.AddHostedService<Spout2WindowBridgeHostedService>();
        services.AddSingleton<IFrontedImageSafetyService, FrontedImageSafetyService>();
        services.AddSingleton<IFrontedResourceResolver, FrontedResourceResolver>();
        services.AddSingleton<IFrontedLocalResourceStore, FrontedLocalResourceStore>();
        services.AddSingleton<IFrontedUserLayoutStore, FrontedUserLayoutStore>();
        services.AddSingleton<IFrontedWindowLayoutOptionsService, FrontedWindowLayoutOptionsService>();
        services.AddSingleton<IFrontedWindowRegistry, neo_bpsys_wpf.Core.Services.Registry.FrontedWindowRegistryService>();
        services.AddSingleton<IFrontedLayoutPackageManager>(sp => new FrontedLayoutPackageManager(
            sp.GetRequiredService<ILogger<FrontedLayoutPackageManager>>(),
            key => Helpers.I18nHelper.GetLocalizedString(Helpers.AppI18nDictionaries.FrontManage, key)));
        services.AddSingleton<IFrontedLayoutPackageExporter, FrontedLayoutPackageExporter>();
        services.AddSingleton<IFrontedLayoutPackageImporter, FrontedLayoutPackageImporter>();
        services.AddSingleton<FrontedCustomWindowRegistrySynchronizer>();
        services.AddSingleton<IFrontedLayoutPackageLegacyConverter>(sp =>
            sp.GetRequiredService<FrontedLayoutPackageLegacyConverter>());
        LegacyConvertMessageHelper.LocalizeTemplate = key => Helpers.I18nHelper.GetLocalizedString(Helpers.AppI18nDictionaries.FrontManage, key);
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
        // SharedData bridge: creates once, subscribes to attributed events on startup
        services.AddSingleton<FrontedSharedDataBehaviorEventBridge>(sp =>
        {
            var bridge = new FrontedSharedDataBehaviorEventBridge(
                sp.GetRequiredService<ISharedDataService>(),
                sp.GetRequiredService<IFrontedEventBus>(),
                sp.GetRequiredService<ILogger<FrontedSharedDataBehaviorEventBridge>>(),
                sp.GetRequiredService<IGameGuidanceService>(),
                sp.GetRequiredService<ICharacterSelectionService>());
            bridge.Start();
            return bridge;
        });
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
        services.AddSingleton<FrontedDesignerPreviewAnimationScope>();
        services.AddSingleton<IFrontedDesignerLocalizationService, FrontedDesignerI18nLocalizationService>();
        services.AddSingleton<BackgroundImageTintProcessor>();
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
        services.AddSingleton<IPluginService, PluginService>();
        services.AddSingleton<IPluginMarketService, PluginMarketService>();
        services.AddSingleton<IPluginMarketCatalogCache, PluginMarketCatalogCache>();
        services.AddSingleton<IPluginInstallService, PluginInstallService>();
        services.AddSingleton<IBpuiFileAssociationService, BpuiFileAssociationService>();
        services.AddSingleton<BpuiPackageImportState>();
        services.AddSingleton<IBpuiFileActivationService, BpuiFileActivationService>();

        services.AddSingleton(sp =>
        {
            NeoBpsysTutorialRegistration.Register(
                sp.GetRequiredService<ITutorialPackageRegistry>(),
                sp.GetRequiredService<ITutorialSequenceRegistry>(),
                sp.GetRequiredService<ITutorialFlowRegistry>());
            return new ProductTourRegistrationMarker();
        });

        //Views and ViewModels
        //Windows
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
        services.AddTransient<FreeInGameScoreEditorWindow>();
        services.AddTransient<FreeGlobalScoreEditorWindow>();

        //Pages
        //Internal
        services.AddBackendPage<HomePage, HomePageViewModel>();
        services.AddBackendPage<TeamInfoPage, TeamInfoPageViewModel>();
        services.AddBackendPage<MapBpPage, MapBpPageViewModel>();
        services.AddBackendPage<BanHunPage, BanHunPageViewModel>();
        services.AddBackendPage<BanSurPage, BanSurPageViewModel>();
        services.AddBackendPage<PickPage, PickPageViewModel>();
        services.AddBackendPage<TalentPage, TalentPageViewModel>();
        services.AddBackendPage<ScorePage, ScorePageViewModel>();
        services.AddBackendPage<GameDataPage, GameDataPageViewModel>();
        //External
        services.AddBackendPage<SettingPage, SettingPageViewModel>();
        services.AddBackendPage<FrontManagePage, FrontManagePageViewModel>();
        services.AddBackendPage<PluginPage, PluginPageViewModel>();
        services.AddBackendPage<SmartBpPage, SmartBpPageViewModel>();
        services.AddBackendPage<Spout2WindowBridgePage, Spout2WindowBridgePageViewModel>();
        services.AddBackendPage<Scene3DPage, Scene3DPageViewModel>();
        services.AddSingleton<Scene3DWorkbenchWindowService>();
        services.AddTransient<Scene3DWorkbenchWindow>();

        // 注册内置 v3 Layout 前台窗口（Canonical ID = LocalId，无 PackageId）
        services.AddFrontedV3LayoutWindow("BpWindow", isBuiltIn: true);
        services.AddFrontedV3LayoutWindow("CutSceneWindow", isBuiltIn: true);
        services.AddFrontedV3LayoutWindow("ScoreSurWindow", isBuiltIn: true);
        services.AddFrontedV3LayoutWindow("ScoreHunWindow", isBuiltIn: true);
        services.AddFrontedV3LayoutWindow("ScoreGlobalWindow", isBuiltIn: true);
        services.AddFrontedV3LayoutWindow("GameDataWindow", isBuiltIn: true);
        services.AddFrontedV3LayoutWindow("BpOverviewWindow", isBuiltIn: true);
        services.AddFrontedV3LayoutWindow("MapV2Window", isBuiltIn: true);

        // 3D 场景：角色下载、场景资源管理及工作台与输出窗口共享状态
        services.AddAspNetCoreRuntime();
        services.AddSingleton<Scene3DHostService>();
        services.AddSingleton<Scene3DSceneTransformService>();
        services.AddHostedService(sp => sp.GetRequiredService<Scene3DHostService>());
        services.AddSingleton<Scene3DWebStateService>();
        services.AddSingleton<CharacterModelCatalog>();
        services.AddSingleton<Scene3DCharacterDownloadService>();
        services.AddSingleton<Scene3DSceneConfigurations>();
        services.AddSingleton<Scene3DContentService>();
        services.AddSingleton<Scene3DCameraService>();
        services.AddSingleton<Scene3DCharacterService>();
        services.AddSingleton<Scene3DLightingService>();
        services.AddSingleton<Scene3DRenderSettingsService>();
        services.AddSingleton<Scene3DSkyService>();
        services.AddSingleton<Scene3DWeatherService>();
        services.AddSingleton<Scene3DGuideCameraService>();
        services.AddSingleton<Scene3DDirectorService>();
        services.AddTransient<Scene3DDirectorWindow>();

        PluginService.InitializePlugins(context, services);
    }

    private static string PrepareSpout2SettingsPath()
    {
        Directory.CreateDirectory(AppConstants.AppDataPath);
        var settingsPath = Path.Combine(AppConstants.AppDataPath, "Spout2WindowBridgeSettings.json");
        var legacySettingsPath = Path.Combine(
            AppConstants.PluginConfigsPath,
            "neo_bpsys_wpf.Spout2WindowBridge",
            "Spout2WindowBridgeSettings.json");
        if (!File.Exists(settingsPath) && File.Exists(legacySettingsPath))
        {
            File.Copy(legacySettingsPath, settingsPath);
        }

        return settingsPath;
    }
}

internal sealed class ProductTourRegistrationMarker;
