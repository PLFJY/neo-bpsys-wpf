using System.IO;
using System.Text.Json;
using System.Windows.Media.Media3D;
using Microsoft.Extensions.DependencyInjection;
using neo_bpsys_wpf.Core;
using neo_bpsys_wpf.Core.Abstractions.Services;
using neo_bpsys_wpf.Core.Models.Scene3D;
using neo_bpsys_wpf.Helpers;
using neo_bpsys_wpf.Views.Windows;

namespace neo_bpsys_wpf.Services.Scene3D;

/// <summary>导演按钮的业务动作。</summary>
public enum DirectorActionType
{
    /// <summary>播放镜头。</summary>
    Shot,
    /// <summary>停止运镜。</summary>
    Stop,
    /// <summary>暂停自动运镜。</summary>
    PauseAutomatic,
    /// <summary>恢复自动运镜。</summary>
    ResumeAutomatic,
    /// <summary>重播角色入场。</summary>
    ReplayCharacter,
    /// <summary>应用天气预设。</summary>
    Weather,
    /// <summary>切换场景显示。</summary>
    ToggleScene,
    /// <summary>切换透明输出。</summary>
    ToggleBackground
}

/// <summary>导演控制台按钮配置。</summary>
public sealed class DirectorPanelButton
{
    /// <summary>按钮稳定标识。</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    /// <summary>按钮名称。</summary>
    public string Name { get; set; } = "";
    /// <summary>动作类型。</summary>
    public DirectorActionType ActionType { get; set; }
    /// <summary>动作目标的稳定标识。</summary>
    public string? TargetId { get; set; }
    /// <summary>Symbol 图标名。</summary>
    public string? Icon { get; set; }
    /// <summary>可选的强调色。</summary>
    public string? AccentColor { get; set; }
    /// <summary>复制按钮，可选择生成新的标识。</summary>
    /// <param name="newId">是否生成新标识。</param>
    /// <returns>独立副本。</returns>
    public DirectorPanelButton Clone(bool newId = false) => new()
    { Id = newId ? Guid.NewGuid().ToString("N") : Id, Name = Name, ActionType = ActionType, TargetId = TargetId, Icon = Icon, AccentColor = AccentColor };
}

/// <summary>一套独立导演按钮布局。</summary>
public sealed class DirectorPanelLayout
{
    /// <summary>布局稳定标识。</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    /// <summary>布局名称。</summary>
    public string Name { get; set; } = "";
    /// <summary>按钮网格列数。</summary>
    public int Columns { get; set; } = 3;
    /// <summary>按显示顺序排列的按钮。</summary>
    public List<DirectorPanelButton> Buttons { get; set; } = [];
    /// <summary>复制布局，可选择生成新的标识。</summary>
    /// <param name="newId">是否生成布局和按钮的新标识。</param>
    /// <returns>独立副本。</returns>
    public DirectorPanelLayout Clone(bool newId = false) => new()
    { Id = newId ? Guid.NewGuid().ToString("N") : Id, Name = Name, Columns = Columns, Buttons = Buttons.Select(b => b.Clone(newId)).ToList() };
}

/// <summary>独立导演控制台的布局、窗口生命周期和动作分发。</summary>
public sealed class Scene3DDirectorService
{
    private readonly IServiceProvider _services;
    private readonly Scene3DCameraService _camera;
    private readonly Scene3DCharacterService _characters;
    private readonly Scene3DGuideCameraService _guide;
    private readonly Scene3DWeatherService _weather;
    private readonly Scene3DWebStateService _web;
    private readonly ISettingsHostService _settings;
    private Scene3DDirectorWindow? _window;
    private PanelStore _store = new();
    private bool _storageWritable = true;

    /// <summary>创建共享导演控制台服务。</summary>
    public Scene3DDirectorService(IServiceProvider services, Scene3DCameraService camera, Scene3DCharacterService characters,
        Scene3DGuideCameraService guide, Scene3DWeatherService weather, Scene3DWebStateService web, ISettingsHostService settings)
    {
        _services = services; _camera = camera; _characters = characters; _guide = guide; _weather = weather; _web = web; _settings = settings;
        Load();
    }

    /// <summary>当前全部布局。</summary>
    public IReadOnlyList<DirectorPanelLayout> Layouts => _store.Layouts;
    /// <summary>当前布局的标识。</summary>
    public string ActiveLayoutId => _store.ActiveLayoutId;
    /// <summary>持久化的窗口位置及尺寸。</summary>
    public DirectorWindowBounds Bounds { get => _store.Bounds; set { _store.Bounds = value; if (_storageWritable) Save(_store); } }
    /// <summary>已保存布局无法读取时为 true；原文件保留到用户明确保存新布局。</summary>
    public bool HasLoadError => !_storageWritable;
    /// <summary>控制台布局变化。</summary>
    public event EventHandler? Changed;

