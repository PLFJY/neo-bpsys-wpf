using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace neo_bpsys_wpf.Helix3D.Services;

/// <summary>全局设置的读取与原子保存。</summary>
public sealed class Helix3DSettingsService
{
    private readonly string _path;
    /// <summary>当前设置。</summary>
    public Helix3DSettings Settings { get; private set; }
    /// <summary>设置已保存。</summary>
    public event Action? Saved;
    /// <summary>创建设置服务。</summary>
    public Helix3DSettingsService(string configFolder)
    {
        _path = Path.Combine(configFolder, "settings.json");
        try
        {
            Settings = File.Exists(_path)
                ? JsonSerializer.Deserialize<Helix3DSettings>(File.ReadAllText(_path), Helix3DUtils.JsonOptions) ?? new()
                : new();
        }
        catch (JsonException ex)
        {
            PluginLogger.For<Helix3DSettingsService>().LogWarning(ex, "[Helix3D] 设置文件读取失败，已使用默认设置：{Path}", _path);
            Settings = new();
        }
        if (string.IsNullOrWhiteSpace(Settings.AssetLibraryPath)) Settings.AssetLibraryPath = Helix3DSettings.DefaultLibraryPath();
        Settings.Graphics ??= new();
    }
    /// <summary>保存设置。</summary>
    public async Task SaveAsync(CancellationToken ct = default)
    {
        await Helix3DUtils.WriteJsonAsync(_path, Settings, ct);
        Saved?.Invoke();
    }
}

/// <summary>人物下载完整性校验结果。</summary>
public sealed record IntegrityReport(bool IsComplete, int TotalFiles, int MissingFiles, IReadOnlyList<string> Problems)
{
    /// <summary>简短状态。</summary>
    public string Summary => IsComplete ? $"{TotalFiles} 个文件完整" : $"缺少 {MissingFiles} 个文件，{Problems.Count} 个问题";
}

/// <summary>随插件分发的默认场景来源。</summary>
public static class BuiltinAssets
{
    /// <summary>默认场景资产 ID。</summary>
    public const string DefaultStageId = "builtin:default-stage";
    /// <summary>默认场景地址。</summary>
    private static string PluginDirectory => Path.GetDirectoryName(typeof(BuiltinAssets).Assembly.Location)!;
    public static string DefaultStagePath => Path.Combine(PluginDirectory, "Assets", "DefaultStage", "scene.glb");
    /// <summary>皮肤网格无法直接渲染时使用的内置静态兼容模型 ID。</summary>
    public const string BakedButcherAssetId = "63a24dcbef944acea34db79f559f96e9";
    /// <summary>厂长兼容模型的 glTF 地址；保留原模型下载与校验，仅替换显示来源。</summary>
    public static string BakedButcherPath => Path.Combine(PluginDirectory, "Assets", "Characters", "Butcher", "butcher.gltf");
    /// <summary>角色目录地址。</summary>
    public static string CatalogPath => Path.Combine(PluginDirectory, "Assets", "characters_catalog.json");
}

/// <summary>统一的 Helix3D 资产库。所有文件相对路径都经过边界检查。</summary>
public sealed class AssetLibraryService
{
    private static readonly JsonSerializerOptions Json = Helix3DUtils.JsonOptions;
    private static readonly HttpClient Http = CreateHttpClient();
    private readonly Helix3DSettingsService _settingsService;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _catalogGate = new(1, 1);
    private AssetLibraryIndex _index = new() { FormatVersion = 0 };
    private bool _ready;
    private readonly ILogger<AssetLibraryService> _log = PluginLogger.For<AssetLibraryService>();

    private void LogInfo(string message) => _log.LogInformation("[Helix3D] {Message}", message);

    private void LogWarning(string message, Exception? exception = null) =>
        _log.LogWarning(exception, "[Helix3D] {Message}", message);

    private void LogError(string message, Exception exception) =>
        _log.LogError(exception, "[Helix3D] {Message}", message);

    /// <summary>当前资产库根目录。</summary>
    public string Root => _settingsService.Settings.AssetLibraryPath;
    /// <summary>库发生变化。</summary>
    public event Action? Changed;

    /// <summary>创建服务。</summary>
    public AssetLibraryService(Helix3DSettingsService settingsService)
    {
        _settingsService = settingsService;
    }

