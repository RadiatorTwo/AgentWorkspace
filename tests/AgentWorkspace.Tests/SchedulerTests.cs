using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using AgentWorkspace.Core.Domain;
using AgentWorkspace.Core.Permissions;
using AgentWorkspace.Core.Providers;
using AgentWorkspace.Core.Tasks;
using AgentWorkspace.Mcp;
using AgentWorkspace.Orchestration;
using AgentWorkspace.Tests.Support;
using Microsoft.Extensions.DependencyInjection;

namespace AgentWorkspace.Tests;

/// <summary>Deterministic scheduler tests with MOCK providers, real SQLite and the real loopback MCP server.</summary>
public class SchedulerTests
{
    internal static JsonObject T(string agent, string title, string intent = "read", params string[] deps)
    {
        var o = new JsonObject { ["agent_id"] = agent, ["title"] = title, ["instructions"] = "do " + title, ["intent"] = intent };
        if (deps.Length > 0) o["depends_on"] = new JsonArray(deps.Select(d => (JsonNode)d).ToArray());
        return o;
    }

    /// <summary>Worker handler that records start/end order and blocks until released.</summary>
    internal sealed class Gate
    {
        public ConcurrentQueue<string> Log { get; } = new();
        public ConcurrentDictionary<string, TaskCompletionSource> Releases { get; } = new();
        public int Concurrent, MaxConcurrent;
        public bool AutoRelease;

