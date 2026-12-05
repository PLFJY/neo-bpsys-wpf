using System.IO;
using Microsoft.Extensions.Logging;
using neo_bpsys_wpf.Core.Abstractions.Services;
using neo_bpsys_wpf.Services;
using neo_bpsys_wpf.SmartBp.Module.Abstractions;
using neo_bpsys_wpf.SmartBp.Module.Models.Recognition;
using Tesseract;

namespace neo_bpsys_wpf.SmartBp.Module.Services.Recognition;

/// <summary>
/// 下载并校验 SmartBP 托管的 Tesseract 语言数据。
/// </summary>
public sealed class TesseractDataAssetManager(
    ISmartBpModuleStorageProvider storage,
    ISmartBpRecognitionSettingsService settingsService,
    IGitHubDownloadUrlResolver urlResolver,
    IFileDownloadService fileDownloadService,
    ILogger<TesseractDataAssetManager> logger) : ITesseractDataAssetManager
{
    private static readonly TesseractManagedLanguage[] Assets =
    [
        new("chi_sim", "SmartBpTesseractLanguageChineseSimplified", "https://github.com/tesseract-ocr/tessdata/raw/main/chi_sim.traineddata"),
        new("eng", "SmartBpTesseractLanguageEnglish", "https://github.com/tesseract-ocr/tessdata/raw/main/eng.traineddata"),
        new("jpn", "SmartBpTesseractLanguageJapanese", "https://github.com/tesseract-ocr/tessdata/raw/main/jpn.traineddata")
    ];
    private CancellationTokenSource? _downloadCts;
    private IFileDownloadOperation? _currentDownload;
    private readonly SemaphoreSlim _operationLock = new(1, 1);

    /// <inheritdoc />
    public event EventHandler<SmartBpDownloadState>? StateChanged;

    /// <inheritdoc />
    public async Task<TesseractDataStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        await _operationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var path = GetManagedPath();
            foreach (var asset in Assets)
                RecoverInterruptedReplacement(path, asset);

            var installed = Assets.Select(x => x.Language)
                .Where(language => IsDataFileStructurallyUsable(Path.Combine(path, $"{language}.traineddata")))
                .ToArray();
            var required = ParseLanguages(settingsService.Settings.TesseractLanguages).ToArray();
            var missing = required.Except(installed, StringComparer.OrdinalIgnoreCase).ToArray();
            return new TesseractDataStatus(missing.Length == 0, path, missing, installed);
        }
        finally
        {
            _operationLock.Release();
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<TesseractLanguageAsset> GetAvailableLanguages() =>
        Assets.Select(asset => new TesseractLanguageAsset(asset.Language, asset.DisplayNameKey)).ToArray();

    /// <inheritdoc />
    public async Task InstallLanguagesAsync(IEnumerable<string> languages, CancellationToken cancellationToken = default)
    {
        await _operationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        CancellationTokenSource? installCts = null;
        try
        {
            installCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _downloadCts = installCts;
            urlResolver.ResetCache();
            var path = GetManagedPath();
            Directory.CreateDirectory(path);
            var selected = ResolveAssets(languages).ToArray();
            for (var index = 0; index < selected.Length; index++)
            {
                RecoverInterruptedReplacement(path, selected[index]);
                await DownloadAsync(selected[index], path, index, selected.Length, installCts.Token).ConfigureAwait(false);
            }
            Raise(new(false, 100, "SmartBpTesseractDataInstalled"));
        }
        catch (OperationCanceledException)
        {
            Raise(new(false, null, "SmartBpDownloadCancelled"));
            throw;
        }
        catch (Exception ex)
        {
            Raise(new(false, null, "SmartBpDownloadFailedSimple", ErrorMessage: ex.ToString()));
            throw;
        }
        finally
        {
            _downloadCts = null;
            installCts?.Dispose();
            _operationLock.Release();
        }
    }

    /// <inheritdoc />
    public async Task DeleteAsync(IEnumerable<string> languages, CancellationToken cancellationToken = default)
    {
        await _operationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var path = GetManagedPath();
            var selected = ResolveAssets(languages).ToArray();
            await Task.Run(() =>
            {
                foreach (var asset in selected)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var file = Path.Combine(path, $"{asset.Language}.traineddata");
                    if (File.Exists(file)) File.Delete(file);
                    CleanupLanguageBackups(file);
                }
            }, cancellationToken).ConfigureAwait(false);
            Raise(new(false, null, "SmartBpTesseractDataMissing"));
        }
        finally
        {
            _operationLock.Release();
        }
    }

    /// <inheritdoc />
    public void Cancel()
    {
        try { _downloadCts?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    /// <inheritdoc />
    public void Pause() => _currentDownload?.Pause();

    /// <inheritdoc />
    public void Resume() => _currentDownload?.Resume();

    /// <summary>
    /// 下载单个 Tesseract 语言数据文件并汇总整体进度。
    /// </summary>
    private async Task DownloadAsync(TesseractManagedLanguage asset, string directory, int index, int count, CancellationToken token)
    {
        var destination = Path.Combine(directory, $"{asset.Language}.traineddata");
        var fileName = Path.GetFileName(destination);
        var baseProgress = count == 0 ? 100 : index / (double)count * 100;
        Raise(new(true, baseProgress, "SmartBpTesseractDataDownloading", fileName));
        var resolvedUrl = await urlResolver.ResolveAsync(asset.Url, token).ConfigureAwait(false);
        var stagingDirectory = Path.Combine(directory, $".{asset.Language}.install");
        Directory.CreateDirectory(stagingDirectory);
        var stagedFile = Path.Combine(stagingDirectory, fileName);
        try
        {
            await SmartBpParallelDownload.DownloadFileAsync(
                fileDownloadService,
                resolvedUrl,
                stagedFile,
                token,
                progress =>
                {
                    var length = progress.TotalBytes;
                    var overallProgress = count > 0
                        ? (index + (progress.Percentage ?? 0) / 100D) / count * 100D
                        : 100D;
                    TimeSpan? eta = length is > 0 && progress.BytesPerSecond > 1
                        ? TimeSpan.FromSeconds(Math.Max(0, length.Value - progress.BytesReceived) / progress.BytesPerSecond)
                        : null;
                    Raise(new(
                        true,
                        overallProgress,
                        "SmartBpTesseractDataDownloading",
                        fileName,
                        progress.BytesReceived,
                        length,
                        progress.BytesPerSecond,
                        eta,
                        IsPaused: _currentDownload?.State == FileDownloadState.Paused));
                },
                operation => _currentDownload = operation).ConfigureAwait(false);

            if (!IsDataFileStructurallyUsable(stagedFile))
                throw new InvalidDataException($"Tesseract language data '{fileName}' is empty or truncated.");

            // Initializing the native engine validates both the traineddata container and the
            // selected Tesseract runtime before the current language file is replaced.
            using (var validationEngine = new TesseractEngine(stagingDirectory, asset.Language, EngineMode.Default))
            {
            }

            token.ThrowIfCancellationRequested();
            var backup = destination + $".backup-{Guid.NewGuid():N}";
            var hadPrevious = File.Exists(destination);
            if (hadPrevious) File.Move(destination, backup);
            try
            {
                File.Move(stagedFile, destination);
            }
            catch
            {
                if (hadPrevious && !File.Exists(destination) && File.Exists(backup))
                    File.Move(backup, destination);
                throw;
            }
            if (File.Exists(backup))
            {
                try { File.Delete(backup); }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Tesseract language data was installed but its previous backup could not be removed. Language={Language}, Backup={BackupPath}", asset.Language, backup);
                }
            }

            Raise(new(true, count == 0 ? 100 : (index + 1D) / count * 100, "SmartBpTesseractDataDownloading", fileName));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to install Tesseract language data. Language={Language}", asset.Language);
            var partialPath = stagedFile + ".download.part";
            if (!File.Exists(partialPath) && File.Exists(stagedFile))
            {
                try { File.Delete(stagedFile); }
                catch (Exception cleanupError)
                {
                    logger.LogWarning(cleanupError, "Could not remove a failed Tesseract language candidate. Language={Language}, Path={Path}", asset.Language, stagedFile);
                }
            }
            throw;
        }
        finally
        {
            try
            {
                if (Directory.Exists(stagingDirectory) &&
                    !Directory.EnumerateFiles(stagingDirectory, "*.download.part", SearchOption.AllDirectories).Any())
                    Directory.Delete(stagingDirectory, recursive: true);
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Could not clean a Tesseract language staging directory. Language={Language}, Directory={Directory}", asset.Language, stagingDirectory);
            }
        }
    }

    /// <summary>
    /// 获取模块托管的 tessdata 目录。
    /// </summary>
    private string GetManagedPath() => storage.TesseractDataRoot;

    private void RecoverInterruptedReplacement(string directory, TesseractManagedLanguage asset)
    {
        var destination = Path.Combine(directory, $"{asset.Language}.traineddata");
        string[] backups;
        try
        {
            backups = Directory.Exists(directory)
                ? Directory.EnumerateFiles(directory, Path.GetFileName(destination) + ".backup-*", SearchOption.TopDirectoryOnly)
                    .OrderByDescending(File.GetLastWriteTimeUtc)
                    .ToArray()
                : Array.Empty<string>();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not inspect Tesseract language backups. Language={Language}, Directory={Directory}", asset.Language, directory);
            return;
        }
        if (IsDataFileStructurallyUsable(destination))
        {
            CleanupLanguageBackups(destination);
            return;
        }

        var backup = backups.FirstOrDefault(IsDataFileStructurallyUsable);
        if (backup is null) return;

        string? corruptFile = null;
        try
        {
            if (File.Exists(destination))
            {
                corruptFile = destination + $".corrupt-{Guid.NewGuid():N}";
                File.Move(destination, corruptFile);
            }
            File.Move(backup, destination);
            logger.LogWarning("Recovered Tesseract language data from an interrupted replacement. Language={Language}, Backup={BackupPath}", asset.Language, backup);
            CleanupLanguageBackups(destination);
        }
        catch (Exception ex)
        {
            if (corruptFile is not null && File.Exists(corruptFile) && !File.Exists(destination))
            {
                try { File.Move(corruptFile, destination); }
                catch (Exception restoreError)
                {
                    logger.LogError(restoreError, "Could not restore the prior Tesseract file after backup recovery failed. Language={Language}, Path={Path}", asset.Language, corruptFile);
                }
            }
            logger.LogWarning(ex, "Could not recover Tesseract language data after an interrupted replacement. Language={Language}, Backup={BackupPath}", asset.Language, backup);
        }
    }

    private void CleanupLanguageBackups(string destination)
    {
        var directory = Path.GetDirectoryName(destination)!;
        if (!Directory.Exists(directory)) return;
        try
        {
            foreach (var backup in Directory.EnumerateFiles(directory, Path.GetFileName(destination) + ".backup-*", SearchOption.TopDirectoryOnly))
            {
                try { File.Delete(backup); }
                catch (Exception ex)
                {
                    logger.LogDebug(ex, "Could not remove an obsolete Tesseract language backup. Path={Path}", backup);
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not enumerate obsolete Tesseract language backups. Destination={Destination}", destination);
        }
    }

    private static bool IsDataFileStructurallyUsable(string path)
    {
        try { return File.Exists(path) && new FileInfo(path).Length >= 1024; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// 发布下载状态变化事件。
    /// </summary>
    private void Raise(SmartBpDownloadState state) => StateChanged?.Invoke(this, state);

    /// <summary>
    /// 将语言代码解析为受支持的托管语言资产。
    /// </summary>
    private static IEnumerable<TesseractManagedLanguage> ResolveAssets(IEnumerable<string> languages)
    {
        var requested = languages
            .Where(language => !string.IsNullOrWhiteSpace(language))
            .Select(language => language.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        foreach (var language in requested)
        {
            var asset = Assets.FirstOrDefault(item => item.Language.Equals(language, StringComparison.OrdinalIgnoreCase));
            if (asset is null)
                throw new InvalidOperationException($"Unsupported Tesseract language data asset: {language}");
            yield return asset;
        }
    }

    /// <summary>
    /// 解析设置中的 Tesseract 语言表达式。
    /// </summary>
    private static IEnumerable<string> ParseLanguages(string? languages) =>
        (string.IsNullOrWhiteSpace(languages) ? "chi_sim+eng" : languages)
        .Split(['+', ',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Where(IsSafeLanguageName)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .DefaultIfEmpty("chi_sim+eng");

    private static bool IsSafeLanguageName(string language) =>
        language.Length <= 64
        && language.All(character => char.IsAsciiLetterOrDigit(character) || character == '_');

    private sealed record TesseractManagedLanguage(string Language, string DisplayNameKey, string Url);
}
