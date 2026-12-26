using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentWorkspace.Core.Permissions;
using AgentWorkspace.Core.Providers;
using AgentWorkspace.Infrastructure;
using AgentWorkspace.Providers.Claude;
using AgentWorkspace.Providers.Codex;
using AgentWorkspace.Tests.Support;

namespace AgentWorkspace.Tests;

/// <summary>Adapter tests against RECORDED protocol fixtures and scripted transports (mock; real CLI tests live in IntegrationTests).</summary>
public class ClaudeAdapterTests
{
    private static readonly string Dir = TestHost.NewDir("claude-fake");
    private static SessionOptions Opts(PermissionPolicy? p = null, TimeSpan? idle = null) => new() { LocalSessionId = "s", WorkingDirectory = Dir, Permissions = p ?? PermissionPolicy.ReadOnly, IdleTimeout = idle };

    private static (ClaudeSession, FakeTransport) Session(SessionOptions o, Action<string, FakeTransport>? onUser = null)
    {
        var t = new FakeTransport();
        t.OnWrite = (line, tr) => { if (line.Contains("\"type\":\"user\"")) onUser?.Invoke(line, tr); };
        return (new ClaudeSession(t, o, "sid", new SecretRedactor()), t);
    }

    private static async Task<List<AgentEvent>> RunAsync(IAgentSession s, string prompt = "hi", Func<AgentEvent, Task>? on = null, CancellationToken ct = default)
    {
        var list = new List<AgentEvent>();
        await foreach (var e in s.RunTurnAsync(prompt, ct)) { list.Add(e); if (on != null) await on(e); }
        return list;
    }

    [Fact]
    public async Task Recorded_chat_maps_to_normalized_events()
    {
        var (s, _) = Session(Opts(), (_, t) => { foreach (var l in FakeTransport.Fixture("claude_chat.jsonl")) t.Out(l); });
        await using var _s = s;
        var ev = await RunAsync(s);
        Assert.IsType<TurnStarted>(ev[0]);
        Assert.Equal("claude-haiku-5-5", ev.OfType<SessionStarted>().Single().Model);
        Assert.Equal("pong", string.Concat(ev.OfType<TextDelta>().Select(d => d.Text)));
        Assert.Equal("pong", ev.OfType<MessageCompleted>().Single().Text);
        var usage = ev.OfType<UsageReported>().Single();
        Assert.Equal(4, usage.OutputTokens);
        Assert.NotNull(usage.CostUsd);
        var done = Assert.IsType<TurnCompleted>(ev[^1]);
        Assert.Equal(TurnOutcome.Completed, done.Outcome);
        Assert.Equal("pong", done.FinalText);
        Assert.DoesNotContain(ev, e => e is ReasoningSummary); // nothing is inferred when the provider sends none
        Assert.Equal(s.ProviderSessionId, ev.OfType<SessionStarted>().Single().ProviderSessionId);
    }

    [Fact]
    public async Task Recorded_mcp_tool_call_maps_to_tool_events()
    {
        var (s, _) = Session(Opts(), (_, t) => { foreach (var l in FakeTransport.Fixture("claude_mcp_tool.jsonl")) t.Out(l); });
        await using var _s = s;
        var ev = await RunAsync(s);
        var call = ev.OfType<ToolCallStarted>().Single();
        Assert.Equal("mcp__orchestrator__delegate_task", call.ToolName);
        var result = ev.OfType<ToolCallCompleted>().Single();
        Assert.Equal(call.CallId, result.CallId);
        Assert.False(result.IsError);
        Assert.Contains("T-1", result.Output);
    }

    [Fact]
    public async Task Malformed_output_is_kept_as_diagnostics_and_does_not_break_the_turn()
    {
        var (s, _) = Session(Opts(), (_, t) =>
        {
            t.Out("this is not json"); t.Out("{\"type\":"); t.Out("[1,2,3]"); t.Out("{\"type\":\"assistant\",\"message\":{\"content\":\"oops-not-an-array\"}}");
            t.Err("warning: something sk-ant-REDACTME1234567890abcdef");
            t.Out("{\"type\":\"result\",\"subtype\":\"success\",\"is_error\":false,\"result\":\"fine\"}");
        });
        await using var _s = s;
        var ev = await RunAsync(s);
        Assert.Equal(3, ev.OfType<RawDiagnostic>().Count(d => d.Stream == "malformed"));
        var err = ev.OfType<RawDiagnostic>().Single(d => d.Stream == "stderr");
        Assert.DoesNotContain("sk-ant-REDACTME", err.Line);
        Assert.Equal(TurnOutcome.Completed, Assert.IsType<TurnCompleted>(ev[^1]).Outcome);
    }

    [Fact]
    public async Task Process_exit_during_a_turn_is_reported_as_a_visible_failure()
    {
        var (s, _) = Session(Opts(), (_, t) => { t.Err("fatal: out of memory"); t.Exit(137); });
        await using var _s = s;
        var ev = await RunAsync(s);
        var error = ev.OfType<ProviderError>().Single();
        Assert.Equal(ProviderErrorKind.ProcessExited, error.Kind);
        Assert.Contains("137", error.Message); Assert.Contains("out of memory", error.Message);
        Assert.Equal(TurnOutcome.Failed, Assert.IsType<TurnCompleted>(ev[^1]).Outcome);
        // The dead session reports the failure again instead of hanging.
        var again = await RunAsync(s);
        Assert.Equal(TurnOutcome.Failed, Assert.IsType<TurnCompleted>(again[^1]).Outcome);
    }

