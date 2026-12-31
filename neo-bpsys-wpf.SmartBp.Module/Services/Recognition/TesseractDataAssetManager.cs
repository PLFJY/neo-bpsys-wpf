using System.IO;
using System.Security.Cryptography;
using neo_bpsys_wpf.Core.Abstractions.Services;
using neo_bpsys_wpf.Services;
using neo_bpsys_wpf.SmartBp.Module.Abstractions;
using neo_bpsys_wpf.SmartBp.Module.Models.Recognition;

namespace neo_bpsys_wpf.SmartBp.Module.Services.Recognition;

/// <summary>
/// 下载并校验 SmartBP 托管的 Tesseract 语言数据。
/// </summary>
public sealed class TesseractDataAssetManager(
    ISmartBpModuleStorageProvider storage,
    ISmartBpRecognitionSettingsService settingsService,
    IGitHubDownloadUrlResolver urlResolver,
    IFileDownloadService fileDownloadService) : ITesseractDataAssetManager
{
    private static readonly TesseractManagedLanguage[] Assets =
    [
        new("chi_sim", "SmartBpTesseractLanguageChineseSimplified", "https://github.com/tesseract-ocr/tessdata/raw/ced78752cc61322fb554c280d13360b35b8684e4/chi_sim.traineddata", "fc05d89ab31d8b4e226910f16a8bcbf78e43bae3e2580bb5feefd052efdab363"),
        new("eng", "SmartBpTesseractLanguageEnglish", "https://github.com/tesseract-ocr/tessdata/raw/ced78752cc61322fb554c280d13360b35b8684e4/eng.traineddata", "daa0c97d651c19fba3b25e81317cd697e9908c8208090c94c3905381c23fc047"),
        new("jpn", "SmartBpTesseractLanguageJapanese", "https://github.com/tesseract-ocr/tessdata/raw/ced78752cc61322fb554c280d13360b35b8684e4/jpn.traineddata", "6f416b902d129d8cc28e99c33244034b1cf52549e8560f6320b06d317852159a")
    ];

    private IReadOnlyList<TesseractManagedLanguage> _assets = Assets;

    /// <summary>
    /// 测试专用入口：以自定义语言清单替换内置的固定哈希清单。
    /// </summary>
    internal TesseractDataAssetManager(
        ISmartBpModuleStorageProvider storage,
        ISmartBpRecognitionSettingsService settingsService,
        IGitHubDownloadUrlResolver urlResolver,
        IFileDownloadService fileDownloadService,
        IReadOnlyList<TesseractManagedLanguage> assets)
        : this(storage, settingsService, urlResolver, fileDownloadService)
    {
        _assets = assets;
    }
    private CancellationTokenSource? _downloadCts;
    private IFileDownloadOperation? _currentDownload;

    /// <inheritdoc />
    public event EventHandler<SmartBpDownloadState>? StateChanged;

    /// <inheritdoc />
    public Task<TesseractDataStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var path = GetManagedPath();
        var installed = _assets.Select(x => x.Language)
            .Where(language => File.Exists(Path.Combine(path, $"{language}.traineddata")))
            .ToArray();
        var required = ParseLanguages(settingsService.Settings.TesseractLanguages).ToArray();
        var missing = required.Except(installed, StringComparer.OrdinalIgnoreCase).ToArray();
        return Task.FromResult(new TesseractDataStatus(missing.Length == 0, path, missing, installed));
    }

    /// <inheritdoc />
    public IReadOnlyList<TesseractLanguageAsset> GetAvailableLanguages() =>
        _assets.Select(asset => new TesseractLanguageAsset(asset.Language, asset.DisplayNameKey)).ToArray();

    /// <inheritdoc />
    public async Task InstallLanguagesAsync(IEnumerable<string> languages, CancellationToken cancellationToken = default)
    {
        if (_downloadCts is not null) throw new InvalidOperationException("A Tesseract language-data download is already active.");
        _downloadCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            urlResolver.ResetCache();
            var path = GetManagedPath();
            Directory.CreateDirectory(path);
            var selected = ResolveAssets(languages).ToArray();
            for (var index = 0; index < selected.Length; index++)
                await DownloadAsync(selected[index], path, index, selected.Length, _downloadCts.Token).ConfigureAwait(false);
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
            _downloadCts?.Dispose();
            _downloadCts = null;
        }
    }

    /// <inheritdoc />
    public async Task DeleteAsync(IEnumerable<string> languages, CancellationToken cancellationToken = default)
    {
        if (_downloadCts is not null) throw new InvalidOperationException("Cannot delete Tesseract data while downloading.");
        var path = GetManagedPath();
        var selected = ResolveAssets(languages).ToArray();
        await Task.Run(() =>
        {
            foreach (var asset in selected)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var file = Path.Combine(path, $"{asset.Language}.traineddata");
                if (File.Exists(file)) File.Delete(file);
            }
        }, cancellationToken).ConfigureAwait(false);
        Raise(new(false, null, "SmartBpTesseractDataMissing"));
    }

    /// <inheritdoc />
    public void Cancel() => _downloadCts?.Cancel();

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
        if (File.Exists(destination))
        {
            Raise(new(true, count == 0 ? 100 : (index + 1D) / count * 100, "SmartBpTesseractDataDownloading", fileName));
            return;
        }

        Raise(new(true, baseProgress, "SmartBpTesseractDataDownloading", fileName));
        var resolvedUrl = await urlResolver.ResolveAsync(asset.Url, token).ConfigureAwait(false);
        await SmartBpParallelDownload.DownloadFileAsync(
            fileDownloadService,
            resolvedUrl,
            destination,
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
        await VerifyDownloadedAssetAsync(asset, destination, token).ConfigureAwait(false);
        Raise(new(true, count == 0 ? 100 : (index + 1D) / count * 100, "SmartBpTesseractDataDownloading", fileName));
    }

    /// <summary>
    /// 校验下载完成的语言数据文件：大小与 SHA-256 必须与内置清单一致，否则删除文件并终止安装，
    /// 避免被篡改或损坏的模型文件进入 Tesseract 加载路径。
    /// </summary>
    /// <param name="asset">语言资产（含固定 URL 与期望哈希）。</param>
    /// <param name="path">已下载文件路径。</param>
    /// <param name="token">取消令牌。</param>
    private static async Task VerifyDownloadedAssetAsync(TesseractManagedLanguage asset, string path, CancellationToken token)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException($"Downloaded Tesseract data file is missing: {path}", path);

        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        var actual = Convert.ToHexString(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false));
        if (string.Equals(actual, asset.Sha256, StringComparison.OrdinalIgnoreCase))
            return;

        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
            // 删除失败时仍抛出，文件保留但不会被引擎信任（下次安装会重新校验）。
        }

        throw new InvalidDataException(
            $"SHA-256 mismatch for Tesseract data asset {asset.Language}. Expected={asset.Sha256}, Actual={actual}");
    }

    /// <summary>
    /// 获取模块托管的 tessdata 目录。
    /// </summary>
    private string GetManagedPath() => storage.TesseractDataRoot;

    /// <summary>
    /// 发布下载状态变化事件。
    /// </summary>
    private void Raise(SmartBpDownloadState state) => StateChanged?.Invoke(this, state);

    /// <summary>
    /// 将语言代码解析为受支持的托管语言资产。
    /// </summary>
    private IEnumerable<TesseractManagedLanguage> ResolveAssets(IEnumerable<string> languages)
    {
        var requested = languages
            .Where(language => !string.IsNullOrWhiteSpace(language))
            .Select(language => language.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        foreach (var language in requested)
        {
            var asset = _assets.FirstOrDefault(item => item.Language.Equals(language, StringComparison.OrdinalIgnoreCase));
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

    internal sealed record TesseractManagedLanguage(string Language, string DisplayNameKey, string Url, string Sha256);
}
