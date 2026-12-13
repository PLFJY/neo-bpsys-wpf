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
public sealed class Scene3DWebStateService : IDisposable
{
    private readonly Scene3DHostService _host;
    private readonly Scene3DCameraService _camera;
    private readonly Scene3DCharacterService _characters;
    private readonly Scene3DContentService _content;
    private readonly Scene3DLightingService _lighting;
    private readonly Scene3DSkyService _sky;
    private readonly ISettingsHostService _settings;
    private readonly ILogger<Scene3DWebStateService> _logger;
    private readonly Dictionary<string, (JsonObject Asset, Dictionary<string, string> Files, Dictionary<string, (long Length, long Ticks)> Stamps)> _assetCache = new();
    private bool _queued;
    private Task _projection = Task.CompletedTask;
    private long _projectionRevision;
    private bool _disposed;
    private bool _enabled;
    private bool _sceneVisible = true;
    private long _cameraSampledAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private double _movementSpeed = 3;

    /// <summary>同步工作台现有的自由移动速度选项。</summary>
    /// <param name="speed">每秒移动距离。</param>
    public void SetMovementSpeed(double speed)
    {
        if (!double.IsFinite(speed) || speed <= 0) return;
        _movementSpeed = speed; Queue();
    }

    /// <summary>设置场景模型及默认地面的显示状态，保持角色与相机可用。</summary>
    /// <param name="visible">是否显示场景。</param>
    public void SetSceneVisible(bool visible) { _sceneVisible = visible; Queue(); }

    /// <summary>输出选项改变后请求重新投影业务状态。</summary>
    public void RefreshOutputSettings() => Queue();

    /// <summary>创建状态桥接；仅显式启用时开始发布。</summary>
    /// <param name="host">独立 Web Host。</param>
    /// <param name="camera">共享相机。</param>
    /// <param name="characters">BP 角色与校准。</param>
    /// <param name="content">场景管理。</param>
    /// <param name="lighting">灯光状态。</param>
    /// <param name="sky">天空状态。</param>
    /// <param name="settings">配置。</param>
    /// <param name="logger">状态投影错误日志。</param>
    public Scene3DWebStateService(Scene3DHostService host, Scene3DCameraService camera,
        Scene3DCharacterService characters, Scene3DContentService content, Scene3DLightingService lighting,
        Scene3DSkyService sky, ISettingsHostService settings, ILogger<Scene3DWebStateService> logger)
    {
        _host = host; _camera = camera; _characters = characters; _content = content;
        _lighting = lighting; _sky = sky; _settings = settings; _logger = logger;
        camera.CameraStateChanged += CameraChanged;
        characters.SlotModelChanged += ModelChanged;
        characters.SlotTransformsChanged += Changed;
        content.SceneChanged += Changed; lighting.Changed += Changed; sky.Changed += Changed;
        host.EditRequested += Edit;
    }

    /// <summary>预览点击角色后的槽位选择通知。</summary>
    public event EventHandler<Scene3DCharacterSlot>? SlotSelected;

