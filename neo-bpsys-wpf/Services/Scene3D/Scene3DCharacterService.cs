using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using neo_bpsys_wpf.Core;
using neo_bpsys_wpf.Helpers;
using neo_bpsys_wpf.Core.Abstractions.Services;
using neo_bpsys_wpf.Core.Enums;
using neo_bpsys_wpf.Core.Events;
using neo_bpsys_wpf.Core.Models;

namespace neo_bpsys_wpf.Services.Scene3D;

/// <summary>
/// 3D 场景角色槽位：4 名求生者 + 1 名监管者。
/// </summary>
public enum Scene3DCharacterSlot
{
    /// <summary>求生者 1 号位。</summary>
    Survivor1 = 0,
    /// <summary>求生者 2 号位。</summary>
    Survivor2 = 1,
    /// <summary>求生者 3 号位。</summary>
    Survivor3 = 2,
    /// <summary>求生者 4 号位。</summary>
    Survivor4 = 3,
    /// <summary>监管者位。</summary>
    Hunter = 4
}

/// <summary>角色入场时作用于槽位根节点的效果。</summary>
public enum Scene3DEntranceEffect
{
    /// <summary>带焦黑过渡和发光火星的倒放烧纸显现。</summary>
    BurnDissolve,
    /// <summary>从下方升起。</summary>
    Rise,
    /// <summary>逐渐显现。</summary>
    Fade,
    /// <summary>从小尺寸放大。</summary>
    Scale,
    /// <summary>直接显示。</summary>
    Direct
}

/// <summary>入场效果的缓动曲线。</summary>
public enum Scene3DEntranceEasing
{
    /// <summary>匀速。</summary>
    Linear,
    /// <summary>平滑的正弦缓入缓出。</summary>
    SineInOut,
    /// <summary>三次缓入缓出。</summary>
    CubicInOut
}

/// <summary>独立于角色骨骼动画的全局入场设置。</summary>
public sealed record Scene3DEntranceSettings
{
    /// <summary>入场效果。</summary>
    public Scene3DEntranceEffect Effect { get; init; } = Scene3DEntranceEffect.BurnDissolve;
    /// <summary>入场时长，单位毫秒。</summary>
    public int DurationMs { get; init; } = 2000;
    /// <summary>入场缓动。</summary>
    public Scene3DEntranceEasing Easing { get; init; } = Scene3DEntranceEasing.Linear;
    /// <summary>是否播放所选的入场骨骼动画；不影响待机动画。</summary>
    public bool PlayCharacterAnimation { get; init; } = true;
}

/// <summary>
/// 单个角色槽位的当前状态（模型快照与场景变换）。
/// </summary>
public sealed class Scene3DCharacterSlotState
{
    internal Scene3DCharacterSlotState(
        Scene3DCharacterSlot slot,
        string displayName,
        double offsetX,
        double offsetY,
        double offsetZ,
        double yaw,
        double scale)
    {
        Slot = slot;
        DisplayName = displayName;
        OffsetX = offsetX;
        OffsetY = offsetY;
        OffsetZ = offsetZ;
        Yaw = yaw;
        Scale = scale;
    }

    /// <summary>槽位标识。</summary>
    public Scene3DCharacterSlot Slot { get; }

    /// <summary>槽位显示名（求生者 1 / 监管者）。</summary>
    public string DisplayName { get; }

    /// <summary>当前绑定的角色条目；手动导入或清空时为 <see langword="null"/>。</summary>
    public CharacterModelCatalog.CharacterEntry? Entry { get; internal set; }

    /// <summary>当前展示的角色名（职业名优先，其次中文名或文件名）。</summary>
    public string ModelName { get; internal set; } = "";

    /// <summary>由 Three.js 直接加载的托管模型文件；空值表示没有模型。</summary>
    public string? ModelPath { get; internal set; }

    /// <summary>角色模型切换世代，用于丢弃过期的异步导入。</summary>
    internal long ModelGeneration { get; set; }
    internal long ImportGeneration { get; set; }
    internal bool AnimationMetadataReady { get; set; } = true;
    internal long ProjectionErrorGeneration { get; set; } = -1;
    internal string ProjectionError { get; set; } = "";
    internal long RenderStatusGeneration { get; set; } = -1;
    internal int FailedRenderClients { get; set; }
    internal int ReadyRenderClients { get; set; }
    internal string? RenderStatusSession { get; set; }
    internal long RenderStatusSequence { get; set; }

    /// <summary>模型动画片段索引；默认播放模型的第一个片段。</summary>
    public int AnimationClipIndex { get; internal set; }

    /// <summary>入场骨骼动画索引；-1 表示不单独播放入场片段。</summary>
    public int EntranceClipIndex { get; internal set; } = -1;

    /// <summary>模型中的动画片段名称，顺序与 glTF 动画索引一致。</summary>
    public IReadOnlyList<string> AnimationClips { get; internal set; } = Array.Empty<string>();

    /// <summary>动画播放起点，采用 UTC Unix 毫秒。</summary>
    public long AnimationStartedAt { get; internal set; }

    /// <summary>入场动效起点，采用 UTC Unix 毫秒，独立于待机动画。</summary>
    public long EntranceStartedAt { get; internal set; }

    /// <summary>真实选角或主动重播的稳定事件标识；空值表示初始化或未触发。</summary>
    public string? EntranceEventId { get; internal set; }

