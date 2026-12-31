using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using neo_bpsys_wpf.Core.Abstractions;
using neo_bpsys_wpf.Models.Spout2;
using neo_bpsys_wpf.Services.Spout2;
using WPFLocalizeExtension.Engine;

namespace neo_bpsys_wpf.ViewModels.Pages;

/// <summary>
/// Spout2 桥接后台页面的视图模型。
/// </summary>
public sealed partial class Spout2WindowBridgePageViewModel : ViewModelBase
{
    private static readonly int[] DefaultFpsOptions = [30, 60, 120];
    private static readonly IReadOnlyList<Spout2OutputResolution> DefaultResolutionOptions =
    [
        new Spout2OutputResolution(1280, 720, "720p"),
        new Spout2OutputResolution(1920, 1080, "1080p"),
        new Spout2OutputResolution(2560, 1440, "1440p")
    ];
    private static readonly ObservableCollection<Spout2WindowBridgeItem> DesignWindows = new();
    private readonly ISpout2WindowBridgeService? _service;

    /// <summary>
    /// 初始化设计时视图模型。
    /// </summary>
    public Spout2WindowBridgePageViewModel()
    {
    }

    /// <summary>
    /// 初始化视图模型。
    /// </summary>
    /// <param name="service">桥接服务。</param>
    /// <exception cref="ArgumentNullException"><paramref name="service"/> 为 <see langword="null"/>。</exception>
    public Spout2WindowBridgePageViewModel(ISpout2WindowBridgeService service)
    {
        ArgumentNullException.ThrowIfNull(service);
        _service = service;
        _service.PropertyChanged += OnServicePropertyChanged;
        _service.Windows.CollectionChanged += OnWindowsCollectionChanged;
        LocalizeDictionary.Instance.PropertyChanged += OnLocalizeDictionaryPropertyChanged;
    }

    /// <summary>前台窗口条目集合。</summary>
    public ObservableCollection<Spout2WindowBridgeItem> Windows =>
        _service?.Windows ?? DesignWindows;

    /// <summary>可选目标帧率。</summary>
    public IReadOnlyList<int> TargetFpsOptions =>
        _service?.TargetFpsOptions ?? DefaultFpsOptions;

    /// <summary>可选输出分辨率。</summary>
    public IReadOnlyList<Spout2OutputResolution> OutputResolutionOptions =>
        _service?.OutputResolutionOptions ?? DefaultResolutionOptions;

    /// <summary>当前输出分辨率。</summary>
    public Spout2OutputResolution OutputResolution
    {
        get => _service?.OutputResolution ?? DefaultResolutionOptions[1];
        set
        {
            if (_service is null || value is null || ReferenceEquals(_service.OutputResolution, value))
            {
                return;
            }

            _service.OutputResolution = value;
            OnPropertyChanged();
        }
    }

    /// <summary>是否启用 Spout2 总输出。</summary>
    public bool IsOutputEnabled
    {
        get => _service?.IsOutputEnabled ?? false;
        set
        {
            if (_service is null || _service.IsOutputEnabled == value)
            {
                return;
            }

            _service.IsOutputEnabled = value;
            OnPropertyChanged();
        }
    }

    /// <summary>目标帧率。</summary>
    public int TargetFps
    {
        get => _service?.TargetFps ?? 60;
        set
        {
            if (_service is null || _service.TargetFps == value)
            {
                return;
            }

            _service.TargetFps = value;
            OnPropertyChanged();
        }
    }

    /// <summary>是否通过离屏渲染输出，前台窗口移至屏幕外后仍由硬件捕获发送。</summary>
    public bool UseOffscreenRendering
    {
        get => _service?.UseOffscreenRendering ?? false;
        set
        {
            if (_service is null || _service.UseOffscreenRendering == value)
            {
                return;
            }

            _service.UseOffscreenRendering = value;
            OnPropertyChanged();
        }
    }

    /// <summary>全局状态摘要。</summary>
    public string SummaryText => _service?.SummaryText ?? string.Empty;

    /// <summary>服务级错误信息。</summary>
    public string? ErrorMessage => _service?.ErrorMessage;

    /// <summary>是否存在服务级错误。</summary>
    public bool HasError => _service?.HasError ?? false;

    /// <summary>是否存在前台窗口条目。</summary>
    public bool HasWindows => Windows.Count > 0;

    /// <summary>是否没有前台窗口条目。</summary>
    public bool HasNoWindows => !HasWindows;

    /// <summary>启用全部前台窗口。</summary>
    [RelayCommand]
    private void EnableAll() => _service?.SetAllEnabled(true);

    /// <summary>停用全部前台窗口。</summary>
    [RelayCommand]
    private void DisableAll() => _service?.SetAllEnabled(false);

    /// <summary>刷新前台窗口注册列表。</summary>
    [RelayCommand]
    private void Refresh() => _service?.Refresh();

    private void OnServicePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(ISpout2WindowBridgeService.SummaryText):
                OnPropertyChanged(nameof(SummaryText));
                break;
            case nameof(ISpout2WindowBridgeService.ErrorMessage):
            case nameof(ISpout2WindowBridgeService.HasError):
                OnPropertyChanged(nameof(ErrorMessage));
                OnPropertyChanged(nameof(HasError));
                break;
            case nameof(ISpout2WindowBridgeService.TargetFps):
                OnPropertyChanged(nameof(TargetFps));
                break;
            case nameof(ISpout2WindowBridgeService.OutputResolution):
                OnPropertyChanged(nameof(OutputResolution));
                break;
            case nameof(ISpout2WindowBridgeService.IsOutputEnabled):
                OnPropertyChanged(nameof(IsOutputEnabled));
                break;
            case nameof(ISpout2WindowBridgeService.UseOffscreenRendering):
                OnPropertyChanged(nameof(UseOffscreenRendering));
                break;
        }
    }

    private void OnWindowsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        OnPropertyChanged(nameof(HasWindows));
        OnPropertyChanged(nameof(HasNoWindows));
    }

    private void OnLocalizeDictionaryPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName)
            || e.PropertyName == nameof(LocalizeDictionary.Culture)
            || e.PropertyName == nameof(LocalizeDictionary.CurrentCulture))
        {
            _service?.RefreshLocalization();
            OnPropertyChanged(nameof(SummaryText));
            OnPropertyChanged(nameof(ErrorMessage));
            OnPropertyChanged(nameof(HasError));
        }
    }
}
