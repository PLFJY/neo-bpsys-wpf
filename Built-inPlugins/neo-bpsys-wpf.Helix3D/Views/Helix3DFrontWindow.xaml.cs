using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Media;
using Microsoft.Extensions.Logging;
using neo_bpsys_wpf.Core.Abstractions.Services;
using neo_bpsys_wpf.Core.Attributes;
using neo_bpsys_wpf.Core.Controls;
using neo_bpsys_wpf.Core.Enums;
using neo_bpsys_wpf.Core.Events;
using neo_bpsys_wpf.Core.Models;
using neo_bpsys_wpf.Helix3D.Services;

namespace neo_bpsys_wpf.Helix3D.Views;

/// <summary>Borderless live output that follows the active 3D package and BP events.</summary>
[FrontedWindowInfo("Helix3DFront", "Helix3D 前台")]
public partial class Helix3DFrontWindow : FrontedWindowBase
{
    private readonly PackageService _packages;
    private readonly AssetLibraryService _assets;
    private readonly Helix3DSettingsService _settings;
    private readonly ISharedDataService _sharedData;
    private readonly ICharacterSelectionService _selection;
    private readonly SemaphoreSlim _syncGate = new(1, 1);
    private readonly Dictionary<string, string> _appliedSlots = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Task> _downloads = new(StringComparer.Ordinal);
    private readonly object _downloadLock = new();
    private readonly List<Player> _players = [];
    private readonly CancellationTokenSource _lifetime = new();
    private bool _subscribed;
    private bool _loaded;
    private bool _closed;
    private int _syncVersion;
    private bool _entranceRequested;
    private bool _timerActive;
    private bool _wasCountingDown;
    private int _countdownMilestoneIndex;
    private float? _lastSurvivorFocusX;
    private RenderQualitySettings _graphics = new();
    private bool _resolutionApplied;
    private int _appliedPixelWidth;
    private int _appliedPixelHeight;
    private float _appliedRenderScale;
    private SceneConfig? _scene;
    private readonly ILogger<Helix3DFrontWindow> _log = PluginLogger.For<Helix3DFrontWindow>();

    /// <summary>Create the live output window.</summary>
    public Helix3DFrontWindow(PackageService packages, AssetLibraryService assets, Helix3DSettingsService settings,
        ISharedDataService sharedData, ICharacterSelectionService selection)
    {
        _packages = packages;
        _assets = assets;
        _settings = settings;
        _sharedData = sharedData;
        _selection = selection;
        InitializeComponent();
        var s = settings.Settings;
        Topmost = s.AlwaysOnTop;
        _graphics = s.Graphics.Clone();
        Scene.MaxFps = s.MaxFps;
        Scene.ShowDebugOverlay = s.DebugMode;
        _settings.Saved += OnSettingsSaved;
        Loaded += OnLoaded;
        Closed += OnClosed;
    }

    /// <summary>Apply output pixel size and the independent internal render scale.</summary>
    private void ApplyResolution(DpiScale? dpiOverride = null)
    {
        var s = _settings.Settings;
        var (pixelWidth, pixelHeight) = s.GetResolution();
        var scale = Math.Clamp(_graphics.RenderScale, 0.25f, 2f);
        ResolutionRoot.Width = pixelWidth * scale;
        ResolutionRoot.Height = pixelHeight * scale;
        var dpi = dpiOverride ?? VisualTreeHelper.GetDpi(this);
        Width = pixelWidth / Math.Max(dpi.DpiScaleX, 0.01);
        Height = pixelHeight / Math.Max(dpi.DpiScaleY, 0.01);
        _appliedPixelWidth = pixelWidth;
        _appliedPixelHeight = pixelHeight;
        _appliedRenderScale = _graphics.RenderScale;
        _resolutionApplied = true;
        Left = Math.Max(SystemParameters.WorkArea.Left, SystemParameters.WorkArea.Left + (SystemParameters.WorkArea.Width - Width) / 2);
        Top = Math.Max(SystemParameters.WorkArea.Top, SystemParameters.WorkArea.Top + (SystemParameters.WorkArea.Height - Height) / 2);
    }

