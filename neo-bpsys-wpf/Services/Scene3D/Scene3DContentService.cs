using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using neo_bpsys_wpf.Core;
using neo_bpsys_wpf.Core.Abstractions.Services;

namespace neo_bpsys_wpf.Services.Scene3D;

/// <summary>管理原始 GLB 场景文件的导入、持久化和默认场景恢复。</summary>
public sealed class Scene3DContentService
{
    private readonly ISettingsHostService _settings;
    private readonly Scene3DSceneConfigurations _configurations;
    internal Scene3DSceneConfigurations Configurations => _configurations;
    /// <summary>当前场景导演配置的读取或保存错误。</summary>
    public string? ConfigurationError => _configurations.Error;
    internal event EventHandler? ConfigurationStatusChanged;
    internal event EventHandler? ConfigurationReloaded;
    internal bool HasConfiguration(string key) => _configurations.HasProfile(key);
    /// <summary>将已有场景的导演配置复制到当前场景，不改变场景资源或 BP 阵容；原配置保留备份。</summary>
    /// <param name="sourceId">来源场景的稳定 ID；默认场景使用 default。</param>
    /// <exception cref="IOException">配置读取、校验或复制失败。</exception>
    /// <exception cref="InvalidOperationException">尚未启用按场景配置。</exception>
    public void CopyConfigurationFrom(string sourceId) => _configurations.CopyToCurrent(sourceId);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly List<Scene3DSceneEntry> _catalog = [];
    private string? _catalogError;
    private static string CatalogPath => Path.Combine(AppConstants.AppDataPath, "Scene3D", "scenes.json");
    /// <summary>已导入的场景目录；包含当前旧版场景但不在读取时写入迁移文件。</summary>
    public IReadOnlyList<Scene3DSceneEntry> Scenes
    {
        get
        {
            var entries = _catalog.ToList();
            if (_settings.Settings.Scene3DSceneFile is { Length: > 0 } current &&
                !entries.Any(entry => entry.File == current || entry.Id == _settings.Settings.Scene3DSceneId))
                entries.Add(new Scene3DSceneEntry(LegacyId(current), _settings.Settings.Scene3DSceneName ?? current, current));
            return entries;
        }
    }
    /// <summary>当前选中的导入场景 ID；默认场景为空。</summary>
    public string? CurrentSceneId => _settings.Settings.Scene3DSceneFile is { Length: > 0 } current
        ? _settings.Settings.Scene3DSceneId ?? Scenes.FirstOrDefault(entry => entry.File == current)?.Id : null;
    /// <summary>场景目录读取错误；存在错误时禁止写入目录。</summary>
    public string? CatalogError => _catalogError;
    /// <summary>当前场景显示名称；空值表示默认场景。</summary>
    public string? SceneName { get; private set; }
    /// <summary>启动恢复失败原因；保留原选择供用户重试。</summary>
    public string? RestoreError { get; private set; }
    /// <summary>场景选择改变后触发。</summary>
    public event EventHandler? SceneChanged;
    /// <summary>检查此前保存的托管场景，不解析网格。</summary>
    /// <param name="settings">配置服务。</param>
    /// <param name="configurations">独立场景配置存储。</param>
    public Scene3DContentService(ISettingsHostService settings, Scene3DSceneConfigurations configurations)
    {
        _settings = settings;
        _configurations = configurations;
        configurations.StatusChanged += (_, e) => ConfigurationStatusChanged?.Invoke(this, e);
        configurations.Activated += (_, e) => ConfigurationReloaded?.Invoke(this, e);
        LoadCatalog();
        SceneName = settings.Settings.Scene3DSceneName;
        if (settings.Settings.Scene3DSceneFile is not { Length: > 0 } file) return;
        try
        {
            var path = GltfResourceManifest.GetResourcePath(Path.Combine(AppConstants.AppDataPath, "Scene3D", "Scenes"), file);
            ValidateSceneFile(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        { RestoreError = ex.Message; }
    }
    /// <summary>导入 GLB 或 PMX 场景及托管资源；保存成功后发布新选择。</summary>
    /// <param name="path">用户 GLB 或 PMX 文件。</param>
    /// <param name="resourceDirectory">PMX 的资源目录；GLB 时忽略。</param>
    /// <returns>导入任务。</returns>
    public async Task ImportAsync(string path, string? resourceDirectory = null)
    {
        await _gate.WaitAsync();
        try
        {
            RegisterCurrent();
            var managed = Path.GetExtension(path).Equals(".pmx", StringComparison.OrdinalIgnoreCase)
                ? await Scene3DModelFiles.ImportSceneAsync(path, resourceDirectory ?? Path.GetDirectoryName(Path.GetFullPath(path))!)
                : await Scene3DModelFiles.ImportAsync(path, "Scenes", true);
            var root = Path.Combine(AppConstants.AppDataPath, "Scene3D", "Scenes");
            var relative = Path.GetRelativePath(root, managed).Replace('\\', '/');
            var entry = new Scene3DSceneEntry(Guid.NewGuid().ToString("N"), Path.GetFileNameWithoutExtension(path), relative);
            _catalog.Add(entry);
            try { SaveCatalog(); }
            catch { _catalog.Remove(entry); throw; }
            await SaveAsync(relative, entry.Name, entry.Id);
        }
        finally { _gate.Release(); }
    }
    /// <summary>恢复程序化默认场景，不删除用户导入文件。</summary>
    /// <returns>保存任务。</returns>
    public async Task RestoreDefaultAsync()
    {
        await _gate.WaitAsync();
        try { RegisterCurrent(); SaveCatalog(); await SaveAsync(null, null, null); }
        finally { _gate.Release(); }
    }
    /// <summary>切换到目录中的场景。</summary>
    /// <param name="id">稳定场景 ID。</param>
    /// <returns>保存任务。</returns>
    public async Task SelectAsync(string id)
    {
        await _gate.WaitAsync();
        try
        {
            RegisterCurrent();
            var entry = _catalog.SingleOrDefault(value => value.Id == id) ?? throw new InvalidOperationException("Scene does not exist.");
            var full = GltfResourceManifest.GetResourcePath(Path.Combine(AppConstants.AppDataPath, "Scene3D", "Scenes"), entry.File);
            ValidateSceneFile(full);
            SaveCatalog();
            await SaveAsync(entry.File, entry.Name, entry.Id);
        }
        finally { _gate.Release(); }
    }

    /// <summary>以新文件更新当前导入场景并保留其稳定 ID。</summary>
    /// <param name="path">替换用 GLB 或 PMX 文件。</param>
    /// <param name="resourceDirectory">PMX 纹理资源目录；GLB 时忽略。</param>
    /// <returns>导入和保存任务。</returns>
    public async Task UpdateCurrentAsync(string path, string? resourceDirectory = null)
    {
        await _gate.WaitAsync();
        try
        {
            RegisterCurrent();
            var id = CurrentSceneId ?? throw new InvalidOperationException("The default scene cannot be replaced.");
            var index = _catalog.FindIndex(value => value.Id == id);
            if (index < 0) throw new InvalidOperationException("Scene does not exist.");
            var original = _catalog[index];
            if (_settings.Settings.Scene3DSceneId == null)
            {
                SaveCatalog();
                await SaveAsync(original.File, original.Name, original.Id);
            }
            var managed = Path.GetExtension(path).Equals(".pmx", StringComparison.OrdinalIgnoreCase)
                ? await Scene3DModelFiles.ImportSceneAsync(path, resourceDirectory ?? Path.GetDirectoryName(Path.GetFullPath(path))!)
                : await Scene3DModelFiles.ImportAsync(path, "Scenes", true);
            var root = Path.Combine(AppConstants.AppDataPath, "Scene3D", "Scenes");
            var next = original with { File = Path.GetRelativePath(root, managed).Replace('\\', '/') };
            _catalog[index] = next;
            try
            {
                SaveCatalog();
                await SaveAsync(next.File, next.Name, next.Id);
            }
            catch
            {
                _catalog[index] = original;
                SaveCatalog();
                throw;
            }
        }
        finally { _gate.Release(); }
    }

    private static string LegacyId(string file) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(file))).ToLowerInvariant()[..32];
    private static void ValidateSceneFile(string path)
    {
        if (Path.GetExtension(path).Equals(".pmx", StringComparison.OrdinalIgnoreCase))
        {
            GltfResourceManifest.ValidateLocalFile(path);
            return;
        }
        using var document = GltfResourceManifest.ReadDocument(path);
    }
    private void RegisterCurrent()
    {
        if (_catalogError != null) throw new IOException(_catalogError);
        if (_settings.Settings.Scene3DSceneFile is { Length: > 0 } file &&
            !_catalog.Any(entry => entry.File == file || entry.Id == _settings.Settings.Scene3DSceneId))
            _catalog.Add(new Scene3DSceneEntry(LegacyId(file), _settings.Settings.Scene3DSceneName ?? file, file));
    }
    private void LoadCatalog()
    {
        try
        {
            if (!File.Exists(CatalogPath)) return;
            var store = JsonSerializer.Deserialize<SceneCatalog>(File.ReadAllText(CatalogPath)) ?? throw new InvalidDataException("Invalid scene catalog.");
            if (store.Version != 1 || store.Scenes == null || store.Scenes.Any(entry => entry == null ||
                string.IsNullOrWhiteSpace(entry.Id) || string.IsNullOrWhiteSpace(entry.Name) || string.IsNullOrWhiteSpace(entry.File)) ||
                store.Scenes.Select(entry => entry.Id).Distinct(StringComparer.Ordinal).Count() != store.Scenes.Count ||
                store.Scenes.Select(entry => entry.File).Distinct(StringComparer.OrdinalIgnoreCase).Count() != store.Scenes.Count)
                throw new InvalidDataException("Invalid scene catalog entries.");
            // 目录可能来自旧版本或用户编辑；在使用场景 ID 作为配置键前验证身份，
            // 并在切换前验证所有资源相对路径，避免损坏目录导致读取其他位置。
            var sceneRoot = Path.Combine(AppConstants.AppDataPath, "Scene3D", "Scenes");
            foreach (var entry in store.Scenes)
            {
                if (!Guid.TryParseExact(entry.Id, "N", out _) || Path.GetExtension(entry.File).ToLowerInvariant() is not (".glb" or ".pmx"))
                    throw new InvalidDataException("Invalid scene identity or file type.");
                _ = GltfResourceManifest.GetResourcePath(sceneRoot, entry.File);
            }
            _catalog.AddRange(store.Scenes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException or NotSupportedException)
        { _catalogError = ex.Message; }
    }
    private void SaveCatalog()
    {
        if (_catalogError != null) throw new IOException(_catalogError);
        Directory.CreateDirectory(Path.GetDirectoryName(CatalogPath)!);
        var temp = CatalogPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(new SceneCatalog { Scenes = _catalog.ToList() }, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temp, CatalogPath, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
    private sealed class SceneCatalog
    {
        public int Version { get; set; } = 1;
        public List<Scene3DSceneEntry> Scenes { get; set; } = [];
    }

    private async Task SaveAsync(string? file, string? name, string? id)
    {
        var settings = _settings.Settings;
        var previous = (settings.Scene3DSceneFile, settings.Scene3DSceneName, settings.Scene3DSceneId, settings.Scene3DConfigurationVersion);
        var previousKey = CurrentSceneId ?? "default";
        var nextKey = id ?? "default";
        var switchConfiguration = !_configurations.IsSceneScoped || previousKey != nextKey;
        if (switchConfiguration) _configurations.PrepareSwitch(previousKey, nextKey);
        settings.Scene3DSceneFile = file; settings.Scene3DSceneName = name; settings.Scene3DSceneId = id;
        settings.Scene3DConfigurationVersion = 1;
        try
        {
            await _settings.SaveConfigCheckedAsync();
            if (switchConfiguration) _configurations.Activate(previousKey, nextKey);
        }
        catch
        {
            (settings.Scene3DSceneFile, settings.Scene3DSceneName, settings.Scene3DSceneId, settings.Scene3DConfigurationVersion) = previous;
            await _settings.SaveConfigCheckedAsync();
            throw;
        }
        SceneName = name; RestoreError = null;
        if (!string.Equals(previous.Scene3DSceneFile, file, StringComparison.Ordinal) || !string.Equals(previous.Scene3DSceneName, name, StringComparison.Ordinal))
            SceneChanged?.Invoke(this, EventArgs.Empty);
    }
}

/// <summary>场景目录中的稳定身份及托管资源。</summary>
/// <param name="Id">稳定场景 ID。</param>
/// <param name="Name">用户可见名称。</param>
/// <param name="File">相对场景资源目录的路径。</param>
public sealed record Scene3DSceneEntry(string Id, string Name, string File);
