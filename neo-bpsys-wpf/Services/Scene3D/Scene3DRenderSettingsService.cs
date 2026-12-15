using System.IO;
using System.Text.Json;
using neo_bpsys_wpf.Core.Models.Scene3D;

namespace neo_bpsys_wpf.Services.Scene3D;

/// <summary>按场景持久化美术渲染设置，并向 Scene3D 状态投影提供变更通知。</summary>
public sealed class Scene3DRenderSettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true, WriteIndented = true };
    private readonly Scene3DSceneConfigurations _configurations;
    private readonly object _gate = new();
    private Scene3DRenderSettings _settings;
    private List<Scene3DEnvironmentPreset> _presets;

    /// <summary>加载当前场景的渲染设置。</summary>
    /// <param name="configurations">场景配置存储。</param>
    public Scene3DRenderSettingsService(Scene3DSceneConfigurations configurations)
    {
        _configurations = configurations;
        configurations.RegisterValidator("rendering.json", ValidateJson);
        configurations.RegisterValidator("environment_presets.json", ValidatePresetsJson);
        _settings = Load();
        _presets = LoadPresets();
        configurations.Flushing += (_, _) => { Save(); SavePresets(); };
        configurations.Reloading += (_, _) => { var loaded = Load(); var presets = LoadPresets(); lock (_gate) { _settings = loaded; _presets = presets; } Changed?.Invoke(this, EventArgs.Empty); PresetsChanged?.Invoke(this, EventArgs.Empty); };
    }

    /// <summary>当前渲染设置快照。</summary>
    public Scene3DRenderSettings Settings { get { lock (_gate) return Clone(_settings); } }
    /// <summary>渲染设置变化事件。</summary>
    public event EventHandler? Changed;
    /// <summary>保存的环境预设列表变化。</summary>
    public event EventHandler? PresetsChanged;

    /// <summary>当前场景保存的整体环境预设快照。</summary>
    public IReadOnlyList<Scene3DEnvironmentPreset> Presets
    {
        get { lock (_gate) return _presets.Select(ClonePreset).ToArray(); }
    }

    /// <summary>保存或按名称更新当前场景的环境预设。</summary>
    /// <param name="name">预设名称。</param>
    /// <param name="rendering">渲染美术参数。</param>
    /// <param name="lighting">兼容布光参数。</param>
    /// <returns>保存后的预设快照。</returns>
    public Scene3DEnvironmentPreset SavePreset(string name, Scene3DRenderSettings rendering, Scene3DLightingSettings lighting)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Trim().Length > 80) throw new InvalidDataException("Environment preset name must contain 1 to 80 characters.");
        Validate(rendering); Scene3DLightingService.ValidateSettings(lighting);
        Scene3DEnvironmentPreset saved;
        List<Scene3DEnvironmentPreset> previous;
        lock (_gate)
        {
            previous = _presets.Select(ClonePreset).ToList();
            var existing = _presets.FindIndex(item => string.Equals(item.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));
            if (existing < 0 && _presets.Count >= 32) throw new InvalidDataException("At most 32 custom environment presets are supported per scene.");
            saved = new Scene3DEnvironmentPreset { Id = existing < 0 ? Guid.NewGuid().ToString("N") : _presets[existing].Id,
                Name = name.Trim(), Rendering = Clone(rendering), Lighting = lighting.Clone() };
            if (existing < 0) _presets.Add(saved); else _presets[existing] = saved;
        }
        try { SavePresets(); }
        catch { lock (_gate) _presets = previous; throw; }
        PresetsChanged?.Invoke(this, EventArgs.Empty);
        return ClonePreset(saved);
    }

    /// <summary>删除当前场景中指定的用户环境预设。</summary>
    /// <param name="id">预设稳定标识。</param>
    /// <returns>找到并删除预设时返回 true。</returns>
    public bool DeletePreset(string id)
    {
        List<Scene3DEnvironmentPreset> previous;
        lock (_gate)
        {
            var index = _presets.FindIndex(item => item.Id == id);
            if (index < 0) return false;
            previous = _presets.Select(ClonePreset).ToList();
            _presets.RemoveAt(index);
        }
        try { SavePresets(); }
        catch { lock (_gate) _presets = previous; throw; }
        PresetsChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    /// <summary>更新并保存渲染设置。</summary>
    /// <param name="settings">新的设置。</param>
    public void Update(Scene3DRenderSettings settings)
    {
        Validate(settings);
        lock (_gate) _settings = Clone(settings);
        Save();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    internal void ApplyDraftMemory(Scene3DRenderSettings settings)
    {
        Validate(settings);
        lock (_gate) _settings = Clone(settings);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    internal static void ValidateDraft(Scene3DRenderSettings settings) => Validate(settings);
    internal static string SerializeSettings(Scene3DRenderSettings settings) => JsonSerializer.Serialize(settings, JsonOptions);

    private Scene3DRenderSettings Load()
    {
        try
        {
            var path = _configurations.PathFor("rendering.json");
            return File.Exists(path) ? JsonSerializer.Deserialize<Scene3DRenderSettings>(File.ReadAllText(path), JsonOptions) ?? new() : new();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            _configurations.ReadFailed("rendering.json", ex);
            return new();
        }
    }

    private void Save()
    {
        Scene3DRenderSettings snapshot;
        lock (_gate) snapshot = Clone(_settings);
        _configurations.Write("rendering.json", JsonSerializer.Serialize(snapshot, JsonOptions));
    }
    private List<Scene3DEnvironmentPreset> LoadPresets()
    {
        try
        {
            var path = _configurations.PathFor("environment_presets.json");
            if (!File.Exists(path)) return [];
            var values = JsonSerializer.Deserialize<List<Scene3DEnvironmentPreset>>(File.ReadAllText(path), JsonOptions) ?? [];
            ValidatePresets(values);
            return values.Select(ClonePreset).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        { _configurations.ReadFailed("environment_presets.json", ex); return []; }
    }

    private void SavePresets()
    {
        List<Scene3DEnvironmentPreset> snapshot;
        lock (_gate) snapshot = _presets.Select(ClonePreset).ToList();
        ValidatePresets(snapshot);
        _configurations.Write("environment_presets.json", JsonSerializer.Serialize(snapshot, JsonOptions));
    }

    private static void ValidatePresetsJson(string json) => ValidatePresets(JsonSerializer.Deserialize<List<Scene3DEnvironmentPreset>>(json, JsonOptions));
    private static void ValidatePresets(List<Scene3DEnvironmentPreset>? values)
    {
        if (values == null || values.Count > 32 || values.Any(value => value == null || string.IsNullOrWhiteSpace(value.Id) || value.Id.Length > 64 ||
                string.IsNullOrWhiteSpace(value.Name) || value.Name.Length > 80 || value.Rendering == null || value.Lighting == null) ||
            values.Select(value => value.Id).Distinct(StringComparer.Ordinal).Count() != values.Count ||
            values.Select(value => value.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != values.Count)
            throw new InvalidDataException("Invalid environment preset collection.");
        foreach (var value in values) { Validate(value.Rendering); Scene3DLightingService.ValidateSettings(value.Lighting); }
    }

    private static Scene3DEnvironmentPreset ClonePreset(Scene3DEnvironmentPreset value) => new()
    {
        Id = value.Id, Name = value.Name, Rendering = Clone(value.Rendering), Lighting = value.Lighting.Clone()
    };
    private static void ValidateJson(string json) => Validate(JsonSerializer.Deserialize<Scene3DRenderSettings>(json, JsonOptions) ?? throw new InvalidDataException("Invalid rendering settings."));
    private static void Validate(Scene3DRenderSettings value)
    {
        if (value.LightingMode is not ("Auto" or "Custom" or "Native" or "Mixed") || value.ShadowCenterMode is not ("Auto" or "Manual") || value.ShadowCenter is not { Length: 3 } || value.ShadowCenter.Any(component => !double.IsFinite(component) || Math.Abs(component) > 10000) ||
            value.ToneMapping is not ("None" or "Linear" or "Reinhard" or "Cineon" or "ACESFilmic" or "AgX" or "Neutral") ||
            value.FogMode is not ("None" or "Linear" or "Exponential") || value.ShadowMapSize is not (512 or 1024 or 2048 or 4096) ||
            !double.IsFinite(value.Exposure) || value.Exposure is < 0.1 or > 4 || !double.IsFinite(value.Contrast) || value.Contrast is < 0 or > 3 ||
            !double.IsFinite(value.Saturation) || value.Saturation is < 0 or > 3 || !double.IsFinite(value.ColorTemperature) || value.ColorTemperature is < -1 or > 1 ||
            !double.IsFinite(value.HueShift) || value.HueShift is < -0.5 or > 0.5 || !double.IsFinite(value.VignetteStrength) || value.VignetteStrength is < 0 or > 1 ||
            !double.IsFinite(value.VignetteRadius) || value.VignetteRadius is < 0.1 or > 1.4 || !double.IsFinite(value.VignetteSoftness) || value.VignetteSoftness is < 0.05 or > 1 || !double.IsFinite(value.ShadowBias) || value.ShadowBias is < -0.1 or > 0.1 ||
            !double.IsFinite(value.ShadowNormalBias) || value.ShadowNormalBias is < 0 or > 1 || !double.IsFinite(value.ShadowRadius) || value.ShadowRadius is < 0 or > 25 ||
            !double.IsFinite(value.ShadowIntensity) || value.ShadowIntensity is < 0 or > 1 || !double.IsFinite(value.ShadowCoverage) || value.ShadowCoverage is < 2 or > 1000 ||
            !double.IsFinite(value.ShadowNear) || value.ShadowNear is < 0.01 or > 10000 || !double.IsFinite(value.ShadowFar) || value.ShadowFar <= value.ShadowNear || value.ShadowFar > 100000 ||
            !double.IsFinite(value.FogNear) || !double.IsFinite(value.FogFar) || value.FogNear < 0 || value.FogFar <= value.FogNear ||
            !double.IsFinite(value.FogDensity) || value.FogDensity is < 0 or > 1 || !double.IsFinite(value.BloomStrength) || value.BloomStrength is < 0 or > 5 ||
            !double.IsFinite(value.BloomThreshold) || value.BloomThreshold is < 0 or > 10 || !double.IsFinite(value.BloomRadius) || value.BloomRadius is < 0 or > 1 || value.Lights == null || value.Lights.Count > 64 ||
            !double.IsFinite(value.AoIntensity) || value.AoIntensity is < 0 or > 3 || !double.IsFinite(value.AoRadius) || value.AoRadius is < 0.01 or > 10 ||
            !double.IsFinite(value.DofFocusDistance) || value.DofFocusDistance is < 0.1 or > 5000 || !double.IsFinite(value.DofAperture) || value.DofAperture is < 0 or > 0.01 ||
            !double.IsFinite(value.DofMaxBlur) || value.DofMaxBlur is < 0 or > 1 || value.DofFocusSlot is < 0 or > 4 ||
            value.DofFocusMode is not ("Manual" or "ShotTarget" or "Survivors" or "Lineup" or "Slot" or "CustomPoint") ||
            value.DofFocusPoint is not { Length: 3 } || value.DofFocusPoint.Any(component => !double.IsFinite(component) || Math.Abs(component) > 10000) ||
            value.NativeLightOverrides == null || value.NativeLightOverrides.Count > 128 || value.NativeLightOverrides.Any(light => light == null) ||
            value.NativeLightOverrides.Select(light => light.Id).Distinct(StringComparer.Ordinal).Count() != value.NativeLightOverrides.Count ||
            !ValidColor(value.FogColor) || value.Lights.Any(light => light == null) || value.Lights.Select(light => light.Id).Distinct(StringComparer.Ordinal).Count() != value.Lights.Count)
            throw new InvalidDataException("Rendering settings contain unsupported or out-of-range values.");
        foreach (var light in value.Lights)
            ValidateLight(light);
        foreach (var light in value.NativeLightOverrides) ValidateLight(light);

        static void ValidateLight(Scene3DLightSettings light)
        {
            if (light == null || string.IsNullOrWhiteSpace(light.Id) || light.Id.Length > 128 || string.IsNullOrWhiteSpace(light.Name) || light.Name.Length > 128 || !ValidColor(light.Color) || !ValidColor(light.GroundColor) || light.Type is not ("Ambient" or "Hemisphere" or "Directional" or "Point" or "Spot") ||
                light.Position == null || light.Target == null ||
                light.Position.Length != 3 || light.Target.Length != 3 || light.Position.Concat(light.Target).Any(v => !double.IsFinite(v) || Math.Abs(v) > 10000) ||
                new[] { light.Intensity, light.Distance, light.Decay, light.Angle, light.Penumbra }.Any(v => !double.IsFinite(v) || v < 0) || light.Intensity > 10000 || light.Distance > 10000 || light.Decay > 10 || light.Angle > 90 || light.Penumbra > 1)
                throw new InvalidDataException("Invalid custom light configuration.");
        }
    }

    private static bool ValidColor(string? value) => value is { Length: 7 or 9 } && value[0] == '#' && value.AsSpan(1).IndexOfAnyExcept("0123456789abcdefABCDEF") < 0;
    private static Scene3DRenderSettings Clone(Scene3DRenderSettings value) => JsonSerializer.Deserialize<Scene3DRenderSettings>(JsonSerializer.Serialize(value, JsonOptions), JsonOptions)!;
}
