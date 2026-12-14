using System.Windows.Media.Media3D;
using neo_bpsys_wpf.Core.Models.Scene3D;

namespace neo_bpsys_wpf.Core.Services.Scene3D;

/// <summary>
/// 相机时间轴回放服务。
/// 负责按时钟驱动时间轴、产出 CameraState、处理暂停/继续/跳转/倍速。
/// 内部使用 System.Diagnostics.Stopwatch 做高精度时钟，
/// 避免 WPF DispatcherTimer 的帧对齐延迟。
/// </summary>
public class CameraPlaybackService : IDisposable
{
    private readonly System.Diagnostics.Stopwatch _stopwatch = new();
    private CancellationTokenSource? _cts;
    private double _currentTimeMs;
    private double _completedLoopTimeMs;
    private double _speed = 1.0;

    /// <summary>当前时间轴。</summary>
    public CameraTimeline? Timeline { get; private set; }

    /// <summary>是否正在播放。</summary>
    public bool IsPlaying { get; private set; }

    /// <summary>当前播放时间（毫秒）。</summary>
    public int CurrentTimeMs => (int)_currentTimeMs;

    /// <summary>当前游标加已完成循环的播放时间（毫秒）；加载、停止和跳转会清除循环累计值。</summary>
    public double ElapsedTimeMs => _completedLoopTimeMs + _currentTimeMs;

    /// <summary>倍速（0.5 = 半速，2.0 = 两倍速）。</summary>
    public double Speed
    {
        get => _speed;
        set => _speed = Math.Clamp(value, 0.1, 10.0);
    }

    /// <summary>每一帧的相机状态回调。</summary>
    public event EventHandler<CameraState>? FrameUpdated;

    /// <summary>播放结束事件（非循环时触发）。</summary>
    public event EventHandler? PlaybackCompleted;

    /// <summary>
    /// 加载时间轴。
    /// </summary>
    public void Load(CameraTimeline timeline)
    {
        Pause();
        Timeline = timeline;
        _currentTimeMs = 0; _completedLoopTimeMs = 0;
        // 立即产出第一帧，不先广播旧时间轴的起点。
        if (timeline.Keyframes.Count > 0)
            FrameUpdated?.Invoke(this, timeline.Sample(0));
    }

    /// <summary>
    /// 从当前位置开始播放。
    /// </summary>
    public void Play()
    {
        if (Timeline == null || IsPlaying || Timeline.Keyframes.Count == 0) return;

        var total = Timeline.TotalDurationMs;
        if (total <= 0)
        {
            _currentTimeMs = 0;
            FrameUpdated?.Invoke(this, Timeline.Sample(0));
            return;
        }

        if (_currentTimeMs >= total) { _currentTimeMs = 0; _completedLoopTimeMs = 0; }
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        IsPlaying = true;
        _stopwatch.Restart();
        _ = PlaybackLoopAsync(_cts.Token);
    }

    /// <summary>
    /// 暂停。
    /// </summary>
    public void Pause()
    {
        if (!IsPlaying) return;
        _cts?.Cancel();
        IsPlaying = false;
    }

    /// <summary>
    /// 停止并回到起点。
    /// </summary>
    public void Stop()
    {
        Pause();
        _currentTimeMs = 0; _completedLoopTimeMs = 0;
        if (Timeline is { Keyframes.Count: > 0 })
            FrameUpdated?.Invoke(this, Timeline.Sample(0));
    }

    /// <summary>
    /// 跳转到指定时间。
    /// </summary>
    public void Seek(int timeMs)
    {
        _completedLoopTimeMs = 0;
        if (Timeline == null || Timeline.Keyframes.Count == 0)
        {
            _currentTimeMs = 0;
            return;
        }

        _currentTimeMs = Math.Clamp(timeMs, 0, Timeline.TotalDurationMs);
        if (IsPlaying) _stopwatch.Restart();
        FrameUpdated?.Invoke(this, Timeline.Sample((int)_currentTimeMs));
    }

    private async Task PlaybackLoopAsync(CancellationToken token)
    {
        // 60 FPS 约 16.67ms 一帧
        const int frameIntervalMs = 16;

        try
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(frameIntervalMs, token);

                if (Timeline == null) break;

                var elapsed = _stopwatch.Elapsed.TotalMilliseconds * _speed;
                _stopwatch.Restart();
                _currentTimeMs += elapsed;

                var total = Timeline.TotalDurationMs;
                if (total <= 0)
                {
                    _currentTimeMs = 0;
                    IsPlaying = false;
                    PlaybackCompleted?.Invoke(this, EventArgs.Empty);
                    return;
                }

                // 循环保留跨帧余数；非循环先输出末帧，再广播已停止状态。
                if (_currentTimeMs >= total)
                {
                    if (Timeline.Loop)
                    {
                        _completedLoopTimeMs += Math.Floor(_currentTimeMs / total) * total;
                        _currentTimeMs %= total;
                    }
                    else
                    {
                        _currentTimeMs = total;
                        FrameUpdated?.Invoke(this, Timeline.Sample(total));
                        IsPlaying = false;
                        PlaybackCompleted?.Invoke(this, EventArgs.Empty);
                        return;
                    }
                }

                FrameUpdated?.Invoke(this, Timeline.Sample((int)_currentTimeMs));
            }
        }
        catch (TaskCanceledException)
        {
            // 正常取消
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        Stop();
        _cts?.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// 创建一个演示用的默认时间轴（环绕场景飞一圈）。
    /// </summary>
    public static CameraTimeline CreateDemoTimeline()
    {
        var tl = new CameraTimeline { Loop = true };

        // 围绕原点的 360° 环绕，四个关键帧
        tl.AddKeyframe(new CameraKeyframe
        {
            TimeMs = 0,
            Position = new Point3D(1.5, 3, -13),
            LookDirection = new Vector3D(0, -2, 13),
            Label = "起始",
            Easing = EasingType.Linear
        });
        tl.AddKeyframe(new CameraKeyframe
        {
            TimeMs = 2500,
            Position = new Point3D(-10, 5, -10),
            LookDirection = new Vector3D(11.5, -4, 10),
            Label = "左侧",
            Easing = EasingType.CubicInOut
        });
        tl.AddKeyframe(new CameraKeyframe
        {
            TimeMs = 5000,
            Position = new Point3D(1.5, 7, 13),
            LookDirection = new Vector3D(0, -6, -13),
            Label = "背面",
            Easing = EasingType.CubicInOut
        });
        tl.AddKeyframe(new CameraKeyframe
        {
            TimeMs = 7500,
            Position = new Point3D(13, 5, -10),
            LookDirection = new Vector3D(-11.5, -4, 10),
            Label = "右侧",
            Easing = EasingType.CubicInOut
        });
        tl.AddKeyframe(new CameraKeyframe
        {
            TimeMs = 10000,
            Position = new Point3D(1.5, 3, -13),
            LookDirection = new Vector3D(0, -2, 13),
            Label = "回到起点",
            Easing = EasingType.CubicOut
        });

        return tl;
    }
}
