namespace neo_bpsys_wpf.Core.Abstractions.Services;

/// <summary>
/// 向宿主应用公开 SmartBP 当前实时识别到的对局阶段（phase）文本。
/// 宿主通过它判断是否进入「选择区域及以后」，从而停止运镜自动切换。
/// </summary>
public interface ISmartBpLivePhaseProvider
{
    /// <summary>最近一次识别到的权威阶段文本；未启用/未识别时为 null。</summary>
    string? CurrentPhase { get; }

    /// <summary>阶段文本变化时触发；参数为新的阶段文本（可能为 null）。</summary>
    event EventHandler<string?>? PhaseChanged;
}

/// <summary>允许 SmartBP 模块向宿主桥接发布实时识别阶段。</summary>
public interface ISmartBpLivePhaseSink
{
    /// <summary>更新当前识别到的权威阶段文本。</summary>
    /// <param name="phase">阶段文本；传 null 表示未知/丢失。</param>
    void Update(string? phase);
}
