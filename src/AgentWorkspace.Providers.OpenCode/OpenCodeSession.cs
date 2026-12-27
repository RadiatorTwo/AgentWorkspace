using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using AgentWorkspace.Core.Abstractions;
using AgentWorkspace.Core.Permissions;
using AgentWorkspace.Core.Providers;
using AgentWorkspace.Infrastructure;

namespace AgentWorkspace.Providers.OpenCode;

/// <summary>One <c>opencode acp</c> process hosting one session. Turns are strictly sequential.</summary>
public sealed class OpenCodeSession : IAgentSession
{
    private sealed record Pending(OpenCodePolicy.Decision Decision, string Tool, string Summary);

    /// <summary>The generated config asks for permission only on this agent.</summary>
    private const string Agent = "build";
    /// <summary>The version the adapter's protections were checked with. An older one may not know them, above all the switch for project configuration.</summary>
    private static readonly Version MinimumVersion = new(2, 6, 7);
    private const string ConfigMissing = "The generated OpenCode configuration file is missing. Without it OpenCode runs tools without asking the host, so ";
    private static readonly TimeSpan RpcTimeout = TimeSpan.FromSeconds(60);

    private readonly AcpRpc _rpc;
    private readonly SessionOptions _options;
    private readonly string _configPath;
    private readonly ISecretRedactor _redactor;
    private readonly TimeSpan _cancelGrace;
    private readonly IReadOnlyList<string> _directories;
    /// <summary>Guards the mapper state, the current turn and the order of its events: the read loop, the prompt's answer and the user's answers run on different threads.</summary>
    private readonly Lock _gate = new();
    private readonly OpenCodeMapperState _state = new();
    private readonly ConcurrentDictionary<string, Pending> _pending = new();
    /// <summary>Request kinds the user answered with "always allow". Only ever upgrades Ask; a Deny policy is never overridden.</summary>
    private readonly ConcurrentDictionary<string, byte> _sessionGrants = new();
    /// <summary>Null as soon as the turn has its TurnCompleted.</summary>
    private Channel<AgentEvent>? _turn;
    /// <summary>Collects option updates while the session starts.</summary>
    private readonly OpenCodeOptionUpdates _updates = new();
    /// <summary>The agent OpenCode reported last, in an answer or an update; "" when it reported none that can be read.</summary>
    private string _mode = "";
    /// <summary>When the usage limit of the current turn was reported. Its retry time counts from then, not from the end of the turn.</summary>
    private DateTimeOffset _limitedAt;
    /// <summary>Set once the session is known to run as <see cref="Agent"/>. From then on leaving it ends the session.</summary>
    private bool _started;
    /// <summary>Why the session was ended; null while it may go on.</summary>
    private string? _ended;
    private int _turnActive;
    private bool _rolePromptDue;

    public string LocalSessionId => _options.LocalSessionId;
    public string? ProviderSessionId { get; private set; }
    public OwnedProcessIdentity? Process => _rpc.Transport.Identity;
    public bool IsTurnActive => _turnActive != 0;

    private OpenCodeSession(AcpRpc rpc, SessionOptions options, string configPath, TimeSpan cancelGrace, ISecretRedactor redactor)
    {
        _rpc = rpc; _options = options; _configPath = configPath; _cancelGrace = cancelGrace; _redactor = redactor;
        _directories = [options.WorkingDirectory, .. options.AdditionalDirectories];
        rpc.OnResult = result => { lock (_gate) SeeAgent(OpenCodeEventMapper.Prop(result, "configOptions")); };
        rpc.OnNotification = OnNotification;
        rpc.OnServerRequest = OnServerRequest;
        rpc.OnDiagnostic = (stream, line) => { lock (_gate) Emit(new RawDiagnostic(stream, Clip(line, 4000))); };
        rpc.OnClosed = message => { _updates.Close(_redactor.Redact(message)); lock (_gate) FailTurn(ProviderErrorKind.ProcessExited, message, "process exited"); };
    }

    /// <summary>The orchestrator MCP server this session gets; null when it has none or may not delegate.</summary>
    internal static McpServerRef? Orchestrator(SessionOptions o) => o.Permissions.Delegation == PermissionLevel.Deny ? null : o.OrchestratorMcp;

