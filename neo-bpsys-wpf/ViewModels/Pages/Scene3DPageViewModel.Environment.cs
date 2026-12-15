using System.IO;
using neo_bpsys_wpf.Core.Models.Scene3D;
using neo_bpsys_wpf.Services.Scene3D;

namespace neo_bpsys_wpf.ViewModels.Pages;

public partial class Scene3DPageViewModel
{
    /// <summary>工作台灯光编辑表中的软件自定义灯光。</summary>
    public System.Collections.ObjectModel.ObservableCollection<Scene3DLightSettings> EditableLights { get; } = [];
    /// <summary>工作台灯光编辑表中的场景原生灯光。</summary>
    public System.Collections.ObjectModel.ObservableCollection<Scene3DLightSettings> EditableNativeLights { get; } = [];
    /// <summary>当前场景的用户整体环境预设。</summary>
    public System.Collections.ObjectModel.ObservableCollection<Scene3DEnvironmentPreset> EnvironmentPresets { get; } = [];
    private int _selectedLightIndex = -1;
    private int _selectedNativeLightIndex = -1;
    /// <summary>当前选中的自定义灯光行。</summary>
    public int SelectedLightIndex
    {
        get => _selectedLightIndex;
        set
        {
            if (_selectedLightIndex == value) return;
            _selectedLightIndex = value; OnPropertyChanged();
            var id = (uint)value < (uint)EditableLights.Count ? EditableLights[value].Id : null;
            _webState?.SelectLightDraft(id);
        }
    }
    /// <summary>当前选中的原生灯光行。</summary>
    public int SelectedNativeLightIndex
    {
        get => _selectedNativeLightIndex;
        set
        {
            if (_selectedNativeLightIndex == value) return;
            _selectedNativeLightIndex = value; OnPropertyChanged();
            var id = (uint)value < (uint)EditableNativeLights.Count ? EditableNativeLights[value].Id : null;
            _webState?.SelectLightDraft(id);
        }
    }

    /// <summary>添加一盏聚光灯到当前场景草稿。</summary>
    public void AddCustomLight()
    {
        EditableLights.Add(new Scene3DLightSettings { Name = $"Spot {EditableLights.Count + 1}", Type = "Spot", Position = [3, 5, 3], Target = [0, 1, 0], Intensity = 20, Angle = 35 });
        SelectedLightIndex = EditableLights.Count - 1;
        OnPropertyChanged(nameof(SelectedLightIndex));
    }

    /// <summary>复制当前选中的自定义灯光并选择副本。</summary>
    public void CopyCustomLight()
    {
        if ((uint)SelectedLightIndex >= (uint)EditableLights.Count) return;
        var source = EditableLights[SelectedLightIndex];
        var copy = CloneLight(source);
        copy.Id = Guid.NewGuid().ToString("N");
        copy.Name = $"{source.Name} Copy";
        EditableLights.Insert(SelectedLightIndex + 1, copy);
        SelectedLightIndex++;
        OnPropertyChanged(nameof(SelectedLightIndex));
    }

    /// <summary>应用内置布光预设并替换自定义灯光表。</summary>
    /// <param name="presetIndex">预设索引：赛事舞台、摄影棚、夕阳、夜景或戏剧光。</param>
    /// <returns>预设应用成功时返回 true。</returns>
    public bool ApplyLightingPreset(int presetIndex)
    {
        var presets = new[]
        {
            new[] { Light("Ambient", "Ambient", "#ffffff", 0.35), Light("Key", "Directional", "#fff1dc", 2.2, [-5, 8, 4], [0, 1, 0], true), Light("Fill", "Directional", "#a9c8ff", 0.55, [5, 4, 2], [0, 1, 0]), Light("Rim", "Spot", "#91b9ff", 30, [0, 6, -5], [0, 1, 0]) },
            new[] { Light("Ambient", "Ambient", "#ffffff", 0.55), Light("Key", "Directional", "#fff7eb", 1.1, [-4, 6, 5], [0, 1, 0], true), Light("Fill", "Directional", "#d6e5ff", 0.7, [4, 4, 4], [0, 1, 0]), Light("Rim", "Directional", "#ffffff", 0.65, [0, 5, -5], [0, 1, 0]) },
            new[] { Light("Ambient", "Ambient", "#ffd3a1", 0.3), Light("Sun", "Directional", "#ffad62", 2, [-6, 5, 2], [0, 1, 0], true), Light("Fill", "Directional", "#ffe0b3", 0.45, [3, 3, 3], [0, 1, 0]), Light("Rim", "Spot", "#ff9d5c", 24, [1, 5, -4], [0, 1, 0]) },
            new[] { Light("Ambient", "Hemisphere", "#8cbaff", 0.25), Light("Moon", "Directional", "#abcaff", 1.3, [-4, 7, 4], [0, 1, 0], true), Light("Fill", "Directional", "#668bd1", 0.35, [5, 2, -1], [0, 1, 0]), Light("Rim", "Spot", "#668dff", 20, [0, 4, -5], [0, 1, 0]) },
            new[] { Light("Ambient", "Ambient", "#ffffff", 0.12), Light("Key", "Spot", "#fff1dc", 42, [-4, 7, 4], [0, 1, 0], true), Light("Fill", "Directional", "#668bd1", 0.18, [5, 2, 3], [0, 1, 0]), Light("Rim", "Spot", "#91b9ff", 38, [0, 6, -5], [0, 1, 0], true) }
        };
        if ((uint)presetIndex >= (uint)presets.Length) return false;
        EditableLights.Clear(); foreach (var light in presets[presetIndex]) EditableLights.Add(light);
        var settings = Rendering;
        if (settings == null) return false;
        settings.LightingMode = "Custom";
        SelectedLightIndex = -1;
        OnPropertyChanged(nameof(LightingModeIndex));
        return ApplyCustomLights();

        static Scene3DLightSettings Light(string name, string type, string color, double intensity, double[]? position = null, double[]? target = null, bool shadow = false) =>
            new() { Name = name, Type = type, Color = color, Intensity = intensity, Position = position ?? [0, 1, 0], Target = target ?? [0, 0, 0], Angle = 32, Penumbra = 0.25, CastShadow = shadow };
    }

