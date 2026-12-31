using Microsoft.Extensions.Logging;
using neo_bpsys_wpf.Core;
using neo_bpsys_wpf.Core.Abstractions.Services;
using neo_bpsys_wpf.Core.Helpers;
using neo_bpsys_wpf.Core.Models;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Threading;
using neo_bpsys_wpf.Helpers;

namespace neo_bpsys_wpf.Services;

/// <summary>
/// 更新服务
/// </summary>
public class UpdaterService : IUpdaterService
{
    private sealed record InstallerDigest(long Size, string Sha256);

    /// <summary>
    /// 新版本号。
    /// </summary>
    public string NewVersion { get; set; } = string.Empty;
    /// <summary>
    /// 新版本发布信息。
    /// </summary>
    public ReleaseInfo NewVersionInfo { get; set; } = new();
    /// <summary>
    /// 是否搜索预发布版本。
    /// </summary>
    public bool IsFindPreRelease { get; set; }
    private readonly IFileDownloadService _fileDownloadService;
    /// <summary>
    /// 当前是否正在下载。
    /// </summary>
    public bool IsDownloading { get; private set; }
    /// <summary>
    /// 当前更新下载是否已暂停。
    /// </summary>
    public bool IsDownloadPaused { get; private set; }
    /// <summary>
    /// 当前是否正在校验更新安装包的 SHA-256 哈希。
    /// </summary>
    public bool IsVerifyingHash { get; private set; }
    /// <summary>
    /// 当前下载进度，范围 0-100。
    /// </summary>
    public double DownloadProgress { get; private set; }
    /// <summary>
    /// 当前下载速度，单位为字节/秒。
    /// </summary>
    public double DownloadBytesPerSecond { get; private set; }
    /// <summary>Current release asset source label shown in the update progress area.</summary>
    public string CurrentDownloadSource { get; private set; } = string.Empty;
    /// <summary>
    /// 当前是否已下载完毕。
    /// </summary>
    public bool IsDownloadFinished { get; private set; }

    private const string ApiUrl = "https://api.github.com/repos/PLFJY/neo-bpsys-wpf/releases";
    private const string BackupApiUrl = "https://gh-releases.plfjy.top/?repo=PLFJY/neo-bpsys-wpf&ua=neo-bpsys-wpf";
    private const string InstallerFileName = "neo-bpsys-wpf_Installer.exe";
    private const string InstallerSha256FileName = InstallerFileName + ".sha256";
    private readonly HttpClient _httpClient;
    private readonly IInfoBarService _infoBarService;
    private readonly ILogger<UpdaterService> _logger;
    private readonly ISettingsHostService _settingsHostService;
    private readonly Lock _downloadLock = new();
    private IFileDownloadOperation? _currentDownload;
    private CancellationTokenSource? _downloadCts;
    private InstallerDigest? _verifiedInstallerDigest;
    private string? _verifiedInstallerTag;

    /// <summary>
    /// 初始化更新服务。
    /// </summary>
    /// <param name="infoBarService">信息栏服务。</param>
    /// <param name="logger">日志记录器。</param>
    /// <param name="settingsHostService">设置服务。</param>
    /// <param name="fileDownloadService">统一文件下载服务。</param>
    public UpdaterService(IInfoBarService infoBarService, ILogger<UpdaterService> logger,
        ISettingsHostService settingsHostService,
        IFileDownloadService fileDownloadService)
    {
        _httpClient = new HttpClient();
        _httpClient.DefaultRequestHeaders.Add("User-Agent", AppConstants.AppName);
        _infoBarService = infoBarService;
        _logger = logger;
        _settingsHostService = settingsHostService;
        _fileDownloadService = fileDownloadService;
        IsFindPreRelease = _settingsHostService.Settings.IsFindPreRelease;

        CleanupResidualUpdateFile(InstallerFileName);
        CleanupResidualUpdateFile(InstallerSha256FileName);
    }

