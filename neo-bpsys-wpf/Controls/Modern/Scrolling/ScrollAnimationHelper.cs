using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace neo_bpsys_wpf.Controls.Modern.Scrolling;

/// <summary>
/// 提供 <see cref="ScrollViewer"/> 垂直和水平滚动动画的辅助方法。
/// </summary>
public static class ScrollAnimationHelper
{
    /// <summary>
    /// 默认动画持续时间（220 毫秒）。
    /// </summary>
    public static readonly TimeSpan DefaultDuration = TimeSpan.FromMilliseconds(220);

    private static readonly ConditionalWeakTable<ScrollViewer, ScrollAxisAnimation> VerticalAnimations = new();
    private static readonly ConditionalWeakTable<ScrollViewer, ScrollAxisAnimation> HorizontalAnimations = new();
    private static readonly IEasingFunction DefaultEasing = CreateDefaultEasingFunction();

    /// <summary>
    /// 将垂直偏移量限制在 <see cref="ScrollViewer"/> 的有效范围内。
    /// </summary>
    /// <param name="scrollViewer">要限制偏移量的 <see cref="ScrollViewer"/>。</param>
    /// <param name="targetOffset">目标偏移量。</param>
    /// <returns>限制后的有效偏移量。</returns>
    public static double ClampVerticalOffset(ScrollViewer scrollViewer, double targetOffset)
    {
        ArgumentNullException.ThrowIfNull(scrollViewer);

        if (double.IsNaN(targetOffset))
        {
            return scrollViewer.VerticalOffset;
        }

        return Math.Clamp(targetOffset, 0, Math.Max(0, scrollViewer.ScrollableHeight));
    }

    /// <summary>将水平偏移量限制在滚动查看器的有效范围内。</summary>
    /// <param name="scrollViewer">要限制偏移量的滚动查看器。</param>
    /// <param name="targetOffset">目标水平偏移量。</param>
    /// <returns>限制后的有效偏移量。</returns>
    public static double ClampHorizontalOffset(ScrollViewer scrollViewer, double targetOffset)
    {
        ArgumentNullException.ThrowIfNull(scrollViewer);
        return double.IsNaN(targetOffset)
            ? scrollViewer.HorizontalOffset
            : Math.Clamp(targetOffset, 0, Math.Max(0, scrollViewer.ScrollableWidth));
    }

    /// <summary>
    /// 检查指定 <see cref="ScrollViewer"/> 的垂直滚动动画是否正在进行中。
    /// </summary>
    /// <param name="scrollViewer">要检查的 <see cref="ScrollViewer"/>。</param>
    /// <returns>如果动画正在进行中则为 <c>true</c>。</returns>
    public static bool IsVerticalAnimationActive(ScrollViewer scrollViewer)
    {
        ArgumentNullException.ThrowIfNull(scrollViewer);

        return VerticalAnimations.TryGetValue(scrollViewer, out var animation) && animation.IsActive;
    }

    /// <summary>检查指定滚动查看器的水平滚动动画是否正在进行。</summary>
    /// <param name="scrollViewer">要检查的滚动查看器。</param>
    /// <returns>动画正在进行时为 <see langword="true"/>。</returns>
    public static bool IsHorizontalAnimationActive(ScrollViewer scrollViewer)
    {
        ArgumentNullException.ThrowIfNull(scrollViewer);
        return HorizontalAnimations.TryGetValue(scrollViewer, out var animation) && animation.IsActive;
    }

    /// <summary>
    /// 获取当前垂直滚动动画的目标偏移量。
    /// </summary>
    /// <param name="scrollViewer">要查询的 <see cref="ScrollViewer"/>。</param>
    /// <returns>目标偏移量，如果没有动画则为 <c>null</c>。</returns>
    public static double? GetCurrentVerticalAnimationTarget(ScrollViewer scrollViewer)
    {
        ArgumentNullException.ThrowIfNull(scrollViewer);

        return VerticalAnimations.TryGetValue(scrollViewer, out var animation) && animation.IsActive
            ? animation.TargetOffset
            : null;
    }

    /// <summary>获取当前水平滚动动画的目标偏移量。</summary>
    /// <param name="scrollViewer">要查询的滚动查看器。</param>
    /// <returns>活动动画的目标；没有动画时为 <see langword="null"/>。</returns>
    public static double? GetCurrentHorizontalAnimationTarget(ScrollViewer scrollViewer)
    {
        ArgumentNullException.ThrowIfNull(scrollViewer);
        return HorizontalAnimations.TryGetValue(scrollViewer, out var animation) && animation.IsActive
            ? animation.TargetOffset
            : null;
    }

    /// <summary>
    /// 取消指定 <see cref="ScrollViewer"/> 的垂直滚动动画。
    /// </summary>
    /// <param name="scrollViewer">要取消动画的 <see cref="ScrollViewer"/>。</param>
    public static void CancelVerticalAnimation(ScrollViewer scrollViewer)
    {
        ArgumentNullException.ThrowIfNull(scrollViewer);

        if (!scrollViewer.Dispatcher.CheckAccess())
        {
            scrollViewer.Dispatcher.Invoke(() => CancelVerticalAnimation(scrollViewer));
            return;
        }

        if (VerticalAnimations.TryGetValue(scrollViewer, out var animation))
        {
            animation.Stop();
            VerticalAnimations.Remove(scrollViewer);
        }
    }

