using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using AgentWorkspace.Core.Abstractions;
using AgentWorkspace.Core.Permissions;
using AgentWorkspace.Core.Providers;
using AgentWorkspace.Infrastructure;

namespace AgentWorkspace.Providers.Codex;

/// <summary>One Codex app-server process hosting one thread. Turns are strictly sequential.</summary>
public sealed class CodexSession : IAgentSession
{
    private sealed record Pending(string IdRaw, string Method, CodexPolicy.Decision Decision, string Tool, string Summary);

    private readonly CodexRpc _rpc;
    private readonly SessionOptions _options;
    private readonly ISecretRedactor _redactor;
    private readonly CodexMapperState _state = new();
    private readonly ConcurrentDictionary<string, Pending> _pending = new();
    /// <summary>Request kinds the user answered with "always allow". Only ever upgrades Ask; a Deny policy is never overridden.</summary>
    private readonly ConcurrentDictionary<string, byte> _sessionGrants = new();
    private volatile Channel<AgentEvent>? _turn;
    private int _turnActive;
    private static readonly TimeSpan RpcTimeout = TimeSpan.FromSeconds(60);

    public string LocalSessionId => _options.LocalSessionId;
    public string? ProviderSessionId { get; private set; }
    public OwnedProcessIdentity? Process => _rpc.Transport.Identity;
    public bool IsTurnActive => _turnActive != 0;
    public string? ReportedModel { get; private set; }

    private CodexSession(CodexRpc rpc, SessionOptions options, ISecretRedactor redactor)
    {
        _rpc = rpc; _options = options; _redactor = redactor;
        rpc.OnNotification = OnNotification;
        rpc.OnServerRequest = OnServerRequest;
        rpc.OnDiagnostic = (stream, line) => Emit(new RawDiagnostic(stream, redactor.Redact(Truncate(line))));
        rpc.OnClosed = msg =>
        {
            foreach (var k in _pending.Keys.ToList()) if (_pending.TryRemove(k, out _)) Emit(new ApprovalAutoResolved(k, PermissionCategory.Commands, "", "", ApprovalDecision.Cancelled, "process exited"));
            if (_turn == null) return;
            var m = redactor.Redact(msg);
            Emit(new ProviderError(CodexEventMapper.ClassifyError("", m) is var k2 and not ProviderErrorKind.Other ? k2 : ProviderErrorKind.ProcessExited, m));
            Emit(new TurnCompleted(_state.InterruptRequested ? TurnOutcome.Interrupted : TurnOutcome.Failed, _state.LastAgentMessage, m));
        };
    }

    public static async Task<CodexSession> CreateAsync(CodexRpc rpc, SessionOptions o, ISecretRedactor redactor, bool disableUserMcpServers, CancellationToken ct)
    {
        var session = new CodexSession(rpc, o, redactor);
        await rpc.RequestAsync("initialize", new JsonObject { ["clientInfo"] = new JsonObject { ["name"] = "agentworkspace", ["title"] = "Agent Workspace", ["version"] = "0.1.0" } }, RpcTimeout, ct).ConfigureAwait(false);
        await rpc.NotifyAsync("initialized").ConfigureAwait(false);

        var config = new JsonObject();
        if (disableUserMcpServers)
        {
            // Tools of user-configured MCP servers execute outside the Codex sandbox (verified), so they are disabled per thread.
            var cfg = await rpc.RequestAsync("config/read", new JsonObject { ["includeLayers"] = false }, RpcTimeout, ct).ConfigureAwait(false);
            if (cfg.TryGetProperty("config", out var c) && c.TryGetProperty("mcp_servers", out var servers) && servers.ValueKind == JsonValueKind.Object)
                foreach (var s in servers.EnumerateObject()) config[$"mcp_servers.{s.Name}.enabled"] = false;
        }
        var sandbox = CodexPolicy.SandboxMode(o.Permissions);
        if (sandbox == "workspace-write")
        {
            config["sandbox_workspace_write.network_access"] = CodexPolicy.NetworkAccess(o.Permissions);
            if (o.AdditionalDirectories.Count > 0) config["sandbox_workspace_write.writable_roots"] = new JsonArray(o.AdditionalDirectories.Select(d => (JsonNode)d).ToArray());
        }
        var p = new JsonObject
        {
            ["cwd"] = o.WorkingDirectory, ["sandbox"] = sandbox, ["approvalPolicy"] = CodexPolicy.ApprovalPolicy(o.Permissions), ["config"] = config,
        };
        if (o.Model.Length > 0) p["model"] = o.Model;
        if (o.RolePrompt.Length > 0) p["developerInstructions"] = o.RolePrompt;
        JsonElement result;
        if (!string.IsNullOrEmpty(o.ResumeProviderSessionId))
        {
            p["threadId"] = o.ResumeProviderSessionId;
            result = await rpc.RequestAsync("thread/resume", p, RpcTimeout, ct).ConfigureAwait(false);
        }
        else result = await rpc.RequestAsync("thread/start", p, RpcTimeout, ct).ConfigureAwait(false);

        session.ProviderSessionId = result.TryGetProperty("thread", out var thread) ? CodexEventMapper.Str(thread, "id") : null;
        session.ReportedModel = CodexEventMapper.Str(result, "model");
        if (string.IsNullOrEmpty(session.ProviderSessionId)) throw new ProviderException(ProviderErrorKind.Protocol, "Codex did not return a thread id.");

        // Fail closed: the sandbox Codex reports must match what the policy requires.
        var reported = result.TryGetProperty("sandbox", out var sb) ? CodexEventMapper.Str(sb, "type") : "";
        var expected = sandbox == "read-only" ? "readOnly" : "workspaceWrite";
        if (reported != expected)
            throw new ProviderException(ProviderErrorKind.PolicyUnenforceable, $"Codex reported sandbox '{reported}' but the permission policy requires '{expected}'. The session was not started.");
        if (expected == "workspaceWrite" && sb.TryGetProperty("networkAccess", out var na) && na.ValueKind == JsonValueKind.True && !CodexPolicy.NetworkAccess(o.Permissions))
            throw new ProviderException(ProviderErrorKind.PolicyUnenforceable, "Codex reported network access enabled although the permission policy denies it. The session was not started.");
        return session;
    }

