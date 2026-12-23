using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.Logging;
using neo_bpsys_wpf.Core.Attributes;
using neo_bpsys_wpf.Helix3D.Services;

namespace neo_bpsys_wpf.Helix3D.Views;

/// <summary>Front-manage entry that opens the package editor without a separate launcher window.</summary>
[FrontedWindowInfo("Helix3DEditor", "3D 编辑器", SupportsSpoutBridge = false)]
public partial class Helix3DEditorLauncherWindow : Window
{
    private readonly PackageService _packages;
    private readonly AssetLibraryService _assets;
    private readonly Helix3DSettingsService _settings;
    private readonly ILogger<Helix3DEditorLauncherWindow> _log = PluginLogger.For<Helix3DEditorLauncherWindow>();
    private Helix3DEditorWindow? _editor;

    /// <summary>Create the invisible launch entry.</summary>
    public Helix3DEditorLauncherWindow(PackageService packages, AssetLibraryService assets, Helix3DSettingsService settings)
    {
        _packages = packages;
        _assets = assets;
        _settings = settings;
        InitializeComponent();
        Loaded += OnLoaded;
        IsVisibleChanged += OnIsVisibleChanged;
        Closed += OnClosed;
    }

    private void OnLoaded(object sender, RoutedEventArgs e) => ScheduleOpen();

    private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsVisible) ScheduleOpen();
    }

    private void ScheduleOpen()
    {
        if (_editor is not null) return;
        Dispatcher.BeginInvoke(new Action(OpenEditor), DispatcherPriority.ApplicationIdle);
    }

    private async void OpenEditor()
    {
        if (_editor is not null) return;
        Hide();
        try
        {
            var package = await _packages.GetActiveAsync();
            if (_editor is not null) return;
            var editor = new Helix3DEditorWindow(_packages, _assets, _settings, package);
            _editor = editor;
            editor.Closed += (_, _) =>
            {
                if (!ReferenceEquals(_editor, editor)) return;
                _editor = null;
            };
            editor.Show();
            editor.Activate();
            _log.LogInformation("[Helix3D] editor window opened package={PackageId}", package.Id);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "[Helix3D] 无法打开 3D 编辑器");
            MessageBox.Show("无法打开编辑器：" + ex.Message, "Helix3D", MessageBoxButton.OK, MessageBoxImage.Error);
            Hide();
        }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        if (_editor is not { } editor) return;
        _editor = null;
        editor.Close();
    }
}