    /// <param name="modelValue">Value of OpenCode's <c>model</c> option (<c>provider/model</c>); empty takes the endpoint's first model, or keeps OpenCode's choice without an endpoint.</param>
    /// <param name="configPath">The config file the process was started with. The session deletes it when it is disposed.</param>
    /// <param name="endpoint">The custom endpoint whose models are the only ones this session may use; null for the built-in provider.</param>
    public static async Task<OpenCodeSession> CreateAsync(AcpRpc rpc, SessionOptions o, string modelValue, string configPath, OpenCodeEndpoint? endpoint, OpenCodeProviderOptions providerOptions, ISecretRedactor redactor, CancellationToken ct)
    {
        var session = new OpenCodeSession(rpc, o, configPath, providerOptions.CancelGrace, redactor);
        await InitializeAsync(rpc, redactor, ct).ConfigureAwait(false);

        var servers = new JsonArray();
        if (Orchestrator(o) is { } mcp)
            servers.Add(new JsonObject
            {
                ["type"] = "http", ["name"] = mcp.Name, ["url"] = mcp.Url,
                ["headers"] = new JsonArray(new JsonObject { ["name"] = "Authorization", ["value"] = "Bearer " + mcp.BearerToken }),
            });
        var p = new JsonObject { ["cwd"] = o.WorkingDirectory, ["additionalDirectories"] = new JsonArray([.. o.AdditionalDirectories.Select(d => (JsonNode)d)]), ["mcpServers"] = servers };
        JsonElement result;
        if (!string.IsNullOrEmpty(o.ResumeProviderSessionId))
        {
            p["sessionId"] = o.ResumeProviderSessionId;
            session.ProviderSessionId = o.ResumeProviderSessionId;
            lock (session._gate) session._state.CostBaseline = null;
            result = await CallAsync(rpc, "session/resume", p, redactor, ct).ConfigureAwait(false);
        }
        else
        {
            result = await CallAsync(rpc, "session/new", p, redactor, ct).ConfigureAwait(false);
            session.ProviderSessionId = OpenCodeEventMapper.Str(result, "sessionId");
            if (session.ProviderSessionId.Length == 0) throw new ProviderException(ProviderErrorKind.Protocol, "OpenCode did not return a session id.");
            session._rolePromptDue = o.RolePrompt.Length > 0;
        }

        var options = OpenCodeEventMapper.Prop(result, "configOptions");
        async Task SetAsync(string id, string value) =>
            options = OpenCodeEventMapper.Prop(await CallAsync(rpc, "session/set_config_option",
                new JsonObject { ["sessionId"] = session.ProviderSessionId, ["configId"] = id, ["value"] = value }, redactor, ct).ConfigureAwait(false), "configOptions");
        // Fail closed: under any other agent OpenCode would run tools without asking the host.
        static void RequireAgent(string mode)
        {
            if (mode != Agent)
                throw new ProviderException(ProviderErrorKind.PolicyUnenforceable, $"OpenCode does not run the session as its '{Agent}' agent, the only one that asks for permission. The session was not started.");
        }

        if (AgentOf(options) != Agent && OptionValues(ConfigOption(options, "mode")).Any(v => v.Value == Agent)) await SetAsync("mode", Agent).ConfigureAwait(false);
        RequireAgent(AgentOf(options));
        if (endpoint != null)
        {
            options = await session._updates.WaitForModelsAsync(options, endpoint, modelValue, providerOptions.ModelWait, ct).ConfigureAwait(false);
            var first = OptionValues(ConfigOption(options, "model")).Select(v => v.Value).FirstOrDefault(endpoint.Owns)
                ?? throw await OpenCodeEndpointCheck.WhyNoModelsAsync(endpoint, modelValue, providerOptions.EndpointTimeout, redactor, ct).ConfigureAwait(false);
            if (modelValue.Length == 0) modelValue = first;
        }
        if (modelValue.Length > 0)
        {
            if (!OptionValues(ConfigOption(options, "model")).Any(v => v.Value == modelValue))
                throw new ProviderException(ProviderErrorKind.ModelUnavailable, $"OpenCode does not offer the model '{modelValue}'.");
            await SetAsync("model", modelValue).ConfigureAwait(false);
            if (endpoint != null && OpenCodeEventMapper.Str(ConfigOption(options, "model"), "currentValue") is var current && !endpoint.Owns(current))
                throw new ProviderException(ProviderErrorKind.ModelUnavailable, $"OpenCode did not switch to '{modelValue}'; it reports '{current}'. The session was not started.");
        }
        if (o.Effort.Length > 0 && ConfigOption(options, "effort").ValueKind == JsonValueKind.Object) await SetAsync("effort", o.Effort).ConfigureAwait(false);
        RequireAgent(AgentOf(options));
        // OpenCode has read the file by now, so it was there if it still is.
        if (!File.Exists(configPath)) throw new ProviderException(ProviderErrorKind.PolicyUnenforceable, ConfigMissing + "the session was not started.");
        session._updates.Close("The session has started.");
        lock (session._gate)
        {
            // An update can have followed the last answer. One from before it is outdated by it.
            RequireAgent(session._mode);
            session._started = true;
        }
        return session;
    }

