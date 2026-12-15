using System.IO;
using System.Text.Json;
using neo_bpsys_wpf.Core;
using neo_bpsys_wpf.Core.Abstractions.Services;

namespace neo_bpsys_wpf.Services.Scene3D;

/// <summary>按显式版本契约定位场景配置；旧全局文件仅在首次切换时复制，不在读取时迁移。</summary>
public sealed partial class Scene3DSceneConfigurations
{
    private static readonly string[] Files = ["character_calibration.json", "camera_shots.json", "guide_camera.json",
        "lighting.json", "rendering.json", "environment_presets.json", "sky.json", "weather.json", "entrance.json", "character_animations.json", "editor.json", "scene_transform.json"];
    private readonly ISettingsHostService _settings;
    private readonly Dictionary<string, Action<string>> _validators = new(StringComparer.Ordinal);
    internal void RegisterValidator(string file, Action<string> validate) => _validators.Add(file, validate);
    private readonly Dictionary<string, string> _errors = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _invalidReads = new(StringComparer.OrdinalIgnoreCase);
    internal bool HasExistingLegacyConfiguration { get; }
    private bool _scoped;
    private string _key;
    private static string Root => Path.Combine(AppConstants.AppDataPath, "Scene3D");
    private static string Profiles => Path.Combine(Root, "SceneConfigurations");
    private static bool ValidKey(string key) => key == "default" || Guid.TryParseExact(key, "N", out _);
    private string CurrentRoot => _scoped ? ValidKey(_key) ? ProfilePath(_key) : Path.Combine(Profiles, "_invalid") : Root;
    private string? ContractError => _settings.Settings.Scene3DConfigurationVersion is not (0 or 1)
        ? "Unsupported scene configuration version." : _scoped && !ValidKey(_key) ? "Invalid scene configuration identity." : null;
    internal event EventHandler? Flushing;
    internal event EventHandler? Reloading;
    internal event EventHandler? StatusChanged;
    internal event EventHandler? Activated;

    /// <summary>读取当前配置版本和场景身份，不写入任何迁移文件。</summary>
    /// <param name="settings">宿主设置。</param>
    public Scene3DSceneConfigurations(ISettingsHostService settings)
    {
        _settings = settings;
        HasExistingLegacyConfiguration = Files.Any(file => File.Exists(Path.Combine(Root, file)));
        _scoped = settings.Settings.Scene3DConfigurationVersion == 1;
        _key = settings.Settings.Scene3DSceneFile is { Length: > 0 } ? settings.Settings.Scene3DSceneId ?? "" : "default";
        RegisterValidator("editor.json", json => ValidateEditor(JsonSerializer.Deserialize<Scene3DEditorPreferences>(json)));
    }

    /// <summary>当前配置是否已经按场景独立保存。</summary>
    public bool IsSceneScoped => _scoped;
    /// <summary>当前场景配置的读取或写入错误；无错误时为空。</summary>
    public string? Error => ContractError ?? _errors.FirstOrDefault(item => string.Equals(Path.GetDirectoryName(item.Key), CurrentRoot,
        StringComparison.OrdinalIgnoreCase)).Value;

    internal string PathFor(string file)
    {
        if (!Files.Contains(file, StringComparer.Ordinal)) throw new ArgumentException("Unknown scene configuration file.", nameof(file));
        if (ContractError is { } error) throw new InvalidDataException(error);
        if (_scoped) ValidateManifest(CurrentRoot, _key);
        var path = Path.Combine(CurrentRoot, file);
        if (File.Exists(path)) ValidateFile(path, file);
        return path;
    }

    internal void ReadFailed(string file, Exception error)
    {
        var path = Path.Combine(CurrentRoot, file);
        _invalidReads.Add(path); _errors[path] = error.Message; StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    internal void Write(string file, string json)
    {
        var path = Path.Combine(CurrentRoot, file);
        string? temporary = null;
        try
        {
            path = PathFor(file);
            if (_invalidReads.Contains(path)) throw new IOException(_errors[path]);
            Directory.CreateDirectory(CurrentRoot);
            temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temporary, json);
            File.Move(temporary, path, true);
            if (_errors.Remove(path)) StatusChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            _errors[path] = ex.Message; StatusChanged?.Invoke(this, EventArgs.Empty);
            if (ex is IOException or UnauthorizedAccessException) throw;
            throw new IOException(ex.Message, ex);
        }
        finally { if (temporary != null && File.Exists(temporary)) File.Delete(temporary); }
    }

