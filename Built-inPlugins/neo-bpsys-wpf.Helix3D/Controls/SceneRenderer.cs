using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using HelixToolkit.Nex.Engine;
using HelixToolkit.Nex.Engine.CameraControllers;
using HelixToolkit.Nex.Engine.Cameras;
using HelixToolkit.Nex.Engine.Components;
using HelixToolkit.Nex.Geometries;
using HelixToolkit.Nex.glTF;
using HelixToolkit.Nex.Graphics;
using HelixToolkit.Nex.Graphics.Vulkan;
using HelixToolkit.Nex.Interop;
using HelixToolkit.Nex.Interop.DirectX;
using HelixToolkit.Nex.Lights;
using HelixToolkit.Nex.Material;
using HelixToolkit.Nex.Maths;
using HelixToolkit.Nex.Rendering;
using HelixToolkit.Nex.Rendering.PostEffects;
using HelixToolkit.Nex.Rendering.RenderNodes;
using HelixToolkit.Nex.Scene;
using HelixToolkit.Nex.Shaders;
using HelixToolkit.Nex.Shaders.Frag;
using neo_bpsys_wpf.Helix3D.Services;

namespace neo_bpsys_wpf.Helix3D.Controls;

/// <summary>
/// Owns one Nex GPU engine and scene graph. UI controls only bind a viewport to this object.
/// </summary>
public sealed class SceneRenderer : IDisposable
{
    private IContext? _context;
    private Engine? _engine;
    private WorldDataProvider? _world;
    private Node? _root;
    private PerspectiveCamera? _camera;
    private ICameraController? _controller;
    private IViewportClient? _client;
    private PBRMaterialProperties? _pbrEventAnchor;
    private readonly List<ImportResult> _imports = [];
    private readonly Dictionary<MeshNode, MaterialSnapshot> _materialDefaults = [];
    private readonly SemaphoreSlim _loadGate = new(1, 1);
    private bool _sceneLoaded;
    private readonly record struct MaterialSnapshot(Color4 Albedo, float Metallic, float Roughness, Color4 Ambient, float Opacity, Color4 Emissive);
    private sealed class ModelSlot(Node wrapper, Node fit, ModelInstance model, ImportResult import)
    {
        public Node Wrapper { get; } = wrapper;
        public Node Fit { get; } = fit;
        public ModelInstance Model { get; set; } = model;
        public ImportResult Import { get; } = import;
        public Vector3 BasePosition { get; set; } = ToVector(model.Transform.Position);
        public Dictionary<string, NodeState> Nodes { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed class NodeState(Node node, Quaternion restRotation, Vector3 restPosition)
    {
        public Node Node { get; } = node;
        public Quaternion RestRotation { get; } = restRotation;
        public Vector3 RestPosition { get; } = restPosition;
    }

    private sealed class ShaderOverrides
    {
        public float? Metallic { get; set; }
        public float? Roughness { get; set; }
        public float? Ambient { get; set; }
        public float? Opacity { get; set; }
        public float? EmissiveStrength { get; set; }
        public ColorValue? Tint { get; set; }
        public ColorValue? Emissive { get; set; }
        public bool IsEmpty => Metallic is null && Roughness is null && Ambient is null && Opacity is null && EmissiveStrength is null && Tint is null && Emissive is null;
    }

    private readonly Dictionary<string, ModelSlot> _models = [];
    private readonly List<(LightConfig Config, Node Node)> _lights = [];
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private SceneConfig? _scene;
    private float _baseExposure = 1f;
    /// <summary>当前场景的 GPU 画面渲染参数变化。</summary>
    public event Action<RendererEffectParameters>? RendererChanged;
    private CameraShotConfig? _shot;
    private string _appliedShotId = "";
    private float? _shotFocusX;
    private Color4 _backgroundColor = new(0.012f, 0.018f, 0.03f, 1f);
    /// <summary>当前视口背景模式。</summary>
    public string BackgroundMode { get; private set; } = "Black";
    private AnimationActionConfig? _action;
    private float _actionStarted;
    private float _shotStarted;
    private bool _disposed;
    private RenderQualitySettings _quality = new();
    private long _frameCount;
    private static readonly string DebugLogPath = Path.Combine(Path.GetTempPath(), "helix3d-render-debug.log");
    private static readonly bool DebugLogging = string.Equals(
        Environment.GetEnvironmentVariable("HELIX3D_DEBUG"), "1", StringComparison.Ordinal);

    internal static void Dbg(string message)
    {
        if (!DebugLogging) return;
        try { File.AppendAllText(DebugLogPath, $"{DateTime.Now:HH:mm:ss.fff} {message}{Environment.NewLine}"); }
        catch { }
    }

    /// <summary>Short renderer diagnostics for the viewport overlay only.</summary>
    public string ModelSummary => $"{_models.Count} 个模型 · {_lights.Count(l => l.Config.Enabled)} 个光源";

    /// <summary>Renderer is ready for scene data.</summary>
    public bool IsReady => _engine is not null && _world is not null && _root is not null;
    /// <summary>The engine instance for the WPF viewport.</summary>
    public Engine? Engine => _engine;
    /// <summary>The per-viewport client.</summary>
    public IViewportClient? ViewportClient => _client;
    /// <summary>The orbit input controller.</summary>
    public ICameraController? CameraController => _controller;

    /// <summary>Builds the Vulkan engine and its WPF interop target.</summary>
    public void Initialize(RenderQualitySettings settings)
    {
        if (_disposed || _engine is not null) return;
        _quality = settings;
        using var d3d = new D3D11DeviceManager();
        _context = VulkanBuilder.CreateHeadless(new VulkanContextConfig
        {
            EnableExternalMemoryWin32 = true,
            RequiredDeviceLuid = d3d.AdapterLuid
        });
        var builder = EngineBuilder.Create(_context).WithDefaultNodes().WithInteropTarget(EngineInteropTarget.WPF)
            .WithToneMappingMode(ToneMappingMode.ACESFilm);
        // Experimental native pass: keep it off until its bindless scene sample is validated.
        if (settings.AntiAliasing == AntiAliasingMode.Smaa) builder.WithSMAA();
        else if (settings.AntiAliasing == AntiAliasingMode.Fxaa) builder.WithFXAA();
        if (settings.BloomEnabled) builder.WithBloom();
        if (settings.SsaoEnabled) builder.WithSSAO(ToSsaoQuality(settings.SsaoQuality));
        _engine = builder.Build();
        _baseExposure = settings.Exposure;
        try
        {
            _engine.GetRenderNode<ToneMappingNode>().Exposure = Math.Clamp(settings.Exposure, 0.05f, 8f);
            if (settings.BloomEnabled)
            {
                var bloom = _engine.GetRenderNode<BloomNode>();
                bloom.Intensity = Math.Clamp(settings.BloomIntensity, 0f, 4f);
                bloom.Threshold = Math.Clamp(settings.BloomThreshold, 0f, 4f);
                bloom.BlurPasses = Math.Clamp(settings.BloomBlurPasses, 1, 8);
                bloom.DownsampleFactor = Math.Clamp(settings.BloomDownsample, 1, 4);
            }
            if (settings.SsaoEnabled)
            {
                var ssao = _engine.GetPostEffect<SsaoPostEffect>();
                ssao.Quality = ToSsaoQuality(settings.SsaoQuality);
                ssao.Radius = Math.Clamp(settings.SsaoRadius, 0.05f, 8f);
                ssao.Intensity = Math.Clamp(settings.SsaoIntensity, 0f, 8f);
                ssao.Bias = Math.Clamp(settings.SsaoBias, 0.0001f, 0.2f);
                ssao.Power = Math.Clamp(settings.SsaoPower, 0.1f, 8f);
                ssao.SampleCount = Math.Clamp(settings.SsaoSamples, 4, 32);
                ssao.HalfResolution = settings.SsaoHalfResolution;
                ssao.BlurEnabled = settings.SsaoBlur;
            }
        }
        catch (Exception ex)
        {
            Dbg("post effect configure failed: " + ex.Message);
        }
        _world = _engine.CreateWorldDataProvider();
        if (!_world.Initialize()) throw new InvalidOperationException("无法初始化渲染数据");
        InstallSharedPbrPoolAnchor();
        _root = new Node(_world.World, "Helix3DScene");
        _camera = new PerspectiveCamera { Position = new Vector3(0, 1.25f, -4.4f), Target = new Vector3(0, 1.05f, 0), Fov = 38f * MathF.PI / 180f, FarPlane = 200f };
        _controller = new OrbitCameraController(_camera);
        _client = new RenderClient(this, _camera);
        Dbg($"initialized engine={_engine is not null} world={_world is not null} camera={_camera.Position}");
    }

    /// <summary>
    /// Nex 1.3 broadcasts PBR material updates through a process-wide event bus, while
    /// each engine owns an independent material pool. Keep one high slot in every pool
    /// so events from another window cannot address past this pool's last slot.
    /// </summary>
    private void InstallSharedPbrPoolAnchor()
    {
        if (_world is null) return;
        try
        {
            var manager = _world.ResourceManager.PBRPropertyManager;
            var entries = new List<PBRMaterialProperties>(64);
            for (var i = 0; i < 64; i++) entries.Add(manager.Create(PBRShadingMode.PBR));
            var anchor = entries.OrderBy(m => m.Index).Last();
            foreach (var entry in entries)
            {
                if (!ReferenceEquals(entry, anchor)) entry.Dispose();
            }
            _pbrEventAnchor = anchor;
            Dbg($"pbr pool anchored index={anchor.Index}");
        }
        catch (Exception ex)
        {
            Dbg("pbr anchor init failed: " + ex.Message);
        }
    }

    private static SsaoQuality ToSsaoQuality(QualityLevel value) => value switch
    {
        QualityLevel.Low => SsaoQuality.Low,
        QualityLevel.Medium => SsaoQuality.Medium,
        QualityLevel.High => SsaoQuality.High,
        _ => SsaoQuality.Ultra
    };

    /// <summary>Replace scene content from a package and the shared asset library.</summary>
    public async Task LoadSceneAsync(SceneConfig scene, AssetLibraryService assets, CancellationToken ct = default)
    {
        if (!IsReady) return;
        await _loadGate.WaitAsync(ct);
        try
        {
            if (_sceneLoaded)
            {
                await ApplySceneUpdatesAsync(scene, assets, ct);
                return;
            }
            _assetsForRuntime = assets;
            ClearScene();
            _scene = scene;
            // Nexus 1.3 caches texture handles and pending mipmap tasks per engine. Releasing
            // imported nodes and importing the same files again in that engine can await a
            // mipmap that will never complete. The first load owns the engine for its lifetime;
            // later changes are applied incrementally by ApplySceneUpdatesAsync.
            _sceneLoaded = true;
            SetBackgroundMode(scene.BackgroundMode);
            foreach (var model in scene.Models.Where(m => m.Visible))
            {
                var path = ResolveModel(model.AssetId, assets);
                Dbg($"model {model.Id} asset={model.AssetId} path={path ?? "<null>"}");
                if (path is null) continue;
                try
                {
                    var result = new Importer().Import(ModelFilePreprocessor.Prepare(path), _world!);
                    await result.WhenTexturesReadyAsync().WaitAsync(ct);
                    if (_disposed)
                    {
                        result.Dispose();
                        return;
                    }
                    Dbg($"import success={result.Success} root={result.RootNode is not null} children={result.RootNode?.Children?.Count ?? -1}");
                    if (!result.Success || result.RootNode is null) { result.Dispose(); continue; }
                    var wrapper = CreateModelSlot(model.Id, model, result);
                    Dbg($"model attached total={_models.Count}");
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException)
                {
                    Dbg("import exception: " + ex);
                }
                catch (Exception ex)
                {
                    Dbg("import unexpected exception: " + ex);
                }
            }
            SyncLights(scene);
            SetShot(scene.CameraShots.FirstOrDefault(c => c.Id == scene.ActiveCameraShotId) ?? scene.CameraShots.FirstOrDefault(c => c.Enabled));
            SetAction(scene.Animations.FirstOrDefault(a => a.Enabled && a.Trigger == AnimationTrigger.Idle), true);
            _world!.World.SortSceneNodes();
            _world.World.UpdateTransforms();
            var rendererParams = EvaluateRenderer(scene);
            ApplyRendererTone(rendererParams);
            RendererChanged?.Invoke(rendererParams);
            Dbg($"scene loaded models={_models.Count} importResults={_imports.Count} lights={_lights.Count} shot={_shot?.Name ?? "<null>"}");
        }
        finally { _loadGate.Release(); }
    }

    private async Task ApplySceneUpdatesAsync(SceneConfig scene, AssetLibraryService assets, CancellationToken ct)
    {
        _assetsForRuntime = assets;
        _scene = scene;
        SetBackgroundMode(scene.BackgroundMode);
        var desired = scene.Models.ToDictionary(m => m.Id, StringComparer.Ordinal);
        foreach (var key in _models.Keys.Where(k => !k.StartsWith("editor-preview:", StringComparison.Ordinal) && !desired.ContainsKey(k)).ToArray())
            RemoveRuntimeModel(key);
        foreach (var model in scene.Models)
        {
            if (_models.TryGetValue(model.Id, out var slot) && slot.Model.AssetId == model.AssetId && !model.Id.StartsWith("editor-preview:", StringComparison.Ordinal))
            {
                slot.Model = model;
                slot.Wrapper.Enabled = model.Visible;
                if (!model.Visible) continue;
                slot.BasePosition = ToVector(model.Transform.Position);
                ApplyAppearance(model, scene, slot.Import.RootNode);
                ApplyTransform(slot.Wrapper, model.Transform);
                continue;
            }
            if (_models.ContainsKey(model.Id)) RemoveRuntimeModel(model.Id);
            if (!model.Visible) continue;
            var path = ResolveModel(model.AssetId, assets);
            if (path is null) continue;
            ImportResult? result = null;
            try
            {
                result = new Importer().Import(ModelFilePreprocessor.Prepare(path), _world!);
                await result.WhenTexturesReadyAsync().WaitAsync(ct);
                if (_disposed) { result.Dispose(); return; }
                if (!result.Success || result.RootNode is null) { result.Dispose(); continue; }
                CreateModelSlot(model.Id, model, result);
                Dbg($"live model attached {model.Id} total={_models.Count}");
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException)
            {
                Dbg("live import exception: " + ex);
            }
            catch (Exception ex)
            {
                if (result is not null && !_imports.Contains(result))
                {
                    try { result.Dispose(); } catch { }
                }
                Dbg("live import unexpected exception: " + ex);
            }
        }
        SyncLights(scene);
        var shot = scene.CameraShots.FirstOrDefault(c => c.Id == scene.ActiveCameraShotId) ?? scene.CameraShots.FirstOrDefault(c => c.Enabled);
        // Reloading a snapshot creates fresh camera objects with the same IDs. Keep the user's
        // current camera anyway; only an actual switch of the active shot may move it.
        if (shot is not null && !string.Equals(_appliedShotId, shot.Id, StringComparison.Ordinal)) SetShot(shot);
        var idle = scene.Animations.FirstOrDefault(a => a.Enabled && a.Trigger == AnimationTrigger.Idle);
        if (!ReferenceEquals(_action, idle)) SetAction(idle, true);
        _world!.World.SortSceneNodes();
        _world.World.UpdateTransforms();
        var rendererParams = EvaluateRenderer(scene);
        ApplyRendererTone(rendererParams);
        RendererChanged?.Invoke(rendererParams);
        Dbg($"scene updated models={_models.Count} lights={_lights.Count}");
    }

    private void SyncLights(SceneConfig scene)
    {
        foreach (var (_, old) in _lights)
        {
            try { _root?.RemoveChild(old); } catch { }
            try { old.Dispose(); } catch { }
        }
        _lights.Clear();
        foreach (var light in scene.Lights.Where(l => l.Enabled))
        {
            Node? node = null;
            if (light.Kind == LightKind.Directional)
                node = new DirectionalLightNode(_world!.World, light.Name) { Color = ToColor(light.Color), Intensity = light.Intensity, Direction = ToVector(light.Direction) };
            else if (light.Kind == LightKind.Point)
                node = new PointLightNode(_world!.World, light.Name) { Color = ToColor(light.Color), Intensity = light.Intensity, Range = light.Range, Position = ToVector(light.Position) };
            else
            {
                var spot = new SpotLightNode(_world!.World, light.Name) { Color = ToColor(light.Color), Intensity = light.Intensity, Range = light.Range, Position = ToVector(light.Position), Direction = ToVector(light.Direction) };
                spot.SpotAngles = new Vector2(MathF.Cos(light.InnerAngle * MathF.PI / 360f), MathF.Cos(light.OuterAngle * MathF.PI / 360f));
                node = spot;
            }
            if (node is not null) { _root!.AddChild(node); _lights.Add((light, node)); }
        }
    }

    private Node CreateModelSlot(string key, ModelInstance model, ImportResult result)
    {
        var wrapper = new Node(_world!.World, "instance:" + key);
        _root!.AddChild(wrapper);
        var fit = new Node(_world.World, "fit:" + key);
        wrapper.AddChild(fit);
        fit.AddChild(result.RootNode);
        _imports.Add(result);
        _world.World.UpdateTransforms();
        if (model.IsCharacter || model.AutoFit)
            FitCharacter(fit, result.RootNode);
        CaptureMaterialDefaults(result.RootNode);
        ApplyAppearance(model, _scene, result.RootNode);
        ApplyTransform(wrapper, model.Transform);
        wrapper.Enabled = model.Visible;
        var slot = new ModelSlot(wrapper, fit, model, result);
        foreach (var pair in CollectPoseNodes(result.RootNode)) slot.Nodes[pair.Key] = pair.Value;
        _models[key] = slot;
        _world.World.UpdateTransforms();
        return wrapper;
    }

    private void AddContactShadow(Node parent)
    {
        if (_quality.Shadows == ShadowQuality.Off || _world is null) return;
        var opacity = _quality.Shadows switch
        {
            ShadowQuality.Low => 0.055f,
            ShadowQuality.Medium => 0.085f,
            ShadowQuality.High => 0.12f,
            ShadowQuality.Ultra => 0.16f,
            _ => 0f
        };
        if (opacity <= 0f) return;
        try
        {
            // Layered flattened ellipsoids approximate a soft contact shadow. Nex 1.3 has no shadow-map node,
            // so this stays independent of light direction and is deliberately cheap (one static mesh).
            var builder = new MeshBuilder();
            for (var layer = 0; layer < 4; layer++)
            {
                var radius = 0.60f - layer * 0.115f;
                builder.AddEllipsoid(new Vector3(-0.12f, 0.006f + layer * 0.0006f, 0.03f),
                    radius * 1.05f, 0.002f, radius * 0.72f, 18, 4);
            }
            var material = _world.ResourceManager.PBRPropertyManager.Create(PBRShadingMode.PBR);
            material.Albedo = new Color4(0.01f, 0.015f, 0.025f, 1f);
            material.Opacity = opacity;
            material.Metallic = 0f;
            material.Roughness = 1f;
            material.Ambient = new Color4(0.01f, 0.015f, 0.025f, 1f);
            var shadow = new MeshNode(_world.World, "contact-shadow:" + parent.Name)
            {
                Geometry = builder.ToMesh().ToGeometry(),
                MaterialProperties = material
            };
            parent.AddChild(shadow);
        }
        catch (Exception ex)
        {
            Dbg("contact shadow skipped: " + ex.Message);
        }
    }

    /// <summary>Returns editable node names for a loaded model instance.</summary>
    public IReadOnlyList<string> GetModelNodeNames(string modelId) =>
        _models.TryGetValue(modelId, out var slot) ? slot.Nodes.Keys.OrderBy(x => x).ToList() : Array.Empty<string>();

    private static Dictionary<string, NodeState> CollectPoseNodes(Node root)
    {
        var result = new Dictionary<string, NodeState>(StringComparer.OrdinalIgnoreCase);
        var stack = new Stack<Node>();
        foreach (var child in root.Children ?? []) stack.Push(child);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            if (node is not MeshNode && !string.IsNullOrWhiteSpace(node.Name)
                && !node.Name.StartsWith("_", StringComparison.Ordinal)
                && !node.Name.Contains("camera", StringComparison.OrdinalIgnoreCase)
                && !node.Name.Contains("light", StringComparison.OrdinalIgnoreCase))
            {
                var name = node.Name;
                var suffix = 1;
                while (result.ContainsKey(name)) name = $"{node.Name}#{++suffix}";
                result[name] = new NodeState(node, node.Transform.Rotation, node.Transform.Translation);
            }
            foreach (var child in node.Children ?? []) stack.Push(child);
        }
        return result;
    }