    /// <summary>最近一次加载失败的原因；加载成功或清空后为空。</summary>
    public string Error { get; internal set; } = "";

    /// <summary>该槽位是否已放置角色。</summary>
    public bool IsLoaded => ModelPath != null;

    /// <summary>场景内水平偏移。</summary>
    public double OffsetX { get; internal set; }

    /// <summary>场景内高度偏移。</summary>
    public double OffsetY { get; internal set; }

    /// <summary>场景内前后偏移。</summary>
    public double OffsetZ { get; internal set; }

    /// <summary>绕 Y 轴旋转角度（度）。</summary>
    public double Yaw { get; internal set; }

    /// <summary>模型自身的朝向修正角（度）：部分模型导出时面朝 +Z，需要额外翻转才能面向镜头。</summary>
    public double ModelYawOffset { get; internal set; }

    /// <summary>模型缩放。</summary>
    public double Scale { get; internal set; }

    /// <summary>已应用角色专属比例修正后的尺度乘数。</summary>
    internal double ModelScaleMultiplier { get; set; } = 1;
}

/// <summary>
/// 3D 场景角色阵容共享服务。
/// 工作台与前台输出窗口共享同一份 5 槽位（4 求生 + 1 监管）状态：
/// BP 选择角色时自动加载对应 GLTF，手动选择可临时覆盖，下一次 BP 选择仍会更新。
/// </summary>
public sealed class Scene3DCharacterService : IDisposable
{
    private const int SurvivorSlotCount = 4;

    private readonly Scene3DSceneConfigurations _configurations;
    private readonly ISharedDataService _sharedData;
    private readonly CharacterModelCatalog _catalog;
    private readonly ISettingsHostService _settings;
    private readonly CharacterSelectionService _selection;
    private readonly Dictionary<Scene3DCharacterSlot, Scene3DCharacterSlotState> _slots = new();
    private DispatcherTimer? _calibrationSaveTimer;
    private Game? _subscribedGame;
    private readonly HashSet<Player> _subscribedPlayers = new();
    private Dictionary<string, ClipSelection> _clipSelections = new(StringComparer.Ordinal);
    private bool _autoFollowBp = true;
    private bool _isCalibrating;
    private bool _followSuspendedByCalibration;
    private bool _disposed;
    private readonly HashSet<string> _readyEntranceEvents = new(StringComparer.Ordinal);

    /// <summary>创建角色阵容服务并立即同步当前 BP 已选角色。</summary>
    /// <param name="sharedData">共享对局数据（全局 BP 选择来源）。</param>
    /// <param name="catalog">角色资源清单。</param>
    /// <param name="settings">功能开关配置。</param>
    /// <param name="selection">角色选择业务服务。</param>
    /// <param name="configurations">场景配置存储。</param>
    public Scene3DCharacterService(ISharedDataService sharedData, CharacterModelCatalog catalog, ISettingsHostService settings, CharacterSelectionService selection, Scene3DSceneConfigurations configurations)
    {
        _configurations = configurations;
        configurations.RegisterValidator("character_calibration.json", json =>
        {
            var values = JsonSerializer.Deserialize<Dictionary<string, SlotCalibration>>(json) ?? throw new InvalidDataException("Invalid slot calibration.");
            if (values.Any(pair => !Enum.TryParse<Scene3DCharacterSlot>(pair.Key, out var slot) || !Enum.IsDefined(slot) ||
                pair.Value == null || !double.IsFinite(pair.Value.X) || !double.IsFinite(pair.Value.Y) || !double.IsFinite(pair.Value.Z) ||
                !double.IsFinite(pair.Value.Yaw) || !double.IsFinite(pair.Value.Scale) || pair.Value.Scale <= 0))
                throw new InvalidDataException("Invalid slot transform.");
        });
        configurations.RegisterValidator("entrance.json", json =>
        {
            var value = JsonSerializer.Deserialize<Scene3DEntranceSettings>(json);
            if (value == null || !Enum.IsDefined(value.Effect) || !Enum.IsDefined(value.Easing) || value.DurationMs is < 100 or > 30000)
                throw new InvalidDataException("Invalid entrance settings.");
        });
        configurations.RegisterValidator("character_animations.json", json =>
        {
            var values = JsonSerializer.Deserialize<Dictionary<string, ClipSelection>>(json);
            if (values == null || values.Values.Any(value => value == null)) throw new InvalidDataException("Invalid animation selections.");
        });
        configurations.Flushing += FlushSceneConfiguration;
        configurations.Reloading += ReloadSceneConfiguration;
        _sharedData = sharedData;
        _catalog = catalog;
        _settings = settings;
        _selection = selection;

        foreach (var slot in Enum.GetValues<Scene3DCharacterSlot>())
            _slots[slot] = CreateDefault(slot);

        Slots = _slots.Values.OrderBy(state => (int)state.Slot).ToList().AsReadOnly();

        _sharedData.CurrentGameChanged += OnCurrentGameChanged;
        _subscribedGame = _sharedData.CurrentGame;
        SubscribeGamePlayers(_subscribedGame);
        _selection.PickChanged += OnCharacterSelected;

        LoadCalibration();
        LoadEntranceSettings();
        LoadClipSelections();
        RefreshFromBp();
    }

