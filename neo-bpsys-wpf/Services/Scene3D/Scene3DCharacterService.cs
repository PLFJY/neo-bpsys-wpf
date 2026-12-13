using System;
using System.Collections.Generic;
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

    /// <summary>模型动画片段索引；默认播放模型的第一个片段。</summary>
    public int AnimationClipIndex { get; internal set; }

    /// <summary>动画播放起点，采用 UTC Unix 毫秒。</summary>
    public long AnimationStartedAt { get; internal set; }

    /// <summary>入场动效起点，采用 UTC Unix 毫秒，独立于待机动画。</summary>
    public long EntranceStartedAt { get; internal set; }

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
}

/// <summary>
/// 3D 场景角色阵容共享服务。
/// 工作台与前台输出窗口共享同一份 5 槽位（4 求生 + 1 监管）状态：
/// BP 选择角色时自动加载对应 GLTF，手动选择可临时覆盖，下一次 BP 选择仍会更新。
/// </summary>
public sealed class Scene3DCharacterService : IDisposable
{
    private const int SurvivorSlotCount = 4;

    private readonly ISharedDataService _sharedData;
    private readonly CharacterModelCatalog _catalog;
    private readonly ISettingsHostService _settings;
    private readonly Dictionary<Scene3DCharacterSlot, Scene3DCharacterSlotState> _slots = new();
    private DispatcherTimer? _calibrationSaveTimer;
    private Game? _subscribedGame;
    private bool _autoFollowBp = true;
    private bool _isCalibrating;
    private bool _followSuspendedByCalibration;
    private bool _disposed;

    /// <summary>创建角色阵容服务并立即同步当前 BP 已选角色。</summary>
    /// <param name="sharedData">共享对局数据（全局 BP 选择来源）。</param>
    /// <param name="catalog">角色资源清单。</param>
    /// <param name="settings">功能开关配置。</param>
    public Scene3DCharacterService(ISharedDataService sharedData, CharacterModelCatalog catalog, ISettingsHostService settings)
    {
        _sharedData = sharedData;
        _catalog = catalog;
        _settings = settings;

        foreach (var slot in Enum.GetValues<Scene3DCharacterSlot>())
            _slots[slot] = CreateDefault(slot);

        Slots = _slots.Values.OrderBy(state => (int)state.Slot).ToList().AsReadOnly();

        _sharedData.CurrentGameChanged += OnCurrentGameChanged;
        _subscribedGame = _sharedData.CurrentGame;
        SubscribeGamePlayers(_subscribedGame);

        LoadCalibration();
        RefreshFromBp();
    }

    /// <summary>5 个角色槽位（按求生者 1-4、监管者顺序）。</summary>
    public IReadOnlyList<Scene3DCharacterSlotState> Slots { get; }

    /// <summary>某个槽位的模型内容被替换后触发。</summary>
    public event EventHandler<Scene3DCharacterSlot>? SlotModelChanged;

    /// <summary>任一槽位的场景变换被修改后触发。</summary>
    public event EventHandler? SlotTransformsChanged;

    /// <summary>是否跟随 BP 自动加载角色；关闭后仅保留手动选择。</summary>
    public bool AutoFollowBp
    {
        get => _autoFollowBp;
        set
        {
            if (_autoFollowBp == value) return;
            _autoFollowBp = value;
            if (value) RefreshFromBp();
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
    {
        var state = _slots[slot];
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
            ClearSlot(slot);
            state.Entry = entry;
            state.Error = I18nHelper.GetLocalizedString(AppI18nDictionaries.Scene3D, "Scene3DModelMissing");
            RaiseModelChanged(slot);
            return;
        }

        state.ModelGeneration++;
        state.AnimationStartedAt = state.EntranceStartedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        state.Entry = entry;
        state.ModelPath = path;
        state.ModelName = entry.DisplayName;
        state.ModelYawOffset = DetectFacingOffset(entry.RoleDir);
        state.Error = "";
        RaiseModelChanged(slot);
    }

    /// <summary>托管用户选择的 glTF / GLB 及依赖并填充指定槽位。</summary>
    /// <param name="slot">目标槽位。</param>
    /// <param name="path">源文件路径。</param>
    /// <returns>导入任务。</returns>
    public async Task ImportModelAsync(Scene3DCharacterSlot slot, string path)
    {
        var generation = ++_slots[slot].ModelGeneration;
        var managed = await Scene3DModelFiles.ImportAsync(path, "ImportedCharacters", false);
        var state = _slots[slot];
        if (_disposed || generation != state.ModelGeneration) return;
        state.AnimationStartedAt = state.EntranceStartedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        state.Entry = null;
        state.ModelPath = managed;
        state.ModelName = Path.GetFileNameWithoutExtension(path);
        state.ModelYawOffset = 0;
        state.Error = "";
        RaiseModelChanged(slot);
    }

    /// <summary>清空指定槽位。</summary>
    /// <param name="slot">目标槽位。</param>
    public void ClearSlot(Scene3DCharacterSlot slot)
    {
        var state = _slots[slot];
        state.ModelGeneration++;
        state.Entry = null;
        state.ModelName = "";
        state.ModelPath = null;
        state.Error = "";
        RaiseModelChanged(slot);
    }

    /// <summary>重播角色入场动效，保持待机动画的时间连续。</summary>
    public void ReplayEntrance()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        foreach (var state in _slots.Values) state.EntranceStartedAt = now;
        RunOnUi(() => SlotTransformsChanged?.Invoke(this, EventArgs.Empty));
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
        if (_autoFollowBp) RefreshFromBp();
        RunOnUi(() => CalibrationStateChanged?.Invoke(this, EventArgs.Empty));
    }

