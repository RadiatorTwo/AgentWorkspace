using AgentWorkspace.Core.Abstractions;
using AgentWorkspace.Core.Tasks;
using Microsoft.Data.Sqlite;

namespace AgentWorkspace.Persistence;

public sealed class TaskStore(Database db, IClock clock) : ITaskStore
{
    // ---- workflows ----
    private static WorkflowRecord MapWf(SqliteDataReader r) => new()
    {
        Id = r.S("id"), ProjectId = r.S("project_id"), CoordinatorSessionId = r.S("coordinator_session_id"), TeamId = r.S("team_id"), State = r.En<WorkflowState>("state"),
        CompletionSummary = r.Str("completion_summary"), StopReason = r.Str("stop_reason"), Budget = Json.From<WorkflowBudget>(r.S("budget_json")),
        ContinuationCount = r.I("continuation_count"), NonProgressCount = r.I("non_progress_count"), CreatedAt = r.T("created_at"), UpdatedAt = r.T("updated_at"),
    };

    public Task CreateWorkflowAsync(WorkflowRecord w) => db.WriteAsync((c, tx) =>
    {
        c.Exec(tx, """
            INSERT INTO workflows(id,project_id,coordinator_session_id,team_id,state,completion_summary,stop_reason,budget_json,continuation_count,non_progress_count,created_at,updated_at)
            VALUES ($id,$p,$s,$t,$st,$cs,$sr,$b,$cc,$np,$c,$u);
            """, ("$id", w.Id), ("$p", w.ProjectId), ("$s", w.CoordinatorSessionId), ("$t", w.TeamId), ("$st", w.State.ToString()), ("$cs", w.CompletionSummary), ("$sr", w.StopReason),
            ("$b", Json.To(w.Budget)), ("$cc", w.ContinuationCount), ("$np", w.NonProgressCount), ("$c", w.CreatedAt.Ticks()), ("$u", w.UpdatedAt.Ticks()));
    });

    public Task<WorkflowRecord?> GetWorkflowAsync(string id) => db.ReadAsync(c => c.Query(null, "SELECT * FROM workflows WHERE id=$id;", MapWf, ("$id", id)).FirstOrDefault());

    public Task<WorkflowRecord?> GetActiveWorkflowForSessionAsync(string sid) => db.ReadAsync(c =>
        c.Query(null, "SELECT * FROM workflows WHERE coordinator_session_id=$s AND state NOT IN ('Completed','Stopped') ORDER BY created_at DESC LIMIT 1;", MapWf, ("$s", sid)).FirstOrDefault());

    public Task<IReadOnlyList<WorkflowRecord>> ListOpenWorkflowsAsync() => db.ReadAsync<IReadOnlyList<WorkflowRecord>>(c =>
        c.Query(null, "SELECT * FROM workflows WHERE state NOT IN ('Completed','Stopped') ORDER BY created_at;", MapWf));

    public Task<IReadOnlyList<WorkflowRecord>> ListWorkflowsAsync(string projectId) => db.ReadAsync<IReadOnlyList<WorkflowRecord>>(c =>
        c.Query(null, "SELECT * FROM workflows WHERE project_id=$p ORDER BY created_at;", MapWf, ("$p", projectId)));

    public Task UpdateWorkflowAsync(WorkflowRecord w) => db.WriteAsync((c, tx) =>
    {
        c.Exec(tx, "UPDATE workflows SET state=$st, completion_summary=$cs, stop_reason=$sr, budget_json=$b, continuation_count=$cc, non_progress_count=$np, updated_at=$u WHERE id=$id;",
            ("$st", w.State.ToString()), ("$cs", w.CompletionSummary), ("$sr", w.StopReason), ("$b", Json.To(w.Budget)), ("$cc", w.ContinuationCount), ("$np", w.NonProgressCount), ("$u", clock.UtcNow.Ticks()), ("$id", w.Id));
    });

