namespace neo_bpsys_wpf.ViewModels.Pages;

public partial class Scene3DPageViewModel
{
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
            OnPropertyChanged(); _ = SaveFeatureSettingAsync();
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
            OnPropertyChanged(); _ = SaveFeatureSettingAsync();
        }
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
            OnPropertyChanged(); _ = SaveFeatureSettingAsync();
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
            OnPropertyChanged(); _ = SaveFeatureSettingAsync();
        }
    }
}
