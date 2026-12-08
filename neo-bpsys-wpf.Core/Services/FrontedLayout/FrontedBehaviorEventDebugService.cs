using neo_bpsys_wpf.Core.Abstractions.Services;
using neo_bpsys_wpf.Core.Models.FrontedLayout.Behaviors;

namespace neo_bpsys_wpf.Core.Services.FrontedLayout;

/// <summary>
/// 线程安全的全局记录器，记录发布到 <see cref="IFrontedEventBus" /> 的所有事件。
/// </summary>
public sealed class FrontedBehaviorEventDebugService : IFrontedBehaviorEventDebugService
{
    private readonly IDisposable _subscription;
    private readonly object _gate = new();
    private readonly Queue<FrontedBehaviorEventDebugRecord> _records = new();
    private long _sequence;
    private volatile bool _isEnabled = true;
    private volatile bool _isPaused;
    private int _maxRecords = 300;
    private volatile bool _disposed;

    /// <summary>
    /// 初始化 <see cref="FrontedBehaviorEventDebugService" /> 的新实例。
    /// </summary>
    /// <param name="eventBus">全局前台行为事件总线。</param>
    public FrontedBehaviorEventDebugService(IFrontedEventBus eventBus)
    {
        _subscription = eventBus.Subscribe(null, OnEventAsync);
    }

    /// <inheritdoc />
    public bool IsEnabled
    {
        get => _isEnabled;
        set => _isEnabled = value;
    }

    /// <inheritdoc />
    public bool IsPaused
    {
        get => _isPaused;
        set => _isPaused = value;
    }

    /// <inheritdoc />
    public int MaxRecords
    {
        get
        {
            lock (_gate)
            {
                return _maxRecords;
            }
        }
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            lock (_gate)
            {
                _maxRecords = value;
                TrimRecords();
            }
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<FrontedBehaviorEventDebugRecord> Records
    {
        get
        {
            lock (_gate)
            {
                return _records.ToArray();
            }
        }
    }

    /// <inheritdoc />
    public event EventHandler<FrontedBehaviorEventDebugRecord>? RecordAdded;

    /// <inheritdoc />
    public event EventHandler? RecordsCleared;

    /// <inheritdoc />
    public void Clear()
    {
        lock (_gate)
        {
            _records.Clear();
        }

        RecordsCleared?.Invoke(this, EventArgs.Empty);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _subscription.Dispose();
    }

    private Task OnEventAsync(FrontedBehaviorEvent behaviorEvent)
    {
        // 关闭或暂停时直接返回，不进入锁：发布线程（可能是 UI 线程）不承担记录开销。
        if (!_isEnabled || _isPaused)
        {
            return Task.CompletedTask;
        }

        FrontedBehaviorEventDebugRecord record;
        lock (_gate)
        {
            if (_disposed || !_isEnabled || _isPaused)
            {
                return Task.CompletedTask;
            }

            record = CreateRecord(behaviorEvent, ++_sequence);
            _records.Enqueue(record);
            TrimRecords();
        }

        RecordAdded?.Invoke(this, record);
        return Task.CompletedTask;
    }

    private void TrimRecords()
    {
        while (_records.Count > _maxRecords)
        {
            _records.Dequeue();
        }
    }

    private static FrontedBehaviorEventDebugRecord CreateRecord(FrontedBehaviorEvent behaviorEvent, long sequence)
    {
        return new FrontedBehaviorEventDebugRecord
        {
            Sequence = sequence,
            Timestamp = behaviorEvent.Timestamp,
            EventType = behaviorEvent.EventType,
            WindowId = behaviorEvent.WindowId,
            WindowType = behaviorEvent.WindowType,
            CanvasName = behaviorEvent.CanvasName,
            Source = behaviorEvent.Source,
            IsPreview = behaviorEvent.IsPreview,
            Payload = CreatePayloadEntries(behaviorEvent.Payload)
        };
    }

    private static FrontedBehaviorPayloadDebugEntry[] CreatePayloadEntries(IReadOnlyDictionary<string, object?> payload)
    {
        if (payload.Count == 0)
        {
            return [];
        }

        var entries = new FrontedBehaviorPayloadDebugEntry[payload.Count];
        var index = 0;
        foreach (var pair in payload)
        {
            var formatted = FrontedBehaviorPayloadValueFormatter.Format(pair.Value);
            entries[index++] = new FrontedBehaviorPayloadDebugEntry
            {
                Key = pair.Key,
                TypeName = pair.Value?.GetType().Name ?? "null",
                RawValue = pair.Value,
                DisplayValue = formatted,
                FilterText = formatted
            };
        }

        // 与旧实现的 OrderBy(Key, Ordinal) 保持一致的稳定展示顺序。
        Array.Sort(entries, static (left, right) => string.CompareOrdinal(left.Key, right.Key));
        return entries;
    }
}
