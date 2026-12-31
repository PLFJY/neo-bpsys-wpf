using System.IO;
using System.Text.Json;
using System.Windows;
using neo_bpsys_wpf.Core.Models.Scene3D;

namespace neo_bpsys_wpf.Services.Scene3D;

/// <summary>按当前场景保存并广播场景资源整体校准变换。</summary>
public sealed class Scene3DSceneTransformService
{
    private readonly Scene3DSceneConfigurations _configurations;
    private readonly object _gate = new();
    private Scene3DSceneTransformSettings _settings;
    private System.Windows.Threading.DispatcherTimer? _saveTimer;

    /// <summary>读取当前场景的根变换。</summary>
    /// <param name="configurations">场景配置存储。</param>
    public Scene3DSceneTransformService(Scene3DSceneConfigurations configurations)
    {
        _configurations = configurations;
        configurations.RegisterValidator("scene_transform.json", json => Validate(JsonSerializer.Deserialize<Scene3DSceneTransformSettings>(json)));
        _settings = Load();
        configurations.Flushing += (_, _) => { _saveTimer?.Stop(); Save(); };
        configurations.Reloading += (_, _) => { _saveTimer?.Stop(); lock (_gate) _settings = Load(); Changed?.Invoke(this, EventArgs.Empty); };
    }

    /// <summary>当前变换快照；请通过 <see cref="Update"/> 修改。</summary>
    public Scene3DSceneTransformSettings Settings { get { lock (_gate) return _settings.Clone(); } }

    /// <summary>根变换更改或场景配置切换时触发。</summary>
    public event EventHandler? Changed;

    /// <summary>校验、保存并广播场景根变换。</summary>
    /// <param name="settings">待保存的变换。</param>
    /// <exception cref="InvalidDataException">变换数值无效或超出允许范围。</exception>
    public void Update(Scene3DSceneTransformSettings settings)
    {
        Validate(settings);
        lock (_gate) _settings = settings.Clone();
        ScheduleSave();
        RunOnUi(() => Changed?.Invoke(this, EventArgs.Empty));
    }

    /// <summary>恢复场景资源默认位置、朝向及比例。</summary>
    public void Reset() => Update(new Scene3DSceneTransformSettings());

    private Scene3DSceneTransformSettings Load()
    {
        try
        {
            var path = _configurations.PathFor("scene_transform.json");
            if (!File.Exists(path)) return new Scene3DSceneTransformSettings();
            var settings = JsonSerializer.Deserialize<Scene3DSceneTransformSettings>(File.ReadAllText(path))
                ?? throw new InvalidDataException("Invalid scene transform configuration.");
            Validate(settings);
            return settings;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        { _configurations.ReadFailed("scene_transform.json", ex); return new Scene3DSceneTransformSettings(); }
    }

    private static void Validate(Scene3DSceneTransformSettings? settings)
    {
        if (settings == null || new[] { settings.X, settings.Y, settings.Z, settings.Pitch, settings.Yaw, settings.Roll, settings.Scale }.Any(value => !double.IsFinite(value)) ||
            Math.Abs(settings.X) > 100000 || Math.Abs(settings.Y) > 100000 || Math.Abs(settings.Z) > 100000 ||
            Math.Abs(settings.Pitch) > 36000 || Math.Abs(settings.Yaw) > 36000 || Math.Abs(settings.Roll) > 36000 || settings.Scale is <= 0 or > 10000)
            throw new InvalidDataException("Invalid scene transform values.");
    }

    private void ScheduleSave()
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null || !dispatcher.CheckAccess()) { Save(); return; }
        _saveTimer ??= new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _saveTimer.Tick -= OnSaveTimer;
        _saveTimer.Tick += OnSaveTimer;
        _saveTimer.Stop(); _saveTimer.Start();
    }

    private void OnSaveTimer(object? sender, EventArgs e) { _saveTimer?.Stop(); Save(); }
    private void Save()
    {
        try { _configurations.Write("scene_transform.json", JsonSerializer.Serialize(Settings)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { }
    }

    private static void RunOnUi(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.CheckAccess()) action();
        else dispatcher.BeginInvoke(action);
    }
}
