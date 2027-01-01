using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using HelixToolkit.Nex;
using HelixToolkit.Nex.Graphics;
using HelixToolkit.Nex.Material;
using HelixToolkit.Nex.Shaders;

namespace neo_bpsys_wpf.Helix3D.Controls;

/// <summary>
/// 把模型节点图编译成可切换的 Nex PBR 材质类型，并在每个片元上按图求值。
/// </summary>
internal static class ShaderGraphMaterialLibrary
{
    private static readonly ConcurrentDictionary<string, string> TypeNames = new(StringComparer.Ordinal);
    private static readonly HashSet<string> Registered = new(StringComparer.Ordinal);
    private static uint _nextGraphTypeId = 100000;
    private static readonly object Sync = new();
    private static readonly ConditionalWeakTable<IPBRMaterialManager, ConcurrentDictionary<string, byte>> Created = new();

    /// <summary>
    /// 为模型的全部启用了权重的着色器绑定生成或复用 PBR 材质类型。
    /// 返回 null 表示该模型应回退到 CPU 常量求值。
    /// </summary>
    public static string? EnsureMaterial(IPBRMaterialManager manager, SceneConfig scene, ModelInstance model, out string failure)
    {
        failure = "";
        var bindings = model.ShaderMix
            .Where(b => b.Weight > 0 && scene.Shaders.Any(s => s.Id == b.ShaderId))
            .GroupBy(b => b.ShaderId)
            .Select(g => new ShaderBinding { ShaderId = g.Key, Weight = g.Sum(b => b.Weight) })
            .ToList();
        var total = bindings.Sum(b => b.Weight);
        if (bindings.Count == 0 || total <= 0) return null;

        var snippets = new List<(ShaderBinding Binding, string Code)>();
        var usesImage = new List<bool>();
        for (var i = 0; i < bindings.Count; i++)
        {
            var binding = bindings[i];
            var shader = scene.Shaders.First(s => s.Id == binding.ShaderId);
            var compiled = ShaderGraphCompiler.CompileModel(shader);
            if (!compiled.Success || string.IsNullOrWhiteSpace(compiled.FragmentSource))
            {
                failure = compiled.Diagnostics.Count > 0
                    ? string.Join("；", compiled.Diagnostics.Select(d => d.Message))
                    : "模型节点图编译失败";
                return null;
            }
            var suffix = i.ToString(CultureInfo.InvariantCulture);
            var code = compiled.FragmentSource
                .Replace("sg_", "sg" + suffix + "_", StringComparison.Ordinal)
                .Replace("ModelGraphOutput", "ModelGraphOutput" + suffix, StringComparison.Ordinal)
                .Replace("evalGraph", "evalGraph" + suffix, StringComparison.Ordinal)
                .Replace("sampleModelAlbedo", "sampleModelAlbedo" + suffix, StringComparison.Ordinal);
            snippets.Add((binding, code));
            usesImage.Add(UsesImageNode(shader));
        }

        var codeBuilder = new StringBuilder();
        foreach (var (_, code) in snippets)
            codeBuilder.Append(code).Append('\n');

        var output = new StringBuilder();
        output.AppendLine("PBRMaterial material = createPBRMaterial();");
        output.AppendLine("vec4 graphAlbedo = vec4(0.0);");
        output.AppendLine("float graphMetallic = 0.0;");
        output.AppendLine("float graphRoughness = 0.0;");
        output.AppendLine("float graphAmbient = 0.0;");
        output.AppendLine("float graphOpacity = 0.0;");
        output.AppendLine("vec4 graphEmissive = vec4(0.0);");
        for (var i = 0; i < snippets.Count; i++)
        {
            var weight = snippets[i].Binding.Weight / total;
            var w = weight.ToString("R", CultureInfo.InvariantCulture);
            var suffix = i.ToString(CultureInfo.InvariantCulture);
            output.AppendLine($"{{ ModelGraphOutput{suffix} g = evalGraph{suffix}(fragTexCoord);");
            // 节点图里显式使用“图像”时，图像就是模型贴图，不能再和材质自带的 albedo 贴图相乘一次；
            // 没有图像节点时，BaseColor 作为旧式 Tint 乘在完整材质底色上。
            output.AppendLine(usesImage[i]
                ? $"  graphAlbedo.rgb += g.BaseColor.rgb * {w};"
                : $"  graphAlbedo.rgb += g.BaseColor.rgb * {w} * material.albedo.rgb;");
            output.AppendLine($"  graphMetallic += g.Metallic * {w};");
            output.AppendLine($"  graphRoughness += g.Roughness * {w};");
            output.AppendLine($"  graphAmbient += g.Ambient * {w};");
            output.AppendLine($"  graphOpacity += g.Opacity * {w};");
            output.AppendLine($"  graphEmissive += g.Emissive * {w}; }}");
        }
        output.AppendLine("material.albedo = graphAlbedo.rgb;");
        output.AppendLine("material.metallic = clamp(graphMetallic, 0.0, 1.0);");
        output.AppendLine("material.roughness = clamp(graphRoughness, 0.0, 1.0);");
        output.AppendLine("material.ambient *= clamp(graphAmbient / 0.35, 0.0, 8.0);");
        output.AppendLine("material.opacity *= clamp(graphOpacity, 0.0, 1.0);");
        output.AppendLine("material.emissive += graphEmissive.rgb;");
        output.AppendLine("vec4 color = forwardPlusLighting(material);");
        // 模型级“自发光覆盖”开启时，GPU 着色器只使用覆盖后的 material.emissive。
        if (!model.EmissiveEnabled) output.AppendLine("color.rgb += graphEmissive.rgb;");
        output.AppendLine("return applyAtmosphere(color);");

        var outputImplementation = output.ToString();
        var graphCode = codeBuilder.ToString();
        var hashSource = graphCode + "\n---\n" + outputImplementation;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(hashSource)))[..20];
        var typeName = TypeNames.GetOrAdd(hash, key =>
        {
            lock (Sync)
            {
                var name = "HelixGraph_" + key;
                if (!PBRMaterialTypeRegistry.TryGetByName(name, out _))
                {
                    while (PBRMaterialTypeRegistry.HasTypeId(new MaterialTypeId(_nextGraphTypeId)))
                        _nextGraphTypeId++;
                    var typeId = _nextGraphTypeId++;
                    PBRMaterialTypeRegistry.Register(new PBRMaterialRegistration
                    {
                        TypeId = new MaterialTypeId(typeId),
                        Name = name,
                        // 常规 PBR 材质的 uber 着色器会包含所有已注册类型的输出函数；
                        // 未定义 HELIX_GRAPH_MATERIAL 时必须退化为无害实现，避免把节点图专用符号带入普通材质。
                        OutputColorImplementation =
                            "#if defined(HELIX_GRAPH_MATERIAL)\n" + outputImplementation +
                            "\n#else\nreturn vec4(1.0);\n#endif",
                        AdditionalCode = graphCode,
                        BuilderFunction = n => new GraphPBRMaterial(n, graphCode)
                    });
                }
                return name;
            }
        });

        var created = Created.GetOrCreateValue(manager);
        if (created.ContainsKey(typeName) ||
            (PBRMaterialTypeRegistry.TryGetByName(typeName, out var existing) &&
             existing is not null && manager.GetMaterial(existing.TypeId) is not null))
            return typeName;
        try
        {
            manager.CreateMaterial(typeName, n => new GraphPBRMaterial(n, graphCode));
            created.TryAdd(typeName, 0);
        }
        catch (Exception ex)
        {
            failure = "创建模型节点图材质失败：" + ex.Message;
            return null;
        }
        return typeName;
    }

    private static bool UsesImageNode(ShaderConfig shader)
    {
        var output = shader.Nodes.FirstOrDefault(n => n is not null && n.Id == shader.ActiveOutputNodeId) ??
                     shader.Nodes.FirstOrDefault(n => n is not null && n.Type == ShaderNodeType.Output);
        if (output is null) return false;
        var nodes = shader.Nodes.Where(n => n is not null).ToDictionary(n => n.Id, StringComparer.Ordinal);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var stack = new Stack<string>();
        stack.Push(output.Id);
        while (stack.Count > 0)
        {
            var id = stack.Pop();
            if (!visited.Add(id) || !nodes.TryGetValue(id, out var node)) continue;
            if (id != output.Id && node.Type == ShaderNodeType.Image) return true;
            foreach (var link in shader.Links)
            {
                if (link.ToNode == id && link.FromNode != id && nodes.ContainsKey(link.FromNode))
                    stack.Push(link.FromNode);
            }
        }
        return false;
    }
}

