using AgentWorkspace.Core.Abstractions;
using AgentWorkspace.Core.Domain;

namespace AgentWorkspace.Orchestration;

/// <param name="DeletedIds">Every removed session, worker sessions included.</param>
/// <param name="Kept">Sessions older than the cutoff that stayed: live, protected by the caller, part of a newer tree, or with unfinished tasks.</param>
public sealed record SessionSweepResult(IReadOnlyList<string> DeletedIds, int Kept);

/// <summary>
/// Deletes session history from this application. Provider-side transcripts (the CLI's own session files) are not touched.
/// A coordinator session is deleted together with its workflows, their tasks and its worker sessions.
/// </summary>
public sealed class SessionCleanup(ISessionStore sessions, LiveSessionManager live)
{
    /// <summary>Deletes one session tree. Refused while a turn is running in it; an idle provider process of a deleted session is closed.</summary>
    public async Task<SessionDeleteResult> DeleteAsync(string sessionId)
    {
        var tree = await sessions.ListSessionTreeAsync(sessionId).ConfigureAwait(false);
        if (tree.Any(s => live.IsBusy(s.Id))) return new SessionDeleteResult(SessionDeleteOutcome.Busy, []);
        var result = await sessions.DeleteSessionTreeAsync(sessionId).ConfigureAwait(false);
        foreach (var id in result.DeletedIds) await live.CloseAsync(id).ConfigureAwait(false);
        return result;
    }

    /// <summary>
    /// Deletes every session tree of the project whose sessions were all last used before <paramref name="cutoff"/>.
    /// Trees with a live session or one that <paramref name="keep"/> protects (for example an open chat tab) stay.
    /// </summary>
    public async Task<SessionSweepResult> DeleteOlderThanAsync(string projectId, DateTimeOffset cutoff, Func<string, bool>? keep = null)
    {
        var old = (await sessions.ListSessionsAsync(projectId).ConfigureAwait(false)).Where(s => s.UpdatedAt < cutoff).ToList();
        var deleted = new HashSet<string>();
        // Coordinators first: their workers go with them. A worker left over afterwards is judged on its own.
        foreach (var s in old.OrderBy(s => s.Kind == SessionKind.Worker))
        {
            if (deleted.Contains(s.Id)) continue;
            var tree = await sessions.ListSessionTreeAsync(s.Id).ConfigureAwait(false);
            if (tree.Any(x => x.UpdatedAt >= cutoff || live.IsLive(x.Id) || keep?.Invoke(x.Id) == true)) continue;
            deleted.UnionWith((await sessions.DeleteSessionTreeAsync(s.Id).ConfigureAwait(false)).DeletedIds);
        }
        return new SessionSweepResult(deleted.ToList(), old.Count(s => !deleted.Contains(s.Id)));
    }
}
