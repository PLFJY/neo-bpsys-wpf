using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Net.Http;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using neo_bpsys_wpf.Core;
using neo_bpsys_wpf.Core.Abstractions.Services;
using neo_bpsys_wpf.Core.Models;
using neo_bpsys_wpf.Core.Models.Archives;
using neo_bpsys_wpf.Core.Models.SmartBpModule;
using neo_bpsys_wpf.ProductTour;

namespace neo_bpsys_wpf.Services.SmartBpModule;

/// <summary>
/// 负责加载、校验、安装和持久化 SmartBP 模块。
/// </summary>
public sealed partial class SmartBpModuleManager : IDisposable
{
    private readonly SemaphoreSlim _moduleLoadGate = new(1, 1);
    private readonly SemaphoreSlim _moduleLifecycleGate = new(1, 1);
    private readonly object _loadRequestSync = new();
    private string? _activeLoadTarget;
    private Task<bool>? _activeLoadRequest;
    private string? _currentLifecycleOperationId;
    private volatile bool _hasRuntimeLoadStarted;
    private int _disposed;
    private Exception? _moduleStateReadError;
    private Exception? _movePendingReadError;

    /// <summary>在宿主退出时释放模块拥有的容器和订阅，不卸载程序集或正在使用的原生 DLL。</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (!_moduleLoadGate.Wait(0))
        {
            // Stop an already-created module immediately, even while migration I/O is pending.
            // The loader still owns field cleanup in its finally block.
            (Volatile.Read(ref _entryPoint) as IDisposable)?.Dispose();
            return;
        }
        try { ReleaseModule(); }
        finally { _moduleLoadGate.Release(); }
    }

    private void ReleaseModule()
    {
        if (_postGameRecognitionProgressSource is not null)
            _postGameRecognitionProgressSource.ProgressChanged -= OnPostGameRecognitionProgressChanged;
        try { (_entryPoint as IDisposable)?.Dispose(); }
        finally
        {
            _entryPoint = null;
            LoadedModuleVersion = null;
            ModuleContent = null;
            _featureCommands = [];
            _postGameRecognitionProgressSource = null;
        }
    }

    private const string ModuleManifestAssetName = "SmartBpModuleManifest.json";
    private const string ModuleManifestFallbackBaseUrl = "https://smartbp-module-manifest.plfjy.top/";
    private const string ModuleRegistrySubKey = @"Software\neo-bpsys-wpf\SmartBpModule";
    private const string ModuleRegistryRootValueName = "ModuleRoot";
    private const string PendingArchiveImportDirectoryName = "SmartBpModulePending";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    private static readonly string[] KnownOcrModelKeys =
    [
        "zh-cn-v5-mobile",
        "en-v4-mobile",
        "ja-v4-mobile",
        "zh-cn-v4",
        "zh-cn-v3-slim"
    ];

    private static readonly IReadOnlySet<string> ManagedAssetRootNames =
        new HashSet<string>(SmartBpManagedAssetCatalog.RootPaths, StringComparer.OrdinalIgnoreCase);

    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<SmartBpModuleManager> _logger;
    private readonly ISettingsHostService _settingsHostService;
    private readonly IArchiveService _archiveService;
    private readonly IFileDownloadService _fileDownloadService;
    private readonly SmartBpReleaseAssetCoordinator? _releaseAssetCoordinator;
    private static readonly object NativeSearchPathSync = new();
    private static readonly HashSet<string> RegisteredNativeSearchDirectories = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, IntPtr> PreloadedNativeLibraries = new(StringComparer.OrdinalIgnoreCase);
    private ISmartBpModuleEntryPoint? _entryPoint;
    private IReadOnlyList<SmartBpFeatureCommand> _featureCommands = [];
    private ISmartBpPostGameRecognitionProgressSource? _postGameRecognitionProgressSource;
    private bool _isModuleVersionOutdated;
    private IFileDownloadOperation? _currentModuleDownload;
    private CancellationTokenSource? _currentCancellableOperation;

    /// <summary>
    /// 初始化 <see cref="SmartBpModuleManager"/> 类的新实例。
    /// </summary>
    /// <param name="serviceProvider">宿主服务提供程序。</param>
    /// <param name="logger">日志记录器。</param>
    /// <param name="settingsHostService">设置宿主服务。</param>
    /// <param name="archiveService">压缩包解压服务。</param>
    /// <param name="fileDownloadService">统一文件下载服务。</param>
    /// <param name="releaseAssetCoordinator">可选的当前发布资产协调器。</param>
    public SmartBpModuleManager(
        IServiceProvider serviceProvider,
        ILogger<SmartBpModuleManager> logger,
        ISettingsHostService settingsHostService,
        IArchiveService archiveService,
        IFileDownloadService fileDownloadService,
        SmartBpReleaseAssetCoordinator? releaseAssetCoordinator = null)
    {
        _serviceProvider = serviceProvider;
        _logger = logger;
        _settingsHostService = settingsHostService;
        _archiveService = archiveService;
        _fileDownloadService = fileDownloadService;
        _releaseAssetCoordinator = releaseAssetCoordinator;
        ModuleRoot = ReadState()?.ModuleRoot is { Length: > 0 } activeRoot
            ? activeRoot
            : GetDefaultModuleRoot();
    }

    /// <summary>
    /// 模块加载状态变化时触发。
    /// </summary>
    public event EventHandler? ModuleStateChanged;

    /// <summary>
    /// 模块包下载状态变化时触发。
    /// </summary>
    public event EventHandler? DownloadStateChanged;

    /// <summary>
    /// 获取模块包是否正在下载或等待恢复。
    /// </summary>
    public bool IsDownloading => _currentModuleDownload?.State
        is FileDownloadState.Downloading or FileDownloadState.Paused;

    /// <summary>获取在线模块下载、清单获取或归档准备流程是否仍在运行。</summary>
    public bool IsModuleDownloadWorkflowActive => _currentCancellableOperation is not null;

    /// <summary>
    /// 获取模块包下载是否已暂停。
    /// </summary>
    public bool IsDownloadPaused => _currentModuleDownload?.State == FileDownloadState.Paused;

    /// <summary>
    /// 获取模块包下载的最新进度快照。
    /// </summary>
    public FileDownloadProgress ModuleDownloadProgress =>
        _currentModuleDownload?.Progress ?? FileDownloadProgress.Empty;

    /// <summary>获取正在使用的模块发布下载来源。</summary>
    public string CurrentModuleDownloadSource { get; private set; } = string.Empty;

    /// <summary>获取模块下载流程当前阶段的本地化资源键。</summary>
    public string CurrentModuleDownloadPhaseKey { get; private set; } = "SmartBpModuleDownloadPhaseIdle";

    private void SetModuleDownloadPhase(string phaseKey)
    {
        CurrentModuleDownloadPhaseKey = phaseKey;
        DownloadStateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void SetModuleDownloadSource(string source)
    {
        CurrentModuleDownloadSource = source;
        DownloadStateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 暂停当前模块包下载。
    /// </summary>
    public void PauseDownload() => _currentModuleDownload?.Pause();

    /// <summary>
    /// 恢复当前模块包下载。
    /// </summary>
    public void ResumeDownload() => _currentModuleDownload?.Resume();

    /// <summary>
    /// 取消当前模块包下载并保留部分文件以供下次续传。
    /// </summary>
    public void CancelDownload()
    {
        _currentCancellableOperation?.Cancel();
        _currentModuleDownload?.Cancel();
    }

    /// <summary>
    /// 已加载模块的本地版本低于远程发布标签要求的版本时触发。
    /// 该检查在模块加载成功后异步进行，不会阻塞加载流程。
    /// </summary>
    public event EventHandler<ModuleVersionOutdatedEventArgs>? ModuleVersionOutdated;

    /// <summary>
    /// 获取已加载的模块内容对象。
    /// </summary>
    public object? ModuleContent { get; private set; }

    /// <summary>
    /// 获取当前进程实际尝试加载或已加载的模块根目录。模块运行时开始加载后此路径保持冻结。
    /// </summary>
    public string ModuleRoot { get; private set; }

    /// <summary>获取本进程当前模块运行时使用的根目录。</summary>
    public string ActiveModuleRoot => ModuleRoot;

    /// <summary>获取用户首选的模块安装目录。</summary>
    public string PreferredModuleRoot => GetPreferredModuleRoot();

    /// <summary>获取已准备但尚未激活的模块目标目录。</summary>
    public string? PendingModuleRoot => ReadState()?.PendingModuleRoot ?? ReadMovePendingState()?.TargetRoot;

    /// <summary>获取本次成功加载时已验证的模块版本；无需再次读取模块清单。</summary>
    public string? LoadedModuleVersion { get; private set; }

    /// <summary>
    /// 获取模块是否已加载且版本未过时。
    /// 版本过旧时返回 <see langword="false"/>，使全局表现为模块未加载。
    /// </summary>
    public bool IsModuleLoaded => _entryPoint != null && ModuleContent != null && !_isModuleVersionOutdated;

    /// <summary>
    /// 获取模块程序集是否已物理加载（不考虑版本是否过时）。
    /// 仅用于内部安装/替换流程中判断是否需要暂存到下次重启。
    /// </summary>
    private bool IsModulePhysicallyLoaded => _hasRuntimeLoadStarted;

    /// <summary>
    /// 获取已加载模块的版本是否低于远程发布标签要求的版本。
    /// </summary>
    public bool IsModuleVersionOutdated => _isModuleVersionOutdated;

    /// <summary>
    /// 获取远程发布标签要求的最小兼容版本号；版本未过旧时为 <see langword="null"/>。
    /// </summary>
    public string? RequiredModuleVersion { get; private set; }

    /// <summary>
    /// 调试用：手动设置模块版本过旧状态，用于验证更新遮罩和全局降级表现。
    /// 仅在调试构建下有效。
    /// </summary>
    /// <param name="outdated">是否标记为版本过旧。</param>
    /// <param name="requiredVersion">模拟的要求版本号。</param>
    public void SetVersionOutdatedForDebug(bool outdated, string requiredVersion = "999.0.0")
    {
#if DEBUG
        _isModuleVersionOutdated = outdated;
        RequiredModuleVersion = outdated ? requiredVersion : null;
        ModuleStateChanged?.Invoke(this, EventArgs.Empty);
#endif
    }

    /// <summary>
    /// 获取最近一次模块加载或校验失败消息。
    /// </summary>
    public string LastFailureMessage { get; private set; } = string.Empty;

    /// <summary>获取模块文件是否不完整或启动恢复失败，需要重新安装修复。</summary>
    public bool IsModuleRepairRequired { get; private set; }

    /// <summary>获取最近一次模块生命周期操作的明确结果状态。</summary>
    public SmartBpModuleOperationStatus LastOperationStatus { get; private set; }

    /// <summary>获取最近一次被拒绝的生命周期请求结果；不改变当前运行操作状态。</summary>
    public SmartBpModuleOperationStatus LastRequestStatus { get; private set; }

    /// <summary>获取最近一次被拒绝请求的关联标识。</summary>
    public string? LastRequestId { get; private set; }

    /// <summary>获取最近一次操作的关联标识；无操作时为空。</summary>
    public string? LastOperationId { get; private set; }

    /// <summary>
    /// 获取最近一次模块压缩包导入是否已暂存且需要重启应用才能完成。
    /// </summary>
    public bool IsRestartRequiredForPendingModuleImport { get; private set; }

    /// <summary>
    /// 获取状态文件路径。
    /// </summary>
    public static string StateFilePath => Path.Combine(AppConstants.AppDataPath, "SmartBpModuleState.json");

    /// <summary>
    /// 获取待完成模块目录迁移标记文件路径。
    /// </summary>
    public static string MovePendingFilePath => Path.Combine(AppConstants.AppDataPath, "SmartBpModuleMovePending.json");

    /// <summary>
    /// 获取默认模块根目录路径。
    /// </summary>
    public static string GetDefaultModuleRoot() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "neo-bpsys-wpf", "Components", "SmartBpModule");

    /// <summary>
    /// 读取已持久化的模块状态。
    /// </summary>
    /// <returns>已持久化的状态；不存在或读取失败时返回 <see langword="null"/>。</returns>
    public SmartBpModuleState? ReadState()
    {
        try
        {
            if (!File.Exists(StateFilePath))
            {
                _moduleStateReadError = null;
                _logger.LogDebug("SmartBP module state file does not exist: {StateFilePath}", StateFilePath);
                return null;
            }

            _logger.LogDebug("Reading SmartBP module state: {StateFilePath}", StateFilePath);
            using var stream = new FileStream(StateFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var state = JsonSerializer.Deserialize<SmartBpModuleState>(stream, JsonOptions);
            if (state is null)
                throw new InvalidDataException("SmartBP module state file contains JSON null.");
            _moduleStateReadError = null;
            return state;
        }
        catch (Exception ex)
        {
            _moduleStateReadError = ex;
            _logger.LogWarning(ex, "Failed to read SmartBP module state.");
            return null;
        }
    }

    /// <summary>
    /// 获取用于界面显示和启动加载的首选模块根目录。
    /// </summary>
    /// <returns>首选模块根目录。</returns>
    public string GetPreferredModuleRoot()
    {
        var pending = ReadMovePendingState();
        var state = ReadState();
        if (state is null)
        {
            if (_moduleStateReadError is not null)
                LastFailureMessage = $"SmartBP module state is unreadable and was preserved: {FormatExceptionForUser(_moduleStateReadError)}";
            return !string.IsNullOrWhiteSpace(pending?.TargetRoot) ? pending.TargetRoot : GetDefaultModuleRoot();
        }

        if (state.SchemaVersion < 2)
        {
            return !string.IsNullOrWhiteSpace(pending?.TargetRoot) ? pending.TargetRoot :
                !string.IsNullOrWhiteSpace(state.ModuleRoot) ? state.ModuleRoot : GetDefaultModuleRoot();
        }

        return !string.IsNullOrWhiteSpace(state.PreferredModuleRoot)
            ? state.PreferredModuleRoot
            : GetDefaultModuleRoot();
    }

    /// <summary>
    /// 判断是否存在已保存的模块根目录或待完成迁移目标。
    /// </summary>
    /// <returns>存在已持久化模块根目录偏好时返回 <see langword="true"/>。</returns>
    public bool HasPersistedModuleRoot()
    {
        var pending = ReadMovePendingState();
        if (!string.IsNullOrWhiteSpace(pending?.TargetRoot))
        {
            return true;
        }

        var state = ReadState();
        return !string.IsNullOrWhiteSpace(state?.ModuleRoot) ||
               !string.IsNullOrWhiteSpace(state?.PendingModuleRoot);
    }

    /// <summary>
    /// 持久化首选 SmartBP 模块根目录，但不把模块标记为已成功加载。
    /// </summary>
    /// <param name="moduleRoot">首选模块根目录路径。</param>
    public bool PersistModuleRootPreference(string moduleRoot)
    {
        if (Volatile.Read(ref _disposed) != 0 || !_moduleLifecycleGate.Wait(0))
        {
            SetBusyOperationStatus("persist path preference");
            return false;
        }
        var operationId = BeginLifecycleOperation("persist path preference");
        var result = false;
        try
        {
            result = PersistModuleRootPreferenceCore(moduleRoot);
            CompleteLifecycleOperation(operationId, result);
            return result;
        }
        finally
        {
            if (string.Equals(_currentLifecycleOperationId, operationId, StringComparison.Ordinal))
                _currentLifecycleOperationId = null;
            _moduleLifecycleGate.Release();
            ModuleStateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private bool PersistModuleRootPreferenceCore(string moduleRoot)
    {
        if (string.IsNullOrWhiteSpace(moduleRoot))
        {
            LastFailureMessage = "Preferred module path is empty.";
            return false;
        }

        try
        {
            var normalizedRoot = Path.GetFullPath(moduleRoot);
            var state = ReadState() ?? new SmartBpModuleState();
            state.SchemaVersion = 2;
            state.PreferredModuleRoot = normalizedRoot;
            WriteState(state);
            _logger.LogInformation("Persisted SmartBP module root preference: {ModuleRoot}", normalizedRoot);
            LastFailureMessage = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            LastFailureMessage = FormatExceptionForUser(ex);
            _logger.LogWarning(ex, "Failed to persist SmartBP module root preference: {ModuleRoot}", moduleRoot);
            return false;
        }
    }

    /// <summary>
    /// 当已有模块可用时，通过暂存复制方式更新首选 SmartBP 模块目录。
    /// </summary>
    /// <param name="targetRoot">目标模块根目录。</param>
    /// <returns>目标目录准备完成且已持久化时返回 <see langword="true"/>。</returns>
    public async Task<bool> MigrateModuleRootPreferenceAsync(string targetRoot)
    {
        return await RunLifecycleOperationAsync("path migration", _ => MigrateModuleRootPreferenceCoreAsync(targetRoot));
    }

    private async Task<bool> MigrateModuleRootPreferenceCoreAsync(string targetRoot)
    {
        if (string.IsNullOrWhiteSpace(targetRoot))
        {
            LastFailureMessage = "Target module path is empty.";
            return false;
        }

        var normalizedTarget = NormalizePath(targetRoot);
        if (IsUnsafeInstallPath(normalizedTarget))
        {
            LastFailureMessage = "Target module path is unsafe or not writable.";
            _logger.LogWarning("Rejected unsafe SmartBP module migration target: {TargetRoot}", normalizedTarget);
            return false;
        }

        var state = ReadState();
        var existingPending = ReadMovePendingState();
        var sourceRoot = ResolveExistingModuleRootForPathChange(state, existingPending);
        if (string.IsNullOrWhiteSpace(sourceRoot) || !Directory.Exists(sourceRoot))
        {
            _logger.LogInformation(
                "No existing SmartBP module directory found. Persisting target path without copy. TargetRoot={TargetRoot}",
                normalizedTarget);
            AbandonPendingModuleOperation(existingPending, "migration source no longer exists");
            return PersistModuleRootPreferenceCore(normalizedTarget);
        }

        var normalizedSource = Path.GetFullPath(sourceRoot);
        if (string.Equals(normalizedSource, normalizedTarget, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogDebug("SmartBP module migration target is same as source: {ModuleRoot}", normalizedTarget);
            if (existingPending != null && string.Equals(existingPending.TargetRoot, normalizedTarget, StringComparison.OrdinalIgnoreCase))
                return true;
            return PersistModuleRootPreferenceCore(normalizedTarget);
        }

        if (IsSameOrChildPath(normalizedTarget, normalizedSource) ||
            IsSameOrChildPath(normalizedSource, normalizedTarget))
        {
            LastFailureMessage = "Target module path must not be the source directory or its parent/child.";
            _logger.LogWarning(
                "Rejected nested SmartBP module migration path. SourceRoot={SourceRoot}, TargetRoot={TargetRoot}",
                normalizedSource,
                normalizedTarget);
            return false;
        }

        if (!TryValidateModuleOperationTarget(normalizedTarget, "module path migration", out _))
            return false;

        var (sourceValid, sourceManifest, sourceValidationError) = await Task.Run(() =>
        {
            var valid = ValidateModuleDirectoryCore(normalizedSource, false, out var manifest, out var error, verifyHashes: true);
            return (valid, manifest, error);
        });
        if (!sourceValid)
        {
            LastFailureMessage = sourceValidationError;
            _logger.LogWarning(
                "SmartBP module migration source failed validation. SourceRoot={SourceRoot}, Error={Error}",
                normalizedSource,
                sourceValidationError);
            return false;
        }

        try
        {
            await Task.Run(() => EnsureMigrationTargetIsModuleOrEmpty(normalizedTarget));
            await CopyModuleRootForMigrationAsync(normalizedSource, normalizedTarget);
            var transaction = ReadModuleTransactionState(out var transactionReadError);
            if (transactionReadError is not null || transaction is null)
                throw new InvalidOperationException("SmartBP migration could not persist its transaction record.", transactionReadError);

            WriteMovePendingState(new SmartBpModuleMovePendingState
            {
                TransactionOperationId = transaction.OperationId,
                SourceRoot = normalizedSource,
                TargetRoot = normalizedTarget,
                PreparedRoot = Directory.Exists(transaction.StagingRoot) ? transaction.StagingRoot : null,
                InstallKind = "PathMigrationPending",
                CreatedAt = DateTimeOffset.UtcNow
            });
            if (existingPending is not null)
                TryCleanSupersededLegacyPending(existingPending, transaction.OperationId);

            var pendingState = state ?? new SmartBpModuleState();
            pendingState.SchemaVersion = 2;
            pendingState.ModuleRoot = normalizedSource;
            pendingState.PreferredModuleRoot = normalizedTarget;
            pendingState.PendingModuleRoot = normalizedTarget;
            pendingState.ModuleVersion = sourceManifest?.ModuleVersion ?? state?.ModuleVersion;
            pendingState.RuntimeAbiVersion = sourceManifest?.RuntimeAbiVersion ?? state?.RuntimeAbiVersion;
            pendingState.Rid = sourceManifest?.Rid ?? state?.Rid;
            pendingState.InstallKind = "PathMigrationPending";
            pendingState.LegacyOcrModelMigration = state?.LegacyOcrModelMigration ?? new SmartBpLegacyOcrModelMigrationState();
            WriteState(pendingState);

            LastFailureMessage = string.Empty;
            _logger.LogInformation(
                "SmartBP module path migration prepared. SourceRoot={SourceRoot}, TargetRoot={TargetRoot}, Marker={Marker}",
                normalizedSource,
                normalizedTarget,
                MovePendingFilePath);
            ModuleStateChanged?.Invoke(this, EventArgs.Empty);
            return true;
        }
        catch (Exception ex)
        {
            LastFailureMessage = FormatExceptionForUser(ex);
            _logger.LogError(
                ex,
                "Failed to prepare SmartBP module path migration. SourceRoot={SourceRoot}, TargetRoot={TargetRoot}",
                normalizedSource,
                normalizedTarget);
            return false;
        }
    }

    private async Task<bool> RunLifecycleOperationAsync(
        string operationName,
        Func<CancellationToken, Task<bool>> operation,
        CancellationToken cancellationToken = default,
        bool cancellableByUser = false)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return false;
        try
        {
            if (!await _moduleLifecycleGate.WaitAsync(0, cancellationToken))
            {
                SetBusyOperationStatus(operationName);
                return false;
            }
        }
        catch (OperationCanceledException)
        {
            SetRequestStatus(SmartBpModuleOperationStatus.Cancelled, operationName);
            return false;
        }

        var operationId = BeginLifecycleOperation(operationName);
        LastRequestStatus = SmartBpModuleOperationStatus.Idle;
        LastRequestId = null;
        using var operationCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (cancellableByUser)
        {
            _currentCancellableOperation = operationCancellation;
            DownloadStateChanged?.Invoke(this, EventArgs.Empty);
        }
        try
        {
            var result = await operation(operationCancellation.Token);
            CompleteLifecycleOperation(operationId, result);
            return result;
        }
        catch (OperationCanceledException) when (operationCancellation.IsCancellationRequested)
        {
            LastFailureMessage = string.Empty;
            SetOperationStatus(SmartBpModuleOperationStatus.Cancelled, operationName, operationId);
            return false;
        }
        catch (Exception ex)
        {
            LastFailureMessage = FormatExceptionForUser(ex);
            _logger.LogWarning(ex, "SmartBP lifecycle operation failed. OperationId={OperationId}, Operation={Operation}", operationId, operationName);
            SetOperationStatus(IsModuleRepairRequired ? SmartBpModuleOperationStatus.RepairRequired : SmartBpModuleOperationStatus.Failed, operationName, operationId);
            return false;
        }
        finally
        {
            if (ReferenceEquals(_currentCancellableOperation, operationCancellation))
            {
                _currentCancellableOperation = null;
                DownloadStateChanged?.Invoke(this, EventArgs.Empty);
            }
            if (string.Equals(_currentLifecycleOperationId, operationId, StringComparison.Ordinal))
                _currentLifecycleOperationId = null;
            _moduleLifecycleGate.Release();
            ModuleStateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private string BeginLifecycleOperation(string operationName)
    {
        var operationId = Guid.NewGuid().ToString("N");
        LastOperationId = operationId;
        _currentLifecycleOperationId = operationId;
        LastOperationStatus = SmartBpModuleOperationStatus.Running;
        _logger.LogInformation("SmartBP lifecycle operation started. OperationId={OperationId}, Operation={Operation}", operationId, operationName);
        ModuleStateChanged?.Invoke(this, EventArgs.Empty);
        return operationId;
    }

    private void CompleteLifecycleOperation(string operationId, bool succeeded)
    {
        if (!string.Equals(LastOperationId, operationId, StringComparison.Ordinal))
            return;
        var status = IsRestartRequiredForPendingModuleImport
            ? SmartBpModuleOperationStatus.PendingRestart
            : IsModuleLoaded
                ? SmartBpModuleOperationStatus.Ready
                : IsModuleRepairRequired
                    ? SmartBpModuleOperationStatus.RepairRequired
                    : succeeded
                        ? SmartBpModuleOperationStatus.Succeeded
                        : string.IsNullOrWhiteSpace(LastFailureMessage)
                            ? SmartBpModuleOperationStatus.NotInstalled
                            : SmartBpModuleOperationStatus.Failed;
        SetOperationStatus(status, "completed", operationId);
    }

    private void SetBusyOperationStatus(string operationName)
    {
        var requestId = Guid.NewGuid().ToString("N");
        LastRequestId = requestId;
        LastRequestStatus = SmartBpModuleOperationStatus.Busy;
        _logger.LogInformation("SmartBP lifecycle request was rejected because another operation is active. RequestId={RequestId}, Operation={Operation}, ActiveOperationId={OperationId}", requestId, operationName, LastOperationId);
        ModuleStateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void SetRequestStatus(SmartBpModuleOperationStatus status, string operationName)
    {
        var requestId = Guid.NewGuid().ToString("N");
        LastRequestId = requestId;
        LastRequestStatus = status;
        _logger.LogInformation("SmartBP lifecycle request ended before it started. RequestId={RequestId}, Operation={Operation}, Status={Status}", requestId, operationName, status);
        ModuleStateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void SetOperationStatus(SmartBpModuleOperationStatus status, string operationName, string? operationId = null)
    {
        if (operationId is not null && !string.Equals(LastOperationId, operationId, StringComparison.Ordinal))
            return;
        LastOperationId = operationId ?? Guid.NewGuid().ToString("N");
        LastOperationStatus = status;
        _logger.LogInformation("SmartBP lifecycle operation completed. OperationId={OperationId}, Operation={Operation}, Status={Status}", LastOperationId, operationName, status);
        ModuleStateChanged?.Invoke(this, EventArgs.Empty);
    }

}
