using System.Collections.ObjectModel;
using System.ComponentModel;
using neo_bpsys_wpf.Models.Spout2;

namespace neo_bpsys_wpf.Services.Spout2;

/// <summary>
/// 将前台窗口通过 Spout2 输出到 OBS 的桥接服务。
/// </summary>
public interface ISpout2WindowBridgeService : INotifyPropertyChanged
{
    /// <summary>当前已知的前台窗口条目。</summary>
    ObservableCollection<Spout2WindowBridgeItem> Windows { get; }

    /// <summary>可选的目标帧率。</summary>
    IReadOnlyList<int> TargetFpsOptions { get; }

    /// <summary>可选的输出分辨率。</summary>
    IReadOnlyList<Spout2OutputResolution> OutputResolutionOptions { get; }

    /// <summary>当前输出分辨率，默认 1080p。</summary>
    Spout2OutputResolution OutputResolution { get; set; }

    /// <summary>是否启用 Spout2 总输出；软件启动后默认为关闭。</summary>
    bool IsOutputEnabled { get; set; }

    /// <summary>目标帧率（1-120）。</summary>
    int TargetFps { get; set; }

    /// <summary>是否使用离屏渲染（将前台窗口移至屏幕外，由硬件捕获持续输出）。</summary>
    bool UseOffscreenRendering { get; set; }

    /// <summary>全局状态摘要。</summary>
    string SummaryText { get; }

    /// <summary>服务级错误信息。</summary>
    string? ErrorMessage { get; }

    /// <summary>是否存在服务级错误。</summary>
    bool HasError { get; }

    /// <summary>启动轮询与自动输出。</summary>
    void Start();

    /// <summary>停止全部输出并停止轮询。</summary>
    void Stop();

    /// <summary>重新读取前台窗口注册列表。</summary>
    void Refresh();

    /// <summary>启用或停用指定窗口。</summary>
    /// <param name="windowId">窗口 Canonical ID。</param>
    /// <param name="enabled">是否启用。</param>
    void SetEnabled(string windowId, bool enabled);

    /// <summary>全部启用或全部停用。</summary>
    /// <param name="enabled">是否启用。</param>
    void SetAllEnabled(bool enabled);

    /// <summary>在界面语言变化后刷新摘要与窗口条目的本地化文本。</summary>
    void RefreshLocalization();
}