    /// <summary>将整体美术预设应用到当前场景环境草稿。</summary>
    /// <param name="presetIndex">标准舞台、电影暖色、冷色夜景、摄影棚、户外日落或自然清晰。</param>
    /// <returns>预设成功应用时返回 true。</returns>
    public bool ApplyEnvironmentPreset(int presetIndex)
    {
        if ((uint)presetIndex >= 6 || !ApplyLightingPreset(presetIndex == 5 ? 1 : presetIndex)) return false;
        var settings = Rendering;
        if (settings == null) return false;
        settings.ToneMapping = presetIndex == 2 ? "AgX" : "ACESFilmic";
        settings.Exposure = presetIndex switch { 1 => 0.9, 2 => 0.85, 3 => 1.05, 4 => 0.95, 5 => 1, _ => 1 };
        settings.Contrast = presetIndex switch { 2 => 1.08, 4 => 1.04, _ => 1 };
        settings.Saturation = presetIndex switch { 2 => 0.9, 1 => 1.08, 4 => 1.05, _ => 1 };
        settings.ColorTemperature = presetIndex switch { 1 or 4 => 0.2, 2 => -0.2, _ => 0 };
        settings.FogMode = presetIndex == 4 ? "Linear" : "None";
        settings.FogColor = presetIndex == 4 ? "#f3bd8e" : presetIndex == 2 ? "#506b94" : "#808080";
        settings.FogNear = 25; settings.FogFar = 180; settings.FogDensity = presetIndex == 4 ? 0.002 : 0;
        settings.BloomEnabled = presetIndex is 1 or 4;
        settings.BloomStrength = presetIndex == 1 ? 0.18 : 0.12;
        settings.BloomThreshold = 1.2; settings.BloomRadius = 0.35;
        settings.VignetteEnabled = presetIndex == 2;
        settings.VignetteStrength = 0.16;
        settings.ShadowsEnabled = true;
        PushRendering(settings);
        RefreshRenderingEditor();
        return true;
    }

