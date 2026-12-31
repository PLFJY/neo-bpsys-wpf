using neo_bpsys_wpf.Core.Models.Scene3D;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using neo_bpsys_wpf.Core;
using neo_bpsys_wpf.Core.Attributes;
using neo_bpsys_wpf.Core.Enums;
using neo_bpsys_wpf.Core.Abstractions.Services;
using neo_bpsys_wpf.Core.Services.Runtime;
using neo_bpsys_wpf.Controls.Modern.Frame;
using neo_bpsys_wpf.Helpers;
using neo_bpsys_wpf.Services.Scene3D;
using neo_bpsys_wpf.ViewModels.Pages;
using Wpf.Ui.Controls;
using SysMessageBox = System.Windows.MessageBox;

namespace neo_bpsys_wpf.Views.Pages;

/// <summary>原生 WPF 管理界面及 Three.js WebView2 合成视口。</summary>
[BackendPageInfo("scene-3d", "3D 场景", SymbolRegular.Globe24, BackendPageCategory.External)]
public partial class Scene3DPage : Page
{
    private const string BuiltInDefaultModelId = "builtin-default-model";
    private Scene3DPageViewModel? _vm;
    private ModernFrame? _pageHost;
    private readonly Scene3DHostService _host;
    private readonly Scene3DWebStateService _webState;
    private readonly AspNetCoreRuntimeSetupService _setup;
    private readonly AspNetCoreRuntimeDetector _runtime;
    private readonly Scene3DWeatherService _weather;
    private readonly IServiceProvider _services;
    private readonly Scene3DWorkbenchWindowService _workbenchWindow;
    private readonly Scene3DSceneTransformService _sceneTransform;
    private WebView2CompositionControl? _webView;
    private bool _starting;
    private bool _updatingEditorPreferences;
    private bool _updatingEntranceControls;
    private bool _updatingAnimationClips;
    private bool _syncingOutputOptions;
    private int _generation;
    private bool _initialized;
    private bool _rehostPending;

