using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using AgentWorkspace.Core.Abstractions;
using AgentWorkspace.Core.Domain;
using AgentWorkspace.Core.Permissions;
using AgentWorkspace.Core.Providers;
using AgentWorkspace.Core.Tasks;
using AgentWorkspace.Infrastructure;
using AgentWorkspace.Mcp;
using AgentWorkspace.Orchestration;
using AgentWorkspace.Persistence;
using AgentWorkspace.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static AgentWorkspace.Tests.SchedulerTests;

namespace AgentWorkspace.Tests;

/// <summary>Which provider entry of an agent's chain a task is dispatched to, what happens when none is usable, and the restart after a usage limit.</summary>
public class FallbackSchedulerTests
{
    private static readonly EffectivePermission Unenforceable = new(PermissionCategory.Network, PermissionLevel.Deny, PermissionLevel.Allow, EnforcementKind.Unenforceable, "mock");

    private static Task SetAgentAsync(TestHost h, AgentDefinition agent) => h.Services.GetRequiredService<IAgentStore>().UpsertAgentAsync(agent);

    /// <summary>Blocks the provider for this long from now, replacing an earlier block set here.</summary>
    private static DateTimeOffset Block(TestHost h, string providerId, TimeSpan time)
    {
        var until = DateTimeOffset.UtcNow + time;
        h.Services.GetRequiredService<ProviderLimitTracker>().Report(providerId, new UsageLimitStatus("t", true, until, ""));
        return until;
    }

    private static async Task<string> DelegateAsync(TestHost h, string token, string agent, string title, string intent = "read") =>
        (await h.CallAsync(token, "delegate_task", T(agent, title, intent)))["task_id"]!.GetValue<string>();

    private static async Task<QueueWait> WaitReasonAsync(TestHost h, string taskId) =>
        (await TestHost.EventuallyAsync(() => Task.FromResult(h.Scheduler.WaitReason(taskId)), x => x != null, what: "wait reason"))!;

    private static async Task<string> ProviderOfAsync(TestHost h, TaskRecord t) => (await h.Sessions.GetSessionAsync(t.WorkerSessionId!))!.ProviderId;

    [Fact]
    public async Task Free_primary_is_used()
    {
        await using var h = await TestHost.StartAsync();
        await SetAgentAsync(h, h.Agent("dev") with { Fallbacks = [new("mockw2")] });
        var (_, _, token) = await h.OpenCoordinatorAsync();
        var t = await h.WaitForStateAsync(await DelegateAsync(h, token, "dev", "A"), TaskState.Completed);
        Assert.Equal("mockw", await ProviderOfAsync(h, t));
        Assert.Equal(1, h.Worker.TurnCount);
        Assert.Equal(0, h.Worker2.TurnCount);
    }

    [Fact]
    public async Task Blocked_primary_dispatches_to_the_first_fallback()
    {
        await using var h = await TestHost.StartAsync();
        // The primary's model and effort belong to its provider and must not reach the fallback.
        await SetAgentAsync(h, h.Agent("dev") with { Model = "primary-only", Effort = "primary-effort", Fallbacks = [new("mockw2", "mock-default", "high")] });
        Block(h, "mockw", TimeSpan.FromHours(1));
        var (_, _, token) = await h.OpenCoordinatorAsync();
        var t = await h.WaitForStateAsync(await DelegateAsync(h, token, "dev", "A"), TaskState.Completed);
        Assert.Equal("mockw2", await ProviderOfAsync(h, t));
        Assert.Equal(0, h.Worker.TurnCount);
        Assert.Equal(1, h.Worker2.TurnCount);
        var options = Assert.Single(h.Worker2.Sessions).Options;
        Assert.Equal(("mock-default", "high"), (options.Model, options.Effort));
    }

    [Fact]
    public async Task Unenforceable_fallback_is_skipped()
    {
        await using var h = await TestHost.StartAsync();
        h.Worker2.Unenforceable.Add(Unenforceable);
        await SetAgentAsync(h, h.Agent("dev") with { Fallbacks = [new("mockw2")] });
        Block(h, "mockw", TimeSpan.FromHours(1));
        var (_, _, token) = await h.OpenCoordinatorAsync();
        var id = await DelegateAsync(h, token, "dev", "A");
        var wait = await WaitReasonAsync(h, id);
        Assert.Equal("All providers at usage limit", wait.Label);
        Assert.StartsWith("mockw until ", wait.Detail);
        Assert.DoesNotContain("mockw2", wait.Detail);
        Assert.Equal(TaskState.Queued, (await h.Tasks.GetTaskAsync(id))!.State);
        Assert.Equal(0, h.Worker2.TurnCount);
    }

    [Fact]
    public async Task Unenforceable_primary_falls_through_to_a_usable_fallback()
    {
        await using var h = await TestHost.StartAsync();
        h.Worker2.Unenforceable.Add(Unenforceable);
        await SetAgentAsync(h, h.Agent("dev", provider: "mockw2") with { Fallbacks = [new("mockw")] });
        var (_, _, token) = await h.OpenCoordinatorAsync();
        var t = await h.WaitForStateAsync(await DelegateAsync(h, token, "dev", "A"), TaskState.Completed);
        Assert.Equal("mockw", await ProviderOfAsync(h, t));
        Assert.Equal(1, h.Worker.TurnCount);
    }

    [Fact]
    public async Task All_blocked_task_waits_with_reason_and_starts_after_expiry()
    {
        await using var h = await TestHost.StartAsync();
        await SetAgentAsync(h, h.Agent("dev") with { Fallbacks = [new("mockw2")] });
        // Blocked for long until the reason has been seen, so a slow machine cannot miss it; only then does the time start to run out.
        Block(h, "mockw", TimeSpan.FromHours(1));
        Block(h, "mockw2", TimeSpan.FromHours(1));
        var (_, _, token) = await h.OpenCoordinatorAsync();
        var id = await DelegateAsync(h, token, "dev", "A");
        var wait = await WaitReasonAsync(h, id);
        Assert.Equal("All providers at usage limit", wait.Label);
        Assert.Matches("^mockw until .+, mockw2 until .+$", wait.Detail);
        Block(h, "mockw2", TimeSpan.FromHours(2));
        var until = Block(h, "mockw", TimeSpan.FromMilliseconds(400));
        var t = await h.WaitForStateAsync(id, TaskState.Completed);
        Assert.True(t.StartedAt >= until, $"started {t.StartedAt:O}, blocked until {until:O}");
        Assert.Equal("mockw", await ProviderOfAsync(h, t));
    }

    [Fact]
    public async Task Agent_without_fallbacks_waits_for_its_provider()
    {
        await using var h = await TestHost.StartAsync();
        Block(h, "mockw", TimeSpan.FromHours(1));
        var (_, _, token) = await h.OpenCoordinatorAsync();
        var id = await DelegateAsync(h, token, "dev", "A");
        var wait = await WaitReasonAsync(h, id);
        Assert.Equal("Provider at usage limit", wait.Label);
        Assert.StartsWith("mockw until ", wait.Detail);
        var until = Block(h, "mockw", TimeSpan.FromMilliseconds(400));
        var t = await h.WaitForStateAsync(id, TaskState.Completed);
        Assert.True(t.StartedAt >= until, $"started {t.StartedAt:O}, blocked until {until:O}");
        Assert.DoesNotContain(await h.Tasks.ListTransitionsAsync(id), x => x.To == TaskState.Failed);
        Assert.Equal(1, h.Worker.TurnCount);
    }

    [Fact]
    public async Task Primary_is_used_again_once_its_block_expired()
    {
        await using var h = await TestHost.StartAsync();
        await SetAgentAsync(h, h.Agent("dev") with { Fallbacks = [new("mockw2")] });
        Block(h, "mockw", TimeSpan.FromHours(1));
        var (_, _, token) = await h.OpenCoordinatorAsync();
        var first = await h.WaitForStateAsync(await DelegateAsync(h, token, "dev", "A"), TaskState.Completed);
        Assert.Equal("mockw2", await ProviderOfAsync(h, first));
        Block(h, "mockw", TimeSpan.FromMilliseconds(200));
        var limits = h.Services.GetRequiredService<ProviderLimitTracker>();
        await TestHost.EventuallyAsync(() => Task.FromResult(limits.BlockedUntil("mockw")), x => x == null, what: "expiry of the block");
        var second = await h.WaitForStateAsync(await DelegateAsync(h, token, "dev", "B"), TaskState.Completed);
        Assert.Equal("mockw", await ProviderOfAsync(h, second));
    }

