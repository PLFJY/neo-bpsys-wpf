using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Media;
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
    private float? _lastSurvivorFocusX;
    private RenderQualitySettings _graphics = new();
    private SceneConfig? _scene;
    private static readonly string LogPath = Path.Combine(Path.GetTempPath(), "helix3d-render-debug.log");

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

    private static void Log(string message)
    {
        try { File.AppendAllText(LogPath, $"{DateTime.Now:HH:mm:ss.fff} {message}{Environment.NewLine}"); }
        catch { }
    }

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
            _selection.CharacterSelected += OnCharacterSelected;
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
            Scene.Renderer.Trigger(AnimationTrigger.BpStart);
            AttachPlayers();
            await SyncCharactersCoreAsync(false);
        }
        catch (Exception ex)
        {
            if (_closed) return;
            Scene.RendererStatus = "3D 输出暂不可用：" + ex.Message;
            Log("front load failed: " + ex);
        }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _closed = true;
        _lifetime.Cancel();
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
            _selection.CharacterSelected -= OnCharacterSelected;
            DetachPlayers();
            _subscribed = false;
        }
        _lifetime.Dispose();
        Scene.DisposeRenderer();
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

    private void OnGameProgressChanged(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (!_closed && Scene.Renderer.IsReady) Scene.Renderer.Trigger(AnimationTrigger.BpEnd);
        });
    }

    private void OnCountDownChanged(object? sender, EventArgs e)
    {
        var active = _sharedData.CountDownTotalSeconds > 0 && _sharedData.CountDownRemainingSeconds > 0;
        var started = active && !_wasCountingDown;
        var stopped = !active && _wasCountingDown;
        _wasCountingDown = active;
        if (started)
            Dispatcher.BeginInvoke(() => TriggerUi(AnimationTrigger.CountdownStart));
        else if (stopped)
            Dispatcher.BeginInvoke(() => TriggerUi(AnimationTrigger.CountdownEnd));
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
                Log("sync failed: " + ex);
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
        var active = new List<int>();
        for (var i = 0; i < 4; i++)
        {
            var player = i < game.SurPlayerList.Count ? game.SurPlayerList[i] : null;
            if (player?.Character is { ImageFileName: not null and not "" }) active.Add(i);
        }
        var hasHunter = game.HunPlayer?.Character is { ImageFileName: not null and not "" };
        var spacing = active.Count <= 1 ? 0f : hasHunter ? (active.Count >= 4 ? 1.05f : 1.8f) : (active.Count >= 4 ? 2f : 2.2f);
        var fullLineup = active.Count >= 4 && hasHunter;
        var hunterChanged = false;
        var survivorChanged = false;
        float? survivorFocusX = null;
        float? hunterFocusX = null;
        for (var rank = 0; rank < active.Count; rank++)
        {
            var x = -(fullLineup
                ? -4.15f + rank * 1.05f
                : 1.3f + (hasHunter ? -1.8f : 0f) + (active.Count - 1) * spacing * 0.5f - rank * spacing);
            var player = game.SurPlayerList[active[rank]];
            var applied = await ApplyCharacterAsync("bp:sur:" + active[rank], player?.Character, false, x, catalog, entries);
            changed |= applied;
            survivorChanged |= applied;
            if (applied) survivorFocusX = x + _scene?.CharacterTransform?.Position.X ?? x;
        }
        var hunterX = hasHunter && active.Count > 0 ? (fullLineup ? -0.55f : -2.4f) : -1.3f;
        var hunterApplied = await ApplyCharacterAsync("bp:hunter", game.HunPlayer?.Character, true, hunterX, catalog, entries);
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
            Scene.Renderer.Trigger(hunterOnly ? AnimationTrigger.SelectionLock : AnimationTrigger.SelectionStart);
            if (hunterOnly && hunterFocusX is float hunterXFocus) Scene.Renderer.SetShotFocus(hunterXFocus);
            else if (!hunterOnly && survivorFocusX is float survivorXFocus) Scene.Renderer.SetShotFocus(survivorXFocus);
        }
    }

    private async Task<bool> ApplyCharacterAsync(string key, Character? character, bool isHunter, float x,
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
            Log("catalog has no model for " + character.ImageFileName);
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
        if (_appliedSlots.TryGetValue(key, out var shown) && shown == asset.Id) return false;
        catalog.Calibrations.TryGetValue(entry.CharacterId, out var calibration);
        var template = _scene?.CharacterTransform ?? new TransformValue();
        var extra = isHunter ? 1.35f : 1f;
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
        if (await Scene.Renderer.SetRuntimeCharacterAsync(key, asset.Id, transform, true))
        {
            _appliedSlots[key] = asset.Id;
            changed = true;
            Log($"character {key} -> {entry.CharacterId}");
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
            catch (Exception ex) { Log($"download {entry.CharacterId} failed: {ex.Message}"); }
            finally
            {
                lock (_downloadLock) _downloads.Remove(entry.CharacterId);
                if (!_closed) RequestSync(false);
            }
        });
    }
}
