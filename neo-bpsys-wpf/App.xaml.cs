using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using neo_bpsys_wpf.Core;
using neo_bpsys_wpf.Core.Abstractions.Services;
using neo_bpsys_wpf.Core.Enums;
using neo_bpsys_wpf.Core.Helpers;
using neo_bpsys_wpf.Core.Models;
using neo_bpsys_wpf.Core.Services.FrontedLayout;
using neo_bpsys_wpf.Helpers;
using neo_bpsys_wpf.Logging;
using neo_bpsys_wpf.ProductTour;
using neo_bpsys_wpf.Services.Abstractions;
using neo_bpsys_wpf.Services.SmartBpModule;
using neo_bpsys_wpf.Themes;
using neo_bpsys_wpf.Tutorial;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text;
using System.Windows;
using System.Windows.Markup;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Wpf.Ui.Appearance;
using WPFLocalizeExtension.Engine;
using Wpf.Ui;
using Wpf.Ui.Controls;

namespace neo_bpsys_wpf;

/// <summary>
/// App.xaml 的交互逻辑。
/// </summary>
public partial class App : AppBase
{
    /// <summary>
    /// 互斥锁
    /// </summary>
    private static Mutex? _mutex;

    private bool _createdNew;
    private Mutex? _diagnosticMutex;
    private bool _ownsDiagnosticMutex;
    private SmartBpModuleLifecycleLock? _smartBpModuleLifecycleLock;
    private readonly ApplicationRunDiagnostics _runDiagnostics = new(AppConstants.LogPath);

    /// <summary>在 WPF 启动和 Host 构建之前安装同步异常诊断入口。</summary>
    public App()
    {
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
    }

    private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
        => _runDiagnostics.DomainException(e);

    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
        => _runDiagnostics.UnobservedTaskException(e);