    /// <summary>显示或激活现有非模态控制台。</summary>
    public void Show()
    {
        if (_window != null)
        {
            if (_window.WindowState == System.Windows.WindowState.Minimized) _window.WindowState = System.Windows.WindowState.Normal;
            _window.Activate(); return;
        }
        _window = _services.GetRequiredService<Scene3DDirectorWindow>();
        _window.Closed += (_, _) => _window = null;
        _window.Show();
    }

    /// <summary>保存一组布局草稿并切换当前布局。</summary>
    /// <param name="layouts">待保存布局。</param>
    /// <param name="activeId">当前布局 ID。</param>
    /// <returns>配置有效且已保存到内存时返回 true。</returns>
    public bool UpdateLayouts(IEnumerable<DirectorPanelLayout> layouts, string activeId)
    {
        var copy = layouts.Select(l => l.Clone()).ToList();
        if (copy.Count == 0 || copy.All(l => l.Id != activeId) || copy.Select(l => l.Id).Distinct().Count() != copy.Count ||
            copy.Any(l => string.IsNullOrWhiteSpace(l.Id) || string.IsNullOrWhiteSpace(l.Name) || l.Columns is < 2 or > 5 ||
                l.Buttons == null || l.Buttons.Select(b => b.Id).Distinct().Count() != l.Buttons.Count ||
                l.Buttons.Any(b => string.IsNullOrWhiteSpace(b.Id) || string.IsNullOrWhiteSpace(b.Name) || !Enum.IsDefined(b.ActionType)))) return false;
        var candidate = new PanelStore { Layouts = copy, ActiveLayoutId = activeId, Bounds = _store.Bounds };
        if (!Save(candidate)) return false;
        _store = candidate; _storageWritable = true; Changed?.Invoke(this, EventArgs.Empty); return true;
    }

    /// <summary>默认布局；不会修改已有按钮或镜头。</summary>
    /// <returns>新的默认布局。</returns>
    public DirectorPanelLayout CreateDefaultLayout() => new()
    {
        Name = Text("Scene3DDirectorDefault"), Columns = 3,
        Buttons = Enumerable.Range(0, 9).Select(i => new DirectorPanelButton
        { Name = Text($"Scene3DDirectorShot{i}"), ActionType = DirectorActionType.Shot, TargetId = $"director.builtin.{i}", Icon = "Camera24" }).ToList()
    };

    /// <summary>判断动作目标是否仍可用。</summary>
    /// <param name="button">按钮。</param>
    /// <returns>目标可用返回 true。</returns>
    public bool IsAvailable(DirectorPanelButton button) => button.ActionType switch
    {
        DirectorActionType.Shot => _camera.Shots.Any(s => s.Id == button.TargetId && _camera.CanPlayShotDirectly(s)),
        DirectorActionType.Weather => _weather.Presets.Any(p => p.Id == button.TargetId),
        DirectorActionType.ReplayCharacter => button.TargetId == "all" ? _characters.Slots.Any(CanReplaySlot)
            : int.TryParse(button.TargetId, out var index) && index is >= 0 and <= 4 && CanReplaySlot(_characters.GetSlot((Scene3DCharacterSlot)index)),
        _ => true
    };