    private static void ApplyPose(ModelSlot slot, AnimationActionConfig? action, float angle, float envelope)
    {
        foreach (var (name, state) in slot.Nodes)
        {
            var rotation = state.RestRotation;
            if (slot.Model.Nodes.TryGetValue(name, out var authored))
            {
                if (authored.Rotation != default)
                    rotation = Quaternion.Normalize(rotation * TransformValue.ToQuaternion(authored.Rotation));
                state.Node.Transform.Translation = state.RestPosition + ToVector(authored.Position);
            }
            else
            {
                state.Node.Transform.Translation = state.RestPosition;
            }
            if (action?.NodeRotations.TryGetValue(name, out var swing) == true)
            {
                const float k = MathF.PI / 180f;
                var sx = swing.X * MathF.Sin(angle) * envelope * k;
                var sy = swing.Y * MathF.Sin(angle * 0.5f + 0.7f) * envelope * k;
                var sz = swing.Z * MathF.Sin(angle + 1.2f) * envelope * k;
                rotation = Quaternion.Normalize(rotation
                    * Quaternion.CreateFromAxisAngle(Vector3.UnitX, sx)
                    * Quaternion.CreateFromAxisAngle(Vector3.UnitY, sy)
                    * Quaternion.CreateFromAxisAngle(Vector3.UnitZ, sz));
            }
            state.Node.Transform.Rotation = rotation;
        }
    }

