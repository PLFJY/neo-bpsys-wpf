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

        if (IsUnsafeInstallPath(targetRoot))
        {
            _logger.LogWarning("SmartBP module target root is unsafe or not writable: {TargetRoot}", targetRoot);
            return false;
        }

        var manifest = await TryFetchRequiredModuleManifestAsync();
        if (manifest == null || string.IsNullOrWhiteSpace(manifest.Asset.Url))
        {
            _logger.LogWarning("SmartBP module manifest is unavailable or missing asset URL.");
            return false;
        }

        var url = GetMirroredDownloadUrl(manifest.Asset.Url.Replace("{tag}", AppConstants.AppVersion, StringComparison.OrdinalIgnoreCase));
        var downloadRoot = Path.Combine(
            AppConstants.AppTempPath,
            "SmartBpModule",
            "Downloads",
            AppConstants.AppVersion);
        var archivePath = Path.Combine(downloadRoot, Path.GetFileName(manifest.Asset.Name));
        Directory.CreateDirectory(downloadRoot);
        try
        {
            var canReuseArchive = File.Exists(archivePath) &&
                                  !string.IsNullOrWhiteSpace(manifest.Asset.Sha256) &&
                                  string.Equals(await Task.Run(() => ComputeSha256(archivePath), cancellationToken),
                                      manifest.Asset.Sha256, StringComparison.OrdinalIgnoreCase);
            progress?.Report(5);
            _logger.LogInformation(
                "Downloading SmartBP module package. Url={Url}, ArchivePath={ArchivePath}",
                url,
                archivePath);
            if (!canReuseArchive)
            {
                var operation = _fileDownloadService.CreateDownload(new FileDownloadRequest(
                    new Uri(url, UriKind.Absolute),
                    archivePath)
                {
                    UserAgent = AppConstants.AppName
                });
                _currentModuleDownload = operation;
                operation.StateChanged += OnModuleDownloadStateChanged;
                try
                {
                    operation.StateChanged += (_, _) =>
                    {
                        if (operation.Progress.Percentage is { } percentage)
                            progress?.Report(5 + percentage * 0.65);
                    };
                    await operation.StartAsync(cancellationToken);
                }
                finally
                {
                    operation.StateChanged -= OnModuleDownloadStateChanged;
                    if (ReferenceEquals(_currentModuleDownload, operation))
                        _currentModuleDownload = null;
                    DownloadStateChanged?.Invoke(this, EventArgs.Empty);
                }
            }

            progress?.Report(70);
            if (!canReuseArchive)
            {
                // 模块包会被宿主加载执行，完整性校验必须失败关闭：清单缺少哈希时拒绝安装。
                var expectedHash = (manifest.Asset.Sha256 ?? string.Empty).Trim();
                if (string.IsNullOrWhiteSpace(expectedHash))
                {
                    _logger.LogError(
                        "SmartBP module manifest does not provide a SHA-256 hash; refusing to install the downloaded archive. ArchivePath={ArchivePath}",
                        archivePath);
                    LastFailureMessage = "SmartBP module manifest is missing the SHA-256 hash.";
                    TryDeleteDownloadedArchive(archivePath);
                    return false;
                }

                var actual = await Task.Run(() => ComputeSha256(archivePath), cancellationToken);
                if (!string.Equals(actual, expectedHash, StringComparison.OrdinalIgnoreCase))
                {
                    _logger.LogWarning("SmartBP module hash mismatch. Expected={Expected}, Actual={Actual}", expectedHash, actual);
                    LastFailureMessage = "Downloaded SmartBP module SHA-256 verification failed.";
                    TryDeleteDownloadedArchive(archivePath);
                    return false;
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(80);
            var installed = await ImportArchiveAsync(archivePath, targetRoot, "LiteDownload", extractionProgress);
            _logger.LogInformation("SmartBP module download install completed. Installed={Installed}", installed);
            if (installed)
            {
                try { File.Delete(archivePath); }
                catch (Exception ex) { _logger.LogWarning(ex, "Failed to clean installed SmartBP module archive: {ArchivePath}", archivePath); }
            }
            progress?.Report(installed ? 100 : 80);
            return installed;
        }
        catch (Exception ex)
        {
            LastFailureMessage = FormatExceptionForUser(ex);
            _logger.LogWarning(ex, "Failed to download and install SmartBP module.");
            return false;
        }
    }

    private void OnModuleDownloadStateChanged(object? sender, EventArgs e) =>
        DownloadStateChanged?.Invoke(this, EventArgs.Empty);


    /// <summary>
    /// 删除校验失败或不可用的下载归档，删除失败只记录日志，不覆盖原始错误。
    /// </summary>
    /// <param name="archivePath">归档文件路径。</param>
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

}