    /// <summary>取消指定滚动查看器的水平滚动动画。</summary>
    /// <param name="scrollViewer">要取消动画的滚动查看器。</param>
    public static void CancelHorizontalAnimation(ScrollViewer scrollViewer)
    {
        ArgumentNullException.ThrowIfNull(scrollViewer);
        if (!scrollViewer.Dispatcher.CheckAccess())
        {
            scrollViewer.Dispatcher.Invoke(() => CancelHorizontalAnimation(scrollViewer));
            return;
        }
        if (HorizontalAnimations.TryGetValue(scrollViewer, out var animation))
        {
            animation.Stop();
            HorizontalAnimations.Remove(scrollViewer);
        }
    }

    /// <summary>
    /// 平滑滚动 <see cref="ScrollViewer"/> 到指定的垂直偏移量。
    /// </summary>
    /// <param name="scrollViewer">要滚动的 <see cref="ScrollViewer"/>。</param>
    /// <param name="targetOffset">目标垂直偏移量。</param>
    /// <param name="duration">动画持续时间，如果为 <c>null</c> 则使用默认值。</param>
    /// <param name="animated">是否使用动画，默认为 <c>true</c>。</param>
    /// <param name="easingFunction">缓动函数，如果为 <c>null</c> 则使用默认缓动函数。</param>
    public static void SmoothScrollToVerticalOffset(
        ScrollViewer scrollViewer,
        double targetOffset,
        TimeSpan? duration = null,
        bool animated = true,
        IEasingFunction? easingFunction = null)
    {
        SmoothScrollToOffset(scrollViewer, targetOffset, duration, animated, easingFunction, VerticalAnimations, isHorizontal: false);
    }

    /// <summary>平滑滚动查看器到指定水平偏移。此程序化入口为 opt-in，不拦截 Shift+Wheel 或编辑器输入。</summary>
    /// <param name="scrollViewer">要滚动的滚动查看器。</param>
    /// <param name="targetOffset">目标水平偏移量。</param>
    /// <param name="duration">动画持续时间；为 <see langword="null"/> 时使用默认值。</param>
    /// <param name="animated">是否使用动画。</param>
    /// <param name="easingFunction">动画缓动函数；为 <see langword="null"/> 时使用默认缓动。</param>
    public static void SmoothScrollToHorizontalOffset(
        ScrollViewer scrollViewer,
        double targetOffset,
        TimeSpan? duration = null,
        bool animated = true,
        IEasingFunction? easingFunction = null)
    {
        SmoothScrollToOffset(scrollViewer, targetOffset, duration, animated, easingFunction, HorizontalAnimations, isHorizontal: true);
    }

    private static void SmoothScrollToOffset(
        ScrollViewer scrollViewer,
        double targetOffset,
        TimeSpan? duration,
        bool animated,
        IEasingFunction? easingFunction,
        ConditionalWeakTable<ScrollViewer, ScrollAxisAnimation> animations,
        bool isHorizontal)
    {
        ArgumentNullException.ThrowIfNull(scrollViewer);
        if (!scrollViewer.Dispatcher.CheckAccess())
        {
            scrollViewer.Dispatcher.Invoke(() => SmoothScrollToOffset(
                scrollViewer, targetOffset, duration, animated, easingFunction, animations, isHorizontal));
            return;
        }

        var clamp = isHorizontal ? ClampHorizontalOffset(scrollViewer, targetOffset) : ClampVerticalOffset(scrollViewer, targetOffset);
        var effectiveDuration = duration ?? DefaultDuration;
        if (!animated || effectiveDuration <= TimeSpan.Zero || !AreAnimationsEnabled())
        {
            CancelAnimation(scrollViewer, animations);
            ScrollToOffset(scrollViewer, clamp, isHorizontal);
            return;
        }

        var easing = easingFunction ?? DefaultEasing;
        if (animations.TryGetValue(scrollViewer, out var existingAnimation))
        {
            if (!existingAnimation.Matches(clamp, effectiveDuration, easing))
                existingAnimation.Retarget(clamp, effectiveDuration, easing);
            return;
        }

        var animation = new ScrollAxisAnimation(
            scrollViewer, clamp, effectiveDuration, easing, isHorizontal,
            isHorizontal ? RemoveHorizontalAnimation : RemoveVerticalAnimation);
        animations.Add(scrollViewer, animation);
        animation.Start();
    }

    private static double GetOffset(ScrollViewer scrollViewer, bool horizontal) =>
        horizontal ? scrollViewer.HorizontalOffset : scrollViewer.VerticalOffset;

    private static double ClampOffset(ScrollViewer scrollViewer, double offset, bool horizontal) =>
        horizontal ? ClampHorizontalOffset(scrollViewer, offset) : ClampVerticalOffset(scrollViewer, offset);

