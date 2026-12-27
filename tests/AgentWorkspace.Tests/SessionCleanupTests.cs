using AgentWorkspace.Core.Abstractions;
using AgentWorkspace.Core.Domain;
using AgentWorkspace.Core.Permissions;
using AgentWorkspace.Core.Tasks;
using AgentWorkspace.Orchestration;
using AgentWorkspace.Tests.Support;
using Microsoft.Extensions.DependencyInjection;

namespace AgentWorkspace.Tests;

/// <summary>Deleting session history, against real SQLite.</summary>
public class SessionCleanupTests
{
    private static SessionCleanup Cleanup(TestHost h) => h.Services.GetRequiredService<SessionCleanup>();

    private static async Task<AgentSessionRecord> AddSessionAsync(TestHost h, string id, SessionKind kind, string? parent = null, DateTimeOffset? at = null)
    {
        var t = at ?? DateTimeOffset.UtcNow;
        var s = new AgentSessionRecord { Id = id, ProjectId = h.Project.Id, AgentId = "dev", ProviderId = "mockw", Kind = kind, Title = id, ParentSessionId = parent, CreatedAt = t, UpdatedAt = t };
        await h.Sessions.UpsertSessionAsync(s);
        return s;
    }

    /// <summary>A coordinator with an open workflow and one task whose worker session is "w1".</summary>
    private static async Task<(AgentSessionRecord Coordinator, WorkflowRecord Workflow)> CoordinatorWithWorkerAsync(TestHost h, bool finished)
    {
        var (coordinator, wf, _) = await h.OpenCoordinatorAsync();
        await AddSessionAsync(h, "w1", SessionKind.Worker, coordinator.Id);
        var now = DateTimeOffset.UtcNow;
        await h.Tasks.CreateTaskAsync(new TaskRecord { Id = "t1", WorkflowId = wf.Id, ProjectId = "proj", AgentId = "dev", Title = "x", Instructions = "y", WorkingDirectory = h.Root, Fingerprint = "f", WorkerSessionId = "w1", CreatedAt = now, UpdatedAt = now });
        await h.Tasks.TransitionAsync("t1", TaskState.Queued);
        await h.Tasks.TransitionAsync("t1", TaskState.Running);
        if (finished) await h.Tasks.TransitionAsync("t1", TaskState.Completed);
        return (coordinator, wf);
    }

    [Fact]
    public async Task Deleting_a_coordinator_removes_its_workflow_tasks_workers_and_history_and_nothing_else()
    {
        await using var h = await TestHost.StartAsync();
        var (coordinator, wf) = await CoordinatorWithWorkerAsync(h, finished: true);
        await AddSessionAsync(h, "other", SessionKind.Direct);
        var approvals = h.Services.GetRequiredService<IApprovalStore>();
        foreach (var sid in new[] { coordinator.Id, "w1", "other" })
        {
            await h.Sessions.AppendMessageAsync(new ChatMessage { Id = "m-" + sid, SessionId = sid, Text = "hi", CreatedAt = DateTimeOffset.UtcNow });
            h.Sessions.AppendEvent(sid, null, "x", "{}");
            await approvals.SaveAsync(new ApprovalRequest { Id = "a-" + sid, SessionId = sid, ToolName = "t", ProviderRequestId = "r", CreatedAt = DateTimeOffset.UtcNow });
        }
        await TestHost.EventuallyAsync(() => h.Sessions.ListEventsAsync("other"), e => e.Count == 1);

        var result = await Cleanup(h).DeleteAsync(coordinator.Id);

        Assert.Equal(SessionDeleteOutcome.Deleted, result.Outcome);
        Assert.Equal(new[] { coordinator.Id, "w1" }.Order(), result.DeletedIds.Order());
        Assert.Equal("other", Assert.Single(await h.Sessions.ListSessionsAsync(h.Project.Id)).Id);
        Assert.Null(await h.Tasks.GetWorkflowAsync(wf.Id));
        Assert.Null(await h.Tasks.GetTaskAsync("t1"));
        foreach (var sid in new[] { coordinator.Id, "w1" })
        {
            Assert.Empty(await h.Sessions.ListMessagesAsync(sid));
            Assert.Empty(await h.Sessions.ListEventsAsync(sid));
        }
        Assert.Single(await h.Sessions.ListMessagesAsync("other"));
        Assert.Single(await h.Sessions.ListEventsAsync("other"));
        Assert.Equal("a-other", Assert.Single(await approvals.ListAsync(pendingOnly: false)).Id);
    }

