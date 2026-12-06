using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Net;
using System.Net.Sockets;
using System.Security;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using neo_bpsys_wpf.Core;
using neo_bpsys_wpf.Core.Abstractions.Services;
using neo_bpsys_wpf.Core.Models.SmartBpModule;
using neo_bpsys_wpf.Helpers;
using neo_bpsys_wpf.Services;

namespace neo_bpsys_wpf.Services.SmartBpModule;

/// <summary>SmartBP 当前发布 tag 的 Manifest 与压缩包来源协调器。</summary>
public sealed class SmartBpReleaseAssetCoordinator
{
    private const string ManifestName = "SmartBpModuleManifest.json";
    private const string CacheMarkerName = ".smartbp-release-cache";
    private static readonly TimeSpan ManifestCacheDuration = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan ManifestTimeout = TimeSpan.FromSeconds(6);
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ISettingsHostService _settings;
    private readonly IFileDownloadService _downloads;
    private readonly ILogger<SmartBpReleaseAssetCoordinator> _logger;
    private readonly Func<string> _cultureName;
    private readonly SemaphoreSlim _manifestGate = new(1, 1);
    private readonly SemaphoreSlim _archiveCacheGate = new(1, 1);
    private readonly ConcurrentDictionary<string, SmartBpModuleManifest> _manifestCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _manifestCacheExpiry = new(StringComparer.Ordinal);

    /// <summary>初始化发布资产协调器。</summary>
    /// <param name="httpClientFactory">提供短超时 HTTP 客户端。</param>
    /// <param name="settings">包含语言和用户镜像设置的宿主设置服务。</param>
    /// <param name="downloads">统一文件下载服务。</param>
    /// <param name="logger">协调器日志记录器。</param>
    /// <param name="cultureName">可选的语言名提供器；未提供时读取应用设置中的文化。</param>
    public SmartBpReleaseAssetCoordinator(
        IHttpClientFactory httpClientFactory,
        ISettingsHostService settings,
        IFileDownloadService downloads,
        ILogger<SmartBpReleaseAssetCoordinator> logger,
        Func<string>? cultureName = null)
    {
        _httpClientFactory = httpClientFactory;
        _settings = settings;
        _downloads = downloads;
        _logger = logger;
        _cultureName = cultureName ?? (() => _settings.Settings.CultureInfo.Name);
    }

