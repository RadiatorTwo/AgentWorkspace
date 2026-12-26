using System.Runtime.CompilerServices;
using System.Threading.Channels;
using AgentWorkspace.Core.Providers;

namespace AgentWorkspace.Infrastructure;

/// <summary>
/// Shared turn loop: yields events until TurnCompleted; handles cancellation (graceful interrupt, then controlled
/// termination after a grace period) and idle timeouts. Idle timeouts are suspended while an approval is pending.
/// </summary>
public static class TurnPump
{
    public static readonly TimeSpan InterruptGrace = TimeSpan.FromSeconds(15);
    private enum Wait { Event, Cancelled, IdleTimeout, DeadlineExpired }

    public static async IAsyncEnumerable<AgentEvent> PumpAsync(ChannelReader<AgentEvent> reader, Func<Task> interrupt, Action kill, TimeSpan? idleTimeout,
        Func<bool> hasPendingApproval, Func<string> lastText, string providerName, [EnumeratorCancellation] CancellationToken ct)
    {
        DateTimeOffset? deadline = null;
        while (true)
        {
            var (ev, status) = await NextAsync(reader, deadline, idleTimeout, hasPendingApproval(), ct).ConfigureAwait(false);
            if (status == Wait.Event)
            {
                yield return ev!;
                if (ev is TurnCompleted) yield break;
                continue;
            }
            if (status == Wait.Cancelled && deadline == null)
            {
                await interrupt().ConfigureAwait(false);
                deadline = DateTimeOffset.UtcNow + InterruptGrace;
                continue;
            }
            if (status == Wait.IdleTimeout && deadline == null)
            {
                var msg = $"No output from {providerName} for {idleTimeout!.Value.TotalMinutes:0.#} minutes; the turn was stopped.";
                kill();
                yield return new ProviderError(ProviderErrorKind.Timeout, msg);
                yield return new TurnCompleted(TurnOutcome.Failed, lastText(), msg);
                yield break;
            }
            kill();
            yield return new TurnCompleted(TurnOutcome.Interrupted, lastText(), "Interrupted (process terminated after grace period).");
            yield break;
        }
    }

    private static async Task<(AgentEvent? Event, Wait Status)> NextAsync(ChannelReader<AgentEvent> reader, DateTimeOffset? deadline, TimeSpan? idle, bool pendingApproval, CancellationToken ct)
    {
        if (reader.TryRead(out var ready)) return (ready, Wait.Event);
        using var cts = deadline == null ? CancellationTokenSource.CreateLinkedTokenSource(ct) : new CancellationTokenSource();
        if (deadline is { } d) cts.CancelAfter(d > DateTimeOffset.UtcNow ? d - DateTimeOffset.UtcNow : TimeSpan.Zero);
        else if (idle is { } i && !pendingApproval) cts.CancelAfter(i);
        try
        {
            if (await reader.WaitToReadAsync(cts.Token).ConfigureAwait(false) && reader.TryRead(out var e)) return (e, Wait.Event);
            return (new TurnCompleted(TurnOutcome.Failed, "", "Event stream closed."), Wait.Event);
        }
        catch (OperationCanceledException)
        {
            if (deadline != null) return (null, Wait.DeadlineExpired);
            return (null, ct.IsCancellationRequested ? Wait.Cancelled : Wait.IdleTimeout);
        }
    }
}