    private CharacterModelCatalog.CharacterEntry? FindEntryByRoleDir(string roleDir) =>
        _catalog.All.FirstOrDefault(entry =>
            string.Equals(entry.RoleDir, roleDir, StringComparison.OrdinalIgnoreCase));

    private string CalibrationPath =>
        Path.Combine(AppConstants.AppDataPath, "Scene3D", "character_calibration.json");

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

            Directory.CreateDirectory(Path.GetDirectoryName(CalibrationPath)!);
            File.WriteAllText(CalibrationPath, JsonSerializer.Serialize(data,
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
        foreach (var selection in selections) SetCharacter(selection.Slot, selection.Entry);
    }

    private void ApplyFromShared(Scene3DCharacterSlot slot)
    {
        if (!_settings.Settings.IsScene3DEnabled) return;
        var game = _sharedData.CurrentGame;
        var character = slot == Scene3DCharacterSlot.Hunter ? game.HunPlayer?.Character :
            (int)slot < game.SurPlayerList.Count ? game.SurPlayerList[(int)slot].Character : null;
        SetCharacter(slot, _catalog.Find(character));
    }

    private void OnCurrentGameChanged(object? sender, EventArgs e)
    {
        if (_subscribedGame != null) UnsubscribeGamePlayers(_subscribedGame);
        _subscribedGame = _sharedData.CurrentGame;
        SubscribeGamePlayers(_subscribedGame);
        RefreshFromBp();
    }

    /// <summary>订阅全局 BP 中 5 名上场选手的角色变化（共享对局数据即全局 BP 状态）。</summary>
    private void SubscribeGamePlayers(Game game)
    {
        foreach (var player in game.SurPlayerList)
            player.PropertyChanged += OnPlayerPropertyChanged;
        game.HunPlayer.PropertyChanged += OnPlayerPropertyChanged;
    }

    private void UnsubscribeGamePlayers(Game game)
    {
        foreach (var player in game.SurPlayerList)
            player.PropertyChanged -= OnPlayerPropertyChanged;
        game.HunPlayer.PropertyChanged -= OnPlayerPropertyChanged;
    }

    private void OnPlayerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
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

    /// <summary>
    /// 需要额外翻转 180° 的角色目录：这些模型导出时原生面朝 +Z，
    /// 与默认「模型面朝 -Z + 槽位 Yaw 180°」的约定相反，直接摆放会背对机位。
    /// </summary>
    private static readonly HashSet<string> PositiveZFacingRoles = new(StringComparer.OrdinalIgnoreCase)
    {
        "dns",  // 斗牛士
        "mjyr"  // 默剧艺人
    };

    /// <summary>返回模型朝向修正角（0 或 180°）。</summary>
    /// <param name="roleDir">角色模型目录名。</param>
    private static double DetectFacingOffset(string roleDir) =>
        PositiveZFacingRoles.Contains(roleDir) ? 180 : 0;

    private static Scene3DCharacterSlotState CreateDefault(Scene3DCharacterSlot slot)
    {
        var label = slot == Scene3DCharacterSlot.Hunter
            ? I18nHelper.GetLocalizedString(AppI18nDictionaries.Scene3D, "Scene3DHunterSlot")
            : string.Format(I18nHelper.GetLocalizedString(AppI18nDictionaries.Scene3D, "Scene3DSurvivorSlot"), (int)slot + 1);
        return new(slot, label, slot == Scene3DCharacterSlot.Hunter ? 6 : -3 + (int)slot * 2,
            0, 0, 0, slot == Scene3DCharacterSlot.Hunter ? 1.35 : 1);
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
        if (_subscribedGame != null)
        {
            UnsubscribeGamePlayers(_subscribedGame);
            _subscribedGame = null;
        }
        _sharedData.CurrentGameChanged -= OnCurrentGameChanged;
        if (_calibrationSaveTimer != null)
        {
            _calibrationSaveTimer.Stop();
            _calibrationSaveTimer = null;
        }
    }
}