    /// <summary>Fails closed on an OpenCode that is older than <see cref="MinimumVersion"/> or does not say.</summary>
    internal static async Task InitializeAsync(AcpRpc rpc, ISecretRedactor redactor, CancellationToken ct)
    {
        var result = await CallAsync(rpc, "initialize", new JsonObject
        {
            ["protocolVersion"] = 1, ["clientCapabilities"] = new JsonObject(), ["clientInfo"] = new JsonObject { ["name"] = "agentworkspace", ["version"] = "0.1.0" },
        }, redactor, ct).ConfigureAwait(false);
        string version;
        try { version = OpenCodeEventMapper.Str(OpenCodeEventMapper.Prop(result, "agentInfo"), "version"); }
        // A string that is not valid Unicode.
        catch (InvalidOperationException) { version = ""; }
        if (!IsSupported(version))
            throw new ProviderException(ProviderErrorKind.PolicyUnenforceable, (version.Length == 0 ? "OpenCode reports no version." : $"OpenCode reports version '{redactor.Redact(version)}'.") +
                $" Version {MinimumVersion} or later is needed: an older one may not know the settings that make it ask for permission. Update OpenCode.");
    }

    /// <summary>A pre-release counts as older than its release.</summary>
    private static bool IsSupported(string reported)
    {
        var version = reported.TrimStart('v').Split('+')[0];
        return Version.TryParse(version.Split('-')[0], out var v) && (v > MinimumVersion || v == MinimumVersion && !version.Contains('-'));
    }

    /// <summary>A request outside a turn. Failures become a <see cref="ProviderException"/> whose text is redacted; the original is not attached, since it is not.</summary>
    internal static async Task<JsonElement> CallAsync(AcpRpc rpc, string method, JsonObject p, ISecretRedactor redactor, CancellationToken ct)
    {
        try { return await rpc.RequestAsync(method, p, RpcTimeout, ct).ConfigureAwait(false); }
        catch (AcpRpcException ex) { throw new ProviderException(OpenCodeEventMapper.Classify(ex.Error), $"OpenCode refused '{method}': {redactor.Redact(ex.Message)}"); }
        catch (ProviderException ex) { throw new ProviderException(ex.Kind, redactor.Redact(ex.Message)); }
    }

    /// <summary>The entry of <c>configOptions</c> with that id; undefined when there is none.</summary>
    internal static JsonElement ConfigOption(JsonElement configOptions, string id) =>
        configOptions.ValueKind == JsonValueKind.Array ? configOptions.EnumerateArray().FirstOrDefault(o => OpenCodeEventMapper.Str(o, "id") == id) : default;

    /// <summary>The agent the options name; "" when there is none or it cannot be read.</summary>
    private static string AgentOf(JsonElement configOptions)
    {
        try { return OpenCodeEventMapper.Str(ConfigOption(configOptions, "mode"), "currentValue"); }
        // A string that is not valid Unicode.
        catch (InvalidOperationException) { return ""; }
    }

    /// <summary>The values of a select option. Groups of values are flattened.</summary>
    internal static IEnumerable<(string Value, string Name)> OptionValues(JsonElement option) => OpenCodeEventMapper.Items(option, "options").SelectMany(o =>
        OpenCodeEventMapper.Prop(o, "options").ValueKind == JsonValueKind.Array ? OptionValues(o) : [(OpenCodeEventMapper.Str(o, "value"), OpenCodeEventMapper.Str(o, "name"))]);

