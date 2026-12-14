using System.IO;
using System.Text.Json;
using neo_bpsys_wpf.Core;

namespace neo_bpsys_wpf.Services.Scene3D;

/// <summary>三维天气类型。</summary>
public enum Scene3DWeatherKind
{
    /// <summary>无降水。</summary>
    Clear,
    /// <summary>雨。</summary>
    Rain,
    /// <summary>雪。</summary>
    Snow
}

/// <summary>可保存的天气参数。</summary>
public sealed record Scene3DWeatherPreset
{
    /// <summary>稳定标识。</summary>
    public string Id { get; init; } = "clear";
    /// <summary>自定义预设名称；内置预设由界面本地化。</summary>
    public string Name { get; init; } = "";
    /// <summary>用户主动绑定的天空配置；为空时切换天气不修改天空。</summary>
    public Scene3DSkyService.SkySettings? Sky { get; init; }
    /// <summary>天气类型。</summary>
    public Scene3DWeatherKind Kind { get; init; }
    /// <summary>降水强度，范围 0–1。</summary>
    public double Intensity { get; init; } = 0.6;
    /// <summary>降水速度，单位为场景单位每秒。</summary>
    public double FallSpeed { get; init; } = 8;
    /// <summary>X 方向风速。</summary>
    public double WindX { get; init; }
    /// <summary>Z 方向风速。</summary>
    public double WindZ { get; init; }
    /// <summary>天气层的环境光倍率。</summary>
    public double AmbientMultiplier { get; init; } = 1;
    /// <summary>天气雾密度，0 为无雾。</summary>
    public double FogDensity { get; init; }
}

/// <summary>可插值的天气层，不覆盖用户灯光设置。</summary>
public sealed record Scene3DWeatherLayer(double Rain, double Snow, double FallSpeed, double WindX,
    double WindZ, double AmbientMultiplier, double FogDensity);

/// <summary>供预览与输出按共同时间采样的天气切换状态。</summary>
public sealed record Scene3DWeatherTransition(Scene3DWeatherLayer From, Scene3DWeatherLayer To,
    long StartedAt, int DurationMs, uint Seed, double PhaseX, double PhaseY, double PhaseZ);