    [Fact]
    public async Task Authentication_failure_is_classified()
    {
        var (s, _) = Session(Opts(), (_, t) => t.Out("{\"type\":\"result\",\"subtype\":\"success\",\"is_error\":true,\"result\":\"Invalid API key · Please run /login\"}"));
        await using var _s = s;
        var ev = await RunAsync(s);
        Assert.Equal(ProviderErrorKind.AuthenticationRequired, ev.OfType<ProviderError>().Single().Kind);
        Assert.Equal(TurnOutcome.Failed, Assert.IsType<TurnCompleted>(ev[^1]).Outcome);
    }

    [Fact]
    public async Task Silent_provider_hits_the_idle_timeout_and_the_owned_process_is_terminated()
    {
        var (s, t) = Session(Opts(idle: TimeSpan.FromMilliseconds(250)));
        await using var _s = s;
        var ev = await RunAsync(s);
        Assert.Equal(ProviderErrorKind.Timeout, ev.OfType<ProviderError>().First().Kind);
        Assert.Equal(TurnOutcome.Failed, Assert.IsType<TurnCompleted>(ev[^1]).Outcome);
        Assert.True(t.Killed);
    }

    [Fact]
    public async Task Cancellation_sends_a_graceful_interrupt()
    {
        var (s, t) = Session(Opts());
        t.OnWrite = (line, tr) =>
        {
            if (line.Contains("\"subtype\":\"interrupt\"")) tr.Out("{\"type\":\"result\",\"subtype\":\"error_during_execution\",\"is_error\":true,\"terminal_reason\":\"aborted_streaming\",\"result\":\"\"}");
        };
        await using var _s = s;
        using var cts = new CancellationTokenSource(150);
        var ev = await RunAsync(s, ct: cts.Token);
        Assert.Equal(TurnOutcome.Interrupted, Assert.IsType<TurnCompleted>(ev[^1]).Outcome);
        Assert.False(t.Killed);   // graceful path, no process termination needed
        Assert.DoesNotContain(ev, e => e is ProviderError);
    }

    private static string CanUse(string id, string tool, string inputJson) => $"{{\"type\":\"control_request\",\"request_id\":\"{id}\",\"request\":{{\"subtype\":\"can_use_tool\",\"tool_name\":\"{tool}\",\"input\":{inputJson}}}}}";
    private const string Done = "{\"type\":\"result\",\"subtype\":\"success\",\"is_error\":false,\"result\":\"done\"}";
    private static JsonElement Response(FakeTransport t, string id) { lock (t.Written) return JsonDocument.Parse(t.Written.Single(w => w.Contains("control_response") && w.Contains(id))).RootElement.GetProperty("response").GetProperty("response"); }

    [Fact]
    public async Task Denied_policy_is_answered_with_deny_and_never_reaches_the_user()
    {
        var file = JsonSerializer.Serialize(Path.Combine(Dir, "a.txt"));
        var (s, t) = Session(Opts(PermissionPolicy.ReadOnly), (_, tr) => { tr.Out(CanUse("r1", "Write", $"{{\"file_path\":{file},\"content\":\"x\"}}")); tr.Out(CanUse("r2", "Bash", "{\"command\":\"rm -rf /\"}")); tr.Out(Done); });
        await using var _s = s;
        var ev = await RunAsync(s);
        Assert.DoesNotContain(ev, e => e is ApprovalRequested);
        Assert.Equal(2, ev.OfType<ApprovalAutoResolved>().Count(a => a.Decision == ApprovalDecision.Deny));
        Assert.Equal("deny", Response(t, "r1").GetProperty("behavior").GetString());
        Assert.Equal("deny", Response(t, "r2").GetProperty("behavior").GetString());
        lock (t.Written) Assert.DoesNotContain(t.Written, w => w.Contains("\"behavior\":\"allow\""));
    }

    [Fact]
    public async Task Ask_policy_waits_for_the_user_and_a_denial_is_delivered()
    {
        var file = JsonSerializer.Serialize(Path.Combine(Dir, "a.txt"));
        var (s, t) = Session(Opts(PermissionPolicy.ReadOnly with { Write = PermissionLevel.Ask }), (_, tr) => tr.Out(CanUse("r1", "Write", $"{{\"file_path\":{file},\"content\":\"x\"}}")));
        await using var _s = s;
        var ev = await RunAsync(s, on: async e =>
        {
            if (e is not ApprovalRequested a) return;
            Assert.Equal(PermissionCategory.Write, a.Category);
            lock (t.Written) Assert.DoesNotContain(t.Written, w => w.Contains("control_response") && w.Contains("r1")); // nothing decided yet
            Assert.True(await s.RespondToApprovalAsync(a.ProviderRequestId, ApprovalDecision.Deny));
            Assert.False(await s.RespondToApprovalAsync(a.ProviderRequestId, ApprovalDecision.Allow));                  // cannot be answered twice
            t.Out(Done);
        });
        Assert.Equal("deny", Response(t, "r1").GetProperty("behavior").GetString());
        Assert.False(await s.RespondToApprovalAsync("unknown", ApprovalDecision.Allow));
    }

