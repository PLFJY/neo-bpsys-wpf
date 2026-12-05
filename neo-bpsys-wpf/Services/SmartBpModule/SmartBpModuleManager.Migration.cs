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
using neo_bpsys_wpf.Services;
using neo_bpsys_wpf.ProductTour;

namespace neo_bpsys_wpf.Services.SmartBpModule;

/// <summary>
/// SmartBP 模块管理器的Migration逻辑。
/// </summary>
public sealed partial class SmartBpModuleManager
{
    /// <summary>
    /// 写入 SmartBP 模块状态文件，并把模块根目录镜像到 HKCU 供卸载器清理使用。
    /// </summary>
    /// <param name="state">要持久化的状态。</param>
    private void WriteState(SmartBpModuleState state)
    {
        var previous = ReadState();
        if (previous is null && _moduleStateReadError is not null && File.Exists(StateFilePath))
            throw new InvalidDataException("SmartBP module state is unreadable; the existing recovery evidence will not be overwritten.", _moduleStateReadError);
        state.SchemaVersion = 2;
        if (string.IsNullOrWhiteSpace(state.PreferredModuleRoot))
        {
            state.PreferredModuleRoot = !string.IsNullOrWhiteSpace(previous?.PreferredModuleRoot)
                ? previous.PreferredModuleRoot
                : state.ModuleRoot;
        }
        state.LastKnownGoodInstallation ??= previous?.LastKnownGoodInstallation;
        Directory.CreateDirectory(AppConstants.AppDataPath);
        WriteJsonAtomically(StateFilePath, state);
        WriteModuleRootRegistryValue(state.ModuleRoot);
        _logger.LogDebug(
            "SmartBP module state written. StateFilePath={StateFilePath}, ModuleRoot={ModuleRoot}, InstallKind={InstallKind}, LastLoadedSuccessfully={LastLoadedSuccessfully}",
            StateFilePath,
            state.ModuleRoot,
            state.InstallKind,
            state.LastLoadedSuccessfully);
    }

    /// <summary>
    /// 将模块根目录保存到当前用户注册表配置单元，供不便解析 JSON 状态文件的工具使用。
    /// </summary>
    /// <param name="moduleRoot">要写入的模块根目录路径。</param>
    private void WriteModuleRootRegistryValue(string? moduleRoot)
    {
        if (string.IsNullOrWhiteSpace(moduleRoot))
        {
            _logger.LogDebug("Skipped SmartBP module registry update because ModuleRoot is empty.");
            return;
        }

        try
        {
            var normalizedRoot = Path.GetFullPath(moduleRoot);
            using var key = Registry.CurrentUser.CreateSubKey(ModuleRegistrySubKey);
            key?.SetValue(ModuleRegistryRootValueName, normalizedRoot, RegistryValueKind.String);
            _logger.LogDebug(
                "SmartBP module registry path written. SubKey={SubKey}, ValueName={ValueName}, ModuleRoot={ModuleRoot}",
                ModuleRegistrySubKey,
                ModuleRegistryRootValueName,
                normalizedRoot);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to write SmartBP module registry path for uninstall cleanup. ModuleRoot={ModuleRoot}", moduleRoot);
        }
    }

    /// <summary>
    /// 暂存导入的模块压缩包，使下一次进程启动时可以替换当前活动模块目录。
    /// </summary>
    /// <param name="candidateRoot">临时解压的候选模块根目录。</param>
    /// <param name="targetRoot">重启时应被替换的最终模块根目录。</param>
    /// <param name="installKind">写入模块状态的安装来源标签。</param>
    /// <param name="manifest">已校验的模块清单（若读取成功）。</param>
    /// <exception cref="InvalidOperationException">暂存路径与目标路径重叠时抛出。</exception>
    private void PrepareArchiveImportForRestart(
        string candidateRoot,
        string targetRoot,
        string installKind,
        SmartBpModuleManifest? manifest,
        CancellationToken cancellationToken = default)
    {
        var existingPending = ReadMovePendingState();
        var normalizedTargetRoot = NormalizePath(targetRoot);
        var activeSourceRoot = IsModulePhysicallyLoaded ? NormalizePath(ModuleRoot) : null;
        var transaction = PrepareTransactionalModuleRoot(
            candidateRoot,
            normalizedTargetRoot,
            sourceRoot: activeSourceRoot,
            SmartBpModuleTransactionKind.ArchiveImport,
            relocateRuntime: activeSourceRoot is not null,
            cancellationToken);
        transaction.Phase = SmartBpModuleTransactionPhase.AwaitingRestart;
        WriteModuleTransactionState(transaction);
        PersistPendingModuleRoot(normalizedTargetRoot, transaction);
        WriteMovePendingState(new SmartBpModuleMovePendingState
        {
            TransactionOperationId = transaction.OperationId,
            SourceRoot = activeSourceRoot ?? normalizedTargetRoot,
            TargetRoot = normalizedTargetRoot,
            PreparedRoot = transaction.StagingRoot,
            InstallKind = installKind,
            CreatedAt = DateTimeOffset.UtcNow
        });
        TryCleanSupersededLegacyPending(existingPending, transaction.OperationId);
        LastFailureMessage = string.Empty;
        IsRestartRequiredForPendingModuleImport = true;
        _logger.LogInformation(
            "SmartBP module archive import staged for next restart. OperationId={OperationId}, PreparedRoot={PreparedRoot}, TargetRoot={TargetRoot}, InstallKind={InstallKind}, ModuleVersion={ModuleVersion}",
            transaction.OperationId,
            transaction.StagingRoot,
            normalizedTargetRoot,
            installKind,
            manifest?.ModuleVersion);
    }

    /// <summary>
    /// 放弃旧的待处理模块操作；只有暂存副本已清理或无需清理时才移除标记。
    /// </summary>
    /// <param name="pending">待放弃的操作。</param>
    /// <param name="reason">用于日志的放弃原因。</param>
    private bool AbandonPendingModuleOperation(SmartBpModuleMovePendingState? pending, string reason)
    {
        var cleanupComplete = true;
        try
        {
            if (!string.IsNullOrWhiteSpace(pending?.PreparedRoot) && Directory.Exists(pending.PreparedRoot))
            {
                cleanupComplete = IsManagedPendingArchivePath(pending.PreparedRoot) &&
                    TryDeleteOwnedModuleDirectory(pending.PreparedRoot, "abandoned pending archive cleanup");
            }
        }
        catch (Exception ex)
        {
            cleanupComplete = false;
            _logger.LogWarning(
                ex,
                "Failed to clean abandoned pending SmartBP module archive directory. PreparedRoot={PreparedRoot}, Reason={Reason}",
                pending?.PreparedRoot,
                reason);
        }

        if (!cleanupComplete && pending is not null)
        {
            pending.LastCleanupError = $"Pending operation was not abandoned because its staged directory could not be safely removed. Reason: {reason}";
            pending.InstallKind = "CleanupRetained";
            TryRecordPendingFailure(pending, "pending operation cleanup retained");
            return false;
        }

        try
        {
            if (_movePendingReadError is not null && File.Exists(MovePendingFilePath))
                throw new InvalidDataException("SmartBP pending state is unreadable and will not be overwritten.", _movePendingReadError);
            if (File.Exists(MovePendingFilePath)) File.Delete(MovePendingFilePath);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to delete abandoned SmartBP module marker. Reason={Reason}", reason);
            return false;
        }
    }

