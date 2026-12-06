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

/// <summary>角色模型中的一个可渲染部件。</summary>
/// <param name="Geometry">部件网格。</param>
/// <param name="Material">模型原始材质；未定义时使用阵营占位材质。</param>
public sealed record Scene3DCharacterPart(MeshGeometry3D Geometry, Material? Material);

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

    /// <summary>已加载并归一化的冻结网格及其原始材质；空集合表示该槽位未放置角色。</summary>
    public IReadOnlyList<Scene3DCharacterPart> Parts { get; internal set; } = [];

    /// <summary>待机动画运行时；模型没有蒙皮动画时为 <see langword="null"/>。</summary>
    internal SkinnedCharacterRuntime? Skinned { get; set; }

    /// <summary>最近一次加载失败的原因；加载成功或清空后为空。</summary>
    public string Error { get; internal set; } = "";

    /// <summary>该槽位是否已放置角色。</summary>
    public bool IsLoaded => Parts.Count > 0;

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
    private readonly Dictionary<Scene3DCharacterSlot, Scene3DCharacterSlotState> _slots = new();
    private readonly Dictionary<string, LoadedCharacterModel> _modelCache =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<Scene3DCharacterSlot, int> _loadVersions = new();
    private readonly Dictionary<Scene3DCharacterSlot, SkinnedCharacterRuntime> _runtimes = new();
    private readonly object _cacheGate = new();
    private readonly Stopwatch _poseClock = new();
    private DispatcherTimer? _poseTimer;
    private DispatcherTimer? _calibrationSaveTimer;
    private Game? _subscribedGame;
    private bool _autoFollowBp = true;
    private bool _isCalibrating;
    private bool _followSuspendedByCalibration;
    private bool _disposed;

    /// <summary>创建角色阵容服务并立即同步当前 BP 已选角色。</summary>
    /// <param name="sharedData">共享对局数据（全局 BP 选择来源）。</param>
    public Scene3DCharacterService(ISharedDataService sharedData)
    {
        _sharedData = sharedData;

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

    /// <summary>按 BP 角色名查找可用角色条目。</summary>
    /// <param name="name">BP 返回的角色名。</param>
    /// <returns>匹配到的角色条目；不存在时返回 <see langword="null"/>。</returns>
    public CharacterModelCatalog.CharacterEntry? FindEntry(string? name) =>
        CharacterModelCatalog.Instance.TryGetEntry(name);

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
            string.Equals(state.Entry.RoleDir, entry.RoleDir, StringComparison.OrdinalIgnoreCase) &&
            state.IsLoaded)
        {
            return;
        }

        var path = Path.Combine(CharacterModelCatalog.Instance.ModelsDir, entry.RoleDir, entry.GltfFile);
        if (!File.Exists(path))
        {
            ClearSlot(slot);
            state.Error = $"找不到模型文件：{entry.GltfFile}";
            RaiseModelChanged(slot);
            return;
        }

        var version = NextVersion(slot);
        DetachAnimation(slot);
        _ = Task.Run(() => LoadModel(path))
            .ContinueWith(task => RunOnUi(() =>
            {
                if (_disposed || GetVersion(slot) != version) return;

                if (task.IsFaulted || task.Result.StaticParts.Count == 0)
                {
                    state.Entry = null;
                    state.ModelName = "";
                    state.Parts = [];
                    state.Skinned = null;
                    state.Error = $"模型解析失败：{Path.GetFileName(path)}";
                }
                else
                {
                    state.Entry = entry;
                    state.ModelName = string.IsNullOrWhiteSpace(entry.Zhy) ? entry.CnName : entry.Zhy;
                    state.Parts = task.Result.StaticParts;
                    state.Skinned = SkinnedCharacterRuntime.TryCreate(task.Result.Skinned, entry.RoleDir);
                    if (state.Skinned != null) AttachAnimation(slot, state.Skinned);
                    state.ModelYawOffset = DetectFacingOffset(entry.RoleDir);
                    state.Error = "";
                }

                RaiseModelChanged(slot);
            }), TaskScheduler.Default);
    }

    /// <summary>
    /// 用外部导入的网格及材质填充指定槽位（手动导入 GLTF / OBJ）。
    /// </summary>
    /// <param name="slot">目标槽位。</param>
    /// <param name="parts">已解析的网格及材质。</param>
    /// <param name="displayName">显示名（通常是文件名）。</param>
    public void SetCustomMeshes(
        Scene3DCharacterSlot slot,
        IReadOnlyList<Scene3DCharacterPart> parts,
        string displayName)
    {
        var state = _slots[slot];
        NextVersion(slot);
        DetachAnimation(slot);

        var snapshot = NormalizeAndFreeze(parts);
        state.Entry = null;
        state.ModelName = displayName;
        state.Parts = snapshot;
        state.Skinned = null;
        state.ModelYawOffset = 0;
        state.Error = snapshot.Count == 0 ? "导入的模型中没有可渲染网格。" : "";
        RaiseModelChanged(slot);
    }

    /// <summary>清空指定槽位。</summary>
    /// <param name="slot">目标槽位。</param>
    public void ClearSlot(Scene3DCharacterSlot slot)
    {
        var state = _slots[slot];
        NextVersion(slot);
        DetachAnimation(slot);
        state.Entry = null;
        state.ModelName = "";
        state.Parts = [];
        state.Skinned = null;
        state.Error = "";
        RaiseModelChanged(slot);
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

    private static CharacterModelCatalog.CharacterEntry? FindEntryByRoleDir(string roleDir) =>
        CharacterModelCatalog.Instance.All.FirstOrDefault(entry =>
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

    private void ApplyFromShared(Scene3DCharacterSlot slot)
    {
        var game = _sharedData.CurrentGame;
        string? name;
        if (slot == Scene3DCharacterSlot.Hunter)
        {
            name = game.HunPlayer?.Character?.Name;
        }
        else
        {
            var index = (int)slot;
            name = index < game.SurPlayerList.Count ? game.SurPlayerList[index].Character?.Name : null;
        }

        SetCharacter(slot, FindEntry(name));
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

    private LoadedCharacterModel LoadModel(string path)
    {
        lock (_cacheGate)
        {
            if (_modelCache.TryGetValue(path, out var cached)) return cached;
        }

        var parts = GltfParser.Load(path)
            .Where(result => result.Geometry.Positions.Count > 0 && result.Geometry.TriangleIndices.Count > 0)
            .Select(result => new Scene3DCharacterPart(result.Geometry, result.Material))
            .ToList();

        GltfSkinnedModelData? skinned = null;
        try
        {
            skinned = GltfParser.LoadSkinnedModel(path);
        }
        catch (Exception)
        {
            skinned = null;
        }

        var loaded = new LoadedCharacterModel
        {
            StaticParts = NormalizeAndFreeze(parts),
            Skinned = skinned
        };
        lock (_cacheGate) _modelCache[path] = loaded;
        return loaded;
    }

    private void AttachAnimation(Scene3DCharacterSlot slot, SkinnedCharacterRuntime runtime)
    {
        _runtimes[slot] = runtime;
        if (_poseTimer == null)
        {
            _poseTimer = new DispatcherTimer(DispatcherPriority.Render)
            {
                // 33ms ≈ 30fps：待机动画对帧率不敏感，降频可显著减轻 UI 线程负担，
                // 避免拖慢同优先级的镜头关键帧/运镜定时器。
                Interval = TimeSpan.FromMilliseconds(33)
            };
            _poseTimer.Tick += OnAnimationTick;
        }

        if (!_poseClock.IsRunning) _poseClock.Restart();
        if (!_poseTimer.IsEnabled) _poseTimer.Start();
    }

    private void DetachAnimation(Scene3DCharacterSlot slot)
    {
        _runtimes.Remove(slot);
        if (_runtimes.Count > 0) return;
        _poseTimer?.Stop();
        _poseClock.Stop();
    }

    private void OnAnimationTick(object? sender, EventArgs e)
    {
        if (_disposed) return;
        var seconds = _poseClock.Elapsed.TotalSeconds;
        foreach (var runtime in _runtimes.Values)
            runtime.Update(seconds);
    }

    /// <summary>把网格统一缩放为 1.7 单位高、脚底落在 y=0，冻结后可在多个视口间共享。</summary>
    private static IReadOnlyList<Scene3DCharacterPart> NormalizeAndFreeze(IReadOnlyList<Scene3DCharacterPart> parts)
    {
        if (parts.Count == 0) return [];

        double minX = double.MaxValue, minY = double.MaxValue, minZ = double.MaxValue;
        double maxX = double.MinValue, maxY = double.MinValue, maxZ = double.MinValue;
        var vertexCount = 0;

        foreach (var part in parts)
        {
            foreach (var point in part.Geometry.Positions)
            {
                minX = Math.Min(minX, point.X);
                maxX = Math.Max(maxX, point.X);
                minY = Math.Min(minY, point.Y);
                maxY = Math.Max(maxY, point.Y);
                minZ = Math.Min(minZ, point.Z);
                maxZ = Math.Max(maxZ, point.Z);
                vertexCount++;
            }
        }

        if (vertexCount == 0) return [];

        // 部分模型以 Z 轴为上方向（Blender 等导出），WPF 3D 为 Y 轴向上；
        // 竖直方向落在 Z 轴时绕 X 轴旋转 -90°，让角色站直而不是躺倒。
        var rotateUpAxis = (maxZ - minZ) > (maxY - minY) * 1.05;
        if (rotateUpAxis)
        {
            var rotatedMinY = minZ;
            var rotatedMaxY = maxZ;
            var rotatedMinZ = -maxY;
            var rotatedMaxZ = -minY;
            minY = rotatedMinY;
            maxY = rotatedMaxY;
            minZ = rotatedMinZ;
            maxZ = rotatedMaxZ;
        }

        var centerX = (minX + maxX) / 2;
        var centerZ = (minZ + maxZ) / 2;
        var height = maxY - minY;
        var scale = height > 0 ? 1.7 / height : 1.0;

        foreach (var part in parts)
        {
            var mesh = part.Geometry;
            if (!mesh.IsFrozen)
            {
                var positions = mesh.Positions;
                for (var i = 0; i < positions.Count; i++)
                {
                    var point = positions[i];
                    var x = point.X;
                    var y = rotateUpAxis ? point.Z : point.Y;
                    var z = rotateUpAxis ? -point.Y : point.Z;
                    positions[i] = new Point3D(
                        (x - centerX) * scale,
                        (y - minY) * scale,
                        (z - centerZ) * scale);
                }

                if (rotateUpAxis && mesh.Normals.Count == positions.Count)
                {
                    var normals = mesh.Normals;
                    for (var i = 0; i < normals.Count; i++)
                    {
                        var normal = normals[i];
                        normals[i] = new Vector3D(normal.X, normal.Z, -normal.Y);
                    }
                }

                mesh.Freeze();
            }

            if (part.Material is { IsFrozen: false } material) material.Freeze();
        }

        return parts.ToList().AsReadOnly();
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
        // 默认站位：求生者沿 Z 轴等距排开（z 从 -11 到 -6，间距 5/3）；监管者固定在右侧。
        return slot switch
        {
            Scene3DCharacterSlot.Survivor1 => new(slot, "求生者 1", 2.7, 1.9, -11, 90, 0.85),
            Scene3DCharacterSlot.Survivor2 => new(slot, "求生者 2", 2.7, 1.9, -9.3333, 90, 0.85),
            Scene3DCharacterSlot.Survivor3 => new(slot, "求生者 3", 2.7, 1.9, -7.6667, 90, 0.85),
            Scene3DCharacterSlot.Survivor4 => new(slot, "求生者 4", 2.7, 1.9, -6, 90, 0.85),
            _ => new(slot, "监管者", 8.4, 3.2, -8.5, 90, 1.62)
        };
    }

    /// <summary>一个模型的缓存内容：静态兜底网格与可选的蒙皮动画数据。</summary>
    private sealed class LoadedCharacterModel
    {
        public IReadOnlyList<Scene3DCharacterPart> StaticParts { get; init; } = [];

        public GltfSkinnedModelData? Skinned { get; init; }
    }

    private int NextVersion(Scene3DCharacterSlot slot)
    {
        _loadVersions.TryGetValue(slot, out var version);
        version++;
        _loadVersions[slot] = version;
        return version;
    }

    private int GetVersion(Scene3DCharacterSlot slot) =>
        _loadVersions.TryGetValue(slot, out var version) ? version : 0;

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
        _runtimes.Clear();
        if (_poseTimer != null)
        {
            _poseTimer.Stop();
            _poseTimer.Tick -= OnAnimationTick;
            _poseTimer = null;
        }
        _poseClock.Stop();
        if (_calibrationSaveTimer != null)
        {
            _calibrationSaveTimer.Stop();
            _calibrationSaveTimer = null;
        }
        lock (_cacheGate) _modelCache.Clear();
    }
}
