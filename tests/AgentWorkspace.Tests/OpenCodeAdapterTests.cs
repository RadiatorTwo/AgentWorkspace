using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentWorkspace.Core.Permissions;
using AgentWorkspace.Core.Providers;
using AgentWorkspace.Infrastructure;
using AgentWorkspace.Providers.OpenCode;
using AgentWorkspace.Tests.Support;

namespace AgentWorkspace.Tests;

/// <summary>OpenCode adapter tests against messages recorded from OpenCode 2.6.7 and scripted transports.</summary>
public class OpenCodeAdapterTests
{
    private static JsonElement J(string s) => JsonDocument.Parse(s).RootElement;

    private static List<AgentEvent> MapUpdates(IEnumerable<string> lines, OpenCodeMapperState s) =>
        lines.SelectMany(l => OpenCodeEventMapper.MapUpdate(J(l).GetProperty("params").GetProperty("update"), s).ToList()).ToList();

    private static string Chunk(string messageId, string text) =>
        $"{{\"params\":{{\"update\":{{\"sessionUpdate\":\"agent_message_chunk\",\"messageId\":\"{messageId}\",\"content\":{{\"type\":\"text\",\"text\":\"{text}\"}}}}}}}}";

    private static List<AgentEvent> Stop(string reason, OpenCodeMapperState s) =>
        OpenCodeEventMapper.MapPromptResult(J($"{{\"stopReason\":\"{reason}\",\"usage\":{{\"inputTokens\":0,\"outputTokens\":0,\"totalTokens\":0}},\"_meta\":{{}}}}"), s).ToList();

    [Fact]
    public void Chat_fixture_maps_to_text_and_usage()
    {
        var s = new OpenCodeMapperState();
        var delta = Assert.IsType<TextDelta>(Assert.Single(MapUpdates(FakeTransport.Fixture("opencode_chat.jsonl"), s)));
        Assert.Equal(("msg_1", "hello from fake"), (delta.MessageId, delta.Text));

        var ev = OpenCodeEventMapper.MapPromptResult(J("""{"stopReason":"end_turn","usage":{"inputTokens":11,"outputTokens":3,"totalTokens":14}}"""), s).ToList();
        Assert.Equal(3, ev.Count);
        var message = Assert.IsType<MessageCompleted>(ev[0]);
        Assert.Equal(("msg_1", "hello from fake"), (message.MessageId, message.Text));
        var usage = Assert.IsType<UsageReported>(ev[1]);
        Assert.Equal((11, 3, 0, 0m), (usage.InputTokens, usage.OutputTokens, usage.CachedInputTokens, usage.CostUsd));
        Assert.Contains("\"totalTokens\":14", usage.RawJson);
        var done = Assert.IsType<TurnCompleted>(ev[2]);
        Assert.Equal((TurnOutcome.Completed, "hello from fake", null), (done.Outcome, done.FinalText, done.Error));
    }

    [Fact]
    public void Cached_tokens_are_reported()
    {
        var ev = OpenCodeEventMapper.MapPromptResult(J("""{"stopReason":"end_turn","usage":{"inputTokens":100,"outputTokens":45,"totalTokens":168,"cachedReadTokens":23}}"""), new OpenCodeMapperState());
        var usage = Assert.Single(ev.OfType<UsageReported>());
        Assert.Equal((100, 45, 23), (usage.InputTokens, usage.OutputTokens, usage.CachedInputTokens));
    }

    [Fact]
    public void Each_message_is_completed_once_and_the_last_one_is_the_final_text()
    {
        var s = new OpenCodeMapperState();
        MapUpdates([Chunk("m1", "on"), Chunk("m1", "e"), Chunk("m2", "tw"), Chunk("m2", "o")], s);
        var ev = Stop("end_turn", s);
        Assert.Equal([("m1", "one"), ("m2", "two")], ev.OfType<MessageCompleted>().Select(m => (m.MessageId, m.Text)));
        Assert.Equal("two", Assert.IsType<TurnCompleted>(ev[^1]).FinalText);
        // The next turn starts without the previous turn's text.
        var next = Stop("end_turn", s);
        Assert.Empty(next.OfType<MessageCompleted>());
        Assert.Equal("", Assert.IsType<TurnCompleted>(next[^1]).FinalText);
    }

    private static decimal? TurnCost(string? total, OpenCodeMapperState s)
    {
        if (total != null) MapUpdates([Cost(total)], s);
        return Stop("end_turn", s).OfType<UsageReported>().Single().CostUsd;
    }

    private static string Cost(string total) => $"{{\"params\":{{\"update\":{{\"sessionUpdate\":\"usage_update\",\"cost\":{{\"amount\":{total},\"currency\":\"USD\"}}}}}}}}";

    [Fact]
    public void Cost_is_the_difference_between_the_session_totals_of_two_turns()
    {
        var s = new OpenCodeMapperState();
        Assert.Equal(0.010m, TurnCost("0.010", s));
        Assert.Equal(0.015m, TurnCost("0.025", s));
        // A total below the previous one gives no usable cost.
        Assert.Null(TurnCost("0.020", s));
    }

    [Fact]
    public void Resumed_session_has_no_cost_for_its_first_turn_only()
    {
        var s = new OpenCodeMapperState { CostBaseline = null };
        Assert.Null(TurnCost("0.040", s));
        Assert.Equal(0.005m, TurnCost("0.045", s));
    }

    [Fact]
    public void Turn_without_a_usage_update_has_no_cost_and_keeps_the_baseline()
    {
        var s = new OpenCodeMapperState();
        TurnCost("0.010", s);
        Assert.Null(TurnCost(null, s));
        Assert.Equal(0.010m, s.CostBaseline);
    }

    [Fact]
    public void Cost_of_a_failed_turn_is_not_added_to_the_next_one()
    {
        var s = new OpenCodeMapperState();
        MapUpdates([Cost("0.010")], s);
        _ = OpenCodeEventMapper.MapPromptError(new AcpError(-32603, "m", "", 500, null), s, DateTimeOffset.UtcNow).ToList();
        Assert.Equal(0.015m, TurnCost("0.025", s));
    }

    [Fact]
    public void Tool_fixture_maps_to_one_start_one_completion_and_a_file_operation()
    {
        var lines = FakeTransport.Fixture("opencode_tool.jsonl");
        // OpenCode was seen to repeat the in_progress update of a call.
        var ev = MapUpdates([lines[0], lines[1], lines[1], lines[2]], new OpenCodeMapperState());
        Assert.Equal(3, ev.Count);
        var start = Assert.IsType<ToolCallStarted>(ev[0]);
        Assert.Equal(("call_1", "write"), (start.CallId, start.ToolName));
        Assert.Contains("probe.txt", start.InputJson);
        var end = Assert.IsType<ToolCallCompleted>(ev[1]);
        Assert.Equal(("call_1", "write", "Created file successfully: probe.txt", false), (end.CallId, end.ToolName, end.Output, end.IsError));
        var file = Assert.IsType<FileOperationObserved>(ev[2]);
        Assert.Equal((@"C:\work\probe.txt", "edit"), (file.Path, file.Operation));
    }

    [Fact]
    public void Failed_tool_call_without_progress_is_started_then_failed_and_reports_no_file_operation()
    {
        var lines = FakeTransport.Fixture("opencode_tool.jsonl");
        var ev = MapUpdates([lines[0], lines[2].Replace("\"status\":\"completed\"", "\"status\":\"failed\"")], new OpenCodeMapperState());
        Assert.Equal(2, ev.Count);
        Assert.Equal("write", Assert.IsType<ToolCallStarted>(ev[0]).ToolName);
        Assert.True(Assert.IsType<ToolCallCompleted>(ev[1]).IsError);
    }

    [Fact]
    public void The_chunks_of_a_thought_are_reported_as_one_summary_and_other_updates_are_ignored()
    {
        static string Thought(string text) => $"{{\"params\":{{\"update\":{{\"sessionUpdate\":\"agent_thought_chunk\",\"messageId\":\"m\",\"content\":{{\"type\":\"text\",\"text\":\"{text}\"}}}}}}}}";
        const string notice = """{"params":{"update":{"sessionUpdate":"session_info_update","title":"hello from fake"}}}""";
        var s = new OpenCodeMapperState();
        // A notice in the middle of a thought does not split it, and nothing is reported before the thought is over.
        Assert.Empty(MapUpdates([Thought("Read the"), Thought(""), notice, Thought(" file"), Thought(". Ensure")], s));
        var ev = MapUpdates([Chunk("m", "done")], s);
        Assert.Equal("Read the file. Ensure", Assert.IsType<ReasoningSummary>(ev[0]).Text);
        Assert.IsType<TextDelta>(ev[1]);
        Assert.Equal(2, ev.Count);

        // A thought that is still open when the turn ends is reported before the turn's end; one of blanks only is not reported at all.
        MapUpdates([Thought("last"), Thought(" one")], s);
        ev = Stop("end_turn", s);
        Assert.Equal("last one", Assert.IsType<ReasoningSummary>(ev[0]).Text);
        Assert.IsType<TurnCompleted>(ev[^1]);
        MapUpdates([Thought(" "), Thought("\\n")], s);
        Assert.DoesNotContain(Stop("end_turn", s), e => e is ReasoningSummary);
    }

    [Theory]
    [InlineData(-32003, "provider.quota", 429, 120000L, ProviderErrorKind.UsageLimit)]
    [InlineData(-32603, "", 429, null, ProviderErrorKind.UsageLimit)]
    [InlineData(-32603, "provider.transport", null, null, ProviderErrorKind.Unreachable)]
    [InlineData(-32000, "", null, null, ProviderErrorKind.AuthenticationRequired)]
    [InlineData(-32603, "", 401, null, ProviderErrorKind.AuthenticationRequired)]
    [InlineData(-32603, "", 403, null, ProviderErrorKind.AuthenticationRequired)]
    [InlineData(-32603, "", 404, null, ProviderErrorKind.ModelUnavailable)]
    [InlineData(-32603, "provider.model_not_found", null, null, ProviderErrorKind.ModelUnavailable)]
    [InlineData(-32603, "", 500, null, ProviderErrorKind.Other)]
    public void Error_classification(int code, string name, int? status, long? retry, ProviderErrorKind kind) =>
        Assert.Equal(kind, OpenCodeEventMapper.Classify(new AcpError(code, "m", name, status, retry)));

