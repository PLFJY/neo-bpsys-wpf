using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using neo_bpsys_wpf.Core.Models.Scene3D;

namespace neo_bpsys_wpf.Services.Scene3D;

public sealed partial class Scene3DWebStateService
{
    private bool _baselineSceneVisible;
    private bool? _draftSceneVisible;
    internal bool? SceneVisibilityDraft => _draftSceneVisible;
    private Scene3DLightingSettings? _baselineLighting;
    private Scene3DLightingSettings? _draftLighting;
    private Scene3DSkyService.SkySettings? _baselineSky;
    private Scene3DSkyService.SkySettings? _draftSky;
    private Scene3DWeatherService.Store? _baselineWeather;
    private Scene3DWeatherService.Store? _draftWeather;
    private long _environmentRevision;
    private Scene3DWeatherTransition? _draftWeatherTransition;
    private JsonObject? _projectedDraftEnvironment;
    internal string? EnvironmentDraftError { get; private set; }
    internal Scene3DLightingSettings? LightingDraft => _draftLighting;
    internal Scene3DSkyService.SkySettings? SkyDraft => _draftSky;
    internal Scene3DWeatherPreset? WeatherDraft => _draftWeather?.Current;
    internal IReadOnlyList<Scene3DWeatherPreset> WeatherDraftPresets => _draftWeather == null ? []
        : Scene3DWeatherService.BuiltInPresets.Concat(_draftWeather.Presets).ToArray();

