using System.Text.Json;
using AgentWorkspace.Core.Providers;

namespace AgentWorkspace.Providers.Claude;

/// <summary>Mutable per-session mapping state.</summary>
public sealed class ClaudeMapperState
{
    public Dictionary<string, (string Name, string Path)> ToolUses { get; } = new();
    public string LastAssistantText { get; set; } = "";
    /// <summary>
    /// Ids of streamed text blocks that have not been reported as completed yet, per API message, in stream order.
    /// A block's stream index is its position in the API message, but the finished block arrives as an "assistant"
    /// message of its own, so the index there does not identify it.
    /// </summary>
    public Dictionary<string, List<string>> OpenTextStreams { get; } = new();
    public bool InterruptRequested { get; set; }
    /// <summary>The last "rate_limit_event" said the usage limit is reached; a successful result ends that.</summary>
    public bool UsageLimitRejected { get; set; }
    public string? SessionId { get; set; }
}

/// <summary>Pure mapping from Claude Code stream-json output messages to normalized events (verified against CLI 2.1.358).</summary>
public static class ClaudeEventMapper
{
    public static IEnumerable<AgentEvent> Map(JsonElement m, ClaudeMapperState s)
    {
        var type = Str(m, "type");
        switch (type)
        {
            case "system":
                if (Str(m, "subtype") == "init")
                {
                    s.SessionId = Str(m, "session_id");
                    yield return new SessionStarted(s.SessionId, NullIfEmpty(Str(m, "model")));
                }
                break;

            case "stream_event":
                if (m.TryGetProperty("event", out var ev) && Str(ev, "type") == "content_block_delta" && ev.TryGetProperty("delta", out var delta) && Str(delta, "type") == "text_delta")
                {
                    var text = Str(delta, "text");
                    if (text.Length > 0)
                    {
                        var apiId = Str(m, "api_message_id");
                        var streamId = apiId + ":" + (ev.TryGetProperty("index", out var ix) ? ix.ToString() : "0");
                        if (!s.OpenTextStreams.TryGetValue(apiId, out var open)) s.OpenTextStreams[apiId] = open = [];
                        if (!open.Contains(streamId)) open.Add(streamId);
                        yield return new TextDelta(streamId, text);
                    }
                }
                break;

            case "assistant":
                if (m.TryGetProperty("message", out var am) && am.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
                {
                    var msgId = Str(am, "id"); var i = 0;
                    foreach (var block in content.EnumerateArray())
                    {
                        switch (Str(block, "type"))
                        {
                            case "text":
                                var t = Str(block, "text");
                                s.LastAssistantText = t;
                                // Completes the oldest streamed text block of this message; without streaming it gets an id of its own.
                                var completedId = msgId + ":" + i;
                                if (s.OpenTextStreams.TryGetValue(msgId, out var streamed) && streamed.Count > 0) { completedId = streamed[0]; streamed.RemoveAt(0); }
                                yield return new MessageCompleted(completedId, t);
                                break;
                            case "thinking":
                                // Only surfaced when the provider actually returned summary text.
                                var th = Str(block, "thinking");
                                if (th.Length > 0) yield return new ReasoningSummary(th);
                                break;
                            case "tool_use":
                                var id = Str(block, "id"); var name = Str(block, "name");
                                var input = block.TryGetProperty("input", out var inp) ? inp : default;
                                var path = input.ValueKind == JsonValueKind.Object ? FirstString(input, "file_path", "notebook_path", "path") : "";
                                s.ToolUses[id] = (name, path);
                                yield return new ToolCallStarted(id, name, input.ValueKind == JsonValueKind.Undefined ? "{}" : input.GetRawText());
                                break;
                        }
                        i++;
                    }
                }
                break;

            case "user":
                if (m.TryGetProperty("message", out var um) && um.TryGetProperty("content", out var uc) && uc.ValueKind == JsonValueKind.Array)
                    foreach (var block in uc.EnumerateArray())
                    {
                        if (Str(block, "type") != "tool_result") continue;
                        var id = Str(block, "tool_use_id");
                        var isError = block.TryGetProperty("is_error", out var ie) && ie.ValueKind == JsonValueKind.True;
                        var output = block.TryGetProperty("content", out var c) ? FlattenContent(c) : "";
                        s.ToolUses.TryGetValue(id, out var use);
                        yield return new ToolCallCompleted(id, use.Name ?? "", output, isError);
                        if (!isError && use.Name != null && ClaudePolicy.WriteTools.Contains(use.Name) && !string.IsNullOrEmpty(use.Path))
                            yield return new FileOperationObserved(use.Path, use.Name);
                        s.ToolUses.Remove(id);
                    }
                break;

            case "rate_limit_event":
                if (m.TryGetProperty("rate_limit_info", out var limit) && limit.ValueKind == JsonValueKind.Object)
                {
                    // Requests are still served while they run on paid extra usage.
                    var onOverage = limit.TryGetProperty("isUsingOverage", out var uo) && uo.ValueKind == JsonValueKind.True && Str(limit, "overageStatus") is "allowed" or "allowed_warning";
                    s.UsageLimitRejected = Str(limit, "status") == "rejected" && !onOverage;
                    DateTimeOffset? resetsAt = s.UsageLimitRejected && Long(limit, "resetsAt") is > 0 and var epoch ? DateTimeOffset.FromUnixTimeSeconds(epoch) : null;
                    yield return new UsageLimitStatus(Str(limit, "rateLimitType"), s.UsageLimitRejected, resetsAt, limit.GetRawText());
                }
                break;

            case "result":
                {
                    if (m.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object)
                        yield return new UsageReported(Long(u, "input_tokens"), Long(u, "output_tokens"), Long(u, "cache_read_input_tokens"),
                            m.TryGetProperty("total_cost_usd", out var cost) && cost.ValueKind == JsonValueKind.Number ? cost.GetDecimal() : null, u.GetRawText());
                    var subtype = Str(m, "subtype");
                    var isError = m.TryGetProperty("is_error", out var ie) && ie.ValueKind == JsonValueKind.True;
                    var resultText = Str(m, "result");
                    var terminal = Str(m, "terminal_reason");
                    var succeeded = subtype == "success" && !isError;
                    if (succeeded) s.UsageLimitRejected = false;
                    if (succeeded)
                        yield return new TurnCompleted(TurnOutcome.Completed, resultText.Length > 0 ? resultText : s.LastAssistantText, null);
                    else if (s.InterruptRequested || terminal.StartsWith("aborted", StringComparison.Ordinal))
                        yield return new TurnCompleted(TurnOutcome.Interrupted, s.LastAssistantText, "Interrupted.");
                    else
                    {
                        var message = resultText.Length > 0 ? resultText : $"Claude Code reported {subtype}" + (terminal.Length > 0 ? $" ({terminal})" : "");
                        yield return new ProviderError(s.UsageLimitRejected ? ProviderErrorKind.UsageLimit : ClassifyError(message), message);
                        yield return new TurnCompleted(TurnOutcome.Failed, s.LastAssistantText, message);
                    }
                    s.InterruptRequested = false;
                    s.LastAssistantText = "";
                    s.OpenTextStreams.Clear();
                    break;
                }
        }
    }

    public static ProviderErrorKind ClassifyError(string message)
    {
        var m = message.ToLowerInvariant();
        if (m.Contains("usage limit reached") || (m.Contains("hit your") && m.Contains("limit"))) return ProviderErrorKind.UsageLimit;
        if (m.Contains("/login") || m.Contains("invalid api key") || m.Contains("authentication") || m.Contains("oauth") || m.Contains("not logged in")) return ProviderErrorKind.AuthenticationRequired;
        if (m.Contains("model") && (m.Contains("not found") || m.Contains("does not exist") || m.Contains("not available") || m.Contains("no access") || m.Contains("invalid model"))) return ProviderErrorKind.ModelUnavailable;
        return ProviderErrorKind.Other;
    }

    internal static string Str(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
    private static long Long(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var l) ? l : 0;
    private static string? NullIfEmpty(string s) => s.Length == 0 ? null : s;
    private static string FirstString(JsonElement e, params string[] names) { foreach (var n in names) { var v = Str(e, n); if (v.Length > 0) return v; } return ""; }

    private static string FlattenContent(JsonElement c)
    {
        if (c.ValueKind == JsonValueKind.String) return c.GetString() ?? "";
        if (c.ValueKind != JsonValueKind.Array) return c.GetRawText();
        var parts = new List<string>();
        foreach (var b in c.EnumerateArray()) parts.Add(Str(b, "type") == "text" ? Str(b, "text") : $"[{Str(b, "type")}]");
        return string.Join("\n", parts);
    }
}
