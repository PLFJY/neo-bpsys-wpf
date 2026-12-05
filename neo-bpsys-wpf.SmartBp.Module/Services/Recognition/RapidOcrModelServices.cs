using System.Security.Cryptography;
using System.IO;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using neo_bpsys_wpf.Core.Abstractions.Services;
using neo_bpsys_wpf.Services;
using neo_bpsys_wpf.SmartBp.Module.Abstractions;
using neo_bpsys_wpf.SmartBp.Module.Models.Recognition;

namespace neo_bpsys_wpf.SmartBp.Module.Services.Recognition;

/// <summary>
/// 从 SmartBP 模块资源读取 RapidOCR 模型 manifest。
/// </summary>
internal sealed class RapidOcrModelManifestProvider(
    ISmartBpModuleStorageProvider storage,
    ILogger<RapidOcrModelManifestProvider> logger) : IRapidOcrModelManifestProvider
{
    private readonly object _cacheGate = new();
    private RapidOcrModelManifest? _cachedManifest;
    private DateTime _cachedWriteTimeUtc;
    private long _cachedLength;

    /// <summary>
    /// 加载并校验 RapidOCR 模型 manifest。
    /// </summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>模型 manifest。</returns>
    public async Task<RapidOcrModelManifest> LoadAsync(CancellationToken cancellationToken = default)
    {
        var path = Path.Combine(storage.ModuleRoot, "Resources", "SmartBp", "RapidOcrModelManifest.json");
        var fileInfo = new FileInfo(path);
        lock (_cacheGate)
        {
            if (_cachedManifest is not null
                && _cachedLength == fileInfo.Length
                && _cachedWriteTimeUtc == fileInfo.LastWriteTimeUtc)
            {
                return _cachedManifest;
            }
        }

        await using var stream = File.OpenRead(path);
        var manifest = await JsonSerializer.DeserializeAsync<RapidOcrModelManifest>(stream,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true }, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidDataException("RapidOCR model manifest is empty.");
        if (manifest.SchemaVersion != 1 || manifest.Models.Count == 0 ||
            manifest.Models.Any(profile => profile is null ||
                !RapidOcrModelAssetManager.IsSafeModelFileName(profile.Id) || string.IsNullOrWhiteSpace(profile.Version) ||
                GetAssets(profile).Any(asset => asset is null ||
                    !RapidOcrModelAssetManager.IsSafeModelFileName(asset.FileName) ||
                    !Uri.TryCreate(asset.DownloadUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
                    !RapidOcrModelAssetManager.IsSha256(asset.Sha256) ||
                    string.IsNullOrWhiteSpace(asset.RemotePath) ||
                    asset.Transform is not "Direct" and not "PaddleCharacterDictionaryYaml")) ||
            manifest.Models.Select(profile => profile.Id).Distinct(StringComparer.Ordinal).Count() != manifest.Models.Count)
            throw new InvalidDataException("Unsupported or invalid RapidOCR model manifest.");
        lock (_cacheGate)
        {
            _cachedManifest = manifest;
            _cachedLength = fileInfo.Length;
            _cachedWriteTimeUtc = fileInfo.LastWriteTimeUtc;
        }

        logger.LogInformation("RapidOCR manifest loaded. Profiles={Count}", manifest.Models.Count);
        return manifest;
    }

    /// <summary>
    /// 枚举一个 RapidOCR profile 的全部资产。
    /// </summary>
    private static IEnumerable<RapidOcrModelAsset> GetAssets(RapidOcrModelProfile profile)
    {
        yield return profile.Det;
        yield return profile.Cls;
        yield return profile.Rec;
        yield return profile.Dict;
    }
}

/// <summary>
/// 管理 RapidOCR 模型 profile 的安装、删除和更新检查。
/// </summary>
internal sealed class RapidOcrModelAssetManager(
    IRapidOcrModelManifestProvider manifestProvider,
    ISmartBpRecognitionSettingsService settings,
    ISmartBpModuleStorageProvider storage,
    ILogger<RapidOcrModelAssetManager> logger,
    IFileDownloadService fileDownloadService) : IRapidOcrModelAssetManager, IDisposable
{
    private const string InstallManifestFileName = ".smartbp-install.json";
    private const string OfficialManifestUrl =
        "https://raw.githubusercontent.com/RapidAI/RapidOCR/refs/heads/main/python/rapidocr/default_models.yaml";
    private const string DownloadFailure = "RapidOCR model download failed. Please verify the official ModelScope URL and file integrity.";
    private readonly SemaphoreSlim _operationLock = new(1, 1);
    private readonly object _modelUseGate = new();
    private readonly Dictionary<string, int> _activeModelUses = new(StringComparer.Ordinal);
    private readonly HashSet<string> _modelsBeingReplaced = new(StringComparer.Ordinal);
    private CancellationTokenSource? _downloadCts;
    private IFileDownloadOperation? _currentDownload;

    /// <summary>
    /// 模型下载或安装状态变化事件。
    /// </summary>
    public event EventHandler<SmartBpDownloadState>? StateChanged;

    /// <summary>
    /// 最近一次查询得到的 RapidOCR 模型状态。
    /// </summary>
    public RapidOcrModelStatus Status { get; private set; } = new("", "", false, []);

    /// <summary>
    /// 获取 manifest 中可用的 RapidOCR 模型 profile。
    /// </summary>
    public async Task<IReadOnlyList<RapidOcrModelProfile>> GetAvailableProfilesAsync(CancellationToken cancellationToken = default) =>
        (await manifestProvider.LoadAsync(cancellationToken).ConfigureAwait(false)).Models;

    public async Task<RapidOcrModelUpdateCheckResult> CheckForUpdatesAsync(
        string profileId,
        CancellationToken cancellationToken = default)
    {
        var profile = await GetProfileAsync(profileId, cancellationToken).ConfigureAwait(false);
        Directory.CreateDirectory(storage.RapidOcrModelsRoot);
        var temporaryPath = Path.Combine(storage.RapidOcrModelsRoot, $".official-manifest-{Guid.NewGuid():N}.yaml");
        try
        {
            await SmartBpParallelDownload.DownloadFileAsync(
                fileDownloadService,
                OfficialManifestUrl,
                temporaryPath,
                cancellationToken).ConfigureAwait(false);
            var yaml = await File.ReadAllTextAsync(temporaryPath, cancellationToken).ConfigureAwait(false);
            var officialVersion = ExtractOfficialVersion(yaml, profile.Rec.DownloadUrl)
                ?? throw new InvalidDataException($"RapidOCR official manifest does not contain {profile.Rec.FileName}.");
            var status = await GetStatusAsync(cancellationToken).ConfigureAwait(false);
            var bundledCurrent = string.Equals(profile.Version, officialVersion, StringComparison.OrdinalIgnoreCase);
            return new(status.InstalledVersion, profile.Version, officialVersion,
                status.HasUpdate && bundledCurrent, bundledCurrent);
        }
        finally
        {
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
        }
    }

    public async Task<RapidOcrModelStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        var profile = await GetProfileAsync(settings.Settings.SelectedRapidOcrModelId, cancellationToken).ConfigureAwait(false);
        RecoverInterruptedDirectoryCommit(profile);
        var paths = GetPaths(profile);
        var missing = GetAssets(profile)
            .Where(item => !IsInstalledAssetUsable(Path.Combine(paths.Directory, Path.GetFileName(item.Asset.FileName))))
            .Select(item => item.Asset.FileName)
            .ToArray();
        var isInstalled = missing.Length == 0;
        var installed = isInstalled
            ? await ReadInstallManifestAsync(paths.Directory, cancellationToken).ConfigureAwait(false)
            : null;
        var fingerprint = ComputeProfileFingerprint(profile);
        var hasUpdate = isInstalled && (installed == null ||
            !string.Equals(installed.ProfileId, profile.Id, StringComparison.Ordinal) ||
            !string.Equals(installed.Version, profile.Version, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(installed.ManifestFingerprint, fingerprint, StringComparison.OrdinalIgnoreCase) ||
            installed.Files is { Count: > 0 } && !InstalledFileLengthsMatch(paths.Directory, installed.Files));
        Status = new(profile.Id, paths.Directory, isInstalled, missing, false,
            installed?.Version, profile.Version, hasUpdate);
        return Status;
    }

    public async Task InstallAsync(string profileId, CancellationToken cancellationToken = default)
    {
        await _operationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        CancellationTokenSource? installCts = null;
        IDisposable? replacementLease = null;
        string? temporaryRoot = null;
        string? profileForLog = profileId;
        try
        {
            var profile = await GetProfileAsync(profileId, cancellationToken).ConfigureAwait(false);
            profileForLog = profile.Id;
            RecoverInterruptedDirectoryCommit(profile);
            replacementLease = BeginModelReplacement(profile.Id);
            installCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _downloadCts = installCts;
            var fingerprint = ComputeProfileFingerprint(profile);
            var finalRoot = GetPaths(profile).Directory;
            var parentRoot = Path.GetDirectoryName(finalRoot)!;
            temporaryRoot = Path.Combine(parentRoot, $".{profile.Id}.install-{fingerprint[..16]}");
            var backupRoot = Path.Combine(parentRoot, $".{profile.Id}.backup-{Guid.NewGuid():N}");

            Directory.CreateDirectory(temporaryRoot);
            var assets = GetAssets(profile).ToArray();
            for (var index = 0; index < assets.Length; index++)
            {
                var item = assets[index];
                var from = index * 100D / assets.Length;
                var to = (index + 1) * 100D / assets.Length;
                await DownloadAssetAsync(item.Asset, temporaryRoot, from, to, installCts.Token).ConfigureAwait(false);
            }

            var installedFiles = new List<RapidOcrInstallFile>();
            foreach (var item in assets)
            {
                var fileName = Path.GetFileName(item.Asset.FileName);
                var path = Path.Combine(temporaryRoot, fileName);
                if (!IsInstalledAssetUsable(path))
                    throw new InvalidDataException($"RapidOCR asset '{fileName}' is missing or empty after download.");
                await using var stream = File.OpenRead(path);
                installedFiles.Add(new(fileName, stream.Length,
                    Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, installCts.Token))));
            }

            var installManifest = new RapidOcrInstallManifest(
                profile.Id,
                profile.Version,
                fingerprint,
                DateTimeOffset.UtcNow,
                installedFiles);
            await File.WriteAllTextAsync(
                Path.Combine(temporaryRoot, InstallManifestFileName),
                JsonSerializer.Serialize(installManifest, new JsonSerializerOptions { WriteIndented = true }),
                installCts.Token).ConfigureAwait(false);

            installCts.Token.ThrowIfCancellationRequested();
            CommitProfileDirectory(temporaryRoot, finalRoot, backupRoot, profile.Id);
            temporaryRoot = null;
            var previousProfileId = settings.Settings.SelectedRapidOcrModelId;
            settings.Settings.SelectedRapidOcrModelId = profile.Id;
            try
            {
                await settings.SaveAsync(installCts.Token).ConfigureAwait(false);
            }
            catch
            {
                settings.Settings.SelectedRapidOcrModelId = previousProfileId;
                RollBackProfileDirectory(finalRoot, backupRoot, profile.Id);
                throw;
            }
            try
            {
                DeleteDirectoryIfExists(backupRoot);
                CleanupProfileBackups(parentRoot, profile.Id, backupRoot);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "RapidOCR profile was committed but obsolete backup cleanup failed. Profile={ProfileId}, Backup={BackupDirectory}", profile.Id, backupRoot);
            }
            await GetStatusAsync(installCts.Token).ConfigureAwait(false);
            Raise(new(false, 100, "SmartBpOcrStatusInstalled"));
            logger.LogInformation("RapidOCR profile installed. Profile={ProfileId}, Directory={Directory}", profile.Id, finalRoot);
        }
        catch (OperationCanceledException)
        {
            Raise(new(false, null, "SmartBpDownloadCancelled"));
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "RapidOCR profile installation failed. Profile={ProfileId}", profileForLog);
            Raise(new(false, null, "SmartBpDownloadFailedSimple", ErrorMessage: $"{DownloadFailure} {ex.Message}"));
            throw new InvalidOperationException(DownloadFailure, ex);
        }
        finally
        {
            try
            {
                if (temporaryRoot is not null && Directory.Exists(temporaryRoot)
                    && !Directory.EnumerateFiles(temporaryRoot, "*.download.part", SearchOption.AllDirectories).Any())
                    Directory.Delete(temporaryRoot, true);
            }
            finally
            {
                _downloadCts = null;
                installCts?.Dispose();
                replacementLease?.Dispose();
                _operationLock.Release();
            }
        }
    }

    public async Task DeleteAsync(string profileId, CancellationToken cancellationToken = default)
    {
        await _operationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        IDisposable? replacementLease = null;
        try
        {
            var profile = await GetProfileAsync(profileId, cancellationToken).ConfigureAwait(false);
            replacementLease = BeginModelReplacement(profile.Id);
            var directory = GetPaths(profile).Directory;
            var trash = directory + $".delete-{Guid.NewGuid():N}";
            if (Directory.Exists(directory))
            {
                Directory.Move(directory, trash);
                try { Directory.Delete(trash, true); }
                catch
                {
                    if (!Directory.Exists(directory) && Directory.Exists(trash)) Directory.Move(trash, directory);
                    throw;
                }
            }
            await GetStatusAsync(cancellationToken).ConfigureAwait(false);
            Raise(new(false, null, "SmartBpOcrStatusMissing"));
        }
        finally
        {
            replacementLease?.Dispose();
            _operationLock.Release();
        }
    }

    public void Cancel() => _downloadCts?.Cancel();

    public void Pause() => _currentDownload?.Pause();

    public void Resume() => _currentDownload?.Resume();

    public async Task<RapidOcrInstalledPaths> GetInstalledPathsAsync(CancellationToken cancellationToken = default)
    {
        var status = await GetStatusAsync(cancellationToken).ConfigureAwait(false);
        if (!status.IsInstalled) throw new FileNotFoundException($"Managed RapidOCR Chinese model is missing: {string.Join(", ", status.MissingFiles)}");
        var profile = await GetProfileAsync(status.ProfileId, cancellationToken).ConfigureAwait(false);
        var manifest = await ReadInstallManifestAsync(status.ModelDirectory, cancellationToken).ConfigureAwait(false);
        if (manifest?.Files is { Count: > 0 })
        {
            var expectedFileNames = GetAssets(profile).Select(item => Path.GetFileName(item.Asset.FileName))
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToArray();
            var manifestFileNames = manifest.Files.Select(file => file.FileName)
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToArray();
            if (!expectedFileNames.SequenceEqual(manifestFileNames, StringComparer.OrdinalIgnoreCase))
                throw new InvalidDataException("RapidOCR installed-content manifest does not match the selected model bundle.");
            await ValidateInstalledContentAsync(status.ModelDirectory, manifest, cancellationToken).ConfigureAwait(false);
        }
        return GetPaths(profile);
    }

    public IDisposable AcquireModelUse(string profileId)
    {
        lock (_modelUseGate)
        {
            if (_modelsBeingReplaced.Contains(profileId))
                throw new IOException($"RapidOCR model '{profileId}' is being installed or deleted.");
            _activeModelUses.TryGetValue(profileId, out var count);
            _activeModelUses[profileId] = count + 1;
            return new ModelUseLease(this, profileId);
        }
    }

    private IDisposable BeginModelReplacement(string profileId)
    {
        lock (_modelUseGate)
        {
            if (_activeModelUses.GetValueOrDefault(profileId) > 0)
                throw new InvalidOperationException($"RapidOCR model '{profileId}' is active in an ONNX session and cannot be changed until the session is released.");
            if (!_modelsBeingReplaced.Add(profileId))
                throw new InvalidOperationException($"RapidOCR model '{profileId}' is already being changed.");
            return new ModelReplacementLease(this, profileId);
        }
    }

    private void ReleaseModelUse(string profileId)
    {
        lock (_modelUseGate)
        {
            if (!_activeModelUses.TryGetValue(profileId, out var count)) return;
            if (count <= 1) _activeModelUses.Remove(profileId);
            else _activeModelUses[profileId] = count - 1;
        }
    }

    private void EndModelReplacement(string profileId)
    {
        lock (_modelUseGate)
            _modelsBeingReplaced.Remove(profileId);
    }

    private void RecoverInterruptedDirectoryCommit(RapidOcrModelProfile profile)
    {
        lock (_modelUseGate)
        {
            if (_modelsBeingReplaced.Contains(profile.Id) || _activeModelUses.GetValueOrDefault(profile.Id) > 0)
                return;
        }

        var finalRoot = GetPaths(profile).Directory;
        if (Directory.Exists(finalRoot)) return;
        var parentRoot = Path.GetDirectoryName(finalRoot)!;
        if (!Directory.Exists(parentRoot)) return;
        var backup = Directory.EnumerateDirectories(parentRoot, $".{profile.Id}.backup-*", SearchOption.TopDirectoryOnly)
            .OrderByDescending(Directory.GetLastWriteTimeUtc)
            .FirstOrDefault(directory => GetAssets(profile).All(item =>
            {
                var path = Path.Combine(directory, Path.GetFileName(item.Asset.FileName));
                return IsInstalledAssetUsable(path);
            }));
        if (backup is null) return;

        Directory.Move(backup, finalRoot);
        logger.LogWarning("Recovered a previous RapidOCR profile after an interrupted directory swap. Profile={ProfileId}, Directory={Directory}",
            profile.Id, finalRoot);
    }

    private void CleanupProfileBackups(string parentRoot, string profileId, string keepPath)
    {
        foreach (var backup in Directory.EnumerateDirectories(parentRoot, $".{profileId}.backup-*", SearchOption.TopDirectoryOnly))
        {
            if (string.Equals(backup, keepPath, StringComparison.OrdinalIgnoreCase)) continue;
            try { Directory.Delete(backup, recursive: true); }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not remove an obsolete RapidOCR backup. Profile={ProfileId}, Directory={Directory}", profileId, backup);
            }
        }
    }

    private void CommitProfileDirectory(string temporaryRoot, string finalRoot, string backupRoot, string profileId)
    {
        lock (_modelUseGate)
        {
            if (_activeModelUses.GetValueOrDefault(profileId) > 0)
                throw new InvalidOperationException($"RapidOCR model '{profileId}' became active while the replacement was staged.");
        }

        var hadPrevious = Directory.Exists(finalRoot);
        if (hadPrevious) Directory.Move(finalRoot, backupRoot);
        try
        {
            Directory.Move(temporaryRoot, finalRoot);
        }
        catch
        {
            if (hadPrevious && !Directory.Exists(finalRoot) && Directory.Exists(backupRoot))
                Directory.Move(backupRoot, finalRoot);
            throw;
        }
    }

    private void RollBackProfileDirectory(string finalRoot, string backupRoot, string profileId)
    {
        lock (_modelUseGate)
        {
            if (_activeModelUses.GetValueOrDefault(profileId) > 0)
                throw new InvalidOperationException($"RapidOCR model '{profileId}' became active during rollback.");
        }
        DeleteDirectoryIfExists(finalRoot);
        if (Directory.Exists(backupRoot)) Directory.Move(backupRoot, finalRoot);
    }

    private static bool IsInstalledAssetUsable(string path)
    {
        try { return File.Exists(path) && new FileInfo(path).Length > 0; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static bool InstalledFileLengthsMatch(string directory, IReadOnlyList<RapidOcrInstallFile> files)
    {
        foreach (var file in files)
        {
            if (!IsSafeModelFileName(file.FileName)) return false;
            var path = Path.Combine(directory, file.FileName);
            if (!File.Exists(path) || new FileInfo(path).Length != file.Length) return false;
        }
        return true;
    }

    private static async Task ValidateInstalledContentAsync(
        string directory,
        RapidOcrInstallManifest manifest,
        CancellationToken cancellationToken)
    {
        foreach (var entry in manifest.Files!)
        {
            if (!IsSafeModelFileName(entry.FileName) || entry.Length <= 0 || !IsSha256(entry.Sha256))
                throw new InvalidDataException("RapidOCR installed-content manifest contains an invalid file entry.");
            var path = Path.Combine(directory, entry.FileName);
            await using var stream = File.OpenRead(path);
            if (stream.Length != entry.Length)
                throw new InvalidDataException($"RapidOCR model asset size changed after installation: {entry.FileName}.");
            var actual = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken));
            if (!string.Equals(actual, entry.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"RapidOCR model asset integrity check failed: {entry.FileName}.");
        }
    }

    private static void DeleteDirectoryIfExists(string path)
    {
        if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
    }

    internal static bool IsSafeModelFileName(string? fileName) =>
        !string.IsNullOrWhiteSpace(fileName) &&
        string.Equals(Path.GetFileName(fileName), fileName, StringComparison.Ordinal) &&
        fileName is not "." and not ".." &&
        fileName.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.');

    internal static bool IsSha256(string? value) =>
        value is { Length: 64 } && value.All(Uri.IsHexDigit);

    /// <summary>
    /// 按 profile ID 读取 RapidOCR 模型 profile。
    /// </summary>
    private async Task<RapidOcrModelProfile> GetProfileAsync(string profileId, CancellationToken cancellationToken)
    {
        var profiles = await GetAvailableProfilesAsync(cancellationToken).ConfigureAwait(false);
        var profile = profiles.SingleOrDefault(profile => string.Equals(profile.Id, profileId, StringComparison.Ordinal))
            ?? throw new InvalidDataException($"RapidOCR profile '{profileId}' is not present in the manifest.");
        if (!IsSafeModelFileName(profile.Id) || GetAssets(profile).Any(item =>
                !IsSafeModelFileName(item.Asset.FileName) ||
                !Uri.TryCreate(item.Asset.DownloadUrl, UriKind.Absolute, out var uri) ||
                uri.Scheme != Uri.UriSchemeHttps || !IsSha256(item.Asset.Sha256)))
            throw new InvalidDataException($"RapidOCR profile '{profileId}' has invalid asset identity or integrity metadata.");
        return profile;
    }

    /// <summary>
    /// 计算某个 RapidOCR profile 的安装路径集合。
    /// </summary>
    private RapidOcrInstalledPaths GetPaths(RapidOcrModelProfile profile)
    {
        var directory = Path.Combine(storage.RapidOcrModelsRoot, profile.Id);
        return new(profile.Id, directory,
            Path.Combine(directory, Path.GetFileName(profile.Det.FileName)),
            Path.Combine(directory, Path.GetFileName(profile.Cls.FileName)),
            Path.Combine(directory, Path.GetFileName(profile.Rec.FileName)),
            Path.Combine(directory, Path.GetFileName(profile.Dict.FileName)));
    }

    /// <summary>
    /// 按 det/cls/rec/dict 顺序枚举 profile 资产。
    /// </summary>
    private static IEnumerable<(string Name, RapidOcrModelAsset Asset)> GetAssets(RapidOcrModelProfile profile)
    {
        yield return ("det", profile.Det);
        yield return ("cls", profile.Cls);
        yield return ("rec", profile.Rec);
        yield return ("dict", profile.Dict);
    }

    /// <summary>
    /// 下载、校验并按需转换单个 RapidOCR 资产。
    /// </summary>
    private async Task DownloadAssetAsync(RapidOcrModelAsset asset,
        string targetRoot, double from, double to, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(asset.DownloadUrl, UriKind.Absolute, out _))
            throw new InvalidDataException($"RapidOCR asset '{asset.FileName}' has no valid official download URL.");
        var downloadedPath = Path.Combine(targetRoot, Path.GetFileName(asset.FileName) + ".download");
        await SmartBpParallelDownload.DownloadFileAsync(
            fileDownloadService,
            asset.DownloadUrl,
            downloadedPath,
            cancellationToken,
            progress =>
            {
                var overall = from + (to - from) * (progress.Percentage ?? 0) / 100D;
                var length = progress.TotalBytes;
                TimeSpan? eta = length is > 0 && progress.BytesPerSecond > 1
                    ? TimeSpan.FromSeconds(Math.Max(0, length.Value - progress.BytesReceived) / progress.BytesPerSecond)
                    : null;
                Raise(new(true, overall, "SmartBpRapidOcrDownloading", asset.FileName,
                    progress.BytesReceived, length, progress.BytesPerSecond, eta,
                    IsPaused: _currentDownload?.State == FileDownloadState.Paused));
            },
            operation => _currentDownload = operation).ConfigureAwait(false);
        var sourceBytes = await File.ReadAllBytesAsync(downloadedPath, cancellationToken).ConfigureAwait(false);
        ValidateSha256(sourceBytes, asset.Sha256, asset.RemotePath);
        var installedBytes = string.Equals(asset.Transform, "PaddleCharacterDictionaryYaml", StringComparison.OrdinalIgnoreCase)
            ? ExtractPaddleCharacterDictionary(sourceBytes)
            : string.Equals(asset.Transform, "Direct", StringComparison.OrdinalIgnoreCase)
                ? sourceBytes
                : throw new InvalidDataException($"Unsupported RapidOCR asset transform '{asset.Transform}'.");
        var path = Path.Combine(targetRoot, Path.GetFileName(asset.FileName));
        await File.WriteAllBytesAsync(path, installedBytes, cancellationToken).ConfigureAwait(false);
        File.Delete(downloadedPath);
    }

    /// <summary>
    /// 从 PaddleOCR YAML 元数据中抽取纯字符字典文件内容。
    /// </summary>
    internal static byte[] ExtractPaddleCharacterDictionary(byte[] yamlBytes)
    {
        var lines = Encoding.UTF8.GetString(yamlBytes).Replace("\r\n", "\n").Split('\n');
        var marker = Array.FindIndex(lines, line => line.Trim() == "character_dict:");
        if (marker < 0) throw new InvalidDataException("Paddle recognition metadata has no character_dict.");
        var characters = new List<string>();
        for (var index = marker + 1; index < lines.Length; index++)
        {
            var line = lines[index];
            if (!line.StartsWith("  - ", StringComparison.Ordinal)) break;
            characters.Add(line[4..]);
        }
        if (characters.Count < 100) throw new InvalidDataException("Paddle recognition character_dict is incomplete.");
        return new UTF8Encoding(false).GetBytes(string.Join('\n', characters) + "\n");
    }

    private static void ValidateSha256(byte[] bytes, string? expected, string path)
    {
        if (!IsSha256(expected)) throw new InvalidDataException($"RapidOCR asset '{path}' has no valid SHA-256 metadata.");
        var actual = Convert.ToHexStringLower(SHA256.HashData(bytes));
        if (!string.Equals(actual, expected!.Trim(), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"SHA256 validation failed for {path}.");
    }

    internal static string ComputeProfileFingerprint(RapidOcrModelProfile profile)
    {
        var value = string.Join('\n', GetAssets(profile).Select(item =>
            $"{item.Name}|{item.Asset.FileName}|{item.Asset.DownloadUrl}|{item.Asset.Sha256}|{item.Asset.Transform}"));
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    }

    internal static string? ExtractOfficialVersion(string yaml, string recognitionModelUrl)
    {
        if (!Uri.TryCreate(recognitionModelUrl, UriKind.Absolute, out var configuredUri)) return null;
        var fileName = Path.GetFileName(configuredUri.AbsolutePath);
        foreach (var rawLine in yaml.Replace("\r\n", "\n").Split('\n'))
        {
            var line = rawLine.Trim();
            if (!line.StartsWith("model_dir:", StringComparison.Ordinal) ||
                !Uri.TryCreate(line["model_dir:".Length..].Trim(), UriKind.Absolute, out var uri) ||
                !uri.AbsolutePath.Contains("/onnx/", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(Path.GetFileName(uri.AbsolutePath), fileName, StringComparison.OrdinalIgnoreCase))
                continue;
            var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var resolveIndex = Array.FindIndex(segments, segment =>
                string.Equals(segment, "resolve", StringComparison.OrdinalIgnoreCase));
            if (resolveIndex >= 0 && resolveIndex + 1 < segments.Length)
                return Uri.UnescapeDataString(segments[resolveIndex + 1]);
        }
        return null;
    }

    private static async Task<RapidOcrInstallManifest?> ReadInstallManifestAsync(
        string directory,
        CancellationToken cancellationToken)
    {
        var path = Path.Combine(directory, InstallManifestFileName);
        if (!File.Exists(path)) return null;
        try
        {
            await using var stream = File.OpenRead(path);
            return await JsonSerializer.DeserializeAsync<RapidOcrInstallManifest>(stream,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true }, cancellationToken).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private void Raise(SmartBpDownloadState state) => StateChanged?.Invoke(this, state);

    public void Dispose()
    {
        // The active install task owns disposal after its last access to Token.
        try { _downloadCts?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private sealed class ModelUseLease(RapidOcrModelAssetManager owner, string profileId) : IDisposable
    {
        private RapidOcrModelAssetManager? _owner = owner;
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.ReleaseModelUse(profileId);
    }

    private sealed class ModelReplacementLease(RapidOcrModelAssetManager owner, string profileId) : IDisposable
    {
        private RapidOcrModelAssetManager? _owner = owner;
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.EndModelReplacement(profileId);
    }

    private sealed record RapidOcrInstallManifest(
        string ProfileId,
        string Version,
        string ManifestFingerprint,
        DateTimeOffset InstalledAt,
        IReadOnlyList<RapidOcrInstallFile>? Files = null);

    private sealed record RapidOcrInstallFile(string FileName, long Length, string Sha256);
}
