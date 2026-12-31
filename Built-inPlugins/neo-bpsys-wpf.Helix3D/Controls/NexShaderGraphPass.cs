using System.Runtime.InteropServices;
using HelixToolkit.Nex;
using HelixToolkit.Nex.Engine;
using HelixToolkit.Nex.Graphics;
using HelixToolkit.Nex.Maths;
using HelixToolkit.Nex.Repository;
using HelixToolkit.Nex.Rendering;
using HelixToolkit.Nex.Shaders;
using Microsoft.Extensions.Logging;
using neo_bpsys_wpf.Helix3D.Services;

namespace neo_bpsys_wpf.Helix3D.Controls;

/// <summary>
/// 替换 <see cref="RenderToFinalNode"/> 的末端 <see cref="RenderStage.Output"/> 全屏节点：
/// 读取 <c>TexColorF16Target</c>（ToneMapping/AA/Bloom/SSAO 全部完成后的显示域画面），
/// 用节点图编译器生成的逐像素 GLSL 450 片段着色器渲染并直接写入 FinalOutputTex。
/// </summary>
/// <remarks>
/// UI 线程只通过 <see cref="SetCompiled"/>、<see cref="RejectPending"/>、<see cref="Clear"/> 交换不可变请求快照；
/// shader module、pipeline 与 GPU 资源只在渲染线程的 <see cref="CanRender"/> / <see cref="OnTeardown"/> 中创建与销毁。
/// 新管线总会完整创建成功后才替换旧管线；失败或异常只记录一次日志并保留上一次成功管线与画面。
/// 旧管线延迟到下一帧渲染开始（<see cref="GraphicsSettings.MaxFrameInFlight"/> = 1，上一帧已完成后）再释放。
/// 采样源固定为 <c>res.Textures["TexColorF16Target"]</c>（不能采样 FinalOutputTexture 自身）；
/// 顶点着色器已完成 Y 翻转，inTexCoord 直接作为纹理坐标；ToneMapping 已输出显示域 0..1 颜色，这里不做颜色空间转换。
/// </remarks>
internal sealed class NexShaderGraphPass : RenderNode
{
    /// <summary>渲染图与调试标签使用的节点名。</summary>
    public const string NodeName = "NexShaderGraphPass";

    /// <summary>嵌入 GLSL 外壳版本；外壳变化时递增，使编译器缓存键失效。</summary>
    public const string PreludeVersion = "nex-1|ldr-passthrough|clamp-final";

    private readonly ILogger<NexShaderGraphPass> _log = PluginLogger.For<NexShaderGraphPass>();

    private sealed record ShaderRequest(string Key, string Source, bool IsClear, long Generation);

    // 由 UI 线程或渲染线程写入的不可变“待应用请求”；null 表示无待处理请求。
    private ShaderRequest? _pendingRequest;

    // 请求代次：每次 SetCompiled/RejectPending/Clear 递增。渲染线程开始与完成管线创建后都比对代次，
    // 代次已过期的编译结果直接丢弃（保留旧管线），并继续处理最新 pending 请求。
    private long _requestGeneration;

    // 由渲染线程写入、其他线程读取的状态快照。
    private volatile bool _hasActivePipeline;
    private volatile string _activeKey = "";

    private RenderPipelineResource _pipeline = RenderPipelineResource.Null;
    private RenderPipelineResource _retiredPipeline = RenderPipelineResource.Null;
    private RenderPipelineResource _passthroughPipeline = RenderPipelineResource.Null;
    private SamplerRef _sampler = SamplerRef.Null;
    private string _lastLoggedFailureKey = "";

