namespace neo_bpsys_wpf.ViewModels.Pages;

public partial class Scene3DPageViewModel
{
    private static readonly string[] QualityPresets = ["Performance", "Balanced", "Quality", "Extreme", "Custom"];

    private neo_bpsys_wpf.Core.Models.Scene3DCustomRenderQuality CustomQuality(bool preview)
    {
        var source = preview ? _settings?.Settings.Scene3DPreviewCustomQuality : _settings?.Settings.Scene3DOutputCustomQuality;
        return source == null ? preview ? new() : new() { ShadowMapSize = 2048, ShadowLightLimit = 2, PostProcessingScale = 0.85 }
            : new() { ShadowMapSize = source.ShadowMapSize, ShadowLightLimit = source.ShadowLightLimit, AoSamples = source.AoSamples,
                AoDenoiseSamples = source.AoDenoiseSamples, PostProcessingScale = source.PostProcessingScale, BloomAllowed = source.BloomAllowed,
                DofAllowed = source.DofAllowed, PointShadowAllowed = source.PointShadowAllowed };
    }
    private void UpdateCustomQuality(bool preview, Action<neo_bpsys_wpf.Core.Models.Scene3DCustomRenderQuality> update, string property)
    {
        if (_settings == null) return;
        var value = CustomQuality(preview);
        update(value);
        if (value.ShadowMapSize is not (256 or 512 or 1024 or 2048 or 4096) || value.ShadowLightLimit is < 0 or > 8 ||
            value.AoSamples is < 4 or > 32 || value.AoDenoiseSamples is < 4 or > 32 || !double.IsFinite(value.PostProcessingScale) || value.PostProcessingScale is < 0.5 or > 1) return;
        if (preview) { _settings.Settings.Scene3DPreviewCustomQuality = value; _settings.Settings.Scene3DPreviewQualityPreset = "Custom"; OnPropertyChanged(nameof(PreviewQualityPresetIndex)); }
        else { _settings.Settings.Scene3DOutputCustomQuality = value; _settings.Settings.Scene3DOutputQualityPreset = "Custom"; OnPropertyChanged(nameof(OutputQualityPresetIndex)); }
        OnPropertyChanged(property); _ = SaveFeatureSettingAsync();
    }