    private static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = System.Net.DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(20),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            AllowAutoRedirect = false,
            // The catalog CDN accepts HTTP/2 but can stall the response body on it.
            // Plain HTTP/1.1 is reliable and still keep-alive.
            EnableMultipleHttp2Connections = false
        };
        if (!RemoteUriSafety.IsSystemProxyConfigured())
            handler.ConnectCallback = RemoteUriSafety.ConnectPinnedAsync;
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(5) };
        client.DefaultRequestVersion = System.Net.HttpVersion.Version11;
        client.DefaultVersionPolicy = System.Net.Http.HttpVersionPolicy.RequestVersionExact;
        client.DefaultRequestHeaders.UserAgent.ParseAdd("neo-bpsys-wpf-Helix3D/1.0");
        return client;
    }

    /// <summary>确保目录与索引可用。</summary>
    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            Directory.CreateDirectory(Root);
            foreach (var kind in Enum.GetValues<AssetKind>()) Directory.CreateDirectory(DirFor(kind));
            Directory.CreateDirectory(Path.Combine(Root, "packages"));
            var indexPath = Path.Combine(Root, "library.json");
            if (File.Exists(indexPath))
            {
                try { _index = await Helix3DUtils.ReadJsonAsync<AssetLibraryIndex>(indexPath, ct); }
                catch (JsonException ex)
                {
                    LogWarning("资产库索引损坏，已重建空索引", ex);
                    _index = new();
                }
            }
            _index.Assets ??= [];
            if (_index.Assets.All(a => a.Id != BuiltinAssets.DefaultStageId))
            {
                _index.Assets.Add(new AssetEntry
                {
                    Id = BuiltinAssets.DefaultStageId, Name = "内置舞台", Kind = AssetKind.Scene,
                    RelativePath = "builtin:default-stage", IsBuiltin = true, Source = "plugin"
                });
                await SaveIndexLockedAsync(ct);
            }
            _ready = true;
            LogInfo($"asset library ready root={Root} assets={_index.Assets.Count}");
        }
        finally { _gate.Release(); }
    }

    private string DirFor(AssetKind kind) => Path.Combine(Root, kind.ToString().ToLowerInvariant() + "s");
    private string IndexPath => Path.Combine(Root, "library.json");
    private async Task SaveIndexLockedAsync(CancellationToken ct = default)
    {
        await Helix3DUtils.WriteJsonAsync(IndexPath, _index, ct);
        Changed?.Invoke();
    }

    /// <summary>资产快照。</summary>
    public IReadOnlyList<AssetEntry> Assets => _index.Assets.ToArray();
    /// <summary>按 ID 查找资产。</summary>
    public AssetEntry? Find(string id) => _index.Assets.FirstOrDefault(a => a.Id == id);
    /// <summary>按类别查询。</summary>
    public IReadOnlyList<AssetEntry> ByKind(AssetKind kind) => _index.Assets.Where(a => a.Kind == kind).OrderBy(a => a.Name).ToArray();
    /// <summary>解析资产主文件路径。</summary>
    public string ResolvePath(AssetEntry entry)
    {
        if (entry.Id == BuiltinAssets.DefaultStageId) return BuiltinAssets.DefaultStagePath;
        return Helix3DUtils.EnsureUnder(Root, Path.Combine(Root, entry.RelativePath.Replace('/', Path.DirectorySeparatorChar)));
    }
    /// <summary>资源所在目录。</summary>
    public string ResolveDirectory(AssetEntry entry) => Path.GetDirectoryName(ResolvePath(entry))!;

    private async Task WaitReadyAsync()
    {
        if (!_ready) await InitializeAsync();
    }

    /// <summary>导入一个文件或 glTF 资源目录，按类别复制到资产库。</summary>
    public async Task<AssetEntry> ImportAsync(string sourcePath, AssetKind kind, string? displayName = null, CancellationToken ct = default)
    {
        await WaitReadyAsync();
        if (!File.Exists(sourcePath)) throw new FileNotFoundException("找不到要导入的文件。", sourcePath);
        var normalizedSource = Path.GetFullPath(sourcePath);
        await _gate.WaitAsync(ct);
        AssetEntry? existing = null;
        try
        {
            existing = _index.Assets.FirstOrDefault(a => a.Kind == kind && IsSameSource(a.Source, normalizedSource));
        }
        finally { _gate.Release(); }
        var id = existing?.Id ?? Guid.NewGuid().ToString("N");
        var folder = Helix3DUtils.EnsureUnder(Root, Path.Combine(DirFor(kind), id));
        var backupFolder = Helix3DUtils.EnsureUnder(Root, Path.Combine(DirFor(kind), id + ".reimport"));
        if (existing is not null && Directory.Exists(backupFolder)) Directory.Delete(backupFolder, true);
            if (existing is not null && Directory.Exists(folder)) Directory.Move(folder, backupFolder);
            Directory.CreateDirectory(folder);
            LogInfo($"asset import start kind={kind} source={normalizedSource}");
        var ext = Path.GetExtension(sourcePath);
        var name = displayName ?? Path.GetFileNameWithoutExtension(sourcePath);
        try
        {
            string main;
            if (kind == AssetKind.Model && !ext.Equals(".glb", StringComparison.OrdinalIgnoreCase))
            {
                // External buffers, material libraries and textures keep their relative paths.
                await Task.Run(() => CopyModelFiles(sourcePath, folder, ext), ct);
                main = Path.Combine(folder, Path.GetFileName(sourcePath));
            }
            else
            {
                main = Path.Combine(folder, Helix3DUtils.SafeFileName(Path.GetFileName(sourcePath)));
                File.Copy(sourcePath, main, true);
            }
            await _gate.WaitAsync(ct);
            try
            {
                AssetEntry entry;
                if (existing is not null)
                {
                    entry = existing;
                    if (displayName is not null) entry.Name = name;
                    entry.Source = normalizedSource;
                    entry.RelativePath = Helix3DUtils.ToRelative(Root, main);
                }
                else
                {
                    entry = new AssetEntry { Id = id, Kind = kind, Name = name, RelativePath = Helix3DUtils.ToRelative(Root, main), Source = normalizedSource };
                    _index.Assets.Add(entry);
                }
                await SaveIndexLockedAsync(ct);
                if (existing is not null && Directory.Exists(backupFolder))
                {
                    try { Directory.Delete(backupFolder, true); } catch { }
                }
                LogInfo($"asset import completed id={entry.Id} kind={entry.Kind} path={entry.RelativePath}");
                return entry;
            }
            finally { _gate.Release(); }
        }
        catch (Exception ex)
        {
            LogError($"asset import failed kind={kind} source={normalizedSource}", ex);
            try { if (Directory.Exists(folder)) Directory.Delete(folder, true); } catch { }
            if (existing is not null && Directory.Exists(backupFolder))
            {
                try { Directory.Move(backupFolder, folder); } catch { }
            }
            throw;
        }
    }

    private static bool IsSameSource(string? a, string normalized)
    {
        if (string.IsNullOrWhiteSpace(a) || !Path.IsPathRooted(a)) return false;
        try { return string.Equals(Path.GetFullPath(a), normalized, StringComparison.OrdinalIgnoreCase); }
        catch { return false; }
    }

    private static bool IsModelCompanion(string extension) => extension.ToLowerInvariant() is
        ".bin" or ".mtl" or ".png" or ".jpg" or ".jpeg" or ".webp" or ".bmp" or ".tga" or ".gif" or
        ".tif" or ".tiff" or ".dds" or ".ktx" or ".ktx2" or ".exr" or ".hdr" or ".pfm";

    /// <summary>Copies a model and the companion files it references without walking unrelated folders on the UI thread.</summary>
    private static void CopyModelFiles(string sourcePath, string folder, string extension)
    {
        var sourceDir = Path.GetDirectoryName(sourcePath)!;
        var sourceRoot = Path.EndsInDirectorySeparator(sourceDir) ? sourceDir : sourceDir + Path.DirectorySeparatorChar;
        File.Copy(sourcePath, Path.Combine(folder, Path.GetFileName(sourcePath)), true);
        if (extension.Equals(".gltf", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                using var stream = File.OpenRead(sourcePath);
                using var document = JsonDocument.Parse(stream);
                foreach (var collection in new[] { "buffers", "images" })
                {
                    if (!document.RootElement.TryGetProperty(collection, out var items) || items.ValueKind != JsonValueKind.Array) continue;
                    foreach (var item in items.EnumerateArray())
                    {
                        if (!item.TryGetProperty("uri", out var uriElement)) continue;
                        var uri = uriElement.GetString();
                        if (string.IsNullOrWhiteSpace(uri) || uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) continue;
                        if (Uri.TryCreate(uri, UriKind.Absolute, out var absolute) && absolute.Scheme is "http" or "https") continue;
                        var relative = Uri.UnescapeDataString(uri.Replace('\\', '/')).TrimStart('/');
                        if (relative.Length == 0) continue;
                        var source = Path.GetFullPath(Path.Combine(sourceDir, relative));
                        if (!source.StartsWith(sourceRoot, StringComparison.OrdinalIgnoreCase) || !File.Exists(source)) continue;
                        var info = new FileInfo(source);
                        if (info.Length > 128L * 1024 * 1024) continue;
                        var destination = Helix3DUtils.EnsureUnder(folder, Path.Combine(folder, relative));
                        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                        File.Copy(source, destination, true);
                    }
                }
                return;
            }
            catch (JsonException)
            {
                // An unreadable glTF is reported by the importer; still copy its companions.
            }
        }
        // A binary glTF embeds all geometry and textures; neighbouring files in the source
        // folder belong to other models and must not be duplicated into this asset.
        if (extension.Equals(".glb", StringComparison.OrdinalIgnoreCase))
            return;
        foreach (var file in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories))
        {
            if (!IsModelCompanion(Path.GetExtension(file))) continue;
            var info = new FileInfo(file);
            if (info.Length > 128L * 1024 * 1024) continue;
            var relative = Helix3DUtils.ToRelative(sourceDir, file);
            var destination = Helix3DUtils.EnsureUnder(folder, Path.Combine(folder, relative));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination, true);
        }
    }

    /// <summary>将文本保存为新资产（例如着色器或场景片段）。</summary>
    public async Task<AssetEntry> CreateTextAssetAsync(string name, AssetKind kind, string extension, string text, CancellationToken ct = default)
    {
        await WaitReadyAsync();
        var id = Guid.NewGuid().ToString("N");
        var folder = Path.Combine(DirFor(kind), id);
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, Helix3DUtils.SafeFileName(name) + (extension.StartsWith('.') ? extension : "." + extension));
        await File.WriteAllTextAsync(file, text, new UTF8Encoding(false), ct);
        await _gate.WaitAsync(ct);
        try
        {
            var entry = new AssetEntry { Id = id, Kind = kind, Name = name, RelativePath = Helix3DUtils.ToRelative(Root, file), Source = "created" };
            _index.Assets.Add(entry);
            await SaveIndexLockedAsync(ct);
            return entry;
        }
        finally { _gate.Release(); }
    }

    /// <summary>把包导入已经复制到资产库中的条目登记到索引。</summary>
    public async Task AddImportedEntryAsync(AssetEntry entry, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            _index.Assets.Add(entry);
            await SaveIndexLockedAsync(ct);
        }
        finally { _gate.Release(); }
    }

    /// <summary>把一次包导入创建的多个条目作为一个批次登记到索引；索引保存失败时回滚内存更改。</summary>
    public async Task AddImportedEntriesAsync(IReadOnlyList<AssetEntry> entries, CancellationToken ct = default)
    {
        if (entries.Count == 0) return;
        await _gate.WaitAsync(ct);
        try
        {
            var added = new List<AssetEntry>(entries.Count);
            foreach (var entry in entries)
            {
                _index.Assets.Add(entry);
                added.Add(entry);
            }
            try
            {
                await SaveIndexLockedAsync(ct);
            }
            catch
            {
                foreach (var entry in added) _index.Assets.Remove(entry);
                throw;
            }
        }
        finally { _gate.Release(); }
    }

    /// <summary>移除一次导入登记过的资产条目，用于包保存失败时的回滚。</summary>
    public async Task RemoveImportedEntriesAsync(IEnumerable<string> ids, CancellationToken ct = default)
    {
        var removedIds = ids.ToHashSet(StringComparer.Ordinal);
        if (removedIds.Count == 0) return;
        await _gate.WaitAsync(ct);
        try
        {
            _index.Assets.RemoveAll(a => removedIds.Contains(a.Id));
            await SaveIndexLockedAsync(ct);
        }
        finally { _gate.Release(); }
    }

    /// <summary>读取文本资产。</summary>
    public async Task<string> ReadTextAsync(AssetEntry entry, CancellationToken ct = default) =>
        await File.ReadAllTextAsync(ResolvePath(entry), ct);
    /// <summary>保存对文本资产的修改。</summary>
    public async Task UpdateTextAsync(AssetEntry entry, string text, CancellationToken ct = default)
    {
        if (entry.IsBuiltin) throw new InvalidOperationException("内置资产为只读。");
        await File.WriteAllTextAsync(ResolvePath(entry), text, new UTF8Encoding(false), ct);
        entry.UpdatedUtc = DateTime.UtcNow;
        await _gate.WaitAsync(ct);
        try { await SaveIndexLockedAsync(ct); }
        finally { _gate.Release(); }
    }

    /// <summary>重命名资产。</summary>
    public async Task RenameAsync(AssetEntry entry, string name, CancellationToken ct = default)
    {
        if (entry.IsBuiltin) throw new InvalidOperationException("内置资产为只读。");
        entry.Name = string.IsNullOrWhiteSpace(name) ? entry.Name : name.Trim();
        entry.UpdatedUtc = DateTime.UtcNow;
        await _gate.WaitAsync(ct);
        try { await SaveIndexLockedAsync(ct); }
        finally { _gate.Release(); }
    }

    /// <summary>删除资产及其专属目录。</summary>
    public async Task DeleteAsync(string id, CancellationToken ct = default)
    {
        if (id == BuiltinAssets.DefaultStageId) throw new InvalidOperationException("内置资产不能删除。");
        await _gate.WaitAsync(ct);
        try
        {
            var entry = _index.Assets.FirstOrDefault(a => a.Id == id) ?? throw new KeyNotFoundException("资产不存在。");
            _index.Assets.Remove(entry);
            var folder = ResolveDirectory(entry);
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
            await SaveIndexLockedAsync(ct);
        }
        finally { _gate.Release(); }
    }

    /// <summary>读取角色目录。</summary>
    public CharacterCatalog LoadCatalog()
    {
        try
        {
            var catalog = JsonSerializer.Deserialize<CharacterCatalog>(File.ReadAllText(BuiltinAssets.CatalogPath), Json) ?? new();
            ApplyDefaultCharacterScales(catalog);
            return catalog;
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            LogWarning("角色目录读取失败", ex);
            return new();
        }
    }

    // 3DViewerIDV 的 custom_scales.json 校准值：官方原始导出模型的骨架/绑定高度差异较大，
    // 按角色乘上设定倍率后再由 SceneRenderer.FitCharacter 归一化高度。
    private static readonly Dictionary<string, double> DefaultCharacterScales = new(StringComparer.Ordinal)
    {
        ["小女孩"] = 0.73, ["弓箭手"] = 1.46, ["记者"] = 1.54, ["野人"] = 1.1, ["哭泣小丑"] = 0.85,
        ["骑士"] = 0.85, ["守夜人"] = 2.42, ["使徒"] = 1.17, ["博士"] = 1.58, ["喧嚣"] = 1.17,
        ["噩梦"] = 1.38, ["女王蜂"] = 1.26, ["牙医"] = 1.35, ["斗牛士"] = 1.35, ["默剧艺人"] = 0.95,
        ["孽蜥"] = 1.24, ["宿伞之魂"] = 1.2, ["小提琴家"] = 1.18, ["愚人金"] = 1.38, ["摄影师"] = 1.05,
        ["时空之影"] = 1.2, ["杰克"] = 1.44, ["梦之女巫"] = 1.17, ["歌剧演员"] = 1.26, ["渔女"] = 1.17,
        ["爱哭鬼"] = 0.8, ["疯眼"] = 1.17, ["破轮"] = 1.06, ["红夫人"] = 1.07, ["红蝶"] = 1.09,
        ["蜡像师"] = 1.1, ["记录员"] = 1.1, ["跛脚羊"] = 1.28, ["隐士"] = 1.3, ["鹿头"] = 1.3, ["黄衣之主"] = 1.35
    };

    private static void ApplyDefaultCharacterScales(CharacterCatalog catalog)
    {
        foreach (var entry in catalog.Characters)
        {
            var name = Path.GetFileNameWithoutExtension(entry.CharacterId);
            if (!DefaultCharacterScales.TryGetValue(name, out var scale)) continue;
            if (!catalog.Calibrations.TryGetValue(entry.CharacterId, out var calibration) || calibration is null)
            {
                calibration = new CharacterCalibration();
                catalog.Calibrations[entry.CharacterId] = calibration;
            }
            calibration.ModelScaleMultiplier = scale;
        }
    }
    /// <summary>查询某角色已安装的资产。</summary>
    public AssetEntry? FindCharacter(string characterId) =>
        _index.Assets.FirstOrDefault(a => a.Kind == AssetKind.Model && a.Source == "catalog:" + characterId);
    /// <summary>已安装的目录角色 ID。</summary>
    public IReadOnlySet<string> InstalledCharacterIds => _index.Assets
        .Where(a => a.Kind == AssetKind.Model && a.Source.StartsWith("catalog:", StringComparison.Ordinal))
        .Select(a => a.Source["catalog:".Length..]).ToHashSet(StringComparer.Ordinal);
    /// <summary>下载角色依赖的所有外部文件，并生成校验清单。</summary>
    public async Task<AssetEntry> DownloadCharacterAsync(CharacterCatalogEntry character, IProgress<(int Done, int Total, string Message)>? progress, CancellationToken ct = default)
    {
        await WaitReadyAsync();
        await _catalogGate.WaitAsync(ct);
        try { return await DownloadCharacterCoreAsync(character, progress, ct); }
        finally { _catalogGate.Release(); }
    }

    private async Task<AssetEntry> DownloadCharacterCoreAsync(CharacterCatalogEntry character, IProgress<(int Done, int Total, string Message)>? progress, CancellationToken ct)
    {
        LogInfo($"character download start id={character.CharacterId}");
        if (FindCharacter(character.CharacterId) is { } existing)
        {
            var check = await ValidateCharacterAsync(existing.Id, ct);
            if (check.IsComplete) return existing;
            LogWarning($"character download: existing asset incomplete, reinstalling id={character.CharacterId}");
            await DeleteAsync(existing.Id, ct);
        }
        if (!Uri.TryCreate(character.ModelUrl, UriKind.Absolute, out var topUri) || topUri.Scheme is not ("http" or "https"))
            throw new InvalidDataException("角色模型地址无效。");
        if (!await RemoteUriSafety.IsPublicHostAsync(topUri, ct))
            throw new InvalidDataException("角色模型地址不是公网地址。");
        var id = Guid.NewGuid().ToString("N");
        var staging = Path.Combine(Root, ".download-" + id);
        var final = Path.Combine(DirFor(AssetKind.Model), id);
        Directory.CreateDirectory(staging);
        try
        {
            progress?.Report((0, 1, "读取模型"));
            var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
            var topName = topUri.AbsolutePath.EndsWith(".glb", StringComparison.OrdinalIgnoreCase) ? "model.glb" : "model.gltf";
            var topPath = Path.Combine(staging, topName);
            await DownloadFileAsync(topUri, topPath, ct);
            // Some catalogue URLs end in .gltf while serving binary glTF. The content
            // determines how the file must be stored and parsed, not the URL suffix.
            if (topName == "model.gltf" && await IsGlbAsync(topPath, ct))
            {
                var glbPath = Path.Combine(staging, "model.glb");
                File.Move(topPath, glbPath);
                topName = "model.glb";
                topPath = glbPath;
            }
            hashes[topName] = await HashFileAsync(topPath, ct);
            if (topName == "model.gltf")
            {
                using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(staging, topName), ct));
                var uris = new List<string>();
                foreach (var family in new[] { "buffers", "images" })
                    if (doc.RootElement.TryGetProperty(family, out var arr) && arr.ValueKind == JsonValueKind.Array)
                        foreach (var item in arr.EnumerateArray())
                            if (item.TryGetProperty("uri", out var u) && u.ValueKind == JsonValueKind.String && u.GetString() is { Length: > 0 } uri)
                                uris.Add(uri);
                var jobs = new List<(Uri Uri, string Name, string Target)>();
                foreach (var uri in uris.Distinct(StringComparer.Ordinal))
                {
                    if (uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) continue;
                    var resolved = new Uri(topUri, uri);
                    if (!RemoteUriSafety.IsSafeRemoteHttpUri(resolved) || !await RemoteUriSafety.IsPublicHostAsync(resolved, ct))
                        throw new InvalidDataException("模型引用了不受支持或不公开的资源地址。");
                    var localName = Helix3DUtils.SafeFileName(Uri.UnescapeDataString(Path.GetFileName(resolved.AbsolutePath)));
                    if (string.IsNullOrWhiteSpace(Path.GetFileNameWithoutExtension(localName))) localName = "resource.bin";
                    var target = Helix3DUtils.EnsureUnder(staging, Path.Combine(staging, localName));
                    if (jobs.All(j => !string.Equals(j.Name, localName, StringComparison.OrdinalIgnoreCase)))
                        jobs.Add((resolved, localName, target));
                }
                var completed = 0;
                await Parallel.ForEachAsync(jobs,
                    new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
                    async (job, token) =>
                    {
                        await DownloadFileAsync(job.Uri, job.Target, token);
                        var hash = await HashFileAsync(job.Target, token);
                        lock (hashes) hashes[job.Name] = hash;
                        var done = Interlocked.Increment(ref completed);
                        progress?.Report((done, jobs.Count, "下载资源"));
                    });
            }
            await Helix3DUtils.WriteJsonAsync(Path.Combine(staging, ".integrity.json"), new CharacterIntegrityManifest
            {
                CharacterId = character.CharacterId, Revision = character.Revision, ModelUrl = character.ModelUrl,
                Files = hashes, InstalledUtc = DateTime.UtcNow
            }, ct);
            Directory.Move(staging, final);
            var entry = new AssetEntry
            {
                Id = id, Kind = AssetKind.Model, Name = character.CharacterId,
                RelativePath = Helix3DUtils.ToRelative(Root, Path.Combine(final, topName)),
                Source = "catalog:" + character.CharacterId, UpdatedUtc = DateTime.UtcNow
            };
            await _gate.WaitAsync(ct);
            try { _index.Assets.Add(entry); await SaveIndexLockedAsync(ct); }
            finally { _gate.Release(); }
            progress?.Report((1, 1, "下载完成"));
            LogInfo($"character download completed id={character.CharacterId} asset={entry.Id} files={hashes.Count}");
            return entry;
        }
        catch (Exception ex)
        {
            LogError($"character download failed id={character.CharacterId}", ex);
            if (Directory.Exists(staging)) Directory.Delete(staging, true);
            throw;
        }
    }

    private static async Task<bool> IsGlbAsync(string path, CancellationToken ct)
    {
        var header = new byte[4];
        await using var stream = File.OpenRead(path);
        var read = await stream.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false, ct);
        return read == 4 && header[0] == (byte)'g' && header[1] == (byte)'l' && header[2] == (byte)'T' && header[3] == (byte)'F';
    }

    private sealed class CharacterIntegrityManifest
    {
        public string CharacterId { get; set; } = "";
        public string Revision { get; set; } = "";
        public string ModelUrl { get; set; } = "";
        public Dictionary<string, string> Files { get; set; } = [];
        public DateTime InstalledUtc { get; set; }
    }

    private static async Task DownloadFileAsync(Uri uri, string path, CancellationToken ct)
    {
        const int maxRedirects = 5;
        const long limit = 512L * 1024 * 1024;
        var current = uri;
        for (var redirect = 0; redirect <= maxRedirects; redirect++)
        {
            if (!await RemoteUriSafety.IsPublicHostAsync(current, ct))
                throw new InvalidDataException("模型资源地址无效或不是公网地址。");
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            // Some CDN edges stall a reused connection after the first resource.
            // A fresh connection per resource avoids that delay; files are small.
            request.Headers.ConnectionClose = true;
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther
                or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
            {
                var location = response.Headers.Location ?? throw new InvalidDataException("模型资源重定向缺少地址。");
                current = location.IsAbsoluteUri ? location : new Uri(current, location);
                continue;
            }
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is > limit) throw new InvalidDataException("模型资源超过 512 MB 限制。");
            await using var input = await response.Content.ReadAsStreamAsync(ct);
            await using var output = File.Create(path);
            var buffer = new byte[81920];
            long total = 0;
            int read;
            while ((read = await input.ReadAsync(buffer, ct)) > 0)
            {
                total += read;
                if (total > limit) throw new InvalidDataException("模型资源超过 512 MB 限制。");
                await output.WriteAsync(buffer.AsMemory(0, read), ct);
            }
            return;
        }
        throw new InvalidDataException("模型资源重定向次数过多。");
    }
    private static async Task<string> HashFileAsync(string path, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, ct));
    }

    /// <summary>验证已下载角色的所有文件哈希。</summary>
    public async Task<IntegrityReport> ValidateCharacterAsync(string id, CancellationToken ct = default)
    {
        await WaitReadyAsync();
        var entry = Find(id) ?? FindCharacter(id) ?? throw new KeyNotFoundException("角色不存在。");
        var dir = ResolveDirectory(entry);
        var manifestPath = Path.Combine(dir, ".integrity.json");
        if (!File.Exists(manifestPath)) return new(false, 0, 1, [".integrity.json 缺失"]);
        CharacterIntegrityManifest? manifest;
        try { manifest = await Helix3DUtils.ReadJsonAsync<CharacterIntegrityManifest>(manifestPath, ct); }
        catch (JsonException) { return new(false, 0, 1, ["校验清单损坏"]); }
        var problems = new List<string>();
        var missing = 0;
        foreach (var (name, expected) in manifest.Files)
        {
            var file = Path.Combine(dir, name);
            if (!File.Exists(file)) { missing++; problems.Add(name + " 缺失"); continue; }
            var actual = await HashFileAsync(file, ct);
            if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase)) problems.Add(name + " 已更改");
        }
        return new(problems.Count == 0, manifest.Files.Count, missing, problems);
    }

    /// <summary>清理下载残留与不完整的角色记录，返回清理的条目数。</summary>
    public async Task<int> CleanCharactersAsync(CancellationToken ct = default)
    {
        await WaitReadyAsync();
        await _catalogGate.WaitAsync(ct);
        try
        {
        var removed = 0;
        foreach (var dir in Directory.EnumerateDirectories(Root, ".download-*"))
        {
            try { Directory.Delete(dir, true); removed++; } catch (IOException) { }
        }
        var ids = _index.Assets.Where(a => a.Source.StartsWith("catalog:", StringComparison.Ordinal)).Select(a => a.Id).ToList();
        foreach (var id in ids)
        {
            if (!(await ValidateCharacterAsync(id, ct)).IsComplete) { await DeleteAsync(id, ct); removed++; }
        }
        return removed;
        }
        finally { _catalogGate.Release(); }
    }

    /// <summary>删除所有已下载的角色模型、残留临时目录和对应资产记录。</summary>
    public async Task<int> ClearCharactersAsync(CancellationToken ct = default)
    {
        await WaitReadyAsync();
        await _catalogGate.WaitAsync(ct);
        try
        {
        foreach (var dir in Directory.EnumerateDirectories(Root, ".download-*").ToList())
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
        var ids = _index.Assets
            .Where(a => a.Source.StartsWith("catalog:", StringComparison.Ordinal))
            .Select(a => a.Id)
            .ToList();
        foreach (var id in ids)
        {
            ct.ThrowIfCancellationRequested();
            await DeleteAsync(id, ct);
        }
        return ids.Count;
        }
        finally { _catalogGate.Release(); }
    }

    /// <summary>一次性迁移整个资产库到新路径，返回移动的字节数。</summary>
    public async Task<long> MoveLibraryAsync(string newPath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(newPath)) throw new ArgumentException("资产库路径不能为空。", nameof(newPath));
        newPath = Path.GetFullPath(newPath);
        var oldPath = Path.GetFullPath(Root);
        if (oldPath.Equals(newPath, StringComparison.OrdinalIgnoreCase)) return 0;
        await WaitReadyAsync();
        if (newPath.StartsWith(oldPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            oldPath.StartsWith(newPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("新路径不能位于旧资产库内部，反之亦然。");
        if (Directory.Exists(newPath) && Directory.EnumerateFileSystemEntries(newPath).Any())
            throw new IOException("目标目录不是空目录。请选择空文件夹。");
        await _gate.WaitAsync(ct);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(newPath)!);
            long bytes = 0;
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = false };
            foreach (var file in Directory.EnumerateFiles(oldPath, "*", options))
            {
                ct.ThrowIfCancellationRequested();
                var rel = Path.GetRelativePath(oldPath, file);
                var dest = Path.Combine(newPath, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Move(file, dest);
                bytes += new FileInfo(dest).Length;
            }
            foreach (var dir in Directory.EnumerateDirectories(oldPath, "*", SearchOption.AllDirectories).OrderByDescending(d => d.Length))
                Directory.Delete(dir, false);
            Directory.Delete(oldPath, false);
            _settingsService.Settings.AssetLibraryPath = newPath;
            await _settingsService.SaveAsync(ct);
            await SaveIndexLockedAsync(ct);
            LogInfo($"asset library moved to {newPath} bytes={bytes}");
            return bytes;
        }
        finally { _gate.Release(); }
    }
}