    [Fact]
    public void Streamed_text_and_its_completed_message_share_one_id_when_a_thinking_block_precedes_the_text()
    {
        // Claude Code streams blocks with their index in the API message, but reports each finished block as its own
        // "assistant" message holding a single block. A text block after a thinking block is index 1 while streaming and 0 when completed.
        static JsonElement J(string s) => JsonDocument.Parse(s).RootElement;
        static string Delta(int index, string text) => $"{{\"type\":\"stream_event\",\"api_message_id\":\"msg_1\",\"event\":{{\"type\":\"content_block_delta\",\"index\":{index},\"delta\":{{\"type\":\"text_delta\",\"text\":\"{text}\"}}}}}}";
        static string Text(string text) => $"{{\"type\":\"assistant\",\"message\":{{\"id\":\"msg_1\",\"content\":[{{\"type\":\"text\",\"text\":\"{text}\"}}]}}}}";
        var state = new ClaudeMapperState();
        var ev = new[]
        {
            "{\"type\":\"assistant\",\"message\":{\"id\":\"msg_1\",\"content\":[{\"type\":\"thinking\",\"thinking\":\"\"}]}}",
            Delta(1, "one"), Text("one"),
            "{\"type\":\"assistant\",\"message\":{\"id\":\"msg_1\",\"content\":[{\"type\":\"tool_use\",\"id\":\"t1\",\"name\":\"Read\",\"input\":{}}]}}",
            Delta(3, "tw"), Delta(3, "o"), Text("two"),
        }.SelectMany(l => ClaudeEventMapper.Map(J(l), state).ToList()).ToList();
        var deltas = ev.OfType<TextDelta>().Select(d => d.MessageId).Distinct().ToList();
        var done = ev.OfType<MessageCompleted>().ToList();
        Assert.Equal(2, deltas.Count);
        Assert.Equal(deltas, done.Select(d => d.MessageId));
        Assert.Equal(["one", "two"], done.Select(d => d.Text));
        // Without streaming the completed message still gets an id of its own.
        Assert.Equal("msg_2:0", ClaudeEventMapper.Map(J("{\"type\":\"assistant\",\"message\":{\"id\":\"msg_2\",\"content\":[{\"type\":\"text\",\"text\":\"x\"}]}}"), state).OfType<MessageCompleted>().Single().MessageId);
    }

    private static string RateLimitLine(string status) => FakeTransport.Fixture("claude_chat.jsonl")
        .Single(l => l.Contains("\"type\":\"rate_limit_event\""))
        .Replace("\"rate_limit_info\":{\"status\":\"allowed\"", $"\"rate_limit_info\":{{\"status\":\"{status}\"");

    private static List<AgentEvent> MapLines(params string[] lines)
    {
        var state = new ClaudeMapperState();
        return lines.SelectMany(l => ClaudeEventMapper.Map(JsonDocument.Parse(l).RootElement, state).ToList()).ToList();
    }

    [Fact]
    public void Claude_allowed_rate_limit_event_reports_not_reached()
    {
        var status = Assert.IsType<UsageLimitStatus>(Assert.Single(MapLines(RateLimitLine("allowed"))));
        Assert.Equal("five_hour", status.Scope);
        Assert.False(status.Reached);
        Assert.Null(status.ResetsAt);
    }

