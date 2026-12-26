using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using AgentWorkspace.Core.Abstractions;
using AgentWorkspace.Core.Permissions;
using AgentWorkspace.Core.Providers;
using AgentWorkspace.Infrastructure;

namespace AgentWorkspace.Providers.Claude;

/// <summary>One long-lived `claude -p --input-format stream-json` process. Turns are strictly sequential.</summary>
public sealed class ClaudeSession : IAgentSession
{
    private readonly ILineTransport _transport;
    private readonly SessionOptions _options;
    private readonly ISecretRedactor _redactor;
    private readonly IReadOnlyList<string> _roots;
    private readonly ClaudeMapperState _state = new();
    private sealed record Pending(JsonElement Input, string GrantKey, PermissionCategory Category, string Tool, string Summary, string Reason);
    private readonly ConcurrentDictionary<string, Pending> _pendingApprovals = new();
    /// <summary>Request kinds the user answered with "always allow". Only ever upgrades Ask; a Deny policy is never overridden.</summary>
    private readonly ConcurrentDictionary<string, byte> _sessionGrants = new();
    private readonly Task _reader;
    private readonly List<string> _recentStderr = [];
    private volatile Channel<AgentEvent>? _turn;
    private int _turnActive;
    private int _requestSeq;
    private volatile bool _dead;

    public string LocalSessionId => _options.LocalSessionId;
    public string? ProviderSessionId { get; private set; }
    public OwnedProcessIdentity? Process => _transport.Identity;
    public bool IsTurnActive => _turnActive != 0;

    public ClaudeSession(ILineTransport transport, SessionOptions options, string providerSessionId, ISecretRedactor redactor)
    {
        _transport = transport; _options = options; _redactor = redactor; ProviderSessionId = providerSessionId;
        _roots = [options.WorkingDirectory, .. options.AdditionalDirectories];
        _reader = Task.Run(ReadLoopAsync);
        _ = SendAsync(new JsonObject { ["type"] = "control_request", ["request_id"] = NextId(), ["request"] = new JsonObject { ["subtype"] = "initialize" } });
    }

    private string NextId() => "aw-" + Interlocked.Increment(ref _requestSeq);

    private async Task SendAsync(JsonNode node)
    {
        try { await _transport.WriteLineAsync(node.ToJsonString()).ConfigureAwait(false); }
        catch (ProviderException) { /* surfaced by the reader loop as process exit */ }
    }

    private void Emit(AgentEvent e) => _turn?.Writer.TryWrite(e);

