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
/// SmartBP 模块管理器的Installation逻辑。
/// </summary>
public sealed partial class SmartBpModuleManager
{
    /// <summary>
    /// 下载当前应用标签对应的 SmartBP 模块包，并通过暂存目录完成安装。
    /// </summary>
    /// <param name="targetRoot">最终目标根目录。</param>
    /// <param name="progress">可选的进度报告器，范围 0 到 100。</param>
    /// <param name="extractionProgress">可选的解压阶段进度报告器，用于细化下载流程中解压包时的进度反馈。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>成功下载并安装，或已暂存并等待重启时返回 <see langword="true"/>。</returns>
    public Task<bool> DownloadAndInstallCurrentModuleAsync(
        string targetRoot,
        IProgress<double>? progress,
        IProgress<ArchiveProgress>? extractionProgress = null,
        CancellationToken cancellationToken = default) =>
        RunLifecycleOperationAsync(
            "download and install",
            token => DownloadAndInstallCurrentModuleCoreAsync(targetRoot, progress, extractionProgress, token),
            cancellationToken,
            cancellableByUser: true);

    private async Task<bool> DownloadAndInstallCurrentModuleCoreAsync(
        string targetRoot,
        IProgress<double>? progress,
        IProgress<ArchiveProgress>? extractionProgress,
        CancellationToken cancellationToken)
    {
        _logger.LogInformation("Starting SmartBP module download and install. TargetRoot={TargetRoot}", targetRoot);
        LastFailureMessage = string.Empty;
        if (IsPreviewBuild())
        {
            _logger.LogInformation("SmartBP module online install is disabled in Preview builds.");
            return false;
        }

        if (!TryValidateModuleOperationTarget(targetRoot, "online download/install", out _))
        {
            _logger.LogWarning("SmartBP module online installation target was rejected: {TargetRoot}", targetRoot);
            return false;
        }

        SetModuleDownloadPhase("SmartBpModuleDownloadPhaseManifest");
        SetModuleDownloadSource(string.Empty);
        var manifest = await TryFetchRequiredModuleManifestAsync(cancellationToken);
        if (manifest == null)
        {
            LastFailureMessage = "No compatible SmartBP release manifest is available from the configured sources.";
            _logger.LogWarning("SmartBP module manifest is unavailable or failed release contract validation. OperationId={OperationId}", _currentLifecycleOperationId);
            return false;
        }

        SmartBpVerifiedArchive? verifiedArchive = null;
        try
        {
            string archivePath;
            string workingRoot;
            progress?.Report(5);
            if (_releaseAssetCoordinator is not null)
            {
                SetModuleDownloadPhase("SmartBpModuleDownloadPhaseDownload");
                var transferProgress = new Progress<FileDownloadProgress>(snapshot =>
                {
                    if (snapshot.Percentage is { } percentage)
                        progress?.Report(5 + percentage * 0.65);
                    DownloadStateChanged?.Invoke(this, EventArgs.Empty);
                });
                var operationId = _currentLifecycleOperationId ?? Guid.NewGuid().ToString("N");
                verifiedArchive = await _releaseAssetCoordinator.DownloadArchiveAsync(
                    manifest,
                    AppConstants.AppVersion,
                    targetRoot,
                    operationId,
                    transferProgress,
                    download =>
                    {
                        if (_currentModuleDownload is not null)
                            _currentModuleDownload.StateChanged -= OnModuleDownloadStateChanged;
                        _currentModuleDownload = download;
                        if (download is not null)
                            download.StateChanged += OnModuleDownloadStateChanged;
                        DownloadStateChanged?.Invoke(this, EventArgs.Empty);
                    },
                    SetModuleDownloadSource,
                    SetModuleDownloadPhase,
                    cancellationToken);
                if (verifiedArchive is null)
                {
                    LastFailureMessage = "All configured SmartBP release sources failed verification or download.";
                    return false;
                }
                archivePath = verifiedArchive.ArchivePath;
                workingRoot = verifiedArchive.WorkingRoot;
            }
            else
            {
                // 兼容不注入发布协调器的本地宿主和测试构造；正式应用通过 DI 注入协调器。
                var url = GetMirroredDownloadUrl(manifest.Asset.Url.Replace("{tag}", AppConstants.AppVersion, StringComparison.OrdinalIgnoreCase));
                workingRoot = Path.Combine(AppConstants.AppTempPath, "SmartBpModule", "Downloads", AppConstants.AppVersion);
                archivePath = Path.Combine(workingRoot, Path.GetFileName(manifest.Asset.Name));
                Directory.CreateDirectory(workingRoot);
                var canReuseArchive = File.Exists(archivePath) && manifest.Asset.Size > 0 &&
                    new FileInfo(archivePath).Length == manifest.Asset.Size &&
                    string.Equals(await Task.Run(() => ComputeSha256(archivePath), cancellationToken), manifest.Asset.Sha256, StringComparison.OrdinalIgnoreCase);
                if (!canReuseArchive)
                {
                    var operation = _fileDownloadService.CreateDownload(new FileDownloadRequest(new Uri(url), archivePath) { UserAgent = AppConstants.AppName });
                    _currentModuleDownload = operation;
                    operation.StateChanged += OnModuleDownloadStateChanged;
                    try { await operation.StartAsync(cancellationToken); }
                    finally
                    {
                        operation.StateChanged -= OnModuleDownloadStateChanged;
                        if (ReferenceEquals(_currentModuleDownload, operation)) _currentModuleDownload = null;
                    }
                }
            }

            SetModuleDownloadPhase("SmartBpModuleDownloadPhaseVerify");
            var actualLength = verifiedArchive?.Size ?? new FileInfo(archivePath).Length;
            var actualHash = verifiedArchive?.Sha256 ?? await ComputeSha256Async(archivePath, cancellationToken);
            if (actualLength != manifest.Asset.Size || !string.Equals(actualHash, manifest.Asset.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                LastFailureMessage = "Downloaded SmartBP module size or SHA-256 verification failed.";
                _logger.LogWarning("SmartBP module archive did not match its manifest. OperationId={OperationId}, ExpectedSize={ExpectedSize}, ActualSize={ActualSize}, Sha256Matched={Sha256Matched}", _currentLifecycleOperationId, manifest.Asset.Size, actualLength, string.Equals(actualHash, manifest.Asset.Sha256, StringComparison.OrdinalIgnoreCase));
                return false;
            }

            cancellationToken.ThrowIfCancellationRequested();
            SetModuleDownloadPhase("SmartBpModuleDownloadPhaseExtract");
            progress?.Report(80);
            var installed = await ImportArchiveCoreAsync(
                archivePath,
                targetRoot,
                "LiteDownload",
                extractionProgress,
                manifest,
                cancellationToken,
                workingRoot,
                archiveAlreadyCached: verifiedArchive?.ReusedCache == true);
            _logger.LogInformation("SmartBP module download install completed. OperationId={OperationId}, Installed={Installed}", _currentLifecycleOperationId, installed);
            progress?.Report(installed ? 100 : 80);
            return installed;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            LastFailureMessage = FormatExceptionForUser(ex);
            _logger.LogWarning(ex, "Failed to download and install SmartBP module.");
            return false;
        }
        finally
        {
            verifiedArchive?.Dispose();
            if (!IsDownloading && !IsRestartRequiredForPendingModuleImport)
            {
                SetModuleDownloadPhase("SmartBpModuleDownloadPhaseIdle");
                SetModuleDownloadSource(string.Empty);
            }
        }
    }

    private void OnModuleDownloadStateChanged(object? sender, EventArgs e) =>
        DownloadStateChanged?.Invoke(this, EventArgs.Empty);

    private static async Task<string> ComputeSha256Async(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken);
        return Convert.ToHexString(hash);
    }

}
