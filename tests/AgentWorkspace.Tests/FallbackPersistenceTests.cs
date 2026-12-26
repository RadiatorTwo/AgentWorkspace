using AgentWorkspace.Core.Abstractions;
using AgentWorkspace.Core.Domain;
using AgentWorkspace.Core.Tasks;
using AgentWorkspace.Persistence;
using AgentWorkspace.Tests.Support;
using Microsoft.Extensions.DependencyInjection;

namespace AgentWorkspace.Tests;

/// <summary>Persistence of the fallback chain and the limit-restart fields, against real SQLite.</summary>
public class FallbackPersistenceTests
{
    private static async Task<TaskRecord> NewRunningTaskAsync(TestHost h)
    {
        var (_, wf, _) = await h.OpenCoordinatorAsync();
        var now = DateTimeOffset.UtcNow;
        await h.Tasks.CreateTaskAsync(new TaskRecord { Id = "t1", WorkflowId = wf.Id, ProjectId = "proj", AgentId = "dev", Title = "x", Instructions = "y", WorkingDirectory = h.Root, Fingerprint = "f", WorkerSessionId = "s1", ContinuesTaskId = "t0", CreatedAt = now, UpdatedAt = now });
        await h.Tasks.TransitionAsync("t1", TaskState.Queued);
        return await h.Tasks.TransitionAsync("t1", TaskState.Running);
    }

    [Fact]
    public async Task Agent_fallbacks_round_trip_in_order()
    {
        await using var h = await TestHost.StartAsync();
        var agents = h.Services.GetRequiredService<IAgentStore>();
        await agents.UpsertAgentAsync(h.Agent("fb"));
        await agents.UpsertAgentAsync(h.Agent("fb") with { Fallbacks = [new("mockw2", "m", "high"), new("mockw")] });
        Assert.Equal([new AgentFallback("mockw2", "m", "high"), new AgentFallback("mockw", "", "")], (await agents.GetAgentAsync("fb"))!.Fallbacks);
    }

    [Fact]
    public async Task Agent_row_written_without_fallbacks_column_reads_as_empty_list()
    {
        await using var h = await TestHost.StartAsync();
        await h.Services.GetRequiredService<Database>().WriteAsync((c, tx) =>
        {
            using var cmd = c.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO agents(id,name,provider_id,role_type,permissions_json) SELECT 'old','old',provider_id,role_type,permissions_json FROM agents WHERE id='dev';";
            cmd.ExecuteNonQuery();
        });
        Assert.Empty((await h.Services.GetRequiredService<IAgentStore>().GetAgentAsync("old"))!.Fallbacks);
    }

    [Fact]
    public async Task Attempt_limit_cut_and_observed_files_round_trip()
    {
        await using var h = await TestHost.StartAsync();
        await NewRunningTaskAsync(h);
        var a = await h.Tasks.CreateAttemptAsync("t1");
        var fresh = Assert.Single(await h.Tasks.ListAttemptsAsync("t1"));
        Assert.False(fresh.LimitCut);
        Assert.Empty(fresh.ObservedChangedFiles);
        await h.Tasks.UpdateAttemptAsync(a with { LimitCut = true, ObservedChangedFiles = ["a.cs", "b.cs"] });
        var stored = Assert.Single(await h.Tasks.ListAttemptsAsync("t1"));
        Assert.True(stored.LimitCut);
        Assert.Equal(["a.cs", "b.cs"], stored.ObservedChangedFiles);
    }

    [Fact]
    public async Task Transition_persists_limit_restarts_and_cleared_session()
    {
        await using var h = await TestHost.StartAsync();
        await NewRunningTaskAsync(h);
        await h.Tasks.CreateAttemptAsync("t1");
        await h.Tasks.CreateAttemptAsync("t1");
        await h.Tasks.CreateAttemptAsync("t1");
        await h.Tasks.TransitionAsync("t1", TaskState.Queued, "r", x => x with { LimitRestarts = 2, WorkerSessionId = null });
        var t = (await h.Tasks.GetTaskAsync("t1"))!;
        Assert.Equal(2, t.LimitRestarts);
        Assert.Null(t.WorkerSessionId);
        Assert.Equal(3, t.AttemptCount);
        Assert.Equal(1, t.CountedAttempts);
        Assert.Equal("t0", t.ContinuesTaskId);
    }

    [Fact]
    public async Task Transition_with_expected_states_is_refused_from_any_other_state()
    {
        await using var h = await TestHost.StartAsync();
        await NewRunningTaskAsync(h);
        // Running -> Queued is legal in general; the caller that saw the task Paused must still not requeue it.
        var before = (await h.Tasks.ListTransitionsAsync("t1")).Count;
        var ex = await Assert.ThrowsAsync<IllegalTransitionException>(() => h.Tasks.TransitionAsync("t1", TaskState.Queued, expectedFrom: [TaskState.Paused]));
        Assert.Equal((TaskState.Running, TaskState.Queued), (ex.From, ex.To));
        Assert.Equal(TaskState.Running, (await h.Tasks.GetTaskAsync("t1"))!.State);
        Assert.Equal(before, (await h.Tasks.ListTransitionsAsync("t1")).Count);
        // An expected state does not make an illegal transition legal.
        await Assert.ThrowsAsync<IllegalTransitionException>(() => h.Tasks.TransitionAsync("t1", TaskState.Paused, expectedFrom: [TaskState.Running]));
        Assert.Equal(TaskState.Queued, (await h.Tasks.TransitionAsync("t1", TaskState.Queued, expectedFrom: [TaskState.Paused, TaskState.Running])).State);
    }
}
