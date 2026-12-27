using AgentWorkspace.Core.Permissions;

namespace AgentWorkspace.Core.Providers;

public enum Support { Supported, Unsupported, NotVerified }

/// <summary>Explicit capability declaration. Unsupported operations are stated, not implied.</summary>
public sealed record ProviderCapabilities
{
    public Support Streaming { get; init; }
    public Support SessionResume { get; init; }
    public Support Interrupt { get; init; }
    public Support HostApprovals { get; init; }
    public Support ModelDiscovery { get; init; }
    public Support Effort { get; init; }
    public Support McpClient { get; init; }
    public Support UsageReporting { get; init; }
    public Support ReasoningSummaries { get; init; }
    public Support OsSandbox { get; init; }
    public string Notes { get; init; } = "";
}

public sealed record ProviderStatus(bool ExecutableFound, string? ExecutablePath, string? Version, bool? Authenticated, string? AuthDescription, string? Error);

public sealed record ModelInfo(string Id, string DisplayName, string? ResolvedModel, IReadOnlyList<string> SupportedEfforts, string? DefaultEffort, bool IsDefault, string Description = "");

public sealed record McpServerRef(string Name, string Url, string BearerToken);

public sealed record SessionOptions
{
    public required string LocalSessionId { get; init; }
    public required string WorkingDirectory { get; init; }
    public IReadOnlyList<string> AdditionalDirectories { get; init; } = [];
    public string Model { get; init; } = "";
    public string Effort { get; init; } = "";
    public string RolePrompt { get; init; } = "";
    public PermissionPolicy Permissions { get; init; } = PermissionPolicy.ReadOnly;
    public McpServerRef? OrchestratorMcp { get; init; }
    public string? ResumeProviderSessionId { get; init; }
    /// <summary>Per-turn timeout without any provider event. Null = none.</summary>
    public TimeSpan? IdleTimeout { get; init; }
}

public interface IAgentProvider
{
    string Id { get; }
    string DisplayName { get; }
    ProviderCapabilities Capabilities { get; }
    Task<ProviderStatus> GetStatusAsync(CancellationToken ct);
    Task<IReadOnlyList<ModelInfo>> ListModelsAsync(CancellationToken ct);
    /// <summary>Describes how the policy would actually be enforced. Pure; does not start a process.</summary>
    EffectivePolicy DescribeEffectivePolicy(PermissionPolicy policy);
    /// <summary>Starts (or resumes) a session. Throws <see cref="ProviderException"/> with a visible reason on failure.</summary>
    Task<IAgentSession> StartSessionAsync(SessionOptions options, CancellationToken ct);
}

public interface IAgentSession : IAsyncDisposable
{
    string LocalSessionId { get; }
    string? ProviderSessionId { get; }
    OwnedProcessIdentity? Process { get; }
    bool IsTurnActive { get; }
    /// <summary>Runs one turn. Only one turn may be active per session; a concurrent call throws.</summary>
    IAsyncEnumerable<AgentEvent> RunTurnAsync(string prompt, CancellationToken ct);
    /// <summary>Requests a graceful interrupt of the active turn. No-op when idle.</summary>
    Task InterruptAsync();
    /// <summary>Answers a pending approval raised by this live session. Returns false if unknown or stale.</summary>
    Task<bool> RespondToApprovalAsync(string providerRequestId, ApprovalDecision decision, string? reason = null);
}

/// <summary>PID alone is insufficient: the start time disambiguates PID reuse.</summary>
public sealed record OwnedProcessIdentity(int Pid, DateTimeOffset StartTimeUtc, string ExecutablePath);

public enum ProviderErrorKind { ExecutableNotFound, AuthenticationRequired, ModelUnavailable, ProcessExited, Timeout, Protocol, Unsupported, PolicyUnenforceable, Other, UsageLimit, Unreachable }

public sealed class ProviderException(ProviderErrorKind kind, string message, Exception? inner = null) : Exception(message, inner)
{
    public ProviderErrorKind Kind { get; } = kind;
}
