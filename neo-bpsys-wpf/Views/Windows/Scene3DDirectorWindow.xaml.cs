using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using neo_bpsys_wpf.Core;
using neo_bpsys_wpf.Core.Abstractions.Services;
using neo_bpsys_wpf.Helpers;
using neo_bpsys_wpf.Services.Scene3D;
using Wpf.Ui.Controls;
using Button = Wpf.Ui.Controls.Button;
using TextBlock = System.Windows.Controls.TextBlock;
using ProgressBar = System.Windows.Controls.ProgressBar;

namespace neo_bpsys_wpf.Views.Windows;

/// <summary>独立、非模态的 3D 导演控制台。</summary>
public partial class Scene3DDirectorWindow : FluentWindow
{
    private readonly Scene3DDirectorService _director;
    private readonly Scene3DCameraService _camera;
    private readonly Scene3DGuideCameraService _guide;
    private readonly Scene3DWeatherService _weather;
    private readonly Scene3DHostService _host;
    private readonly Scene3DWebStateService _web;
    private readonly ISettingsHostService _settings;
    private List<DirectorPanelLayout>? _draft;
    private string _activeId;
    private string? _selectedButtonId;
    private bool _updating;
    private double _normalHeight = 480;
    private readonly DispatcherTimer _runtimeRefresh = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(100) };
    private Point? _dragStart;
    private readonly Dictionary<string, (Button Button, ProgressBar Progress, TextBlock Loop, TextBlock Unavailable)> _rendered = new();
    private sealed record Option(string Value, string Label);
    private sealed record IconOption(string Value, string Label, SymbolRegular Symbol);

    /// <summary>创建控制台窗口。</summary>
    /// <param name="director">布局及命令服务。</param>
    /// <param name="camera">共享镜头状态。</param>
    /// <param name="guide">自动运镜调度。</param>
    /// <param name="weather">天气预设。</param>
    /// <param name="host">Web 输出状态。</param>
    /// <param name="web">场景及输出选项。</param>
    /// <param name="settings">语言变更通知。</param>
    public Scene3DDirectorWindow(Scene3DDirectorService director, Scene3DCameraService camera,
        Scene3DGuideCameraService guide, Scene3DWeatherService weather, Scene3DHostService host, Scene3DWebStateService web, ISettingsHostService settings)
    {
        _director = director; _camera = camera; _guide = guide; _weather = weather; _host = host; _web = web; _settings = settings;
        _activeId = director.ActiveLayoutId;
        InitializeComponent();
        Loaded += OnLoaded; Closed += OnClosed; _runtimeRefresh.Tick += OnRuntimeTick;
    }

    private static string T(string key) => I18nHelper.GetLocalizedString(AppI18nDictionaries.Scene3D, key);
    private IReadOnlyList<DirectorPanelLayout> Layouts => _draft ?? _director.Layouts;
    private DirectorPanelLayout? CurrentLayout => Layouts.FirstOrDefault(l => l.Id == _activeId);
    private DirectorPanelButton? SelectedButton => CurrentLayout?.Buttons.FirstOrDefault(b => b.Id == _selectedButtonId);

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        RestoreBoundsSafely(_director.Bounds);
        _director.Changed += OnConfigurationChanged; _camera.ShotsChanged += OnConfigurationChanged;
        _guide.PropertyChanged += OnGuideChanged; _runtimeRefresh.Start();
        _weather.Changed += OnConfigurationChanged; _host.StatusChanged += OnConfigurationChanged;
        _web.OutputOptionsChanged += OnOutputOptionsChanged;
        _settings.LanguageSettingChanged += OnLanguageChanged;
        RefreshAll();
    }
    private void OnClosed(object? sender, EventArgs e)
    {
        _director.Changed -= OnConfigurationChanged; _camera.ShotsChanged -= OnConfigurationChanged;
        _guide.PropertyChanged -= OnGuideChanged; _runtimeRefresh.Stop(); _runtimeRefresh.Tick -= OnRuntimeTick;
        _weather.Changed -= OnConfigurationChanged; _host.StatusChanged -= OnConfigurationChanged;
        _web.OutputOptionsChanged -= OnOutputOptionsChanged;
        _settings.LanguageSettingChanged -= OnLanguageChanged;
        var rect = WindowState == WindowState.Normal ? new Rect(Left, Top, ActualWidth, ActualHeight) : RestoreBounds;
        if (double.IsFinite(rect.Left) && double.IsFinite(rect.Top) && double.IsFinite(rect.Width) && double.IsFinite(rect.Height))
            _director.Bounds = new DirectorWindowBounds { Left = rect.Left, Top = rect.Top, Width = rect.Width, Height = rect.Height, Topmost = Topmost };
    }
    private void OnLanguageChanged(object? sender, neo_bpsys_wpf.Core.Events.LanguageChangedEventArgs e)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.InvokeAsync(() => OnLanguageChanged(sender, e)); return; }
        if (!IsLoaded) return;
        SaveEditor(); RefreshAll();
    }
    private void OnConfigurationChanged(object? sender, EventArgs e)
    {
        // 播放或天气状态变化不得覆盖正在输入的布局草稿。
        if (_draft != null)
        {
            // 资源可在编辑布局时被删除或重命名，刷新目标列表但保留尚未保存的输入和选择。
            var selected = TargetBox.SelectedValue as string;
            if (Enum.TryParse<DirectorActionType>(ActionBox.SelectedValue as string, out var action))
            {
                _updating = true;
                try { FillTargets(action, selected); }
                finally { _updating = false; }
            }
            UpdateRuntime();
        }
        else RefreshAll();
    }
    private void OnGuideChanged(object? sender, PropertyChangedEventArgs e) => UpdateRuntime();
    private void OnOutputOptionsChanged(object? sender, EventArgs e) => UpdateRuntime();
    private void OnRuntimeTick(object? sender, EventArgs e) => UpdateRuntime();
    private void RefreshAll()
    {
        if (!IsLoaded) return;
        _updating = true;
        try
        {
            var layouts = Layouts;
            if (layouts.All(l => l.Id != _activeId)) _activeId = layouts.FirstOrDefault()?.Id ?? "";
            LayoutBox.ItemsSource = layouts; LayoutBox.SelectedValue = _activeId;
            LayoutBox.Visibility = layouts.Count > 1 || _draft != null ? Visibility.Visible : Visibility.Collapsed;
            EditPanel.Visibility = _draft != null ? Visibility.Visible : Visibility.Collapsed;
            StopButton.Visibility = ResumeButton.Visibility = EditButton.Visibility = _draft == null ? Visibility.Visible : Visibility.Collapsed;
            SaveButton.Visibility = CancelButton.Visibility = ResetButton.Visibility = _draft != null ? Visibility.Visible : Visibility.Collapsed;
            var layout = CurrentLayout;
            LayoutNameBox.Text = layout?.Name ?? "";
            ColumnsBox.SelectedIndex = layout == null ? 1 : Math.Clamp(layout.Columns, 2, 5) - 2;
            ActionBox.ItemsSource = Enum.GetValues<DirectorActionType>().Select(a => new Option(a.ToString(), T($"Scene3DDirectorAction{a}"))).ToArray();
            ColorBox.ItemsSource = new[] { new Option("", T("Scene3DDirectorThemeColor")), new Option("#FF4DA3FF", T("Scene3DDirectorBlue")),
                new Option("#FF62C5A4", T("Scene3DDirectorGreen")), new Option("#FFFFB75A", T("Scene3DDirectorOrange")), new Option("#FFEA7272", T("Scene3DDirectorRed")) };
            RefreshGrid(); RefreshEditor();
        }
        finally { _updating = false; }
        UpdateRuntime();
    }
    private void RefreshGrid()
    {
        ButtonGrid.Children.Clear(); _rendered.Clear();
        var layout = CurrentLayout;
        if (layout == null) return;
        ButtonGrid.Columns = Math.Clamp(layout.Columns, 2, 5);
        ButtonGrid.Width = ButtonGrid.Columns * 110;
        foreach (var item in layout.Buttons)
        {
            var button = new Button { Margin = new Thickness(3), Width = 104, Height = 96, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Tag = item.Id, IsEnabled = _draft != null || _director.IsAvailable(item), AllowDrop = _draft != null };
            var icon = Enum.TryParse<SymbolRegular>(item.Icon, out var symbol) && Enum.IsDefined(symbol) ? symbol : SymbolRegular.Camera24;
            var iconView = new SymbolIcon { Symbol = icon, HorizontalAlignment = HorizontalAlignment.Center };
            if (!string.IsNullOrWhiteSpace(item.AccentColor))
            {
                try { iconView.Foreground = (Brush)new BrushConverter().ConvertFromString(item.AccentColor)!; }
                catch (Exception ex) when (ex is FormatException or NotSupportedException) { }
            }
            var content = new StackPanel(); content.Children.Add(iconView);
            content.Children.Add(new TextBlock { Text = item.Name, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap });
            var unavailable = new TextBlock { Text = T("Scene3DDirectorUnavailable"), FontSize = 10, TextAlignment = TextAlignment.Center,
                Visibility = _director.IsAvailable(item) ? Visibility.Collapsed : Visibility.Visible };
            content.Children.Add(unavailable);
            var progress = new ProgressBar { Height = 3, Margin = new Thickness(0, 4, 0, 0), Minimum = 0, Maximum = 1, Visibility = Visibility.Collapsed };
            var loop = new TextBlock { Text = T("Scene3DDirectorLoop"), FontSize = 10, TextAlignment = TextAlignment.Center, Visibility = Visibility.Collapsed };
            content.Children.Add(progress); content.Children.Add(loop); button.Content = content;
            button.Click += (_, _) => OnButtonClicked(item.Id);
            button.PreviewMouseLeftButtonDown += (_, e) => _dragStart = e.GetPosition(button);
            button.PreviewMouseMove += (_, e) =>
            {
                if (_draft == null || _dragStart is not { } start || e.LeftButton != MouseButtonState.Pressed) return;
                var pos = e.GetPosition(button);
                if (Math.Abs(pos.X - start.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(pos.Y - start.Y) < SystemParameters.MinimumVerticalDragDistance) return;
                _dragStart = null; DragDrop.DoDragDrop(button, item.Id, DragDropEffects.Move);
            };
            button.Drop += (_, e) => MoveButton(e.Data.GetData(typeof(string)) as string, item.Id);
            ButtonGrid.Children.Add(button); _rendered[item.Id] = (button, progress, loop, unavailable);
        }
        if (_draft != null)
        {
            var add = new Button { Margin = new Thickness(3), Width = 104, Height = 96, Icon = new SymbolIcon { Symbol = SymbolRegular.Add24 }, Content = T("Scene3DDirectorAddButton") };
            add.Click += (_, _) => AddButton(); ButtonGrid.Children.Add(add);
        }
    }
    private void UpdateRuntime()
    {
        if (!IsLoaded) return;
        OutputText.Text = _director.HasLoadError ? T("Scene3DDirectorLoadError") : _host.OutputUrl ?? _host.Error ?? T("Scene3DDirectorOffline");
        var shot = _camera.ActiveShot;
        CurrentText.Text = $"{shot?.Name ?? T("Scene3DDirectorNoShot")} · {T(_guide.IsUserTakenOver ? "Scene3DDirectorManual" : !_guide.CanAutoPlay ? "Scene3DDirectorPaused" : "Scene3DDirectorAuto")}";
        var layout = CurrentLayout;
        if (layout == null) return;
        foreach (var item in layout.Buttons)
        {
            if (!_rendered.TryGetValue(item.Id, out var view)) continue;
            view.Unavailable.Visibility = _director.IsAvailable(item) ? Visibility.Collapsed : Visibility.Visible;
            view.Button.IsEnabled = _draft != null || _director.IsAvailable(item);
            var active = _draft != null ? item.Id == _selectedButtonId :
                item.ActionType == DirectorActionType.Shot ? shot?.Id == item.TargetId : _director.IsActionActive(item);
            view.Button.Appearance = active ? ControlAppearance.Primary : ControlAppearance.Secondary;
            var progress = active && _draft == null && item.ActionType == DirectorActionType.Shot ? _camera.ActiveShotProgress : null;
            view.Progress.Visibility = progress.HasValue ? Visibility.Visible : Visibility.Collapsed;
            if (progress.HasValue) view.Progress.Value = progress.Value;
            view.Loop.Visibility = active && _draft == null && item.ActionType == DirectorActionType.Shot && _camera.ActiveShotIsLooping ? Visibility.Visible : Visibility.Collapsed;
        }
    }
    private void OnButtonClicked(string id)
    {
        var item = CurrentLayout?.Buttons.FirstOrDefault(b => b.Id == id);
        if (item == null) return;
        if (_draft == null) { _director.Execute(item); UpdateRuntime(); return; }
        SaveEditor(); _selectedButtonId = id; RefreshAll();
    }
    private void RefreshEditor()
    {
        var selected = SelectedButton;
        ButtonNameBox.Text = selected?.Name ?? "";
        var icons = new[] { SymbolRegular.Camera24, SymbolRegular.Play24, SymbolRegular.Stop24, SymbolRegular.ArrowUpRight24,
            SymbolRegular.Image24, SymbolRegular.FolderOpen24, SymbolRegular.ArrowReset24, SymbolRegular.Edit24 }
            .Select(symbol => new IconOption(symbol.ToString(), T("Scene3DIcon" + symbol), symbol)).ToList();
        if (selected?.Icon is { Length: > 0 } current && icons.All(icon => icon.Value != current))
            icons.Add(new(current, current, Enum.TryParse<SymbolRegular>(current, out var symbol) && Enum.IsDefined(symbol) ? symbol : SymbolRegular.Camera24));
        IconBox.ItemsSource = icons; IconBox.SelectedValue = selected?.Icon ?? "Camera24";
        ActionBox.SelectedValue = selected?.ActionType.ToString(); ColorBox.SelectedValue = selected?.AccentColor ?? "";
        FillTargets(selected?.ActionType ?? DirectorActionType.Shot, selected?.TargetId);
        ButtonNameBox.IsEnabled = ActionBox.IsEnabled = IconBox.IsEnabled = ColorBox.IsEnabled = selected != null;
    }
    private void FillTargets(DirectorActionType action, string? selected)
    {
        var targets = action switch
        {
            DirectorActionType.Shot => _camera.Shots.Select(s => new Option(s.Id, s.Name)).ToList(),
            DirectorActionType.Weather => _weather.Presets.Select(p => new Option(p.Id, p.Id switch
            { "clear" => T("Scene3DWeatherClear"), "rain" => T("Scene3DWeatherRain"), "snow" => T("Scene3DWeatherSnow"), _ => p.Name })).ToList(),
            DirectorActionType.ReplayCharacter => new[] { new Option("all", T("Scene3DDirectorAllCharacters")) }
                .Concat(Enumerable.Range(0, 5).Select(i => new Option(i.ToString(), T($"Scene3DDirectorShot{i + 1}")))).ToList(),
            _ => new List<Option>()
        };
        if (selected != null && targets.All(t => t.Value != selected)) targets.Add(new Option(selected, T("Scene3DDirectorUnavailable")));
        TargetBox.ItemsSource = targets; TargetBox.IsEnabled = SelectedButton != null && targets.Count > 0;
        TargetBox.SelectedValue = selected ?? targets.FirstOrDefault()?.Value;
    }
    private void SaveEditor()
    {
        if (_draft == null || CurrentLayout is not { } layout) return;
        layout.Name = LayoutNameBox.Text.Trim();
        if (SelectedButton is not { } button) return;
        button.Name = ButtonNameBox.Text.Trim(); button.Icon = IconBox.SelectedValue as string;
        if (Enum.TryParse<DirectorActionType>(ActionBox.SelectedValue as string, out var action)) button.ActionType = action;
        button.TargetId = TargetBox.SelectedValue as string;
        button.AccentColor = string.IsNullOrWhiteSpace(ColorBox.SelectedValue as string) ? null : (string)ColorBox.SelectedValue;
    }
    private void ActionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updating || SelectedButton is not { } button || !Enum.TryParse<DirectorActionType>(ActionBox.SelectedValue as string, out var action)) return;
        button.ActionType = action; button.TargetId = null; FillTargets(action, null);
    }
    private void ColumnsChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updating || _draft == null || CurrentLayout is not { } layout || ColumnsBox.SelectedIndex < 0) return;
        layout.Columns = ColumnsBox.SelectedIndex + 2; SaveEditor(); RefreshAll();
    }
    private void LayoutChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updating || LayoutBox.SelectedValue is not string id || id == _activeId) return;
        if (_draft != null) { SaveEditor(); _activeId = id; _selectedButtonId = null; RefreshAll(); }
        else _director.UpdateLayouts(_director.Layouts, id);
        if (_draft == null) { _activeId = id; RefreshAll(); }
    }
    private void Edit_Click(object sender, RoutedEventArgs e)
    {
        _normalHeight = ActualHeight > 0 ? ActualHeight : Height;
        Height = Math.Min(Math.Max(Height, 760), Math.Max(MinHeight, SystemParameters.WorkArea.Height));
        _draft = _director.Layouts.Select(l => l.Clone()).ToList(); _selectedButtonId = null; RefreshAll();
    }
    private void Cancel_Click(object sender, RoutedEventArgs e)
    { _draft = null; _activeId = _director.ActiveLayoutId; _selectedButtonId = null; Height = _normalHeight; RefreshAll(); }
    private void Save_Click(object sender, RoutedEventArgs e)
    {
        SaveEditor();
        if (_draft == null || !_director.UpdateLayouts(_draft, _activeId))
        { System.Windows.MessageBox.Show(T("Scene3DDirectorInvalid"), T("Scene3DDirectorTitle")); return; }
        _draft = null; _activeId = _director.ActiveLayoutId; _selectedButtonId = null; Height = _normalHeight; RefreshAll();
    }
    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        if (CurrentLayout is not { } layout) return;
        SaveEditor(); var defaults = _director.CreateDefaultLayout(); layout.Buttons = defaults.Buttons; layout.Columns = defaults.Columns;
        _selectedButtonId = null; RefreshAll();
    }
    private void AddButton()
    {
        if (CurrentLayout is not { } layout) return;
        SaveEditor(); var button = new DirectorPanelButton { Name = T("Scene3DDirectorNewButton"), Icon = "Camera24" };
        layout.Buttons.Add(button); _selectedButtonId = button.Id; RefreshAll();
    }
    private void CopyButton_Click(object sender, RoutedEventArgs e)
    {
        SaveEditor(); if (CurrentLayout is not { } layout || SelectedButton is not { } button) return;
        var copy = button.Clone(true); layout.Buttons.Insert(layout.Buttons.IndexOf(button) + 1, copy); _selectedButtonId = copy.Id; RefreshAll();
    }
    private void DeleteButton_Click(object sender, RoutedEventArgs e)
    { if (CurrentLayout is not { } layout || SelectedButton is not { } button) return; layout.Buttons.Remove(button); _selectedButtonId = null; RefreshAll(); }
    private void MoveButton(string? sourceId, string destinationId)
    {
        if (_draft == null || CurrentLayout is not { } layout || sourceId == destinationId) return;
        var source = layout.Buttons.FirstOrDefault(b => b.Id == sourceId); var destination = layout.Buttons.FirstOrDefault(b => b.Id == destinationId);
        if (source == null || destination == null) return;
        SaveEditor(); layout.Buttons.Remove(source); layout.Buttons.Insert(layout.Buttons.IndexOf(destination), source); RefreshAll();
    }
    private void NewLayout_Click(object sender, RoutedEventArgs e)
    {
        if (_draft == null) return; SaveEditor(); var layout = new DirectorPanelLayout { Name = T("Scene3DDirectorNewLayout") };
        _draft.Add(layout); _activeId = layout.Id; _selectedButtonId = null; RefreshAll();
    }
    private void CopyLayout_Click(object sender, RoutedEventArgs e)
    {
        if (_draft == null || CurrentLayout is not { } layout) return; SaveEditor(); var copy = layout.Clone(true);
        _draft.Add(copy); _activeId = copy.Id; _selectedButtonId = null; RefreshAll();
    }
    private void DeleteLayout_Click(object sender, RoutedEventArgs e)
    {
        if (_draft == null || _draft.Count <= 1 || CurrentLayout is not { } layout) return;
        _draft.Remove(layout); _activeId = _draft[0].Id; _selectedButtonId = null; RefreshAll();
    }
    private void Stop_Click(object sender, RoutedEventArgs e) => _director.Execute(new DirectorPanelButton { ActionType = DirectorActionType.Stop });
    private void Resume_Click(object sender, RoutedEventArgs e) => _director.Execute(new DirectorPanelButton { ActionType = DirectorActionType.ResumeAutomatic });

    [StructLayout(LayoutKind.Sequential)] private struct NativePoint { public int X, Y; }
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(NativePoint point, uint flags);
    private void RestoreBoundsSafely(DirectorWindowBounds saved)
    {
        Width = double.IsFinite(saved.Width) ? Math.Clamp(saved.Width, MinWidth, Math.Max(MinWidth, SystemParameters.VirtualScreenWidth)) : 400;
        Height = double.IsFinite(saved.Height) ? Math.Clamp(saved.Height, MinHeight, Math.Max(MinHeight, SystemParameters.VirtualScreenHeight)) : 480;
        Topmost = saved.Topmost;
        if (saved.Left is not { } left || saved.Top is not { } top || !double.IsFinite(left) || !double.IsFinite(top)) return;
        var dpi = VisualTreeHelper.GetDpi(this);
        var point = new NativePoint { X = (int)((left + Width / 2) * dpi.DpiScaleX), Y = (int)((top + 20) * dpi.DpiScaleY) };
        if (MonitorFromPoint(point, 0) == IntPtr.Zero) return;
        WindowStartupLocation = WindowStartupLocation.Manual; Left = left; Top = top;
    }
}
