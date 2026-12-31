using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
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
        _currentModuleDownloadSource = string.Empty;
        Interlocked.Exchange(ref _moduleDownloadCancelRequested, 0);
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
        if (string.IsNullOrWhiteSpace(manifest.Asset.Sha256))
        {
            // Dev 分支允许多源重试，但哈希是安装器唯一的完整性锚点：清单未提供时失败关闭。
            _logger.LogWarning("SmartBP module manifest is missing the SHA-256 hash; refusing to install.");
            LastFailureMessage = "SmartBP module manifest is missing the SHA-256 hash.";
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
            if (Volatile.Read(ref _moduleDownloadCancelRequested) != 0)
                return false;
            cancellationToken.ThrowIfCancellationRequested();
            var source = sources[sourceIndex];
            _currentModuleDownloadSource = source.Label;
            DownloadStateChanged?.Invoke(this, EventArgs.Empty);
            var sourceRoot = downloadRoot;
            Directory.CreateDirectory(sourceRoot);
            var archiveName = Path.GetFileName(manifest.Asset.Name);
            var archivePath = Path.Combine(sourceRoot, $"{archiveName}.{manifest.Asset.Size}.{manifest.Asset.Sha256.ToLowerInvariant()}");
            try
            {
                var canReuseArchive = File.Exists(archivePath) &&
                                      !string.IsNullOrWhiteSpace(manifest.Asset.Sha256) &&
                                      (manifest.Asset.Size <= 0 || new FileInfo(archivePath).Length == manifest.Asset.Size) &&
                                      string.Equals(await Task.Run(() => ComputeSha256(archivePath), cancellationToken),
                                          manifest.Asset.Sha256, StringComparison.OrdinalIgnoreCase);
                progress?.Report(5);
                _logger.LogInformation("Downloading SmartBP module package. Source={Source}, Url={Url}", source.Label, source.Url);
                if (!canReuseArchive)
                {
                    Exception? lastDownloadError = null;
                    for (var attempt = 1; attempt <= 3; attempt++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        progress?.Report(5);
                        DownloadStateChanged?.Invoke(this, EventArgs.Empty);
                        var operation = _fileDownloadService.CreateDownload(new FileDownloadRequest(
                            new Uri(source.Url, UriKind.Absolute), archivePath)
                        {
                            UserAgent = AppConstants.AppName,
                            RequestTimeout = TimeSpan.FromMinutes(15),
                            MaxRetries = 0,
                            ParallelDownload = attempt == 1
                        });
                        try
                        {
                            await StartModuleDownloadAsync(operation, progress, cancellationToken);
                            lastDownloadError = null;
                            break;
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                        catch (OperationCanceledException) when (Volatile.Read(ref _moduleDownloadCancelRequested) != 0)
                        {
                            LastFailureMessage = "SmartBP module download was canceled.";
                            return false;
                        }
                        catch (OperationCanceledException ex)
                        {
                            lastDownloadError = new TimeoutException("The SmartBP download attempt timed out.", ex);
                            if (attempt == 3)
                                throw lastDownloadError;
                            _logger.LogWarning(ex, "SmartBP archive attempt timed out; retrying on the same source. Source={Source}, Attempt={Attempt}", source.Label, attempt);
                        }
                        catch (Exception ex)
                        {
                            lastDownloadError = ex;
                            var httpError = ex as HttpRequestException ?? ex.GetBaseException() as HttpRequestException;
                            if (httpError?.StatusCode is System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.NotFound
                                || ex is UnauthorizedAccessException
                                || IsDiskFull(ex)
                                || attempt == 3
                                || ex is not (HttpRequestException or TimeoutException or IOException))
                                throw;
                            _logger.LogWarning(ex, "SmartBP archive attempt failed; retrying on the same source. Source={Source}, Attempt={Attempt}", source.Label, attempt);
                        }
                    }
                    if (lastDownloadError is not null)
                        throw lastDownloadError;
                }

                progress?.Report(70);
                if (manifest.Asset.Size > 0 && new FileInfo(archivePath).Length != manifest.Asset.Size)
                {
                    LastFailureMessage = "Downloaded SmartBP module size does not match the manifest.";
                    TryDeleteDownloadedArchive(archivePath);
                    continue;
                }
                var actual = await Task.Run(() => ComputeSha256(archivePath), cancellationToken);
                if (!string.Equals(actual, manifest.Asset.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    _logger.LogWarning("SmartBP module hash mismatch. Source={Source}, Expected={Expected}, Actual={Actual}", source.Label, manifest.Asset.Sha256, actual);
                    LastFailureMessage = "Downloaded SmartBP module SHA-256 verification failed.";
                    TryDeleteDownloadedArchive(archivePath);
                    continue;
                }

                if (Volatile.Read(ref _moduleDownloadCancelRequested) != 0)
                    return false;
                cancellationToken.ThrowIfCancellationRequested();
                progress?.Report(80);
                bool installed;
                try
                {
                    installed = await ImportArchiveAsync(archivePath, targetRoot, "LiteDownload", extractionProgress);
                }
                catch (Exception ex)
                {
                    LastFailureMessage = FormatExceptionForUser(ex);
                    _logger.LogWarning(ex, "SmartBP archive installation failed after download verification.");
                    return false;
                }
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
                return false;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (ex is UnauthorizedAccessException || IsDiskFull(ex))
                {
                    LastFailureMessage = FormatExceptionForUser(ex);
                    return false;
                }
                LastFailureMessage = FormatExceptionForUser(ex);
                _logger.LogWarning(ex, "SmartBP module source failed. Source={Source}, Url={Url}", source.Label, source.Url);
            }
        }

        return false;
    }

    private void OnModuleDownloadStateChanged(object? sender, EventArgs e) =>
        DownloadStateChanged?.Invoke(this, EventArgs.Empty);

    /// <summary>删除未通过校验的模块压缩包；删除失败不影响后续数据源重试。</summary>
    private void TryDeleteDownloadedArchive(string archivePath)
    {
        try
        {
            if (File.Exists(archivePath)) File.Delete(archivePath);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to delete rejected SmartBP module archive: {ArchivePath}", archivePath);
        }
    }

    private static bool IsDiskFull(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
            if (current is IOException ioException && (ioException.HResult & 0xFFFF) is 0x70 or 0x27)
                return true;
        return false;
    }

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