    /// <inheritdoc />
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ApplyResolution();
    }

    /// <inheritdoc />
    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        ApplyResolution(newDpi);
    }

    private void LogInfo(string message) => _log.LogInformation("[Helix3D] {Message}", message);

    private void LogWarning(string message, Exception? exception = null) =>
        _log.LogWarning(exception, "[Helix3D] {Message}", message);

    private void LogError(string message, Exception exception) =>
        _log.LogError(exception, "[Helix3D] {Message}", message);

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!_subscribed)
        {
            _sharedData.CurrentGameChanged += OnCurrentGameChanged;
            _sharedData.GameProgressChanged += OnGameProgressChanged;
            _sharedData.CountDownValueChanged += OnCountDownChanged;
            _sharedData.BanCountChanged += OnBanCountChanged;
            _sharedData.TeamSwapped += OnTeamSwapped;
            _sharedData.IsTraitVisibleChanged += OnTraitVisibilityChanged;
            _sharedData.IsBo3ModeChanged += OnModeChanged;
            _sharedData.PickedMapChanged += OnMapPickedChanged;
            _sharedData.MapV2BannedChanged += OnMapV2Changed;
            _sharedData.IsMapV2BreathingChanged += OnMapV2BreathingChanged;
            _sharedData.MapV2PickingBorderStateChanged += OnMapV2PickingBorderChanged;
            _sharedData.IsMapV2CampVisibleChanged += OnMapV2CampVisibilityChanged;
            _selection.CharacterSelected += OnCharacterSelected;
            _selection.CharacterBanned += OnCharacterBanned;
            _packages.ActiveSaved += OnActivePackageSaved;
            _subscribed = true;
        }
        try
        {
            await _assets.InitializeAsync();
            if (_closed) return;
            var package = await _packages.GetActiveAsync();
            if (_closed) return;
            _scene = package.Scene;
            _graphics = package.Scene.GraphicsOverride?.Clone() ?? _settings.Settings.Graphics.Clone();
            ApplyResolution();
            await Scene.LoadSceneAsync(package.Scene, _assets, _graphics);
            if (_closed || !Scene.Renderer.IsReady) return;
            Scene.ApplyBackground(package.Scene.BackgroundMode);
            _loaded = true;
            LogInfo($"front scene loaded package={package.Id} models={package.Scene.Models.Count}");
            Scene.Renderer.Trigger(AnimationTrigger.BpStart);
            AttachPlayers();
            await SyncCharactersCoreAsync(false);
        }
        catch (Exception ex)
        {
            if (_closed) return;
            Scene.RendererStatus = "3D 输出暂不可用：" + ex.Message;
            LogError("前台窗口加载失败", ex);
        }
    }

    private void OnSettingsSaved()
    {
        if (_closed) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (_closed) return;
            var s = _settings.Settings;
            Scene.MaxFps = s.MaxFps;
            Scene.ShowDebugOverlay = s.DebugMode;
            var (width, height) = s.GetResolution();
            if (!_resolutionApplied || width != _appliedPixelWidth || height != _appliedPixelHeight ||
                Math.Abs(_graphics.RenderScale - _appliedRenderScale) > 0.0001f)
                ApplyResolution();
        });
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        if (_closed) return;
        _closed = true;
        _lifetime.Cancel();
        _settings.Saved -= OnSettingsSaved;
        if (_subscribed)
        {
            _sharedData.CurrentGameChanged -= OnCurrentGameChanged;
            _sharedData.GameProgressChanged -= OnGameProgressChanged;
            _sharedData.CountDownValueChanged -= OnCountDownChanged;
            _sharedData.BanCountChanged -= OnBanCountChanged;
            _sharedData.TeamSwapped -= OnTeamSwapped;
            _sharedData.IsTraitVisibleChanged -= OnTraitVisibilityChanged;
            _sharedData.IsBo3ModeChanged -= OnModeChanged;
            _sharedData.PickedMapChanged -= OnMapPickedChanged;
            _sharedData.MapV2BannedChanged -= OnMapV2Changed;
            _sharedData.IsMapV2BreathingChanged -= OnMapV2BreathingChanged;
            _sharedData.MapV2PickingBorderStateChanged -= OnMapV2PickingBorderChanged;
            _sharedData.IsMapV2CampVisibleChanged -= OnMapV2CampVisibilityChanged;
            _selection.CharacterSelected -= OnCharacterSelected;
            _selection.CharacterBanned -= OnCharacterBanned;
            _packages.ActiveSaved -= OnActivePackageSaved;
            DetachPlayers();
            _subscribed = false;
        }
        _lifetime.Dispose();
        Scene.DisposeRenderer();
        _appliedSlots.Clear();
        _scene = null;
    }

    private void OnActivePackageSaved(Helix3DPackage package)
    {
        if (_closed || !_loaded) return;
        Dispatcher.BeginInvoke(async () =>
        {
            if (_closed) return;
            try
            {
                await _syncGate.WaitAsync();
                try
                {
                    if (_closed) return;
                    _scene = package.Scene;
                    _graphics = package.Scene.GraphicsOverride?.Clone() ?? _settings.Settings.Graphics.Clone();
                    ApplyResolution();
                    Scene.ApplyBackground(package.Scene.BackgroundMode);
                    await Scene.LoadSceneAsync(package.Scene, _assets, _graphics);
                    _appliedSlots.Clear();
                    _lastSurvivorFocusX = null;
                    await SyncCharactersCoreAsync(false);
                }
                finally { _syncGate.Release(); }
            }
            catch (Exception ex) { LogError("前台窗口刷新当前 3D 包失败", ex); }
        });
    }

    private void AttachPlayers()
    {
        DetachPlayers();
        var game = _sharedData.CurrentGame;
        foreach (var player in game.SurPlayerList) _players.Add(player);
        if (game.HunPlayer is not null) _players.Add(game.HunPlayer);
        foreach (var player in _players) player.PropertyChanged += OnPlayerPropertyChanged;
    }

    private void DetachPlayers()
    {
        foreach (var player in _players) player.PropertyChanged -= OnPlayerPropertyChanged;
        _players.Clear();
    }

    private void OnPlayerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(Player.Character) or "" or null) RequestSync(false);
    }

    private void OnCurrentGameChanged(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_closed) return;
            if (Scene.Renderer.IsReady) Scene.Renderer.Trigger(AnimationTrigger.CurrentGameChanged);
            AttachPlayers();
            RequestSync(true);
        });
    }

    private void OnCharacterSelected(object? sender, CharacterSelectedEventArgs e) => RequestSync(false);

    private void OnCharacterBanned(object? sender, CharacterBannedEventArgs e) =>
        Dispatcher.BeginInvoke(() => TriggerUi(AnimationTrigger.CharacterBanned));

    private void OnGameProgressChanged(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (!_closed && Scene.Renderer.IsReady)
            {
                Scene.Renderer.Trigger(AnimationTrigger.GameProgressChanged);
                Scene.Renderer.Trigger(AnimationTrigger.BpEnd);
            }
        });
    }

    private void OnCountDownChanged(object? sender, EventArgs e)
    {
        var active = _sharedData.CountDownTotalSeconds > 0 && _sharedData.CountDownRemainingSeconds > 0;
        var started = active && !_wasCountingDown;
        var stopped = !active && _wasCountingDown;
        _wasCountingDown = active;
        if (started)
        {
            _countdownMilestoneIndex = 0;
            Dispatcher.BeginInvoke(() => TriggerUi(AnimationTrigger.CountdownStart));
        }
        else if (stopped)
            Dispatcher.BeginInvoke(() => TriggerUi(AnimationTrigger.CountdownEnd));
        if (!active) _countdownMilestoneIndex = 0;
        if (active && _sharedData.CountDownTotalSeconds > 0)
        {
            int remaining = _sharedData.CountDownRemainingSeconds;
            int[] thresholds = [10, 5, 3];
            AnimationTrigger[] milestones = [AnimationTrigger.Countdown10, AnimationTrigger.Countdown5, AnimationTrigger.Countdown3];
            while (_countdownMilestoneIndex < thresholds.Length && remaining <= thresholds[_countdownMilestoneIndex])
            {
                var milestone = milestones[_countdownMilestoneIndex++];
                Dispatcher.BeginInvoke(() => TriggerUi(milestone));
            }
        }
        if (active && !_timerActive)
            Dispatcher.BeginInvoke(() =>
            {
                if (!_closed && Scene.Renderer.IsReady)
                {
                    Scene.Renderer.Trigger(AnimationTrigger.SelectionStart);
                    if (_lastSurvivorFocusX is float focus) Scene.Renderer.SetShotFocus(focus);
                }
            });
        _timerActive = active;
    }

    private void TriggerUi(AnimationTrigger trigger)
    {
        if (!_closed && Scene.Renderer.IsReady) Scene.Renderer.Trigger(trigger);
    }

    private void OnBanCountChanged(object? sender, BanCountChangedEventArgs e) =>
        Dispatcher.BeginInvoke(() => TriggerUi(AnimationTrigger.BanCountChanged));

    private void OnTeamSwapped(object? sender, EventArgs e) =>
        Dispatcher.BeginInvoke(() => TriggerUi(AnimationTrigger.TeamSwapped));

    private void OnTraitVisibilityChanged(object? sender, EventArgs e) =>
        Dispatcher.BeginInvoke(() => TriggerUi(AnimationTrigger.TraitVisibilityChanged));

    private void OnModeChanged(object? sender, EventArgs e) =>
        Dispatcher.BeginInvoke(() => TriggerUi(AnimationTrigger.ModeChanged));

    private void OnMapPickedChanged(object? sender, EventArgs e) =>
        Dispatcher.BeginInvoke(() => TriggerUi(AnimationTrigger.MapPickedChanged));

    private void OnMapV2Changed(object? sender, EventArgs e) =>
        Dispatcher.BeginInvoke(() => TriggerUi(AnimationTrigger.MapV2Changed));

    private void OnMapV2BreathingChanged(object? sender, EventArgs e) =>
        Dispatcher.BeginInvoke(() => TriggerUi(AnimationTrigger.MapV2BreathingChanged));

    private void OnMapV2PickingBorderChanged(object? sender, MapV2PickingBorderStateChangedEventArgs e) =>
        Dispatcher.BeginInvoke(() => TriggerUi(AnimationTrigger.MapV2PickingBorderChanged));

    private void OnMapV2CampVisibilityChanged(object? sender, EventArgs e) =>
        Dispatcher.BeginInvoke(() => TriggerUi(AnimationTrigger.MapV2CampVisibilityChanged));

    private void RequestSync(bool entrance)
    {
        if (!_loaded || _closed) return;
        var version = Interlocked.Increment(ref _syncVersion);
        _ = Dispatcher.InvokeAsync(async () =>
        {
            if (version != Volatile.Read(ref _syncVersion)) return;
            await _syncGate.WaitAsync();
            try
            {
                if (_closed || version != Volatile.Read(ref _syncVersion)) return;
                var playEntrance = entrance || _entranceRequested;
                _entranceRequested = false;
                await SyncCharactersCoreAsync(playEntrance);
            }
            catch (Exception ex)
            {
                LogError("前台窗口角色同步失败", ex);
                Scene.RendererStatus = "3D 输出同步失败：" + ex.Message;
            }
            finally { _syncGate.Release(); }
        });
    }

    private async Task SyncCharactersCoreAsync(bool entrance)
    {
        if (_closed || !Scene.Renderer.IsReady) return;
        var game = _sharedData.CurrentGame;
        var catalog = _assets.LoadCatalog();
        var entries = catalog.Characters
            .Where(c => !string.IsNullOrWhiteSpace(c.CharacterId))
            .GroupBy(c => c.CharacterId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var changed = false;
        var hunterChanged = false;
        var survivorChanged = false;
        float? survivorFocusX = null;
        float? hunterFocusX = null;
        // Keep the same fixed slots and override keys as the editor preview so both views
        // place every character identically regardless of how many players are selected.
        for (var i = 0; i < 4; i++)
        {
            var x = 4.15f - i * 1.05f;
            var player = i < game.SurPlayerList.Count ? game.SurPlayerList[i] : null;
            var applied = await ApplyCharacterAsync("bp:sur:" + i, player?.Character, false, x, "editor-preview:sur:" + i, catalog, entries);
            changed |= applied;
            survivorChanged |= applied;
            if (applied) survivorFocusX = x + _scene?.CharacterTransform?.Position.X ?? x;
        }
        var hunterX = -0.55f;
        var hunterApplied = await ApplyCharacterAsync("bp:hunter", game.HunPlayer?.Character, true, hunterX, "editor-preview:hunter", catalog, entries);
        changed |= hunterApplied;
        hunterChanged |= hunterApplied;
        if (hunterApplied) hunterFocusX = hunterX + _scene?.CharacterTransform?.Position.X ?? hunterX;
        if (survivorFocusX is float survivorX) _lastSurvivorFocusX = survivorX;
        Scene.RefreshStatus();
        if (_closed) return;
        if (entrance && Scene.Renderer.IsReady) Scene.Renderer.Trigger(AnimationTrigger.Entrance);
        else if (changed && Scene.Renderer.IsReady)
        {
            var hunterOnly = hunterChanged && !survivorChanged;
            Scene.Renderer.Trigger(
                hunterOnly ? AnimationTrigger.SelectionLock : AnimationTrigger.SelectionStart,
                hunterOnly ? ["bp:hunter"] : null);
            if (hunterOnly && hunterFocusX is float hunterXFocus) Scene.Renderer.SetShotFocus(hunterXFocus);
            else if (!hunterOnly && survivorFocusX is float survivorXFocus) Scene.Renderer.SetShotFocus(survivorXFocus);
        }
    }

    private async Task<bool> ApplyCharacterAsync(string key, Character? character, bool isHunter, float x, string overrideKey,
        CharacterCatalog catalog, Dictionary<string, CharacterCatalogEntry> entries)
    {
        var changed = false;
        if (character is null || string.IsNullOrWhiteSpace(character.ImageFileName))
        {
            if (_appliedSlots.Remove(key)) { Scene.Renderer.RemoveRuntimeModel(key); changed = true; }
            return changed;
        }
        if (!entries.TryGetValue(character.ImageFileName, out var entry))
        {
            LogWarning($"角色目录中没有模型映射：{character.ImageFileName}");
            if (_appliedSlots.Remove(key)) { Scene.Renderer.RemoveRuntimeModel(key); changed = true; }
            return changed;
        }
        var asset = _assets.FindCharacter(entry.CharacterId);
        if (asset is null)
        {
            if (_appliedSlots.Remove(key)) { Scene.Renderer.RemoveRuntimeModel(key); changed = true; }
            StartAutoDownload(entry);
            return changed;
        }
        catalog.Calibrations.TryGetValue(entry.CharacterId, out var calibration);
        var template = _scene?.CharacterTransform ?? new TransformValue();
        var multiplier = calibration?.ModelScaleMultiplier is > 0 and var value && double.IsFinite(value) ? (float)value : 1f;
        var extra = (isHunter ? 1.35f : 1f) * multiplier;
        var transform = new TransformValue
        {
            Position = new Vec3Value(
                x + template.Position.X, template.Position.Y + (float)(calibration?.ModelYOffset ?? 0),
                template.Position.Z + (isHunter ? 0.22f : -0.55f)),
            Rotation = new Vec3Value(template.Rotation.X,
                template.Rotation.Y + (isHunter ? 12f : 0f) + (float)(calibration?.ModelYawOffset ?? 0),
                template.Rotation.Z),
            Scale = new Vec3Value(template.Scale.X * extra, template.Scale.Y * extra, template.Scale.Z * extra)
        };
        if (_scene?.CharacterOverrides.TryGetValue(overrideKey, out var offset) == true && offset is not null)
        {
            transform.Position = new Vec3Value(transform.Position.X + offset.Position.X,
                transform.Position.Y + offset.Position.Y, transform.Position.Z + offset.Position.Z);
            transform.Rotation = new Vec3Value(transform.Rotation.X + offset.Rotation.X,
                transform.Rotation.Y + offset.Rotation.Y, transform.Rotation.Z + offset.Rotation.Z);
            transform.Scale = new Vec3Value(transform.Scale.X * offset.Scale.X,
                transform.Scale.Y * offset.Scale.Y, transform.Scale.Z * offset.Scale.Z);
        }
        var brightness = _scene?.CharacterBaseBrightness is { } brightnessMap
                         && brightnessMap.TryGetValue(overrideKey, out var configuredBrightness) && float.IsFinite(configuredBrightness)
            ? Math.Clamp(configuredBrightness, -1f, 1f)
            : 0f;
        var signature = FormattableString.Invariant(
            $"{asset.Id}|{transform.Position.X:R}|{transform.Position.Y:R}|{transform.Position.Z:R}|{transform.Rotation.X:R}|{transform.Rotation.Y:R}|{transform.Rotation.Z:R}|{transform.Scale.X:R}|{transform.Scale.Y:R}|{transform.Scale.Z:R}|{brightness:R}");
        if (_appliedSlots.TryGetValue(key, out var shown) && shown == signature) return false;
        if (await Scene.Renderer.SetRuntimeCharacterAsync(key, asset.Id, transform, true, brightness))
        {
            _appliedSlots[key] = signature;
            changed = true;
            LogInfo($"front character {key} -> {entry.CharacterId}");
        }
        return changed;
    }

    private void StartAutoDownload(CharacterCatalogEntry entry)
    {
        bool started;
        lock (_downloadLock)
        {
            if (_downloads.ContainsKey(entry.CharacterId)) return;
            _downloads[entry.CharacterId] = Task.CompletedTask;
            started = true;
        }
        if (!started) return;
        _ = Task.Run(async () =>
        {
            try
            {
                if (_assets.FindCharacter(entry.CharacterId) is null)
                    await _assets.DownloadCharacterAsync(entry, null, _lifetime.Token);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { LogError($"前台窗口下载角色模型失败：{entry.CharacterId}", ex); }
            finally
            {
                lock (_downloadLock) _downloads.Remove(entry.CharacterId);
                if (!_closed) RequestSync(false);
            }
        });
    }
}
