using System.Text.Json;
using System.Text.Json.Nodes;
using AgentWorkspace.Core.Providers;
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
    public void Thoughts_are_reported_and_other_updates_are_ignored()
    {
        var ev = MapUpdates(
        [
            """{"params":{"update":{"sessionUpdate":"agent_thought_chunk","messageId":"m","content":{"type":"text","text":"thinking"}}}}""",
            """{"params":{"update":{"sessionUpdate":"agent_thought_chunk","messageId":"m","content":{"type":"text","text":""}}}}""",
            """{"params":{"update":{"sessionUpdate":"session_info_update","title":"hello from fake"}}}""",
        ], new OpenCodeMapperState());
        Assert.Equal("thinking", Assert.IsType<ReasoningSummary>(Assert.Single(ev)).Text);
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
}
