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
/// SmartBP 模块管理器的Loading逻辑。
/// </summary>
public sealed partial class SmartBpModuleManager
{
    /// <summary>
    /// 在可用时加载已持久化的模块。
    /// </summary>
    /// <returns>成功加载时返回 <see langword="true"/>。</returns>
    public Task<bool> TryLoadPersistedModuleAsync() =>
        RunLifecycleOperationAsync("startup recovery", _ => TryLoadPersistedModuleCoreAsync());

    private async Task<bool> TryLoadPersistedModuleCoreAsync()
    {
        if (Volatile.Read(ref _disposed) != 0 || IsModulePhysicallyLoaded) return IsModuleLoaded;
        if (!await _moduleLoadGate.WaitAsync(0))
        {
            SetBusyOperationStatus("startup recovery");
            return false;
        }
        try
        {
        MigrateLegacyModulePathState();
        var state = ReadState();
        var transactionRecovered = await Task.Run(TryRecoverModuleTransaction);
        state = ReadState();
        var pending = ReadMovePendingState();
        var currentTransaction = ReadModuleTransactionState(out var transactionReadError);
        var transactionOwnsPending = transactionReadError is null && currentTransaction is not null && pending is not null &&
                                      string.Equals(currentTransaction.OperationId, pending.TransactionOperationId, StringComparison.Ordinal);
        if (!string.IsNullOrWhiteSpace(pending?.PreparedRoot) && !transactionOwnsPending)
        {
            if (!await Task.Run(() => TryCompletePendingArchiveImport(pending)))
            {
                transactionRecovered = false;
                _logger.LogWarning("Pending SmartBP install could not be activated; will try the last active module. TargetRoot={TargetRoot}", pending.TargetRoot);
            }
            state = ReadState();
            pending = ReadMovePendingState();
        }

        if (!transactionRecovered && currentTransaction is not null &&
            currentTransaction.Phase is SmartBpModuleTransactionPhase.CandidateCommitted or SmartBpModuleTransactionPhase.RollbackPending &&
            string.Equals(state?.ModuleRoot, currentTransaction.TargetRoot, StringComparison.OrdinalIgnoreCase))
        {
            IsModuleRepairRequired = true;
            ModuleStateChanged?.Invoke(this, EventArgs.Empty);
            return false;
        }

        if (pending != null)
        {
            await Task.Run(() => TryRecoverPendingModuleMigration(pending));
            await Task.Run(() => TryCopyManagedAssetsBeforeTargetLoad(pending));
        }

        var preferredPendingRoot = transactionRecovered && !string.IsNullOrWhiteSpace(pending?.TargetRoot)
            ? pending.TargetRoot
            : transactionRecovered ? state?.PendingModuleRoot : null;
        var candidates = new[]
        {
            preferredPendingRoot,
            transactionRecovered && currentTransaction?.Phase == SmartBpModuleTransactionPhase.CandidateCommitted
                ? currentTransaction.TargetRoot
                : null,
            state?.ModuleRoot,
            pending?.SourceRoot
        }.Where(root => !string.IsNullOrWhiteSpace(root))
         .Select(root => Path.GetFullPath(root!))
         .Distinct(StringComparer.OrdinalIgnoreCase)
         .ToArray();

        if (candidates.Length == 0)
        {
            _logger.LogDebug("No persisted SmartBP module root to load.");
            return false;
        }

        foreach (var candidateRoot in candidates)
        {
            var isPendingTarget = string.Equals(candidateRoot, preferredPendingRoot, StringComparison.OrdinalIgnoreCase);
            var installKind = isPendingTarget
                ? pending?.InstallKind ?? "PathMigrationPending"
                : state?.InstallKind ?? "LocalDirectory";
            _logger.LogInformation(
                "Loading persisted SmartBP module candidate. ModuleRoot={ModuleRoot}, InstallKind={InstallKind}, IsPendingTarget={IsPendingTarget}",
                candidateRoot,
                installKind,
                isPendingTarget);
            if (await LoadModuleCoreAsync(candidateRoot, installKind))
                return true;
            if (IsModulePhysicallyLoaded)
                return false;
        }

        return false;
        }
        finally
        {
            if (Volatile.Read(ref _disposed) != 0) ReleaseModule();
            _moduleLoadGate.Release();
        }
    }

