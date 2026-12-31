using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using neo_bpsys_wpf.Core.Abstractions.Services;

namespace neo_bpsys_wpf.Services.Scene3D;

/// <summary>角色下载进度；Completed 为已处理数量，Failed 为其中失败数量。</summary>
/// <param name="Completed">已处理角色数（含跳过和失败）。</param>
/// <param name="Total">总角色数。</param>
/// <param name="CharacterName">当前本地化角色名。</param>
/// <param name="FileProgress">当前文件传输进度。</param>
/// <param name="Failed">失败角色数。</param>
public sealed record Scene3DDownloadProgress(int Completed, int Total, string CharacterName,
    FileDownloadProgress? FileProgress, int Failed = 0);

/// <summary>本次失败角色及原因；其他角色已经各自发布。</summary>
/// <param name="Failures">按资源缓存键记录的失败原因。</param>
public sealed record CharacterModelDownloadResult(IReadOnlyDictionary<string, string> Failures);

/// <summary>从官方静态资源站下载角色，验证后逐个发布；BP 运行时不触发网络。</summary>
/// <param name="downloads">宿主统一文件下载服务。</param>
/// <param name="catalog">随软件发布的角色清单。</param>
public sealed class Scene3DCharacterDownloadService(IFileDownloadService downloads, CharacterModelCatalog catalog)
{
    private readonly SemaphoreSlim _downloadGate = new(1, 1);

    /// <summary>检查所有角色，仅下载缺失、损坏或修订变化的资源，单角色失败继续处理其余角色。</summary>
    /// <param name="progress">UI 进度。</param>
    /// <param name="cancellationToken">取消所有尚未完成的下载。</param>
    /// <returns>本次角色失败列表；再次调用会跳过已验证的成功角色。</returns>
    /// <exception cref="OperationCanceledException">用户取消。</exception>
    public async Task<CharacterModelDownloadResult> DownloadAsync(IProgress<Scene3DDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        await _downloadGate.WaitAsync(cancellationToken);
        try
        {
            var entries = catalog.All.ToArray();
            return await Task.Run(async () =>
            {
                var failures = new ConcurrentDictionary<string, string>();
                var completed = 0;
                var progressLock = new object();
                void Report(string name, FileDownloadProgress? file = null)
                {
                    lock (progressLock)
                        progress?.Report(new(completed, entries.Length, name, file, failures.Count));
                }
                await Parallel.ForEachAsync(entries, new ParallelOptions
                {
                    MaxDegreeOfParallelism = 4,
                    CancellationToken = cancellationToken
                }, async (entry, token) =>
                {
                    try
                    {
                        if (!await IsCompleteAsync(entry, token))
                            await DownloadCharacterAsync(entry, p => Report(entry.DisplayName, p), token);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                    catch (Exception ex) { failures[entry.CacheKey] = ex.Message; }
                    lock (progressLock) completed++;
                    Report(entry.DisplayName);
                });
                return new CharacterModelDownloadResult(failures);
            }, cancellationToken);
        }
        finally { _downloadGate.Release(); }
    }

    private async Task DownloadCharacterAsync(CharacterModelCatalog.CharacterEntry entry,
        Action<FileDownloadProgress> report, CancellationToken token)
    {
        Directory.CreateDirectory(CharacterModelCatalog.ModelsDir);
        var staging = Path.Combine(CharacterModelCatalog.ModelsDir, ".downloading-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            var source = new Uri(entry.ModelUrl);
            var model = Path.Combine(staging, "model.gltf");
            await DownloadFileAsync(source, model, report, token);
            using var document = GltfResourceManifest.ReadDocument(model);
            var resources = new Dictionary<string, Uri>(StringComparer.OrdinalIgnoreCase);
            foreach (var relative in GltfResourceManifest.GetExternalResources(document.RootElement))
            {
                var local = GltfResourceManifest.GetResourcePath(staging, relative);
                var remote = new Uri(source, relative);
                if (!new Uri(source, ".").IsBaseOf(remote) || remote.Host != "id5.res.netease.com")
                    throw new InvalidDataException("Resource escapes the official model directory.");
                if (local.Equals(model, StringComparison.OrdinalIgnoreCase) ||
                    local.Equals(Path.Combine(staging, "complete.json"), StringComparison.OrdinalIgnoreCase) ||
                    (resources.TryGetValue(local, out var prior) && prior != remote))
                    throw new InvalidDataException("Conflicting model resource paths.");
                resources[local] = remote;
            }
            foreach (var resource in resources)
                await DownloadFileAsync(resource.Value, resource.Key, report, token);

            token.ThrowIfCancellationRequested();
            // 下载端校验容器与依赖完整性；网格、材质和动画由客户端 GLTFLoader 验证。
            var hashes = new Dictionary<string, string>();
            foreach (var path in Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories))
            {
                await using var stream = File.OpenRead(path);
                hashes[Path.GetRelativePath(staging, path).Replace('\\', '/')] =
                    Convert.ToHexString(await SHA256.HashDataAsync(stream, token));
            }
            await File.WriteAllTextAsync(Path.Combine(staging, "complete.json"), JsonSerializer.Serialize(hashes), token);
            token.ThrowIfCancellationRequested();
            // 同卷重命名发布。更新使用独立版本目录，修复损坏版本时保留备份直到提交成功。
            var backup = entry.DirectoryPath + ".replaced-" + Guid.NewGuid().ToString("N");
            var hadPrevious = Directory.Exists(entry.DirectoryPath);
            if (hadPrevious) Directory.Move(entry.DirectoryPath, backup);
            try { Directory.Move(staging, entry.DirectoryPath); }
            catch
            {
                if (hadPrevious) Directory.Move(backup, entry.DirectoryPath);
                throw;
            }
            if (hadPrevious) TryDeleteOwnedDirectory(backup);
        }
        finally { TryDeleteOwnedDirectory(staging); }
    }