    /// <summary>通过 DI 创建工作台。</summary>
    /// <param name="host">独立 Host。</param>
    /// <param name="webState">业务状态桥。</param>
    /// <param name="setup">共享 Runtime 安装流程。</param>
    /// <param name="runtime">运行时检测器。</param>
    /// <param name="weather">共享天气服务。</param>
    /// <param name="workbenchWindow">主窗口与独立工作台窗口协调器。</param>
    /// <param name="sceneTransform">当前场景资源整体变换。</param>
    /// <param name="services">用于按需创建导演控制台的服务容器。</param>
    public Scene3DPage(Scene3DHostService host, Scene3DWebStateService webState,
        AspNetCoreRuntimeSetupService setup, AspNetCoreRuntimeDetector runtime, Scene3DWeatherService weather,
        Scene3DWorkbenchWindowService workbenchWindow, Scene3DSceneTransformService sceneTransform, IServiceProvider services)
    {
        _host = host; _webState = webState; _setup = setup; _runtime = runtime; _weather = weather;
        _workbenchWindow = workbenchWindow; _sceneTransform = sceneTransform; _services = services;
        InitializeComponent();
        _workbenchWindow.StateChanged += OnWorkbenchWindowStateChanged;
        RefreshWorkbenchWindowButton();
        Loaded += OnLoaded; Unloaded += OnUnloaded;
    }
    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_initialized)
        {
            HookPageHost();
            await StartWebAsync();
            return;
        }
        _vm = DataContext as Scene3DPageViewModel;
        RefreshEntranceControls();
        RefreshSkyOptions();
        if (_vm?.SceneContent is { } content) { content.SceneChanged += OnSceneCatalogChanged; content.ConfigurationReloaded += OnSceneCatalogChanged; }
        RefreshSceneCatalog();
        RefreshSceneTransformControls();
        _sceneTransform.Changed += OnSceneTransformChanged;
        RefreshEditorPreferences();
        _weather.Changed += OnWeatherChanged;
        RefreshWeatherControls();
        if (_vm != null) { _vm.ObserverCameraRequested += OnObserverCameraRequested; _vm.PropertyChanged += OnViewModelChanged; _vm.CharacterEnterAnimationRequested += OnEnter; _webState.SetMovementSpeed(_vm.MovementSpeed); }
        if (_vm?.CharacterService is { } characters) characters.SlotModelChanged += OnAnimationModelChanged;
        RefreshAnimationClips();
        _host.StatusChanged += OnHostStatus; _setup.StatusChanged += OnSetupStatus;
        _webState.SlotSelected += OnSlotSelected;
        _webState.DraftChanged += OnDraftChanged;
        OnDraftChanged(null, EventArgs.Empty);
        _webState.OutputOptionsChanged += OnOutputOptionsChanged;
        ShowSceneCheckBox.IsChecked = _webState.SceneVisibilityDraft ?? _webState.SceneVisible;
        _webState.ProjectionFailed += OnProjectionFailed;
        _webState.ResourceWarningChanged += OnResourceWarningChanged;
        OnResourceWarningChanged(null, EventArgs.Empty);
        HookPageHost();
        _initialized = true;
        await StartWebAsync();
    }
    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_rehostPending) return;
        _initialized = false;
        _generation++;
        if (_vm?.SceneContent is { } content) { content.SceneChanged -= OnSceneCatalogChanged; content.ConfigurationReloaded -= OnSceneCatalogChanged; }
        _sceneTransform.Changed -= OnSceneTransformChanged;
        _webState.FinishDraft(false);
        _webState.DraftChanged -= OnDraftChanged;
        _weather.Changed -= OnWeatherChanged;
        if (_vm != null) { _vm.ObserverCameraRequested -= OnObserverCameraRequested; _vm.PropertyChanged -= OnViewModelChanged; _vm.CharacterEnterAnimationRequested -= OnEnter; }
        if (_vm?.CharacterService is { } characters) characters.SlotModelChanged -= OnAnimationModelChanged;
        _host.StatusChanged -= OnHostStatus; _setup.StatusChanged -= OnSetupStatus; _webState.SlotSelected -= OnSlotSelected;
        _webState.ProjectionFailed -= OnProjectionFailed;
        _webState.ResourceWarningChanged -= OnResourceWarningChanged;
        _webState.OutputOptionsChanged -= OnOutputOptionsChanged;
        if (_pageHost != null) _pageHost.SizeChanged -= OnPageHostSizeChanged;
        _webView?.Dispose(); _webView = null; WebViewportHost.Children.Clear();
    }

    internal void PrepareWorkbenchRehost()
    {
        _rehostPending = true;
        _generation++;
        _webView?.Dispose();
        _webView = null;
        WebViewportHost.Children.Clear();
    }
    internal async Task CompleteWorkbenchRehostAsync()
    {
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
        if (!IsLoaded) return;
        _rehostPending = false;
        HookPageHost();
        await NavigatePreviewAsync();
    }
    private void ToggleWorkbenchWindow_Click(object sender, RoutedEventArgs e) => _workbenchWindow.Toggle();
    private void OnWorkbenchWindowStateChanged(object? sender, EventArgs e) => RefreshWorkbenchWindowButton();
    private void RefreshWorkbenchWindowButton()
    {
        if (WorkbenchWindowToggleButton == null) return;
        var isFloating = _workbenchWindow.IsFloating;
        FloatWorkbenchLabel.Visibility = isFloating ? Visibility.Collapsed : Visibility.Visible;
        DockWorkbenchLabel.Visibility = isFloating ? Visibility.Visible : Visibility.Collapsed;
    }
    private async void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_webState.IsEditing && e.PropertyName is (nameof(Scene3DPageViewModel.SelectedCameraShot) or nameof(Scene3DPageViewModel.SelectedShotKeyframe))) OnDraftChanged(null, EventArgs.Empty);
        if (e.PropertyName == nameof(Scene3DPageViewModel.SelectedSlot)) { RefreshAnimationClips(); OnDraftChanged(null, EventArgs.Empty); }
        if (e.PropertyName == nameof(Scene3DPageViewModel.MovementSpeed) && _vm != null) _webState.SetMovementSpeed(_vm.MovementSpeed);
        if (!_syncingOutputOptions && e.PropertyName is (nameof(Scene3DPageViewModel.TransparentOutput) or nameof(Scene3DPageViewModel.PreviewFps) or nameof(Scene3DPageViewModel.OutputFps) or nameof(Scene3DPageViewModel.PreviewPixelRatio) or nameof(Scene3DPageViewModel.OutputPixelRatio) or nameof(Scene3DPageViewModel.PreviewQualityPresetIndex) or nameof(Scene3DPageViewModel.OutputQualityPresetIndex)))
            _webState.RefreshOutputSettings();
        if (e.PropertyName != nameof(Scene3DPageViewModel.IsScene3DEnabled)) return;
        if (_vm?.IsScene3DEnabled == true) await StartWebAsync();
        else { _generation++; _webView?.Dispose(); _webView = null; WebViewportHost.Children.Clear(); await _host.StopAsync(); ShowStatus(SceneText("Scene3DWebDisabled")); }
    }
    private void BeginSceneDraft_Click(object sender, RoutedEventArgs e) { SceneDraftError.Text = ""; _webState.BeginDraft(); WorkbenchTabs.SelectedIndex = 2; }
    private void DirectorBindingShot_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.AddedItems.Count == 1 && e.AddedItems[0] is CameraShot shot)
            _vm?.SelectDirectorBindingShot(shot.Id, false);
    }
    private void DirectorBindingReturnShot_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.AddedItems.Count == 1 && e.AddedItems[0] is CameraShot shot)
            _vm?.SelectDirectorBindingShot(shot.Id, true);
    }
    private async void ApplySceneDraft_Click(object sender, RoutedEventArgs e)
    {
        var view = _webView;
        if (!_webState.IsEditing) return;
        if (view?.CoreWebView2 == null) { SceneDraftError.Text = SceneText("Scene3DDraftUnavailable"); return; }
        SceneDraftError.Text = "";
        ApplySceneDraftButton.IsEnabled = false;
        try
        {
            var json = await view.CoreWebView2.ExecuteScriptAsync("window.sceneDraftSnapshot?.() ?? null");
            if (!ReferenceEquals(view, _webView) || !IsLoaded) return;
            if (System.Text.Json.Nodes.JsonNode.Parse(json) is not System.Text.Json.Nodes.JsonObject snapshot || !_webState.ApplyPreviewDraft(snapshot))
                if (_webState.IsEditing) SceneDraftError.Text = SceneText(_webState.ShotDraftApplyFailed ? "Scene3DShotDraftApplyError" : "Scene3DDraftUnavailable");
        }
        catch (InvalidDataException ex)
        { if (_webState.IsEditing) SceneDraftError.Text = string.Format(SceneText("Scene3DSceneDraftInvalid"), ex.Message); }
        catch (IOException ex)
        { if (_webState.IsEditing) SceneDraftError.Text = string.Format(SceneText("Scene3DDraftStorageError"), ex.Message); }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException or IOException or FormatException or OverflowException or NullReferenceException)
        { if (_webState.IsEditing) SceneDraftError.Text = SceneText("Scene3DDraftUnavailable"); }
        finally { ApplySceneDraftButton.IsEnabled = true; }
    }
    private async void CaptureObserverShot_Click(object sender, RoutedEventArgs e)
    {
        _vm?.PauseShotPreview();
        var target = (sender as FrameworkElement)?.Tag as string;
        var shotId = _vm?.SelectedCameraShot?.Id;
        var frameId = _vm?.SelectedShotKeyframe?.Id;
        var view = _webView;
        if (view?.CoreWebView2 == null || !_webState.IsEditing) return;
        try
        {
            var json = await view.CoreWebView2.ExecuteScriptAsync("window.sceneObserverSnapshot?.() ?? null");
            if (!ReferenceEquals(view, _webView) || !IsLoaded) return;
            if (System.Text.Json.Nodes.JsonNode.Parse(json) is System.Text.Json.Nodes.JsonObject snapshot &&
                _webState.ReadObserverCamera(snapshot) is { } state)
            {
                if (target is "shot" or "frame" && (_vm?.SelectedCameraShot?.Id != shotId ||
                    (target == "frame" && _vm?.SelectedShotKeyframe?.Id != frameId))) return;
                if (target == "initial") _webState.SetInitialCameraDraft(state);
                else if (target == null) _vm?.CaptureObserverShot(state);
                else _vm?.SetEditedShotPose(state, target == "frame");
                SceneDraftError.Text = "";
            }
            else SceneDraftError.Text = SceneText("Scene3DDraftUnavailable");
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException or IOException or FormatException or OverflowException or NullReferenceException)
        { SceneDraftError.Text = SceneText("Scene3DDraftUnavailable"); }
    }
    private void ResetInitialCameraDraft_Click(object sender, RoutedEventArgs e) => _webState.SetInitialCameraDraft(null);
    private void RestoreInitialCamera_Click(object sender, RoutedEventArgs e)
    {
        _vm?.PauseShotPreview();
        if (_webState.IsEditing)
            _webView?.CoreWebView2?.PostWebMessageAsJson(_webState.ObserverView(_webState.EditedInitialCamera).ToJsonString());
        else if (_vm?.Camera is { } camera) camera.SetFreeCamera(camera.InitialCamera);
    }
    private void EditShotInViewport_Click(object sender, RoutedEventArgs e)
    {
        var shotId = _vm?.SelectedCameraShot?.Id;
        var frameId = _vm?.SelectedShotKeyframe?.Id;
        var keyframe = (sender as FrameworkElement)?.Tag as string == "frame";
        if (shotId == null || keyframe && frameId == null) return;
        _webState.BeginDraft();
        if (_vm != null)
        {
            _vm.SelectedCameraShot = _vm.CameraShots.FirstOrDefault(shot => shot.Id == shotId);
            if (keyframe) _vm.SelectedShotKeyframe = _vm.ShotKeyframes.FirstOrDefault(frame => frame.Id == frameId);
        }
        EditorTarget.SelectedIndex = keyframe ? 3 : 2;
        WorkbenchTabs.SelectedIndex = 2;
        OnDraftChanged(null, EventArgs.Empty);
    }
    private void CancelSceneDraft_Click(object sender, RoutedEventArgs e) { SceneDraftError.Text = ""; _webState.FinishDraft(false); }
    private void OnDraftChanged(object? sender, EventArgs e)
    {
        var editing = _webState.IsEditing;
        if (_environmentEditing != editing)
        {
            _environmentEditing = editing; RefreshSkyOptions(); RefreshWeatherControls(); RefreshEntranceControls(); RefreshAnimationClips();
        }
        EnvironmentDraftStatus.Text = _webState.EnvironmentDraftError is { } error
            ? string.Format(SceneText("Scene3DEnvironmentPreviewError"), error) : "";
        if (!editing) SceneDraftError.Text = "";
        BeginSceneDraftButton.Visibility = editing ? Visibility.Collapsed : Visibility.Visible;
        ApplySceneDraftButton.Visibility = editing ? Visibility.Visible : Visibility.Collapsed;
        CancelSceneDraftButton.Visibility = editing ? Visibility.Visible : Visibility.Collapsed;
        SceneEditorOptions.Visibility = editing ? Visibility.Visible : Visibility.Collapsed;
        var target = (EditorTarget.SelectedItem as ComboBoxItem)?.Tag as string;
        _webState.SetCameraDraftTarget(target switch
        {
            "initial" => new("initial"),
            "shot" when _vm?.SelectedCameraShot is { } shot => new("shot", shot.Id),
            "frame" when _vm?.SelectedCameraShot is { } owner && _vm.SelectedShotKeyframe is { } frame => new("frame", owner.Id, frame.Id),
            _ => null
        });
        (EditorMode.Items[2] as ComboBoxItem)!.IsEnabled = target == "character";
        if (target != "character" && EditorMode.SelectedIndex == 2) EditorMode.SelectedIndex = 0;
        var message = _webState.PreviewDraft();
        message["cameraEditing"] = target != "character";
        message["selectedSlot"] = target == "character" && _vm?.SelectedSlot is { } slot ? (int)slot.Slot : -1;
        message["mode"] = (EditorMode.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "translate";
        message["space"] = (EditorSpace.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "world";
        message["grid"] = EditorGrid.IsChecked == true;
        var validDistance = double.TryParse(EditorSnapDistance.Text, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var distance) && double.IsFinite(distance) && distance is > 0 and <= 1000;
        var validAngle = double.TryParse(EditorAngleSnap.Text, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var angle) && double.IsFinite(angle) && angle is > 0 and <= 180;
        var snap = EditorSnap.IsChecked == true;
        EditorSnapError.Visibility = snap && (!validDistance || !validAngle) ? Visibility.Visible : Visibility.Collapsed;
        message["snap"] = snap && validDistance && validAngle;
        message["snapDistance"] = validDistance ? distance : 0;
        message["snapAngle"] = validAngle ? angle : 0;
        _webView?.CoreWebView2?.PostWebMessageAsJson(message.ToJsonString());
    }
    private void RefreshEditorPreferences()
    {
        if (_vm?.SceneContent is not { } content) return;
        var preferences = content.Configurations.ReadEditorPreferences();
        _updatingEditorPreferences = true;
        try
        {
            EditorMode.SelectedIndex = preferences.Mode == "rotate" ? 1 : preferences.Mode == "scale" ? 2 : 0;
            EditorSpace.SelectedIndex = preferences.Space == "local" ? 1 : 0;
            EditorGrid.IsChecked = preferences.GridVisible; EditorSnap.IsChecked = preferences.SnapEnabled;
            EditorSnapDistance.Text = preferences.SnapDistance.ToString(System.Globalization.CultureInfo.InvariantCulture);
            EditorAngleSnap.Text = preferences.SnapAngle.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        finally { _updatingEditorPreferences = false; }
        OnDraftChanged(null, EventArgs.Empty);
    }
    private void SceneEditorOptions_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _updatingEditorPreferences) return;
        OnDraftChanged(null, EventArgs.Empty);
        if (_vm?.SceneContent is not { } content) return;
        if (!double.TryParse(EditorSnapDistance.Text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var distance) ||
            !double.TryParse(EditorAngleSnap.Text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var angle) ||
            !double.IsFinite(distance) || distance is <= 0 or > 1000 || !double.IsFinite(angle) || angle is <= 0 or > 180) return;
        try
        {
            content.Configurations.SaveEditorPreferences(new()
            {
                Mode = (EditorMode.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "translate",
                Space = (EditorSpace.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "world",
                GridVisible = EditorGrid.IsChecked == true, SnapEnabled = EditorSnap.IsChecked == true,
                SnapDistance = distance, SnapAngle = angle
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { SceneDraftError.Text = string.Format(SceneText("Scene3DEditorSaveError"), ex.Message); }
    }
    private void OnSlotSelected(object? sender, Scene3DCharacterSlot slot)
    {
        if (_vm != null) _vm.SelectedSlot = _vm.CharacterSlots.ElementAtOrDefault((int)slot);
    }
    private void OnOutputOptionsChanged(object? sender, EventArgs e)
    {
        ShowSceneCheckBox.IsChecked = _webState.SceneVisibilityDraft ?? _webState.SceneVisible;
        _syncingOutputOptions = true;
        try { _vm?.RefreshTransparentOutput(); }
        finally { _syncingOutputOptions = false; }
    }
    private void OnEnter(object? sender, EventArgs e) => _webState.ReplayEntrance();
    private sealed record ClipOption(int Index, string Label);
    private void OnAnimationModelChanged(object? sender, Scene3DCharacterSlot slot)
    {
        if (_vm?.SelectedSlot?.Slot == slot) RefreshAnimationClips();
    }
    private void RefreshAnimationClips()
    {
        _updatingAnimationClips = true;
        try
        {
            var service = _vm?.CharacterService;
            var selected = _vm?.SelectedSlot;
            if (service == null || selected == null)
            {
                IdleClipBox.ItemsSource = null; EntranceClipBox.ItemsSource = null;
                IdleClipBox.IsEnabled = EntranceClipBox.IsEnabled = false;
                return;
            }
            var state = service.GetSlot(selected.Slot);
            var clips = state.AnimationClips.Select((name, index) => new ClipOption(index,
                string.IsNullOrWhiteSpace(name) ? string.Format(SceneText("Scene3DUnnamedClip"), index + 1) : $"{index + 1}. {name}")).ToArray();
            IdleClipBox.ItemsSource = clips;
            EntranceClipBox.ItemsSource = new[] { new ClipOption(-1, SceneText("Scene3DNoEntranceClip")) }.Concat(clips).ToArray();
            IdleClipBox.IsEnabled = EntranceClipBox.IsEnabled = clips.Length > 0;
            var selection = _webState.EditedAnimationClips(state.Slot);
            IdleClipBox.SelectedValue = selection.Idle >= 0 && selection.Idle < clips.Length ? selection.Idle : 0;
            EntranceClipBox.SelectedValue = selection.Entrance >= 0 && selection.Entrance < clips.Length ? selection.Entrance : -1;
        }
        finally { _updatingAnimationClips = false; }
    }
    private void AnimationClipsChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingAnimationClips || _vm?.SelectedSlot is not { } slot || _vm.CharacterService is not { } service ||
            IdleClipBox.SelectedValue is not int idle || EntranceClipBox.SelectedValue is not int entrance) return;
        if (_webState.IsEditing) _webState.SetAnimationClipsDraft(slot.Slot, idle, entrance); else service.SetAnimationClips(slot.Slot, idle, entrance);
    }
    private void RefreshEntranceControls()
    {
        if (_vm?.CharacterService is not { } service) return;
        _updatingEntranceControls = true;
        var settings = _webState.EntranceDraft ?? service.EntranceSettings;
        EntranceEffectBox.SelectedValue = settings.Effect.ToString();
        EntranceEasingBox.SelectedValue = settings.Easing.ToString();
        EntranceDurationBox.Text = settings.DurationMs.ToString(System.Globalization.CultureInfo.CurrentCulture);
        EntranceAnimationCheck.IsChecked = settings.PlayCharacterAnimation;
        _updatingEntranceControls = false;
    }
    private void EntranceSettingsChanged(object sender, SelectionChangedEventArgs e) => ApplyEntranceControls();
    private void EntranceAnimationChanged(object sender, RoutedEventArgs e) => ApplyEntranceControls();
    private void EntranceDurationCommit(object sender, KeyboardFocusChangedEventArgs e) => ApplyEntranceControls();
    private void EntranceDurationKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        ApplyEntranceControls();
        e.Handled = true;
    }
    private void ApplyEntranceControls()
    {
        if (_updatingEntranceControls || _vm?.CharacterService is not { } service ||
            !Enum.TryParse<Scene3DEntranceEffect>(EntranceEffectBox.SelectedValue as string, out var effect) ||
            !Enum.TryParse<Scene3DEntranceEasing>(EntranceEasingBox.SelectedValue as string, out var easing)) return;
        if (!int.TryParse(EntranceDurationBox.Text, out var duration) || duration is < 100 or > 30000)
            duration = (_webState.EntranceDraft ?? service.EntranceSettings).DurationMs;
        var settings = new Scene3DEntranceSettings
        {
            Effect = effect, Easing = easing, DurationMs = duration,
            PlayCharacterAnimation = EntranceAnimationCheck.IsChecked == true
        };
        if (_webState.IsEditing) _webState.SetEntranceDraft(settings); else service.SetEntranceSettings(settings);
        if (!EntranceDurationBox.IsKeyboardFocused) RefreshEntranceControls();
    }
    private void ResumeAutomaticCamera_Click(object sender, RoutedEventArgs e) => _vm?.GuideCamera?.ResumeAutomatic();
    private void OpenDirectorConsole_Click(object sender, RoutedEventArgs e) => _services.GetRequiredService<Scene3DDirectorService>().Show();
    private void OnProjectionFailed(object? sender, EventArgs e)
    {
        if (IsLoaded && _webState.Error is { } error) ShowStatus(error);
    }
    private void OnResourceWarningChanged(object? sender, EventArgs e) =>
        OutputResourceWarning.Text = _webState.ResourceWarning is { } warning
            ? string.Format(SceneText("Scene3DResourceWarning"), warning) : string.Empty;
    private void ToggleScene_Checked(object sender, RoutedEventArgs e) { if (!IsLoaded) return; if (_webState.IsEditing) _webState.SetSceneVisibilityDraft(true); else _webState.SetSceneVisible(true); }
    private void ToggleScene_Unchecked(object sender, RoutedEventArgs e) { if (!IsLoaded) return; if (_webState.IsEditing) _webState.SetSceneVisibilityDraft(false); else _webState.SetSceneVisible(false); }
    private async Task StartWebAsync()
    {
        if (_starting || !IsLoaded) return;
        if (_vm?.IsScene3DEnabled != true) { ShowStatus(SceneText("Scene3DWebDisabled")); return; }
        _starting = true;
        var generation = ++_generation;
        try
        {
            var detected = await _runtime.DetectAsync();
            if (generation != _generation || !IsLoaded) return;
            InstallRuntimeButton.Visibility = detected.IsAvailable ? Visibility.Collapsed : Visibility.Visible;
            if (!detected.IsAvailable) { ShowStatus(SceneText("Scene3DWebRuntimeMissing")); return; }
            ShowStatus(SceneText("Scene3DWebStarting"));
            await _webState.StartAsync();
            if (generation == _generation && IsLoaded) await NavigatePreviewAsync();
        }
        catch (WebView2RuntimeNotFoundException) { ShowStatus(SceneText("Scene3DWebViewMissing")); }
        catch (Exception ex) { ShowStatus(ex.Message); }
        finally { _starting = false; }
    }
    private async Task NavigatePreviewAsync()
    {
        CopyOutputButton.IsEnabled = OutputWindowButton.IsEnabled = _host.OutputUrl != null;
        OutputStatusText.Text = _host.OutputUrl ?? _host.Error ?? SceneText("Scene3DWebStarting");
        if (!IsLoaded || _host.PreviewUrl is not { } url) return;
        if (_webView != null) return;
        var view = new WebView2CompositionControl();
        // WebView2 已转发鼠标输入；阻止外层 Frame/ScrollViewer 再处理同一次按下并夺走焦点。
        view.AddHandler(Mouse.MouseDownEvent, new MouseButtonEventHandler((_, e) => e.Handled = true), true);
        _webView = view; WebViewportHost.Children.Add(view);
        try
        {
            var environment = await CoreWebView2Environment.CreateAsync(null, Path.Combine(AppConstants.AppDataPath, "Scene3D", "WebView2"));
            await view.EnsureCoreWebView2Async(environment);
            if (!IsLoaded || !ReferenceEquals(_webView, view)) return;
            view.CoreWebView2.Settings.AreDevToolsEnabled = false;
            view.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
            view.CoreWebView2.NavigationCompleted += (_, e) => { if (e.IsSuccess && ReferenceEquals(_webView, view)) OnDraftChanged(null, EventArgs.Empty); };
            view.CoreWebView2.WebMessageReceived += (_, e) =>
            {
                try
                {
                    var message = System.Text.Json.Nodes.JsonNode.Parse(e.WebMessageAsJson);
                    if (ReferenceEquals(_webView, view) && message?["type"]?.GetValue<string>() == "draftEntranceReady" &&
                        message["eventId"]?.GetValue<string>() is { } replayId && message["epoch"]?.GetValue<long>() is { } replayEpoch)
                        _webState.StartDraftEntrance(replayId, replayEpoch);
                    if (ReferenceEquals(_webView, view) && message?["type"]?.GetValue<string>() == "observerInteraction" &&
                        _webState.IsEditing && message["epoch"]?.GetValue<long>() == _webState.EditEpoch) _vm?.PauseShotPreview();
                    if (ReferenceEquals(_webView, view) && message?["type"]?.GetValue<string>() == "requestSceneDraft")
                        OnDraftChanged(null, EventArgs.Empty);
                }
                catch (System.Text.Json.JsonException) { }
                catch (InvalidOperationException) { }
            };
            view.CoreWebView2.NewWindowRequested += (_, e) => e.Handled = true;
            view.CoreWebView2.NavigationStarting += (_, e) => { if (!e.Uri.StartsWith($"http://127.0.0.1:{new Uri(url).Port}/scene3d/preview", StringComparison.Ordinal)) e.Cancel = true; };
            view.Source = new Uri(url);
            RuntimePanel.Visibility = Visibility.Collapsed;
        }
        catch { view.Dispose(); if (ReferenceEquals(_webView, view)) { _webView = null; WebViewportHost.Children.Clear(); } throw; }
    }
    private async void OnHostStatus(object? sender, EventArgs e)
    {
        try { await NavigatePreviewAsync(); if (_host.Error is { } error) ShowStatus(error); }
        catch (WebView2RuntimeNotFoundException) { ShowStatus(SceneText("Scene3DWebViewMissing")); }
        catch (Exception ex) { ShowStatus(ex.Message); }
    }
    private void ShowStatus(string text) { WebStatusText.Text = text; RuntimePanel.Visibility = Visibility.Visible; }
    private void OnSetupStatus(object? sender, EventArgs e) => Dispatcher.BeginInvoke(new Action(() =>
    {
        if (!IsLoaded) return;
        var status = _setup.Status;
        RuntimeProgress.Visibility = status.IsBusy ? Visibility.Visible : Visibility.Collapsed;
        RuntimeProgress.Value = status.DownloadProgress;
        ShowStatus(status.ErrorMessage ?? (status.State == AspNetCoreRuntimeSetupState.AwaitingRestart ? SceneText("Scene3DWebRestart") : SceneText("Scene3DWebInstalling")));
    }));
    private async void RetryWeb_Click(object sender, RoutedEventArgs e)
    {
        _generation++;
        _webView?.Dispose(); _webView = null; WebViewportHost.Children.Clear();
        await _host.StopAsync();
        await StartWebAsync();
    }
    private async void InstallRuntime_Click(object sender, RoutedEventArgs e)
    {
        try { await _setup.RunSetupAsync(CancellationToken.None); }
        catch (Exception ex) { ShowStatus(ex.Message); }
    }
    private void RuntimePage_Click(object sender, RoutedEventArgs e) => OpenResourceLink("https://dotnet.microsoft.com/en-us/download/dotnet/10.0");
    private void WebViewRuntimePage_Click(object sender, RoutedEventArgs e) => OpenResourceLink("https://developer.microsoft.com/en-us/microsoft-edge/webview2/");
    private void PauseRuntime_Click(object sender, RoutedEventArgs e) => _setup.PauseDownload();
    private void ResumeRuntime_Click(object sender, RoutedEventArgs e) => _setup.ResumeDownload();
    private void CancelRuntime_Click(object sender, RoutedEventArgs e) => _setup.Cancel();
    private void CopyOutput_Click(object sender, RoutedEventArgs e) { if (_host.OutputUrl is { } url) Clipboard.SetText(url); }

    private void HookPageHost()
    {
        var host = FindVisualAncestor<ModernFrame>(this);
        if (host == null)
        {
            if (_pageHost != null) _pageHost.SizeChanged -= OnPageHostSizeChanged;
            _pageHost = null;
            Height = double.NaN;
            return;
        }

        if (_pageHost != null && !ReferenceEquals(_pageHost, host))
            _pageHost.SizeChanged -= OnPageHostSizeChanged;

        _pageHost = host;
        _pageHost.SizeChanged -= OnPageHostSizeChanged;
        _pageHost.SizeChanged += OnPageHostSizeChanged;
        UpdatePageHeight();
    }

    private void OnPageHostSizeChanged(object sender, SizeChangedEventArgs e) => UpdatePageHeight();

    private void UpdatePageHeight()
    {
        if (_pageHost == null) return;

        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_pageHost == null) return;

            var scrollHost = _pageHost.ContentScrollHost;
            var height = scrollHost is { IsVisible: true } && scrollHost.ViewportHeight > 0
                ? scrollHost.ViewportHeight
                : _pageHost.ActualHeight;

            if (height > 0) RootLayout.Height = height;
        }), DispatcherPriority.Loaded);
    }

    private static T? FindVisualAncestor<T>(DependencyObject start) where T : DependencyObject
    {
        var current = VisualTreeHelper.GetParent(start);
        while (current != null)
        {
            if (current is T match) return match;
            current = VisualTreeHelper.GetParent(current);
        }
        return null;
    }

    // ========= 按钮点击 =========

    private void PlayPauseButton_Click(object sender, RoutedEventArgs e) { _vm?.TogglePlayback(); }
    private void StopButton_Click(object sender, RoutedEventArgs e) { _vm?.StopPlayback(); }

    // 相机与输出窗口
    private void ToggleOutputWindow_Click(object sender, RoutedEventArgs e) { if (_host.OutputUrl is { } url) OpenResourceLink(url); }
    private void ApplyCameraEdit_Click(object sender, RoutedEventArgs e) { _vm?.ApplyCameraEdit(); }
    private void CaptureShot_Click(object sender, RoutedEventArgs e) => _vm?.CaptureCameraShot();
    private void DuplicateShot_Click(object sender, RoutedEventArgs e) => _vm?.DuplicateSelectedCameraShot();
    private void ActivateShot_Click(object sender, RoutedEventArgs e) => _vm?.ActivateSelectedCameraShot();
    private void StopShot_Click(object sender, RoutedEventArgs e) { if (_webState.IsEditing) _vm?.StopShotPreview(); else _vm?.StopCameraShot(); }
    private void DeleteShot_Click(object sender, RoutedEventArgs e) => _vm?.DeleteSelectedCameraShot();
    private void EnableDirectorPlan_Click(object sender, RoutedEventArgs e) => ChangeDirectorPlan(false);
    private void RestoreDirectorPlan_Click(object sender, RoutedEventArgs e) => ChangeDirectorPlan(true);
    private void ChangeDirectorPlan(bool restore)
    {
        try
        {
            if (_vm?.EnableDirectorBindings(restore) != true) SceneDraftError.Text = SceneText("Scene3DDirectorPlanSaveError");
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException)
        { SceneDraftError.Text = string.Format(SceneText("Scene3DDirectorPlanInvalid"), ex.Message); }
    }
    private void TriggerDirectorBinding_Click(object sender, RoutedEventArgs e)
    {
        if (_vm?.TriggerSelectedDirectorBinding() != true) SceneDraftError.Text = SceneText("Scene3DTriggerBindingUnavailable");
    }
    private void SaveDirectorPlan_Click(object sender, RoutedEventArgs e)
    {
        if (_webState.IsEditing) { ApplySceneDraft_Click(sender, e); return; }
        try { if (_vm?.SaveDirectorBindings() != true) SceneDraftError.Text = SceneText("Scene3DDirectorPlanSaveError"); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException)
        { SceneDraftError.Text = string.Format(SceneText("Scene3DDirectorPlanInvalid"), ex.Message); }
    }
    private void SaveShot_Click(object sender, RoutedEventArgs e)
    {
        if (_webState.IsEditing) ApplySceneDraft_Click(sender, e);
        else _vm?.SaveSelectedCameraShot();
    }
    private void AddShotEffect_Click(object sender, RoutedEventArgs e) => _vm?.AddShotEffect();
    private void RemoveShotEffect_Click(object sender, RoutedEventArgs e) => _vm?.RemoveSelectedShotEffect();
    private void UpdateShotStart_Click(object sender, RoutedEventArgs e) => _vm?.UpdateSelectedShotStart();
    private void AddShotKeyframe_Click(object sender, RoutedEventArgs e) => _vm?.AddShotKeyframe();
    private void RemoveShotKeyframe_Click(object sender, RoutedEventArgs e) => _vm?.RemoveSelectedShotKeyframe();
    private void InsertShotKeyframe_Click(object sender, RoutedEventArgs e) => _vm?.InsertShotKeyframe();
    private void DuplicateShotKeyframe_Click(object sender, RoutedEventArgs e) => _vm?.DuplicateShotKeyframe();
    private void MoveShotKeyframeUp_Click(object sender, RoutedEventArgs e) => _vm?.MoveShotKeyframe(-1);
    private void MoveShotKeyframeDown_Click(object sender, RoutedEventArgs e) => _vm?.MoveShotKeyframe(1);
    private void OnObserverCameraRequested(object? sender, CameraState state)
    {
        if (!_webState.IsEditing) return;
        var message = _webState.ObserverView(state); message["previewPlayback"] = true;
        _webView?.CoreWebView2?.PostWebMessageAsJson(message.ToJsonString());
    }
    private void PlayShotPreview_Click(object sender, RoutedEventArgs e) => _vm?.ToggleShotPreview();
    private void StopShotPreview_Click(object sender, RoutedEventArgs e) => _vm?.StopShotPreview();
    private void JumpShotKeyframe_Click(object sender, RoutedEventArgs e)
    {
        _vm?.PauseShotPreview();
        if (_webState.IsEditing)
        {
            if (_vm?.EditedPose(true) is { } state)
                _webView?.CoreWebView2?.PostWebMessageAsJson(_webState.ObserverView(state).ToJsonString());
        }
        else _vm?.JumpToShotKeyframe();
    }
    private void ResetLighting_Click(object sender, RoutedEventArgs e) => _vm?.ResetLighting();
    private void EnableDefaultLighting_Click(object sender, RoutedEventArgs e) => _vm?.EnableDefaultLighting();
    private void ResetRenderingEffect_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string effect }) _vm?.ResetRenderingEffect(effect);
    }
    private void ResetRenderingDefaults_Click(object sender, RoutedEventArgs e) => _vm?.ResetRenderingDefaults();

    // ========= 天空贴图 =========

    private void EnterAnimationButton_Click(object sender, RoutedEventArgs e)
    {
        _vm?.TriggerEnterAnimation();
    }

    private void ResetCharacterProperty_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string property }) _vm?.ResetCharacterProperty(property);
    }
    private void ResetTransformButton_Click(object sender, RoutedEventArgs e)
    {
        _vm?.ResetCharacterTransform();
    }

    // ========= 文件导入 =========

    private async void DownloadModelsButton_Click(object sender, RoutedEventArgs e)
    {
        if (_vm == null || _vm.IsDownloadingModels) return;
        try
        {
            await _vm.DownloadModelsAsync();
        }
        catch (Exception ex)
        {
            SysMessageBox.Show(
                string.Format(System.Globalization.CultureInfo.CurrentCulture,
                    I18nHelper.GetLocalizedString(AppI18nDictionaries.Scene3D, "Scene3DDownloadError"), ex.Message),
                I18nHelper.GetLocalizedString(AppI18nDictionaries.Scene3D, "Scene3DSetupTitle"),
                System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
        }
    }

    private void CancelModelDownloadButton_Click(object sender, RoutedEventArgs e) => _vm?.CancelModelDownload();

    private static string SceneText(string key) => I18nHelper.GetLocalizedString(AppI18nDictionaries.Scene3D, key);

    private void MoreScenesButton_Click(object sender, RoutedEventArgs e) =>
        OpenResourceLink("https://www.aplaybox.com/");

    private void SceneTutorialButton_Click(object sender, RoutedEventArgs e) =>
        OpenResourceLink("https://github.com/PLFJY/neo-bpsys-wpf/blob/dev/docs/user/scene3d-import.md");

    private static void OpenResourceLink(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex)
        {
            SysMessageBox.Show(string.Format(SceneText("Scene3DLinkError"), ex.Message), SceneText("Scene3DSetupTitle"));
        }
    }

    private void OnSceneCatalogChanged(object? sender, EventArgs e)
    {
        RefreshSceneCatalog(); RefreshSceneTransformControls(); RefreshSkyOptions(); RefreshEntranceControls(); RefreshAnimationClips(); RefreshEditorPreferences();
    }
    private void OnSceneTransformChanged(object? sender, EventArgs e) => RefreshSceneTransformControls();
    private void RefreshSceneTransformControls()
    {
        if (!IsLoaded) return;
        var settings = _sceneTransform.Settings;
        SceneTransformX.Text = settings.X.ToString("G", CultureInfo.CurrentCulture);
        SceneTransformY.Text = settings.Y.ToString("G", CultureInfo.CurrentCulture);
        SceneTransformZ.Text = settings.Z.ToString("G", CultureInfo.CurrentCulture);
        SceneTransformPitch.Text = settings.Pitch.ToString("G", CultureInfo.CurrentCulture);
        SceneTransformYaw.Text = settings.Yaw.ToString("G", CultureInfo.CurrentCulture);
        SceneTransformRoll.Text = settings.Roll.ToString("G", CultureInfo.CurrentCulture);
        SceneTransformScale.Text = settings.Scale.ToString("G", CultureInfo.CurrentCulture);
        SceneTransformError.Text = "";
    }
    private void ApplySceneTransform_Click(object sender, RoutedEventArgs e)
    {
        static bool Read(string text, out double value) => double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out value) && double.IsFinite(value);
        if (!Read(SceneTransformX.Text, out var x) || !Read(SceneTransformY.Text, out var y) || !Read(SceneTransformZ.Text, out var z) ||
            !Read(SceneTransformPitch.Text, out var pitch) || !Read(SceneTransformYaw.Text, out var yaw) || !Read(SceneTransformRoll.Text, out var roll) ||
            !Read(SceneTransformScale.Text, out var scale) || Math.Abs(x) > 100000 || Math.Abs(y) > 100000 || Math.Abs(z) > 100000 ||
            Math.Abs(pitch) > 36000 || Math.Abs(yaw) > 36000 || Math.Abs(roll) > 36000 || scale is <= 0 or > 10000)
        { SceneTransformError.Text = SceneText("Scene3DSceneTransformInvalid"); return; }
        _sceneTransform.Update(new Scene3DSceneTransformSettings { X = x, Y = y, Z = z, Pitch = pitch, Yaw = yaw, Roll = roll, Scale = scale });
    }
    private void ResetSceneTransform_Click(object sender, RoutedEventArgs e) => _sceneTransform.Reset();
    private void RefreshSceneCatalog()
    {
        if (_vm?.SceneContent is not { } content) return;
        var scenes = new List<Scene3DSceneEntry>
        {
            new(BuiltInDefaultModelId, SceneText("Scene3DDefaultModel"), string.Empty)
        };
        scenes.AddRange(content.Scenes);
        SceneCatalogBox.ItemsSource = scenes;
        SceneCatalogBox.SelectedItem = scenes.FirstOrDefault(item => item.Id == (content.CurrentSceneId ?? BuiltInDefaultModelId));
        var sources = content.Scenes.Where(scene => scene.Id != content.CurrentSceneId && content.HasConfiguration(scene.Id))
            .Select(scene => new ConfigurationSource(scene.Id, scene.Name)).ToList();
        if (content.CurrentSceneId != null && content.HasConfiguration("default")) sources.Insert(0, new("default", SceneText("Scene3DDefaultScene")));
        ConfigurationSourceBox.ItemsSource = sources; ConfigurationSourceBox.SelectedIndex = sources.Count > 0 ? 0 : -1;
        CopyConfigurationButton.IsEnabled = sources.Count > 0;
        SceneCatalogError.Text = content.CatalogError is { } error ? string.Format(SceneText("Scene3DCatalogError"), error) : "";
    }
    private sealed record ConfigurationSource(string Id, string Name);
    private void CopySceneConfiguration_Click(object sender, RoutedEventArgs e)
    {
        if (ConfigurationSourceBox.SelectedItem is not ConfigurationSource source) return;
        try { _vm?.SceneContent?.CopyConfigurationFrom(source.Id); }
        catch (Exception ex) { SysMessageBox.Show(string.Format(SceneText("Scene3DSceneImportError"), ex.Message), SceneText("Scene3DCopyConfiguration"), System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error); }
    }
    private async void SelectSavedScene_Click(object sender, RoutedEventArgs e)
    {
        if (_vm?.SceneContent is not { } content || SceneCatalogBox.SelectedItem is not Scene3DSceneEntry scene) return;
        try
        {
            if (scene.Id == BuiltInDefaultModelId) await content.RestoreDefaultAsync();
            else await content.SelectAsync(scene.Id);
        }
        catch (Exception ex) { SysMessageBox.Show(string.Format(SceneText("Scene3DSceneImportError"), ex.Message), SceneText("Scene3DSceneCatalog"), System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error); }
    }
    private async void UpdateScene_Click(object sender, RoutedEventArgs e)
    {
        if (_vm?.SceneContent is not { CurrentSceneId: not null } content) return;
        var dialog = new OpenFileDialog { Filter = SceneText("Scene3DSceneFilter"), Title = SceneText("Scene3DUpdateScene") };
        if (dialog.ShowDialog() != true) return;
        var directory = Path.GetDirectoryName(dialog.FileName)!;
        if (Path.GetExtension(dialog.FileName).Equals(".pmx", StringComparison.OrdinalIgnoreCase))
        {
            var folder = new OpenFolderDialog { Title = SceneText("Scene3DSelectPmxResources"), InitialDirectory = directory };
            if (folder.ShowDialog() != true) return;
            directory = folder.FolderName;
        }
        if (!ConfirmSceneImportDuringDraft()) return;
        try { await content.UpdateCurrentAsync(dialog.FileName, directory); ApplySiblingEnvironmentPackage(dialog.FileName); }
        catch (Exception ex) { SysMessageBox.Show(string.Format(SceneText("Scene3DSceneImportError"), ex.Message), SceneText("Scene3DUpdateScene"), System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error); }
    }
    private async void ImportSceneButton_Click(object sender, RoutedEventArgs e)
    {
        if (_vm?.SceneContent == null) return;

        var dlg = new OpenFileDialog
        {
            Filter = SceneText("Scene3DSceneFilter"),
            Title = SceneText("Scene3DImportScene")
        };
        if (dlg.ShowDialog() != true) return;
        var resourceDirectory = Path.GetDirectoryName(dlg.FileName)!;
        if (Path.GetExtension(dlg.FileName).Equals(".pmx", StringComparison.OrdinalIgnoreCase))
        {
            var folder = new OpenFolderDialog { Title = SceneText("Scene3DSelectPmxResources"), InitialDirectory = resourceDirectory };
            if (folder.ShowDialog() != true) return;
            resourceDirectory = folder.FolderName;
        }

        try
        {
            Mouse.OverrideCursor = Cursors.Wait;

            if (!ConfirmSceneImportDuringDraft()) return;
            await _vm.SceneContent.ImportAsync(dlg.FileName, resourceDirectory);
            ApplySiblingEnvironmentPackage(dlg.FileName);
        }
        catch (Exception ex)
        {
            SysMessageBox.Show(string.Format(SceneText("Scene3DSceneImportError"), ex.Message), SceneText("Scene3DImportScene"),
                System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
        }
        finally
        {
            Mouse.OverrideCursor = null;
        }
    }

    private async void RestoreDefaultSceneButton_Click(object sender, RoutedEventArgs e)
    {
        if (_vm?.SceneContent == null) return;

        try
        {
            await _vm.SceneContent.RestoreDefaultAsync();

        }
        catch (Exception ex)
        {
            SysMessageBox.Show(string.Format(SceneText("Scene3DSceneImportError"), ex.Message), SceneText("Scene3DRestoreScene"),
                System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
        }
    }

    private async void ImportObjButton_Click(object sender, RoutedEventArgs e)
    {
        if (_vm == null) return;
        if (_vm.SelectedSlot == null)
        {
            SysMessageBox.Show(SceneText("Scene3DSelectSlotFirst"), SceneText("Scene3DCharacterImportTitle"),
                System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information);
            return;
        }

        var dlg = new OpenFileDialog
        {
            Filter = SceneText("Scene3DCharacterFilter"),
            Title = SceneText("Scene3DCharacterImportTitle")
        };
        if (dlg.ShowDialog() != true) return;

        try
        {
            await _vm.ImportIntoSelectedSlotAsync(dlg.FileName);
            // 模型导入仅更新资源；需要展示入场时由用户主动重播。
        }
        catch (Exception ex)
        {
            SysMessageBox.Show(string.Format(SceneText("Scene3DCharacterLoadError"), ex.Message), SceneText("Scene3DErrorTitle"),
                System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
        }
    }

    private void ClearCharacterSlot_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: CharacterSlotViewModel slot })
            slot.Clear();
    }

    // ========= 人物校准 =========

    private void RecalibrateCharactersButton_Click(object sender, RoutedEventArgs e)
    {
        _vm?.RecalibrateCharacters();
    }

    private void FinishCalibrationButton_Click(object sender, RoutedEventArgs e)
    {
        _vm?.FinishCharacterCalibration();
    }

    private void AddSceneLight_Click(object sender, RoutedEventArgs e) => _vm?.AddCustomLight();
    private void SceneLightGrid_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateLightColumns(SceneLightGrid, SceneLightGrid.SelectedItem is neo_bpsys_wpf.Core.Models.Scene3D.Scene3DLightSettings light ? light.Type : null, false);
    private void SceneNativeLightGrid_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateLightColumns(SceneNativeLightGrid, SceneNativeLightGrid.SelectedItem is neo_bpsys_wpf.Core.Models.Scene3D.Scene3DLightSettings light ? light.Type : null, true);
    private static void UpdateLightColumns(System.Windows.Controls.DataGrid grid, string? type, bool native)
    {
        var ambient = type == "Ambient" || type == "Hemisphere";
        var pointOrSpot = type is "Point" or "Spot";
        var spot = type == "Spot";
        var directionalOrSpot = type is "Directional" or "Spot";
        var hasPosition = !ambient;
        var visible = new[] { true, true, true, true, type == "Hemisphere", true, hasPosition, hasPosition, hasPosition,
            pointOrSpot, native ? pointOrSpot : spot, native ? spot : pointOrSpot, spot,
            directionalOrSpot, directionalOrSpot, directionalOrSpot, directionalOrSpot };
        for (var index = 0; index < grid.Columns.Count && index < visible.Length; index++)
            grid.Columns[index].Visibility = visible[index] ? Visibility.Visible : Visibility.Collapsed;
    }
    private void CopySceneLight_Click(object sender, RoutedEventArgs e) => _vm?.CopyCustomLight();
    private void RemoveSceneLight_Click(object sender, RoutedEventArgs e) => _vm?.RemoveCustomLight();
    private void ApplySceneLights_Click(object sender, RoutedEventArgs e)
    {
        SceneLightGrid.CommitEdit(DataGridEditingUnit.Cell, true);
        SceneLightGrid.CommitEdit(DataGridEditingUnit.Row, true);
        if (_vm?.ApplyCustomLights() == false)
            SysMessageBox.Show(SceneText("Scene3DInvalidLights"), SceneText("Scene3DErrorTitle"), System.Windows.MessageBoxButton.OK, MessageBoxImage.Warning);
    }
    private bool _syncingLightingPreset;
    private void SceneLightingPreset_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingLightingPreset || SceneLightingPreset.SelectedIndex < 0) return;
        var index = SceneLightingPreset.SelectedIndex;
        if (_vm?.ApplyLightingPreset(index) == false)
            SysMessageBox.Show(SceneText("Scene3DInvalidLights"), SceneText("Scene3DErrorTitle"), System.Windows.MessageBoxButton.OK, MessageBoxImage.Warning);
        _syncingLightingPreset = true;
        SceneLightingPreset.SelectedIndex = -1;
        _syncingLightingPreset = false;
    }
    private bool _syncingEnvironmentPreset;
    private void SceneEnvironmentPreset_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingEnvironmentPreset || SceneEnvironmentPreset.SelectedIndex < 0) return;
        var index = SceneEnvironmentPreset.SelectedIndex;
        if (_vm?.ApplyEnvironmentPreset(index) == false)
            SysMessageBox.Show(SceneText("Scene3DInvalidLights"), SceneText("Scene3DErrorTitle"), System.Windows.MessageBoxButton.OK, MessageBoxImage.Warning);
        _syncingEnvironmentPreset = true;
        SceneEnvironmentPreset.SelectedIndex = -1;
        _syncingEnvironmentPreset = false;
    }
}

