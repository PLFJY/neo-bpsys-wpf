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
    private Scene3DRenderSettings? _baselineRendering;
    private Scene3DRenderSettings? _draftRendering;
    private string? _selectedLightIdDraft;
    private IReadOnlyList<Scene3DLightSettings> _nativeLightInfo = [];
    private Scene3DSkyService.SkySettings? _baselineSky;
    private Scene3DSkyService.SkySettings? _draftSky;
    private Scene3DWeatherService.Store? _baselineWeather;
    private Scene3DWeatherService.Store? _draftWeather;
    private long _environmentRevision;
    private Scene3DWeatherTransition? _draftWeatherTransition;
    private JsonObject? _projectedDraftEnvironment;
    internal string? EnvironmentDraftError { get; private set; }
    internal Scene3DLightingSettings? LightingDraft => _draftLighting;
    internal Scene3DRenderSettings? RenderingDraft => _draftRendering;
    internal string? SelectedLightIdDraft => _selectedLightIdDraft;
    internal IReadOnlyList<Scene3DLightSettings> NativeLightInfo => _nativeLightInfo;
    internal event EventHandler? NativeLightInfoChanged;
    internal Scene3DSkyService.SkySettings? SkyDraft => _draftSky;
    internal Scene3DWeatherPreset? WeatherDraft => _draftWeather?.Current;
    internal IReadOnlyList<Scene3DWeatherPreset> WeatherDraftPresets => _draftWeather == null ? []
        : Scene3DWeatherService.BuiltInPresets.Concat(_draftWeather.Presets).ToArray();

    private void BeginEnvironmentDraft()
    {
        BeginCharacterAnimationDraft();
        _baselineSceneVisible = _sceneVisible; _draftSceneVisible = _sceneVisible;
        _baselineLighting = _lighting.Settings.Clone(); _draftLighting = _baselineLighting.Clone();
        _baselineRendering = CloneRendering(_renderSettings.Settings); _draftRendering = CloneRendering(_baselineRendering);
        _selectedLightIdDraft = null;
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
    internal void SetRenderingDraft(Scene3DRenderSettings settings)
    {
        if (!IsEditing) return;
        try { Scene3DRenderSettingsService.ValidateDraft(settings); }
        catch (InvalidDataException) { return; }
        _draftRendering = CloneRendering(settings); NotifyEnvironmentDraftChanged();
    }
    internal void SelectLightDraft(string? id)
    {
        if (!IsEditing || id != null &&
            _draftRendering?.Lights.Any(light => light.Id == id) != true && _nativeLightInfo.All(light => light.Id != id)) return;
        if (_selectedLightIdDraft == id) return;
        _selectedLightIdDraft = id; _draftRevision++; DraftChanged?.Invoke(this, EventArgs.Empty);
    }

    private void ReceiveNativeLightInfo(JsonObject command)
    {
        if (command["sceneRevision"]?.GetValue<string>() is not { Length: >= 16 and <= 128 } revision ||
            command["lights"] is not JsonArray lights || lights.Count > 128) return;
        var parsed = new List<Scene3DLightSettings>(lights.Count);
        foreach (var node in lights)
        {
            if (node is not JsonObject value) return;
            var item = JsonSerializer.Deserialize<Scene3DLightSettings>(value.ToJsonString(), new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (item == null) return;
            parsed.Add(item);
        }
        try { Scene3DRenderSettingsService.ValidateDraft(new Scene3DRenderSettings { NativeLightOverrides = parsed }); }
        catch (InvalidDataException) { return; }
        void Apply()
        {
            if (revision != _publishedSceneAssetRevision) return;
            _nativeLightInfo = parsed;
            NotifyNativeLightInfoChanged();
            Queue();
        }
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.CheckAccess()) dispatcher.BeginInvoke((Action)Apply);
        else Apply();
    }

    private void ReceiveRendererStatus(JsonObject command)
    {
        var preset = command["preset"]?.GetValue<string>();
        if (preset is not ("Performance" or "Balanced" or "Quality" or "Extreme" or "Custom")) return;
        var maxTextureSize = command["maxTextureSize"]?.GetValue<int>() ?? 0;
        var shadowMapSize = command["shadowMapSize"]?.GetValue<int>() ?? 0;
        var profileShadowLimit = command["profileShadowLimit"]?.GetValue<int>() ?? -1;
        var pixelRatio = command["pixelRatio"]?.GetValue<double>() ?? double.NaN;
        if (maxTextureSize is < 0 or > 65536 || shadowMapSize is < 0 or > 65536 || profileShadowLimit is < 0 or > 16 ||
            !double.IsFinite(pixelRatio) || pixelRatio is < 0.25 or > 2) return;
        var status = new Scene3DRendererStatus(preset, maxTextureSize, shadowMapSize, pixelRatio, profileShadowLimit,
            command["halfFloatSupported"]?.GetValue<bool>() ?? false,
            command["postProcessingAvailable"]?.GetValue<bool>() ?? false,
            command["shadowsEnabled"]?.GetValue<bool>() ?? false,
            command["aoEnabled"]?.GetValue<bool>() ?? false,
            command["bloomEnabled"]?.GetValue<bool>() ?? false,
            command["dofEnabled"]?.GetValue<bool>() ?? false,
            command["pointShadowAllowed"]?.GetValue<bool>() ?? false);
        void Apply()
        {
            if (status == _rendererStatus) return;
            _rendererStatus = status;
            RendererStatusChanged?.Invoke(this, EventArgs.Empty);
        }
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.CheckAccess()) dispatcher.BeginInvoke((Action)Apply);
        else Apply();
    }

    private void NotifyNativeLightInfoChanged()
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.CheckAccess()) dispatcher.BeginInvoke((Action)(() => NativeLightInfoChanged?.Invoke(this, EventArgs.Empty)));
        else NativeLightInfoChanged?.Invoke(this, EventArgs.Empty);
    }
    private static Scene3DRenderSettings CloneRendering(Scene3DRenderSettings value) => JsonSerializer.Deserialize<Scene3DRenderSettings>(JsonSerializer.Serialize(value))!;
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
    private sealed record EnvironmentCommit(bool Lighting, bool Rendering, bool Sky, bool Weather, Dictionary<string, string> Files, CharacterAnimationCommit Animations, bool? SceneVisible);
    private EnvironmentCommit PrepareEnvironmentCommit()
    {
        static bool Same(object? left, object? right) => JsonSerializer.Serialize(left) == JsonSerializer.Serialize(right);
        var visibleChanged = _draftSceneVisible != _baselineSceneVisible;
        if (visibleChanged && _sceneVisible != _baselineSceneVisible) throw new InvalidDataException("Scene visibility changed outside the editor.");
        var lightChanged = !Same(_baselineLighting, _draftLighting);
        var renderingChanged = !Same(_baselineRendering, _draftRendering);
        var skyChanged = !Same(_baselineSky, _draftSky);
        var weatherChanged = !Same(_baselineWeather, _draftWeather);
        if (lightChanged && !Same(_baselineLighting, _lighting.Settings)) throw new InvalidDataException("Lighting changed outside the editor.");
        if (renderingChanged && !Same(_baselineRendering, _renderSettings.Settings)) throw new InvalidDataException("Rendering settings changed outside the editor.");
        if (skyChanged && !Same(_baselineSky, _sky.CaptureSettings())) throw new InvalidDataException("Sky changed outside the editor.");
        if (weatherChanged && !Same(_baselineWeather, _weather.CaptureSettings())) throw new InvalidDataException("Weather changed outside the editor.");
        var draft = _draft ?? throw new InvalidOperationException("No scene draft.");
        var baseline = _draftBaseline ?? throw new InvalidOperationException("No scene draft baseline.");
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        if (lightChanged) files.Add("lighting.json", JsonSerializer.Serialize(_draftLighting));
        if (renderingChanged) files.Add("rendering.json", Scene3DRenderSettingsService.SerializeSettings(_draftRendering!));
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
        return new(lightChanged, renderingChanged, skyChanged, weatherChanged, files, PrepareCharacterAnimationCommit(files), visibleChanged ? _draftSceneVisible : null);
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
        if (commit.Rendering) _renderSettings.ApplyDraftMemory(_draftRendering!);
        if (commit.Sky) _sky.ApplyDraftMemory(_draftSky!);
        if (commit.Weather) _weather.ApplyDraftMemory(_draftWeather!);
    }
    private (JsonObject Environment, string? Error) ProjectDraftEnvironment(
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
            ["rendering"] = Node(new { lightingMode = _draftRendering!.LightingMode, lights = _draftRendering.Lights.Select(light => new { id = light.Id, name = light.Name,
                type = light.Type, enabled = light.Enabled, color = light.Color, groundColor = light.GroundColor, intensity = light.Intensity, position = light.Position,
                target = light.Target, distance = light.Distance, decay = light.Decay, angle = light.Angle, penumbra = light.Penumbra, castShadow = light.CastShadow }),
                nativeLightOverrides = _draftRendering.NativeLightOverrides.Select(light => new { id = light.Id, name = light.Name,
                    type = light.Type, enabled = light.Enabled, color = light.Color, groundColor = light.GroundColor, intensity = light.Intensity, position = light.Position,
                    target = light.Target, distance = light.Distance, decay = light.Decay, angle = light.Angle, penumbra = light.Penumbra, castShadow = light.CastShadow }),
                nativeLights = _nativeLightInfo.Select(light => new { id = light.Id, name = light.Name, type = light.Type,
                    enabled = light.Enabled, color = light.Color, groundColor = light.GroundColor, intensity = light.Intensity, position = light.Position, target = light.Target,
                    distance = light.Distance, decay = light.Decay, angle = light.Angle, penumbra = light.Penumbra, castShadow = light.CastShadow }),
                shadowsEnabled = _draftRendering.ShadowsEnabled, shadowMapSize = _draftRendering.ShadowMapSize, shadowBias = _draftRendering.ShadowBias,
                shadowNormalBias = _draftRendering.ShadowNormalBias, shadowRadius = _draftRendering.ShadowRadius, shadowIntensity = _draftRendering.ShadowIntensity, shadowCoverage = _draftRendering.ShadowCoverage,
                shadowCenterMode = _draftRendering.ShadowCenterMode, shadowCenter = _draftRendering.ShadowCenter, shadowNear = _draftRendering.ShadowNear, shadowFar = _draftRendering.ShadowFar,
                fogMode = _draftRendering.FogMode, fogColor = _draftRendering.FogColor, fogNear = _draftRendering.FogNear, fogFar = _draftRendering.FogFar, fogDensity = _draftRendering.FogDensity,
                toneMapping = _draftRendering.ToneMapping, exposure = _draftRendering.Exposure, contrast = _draftRendering.Contrast, saturation = _draftRendering.Saturation,
                colorTemperature = _draftRendering.ColorTemperature, hueShift = _draftRendering.HueShift, vignetteEnabled = _draftRendering.VignetteEnabled,
                vignetteStrength = _draftRendering.VignetteStrength, vignetteRadius = _draftRendering.VignetteRadius, vignetteSoftness = _draftRendering.VignetteSoftness,
                bloomEnabled = _draftRendering.BloomEnabled, bloomStrength = _draftRendering.BloomStrength,
                bloomThreshold = _draftRendering.BloomThreshold, bloomRadius = _draftRendering.BloomRadius, aoEnabled = _draftRendering.AoEnabled, aoIntensity = _draftRendering.AoIntensity, aoRadius = _draftRendering.AoRadius,
                dofEnabled = _draftRendering.DofEnabled, dofFocusDistance = _draftRendering.DofFocusDistance, dofAperture = _draftRendering.DofAperture, dofMaxBlur = _draftRendering.DofMaxBlur,
                dofAutoFocus = _draftRendering.DofAutoFocus, dofFocusMode = _draftRendering.DofFocusMode, dofFocusSlot = _draftRendering.DofFocusSlot,
                dofFocusPoint = _draftRendering.DofFocusPoint }),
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
        _baselineLighting = _draftLighting = null; _baselineRendering = _draftRendering = null; _selectedLightIdDraft = null; _baselineSky = _draftSky = null; _baselineWeather = _draftWeather = null;
        _projectedDraftEnvironment = null; EnvironmentDraftError = null; _draftWeatherTransition = null;
    }
}

internal sealed record Scene3DRendererStatus(string Preset, int MaxTextureSize, int ShadowMapSize, double PixelRatio, int ProfileShadowLimit,
    bool HalfFloatSupported, bool PostProcessingAvailable, bool ShadowsEnabled, bool AoEnabled, bool BloomEnabled, bool DofEnabled, bool PointShadowAllowed);