    private void Emit(AgentEvent e) => _turn?.Writer.TryWrite(e);

    private void OnNotification(string method, JsonElement p)
    {
        if (method == "serverRequest/resolved")
        {
            var rid = p.TryGetProperty("requestId", out var r) ? r.GetRawText() : "";
            if (_pending.TryRemove(rid, out _)) Emit(new ApprovalAutoResolved(rid, PermissionCategory.Commands, "", "", ApprovalDecision.Cancelled, "resolved by Codex"));
            return;
        }
        var any = false;
        foreach (var e in CodexEventMapper.Map(method, p, _state)) { any = true; Emit(e); }
        if (!any && !method.Contains("delta", StringComparison.OrdinalIgnoreCase) && p.ValueKind != JsonValueKind.Undefined)
            Emit(new RawDiagnostic("stdout", _redactor.Redact(Truncate(method + " " + p.GetRawText()))));
    }

    private void OnServerRequest(string idRaw, string method, JsonElement p)
    {
        switch (method)
        {
            case "item/commandExecution/requestApproval":
                {
                    var command = CodexEventMapper.Str(p, "command");
                    var d = CodexPolicy.ClassifyCommand(_options.Permissions, command);
                    var summary = _redactor.Redact(command.Length > 400 ? command[..400] + "…" : command);
                    if (CodexEventMapper.Str(p, "reason") is { Length: > 0 } reason) summary += "\nReason given by agent: " + _redactor.Redact(reason);
                    Decide(idRaw, method, d, "shell", summary, p);
                    break;
                }
            case "item/fileChange/requestApproval":
                Decide(idRaw, method, CodexPolicy.ClassifyFileChange(_options.Permissions), "apply_patch", _redactor.Redact(CodexEventMapper.Str(p, "reason") is { Length: > 0 } r ? r : "File change requires approval"), p);
                break;
            case "item/permissions/requestApproval":
                // Additional permissions are never granted automatically; an empty grant keeps the sandbox as configured.
                _ = _rpc.RespondAsync(idRaw, new JsonObject { ["permissions"] = new JsonObject(), ["scope"] = "turn" });
                Emit(new ApprovalAutoResolved(idRaw, PermissionCategory.ExternalDirectories, "permissions", _redactor.Redact(Truncate(p.GetRawText())), ApprovalDecision.Deny, "additional sandbox permissions are not granted"));
                break;
            case "mcpServer/elicitation/request":
                _ = _rpc.RespondAsync(idRaw, new JsonObject { ["action"] = "decline" });
                break;
            case "item/tool/requestUserInput":
                _ = _rpc.RespondAsync(idRaw, new JsonObject { ["answers"] = new JsonObject() });
                break;
            default:
                _ = _rpc.RespondErrorAsync(idRaw, -32601, $"Unsupported server request: {method}");
                Emit(new RawDiagnostic("stdout", $"declined unsupported server request {method}"));
                break;
        }
    }

