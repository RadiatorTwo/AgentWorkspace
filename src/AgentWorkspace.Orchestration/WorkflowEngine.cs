using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using AgentWorkspace.Core.Abstractions;
using AgentWorkspace.Core.Domain;
using AgentWorkspace.Core.Permissions;
using AgentWorkspace.Core.Providers;
using AgentWorkspace.Core.Tasks;
using AgentWorkspace.Mcp;
using Microsoft.Extensions.Logging;

namespace AgentWorkspace.Orchestration;

/// <summary>
/// Drives coordinator sessions: one mailbox per session guarantees sequential turns, automatic continuation with
/// structured results, delivery bookkeeping (deduplicated per task/attempt) and non-progress detection.
/// </summary>
public sealed class WorkflowEngine : IAsyncDisposable
{
    private abstract record Input;
    private sealed record UserMessage(string Text) : Input;
    private sealed record Continue(bool Forced) : Input;

    private sealed class Loop
    {
        public Channel<Input> Mailbox { get; } = Channel.CreateUnbounded<Input>(new UnboundedChannelOptions { SingleReader = true });
        public Task? Runner { get; set; }
        public string? McpToken { get; set; }
        public CancellationTokenSource? TurnCts { get; set; }
        public int ContinuePending;
    }

    private readonly ITaskStore _store; private readonly ISessionStore _sessions; private readonly IAgentStore _agents; private readonly IProjectStore _projects;
    private readonly LiveSessionManager _live; private readonly TaskScheduler _scheduler; private readonly McpServer _mcp; private readonly OrchestrationEvents _events;
    private readonly INotificationSink _notify; private readonly IClock _clock; private readonly ILogger<WorkflowEngine> _logger;
    private readonly OrchestrationOptions _options;
    private readonly ConcurrentDictionary<string, Loop> _loops = new();
    private readonly ConcurrentDictionary<string, int> _activity = new();
    private readonly CancellationTokenSource _stop = new();

    public WorkflowEngine(ITaskStore store, ISessionStore sessions, IAgentStore agents, IProjectStore projects, LiveSessionManager live, TaskScheduler scheduler, McpServer mcp,
        OrchestrationEvents events, INotificationSink notify, IClock clock, ILogger<WorkflowEngine> logger, OrchestrationOptions? options = null)
    {
        _store = store; _sessions = sessions; _agents = agents; _projects = projects; _live = live; _scheduler = scheduler; _mcp = mcp; _events = events; _notify = notify; _clock = clock; _logger = logger; _options = options ?? new OrchestrationOptions();
        scheduler.TaskFinished += OnTaskFinished;
    }

    /// <summary>Called by tool handlers whenever the coordinator changes the workflow (delegation, retry, cancel, ...).</summary>
    public void RecordActivity(string workflowId) => _activity.AddOrUpdate(workflowId, 1, (_, v) => v + 1);

    private void OnTaskFinished(TaskRecord t) => _ = Task.Run(async () =>
    {
        try
        {
            var wf = await _store.GetWorkflowAsync(t.WorkflowId).ConfigureAwait(false);
            if (wf != null) Post(wf.CoordinatorSessionId, new Continue(false));
        }
        catch (Exception ex) { _logger.LogError(ex, "Failed to schedule continuation"); }
    });

    // ------------------------------------------------------------ public API

    public async Task<AgentSessionRecord> CreateSessionAsync(Project project, AgentDefinition agent, SessionKind kind, string? title = null)
    {
        var now = _clock.UtcNow;
        var rec = new AgentSessionRecord
        {
            Id = Ids.New("ses"), ProjectId = project.Id, AgentId = agent.Id, ProviderId = agent.ProviderId, Kind = kind,
            Title = title ?? $"{agent.Name} {now.ToLocalTime():MMM d HH:mm}", CreatedAt = now, UpdatedAt = now,
        };
        await _sessions.UpsertSessionAsync(rec).ConfigureAwait(false);
        _events.RaiseSessionChanged(rec);
        return rec;
    }

