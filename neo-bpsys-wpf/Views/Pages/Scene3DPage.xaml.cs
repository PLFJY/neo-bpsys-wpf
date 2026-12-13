using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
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
    private Scene3DPageViewModel? _vm;
    private ModernFrame? _pageHost;
    private readonly Scene3DHostService _host;
    private readonly Scene3DWebStateService _webState;
    private readonly AspNetCoreRuntimeSetupService _setup;
    private readonly AspNetCoreRuntimeDetector _runtime;
    private WebView2CompositionControl? _webView;
    private bool _starting;
    private int _generation;

    /// <summary>通过 DI 创建工作台。</summary>
    /// <param name="host">独立 Host。</param>
    /// <param name="webState">业务状态桥。</param>
    /// <param name="setup">共享 Runtime 安装流程。</param>
    /// <param name="runtime">运行时检测器。</param>
    public Scene3DPage(Scene3DHostService host, Scene3DWebStateService webState,
        AspNetCoreRuntimeSetupService setup, AspNetCoreRuntimeDetector runtime)
    {
        _host = host; _webState = webState; _setup = setup; _runtime = runtime;
        InitializeComponent();
        Loaded += OnLoaded; Unloaded += OnUnloaded;
    }
    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        _vm = DataContext as Scene3DPageViewModel;
        if (_vm != null) { _vm.PropertyChanged += OnViewModelChanged; _vm.CharacterEnterAnimationRequested += OnEnter; _webState.SetMovementSpeed(_vm.MovementSpeed); }
        _host.StatusChanged += OnHostStatus; _setup.StatusChanged += OnSetupStatus;
        _webState.SlotSelected += OnSlotSelected;
        _webState.ProjectionFailed += OnProjectionFailed;
        HookPageHost();
        await StartWebAsync();
    }
    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _generation++;
        if (_vm != null) { _vm.PropertyChanged -= OnViewModelChanged; _vm.CharacterEnterAnimationRequested -= OnEnter; }
        _host.StatusChanged -= OnHostStatus; _setup.StatusChanged -= OnSetupStatus; _webState.SlotSelected -= OnSlotSelected;
        _webState.ProjectionFailed -= OnProjectionFailed;
        if (_pageHost != null) _pageHost.SizeChanged -= OnPageHostSizeChanged;
        _webView?.Dispose(); _webView = null; WebViewportHost.Children.Clear();
    }
    private async void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Scene3DPageViewModel.MovementSpeed) && _vm != null) _webState.SetMovementSpeed(_vm.MovementSpeed);
        if (e.PropertyName is nameof(Scene3DPageViewModel.TransparentOutput) or nameof(Scene3DPageViewModel.PreviewFps) or nameof(Scene3DPageViewModel.OutputFps) or nameof(Scene3DPageViewModel.PreviewPixelRatio) or nameof(Scene3DPageViewModel.OutputPixelRatio))
            _webState.RefreshOutputSettings();
        if (e.PropertyName != nameof(Scene3DPageViewModel.IsScene3DEnabled)) return;
        if (_vm?.IsScene3DEnabled == true) await StartWebAsync();
        else { _generation++; _webView?.Dispose(); _webView = null; WebViewportHost.Children.Clear(); await _host.StopAsync(); ShowStatus(SceneText("Scene3DWebDisabled")); }
    }
    private void OnSlotSelected(object? sender, Scene3DCharacterSlot slot)
    {
        if (_vm != null) _vm.SelectedSlot = _vm.CharacterSlots.ElementAtOrDefault((int)slot);
    }
    private void OnEnter(object? sender, EventArgs e) => _webState.ReplayEntrance();
    private void OnProjectionFailed(object? sender, EventArgs e)
    {
        if (IsLoaded && _webState.Error is { } error) ShowStatus(error);
    }
    private void ToggleScene_Checked(object sender, RoutedEventArgs e) => _webState.SetSceneVisible(true);
    private void ToggleScene_Unchecked(object sender, RoutedEventArgs e) => _webState.SetSceneVisible(false);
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
        OutputStatusText.Text = _host.OutputUrl ?? _host.Error ?? SceneText("Scene3DWebStarting");
        if (!IsLoaded || _host.PreviewUrl is not { } url) return;
        if (_webView != null) return;
        var view = new WebView2CompositionControl();
        _webView = view; WebViewportHost.Children.Add(view);
        try
        {
            var environment = await CoreWebView2Environment.CreateAsync(null, Path.Combine(AppConstants.AppDataPath, "Scene3D", "WebView2"));
            await view.EnsureCoreWebView2Async(environment);
            if (!IsLoaded || !ReferenceEquals(_webView, view)) return;
            view.CoreWebView2.Settings.AreDevToolsEnabled = false;
            view.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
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
        if (host == null) return;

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
    private void ActivateShot_Click(object sender, RoutedEventArgs e) => _vm?.ActivateSelectedCameraShot();
    private void StopShot_Click(object sender, RoutedEventArgs e) => _vm?.StopCameraShot();
    private void DeleteShot_Click(object sender, RoutedEventArgs e) => _vm?.DeleteSelectedCameraShot();
    private void SaveShot_Click(object sender, RoutedEventArgs e) => _vm?.SaveSelectedCameraShot();
    private void AddShotEffect_Click(object sender, RoutedEventArgs e) => _vm?.AddShotEffect();
    private void RemoveShotEffect_Click(object sender, RoutedEventArgs e) => _vm?.RemoveSelectedShotEffect();
    private void UpdateShotStart_Click(object sender, RoutedEventArgs e) => _vm?.UpdateSelectedShotStart();
    private void AddShotKeyframe_Click(object sender, RoutedEventArgs e) => _vm?.AddShotKeyframe();
    private void RemoveShotKeyframe_Click(object sender, RoutedEventArgs e) => _vm?.RemoveSelectedShotKeyframe();
    private void ResetLighting_Click(object sender, RoutedEventArgs e) => _vm?.ResetLighting();

    // ========= 天空贴图 =========

    private void PickSkyImage_Click(object sender, RoutedEventArgs e)
    {
        if (_vm?.Sky == null) return;

        var dlg = new OpenFileDialog
        {
            Filter = SceneText("Scene3DImageFilter"),
            Title = SceneText("Scene3DChooseSky")
        };
        if (dlg.ShowDialog() != true) return;

        try
        {
            _vm.Sky.SetImage(dlg.FileName);
        }
        catch (Exception ex)
        {
            SysMessageBox.Show(string.Format(SceneText("Scene3DSkyError"), ex.Message), SceneText("Scene3DErrorTitle"),
                System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
        }
    }

    private void ClearSkyImage_Click(object sender, RoutedEventArgs e) => _vm?.Sky?.Clear();

    private void EnterAnimationButton_Click(object sender, RoutedEventArgs e)
    {
        _vm?.TriggerEnterAnimation();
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

    private async void ImportSceneButton_Click(object sender, RoutedEventArgs e)
    {
        if (_vm?.SceneContent == null) return;

        var dlg = new OpenFileDialog
        {
            Filter = SceneText("Scene3DSceneFilter"),
            Title = SceneText("Scene3DImportScene")
        };
        if (dlg.ShowDialog() != true) return;

        try
        {
            Mouse.OverrideCursor = Cursors.Wait;

            await _vm.SceneContent.ImportAsync(dlg.FileName);
            _vm.BeginCharacterCalibration();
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
            // 场景模型替换后强制进入人物校准：放入 4 名幸运儿 + 厂长，等待手动调整。
            _vm.BeginCharacterCalibration();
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
            // 入场动画由 SlotModelChanged 统一触发，无需在此重复调用。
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
}