    [Fact]
    public void Quota_error_reports_the_reset_time()
    {
        var now = new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);
        var ev = OpenCodeEventMapper.MapPromptError(new AcpError(-32003, "quota exceeded", "provider.quota", 429, 120000), new OpenCodeMapperState(), now).ToList();
        Assert.Equal(3, ev.Count);
        var limit = Assert.IsType<UsageLimitStatus>(ev[0]);
        Assert.Equal(("", true, now.AddMinutes(2)), (limit.Scope, limit.Reached, limit.ResetsAt));
        var error = Assert.IsType<ProviderError>(ev[1]);
        Assert.Equal((ProviderErrorKind.UsageLimit, "quota exceeded"), (error.Kind, error.Message));
        var done = Assert.IsType<TurnCompleted>(ev[2]);
        Assert.Equal((TurnOutcome.Failed, "quota exceeded"), (done.Outcome, done.Error));
    }

    [Fact]
    public void Quota_error_without_a_retry_time_has_no_reset_time_and_other_errors_report_no_limit()
    {
        static List<AgentEvent> Map(AcpError e) => OpenCodeEventMapper.MapPromptError(e, new OpenCodeMapperState(), DateTimeOffset.UtcNow).ToList();
        Assert.Null(Map(new(-32003, "m", "provider.quota", 429, 0)).OfType<UsageLimitStatus>().Single().ResetsAt);
        Assert.Null(Map(new(-32003, "m", "provider.quota", 429, null)).OfType<UsageLimitStatus>().Single().ResetsAt);
        Assert.Empty(Map(new(-32603, "m", "provider.transport", null, null)).OfType<UsageLimitStatus>());
    }

    [Fact]
    public void Cancelled_turn_outcomes()
    {
        TurnCompleted Done(string reason, OpenCodeMapperState s) => Assert.IsType<TurnCompleted>(Stop(reason, s)[^1]);
        Assert.Equal(TurnOutcome.Interrupted, Done("cancelled", new() { InterruptRequested = true }).Outcome);

        var s = new OpenCodeMapperState { RejectedSummary = "git status" };
        var rejected = Done("cancelled", s);
        Assert.Equal((TurnOutcome.Failed, "OpenCode ended the turn after a rejected request: git status"), (rejected.Outcome, rejected.Error));
        // The rejection belongs to that turn only.
        Assert.Equal("OpenCode stopped: cancelled", Done("cancelled", s).Error);

        var other = Done("max_tokens", new());
        Assert.Equal((TurnOutcome.Failed, "OpenCode stopped: max_tokens"), (other.Outcome, other.Error));
    }

    [Fact]
    public async Task Rpc_keeps_error_data_and_fails_pending_requests_on_exit()
    {
        var ct = TestContext.Current.CancellationToken;
        var t = new FakeTransport();
        t.OnWrite = (line, tr) =>
        {
            if (J(line).GetProperty("id").GetInt64() == 1)
                tr.Out("""{"jsonrpc":"2.0","id":1,"error":{"code":-32003,"message":"quota exceeded","data":{"service":"session","errorName":"provider.quota","status":429,"retryAfterMs":120000}}}""");
        };
        await using var rpc = new AcpRpc(t);
        var error = await Assert.ThrowsAsync<AcpRpcException>(() => rpc.RequestAsync("session/prompt", null, null, ct));
        Assert.Equal(new AcpError(-32003, "quota exceeded", "provider.quota", 429, 120000), error.Error);

        var pending = rpc.RequestAsync("session/prompt", null, null, ct);
        Assert.False(pending.IsCompleted);
        t.Err("fatal: boom");
        t.Exit(1);
        var exit = await Assert.ThrowsAsync<ProviderException>(() => pending.WaitAsync(TimeSpan.FromSeconds(10), ct));
        Assert.Equal(ProviderErrorKind.ProcessExited, exit.Kind);
        Assert.Contains("boom", exit.Message);
        // A request after the exit fails instead of waiting forever.
        Assert.Equal(ProviderErrorKind.ProcessExited, (await Assert.ThrowsAsync<ProviderException>(() => rpc.RequestAsync("x", null, null, ct))).Kind);
    }

    [Theory]
    [InlineData("""{"code":-32000,"message":"Authentication required","data":{}}""", -32000, "Authentication required")]
    [InlineData("""{"code":-32603,"message":"Internal error"}""", -32603, "Internal error")]
    [InlineData("\"broken\"", 0, "\"broken\"")]
    // An unpaired surrogate cannot be read as text.
    [InlineData("""{"code":-32603,"message":"bad \ud800"}""", -32603, """{"code":-32603,"message":"bad \ud800"}""")]
    [InlineData("""{"code":-32603,"message":"bad data","data":{"errorName":"\udc00","status":"x"}}""", -32603, "bad data")]
    [InlineData("""{"code":-32603,"message":"bad name","mess\ud800":1}""", -32603, """{"code":-32603,"message":"bad name","mess\ud800":1}""")]
    public async Task Rpc_error_without_data_still_ends_the_request(string error, int code, string message)
    {
        var t = new FakeTransport { OnWrite = (_, tr) => tr.Out($"{{\"jsonrpc\":\"2.0\",\"id\":1,\"error\":{error}}}") };
        await using var rpc = new AcpRpc(t);
        var ex = await Assert.ThrowsAsync<AcpRpcException>(() => rpc.RequestAsync("session/prompt", null, null, TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        Assert.Equal(new AcpError(code, message, "", null, null), ex.Error);
    }

    [Fact]
    public async Task Rpc_notification_is_written_with_params_and_without_an_id()
    {
        var t = new FakeTransport();
        await using var rpc = new AcpRpc(t);
        await rpc.NotifyAsync("session/cancel", new JsonObject { ["sessionId"] = "ses_test" });
        Assert.Equal("""{"jsonrpc":"2.0","method":"session/cancel","params":{"sessionId":"ses_test"}}""", Assert.Single(t.Written));
    }

    [Fact]
    public async Task Rpc_request_with_a_timeout_reports_the_timeout()
    {
        await using var rpc = new AcpRpc(new FakeTransport());
        var ex = await Assert.ThrowsAsync<ProviderException>(() => rpc.RequestAsync("initialize", null, TimeSpan.FromMilliseconds(50), TestContext.Current.CancellationToken));
        Assert.Equal(ProviderErrorKind.Timeout, ex.Kind);
    }

    // ---- Session and provider ----

    private const string Key = "sekret-123";
    private static readonly string Dir = TestHost.NewDir("opencode-fake");
    private static readonly OpenCodeEndpoint Endpoint = new("custom_m", "M", "http://localhost:1/v1", Key, []);
    private static readonly string[] AllModels = ["custom_m/fake-coder", "custom_m/org/model", "custom_m/qwen3.5:9b-32k", "ollama/gemma4:26b", "opencode/big-pickle"];
    private static readonly string PermissionRequest = FakeTransport.Fixture("opencode_permission.jsonl")[0];

    private static SessionOptions Opts(PermissionPolicy? p = null) => new() { LocalSessionId = "local-1", WorkingDirectory = Dir, Permissions = p ?? PermissionPolicy.Writer };

    /// <summary>Scripted <c>opencode acp</c>. It keeps the config options like the real one and answers every prompt through <see cref="OnPrompt"/>.</summary>
    private sealed class FakeOpenCode
    {
        public FakeTransport Transport { get; } = new();
        public string[] Models { get; set; } = AllModels;
        /// <summary>Models that only appear in an update after session/new was answered, as those of an endpoint can.</summary>
        public string[]? LateModels { get; init; }
        public string[] Modes { get; init; } = ["build", "plan"];
        public string Mode { get; set; } = "build";
        public string Model { get; set; } = "ollama/gemma4:26b";
        public string Effort { get; set; } = "default";
        /// <summary>Gets the raw id of the prompt request. The default ends the turn at once.</summary>
        public Action<string, FakeOpenCode> OnPrompt { get; set; } = (id, o) => o.Result(id, """{"stopReason":"end_turn"}""");
        /// <summary>Gets every answer the adapter gives to a request of ours: raw id and result.</summary>
        public Action<string, JsonNode, FakeOpenCode>? OnAnswer { get; set; }
        public Action<FakeOpenCode>? OnCancel { get; set; }
        public string? FailNewSession { get; init; }
        /// <summary>The answer to <c>initialize</c>.</summary>
        public string Initialized { get; init; } = """{"protocolVersion":1,"agentInfo":{"name":"OpenCode","version":"2.6.7"}}""";
        /// <summary>Answers a model change without applying it.</summary>
        public bool IgnoreModel { get; init; }
        /// <summary>Runs after a config option was set and answered; gets its id.</summary>
        public Action<string, FakeOpenCode>? AfterOption { get; init; }
        public string PromptId { get; private set; } = "";

        public FakeOpenCode() => Transport.OnWrite = (line, _) =>
        {
            var m = JsonNode.Parse(line)!;
            var id = m["id"]?.ToJsonString();
            switch (m["method"]?.GetValue<string>())
            {
                case null: if (m["result"] is { } answer) OnAnswer?.Invoke(id!, answer, this); break;
                case "initialize": Result(id!, Initialized); break;
                case "session/new":
                    if (FailNewSession != null) Error(id!, FailNewSession); else Result(id!, "{\"sessionId\":\"ses_test\"," + Options()[1..]);
                    if (LateModels != null) { Models = LateModels; UpdateOptions(); }
                    break;
                case "session/resume": Result(id!, Options()); break;
                case "session/delete": Error(id!, """{"code":-32601,"message":"not supported"}"""); break;
                case "session/set_config_option":
                    var value = m["params"]!["value"]!.GetValue<string>();
                    switch (m["params"]!["configId"]!.GetValue<string>()) { case "mode": Mode = value; break; case "model": if (!IgnoreModel) Model = value; break; case "effort": Effort = value; break; }
                    Result(id!, Options());
                    AfterOption?.Invoke(m["params"]!["configId"]!.GetValue<string>(), this);
                    break;
                case "session/prompt": PromptId = id!; OnPrompt(id!, this); break;
                case "session/cancel": OnCancel?.Invoke(this); break;
            }
        };

        public void Result(string id, string result) => Transport.Out($"{{\"jsonrpc\":\"2.0\",\"id\":{id},\"result\":{result}}}");
        public void Error(string id, string error) => Transport.Out($"{{\"jsonrpc\":\"2.0\",\"id\":{id},\"error\":{error}}}");

        public void Update(string update) => Transport.Out($"{{\"jsonrpc\":\"2.0\",\"method\":\"session/update\",\"params\":{{\"sessionId\":\"ses_test\",\"update\":{update}}}}}");
        public void UpdateOptions() => Update("{\"sessionUpdate\":\"config_option_update\"," + Options()[1..]);

        private string Options()
        {
            static JsonNode Select(string id, string current, IEnumerable<JsonNode?> options) => new JsonObject { ["id"] = id, ["type"] = "select", ["currentValue"] = current, ["options"] = new JsonArray([.. options]) };
            static JsonNode Value(string v) => new JsonObject { ["value"] = v, ["name"] = "Name of " + v };
            // One model stands alone and the rest are grouped: both forms occur.
            return new JsonObject
            {
                ["configOptions"] = new JsonArray(
                    Select("model", Model, [.. Models.Take(1).Select(Value), new JsonObject { ["group"] = "g", ["options"] = new JsonArray([.. Models.Skip(1).Select(Value)]) }]),
                    Select("effort", Effort, new[] { "low", "high", "default" }.Select(Value)),
                    Select("mode", Mode, Modes.Select(Value))),
            }.ToJsonString();
        }

        public List<JsonNode> Sent(string method)
        {
            lock (Transport.Written) return [.. Transport.Written.Select(l => JsonNode.Parse(l)!).Where(m => m["method"]?.GetValue<string>() == method).Select(m => m["params"]!)];
        }

        /// <summary>Config options set by the adapter, as "id=value".</summary>
        public List<string> SetOptions() => [.. Sent("session/set_config_option").Select(p => $"{p["configId"]}={p["value"]}")];

        public List<string> Answers()
        {
            lock (Transport.Written)
                return [.. Transport.Written.Select(l => JsonNode.Parse(l)!).Where(m => m["result"] != null).Select(m => m["result"]!["outcome"]!).Select(o => (o["optionId"] ?? o["outcome"])!.GetValue<string>())];
        }
    }

    // "dotnet" stands in for the executable: it is on the PATH of every machine that runs these tests, and the transport is fake.
    private static OpenCodeProvider Provider(FakeOpenCode server, OpenCodeEndpoint? endpoint = null, Func<IReadOnlyCollection<string>>? customIds = null,
        SecretRedactor? redactor = null, Action<ProcessHostOptions>? onStart = null, string? configDirectory = null, TimeSpan? modelWait = null, TimeSpan? cancelGrace = null, TimeSpan? endpointTimeout = null) =>
        new(new OpenCodeProviderOptions { ExecutablePath = "dotnet", ConfigDirectory = configDirectory ?? Dir, ModelWait = modelWait ?? TimeSpan.FromMilliseconds(50), CancelGrace = cancelGrace ?? TimeSpan.FromSeconds(15), EndpointTimeout = endpointTimeout ?? TimeSpan.FromSeconds(30) }, redactor ?? new SecretRedactor(), endpoint, customIds, o => { onStart?.Invoke(o); return server.Transport; });

    private static async Task<List<AgentEvent>> RunAsync(IAgentSession s, Func<AgentEvent, Task>? on = null, string prompt = "hi")
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(30));
        var list = new List<AgentEvent>();
        await foreach (var e in s.RunTurnAsync(prompt, cts.Token)) { list.Add(e); if (on != null) await on(e); }
        return list;
    }

    private static string Request(int id, Action<JsonNode>? change = null)
    {
        var m = JsonNode.Parse(PermissionRequest)!;
        m["id"] = id;
        change?.Invoke(m["params"]!);
        return m.ToJsonString();
    }

    [Fact]
    public async Task Custom_provider_lists_only_its_models_without_the_prefix()
    {
        var ct = TestContext.Current.CancellationToken;
        var custom = new FakeOpenCode { Model = "custom_m/org/model" };
        var starts = 0;
        var provider = Provider(custom, Endpoint, onStart: _ => starts++);
        Assert.Equal(("custom_m", "M"), (provider.Id, provider.DisplayName));
        var models = await provider.ListModelsAsync(ct);
        Assert.Equal(["fake-coder", "org/model", "qwen3.5:9b-32k"], models.Select(m => m.Id));
        Assert.Equal("org/model", Assert.Single(models, m => m.IsDefault).Id);
        Assert.Equal("Name of custom_m/fake-coder", models[0].DisplayName);
        Assert.Equal(["low", "high"], models[0].SupportedEfforts);
        Assert.Equal("ses_test", Assert.Single(custom.Sent("session/delete"))["sessionId"]!.GetValue<string>());
        Assert.Empty(custom.Sent("session/prompt"));
        await provider.ListModelsAsync(ct);
        Assert.Equal(1, starts);

        var builtIn = Provider(new FakeOpenCode(), customIds: () => ["custom_m"]);
        Assert.Equal(("opencode", "OpenCode"), (builtIn.Id, builtIn.DisplayName));
        Assert.Equal(["ollama/gemma4:26b", "opencode/big-pickle"], (await builtIn.ListModelsAsync(ct)).Select(m => m.Id));
    }

    [Fact]
    public async Task Status_reports_the_models_or_why_there_are_none()
    {
        var ct = TestContext.Current.CancellationToken;
        var ok = await Provider(new FakeOpenCode(), Endpoint).GetStatusAsync(ct);
        Assert.Equal((true, true, "3 models", null), (ok.ExecutableFound, ok.Authenticated, ok.AuthDescription, ok.Error));
        Assert.NotEmpty(ok.Version!);

        var none = await Provider(new FakeOpenCode { Models = ["ollama/x"] }, Endpoint).GetStatusAsync(ct);
        Assert.Equal((false, "No models from http://localhost:1/v1. Check the URL and the API key."), (none.Authenticated, none.Error));

        var failed = await Provider(new FakeOpenCode { FailNewSession = $"{{\"code\":-32603,\"message\":\"bad key {Key}\"}}" }, Endpoint).GetStatusAsync(ct);
        Assert.Contains("bad key", failed.Error);
        Assert.DoesNotContain(Key, failed.Error);

        var missing = await new OpenCodeProvider(new OpenCodeProviderOptions { ExecutablePath = "no-such-opencode", ConfigDirectory = Dir }, new SecretRedactor()).GetStatusAsync(ct);
        Assert.False(missing.ExecutableFound);
    }

    [Fact]
    public async Task Start_passes_the_key_only_in_the_environment()
    {
        var server = new FakeOpenCode();
        var redactor = new SecretRedactor();
        var configs = TestHost.NewDir("opencode-configs");
        ProcessHostOptions? started = null;
        string? atStart = null;
        var provider = Provider(server, Endpoint, redactor: redactor, configDirectory: configs, onStart: o => { started = o; atStart = redactor.Redact("x " + Key); });
        string file;
        await using (var s = await provider.StartSessionAsync(Opts() with { Model = "fake-coder" }, TestContext.Current.CancellationToken))
        {
            await RunAsync(s);
            Assert.Equal(["acp"], started!.Arguments);
            Assert.Equal(Dir, started.WorkingDirectory);
            Assert.Equal(Key, started.Environment["AGENTWORKSPACE_KEY_CUSTOM_M"]);
            file = started.Environment["OPENCODE_CONFIG"]!;
            Assert.Equal(configs, Path.GetDirectoryName(file));
            Assert.StartsWith("local-1", Path.GetFileName(file));
            var config = await File.ReadAllTextAsync(file, TestContext.Current.CancellationToken);
            Assert.DoesNotContain(Key, config);
            Assert.Contains("\"ask\"", config);
            Assert.DoesNotContain(server.Transport.Written, l => l.Contains(Key));
            Assert.DoesNotContain(Key, atStart);
            Assert.False(started.Environment.ContainsKey("XDG_CONFIG_HOME"));
            Assert.False(started.Environment.ContainsKey("OPENCODE_CONFIG_DIR"));
        }
        Assert.False(File.Exists(file));
    }

    [Fact]
    public async Task Start_turns_the_projects_own_configuration_off()
    {
        // OpenCode applies it after the generated file, so it could replace the rules of the session.
        ProcessHostOptions? started = null;
        await using var s = await Provider(new FakeOpenCode(), Endpoint, onStart: o => started = o).StartSessionAsync(Opts() with { Model = "fake-coder" }, TestContext.Current.CancellationToken);
        Assert.Equal("1", started!.Environment["OPENCODE_CONFIG_PROJECT_DISABLE"]);
        Assert.Equal("1", started.Environment["OPENCODE_DISABLE_PROJECT_CONFIG"]);
    }

    [Fact]
    public async Task Start_removes_inherited_configuration_that_would_override_the_generated_one()
    {
        ProcessHostOptions? started = null;
        await using var s = await Provider(new FakeOpenCode(), onStart: o => started = o).StartSessionAsync(Opts(), TestContext.Current.CancellationToken);
        // Null removes the variable from what the child inherits.
        Assert.True(started!.Environment.TryGetValue("OPENCODE_CONFIG_CONTENT", out var value));
        Assert.Null(value);
    }

    [Fact]
    public async Task Processes_of_the_same_session_do_not_share_a_config_file()
    {
        // A closing session and its restart overlap; so can two starts.
        var ct = TestContext.Current.CancellationToken;
        var configs = TestHost.NewDir("opencode-configs");
        var files = new List<string>();
        Task<IAgentSession> StartAsync(FakeOpenCode server) =>
            Provider(server, configDirectory: configs, onStart: o => files.Add(o.Environment["OPENCODE_CONFIG"]!)).StartSessionAsync(Opts(), ct);
        var first = await StartAsync(new FakeOpenCode());
        await using var second = await StartAsync(new FakeOpenCode());
        Assert.NotEqual(files[0], files[1]);
        await first.DisposeAsync();
        Assert.Equal([files[1]], Directory.GetFiles(configs));
    }

    [Fact]
    public async Task Session_does_not_start_without_its_config_file()
    {
        // OpenCode goes on without the file and then runs tools without asking.
        var server = new FakeOpenCode();
        var ex = await Assert.ThrowsAsync<ProviderException>(() => Provider(server, onStart: o => File.Delete(o.Environment["OPENCODE_CONFIG"]!)).StartSessionAsync(Opts(), TestContext.Current.CancellationToken));
        Assert.Equal(ProviderErrorKind.PolicyUnenforceable, ex.Kind);
        Assert.Contains("configuration file", ex.Message);
        Assert.True(server.Transport.HasExited);
    }

    [Fact]
    public async Task Session_whose_config_file_disappears_runs_no_further_turn()
    {
        // OpenCode watches the file and drops the rules with it.
        var file = "";
        var server = new FakeOpenCode();
        await using var s = await Provider(server, onStart: o => file = o.Environment["OPENCODE_CONFIG"]!).StartSessionAsync(Opts(), TestContext.Current.CancellationToken);
        Assert.Equal(TurnOutcome.Completed, Assert.IsType<TurnCompleted>((await RunAsync(s))[^1]).Outcome);
        File.Delete(file);
        for (var turn = 0; turn < 2; turn++)
        {
            var ev = await RunAsync(s);
            Assert.Equal([typeof(ProviderError), typeof(TurnCompleted)], ev.Select(e => e.GetType()));
            Assert.Equal(ProviderErrorKind.PolicyUnenforceable, ((ProviderError)ev[0]).Kind);
            Assert.Contains("configuration file", ((ProviderError)ev[0]).Message);
        }
        Assert.Single(server.Sent("session/prompt"));
        Assert.True(SpinWait.SpinUntil(() => server.Transport.Killed, TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task Failed_start_leaves_the_config_file_of_a_running_process_alone()
    {
        var ct = TestContext.Current.CancellationToken;
        var configs = TestHost.NewDir("opencode-configs");
        string? file = null;
        await using var running = await Provider(new FakeOpenCode(), configDirectory: configs, onStart: o => file = o.Environment["OPENCODE_CONFIG"]).StartSessionAsync(Opts(), ct);
        var failing = new FakeOpenCode { FailNewSession = """{"code":-32000,"message":"Authentication required"}""" };
        await Assert.ThrowsAsync<ProviderException>(() => Provider(failing, configDirectory: configs).StartSessionAsync(Opts(), ct));
        Assert.Equal([file!], Directory.GetFiles(configs));
    }

    [Fact]
    public async Task Failed_start_and_model_listing_leave_no_config_file()
    {
        var configs = TestHost.NewDir("opencode-configs");
        await Provider(new FakeOpenCode(), Endpoint, configDirectory: configs).ListModelsAsync(TestContext.Current.CancellationToken);
        var server = new FakeOpenCode { FailNewSession = """{"code":-32000,"message":"Authentication required"}""" };
        var ex = await Assert.ThrowsAsync<ProviderException>(() => Provider(server, Endpoint, configDirectory: configs).StartSessionAsync(Opts(), TestContext.Current.CancellationToken));
        Assert.Equal(ProviderErrorKind.AuthenticationRequired, ex.Kind);
        Assert.True(server.Transport.HasExited);
        Assert.Empty(Directory.GetFiles(configs));
    }

    [Fact]
    public async Task Start_selects_the_prefixed_model_and_rejects_an_unknown_one()
    {
        var ct = TestContext.Current.CancellationToken;
        var server = new FakeOpenCode();
        await using (await Provider(server, Endpoint).StartSessionAsync(Opts() with { Model = "org/model", Effort = "high" }, ct))
            Assert.Equal(["model=custom_m/org/model", "effort=high"], server.SetOptions());

        var builtIn = new FakeOpenCode();
        await using (await Provider(builtIn).StartSessionAsync(Opts() with { Model = "opencode/big-pickle" }, ct))
            Assert.Equal(["model=opencode/big-pickle"], builtIn.SetOptions());

        var ex = await Assert.ThrowsAsync<ProviderException>(() => Provider(new FakeOpenCode(), Endpoint).StartSessionAsync(Opts() with { Model = "nope" }, ct));
        Assert.Equal(ProviderErrorKind.ModelUnavailable, ex.Kind);
    }

    [Fact]
    public async Task Custom_endpoint_never_runs_on_a_model_of_another_provider()
    {
        var ct = TestContext.Current.CancellationToken;
        // OpenCode's current model and the first ones in its list belong to other providers.
        var server = new FakeOpenCode { Models = ["ollama/gemma4:26b", "opencode/big-pickle", "custom_m/org/model", "custom_m/fake-coder"] };
        await using (await Provider(server, Endpoint).StartSessionAsync(Opts(), ct)) Assert.Equal(["model=custom_m/org/model"], server.SetOptions());

        using var empty = new ModelsEndpoint(200);
        var none = await Assert.ThrowsAsync<ProviderException>(() => Provider(new FakeOpenCode { Models = ["ollama/gemma4:26b", "custom_m2/x"] }, empty.Endpoint).StartSessionAsync(Opts(), ct));
        Assert.Equal((ProviderErrorKind.ModelUnavailable, $"No models from {empty.Endpoint.BaseUrl}. Check the URL and the API key."), (none.Kind, none.Message));

        var ignored = await Assert.ThrowsAsync<ProviderException>(() => Provider(new FakeOpenCode { IgnoreModel = true }, Endpoint).StartSessionAsync(Opts() with { Model = "fake-coder" }, ct));
        Assert.Equal(ProviderErrorKind.ModelUnavailable, ignored.Kind);

        // The built-in provider keeps the model OpenCode has chosen.
        var builtIn = new FakeOpenCode();
        await using (await Provider(builtIn).StartSessionAsync(Opts(), ct)) Assert.Empty(builtIn.SetOptions());
    }

    /// <summary>An endpoint on localhost that answers every request with one status. Keeps what was asked.</summary>
    private sealed class ModelsEndpoint : IDisposable
    {
        private readonly HttpListener _listener = new();
        public OpenCodeEndpoint Endpoint { get; }
        /// <summary>Method, path and Authorization header of each request.</summary>
        public List<string> Requests { get; } = [];

        public ModelsEndpoint(int status, string key = Key)
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start(); var port = ((IPEndPoint)probe.LocalEndpoint).Port; probe.Stop();
            Endpoint = new("custom_m", "M", $"http://127.0.0.1:{port}/v1", key, []);
            _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            _listener.Start();
            _ = Task.Run(async () =>
            {
                while (true)
                {
                    HttpListenerContext c;
                    try { c = await _listener.GetContextAsync(); } catch (Exception) { return; } // stopped
                    lock (Requests) Requests.Add($"{c.Request.HttpMethod} {c.Request.Url!.AbsolutePath} {c.Request.Headers["Authorization"] ?? "none"}");
                    c.Response.StatusCode = status;
                    if (status is >= 300 and < 400) c.Response.RedirectLocation = Endpoint.BaseUrl + "/elsewhere";
                    c.Response.Close();
                }
            });
        }

        public void Dispose() => _listener.Abort();
    }

    private static async Task<ProviderException> StartWithoutModelsAsync(OpenCodeEndpoint endpoint, string model = "", TimeSpan? timeout = null)
    {
        var server = new FakeOpenCode { Models = ["ollama/gemma4:26b"] };
        var ex = await Assert.ThrowsAsync<ProviderException>(() => Provider(server, endpoint, endpointTimeout: timeout).StartSessionAsync(Opts() with { Model = model }, TestContext.Current.CancellationToken));
        Assert.True(server.Transport.HasExited);
        Assert.DoesNotContain(Key, ex.ToString());
        Assert.Contains(endpoint.BaseUrl, ex.Message);
        return ex;
    }

    [Theory]
    [InlineData(401, ProviderErrorKind.AuthenticationRequired)]
    [InlineData(403, ProviderErrorKind.AuthenticationRequired)]
    [InlineData(200, ProviderErrorKind.ModelUnavailable)]
    [InlineData(302, ProviderErrorKind.ModelUnavailable)]
    [InlineData(404, ProviderErrorKind.ModelUnavailable)]
    [InlineData(500, ProviderErrorKind.ModelUnavailable)]
    public async Task Endpoint_without_models_is_asked_once_for_the_reason(int status, ProviderErrorKind kind)
    {
        foreach (var model in new[] { "", "fake-coder" })
        {
            using var server = new ModelsEndpoint(status);
            var ex = await StartWithoutModelsAsync(server.Endpoint, model);
            Assert.Equal(kind, ex.Kind);
            if (kind == ProviderErrorKind.ModelUnavailable && model.Length > 0) Assert.Contains("'custom_m/fake-coder'", ex.Message);
            Assert.Equal(["GET /v1/models Bearer " + Key], server.Requests);
        }
    }

    [Fact]
    public async Task Endpoint_that_is_down_or_does_not_answer_is_unreachable()
    {
        var stopped = new ModelsEndpoint(200);
        stopped.Dispose();
        foreach (var model in new[] { "", "fake-coder" }) Assert.Equal(ProviderErrorKind.Unreachable, (await StartWithoutModelsAsync(stopped.Endpoint, model)).Kind);

        // Takes the connection and never answers.
        using var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        var endpoint = Endpoint with { BaseUrl = $"http://127.0.0.1:{((IPEndPoint)silent.LocalEndpoint).Port}/v1" };
        Assert.Equal(ProviderErrorKind.Unreachable, (await StartWithoutModelsAsync(endpoint, timeout: TimeSpan.FromMilliseconds(300))).Kind);
    }

    [Fact]
    public async Task Endpoint_check_sends_no_header_without_a_key_and_nothing_for_a_key_that_fits_no_header()
    {
        using var open = new ModelsEndpoint(200, key: "");
        Assert.Equal(ProviderErrorKind.ModelUnavailable, (await StartWithoutModelsAsync(open.Endpoint)).Kind);
        Assert.Equal(["GET /v1/models none"], open.Requests);

        // Not "unreachable": a restart would not change it.
        using var server = new ModelsEndpoint(200, key: "sekret\u2013123");
        Assert.Equal(ProviderErrorKind.ModelUnavailable, (await StartWithoutModelsAsync(server.Endpoint)).Kind);
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task Cancelling_the_start_cancels_the_endpoint_check()
    {
        using var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        var endpoint = Endpoint with { BaseUrl = $"http://127.0.0.1:{((IPEndPoint)silent.LocalEndpoint).Port}/v1" };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Provider(new FakeOpenCode { Models = [] }, endpoint).StartSessionAsync(Opts(), cts.Token));
    }

    [Theory]
    [InlineData("""{"protocolVersion":1}""", "no version")]
    [InlineData("""{"agentInfo":{"version":7}}""", "no version")]
    [InlineData("""{"agentInfo":{"version":"2.6\ud800"}}""", "no version")]
    [InlineData("""{"agentInfo":{"version":"local"}}""", "'local'")]
    [InlineData("""{"agentInfo":{"version":"1.99.99"}}""", "'1.99.99'")]
    [InlineData("""{"agentInfo":{"version":"2.6.6"}}""", "'2.6.6'")]
    [InlineData("""{"agentInfo":{"version":"2.6.7-beta.1"}}""", "'2.6.7-beta.1'")]
    public async Task OpenCode_older_than_the_checked_version_is_refused(string initialized, string named)
    {
        var ct = TestContext.Current.CancellationToken;
        foreach (var resume in new[] { null, "ses_old" })
        {
            var server = new FakeOpenCode { Initialized = initialized };
            var ex = await Assert.ThrowsAsync<ProviderException>(() => Provider(server).StartSessionAsync(Opts() with { ResumeProviderSessionId = resume }, ct));
            Assert.Equal(ProviderErrorKind.PolicyUnenforceable, ex.Kind);
            Assert.Contains(named, ex.Message); Assert.Contains("2.6.7", ex.Message);
            Assert.Single(server.Transport.Written);
        }
        var status = await Provider(new FakeOpenCode { Initialized = initialized }).GetStatusAsync(ct);
        Assert.Contains(named, status.Error);
        Assert.NotEmpty(status.Version!);
        Assert.NotEqual(true, status.Authenticated);
    }

    [Theory]
    [InlineData("2.6.7")]
    [InlineData("v2.6.7")]
    [InlineData("2.6.7+build.5")]
    [InlineData("2.6.8")]
    [InlineData("2.7.0-beta.1")]
    [InlineData("3.0.0")]
    public async Task OpenCode_from_the_checked_version_on_is_accepted(string version)
    {
        var server = new FakeOpenCode { Initialized = $$$"""{"agentInfo":{"version":"{{{version}}}"}}""" };
        await using var s = await Provider(server).StartSessionAsync(Opts(), TestContext.Current.CancellationToken);
        Assert.Equal(TurnOutcome.Completed, Assert.IsType<TurnCompleted>((await RunAsync(s))[^1]).Outcome);
    }

    [Fact]
    public async Task Start_switches_to_the_build_agent_or_fails()
    {
        var ct = TestContext.Current.CancellationToken;
        var server = new FakeOpenCode { Mode = "plan" };
        await using (await Provider(server).StartSessionAsync(Opts(), ct)) Assert.Equal(["mode=build"], server.SetOptions());

        var resumed = new FakeOpenCode { Mode = "plan" };
        await using (await Provider(resumed).StartSessionAsync(Opts() with { ResumeProviderSessionId = "ses_old" }, ct)) Assert.Equal(["mode=build"], resumed.SetOptions());

        var ex = await Assert.ThrowsAsync<ProviderException>(() => Provider(new FakeOpenCode { Mode = "plan", Modes = ["plan", "mine"] }).StartSessionAsync(Opts(), ct));
        Assert.Equal(ProviderErrorKind.PolicyUnenforceable, ex.Kind);
    }

    [Fact]
    public async Task Models_that_appear_after_the_session_has_started_are_awaited()
    {
        var ct = TestContext.Current.CancellationToken;
        FakeOpenCode Late() => new() { Models = ["ollama/gemma4:26b"], LateModels = AllModels };
        var wait = TimeSpan.FromSeconds(30);
        foreach (var model in new[] { "", "fake-coder" })
        {
            var server = Late();
            await using (await Provider(server, Endpoint, modelWait: wait).StartSessionAsync(Opts() with { Model = model }, ct)) Assert.Equal(["model=custom_m/fake-coder"], server.SetOptions());
        }
        Assert.Equal(3, (await Provider(Late(), Endpoint, modelWait: wait).ListModelsAsync(ct)).Count);

        // The models are there but not the wanted one: nothing to wait for.
        var wrong = Provider(new FakeOpenCode(), Endpoint, modelWait: Timeout.InfiniteTimeSpan).StartSessionAsync(Opts() with { Model = "nope" }, ct);
        Assert.Equal(ProviderErrorKind.ModelUnavailable, (await Assert.ThrowsAsync<ProviderException>(() => wrong.WaitAsync(wait, ct))).Kind);

        // A process that dies meanwhile is not waited for.
        var dying = new FakeOpenCode { Models = [] };
        var start = Provider(dying, Endpoint, modelWait: Timeout.InfiniteTimeSpan).StartSessionAsync(Opts(), ct);
        dying.Transport.Exit(1);
        Assert.Equal(ProviderErrorKind.ProcessExited, (await Assert.ThrowsAsync<ProviderException>(() => start.WaitAsync(wait, ct))).Kind);
    }

    [Theory]
    [InlineData("/x hello", true)]
    [InlineData(" \t\r\n/x hello", true)]
    [InlineData("\uFEFF/x hello", true)]
    [InlineData("see /x", false)]
    [InlineData("", false)]
    public async Task Prompt_that_opencode_would_run_as_a_command_is_sent_as_text(string prompt, bool prefixed)
    {
        var server = new FakeOpenCode();
        await using var s = await Provider(server).StartSessionAsync(Opts(), TestContext.Current.CancellationToken);
        await RunAsync(s, prompt: prompt);
        Assert.Equal(prefixed ? "Message:\n" + prompt : prompt, Assert.Single(server.Sent("session/prompt"))["prompt"]![0]!["text"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Leaving_the_build_agent_ends_the_session(bool interrupted)
    {
        var server = new FakeOpenCode { OnPrompt = (_, o) => o.Transport.Out(Request(0)) };
        await using var s = await Provider(server).StartSessionAsync(Opts(), TestContext.Current.CancellationToken);
        var ev = await RunAsync(s, async e =>
        {
            if (e is not ApprovalRequested) return;
            if (interrupted) await s.InterruptAsync();
            server.Mode = "plan";
            server.UpdateOptions();
        });
        Assert.Equal(ProviderErrorKind.PolicyUnenforceable, Assert.Single(ev.OfType<ProviderError>()).Kind);
        var done = Assert.IsType<TurnCompleted>(ev[^1]);
        Assert.Equal(TurnOutcome.Failed, done.Outcome);
        Assert.Contains("'plan'", done.Error);
        Assert.Equal(interrupted ? "cancelled" : "reject", server.Answers()[0]);
        Assert.True(SpinWait.SpinUntil(() => server.Transport.Killed, TimeSpan.FromSeconds(10)));

        // The next turn names the same reason and sends nothing.
        var next = await RunAsync(s);
        Assert.Equal([typeof(ProviderError), typeof(TurnCompleted)], next.Select(e => e.GetType()));
        Assert.Equal(ProviderErrorKind.PolicyUnenforceable, ((ProviderError)next[0]).Kind);
        Assert.Single(server.Sent("session/prompt"));
    }

    [Fact]
    public async Task Leaving_the_build_agent_while_the_session_starts_is_noticed()
    {
        var ct = TestContext.Current.CancellationToken;
        // Repeated because the update can also arrive just after the start, which then succeeds and leaves it to the turn.
        for (var i = 0; i < 50; i++)
        {
            var server = new FakeOpenCode { AfterOption = (id, o) => { if (id == "model") { o.Mode = "plan"; o.UpdateOptions(); } } };
            ProviderErrorKind? kind;
            try
            {
                await using var s = await Provider(server, Endpoint).StartSessionAsync(Opts(), ct);
                kind = (await RunAsync(s)).OfType<ProviderError>().FirstOrDefault()?.Kind;
            }
            catch (ProviderException ex) { kind = ex.Kind; }
            Assert.Equal(ProviderErrorKind.PolicyUnenforceable, kind);
        }
    }

    [Fact]
    public async Task Update_from_before_the_switch_to_the_build_agent_does_not_count()
    {
        // The update with the models still names the agent the session was created with.
        var server = new FakeOpenCode { Mode = "plan", Models = ["ollama/gemma4:26b"], LateModels = AllModels };
        await using var s = await Provider(server, Endpoint, modelWait: TimeSpan.FromSeconds(30)).StartSessionAsync(Opts(), TestContext.Current.CancellationToken);
        Assert.Equal(["mode=build", "model=custom_m/fake-coder"], server.SetOptions());
        Assert.Equal(TurnOutcome.Completed, Assert.IsType<TurnCompleted>((await RunAsync(s))[^1]).Outcome);
    }

    [Theory]
    [InlineData("""[{"id":"mode","currentValue":"pl\ud800"}]""")]
    [InlineData("""[{"id":"mod\ud800","currentValue":"x"},{"id":"mode","currentValue":"plan"}]""")]
    public async Task Agent_that_cannot_be_read_ends_the_session(string configOptions)
    {
        var server = new FakeOpenCode { OnPrompt = (id, o) => { o.Update("{\"sessionUpdate\":\"config_option_update\",\"configOptions\":" + configOptions + "}"); o.Result(id, """{"stopReason":"end_turn"}"""); } };
        await using var s = await Provider(server).StartSessionAsync(Opts(), TestContext.Current.CancellationToken);
        var ev = await RunAsync(s);
        Assert.Equal(ProviderErrorKind.PolicyUnenforceable, Assert.Single(ev.OfType<ProviderError>()).Kind);
        Assert.Equal(TurnOutcome.Failed, Assert.IsType<TurnCompleted>(ev[^1]).Outcome);
        Assert.True(SpinWait.SpinUntil(() => server.Transport.Killed, TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task Requests_after_leaving_the_build_agent_are_rejected()
    {
        // The user allowed this kind of request for the whole session; the switch overrides that.
        var server = new FakeOpenCode { OnPrompt = (_, o) => o.Transport.Out(Request(0)) };
        server.Transport.SurvivesKill = true;
        server.OnAnswer = (id, _, o) => { if (id == "0") { o.Mode = "plan"; o.UpdateOptions(); o.Transport.Out(Request(1)); } };
        await using var s = await Provider(server).StartSessionAsync(Opts(), TestContext.Current.CancellationToken);
        await RunAsync(s, async e => { if (e is ApprovalRequested a) await s.RespondToApprovalAsync(a.ProviderRequestId, ApprovalDecision.AllowAlways); });
        Assert.True(SpinWait.SpinUntil(() => server.Answers().Count == 2, TimeSpan.FromSeconds(10)));
        Assert.Equal(["once", "reject"], server.Answers());
    }

    [Fact]
    public async Task Update_that_keeps_the_build_agent_changes_nothing()
    {
        var server = new FakeOpenCode { OnPrompt = (id, o) => { o.UpdateOptions(); o.Result(id, """{"stopReason":"end_turn"}"""); } };
        await using var s = await Provider(server).StartSessionAsync(Opts(), TestContext.Current.CancellationToken);
        Assert.Equal(TurnOutcome.Completed, Assert.IsType<TurnCompleted>((await RunAsync(s))[^1]).Outcome);
        Assert.False(server.Transport.Killed);
    }

    private static string Retry(int status, string more = "") =>
        $"{{\"sessionUpdate\":\"session_info_update\",\"_meta\":{{\"opencode/retry\":{{\"attempt\":2,\"error\":{{\"type\":\"provider.rate-limit\",\"message\":\"Too many requests {Key}\",\"status\":{status}{more}}}}}}}}}";

    [Theory]
    [InlineData(",\"retryAfterMs\":120000", 120)]
    [InlineData("", null)]
    public async Task Rate_limit_that_opencode_would_wait_out_ends_the_turn_as_a_usage_limit(string retryAfter, int? seconds)
    {
        var server = new FakeOpenCode
        {
            OnPrompt = (_, o) => { o.Update(Retry(429, retryAfter)); o.Update(Retry(429, retryAfter)); },
            OnCancel = o => o.Result(o.PromptId, """{"stopReason":"cancelled"}"""),
        };
        await using var s = await Provider(server, Endpoint).StartSessionAsync(Opts(), TestContext.Current.CancellationToken);
        var ev = (await RunAsync(s)).Where(e => e is not RawDiagnostic).ToList();
        Assert.Equal([typeof(UsageLimitStatus), typeof(ProviderError), typeof(TurnCompleted)], ev.Select(e => e.GetType()));
        var limit = (UsageLimitStatus)ev[0];
        Assert.True(limit.Reached);
        if (seconds == null) Assert.Null(limit.ResetsAt);
        else Assert.InRange((limit.ResetsAt!.Value - DateTimeOffset.UtcNow).TotalSeconds, seconds.Value - 20, seconds.Value);
        Assert.Equal((ProviderErrorKind.UsageLimit, "Too many requests [REDACTED]"), (((ProviderError)ev[1]).Kind, ((ProviderError)ev[1]).Message));
        Assert.Equal(TurnOutcome.Failed, ((TurnCompleted)ev[2]).Outcome);
        Assert.DoesNotContain(ev, e => e.ToString()!.Contains(Key));
        Assert.Single(server.Sent("session/cancel"));

        // The limit belongs to that turn only.
        server.OnPrompt = (id, o) => o.Result(id, """{"stopReason":"end_turn"}""");
        Assert.Equal(TurnOutcome.Completed, Assert.IsType<TurnCompleted>((await RunAsync(s))[^1]).Outcome);
    }

    [Fact]
    public async Task Rate_limit_ends_the_turn_even_if_opencode_does_not_answer_the_cancel()
    {
        var server = new FakeOpenCode { OnPrompt = (_, o) => o.Update(Retry(429, ",\"retryAfterMs\":120000")) };
        await using var s = await Provider(server, Endpoint, cancelGrace: TimeSpan.FromMilliseconds(100)).StartSessionAsync(Opts(), TestContext.Current.CancellationToken);
        var ev = (await RunAsync(s)).Where(e => e is not RawDiagnostic).ToList();
        Assert.Equal([typeof(UsageLimitStatus), typeof(ProviderError), typeof(TurnCompleted)], ev.Select(e => e.GetType()));
        Assert.InRange((((UsageLimitStatus)ev[0]).ResetsAt!.Value - DateTimeOffset.UtcNow).TotalSeconds, 100, 120);
        Assert.Equal(ProviderErrorKind.UsageLimit, ((ProviderError)ev[1]).Kind);
        Assert.Equal(TurnOutcome.Failed, ((TurnCompleted)ev[2]).Outcome);
        Assert.Single(server.Sent("session/cancel"));
        Assert.True(SpinWait.SpinUntil(() => server.Transport.Killed, TimeSpan.FromSeconds(10)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Reset_time_counts_from_the_notice_and_not_from_the_end_of_the_turn(bool answersTheCancel)
    {
        var wait = TimeSpan.FromSeconds(3);
        DateTimeOffset notice = default;
        var server = new FakeOpenCode { OnPrompt = (_, o) => { notice = DateTimeOffset.UtcNow; o.Update(Retry(429, ",\"retryAfterMs\":120000")); } };
        if (answersTheCancel) server.OnCancel = o => _ = Task.Delay(wait).ContinueWith(_ => o.Result(o.PromptId, """{"stopReason":"cancelled"}"""), TaskScheduler.Default);
        await using var s = await Provider(server, Endpoint, cancelGrace: answersTheCancel ? TimeSpan.FromSeconds(15) : wait).StartSessionAsync(Opts(), TestContext.Current.CancellationToken);
        var limit = Assert.Single((await RunAsync(s)).OfType<UsageLimitStatus>());
        Assert.InRange((limit.ResetsAt!.Value - notice).TotalSeconds, 120, 122);
    }

    [Fact]
    public async Task Other_retries_are_left_to_opencode_and_an_interrupt_stays_one()
    {
        var server = new FakeOpenCode { OnPrompt = (id, o) => { o.Update(Retry(503)); o.Result(id, """{"stopReason":"end_turn"}"""); } };
        await using var s = await Provider(server).StartSessionAsync(Opts(), TestContext.Current.CancellationToken);
        Assert.Equal(TurnOutcome.Completed, Assert.IsType<TurnCompleted>((await RunAsync(s))[^1]).Outcome);
        Assert.Empty(server.Sent("session/cancel"));

        // The user interrupted before the limit was reported.
        server.OnPrompt = (_, o) => o.Transport.Out(Request(0));
        server.OnCancel = o => { o.Update(Retry(429)); o.Result(o.PromptId, """{"stopReason":"cancelled"}"""); };
        var ev = await RunAsync(s, async e => { if (e is ApprovalRequested) await s.InterruptAsync(); });
        Assert.Equal(TurnOutcome.Interrupted, Assert.IsType<TurnCompleted>(ev[^1]).Outcome);
        Assert.Single(server.Sent("session/cancel"));
    }

    [Fact]
    public async Task Orchestrator_server_is_attached_only_when_delegation_is_not_denied()
    {
        var ct = TestContext.Current.CancellationToken;
        var mcp = new McpServerRef("orchestrator", "http://127.0.0.1:5/mcp", "token-abcdef");
        var redactor = new SecretRedactor();
        var server = new FakeOpenCode();
        await using (await Provider(server, redactor: redactor).StartSessionAsync(Opts(PermissionPolicy.Coordinator) with { OrchestratorMcp = mcp, AdditionalDirectories = [Path.GetTempPath()] }, ct))
        {
            var p = Assert.Single(server.Sent("session/new"));
            Assert.Equal(Dir, p["cwd"]!.GetValue<string>());
            Assert.Equal(Path.GetTempPath(), Assert.Single(p["additionalDirectories"]!.AsArray())!.GetValue<string>());
            Assert.Equal("""{"type":"http","name":"orchestrator","url":"http://127.0.0.1:5/mcp","headers":[{"name":"Authorization","value":"Bearer token-abcdef"}]}""", Assert.Single(p["mcpServers"]!.AsArray())!.ToJsonString());
            Assert.DoesNotContain("token-abcdef", redactor.Redact("x token-abcdef"));
        }
        var denied = new FakeOpenCode();
        await using (await Provider(denied).StartSessionAsync(Opts() with { OrchestratorMcp = mcp }, ct)) Assert.Empty(Assert.Single(denied.Sent("session/new"))["mcpServers"]!.AsArray());
    }

    [Fact]
    public async Task Role_prompt_is_sent_once_as_assistant_context()
    {
        var ct = TestContext.Current.CancellationToken;
        var server = new FakeOpenCode();
        await using (var s = await Provider(server).StartSessionAsync(Opts() with { RolePrompt = "be brief" }, ct))
        {
            await RunAsync(s, prompt: "one");
            await RunAsync(s, prompt: "two");
        }
        var prompts = server.Sent("session/prompt");
        Assert.Equal("""[{"type":"text","text":"be brief","annotations":{"audience":["assistant"]}},{"type":"text","text":"one"}]""", prompts[0]["prompt"]!.ToJsonString());
        Assert.Equal("""[{"type":"text","text":"two"}]""", prompts[1]["prompt"]!.ToJsonString());

        var resumed = new FakeOpenCode();
        await using var r = await Provider(resumed).StartSessionAsync(Opts() with { RolePrompt = "be brief", ResumeProviderSessionId = "ses_old" }, ct);
        Assert.Equal("ses_old", r.ProviderSessionId);
        await RunAsync(r, prompt: "three");
        Assert.Equal("ses_old", Assert.Single(resumed.Sent("session/resume"))["sessionId"]!.GetValue<string>());
        Assert.Empty(resumed.Sent("session/new"));
        var only = Assert.Single(resumed.Sent("session/prompt"));
        Assert.Equal("ses_old", only["sessionId"]!.GetValue<string>());
        Assert.Equal("""[{"type":"text","text":"three"}]""", only["prompt"]!.ToJsonString());
    }

    [Fact]
    public async Task Role_prompt_does_not_turn_a_slash_prompt_into_a_command()
    {
        var server = new FakeOpenCode();
        await using var s = await Provider(server).StartSessionAsync(Opts() with { RolePrompt = "be brief" }, TestContext.Current.CancellationToken);
        await RunAsync(s, prompt: "/x hello");
        // OpenCode leaves blocks for the assistant out when it looks for a command, so the text block has to be safe by itself.
        Assert.Equal("""[{"type":"text","text":"be brief","annotations":{"audience":["assistant"]}},{"type":"text","text":"Message:\n/x hello"}]""",
            Assert.Single(server.Sent("session/prompt"))["prompt"]!.ToJsonString());
    }

    [Fact]
    public async Task Turn_reports_updates_before_the_result_and_redacts_the_key()
    {
        var server = new FakeOpenCode
        {
            OnPrompt = (id, o) =>
            {
                o.Transport.Out("{\"jsonrpc\":\"2.0\",\"method\":\"session/update\"," + Chunk("m1", "the key is " + Key)[1..]);
                o.Transport.Out("""{"jsonrpc":"2.0","method":"session/update","params":{"update":{"sessionUpdate":"tool_call_update","toolCallId":"c","name":"shell","kind":"execute","status":"completed","rawInput":{"command":"echo KEY"},"content":[{"content":{"type":"text","text":"KEY"}}]}}}""".Replace("KEY", Key));
                o.Result(id, """{"stopReason":"end_turn","usage":{"inputTokens":1,"outputTokens":1}}""");
            },
        };
        await using var s = await Provider(server, Endpoint).StartSessionAsync(Opts(), TestContext.Current.CancellationToken);
        var ev = await RunAsync(s);
        Assert.Equal([typeof(TextDelta), typeof(ToolCallStarted), typeof(ToolCallCompleted), typeof(MessageCompleted), typeof(UsageReported), typeof(TurnCompleted)], ev.Select(e => e.GetType()));
        Assert.Equal((TurnOutcome.Completed, "the key is [REDACTED]"), (((TurnCompleted)ev[^1]).Outcome, ((TurnCompleted)ev[^1]).FinalText));
        Assert.DoesNotContain(ev, e => e.ToString()!.Contains(Key));
    }

    [Fact]
    public async Task Permission_request_follows_the_policy()
    {
        var ct = TestContext.Current.CancellationToken;
        var server = new FakeOpenCode
        {
            OnPrompt = (_, o) => o.Transport.Out(Request(0)),
            OnAnswer = (id, _, o) => { if (id == "0") o.Transport.Out(Request(1)); else o.Result(o.PromptId, """{"stopReason":"end_turn"}"""); },
        };
        await using (var s = await Provider(server).StartSessionAsync(Opts(), ct))
        {
            var ev = await RunAsync(s, async e => { if (e is ApprovalRequested a) Assert.True(await s.RespondToApprovalAsync(a.ProviderRequestId, ApprovalDecision.AllowAlways)); });
            var asked = Assert.Single(ev.OfType<ApprovalRequested>());
            Assert.Equal((PermissionCategory.Commands, "shell", "git status"), (asked.Category, asked.ToolName, asked.Summary));
            Assert.Equal(["once", "once"], server.Answers());
            lock (server.Transport.Written) Assert.DoesNotContain(server.Transport.Written, l => l.Contains("\"optionId\":\"always\""));
            Assert.Equal(ApprovalDecision.Allow, Assert.Single(ev.OfType<ApprovalAutoResolved>()).Decision);
            Assert.False(await s.RespondToApprovalAsync(asked.ProviderRequestId, ApprovalDecision.Allow));
        }

        var readOnly = new FakeOpenCode { OnPrompt = (_, o) => o.Transport.Out(Request(0)), OnAnswer = (_, _, o) => o.Result(o.PromptId, """{"stopReason":"cancelled"}""") };
        await using var r = await Provider(readOnly).StartSessionAsync(Opts(PermissionPolicy.ReadOnly), ct);
        var denied = await RunAsync(r);
        Assert.Equal(["reject"], readOnly.Answers());
        Assert.Empty(denied.OfType<ApprovalRequested>());
        Assert.Equal(ApprovalDecision.Deny, Assert.Single(denied.OfType<ApprovalAutoResolved>()).Decision);
        var done = Assert.IsType<TurnCompleted>(denied[^1]);
        Assert.Equal(TurnOutcome.Failed, done.Outcome);
        Assert.Contains("git status", done.Error);
    }

    [Theory]
    [InlineData(ApprovalDecision.Allow, "once")]
    [InlineData(ApprovalDecision.Deny, "reject")]
    [InlineData(ApprovalDecision.Cancelled, "cancelled")]
    public async Task User_answer_is_passed_on(ApprovalDecision decision, string answer)
    {
        var server = new FakeOpenCode { OnPrompt = (_, o) => o.Transport.Out(Request(0)), OnAnswer = (_, _, o) => o.Result(o.PromptId, """{"stopReason":"cancelled"}""") };
        await using var s = await Provider(server).StartSessionAsync(Opts(), TestContext.Current.CancellationToken);
        var ev = await RunAsync(s, async e => { if (e is ApprovalRequested a) await s.RespondToApprovalAsync(a.ProviderRequestId, decision); });
        Assert.Equal([answer], server.Answers());
        Assert.Equal(decision == ApprovalDecision.Deny, ((TurnCompleted)ev[^1]).Error!.EndsWith("rejected request: git status"));
    }

    [Fact]
    public async Task Always_answer_covers_requests_that_already_wait_and_later_ones()
    {
        var server = new FakeOpenCode
        {
            // Two requests wait at the same time and a third one follows.
            OnPrompt = (_, o) => { o.Transport.Out(Request(0)); o.Transport.Out(Request(1)); },
            OnAnswer = (id, _, o) => { if (id == "1") o.Transport.Out(Request(2)); if (id == "2") o.Result(o.PromptId, """{"stopReason":"end_turn"}"""); },
        };
        await using var s = await Provider(server).StartSessionAsync(Opts(), TestContext.Current.CancellationToken);
        var ev = await RunAsync(s, async e => { if (e is ApprovalRequested { ProviderRequestId: "1" }) Assert.True(await s.RespondToApprovalAsync("0", ApprovalDecision.AllowAlways)); });
        Assert.Equal(["once", "once", "once"], server.Answers());
        Assert.Equal(["1", "2"], ev.OfType<ApprovalAutoResolved>().Select(a => a.ProviderRequestId));
    }

    private static JsonNode FileCall(string tool, string kind, string input, params string[] locations) => new JsonObject
    {
        ["toolCallId"] = "c", ["name"] = tool, ["title"] = "some title", ["kind"] = kind, ["rawInput"] = JsonNode.Parse(input), ["locations"] = new JsonArray([.. locations.Select(l => (JsonNode)new JsonObject { ["path"] = l })]),
    };

    [Theory]
    [InlineData("write", "edit", "{}", "a.txt", "once")]
    [InlineData("write", "edit", """{"path":"sub/a.txt"}""", null, "once")]
    [InlineData("write", "edit", "{}", null, "reject")] // no path at all
    [InlineData("write", "edit", """{"path":"../a.txt"}""", "a.txt", "reject")] // every path counts, not only the location
    [InlineData("write", "edit", """{"filePath":"../a.txt"}""", "a.txt", "reject")]
    [InlineData("write", "edit", "{}", "file:///C:/elsewhere/a.txt", "reject")]
    [InlineData("write", "edit", "{}", "file:", "reject")]
    [InlineData(null, "edit", "{}", "a.txt", "reject")] // no tool name
    [InlineData("othermcp_write", "edit", "{}", "a.txt", "reject")]
    public async Task File_requests_are_judged_by_all_their_paths(string? tool, string kind, string input, string? location, string answer)
    {
        var server = new FakeOpenCode
        {
            OnPrompt = (_, o) => o.Transport.Out(Request(0, p =>
            {
                p["toolCall"] = FileCall(tool ?? "", kind, input, location == null ? [] : [location]);
                if (tool == null) p["toolCall"]!.AsObject().Remove("name");
            })),
            OnAnswer = (_, _, o) => o.Result(o.PromptId, """{"stopReason":"cancelled"}"""),
        };
        await using var s = await Provider(server).StartSessionAsync(Opts(PermissionPolicy.Writer with { ExternalDirectories = PermissionLevel.Deny }), TestContext.Current.CancellationToken);
        var ev = await RunAsync(s);
        Assert.Equal([answer], server.Answers());
        Assert.Equal("some title", Assert.Single(ev.OfType<ApprovalAutoResolved>()).Summary);
    }

    [Fact]
    public async Task File_uri_inside_the_session_directory_is_allowed()
    {
        var uri = new Uri(Path.Combine(Dir, "with space.txt")).AbsoluteUri;
        var server = new FakeOpenCode { OnPrompt = (_, o) => o.Transport.Out(Request(0, p => p["toolCall"] = FileCall("write", "edit", "{}", uri))), OnAnswer = (_, _, o) => o.Result(o.PromptId, """{"stopReason":"end_turn"}""") };
        await using var s = await Provider(server).StartSessionAsync(Opts(PermissionPolicy.Writer with { ExternalDirectories = PermissionLevel.Deny }), TestContext.Current.CancellationToken);
        await RunAsync(s);
        Assert.Equal(["once"], server.Answers());
    }

    [Fact]
    public async Task Other_server_requests_are_refused()
    {
        var server = new FakeOpenCode();
        server.OnPrompt = (id, o) => { o.Transport.Out("""{"jsonrpc":"2.0","id":7,"method":"fs/read_text_file","params":{"path":"x"}}"""); o.Result(id, """{"stopReason":"end_turn"}"""); };
        await using var s = await Provider(server).StartSessionAsync(Opts(), TestContext.Current.CancellationToken);
        await RunAsync(s);
        lock (server.Transport.Written) Assert.Single(server.Transport.Written, l => l.Contains("\"id\":7,\"error\":{\"code\":-32601"));
    }

    [Fact]
    public async Task Approval_still_open_at_the_end_of_the_turn_is_cancelled()
    {
        var server = new FakeOpenCode { OnPrompt = (id, o) => { o.Transport.Out(Request(0)); o.Result(id, """{"stopReason":"end_turn"}"""); } };
        await using var s = await Provider(server).StartSessionAsync(Opts(), TestContext.Current.CancellationToken);
        var ev = await RunAsync(s);
        Assert.Equal([typeof(ApprovalRequested), typeof(ApprovalAutoResolved), typeof(TurnCompleted)], ev.Select(e => e.GetType()));
        Assert.Equal((ApprovalDecision.Cancelled, "turn ended"), (((ApprovalAutoResolved)ev[1]).Decision, ((ApprovalAutoResolved)ev[1]).Reason));
        Assert.False(await s.RespondToApprovalAsync("0", ApprovalDecision.Allow));
        Assert.Empty(server.Answers());
    }

    [Fact]
    public async Task Interrupt_sends_session_cancel_and_ends_interrupted()
    {
        var server = new FakeOpenCode { OnPrompt = (_, o) => o.Transport.Out(Request(0)), OnAnswer = (_, _, o) => o.Result(o.PromptId, """{"stopReason":"cancelled"}""") };
        await using var s = await Provider(server).StartSessionAsync(Opts(), TestContext.Current.CancellationToken);
        await s.InterruptAsync();
        Assert.Empty(server.Sent("session/cancel")); // idle
        // The turn ends only once the open permission request is answered, as ACP demands of a client that cancels.
        var ev = await RunAsync(s, async e => { if (e is ApprovalRequested) await s.InterruptAsync(); });
        Assert.Equal("""{"sessionId":"ses_test"}""", Assert.Single(server.Sent("session/cancel")).ToJsonString());
        Assert.Equal(["cancelled"], server.Answers());
        Assert.Equal(ApprovalDecision.Cancelled, Assert.Single(ev.OfType<ApprovalAutoResolved>()).Decision);
        Assert.Equal(TurnOutcome.Interrupted, Assert.IsType<TurnCompleted>(ev[^1]).Outcome);

        // The interrupt belongs to that turn only.
        server.OnPrompt = (id, o) => o.Result(id, """{"stopReason":"end_turn"}""");
        Assert.Equal(TurnOutcome.Completed, Assert.IsType<TurnCompleted>((await RunAsync(s))[^1]).Outcome);
    }

    [Fact]
    public async Task Interrupted_prompt_that_is_answered_with_an_error_is_still_interrupted()
    {
        var server = new FakeOpenCode
        {
            OnPrompt = (_, o) => { o.Update("""{"sessionUpdate":"agent_message_chunk","messageId":"m","content":{"type":"text","text":"so far"}}"""); o.Transport.Out(Request(0)); },
            OnCancel = o => o.Error(o.PromptId, """{"code":-32603,"message":"Transport error","data":{"errorName":"provider.transport"}}"""),
        };
        await using var s = await Provider(server).StartSessionAsync(Opts(), TestContext.Current.CancellationToken);
        var ev = await RunAsync(s, async e => { if (e is ApprovalRequested) await s.InterruptAsync(); });
        // An error of the kind Unreachable would block the provider.
        Assert.Empty(ev.OfType<ProviderError>());
        Assert.Equal("so far", Assert.Single(ev.OfType<MessageCompleted>()).Text);
        var done = Assert.IsType<TurnCompleted>(ev[^1]);
        Assert.Equal((TurnOutcome.Interrupted, "so far", "Interrupted."), (done.Outcome, done.FinalText, done.Error));

        // The next turn's error is one again.
        server.OnPrompt = (id, o) => o.Error(id, """{"code":-32603,"message":"Transport error","data":{"errorName":"provider.transport"}}""");
        Assert.Equal(ProviderErrorKind.Unreachable, Assert.Single((await RunAsync(s)).OfType<ProviderError>()).Kind);
    }

    [Fact]
    public async Task Allowed_request_after_an_interrupt_is_cancelled()
    {
        var server = new FakeOpenCode
        {
            OnPrompt = (_, o) => o.Update("""{"sessionUpdate":"agent_message_chunk","messageId":"m","content":{"type":"text","text":"x"}}"""),
            OnCancel = o => o.Transport.Out(Request(0)),
            OnAnswer = (_, _, o) => o.Result(o.PromptId, """{"stopReason":"cancelled"}"""),
        };
        await using var s = await Provider(server).StartSessionAsync(Opts(PermissionPolicy.Writer with { Commands = PermissionLevel.Allow }), TestContext.Current.CancellationToken);
        var ev = await RunAsync(s, async e => { if (e is TextDelta) await s.InterruptAsync(); });
        Assert.Equal(["cancelled"], server.Answers());
        Assert.DoesNotContain(ev.OfType<ApprovalAutoResolved>(), a => a.Decision == ApprovalDecision.Allow);
        Assert.Equal(TurnOutcome.Interrupted, Assert.IsType<TurnCompleted>(ev[^1]).Outcome);
    }

    [Fact]
    public async Task Allowed_request_outside_a_turn_is_cancelled()
    {
        var server = new FakeOpenCode();
        await using var s = await Provider(server).StartSessionAsync(Opts(PermissionPolicy.Writer with { Commands = PermissionLevel.Allow }), TestContext.Current.CancellationToken);
        server.Transport.Out(Request(0));
        Assert.True(SpinWait.SpinUntil(() => server.Answers().Count == 1, TimeSpan.FromSeconds(10)));
        await RunAsync(s);
        server.Transport.Out(Request(1));
        Assert.True(SpinWait.SpinUntil(() => server.Answers().Count == 2, TimeSpan.FromSeconds(10)));
        Assert.Equal(["cancelled", "cancelled"], server.Answers());
    }

    [Fact]
    public async Task Key_is_redacted_in_every_field_the_agent_can_fill()
    {
        var file = Path.Combine(Dir, Key + ".txt");
        var server = new FakeOpenCode();
        server.OnPrompt = (id, o) =>
        {
            var update = new JsonObject
            {
                ["sessionUpdate"] = "tool_call_update", ["toolCallId"] = "c", ["name"] = "tool_" + Key, ["kind"] = "edit", ["status"] = "completed", ["locations"] = new JsonArray(new JsonObject { ["path"] = file }),
            };
            o.Update(update.ToJsonString());
            // An unknown tool is denied with its name in the reason, a shell command is asked.
            o.Transport.Out(Request(0, p => p["toolCall"]!["name"] = "tool_" + Key));
            o.Transport.Out("""{"jsonrpc":"2.0","id":9,"method":"x/KEY","params":{}}""".Replace("KEY", Key));
            o.Result(id, """{"stopReason":"end_turn","usage":{"inputTokens":1,"outputTokens":1,"_meta":{"note":"KEY"}}}""".Replace("KEY", Key));
        };
        await using var s = await Provider(server, Endpoint).StartSessionAsync(Opts(), TestContext.Current.CancellationToken);
        var ev = await RunAsync(s);
        Assert.Equal("tool_[REDACTED]", Assert.Single(ev.OfType<ToolCallStarted>()).ToolName);
        Assert.Equal("tool_[REDACTED]", Assert.Single(ev.OfType<ToolCallCompleted>()).ToolName);
        Assert.EndsWith("[REDACTED].txt", Assert.Single(ev.OfType<FileOperationObserved>()).Path);
        var denied = Assert.Single(ev.OfType<ApprovalAutoResolved>());
        Assert.Equal(("tool_[REDACTED]", "policy denies unrecognised tool tool_[REDACTED]"), (denied.ToolName, denied.Reason));
        Assert.Contains("[REDACTED]", Assert.Single(ev.OfType<UsageReported>()).RawJson);
        Assert.Contains(ev.OfType<RawDiagnostic>(), d => d.Line.Contains("declined unsupported server request x/[REDACTED]"));
        Assert.DoesNotContain(ev, e => e.ToString()!.Contains(Key));
    }

    [Theory]
    [InlineData("write", """{"title":""}""", "write")]
    [InlineData("shell", """{"title":" ","rawInput":{},"kind":"execute"}""", "shell")]
    [InlineData("", """{"title":""}""", "unrecognised tool ")]
    [InlineData("", """{"title":"\ud800"}""", "unreadable request")]
    [InlineData("write", """{"title":"\ud800"}""", "write")]
    public async Task Approval_always_has_a_summary(string tool, string call, string summary)
    {
        var server = new FakeOpenCode { OnAnswer = (_, _, o) => o.Result(o.PromptId, """{"stopReason":"cancelled"}""") };
        // Written as text: a JSON node cannot hold the unpaired surrogate.
        server.OnPrompt = (_, o) => o.Transport.Out("""{"jsonrpc":"2.0","id":0,"method":"session/request_permission","params":{"sessionId":"ses_test","toolCall":{"toolCallId":"c","name":"TOOL","kind":"edit",MORE}}""".Replace("TOOL", tool).Replace("MORE", call[1..]));
        await using var s = await Provider(server).StartSessionAsync(Opts(), TestContext.Current.CancellationToken);
        var ev = await RunAsync(s, async e => { if (e is ApprovalRequested a) await s.RespondToApprovalAsync(a.ProviderRequestId, ApprovalDecision.Deny); });
        Assert.Equal(summary, ev.OfType<ApprovalRequested>().Select(a => a.Summary).Concat(ev.OfType<ApprovalAutoResolved>().Select(a => a.Summary)).Single());
    }

    [Fact]
    public async Task Process_exit_fails_the_turn_and_cancels_pending_approvals()
    {
        var server = new FakeOpenCode { OnPrompt = (_, o) => o.Transport.Out(Request(0)) };
        await using var s = await Provider(server).StartSessionAsync(Opts(), TestContext.Current.CancellationToken);
        var ev = await RunAsync(s, e => { if (e is ApprovalRequested) server.Transport.Exit(1); return Task.CompletedTask; });
        Assert.Equal([typeof(ApprovalRequested), typeof(ApprovalAutoResolved), typeof(ProviderError), typeof(TurnCompleted)], ev.Select(e => e.GetType()));
        Assert.Equal((ApprovalDecision.Cancelled, "process exited"), (((ApprovalAutoResolved)ev[1]).Decision, ((ApprovalAutoResolved)ev[1]).Reason));
        Assert.Equal(ProviderErrorKind.ProcessExited, ((ProviderError)ev[2]).Kind);
        Assert.Equal(TurnOutcome.Failed, ((TurnCompleted)ev[3]).Outcome);

        // A turn on the dead session fails too instead of waiting.
        var next = await RunAsync(s);
        Assert.Equal([typeof(ProviderError), typeof(TurnCompleted)], next.Select(e => e.GetType()));
    }

    [Fact]
    public async Task Unreachable_endpoint_error_reaches_the_turn()
    {
        var server = new FakeOpenCode { OnPrompt = (id, o) => o.Error(id, """{"code":-32603,"message":"Transport error KEY","data":{"errorName":"provider.transport"}}""".Replace("KEY", Key)) };
        await using var s = await Provider(server, Endpoint).StartSessionAsync(Opts(), TestContext.Current.CancellationToken);
        var ev = await RunAsync(s);
        var error = Assert.Single(ev.OfType<ProviderError>());
        Assert.Equal((ProviderErrorKind.Unreachable, "Transport error [REDACTED]"), (error.Kind, error.Message));
        Assert.Equal(TurnOutcome.Failed, Assert.IsType<TurnCompleted>(ev[^1]).Outcome);
    }
}