    private static bool CanReplaySlot(Scene3DCharacterSlotState state) => state.IsLoaded && string.IsNullOrEmpty(state.Error) &&
        (state.ProjectionErrorGeneration != state.ModelGeneration || string.IsNullOrEmpty(state.ProjectionError)) &&
        (state.RenderStatusGeneration != state.ModelGeneration || state.FailedRenderClients == 0 || state.ReadyRenderClients > 0);
    private bool IsEntrancePlaying(Scene3DCharacterSlotState state)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        return CanReplaySlot(state) && state.EntranceStartedAt > 0 && now >= state.EntranceStartedAt &&
            now < state.EntranceStartedAt + _characters.EntranceSettings.DurationMs;
    }

    /// <summary>获取控制类按钮对应的实际启用状态。</summary>
    /// <param name="button">按钮。</param>
    /// <returns>动作当前生效时返回 true。</returns>
    public bool IsActionActive(DirectorPanelButton button) => button.ActionType switch
    {
        DirectorActionType.PauseAutomatic => _guide.IsUserTakenOver,
        DirectorActionType.ResumeAutomatic => _guide.CanAutoPlay,
        DirectorActionType.Weather => _weather.IsCurrentPreset(button.TargetId),
        DirectorActionType.ReplayCharacter => button.TargetId == "all" ? _characters.Slots.Any(IsEntrancePlaying)
            : int.TryParse(button.TargetId, out var index) && index is >= 0 and <= 4 && IsEntrancePlaying(_characters.GetSlot((Scene3DCharacterSlot)index)),
        DirectorActionType.ToggleScene => _web.SceneVisible,
        DirectorActionType.ToggleBackground => _settings.Settings.Scene3DTransparentBackground,
        _ => false
    };

    /// <summary>执行按钮动作，不持有独立播放状态。</summary>
    /// <param name="button">按钮。</param>
    public void Execute(DirectorPanelButton button)
    {
        if (!IsAvailable(button)) return;
        switch (button.ActionType)
        {
            case DirectorActionType.Shot:
                var shot = _camera.Shots.FirstOrDefault(s => s.Id == button.TargetId);
                if (shot != null) _camera.ActivateShot(shot, userInitiated: true);
                break;
            case DirectorActionType.Stop: _guide.SuspendAutomatic(); _camera.StopShot(); _camera.Pause(); break;
            case DirectorActionType.PauseAutomatic: _guide.SuspendAutomatic(); break;
            case DirectorActionType.ResumeAutomatic: _guide.ResumeAutomatic(); break;
            case DirectorActionType.ReplayCharacter:
                if (button.TargetId == "all") _characters.ReplayEntrance();
                else if (int.TryParse(button.TargetId, out var slot) && slot is >= 0 and <= 4) _characters.ReplayEntrance((Scene3DCharacterSlot)slot);
                break;
            case DirectorActionType.Weather: _weather.ApplyPreset(button.TargetId!); break;
            case DirectorActionType.ToggleScene: _web.SetSceneVisible(!_web.SceneVisible); break;
            case DirectorActionType.ToggleBackground:
                _settings.Settings.Scene3DTransparentBackground = !_settings.Settings.Scene3DTransparentBackground;
                _web.RefreshOutputSettings(); _ = _settings.SaveConfigAsync(); break;
        }
    }

    private static string Text(string key) => I18nHelper.GetLocalizedString(AppI18nDictionaries.Scene3D, key);
    private static string FilePath => Path.Combine(AppConstants.AppDataPath, "Scene3D", "director_panel.json");
    private void Load()
    {
        if (!File.Exists(FilePath))
        {
            CreateDefaultShots();
            var layout = CreateDefaultLayout(); _store.Layouts.Add(layout); _store.ActiveLayoutId = layout.Id; Save(_store); return;
        }
        try
        {
            var stored = JsonSerializer.Deserialize<PanelStore>(File.ReadAllText(FilePath));
            if (stored?.Bounds == null || stored.Layouts is not { Count: > 0 } ||
                stored.Layouts.Any(l => l == null || l.Buttons == null || l.Columns is < 2 or > 5 ||
                    string.IsNullOrWhiteSpace(l.Id) || string.IsNullOrWhiteSpace(l.Name) ||
                    l.Buttons.Any(b => b == null || string.IsNullOrWhiteSpace(b.Id) || string.IsNullOrWhiteSpace(b.Name) || !Enum.IsDefined(b.ActionType)) ||
                    l.Buttons.Select(b => b.Id).Distinct().Count() != l.Buttons.Count) ||
                stored.Layouts.Select(l => l.Id).Distinct().Count() != stored.Layouts.Count ||
                !stored.Layouts.Any(l => l.Id == stored.ActiveLayoutId))
            { _storageWritable = false; return; }
            _store = stored;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        { _storageWritable = false; System.Diagnostics.Debug.WriteLine($"导演控制台读取失败: {ex.Message}"); }
    }
    private static bool Save(PanelStore store)
    {
        var temporary = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(temporary, JsonSerializer.Serialize(store));
            File.Move(temporary, FilePath, true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        { System.Diagnostics.Debug.WriteLine($"导演控制台保存失败: {ex.Message}"); return false; }
        finally { try { if (File.Exists(temporary)) File.Delete(temporary); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }
    private sealed class PanelStore
    {
        public PanelStore() { }
        public List<DirectorPanelLayout> Layouts { get; set; } = [];
        public string ActiveLayoutId { get; set; } = "";
        public DirectorWindowBounds Bounds { get; set; } = new();
    }

    private void CreateDefaultShots() => _camera.AddShots(Scene3DDefaultDirectorPlan.CreateShots(_characters.Slots));

}

/// <summary>导演窗口的恢复位置与置顶状态。</summary>
public sealed class DirectorWindowBounds
{
    /// <summary>左边缘。</summary>
    public double? Left { get; set; }
    /// <summary>上边缘。</summary>
    public double? Top { get; set; }
    /// <summary>宽度。</summary>
    public double Width { get; set; } = 400;
    /// <summary>高度。</summary>
    public double Height { get; set; } = 480;
    /// <summary>是否置顶。</summary>
    public bool Topmost { get; set; }
}