    // ---- tasks ----
    private static TaskRecord MapTask(SqliteDataReader r, IReadOnlyList<string> deps) => new()
    {
        Id = r.S("id"), WorkflowId = r.S("workflow_id"), ProjectId = r.S("project_id"), AgentId = r.S("agent_id"), Title = r.S("title"), Instructions = r.S("instructions"),
        WorkingDirectory = r.S("working_directory"), State = r.En<TaskState>("state"), Priority = r.I("priority"), Intent = r.En<AccessIntent>("intent"),
        RequiresStableSnapshot = r.B("requires_stable_snapshot"), IsReview = r.B("is_review"), ReviewOfTaskId = r.Str("review_of_task_id"),
        FileScope = Json.From<List<string>>(r.S("file_scope_json")), CompletionCriteria = r.S("completion_criteria"), IdempotencyKey = r.Str("idempotency_key"),
        Fingerprint = r.S("fingerprint"), DependsOn = deps, WorkerSessionId = r.Str("worker_session_id"), StateReason = r.Str("state_reason"), AttemptCount = r.I("attempt_count"),
        LimitRestarts = r.I("limit_restarts"), ContinuesTaskId = r.Str("continues_task_id"), Exclusive = r.B("exclusive"),
        CreatedAt = r.T("created_at"), UpdatedAt = r.T("updated_at"), StartedAt = r.NT("started_at"), FinishedAt = r.NT("finished_at"),
    };

    private static List<TaskRecord> QueryTasks(SqliteConnection c, SqliteTransaction? tx, string where, params (string, object?)[] ps)
    {
        var deps = c.Query(tx, $"SELECT d.task_id, d.depends_on_task_id FROM task_dependencies d JOIN tasks t ON t.id=d.task_id WHERE {where};", r => (r.GetString(0), r.GetString(1)), ps).ToLookup(x => x.Item1, x => x.Item2);
        return c.Query(tx, $"SELECT t.* FROM tasks t WHERE {where} ORDER BY t.created_at, t.rowid;", r => MapTask(r, deps[r.S("id")].ToList()), ps);
    }

    public Task<(TaskRecord Task, bool Duplicate)> CreateTaskAsync(TaskRecord task) => db.WriteAsync((c, tx) => CreateCore(c, tx, task));

    private (TaskRecord, bool) CreateCore(SqliteConnection c, SqliteTransaction tx, TaskRecord t)
    {
        if (t.IdempotencyKey != null)
        {
            var byKey = QueryTasks(c, tx, "t.workflow_id=$w AND t.idempotency_key=$k", ("$w", t.WorkflowId), ("$k", t.IdempotencyKey)).FirstOrDefault();
            if (byKey != null) return (byKey, true);
        }
        var active = QueryTasks(c, tx, "t.workflow_id=$w AND t.fingerprint=$f AND t.state NOT IN ('Completed','Failed','Cancelled','Interrupted')", ("$w", t.WorkflowId), ("$f", t.Fingerprint)).FirstOrDefault();
        if (active != null) return (active, true);
        foreach (var d in t.DependsOn)
        {
            var ok = c.Scalar(tx, "SELECT 1 FROM tasks WHERE id=$d AND workflow_id=$w;", ("$d", d), ("$w", t.WorkflowId));
            if (ok == null) throw new InvalidOperationException($"Dependency {d} does not exist in this workflow.");
        }
        c.Exec(tx, """
            INSERT INTO tasks(id,workflow_id,project_id,agent_id,title,instructions,working_directory,state,priority,intent,requires_stable_snapshot,is_review,review_of_task_id,
                file_scope_json,completion_criteria,idempotency_key,fingerprint,worker_session_id,state_reason,attempt_count,created_at,updated_at,started_at,finished_at,limit_restarts,continues_task_id,exclusive)
            VALUES ($id,$w,$p,$a,$ti,$in,$wd,$st,$pr,$it,$rs,$ir,$ro,$fs,$cc,$ik,$fp,$ws,$sr,$ac,$c,$u,NULL,NULL,$lr,$ct,$ex);
            """, ("$id", t.Id), ("$w", t.WorkflowId), ("$p", t.ProjectId), ("$a", t.AgentId), ("$ti", t.Title), ("$in", t.Instructions), ("$wd", t.WorkingDirectory), ("$st", t.State.ToString()),
            ("$pr", t.Priority), ("$it", t.Intent.ToString()), ("$rs", t.RequiresStableSnapshot ? 1 : 0), ("$ir", t.IsReview ? 1 : 0), ("$ro", t.ReviewOfTaskId), ("$fs", Json.To(t.FileScope)),
            ("$cc", t.CompletionCriteria), ("$ik", t.IdempotencyKey), ("$fp", t.Fingerprint), ("$ws", t.WorkerSessionId), ("$sr", t.StateReason), ("$ac", t.AttemptCount), ("$c", t.CreatedAt.Ticks()), ("$u", t.UpdatedAt.Ticks()), ("$lr", t.LimitRestarts), ("$ct", t.ContinuesTaskId), ("$ex", t.Exclusive ? 1 : 0));
        foreach (var d in t.DependsOn.Distinct())
            c.Exec(tx, "INSERT INTO task_dependencies(task_id, depends_on_task_id) VALUES ($t,$d);", ("$t", t.Id), ("$d", d));
        return (t, false);
    }

