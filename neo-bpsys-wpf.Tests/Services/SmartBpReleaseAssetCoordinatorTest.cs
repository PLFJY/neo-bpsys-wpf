using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using neo_bpsys_wpf.Core;
using neo_bpsys_wpf.Core.Abstractions.Services;
using neo_bpsys_wpf.Core.Models;
using neo_bpsys_wpf.Core.Models.SmartBpModule;
using neo_bpsys_wpf.Helpers;
using neo_bpsys_wpf.Services;
using neo_bpsys_wpf.Services.SmartBpModule;
using Xunit;

namespace neo_bpsys_wpf.Tests.Services;

/// <summary>验证 SmartBP Release 来源路由、资产回退和缓存契约。</summary>
public sealed class SmartBpReleaseAssetCoordinatorTest
{
    private const string SignedManifestTag = "v3.2.6+test123";
    private const string SignedManifestJson = "{\"ComponentId\":\"SmartBpModule\",\"ModuleVersion\":\"26.12.6\",\"EntryAssembly\":\"neo-bpsys-wpf.SmartBp.Module.dll\",\"EntryType\":\"neo_bpsys_wpf.SmartBp.Module.SmartBpModuleEntryPoint\",\"RuntimeAbiVersion\":1,\"Rid\":\"win-x64\",\"RequiredAppVersion\":\">=3.0.0\",\"PackageVersions\":{},\"Asset\":{\"Name\":\"SmartBpModule.7z\",\"Url\":\"https://github.com/PLFJY/neo-bpsys-wpf/releases/download/v3.2.6%2Btest123/SmartBpModule.7z\",\"Size\":7,\"Sha256\":\"cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc\"},\"Integrity\":null}";
    private const string SignedManifestSignature = "UtdjExLVT2u7NnqrbHFh7q3GFqK3+7LsyMyEMOTYASrqMcP8CCP43djzwJCJ5w9ZeDX8qYwIRev2FGZOKYETDQ==";