    [Fact]
    public void Claude_rejected_rate_limit_event_reports_reached_with_reset_time()
    {
        var status = Assert.IsType<UsageLimitStatus>(Assert.Single(MapLines(RateLimitLine("rejected"))));
        Assert.True(status.Reached);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1798308600), status.ResetsAt);
    }

    [Fact]
    public void Claude_result_error_after_rejected_status_is_a_usage_limit()
    {
        var ev = MapLines(RateLimitLine("rejected"), "{\"type\":\"result\",\"subtype\":\"success\",\"is_error\":true,\"result\":\"API Error\"}");
        Assert.Equal(ProviderErrorKind.UsageLimit, Assert.Single(ev.OfType<ProviderError>()).Kind);
    }

    [Theory]
    [InlineData("allowed", true, false)]
    [InlineData("allowed_warning", true, false)]
    [InlineData("rejected", true, true)]
    [InlineData("allowed", false, true)]
    public void Claude_rejected_status_counts_only_without_usable_overage(string overageStatus, bool usingOverage, bool reached)
    {
        var line = RateLimitLine("rejected")
            .Replace("\"overageStatus\":\"rejected\"", $"\"overageStatus\":\"{overageStatus}\"")
            .Replace("\"isUsingOverage\":false", $"\"isUsingOverage\":{(usingOverage ? "true" : "false")}");
        var ev = MapLines(line, ErrorResult("API Error"));
        var status = Assert.Single(ev.OfType<UsageLimitStatus>());
        Assert.Equal(reached, status.Reached);
        Assert.Equal(reached, status.ResetsAt != null);
        Assert.Equal(reached ? ProviderErrorKind.UsageLimit : ProviderErrorKind.Other, Assert.Single(ev.OfType<ProviderError>()).Kind);
    }

    private static string ErrorResult(string text) => $"{{\"type\":\"result\",\"subtype\":\"success\",\"is_error\":true,\"result\":\"{text}\"}}";

    [Fact]
    public void Claude_successful_result_clears_the_rejected_status()
    {
        var ev = MapLines(RateLimitLine("rejected"), "{\"type\":\"result\",\"subtype\":\"success\",\"is_error\":false,\"result\":\"ok\"}", ErrorResult("Please run /login"));
        Assert.Equal(ProviderErrorKind.AuthenticationRequired, Assert.Single(ev.OfType<ProviderError>()).Kind);
    }

    [Fact]
    public void Claude_allowed_status_clears_the_rejected_status()
    {
        var ev = MapLines(RateLimitLine("rejected"), RateLimitLine("allowed"), ErrorResult("API Error"));
        Assert.Equal(ProviderErrorKind.Other, Assert.Single(ev.OfType<ProviderError>()).Kind);
    }

    [Theory]
    [InlineData("Claude AI usage limit reached|1798308600", true)]
    [InlineData("You've hit your session limit · resets 3pm", true)]
    [InlineData("API Error: 429 rate limit exceeded", false)]
    [InlineData("API Error: 529 Overloaded", false)]
    public void Claude_classifies_only_usage_limit_texts_as_limit(string msg, bool limit) =>
        Assert.Equal(limit, ClaudeEventMapper.ClassifyError(msg) == ProviderErrorKind.UsageLimit);

    [Fact]
    public async Task Read_outside_the_session_directories_asks_by_default_and_always_allow_covers_the_rest_of_the_session()
    {
        var outside = JsonSerializer.Serialize(Path.Combine(Path.GetTempPath(), "elsewhere"));
        var (s, t) = Session(Opts(), (_, tr) => { tr.Out(CanUse("r1", "Glob", $"{{\"pattern\":\"*\",\"path\":{outside}}}")); tr.Out(CanUse("r2", "Grep", $"{{\"pattern\":\"x\",\"path\":{outside}}}")); });
        await using var _s = s;
        var ev = await RunAsync(s, on: async e =>
        {
            if (e is not ApprovalRequested { ProviderRequestId: "r2" }) return;   // both requests are waiting now
            lock (t.Written) Assert.DoesNotContain(t.Written, w => w.Contains("control_response") && (w.Contains("\"r1\"") || w.Contains("\"r2\"")));
            Assert.True(await s.RespondToApprovalAsync("r1", ApprovalDecision.AllowAlways));
            Assert.False(await s.RespondToApprovalAsync("r2", ApprovalDecision.Deny));   // already covered by the answer to r1
            t.Out(CanUse("r3", "Read", $"{{\"file_path\":{outside}}}"));
            t.Out(CanUse("r4", "Bash", "{\"command\":\"dir\"}"));                       // a different kind, denied by policy: the grant does not widen
            t.Out(Done);
        });
        Assert.Equal(2, ev.OfType<ApprovalRequested>().Count());
        Assert.All(ev.OfType<ApprovalRequested>(), a => Assert.Equal(PermissionCategory.ExternalDirectories, a.Category));
        foreach (var id in new[] { "r1", "r2", "r3" }) Assert.Equal("allow", Response(t, id).GetProperty("behavior").GetString());
        Assert.Equal("deny", Response(t, "r4").GetProperty("behavior").GetString());
    }

    [Fact]
    public void Policy_classification_takes_the_most_restrictive_level()
    {
        var roots = new[] { Dir };
        var p = PermissionPolicy.Writer with { Commands = PermissionLevel.Allow };
        JsonElement J(string s) => JsonDocument.Parse(s).RootElement;
        Assert.Equal(PermissionLevel.Allow, ClaudePolicy.Classify(p, "Write", J($"{{\"file_path\":{JsonSerializer.Serialize(Path.Combine(Dir, "x"))}}}"), roots).Level);
        var outside = ClaudePolicy.Classify(p, "Write", J($"{{\"file_path\":{JsonSerializer.Serialize(Path.Combine(Path.GetTempPath(), "elsewhere", "x"))}}}"), roots);
        Assert.Equal(PermissionCategory.ExternalDirectories, outside.Category);
        Assert.Equal(PermissionLevel.Ask, outside.Level);   // outside paths ask by default
        Assert.Equal(PermissionLevel.Deny, ClaudePolicy.Classify(p with { ExternalDirectories = PermissionLevel.Deny }, "Write", J($"{{\"file_path\":{JsonSerializer.Serialize(Path.Combine(Path.GetTempPath(), "elsewhere", "x"))}}}"), roots).Level);
        Assert.Equal(PermissionLevel.Allow, ClaudePolicy.Classify(p, "Bash", J("{\"command\":\"cargo test\"}"), roots).Level);
        Assert.Equal(PermissionLevel.Deny, ClaudePolicy.Classify(p, "Bash", J("{\"command\":\"git commit -am x\"}"), roots).Level);
        Assert.Equal(PermissionCategory.GitPush, ClaudePolicy.Classify(p, "Bash", J("{\"command\":\"cd x && git push origin main\"}"), roots).Category);
        Assert.Equal(PermissionLevel.Ask, ClaudePolicy.Classify(p, "SomeNewTool", J("{}"), roots).Level);   // unknown tools are never auto-allowed
        Assert.Equal(PermissionLevel.Deny, ClaudePolicy.Classify(PermissionPolicy.ReadOnly, "mcp__orchestrator__delegate_task", J("{}"), roots).Level);
    }

    [Fact]
    public void Arguments_enforce_denied_categories_and_never_contain_bypass_flags_or_the_token()
    {
        var o = Opts(PermissionPolicy.Coordinator) with { OrchestratorMcp = new McpServerRef("orchestrator", "http://127.0.0.1:1/mcp", "supersecrettoken123"), RolePrompt = "role; $(rm -rf) \"quoted\"", Model = "opus", Effort = "high", AdditionalDirectories = ["C:/kit"] };
        var args = ClaudeProvider.BuildArguments(o, new ClaudeProviderOptions(), "sid", resume: false);
        Assert.DoesNotContain(args, a => a.Contains("dangerously") || a.Contains("bypassPermissions"));
        Assert.DoesNotContain(args, a => a.Contains("supersecrettoken123"));
        var disallowed = args[args.ToList().IndexOf("--disallowedTools") + 1].Split(',');
        foreach (var t in new[] { "Write", "Edit", "Bash", "PowerShell", "WebFetch", "Agent", "Task" }) Assert.Contains(t, disallowed);
        Assert.Contains("--strict-mcp-config", args);
        Assert.Equal("role; $(rm -rf) \"quoted\"", args[args.ToList().IndexOf("--append-system-prompt") + 1]); // passed verbatim as one argument, no shell
        Assert.Equal("sid", args[args.ToList().IndexOf("--session-id") + 1]);
        Assert.Contains("--resume", ClaudeProvider.BuildArguments(o, new ClaudeProviderOptions(), "sid", resume: true));
        // A worker without delegation gets no MCP server at all.
        Assert.DoesNotContain("--mcp-config", ClaudeProvider.BuildArguments(o with { Permissions = PermissionPolicy.Writer }, new ClaudeProviderOptions(), "sid", false));
    }

    [Fact]
    public async Task Unavailable_executable_is_reported_explicitly()
    {
        var p = new ClaudeProvider(new ClaudeProviderOptions { ExecutablePath = "definitely-not-installed-claude" }, new SecretRedactor());
        var status = await p.GetStatusAsync(default);
        Assert.False(status.ExecutableFound);
        var ex = await Assert.ThrowsAsync<ProviderException>(() => p.StartSessionAsync(Opts(), default));
        Assert.Equal(ProviderErrorKind.ExecutableNotFound, ex.Kind);
    }
}