    private void BeginEnvironmentDraft()
    {
        BeginCharacterAnimationDraft();
        _baselineSceneVisible = _sceneVisible; _draftSceneVisible = _sceneVisible;
        _baselineLighting = _lighting.Settings.Clone(); _draftLighting = _baselineLighting.Clone();
        _baselineSky = _sky.CaptureSettings(); _draftSky = _baselineSky.Copy();
        _baselineWeather = _weather.CaptureSettings(); _draftWeather = _baselineWeather with { Presets = _baselineWeather.Presets.ToList() };
        _environmentRevision = 0; _draftWeatherTransition = _weather.Transition;
        _projectedDraftEnvironment = null; EnvironmentDraftError = null;
        Queue();
    }
    internal void SetSceneVisibilityDraft(bool visible)
    {
        if (!IsEditing || _draftSceneVisible == visible) return;
        _draftSceneVisible = visible; NotifyDraftChanged();
    }
    internal void SetSkyDraft(Scene3DSkyService.SkySettings settings)
    {
        if (!IsEditing) return;
        _draftSky = settings.Copy(); NotifyEnvironmentDraftChanged();
    }
    internal void SetLightingDraft(Scene3DLightingSettings settings)
    {
        if (!IsEditing) return;
        if (new[] { settings.Ambient, settings.Key, settings.Fill, settings.Rim, settings.Spot }.Any(value => !double.IsFinite(value) || value < 0) ||
            !double.IsFinite(settings.Warmth) || settings.Warmth is < -1 or > 1) return;
        _draftLighting = settings.Clone(); NotifyEnvironmentDraftChanged();
    }
    internal void NotifyEnvironmentDraftChanged()
    {
        if (!IsEditing) return;
        _environmentRevision++; _projectedDraftEnvironment = null; EnvironmentDraftError = null;
        _draftRevision++; DraftChanged?.Invoke(this, EventArgs.Empty); Queue();
    }
    internal bool ApplyWeatherDraft(Scene3DWeatherPreset preset)
    {
        if (_draftWeather == null || !Scene3DWeatherService.IsValid(preset)) return false;
        _draftWeather = _draftWeather with { Current = preset };
        if (preset.Sky != null) _draftSky = preset.Sky.Copy();
        _draftWeatherTransition = Scene3DWeatherService.TransitionTo(_draftWeatherTransition!, preset);
        NotifyEnvironmentDraftChanged(); return true;
    }
    internal bool ApplyWeatherPresetDraft(string id)
    {
        var preset = WeatherDraftPresets.FirstOrDefault(preset => preset.Id == id);
        return preset != null && ApplyWeatherDraft(preset);
    }
    internal Scene3DWeatherPreset? SaveWeatherPresetDraft(Scene3DWeatherPreset preset, bool copy)
    {
        if (_draftWeather == null || !Scene3DWeatherService.IsValid(preset) || string.IsNullOrWhiteSpace(preset.Name)) return null;
        var custom = _draftWeather.Presets.ToList();
        var index = custom.FindIndex(item => item.Id == preset.Id);
        var saved = preset with { Id = copy || index < 0 ? Guid.NewGuid().ToString("N") : preset.Id, Name = preset.Name.Trim() };
        if (copy || index < 0) custom.Add(saved); else custom[index] = saved;
        _draftWeather = new(saved, custom);
        if (saved.Sky != null) _draftSky = saved.Sky.Copy();
        _draftWeatherTransition = Scene3DWeatherService.TransitionTo(_draftWeatherTransition!, saved);
        NotifyEnvironmentDraftChanged(); return saved;
    }
    internal void RemoveWeatherPresetDraft(string id)
    {
        if (_draftWeather == null) return;
        var presets = _draftWeather.Presets.Where(preset => preset.Id != id).ToList();
        if (presets.Count == _draftWeather.Presets.Count) return;
        _draftWeather = new(_draftWeather.Current.Id == id ? Scene3DWeatherService.BuiltInPresets[0] : _draftWeather.Current, presets);
        _draftWeatherTransition = Scene3DWeatherService.TransitionTo(_draftWeatherTransition!, _draftWeather.Current);
        NotifyEnvironmentDraftChanged();
    }
    private sealed record EnvironmentCommit(bool Lighting, bool Sky, bool Weather, Dictionary<string, string> Files, CharacterAnimationCommit Animations, bool? SceneVisible);
    private EnvironmentCommit PrepareEnvironmentCommit()
    {
        static bool Same(object? left, object? right) => JsonSerializer.Serialize(left) == JsonSerializer.Serialize(right);
        var visibleChanged = _draftSceneVisible != _baselineSceneVisible;
        if (visibleChanged && _sceneVisible != _baselineSceneVisible) throw new InvalidDataException("Scene visibility changed outside the editor.");
        var lightChanged = !Same(_baselineLighting, _draftLighting);
        var skyChanged = !Same(_baselineSky, _draftSky);
        var weatherChanged = !Same(_baselineWeather, _draftWeather);
        if (lightChanged && !Same(_baselineLighting, _lighting.Settings)) throw new InvalidDataException("Lighting changed outside the editor.");
        if (skyChanged && !Same(_baselineSky, _sky.CaptureSettings())) throw new InvalidDataException("Sky changed outside the editor.");
        if (weatherChanged && !Same(_baselineWeather, _weather.CaptureSettings())) throw new InvalidDataException("Weather changed outside the editor.");
        var draft = _draft ?? throw new InvalidOperationException("No scene draft.");
        var baseline = _draftBaseline ?? throw new InvalidOperationException("No scene draft baseline.");
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        if (lightChanged) files.Add("lighting.json", JsonSerializer.Serialize(_draftLighting));
        if (skyChanged) { ValidateDraftSky(_draftSky!); files.Add("sky.json", JsonSerializer.Serialize(_draftSky)); }
        if (weatherChanged) files.Add("weather.json", JsonSerializer.Serialize(_draftWeather));
        if (draft.Any(item => item.Value != baseline[item.Key]))
        {
            var calibration = _characters.Slots.ToDictionary(state => state.Slot.ToString(), state =>
            {
                var proposed = draft[state.Slot]; var original = baseline[state.Slot];
                return new
                {
                    X = proposed.X != original.X ? proposed.X : state.OffsetX,
                    Y = proposed.Y != original.Y ? proposed.Y : state.OffsetY,
                    Z = proposed.Z != original.Z ? proposed.Z : state.OffsetZ,
                    Yaw = proposed.Yaw != original.Yaw ? proposed.Yaw : state.Yaw,
                    Scale = proposed.Scale != original.Scale ? proposed.Scale : state.Scale
                };
            });
            files.Add("character_calibration.json", JsonSerializer.Serialize(calibration));
        }
        return new(lightChanged, skyChanged, weatherChanged, files, PrepareCharacterAnimationCommit(files), visibleChanged ? _draftSceneVisible : null);
    }
    private static void ValidateDraftSky(Scene3DSkyService.SkySettings sky, bool validateFiles = true)
    {
        Scene3DSkyService.ValidateSettings(sky);
        if (sky.BackgroundKind is "Image" or "Panorama" || sky.BackgroundKind != null && sky.UseEnvironment && !sky.UseHdrEnvironment && !sky.UseCubeEnvironment)
        {
            if (sky.ImagePath == null) throw new InvalidDataException("Select a background image before enabling it.");
            if (validateFiles) GltfResourceManifest.ValidateLocalFile(sky.ImagePath);
        }
        if (sky.BackgroundKind == "Hdr" || sky.BackgroundKind == null && sky.ShowHdrBackground || sky.UseEnvironment && sky.UseHdrEnvironment)
        {
            if (sky.HdrPath == null) throw new InvalidDataException("Select an HDR resource before enabling it.");
            if (validateFiles) Scene3DSkyService.ValidateHdr(sky.HdrPath);
        }
        if (sky.BackgroundKind == "Cube" || sky.BackgroundKind == null && sky.ShowCubeBackground || sky.UseEnvironment && sky.UseCubeEnvironment)
        {
            if (sky.CubeFaces.Length != 6 || sky.CubeFaces.Any(path => path == null)) throw new InvalidDataException("Complete all six cube faces before enabling the skybox.");
            if (!validateFiles) return;
            var sizes = sky.CubeFaces.Select(path => Scene3DSkyService.ValidateCubeFace(path!)).ToArray();
            if (sizes.Any(size => size != sizes[0])) throw new InvalidDataException("Cube faces must have identical dimensions.");
        }
    }

