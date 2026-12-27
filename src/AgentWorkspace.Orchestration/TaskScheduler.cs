using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using AgentWorkspace.Core.Abstractions;
using AgentWorkspace.Core.Domain;
using AgentWorkspace.Core.Providers;
using AgentWorkspace.Core.Tasks;
using AgentWorkspace.Infrastructure;
using AgentWorkspace.Mcp;
using Microsoft.Extensions.Logging;

namespace AgentWorkspace.Orchestration;

public enum RecoveryDecision { Retry, MarkFailed, MarkCompleted, Cancel }

/// <summary>Why a queued task has not been dispatched: a short label for lists and a sentence naming the blocker. Derived on every dispatch pass, never persisted.</summary>
public sealed record QueueWait(string Label, string Detail);

/// <summary>
/// Persistent task scheduler. Owns task state transitions, dependency resolution, concurrency limits, the
/// single-writer policy, cancellation, retries and crash recovery. The model never triggers work through chat text.
/// </summary>
public sealed class TaskScheduler(ITaskStore store, IAgentStore agents, IProjectStore projects, ISessionStore sessions, LiveSessionManager live,
    OrchestrationEvents events, OrchestrationOptions options, GitReader git, INotificationSink notify, ISettingsStore settings, IClock clock,
    IProviderRegistry providers, ProviderLimitTracker limits, ILogger<TaskScheduler> logger, TimeProvider? time = null) : IAsyncDisposable
{
    private sealed class Running
    {
        public required TaskRecord Task { get; init; }
        public required string ProviderId { get; init; }
        public required IReadOnlyList<string> Roots { get; init; }
        /// <summary>Of a background agent: takes no global or project slot.</summary>
        public bool Background { get; init; }
        public CancellationTokenSource Cts { get; } = new();
        public string? CancelReason { get; set; }
        public bool UserInterrupt { get; set; }
        public bool TimedOut { get; set; }
        /// <summary>The user or the time limit has ended this run; it must not be restarted automatically.</summary>
        public bool StopRequested => CancelReason != null || UserInterrupt || TimedOut;
        /// <summary>Set under a lock on this entry together with its removal: from then on nobody reads <see cref="CancelReason"/>.</summary>
        public bool Requeued { get; set; }
        public Task? Completion { get; set; }
    }

    private const string PausedKey = "scheduler.paused";
    private readonly ConcurrentDictionary<string, Running> _running = new();
    private readonly ConcurrentDictionary<string, QueueWait> _waits = new();
    /// <summary>The skipped provider entries last logged per queued task. Used by the dispatch loop only.</summary>
    private readonly Dictionary<string, string> _loggedSkips = [];
    private readonly Channel<bool> _signal = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private readonly CancellationTokenSource _stop = new();
    private Task? _loop;

    public bool Paused { get; private set; }
    public int RunningCount => _running.Count;
    /// <summary>What a queued task is waiting for, or null if it is not queued or nothing blocks it.</summary>
    public QueueWait? WaitReason(string taskId) => _waits.GetValueOrDefault(taskId);
    public event Action<TaskRecord>? TaskFinished;
    public event Action<bool>? PausedChanged;

    public static string Fingerprint(string agentId, string title, string instructions, string workingDirectory, AccessIntent intent) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{agentId}\n{title.Trim()}\n{instructions.Trim()}\n{workingDirectory}\n{intent}")));

    public async Task StartAsync()
    {
        Paused = await settings.GetAsync(PausedKey).ConfigureAwait(false) == "1";
        limits.Changed += OnLimitChanged;
        _loop = Task.Run(LoopAsync);
        Signal();
    }

    public void Signal() => _signal.Writer.TryWrite(true);

    /// <summary>Also raised when a block expires; nothing else wakes the tasks that wait for it.</summary>
    private void OnLimitChanged(string providerId) => Signal();

    private async Task LoopAsync()
    {
        try
        {
            await foreach (var _ in _signal.Reader.ReadAllAsync(_stop.Token).ConfigureAwait(false))
            {
                try { await DispatchOnceAsync().ConfigureAwait(false); }
                catch (Exception ex) { logger.LogError(ex, "Scheduler dispatch failed"); notify.Notify(NotificationSeverity.Error, "Scheduler error", ex.Message, "scheduler"); }
            }
        }
        catch (OperationCanceledException) { }
    }

    // ---------------------------------------------------------------- dispatch

    private async Task DispatchOnceAsync()
    {
        foreach (var t in await store.ListTasksInStatesAsync(TaskState.WaitingForDependency).ConfigureAwait(false))
        {
            var deps = new List<TaskRecord>();
            foreach (var d in t.DependsOn) if (await store.GetTaskAsync(d).ConfigureAwait(false) is { } dep) deps.Add(dep);
            if (deps.FirstOrDefault(d => d.State == TaskState.Cancelled) is { } cancelled)
                await CancelCoreAsync(t, $"dependency {cancelled.Id} was cancelled").ConfigureAwait(false);
            else if (deps.FirstOrDefault(d => d.State == TaskState.Failed) is { } failed)
                await FinishWithoutRunAsync(t, TaskState.Failed, "failed", $"dependency {failed.Id} failed").ConfigureAwait(false);
            else if (deps.All(d => d.State == TaskState.Completed))
            {
                try { events.RaiseTaskChanged(await store.TransitionAsync(t.Id, TaskState.Queued, "dependencies completed", expectedFrom: [TaskState.WaitingForDependency]).ConfigureAwait(false)); }
                catch (IllegalTransitionException) { /* cancelled or held since it was listed; leave it as it is */ }
            }
        }
        var all = await agents.ListAgentsAsync().ConfigureAwait(false);
        AgentDefinition? Of(TaskRecord t) => all.FirstOrDefault(a => a.Id == t.AgentId) is { } template ? AgentOverrides.Effective(template, all, t.ProjectId) : null;
        // The priority of the task counts first. Among equals, foreground agents go before background ones, then the agent's own priority, then age.
        var queued = (await store.ListTasksInStatesAsync(TaskState.Queued).ConfigureAwait(false))
            .Select(t => (Task: t, Agent: Of(t)))
            .OrderByDescending(x => x.Task.Priority).ThenBy(x => x.Agent?.Background == true).ThenByDescending(x => x.Agent?.Priority ?? AgentPriority.Normal).ThenBy(x => x.Task.CreatedAt)
            .Select(x => x.Task).ToList();
        var waits = new Dictionary<string, QueueWait>();
        foreach (var id in _loggedSkips.Keys.Except(queued.Select(t => t.Id)).ToList()) _loggedSkips.Remove(id);
        try { await DispatchQueuedAsync(queued, waits).ConfigureAwait(false); }
        finally { await PublishWaitsAsync(queued, waits).ConfigureAwait(false); }
    }

    /// <summary>Replaces the wait reasons with this pass's result and announces every queued task whose reason changed.</summary>
    private async Task PublishWaitsAsync(List<TaskRecord> queued, Dictionary<string, QueueWait> waits)
    {
        foreach (var id in _waits.Keys) if (!waits.ContainsKey(id)) _waits.TryRemove(id, out _);
        foreach (var t in queued)
        {
            if (!waits.TryGetValue(t.Id, out var w) || (_waits.TryGetValue(t.Id, out var old) && old == w)) continue;
            _waits[t.Id] = w;
            // Re-read so a task cancelled or held meanwhile is not announced with its old state.
            if (await store.GetTaskAsync(t.Id).ConfigureAwait(false) is { State: TaskState.Queued } current) events.RaiseTaskChanged(current);
            else _waits.TryRemove(t.Id, out _);
        }
    }

    private static string Short(string title) => title.Length <= 60 ? title : title[..59] + "…";

    private async Task DispatchQueuedAsync(List<TaskRecord> queued, Dictionary<string, QueueWait> waits)
    {
        if (Paused)
        {
            foreach (var t in queued) waits[t.Id] = new QueueWait("Scheduler paused", "The scheduler is paused; resume it to start this task.");
            return;
        }
        var blockedWriters = new List<(IReadOnlyList<string> Roots, TaskRecord Task)>();
        TaskRecord? exclusiveAhead = null;
        foreach (var t in queued)
        {
            if (_running.ContainsKey(t.Id)) continue;
            // An exclusive task (a benchmark) runs alone. While one runs or waits for the others to finish, nothing else starts.
            if (_running.Values.FirstOrDefault(r => r.Task.Exclusive) is { } measuring)
            {
                waits[t.Id] = new QueueWait("Waiting for exclusive task", $"\"{Short(measuring.Task.Title)}\" runs alone; other tasks start when it has finished.");
                continue;
            }
            if (exclusiveAhead != null)
            {
                waits[t.Id] = new QueueWait("Waiting for exclusive task", $"\"{Short(exclusiveAhead.Title)}\" runs alone and goes first.");
                continue;
            }
            if (t.Exclusive && !_running.IsEmpty)
            {
                exclusiveAhead = t;
                waits[t.Id] = new QueueWait("Waiting for running tasks", $"Runs alone; {_running.Count} running task(s) finish first, and no other task starts meanwhile.");
                continue;
            }
            var agent = await AgentOverrides.GetEffectiveAsync(agents, t.AgentId, t.ProjectId).ConfigureAwait(false);
            var project = await projects.GetAsync(t.ProjectId).ConfigureAwait(false);
            if (agent == null || project == null)
            {
                await FinishWithoutRunAsync(t, TaskState.Failed, "failed", agent == null ? $"agent {t.AgentId} no longer exists" : "project no longer exists").ConfigureAwait(false);
                continue;
            }
            if (!agent.Enabled)
            {
                waits[t.Id] = new QueueWait("Agent disabled", $"{agent.Name} is disabled. Enable it in Settings > Agents, or cancel the task.");
                continue;
            }
            // Tasks of background agents take no global or project slot: they must not hold up foreground work. The limit of their provider applies.
            var background = agent.Background;
            var foreground = _running.Values.Count(r => !r.Background);
            if (!background && foreground >= options.GlobalConcurrency)
            {
                waits[t.Id] = new QueueWait("Waiting for free slot", $"All {options.GlobalConcurrency} global task slots are in use.");
                continue;
            }
            var session = t.WorkerSessionId != null ? await sessions.GetSessionAsync(t.WorkerSessionId).ConfigureAwait(false) : null;
            var choice = FallbackSelector.Choose(agent, session, preferSessionProvider: t.ContinuesTaskId != null, providers, limits);
            LogSkipped(t.Id, agent.Id, string.Join("; ", choice.Skipped.Select(x => $"{x.ProviderId}: {x.Problem}")));
            if (choice.Entry is not { } chosen)
            {
                if (choice.Blocked.Count > 0)
                {
                    var now = clock.UtcNow;
                    var unreachable = choice.Blocked.Count(b => limits.BlockKind(b.ProviderId) == ProviderBlockKind.Unreachable);
                    var problem = unreachable == 0 ? "at usage limit" : unreachable == choice.Blocked.Count ? "unreachable" : "unreachable or at usage limit";
                    waits[t.Id] = new QueueWait($"{(agent.Fallbacks.Count == 0 ? "Provider" : "All providers")} {problem}",
                        string.Join(", ", choice.Blocked.Select(b => $"{b.ProviderId} until {FallbackSelector.FormatUntil(b.Until, now)}")));
                }
                else
                {
                    notify.Notify(NotificationSeverity.Error, $"{agent.Name}: no usable provider", choice.PrimaryProblem!, agent.ProviderId);
                    await FinishWithoutRunAsync(t, TaskState.Failed, "failed", choice.PrimaryProblem!).ConfigureAwait(false);
                }
                continue;
            }
            // From here on the agent is the one that runs: its provider, model and effort are those of the chosen entry.
            agent = agent with { ProviderId = chosen.ProviderId, Model = chosen.Model, Effort = chosen.Effort };
            var active = _running.Values.ToList();
            var providerLimit = options.ProviderLimit(agent.ProviderId);
            if (active.Count(r => string.Equals(r.ProviderId, agent.ProviderId, StringComparison.OrdinalIgnoreCase)) >= providerLimit)
            {
                waits[t.Id] = new QueueWait("Waiting for free slot", $"Provider {agent.ProviderId} already runs {providerLimit} task(s), its limit.");
                continue;
            }
            if (active.FirstOrDefault(r => r.Task.AgentId == agent.Id) is { } sameAgent && active.Count(r => r.Task.AgentId == agent.Id) >= Math.Max(1, agent.MaxConcurrency))
            {
                waits[t.Id] = new QueueWait("Waiting for agent", $"{agent.Name} is busy with \"{Short(sameAgent.Task.Title)}\".");
                continue;
            }
            if (!background && active.Count(r => !r.Background && r.Task.ProjectId == project.Id) >= options.PerProjectConcurrency)
            {
                waits[t.Id] = new QueueWait("Waiting for free slot", $"This project already runs {options.PerProjectConcurrency} task(s), its limit.");
                continue;
            }
            var roots = project.AllDirectories.ToList();
            // A stable-snapshot reader must not jump ahead of a writer that is already waiting for the same roots.
            if (t.Intent == AccessIntent.Read && t.RequiresStableSnapshot && blockedWriters.FirstOrDefault(b => RootsOverlap(b.Roots, roots)).Task is { } ahead)
            {
                waits[t.Id] = new QueueWait("Waiting for writer", $"Needs a stable snapshot; the queued writer \"{Short(ahead.Title)}\" goes first.");
                continue;
            }
            if (active.FirstOrDefault(r => Conflicts(t, roots, r)) is { } blocker)
            {
                var writerRuns = blocker.Task.Intent == AccessIntent.Write;
                waits[t.Id] = writerRuns
                    ? new QueueWait("Waiting for writer", $"{(t.Intent == AccessIntent.Write ? "Only one writer at a time" : "Needs a stable snapshot")}; the writer \"{Short(blocker.Task.Title)}\" is still running.")
                    : new QueueWait("Waiting for review", $"\"{Short(blocker.Task.Title)}\" needs a stable snapshot and is still running.");
                if (t.Intent == AccessIntent.Write) blockedWriters.Add((roots, t));
                continue;
            }
            await DispatchAsync(t, agent, choice.ReusesSession ? session : null, project, roots).ConfigureAwait(false);
            // Nothing may start beside an exclusive task, in this pass either.
            if (t.Exclusive && _running.ContainsKey(t.Id)) exclusiveAhead = t;
        }
    }

    /// <summary>A dispatch pass runs often, so the skipped entries of a task are logged only when they change.</summary>
    private void LogSkipped(string taskId, string agentId, string skipped)
    {
        if (skipped.Length == 0) { _loggedSkips.Remove(taskId); return; }
        if (_loggedSkips.GetValueOrDefault(taskId) == skipped) return;
        _loggedSkips[taskId] = skipped;
        logger.LogWarning("Task {Task}: skipped providers of agent {Agent}: {Skipped}", taskId, agentId, skipped);
    }

    private static bool RootsOverlap(IReadOnlyList<string> a, IReadOnlyList<string> b) => a.Any(x => b.Any(y => PathCanonicalizer.Overlaps(x, y)));

    private bool Conflicts(TaskRecord t, IReadOnlyList<string> roots, Running r)
    {
        if (!RootsOverlap(roots, r.Roots)) return false;
        var tw = t.Intent == AccessIntent.Write; var rw = r.Task.Intent == AccessIntent.Write;
        if (tw && rw) return !(options.AllowParallelWriters && ScopesDisjoint(t, r.Task));
        if (tw && r.Task.RequiresStableSnapshot) return true;
        if (t.RequiresStableSnapshot && rw) return true;
        return false;
    }

    /// <summary>Both scopes must be explicit and must not overlap. Scopes are advisory unless a sandbox enforces them.</summary>
    public static bool ScopesDisjoint(TaskRecord a, TaskRecord b)
    {
        if (a.FileScope.Count == 0 || b.FileScope.Count == 0) return false;
        static IEnumerable<string> Full(TaskRecord t) => t.FileScope.Select(s => PathCanonicalizer.Canonicalize(Path.IsPathRooted(s) ? s : Path.Combine(t.WorkingDirectory, s)));
        var fa = Full(a).ToList(); var fb = Full(b).ToList();
        return !fa.Any(x => fb.Any(y => PathCanonicalizer.Overlaps(x, y)));
    }

    /// <param name="agent">The agent with provider, model and effort of the chosen entry.</param>
    /// <param name="session">The session to continue, or null to start a new one, which then replaces the task's worker session.</param>
    private async Task DispatchAsync(TaskRecord t, AgentDefinition agent, AgentSessionRecord? session, Project project, IReadOnlyList<string> roots)
    {
        var entry = new Running { Task = t, ProviderId = agent.ProviderId, Roots = roots, Background = agent.Background };
        if (!_running.TryAdd(t.Id, entry)) return;
        try
        {
            var wf = await store.GetWorkflowAsync(t.WorkflowId).ConfigureAwait(false) ?? throw new InvalidOperationException("workflow missing");
            if (session == null)
            {
                var now = clock.UtcNow;
                session = new AgentSessionRecord
                {
                    Id = Ids.New("ses"), ProjectId = project.Id, AgentId = agent.Id, ProviderId = agent.ProviderId, Kind = SessionKind.Worker, Title = $"{agent.Name}: {t.Title}",
                    ParentSessionId = wf.CoordinatorSessionId, CreatedAt = now, UpdatedAt = now,
                };
                await sessions.UpsertSessionAsync(session).ConfigureAwait(false);
                events.RaiseSessionChanged(session);
            }
            var cut = (await store.ListAttemptsAsync(t.Id).ConfigureAwait(false)).LastOrDefault() is { LimitCut: true } last ? last : null;
            var cutProvider = cut?.LocalSessionId is { } cutSession ? (await sessions.GetSessionAsync(cutSession).ConfigureAwait(false))?.ProviderId : null;
            // The Running transition and the attempt are persisted BEFORE any provider process is started.
            var running = await store.TransitionAsync(t.Id, TaskState.Running, null, x => x with { WorkerSessionId = session.Id }).ConfigureAwait(false);
            var attempt = await store.CreateAttemptAsync(t.Id).ConfigureAwait(false);
            running = running with { AttemptCount = attempt.Number };
            events.RaiseTaskChanged(running);
            if (cut != null) notify.Notify(NotificationSeverity.Warning, cut.UnreachableCut ? "Task restarted after unreachable provider" : "Task restarted after usage limit", $"{t.Title}: {cutProvider ?? "unknown"} → {agent.ProviderId}", agent.ProviderId);
            entry.Completion = Task.Run(() => RunTaskAsync(entry, running, attempt, agent, project, session, wf, cut));
        }
        catch (Exception ex)
        {
            _running.TryRemove(t.Id, out _);
            logger.LogError(ex, "Failed to dispatch task {Task}", t.Id);
            notify.Notify(NotificationSeverity.Error, "Task could not be dispatched", ex.Message, "scheduler");
        }
    }

    /// <summary>Errors that block the provider for a while, so that the task moves on to another one or waits.</summary>
    private static bool IsBlockingKind(ProviderErrorKind kind) => kind is ProviderErrorKind.UsageLimit or ProviderErrorKind.Unreachable;

    /// <param name="cut">The previous attempt, if a usage limit or an unreachable provider cut it off.</param>
    private async Task RunTaskAsync(Running entry, TaskRecord t, TaskAttempt attempt, AgentDefinition agent, Project project, AgentSessionRecord session, WorkflowRecord wf, TaskAttempt? cut)
    {
        var timeoutReason = $"task timeout of {wf.Budget.TaskTimeoutMinutes} minutes exceeded; the turn was interrupted";
        var observed = new HashSet<string>(PathCanonicalizer.Comparer);
        var finalState = TaskState.Failed; string status = "failed"; string? reason = null; string finalText = ""; string? providerSessionId = null;
        ProviderErrorKind? limitError = null, limitCut = null; // blocking kinds only
        var before = new Dictionary<string, Dictionary<string, string>>();
        try
        {
            if (t.Intent == AccessIntent.Write)
                foreach (var root in entry.Roots) before[root] = await git.SnapshotAsync(root, entry.Cts.Token).ConfigureAwait(false);

            var provider = await live.EnsureStartedAsync(session, agent, project, coordinator: false, mcp: null, TimeSpan.FromMinutes(wf.Budget.TaskIdleTimeoutMinutes), entry.Cts.Token).ConfigureAwait(false);
            providerSessionId = provider.ProviderSessionId;
            attempt = attempt with { State = AttemptState.Running, LocalSessionId = session.Id, ProviderSessionId = providerSessionId, ProcessId = provider.Process?.Pid, ProcessStartTime = provider.Process?.StartTimeUtc };
            await store.UpdateAttemptAsync(attempt).ConfigureAwait(false);

            var prereqs = new List<(TaskRecord, TaskResult?)>();
            foreach (var d in t.DependsOn)
                if (await store.GetTaskAsync(d).ConfigureAwait(false) is { } dt) prereqs.Add((dt, await store.GetLatestResultAsync(d).ConfigureAwait(false)));
            // Only the source task's own session surely knows what a follow-up refers to. Any other gets it as text, on a retry again: a provider
            // session ID does not prove that an earlier prompt was received.
            (TaskRecord, TaskResult?)? continues = null;
            if (t.ContinuesTaskId != null && await store.GetTaskAsync(t.ContinuesTaskId).ConfigureAwait(false) is { } source && source.WorkerSessionId != session.Id)
                continues = (source, await store.GetLatestResultAsync(source.Id).ConfigureAwait(false));
            var prompt = Prompts.WorkerTask(t, prereqs, cut, continues);
            await live.AppendAsync(session.Id, MessageRole.Orchestrator, "message", prompt).ConfigureAwait(false);

            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(Math.Max(1, wf.Budget.TaskTimeoutMinutes)), time ?? TimeProvider.System);
            using var reg = timeout.Token.Register(() => { entry.TimedOut = true; entry.Cts.Cancel(); });
            var done = await live.RunTurnAsync(session.Id, prompt, t.Id, entry.Cts.Token, e =>
            {
                if (e is FileOperationObserved f) lock (observed) observed.Add(f.Path);
                if (e is SessionStarted s) providerSessionId = s.ProviderSessionId;
                if (e is ProviderError pe && IsBlockingKind(pe.Kind)) limitError ??= pe.Kind;
            }).ConfigureAwait(false);
            finalText = done.FinalText;
            providerSessionId = live.ProviderSessionIdOf(session.Id) ?? providerSessionId;
            limitCut = done.Outcome == TurnOutcome.Failed ? limitError : null;
            switch (done.Outcome)
            {
                case TurnOutcome.Completed: finalState = TaskState.Completed; status = "completed"; break;
                case TurnOutcome.Interrupted when entry.TimedOut: finalState = TaskState.Failed; status = "failed"; reason = timeoutReason; break;
                case TurnOutcome.Interrupted when entry.CancelReason != null: finalState = TaskState.Cancelled; status = "cancelled"; reason = entry.CancelReason; break;
                case TurnOutcome.Interrupted: finalState = TaskState.Interrupted; status = "interrupted"; reason = entry.UserInterrupt ? "interrupted by the user" : done.Error ?? "interrupted"; break;
                default: finalState = TaskState.Failed; status = "failed"; reason = done.Error ?? "provider turn failed"; break;
            }
        }
        catch (ProviderException ex) when (IsBlockingKind(ex.Kind))
        {
            // No notification: the limit tracker sends its own.
            reason = ex.Message;
            limitCut = ex.Kind;
        }
        catch (ProviderException ex)
        {
            reason = ex.Message;
            notify.Notify(NotificationSeverity.Error, $"{agent.Name}: {ex.Kind}", ex.Message, agent.ProviderId);
        }
        catch (OperationCanceledException)
        {
            if (entry.CancelReason != null) { finalState = TaskState.Cancelled; status = "cancelled"; reason = entry.CancelReason; }
            else if (entry.TimedOut) reason = "task timeout exceeded before the provider turn started";
            else { finalState = TaskState.Interrupted; status = "interrupted"; reason = entry.UserInterrupt ? "interrupted by the user" : "interrupted"; }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Task {Task} crashed", t.Id);
            reason = "internal error: " + ex.Message;
        }

        try
        {
            if (t.Intent == AccessIntent.Write)
                foreach (var root in entry.Roots)
                {
                    var after = await git.SnapshotAsync(root).ConfigureAwait(false);
                    if (before.TryGetValue(root, out var b))
                        foreach (var rel in GitReader.DiffSnapshots(b, after)) observed.Add(Path.GetFullPath(Path.Combine(root, rel)));
                }
            if (limitCut is { } kind)
            {
                if (!entry.StopRequested && t.LimitRestarts < options.MaxUsageLimitRestarts
                    && await TryRequeueAfterLimitCutAsync(entry, t, kind, attempt with { LocalSessionId = session.Id, ProviderSessionId = providerSessionId, ObservedChangedFiles = observed.Order(StringComparer.Ordinal).ToList() }).ConfigureAwait(false))
                    return;
                // A stop that was asked for, or the time limit, wins over the block of the provider.
                if (entry.CancelReason != null) { finalState = TaskState.Cancelled; status = "cancelled"; reason = entry.CancelReason; }
                else if (entry.UserInterrupt) { finalState = TaskState.Interrupted; status = "interrupted"; reason = "interrupted by the user"; }
                else if (entry.TimedOut) reason = timeoutReason;
                else
                {
                    reason = $"{CutError(kind, agent.ProviderId)}; gave up after {options.MaxUsageLimitRestarts} automatic restarts";
                    notify.Notify(NotificationSeverity.Error, $"{agent.Name}: {kind}", reason, agent.ProviderId);
                }
            }
            // The provider's error raised no notification because the task might have been restarted. Providers report a turn that was asked to
            // stop as interrupted, so this does not depend on limitCut.
            if (limitError != null && reason == timeoutReason) notify.Notify(NotificationSeverity.Error, $"{agent.Name}: {ProviderErrorKind.Timeout}", reason, agent.ProviderId);
            observed.UnionWith(await FilesOfCutAttemptsAsync(t.Id).ConfigureAwait(false));
            var (summary, evidence, files, verification, limitations) = ResultParser.Parse(finalText);
            if (status != "completed" && reason != null) summary = summary.Length > 0 ? $"{reason}\n\n{summary}" : reason;
            var result = new TaskResult
            {
                TaskId = t.Id, AttemptId = attempt.Id, Status = status, Summary = summary, Evidence = evidence, ClaimedChangedFiles = files, ObservedChangedFiles = observed.Order(StringComparer.Ordinal).ToList(),
                Verification = verification, Limitations = limitations, ProviderSessionId = providerSessionId, FullOutput = finalText, CreatedAt = clock.UtcNow,
            };
            await store.UpdateAttemptAsync(attempt with
            {
                State = finalState switch { TaskState.Completed => AttemptState.Completed, TaskState.Cancelled => AttemptState.Cancelled, TaskState.Interrupted => AttemptState.Interrupted, _ => AttemptState.Failed },
                ProviderSessionId = providerSessionId, Error = status == "completed" ? null : reason, FinishedAt = clock.UtcNow,
            }).ConfigureAwait(false);
            await store.SaveResultAsync(result, t.WorkflowId).ConfigureAwait(false);
            var finished = await store.TransitionAsync(t.Id, finalState, reason).ConfigureAwait(false);
            if (options.CloseWorkerSessionsAfterTask) await live.CloseAsync(session.Id).ConfigureAwait(false);
            _running.TryRemove(t.Id, out _);
            events.RaiseTaskChanged(finished);
            if (finalState == TaskState.Cancelled) await CancelDependentsAsync(finished).ConfigureAwait(false);
            RaiseFinished(finished);
        }
        catch (Exception ex)
        {
            _running.TryRemove(t.Id, out _);
            logger.LogError(ex, "Failed to finalize task {Task}", t.Id);
            notify.Notify(NotificationSeverity.Error, "Task result could not be saved", ex.Message, "scheduler");
        }
        finally { entry.Cts.Dispose(); Signal(); }
    }

    private static string CutError(ProviderErrorKind kind, string providerId) =>
        (kind == ProviderErrorKind.Unreachable ? TaskAttempt.UnreachableError : "usage limit reached on ") + providerId;

    /// <summary>
    /// Closes an attempt that a usage limit or an unreachable provider ended and puts its task back in the queue. The task is not finished: no result, no delivery, no
    /// <see cref="TaskFinished"/>. The caller signals the scheduler afterwards.
    /// </summary>
    /// <returns>False if a stop was requested meanwhile. The task is then unchanged and the caller finishes it, overwriting the attempt.</returns>
    private async Task<bool> TryRequeueAfterLimitCutAsync(Running entry, TaskRecord t, ProviderErrorKind kind, TaskAttempt attempt)
    {
        // Even if worker sessions are kept after a task: the cut-off conversation is never resumed. Ending the process can take seconds, so this
        // comes before the decision below; a failure must not keep the task from being restarted.
        try { await live.CloseAsync(attempt.LocalSessionId!).ConfigureAwait(false); }
        catch (Exception ex) { logger.LogWarning(ex, "Error while closing the cut-off session of task {Task}", t.Id); }
        var now = clock.UtcNow;
        var unreachable = kind == ProviderErrorKind.Unreachable;
        var resets = limits.BlockedUntil(entry.ProviderId) is { } until ? $" ({(unreachable ? "blocked until" : "resets")} {FallbackSelector.FormatUntil(until, now)})" : "";
        await store.UpdateAttemptAsync(attempt with { State = AttemptState.Failed, LimitCut = true, Error = CutError(kind, entry.ProviderId) + resets, FinishedAt = now }).ConfigureAwait(false);
        // The last point at which a stop prevents the restart. A later cancel is still carried out below; a later interrupt finds the task queued, where it has no effect.
        lock (entry) { if (entry.StopRequested) return false; }
        TaskRecord? queued = null;
        try
        {
            queued = await store.TransitionAsync(t.Id, TaskState.Queued, $"restarted after {(unreachable ? "endpoint unreachable" : "usage limit")} on {entry.ProviderId}",
                x => x with { WorkerSessionId = null, LimitRestarts = x.LimitRestarts + 1 }, TaskStateMachine.ActiveStates).ConfigureAwait(false);
            events.RaiseTaskChanged(queued); // before the entry is removed, so the event of the next dispatch cannot overtake it
        }
        catch (IllegalTransitionException) { /* the task is no longer active; leave it as it is */ }
        string? cancelReason;
        lock (entry)
        {
            cancelReason = entry.CancelReason;
            if (cancelReason == null) { entry.Requeued = true; _running.TryRemove(t.Id, out _); }
        }
        if (cancelReason == null) return true;
        // Cancelled while it was being requeued. The entry is still there, so the scheduler has not touched the task.
        if (queued != null) await CancelDependentsAsync(await FinishWithoutRunAsync(queued, TaskState.Cancelled, "cancelled", cancelReason).ConfigureAwait(false)).ConfigureAwait(false);
        _running.TryRemove(t.Id, out _);
        return true;
    }

    /// <summary>Files changed by attempts that a usage limit or an unreachable provider cut off; those attempts have no result of their own.</summary>
    private async Task<IReadOnlyList<string>> FilesOfCutAttemptsAsync(string taskId) =>
        (await store.ListAttemptsAsync(taskId).ConfigureAwait(false)).Where(a => a.LimitCut).SelectMany(a => a.ObservedChangedFiles)
            .Distinct(PathCanonicalizer.Comparer).Order(StringComparer.Ordinal).ToList();

    private void RaiseFinished(TaskRecord t)
    {
        try { TaskFinished?.Invoke(t); } catch (Exception ex) { logger.LogError(ex, "TaskFinished handler failed"); }
    }

    // ---------------------------------------------------------------- commands

    /// <summary>Created -> Queued or WaitingForDependency.</summary>
    public async Task<TaskRecord> ScheduleAsync(TaskRecord t)
    {
        if (t.State != TaskState.Created) return t;
        var to = t.DependsOn.Count > 0 ? TaskState.WaitingForDependency : TaskState.Queued;
        var n = await store.TransitionAsync(t.Id, to, expectedFrom: [t.State]).ConfigureAwait(false);
        events.RaiseTaskChanged(n);
        Signal();
        return n;
    }

    public async Task<TaskRecord> CancelAsync(string taskId, string reason)
    {
        var t = await store.GetTaskAsync(taskId).ConfigureAwait(false) ?? throw new ToolException("not_found", "No such task.");
        if (t.IsTerminal) return t;
        return await CancelCoreAsync(t, reason).ConfigureAwait(false);
    }

    private async Task<TaskRecord> CancelCoreAsync(TaskRecord t, string reason)
    {
        // The task can be dispatched or requeued at any time meanwhile. Whenever that shows, look again.
        while (true)
        {
            t = await store.GetTaskAsync(t.Id).ConfigureAwait(false) ?? t;
            if (_running.TryGetValue(t.Id, out var r))
            {
                lock (r) { if (r.Requeued) continue; r.CancelReason = reason; }
                // Graceful: the session interrupts the provider turn; the pump terminates only the owned process if that fails.
                try { r.Cts.Cancel(); } catch (ObjectDisposedException) { }
                return t;
            }
            if (t.IsTerminal) return t;
            // Only from the state read above: a task dispatched since then has a worker that must be stopped. An active task without
            // an entry has lost its runner (its end could not be saved) and is cancelled here as well.
            var n = await FinishWithoutRunAsync(t, TaskState.Cancelled, "cancelled", reason, [t.State]).ConfigureAwait(false);
            if (n.State != TaskState.Cancelled) continue;
            await CancelDependentsAsync(n).ConfigureAwait(false);
            return n;
        }
    }

    private async Task CancelDependentsAsync(TaskRecord t)
    {
        foreach (var d in (await store.ListTasksAsync(t.WorkflowId).ConfigureAwait(false)).Where(x => !x.IsTerminal && x.DependsOn.Contains(t.Id)))
            await CancelCoreAsync(d, $"dependency {t.Id} was cancelled").ConfigureAwait(false);
    }

    /// <summary>Moves a task that never started (or is not running) to a terminal state and records a result so the coordinator is informed.</summary>
    /// <returns>The task as it is now; in another state than <paramref name="state"/> if the transition was refused.</returns>
    private async Task<TaskRecord> FinishWithoutRunAsync(TaskRecord t, TaskState state, string status, string reason, IReadOnlyCollection<TaskState>? expectedFrom = null)
    {
        TaskRecord n;
        try { n = await store.TransitionAsync(t.Id, state, reason, expectedFrom: expectedFrom).ConfigureAwait(false); }
        catch (IllegalTransitionException) { return await store.GetTaskAsync(t.Id).ConfigureAwait(false) ?? t; }
        var attempt = await store.CreateAttemptAsync(t.Id).ConfigureAwait(false);
        await store.UpdateAttemptAsync(attempt with { State = state == TaskState.Cancelled ? AttemptState.Cancelled : AttemptState.Failed, Error = reason, FinishedAt = clock.UtcNow }).ConfigureAwait(false);
        var cut = (await store.ListAttemptsAsync(t.Id).ConfigureAwait(false)).LastOrDefault(a => a.LimitCut);
        await store.SaveResultAsync(new TaskResult
        {
            TaskId = t.Id, AttemptId = attempt.Id, Status = status, Summary = reason, ObservedChangedFiles = await FilesOfCutAttemptsAsync(t.Id).ConfigureAwait(false),
            Limitations = cut == null ? "The task did not run." : $"This attempt did not run; an earlier one was cut off {(cut.UnreachableCut ? "because the provider was unreachable" : "by a usage limit")}.", CreatedAt = clock.UtcNow,
        }, t.WorkflowId).ConfigureAwait(false);
        n = n with { AttemptCount = attempt.Number };
        events.RaiseTaskChanged(n);
        RaiseFinished(n);
        Signal();
        return n;
    }

    /// <summary>User-requested interrupt of a running task: the task becomes Interrupted and needs an explicit decision.</summary>
    public Task InterruptAsync(string taskId)
    {
        if (_running.TryGetValue(taskId, out var r)) { lock (r) r.UserInterrupt = true; try { r.Cts.Cancel(); } catch (ObjectDisposedException) { } }
        return Task.CompletedTask;
    }

    /// <summary>Explicit retry. Never automatic; the one exception is the restart after a usage limit or an unreachable provider, which does not come through here (<see cref="TryRequeueAfterLimitCutAsync"/>). <paramref name="userDecision"/> is true only for actions taken by the user in the UI.</summary>
    public async Task<TaskRecord> RetryAsync(string taskId, string? additionalInstructions, bool userDecision)
    {
        var t = await store.GetTaskAsync(taskId).ConfigureAwait(false) ?? throw new ToolException("not_found", "No such task.");
        if (t.State is not (TaskState.Failed or TaskState.Cancelled or TaskState.Interrupted))
            throw new ToolException("invalid_state", $"Only failed, cancelled or interrupted tasks can be retried; this task is {t.State}.");
        if (t.State == TaskState.Interrupted && t.Intent == AccessIntent.Write && !userDecision)
            throw new ToolException("recovery_decision_required", "This write task was interrupted and may have partially applied changes. The user must inspect the changes and decide (retry, mark failed, mark completed or cancel) in the task monitor. Use request_user_input to ask.");
        var wf = await store.GetWorkflowAsync(t.WorkflowId).ConfigureAwait(false);
        if (!userDecision && wf != null && t.CountedAttempts >= wf.Budget.MaxAttemptsPerTask)
            throw new ToolException("attempt_budget_exceeded", $"Task {t.Id} already used {t.CountedAttempts} of {wf.Budget.MaxAttemptsPerTask} attempts. This is a repeated failure cycle. Change the approach, or ask the user (request_user_input) to deliberately allow more attempts.");
        var to = t.DependsOn.Count > 0 ? TaskState.WaitingForDependency : TaskState.Queued;
        var n = await store.TransitionAsync(t.Id, to, userDecision ? "retry requested by user" : "retry requested by coordinator",
            x => string.IsNullOrWhiteSpace(additionalInstructions) ? x : x with { Instructions = x.Instructions + "\n\n## Additional instructions for this retry\n" + additionalInstructions.Trim() }, [t.State]).ConfigureAwait(false);
        events.RaiseTaskChanged(n);
        Signal();
        return n;
    }

    /// <summary>Explicit user decision for an Interrupted task. Changes on disk are never reverted automatically.</summary>
    public async Task<TaskRecord> ResolveInterruptedAsync(string taskId, RecoveryDecision decision)
    {
        var t = await store.GetTaskAsync(taskId).ConfigureAwait(false) ?? throw new ToolException("not_found", "No such task.");
        if (t.State != TaskState.Interrupted) throw new ToolException("invalid_state", $"Task is {t.State}, not Interrupted.");
        if (decision == RecoveryDecision.Retry) return await RetryAsync(taskId, "The previous attempt was interrupted and may have left partial changes. Inspect the current state of the files before continuing.", true).ConfigureAwait(false);
        var (state, note) = decision switch
        {
            RecoveryDecision.MarkCompleted => (TaskState.Completed, "marked completed by the user after an interruption"),
            RecoveryDecision.Cancel => (TaskState.Cancelled, "cancelled by the user after an interruption"),
            _ => (TaskState.Failed, "marked failed by the user after an interruption"),
        };
        var n = await store.TransitionAsync(t.Id, state, note).ConfigureAwait(false);
        var attempt = await store.CreateAttemptAsync(t.Id).ConfigureAwait(false);
        await store.UpdateAttemptAsync(attempt with { State = state == TaskState.Completed ? AttemptState.Completed : state == TaskState.Cancelled ? AttemptState.Cancelled : AttemptState.Failed, Error = note, FinishedAt = clock.UtcNow }).ConfigureAwait(false);
        await store.SaveResultAsync(new TaskResult { TaskId = t.Id, AttemptId = attempt.Id, Status = state.ToString().ToLowerInvariant(), Summary = "User recovery decision: " + note, ObservedChangedFiles = await FilesOfCutAttemptsAsync(t.Id).ConfigureAwait(false), Limitations = "No worker output for this decision; verify the workspace state independently.", CreatedAt = clock.UtcNow }, t.WorkflowId).ConfigureAwait(false);
        events.RaiseTaskChanged(n);
        if (state == TaskState.Cancelled) await CancelDependentsAsync(n).ConfigureAwait(false);
        RaiseFinished(n);
        Signal();
        return n;
    }

    public async Task<TaskRecord> HoldAsync(string taskId)
    {
        var n = await store.TransitionAsync(taskId, TaskState.Paused, "held by the user").ConfigureAwait(false);
        events.RaiseTaskChanged(n); return n;
    }

    public async Task<TaskRecord> ReleaseAsync(string taskId)
    {
        var t = await store.GetTaskAsync(taskId).ConfigureAwait(false) ?? throw new ToolException("not_found", "No such task.");
        // Other states can be requeued too, but only by the scheduler itself: from here a running task would be dispatched twice.
        if (t.State != TaskState.Paused) throw new ToolException("invalid_state", $"Only paused tasks can be released; this task is {t.State}.");
        var n = await store.TransitionAsync(taskId, t.DependsOn.Count > 0 ? TaskState.WaitingForDependency : TaskState.Queued, "released by the user", expectedFrom: [t.State]).ConfigureAwait(false);
        events.RaiseTaskChanged(n); Signal(); return n;
    }

    /// <summary>Pause stops dispatching new work. Running provider turns continue; processes are never suspended.</summary>
    public async Task SetPausedAsync(bool paused)
    {
        Paused = paused;
        await settings.SetAsync(PausedKey, paused ? "1" : "0").ConfigureAwait(false);
        PausedChanged?.Invoke(paused);
        Signal(); // also when pausing: queued tasks then show that the scheduler is paused
    }

    // ---------------------------------------------------------------- recovery

    /// <summary>
    /// Startup reconciliation. Attempts that were live when the application exited are never rerun automatically:
    /// owned orphan processes are terminated (PID + start time must match), tasks become Interrupted and wait for a decision.
    /// </summary>
    public async Task<int> RecoverAsync()
    {
        var count = 0;
        foreach (var a in await store.ListUnfinishedAttemptsAsync().ConfigureAwait(false))
        {
            if (a.ProcessId is { } pid && a.ProcessStartTime is { } start && ProcessHost.TryKillOwned(pid, start))
                logger.LogWarning("Terminated orphaned provider process {Pid} of attempt {Attempt}", pid, a.Id);
            await store.UpdateAttemptAsync(a with { State = AttemptState.Interrupted, Error = "application exited while the attempt was running", FinishedAt = clock.UtcNow }).ConfigureAwait(false);
        }
        foreach (var t in await store.ListTasksInStatesAsync(TaskState.Running, TaskState.WaitingForApproval, TaskState.WaitingForInput).ConfigureAwait(false))
        {
            var reason = t.Intent == AccessIntent.Write
                ? "The application exited while this write task was running. Changes may be partially applied. Inspect the workspace and decide how to proceed; nothing was rerun or reverted."
                : "The application exited while this task was running. It was not rerun automatically.";
            var n = await store.TransitionAsync(t.Id, TaskState.Interrupted, reason).ConfigureAwait(false);
            var last = (await store.ListAttemptsAsync(t.Id).ConfigureAwait(false)).LastOrDefault();
            if (last != null)
                await store.SaveResultAsync(new TaskResult { TaskId = t.Id, AttemptId = last.Id, Status = "interrupted", Summary = reason, Limitations = "No worker report exists for this attempt.", ObservedChangedFiles = await FilesOfCutAttemptsAsync(t.Id).ConfigureAwait(false), ProviderSessionId = last.ProviderSessionId, CreatedAt = clock.UtcNow }, t.WorkflowId).ConfigureAwait(false);
            events.RaiseTaskChanged(n);
            count++;
        }
        var ambiguous = await store.MarkDeliveringAsAmbiguousAsync().ConfigureAwait(false);
        if (count > 0 || ambiguous > 0)
            notify.Notify(NotificationSeverity.Warning, "Recovered after an unclean shutdown", $"{count} task(s) were marked Interrupted and need a decision. {ambiguous} result delivery(ies) are ambiguous and will be redelivered marked as such.", "recovery");
        return count;
    }

    private int _disposed;
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        limits.Changed -= OnLimitChanged;
        _stop.Cancel();
        _signal.Writer.TryComplete();
        if (_loop != null) try { await _loop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch (Exception) { }
        // On orderly shutdown running turns are interrupted; their tasks end up Interrupted (never silently rerun).
        foreach (var r in _running.Values) { r.UserInterrupt = true; try { r.Cts.Cancel(); } catch (ObjectDisposedException) { } }
        var pending = _running.Values.Select(r => r.Completion).Where(c => c != null).Cast<Task>().ToArray();
        if (pending.Length > 0) try { await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(25)).ConfigureAwait(false); } catch (Exception) { }
        _stop.Dispose();
    }
}