    [Fact]
    public async Task A_coordinator_with_an_unfinished_task_is_refused_and_left_whole()
    {
        await using var h = await TestHost.StartAsync();
        var (coordinator, wf) = await CoordinatorWithWorkerAsync(h, finished: false);

        var result = await Cleanup(h).DeleteAsync(coordinator.Id);

        Assert.Equal(SessionDeleteOutcome.UnfinishedTasks, result.Outcome);
        Assert.Empty(result.DeletedIds);
        Assert.Equal(2, (await h.Sessions.ListSessionsAsync(h.Project.Id)).Count);
        Assert.NotNull(await h.Tasks.GetWorkflowAsync(wf.Id));
        Assert.NotNull(await h.Tasks.GetTaskAsync("t1"));
    }

    [Fact]
    public async Task A_worker_session_goes_alone_only_once_its_task_is_finished()
    {
        await using var h = await TestHost.StartAsync();
        var (coordinator, _) = await CoordinatorWithWorkerAsync(h, finished: false);

        Assert.Equal(SessionDeleteOutcome.UnfinishedTasks, (await Cleanup(h).DeleteAsync("w1")).Outcome);
        Assert.NotNull(await h.Sessions.GetSessionAsync("w1"));

        await h.Tasks.TransitionAsync("t1", TaskState.Completed);
        var result = await Cleanup(h).DeleteAsync("w1");

        Assert.Equal(["w1"], result.DeletedIds);
        Assert.NotNull(await h.Sessions.GetSessionAsync(coordinator.Id));
        Assert.Null((await h.Tasks.GetTaskAsync("t1"))!.WorkerSessionId);
    }

    [Fact]
    public async Task An_unknown_session_is_reported_as_not_found()
    {
        await using var h = await TestHost.StartAsync();
        Assert.Equal(SessionDeleteOutcome.NotFound, (await Cleanup(h).DeleteAsync("nope")).Outcome);
    }

    [Fact]
    public async Task The_sweep_deletes_old_trees_and_keeps_new_protected_and_unfinished_ones()
    {
        await using var h = await TestHost.StartAsync();
        var now = DateTimeOffset.UtcNow;
        var old = now.AddDays(-40);
        await AddSessionAsync(h, "old-direct", SessionKind.Direct, at: old);
        await AddSessionAsync(h, "old-open-tab", SessionKind.Direct, at: old);
        await AddSessionAsync(h, "new-direct", SessionKind.Direct, at: now);
        // An old coordinator whose worker was used recently stays as a whole.
        await AddSessionAsync(h, "old-coord", SessionKind.Coordinator, at: old);
        await AddSessionAsync(h, "new-worker", SessionKind.Worker, parent: "old-coord", at: now);
        // An old coordinator with an old worker goes as a whole.
        await AddSessionAsync(h, "gone-coord", SessionKind.Coordinator, at: old);
        await AddSessionAsync(h, "gone-worker", SessionKind.Worker, parent: "gone-coord", at: old);
        // An old coordinator with a task that never finished stays; an abandoned workflow without open tasks does not protect "gone-coord".
        await AddSessionAsync(h, "busy-coord", SessionKind.Coordinator, at: old);
        foreach (var (wfId, sid) in new[] { ("wf-open", "busy-coord"), ("wf-idle", "gone-coord") })
            await h.Tasks.CreateWorkflowAsync(new WorkflowRecord { Id = wfId, ProjectId = h.Project.Id, CoordinatorSessionId = sid, TeamId = "team", CreatedAt = old, UpdatedAt = old });
        await h.Tasks.CreateTaskAsync(new TaskRecord { Id = "t-open", WorkflowId = "wf-open", ProjectId = "proj", AgentId = "dev", Title = "x", Instructions = "y", WorkingDirectory = h.Root, Fingerprint = "f", CreatedAt = old, UpdatedAt = old });

        var result = await Cleanup(h).DeleteOlderThanAsync(h.Project.Id, now.AddDays(-30), keep: id => id == "old-open-tab");

        Assert.Equal(new[] { "gone-coord", "gone-worker", "old-direct" }, result.DeletedIds.Order());
        Assert.Equal(3, result.Kept); // old-open-tab, old-coord, busy-coord
        Assert.Equal(new[] { "busy-coord", "new-direct", "new-worker", "old-coord", "old-open-tab" }, (await h.Sessions.ListSessionsAsync(h.Project.Id)).Select(s => s.Id).Order());
    }
}
