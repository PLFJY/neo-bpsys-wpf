namespace neo_bpsys_wpf.ProductTour;

/// <summary>汇总欢迎界面及各窗口实际播放中的教程。</summary>
public sealed class TutorialActivity
{
    private int _count;

    /// <summary>是否有欢迎界面或正在运行的教程。</summary>
    public bool IsRunning => Volatile.Read(ref _count) > 0;

    /// <summary>首个教程开始或最后一个教程退出时触发。</summary>
    public event EventHandler? RunningChanged;

    // 作用域随请求创建，实际开始播放后才计数。序列交接到子窗口时仍持有它。
    internal sealed class Scope(TutorialActivity activity) : IDisposable
    {
        private bool _started;

        internal void Start()
        {
            if (_started) return;
            _started = true;
            if (Interlocked.Increment(ref activity._count) == 1)
                activity.RunningChanged?.Invoke(activity, EventArgs.Empty);
        }

        /// <inheritdoc />
        public void Dispose()
        {
            if (!_started) return;
            _started = false;
            if (Interlocked.Decrement(ref activity._count) == 0)
                activity.RunningChanged?.Invoke(activity, EventArgs.Empty);
        }
    }
}