    /// <summary>按名称保存当前场景的渲染与布光设置。</summary>
    /// <param name="name">预设名称。</param>
    /// <returns>保存成功时返回 true。</returns>
    public bool SaveEnvironmentPreset(string name)
    {
        if (_renderSettings == null || _lighting == null || Rendering == null) return false;
        try { _renderSettings.SavePreset(name, Rendering, _webState?.IsEditing == true ? _webState.LightingDraft! : _lighting.Settings); }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException) { return false; }
        return true;
    }

    /// <summary>将保存的环境美术预设应用到当前场景草稿或提交设置。</summary>
    /// <param name="preset">要应用的预设。</param>
    /// <returns>应用成功时返回 true。</returns>
    public bool ApplySavedEnvironmentPreset(Scene3DEnvironmentPreset preset)
    {
        if (preset == null || _renderSettings == null || _lighting == null) return false;
        try { Scene3DRenderSettingsService.ValidateDraft(preset.Rendering); Scene3DLightingService.ValidateSettings(preset.Lighting); }
        catch (InvalidDataException) { return false; }
        PushRendering(preset.Rendering);
        if (_webState?.IsEditing == true) _webState.SetLightingDraft(preset.Lighting); else _lighting.Update(preset.Lighting);
        RefreshLightingEditor(); RefreshRenderingEditor();
        return true;
    }

    /// <summary>删除指定的场景级用户环境预设。</summary>
    /// <param name="id">预设稳定标识。</param>
    /// <returns>预设存在并已删除时返回 true。</returns>
    public bool DeleteEnvironmentPreset(string id)
    {
        try { return _renderSettings?.DeletePreset(id) == true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { return false; }
    }

    private void RefreshEnvironmentPresets()
    {
        EnvironmentPresets.Clear();
        foreach (var preset in _renderSettings?.Presets ?? []) EnvironmentPresets.Add(preset);
        OnPropertyChanged(nameof(EnvironmentPresets));
    }
    private void OnEnvironmentPresetsChanged(object? sender, EventArgs e) => RefreshEnvironmentPresets();

    /// <summary>删除选中的自定义灯光行。</summary>
    public void RemoveCustomLight()
    {
        if ((uint)SelectedLightIndex >= (uint)EditableLights.Count) return;
        EditableLights.RemoveAt(SelectedLightIndex);
        SelectedLightIndex = Math.Min(SelectedLightIndex, EditableLights.Count - 1);
        OnPropertyChanged(nameof(SelectedLightIndex));
    }

    /// <summary>验证后将灯光表内容提交到环境草稿或当前场景。</summary>
    /// <returns>设置符合渲染契约时返回 true。</returns>
    public bool ApplyCustomLights()
    {
        var settings = Rendering;
        if (settings == null) return false;
        settings.Lights = EditableLights.Select(light => new Scene3DLightSettings { Id = light.Id, Name = light.Name, Type = light.Type,
            Enabled = light.Enabled, Color = light.Color, GroundColor = light.GroundColor, Intensity = light.Intensity, Position = light.Position.ToArray(), Target = light.Target.ToArray(),
            Distance = light.Distance, Decay = light.Decay, Angle = light.Angle, Penumbra = light.Penumbra, CastShadow = light.CastShadow }).ToList();
        try { Scene3DRenderSettingsService.ValidateDraft(settings); }
        catch (InvalidDataException) { return false; }
        PushRendering(settings);
        if ((uint)SelectedLightIndex < (uint)EditableLights.Count) _webState?.SelectLightDraft(EditableLights[SelectedLightIndex].Id);
        return true;
    }

    /// <summary>将原生灯光表保存为当前场景的配置覆盖。</summary>
    /// <returns>设置符合渲染契约时返回 true。</returns>
    public bool ApplyNativeLightOverrides()
    {
        var settings = Rendering;
        if (settings == null) return false;
        settings.NativeLightOverrides = EditableNativeLights.Select(CloneLight).ToList();
        try { Scene3DRenderSettingsService.ValidateDraft(settings); }
        catch (InvalidDataException) { return false; }
        PushRendering(settings);
        return true;
    }

    /// <summary>清除全部原生灯光覆盖并恢复 GLB 原始参数。</summary>
    public void RestoreNativeLights()
    {
        var settings = Rendering;
        if (settings == null) return;
        settings.NativeLightOverrides.Clear();
        PushRendering(settings);
        RefreshNativeLightList();
    }

    /// <summary>清除选中原生灯光的覆盖并恢复其导入参数。</summary>
    public void RestoreSelectedNativeLight()
    {
        if ((uint)SelectedNativeLightIndex >= (uint)EditableNativeLights.Count) return;
        var id = EditableNativeLights[SelectedNativeLightIndex].Id;
        var settings = Rendering;
        if (settings == null) return;
        settings.NativeLightOverrides.RemoveAll(light => string.Equals(light.Id, id, StringComparison.Ordinal));
        PushRendering(settings);
        RefreshNativeLightList();
    }

    // ======== 灯光设置 ========

    /// <summary>共享灯光设置服务（供 View 订阅变化并重建灯光）。</summary>
    public Scene3DLightingService? Lighting => _lighting;

    /// <summary>当前预览及输出共享的渲染环境设置。</summary>
    public Scene3DRenderSettings? Rendering => _webState?.IsEditing == true ? _webState.RenderingDraft : _renderSettings?.Settings;

    /// <summary>将当前环境设置及天空资源导出为可移植配置。</summary>
    /// <param name="path">目标 environment.json 路径。</param>
    public void ExportEnvironmentPackage(string path)
    {
        if (_lighting == null || _sky == null || Rendering == null) throw new InvalidOperationException("Scene3D environment services are unavailable.");
        var sky = _webState?.IsEditing == true ? _webState.SkyDraft : _sky.CaptureSettings();
        if (sky == null) throw new InvalidOperationException("No sky settings are available.");
        Scene3DEnvironmentPackageService.Write(path, Rendering, _lighting.Settings, sky);
    }

    /// <summary>验证并将便携环境配置导入当前草稿或场景。</summary>
    /// <param name="path">环境 JSON 文件路径。</param>
    public void ImportEnvironmentPackage(string path)
    {
        if (_lighting == null || _sky == null || _renderSettings == null) throw new InvalidOperationException("Scene3D environment services are unavailable.");
        var imported = Scene3DEnvironmentPackageService.Read(path);
        var editing = _webState?.IsEditing == true;
        var sky = imported.Sky;
        if (sky.ImagePath is { } image) _sky.ImportImage(image, sky);
        else _sky.Clear(sky);
        if (sky.HdrPath is { } hdr) _sky.ImportHdr(hdr, sky);
        else _sky.ClearHdr(sky);
        for (var i = 0; i < 6; i++)
            if (sky.CubeFaces[i] is { } face) _sky.ImportCubeFace(i, face, sky);
        _sky.SetOptions(sky.IsPanorama, sky.UseEnvironment, sky.Rotation, sky.BackgroundIntensity, sky.EnvironmentIntensity,
            sky.UseHdrEnvironment, sky.ShowHdrBackground, sky.UseCubeEnvironment, sky.ShowCubeBackground, sky);
        _sky.SetBackground(sky.BackgroundKind, sky.Color, sky);
        if (editing)
        {
            _webState!.SetLightingDraft(imported.Lighting);
            _webState.SetRenderingDraft(imported.Rendering);
            _webState.SetSkyDraft(sky);
        }
        else
        {
            _lighting.Update(imported.Lighting);
            _renderSettings.Update(imported.Rendering);
            _sky.ApplySettings(sky);
        }
        RefreshLightList(); RefreshRenderingEditor();
    }

    /// <summary>实时阴影是否启用。</summary>
    public bool ShadowsEnabled
    {
        get => Rendering?.ShadowsEnabled == true;
        set { var settings = Rendering; if (settings == null || settings.ShadowsEnabled == value) return; settings.ShadowsEnabled = value; PushRendering(settings); OnPropertyChanged(); }
    }

    /// <summary>当前色调映射曝光倍率。</summary>
    public double RenderExposure
    {
        get => Rendering?.Exposure ?? 1;
        set { var settings = Rendering; if (settings == null || !double.IsFinite(value)) return; value = Math.Clamp(value, 0.1, 4); if (settings.Exposure == value) return; settings.Exposure = value; PushRendering(settings); OnPropertyChanged(); }
    }

    /// <summary>Bloom 是否启用。</summary>
    public bool BloomEnabled { get => Rendering?.BloomEnabled == true; set => UpdateRendering(settings => settings.BloomEnabled = value, nameof(BloomEnabled)); }
    /// <summary>GTAO 环境遮蔽是否启用。</summary>
    public bool AoEnabled { get => Rendering?.AoEnabled == true; set => UpdateRendering(settings => settings.AoEnabled = value, nameof(AoEnabled)); }
    /// <summary>景深是否启用。</summary>
    public bool DofEnabled { get => Rendering?.DofEnabled == true; set => UpdateRendering(settings => settings.DofEnabled = value, nameof(DofEnabled)); }
    /// <summary>景深自动对焦是否跟随指定角色。</summary>
    public bool DofAutoFocus { get => Rendering?.DofAutoFocus == true; set => UpdateRendering(settings => settings.DofAutoFocus = value, nameof(DofAutoFocus)); }
    /// <summary>景深焦点模式索引：手动、镜头目标、求生者阵容、全部阵容、指定槽位或自定义空间点。</summary>
    public int DofFocusModeIndex
    {
        get => Rendering?.DofFocusMode switch { "ShotTarget" => 1, "Survivors" => 2, "Lineup" => 3, "Slot" => 4, "CustomPoint" => 5, _ => 0 };
        set
        {
            if ((uint)value >= 6) return;
            UpdateRendering(settings => { settings.DofFocusMode = new[] { "Manual", "ShotTarget", "Survivors", "Lineup", "Slot", "CustomPoint" }[value]; settings.DofAutoFocus = value == 4; }, nameof(DofFocusModeIndex));
            OnPropertyChanged(nameof(DofAutoFocus)); OnPropertyChanged(nameof(IsDofCustomPoint));
        }
    }
    /// <summary>景深是否使用自定义焦点坐标。</summary>
    public bool IsDofCustomPoint => Rendering?.DofFocusMode == "CustomPoint";
    private void SetDofFocusPoint(double? x = null, double? y = null, double? z = null)
    {
        var settings = Rendering; if (settings == null) return;
        var current = settings.DofFocusPoint;
        var point = new[] { x ?? current[0], y ?? current[1], z ?? current[2] };
        if (point.Any(component => !double.IsFinite(component) || Math.Abs(component) > 10000)) return;
        settings.DofFocusPoint = point; PushRendering(settings); OnPropertyChanged(nameof(DofFocusX)); OnPropertyChanged(nameof(DofFocusY)); OnPropertyChanged(nameof(DofFocusZ));
    }
    /// <summary>景深自定义焦点 X 坐标。</summary>
    public double DofFocusX { get => Rendering?.DofFocusPoint[0] ?? 0; set => SetDofFocusPoint(x: value); }
    /// <summary>景深自定义焦点 Y 坐标。</summary>
    public double DofFocusY { get => Rendering?.DofFocusPoint[1] ?? 1; set => SetDofFocusPoint(y: value); }
    /// <summary>景深自定义焦点 Z 坐标。</summary>
    public double DofFocusZ { get => Rendering?.DofFocusPoint[2] ?? 0; set => SetDofFocusPoint(z: value); }
    /// <summary>景深焦点距离。</summary>
    public double DofFocusDistance { get => Rendering?.DofFocusDistance ?? 8; set => UpdateRendering(settings => settings.DofFocusDistance = Math.Clamp(value, 0.1, 5000), nameof(DofFocusDistance)); }
    /// <summary>景深自动对焦的角色槽位索引。</summary>
    public int DofFocusSlotIndex { get => (Rendering?.DofFocusSlot ?? 0); set { if ((uint)value < 5) UpdateRendering(settings => settings.DofFocusSlot = value, nameof(DofFocusSlotIndex)); } }
    /// <summary>GTAO 混合强度。</summary>
    public double AoIntensity { get => Rendering?.AoIntensity ?? 1; set => UpdateRendering(settings => settings.AoIntensity = Math.Clamp(value, 0, 3), nameof(AoIntensity)); }
    /// <summary>GTAO 采样半径。</summary>
    public double AoRadius { get => Rendering?.AoRadius ?? 0.5; set => UpdateRendering(settings => settings.AoRadius = Math.Clamp(value, 0.01, 10), nameof(AoRadius)); }
    /// <summary>景深光圈系数。</summary>
    public double DofAperture { get => Rendering?.DofAperture ?? 0.0001; set => UpdateRendering(settings => settings.DofAperture = Math.Clamp(value, 0, 0.01), nameof(DofAperture)); }
    /// <summary>景深最大模糊值。</summary>
    public double DofMaxBlur { get => Rendering?.DofMaxBlur ?? 0.01; set => UpdateRendering(settings => settings.DofMaxBlur = Math.Clamp(value, 0, 1), nameof(DofMaxBlur)); }
    /// <summary>暗角是否启用。</summary>
    public bool VignetteEnabled { get => Rendering?.VignetteEnabled == true; set => UpdateRendering(settings => settings.VignetteEnabled = value, nameof(VignetteEnabled)); }
    /// <summary>后处理对比度倍率。</summary>
    public double RenderContrast { get => Rendering?.Contrast ?? 1; set => UpdateRendering(settings => settings.Contrast = Math.Clamp(value, 0, 3), nameof(RenderContrast)); }
    /// <summary>后处理饱和度倍率。</summary>
    public double RenderSaturation { get => Rendering?.Saturation ?? 1; set => UpdateRendering(settings => settings.Saturation = Math.Clamp(value, 0, 3), nameof(RenderSaturation)); }
    /// <summary>色温偏移。</summary>
    public double RenderColorTemperature { get => Rendering?.ColorTemperature ?? 0; set => UpdateRendering(settings => settings.ColorTemperature = Math.Clamp(value, -1, 1), nameof(RenderColorTemperature)); }
    /// <summary>全局色调环绕偏移。</summary>
    public double RenderHueShift { get => Rendering?.HueShift ?? 0; set => UpdateRendering(settings => settings.HueShift = Math.Clamp(value, -0.5, 0.5), nameof(RenderHueShift)); }
    /// <summary>Bloom 强度。</summary>
    public double BloomStrength { get => Rendering?.BloomStrength ?? 0.25; set => UpdateRendering(settings => settings.BloomStrength = Math.Clamp(value, 0, 5), nameof(BloomStrength)); }
    /// <summary>Bloom 阈值。</summary>
    public double BloomThreshold { get => Rendering?.BloomThreshold ?? 1; set => UpdateRendering(settings => settings.BloomThreshold = Math.Clamp(value, 0, 10), nameof(BloomThreshold)); }
    /// <summary>Bloom 扩散半径。</summary>
    public double BloomRadius { get => Rendering?.BloomRadius ?? 0.4; set => UpdateRendering(settings => settings.BloomRadius = Math.Clamp(value, 0, 1), nameof(BloomRadius)); }
    /// <summary>暗角强度。</summary>
    public double VignetteStrength { get => Rendering?.VignetteStrength ?? 0.25; set => UpdateRendering(settings => settings.VignetteStrength = Math.Clamp(value, 0, 1), nameof(VignetteStrength)); }
    /// <summary>暗角影响范围。</summary>
    public double VignetteRadius { get => Rendering?.VignetteRadius ?? 0.45; set => UpdateRendering(settings => settings.VignetteRadius = Math.Clamp(value, 0.1, 1.4), nameof(VignetteRadius)); }
    /// <summary>暗角边缘柔和度。</summary>
    public double VignetteSoftness { get => Rendering?.VignetteSoftness ?? 0.42; set => UpdateRendering(settings => settings.VignetteSoftness = Math.Clamp(value, 0.05, 1), nameof(VignetteSoftness)); }
    private static readonly int[] ShadowMapSizes = [512, 1024, 2048, 4096];
    /// <summary>阴影贴图尺寸档位索引。</summary>
    public int ShadowMapSizeIndex
    {
        get { var index = Array.IndexOf(ShadowMapSizes, Rendering?.ShadowMapSize ?? 1024); return index < 0 ? 1 : index; }
        set { if ((uint)value < (uint)ShadowMapSizes.Length) UpdateRendering(settings => settings.ShadowMapSize = ShadowMapSizes[value], nameof(ShadowMapSizeIndex)); }
    }
    /// <summary>阴影深度偏移。</summary>
    public double ShadowBias
    {
        get => Rendering?.ShadowBias ?? -0.0002;
        set { if (double.IsFinite(value)) UpdateRendering(settings => settings.ShadowBias = Math.Clamp(value, -0.1, 0.1), nameof(ShadowBias)); }
    }
    /// <summary>阴影法线偏移量。</summary>
    public double ShadowNormalBias
    {
        get => Rendering?.ShadowNormalBias ?? 0.02;
        set { if (double.IsFinite(value)) UpdateRendering(settings => settings.ShadowNormalBias = Math.Clamp(value, 0, 1), nameof(ShadowNormalBias)); }
    }
    /// <summary>软阴影半径。</summary>
    public double ShadowRadius
    {
        get => Rendering?.ShadowRadius ?? 4;
        set { if (double.IsFinite(value)) UpdateRendering(settings => settings.ShadowRadius = Math.Clamp(value, 0, 25), nameof(ShadowRadius)); }
    }
    /// <summary>阴影强度。</summary>
    public double ShadowIntensity
    {
        get => Rendering?.ShadowIntensity ?? 1;
        set { if (double.IsFinite(value)) UpdateRendering(settings => settings.ShadowIntensity = Math.Clamp(value, 0, 1), nameof(ShadowIntensity)); }
    }
    /// <summary>方向光阴影覆盖边长。</summary>
    public double ShadowCoverage
    {
        get => Rendering?.ShadowCoverage ?? 24;
        set { if (double.IsFinite(value)) UpdateRendering(settings => settings.ShadowCoverage = Math.Clamp(value, 2, 1000), nameof(ShadowCoverage)); }
    }
    private static readonly string[] ShadowCenterModes = ["Auto", "Manual"];
    /// <summary>阴影覆盖中心模式选择索引。</summary>
    public int ShadowCenterModeIndex
    {
        get { var index = Array.IndexOf(ShadowCenterModes, Rendering?.ShadowCenterMode); return index < 0 ? 0 : index; }
        set { if ((uint)value < (uint)ShadowCenterModes.Length) UpdateRendering(settings => settings.ShadowCenterMode = ShadowCenterModes[value], nameof(ShadowCenterModeIndex)); }
    }
    /// <summary>是否允许编辑手动阴影中心。</summary>
    public bool IsShadowCenterManual => ShadowCenterModeIndex == 1;
    /// <summary>手动阴影中心 X 坐标。</summary>
    public double ShadowCenterX { get => Rendering?.ShadowCenter.ElementAtOrDefault(0) ?? 0; set => SetShadowCenter(0, value); }
    /// <summary>手动阴影中心 Y 坐标。</summary>
    public double ShadowCenterY { get => Rendering?.ShadowCenter.ElementAtOrDefault(1) ?? 1; set => SetShadowCenter(1, value); }
    /// <summary>手动阴影中心 Z 坐标。</summary>
    public double ShadowCenterZ { get => Rendering?.ShadowCenter.ElementAtOrDefault(2) ?? 0; set => SetShadowCenter(2, value); }
    private void SetShadowCenter(int axis, double value)
    {
        if (!double.IsFinite(value)) return;
        UpdateRendering(settings => settings.ShadowCenter[axis] = Math.Clamp(value, -10000, 10000), axis switch
        { 0 => nameof(ShadowCenterX), 1 => nameof(ShadowCenterY), _ => nameof(ShadowCenterZ) });
    }
    /// <summary>阴影相机近裁剪距离。</summary>
    public double ShadowNear
    {
        get => Rendering?.ShadowNear ?? 0.1;
        set
        {
            if (!double.IsFinite(value)) return;
            UpdateRendering(settings => { settings.ShadowNear = Math.Clamp(value, 0.01, 10000); if (settings.ShadowFar <= settings.ShadowNear) settings.ShadowFar = Math.Min(100000, settings.ShadowNear + 1); }, nameof(ShadowNear));
            OnPropertyChanged(nameof(ShadowFar));
        }
    }
    /// <summary>阴影相机远裁剪距离。</summary>
    public double ShadowFar
    {
        get => Rendering?.ShadowFar ?? 500;
        set { if (double.IsFinite(value)) UpdateRendering(settings => settings.ShadowFar = Math.Clamp(value, Math.Min(100000, settings.ShadowNear + 0.01), 100000), nameof(ShadowFar)); }
    }
    private static readonly string[] FogModes = ["None", "Linear", "Exponential"];
    /// <summary>场景雾效类型选择索引。</summary>
    public int FogModeIndex
    {
        get { var index = Array.IndexOf(FogModes, Rendering?.FogMode); return index < 0 ? 0 : index; }
        set { if ((uint)value < (uint)FogModes.Length) UpdateRendering(settings => settings.FogMode = FogModes[value], nameof(FogModeIndex)); }
    }
    /// <summary>场景雾颜色的十六进制表示。</summary>
    public string FogColor
    {
        get => Rendering?.FogColor ?? "#808080";
        set { if (value is not { Length: 7 } || value[0] != '#' || value.AsSpan(1).IndexOfAnyExcept("0123456789abcdefABCDEF") >= 0) return; UpdateRendering(settings => settings.FogColor = value, nameof(FogColor)); }
    }
    /// <summary>线性雾开始距离。</summary>
    public double FogNear
    {
        get => Rendering?.FogNear ?? 10;
        set { if (!double.IsFinite(value)) return; UpdateRendering(settings => { settings.FogNear = Math.Clamp(value, 0, 9999); if (settings.FogFar <= settings.FogNear) settings.FogFar = settings.FogNear + 1; }, nameof(FogNear)); OnPropertyChanged(nameof(FogFar)); }
    }
    /// <summary>线性雾结束距离。</summary>
    public double FogFar
    {
        get => Rendering?.FogFar ?? 100;
        set { if (!double.IsFinite(value)) return; UpdateRendering(settings => settings.FogFar = Math.Clamp(value, settings.FogNear + 0.1, 10000), nameof(FogFar)); }
    }
    /// <summary>指数雾密度。</summary>
    public double FogDensity
    {
        get => Rendering?.FogDensity ?? 0.01;
        set { if (!double.IsFinite(value)) return; UpdateRendering(settings => settings.FogDensity = Math.Clamp(value, 0, 1), nameof(FogDensity)); }
    }
    private static readonly string[] ToneMappings = ["None", "Linear", "Reinhard", "Cineon", "ACESFilmic", "AgX", "Neutral"];
    /// <summary>色调映射下拉选项索引。</summary>
    public int ToneMappingIndex
    {
        get { var index = Array.IndexOf(ToneMappings, Rendering?.ToneMapping); return index < 0 ? 4 : index; }
        set { if ((uint)value < (uint)ToneMappings.Length) UpdateRendering(settings => settings.ToneMapping = ToneMappings[value], nameof(ToneMappingIndex)); }
    }
    private static readonly string[] LightingModes = ["Auto", "Custom", "Native", "Mixed"];
    /// <summary>光照来源模式索引。</summary>
    public int LightingModeIndex
    {
        get { var index = Array.IndexOf(LightingModes, Rendering?.LightingMode); return index < 0 ? 0 : index; }
        set { if ((uint)value < (uint)LightingModes.Length) UpdateRendering(settings => settings.LightingMode = LightingModes[value], nameof(LightingModeIndex)); }
    }

    /// <summary>原生光照模式下当前场景缺少有效灯光时的状态提示。</summary>
    public string NativeLightingStatusText
    {
        get
        {
            if (Rendering?.LightingMode != "Native") return "";
            var nativeLights = _webState?.NativeLightInfo ?? [];
            var overrides = (Rendering.NativeLightOverrides ?? []).ToDictionary(light => light.Id, StringComparer.Ordinal);
            if (nativeLights.Any(light => overrides.GetValueOrDefault(light.Id)?.Enabled ?? light.Enabled)) return "";
            return ModelText(nativeLights.Count == 0 ? "Scene3DNativeLightingMissing" : "Scene3DNativeLightingDisabled");
        }
    }

    /// <summary>工作台预览端当前实际生效的质量与渲染效果状态。</summary>
    public string RendererQualityStatusText
    {
        get
        {
            var status = _webState?.RendererStatus;
            if (status == null) return ModelText("Scene3DQualityStatusWaiting");
            var requested = Rendering;
            string Effect(string name, bool desired, bool active) => desired && !active
                ? string.Format(ModelText("Scene3DEffectLimitedByQuality"), ModelText(name))
                : string.Format(ModelText("Scene3DEffectStatus"), ModelText(name), ModelText(active ? "Scene3DEffectOn" : "Scene3DEffectOff"));
            var effects = string.Join(" · ",
                Effect("Scene3DShadowsEnabled", requested?.ShadowsEnabled == true, status.ShadowsEnabled),
                Effect("Scene3DAO", requested?.AoEnabled == true, status.AoEnabled),
                Effect("Scene3DBloom", requested?.BloomEnabled == true, status.BloomEnabled),
                Effect("Scene3DDepthOfField", requested?.DofEnabled == true, status.DofEnabled));
            var capability = status.PostProcessingAvailable
                ? ModelText("Scene3DPostProcessingReady")
                : ModelText("Scene3DPostProcessingUnavailable");
            return string.Format(ModelText("Scene3DQualityStatusFormat"), ModelText("Scene3DQuality" + status.Preset), status.PixelRatio,
                status.ShadowsEnabled ? status.ShadowMapSize : 0, status.MaxTextureSize, effects, capability);
        }
    }

    /// <summary>将当前场景切换为标准赛事软件布光。</summary>
    /// <returns>默认布光成功应用时返回 true。</returns>
    public bool EnableDefaultLighting() => ApplyLightingPreset(0);

    /// <summary>将指定渲染效果恢复为默认设置。</summary>
    /// <param name="effect">效果标识：Shadow、Bloom、AO、DOF、Vignette、Color 或 Tone。</param>
    public void ResetRenderingEffect(string effect)
    {
        var settings = Rendering;
        if (settings == null) return;
        switch (effect)
        {
            case "Shadow": settings.ShadowsEnabled = false; settings.ShadowMapSize = 2048; settings.ShadowBias = -0.0005; settings.ShadowNormalBias = 0.02; settings.ShadowRadius = 4; settings.ShadowIntensity = 0.75; settings.ShadowCoverage = 80; settings.ShadowCenterMode = "Auto"; settings.ShadowCenter = [0, 0, 0]; settings.ShadowNear = 0.5; settings.ShadowFar = 500; break;
            case "Bloom": settings.BloomEnabled = false; settings.BloomStrength = 0.25; settings.BloomThreshold = 1; settings.BloomRadius = 0.4; break;
            case "AO": settings.AoEnabled = false; settings.AoIntensity = 1; settings.AoRadius = 0.5; break;
            case "DOF": settings.DofEnabled = false; settings.DofFocusDistance = 8; settings.DofAperture = 0.0001; settings.DofMaxBlur = 0.01; settings.DofAutoFocus = false; settings.DofFocusMode = "Manual"; settings.DofFocusSlot = 0; settings.DofFocusPoint = [0, 1, 0]; break;
            case "Vignette": settings.VignetteEnabled = false; settings.VignetteStrength = 0.25; settings.VignetteRadius = 0.45; settings.VignetteSoftness = 0.42; break;
            case "Color": settings.Contrast = 1; settings.Saturation = 1; settings.ColorTemperature = 0; settings.HueShift = 0; break;
            case "Tone": settings.ToneMapping = "ACESFilmic"; settings.Exposure = 1; break;
            default: return;
        }
        PushRendering(settings); RefreshRenderingEditor();
    }

    /// <summary>将当前场景的完整渲染配置恢复为默认值。</summary>
    public void ResetRenderingDefaults()
    {
        var defaults = new Scene3DRenderSettings();
        PushRendering(defaults); RefreshRenderingEditor();
    }

    private void UpdateRendering(Action<Scene3DRenderSettings> update, string property)
    {
        var settings = Rendering;
        if (settings == null) return;
        update(settings);
        PushRendering(settings);
        OnPropertyChanged(property);
        if (property == nameof(LightingModeIndex)) OnPropertyChanged(nameof(NativeLightingStatusText));
        if (property == nameof(ShadowCenterModeIndex)) OnPropertyChanged(nameof(IsShadowCenterManual));
    }

    private void OnRenderingSettingsChanged(object? sender, EventArgs e) { RefreshLightList(); RefreshNativeLightList(); RefreshRenderingEditor(); }
    private void RefreshLightList()
    {
        EditableLights.Clear();
        foreach (var light in Rendering?.Lights ?? []) EditableLights.Add(light);
        SelectedLightIndex = EditableLights.Count == 0 ? -1 : Math.Min(SelectedLightIndex, EditableLights.Count - 1);
        OnPropertyChanged(nameof(EditableLights)); OnPropertyChanged(nameof(SelectedLightIndex));
    }
    private void RefreshNativeLightList()
    {
        EditableNativeLights.Clear();
        var overrides = (Rendering?.NativeLightOverrides ?? []).ToDictionary(light => light.Id, StringComparer.Ordinal);
        foreach (var source in _webState?.NativeLightInfo ?? [])
            EditableNativeLights.Add(CloneLight(overrides.GetValueOrDefault(source.Id) ?? source));
        OnPropertyChanged(nameof(EditableNativeLights));
    }
    private static Scene3DLightSettings CloneLight(Scene3DLightSettings light) => new()
    {
        Id = light.Id, Name = light.Name, Type = light.Type, Enabled = light.Enabled, Color = light.Color, GroundColor = light.GroundColor, Intensity = light.Intensity,
        Position = light.Position.ToArray(), Target = light.Target.ToArray(), Distance = light.Distance, Decay = light.Decay,
        Angle = light.Angle, Penumbra = light.Penumbra, CastShadow = light.CastShadow
    };
    private void OnNativeLightInfoChanged(object? sender, EventArgs e)
    {
        RefreshNativeLightList();
        OnPropertyChanged(nameof(NativeLightingStatusText));
    }
    private void OnRendererStatusChanged(object? sender, EventArgs e) => OnPropertyChanged(nameof(RendererQualityStatusText));
    private void RefreshRenderingEditor()
    {
        OnPropertyChanged(nameof(ShadowsEnabled)); OnPropertyChanged(nameof(RenderExposure)); OnPropertyChanged(nameof(BloomEnabled));
        OnPropertyChanged(nameof(VignetteEnabled)); OnPropertyChanged(nameof(RenderContrast)); OnPropertyChanged(nameof(RenderSaturation));
        OnPropertyChanged(nameof(AoEnabled)); OnPropertyChanged(nameof(AoIntensity)); OnPropertyChanged(nameof(AoRadius)); OnPropertyChanged(nameof(DofEnabled)); OnPropertyChanged(nameof(DofAutoFocus));
        OnPropertyChanged(nameof(DofFocusModeIndex)); OnPropertyChanged(nameof(IsDofCustomPoint)); OnPropertyChanged(nameof(DofFocusX)); OnPropertyChanged(nameof(DofFocusY)); OnPropertyChanged(nameof(DofFocusZ));
        OnPropertyChanged(nameof(DofFocusDistance)); OnPropertyChanged(nameof(DofFocusSlotIndex)); OnPropertyChanged(nameof(DofAperture)); OnPropertyChanged(nameof(DofMaxBlur));
        OnPropertyChanged(nameof(RenderColorTemperature)); OnPropertyChanged(nameof(RenderHueShift));
        OnPropertyChanged(nameof(BloomStrength)); OnPropertyChanged(nameof(BloomThreshold)); OnPropertyChanged(nameof(BloomRadius)); OnPropertyChanged(nameof(VignetteStrength)); OnPropertyChanged(nameof(VignetteRadius)); OnPropertyChanged(nameof(VignetteSoftness)); OnPropertyChanged(nameof(ShadowMapSizeIndex));
        OnPropertyChanged(nameof(ShadowNormalBias)); OnPropertyChanged(nameof(ShadowRadius)); OnPropertyChanged(nameof(ShadowIntensity)); OnPropertyChanged(nameof(ShadowCoverage));
        OnPropertyChanged(nameof(ShadowBias)); OnPropertyChanged(nameof(ShadowCenterModeIndex)); OnPropertyChanged(nameof(ShadowCenterX)); OnPropertyChanged(nameof(ShadowCenterY)); OnPropertyChanged(nameof(ShadowCenterZ)); OnPropertyChanged(nameof(ShadowNear)); OnPropertyChanged(nameof(ShadowFar));
        OnPropertyChanged(nameof(RendererQualityStatusText));
        OnPropertyChanged(nameof(FogModeIndex)); OnPropertyChanged(nameof(FogColor)); OnPropertyChanged(nameof(FogNear)); OnPropertyChanged(nameof(FogFar)); OnPropertyChanged(nameof(FogDensity));
        OnPropertyChanged(nameof(ToneMappingIndex));
        OnPropertyChanged(nameof(LightingModeIndex)); OnPropertyChanged(nameof(NativeLightingStatusText)); RefreshNativeLightList();
    }

    private void PushRendering(Scene3DRenderSettings settings)
    {
        if (_webState?.IsEditing == true) _webState.SetRenderingDraft(settings);
        else _renderSettings?.Update(settings);
    }

    // ======== 天空贴图 ========

    /// <summary>共享天空贴图设置服务（供 View 订阅变化并更新背景）。</summary>
    public Scene3DSkyService? Sky => _sky;

    /// <summary>当前天空贴图文件名；未设置时为提示文本。</summary>
    public string SkyImageName
    {
        get
        {
            var path = _webState?.IsEditing == true ? _webState.SkyDraft?.ImagePath : _sky?.ImagePath;
            return string.IsNullOrWhiteSpace(path) ? ModelText("Scene3DSkyNone") : Path.GetFileName(path);
        }
    }

    private void OnSkyChanged(object? sender, EventArgs e) => OnPropertyChanged(nameof(SkyImageName));

    /// <summary>环境光强度。</summary>
    public double LightAmbient
    {
        get => _lightAmbient;
        set { _lightAmbient = value; OnPropertyChanged(); PushLighting(); }
    }

    /// <summary>主光强度。</summary>
    public double LightKey
    {
        get => _lightKey;
        set { _lightKey = value; OnPropertyChanged(); PushLighting(); }
    }

    /// <summary>补光强度。</summary>
    public double LightFill
    {
        get => _lightFill;
        set { _lightFill = value; OnPropertyChanged(); PushLighting(); }
    }

    /// <summary>轮廓光强度。</summary>
    public double LightRim
    {
        get => _lightRim;
        set { _lightRim = value; OnPropertyChanged(); PushLighting(); }
    }

    /// <summary>舞台点光强度。</summary>
    public double LightSpot
    {
        get => _lightSpot;
        set { _lightSpot = value; OnPropertyChanged(); PushLighting(); }
    }

    /// <summary>色温：-1 偏冷，0 默认，+1 偏暖。</summary>
    public double LightWarmth
    {
        get => _lightWarmth;
        set { _lightWarmth = value; OnPropertyChanged(); PushLighting(); }
    }

    /// <summary>恢复默认灯光。</summary>
    public void ResetLighting()
    {
        _lightAmbient = 1;
        _lightKey = 1;
        _lightFill = 1;
        _lightRim = 1;
        _lightSpot = 1;
        _lightWarmth = 0;
        OnPropertyChanged(nameof(LightAmbient));
        OnPropertyChanged(nameof(LightKey));
        OnPropertyChanged(nameof(LightFill));
        OnPropertyChanged(nameof(LightRim));
        OnPropertyChanged(nameof(LightSpot));
        OnPropertyChanged(nameof(LightWarmth));
        PushLighting();
    }

    /// <summary>环境参数操作的当前模式说明。</summary>
    public string EnvironmentModeLabel => _webState?.IsEditing == true ? ModelText("Scene3DEnvironmentDraftHint") : "";
    /// <summary>天气参数按钮的当前动作名称。</summary>
    public string WeatherApplyLabel => ModelText(_webState?.IsEditing == true ? "Scene3DWeatherPreview" : "Scene3DWeatherApply");
    /// <summary>天空参数按钮的当前动作名称。</summary>
    public string SkyApplyLabel => ModelText(_webState?.IsEditing == true ? "Scene3DSkyPreview" : "Scene3DSkyApplyOptions");
    private void RefreshLightingEditor()
    {
        var settings = _webState?.IsEditing == true ? _webState.LightingDraft : _lighting?.Settings;
        if (settings == null) return;
        _lightAmbient = settings.Ambient; _lightKey = settings.Key; _lightFill = settings.Fill;
        _lightRim = settings.Rim; _lightSpot = settings.Spot; _lightWarmth = settings.Warmth;
        OnPropertyChanged(nameof(LightAmbient)); OnPropertyChanged(nameof(LightKey)); OnPropertyChanged(nameof(LightFill));
        OnPropertyChanged(nameof(LightRim)); OnPropertyChanged(nameof(LightSpot)); OnPropertyChanged(nameof(LightWarmth));
    }

    private void PushLighting()
    {
        var settings = new Scene3DLightingSettings
        {
            Ambient = _lightAmbient,
            Key = _lightKey,
            Fill = _lightFill,
            Rim = _lightRim,
            Spot = _lightSpot,
            Warmth = _lightWarmth
        };
        if (_webState?.IsEditing == true) _webState.SetLightingDraft(settings); else _lighting?.Update(settings);
    }
}
