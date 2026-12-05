using System.Reflection;
using System.IO;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using neo_bpsys_wpf.Core.Abstractions.Services;
using neo_bpsys_wpf.Core.Models.SmartBpModule;
using neo_bpsys_wpf.ProductTour;
using neo_bpsys_wpf.Services;
using neo_bpsys_wpf.ViewModels.Pages;
using neo_bpsys_wpf.Views.Pages;
using neo_bpsys_wpf.Views.Windows;
using neo_bpsys_wpf.SmartBp.Module.Abstractions;
using neo_bpsys_wpf.SmartBp.Module.Services.Recognition;

namespace neo_bpsys_wpf.SmartBp.Module;

/// <summary>
/// SmartBP 运行时模块入口。
/// </summary>
public sealed class SmartBpModuleEntryPoint : ISmartBpModuleEntryPoint, ITutorialRegistrationContributor, IDisposable
{
    private readonly object _gate = new();
    private bool _disposed;
    private PostGameRecognitionProgressSourceAdapter? _progressAdapter;
    private ServiceProvider? _serviceProvider;

    /// <inheritdoc />
    public string RegistrationId => "neo-bpsys-wpf.SmartBp.Module";

    /// <inheritdoc />
    public void RegisterTutorials(ITutorialBuilder builder)
    {
        builder.RegisterOwner<SmartBpModuleContentView>();
        builder.RegisterOwner<RegionEditorWindow>();
    }

