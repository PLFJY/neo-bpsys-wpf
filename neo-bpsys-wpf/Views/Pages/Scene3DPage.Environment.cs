using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using neo_bpsys_wpf.Core.Models.Scene3D;
using neo_bpsys_wpf.Services.Scene3D;
using SysMessageBox = System.Windows.MessageBox;

namespace neo_bpsys_wpf.Views.Pages;

public partial class Scene3DPage
{
    private bool _updatingWeather;
    private bool _environmentEditing;
    private sealed record WeatherOption(string Id, string Label);
    private void OnWeatherChanged(object? sender, EventArgs e) { if (!_webState.IsEditing) RefreshWeatherControls(); }
    private Scene3DWeatherPreset CurrentWeather => _webState.IsEditing ? _webState.WeatherDraft! : _weather.Current;
    private IReadOnlyList<Scene3DWeatherPreset> CurrentWeatherPresets => _webState.IsEditing ? _webState.WeatherDraftPresets : _weather.Presets;
    private Scene3DSkyService.SkySettings? CurrentSky => _webState.IsEditing ? _webState.SkyDraft : _vm?.Sky?.CaptureSettings();

    private void ApplyNativeLights_Click(object sender, RoutedEventArgs e) => _vm?.ApplyNativeLightOverrides();
    private void RestoreNativeLights_Click(object sender, RoutedEventArgs e) => _vm?.RestoreNativeLights();
    private void RestoreSelectedNativeLight_Click(object sender, RoutedEventArgs e) => _vm?.RestoreSelectedNativeLight();

    private void ExportEnvironmentPackage_Click(object sender, RoutedEventArgs e)
    {
        if (_vm == null) return;
        var dialog = new SaveFileDialog { Filter = SceneText("Scene3DEnvironmentPackageFilter"), DefaultExt = ".json", AddExtension = true,
            FileName = "environment.json", Title = SceneText("Scene3DEnvironmentExport") };
        if (dialog.ShowDialog() != true) return;
        try { _vm.ExportEnvironmentPackage(dialog.FileName); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException)
        { SysMessageBox.Show(SceneText("Scene3DEnvironmentPackageError") + Environment.NewLine + ex.Message, SceneText("Scene3DEnvironmentExport"), MessageBoxButton.OK, MessageBoxImage.Error); }
    }

    private void ImportEnvironmentPackage_Click(object sender, RoutedEventArgs e)
    {
        if (_vm == null) return;
        var dialog = new OpenFileDialog { Filter = SceneText("Scene3DEnvironmentPackageFilter"), CheckFileExists = true,
            Multiselect = false, Title = SceneText("Scene3DEnvironmentImport") };
        if (dialog.ShowDialog() != true) return;
        try { _vm.ImportEnvironmentPackage(dialog.FileName); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or ArgumentException or NotSupportedException or System.Text.Json.JsonException)
        { SysMessageBox.Show(SceneText("Scene3DEnvironmentPackageError") + Environment.NewLine + ex.Message, SceneText("Scene3DEnvironmentImport"), MessageBoxButton.OK, MessageBoxImage.Error); }
    }

