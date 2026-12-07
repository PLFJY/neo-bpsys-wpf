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
    public async Task<bool> DownloadAndInstallCurrentModuleAsync(
        string targetRoot,
        IProgress<double>? progress,
        IProgress<ArchiveProgress>? extractionProgress = null,
        CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Starting SmartBP module download and install. TargetRoot={TargetRoot}", targetRoot);
        LastFailureMessage = string.Empty;
        if (IsPreviewBuild())
        {
            _logger.LogInformation("SmartBP module online install is disabled in Preview builds.");
            return false;
        }

        try
        {
            EnsureInstallTargetIsSafe(Path.GetFullPath(targetRoot));
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or JsonException)
        {
            LastFailureMessage = FormatExceptionForUser(ex);
            _logger.LogWarning(ex, "Rejected SmartBP module installation target: {TargetRoot}", targetRoot);
            return false;
        }

        var manifest = await TryFetchRequiredModuleManifestAsync();
        if (manifest == null || string.IsNullOrWhiteSpace(manifest.Asset.Url))
        {
            _logger.LogWarning("SmartBP module manifest is unavailable or missing asset URL.");
            return false;
        }

        var downloadRoot = Path.Combine(
            AppConstants.AppTempPath,
            "SmartBpModule",
            "Downloads",
            AppConstants.AppVersion);
        Directory.CreateDirectory(downloadRoot);
        var sources = ReleaseAssetUrlBuilder.BuildReleaseAssetCandidates(
            AppConstants.AppVersion,
            manifest.Asset.Name,
            _settingsHostService.Settings.ReleaseAssetGhProxyMirror ?? _settingsHostService.Settings.GhProxyMirror,
            _settingsHostService.Settings.CultureInfo.Name,
            _settingsHostService.Settings.PreferredDownloadSource);
        for (var sourceIndex = 0; sourceIndex < sources.Count; sourceIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var source = sources[sourceIndex];
            var sourceId = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(source.Url)));
            var sourceRoot = Path.Combine(downloadRoot, sourceId);
            Directory.CreateDirectory(sourceRoot);
            var archivePath = Path.Combine(sourceRoot, Path.GetFileName(manifest.Asset.Name));
            try
            {
                var canReuseArchive = File.Exists(archivePath) &&
                                      !string.IsNullOrWhiteSpace(manifest.Asset.Sha256) &&
                                      string.Equals(await Task.Run(() => ComputeSha256(archivePath), cancellationToken),
                                          manifest.Asset.Sha256, StringComparison.OrdinalIgnoreCase);
                progress?.Report(5);
                _logger.LogInformation("Downloading SmartBP module package. Source={Source}, Url={Url}", source.Label, source.Url);
                if (!canReuseArchive)
                {
                    var request = new FileDownloadRequest(new Uri(source.Url, UriKind.Absolute), archivePath)
                    {
                        UserAgent = AppConstants.AppName,
                        RequestTimeout = TimeSpan.FromMinutes(15),
                        MaxRetries = 3
                    };
                    var operation = _fileDownloadService.CreateDownload(request);
                    try
                    {
                        await StartModuleDownloadAsync(operation, progress, cancellationToken);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger.LogWarning(ex, "Parallel SmartBP module download failed; retrying with a single connection. Source={Source}", source.Label);
                        operation = _fileDownloadService.CreateDownload(new FileDownloadRequest(
                            new Uri(source.Url, UriKind.Absolute), archivePath)
                        {
                            UserAgent = AppConstants.AppName,
                            RequestTimeout = TimeSpan.FromMinutes(15),
                            MaxRetries = 3,
                            ParallelDownload = false
                        });
                        await StartModuleDownloadAsync(operation, progress, cancellationToken);
                    }
                }

                progress?.Report(70);
                var actual = await Task.Run(() => ComputeSha256(archivePath), cancellationToken);
                if (!string.Equals(actual, manifest.Asset.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    _logger.LogWarning("SmartBP module hash mismatch. Source={Source}, Expected={Expected}, Actual={Actual}", source.Label, manifest.Asset.Sha256, actual);
                    LastFailureMessage = "Downloaded SmartBP module SHA-256 verification failed.";
                    File.Delete(archivePath);
                    continue;
                }

                cancellationToken.ThrowIfCancellationRequested();
                progress?.Report(80);
                var installed = await ImportArchiveAsync(archivePath, targetRoot, "LiteDownload", extractionProgress);
                _logger.LogInformation("SmartBP module download install completed. Source={Source}, Installed={Installed}", source.Label, installed);
                if (installed)
                {
                    try { File.Delete(archivePath); }
                    catch (Exception ex) { _logger.LogWarning(ex, "Failed to clean installed SmartBP module archive: {ArchivePath}", archivePath); }
                    progress?.Report(100);
                    return true;
                }
                if (!string.IsNullOrWhiteSpace(LastFailureMessage))
                    _logger.LogWarning("SmartBP package from source {Source} failed validation or installation: {Reason}", source.Label, LastFailureMessage);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                LastFailureMessage = FormatExceptionForUser(ex);
                _logger.LogWarning(ex, "SmartBP module source failed. Source={Source}, Url={Url}", source.Label, source.Url);
            }
        }

        return false;
    }

    private void OnModuleDownloadStateChanged(object? sender, EventArgs e) =>
        DownloadStateChanged?.Invoke(this, EventArgs.Empty);

    private async Task StartModuleDownloadAsync(
        IFileDownloadOperation operation,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        _currentModuleDownload = operation;
        operation.StateChanged += OnModuleDownloadStateChanged;
        EventHandler progressHandler = (_, _) =>
        {
            if (operation.Progress.Percentage is { } percentage)
                progress?.Report(5 + percentage * 0.65);
        };
        operation.StateChanged += progressHandler;
        try
        {
            await operation.StartAsync(cancellationToken);
        }
        finally
        {
            operation.StateChanged -= OnModuleDownloadStateChanged;
            operation.StateChanged -= progressHandler;
            if (ReferenceEquals(_currentModuleDownload, operation))
                _currentModuleDownload = null;
            DownloadStateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

}
