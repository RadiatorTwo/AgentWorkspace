using AgentWorkspace.Core.Domain;
using AgentWorkspace.Core.Permissions;
using AgentWorkspace.Core.Providers;
using AgentWorkspace.Core.Tasks;

namespace AgentWorkspace.Core.Abstractions;

public interface IClock { DateTimeOffset UtcNow { get; } }
public sealed class SystemClock : IClock { public DateTimeOffset UtcNow => DateTimeOffset.UtcNow; }

public interface IProviderRegistry
{
    IReadOnlyList<IAgentProvider> All { get; }
    IAgentProvider? Find(string id);
}

public sealed class ProviderRegistry(IEnumerable<IAgentProvider> providers) : IProviderRegistry
{
    public IReadOnlyList<IAgentProvider> All { get; } = providers.ToList();
    public IAgentProvider? Find(string id) => All.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));
}

public interface INotificationSink
{
    void Notify(NotificationSeverity severity, string title, string detail = "", string source = "");
}

public interface ISecretRedactor { string Redact(string text); }

public interface IProjectStore
{
    Task<IReadOnlyList<Project>> ListAsync();
    Task<Project?> GetAsync(string id);
    Task UpsertAsync(Project project);
    Task DeleteAsync(string id);
}

public interface IAgentStore
{
    Task<IReadOnlyList<AgentDefinition>> ListAgentsAsync();
    Task<AgentDefinition?> GetAgentAsync(string id);
    Task UpsertAgentAsync(AgentDefinition agent);
    Task DeleteAgentAsync(string id);
    Task<IReadOnlyList<TeamDefinition>> ListTeamsAsync();
    Task<TeamDefinition?> GetTeamAsync(string id);
    Task UpsertTeamAsync(TeamDefinition team);
    Task DeleteTeamAsync(string id);
}

public interface ISessionStore
{
    Task<IReadOnlyList<AgentSessionRecord>> ListSessionsAsync(string projectId);
    Task<AgentSessionRecord?> GetSessionAsync(string id);
    Task UpsertSessionAsync(AgentSessionRecord session);
    Task SetProviderSessionIdAsync(string id, string providerSessionId);
    Task AppendMessageAsync(ChatMessage message);
    Task<IReadOnlyList<ChatMessage>> ListMessagesAsync(string sessionId, int limit = 2000);
    /// <summary>Batched, fire-and-forget persistence of a provider event (already redacted).</summary>
    void AppendEvent(string sessionId, string? taskId, string type, string payloadJson);
    Task<IReadOnlyList<(DateTimeOffset At, string Type, string Payload)>> ListEventsAsync(string sessionId, int limit = 5000);
    Task RecordUsageAsync(string sessionId, string providerId, UsageReported usage);
}

public interface ITaskStore
{
    Task CreateWorkflowAsync(WorkflowRecord workflow);
    Task<WorkflowRecord?> GetWorkflowAsync(string id);
    Task<WorkflowRecord?> GetActiveWorkflowForSessionAsync(string coordinatorSessionId);
    Task<IReadOnlyList<WorkflowRecord>> ListOpenWorkflowsAsync();
    Task UpdateWorkflowAsync(WorkflowRecord workflow);

    /// <summary>Inserts the task with its dependencies atomically. Returns the existing task when the idempotency key or an active identical fingerprint already exists.</summary>
    Task<(TaskRecord Task, bool Duplicate)> CreateTaskAsync(TaskRecord task);
    Task<TaskRecord?> GetTaskAsync(string id);
    Task<IReadOnlyList<TaskRecord>> ListTasksAsync(string workflowId);
    Task<IReadOnlyList<TaskRecord>> ListTasksInStatesAsync(params TaskState[] states);
    /// <summary>Validates legality and persists the transition transactionally. Throws <see cref="IllegalTransitionException"/>.</summary>
    /// <param name="expectedFrom">States the caller has checked the task to be in; any other current state is refused, even if the transition would be legal.</param>
    Task<TaskRecord> TransitionAsync(string taskId, TaskState to, string? reason = null, Func<TaskRecord, TaskRecord>? mutate = null, IReadOnlyCollection<TaskState>? expectedFrom = null);
    Task<IReadOnlyList<TaskTransition>> ListTransitionsAsync(string taskId);

    Task<TaskAttempt> CreateAttemptAsync(string taskId);
    Task UpdateAttemptAsync(TaskAttempt attempt);
    Task<IReadOnlyList<TaskAttempt>> ListAttemptsAsync(string taskId);
    Task<IReadOnlyList<TaskAttempt>> ListUnfinishedAttemptsAsync();

    /// <summary>Stores the result and creates a Pending delivery record in one transaction. Idempotent per attempt.</summary>
    Task SaveResultAsync(TaskResult result, string workflowId);
    Task<TaskResult?> GetLatestResultAsync(string taskId);

    Task<IReadOnlyList<DeliveryRecord>> ListDeliveriesAsync(string workflowId, params DeliveryState[] states);
    /// <summary>Compare-and-set of delivery state. Returns false if the record was not in <paramref name="from"/>.</summary>
    Task<bool> SetDeliveryStateAsync(string deliveryId, DeliveryState from, DeliveryState to, string? channel);
    Task<int> MarkDeliveringAsAmbiguousAsync();

    Task SaveUserInputAsync(UserInputRequest request);
    Task<UserInputRequest?> GetUserInputAsync(string id);
    Task<IReadOnlyList<UserInputRequest>> ListUserInputsAsync(string workflowId);
    Task<IReadOnlyList<UserInputRequest>> ListPendingUserInputsAsync();
}

public interface IApprovalStore
{
    Task SaveAsync(ApprovalRequest request);
    Task<bool> ResolveAsync(string id, ApprovalState state);
    Task<IReadOnlyList<ApprovalRequest>> ListAsync(bool pendingOnly);
    /// <summary>Marks every pending approval stale. Called on startup: approvals are never replayed.</summary>
    Task<int> MarkAllPendingStaleAsync();
}

public interface INotificationStore
{
    Task UpsertAsync(NotificationRecord record);
    Task<IReadOnlyList<NotificationRecord>> ListAsync(int limit = 500);
    Task DismissAllAsync();
}

public interface ISettingsStore
{
    Task<string?> GetAsync(string key);
    Task SetAsync(string key, string value);
}