    private const string Preamble =
        "#version 450\n" +
        "#extension GL_EXT_nonuniform_qualifier : require\n" +
        "#extension GL_EXT_samplerless_texture_functions : enable\n" +
        "layout(set = 0, binding = 0) uniform texture2D kTextures2D[];\n" +
        "layout(set = 0, binding = 1) uniform sampler kSamplers[];\n" +
        "layout(push_constant) uniform NexShaderGraphPush {\n" +
        "    uint sgTextureId;\n" +
        "    uint sgSamplerId;\n" +
        "    float sgPad0;\n" +
        "    float sgPad1;\n" +
        "    float sgPad2;\n" +
        "    float sgPad3;\n" +
        "} sgPush;\n" +
        "layout(location = 0) in vec2 inTexCoord;\n" +
        "layout(location = 0) out vec4 outColor;\n" +
        "vec4 sampleScene(vec2 uv) {\n" +
        "    return texture(nonuniformEXT(sampler2D(kTextures2D[sgPush.sgTextureId], kSamplers[sgPush.sgSamplerId])), uv);\n" +
        "}\n";

    private const string Epilogue =
        "void main() {\n" +
        "    vec2 uv = clamp(inTexCoord, vec2(0.0), vec2(1.0));\n" +
        "    vec4 color = evalGraph(uv);\n" +
        "    outColor = clamp(color, vec4(0.0), vec4(1.0));\n" +
        "}\n";

    private const string PassthroughBody = "vec4 evalGraph(vec2 uv) { return sampleScene(uv); }\n";

    /// <summary>管线已在渲染线程成功创建并生效；键为对应编译结果缓存键。</summary>
    public event Action<string>? PipelineActivated;

    /// <summary>管线创建失败；参数为缓存键与中文失败摘要。旧管线（如有）保持生效。</summary>
    public event Action<string, string>? PipelineFailed;

    /// <summary>当前是否有可在画面上生效的已激活管线。</summary>
    public bool HasActivePipeline => _hasActivePipeline;

    /// <summary>当前生效管线的缓存键；无生效管线时为空字符串。</summary>
    public string ActiveKey => _activeKey;

    /// <summary>
    /// 构造 Nex 节点图通道使用的 GLSL 外壳。编译器生成代码会拼接在 Preamble 与 Epilogue 之间。
    /// 采样方向与 Nex 全屏后处理一致：顶点着色器输出的 inTexCoord 直接作为纹理坐标（无额外翻转）。
    /// ToneMapping 已输出显示空间（gamma 编码）的 LDR 颜色，这里不再做颜色空间转换，只做最终 clamp。
    /// </summary>
    public static ShaderGlslPrelude CreatePrelude()
    {
        return new ShaderGlslPrelude
        {
            Preamble = Preamble,
            Epilogue = Epilogue,
            Version = PreludeVersion
        };
    }

    /// <summary>提交一次成功编译的结果；在下一次渲染线程回调时尝试创建并替换管线。线程安全。</summary>
    /// <param name="result">编译器返回的成功结果。</param>
    public void SetCompiled(ShaderCompileResult result)
    {
        if (result is null || !result.Success || string.IsNullOrEmpty(result.FragmentSource))
        {
            RejectPending();
            return;
        }
        var generation = Interlocked.Increment(ref _requestGeneration);
        Volatile.Write(ref _pendingRequest, new ShaderRequest(result.CacheKey ?? "", result.FragmentSource, false, generation));
    }

    /// <summary>丢弃尚未生效的待处理请求（例如最新编译失败时），保持当前管线不变。线程安全。</summary>
    public void RejectPending()
    {
        Interlocked.Increment(ref _requestGeneration);
        Volatile.Write(ref _pendingRequest, null);
    }

    /// <summary>
    /// 请求停止并释放节点图通道。立即把生效状态标记为 false；GPU 管线由渲染线程在下一帧或销毁时释放。线程安全。
    /// </summary>
    public void Clear()
    {
        var generation = Interlocked.Increment(ref _requestGeneration);
        Volatile.Write(ref _pendingRequest, new ShaderRequest("", "", true, generation));
        _hasActivePipeline = false;
    }

    /// <summary>
    /// 测试用：渲染线程在开始创建节点图管线前调用（参数为请求缓存键）。
    /// 用于确定性模拟慢编译并验证代次/取消语义；生产环境保持 null。
    /// </summary>
    internal static Action<string>? BeforePipelineCreateForTest = null;