public class CodexAdapterTests
{
    private static readonly string Dir = TestHost.NewDir("codex-fake");
    private static SessionOptions Opts(PermissionPolicy? p = null) => new() { LocalSessionId = "s", WorkingDirectory = Dir, Model = "m", Permissions = p ?? PermissionPolicy.ReadOnly };

    /// <summary>Scripted app-server: answers requests and replays recorded notifications when a turn starts.</summary>
    private static FakeTransport Server(string sandboxType = "readOnly", bool network = false, string[]? turnLines = null, Action<JsonNode, FakeTransport>? onRequest = null)
    {
        var t = new FakeTransport();
        t.OnWrite = (line, tr) =>
        {
            var m = JsonNode.Parse(line)!;
            var method = m["method"]?.GetValue<string>(); var id = m["id"];
            onRequest?.Invoke(m, tr);
            if (method == null || id == null) return;
            string Reply(string result) => $"{{\"jsonrpc\":\"2.0\",\"id\":{id.ToJsonString()},\"result\":{result}}}";
            switch (method)
            {
                case "initialize": tr.Out(Reply("{\"userAgent\":\"fake\"}")); break;
                case "config/read": tr.Out(Reply("{\"config\":{\"mcp_servers\":{\"fastsh\":{\"enabled\":true},\"other\":{\"enabled\":true}}}}")); break;
                case "thread/start": case "thread/resume":
                    tr.Out(Reply($"{{\"thread\":{{\"id\":\"thr_1\"}},\"model\":\"m\",\"sandbox\":{{\"type\":\"{sandboxType}\",\"networkAccess\":{(network ? "true" : "false")}}}}}")); break;
                case "turn/start":
                    tr.Out(Reply("{\"turn\":{\"id\":\"turn_1\",\"status\":\"inProgress\"}}"));
                    foreach (var l in turnLines ?? []) tr.Out(l);
                    break;
                case "turn/interrupt":
                    tr.Out(Reply("{}"));
                    tr.Out("{\"jsonrpc\":\"2.0\",\"method\":\"turn/completed\",\"params\":{\"turn\":{\"id\":\"turn_1\",\"status\":\"interrupted\",\"error\":null}}}");
                    break;
            }
        };
        return t;
    }

    private static string[] Notifications(string fixture) => FakeTransport.Fixture(fixture).Where(l => l.Contains("\"method\"")).ToArray();

    private static async Task<List<AgentEvent>> RunAsync(IAgentSession s, Func<AgentEvent, Task>? on = null, CancellationToken ct = default)
    {
        var list = new List<AgentEvent>();
        await foreach (var e in s.RunTurnAsync("hi", ct)) { list.Add(e); if (on != null) await on(e); }
        return list;
    }

    [Fact]
    public async Task Recorded_chat_maps_to_normalized_events_and_user_mcp_servers_are_disabled()
    {
        var t = Server(turnLines: Notifications("codex_chat.jsonl"));
        await using var s = await CodexSession.CreateAsync(new CodexRpc(t), Opts(), new SecretRedactor(), disableUserMcpServers: true, default);
        Assert.Equal("thr_1", s.ProviderSessionId);
        string start; lock (t.Written) start = t.Written.Single(w => w.Contains("\"thread/start\""));
        var p = JsonNode.Parse(start)!["params"]!;
        Assert.Equal("read-only", p["sandbox"]!.GetValue<string>());
        Assert.Equal("untrusted", p["approvalPolicy"]!.GetValue<string>());
        Assert.False(p["config"]!["mcp_servers.fastsh.enabled"]!.GetValue<bool>());
        Assert.False(p["config"]!["mcp_servers.other.enabled"]!.GetValue<bool>());
        var ev = await RunAsync(s);
        Assert.Equal("pong", string.Concat(ev.OfType<TextDelta>().Select(d => d.Text)));
        Assert.Equal("pong", ev.OfType<MessageCompleted>().Single().Text);
        Assert.Contains(ev, e => e is UsageReported { InputTokens: > 0 });
        var done = Assert.IsType<TurnCompleted>(ev[^1]);
        Assert.Equal(TurnOutcome.Completed, done.Outcome);
        Assert.Equal("pong", done.FinalText);
    }

