namespace neo_bpsys_wpf.Models.Spout2;

/// <summary>
/// 前台窗口的 Spout2 输出状态（UI 状态）。
/// </summary>
public enum Spout2WindowBridgeState
{
    /// <summary>未启用。</summary>
    Disabled,

    /// <summary>窗口尚未创建。</summary>
    NotOpened,

    /// <summary>窗口已隐藏。</summary>
    Hidden,

    /// <summary>窗口已最小化。</summary>
    Minimized,

    /// <summary>正在启动捕获与 Spout 发送。</summary>
    Starting,

    /// <summary>正在输出。</summary>
    Streaming,

    /// <summary>已停止。</summary>
    Stopped,

    /// <summary>输出异常。</summary>
    Faulted,

    /// <summary>当前系统不支持。</summary>
    Unsupported,

    /// <summary>等待重试。</summary>
    WaitingRetry,

    /// <summary>输出总开关已关闭。</summary>
    OutputDisabled
}

/// <summary>
/// 与原生 SpoutBridge 一致的会话状态值。
/// </summary>
internal enum SpoutBridgeNativeState
{
    Idle = 0,
    Starting = 1,
    Streaming = 2,
    Stopped = 3,
    Faulted = 4,
    Unsupported = 5
}

/// <summary>
/// Spout2 桥接持久化设置。
/// </summary>
public sealed class Spout2WindowBridgeSettings
{
    /// <summary>目标帧率。</summary>
    public int TargetFps { get; set; } = 60;

    /// <summary>启用输出的窗口 Canonical ID 列表。</summary>
    public List<string> EnabledWindowIds { get; set; } = new();

    /// <summary>是否使用离屏渲染（将前台窗口移至屏幕外，由硬件捕获持续输出）。</summary>
    public bool UseOffscreenRendering { get; set; }

    /// <summary>输出分辨率高度（720、1080 或 1440），默认 1080。</summary>
    public int OutputResolutionHeight { get; set; } = 1080;
}

/// <summary>
/// Spout2 输出分辨率选项。
/// </summary>
public sealed class Spout2OutputResolution
{
    /// <summary>
    /// 创建输出分辨率选项。
    /// </summary>
    /// <param name="width">输出像素宽度。</param>
    /// <param name="height">输出像素高度。</param>
    /// <param name="displayName">界面显示名称。</param>
    public Spout2OutputResolution(int width, int height, string displayName)
    {
        Width = width;
        Height = height;
        DisplayName = displayName;
    }

    /// <summary>输出像素宽度。</summary>
    public int Width { get; }

    /// <summary>输出像素高度。</summary>
    public int Height { get; }

    /// <summary>界面显示名称。</summary>
    public string DisplayName { get; }

    /// <summary>返回界面显示名称。</summary>
    /// <returns>界面显示名称。</returns>
    public override string ToString() => DisplayName;
}
