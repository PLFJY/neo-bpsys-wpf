using System.Diagnostics;

namespace neo_bpsys_wpf.Core.Rendering;

/// <summary>
/// 记录单个前台窗口从创建到首帧的耗时标记。
/// </summary>
/// <remarks>
/// 只在 <c>BPSYS_FRONTED_PERF</c> 打开时采集，关闭时所有方法立即返回。
/// 标记按窗口标识保存在进程内，由 <see cref="FrontedRenderDiagnostics"/> 随性能快照一起写出。
/// </remarks>
internal static class FrontedOpenTrace
{
    private static readonly object Gate = new();
    private static readonly Dictionary<string, TraceEntry> Entries = new(StringComparer.Ordinal);

    private sealed class TraceEntry
    {
        public long StartTimestamp { get; } = Stopwatch.GetTimestamp();
        public List<KeyValuePair<string, double>> Marks { get; } = new();
    }

    /// <summary>
    /// 开始记录指定窗口。<paramref name="windowId"/> 已存在时保留最早的时间起点。
    /// </summary>
    /// <param name="windowId">窗口标识。</param>
    public static void Start(string windowId)
    {
        if (!FrontedRenderDiagnostics.IsEnabled)
        {
            return;
        }

        lock (Gate)
        {
            Entries.TryAdd(windowId, new TraceEntry());
        }
    }

    /// <summary>
    /// 记录一个相对起点的毫秒标记。
    /// </summary>
    /// <param name="windowId">窗口标识。</param>
    /// <param name="name">标记名称。</param>
    public static void Mark(string windowId, string name)
    {
        if (!FrontedRenderDiagnostics.IsEnabled)
        {
            return;
        }

        lock (Gate)
        {
            if (!Entries.TryGetValue(windowId, out var entry))
            {
                entry = new TraceEntry();
                Entries[windowId] = entry;
            }

            entry.Marks.Add(new KeyValuePair<string, double>(
                name,
                Stopwatch.GetElapsedTime(entry.StartTimestamp).TotalMilliseconds));
        }
    }

    /// <summary>
    /// 取出并移除指定窗口的标记序列；未开启采集时返回空列表。
    /// </summary>
    /// <param name="windowId">窗口标识。</param>
    /// <returns>按发生顺序排列的标记。</returns>
    public static IReadOnlyList<KeyValuePair<string, double>> Take(string windowId)
    {
        if (!FrontedRenderDiagnostics.IsEnabled)
        {
            return Array.Empty<KeyValuePair<string, double>>();
        }

        lock (Gate)
        {
            if (!Entries.Remove(windowId, out var entry))
            {
                return Array.Empty<KeyValuePair<string, double>>();
            }

            return entry.Marks.ToArray();
        }
    }
}
