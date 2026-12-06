using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Net.Http;
using System.Text.Json;
using System.Text;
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
    public Task<bool> ImportArchiveAsync(string archivePath, string targetRoot) =>
        RunArchiveImportOperationAsync(archivePath, targetRoot, "PreviewArchiveImport", progress: null);

    /// <summary>通过已签名的离线发布清单，将 Full Installer 携带的模块交给事务安装器；安装后不激活模块。</summary>
    /// <param name="archivePath">SmartBP 模块 7z 归档路径。</param>
    /// <param name="manifestPath">由发布者签名的 SmartBP 模块清单路径。</param>
    /// <param name="signaturePath">模块清单的 Base64 ECDSA 签名路径。</param>
    /// <param name="targetRoot">用户选择的最终模块目录。</param>
    /// <returns>事务安装完成或已准备等待重启时返回 <see langword="true"/>。</returns>
    /// <exception cref="InvalidDataException">签名、模块清单或归档摘要无效时抛出。</exception>
    public async Task<bool> InstallVerifiedOfflineArchiveAsync(
        string archivePath,
        string manifestPath,
        string signaturePath,
        string targetRoot)
    {
        if (!File.Exists(manifestPath) || new FileInfo(manifestPath).Length > SmartBpModuleConstants.MaxManifestBytes)
            throw new InvalidDataException("The offline SmartBP manifest is missing or exceeds its size limit.");
        if (!File.Exists(signaturePath) || new FileInfo(signaturePath).Length > 4096)
            throw new InvalidDataException("The offline SmartBP manifest signature is missing or exceeds its size limit.");
        var manifestBytes = await File.ReadAllBytesAsync(manifestPath);
        var signatureText = await File.ReadAllTextAsync(signaturePath, Encoding.UTF8);
        ReleaseAssetSignatureService.VerifySignature(manifestBytes, signatureText);
        var manifest = _releaseAssetCoordinator?.ValidateManifest(manifestBytes, AppConstants.AppVersion)
            ?? throw new InvalidDataException("The signed SmartBP release manifest does not match this application version.");
        if (!string.Equals(manifest.Asset.Name, "SmartBpModule.7z", StringComparison.Ordinal)
            || manifest.Asset.Size <= 0
            || !ReleaseAssetSignatureService.IsSha256(manifest.Asset.Sha256))
            throw new InvalidDataException("The signed SmartBP manifest contains an invalid archive record.");

        var archive = new FileInfo(archivePath);
        if (!archive.Exists || archive.Length != manifest.Asset.Size
            || !string.Equals(SmartBpModuleManager.ComputeSha256(archivePath), manifest.Asset.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The offline SmartBP archive does not match its signed size and SHA-256.");

        SmartBpVerifiedArchive? stagedArchive = null;
        try
        {
            if (_releaseAssetCoordinator is not null)
            {
                stagedArchive = await _releaseAssetCoordinator.StageVerifiedOfflineArchiveAsync(
                    archivePath, manifest, AppConstants.AppVersion, targetRoot);
                archivePath = stagedArchive.ArchivePath;
            }

            return await RunLifecycleOperationAsync(
                "full installer archive import",
                token => ImportArchiveCoreAsync(
                    archivePath,
                    targetRoot,
                    "FullInstaller",
                    progress: null,
                    expectedRemoteManifest: manifest,
                    cancellationToken: token,
                    stagingParentOverride: stagedArchive?.WorkingRoot,
                    archiveAlreadyCached: stagedArchive is not null,
                    activateAfterInstall: false));
        }
        finally
        {
            stagedArchive?.Dispose();
        }
    }

    /// <summary>
    /// 通过暂存目录导入模块压缩包，并在解压过程中报告进度。
    /// </summary>
    /// <param name="archivePath">压缩包路径。</param>
    /// <param name="targetRoot">最终目标根目录。</param>
    /// <param name="progress">解压阶段进度报告器。</param>
    /// <returns>成功导入并加载，或已暂存并等待重启时返回 <see langword="true"/>。</returns>
    public Task<bool> ImportArchiveAsync(
        string archivePath,
        string targetRoot,
        IProgress<ArchiveProgress>? progress) =>
        RunArchiveImportOperationAsync(archivePath, targetRoot, "PreviewArchiveImport", progress);

    /// <summary>
    /// 通过暂存目录导入模块压缩包。
    /// </summary>
    /// <param name="archivePath">压缩包路径。</param>
    /// <param name="targetRoot">最终目标根目录。</param>
    /// <param name="installKind">写入模块状态的安装来源标签。</param>
    /// <param name="progress">可选的解压阶段进度报告器。</param>
    /// <param name="cancellationToken">仅用于提交前取消下载与解压的令牌。</param>
    /// <returns>成功导入并加载，或已暂存并等待重启时返回 <see langword="true"/>。</returns>
    public async Task<bool> ImportArchiveAsync(
        string archivePath,
        string targetRoot,
        string installKind,
        IProgress<ArchiveProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        return await RunArchiveImportOperationAsync(archivePath, targetRoot, installKind, progress, cancellationToken);
    }

    private Task<bool> RunArchiveImportOperationAsync(
        string archivePath,
        string targetRoot,
        string installKind,
        IProgress<ArchiveProgress>? progress,
        CancellationToken cancellationToken = default) =>
        RunLifecycleOperationAsync(
            "archive import",
            token => ImportArchiveCoreAsync(archivePath, targetRoot, installKind, progress, expectedRemoteManifest: null, token),
            cancellationToken);

    private async Task<bool> ImportArchiveCoreAsync(
        string archivePath,
        string targetRoot,
        string installKind,
        IProgress<ArchiveProgress>? progress,
        SmartBpModuleManifest? expectedRemoteManifest,
        CancellationToken cancellationToken = default,
        string? stagingParentOverride = null,
        bool archiveAlreadyCached = false,
        bool activateAfterInstall = true)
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

        var stagingParent = stagingParentOverride is null
            ? Path.Combine(AppConstants.AppTempPath, "SmartBpModule")
            : Path.Combine(stagingParentOverride, "extraction");
        var staging = Path.Combine(stagingParent, Guid.NewGuid().ToString("N"));
        if (_releaseAssetCoordinator is not null && expectedRemoteManifest is not null)
            _releaseAssetCoordinator.EnsureExtractionSpace(normalizedTargetRoot, expectedRemoteManifest.Asset.Size, archiveAlreadyCached);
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
            await _archiveService.ExtractToDirectoryAsync(archivePath, staging, progress, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var candidateRoot = FindArchiveModuleRoot(staging);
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

            if (string.Equals(installKind, "LiteDownload", StringComparison.Ordinal))
                SetModuleDownloadPhase("SmartBpModuleDownloadPhasePrepare");

            if (IsModulePhysicallyLoaded)
            {
                await Task.Run(() => PrepareArchiveImportForRestart(candidateRoot, normalizedTargetRoot, installKind, manifest, cancellationToken));
                ModuleStateChanged?.Invoke(this, EventArgs.Empty);
                return true;
            }

            var restartPrepared = await Task.Run(() => ReplaceModuleRootPreservingManagedAssets(candidateRoot, normalizedTargetRoot, cancellationToken: cancellationToken));
            if (restartPrepared)
            {
                ModuleStateChanged?.Invoke(this, EventArgs.Empty);
                return true;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                var transaction = ReadModuleTransactionState(out _);
                if (transaction?.Phase == SmartBpModuleTransactionPhase.CandidateCommitted &&
                    string.Equals(NormalizePath(transaction.TargetRoot), normalizedTargetRoot, StringComparison.OrdinalIgnoreCase))
                {
                    PersistPendingModuleRoot(normalizedTargetRoot, transaction);
                    IsRestartRequiredForPendingModuleImport = true;
                    SetModuleDownloadPhase("SmartBpModuleDownloadPhasePendingRestart");
                    _logger.LogInformation("SmartBP installation committed after cancellation and was left pending activation. OperationId={OperationId}, TargetRoot={TargetRoot}", transaction.OperationId, normalizedTargetRoot);
                    return true;
                }
                cancellationToken.ThrowIfCancellationRequested();
            }
            return !activateAfterInstall || await LoadModuleUnderLifecycleGateAsync(normalizedTargetRoot, installKind);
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

    private static string FindArchiveModuleRoot(string extractionRoot)
    {
        var moduleManifests = Directory.EnumerateFiles(extractionRoot, "component.json", SearchOption.AllDirectories)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (moduleManifests.Length != 1)
            throw new InvalidDataException(moduleManifests.Length == 0
                ? "The archive does not contain a SmartBP component manifest."
                : "The archive contains multiple component manifests and its module root is ambiguous.");

        var manifestDirectory = Path.GetDirectoryName(moduleManifests[0])!;
        var relativeDirectory = Path.GetRelativePath(extractionRoot, manifestDirectory);
        if (relativeDirectory == ".")
            return extractionRoot;
        if (!relativeDirectory.Contains(Path.DirectorySeparatorChar) &&
            !relativeDirectory.Contains(Path.AltDirectorySeparatorChar) &&
            !string.Equals(relativeDirectory, "..", StringComparison.Ordinal))
            return manifestDirectory;
        throw new InvalidDataException("The archive module manifest must be at its root or inside exactly one wrapper directory.");
    }

    private static bool RemoteManifestMatchesComponent(SmartBpModuleManifest remote, SmartBpModuleManifest component) =>
        string.Equals(remote.ComponentId, component.ComponentId, StringComparison.Ordinal) &&
        string.Equals(remote.ModuleVersion, component.ModuleVersion, StringComparison.Ordinal) &&
        remote.RuntimeAbiVersion == component.RuntimeAbiVersion &&
        string.Equals(remote.Rid, component.Rid, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(remote.EntryAssembly, component.EntryAssembly, StringComparison.Ordinal) &&
        string.Equals(remote.EntryType, component.EntryType, StringComparison.Ordinal);

}
