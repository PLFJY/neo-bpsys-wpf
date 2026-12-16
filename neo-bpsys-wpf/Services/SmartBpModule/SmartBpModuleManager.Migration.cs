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
using neo_bpsys_wpf.Services;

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
        SmartBpModuleManifest? manifest)
    {
        var normalizedCandidateRoot = Path.GetFullPath(candidateRoot);
        var normalizedTargetRoot = Path.GetFullPath(targetRoot);
        EnsureInstallTargetIsSafe(normalizedTargetRoot);
        EnsureNoReparsePoints(normalizedCandidateRoot, includeDescendants: true);
        var pendingParent = Path.Combine(AppConstants.AppDataPath, PendingArchiveImportDirectoryName);
        var preparedRoot = Path.Combine(pendingParent, Guid.NewGuid().ToString("N"));
        var state = ReadState();

        if (IsSameOrChildPath(preparedRoot, normalizedTargetRoot) ||
            IsSameOrChildPath(normalizedTargetRoot, preparedRoot))
        {
            throw new InvalidOperationException("Pending SmartBP module path overlaps the target module path.");
        }

        // 已加载模块可能持有 native DLL 句柄，因此压缩包导入先暂存，
        // 并在下一次进程启动、模块加载前完成替换。
        var existingPending = ReadMovePendingState();
        EnsureNoReparsePoints(pendingParent);
        Directory.CreateDirectory(pendingParent);
        // TEMP 和 APPDATA 可能位于不同卷；完整复制成功后才发布 pending 标记。
        try
        {
            Directory.CreateDirectory(preparedRoot);
            CopyDirectory(normalizedCandidateRoot, preparedRoot);
            if (!ValidateModuleDirectoryCore(preparedRoot, false, out _, out var error, verifyHashes: true))
                throw new InvalidOperationException($"Prepared SmartBP module failed validation: {error}");
        }
        catch
        {
            if (Directory.Exists(preparedRoot))
            {
                EnsureNoReparsePoints(preparedRoot, includeDescendants: true);
                Directory.Delete(preparedRoot, recursive: true);
            }
            throw;
        }
        AbandonPendingModuleOperation(existingPending, "new archive import staged");

        var sourceRoot = IsModulePhysicallyLoaded
            ? Path.GetFullPath(ModuleRoot)
            : normalizedTargetRoot;

        WriteMovePendingState(new SmartBpModuleMovePendingState
        {
            SourceRoot = sourceRoot,
            TargetRoot = normalizedTargetRoot,
            PreparedRoot = preparedRoot,
            InstallKind = installKind,
            CreatedAt = DateTimeOffset.UtcNow
        });

        WriteState(new SmartBpModuleState
        {
            ModuleRoot = normalizedTargetRoot,
            ModuleVersion = manifest?.ModuleVersion ?? state?.ModuleVersion,
            RuntimeAbiVersion = manifest?.RuntimeAbiVersion ?? state?.RuntimeAbiVersion,
            Rid = manifest?.Rid ?? state?.Rid,
            InstallKind = installKind,
            LastLoadedSuccessfully = false,
            LastLoadedAt = null,
            LegacyOcrModelMigration = state?.LegacyOcrModelMigration ?? new SmartBpLegacyOcrModelMigrationState()
        });

        if (!IsModulePhysicallyLoaded)
        {
            ModuleRoot = normalizedTargetRoot;
        }

        LastFailureMessage = string.Empty;
        IsRestartRequiredForPendingModuleImport = true;
        _logger.LogInformation(
            "SmartBP module archive import staged for next restart. PreparedRoot={PreparedRoot}, TargetRoot={TargetRoot}, InstallKind={InstallKind}",
            preparedRoot,
            normalizedTargetRoot,
            installKind);
    }

    /// <summary>
    /// 放弃旧的待处理模块操作。即使旧暂存目录无法删除，也会移除标记，
    /// 防止一次失败永久阻塞后续下载或迁移。
    /// </summary>
    /// <param name="pending">待放弃的操作。</param>
    /// <param name="reason">用于日志的放弃原因。</param>
    private void AbandonPendingModuleOperation(SmartBpModuleMovePendingState? pending, string reason)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(pending?.PreparedRoot) &&
                IsManagedPendingArchivePath(pending.PreparedRoot) &&
                Directory.Exists(pending.PreparedRoot))
            {
                EnsureNoReparsePoints(pending.PreparedRoot, includeDescendants: true);
                Directory.Delete(pending.PreparedRoot, recursive: true);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Failed to clean abandoned pending SmartBP module archive directory. PreparedRoot={PreparedRoot}, Reason={Reason}",
                pending?.PreparedRoot,
                reason);
        }

        try
        {
            if (File.Exists(MovePendingFilePath))
            {
                File.Delete(MovePendingFilePath);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to delete abandoned SmartBP module marker. Reason={Reason}", reason);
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
        return IsSameOrChildPath(path, pendingParent) &&
               !string.Equals(
                   Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                   Path.GetFullPath(pendingParent).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                   StringComparison.OrdinalIgnoreCase);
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
            var preparedRoot = Path.GetFullPath(pending.PreparedRoot);
            var targetRoot = Path.GetFullPath(pending.TargetRoot);
            EnsureInstallTargetIsSafe(targetRoot);
            EnsureNoReparsePoints(preparedRoot, includeDescendants: true);
            if (!Directory.Exists(preparedRoot))
            {
                _logger.LogWarning(
                    "Discarding pending SmartBP module archive import because prepared directory is missing: {PreparedRoot}",
                    preparedRoot);
                DiscardPendingArchivePreservingMigration(pending, "prepared directory missing");
                return true;
            }

            if (IsSameOrChildPath(preparedRoot, targetRoot) ||
                IsSameOrChildPath(targetRoot, preparedRoot))
            {
                _logger.LogWarning(
                    "Discarding pending SmartBP module archive import with unsafe paths. PreparedRoot={PreparedRoot}, TargetRoot={TargetRoot}",
                    preparedRoot,
                    targetRoot);
                AbandonPendingModuleOperation(pending, "unsafe pending paths");
                return true;
            }

            if (!ValidateModuleDirectoryCore(
                    preparedRoot,
                    allowDevelopmentDirectory: false,
                    out _,
                    out var validationError, verifyHashes: true))
            {
                _logger.LogWarning(
                    "Discarding invalid pending SmartBP module archive import. PreparedRoot={PreparedRoot}, Error={Error}",
                    preparedRoot,
                    validationError);
                DiscardPendingArchivePreservingMigration(pending, "prepared module validation failed");
                return true;
            }

            // 运行时托管模型可能体积较大且由用户下载；替换代码/资源时
            // 保留同一模块根目录下的 OCR 或 AI 资产。
            ReplaceModuleRootPreservingManagedAssets(preparedRoot, targetRoot);
            if (IsManagedPendingArchivePath(preparedRoot))
            {
                try
                {
                    EnsureNoReparsePoints(preparedRoot, includeDescendants: true);
                    Directory.Delete(preparedRoot, recursive: true);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to clean completed SmartBP module archive staging directory: {PreparedRoot}", preparedRoot);
                }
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
        AbandonPendingModuleOperation(pending, reason);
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
        EnsureNoReparsePoints(sourceRoot, includeDescendants: true);
        EnsureInstallTargetIsSafe(targetRoot);
        await Task.Run(() => ReplaceModuleRootPreservingManagedAssets(sourceRoot, targetRoot, relocateRuntime: true));
    }

    private void EnsureMigrationTargetIsModuleOrEmpty(string targetRoot, bool allowKnownManagedTarget = false)
    {
        if (File.Exists(targetRoot))
            throw new InvalidOperationException("Target module path is a file, not a directory.");
        var targetExists = Directory.Exists(targetRoot);
        if (targetExists && Directory.EnumerateFileSystemEntries(targetRoot).Any())
        {
            if (!allowKnownManagedTarget && !HasSmartBpModuleMarker(targetRoot) && !HasSmartBpComponentIdentity(targetRoot))
                throw new InvalidOperationException(
                    "Target directory is not empty and does not contain a SmartBP component manifest.");
        }
    }

    /// <summary>
    /// 判断目录是否带有本模块的安装标记；标记存在即视为可修复的模块目录，即使清单已损坏。
    /// </summary>
    /// <param name="moduleRoot">候选模块目录。</param>
    /// <returns>存在模块标记时返回 <see langword="true"/>。</returns>
    private static bool HasSmartBpModuleMarker(string moduleRoot)
    {
        return File.Exists(Path.Combine(moduleRoot, "component.json"))
               || File.Exists(Path.Combine(moduleRoot, "module-version.txt"))
               || File.Exists(Path.Combine(moduleRoot, SmartBpModuleConstants.EntryAssemblyName));
    }

    private void TryRecoverPendingModuleMigration(SmartBpModuleMovePendingState pending)
    {
        // 下载目录变更并不代表要求复制旧模块；只恢复明确的路径迁移（旧标记的 InstallKind 为空）。
        if (!string.IsNullOrWhiteSpace(pending.PreparedRoot) ||
            (pending.InstallKind != null && pending.InstallKind != "PathMigrationPending") ||
            string.IsNullOrWhiteSpace(pending.SourceRoot) || string.IsNullOrWhiteSpace(pending.TargetRoot))
            return;

        try
        {
            var sourceRoot = Path.GetFullPath(pending.SourceRoot);
            var targetRoot = Path.GetFullPath(pending.TargetRoot);
            EnsureNoReparsePoints(sourceRoot, includeDescendants: true);
            EnsureInstallTargetIsSafe(targetRoot);
            if (IsSameOrChildPath(sourceRoot, targetRoot) || IsSameOrChildPath(targetRoot, sourceRoot) ||
                ValidateModuleDirectoryCore(targetRoot, false, out _, out _, verifyHashes: true))
                return;
            if (!ValidateModuleDirectoryCore(sourceRoot, false, out _, out var error, verifyHashes: true))
            {
                _logger.LogWarning("SmartBP migration recovery has no complete source. SourceRoot={SourceRoot}, Error={Error}", sourceRoot, error);
                return;
            }

            _logger.LogWarning("Recovering incomplete SmartBP module migration from intact source. SourceRoot={SourceRoot}, TargetRoot={TargetRoot}", sourceRoot, targetRoot);
            ReplaceModuleRootPreservingManagedAssets(sourceRoot, targetRoot, relocateRuntime: true);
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
                return null;
            }

            return JsonSerializer.Deserialize<SmartBpModuleMovePendingState>(
                File.ReadAllText(MovePendingFilePath),
                JsonOptions);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to read SmartBP module move marker: {Marker}", MovePendingFilePath);
            AbandonPendingModuleOperation(null, "marker could not be read");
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

        if (!string.IsNullOrWhiteSpace(pending.PreparedRoot))
        {
            _logger.LogDebug(
                "Skipping SmartBP module move cleanup because an archive import is still pending. PreparedRoot={PreparedRoot}, TargetRoot={TargetRoot}",
                pending.PreparedRoot,
                normalizedTargetRoot);
            return;
        }

        if (string.Equals(normalizedSourceRoot, normalizedTargetRoot, StringComparison.OrdinalIgnoreCase) ||
            IsSameOrChildPath(normalizedTargetRoot, normalizedSourceRoot) ||
            IsSameOrChildPath(normalizedSourceRoot, normalizedTargetRoot))
        {
            _logger.LogWarning(
                "SmartBP module move marker contains unsafe source/target pair. SourceRoot={SourceRoot}, TargetRoot={TargetRoot}",
                normalizedSourceRoot,
                normalizedTargetRoot);
            AbandonPendingModuleOperation(pending, "path migration source and target overlap");
            return;
        }

        try
        {
            EnsureInstallTargetIsSafe(normalizedTargetRoot);
            EnsureInstallTargetIsSafe(normalizedSourceRoot);
            if (Directory.Exists(normalizedSourceRoot))
            {
                CopyManagedAssetsForPathMigration(normalizedSourceRoot, normalizedTargetRoot,
                    overwriteExisting: pending.InstallKind is null or "PathMigrationPending");
                Directory.Delete(normalizedSourceRoot, recursive: true);
                _logger.LogInformation(
                    "Deleted old SmartBP module directory after successful target load. SourceRoot={SourceRoot}, TargetRoot={TargetRoot}",
                    normalizedSourceRoot,
                    normalizedTargetRoot);
            }

            File.Delete(MovePendingFilePath);
        }
        catch (Exception ex)
        {
            pending.LastCleanupError = FormatExceptionForUser(ex);
            TryRecordPendingFailure(pending, "old module cleanup failed");
            _logger.LogWarning(
                ex,
                "SmartBP module target loaded, but old directory cleanup is still pending. SourceRoot={SourceRoot}, TargetRoot={TargetRoot}",
                normalizedSourceRoot,
                normalizedTargetRoot);
        }
    }

    /// <summary>
    /// 在新模块加载前尽力复制旧目录中的托管模型资产。
    /// 复制失败不会阻止新模块加载，pending 标记会保留供后续启动重试。
    /// </summary>
    /// <param name="pending">待完成的路径迁移状态。</param>
    private void TryCopyManagedAssetsBeforeTargetLoad(SmartBpModuleMovePendingState pending)
    {
        if (!string.IsNullOrWhiteSpace(pending.PreparedRoot) ||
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
                !Directory.Exists(targetRoot))
            {
                return;
            }

            EnsureNoReparsePoints(sourceRoot, includeDescendants: true);
            EnsureInstallTargetIsSafe(targetRoot);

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
        EnsureNoReparsePoints(sourceRoot, includeDescendants: true);
        EnsureNoReparsePoints(targetRoot, includeDescendants: true);
        foreach (var assetRootName in ManagedAssetRootNames)
        {
            var sourceAssetRoot = Path.Combine(sourceRoot, assetRootName);
            if (!Directory.Exists(sourceAssetRoot))
            {
                continue;
            }

            var targetAssetRoot = Path.Combine(targetRoot, assetRootName);
            foreach (var directory in Directory.EnumerateDirectories(sourceAssetRoot, "*", SearchOption.AllDirectories))
            {
                Directory.CreateDirectory(Path.Combine(targetAssetRoot, Path.GetRelativePath(sourceAssetRoot, directory)));
            }

            foreach (var sourceFile in Directory.EnumerateFiles(sourceAssetRoot, "*", SearchOption.AllDirectories))
            {
                var targetFile = Path.Combine(targetAssetRoot, Path.GetRelativePath(sourceAssetRoot, sourceFile));
                if (File.Exists(targetFile) && !overwriteExisting)
                {
                    continue;
                }
                if (File.Exists(targetFile) && new FileInfo(sourceFile).Length == new FileInfo(targetFile).Length &&
                    string.Equals(ComputeSha256(sourceFile), ComputeSha256(targetFile), StringComparison.OrdinalIgnoreCase))
                    continue;

                Directory.CreateDirectory(Path.GetDirectoryName(targetFile)!);
                var temporaryFile = targetFile + $".migration-{Guid.NewGuid():N}.tmp";
                try
                {
                    File.Copy(sourceFile, temporaryFile, overwrite: false);
                    File.Move(temporaryFile, targetFile, overwrite: overwriteExisting);
                }
                finally
                {
                    if (File.Exists(temporaryFile))
                    {
                        File.Delete(temporaryFile);
                    }
                }
            }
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
            WriteState(new SmartBpModuleState { ModuleRoot = moduleRoot, LegacyOcrModelMigration = migration });
            return;
        }

        var newRoot = Path.Combine(moduleRoot, "OCRModels");
        Directory.CreateDirectory(newRoot);
        foreach (var key in KnownOcrModelKeys)
        {
            var modelDir = Path.Combine(oldRoot, key);
            if (!Directory.Exists(modelDir))
                continue;

            if (!IsLegacyModelReady(modelDir))
            {
                _logger.LogDebug("Skipping incomplete legacy OCR model. ModelKey={ModelKey}, ModelDir={ModelDir}", key, modelDir);
                continue;
            }
            var staging = Path.Combine(newRoot, $"{key}.staging");
            var target = Path.Combine(newRoot, key);
            if (Directory.Exists(staging))
                Directory.Delete(staging, recursive: true);
            CopyDirectory(modelDir, staging);
            if (!IsLegacyModelReady(staging))
            {
                _logger.LogWarning("Legacy OCR model copy verification failed. ModelKey={ModelKey}, Staging={Staging}", key, staging);
                Directory.Delete(staging, recursive: true);
                continue;
            }
            if (Directory.Exists(target))
                Directory.Delete(target, recursive: true);
            Directory.Move(staging, target);
            try
            {
                Directory.Delete(modelDir, recursive: true);
                _logger.LogInformation("Migrated legacy OCR model. ModelKey={ModelKey}, Target={Target}", key, target);
            }
            catch
            {
                _logger.LogWarning("Legacy OCR model migrated but cleanup is pending. ModelKey={ModelKey}, ModelDir={ModelDir}", key, modelDir);
                migration.PendingCleanupModelKeys.Add(key);
            }
        }

        migration.Completed = true;
        migration.Reason = migration.PendingCleanupModelKeys.Count == 0 ? "Completed" : "PendingCleanup";
        WriteState(new SmartBpModuleState { ModuleRoot = moduleRoot, LegacyOcrModelMigration = migration });
        await Task.CompletedTask;
    }

    /// <summary>
    /// 判断旧版 PaddleOCR 模型目录是否包含所有必需的推理组件。
    /// </summary>
    /// <param name="modelRoot">旧版模型根目录。</param>
    /// <returns>当 det、cls 和 rec 组件都存在时返回 <see langword="true"/>。</returns>
    private static bool IsLegacyModelReady(string modelRoot) =>
        new[] { "det", "cls", "rec" }.All(component =>
        {
            var dir = Path.Combine(modelRoot, component);
            return File.Exists(Path.Combine(dir, "inference.pdiparams")) &&
                   (File.Exists(Path.Combine(dir, "inference.pdmodel")) ||
                    File.Exists(Path.Combine(dir, "inference.json")));
        });

    /// <summary>
    /// 递归复制目录树并保留相对路径。
    /// </summary>
    /// <param name="source">源目录。</param>
    /// <param name="target">目标目录。</param>
    /// <param name="overwrite">是否覆盖目标已有文件。</param>
    private static void CopyDirectory(string source, string target, bool overwrite = true)
    {
        EnsureNoReparsePoints(source, includeDescendants: true);
        foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(target, Path.GetRelativePath(source, directory)));
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var destination = Path.Combine(target, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            if (overwrite || !File.Exists(destination)) File.Copy(file, destination, overwrite);
        }
    }

    /// <summary>
    /// 替换模块文件，同时保留运行时托管的 OCR 和 AI 资产目录。
    /// </summary>
    /// <param name="sourceRoot">已校验的替换模块根目录。</param>
    /// <param name="targetRoot">要更新的现有模块根目录。</param>
    /// <param name="relocateRuntime">是否在显式目录迁移时更新 CUDA 安装记录中的绝对路径。</param>
    private void ReplaceModuleRootPreservingManagedAssets(string sourceRoot, string targetRoot, bool relocateRuntime = false)
    {
        var normalizedSourceRoot = Path.GetFullPath(sourceRoot);
        var normalizedTargetRoot = Path.GetFullPath(targetRoot);
        if (IsSameOrChildPath(normalizedSourceRoot, normalizedTargetRoot) ||
            IsSameOrChildPath(normalizedTargetRoot, normalizedSourceRoot))
            throw new InvalidOperationException("SmartBP replacement source and target paths overlap.");

        EnsureNoReparsePoints(normalizedSourceRoot, includeDescendants: true);
        EnsureInstallTargetIsSafe(normalizedTargetRoot);
        if (!ValidateModuleDirectoryCore(normalizedSourceRoot, allowDevelopmentDirectory: false, out _, out var sourceError, verifyHashes: true))
            throw new InvalidOperationException($"SmartBP replacement source failed validation: {sourceError}");

        var targetParent = Path.GetDirectoryName(normalizedTargetRoot)!;
        var targetName = Path.GetFileName(normalizedTargetRoot);
        Directory.CreateDirectory(targetParent);
        var replacementRoot = Path.Combine(targetParent, $".{targetName}.install-{Guid.NewGuid():N}");
        var backupRoot = Path.Combine(targetParent, $".{targetName}.backup-{Guid.NewGuid():N}");

        _logger.LogInformation(
            "Replacing SmartBP module target root while preserving managed model assets. TargetRoot={TargetRoot}",
            normalizedTargetRoot);

        try
        {
            // Build the complete replacement on the destination volume before touching the
            // existing installation. The archive staging directory may be on another drive.
            Directory.CreateDirectory(replacementRoot);
            CopyDirectory(normalizedSourceRoot, replacementRoot);
            if (Directory.Exists(normalizedTargetRoot))
            {
                foreach (var assetRootName in ManagedAssetRootNames)
                {
                    var existingAssetRoot = Path.Combine(normalizedTargetRoot, assetRootName);
                    if (!Directory.Exists(existingAssetRoot))
                    {
                        continue;
                    }

                    var replacementAssetRoot = Path.Combine(replacementRoot, assetRootName);
                    if (!relocateRuntime) DeleteFileSystemEntry(replacementAssetRoot);
                    Directory.CreateDirectory(replacementAssetRoot);
                    CopyDirectory(existingAssetRoot, replacementAssetRoot, overwrite: !relocateRuntime);
                }
            }

            if (relocateRuntime)
                RelocateCudaInstallManifests(replacementRoot, normalizedSourceRoot, normalizedTargetRoot);

            if (!ValidateModuleDirectoryCore(replacementRoot, allowDevelopmentDirectory: false, out _, out var validationError, verifyHashes: true))
            {
                throw new InvalidOperationException($"Prepared SmartBP module replacement failed validation: {validationError}");
            }

            var targetMoved = false;
            try
            {
                EnsureInstallTargetIsSafe(normalizedTargetRoot);
                EnsureNoReparsePoints(replacementRoot, includeDescendants: true);
                if (Directory.Exists(normalizedTargetRoot))
                {
                    Directory.Move(normalizedTargetRoot, backupRoot);
                    targetMoved = true;
                }

                Directory.Move(replacementRoot, normalizedTargetRoot);
            }
            catch
            {
                if (targetMoved && !Directory.Exists(normalizedTargetRoot))
                {
                    Directory.Move(backupRoot, normalizedTargetRoot);
                }

                throw;
            }

            if (targetMoved)
            {
                try
                {
                    EnsureNoReparsePoints(backupRoot, includeDescendants: true);
                    Directory.Delete(backupRoot, recursive: true);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "SmartBP module replacement succeeded, but old directory cleanup failed. BackupRoot={BackupRoot}", backupRoot);
                }
            }
        }
        finally
        {
            if (Directory.Exists(replacementRoot))
            {
                try
                {
                    EnsureNoReparsePoints(replacementRoot, includeDescendants: true);
                    Directory.Delete(replacementRoot, recursive: true);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to clean incomplete SmartBP module replacement directory: {ReplacementRoot}", replacementRoot);
                }
            }
        }
    }

    /// <summary>
    /// 当文件系统项是已存在的文件或目录时删除它。
    /// </summary>
    /// <param name="path">要删除的文件或目录路径。</param>
    private static void DeleteFileSystemEntry(string path)
    {
        EnsureNoReparsePoints(path, includeDescendants: true);
        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
            return;
        }

        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    /// <summary>
    /// 在完整路径标准化后，判断一个路径是否等于或嵌套在另一个路径下。
    /// </summary>
    /// <param name="child">候选子路径。</param>
    /// <param name="parent">候选父路径。</param>
    /// <returns>当 <paramref name="child"/> 等于或位于 <paramref name="parent"/> 之下时返回 <see langword="true"/>。</returns>
    private static bool IsSameOrChildPath(string child, string parent)
    {
        var normalizedChild = Path.GetFullPath(child)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var normalizedParent = Path.GetFullPath(parent)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return normalizedChild.StartsWith(normalizedParent, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 通过在最近的已存在目录中创建临时探测文件检查写入权限。
    /// </summary>
    /// <param name="path">请求的模块路径或父路径。</param>
    /// <returns>当可以创建临时文件时返回 <see langword="true"/>。</returns>
    private static bool HasWriteAccess(string path)
    {
        try
        {
            var probeDirectory = Directory.Exists(path)
                ? path
                : GetNearestExistingDirectory(path);
            if (string.IsNullOrWhiteSpace(probeDirectory))
                return false;

            var probePath = Path.Combine(probeDirectory, $".smartbp-write-test-{Guid.NewGuid():N}.tmp");
            using (File.Create(probePath, 1, FileOptions.DeleteOnClose))
            {
            }

            if (File.Exists(probePath))
                File.Delete(probePath);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 从给定路径向上查找，直到找到已存在的目录。
    /// </summary>
    /// <param name="path">可能尚不存在的路径。</param>
    /// <returns>最近的已存在目录；找不到时返回 <see langword="null"/>。</returns>
    private static string? GetNearestExistingDirectory(string path)
    {
        var current = Path.GetDirectoryName(Path.GetFullPath(path)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        while (!string.IsNullOrWhiteSpace(current))
        {
            if (Directory.Exists(current))
                return current;

            current = Path.GetDirectoryName(current);
        }

        return null;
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
    /// 按当前语言从 GitCode、GitHub 与镜像读取；公开来源失败时回退到 Workers manifest。
    /// 只检查当前应用版本对应的 tag，不会获取最新 release。
    /// </summary>
    /// <returns>要求的模块 manifest；无法获取发布元数据时返回 <see langword="null"/>。</returns>
    private Task<SmartBpModuleManifest?> TryFetchCurrentTagManifestAsync()
    {
        var tag = AppConstants.AppVersion;
        if (string.IsNullOrWhiteSpace(tag))
        {
            _logger.LogWarning("Skipped SmartBP module manifest fetch because current app version is empty.");
            return Task.FromResult<SmartBpModuleManifest?>(null);
        }

        lock (_manifestFetchSync)
        {
            if (string.Equals(_manifestFetchTag, tag, StringComparison.Ordinal)
                && _cachedRequiredManifest is not null
                && _cachedRequiredManifestUntil > DateTimeOffset.UtcNow)
                return Task.FromResult<SmartBpModuleManifest?>(_cachedRequiredManifest);
            if (string.Equals(_manifestFetchTag, tag, StringComparison.Ordinal) && _manifestFetchTask is not null)
                return _manifestFetchTask;
            _manifestFetchTag = tag;
            _manifestFetchTask = FetchCurrentTagManifestCoreAsync(tag);
            return _manifestFetchTask;
        }
    }

    private async Task<SmartBpModuleManifest?> FetchCurrentTagManifestCoreAsync(string tag)
    {
        try
        {

        var sources = ReleaseAssetUrlBuilder.BuildReleaseAssetCandidates(
            tag,
            ModuleManifestAssetName,
            _settingsHostService.Settings.ReleaseAssetGhProxyMirror ?? _settingsHostService.Settings.GhProxyMirror,
            _settingsHostService.Settings.CultureInfo.Name,
            _settingsHostService.Settings.PreferredDownloadSource);
        foreach (var source in sources)
        {
            var manifest = await TryDownloadModuleManifestAsync(source.Url, source.Label);
            if (manifest is not null)
            {
                lock (_manifestFetchSync)
                {
                    _cachedRequiredManifest = manifest;
                    _cachedRequiredManifestUntil = DateTimeOffset.UtcNow.AddMinutes(2);
                    _manifestFetchTask = null;
                }
                return manifest;
            }
        }

        var fallbackUrl = $"{ModuleManifestFallbackBaseUrl}?tag={Uri.EscapeDataString(tag)}";
        var manifestFromWorker = await TryDownloadModuleManifestAsync(fallbackUrl, "Workers manifest");
        lock (_manifestFetchSync)
        {
            if (manifestFromWorker is not null)
            {
                _cachedRequiredManifest = manifestFromWorker;
                _cachedRequiredManifestUntil = DateTimeOffset.UtcNow.AddMinutes(2);
            }
            _manifestFetchTask = null;
        }
        return manifestFromWorker;
        }
        catch
        {
            lock (_manifestFetchSync)
                _manifestFetchTask = null;
            throw;
        }
    }

    /// <summary>
    /// 从指定 URL 下载并反序列化 SmartBP 模块 manifest。
    /// </summary>
    /// <param name="url">manifest JSON 下载地址。</param>
    /// <param name="sourceLabel">用于日志的来源标签。</param>
    /// <returns>成功下载并反序列化时返回 manifest；失败时返回 <see langword="null"/>。</returns>
    private async Task<SmartBpModuleManifest?> TryDownloadModuleManifestAsync(string url, string sourceLabel)
    {
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                using var httpClient = new HttpClient
                {
                    Timeout = TimeSpan.FromSeconds(10),
                    MaxResponseContentBufferSize = SmartBpModuleConstants.MaxManifestBytes
                };
                httpClient.DefaultRequestHeaders.UserAgent.ParseAdd(AppConstants.AppName);
                _logger.LogInformation("Downloading SmartBP module manifest from {Source}. Url={Url}, Attempt={Attempt}", sourceLabel, url, attempt);
                using var response = await httpClient.GetAsync(url, HttpCompletionOption.ResponseContentRead).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                var bytes = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                if (bytes.Length == 0 || bytes.Length > SmartBpModuleConstants.MaxManifestBytes)
                    return null;
                var manifest = JsonSerializer.Deserialize<SmartBpModuleManifest>(bytes, JsonOptions);
                if (manifest is null || manifest.ComponentId != SmartBpModuleConstants.ComponentId
                    || !Version.TryParse(manifest.ModuleVersion, out _)
                    || manifest.Asset.Name != "SmartBpModule.7z"
                    || manifest.Asset.Size <= 0
                    || manifest.Asset.Sha256.Length != 64
                    || !manifest.Asset.Sha256.All(Uri.IsHexDigit))
                    return null;
                return manifest;
            }
            catch (HttpRequestException ex) when (ex.StatusCode is System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.NotFound)
            {
                _logger.LogWarning("SmartBP module manifest source is unavailable. Source={Source}, Url={Url}, Status={Status}", sourceLabel, url, (int?)ex.StatusCode);
                return null;
            }
            catch (Exception ex) when (attempt < 3)
            {
                _logger.LogWarning(ex, "SmartBP module manifest request failed; retrying. Source={Source}, Url={Url}, Attempt={Attempt}", sourceLabel, url, attempt);
                await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to fetch SmartBP module manifest from {Source}. Url={Url}", sourceLabel, url);
                return null;
            }
        }

        return null;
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