    private static async Task<bool> IsCompleteAsync(CharacterModelCatalog.CharacterEntry entry, CancellationToken token)
    {
        if (!entry.IsDownloaded) return false;
        try
        {
            var hashes = JsonSerializer.Deserialize<Dictionary<string, string>>(
                await File.ReadAllTextAsync(Path.Combine(entry.DirectoryPath, "complete.json"), token));
            if (hashes == null || !hashes.ContainsKey("model.gltf")) return false;
            foreach (var pair in hashes)
            {
                var path = GltfResourceManifest.GetResourcePath(entry.DirectoryPath, pair.Key);
                if (!File.Exists(path)) return false;
                await using var stream = File.OpenRead(path);
                if (Convert.ToHexString(await SHA256.HashDataAsync(stream, token)) != pair.Value) return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException) { return false; }
    }

    private async Task DownloadFileAsync(Uri source, string destination,
        Action<FileDownloadProgress> progress, CancellationToken token)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        for (var attempt = 0; ; attempt++)
        {
            var operation = downloads.CreateDownload(new FileDownloadRequest(source, destination)
            {
                ParallelDownload = false, ChunkCount = 1, ParallelCount = 1, MaxRetries = 0,
                UserAgent = "neo-bpsys-wpf", Referer = new Uri("https://id5.163.com/")
            });
            void OnChanged(object? sender, EventArgs args) => progress(operation.Progress);
            operation.StateChanged += OnChanged;
            try
            {
                await operation.StartAsync(token);
                if (!File.Exists(destination) || new FileInfo(destination).Length == 0)
                    throw new InvalidDataException("Empty downloaded resource.");
                return;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch when (attempt < 2) { await Task.Delay(TimeSpan.FromSeconds(attempt + 1), token); }
            finally { operation.StateChanged -= OnChanged; }
        }
    }

    private static void TryDeleteOwnedDirectory(string path)
    {
        var root = Path.GetFullPath(CharacterModelCatalog.ModelsDir) + Path.DirectorySeparatorChar;
        if (!Path.GetFullPath(path).StartsWith(root, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Cleanup path escapes character directory.");
        try { if (Directory.Exists(path)) Directory.Delete(path, true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
