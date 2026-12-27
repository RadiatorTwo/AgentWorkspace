using AgentWorkspace.Core.Abstractions;
using AgentWorkspace.Core.Domain;
using AgentWorkspace.Core.Providers;

namespace AgentWorkspace.Orchestration;

public enum ProviderBlockKind { UsageLimit, Unreachable }

/// <summary>
/// Remembers until when each provider is blocked by a usage limit or because its endpoint could not be reached. In memory only. Thread-safe; notifications and
/// <see cref="Changed"/> are raised outside the lock.
/// </summary>
public sealed class ProviderLimitTracker(IClock clock, OrchestrationOptions options, INotificationSink notify) : IDisposable
{
    private sealed class Block(DateTimeOffset until, TimeSpan wait)
    {
        public DateTimeOffset Until { get; } = until;
        /// <summary>Real time left that the timer has not been armed for yet.</summary>
        public TimeSpan Wait { get; set; } = wait;
        public Timer? Timer { get; set; }
    }

    private const string LimitTitle = "usage limit reached";
    private const string ErrorScope = "error";
    /// <summary>Scope of a status whose reset time a provider mapper read from an error message.</summary>
    private const string TextScope = "";
    private const string UnreachableScope = "unreachable";
    private static readonly TimeSpan MaxPlausibleReset = TimeSpan.FromDays(8);
    /// <summary>Timers do not count time the machine spends asleep, so long waits re-check the clock at this interval.</summary>
    private static readonly TimeSpan MaxTimerStep = TimeSpan.FromMinutes(1);

    private readonly object _gate = new();
    /// <summary>provider id -> scope -> block</summary>
    private readonly Dictionary<string, Dictionary<string, Block>> _blocks = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    /// <summary>Raised with the provider ID when a block is set, extended, cleared, or expires. May be raised on any thread.</summary>
    public event Action<string>? Changed;

    public void Report(string providerId, UsageLimitStatus status)
    {
        // The blocks derived from errors go too: they have no status of their own that could clear them.
        if (!status.Reached) { Clear(providerId, status.Scope, TextScope, ErrorScope); return; }
        var now = clock.UtcNow;
        var until = status.ResetsAt is { } at && at > now && at <= now + MaxPlausibleReset ? at : now + options.UsageLimitCooldown;
        SetBlock(providerId, status.Scope, now, until, onlyIfFree: false, LimitTitle);
    }

    /// <summary>A limit error without status data: blocks for the cooldown. Does nothing while the provider is blocked, so it never overruns a known reset time.</summary>
    public void ReportLimitError(string providerId)
    {
        var now = clock.UtcNow;
        SetBlock(providerId, ErrorScope, now, now + options.UsageLimitCooldown, onlyIfFree: true, LimitTitle);
    }

    /// <summary>The provider's endpoint could not be reached: blocks for a short time. Does nothing while the provider is blocked.</summary>
    public void ReportUnreachable(string providerId)
    {
        var now = clock.UtcNow;
        SetBlock(providerId, UnreachableScope, now, now + options.UnreachableCooldown, onlyIfFree: true, "endpoint unreachable");
    }

    /// <summary>The provider completed a turn, so its endpoint can be reached. Usage limits stay.</summary>
    public void ReportReachable(string providerId) => Clear(providerId, UnreachableScope);

    /// <summary>Null when the provider is not blocked or its block has expired.</summary>
    public DateTimeOffset? BlockedUntil(string providerId)
    {
        lock (_gate) return LatestBlock(providerId, clock.UtcNow)?.Until;
    }

    /// <summary>Kind of the block that ends last; null when the provider is free.</summary>
    public ProviderBlockKind? BlockKind(string providerId)
    {
        lock (_gate) return LatestBlock(providerId, clock.UtcNow)?.Kind;
    }

    private (DateTimeOffset Until, ProviderBlockKind Kind)? LatestBlock(string providerId, DateTimeOffset now)
    {
        if (!_blocks.TryGetValue(providerId, out var scopes)) return null;
        (DateTimeOffset Until, ProviderBlockKind Kind)? latest = null;
        foreach (var (scope, b) in scopes)
            if (b.Until > now && (latest == null || b.Until > latest.Value.Until)) latest = (b.Until, scope == UnreachableScope ? ProviderBlockKind.Unreachable : ProviderBlockKind.UsageLimit);
        return latest;
    }

    private void SetBlock(string providerId, string scope, DateTimeOffset now, DateTimeOffset until, bool onlyIfFree, string title)
    {
        bool wasFree;
        lock (_gate)
        {
            if (_disposed) return;
            var current = LatestBlock(providerId, now);
            if (onlyIfFree && current != null) return;
            wasFree = current == null;
            if (!_blocks.TryGetValue(providerId, out var scopes)) _blocks[providerId] = scopes = [];
            if (scopes.TryGetValue(scope, out var old))
            {
                if (old.Until == until) return;
                old.Timer?.Dispose();
            }
            var block = new Block(until, until - now);
            scopes[scope] = block;
            block.Timer = new Timer(_ => OnTimer(providerId, scope, block), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            Arm(block);
        }
        if (wasFree) notify.Notify(NotificationSeverity.Warning, $"{providerId}: {title}", $"Blocked until {FallbackSelector.FormatUntil(until, now)}", providerId);
        RaiseChanged(providerId);
    }

    private void Clear(string providerId, params string[] keys)
    {
        var cleared = false;
        lock (_gate)
        {
            if (!_blocks.TryGetValue(providerId, out var scopes)) return;
            foreach (var key in keys)
            {
                if (!scopes.Remove(key, out var block)) continue;
                block.Timer?.Dispose();
                cleared = true;
            }
        }
        if (cleared) RaiseChanged(providerId);
    }

    private static void Arm(Block block)
    {
        var step = block.Wait < MaxTimerStep ? block.Wait : MaxTimerStep;
        block.Wait -= step;
        // Whole milliseconds, rounded up: the timer truncates and must not fire before the block ends.
        block.Timer!.Change((long)Math.Ceiling(step.TotalMilliseconds), Timeout.Infinite);
    }

    private void OnTimer(string providerId, string scope, Block block)
    {
        lock (_gate)
        {
            // Cleared, replaced or disposed while this callback was on its way.
            if (!_blocks.TryGetValue(providerId, out var scopes) || !scopes.TryGetValue(scope, out var current) || current != block) return;
            if (block.Wait > TimeSpan.Zero && clock.UtcNow < block.Until) { Arm(block); return; }
            scopes.Remove(scope);
            block.Timer?.Dispose();
        }
        RaiseChanged(providerId);
    }

    /// <summary>A failing handler must not break a session's event loop, hide the event from later handlers or, on a timer thread, end the process.</summary>
    private void RaiseChanged(string providerId)
    {
        foreach (var handler in Changed?.GetInvocationList() ?? [])
        {
            try { ((Action<string>)handler)(providerId); }
            catch (Exception ex) { Console.Error.WriteLine("event handler failed: " + ex); }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            foreach (var block in _blocks.Values.SelectMany(s => s.Values)) block.Timer?.Dispose();
            _blocks.Clear();
        }
    }
}
