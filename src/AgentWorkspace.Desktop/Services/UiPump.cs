using System.Collections.Concurrent;
using System.Diagnostics;
using Avalonia.Threading;

namespace AgentWorkspace.Desktop.Services;

/// <summary>Marshals work onto the UI thread in batches so background event storms never flood the dispatcher.</summary>
public interface IUiPump
{
    void Post(Action action);
    void PostDelayed(Action action, TimeSpan delay);
}

public sealed class AvaloniaUiPump : IUiPump
{
    private readonly ConcurrentQueue<Action> _queue = new();
    private int _scheduled;
    /// <summary>Time budget per dispatcher slice; the rest is re-queued so input and rendering stay responsive.</summary>
    private const int SliceMs = 12;

    public void Post(Action action)
    {
        _queue.Enqueue(action);
        if (Interlocked.Exchange(ref _scheduled, 1) == 0) Dispatcher.UIThread.Post(Drain, DispatcherPriority.Background);
    }

    public void PostDelayed(Action action, TimeSpan delay) =>
        Dispatcher.UIThread.Post(() => DispatcherTimer.RunOnce(() => Post(action), delay), DispatcherPriority.Background);

    private void Drain()
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < SliceMs && _queue.TryDequeue(out var a))
        {
            try { a(); } catch (Exception ex) { Trace.WriteLine("UI action failed: " + ex); }
        }
        Volatile.Write(ref _scheduled, 0);
        if (!_queue.IsEmpty && Interlocked.Exchange(ref _scheduled, 1) == 0) Dispatcher.UIThread.Post(Drain, DispatcherPriority.Background);
    }
}

/// <summary>Deterministic pump for tests: nothing runs until <see cref="Flush"/>.</summary>
public sealed class ManualUiPump : IUiPump
{
    private readonly ConcurrentQueue<Action> _queue = new();
    public int Posted;
    public void Post(Action action) { Interlocked.Increment(ref Posted); _queue.Enqueue(action); }
    public void PostDelayed(Action action, TimeSpan delay) => Post(action);
    public int Flush()
    {
        var n = 0;
        while (_queue.TryDequeue(out var a)) { a(); n++; }
        return n;
    }
}

/// <summary>
/// Thread-safe collector: any number of Add calls between two UI slices produce exactly one UI callback with the whole batch.
/// The pending list is bounded; when a producer outruns the UI the oldest entries are dropped and counted.
/// </summary>
public sealed class CoalescingBuffer<T>(IUiPump pump, Action<List<T>> flush, int maxPending = 20000, TimeSpan? minInterval = null)
{
    private readonly object _gate = new();
    private List<T> _items = [];
    private bool _scheduled;
    public long Dropped { get; private set; }

    public void Add(T item)
    {
        bool schedule;
        lock (_gate)
        {
            if (_items.Count >= maxPending)
            {
                var drop = Math.Max(1, maxPending / 10);
                _items.RemoveRange(0, drop);
                Dropped += drop;
            }
            _items.Add(item);
            schedule = !_scheduled;
            _scheduled = true;
        }
        if (!schedule) return;
        if (minInterval is { } d) pump.PostDelayed(Run, d); else pump.Post(Run);
    }

    private void Run()
    {
        List<T> batch;
        lock (_gate) { batch = _items; _items = []; _scheduled = false; }
        if (batch.Count > 0) flush(batch);
    }
}