    [Fact]
    public async Task Slot_accounting_uses_the_chosen_provider()
    {
        await using var h = await TestHost.StartAsync(o => o.PerProviderConcurrency = 1);
        var gate = new Gate(); h.Worker.Handler = gate.Handler; h.Worker2.Handler = gate.Handler;
        foreach (var agent in new[] { "dev", "dev2" }) await SetAgentAsync(h, h.Agent(agent) with { Fallbacks = [new("mockw2")] });
        Block(h, "mockw", TimeSpan.FromHours(1));
        var (_, _, token) = await h.OpenCoordinatorAsync();
        var a = await DelegateAsync(h, token, "dev", "A");
        await gate.Started("A");
        var b = await DelegateAsync(h, token, "dev2", "B");
        var wait = await WaitReasonAsync(h, b);
        Assert.Equal("Waiting for free slot", wait.Label);
        Assert.Contains("mockw2", wait.Detail);
        Assert.Equal(1, h.Worker2.TurnCount);
        gate.Release("A"); gate.Release("B");
        foreach (var id in new[] { a, b }) Assert.Equal("mockw2", await ProviderOfAsync(h, await h.WaitForStateAsync(id, TaskState.Completed)));
        Assert.Equal(1, gate.MaxConcurrent);
        Assert.Equal(0, h.Worker.TurnCount);
    }

    [Fact]
    public async Task Full_slot_does_not_skip_to_the_next_entry()
    {
        await using var h = await TestHost.StartAsync(o => o.PerProviderConcurrency = 1);
        var gate = new Gate(); h.Worker.Handler = gate.Handler; h.Worker2.Handler = gate.Handler;
        foreach (var agent in new[] { "dev", "dev2" }) await SetAgentAsync(h, h.Agent(agent) with { Fallbacks = [new("mockw2")] });
        var (_, _, token) = await h.OpenCoordinatorAsync();
        await DelegateAsync(h, token, "dev", "A");
        await gate.Started("A");
        var b = await DelegateAsync(h, token, "dev2", "B");
        Assert.Equal("Provider mockw already runs 1 task(s), its limit.", (await WaitReasonAsync(h, b)).Detail);
        gate.Release("A"); gate.Release("B");
        Assert.Equal("mockw", await ProviderOfAsync(h, await h.WaitForStateAsync(b, TaskState.Completed)));
        Assert.Equal(0, h.Worker2.TurnCount);
    }

    [Fact]
    public async Task Slot_accounting_ignores_the_case_of_provider_ids()
    {
        await using var h = await TestHost.StartAsync(o => o.PerProviderConcurrency = 1);
        var gate = new Gate(); h.Worker.Handler = gate.Handler;
        await SetAgentAsync(h, h.Agent("dev2", provider: "MOCKW"));
        var (_, _, token) = await h.OpenCoordinatorAsync();
        await DelegateAsync(h, token, "dev", "A");
        await gate.Started("A");
        var b = await DelegateAsync(h, token, "dev2", "B");
        Assert.Equal("Waiting for free slot", (await WaitReasonAsync(h, b)).Label);
        gate.Release("A"); gate.Release("B");
        await h.WaitForStateAsync(b, TaskState.Completed);
        Assert.Equal(1, gate.MaxConcurrent);
    }

    [Fact]
    public async Task Unknown_only_provider_fails_the_task_with_its_reason()
    {
        await using var h = await TestHost.StartAsync();
        await SetAgentAsync(h, h.Agent("dev", provider: "nope"));
        var (_, wf, token) = await h.OpenCoordinatorAsync();
        var t = await h.WaitForStateAsync(await DelegateAsync(h, token, "dev", "A"), TaskState.Failed);
        Assert.Contains("nope", t.StateReason);
        Assert.Null(t.WorkerSessionId); // decided at dispatch, no session was attempted
        lock (h.Sink.Items) Assert.Contains(h.Sink.Items, i => i.Severity == NotificationSeverity.Error && i.Title.StartsWith("dev: ") && i.Detail.Contains("nope"));
        await TestHost.EventuallyAsync(async () => (await h.Tasks.ListDeliveriesAsync(wf.Id)).Count, n => n == 1, what: "delivery of the failure");
    }

    [Fact]
    public async Task Fallback_with_unknown_model_fails_visibly_and_is_not_a_limit()
    {
        await using var h = await TestHost.StartAsync();
        // ModelResolver passes an unknown model ID through with a warning; the provider is the one that rejects it.
        h.Worker2.StartFailure = o => o.Model == "no-such-model" ? new ProviderException(ProviderErrorKind.ModelUnavailable, "model no-such-model is not available") : null;
        await SetAgentAsync(h, h.Agent("dev") with { Fallbacks = [new("mockw2", "no-such-model")] });
        await SetAgentAsync(h, h.Agent("dev2") with { Fallbacks = [new("mockw2", "", "impossible-effort")] });
        Block(h, "mockw", TimeSpan.FromHours(1));
        var (_, _, token) = await h.OpenCoordinatorAsync();
        var model = await h.WaitForStateAsync(await DelegateAsync(h, token, "dev", "A"), TaskState.Failed);
        var effort = await h.WaitForStateAsync(await DelegateAsync(h, token, "dev2", "B"), TaskState.Failed);
        Assert.Equal("model no-such-model is not available", model.StateReason);
        Assert.StartsWith("Effort 'impossible-effort' is not supported by model 'mock-default'", effort.StateReason);
        Assert.All([model, effort], t => Assert.Equal(0, t.LimitRestarts));
        Assert.Null(h.Services.GetRequiredService<ProviderLimitTracker>().BlockedUntil("mockw2"));
        lock (h.Sink.Items) Assert.Contains(h.Sink.Items, i => i.Title == "Model not in provider list" && i.Detail.Contains("no-such-model"));
    }

    [Fact]
    public async Task Retry_reuses_the_session_only_on_the_same_provider()
    {
        await using var h = await TestHost.StartAsync();
        h.Worker.Handler = (_, _, _) => Fail();
        await SetAgentAsync(h, h.Agent("dev") with { Fallbacks = [new("mockw2")] });
        var (_, _, token) = await h.OpenCoordinatorAsync();
        var id = await DelegateAsync(h, token, "dev", "A");
        var first = await FinishedAttemptAsync(h, id, 1);
        var record = (await h.Sessions.GetSessionAsync(first.WorkerSessionId!))!;

        await h.Scheduler.RetryAsync(id, null, true);
        var second = await FinishedAttemptAsync(h, id, 2);
        Assert.Equal(first.WorkerSessionId, second.WorkerSessionId);
        Assert.Equal(record.ProviderSessionId, h.Worker.Sessions.Last().Options.ResumeProviderSessionId);

        record = (await h.Sessions.GetSessionAsync(first.WorkerSessionId!))!;
        Block(h, "mockw", TimeSpan.FromHours(1));
        await h.Scheduler.RetryAsync(id, null, true);
        var third = await h.WaitForStateAsync(id, TaskState.Completed);
        Assert.NotEqual(first.WorkerSessionId, third.WorkerSessionId);
        Assert.Equal("mockw2", await ProviderOfAsync(h, third));
        Assert.Null(Assert.Single(h.Worker2.Sessions).Options.ResumeProviderSessionId);
        Assert.Equal(record, await h.Sessions.GetSessionAsync(first.WorkerSessionId!)); // the old session stays as it was

        static async IAsyncEnumerable<AgentEvent> Fail()
        {
            await Task.Yield();
            yield return new TurnCompleted(TurnOutcome.Failed, "", "broken");
        }

        // The state turns Failed before the scheduler lets go of the task, so wait for that as well.
        static async Task<TaskRecord> FinishedAttemptAsync(TestHost h, string id, int attempt)
        {
            var t = await TestHost.EventuallyAsync(async () => (await h.Tasks.GetTaskAsync(id))!, t => t.State == TaskState.Failed && t.AttemptCount == attempt, what: $"failed attempt {attempt}");
            await TestHost.EventuallyAsync(() => Task.FromResult(h.Scheduler.RunningCount), n => n == 0, what: "idle scheduler");
            return t;
        }
    }

    [Fact]
    public async Task Retry_returns_to_the_primary_once_it_is_free_again()
    {
        await using var h = await TestHost.StartAsync();
        h.Worker2.Handler = (_, _, _) => Fail();
        await SetAgentAsync(h, h.Agent("dev") with { Fallbacks = [new("mockw2")] });
        Block(h, "mockw", TimeSpan.FromHours(1));
        var (_, _, token) = await h.OpenCoordinatorAsync();
        var id = await DelegateAsync(h, token, "dev", "A");
        var first = await h.WaitForStateAsync(id, TaskState.Failed);
        await IdleAsync(h);
        Assert.Equal("mockw2", await ProviderOfAsync(h, first));
        Unblock(h, "mockw");
        await h.Scheduler.RetryAsync(id, null, userDecision: true);
        var second = await h.WaitForStateAsync(id, TaskState.Completed);
        Assert.Equal("mockw", await ProviderOfAsync(h, second));
        Assert.NotEqual(first.WorkerSessionId, second.WorkerSessionId);
        Assert.Null(Assert.Single(h.Worker.Sessions).Options.ResumeProviderSessionId);
        Assert.Equal(1, h.Worker2.TurnCount);

        static async IAsyncEnumerable<AgentEvent> Fail()
        {
            await Task.Yield();
            yield return new TurnCompleted(TurnOutcome.Failed, "", "broken");
        }
    }