    private void CaptureMaterialDefaults(Node root)
    {
        var stack = new Stack<Node>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            if (node is MeshNode { IsMeshValid: true } mesh && mesh.MaterialProperties is { Valid: true } material
                && !_materialDefaults.ContainsKey(mesh))
            {
                _materialDefaults[mesh] = new MaterialSnapshot(material.Albedo, material.Metallic, material.Roughness,
                    material.Ambient, material.Opacity, material.Emissive);
            }
            foreach (var child in node.Children ?? []) stack.Push(child);
        }
    }

    private void ForgetMaterialDefaults(Node root)
    {
        var stack = new Stack<Node>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            if (node is MeshNode mesh) _materialDefaults.Remove(mesh);
            foreach (var child in node.Children ?? []) stack.Push(child);
        }
    }

    private void ApplyAppearance(ModelInstance model, SceneConfig? scene, Node root)
    {
        var bindings = scene is null ? [] : model.ShaderMix
            .Where(b => b.Weight > 0 && scene.Shaders.Any(s => s.Id == b.ShaderId))
            .GroupBy(b => b.ShaderId).Select(g => new ShaderBinding { ShaderId = g.Key, Weight = g.Sum(b => b.Weight) })
            .ToList();
        var total = bindings.Sum(b => b.Weight);
        float? metallic = null, roughness = null, ambientScale = null, opacity = null;
        var tint = ColorValue.White;
        ColorValue? emissive = null;
        var emissiveStrength = 1f;
        if (total > 0 && scene is not null)
        {
            metallic = 0; roughness = 0; opacity = 0; ambientScale = 0;
            var tr = 0f; var tg = 0f; var tb = 0f; var ta = 0f; var hasEmissive = false;
            var er = 0f; var eg = 0f; var eb = 0f; var es = 0f;
            foreach (var binding in bindings)
            {
                var shader = scene.Shaders.First(s => s.Id == binding.ShaderId);
                var w = binding.Weight;
                var source = ParseShaderOverrides(shader.Source);
                var graph = EvaluateGraph(shader);
                var localTint = MultiplyColor(shader.Tint, source.Tint ?? ColorValue.White);
                localTint = MultiplyColor(localTint, graph.Tint ?? ColorValue.White);
                tr += localTint.R * w; tg += localTint.G * w; tb += localTint.B * w; ta += localTint.A * w;
                metallic += ((graph.Metallic ?? source.Metallic ?? shader.Metallic) * w);
                roughness += ((graph.Roughness ?? source.Roughness ?? shader.Roughness) * w);
                ambientScale += (((graph.Ambient ?? source.Ambient ?? shader.Ambient) / 0.35f) * w);
                opacity += ((graph.Opacity ?? source.Opacity ?? 1f) * w);
                var localEmissive = graph.Emissive ?? source.Emissive;
                if (localEmissive is { } le)
                {
                    hasEmissive = true;
                    var strength = source.EmissiveStrength ?? 1f;
                    er += le.R * strength * w; eg += le.G * strength * w; eb += le.B * strength * w; es += strength * w;
                }
            }
            tint = new(tr / total, tg / total, tb / total, ta / total);
            metallic /= total; roughness /= total; ambientScale /= total; opacity /= total;
            emissive = hasEmissive ? new(er / total, eg / total, eb / total, 1f) : null;
            emissiveStrength = 1f;
        }

        if (model.EmissiveEnabled)
        {
            emissive = model.EmissiveColor;
            emissiveStrength = model.EmissiveStrength;
        }
        else if (emissive is { } sourceEmissive)
        {
            emissive = sourceEmissive;
            emissiveStrength = emissiveStrength;
        }

        var stack = new Stack<Node>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            if (node is MeshNode { IsMeshValid: true } mesh)
            {
                var materials = mesh.MaterialProperties;
                if (materials is { Valid: true })
                {
                    if (_materialDefaults.TryGetValue(mesh, out var baseline))
                    {
                        materials.Albedo = baseline.Albedo;
                        materials.Metallic = baseline.Metallic;
                        materials.Roughness = baseline.Roughness;
                        materials.Ambient = baseline.Ambient;
                        materials.Opacity = baseline.Opacity;
                        materials.Emissive = baseline.Emissive;
                    }
                    var a = materials.Albedo;
                    if (tint != ColorValue.White)
                        materials.Albedo = new Color4(a.Red * tint.R, a.Green * tint.G, a.Blue * tint.B, a.Alpha);
                    if (metallic is { } mv) materials.Metallic = Math.Clamp(mv, 0f, 1f);
                    if (roughness is { } rv) materials.Roughness = Math.Clamp(rv, 0f, 1f);
                    if (ambientScale is { } av && MathF.Abs(av - 1f) > 0.0001f)
                    {
                        var ambient = materials.Ambient;
                        materials.Ambient = new Color4(ambient.Red * av, ambient.Green * av, ambient.Blue * av, ambient.Alpha);
                    }
                    if (opacity is { } ov) materials.Opacity = Math.Clamp(ov, 0f, 1f);
                    if (emissive is { } ev)
                        materials.Emissive = new Color4(ev.R * emissiveStrength, ev.G * emissiveStrength, ev.B * emissiveStrength, 1f);
                }
            }
            foreach (var child in node.Children ?? []) stack.Push(child);
        }
    }

    private static ColorValue MultiplyColor(ColorValue a, ColorValue b) => new(a.R * b.R, a.G * b.G, a.B * b.B, a.A * b.A);

    /// <summary>Re-evaluates the active shader on all scene and runtime models without reimporting them.</summary>
    public void RefreshAppearance()
    {
        if (_scene is null || _world is null) return;
        foreach (var slot in _models.Values)
        {
            if (slot.Model.Visible) ApplyAppearance(slot.Model, _scene, slot.Import.RootNode);
        }
    }

    private void ApplyRendererTone(RendererEffectParameters p)
    {
        if (_engine is null) return;
        try
        {
            _engine.GetRenderNode<ToneMappingNode>().Exposure = Math.Clamp(_baseExposure, 0.05f, 8f);
        }
        catch (Exception ex) { Dbg("renderer tone: " + ex.Message); }
    }

    private static RendererEffectParameters EvaluateRenderer(SceneConfig scene)
    {
        var renderer = scene.Renderers.FirstOrDefault(r => r.Id == scene.ActiveRendererId) ?? scene.Renderers.FirstOrDefault();
        if (renderer is null) return RendererEffectParameters.Identity;
        var output = renderer.Nodes.LastOrDefault(n => n.Type == ShaderNodeType.Output);
        if (output is null) return RendererEffectParameters.Identity;
        var nodes = renderer.Nodes.GroupBy(n => n.Id).ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);
        float Input(ShaderNode node, string port, float fallback)
        {
            var link = renderer.Links.LastOrDefault(l => l.ToNode == node.Id && string.Equals(l.ToPort, port, StringComparison.OrdinalIgnoreCase));
            if (link is null || !nodes.ContainsKey(link.FromNode))
                return node.InputValues.TryGetValue(port, out var v) ? v : fallback;
            return Eval(link.FromNode, []);
        }
        float Eval(string id, HashSet<string> visiting)
        {
            if (!nodes.TryGetValue(id, out var n) || !visiting.Add(id)) return 0f;
            try
            {
                var a = Input(n, "A", n.Type == ShaderNodeType.Scalar ? n.Value : 1f);
                return n.Type switch
                {
                    ShaderNodeType.Scalar => n.Value,
                    ShaderNodeType.Color => n.Color.R * .2126f + n.Color.G * .7152f + n.Color.B * .0722f,
                    ShaderNodeType.Ramp => a + ((n.Color2.R * .2126f + n.Color2.G * .7152f + n.Color2.B * .0722f) -
                                                (n.Color.R * .2126f + n.Color.G * .7152f + n.Color.B * .0722f)) * Math.Clamp(a, 0, 1),
                    ShaderNodeType.Multiply => a * Input(n, "B", 1f),
                    ShaderNodeType.Mix => a + (Input(n, "B", 1f) - a) * Math.Clamp(Input(n, "Factor", n.Value), 0, 1),
                    ShaderNodeType.Add => a + Input(n, "B", 0f),
                    ShaderNodeType.Subtract => a - Input(n, "B", 0f),
                    ShaderNodeType.Power => MathF.Pow(MathF.Max(0f, a), Input(n, "B", 1f)),
                    ShaderNodeType.Sine => MathF.Sin(a * MathF.PI * 0.5f),
                    _ => 0f
                };
            }
            finally { visiting.Remove(id); }
        }
        float P(string id, float fallback) => renderer.Links.Any(l => l.ToNode == output.Id && l.ToPort == id && nodes.ContainsKey(l.FromNode))
            ? Eval(renderer.Links.Last(l => l.ToNode == output.Id && l.ToPort == id).FromNode, [])
            : output.InputValues.TryGetValue(id, out var v) ? v : fallback;
        return new(P("Exposure", 0), P("Contrast", 1), P("Saturation", 1), P("Temperature", 0), P("Tint", 0),
            P("Vignette", 0), P("Grain", 0), P("Pixelate", 0), P("Invert", 0), P("Sepia", 0), P("Scanline", 0), P("Gamma", 1));
    }

    private readonly record struct GraphValue(float Scalar, ColorValue Color, bool IsColor)
    {
        public static GraphValue FromScalar(float value) => new(value, new(value, value, value, 1f), false);
        public static GraphValue FromColor(ColorValue value) => new(0f, value, true);
    }

    private static ShaderOverrides EvaluateGraph(ShaderConfig shader)
    {
        var result = new ShaderOverrides();
        if (shader.Nodes.Count == 0) return result;
        var active = shader.Nodes.ToList();
        var nodes = active.GroupBy(n => n.Id).ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);
        var output = active.LastOrDefault(n => n.Type == ShaderNodeType.Output);
        if (output is null) return result;
        ColorValue AsColor(GraphValue value) => value.IsColor ? value.Color : new(value.Scalar, value.Scalar, value.Scalar, 1f);
        float AsScalar(GraphValue value) => value.IsColor ? value.Color.R * .2126f + value.Color.G * .7152f + value.Color.B * .0722f : value.Scalar;
        GraphValue Mix(GraphValue a, GraphValue b, float factor)
        {
            factor = Math.Clamp(factor, 0f, 1f);
            if (a.IsColor || b.IsColor)
            {
                var ca = AsColor(a); var cb = AsColor(b);
                return GraphValue.FromColor(new(ca.R + (cb.R - ca.R) * factor, ca.G + (cb.G - ca.G) * factor, ca.B + (cb.B - ca.B) * factor, ca.A + (cb.A - ca.A) * factor));
            }
            return GraphValue.FromScalar(a.Scalar + (b.Scalar - a.Scalar) * factor);
        }
        GraphValue Input(ShaderNode node, string port, GraphValue fallback, HashSet<string> visiting)
        {
            var link = shader.Links.LastOrDefault(l => l.ToNode == node.Id && string.Equals(l.ToPort, port, StringComparison.OrdinalIgnoreCase));
            if (link is not null && nodes.ContainsKey(link.FromNode)) return Eval(link.FromNode, visiting);
            if (fallback.IsColor && node.InputColors.TryGetValue(port, out var color)) return GraphValue.FromColor(color);
            if (!fallback.IsColor && node.InputValues.TryGetValue(port, out var scalar)) return GraphValue.FromScalar(scalar);
            return fallback;
        }
        GraphValue Eval(string id, HashSet<string> visiting)
        {
            if (!nodes.TryGetValue(id, out var node) || !visiting.Add(id)) return GraphValue.FromScalar(0f);
            try
            {
                return node.Type switch
                {
                    ShaderNodeType.Color => GraphValue.FromColor(node.Color),
                    ShaderNodeType.Scalar => GraphValue.FromScalar(node.Value),
                    ShaderNodeType.Ramp => Mix(GraphValue.FromColor(node.Color), GraphValue.FromColor(node.Color2), AsScalar(Input(node, "Factor", GraphValue.FromScalar(node.Value), visiting))),
                    ShaderNodeType.Multiply => Multiply(Input(node, "A", GraphValue.FromScalar(1f), visiting), Input(node, "B", GraphValue.FromScalar(1f), visiting)),
                    ShaderNodeType.Mix => Mix(Input(node, "A", GraphValue.FromScalar(0f), visiting), Input(node, "B", GraphValue.FromScalar(1f), visiting), AsScalar(Input(node, "Factor", GraphValue.FromScalar(node.Value), visiting))),
                    ShaderNodeType.Add => Add(Input(node, "A", GraphValue.FromScalar(0f), visiting), Input(node, "B", GraphValue.FromScalar(0f), visiting)),
                    ShaderNodeType.Subtract => Subtract(Input(node, "A", GraphValue.FromScalar(0f), visiting), Input(node, "B", GraphValue.FromScalar(0f), visiting)),
                    ShaderNodeType.Power => GraphValue.FromScalar(MathF.Pow(MathF.Max(0f, AsScalar(Input(node, "A", GraphValue.FromScalar(1f), visiting))), AsScalar(Input(node, "B", GraphValue.FromScalar(1f), visiting)))),
                    ShaderNodeType.Sine => GraphValue.FromScalar(MathF.Sin(AsScalar(Input(node, "A", GraphValue.FromScalar(0f), visiting)) * MathF.PI * 0.5f)),
                    _ => GraphValue.FromScalar(0f)
                };
            }
            finally { visiting.Remove(id); }
        }
        GraphValue Multiply(GraphValue a, GraphValue b)
        {
            if (a.IsColor || b.IsColor)
            {
                var ca = AsColor(a); var cb = AsColor(b);
                return GraphValue.FromColor(new(ca.R * cb.R, ca.G * cb.G, ca.B * cb.B, ca.A * cb.A));
            }
            return GraphValue.FromScalar(a.Scalar * b.Scalar);
        }
        GraphValue Add(GraphValue a, GraphValue b)
        {
            if (a.IsColor || b.IsColor) { var ca = AsColor(a); var cb = AsColor(b); return GraphValue.FromColor(new(ca.R + cb.R, ca.G + cb.G, ca.B + cb.B, MathF.Max(ca.A, cb.A))); }
            return GraphValue.FromScalar(a.Scalar + b.Scalar);
        }
        GraphValue Subtract(GraphValue a, GraphValue b)
        {
            if (a.IsColor || b.IsColor) { var ca = AsColor(a); var cb = AsColor(b); return GraphValue.FromColor(new(ca.R - cb.R, ca.G - cb.G, ca.B - cb.B, ca.A)); }
            return GraphValue.FromScalar(a.Scalar - b.Scalar);
        }
        bool Connected(string port) => shader.Links.Any(l => l.ToNode == output.Id && l.ToPort == port && nodes.ContainsKey(l.FromNode));
        bool HasDefault(string port) => output.InputValues.ContainsKey(port) || output.InputColors.ContainsKey(port);
        var empty = new HashSet<string>();
        if (Connected("BaseColor") || HasDefault("BaseColor")) result.Tint = AsColor(Input(output, "BaseColor", GraphValue.FromColor(ColorValue.White), empty));
        if (Connected("Metallic") || HasDefault("Metallic")) result.Metallic = AsScalar(Input(output, "Metallic", GraphValue.FromScalar(0.05f), empty));
        if (Connected("Roughness") || HasDefault("Roughness")) result.Roughness = AsScalar(Input(output, "Roughness", GraphValue.FromScalar(0.55f), empty));
        if (Connected("Ambient") || HasDefault("Ambient")) result.Ambient = AsScalar(Input(output, "Ambient", GraphValue.FromScalar(0.35f), empty));
        if (Connected("Opacity") || HasDefault("Opacity")) result.Opacity = AsScalar(Input(output, "Opacity", GraphValue.FromScalar(1f), empty));
        if (Connected("Emissive") || HasDefault("Emissive")) result.Emissive = AsColor(Input(output, "Emissive", GraphValue.FromColor(new(0, 0, 0, 1)), empty));
        return result;
    }

    private static ShaderOverrides ParseShaderOverrides(string source)
    {
        var result = new ShaderOverrides();
        if (string.IsNullOrWhiteSpace(source)) return result;
        foreach (var raw in source.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = raw.Trim();
            if (line.StartsWith("//", StringComparison.Ordinal) || line.StartsWith("/*", StringComparison.Ordinal) || line.StartsWith("#version", StringComparison.Ordinal) || line.StartsWith("precision", StringComparison.Ordinal)) continue;
            line = line.Replace(";", " ", StringComparison.Ordinal).Trim();
            if (line.StartsWith("#define", StringComparison.OrdinalIgnoreCase)) line = line[7..].Trim();
            if (line.StartsWith("uniform ", StringComparison.OrdinalIgnoreCase)) line = line[8..].Trim();
            if (line.StartsWith("float ", StringComparison.OrdinalIgnoreCase)) line = line[6..].Trim();
            if (line.StartsWith("const ", StringComparison.OrdinalIgnoreCase)) line = line[6..].Trim();
            var parts = line.Split(['=', ' ', '\t'], 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) continue;
            var key = parts[0].ToLowerInvariant();
            var value = parts[1].Trim();
            switch (key)
            {
                case "metallic": if (TryFloat(value, out var metallic)) result.Metallic = metallic; break;
                case "roughness": if (TryFloat(value, out var roughness)) result.Roughness = roughness; break;
                case "ambient": if (TryFloat(value, out var ambient)) result.Ambient = ambient; break;
                case "opacity": if (TryFloat(value, out var opacity)) result.Opacity = opacity; break;
                case "emissive_strength": if (TryFloat(value, out var strength)) result.EmissiveStrength = strength; break;
                case "tint": result.Tint = ColorValue.Parse(value); break;
                case "emissive": result.Emissive = ColorValue.Parse(value); break;
            }
        }
        return result;
    }

    private static bool TryFloat(string value, out float number) =>
        float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out number);

    /// <summary>Insert or replace a runtime-only character model without changing the saved package scene.</summary>
    /// <returns><see langword="true"/> when the model was attached.</returns>
    public async Task<bool> SetRuntimeCharacterAsync(string key, string assetId, TransformValue transform, bool isCharacter = true)
    {
        if (!IsReady) return false;
        var path = ResolveModel(assetId, _assetsForRuntime ?? throw new InvalidOperationException("场景尚未加载"));
        var mix = _scene?.CharacterShaderMixes is { } mixes && mixes.TryGetValue(CharacterMixKey(key), out var configured)
            ? configured.Where(b => b.Weight > 0).Select(b => new ShaderBinding { ShaderId = b.ShaderId, Weight = b.Weight }).ToList()
            : [];
        var model = new ModelInstance
        {
            Id = key, Name = "BP " + key, AssetId = assetId, Transform = CloneTransform(transform), IsCharacter = isCharacter,
            ShaderMix = mix,
            Tags = isCharacter
                ? new List<string> { "Character", key.Contains("hunter", StringComparison.OrdinalIgnoreCase) ? "Hunter" : "Survivor" }
                : []
        };
        if (_models.TryGetValue(key, out var old) && old.Model.AssetId == assetId && !old.Model.IsCharacter == !isCharacter)
        {
            old.Model = model;
            old.BasePosition = ToVector(transform.Position);
            old.Wrapper.Enabled = model.Visible;
            ApplyAppearance(model, _scene, old.Import.RootNode);
            ApplyTransform(old.Wrapper, old.Model.Transform);
            return true;
        }
        RemoveRuntimeModel(key);
        if (path is null || !File.Exists(path)) return false;
        ImportResult? result = null;
        try
        {
            result = new Importer().Import(ModelFilePreprocessor.Prepare(path), _world!);
            if (!result.Success || result.RootNode is null) { result.Dispose(); return false; }
            await result.WhenTexturesReadyAsync();
            if (_disposed || _world is null)
            {
                result.Dispose();
                return false;
            }
            Dbg($"textures ready for {assetId}, diagnostics={result.Diagnostics?.Count ?? 0}");
            var wrapper = CreateModelSlot(key, model, result);
            Dbg($"runtime character {key} asset={assetId} attached models={_models.Count} configuredX={model.Transform.Position.X:0.###} wrapper={wrapper.Transform.Translation}");
            return true;
        }
        catch (Exception ex)
        {
            if (result is not null && !_imports.Contains(result))
            {
                try { result.Dispose(); } catch { }
            }
            Dbg("runtime character import failed: " + ex.Message);
            return false;
        }
    }

    private static string CharacterMixKey(string key)
    {
        if (key.EndsWith("hunter", StringComparison.OrdinalIgnoreCase)) return "hunter";
        var marker = key.LastIndexOf("sur:", StringComparison.OrdinalIgnoreCase);
        return marker >= 0 ? "survivor:" + key[(marker + 4)..] : key;
    }

    private static void FitCharacter(Node fit, Node root)
    {
        var min = new Vector3(float.PositiveInfinity);
        var max = new Vector3(float.NegativeInfinity);
        var stack = new Stack<Node>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            if (!node.Enabled) continue;
            if (node is MeshNode mesh && mesh.IsMeshValid && !mesh.Geometry.BoundingBoxLocal.IsEmpty)
            {
                var box = mesh.Geometry.BoundingBoxLocal;
                var transform = mesh.WorldTransform.Value;
                for (var i = 0; i < 8; i++)
                {
                    var corner = new Vector3((i & 1) == 0 ? box.Minimum.X : box.Maximum.X,
                        (i & 2) == 0 ? box.Minimum.Y : box.Maximum.Y,
                        (i & 4) == 0 ? box.Minimum.Z : box.Maximum.Z);
                    var world = Vector3.Transform(corner, transform);
                    min = Vector3.Min(min, world);
                    max = Vector3.Max(max, world);
                }
            }
            foreach (var child in node.Children ?? []) stack.Push(child);
        }
        var height = max.Y - min.Y;
        if (!float.IsFinite(height) || height < 1e-4f) return;
        var scale = 2.4f / height;
        var center = (min + max) * 0.5f;
        fit.Transform.Scale = new Vector3(scale);
        fit.Transform.Translation = new Vector3(-center.X * scale, -min.Y * scale, -center.Z * scale);
        Dbg($"fit character bounds={min}..{max} scale={scale}");
    }

    /// <summary>Remove a runtime-only model and release its GPU resources.</summary>
    public void RemoveRuntimeModel(string key)
    {
        if (!_models.Remove(key, out var slot)) return;
        try { _root?.RemoveChild(slot.Wrapper); } catch { }
        ForgetMaterialDefaults(slot.Import.RootNode);
        if (_imports.Remove(slot.Import))
        {
            try { slot.Import.Dispose(); } catch { }
        }
    }

    private static TransformValue CloneTransform(TransformValue value) => new()
    {
        Position = value.Position, Rotation = value.Rotation, Scale = value.Scale
    };

    private AssetLibraryService? _assetsForRuntime;

    private static string? ResolveModel(string assetId, AssetLibraryService assets)
    {
        if (assetId == BuiltinAssets.DefaultStageId) return File.Exists(BuiltinAssets.DefaultStagePath) ? BuiltinAssets.DefaultStagePath : null;
        if (assetId == BuiltinAssets.BakedButcherAssetId && File.Exists(BuiltinAssets.BakedButcherPath))
            return BuiltinAssets.BakedButcherPath;
        var entry = assets.Find(assetId);
        return entry is null ? null : assets.ResolvePath(entry);
    }

    /// <summary>Selects an authored camera shot. Orbit input remains available until the next frame.</summary>
    public void SetShot(CameraShotConfig? shot)
    {
        _appliedShotId = shot?.Id ?? "";
        _shot = shot;
        _shotFocusX = null;
        _shotStarted = (float)_clock.Elapsed.TotalSeconds;
        if (shot is null || _camera is null) return;
        _camera.Position = ToVector(shot.Position);
        _camera.Target = ToVector(shot.Target);
        _camera.Fov = Math.Clamp(shot.Fov, 5f, 120f) * MathF.PI / 180f;
    }

    /// <summary>Centers the active close-up shot on one character slot.</summary>
    public void SetShotFocus(float worldX)
    {
        if (_shot is null || _shot.Mode != CameraMotionMode.Static || _camera is null) return;
        if (!string.Equals(_shot.Trigger, nameof(AnimationTrigger.SelectionStart), StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(_shot.Trigger, nameof(AnimationTrigger.SelectionLock), StringComparison.OrdinalIgnoreCase)) return;
        _shotFocusX = worldX;
        _camera.Position = new Vector3(worldX + _shot.Position.X - _shot.Target.X, _shot.Position.Y, _shot.Position.Z);
        _camera.Target = new Vector3(worldX, _shot.Target.Y, _shot.Target.Z);
    }

    /// <summary>Clear color currently selected for the render context.</summary>
    public Color4 BackgroundColor => _backgroundColor;

    /// <summary>Sets the clear color used by the live viewport. Grid uses a dark clear color with an editor overlay.</summary>
    public void SetBackgroundMode(string? mode)
    {
        BackgroundMode = mode switch
        {
            "White" or "白色" => "White",
            "Gray" or "灰色" => "Gray",
            "Grid" or "网格" => "Grid",
            _ => "Black"
        };
        _backgroundColor = BackgroundMode switch
        {
            "White" => new Color4(0.96f, 0.965f, 0.975f, 1f),
            "Gray" => new Color4(0.20f, 0.215f, 0.24f, 1f),
            "Grid" => new Color4(0.035f, 0.045f, 0.065f, 1f),
            _ => new Color4(0.012f, 0.018f, 0.03f, 1f)
        };
    }

    /// <summary>Switch the current animation, optionally restarting it.</summary>
    public void SetAction(AnimationActionConfig? action, bool restart = false)
    {
        _action = action;
        if (restart || action is not null) _actionStarted = (float)_clock.Elapsed.TotalSeconds;
    }

    /// <summary>Frame the authored front view.</summary>
    public void ResetCamera()
    {
        if (_scene is null) return;
        var shot = _scene.CameraShots.FirstOrDefault(c => c.Id == _scene.ActiveCameraShotId) ?? _scene.CameraShots.FirstOrDefault();
        if (shot is not null) SetShot(shot);
    }

    /// <summary>Returns the current editor camera yaw and pitch in degrees.</summary>
    public (float Yaw, float Pitch) GetCameraAngles()
    {
        if (_camera is null) return (0, 0);
        var d = _camera.Position - _camera.Target;
        var length = d.Length();
        if (length < 0.0001f) return (0, 0);
        return (MathF.Atan2(d.X, -d.Z) * 180f / MathF.PI,
            MathF.Asin(Math.Clamp(d.Y / length, -1f, 1f)) * 180f / MathF.PI);
    }

    /// <summary>Sets a standard inspection angle and stops authored camera motion.</summary>
    public void SetEditorView(int preset)
    {
        if (_camera is null) return;
        var target = _shot is not null ? ToVector(_shot.Target) : new Vector3(0, 1.05f, 0);
        _shot = null;
        _camera.Target = target;
        _camera.Position = preset switch
        {
            1 => target + new Vector3(0, 0, -4.2f),
            3 => target + new Vector3(-4.2f, 0, 0),
            7 => target + new Vector3(0, 4.2f, 0.01f),
            _ => target + new Vector3(2.8f, 1.2f, -3.2f)
        };
    }

    /// <summary>Orbit the inspection camera around its target.</summary>
    public void OrbitCamera(float deltaYawDegrees, float deltaPitchDegrees)
    {
        if (_camera is null) return;
        var offset = _camera.Position - _camera.Target;
        var radius = offset.Length();
        if (radius < 0.0001f) return;
        var yaw = MathF.Atan2(offset.X, -offset.Z) + deltaYawDegrees * MathF.PI / 180f;
        var pitch = MathF.Atan2(offset.Y, MathF.Sqrt(offset.X * offset.X + offset.Z * offset.Z)) + deltaPitchDegrees * MathF.PI / 180f;
        pitch = Math.Clamp(pitch, -1.42f, 1.42f);
        var horizontal = MathF.Cos(pitch);
        _camera.Position = _camera.Target + new Vector3(MathF.Sin(yaw) * horizontal, MathF.Sin(pitch), -MathF.Cos(yaw) * horizontal) * radius;
        _shot = null;
    }

    /// <summary>Pan the inspection camera using mouse pixel deltas.</summary>
    public void PanCamera(float deltaXPixels, float deltaYPixels, float viewHeight)
    {
        if (_camera is null || viewHeight <= 1f) return;
        var forward = Vector3.Normalize(_camera.Target - _camera.Position);
        var right = Vector3.Cross(forward, Vector3.UnitY);
        if (right.LengthSquared() < 1e-6f) right = Vector3.UnitX; else right = Vector3.Normalize(right);
        var up = Vector3.Normalize(Vector3.Cross(right, forward));
        var distance = Vector3.Distance(_camera.Position, _camera.Target);
        var scale = 2f * distance * MathF.Tan(_camera.Fov * .5f) / viewHeight;
        var delta = (-right * deltaXPixels + up * deltaYPixels) * scale;
        _camera.Position += delta;
        _camera.Target += delta;
        _shot = null;
    }

    /// <summary>Zoom the inspection camera by a positive distance factor.</summary>
    public void ZoomCamera(float factor)
    {
        if (_camera is null || !float.IsFinite(factor) || factor <= 0f) return;
        var offset = _camera.Position - _camera.Target;
        var radius = Math.Clamp(offset.Length() * factor, 0.12f, 80f);
        if (offset.LengthSquared() < 1e-8f) offset = new Vector3(0, 0, -1);
        _camera.Position = _camera.Target + Vector3.Normalize(offset) * radius;
        _shot = null;
    }

    /// <summary>Return the first visible model hit by a viewport ray, or an empty string.</summary>
    public string PickModelAt(Vector2 point, float width, float height)
    {
        if (_camera is null || _world is null || width <= 0f || height <= 0f) return "";
        var bestArea = float.PositiveInfinity;
        var bestId = "";
        // Use the projected silhouette for picking. Skinned character meshes and
        // imported geometry can have CPU bounds that are not reliable for ray tests.
        foreach (var id in _models.Keys)
        {
            var hull = GetModelOutlinePoints(id, width, height);
            if (hull.Count < 3 || !PointInPolygon(point, hull)) continue;
            var area = 0f;
            for (var i = 0; i < hull.Count; i++)
            {
                var next = hull[(i + 1) % hull.Count];
                area += hull[i].X * next.Y - next.X * hull[i].Y;
            }
            area = MathF.Abs(area) * 0.5f;
            if (area < bestArea) { bestArea = area; bestId = id; }
        }
        return bestId;
    }

    private static bool PointInPolygon(Vector2 point, IReadOnlyList<Vector2> polygon)
    {
        var inside = false;
        for (var i = 0; i < polygon.Count; i++)
        {
            var a = polygon[i];
            var b = polygon[(i + 1) % polygon.Count];
            if ((a.Y > point.Y) != (b.Y > point.Y)
                && point.X < (b.X - a.X) * (point.Y - a.Y) / (b.Y - a.Y) + a.X)
                inside = !inside;
        }
        return inside;
    }

    /// <summary>Gets the world-space pivot for the transform gizmo of a model or authored node.</summary>
    public Vector3? GetGizmoAnchor(string modelId, string? nodeName)
    {
        if (!_models.TryGetValue(modelId, out var slot)) return null;
        _world?.World.UpdateTransforms();
        if (!string.IsNullOrWhiteSpace(nodeName) && slot.Nodes.TryGetValue(nodeName, out var node))
            return node.Node.WorldTransform.Value.Translation;
        return slot.Wrapper.WorldTransform.Value.Translation + Vector3.UnitY * 1.15f * Math.Max(0.2f, slot.Model.Transform.Scale.Y);
    }

    /// <summary>Projects a convex outline of the model's visible meshes for selection highlighting.</summary>
    public IReadOnlyList<Vector2> GetModelOutlinePoints(string modelId, float width, float height)
    {
        if (!_models.TryGetValue(modelId, out var slot) || _world is null || _camera is null || width <= 1f || height <= 1f)
            return Array.Empty<Vector2>();
        _world.World.UpdateTransforms();
        var projected = new List<Vector2>();
        var stack = new Stack<Node>();
        stack.Push(slot.Wrapper);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            if (!node.Enabled) continue;
            if (node is MeshNode { IsMeshValid: true } mesh && !mesh.Geometry.BoundingBoxLocal.IsEmpty)
            {
                var box = mesh.Geometry.BoundingBoxLocal;
                var transform = mesh.WorldTransform.Value;
                for (var i = 0; i < 8; i++)
                {
                    var local = new Vector3((i & 1) == 0 ? box.Minimum.X : box.Maximum.X,
                        (i & 2) == 0 ? box.Minimum.Y : box.Maximum.Y,
                        (i & 4) == 0 ? box.Minimum.Z : box.Maximum.Z);
                    if (ProjectToScreen(Vector3.Transform(local, transform), width, height) is { } point)
                        projected.Add(point);
                }
            }
            foreach (var child in node.Children ?? []) stack.Push(child);
        }
        if (projected.Count < 3) return Array.Empty<Vector2>();
        projected.Sort((a, b) => a.X == b.X ? a.Y.CompareTo(b.Y) : a.X.CompareTo(b.X));
        static float Cross(Vector2 o, Vector2 a, Vector2 b) => (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);
        var hull = new List<Vector2>(projected.Count * 2);
        foreach (var p in projected)
        {
            while (hull.Count >= 2 && Cross(hull[^2], hull[^1], p) <= 0f) hull.RemoveAt(hull.Count - 1);
            hull.Add(p);
        }
        var lowerCount = hull.Count + 1;
        for (var i = projected.Count - 2; i >= 0; i--)
        {
            var p = projected[i];
            while (hull.Count >= lowerCount && Cross(hull[^2], hull[^1], p) <= 0f) hull.RemoveAt(hull.Count - 1);
            hull.Add(p);
        }
        if (hull.Count > 1) hull.RemoveAt(hull.Count - 1);
        return hull;
    }

    /// <summary>Projects a world point into the current viewport in WPF device-independent pixels.</summary>
    public Vector2? ProjectToScreen(Vector3 world, float width, float height)
    {
        if (_camera is null || width <= 0f || height <= 0f) return null;
        var forward = Vector3.Normalize(_camera.Target - _camera.Position);
        var right = Vector3.Cross(forward, Vector3.UnitY);
        right = right.LengthSquared() < 1e-6f ? Vector3.UnitX : Vector3.Normalize(right);
        var up = Vector3.Normalize(Vector3.Cross(right, forward));
        var relative = world - _camera.Position;
        var depth = Vector3.Dot(relative, forward);
        if (depth <= 0.05f) return null;
        var tan = MathF.Tan(_camera.Fov * .5f);
        var ndcX = Vector3.Dot(relative, right) / (depth * tan * width / height);
        var ndcY = Vector3.Dot(relative, up) / (depth * tan);
        return new Vector2((ndcX * .5f + .5f) * width, (1f - (ndcY * .5f + .5f)) * height);
    }

    /// <summary>Intersects the viewport ray at a point with the ground plane (Y = 0).</summary>
    public Vector3? ScreenPointToGround(Vector2 point, float width, float height)
    {
        if (_camera is null || width <= 0f || height <= 0f) return null;
        var forward = Vector3.Normalize(_camera.Target - _camera.Position);
        var right = Vector3.Cross(forward, Vector3.UnitY);
        right = right.LengthSquared() < 1e-6f ? Vector3.UnitX : Vector3.Normalize(right);
        var up = Vector3.Normalize(Vector3.Cross(right, forward));
        var tan = MathF.Tan(_camera.Fov * .5f);
        var ndcX = point.X / width * 2f - 1f;
        var ndcY = 1f - point.Y / height * 2f;
        var direction = Vector3.Normalize(forward + right * (ndcX * tan * width / height) + up * (ndcY * tan));
        if (direction.Y > -0.001f) return null;
        var distance = -_camera.Position.Y / direction.Y;
        return distance > 0f && distance < 200f ? _camera.Position + direction * distance : null;
    }

    /// <summary>Returns world units per pixel at the depth of a world point.</summary>
    public float ScreenScaleAt(Vector3 world, float height)
    {
        if (_camera is null || height <= 0f) return 0.01f;
        var forward = Vector3.Normalize(_camera.Target - _camera.Position);
        var depth = MathF.Max(0.1f, Vector3.Dot(world - _camera.Position, forward));
        return 2f * depth * MathF.Tan(_camera.Fov * .5f) / height;
    }

    /// <summary>Applies an edited root transform to a loaded model without reimporting geometry.</summary>
    public void ApplyModelTransform(string modelId)
    {
        if (!_models.TryGetValue(modelId, out var slot)) return;
        ApplyTransform(slot.Wrapper, slot.Model.Transform);
        _world?.World.UpdateTransforms();
    }

    /// <summary>Updates a runtime character preview transform on every pointer move.</summary>
    public bool UpdateRuntimeCharacterTransform(string key, TransformValue transform)
    {
        if (!_models.TryGetValue(key, out var slot)) return false;
        slot.Model.Transform = CloneTransform(transform);
        slot.BasePosition = ToVector(transform.Position);
        ApplyTransform(slot.Wrapper, slot.Model.Transform);
        _world?.World.UpdateTransforms();
        return true;
    }

    /// <summary>Evaluates shot motion and authored procedural animation for one frame.</summary>
    internal void Tick(float _)
    {
        _frameCount++;
        if (DebugLogging && _frameCount % 120 == 1)
            Dbg($"tick {_frameCount} cam={_camera?.Position} target={_camera?.Target} models={_models.Count} imported={_imports.Count} lights={_lights.Count}");
        if (_camera is null || _shot is null && _scene is null) return;
        var now = (float)_clock.Elapsed.TotalSeconds;
        if (_shot is not null)
        {
            var p = ToVector(_shot.Position);
            var t = ToVector(_shot.Target);
            if (_shotFocusX is float focusX)
            {
                p.X += focusX - t.X;
                t.X = focusX;
            }
            var elapsed = now - _shotStarted;
            switch (_shot.Mode)
            {
                case CameraMotionMode.Orbit:
                    var a = elapsed * _shot.Speed * MathF.Tau;
                    var d = p - t;
                    var r = _shot.Amplitude * MathF.PI / 180f * MathF.Sin(a);
                    var x = d.X * MathF.Cos(r) + d.Z * MathF.Sin(r);
                    var z = -d.X * MathF.Sin(r) + d.Z * MathF.Cos(r);
                    _camera.Position = t + new Vector3(x, d.Y, z);
                    break;
                case CameraMotionMode.Sway:
                    _camera.Position = p + new Vector3(MathF.Sin(elapsed * _shot.Speed * MathF.Tau) * _shot.Amplitude * 0.08f, 0, 0);
                    break;
                case CameraMotionMode.EventPush:
                    var k = _shot.Duration > 0 ? Math.Clamp(elapsed / (_shot.Duration / MathF.Max(_shot.Speed, .01f)), 0, 1) : 0;
                    k = k * k * (3 - 2 * k);
                    _camera.Position = p + (t - p) * (Math.Clamp(_shot.Amplitude, 0f, 1f) * k);
                    break;
            }
        }
        if (_action is not null)
        {
            var elapsed = (now - _actionStarted) * MathF.Max(_action.Speed, .01f);
            var duration = MathF.Max(_action.Duration, .01f);
            var phase = _action.Loop ? (elapsed % duration) / duration : Math.Clamp(elapsed / duration, 0, 1);
            var envelope = _action.Loop ? 1f : MathF.Sin(phase * MathF.PI);
            var angle = phase * MathF.Tau;
            foreach (var item in _models.Values)
            {
                ApplyPose(item, _action, angle, envelope);
                if (!item.Model.IsCharacter) continue;
                var bob = _action.Bob * MathF.Sin(angle) * envelope;
                var entrance = !_action.Loop && _action.Trigger == AnimationTrigger.Entrance ? (1 - phase) * _action.EntranceDistance : 0;
                item.Wrapper.Transform.Translation = item.BasePosition + new Vector3(0, bob, -entrance);
                var q = TransformValue.ToQuaternion(item.Model.Transform.Rotation);
                var sway = Quaternion.CreateFromAxisAngle(Vector3.UnitY, _action.Sway * MathF.Sin(angle * .5f) * MathF.PI / 180f * envelope);
                item.Wrapper.Transform.Rotation = Quaternion.Normalize(sway * q);
                var scale = item.Model.Transform.Scale;
                item.Wrapper.Transform.Scale = new Vector3(scale.X, scale.Y * (1 + _action.Breath * MathF.Sin(angle) * envelope), scale.Z);
            }
        }
    }

    /// <summary>Trigger an authored event action and camera.</summary>
    public void Trigger(AnimationTrigger trigger)
    {
        if (_scene is null) return;
        var action = _scene.Animations.FirstOrDefault(a => a.Enabled && a.Trigger == trigger);
        if (action is not null) SetAction(action, true);
        var shot = _scene.CameraShots.FirstOrDefault(c => c.Enabled && string.Equals(c.Trigger, trigger.ToString(), StringComparison.OrdinalIgnoreCase));
        if (shot is not null) SetShot(shot);
    }

    private void ReleaseSceneNodes()
    {
        // Stop the frame callback before releasing nodes: ticks keep running while a reload
        // awaits texture uploads, and must never animate a disposed scene graph.
        _action = null;
        _shot = null;
        _models.Clear();
        _lights.Clear();
        _materialDefaults.Clear();
        if (_root is not null)
        {
            foreach (var node in _root.Children?.ToArray() ?? [])
            {
                try { _root.RemoveChild(node); } catch { }
            }
            try { _root.Dispose(); } catch { }
        }
        foreach (var import in _imports)
        {
            try { import.Dispose(); } catch { }
        }
        _imports.Clear();
        _root = null;
    }

    private void ClearScene()
    {
        ReleaseSceneNodes();
        _scene = null;
        if (_world is not null) _root = new Node(_world.World, "Helix3DScene");
    }

    private static void ApplyTransform(Node node, TransformValue t)
    {
        node.Transform.Translation = ToVector(t.Position);
        node.Transform.Rotation = TransformValue.ToQuaternion(t.Rotation);
        node.Transform.Scale = new Vector3(t.Scale.X, t.Scale.Y, t.Scale.Z);
    }

    private static Vector3 ToVector(Vec3Value v) => new(v.X, v.Y, v.Z);
    private static Color4 ToColor(ColorValue c) => new(c.R, c.G, c.B, c.A);

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        // Nexus 1.3 can deadlock or crash in Engine.Teardown / ImportResult.Dispose after a
        // viewport has already been detached (observed as an unresponsive UI and frozen
        // desktop when the last window closed). Native GPU resources are therefore
        // intentionally left to the OS process lifetime. Stop managed activity and drop
        // references; never call Teardown from a window close or finalizer.
        Dbg("renderer detached; native teardown skipped to protect the host process");
        _assetsForRuntime = null;
        _client = null;
        _controller = null;
        _camera = null;
        _action = null;
        _shot = null;
    }

    private sealed class RenderClient(SceneRenderer owner, PerspectiveCamera camera) : IViewportClient
    {
        public Camera Camera => camera;
        public IRenderDataProvider? DataProvider => owner._world;
        public ICameraParamsProvider Update(RenderContext context, float deltaTime)
        {
            owner.Tick(deltaTime);
            context.RenderParams.BackgroundColor = owner._backgroundColor;
            return camera;
        }
    }
}
