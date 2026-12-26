using AgentWorkspace.Core.Permissions;

namespace AgentWorkspace.Core.Providers;

public enum TurnOutcome { Completed, Interrupted, Failed }

/// <summary>Normalized provider events. Only what the provider actually reported; nothing is inferred.</summary>
public abstract record AgentEvent
{
    public DateTimeOffset At { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record SessionStarted(string ProviderSessionId, string? Model) : AgentEvent;
public sealed record TurnStarted(string? ProviderTurnId) : AgentEvent;
public sealed record TextDelta(string MessageId, string Text) : AgentEvent;
public sealed record MessageCompleted(string MessageId, string Text) : AgentEvent;
/// <summary>Reasoning summary text as provided by the provider. Never synthesized.</summary>
public sealed record ReasoningSummary(string Text) : AgentEvent;
public sealed record ToolCallStarted(string CallId, string ToolName, string InputJson) : AgentEvent;
public sealed record ToolCallCompleted(string CallId, string ToolName, string Output, bool IsError) : AgentEvent;
/// <summary>A file operation the provider reported performing (observed), as opposed to an agent's claim in prose.</summary>
public sealed record FileOperationObserved(string Path, string Operation) : AgentEvent;
public sealed record CommandOutput(string CallId, string Text) : AgentEvent;
public sealed record ApprovalRequested(string ProviderRequestId, PermissionCategory Category, string ToolName, string Summary, string DetailJson) : AgentEvent;
public sealed record ApprovalAutoResolved(string ProviderRequestId, PermissionCategory Category, string ToolName, string Summary, ApprovalDecision Decision, string Reason) : AgentEvent;
public sealed record UsageReported(long InputTokens, long OutputTokens, long CachedInputTokens, decimal? CostUsd, string RawJson) : AgentEvent;
/// <summary>Scope: the provider's limit bucket (Codex limitId, Claude rateLimitType), "" if none.</summary>
public sealed record UsageLimitStatus(string Scope, bool Reached, DateTimeOffset? ResetsAt, string RawJson) : AgentEvent;
public sealed record ProviderError(ProviderErrorKind Kind, string Message) : AgentEvent;
public sealed record TurnCompleted(TurnOutcome Outcome, string FinalText, string? Error) : AgentEvent;
/// <summary>Raw provider line kept for diagnostics, already redacted. Stream: stdout | stderr | malformed.</summary>
public sealed record RawDiagnostic(string Stream, string Line) : AgentEvent;
