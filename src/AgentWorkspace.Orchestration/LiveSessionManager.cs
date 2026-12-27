using System.Collections.Concurrent;
using System.Text.Json;
using AgentWorkspace.Core.Abstractions;
using AgentWorkspace.Core.Domain;
using AgentWorkspace.Core.Permissions;
using AgentWorkspace.Core.Providers;
using AgentWorkspace.Core.Tasks;
using AgentWorkspace.Persistence;
using Microsoft.Extensions.Logging;

namespace AgentWorkspace.Orchestration;

/// <summary>
/// Owns live provider sessions. Guarantees one turn at a time per session, persists events/messages/approvals/usage,
/// and publishes normalized events. Contains no scheduling logic.
/// </summary>
public sealed class LiveSessionManager(IProviderRegistry providers, ISessionStore sessions, IApprovalStore approvals, ITaskStore tasks,
    OrchestrationEvents events, INotificationSink notify, IClock clock, ProviderLimitTracker limits, ISettingsStore settings, ILogger<LiveSessionManager> logger) : IAsyncDisposable
{
    private sealed class Live(IAgentSession session, string providerId, string agentName)
    {
        public IAgentSession Session { get; } = session;
        public string ProviderId { get; } = providerId;
        public string AgentName { get; } = agentName;
        public SemaphoreSlim TurnGate { get; } = new(1, 1);
        /// <summary>provider request id -> approval id</summary>
        public ConcurrentDictionary<string, string> Approvals { get; } = new();
    }

    private readonly ConcurrentDictionary<string, Live> _live = new();
    private readonly ConcurrentDictionary<string, (string SessionId, string ProviderRequestId, string? TaskId)> _approvalIndex = new();
    private readonly ConcurrentDictionary<string, IReadOnlyList<ModelInfo>> _modelCache = new();

    public bool IsLive(string sessionId) => _live.ContainsKey(sessionId);
    public bool IsBusy(string sessionId) => _live.TryGetValue(sessionId, out var l) && l.Session.IsTurnActive;
    public OwnedProcessIdentity? ProcessOf(string sessionId) => _live.TryGetValue(sessionId, out var l) ? l.Session.Process : null;
    public string? ProviderSessionIdOf(string sessionId) => _live.TryGetValue(sessionId, out var l) ? l.Session.ProviderSessionId : null;

    public async Task<IReadOnlyList<ModelInfo>> GetModelsAsync(IAgentProvider provider, CancellationToken ct)
    {
        if (_modelCache.TryGetValue(provider.Id, out var cached)) return cached;
        try
        {
            var list = await provider.ListModelsAsync(ct).ConfigureAwait(false);
            // An empty list is not kept: the provider's endpoint may just be down.
            if (list.Count > 0) _modelCache[provider.Id] = list;
            return list;
        }
        catch (ProviderException ex) when (ex.Kind is not ProviderErrorKind.ExecutableNotFound)
        {
            // Discovery is best-effort; session start still reports the real error if the provider is unusable.
            logger.LogWarning("Model discovery failed for {Provider}: {Message}", provider.Id, ex.Message);
            return [];
        }
    }

    public void InvalidateModelCache() => _modelCache.Clear();

    /// <summary>Starts or resumes the provider session for a local session record. Idempotent while live.</summary>
    public async Task<IAgentSession> EnsureStartedAsync(AgentSessionRecord record, AgentDefinition agent, Project project, bool coordinator, McpServerRef? mcp, TimeSpan? idleTimeout, CancellationToken ct)
    {
        if (_live.TryGetValue(record.Id, out var existing)) return existing.Session;
        if (!agent.Enabled) throw new ProviderException(ProviderErrorKind.Other, $"The agent '{agent.Name}' is disabled. Enable it in Settings > Agents.");
        var provider = providers.Find(agent.ProviderId) ?? throw new ProviderException(ProviderErrorKind.Unsupported, $"Unknown provider '{agent.ProviderId}' for agent '{agent.Name}'.");
        var effective = provider.DescribeEffectivePolicy(agent.Permissions);
        var blocked = effective.Unenforceable.ToList();
        if (blocked.Count > 0)
            throw new ProviderException(ProviderErrorKind.PolicyUnenforceable, $"{provider.DisplayName} cannot enforce: {string.Join("; ", blocked.Select(b => $"{b.Category}={b.Requested} ({b.Mechanism})"))}. The session was not started.");
        var models = await GetModelsAsync(provider, ct).ConfigureAwait(false);
        var resolved = ModelResolver.Resolve(agent, models);
        if (resolved.Warning != null) notify.Notify(NotificationSeverity.Warning, "Model not in provider list", resolved.Warning, agent.Name);
        var roots = project.AllDirectories.ToList();
        var cwd = roots[0];
        var shared = await DefaultTeams.GetSharedPromptAsync(settings).ConfigureAwait(false);
        IAgentSession session;
        try
        {
            session = await provider.StartSessionAsync(new SessionOptions
            {
                LocalSessionId = record.Id, WorkingDirectory = cwd, AdditionalDirectories = roots.Skip(1).ToList(), Model = resolved.Model, Effort = resolved.Effort,
                RolePrompt = Prompts.RolePrompt(agent, project, coordinator, shared), Permissions = agent.Permissions, OrchestratorMcp = mcp,
                ResumeProviderSessionId = record.ProviderSessionId, IdleTimeout = idleTimeout,
            }, ct).ConfigureAwait(false);
        }
        catch (ProviderException ex)
        {
            ReportBlock(provider.Id, ex.Kind);
            throw;
        }
        var live = new Live(session, provider.Id, agent.Name);
        if (!_live.TryAdd(record.Id, live)) { await session.DisposeAsync().ConfigureAwait(false); return _live[record.Id].Session; }
        if (session.ProviderSessionId is { } psid) await sessions.SetProviderSessionIdAsync(record.Id, psid).ConfigureAwait(false);
        await sessions.UpsertSessionAsync(record with { Model = resolved.Model, Effort = resolved.Effort, UpdatedAt = clock.UtcNow }).ConfigureAwait(false);
        return session;
    }

    /// <summary>Runs one turn. Calls for the same session are serialized; a session never receives concurrent turns.</summary>
    public async Task<TurnCompleted> RunTurnAsync(string sessionId, string prompt, string? taskId, CancellationToken ct, Action<AgentEvent>? observer = null)
    {
        if (!_live.TryGetValue(sessionId, out var live)) throw new InvalidOperationException($"Session {sessionId} is not started.");
        await live.TurnGate.WaitAsync(ct).ConfigureAwait(false);
        events.RaiseSessionBusyChanged(sessionId, true);
        TurnCompleted? completed = null;
        try
        {
            await foreach (var e in live.Session.RunTurnAsync(prompt, ct).ConfigureAwait(false))
            {
                try { await HandleEventAsync(live, sessionId, taskId, e).ConfigureAwait(false); }
                catch (Exception ex) { logger.LogError(ex, "Failed to process provider event {Type}", e.GetType().Name); }
                observer?.Invoke(e);
                events.RaiseSessionEvent(new SessionEventArgs(sessionId, taskId, e));
                if (e is TurnCompleted tc) completed = tc;
            }
        }
        finally
        {
            live.TurnGate.Release();
            events.RaiseSessionBusyChanged(sessionId, false);
        }
        return completed ?? new TurnCompleted(TurnOutcome.Failed, "", "The provider ended the turn without a completion event.");
    }

    private async Task HandleEventAsync(Live live, string sessionId, string? taskId, AgentEvent e)
    {
        if (e is not TextDelta and not CommandOutput)
            sessions.AppendEvent(sessionId, taskId, e.GetType().Name, JsonSerializer.Serialize(e, e.GetType(), Json.Options));
        switch (e)
        {
            case SessionStarted s:
                await sessions.SetProviderSessionIdAsync(sessionId, s.ProviderSessionId).ConfigureAwait(false);
                break;
            case MessageCompleted m when m.Text.Length > 0:
                await AppendAsync(sessionId, MessageRole.Assistant, "message", m.Text).ConfigureAwait(false);
                break;
            case ReasoningSummary r:
                await AppendAsync(sessionId, MessageRole.Assistant, "reasoning", r.Text).ConfigureAwait(false);
                break;
            case ToolCallStarted t:
                await AppendAsync(sessionId, MessageRole.Tool, "tool_call", t.ToolName, JsonSerializer.Serialize(new { call_id = t.CallId, input = Prompts.Clip(t.InputJson, 4000) })).ConfigureAwait(false);
                break;
            case UsageLimitStatus s:
                limits.Report(live.ProviderId, s);
                break;
            case ProviderError pe:
                var blocks = ReportBlock(live.ProviderId, pe.Kind);
                await AppendAsync(sessionId, MessageRole.System, "error", pe.Message).ConfigureAwait(false);
                // A task cut off by a usage limit or an unreachable provider goes on by itself: the tracker's warning and the scheduler's restart warning cover it.
                if (taskId == null || !blocks) notify.Notify(NotificationSeverity.Error, $"{live.AgentName}: {pe.Kind}", pe.Message, live.ProviderId);
                break;
            case TurnCompleted { Outcome: TurnOutcome.Completed }:
                limits.ReportReachable(live.ProviderId);
                break;
            case UsageReported u:
                await sessions.RecordUsageAsync(sessionId, live.ProviderId, u).ConfigureAwait(false);
                break;
            case ApprovalRequested a:
                {
                    var req = new ApprovalRequest
                    {
                        Id = Ids.New("apr"), SessionId = sessionId, TaskId = taskId, AgentName = live.AgentName, Category = a.Category, ToolName = a.ToolName, Summary = a.Summary,
                        DetailJson = a.DetailJson, ProviderRequestId = a.ProviderRequestId, CreatedAt = clock.UtcNow,
                    };
                    live.Approvals[a.ProviderRequestId] = req.Id;
                    _approvalIndex[req.Id] = (sessionId, a.ProviderRequestId, taskId);
                    await approvals.SaveAsync(req).ConfigureAwait(false);
                    events.RaiseApprovalChanged(req);
                    if (taskId != null) await TryTransitionAsync(taskId, TaskState.WaitingForApproval, $"waiting for approval: {a.ToolName}").ConfigureAwait(false);
                    break;
                }
            case ApprovalAutoResolved c:
                // Only relevant for a request that was shown to the user: the provider cancelled it, or an "always allow" answer covered it.
                if (live.Approvals.TryRemove(c.ProviderRequestId, out var approvalId))
                {
                    _approvalIndex.TryRemove(approvalId, out _);
                    var resolved = c.Decision switch { ApprovalDecision.Allow or ApprovalDecision.AllowAlways => ApprovalState.Allowed, ApprovalDecision.Deny => ApprovalState.Denied, _ => ApprovalState.Cancelled };
                    if (await approvals.ResolveAsync(approvalId, resolved).ConfigureAwait(false))
                        await PublishApprovalAsync(approvalId).ConfigureAwait(false);
                    if (taskId != null && live.Approvals.IsEmpty) await TryTransitionAsync(taskId, TaskState.Running, null).ConfigureAwait(false);
                }
                break;
        }
    }

    /// <summary>Blocks the provider if the error is of a kind that does.</summary>
    /// <returns>Whether it is.</returns>
    private bool ReportBlock(string providerId, ProviderErrorKind kind)
    {
        switch (kind)
        {
            case ProviderErrorKind.UsageLimit: limits.ReportLimitError(providerId); return true;
            case ProviderErrorKind.Unreachable: limits.ReportUnreachable(providerId); return true;
            default: return false;
        }
    }

    private async Task TryTransitionAsync(string taskId, TaskState to, string? reason)
    {
        // Only while the turn is live: a late approval answer must not mark a task as running that a usage limit has put back in the queue.
        try { events.RaiseTaskChanged(await tasks.TransitionAsync(taskId, to, reason, expectedFrom: TaskStateMachine.ActiveStates).ConfigureAwait(false)); }
        catch (IllegalTransitionException) { /* task already left the expected state */ }
        catch (KeyNotFoundException) { }
    }

    private async Task PublishApprovalAsync(string approvalId)
    {
        var item = (await approvals.ListAsync(false).ConfigureAwait(false)).FirstOrDefault(a => a.Id == approvalId);
        if (item != null) events.RaiseApprovalChanged(item);
    }

    public async Task<ChatMessage> AppendAsync(string sessionId, MessageRole role, string kind, string text, string? metadata = null)
    {
        var msg = new ChatMessage { Id = Ids.New("msg"), SessionId = sessionId, Role = role, Kind = kind, Text = text, MetadataJson = metadata, CreatedAt = clock.UtcNow };
        await sessions.AppendMessageAsync(msg).ConfigureAwait(false);
        events.RaiseMessageAppended(msg);
        return msg;
    }

    /// <summary>
    /// Applies a user decision. Only a Pending approval raised by a still-live session can be answered;
    /// anything else is marked stale and never replayed.
    /// </summary>
    public async Task<bool> ResolveApprovalAsync(string approvalId, ApprovalDecision decision)
    {
        if (!_approvalIndex.TryRemove(approvalId, out var idx) || !_live.TryGetValue(idx.SessionId, out var live))
        {
            if (await approvals.ResolveAsync(approvalId, ApprovalState.Stale).ConfigureAwait(false)) await PublishApprovalAsync(approvalId).ConfigureAwait(false);
            return false;
        }
        var state = decision switch { ApprovalDecision.Allow or ApprovalDecision.AllowAlways => ApprovalState.Allowed, ApprovalDecision.Deny => ApprovalState.Denied, _ => ApprovalState.Cancelled };
        if (!await approvals.ResolveAsync(approvalId, state).ConfigureAwait(false)) return false; // already resolved elsewhere
        live.Approvals.TryRemove(idx.ProviderRequestId, out _);
        var delivered = await live.Session.RespondToApprovalAsync(idx.ProviderRequestId, decision).ConfigureAwait(false);
        await PublishApprovalAsync(approvalId).ConfigureAwait(false);
        if (idx.TaskId != null && live.Approvals.IsEmpty) await TryTransitionAsync(idx.TaskId, TaskState.Running, null).ConfigureAwait(false);
        return delivered;
    }

    public Task InterruptAsync(string sessionId) => _live.TryGetValue(sessionId, out var l) ? l.Session.InterruptAsync() : Task.CompletedTask;

    public async Task CloseAsync(string sessionId)
    {
        if (!_live.TryRemove(sessionId, out var live)) return;
        try
        {
            foreach (var approvalId in live.Approvals.Values)
            {
                _approvalIndex.TryRemove(approvalId, out _);
                if (await approvals.ResolveAsync(approvalId, ApprovalState.Stale).ConfigureAwait(false)) await PublishApprovalAsync(approvalId).ConfigureAwait(false);
            }
        }
        finally
        {
            // Nobody else can end the session's process any more, so not even a failing store may skip this.
            try { await live.Session.DisposeAsync().ConfigureAwait(false); }
            catch (Exception ex) { logger.LogWarning(ex, "Error while closing session {Session}", sessionId); }
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var id in _live.Keys.ToList()) await CloseAsync(id).ConfigureAwait(false);
    }
}