    private void ApplySiblingEnvironmentPackage(string scenePath)
    {
        var path = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(scenePath))!, "environment.json");
        if (!File.Exists(path)) return;
        if (SysMessageBox.Show(SceneText("Scene3DEnvironmentSidecarPrompt"), SceneText("Scene3DEnvironmentImport"),
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        try { _vm?.ImportEnvironmentPackage(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or ArgumentException or NotSupportedException or System.Text.Json.JsonException)
        { SysMessageBox.Show(SceneText("Scene3DEnvironmentPackageError") + Environment.NewLine + ex.Message, SceneText("Scene3DEnvironmentImport"), MessageBoxButton.OK, MessageBoxImage.Error); }
    }

    private bool ConfirmSceneImportDuringDraft()
    {
        if (!_webState.IsEditing) return true;
        if (SysMessageBox.Show(SceneText("Scene3DImportSceneDraftPrompt"), SceneText("Scene3DImportScene"),
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return false;
        _webState.FinishDraft(false);
        return true;
    }

    private void SaveEnvironmentPreset_Click(object sender, RoutedEventArgs e)
    {
        if (_vm?.SaveEnvironmentPreset(SceneEnvironmentPresetName.Text) != true)
            SysMessageBox.Show(SceneText("Scene3DEnvironmentPresetSaveError"), SceneText("Scene3DSavedEnvironmentPresets"), MessageBoxButton.OK, MessageBoxImage.Warning);
        else SceneEnvironmentPresetName.Clear();
    }

    private void ApplySavedEnvironmentPreset_Click(object sender, RoutedEventArgs e)
    {
        if (SceneSavedEnvironmentPreset.SelectedItem is Scene3DEnvironmentPreset preset && _vm?.ApplySavedEnvironmentPreset(preset) != true)
            SysMessageBox.Show(SceneText("Scene3DEnvironmentPresetApplyError"), SceneText("Scene3DSavedEnvironmentPresets"), MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void DeleteEnvironmentPreset_Click(object sender, RoutedEventArgs e)
    {
        if (SceneSavedEnvironmentPreset.SelectedItem is not Scene3DEnvironmentPreset preset) return;
        _vm?.DeleteEnvironmentPreset(preset.Id);
    }

    private void RefreshWeatherControls()
    {
        _updatingWeather = true;
        try
        {
            var current = CurrentWeather;
            WeatherPresetBox.ItemsSource = CurrentWeatherPresets.Select(p => new WeatherOption(p.Id, p.Id switch
            {
                "clear" => SceneText("Scene3DWeatherClear"), "rain" => SceneText("Scene3DWeatherRain"),
                "snow" => SceneText("Scene3DWeatherSnow"), _ => p.Name
            })).ToArray();
            WeatherPresetBox.SelectedValue = current.Id;
            WeatherKindBox.SelectedValue = current.Kind.ToString();
            WeatherNameBox.Text = current.Name;
            WeatherBindSky.IsChecked = current.Sky != null;
            WeatherIntensityBox.Text = current.Intensity.ToString("G", System.Globalization.CultureInfo.CurrentCulture);
            WeatherSpeedBox.Text = current.FallSpeed.ToString("G", System.Globalization.CultureInfo.CurrentCulture);
            WeatherWindXBox.Text = current.WindX.ToString("G", System.Globalization.CultureInfo.CurrentCulture);
            WeatherWindZBox.Text = current.WindZ.ToString("G", System.Globalization.CultureInfo.CurrentCulture);
            WeatherAmbientBox.Text = current.AmbientMultiplier.ToString("G", System.Globalization.CultureInfo.CurrentCulture);
            WeatherFogBox.Text = current.FogDensity.ToString("G", System.Globalization.CultureInfo.CurrentCulture);
        }
        finally { _updatingWeather = false; }
    }
    private void WeatherPresetChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingWeather || WeatherPresetBox.SelectedValue is not string id) return;
        if (_webState.IsEditing) _webState.ApplyWeatherPresetDraft(id); else _weather.ApplyPreset(id);
        RefreshWeatherControls(); RefreshSkyOptions();
    }
    private Scene3DWeatherPreset? ReadWeatherDraft()
    {
        if (!Enum.TryParse<Scene3DWeatherKind>(WeatherKindBox.SelectedValue as string, out var kind) ||
            !double.TryParse(WeatherIntensityBox.Text, out var intensity) || !double.TryParse(WeatherSpeedBox.Text, out var speed) ||
            !double.TryParse(WeatherWindXBox.Text, out var windX) || !double.TryParse(WeatherWindZBox.Text, out var windZ) ||
            !double.TryParse(WeatherAmbientBox.Text, out var ambient) || !double.TryParse(WeatherFogBox.Text, out var fog)) return null;
        return CurrentWeather with { Sky = WeatherBindSky.IsChecked == true ? CurrentSky?.Copy() : null, Name = WeatherNameBox.Text.Trim(), Kind = kind, Intensity = intensity,
            FallSpeed = speed, WindX = windX, WindZ = windZ, AmbientMultiplier = ambient, FogDensity = fog };
    }
    private void WeatherApply_Click(object sender, RoutedEventArgs e)
    {
        var draft = ReadWeatherDraft();
        if (draft == null || !(_webState.IsEditing ? _webState.ApplyWeatherDraft(draft) : _weather.Apply(draft))) ShowWeatherError();
        else { RefreshWeatherControls(); RefreshSkyOptions(); }
    }
    private void WeatherSave_Click(object sender, RoutedEventArgs e) => SaveWeather(false);
    private void WeatherCopy_Click(object sender, RoutedEventArgs e) => SaveWeather(true);
    private void SaveWeather(bool copy)
    {
        var draft = ReadWeatherDraft();
        if (draft == null || (_webState.IsEditing ? _webState.SaveWeatherPresetDraft(draft, copy) : _weather.SavePreset(draft, copy)) == null) ShowWeatherError();
        else { RefreshWeatherControls(); RefreshSkyOptions(); }
    }
    private void WeatherDelete_Click(object sender, RoutedEventArgs e)
    {
        if (WeatherPresetBox.SelectedValue is string id)
        {
            if (_webState.IsEditing) _webState.RemoveWeatherPresetDraft(id); else _weather.RemovePreset(id);
            RefreshWeatherControls();
        }
    }
    private void WeatherReset_Click(object sender, RoutedEventArgs e)
    {
        if (Enum.TryParse<Scene3DWeatherKind>(WeatherKindBox.SelectedValue as string, out var kind))
        {
            if (_webState.IsEditing) _webState.ApplyWeatherPresetDraft(kind.ToString().ToLowerInvariant());
            else _weather.ApplyPreset(kind.ToString().ToLowerInvariant());
        }
        RefreshWeatherControls();
    }
    private static void ShowWeatherError() => SysMessageBox.Show(SceneText("Scene3DWeatherInvalid"), SceneText("Scene3DWeatherTitle"));

    private void PickSkyImage_Click(object sender, RoutedEventArgs e)
    {
        if (_vm?.Sky == null) return;

        var dlg = new OpenFileDialog
        {
            Filter = SceneText("Scene3DSkyImportFilter"),
            Title = SceneText("Scene3DChooseSky")
        };
        if (dlg.ShowDialog() != true) return;

        try
        {
            _vm.Sky.ImportImage(dlg.FileName, _webState.SkyDraft);
            _webState.NotifyEnvironmentDraftChanged(); RefreshSkyOptions();
        }
        catch (Exception ex)
        {
            SysMessageBox.Show(string.Format(SceneText("Scene3DSkyError"), ex.Message), SceneText("Scene3DErrorTitle"),
                System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
        }
    }

    private void RefreshSkyOptions()
    {
        if (CurrentSky is not { } sky) return;
        SkyBackgroundKind.SelectedValue = sky.BackgroundKind ?? "";
        SkyBackgroundColor.Text = sky.Color;
        SkyProjection.SelectedIndex = sky.ShowCubeBackground ? 2 : sky.IsPanorama ? 1 : 0;
        SkyEnvironment.IsChecked = sky.UseEnvironment;
        SkyEnvironmentSource.SelectedIndex = sky.UseCubeEnvironment ? 2 : sky.UseHdrEnvironment ? 1 : 0;
        SkyHdrBackground.IsChecked = sky.ShowHdrBackground;
        RefreshHdrName();
        RefreshCubeFaces();
        SkyRotation.Text = sky.Rotation.ToString("G", System.Globalization.CultureInfo.CurrentCulture);
        SkyBrightness.Text = sky.BackgroundIntensity.ToString("G", System.Globalization.CultureInfo.CurrentCulture);
        SkyEnvironmentIntensity.Text = sky.EnvironmentIntensity.ToString("G", System.Globalization.CultureInfo.CurrentCulture);
        SkyOptionsError.Visibility = Visibility.Collapsed;
    }
    private void SkyBackgroundKindChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LegacySkyBackgroundPanel != null) LegacySkyBackgroundPanel.Visibility =
            string.IsNullOrEmpty(SkyBackgroundKind.SelectedValue as string) ? Visibility.Visible : Visibility.Collapsed;
    }
    private void SkyOptions_Apply(object sender, RoutedEventArgs e)
    {
        if (_vm?.Sky is not { } sky) return;
        var view = CurrentSky!;
        var culture = System.Globalization.CultureInfo.CurrentCulture;
        if (!double.TryParse(SkyRotation.Text, System.Globalization.NumberStyles.Float, culture, out var rotation) || !double.IsFinite(rotation) || rotation is < -180 or > 180 ||
            !double.TryParse(SkyBrightness.Text, System.Globalization.NumberStyles.Float, culture, out var brightness) || !double.IsFinite(brightness) || brightness is < 0 or > 5 ||
            !double.TryParse(SkyEnvironmentIntensity.Text, System.Globalization.NumberStyles.Float, culture, out var intensity) || !double.IsFinite(intensity) || intensity is < 0 or > 5)
        { SkyOptionsError.Text = SceneText("Scene3DSkyInvalidOptions"); SkyOptionsError.Visibility = Visibility.Visible; return; }
        var kind = SkyBackgroundKind.SelectedValue as string;
        if (string.IsNullOrEmpty(kind)) kind = null;
        if ((kind == "Cube" || kind == null && SkyProjection.SelectedIndex == 2 || (SkyEnvironment.IsChecked == true && SkyEnvironmentSource.SelectedIndex == 2)) &&
            (view.CubeFaces.Length != 6 || view.CubeFaces.Any(path => path == null || !File.Exists(path))))
        { SkyOptionsError.Text = SceneText("Scene3DCubeIncomplete"); SkyOptionsError.Visibility = Visibility.Visible; return; }
        if (kind == null && SkyProjection.SelectedIndex == 2 && SkyHdrBackground.IsChecked == true)
        { SkyOptionsError.Text = SceneText("Scene3DCubeConflict"); SkyOptionsError.Visibility = Visibility.Visible; return; }
        if ((kind is "Image" or "Panorama" || kind != null && SkyEnvironment.IsChecked == true && SkyEnvironmentSource.SelectedIndex == 0) && (view.ImagePath == null || !File.Exists(view.ImagePath)))
        { SkyOptionsError.Text = SceneText("Scene3DBackgroundImageRequired"); SkyOptionsError.Visibility = Visibility.Visible; return; }
        if ((kind == "Hdr" || kind == null && SkyHdrBackground.IsChecked == true || SkyEnvironment.IsChecked == true && SkyEnvironmentSource.SelectedIndex == 1) &&
            (view.HdrPath == null || !File.Exists(view.HdrPath)))
        { SkyOptionsError.Text = SceneText("Scene3DHdrNone"); SkyOptionsError.Visibility = Visibility.Visible; return; }
        var proposed = view.Copy();
        try { sky.SetBackground(kind, SkyBackgroundColor.Text.Trim(), proposed); }
        catch (InvalidDataException) { SkyOptionsError.Text = SceneText("Scene3DBackgroundInvalid"); SkyOptionsError.Visibility = Visibility.Visible; return; }
        sky.SetOptions(kind == null ? SkyProjection.SelectedIndex == 1 : view.IsPanorama, SkyEnvironment.IsChecked == true, rotation, brightness, intensity,
            SkyEnvironmentSource.SelectedIndex == 1, kind == null ? SkyHdrBackground.IsChecked == true : view.ShowHdrBackground,
            SkyEnvironmentSource.SelectedIndex == 2, kind == null ? SkyProjection.SelectedIndex == 2 : view.ShowCubeBackground, proposed);
        if (_webState.IsEditing) _webState.SetSkyDraft(proposed); else sky.ApplySettings(proposed);
        SkyOptionsError.Visibility = Visibility.Collapsed;
    }
    private void RefreshHdrName() => SkyHdrName.Text = CurrentSky?.HdrPath is { } path ? Path.GetFileName(path) : SceneText("Scene3DHdrNone");
    private void PickHdr_Click(object sender, RoutedEventArgs e)
    {
        if (_vm?.Sky is not { } sky) return;
        var dialog = new OpenFileDialog { Filter = SceneText("Scene3DHdrFilter"), Title = SceneText("Scene3DHdrImport") };
        if (dialog.ShowDialog() != true) return;
        try { sky.ImportHdr(dialog.FileName, _webState.SkyDraft); _webState.NotifyEnvironmentDraftChanged(); RefreshHdrName(); }
        catch (Exception ex)
        { SysMessageBox.Show(string.Format(SceneText("Scene3DSkyError"), ex.Message), SceneText("Scene3DErrorTitle"), System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error); }
    }
    private void ClearHdr_Click(object sender, RoutedEventArgs e) { _vm?.Sky?.ClearHdr(_webState.SkyDraft); _webState.NotifyEnvironmentDraftChanged(); RefreshHdrName(); }
    private void RefreshCubeFaces()
    {
        if (CurrentSky is not { } sky) return;
        var paths = sky.CubeFaces;
        var images = new[] { CubeFace0, CubeFace1, CubeFace2, CubeFace3, CubeFace4, CubeFace5 };
        for (var i = 0; i < images.Length; i++)
        {
            images[i].Source = null;
            if (i >= paths.Length || paths[i] is not { } path || !File.Exists(path)) continue;
            try
            {
                var image = new System.Windows.Media.Imaging.BitmapImage();
                image.BeginInit(); image.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                image.DecodePixelWidth = 80; image.UriSource = new Uri(path); image.EndInit(); image.Freeze();
                images[i].Source = image;
            }
            catch (Exception ex) when (ex is IOException or NotSupportedException or InvalidOperationException or FormatException) { }
        }
        CubeStatus.Text = string.Format(SceneText("Scene3DCubeCount"), paths.Count(path => path != null && File.Exists(path)));
    }
    private void PickCubeFace_Click(object sender, RoutedEventArgs e)
    {
        if (_vm?.Sky is not { } sky || sender is not System.Windows.Controls.Button button || !int.TryParse(button.Tag?.ToString(), out var index)) return;
        var dialog = new OpenFileDialog { Filter = SceneText("Scene3DSkyImportFilter"), Title = SceneText("Scene3DCubeTitle") };
        if (dialog.ShowDialog() != true) return;
        try { sky.ImportCubeFace(index, dialog.FileName, _webState.SkyDraft); _webState.NotifyEnvironmentDraftChanged(); RefreshCubeFaces(); }
        catch (Exception ex) { SysMessageBox.Show(string.Format(SceneText("Scene3DSkyError"), ex.Message), SceneText("Scene3DErrorTitle"), System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error); }
    }
    private void ImportCubeFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_vm?.Sky is not { } sky) return;
        var dialog = new OpenFolderDialog { Title = SceneText("Scene3DCubeImportAll") };
        if (dialog.ShowDialog() != true) return;
        try
        {
            var names = new[] { "px", "nx", "py", "ny", "pz", "nz" };
            var files = Directory.EnumerateFiles(dialog.FolderName).ToArray();
            var paths = names.Select(name => files.Where(path => string.Equals(Path.GetFileNameWithoutExtension(path), name, StringComparison.OrdinalIgnoreCase) &&
                Path.GetExtension(path).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".bmp").ToArray()).ToArray();
            if (paths.Any(matches => matches.Length != 1)) throw new InvalidDataException(SceneText("Scene3DCubeFolderInvalid"));
            sky.ImportCubeFaces(paths.Select(matches => matches[0]).ToArray(), _webState.SkyDraft); _webState.NotifyEnvironmentDraftChanged(); RefreshCubeFaces();
        }
        catch (Exception ex) { SysMessageBox.Show(string.Format(SceneText("Scene3DSkyError"), ex.Message), SceneText("Scene3DErrorTitle"), System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error); }
    }
    private void ClearCube_Click(object sender, RoutedEventArgs e) { _vm?.Sky?.ClearCubeFaces(_webState.SkyDraft); _webState.NotifyEnvironmentDraftChanged(); RefreshCubeFaces(); }
    private void ClearSkyImage_Click(object sender, RoutedEventArgs e) { _vm?.Sky?.Clear(_webState.SkyDraft); _webState.NotifyEnvironmentDraftChanged(); }

}