        public MockProvider.TurnHandler Handler => Run;
        private async IAsyncEnumerable<AgentEvent> Run(MockSession s, string prompt, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            var title = prompt.Split('\n').First(l => l.StartsWith("Title: "))[7..].Trim();
            Log.Enqueue("start:" + title);
            var c = Interlocked.Increment(ref Concurrent);
            int cur; while (c > (cur = Volatile.Read(ref MaxConcurrent)) && Interlocked.CompareExchange(ref MaxConcurrent, c, cur) != cur) { }
            try
            {
                var tcs = Releases.GetOrAdd(title, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
                if (AutoRelease) await Task.Delay(15, ct); else await tcs.Task.WaitAsync(ct);
            }
            finally { Interlocked.Decrement(ref Concurrent); Log.Enqueue("end:" + title); }
            yield return new TurnCompleted(TurnOutcome.Completed, $"done {title}\n```json\n{{\"summary\":\"did {title}\",\"changed_files\":[],\"verification\":[]}}\n```", null);
        }

        public void Release(string title) => Releases.GetOrAdd(title, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
        public Task Started(string title) => TestHost.EventuallyAsync(() => Task.FromResult(Log.Contains("start:" + title)), x => x, what: "start of " + title);
    }

    [Fact]
    public async Task Dependencies_are_ordered_and_results_reach_dependents()
    {
        await using var h = await TestHost.StartAsync();
        var gate = new Gate(); h.Worker.Handler = gate.Handler;
        var (_, wf, token) = await h.OpenCoordinatorAsync();
        var batch = await h.CallAsync(token, "delegate_batch", new JsonObject { ["tasks"] = new JsonArray(
            Key(T("dev", "A"), "a"), Key(T("dev2", "B", "read", "a"), "b"), Key(T("qa", "C", "read", "b"), "c")) });
        Assert.False(batch["__isError"]!.GetValue<bool>(), batch.ToJsonString());
        var ids = batch["tasks"]!.AsArray().ToDictionary(x => x!["key"]!.GetValue<string>(), x => x!["task_id"]!.GetValue<string>());
        await gate.Started("A");
        Assert.Equal(TaskState.WaitingForDependency, (await h.Tasks.GetTaskAsync(ids["b"]))!.State);
        Assert.DoesNotContain("start:B", gate.Log);
        gate.Release("A");
        await gate.Started("B");
        Assert.DoesNotContain("start:C", gate.Log);
        gate.Release("B"); gate.Release("C");
        await h.WaitForStateAsync(ids["c"], TaskState.Completed);
        Assert.Equal(["start:A", "end:A", "start:B", "end:B", "start:C", "end:C"], gate.Log.ToArray());
        // The dependent's prompt contained the prerequisite's result.
        Assert.Contains(h.Worker.Sessions, s => s.Prompts.Any(p => p.Contains("Title: B") && p.Contains("did A")));
    }

    private static JsonObject Key(JsonObject o, string key) { o["key"] = key; return o; }

    [Fact]
    public async Task Dependency_cycle_in_batch_is_rejected_and_nothing_is_created()
    {
        await using var h = await TestHost.StartAsync();
        var (_, wf, token) = await h.OpenCoordinatorAsync();
        var r = await h.CallAsync(token, "delegate_batch", new JsonObject { ["tasks"] = new JsonArray(
            Key(T("dev", "A", "read", "c"), "a"), Key(T("dev", "B", "read", "a"), "b"), Key(T("dev", "C", "read", "b"), "c")) });
        Assert.True(r["__isError"]!.GetValue<bool>());
        Assert.Equal("dependency_cycle", r["error"]!["code"]!.GetValue<string>());
        Assert.Empty(await h.Tasks.ListTasksAsync(wf.Id));
        var self = await h.CallAsync(token, "delegate_batch", new JsonObject { ["tasks"] = new JsonArray(Key(T("dev", "S", "read", "s"), "s")) });
        Assert.Equal("dependency_cycle", self["error"]!["code"]!.GetValue<string>());
        Assert.Null(DependencyGraph.FindCycle(new Dictionary<string, IReadOnlyList<string>> { ["a"] = [], ["b"] = ["a"] }, "c", ["a", "b"]));
    }

    [Fact]
    public async Task Read_tasks_run_in_parallel()
    {
        await using var h = await TestHost.StartAsync();
        var gate = new Gate(); h.Worker.Handler = gate.Handler;
        var (_, _, token) = await h.OpenCoordinatorAsync();
        await h.CallAsync(token, "delegate_batch", new JsonObject { ["tasks"] = new JsonArray(T("dev", "R1"), T("dev2", "R2"), T("qa", "R3")) });
        await gate.Started("R1"); await gate.Started("R2"); await gate.Started("R3");
        Assert.Equal(3, gate.Concurrent);
        foreach (var t in new[] { "R1", "R2", "R3" }) gate.Release(t);
    }

    [Fact]
    public async Task Writers_on_shared_roots_never_overlap_even_across_projects()
    {
        await using var h = await TestHost.StartAsync();
        var gate = new Gate(); h.Worker.Handler = gate.Handler;
        var shared = TestHost.NewDir("recomp_kit");
        var p1 = await h.AddProjectAsync("game1", TestHost.NewDir("game1"), shared);
        var p2 = await h.AddProjectAsync("game2", TestHost.NewDir("game2"), shared);
        var (_, wf1, t1) = await h.OpenCoordinatorAsync(p1);
        var (_, wf2, t2) = await h.OpenCoordinatorAsync(p2);
        var a = (await h.CallAsync(t1, "delegate_task", T("dev", "W1", "write")))["task_id"]!.GetValue<string>();
        var b = (await h.CallAsync(t2, "delegate_task", T("dev2", "W2", "write")))["task_id"]!.GetValue<string>();
        // A stable-snapshot review must also wait for the writer; a plain reader may run.
        var plain = (await h.CallAsync(t2, "delegate_task", T("qa", "R", "read")))["task_id"]!.GetValue<string>();
        await gate.Started("W1"); await gate.Started("R");
        await Task.Delay(300);
        Assert.Equal(TaskState.Queued, (await h.Tasks.GetTaskAsync(b))!.State);
        Assert.DoesNotContain("start:W2", gate.Log);
        gate.Release("W1");
        await gate.Started("W2");
        gate.Release("W2"); gate.Release("R");
        await h.WaitForStateAsync(b, TaskState.Completed);
        var log = gate.Log.ToList();
        Assert.True(log.IndexOf("end:W1") < log.IndexOf("start:W2"), string.Join(",", log));
    }

    [Fact]
    public async Task Queued_tasks_say_what_they_wait_for()
    {
        await using var h = await TestHost.StartAsync();
        var gate = new Gate(); h.Worker.Handler = gate.Handler;
        var (_, _, token) = await h.OpenCoordinatorAsync();
        var changed = new ConcurrentQueue<string>();
        h.Services.GetRequiredService<OrchestrationEvents>().TaskChanged += t => { if (t.State == TaskState.Queued) changed.Enqueue(t.Id); };

        var w = (await h.CallAsync(token, "delegate_task", T("dev", "W", "write")))["task_id"]!.GetValue<string>();
        await gate.Started("W"); gate.Release("W");
        await h.WaitForStateAsync(w, TaskState.Completed);

        // A second writer is running when the review of the finished task is requested: the review is queued, not dependency-blocked.
        var w2 = (await h.CallAsync(token, "delegate_task", T("dev2", "W2", "write")))["task_id"]!.GetValue<string>();
        await gate.Started("W2");
        var rid = (await h.CallAsync(token, "request_review", new JsonObject { ["task_id"] = w, ["reviewer_agent_id"] = "qa" }))["task_id"]!.GetValue<string>();
        var wait = await TestHost.EventuallyAsync(() => Task.FromResult(h.Scheduler.WaitReason(rid)), x => x != null, what: "wait reason of the review");
        Assert.Equal(TaskState.Queued, (await h.Tasks.GetTaskAsync(rid))!.State);
        Assert.Equal("Waiting for writer", wait!.Label);
        Assert.Contains("\"W2\"", wait.Detail);
        Assert.Contains(rid, changed); // the UI is told when the reason appears

        // A third writer waits for the running writer too.
        var w3 = (await h.CallAsync(token, "delegate_task", T("dev", "W3", "write")))["task_id"]!.GetValue<string>();
        var wait3 = await TestHost.EventuallyAsync(() => Task.FromResult(h.Scheduler.WaitReason(w3)), x => x != null, what: "wait reason of W3");
        Assert.Equal("Waiting for writer", wait3!.Label);
        Assert.Contains("\"W2\"", wait3.Detail);

        await h.Scheduler.SetPausedAsync(true);
        await TestHost.EventuallyAsync(() => Task.FromResult(h.Scheduler.WaitReason(rid)), x => x?.Label == "Scheduler paused", what: "paused reason");
        await h.Scheduler.SetPausedAsync(false);

        gate.Release("W2"); gate.Release("W3"); gate.Release("Review: W");
        await h.WaitForStateAsync(rid, TaskState.Completed);
        await h.WaitForStateAsync(w3, TaskState.Completed);
        Assert.Null(h.Scheduler.WaitReason(rid));
        Assert.Null(h.Scheduler.WaitReason(w3));
    }

    [Fact]
    public async Task Review_waits_for_writer_and_blocks_new_writers_while_running()
    {
        await using var h = await TestHost.StartAsync();
        var gate = new Gate(); h.Worker.Handler = gate.Handler;
        var (_, _, token) = await h.OpenCoordinatorAsync();
        var w = (await h.CallAsync(token, "delegate_task", T("dev", "W", "write")))["task_id"]!.GetValue<string>();
        await gate.Started("W");
        var review = await h.CallAsync(token, "request_review", new JsonObject { ["task_id"] = w, ["reviewer_agent_id"] = "qa" });
        Assert.False(review["__isError"]!.GetValue<bool>(), review.ToJsonString());
        var rid = review["task_id"]!.GetValue<string>();
        Assert.Equal(TaskState.WaitingForDependency, (await h.Tasks.GetTaskAsync(rid))!.State);
        gate.Release("W");
        await gate.Started("Review: W");
        var w2 = (await h.CallAsync(token, "delegate_task", T("dev2", "W2", "write")))["task_id"]!.GetValue<string>();
        await Task.Delay(300);
        Assert.Equal(TaskState.Queued, (await h.Tasks.GetTaskAsync(w2))!.State);
        // The workflow cannot complete while the review is pending.
        var complete = await h.CallAsync(token, "complete_workflow", new JsonObject { ["summary"] = "done" });
        Assert.Equal("workflow_not_complete", complete["error"]!["code"]!.GetValue<string>());
        Assert.Contains(complete["error"]!["details"]!.AsArray(), d => d!["kind"]!.GetValue<string>() == "pending_review");
        // Reviewer must be independent.
        var same = await h.CallAsync(token, "request_review", new JsonObject { ["task_id"] = w, ["reviewer_agent_id"] = "dev" });
        Assert.Equal("review_not_independent", same["error"]!["code"]!.GetValue<string>());
        gate.Release("Review: W"); gate.Release("W2");
        await h.WaitForStateAsync(w2, TaskState.Completed);
    }

    [Fact]
    public async Task Cancellation_interrupts_the_running_task_and_propagates_to_dependents()
    {
        await using var h = await TestHost.StartAsync();
        var gate = new Gate(); h.Worker.Handler = gate.Handler;
        var (_, wf, token) = await h.OpenCoordinatorAsync();
        var batch = await h.CallAsync(token, "delegate_batch", new JsonObject { ["tasks"] = new JsonArray(Key(T("dev", "A", "write"), "a"), Key(T("dev2", "B", "read", "a"), "b"), Key(T("qa", "C", "read", "b"), "c")) });
        var ids = batch["tasks"]!.AsArray().ToDictionary(x => x!["key"]!.GetValue<string>(), x => x!["task_id"]!.GetValue<string>());
        await gate.Started("A");
        var cancel = await h.CallAsync(token, "cancel_task", new JsonObject { ["task_id"] = ids["a"], ["reason"] = "not needed" });
        Assert.False(cancel["__isError"]!.GetValue<bool>());
        var a = await h.WaitForStateAsync(ids["a"], TaskState.Cancelled);
        Assert.Contains("not needed", a.StateReason);
        await h.WaitForStateAsync(ids["b"], TaskState.Cancelled);
        await h.WaitForStateAsync(ids["c"], TaskState.Cancelled);
        Assert.DoesNotContain("start:B", gate.Log);
        Assert.Equal(0, h.Scheduler.RunningCount);
        // Every cancelled task produced exactly one result/delivery so the coordinator is informed.
        // The state turns Cancelled before the result is saved, so the last delivery may still be on its way.
        await TestHost.EventuallyAsync(async () => (await h.Tasks.ListDeliveriesAsync(wf.Id)).Count, n => n >= 3, what: "deliveries of the cancelled tasks");
        await Task.Delay(100);
        Assert.Equal(3, (await h.Tasks.ListDeliveriesAsync(wf.Id)).Count);
    }

    [Fact]
    public async Task Coordinator_waiting_does_not_deadlock_with_a_single_worker_slot()
    {
        await using var h = await TestHost.StartAsync(o => { o.GlobalConcurrency = 1; o.PerProviderConcurrency = 1; o.MaxWaitSeconds = 20; });
        var gate = new Gate { AutoRelease = true }; h.Worker.Handler = gate.Handler;
        // The coordinator turn delegates and then blocks in wait_for_tasks: it must not occupy the only worker slot.
        h.Coordinator.Handler = CoordinatorWaits;
        var session = await h.Engine.CreateSessionAsync(h.Project, h.CoordinatorAgent, SessionKind.Coordinator);
        h.Engine.SendUserMessage(session.Id, "go");
        var wf = await TestHost.EventuallyAsync(async () => await h.Tasks.GetActiveWorkflowForSessionAsync(session.Id) ?? (await h.Tasks.ListOpenWorkflowsAsync()).FirstOrDefault(), w => w != null);
        await TestHost.EventuallyAsync(async () => (await h.Tasks.GetWorkflowAsync(wf!.Id))!, w => w.State == WorkflowState.Completed, 20000, "workflow completion");
        Assert.Equal(3, (await h.Tasks.ListTasksAsync(wf!.Id)).Count(t => t.State == TaskState.Completed));
        Assert.Equal(1, gate.MaxConcurrent);

        static async IAsyncEnumerable<AgentEvent> CoordinatorWaits(MockSession s, string prompt, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            var b = await s.CallToolAsync("delegate_batch", new JsonObject { ["tasks"] = new JsonArray(T("dev", "A"), T("dev", "B"), T("dev2", "C")) }, ct);
            var ids = new JsonArray(b["tasks"]!.AsArray().Select(x => (JsonNode)x!["task_id"]!.GetValue<string>()).ToArray());
            var w = await s.CallToolAsync("wait_for_tasks", new JsonObject { ["task_ids"] = ids, ["mode"] = "all" }, ct);
            Assert.Empty(w["pending"]!.AsArray());
            var c = await s.CallToolAsync("complete_workflow", new JsonObject { ["summary"] = "all done" }, ct);
            Assert.False(c["__isError"]!.GetValue<bool>(), c.ToJsonString());
            yield return new TurnCompleted(TurnOutcome.Completed, "done", null);
        }
    }

    [Fact]
    public async Task Concurrency_limits_per_agent_and_provider_are_respected()
    {
        await using var h = await TestHost.StartAsync(o => { o.PerProviderConcurrency = 2; o.GlobalConcurrency = 8; });
        var gate = new Gate(); h.Worker.Handler = gate.Handler;
        await Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<AgentWorkspace.Core.Abstractions.IAgentStore>(h.Services).UpsertAgentAsync(h.Agent("dev", maxConcurrency: 1));
        var (_, _, token) = await h.OpenCoordinatorAsync();
        await h.CallAsync(token, "delegate_batch", new JsonObject { ["tasks"] = new JsonArray(T("dev", "D1"), T("dev", "D2"), T("dev2", "E1"), T("dev2", "E2"), T("qa", "Q1")) });
        await gate.Started("D1");
        await Task.Delay(400);
        Assert.Equal(2, gate.Concurrent);            // provider limit
        Assert.DoesNotContain("start:D2", gate.Log);  // agent limit of 1
        foreach (var t in new[] { "D1", "D2", "E1", "E2", "Q1" }) gate.Release(t);
        await TestHost.EventuallyAsync(() => Task.FromResult(gate.Log.Count(l => l.StartsWith("end:"))), n => n == 5);
        Assert.Equal(2, gate.MaxConcurrent);
    }

    [Fact]
    public async Task Pause_stops_dispatch_without_touching_running_work()
    {
        await using var h = await TestHost.StartAsync();
        var gate = new Gate(); h.Worker.Handler = gate.Handler;
        var (_, _, token) = await h.OpenCoordinatorAsync();
        var a = (await h.CallAsync(token, "delegate_task", T("dev", "A")))["task_id"]!.GetValue<string>();
        await gate.Started("A");
        await h.Scheduler.SetPausedAsync(true);
        var b = (await h.CallAsync(token, "delegate_task", T("dev2", "B")))["task_id"]!.GetValue<string>();
        gate.Release("A");
        await h.WaitForStateAsync(a, TaskState.Completed);   // running work finished normally
        await Task.Delay(300);
        Assert.Equal(TaskState.Queued, (await h.Tasks.GetTaskAsync(b))!.State);
        await h.Scheduler.SetPausedAsync(false);
        await gate.Started("B"); gate.Release("B");
        await h.WaitForStateAsync(b, TaskState.Completed);
    }

    [Fact]
    public async Task Only_a_held_task_can_be_released()
    {
        await using var h = await TestHost.StartAsync();
        var gate = new Gate(); h.Worker.Handler = gate.Handler;
        var (_, _, token) = await h.OpenCoordinatorAsync();
        var a = (await h.CallAsync(token, "delegate_task", T("dev", "A")))["task_id"]!.GetValue<string>();
        await gate.Started("A");
        // A stale UI may still offer "Release" for a task that runs by now: requeueing it would dispatch it a second time.
        var ex = await Assert.ThrowsAsync<ToolException>(() => h.Scheduler.ReleaseAsync(a));
        Assert.Equal("invalid_state", ex.Code);
        Assert.Equal(TaskState.Running, (await h.Tasks.GetTaskAsync(a))!.State);
        gate.Release("A");
        await h.WaitForStateAsync(a, TaskState.Completed);

        await h.Scheduler.SetPausedAsync(true);
        var b = (await h.CallAsync(token, "delegate_task", T("dev", "B")))["task_id"]!.GetValue<string>();
        await h.Scheduler.HoldAsync(b);
        Assert.Equal(TaskState.Queued, (await h.Scheduler.ReleaseAsync(b)).State);
    }
}