    private void MigrateLegacyModulePathState()
    {
        var state = ReadState();
        if (state is null || state.SchemaVersion >= 2)
            return;
        var pending = ReadMovePendingState();
        state.PreferredModuleRoot = !string.IsNullOrWhiteSpace(pending?.TargetRoot)
            ? pending.TargetRoot
            : state.ModuleRoot;
        state.PendingModuleRoot = pending?.TargetRoot;
        state.SchemaVersion = 2;
        try
        {
            WriteState(state);
            _logger.LogInformation("Migrated legacy SmartBP module path state. ModuleRoot={ModuleRoot}, PreferredModuleRoot={PreferredModuleRoot}, PendingModuleRoot={PendingModuleRoot}", state.ModuleRoot, state.PreferredModuleRoot, state.PendingModuleRoot);
        }
        catch (Exception ex)
        {
            LastFailureMessage = $"Failed to migrate legacy SmartBP path state: {FormatExceptionForUser(ex)}";
            _logger.LogError(ex, "Failed to migrate legacy SmartBP path state; startup will continue with the original active path.");
        }
    }

    /// <summary>
    /// 从目录加载模块。
    /// </summary>
    /// <param name="moduleRoot">模块根目录。</param>
    /// <param name="installKind">安装类型。</param>
    /// <returns>成功加载时返回 <see langword="true"/>。</returns>
    public Task<bool> LoadModuleFromDirectoryAsync(string moduleRoot, string installKind = "LocalDirectory")
    {
        string normalizedTarget;
        try { normalizedTarget = NormalizePath(moduleRoot); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            LastFailureMessage = FormatExceptionForUser(ex);
            SetOperationStatus(SmartBpModuleOperationStatus.Failed, "load module");
            return Task.FromResult(false);
        }
        lock (_loadRequestSync)
        {
            if (_activeLoadRequest is { IsCompleted: false } existing &&
                string.Equals(_activeLoadTarget, normalizedTarget, StringComparison.OrdinalIgnoreCase))
                return existing;
            var request = RunLifecycleOperationAsync("load module", _ => LoadModuleFromDirectoryCoreAsync(normalizedTarget, installKind));
            _activeLoadTarget = normalizedTarget;
            _activeLoadRequest = request;
            return request;
        }
    }

    private async Task<bool> LoadModuleFromDirectoryCoreAsync(string moduleRoot, string installKind)
    {
        if (Volatile.Read(ref _disposed) != 0 || !await _moduleLoadGate.WaitAsync(0))
        {
            SetBusyOperationStatus("load module");
            return false;
        }
        try
        {
            if (Volatile.Read(ref _disposed) != 0) return false;
            if (IsModulePhysicallyLoaded) return IsModuleLoaded;
            return await LoadModuleCoreAsync(moduleRoot, installKind);
        }
        finally
        {
            if (Volatile.Read(ref _disposed) != 0) ReleaseModule();
            _moduleLoadGate.Release();
        }
    }

    private async Task<bool> LoadModuleUnderLifecycleGateAsync(string moduleRoot, string installKind)
    {
        if (Volatile.Read(ref _disposed) != 0 || !await _moduleLoadGate.WaitAsync(0))
        {
            SetBusyOperationStatus("load module");
            return false;
        }
        try
        {
            if (IsModulePhysicallyLoaded) return IsModuleLoaded;
            return await LoadModuleCoreAsync(moduleRoot, installKind);
        }
        finally
        {
            if (Volatile.Read(ref _disposed) != 0) ReleaseModule();
            _moduleLoadGate.Release();
        }
    }