    /// <inheritdoc />
    public object CreateSmartBpContent(IServiceProvider hostServices)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var logger = hostServices.GetService<ILogger<SmartBpModuleEntryPoint>>();
            logger?.LogInformation("Creating SmartBP module content.");
            _serviceProvider ??= BuildServices(hostServices);
            // 在创建任何 OCR 服务前完成 Paddle native runtime 的选择与加载。
            // 参照原 App.OnStartup 的 bootstrap，但所有权归 Module。
            // forceCpuOcr 恒为 false：移除 --force-cpu-ocr 强制机制，靠 bootstrap 探测回退。
            try
            {
                _serviceProvider.GetRequiredService<IPaddleRuntimeBootstrapper>().Bootstrap(forceCpu: false);
            }
            catch (Exception ex)
            {
                // Paddle is optional to the module. A broken local native runtime must
                // not prevent non-OCR SmartBP features or other providers from starting.
                logger?.LogError(ex, "Paddle runtime bootstrap failed; other SmartBP OCR providers remain available.");
                if (_serviceProvider.GetRequiredService<IPaddleRuntimeState>() is PaddleRuntime.PaddleRuntimeState runtimeState)
                    runtimeState.MarkUnavailable(ex.Message);
            }
            var view = ActivatorUtilities.CreateInstance<SmartBpModuleContentView>(_serviceProvider);
            view.DataContext = _serviceProvider.GetRequiredService<SmartBpModuleContentViewModel>();
            logger?.LogInformation("SmartBP module content created.");
            return view;
        }
    }

    /// <summary>释放模块内部服务和进度适配器；宿主桥接服务仍由宿主拥有。</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _progressAdapter?.Dispose();
            _progressAdapter = null;
            try { _serviceProvider?.Dispose(); }
            finally { _serviceProvider = null; }
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<SmartBpFeatureCommand> GetFeatureCommands()
    {
        lock (_gate)
        {
            if (_serviceProvider == null)
                return [];

            var service = _serviceProvider.GetRequiredService<ISmartBpService>();
            return
            [
                new SmartBpFeatureCommand(
                    SmartBpModuleConstants.AutoFillGameDataCommandId,
                    "AutoDetectAndFillPostGameData",
                    service.AutoFillGameDataAsync)
            ];
        }
    }

    /// <inheritdoc />
    public ISmartBpPostGameRecognitionProgressSource? GetPostGameRecognitionProgressSource()
    {
        lock (_gate)
        {
            if (_serviceProvider == null)
                return null;

            var inner = _serviceProvider.GetRequiredService<IPostGameRecognitionProgressSource>();
            return _progressAdapter ??= PostGameRecognitionProgressSourceAdapter.Create(inner);
        }
    }

    /// <summary>
    /// 构建 SmartBP 模块内部 DI 容器，并桥接宿主提供的全局服务。
    /// </summary>
    /// <param name="hostServices">宿主应用的服务容器。</param>
    /// <returns>模块内部服务容器。</returns>
    internal static ServiceProvider BuildServices(IServiceProvider hostServices)
    {
        var hostAssembly = Assembly.GetEntryAssembly();
        var hostVersion = hostAssembly?.GetName().Version?.ToString() ?? "unknown";
        var hostBuild = hostAssembly?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";
        var moduleRoot = Path.GetDirectoryName(typeof(SmartBpModuleEntryPoint).Assembly.Location) ?? "unknown";
        var moduleVersion = ReadModuleVersion(moduleRoot);
        var loggerFactory = hostServices.GetService<ILoggerFactory>();
        var logger = loggerFactory?.CreateLogger<SmartBpModuleEntryPoint>() ?? NullLogger<SmartBpModuleEntryPoint>.Instance;

        if (loggerFactory == null)
        {
            LogMissingHostService<ILoggerFactory>(logger, hostVersion, hostBuild, moduleVersion, moduleRoot);
            throw new InvalidOperationException(
                $"SmartBP module requires host service '{typeof(ILoggerFactory).FullName}' during service bridge construction.");
        }

        logger.LogInformation(
            "Building SmartBP module service container. Stage={Stage}, HostVersion={HostVersion}, HostBuild={HostBuild}, ModuleVersion={ModuleVersion}, RuntimeAbiVersion={RuntimeAbiVersion}, Rid={Rid}, ModuleRoot={ModuleRoot}",
            "ModuleServiceBridge",
            hostVersion,
            hostBuild,
            moduleVersion,
            SmartBpModuleConstants.RuntimeAbiVersion,
            SmartBpModuleConstants.Rid,
            moduleRoot);

        // 在任何 Provider 或 UI 访问静态模型注册表前绑定本次实际加载的模块目录。
        var modelPathProvider = RequireHostService<ISmartBpOcrModelPathProvider>(
            hostServices, logger, hostVersion, hostBuild, moduleVersion, moduleRoot);
        SmartBpOcrModelRegistry.ConfigurePathProvider(modelPathProvider);
        var services = new ServiceCollection();

        // 这些对象由宿主创建和拥有。AddSingleton(instance) 只登记外部实例，
        // 模块 ServiceProvider.Dispose 不会释放宿主所有的共享服务。
        services.AddSingleton(RequireHostService<ISharedDataService>(hostServices, logger, hostVersion, hostBuild, moduleVersion, moduleRoot));
        services.AddSingleton(RequireHostService<IGameGuidanceService>(hostServices, logger, hostVersion, hostBuild, moduleVersion, moduleRoot));
        services.AddSingleton(RequireHostService<ICharacterSelectionService>(hostServices, logger, hostVersion, hostBuild, moduleVersion, moduleRoot));
        services.AddSingleton(RequireHostService<ICharacterTransitionQueue>(hostServices, logger, hostVersion, hostBuild, moduleVersion, moduleRoot));
        services.AddSingleton(RequireHostService<IWindowCaptureService>(hostServices, logger, hostVersion, hostBuild, moduleVersion, moduleRoot));
        services.AddSingleton(RequireHostService<IFilePickerService>(hostServices, logger, hostVersion, hostBuild, moduleVersion, moduleRoot));
        services.AddSingleton(RequireHostService<IInfoBarService>(hostServices, logger, hostVersion, hostBuild, moduleVersion, moduleRoot));
        services.AddSingleton(RequireHostService<ISettingsHostService>(hostServices, logger, hostVersion, hostBuild, moduleVersion, moduleRoot));
        services.AddSingleton(RequireHostService<IGlobalRestartService>(hostServices, logger, hostVersion, hostBuild, moduleVersion, moduleRoot));
        services.AddSingleton(RequireHostService<IFileDownloadService>(hostServices, logger, hostVersion, hostBuild, moduleVersion, moduleRoot));
        // Paddle / CUDA runtime 实现由 Module 自持（不再从宿主桥接）。
        // 实现类位于 neo_bpsys_wpf.SmartBp.Module.PaddleRuntime 命名空间，接口位于 Core。
        services.AddSingleton<ICudaDeviceDetector, PaddleRuntime.CudaDeviceDetector>();
        services.AddSingleton<IPaddleRuntimeManifestProvider, PaddleRuntime.PaddleRuntimeManifestProvider>();
        services.AddSingleton<IPaddleRuntimeComponentService, PaddleRuntime.PaddleRuntimeComponentService>();
        services.AddSingleton<IPaddleCudaPrerequisiteSetupService, PaddleRuntime.PaddleCudaPrerequisiteSetupService>();
        services.AddSingleton<IPaddleRuntimeState, PaddleRuntime.PaddleRuntimeState>();
        services.AddSingleton<IPaddleRuntimeBootstrapper, PaddleRuntime.PaddleRuntimeBootstrapper>();
        services.AddSingleton(modelPathProvider);
        services.AddSingleton(RequireHostService<ISmartBpModuleStorageProvider>(hostServices, logger, hostVersion, hostBuild, moduleVersion, moduleRoot));
        services.AddSingleton(RequireHostService<IGitHubDownloadUrlResolver>(hostServices, logger, hostVersion, hostBuild, moduleVersion, moduleRoot));
        services.AddSingleton(RequireHostService<ISmartBpAutoRecognitionGlobalControl>(hostServices, logger, hostVersion, hostBuild, moduleVersion, moduleRoot));
        services.AddSingleton(RequireHostService<ISmartBpAutoRecognitionGlobalControlSink>(hostServices, logger, hostVersion, hostBuild, moduleVersion, moduleRoot));
        services.AddSingleton(RequireHostService<ITutorialRunner>(hostServices, logger, hostVersion, hostBuild, moduleVersion, moduleRoot));
        services.AddSingleton(loggerFactory);
        services.AddSingleton(typeof(ILogger<>), typeof(Logger<>));

        // 赛后数据 OCR 使用完整捕获帧坐标聚类；只有全流程 BP 保留可编辑识别区域。
        services.AddSingleton<PaddleOcrProvider>();
        services.AddSingleton<TesseractOcrProvider>();
        services.AddSingleton<RapidOcrNetProvider>();
        services.AddSingleton<ITesseractDataAssetManager, TesseractDataAssetManager>();
        services.AddSingleton<IRapidOcrModelManifestProvider, RapidOcrModelManifestProvider>();
        services.AddSingleton<IRapidOcrModelAssetManager, RapidOcrModelAssetManager>();
        services.AddSingleton<IOcrProvider>(provider => provider.GetRequiredService<PaddleOcrProvider>());
        services.AddSingleton<IOcrProvider>(provider => provider.GetRequiredService<TesseractOcrProvider>());
        services.AddSingleton<IOcrProvider>(provider => provider.GetRequiredService<RapidOcrNetProvider>());
        services.AddSingleton<SmartBpOcrProviderSelector>();
        services.AddSingleton<IOcrService, OcrService>();
        services.AddSingleton<SmartBpService>();
        services.AddSingleton<ISmartBpService>(provider => provider.GetRequiredService<SmartBpService>());
        services.AddSingleton<IGameDataRecognitionDebugState>(provider => provider.GetRequiredService<SmartBpService>());
        services.AddSingleton<IPostGameRecognitionProgressSource>(provider => provider.GetRequiredService<SmartBpService>());
        services.AddSingleton<ISmartBpRecognitionSettingsService, SmartBpRecognitionSettingsService>();
        services.AddSingleton<ISmartBpRecognitionRegionProfileService, SmartBpRecognitionRegionProfileService>();

        // 自动识别流水线：裁剪、OCR、候选操作，以及基于宿主槽位状态的统一对账。
        services.AddSingleton<ISmartBpRecognitionFrameCropper, SmartBpRecognitionFrameCropper>();
        services.AddSingleton<ISmartBpFrameRingBuffer, SmartBpFrameRingBuffer>();
        services.AddSingleton<ISmartBpCropChangeDetector, SmartBpCropChangeDetector>();
        services.AddSingleton<ISmartBpCharacterResolver, SmartBpCharacterResolver>();
        services.AddSingleton<ISmartBpPlayerIdentityMatcher, SmartBpPlayerIdentityMatcher>();
        services.AddSingleton<ISmartBpOcrContactSheetBuilder, SmartBpOcrContactSheetBuilder>();
        services.AddSingleton<ISmartBpOcrTextResolver, SmartBpOcrTextResolver>();
        services.AddSingleton<ISmartBpLifecycleStatusDetector, SmartBpLifecycleStatusDetector>();
        services.AddSingleton<SmartBpOcrRegionParser>();
        services.AddSingleton<ISmartBpOcrBpRecognitionService, SmartBpOcrBpRecognitionService>();
        services.AddSingleton<ISmartBpOcrSnapshotDeltaRecognitionService, SmartBpOcrSnapshotDeltaRecognitionService>();
        services.AddSingleton<SmartBpHistoricalFrameReviewService>();
        services.AddSingleton<ISmartBpReconciliationService, SmartBpReconciliationService>();
        services.AddSingleton<ISmartBpGameStateSyncService, SmartBpGameStateSyncService>();
        services.AddSingleton<SmartBpCandidateOperationBuilder>();
        services.AddSingleton<ISmartBpBusinessStateMerger, SmartBpBusinessStateMerger>();
        services.AddSingleton<ISmartBpSnapshotRecognitionPlanner, SmartBpSnapshotRecognitionPlanner>();
        services.AddSingleton<ISmartBpDetectedOperationApplier, SmartBpDetectedOperationApplier>();
        services.AddSingleton<ISmartBpSceneGateService, SmartBpSceneGateService>();
        services.AddSingleton<SmartBpAutoRecognitionCoordinator>();
        services.AddSingleton<ISmartBpAutoRecognitionCoordinator>(provider => provider.GetRequiredService<SmartBpAutoRecognitionCoordinator>());
        services.AddSingleton<ISmartBpDebugLog, SmartBpDebugLog>();
        services.AddSingleton<SmartBpModuleContentViewModel>();
        services.AddTransient<SmartBpModuleContentView>();
        ServiceProvider? provider = null;
        try
        {
            provider = services.BuildServiceProvider(new ServiceProviderOptions
            {
                ValidateOnBuild = true,
                ValidateScopes = true
            });

            // ValidateOnBuild 不会执行工厂注册。单独解析无 UI/OCR 副作用的协调服务，
            // 在 Paddle/CUDA Native Runtime bootstrap 之前验证其真实构造函数依赖。
            _ = provider.GetRequiredService<ISmartBpReconciliationService>();
            logger.LogInformation(
                "SmartBP module service container validated. Stage={Stage}, HostVersion={HostVersion}, HostBuild={HostBuild}, ModuleVersion={ModuleVersion}, RuntimeAbiVersion={RuntimeAbiVersion}, Rid={Rid}, ModuleRoot={ModuleRoot}",
                "ModuleServiceValidation",
                hostVersion,
                hostBuild,
                moduleVersion,
                SmartBpModuleConstants.RuntimeAbiVersion,
                SmartBpModuleConstants.Rid,
                moduleRoot);
            return provider;
        }
        catch (Exception ex)
        {
            provider?.Dispose();
            logger.LogError(
                ex,
                "SmartBP module DI validation failed. Stage={Stage}, HostVersion={HostVersion}, HostBuild={HostBuild}, ModuleVersion={ModuleVersion}, RuntimeAbiVersion={RuntimeAbiVersion}, Rid={Rid}, ModuleRoot={ModuleRoot}",
                "ModuleServiceValidation",
                hostVersion,
                hostBuild,
                moduleVersion,
                SmartBpModuleConstants.RuntimeAbiVersion,
                SmartBpModuleConstants.Rid,
                moduleRoot);
            throw;
        }
    }

    private static T RequireHostService<T>(
        IServiceProvider hostServices,
        ILogger logger,
        string hostVersion,
        string hostBuild,
        string moduleVersion,
        string moduleRoot) where T : class
    {
        var service = hostServices.GetService<T>();
        if (service != null)
            return service;

        LogMissingHostService<T>(logger, hostVersion, hostBuild, moduleVersion, moduleRoot);
        throw new InvalidOperationException(
            $"SmartBP module host service contract is incomplete: missing '{typeof(T).FullName}' during service bridge construction.");
    }

    private static void LogMissingHostService<T>(
        ILogger logger,
        string hostVersion,
        string hostBuild,
        string moduleVersion,
        string moduleRoot) =>
        logger.LogError(
            "SmartBP module host service contract is incomplete. MissingService={MissingService}, Stage={Stage}, HostVersion={HostVersion}, HostBuild={HostBuild}, ModuleVersion={ModuleVersion}, RuntimeAbiVersion={RuntimeAbiVersion}, Rid={Rid}, ModuleRoot={ModuleRoot}",
            typeof(T).FullName,
            "ModuleServiceBridge",
            hostVersion,
            hostBuild,
            moduleVersion,
            SmartBpModuleConstants.RuntimeAbiVersion,
            SmartBpModuleConstants.Rid,
            moduleRoot);

    private static string ReadModuleVersion(string moduleRoot)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(moduleRoot, "component.json")));
            return document.RootElement.TryGetProperty("ModuleVersion", out var version)
                ? version.GetString() ?? "unknown"
                : "unknown";
        }
        catch
        {
            return "unknown";
        }
    }
}
