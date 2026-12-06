using System.IO;
using System.Text.Json;
using System.Windows;
using neo_bpsys_wpf.Core;
using neo_bpsys_wpf.Core.Models.Scene3D;

namespace neo_bpsys_wpf.Services.Scene3D;

/// <summary>
/// 3D 场景灯光设置服务（Singleton）。
/// 工作台调节后广播 <see cref="Changed"/>，预览与输出窗口同步重建灯光。
/// 设置持久化到 {AppData}/Scene3D/lighting.json。
/// </summary>
public class Scene3DLightingService
{
    private readonly object _gate = new();
    private Scene3DLightingSettings _settings;
    private System.Windows.Threading.DispatcherTimer? _saveTimer;

    /// <summary>初始化服务并加载已保存的灯光设置。</summary>
    public Scene3DLightingService()
    {
        _settings = Load();
    }

    /// <summary>当前灯光设置（只读快照语义，修改请调用 <see cref="Update"/>）。</summary>
    public Scene3DLightingSettings Settings
    {
        get { lock (_gate) return _settings; }
    }

    /// <summary>灯光设置变化（UI 线程）。</summary>
    public event EventHandler? Changed;

    /// <summary>批量更新灯光设置并持久化、广播。</summary>
    /// <param name="settings">新的设置值。</param>
    public void Update(Scene3DLightingSettings settings)
    {
        lock (_gate) _settings = settings.Clone();
        ScheduleSave();
        RunOnUi(() => Changed?.Invoke(this, EventArgs.Empty));
    }

    /// <summary>恢复默认灯光。</summary>
    public void Reset() => Update(new Scene3DLightingSettings());

    private static string FilePath
    {
        get
        {
            var dir = Path.Combine(AppConstants.AppDataPath, "Scene3D");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "lighting.json");
        }
    }

    private static Scene3DLightingSettings Load()
    {
        try
        {
            var path = FilePath;
            if (!File.Exists(path)) return new Scene3DLightingSettings();
            return JsonSerializer.Deserialize<Scene3DLightingSettings>(File.ReadAllText(path))
                   ?? new Scene3DLightingSettings();
        }
        catch
        {
            return new Scene3DLightingSettings();
        }
    }

    /// <summary>拖动滑块时 400ms 内的多次修改合并为一次落盘。</summary>
    private void ScheduleSave()
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null || !dispatcher.CheckAccess())
        {
            Save();
            return;
        }

        if (_saveTimer == null)
        {
            _saveTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(400)
            };
            _saveTimer.Tick += (_, _) =>
            {
                _saveTimer!.Stop();
                Save();
            };
        }
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private void Save()
    {
        try
        {
            Scene3DLightingSettings snapshot;
            lock (_gate) snapshot = _settings.Clone();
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
}