    /// <summary>5 个角色槽位（按求生者 1-4、监管者顺序）。</summary>
    public IReadOnlyList<Scene3DCharacterSlotState> Slots { get; }

    /// <summary>某个槽位的模型内容被替换后触发。</summary>
    public event EventHandler<Scene3DCharacterSlot>? SlotModelChanged;

    internal event EventHandler<Scene3DCharacterSlot>? SlotProjectionStatusChanged;

    internal void SetProjectionError(Scene3DCharacterSlot slot, long generation, string error)
    {
        var state = GetSlot(slot);
        if (state.ModelGeneration != generation) return;
        if (state.ProjectionErrorGeneration == generation && state.ProjectionError == error) return;
        state.ProjectionErrorGeneration = generation;
        state.ProjectionError = error;
        SlotProjectionStatusChanged?.Invoke(this, slot);
    }

    internal void SetRenderStatus(Scene3DCharacterSlot slot, long generation, int ready, int failed, string session, long sequence)
    {
        var state = GetSlot(slot);
        if (state.ModelGeneration != generation || ready < 0 || failed < 0 || sequence <= 0 ||
            state.RenderStatusSession == session && sequence <= state.RenderStatusSequence) return;
        state.RenderStatusSession = session; state.RenderStatusSequence = sequence;
        if (state.RenderStatusGeneration == generation && state.FailedRenderClients == failed && state.ReadyRenderClients == ready) return;
        state.RenderStatusGeneration = generation; state.ReadyRenderClients = ready; state.FailedRenderClients = failed;
        SlotProjectionStatusChanged?.Invoke(this, slot);
    }

    /// <summary>业务层提交了新的非空角色或替换角色时触发；模型加载和状态恢复不会触发。</summary>
    public event EventHandler<Scene3DCharacterSlot>? BpCharacterPicked;
    /// <summary>共享对局更换且阵容同步完成；不是选角事件。</summary>
    public event EventHandler? CurrentLineupGameChanged;

    /// <summary>任一槽位的场景变换被修改后触发。</summary>
    public event EventHandler? SlotTransformsChanged;

    /// <summary>当前入场效果设置。</summary>
    public Scene3DEntranceSettings EntranceSettings { get; private set; } = new();