    private async Task ReadLoopAsync()
    {
        try
        {
            await foreach (var line in _transport.Lines.ReadAllAsync().ConfigureAwait(false))
            {
                if (line.IsStdErr)
                {
                    lock (_recentStderr) { _recentStderr.Add(line.Text); if (_recentStderr.Count > 20) _recentStderr.RemoveAt(0); }
                    Emit(new RawDiagnostic("stderr", _redactor.Redact(line.Text)));
                    continue;
                }
                if (string.IsNullOrWhiteSpace(line.Text)) continue;
                JsonDocument doc;
                try { doc = JsonDocument.Parse(line.Text); }
                catch (JsonException) { Emit(new RawDiagnostic("malformed", _redactor.Redact(Truncate(line.Text)))); continue; }
                using (doc)
                {
                    var root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object) { Emit(new RawDiagnostic("malformed", _redactor.Redact(Truncate(line.Text)))); continue; }
                    try { await HandleAsync(root, line.Text).ConfigureAwait(false); }
                    catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException or FormatException)
                    {
                        Emit(new RawDiagnostic("malformed", _redactor.Redact(Truncate(line.Text))));
                    }
                }
            }
        }
        finally
        {
            _dead = true;
            foreach (var id in _pendingApprovals.Keys.ToList())
                if (_pendingApprovals.TryRemove(id, out _)) Emit(new ApprovalAutoResolved(id, PermissionCategory.Commands, "", "", ApprovalDecision.Cancelled, "process exited"));
            if (_turn != null)
            {
                string tail; lock (_recentStderr) tail = string.Join(" | ", _recentStderr.TakeLast(5));
                var msg = $"Claude Code process exited unexpectedly (exit code {_transport.ExitCode?.ToString() ?? "unknown"})." + (tail.Length > 0 ? " stderr: " + _redactor.Redact(tail) : "");
                Emit(new ProviderError(ClaudeEventMapper.ClassifyError(tail) is var k and not ProviderErrorKind.Other ? k : ProviderErrorKind.ProcessExited, msg));
                Emit(new TurnCompleted(_state.InterruptRequested ? TurnOutcome.Interrupted : TurnOutcome.Failed, _state.LastAssistantText, msg));
            }
        }
    }

    private async Task HandleAsync(JsonElement root, string raw)
    {
        var type = ClaudeEventMapper.Str(root, "type");
        switch (type)
        {
            case "control_request":
                await HandleControlRequestAsync(root).ConfigureAwait(false);
                return;
            case "control_cancel_request":
                {
                    var id = ClaudeEventMapper.Str(root, "request_id");
                    if (_pendingApprovals.TryRemove(id, out _)) Emit(new ApprovalAutoResolved(id, PermissionCategory.Commands, "", "", ApprovalDecision.Cancelled, "cancelled by Claude Code"));
                    return;
                }
            case "control_response":
                return;
        }
        foreach (var e in ClaudeEventMapper.Map(root, _state))
        {
            if (e is SessionStarted ss) ProviderSessionId = ss.ProviderSessionId;
            Emit(e);
        }
        if (type is not ("stream_event" or "assistant" or "user"))
            Emit(new RawDiagnostic("stdout", _redactor.Redact(Truncate(raw))));
    }

    private async Task HandleControlRequestAsync(JsonElement root)
    {
        var requestId = ClaudeEventMapper.Str(root, "request_id");
        var req = root.GetProperty("request");
        var subtype = ClaudeEventMapper.Str(req, "subtype");
        if (subtype != "can_use_tool")
        {
            await SendAsync(new JsonObject { ["type"] = "control_response", ["response"] = new JsonObject { ["subtype"] = "error", ["request_id"] = requestId, ["error"] = $"Unsupported control request: {subtype}" } }).ConfigureAwait(false);
            return;
        }
        var tool = ClaudeEventMapper.Str(req, "tool_name");
        var input = req.TryGetProperty("input", out var inp) ? inp.Clone() : JsonDocument.Parse("{}").RootElement.Clone();
        var c = ClaudePolicy.Classify(_options.Permissions, tool, input, _roots);
        var summary = _redactor.Redact(c.Summary);
        if (c.Level == PermissionLevel.Ask && _sessionGrants.ContainsKey(c.GrantKey))
        {
            await WriteDecisionAsync(requestId, input, true, null).ConfigureAwait(false);
            Emit(new ApprovalAutoResolved(requestId, c.Category, tool, summary, ApprovalDecision.Allow, $"user always allows {c.Reason} in this session"));
            return;
        }
        switch (c.Level)
        {
            case PermissionLevel.Allow:
                await WriteDecisionAsync(requestId, input, true, null).ConfigureAwait(false);
                Emit(new ApprovalAutoResolved(requestId, c.Category, tool, summary, ApprovalDecision.Allow, $"policy allows {c.Reason}"));
                break;
            case PermissionLevel.Deny:
                await WriteDecisionAsync(requestId, input, false, $"Denied by workspace permission policy ({c.Reason}). Do not attempt to work around this; report it instead.").ConfigureAwait(false);
                Emit(new ApprovalAutoResolved(requestId, c.Category, tool, summary, ApprovalDecision.Deny, $"policy denies {c.Reason}"));
                break;
            default:
                _pendingApprovals[requestId] = new Pending(input, c.GrantKey, c.Category, tool, summary, c.Reason);
                Emit(new ApprovalRequested(requestId, c.Category, tool, summary, _redactor.Redact(input.GetRawText())));
                break;
        }
    }

    private Task WriteDecisionAsync(string requestId, JsonElement input, bool allow, string? message)
    {
        var response = allow
            ? new JsonObject { ["behavior"] = "allow", ["updatedInput"] = JsonNode.Parse(input.GetRawText()) }
            : new JsonObject { ["behavior"] = "deny", ["message"] = message ?? "Denied by the user." };
        return SendAsync(new JsonObject { ["type"] = "control_response", ["response"] = new JsonObject { ["subtype"] = "success", ["request_id"] = requestId, ["response"] = response } });
    }

    public async Task<bool> RespondToApprovalAsync(string providerRequestId, ApprovalDecision decision, string? reason = null)
    {
        if (_dead || !_pendingApprovals.TryRemove(providerRequestId, out var pending)) return false;
        if (decision == ApprovalDecision.AllowAlways) _sessionGrants[pending.GrantKey] = 0;
        await WriteDecisionAsync(providerRequestId, pending.Input, decision is ApprovalDecision.Allow or ApprovalDecision.AllowAlways, reason ?? (decision == ApprovalDecision.Cancelled ? "The approval request was cancelled." : "Denied by the user.")).ConfigureAwait(false);
        if (decision == ApprovalDecision.AllowAlways)
        {
            // Requests of the same kind that are already waiting are covered by the answer as well.
            foreach (var (id, other) in _pendingApprovals)
            {
                if (other.GrantKey != pending.GrantKey || !_pendingApprovals.TryRemove(id, out _)) continue;
                await WriteDecisionAsync(id, other.Input, true, null).ConfigureAwait(false);
                Emit(new ApprovalAutoResolved(id, other.Category, other.Tool, other.Summary, ApprovalDecision.Allow, $"user always allows {other.Reason} in this session"));
            }
        }
        return true;
    }

    public async Task InterruptAsync()
    {
        if (_turnActive == 0 || _dead) return;
        _state.InterruptRequested = true;
        await SendAsync(new JsonObject { ["type"] = "control_request", ["request_id"] = NextId(), ["request"] = new JsonObject { ["subtype"] = "interrupt" } }).ConfigureAwait(false);
    }

    public async IAsyncEnumerable<AgentEvent> RunTurnAsync(string prompt, [EnumeratorCancellation] CancellationToken ct)
    {
        if (Interlocked.CompareExchange(ref _turnActive, 1, 0) != 0) throw new InvalidOperationException("A turn is already active on this session.");
        var channel = Channel.CreateUnbounded<AgentEvent>(new UnboundedChannelOptions { SingleReader = true });
        _turn = channel;
        try
        {
            if (_dead)
            {
                yield return new ProviderError(ProviderErrorKind.ProcessExited, "Claude Code process is not running.");
                yield return new TurnCompleted(TurnOutcome.Failed, "", "Claude Code process is not running.");
                yield break;
            }
            _state.InterruptRequested = false;
            yield return new TurnStarted(null);
            await SendAsync(new JsonObject
            {
                ["type"] = "user",
                ["message"] = new JsonObject { ["role"] = "user", ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = prompt }) },
            }).ConfigureAwait(false);

            await foreach (var e in TurnPump.PumpAsync(channel.Reader, InterruptAsync, _transport.Kill, _options.IdleTimeout, () => !_pendingApprovals.IsEmpty, () => _state.LastAssistantText, "Claude Code", ct).ConfigureAwait(false))
                yield return e;
        }
        finally
        {
            _turn = null;
            Volatile.Write(ref _turnActive, 0);
        }
    }

    private static string Truncate(string s) => s.Length > 4000 ? s[..4000] + "…" : s;

    public async ValueTask DisposeAsync()
    {
        await _transport.DisposeAsync().ConfigureAwait(false);
        try { await _reader.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); } catch (TimeoutException) { }
    }
}