    /// <summary>Queues a user message. Messages for a busy session wait; a session never gets concurrent turns.</summary>
    public void SendUserMessage(string sessionId, string text) => Post(sessionId, new UserMessage(text));

    /// <summary>Explicitly resumes automatic continuation (after a stop, a failure or an application restart).</summary>
    public void ResumeWorkflow(string sessionId) => Post(sessionId, new Continue(true));

    public async Task InterruptAsync(string sessionId)
    {
        if (_loops.TryGetValue(sessionId, out var loop)) { try { loop.TurnCts?.Cancel(); } catch (ObjectDisposedException) { } }
        await _live.InterruptAsync(sessionId).ConfigureAwait(false);
    }

    public async Task AnswerUserInputAsync(string requestId, string answer)
    {
        var q = await _store.GetUserInputAsync(requestId).ConfigureAwait(false);
        if (q == null || q.State != UserInputState.Pending) return;
        q = q with { State = UserInputState.Answered, Answer = answer };
        await _store.SaveUserInputAsync(q).ConfigureAwait(false);
        _events.RaiseUserInputChanged(q);
        var wf = await _store.GetWorkflowAsync(q.WorkflowId).ConfigureAwait(false);
        if (wf != null) Post(wf.CoordinatorSessionId, new Continue(true));
    }

    public async Task CancelUserInputAsync(string requestId)
    {
        var q = await _store.GetUserInputAsync(requestId).ConfigureAwait(false);
        if (q == null || q.State != UserInputState.Pending) return;
        q = q with { State = UserInputState.Cancelled, Answer = "(the user dismissed this request without answering)" };
        await _store.SaveUserInputAsync(q).ConfigureAwait(false);
        _events.RaiseUserInputChanged(q);
        var wf = await _store.GetWorkflowAsync(q.WorkflowId).ConfigureAwait(false);
        if (wf != null) Post(wf.CoordinatorSessionId, new Continue(true));
    }

    /// <summary>Deliberate continuation after a budget or loop stop: resets counters and optionally raises budgets.</summary>
    public async Task<WorkflowRecord?> AllowContinuationAsync(string workflowId, WorkflowBudget? newBudget = null)
    {
        var wf = await _store.GetWorkflowAsync(workflowId).ConfigureAwait(false);
        if (wf == null || wf.State == WorkflowState.Completed) return wf;
        wf = wf with { State = WorkflowState.Active, StopReason = null, NonProgressCount = 0, Budget = newBudget ?? wf.Budget };
        await _store.UpdateWorkflowAsync(wf).ConfigureAwait(false);
        _events.RaiseWorkflowChanged(wf);
        Post(wf.CoordinatorSessionId, new Continue(true));
        return wf;
    }

    public async Task<WorkflowRecord> GetOrCreateWorkflowAsync(AgentSessionRecord session)
    {
        var wf = await _store.GetActiveWorkflowForSessionAsync(session.Id).ConfigureAwait(false);
        if (wf != null) return wf;
        var project = await _projects.GetAsync(session.ProjectId).ConfigureAwait(false);
        var now = _clock.UtcNow;
        wf = new WorkflowRecord { Id = Ids.New("wf"), ProjectId = session.ProjectId, CoordinatorSessionId = session.Id, TeamId = project?.TeamId ?? "", Budget = _options.DefaultBudget, CreatedAt = now, UpdatedAt = now };
        await _store.CreateWorkflowAsync(wf).ConfigureAwait(false);
        _events.RaiseWorkflowChanged(wf);
        return wf;
    }

    // ------------------------------------------------------------ mailbox

    private void Post(string sessionId, Input input)
    {
        var loop = _loops.GetOrAdd(sessionId, _ => new Loop());
        lock (loop) loop.Runner ??= Task.Run(() => RunLoopAsync(sessionId, loop));
        if (input is Continue { Forced: false })
        {
            // Coalesce automatic continuation signals.
            if (Interlocked.Exchange(ref loop.ContinuePending, 1) == 1) return;
        }
        loop.Mailbox.Writer.TryWrite(input);
    }