/// <summary>
/// 使用注入的模型节点图 GLSL 构建 PBR 管线，同时保留 Nex 的光照、阴影和贴图采样。
/// </summary>
internal sealed class GraphPBRMaterial : PBRMaterial
{
    private readonly string _graphCode;
    private readonly List<MaterialShaderResult> _shaders = [];

    public GraphPBRMaterial(string name, string graphCode) : base(name)
    {
        _graphCode = graphCode;
    }

    protected override bool OnCreate(IContext context, IList<RenderPipelineDesc> pipelineDescSets) =>
        Build(context, pipelineDescSets);

    protected override bool OnReloadPipelines(IContext context, IList<RenderPipelineDesc> pipelineDescSets) =>
        Build(context, pipelineDescSets);

    protected override void OnDisposing()
    {
        foreach (var shader in _shaders) shader.Dispose();
        _shaders.Clear();
    }

    private bool Build(IContext context, IList<RenderPipelineDesc> pipelineDescSets)
    {
        if (pipelineDescSets.Count < 4) return false;
        var built = new List<MaterialShaderResult>();
        try
        {
            for (var i = 0; i < 4; i++)
            {
                var builder = new PBRMaterialShaderBuilder()
                    .WithForwardPlus(true)
                    .WithMaterialType(Name)
                    .WithCustomCode(_graphCode)
                    .WithDefine("HELIX_GRAPH_MATERIAL")
                    .WithDefine("OUTPUT_DRAW_ID");
                switch (i)
                {
                    case 1:
                        builder.WithDefine("ALPHA_MASK");
                        break;
                    case 2:
                        builder.WithDefine("FP_USE_TRANSPARENT_LIGHT_LIST");
                        break;
                    case 3:
                        builder.WithDefine("TRANSPARENT_PASS");
                        break;
                }
                var result = builder.BuildMaterialPipeline(context, Name + "_" + i);
                if (!result.Success || !result.VertexShader.Valid || !result.FragmentShader.Valid)
                {
                    var message = result.Errors is { Count: > 0 }
                        ? string.Join("\n", result.Errors)
                        : "unknown shader compilation error";
                    System.Diagnostics.Debug.WriteLine($"[Helix3D] Graph material '{Name}' pass {i} failed: {message}");
                    result.Dispose();
                    foreach (var old in built) old.Dispose();
                    return false;
                }
                built.Add(result);
                pipelineDescSets[i].VertexShader = result.VertexShader;
                pipelineDescSets[i].FragmentShader = result.FragmentShader;
            }
            var wireframe = new PBRMaterialShaderBuilder()
                .WithForwardPlus(false)
                .WithUberShader(false)
                .WithDefine("WIREFRAME_PASS")
                .WithDefine("EXCLUDE_MESH_PROPS")
                .BuildMaterialPipeline(context, Name + "_wireframe");
            if (!wireframe.Success || !wireframe.VertexShader.Valid || !wireframe.FragmentShader.Valid)
            {
                wireframe.Dispose();
                foreach (var old in built) old.Dispose();
                return false;
            }
            built.Add(wireframe);
            pipelineDescSets[4].VertexShader = wireframe.VertexShader;
            pipelineDescSets[4].FragmentShader = wireframe.FragmentShader;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Helix3D] Graph material '{Name}' build failed: {ex}");
            foreach (var old in built) old.Dispose();
            return false;
        }

        var previous = _shaders.ToArray();
        _shaders.Clear();
        _shaders.AddRange(built);
        foreach (var old in previous) old.Dispose();
        var allValid = true;
        for (var i = 0; i < pipelineDescSets.Count && i < Pipelines.Length; i++)
        {
            pipelineDescSets[i].WriteSpecInfo(0u, MaterialId);
            Disposer.Replace(ref Pipelines[i], context.CreateRenderPipeline(pipelineDescSets[i]));
            allValid &= Pipelines[i].Valid;
        }
        if (!allValid)
        {
            foreach (var shader in _shaders) shader.Dispose();
            _shaders.Clear();
        }
        return allValid;
    }
}
