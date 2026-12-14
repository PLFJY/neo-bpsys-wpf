using System.IO;
using neo_bpsys_wpf.Core.Models.Scene3D;
using neo_bpsys_wpf.Services.Scene3D;

namespace neo_bpsys_wpf.ViewModels.Pages;

public partial class Scene3DPageViewModel
{
    // ======== 灯光设置 ========

    /// <summary>共享灯光设置服务（供 View 订阅变化并重建灯光）。</summary>
    public Scene3DLightingService? Lighting => _lighting;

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