    /// <summary>更新并保存入场效果设置；无效的枚举值或时长不生效。</summary>
    /// <param name="settings">新的设置。</param>
    public void SetEntranceSettings(Scene3DEntranceSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!Enum.IsDefined(settings.Effect) || !Enum.IsDefined(settings.Easing) ||
            settings.DurationMs is < 100 or > 30000 || settings == EntranceSettings) return;
        EntranceSettings = settings;
        try
        {
            _configurations.Write("entrance.json", JsonSerializer.Serialize(settings));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"入场设置保存失败: {ex.Message}");
        }
        RunOnUi(() => SlotTransformsChanged?.Invoke(this, EventArgs.Empty));
    }

    private string EntranceSettingsPath => _configurations.PathFor("entrance.json");

    private void LoadEntranceSettings()
    {
        try
        {
            if (!File.Exists(EntranceSettingsPath)) return;
            var settings = JsonSerializer.Deserialize<Scene3DEntranceSettings>(File.ReadAllText(EntranceSettingsPath));
            if (settings != null && Enum.IsDefined(settings.Effect) && Enum.IsDefined(settings.Easing) &&
                settings.DurationMs is >= 100 and <= 30000) EntranceSettings = settings;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _configurations.ReadFailed("entrance.json", ex);
            Debug.WriteLine($"入场设置读取失败: {ex.Message}");
        }
    }

    /// <summary>是否跟随 BP 自动加载角色；关闭后仅保留手动选择。</summary>
    public bool AutoFollowBp
    {
        get => _autoFollowBp;
        set
        {
            if (_autoFollowBp == value) return;
            _autoFollowBp = value;
            if (value)
            {
                // 即使 BP 角色与现有模型相同，也必须使先前的手动异步导入失效。
                InvalidatePendingImports();
                RefreshFromBp();
            }
        }
    }

    /// <summary>获取指定槽位的当前状态。</summary>
    /// <param name="slot">槽位。</param>
    /// <returns>槽位状态。</returns>
    public Scene3DCharacterSlotState GetSlot(Scene3DCharacterSlot slot) => _slots[slot];

    /// <summary>
    /// 为指定槽位设置角色；传入 <see langword="null"/> 表示清空该槽位。
    /// </summary>
    /// <param name="slot">目标槽位。</param>
    /// <param name="entry">角色条目。</param>
    public void SetCharacter(Scene3DCharacterSlot slot, CharacterModelCatalog.CharacterEntry? entry)
        => SetCharacter(slot, entry, animateEntrance: false);

    private void SetCharacter(Scene3DCharacterSlot slot, CharacterModelCatalog.CharacterEntry? entry, bool animateEntrance)
    {
        var state = _slots[slot];
        state.ImportGeneration++;
        state.ModelScaleMultiplier = entry == null ? 1 : _catalog.CalibrationFor(entry.CharacterId).ModelScaleMultiplier;
        if (entry == null)
        {
            ClearSlot(slot);
            return;
        }

        if (state.Entry != null &&
            string.Equals(state.Entry.CacheKey, entry.CacheKey, StringComparison.OrdinalIgnoreCase) &&
            state.IsLoaded)
        {
            return;
        }

        var path = entry.ModelPath;
        if (!entry.IsDownloaded || !File.Exists(path))
        {
            state.ModelGeneration++;
            state.EntranceStartedAt = 0; state.EntranceEventId = null;
            state.AnimationClips = Array.Empty<string>();
            state.AnimationClipIndex = 0;
            state.EntranceClipIndex = -1;
            state.Entry = entry;
            state.ModelName = entry.DisplayName;
            state.ModelPath = null;
            state.ModelYawOffset = 0;
            state.Error = I18nHelper.GetLocalizedString(AppI18nDictionaries.Scene3D, "Scene3DModelMissing");
            RaiseModelChanged(slot);
            return;
        }

        state.ModelGeneration++;
        state.AnimationClips = Array.Empty<string>();
        state.AnimationClipIndex = 0;
        state.EntranceClipIndex = -1;
        state.AnimationStartedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        state.EntranceStartedAt = 0; state.EntranceEventId = animateEntrance ? Guid.NewGuid().ToString("N") : null;
        state.Entry = entry;
        state.ModelPath = path;
        state.ModelName = entry.DisplayName;
        state.ModelYawOffset = _catalog.CalibrationFor(entry.CharacterId).ModelYawOffset;
        state.Error = "";
        BeginLoadAnimationClips(state);
        RaiseModelChanged(slot);
    }

    /// <summary>托管用户选择的 glTF / GLB 及依赖并填充指定槽位。</summary>
    /// <param name="slot">目标槽位。</param>
    /// <param name="path">源文件路径。</param>
    /// <returns>导入任务。</returns>
    public async Task ImportModelAsync(Scene3DCharacterSlot slot, string path)
    {
        var generation = ++_slots[slot].ImportGeneration;
        var managed = await Scene3DModelFiles.ImportAsync(path, "ImportedCharacters", false);
        var state = _slots[slot];
        if (_disposed || generation != state.ImportGeneration) return;
        state.ModelGeneration++;
        state.AnimationClips = Array.Empty<string>();
        state.AnimationClipIndex = 0;
        state.EntranceClipIndex = -1;
        state.AnimationStartedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        state.EntranceStartedAt = 0; state.EntranceEventId = null;
        state.Entry = null;
        state.ModelScaleMultiplier = 1;
        state.ModelPath = managed;
        state.ModelName = Path.GetFileNameWithoutExtension(path);
        state.ModelYawOffset = 0;
        state.Error = "";
        BeginLoadAnimationClips(state);
        RaiseModelChanged(slot);
    }

    /// <summary>清空指定槽位。</summary>
    /// <param name="slot">目标槽位。</param>
    public void ClearSlot(Scene3DCharacterSlot slot)
    {
        var state = _slots[slot];
        state.ImportGeneration++;
        if (state.Entry == null && state.ModelPath == null && state.ModelName.Length == 0 && state.Error.Length == 0)
            return;
        state.ModelGeneration++;
        state.Entry = null;
        state.ModelScaleMultiplier = 1;
        state.ModelName = "";
        state.ModelPath = null;
        state.EntranceStartedAt = 0; state.EntranceEventId = null;
        state.Error = "";
        state.AnimationClips = Array.Empty<string>();
        state.AnimationClipIndex = 0;
        state.EntranceClipIndex = -1;
        RaiseModelChanged(slot);
    }

    /// <summary>为指定槽位的当前模型设置待机及入场动画片段。</summary>
    /// <param name="slot">目标槽位。</param>
    /// <param name="idleIndex">待机片段索引。</param>
    /// <param name="entranceIndex">入场片段索引；-1 表示不播放独立入场片段。</param>
    public void SetAnimationClips(Scene3DCharacterSlot slot, int idleIndex, int entranceIndex)
    {
        var state = _slots[slot];
        if (state.ModelPath == null || idleIndex < 0 || idleIndex >= state.AnimationClips.Count ||
            entranceIndex < -1 || entranceIndex >= state.AnimationClips.Count) return;
        state.AnimationClipIndex = idleIndex;
        state.EntranceClipIndex = entranceIndex;
        _clipSelections[ClipSelectionKey(state)] = new ClipSelection(idleIndex, entranceIndex,
            state.AnimationClips[idleIndex], entranceIndex >= 0 ? state.AnimationClips[entranceIndex] : null);
        try
        {
            _configurations.Write("character_animations.json", JsonSerializer.Serialize(_clipSelections));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { Debug.WriteLine($"角色动画设置保存失败: {ex.Message}"); }
        RaiseModelChanged(slot);
    }

    internal sealed record ClipSelection(int IdleIndex, int EntranceIndex, string? IdleName, string? EntranceName);
    internal Dictionary<string, ClipSelection> CaptureClipSelections() => new(_clipSelections, StringComparer.Ordinal);
    internal void ApplyAnimationDraftMemory(Scene3DEntranceSettings? entrance, Dictionary<string, ClipSelection>? selections)
    {
        if (entrance != null) EntranceSettings = entrance;
        if (selections != null)
        {
            _clipSelections = new(selections, StringComparer.Ordinal);
            foreach (var state in Slots)
                if (selections.TryGetValue(ClipSelectionKey(state), out var selection))
                {
                    state.AnimationClipIndex = ResolveClip(state.AnimationClips, selection.IdleName, selection.IdleIndex, 0);
                    state.EntranceClipIndex = ResolveClip(state.AnimationClips, selection.EntranceName, selection.EntranceIndex, -1);
                    RaiseModelChanged(state.Slot);
                }
        }
        SlotTransformsChanged?.Invoke(this, EventArgs.Empty);
    }
    private string ClipSelectionsPath => _configurations.PathFor("character_animations.json");
    internal static string ClipSelectionKey(Scene3DCharacterSlotState state) => state.Entry is { } entry
        ? $"{state.Slot}|{entry.Camp}|{entry.CharacterId}" : $"{state.Slot}|import|{state.ModelPath}";

    private void LoadClipSelections()
    {
        try
        {
            if (File.Exists(ClipSelectionsPath))
                _clipSelections = JsonSerializer.Deserialize<Dictionary<string, ClipSelection>>(File.ReadAllText(ClipSelectionsPath))
                    ?? new Dictionary<string, ClipSelection>(StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        { _configurations.ReadFailed("character_animations.json", ex); Debug.WriteLine($"角色动画设置读取失败: {ex.Message}"); }
    }

    private void BeginLoadAnimationClips(Scene3DCharacterSlotState state)
    {
        state.AnimationClips = Array.Empty<string>();
        state.AnimationClipIndex = 0;
        state.EntranceClipIndex = -1;
        state.AnimationMetadataReady = state.ModelPath == null;
        if (state.ModelPath == null) return;
        _ = LoadAnimationClipsAsync(state.Slot, state.ModelPath, state.ModelGeneration);
    }

    private async Task LoadAnimationClipsAsync(Scene3DCharacterSlot slot, string path, long generation)
    {
        try
        {
            var names = await Task.Run(() =>
            {
                using var document = GltfResourceManifest.ReadDocument(path);
                if (!document.RootElement.TryGetProperty("animations", out var animations) ||
                    animations.ValueKind != JsonValueKind.Array) return Array.Empty<string>();
                return animations.EnumerateArray().Select(item =>
                    item.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String
                        ? name.GetString() ?? "" : "").ToArray();
            });
            RunOnUi(() =>
            {
                var state = _slots[slot];
                if (_disposed || state.ModelGeneration != generation || state.ModelPath != path) return;
                state.AnimationMetadataReady = true;
                state.AnimationClips = names;
                if (_clipSelections.TryGetValue(ClipSelectionKey(state), out var saved))
                {
                    state.AnimationClipIndex = ResolveClip(names, saved.IdleName, saved.IdleIndex, 0);
                    state.EntranceClipIndex = ResolveClip(names, saved.EntranceName, saved.EntranceIndex, -1);
                }
                RaiseModelChanged(slot);
                if (state.EntranceEventId is { } id && _readyEntranceEvents.Contains(id)) StartReadyEntrance(id);
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or KeyNotFoundException)
        {
            Debug.WriteLine($"读取角色动画失败: {ex.Message}");
            RunOnUi(() =>
            {
                var state = _slots[slot];
                if (_disposed || state.ModelGeneration != generation || state.ModelPath != path) return;
                state.AnimationMetadataReady = true;
                RaiseModelChanged(slot);
                if (state.EntranceEventId is { } id && _readyEntranceEvents.Contains(id)) StartReadyEntrance(id);
            });
        }
    }

    internal static int ResolveClip(IReadOnlyList<string> names, string? name, int index, int defaultIndex)
    {
        if (name == null) return defaultIndex;
        if (index >= 0 && index < names.Count && names[index] == name) return index;
        if (name.Length == 0) return defaultIndex;
        var matches = names.Select((value, position) => (value, position)).Where(item => item.value == name).ToArray();
        return matches.Length == 1 ? matches[0].position : defaultIndex;
    }

    /// <summary>重播角色入场动效，保持待机动画的时间连续。</summary>
    public void ReplayEntrance()
    {
        var id = Guid.NewGuid().ToString("N");
        foreach (var state in _slots.Values.Where(state => state.IsLoaded)) { state.EntranceStartedAt = 0; state.EntranceEventId = id; }
        RunOnUi(() => SlotTransformsChanged?.Invoke(this, EventArgs.Empty));
    }

    /// <summary>重播指定槽位的入场动效。</summary>
    /// <param name="slot">目标槽位。</param>
    public void ReplayEntrance(Scene3DCharacterSlot slot)
    {
        var state = _slots[slot];
        if (!state.IsLoaded) return;
        state.EntranceStartedAt = 0; state.EntranceEventId = Guid.NewGuid().ToString("N");
        RunOnUi(() => SlotTransformsChanged?.Invoke(this, EventArgs.Empty));
    }

    internal void StartReadyEntrance(string eventId)
    {
        var states = _slots.Values.Where(state => state.EntranceEventId == eventId && state.EntranceStartedAt == 0 && state.IsLoaded).ToArray();
        _readyEntranceEvents.RemoveWhere(id => !_slots.Values.Any(state => state.EntranceEventId == id && state.EntranceStartedAt == 0));
        if (states.Length == 0) return;
        _readyEntranceEvents.Add(eventId);
        if (states.Any(state => !state.AnimationMetadataReady)) return;
        _readyEntranceEvents.Remove(eventId);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 150;
        foreach (var state in states) state.EntranceStartedAt = now;
        SlotTransformsChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>清空全部槽位。</summary>
    public void ClearAll()
    {
        foreach (var slot in _slots.Keys) ClearSlot(slot);
    }

    /// <summary>
    /// 更新槽位在场景中的变换。
    /// </summary>
    /// <param name="slot">目标槽位。</param>
    /// <param name="offsetX">水平偏移。</param>
    /// <param name="offsetY">高度偏移。</param>
    /// <param name="offsetZ">前后偏移。</param>
    /// <param name="yaw">绕 Y 轴旋转角度（度）。</param>
    /// <param name="scale">缩放。</param>
    public void SetTransform(
        Scene3DCharacterSlot slot,
        double offsetX,
        double offsetY,
        double offsetZ,
        double yaw,
        double scale)
    {
        if (!double.IsFinite(offsetX) || !double.IsFinite(offsetY) || !double.IsFinite(offsetZ) ||
            !double.IsFinite(yaw) || !double.IsFinite(scale) || scale <= 0)
        {
            return;
        }

        var state = _slots[slot];
        state.OffsetX = offsetX;
        state.OffsetY = offsetY;
        state.OffsetZ = offsetZ;
        state.Yaw = yaw;
        state.Scale = scale;
        ScheduleCalibrationSave();
        RunOnUi(() => SlotTransformsChanged?.Invoke(this, EventArgs.Empty));
    }

    /// <summary>把指定槽位恢复为默认站位。</summary>
    /// <param name="slot">目标槽位。</param>
    public void ResetTransform(Scene3DCharacterSlot slot)
    {
        var defaults = CreateDefault(slot);
        SetTransform(slot, defaults.OffsetX, defaults.OffsetY, defaults.OffsetZ, defaults.Yaw, defaults.Scale);
    }

    // ============ 人物校准 ============

    /// <summary>是否处于人物位置校准模式（替换场景模型后进入）。</summary>
    public bool IsCalibrating => _isCalibrating;

    /// <summary>校准状态变化（进入 / 完成 / 重新开始）。</summary>
    public event EventHandler? CalibrationStateChanged;

    /// <summary>
    /// 进入人物校准：清空为 4 名幸运儿 + 1 名厂长并暂停 BP 自动跟随，
    /// 由用户手动调整每个槽位的位置 / 旋转 / 缩放。
    /// </summary>
    public void BeginCalibration()
    {
        if (!_isCalibrating)
        {
            _followSuspendedByCalibration = _autoFollowBp;
            _autoFollowBp = false;
        }

        _isCalibrating = true;

        var survivor = FindEntryByRoleDir("xingyuner");
        var hunter = FindEntryByRoleDir("changzhang");
        for (var index = 0; index < SurvivorSlotCount; index++)
        {
            var slot = (Scene3DCharacterSlot)index;
            ResetTransform(slot);
            SetCharacter(slot, survivor);
        }

        ResetTransform(Scene3DCharacterSlot.Hunter);
        SetCharacter(Scene3DCharacterSlot.Hunter, hunter);

        SaveCalibration();
        RunOnUi(() => CalibrationStateChanged?.Invoke(this, EventArgs.Empty));
    }

    /// <summary>完成校准：保存当前人物位置，并恢复校准前的 BP 自动跟随设置。</summary>
    public void FinishCalibration()
    {
        if (!_isCalibrating) return;

        _isCalibrating = false;
        SaveCalibration();
        _autoFollowBp = _followSuspendedByCalibration;
        if (_autoFollowBp)
        {
            InvalidatePendingImports();
            RefreshFromBp();
        }
        RunOnUi(() => CalibrationStateChanged?.Invoke(this, EventArgs.Empty));
    }

    private CharacterModelCatalog.CharacterEntry? FindEntryByRoleDir(string roleDir) =>
        _catalog.All.FirstOrDefault(entry =>
            string.Equals(entry.RoleDir, roleDir, StringComparison.OrdinalIgnoreCase));

    private string CalibrationPath => _configurations.PathFor("character_calibration.json");

    private void FlushSceneConfiguration(object? sender, EventArgs e)
    {
        _calibrationSaveTimer?.Stop();
        if (_isCalibrating) FinishCalibration(); else SaveCalibration();
    }
    private void ReloadSceneConfiguration(object? sender, EventArgs e)
    {
        _calibrationSaveTimer?.Stop();
        foreach (var state in _slots.Values)
        {
            var defaults = CreateDefault(state.Slot);
            state.OffsetX = defaults.OffsetX; state.OffsetY = defaults.OffsetY; state.OffsetZ = defaults.OffsetZ;
            state.Yaw = defaults.Yaw; state.Scale = defaults.Scale;
        }
        LoadCalibration();
        EntranceSettings = new(); LoadEntranceSettings();
        _clipSelections.Clear(); LoadClipSelections();
        foreach (var state in _slots.Values)
        {
            state.AnimationClipIndex = 0; state.EntranceClipIndex = -1;
            if (_clipSelections.TryGetValue(ClipSelectionKey(state), out var clips))
            {
                state.AnimationClipIndex = ResolveClip(state.AnimationClips, clips.IdleName, clips.IdleIndex, 0);
                state.EntranceClipIndex = ResolveClip(state.AnimationClips, clips.EntranceName, clips.EntranceIndex, -1);
            }
        }
        SlotTransformsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void LoadCalibration()
    {
        try
        {
            if (!File.Exists(CalibrationPath)) return;
            var data = JsonSerializer.Deserialize<Dictionary<string, SlotCalibration>>(
                File.ReadAllText(CalibrationPath));
            if (data == null) return;

            foreach (var (key, value) in data)
            {
                if (!Enum.TryParse<Scene3DCharacterSlot>(key, out var slot) ||
                    !_slots.TryGetValue(slot, out var state))
                {
                    continue;
                }

                state.OffsetX = value.X;
                state.OffsetY = value.Y;
                state.OffsetZ = value.Z;
                state.Yaw = value.Yaw;
                state.Scale = value.Scale;
            }
        }
        catch (Exception ex)
        {
            _configurations.ReadFailed("character_calibration.json", ex);
            Debug.WriteLine($"人物校准数据读取失败: {ex.Message}");
        }
    }

    private void ScheduleCalibrationSave()
    {
        if (_disposed) return;
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null) return;

        if (_calibrationSaveTimer == null)
        {
            _calibrationSaveTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(600)
            };
            _calibrationSaveTimer.Tick += (_, _) =>
            {
                _calibrationSaveTimer?.Stop();
                SaveCalibration();
            };
        }

        _calibrationSaveTimer.Stop();
        _calibrationSaveTimer.Start();
    }

    private void SaveCalibration()
    {
        try
        {
            var data = _slots.ToDictionary(
                pair => pair.Key.ToString(),
                pair => new SlotCalibration(
                    pair.Value.OffsetX, pair.Value.OffsetY, pair.Value.OffsetZ,
                    pair.Value.Yaw, pair.Value.Scale));

            _configurations.Write("character_calibration.json", JsonSerializer.Serialize(data,
                new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"人物校准数据保存失败: {ex.Message}");
        }
    }

    private sealed record SlotCalibration(double X, double Y, double Z, double Yaw, double Scale);

    /// <summary>按当前共享对局刷新全部槽位（新对局或重新打开页面时调用）。</summary>
    public void RefreshFromBp()
    {
        if (!_autoFollowBp) return;

        for (var index = 0; index < SurvivorSlotCount; index++)
            ApplyFromShared((Scene3DCharacterSlot)index);
        ApplyFromShared(Scene3DCharacterSlot.Hunter);
    }

    /// <summary>资源更新后重新加载目录内角色；保留站位，手动模式保留选角，自动模式重新跟随 BP。</summary>
    public void ReloadCatalogModels()
    {
        var selections = _slots.Values.Where(state => state.Entry != null)
            .Select(state => (state.Slot, Entry: state.Entry!)).ToArray();
        foreach (var selection in selections) ClearSlot(selection.Slot);
        if (_autoFollowBp) { RefreshFromBp(); return; }
        foreach (var selection in selections) SetCharacter(selection.Slot, selection.Entry, animateEntrance: false);
    }

    private void ApplyFromShared(Scene3DCharacterSlot slot)
    {
        if (!_settings.Settings.IsScene3DEnabled) return;
        var game = _sharedData.CurrentGame;
        var character = slot == Scene3DCharacterSlot.Hunter ? game.HunPlayer?.Character :
            (int)slot < game.SurPlayerList.Count ? game.SurPlayerList[(int)slot].Character : null;
        var entry = _catalog.Find(character);
        if (character != null && entry == null)
        {
            var state = _slots[slot];
            state.ImportGeneration++;
            state.ModelGeneration++;
            state.Entry = null;
            state.ModelScaleMultiplier = 1;
            state.ModelPath = null;
            state.ModelName = character.Name;
            state.ModelYawOffset = 0;
            state.EntranceStartedAt = 0; state.EntranceEventId = null;
            state.AnimationClips = Array.Empty<string>();
            state.AnimationClipIndex = 0;
            state.EntranceClipIndex = -1;
            state.Error = I18nHelper.GetLocalizedString(AppI18nDictionaries.Scene3D, "Scene3DModelUnavailable");
            RaiseModelChanged(slot);
            return;
        }
        SetCharacter(slot, entry, animateEntrance: false);
    }

    private void OnCurrentGameChanged(object? sender, EventArgs e)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.CheckAccess())
        {
            dispatcher.Invoke(() => OnCurrentGameChanged(sender, e));
            return;
        }
        if (_disposed) return;
        if (_subscribedGame != null) UnsubscribeGamePlayers(_subscribedGame);
        _subscribedGame = _sharedData.CurrentGame;
        SubscribeGamePlayers(_subscribedGame);
        if (_autoFollowBp) InvalidatePendingImports();
        RefreshFromBp();
        CurrentLineupGameChanged?.Invoke(this, EventArgs.Empty);
    }

    private void InvalidatePendingImports()
    {
        foreach (var state in _slots.Values) state.ImportGeneration++;
    }

    /// <summary>订阅全局 BP 中 5 名上场选手的角色变化（共享对局数据即全局 BP 状态）。</summary>
    private void SubscribeGamePlayers(Game game)
    {
        ((INotifyCollectionChanged)game.SurPlayerList).CollectionChanged += OnPlayersChanged;
        UpdatePlayerSubscriptions(game);
    }

    private void UnsubscribeGamePlayers(Game game)
    {
        ((INotifyCollectionChanged)game.SurPlayerList).CollectionChanged -= OnPlayersChanged;
        foreach (var player in _subscribedPlayers)
            player.PropertyChanged -= OnPlayerPropertyChanged;
        _subscribedPlayers.Clear();
    }

    private void UpdatePlayerSubscriptions(Game game)
    {
        var current = game.SurPlayerList.Append(game.HunPlayer).ToHashSet();
        foreach (var player in _subscribedPlayers.Except(current).ToArray())
        {
            player.PropertyChanged -= OnPlayerPropertyChanged;
            _subscribedPlayers.Remove(player);
        }
        foreach (var player in current.Except(_subscribedPlayers))
        {
            player.PropertyChanged += OnPlayerPropertyChanged;
            _subscribedPlayers.Add(player);
        }
    }

    private void OnPlayersChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.CheckAccess())
        {
            dispatcher.Invoke(() => OnPlayersChanged(sender, e));
            return;
        }
        if (_disposed) return;
        if (_subscribedGame == null) return;
        UpdatePlayerSubscriptions(_subscribedGame);
        RefreshFromBp();
    }

    private void OnPlayerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.CheckAccess())
        {
            dispatcher.Invoke(() => OnPlayerPropertyChanged(sender, e));
            return;
        }
        if (_disposed) return;
        if (e.PropertyName != nameof(Player.Character) || !_autoFollowBp) return;

        var game = _sharedData.CurrentGame;
        if (ReferenceEquals(sender, game.HunPlayer))
        {
            ApplyFromShared(Scene3DCharacterSlot.Hunter);
            return;
        }

        for (var index = 0; index < game.SurPlayerList.Count && index < SurvivorSlotCount; index++)
        {
            if (!ReferenceEquals(sender, game.SurPlayerList[index])) continue;
            ApplyFromShared((Scene3DCharacterSlot)index);
            return;
        }
    }

    private void OnCharacterSelected(object? sender, CharacterSelectedEventArgs e)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.CheckAccess())
        {
            dispatcher.Invoke(() => OnCharacterSelected(sender, e));
            return;
        }
        if (_disposed) return;
        var game = _sharedData.CurrentGame;
        var slot = e.Camp == Camp.Hun ? Scene3DCharacterSlot.Hunter : (Scene3DCharacterSlot)e.PlayerIndex;
        if (e.Camp != Camp.Hun && (e.Camp != Camp.Sur || e.PlayerIndex < 0 ||
            e.PlayerIndex >= SurvivorSlotCount || e.PlayerIndex >= game.SurPlayerList.Count)) return;
        if (_autoFollowBp && _settings.Settings.IsScene3DEnabled)
        {
            var state = _slots[slot];
            if (state.IsLoaded)
            {
                state.EntranceStartedAt = 0; state.EntranceEventId = Guid.NewGuid().ToString("N");
                RaiseModelChanged(slot);
            }
        }
        RunOnUi(() => BpCharacterPicked?.Invoke(this, slot));
    }

    /// <summary>求生者槽位的默认脚底高度。</summary>
    internal const double DefaultSurvivorY = 0.5;

    /// <summary>按当前场景创建角色的默认站位。</summary>
    internal Scene3DCharacterSlotState CreateDefault(Scene3DCharacterSlot slot)
    {
        var label = slot == Scene3DCharacterSlot.Hunter
            ? I18nHelper.GetLocalizedString(AppI18nDictionaries.Scene3D, "Scene3DHunterSlot")
            : string.Format(I18nHelper.GetLocalizedString(AppI18nDictionaries.Scene3D, "Scene3DSurvivorSlot"), (int)slot + 1);
        if (string.IsNullOrEmpty(_settings.Settings.Scene3DSceneFile))
            return slot == Scene3DCharacterSlot.Hunter
                ? new(slot, label, 6.12, 1.06, 0.22, 12, 1.35)
                : new(slot, label, -3.45 + (int)slot * 2.3, DefaultSurvivorY, -0.55, 0, 1);
        return new(slot, label, slot == Scene3DCharacterSlot.Hunter ? 6 : -3 + (int)slot * 2,
            slot == Scene3DCharacterSlot.Hunter ? 0 : DefaultSurvivorY, 0, 0, slot == Scene3DCharacterSlot.Hunter ? 1.35 : 1);
    }

    private void RaiseModelChanged(Scene3DCharacterSlot slot) =>
        RunOnUi(() => SlotModelChanged?.Invoke(this, slot));

    private static void RunOnUi(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.CheckAccess())
        {
            action();
            return;
        }

        dispatcher.BeginInvoke(DispatcherPriority.Normal, action);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _configurations.Flushing -= FlushSceneConfiguration;
        _configurations.Reloading -= ReloadSceneConfiguration;
        if (_subscribedGame != null)
        {
            UnsubscribeGamePlayers(_subscribedGame);
            _subscribedGame = null;
        }
        _sharedData.CurrentGameChanged -= OnCurrentGameChanged;
        _selection.PickChanged -= OnCharacterSelected;
        if (_calibrationSaveTimer != null)
        {
            _calibrationSaveTimer.Stop();
            _calibrationSaveTimer = null;
        }
    }
}
