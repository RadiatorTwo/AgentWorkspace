using System.Text;
using System.Text.Json;
using AgentWorkspace.Core.Providers;

namespace AgentWorkspace.Providers.OpenCode;

public sealed class OpenCodeMapperState
{
    /// <summary>Text so far of the message that last received a chunk in this turn.</summary>
    public string LastAgentMessage { get; set; } = "";
    /// <summary>Running cost total of the session as reported in this turn; null when no update carried one yet.</summary>
    public decimal? CostUsd { get; set; }
    /// <summary>Session cost total at the end of the previous turn. Set to null for a resumed session, whose earlier total is unknown.</summary>
    public decimal? CostBaseline { get; set; } = 0;
    /// <summary>Cost of this turn alone; null when it cannot be derived from the totals.</summary>
    internal decimal? TurnCostUsd => CostUsd - CostBaseline is { } cost and >= 0 ? cost : null;
    public bool InterruptRequested { get; set; }
    /// <summary>Summary of a request the host rejected in this turn. OpenCode ends the turn as "cancelled" after a rejection.</summary>
    public string? RejectedSummary { get; set; }
    /// <summary>The 429 of the endpoint that OpenCode wants to wait out in this turn. Not set once the user has interrupted the turn.</summary>
    public AcpError? UsageLimit { get; set; }

    internal sealed class ToolCall { public string Name = "", Kind = "", Input = "{}"; public bool Started; }
    /// <summary>Later updates of a call leave out its name and kind.</summary>
    internal Dictionary<string, ToolCall> Tools { get; } = [];
    internal List<(string Id, StringBuilder Text)> Messages { get; } = [];
    /// <summary>Thought chunks received since the last message chunk or tool call. OpenCode sends a thought a few characters at a time.</summary>
    internal StringBuilder Thought { get; } = new();

    /// <summary>The collected thought as one event, or nothing when there is none. Empties the buffer.</summary>
    internal IEnumerable<AgentEvent> TakeThought()
    {
        var text = Thought.ToString().Trim();
        Thought.Clear();
        return text.Length > 0 ? [new ReasoningSummary(text)] : [];
    }

    internal void EndTurn()
    {
        LastAgentMessage = ""; InterruptRequested = false; RejectedSummary = null; UsageLimit = null;
        CostBaseline = CostUsd ?? CostBaseline; CostUsd = null;
        Tools.Clear(); Messages.Clear(); Thought.Clear();
    }
}

/// <summary>Pure mapping from ACP session updates and prompt answers to normalized events (message shapes recorded from OpenCode 2.6.7).</summary>
public static class OpenCodeEventMapper
{
    /// <param name="update"><c>params.update</c> of a <c>session/update</c> notification.</param>
    public static IEnumerable<AgentEvent> MapUpdate(JsonElement update, OpenCodeMapperState s)
    {
        var kind = Str(update, "sessionUpdate");
        // A thought ends where the answer or a tool call begins; usage and session notices arrive in the middle of one.
        if (kind is "agent_message_chunk" or "tool_call" or "tool_call_update")
            foreach (var e in s.TakeThought()) yield return e;
        switch (kind)
        {
            case "agent_message_chunk":
                if (Str(Prop(update, "content"), "text") is { Length: > 0 } text)
                {
                    var id = Str(update, "messageId");
                    var buffer = s.Messages.Find(m => m.Id == id).Text;
                    if (buffer == null) s.Messages.Add((id, buffer = new StringBuilder()));
                    s.LastAgentMessage = buffer.Append(text).ToString();
                    yield return new TextDelta(id, text);
                }
                break;
            case "agent_thought_chunk":
                s.Thought.Append(Str(Prop(update, "content"), "text"));
                break;
            case "tool_call":
                Remember(update, s);
                break;
            case "tool_call_update":
                {
                    var callId = Str(update, "toolCallId");
                    var tool = Remember(update, s);
                    var status = Str(update, "status");
                    var ended = status is "completed" or "failed";
                    if (!tool.Started && (ended || status == "in_progress"))
                    {
                        tool.Started = true;
                        yield return new ToolCallStarted(callId, tool.Name, tool.Input);
                    }
                    if (!ended) break;
                    yield return new ToolCallCompleted(callId, tool.Name, string.Join("\n", Items(update, "content").Select(c => Str(Prop(c, "content"), "text")).Where(t => t.Length > 0)), status == "failed");
                    if (status == "completed" && tool.Kind is "edit" or "delete" or "move")
                        foreach (var path in Items(update, "locations").Select(l => Str(l, "path")).Where(p => p.Length > 0))
                            yield return new FileOperationObserved(path, tool.Kind);
                    break;
                }
            case "usage_update":
                if (Prop(Prop(update, "cost"), "amount") is { ValueKind: JsonValueKind.Number } amount && amount.TryGetDecimal(out var cost)) s.CostUsd = cost;
                break;
            case "session_info_update":
                // OpenCode retries a rate limit by itself, after as long as the endpoint asks for, and reports only this notice.
                var error = Prop(Prop(Prop(update, "_meta"), "opencode/retry"), "error");
                if (!s.InterruptRequested && Long(error, "status") == 429)
                    s.UsageLimit ??= new AcpError(0, Str(error, "message") is { Length: > 0 } message ? message : "Too many requests", Str(error, "type"), 429, Long(error, "retryAfterMs"));
                break;
        }
    }