    /// <summary>获取当前应用 tag 的有效发布清单；请求并发合并，成功结果短暂缓存。</summary>
    /// <param name="tag">当前应用版本 tag。</param>
    /// <param name="cancellationToken">整个清单获取流程的取消令牌。</param>
    /// <param name="setSource">可选的来源状态回调。</param>
    /// <param name="setPhase">可选的阶段状态回调。</param>
    /// <returns>有效清单及来源标识；所有公开来源失败时返回 <see langword="null"/>。</returns>
    /// <exception cref="OperationCanceledException">请求被取消。</exception>
    public async Task<(SmartBpModuleManifest? Manifest, string Source)> FetchManifestAsync(
        string tag,
        CancellationToken cancellationToken,
        Action<string>? setSource = null,
        Action<string>? setPhase = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tag);
        await _manifestGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_manifestCache.TryGetValue(tag, out var cached) &&
                _manifestCacheExpiry.TryGetValue(tag, out var expires) && expires > DateTimeOffset.UtcNow)
                return (cached, "manifest cache");

            foreach (var source in BuildManifestSources(tag))
            {
                cancellationToken.ThrowIfCancellationRequested();
                setSource?.Invoke(source.Label);
                setPhase?.Invoke("SmartBpModuleDownloadPhaseManifest");
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    timeout.CancelAfter(ManifestTimeout);
                    using var client = _httpClientFactory.CreateClient("SmartBpReleaseAssets");
                    client.DefaultRequestHeaders.UserAgent.ParseAdd(AppConstants.AppName);
                    using var response = await client.GetAsync(source.Url, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                    if (!response.IsSuccessStatusCode)
                    {
                        _logger.LogWarning("SmartBP manifest source failed. Tag={Tag}, Source={Source}, HttpStatus={Status}", tag, source.Label, (int)response.StatusCode);
                        continue;
                    }

                    var bytes = await ReadBoundedContentAsync(response.Content, SmartBpModuleConstants.MaxManifestBytes, timeout.Token).ConfigureAwait(false);
                    var manifest = DeserializeAndValidateManifest(bytes, tag);
                    if (manifest is null)
                    {
                        _logger.LogWarning("SmartBP manifest did not satisfy the release contract. Tag={Tag}, Source={Source}", tag, source.Label);
                        continue;
                    }

                    _manifestCache[tag] = manifest;
                    _manifestCacheExpiry[tag] = DateTimeOffset.UtcNow.Add(ManifestCacheDuration);
                    _logger.LogInformation("SmartBP release manifest loaded. Tag={Tag}, Source={Source}, ModuleVersion={ModuleVersion}", tag, source.Label, manifest.ModuleVersion);
                    return (manifest, source.Label);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning("SmartBP manifest source failed. Tag={Tag}, Source={Source}, ErrorType={ErrorType}", tag, source.Label, ex.GetType().Name);
                }
            }

            return (null, string.Empty);
        }
        finally
        {
            _manifestGate.Release();
        }
    }

    /// <summary>在 GitCode 与 GitHub 公开来源失败后读取现有 Workers 清单兜底。</summary>
    /// <param name="tag">当前应用版本 tag。</param>
    /// <param name="cancellationToken">请求取消令牌。</param>
    /// <returns>校验通过的清单；服务不可用或内容无效时返回 <see langword="null"/>。</returns>
    public async Task<SmartBpModuleManifest?> FetchWorkersFallbackManifestAsync(string tag, CancellationToken cancellationToken)
    {
        await _manifestGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_manifestCache.TryGetValue(tag, out var cached) &&
                _manifestCacheExpiry.TryGetValue(tag, out var expires) && expires > DateTimeOffset.UtcNow)
                return cached;

            var fallback = "https://smartbp-module-manifest.plfjy.top/?tag=" + Uri.EscapeDataString(tag);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(ManifestTimeout);
            try
            {
                using var client = _httpClientFactory.CreateClient("SmartBpReleaseAssets");
                client.DefaultRequestHeaders.UserAgent.ParseAdd(AppConstants.AppName);
                using var response = await client.GetAsync(fallback, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    _logger.LogWarning("SmartBP Workers manifest fallback failed. Tag={Tag}, HttpStatus={Status}", tag, (int)response.StatusCode);
                    return null;
                }
                var bytes = await ReadBoundedContentAsync(response.Content, SmartBpModuleConstants.MaxManifestBytes, timeout.Token).ConfigureAwait(false);
                var manifest = ValidateManifest(bytes, tag);
                if (manifest is null)
                    _logger.LogWarning("SmartBP Workers manifest fallback returned an invalid release contract. Tag={Tag}", tag);
                else
                {
                    _manifestCache[tag] = manifest;
                    _manifestCacheExpiry[tag] = DateTimeOffset.UtcNow.Add(ManifestCacheDuration);
                }
                return manifest;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                _logger.LogWarning("SmartBP Workers manifest fallback failed. Tag={Tag}, ErrorType={ErrorType}", tag, ex.GetType().Name);
                return null;
            }
        }
        finally
        {
            _manifestGate.Release();
        }
    }

    /// <summary>按当前发布契约校验 Manifest 原始 JSON 字节。</summary>
    /// <param name="bytes">Manifest JSON 内容。</param>
    /// <param name="tag">当前应用版本 tag。</param>
    /// <returns>内容有效时返回反序列化清单。</returns>
    public SmartBpModuleManifest? ValidateManifest(byte[] bytes, string tag) => DeserializeAndValidateManifest(bytes, tag);

    /// <summary>下载、校验并缓存当前 tag 的模块归档，按语言和来源失败情况自动切换来源。</summary>
    /// <param name="manifest">已验证的发布清单。</param>
    /// <param name="tag">当前应用版本 tag。</param>
    /// <param name="targetRoot">最终模块目录，用于在同一卷创建缓存。</param>
    /// <param name="operationId">当前生命周期操作标识。</param>
    /// <param name="progress">底层下载进度报告器。</param>
    /// <param name="setActiveDownload">设置或清除当前可暂停、恢复、取消的下载。</param>
    /// <param name="setSource">更新当前活动来源标识。</param>
    /// <param name="setPhase">更新当前下载阶段。</param>
    /// <param name="cancellationToken">整个下载、重试、校验流程的取消令牌。</param>
    /// <returns>持有防替换只读句柄的已验证归档；全部来源失败时返回 <see langword="null"/>。</returns>
    /// <exception cref="InvalidDataException">发布清单中的归档身份无效。</exception>
    /// <exception cref="OperationCanceledException">下载或校验被取消。</exception>
    public async Task<SmartBpVerifiedArchive?> DownloadArchiveAsync(
        SmartBpModuleManifest manifest,
        string tag,
        string targetRoot,
        string operationId,
        IProgress<FileDownloadProgress>? progress,
        Action<IFileDownloadOperation?> setActiveDownload,
        Action<string> setSource,
        Action<string> setPhase,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        var asset = manifest.Asset;
        if (!IsValidAsset(asset))
            throw new InvalidDataException("The SmartBP release manifest contains an invalid archive identity.");

        cancellationToken.ThrowIfCancellationRequested();
        var workingRoot = EnsureCacheRoot(targetRoot);
        await _archiveCacheGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
        var assetIdentity = GetAssetIdentity(tag, asset);
        cancellationToken.ThrowIfCancellationRequested();
        var verifiedDirectory = Path.Combine(workingRoot, "verified");
        var partialDirectory = Path.Combine(workingRoot, "partials");
        Directory.CreateDirectory(verifiedDirectory);
        Directory.CreateDirectory(partialDirectory);
        EnsurePathHasNoReparsePoints(verifiedDirectory);
        EnsurePathHasNoReparsePoints(partialDirectory);
        PruneCache(verifiedDirectory, partialDirectory, assetIdentity);
        var verifiedPath = Path.Combine(verifiedDirectory, $"{assetIdentity}-{Path.GetFileName(asset.Name)}");
        var cached = await TryOpenVerifiedArchiveAsync(verifiedPath, workingRoot, asset, "verified cache", reusedCache: true, cancellationToken).ConfigureAwait(false);
        if (cached.Archive is not null)
        {
            _logger.LogInformation("Reusing verified SmartBP archive cache. OperationId={OperationId}, Size={Size}, Sha256={Sha256}", operationId, asset.Size, asset.Sha256);
            return cached.Archive;
        }
        if (File.Exists(verifiedPath))
            File.Delete(verifiedPath);

        // A valid cache has already satisfied the download requirement. Only reserve
        // download space after cache validation so an existing archive remains reusable.
        EnsureTargetVolumeSpace(Path.GetDirectoryName(Path.GetFullPath(targetRoot))!, asset.Size, 2);

        foreach (var source in BuildArchiveSources(tag, asset.Name))
        {
            cancellationToken.ThrowIfCancellationRequested();
            setSource(source.Label);
            var sourceKey = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(source.Url))).ToLowerInvariant()[..16];
            var sourceDirectory = Path.Combine(partialDirectory, sourceKey, assetIdentity);
            Directory.CreateDirectory(sourceDirectory);
            EnsurePathHasNoReparsePoints(sourceDirectory);
            for (var attempt = 0; attempt < 3; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var parallel = attempt == 0;
                var configurationDirectory = Path.Combine(sourceDirectory, parallel ? "parallel-4" : "serial-1");
                Directory.CreateDirectory(configurationDirectory);
                EnsurePathHasNoReparsePoints(configurationDirectory);
                var partialPath = Path.Combine(configurationDirectory, Path.GetFileName(asset.Name));
                setPhase(attempt == 0 ? "SmartBpModuleDownloadPhaseDownload" : "SmartBpModuleDownloadPhaseRetry");
                try
                {
                    var download = _downloads.CreateDownload(new FileDownloadRequest(new Uri(source.Url), partialPath)
                    {
                        UserAgent = AppConstants.AppName,
                        RequestTimeout = TimeSpan.FromMinutes(4),
                        MaxRetries = 1,
                        ParallelDownload = parallel,
                        ParallelCount = parallel ? 4 : 1,
                        ChunkCount = parallel ? 4 : 1
                    });
                    setActiveDownload(download);
                    if (progress is not null)
                        download.StateChanged += (_, _) => progress.Report(download.Progress);
                    _logger.LogInformation("SmartBP archive download started. OperationId={OperationId}, Tag={Tag}, Source={Source}, Attempt={Attempt}, Parallel={Parallel}, Resuming={Resuming}, ExpectedSize={Size}", operationId, tag, source.Label, attempt + 1, parallel, File.Exists(partialPath + ".download.part"), asset.Size);
                    await download.StartAsync(cancellationToken).ConfigureAwait(false);
                    setActiveDownload(null);

                    var actual = new FileInfo(partialPath).Length;
                    if (actual != asset.Size)
                    {
                        _logger.LogWarning("SmartBP archive verification failed. OperationId={OperationId}, Source={Source}, ExpectedSize={ExpectedSize}, ActualSize={ActualSize}, Sha256Matched={Sha256Matched}", operationId, source.Label, asset.Size, actual, false);
                        DeletePartialIdentity(partialPath);
                        if (parallel && attempt < 2)
                        {
                            await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken).ConfigureAwait(false);
                            continue;
                        }
                        break;
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    File.Move(partialPath, verifiedPath, overwrite: true);
                    var check = await TryOpenVerifiedArchiveAsync(verifiedPath, workingRoot, asset, source.Label, reusedCache: false, cancellationToken).ConfigureAwait(false);
                    if (check.Archive is null)
                    {
                        _logger.LogWarning("SmartBP archive verification failed. OperationId={OperationId}, Source={Source}, ExpectedSize={ExpectedSize}, ActualSize={ActualSize}, Sha256Matched={Sha256Matched}", operationId, source.Label, asset.Size, check.ActualSize, string.Equals(check.ActualSha256, asset.Sha256, StringComparison.OrdinalIgnoreCase));
                        File.Delete(verifiedPath);
                        if (parallel && attempt < 2)
                        {
                            await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken).ConfigureAwait(false);
                            continue;
                        }
                        break;
                    }
                    setSource("verified cache");
                    _logger.LogInformation("SmartBP archive verified. OperationId={OperationId}, Source={Source}, Size={Size}, Sha256={Sha256}", operationId, source.Label, check.ActualSize, check.ActualSha256);
                    return check.Archive;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    setActiveDownload(null);
                    throw;
                }
                catch (Exception ex)
                {
                    setActiveDownload(null);
                    if (IsLocalFileSystemFailure(ex))
                    {
                        _logger.LogError(ex, "SmartBP archive download stopped after a local file-system failure. OperationId={OperationId}, Source={Source}, Attempt={Attempt}", operationId, source.Label, attempt + 1);
                        throw;
                    }
                    var statusCode = ex is HttpRequestException requestException && requestException.StatusCode is { } status
                        ? (int?)status
                        : null;
                    _logger.LogWarning("SmartBP archive attempt failed. OperationId={OperationId}, Source={Source}, Attempt={Attempt}, Parallel={Parallel}, HttpStatus={HttpStatus}, ErrorType={ErrorType}", operationId, source.Label, attempt + 1, parallel, statusCode, ex.GetType().Name);
                    if (statusCode is > 0 and < 500 and not (408 or 429))
                        break;
                    if (attempt < 2)
                        await Task.Delay(TimeSpan.FromMilliseconds(500 * (1 << attempt)), cancellationToken).ConfigureAwait(false);
                }
            }
        }

        return null;
        }
        finally
        {
            _archiveCacheGate.Release();
        }
    }

    /// <summary>Moves an offline installer archive into the target volume's verified cache.</summary>
    /// <param name="archivePath">Temporary archive extracted by the installer.</param>
    /// <param name="manifest">Publisher-verified SmartBP release manifest.</param>
    /// <param name="tag">Release tag used to identify the archive cache entry.</param>
    /// <param name="targetRoot">Selected module installation directory.</param>
    /// <param name="cancellationToken">Cancellation token for the copy and verification.</param>
    /// <returns>A read-leased archive in the target volume cache.</returns>
    /// <exception cref="InvalidDataException">The archive does not match the manifest size and SHA-256.</exception>
    /// <exception cref="IOException">The target volume lacks space or its cache is unsafe.</exception>
    public async Task<SmartBpVerifiedArchive> StageVerifiedOfflineArchiveAsync(
        string archivePath,
        SmartBpModuleManifest manifest,
        string tag,
        string targetRoot,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        var asset = manifest.Asset;
        if (!IsValidAsset(asset))
            throw new InvalidDataException("The SmartBP manifest contains an invalid archive identity.");

        cancellationToken.ThrowIfCancellationRequested();
        var workingRoot = EnsureCacheRoot(targetRoot);
        await _archiveCacheGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var verifiedDirectory = Path.Combine(workingRoot, "verified");
            var partialDirectory = Path.Combine(workingRoot, "partials");
            Directory.CreateDirectory(verifiedDirectory);
            Directory.CreateDirectory(partialDirectory);
            EnsurePathHasNoReparsePoints(verifiedDirectory);
            EnsurePathHasNoReparsePoints(partialDirectory);

            var assetIdentity = GetAssetIdentity(tag, asset);
            PruneCache(verifiedDirectory, partialDirectory, assetIdentity);
            var verifiedPath = Path.Combine(verifiedDirectory, $"{assetIdentity}-{Path.GetFileName(asset.Name)}");
            var existing = await TryOpenVerifiedArchiveAsync(
                verifiedPath, workingRoot, asset, "offline verified cache", reusedCache: true, cancellationToken).ConfigureAwait(false);
            if (existing.Archive is not null)
            {
                return existing.Archive;
            }
            if (File.Exists(verifiedPath))
                File.Delete(verifiedPath);

            EnsureExtractionSpace(targetRoot, asset.Size, archiveAlreadyCached: false);
            var sourceInfo = new FileInfo(archivePath);
            if (!sourceInfo.Exists || sourceInfo.Length != asset.Size ||
                (File.GetAttributes(archivePath) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("The offline SmartBP archive is missing, has the wrong size, or is a reparse point.");
            var temporaryPath = Path.Combine(verifiedDirectory, $".{assetIdentity}-{Guid.NewGuid():N}.offline-partial");
            try
            {
                await using (var input = new FileStream(
                    archivePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024,
                    FileOptions.Asynchronous | FileOptions.SequentialScan))
                await using (var output = new FileStream(
                    temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 1024,
                    FileOptions.Asynchronous | FileOptions.SequentialScan))
                using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
                {
                    if (input.Length != asset.Size)
                        throw new InvalidDataException("The offline SmartBP archive size differs from the manifest.");
                    var buffer = new byte[1024 * 1024];
                    long length = 0;
                    while (true)
                    {
                        var read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                        if (read == 0) break;
                        length = checked(length + read);
                        hash.AppendData(buffer, 0, read);
                        await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    }
                    await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                    if (length != asset.Size || !string.Equals(
                            Convert.ToHexString(hash.GetHashAndReset()), asset.Sha256, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("The offline SmartBP archive changed or no longer matches the manifest size and SHA-256.");
                }

                cancellationToken.ThrowIfCancellationRequested();
                File.Move(temporaryPath, verifiedPath, overwrite: true);
                var verified = await TryOpenVerifiedArchiveAsync(
                    verifiedPath, workingRoot, asset, "offline installer", reusedCache: false, cancellationToken).ConfigureAwait(false);
                if (verified.Archive is null)
                    throw new InvalidDataException("The staged offline SmartBP archive failed its final size or SHA-256 check.");
                _logger.LogInformation("Staged offline SmartBP archive on the target volume. Size={Size}, Sha256={Sha256}",
                    verified.ActualSize, verified.ActualSha256);
                return verified.Archive;
            }
            finally
            {
                if (File.Exists(temporaryPath))
                    File.Delete(temporaryPath);
            }
        }
        finally
        {
            _archiveCacheGate.Release();
        }
    }

    private static string GetAssetIdentity(string tag, SmartBpModuleAsset asset) =>
        Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            $"{tag}\n{asset.Name}\n{asset.Size}\n{asset.Sha256.ToUpperInvariant()}"))).ToLowerInvariant();

    // The offline source belongs to its caller. Full Installer removes its marked
    // private staging directory only after the entire transaction succeeds.

    private void PruneCache(string verifiedDirectory, string partialDirectory, string currentAssetIdentity)
    {
        const int maxVerifiedEntries = 3;
        const int maxPartialIdentitiesPerSource = 3;

        try
        {
            var verifiedFiles = Directory.EnumerateFiles(verifiedDirectory, "*", SearchOption.TopDirectoryOnly)
                .Where(path => IsVerifiedCacheFileName(Path.GetFileName(path)))
                .Select(path => new FileInfo(path))
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .ToArray();
            var currentFile = verifiedFiles.FirstOrDefault(file =>
                file.Name.StartsWith(currentAssetIdentity + "-", StringComparison.OrdinalIgnoreCase));
            var retained = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            retained.Add(currentFile?.FullName ?? Path.Combine(verifiedDirectory, $"{currentAssetIdentity}-SmartBpModule.7z"));
            foreach (var file in verifiedFiles)
            {
                if (retained.Count >= maxVerifiedEntries) break;
                retained.Add(file.FullName);
            }

            foreach (var file in verifiedFiles)
            {
                if (retained.Contains(file.FullName)) continue;
                try
                {
                    if ((File.GetAttributes(file.FullName) & FileAttributes.ReparsePoint) != 0) continue;
                    // On Windows, an archive lease opened with FileShare.Read prevents
                    // deletion here, so an active install transaction keeps its file.
                    File.Delete(file.FullName);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogDebug(ex, "Could not prune a SmartBP verified archive still in use. Path={Path}", file.FullName);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not inspect the SmartBP verified archive cache. Directory={Directory}", verifiedDirectory);
        }

        try
        {
            foreach (var sourceDirectory in Directory.EnumerateDirectories(partialDirectory, "*", SearchOption.TopDirectoryOnly))
            {
                if ((File.GetAttributes(sourceDirectory) & FileAttributes.ReparsePoint) != 0) continue;
                var identities = Directory.EnumerateDirectories(sourceDirectory, "*", SearchOption.TopDirectoryOnly)
                    .Where(path => (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0)
                    .OrderByDescending(Directory.GetLastWriteTimeUtc)
                    .ToArray();
                var currentIdentityDirectory = identities.FirstOrDefault(path =>
                    string.Equals(Path.GetFileName(path), currentAssetIdentity, StringComparison.OrdinalIgnoreCase));
                var retained = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                retained.Add(currentIdentityDirectory ?? Path.Combine(sourceDirectory, currentAssetIdentity));
                foreach (var identityDirectory in identities)
                {
                    if (retained.Count >= maxPartialIdentitiesPerSource) break;
                    retained.Add(identityDirectory);
                }

                foreach (var identityDirectory in identities)
                {
                    if (retained.Contains(identityDirectory)) continue;
                    try
                    {
                        if (ContainsReparsePoint(identityDirectory) || HasLockedPartial(identityDirectory)) continue;
                        Directory.Delete(identityDirectory, recursive: true);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        _logger.LogDebug(ex, "Could not prune an obsolete SmartBP partial download. Directory={Directory}", identityDirectory);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not inspect SmartBP partial download cache. Directory={Directory}", partialDirectory);
        }
    }

    private static bool IsVerifiedCacheFileName(string fileName) =>
        fileName.Length > 65 && fileName[64] == '-' && fileName[..64].All(Uri.IsHexDigit);

    private static bool ContainsReparsePoint(string root)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(pending.Pop()))
            {
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0) return true;
                if ((attributes & FileAttributes.Directory) != 0) pending.Push(entry);
            }
        }
        return false;
    }

    private static bool HasLockedPartial(string root)
    {
        foreach (var partialPath in Directory.EnumerateFiles(root, "*.download.part", SearchOption.AllDirectories))
        {
            using var stream = new FileStream(partialPath, FileMode.Open, FileAccess.Read, FileShare.None);
        }
        return false;
    }

    /// <summary>为当前目标创建带所有权标记的同卷 SmartBP 下载与解压工作目录。</summary>
    /// <param name="targetRoot">模块安装目标。</param>
    /// <returns>受管理的工作目录。</returns>
    public string EnsureCacheRoot(string targetRoot)
    {
        var target = Path.GetFullPath(targetRoot);
        var parent = Path.GetDirectoryName(target) ?? throw new IOException("The SmartBP target has no parent directory.");
        Directory.CreateDirectory(parent);
        EnsurePathHasNoReparsePoints(parent);
        var targetKey = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(target.ToUpperInvariant()))).ToLowerInvariant()[..20];
        var root = Path.Combine(parent, $".{Path.GetFileName(target)}.smartbp-{targetKey}");
        if (Directory.Exists(root))
        {
            EnsurePathHasNoReparsePoints(root);
            var marker = Path.Combine(root, CacheMarkerName);
            if (File.Exists(marker) && (File.GetAttributes(marker) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("The SmartBP release cache marker is a reparse point.");
            if (!File.Exists(marker) || !string.Equals(File.ReadAllText(marker), $"SmartBpReleaseCache=v1\nTarget={target}", StringComparison.Ordinal))
                throw new IOException("The SmartBP release cache already exists but is not owned by this target.");
        }
        else
        {
            Directory.CreateDirectory(root);
            File.WriteAllText(Path.Combine(root, CacheMarkerName), $"SmartBpReleaseCache=v1\nTarget={target}");
        }
        return root;
    }

    private IEnumerable<(string Label, string Url)> BuildManifestSources(string tag)
    {
        var simplified = IsSimplifiedChinese(_cultureName());
        var gitCode = ReleaseAssetUrlBuilder.GitCode(tag, ManifestName);
        var gitHub = ReleaseAssetUrlBuilder.GitHub(tag, ManifestName);
        if (simplified)
        {
            yield return ("GitCode", gitCode);
            foreach (var source in GetProxySources(gitHub)) yield return source;
            yield return ("GitHub", gitHub);
        }
        else
        {
            yield return ("GitHub", gitHub);
            yield return ("GitCode", gitCode);
            foreach (var source in GetProxySources(gitHub)) yield return source;
        }
    }

    private IEnumerable<(string Label, string Url)> BuildArchiveSources(string tag, string fileName)
    {
        var simplified = IsSimplifiedChinese(_cultureName());
        var gitCode = ReleaseAssetUrlBuilder.GitCode(tag, fileName);
        var gitHub = ReleaseAssetUrlBuilder.GitHub(tag, fileName);
        var proxies = GetProxySources(gitHub).ToArray();
        if (simplified)
        {
            yield return ("GitCode", gitCode);
            foreach (var source in proxies) yield return source;
            yield return ("GitHub", gitHub);
        }
        else
        {
            yield return ("GitHub", gitHub);
            yield return ("GitCode", gitCode);
            foreach (var source in proxies) yield return source;
        }
    }

    private IEnumerable<(string Label, string Url)> GetProxySources(string githubUrl)
    {
        var usedUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var configured = _settings.Settings.GhProxyMirror;
        if (TryBuildProxyUrl(configured, githubUrl, out var configuredUrl) && usedUrls.Add(configuredUrl))
            yield return ("user GitHub proxy", configuredUrl);
        foreach (var mirror in DownloadMirrorPresets.GhProxyMirrorList)
        {
            if (!TryBuildProxyUrl(mirror, githubUrl, out var proxyUrl) || !usedUrls.Add(proxyUrl)) continue;
            yield return ($"preset GitHub proxy ({new Uri(proxyUrl).Host})", proxyUrl);
        }
    }

    private static bool TryBuildProxyUrl(string? mirror, string originalUrl, out string proxyUrl)
    {
        proxyUrl = string.Empty;
        if (string.IsNullOrWhiteSpace(mirror) || !Uri.TryCreate(mirror, UriKind.Absolute, out var mirrorUri) ||
            mirrorUri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(mirrorUri.UserInfo) ||
            !string.IsNullOrEmpty(mirrorUri.Query) || !string.IsNullOrEmpty(mirrorUri.Fragment))
            return false;
        var baseUri = mirror.TrimEnd('/') + "/";
        proxyUrl = baseUri + originalUrl;
        return true;
    }

    private static bool IsSimplifiedChinese(string cultureName) => cultureName.Equals("zh-CN", StringComparison.OrdinalIgnoreCase) ||
        cultureName.Equals("zh-Hans", StringComparison.OrdinalIgnoreCase) ||
        cultureName.StartsWith("zh-Hans-", StringComparison.OrdinalIgnoreCase) ||
        cultureName.Equals("zh-CHS", StringComparison.OrdinalIgnoreCase) ||
        cultureName.Equals("zh-SG", StringComparison.OrdinalIgnoreCase) ||
        cultureName.Equals("zh-MY", StringComparison.OrdinalIgnoreCase);

    private static bool IsValidAsset(SmartBpModuleAsset asset) =>
        string.Equals(asset.Name, "SmartBpModule.7z", StringComparison.Ordinal) && Path.GetFileName(asset.Name) == asset.Name &&
        asset.Size > 0 && asset.Sha256 is { Length: 64 } && asset.Sha256.All(Uri.IsHexDigit);

    private static bool IsCurrentAppVersionAllowed(string requirement)
    {
        if (string.IsNullOrWhiteSpace(requirement)) return false;
        var currentText = AppConstants.AppVersion.Split('+')[0].Split('-')[0];
        if (currentText.StartsWith('v') || currentText.StartsWith('V'))
            currentText = currentText[1..];
        if (!Version.TryParse(currentText, out var current)) return false;
        var trimmed = requirement.Trim();
        var operatorText = trimmed.StartsWith(">=", StringComparison.Ordinal) ? ">=" :
            trimmed.StartsWith("<=", StringComparison.Ordinal) ? "<=" :
            trimmed.StartsWith('>') ? ">" : trimmed.StartsWith('<') ? "<" :
            trimmed.StartsWith('=') ? "=" : string.Empty;
        var versionText = operatorText.Length == 0 ? trimmed : trimmed[operatorText.Length..].Trim();
        if (!Version.TryParse(versionText, out var required)) return false;
        var comparison = current.CompareTo(required);
        return operatorText switch
        {
            ">=" => comparison >= 0,
            ">" => comparison > 0,
            "<=" => comparison <= 0,
            "<" => comparison < 0,
            _ => comparison == 0
        };
    }

    private static SmartBpModuleManifest? DeserializeAndValidateManifest(byte[] bytes, string tag)
    {
        using var document = JsonDocument.Parse(bytes);
        var root = document.RootElement;
        string[] required = ["ComponentId", "ModuleVersion", "RuntimeAbiVersion", "Rid", "EntryAssembly", "EntryType", "RequiredAppVersion", "Asset"];
        if (required.Any(name => !TryGetPropertyIgnoreCase(root, name, out _)) ||
            !TryGetPropertyIgnoreCase(root, "Asset", out var assetElement) ||
            !TryGetPropertyIgnoreCase(assetElement, "Name", out _) ||
            !TryGetPropertyIgnoreCase(assetElement, "Url", out _) ||
            !TryGetPropertyIgnoreCase(assetElement, "Size", out _) ||
            !TryGetPropertyIgnoreCase(assetElement, "Sha256", out _))
            return null;

        var manifest = JsonSerializer.Deserialize<SmartBpModuleManifest>(bytes, JsonOptions);
        if (manifest is null || manifest.Asset is null || manifest.ComponentId != SmartBpModuleConstants.ComponentId ||
            !Version.TryParse(manifest.ModuleVersion, out _) || manifest.RuntimeAbiVersion != SmartBpModuleConstants.RuntimeAbiVersion ||
            manifest.Rid != SmartBpModuleConstants.Rid || manifest.EntryAssembly != SmartBpModuleConstants.EntryAssemblyName ||
            manifest.EntryType != "neo_bpsys_wpf.SmartBp.Module.SmartBpModuleEntryPoint" ||
            !IsCurrentAppVersionAllowed(manifest.RequiredAppVersion) ||
            !IsValidAsset(manifest.Asset))
            return null;

        var expected = ReleaseAssetUrlBuilder.GitHub(tag, manifest.Asset.Name);
        var supplied = manifest.Asset.Url.Replace("{tag}", tag, StringComparison.OrdinalIgnoreCase);
        if (!ReleaseAssetUrlBuilder.IsSameReleaseAsset(supplied, expected))
            return null;
        return manifest;
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement element, string name, out JsonElement value)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private static async Task<byte[]> ReadBoundedContentAsync(HttpContent content, int maximumBytes, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is long length && length > maximumBytes)
            throw new InvalidDataException("The SmartBP manifest exceeds its size limit.");
        await using var input = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var output = new MemoryStream();
        var buffer = new byte[16 * 1024];
        while (true)
        {
            var read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            if (output.Length + read > maximumBytes) throw new InvalidDataException("The SmartBP manifest exceeds its size limit.");
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }
        return output.ToArray();
    }

    private static async Task<ArchiveCheck> TryOpenVerifiedArchiveAsync(
        string path,
        string workingRoot,
        SmartBpModuleAsset asset,
        string source,
        bool reusedCache,
        CancellationToken token)
    {
        if (!File.Exists(path)) return new ArchiveCheck(null, 0, string.Empty);
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("The verified SmartBP archive cache entry is a reparse point.");

        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        try
        {
            var actualSize = stream.Length;
            if (actualSize != asset.Size)
            {
                stream.Dispose();
                return new ArchiveCheck(null, actualSize, string.Empty);
            }

            var actualSha256 = await ComputeSha256Async(stream, token).ConfigureAwait(false);
            if (!string.Equals(actualSha256, asset.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                stream.Dispose();
                return new ArchiveCheck(null, actualSize, actualSha256);
            }

            stream.Position = 0;
            return new ArchiveCheck(
                new SmartBpVerifiedArchive(path, workingRoot, source, actualSize, actualSha256, reusedCache, stream),
                actualSize,
                actualSha256);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private static async Task<string> ComputeSha256Async(Stream stream, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[1024 * 1024];
        int read;
        while ((read = await stream.ReadAsync(buffer, token).ConfigureAwait(false)) > 0) hash.AppendData(buffer, 0, read);
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static bool IsLocalFileSystemFailure(Exception exception)
    {
        if (exception is AggregateException aggregate)
            return aggregate.Flatten().InnerExceptions.Any(IsLocalFileSystemFailure);
        if (exception is HttpRequestException or WebException or SocketException or TimeoutException or TaskCanceledException)
            return false;
        if (exception is UnauthorizedAccessException or SecurityException or DriveNotFoundException or DirectoryNotFoundException or FileNotFoundException or PathTooLongException)
            return true;
        if (exception is IOException ioException)
        {
            var win32Code = ioException.HResult & 0xffff;
            return win32Code is 2 or 3 or 5 or 15 or 19 or 21 or 32 or 39 or 112 or 1117 or 1120;
        }
        return exception.InnerException is not null && IsLocalFileSystemFailure(exception.InnerException);
    }

    private readonly record struct ArchiveCheck(SmartBpVerifiedArchive? Archive, long ActualSize, string ActualSha256);

    private static void EnsureTargetVolumeSpace(string targetParent, long archiveSize, int copies)
    {
        var drive = new DriveInfo(Path.GetPathRoot(targetParent)!);
        var required = checked(archiveSize * copies + 256L * 1024 * 1024);
        if (drive.AvailableFreeSpace < required)
            throw new IOException($"Insufficient free space on target volume {drive.Name}. Required about {required} bytes; available {drive.AvailableFreeSpace} bytes.");
    }

    /// <summary>在开始解压前按同卷缓存、候选目录与事务副本估算剩余空间。</summary>
    /// <param name="targetRoot">模块安装目标。</param>
    /// <param name="archiveSize">已验证归档的字节数。</param>
    public void EnsureExtractionSpace(string targetRoot, long archiveSize, bool archiveAlreadyCached = false)
    {
        var target = Path.GetFullPath(targetRoot);
        var parent = Path.GetDirectoryName(target)!;
        EnsurePathHasNoReparsePoints(parent);
        var drive = new DriveInfo(Path.GetPathRoot(parent)!);
        long currentSize = Directory.Exists(target) ? GetDirectorySize(target) : 0;
        var additionalArchiveCopies = archiveAlreadyCached ? 4 : 5;
        var required = checked(archiveSize * additionalArchiveCopies + currentSize + 256L * 1024 * 1024);
        if (drive.AvailableFreeSpace < required)
            throw new IOException($"Insufficient free space on target volume {drive.Name} before SmartBP extraction. Required about {required} bytes; available {drive.AvailableFreeSpace} bytes.");
    }

    private static long GetDirectorySize(string root)
    {
        long total = 0;
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(pending.Pop()))
            {
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("The SmartBP installation target contains a reparse point.");
                if ((attributes & FileAttributes.Directory) != 0)
                    pending.Push(entry);
                else
                    total = checked(total + new FileInfo(entry).Length);
            }
        }
        return total;
    }

    private static void DeletePartialIdentity(string filePath)
    {
        foreach (var path in new[] { filePath, filePath + ".download.part", filePath + ".download.json" })
            if (File.Exists(path)) File.Delete(path);
    }

    private static void EnsurePathHasNoReparsePoints(string path)
    {
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full)!;
        var current = root;
        foreach (var segment in full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            if (!Directory.Exists(current) && !File.Exists(current)) continue;
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"The SmartBP release cache path contains a reparse point: {current}");
        }
    }
}