    [Fact]
    public async Task Command_approval_is_declined_under_a_deny_policy_and_asked_under_ask()
    {
        var lines = FakeTransport.Fixture("codex_write_declined.jsonl");
        var request = lines.Single(l => l.Contains("item/commandExecution/requestApproval"));
        var before = Notifications("codex_write_declined.jsonl").TakeWhile(l => l != request).ToArray();
        var after = Notifications("codex_write_declined.jsonl").SkipWhile(l => l != request).Skip(1).ToArray();

        // Deny: answered immediately with "decline", the user is never asked.
        var t = Server(turnLines: [.. before, request]);
        t.OnWrite += (line, tr) => { if (line.Contains("\"decision\"")) foreach (var l in after) tr.Out(l); };
        await using (var s = await CodexSession.CreateAsync(new CodexRpc(t), Opts(), new SecretRedactor(), true, default))
        {
            var ev = await RunAsync(s);
            Assert.DoesNotContain(ev, e => e is ApprovalRequested);
            Assert.Contains(ev, e => e is ApprovalAutoResolved { Decision: ApprovalDecision.Deny });
            lock (t.Written) { Assert.Contains(t.Written, w => w.Contains("\"decision\":\"decline\"")); Assert.DoesNotContain(t.Written, w => w.Contains("\"decision\":\"accept\"")); }
            Assert.Contains(ev, e => e is ToolCallCompleted { IsError: true });
        }
        // Ask: surfaced, and the user's denial is what gets sent.
        var t2 = Server(sandboxType: "workspaceWrite", turnLines: [.. before, request]);
        t2.OnWrite += (line, tr) => { if (line.Contains("\"decision\"")) foreach (var l in after) tr.Out(l); };
        await using var s2 = await CodexSession.CreateAsync(new CodexRpc(t2), Opts(PermissionPolicy.Writer), new SecretRedactor(), true, default);
        var ev2 = await RunAsync(s2, async e => { if (e is ApprovalRequested a) Assert.True(await s2.RespondToApprovalAsync(a.ProviderRequestId, ApprovalDecision.Deny)); });
        Assert.Contains(ev2, e => e is ApprovalRequested { Category: PermissionCategory.Commands });
        lock (t2.Written) Assert.Contains(t2.Written, w => w.Contains("\"decision\":\"decline\""));
    }

    [Fact]
    public async Task Session_fails_closed_when_codex_reports_a_weaker_sandbox_than_required()
    {
        var ex = await Assert.ThrowsAsync<ProviderException>(() => CodexSession.CreateAsync(new CodexRpc(Server(sandboxType: "dangerFullAccess")), Opts(), new SecretRedactor(), true, default));
        Assert.Equal(ProviderErrorKind.PolicyUnenforceable, ex.Kind);
        var ex2 = await Assert.ThrowsAsync<ProviderException>(() => CodexSession.CreateAsync(new CodexRpc(Server(sandboxType: "workspaceWrite", network: true)), Opts(PermissionPolicy.Writer), new SecretRedactor(), true, default));
        Assert.Equal(ProviderErrorKind.PolicyUnenforceable, ex2.Kind);
        var provider = new CodexProvider(new CodexProviderOptions(), new SecretRedactor(), _ => Server());
        var ex3 = await Assert.ThrowsAsync<ProviderException>(() => provider.StartSessionAsync(Opts(PermissionPolicy.ReadOnly with { Read = PermissionLevel.Deny }), default));
        Assert.Equal(ProviderErrorKind.PolicyUnenforceable, ex3.Kind);
    }

    [Fact]
    public async Task Model_error_and_process_exit_are_visible_failures()
    {
        var t = Server(turnLines:
        [
            "{\"jsonrpc\":\"2.0\",\"method\":\"turn/started\",\"params\":{\"turn\":{\"id\":\"turn_1\"}}}",
            "{\"jsonrpc\":\"2.0\",\"method\":\"error\",\"params\":{\"error\":{\"message\":\"The 'x' model is not supported when using Codex with a ChatGPT account.\",\"codexErrorInfo\":\"modelNotFound\"},\"willRetry\":false}}",
            "{\"jsonrpc\":\"2.0\",\"method\":\"turn/completed\",\"params\":{\"turn\":{\"id\":\"turn_1\",\"status\":\"failed\",\"error\":{\"message\":\"The 'x' model is not supported when using Codex with a ChatGPT account.\",\"codexErrorInfo\":\"modelNotFound\"}}}}",
        ]);
        await using (var s = await CodexSession.CreateAsync(new CodexRpc(t), Opts(), new SecretRedactor(), true, default))
        {
            var ev = await RunAsync(s);
            Assert.Equal(ProviderErrorKind.ModelUnavailable, ev.OfType<ProviderError>().Single().Kind);
            Assert.Equal(TurnOutcome.Failed, Assert.IsType<TurnCompleted>(ev[^1]).Outcome);
        }
        var t2 = Server(turnLines: ["{\"jsonrpc\":\"2.0\",\"method\":\"turn/started\",\"params\":{\"turn\":{\"id\":\"turn_1\"}}}", "garbage line"]);
        await using var s2 = await CodexSession.CreateAsync(new CodexRpc(t2), Opts(), new SecretRedactor(), true, default);
        var ev2 = await RunAsync(s2, e => { if (e is RawDiagnostic { Stream: "malformed" }) t2.Exit(1); return Task.CompletedTask; });
        Assert.Contains(ev2, e => e is ProviderError { Kind: ProviderErrorKind.ProcessExited });
        Assert.Equal(TurnOutcome.Failed, Assert.IsType<TurnCompleted>(ev2[^1]).Outcome);
    }

    [Fact]
    public async Task Interrupt_uses_turn_interrupt_with_the_reported_turn_id()
    {
        var t = Server(turnLines: ["{\"jsonrpc\":\"2.0\",\"method\":\"turn/started\",\"params\":{\"turn\":{\"id\":\"turn_1\"}}}", "{\"jsonrpc\":\"2.0\",\"method\":\"item/agentMessage/delta\",\"params\":{\"itemId\":\"i\",\"delta\":\"x\"}}"]);
        await using var s = await CodexSession.CreateAsync(new CodexRpc(t), Opts(), new SecretRedactor(), true, default);
        var ev = await RunAsync(s, async e => { if (e is TextDelta) await s.InterruptAsync(); });
        Assert.Equal(TurnOutcome.Interrupted, Assert.IsType<TurnCompleted>(ev[^1]).Outcome);
        lock (t.Written) Assert.Contains(t.Written, w => w.Contains("\"turn/interrupt\"") && w.Contains("turn_1") && w.Contains("thr_1"));
    }