    /// <summary>Maps the answer to <c>session/prompt</c>, which ends the turn.</summary>
    public static IEnumerable<AgentEvent> MapPromptResult(JsonElement result, OpenCodeMapperState s)
    {
        foreach (var e in s.TakeThought()) yield return e;
        foreach (var (id, text) in s.Messages) yield return new MessageCompleted(id, text.ToString());
        var usage = Prop(result, "usage");
        if (usage.ValueKind == JsonValueKind.Object)
            yield return new UsageReported(Long(usage, "inputTokens"), Long(usage, "outputTokens"), Long(usage, "cachedReadTokens"), s.TurnCostUsd, usage.GetRawText());
        var (outcome, error) = Str(result, "stopReason") switch
        {
            "end_turn" => (TurnOutcome.Completed, (string?)null),
            "cancelled" when s.InterruptRequested => (TurnOutcome.Interrupted, "Interrupted."),
            "cancelled" when s.RejectedSummary != null => (TurnOutcome.Failed, "OpenCode ended the turn after a rejected request: " + s.RejectedSummary),
            var reason => (TurnOutcome.Failed, "OpenCode stopped: " + reason),
        };
        var final = s.LastAgentMessage;
        s.EndTurn();
        yield return new TurnCompleted(outcome, final, error);
    }

    /// <summary>Ends a turn the user interrupted and OpenCode answered with an error. The error is a consequence of the interrupt, not a failure of the provider.</summary>
    public static IEnumerable<AgentEvent> MapInterrupted(OpenCodeMapperState s)
    {
        foreach (var e in s.TakeThought()) yield return e;
        foreach (var (id, text) in s.Messages) yield return new MessageCompleted(id, text.ToString());
        var final = s.LastAgentMessage;
        s.EndTurn();
        yield return new TurnCompleted(TurnOutcome.Interrupted, final, "Interrupted.");
    }

    /// <summary>Maps an error answer to <c>session/prompt</c>, which ends the turn.</summary>
    /// <param name="now">When the error was reported; a retry time counts from then.</param>
    public static IEnumerable<AgentEvent> MapPromptError(AcpError e, OpenCodeMapperState s, DateTimeOffset now)
    {
        foreach (var thought in s.TakeThought()) yield return thought;
        var kind = Classify(e);
        if (kind == ProviderErrorKind.UsageLimit)
            yield return new UsageLimitStatus("", true, e.RetryAfterMs is { } ms and > 0 ? now.AddMilliseconds(ms) : null, JsonSerializer.Serialize(e));
        yield return new ProviderError(kind, e.Message);
        var final = s.LastAgentMessage;
        s.EndTurn();
        yield return new TurnCompleted(TurnOutcome.Failed, final, e.Message);
    }

    public static ProviderErrorKind Classify(AcpError e) => e switch
    {
        { ErrorName: "provider.quota" } or { Status: 429 } => ProviderErrorKind.UsageLimit,
        { ErrorName: "provider.transport" } => ProviderErrorKind.Unreachable,
        { Code: -32000 } or { Status: 401 or 403 } => ProviderErrorKind.AuthenticationRequired,
        { Status: 404 } => ProviderErrorKind.ModelUnavailable,
        _ when e.ErrorName.Contains("model", StringComparison.OrdinalIgnoreCase) => ProviderErrorKind.ModelUnavailable,
        _ => ProviderErrorKind.Other,
    };

    private static OpenCodeMapperState.ToolCall Remember(JsonElement update, OpenCodeMapperState s)
    {
        var id = Str(update, "toolCallId");
        if (!s.Tools.TryGetValue(id, out var tool)) s.Tools[id] = tool = new();
        if (Str(update, "name") is { Length: > 0 } name) tool.Name = name;
        if (Str(update, "kind") is { Length: > 0 } kind) tool.Kind = kind;
        if (Prop(update, "rawInput") is { ValueKind: JsonValueKind.Object } input) tool.Input = input.GetRawText();
        return tool;
    }

    internal static JsonElement Prop(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v : default;
    internal static string Str(JsonElement e, string name) => Prop(e, name) is { ValueKind: JsonValueKind.String } v ? v.GetString() ?? "" : "";
    private static long Long(JsonElement e, string name) => Prop(e, name) is { ValueKind: JsonValueKind.Number } v && v.TryGetInt64(out var l) ? l : 0;
    internal static IEnumerable<JsonElement> Items(JsonElement e, string name) => Prop(e, name) is { ValueKind: JsonValueKind.Array } v ? v.EnumerateArray() : [];
}
