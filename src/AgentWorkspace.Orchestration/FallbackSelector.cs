using System.Globalization;
using AgentWorkspace.Core.Abstractions;
using AgentWorkspace.Core.Domain;

namespace AgentWorkspace.Orchestration;

public sealed record EntryChoice
{
    /// <summary>Null when no entry of the chain is usable right now.</summary>
    public AgentFallback? Entry { get; init; }
    /// <summary>The task's existing session belongs to the chosen provider and can be continued.</summary>
    public bool ReusesSession { get; init; }
    /// <summary>Entries passed over only because they are blocked (usage limit or unreachable), one per provider.</summary>
    public IReadOnlyList<(string ProviderId, DateTimeOffset Until)> Blocked { get; init; } = [];
    /// <summary>Entries passed over for a reason that waiting does not fix.</summary>
    public IReadOnlyList<(string ProviderId, string Problem)> Skipped { get; init; } = [];
    /// <summary>Why the primary entry is unusable; null when it is usable or merely blocked.</summary>
    public string? PrimaryProblem { get; init; }
}

/// <summary>Picks the provider entry a task runs on: the agent's own provider first, then its fallbacks in order.</summary>
public static class FallbackSelector
{
    /// <param name="preferSessionProvider">Stay on the existing session's provider while it is usable, whatever its place in the chain: for a task that depends on what the session knows.</param>
    public static EntryChoice Choose(AgentDefinition agent, AgentSessionRecord? existingSession, bool preferSessionProvider, IProviderRegistry providers, ProviderLimitTracker limits)
    {
        var blocked = new List<(string ProviderId, DateTimeOffset Until)>();
        var skipped = new List<(string ProviderId, string Problem)>();
        var primary = new AgentFallback(agent.ProviderId, agent.Model, agent.Effort);
        string? primaryProblem = null;
        if (preferSessionProvider && existingSession != null)
        {
            // The provider may have left the chain since; the session then keeps the model and effort it ran with.
            var own = agent.Fallbacks.Prepend(primary).FirstOrDefault(e => SameProvider(e.ProviderId, existingSession.ProviderId))
                ?? new AgentFallback(existingSession.ProviderId, existingSession.Model, existingSession.Effort);
            if (Problem(agent, own, providers) == null && limits.BlockedUntil(own.ProviderId) == null) return new EntryChoice { Entry = own, ReusesSession = true };
        }
        foreach (var entry in agent.Fallbacks.Prepend(primary))
        {
            // Checked before the limit: waiting for the reset of a provider that cannot run the task would be pointless.
            if (Problem(agent, entry, providers) is { } problem)
            {
                skipped.Add((entry.ProviderId, problem));
                if (ReferenceEquals(entry, primary)) primaryProblem = problem;
            }
            else if (limits.BlockedUntil(entry.ProviderId) is { } until)
            {
                if (!blocked.Any(b => SameProvider(b.ProviderId, entry.ProviderId))) blocked.Add((entry.ProviderId, until));
            }
            else
            {
                return new EntryChoice { Entry = entry, ReusesSession = existingSession != null && SameProvider(existingSession.ProviderId, entry.ProviderId), Blocked = blocked, Skipped = skipped, PrimaryProblem = primaryProblem };
            }
        }
        return new EntryChoice { Blocked = blocked, Skipped = skipped, PrimaryProblem = primaryProblem };
    }

    private static string? Problem(AgentDefinition agent, AgentFallback entry, IProviderRegistry providers)
    {
        if (providers.Find(entry.ProviderId) is not { } provider) return $"Unknown provider '{entry.ProviderId}' for agent '{agent.Name}'.";
        var items = provider.DescribeEffectivePolicy(agent.Permissions).Unenforceable.ToList();
        return items.Count == 0 ? null : $"{provider.DisplayName} cannot enforce: {string.Join("; ", items.Select(i => $"{i.Category}={i.Requested} ({i.Mechanism})"))}.";
    }

    private static bool SameProvider(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>Local time of a limit reset: "14:30" today, "Mon 14:30" within the next days, "Sat 02 Jan 14:30" from a week on.</summary>
    public static string FormatUntil(DateTimeOffset until, DateTimeOffset now)
    {
        var local = until.ToLocalTime();
        var days = (local.Date - now.ToLocalTime().Date).Days;
        return local.ToString(days == 0 ? "HH:mm" : days < 7 ? "ddd HH:mm" : "ddd dd MMM HH:mm", CultureInfo.InvariantCulture);
    }
}