    /// <summary>以共同时间基准重播五个角色的入场动作。</summary>
    public void ReplayEntrance()
    {
        _characters.ReplayEntrance();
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
    private void ModelChanged(object? sender, Scene3DCharacterSlot slot)
    { Queue(); }
    private void Queue()
    {
        if (!_enabled || _disposed) return;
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

    private static JsonNode Node(object value) => JsonSerializer.SerializeToNode(value)!;
    private static double[] Vector(Vector3D value) => [value.X, value.Y, value.Z];
    private static double[] Point(Point3D value) => [value.X, value.Y, value.Z];

    private async Task CaptureAsync(long revision)
    {
        if (_disposed || !_settings.Settings.IsScene3DEnabled) return;
        var camera = _camera.GetCurrentState();
        var light = _lighting.Settings;
        var sampledAt = _cameraSampledAt;
        var visible = _sceneVisible;
        var sceneFile = _settings.Settings.Scene3DSceneFile;
        var skyPath = _sky.ImagePath;
        var transparent = _settings.Settings.Scene3DTransparentBackground;
        var previewFps = _settings.Settings.Scene3DPreviewFps;
        var outputFps = _settings.Settings.Scene3DOutputFps;
        var previewRatio = _settings.Settings.Scene3DPreviewPixelRatio;
        var outputRatio = _settings.Settings.Scene3DOutputPixelRatio;
        var movementSpeed = _movementSpeed;
        var slots = _characters.Slots.Select(slot =>
        {
            return new { slot.Slot, slot.ModelPath, slot.OffsetX, slot.OffsetY, slot.OffsetZ,
                slot.Yaw, slot.ModelYawOffset, slot.Scale, slot.AnimationClipIndex, slot.AnimationStartedAt, slot.EntranceStartedAt };
        }).ToArray();
        var result = await Task.Run(() =>
        {
            var usedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var assets = new JsonObject();
            JsonObject? Asset(string? path, bool model)
            {
                if (path == null) return null;
                if (!File.Exists(path)) throw new FileNotFoundException("Selected Scene3D resource is missing.", path);
                var info = new FileInfo(path);
                var key = info.FullName + "|" + info.Length + "|" + info.LastWriteTimeUtc.Ticks;
                usedKeys.Add(key);
                if (_assetCache.TryGetValue(key, out var previous) && previous.Stamps.Any(item =>
                {
                    var current = new FileInfo(item.Key);
                    return !current.Exists || current.Length != item.Value.Length || current.LastWriteTimeUtc.Ticks != item.Value.Ticks;
                })) _assetCache.Remove(key);
                if (!_assetCache.TryGetValue(key, out var cached))
                {
                    GltfResourceManifest.ValidateLocalFile(path);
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
                    if (model)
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
                    var stamps = files.Values.Distinct(StringComparer.OrdinalIgnoreCase).ToDictionary(file => file, file =>
                    {
                        var stamp = new FileInfo(file);
                        return (stamp.Length, stamp.LastWriteTimeUtc.Ticks);
                    });
                    cached = (new JsonObject { ["url"] = "/scene-assets/" + token, ["revision"] = token, ["resources"] = resources }, files, stamps);
                    _assetCache[key] = cached;
                }
                foreach (var item in cached.Files) assets[item.Key] = item.Value;
                return (JsonObject)cached.Asset.DeepClone();
            }
            var characters = new JsonArray();
            foreach (var slot in slots)
            {
                characters.Add(new JsonObject
                {
                    ["slot"] = (int)slot.Slot, ["model"] = Asset(slot.ModelPath, true),
                    ["position"] = Node(new[] { slot.OffsetX, slot.OffsetY, slot.OffsetZ }),
                    ["yaw"] = slot.Yaw + slot.ModelYawOffset, ["scale"] = slot.Scale,
                    ["animation"] = Node(new { clipIndex = slot.AnimationClipIndex, startedAt = slot.AnimationStartedAt, speed = 1, playing = true }),
                    ["entrance"] = Node(new { startedAt = slot.EntranceStartedAt, duration = 900 })
                });
            }
            var scenePath = sceneFile is { Length: > 0 } file
                ? GltfResourceManifest.GetResourcePath(Path.Combine(AppConstants.AppDataPath, "Scene3D", "Scenes"), file) : null;
            var state = new JsonObject
            {
                ["scene"] = Asset(scenePath, true), ["sceneVisible"] = visible, ["characters"] = characters,
                ["camera"] = Node(new { sampledAt = sampledAt, position = Point(camera.Position), lookDirection = Vector(camera.LookDirection), upDirection = Vector(camera.UpDirection), horizontalFov = camera.FieldOfView }),
                ["lighting"] = Node(new { ambient = light.Ambient, key = light.Key, fill = light.Fill, rim = light.Rim, spot = light.Spot, warmth = light.Warmth }),
                ["background"] = new JsonObject { ["color"] = "#171b23", ["transparent"] = transparent, ["image"] = Asset(skyPath, false) },
                ["quality"] = Node(new { previewFps = previewFps, outputFps = outputFps, previewPixelRatio = previewRatio, outputPixelRatio = outputRatio }),
                ["interaction"] = Node(new { movementSpeed })
            };
            foreach (var unused in _assetCache.Keys.Where(key => !usedKeys.Contains(key)).ToArray()) _assetCache.Remove(unused);
            return (State: state, Assets: assets);
        });
        if (!_disposed && revision == _projectionRevision && _settings.Settings.IsScene3DEnabled)
        {
            Error = null;
            _host.Publish(result.State, result.Assets);
        }
    }

    private static double[] ReadVector(JsonObject command, string key)
    {
        var array = command[key]?.AsArray() ?? throw new InvalidDataException("Missing vector.");
        if (array.Count != 3) throw new InvalidDataException("Invalid vector.");
        var values = array.Select(value => value!.GetValue<double>()).ToArray();
        if (values.Any(value => !double.IsFinite(value) || Math.Abs(value) > 100000)) throw new InvalidDataException("Invalid vector range.");
        return values;
    }
    private void Edit(object? sender, JsonObject command)
    {
        if (!_enabled || !_settings.Settings.IsScene3DEnabled) return;
        try
        {
            var type = command["type"]?.GetValue<string>();
            if (type == "camera")
            {
                var p = ReadVector(command, "position"); var l = ReadVector(command, "lookDirection"); var u = ReadVector(command, "upDirection");
                var look = new Vector3D(l[0], l[1], l[2]); var up = new Vector3D(u[0], u[1], u[2]);
                var fov = command["horizontalFov"]!.GetValue<double>();
                if (!double.IsFinite(fov) || fov is < 1 or > 170 || look.LengthSquared < 1e-8 || Vector3D.CrossProduct(look, up).LengthSquared < 1e-8) return;
                _camera.SetFreeCamera(new CameraState { Position = new Point3D(p[0], p[1], p[2]), LookDirection = look, UpDirection = up, FieldOfView = fov });
            }
            else if (type is "transform" or "select")
            {
                var slot = command["slot"]!.GetValue<int>();
                if (slot is < 0 or > 4) return;
                if (type == "select") { SlotSelected?.Invoke(this, (Scene3DCharacterSlot)slot); return; }
                var p = ReadVector(command, "position"); var yaw = command["yaw"]!.GetValue<double>(); var scale = command["scale"]!.GetValue<double>();
                if (!double.IsFinite(yaw) || !double.IsFinite(scale) || scale is <= 0 or > 1000) return;
                var state = _characters.GetSlot((Scene3DCharacterSlot)slot);
                _characters.SetTransform(state.Slot, p[0], p[1], p[2], yaw - state.ModelYawOffset, scale);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or NullReferenceException or FormatException or OverflowException)
        { _logger.LogDebug(ex, "Rejected Scene3D preview edit"); }
    }

    /// <summary>分离所有业务及通信事件。</summary>
    public void Dispose()
    {
        _disposed = true; _camera.CameraStateChanged -= CameraChanged;
        _characters.SlotModelChanged -= ModelChanged; _characters.SlotTransformsChanged -= Changed;
        _content.SceneChanged -= Changed; _lighting.Changed -= Changed; _sky.Changed -= Changed; _host.EditRequested -= Edit;
    }
}
