namespace AgentWorkspace.Core.Permissions;

public enum PermissionLevel { Deny, Ask, Allow }

public enum PermissionCategory { Read, Write, Commands, Network, ExternalDirectories, GitCommit, GitPush, Delegation }

public sealed record PermissionPolicy
{
    public PermissionLevel Read { get; init; } = PermissionLevel.Allow;
    public PermissionLevel Write { get; init; } = PermissionLevel.Deny;
    public PermissionLevel Commands { get; init; } = PermissionLevel.Deny;
    public PermissionLevel Network { get; init; } = PermissionLevel.Deny;
    /// <summary>Paths outside the session directories. Asks by default so the user can decide per request.</summary>
    public PermissionLevel ExternalDirectories { get; init; } = PermissionLevel.Ask;
    public PermissionLevel GitCommit { get; init; } = PermissionLevel.Deny;
    public PermissionLevel GitPush { get; init; } = PermissionLevel.Deny;
    public PermissionLevel Delegation { get; init; } = PermissionLevel.Deny;

    public static PermissionPolicy ReadOnly { get; } = new();
    /// <summary>Coordinator default: read-only on files, may delegate.</summary>
    public static PermissionPolicy Coordinator { get; } = new() { Delegation = PermissionLevel.Allow };
    /// <summary>Writer default: writes allowed inside the project, commands ask, no git commit/push.</summary>
    public static PermissionPolicy Writer { get; } = new() { Write = PermissionLevel.Allow, Commands = PermissionLevel.Ask };
    /// <summary>Verifier default: read + commands on request (tests), no writes.</summary>
    public static PermissionPolicy Verifier { get; } = new() { Commands = PermissionLevel.Ask };

    public PermissionLevel Get(PermissionCategory c) => c switch
    {
        PermissionCategory.Read => Read,
        PermissionCategory.Write => Write,
        PermissionCategory.Commands => Commands,
        PermissionCategory.Network => Network,
        PermissionCategory.ExternalDirectories => ExternalDirectories,
        PermissionCategory.GitCommit => GitCommit,
        PermissionCategory.GitPush => GitPush,
        PermissionCategory.Delegation => Delegation,
        _ => PermissionLevel.Deny,
    };

    public PermissionPolicy With(PermissionCategory c, PermissionLevel l) => c switch
    {
        PermissionCategory.Read => this with { Read = l },
        PermissionCategory.Write => this with { Write = l },
        PermissionCategory.Commands => this with { Commands = l },
        PermissionCategory.Network => this with { Network = l },
        PermissionCategory.ExternalDirectories => this with { ExternalDirectories = l },
        PermissionCategory.GitCommit => this with { GitCommit = l },
        PermissionCategory.GitPush => this with { GitPush = l },
        PermissionCategory.Delegation => this with { Delegation = l },
        _ => this,
    };

    /// <summary>The more restrictive of two levels. Deny &lt; Ask &lt; Allow.</summary>
    public static PermissionLevel Min(PermissionLevel a, PermissionLevel b) => (PermissionLevel)Math.Min((int)a, (int)b);
}

/// <summary>How a category is actually enforced for a concrete provider session.</summary>
public enum EnforcementKind
{
    /// <summary>Provider or sandbox enforces it (tool removed, OS sandbox, host-answered approval).</summary>
    Enforced,
    /// <summary>Host answers approval prompts, but the provider decides what needs a prompt.</summary>
    ApprovalGated,
    /// <summary>Only instructions; not a security boundary.</summary>
    Advisory,
    /// <summary>Cannot be enforced; session start fails closed when the policy requires it.</summary>
    Unenforceable,
}

public sealed record EffectivePermission(PermissionCategory Category, PermissionLevel Requested, PermissionLevel Effective, EnforcementKind Enforcement, string Mechanism);

public sealed record EffectivePolicy(IReadOnlyList<EffectivePermission> Items)
{
    public IEnumerable<EffectivePermission> Unenforceable => Items.Where(i => i.Enforcement == EnforcementKind.Unenforceable && i.Requested != PermissionLevel.Allow);
}

/// <summary>AllowAlways allows the request and every later request of the same kind for the lifetime of that live session.</summary>
public enum ApprovalDecision { Allow, Deny, Cancelled, AllowAlways }

public enum ApprovalState { Pending, Allowed, Denied, Cancelled, Stale }

/// <summary>A persisted, correlated approval request raised by a provider session.</summary>
public sealed record ApprovalRequest
{
    public required string Id { get; init; }
    public required string SessionId { get; init; }
    public string? TaskId { get; init; }
    public string? AgentName { get; init; }
    public PermissionCategory Category { get; init; }
    public required string ToolName { get; init; }
    public string Summary { get; init; } = "";
    public string DetailJson { get; init; } = "{}";
    /// <summary>Provider-side correlation ID (request id). Only valid for the live process that raised it.</summary>
    public required string ProviderRequestId { get; init; }
    public ApprovalState State { get; init; } = ApprovalState.Pending;
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? ResolvedAt { get; init; }
}