    /// <summary>
    /// 下载更新。
    /// </summary>
    /// <param name="mirror">下载镜像地址。</param>
    /// <returns>异步任务。</returns>
    public Task DownloadUpdate(string mirror = "")
    {
        mirror = NormalizeMirror(mirror);
        var asset = NewVersionInfo.Assets.FirstOrDefault(a => a.Name == InstallerFileName);
        var sha256Asset = NewVersionInfo.Assets.FirstOrDefault(a => a.Name == InstallerSha256FileName);
        // GitHub 在 release JSON 中提供 digest：它由 GitHub 直接生成，优先作为独立可信锚点，
        // 避免镜像同时提供安装包与 .sha256 时上游可自洽地替换两者。
        var trustedDigest = TryParseSha256Digest(asset?.Digest);
        if (asset == null
            || (sha256Asset == null && trustedDigest == null)
            || string.IsNullOrWhiteSpace(NewVersionInfo.TagName)
            || string.IsNullOrWhiteSpace(asset.BrowserDownloadUrl))
        {
            lock (_downloadLock)
            {
                _verifiedInstallerDigest = null;
                _verifiedInstallerTag = null;
            }
            CleanupDownloadedUpdateFiles();
            return MessageBoxHelper.ShowErrorAsync(I18nHelper.GetLocalizedString(AppI18nDictionaries.Settings, "AppUpdateHashFileMissing"));
        }

        var releaseTag = NewVersionInfo.TagName;
        var sources = ReleaseAssetUrlBuilder.BuildAppUpdateCandidates(
            releaseTag,
            mirror,
            _settingsHostService.Settings.CultureInfo.Name,
            _settingsHostService.Settings.PreferredDownloadSource);

        lock (_downloadLock)
        {
            if (IsDownloading)
            {
                return Task.CompletedTask;
            }

            IsDownloading = true;
            IsDownloadFinished = false;
            _verifiedInstallerDigest = null;
            _verifiedInstallerTag = null;
            DownloadProgress = 0;
            DownloadBytesPerSecond = 0;
            _downloadCts = new CancellationTokenSource();
        }

        RaiseDownloadStateChanged();

        try
        {
            _ = DownloadUpdateFilesAsync(sources, releaseTag, asset.Size, trustedDigest, _downloadCts.Token);
        }
        catch (Exception ex)
        {
            CleanupDownloadedUpdateFiles();
            ResetDownloadState(isDownloadFinished: false);
            return MessageBoxHelper.ShowErrorAsync($"{I18nHelper.GetLocalizedString(AppI18nDictionaries.Settings, "DownloadFails")}: {ex.Message}");
        }

        return Task.CompletedTask;
    }