    protected override async void OnStartup(StartupEventArgs e)
    {
        if (!Environment.Is64BitProcess)
        {
            throw new PlatformNotSupportedException(
                "neo-bpsys-wpf requires an x64 process. The current process is not 64-bit.");
        }

        if (e.Args.Length == 5 && string.Equals(e.Args[0], "--install-smartbp-offline", StringComparison.Ordinal))
        {
            if (!TryAcquireSmartBpModuleLifecycleLock(showError: false))
            {
                Current.Shutdown(24);
                return;
            }
            var exitCode = await RunOfflineSmartBpInstallationAsync(e.Args[1], e.Args[2], e.Args[3], e.Args[4]);
            Current.Shutdown(exitCode);
            return;
        }

        if (e.Args.Length == 2 && string.Equals(e.Args[0], "--verify-smartbp-runtime", StringComparison.Ordinal))
        {
            if (!TryAcquireSmartBpModuleLifecycleLock(showError: false))
            {
                Current.Shutdown(24);
                return;
            }
            var exitCode = await VerifySmartBpRuntimeAsync(e.Args[1]);
            Current.Shutdown(exitCode);
            return;
        }

        //Log编码修正
        Console.OutputEncoding = Encoding.UTF8;

        CurrentLifetime = ApplicationLifetime.Initializing;
        //保证只运行一个实例
        _mutex = new Mutex(true, AppConstants.AppName, out _createdNew);
        if (!_createdNew)
        {
            var startupPackagePath = FindStartupBpuiPackagePath(e.Args);
            if (!string.IsNullOrWhiteSpace(startupPackagePath)
                && await TryForwardStartupBpuiPathAsync(startupPackagePath))
            {
                Current.Shutdown();
                return;
            }

            _ = MessageBoxHelper.ShowInfoAsync("程序已在运行\nThe program is already running",
                "Warning");
            Current.Shutdown();
            return;
        }

        if (!TryAcquireSmartBpModuleLifecycleLock(showError: true))
        {
            Current.Shutdown(24);
            return;
        }

        // 重启会提前释放单实例锁；等待旧进程归档，避免覆盖 latest 和运行状态。
        _diagnosticMutex = new Mutex(false, AppConstants.AppName + ".run-diagnostics");
        try
        {
            _ownsDiagnosticMutex = _diagnosticMutex.WaitOne(TimeSpan.FromSeconds(45));
        }
        catch (AbandonedMutexException)
        {
            _ownsDiagnosticMutex = true;
        }
        if (!_ownsDiagnosticMutex)
        {
            FileLoggerProvider.WriteDiagnostic("App", LogLevel.Warning, "Previous process still owns run diagnostics; startup canceled to preserve its logs.");
            Current.Shutdown();
            return;
        }
        _ = new FileLoggerProvider(AppConstants.LogPath, GetInitialAppLogLevel());
        _runDiagnostics.Start();

        IAppHost.Host = Host
            .CreateDefaultBuilder(e.Args)
            .ConfigureLogging(loggingBuilder =>
            {
                loggingBuilder.ClearProviders();
                // Host 不过滤；由 provider 控制普通日志，保证 Error/Critical 可达。
                loggingBuilder.AddFilter<FileLoggerProvider>(null, LogLevel.Trace);
                // 自定义文件日志：当前运行始终写入 latest.txt，正常退出时按启动时间归档为 log-{时间}.txt
                loggingBuilder.AddProvider(new FileLoggerProvider(AppConstants.LogPath, GetInitialAppLogLevel()));
            })
            .ConfigureServices(ConfigureServices)
            .Build();

        base.OnStartup(e);
        // ColorPicker 的颜色条类型是内部类型，无法在 XAML 中按类型写样式，启动时按实际类型注册。
        ColorPickerSliderStyleInitializer.EnsureInitialized();
        //设置动画帧率
        Timeline.DesiredFrameRateProperty.OverrideMetadata(
            typeof(Timeline),
            new FrameworkPropertyMetadata { DefaultValue = 100 }
        );

        //启动初始化log
        var logger = IAppHost.Host.Services.GetRequiredService<ILogger<App>>();
        logger.LogInformation("Application Started");

        CurrentLifetime = ApplicationLifetime.StartingOffline;
        //读取设置
        var settingsHostService = IAppHost.Host.Services.GetRequiredService<ISettingsHostService>();
        await settingsHostService.LoadConfig();
        IAppHost.Host.Services
            .GetRequiredService<IBpuiFileAssociationService>()
            .EnsureAssociationState(settingsHostService.Settings.AssociateBpuiFiles);
        ApplyLogLevel(settingsHostService.Settings.LogLevel);
        SyncProductTourDebugState(settingsHostService.Settings);
        settingsHostService.SettingsChanged += (_, settings) => Dispatcher.Invoke(() =>
        {
            ApplyLogLevel(settings.LogLevel);
            SyncProductTourDebugState(settings);
            LocalizeDictionary.Instance.Culture = settings.CultureInfo;
            Current.Resources["CurrentLanguage"] = XmlLanguage.GetLanguage(settings.CultureInfo.Name);
            ProductTourFontResourceHelper.Apply(settings.CultureInfo);
        });
        IAppHost.Host.Services.GetRequiredService<FrontedSharedDataBehaviorEventBridge>().Start();
        _ = IAppHost.Host.Services.GetRequiredService<IFrontedBehaviorEventDebugService>();
        // 提前订阅地图引导事件，不依赖地图页面是否已打开。
        _ = IAppHost.Host.Services.GetRequiredService<ViewModels.Pages.MapBpPageViewModel>();

        CurrentLifetime = ApplicationLifetime.StartingOnline;
        //添加不同颜色的icon到resources里面
        Current.Resources["scoreGlobal_surIcon"] = ImageHelper.GetUiImageSource("surIcon");
        Current.Resources["scoreGlobal_hunIcon"] = ImageHelper.GetUiImageSource("hunIcon");
        Current.Resources["mapBpV2_surIcon"] = ImageHelper.GetUiImageSource("surIcon");
        Current.Resources["mapBpV2_hunIcon"] = ImageHelper.GetUiImageSource("hunIcon");
        //设置图标切换跟随主题
        ApplicationThemeManager.Changed += (currentApplicationTheme, _) =>
        {
            foreach (var dict in Current.Resources.MergedDictionaries)
            {
                if (dict is not IconThemesDictionary iconThemesDictionary) continue;
                iconThemesDictionary.Theme = currentApplicationTheme;
                break;
            }
        };
        //主题初始化为深色
        ApplicationThemeManager.Apply(ApplicationTheme.Dark, Wpf.Ui.Controls.WindowBackdropType.Mica);

        //设置语言
        var settingService = IAppHost.Host.Services.GetRequiredService<ISettingsHostService>();
        LocalizeDictionary.Instance.Culture = settingService.Settings.CultureInfo;
        Application.Current.Resources["CurrentLanguage"] = XmlLanguage.GetLanguage(settingService.Settings.CultureInfo.Name);
        ProductTourFontResourceHelper.Apply(settingService.Settings.CultureInfo);

        //启动host
        await IAppHost.Host.StartAsync();
        await IAppHost.Host.Services
            .GetRequiredService<FrontedCustomWindowRegistrySynchronizer>()
            .RefreshAsync();
        var bpuiFileActivationService = IAppHost.Host.Services.GetRequiredService<IBpuiFileActivationService>();
        bpuiFileActivationService.StartListening();
        var initialPackagePath = FindStartupBpuiPackagePath(e.Args);
        if (!string.IsNullOrWhiteSpace(initialPackagePath))
        {
            _ = bpuiFileActivationService.OpenPackageAsync(initialPackagePath);
        }

        MainWindow = (FluentWindow)IAppHost.Host.Services.GetRequiredService<INavigationWindow>();

        _ = RunRemoteAnnouncementStartupAsync(
            IAppHost.Host.Services.GetRequiredService<IRemoteAnnouncementService>(), logger);

        AppStarted?.Invoke(this, EventArgs.Empty);

        CurrentLifetime = ApplicationLifetime.Running;

#if !DEBUG && !PREVIEW
        logger.LogInformation("Update checking on start up");
        await IAppHost.Host.Services.GetRequiredService<IUpdaterService>().UpdateCheck(true);
#endif
    }