    /// <summary>验证简体中文先请求 GitCode，并在 404 后使用用户配置镜像。</summary>
    [Fact]
    public async Task FetchManifestAsync_SimplifiedChineseTriesGitCodeThenConfiguredProxy()
    {
        var manifestBytes = Encoding.UTF8.GetBytes(SignedManifestJson);
        var requests = new List<Uri>();
        using var handler = new RecordingHandler(uri =>
        {
            requests.Add(uri);
            if (uri.Host == "user-proxy.example")
                return uri.AbsolutePath.EndsWith(".sig", StringComparison.OrdinalIgnoreCase)
                    ? TextResponse(SignedManifestSignature)
                    : JsonResponse(manifestBytes);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var coordinator = CreateCoordinator(handler, "zh-CN");

        var (manifest, source) = await coordinator.FetchManifestAsync(SignedManifestTag, CancellationToken.None);

        Assert.NotNull(manifest);
        Assert.Equal("user GitHub proxy", source);
        Assert.Equal("gitcode.com", requests[0].Host);
        Assert.Contains("/releases/download/", requests[0].AbsolutePath, StringComparison.Ordinal);
        Assert.Equal("user-proxy.example", requests[1].Host);
        Assert.Contains("%2B", requests[0].AbsoluteUri, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("user-proxy.example", requests[2].Host);
        Assert.EndsWith(".sig", requests[2].AbsolutePath, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(3, requests.Count);
    }

    /// <summary>验证用户镜像失败后继续尝试预设 GitHub 镜像。</summary>
    [Fact]
    public async Task FetchManifestAsync_ConfiguredProxyFailureUsesPresetProxy()
    {
        var manifestBytes = Encoding.UTF8.GetBytes(SignedManifestJson);
        var presetHost = new Uri(DownloadMirrorPresets.GhProxyMirrorList.First(mirror => !string.IsNullOrWhiteSpace(mirror))).Host;
        var requests = new List<Uri>();
        using var handler = new RecordingHandler(uri =>
        {
            requests.Add(uri);
            if (uri.Host != presetHost)
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            return uri.AbsolutePath.EndsWith(".sig", StringComparison.OrdinalIgnoreCase)
                ? TextResponse(SignedManifestSignature)
                : JsonResponse(manifestBytes);
        });
        var coordinator = CreateCoordinator(handler, "zh-CN", configuredMirror: "https://failed-proxy.example/");

        var (manifest, source) = await coordinator.FetchManifestAsync(SignedManifestTag, CancellationToken.None);

        Assert.NotNull(manifest);
        Assert.Contains(presetHost, source, StringComparison.Ordinal);
        Assert.Equal(new[] { "gitcode.com", "failed-proxy.example", presetHost, presetHost }, requests.Select(uri => uri.Host));
        Assert.EndsWith(".sig", requests[^1].AbsolutePath, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>验证繁体中文先请求 GitHub，且签名缺失时不接受未签名清单。</summary>
    [Fact]
    public async Task FetchManifestAsync_TraditionalChineseRejectsUnsignedGithubManifest()
    {
        var manifestBytes = Encoding.UTF8.GetBytes(SignedManifestJson);
        var requests = new List<Uri>();
        using var handler = new RecordingHandler(uri =>
        {
            requests.Add(uri);
            if (uri.Host != "github.com" || uri.AbsolutePath.EndsWith(".sig", StringComparison.OrdinalIgnoreCase))
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            return JsonResponse(manifestBytes);
        });
        var coordinator = CreateCoordinator(handler, "zh-TW");

        var (manifest, source) = await coordinator.FetchManifestAsync(SignedManifestTag, CancellationToken.None);

        Assert.Null(manifest);
        Assert.Empty(source);
        Assert.True(requests.Count > 2);
        Assert.Equal("github.com", requests[0].Host);
        Assert.EndsWith(".sig", requests[1].AbsolutePath, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>验证 GitHub 返回权限或服务器错误时不会走旧版未签名兼容。</summary>
    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task FetchManifestAsync_RejectsUnavailableSignature(HttpStatusCode signatureStatus)
    {
        var manifestBytes = Encoding.UTF8.GetBytes(SignedManifestJson);
        using var handler = new RecordingHandler(uri =>
        {
            if (uri.AbsolutePath.EndsWith(".sig", StringComparison.OrdinalIgnoreCase))
                return new HttpResponseMessage(signatureStatus);
            return JsonResponse(manifestBytes);
        });
        var coordinator = CreateCoordinator(handler, "en-US");

        var (manifest, source) = await coordinator.FetchManifestAsync(SignedManifestTag, CancellationToken.None);

        Assert.Null(manifest);
        Assert.Empty(source);
    }

    /// <summary>验证 GitCode 归档 404 后自动切换来源并复用已校验缓存。</summary>
    [Fact]
    public async Task DownloadArchiveAsync_GitCode404FallsBackAndKeepsVerifiedCache()
    {
        var bytes = Encoding.UTF8.GetBytes("verified module archive");
        var tag = AppConstants.AppVersion;
        var manifest = CreateManifest(tag, bytes);
        var requests = new List<Uri>();
        var tempRoot = Path.Combine(Path.GetTempPath(), $"smartbp-release-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var downloader = new RecordingDownloadService(request =>
            {
                requests.Add(request.SourceUri);
                if (request.SourceUri.Host == "gitcode.com")
                    throw new HttpRequestException("not found", null, HttpStatusCode.NotFound);
                return bytes;
            });
            using var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
            var coordinator = CreateCoordinator(handler, "zh-CN", downloader);
            var result = await coordinator.DownloadArchiveAsync(
                manifest,
                tag,
                Path.Combine(tempRoot, "SmartBpModule"),
                "test-operation",
                progress: null,
                _ => { },
                _ => { },
                _ => { },
                CancellationToken.None);

            Assert.NotNull(result);
            Assert.Equal("user GitHub proxy", result.Source);
            Assert.Equal(new[] { "gitcode.com", "user-proxy.example" }, requests.Select(uri => uri.Host));
            Assert.Equal(bytes, await File.ReadAllBytesAsync(result.ArchivePath));
            Assert.StartsWith(tempRoot, result.ArchivePath, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(Path.Combine("SmartBpModule", "OCRModels"), result.ArchivePath, StringComparison.OrdinalIgnoreCase);
            result.Dispose();

            var previousAttemptCount = downloader.Requests.Count;
            var cached = await coordinator.DownloadArchiveAsync(
                manifest,
                tag,
                Path.Combine(tempRoot, "SmartBpModule"),
                "test-operation-2",
                progress: null,
                _ => { },
                _ => { },
                _ => { },
                CancellationToken.None);
            Assert.Equal(previousAttemptCount, downloader.Requests.Count);
            Assert.Equal("verified cache", cached?.Source);
            cached?.Dispose();
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    /// <summary>验证缺少契约字段的 HTTP 200 清单不会被接受。</summary>
    [Fact]
    public async Task FetchManifestAsync_RejectsMissingRequiredFields()
    {
        var malformed = Encoding.UTF8.GetBytes("{\"ComponentId\":\"SmartBpModule\"}");
        using var handler = new RecordingHandler(_ => JsonResponse(malformed));
        var coordinator = CreateCoordinator(handler, "en-US");

        var (manifest, source) = await coordinator.FetchManifestAsync(AppConstants.AppVersion, CancellationToken.None);

        Assert.Null(manifest);
        Assert.Empty(source);
    }

    /// <summary>验证清单不能把归档 URL 指向其他 tag。</summary>
    [Fact]
    public void ValidateManifest_RejectsAssetFromDifferentTag()
    {
        var manifest = CreateManifest(AppConstants.AppVersion, Encoding.UTF8.GetBytes("archive"));
        manifest.Asset.Url = "https://github.com/PLFJY/neo-bpsys-wpf/releases/download/v0.0.0/SmartBpModule.7z";
        var bytes = JsonSerializer.SerializeToUtf8Bytes(manifest);
        using var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        var coordinator = CreateCoordinator(handler, "en-US");

        Assert.Null(coordinator.ValidateManifest(bytes, AppConstants.AppVersion));
    }

    /// <summary>验证并发归档摘要不符后在同一来源串行重试，再切换到下一来源。</summary>
    [Fact]
    public async Task DownloadArchiveAsync_ParallelHashMismatchRetriesSeriallyThenSwitchesSource()
    {
        var bytes = Encoding.UTF8.GetBytes("verified module archive");
        var corruptedBytes = bytes.ToArray();
        corruptedBytes[0] ^= 0xFF;
        var tag = AppConstants.AppVersion;
        var manifest = CreateManifest(tag, bytes);
        var tempRoot = Path.Combine(Path.GetTempPath(), $"smartbp-release-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var downloader = new RecordingDownloadService(request =>
                request.SourceUri.Host == "gitcode.com" ? corruptedBytes : bytes);
            using var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
            var coordinator = CreateCoordinator(handler, "zh-CN", downloader);

            var result = await coordinator.DownloadArchiveAsync(
                manifest,
                tag,
                Path.Combine(tempRoot, "SmartBpModule"),
                "test-operation",
                progress: null,
                _ => { },
                _ => { },
                _ => { },
                CancellationToken.None);

            Assert.NotNull(result);
            Assert.Equal("user GitHub proxy", result.Source);
            Assert.Equal(new[] { true, false, true }, downloader.Requests.Select(request => request.ParallelDownload));
            Assert.Equal(new[] { "gitcode.com", "gitcode.com", "user-proxy.example" }, downloader.Requests.Select(request => request.SourceUri.Host));
            Assert.NotEqual(
                Path.GetDirectoryName(downloader.Requests[0].DestinationFilePath),
                Path.GetDirectoryName(downloader.Requests[2].DestinationFilePath));
            Assert.NotEqual(
                Path.GetDirectoryName(downloader.Requests[0].DestinationFilePath),
                Path.GetDirectoryName(downloader.Requests[1].DestinationFilePath));
            Assert.Equal(bytes, await File.ReadAllBytesAsync(result.ArchivePath));
            result.Dispose();
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    /// <summary>离线验证首次复制及复用缓存均保留调用方的原始归档。</summary>
    [Fact]
    public async Task StageVerifiedOfflineArchiveAsync_PreservesCallerSourceOnCopyAndCacheReuse()
    {
        var bytes = Encoding.UTF8.GetBytes("caller owned offline archive");
        var tag = AppConstants.AppVersion;
        var manifest = CreateManifest(tag, bytes);
        var root = Path.Combine(Path.GetTempPath(), $"smartbp-offline-owner-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var source = Path.Combine(root, "user.7z");
            await File.WriteAllBytesAsync(source, bytes);
            using var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
            var coordinator = CreateCoordinator(handler, "en-US");
            for (var attempt = 0; attempt < 2; attempt++)
            {
                using var archive = await coordinator.StageVerifiedOfflineArchiveAsync(
                    source, manifest, tag, Path.Combine(root, "module"));
                Assert.Equal(bytes, await File.ReadAllBytesAsync(source));
                Assert.Equal(bytes, await File.ReadAllBytesAsync(archive.ArchivePath));
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>验证旧版归档与续传目录按来源保留上限回收。</summary>
    [Fact]
    public async Task DownloadArchiveAsync_PrunesOldVerifiedAndPartialCacheEntries()
    {
        var bytes = Encoding.UTF8.GetBytes("verified module archive");
        var tag = AppConstants.AppVersion;
        var manifest = CreateManifest(tag, bytes);
        var tempRoot = Path.Combine(Path.GetTempPath(), $"smartbp-release-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        var targetRoot = Path.Combine(tempRoot, "SmartBpModule");
        var coordinator = CreateCoordinator(
            new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)),
            "zh-CN",
            new RecordingDownloadService(_ => bytes));
        try
        {
            var cacheRoot = coordinator.EnsureCacheRoot(targetRoot);
            var verifiedDirectory = Path.Combine(cacheRoot, "verified");
            var partialDirectory = Path.Combine(cacheRoot, "partials");
            var assetIdentity = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                $"{tag}\n{manifest.Asset.Name}\n{manifest.Asset.Size}\n{manifest.Asset.Sha256.ToUpperInvariant()}"))).ToLowerInvariant();
            Directory.CreateDirectory(verifiedDirectory);
            Directory.CreateDirectory(partialDirectory);

            for (var index = 0; index < 6; index++)
            {
                var identity = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"verified-{index}"))).ToLowerInvariant();
                var path = Path.Combine(verifiedDirectory, $"{identity}-SmartBpModule.7z");
                await File.WriteAllTextAsync(path, "stale");
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-index - 1));
            }

            var sourceUrl = ReleaseAssetUrlBuilder.GitCode(tag, manifest.Asset.Name);
            var sourceKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sourceUrl))).ToLowerInvariant()[..16];
            var sourceDirectory = Path.Combine(partialDirectory, sourceKey);
            for (var index = 0; index < 6; index++)
            {
                var identity = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"partial-{index}"))).ToLowerInvariant();
                var path = Path.Combine(sourceDirectory, identity);
                Directory.CreateDirectory(path);
                await File.WriteAllTextAsync(Path.Combine(path, "SmartBpModule.7z.download.part"), "stale partial");
                Directory.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-index - 1));
            }

            using var archive = await coordinator.DownloadArchiveAsync(
                manifest,
                tag,
                targetRoot,
                "cache-pruning-test",
                progress: null,
                _ => { },
                _ => { },
                _ => { },
                CancellationToken.None);

            Assert.NotNull(archive);
            Assert.True(Directory.EnumerateFiles(verifiedDirectory).Count() <= 3);
            Assert.True(Directory.EnumerateDirectories(sourceDirectory).Count() <= 3);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    private static SmartBpReleaseAssetCoordinator CreateCoordinator(
        HttpMessageHandler handler,
        string cultureName,
        IFileDownloadService? downloads = null,
        string? configuredMirror = null)
    {
        var settings = new Settings { GhProxyMirror = configuredMirror ?? "https://user-proxy.example/" };
        var settingsService = new Mock<ISettingsHostService>();
        settingsService.SetupGet(service => service.Settings).Returns(settings);
        return new SmartBpReleaseAssetCoordinator(
            new FixedHttpClientFactory(handler),
            settingsService.Object,
            downloads ?? Mock.Of<IFileDownloadService>(),
            NullLogger<SmartBpReleaseAssetCoordinator>.Instance,
            () => cultureName);
    }

    private static SmartBpModuleManifest CreateManifest(string tag, byte[] archive)
    {
        var hash = Convert.ToHexString(SHA256.HashData(archive));
        return new SmartBpModuleManifest
        {
            ComponentId = SmartBpModuleConstants.ComponentId,
            ModuleVersion = "1.0.0",
            RuntimeAbiVersion = SmartBpModuleConstants.RuntimeAbiVersion,
            Rid = SmartBpModuleConstants.Rid,
            EntryAssembly = SmartBpModuleConstants.EntryAssemblyName,
            EntryType = "neo_bpsys_wpf.SmartBp.Module.SmartBpModuleEntryPoint",
            RequiredAppVersion = ">=3.0.0",
            Asset = new SmartBpModuleAsset
            {
                Name = "SmartBpModule.7z",
                Url = $"https://github.com/PLFJY/neo-bpsys-wpf/releases/download/{Uri.EscapeDataString(tag)}/SmartBpModule.7z",
                Size = archive.Length,
                Sha256 = hash
            }
        };
    }

    private static HttpResponseMessage JsonResponse(byte[] json) => new(HttpStatusCode.OK)
    {
        Content = new ByteArrayContent(json) { Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json") } }
    };

    private static HttpResponseMessage TextResponse(string text) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(text, Encoding.UTF8)
    };

    private sealed class FixedHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class RecordingHandler(Func<Uri, HttpResponseMessage> responseFactory) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(responseFactory(request.RequestUri!));
        }
    }

    private sealed class RecordingDownloadService(Func<FileDownloadRequest, byte[]> responseFactory) : IFileDownloadService
    {
        public List<FileDownloadRequest> Requests { get; } = [];

        public IFileDownloadOperation CreateDownload(FileDownloadRequest request)
        {
            Requests.Add(request);
            return new RecordingDownloadOperation(request, responseFactory);
        }
    }

    private sealed class RecordingDownloadOperation(
        FileDownloadRequest request,
        Func<FileDownloadRequest, byte[]> responseFactory) : IFileDownloadOperation
    {
        public FileDownloadRequest Request { get; } = request;
        public FileDownloadState State { get; private set; } = FileDownloadState.Pending;
        public FileDownloadProgress Progress { get; private set; } = FileDownloadProgress.Empty;
        public Exception? Error { get; private set; }
        public event EventHandler? StateChanged;

        public async Task StartAsync(CancellationToken cancellationToken = default)
        {
            State = FileDownloadState.Downloading;
            StateChanged?.Invoke(this, EventArgs.Empty);
            try
            {
                var bytes = responseFactory(Request);
                cancellationToken.ThrowIfCancellationRequested();
                Directory.CreateDirectory(Path.GetDirectoryName(Request.DestinationFilePath)!);
                await File.WriteAllBytesAsync(Request.DestinationFilePath, bytes, cancellationToken);
                Progress = new FileDownloadProgress(bytes.Length, bytes.Length, 100, 100, false);
                State = FileDownloadState.Completed;
                StateChanged?.Invoke(this, EventArgs.Empty);
            }
            catch (Exception ex)
            {
                Error = ex;
                State = FileDownloadState.Failed;
                StateChanged?.Invoke(this, EventArgs.Empty);
                throw;
            }
        }

        public void Pause() { }
        public void Resume() { }
        public void Cancel() { }
    }
}