    // Emit, CancelPending, FailTurn, SeeAgent and EndSession are called with _gate held.
    private void Emit(AgentEvent e) => _turn?.Writer.TryWrite(e switch
    {
        // The agent can read the endpoint's key from its environment, so it can turn up in anything it writes.
        TextDelta x => x with { Text = _redactor.Redact(x.Text) },
        MessageCompleted x => x with { Text = _redactor.Redact(x.Text) },
        ReasoningSummary x => x with { Text = _redactor.Redact(x.Text) },
        ToolCallStarted x => x with { ToolName = _redactor.Redact(x.ToolName), InputJson = _redactor.Redact(x.InputJson) },
        ToolCallCompleted x => x with { ToolName = _redactor.Redact(x.ToolName), Output = _redactor.Redact(x.Output) },
        FileOperationObserved x => x with { Path = _redactor.Redact(x.Path) },
        // Their summary and details were redacted before they were cut.
        ApprovalRequested x => x with { ToolName = _redactor.Redact(x.ToolName) },
        ApprovalAutoResolved x => x with { ToolName = _redactor.Redact(x.ToolName), Reason = _redactor.Redact(x.Reason) },
        UsageReported x => x with { RawJson = _redactor.Redact(x.RawJson) },
        UsageLimitStatus x => x with { RawJson = _redactor.Redact(x.RawJson) },
        ProviderError x => x with { Message = _redactor.Redact(x.Message) },
        TurnCompleted x => x with { FinalText = _redactor.Redact(x.FinalText), Error = x.Error == null ? null : _redactor.Redact(x.Error) },
        _ => e,
    });

    private void CancelPending(string reason)
    {
        foreach (var id in _pending.Keys)
            if (_pending.TryRemove(id, out var p)) Emit(new ApprovalAutoResolved(id, p.Decision.Category, p.Tool, p.Summary, ApprovalDecision.Cancelled, reason));
    }

    private void FailTurn(ProviderErrorKind kind, string message, string pendingReason)
    {
        CancelPending(pendingReason);
        if (_turn == null) return;
        foreach (var e in _state.TakeThought()) Emit(e);
        Emit(new ProviderError(kind, message));
        Emit(new TurnCompleted(_state.InterruptRequested && kind != ProviderErrorKind.PolicyUnenforceable ? TurnOutcome.Interrupted : TurnOutcome.Failed, _state.LastAgentMessage, message));
        _turn = null;
    }

    /// <param name="configOptions">Undefined when the message carried none.</param>
    private void SeeAgent(JsonElement configOptions)
    {
        if (configOptions.ValueKind == JsonValueKind.Undefined) return;
        _mode = AgentOf(configOptions);
        if (_started && _mode != Agent)
            EndSession((_mode.Length > 0 ? $"OpenCode switched the session to its '{_mode}' agent." : "OpenCode reported no readable agent for the session.") + $" Only '{Agent}' asks the host before a tool runs, so the session was ended.");
    }

    /// <summary>Ends the session because OpenCode would run tools without asking.</summary>
    private void EndSession(string reason)
    {
        if (_ended != null) return;
        _ended = reason;
        var open = new List<string>();
        foreach (var id in _pending.Keys)
            if (_pending.TryRemove(id, out var p))
            {
                open.Add(id);
                Emit(new ApprovalAutoResolved(id, p.Decision.Category, p.Tool, p.Summary, ApprovalDecision.Deny, "session ended"));
            }
        FailTurn(ProviderErrorKind.PolicyUnenforceable, _ended, "session ended");
        _ = EndProcessAsync(open);
    }

    private async Task EndProcessAsync(List<string> open)
    {
        // Bounded: a process that no longer reads its input must not outlive this.
        await Task.WhenAny(Task.WhenAll(open.Select(id => AnswerAsync(id, "reject"))), Task.Delay(TimeSpan.FromSeconds(1))).ConfigureAwait(false);
        _rpc.Transport.Kill();
    }