    [Fact]
    public void FormatUntil_includes_the_day_when_not_today()
    {
        static DateTimeOffset Local(int day, int hour, int minute) => new(new DateTime(2026, 6, day, hour, minute, 0, DateTimeKind.Local));
        var now = Local(6, 22, 0); // a Saturday
        Assert.Equal("Mon 14:30", FallbackSelector.FormatUntil(Local(8, 14, 30), now));
        Assert.Equal("23:05", FallbackSelector.FormatUntil(Local(6, 23, 5), now));
        // "Today" is the local day, whatever offset the times come with.
        Assert.Equal("23:05", FallbackSelector.FormatUntil(Local(6, 23, 5).ToUniversalTime(), now.ToOffset(TimeSpan.FromHours(14))));
        Assert.Equal("Sun 00:10", FallbackSelector.FormatUntil(Local(7, 0, 10).ToUniversalTime(), now));
        // From 7 local days on the weekday alone would name an earlier day.
        Assert.Equal("Fri 23:59", FallbackSelector.FormatUntil(Local(12, 23, 59), now));
        Assert.Equal("Sat 13 Jun 00:01", FallbackSelector.FormatUntil(Local(13, 0, 1), now));
        Assert.Equal("Sun 14 Jun 14:30", FallbackSelector.FormatUntil(Local(14, 14, 30), now));
    }

    // ---------------------------------------------------------------- restart after a usage limit

    /// <summary>A turn that the provider ends because of its usage limit.</summary>
    private static async IAsyncEnumerable<AgentEvent> LimitCut(TurnOutcome outcome = TurnOutcome.Failed)
    {
        await Task.Yield();
        yield return new ProviderError(ProviderErrorKind.UsageLimit, "limit");
        yield return new TurnCompleted(outcome, "", "limit");
    }

    /// <summary>"dev" runs on mockw, which cuts every turn off, with mockw2 as fallback.</summary>
    private static async Task<TestHost> StartWithLimitedPrimaryAsync()
    {
        var h = await TestHost.StartAsync();
        h.Worker.Handler = (_, _, _) => LimitCut();
        await SetAgentAsync(h, h.Agent("dev") with { Fallbacks = [new("mockw2")] });
        return h;
    }

    private static Task IdleAsync(TestHost h) => TestHost.EventuallyAsync(() => Task.FromResult(h.Scheduler.RunningCount), n => n == 0, what: "idle scheduler");

    [Fact]
    public async Task Limit_during_turn_restarts_the_task_on_the_fallback()
    {
        await using var h = await StartWithLimitedPrimaryAsync();
        var (_, _, token) = await h.OpenCoordinatorAsync();
        var t = await h.WaitForStateAsync(await DelegateAsync(h, token, "dev", "A"), TaskState.Completed);
        var attempts = await h.Tasks.ListAttemptsAsync(t.Id);
        Assert.Equal([(AttemptState.Failed, true), (AttemptState.Completed, false)], attempts.Select(a => (a.State, a.LimitCut)));
        Assert.Matches(@"^usage limit reached on mockw \(resets .+\)$", attempts[0].Error);
        Assert.NotNull(attempts[0].FinishedAt);
        Assert.NotEqual(attempts[0].LocalSessionId, attempts[1].LocalSessionId);
        Assert.Equal("mockw", (await h.Sessions.GetSessionAsync(attempts[0].LocalSessionId!))!.ProviderId);
        Assert.Equal("mockw2", (await h.Sessions.GetSessionAsync(attempts[1].LocalSessionId!))!.ProviderId);
        Assert.Equal(attempts[1].LocalSessionId, t.WorkerSessionId);
        Assert.Equal((1, 1), (t.LimitRestarts, t.CountedAttempts));
        Assert.True(Assert.Single(h.Worker.Sessions).Disposed);
        Assert.Contains(await h.Tasks.ListTransitionsAsync(t.Id), x => (x.From, x.To, x.Reason) == (TaskState.Running, TaskState.Queued, "restarted after usage limit on mockw"));
        lock (h.Sink.Items) Assert.Equal((NotificationSeverity.Warning, "Task restarted after usage limit", "A: mockw → mockw2"), Assert.Single(h.Sink.Items, i => i.Title == "Task restarted after usage limit"));
        // Warnings are enough: the task goes on. The session still shows what ended it.
        lock (h.Sink.Items) Assert.DoesNotContain(h.Sink.Items, i => i.Severity == NotificationSeverity.Error);
        Assert.Contains(await h.Sessions.ListMessagesAsync(attempts[0].LocalSessionId!), m => m.Kind == "error" && m.Text == "limit");
        // The coordinator is told the number of attempts that count.
        Assert.Equal(1, (await h.CallAsync(token, "get_task_status", new() { ["task_id"] = t.Id }))["attempts"]!.GetValue<int>());
        Assert.Equal(1, (await h.CallAsync(token, "get_task_result", new() { ["task_id"] = t.Id }))["attempt"]!.GetValue<int>());
    }

    [Fact]
    public async Task Limit_cut_delivers_nothing_until_the_real_end()
    {
        await using var h = await StartWithLimitedPrimaryAsync();
        var gate = new Gate(); h.Worker2.Handler = gate.Handler;
        var finished = new ConcurrentQueue<string>();
        h.Scheduler.TaskFinished += t => finished.Enqueue(t.Id);
        var (_, wf, token) = await h.OpenCoordinatorAsync();
        var id = await DelegateAsync(h, token, "dev", "A");
        await gate.Started("A"); // the restart is running
        Assert.Empty(finished);
        Assert.Empty(await h.Tasks.ListDeliveriesAsync(wf.Id));
        Assert.Null(await h.Tasks.GetLatestResultAsync(id));
        gate.Release("A");
        await h.WaitForStateAsync(id, TaskState.Completed);
        // A duplicate would arrive later than the first one: a whole further task gives it the time to do so.
        gate.Release("B");
        var other = await DelegateAsync(h, token, "dev", "B");
        await TestHost.EventuallyAsync(() => Task.FromResult(finished.Contains(other)), x => x, what: "TaskFinished of the second task");
        Assert.Equal([id, other], finished);
        Assert.Equal([id, other], (await h.Tasks.ListDeliveriesAsync(wf.Id)).Select(d => d.TaskId).OrderBy(x => x == other));
    }

    [Fact]
    public async Task Restarted_prompt_warns_about_partial_changes()
    {
        await using var h = await StartWithLimitedPrimaryAsync();
        var (_, _, token) = await h.OpenCoordinatorAsync();
        await h.WaitForStateAsync(await DelegateAsync(h, token, "dev", "A"), TaskState.Completed);
        var first = Assert.Single(Assert.Single(h.Worker.Sessions).Prompts);
        var second = Assert.Single(Assert.Single(h.Worker2.Sessions).Prompts);
        Assert.DoesNotContain("usage limit", first);
        Assert.Contains("usage limit", second);
        Assert.Contains("partial", second);
        Assert.Contains("do A", second);
    }

    [Fact]
    public async Task Write_task_is_restarted_without_a_recovery_decision()
    {
        await using var h = await StartWithLimitedPrimaryAsync();
        var (_, _, token) = await h.OpenCoordinatorAsync();
        var t = await h.WaitForStateAsync(await DelegateAsync(h, token, "dev", "A", "write"), TaskState.Completed);
        Assert.Equal("mockw2", await ProviderOfAsync(h, t));
        Assert.Equal([TaskState.Queued, TaskState.Running, TaskState.Queued, TaskState.Running, TaskState.Completed], (await h.Tasks.ListTransitionsAsync(t.Id)).Select(x => x.To));
    }

    [Fact]
    public async Task User_interrupt_of_a_write_task_still_needs_a_decision()
    {
        await using var h = await TestHost.StartAsync();
        var gate = new Gate(); h.Worker.Handler = gate.Handler;
        await SetAgentAsync(h, h.Agent("dev") with { Fallbacks = [new("mockw2")] });
        var (_, _, token) = await h.OpenCoordinatorAsync();
        var id = await DelegateAsync(h, token, "dev", "A", "write");
        await gate.Started("A");
        await h.Scheduler.InterruptAsync(id);
        await h.WaitForStateAsync(id, TaskState.Interrupted);
        var ex = await Assert.ThrowsAsync<ToolException>(() => h.Scheduler.RetryAsync(id, null, userDecision: false));
        Assert.Equal("recovery_decision_required", ex.Code);
        await IdleAsync(h);
        Assert.Equal(0, h.Worker2.TurnCount);
    }