    private async Task RunLoopAsync(string sessionId, Loop loop)
    {
        try
        {
            await foreach (var input in loop.Mailbox.Reader.ReadAllAsync(_stop.Token).ConfigureAwait(false))
            {
                if (input is Continue { Forced: false }) Interlocked.Exchange(ref loop.ContinuePending, 0);
                try
                {
                    var session = await _sessions.GetSessionAsync(sessionId).ConfigureAwait(false);
                    if (session == null) continue;
                    if (input is UserMessage um) await HandleUserMessageAsync(session, loop, um.Text).ConfigureAwait(false);
                    else if (session.Kind == SessionKind.Coordinator) await HandleContinueAsync(session, loop, ((Continue)input).Forced).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested) { return; }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Coordinator loop error for {Session}", sessionId);
                    _notify.Notify(NotificationSeverity.Error, "Session error", ex.Message, "workflow");
                    try { await _live.AppendAsync(sessionId, MessageRole.System, "error", ex.Message).ConfigureAwait(false); } catch (Exception) { }
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task HandleUserMessageAsync(AgentSessionRecord session, Loop loop, string text)
    {
        await _live.AppendAsync(session.Id, MessageRole.User, "message", text).ConfigureAwait(false);
        if (session.Kind != SessionKind.Coordinator)
        {
            await RunTurnAsync(session, loop, text, null, [], []).ConfigureAwait(false);
            return;
        }
        var wf = await GetOrCreateWorkflowAsync(session).ConfigureAwait(false);
        if (wf.State is WorkflowState.WaitingForUser or WorkflowState.WaitingForTasks)
        {
            wf = wf with { State = WorkflowState.Active, StopReason = null, NonProgressCount = 0 };
            await _store.UpdateWorkflowAsync(wf).ConfigureAwait(false);
            _events.RaiseWorkflowChanged(wf);
        }
        // Results that finished meanwhile are delivered together with the user's message.
        var (prompt, deliveries, inputs) = await BuildUpdateAsync(wf, text).ConfigureAwait(false);
        await RunTurnAsync(session, loop, prompt ?? text, wf, deliveries, inputs).ConfigureAwait(false);
        await EvaluateAsync(session, wf.Id, userTurn: true).ConfigureAwait(false);
    }

    private async Task HandleContinueAsync(AgentSessionRecord session, Loop loop, bool forced)
    {
        var wf = await _store.GetActiveWorkflowForSessionAsync(session.Id).ConfigureAwait(false);
        if (wf == null) return;
        if (IsHardStop(wf) && !forced) return; // stopped: only an explicit decision resumes
        if (forced && IsHardStop(wf))
        {
            wf = wf with { State = WorkflowState.Active, StopReason = null, NonProgressCount = 0 };
            await _store.UpdateWorkflowAsync(wf).ConfigureAwait(false);
            _events.RaiseWorkflowChanged(wf);
        }
        var (prompt, deliveries, inputs) = await BuildUpdateAsync(wf, null).ConfigureAwait(false);
        if (prompt == null)
        {
            await EvaluateAsync(session, wf.Id, userTurn: false, allowNudge: forced).ConfigureAwait(false);
            return;
        }
        await _live.AppendAsync(session.Id, MessageRole.Orchestrator, "task_results", prompt).ConfigureAwait(false);
        wf = wf with { ContinuationCount = wf.ContinuationCount + 1 };
        await _store.UpdateWorkflowAsync(wf).ConfigureAwait(false);
        await RunTurnAsync(session, loop, prompt, wf, deliveries, inputs).ConfigureAwait(false);
        await EvaluateAsync(session, wf.Id, userTurn: false).ConfigureAwait(false);
    }

    /// <summary>Claims undelivered results (Pending/Ambiguous -> Delivering) and answered user inputs and renders the update.</summary>
    private async Task<(string? Prompt, List<DeliveryRecord> Deliveries, List<UserInputRequest> Inputs)> BuildUpdateAsync(WorkflowRecord wf, string? userText)
    {
        var claimed = new List<DeliveryRecord>();
        foreach (var d in await _store.ListDeliveriesAsync(wf.Id, DeliveryState.Pending, DeliveryState.Ambiguous).ConfigureAwait(false))
            if (await _store.SetDeliveryStateAsync(d.Id, d.State, DeliveryState.Delivering, "continuation_turn").ConfigureAwait(false)) claimed.Add(d);
        var inputs = (await _store.ListUserInputsAsync(wf.Id).ConfigureAwait(false)).Where(i => i.State != UserInputState.Pending && !i.Delivered).ToList();
        if (claimed.Count == 0 && inputs.Count == 0) return (null, claimed, inputs);

        var agents = (await _agents.ListAgentsAsync().ConfigureAwait(false)).ToDictionary(a => a.Id, a => a.Name);
        var results = new JsonArray();
        foreach (var d in claimed)
        {
            var t = await _store.GetTaskAsync(d.TaskId).ConfigureAwait(false);
            if (t == null) continue;
            results.Add(Prompts.ResultJson(t, await _store.GetLatestResultAsync(d.TaskId).ConfigureAwait(false), agents.GetValueOrDefault(t.AgentId, t.AgentId), d.State == DeliveryState.Ambiguous));
        }
        var answers = new JsonArray(inputs.Select(i => (JsonNode)new JsonObject { ["request_id"] = i.Id, ["question"] = i.Question, ["answer"] = i.Answer, ["state"] = i.State.ToString() }).ToArray());
        var open = new JsonArray((await _store.ListTasksAsync(wf.Id).ConfigureAwait(false)).Where(t => !t.IsTerminal)
            .Select(t => (JsonNode)new JsonObject { ["task_id"] = t.Id, ["title"] = t.Title, ["state"] = t.State.ToString() }).ToArray());
        var prompt = Prompts.Continuation(results, answers, open, claimed.Any(d => d.State == DeliveryState.Ambiguous));
        if (userText != null) prompt = userText + "\n\n" + prompt;
        return (prompt, claimed, inputs);
    }

    private async Task<TurnCompleted> RunTurnAsync(AgentSessionRecord session, Loop loop, string prompt, WorkflowRecord? wf, List<DeliveryRecord> deliveries, List<UserInputRequest> inputs)
    {
        var acknowledged = false;
        Task? markDelivered = null;
        // As soon as the provider acknowledges the turn, the results are part of its context: mark them delivered
        // immediately so the ambiguous window (Delivering) is as short as possible.
        async Task MarkAsync()
        {
            foreach (var d in deliveries) await _store.SetDeliveryStateAsync(d.Id, DeliveryState.Delivering, DeliveryState.Delivered, "continuation_turn").ConfigureAwait(false);
            foreach (var i in inputs) await _store.SaveUserInputAsync(i with { Delivered = true }).ConfigureAwait(false);
        }
        TurnCompleted done;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        loop.TurnCts = cts;
        try
        {
            await EnsureLiveAsync(session, loop, cts.Token).ConfigureAwait(false);
            done = await _live.RunTurnAsync(session.Id, prompt, null, cts.Token, e =>
            {
                if (!acknowledged && e is (SessionStarted or TextDelta or MessageCompleted or ToolCallStarted or UsageReported or TurnStarted { ProviderTurnId: not null }))
                {
                    acknowledged = true;
                    markDelivered = Task.Run(MarkAsync);
                }
            }).ConfigureAwait(false);
        }
        catch (ProviderException ex)
        {
            done = new TurnCompleted(TurnOutcome.Failed, "", ex.Message);
            await _live.AppendAsync(session.Id, MessageRole.System, "error", ex.Message).ConfigureAwait(false);
            _notify.Notify(NotificationSeverity.Error, $"Coordinator: {ex.Kind}", ex.Message, session.ProviderId);
        }
        catch (OperationCanceledException) { done = new TurnCompleted(TurnOutcome.Interrupted, "", "Interrupted."); }
        finally { loop.TurnCts = null; }

        // Delivery bookkeeping: once the provider accepted the turn the results are part of its context.
        if (markDelivered != null) await markDelivered.ConfigureAwait(false);
        else
            // Never acknowledged: the provider did not receive the update; release the claim for the next attempt.
            foreach (var d in deliveries) await _store.SetDeliveryStateAsync(d.Id, DeliveryState.Delivering, d.State, null).ConfigureAwait(false);

        if (wf != null && done.Outcome != TurnOutcome.Completed)
        {
            var current = await _store.GetWorkflowAsync(wf.Id).ConfigureAwait(false);
            if (current != null && current.State != WorkflowState.Completed)
            {
                current = current with { State = WorkflowState.WaitingForUser, StopReason = done.Outcome == TurnOutcome.Interrupted ? "The coordinator turn was interrupted. Send a message or press Resume to continue." : $"The coordinator turn failed: {done.Error}. Fix the cause, then press Resume." };
                await _store.UpdateWorkflowAsync(current).ConfigureAwait(false);
                _events.RaiseWorkflowChanged(current);
            }
        }
        return done;
    }

    private async Task EnsureLiveAsync(AgentSessionRecord session, Loop loop, CancellationToken ct)
    {
        if (_live.IsLive(session.Id)) return;
        var agent = await AgentOverrides.GetEffectiveAsync(_agents, session.AgentId, session.ProjectId).ConfigureAwait(false) ?? throw new ProviderException(ProviderErrorKind.Other, "The agent of this session no longer exists.");
        var project = await _projects.GetAsync(session.ProjectId).ConfigureAwait(false) ?? throw new ProviderException(ProviderErrorKind.Other, "The project of this session no longer exists.");
        // Chat sessions run outside the scheduler's writer locks. Anything that could modify files is therefore
        // never pre-approved here: it is downgraded to Ask so every write/command is an explicit, visible approval.
        var gated = agent.Permissions;
        if (gated.Write == PermissionLevel.Allow) gated = gated with { Write = PermissionLevel.Ask };
        if (gated.Commands == PermissionLevel.Allow) gated = gated with { Commands = PermissionLevel.Ask };
        agent = agent with { Permissions = gated };
        McpServerRef? mcp = null;
        var coordinator = session.Kind == SessionKind.Coordinator;
        if (coordinator && agent.Permissions.Delegation != PermissionLevel.Deny)
        {
            if (loop.McpToken != null) _mcp.RevokeScope(loop.McpToken);
            loop.McpToken = _mcp.RegisterScope(new McpScope(session.Id, project.Id, agent.Id, true, OrchestratorTools.CoordinatorToolNames));
            mcp = new McpServerRef("orchestrator", _mcp.Url, loop.McpToken);
        }
        var fresh = await _sessions.GetSessionAsync(session.Id).ConfigureAwait(false) ?? session;
        await _live.EnsureStartedAsync(fresh, agent, project, coordinator, mcp, null, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// After a coordinator turn: a finished provider turn is NOT workflow completion. Decide between continuing with
    /// new results, waiting for tasks, waiting for the user, nudging, or stopping on a non-progress loop.
    /// </summary>
    private async Task EvaluateAsync(AgentSessionRecord session, string workflowId, bool userTurn, bool allowNudge = true)
    {
        var wf = await _store.GetWorkflowAsync(workflowId).ConfigureAwait(false);
        if (wf == null || wf.State is WorkflowState.Completed or WorkflowState.Stopped || IsHardStop(wf)) return;
        var activity = _activity.TryRemove(wf.Id, out var a) ? a : 0;
        if (activity > 0 && wf.NonProgressCount != 0) wf = wf with { NonProgressCount = 0 };

        var tasks = await _store.ListTasksAsync(wf.Id).ConfigureAwait(false);
        var undelivered = await _store.ListDeliveriesAsync(wf.Id, DeliveryState.Pending, DeliveryState.Ambiguous).ConfigureAwait(false);
        var inputs = await _store.ListUserInputsAsync(wf.Id).ConfigureAwait(false);
        WorkflowState next;
        if (undelivered.Count > 0 || inputs.Any(i => i.State != UserInputState.Pending && !i.Delivered)) { next = WorkflowState.Active; Post(session.Id, new Continue(false)); }
        else if (inputs.Any(i => i.State == UserInputState.Pending)) next = WorkflowState.WaitingForUser;
        else if (tasks.Any(t => !t.IsTerminal && t.State != TaskState.Created)) next = WorkflowState.WaitingForTasks;
        else if (tasks.Any(t => t.State == TaskState.Interrupted && t.Intent == AccessIntent.Write)) next = WorkflowState.WaitingForUser;
        else if (tasks.Count > 0 && allowNudge)
        {
            if (wf.NonProgressCount >= wf.Budget.MaxNonProgressContinuations)
            {
                wf = wf with { State = WorkflowState.WaitingForUser, StopReason = $"Stopped: the coordinator ended {wf.NonProgressCount} consecutive turns without delegating, asking or completing (non-progress loop). Send a message or press Resume to continue deliberately." };
                await _store.UpdateWorkflowAsync(wf).ConfigureAwait(false);
                _events.RaiseWorkflowChanged(wf);
                _notify.Notify(NotificationSeverity.Warning, "Workflow stopped: no progress", wf.StopReason!, "workflow");
                return;
            }
            wf = wf with { NonProgressCount = wf.NonProgressCount + 1, State = WorkflowState.Active };
            await _store.UpdateWorkflowAsync(wf).ConfigureAwait(false);
            _events.RaiseWorkflowChanged(wf);
            await _live.AppendAsync(session.Id, MessageRole.Orchestrator, "task_results", Prompts.Nudge).ConfigureAwait(false);
            if (_loops.TryGetValue(session.Id, out var loop))
            {
                await RunTurnAsync(session, loop, Prompts.Nudge, wf, [], []).ConfigureAwait(false);
                await EvaluateAsync(session, workflowId, userTurn: false).ConfigureAwait(false);
            }
            return;
        }
        else next = WorkflowState.Active;

        var reason = next == WorkflowState.WaitingForUser ? (inputs.Any(i => i.State == UserInputState.Pending) ? WaitingForAnswer : WaitingForRecovery) : null;
        if (wf.State != next || wf.StopReason != reason || activity > 0)
        {
            wf = wf with { State = next, StopReason = reason };
            await _store.UpdateWorkflowAsync(wf).ConfigureAwait(false);
            _events.RaiseWorkflowChanged(wf);
        }
    }

    public const string WaitingForAnswer = "Waiting for your answer to the coordinator's question.";
    public const string WaitingForRecovery = "An interrupted write task needs your recovery decision in the task monitor.";

    /// <summary>A hard stop (failure, interruption, loop/budget) is only left by an explicit user action; waiting for an answer is not a hard stop.</summary>
    public static bool IsHardStop(WorkflowRecord wf) => wf.State == WorkflowState.WaitingForUser && wf.StopReason is not (null or WaitingForAnswer or WaitingForRecovery);

    public async Task CloseSessionAsync(string sessionId)
    {
        if (_loops.TryRemove(sessionId, out var loop))
        {
            loop.Mailbox.Writer.TryComplete();
            if (loop.McpToken != null) _mcp.RevokeScope(loop.McpToken);
        }
        await _live.CloseAsync(sessionId).ConfigureAwait(false);
    }

    private int _disposed;
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _scheduler.TaskFinished -= OnTaskFinished;
        _stop.Cancel();
        foreach (var l in _loops.Values) { l.Mailbox.Writer.TryComplete(); if (l.Runner != null) try { await l.Runner.WaitAsync(TimeSpan.FromSeconds(20)).ConfigureAwait(false); } catch (Exception) { } }
        _stop.Dispose();
    }
}
