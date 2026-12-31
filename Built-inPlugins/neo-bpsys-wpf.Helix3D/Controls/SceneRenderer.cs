using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text.Json;
using System.Windows.Threading;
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
using Microsoft.Extensions.Logging;
using neo_bpsys_wpf.Helix3D.Services;

namespace neo_bpsys_wpf.Helix3D.Controls;

/// <summary>
/// 当前活动画面渲染器的节点图（Image 模式）通道状态快照。不可变，可在任意线程读取。
/// </summary>
/// <param name="RendererId">当前活动渲染器 ID。</param>
/// <param name="IsImageMode">节点图是否处于 Image 模式（旧 WPF 调色效果应禁用；此时可能尚无可用管线或编译失败）。</param>
/// <param name="IsCompiled">当前是否有生效的节点图管线（可能来自上一次成功编译）。</param>
/// <param name="IsPending">最新一次图编辑正在编译/等待管线生效。</param>
/// <param name="IsFailed">最近一次编译或管线创建失败。</param>
/// <param name="FailureSummary">失败摘要；无失败时为 null。</param>
/// <param name="Diagnostics">最近一次编译诊断；成功或已清除时为空。</param>
public sealed record RendererShaderStatus(
    string RendererId,
    bool IsImageMode,
    bool IsCompiled,
    bool IsPending,
    bool IsFailed,
    string? FailureSummary,
    IReadOnlyList<ShaderCompileDiagnostic> Diagnostics)
{
    /// <summary>无渲染器或未处于 Image 模式时的空状态。</summary>
    public static readonly RendererShaderStatus Empty = new("", false, false, false, false, null, Array.Empty<ShaderCompileDiagnostic>());
}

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
    private readonly List<(ImportResult Import, List<Node> Layers, int Frames)> _retiredImports = [];
    private readonly List<(Node Node, int Frames)> _retiredNodes = [];
    private readonly Dictionary<MeshNode, MaterialSnapshot> _materialDefaults = [];
    private readonly SemaphoreSlim _loadGate = new(1, 1);
    private readonly object _characterRequestSync = new();
    private readonly Dictionary<string, int> _characterRequestVersions = new(StringComparer.Ordinal);
    private int _characterRequestVersion;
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
        public GltfAnimationClip? IdleClip { get; set; }
        public AnimationClip? NexClip { get; set; }
        public float IdleStarted { get; set; }
        public List<Node> ShadowLayers { get; } = [];
        public Vector3 BoundsSize { get; set; } = new(1f, 1f, 1f);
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
    /// <summary>When set, keyframe evaluation uses this time instead of the running clock.</summary>
    public float? KeyframePreviewTime { get; set; }
    /// <summary>Limits preview evaluation to one keyframe target when set.</summary>
    public string? KeyframePreviewTarget { get; set; }
    /// <summary>
    /// When enabled, the main editor previews enabled model and light keyframe clips at time zero
    /// so the editing viewport matches the front output at rest. Camera clips are not previewed.
    /// </summary>
    public bool StaticKeyframePreview { get; set; }

    private readonly HashSet<string> _staticKeyframeHold = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>在手动编辑某对象的基础变换后暂停该对象的静态关键帧覆盖，直到重新打开场景。</summary>
    /// <param name="target">关键帧目标标识，格式为 model:ID 或 light:ID。</param>
    public void HoldStaticKeyframePreview(string target)
    {
        if (!string.IsNullOrWhiteSpace(target)) _staticKeyframeHold.Add(target);
    }

    /// <summary>恢复所有静态关键帧预览（切换 3D 包或重新载入时调用）。</summary>
    public void ClearStaticKeyframeHold() => _staticKeyframeHold.Clear();

    /// <summary>判断某对象的静态关键帧预览是否已被手动编辑暂停。</summary>
    /// <param name="target">关键帧目标标识，格式为 model:ID 或 light:ID。</param>
    public bool IsStaticKeyframeHeld(string target) => _staticKeyframeHold.Contains(target);

    /// <summary>读取模型当前实际显示的局部变换（已应用关键帧），用于手动编辑的无跳变交接。</summary>
    /// <param name="modelId">模型标识。</param>
    /// <returns>当前显示的变换；模型不存在时为 null。</returns>
    public TransformValue? GetDisplayedModelTransform(string modelId)
    {
        if (!_models.TryGetValue(modelId, out var slot)) return null;
        var t = slot.Wrapper.Transform;
        return new TransformValue
        {
            Position = new Vec3Value(t.Translation.X, t.Translation.Y, t.Translation.Z),
            Rotation = TransformValue.FromQuaternion(t.Rotation),
            Scale = new Vec3Value(t.Scale.X, t.Scale.Y, t.Scale.Z)
        };
    }
    /// <summary>
    /// Whether keyframe clips advance with the running clock. Live output keeps this enabled;
    /// editors disable it so authored base transforms stay editable while the timeline is not previewing.
    /// </summary>
    public bool ContinuousKeyframePlayback { get; set; } = true;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private static readonly TimeSpan TextureUploadTimeout = TimeSpan.FromSeconds(45);
    private SceneConfig? _scene;
    private float _baseExposure = 1f;
    /// <summary>当前场景的 GPU 画面渲染参数变化。</summary>
    public event Action<RendererEffectParameters>? RendererChanged;
    /// <summary>节点图（Image 模式）通道状态变化；在 UI 线程触发。</summary>
    public event EventHandler? ShaderStatusChanged;

    private NexShaderGraphPass? _shaderGraphPass;
    private readonly object _shaderSync = new();
    private System.Threading.Timer? _shaderDebounce;
    private Dispatcher? _uiDispatcher;
    private long _shaderVersion;
    private string _publishedRendererId = "";
    private bool _publishedIsImage;
    private string _publishedSignature = "";
    private string _lastCompiledSignature = "";
    private string _submittedKey = "";
    // 当前期望生效的节点图缓存键：仅在回到非 Image 模式或末端通道不可用时清空。
    // 用于识别过期管线事件（旧的慢编译在切换图后激活/失败）并触发当前期望图的重新提交。
    private string _desiredKey = "";
    private volatile RendererShaderStatus _shaderStatus = RendererShaderStatus.Empty;
    private const int ShaderCompileDebounceMs = 120;

    /// <summary>当前活动画面渲染器的节点图通道状态；任意线程可读。</summary>
    public RendererShaderStatus ShaderStatus => _shaderStatus;
    private CameraShotConfig? _shot;
    private string _appliedShotId = "";
    private float? _shotFocusX;
    private float _cameraExposureAdd;
    private float _cameraTemperatureAdd;
    private string _lastCameraEffectKey = "";
    // The scene graph caches computed world transforms. During gizmo drags the same
    // transforms are queried repeatedly (renderer update, outline, gizmo), so track
    // whether a full re-evaluation is actually needed.
    private bool _worldTransformsDirty = true;

    private void EnsureWorldTransforms()
    {
        if (_world is null || !_worldTransformsDirty) return;
        _world.World.UpdateTransforms();
        _worldTransformsDirty = false;
    }

    /// <summary>The scene currently loaded by the editor, or null before loading.</summary>
    public SceneConfig? Scene => _scene;
    private Color4 _backgroundColor = new(0.012f, 0.018f, 0.03f, 1f);
    /// <summary>当前视口背景模式。</summary>
    public string BackgroundMode { get; private set; } = "Black";
    private AnimationActionConfig? _action;
    private float _actionStarted;
    private float _shotStarted;
    private bool _disposed;
    private RenderQualitySettings _quality = new();
    private long _frameCount;
    private readonly ILogger<SceneRenderer> _log = PluginLogger.For<SceneRenderer>();

    internal static void Dbg(string message) =>
        PluginLogger.For<SceneRenderer>().LogDebug("[Helix3D] {Message}", message);

    internal static void DbgWarning(string message, Exception? exception = null) =>
        PluginLogger.For<SceneRenderer>().LogWarning(exception, "[Helix3D] {Message}", message);

    private void LogInfo(string message) => _log.LogInformation("[Helix3D] {Message}", message);

    private void LogWarning(string message, Exception? exception = null) =>
        _log.LogWarning(exception, "[Helix3D] {Message}", message);

    private void LogError(string message, Exception exception) =>
        _log.LogError(exception, "[Helix3D] {Message}", message);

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
        // Nex 1.4 DrawStreamBase never advances its per-frame ring slot during incremental
        // updates. With two frames in flight the CPU can overwrite the MeshDraw buffer a
        // previous submit is still reading (invalid 64-bit GPU addresses -> MMU fault ->
        // WaitForIdle never completes). Serializing submissions makes the ring buffer safe.
        GraphicsSettings.MaxFrameInFlight = 1;
        _quality = settings;
        _uiDispatcher = Dispatcher.CurrentDispatcher;
        VulkanStartupGuard.EnsureReady(settings);
        using var d3d = new D3D11DeviceManager();
        _context = VulkanBuilder.CreateHeadless(new VulkanContextConfig
        {
            // Production windows must not depend on optional validation layers; a broken or
            // mismatched layer installed on the machine can crash native instance creation.
            EnableValidation = false,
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
        var shaderPass = new NexShaderGraphPass();
        _engine = builder.Build();
        InstallShaderGraphPass(_engine, shaderPass);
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
            LogWarning("后处理配置失败", ex);
        }
        _world = _engine.CreateWorldDataProvider();
        if (!_world.Initialize()) throw new InvalidOperationException("无法初始化渲染数据");
        InstallSharedPbrPoolAnchor();
        _root = new Node(_world.World, "Helix3DScene");
        _camera = new PerspectiveCamera { Position = new Vector3(0, 1.25f, -4.4f), Target = new Vector3(0, 1.05f, 0), Fov = 38f * MathF.PI / 180f, FarPlane = 200f };
        _controller = new OrbitCameraController(_camera);
        _client = new RenderClient(this, _camera);
        LogInfo($"renderer initialized engine={_engine is not null} world={_world is not null}");
    }

    /// <summary>
    /// 按 Nex 探针验证的方式安装末端节点图通道：Build 之后移除
    /// <see cref="RenderToFinalNode"/> 并以同名 Output 阶段 pass 的
    /// <see cref="NexShaderGraphPass"/> 取而代之。仅 builder.AddNode 而不移除旧节点时，
    /// 旧节点仍会写入 FinalOutputTex，节点图不会在画面上生效。
    /// </summary>
    private void InstallShaderGraphPass(Engine engine, NexShaderGraphPass pass)
    {
        RenderToFinalNode? finalNode = null;
        try
        {
            finalNode = engine.GetRenderNode<RenderToFinalNode>();
            if (finalNode is not null)
            {
                engine.WaitForIdle();
                engine.RemoveNode(finalNode);
            }
        }
        catch (Exception ex)
        {
            LogWarning("移除 RenderToFinalNode 失败，节点图通道未安装", ex);
            return;
        }

        try
        {
            if (!engine.AddNode(pass))
            {
                LogWarning("节点图末端通道注册失败，回退到 RenderToFinalNode");
                try { engine.RemoveNode(pass); }
                catch (Exception ex) { LogWarning("清理未生效的节点图通道失败", ex); }
                RestoreFinalNode(engine, finalNode);
                return;
            }
        }
        catch (Exception ex)
        {
            LogWarning("节点图末端通道注册异常，回退到 RenderToFinalNode", ex);
            try { engine.RemoveNode(pass); }
            catch (Exception cleanupEx) { LogWarning("清理未生效的节点图通道失败", cleanupEx); }
            RestoreFinalNode(engine, finalNode);
            return;
        }

        _shaderGraphPass = pass;
        pass.PipelineActivated += OnShaderPipelineActivated;
        pass.PipelineFailed += OnShaderPipelineFailed;
        LogInfo("节点图末端通道已安装于 RenderStage.Output（替换 RenderToFinalNode）");
    }

    private void RestoreFinalNode(Engine engine, RenderToFinalNode? finalNode)
    {
        if (finalNode is null) return;
        try
        {
            if (engine.AddNode(finalNode))
                LogWarning("已恢复 RenderToFinalNode 作为末端输出节点");
            else
                LogWarning("恢复 RenderToFinalNode 失败（AddNode 返回 false）");
        }
        catch (Exception ex)
        {
            LogWarning("恢复 RenderToFinalNode 异常", ex);
        }
    }

    // Nex 1.4 broadcasts PBR material updates through a process-wide event bus, while each
    // engine owns an independent material pool. Keeping one high anchor slot in every pool
    // stops events from another window from addressing past this pool's last slot, as long as
    // the number of live materials stays within this budget. 2048 covers a conservative worst
    // case of 150 concurrently loaded models, each with 4 glTF materials and 9 SOFT shadow
    // layers (150 * (4 + 9) = 1950), plus the anchor and a small margin. Exceeding the budget
    // still grows the pool and can trigger Nex's cross-engine partial PBR upload exception;
    // the real fix belongs in Helix Toolkit Nex.
    private const int SharedPbrPoolSize = 2048;
    private const int SharedPbrPoolWarningThreshold = SharedPbrPoolSize - 16;

    /// <summary>
    /// Keeps one high material slot in every engine's pool so cross-engine PBR events from
    /// another window cannot address past this pool's last slot.
    /// </summary>
    private void InstallSharedPbrPoolAnchor()
    {
        if (_world is null) return;
        try
        {
            var manager = _world.ResourceManager.PBRPropertyManager;
            var entries = new List<PBRMaterialProperties>(SharedPbrPoolSize);
            for (var i = 0; i < SharedPbrPoolSize; i++) entries.Add(manager.Create(PBRShadingMode.PBR));
            var anchor = entries.OrderBy(m => m.Index).Last();
            foreach (var entry in entries)
            {
                if (!ReferenceEquals(entry, anchor)) entry.Dispose();
            }
            _pbrEventAnchor = anchor;
            Dbg($"pbr pool anchored index={anchor.Index} headroom={SharedPbrPoolSize}");
        }
        catch (Exception ex)
        {
            LogWarning("PBR 共享池锚点初始化失败", ex);
        }
    }

    private void LogPbrPoolHeadroom()
    {
        try
        {
            var count = _world?.ResourceManager.PBRPropertyManager.Count ?? 0;
            if (count >= SharedPbrPoolWarningThreshold)
                Dbg($"pbr pool live materials={count} approaching headroom={SharedPbrPoolSize}; cross-engine PBR updates may exceed the anchor");
        }
        catch (Exception ex)
        {
            LogWarning("PBR 共享池占用检查失败", ex);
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
                ImportResult? result = null;
                try
                {
                    var preparedPath = await Task.Run(() => ModelFilePreprocessor.Prepare(path, ct), ct);
                    result = await ImportPreparedAsync(preparedPath, ct);
                    await result.WhenTexturesReadyAsync().WaitAsync(TextureUploadTimeout, ct);
                    if (_disposed)
                    {
                        try { result.Dispose(); } catch { }
                        return;
                    }
                    Dbg($"import success={result.Success} root={result.RootNode is not null} children={result.RootNode?.Children?.Count ?? -1}");
                    if (!result.Success || result.RootNode is null)
                    {
                        try { result.Dispose(); } catch { }
                        continue;
                    }
                    CreateModelSlot(model.Id, model, result, preparedPath);
                    result = null;
                    Dbg($"model attached total={_models.Count}");
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException)
                {
                    RetireImport(result);
                    LogWarning($"场景模型导入失败：{model.Id}", ex);
                }
                catch (Exception ex)
                {
                    RetireImport(result);
                    LogError($"场景模型导入发生未预期异常：{model.Id}", ex);
                }
            }
            SyncLights(scene);
            SetShot(scene.CameraShots.FirstOrDefault(c => c.Id == scene.ActiveCameraShotId) ?? scene.CameraShots.FirstOrDefault(c => c.Enabled));
            SetAction(scene.Animations.FirstOrDefault(a => a.Enabled && a.Trigger == AnimationTrigger.Idle), true);
            _world!.World.SortSceneNodes();
            EnsureWorldTransforms();
            var rendererParams = EvaluateRenderer(scene);
            ApplyRendererTone(rendererParams);
            RendererChanged?.Invoke(rendererParams);
            PublishRendererShader(scene);
            UpdateShadowLayers();
            LogInfo($"scene loaded models={_models.Count} lights={_lights.Count} shot={_shot?.Name ?? "<null>"}");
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
            RemoveModelSlot(key);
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
                // Node transforms changed outside Tick(); force the cached world transform
                // pass to run so the rendered model, outline and gizmo stay in lockstep.
                _worldTransformsDirty = true;
                continue;
            }
            if (_models.ContainsKey(model.Id)) RemoveModelSlot(model.Id);
            if (!model.Visible) continue;
            var path = ResolveModel(model.AssetId, assets);
            if (path is null) continue;
            ImportResult? result = null;
            try
            {
                var preparedPath = await Task.Run(() => ModelFilePreprocessor.Prepare(path, ct), ct);
                result = await ImportPreparedAsync(preparedPath, ct);
                await result.WhenTexturesReadyAsync().WaitAsync(TextureUploadTimeout, ct);
                if (_disposed) { result.Dispose(); return; }
                if (!result.Success || result.RootNode is null) { try { result.Dispose(); } catch { } result = null; continue; }
                CreateModelSlot(model.Id, model, result, preparedPath);
                result = null;
                Dbg($"live model attached {model.Id} total={_models.Count}");
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException)
            {
                RetireImport(result);
                LogWarning($"场景模型更新导入失败：{model.Id}", ex);
            }
            catch (Exception ex)
            {
                RetireImport(result);
                LogError($"场景模型更新导入发生未预期异常：{model.Id}", ex);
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
        EnsureWorldTransforms();
        var rendererParams = EvaluateRenderer(scene);
        ApplyRendererTone(rendererParams);
        RendererChanged?.Invoke(rendererParams);
        PublishRendererShader(scene);
        UpdateShadowLayers();
        LogInfo($"scene updated models={_models.Count} lights={_lights.Count}");
    }

    private void SyncLights(SceneConfig scene)
    {
        var desired = scene.Lights.Where(l => l.Enabled).ToList();
        // Most scene updates (transform edits, gizmo drags, keyframe edits) do not change
        // the lighting. Rebuilding every light node forces Nex to recreate pipeline state
        // and is a large part of the latency after each editor commit, so update in place
        // whenever the enabled light set and node types are unchanged.
        if (desired.Count == _lights.Count)
        {
            var compatible = true;
            for (var i = 0; i < desired.Count; i++)
            {
                var (config, node) = _lights[i];
                if (!string.Equals(config.Id, desired[i].Id, StringComparison.Ordinal) ||
                    config.Kind != desired[i].Kind || node is null ||
                    !LightNodeMatchesKind(node, desired[i].Kind))
                {
                    compatible = false;
                    break;
                }
            }
            if (compatible)
            {
                for (var i = 0; i < desired.Count; i++)
                {
                    var config = desired[i];
                    var node = _lights[i].Node;
                    ApplyLightProperties(node, config);
                    _lights[i] = (config, node);
                }
                return;
            }
        }
        foreach (var (_, old) in _lights)
        {
            old.Enabled = false;
            try { _root?.RemoveChild(old); } catch { }
            RetireNode(old);
        }
        _lights.Clear();
        foreach (var light in desired)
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

    // The light config instances are the same objects the editor mutates, so Kind changes
    // are not visible by comparing config.Kind with the old entry. Check the node type that
    // was actually created instead; otherwise a former directional light becomes an
    // unbounded red directional light after switching it to Point.
    private static bool LightNodeMatchesKind(Node node, LightKind kind) => (node, kind) switch
    {
        (DirectionalLightNode, LightKind.Directional) => true,
        (PointLightNode, LightKind.Point) => true,
        (SpotLightNode, LightKind.Spot) => true,
        _ => false
    };

    private static void ApplyLightProperties(Node node, LightConfig light)
    {
        switch (node)
        {
            case DirectionalLightNode directional:
                directional.Color = ToColor(light.Color);
                directional.Intensity = light.Intensity;
                directional.Direction = ToVector(light.Direction);
                break;
            case PointLightNode point:
                point.Color = ToColor(light.Color);
                point.Intensity = light.Intensity;
                point.Range = light.Range;
                point.Position = ToVector(light.Position);
                break;
            case SpotLightNode spot:
                spot.Color = ToColor(light.Color);
                spot.Intensity = light.Intensity;
                spot.Range = light.Range;
                spot.Position = ToVector(light.Position);
                spot.Direction = ToVector(light.Direction);
                spot.SpotAngles = new Vector2(MathF.Cos(light.InnerAngle * MathF.PI / 360f), MathF.Cos(light.OuterAngle * MathF.PI / 360f));
                break;
        }
    }

    private Node CreateModelSlot(string key, ModelInstance model, ImportResult result, string? animationSourcePath = null)
    {
        if (_models.ContainsKey(key)) RemoveModelSlot(key);
        var wrapper = new Node(_world!.World, "instance:" + key);
        _root!.AddChild(wrapper);
        var fit = new Node(_world.World, "fit:" + key);
        wrapper.AddChild(fit);
        fit.AddChild(result.RootNode);
        _imports.Add(result);
        _worldTransformsDirty = true;
        EnsureWorldTransforms();
        if (model.IsCharacter || model.AutoFit)
            FitCharacter(fit, result.RootNode);
        CaptureMaterialDefaults(result.RootNode);
        ApplyAppearance(model, _scene, result.RootNode);
        ApplyTransform(wrapper, model.Transform);
        // FitCharacter and ApplyTransform above mutate nodes after the initial
        // EnsureWorldTransforms() call, so the cached pass must run again.
        _worldTransformsDirty = true;
        wrapper.Enabled = model.Visible;
        var slot = new ModelSlot(wrapper, fit, model, result);
        foreach (var pair in CollectPoseNodes(result.RootNode)) slot.Nodes[pair.Key] = pair.Value;
        if (!string.IsNullOrWhiteSpace(animationSourcePath))
        {
            slot.NexClip = SelectIdleAnimation(result.Animations);
            if (slot.NexClip is null)
                slot.IdleClip = GltfAnimationClip.Load(animationSourcePath);
            if (slot.NexClip is not null || slot.IdleClip is not null)
                slot.IdleStarted = (float)_clock.Elapsed.TotalSeconds;
        }
        _models[key] = slot;
        _worldTransformsDirty = true;
        EnsureWorldTransforms();
        ComputeSlotBounds(slot);
        CreateShadowLayers(slot);
        LogPbrPoolHeadroom();
        // Adding rows to the static index buffer repacks Geometry.IndexOffset, while Nex
        // keeps FirstIndex cached in every already-built MeshDraw. Force all streams to
        // rebuild on the next frame so existing models never keep a stale index offset.
        RequestMeshDrawStreamRebuild("model slot created");
        return wrapper;
    }

    private void ComputeSlotBounds(ModelSlot slot)
    {
        var min = new Vector3(float.PositiveInfinity);
        var max = new Vector3(float.NegativeInfinity);
        var stack = new Stack<Node>();
        stack.Push(slot.Import.RootNode);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            if (!node.Enabled) continue;
            if (node is MeshNode mesh && TryGetMeshWorldBounds(mesh, out var meshMin, out var meshMax))
            {
                min = Vector3.Min(min, meshMin);
                max = Vector3.Max(max, meshMax);
            }
            foreach (var child in node.Children ?? []) stack.Push(child);
        }
        if (min.X > max.X) return;
        var scale = slot.Wrapper.Transform.Scale;
        var size = max - min;
        slot.BoundsSize = new Vector3(
            size.X / MathF.Max(MathF.Abs(scale.X), 0.01f),
            size.Y / MathF.Max(MathF.Abs(scale.Y), 0.01f),
            size.Z / MathF.Max(MathF.Abs(scale.Z), 0.01f));
    }

    private void CreateShadowLayers(ModelSlot slot)
    {
        if (_root is null || _world is null) return;
        var quality = _quality?.Shadows ?? ShadowQuality.Off;
        if (quality is ShadowQuality.Off or ShadowQuality.Low) return;
        // The built-in stage is scenery, not a shadow caster: projecting its bounds onto
        // itself would paint a huge dark ellipse across the whole floor.
        if (slot.Model.AssetId == BuiltinAssets.DefaultStageId) return;
        try
        {
            // Nex 1.3 has no shadow-map node. Build a ground-projected blob shadow whose edge
            // softness follows the quality preset: HARD is one crisp disc, PCF is a small
            // 5-sample kernel, SOFT blends a wider 9-sample kernel.
            var samples = quality switch
            {
                ShadowQuality.Medium => new[] { (0f, 0f, 0.56f, 0.34f, 0.34f) },
                ShadowQuality.High => new[]
                {
                    (0f, 0f, 0.50f, 0.31f, 0.090f),
                    (0.10f, 0f, 0.45f, 0.28f, 0.065f), (-0.10f, 0f, 0.45f, 0.28f, 0.065f),
                    (0f, 0.07f, 0.45f, 0.26f, 0.065f), (0f, -0.07f, 0.45f, 0.26f, 0.065f)
                },
                _ => new[]
                {
                    (0f, 0f, 0.50f, 0.31f, 0.060f),
                    (0.16f, 0f, 0.43f, 0.27f, 0.038f), (-0.16f, 0f, 0.43f, 0.27f, 0.038f),
                    (0f, 0.11f, 0.43f, 0.25f, 0.038f), (0f, -0.11f, 0.43f, 0.25f, 0.038f),
                    (0.12f, 0.08f, 0.38f, 0.23f, 0.028f), (-0.12f, 0.08f, 0.38f, 0.23f, 0.028f),
                    (0.12f, -0.08f, 0.38f, 0.23f, 0.028f), (-0.12f, -0.08f, 0.38f, 0.23f, 0.028f)
                }
            };
            for (var layer = 0; layer < samples.Length; layer++)
            {
                var (ox, oz, rx, rz, opacity) = samples[layer];
                Geometry? geometry = null;
                PBRMaterialProperties? material = null;
                try
                {
                    var builder = new MeshBuilder();
                    builder.AddEllipsoid(new Vector3(ox, 0f, oz), rx, 0.0025f, rz, 24, 4);
                    geometry = builder.ToMesh().ToGeometry();
                    // MeshDrawInfo is only valid when the geometry is registered with the manager.
                    var handle = _world.ResourceManager.Geometries.Add(geometry);
                    if (!handle.Valid)
                        throw new InvalidOperationException("Failed to register shadow layer geometry.");
                    material = _world.ResourceManager.PBRPropertyManager.Create(PBRShadingMode.PBR);
                    material.Albedo = new Color4(0.01f, 0.015f, 0.025f, 1f);
                    material.Opacity = opacity;
                    material.Metallic = 0f;
                    material.Roughness = 1f;
                    material.Ambient = new Color4(0.01f, 0.015f, 0.025f, 1f);
                    var shadow = new MeshNode(_world.World, $"shadow:{slot.Model.Id}:{layer}")
                    {
                        Geometry = geometry,
                        MaterialProperties = material,
                        IsTransparent = true
                    };
                    _root.AddChild(shadow);
                    slot.ShadowLayers.Add(shadow);
                    // Ownership moved to the shadow layer; it releases both resources at a safe point.
                    geometry = null;
                    material = null;
                }
                finally
                {
                    if (geometry is not null) { try { geometry.Dispose(); } catch { } }
                    if (material is not null) { try { material.Dispose(); } catch { } }
                }
            }
            UpdateShadowLayers();
        }
        catch (Exception ex)
        {
            LogWarning("阴影层创建失败，已跳过", ex);
        }
    }

    private void UpdateShadowLayers()
    {
        if (_quality?.Shadows is ShadowQuality.Off or ShadowQuality.Low) return;
        foreach (var slot in _models.Values)
        {
            if (slot.ShadowLayers.Count == 0) continue;
            var visible = slot.Wrapper.Enabled && slot.Model.Visible && slot.Model.CastShadow;
            var position = slot.Wrapper.Transform.Translation;
            var scale = slot.Wrapper.Transform.Scale;
            var absX = MathF.Abs(scale.X);
            var absY = MathF.Abs(scale.Y);
            var absZ = MathF.Abs(scale.Z);
            var width = MathF.Max(slot.BoundsSize.X * absX, slot.BoundsSize.Z * absZ);
            var height = slot.BoundsSize.Y * absY;
            if (!float.IsFinite(width) || width < 1e-3f) width = 0.6f;
            if (!float.IsFinite(height) || height < 1e-3f) height = 1f;
            // Project the model bounds along the strongest shadow-casting light so that the
            // soft blob reads as a cast shadow rather than a fixed disc under the feet.
            FindShadowDirection(slot, out var offset);
            var offsetLength = offset.Length();
            var centerX = position.X + offset.X * 0.5f;
            var centerZ = position.Z + offset.Z * 0.5f;
            var rotation = offsetLength > 1e-3f
                ? Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.Atan2(offset.X, offset.Z))
                : Quaternion.Identity;
            var groundY = position.Y + 0.006f;
            for (var i = 0; i < slot.ShadowLayers.Count; i++)
            {
                var layer = slot.ShadowLayers[i];
                var box = (layer as MeshNode)?.Geometry?.BoundingBoxLocal ?? default;
                var baseRx = box.IsEmpty ? 0.5f : MathF.Max((box.Maximum.X - box.Minimum.X) * 0.5f, 0.01f);
                var baseRz = box.IsEmpty ? 0.31f : MathF.Max((box.Maximum.Z - box.Minimum.Z) * 0.5f, 0.01f);
                var layerHalfWidth = width * 0.44f;
                var layerHalfLength = MathF.Max(width * 0.26f, 0.08f) + offsetLength * 0.5f;
                var layerCenter = new Vector3(centerX, groundY, centerZ);
                layer.Enabled = visible && ShadowReceivesOnAnyModel(slot, layerCenter, layerHalfWidth, layerHalfLength);
                layer.Transform.Rotation = rotation;
                layer.Transform.Translation = new Vector3(centerX, groundY + i * 0.0007f, centerZ);
                var sx = Math.Clamp(layerHalfWidth / baseRx, 0.05f, 20f);
                var sz = Math.Clamp(layerHalfLength / baseRz, 0.05f, 20f);
                layer.Transform.Scale = new Vector3(sx, 1f, sz);
            }
        }
    }

    /// <summary>刷新模型阴影层（生成/接收开关变化后调用）。</summary>
    public void RefreshShadows()
    {
        if (!_disposed) UpdateShadowLayers();
    }

    private bool ShadowReceivesOnAnyModel(ModelSlot caster, Vector3 center, float radiusX, float radiusZ)
    {
        var hasReceiver = false;
        foreach (var other in _models.Values)
        {
            if (ReferenceEquals(other, caster)) continue;
            if (!other.Wrapper.Enabled || !other.Model.Visible) continue;
            var p = other.Wrapper.Transform.Translation;
            var s = other.Wrapper.Transform.Scale;
            var halfX = MathF.Abs(other.BoundsSize.X * s.X) * 0.5f;
            var halfZ = MathF.Abs(other.BoundsSize.Z * s.Z) * 0.5f;
            if (halfX < 1e-3f || halfZ < 1e-3f) continue;
            if (MathF.Abs(center.X - p.X) > halfX + radiusX * 0.35f ||
                MathF.Abs(center.Z - p.Z) > halfZ + radiusZ * 0.35f) continue;
            hasReceiver = true;
            if (other.Model.ReceiveShadow) return true;
        }
        return !hasReceiver;
    }

    private void FindShadowDirection(ModelSlot slot, out Vector3 offset)
    {
        offset = Vector3.Zero;
        var position = slot.Wrapper.Transform.Translation;
        var height = MathF.Max(slot.BoundsSize.Y * MathF.Abs(slot.Wrapper.Transform.Scale.Y), 0.1f);
        var center = position + new Vector3(0f, height * 0.5f, 0f);
        var bestScore = 0f;
        foreach (var (config, _) in _lights)
        {
            if (!config.Enabled || !config.CastShadows || config.Intensity <= 1e-4f) continue;
            var lightPosition = ToVector(config.Position);
            Vector3 dir;
            float score;
            if (config.Kind == LightKind.Directional)
            {
                dir = ToVector(config.Direction);
                score = config.Intensity * 4f + 1f;
            }
            else
            {
                dir = center - lightPosition;
                var distance = dir.Length();
                if (distance < 1e-4f) continue;
                if (config.Kind == LightKind.Point)
                {
                    var range = MathF.Max(config.Range, 0.01f);
                    if (distance > range) continue;
                    score = config.Intensity / (1f + distance * distance);
                }
                else
                {
                    if (distance > MathF.Max(config.Range, 0.01f)) continue;
                    var spotAxis = Vector3.Normalize(ToVector(config.Direction));
                    var cosAngle = Vector3.Dot(-dir / distance, spotAxis);
                    var outer = MathF.Cos(Math.Clamp(config.OuterAngle, 1f, 179f) * MathF.PI / 360f);
                    if (cosAngle < outer) continue;
                    score = config.Intensity / (1f + distance) * 1.5f;
                }
            }
            var length = dir.Length();
            if (length < 1e-5f) continue;
            dir /= length;
            if (dir.Y > -0.05f) continue;
            if (score <= bestScore) continue;
            bestScore = score;
            var projected = height / -dir.Y;
            var offsetVector = new Vector3(dir.X, 0f, dir.Z) * projected;
            if (offsetVector.Length() > 12f)
                offsetVector = Vector3.Normalize(offsetVector) * 12f;
            offset = offsetVector;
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
                localTint = AdjustShaderColor(shader, localTint);
                tr += localTint.R * w; tg += localTint.G * w; tb += localTint.B * w; ta += localTint.A * w;
                metallic += ((graph.Metallic ?? source.Metallic ?? shader.Metallic) * w);
                roughness += ((graph.Roughness ?? source.Roughness ?? shader.Roughness) * w);
                ambientScale += (((graph.Ambient ?? source.Ambient ?? shader.Ambient) / 0.35f) * w);
                opacity += ((graph.Opacity ?? source.Opacity ?? 1f) * w);
                var localEmissive = graph.Emissive ?? source.Emissive;
                if (localEmissive is { } gradedEmissive)
                    localEmissive = AdjustShaderColor(shader, gradedEmissive);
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
                    var brightness = float.IsFinite(model.BaseBrightness) ? Math.Clamp(model.BaseBrightness, -1f, 1f) : 0f;
                    if (MathF.Abs(brightness) > 0.0001f)
                    {
                        var ambient = materials.Ambient;
                        if (brightness < 0f)
                        {
                            var scale = 1f + brightness;
                            materials.Ambient = new Color4(ambient.Red * scale, ambient.Green * scale, ambient.Blue * scale, ambient.Alpha);
                        }
                        else
                        {
                            var lift = brightness * 0.35f;
                            materials.Ambient = new Color4(ambient.Red + lift, ambient.Green + lift, ambient.Blue + lift, ambient.Alpha);
                        }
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

    private static ColorValue AdjustShaderColor(ShaderConfig shader, ColorValue c)
    {
        var l = c.R * .2126f + c.G * .7152f + c.B * .0722f;
        var saturation = MathF.Max(0f, shader.Saturation);
        var r = l + (c.R - l) * saturation;
        var g = l + (c.G - l) * saturation;
        var b = l + (c.B - l) * saturation;
        var contrast = shader.Contrast;
        r = Math.Clamp((r - .5f) * contrast + .5f, 0f, 1f);
        g = Math.Clamp((g - .5f) * contrast + .5f, 0f, 1f);
        b = Math.Clamp((b - .5f) * contrast + .5f, 0f, 1f);
        r *= MathF.Max(0f, shader.Brightness * shader.Highlight);
        g *= MathF.Max(0f, shader.Brightness * shader.Highlight);
        b *= MathF.Max(0f, shader.Brightness * shader.Highlight);
        var hueAngle = shader.HueShift * MathF.PI / 180f;
        if (MathF.Abs(hueAngle) > 1e-5f)
        {
            var cos = MathF.Cos(hueAngle);
            var sin = MathF.Sin(hueAngle);
            var nr = (.213f + cos * .787f - sin * .213f) * r + (.715f - cos * .715f - sin * .715f) * g + (.072f - cos * .072f + sin * .928f) * b;
            var ng = (.213f - cos * .213f + sin * .143f) * r + (.715f + cos * .285f + sin * .140f) * g + (.072f - cos * .072f - sin * .283f) * b;
            var nb = (.213f - cos * .213f - sin * .787f) * r + (.715f - cos * .715f + sin * .715f) * g + (.072f + cos * .928f + sin * .072f) * b;
            r = nr; g = ng; b = nb;
        }
        var graded = shader.Curve.Apply(new(Math.Clamp(r, 0f, 1f), Math.Clamp(g, 0f, 1f), Math.Clamp(b, 0f, 1f), c.A));
        return graded;
    }

    /// <summary>Re-evaluates the active shader on all scene and runtime models without reimporting them.</summary>
    public void RefreshAppearance()
    {
        if (_scene is null || _world is null) return;
        foreach (var slot in _models.Values)
        {
            if (slot.Model.Visible) ApplyAppearance(slot.Model, _scene, slot.Import.RootNode);
        }
        PublishRendererShader(_scene);
    }

    /// <summary>Re-evaluates the active post-process renderer without reloading models.</summary>
    public void RefreshRendererEffect()
    {
        if (_scene is null) return;
        RendererChanged?.Invoke(EvaluateRenderer(_scene));
        PublishRendererShader(_scene);
    }

    private void ApplyRendererTone(RendererEffectParameters p)
    {
        if (_engine is null) return;
        try
        {
            _engine.GetRenderNode<ToneMappingNode>().Exposure = Math.Clamp(_baseExposure, 0.05f, 8f);
        }
        catch (Exception ex) { LogWarning("渲染色调更新失败", ex); }
    }

    private RendererEffectParameters EvaluateRenderer(SceneConfig scene)
    {
        var renderer = scene.Renderers.FirstOrDefault(r => r.Id == scene.ActiveRendererId) ?? scene.Renderers.FirstOrDefault();
        if (renderer is null) return RendererEffectParameters.Identity;
        var evaluation = ShaderGraphRuntime.Evaluate(renderer, isRenderer: true);
        if (!evaluation.HasOutput) return RendererEffectParameters.Identity;
        float P(string id, float fallback) => evaluation.TryGet(id, out var value) ? value.AsScalar() : fallback;
        var colorFilter = evaluation.TryGet("ColorFilter", out var filterValue) ? filterValue.AsColor() : ColorValue.White;
        var baseParams = new RendererEffectParameters(P("Exposure", 0), P("Contrast", 1), P("Saturation", 1),
            P("Temperature", 0), P("Tint", 0), P("Vignette", 0), P("Grain", 0), P("Pixelate", 0),
            P("Invert", 0), P("Sepia", 0), P("Scanline", 0), P("Gamma", 1));
        var shot = _shot;
        var whiteBalance = shot?.WhiteBalance ?? 6500f;
        return baseParams with
        {
            Exposure = baseParams.Exposure + MathF.Log2(MathF.Max(0.01f, renderer.Brightness)) +
                       (shot?.Exposure ?? 0f) + _cameraExposureAdd,
            Contrast = baseParams.Contrast * renderer.Contrast,
            Saturation = baseParams.Saturation * renderer.Saturation,
            Hue = baseParams.Hue + renderer.HueShift,
            Highlight = baseParams.Highlight * renderer.Highlight,
            Temperature = baseParams.Temperature + (6500f - whiteBalance) / 6500f * 2f + _cameraTemperatureAdd,
            Curve = renderer.Curve,
            ColorFilter = colorFilter
        };
    }

    private void SyncRendererShaderFromScene()
    {
        if (_disposed || _shaderGraphPass is null || _scene is null) return;
        ShaderConfig? renderer;
        try
        {
            renderer = _scene.Renderers.FirstOrDefault(r => r.Id == _scene.ActiveRendererId) ?? _scene.Renderers.FirstOrDefault();
        }
        catch { return; }
        bool imageMode;
        try { imageMode = renderer is not null && ShaderGraphRuntime.IsImageMode(renderer); }
        catch { imageMode = false; }
        var id = renderer?.Id ?? "";
        bool changed;
        lock (_shaderSync)
        {
            changed = _publishedIsImage != imageMode || !string.Equals(_publishedRendererId, id, StringComparison.Ordinal);
        }
        if (changed) PublishRendererShader(_scene);
    }

    /// <summary>
    /// 统一发布当前活动画面渲染器的着色器状态：保留 <see cref="RendererChanged"/> 与旧 WPF 效果参数，
    /// 同时判定节点图 Image 模式。Image 模式在约 120ms 去抖后编译节点图并提交给 Nex 末端通道；
    /// 非 Image 模式立即清除通道并恢复旧效果。相同图快照/缓存键不会重复编译或重复创建管线。
    /// </summary>
    /// <param name="scene">要发布的场景；为 null 时使用当前场景。</param>
    public void PublishRendererShader(SceneConfig? scene = null)
    {
        if (_disposed) return;
        scene ??= _scene;
        ShaderConfig? renderer = null;
        if (scene is not null)
        {
            try { renderer = scene.Renderers.FirstOrDefault(r => r.Id == scene.ActiveRendererId) ?? scene.Renderers.FirstOrDefault(); }
            catch (Exception ex) { LogWarning("读取活动渲染器失败", ex); }
        }
        var rendererId = renderer?.Id ?? "";
        bool imageMode = false;
        var signature = "";
        if (renderer is not null)
        {
            try { imageMode = ShaderGraphRuntime.IsImageMode(renderer); }
            catch (Exception ex) { LogWarning("节点图 Image 模式判定失败", ex); }
            if (imageMode)
            {
                try
                {
                    signature = JsonSerializer.Serialize(renderer);
                }
                catch (Exception ex)
                {
                    LogWarning("节点图快照序列化失败", ex);
                    imageMode = false;
                }
            }
        }
        bool changed = false;
        lock (_shaderSync)
        {
            if (_disposed) return;
            if (imageMode && _shaderGraphPass is null)
            {
                // 末端通道未安装（InstallShaderGraphPass 失败）：不进入 Image 模式，
                // 保持旧 WPF 效果并暴露失败状态，而不是按 Image 模式去抖编译一个无法生效的图。
                _shaderVersion++;
                _publishedRendererId = rendererId;
                _publishedIsImage = false;
                _publishedSignature = "";
                _lastCompiledSignature = "";
                _submittedKey = "";
                _desiredKey = "";
                _shaderDebounce?.Change(Timeout.Infinite, Timeout.Infinite);
                var next = new RendererShaderStatus(
                    rendererId, false, false, false, true, ShaderPassUnavailableSummary, Array.Empty<ShaderCompileDiagnostic>());
                if (next != _shaderStatus)
                {
                    _shaderStatus = next;
                    changed = true;
                }
            }
            else if (!imageMode)
            {
                _shaderVersion++;
                _publishedRendererId = rendererId;
                _publishedIsImage = false;
                _publishedSignature = "";
                _lastCompiledSignature = "";
                _submittedKey = "";
                _desiredKey = "";
                _shaderDebounce?.Change(Timeout.Infinite, Timeout.Infinite);
                _shaderGraphPass?.Clear();
                var next = new RendererShaderStatus(rendererId, false, false, false, false, null, Array.Empty<ShaderCompileDiagnostic>());
                if (next != _shaderStatus)
                {
                    _shaderStatus = next;
                    changed = true;
                }
            }
            else if (!string.IsNullOrEmpty(signature) &&
                     string.Equals(signature, _lastCompiledSignature, StringComparison.Ordinal) &&
                     string.Equals(rendererId, _publishedRendererId, StringComparison.Ordinal))
            {
                // 图内容与上次编译相同：不重复编译、不重复提交管线。
                _publishedIsImage = true;
                _publishedSignature = signature;
            }
            else
            {
                _shaderVersion++;
                _publishedRendererId = rendererId;
                _publishedIsImage = true;
                _publishedSignature = signature;
                var active = _shaderGraphPass?.HasActivePipeline == true;
                _shaderStatus = new RendererShaderStatus(rendererId, true, active, true, false, null, Array.Empty<ShaderCompileDiagnostic>());
                changed = true;
                if (_shaderDebounce is null)
                {
                    _shaderDebounce = new System.Threading.Timer(OnShaderCompileDebounce, null, Timeout.Infinite, Timeout.Infinite);
                }
                _shaderDebounce.Change(ShaderCompileDebounceMs, Timeout.Infinite);
            }
        }
        if (changed) RaiseShaderStatusChanged();
    }

    private void OnShaderCompileDebounce(object? state)
    {
        long version = 0;
        string? snapshot = null;
        string rendererId = "";
        lock (_shaderSync)
        {
            if (_disposed || !_publishedIsImage) return;
            if (_shaderGraphPass is null)
            {
                // 去抖期间通道变为不可用（如已回退 / 被释放）：放弃编译，发布失败状态并保持旧效果。
                _publishedIsImage = false;
                _publishedSignature = "";
                _lastCompiledSignature = "";
                _submittedKey = "";
                _desiredKey = "";
                _shaderStatus = new RendererShaderStatus(
                    _publishedRendererId, false, false, false, true, ShaderPassUnavailableSummary, Array.Empty<ShaderCompileDiagnostic>());
            }
            else
            {
                version = _shaderVersion;
                snapshot = _publishedSignature;
                rendererId = _publishedRendererId;
            }
        }
        if (snapshot is null)
        {
            RaiseShaderStatusChanged();
            return;
        }
        if (string.IsNullOrEmpty(snapshot)) return;
        ShaderCompileResult result;
        try
        {
            var shader = JsonSerializer.Deserialize<ShaderConfig>(snapshot);
            if (shader is null) throw new InvalidOperationException("节点图快照为空。");
            result = ShaderGraphCompiler.CompileRenderer(shader, NexShaderGraphPass.CreatePrelude());
        }
        catch (Exception ex)
        {
            lock (_shaderSync)
            {
                if (_disposed || version != _shaderVersion || !_publishedIsImage) return;
                _lastCompiledSignature = _publishedSignature;
                _submittedKey = "";
                _shaderGraphPass?.RejectPending();
                ApplyCompileFailureLocked("着色器编译异常：" + ex.Message, Array.Empty<ShaderCompileDiagnostic>());
            }
            RaiseShaderStatusChanged();
            return;
        }
        bool changed = false;
        lock (_shaderSync)
        {
            if (_disposed || version != _shaderVersion || !_publishedIsImage) return;
            _lastCompiledSignature = _publishedSignature;
            if (result.Success)
            {
                var active = _shaderGraphPass?.HasActivePipeline == true;
                // 只有实际生效管线的 key 才能跳过提交；_submittedKey 仅用于匹配待处理的 Activate/Failed 事件。
                bool sameActiveKey = active && string.Equals(result.CacheKey, _shaderGraphPass?.ActiveKey, StringComparison.Ordinal);
                _desiredKey = result.CacheKey;
                if (sameActiveKey)
                {
                    // 缓存键与当前已生效管线相同：不重建管线，但必须作废可能仍在渲染线程编译中的旧请求
                    // （例如慢编译的图 B 期间切回原图 A），否则 B 完成后会把旧画面替换掉。
                    _submittedKey = "";
                    _shaderGraphPass?.RejectPending();
                    _shaderStatus = _shaderStatus with
                    {
                        RendererId = rendererId,
                        IsImageMode = true,
                        IsCompiled = true,
                        IsPending = false,
                        IsFailed = false,
                        FailureSummary = null,
                        Diagnostics = Array.Empty<ShaderCompileDiagnostic>()
                    };
                }
                else
                {
                    _submittedKey = result.CacheKey;
                    _shaderStatus = new RendererShaderStatus(rendererId, true, active, true, false, null, Array.Empty<ShaderCompileDiagnostic>());
                    _shaderGraphPass?.SetCompiled(result);
                }
                changed = true;
            }
            else
            {
                _submittedKey = "";
                _shaderGraphPass?.RejectPending();
                ApplyCompileFailureLocked("着色器编译失败", result.Diagnostics);
                changed = true;
            }
        }
        if (changed) RaiseShaderStatusChanged();
    }

    private void ApplyCompileFailureLocked(string summary, IReadOnlyList<ShaderCompileDiagnostic> diagnostics)
    {
        var active = _shaderGraphPass?.HasActivePipeline == true;
        _shaderStatus = new RendererShaderStatus(
            _publishedRendererId,
            true,
            active,
            false,
            true,
            summary,
            diagnostics ?? Array.Empty<ShaderCompileDiagnostic>());
    }

    private void OnShaderPipelineActivated(string key)
    {
        bool changed = false;
        lock (_shaderSync)
        {
            if (_disposed) return;
            if (!string.Equals(key, _desiredKey, StringComparison.Ordinal))
            {
                changed = HandleStalePipelineEventLocked();
            }
            else
            {
                _submittedKey = "";
                _shaderStatus = _shaderStatus with
                {
                    RendererId = _publishedRendererId,
                    IsImageMode = true,
                    IsCompiled = true,
                    IsPending = false,
                    IsFailed = false,
                    FailureSummary = null,
                    Diagnostics = Array.Empty<ShaderCompileDiagnostic>()
                };
                changed = true;
            }
        }
        if (changed) RaiseShaderStatusChanged();
    }

    private void OnShaderPipelineFailed(string key, string error)
    {
        bool changed = false;
        lock (_shaderSync)
        {
            if (_disposed) return;
            if (!string.Equals(key, _desiredKey, StringComparison.Ordinal))
            {
                changed = HandleStalePipelineEventLocked();
            }
            else
            {
                _submittedKey = "";
                var active = _shaderGraphPass?.HasActivePipeline == true;
                _shaderStatus = new RendererShaderStatus(
                    _publishedRendererId,
                    true,
                    active,
                    false,
                    true,
                    "管线创建失败：" + error,
                    Array.Empty<ShaderCompileDiagnostic>());
                changed = true;
            }
        }
        if (changed) RaiseShaderStatusChanged();
    }

    /// <summary>
    /// 管线事件携带的缓存键与当前期望键不一致（过期/被取代的编译结果）：忽略该事件，不作废当前期望图，
    /// 清空 <c>_lastCompiledSignature</c> 让当前期望图重新走编译提交，并把状态回到待生效（保留旧管线）。
    /// 调用方必须持有 <c>_shaderSync</c>。
    /// </summary>
    private bool HandleStalePipelineEventLocked()
    {
        _submittedKey = "";
        _lastCompiledSignature = "";
        if (!_publishedIsImage || _shaderGraphPass is null || string.IsNullOrEmpty(_publishedSignature))
            return false;
        _shaderVersion++;
        _shaderStatus = new RendererShaderStatus(
            _publishedRendererId,
            true,
            _shaderGraphPass.HasActivePipeline,
            true,
            false,
            null,
            Array.Empty<ShaderCompileDiagnostic>());
        if (_shaderDebounce is null)
            _shaderDebounce = new System.Threading.Timer(OnShaderCompileDebounce, null, Timeout.Infinite, Timeout.Infinite);
        // 立即重新编译并提交当前期望图（尽快覆盖掉通道里可能已被过期事件替换的管线）。
        _shaderDebounce.Change(0, Timeout.Infinite);
        return true;
    }

    private const string ShaderPassUnavailableSummary = "节点图末端通道不可用，已回退到旧版末端输出。";

    private void RaiseShaderStatusChanged()
    {
        var handler = ShaderStatusChanged;
        if (handler is null) return;
        var dispatcher = _uiDispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            handler(this, EventArgs.Empty);
            return;
        }
        try
        {
            dispatcher.BeginInvoke(new Action(() =>
            {
                if (!_disposed) ShaderStatusChanged?.Invoke(this, EventArgs.Empty);
            }));
        }
        catch (Exception ex) { DbgWarning("派发节点图状态事件失败", ex); }
    }

    private static ShaderOverrides EvaluateGraph(ShaderConfig shader)
    {
        var result = new ShaderOverrides();
        var evaluation = ShaderGraphRuntime.Evaluate(shader, isRenderer: false);
        if (!evaluation.HasOutput) return result;
        var output = ShaderGraphRuntime.FindOutput(shader);
        if (output is null) return result;
        var nodeIds = shader.Nodes.Where(n => n is not null).Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
        bool Connected(string port) => shader.Links.Any(l => l.ToNode == output.Id && l.FromNode != output.Id &&
            string.Equals(l.ToPort, port, StringComparison.OrdinalIgnoreCase) && nodeIds.Contains(l.FromNode));
        bool HasDefault(string port) => output.InputValues.Keys.Any(k => string.Equals(k, port, StringComparison.OrdinalIgnoreCase)) ||
                                        output.InputColors.Keys.Any(k => string.Equals(k, port, StringComparison.OrdinalIgnoreCase));
        ColorValue AsColor(string port, ColorValue fallback) => evaluation.TryGet(port, out var value) ? value.AsColor() : fallback;
        float AsScalar(string port, float fallback) => evaluation.TryGet(port, out var value) ? value.AsScalar() : fallback;
        if (Connected("BaseColor") || HasDefault("BaseColor")) result.Tint = AsColor("BaseColor", ColorValue.White);
        if (Connected("Metallic") || HasDefault("Metallic")) result.Metallic = AsScalar("Metallic", 0.05f);
        if (Connected("Roughness") || HasDefault("Roughness")) result.Roughness = AsScalar("Roughness", 0.55f);
        if (Connected("Ambient") || HasDefault("Ambient")) result.Ambient = AsScalar("Ambient", 0.35f);
        if (Connected("Opacity") || HasDefault("Opacity")) result.Opacity = AsScalar("Opacity", 1f);
        if (Connected("Emissive") || HasDefault("Emissive")) result.Emissive = AsColor("Emissive", new(0, 0, 0, 1));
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
    /// <param name="baseBrightness">Optional base brightness offset (-1–1, default 0); when omitted the value for <paramref name="key"/> is used.</param>
    /// <returns><see langword="true"/> when the model was attached.</returns>
    public async Task<bool> SetRuntimeCharacterAsync(string key, string assetId, TransformValue transform, bool isCharacter = true, float? baseBrightness = null)
    {
        if (!IsReady || _disposed) return false;
        var requestVersion = NextCharacterRequestVersion(key);
        await _loadGate.WaitAsync();
        try
        {
            if (!IsReady || !IsCurrentCharacterRequest(key, requestVersion)) return false;
            var path = ResolveModel(assetId, _assetsForRuntime ?? throw new InvalidOperationException("场景尚未加载"));
            var mix = _scene?.CharacterShaderMixes is { } mixes && mixes.TryGetValue(CharacterMixKey(key), out var configured)
                ? configured.Where(b => b.Weight > 0).Select(b => new ShaderBinding { ShaderId = b.ShaderId, Weight = b.Weight }).ToList()
                : [];
            var model = new ModelInstance
            {
                Id = key, Name = "BP " + key, AssetId = assetId, Transform = CloneTransform(transform), IsCharacter = isCharacter,
                ShaderMix = mix,
                BaseBrightness = baseBrightness is { } requested
                    ? (float.IsFinite(requested) ? Math.Clamp(requested, -1f, 1f) : 0f)
                    : _scene?.CharacterBaseBrightness is { } brightnessMap && brightnessMap.TryGetValue(key, out var mappedBrightness)
                        ? (float.IsFinite(mappedBrightness) ? Math.Clamp(mappedBrightness, -1f, 1f) : 0f)
                        : 0f,
                Tags = isCharacter
                    ? new List<string> { "Character", key.Contains("hunter", StringComparison.OrdinalIgnoreCase) ? "Hunter" : "Survivor" }
                    : []
            };
            // The editor commits every edit by re-applying its preview characters. If the
            // character, transform and shader mix are already up to date, touching it again
            // would walk every mesh material and rebuild the shadow layers for no reason.
            if (_models.TryGetValue(key, out var unchanged)
                && unchanged.Model.AssetId == assetId
                && unchanged.Model.IsCharacter == isCharacter
                && TransformEquals(unchanged.Model.Transform, transform)
                && MathF.Abs(unchanged.Model.BaseBrightness - model.BaseBrightness) <= 0.0001f
                && MixEquals(unchanged.Model.ShaderMix, mix))
                return true;
            if (_models.TryGetValue(key, out var old) && old.Model.AssetId == assetId && !old.Model.IsCharacter == !isCharacter)
            {
                old.Model = model;
                old.BasePosition = ToVector(transform.Position);
                old.Wrapper.Enabled = model.Visible;
                ApplyAppearance(model, _scene, old.Import.RootNode);
                ApplyTransform(old.Wrapper, old.Model.Transform);
                _worldTransformsDirty = true;
                EnsureWorldTransforms();
                UpdateShadowLayers();
                return true;
            }
            RemoveModelSlot(key);
            if (path is null || !File.Exists(path)) return false;
            ImportResult? result = null;
            try
            {
                var preparedPath = await Task.Run(() => ModelFilePreprocessor.Prepare(path));
                if (!IsCurrentCharacterRequest(key, requestVersion)) return false;
                result = await ImportPreparedAsync(preparedPath);
                if (!IsCurrentCharacterRequest(key, requestVersion)) { RetireImport(result); return false; }
                if (!result.Success || result.RootNode is null) { RetireImport(result); return false; }
                await result.WhenTexturesReadyAsync().WaitAsync(TextureUploadTimeout);
                if (_disposed || _world is null || _root is null || !IsCurrentCharacterRequest(key, requestVersion))
                {
                    RetireImport(result);
                    return false;
                }
                Dbg($"textures ready for {assetId}, diagnostics={result.Diagnostics?.Count ?? 0}");
                var wrapper = CreateModelSlot(key, model, result, preparedPath);
                result = null;
                Dbg($"runtime character {key} asset={assetId} attached models={_models.Count} configuredX={model.Transform.Position.X:0.###} wrapper={wrapper.Transform.Translation}");
                return true;
            }
            catch (Exception ex)
            {
                RetireImport(result);
                LogWarning($"运行时角色导入失败：{key}", ex);
                return false;
            }
        }
        finally { _loadGate.Release(); }
    }

    private int NextCharacterRequestVersion(string key)
    {
        lock (_characterRequestSync)
        {
            var version = ++_characterRequestVersion;
            _characterRequestVersions[key] = version;
            return version;
        }
    }

    private bool IsCurrentCharacterRequest(string key, int version)
    {
        lock (_characterRequestSync)
        {
            return !_disposed
                && _characterRequestVersions.TryGetValue(key, out var current)
                && current == version;
        }
    }

    private void InvalidateCharacterRequest(string key)
    {
        lock (_characterRequestSync)
        {
            _characterRequestVersions[key] = ++_characterRequestVersion;
        }
    }

    private static bool TransformEquals(TransformValue a, TransformValue b)
    {
        const float epsilon = 1e-5f;
        static bool Near(Vec3Value x, Vec3Value y) =>
            MathF.Abs(x.X - y.X) <= epsilon && MathF.Abs(x.Y - y.Y) <= epsilon && MathF.Abs(x.Z - y.Z) <= epsilon;
        return Near(a.Position, b.Position) && Near(a.Rotation, b.Rotation) && Near(a.Scale, b.Scale);
    }

    private static bool MixEquals(List<ShaderBinding>? a, List<ShaderBinding>? b)
    {
        if (ReferenceEquals(a, b)) return true;
        var left = a ?? [];
        var right = b ?? [];
        if (left.Count != right.Count) return false;
        for (var i = 0; i < left.Count; i++)
        {
            if (!string.Equals(left[i].ShaderId, right[i].ShaderId, StringComparison.Ordinal) ||
                MathF.Abs(left[i].Weight - right[i].Weight) > 1e-5f) return false;
        }
        return true;
    }

    private static string CharacterMixKey(string key)
    {
        if (key.EndsWith("hunter", StringComparison.OrdinalIgnoreCase)) return "hunter";
        var marker = key.LastIndexOf("sur:", StringComparison.OrdinalIgnoreCase);
        return marker >= 0 ? "survivor:" + key[(marker + 4)..] : key;
    }

    /// <summary>
    /// Computes a mesh's world bounds. For skinned meshes the bind pose is evaluated from the
    /// skeleton (inverse bind matrices × joint transforms) because the glTF mesh-node transform
    /// is ignored for skinning and must not be used to measure the model.
    /// </summary>
    private static bool TryGetMeshWorldBounds(MeshNode mesh, out Vector3 min, out Vector3 max)
    {
        min = new Vector3(float.PositiveInfinity);
        max = new Vector3(float.NegativeInfinity);
        var box = mesh.Geometry.BoundingBoxLocal;
        if (!mesh.IsMeshValid || box.IsEmpty) return false;
        if (mesh.Skinning is { } skinning && skinning.Joints.Count > 0)
        {
            var inverseBinds = skinning.Skeleton.InverseBindMatrices;
            var jointCount = Math.Min(skinning.Joints.Count, inverseBinds.Count);
            var accumulated = false;
            for (var j = 0; j < jointCount; j++)
            {
                var jointNode = Node.FindNode(skinning.Joints[j]);
                if (jointNode is null) continue;
                var palette = inverseBinds[j] * jointNode.WorldTransform.Value;
                AccumulateBox(box.Minimum, box.Maximum, palette, ref min, ref max);
                accumulated = true;
            }
            if (accumulated) return min.X <= max.X;
        }
        AccumulateBox(box.Minimum, box.Maximum, mesh.WorldTransform.Value, ref min, ref max);
        return min.X <= max.X;
    }

    private static void AccumulateBox(Vector3 boxMin, Vector3 boxMax, in Matrix4x4 transform, ref Vector3 min, ref Vector3 max)
    {
        for (var i = 0; i < 8; i++)
        {
            var corner = new Vector3((i & 1) == 0 ? boxMin.X : boxMax.X,
                (i & 2) == 0 ? boxMin.Y : boxMax.Y,
                (i & 4) == 0 ? boxMin.Z : boxMax.Z);
            var world = Vector3.Transform(corner, transform);
            min = Vector3.Min(min, world);
            max = Vector3.Max(max, world);
        }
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
            if (node is MeshNode mesh && TryGetMeshWorldBounds(mesh, out var meshMin, out var meshMax))
            {
                min = Vector3.Min(min, meshMin);
                max = Vector3.Max(max, meshMax);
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
        // Cancel any character import still waiting for the load gate for this slot so a
        // removed model cannot reappear when that import completes.
        InvalidateCharacterRequest(key);
        RemoveModelSlot(key);
    }

    private void RemoveModelSlot(string key)
    {
        if (!_models.Remove(key, out var slot)) return;
        slot.Wrapper.Enabled = false;
        try { _root?.RemoveChild(slot.Wrapper); } catch { }
        var retiredLayers = new List<Node>(slot.ShadowLayers);
        foreach (var layer in slot.ShadowLayers)
        {
            layer.Enabled = false;
            try { _root?.RemoveChild(layer); } catch { }
        }
        slot.ShadowLayers.Clear();
        ForgetMaterialDefaults(slot.Import.RootNode);
        _imports.Remove(slot.Import);
        // Destroying GPU buffers (especially skinned/animated meshes) in the same frame that the
        // old nodes were detached can race command buffers still in flight and hang some Vulkan
        // drivers. Keep them alive for a few submitted frames and wait for the GPU before freeing.
        _retiredImports.Add((slot.Import, retiredLayers, 3));
    }

    private void RetireImport(ImportResult? result, int frames = 3)
    {
        if (result is null) return;
        if (_imports.Contains(result)) return;
        if (_retiredImports.Any(entry => ReferenceEquals(entry.Import, result))) return;
        if (_disposed)
        {
            try { result.Dispose(); } catch { }
            return;
        }
        _retiredImports.Add((result, [], frames));
    }

    private void RetireNode(Node node, int frames = 3)
    {
        if (_disposed)
        {
            DisposeModelNode(node);
            return;
        }
        _retiredNodes.Add((node, frames));
    }

    private static void DisposeModelNode(Node node)
    {
        // A shadow layer owns its own geometry and PBR material; Node.Dispose only removes the
        // entity, so release both GPU resource owners explicitly after the node is detached.
        Geometry? geometry = null;
        PBRMaterialProperties? material = null;
        if (node is MeshNode mesh)
        {
            geometry = mesh.Geometry;
            material = mesh.MaterialProperties;
        }
        try { node.Dispose(); } catch { }
        if (geometry is not null) { try { geometry.Dispose(); } catch { } }
        if (material is not null) { try { material.Dispose(); } catch { } }
    }

    private void ProcessRetiredImports()
    {
        if (_retiredImports.Count == 0 && _retiredNodes.Count == 0) return;
        var gpuIdle = false;
        var disposedAny = false;
        void WaitGpuIdle()
        {
            if (gpuIdle) return;
            gpuIdle = true;
            try { _engine?.WaitForIdle(); } catch { }
        }
        for (var i = _retiredImports.Count - 1; i >= 0; i--)
        {
            var entry = _retiredImports[i];
            if (entry.Frames > 1)
            {
                _retiredImports[i] = (entry.Import, entry.Layers, entry.Frames - 1);
                continue;
            }
            _retiredImports.RemoveAt(i);
            WaitGpuIdle();
            foreach (var layer in entry.Layers)
            {
                DisposeModelNode(layer);
            }
            try { entry.Import.Dispose(); } catch { }
            disposedAny = true;
        }
        for (var i = _retiredNodes.Count - 1; i >= 0; i--)
        {
            var entry = _retiredNodes[i];
            if (entry.Frames > 1)
            {
                _retiredNodes[i] = (entry.Node, entry.Frames - 1);
                continue;
            }
            _retiredNodes.RemoveAt(i);
            WaitGpuIdle();
            DisposeModelNode(entry.Node);
            disposedAny = true;
        }
        if (disposedAny)
        {
            // Disposed static geometries leave the shared index pool. Ask every MeshDrawStream
            // to rebuild once the deferred removals are applied on the next frame.
            RequestMeshDrawStreamRebuild("retired GPU resources disposed");
        }
    }

    /// <summary>
    /// Nex 1.4.0 keeps FirstIndex (Geometry.IndexOffset) cached in every MeshDraw and does
    /// not rebuild already-built MeshDrawStream streams when StaticMeshIndexData repacks
    /// the shared static index buffer for geometry adds/removals. The only public trigger
    /// that marks every MeshDrawStream for rebuild is a PBR material TypeChange, so toggle
    /// the anchor slot to Unlit and back to PBR; the anchor's final state is unchanged.
    /// </summary>
    private void RequestMeshDrawStreamRebuild(string reason)
    {
        var anchor = _pbrEventAnchor;
        if (anchor is null) return;
        try
        {
            anchor.MaterialTypeName = nameof(PBRShadingMode.Unlit);
            anchor.MaterialTypeName = nameof(PBRShadingMode.PBR);
            Dbg($"mesh draw stream rebuild requested ({reason})");
        }
        catch (Exception ex)
        {
            LogWarning("无法请求重建网格绘制命令", ex);
        }
    }

    private static TransformValue CloneTransform(TransformValue value) => new()
    {
        Position = value.Position, Rotation = value.Rotation, Scale = value.Scale
    };

    private AssetLibraryService? _assetsForRuntime;

    /// <summary>
    /// Imports a prepared glTF using Nex's two-phase pipeline: the expensive parse, mesh
    /// conversion and texture preparation run on the thread pool, while only the final
    /// scene-graph flush runs on the render/UI thread. This keeps multi-core CPU work off
    /// the UI and render threads without touching the ECS world concurrently.
    /// </summary>
    private async Task<ImportResult> ImportPreparedAsync(string preparedPath, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var world = _world ?? throw new InvalidOperationException("渲染器尚未初始化。");
        var importer = new Importer();
        PreparedImport? prepared = null;
        try
        {
            prepared = await Task.Run(
                () => importer.PrepareImportAsync(preparedPath, world, ImporterConfig.Default, ct),
                ct).ConfigureAwait(true);
            ct.ThrowIfCancellationRequested();
            if (_disposed)
                throw new OperationCanceledException("渲染器已释放。");
            // Complete only records already prepared data into the world; the owning
            // (UI/render) thread constraint is satisfied because ConfigureAwait(true)
            // resumes on the dispatcher that called this method.
            var result = prepared.Complete(world);
            prepared = null;
            if (_disposed)
            {
                try { result.Dispose(); } catch { }
                throw new OperationCanceledException("渲染器已释放。");
            }
            return result;
        }
        finally
        {
            prepared?.Dispose();
        }
    }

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
        ApplyShotOptics(shot);
    }

    private void ApplyShotOptics(CameraShotConfig shot)
    {
        if (_camera is null) return;
        var fov = shot.Fov;
        if (shot.FocalLength > 0f)
            fov = 2f * MathF.Atan(36f / (2f * shot.FocalLength)) * 180f / MathF.PI;
        fov = Math.Clamp(fov, 1f, 170f) / Math.Clamp(shot.Magnification, 0.05f, 50f);
        _camera.Fov = Math.Clamp(fov, 0.5f, 170f) * MathF.PI / 180f;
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

    /// <summary>Returns the current inspection camera position.</summary>
    public Vector3 GetCameraPosition() => _camera?.Position ?? Vector3.Zero;

    /// <summary>Gets the current inspection camera's orthonormal screen basis.</summary>
    public (Vector3 Right, Vector3 Up, Vector3 Forward) GetCameraBasis()
    {
        if (_camera is null) return (Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ);
        var forward = Vector3.Normalize(_camera.Target - _camera.Position);
        var right = Vector3.Cross(forward, Vector3.UnitY);
        right = right.LengthSquared() < 1e-6f ? Vector3.UnitX : Vector3.Normalize(right);
        var up = Vector3.Normalize(Vector3.Cross(right, forward));
        return (right, up, forward);
    }

    /// <summary>Snaps the inspection camera to the closest signed world-axis view.</summary>
    public void SnapToNearestAxisView()
    {
        if (_camera is null) return;
        var d = _camera.Position - _camera.Target;
        var a = MathF.Abs(d.X); var b = MathF.Abs(d.Y); var c = MathF.Abs(d.Z);
        Vector3 v = a >= b && a >= c ? new(MathF.Sign(d.X) is < 0 ? -1 : 1, 0, 0)
            : b >= c ? new(0, MathF.Sign(d.Y) is < 0 ? -1 : 1, 0.0001f)
            : new(0, 0, MathF.Sign(d.Z) is < 0 ? -1 : 1);
        SetEditorViewDirection(v);
    }

    /// <summary>Returns the current camera pose in degrees for keyframe authoring.</summary>
    public (Vec3Value Position, Vec3Value Target, float Fov) GetCameraPose()
    {
        if (_camera is null) return (new Vec3Value(0, 1.2f, -4.2f), new Vec3Value(0, 1.05f, 0), 38f);
        var p = _camera.Position;
        var t = _camera.Target;
        return (new Vec3Value(p.X, p.Y, p.Z), new Vec3Value(t.X, t.Y, t.Z), _camera.Fov * 180f / MathF.PI);
    }

    /// <summary>Rotates the inspection camera to look along the negative of a world-space direction, keeping its position.</summary>
    public void SetEditorViewDirection(Vector3 direction)
    {
        if (_camera is null || direction.LengthSquared() < 1e-8f) return;
        var distance = Vector3.Distance(_camera.Position, _camera.Target);
        if (distance < 0.01f) distance = 4.2f;
        _shot = null;
        _camera.Target = _camera.Position - Vector3.Normalize(direction) * distance;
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

    /// <summary>Moves the inspection camera back so the authored cameras, their targets and their paths are all visible.</summary>
    public void FrameCameras()
    {
        if (_camera is null || _scene is null) return;
        var shots = _scene.CameraShots.Where(c => c.Enabled).ToList();
        if (shots.Count == 0) return;
        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        void Include(Vec3Value value)
        {
            var p = ToVector(value);
            min = Vector3.Min(min, p);
            max = Vector3.Max(max, p);
        }
        foreach (var shot in shots)
        {
            Include(shot.Position);
            Include(shot.Target);
        }
        var center = (min + max) * 0.5f;
        var radius = MathF.Max(1f, (max - min).Length() * 0.5f);
        var direction = Vector3.Normalize(new Vector3(0.85f, 0.55f, -1.1f));
        _shot = null;
        _shotFocusX = null;
        _camera.Target = center;
        _camera.Position = center + direction * MathF.Max(3.5f, radius * 2.2f + 1.2f);
        _camera.Fov = 36f * MathF.PI / 180f;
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

    /// <summary>Returns the closest editable node of a model near a viewport point, if any.</summary>
    public (string ModelId, string NodeName)? PickNodeAt(string modelId, Vector2 point, float width, float height, float radiusPixels = 18f)
    {
        if (_camera is null || _world is null || width <= 0f || height <= 0f) return null;
        if (!_models.TryGetValue(modelId, out var slot) || !slot.Wrapper.Enabled) return null;
        EnsureWorldTransforms();
        var bestDistance = MathF.Max(4f, radiusPixels);
        string? bestName = null;
        foreach (var (name, state) in slot.Nodes)
        {
            var anchor = state.Node.WorldTransform.Value.Translation;
            if (ProjectToScreen(anchor, width, height) is not Vector2 screen) continue;
            var distance = Vector2.Distance(point, screen);
            if (distance > bestDistance) continue;
            bestDistance = distance;
            bestName = name;
        }
        return bestName is null ? null : (modelId, bestName);
    }

    /// <summary>Returns the enabled light whose position marker was clicked, or null.</summary>
    public LightConfig? PickLightAt(Vector2 point, float width, float height)
    {
        if (_camera is null || _scene is null || width <= 0f || height <= 0f) return null;
        LightConfig? best = null;
        var bestDistance = 26f;
        foreach (var light in _scene.Lights)
        {
            if (!light.Enabled) continue;
            var projected = ProjectToScreen(ToVector(light.Position), width, height);
            if (projected is null) continue;
            var dx = projected.Value.X - point.X;
            var dy = projected.Value.Y - point.Y;
            var distance = MathF.Sqrt(dx * dx + dy * dy);
            if (distance >= bestDistance) continue;
            bestDistance = distance;
            best = light;
        }
        return best;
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
        if (modelId.StartsWith("light:", StringComparison.Ordinal) && _scene is not null)
        {
            var id = modelId["light:".Length..];
            var light = _scene.Lights.FirstOrDefault(l => l.Id == id && l.Enabled);
            if (light is not null) return ToVector(light.Position);
            return null;
        }
        if (modelId.StartsWith("camera:", StringComparison.Ordinal) && _scene is not null)
        {
            var id = modelId["camera:".Length..];
            var shot = _scene.CameraShots.FirstOrDefault(c => c.Id == id && c.Enabled);
            if (shot is not null) return ToVector(shot.Position);
            return null;
        }
        if (!_models.TryGetValue(modelId, out var slot)) return null;
        _worldTransformsDirty = true;
        EnsureWorldTransforms();
        if (!string.IsNullOrWhiteSpace(nodeName) && slot.Nodes.TryGetValue(nodeName, out var node))
            return node.Node.WorldTransform.Value.Translation;
        return slot.Wrapper.WorldTransform.Value.Translation + Vector3.UnitY * 1.15f * Math.Max(0.2f, slot.Model.Transform.Scale.Y);
    }

    /// <summary>Re-applies one edited light configuration to its rendered light node.</summary>
    public void RefreshLight(string lightId)
    {
        foreach (var (config, node) in _lights)
        {
            if (config.Id != lightId) continue;
            var color = ToColor(config.Color);
            if (node is DirectionalLightNode directional)
            {
                directional.Color = color;
                directional.Intensity = config.Intensity;
                directional.Direction = ToVector(config.Direction);
            }
            else if (node is PointLightNode point)
            {
                point.Color = color;
                point.Intensity = config.Intensity;
                point.Range = config.Range;
                point.Position = ToVector(config.Position);
            }
            else if (node is SpotLightNode spot)
            {
                spot.Color = color;
                spot.Intensity = config.Intensity;
                spot.Range = config.Range;
                spot.Position = ToVector(config.Position);
                spot.Direction = ToVector(config.Direction);
                spot.SpotAngles = new Vector2(
                    MathF.Cos(config.InnerAngle * MathF.PI / 360f),
                    MathF.Cos(config.OuterAngle * MathF.PI / 360f));
            }
            return;
        }
    }

    /// <summary>Projects a convex outline of the model's visible meshes for selection highlighting.</summary>
    public IReadOnlyList<Vector2> GetModelOutlinePoints(string modelId, float width, float height)
    {
        if (!_models.TryGetValue(modelId, out var slot) || _world is null || _camera is null || width <= 1f || height <= 1f)
            return Array.Empty<Vector2>();
        EnsureWorldTransforms();
        var projected = new List<Vector2>();
        var stack = new Stack<Node>();
        stack.Push(slot.Wrapper);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            if (!node.Enabled) continue;
            if (node is MeshNode mesh && TryGetMeshWorldBounds(mesh, out var meshMin, out var meshMax))
            {
                for (var i = 0; i < 8; i++)
                {
                    var corner = new Vector3((i & 1) == 0 ? meshMin.X : meshMax.X,
                        (i & 2) == 0 ? meshMin.Y : meshMax.Y,
                        (i & 4) == 0 ? meshMin.Z : meshMax.Z);
                    if (ProjectToScreen(corner, width, height) is { } point)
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
        _worldTransformsDirty = true;
        EnsureWorldTransforms();
    }

    /// <summary>Updates a runtime character preview transform on every pointer move.</summary>
    public bool UpdateRuntimeCharacterTransform(string key, TransformValue transform)
    {
        if (_disposed || _world is null || !_models.TryGetValue(key, out var slot)) return false;
        slot.Model.Transform = CloneTransform(transform);
        slot.BasePosition = ToVector(transform.Position);
        ApplyTransform(slot.Wrapper, slot.Model.Transform);
        _worldTransformsDirty = true;
        EnsureWorldTransforms();
        UpdateShadowLayers();
        return true;
    }

    /// <summary>Updates the base brightness of a runtime character preview without reimporting.</summary>
    /// <param name="key">Runtime model key (for example <c>editor-preview:sur:0</c>).</param>
    /// <param name="brightness">Base brightness offset (-1–1, default 0).</param>
    /// <returns><see langword="true"/> when the model exists and the appearance was refreshed.</returns>
    public bool UpdateRuntimeCharacterBrightness(string key, float brightness)
    {
        if (_disposed || _world is null || !_models.TryGetValue(key, out var slot)) return false;
        slot.Model.BaseBrightness = float.IsFinite(brightness) ? Math.Clamp(brightness, -1f, 1f) : 0f;
        ApplyAppearance(slot.Model, _scene, slot.Import.RootNode);
        _worldTransformsDirty = true;
        EnsureWorldTransforms();
        return true;
    }

    /// <summary>Evaluates shot motion and authored procedural animation for one frame.</summary>
    internal void Tick(float _)
    {
        _frameCount++;
        // MaxFrameInFlight is pinned to 1 in Initialize, so Engine.BeginFrame waits the
        // previous submission before Data.Update. Waiting for the whole GPU here every
        // frame is unnecessary and turns any device fault into a WPF UI-thread deadlock.
        ProcessRetiredImports();
        SyncRendererShaderFromScene();
        if (_frameCount % 120 == 1)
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
            ApplyShotOptics(_shot);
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
        ApplyIdleClips(now);
        ApplyKeyframes(now);
        if (StaticKeyframePreview && KeyframePreviewTime is null) ApplyStaticKeyframes();
        UpdateShadowLayers();
        _worldTransformsDirty = true;
    }

    private void ApplyIdleClips(float now)
    {
        // Imported character idle clips run continuously while no one-shot/event action is active.
        if (_action is not null && _action.Trigger != AnimationTrigger.Idle)
        {
            var actionElapsed = (now - _actionStarted) * MathF.Max(_action.Speed, .01f);
            if (_action.Loop || actionElapsed < MathF.Max(_action.Duration, .01f)) return;
        }
        Span<float> buffer = stackalloc float[4];
        foreach (var slot in _models.Values)
        {
            if (!slot.Model.Visible) continue;
            if (slot.NexClip is { Duration: > 0f } nexClip)
            {
                var elapsed = (now - slot.IdleStarted) % nexClip.Duration;
                if (elapsed < 0f) elapsed += nexClip.Duration;
                nexClip.Apply(nexClip.StartTime + elapsed);
                continue;
            }
            if (slot.IdleClip is null || slot.IdleClip.Duration <= 0f) continue;
            var time = (now - slot.IdleStarted) % slot.IdleClip.Duration;
            if (time < 0f) time += slot.IdleClip.Duration;
            foreach (var channel in slot.IdleClip.Channels)
            {
                if (!slot.Nodes.TryGetValue(channel.NodeName, out var state)) continue;
                buffer.Clear();
                GltfAnimationClip.Evaluate(channel, time, buffer);
                switch (channel.Path)
                {
                    case "translation" when channel.Components == 3:
                        state.Node.Transform.Translation = new Vector3(buffer[0], buffer[1], buffer[2]);
                        break;
                    case "rotation" when channel.Components == 4:
                        state.Node.Transform.Rotation = Quaternion.Normalize(new Quaternion(buffer[0], buffer[1], buffer[2], buffer[3]));
                        break;
                    case "scale" when channel.Components == 3:
                        state.Node.Transform.Scale = new Vector3(buffer[0], buffer[1], buffer[2]);
                        break;
                }
            }
        }
    }

    private static AnimationClip? SelectIdleAnimation(IReadOnlyList<AnimationClip> clips)
    {
        if (clips.Count == 0) return null;
        static bool HasTransformMotion(AnimationClip clip) =>
            clip.Duration > 0.0001f && clip.Channels.Any(c => c.IsTransform && c.Target is { Alive: true });
        foreach (var clip in clips)
        {
            var name = clip.Name ?? "";
            if (name.Contains("idle", StringComparison.OrdinalIgnoreCase)
                || name.Contains("stand", StringComparison.OrdinalIgnoreCase)
                || name.Contains("wait", StringComparison.OrdinalIgnoreCase)
                || name.Contains("待机", StringComparison.Ordinal)
                || name.Contains("站立", StringComparison.Ordinal))
            {
                if (HasTransformMotion(clip)) return clip;
            }
        }
        return clips.FirstOrDefault(HasTransformMotion);
    }

    private static KeyframeTrack? Track(KeyframeClip clip, string property) =>
        clip.Tracks.FirstOrDefault(t => string.Equals(t.Property, property, StringComparison.OrdinalIgnoreCase));

    /// <summary>在编辑器中直接预览某个目标的关键帧动画到指定时间（不依赖时间轴播放状态）。</summary>
    /// <param name="target">目标标识，格式为 camera:ID、light:ID 或 model:ID。</param>
    /// <param name="time">预览时间（秒）。</param>
    public void PreviewKeyframeClip(string target, float time)
    {
        if (_scene is null || _camera is null || string.IsNullOrWhiteSpace(target)) return;
        var clip = _scene.Keyframes.FirstOrDefault(k =>
            k.Enabled && k.Tracks.Count > 0 && string.Equals(k.Target, target, StringComparison.OrdinalIgnoreCase));
        if (clip is null) return;
        var t = MathF.Max(0f, time);
        var separator = target.IndexOf(':');
        if (separator <= 0) return;
        var kind = target[..separator];
        var id = target[(separator + 1)..];
        if (kind.Equals("camera", StringComparison.OrdinalIgnoreCase))
        {
            var shot = _scene.CameraShots.FirstOrDefault(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase));
            if (shot is null) return;
            var position = Track(clip, "position");
            if (position is not null)
                shot.Position = KeyframeEvaluator.EvaluateVector(position, t, shot.Position);
            var lookAt = Track(clip, "target");
            if (lookAt is not null)
                shot.Target = KeyframeEvaluator.EvaluateVector(lookAt, t, shot.Target);
            var fovTrack = Track(clip, "fov");
            if (fovTrack is not null)
            {
                shot.Fov = Math.Clamp(KeyframeEvaluator.EvaluateScalar(fovTrack, t, shot.Fov), 0.5f, 170f);
                shot.FocalLength = 0f;
            }
            var focalTrack = Track(clip, "focalLength");
            if (focalTrack is not null)
            {
                var mm = MathF.Max(1f, KeyframeEvaluator.EvaluateScalar(focalTrack, t,
                    shot.FocalLength > 0.01f ? shot.FocalLength : 35f));
                shot.FocalLength = mm;
                shot.Fov = Math.Clamp(2f * MathF.Atan(36f / (2f * mm)) * 180f / MathF.PI, 0.5f, 170f);
            }
            var magnificationTrack = Track(clip, "magnification");
            if (magnificationTrack is not null)
                shot.Magnification = MathF.Max(0.05f, KeyframeEvaluator.EvaluateScalar(magnificationTrack, t, shot.Magnification));
            var exposureTrack = Track(clip, "exposure");
            if (exposureTrack is not null)
            {
                shot.Exposure = KeyframeEvaluator.EvaluateScalar(exposureTrack, t, shot.Exposure);
                _cameraExposureAdd = shot.Exposure;
            }
            var whiteBalanceTrack = Track(clip, "whiteBalance");
            if (whiteBalanceTrack is not null)
            {
                shot.WhiteBalance = KeyframeEvaluator.EvaluateScalar(whiteBalanceTrack, t, shot.WhiteBalance);
                _cameraTemperatureAdd = (6500f - shot.WhiteBalance) / 6500f * 2f;
            }
            var apertureTrack = Track(clip, "aperture");
            if (apertureTrack is not null)
                shot.Aperture = MathF.Max(0.7f, KeyframeEvaluator.EvaluateScalar(apertureTrack, t, shot.Aperture));
            SetShot(shot);
            _lastCameraEffectKey = FormattableString.Invariant(
                $"{_cameraExposureAdd:0.###}|{_cameraTemperatureAdd:0.###}|{_shot?.Exposure:0.###}|{_shot?.WhiteBalance:0.###}");
            RendererChanged?.Invoke(EvaluateRenderer(_scene));
            PublishRendererShader(_scene);
            return;
        }
        if (kind.Equals("light", StringComparison.OrdinalIgnoreCase))
        {
            var entry = _lights.FirstOrDefault(l => l.Config.Id == id);
            if (entry.Config is null) return;
            ApplyLightKeyframes(clip, entry.Config, entry.Node, t);
            return;
        }
        if (kind.Equals("model", StringComparison.OrdinalIgnoreCase))
        {
            if (_models.TryGetValue(id, out var slot)) ApplyModelKeyframes(clip, slot, t);
        }
        _worldTransformsDirty = true;
    }

    private void ApplyKeyframes(float now)
    {
        if (_scene is null || _camera is null) return;
        // Editors author base transforms directly. Running clips there would overwrite the
        // object being dragged between frames; explicit previews set KeyframePreviewTime.
        if (KeyframePreviewTime is null && !ContinuousKeyframePlayback) return;
        if (KeyframePreviewTime is not null && string.IsNullOrEmpty(KeyframePreviewTarget)) return;
        var cameraEffectChanged = false;
        foreach (var clip in _scene.Keyframes.Where(k => k.Enabled && k.Tracks.Count > 0))
        {
            var duration = MathF.Max(0.001f, clip.Duration);
            if (KeyframePreviewTime is not null && !string.IsNullOrEmpty(KeyframePreviewTarget) &&
                !string.Equals(clip.Target, KeyframePreviewTarget, StringComparison.OrdinalIgnoreCase))
                continue;
            var preview = KeyframePreviewTime is not null;
            var clock = KeyframePreviewTime ?? now;
            var time = preview ? MathF.Max(0f, clock) : clip.Loop ? clock % duration : MathF.Min(clock, duration);
            var target = clip.Target ?? "";
            var separator = target.IndexOf(':');
            if (separator <= 0) continue;
            var kind = target[..separator];
            var id = target[(separator + 1)..];
            if (kind.Equals("camera", StringComparison.OrdinalIgnoreCase))
            {
                var previewShot = preview
                    ? _scene.CameraShots.FirstOrDefault(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase))
                    : null;
                var position = Track(clip, "position");
                if (previewShot is not null)
                {
                    // In the keyframe editor the authored camera is drawn as a marker.
                    // Keep the inspection camera free so the marker and its gizmo stay visible.
                    if (position is not null)
                    {
                        previewShot.Position = KeyframeEvaluator.EvaluateVector(position, time,
                            new Vec3Value(previewShot.Position.X, previewShot.Position.Y, previewShot.Position.Z));
                    }
                    var previewLookAt = Track(clip, "target");
                    if (previewLookAt is not null)
                    {
                        previewShot.Target = KeyframeEvaluator.EvaluateVector(previewLookAt, time,
                            new Vec3Value(previewShot.Target.X, previewShot.Target.Y, previewShot.Target.Z));
                    }
                    var previewFovTrack = Track(clip, "fov");
                    if (previewFovTrack is not null)
                    {
                        previewShot.Fov = Math.Clamp(KeyframeEvaluator.EvaluateScalar(previewFovTrack, time, previewShot.Fov), 0.5f, 170f);
                        previewShot.FocalLength = 0f;
                    }
                    var previewFocalTrack = Track(clip, "focalLength");
                    if (previewFocalTrack is not null)
                    {
                        var mm = MathF.Max(1f, KeyframeEvaluator.EvaluateScalar(previewFocalTrack, time,
                            previewShot.FocalLength > 0.01f ? previewShot.FocalLength : 35f));
                        previewShot.FocalLength = mm;
                        previewShot.Fov = Math.Clamp(2f * MathF.Atan(36f / (2f * mm)) * 180f / MathF.PI, 0.5f, 170f);
                    }
                    var previewMagnificationTrack = Track(clip, "magnification");
                    if (previewMagnificationTrack is not null)
                    {
                        previewShot.Magnification = MathF.Max(0.05f, KeyframeEvaluator.EvaluateScalar(previewMagnificationTrack, time, previewShot.Magnification));
                        previewShot.Fov = Math.Clamp(previewShot.Fov / previewShot.Magnification, 0.001f, 179f);
                    }
                    var previewExposure = Track(clip, "exposure");
                    if (previewExposure is not null)
                    {
                        previewShot.Exposure = KeyframeEvaluator.EvaluateScalar(previewExposure, time, previewShot.Exposure);
                        _cameraExposureAdd = previewShot.Exposure;
                        cameraEffectChanged = true;
                    }
                    var previewWhiteBalance = Track(clip, "whiteBalance");
                    if (previewWhiteBalance is not null)
                    {
                        previewShot.WhiteBalance = KeyframeEvaluator.EvaluateScalar(previewWhiteBalance, time, previewShot.WhiteBalance);
                        _cameraTemperatureAdd = (6500f - previewShot.WhiteBalance) / 6500f * 2f;
                        cameraEffectChanged = true;
                    }
                    var previewAperture = Track(clip, "aperture");
                    if (previewAperture is not null)
                    {
                        previewShot.Aperture = MathF.Max(0.7f, KeyframeEvaluator.EvaluateScalar(previewAperture, time, previewShot.Aperture));
                    }
                    continue;
                }
                if (position is not null) _camera.Position = ToVector(KeyframeEvaluator.EvaluateVector(position, time, new Vec3Value(_camera.Position.X, _camera.Position.Y, _camera.Position.Z)));
                var lookAt = Track(clip, "target");
                if (lookAt is not null) _camera.Target = ToVector(KeyframeEvaluator.EvaluateVector(lookAt, time, new Vec3Value(_camera.Target.X, _camera.Target.Y, _camera.Target.Z)));
                var fov = Track(clip, "fov");
                if (fov is not null) _camera.Fov = Math.Clamp(KeyframeEvaluator.EvaluateScalar(fov, time, _camera.Fov * 180f / MathF.PI), 0.5f, 170f) * MathF.PI / 180f;
                var focal = Track(clip, "focalLength");
                if (focal is not null)
                {
                    var mm = MathF.Max(1f, KeyframeEvaluator.EvaluateScalar(focal, time, 35f));
                    _camera.Fov = Math.Clamp(2f * MathF.Atan(36f / (2f * mm)) * 180f / MathF.PI, 0.5f, 170f) * MathF.PI / 180f;
                }
                var magnification = Track(clip, "magnification");
                if (magnification is not null) _camera.Fov = Math.Clamp(_camera.Fov / MathF.Max(0.05f, KeyframeEvaluator.EvaluateScalar(magnification, time, 1f)), 0.001f, MathF.PI);
                var exposure = Track(clip, "exposure");
                var whiteBalance = Track(clip, "whiteBalance");
                if (exposure is not null || whiteBalance is not null)
                {
                    _cameraExposureAdd = exposure is null ? 0f : KeyframeEvaluator.EvaluateScalar(exposure, time, 0f);
                    var wb = whiteBalance is null ? 6500f : KeyframeEvaluator.EvaluateScalar(whiteBalance, time, 6500f);
                    _cameraTemperatureAdd = (6500f - wb) / 6500f * 2f;
                    cameraEffectChanged = true;
                }
                var aperture = Track(clip, "aperture");
                if (aperture is not null && _shot is not null) _shot.Aperture = MathF.Max(0.7f, KeyframeEvaluator.EvaluateScalar(aperture, time, _shot.Aperture));
                continue;
            }
            if (kind.Equals("light", StringComparison.OrdinalIgnoreCase))
            {
                var entry = _lights.FirstOrDefault(l => l.Config.Id == id);
                if (entry.Config is null) continue;
                ApplyLightKeyframes(clip, entry.Config, entry.Node, time);
                continue;
            }
            if (kind.Equals("model", StringComparison.OrdinalIgnoreCase))
            {
                if (!_models.TryGetValue(id, out var slot)) continue;
                ApplyModelKeyframes(clip, slot, time);
                continue;
            }
        }
        if (cameraEffectChanged || !string.IsNullOrEmpty(_lastCameraEffectKey))
        {
            var key = FormattableString.Invariant($"{_cameraExposureAdd:0.###}|{_cameraTemperatureAdd:0.###}|{_shot?.Exposure:0.###}|{_shot?.WhiteBalance:0.###}");
            if (key != _lastCameraEffectKey)
            {
                _lastCameraEffectKey = key;
                RendererChanged?.Invoke(EvaluateRenderer(_scene));
                PublishRendererShader(_scene);
            }
        }
        _worldTransformsDirty = true;
    }

    private static void ApplyLightBase(LightConfig light, Node node)
    {
        var color = ToColor(light.Color);
        switch (node)
        {
            case DirectionalLightNode directional:
                directional.Color = color;
                directional.Intensity = light.Intensity;
                directional.Direction = ToVector(light.Direction);
                break;
            case PointLightNode point:
                point.Color = color;
                point.Intensity = light.Intensity;
                point.Range = light.Range;
                point.Position = ToVector(light.Position);
                break;
            case SpotLightNode spot:
                spot.Color = color;
                spot.Intensity = light.Intensity;
                spot.Range = light.Range;
                spot.Position = ToVector(light.Position);
                spot.Direction = ToVector(light.Direction);
                spot.SpotAngles = new Vector2(MathF.Cos(light.InnerAngle * MathF.PI / 360f), MathF.Cos(light.OuterAngle * MathF.PI / 360f));
                break;
        }
    }

    private static void ApplyLightKeyframes(KeyframeClip clip, LightConfig light, Node node, float time)
    {
        // The authored LightConfig is the immutable base for evaluation. Only the render node
        // is animated, so previewing or playing a clip never corrupts the saved scene.
        var position = Track(clip, "position");
        if (position is not null)
        {
            var value = ToVector(KeyframeEvaluator.EvaluateVector(position, time, light.Position));
            if (node is PointLightNode point) point.Position = value;
            if (node is SpotLightNode spotPosition) spotPosition.Position = value;
        }
        var direction = Track(clip, "direction");
        if (direction is not null)
        {
            var vector = ToVector(KeyframeEvaluator.EvaluateVector(direction, time, light.Direction));
            if (node is DirectionalLightNode directional) directional.Direction = vector;
            if (node is SpotLightNode spot) spot.Direction = vector;
        }
        var colorTrack = Track(clip, "color");
        if (colorTrack is not null)
        {
            var c = ToColor(KeyframeEvaluator.EvaluateColor(colorTrack, time, light.Color));
            if (node is DirectionalLightNode d) d.Color = c;
            if (node is PointLightNode p) p.Color = c;
            if (node is SpotLightNode s) s.Color = c;
        }
        var intensity = Track(clip, "intensity");
        if (intensity is not null)
        {
            var value = MathF.Max(0f, KeyframeEvaluator.EvaluateScalar(intensity, time, light.Intensity));
            if (node is DirectionalLightNode d) d.Intensity = value;
            if (node is PointLightNode p) p.Intensity = value;
            if (node is SpotLightNode s) s.Intensity = value;
        }
        var range = Track(clip, "range");
        if (range is not null)
        {
            var value = MathF.Max(0.1f, KeyframeEvaluator.EvaluateScalar(range, time, light.Range));
            if (node is PointLightNode p) p.Range = value;
            if (node is SpotLightNode s) s.Range = value;
        }
        var inner = Track(clip, "innerAngle");
        var outer = Track(clip, "outerAngle");
        var innerAngle = inner is null ? light.InnerAngle : Math.Clamp(KeyframeEvaluator.EvaluateScalar(inner, time, light.InnerAngle), 0f, 179f);
        var outerAngle = outer is null ? light.OuterAngle : Math.Clamp(KeyframeEvaluator.EvaluateScalar(outer, time, light.OuterAngle), 0f, 180f);
        if ((inner is not null || outer is not null) && node is SpotLightNode spotLight)
            spotLight.SpotAngles = new Vector2(MathF.Cos(innerAngle * MathF.PI / 360f), MathF.Cos(outerAngle * MathF.PI / 360f));
    }

    private static void ApplyModelKeyframes(KeyframeClip clip, ModelSlot slot, float time,
        bool includeBones = true, TransformValue? baseTransform = null)
    {
        var weight = Math.Clamp(clip.BlendWeight, 0f, 1f);
        var restPosition = baseTransform is null ? slot.Wrapper.Transform.Translation : ToVector(baseTransform.Position);
        var restRotation = baseTransform is null ? slot.Wrapper.Transform.Rotation : TransformValue.ToQuaternion(baseTransform.Rotation);
        var baseScale = baseTransform is null ? slot.Wrapper.Transform.Scale : ToVector(baseTransform.Scale);
        var position = Track(clip, "position");
        if (position is not null)
        {
            var value = KeyframeEvaluator.EvaluateVector(position, time, new Vec3Value(restPosition.X, restPosition.Y, restPosition.Z));
            slot.Wrapper.Transform.Translation = Vector3.Lerp(restPosition, ToVector(value), weight);
        }
        var rotation = Track(clip, "rotation");
        if (rotation is not null)
        {
            var value = KeyframeEvaluator.EvaluateVector(rotation, time, new Vec3Value(0, 0, 0));
            slot.Wrapper.Transform.Rotation = Quaternion.Slerp(restRotation, TransformValue.ToQuaternion(value), weight);
        }
        var scale = Track(clip, "scale");
        if (scale is not null)
        {
            var value = KeyframeEvaluator.EvaluateVector(scale, time, new Vec3Value(baseScale.X, baseScale.Y, baseScale.Z));
            var targetScale = new Vector3(MathF.Max(0.001f, value.X), MathF.Max(0.001f, value.Y), MathF.Max(0.001f, value.Z));
            slot.Wrapper.Transform.Scale = Vector3.Lerp(baseScale, targetScale, weight);
        }
        if (!includeBones) return;
        foreach (var track in clip.Tracks.Where(t => t.Property.StartsWith("bone:", StringComparison.OrdinalIgnoreCase)))
        {
            var parts = track.Property.Split(':', 3);
            if (parts.Length < 3 || !slot.Nodes.TryGetValue(parts[1], out var state)) continue;
            if (parts[2].Equals("rotation", StringComparison.OrdinalIgnoreCase))
            {
                var baseRotation = state.Node.Transform.Rotation;
                var value = KeyframeEvaluator.EvaluateVector(track, time, new Vec3Value(0, 0, 0));
                var targetRotation = Quaternion.Normalize(state.RestRotation * TransformValue.ToQuaternion(value));
                state.Node.Transform.Rotation = Quaternion.Slerp(baseRotation, targetRotation, weight);
            }
            else if (parts[2].Equals("position", StringComparison.OrdinalIgnoreCase))
            {
                var basePosition = state.Node.Transform.Translation;
                var value = KeyframeEvaluator.EvaluateVector(track, time, new Vec3Value(0, 0, 0));
                state.Node.Transform.Translation = Vector3.Lerp(basePosition, state.RestPosition + ToVector(value), weight);
            }
        }
    }

    private void ApplyStaticKeyframes()
    {
        if (_scene is null) return;
        foreach (var (config, node) in _lights) ApplyLightBase(config, node);
        foreach (var clip in _scene.Keyframes.Where(k => k.Enabled && k.Tracks.Count > 0))
        {
            var target = clip.Target ?? "";
            if (_staticKeyframeHold.Contains(target)) continue;
            var separator = target.IndexOf(':');
            if (separator <= 0) continue;
            var kind = target[..separator];
            var id = target[(separator + 1)..];
            if (kind.Equals("model", StringComparison.OrdinalIgnoreCase))
            {
                if (!_models.TryGetValue(id, out var slot)) continue;
                // Static preview always composes from the authored base transform so dragging
                // the base transform, or disabling the clip, restores the object immediately.
                ApplyTransform(slot.Wrapper, slot.Model.Transform);
                ApplyModelKeyframes(clip, slot, 0f, includeBones: false, baseTransform: slot.Model.Transform);
                _worldTransformsDirty = true;
            }
            else if (kind.Equals("light", StringComparison.OrdinalIgnoreCase))
            {
                var entry = _lights.FirstOrDefault(l => l.Config.Id == id);
                if (entry.Config is null) continue;
                ApplyLightKeyframes(clip, entry.Config, entry.Node, 0f);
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
        // Shadow-layer geometries and PBR materials are owned by the slot, not by an
        // ImportResult; dropping _models without disposing them leaks one geometry and
        // material per shadow sample whenever the scene is cleared.
        var shadowLayers = _models.Values.SelectMany(slot => slot.ShadowLayers).ToArray();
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
        var imports = _imports.ToArray();
        _imports.Clear();
        if (imports.Length > 0 || _retiredImports.Count > 0 || _retiredNodes.Count > 0 || shadowLayers.Length > 0)
        {
            try { _engine?.WaitForIdle(); } catch { }
        }
        foreach (var layer in shadowLayers)
            DisposeModelNode(layer);
        foreach (var import in imports)
        {
            try { import.Dispose(); } catch { }
        }
        foreach (var entry in _retiredImports)
        {
            foreach (var layer in entry.Layers)
            {
                DisposeModelNode(layer);
            }
            try { entry.Import.Dispose(); } catch { }
        }
        _retiredImports.Clear();
        foreach (var (node, _) in _retiredNodes)
            DisposeModelNode(node);
        _retiredNodes.Clear();
        if (!_disposed)
        {
            RequestMeshDrawStreamRebuild("scene released");
        }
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
        var shaderPass = _shaderGraphPass;
        lock (_shaderSync)
        {
            _shaderVersion++;
            _submittedKey = "";
            _desiredKey = "";
            _publishedIsImage = false;
            _publishedSignature = "";
            _lastCompiledSignature = "";
            try { _shaderDebounce?.Dispose(); }
            catch (Exception ex) { LogWarning("释放节点图去抖计时器失败", ex); }
            _shaderDebounce = null;
            shaderPass?.Clear();
        }
        if (shaderPass is not null)
        {
            shaderPass.PipelineActivated -= OnShaderPipelineActivated;
            shaderPass.PipelineFailed -= OnShaderPipelineFailed;
        }
        _shaderStatus = RendererShaderStatus.Empty;
        RaiseShaderStatusChanged();
        // Release the owned native objects in dependency order: the viewport has already
        // been disposed by HelixSceneView, so the scene graph can be torn down first, then
        // the engine/resource manager, and finally the Vulkan context/device. Dropping these
        // without disposal leaks one Vulkan device and its render targets per editor or
        // front-window open/close (and per failed initialization retry).
        var engine = _engine;
        try { engine?.WaitForIdle(); }
        catch (Exception ex) { LogWarning("等待 GPU 空闲失败，继续释放渲染器", ex); }
        try { ReleaseSceneNodes(); }
        catch (Exception ex) { LogWarning("释放场景节点失败", ex); }
        try { _world?.Dispose(); }
        catch (Exception ex) { LogWarning("释放渲染数据失败", ex); }
        try { engine?.Dispose(); }
        catch (Exception ex) { LogWarning("释放渲染引擎失败", ex); }
        try { _context?.Dispose(); }
        catch (Exception ex) { LogWarning("释放 Vulkan 上下文失败", ex); }
        _world = null;
        _engine = null;
        _context = null;
        _root = null;
        _pbrEventAnchor = null;
        _shaderGraphPass = null;
        _assetsForRuntime = null;
        _client = null;
        _controller = null;
        _camera = null;
        _action = null;
        _shot = null;
        LogInfo("renderer disposed");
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