    private void TryCleanSupersededLegacyPending(SmartBpModuleMovePendingState? oldPending, string replacementOperationId)
    {
        if (oldPending is null || string.IsNullOrWhiteSpace(oldPending.PreparedRoot) ||
            string.Equals(oldPending.TransactionOperationId, replacementOperationId, StringComparison.Ordinal))
            return;

        var path = oldPending.PreparedRoot;
        try
        {
            if (!IsManagedPendingArchivePath(path))
            {
                _logger.LogWarning("Preserving superseded SmartBP pending directory because its ownership path is invalid. PreparedRoot={PreparedRoot}, ReplacementOperationId={OperationId}", path, replacementOperationId);
                return;
            }
            if (!Directory.Exists(path) || TryDeleteOwnedModuleDirectory(path, "superseded pending archive cleanup"))
                return;

            var current = ReadMovePendingState();
            if (current is null || !string.Equals(current.TransactionOperationId, replacementOperationId, StringComparison.Ordinal))
                return;
            current.CleanupRoots.Add(path);
            current.LastCleanupError = "A superseded pending archive contains files whose ownership is not confirmed and was retained.";
            WriteMovePendingState(current);
        }
        catch (Exception ex)
        {
            var current = ReadMovePendingState();
            if (current is not null && string.Equals(current.TransactionOperationId, replacementOperationId, StringComparison.Ordinal))
            {
                current.CleanupRoots.Add(path);
                current.LastCleanupError = FormatExceptionForUser(ex);
                TryRecordPendingFailure(current, "superseded pending archive cleanup failed");
            }
            _logger.LogWarning(ex, "Failed to clean superseded SmartBP pending directory. PreparedRoot={PreparedRoot}, ReplacementOperationId={OperationId}", path, replacementOperationId);
        }
    }

