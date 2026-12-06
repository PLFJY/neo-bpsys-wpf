using System.IO;
using System.Text.Json;
using System.Windows;
using neo_bpsys_wpf.Core;

namespace neo_bpsys_wpf.Services.Scene3D;

/// <summary>
/// 3D 场景天空贴图设置服务（Singleton）。
/// 工作台设置后广播 <see cref="Changed"/>，工作台预览与输出窗口同步更新背景。
/// 设置持久化到 {AppData}/Scene3D/sky.json。
/// </summary>
public class Scene3DSkyService
{
    private readonly object _gate = new();
    private string? _imagePath;

    /// <summary>初始化服务并加载已保存的天空贴图设置。</summary>
    public Scene3DSkyService()
    {
        _imagePath = Load();
    }

    /// <summary>当前天空贴图路径；为 <see langword="null"/> 表示未设置。</summary>
    public string? ImagePath
    {
        get { lock (_gate) return _imagePath; }
    }

    /// <summary>天空贴图设置变化（UI 线程）。</summary>
    public event EventHandler? Changed;

    /// <summary>设置或清除天空贴图并持久化、广播。</summary>
    /// <param name="path">图片路径；为 <see langword="null"/> 或空白时清除天空贴图。</param>
    public void SetImage(string? path)
    {
        var normalized = string.IsNullOrWhiteSpace(path) ? null : Path.GetFullPath(path);
        lock (_gate) _imagePath = normalized;
        Save();
        RunOnUi(() => Changed?.Invoke(this, EventArgs.Empty));
    }

    /// <summary>清除天空贴图，恢复纯色背景。</summary>
    public void Clear() => SetImage(null);

    private static string FilePath
    {
        get
        {
            var dir = Path.Combine(AppConstants.AppDataPath, "Scene3D");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "sky.json");
        }
    }

    private static string? Load()
    {
        try
        {
            var path = FilePath;
            if (!File.Exists(path)) return null;
            var stored = JsonSerializer.Deserialize<SkySettings>(File.ReadAllText(path));
            return string.IsNullOrWhiteSpace(stored?.ImagePath) ? null : stored.ImagePath;
        }
        catch
        {
            return null;
        }
    }

    private void Save()
    {
        try
        {
            SkySettings snapshot;
            lock (_gate) snapshot = new SkySettings { ImagePath = _imagePath };
            File.WriteAllText(FilePath, JsonSerializer.Serialize(snapshot, new JsonSerializerOptions
            {
                WriteIndented = true
            }));
        }
        catch
        {
            // 持久化失败不影响运行期显示。
        }
    }

    private static void RunOnUi(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.CheckAccess()) dispatcher.InvokeAsync(action);
        else action();
    }

    /// <summary>天空贴图持久化数据结构。</summary>
    private sealed class SkySettings
    {
        /// <summary>天空贴图路径。</summary>
        public string? ImagePath { get; set; }
    }
}
