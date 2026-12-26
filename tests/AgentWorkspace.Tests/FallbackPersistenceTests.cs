using AgentWorkspace.Core.Abstractions;
using AgentWorkspace.Core.Domain;
using AgentWorkspace.Core.Permissions;
using AgentWorkspace.Core.Tasks;
using AgentWorkspace.Orchestration;
using AgentWorkspace.Persistence;
using AgentWorkspace.Tests.Support;
using Microsoft.Data.Sqlite;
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

    [Theory]
    [InlineData("null", 0)]
    [InlineData("not json", 0)]
    [InlineData("{}", 0)]
    [InlineData("[null]", 0)]
    [InlineData("[{\"model\":\"m\"},{\"provider_id\":\"mockw2\",\"model\":null,\"effort\":null}]", 1)]
    public async Task Broken_stored_fallbacks_read_as_a_usable_list(string stored, int count)
    {
        await using var h = await TestHost.StartAsync();
        await h.Services.GetRequiredService<Database>().WriteAsync((c, tx) =>
        {
            using var cmd = c.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE agents SET fallbacks_json=$f WHERE id='dev';";
            cmd.Parameters.AddWithValue("$f", stored);
            cmd.ExecuteNonQuery();
        });
        var fallbacks = (await h.Services.GetRequiredService<IAgentStore>().GetAgentAsync("dev"))!.Fallbacks;
        Assert.Equal(count, fallbacks.Count);
        Assert.All(fallbacks, f => Assert.Equal(new AgentFallback("mockw2"), f));
    }

    [Theory]
    [InlineData("null", 0)]
    [InlineData("[null]", 0)]
    [InlineData("[{\"model\":\"m\"},{\"provider_id\":\"\"}]", 0)]
    [InlineData("[null,{\"provider_id\":\"mockw2\",\"model\":null,\"effort\":null}]", 1)]
    public void Import_normalizes_malformed_fallbacks(string fallbacks, int count)
    {
        var agent = new AgentDefinition { Id = "a", Name = "a", ProviderId = "mockw", RoleType = AgentRoleType.Worker, Permissions = PermissionPolicy.Writer };
        var json = RolesExchange.Export([agent], []).Replace("\"fallbacks\": []", "\"fallbacks\": " + fallbacks);
        Assert.Contains(fallbacks, json);
        var imported = RolesExchange.Import(json, ["mockw", "mockw2"], keepIds: false);
        Assert.Empty(imported.Errors);
        var list = Assert.Single(imported.Agents).Fallbacks;
        Assert.Equal(count, list.Count);
        Assert.All(list, f => Assert.Equal(new AgentFallback("mockw2"), f));
    }

    [Fact]
    public async Task Migrating_a_version_1_database_keeps_its_rows()
    {
        var path = Path.Combine(TestHost.NewDir("migrate"), "aw.db");
        using (var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
        {
            c.Open();
            Migrations.Apply(c, upTo: 1);
            using var cmd = c.CreateCommand();
            cmd.CommandText = """
                INSERT INTO projects(id,name,primary_directory,created_at,last_opened_at) VALUES ('p','p','d',1,1);
                INSERT INTO workflows(id,project_id,coordinator_session_id,team_id,state,budget_json,created_at,updated_at) VALUES ('w','p','s','team','Active','{}',1,1);
                INSERT INTO agents(id,name,provider_id,role_type,permissions_json) VALUES ('a','a','codex','Worker','{}');
                INSERT INTO tasks(id,workflow_id,project_id,agent_id,title,instructions,working_directory,state,intent,fingerprint,created_at,updated_at)
                    VALUES ('t','w','p','a','x','y','d','Failed','Write','f',1,1);
                INSERT INTO task_attempts(id,task_id,number,state,started_at) VALUES ('att','t',1,'Failed',1);
                """;
            cmd.ExecuteNonQuery();
        }
        await using var db = new Database(path);
        await db.InitializeAsync();
        Assert.Empty((await new AgentStore(db).GetAgentAsync("a"))!.Fallbacks);
        var tasks = new TaskStore(db, new SystemClock());
        var t = (await tasks.GetTaskAsync("t"))!;
        Assert.Equal((0, null), (t.LimitRestarts, t.ContinuesTaskId));
        var attempt = Assert.Single(await tasks.ListAttemptsAsync("t"));
        Assert.False(attempt.LimitCut);
        Assert.Empty(attempt.ObservedChangedFiles);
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
