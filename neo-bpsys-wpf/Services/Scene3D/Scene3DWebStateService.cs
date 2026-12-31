using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Media.Media3D;
using Microsoft.Extensions.Logging;
using neo_bpsys_wpf.Core;
using neo_bpsys_wpf.Core.Abstractions.Services;
using neo_bpsys_wpf.Core.Models.Scene3D;

namespace neo_bpsys_wpf.Services.Scene3D;

/// <summary>将 C# 业务状态投影至 Web 协议，并校验预览端的编辑请求。</summary>
public sealed partial class Scene3DWebStateService : IDisposable
{
    private readonly Scene3DHostService _host;
    private readonly Scene3DCameraService _camera;
    private readonly Scene3DCharacterService _characters;
    private readonly CharacterModelCatalog _catalog;
    private readonly Scene3DContentService _content;
    private readonly Scene3DLightingService _lighting;
    private readonly Scene3DRenderSettingsService _renderSettings;
    private readonly Scene3DSceneTransformService _sceneTransform;
    private readonly Scene3DSkyService _sky;
    private readonly Scene3DWeatherService _weather;
    private readonly ISettingsHostService _settings;
    private readonly ILogger<Scene3DWebStateService> _logger;
    private readonly Dictionary<string, (JsonObject Asset, Dictionary<string, string> Files, Dictionary<string, (long Length, long Ticks)> Stamps)> _assetCache = new();
    private readonly HashSet<string> _failedCharacterAssets = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _appliedSceneAnchorRevisions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _cubeFaceSizes = new(StringComparer.OrdinalIgnoreCase);
    private bool _queued;
    private bool _committingDraft;
    private Task _projection = Task.CompletedTask;
    private long _projectionRevision;
    private bool _disposed;
    private bool _enabled;
    private string? _publishedSceneAssetRevision;
    private bool _sceneVisible = true;
    private long _cameraSampledAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private double _movementSpeed = 3;
    private Scene3DRendererStatus? _rendererStatus;
    /// <summary>同步工作台现有的自由移动速度选项。</summary>
    /// <param name="speed">每秒移动距离。</param>
    public void SetMovementSpeed(double speed)
    {
        if (!double.IsFinite(speed) || speed <= 0) return;
        _movementSpeed = speed; Queue();
    }

