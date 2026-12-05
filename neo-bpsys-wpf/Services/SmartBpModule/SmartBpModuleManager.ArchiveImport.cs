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
/// SmartBP 模块管理器的ArchiveImport逻辑。
/// </summary>
public sealed partial class SmartBpModuleManager
{
    /// <summary>
    /// 通过暂存目录导入模块压缩包。
    /// </summary>
    /// <param name="archivePath">压缩包路径。</param>
    /// <param name="targetRoot">最终目标根目录。</param>
    /// <returns>成功导入并加载，或已暂存并等待重启时返回 <see langword="true"/>。</returns>
    public async Task<bool> ImportArchiveAsync(string archivePath, string targetRoot)
    {
        return await ImportArchiveAsync(archivePath, targetRoot, "PreviewArchiveImport", progress: null);
    }

    /// <summary>
    /// 通过暂存目录导入模块压缩包，并在解压过程中报告进度。
    /// </summary>
    /// <param name="archivePath">压缩包路径。</param>
    /// <param name="targetRoot">最终目标根目录。</param>
    /// <param name="progress">解压阶段进度报告器。</param>
    /// <returns>成功导入并加载，或已暂存并等待重启时返回 <see langword="true"/>。</returns>
    public async Task<bool> ImportArchiveAsync(
        string archivePath,
        string targetRoot,
        IProgress<ArchiveProgress>? progress)
    {
        return await ImportArchiveAsync(archivePath, targetRoot, "PreviewArchiveImport", progress);
    }

    /// <summary>
    /// 通过暂存目录导入模块压缩包。
    /// </summary>
    /// <param name="archivePath">压缩包路径。</param>
    /// <param name="targetRoot">最终目标根目录。</param>
    /// <param name="installKind">写入模块状态的安装来源标签。</param>
    /// <param name="progress">可选的解压阶段进度报告器。</param>
    /// <returns>成功导入并加载，或已暂存并等待重启时返回 <see langword="true"/>。</returns>
    public async Task<bool> ImportArchiveAsync(
        string archivePath,
        string targetRoot,
        string installKind,
        IProgress<ArchiveProgress>? progress = null)
    {
        return await ImportArchiveCoreAsync(archivePath, targetRoot, installKind, progress, expectedRemoteManifest: null);
    }