    private static async Task<int> RunOfflineSmartBpInstallationAsync(
        string archivePath,
        string manifestPath,
        string signaturePath,
        string targetRoot)
    {
        IHost? host = null;
        try
        {
            // Build the existing service graph without starting hosted UI or activating SmartBP/OCR.
            host = Host.CreateDefaultBuilder(Array.Empty<string>())
                .ConfigureServices(ConfigureServices)
                .Build();
            IAppHost.Host = host;
            var manager = host.Services.GetRequiredService<SmartBpModuleManager>();
            var installed = await manager.InstallVerifiedOfflineArchiveAsync(
                archivePath,
                manifestPath,
                signaturePath,
                targetRoot);
            if (!installed)
            {
                Console.Error.WriteLine(string.IsNullOrWhiteSpace(manager.LastFailureMessage)
                    ? "SmartBP transaction installation failed. The previous module remains available."
                    : manager.LastFailureMessage);
                return 20;
            }
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"SmartBP transaction installation failed: {ex.Message}");
            return 21;
        }
        finally
        {
            if (host is not null)
            {
                host.Dispose();
                if (ReferenceEquals(IAppHost.Host, host)) IAppHost.Host = null;
            }
        }
    }

    private static async Task<int> VerifySmartBpRuntimeAsync(string moduleRoot)
    {
        IHost? host = null;
        try
        {
            // Use the same host registrations and production SmartBpModuleManager/ALC as normal startup.
            host = Host.CreateDefaultBuilder(Array.Empty<string>())
                .ConfigureServices(ConfigureServices)
                .Build();
            IAppHost.Host = host;
            var manager = host.Services.GetRequiredService<SmartBpModuleManager>();
            if (!await manager.LoadModuleFromDirectoryAsync(moduleRoot, "ReleaseArtifactVerification") ||
                manager.ModuleContent is null || string.IsNullOrWhiteSpace(manager.LoadedModuleVersion))
            {
                Console.Error.WriteLine(string.IsNullOrWhiteSpace(manager.LastFailureMessage)
                    ? "Production SmartBP module loading or DI activation failed."
                    : manager.LastFailureMessage);
                return 22;
            }

            Console.Out.WriteLine($"Production SmartBP load and DI activation succeeded for ModuleVersion {manager.LoadedModuleVersion}.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Production SmartBP runtime verification failed: {ex.Message}");
            return 23;
        }
        finally
        {
            if (host is not null)
            {
                host.Dispose();
                if (ReferenceEquals(IAppHost.Host, host)) IAppHost.Host = null;
            }
        }
    }

    private static async Task RunRemoteAnnouncementStartupAsync(
        IRemoteAnnouncementService service, ILogger<App> logger)
    {
        try
        {
            await service.InitializeFromCacheAsync();
            await service.RefreshAsync();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Remote announcements could not be initialized; application startup continues.");
        }
    }

    private bool TryAcquireSmartBpModuleLifecycleLock(bool showError)
    {
        try
        {
            _smartBpModuleLifecycleLock = SmartBpModuleLifecycleLock.Acquire(TimeSpan.FromMinutes(2));
            return true;
        }
        catch (Exception ex)
        {
            FileLoggerProvider.WriteDiagnostic("SmartBpModule", LogLevel.Warning,
                "SmartBP lifecycle ownership could not be acquired; startup or module mutation was canceled.", ex);
            if (showError)
            {
                _ = MessageBoxHelper.ShowErrorAsync(
                    $"{I18nHelper.GetLocalizedString(AppI18nDictionaries.Common, "SmartBpLifecycleLockBusy")}\n{ex.Message}");
            }
            return false;
        }
    }

    private void ReleaseSmartBpModuleLifecycleLock()
    {
        var lifecycleLock = _smartBpModuleLifecycleLock;
        _smartBpModuleLifecycleLock = null;
        lifecycleLock?.Dispose();
    }



    protected override void OnExit(ExitEventArgs e)
    {
        if (!_ownsDiagnosticMutex)
        {
            try
            {
                ReleaseSmartBpModuleLifecycleLock();
            }
            catch (Exception ex)
            {
                FileLoggerProvider.WriteDiagnostic("SmartBpModule", LogLevel.Error,
                    "Could not release SmartBP lifecycle ownership during helper shutdown.", ex);
            }
            base.OnExit(e);
            _diagnosticMutex?.Dispose();
            return;
        }
        _runDiagnostics.ShutdownRequested();
        CurrentLifetime = ApplicationLifetime.Stopping;
        try
        {
            AppStopping?.Invoke(this, EventArgs.Empty);
            var host = IAppHost.Host;
            if (host is not null)
            {
                try
                {
                    host.Services.GetService<IBpuiFileActivationService>()?.StopListening();
                    // WPF 不等待 async void OnExit。Dispatcher 已进入关闭流程，
                    // 不让停止 continuation 捕获 UI context；有期限地同步收口。
                    var context = SynchronizationContext.Current;
                    try
                    {
                        SynchronizationContext.SetSynchronizationContext(null);
                        using var stopping = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                        host.StopAsync(stopping.Token).WaitAsync(stopping.Token).GetAwaiter().GetResult();
                    }
                    catch (Exception ex)
                    {
                        // Dispose 也可能失败；先保存停止异常，避免它被二次异常覆盖。
                        FileLoggerProvider.WriteDiagnostic("App", LogLevel.Error, "Host shutdown failed or exceeded its deadline.", ex);
                        throw;
                    }
                    finally
                    {
                        SynchronizationContext.SetSynchronizationContext(context);
                    }
                }
                finally
                {
                    host.Dispose();
                    if (ReferenceEquals(IAppHost.Host, host)) IAppHost.Host = null;
                }
            }
            base.OnExit(e);
            if (_runDiagnostics.ShutdownCompleted())
            {
                FileLoggerProvider.WriteDiagnostic("App", LogLevel.Information, "Application Closed. Shutdown work completed.");
                FileLoggerProvider.FinalizeRun();
            }
        }
        catch (Exception ex)
        {
            FileLoggerProvider.WriteDiagnostic("App", LogLevel.Error, "Application shutdown failed; clean shutdown was not recorded.", ex);
            throw;
        }
        finally
        {
            if (_ownsDiagnosticMutex)
            {
                _diagnosticMutex?.ReleaseMutex();
                _ownsDiagnosticMutex = false;
            }
            _diagnosticMutex?.Dispose();
            try
            {
                ReleaseSmartBpModuleLifecycleLock();
            }
            catch (Exception ex)
            {
                FileLoggerProvider.WriteDiagnostic("SmartBpModule", LogLevel.Error,
                    "Could not release SmartBP lifecycle ownership cleanly.", ex);
            }
        }
    }

    /// <inheritdoc/>
    public override void Restart() => Restart(null);

    /// <summary>
    /// 重启应用程序，可附加额外的命令行参数。
    /// </summary>
    /// <param name="additionalArgs">要附加到新进程的命令行参数；为 <see langword="null"/> 时不附加额外参数，直接用当前进程参数重启。</param>
    public void Restart(string[]? additionalArgs)
    {
        FileLoggerProvider.WriteDiagnostic("App", LogLevel.Information, "Application Restart requested.");
        var exePath = ResourceAssembly.Location.Replace(".dll", ".exe");

        // 保留当前进程的命令行参数（跳过可执行文件路径）
        var args = new List<string>(Environment.GetCommandLineArgs().Skip(1));

        if (additionalArgs is not null)
        {
            foreach (var arg in additionalArgs)
            {
                args.Add(arg);
            }
        }

        // 释放互斥锁，允许新进程获取单实例锁
        _mutex?.Close();

        // 启动新进程；UseShellExecute=false 与 CreateNoWindow=true 确保 WPF 进程不创建控制台窗口
        var startInfo = new ProcessStartInfo(exePath)
        {
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var arg in args)
        {
            startInfo.ArgumentList.Add(arg);
        }
        Process.Start(startInfo);

        Current.Shutdown();
    }

    /// <summary>
    /// 以管理员权限（UAC 提升）重启应用程序。
    /// </summary>
    /// <remarks>
    /// 通过 ShellExecute 配合 <c>Verb=runas</c> 唤起 UAC 提权提示。
    /// 若用户在 UAC 提示中拒绝，将抛出 <see cref="System.ComponentModel.Win32Exception"/>
    /// （错误码 <c>ERROR_CANCELLED</c> = 1223），调用方应捕获并提示用户。
    /// 重启流程与 <see cref="Restart()"/> 一致：释放单实例互斥锁后启动新进程，再关闭当前进程。
    /// </remarks>
    /// <exception cref="System.ComponentModel.Win32Exception">
    /// 用户拒绝 UAC 提权，或系统无法启动提升后的进程。
    /// </exception>
    public void RestartAsAdmin()
    {
        FileLoggerProvider.WriteDiagnostic("App", LogLevel.Information, "Application RestartAsAdmin requested.");
        var exePath = ResourceAssembly.Location.Replace(".dll", ".exe");

        // 保留当前进程的命令行参数（跳过可执行文件路径）
        var args = Environment.GetCommandLineArgs().Skip(1);

        // 释放互斥锁，允许新进程获取单实例锁
        _mutex?.Close();

        // UseShellExecute=true 配合 Verb=runas 唤起 UAC 提权提示；
        // 此时 ArgumentList 不可用，必须手动拼装并转义参数到 Arguments
        var startInfo = new ProcessStartInfo(exePath)
        {
            UseShellExecute = true,
            Verb = "runas",
            Arguments = string.Join(' ', args.Select(QuoteArgument))
        };

        Process.Start(startInfo);

        Current.Shutdown();
    }

    /// <summary>
    /// 对命令行参数进行转义，使其经 <see cref="ProcessStartInfo.Arguments"/> 传递后仍保持原义。
    /// 实现遵循 <c>CommandLineToArgvW</c> 的解析规则：把参数用双引号包裹，
    /// 并对引号前的反斜杠与参数结尾的反斜杠按 2n / 2n+1 规则成倍转义。
    /// </summary>
    /// <param name="arg">原始参数。</param>
    /// <returns>转义后的参数文本。</returns>
    private static string QuoteArgument(string arg)
    {
        if (arg.Length == 0) return "\"\"";
        if (arg.IndexOfAny([' ', '\t', '\n', '\v', '"']) < 0) return arg;

        var builder = new StringBuilder(arg.Length + 2);
        builder.Append('"');
        var backslashes = 0;
        foreach (var character in arg)
        {
            if (character == '\\')
            {
                backslashes++;
                continue;
            }

            if (character == '"')
            {
                builder.Append('\\', (backslashes * 2) + 1);
                builder.Append('"');
            }
            else
            {
                builder.Append('\\', backslashes);
                builder.Append(character);
            }

            backslashes = 0;
        }

        builder.Append('\\', backslashes * 2);
        builder.Append('"');
        return builder.ToString();
    }

    /// <summary>
    /// 当应用抛出异常但未被处理时发生。
    /// </summary>
    private void OnDispatcherUnhandledException(
        object sender,
        DispatcherUnhandledExceptionEventArgs e
    )
    {
        // 不做异步 UI 操作、不设置 Handled，保持原有异常传播语义。
        _runDiagnostics.DispatcherException(e.Exception);
    }

    /// <inheritdoc/>
    public override void ShutDown()
    {
        Current.Shutdown();
    }

    /// <inheritdoc/>
    public override event EventHandler? AppStarted;

    /// <inheritdoc/>
    public override event EventHandler? AppStopping;

    /// <summary>
    /// 立即应用新的日志级别。
    /// </summary>
    public static void ApplyLogLevel(AppLogLevel logLevel)
    {
        FileLoggerProvider.SetLevel(GetEffectiveLogLevel(logLevel));
    }

    /// <summary>
    /// 将 <see cref="Settings.IsProductTourDebugEnabled"/> 同步到运行期的 <see cref="ProductTourOptions.IsDebugWindowEnabled"/>。
    /// 设置加载完成或用户在设置页切换后均调用此方法，使产品导览调试窗口的启停以 Settings 为准。
    /// </summary>
    /// <param name="settings">当前生效的应用设置。</param>
    public static void SyncProductTourDebugState(Settings settings)
    {
        IAppHost.Host?.Services.GetService<ProductTourOptions>()?.IsDebugWindowEnabled =
            settings.IsProductTourDebugEnabled;
    }

    /// <summary>
    /// 获取当前构建实际使用的日志级别。
    /// </summary>
    /// <param name="configuredLevel">用户配置的日志级别。</param>
    /// <returns>当前构建实际生效的日志级别。</returns>
    public static AppLogLevel GetEffectiveLogLevel(AppLogLevel configuredLevel)
    {
#if DEBUG || PREVIEW
        return AppLogLevel.Information;
#else
        return configuredLevel;
#endif
    }

    /// <summary>
    /// 获取当前构建是否允许用户修改日志级别。
    /// </summary>
    public static bool IsLogLevelUserConfigurable
    {
        get
        {
#if DEBUG || PREVIEW
            return false;
#else
            return true;
#endif
        }
    }

    /// <summary>
    /// 从 <see cref="AppConstants.ConfigFilePath"/> 读取持久化的日志级别；读取失败时返回 <see cref="AppLogLevel.Warning"/>。
    /// </summary>
    /// <returns>持久化的应用日志级别。</returns>
    private static AppLogLevel GetInitialAppLogLevel()
    {
        try
        {
            if (!File.Exists(AppConstants.ConfigFilePath))
            {
                return GetEffectiveLogLevel(AppLogLevel.Warning);
            }

            using var stream = File.OpenRead(AppConstants.ConfigFilePath);
            using var document = JsonDocument.Parse(stream);
            if (!document.RootElement.TryGetProperty("LogLevel", out var levelElement))
            {
                return GetEffectiveLogLevel(AppLogLevel.Warning);
            }

            var levelText = levelElement.GetString();
            return GetEffectiveLogLevel(
                Enum.TryParse<AppLogLevel>(levelText, ignoreCase: true, out var logLevel)
                    ? logLevel
                    : AppLogLevel.Warning);
        }
        catch
        {
            return GetEffectiveLogLevel(AppLogLevel.Warning);
        }
    }

    private static string? FindStartupBpuiPackagePath(IEnumerable<string> args)
    {
        return args
            .Select(arg => arg.Trim().Trim('"'))
            .FirstOrDefault(arg => string.Equals(Path.GetExtension(arg), ".bpui", StringComparison.OrdinalIgnoreCase));
    }

    private static async Task<bool> TryForwardStartupBpuiPathAsync(string packagePath)
    {
        try
        {
            await using var pipe = new System.IO.Pipes.NamedPipeClientStream(
                ".",
                AppConstants.AppName + ".bpui-open",
                System.IO.Pipes.PipeDirection.Out,
                System.IO.Pipes.PipeOptions.Asynchronous);
            await pipe.ConnectAsync(1500);
            await using var writer = new StreamWriter(pipe) { AutoFlush = true };
            await writer.WriteLineAsync(packagePath);
            return true;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException)
        {
            return false;
        }
    }
}