    private async Task<bool> LoadModuleCoreAsync(string moduleRoot, string installKind)
    {
        moduleRoot = NormalizePath(moduleRoot);
        BeginModuleTransactionActivation(moduleRoot);
        _logger.LogInformation(
            "Loading SmartBP module from directory. ModuleRoot={ModuleRoot}, InstallKind={InstallKind}",
            moduleRoot,
            installKind);

        _isModuleVersionOutdated = false;
        RequiredModuleVersion = null;

        var (valid, manifest, error) = await Task.Run(() =>
        {
            var valid = ValidateModuleDirectoryCore(moduleRoot, IsDebugBuild(), out var manifest, out var error, verifyHashes: true);
            return (valid, manifest, error);
        });
        if (Volatile.Read(ref _disposed) != 0) return false;
        if (!valid)
        {
            LastFailureMessage = error;
            IsModuleRepairRequired = Directory.Exists(moduleRoot);
            _logger.LogWarning("SmartBP module validation failed: {Error}", error);
            ModuleStateChanged?.Invoke(this, EventArgs.Empty);
            var failedTransaction = ReadModuleTransactionState(out var transactionReadError);
            if (transactionReadError is null && failedTransaction is not null &&
                failedTransaction.Phase == SmartBpModuleTransactionPhase.CandidateCommitted &&
                failedTransaction.ActivationAttemptCount > 0 && TryRollbackFailedActivation(failedTransaction))
                return await LoadModuleCoreAsync(ReadState()?.ModuleRoot ?? moduleRoot, installKind);
            return false;
        }
        IsModuleRepairRequired = false;

        // 远程版本检查不再阻塞加载流程：ABI 兼容性已由 ValidateModuleDirectory 硬性校验，
        // 本地模块版本是否过时只作为更新提示，在加载成功后异步通知。
        moduleRoot = Path.GetFullPath(moduleRoot);
        var entryAssembly = Path.Combine(moduleRoot, SmartBpModuleConstants.EntryAssemblyName);
        try
        {
            _hasRuntimeLoadStarted = true;
            ModuleRoot = moduleRoot;
            var loadContext = new AssemblyLoadContext($"SmartBpModule-{Guid.NewGuid():N}", isCollectible: false);
            RegisterModuleNativeSearchDirectories(moduleRoot, _logger);
            loadContext.Resolving += (_, name) =>
            {
                _logger.LogDebug("Resolving SmartBP module assembly: {AssemblyName}", name.FullName);

                // 卫星资源程序集（.resources）的 culture 回退探测会遍历数百种
                // culture，每次都会触发 Resolving 回调。对这类程序集直接走文件探测，
                // 跳过 LoadFromAssemblyName 调用——后者必然抛出 FileNotFoundException
                // 并被 catch 吞掉，但 first-chance exception 会被调试器输出，在
                // Visual Studio 中造成严重卡顿。
                var isResourceSatellite = name.Name.EndsWith(".resources", StringComparison.OrdinalIgnoreCase);

                if (!isResourceSatellite)
                {
                    var sharedAssembly = AssemblyLoadContext.Default.Assemblies.FirstOrDefault(assembly =>
                        AssemblyName.ReferenceMatchesDefinition(assembly.GetName(), name));
                    if (sharedAssembly != null)
                    {
                        _logger.LogDebug("Resolved SmartBP module assembly from host context: {AssemblyName}", name.FullName);
                        return sharedAssembly;
                    }

                    try
                    {
                        var hostAssembly = AssemblyLoadContext.Default.LoadFromAssemblyName(name);
                        _logger.LogDebug("Loaded SmartBP module assembly from default context: {AssemblyName}", name.FullName);
                        return hostAssembly;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogDebug(ex, "SmartBP module assembly was not available from default context: {AssemblyName}", name.FullName);
                        // 对 SmartBP 自有依赖继续使用模块内探测。
                    }
                }

                var candidate = string.IsNullOrWhiteSpace(name.CultureName)
                    ? Path.Combine(moduleRoot, $"{name.Name}.dll")
                    : Path.Combine(moduleRoot, name.CultureName, $"{name.Name}.dll");
                if (!File.Exists(candidate))
                {
                    if (!isResourceSatellite)
                        _logger.LogWarning("SmartBP module dependency was not found. AssemblyName={AssemblyName}, Candidate={Candidate}", name.FullName, candidate);
                    return null;
                }

                _logger.LogDebug("Loading SmartBP module dependency from module root: {Candidate}", candidate);
                return loadContext.LoadFromAssemblyPath(candidate);
            };
            loadContext.ResolvingUnmanagedDll += (_, libraryName) =>
            {
                var candidate = FindModuleUnmanagedLibraryPath(moduleRoot, libraryName);
                if (candidate == null)
                {
                    if (IsOptionalPaddleBackendLibrary(libraryName))
                    {
                        _logger.LogDebug(
                            "SmartBP module optional Paddle backend library was not found. LibraryName={LibraryName}, ModuleRoot={ModuleRoot}",
                            libraryName,
                            moduleRoot);
                    }
                    else
                    {
                        _logger.LogWarning(
                            "SmartBP module native dependency was not found. LibraryName={LibraryName}, ModuleRoot={ModuleRoot}",
                            libraryName,
                            moduleRoot);
                    }
                    return IntPtr.Zero;
                }

                try
                {
                    _logger.LogDebug(
                        "Loading SmartBP module native dependency. LibraryName={LibraryName}, Candidate={Candidate}",
                        libraryName,
                        candidate);
                    return LoadModuleNativeLibrary(candidate);
                }
                catch (Exception ex)
                {
                    _logger.LogError(
                        ex,
                        "Failed to load SmartBP module native dependency. LibraryName={LibraryName}, Candidate={Candidate}",
                        libraryName,
                        candidate);
                    return IntPtr.Zero;
                }
            };
            _logger.LogInformation("Loading SmartBP module entry assembly: {EntryAssembly}", entryAssembly);
            // 程序集加载、类型查找、入口点实例化和教程注册不依赖 UI 线程，
            // 放到后台线程执行避免阻塞 UI；同时这些步骤会触发大量程序集解析
            // 的 first-chance FileNotFoundException，在 VS 调试器中输出会拖
            // 慢 UI 线程响应。后台执行让 UI 保持响应。
            var entryPoint = await Task.Run(() =>
            {
                var assembly = loadContext.LoadFromAssemblyPath(entryAssembly);
                var entryType = assembly.GetTypes()
                    .FirstOrDefault(t => typeof(ISmartBpModuleEntryPoint).IsAssignableFrom(t) && !t.IsAbstract);
                if (entryType == null)
                {
                    LastFailureMessage = "Module entry type was not found.";
                    _logger.LogWarning("SmartBP module entry type was not found in assembly: {EntryAssembly}", entryAssembly);
                    return (ISmartBpModuleEntryPoint?)null;
                }

                _logger.LogInformation("Creating SmartBP module entry point. EntryType={EntryType}", entryType.FullName);
                var ep = (ISmartBpModuleEntryPoint)Activator.CreateInstance(entryType)!;
                ModuleRoot = moduleRoot;

                if (ep is ITutorialRegistrationContributor contributor)
                {
                    _logger.LogInformation(
                        "Registering SmartBP module tutorial contributor. RegistrationId={RegistrationId}",
                        contributor.RegistrationId);
                    var registrationService = _serviceProvider.GetService<ITutorialRegistrationService>();
                    if (registrationService == null)
                    {
                        throw new InvalidOperationException(
                            "ITutorialRegistrationService is not available. Cannot register SmartBP module tutorials.");
                    }

                    registrationService.RegisterContributor(contributor);
                }
                return ep;
            }).ConfigureAwait(true);

            if (entryPoint == null)
                return false;

            _entryPoint = entryPoint;
            if (Volatile.Read(ref _disposed) != 0) return false;

            // CreateSmartBpContent 创建 WPF UI 元素（InitializeComponent/BAML 解析），
            // 必须在 UI 线程执行。
            _logger.LogInformation("Creating SmartBP module content.");
            ModuleContent = _entryPoint.CreateSmartBpContent(_serviceProvider);
            _featureCommands = _entryPoint.GetFeatureCommands();
            _postGameRecognitionProgressSource = _entryPoint.GetPostGameRecognitionProgressSource();
            if (_postGameRecognitionProgressSource is not null)
                _postGameRecognitionProgressSource.ProgressChanged += OnPostGameRecognitionProgressChanged;
            _logger.LogInformation("SmartBP module content created. FeatureCommandCount={FeatureCommandCount}", _featureCommands.Count);
            LastFailureMessage = string.Empty;
            try { await Task.Run(() => MigrateLegacyOcrModelsOnceAsync(moduleRoot)); }
            catch (Exception ex) { _logger.LogWarning(ex, "SmartBP module activated, but legacy OCR model migration failed. ModuleRoot={ModuleRoot}", moduleRoot); }

            try { MarkModuleTransactionActivated(moduleRoot); }
            catch (Exception ex) { _logger.LogError(ex, "SmartBP module activated, but transaction activation state could not be recorded. ModuleRoot={ModuleRoot}", moduleRoot); }

            try
            {
                var state = ReadState() ?? new SmartBpModuleState();
                var activatedAt = DateTimeOffset.UtcNow;
                state.SchemaVersion = 2;
                state.ModuleRoot = moduleRoot;
                state.PendingModuleRoot = string.Equals(state.PendingModuleRoot, moduleRoot, StringComparison.OrdinalIgnoreCase)
                    ? null
                    : state.PendingModuleRoot;
                state.ModuleVersion = manifest?.ModuleVersion;
                state.RuntimeAbiVersion = manifest?.RuntimeAbiVersion;
                state.Rid = manifest?.Rid;
                state.InstallKind = installKind;
                state.LastLoadedSuccessfully = true;
                state.LastLoadedAt = activatedAt;
                if (string.IsNullOrWhiteSpace(state.PreferredModuleRoot))
                    state.PreferredModuleRoot = moduleRoot;
                state.LastKnownGoodInstallation = new SmartBpLastKnownGoodInstallation
                {
                    ModuleRoot = moduleRoot,
                    ModuleVersion = manifest?.ModuleVersion,
                    RuntimeAbiVersion = manifest?.RuntimeAbiVersion,
                    Rid = manifest?.Rid,
                    ContentFingerprint = ComputeModuleContentFingerprint(moduleRoot, manifest),
                    OwnedFiles = GetPublishedModuleFileList(manifest),
                    ActivatedAt = activatedAt
                };
                state.LegacyOcrModelMigration ??= new SmartBpLegacyOcrModelMigrationState { Completed = true, Reason = "Completed" };
                WriteState(state);
            }
            catch (Exception ex) { _logger.LogError(ex, "SmartBP module activated, but durable last-known-good state could not be written. ModuleRoot={ModuleRoot}", moduleRoot); }

            try
            {
                var completedTransaction = ReadModuleTransactionState(out var transactionReadError);
                if (transactionReadError is null && completedTransaction?.Phase == SmartBpModuleTransactionPhase.Activated &&
                    string.Equals(NormalizePath(completedTransaction.TargetRoot), moduleRoot, StringComparison.OrdinalIgnoreCase))
                    CleanupCompletedTransaction(completedTransaction);
            }
            catch (Exception ex) { _logger.LogWarning(ex, "SmartBP module activated, but transaction cleanup failed. ModuleRoot={ModuleRoot}", moduleRoot); }

            try { await Task.Run(() => CompletePendingModuleRootMigration(moduleRoot)); }
            catch (Exception ex) { _logger.LogWarning(ex, "SmartBP module activated, but path migration finalization failed. ModuleRoot={ModuleRoot}", moduleRoot); }
            LoadedModuleVersion = manifest?.ModuleVersion;
            ModuleStateChanged?.Invoke(this, EventArgs.Empty);
            // 加载成功后异步检查远程版本是否过时；不阻塞加载流程，结果通过事件通知。
            _ = NotifyModuleVersionOutdatedIfNeededAsync(manifest?.ModuleVersion);
            return true;
        }
        catch (Exception ex)
        {
            ReleaseModule();
            LastFailureMessage = FormatExceptionForUser(ex);
            IsModuleRepairRequired = true;
            _logger.LogError(ex, "Failed to load SmartBP module from {ModuleRoot}", moduleRoot);
            ModuleStateChanged?.Invoke(this, EventArgs.Empty);
            return false;
        }
    }