    private static void ScrollToOffset(ScrollViewer scrollViewer, double offset, bool horizontal)
    {
        if (horizontal)
            scrollViewer.ScrollToHorizontalOffset(offset);
        else
            scrollViewer.ScrollToVerticalOffset(offset);
    }

    private static void CancelAnimation(ScrollViewer scrollViewer, ConditionalWeakTable<ScrollViewer, ScrollAxisAnimation> animations)
    {
        if (animations.TryGetValue(scrollViewer, out var animation))
        {
            animation.Stop();
            animations.Remove(scrollViewer);
        }
    }

    private static bool AreAnimationsEnabled() =>
        SystemParameters.ClientAreaAnimation && RenderCapability.Tier > 0;

    private static IEasingFunction CreateDefaultEasingFunction()
    {
        var easing = new CubicEase { EasingMode = EasingMode.EaseOut };
        easing.Freeze();
        return easing;
    }

    private static void RemoveVerticalAnimation(ScrollViewer scrollViewer)
    {
        VerticalAnimations.Remove(scrollViewer);
    }

    private static void RemoveHorizontalAnimation(ScrollViewer scrollViewer) => HorizontalAnimations.Remove(scrollViewer);

    private sealed class ScrollAxisAnimation
    {
        private readonly WeakReference<ScrollViewer> _scrollViewerReference;
        private readonly Action<ScrollViewer> _remove;
        private readonly bool _isHorizontal;
        private TimeSpan _duration;
        private IEasingFunction _easingFunction;
        private long _startedAt;
        private double _startOffset;
        private bool _isRenderingAttached;

        public ScrollAxisAnimation(
            ScrollViewer scrollViewer,
            double targetOffset,
            TimeSpan duration,
            IEasingFunction easingFunction,
            bool isHorizontal,
            Action<ScrollViewer> remove)
        {
            _scrollViewerReference = new WeakReference<ScrollViewer>(scrollViewer);
            TargetOffset = targetOffset;
            _duration = duration;
            _easingFunction = easingFunction;
            _isHorizontal = isHorizontal;
            _remove = remove;
        }

        public bool IsActive { get; private set; }

        public double TargetOffset { get; private set; }

        internal bool Matches(double offset, TimeSpan duration, IEasingFunction easing) =>
            TargetOffset == offset && _duration == duration && ReferenceEquals(_easingFunction, easing);

        public void Start()
        {
            if (!_scrollViewerReference.TryGetTarget(out var scrollViewer))
            {
                return;
            }

            _startedAt = Stopwatch.GetTimestamp();
            _startOffset = GetOffset(scrollViewer, _isHorizontal);
            IsActive = true;
            AttachRendering();
        }

        public void Retarget(double targetOffset, TimeSpan duration, IEasingFunction easingFunction)
        {
            if (!_scrollViewerReference.TryGetTarget(out var scrollViewer))
            {
                Stop();
                return;
            }

            TargetOffset = targetOffset;
            _duration = duration;
            _easingFunction = easingFunction;
            _startedAt = Stopwatch.GetTimestamp();
            _startOffset = GetOffset(scrollViewer, _isHorizontal);

            if (!IsActive)
            {
                IsActive = true;
                AttachRendering();
            }
        }

        public void Stop()
        {
            IsActive = false;
            DetachRendering();
        }

        private void AttachRendering()
        {
            if (_isRenderingAttached)
            {
                return;
            }

            CompositionTarget.Rendering += OnRendering;
            _isRenderingAttached = true;
        }

        private void DetachRendering()
        {
            if (!_isRenderingAttached)
            {
                return;
            }

            CompositionTarget.Rendering -= OnRendering;
            _isRenderingAttached = false;
        }

        private void OnRendering(object? sender, EventArgs e)
        {
            if (!_scrollViewerReference.TryGetTarget(out var scrollViewer))
            {
                Stop();
                return;
            }

            if (!scrollViewer.Dispatcher.CheckAccess())
            {
                scrollViewer.Dispatcher.BeginInvoke(OnRenderingOnDispatcher, DispatcherPriority.Render);
                return;
            }

            Tick(scrollViewer);
        }

        private void OnRenderingOnDispatcher()
        {
            if (_scrollViewerReference.TryGetTarget(out var scrollViewer))
            {
                Tick(scrollViewer);
            }
            else
            {
                Stop();
            }
        }

        private void Tick(ScrollViewer scrollViewer)
        {
            var elapsed = Stopwatch.GetElapsedTime(_startedAt);
            var progress = Math.Clamp(elapsed.TotalMilliseconds / _duration.TotalMilliseconds, 0, 1);
            var easedProgress = _easingFunction.Ease(progress);
            var nextOffset = _startOffset + ((TargetOffset - _startOffset) * easedProgress);

            ScrollToOffset(scrollViewer, ClampOffset(scrollViewer, nextOffset, _isHorizontal), _isHorizontal);

            if (progress < 1)
            {
                return;
            }

            ScrollToOffset(scrollViewer, ClampOffset(scrollViewer, TargetOffset, _isHorizontal), _isHorizontal);
            Stop();
            _remove(scrollViewer);
        }
    }
}
