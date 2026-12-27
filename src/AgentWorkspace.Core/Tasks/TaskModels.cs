namespace AgentWorkspace.Core.Tasks;

public enum TaskState
{
    Created, Queued, WaitingForDependency, Running, WaitingForApproval, WaitingForInput,
    Review, Paused, Completed, Failed, Cancelled, Interrupted,
}

public enum AccessIntent { Read, Write }

public enum WorkflowState { Active, WaitingForTasks, WaitingForUser, Completed, Stopped }

public sealed record WorkflowRecord
{
    public required string Id { get; init; }
    public required string ProjectId { get; init; }
    public required string CoordinatorSessionId { get; init; }
    public required string TeamId { get; init; }
    public WorkflowState State { get; init; } = WorkflowState.Active;
    public string? CompletionSummary { get; init; }
    public string? StopReason { get; init; }
    /// <summary>Budget overrides granted deliberately by the user (JSON of <see cref="WorkflowBudget"/>).</summary>
    public WorkflowBudget Budget { get; init; } = new();
    public int ContinuationCount { get; init; }
    public int NonProgressCount { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }
}

/// <summary>Explicit resource budgets. There is no per-round message or delegation limit.</summary>
public sealed record WorkflowBudget
{
    public int MaxTasks { get; init; } = 1000;
    public int MaxAttemptsPerTask { get; init; } = 3;
    /// <summary>Consecutive coordinator continuations that neither created, retried, cancelled nor completed anything.</summary>
    public int MaxNonProgressContinuations { get; init; } = 3;
    /// <summary>Identical task fingerprint failing this many times is a failure cycle.</summary>
    public int MaxIdenticalFailures { get; init; } = 3;
    public int TaskTimeoutMinutes { get; init; } = 120;
    public int TaskIdleTimeoutMinutes { get; init; } = 20;
}

public sealed record TaskRecord
{
    public required string Id { get; init; }
    public required string WorkflowId { get; init; }
    public required string ProjectId { get; init; }
    public required string AgentId { get; init; }
    public required string Title { get; init; }
    public required string Instructions { get; init; }
    /// <summary>Canonical authorized working directory (one of the project's directories).</summary>
    public required string WorkingDirectory { get; init; }
    public TaskState State { get; init; } = TaskState.Created;
    public int Priority { get; init; }
    public AccessIntent Intent { get; init; } = AccessIntent.Read;
    /// <summary>Read tasks that must not observe concurrent writes (reviews, verification).</summary>
    public bool RequiresStableSnapshot { get; init; }
    public bool IsReview { get; init; }
    public string? ReviewOfTaskId { get; init; }
    public IReadOnlyList<string> FileScope { get; init; } = [];
    public string CompletionCriteria { get; init; } = "";
    public string? IdempotencyKey { get; init; }
    public required string Fingerprint { get; init; }
    public IReadOnlyList<string> DependsOn { get; init; } = [];
    /// <summary>Worker session reused for follow-ups (local session ID).</summary>
    public string? WorkerSessionId { get; init; }
    public string? StateReason { get; init; }
    public int AttemptCount { get; init; }
    /// <summary>Attempts cut short by a usage limit or an unreachable provider and restarted; they do not count against the attempt budget.</summary>
    public int LimitRestarts { get; init; }
    public string? ContinuesTaskId { get; init; }
    /// <summary>Runs alone: it starts only when no other task runs, and no other task starts while it runs. For benchmarks and other measurements.</summary>
    public bool Exclusive { get; init; }
    public int CountedAttempts => AttemptCount - LimitRestarts;
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }
    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset? FinishedAt { get; init; }

    public bool IsTerminal => TaskStateMachine.IsTerminal(State);
}

public enum AttemptState { Starting, Running, Completed, Failed, Cancelled, Interrupted }

public sealed record TaskAttempt
{
    public required string Id { get; init; }
    public required string TaskId { get; init; }
    public int Number { get; init; }
    public AttemptState State { get; init; }
    public string? LocalSessionId { get; init; }
    public string? ProviderSessionId { get; init; }
    public int? ProcessId { get; init; }
    public DateTimeOffset? ProcessStartTime { get; init; }
    public string? Error { get; init; }
    /// <summary>The attempt was ended by a provider usage limit or because the provider was unreachable.</summary>
    public bool LimitCut { get; init; }
    /// <summary>Start of <see cref="Error"/>, before the provider ID, when an unreachable provider ended the attempt.</summary>
    public const string UnreachableError = "endpoint unreachable on ";
    /// <summary>Tells the two causes of <see cref="LimitCut"/> apart.</summary>
    public bool UnreachableCut => LimitCut && Error?.StartsWith(UnreachableError, StringComparison.Ordinal) == true;
    /// <summary>Files observed changed during this attempt.</summary>
    public IReadOnlyList<string> ObservedChangedFiles { get; init; } = [];
    public DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset? FinishedAt { get; init; }
}

public sealed record VerificationResult(string Name, string Status, string Detail)
{
    // Status: passed | failed | not_run. "passed" is a worker claim unless Observed is true.
    public bool Observed { get; init; }
}

public sealed record TaskResult
{
    public required string TaskId { get; init; }
    public required string AttemptId { get; init; }
    /// <summary>completed | failed | cancelled | interrupted</summary>
    public required string Status { get; init; }
    public string Summary { get; init; } = "";
    public string Evidence { get; init; } = "";
    /// <summary>Files the worker claims to have changed (untrusted).</summary>
    public IReadOnlyList<string> ClaimedChangedFiles { get; init; } = [];
    /// <summary>Files observed changed by provider events or by Git status before/after.</summary>
    public IReadOnlyList<string> ObservedChangedFiles { get; init; } = [];
    public IReadOnlyList<VerificationResult> Verification { get; init; } = [];
    public string Limitations { get; init; } = "";
    public string? ProviderSessionId { get; init; }
    public string FullOutput { get; init; } = "";
    public DateTimeOffset CreatedAt { get; init; }
}

public enum DeliveryState { Pending, Delivering, Delivered, Ambiguous }

/// <summary>Tracks delivery of one attempt result to the coordinator. Unique per (TaskId, AttemptId).</summary>
public sealed record DeliveryRecord
{
    public required string Id { get; init; }
    public required string WorkflowId { get; init; }
    public required string TaskId { get; init; }
    public required string AttemptId { get; init; }
    public DeliveryState State { get; init; }
    /// <summary>tool_response | continuation_turn</summary>
    public string? Channel { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? DeliveredAt { get; init; }
}

public enum UserInputState { Pending, Answered, Cancelled }

public sealed record UserInputRequest
{
    public required string Id { get; init; }
    public required string WorkflowId { get; init; }
    public required string Question { get; init; }
    public IReadOnlyList<string> Options { get; init; } = [];
    public UserInputState State { get; init; }
    public string? Answer { get; init; }
    public bool Delivered { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
}

public sealed record TaskTransition(string TaskId, TaskState From, TaskState To, string? Reason, DateTimeOffset At);