    private void ApplyEnvironmentMemory(EnvironmentCommit commit)
    {
        if (commit.SceneVisible is { } visible) SetSceneVisible(visible);
        _characters.ApplyAnimationDraftMemory(commit.Animations.Entrance ? _draftEntrance : null, commit.Animations.Clips);
        if (commit.Lighting) _lighting.ApplyDraftMemory(_draftLighting!);
        if (commit.Sky) _sky.ApplyDraftMemory(_draftSky!);
        if (commit.Weather) _weather.ApplyDraftMemory(_draftWeather!);
    }
    private static (JsonObject Environment, string? Error) ProjectDraftEnvironment(
        Scene3DSkyService.SkySettings sky, Scene3DLightingSettings light, Scene3DWeatherTransition transition, bool transparent,
        Func<string?, bool, bool, JsonObject?> asset, Func<string?[], JsonArray?> cube)
    {
        var errors = new List<string>();
        try { ValidateDraftSky(sky, false); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or FormatException)
        { errors.Add(ex.Message); }
        JsonNode? Resource(Func<JsonNode?> create)
        {
            try { return create(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or KeyNotFoundException or NotSupportedException or FormatException)
            { errors.Add(ex.Message); return null; }
        }
        var result = new JsonObject
        {
            ["lighting"] = Node(new { ambient = light.Ambient, key = light.Key, fill = light.Fill, rim = light.Rim, spot = light.Spot, warmth = light.Warmth }),
            ["weather"] = Node(new { from = WeatherLayer(transition.From), to = WeatherLayer(transition.To), startedAt = transition.StartedAt,
                duration = transition.DurationMs, seed = transition.Seed, phaseX = transition.PhaseX, phaseY = transition.PhaseY, phaseZ = transition.PhaseZ }),
            ["background"] = new JsonObject
            {
                ["kind"] = sky.BackgroundKind, ["color"] = sky.Color, ["transparent"] = transparent,
                ["image"] = Resource(() => asset(sky.ImagePath, false, false)), ["hdr"] = Resource(() => asset(sky.HdrPath, false, true)),
                ["cube"] = Resource(() => cube(sky.CubeFaces)),
                ["panorama"] = sky.IsPanorama, ["useEnvironment"] = sky.UseEnvironment, ["rotation"] = sky.Rotation,
                ["brightness"] = sky.BackgroundIntensity, ["environmentIntensity"] = sky.EnvironmentIntensity,
                ["useHdrEnvironment"] = sky.UseHdrEnvironment, ["showHdrBackground"] = sky.ShowHdrBackground,
                ["useCubeEnvironment"] = sky.UseCubeEnvironment, ["showCubeBackground"] = sky.ShowCubeBackground
            }
        };
        return (result, errors.Count == 0 ? null : string.Join(Environment.NewLine, errors));
    }

    private void ClearEnvironmentDraft()
    {
        ClearCharacterAnimationDraft(); _draftSceneVisible = null;
        _baselineLighting = _draftLighting = null; _baselineSky = _draftSky = null; _baselineWeather = _draftWeather = null;
        _projectedDraftEnvironment = null; EnvironmentDraftError = null; _draftWeatherTransition = null;
    }
}
