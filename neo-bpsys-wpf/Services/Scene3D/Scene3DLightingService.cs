using System.IO;
using System.Text.Json;
using System.Windows;
using neo_bpsys_wpf.Core;
using neo_bpsys_wpf.Core.Models.Scene3D;

namespace neo_bpsys_wpf.Services.Scene3D;

/// <summary>
/// 3D 场景灯光设置服务（Singleton）。
/// 工作台调节后广播 <see cref="Changed"/>，预览与输出窗口同步重建灯光。
/// 设置由场景配置存储定位；原全局文件仅供版本 0 使用。
/// </summary>
public class Scene3DLightingService
{
    private readonly Scene3DSceneConfigurations _configurations;
    private readonly object _gate = new();
    private Scene3DLightingSettings _settings;
    private System.Windows.Threading.DispatcherTimer? _saveTimer;

    /// <summary>初始化服务并加载已保存的灯光设置。</summary>
    /// <param name="configurations">场景配置存储。</param>
    public Scene3DLightingService(Scene3DSceneConfigurations configurations)
    {
        _configurations = configurations;
        configurations.RegisterValidator("lighting.json", json =>
        {
            var value = JsonSerializer.Deserialize<Scene3DLightingSettings>(json) ?? throw new InvalidDataException("Invalid lighting configuration.");
            ValidateSettings(value);
        });
        _settings = Load();
        configurations.Flushing += (_, _) => { _saveTimer?.Stop(); Save(); };
        configurations.Reloading += (_, _) => { _saveTimer?.Stop(); lock (_gate) _settings = Load(); Changed?.Invoke(this, EventArgs.Empty); };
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
        ValidateSettings(settings);
        lock (_gate) _settings = settings.Clone();
        ScheduleSave();
        RunOnUi(() => Changed?.Invoke(this, EventArgs.Empty));
    }

    internal static void ValidateSettings(Scene3DLightingSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (new[] { settings.Ambient, settings.Key, settings.Fill, settings.Rim, settings.Spot }.Any(value => !double.IsFinite(value) || value < 0 || value > 100) ||
            !double.IsFinite(settings.Warmth) || settings.Warmth is < -1 or > 1)
            throw new InvalidDataException("Invalid lighting values.");
    }

    internal void ApplyDraftMemory(Scene3DLightingSettings settings)
    {
        _saveTimer?.Stop();
        lock (_gate) _settings = settings.Clone();
        RunOnUi(() => Changed?.Invoke(this, EventArgs.Empty));
    }

    /// <summary>恢复默认灯光。</summary>
    public void Reset() => Update(new Scene3DLightingSettings());

    private string FilePath => _configurations.PathFor("lighting.json");

    private Scene3DLightingSettings Load()
    {
        try
        {
            var path = FilePath;
            if (!File.Exists(path)) return new Scene3DLightingSettings();
            return JsonSerializer.Deserialize<Scene3DLightingSettings>(File.ReadAllText(path))
                   ?? new Scene3DLightingSettings();
        }
        catch (Exception ex)
        {
            _configurations.ReadFailed("lighting.json", ex);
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
            _configurations.Write("lighting.json", JsonSerializer.Serialize(snapshot, new JsonSerializerOptions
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
