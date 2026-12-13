using System.IO;
using neo_bpsys_wpf.Core;
using neo_bpsys_wpf.Core.Abstractions.Services;

namespace neo_bpsys_wpf.Services.Scene3D;

/// <summary>管理原始 GLB 场景文件的导入、持久化和默认场景恢复。</summary>
public sealed class Scene3DContentService
{
    private readonly ISettingsHostService _settings;
    private readonly SemaphoreSlim _gate = new(1, 1);
    /// <summary>当前场景显示名称；空值表示默认场景。</summary>
    public string? SceneName { get; private set; }
    /// <summary>启动恢复失败原因；保留原选择供用户重试。</summary>
    public string? RestoreError { get; private set; }
    /// <summary>场景选择改变后触发。</summary>
    public event EventHandler? SceneChanged;
    /// <summary>检查此前保存的托管场景，不解析网格。</summary>
    /// <param name="settings">配置服务。</param>
    public Scene3DContentService(ISettingsHostService settings)
    {
        _settings = settings;
        SceneName = settings.Settings.Scene3DSceneName;
        if (settings.Settings.Scene3DSceneFile is not { Length: > 0 } file) return;
        try
        {
            var path = GltfResourceManifest.GetResourcePath(Path.Combine(AppConstants.AppDataPath, "Scene3D", "Scenes"), file);
            using var document = GltfResourceManifest.ReadDocument(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        { RestoreError = ex.Message; }
    }
    /// <summary>导入 GLB 与相对依赖；保存成功后发布新选择。</summary>
    /// <param name="path">用户 GLB 文件。</param>
    /// <returns>导入任务。</returns>
    public async Task ImportAsync(string path)
    {
        await _gate.WaitAsync();
        try
        {
            var managed = await Scene3DModelFiles.ImportAsync(path, "Scenes", true);
            var root = Path.Combine(AppConstants.AppDataPath, "Scene3D", "Scenes");
            await SaveAsync(Path.GetRelativePath(root, managed).Replace('\\', '/'), Path.GetFileNameWithoutExtension(path));
        }
        finally { _gate.Release(); }
    }
    /// <summary>恢复程序化默认场景，不删除用户导入文件。</summary>
    /// <returns>保存任务。</returns>
    public async Task RestoreDefaultAsync()
    {
        await _gate.WaitAsync();
        try { await SaveAsync(null, null); }
        finally { _gate.Release(); }
    }
    private async Task SaveAsync(string? file, string? name)
    {
        var settings = _settings.Settings;
        var previous = (settings.Scene3DSceneFile, settings.Scene3DSceneName);
        settings.Scene3DSceneFile = file; settings.Scene3DSceneName = name;
        try { await _settings.SaveConfigCheckedAsync(); }
        catch { (settings.Scene3DSceneFile, settings.Scene3DSceneName) = previous; throw; }
        SceneName = name; RestoreError = null;
        SceneChanged?.Invoke(this, EventArgs.Empty);
    }
}
