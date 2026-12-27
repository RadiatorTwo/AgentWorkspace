using AgentWorkspace.Core.Domain;
using AgentWorkspace.Core.Permissions;
using AgentWorkspace.Core.Providers;
using AgentWorkspace.Core.Tasks;

namespace AgentWorkspace.Orchestration;

public sealed class OrchestrationOptions
{
    public int GlobalConcurrency { get; set; } = 4;
    public int PerProviderConcurrency { get; set; } = 3;
    /// <summary>Limits of single providers, by provider ID. A provider stands for one inference resource: every agent that uses it shares the limit.</summary>
    public IReadOnlyDictionary<string, int> ProviderConcurrency { get; set; } = new Dictionary<string, int>();
    /// <summary>How many tasks may run on the provider at once.</summary>
    public int ProviderLimit(string providerId) =>
        ProviderConcurrency.FirstOrDefault(p => string.Equals(p.Key, providerId, StringComparison.OrdinalIgnoreCase)) is { Key: not null, Value: var limit } ? Math.Max(1, limit) : PerProviderConcurrency;
    /// <summary>complete_workflow is refused while a completed write task has not been followed by a completed review of another agent.</summary>
    public bool RequireIndependentReview { get; set; }
    public int PerProjectConcurrency { get; set; } = 4;
    /// <summary>Parallel writers on overlapping roots, only with explicitly disjoint file scopes. Off unless the user opts in. Scopes are advisory.</summary>
    public bool AllowParallelWriters { get; set; }
    /// <summary>Upper bound for wait_for_task(s) so a tool call never outlives provider tool timeouts.</summary>
    public int MaxWaitSeconds { get; set; } = 50;
    public bool CloseWorkerSessionsAfterTask { get; set; } = true;
    /// <summary>Budget given to newly created workflows. Budgets stop runaway loops; they are not round limits.</summary>
    public WorkflowBudget DefaultBudget { get; set; } = new();
    /// <summary>How long a provider counts as blocked by its usage limit when it reports no usable reset time.</summary>
    public TimeSpan UsageLimitCooldown { get; set; } = TimeSpan.FromMinutes(15);
    /// <summary>How long a provider counts as blocked after its endpoint could not be reached.</summary>
    public TimeSpan UnreachableCooldown { get; set; } = TimeSpan.FromMinutes(5);
    /// <summary>How often one task may be restarted because of a usage limit or an unreachable provider.</summary>
    public int MaxUsageLimitRestarts { get; set; } = 5;
}

public sealed record SessionEventArgs(string SessionId, string? TaskId, AgentEvent Event);

/// <summary>In-process event hub. Handlers must be fast and must not throw; the UI batches on its side.</summary>
public sealed class OrchestrationEvents
{
    public event Action<SessionEventArgs>? SessionEvent;
    public event Action<TaskRecord>? TaskChanged;
    public event Action<WorkflowRecord>? WorkflowChanged;
    public event Action<ApprovalRequest>? ApprovalChanged;
    public event Action<UserInputRequest>? UserInputChanged;
    public event Action<AgentSessionRecord>? SessionChanged;
    public event Action<ChatMessage>? MessageAppended;
    public event Action<string, bool>? SessionBusyChanged;

    private static void Safe(Action a) { try { a(); } catch (Exception ex) { Console.Error.WriteLine("event handler failed: " + ex); } }
    public void RaiseSessionEvent(SessionEventArgs e) => Safe(() => SessionEvent?.Invoke(e));
    public void RaiseTaskChanged(TaskRecord t) => Safe(() => TaskChanged?.Invoke(t));
    public void RaiseWorkflowChanged(WorkflowRecord w) => Safe(() => WorkflowChanged?.Invoke(w));
    public void RaiseApprovalChanged(ApprovalRequest a) => Safe(() => ApprovalChanged?.Invoke(a));
    public void RaiseUserInputChanged(UserInputRequest u) => Safe(() => UserInputChanged?.Invoke(u));
    public void RaiseSessionChanged(AgentSessionRecord s) => Safe(() => SessionChanged?.Invoke(s));
    public void RaiseMessageAppended(ChatMessage m) => Safe(() => MessageAppended?.Invoke(m));
    public void RaiseSessionBusyChanged(string sessionId, bool busy) => Safe(() => SessionBusyChanged?.Invoke(sessionId, busy));
}
