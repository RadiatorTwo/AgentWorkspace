using System.Collections.Concurrent;
using AgentWorkspace.Core.Abstractions;
using AgentWorkspace.Core.Domain;
using AgentWorkspace.Core.Providers;
using AgentWorkspace.Orchestration;
using AgentWorkspace.Tests.Support;
using Microsoft.Extensions.DependencyInjection;

namespace AgentWorkspace.Tests;

/// <summary>Usage limit blocks per provider: rules, expiry, and the feed from live sessions.</summary>
public sealed class ProviderLimitTrackerTests : IDisposable
{
    private sealed class TestClock : IClock { public DateTimeOffset UtcNow { get; set; } = new(new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Local)); }

    private readonly TestClock _clock = new();
    private readonly OrchestrationOptions _options = new();
    private readonly CollectingSink _sink = new();
    private readonly ConcurrentQueue<string> _changed = new();
    private readonly ProviderLimitTracker _tracker;

    public ProviderLimitTrackerTests()
    {
        _tracker = new ProviderLimitTracker(_clock, _options, _sink);
        _tracker.Changed += _changed.Enqueue;
    }

    public void Dispose() => _tracker.Dispose();

    private DateTimeOffset Now => _clock.UtcNow;
    private static UsageLimitStatus Reached(string scope, DateTimeOffset? resetsAt) => new(scope, true, resetsAt, "{}");
    private static UsageLimitStatus NotReached(string scope) => new(scope, false, null, "{}");

    [Fact]
    public void Reached_with_reset_time_blocks_until_then()
    {
        _tracker.Report("p", Reached("codex", Now.AddHours(1)));
        Assert.Equal(Now.AddHours(1), _tracker.BlockedUntil("p"));
        Assert.Null(_tracker.BlockedUntil("other"));
        Assert.Equal(["p"], _changed);
        _clock.UtcNow = Now.AddHours(1);
        Assert.Null(_tracker.BlockedUntil("p"));
    }

    [Fact]
    public void Reached_without_reset_time_blocks_for_the_cooldown()
    {
        _tracker.Report("p", Reached("codex", null));
        Assert.Equal(Now.AddMinutes(15), _tracker.BlockedUntil("p"));
    }

    [Theory]
    [InlineData(-60)]
    [InlineData(0)]
    [InlineData(9 * 24 * 3600)]
    public void Implausible_reset_time_falls_back_to_the_cooldown(int secondsFromNow)
    {
        _tracker.Report("p", Reached("codex", Now.AddSeconds(secondsFromNow)));
        Assert.Equal(Now.AddMinutes(15), _tracker.BlockedUntil("p"));
    }

    [Fact]
    public void Not_reached_clears_only_its_own_scope()
    {
        DateTimeOffset t1 = Now.AddHours(1), t2 = Now.AddHours(2);
        _tracker.Report("p", Reached("codex", t1));
        _tracker.Report("p", Reached("other", t2));
        _tracker.Report("p", NotReached("codex"));
        Assert.Equal(t2, _tracker.BlockedUntil("p"));
        _tracker.Report("p", NotReached("other"));
        Assert.Null(_tracker.BlockedUntil("p"));
        Assert.Equal(4, _changed.Count);
    }

    [Fact]
    public void Reports_that_change_nothing_do_not_raise_Changed()
    {
        _tracker.Report("p", NotReached("codex"));
        Assert.Empty(_changed);
        _tracker.Report("p", Reached("codex", Now.AddHours(1)));
        _tracker.Report("p", Reached("codex", Now.AddHours(1)));
        Assert.Single(_changed);
    }

    [Fact]
    public void Limit_error_does_not_shorten_a_longer_block()
    {
        _tracker.Report("p", Reached("codex", Now.AddHours(1)));
        _tracker.ReportLimitError("p");
        Assert.Equal(Now.AddHours(1), _tracker.BlockedUntil("p"));
        // Nor does it leave a block of its own behind.
        _tracker.Report("p", NotReached("codex"));
        Assert.Null(_tracker.BlockedUntil("p"));
    }

    [Fact]
    public void Limit_error_does_nothing_while_a_block_exists()
    {
        _tracker.Report("p", Reached("codex", Now.AddMinutes(5)));
        _tracker.ReportLimitError("p");
        Assert.Equal(Now.AddMinutes(5), _tracker.BlockedUntil("p"));
        Assert.Single(_changed);
        Assert.Single(_sink.Items);
    }

    [Fact]
    public void Not_reached_status_clears_an_error_block()
    {
        _tracker.ReportLimitError("p");
        _tracker.Report("p", NotReached("x"));
        Assert.Null(_tracker.BlockedUntil("p"));
        Assert.Equal(["p", "p"], _changed);
    }

    [Fact]
    public void Not_reached_status_clears_a_block_taken_from_the_error_text()
    {
        // Codex reports a limit it only knows from the message with an empty scope, its windows with their limit id.
        _tracker.Report("p", Reached("", Now.AddHours(5)));
        _tracker.Report("p", NotReached("codex"));
        Assert.Null(_tracker.BlockedUntil("p"));
        Assert.Equal(["p", "p"], _changed);
    }

    [Fact]
    public void Limit_error_alone_blocks_for_the_cooldown()
    {
        _tracker.ReportLimitError("p");
        Assert.Equal(Now.AddMinutes(15), _tracker.BlockedUntil("p"));
    }

    [Fact]
    public async Task Expiry_raises_Changed_and_unblocks()
    {
        _options.UsageLimitCooldown = TimeSpan.FromMilliseconds(300);
        _tracker.ReportLimitError("p");
        Assert.Equal(["p"], _changed);
        Assert.NotNull(_tracker.BlockedUntil("p"));
        await TestHost.EventuallyAsync(() => Task.FromResult(_changed.Count), n => n == 2, 2000, "Changed on expiry");
        Assert.Equal(["p", "p"], _changed);
        Assert.Null(_tracker.BlockedUntil("p"));
    }

    [Fact]
    public async Task Extended_block_does_not_expire_at_its_old_time()
    {
        _options.UsageLimitCooldown = TimeSpan.FromMilliseconds(100);
        _tracker.Report("p", Reached("codex", null));
        _tracker.Report("p", Reached("codex", Now.AddHours(1)));
        // The marker provider's later expiry proves that the replaced timer had its chance to fire.
        _options.UsageLimitCooldown = TimeSpan.FromMilliseconds(300);
        _tracker.ReportLimitError("marker");
        await TestHost.EventuallyAsync(() => Task.FromResult(_changed.Count(p => p == "marker")), n => n == 2, 2000, "marker expiry");
        Assert.Equal(2, _changed.Count(p => p == "p"));
        Assert.Equal(Now.AddHours(1), _tracker.BlockedUntil("p"));
    }

    [Fact]
    public void Changed_is_raised_outside_the_lock()
    {
        var readable = false;
        _tracker.Changed += p => readable = Task.Run(() => _tracker.BlockedUntil(p)).Wait(TimeSpan.FromSeconds(5));
        _tracker.ReportLimitError("p");
        Assert.True(readable);
    }

    [Fact]
    public void Throwing_handler_reaches_neither_the_caller_nor_later_handlers()
    {
        var later = new List<string>();
        _tracker.Changed += _ => throw new InvalidOperationException("handler");
        _tracker.Changed += later.Add;
        _tracker.ReportLimitError("p");
        Assert.Equal(["p"], later);
    }

    [Fact]
    public void Only_the_first_block_of_a_provider_notifies()
    {
        _tracker.Report("p", Reached("codex", Now.AddHours(1)));
        _tracker.Report("p", Reached("other", Now.AddHours(2)));
        Assert.Equal((NotificationSeverity.Warning, "p: usage limit reached", "Blocked until 13:00"), Assert.Single(_sink.Items));
        // Free again, then blocked until another day: a new notification that names the day.
        _clock.UtcNow = Now.AddHours(3);
        _tracker.Report("p", Reached("codex", Now.AddDays(1)));
        Assert.Equal(2, _sink.Items.Count);
        Assert.Equal("Blocked until Fri 15:00", _sink.Items[1].Detail);
    }

    [Fact]
    public void Unreachable_blocks_for_the_unreachable_cooldown()
    {
        Assert.Equal(TimeSpan.FromMinutes(5), _options.UnreachableCooldown);
        _tracker.ReportUnreachable("custom_x");
        Assert.Equal(Now.AddMinutes(5), _tracker.BlockedUntil("custom_x"));
        Assert.Equal(ProviderBlockKind.Unreachable, _tracker.BlockKind("custom_x"));
        Assert.Equal((NotificationSeverity.Warning, "custom_x: endpoint unreachable", "Blocked until 12:05"), Assert.Single(_sink.Items));
        _clock.UtcNow = Now.AddMinutes(5);
        Assert.Null(_tracker.BlockKind("custom_x"));
    }

    [Fact]
    public void Unreachable_does_not_shorten_a_usage_limit()
    {
        _tracker.Report("p", Reached("codex", Now.AddHours(2)));
        _tracker.ReportUnreachable("p");
        Assert.Equal(Now.AddHours(2), _tracker.BlockedUntil("p"));
        Assert.Equal(ProviderBlockKind.UsageLimit, _tracker.BlockKind("p"));
    }

    [Fact]
    public void Block_kind_is_that_of_the_block_that_ends_last()
    {
        _tracker.ReportUnreachable("p");
        _tracker.Report("p", Reached("codex", Now.AddMinutes(1)));
        Assert.Equal(ProviderBlockKind.Unreachable, _tracker.BlockKind("p"));
        _tracker.Report("p", Reached("codex", Now.AddHours(1)));
        Assert.Equal(ProviderBlockKind.UsageLimit, _tracker.BlockKind("p"));
    }

    [Fact]
    public void Reachable_clears_only_the_unreachable_block()
    {
        _tracker.ReportUnreachable("p");
        _tracker.ReportReachable("p");
        Assert.Null(_tracker.BlockedUntil("p"));
        Assert.Equal(["p", "p"], _changed);

        _tracker.ReportUnreachable("p");
        _tracker.Report("p", Reached("codex", Now.AddHours(2)));
        _tracker.ReportReachable("p");
        Assert.Equal(Now.AddHours(2), _tracker.BlockedUntil("p"));
        Assert.Equal(ProviderBlockKind.UsageLimit, _tracker.BlockKind("p"));
    }

    [Fact]
    public async Task Completed_turn_clears_the_unreachable_block()
    {
        await using var h = await TestHost.StartAsync();
        var tracker = h.Services.GetRequiredService<ProviderLimitTracker>();
        tracker.ReportUnreachable("mockc");
        var session = await h.Engine.CreateSessionAsync(h.Project, h.CoordinatorAgent, SessionKind.Direct);
        h.Engine.SendUserMessage(session.Id, "go");
        await TestHost.EventuallyAsync(() => Task.FromResult(tracker.BlockedUntil("mockc")), b => b == null, what: "cleared block");
    }

    [Fact]
    public async Task Coordinator_session_limit_event_blocks_the_provider()
    {
        await using var h = await TestHost.StartAsync();
        var tracker = h.Services.GetRequiredService<ProviderLimitTracker>();
        var until = DateTimeOffset.UtcNow.AddHours(1);
        h.Coordinator.Handler = (_, _, _) => Turn(new UsageLimitStatus("x", true, until, "{}"), new TurnCompleted(TurnOutcome.Completed, "ok", null));
        var session = await h.Engine.CreateSessionAsync(h.Project, h.CoordinatorAgent, SessionKind.Coordinator);
        h.Engine.SendUserMessage(session.Id, "go");
        await TestHost.EventuallyAsync(() => Task.FromResult(tracker.BlockedUntil("mockc")), b => b != null, what: "mockc blocked");
        Assert.Equal(until, tracker.BlockedUntil("mockc"));
        Assert.Null(tracker.BlockedUntil("mockw"));
    }

    [Fact]
    public async Task Limit_error_in_a_turn_blocks_the_provider_and_is_still_reported()
    {
        await using var h = await TestHost.StartAsync();
        var tracker = h.Services.GetRequiredService<ProviderLimitTracker>();
        h.Coordinator.Handler = (_, _, _) => Turn(new ProviderError(ProviderErrorKind.UsageLimit, "limit"), new TurnCompleted(TurnOutcome.Failed, "", "limit"));
        var session = await h.Engine.CreateSessionAsync(h.Project, h.CoordinatorAgent, SessionKind.Direct);
        h.Engine.SendUserMessage(session.Id, "go");
        await TestHost.EventuallyAsync(() => { lock (h.Sink.Items) return Task.FromResult(h.Sink.Items.Contains((NotificationSeverity.Error, "coord: UsageLimit", "limit"))); }, ok => ok, what: "error notification");
        Assert.NotNull(tracker.BlockedUntil("mockc"));
    }

    [Theory]
    [InlineData(ProviderErrorKind.UsageLimit, true)]
    [InlineData(ProviderErrorKind.Unreachable, true)]
    [InlineData(ProviderErrorKind.AuthenticationRequired, false)]
    public async Task Only_a_limit_or_unreachable_error_at_session_start_blocks_the_provider(ProviderErrorKind kind, bool blocked)
    {
        await using var h = await TestHost.StartAsync();
        h.Coordinator.StartFailure = _ => new ProviderException(kind, "start failed");
        var session = await h.Engine.CreateSessionAsync(h.Project, h.CoordinatorAgent, SessionKind.Direct);
        var ex = await Assert.ThrowsAsync<ProviderException>(() => h.Live.EnsureStartedAsync(session, h.CoordinatorAgent, h.Project, false, null, null, TestContext.Current.CancellationToken));
        Assert.Equal(kind, ex.Kind);
        Assert.Equal(blocked, h.Services.GetRequiredService<ProviderLimitTracker>().BlockedUntil("mockc") != null);
    }

    private static async IAsyncEnumerable<AgentEvent> Turn(params AgentEvent[] turnEvents)
    {
        await Task.Yield();
        foreach (var e in turnEvents) yield return e;
    }
}