    [Fact]
    public void Coordinator_role_is_refused_for_codex_instead_of_pretending()
    {
        var provider = new CodexProvider(new CodexProviderOptions(), new SecretRedactor(), _ => Server());
        var o = Opts(PermissionPolicy.Coordinator) with { OrchestratorMcp = new McpServerRef("orchestrator", "http://127.0.0.1:1/mcp", "tokentokentoken") };
        var ex = Assert.ThrowsAsync<ProviderException>(() => provider.StartSessionAsync(o, default)).Result;
        Assert.Equal(ProviderErrorKind.Unsupported, ex.Kind);
    }

    private const string LimitText = "You’ve hit your usage limit. Upgrade to Pro (https://chatgpt.com/explore/pro), visit https://chatgpt.com/settings/usage to purchase more credits or try again at 10:34 PM.";

    private static List<AgentEvent> MapLines(IEnumerable<string> lines)
    {
        var state = new CodexMapperState();
        return lines.SelectMany(l =>
        {
            var n = JsonDocument.Parse(l).RootElement;
            return CodexEventMapper.Map(n.GetProperty("method").GetString()!, n.GetProperty("params"), state).ToList();
        }).ToList();
    }

    [Fact]
    public void Codex_exhausted_window_is_reported_with_its_reset_time()
    {
        var status = Assert.IsType<UsageLimitStatus>(Assert.Single(MapLines(Notifications("codex_usage_limit.jsonl").Take(1))));
        Assert.Equal("codex", status.Scope);
        Assert.True(status.Reached);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1798320846), status.ResetsAt);
    }

    [Theory]
    [InlineData("\"hasCredits\":true", "\"unlimited\":false")]
    [InlineData("\"hasCredits\":false", "\"unlimited\":true")]
    public void Codex_exhausted_window_with_credits_is_not_reached(string hasCredits, string unlimited)
    {
        var retryAt = DateTime.Now.AddHours(1).ToString("h:mm tt", CultureInfo.InvariantCulture);
        var ev = MapLines(Notifications("codex_usage_limit.jsonl").Select(l => l
            .Replace("\"hasCredits\":false", hasCredits).Replace("\"unlimited\":false", unlimited).Replace("10:34 PM", retryAt)).ToArray());
        var statuses = ev.OfType<UsageLimitStatus>().ToList();
        Assert.Equal((false, null), (statuses[0].Reached, statuses[0].ResetsAt));
        // A later real limit error still counts, with the time from its message.
        Assert.Equal(("", true), (statuses[1].Scope, statuses[1].Reached));
        Assert.NotNull(statuses[1].ResetsAt);
        Assert.Equal(ProviderErrorKind.UsageLimit, Assert.Single(ev.OfType<ProviderError>()).Kind);
    }

    [Fact]
    public void Codex_exhausted_window_without_credits_field_is_reached()
    {
        var line = JsonNode.Parse(Notifications("codex_usage_limit.jsonl")[0])!;
        Assert.True(line["params"]!["rateLimits"]!.AsObject().Remove("credits"));
        Assert.True(Assert.IsType<UsageLimitStatus>(Assert.Single(MapLines([line.ToJsonString()]))).Reached);
    }

    /// <summary>A server that answers one method with an RPC error.</summary>
    private static FakeTransport ServerFailing(string failing, string message)
    {
        var t = Server();
        var answer = t.OnWrite!;
        t.OnWrite = (line, tr) =>
        {
            var m = JsonNode.Parse(line)!;
            if (m["method"]?.GetValue<string>() != failing) { answer(line, tr); return; }
            tr.Out(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = m["id"]!.GetValue<long>(), error = new { code = -32000, message } }));
        };
        return t;
    }

    private static string LimitMessage => Notifications("codex_usage_limit.jsonl")
        .Select(l => JsonNode.Parse(l)!["params"]!["error"]?["message"]?.GetValue<string>()).First(m => m != null)!;

    [Theory]
    [InlineData(true, ProviderErrorKind.UsageLimit)]
    [InlineData(false, ProviderErrorKind.Protocol)]
    public async Task Codex_rpc_error_is_a_usage_limit_only_with_the_limit_message(bool limit, ProviderErrorKind kind)
    {
        var message = limit ? LimitMessage : "internal error";
        await using var rpc = new CodexRpc(ServerFailing("turn/start", message));
        var ex = await Assert.ThrowsAsync<ProviderException>(() => rpc.RequestAsync("turn/start", new JsonObject(), TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        Assert.Equal(kind, ex.Kind);

        await using var s = await CodexSession.CreateAsync(new CodexRpc(ServerFailing("turn/start", message)), Opts(), new SecretRedactor(), disableUserMcpServers: false, default);
        Assert.Equal(kind, Assert.Single((await RunAsync(s)).OfType<ProviderError>()).Kind);

        var start = await Assert.ThrowsAsync<ProviderException>(() => CodexSession.CreateAsync(new CodexRpc(ServerFailing("thread/start", message)), Opts(), new SecretRedactor(), disableUserMcpServers: false, default));
        Assert.Equal(kind, start.Kind);
    }

    [Fact]
    public void Codex_bucket_without_windows_reports_nothing() =>
        Assert.Empty(MapLines(Notifications("codex_usage_limit.jsonl").Skip(1).Take(1)).OfType<UsageLimitStatus>());

    [Fact]
    public void Codex_window_below_100_percent_reports_not_reached()
    {
        var line = Notifications("codex_chat.jsonl").Single(l => l.Contains("account/rateLimits/updated"));
        var status = Assert.IsType<UsageLimitStatus>(Assert.Single(MapLines([line])));
        Assert.Equal("codex", status.Scope);
        Assert.False(status.Reached);
        Assert.Null(status.ResetsAt);
    }

    [Fact]
    public void Codex_usage_limit_error_is_classified_and_fails_the_turn()
    {
        var ev = MapLines(Notifications("codex_usage_limit.jsonl"));
        Assert.Equal(ProviderErrorKind.UsageLimit, Assert.Single(ev.OfType<ProviderError>()).Kind);
        Assert.Equal("codex", Assert.Single(ev.OfType<UsageLimitStatus>()).Scope);
        Assert.Equal(TurnOutcome.Failed, Assert.IsType<TurnCompleted>(ev[^1]).Outcome);
    }

    [Theory]
    [InlineData(2)] // error notification followed by the failed turn
    [InlineData(3)] // failed turn without a preceding error notification
    public void Codex_usage_limit_error_without_window_data_reports_status_from_text(int skip)
    {
        // The mapper reads the real clock; a retry time that has just passed would give no reset time.
        var retryAt = DateTime.Now.AddHours(1).ToString("h:mm tt", CultureInfo.InvariantCulture);
        var ev = MapLines(Notifications("codex_usage_limit.jsonl").Skip(skip).Select(l => l.Replace("10:34 PM", retryAt)));
        var status = Assert.IsType<UsageLimitStatus>(ev[0]);
        Assert.Equal("", status.Scope);
        Assert.True(status.Reached);
        Assert.NotNull(status.ResetsAt);
        Assert.Equal(ProviderErrorKind.UsageLimit, Assert.IsType<ProviderError>(ev[1]).Kind);
        Assert.Single(ev.OfType<UsageLimitStatus>());
    }

    [Theory]
    [InlineData("Rate limit reached, retrying", false)]
    [InlineData("The model is overloaded", false)]
    [InlineData("You've hit your usage limit. Try again at 9:05 AM.", true)]
    public void Codex_only_the_usage_limit_text_classifies_as_limit(string msg, bool limit) =>
        Assert.Equal(limit, CodexEventMapper.ClassifyError("", msg) == ProviderErrorKind.UsageLimit);

    [Fact]
    public void Codex_error_info_alone_classifies_as_usage_limit() =>
        Assert.Equal(ProviderErrorKind.UsageLimit, CodexEventMapper.ClassifyError("\"usageLimitExceeded\"", "Turn failed."));

    [Fact]
    public void Codex_retrying_error_is_never_a_usage_limit()
    {
        var ev = MapLines([JsonSerializer.Serialize(new { method = "error", @params = new { error = new { message = LimitText }, willRetry = true } })]);
        Assert.Equal(ProviderErrorKind.Other, Assert.IsType<ProviderError>(Assert.Single(ev)).Kind);
    }

    [Fact]
    public void ParseRetryTime_gives_the_next_occurrence_of_the_local_time()
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("test", TimeSpan.FromHours(1), "test", "test");
        DateTimeOffset At(int day, int hour, int minute) => new(2026, 12, day, hour, minute, 0, TimeSpan.FromHours(1));
        Assert.Equal(At(26, 22, 34), CodexEventMapper.ParseRetryTime(LimitText, At(26, 22, 4), zone));
        Assert.Equal(At(27, 22, 34), CodexEventMapper.ParseRetryTime(LimitText, At(26, 23, 0), zone));
        Assert.Null(CodexEventMapper.ParseRetryTime("try again later", At(26, 22, 4), zone));
        Assert.Null(CodexEventMapper.ParseRetryTime("try again at Dec 28th, 2026 10:34 PM.", At(26, 22, 4), zone));
    }

    [Theory]
    [InlineData("10:34 PM", "2026-12-26T22:34:03+01:00", null)]
    [InlineData("10:34 PM", "2026-12-26T22:38:59+01:00", null)]
    [InlineData("10:34 PM", "2026-12-26T22:40:00+01:00", "2026-12-27T22:34:00+01:00")]
    [InlineData("11:59 PM", "2026-12-27T00:01:00+01:00", null)]
    public void ParseRetryTime_gives_nothing_for_a_time_that_has_just_passed(string time, string now, string? expected)
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("test", TimeSpan.FromHours(1), "test", "test");
        var parsed = CodexEventMapper.ParseRetryTime($"try again at {time}.", DateTimeOffset.Parse(now, CultureInfo.InvariantCulture), zone);
        Assert.Equal(expected == null ? null : DateTimeOffset.Parse(expected, CultureInfo.InvariantCulture), parsed);
    }
}

public class JsonSchemaLiteTests
{
    [Fact]
    public void Numeric_bounds_declared_as_integers_are_enforced_without_throwing()
    {
        // Tool schemas are built in code with int literals; the bounds must not depend on the node's CLR type.
        var schema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["n"] = new JsonObject { ["type"] = "integer", ["minimum"] = 0, ["maximum"] = 3600 },
                ["s"] = new JsonObject { ["type"] = "string", ["minLength"] = 2L, ["maxLength"] = 4.0 },
            },
        };
        static JsonElement J(string s) => JsonDocument.Parse(s).RootElement;
        Assert.Empty(AgentWorkspace.Mcp.JsonSchemaLite.Validate(schema, J("{\"n\":30,\"s\":\"abc\"}")));
        Assert.Single(AgentWorkspace.Mcp.JsonSchemaLite.Validate(schema, J("{\"n\":-1}")));
        Assert.Single(AgentWorkspace.Mcp.JsonSchemaLite.Validate(schema, J("{\"n\":4000}")));
        Assert.Single(AgentWorkspace.Mcp.JsonSchemaLite.Validate(schema, J("{\"s\":\"abcde\"}")));
    }
}
