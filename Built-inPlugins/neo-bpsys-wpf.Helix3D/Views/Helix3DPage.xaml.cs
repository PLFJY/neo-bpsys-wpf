using System.Windows;
using System.Windows.Controls;
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using neo_bpsys_wpf.Core.Abstractions.Services;
using neo_bpsys_wpf.Core.Attributes;
using neo_bpsys_wpf.Core.Models.FrontedLayout.Registrations;
using neo_bpsys_wpf.Helix3D.Services;
using Wpf.Ui.Controls;
using Button = System.Windows.Controls.Button;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxResult = System.Windows.MessageBoxResult;

namespace neo_bpsys_wpf.Helix3D.Views;

/// <summary>Helix3D backend page: rendering settings, character assets and 3D packages.</summary>
[BackendPageInfo("D3E1B5A2-0D2B-44A5-9C73-2F813A2E59B7", "Helix3D", SymbolRegular.Cube24)]
public partial class Helix3DPage : Page
{
    private readonly Helix3DSettingsService _settings;
    private readonly AssetLibraryService _assets;
    private readonly PackageService _packages;
    private readonly IFrontedWindowService _windows;
    private readonly IFrontedWindowRegistry _windowRegistry;
    private CharacterCatalog? _catalog;
    private bool _loaded;
    private bool _advancedReady;
    private bool _assetsReady;
    private RenderQualitySettings _advanced = new();
    private AssetEntry? _selectedAsset;
    private bool _assetsHooked;
    private bool _characterBusy;
    private bool _updatingPackageSelection;
    private readonly ILogger<Helix3DPage> _log = PluginLogger.For<Helix3DPage>();

    private void LogError(string message, Exception exception) =>
        _log.LogError(exception, "[Helix3D] {Message}", message);

    private void LogWarning(string message) =>
        _log.LogWarning("[Helix3D] {Message}", message);