    /// <inheritdoc />
    public override string Name => NodeName;

    /// <inheritdoc />
    public override Color4 DebugColor => new(0.62f, 0.42f, 0.95f, 1f);

    /// <inheritdoc />
    public override string Description => "Helix3D 节点图 GLSL 逐像素通道";

    /// <inheritdoc />
    protected override bool OnSetup()
    {
        if (Context is null || ResourceManager is null)
        {
            _log.LogError("[Helix3D] 节点图通道初始化失败：Context 或 ResourceManager 为空。");
            return false;
        }
        try
        {
            _sampler = ResourceManager.SamplerRepository.GetOrCreate(
                SamplerStateDesc.LinearClamp.DebugName,
                SamplerStateDesc.LinearClamp);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "[Helix3D] 节点图通道采样器创建失败。");
            return false;
        }
        if (!_sampler.Valid)
        {
            _log.LogWarning("[Helix3D] 节点图通道采样器无效。");
            return false;
        }
        // 节点图通道替换了 RenderToFinalNode，因此在没有任何节点图管线时也必须负责把场景
        // 直通写入 FinalOutputTex（旧 WPF 效果路径与首次编译失败显示原始画面都依赖它）。
        if (!TryCreatePipeline(Preamble + PassthroughBody + Epilogue, NodeName + "_Passthrough", out var passthrough, out var passthroughError))
        {
            _log.LogWarning("[Helix3D] 节点图通道直通管线创建失败：{Error}", passthroughError);
            return false;
        }
        _passthroughPipeline = passthrough;
        return true;
    }

    /// <inheritdoc />
    protected override void OnTeardown()
    {
        Interlocked.Increment(ref _requestGeneration);
        Interlocked.Exchange(ref _pendingRequest, null);
        _hasActivePipeline = false;
        _activeKey = "";
        try { _pipeline.Dispose(); }
        catch (Exception ex) { _log.LogWarning(ex, "[Helix3D] 释放节点图管线失败。"); }
        _pipeline = RenderPipelineResource.Null;
        try { _retiredPipeline.Dispose(); }
        catch (Exception ex) { _log.LogWarning(ex, "[Helix3D] 释放延迟节点图管线失败。"); }
        _retiredPipeline = RenderPipelineResource.Null;
        try { _passthroughPipeline.Dispose(); }
        catch (Exception ex) { _log.LogWarning(ex, "[Helix3D] 释放节点图直通管线失败。"); }
        _passthroughPipeline = RenderPipelineResource.Null;
        base.OnTeardown();
    }

    /// <inheritdoc />
    protected override bool CanRender(in RenderResources res)
    {
        // MaxFrameInFlight=1：上一帧提交在开始本帧前已等待完成，因此上一帧退役的管线此时可安全销毁。
        DisposeRetired();
        ProcessPendingRequest();
        return SelectPipeline().Valid
            && res.RenderContext.FinalOutputTexture.Valid
            && res.Textures.TryGetValue(SystemBufferNames.TextureColorF16Target, out var source)
            && source.Valid;
    }

    private RenderPipelineResource SelectPipeline()
        => _hasActivePipeline && _pipeline.Valid ? _pipeline : _passthroughPipeline;

    private void DisposeRetired()
    {
        if (!_retiredPipeline.Valid) return;
        try { _retiredPipeline.Dispose(); }
        catch (Exception ex) { _log.LogWarning(ex, "[Helix3D] 释放延迟节点图管线失败。"); }
        _retiredPipeline = RenderPipelineResource.Null;
    }

    private void ProcessPendingRequest()
    {
        while (true)
        {
            var request = Interlocked.Exchange(ref _pendingRequest, null);
            if (request is null) return;
            if (request.IsClear)
            {
                RetireActivePipeline();
                _hasActivePipeline = false;
                _activeKey = "";
                // 继续循环：Clear 之后可能又提交了更新的请求。
                continue;
            }
            if (Volatile.Read(ref _requestGeneration) != request.Generation)
            {
                // 请求在开始编译前已被更新的 SetCompiled/RejectPending/Clear 取代。
                continue;
            }
            if (string.Equals(request.Key, _activeKey, StringComparison.Ordinal) && _pipeline.Valid)
            {
                // 最新请求与已生效管线相同，无需重建；继续检查是否有更新请求。
                continue;
            }
            try
            {
                BeforePipelineCreateForTest?.Invoke(request.Key);
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "[Helix3D] 节点图管线创建前测试钩子异常。");
            }
            var createdOk = TryCreatePipeline(request.Source, NodeName, out var created, out var error);
            if (Volatile.Read(ref _requestGeneration) != request.Generation)
            {
                // 编译期间已有更新的 SetCompiled/RejectPending/Clear：丢弃本次结果，保留旧管线，
                // 然后继续循环处理最新的 pending 请求。失败的这份结果也不再上报事件。
                if (createdOk && created.Valid)
                {
                    try { created.Dispose(); }
                    catch (Exception ex) { _log.LogWarning(ex, "[Helix3D] 释放已过期节点图管线失败。"); }
                }
                continue;
            }
            if (createdOk)
            {
                DisposeRetired();
                _retiredPipeline = _pipeline;
                _pipeline = created;
                _activeKey = request.Key;
                _hasActivePipeline = true;
                _lastLoggedFailureKey = "";
                try { PipelineActivated?.Invoke(request.Key); }
                catch (Exception ex) { _log.LogWarning(ex, "[Helix3D] 节点图通道生效回调异常。"); }
                continue;
            }
            // 创建失败：保留旧管线。日志按缓存键去重，但失败事件每次都必须通知，
            // 以便 SceneRenderer 把每次 Pending 请求推进到 Failed 终态。
            if (!string.Equals(_lastLoggedFailureKey, request.Key, StringComparison.Ordinal))
            {
                _lastLoggedFailureKey = request.Key;
                _log.LogWarning("[Helix3D] 节点图管线创建失败，保留上一次成功画面：{Error}", error);
            }
            try { PipelineFailed?.Invoke(request.Key, error); }
            catch (Exception ex) { _log.LogWarning(ex, "[Helix3D] 节点图通道失败回调异常。"); }
        }
    }

    private void RetireActivePipeline()
    {
        if (!_pipeline.Valid) return;
        DisposeRetired();
        _retiredPipeline = _pipeline;
        _pipeline = RenderPipelineResource.Null;
    }

    private bool TryCreatePipeline(string fragmentSource, string debugName, out RenderPipelineResource pipeline, out string error)
    {
        pipeline = RenderPipelineResource.Null;
        error = "";
        try
        {
            if (Context is null)
            {
                error = "渲染上下文不可用。";
                return false;
            }
            var compiler = new ShaderCompiler();
            var vsResult = compiler.CompileVertexShader(GlslUtils.GetEmbeddedGlslShader("Vert/vsFullScreenQuad.glsl"));
            if (!vsResult.Success || vsResult.Source is null)
            {
                error = "全屏顶点着色器编译失败：" + string.Join("; ", vsResult.Errors);
                return false;
            }
            var vsResultCode = Context.CreateShaderModuleGlsl(vsResult.Source, ShaderStage.Vertex, out var vs, "NexShaderGraphPass_VS");
            if (vsResultCode != ResultCode.Ok || vs is null || !vs.Valid)
            {
                error = "全屏顶点着色器模块创建失败。";
                try { vs?.Dispose(); } catch { /* ignore */ }
                return false;
            }
            try
            {
                var fsResultCode = Context.CreateShaderModuleGlsl(fragmentSource, ShaderStage.Fragment, out var fs, "NexShaderGraphPass_FS");
                if (fsResultCode != ResultCode.Ok || fs is null || !fs.Valid)
                {
                    error = "节点图着色器编译失败（GLSL 编译错误）。";
                    try { fs?.Dispose(); } catch { /* ignore */ }
                    return false;
                }
                try
                {
                    var desc = new RenderPipelineDesc
                    {
                        DebugName = debugName,
                        CullMode = CullMode.None,
                        FrontFaceWinding = WindingMode.CCW,
                        VertexShader = vs,
                        FragmentShader = fs
                    };
                    desc.Colors[0] = ColorAttachment.CreateOpaque(Format.BGRA_UN8);
                    pipeline = Context.CreateRenderPipeline(desc);
                }
                finally
                {
                    // 管线创建完成后着色器模块即可释放（Nex 渲染管线持有其内部状态）。
                    try { fs.Dispose(); } catch { /* ignore */ }
                }
            }
            finally
            {
                try { vs.Dispose(); } catch { /* ignore */ }
            }
            if (pipeline is null || !pipeline.Valid)
            {
                error = "节点图渲染管线创建失败。";
                pipeline = RenderPipelineResource.Null;
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            error = "节点图管线创建异常：" + ex.Message;
            try { pipeline?.Dispose(); } catch { /* ignore */ }
            pipeline = RenderPipelineResource.Null;
            return false;
        }
    }

    /// <inheritdoc />
    protected override void OnSetupRender(in RenderResources res)
    {
        // 与 RenderToFinalNode 相同：直接写入 WPF 交换链使用的最终输出纹理，
        // 采样源为 ToneMapping/AA/Bloom/SSAO 完成后的 TexColorF16Target。
        res.Framebuf.Colors[0].Texture = res.RenderContext.FinalOutputTexture;
        res.Pass.Colors[0].ClearColor = Color.Transparent;
        res.Pass.Colors[0].LoadOp = LoadOp.Load;
        res.Pass.Colors[0].StoreOp = StoreOp.Store;
        if (res.Textures.TryGetValue(SystemBufferNames.TextureColorF16Target, out var source) && source.Valid)
            res.Deps.PushTexture(source);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PushConstants
    {
        public uint TextureId;
        public uint SamplerId;
        public float Pad0;
        public float Pad1;
        public float Pad2;
        public float Pad3;
    }

    /// <inheritdoc />
    protected override bool BeginRender(in RenderResources res)
    {
        // Clear() 在 UI 线程发起后 _hasActivePipeline 立即为 false，这里会切回直通管线，
        // 因此本帧不会再用旧节点图管线与恢复后的 WPF 效果重复调色。
        if (!SelectPipeline().Valid) return false;
        return base.BeginRender(res);
    }

    /// <inheritdoc />
    protected override void OnRender(in RenderResources res)
    {
        var deps = res.Deps;
        if (deps.TextureSpan.Length == 0 || deps.TextureSpan[0].Index == 0)
        {
            // 输入纹理句柄无效时跳过绘制，保留上一帧输出，不触发验证层错误。
            return;
        }
        var cmd = res.CmdBuffer;
        var pipeline = SelectPipeline();
        if (!pipeline.Valid) return;
        cmd.BindRenderPipeline(pipeline);
        cmd.BindDepthState(DepthState.Disabled);
        cmd.PushConstants(new PushConstants
        {
            TextureId = deps.TextureSpan[0].Index,
            SamplerId = _sampler.GetHandle().Index
        });
        cmd.Draw(3u);
    }

    /// <inheritdoc />
    public override void AddToGraph(RenderGraph graph)
    {
        // Output 阶段的唯一最终输出 pass（替换 RenderToFinalNode）：读取 TexColorF16Target，
        // 写入 FinalOutputTex。pass 名必须等于节点 Name，RemoveNode 时按同一名称移除。
        graph.AddPass(
            RenderStage.Output,
            NodeName,
            inputs: [new(SystemBufferNames.TextureColorF16Target, ResourceType.Texture)],
            outputs: [new(SystemBufferNames.FinalOutputTexture, ResourceType.Texture)]
        );
    }
}