    /// <summary>预览自定义阴影贴图尺寸。</summary>
    public int PreviewCustomShadowMapSize { get => CustomQuality(true).ShadowMapSize; set => UpdateCustomQuality(true, q => q.ShadowMapSize = value, nameof(PreviewCustomShadowMapSize)); }
    /// <summary>输出自定义阴影贴图尺寸。</summary>
    public int OutputCustomShadowMapSize { get => CustomQuality(false).ShadowMapSize; set => UpdateCustomQuality(false, q => q.ShadowMapSize = value, nameof(OutputCustomShadowMapSize)); }
    /// <summary>预览自定义阴影光源上限。</summary>
    public int PreviewCustomShadowLightLimit { get => CustomQuality(true).ShadowLightLimit; set => UpdateCustomQuality(true, q => q.ShadowLightLimit = value, nameof(PreviewCustomShadowLightLimit)); }
    /// <summary>输出自定义阴影光源上限。</summary>
    public int OutputCustomShadowLightLimit { get => CustomQuality(false).ShadowLightLimit; set => UpdateCustomQuality(false, q => q.ShadowLightLimit = value, nameof(OutputCustomShadowLightLimit)); }
    /// <summary>预览自定义 GTAO 采样数。</summary>
    public int PreviewCustomAoSamples { get => CustomQuality(true).AoSamples; set => UpdateCustomQuality(true, q => q.AoSamples = value, nameof(PreviewCustomAoSamples)); }
    /// <summary>输出自定义 GTAO 采样数。</summary>
    public int OutputCustomAoSamples { get => CustomQuality(false).AoSamples; set => UpdateCustomQuality(false, q => q.AoSamples = value, nameof(OutputCustomAoSamples)); }
    /// <summary>预览自定义 GTAO 降噪采样数。</summary>
    public int PreviewCustomAoDenoiseSamples { get => CustomQuality(true).AoDenoiseSamples; set => UpdateCustomQuality(true, q => q.AoDenoiseSamples = value, nameof(PreviewCustomAoDenoiseSamples)); }
    /// <summary>输出自定义 GTAO 降噪采样数。</summary>
    public int OutputCustomAoDenoiseSamples { get => CustomQuality(false).AoDenoiseSamples; set => UpdateCustomQuality(false, q => q.AoDenoiseSamples = value, nameof(OutputCustomAoDenoiseSamples)); }
    /// <summary>预览自定义后处理分辨率比例。</summary>
    public double PreviewCustomPostProcessingScale { get => CustomQuality(true).PostProcessingScale; set => UpdateCustomQuality(true, q => q.PostProcessingScale = value, nameof(PreviewCustomPostProcessingScale)); }
    /// <summary>输出自定义后处理分辨率比例。</summary>
    public double OutputCustomPostProcessingScale { get => CustomQuality(false).PostProcessingScale; set => UpdateCustomQuality(false, q => q.PostProcessingScale = value, nameof(OutputCustomPostProcessingScale)); }
    /// <summary>预览自定义 Bloom 是否可用。</summary>
    public bool PreviewCustomBloomAllowed { get => CustomQuality(true).BloomAllowed; set => UpdateCustomQuality(true, q => q.BloomAllowed = value, nameof(PreviewCustomBloomAllowed)); }
    /// <summary>输出自定义 Bloom 是否可用。</summary>
    public bool OutputCustomBloomAllowed { get => CustomQuality(false).BloomAllowed; set => UpdateCustomQuality(false, q => q.BloomAllowed = value, nameof(OutputCustomBloomAllowed)); }
    /// <summary>预览自定义景深是否可用。</summary>
    public bool PreviewCustomDofAllowed { get => CustomQuality(true).DofAllowed; set => UpdateCustomQuality(true, q => q.DofAllowed = value, nameof(PreviewCustomDofAllowed)); }
    /// <summary>输出自定义景深是否可用。</summary>
    public bool OutputCustomDofAllowed { get => CustomQuality(false).DofAllowed; set => UpdateCustomQuality(false, q => q.DofAllowed = value, nameof(OutputCustomDofAllowed)); }
    /// <summary>预览自定义点光源阴影是否可用。</summary>
    public bool PreviewCustomPointShadowAllowed { get => CustomQuality(true).PointShadowAllowed; set => UpdateCustomQuality(true, q => q.PointShadowAllowed = value, nameof(PreviewCustomPointShadowAllowed)); }
    /// <summary>输出自定义点光源阴影是否可用。</summary>
    public bool OutputCustomPointShadowAllowed { get => CustomQuality(false).PointShadowAllowed; set => UpdateCustomQuality(false, q => q.PointShadowAllowed = value, nameof(OutputCustomPointShadowAllowed)); }
    /// <summary>通知工作台刷新由其他导演入口修改的透明输出设置。</summary>
    public void RefreshTransparentOutput() => OnPropertyChanged(nameof(TransparentOutput));

    /// <summary>预览渲染像素倍率上限。</summary>
    public double PreviewPixelRatio
    {
        get => _settings?.Settings.Scene3DPreviewPixelRatio ?? 1;
        set
        {
            if (_settings == null || !double.IsFinite(value) || value is < 0.25 or > 2 || PreviewPixelRatio == value) return;
            _settings.Settings.Scene3DPreviewPixelRatio = value;
            _settings.Settings.Scene3DPreviewQualityPreset = "Custom";
            OnPropertyChanged(); OnPropertyChanged(nameof(PreviewQualityPresetIndex)); _ = SaveFeatureSettingAsync();
        }
    }

    /// <summary>输出渲染像素倍率上限。</summary>
    public double OutputPixelRatio
    {
        get => _settings?.Settings.Scene3DOutputPixelRatio ?? 2;
        set
        {
            if (_settings == null || !double.IsFinite(value) || value is < 0.25 or > 2 || OutputPixelRatio == value) return;
            _settings.Settings.Scene3DOutputPixelRatio = value;
            _settings.Settings.Scene3DOutputQualityPreset = "Custom";
            OnPropertyChanged(); OnPropertyChanged(nameof(OutputQualityPresetIndex)); _ = SaveFeatureSettingAsync();
        }
    }