    /// <summary>设置场景模型及默认地面的显示状态，保持角色与相机可用。</summary>
    /// <param name="visible">是否显示场景。</param>
    public void SetSceneVisible(bool visible)
    {
        if (_sceneVisible == visible) return;
        _sceneVisible = visible; Queue(); OutputOptionsChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>场景模型及默认地面是否显示。</summary>
    public bool SceneVisible => _sceneVisible;

    /// <summary>输出选项改变后请求重新投影业务状态。</summary>
    public void RefreshOutputSettings() { Queue(); OutputOptionsChanged?.Invoke(this, EventArgs.Empty); }

    /// <summary>场景显示或输出选项发生变化。</summary>
    public event EventHandler? OutputOptionsChanged;

    /// <summary>创建状态桥接；仅显式启用时开始发布。</summary>
    /// <param name="host">独立 Web Host。</param>
    /// <param name="camera">共享相机。</param>
    /// <param name="characters">BP 角色与校准。</param>
    /// <param name="content">场景管理。</param>
    /// <param name="lighting">灯光状态。</param>
    /// <param name="configurations">场景级配置存储。</param>
    /// <param name="renderSettings">场景渲染设置。</param>
    /// <param name="sceneTransform">按场景保存的整体变换。</param>
    /// <param name="sky">天空状态。</param>
    /// <param name="weather">天气状态。</param>
    /// <param name="settings">配置。</param>
    /// <param name="logger">状态投影错误日志。</param>
    public Scene3DWebStateService(Scene3DHostService host, Scene3DCameraService camera,
        Scene3DCharacterService characters, CharacterModelCatalog catalog, Scene3DContentService content, Scene3DLightingService lighting, Scene3DRenderSettingsService renderSettings,
        Scene3DSceneTransformService sceneTransform, Scene3DSkyService sky, Scene3DWeatherService weather, ISettingsHostService settings,
        ILogger<Scene3DWebStateService> logger)
    {
        _host = host; _camera = camera; _characters = characters; _catalog = catalog; _content = content;
        _lighting = lighting; _renderSettings = renderSettings; _sceneTransform = sceneTransform; _sky = sky; _weather = weather; _settings = settings; _logger = logger;
        camera.CameraStateChanged += CameraChanged;
        camera.TransitionChanged += Changed;
        characters.SlotModelChanged += ModelChanged;
        characters.SlotTransformsChanged += Changed;
        content.ConfigurationReloaded += SceneChanged;
        content.SceneChanged += SceneChanged; lighting.Changed += Changed; _renderSettings.Changed += Changed; sceneTransform.Changed += Changed; sky.Changed += Changed; weather.Changed += Changed;
        host.EditRequested += Edit;
    }

    /// <summary>预览点击角色后的槽位选择通知。</summary>
    public event EventHandler<Scene3DCharacterSlot>? SlotSelected;

    /// <summary>工作台预览端报告的实际渲染能力与效果状态。</summary>
    internal Scene3DRendererStatus? RendererStatus => _rendererStatus;
    /// <summary>工作台预览端渲染能力或生效效果状态变化。</summary>
    internal event EventHandler? RendererStatusChanged;

    /// <summary>以共同时间基准重播五个角色的入场动作。</summary>
    public void ReplayEntrance()
    {
        if (IsEditing) ReplayDraftEntrance(); else _characters.ReplayEntrance();
    }

    /// <summary>发布完整状态并按需启动 Host，重试时也可调用。</summary>
    /// <returns>启动流程任务。</returns>
    public async Task StartAsync()
    {
        _enabled = true;
        await RequestProjectionAsync();
        if (Error != null) throw new IOException(Error);
        await _host.StartAsync();
    }

    private void CameraChanged(object? sender, CameraState state)
    { _cameraSampledAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); Queue(); }
    private void Changed(object? sender, EventArgs args) => Queue();
    private void SceneChanged(object? sender, EventArgs args) { FinishDraft(false); Queue(); }
    private void ModelChanged(object? sender, Scene3DCharacterSlot slot)
    { Queue(); if (IsEditing) { StartPendingDraftEntrance(); DraftChanged?.Invoke(this, EventArgs.Empty); } }
    private void Queue()
    {
        if (!_enabled || _disposed || _committingDraft) return;
        _ = RequestProjectionAsync();
    }

    private Task RequestProjectionAsync()
    {
        _projectionRevision++;
        _queued = true;
        if (_projection.IsCompleted) _projection = DrainProjectionsAsync();
        return _projection;
    }