    private void Decide(string idRaw, string method, CodexPolicy.Decision d, string tool, string summary, JsonElement p)
    {
        if (d.Level == PermissionLevel.Ask && _sessionGrants.ContainsKey(d.GrantKey))
        {
            _ = _rpc.RespondAsync(idRaw, new JsonObject { ["decision"] = "accept" });
            Emit(new ApprovalAutoResolved(idRaw, d.Category, tool, summary, ApprovalDecision.Allow, $"user always allows {d.Reason} in this session"));
            return;
        }
        switch (d.Level)
        {
            case PermissionLevel.Allow:
                _ = _rpc.RespondAsync(idRaw, new JsonObject { ["decision"] = "accept" });
                Emit(new ApprovalAutoResolved(idRaw, d.Category, tool, summary, ApprovalDecision.Allow, $"policy allows {d.Reason}"));
                break;
            case PermissionLevel.Deny:
                _ = _rpc.RespondAsync(idRaw, new JsonObject { ["decision"] = "decline" });
                Emit(new ApprovalAutoResolved(idRaw, d.Category, tool, summary, ApprovalDecision.Deny, $"policy denies {d.Reason}"));
                break;
            default:
                _pending[idRaw] = new Pending(idRaw, method, d, tool, summary);
                Emit(new ApprovalRequested(idRaw, d.Category, tool, summary, _redactor.Redact(Truncate(p.GetRawText()))));
                break;
        }
    }

    public async Task<bool> RespondToApprovalAsync(string providerRequestId, ApprovalDecision decision, string? reason = null)
    {
        if (_rpc.IsClosed || !_pending.TryRemove(providerRequestId, out var pending)) return false;
        var value = decision switch { ApprovalDecision.Allow or ApprovalDecision.AllowAlways => "accept", ApprovalDecision.Cancelled => "cancel", _ => "decline" };
        if (decision == ApprovalDecision.AllowAlways) _sessionGrants[pending.Decision.GrantKey] = 0;
        try
        {
            await _rpc.RespondAsync(pending.IdRaw, new JsonObject { ["decision"] = value }).ConfigureAwait(false);
            if (decision == ApprovalDecision.AllowAlways)
            {
                // Requests of the same kind that are already waiting are covered by the answer as well.
                foreach (var (id, other) in _pending)
                {
                    if (other.Decision.GrantKey != pending.Decision.GrantKey || !_pending.TryRemove(id, out _)) continue;
                    await _rpc.RespondAsync(other.IdRaw, new JsonObject { ["decision"] = "accept" }).ConfigureAwait(false);
                    Emit(new ApprovalAutoResolved(id, other.Decision.Category, other.Tool, other.Summary, ApprovalDecision.Allow, $"user always allows {other.Decision.Reason} in this session"));
                }
            }
        }
        catch (ProviderException) { return false; }
        return true;
    }

    public async Task InterruptAsync()
    {
        if (_turnActive == 0 || _rpc.IsClosed) return;
        _state.InterruptRequested = true;
        // The turn id arrives with turn/started; wait briefly for it if the interrupt races the start.
        for (var i = 0; i < 50 && _state.TurnId == null && _turnActive != 0; i++) await Task.Delay(100).ConfigureAwait(false);
        if (_state.TurnId is not { } turnId) return;
        try { await _rpc.RequestAsync("turn/interrupt", new JsonObject { ["threadId"] = ProviderSessionId, ["turnId"] = turnId }, TimeSpan.FromSeconds(10)).ConfigureAwait(false); }
        catch (ProviderException) { /* the pump terminates the process after the grace period */ }
    }

    public async IAsyncEnumerable<AgentEvent> RunTurnAsync(string prompt, [EnumeratorCancellation] CancellationToken ct)
    {
        if (Interlocked.CompareExchange(ref _turnActive, 1, 0) != 0) throw new InvalidOperationException("A turn is already active on this session.");
        var channel = Channel.CreateUnbounded<AgentEvent>(new UnboundedChannelOptions { SingleReader = true });
        _turn = channel;
        try
        {
            _state.InterruptRequested = false; _state.LastError = null; _state.LastAgentMessage = "";
            var p = new JsonObject { ["threadId"] = ProviderSessionId, ["input"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = prompt }) };
            if (_options.Effort.Length > 0) p["effort"] = _options.Effort;
            var startError = await TryStartAsync(p, ct).ConfigureAwait(false);
            if (startError != null)
            {
                yield return new ProviderError(startError.Kind, startError.Message);
                yield return new TurnCompleted(TurnOutcome.Failed, "", startError.Message);
                yield break;
            }
            await foreach (var e in TurnPump.PumpAsync(channel.Reader, InterruptAsync, _rpc.Transport.Kill, _options.IdleTimeout, () => !_pending.IsEmpty, () => _state.LastAgentMessage, "Codex", ct).ConfigureAwait(false))
                yield return e;
        }
        finally
        {
            _turn = null;
            Volatile.Write(ref _turnActive, 0);
        }
    }

    private async Task<ProviderException?> TryStartAsync(JsonObject p, CancellationToken ct)
    {
        try { await _rpc.RequestAsync("turn/start", p, RpcTimeout, ct).ConfigureAwait(false); return null; }
        catch (ProviderException ex) { return ex; }
        catch (OperationCanceledException) { return new ProviderException(ProviderErrorKind.Other, "Cancelled before the turn started."); }
    }

    private static string Truncate(string s) => s.Length > 4000 ? s[..4000] + "…" : s;

    public ValueTask DisposeAsync() => _rpc.DisposeAsync();
}