    /// <summary>
    /// 判断暂存导入目录是否确实位于应用管理的 pending 根目录内。
    /// </summary>
    /// <param name="path">候选暂存目录。</param>
    /// <returns>属于受管理 pending 根目录时返回 <see langword="true"/>。</returns>
    private static bool IsManagedPendingArchivePath(string path)
    {
        var pendingParent = Path.Combine(AppConstants.AppDataPath, PendingArchiveImportDirectoryName);
        try
        {
            var fullPath = NormalizePath(path);
            var normalizedParent = NormalizePath(pendingParent);
            return string.Equals(Path.GetDirectoryName(fullPath), normalizedParent, StringComparison.OrdinalIgnoreCase) &&
                   !HasReparsePointInPath(fullPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>
    /// 在当前进程尝试加载 SmartBP 前完成已暂存的压缩包导入。
    /// </summary>
    /// <param name="pending">从磁盘读取的待完成移动/导入标记。</param>
    /// <returns>没有剩余操作或替换成功时返回 <see langword="true"/>；否则返回 <see langword="false"/>。</returns>
    private bool TryCompletePendingArchiveImport(SmartBpModuleMovePendingState pending)
    {
        if (string.IsNullOrWhiteSpace(pending.PreparedRoot) ||
            string.IsNullOrWhiteSpace(pending.TargetRoot))
        {
            return true;
        }

        try
        {
            var preparedRoot = NormalizePath(pending.PreparedRoot);
            var targetRoot = NormalizePath(pending.TargetRoot);
            if (!Directory.Exists(preparedRoot))
            {
                _logger.LogWarning(
                    "Discarding pending SmartBP module archive import because prepared directory is missing: {PreparedRoot}",
                    preparedRoot);
                DiscardPendingArchivePreservingMigration(pending, "prepared directory missing");
                return true;
            }

            if (!IsManagedPendingArchivePath(preparedRoot) ||
                !TryValidateModuleOperationTarget(targetRoot, "pending archive import", out _) ||
                IsSameOrChildPath(preparedRoot, targetRoot) ||
                IsSameOrChildPath(targetRoot, preparedRoot))
            {
                _logger.LogWarning(
                    "Discarding pending SmartBP module archive import with unsafe paths. PreparedRoot={PreparedRoot}, TargetRoot={TargetRoot}",
                    preparedRoot,
                    targetRoot);
                AbandonPendingModuleOperation(pending, "unsafe pending paths");
                return true;
            }

            var preparedOwnership = InspectModuleDirectoryOwnership(preparedRoot, out var ownershipError);
            var validationErrorLocal = ownershipError;
            var isPreparedModuleValid = preparedOwnership == ModuleDirectoryOwnership.Owned &&
                ValidateModuleDirectoryCore(
                    preparedRoot,
                    allowDevelopmentDirectory: false,
                    out _,
                    out validationErrorLocal,
                    verifyHashes: true);
            var validationError = isPreparedModuleValid ? string.Empty :
                preparedOwnership == ModuleDirectoryOwnership.Owned ? validationErrorLocal : ownershipError;
            if (!isPreparedModuleValid)
            {
                _logger.LogWarning(
                    "Discarding invalid pending SmartBP module archive import. PreparedRoot={PreparedRoot}, OwnershipError={OwnershipError}, Error={Error}",
                    preparedRoot,
                    ownershipError,
                    validationError);
                DiscardPendingArchivePreservingMigration(pending, "prepared module validation failed");
                return true;
            }

            // 运行时托管模型可能体积较大且由用户下载；替换代码/资源时
            // 保留同一模块根目录下的 OCR 或 AI 资产。
            if (ReplaceModuleRootPreservingManagedAssets(preparedRoot, targetRoot))
                return false;
            if (IsManagedPendingArchivePath(preparedRoot))
            {
                try { TryDeleteOwnedModuleDirectory(preparedRoot, "completed pending archive cleanup"); }
                catch (Exception ex) { _logger.LogWarning(ex, "Failed to clean completed SmartBP module archive staging directory: {PreparedRoot}", preparedRoot); }
            }
            if (!string.IsNullOrWhiteSpace(pending.SourceRoot) &&
                !string.Equals(
                    Path.GetFullPath(pending.SourceRoot),
                    targetRoot,
                    StringComparison.OrdinalIgnoreCase))
            {
                pending.PreparedRoot = null;
                pending.LastCleanupError = null;
                WriteMovePendingState(pending);
            }
            else
            {
                File.Delete(MovePendingFilePath);
            }

            _logger.LogInformation("Completed pending SmartBP module archive import: {TargetRoot}", targetRoot);
            return true;
        }
        catch (Exception ex)
        {
            pending.LastCleanupError = FormatExceptionForUser(ex);
            LastFailureMessage = pending.LastCleanupError;
            TryRecordPendingFailure(pending, "archive import completion failed");
            _logger.LogWarning(ex, "Failed to complete pending SmartBP module archive import.");
            return false;
        }
    }

    private void DiscardPendingArchivePreservingMigration(SmartBpModuleMovePendingState pending, string reason)
    {
        if (!AbandonPendingModuleOperation(pending, reason))
            return;
        // 暂存包损坏不代表原目录中的用户模型可以丢失；保留跨目录资产迁移的来源。
        if (!string.IsNullOrWhiteSpace(pending.SourceRoot) &&
            !string.Equals(pending.SourceRoot, pending.TargetRoot, StringComparison.OrdinalIgnoreCase))
        {
            pending.PreparedRoot = null;
            pending.LastCleanupError = reason;
            WriteMovePendingState(pending);
        }
    }

    /// <summary>
    /// 通过已校验的暂存目录，把现有模块根目录复制到新的目标根目录。
    /// </summary>
    /// <param name="sourceRoot">现有模块根目录。</param>
    /// <param name="targetRoot">目标模块根目录。</param>
    /// <returns>复制与替换完成后结束的任务。</returns>
    /// <exception cref="InvalidOperationException">目标目录或暂存副本不是有效的 SmartBP 模块时抛出。</exception>
    private async Task CopyModuleRootForMigrationAsync(string sourceRoot, string targetRoot)
    {
        await Task.Run(() => ReplaceModuleRootPreservingManagedAssets(sourceRoot, targetRoot, relocateRuntime: true));
    }

    private void EnsureMigrationTargetIsModuleOrEmpty(string targetRoot)
    {
        if (!TryValidateModuleOperationTarget(targetRoot, "module migration", out _))
            throw new InvalidOperationException(LastFailureMessage);
    }

    private void TryRecoverPendingModuleMigration(SmartBpModuleMovePendingState pending)
    {
        if (!string.IsNullOrWhiteSpace(pending.TransactionOperationId))
            return;
        if (pending.InstallKind is "CleanupPending" or "CleanupRetained")
            return;
        // 下载目录变更并不代表要求复制旧模块；只恢复明确的路径迁移（旧标记的 InstallKind 为空）。
        if (!string.IsNullOrWhiteSpace(pending.PreparedRoot) ||
            (pending.InstallKind != null && pending.InstallKind != "PathMigrationPending") ||
            string.IsNullOrWhiteSpace(pending.SourceRoot) || string.IsNullOrWhiteSpace(pending.TargetRoot))
            return;

        try
        {
            var sourceRoot = NormalizePath(pending.SourceRoot);
            var targetRoot = NormalizePath(pending.TargetRoot);
            if (IsSameOrChildPath(sourceRoot, targetRoot) || IsSameOrChildPath(targetRoot, sourceRoot) ||
                !TryValidateModuleOperationTarget(targetRoot, "pending migration recovery", out _) ||
                ValidateModuleDirectoryCore(targetRoot, false, out _, out _, verifyHashes: true))
                return;
            var sourceOwnership = InspectModuleDirectoryOwnership(sourceRoot, out var sourceOwnershipError);
            var sourceValidationError = sourceOwnershipError;
            var isSourceValid = sourceOwnership == ModuleDirectoryOwnership.Owned &&
                ValidateModuleDirectoryCore(sourceRoot, false, out _, out sourceValidationError, verifyHashes: true);
            var error = isSourceValid ? string.Empty : sourceOwnership == ModuleDirectoryOwnership.Owned ? sourceValidationError : sourceOwnershipError;
            if (!isSourceValid)
            {
                _logger.LogWarning("SmartBP migration recovery has no owned complete source. SourceRoot={SourceRoot}, OwnershipError={OwnershipError}, Error={Error}", sourceRoot, sourceOwnershipError, error);
                return;
            }

            _logger.LogWarning("Recovering incomplete SmartBP module migration from intact source. SourceRoot={SourceRoot}, TargetRoot={TargetRoot}", sourceRoot, targetRoot);
            ReplaceModuleRootPreservingManagedAssets(sourceRoot, targetRoot, relocateRuntime: true);
            pending.TransactionOperationId = ReadModuleTransactionState(out _)?.OperationId;
            pending.PreparedRoot = null;
            pending.LastCleanupError = null;
            WriteMovePendingState(pending);
        }
        catch (Exception ex)
        {
            pending.LastCleanupError = FormatExceptionForUser(ex);
            TryRecordPendingFailure(pending, "interrupted module migration recovery failed");
            _logger.LogWarning(ex, "SmartBP migration recovery failed; source is retained and installation may be retried.");
        }
    }

    /// <summary>
    /// 读取待完成的模块移动或压缩包导入标记。
    /// </summary>
    /// <returns>待完成移动状态；标记不存在或无法读取时返回 <see langword="null"/>。</returns>
    private SmartBpModuleMovePendingState? ReadMovePendingState()
    {
        try
        {
            if (!File.Exists(MovePendingFilePath))
            {
                _movePendingReadError = null;
                return null;
            }

            using var stream = new FileStream(MovePendingFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var pending = JsonSerializer.Deserialize<SmartBpModuleMovePendingState>(stream, JsonOptions);
            if (pending is null || string.IsNullOrWhiteSpace(pending.TargetRoot))
                throw new InvalidDataException("SmartBP pending state is empty or missing its target path.");
            _movePendingReadError = null;
            return pending;
        }
        catch (Exception ex)
        {
            _movePendingReadError = ex;
            LastFailureMessage = $"SmartBP pending state is unreadable and was preserved: {FormatExceptionForUser(ex)}";
            IsModuleRepairRequired = true;
            _logger.LogWarning(ex, "Failed to read SmartBP module move marker: {Marker}", MovePendingFilePath);
            return null;
        }
    }

    /// <summary>
    /// 为新的路径操作选择仍然存在的原模块目录，优先保留已加载目录和旧 pending 的原始来源。
    /// </summary>
    /// <param name="state">当前持久化模块状态。</param>
    /// <param name="pending">此前未完成的路径操作。</param>
    /// <returns>可作为迁移或清理来源的完整路径；没有现存来源时返回 <see langword="null"/>。</returns>
    private string? ResolveExistingModuleRootForPathChange(
        SmartBpModuleState? state,
        SmartBpModuleMovePendingState? pending)
    {
        var candidates = new[]
        {
            IsModulePhysicallyLoaded ? ModuleRoot : null,
            pending?.SourceRoot,
            state?.ModuleRoot,
            pending?.TargetRoot
        };

        foreach (var candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                continue;
            }

            try
            {
                var normalized = Path.GetFullPath(candidate);
                if (Directory.Exists(normalized))
                {
                    return normalized;
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Ignoring invalid SmartBP module path-change source: {SourceRoot}", candidate);
            }
        }

        return null;
    }

    /// <summary>
    /// 写入待完成的模块移动或压缩包导入标记。
    /// </summary>
    /// <param name="state">移动标记状态。</param>
    private void WriteMovePendingState(SmartBpModuleMovePendingState state)
    {
        Directory.CreateDirectory(AppConstants.AppDataPath);
        if (_movePendingReadError is not null && File.Exists(MovePendingFilePath))
            throw new InvalidDataException("SmartBP pending state is unreadable; existing recovery evidence will not be overwritten.", _movePendingReadError);
        WriteJsonAtomically(MovePendingFilePath, state);
        _logger.LogDebug(
            "SmartBP module move marker written. SourceRoot={SourceRoot}, TargetRoot={TargetRoot}, Marker={Marker}",
            state.SourceRoot,
            state.TargetRoot,
            MovePendingFilePath);
    }

    private static void WriteJsonAtomically<T>(string path, T value)
    {
        var temporaryPath = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(value, JsonOptions));
            File.Move(temporaryPath, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
        }
    }

    /// <summary>
    /// 尽力记录 pending 操作的失败状态；记录本身失败时只写日志，不让清理错误反向破坏模块加载。
    /// </summary>
    /// <param name="state">要记录的 pending 状态。</param>
    /// <param name="operation">失败操作说明。</param>
    private void TryRecordPendingFailure(SmartBpModuleMovePendingState state, string operation)
    {
        try
        {
            WriteMovePendingState(state);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Failed to persist SmartBP pending failure state. Operation={Operation}, Marker={Marker}",
                operation,
                MovePendingFilePath);
        }
    }

    /// <summary>
    /// 迁移后的目标根目录成功加载后清理旧模块根目录。
    /// </summary>
    /// <param name="loadedModuleRoot">刚刚完成加载的模块根目录。</param>
    private void CompletePendingModuleRootMigration(string loadedModuleRoot)
    {
        var pending = ReadMovePendingState();
        if (pending == null)
        {
            return;
        }
        if (pending.InstallKind == "CleanupRetained")
            return;

        if (string.IsNullOrWhiteSpace(pending.TargetRoot) || string.IsNullOrWhiteSpace(pending.SourceRoot))
        {
            AbandonPendingModuleOperation(pending, "path migration marker is incomplete");
            return;
        }

        string normalizedLoadedRoot;
        string normalizedTargetRoot;
        string normalizedSourceRoot;
        try
        {
            normalizedLoadedRoot = Path.GetFullPath(loadedModuleRoot);
            normalizedTargetRoot = Path.GetFullPath(pending.TargetRoot);
            normalizedSourceRoot = Path.GetFullPath(pending.SourceRoot);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Discarding malformed SmartBP module path migration marker.");
            AbandonPendingModuleOperation(pending, "path migration marker contains invalid paths");
            return;
        }
        if (!string.Equals(normalizedLoadedRoot, normalizedTargetRoot, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogDebug(
                "Skipping SmartBP module move cleanup because loaded root is not pending target. LoadedRoot={LoadedRoot}, TargetRoot={TargetRoot}",
                normalizedLoadedRoot,
                normalizedTargetRoot);
            return;
        }

        if (!string.IsNullOrWhiteSpace(pending.PreparedRoot) && Directory.Exists(pending.PreparedRoot))
        {
            _logger.LogDebug(
                "Skipping SmartBP module move cleanup because an archive import is still pending. PreparedRoot={PreparedRoot}, TargetRoot={TargetRoot}",
                pending.PreparedRoot,
                normalizedTargetRoot);
            return;
        }

        if (string.Equals(normalizedSourceRoot, normalizedTargetRoot, StringComparison.OrdinalIgnoreCase))
        {
            ClearCompletedMovePending(pending, "Source and target are the same active installation.");
            return;
        }

        if (
            IsSameOrChildPath(normalizedTargetRoot, normalizedSourceRoot) ||
            IsSameOrChildPath(normalizedSourceRoot, normalizedTargetRoot))
        {
            _logger.LogWarning(
                "SmartBP module move marker contains unsafe source/target pair. SourceRoot={SourceRoot}, TargetRoot={TargetRoot}",
                normalizedSourceRoot,
                normalizedTargetRoot);
            RetainPendingCleanup(pending, "Unsafe overlapping migration paths were retained.");
            return;
        }

        try
        {
            if (Directory.Exists(normalizedSourceRoot))
            {
                var sourceOwnership = InspectModuleDirectoryOwnership(normalizedSourceRoot, out var sourceOwnershipError);
                var targetOwnership = InspectModuleDirectoryOwnership(normalizedTargetRoot, out var targetOwnershipError);
                if (sourceOwnership != ModuleDirectoryOwnership.Owned || targetOwnership != ModuleDirectoryOwnership.Owned)
                {
                    _logger.LogWarning(
                        "Preserving SmartBP migration source because source or target ownership could not be confirmed. SourceRoot={SourceRoot}, TargetRoot={TargetRoot}, SourceOwnershipError={SourceOwnershipError}, TargetOwnershipError={TargetOwnershipError}",
                        normalizedSourceRoot,
                        normalizedTargetRoot,
                        sourceOwnershipError,
                        targetOwnershipError);
                    RetainPendingCleanup(pending, "Source was preserved because complete directory ownership could not be confirmed.");
                    return;
                }

                if (!TryDeleteOwnedModuleDirectory(normalizedSourceRoot, "completed module root migration"))
                {
                    RetainPendingCleanup(pending, "Source was preserved because it contains files without confirmed SmartBP ownership.");
                    return;
                }
            }

            ClearCompletedMovePending(pending, "Old module cleanup completed.");
        }
        catch (Exception ex)
        {
            pending.LastCleanupError = FormatExceptionForUser(ex);
            pending.InstallKind = "CleanupPending";
            TryRecordPendingFailure(pending, "old module cleanup failed");
            _logger.LogWarning(
                ex,
                "SmartBP module target loaded, but old directory cleanup is still pending. SourceRoot={SourceRoot}, TargetRoot={TargetRoot}",
                normalizedSourceRoot,
                normalizedTargetRoot);
        }
    }

    private void ClearCompletedMovePending(SmartBpModuleMovePendingState pending, string outcome)
    {
        try
        {
            if (!TryCleanPendingCleanupRoots(pending))
            {
                TryRecordPendingFailure(pending, "pending cleanup roots remain");
                return;
            }
            var state = ReadState();
            if (state is not null && string.Equals(state.PendingModuleRoot, pending.TargetRoot, StringComparison.OrdinalIgnoreCase))
            {
                state.PendingModuleRoot = null;
                WriteState(state);
            }
            if (File.Exists(MovePendingFilePath))
                File.Delete(MovePendingFilePath);
            _logger.LogInformation("Completed SmartBP migration cleanup state. Outcome={Outcome}, SourceRoot={SourceRoot}, TargetRoot={TargetRoot}, TransactionOperationId={OperationId}", outcome, pending.SourceRoot, pending.TargetRoot, pending.TransactionOperationId);
        }
        catch (Exception ex)
        {
            pending.LastCleanupError = FormatExceptionForUser(ex);
            pending.InstallKind = "CleanupPending";
            TryRecordPendingFailure(pending, "completed migration marker cleanup failed");
            _logger.LogWarning(ex, "Failed to clear SmartBP migration cleanup state. SourceRoot={SourceRoot}, TargetRoot={TargetRoot}", pending.SourceRoot, pending.TargetRoot);
        }
    }

    private void RetainPendingCleanup(SmartBpModuleMovePendingState pending, string reason)
    {
        pending.InstallKind = "CleanupRetained";
        pending.LastCleanupError = reason;
        TryRecordPendingFailure(pending, "unowned cleanup retained for diagnosis");
        _logger.LogWarning("SmartBP cleanup remains recorded without blocking the active module. SourceRoot={SourceRoot}, TargetRoot={TargetRoot}, Reason={Reason}", pending.SourceRoot, pending.TargetRoot, reason);
    }

    private bool TryCleanPendingCleanupRoots(SmartBpModuleMovePendingState pending)
    {
        for (var index = pending.CleanupRoots.Count - 1; index >= 0; index--)
        {
            var path = pending.CleanupRoots[index];
            if (!IsManagedPendingArchivePath(path))
            {
                pending.InstallKind = "CleanupRetained";
                pending.LastCleanupError = $"Preserved cleanup path with unknown ownership: {path}";
                _logger.LogWarning("Preserving cleanup path with unknown ownership. CleanupRoot={CleanupRoot}", path);
                return false;
            }
            if (!Directory.Exists(path))
            {
                pending.CleanupRoots.RemoveAt(index);
                continue;
            }
            try
            {
                if (TryDeleteOwnedModuleDirectory(path, "pending staged directory cleanup"))
                    pending.CleanupRoots.RemoveAt(index);
                else
                {
                    _logger.LogWarning("Retaining pending cleanup directory because its files are not all owned by SmartBP. CleanupRoot={CleanupRoot}", path);
                    pending.InstallKind = "CleanupRetained";
                    pending.LastCleanupError = $"Preserved cleanup directory with unowned files: {path}";
                    return false;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                pending.LastCleanupError = FormatExceptionForUser(ex);
                pending.InstallKind = "CleanupPending";
                _logger.LogWarning(ex, "SmartBP cleanup directory remains temporarily unavailable. CleanupRoot={CleanupRoot}", path);
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// 在新模块加载前尽力复制旧目录中的托管模型资产。
    /// 复制失败不会阻止新模块加载，pending 标记会保留供后续启动重试。
    /// </summary>
    /// <param name="pending">待完成的路径迁移状态。</param>
    private void TryCopyManagedAssetsBeforeTargetLoad(SmartBpModuleMovePendingState pending)
    {
        if (pending.InstallKind is "CleanupPending" or "CleanupRetained" ||
            !string.IsNullOrWhiteSpace(pending.TransactionOperationId) ||
            !string.IsNullOrWhiteSpace(pending.PreparedRoot) ||
            string.IsNullOrWhiteSpace(pending.SourceRoot) ||
            string.IsNullOrWhiteSpace(pending.TargetRoot))
        {
            return;
        }

        try
        {
            var sourceRoot = Path.GetFullPath(pending.SourceRoot);
            var targetRoot = Path.GetFullPath(pending.TargetRoot);
            if (string.Equals(sourceRoot, targetRoot, StringComparison.OrdinalIgnoreCase) ||
                IsSameOrChildPath(sourceRoot, targetRoot) ||
                IsSameOrChildPath(targetRoot, sourceRoot) ||
                !Directory.Exists(sourceRoot) ||
                !Directory.Exists(targetRoot) ||
                InspectModuleDirectoryOwnership(sourceRoot, out _) != ModuleDirectoryOwnership.Owned ||
                InspectModuleDirectoryOwnership(targetRoot, out _) != ModuleDirectoryOwnership.Owned)
            {
                return;
            }

            CopyManagedAssetsForPathMigration(sourceRoot, targetRoot,
                overwriteExisting: pending.InstallKind is null or "PathMigrationPending");
            pending.LastCleanupError = null;
            WriteMovePendingState(pending);
        }
        catch (Exception ex)
        {
            pending.LastCleanupError = FormatExceptionForUser(ex);
            TryRecordPendingFailure(pending, "managed asset copy failed");
            _logger.LogWarning(
                ex,
                "Failed to copy SmartBP managed assets before loading migrated target. SourceRoot={SourceRoot}, TargetRoot={TargetRoot}",
                pending.SourceRoot,
                pending.TargetRoot);
        }
    }

    /// <summary>
    /// 把旧模块目录中的托管模型资产合并复制到新目录。
    /// </summary>
    /// <param name="sourceRoot">旧模块根目录。</param>
    /// <param name="targetRoot">新模块根目录。</param>
    /// <param name="overwriteExisting">显式路径迁移时以来源为准，修复旧版本留下的截断文件；下载目录变更保持目标已有资产。</param>
    private static void CopyManagedAssetsForPathMigration(string sourceRoot, string targetRoot, bool overwriteExisting)
    {
        foreach (var assetRootName in ManagedAssetRootNames)
        {
            var sourceAssetRoot = Path.Combine(sourceRoot, assetRootName);
            if (!Directory.Exists(sourceAssetRoot))
            {
                continue;
            }

            var targetAssetRoot = Path.Combine(targetRoot, assetRootName);
            if (string.Equals(assetRootName, "OCRModels", StringComparison.OrdinalIgnoreCase))
            {
                MergeOcrModelDirectories(
                    sourceAssetRoot,
                    targetAssetRoot,
                    preferExistingOnCollision: !overwriteExisting);
                SynchronizeOcrTopLevelFiles(sourceAssetRoot, targetAssetRoot, Guid.NewGuid().ToString("N"));
                continue;
            }

            CopyDirectory(sourceAssetRoot, targetAssetRoot, overwrite: overwriteExisting);
        }

        RelocateCudaInstallManifests(targetRoot, sourceRoot, targetRoot);
    }

    // 仅在显式目录迁移时更新已有绝对路径契约，不在读取状态时猜测或修补路径。
    private static void RelocateCudaInstallManifests(string copiedRoot, string sourceRoot, string targetRoot)
    {
        var cudaRoot = Path.Combine(copiedRoot, "Runtime", "Paddle", "cuda");
        if (!Directory.Exists(cudaRoot)) return;
        foreach (var versionRoot in Directory.EnumerateDirectories(cudaRoot))
        foreach (var packageRoot in Directory.EnumerateDirectories(versionRoot))
        {
            var manifestPath = Path.Combine(packageRoot, "install.json");
            if (!File.Exists(manifestPath)) continue;
            var manifest = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(manifestPath))
                ?? throw new InvalidDataException($"Invalid CUDA install manifest: {manifestPath}");
            var nativePath = manifest["NativeDirectory"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(nativePath) || !IsSameOrChildPath(nativePath, sourceRoot)) continue;
            manifest["NativeDirectory"] = Path.GetFullPath(Path.Combine(targetRoot, Path.GetRelativePath(sourceRoot, nativePath)));
            var temporaryPath = manifestPath + ".migration.tmp";
            try
            {
                File.WriteAllText(temporaryPath, manifest.ToJsonString(JsonOptions));
                File.Move(temporaryPath, manifestPath, overwrite: true);
            }
            finally
            {
                if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
            }
        }
    }

    /// <summary>
    /// 将旧 Documents 位置中的旧版 OCR 模型目录一次性迁移到 SmartBP 模块根目录。
    /// </summary>
    /// <param name="moduleRoot">当前 SmartBP 模块根目录。</param>
    /// <returns>迁移状态记录完成后结束的任务。</returns>
    private async Task MigrateLegacyOcrModelsOnceAsync(string moduleRoot)
    {
        var state = ReadState();
        if (state?.LegacyOcrModelMigration.Completed == true)
        {
            _logger.LogDebug("Skipping legacy OCR model migration because it has already completed.");
            return;
        }

        var oldRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "neo-bpsys-wpf", "OCRModels");
        var migration = new SmartBpLegacyOcrModelMigrationState();
        if (!Directory.Exists(oldRoot))
        {
            _logger.LogInformation("No legacy OCR model root found. OldRoot={OldRoot}", oldRoot);
            migration.Completed = true;
            migration.Reason = "NoLegacyModels";
            WriteLegacyOcrMigrationState(moduleRoot, migration);
            return;
        }

        if (HasReparsePointInPath(oldRoot) || ContainsReparsePoint(oldRoot))
        {
            _logger.LogWarning("Preserving legacy OCR model directory because it contains a reparse point. OldRoot={OldRoot}", oldRoot);
            migration.Completed = true;
            migration.Reason = "LegacyRootContainsReparsePoint";
            WriteLegacyOcrMigrationState(moduleRoot, migration);
            return;
        }

        var newRoot = Path.Combine(moduleRoot, "OCRModels");
        Directory.CreateDirectory(newRoot);
        foreach (var key in KnownOcrModelKeys)
        {
            var modelDir = Path.Combine(oldRoot, key);
            if (!Directory.Exists(modelDir))
                continue;

            if (!IsLegacyModelReady(modelDir, key))
            {
                _logger.LogDebug("Skipping incomplete legacy OCR model. ModelKey={ModelKey}, ModelDir={ModelDir}", key, modelDir);
                continue;
            }
            if (ContainsReparsePoint(modelDir))
            {
                _logger.LogWarning("Preserving legacy OCR model containing a reparse point. ModelKey={ModelKey}, ModelDir={ModelDir}", key, modelDir);
                migration.PendingCleanupModelKeys.Add(key);
                continue;
            }

            var staging = Path.Combine(newRoot, $".{key}.migration-{Guid.NewGuid():N}");
            var target = Path.Combine(newRoot, key);
            if (Directory.Exists(target))
            {
                _logger.LogInformation("Preserving existing module OCR model instead of replacing it with a legacy copy. ModelKey={ModelKey}, Target={Target}", key, target);
                migration.PendingCleanupModelKeys.Add(key);
                continue;
            }

            try
            {
                CopyDirectory(modelDir, staging);
                if (!IsLegacyModelReady(staging, key))
                {
                    _logger.LogWarning("Legacy OCR model copy verification failed. ModelKey={ModelKey}, Staging={Staging}", key, staging);
                    migration.PendingCleanupModelKeys.Add(key);
                    continue;
                }

                if (Directory.Exists(target))
                {
                    _logger.LogInformation("Preserving concurrently created module OCR model. ModelKey={ModelKey}, Target={Target}", key, target);
                    migration.PendingCleanupModelKeys.Add(key);
                    continue;
                }

                Directory.Move(staging, target);
                migration.PendingCleanupModelKeys.Add(key);
                _logger.LogInformation("Copied legacy OCR model and retained its original files. ModelKey={ModelKey}, Target={Target}, LegacySource={LegacySource}", key, target, modelDir);
            }
            finally
            {
                if (Directory.Exists(staging))
                {
                    try { DeletePrivateStagingDirectory(staging, newRoot); }
                    catch (Exception ex) { _logger.LogWarning(ex, "Failed to clean temporary legacy model copy. Staging={Staging}", staging); }
                }
            }
        }

        migration.Completed = true;
        migration.Reason = migration.PendingCleanupModelKeys.Count == 0 ? "Completed" : "LegacyModelsRetainedForSafety";
        WriteLegacyOcrMigrationState(moduleRoot, migration);
        await Task.CompletedTask;
    }

    private void WriteLegacyOcrMigrationState(string moduleRoot, SmartBpLegacyOcrModelMigrationState migration)
    {
        var state = ReadState() ?? new SmartBpModuleState();
        state.ModuleRoot = moduleRoot;
        state.LegacyOcrModelMigration = migration;
        WriteState(state);
    }

    /// <summary>
    /// 判断旧版 PaddleOCR 模型目录是否包含所有必需的推理组件。
    /// </summary>
    /// <param name="modelRoot">旧版模型根目录。</param>
    /// <returns>当 det、cls 和 rec 组件都存在时返回 <see langword="true"/>。</returns>
    private static bool IsLegacyModelReady(string modelRoot, string? modelKey = null)
    {
        try
        {
            if (!Directory.Exists(modelRoot) ||
                (File.GetAttributes(modelRoot) & FileAttributes.ReparsePoint) != 0 ||
                ContainsReparsePoint(modelRoot))
                return false;

            var componentsReady = new[] { "det", "cls", "rec" }.All(component =>
            {
                var directory = Path.Combine(modelRoot, component);
                return IsNonEmptyRegularFile(Path.Combine(directory, "inference.pdiparams")) &&
                       (IsNonEmptyRegularFile(Path.Combine(directory, "inference.pdmodel")) ||
                        IsNonEmptyRegularFile(Path.Combine(directory, "inference.json")));
            });
            if (!componentsReady) return false;

            var selectedKey = modelKey ?? Path.GetFileName(modelRoot);
            return string.Equals(selectedKey, "zh-cn-v5-mobile", StringComparison.OrdinalIgnoreCase) ||
                   IsNonEmptyRegularFile(Path.Combine(modelRoot, "dict.txt"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool IsNonEmptyRegularFile(string path)
    {
        try
        {
            return File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0 && new FileInfo(path).Length > 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// 递归复制目录树并保留相对路径。
    /// </summary>
    /// <param name="source">源目录。</param>
    /// <param name="target">目标目录。</param>
    /// <param name="overwrite">是否覆盖目标已有文件。</param>
    private static void CopyDirectory(
        string source,
        string target,
        bool overwrite = true,
        Func<string, bool>? skipRelativePath = null,
        CancellationToken cancellationToken = default)
    {
        if (HasReparsePointInPath(source) || ContainsReparsePoint(source))
            throw new IOException($"Refused to copy a directory containing a reparse point: {source}");
        if (HasReparsePointInPath(target))
            throw new IOException($"Refused to copy into a path containing a reparse point: {target}");

        var normalizedSource = NormalizePath(source);
        var normalizedTarget = NormalizePath(target);
        var pending = new Stack<string>();
        pending.Push(normalizedSource);
        Directory.CreateDirectory(normalizedTarget);

        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sourceDirectory = pending.Pop();
            foreach (var entry in Directory.EnumerateFileSystemEntries(sourceDirectory))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var relativePath = Path.GetRelativePath(normalizedSource, entry).Replace('\\', '/');
                if (skipRelativePath?.Invoke(relativePath) == true)
                    continue;

                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException($"Refused to copy a reparse point: {entry}");

                var destination = ResolveModuleRelativePath(normalizedTarget, relativePath);
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    Directory.CreateDirectory(destination);
                    pending.Push(entry);
                    continue;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                if (overwrite || !File.Exists(destination))
                    File.Copy(entry, destination, overwrite);
            }
        }
    }

    /// <summary>
    /// 替换模块文件，同时保留运行时托管的 OCR 和 AI 资产目录。
    /// </summary>
    /// <param name="sourceRoot">已校验的替换模块根目录。</param>
    /// <param name="targetRoot">要更新的现有模块根目录。</param>
    /// <param name="relocateRuntime">是否在显式目录迁移时更新 CUDA 安装记录中的绝对路径。</param>
    private bool ReplaceModuleRootPreservingManagedAssets(
        string sourceRoot,
        string targetRoot,
        bool relocateRuntime = false,
        CancellationToken cancellationToken = default)
    {
        var normalizedSourceRoot = NormalizePath(sourceRoot);
        var normalizedTargetRoot = NormalizePath(targetRoot);
        if (IsSameOrChildPath(normalizedSourceRoot, normalizedTargetRoot) ||
            IsSameOrChildPath(normalizedTargetRoot, normalizedSourceRoot))
        {
            throw new InvalidOperationException("SmartBP source and target directories overlap.");
        }
        var transaction = PrepareTransactionalModuleRoot(
            normalizedSourceRoot,
            normalizedTargetRoot,
            relocateRuntime ? normalizedSourceRoot : null,
            relocateRuntime ? SmartBpModuleTransactionKind.PathMigration : SmartBpModuleTransactionKind.ArchiveImport,
            relocateRuntime,
            cancellationToken);

        if (IsModulePhysicallyLoaded)
        {
            transaction.Phase = SmartBpModuleTransactionPhase.AwaitingRestart;
            WriteModuleTransactionState(transaction);
            PersistPendingModuleRoot(normalizedTargetRoot, transaction);
            IsRestartRequiredForPendingModuleImport = true;
            return true;
        }

        try
        {
            CommitTransactionalModuleRoot(transaction);
            return false;
        }
        catch (IOException ex) when (IsModuleFileLockException(ex))
        {
            transaction.Phase = SmartBpModuleTransactionPhase.AwaitingRestart;
            transaction.LastFailedStage = "Commit";
            transaction.LastError = FormatExceptionForUser(ex);
            WriteModuleTransactionState(transaction);
            PersistPendingModuleRoot(normalizedTargetRoot, transaction);
            IsRestartRequiredForPendingModuleImport = true;
            _logger.LogInformation(ex, "SmartBP module commit awaits restart because a module file is locked. OperationId={OperationId}, TargetRoot={TargetRoot}", transaction.OperationId, normalizedTargetRoot);
            return true;
        }
    }

    private static bool IsModuleFileLockException(Exception exception)
    {
        var errorCode = exception.HResult & 0xFFFF;
        return errorCode is 32 or 33;
    }

    private void PersistPendingModuleRoot(string targetRoot, SmartBpModuleTransactionState transaction)
    {
        var state = ReadState() ?? new SmartBpModuleState();
        state.SchemaVersion = 2;
        state.PreferredModuleRoot = targetRoot;
        state.PendingModuleRoot = targetRoot;
        state.InstallKind = transaction.Kind.ToString();
        WriteState(state);

        var pending = ReadMovePendingState();
        if (pending is null || !string.Equals(pending.TransactionOperationId, transaction.OperationId, StringComparison.Ordinal))
        {
            var activeRoot = IsModulePhysicallyLoaded ? ModuleRoot : state.ModuleRoot;
            pending = new SmartBpModuleMovePendingState
            {
                SourceRoot = string.IsNullOrWhiteSpace(activeRoot) ? targetRoot : activeRoot,
                TargetRoot = targetRoot,
                InstallKind = transaction.Kind.ToString(),
                CreatedAt = transaction.CreatedAt
            };
        }
        pending.TransactionOperationId = transaction.OperationId;
        pending.TargetRoot = targetRoot;
        pending.PreparedRoot = Directory.Exists(transaction.StagingRoot) ? transaction.StagingRoot : null;
        WriteMovePendingState(pending);
    }

    /// <summary>
    /// 当文件系统项是已存在的文件或目录时删除它。
    /// </summary>
    /// <param name="path">要删除的文件或目录路径。</param>
    private static void DeleteFileSystemEntry(string path)
    {
        if (Directory.Exists(path))
        {
            if (HasReparsePointInPath(path) || ContainsReparsePoint(path))
                throw new IOException($"Refused to recursively delete a directory containing a reparse point: {path}");
            Directory.Delete(path, recursive: true);
            return;
        }

        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    /// <summary>
    /// 报告当前程序集是否使用 DEBUG 符号编译。
    /// </summary>
    /// <returns>调试构建时返回 <see langword="true"/>。</returns>
    private static bool IsDebugBuild()
    {
#if DEBUG
        return true;
#else
        return false;
#endif
    }

    /// <summary>
    /// 报告当前程序集是否使用 PREVIEW 符号编译。
    /// </summary>
    /// <returns>预览构建时返回 <see langword="true"/>。</returns>
    private static bool IsPreviewBuild()
    {
#if PREVIEW
        return true;
#else
        return false;
#endif
    }

    /// <summary>
    /// 获取与当前应用版本匹配的发布标签中附带的 SmartBP 模块 manifest。
    /// 优先直接访问 GitHub Releases 下载当前 tag 对应的 <c>SmartBpModuleManifest.json</c>，
    /// 失败时回退到 <c>https://smartbp-module-manifest.plfjy.top/?tag={tag}</c> 获取。
    /// 只检查当前应用版本对应的 tag，不会获取最新 release。
    /// </summary>
    /// <returns>要求的模块 manifest；无法获取发布元数据时返回 <see langword="null"/>。</returns>
    private async Task<SmartBpModuleManifest?> TryFetchCurrentTagManifestAsync(CancellationToken cancellationToken = default)
    {
        var tag = AppConstants.AppVersion;
        if (string.IsNullOrWhiteSpace(tag))
        {
            _logger.LogWarning("Skipped SmartBP module manifest fetch because current app version is empty.");
            return null;
        }

        if (_releaseAssetCoordinator is not null)
        {
            var (releaseManifest, source) = await _releaseAssetCoordinator.FetchManifestAsync(
                tag,
                cancellationToken,
                IsModuleDownloadWorkflowActive ? SetModuleDownloadSource : null,
                IsModuleDownloadWorkflowActive ? SetModuleDownloadPhase : null).ConfigureAwait(false);
            if (releaseManifest is not null)
            {
                _logger.LogInformation("Using SmartBP release manifest. OperationId={OperationId}, Tag={Tag}, Source={Source}", _currentLifecycleOperationId, tag, source);
                return releaseManifest;
            }

            _logger.LogWarning("All configured SmartBP release manifest sources failed. OperationId={OperationId}, Tag={Tag}; trying the existing Workers fallback.", _currentLifecycleOperationId, tag);
            if (IsModuleDownloadWorkflowActive)
            {
                SetModuleDownloadPhase("SmartBpModuleDownloadPhaseManifestFallback");
                SetModuleDownloadSource("Workers");
            }
            return await _releaseAssetCoordinator.FetchWorkersFallbackManifestAsync(tag, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var githubUrl = ReleaseAssetUrlBuilder.GitHub(tag, ModuleManifestAssetName);
            var manifest = await TryDownloadModuleManifestAsync(githubUrl, "GitHub Releases");
            if (manifest != null)
                return manifest;
        }

        // Fallback 到 smartbp-module-manifest.plfjy.top
        var fallbackUrl = $"{ModuleManifestFallbackBaseUrl}?tag={Uri.EscapeDataString(tag)}";
        cancellationToken.ThrowIfCancellationRequested();
        return await TryDownloadModuleManifestAsync(fallbackUrl, "fallback manifest proxy");
    }

    /// <summary>
    /// 从指定 URL 下载并反序列化 SmartBP 模块 manifest。
    /// </summary>
    /// <param name="url">manifest JSON 下载地址。</param>
    /// <param name="sourceLabel">用于日志的来源标签。</param>
    /// <returns>成功下载并反序列化时返回 manifest；失败时返回 <see langword="null"/>。</returns>
    private async Task<SmartBpModuleManifest?> TryDownloadModuleManifestAsync(string url, string sourceLabel)
    {
        try
        {
            using var httpClient = new HttpClient
            {
                MaxResponseContentBufferSize = SmartBpModuleConstants.MaxManifestBytes
            };
            httpClient.DefaultRequestHeaders.UserAgent.ParseAdd(AppConstants.AppName);
            _logger.LogInformation("Downloading SmartBP module manifest from {Source}. Url={Url}", sourceLabel, url);
            // ResponseContentRead 在无 Content-Length 或分块响应下也执行缓冲区上限；
            // 不经整份 UTF-16 字符串，解析显式放到后台，避免缓冲命中时占用 UI 线程。
            using var response = await httpClient.GetAsync(url, HttpCompletionOption.ResponseContentRead).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
            return await Task.Run(async () =>
                await JsonSerializer.DeserializeAsync<SmartBpModuleManifest>(stream, JsonOptions).ConfigureAwait(false)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to fetch SmartBP module manifest from {Source}. Url={Url}", sourceLabel, url);
            return null;
        }
    }

    /// <summary>
    /// 为中文用户应用已配置的 GitHub 代理镜像。
    /// </summary>
    /// <param name="url">原始下载 URL。</param>
    /// <returns>已配置镜像时返回镜像 URL；否则返回原始 URL。</returns>
    private string GetMirroredDownloadUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return url;

        var cultureName = _settingsHostService.Settings.CultureInfo.Name;
        var isSimplifiedChinese = cultureName.Equals("zh-CN", StringComparison.OrdinalIgnoreCase) ||
                                  cultureName.Equals("zh-Hans", StringComparison.OrdinalIgnoreCase) ||
                                  cultureName.StartsWith("zh-Hans-", StringComparison.OrdinalIgnoreCase) ||
                                  cultureName.Equals("zh-SG", StringComparison.OrdinalIgnoreCase) ||
                                  cultureName.Equals("zh-MY", StringComparison.OrdinalIgnoreCase);
        if (!isSimplifiedChinese)
            return url;

        var mirror = _settingsHostService.Settings.GhProxyMirror;
        return string.IsNullOrWhiteSpace(mirror) ? url : mirror + url;
    }

    /// <summary>
    /// 将异常链扁平化为紧凑的用户可读诊断字符串。
    /// </summary>
    /// <param name="exception">要格式化的异常。</param>
    /// <returns>去重后的消息摘要。</returns>
    private static string FormatExceptionForUser(Exception exception)
    {
        var messages = new List<string>();
        for (var current = exception; current != null; current = current.InnerException)
        {
            if (!string.IsNullOrWhiteSpace(current.Message))
                messages.Add(current.Message);
        }

        if (exception is ReflectionTypeLoadException reflectionTypeLoadException)
        {
            messages.AddRange(reflectionTypeLoadException.LoaderExceptions
                .Where(e => !string.IsNullOrWhiteSpace(e?.Message))
                .Select(e => e!.Message));
        }

        return string.Join(" | ", messages.Distinct(StringComparer.Ordinal));
    }

}