    private async Task DownloadUpdateFilesAsync(
        IReadOnlyList<ReleaseAssetUrlBuilder.AppUpdateAssetSource> sources,
        string releaseTag,
        long expectedSize,
        string? trustedDigest,
        CancellationToken cancellationToken)
    {
        try
        {
            Exception? lastSourceError = null;
            var verified = false;
            string? verifiedInstallerPath = null;
            string? verifiedSha256Path = null;
            InstallerDigest? verifiedDigest = null;
            foreach (var source in sources)
            {
                cancellationToken.ThrowIfCancellationRequested();
                CurrentDownloadSource = source.Label;
                lock (_downloadLock)
                {
                    IsDownloadPaused = false;
                    IsVerifyingHash = false;
                    DownloadProgress = 0;
                    DownloadBytesPerSecond = 0;
                }
                RaiseDownloadStateChanged();

                var sourceDirectory = GetUpdateSourceDirectory(releaseTag);
                Directory.CreateDirectory(sourceDirectory);
                var shaSourceIdentity = Convert.ToHexString(SHA256.HashData(
                    System.Text.Encoding.UTF8.GetBytes(source.Sha256Url))).ToLowerInvariant();
                var sourceSha256Path = Path.Combine(sourceDirectory,
                    $"{InstallerSha256FileName}.{shaSourceIdentity}");
                string? sourceInstallerPath = null;
                try
                {
                    string expectedHash;
                    string? expectedSha256Path;
                    if (trustedDigest is not null)
                    {
                        expectedHash = trustedDigest;
                        expectedSha256Path = null;
                    }
                    else
                    {
                        if (!File.Exists(sourceSha256Path))
                            await DownloadUpdateFileAsync(source.Sha256Url, sourceSha256Path, cancellationToken);
                        expectedHash = ReadExpectedSha256(sourceSha256Path);
                        expectedSha256Path = sourceSha256Path;
                    }

                    sourceInstallerPath = Path.Combine(sourceDirectory,
                        $"{InstallerFileName}.{expectedSize}.{expectedHash}");
                    if (!File.Exists(sourceInstallerPath))
                        await DownloadUpdateFileAsync(
                            source.InstallerUrl,
                            sourceInstallerPath,
                            cancellationToken);

                    lock (_downloadLock)
                    {
                        DownloadProgress = 0;
                        DownloadBytesPerSecond = 0;
                    }
                    RaiseDownloadStateChanged();

                    lock (_downloadLock)
                    {
                        IsVerifyingHash = true;
                        IsDownloadPaused = false;
                        DownloadProgress = 0;
                        DownloadBytesPerSecond = 0;
                    }
                    RaiseDownloadStateChanged();
                    await Task.Run(
                        () => ValidateDownloadedInstaller(sourceInstallerPath, expectedHash, expectedSize),
                        cancellationToken);

                    var installerSize = new FileInfo(sourceInstallerPath).Length;
                    verifiedInstallerPath = sourceInstallerPath;
                    verifiedSha256Path = expectedSha256Path;
                    verifiedDigest = new InstallerDigest(installerSize, expectedHash);
                    _logger.LogInformation("Application update assets verified. Tag={Tag}, Source={Source}", releaseTag, source.Label);
                    verified = true;
                    break;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (InvalidDataException ex)
                {
                    lastSourceError = ex;
                    DiscardUpdateAttemptFiles(sourceInstallerPath ?? sourceSha256Path, sourceSha256Path);
                    _logger.LogWarning("Application update source failed verification. Tag={Tag}, Source={Source}, ErrorType={ErrorType}", releaseTag, source.Label, ex.GetType().Name);
                }
                catch (Exception ex)
                {
                    if (ex is UnauthorizedAccessException || IsDiskFull(ex))
                        throw;
                    lastSourceError = ex;
                    var requestException = FindHttpRequestException(ex);
                    var statusCode = requestException?.StatusCode is { } status ? (int?)status : null;
                    _logger.LogWarning("Application update source failed. Tag={Tag}, Source={Source}, HttpStatus={HttpStatus}, ErrorType={ErrorType}", releaseTag, source.Label, statusCode, ex.GetType().Name);
                }
            }

            if (!verified)
                throw new IOException("All available application update sources failed.", lastSourceError);

            File.Move(verifiedInstallerPath!, Path.Combine(Path.GetTempPath(), InstallerFileName), overwrite: true);
            if (verifiedSha256Path is not null)
                File.Move(verifiedSha256Path, Path.Combine(Path.GetTempPath(), InstallerSha256FileName), overwrite: true);
            lock (_downloadLock)
            {
                _verifiedInstallerDigest = verifiedDigest;
                _verifiedInstallerTag = releaseTag;
            }

            ResetDownloadState(isDownloadFinished: true);
            await Application.Current.Dispatcher.InvokeAsync(async () =>
            {
                if (await MessageBoxHelper.ShowConfirmAsync(
                        I18nHelper.GetLocalizedString(AppI18nDictionaries.Settings, "DownloadFinished"),
                        I18nHelper.GetLocalizedString(AppI18nDictionaries.Settings, "DownloadTip"),
                        I18nHelper.GetLocalizedString(AppI18nDictionaries.Settings, "Install"),
                        I18nHelper.GetLocalizedString(AppI18nDictionaries.Common, "Cancel")))
                {
                    _ = InstallUpdate();
                }
            });
        }
        catch (OperationCanceledException)
        {
            ResetDownloadState(isDownloadFinished: false);
        }
        catch (Exception ex)
        {
            CleanupDownloadedUpdateFiles();
            ResetDownloadState(isDownloadFinished: false);
            await Application.Current.Dispatcher.InvokeAsync(async () =>
            {
                await MessageBoxHelper.ShowErrorAsync(
                    $"{I18nHelper.GetLocalizedString(AppI18nDictionaries.Settings, "DownloadFails")}: {ex.Message}");
            });
        }
    }

    /// <summary>
    /// 解析 GitHub 附件的 <c>digest</c> 字段（形如 <c>sha256:...</c>）。
    /// </summary>
    /// <param name="digest">release JSON 中的 digest 值。</param>
    /// <returns>小写十六进制 SHA-256；非 SHA-256 或格式非法时返回 <see langword="null"/>。</returns>
    private static string? TryParseSha256Digest(string? digest)
    {
        if (string.IsNullOrWhiteSpace(digest)) return null;
        var value = digest.Trim();
        if (value.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
            value = value["sha256:".Length..];
        else
            return null;

        value = value.Trim().Replace("-", string.Empty, StringComparison.Ordinal).ToLowerInvariant();
        if (value.Length != 64 || value.Any(c => !Uri.IsHexDigit(c)))
            return null;
        return value;
    }

    private static string NormalizeSha256(string value)
    {
        var normalized = value.Trim().Replace("-", string.Empty, StringComparison.Ordinal).ToLowerInvariant();
        if (normalized.Length != 64 || normalized.Any(c => !Uri.IsHexDigit(c)))
            throw new InvalidOperationException(I18nHelper.GetLocalizedString(AppI18nDictionaries.Settings, "AppUpdateInvalidHashFile"));
        return normalized;
    }

    private static string ReadExpectedSha256(string sha256FilePath)
    {
        var content = File.ReadAllText(sha256FilePath).Trim();
        var hash = content.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        if (hash is not { Length: 64 } || !hash.All(Uri.IsHexDigit))
            throw new InvalidDataException(I18nHelper.GetLocalizedString(AppI18nDictionaries.Settings, "AppUpdateInvalidHashFile"));
        return hash.ToLowerInvariant();
    }

    private async Task DownloadUpdateFileAsync(
        string sourceUrl,
        string destinationPath,
        CancellationToken cancellationToken)
    {
        Exception? lastError = null;
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_downloadLock)
            {
                IsDownloadPaused = false;
                DownloadProgress = 0;
                DownloadBytesPerSecond = 0;
            }
            RaiseDownloadStateChanged();
            var operation = _fileDownloadService.CreateDownload(new FileDownloadRequest(
                new Uri(sourceUrl, UriKind.Absolute), destinationPath)
            {
                UserAgent = AppConstants.AppName,
                RequestTimeout = TimeSpan.FromMinutes(15),
                MaxRetries = 0,
                ParallelDownload = attempt == 1
            });
            operation.StateChanged += OnCurrentDownloadStateChanged;
            lock (_downloadLock)
            {
                _currentDownload = operation;
            }

            try
            {
                await operation.StartAsync(cancellationToken);
                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (OperationCanceledException ex) when (attempt < 3)
            {
                lastError = new TimeoutException("The download attempt timed out.", ex);
            }
            catch (Exception ex)
            {
                lastError = ex;
                var requestException = FindHttpRequestException(ex);
                if (requestException?.StatusCode is System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.NotFound)
                    throw;
                if (ex is UnauthorizedAccessException || IsDiskFull(ex))
                    throw;
                if (attempt == 3 || ex is not (HttpRequestException or TimeoutException or IOException))
                    throw;
            }
            finally
            {
                operation.StateChanged -= OnCurrentDownloadStateChanged;
                lock (_downloadLock)
                {
                    if (ReferenceEquals(_currentDownload, operation))
                        _currentDownload = null;
                }
            }
        }

        throw lastError ?? new IOException("Download failed after three attempts.");
    }

    private static HttpRequestException? FindHttpRequestException(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
            if (current is HttpRequestException requestException)
                return requestException;
        return null;
    }

    private static bool IsDiskFull(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
            if (current is IOException ioException && (ioException.HResult & 0xFFFF) is 0x70 or 0x27)
                return true;
        return false;
    }

    private void OnCurrentDownloadStateChanged(object? sender, EventArgs e)
    {
        if (sender is not IFileDownloadOperation operation)
            return;
        lock (_downloadLock)
        {
            DownloadProgress = operation.Progress.Percentage ?? 0;
            DownloadBytesPerSecond = operation.Progress.BytesPerSecond;
            IsDownloadPaused = operation.State == FileDownloadState.Paused;
        }
        RaiseDownloadStateChanged();
    }

    /// <inheritdoc/>
    public void CancelDownload()
    {
        IFileDownloadOperation? operation;
        lock (_downloadLock)
        {
            _downloadCts?.Cancel();
            operation = _currentDownload;
        }
        operation?.Cancel();
    }

    /// <inheritdoc/>
    public void PauseDownload()
    {
        IFileDownloadOperation? operation;
        lock (_downloadLock)
            operation = _currentDownload;
        operation?.Pause();
    }

    /// <inheritdoc/>
    public void ResumeDownload()
    {
        IFileDownloadOperation? operation;
        lock (_downloadLock)
            operation = _currentDownload;
        operation?.Resume();
    }

    /// <summary>
    /// 检查更新。
    /// </summary>
    /// <param name="isInitial">是否为启动时的初始检查。</param>
    /// <param name="mirror">下载镜像地址。</param>
    /// <returns>如果有新版本则返回 <see langword="true"/>，反之为 <see langword="false"/>。</returns>
    public async Task<bool> UpdateCheck(bool isInitial = false, string mirror = "")
    {
        mirror = NormalizeMirror(mirror);
        await GetNewVersionInfoAsync();
        if (string.IsNullOrEmpty(NewVersionInfo.TagName))
        {
            await MessageBoxHelper.ShowErrorAsync(I18nHelper.GetLocalizedString(AppI18nDictionaries.Settings, "CheckForUpdatesFailed"));
            return false;
        }

        if (!string.Equals(NewVersionInfo.TagName, AppConstants.AppVersion, StringComparison.OrdinalIgnoreCase))
        {
            if (!isInitial)
            {
                var result = await MessageBoxHelper.ShowConfirmAsync(I18nHelper.GetLocalizedString(AppI18nDictionaries.Settings, "CheckForUpdates"),
                    $"{I18nHelper.GetLocalizedString(AppI18nDictionaries.Settings, "NewUpdateFound")}: {NewVersionInfo.TagName}",
                    I18nHelper.GetLocalizedString(AppI18nDictionaries.Settings, "Update"), I18nHelper.GetLocalizedString(AppI18nDictionaries.Common, "Cancel"));
                if (result)
                    await DownloadUpdate(mirror);
            }
            else
            {
                _infoBarService.ShowSuccessInfoBar(
                    $"{I18nHelper.GetLocalizedString(AppI18nDictionaries.Settings, "NewUpdateFound")}：{NewVersionInfo.TagName}");
            }

            NewVersionInfoChanged?.Invoke(this, EventArgs.Empty);
            return true;
        }

        if (!isInitial)
        {
            await MessageBoxHelper.ShowInfoAsync(I18nHelper.GetLocalizedString(AppI18nDictionaries.Settings, "NoUpdatesAvailable"),
                I18nHelper.GetLocalizedString(AppI18nDictionaries.Settings, "CheckForUpdates"));
        }

        NewVersionInfoChanged?.Invoke(this, EventArgs.Empty);
        return false;
    }

    /// <inheritdoc/>
    public event EventHandler? NewVersionInfoChanged;
    /// <inheritdoc/>
    public event EventHandler? DownloadStateChanged;

    /// <summary>
    /// 获取新版本信息。优先请求 <see cref="ApiUrl"/>，失败时回退到 <see cref="BackupApiUrl"/>；
    /// 仅当两个地址均失败时才向用户提示错误。
    /// </summary>
    /// <returns>异步任务。</returns>
    private async Task GetNewVersionInfoAsync()
    {
        NewVersionInfo = new ReleaseInfo();

        var (success, errorMessage) = await TryFetchReleaseInfoAsync(ApiUrl, "/latest");
        if (success) return;

        (success, errorMessage) = await TryFetchReleaseInfoAsync(BackupApiUrl, "&latest=true");
        if (success) return;

        if (!string.IsNullOrEmpty(errorMessage))
        {
            await MessageBoxHelper.ShowErrorAsync(errorMessage);
        }
    }

    /// <summary>
    /// 尝试从指定的 API 地址获取发布信息并写入 <see cref="NewVersionInfo"/>。
    /// </summary>
    /// <param name="apiUrl">API 地址。</param>
    /// <param name="latestSuffix">非预发布模式下追加到 <paramref name="apiUrl"/> 末尾的后缀，主线路为 <c>/latest</c>，备份线路为 <c>&amp;latest=true</c>。</param>
    /// <returns>
    /// 元组：第一项表示是否成功获取到有效发布信息；第二项为失败时的错误消息（成功时为 <c>null</c>）。
    /// 异常会被记录到日志，不会向外抛出。
    /// </returns>
    private async Task<(bool Success, string? ErrorMessage)> TryFetchReleaseInfoAsync(string apiUrl, string latestSuffix)
    {
        try
        {
            var response =
                await _httpClient.GetAsync(
                    $"{apiUrl}{(IsFindPreRelease ? string.Empty : latestSuffix)}");
            response.EnsureSuccessStatusCode();
            var content = await response.Content.ReadAsStringAsync();
            if (string.IsNullOrEmpty(content)) return (false, null);

            if (!IsFindPreRelease)
            {
                var releaseInfo = JsonSerializer.Deserialize<ReleaseInfo>(content);
                if (releaseInfo != null)
                {
                    NewVersionInfo = releaseInfo;
                    return (true, null);
                }
            }
            else
            {
                var releaseInfoArray = JsonSerializer.Deserialize<ReleaseInfo[]>(content);
                if (releaseInfoArray != null && releaseInfoArray.Length > 0)
                {
                    NewVersionInfo = releaseInfoArray[0];
                    return (true, null);
                }
            }

            return (false, null);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogError($"HTTP request error: {ex.Message}");
            return (false, $"HTTP request error: {ex.Message}");
        }
        catch (JsonException ex)
        {
            _logger.LogError($"JSON parsing error: {ex.Message}");
            return (false, $"JSON parsing error: {ex.Message}");
        }
        catch (Exception ex)
        {
            _logger.LogError($"Unknown error: {ex.Message}");
            return (false, $"Unknown error: {ex.Message}");
        }
    }

    private void RaiseDownloadStateChanged()
    {
        DownloadStateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void ResetDownloadState(bool isDownloadFinished)
    {
        lock (_downloadLock)
        {
            IsDownloading = false;
            IsDownloadPaused = false;
            IsVerifyingHash = false;
            IsDownloadFinished = isDownloadFinished;
            DownloadProgress = 0;
            DownloadBytesPerSecond = 0;
            _currentDownload = null;
            _downloadCts?.Dispose();
            _downloadCts = null;
        }

        RaiseDownloadStateChanged();
    }

    private string NormalizeMirror(string mirror)
    {
        var configuredMirror = _settingsHostService.Settings.ReleaseAssetGhProxyMirror
                               ?? _settingsHostService.Settings.GhProxyMirror;
        return string.IsNullOrWhiteSpace(mirror) ? configuredMirror : mirror;
    }

    /// <summary>
    /// 安装更新。
    /// </summary>
    /// <returns>异步任务。</returns>
    public async Task InstallUpdate()
    {
        try
        {
            InstallerDigest? expected;
            string? expectedTag;
            lock (_downloadLock)
            {
                expected = _verifiedInstallerDigest;
                expectedTag = _verifiedInstallerTag;
            }
            if (expected is null)
                throw new InvalidOperationException("The update installer has no verified SHA-256 digest.");
            if (!string.Equals(expectedTag, NewVersionInfo.TagName, StringComparison.Ordinal))
                throw new InvalidOperationException("The verified installer belongs to a different release tag. Download the selected update again.");

            var fileName = Path.Combine(Path.GetTempPath(), InstallerFileName);
            await using var installer = new FileStream(
                fileName, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (installer.Length != expected.Size)
                throw new InvalidDataException("The installer changed after verification; download it again before installing.");

            var actualHash = Convert.ToHexString(await SHA256.HashDataAsync(installer)).ToLowerInvariant();
            if (!string.Equals(expected.Sha256, actualHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The installer changed after verification; download it again before installing.");

            _settingsHostService.Settings.ShowAfterUpdateTip = true;
            await _settingsHostService.SaveConfigAsync();
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = "/silent",
                UseShellExecute = true,
                Verb = "runas"
            }) ?? throw new IOException("Windows did not start the verified update installer.");
            Application.Current.Shutdown();
            lock (_downloadLock)
            {
                _verifiedInstallerDigest = null;
                _verifiedInstallerTag = null;
            }
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            _logger.LogInformation("The user cancelled update installer elevation. Tag={Tag}", NewVersionInfo.TagName);
        }
        catch (Exception ex)
        {
            lock (_downloadLock)
            {
                _verifiedInstallerDigest = null;
                _verifiedInstallerTag = null;
            }
            CleanupDownloadedUpdateFiles();
            _logger.LogError(ex, "Verified application update could not be started. Tag={Tag}", NewVersionInfo.TagName);
            await MessageBoxHelper.ShowErrorAsync(
                $"{I18nHelper.GetLocalizedString(AppI18nDictionaries.Settings, "DownloadFails")}: {ex.Message}");
        }
    }

    private static void ValidateDownloadedInstaller(
        string installerPath,
        string expectedHash,
        long expectedSize)
    {
        if (expectedSize > 0 && new FileInfo(installerPath).Length != expectedSize)
            throw new InvalidDataException("The downloaded installer size does not match the release asset.");
        var actualHash = ComputeFileSha256(installerPath);
        if (!string.Equals(expectedHash, actualHash, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(I18nHelper.GetLocalizedString(AppI18nDictionaries.Settings, "AppUpdateSha256Mismatch"));
        }
    }

    private static string ComputeFileSha256(string filePath)
    {
        using var stream = File.OpenRead(filePath);
        var hashBytes = SHA256.HashData(stream);
        return Convert.ToHexString(hashBytes).ToLowerInvariant();
    }


    private void CleanupResidualUpdateFile(string fileName)
    {
        CleanupFileIfExists(Path.Combine(Path.GetTempPath(), fileName));
    }

    private void CleanupDownloadedUpdateFiles()
    {
        CleanupResidualUpdateFile(InstallerFileName);
        CleanupResidualUpdateFile(InstallerSha256FileName);
    }

    private static string GetUpdateSourceDirectory(string releaseTag)
    {
        var identity = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(releaseTag))).ToLowerInvariant();
        return Path.Combine(Path.GetTempPath(), "neo-bpsys-update", "partials", identity);
    }

    private void DiscardUpdateAttemptFiles(string installerPath, string sha256Path)
    {
        foreach (var path in new[]
                 {
                     installerPath, installerPath + ".download.part", installerPath + ".download.json",
                     sha256Path, sha256Path + ".download.part", sha256Path + ".download.json"
                 })
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to discard invalid application update asset cache. FileName={FileName}", Path.GetFileName(path));
            }
        }
    }

    private static void CleanupFileIfExists(string filePath)
    {
        if (!File.Exists(filePath))
        {
            return;
        }

        try
        {
            File.Delete(filePath);
        }
        catch (Exception ex)
        {
            _ = MessageBoxHelper.ShowErrorAsync(ex.Message,
                I18nHelper.GetLocalizedString(AppI18nDictionaries.Settings, "ErrorWhenCleanUpResidualUpdateFiles"));
        }
    }
}