/// <summary>管理天气预设、持久化与同步的天气切换。</summary>
public sealed class Scene3DWeatherService
{
    private readonly Scene3DSceneConfigurations _configurations;
    private readonly Scene3DSkyService _sky;
    private const int TransitionDurationMs = 1500;
    private const uint WeatherSeed = 0x31574250;
    private static readonly Scene3DWeatherPreset[] BuiltIn =
    [
        new() { Id = "clear", Kind = Scene3DWeatherKind.Clear, AmbientMultiplier = 1 },
        new() { Id = "rain", Kind = Scene3DWeatherKind.Rain, Intensity = 0.65, FallSpeed = 14, WindX = 0.6, AmbientMultiplier = 0.75, FogDensity = 0.012 },
        new() { Id = "snow", Kind = Scene3DWeatherKind.Snow, Intensity = 0.65, FallSpeed = 2, WindX = 0.35, AmbientMultiplier = 0.9, FogDensity = 0.008 }
    ];
    private readonly List<Scene3DWeatherPreset> _custom = [];
    private Scene3DWeatherPreset _current = BuiltIn[0];
    private string? _matchingCurrentPresetId;
    private Scene3DWeatherTransition _transition = new(ToLayer(BuiltIn[0]), ToLayer(BuiltIn[0]),
        DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), TransitionDurationMs, WeatherSeed, 0, 0, 0);

    /// <summary>加载已保存的天气和自定义预设。</summary>
    /// <param name="configurations">场景配置存储。</param>
    /// <param name="sky">可选天气天空绑定的应用服务。</param>
    public Scene3DWeatherService(Scene3DSceneConfigurations configurations, Scene3DSkyService sky)
    {
        _configurations = configurations; _sky = sky;
        configurations.RegisterValidator("weather.json", json => ValidateStore(JsonSerializer.Deserialize<Store>(json)));
        Load(); UpdateCurrentPresetMatch();
        configurations.Flushing += (_, _) => Save();
        configurations.Reloading += (_, _) =>
        {
            _custom.Clear(); _current = BuiltIn[0];
            var layer = ToLayer(_current);
            _transition = new(layer, layer, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), TransitionDurationMs, WeatherSeed, 0, 0, 0);
            Load(); UpdateCurrentPresetMatch(); Changed?.Invoke(this, EventArgs.Empty);
        };
    }

    /// <summary>当前天气参数。</summary>
    public Scene3DWeatherPreset Current => _current;
    /// <summary>当前天气切换快照。</summary>
    public Scene3DWeatherTransition Transition => _transition;
    /// <summary>内置与自定义预设快照。</summary>
    public IReadOnlyList<Scene3DWeatherPreset> Presets => BuiltIn.Concat(_custom).ToArray();
    /// <summary>天气或预设变化。</summary>
    public event EventHandler? Changed;

    /// <summary>应用有效的天气参数并平滑切换。</summary>
    /// <param name="preset">目标天气。</param>
    /// <returns>参数有效时返回 true。</returns>
    public bool Apply(Scene3DWeatherPreset preset)
    {
        if (!IsValid(preset)) return false;
        if (_current == preset) { UpdateCurrentPresetMatch(); _sky.ApplyWeatherBinding(preset.Sky); return true; }
        _transition = TransitionTo(_transition, preset);
        _current = preset; UpdateCurrentPresetMatch();
        _sky.ApplyWeatherBinding(preset.Sky);
        Save();
        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    /// <summary>按稳定 ID 应用内置或自定义预设。</summary>
    /// <param name="id">预设标识。</param>
    /// <returns>找到并应用时返回 true。</returns>
    public bool ApplyPreset(string id)
    {
        var preset = BuiltIn.Concat(_custom).FirstOrDefault(item => item.Id == id);
        return preset != null && Apply(preset);
    }

    /// <summary>保存或复制自定义预设，并应用它。</summary>
    /// <param name="preset">预设参数及名称。</param>
    /// <param name="copy">是否始终创建新预设。</param>
    /// <returns>保存的预设；参数无效时为空。</returns>
    public Scene3DWeatherPreset? SavePreset(Scene3DWeatherPreset preset, bool copy)
    {
        if (!IsValid(preset) || string.IsNullOrWhiteSpace(preset.Name)) return null;
        var index = _custom.FindIndex(item => item.Id == preset.Id);
        var saved = preset with { Id = copy || index < 0 ? Guid.NewGuid().ToString("N") : preset.Id, Name = preset.Name.Trim() };
        if (copy || index < 0) _custom.Add(saved); else _custom[index] = saved;
        if (!Apply(saved)) return null;
        Save();
        Changed?.Invoke(this, EventArgs.Empty);
        return saved;
    }

    /// <summary>删除自定义预设；删除当前预设时切换晴天。</summary>
    /// <param name="id">预设标识。</param>
    /// <returns>删除成功时返回 true。</returns>
    public bool RemovePreset(string id)
    {
        if (_custom.RemoveAll(item => item.Id == id) == 0) return false;
        if (_current.Id == id) Apply(BuiltIn[0]);
        Save(); Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    internal bool IsCurrentPreset(string? id) => id != null && id == _matchingCurrentPresetId;
    private void UpdateCurrentPresetMatch()
    {
        var current = JsonSerializer.Serialize(_current);
        _matchingCurrentPresetId = BuiltIn.Concat(_custom).FirstOrDefault(preset => preset.Id == _current.Id &&
            JsonSerializer.Serialize(preset) == current)?.Id;
    }
    internal Store CaptureSettings() => new(_current, _custom.ToList());
    internal static IReadOnlyList<Scene3DWeatherPreset> BuiltInPresets => BuiltIn;
    internal static Scene3DWeatherTransition TransitionTo(Scene3DWeatherTransition current, Scene3DWeatherPreset preset)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var (x, y, z) = PhaseAt(current, now);
        return new(Sample(current, now), ToLayer(preset), now, TransitionDurationMs, WeatherSeed, x, y, z);
    }
    internal void ApplyDraftMemory(Store data)
    {
        ValidateStore(data);
        _transition = TransitionTo(_transition, data.Current);
        _current = data.Current;
        _custom.Clear(); _custom.AddRange(data.Presets); UpdateCurrentPresetMatch();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private static Scene3DWeatherLayer ToLayer(Scene3DWeatherPreset p) => new(
        p.Kind == Scene3DWeatherKind.Rain ? p.Intensity : 0,
        p.Kind == Scene3DWeatherKind.Snow ? p.Intensity : 0,
        p.FallSpeed, p.WindX, p.WindZ, p.AmbientMultiplier, p.FogDensity);

    private static Scene3DWeatherLayer Sample(Scene3DWeatherTransition t, long now)
    {
        var p = Math.Clamp((now - t.StartedAt) / (double)t.DurationMs, 0, 1);
        p = p * p * (3 - 2 * p);
        double Mix(double a, double b) => a + (b - a) * p;
        return new(Mix(t.From.Rain, t.To.Rain), Mix(t.From.Snow, t.To.Snow),
            Mix(t.From.FallSpeed, t.To.FallSpeed), Mix(t.From.WindX, t.To.WindX), Mix(t.From.WindZ, t.To.WindZ),
            Mix(t.From.AmbientMultiplier, t.To.AmbientMultiplier), Mix(t.From.FogDensity, t.To.FogDensity));
    }

    private static (double X, double Y, double Z) PhaseAt(Scene3DWeatherTransition t, long now)
    {
        var elapsed = Math.Max(0, (now - t.StartedAt) / 1000.0);
        var duration = t.DurationMs / 1000.0;
        var during = Math.Min(elapsed, duration);
        var p = during / duration;
        var smoothIntegral = duration * (p * p * p - 0.5 * p * p * p * p);
        double Integrate(double from, double to) => from * during + (to - from) * smoothIntegral + to * (elapsed - during);
        return (t.PhaseX + Integrate(t.From.WindX, t.To.WindX),
            t.PhaseY + Integrate(t.From.FallSpeed, t.To.FallSpeed),
            t.PhaseZ + Integrate(t.From.WindZ, t.To.WindZ));
    }

    internal static bool IsValid(Scene3DWeatherPreset? p) => p != null && Enum.IsDefined(p.Kind) &&
        double.IsFinite(p.Intensity) && p.Intensity is >= 0 and <= 1 &&
        double.IsFinite(p.FallSpeed) && p.FallSpeed is >= 0.1 and <= 40 &&
        double.IsFinite(p.WindX) && p.WindX is >= -20 and <= 20 &&
        double.IsFinite(p.WindZ) && p.WindZ is >= -20 and <= 20 &&
        double.IsFinite(p.AmbientMultiplier) && p.AmbientMultiplier is >= 0 and <= 2 &&
        double.IsFinite(p.FogDensity) && p.FogDensity is >= 0 and <= 0.1 && IsValidSky(p.Sky);
    private static bool IsValidSky(Scene3DSkyService.SkySettings? sky)
    {
        if (sky == null) return true;
        try { Scene3DSkyService.ValidateSettings(sky); return true; }
        catch (InvalidDataException) { return false; }
    }

    private string FilePath => _configurations.PathFor("weather.json");
    internal sealed record Store(Scene3DWeatherPreset Current, List<Scene3DWeatherPreset> Presets);
    private static void ValidateStore(Store? data)
    {
        if (data?.Presets == null || !IsValid(data.Current) || data.Presets.Any(p => !IsValid(p) ||
            string.IsNullOrWhiteSpace(p.Id) || string.IsNullOrWhiteSpace(p.Name) || BuiltIn.Any(b => b.Id == p.Id)) ||
            data.Presets.Select(p => p.Id).Distinct(StringComparer.Ordinal).Count() != data.Presets.Count)
            throw new InvalidDataException("Invalid weather configuration.");
    }
    private void Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return;
            var data = JsonSerializer.Deserialize<Store>(File.ReadAllText(FilePath)) ?? throw new InvalidDataException("Invalid weather configuration.");
            ValidateStore(data);
            _custom.AddRange(data.Presets.Where(p => IsValid(p) && !string.IsNullOrWhiteSpace(p.Id) &&
                !string.IsNullOrWhiteSpace(p.Name) && BuiltIn.All(b => b.Id != p.Id)).DistinctBy(p => p.Id));
            if (IsValid(data.Current)) _current = data.Current;
            var layer = ToLayer(_current);
            _transition = new(layer, layer, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), TransitionDurationMs, WeatherSeed, 0, 0, 0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        { _configurations.ReadFailed("weather.json", ex); System.Diagnostics.Debug.WriteLine($"天气设置读取失败: {ex.Message}"); }
    }
    private void Save()
    {
        try { _configurations.Write("weather.json", JsonSerializer.Serialize(new Store(_current, _custom))); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { System.Diagnostics.Debug.WriteLine($"天气设置保存失败: {ex.Message}"); }
    }
}