    private async Task<bool> ImportArchiveCoreAsync(
        string archivePath,
        string targetRoot,
        string installKind,
        IProgress<ArchiveProgress>? progress,
        SmartBpModuleManifest? expectedRemoteManifest)
    {
        IsRestartRequiredForPendingModuleImport = false;
        if (string.IsNullOrWhiteSpace(targetRoot))
        {
            LastFailureMessage = "Target module path is empty.";
            return false;
        }

        if (!TryValidateModuleOperationTarget(targetRoot, "archive import", out _))
            return false;

        var normalizedTargetRoot = NormalizePath(targetRoot);
        _logger.LogInformation(
            "Importing SmartBP module archive. ArchivePath={ArchivePath}, TargetRoot={TargetRoot}, InstallKind={InstallKind}",
            archivePath,
            normalizedTargetRoot,
            installKind);
        if (IsUnsafeInstallPath(normalizedTargetRoot))
        {
            _logger.LogWarning("SmartBP module import target is unsafe or not writable: {TargetRoot}", normalizedTargetRoot);
            return false;
        }

        var stagingParent = Path.Combine(AppConstants.AppTempPath, "SmartBpModule");
        var staging = Path.Combine(stagingParent, Guid.NewGuid().ToString("N"));
        if (HasReparsePointInPath(stagingParent))
        {
            LastFailureMessage = "The SmartBP archive staging path contains a reparse point.";
            _logger.LogError("Rejected SmartBP archive staging path alias. StagingParent={StagingParent}", stagingParent);
            return false;
        }
        if (IsSameOrChildPath(staging, normalizedTargetRoot) || IsSameOrChildPath(normalizedTargetRoot, staging))
        {
            LastFailureMessage = "Temporary module staging directory overlaps the selected module target.";
            _logger.LogError("Rejected overlapping SmartBP staging and target paths. Staging={Staging}, TargetRoot={TargetRoot}", staging, normalizedTargetRoot);
            return false;
        }
        Directory.CreateDirectory(staging);
        try
        {
            await _archiveService.ExtractToDirectoryAsync(archivePath, staging, progress);
            var candidateRoot = File.Exists(Path.Combine(staging, "component.json"))
                ? staging
                : Directory.EnumerateDirectories(staging).FirstOrDefault() ?? staging;
            var (valid, manifest, validationError) = await Task.Run(() =>
            {
                var valid = ValidateModuleDirectoryCore(candidateRoot, false, out var manifest, out var error, verifyHashes: true);
                return (valid, manifest, error);
            });
            if (!valid)
            {
                LastFailureMessage = validationError;
                _logger.LogWarning("Imported SmartBP module archive failed validation: {ValidationError}", validationError);
                return false;
            }

            if (expectedRemoteManifest != null && !RemoteManifestMatchesComponent(expectedRemoteManifest, manifest!))
            {
                LastFailureMessage = "Downloaded SmartBP module metadata does not match its release manifest.";
                _logger.LogWarning(
                    "Downloaded SmartBP module metadata differs from the remote manifest. TargetRoot={TargetRoot}, RemoteModuleVersion={RemoteModuleVersion}, ComponentModuleVersion={ComponentModuleVersion}, RemoteAbi={RemoteAbi}, ComponentAbi={ComponentAbi}, RemoteRid={RemoteRid}, ComponentRid={ComponentRid}, RemoteEntryAssembly={RemoteEntryAssembly}, ComponentEntryAssembly={ComponentEntryAssembly}",
                    normalizedTargetRoot,
                    expectedRemoteManifest.ModuleVersion,
                    manifest!.ModuleVersion,
                    expectedRemoteManifest.RuntimeAbiVersion,
                    manifest.RuntimeAbiVersion,
                    expectedRemoteManifest.Rid,
                    manifest.Rid,
                    expectedRemoteManifest.EntryAssembly,
                    manifest.EntryAssembly);
                return false;
            }

            if (IsModulePhysicallyLoaded)
            {
                await Task.Run(() => PrepareArchiveImportForRestart(candidateRoot, normalizedTargetRoot, installKind, manifest));
                ModuleStateChanged?.Invoke(this, EventArgs.Empty);
                return true;
            }

            try
            {
                await Task.Run(() => ReplaceModuleRootPreservingManagedAssets(candidateRoot, normalizedTargetRoot));
                return await LoadModuleFromDirectoryAsync(normalizedTargetRoot, installKind);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogInformation(
                    ex,
                    "SmartBP module target could not be replaced immediately. Staging import for next restart. TargetRoot={TargetRoot}",
                    normalizedTargetRoot);
                await Task.Run(() => PrepareArchiveImportForRestart(candidateRoot, normalizedTargetRoot, installKind, manifest));
                ModuleStateChanged?.Invoke(this, EventArgs.Empty);
                return true;
            }
        }
        finally
        {
            if (Directory.Exists(staging))
            {
                try { await Task.Run(() => DeletePrivateStagingDirectory(staging, stagingParent)); }
                catch (Exception ex) { _logger.LogWarning(ex, "Failed to clean SmartBP archive extraction directory: {Staging}", staging); }
            }
        }
    }

    private static bool RemoteManifestMatchesComponent(SmartBpModuleManifest remote, SmartBpModuleManifest component) =>
        string.Equals(remote.ComponentId, component.ComponentId, StringComparison.Ordinal) &&
        string.Equals(remote.ModuleVersion, component.ModuleVersion, StringComparison.Ordinal) &&
        remote.RuntimeAbiVersion == component.RuntimeAbiVersion &&
        string.Equals(remote.Rid, component.Rid, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(remote.EntryAssembly, component.EntryAssembly, StringComparison.Ordinal) &&
        string.Equals(remote.EntryType, component.EntryType, StringComparison.Ordinal);

}
