using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Net;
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
    /// <returns>已验证归档与工作缓存目录；全部来源失败时返回 <see langword="null"/>。</returns>
    /// <exception cref="InvalidDataException">发布清单中的归档身份无效。</exception>
    /// <exception cref="OperationCanceledException">下载或校验被取消。</exception>
    public async Task<(string ArchivePath, string WorkingRoot, string Source)?> DownloadArchiveAsync(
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
        var assetIdentity = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            $"{tag}\n{asset.Name}\n{asset.Size}\n{asset.Sha256.ToUpperInvariant()}"))).ToLowerInvariant();
        EnsureTargetVolumeSpace(Path.GetDirectoryName(Path.GetFullPath(targetRoot))!, asset.Size, 2);
        cancellationToken.ThrowIfCancellationRequested();
        var verifiedDirectory = Path.Combine(workingRoot, "verified");
        var partialDirectory = Path.Combine(workingRoot, "partials");
        Directory.CreateDirectory(verifiedDirectory);
        Directory.CreateDirectory(partialDirectory);
        EnsurePathHasNoReparsePoints(verifiedDirectory);
        EnsurePathHasNoReparsePoints(partialDirectory);
        var verifiedPath = Path.Combine(verifiedDirectory, $"{assetIdentity}-{Path.GetFileName(asset.Name)}");
        if (await IsVerifiedArchiveAsync(verifiedPath, asset, cancellationToken).ConfigureAwait(false))
        {
            _logger.LogInformation("Reusing verified SmartBP archive cache. OperationId={OperationId}, Size={Size}, Sha256={Sha256}", operationId, asset.Size, asset.Sha256);
            return (verifiedPath, workingRoot, "verified cache");
        }

        foreach (var source in BuildArchiveSources(tag, asset.Name))
        {
            cancellationToken.ThrowIfCancellationRequested();
            setSource(source.Label);
            var sourceKey = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(source.Url))).ToLowerInvariant()[..16];
            var sourceDirectory = Path.Combine(partialDirectory, sourceKey, assetIdentity);
            Directory.CreateDirectory(sourceDirectory);
            EnsurePathHasNoReparsePoints(sourceDirectory);
            var partialPath = Path.Combine(sourceDirectory, Path.GetFileName(asset.Name));
            for (var attempt = 0; attempt < 3; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var parallel = attempt == 0;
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
                    if (actual != asset.Size || !string.Equals(await ComputeSha256Async(partialPath, cancellationToken).ConfigureAwait(false), asset.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        _logger.LogWarning("SmartBP archive verification failed. OperationId={OperationId}, Source={Source}, ExpectedSize={ExpectedSize}, ActualSize={ActualSize}, Sha256Matched={Sha256Matched}", operationId, source.Label, asset.Size, actual, actual == asset.Size);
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
                    setSource("verified cache");
                    _logger.LogInformation("SmartBP archive verified. OperationId={OperationId}, Source={Source}, Size={Size}, Sha256={Sha256}", operationId, source.Label, actual, asset.Sha256);
                    return (verifiedPath, workingRoot, source.Label);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    setActiveDownload(null);
                    throw;
                }
                catch (Exception ex)
                {
                    setActiveDownload(null);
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
        if (!Uri.TryCreate(supplied, UriKind.Absolute, out var suppliedUri) ||
            !Uri.TryCreate(expected, UriKind.Absolute, out var expectedUri) ||
            !string.Equals(suppliedUri.Scheme, expectedUri.Scheme, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(suppliedUri.Host, expectedUri.Host, StringComparison.OrdinalIgnoreCase) ||
            suppliedUri.Port != expectedUri.Port ||
            !string.Equals(suppliedUri.AbsolutePath, expectedUri.AbsolutePath, StringComparison.Ordinal) ||
            !string.IsNullOrEmpty(suppliedUri.Query) || !string.IsNullOrEmpty(suppliedUri.Fragment) || !string.IsNullOrEmpty(suppliedUri.UserInfo))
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

    private static async Task<bool> IsVerifiedArchiveAsync(string path, SmartBpModuleAsset asset, CancellationToken token)
    {
        if (!File.Exists(path) || new FileInfo(path).Length != asset.Size) return false;
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("The verified SmartBP archive cache entry is a reparse point.");
        return string.Equals(await ComputeSha256Async(path, token).ConfigureAwait(false), asset.Sha256, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<string> ComputeSha256Async(string path, CancellationToken token)
    {
        await using var stream = File.OpenRead(path);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[1024 * 1024];
        int read;
        while ((read = await stream.ReadAsync(buffer, token).ConfigureAwait(false)) > 0) hash.AppendData(buffer, 0, read);
        return Convert.ToHexString(hash.GetHashAndReset());
    }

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
    public void EnsureExtractionSpace(string targetRoot, long archiveSize)
    {
        var target = Path.GetFullPath(targetRoot);
        var parent = Path.GetDirectoryName(target)!;
        EnsurePathHasNoReparsePoints(parent);
        var drive = new DriveInfo(Path.GetPathRoot(parent)!);
        long currentSize = Directory.Exists(target) ? GetDirectorySize(target) : 0;
        var required = checked(archiveSize * 5 + currentSize + 256L * 1024 * 1024);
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