    public Task<TaskRecord?> GetTaskAsync(string id) => db.ReadAsync(c => QueryTasks(c, null, "t.id=$id", ("$id", id)).FirstOrDefault());
    public Task<IReadOnlyList<TaskRecord>> ListTasksAsync(string workflowId) => db.ReadAsync<IReadOnlyList<TaskRecord>>(c => QueryTasks(c, null, "t.workflow_id=$w", ("$w", workflowId)));

    public Task<IReadOnlyList<TaskRecord>> ListTasksInStatesAsync(params TaskState[] states) => db.ReadAsync<IReadOnlyList<TaskRecord>>(c =>
        QueryTasks(c, null, "t.state IN (" + string.Join(",", states.Select(s => $"'{s}'")) + ")"));

    public Task<TaskRecord> TransitionAsync(string taskId, TaskState to, string? reason = null, Func<TaskRecord, TaskRecord>? mutate = null, IReadOnlyCollection<TaskState>? expectedFrom = null) => db.WriteAsync((c, tx) =>
    {
        var t = QueryTasks(c, tx, "t.id=$id", ("$id", taskId)).FirstOrDefault() ?? throw new KeyNotFoundException($"Task {taskId} not found.");
        if (!TaskStateMachine.CanTransition(t.State, to) || expectedFrom?.Contains(t.State) == false) throw new IllegalTransitionException(taskId, t.State, to);
        var now = clock.UtcNow;
        var from = t.State;
        var n = t with { State = to, StateReason = reason, UpdatedAt = now };
        if (to == TaskState.Running && from is not (TaskState.WaitingForApproval or TaskState.WaitingForInput)) n = n with { StartedAt = now, FinishedAt = null };
        if (TaskStateMachine.IsTerminal(to)) n = n with { FinishedAt = now };
        if (mutate != null) n = mutate(n) with { State = to };
        c.Exec(tx, "UPDATE tasks SET state=$st, state_reason=$sr, worker_session_id=$ws, attempt_count=$ac, limit_restarts=$lr, updated_at=$u, started_at=$sa, finished_at=$fa, instructions=$ins WHERE id=$id;",
            ("$ins", n.Instructions), ("$st", n.State.ToString()), ("$sr", n.StateReason), ("$ws", n.WorkerSessionId), ("$ac", n.AttemptCount), ("$lr", n.LimitRestarts), ("$u", n.UpdatedAt.Ticks()), ("$sa", n.StartedAt.Ticks()), ("$fa", n.FinishedAt.Ticks()), ("$id", taskId));
        c.Exec(tx, "INSERT INTO task_transitions(task_id, from_state, to_state, reason, at) VALUES ($t,$f,$to,$r,$at);", ("$t", taskId), ("$f", from.ToString()), ("$to", to.ToString()), ("$r", reason), ("$at", now.Ticks()));
        return n;
    });

    public Task<IReadOnlyList<TaskTransition>> ListTransitionsAsync(string taskId) => db.ReadAsync<IReadOnlyList<TaskTransition>>(c =>
        c.Query(null, "SELECT * FROM task_transitions WHERE task_id=$t ORDER BY id;", r => new TaskTransition(r.S("task_id"), r.En<TaskState>("from_state"), r.En<TaskState>("to_state"), r.Str("reason"), r.T("at")), ("$t", taskId)));