    [Fact]
    public async Task Limit_at_session_start_restarts_too()
    {
        await using var h = await TestHost.StartAsync();
        h.Worker.StartFailure = _ => new ProviderException(ProviderErrorKind.UsageLimit, "limit");
        await SetAgentAsync(h, h.Agent("dev") with { Fallbacks = [new("mockw2")] });
        var (_, _, token) = await h.OpenCoordinatorAsync();
        var t = await h.WaitForStateAsync(await DelegateAsync(h, token, "dev", "A"), TaskState.Completed);
        Assert.Equal("mockw2", await ProviderOfAsync(h, t));
        var cut = (await h.Tasks.ListAttemptsAsync(t.Id))[0];
        Assert.Equal((AttemptState.Failed, true), (cut.State, cut.LimitCut));
        Assert.Equal("mockw", (await h.Sessions.GetSessionAsync(cut.LocalSessionId!))!.ProviderId);
        lock (h.Sink.Items)
        {
            Assert.DoesNotContain(h.Sink.Items, i => i.Severity == NotificationSeverity.Error);
            Assert.Contains(h.Sink.Items, i => i.Detail == "A: mockw → mockw2");
        }
    }

    [Fact]
    public async Task Agent_without_fallbacks_restarts_on_the_same_provider_with_a_fresh_session()
    {
        await using var h = await TestHost.StartAsync(o => o.UsageLimitCooldown = TimeSpan.FromMilliseconds(300));
        h.Worker.Handler = (_, _, _) => h.Worker.TurnCount == 1 ? LimitCut() : MockSession.Reply("ok");
        var (_, _, token) = await h.OpenCoordinatorAsync();
        var t = await h.WaitForStateAsync(await DelegateAsync(h, token, "dev", "A"), TaskState.Completed);
        var sessions = h.Worker.Sessions.ToArray();
        Assert.Equal(2, sessions.Length);
        Assert.NotEqual(sessions[0].LocalSessionId, sessions[1].LocalSessionId);
        Assert.Null(sessions[1].Options.ResumeProviderSessionId);
        Assert.Equal(1, t.LimitRestarts);
    }