    /// <summary>工作台质量档位；Custom 使用独立帧率和像素倍率。</summary>
    public int PreviewQualityPresetIndex
    {
        get { var index = Array.IndexOf(QualityPresets, _settings?.Settings.Scene3DPreviewQualityPreset ?? "Custom"); return index < 0 ? 4 : index; }
        set => SetQualityPreset(true, value);
    }

    /// <summary>OBS 输出质量档位；Custom 使用独立帧率和像素倍率。</summary>
    public int OutputQualityPresetIndex
    {
        get { var index = Array.IndexOf(QualityPresets, _settings?.Settings.Scene3DOutputQualityPreset ?? "Custom"); return index < 0 ? 4 : index; }
        set => SetQualityPreset(false, value);
    }

    private void SetQualityPreset(bool preview, int index)
    {
        if (_settings == null || (uint)index >= (uint)QualityPresets.Length) return;
        var value = QualityPresets[index];
        if (preview)
        {
            _settings.Settings.Scene3DPreviewQualityPreset = value;
            if (index < 4) (_settings.Settings.Scene3DPreviewFps, _settings.Settings.Scene3DPreviewPixelRatio) = index switch
            { 0 => (24, 0.75), 1 => (30, 1), 2 => (45, 1.5), _ => (60, 2) };
            OnPropertyChanged(nameof(PreviewQualityPresetIndex)); OnPropertyChanged(nameof(PreviewFps)); OnPropertyChanged(nameof(PreviewPixelRatio));
        }
        else
        {
            _settings.Settings.Scene3DOutputQualityPreset = value;
            if (index < 4) (_settings.Settings.Scene3DOutputFps, _settings.Settings.Scene3DOutputPixelRatio) = index switch
            { 0 => (30, 1), 1 => (60, 1), 2 => (60, 1.5), _ => (60, 2) };
            OnPropertyChanged(nameof(OutputQualityPresetIndex)); OnPropertyChanged(nameof(OutputFps)); OnPropertyChanged(nameof(OutputPixelRatio));
        }
        _ = SaveFeatureSettingAsync();
    }

    /// <summary>Web 输出透明背景；变更后同步至所有客户端。</summary>
    public bool TransparentOutput
    {
        get => _settings?.Settings.Scene3DTransparentBackground ?? false;
        set
        {
            if (_settings == null || TransparentOutput == value) return;
            _settings.Settings.Scene3DTransparentBackground = value;
            OnPropertyChanged(); _ = SaveFeatureSettingAsync();
        }
    }

    /// <summary>独立 Host 端口；修改后通过重新检测按钮重启 Host。</summary>
    public int WebOutputPort
    {
        get => _settings?.Settings.Scene3DPort ?? 19528;
        set
        {
            if (_settings == null || value is < 1024 or > 65535 || WebOutputPort == value) return;
            _settings.Settings.Scene3DPort = value;
            OnPropertyChanged(); _ = SaveFeatureSettingAsync();
        }
    }

    /// <summary>预览目标帧率（1 至 120）。</summary>
    public int PreviewFps
    {
        get => _settings?.Settings.Scene3DPreviewFps ?? 30;
        set
        {
            if (_settings == null || value is < 1 or > 120 || PreviewFps == value) return;
            _settings.Settings.Scene3DPreviewFps = value;
            _settings.Settings.Scene3DPreviewQualityPreset = "Custom";
            OnPropertyChanged(); OnPropertyChanged(nameof(PreviewQualityPresetIndex)); _ = SaveFeatureSettingAsync();
        }
    }

    /// <summary>输出目标帧率（1 至 120）。</summary>
    public int OutputFps
    {
        get => _settings?.Settings.Scene3DOutputFps ?? 60;
        set
        {
            if (_settings == null || value is < 1 or > 120 || OutputFps == value) return;
            _settings.Settings.Scene3DOutputFps = value;
            _settings.Settings.Scene3DOutputQualityPreset = "Custom";
            OnPropertyChanged(); OnPropertyChanged(nameof(OutputQualityPresetIndex)); _ = SaveFeatureSettingAsync();
        }
    }
}
