using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using neo_bpsys_wpf.Core.Abstractions.Services;
using neo_bpsys_wpf.Core.Models.FrontedLayout.Behaviors;
using System.Collections.Concurrent;

namespace neo_bpsys_wpf.Core.Services.FrontedLayout;

/// <summary>
/// 前台行为事件的线程安全语义事件总线。
/// 支持类型化和通配符（null）订阅。
/// 处理程序异常会被捕获并记录；它们不会导致发布者崩溃。
/// </summary>
/// <remarks>
/// 订阅集合使用写时复制（copy-on-write）快照：<see cref="Publish" /> 只在无锁状态下读取不可变数组，
/// 订阅与退订在写锁内整体替换快照。这样高并发发布不会互相阻塞，也不会为每个事件分配临时集合。
/// </remarks>
public sealed class FrontedEventBus : IFrontedEventBus, IDisposable
{
    private static readonly Subscription[] EmptySubscriptions = [];

    private readonly ILogger<FrontedEventBus> _logger;
    private readonly ConcurrentDictionary<string, Subscription[]> _subscriptions = new(StringComparer.Ordinal);
    private readonly object _writeGate = new();
    private volatile bool _disposed;

    /// <summary>
    /// 初始化 <see cref="FrontedEventBus" /> 的新实例。
    /// </summary>
    public FrontedEventBus(ILogger<FrontedEventBus>? logger = null)
    {
        _logger = logger ?? NullLogger<FrontedEventBus>.Instance;
    }

    /// <inheritdoc />
    public event EventHandler<FrontedBehaviorEvent>? EventPublished;

    /// <inheritdoc />
    public void Publish(FrontedBehaviorEvent behaviorEvent)
    {
        if (Volatile.Read(ref _disposed))
        {
            _logger.LogWarning("EventBus is disposed; ignoring publish of {EventType}.", behaviorEvent.EventType);
            return;
        }

        OnEventPublished(behaviorEvent);

        // 读路径不加锁：只读取订阅快照，无订阅时零分配。
        var typedHandlers = _subscriptions.TryGetValue(behaviorEvent.EventType, out var typedSnapshot)
            ? typedSnapshot
            : EmptySubscriptions;
        var wildcardHandlers = _subscriptions.TryGetValue(Subscription.WildcardKey, out var wildcardSnapshot)
            ? wildcardSnapshot
            : EmptySubscriptions;
        if (typedHandlers.Length == 0 && wildcardHandlers.Length == 0)
        {
            return;
        }

        InvokeHandlers(typedHandlers, behaviorEvent);
        InvokeHandlers(wildcardHandlers, behaviorEvent);
    }

    /// <inheritdoc />
    public IDisposable Subscribe(string? eventType, Func<FrontedBehaviorEvent, Task> handler)
    {
        var key = eventType ?? Subscription.WildcardKey;
        var subscription = new Subscription(this, key, handler);

        lock (_writeGate)
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(FrontedEventBus));
            }

            var current = _subscriptions.TryGetValue(key, out var existing) ? existing : EmptySubscriptions;
            var next = new Subscription[current.Length + 1];
            Array.Copy(current, next, current.Length);
            next[^1] = subscription;
            _subscriptions[key] = next;
        }

        return subscription;
    }

    private void Remove(Subscription subscription)
    {
        lock (_writeGate)
        {
            if (!_subscriptions.TryGetValue(subscription.EventType, out var current))
            {
                return;
            }

            var index = Array.IndexOf(current, subscription);
            if (index < 0)
            {
                return;
            }

            if (current.Length == 1)
            {
                _subscriptions.TryRemove(subscription.EventType, out _);
                return;
            }

            var next = new Subscription[current.Length - 1];
            Array.Copy(current, 0, next, 0, index);
            Array.Copy(current, index + 1, next, index, current.Length - index - 1);
            _subscriptions[subscription.EventType] = next;
        }
    }

    private void InvokeHandlers(Subscription[] handlers, FrontedBehaviorEvent behaviorEvent)
    {
        foreach (var subscription in handlers)
        {
            if (subscription.IsDisposed)
            {
                continue;
            }

            try
            {
                var task = subscription.Handler(behaviorEvent);
                ObserveHandlerTask(task, behaviorEvent.EventType);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "EventBus handler threw an exception for event {EventType}. Continuing with remaining handlers.",
                    behaviorEvent.EventType);
            }
        }
    }

    private void ObserveHandlerTask(Task task, string eventType)
    {
        if (task.IsCompleted)
        {
            if (task.IsFaulted)
            {
                _logger.LogWarning(task.Exception,
                    "EventBus async handler threw an exception for event {EventType}.",
                    eventType);
            }

            return;
        }

        _ = task.ContinueWith(
            completedTask =>
            {
                if (completedTask.IsFaulted)
                {
                    _logger.LogWarning(completedTask.Exception,
                        "EventBus async handler threw an exception for event {EventType}.",
                        eventType);
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private void OnEventPublished(FrontedBehaviorEvent behaviorEvent)
    {
        try
        {
            EventPublished?.Invoke(this, behaviorEvent);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "EventBus.EventPublished handler threw for event {EventType}.",
                behaviorEvent.EventType);
        }
    }

    /// <summary>
    /// 释放所有订阅。不再传递任何事件。
    /// </summary>
    public void Dispose()
    {
        if (Volatile.Read(ref _disposed))
        {
            return;
        }

        lock (_writeGate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _subscriptions.Clear();
        }
    }

    private sealed class Subscription(
        FrontedEventBus owner,
        string eventType,
        Func<FrontedBehaviorEvent, Task> handler) : IDisposable
    {
        public static readonly string WildcardKey = "__wildcard__";

        public string EventType { get; } = eventType;
        public Func<FrontedBehaviorEvent, Task> Handler { get; } = handler;
        public bool IsDisposed => Volatile.Read(ref _disposed);

        private volatile bool _disposed;

        /// <summary>
        /// 从事件总线中移除此订阅。
        /// </summary>
        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            owner.Remove(this);
        }
    }
}