    internal void PrepareSwitch(string previous, string next)
    {
        Flush();
        if (!_scoped) CreateProfile(previous, Root);
        CreateProfile(next, null);
        ValidateProfile(next);
    }

    internal void Activate(string previous, string next)
    {
        // Config.json 保存期间业务仍可能变化；在切换路径前再刷新一次原配置。
        Flush();
        if (!_scoped)
        {
            var destination = ProfilePath(previous);
            foreach (var file in Files)
            {
                var source = Path.Combine(Root, file);
                if (!File.Exists(source)) continue;
                CopyFile(source, Path.Combine(destination, file));
            }
        }
        var oldKey = _key; var wasScoped = _scoped;
        _key = next; _scoped = true;
        try { Reloading?.Invoke(this, EventArgs.Empty); }
        catch
        {
            _key = oldKey; _scoped = wasScoped;
            Reloading?.Invoke(this, EventArgs.Empty);
            throw;
        }
        Activated?.Invoke(this, EventArgs.Empty);
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    internal Scene3DEditorPreferences ReadEditorPreferences()
    {
        try
        {
            var path = PathFor("editor.json");
            return File.Exists(path) ? JsonSerializer.Deserialize<Scene3DEditorPreferences>(File.ReadAllText(path))! : new();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        { ReadFailed("editor.json", ex); return new(); }
    }
    internal void SaveEditorPreferences(Scene3DEditorPreferences preferences)
    {
        ValidateEditor(preferences);
        Write("editor.json", JsonSerializer.Serialize(preferences));
    }
    private static void ValidateEditor(Scene3DEditorPreferences? value)
    {
        if (value == null || value.Mode is not ("translate" or "rotate" or "scale") || value.Space is not ("world" or "local") ||
            !double.IsFinite(value.SnapDistance) || value.SnapDistance is <= 0 or > 1000 ||
            !double.IsFinite(value.SnapAngle) || value.SnapAngle is <= 0 or > 180)
            throw new InvalidDataException("Invalid scene editor preferences.");
    }

    internal bool HasProfile(string key) => ValidKey(key) && File.Exists(Path.Combine(ProfilePath(key), "profile.json"));

    internal void CopyToCurrent(string sourceKey)
    {
        if (!_scoped) throw new InvalidOperationException("Select a scene before copying its configuration.");
        if (sourceKey == _key) return;
        ValidateProfile(sourceKey);
        Flushing?.Invoke(this, EventArgs.Empty);
        var source = ProfilePath(sourceKey);
        var target = ProfilePath(_key);
        var staging = Path.Combine(Profiles, ".copy-" + Guid.NewGuid().ToString("N"));
        var backup = Path.Combine(Profiles, ".backup-" + _key + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            foreach (var file in Files)
                if (File.Exists(Path.Combine(source, file))) File.Copy(Path.Combine(source, file), Path.Combine(staging, file));
            File.WriteAllText(Path.Combine(staging, "profile.json"), JsonSerializer.Serialize(new Profile(1, _key)));
            ValidateDirectory(staging, _key);
            // 路径均来自固定目录及经过验证的场景键；备份保留原配置，供用户主动恢复。
            Directory.Move(target, backup);
            try { Directory.Move(staging, target); }
            catch { Directory.Move(backup, target); throw; }
            ClearErrors(target);
            try { Reloading?.Invoke(this, EventArgs.Empty); }
            catch
            {
                var rejected = Path.Combine(Profiles, ".rejected-" + Guid.NewGuid().ToString("N"));
                Directory.Move(target, rejected);
                Directory.Move(backup, target);
                ClearErrors(target);
                Reloading?.Invoke(this, EventArgs.Empty);
                throw;
            }
            Activated?.Invoke(this, EventArgs.Empty);
            StatusChanged?.Invoke(this, EventArgs.Empty);
        }
        finally { if (Directory.Exists(staging)) Directory.Delete(staging, true); }
    }

    private void ClearErrors(string directory)
    {
        foreach (var path in _errors.Keys.Where(path => string.Equals(Path.GetDirectoryName(path), directory, StringComparison.OrdinalIgnoreCase)).ToArray())
            _errors.Remove(path);
        _invalidReads.RemoveWhere(path => string.Equals(Path.GetDirectoryName(path), directory, StringComparison.OrdinalIgnoreCase));
    }

    private void Flush()
    {
        Flushing?.Invoke(this, EventArgs.Empty);
        if (Error is { } error) throw new IOException(error);
    }

    private static string ProfilePath(string key)
    {
        if (key != "default" && !Guid.TryParseExact(key, "N", out _)) throw new InvalidDataException("Invalid scene configuration identity.");
        return Path.Combine(Profiles, key);
    }

    private void CreateProfile(string key, string? source)
    {
        var target = ProfilePath(key);
        if (Directory.Exists(target)) { ValidateProfile(key); return; }
        Directory.CreateDirectory(Profiles);
        var staging = Path.Combine(Profiles, ".create-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            if (source != null)
                foreach (var file in Files)
                    if (File.Exists(Path.Combine(source, file))) File.Copy(Path.Combine(source, file), Path.Combine(staging, file));
            File.WriteAllText(Path.Combine(staging, "profile.json"), JsonSerializer.Serialize(new Profile(1, key)));
            ValidateDirectory(staging, key);
            Directory.Move(staging, target);
        }
        finally { if (Directory.Exists(staging)) Directory.Delete(staging, true); }
    }

    private void ValidateProfile(string key) => ValidateDirectory(ProfilePath(key), key);
    private void ValidateDirectory(string directory, string key)
    {
        ValidateManifest(directory, key);
        foreach (var file in Files)
        {
            var path = Path.Combine(directory, file);
            if (File.Exists(path)) ValidateFile(path, file);
        }
    }

    private static void ValidateManifest(string directory, string key)
    {
        var profile = JsonSerializer.Deserialize<Profile>(File.ReadAllText(Path.Combine(directory, "profile.json")));
        if (profile is not { Version: 1 } || profile.SceneId != key) throw new InvalidDataException("Invalid scene configuration manifest.");
    }

    private void ValidateFile(string path, string file)
    {
        if (new FileInfo(path).Length > 16 * 1024 * 1024) throw new InvalidDataException("Scene configuration is too large.");
        var json = File.ReadAllText(path);
        using var document = JsonDocument.Parse(json);
        var expectedKind = file == "environment_presets.json" ? JsonValueKind.Array : JsonValueKind.Object;
        if (document.RootElement.ValueKind != expectedKind) throw new InvalidDataException($"Invalid scene configuration: {file}");
        if (_validators.TryGetValue(file, out var validate)) validate(json);
    }

    private static void CopyFile(string source, string target)
    {
        var temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { File.Copy(source, temporary); File.Move(temporary, target, true); }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    private sealed record Profile(int Version, string SceneId);
}

/// <summary>工作台专属网格与变换工具偏好，不投影至直播输出。</summary>
internal sealed record Scene3DEditorPreferences
{
    /// <summary>变换模式。</summary>
    public string Mode { get; init; } = "translate";
    /// <summary>坐标空间。</summary>
    public string Space { get; init; } = "world";
    /// <summary>是否显示网格。</summary>
    public bool GridVisible { get; init; } = true;
    /// <summary>是否启用吸附。</summary>
    public bool SnapEnabled { get; init; }
    /// <summary>移动吸附间距。</summary>
    public double SnapDistance { get; init; } = 0.5;
    /// <summary>旋转吸附角度。</summary>
    public double SnapAngle { get; init; } = 15;
}
