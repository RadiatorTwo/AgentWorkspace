using System.Text.Json;
using System.Text.Json.Nodes;
using AgentWorkspace.Core.Abstractions;
using AgentWorkspace.Core.Domain;
using AgentWorkspace.Core.Permissions;
using AgentWorkspace.Core.Tasks;
using AgentWorkspace.Infrastructure;
using AgentWorkspace.Mcp;

namespace AgentWorkspace.Orchestration;

/// <summary>
/// Implements the coordinator tools. Every call is authorized against the token scope: only tasks of the caller's
/// own workflow, agents of the project's team and directories of the project are reachable.
/// </summary>
public sealed class OrchestratorToolHandler(ITaskStore store, IAgentStore agents, IProjectStore projects, ISessionStore sessions, TaskScheduler scheduler,
    Lazy<WorkflowEngine> engine, OrchestrationEvents events, OrchestrationOptions options, IClock clock) : IMcpToolHandler
{
    private sealed record Ctx(McpScope Scope, WorkflowRecord Workflow, Project Project, IReadOnlyList<AgentDefinition> Team, AgentDefinition Caller);

    public async Task<McpToolResult> CallAsync(McpScope scope, string tool, JsonElement args, CancellationToken ct)
    {
        var ctx = await LoadAsync(scope).ConfigureAwait(false);
        return tool switch
        {
            "list_agents" => await ListAgentsAsync(ctx).ConfigureAwait(false),
            "get_agent_status" => await AgentStatusAsync(ctx, Req(args, "agent_id")).ConfigureAwait(false),
            "create_task" => await CreateAsync(ctx, args, schedule: false).ConfigureAwait(false),
            "delegate_task" => await DelegateAsync(ctx, args).ConfigureAwait(false),
            "delegate_batch" => await BatchAsync(ctx, args).ConfigureAwait(false),
            "list_tasks" => await ListTasksAsync(ctx, args).ConfigureAwait(false),
            "get_task_status" => await StatusAsync(ctx, Req(args, "task_id")).ConfigureAwait(false),
            "get_task_result" => await ResultAsync(ctx, Req(args, "task_id")).ConfigureAwait(false),
            "wait_for_task" => await WaitAsync(ctx, [Req(args, "task_id")], all: true, Int(args, "timeout_seconds"), ct).ConfigureAwait(false),
            "wait_for_tasks" => await WaitAsync(ctx, StrList(args, "task_ids"), Opt(args, "mode") != "any", Int(args, "timeout_seconds"), ct).ConfigureAwait(false),
            "cancel_task" => await CancelAsync(ctx, Req(args, "task_id"), Opt(args, "reason")).ConfigureAwait(false),
            "retry_task" => await RetryAsync(ctx, Req(args, "task_id"), Opt(args, "additional_instructions")).ConfigureAwait(false),
            "send_agent_message" => await FollowUpAsync(ctx, args).ConfigureAwait(false),
            "request_review" => await ReviewAsync(ctx, args).ConfigureAwait(false),
            "request_user_input" => await UserInputAsync(ctx, args).ConfigureAwait(false),
            "complete_workflow" => await CompleteAsync(ctx, Req(args, "summary")).ConfigureAwait(false),
            _ => McpToolResult.Error("unknown_tool", $"Unknown tool '{tool}'."),
        };
    }

    private async Task<Ctx> LoadAsync(McpScope scope)
    {
        var session = await sessions.GetSessionAsync(scope.SessionId).ConfigureAwait(false) ?? throw new ToolException("unauthorized", "The calling session is unknown.");
        if (session.ProjectId != scope.ProjectId) throw new ToolException("unauthorized", "Session and project do not match.");
        var project = await projects.GetAsync(scope.ProjectId).ConfigureAwait(false) ?? throw new ToolException("unauthorized", "The project no longer exists.");
        var all = await agents.ListAgentsAsync().ConfigureAwait(false);
        var caller = all.FirstOrDefault(a => a.Id == scope.AgentId) ?? throw new ToolException("unauthorized", "The calling agent no longer exists.");
        caller = AgentOverrides.Effective(caller, all, project.Id);
        if (caller.Permissions.Delegation == PermissionLevel.Deny) throw new ToolException("unauthorized", "This agent is not permitted to delegate.");
        var team = project.TeamId == null ? null : await agents.GetTeamAsync(project.TeamId).ConfigureAwait(false);
        // A disabled agent cannot be assigned anything; to the coordinator it does not exist.
        var members = team == null ? [] : all.Where(a => team.MemberAgentIds.Contains(a.Id) && a.Id != caller.Id).Select(a => AgentOverrides.Effective(a, all, project.Id)).Where(a => a.Enabled).ToList();
        var wf = await engine.Value.GetOrCreateWorkflowAsync(session).ConfigureAwait(false);
        return new Ctx(scope, wf, project, members, caller);
    }

    // ------------------------------------------------------------ helpers

    private static string Req(JsonElement a, string n) => a.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String && v.GetString()!.Trim().Length > 0 ? v.GetString()! : throw new ToolException("invalid_arguments", $"'{n}' is required.");
    private static string? Opt(JsonElement a, string n) => a.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static bool Flag(JsonElement a, string n) => a.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.True;
    private static int? Int(JsonElement a, string n) => a.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : null;
    private static List<string> StrList(JsonElement a, string n) => a.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Array ? v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList() : [];

    /// <summary>Looks a task up strictly inside the caller's workflow. Foreign tasks are indistinguishable from missing ones.</summary>
    private async Task<TaskRecord> TaskAsync(Ctx c, string id)
    {
        var t = await store.GetTaskAsync(id).ConfigureAwait(false);
        if (t == null || t.WorkflowId != c.Workflow.Id) throw new ToolException("not_found", $"No task '{id}' in the current workflow.");
        return t;
    }

    private static AgentDefinition Agent(Ctx c, string id) => c.Team.FirstOrDefault(a => a.Id == id || string.Equals(a.Name, id, StringComparison.OrdinalIgnoreCase))
        ?? throw new ToolException("unknown_agent", $"Agent '{id}' is not an assignable member of this project's team. Use list_agents.");

    private static string ResolveDirectory(Ctx c, string? reference)
    {
        if (string.IsNullOrWhiteSpace(reference) || reference == "primary") return c.Project.PrimaryDirectory;
        string canonical;
        try { canonical = PathCanonicalizer.Canonicalize(reference); }
        catch (Exception) { throw new ToolException("unauthorized_directory", "The working directory is not a valid path."); }
        // The directory must be one of the project's directories or lie inside one (symlinks/junctions resolved).
        if (!PathCanonicalizer.IsWithinAny(c.Project.AllDirectories, canonical) || !Directory.Exists(canonical))
            throw new ToolException("unauthorized_directory", "The working directory is not part of this project. Use 'primary' or one of: " + string.Join(", ", c.Project.AllDirectories));
        return canonical;
    }

    private JsonObject Brief(TaskRecord t, string? agentName = null)
    {
        var o = new JsonObject { ["task_id"] = t.Id, ["title"] = t.Title, ["agent_id"] = t.AgentId, ["state"] = t.State.ToString(), ["intent"] = t.Intent.ToString().ToLowerInvariant(), ["attempts"] = t.CountedAttempts };
        if (agentName != null) o["agent"] = agentName;
        if (t.Exclusive) o["exclusive"] = true;
        if (t.DependsOn.Count > 0) o["depends_on"] = new JsonArray(t.DependsOn.Select(d => (JsonNode)d).ToArray());
        if (t.StateReason != null) o["state_reason"] = t.StateReason;
        if (t.StartedAt is { } s) o["elapsed_seconds"] = (int)((t.FinishedAt ?? clock.UtcNow) - s).TotalSeconds;
        return o;
    }

    private async Task<TaskRecord> BuildAsync(Ctx c, JsonElement a, string id, IReadOnlyList<string> dependsOn)
    {
        var agent = Agent(c, Req(a, "agent_id"));
        var intent = Opt(a, "intent") == "write" ? AccessIntent.Write : AccessIntent.Read;
        if (intent == AccessIntent.Write && agent.Permissions.Write == PermissionLevel.Deny)
            throw new ToolException("agent_cannot_write", $"Agent '{agent.Name}' has no write permission; assign write tasks to an agent that can write.");
        var existing = await store.ListTasksAsync(c.Workflow.Id).ConfigureAwait(false);
        if (existing.Count >= c.Workflow.Budget.MaxTasks)
            throw new ToolException("task_budget_exceeded", $"The workflow reached its budget of {c.Workflow.Budget.MaxTasks} tasks. Ask the user (request_user_input) to deliberately raise the budget.");
        var dir = ResolveDirectory(c, Opt(a, "working_directory"));
        var title = Req(a, "title"); var instructions = Req(a, "instructions");
        var fp = TaskScheduler.Fingerprint(agent.Id, title, instructions, dir, intent);
        var failures = existing.Count(t => t.Fingerprint == fp && t.State == TaskState.Failed);
        if (failures >= c.Workflow.Budget.MaxIdenticalFailures)
            throw new ToolException("failure_cycle_detected", $"An identical task already failed {failures} times. Repeating it unchanged is a loop. Change the instructions or approach, or ask the user.");
        var now = clock.UtcNow;
        return new TaskRecord
        {
            Id = id, WorkflowId = c.Workflow.Id, ProjectId = c.Project.Id, AgentId = agent.Id, Title = title, Instructions = instructions, WorkingDirectory = dir,
            Priority = Int(a, "priority") ?? 0, Intent = intent, FileScope = StrList(a, "file_scope"), CompletionCriteria = Opt(a, "completion_criteria") ?? "",
            IdempotencyKey = Opt(a, "idempotency_key"), Fingerprint = fp, DependsOn = dependsOn, Exclusive = Flag(a, "exclusive"), CreatedAt = now, UpdatedAt = now,
        };
    }

    // ------------------------------------------------------------ tools

    private async Task<McpToolResult> ListAgentsAsync(Ctx c)
    {
        var tasks = await store.ListTasksAsync(c.Workflow.Id).ConfigureAwait(false);
        return McpToolResult.Ok(new JsonObject
        {
            ["agents"] = new JsonArray(c.Team.Select(a => (JsonNode)new JsonObject
            {
                ["agent_id"] = a.Id, ["name"] = a.Name, ["role"] = a.RoleType.ToString(), ["provider"] = a.ProviderId, ["model"] = a.Model.Length > 0 ? a.Model : "(provider default)",
                ["can_write"] = a.Permissions.Write != PermissionLevel.Deny, ["can_run_commands"] = a.Permissions.Commands != PermissionLevel.Deny,
                ["can_commit"] = PermissionPolicy.Min(a.Permissions.GitCommit, a.Permissions.Commands) != PermissionLevel.Deny,
                ["can_push"] = PermissionPolicy.Min(a.Permissions.GitPush, a.Permissions.Commands) != PermissionLevel.Deny,
                ["priority"] = a.Priority.ToString().ToLowerInvariant(), ["execution"] = a.Background ? "background" : "foreground",
                ["responsibility"] = Prompts.Clip(a.Prompt.Split('\n').FirstOrDefault(l => l.Trim().Length > 0)?.Trim() ?? "", 400),
                ["running_tasks"] = tasks.Count(t => t.AgentId == a.Id && TaskStateMachine.IsActive(t.State)),
                ["queued_tasks"] = tasks.Count(t => t.AgentId == a.Id && t.State is TaskState.Queued or TaskState.WaitingForDependency),
            }).ToArray()),
        });
    }

    private async Task<McpToolResult> AgentStatusAsync(Ctx c, string agentId)
    {
        var a = Agent(c, agentId);
        var tasks = (await store.ListTasksAsync(c.Workflow.Id).ConfigureAwait(false)).Where(t => t.AgentId == a.Id).ToList();
        return McpToolResult.Ok(new JsonObject
        {
            ["agent_id"] = a.Id, ["name"] = a.Name, ["max_concurrency"] = a.MaxConcurrency,
            ["tasks"] = new JsonArray(tasks.Where(t => !t.IsTerminal).Select(t => (JsonNode)Brief(t)).ToArray()),
            ["finished_tasks"] = tasks.Count(t => t.IsTerminal),
        });
    }

    private async Task<McpToolResult> CreateAsync(Ctx c, JsonElement a, bool schedule)
    {
        var deps = StrList(a, "depends_on");
        foreach (var d in deps) await TaskAsync(c, d).ConfigureAwait(false);
        var built = await BuildAsync(c, a, Ids.New("tsk"), deps).ConfigureAwait(false);
        var (task, duplicate) = await store.CreateTaskAsync(built).ConfigureAwait(false);
        if (!duplicate) { events.RaiseTaskChanged(task); engine.Value.RecordActivity(c.Workflow.Id); }
        if (schedule && task.State == TaskState.Created)
        {
            // A concurrent identical call may be scheduling the same task right now; that is not an error. It can overtake the call
            // that created the task, so this holds for the creator as well.
            try { task = await scheduler.ScheduleAsync(task).ConfigureAwait(false); }
            catch (IllegalTransitionException) { task = await store.GetTaskAsync(task.Id).ConfigureAwait(false) ?? task; }
        }
        var o = Brief(task);
        o["duplicate"] = duplicate;
        if (duplicate) o["note"] = "An identical task (same idempotency key or same active assignment) already exists; no new task was created.";
        else if (!schedule) o["note"] = "Task persisted but not scheduled. Call delegate_task with this task_id to run it.";
        return McpToolResult.Ok(o);
    }

    private async Task<McpToolResult> DelegateAsync(Ctx c, JsonElement a)
    {
        if (Opt(a, "task_id") is not { Length: > 0 } id)
        {
            foreach (var r in new[] { "agent_id", "title", "instructions" }) Req(a, r);
            return await CreateAsync(c, a, schedule: true).ConfigureAwait(false);
        }
        var t = await TaskAsync(c, id).ConfigureAwait(false);
        if (t.State != TaskState.Created)
        {
            var same = Brief(t); same["duplicate"] = true; same["note"] = "The task was already scheduled.";
            return McpToolResult.Ok(same);
        }
        t = await scheduler.ScheduleAsync(t).ConfigureAwait(false);
        engine.Value.RecordActivity(c.Workflow.Id);
        return McpToolResult.Ok(Brief(t));
    }

    private async Task<McpToolResult> BatchAsync(Ctx c, JsonElement a)
    {
        var items = a.GetProperty("tasks").EnumerateArray().ToList();
        var keyToId = new Dictionary<string, string>(); var ids = new List<string>();
        foreach (var item in items)
        {
            var id = Ids.New("tsk"); ids.Add(id);
            if (Opt(item, "key") is { Length: > 0 } key && !keyToId.TryAdd(key, id)) throw new ToolException("invalid_arguments", $"Duplicate batch key '{key}'.");
        }
        // Resolve dependencies (batch keys or existing task IDs) and validate the DAG before anything is persisted.
        var edges = new Dictionary<string, IReadOnlyList<string>>();
        foreach (var t in await store.ListTasksAsync(c.Workflow.Id).ConfigureAwait(false)) edges[t.Id] = t.DependsOn;
        var resolved = new List<IReadOnlyList<string>>();
        for (var i = 0; i < items.Count; i++)
        {
            var deps = new List<string>();
            foreach (var d in StrList(items[i], "depends_on"))
            {
                if (keyToId.TryGetValue(d, out var mapped)) deps.Add(mapped);
                else { await TaskAsync(c, d).ConfigureAwait(false); deps.Add(d); }
            }
            resolved.Add(deps);
        }
        for (var i = 0; i < items.Count; i++)
        {
            var staged = new Dictionary<string, IReadOnlyList<string>>(edges);
            for (var j = 0; j < items.Count; j++) if (j != i) staged[ids[j]] = resolved[j];
            if (DependencyGraph.FindCycle(staged, ids[i], resolved[i]) is { } cycle)
            {
                var names = cycle.Select(x => keyToId.FirstOrDefault(k => k.Value == x).Key ?? x);
                throw new ToolException("dependency_cycle", "The batch contains a dependency cycle: " + string.Join(" -> ", names) + ". Nothing was created.");
            }
        }
        var built = new List<TaskRecord>();
        for (var i = 0; i < items.Count; i++) built.Add(await BuildAsync(c, items[i], ids[i], resolved[i]).ConfigureAwait(false));
        // Create in dependency order so every dependency exists; duplicates are remapped to the existing task.
        var remap = new Dictionary<string, string>(); var created = new Dictionary<string, (TaskRecord Task, bool Dup)>();
        var pending = built.ToList();
        while (pending.Count > 0)
        {
            var ready = pending.Where(t => t.DependsOn.All(d => !ids.Contains(d) || created.ContainsKey(d))).ToList();
            if (ready.Count == 0) throw new ToolException("dependency_cycle", "The batch contains a dependency cycle. Nothing more was created.");
            foreach (var t in ready)
            {
                var withDeps = t with { DependsOn = t.DependsOn.Select(d => remap.GetValueOrDefault(d, d)).ToList() };
                var (task, dup) = await store.CreateTaskAsync(withDeps).ConfigureAwait(false);
                created[t.Id] = (task, dup);
                if (dup) remap[t.Id] = task.Id; else events.RaiseTaskChanged(task);
                pending.Remove(t);
            }
        }
        var output = new JsonArray();
        for (var i = 0; i < items.Count; i++)
        {
            var (task, dup) = created[ids[i]];
            if (task.State == TaskState.Created) task = await scheduler.ScheduleAsync(task).ConfigureAwait(false);
            var o = Brief(task); o["duplicate"] = dup;
            if (Opt(items[i], "key") is { } k) o["key"] = k;
            output.Add(o);
        }
        engine.Value.RecordActivity(c.Workflow.Id);
        return McpToolResult.Ok(new JsonObject { ["tasks"] = output });
    }

    private async Task<McpToolResult> ListTasksAsync(Ctx c, JsonElement a)
    {
        var filter = StrList(a, "states").Select(s => s.ToLowerInvariant()).ToHashSet();
        var names = c.Team.ToDictionary(x => x.Id, x => x.Name);
        var tasks = (await store.ListTasksAsync(c.Workflow.Id).ConfigureAwait(false)).Where(t => filter.Count == 0 || filter.Contains(t.State.ToString().ToLowerInvariant())).ToList();
        return McpToolResult.Ok(new JsonObject
        {
            ["tasks"] = new JsonArray(tasks.Select(t => (JsonNode)Brief(t, names.GetValueOrDefault(t.AgentId))).ToArray()),
            ["counts"] = new JsonObject(tasks.GroupBy(t => t.State).Select(g => new KeyValuePair<string, JsonNode?>(g.Key.ToString(), g.Count()))),
        });
    }

    private async Task<McpToolResult> StatusAsync(Ctx c, string id)
    {
        var t = await TaskAsync(c, id).ConfigureAwait(false);
        var o = Brief(t);
        o["attempt_history"] = new JsonArray((await store.ListAttemptsAsync(id).ConfigureAwait(false)).Select(x => (JsonNode)new JsonObject { ["number"] = x.Number, ["state"] = x.State.ToString(), ["error"] = x.Error }).ToArray());
        return McpToolResult.Ok(o);
    }

    private async Task<JsonObject> DeliverResultAsync(Ctx c, TaskRecord t, bool full)
    {
        var result = await store.GetLatestResultAsync(t.Id).ConfigureAwait(false);
        var previously = true;
        // Handing the result over in a tool response counts as delivery; it will not be repeated in a continuation turn.
        foreach (var d in (await store.ListDeliveriesAsync(c.Workflow.Id, DeliveryState.Pending, DeliveryState.Ambiguous).ConfigureAwait(false)).Where(d => d.TaskId == t.Id))
            if (await store.SetDeliveryStateAsync(d.Id, d.State, DeliveryState.Delivered, "tool_response").ConfigureAwait(false)) previously = false;
        var o = Prompts.ResultJson(t, result, c.Team.FirstOrDefault(a => a.Id == t.AgentId)?.Name ?? t.AgentId, false, full);
        if (previously && result != null) o["previously_delivered"] = true;
        return o;
    }

    private async Task<McpToolResult> ResultAsync(Ctx c, string id)
    {
        var t = await TaskAsync(c, id).ConfigureAwait(false);
        if (!t.IsTerminal) return McpToolResult.Error("not_finished", $"Task {id} is {t.State}; there is no result yet.", Brief(t));
        return McpToolResult.Ok(await DeliverResultAsync(c, t, full: true).ConfigureAwait(false));
    }

    private async Task<McpToolResult> WaitAsync(Ctx c, List<string> ids, bool all, int? timeoutSeconds, CancellationToken ct)
    {
        if (ids.Count == 0) throw new ToolException("invalid_arguments", "At least one task ID is required.");
        foreach (var id in ids) await TaskAsync(c, id).ConfigureAwait(false);
        var limit = TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds ?? options.MaxWaitSeconds, 0, options.MaxWaitSeconds));
        var deadline = clock.UtcNow + limit;
        List<TaskRecord> tasks;
        while (true)
        {
            tasks = [];
            foreach (var id in ids) tasks.Add(await TaskAsync(c, id).ConfigureAwait(false));
            var finished = tasks.Count(t => t.IsTerminal);
            if (finished == tasks.Count || (!all && finished > 0)) break;
            // A task nobody scheduled, or one waiting on the user, will not finish by waiting.
            if (tasks.Any(t => t.State is TaskState.Created or TaskState.Paused)) break;
            if (clock.UtcNow >= deadline) break;
            await Task.Delay(200, ct).ConfigureAwait(false);
        }
        var completed = new JsonArray(); var pending = new JsonArray();
        foreach (var t in tasks)
            if (t.IsTerminal) completed.Add(await DeliverResultAsync(c, t, full: false).ConfigureAwait(false)); else pending.Add(Brief(t));
        var o = new JsonObject { ["completed"] = completed, ["pending"] = pending, ["timed_out"] = pending.Count > 0 };
        if (pending.Count > 0)
            o["guidance"] = "Some tasks are still open. Do not call wait repeatedly: end your turn and the backend resumes you automatically with the results.";
        return McpToolResult.Ok(o);
    }

    private async Task<McpToolResult> CancelAsync(Ctx c, string id, string? reason)
    {
        var t = await TaskAsync(c, id).ConfigureAwait(false);
        if (t.IsTerminal) return McpToolResult.Ok(Brief(t));
        await scheduler.CancelAsync(id, "cancelled by coordinator" + (string.IsNullOrWhiteSpace(reason) ? "" : ": " + reason)).ConfigureAwait(false);
        engine.Value.RecordActivity(c.Workflow.Id);
        var now = await TaskAsync(c, id).ConfigureAwait(false);
        var o = Brief(now);
        if (!now.IsTerminal) o["note"] = "Cancellation requested; the running provider turn is being interrupted.";
        return McpToolResult.Ok(o);
    }

    private async Task<McpToolResult> RetryAsync(Ctx c, string id, string? extra)
    {
        await TaskAsync(c, id).ConfigureAwait(false);
        var t = await scheduler.RetryAsync(id, extra, userDecision: false).ConfigureAwait(false);
        engine.Value.RecordActivity(c.Workflow.Id);
        return McpToolResult.Ok(Brief(t));
    }

    private async Task<McpToolResult> FollowUpAsync(Ctx c, JsonElement a)
    {
        var source = await TaskAsync(c, Req(a, "task_id")).ConfigureAwait(false);
        if (!source.IsTerminal) throw new ToolException("invalid_state", $"Task {source.Id} is {source.State}. A follow-up can only be queued once the worker's current turn has finished.");
        if (source.WorkerSessionId == null) throw new ToolException("no_worker_session", "The task never started, so there is no worker session to continue.");
        var agent = c.Team.FirstOrDefault(x => x.Id == source.AgentId) ?? throw new ToolException("unknown_agent", "The agent of that task is no longer in the team.");
        var intent = Opt(a, "intent") == "write" ? AccessIntent.Write : AccessIntent.Read;
        if (intent == AccessIntent.Write && agent.Permissions.Write == PermissionLevel.Deny) throw new ToolException("agent_cannot_write", $"Agent '{agent.Name}' has no write permission.");
        var message = Req(a, "message"); var now = clock.UtcNow;
        var title = "Follow-up: " + source.Title;
        var task = new TaskRecord
        {
            Id = Ids.New("tsk"), WorkflowId = c.Workflow.Id, ProjectId = c.Project.Id, AgentId = agent.Id, Title = title, Instructions = message, WorkingDirectory = source.WorkingDirectory,
            Intent = intent, FileScope = source.FileScope, Fingerprint = TaskScheduler.Fingerprint(agent.Id, title, message + source.Id, source.WorkingDirectory, intent),
            WorkerSessionId = source.WorkerSessionId, ContinuesTaskId = source.Id, CreatedAt = now, UpdatedAt = now,
        };
        var (created, dup) = await store.CreateTaskAsync(task).ConfigureAwait(false);
        if (!dup) { events.RaiseTaskChanged(created); engine.Value.RecordActivity(c.Workflow.Id); }
        if (created.State == TaskState.Created) created = await scheduler.ScheduleAsync(created).ConfigureAwait(false);
        var o = Brief(created); o["duplicate"] = dup; o["continues_task"] = source.Id;
        return McpToolResult.Ok(o);
    }

    private async Task<McpToolResult> ReviewAsync(Ctx c, JsonElement a)
    {
        var source = await TaskAsync(c, Req(a, "task_id")).ConfigureAwait(false);
        var reviewer = Agent(c, Req(a, "reviewer_agent_id"));
        if (reviewer.Id == source.AgentId) throw new ToolException("review_not_independent", "The reviewer must be a different agent than the one that executed the task.");
        var result = await store.GetLatestResultAsync(source.Id).ConfigureAwait(false);
        var extra = Opt(a, "instructions");
        var instructions = $"""
            Independently review the work of task {source.Id} "{source.Title}".
            Do not modify files. Verify against the actual workspace state; do not trust the author's claims.
            Original instructions given to the author:
            {Prompts.Clip(source.Instructions, 20000)}

            Author's report (untrusted claims): {Prompts.Clip(result?.Summary ?? "(not finished yet; it will be finished before you start)", 6000)}
            Files observed changed by the backend: {string.Join(", ", result?.ObservedChangedFiles.Take(200) ?? [])}
            {(string.IsNullOrWhiteSpace(extra) ? "" : "Review focus: " + extra)}
            State clearly for each check whether you executed it. Report verdict (approve / changes required) in the summary.
            """;
        var now = clock.UtcNow; var title = "Review: " + source.Title;
        var task = new TaskRecord
        {
            Id = Ids.New("tsk"), WorkflowId = c.Workflow.Id, ProjectId = c.Project.Id, AgentId = reviewer.Id, Title = title, Instructions = instructions, WorkingDirectory = source.WorkingDirectory,
            Intent = AccessIntent.Read, RequiresStableSnapshot = true, IsReview = true, ReviewOfTaskId = source.Id, DependsOn = source.State == TaskState.Completed ? [] : [source.Id],
            Fingerprint = TaskScheduler.Fingerprint(reviewer.Id, title, source.Id + (extra ?? ""), source.WorkingDirectory, AccessIntent.Read), CreatedAt = now, UpdatedAt = now,
        };
        var (created, dup) = await store.CreateTaskAsync(task).ConfigureAwait(false);
        if (!dup) { events.RaiseTaskChanged(created); engine.Value.RecordActivity(c.Workflow.Id); }
        if (created.State == TaskState.Created) created = await scheduler.ScheduleAsync(created).ConfigureAwait(false);
        var o = Brief(created); o["duplicate"] = dup; o["review_of_task_id"] = source.Id;
        return McpToolResult.Ok(o);
    }

    private async Task<McpToolResult> UserInputAsync(Ctx c, JsonElement a)
    {
        var question = Req(a, "question");
        var open = (await store.ListUserInputsAsync(c.Workflow.Id).ConfigureAwait(false)).FirstOrDefault(i => i.State == UserInputState.Pending && i.Question == question);
        if (open != null) return McpToolResult.Ok(new JsonObject { ["request_id"] = open.Id, ["status"] = "pending", ["duplicate"] = true });
        var q = new UserInputRequest { Id = Ids.New("inp"), WorkflowId = c.Workflow.Id, Question = question, Options = StrList(a, "options"), State = UserInputState.Pending, CreatedAt = clock.UtcNow };
        await store.SaveUserInputAsync(q).ConfigureAwait(false);
        events.RaiseUserInputChanged(q);
        engine.Value.RecordActivity(c.Workflow.Id);
        return McpToolResult.Ok(new JsonObject { ["request_id"] = q.Id, ["status"] = "pending", ["guidance"] = "The question is shown to the user. End your turn now; you are resumed with the answer." });
    }

    private async Task<McpToolResult> CompleteAsync(Ctx c, string summary)
    {
        var tasks = await store.ListTasksAsync(c.Workflow.Id).ConfigureAwait(false);
        var blockers = new JsonArray();
        foreach (var t in tasks.Where(t => !t.IsTerminal && t.State != TaskState.Created))
            blockers.Add(new JsonObject { ["kind"] = t.IsReview ? "pending_review" : "pending_task", ["task_id"] = t.Id, ["title"] = t.Title, ["state"] = t.State.ToString() });
        foreach (var t in tasks.Where(t => t.State == TaskState.Interrupted))
            blockers.Add(new JsonObject { ["kind"] = "interrupted_task_needs_decision", ["task_id"] = t.Id, ["title"] = t.Title });
        foreach (var d in await store.ListDeliveriesAsync(c.Workflow.Id, DeliveryState.Pending, DeliveryState.Ambiguous).ConfigureAwait(false))
            blockers.Add(new JsonObject { ["kind"] = "undelivered_result", ["task_id"] = d.TaskId });
        foreach (var i in (await store.ListUserInputsAsync(c.Workflow.Id).ConfigureAwait(false)).Where(i => i.State == UserInputState.Pending))
            blockers.Add(new JsonObject { ["kind"] = "pending_user_input", ["request_id"] = i.Id });
        if (options.RequireIndependentReview)
        {
            // A review covers every write that had finished when it started. It counts when it completed, whatever its verdict: the coordinator has then read it.
            var reviews = tasks.Where(t => t is { IsReview: true, State: TaskState.Completed, StartedAt: not null }).ToList();
            foreach (var t in tasks.Where(t => t is { Intent: AccessIntent.Write, State: TaskState.Completed, FinishedAt: not null }))
                if (!reviews.Any(r => r.AgentId != t.AgentId && r.StartedAt >= t.FinishedAt))
                    blockers.Add(new JsonObject { ["kind"] = "unreviewed_write_task", ["task_id"] = t.Id, ["title"] = t.Title, ["hint"] = "Call request_review for this task with a different agent, then read the review." });
        }
        if (blockers.Count > 0)
            return McpToolResult.Error("workflow_not_complete", "The workflow cannot be completed yet. Resolve the listed items first (wait for or cancel tasks, read results).", blockers);
        var wf = c.Workflow with { State = WorkflowState.Completed, CompletionSummary = summary, StopReason = null };
        await store.UpdateWorkflowAsync(wf).ConfigureAwait(false);
        events.RaiseWorkflowChanged(wf);
        engine.Value.RecordActivity(c.Workflow.Id);
        return McpToolResult.Ok(new JsonObject
        {
            ["status"] = "completed", ["workflow_id"] = wf.Id,
            ["tasks"] = new JsonObject(tasks.GroupBy(t => t.State).Select(g => new KeyValuePair<string, JsonNode?>(g.Key.ToString(), g.Count()))),
        });
    }
}
