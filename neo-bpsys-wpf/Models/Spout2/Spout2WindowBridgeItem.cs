using CommunityToolkit.Mvvm.ComponentModel;
using neo_bpsys_wpf.Services.Spout2;

namespace neo_bpsys_wpf.Models.Spout2;

/// <summary>
/// 单个前台窗口的桥接条目，供后台页面绑定。
/// </summary>
public sealed class Spout2WindowBridgeItem : ObservableObject
{
    private readonly Action<Spout2WindowBridgeItem, bool> _onEnabledChanged;
    private bool _isEnabled;
    private bool _isWindowOpen;
    private bool _isMinimized;
    private Spout2WindowBridgeState _bridgeState;
    private string? _errorMessage;
    private double _fps;
    private int _width;
    private int _height;
    private string _adapterName = string.Empty;
    private string _senderName;

    /// <summary>
    /// 创建条目。
    /// </summary>
    internal Spout2WindowBridgeItem(
        string windowId,
        string displayName,
        string senderName,
        bool isEnabled,
        Action<Spout2WindowBridgeItem, bool> onEnabledChanged)
    {
        WindowId = windowId;
        DisplayName = displayName;
        _senderName = senderName;
        _isEnabled = isEnabled;
        _bridgeState = isEnabled ? Spout2WindowBridgeState.NotOpened : Spout2WindowBridgeState.Disabled;
        _onEnabledChanged = onEnabledChanged;
    }

    /// <summary>前台窗口 Canonical ID。</summary>
    public string WindowId { get; }

    /// <summary>用户可见的窗口名称。</summary>
    public string DisplayName { get; }

    /// <summary>当前 Spout 发送者名称。</summary>
    public string SenderName
    {
        get => _senderName;
        private set => SetProperty(ref _senderName, value);
    }

    /// <summary>是否允许输出。</summary>
    public bool IsEnabled
    {
        get => _isEnabled;
        set
        {
            if (SetProperty(ref _isEnabled, value))
            {
                _onEnabledChanged(this, value);
            }
        }
    }

    /// <summary>前台窗口当前是否已创建。</summary>
    public bool IsWindowOpen
    {
        get => _isWindowOpen;
        private set => SetProperty(ref _isWindowOpen, value);
    }

    /// <summary>前台窗口当前是否最小化。</summary>
    public bool IsMinimized
    {
        get => _isMinimized;
        private set => SetProperty(ref _isMinimized, value);
    }

    /// <summary>UI 输出状态。</summary>
    public Spout2WindowBridgeState BridgeState
    {
        get => _bridgeState;
        private set
        {
            if (SetProperty(ref _bridgeState, value))
            {
                OnPropertyChanged(nameof(StatusText));
                OnPropertyChanged(nameof(IsRunning));
            }
        }
    }

    /// <summary>状态文本（本地化）。</summary>
    public string StatusText => BridgeState switch
    {
        Spout2WindowBridgeState.Disabled => Spout2Localization.Get("StateDisabled"),
        Spout2WindowBridgeState.NotOpened => Spout2Localization.Get("StateNotOpened"),
        Spout2WindowBridgeState.Hidden => Spout2Localization.Get("StateHidden"),
        Spout2WindowBridgeState.Minimized => Spout2Localization.Get("StateMinimized"),
        Spout2WindowBridgeState.Starting => Spout2Localization.Get("StateStarting"),
        Spout2WindowBridgeState.Streaming => Spout2Localization.Get("StateStreaming"),
        Spout2WindowBridgeState.Stopped => Spout2Localization.Get("StateStopped"),
        Spout2WindowBridgeState.Faulted => Spout2Localization.Get("StateFaulted"),
        Spout2WindowBridgeState.Unsupported => Spout2Localization.Get("StateUnsupported"),
        Spout2WindowBridgeState.WaitingRetry => Spout2Localization.Get("StateWaitingRetry"),
        Spout2WindowBridgeState.OutputDisabled => Spout2Localization.Get("StateOutputDisabled"),
        _ => string.Empty
    };

    /// <summary>当前是否正在输出。</summary>
    public bool IsRunning => BridgeState == Spout2WindowBridgeState.Streaming;

    /// <summary>当前错误信息。</summary>
    public string? ErrorMessage
    {
        get => _errorMessage;
        private set
        {
            if (SetProperty(ref _errorMessage, value))
            {
                OnPropertyChanged(nameof(HasError));
            }
        }
    }

    /// <summary>是否有错误信息。</summary>
    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);

    /// <summary>输出细节文本（分辨率、帧率、GPU）。</summary>
    public string DetailText
    {
        get
        {
            if (_width <= 0 || _height <= 0)
            {
                return string.Empty;
            }

            var parts = new List<string>
            {
                Spout2Localization.Format("DetailSizeFormat", _width, _height),
                Spout2Localization.Format("DetailFpsFormat", _fps)
            };

            if (!string.IsNullOrWhiteSpace(_adapterName))
            {
                parts.Add(Spout2Localization.Format("DetailAdapterFormat", _adapterName));
            }

            return string.Join(" · ", parts);
        }
    }

    /// <summary>是否有输出细节。</summary>
    public bool HasDetail => !string.IsNullOrEmpty(DetailText);

    /// <summary>
    /// 在界面语言变化后通知所有本地化文本属性重新读取资源。
    /// </summary>
    internal void RefreshLocalization()
    {
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(DetailText));
        OnPropertyChanged(nameof(HasDetail));
    }

    /// <summary>实测发送帧率。</summary>
    public double Fps => _fps;

    internal void SetPresence(bool created, bool minimized)
    {
        IsWindowOpen = created;
        IsMinimized = minimized;
    }

    internal void SetState(Spout2WindowBridgeState state)
    {
        BridgeState = state;
    }

    internal void SetError(string? error)
    {
        ErrorMessage = string.IsNullOrWhiteSpace(error) ? null : error;
    }

    internal void UpdateNativeStatus(
        Spout2WindowBridgeState state,
        int width,
        int height,
        double fps,
        string? senderName,
        string? adapterName)
    {
        var metricsChanged = _width != width
                             || _height != height
                             || Math.Abs(_fps - fps) > 0.001
                             || !string.Equals(_adapterName, adapterName, StringComparison.Ordinal);
        _width = width;
        _height = height;
        _fps = fps;
        _adapterName = adapterName ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(senderName))
        {
            SenderName = senderName;
        }

        if (metricsChanged)
        {
            OnPropertyChanged(nameof(Fps));
            OnPropertyChanged(nameof(DetailText));
            OnPropertyChanged(nameof(HasDetail));
        }

        SetState(state);
    }

    internal void ClearNativeMetrics()
    {
        bool hadMetrics = _width != 0
                          || _height != 0
                          || Math.Abs(_fps) > 0.001
                          || !string.IsNullOrEmpty(_adapterName);
        _width = 0;
        _height = 0;
        _fps = 0;
        _adapterName = string.Empty;
        if (!hadMetrics)
        {
            return;
        }

        OnPropertyChanged(nameof(Fps));
        OnPropertyChanged(nameof(DetailText));
        OnPropertyChanged(nameof(HasDetail));
    }
}