    private async Task DrainProjectionsAsync()
    {
        // 资源扫描与复制串行在后台执行；期间的状态变化合并为下一份最新快照。
        await Task.Yield();
        while (_queued && !_disposed)
        {
            _queued = false;
            var revision = _projectionRevision;
            try { await CaptureAsync(revision); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
            {
                if (Error != ex.Message)
                {
                    _logger.LogError(ex, "Scene3D state projection failed");
                    Error = ex.Message;
                    ProjectionFailed?.Invoke(this, EventArgs.Empty);
                }
            }
        }
    }

    /// <summary>最近一次资源状态投影失败的原因。</summary>
    public string? Error { get; private set; }
    /// <summary>状态投影失败后在 UI 线程通知，旧业务选择保持不变。</summary>
    public event EventHandler? ProjectionFailed;

    /// <summary>场景或背景资源不可用时的说明；不阻止其他状态发布。</summary>
    public string? ResourceWarning { get; private set; }
    /// <summary>资源警告发生变化。</summary>
    public event EventHandler? ResourceWarningChanged;

    private static JsonNode Node(object value) => JsonSerializer.SerializeToNode(value)!;
    private static object CustomQualityNode(neo_bpsys_wpf.Core.Models.Scene3DCustomRenderQuality value) => new
    {
        shadowMapSize = value.ShadowMapSize, shadowLightLimit = value.ShadowLightLimit, aoSamples = value.AoSamples,
        aoDenoiseSamples = value.AoDenoiseSamples, postProcessingScale = value.PostProcessingScale,
        bloomAllowed = value.BloomAllowed, dofAllowed = value.DofAllowed, pointShadowAllowed = value.PointShadowAllowed
    };

    private JsonNode RenderSettingsNode()
    {
        var value = _renderSettings.Settings;
        return Node(new { lightingMode = value.LightingMode, lights = value.Lights.Select(light => new { id = light.Id, name = light.Name,
            type = light.Type, enabled = light.Enabled, color = light.Color, groundColor = light.GroundColor, intensity = light.Intensity, position = light.Position,
            target = light.Target, distance = light.Distance, decay = light.Decay, angle = light.Angle, penumbra = light.Penumbra, castShadow = light.CastShadow }),
            nativeLightOverrides = value.NativeLightOverrides.Select(light => new { id = light.Id, name = light.Name,
                type = light.Type, enabled = light.Enabled, color = light.Color, groundColor = light.GroundColor, intensity = light.Intensity, position = light.Position,
                target = light.Target, distance = light.Distance, decay = light.Decay, angle = light.Angle, penumbra = light.Penumbra, castShadow = light.CastShadow }),
            nativeLights = _nativeLightInfo.Select(light => new { id = light.Id, name = light.Name,
                type = light.Type, enabled = light.Enabled, color = light.Color, groundColor = light.GroundColor, intensity = light.Intensity, position = light.Position,
                target = light.Target, distance = light.Distance, decay = light.Decay, angle = light.Angle, penumbra = light.Penumbra, castShadow = light.CastShadow }),
            shadowsEnabled = value.ShadowsEnabled, shadowMapSize = value.ShadowMapSize, shadowBias = value.ShadowBias,
            shadowNormalBias = value.ShadowNormalBias, shadowRadius = value.ShadowRadius, shadowIntensity = value.ShadowIntensity, shadowCoverage = value.ShadowCoverage,
            shadowCenterMode = value.ShadowCenterMode, shadowCenter = value.ShadowCenter, shadowNear = value.ShadowNear, shadowFar = value.ShadowFar,
            fogMode = value.FogMode, fogColor = value.FogColor, fogNear = value.FogNear, fogFar = value.FogFar, fogDensity = value.FogDensity,
            toneMapping = value.ToneMapping, exposure = value.Exposure, contrast = value.Contrast, saturation = value.Saturation, colorTemperature = value.ColorTemperature, hueShift = value.HueShift,
            vignetteEnabled = value.VignetteEnabled, vignetteStrength = value.VignetteStrength, vignetteRadius = value.VignetteRadius, vignetteSoftness = value.VignetteSoftness, bloomEnabled = value.BloomEnabled, bloomStrength = value.BloomStrength,
            bloomThreshold = value.BloomThreshold, bloomRadius = value.BloomRadius, aoEnabled = value.AoEnabled, aoIntensity = value.AoIntensity, aoRadius = value.AoRadius,
            dofEnabled = value.DofEnabled, dofFocusDistance = value.DofFocusDistance, dofAperture = value.DofAperture, dofMaxBlur = value.DofMaxBlur,
            dofAutoFocus = value.DofAutoFocus, dofFocusMode = value.DofFocusMode, dofFocusSlot = value.DofFocusSlot,
            dofFocusPoint = value.DofFocusPoint });
    }
    private static double[] Vector(Vector3D value) => [value.X, value.Y, value.Z];
    private static double[] Point(Point3D value) => [value.X, value.Y, value.Z];
    private static object WeatherLayer(Scene3DWeatherLayer value) => new
    {
        rain = value.Rain, snow = value.Snow, fallSpeed = value.FallSpeed, windX = value.WindX,
        windZ = value.WindZ, ambientMultiplier = value.AmbientMultiplier, fogDensity = value.FogDensity
    };

    private async Task CaptureAsync(long revision)
    {
        if (_disposed || !_settings.Settings.IsScene3DEnabled) return;
        var camera = _camera.GetCurrentState();
        var fade = _camera.Fade;
        var cameraCut = _camera.CameraCutRevision;
        var light = _lighting.Settings;
        var sceneTransform = _sceneTransform.Settings;
        var sampledAt = _cameraSampledAt;
        var visible = _sceneVisible;
        var sceneFile = _settings.Settings.Scene3DSceneFile;
        var skyPath = _sky.ImagePath;
        var hdrPath = _sky.HdrPath;
        var cubeFaces = _sky.CubeFaces.ToArray();
        var showCubeBackground = _sky.ShowCubeBackground;
        var useCubeEnvironment = _sky.UseCubeEnvironment;
        var useHdrEnvironment = _sky.UseHdrEnvironment;
        var showHdrBackground = _sky.ShowHdrBackground;
        var skyPanorama = _sky.IsPanorama;
        var skyEnvironment = _sky.UseEnvironment;
        var skyRotation = _sky.Rotation;
        var skyBrightness = _sky.BackgroundIntensity;
        var skyBackground = _sky.CaptureSettings();
        var skyEnvironmentIntensity = _sky.EnvironmentIntensity;
        var transparent = _settings.Settings.Scene3DTransparentBackground;
        var previewFps = _settings.Settings.Scene3DPreviewFps;
        var outputFps = _settings.Settings.Scene3DOutputFps;
        var previewRatio = _settings.Settings.Scene3DPreviewPixelRatio;
        var outputRatio = _settings.Settings.Scene3DOutputPixelRatio;
        var movementSpeed = _movementSpeed;
        var entrance = _characters.EntranceSettings;
        var weather = _weather.Transition;
        var draftSky = IsEditing ? _draftSky?.Copy() : null;
        var draftLight = _draftLighting?.Clone(); var draftWeather = _draftWeatherTransition;
        var draftEpoch = _editEpoch; var environmentRevision = _environmentRevision;
        var slots = _characters.Slots.Select(slot =>
        {
            return new { slot.Slot, slot.ModelPath, slot.ModelGeneration, CharacterId = slot.Entry?.CharacterId, slot.OffsetX, slot.OffsetY, slot.OffsetZ,
                slot.Yaw, slot.ModelYawOffset, slot.Scale, slot.AnimationClipIndex, slot.EntranceClipIndex, slot.AnimationStartedAt, slot.EntranceStartedAt, slot.EntranceEventId };
        }).ToArray();
        var result = await Task.Run(() =>
        {
            var usedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var usedCubeKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var assets = new JsonObject();
            var warnings = new List<string>();
            JsonObject? Asset(string? path, bool model, bool hdr = false, CharacterModelCatalog.ModelCalibration? calibration = null)
            {
                if (path == null) return null;
                if (!File.Exists(path)) throw new FileNotFoundException("Selected Scene3D resource is missing.", path);
                var info = new FileInfo(path);
                var key = info.FullName + "|" + info.Length + "|" + info.LastWriteTimeUtc.Ticks + "|" + (calibration == null ? "" : JsonSerializer.Serialize(calibration));
                usedKeys.Add(key);
                if (_assetCache.TryGetValue(key, out var previous) && previous.Stamps.Any(item =>
                {
                    var current = new FileInfo(item.Key);
                    return !current.Exists || current.Length != item.Value.Length || current.LastWriteTimeUtc.Ticks != item.Value.Ticks;
                })) _assetCache.Remove(key);
                if (!_assetCache.TryGetValue(key, out var cached))
                {
                    if (hdr) Scene3DSkyService.ValidateHdr(path);
                    else GltfResourceManifest.ValidateLocalFile(path);
                    var token = Guid.NewGuid().ToString("N");
                    var authorizedPath = info.FullName;
                    // 既有天空设置允许用户图片路径；仅在使用 Web 输出时生成托管副本，不重写设置。
                    if (!model)
                    {
                        var directory = Path.Combine(AppConstants.AppDataPath, "Scene3D", "WebAssets");
                        Directory.CreateDirectory(directory);
                        authorizedPath = Path.Combine(directory, token + info.Extension.ToLowerInvariant());
                        File.Copy(info.FullName, authorizedPath);
                    }
                    var files = new Dictionary<string, string> { [token] = authorizedPath };
                    var resources = new JsonObject();
                    var format = hdr || !model ? "image" : Path.GetExtension(path).Equals(".pmx", StringComparison.OrdinalIgnoreCase) ? "pmx" : "gltf";
                    if (model && format == "gltf")
                    {
                        using var document = GltfResourceManifest.ReadDocument(path);
                        foreach (var relative in GltfResourceManifest.GetExternalResources(document.RootElement))
                        {
                            var dependency = GltfResourceManifest.GetResourcePath(info.DirectoryName!, relative);
                            GltfResourceManifest.ValidateLocalFile(dependency);
                            var dependencyToken = Guid.NewGuid().ToString("N");
                            files[dependencyToken] = dependency;
                            resources[relative] = "/scene-assets/" + dependencyToken;
                        }
                    }
                    else if (model && format == "pmx")
                    {
                        var sceneRoot = Path.Combine(AppConstants.AppDataPath, "Scene3D", "Scenes");
                        var packageId = Path.GetRelativePath(sceneRoot, info.FullName).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
                        var packageRoot = GltfResourceManifest.GetResourcePath(sceneRoot, packageId);
                        foreach (var dependency in Directory.EnumerateFiles(packageRoot, "*", SearchOption.AllDirectories))
                        {
                            var extension = Path.GetExtension(dependency).ToLowerInvariant();
                            if (extension is not (".png" or ".jpg" or ".jpeg" or ".webp" or ".bmp" or ".tga" or ".dds" or ".spa" or ".sph")) continue;
                            var relative = Path.GetRelativePath(info.DirectoryName!, dependency).Replace('\\', '/');
                            GltfResourceManifest.ValidateLocalFile(dependency);
                            var dependencyToken = Guid.NewGuid().ToString("N");
                            files[dependencyToken] = dependency;
                            resources[relative] = "/scene-assets/" + dependencyToken;
                        }
                    }
                    var stamps = files.Values.Distinct(StringComparer.OrdinalIgnoreCase).ToDictionary(file => file, file =>
                    {
                        var stamp = new FileInfo(file);
                        return (stamp.Length, stamp.LastWriteTimeUtc.Ticks);
                    });
                    var asset = new JsonObject { ["url"] = "/scene-assets/" + token, ["revision"] = token, ["format"] = format, ["resources"] = resources };
                    if (calibration != null) asset["calibration"] = Node(new
                    {
                        modelScaleMultiplier = calibration.ModelScaleMultiplier,
                        modelYOffset = calibration.ModelYOffset,
                        modelYawOffset = calibration.ModelYawOffset
                    });
                    cached = (asset, files, stamps);
                    _assetCache[key] = cached;
                }
                foreach (var item in cached.Files) assets[item.Key] = item.Value;
                return (JsonObject)cached.Asset.DeepClone();
            }
            JsonArray? Cube(string?[] faces)
            {
                if (faces.Length != 6 || faces.Any(path => path == null)) return null;
                var sizes = faces.Select(path =>
                {
                    var file = new FileInfo(path!);
                    if (!file.Exists) throw new FileNotFoundException("Selected cube face is missing.", path);
                    var faceKey = file.FullName + "|" + file.Length + "|" + file.LastWriteTimeUtc.Ticks;
                    usedCubeKeys.Add(faceKey);
                    if (!_cubeFaceSizes.TryGetValue(faceKey, out var size)) _cubeFaceSizes[faceKey] = size = Scene3DSkyService.ValidateCubeFace(path!);
                    return size;
                }).ToArray();
                if (sizes.Any(size => size != sizes[0])) throw new InvalidDataException("Cube faces must have identical dimensions.");
                return new JsonArray(faces.Select(path => (JsonNode?)Asset(path, false)).ToArray());
            }
            var characters = new JsonArray();
            var characterErrors = new List<(Scene3DCharacterSlot Slot, long Generation, string Error)>();
            foreach (var slot in slots)
            {
                JsonObject? model = null;
                var characterError = "";
                if (slot.ModelPath is { } modelPath)
                {
                    try
                    {
                        model = Asset(modelPath, true, calibration: _catalog.CalibrationFor(slot.CharacterId));
                        _failedCharacterAssets.Remove(modelPath);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or KeyNotFoundException)
                    {
                        characterError = ex.Message;
                        if (_failedCharacterAssets.Add(modelPath))
                            _logger.LogWarning(ex, "Scene3D character asset unavailable: {Path}", modelPath);
                    }
                }
                characterErrors.Add((slot.Slot, slot.ModelGeneration, characterError));
                characters.Add(new JsonObject
                {
                    ["slot"] = (int)slot.Slot, ["generation"] = slot.ModelGeneration, ["model"] = model,
                    ["position"] = Node(new[] { slot.OffsetX, slot.OffsetY, slot.OffsetZ }),
                    ["yaw"] = slot.Yaw, ["scale"] = slot.Scale,
                    ["animation"] = Node(new { clipIndex = slot.AnimationClipIndex, startedAt = slot.AnimationStartedAt, speed = 1, playing = true }),
                    ["entrance"] = Node(new { eventId = slot.EntranceEventId, startedAt = slot.EntranceStartedAt, duration = entrance.DurationMs,
                        effect = entrance.Effect.ToString(), easing = entrance.Easing.ToString(),
                        clipIndex = slot.EntranceClipIndex, playAnimation = entrance.PlayCharacterAnimation })
                });
            }
            JsonObject? sceneAsset = null;
            JsonObject? backgroundAsset = null;
            JsonObject? hdrAsset = null;
            JsonArray? cubeAssets = null;
            var sceneUnavailable = false;
            try
            {
                var scenePath = sceneFile is { Length: > 0 } file
                    ? GltfResourceManifest.GetResourcePath(Path.Combine(AppConstants.AppDataPath, "Scene3D", "Scenes"), file)
                    : Path.Combine(AppContext.BaseDirectory, "Resources", "Scene3D", "DefaultStage", "scene.glb");
                if (!File.Exists(scenePath)) scenePath = null;
                sceneAsset = Asset(scenePath, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or KeyNotFoundException)
            {
                sceneUnavailable = true;
                warnings.Add(ex.Message);
            }
            try { ValidateDraftSky(skyBackground, false); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or FormatException)
            { warnings.Add(ex.Message); }
            try { backgroundAsset = Asset(skyPath, false); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or KeyNotFoundException)
            { warnings.Add(ex.Message); }
            try { hdrAsset = Asset(hdrPath, false, hdr: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or KeyNotFoundException)
            { warnings.Add(ex.Message); }
            if (cubeFaces.Length == 6 && cubeFaces.All(path => path != null))
            {
                try
                {
                    cubeAssets = Cube(cubeFaces);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or KeyNotFoundException or NotSupportedException or FormatException)
                { warnings.Add(ex.Message); }
            }
            var state = new JsonObject
            {
                ["scene"] = sceneAsset, ["sceneTransform"] = Node(new { position = new[] { sceneTransform.X, sceneTransform.Y, sceneTransform.Z },
                    rotation = new[] { sceneTransform.Pitch, sceneTransform.Yaw, sceneTransform.Roll }, scale = sceneTransform.Scale }),
                ["sceneUnavailable"] = sceneUnavailable, ["sceneVisible"] = visible, ["characters"] = characters,
                ["cameraCut"] = cameraCut,
                ["cameraFade"] = fade == null ? null : Node(new { startedAt = fade.StartedAt, duration = fade.DurationMs, easing = fade.Easing.ToString(), samples = fade.Samples }),
                ["camera"] = Node(new { sampledAt = sampledAt, position = Point(camera.Position), lookDirection = Vector(camera.LookDirection), upDirection = Vector(camera.UpDirection), horizontalFov = camera.FieldOfView,
                    shotDofMode = _camera.ActiveShot?.DofMode?.ToString(), shotTarget = _camera.ActiveShot?.Target?.ToString(),
                    shotFocusPoint = _camera.ActiveShot?.Target == CameraShotTarget.Point ? Point(_camera.ActiveShot.TargetPoint) : null }),
                ["lighting"] = Node(new { ambient = light.Ambient, key = light.Key, fill = light.Fill, rim = light.Rim, spot = light.Spot, warmth = light.Warmth }),
                ["rendering"] = RenderSettingsNode(),
                ["weather"] = Node(new { from = WeatherLayer(weather.From), to = WeatherLayer(weather.To), startedAt = weather.StartedAt, duration = weather.DurationMs, seed = weather.Seed, phaseX = weather.PhaseX, phaseY = weather.PhaseY, phaseZ = weather.PhaseZ }),
                ["background"] = new JsonObject { ["kind"] = skyBackground.BackgroundKind, ["color"] = skyBackground.Color, ["transparent"] = transparent, ["image"] = backgroundAsset,
                    ["panorama"] = skyPanorama, ["useEnvironment"] = skyEnvironment, ["rotation"] = skyRotation,
                    ["brightness"] = skyBrightness, ["environmentIntensity"] = skyEnvironmentIntensity,
                    ["hdr"] = hdrAsset, ["useHdrEnvironment"] = useHdrEnvironment, ["showHdrBackground"] = showHdrBackground,
                    ["cube"] = cubeAssets, ["useCubeEnvironment"] = useCubeEnvironment, ["showCubeBackground"] = showCubeBackground },
                ["quality"] = Node(new { previewFps = previewFps, outputFps = outputFps, previewPixelRatio = previewRatio, outputPixelRatio = outputRatio,
                    previewPreset = _settings.Settings.Scene3DPreviewQualityPreset, outputPreset = _settings.Settings.Scene3DOutputQualityPreset,
                    previewCustom = CustomQualityNode(_settings.Settings.Scene3DPreviewCustomQuality), outputCustom = CustomQualityNode(_settings.Settings.Scene3DOutputCustomQuality) }),
                ["interaction"] = Node(new { movementSpeed })
            };
            JsonObject? previewEnvironment = null; string? previewEnvironmentError = null;
            if (draftSky != null && draftLight != null && draftWeather != null)
                (previewEnvironment, previewEnvironmentError) = ProjectDraftEnvironment(draftSky, draftLight, draftWeather,
                    transparent, (path, model, hdr) => Asset(path, model, hdr), Cube);
            foreach (var key in _cubeFaceSizes.Keys.Where(key => !usedCubeKeys.Contains(key)).ToArray()) _cubeFaceSizes.Remove(key);
            foreach (var unused in _assetCache.Keys.Where(key => !usedKeys.Contains(key)).ToArray()) _assetCache.Remove(unused);
            return (State: state, Assets: assets, PreviewEnvironment: previewEnvironment, PreviewEnvironmentError: previewEnvironmentError, CharacterErrors: characterErrors, Warning: warnings.Count == 0 ? null : string.Join(Environment.NewLine, warnings));
        });
        if (!_disposed && revision == _projectionRevision && _settings.Settings.IsScene3DEnabled)
        {
            var sceneAssetRevision = result.State["scene"]?["revision"]?.GetValue<string>();
            if (_publishedSceneAssetRevision != sceneAssetRevision)
            {
                _publishedSceneAssetRevision = sceneAssetRevision;
                if (_nativeLightInfo.Count > 0) { _nativeLightInfo = []; NotifyNativeLightInfoChanged(); }
            }
            Error = null;
            foreach (var item in result.CharacterErrors)
                _characters.SetProjectionError(item.Slot, item.Generation, item.Error);
            _host.Publish(result.State, result.Assets);
            if (IsEditing && draftEpoch == _editEpoch && environmentRevision == _environmentRevision &&
                (!JsonNode.DeepEquals(_projectedDraftEnvironment, result.PreviewEnvironment) || EnvironmentDraftError != result.PreviewEnvironmentError))
            {
                _projectedDraftEnvironment = result.PreviewEnvironment; EnvironmentDraftError = result.PreviewEnvironmentError;
                DraftChanged?.Invoke(this, EventArgs.Empty);
            }
            if (ResourceWarning != result.Warning)
            {
                ResourceWarning = result.Warning;
                ResourceWarningChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    /// <summary>分离所有业务及通信事件。</summary>
    public void Dispose()
    {
        _disposed = true; _camera.CameraStateChanged -= CameraChanged;
        _characters.SlotModelChanged -= ModelChanged; _characters.SlotTransformsChanged -= Changed;
        _camera.TransitionChanged -= Changed;
        _content.ConfigurationReloaded -= SceneChanged;
        _content.SceneChanged -= SceneChanged; _lighting.Changed -= Changed; _renderSettings.Changed -= Changed; _sceneTransform.Changed -= Changed;
        _sky.Changed -= Changed; _weather.Changed -= Changed; _host.EditRequested -= Edit;
    }
}