    /// <summary>
    /// 异步比较本地模块版本与远程发布标签要求的版本，过旧时设置版本过旧状态、
    /// 触发 <see cref="ModuleVersionOutdated"/> 事件并通过 <see cref="ModuleStateChanged"/>
    /// 通知全局表现为模块未加载。
    /// </summary>
    /// <param name="localVersion">已加载模块的本地版本号；为空时跳过检查。</param>
    /// <returns>异步检查完成后结束的任务。</returns>
    private async Task NotifyModuleVersionOutdatedIfNeededAsync(string? localVersion)
    {
        if (string.IsNullOrWhiteSpace(localVersion))
            return;

        if (IsDebugBuild() || IsPreviewBuild())
            return;

        var requiredManifest = await TryFetchRequiredModuleManifestAsync();
        if (requiredManifest == null)
            return;

        if (!IsModuleVersionAllowed(localVersion, requiredManifest.ModuleVersion))
        {
            _logger.LogWarning(
                "SmartBP module version is too old. Local={LocalVersion}, Required={RequiredVersion}",
                localVersion,
                requiredManifest.ModuleVersion);
            _isModuleVersionOutdated = true;
            RequiredModuleVersion = requiredManifest.ModuleVersion;
            ModuleVersionOutdated?.Invoke(this, new ModuleVersionOutdatedEventArgs(localVersion, requiredManifest.ModuleVersion));
            ModuleStateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

}