    // ---- attempts ----
    private static TaskAttempt MapAttempt(SqliteDataReader r) => new()
    {
        Id = r.S("id"), TaskId = r.S("task_id"), Number = r.I("number"), State = r.En<AttemptState>("state"), LocalSessionId = r.Str("local_session_id"),
        ProviderSessionId = r.Str("provider_session_id"), ProcessId = r.NI("process_id"), ProcessStartTime = r.NT("process_start_time"), Error = r.Str("error"),
        LimitCut = r.B("limit_cut"), ObservedChangedFiles = Json.From<List<string>>(r.S("observed_json")),
        StartedAt = r.T("started_at"), FinishedAt = r.NT("finished_at"),
    };

    public Task<TaskAttempt> CreateAttemptAsync(string taskId) => db.WriteAsync((c, tx) =>
    {
        var number = Convert.ToInt32(c.Scalar(tx, "SELECT COALESCE(MAX(number),0)+1 FROM task_attempts WHERE task_id=$t;", ("$t", taskId)));
        var a = new TaskAttempt { Id = AgentWorkspace.Core.Domain.Ids.New("att"), TaskId = taskId, Number = number, State = AttemptState.Starting, StartedAt = clock.UtcNow };
        c.Exec(tx, "INSERT INTO task_attempts(id, task_id, number, state, started_at) VALUES ($id,$t,$n,$s,$at);", ("$id", a.Id), ("$t", taskId), ("$n", number), ("$s", a.State.ToString()), ("$at", a.StartedAt.Ticks()));
        c.Exec(tx, "UPDATE tasks SET attempt_count=$n WHERE id=$t;", ("$n", number), ("$t", taskId));
        return a;
    });

    public Task UpdateAttemptAsync(TaskAttempt a) => db.WriteAsync((c, tx) =>
    {
        c.Exec(tx, "UPDATE task_attempts SET state=$s, local_session_id=$ls, provider_session_id=$ps, process_id=$pid, process_start_time=$pst, error=$e, finished_at=$f, limit_cut=$lc, observed_json=$o WHERE id=$id;",
            ("$s", a.State.ToString()), ("$ls", a.LocalSessionId), ("$ps", a.ProviderSessionId), ("$pid", a.ProcessId), ("$pst", a.ProcessStartTime.Ticks()), ("$e", a.Error), ("$f", a.FinishedAt.Ticks()), ("$lc", a.LimitCut ? 1 : 0), ("$o", Json.To(a.ObservedChangedFiles)), ("$id", a.Id));
    });

    public Task<IReadOnlyList<TaskAttempt>> ListAttemptsAsync(string taskId) => db.ReadAsync<IReadOnlyList<TaskAttempt>>(c => c.Query(null, "SELECT * FROM task_attempts WHERE task_id=$t ORDER BY number;", MapAttempt, ("$t", taskId)));
    public Task<IReadOnlyList<TaskAttempt>> ListUnfinishedAttemptsAsync() => db.ReadAsync<IReadOnlyList<TaskAttempt>>(c => c.Query(null, "SELECT * FROM task_attempts WHERE state IN ('Starting','Running') ORDER BY started_at;", MapAttempt));

    // ---- results & deliveries ----
    public Task SaveResultAsync(TaskResult result, string workflowId) => db.WriteAsync((c, tx) =>
    {
        var inserted = c.Exec(tx, "INSERT OR IGNORE INTO task_results(attempt_id, task_id, status, json, created_at) VALUES ($a,$t,$s,$j,$c);",
            ("$a", result.AttemptId), ("$t", result.TaskId), ("$s", result.Status), ("$j", Json.To(result)), ("$c", result.CreatedAt.Ticks()));
        if (inserted == 0) return; // duplicate result event for the same attempt: no second delivery
        c.Exec(tx, "INSERT OR IGNORE INTO deliveries(id, workflow_id, task_id, attempt_id, state, created_at) VALUES ($id,$w,$t,$a,'Pending',$c);",
            ("$id", AgentWorkspace.Core.Domain.Ids.New("dlv")), ("$w", workflowId), ("$t", result.TaskId), ("$a", result.AttemptId), ("$c", result.CreatedAt.Ticks()));
    });