    private void OnNotification(string method, JsonElement p)
    {
        _updates.Add(method, p);
        lock (_gate)
        {
            SeeAgent(OpenCodeOptionUpdates.Read(method, p));
            var limited = _state.UsageLimit != null;
            var any = false;
            if (method == "session/update")
                foreach (var e in OpenCodeEventMapper.MapUpdate(OpenCodeEventMapper.Prop(p, "update"), _state)) { any = true; Emit(e); }
            // Waiting is left to the host, which can move the work to another provider meanwhile.
            if (!limited && _state.UsageLimit is { } limit && _turn != null)
            {
                _limitedAt = DateTimeOffset.UtcNow;
                _ = CancelTurnAsync("usage limit");
                _ = EndLimitedTurnAsync(_turn, limit);
            }
            if (!any && p.ValueKind != JsonValueKind.Undefined) Emit(new RawDiagnostic("stdout", Clip(method + " " + p.GetRawText(), 4000)));
        }
    }

    private void OnServerRequest(string idRaw, string method, JsonElement p)
    {
        if (method != "session/request_permission")
        {
            _ = SendAsync(() => _rpc.RespondErrorAsync(idRaw, -32601, $"Unsupported server request: {method}"));
            lock (_gate) Emit(new RawDiagnostic("stdout", Clip($"declined unsupported server request {method}", 4000)));
            return;
        }
        OpenCodePolicy.Decision d; string tool = "", summary = "";
        try
        {
            var call = OpenCodeEventMapper.Prop(p, "toolCall");
            tool = OpenCodeEventMapper.Str(call, "name");
            var kind = OpenCodeEventMapper.Str(call, "kind");
            var title = OpenCodeEventMapper.Str(call, "title");
            var command = OpenCodeEventMapper.Str(OpenCodeEventMapper.Prop(call, "rawInput"), "command") is { Length: > 0 } c ? c : title;
            summary = Clip(kind == "execute" ? command : title, 400);
            d = OpenCodePolicy.Classify(_options.Permissions, kind, tool, command, Paths(call), _directories, Orchestrator(_options)?.Name);
        }
        // A string that is not valid Unicode cannot be read, so it cannot be judged.
        catch (InvalidOperationException) { d = new(PermissionCategory.Commands, PermissionLevel.Deny, "unreadable request"); }

        if (string.IsNullOrWhiteSpace(summary)) summary = string.IsNullOrWhiteSpace(tool) ? d.Reason : Clip(tool, 400);

        string? answer;
        lock (_gate)
        {
            if (_ended != null)
            {
                answer = "reject";
                Emit(new ApprovalAutoResolved(idRaw, d.Category, tool, summary, ApprovalDecision.Deny, "session ended"));
            }
            else if (d.Level == PermissionLevel.Deny)
            {
                answer = "reject";
                _state.RejectedSummary = summary;
                Emit(new ApprovalAutoResolved(idRaw, d.Category, tool, summary, ApprovalDecision.Deny, $"policy denies {d.Reason}"));
            }
            // The turn is over or being cancelled: nothing may run any more, and nobody is left to ask.
            else if (_turn == null || _state.InterruptRequested || _state.UsageLimit != null) answer = null;
            else if (d.Level == PermissionLevel.Allow || _sessionGrants.ContainsKey(d.GrantKey))
            {
                answer = "once";
                Emit(new ApprovalAutoResolved(idRaw, d.Category, tool, summary, ApprovalDecision.Allow, d.Level == PermissionLevel.Allow ? $"policy allows {d.Reason}" : $"user always allows {d.Reason} in this session"));
            }
            else
            {
                _pending[idRaw] = new Pending(d, tool, summary);
                Emit(new ApprovalRequested(idRaw, d.Category, tool, summary, Clip(p.GetRawText(), 4000)));
                return;
            }
        }
        _ = AnswerAsync(idRaw, answer);
    }

