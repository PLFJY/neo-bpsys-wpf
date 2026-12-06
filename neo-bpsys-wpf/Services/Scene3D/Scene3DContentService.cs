using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;

namespace neo_bpsys_wpf.Services.Scene3D;

/// <summary>一个场景网格实例及其原材质和世界变换。</summary>
public sealed record Scene3DPart(MeshGeometry3D Geometry, Material? Material, Transform3D Transform);

/// <summary>完整场景内容的只读快照；空部件表示使用兜底地面。</summary>
public sealed record Scene3DSnapshot(
    IReadOnlyList<Scene3DPart> Parts,
    IReadOnlyList<Light> ModelLights)
{
    /// <summary>空场景快照。</summary>
    public static Scene3DSnapshot Empty { get; } = new([], []);
}

/// <summary>
/// 3D 场景内容共享服务。
/// 工作台与前台输出窗口共享同一份原子场景快照，各自创建可视对象。
/// </summary>
public sealed class Scene3DContentService
{
    private readonly Scene3DModelPackageService _modelPackages;

    /// <summary>当前场景快照，包含网格、原材质、节点变换和模型灯光。</summary>
    public Scene3DSnapshot CurrentScene { get; private set; } = Scene3DSnapshot.Empty;

    /// <summary>当前场景快照替换后触发。</summary>
    public event EventHandler? SceneChanged;

    /// <summary>创建服务；功能已启用且模型包已安装时加载默认场景。</summary>
    public Scene3DContentService(Scene3DModelPackageService modelPackages)
    {
        _modelPackages = modelPackages;
        if (!_modelPackages.IsReady) return;
        try
        {
            Apply(LoadDefaultParts(), [], allowEmpty: true);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"默认场景加载失败: {ex.Message}");
        }
    }

    /// <summary>
    /// 加载场景部件与灯光，但不发布到当前场景。
    /// 用于导入前统计三角面数、向用户确认是否简化，再调用 <see cref="Apply"/> 发布。
    /// </summary>
    /// <param name="path">模型文件路径（.wpfmesh / .obj / .gltf）。</param>
    /// <returns>加载得到的部件与模型灯光。</returns>
    /// <exception cref="ArgumentException">路径为空。</exception>
    /// <exception cref="NotSupportedException">文件格式不受支持。</exception>
    /// <exception cref="InvalidDataException">文件中没有可渲染的网格。</exception>
    public (IReadOnlyList<Scene3DPart> Parts, IReadOnlyList<Light> Lights) Load(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("模型文件路径不能为空。", nameof(path));

        return LoadFromPath(path);
    }

    /// <summary>
    /// 用给定的部件与灯光替换当前场景并发布变更。会冻结所有几何、材质与变换。
    /// </summary>
    /// <param name="parts">场景部件。</param>
    /// <param name="lights">模型自带灯光；为 null 时视为无灯光。</param>
    /// <param name="allowEmpty">是否允许空场景（默认场景加载时为 true）。</param>
    /// <exception cref="InvalidDataException"><paramref name="allowEmpty"/> 为 false 且没有可渲染网格。</exception>
    public void Apply(IReadOnlyList<Scene3DPart> parts, IReadOnlyList<Light>? lights = null, bool allowEmpty = false)
    {
        var snapshot = CreateSnapshot(parts, lights ?? [], allowEmpty);
        Publish(snapshot);
    }

    /// <summary>
    /// 从 .wpfmesh、.obj 或 .gltf 文件替换当前场景。
    /// </summary>
    /// <param name="path">模型文件路径。</param>
    /// <param name="simplify">是否在导入后按默认预算简化网格以优化性能。</param>
    /// <exception cref="ArgumentException">路径为空。</exception>
    /// <exception cref="NotSupportedException">文件格式不受支持。</exception>
    /// <exception cref="InvalidDataException">文件中没有可渲染的网格。</exception>
    public void Import(string path, bool simplify = false)
    {
        var (parts, lights) = Load(path);
        if (simplify)
            parts = MeshDecimator.SimplifyScene(parts, MeshDecimator.DefaultTargetTriangleBudget);
        Apply(parts, lights, allowEmpty: false);
    }

    /// <summary>恢复默认场景；功能未启用或模型包缺失时使用空场景。</summary>
    public void RestoreDefault()
    {
        if (!_modelPackages.IsReady)
        {
            Apply([], [], allowEmpty: true);
            return;
        }
        Apply(LoadDefaultParts(), [], allowEmpty: true);
    }

    private static IReadOnlyList<Scene3DPart> LoadDefaultParts()
    {
        var path = SceneMeshLoader.DefaultScenePath;
        return path == null ? [] : LoadFromPath(path).Parts;
    }

    private static (IReadOnlyList<Scene3DPart> Parts, IReadOnlyList<Light> Lights) LoadFromPath(string path)
    {
        if (Path.GetExtension(path).Equals(".gltf", StringComparison.OrdinalIgnoreCase))
        {
            var loaded = GltfParser.LoadScene(path);
            return (loaded.Parts, loaded.Lights);
        }

        var parts = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".wpfmesh" => SceneMeshLoader.LoadScene(path),
            ".obj" => ObjSceneLoader.Load(path),
            var extension => throw new NotSupportedException($"不支持的场景模型格式: {extension}")
        };
        return (parts, []);
    }

    private static Scene3DSnapshot CreateSnapshot(
        IEnumerable<Scene3DPart> parts,
        IEnumerable<Light> lights,
        bool allowEmpty)
    {
        var partSnapshot = parts
            .Where(part => part.Geometry.Positions.Count > 0 && part.Geometry.TriangleIndices.Count > 0)
            .ToList();
        if (!allowEmpty && partSnapshot.Count == 0)
            throw new InvalidDataException("模型文件中没有可渲染的三角网格。");

        foreach (var part in partSnapshot)
        {
            if (!part.Geometry.IsFrozen) part.Geometry.Freeze();
            if (part.Material is { IsFrozen: false } material) material.Freeze();
            if (!part.Transform.IsFrozen) part.Transform.Freeze();
        }

        var lightSnapshot = lights.ToList();
        foreach (var light in lightSnapshot)
            if (!light.IsFrozen) light.Freeze();

        return new Scene3DSnapshot(partSnapshot.AsReadOnly(), lightSnapshot.AsReadOnly());
    }

    private void Publish(Scene3DSnapshot scene)
    {
        CurrentScene = scene;

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.CheckAccess())
            SceneChanged?.Invoke(this, EventArgs.Empty);
        else
            dispatcher.BeginInvoke(DispatcherPriority.Normal,
                new Action(() => SceneChanged?.Invoke(this, EventArgs.Empty)));
    }
}