    public Task<TaskResult?> GetLatestResultAsync(string taskId) => db.ReadAsync(c =>
        c.Query(null, "SELECT json FROM task_results WHERE task_id=$t ORDER BY created_at DESC, rowid DESC LIMIT 1;", r => Json.From<TaskResult>(r.GetString(0)), ("$t", taskId)).FirstOrDefault());

    private static DeliveryRecord MapDelivery(SqliteDataReader r) => new()
    {
        Id = r.S("id"), WorkflowId = r.S("workflow_id"), TaskId = r.S("task_id"), AttemptId = r.S("attempt_id"), State = r.En<DeliveryState>("state"), Channel = r.Str("channel"),
        CreatedAt = r.T("created_at"), DeliveredAt = r.NT("delivered_at"),
    };

    public Task<IReadOnlyList<DeliveryRecord>> ListDeliveriesAsync(string workflowId, params DeliveryState[] states) => db.ReadAsync<IReadOnlyList<DeliveryRecord>>(c =>
        c.Query(null, "SELECT * FROM deliveries WHERE workflow_id=$w" + (states.Length > 0 ? " AND state IN (" + string.Join(",", states.Select(s => $"'{s}'")) + ")" : "") + " ORDER BY created_at, rowid;", MapDelivery, ("$w", workflowId)));

    public Task<bool> SetDeliveryStateAsync(string deliveryId, DeliveryState from, DeliveryState to, string? channel) => db.WriteAsync((c, tx) =>
        c.Exec(tx, "UPDATE deliveries SET state=$to, channel=COALESCE($ch, channel), delivered_at=CASE WHEN $to='Delivered' THEN $now ELSE delivered_at END WHERE id=$id AND state=$from;",
            ("$to", to.ToString()), ("$ch", channel), ("$now", clock.UtcNow.Ticks()), ("$id", deliveryId), ("$from", from.ToString())) > 0);

    public Task<int> MarkDeliveringAsAmbiguousAsync() => db.WriteAsync((c, tx) => c.Exec(tx, "UPDATE deliveries SET state='Ambiguous' WHERE state='Delivering';"));

    // ---- user input ----
    private static UserInputRequest MapInput(SqliteDataReader r) => new()
    {
        Id = r.S("id"), WorkflowId = r.S("workflow_id"), Question = r.S("question"), Options = Json.From<List<string>>(r.S("options_json")), State = r.En<UserInputState>("state"),
        Answer = r.Str("answer"), Delivered = r.B("delivered"), CreatedAt = r.T("created_at"),
    };

    public Task SaveUserInputAsync(UserInputRequest q) => db.WriteAsync((c, tx) =>
    {
        c.Exec(tx, """
            INSERT INTO user_inputs(id, workflow_id, question, options_json, state, answer, delivered, created_at) VALUES ($id,$w,$q,$o,$s,$a,$d,$c)
            ON CONFLICT(id) DO UPDATE SET state=$s, answer=$a, delivered=$d;
            """, ("$id", q.Id), ("$w", q.WorkflowId), ("$q", q.Question), ("$o", Json.To(q.Options)), ("$s", q.State.ToString()), ("$a", q.Answer), ("$d", q.Delivered ? 1 : 0), ("$c", q.CreatedAt.Ticks()));
    });

    public Task<UserInputRequest?> GetUserInputAsync(string id) => db.ReadAsync(c => c.Query(null, "SELECT * FROM user_inputs WHERE id=$id;", MapInput, ("$id", id)).FirstOrDefault());
    public Task<IReadOnlyList<UserInputRequest>> ListUserInputsAsync(string workflowId) => db.ReadAsync<IReadOnlyList<UserInputRequest>>(c => c.Query(null, "SELECT * FROM user_inputs WHERE workflow_id=$w ORDER BY created_at;", MapInput, ("$w", workflowId)));
    public Task<IReadOnlyList<UserInputRequest>> ListPendingUserInputsAsync() => db.ReadAsync<IReadOnlyList<UserInputRequest>>(c => c.Query(null, "SELECT * FROM user_inputs WHERE state='Pending' ORDER BY created_at;", MapInput));
}