    /// <summary>Every path a request names. An entry that names none that can be read becomes "", which the policy treats as outside.</summary>
    private static List<string> Paths(JsonElement call)
    {
        var input = OpenCodeEventMapper.Prop(call, "rawInput");
        var paths = OpenCodeEventMapper.Items(call, "locations").Select(l => OpenCodeEventMapper.Str(l, "path")).ToList();
        foreach (var field in new[] { "path", "filePath" })
            if (OpenCodeEventMapper.Prop(input, field).ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)) paths.Add(OpenCodeEventMapper.Str(input, field));
        return paths.ConvertAll(path => !path.StartsWith("file:", StringComparison.OrdinalIgnoreCase) ? path
            : Uri.TryCreate(path, UriKind.Absolute, out var uri) && uri is { IsFile: true, Query: "", Fragment: "" } ? uri.LocalPath : "");
    }

    /// <param name="optionId">Null answers that the request was cancelled.</param>
    /// <returns>False when the process no longer takes the answer.</returns>
    private Task<bool> AnswerAsync(string idRaw, string? optionId) => SendAsync(() => _rpc.RespondAsync(idRaw, new JsonObject
    {
        ["outcome"] = optionId == null ? new JsonObject { ["outcome"] = "cancelled" } : new JsonObject { ["outcome"] = "selected", ["optionId"] = optionId },
    }));

    private static async Task<bool> SendAsync(Func<Task> send)
    {
        try { await send().ConfigureAwait(false); return true; }
        catch (ProviderException) { return false; }
    }

    public async Task<bool> RespondToApprovalAsync(string providerRequestId, ApprovalDecision decision, string? reason = null)
    {
        Pending? pending;
        var covered = new List<string>();
        lock (_gate)
        {
            if (_rpc.IsClosed || !_pending.TryRemove(providerRequestId, out pending)) return false;
            if (decision == ApprovalDecision.Deny) _state.RejectedSummary = pending.Summary;
            if (decision == ApprovalDecision.AllowAlways)
            {
                _sessionGrants[pending.Decision.GrantKey] = 0;
                // Requests of the same kind that are already waiting are covered by the answer as well.
                foreach (var (id, other) in _pending)
                {
                    if (other.Decision.GrantKey != pending.Decision.GrantKey || !_pending.TryRemove(id, out _)) continue;
                    covered.Add(id);
                    Emit(new ApprovalAutoResolved(id, other.Decision.Category, other.Tool, other.Summary, ApprovalDecision.Allow, $"user always allows {other.Decision.Reason} in this session"));
                }
            }
        }
        var delivered = await AnswerAsync(providerRequestId, decision switch
        {
            // Never "always": how far OpenCode's own rule reaches is unknown, and it could keep later requests from the host. The grant above does the remembering.
            ApprovalDecision.Allow or ApprovalDecision.AllowAlways => "once",
            ApprovalDecision.Cancelled => null,
            _ => "reject",
        }).ConfigureAwait(false);
        foreach (var id in covered) await AnswerAsync(id, "once").ConfigureAwait(false);
        return delivered;
    }

    public Task InterruptAsync()
    {
        lock (_gate)
        {
            if (_turn == null || _rpc.IsClosed) return Task.CompletedTask;
            _state.InterruptRequested = true;
            // If OpenCode does not react, the pump terminates the process after the grace period.
            return CancelTurnAsync("interrupted");
        }
    }

    /// <summary>Asks OpenCode to end the turn. Called with _gate held. The turn ends with the answer to its prompt.</summary>
    private async Task CancelTurnAsync(string reason)
    {
        List<string> open = [.. _pending.Keys];
        CancelPending(reason);
        await SendAsync(() => _rpc.NotifyAsync("session/cancel", new JsonObject { ["sessionId"] = ProviderSessionId })).ConfigureAwait(false);
        // ACP requires a client that cancels to answer the open permission requests with "cancelled".
        foreach (var id in open) await AnswerAsync(id, null).ConfigureAwait(false);
    }

    /// <summary>Ends a turn cancelled because of a usage limit, and with it the process, when OpenCode does not end it within the grace period.</summary>
    private async Task EndLimitedTurnAsync(Channel<AgentEvent> turn, AcpError limit)
    {
        await Task.Delay(_cancelGrace).ConfigureAwait(false);
        lock (_gate)
        {
            if (_turn != turn) return;
            CancelPending("usage limit");
            foreach (var e in MapError(limit, _limitedAt)) Emit(e);
            _turn = null;
        }
        _rpc.Transport.Kill();
    }

    /// <summary>
    /// Keeps OpenCode from reading the prompt as a slash command: a command file can run shell commands and switch the agent without asking.
    /// OpenCode ignores leading white space as JavaScript's trim does, which counts U+FEFF as well.
    /// </summary>
    private static string AsText(string prompt) => prompt.FirstOrDefault(c => !char.IsWhiteSpace(c) && c != '\uFEFF') == '/' ? "Message:\n" + prompt : prompt;

    public async IAsyncEnumerable<AgentEvent> RunTurnAsync(string prompt, [EnumeratorCancellation] CancellationToken ct)
    {
        if (Interlocked.CompareExchange(ref _turnActive, 1, 0) != 0) throw new InvalidOperationException("A turn is already active on this session.");
        var channel = Channel.CreateUnbounded<AgentEvent>(new UnboundedChannelOptions { SingleReader = true });
        try
        {
            lock (_gate)
            {
                // Clears what a turn without an answer, or a late update, left behind.
                _state.EndTurn();
                _turn = channel;
                // OpenCode watches the file and drops the rules when it disappears.
                if (!File.Exists(_configPath)) EndSession(ConfigMissing + "the session was ended.");
                if (_ended != null) FailTurn(ProviderErrorKind.PolicyUnenforceable, _ended, "session ended");
                else
                {
                    var blocks = new JsonArray();
                    if (_rolePromptDue) blocks.Add(new JsonObject { ["type"] = "text", ["text"] = _options.RolePrompt, ["annotations"] = new JsonObject { ["audience"] = new JsonArray("assistant") } });
                    _rolePromptDue = false;
                    blocks.Add(new JsonObject { ["type"] = "text", ["text"] = AsText(prompt) });
                    // Written under the lock, so that the cancel notification of an interrupt cannot overtake the prompt.
                    _ = FinishTurnAsync(_rpc.RequestAsync("session/prompt", new JsonObject { ["sessionId"] = ProviderSessionId, ["prompt"] = blocks }, null, CancellationToken.None), channel);
                }
            }
            await foreach (var e in TurnPump.PumpAsync(channel.Reader, InterruptAsync, _rpc.Transport.Kill, _options.IdleTimeout, () => !_pending.IsEmpty, () => _redactor.Redact(_state.LastAgentMessage), "OpenCode", ct).ConfigureAwait(false))
                yield return e;
        }
        finally
        {
            lock (_gate) _turn = null;
            Volatile.Write(ref _turnActive, 0);
        }
    }

    /// <summary>Waits for the answer to the prompt and ends the turn with it.</summary>
    private async Task FinishTurnAsync(Task<JsonElement> prompt, Channel<AgentEvent> turn)
    {
        Func<IEnumerable<AgentEvent>> map;
        try
        {
            var result = await prompt.ConfigureAwait(false);
            // "cancelled" is then the answer to our own cancel, not to an interrupt.
            map = () => _state.UsageLimit is { } limit && OpenCodeEventMapper.Str(result, "stopReason") == "cancelled" ? MapError(limit, _limitedAt) : OpenCodeEventMapper.MapPromptResult(result, _state);
        }
        catch (AcpRpcException ex)
        {
            map = () => _state.InterruptRequested ? OpenCodeEventMapper.MapInterrupted(_state)
                : _state.UsageLimit is { } limit ? MapError(limit, _limitedAt) : MapError(ex.Error, DateTimeOffset.UtcNow);
        }
        catch (ProviderException ex)
        {
            // The process is gone. OnClosed reports the same; whichever comes first ends the turn.
            lock (_gate) if (_turn == turn) FailTurn(ex.Kind, ex.Message, "process exited");
            return;
        }
        lock (_gate)
        {
            if (_turn != turn) return;
            CancelPending("turn ended");
            foreach (var e in map()) Emit(e);
            _turn = null;
        }
    }

    private IEnumerable<AgentEvent> MapError(AcpError e, DateTimeOffset at) => OpenCodeEventMapper.MapPromptError(e with { Message = _redactor.Redact(e.Message) }, _state, at);

    /// <summary>Redacts before cutting, so that no part of a secret survives at the cut.</summary>
    private string Clip(string s, int length) => _redactor.Redact(s) is var r && r.Length > length ? r[..length] + "…" : r;

    public async ValueTask DisposeAsync()
    {
        try { await _rpc.DisposeAsync().ConfigureAwait(false); }
        finally { DeleteConfig(_configPath); }
    }

    /// <summary>A file that cannot be deleted stays behind; it holds no secret.</summary>
    internal static void DeleteConfig(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