    /// <summary>Create the page from plugin services.</summary>
    public Helix3DPage(Helix3DSettingsService settings, AssetLibraryService assets, PackageService packages, IFrontedWindowService windows,
        IFrontedWindowRegistry windowRegistry)
    {
        _settings = settings;
        _assets = assets;
        _packages = packages;
        _windows = windows;
        _windowRegistry = windowRegistry;
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!_assetsHooked)
        {
            _assets.Changed += OnAssetLibraryChanged;
            _assetsHooked = true;
        }
        if (_loaded)
        {
            UpdateCharacterRows();
            await RefreshAssetsAsync();
            return;
        }
        _loaded = true;
        CmbResolution.ItemsSource = new[] { "720p", "1080p", "1440p" };
        CmbFps.ItemsSource = new[] { 24, 30, 60, 120 };
        CmbQuality.ItemsSource = new[] { "低", "中", "高", "超高" };
        CmbAntiAliasing.ItemsSource = new[] { "关闭", "FXAA", "SMAA" };
        CmbShadows.ItemsSource = new[] { "低（无阴影）", "中（HARD）", "高（PCF）", "超高（SOFT）" };
        CmbAssetKind.ItemsSource = new AssetFilter[]
        {
            new("全部", null), new("模型", AssetKind.Model), new("场景", AssetKind.Scene), new("着色器", AssetKind.Shader),
            new("光照", AssetKind.Lighting), new("动画", AssetKind.Animation), new("贴图", AssetKind.Texture),
        };
        CmbAssetKind.SelectedIndex = 0;
        BindSettings();
        await RefreshAsync();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (!_assetsHooked) return;
        _assets.Changed -= OnAssetLibraryChanged;
        _assetsHooked = false;
    }

    private void OnAssetLibraryChanged()
    {
        if (!_loaded) return;
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (_characterBusy) return;
            UpdateCharacterRows();
            _ = RefreshAssetsAsync();
        });
    }

    private void BindSettings()
    {
        var s = _settings.Settings;
        TxtLibrary.Text = s.AssetLibraryPath;
        CmbResolution.SelectedIndex = (int)s.Resolution;
        CmbFps.SelectedItem = s.MaxFps;
        if (CmbFps.SelectedItem is null) CmbFps.SelectedItem = 60;
        CmbQuality.SelectedIndex = (int)s.Graphics.Quality;
        CmbAntiAliasing.SelectedIndex = (int)s.Graphics.AntiAliasing;
        CmbShadows.SelectedIndex = ShadowIndex(s.Graphics.Shadows);
        ChkSsao.IsChecked = s.Graphics.SsaoEnabled;
        ChkBloom.IsChecked = s.Graphics.BloomEnabled;
        ChkDebugMode.IsChecked = s.DebugMode;
        SldExposure.Value = Math.Clamp(s.Graphics.Exposure, SldExposure.Minimum, SldExposure.Maximum);
        TxtExposureValue.Text = s.Graphics.Exposure.ToString("0.00");
        SldExposure.ValueChanged += (_, _) => TxtExposureValue.Text = SldExposure.Value.ToString("0.00");
    }

    private async Task RefreshAsync()
    {
        await _assets.InitializeAsync();
        _catalog = _assets.LoadCatalog();
        UpdateCharacterRows();
        await RefreshPackagesAsync();
        await RefreshGraphicsScopesAsync();
        await RefreshAssetsAsync();
        _advancedReady = true;
        _assetsReady = true;
        LoadGraphicsScope();
    }

    private async Task RefreshPackagesAsync()
    {
        var packages = await _packages.ListAsync();
        var selectedId = (LstPackages.SelectedItem as Helix3DPackage)?.Id;
        _updatingPackageSelection = true;
        LstPackages.ItemsSource = packages;
        TxtPackageCount.Text = $"3D 包 · {packages.Count}";
        if (selectedId is not null)
            LstPackages.SelectedItem = packages.FirstOrDefault(p => p.Id == selectedId);
        _updatingPackageSelection = false;
        UpdatePackageDetails();
    }

    private void OnPackageSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdatePackageDetails();
        if (!_updatingPackageSelection && LstPackages.SelectedItem is Helix3DPackage package)
            TxtPackageStatus.Text = "已选择 " + package.Name;
    }

    private void SelectPackage(string id)
    {
        LstPackages.SelectedItem = (LstPackages.ItemsSource as IEnumerable<Helix3DPackage>)?.FirstOrDefault(p => p.Id == id);
    }

    private void UpdatePackageDetails()
    {
        if (LstPackages.SelectedItem is not Helix3DPackage package)
        {
            TxtPackageName.Text = "未选择 3D 包";
            TxtPackageMeta.Text = "";
            TxtPackageSummary.Text = "";
            BtnOpenEditor.IsEnabled = false;
            BtnActivate.IsEnabled = false;
            return;
        }
        var scene = package.Scene;
        var isActive = string.Equals(_settings.Settings.ActivePackageId, package.Id, StringComparison.Ordinal);
        TxtPackageName.Text = package.Name;
        TxtPackageMeta.Text = $"ID：{package.Id} · 更新于 {package.UpdatedUtc.ToLocalTime():yyyy-MM-dd HH:mm}"
            + (isActive ? " · 当前使用" : "")
            + (string.IsNullOrWhiteSpace(package.Description) ? "" : "\n" + package.Description);
        TxtPackageSummary.Text =
            $"模型 {scene.Models.Count} · 光源 {scene.Lights.Count} · 相机 {scene.CameraShots.Count}\n"
            + $"着色器 {scene.Shaders.Count} · 画面渲染器 {scene.Renderers.Count}\n"
            + $"动作 {scene.Animations.Count} · 关键帧片段 {scene.Keyframes.Count} · 分组 {scene.Groups.Count}\n"
            + $"附带资产 {package.AssetIds.Count} 项";
        BtnOpenEditor.IsEnabled = true;
        BtnActivate.IsEnabled = true;
    }

    private async Task RefreshGraphicsScopesAsync(string? preferPackageId = null)
    {
        var packages = await _packages.ListAsync();
        var scopes = new List<GraphicsScopeItem> { new("全局", null) };
        scopes.AddRange(packages.Select(p => new GraphicsScopeItem("3D 包 · " + p.Name, p)));
        _advancedReady = false;
        CmbGraphicsScope.ItemsSource = scopes;
        CmbGraphicsScope.SelectedItem = scopes.FirstOrDefault(s => s.Package?.Id == preferPackageId) ?? scopes[0];
        _advancedReady = true;
    }

    private void LoadGraphicsScope()
    {
        if (CmbGraphicsScope.SelectedItem is not GraphicsScopeItem scope) return;
        var source = scope.Package is null ? _settings.Settings.Graphics : scope.Package.Scene.GraphicsOverride ?? _settings.Settings.Graphics;
        _advanced = source.Clone();
        BuildAdvancedEditor(_advanced);
        TxtAdvancedStatus.Text = scope.Package is null ? "正在编辑全局设置。" : $"正在编辑“{scope.Package.Name}”的独立设置。";
    }

    private void OnGraphicsScopeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_advancedReady) LoadGraphicsScope();
    }

    private void BuildAdvancedEditor(RenderQualitySettings t)
    {
        AdvancedFields.Children.Clear();
        AddEnum("画质档位", t.Quality, v => t.Quality = v, ["低", "中", "高", "超高"]);
        AddEnum("抗锯齿", t.AntiAliasing, v => t.AntiAliasing = v, ["关闭", "FXAA", "SMAA"]);
        AddEnum("阴影质量", t.Shadows, v => t.Shadows = v, ["关闭", "低", "中", "高", "超高"]);
        AddToggle("环境光遮蔽", t.SsaoEnabled, v => t.SsaoEnabled = v);
        AddEnum("SSAO 质量", t.SsaoQuality, v => t.SsaoQuality = v, ["低", "中", "高", "超高"]);
        AddFloat("渲染比例", t.RenderScale, 0.5f, 1.5f, 0.05f, v => t.RenderScale = v);
        AddFloat("SSAO 强度", t.SsaoIntensity, 0f, 3f, 0.01f, v => t.SsaoIntensity = v);
        AddFloat("SSAO 半径", t.SsaoRadius, 0.1f, 2f, 0.01f, v => t.SsaoRadius = v);
        AddFloat("SSAO 偏移", t.SsaoBias, 0f, 0.1f, 0.001f, v => t.SsaoBias = v, "0.000");
        AddFloat("SSAO 幂次", t.SsaoPower, 0.5f, 4f, 0.05f, v => t.SsaoPower = v);
        AddInt("SSAO 采样数", t.SsaoSamples, 4, 64, 4, v => t.SsaoSamples = v);
        AddToggle("SSAO 半分辨率", t.SsaoHalfResolution, v => t.SsaoHalfResolution = v);
        AddToggle("SSAO 模糊", t.SsaoBlur, v => t.SsaoBlur = v);
        AddToggle("辉光", t.BloomEnabled, v => t.BloomEnabled = v);
        AddFloat("辉光强度", t.BloomIntensity, 0f, 0.8f, 0.01f, v => t.BloomIntensity = v);
        AddFloat("辉光阈值", t.BloomThreshold, 0.2f, 3f, 0.05f, v => t.BloomThreshold = v);
        AddInt("辉光模糊轮数", t.BloomBlurPasses, 1, 10, 1, v => t.BloomBlurPasses = v);
        AddInt("辉光降采样", t.BloomDownsample, 1, 4, 1, v => t.BloomDownsample = v);
        AddFloat("曝光", t.Exposure, 0.2f, 2.5f, 0.05f, v => t.Exposure = v);
        AddInt("透明模式 0/1", t.TransparentMode, 0, 1, 1, v => t.TransparentMode = v);
    }

    private void AddEnum<T>(string label, T value, Action<T> setter, string[] names) where T : struct, Enum
    {
        var values = Enum.GetValues<T>();
        var row = FieldRow(label);
        var combo = new ComboBox { Width = 156, ItemsSource = names, SelectedIndex = Math.Max(0, Array.IndexOf(values, value)) };
        combo.SelectionChanged += (_, _) => { if (combo.SelectedIndex >= 0) setter(values[combo.SelectedIndex]); };
        row.Children.Add(combo);
        AdvancedFields.Children.Add(row);
    }

    private void AddToggle(string label, bool value, Action<bool> setter)
    {
        var row = FieldRow(label);
        var check = new CheckBox { IsChecked = value, Content = "开启", VerticalAlignment = VerticalAlignment.Center };
        check.Checked += (_, _) => setter(true);
        check.Unchecked += (_, _) => setter(false);
        row.Children.Add(check);
        AdvancedFields.Children.Add(row);
    }

    private void AddFloat(string label, float value, float min, float max, float tick, Action<float> setter, string format = "0.00")
    {
        var row = FieldRow(label);
        var readout = new TextBlock { Width = 50, VerticalAlignment = VerticalAlignment.Center };
        var slider = new Slider
        {
            Width = 150, Minimum = min, Maximum = max, TickFrequency = tick, SmallChange = tick, LargeChange = tick,
            IsSnapToTickEnabled = true, Value = Math.Clamp(value, min, max), VerticalAlignment = VerticalAlignment.Center,
        };
        readout.Text = slider.Value.ToString(format);
        slider.ValueChanged += (_, _) => { setter((float)slider.Value); readout.Text = slider.Value.ToString(format); };
        row.Children.Add(slider);
        row.Children.Add(readout);
        AdvancedFields.Children.Add(row);
    }

    private void AddInt(string label, int value, int min, int max, int tick, Action<int> setter)
    {
        var row = FieldRow(label);
        var readout = new TextBlock { Width = 40, VerticalAlignment = VerticalAlignment.Center };
        var slider = new Slider
        {
            Width = 160, Minimum = min, Maximum = max, TickFrequency = tick, SmallChange = tick, LargeChange = tick,
            IsSnapToTickEnabled = true, Value = Math.Clamp(value, min, max), VerticalAlignment = VerticalAlignment.Center,
        };
        readout.Text = ((int)slider.Value).ToString();
        slider.ValueChanged += (_, _) => { var v = (int)Math.Round(slider.Value); setter(v); readout.Text = v.ToString(); };
        row.Children.Add(slider);
        row.Children.Add(readout);
        AdvancedFields.Children.Add(row);
    }

    private static StackPanel FieldRow(string label) => new()
    {
        Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 16, 7),
        Children = { new TextBlock { Text = label, Width = 122, VerticalAlignment = VerticalAlignment.Center } },
    };

    private void OnResetAdvanced(object sender, RoutedEventArgs e)
    {
        var quality = _advanced.Quality;
        _advanced = new RenderQualitySettings();
        _advanced.Apply(quality);
        BuildAdvancedEditor(_advanced);
        TxtAdvancedStatus.Text = "已载入画质档位默认值，保存后生效。";
    }

    private async void OnSaveAdvanced(object sender, RoutedEventArgs e)
    {
        if (CmbGraphicsScope.SelectedItem is not GraphicsScopeItem scope) return;
        try
        {
            if (scope.Package is Helix3DPackage package)
            {
                package.Scene.GraphicsOverride = _advanced.Clone();
                await _packages.SaveAsync(package);
                TxtAdvancedStatus.Text = $"已保存“{package.Name}”的独立设置。";
            }
            else
            {
                var s = _settings.Settings;
                s.Graphics = _advanced.Clone();
                s.ShadowEnabled = s.Graphics.Shadows != ShadowQuality.Off;
                await _settings.SaveAsync();
                CmbQuality.SelectedIndex = (int)s.Graphics.Quality;
                CmbAntiAliasing.SelectedIndex = (int)s.Graphics.AntiAliasing;
                CmbShadows.SelectedIndex = ShadowIndex(s.Graphics.Shadows);
                ChkSsao.IsChecked = s.Graphics.SsaoEnabled;
                ChkBloom.IsChecked = s.Graphics.BloomEnabled;
                SldExposure.Value = Math.Clamp(s.Graphics.Exposure, SldExposure.Minimum, SldExposure.Maximum);
                TxtAdvancedStatus.Text = "已保存全局设置，重新打开 3D 窗口后生效。";
            }
        }
        catch (Exception ex) { LogError("保存渲染设置失败", ex); TxtAdvancedStatus.Text = "保存失败：" + ex.Message; }
    }

    private static string KindLabel(AssetKind kind) => kind switch
    {
        AssetKind.Model => "模型", AssetKind.Scene => "场景", AssetKind.Shader => "着色器",
        AssetKind.Lighting => "光照", AssetKind.Animation => "动画", _ => "贴图",
    };

    private async Task RefreshAssetsAsync()
    {
        var filter = CmbAssetKind.SelectedItem as AssetFilter;
        var rows = _assets.Assets
            .Where(a => !(a.Kind == AssetKind.Model && a.Source.StartsWith("catalog:", StringComparison.Ordinal)))
            .Where(a => filter?.Kind is null || a.Kind == filter.Kind)
            .OrderBy(a => a.Kind).ThenBy(a => a.Name)
            .Select(a => new AssetRow(a)).ToArray();
        LstAssets.ItemsSource = rows;
        var selected = _selectedAsset is null ? null : rows.FirstOrDefault(r => r.Entry.Id == _selectedAsset.Id);
        LstAssets.SelectedItem = selected;
        if (selected is null)
        {
            _selectedAsset = null;
            TxtAssetInfo.Text = $"共 {rows.Length} 项资产";
            TxtAssetContent.Text = "";
            TxtAssetContent.IsEnabled = false;
            BtnSaveAssetText.IsEnabled = false;
        }
    }

    private async void OnAssetKindChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_assetsReady) await RefreshAssetsAsync();
    }

    private async void OnAssetSelected(object sender, SelectionChangedEventArgs e)
    {
        if (LstAssets.SelectedItem is not AssetRow row) return;
        _selectedAsset = row.Entry;
        var path = _assets.ResolvePath(row.Entry);
        TxtAssetInfo.Text = $"{KindLabel(row.Entry.Kind)} · {row.Entry.Name}\n{path}";
        TxtAssetStatus.Text = row.Entry.IsBuiltin ? "内置资产为只读。" : "";
        var text = IsTextAsset(row.Entry) && File.Exists(path);
        TxtAssetContent.IsEnabled = text;
        BtnSaveAssetText.IsEnabled = text && !row.Entry.IsBuiltin;
        if (!text)
        {
            TxtAssetContent.Text = IsTextAsset(row.Entry) ? "文件不存在。" : "二进制资产可重命名，或打开目录后替换文件。";
            return;
        }
        try { TxtAssetContent.Text = await _assets.ReadTextAsync(row.Entry); }
        catch (Exception ex) { LogError("读取资产内容失败", ex); TxtAssetContent.Text = "读取失败：" + ex.Message; }
    }

    private static bool IsTextAsset(AssetEntry e)
    {
        if (e.Kind == AssetKind.Shader) return true;
        var ext = Path.GetExtension(e.RelativePath).ToLowerInvariant();
        return ext is ".json" or ".xml" or ".txt" or ".glsl" or ".hlsl" or ".wgsl" or ".fx" or ".frag" or ".vert" or ".material";
    }

    private async void OnSaveAssetText(object sender, RoutedEventArgs e)
    {
        if (_selectedAsset is null || _selectedAsset.IsBuiltin || !IsTextAsset(_selectedAsset)) return;
        try { await _assets.UpdateTextAsync(_selectedAsset, TxtAssetContent.Text); TxtAssetStatus.Text = "已保存。"; }
        catch (Exception ex) { LogError("保存资产内容失败", ex); TxtAssetStatus.Text = "保存失败：" + ex.Message; }
    }

    private async void OnImportAsset(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Multiselect = true, Title = "导入资产",
            Filter = "支持的资产|*.glb;*.gltf;*.obj;*.fbx;*.stl;*.ply;*.dae;*.3ds;*.png;*.jpg;*.jpeg;*.webp;*.bmp;*.tga;*.fx;*.frag;*.vert;*.glsl;*.hlsl;*.wgsl;*.json|所有文件|*.*",
        };
        if (dialog.ShowDialog() != true) return;
        var done = 0;
        try
        {
            foreach (var file in dialog.FileNames)
            {
                var kind = GuessAssetKind(Path.GetExtension(file));
                await _assets.ImportAsync(file, kind, Path.GetFileNameWithoutExtension(file));
                done++;
            }
            await RefreshAssetsAsync();
            TxtAssetStatus.Text = $"已导入 {done} 项。";
        }
        catch (Exception ex) { LogError("导入资产失败", ex); TxtAssetStatus.Text = $"已导入 {done} 项，失败：" + ex.Message; }
    }

    private static AssetKind GuessAssetKind(string extension) => extension.ToLowerInvariant() switch
    {
        ".glb" or ".gltf" or ".obj" or ".fbx" or ".stl" or ".ply" or ".dae" or ".3ds" => AssetKind.Model,
        ".fx" or ".frag" or ".vert" or ".glsl" or ".hlsl" or ".wgsl" => AssetKind.Shader,
        _ => AssetKind.Texture,
    };

    private void OnOpenAssetDir(object sender, RoutedEventArgs e)
    {
        try
        {
            var dir = _selectedAsset is null ? _assets.Root : _assets.ResolveDirectory(_selectedAsset);
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { dir }, UseShellExecute = true });
        }
        catch (Exception ex) { LogError("打开资产目录失败", ex); TxtAssetStatus.Text = "无法打开目录：" + ex.Message; }
    }

    private async void OnRenameAsset(object sender, RoutedEventArgs e)
    {
        if (_selectedAsset is null) return;
        if (_selectedAsset.IsBuiltin) { TxtAssetStatus.Text = "内置资产不可重命名。"; return; }
        var name = PromptText("重命名资产", _selectedAsset.Name);
        if (string.IsNullOrWhiteSpace(name)) return;
        try { await _assets.RenameAsync(_selectedAsset, name.Trim()); await RefreshAssetsAsync(); TxtAssetStatus.Text = "已重命名。"; }
        catch (Exception ex) { LogError("重命名资产失败", ex); TxtAssetStatus.Text = "重命名失败：" + ex.Message; }
    }

    private async void OnDeleteAsset(object sender, RoutedEventArgs e)
    {
        if (_selectedAsset is null) return;
        if (_selectedAsset.IsBuiltin) { TxtAssetStatus.Text = "内置资产不可删除。"; return; }
        if (MessageBox.Show($"删除资产“{_selectedAsset.Name}”？", "Helix3D", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
        try
        {
            var id = _selectedAsset.Id;
            await _assets.DeleteAsync(id);
            _selectedAsset = null;
            await RefreshAssetsAsync();
            TxtAssetStatus.Text = "已删除。";
        }
        catch (Exception ex) { LogError("删除资产失败", ex); TxtAssetStatus.Text = "删除失败：" + ex.Message; }
    }

    private string? PromptText(string title, string initial)
    {
        var box = new TextBox { Text = initial, Margin = new Thickness(0, 0, 0, 10), Padding = new Thickness(6, 4, 6, 4) };
        var ok = new Button { Content = "确定", Width = 72, IsDefault = true, Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "取消", Width = 72, IsCancel = true };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Children = { ok, cancel } };
        var panel = new StackPanel { Margin = new Thickness(16), Children = { box, buttons } };
        var window = new Window
        {
            Title = title, Width = 360, Height = 170, ResizeMode = ResizeMode.NoResize, Owner = Window.GetWindow(this),
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = panel,
        };
        ok.Click += (_, _) => { window.DialogResult = true; };
        box.Loaded += (_, _) => { box.Focus(); box.SelectAll(); };
        return window.ShowDialog() == true ? box.Text : null;
    }

    private sealed record GraphicsScopeItem(string Label, Helix3DPackage? Package)
    {
        public override string ToString() => Label;
    }

    private sealed record AssetFilter(string Label, AssetKind? Kind)
    {
        public override string ToString() => Label;
    }

    private sealed record AssetRow(AssetEntry Entry)
    {
        public override string ToString() => $"{KindLabel(Entry.Kind)} · {Entry.Name}";
    }

    private sealed class CharacterRow(CharacterCatalogEntry character, string status)
    {
        public CharacterCatalogEntry Character { get; } = character;
        public string Name => CharacterName(Character);
        public string Camp => CampLabel(Character.Camp);
        public string Status { get; } = status;
    }

    private void OnBrowse(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "选择 Helix3D 资产库" };
        if (Directory.Exists(TxtLibrary.Text)) dialog.InitialDirectory = TxtLibrary.Text;
        if (dialog.ShowDialog() == true) TxtLibrary.Text = dialog.FolderName;
    }

    private async void OnApplyLibrary(object sender, RoutedEventArgs e)
    {
        var target = TxtLibrary.Text.Trim();
        if (string.IsNullOrWhiteSpace(target) || Path.GetFullPath(target) == Path.GetFullPath(_assets.Root)) { TxtStatus.Text = "路径未变化"; return; }
        if (MessageBox.Show("将一次性移动资产库内全部文件。迁移期间请勿关闭软件。", "迁移资产库", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
        try
        {
            var moved = await _assets.MoveLibraryAsync(target);
            TxtLibrary.Text = _assets.Root;
            TxtStatus.Text = $"已迁移 {moved} 个文件。";
        }
        catch (Exception ex)
        {
            LogError("迁移资产库失败", ex);
            MessageBox.Show(ex.Message, "迁移失败", MessageBoxButton.OK, MessageBoxImage.Error);
            TxtLibrary.Text = _assets.Root;
        }
    }

    private async void OnSaveSettings(object sender, RoutedEventArgs e)
    {
        var s = _settings.Settings;
        s.Resolution = (ResolutionPreset)Math.Max(0, CmbResolution.SelectedIndex);
        s.MaxFps = CmbFps.SelectedItem is int fps ? fps : 60;
        var previous = s.Graphics.Quality;
        var selected = (QualityLevel)Math.Max(0, CmbQuality.SelectedIndex);
        if (selected != previous) s.Graphics.Apply(selected);
        s.Graphics.AntiAliasing = (AntiAliasingMode)Math.Max(0, CmbAntiAliasing.SelectedIndex);
        s.Graphics.Exposure = (float)SldExposure.Value;
        s.Graphics.Shadows = (ShadowQuality)Math.Clamp(CmbShadows.SelectedIndex + 1, 1, 4);
        s.ShadowEnabled = s.Graphics.Shadows != ShadowQuality.Off;
        s.Graphics.SsaoEnabled = ChkSsao.IsChecked == true;
        s.Graphics.BloomEnabled = ChkBloom.IsChecked == true;
        s.DebugMode = ChkDebugMode.IsChecked == true;
        await _settings.SaveAsync();
        LoadGraphicsScope();
        TxtStatus.Text = "设置已保存，分辨率、帧率上限与调试信息立即生效，其余渲染项重新打开3D窗口后生效。";
    }

    private static int ShadowIndex(ShadowQuality quality) =>
        Math.Clamp((int)quality - (int)ShadowQuality.Low, 0, 3);

    private void UpdateCharacterRows(string? preferredId = null, IReadOnlyDictionary<string, string>? statuses = null)
    {
        var installed = _assets.InstalledCharacterIds;
        var selectedId = preferredId ?? (LstCharacters.SelectedItem as CharacterRow)?.Character.CharacterId;
        var characters = _catalog?.Characters ?? [];
        var rows = characters.Select(c =>
        {
            var status = installed.Contains(c.CharacterId) ? "已下载" : "未下载";
            if (statuses?.TryGetValue(c.CharacterId, out var custom) == true) status = custom;
            return new CharacterRow(c, status);
        }).ToList();
        LstCharacters.ItemsSource = rows;
        LstCharacters.SelectedItem = rows.FirstOrDefault(r => r.Character.CharacterId == selectedId) ?? rows.FirstOrDefault();
        TxtCharacterSummary.Text = $"共 {characters.Count} 个角色 · 已下载 {installed.Count} 个";
    }

    private void SetCharacterBusy(bool busy)
    {
        _characterBusy = busy;
        LstCharacters.IsEnabled = !busy;
        BtnDownload.IsEnabled = !busy;
        BtnValidate.IsEnabled = !busy;
        BtnDownloadAll.IsEnabled = !busy;
        BtnValidateAll.IsEnabled = !busy;
        BtnClean.IsEnabled = !busy;
        BtnCleanAll.IsEnabled = !busy;
    }

    private static string CampLabel(string camp) =>
        camp.StartsWith("Hun", StringComparison.OrdinalIgnoreCase) ? "监管" : "求生";

    private static string CharacterName(CharacterCatalogEntry c) => c.DisplayName;

    private void OnCharacterSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_characterBusy || LstCharacters.SelectedItem is not CharacterRow row) return;
        TxtStatus.Text = $"{row.Name} · {row.Camp} · {row.Status}";
    }

    private async void OnDownload(object sender, RoutedEventArgs e)
    {
        if (_characterBusy) return;
        if (LstCharacters.SelectedItem is not CharacterRow row) { TxtStatus.Text = "请先选择角色。"; return; }
        var character = row.Character;
        SetCharacterBusy(true);
        try
        {
            var progress = new Progress<(int Done, int Total, string Message)>(p =>
            {
                DownloadProgress.Maximum = Math.Max(1, p.Total);
                DownloadProgress.Value = p.Done;
                TxtStatus.Text = $"{CharacterName(character)} · {p.Message}";
            });
            await _assets.DownloadCharacterAsync(character, progress);
            TxtStatus.Text = $"{CharacterName(character)} 已下载。";
        }
        catch (Exception ex) { LogError("下载角色模型失败", ex); TxtStatus.Text = "下载失败：" + ex.Message; }
        finally
        {
            DownloadProgress.Value = 0;
            SetCharacterBusy(false);
            UpdateCharacterRows(character.CharacterId);
        }
    }

    private async void OnValidate(object sender, RoutedEventArgs e)
    {
        if (_characterBusy) return;
        if (LstCharacters.SelectedItem is not CharacterRow row) { TxtStatus.Text = "请先选择角色。"; return; }
        SetCharacterBusy(true);
        TxtStatus.Text = "正在校验…";
        try
        {
            var report = await _assets.ValidateCharacterAsync(row.Character.CharacterId);
            var map = new Dictionary<string, string> { [row.Character.CharacterId] = report.IsComplete ? "完整" : "异常" };
            UpdateCharacterRows(row.Character.CharacterId, map);
            TxtStatus.Text = $"{row.Name} · {report.Summary}" + (report.Problems.Count > 0 ? " · " + string.Join("；", report.Problems.Take(3)) : "");
        }
        catch (Exception ex) { LogError("校验角色模型失败", ex); TxtStatus.Text = "校验失败：" + ex.Message; }
        finally { SetCharacterBusy(false); }
    }

    private async void OnDownloadAll(object sender, RoutedEventArgs e)
    {
        if (_characterBusy) return;
        var pending = (_catalog?.Characters ?? []).Where(c => _assets.FindCharacter(c.CharacterId) is null).ToList();
        if (pending.Count == 0) { TxtStatus.Text = "所有角色均已下载。"; return; }
        SetCharacterBusy(true);
        var done = 0;
        var failed = 0;
        try
        {
            for (var i = 0; i < pending.Count; i++)
            {
                var character = pending[i];
                TxtStatus.Text = $"下载 {CharacterName(character)}（{i + 1}/{pending.Count}）";
                var progress = new Progress<(int Done, int Total, string Message)>(p =>
                {
                    DownloadProgress.Maximum = Math.Max(1, p.Total);
                    DownloadProgress.Value = p.Done;
                    TxtStatus.Text = $"{CharacterName(character)} · {p.Message}";
                });
                try
                {
                    await _assets.DownloadCharacterAsync(character, progress);
                    done++;
                }
                catch { failed++; }
                UpdateCharacterRows(character.CharacterId);
            }
            TxtStatus.Text = failed == 0 ? $"已下载 {done} 个角色。" : $"已下载 {done} 个角色，{failed} 个失败。可重试下载。";
        }
        finally
        {
            DownloadProgress.Value = 0;
            SetCharacterBusy(false);
            UpdateCharacterRows();
        }
    }

    private async void OnValidateAll(object sender, RoutedEventArgs e)
    {
        if (_characterBusy) return;
        var installed = _assets.InstalledCharacterIds;
        var targets = (_catalog?.Characters ?? []).Where(c => installed.Contains(c.CharacterId)).ToList();
        if (targets.Count == 0) { TxtStatus.Text = "尚未下载角色。"; return; }
        SetCharacterBusy(true);
        var ok = 0;
        var bad = 0;
        var statuses = new Dictionary<string, string>();
        try
        {
            foreach (var character in targets)
            {
                TxtStatus.Text = $"校验 {CharacterName(character)}…";
                try
                {
                    var report = await _assets.ValidateCharacterAsync(character.CharacterId);
                    statuses[character.CharacterId] = report.IsComplete ? "完整" : "异常";
                    if (report.IsComplete) ok++; else bad++;
                }
                catch { statuses[character.CharacterId] = "异常"; bad++; }
            }
            UpdateCharacterRows(statuses: statuses);
            TxtStatus.Text = bad == 0 ? $"已校验 {ok} 个角色，全部完整。" : $"已校验 {targets.Count} 个角色，{bad} 个异常。";
        }
        finally { SetCharacterBusy(false); }
    }

    private async void OnCleanBroken(object sender, RoutedEventArgs e)
    {
        if (_characterBusy) return;
        if (MessageBox.Show("清理下载残留和缺失文件的角色？", "Helix3D", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        SetCharacterBusy(true);
        try
        {
            var count = await _assets.CleanCharactersAsync();
            UpdateCharacterRows();
            TxtStatus.Text = $"已清理 {count} 个残缺模型或残留文件。";
        }
        catch (Exception ex) { LogError("清理下载残留失败", ex); TxtStatus.Text = "清理失败：" + ex.Message; }
        finally { SetCharacterBusy(false); }
    }

    private async void OnClean(object sender, RoutedEventArgs e)
    {
        if (_characterBusy) return;
        if (MessageBox.Show("清理全部已下载角色模型？", "Helix3D", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        SetCharacterBusy(true);
        try
        {
            var count = await _assets.ClearCharactersAsync();
            UpdateCharacterRows();
            TxtStatus.Text = $"已清理 {count} 个模型及残留文件。";
        }
        catch (Exception ex) { LogError("清理角色模型失败", ex); TxtStatus.Text = "清理失败：" + ex.Message; }
        finally { SetCharacterBusy(false); }
    }

    private async void OnNewPackage(object sender, RoutedEventArgs e)
    {
        var name = "新3D包 " + DateTime.Now.ToString("MM-dd HH:mm");
        var package = await _packages.CreateAsync(name);
        await RefreshPackagesAsync();
        await RefreshGraphicsScopesAsync(package.Id);
        LoadGraphicsScope();
        SelectPackage(package.Id);
        TxtPackageStatus.Text = $"已创建 {package.Name}";
    }

    private async void OnActivate(object sender, RoutedEventArgs e)
    {
        if (LstPackages.SelectedItem is not Helix3DPackage package) return;
        await _packages.SetActiveAsync(package.Id);
        await RefreshPackagesAsync();
        TxtPackageStatus.Text = $"当前3D包：{package.Name}";
    }

    private async void OnDeletePackage(object sender, RoutedEventArgs e)
    {
        if (LstPackages.SelectedItem is not Helix3DPackage package || package.Id == "default") return;
        if (MessageBox.Show($"删除“{package.Name}”？", "Helix3D", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
        await _packages.DeleteAsync(package.Id);
        await RefreshPackagesAsync();
    }

    private async void OnExport(object sender, RoutedEventArgs e)
    {
        if (LstPackages.SelectedItem is not Helix3DPackage package) return;
        var dialog = new Microsoft.Win32.SaveFileDialog { Filter = "Helix3D 包 (*.bp3d)|*.bp3d", FileName = package.Name + ".bp3d" };
        if (dialog.ShowDialog() != true) return;
        try { await _packages.ExportAsync(package, dialog.FileName); TxtPackageStatus.Text = "已导出 " + Path.GetFileName(dialog.FileName); }
        catch (Exception ex) { LogError("导出 3D 包失败", ex); MessageBox.Show(ex.Message, "导出失败", MessageBoxButton.OK, MessageBoxImage.Error); }
    }

    private async void OnImport(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "Helix3D 包 (*.bp3d)|*.bp3d" };
        if (dialog.ShowDialog() != true) return;
        try
        {
            var package = await _packages.ImportAsync(dialog.FileName);
            await RefreshPackagesAsync();
            await RefreshGraphicsScopesAsync(package.Id);
            LoadGraphicsScope();
            await RefreshAssetsAsync();
            SelectPackage(package.Id);
            TxtPackageStatus.Text = "已导入并存入资产库。";
        }
        catch (Exception ex) { LogError("导入 3D 包失败", ex); MessageBox.Show(ex.Message, "导入失败", MessageBoxButton.OK, MessageBoxImage.Error); }
    }

    private async void OnOpenEditor(object sender, RoutedEventArgs e)
    {
        if (LstPackages.SelectedItem is not Helix3DPackage package) return;
        try
        {
            var editor = new Helix3DEditorWindow(_packages, _assets, _settings, package)
            {
                Owner = Window.GetWindow(this)
            };
            editor.Show();
            await Task.CompletedTask;
        }
        catch (Exception ex) { LogError("无法打开 3D 编辑器", ex); TxtPackageStatus.Text = "无法打开编辑器：" + ex.Message; }
    }

    private void OnFront(object sender, RoutedEventArgs e)
    {
        var registration = _windowRegistry.GetWindows()
            .OfType<FrontedXamlWindowRegistration>()
            .FirstOrDefault(r => r.WindowType == typeof(Helix3DFrontWindow));
        if (registration is null)
        {
            TxtPackageStatus.Text = "前台 3D 窗口尚未注册。";
            return;
        }
        _windows.ShowWindow(registration.Id);
        TxtPackageStatus.Text = "前台 3D 窗口已显示。";
    }
}