    [Fact]
    public async Task Limit_in_a_turn_without_a_task_still_raises_an_error()
    {
        await using var h = await TestHost.StartAsync();
        h.Coordinator.Handler = (_, _, _) => LimitCut();
        var session = await h.Engine.CreateSessionAsync(h.Project, h.CoordinatorAgent, SessionKind.Coordinator);
        h.Engine.SendUserMessage(session.Id, "go");
        await TestHost.EventuallyAsync(() => { lock (h.Sink.Items) return Task.FromResult(h.Sink.Items.Contains((NotificationSeverity.Error, "coord: UsageLimit", "limit"))); }, x => x, what: "error notification of the coordinator turn");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Giving_up_after_the_last_restart_raises_an_error(bool atSessionStart)
    {
        await using var h = await TestHost.StartAsync(o => { o.UsageLimitCooldown = TimeSpan.FromMilliseconds(50); o.MaxUsageLimitRestarts = 1; });
        h.Worker.Handler = (_, _, _) => LimitCut();
        if (atSessionStart) h.Worker.StartFailure = _ => new ProviderException(ProviderErrorKind.UsageLimit, "limit");
        var (_, _, token) = await h.OpenCoordinatorAsync();
        var t = await h.WaitForStateAsync(await DelegateAsync(h, token, "dev", "A"), TaskState.Failed);
        Assert.Equal("usage limit reached on mockw; gave up after 1 automatic restarts", t.StateReason);
        lock (h.Sink.Items) Assert.Equal((NotificationSeverity.Error, "dev: UsageLimit", t.StateReason), Assert.Single(h.Sink.Items, i => i.Severity == NotificationSeverity.Error));
    }

    /// <summary>A turn that ends because the provider's endpoint cannot be reached.</summary>
    private static async IAsyncEnumerable<AgentEvent> UnreachableCut()
    {
        await Task.Yield();
        yield return new ProviderError(ProviderErrorKind.Unreachable, "ECONNREFUSED");
        yield return new TurnCompleted(TurnOutcome.Failed, "", "ECONNREFUSED");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unreachable_primary_moves_the_task_to_its_fallback(bool atSessionStart)
    {
        await using var h = await TestHost.StartAsync();
        h.Worker.Handler = (_, _, _) => UnreachableCut();
        if (atSessionStart) h.Worker.StartFailure = _ => new ProviderException(ProviderErrorKind.Unreachable, "ECONNREFUSED");
        await SetAgentAsync(h, h.Agent("dev") with { Fallbacks = [new("mockw2")] });
        var (_, _, token) = await h.OpenCoordinatorAsync();
        var t = await h.WaitForStateAsync(await DelegateAsync(h, token, "dev", "A"), TaskState.Completed);
        Assert.Equal("mockw2", await ProviderOfAsync(h, t));
        Assert.Equal(ProviderBlockKind.Unreachable, h.Services.GetRequiredService<ProviderLimitTracker>().BlockKind("mockw"));
        var attempts = await h.Tasks.ListAttemptsAsync(t.Id);
        Assert.Equal([(AttemptState.Failed, true, true), (AttemptState.Completed, false, false)], attempts.Select(a => (a.State, a.LimitCut, a.UnreachableCut)));
        Assert.Matches(@"^endpoint unreachable on mockw \(blocked until .+\)$", attempts[0].Error);
        Assert.Contains(await h.Tasks.ListTransitionsAsync(t.Id), x => (x.From, x.To, x.Reason) == (TaskState.Running, TaskState.Queued, "restarted after endpoint unreachable on mockw"));
        lock (h.Sink.Items)
        {
            Assert.DoesNotContain(h.Sink.Items, i => i.Severity == NotificationSeverity.Error);
            Assert.Contains((NotificationSeverity.Warning, "Task restarted after unreachable provider", "A: mockw → mockw2"), h.Sink.Items);
        }
        var prompt = Assert.Single(Assert.Single(h.Worker2.Sessions).Prompts);
        Assert.Contains("cut off because the provider was unreachable and may have left partial changes", prompt);
        Assert.DoesNotContain("usage limit", prompt);
    }

    [Fact]
    public async Task Empty_model_list_is_not_kept()
    {
        await using var h = await TestHost.StartAsync();
        var ct = TestContext.Current.CancellationToken;
        // Three providers with one ID and 0, 1 and 2 models stand for one provider that changes.
        MockProvider none = new("mockw"), one = new("mockw"), two = new("mockw");
        none.Models.Clear(); two.Models.AddRange(one.Models);
        Assert.Empty(await h.Live.GetModelsAsync(none, ct));
        Assert.Single(await h.Live.GetModelsAsync(one, ct));
        // A list with models is kept.
        Assert.Single(await h.Live.GetModelsAsync(two, ct));
    }

    [Fact]
    public async Task Unreachable_without_a_fallback_fails_after_the_cooldown_restarts()
    {
        await using var h = await TestHost.StartAsync(o => o.UnreachableCooldown = TimeSpan.FromMilliseconds(50));
        h.Worker.Handler = (_, _, _) => UnreachableCut();
        var (_, _, token) = await h.OpenCoordinatorAsync();
        var t = await h.WaitForStateAsync(await DelegateAsync(h, token, "dev", "A"), TaskState.Failed);
        Assert.Equal("endpoint unreachable on mockw; gave up after 5 automatic restarts", t.StateReason);
        Assert.Equal(5, t.LimitRestarts);
        await IdleAsync(h);
        Assert.Equal(6, h.Worker.TurnCount);
        lock (h.Sink.Items) Assert.Equal((NotificationSeverity.Error, "dev: Unreachable", t.StateReason), Assert.Single(h.Sink.Items, i => i.Severity == NotificationSeverity.Error));
    }

    [Fact]
    public async Task Task_waiting_for_an_unreachable_provider_says_so()
    {
        await using var h = await TestHost.StartAsync();
        h.Worker.Handler = (_, _, _) => UnreachableCut();
        var (_, _, token) = await h.OpenCoordinatorAsync();
        var id = await DelegateAsync(h, token, "dev", "A");
        Assert.Equal("Provider unreachable", (await WaitReasonAsync(h, id)).Label);
        Block(h, "mockw2", TimeSpan.FromHours(1)); // before it becomes a fallback, or the task would start there
        await SetAgentAsync(h, h.Agent("dev") with { Fallbacks = [new("mockw2")] });
        Block(h, "mockw2", TimeSpan.FromHours(2)); // wakes the scheduler
        await TestHost.EventuallyAsync(() => Task.FromResult(h.Scheduler.WaitReason(id)?.Label), x => x == "All providers unreachable or at usage limit", what: "label for mixed blocks");
        await h.Scheduler.CancelAsync(id, "not needed");
        Assert.Contains("cut off because the provider was unreachable", (await h.Tasks.GetLatestResultAsync(id))!.Limitations);
    }

    [Fact]
    public async Task Restart_guard_fails_the_task_after_five_restarts()
    {
        await using var h = await TestHost.StartAsync(o => o.UsageLimitCooldown = TimeSpan.FromMilliseconds(50));
        h.Worker.Handler = (_, _, _) => LimitCut();
        var (_, wf, token) = await h.OpenCoordinatorAsync();
        var t = await h.WaitForStateAsync(await DelegateAsync(h, token, "dev", "A"), TaskState.Failed);
        Assert.Equal("usage limit reached on mockw; gave up after 5 automatic restarts", t.StateReason);
        Assert.Equal((5, 6), (t.LimitRestarts, t.AttemptCount));
        Assert.Equal([true, true, true, true, true, false], (await h.Tasks.ListAttemptsAsync(t.Id)).Select(a => a.LimitCut));
        Assert.Equal("failed", (await h.Tasks.GetLatestResultAsync(t.Id))!.Status);
        Assert.Single(await h.Tasks.ListDeliveriesAsync(wf.Id));
        await IdleAsync(h);
        Assert.Equal(6, h.Worker.TurnCount);
    }

    [Fact]
    public async Task Limit_cut_attempts_do_not_use_the_retry_budget()
    {
        await using var h = await TestHost.StartAsync(o => o.DefaultBudget = new WorkflowBudget { MaxAttemptsPerTask = 2 });
        h.Worker.Handler = (_, _, _) => LimitCut();
        h.Worker2.Handler = (_, _, _) => Fail();
        await SetAgentAsync(h, h.Agent("dev") with { Fallbacks = [new("mockw2")] });
        var (_, _, token) = await h.OpenCoordinatorAsync();
        var id = await DelegateAsync(h, token, "dev", "A");
        var t = await h.WaitForStateAsync(id, TaskState.Failed);
        Assert.Equal((2, 1), (t.AttemptCount, t.CountedAttempts));
        await h.Scheduler.RetryAsync(id, null, userDecision: false);
        t = await TestHost.EventuallyAsync(async () => (await h.Tasks.GetTaskAsync(id))!, x => x.State == TaskState.Failed && x.AttemptCount == 3, what: "failed retry");
        Assert.Equal(2, t.CountedAttempts);
        var ex = await Assert.ThrowsAsync<ToolException>(() => h.Scheduler.RetryAsync(id, null, userDecision: false));
        Assert.Equal("attempt_budget_exceeded", ex.Code);
        Assert.Contains("already used 2 of 2 attempts", ex.Message);

        static async IAsyncEnumerable<AgentEvent> Fail()
        {
            await Task.Yield();
            yield return new TurnCompleted(TurnOutcome.Failed, "", "broken");
        }
    }

    [Fact]
    public async Task Files_changed_by_a_cut_attempt_appear_in_the_final_result()
    {
        var git = ExecutableResolver.Resolve("git");
        Assert.SkipWhen(git == null, "NOT VERIFIED: git is not installed.");
        await using var h = await StartWithLimitedPrimaryAsync();
        var (code, _, error) = await ProcessHost.RunAsync(git!, ["init", "-q"], h.Root, TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        Assert.True(code == 0, error);
        h.Worker.Handler = (s, _, _) => { File.WriteAllText(Path.Combine(s.Options.WorkingDirectory, "a.txt"), "a"); return LimitCut(); };
        h.Worker2.Handler = (s, _, _) => { File.WriteAllText(Path.Combine(s.Options.WorkingDirectory, "b.txt"), "b"); return MockSession.Reply("ok"); };
        var (_, _, token) = await h.OpenCoordinatorAsync();
        var t = await h.WaitForStateAsync(await DelegateAsync(h, token, "dev", "A", "write"), TaskState.Completed);
        var (a, b) = (Path.Combine(h.Root, "a.txt"), Path.Combine(h.Root, "b.txt"));
        Assert.Equal([a], (await h.Tasks.ListAttemptsAsync(t.Id))[0].ObservedChangedFiles);
        Assert.Equal([a, b], (await h.Tasks.GetLatestResultAsync(t.Id))!.ObservedChangedFiles);
    }

    [Fact]
    public async Task Limit_while_waiting_for_approval_requeues_and_drops_the_approval()
    {
        await using var h = await StartWithLimitedPrimaryAsync();
        h.Worker.Handler = AskThenLimit;
        var (_, _, token) = await h.OpenCoordinatorAsync();
        var t = await h.WaitForStateAsync(await DelegateAsync(h, token, "dev", "A", "write"), TaskState.Completed);
        Assert.Equal("mockw2", await ProviderOfAsync(h, t));
        Assert.Contains(await h.Tasks.ListTransitionsAsync(t.Id), x => (x.From, x.To) == (TaskState.WaitingForApproval, TaskState.Queued));
        var approval = Assert.Single(await h.Services.GetRequiredService<IApprovalStore>().ListAsync(false));
        Assert.Equal(ApprovalState.Stale, approval.State);

        static async IAsyncEnumerable<AgentEvent> AskThenLimit(MockSession s, string prompt, [EnumeratorCancellation] CancellationToken ct)
        {
            yield return new ApprovalRequested("req-1", PermissionCategory.Write, "Write", "write x", "{}");
            await foreach (var e in LimitCut()) yield return e;
        }
    }

    [Fact]
    public async Task Late_approval_answer_does_not_mark_a_requeued_task_as_running()
    {
        await using var h = await TestHost.StartAsync(); // no fallback: the cut task stays queued until the reset
        h.Worker.Handler = AskThenLimit;
        using var requeued = new ManualResetEventSlim();
        var ct = TestContext.Current.CancellationToken;
        var events = h.Services.GetRequiredService<OrchestrationEvents>();
        events.TaskChanged += t => { if (t is { State: TaskState.Queued, LimitRestarts: 1 }) requeued.Set(); };
        // Holds the answering call between the provider's acknowledgement and its change of the task state.
        events.ApprovalChanged += a => { if (a.State == ApprovalState.Allowed) requeued.Wait(TimeSpan.FromSeconds(15), ct); };
        var (_, _, token) = await h.OpenCoordinatorAsync();
        var id = await DelegateAsync(h, token, "dev", "A", "write");
        var approvals = h.Services.GetRequiredService<IApprovalStore>();
        await h.WaitForStateAsync(id, TaskState.WaitingForApproval);
        await h.Live.ResolveApprovalAsync(Assert.Single(await approvals.ListAsync(true)).Id, ApprovalDecision.Allow);
        Assert.True(requeued.IsSet);
        Assert.Equal("Provider at usage limit", (await WaitReasonAsync(h, id)).Label);
        Assert.Equal(TaskState.Queued, (await h.Tasks.GetTaskAsync(id))!.State);

        static async IAsyncEnumerable<AgentEvent> AskThenLimit(MockSession s, string prompt, [EnumeratorCancellation] CancellationToken ct)
        {
            var answer = s.Approvals["req-1"] = new TaskCompletionSource<ApprovalDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
            yield return new ApprovalRequested("req-1", PermissionCategory.Write, "Write", "write x", "{}");
            await answer.Task.WaitAsync(ct);
            await foreach (var e in LimitCut()) yield return e;
        }
    }

    /// <summary>Runs until the turn is asked to stop, then ends it with the limit error.</summary>
    private static async IAsyncEnumerable<AgentEvent> LimitCutOnceStopped(TaskCompletionSource started, [EnumeratorCancellation] CancellationToken ct, TurnOutcome outcome = TurnOutcome.Failed)
    {
        var stop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var reg = ct.Register(stop.SetResult);
        started.TrySetResult();
        await stop.Task;
        await foreach (var e in LimitCut(outcome)) yield return e;
    }

    [Fact]
    public async Task Cancel_wins_over_a_limit_cut()
    {
        await using var h = await StartWithLimitedPrimaryAsync();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Worker.Handler = (_, _, ct) => LimitCutOnceStopped(started, ct);
        var (_, _, token) = await h.OpenCoordinatorAsync();
        var id = await DelegateAsync(h, token, "dev", "A");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        await h.Scheduler.CancelAsync(id, "not needed");
        var t = await h.WaitForStateAsync(id, TaskState.Cancelled);
        Assert.Equal(("not needed", 0), (t.StateReason, t.LimitRestarts));
        await IdleAsync(h);
        Assert.Equal(0, h.Worker2.TurnCount);
        Assert.False(Assert.Single(await h.Tasks.ListAttemptsAsync(id)).LimitCut);
    }

    [Fact]
    public async Task User_interrupt_wins_over_a_limit_cut()
    {
        await using var h = await StartWithLimitedPrimaryAsync();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Worker.Handler = (_, _, ct) => LimitCutOnceStopped(started, ct);
        var (_, _, token) = await h.OpenCoordinatorAsync();
        var id = await DelegateAsync(h, token, "dev", "A", "write");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        await h.Scheduler.InterruptAsync(id);
        var t = await h.WaitForStateAsync(id, TaskState.Interrupted);
        Assert.Equal(0, t.LimitRestarts);
        await IdleAsync(h);
        Assert.Equal(0, h.Worker2.TurnCount);
    }

    [Fact]
    public async Task User_interrupt_while_the_cut_session_closes_is_not_lost()
    {
        await using var h = await StartWithLimitedPrimaryAsync();
        var delegated = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Worker.BeforeDispose = async () => await h.Scheduler.InterruptAsync(await delegated.Task);
        var (_, _, token) = await h.OpenCoordinatorAsync();
        var id = await DelegateAsync(h, token, "dev", "A", "write");
        delegated.SetResult(id);
        var t = await h.WaitForStateAsync(id, TaskState.Interrupted);
        Assert.Equal(("interrupted by the user", 0), (t.StateReason, t.LimitRestarts));
        var attempt = Assert.Single(await h.Tasks.ListAttemptsAsync(id));
        Assert.Equal((AttemptState.Interrupted, false), (attempt.State, attempt.LimitCut));
        Assert.Equal("interrupted", (await h.Tasks.GetLatestResultAsync(id))!.Status);
        await IdleAsync(h);
        Assert.Equal(0, h.Worker2.TurnCount);
        var ex = await Assert.ThrowsAsync<ToolException>(() => h.Scheduler.RetryAsync(id, null, userDecision: false));
        Assert.Equal("recovery_decision_required", ex.Code);
    }

    [Fact]
    public async Task Failure_while_closing_the_cut_session_does_not_stop_the_restart()
    {
        await using var h = await StartWithLimitedPrimaryAsync();
        h.Worker.Handler = AskThenBreakTheApprovalStore;
        var (_, _, token) = await h.OpenCoordinatorAsync();
        var t = await h.WaitForStateAsync(await DelegateAsync(h, token, "dev", "A", "write"), TaskState.Completed);
        Assert.Equal("mockw2", await ProviderOfAsync(h, t));
        Assert.True(Assert.Single(h.Worker.Sessions).Disposed); // otherwise its process would go on next to the restarted task

        async IAsyncEnumerable<AgentEvent> AskThenBreakTheApprovalStore(MockSession s, string prompt, [EnumeratorCancellation] CancellationToken ct)
        {
            yield return new ApprovalRequested("req-1", PermissionCategory.Write, "Write", "write x", "{}");
            // Closing the session marks the open approval stale, which fails from here on.
            await h.Services.GetRequiredService<Database>().WriteAsync((c, tx) =>
            {
                using var cmd = c.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "ALTER TABLE approvals RENAME TO approvals_gone;";
                cmd.ExecuteNonQuery();
            });
            await foreach (var e in LimitCut()) yield return e;
        }
    }

    /// <summary>Passes every call on to the real store and runs a hook just before a transition.</summary>
    public class TransitionHook : DispatchProxy
    {
        private ITaskStore _store = null!;
        private Action<TaskState> _before = null!;

        public static ITaskStore Wrap(ITaskStore store, Action<TaskState> before)
        {
            var proxy = Create<ITaskStore, TransitionHook>();
            ((TransitionHook)proxy)._store = store;
            ((TransitionHook)proxy)._before = before;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name == nameof(ITaskStore.TransitionAsync)) _before((TaskState)args![1]!);
            return method.Invoke(_store, args);
        }
    }

    [Fact]
    public async Task Cancel_that_overlaps_the_dispatch_stops_the_worker()
    {
        Action? beforeCancel = null;
        await using var h = await TestHost.StartAsync(services: s => s.AddSingleton<ITaskStore>(sp =>
            TransitionHook.Wrap(ActivatorUtilities.CreateInstance<TaskStore>(sp), to => { if (to == TaskState.Cancelled) Interlocked.Exchange(ref beforeCancel, null)?.Invoke(); })));
        var gate = new Gate(); h.Worker.Handler = gate.Handler;
        using var running = new ManualResetEventSlim();
        var ct = TestContext.Current.CancellationToken;
        var (_, wf, token) = await h.OpenCoordinatorAsync();
        await h.Scheduler.SetPausedAsync(true);
        var id = await DelegateAsync(h, token, "dev", "A");
        // The cancel has seen the task queued and not running; now the scheduler starts it before the cancel is written.
        beforeCancel = () =>
        {
            _ = Task.Run(async () => { await h.Scheduler.SetPausedAsync(false); await gate.Started("A"); running.Set(); }, ct);
            running.Wait(TimeSpan.FromSeconds(15), ct);
        };
        await Task.Run(() => h.Scheduler.CancelAsync(id, "not needed"), ct);
        Assert.True(running.IsSet);
        var t = await h.WaitForStateAsync(id, TaskState.Cancelled);
        Assert.Equal("not needed", t.StateReason);
        await IdleAsync(h);
        Assert.Contains("end:A", gate.Log);
        Assert.Single(await h.Tasks.ListAttemptsAsync(id));
        Assert.Single(await h.Tasks.ListDeliveriesAsync(wf.Id));
    }

    [Fact]
    public async Task Cancel_that_overlaps_the_release_of_a_dependent_task_is_not_undone()
    {
        Action? beforeQueued = null;
        await using var h = await TestHost.StartAsync(services: s => s.AddSingleton<ITaskStore>(sp =>
            TransitionHook.Wrap(ActivatorUtilities.CreateInstance<TaskStore>(sp), to => { if (to == TaskState.Queued) Interlocked.Exchange(ref beforeQueued, null)?.Invoke(); })));
        var gate = new Gate(); h.Worker.Handler = gate.Handler;
        var ct = TestContext.Current.CancellationToken;
        var (_, _, token) = await h.OpenCoordinatorAsync();
        var a = await DelegateAsync(h, token, "dev", "A");
        await gate.Started("A");
        var b = (await h.CallAsync(token, "delegate_task", T("dev", "B", "read", a)))["task_id"]!.GetValue<string>();
        Assert.Equal(TaskState.WaitingForDependency, (await h.Tasks.GetTaskAsync(b))!.State);
        // The dispatch pass has read the task as waiting; now it is cancelled before the pass writes Queued.
        var cancelled = false;
        beforeQueued = () => cancelled = Task.Run(() => h.Scheduler.CancelAsync(b, "not needed"), ct).Wait(TimeSpan.FromSeconds(15), ct);
        gate.Release("A");
        await h.WaitForStateAsync(b, TaskState.Cancelled);
        // A further task runs, so the refused transition has not stopped the scheduler, and by its end B would have been started.
        gate.Release("C"); gate.Release("B");
        await h.WaitForStateAsync(await DelegateAsync(h, token, "dev", "C"), TaskState.Completed);
        Assert.True(cancelled);
        Assert.Equal([TaskState.WaitingForDependency, TaskState.Cancelled], (await h.Tasks.ListTransitionsAsync(b)).Select(x => x.To));
        Assert.DoesNotContain("start:B", gate.Log);
        lock (h.Sink.Items) Assert.DoesNotContain(h.Sink.Items, i => i.Title == "Scheduler error");
    }

    /// <summary>Timers created through it fire only on request.</summary>
    private sealed class ManualTimers : TimeProvider
    {
        private readonly ConcurrentQueue<Action> _timers = new();
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _timers.Enqueue(() => callback(state));
            return base.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
        public void FireOnlyTimer() => Assert.Single(_timers)();
    }

    [Theory]
    [InlineData(TurnOutcome.Failed)]
    [InlineData(TurnOutcome.Interrupted)] // what the real mappers report for any end of a turn that was asked to stop
    public async Task Timeout_wins_over_a_limit_cut_and_raises_an_error(TurnOutcome outcome)
    {
        var timers = new ManualTimers();
        await using var h = await TestHost.StartAsync(services: s => s.AddSingleton<TimeProvider>(timers));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Worker.Handler = (_, _, ct) => LimitCutOnceStopped(started, ct, outcome);
        await SetAgentAsync(h, h.Agent("dev") with { Fallbacks = [new("mockw2")] });
        var (_, _, token) = await h.OpenCoordinatorAsync();
        var id = await DelegateAsync(h, token, "dev", "A");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        timers.FireOnlyTimer();
        var t = await h.WaitForStateAsync(id, TaskState.Failed);
        Assert.Equal(("task timeout of 120 minutes exceeded; the turn was interrupted", 0), (t.StateReason, t.LimitRestarts));
        lock (h.Sink.Items) Assert.Equal((NotificationSeverity.Error, "dev: Timeout", t.StateReason), Assert.Single(h.Sink.Items, i => i.Severity == NotificationSeverity.Error));
        await IdleAsync(h);
        Assert.Equal(0, h.Worker2.TurnCount);
    }

    [Fact]
    public async Task Timeout_without_a_limit_error_raises_no_error()
    {
        var timers = new ManualTimers();
        await using var h = await TestHost.StartAsync(services: s => s.AddSingleton<TimeProvider>(timers));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Worker.Handler = StatusThenWait;
        var (_, _, token) = await h.OpenCoordinatorAsync();
        var id = await DelegateAsync(h, token, "dev", "A");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
        timers.FireOnlyTimer();
        var t = await h.WaitForStateAsync(id, TaskState.Failed);
        Assert.Equal("task timeout of 120 minutes exceeded; the turn was interrupted", t.StateReason);
        await IdleAsync(h);
        lock (h.Sink.Items) Assert.DoesNotContain(h.Sink.Items, i => i.Severity == NotificationSeverity.Error);

        // The status alone blocks the provider but does not end the turn, and no error of the provider was held back.
        async IAsyncEnumerable<AgentEvent> StatusThenWait(MockSession s, string prompt, [EnumeratorCancellation] CancellationToken ct)
        {
            yield return new UsageLimitStatus("t", true, DateTimeOffset.UtcNow.AddHours(1), "");
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        }
    }

    [Fact]
    public async Task Task_that_lost_its_runner_can_still_be_cancelled()
    {
        await using var h = await TestHost.StartAsync();
        var (_, wf, _) = await h.OpenCoordinatorAsync();
        var now = DateTimeOffset.UtcNow;
        // Left like this when the end of an attempt could not be saved: running, but unknown to the scheduler.
        await h.Tasks.CreateTaskAsync(new TaskRecord { Id = "t1", WorkflowId = wf.Id, ProjectId = "proj", AgentId = "dev", Title = "x", Instructions = "y", WorkingDirectory = h.Root, Fingerprint = "f", State = TaskState.Running, CreatedAt = now, UpdatedAt = now });
        Assert.Equal(TaskState.Cancelled, (await h.Scheduler.CancelAsync("t1", "not needed")).State);
    }

    [Fact]
    public async Task Cancel_during_the_requeue_is_not_lost()
    {
        await using var h = await StartWithLimitedPrimaryAsync();
        using var cancelled = new ManualResetEventSlim();
        var ct = TestContext.Current.CancellationToken;
        // Raised once the task is back in the queue but before the scheduler may pick it up.
        h.Services.GetRequiredService<OrchestrationEvents>().TaskChanged += t =>
        {
            if (t is not { State: TaskState.Queued, LimitRestarts: 1 } || cancelled.IsSet) return;
            _ = Task.Run(async () => { await h.Scheduler.CancelAsync(t.Id, "not needed"); cancelled.Set(); }, ct);
            cancelled.Wait(TimeSpan.FromSeconds(15), ct);
        };
        var (_, wf, token) = await h.OpenCoordinatorAsync();
        var id = await DelegateAsync(h, token, "dev", "A");
        var t = await h.WaitForStateAsync(id, TaskState.Cancelled);
        Assert.Equal("not needed", t.StateReason);
        await IdleAsync(h);
        Assert.Equal(TaskState.Cancelled, (await h.Tasks.GetTaskAsync(id))!.State);
        Assert.Equal(0, h.Worker2.TurnCount);
        Assert.Single(await h.Tasks.ListDeliveriesAsync(wf.Id));
        Assert.Contains("cut off by a usage limit", (await h.Tasks.GetLatestResultAsync(id))!.Limitations);
    }

    [Fact]
    public async Task Task_waiting_for_the_reset_can_be_cancelled()
    {
        await using var h = await TestHost.StartAsync();
        Block(h, "mockw", TimeSpan.FromHours(1));
        var (_, _, token) = await h.OpenCoordinatorAsync();
        var id = await DelegateAsync(h, token, "dev", "A");
        await WaitReasonAsync(h, id);
        Assert.Equal(TaskState.Cancelled, (await h.Scheduler.CancelAsync(id, "not needed")).State);
        await TestHost.EventuallyAsync(() => Task.FromResult(h.Scheduler.WaitReason(id)), x => x == null, what: "pass after the cancellation");
        Assert.Equal(TaskState.Cancelled, (await h.Tasks.GetTaskAsync(id))!.State);
        Assert.Equal(0, h.Worker.TurnCount);
        Assert.Empty(h.Worker.Sessions);
    }

    [Fact]
    public async Task Cancelling_a_cut_task_that_waits_still_reports_its_changed_files()
    {
        await using var h = await TestHost.StartAsync();
        h.Worker.Handler = (_, _, _) => ChangeThenLimit();
        var (_, _, token) = await h.OpenCoordinatorAsync();
        var id = await DelegateAsync(h, token, "dev", "A", "write");
        await TestHost.EventuallyAsync(async () => (await h.Tasks.GetTaskAsync(id))!, t => t is { State: TaskState.Queued, LimitRestarts: 1 }, what: "requeued task");
        await IdleAsync(h);
        await h.Scheduler.CancelAsync(id, "not needed");
        var result = (await h.Tasks.GetLatestResultAsync(id))!;
        Assert.Equal("cancelled", result.Status);
        Assert.Equal(["cut.txt"], result.ObservedChangedFiles);
        Assert.Contains("cut off by a usage limit", result.Limitations);

        static async IAsyncEnumerable<AgentEvent> ChangeThenLimit()
        {
            yield return new FileOperationObserved("cut.txt", "edit");
            await foreach (var e in LimitCut()) yield return e;
        }
    }

    /// <summary>A write task whose first attempt a limit cut off after it changed a file, and whose second one was running when the application exited.</summary>
    private static async Task<TestHost> StartWithCrashedRestartAsync()
    {
        var h = await TestHost.StartAsync();
        var (_, wf, _) = await h.OpenCoordinatorAsync();
        var now = DateTimeOffset.UtcNow;
        await h.Tasks.CreateTaskAsync(new TaskRecord { Id = "t1", WorkflowId = wf.Id, ProjectId = "proj", AgentId = "dev", Title = "x", Instructions = "y", WorkingDirectory = h.Root, Fingerprint = "f", Intent = AccessIntent.Write, State = TaskState.Running, LimitRestarts = 1, CreatedAt = now, UpdatedAt = now });
        var cut = await h.Tasks.CreateAttemptAsync("t1");
        await h.Tasks.UpdateAttemptAsync(cut with { State = AttemptState.Failed, LimitCut = true, ObservedChangedFiles = ["cut.txt"], FinishedAt = now });
        await h.Tasks.CreateAttemptAsync("t1");
        Assert.Equal(1, await h.Scheduler.RecoverAsync());
        return h;
    }

    [Fact]
    public async Task Recovery_reports_the_files_of_cut_off_attempts()
    {
        await using var h = await StartWithCrashedRestartAsync();
        var result = (await h.Tasks.GetLatestResultAsync("t1"))!;
        Assert.Equal("interrupted", result.Status);
        Assert.Equal(["cut.txt"], result.ObservedChangedFiles);
    }

    [Fact]
    public async Task Marking_a_recovered_task_completed_reports_the_files_of_cut_off_attempts()
    {
        await using var h = await StartWithCrashedRestartAsync();
        await h.Scheduler.ResolveInterruptedAsync("t1", RecoveryDecision.MarkCompleted);
        var result = (await h.Tasks.GetLatestResultAsync("t1"))!;
        Assert.Equal("completed", result.Status);
        Assert.Equal(["cut.txt"], result.ObservedChangedFiles);
    }

    private sealed class CollectingLogs : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Lines { get; } = new();
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel)) Lines.Enqueue(formatter(state, exception));
        }
        public void Dispose() { }
    }

    [Fact]
    public async Task Skipped_entries_are_logged_only_when_they_change()
    {
        var logs = new CollectingLogs();
        await using var h = await TestHost.StartAsync(services: s => s.AddLogging(b => b.SetMinimumLevel(LogLevel.Warning).AddProvider(logs)));
        h.Worker2.Unenforceable.Add(Unenforceable);
        foreach (var agent in new[] { "dev", "dev2" }) await SetAgentAsync(h, h.Agent(agent) with { Fallbacks = [new("mockw2")] });
        Block(h, "mockw", TimeSpan.FromHours(1));
        var (_, _, token) = await h.OpenCoordinatorAsync();
        var a = await DelegateAsync(h, token, "dev", "A");
        await WaitReasonAsync(h, a);
        // The pass that gives B its reason has handled A, which is older, again.
        await WaitReasonAsync(h, await DelegateAsync(h, token, "dev2", "B"));
        Assert.Single(logs.Lines, l => l.Contains(a) && l.Contains("skipped"));
    }

    // ---------------------------------------------------------------- follow-up tasks

    private const string Message = "also check the tests";

    private static IAsyncEnumerable<AgentEvent> DidA() => MockSession.Reply("ok", """{"summary": "did A", "evidence": "saw A"}""");

    /// <summary>"dev" with this chain after mockw, and task "A" completed on the first usable provider.</summary>
    private static async Task<(TestHost Host, string Token, TaskRecord Source)> StartWithFinishedTaskAsync(bool primaryBlocked, params AgentFallback[] fallbacks)
    {
        var h = await TestHost.StartAsync();
        h.Worker.Handler = h.Worker2.Handler = (_, _, _) => DidA();
        await SetAgentAsync(h, h.Agent("dev") with { Fallbacks = fallbacks });
        if (primaryBlocked) Block(h, "mockw", TimeSpan.FromHours(1));
        var (_, _, token) = await h.OpenCoordinatorAsync();
        var source = await h.WaitForStateAsync(await DelegateAsync(h, token, "dev", "A"), TaskState.Completed);
        await IdleAsync(h);
        Assert.Equal(primaryBlocked ? "mockw2" : "mockw", await ProviderOfAsync(h, source));
        return (h, token, source);
    }

    private static void Unblock(TestHost h, string providerId)
    {
        var limits = h.Services.GetRequiredService<ProviderLimitTracker>();
        limits.Report(providerId, new UsageLimitStatus("t", false, null, ""));
        Assert.Null(limits.BlockedUntil(providerId));
    }

    private static async Task<string> FollowUpAsync(TestHost h, string token, TaskRecord source) =>
        (await h.CallAsync(token, "send_agent_message", new() { ["task_id"] = source.Id, ["message"] = Message }))["task_id"]!.GetValue<string>();

    private static void AssertHasSourceContext(string prompt)
    {
        foreach (var part in new[] { "continues", "\"A\"", "do A", "did A", "saw A", Message }) Assert.Contains(part, prompt);
        Assert.True(prompt.IndexOf("saw A", StringComparison.Ordinal) < prompt.IndexOf(Message, StringComparison.Ordinal), prompt);
    }

    [Fact]
    public async Task Follow_up_stays_on_the_sessions_provider_even_when_the_primary_is_free()
    {
        var (h, token, source) = await StartWithFinishedTaskAsync(primaryBlocked: true, new AgentFallback("mockw2", "mock-default", "low"));
        await using var _ = h;
        var conversation = (await h.Sessions.GetSessionAsync(source.WorkerSessionId!))!.ProviderSessionId;
        Unblock(h, "mockw");
        // The chain entry decides about model and effort, not what the session ran with before.
        await SetAgentAsync(h, h.Agent("dev") with { Fallbacks = [new("mockw2", "mock-default", "high")] });
        var t = await h.WaitForStateAsync(await FollowUpAsync(h, token, source), TaskState.Completed);
        Assert.Equal((source.Id, source.WorkerSessionId), (t.ContinuesTaskId, t.WorkerSessionId));
        Assert.Equal(0, h.Worker.TurnCount);
        var session = h.Worker2.Sessions.Last();
        Assert.NotNull(conversation);
        Assert.Equal((conversation, "high"), (session.Options.ResumeProviderSessionId, session.Options.Effort));
        var prompt = Assert.Single(session.Prompts);
        Assert.Equal(Prompts.WorkerTask(t, []), prompt);
        Assert.DoesNotContain("do A", prompt);
    }

    [Fact]
    public async Task Follow_up_on_a_blocked_session_provider_gets_a_fresh_session_with_the_source_context()
    {
        var (h, token, source) = await StartWithFinishedTaskAsync(primaryBlocked: false, new AgentFallback("mockw2"));
        await using var _ = h;
        Block(h, "mockw", TimeSpan.FromHours(1));
        var t = await h.WaitForStateAsync(await FollowUpAsync(h, token, source), TaskState.Completed);
        Assert.Equal("mockw2", await ProviderOfAsync(h, t));
        Assert.NotEqual(source.WorkerSessionId, t.WorkerSessionId);
        Assert.Equal(1, h.Worker.TurnCount);
        var session = Assert.Single(h.Worker2.Sessions);
        Assert.Null(session.Options.ResumeProviderSessionId);
        var prompt = Assert.Single(session.Prompts);
        AssertHasSourceContext(prompt);
        Assert.DoesNotContain("usage limit", prompt);
    }

    [Fact]
    public async Task Follow_up_prefers_its_session_provider_after_it_left_the_chain()
    {
        var (h, token, source) = await StartWithFinishedTaskAsync(primaryBlocked: true, new AgentFallback("mockw2", "mock-default", "high"));
        await using var _ = h;
        Unblock(h, "mockw");
        await SetAgentAsync(h, h.Agent("dev") with { Model = "primary-only", Effort = "primary-effort" });
        var t = await h.WaitForStateAsync(await FollowUpAsync(h, token, source), TaskState.Completed);
        Assert.Equal(source.WorkerSessionId, t.WorkerSessionId);
        Assert.Equal(0, h.Worker.TurnCount);
        var options = h.Worker2.Sessions.Last().Options;
        Assert.NotNull(options.ResumeProviderSessionId);
        Assert.Equal(("mock-default", "high"), (options.Model, options.Effort)); // as the session ran before
    }

    [Fact]
    public async Task Follow_up_cut_off_by_a_limit_keeps_the_source_context_on_restart()
    {
        var (h, token, source) = await StartWithFinishedTaskAsync(primaryBlocked: false, new AgentFallback("mockw2"));
        await using var _ = h;
        h.Worker.Handler = (_, _, _) => LimitCut();
        var t = await h.WaitForStateAsync(await FollowUpAsync(h, token, source), TaskState.Completed);
        Assert.Equal(1, t.LimitRestarts);
        Assert.Equal("mockw2", await ProviderOfAsync(h, t));
        Assert.DoesNotContain("do A", Assert.Single(h.Worker.Sessions.Last().Prompts)); // resumed its session
        var prompt = Assert.Single(Assert.Single(h.Worker2.Sessions).Prompts);
        AssertHasSourceContext(prompt);
        Assert.Contains("usage limit", prompt);
        Assert.Contains("partial changes", prompt);
    }

    [Fact]
    public async Task Follow_up_whose_fresh_session_never_started_gets_the_source_context_on_retry()
    {
        var (h, token, source) = await StartWithFinishedTaskAsync(primaryBlocked: false, new AgentFallback("mockw2"));
        await using var _ = h;
        Block(h, "mockw", TimeSpan.FromHours(1));
        h.Worker2.StartFailure = _ => new ProviderException(ProviderErrorKind.AuthenticationRequired, "not signed in");
        var id = await FollowUpAsync(h, token, source);
        await h.WaitForStateAsync(id, TaskState.Failed);
        await IdleAsync(h);
        h.Worker2.StartFailure = null;
        await h.Scheduler.RetryAsync(id, null, userDecision: true);
        await h.WaitForStateAsync(id, TaskState.Completed);
        // The task has a session record by now, but nothing was ever said in it.
        AssertHasSourceContext(Assert.Single(Assert.Single(h.Worker2.Sessions).Prompts));
    }

    [Fact]
    public async Task Follow_up_that_failed_in_its_fresh_session_gets_the_source_context_again_on_retry()
    {
        var (h, token, source) = await StartWithFinishedTaskAsync(primaryBlocked: false, new AgentFallback("mockw2"));
        await using var _ = h;
        Block(h, "mockw", TimeSpan.FromHours(1));
        h.Worker2.Handler = (_, _, _) => h.Worker2.TurnCount == 1 ? Fail() : DidA();
        var id = await FollowUpAsync(h, token, source);
        var failed = await h.WaitForStateAsync(id, TaskState.Failed);
        await IdleAsync(h);
        await h.Scheduler.RetryAsync(id, null, userDecision: true);
        var t = await h.WaitForStateAsync(id, TaskState.Completed);
        // The session has a provider ID, but that does not prove that its first prompt ever reached the model.
        Assert.Equal(failed.WorkerSessionId, t.WorkerSessionId);
        var sessions = h.Worker2.Sessions.ToArray();
        Assert.Equal(2, sessions.Length);
        Assert.NotNull(sessions[1].Options.ResumeProviderSessionId);
        Assert.All(sessions, s => AssertHasSourceContext(Assert.Single(s.Prompts)));

        static async IAsyncEnumerable<AgentEvent> Fail()
        {
            await Task.Yield();
            yield return new TurnCompleted(TurnOutcome.Failed, "", "broken");
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Follow_up_leaves_a_session_provider_that_cannot_enforce_the_policy(bool stillInChain)
    {
        var (h, token, source) = await StartWithFinishedTaskAsync(primaryBlocked: true, new AgentFallback("mockw2"));
        await using var _ = h;
        Unblock(h, "mockw");
        if (!stillInChain) await SetAgentAsync(h, h.Agent("dev"));
        h.Worker2.Unenforceable.Add(Unenforceable);
        var t = await h.WaitForStateAsync(await FollowUpAsync(h, token, source), TaskState.Completed, TaskState.Failed);
        Assert.Equal((TaskState.Completed, null), (t.State, t.StateReason));
        Assert.Equal("mockw", await ProviderOfAsync(h, t));
        Assert.NotEqual(source.WorkerSessionId, t.WorkerSessionId);
        Assert.Equal(1, h.Worker2.TurnCount); // the source task only
        var session = Assert.Single(h.Worker.Sessions);
        Assert.Null(session.Options.ResumeProviderSessionId);
        AssertHasSourceContext(Assert.Single(session.Prompts));
    }

    [Fact]
    public void Source_context_is_clipped()
    {
        static TaskRecord Task(string id, string instructions) => new() { Id = id, WorkflowId = "w", ProjectId = "p", AgentId = "dev", Title = id, Instructions = instructions, WorkingDirectory = "d", Fingerprint = "f" };
        var result = new TaskResult { TaskId = "t0", AttemptId = "a", Status = "completed", Summary = new string('s', 4001), Evidence = new string('e', 4002) };
        var prompt = Prompts.WorkerTask(Task("t1", new string('m', 5000)), [], continues: (Task("t0", new string('i', 4003)), result));
        Assert.Contains(new string('s', 4000) + "… [truncated, 1 more", prompt);
        Assert.Contains(new string('e', 4000) + "… [truncated, 2 more", prompt);
        Assert.Contains(new string('i', 4000) + "… [truncated, 3 more", prompt);
        Assert.Contains(new string('m', 5000), prompt); // the message itself is never shortened
    }
}
