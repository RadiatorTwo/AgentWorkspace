using AgentWorkspace.Core.Abstractions;
using AgentWorkspace.Core.Domain;
using AgentWorkspace.Core.Permissions;
using AgentWorkspace.Core.Providers;
using AgentWorkspace.Core.Tasks;
using AgentWorkspace.Orchestration;
using AgentWorkspace.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using static AgentWorkspace.Tests.SchedulerTests;

namespace AgentWorkspace.Tests;

/// <summary>Which provider entry of an agent's chain a task is dispatched to, and what happens when none is usable.</summary>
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

    private static async Task<string> DelegateAsync(TestHost h, string token, string agent, string title) =>
        (await h.CallAsync(token, "delegate_task", T(agent, title)))["task_id"]!.GetValue<string>();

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
    public async Task Unknown_only_provider_fails_the_task_with_its_reason()
    {
        await using var h = await TestHost.StartAsync();
        await SetAgentAsync(h, h.Agent("dev", provider: "nope"));
        var (_, wf, token) = await h.OpenCoordinatorAsync();
        var t = await h.WaitForStateAsync(await DelegateAsync(h, token, "dev", "A"), TaskState.Failed);
        Assert.Contains("nope", t.StateReason);
        Assert.Null(t.WorkerSessionId); // decided at dispatch, no session was attempted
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
    public void FormatUntil_includes_the_day_when_not_today()
    {
        static DateTimeOffset Local(int day, int hour, int minute) => new(new DateTime(2026, 6, day, hour, minute, 0, DateTimeKind.Local));
        var now = Local(6, 22, 0); // a Saturday
        Assert.Equal("Mon 14:30", FallbackSelector.FormatUntil(Local(8, 14, 30), now));
        Assert.Equal("23:05", FallbackSelector.FormatUntil(Local(6, 23, 5), now));
        // "Today" is the local day, whatever offset the times come with.
        Assert.Equal("23:05", FallbackSelector.FormatUntil(Local(6, 23, 5).ToUniversalTime(), now.ToOffset(TimeSpan.FromHours(14))));
        Assert.Equal("Sun 00:10", FallbackSelector.FormatUntil(Local(7, 0, 10).ToUniversalTime(), now));
    }
}
