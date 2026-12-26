using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentWorkspace.Core.Providers;

namespace AgentWorkspace.Providers.Codex;

public sealed class CodexMapperState
{
    public string LastAgentMessage { get; set; } = "";
    public string? LastError { get; set; }
    public ProviderErrorKind LastErrorKind { get; set; } = ProviderErrorKind.Other;
    public bool InterruptRequested { get; set; }
    public string? TurnId { get; set; }
    public bool ExhaustedWindowSeen { get; set; }
}

/// <summary>Pure mapping from Codex app-server v2 notifications to normalized events (verified against codex-cli 0.179.0).</summary>
public static partial class CodexEventMapper
{
    public static IEnumerable<AgentEvent> Map(string method, JsonElement p, CodexMapperState s)
    {
        switch (method)
        {
            case "turn/started":
                s.TurnId = p.TryGetProperty("turn", out var t) ? Str(t, "id") : null;
                yield return new TurnStarted(s.TurnId);
                break;
            case "item/agentMessage/delta":
                if (Str(p, "delta") is { Length: > 0 } d) yield return new TextDelta(Str(p, "itemId"), d);
                break;
            case "item/commandExecution/outputDelta":
                if (Str(p, "delta") is { Length: > 0 } od) yield return new CommandOutput(Str(p, "itemId"), od);
                break;
            case "item/started":
                if (p.TryGetProperty("item", out var si))
                {
                    var id = Str(si, "id");
                    switch (Str(si, "type"))
                    {
                        case "commandExecution": yield return new ToolCallStarted(id, "shell", Obj(("command", Str(si, "command")), ("cwd", Str(si, "cwd")))); break;
                        case "fileChange": yield return new ToolCallStarted(id, "apply_patch", si.TryGetProperty("changes", out var ch) ? ChangesSummary(ch) : "{}"); break;
                        case "mcpToolCall": yield return new ToolCallStarted(id, $"mcp:{Str(si, "server")}/{Str(si, "tool")}", si.TryGetProperty("arguments", out var a) ? a.GetRawText() : "{}"); break;
                        case "webSearch": yield return new ToolCallStarted(id, "web_search", si.GetRawText()); break;
                    }
                }
                break;
            case "item/completed":
                if (p.TryGetProperty("item", out var ci))
                {
                    var id = Str(ci, "id");
                    switch (Str(ci, "type"))
                    {
                        case "agentMessage":
                            s.LastAgentMessage = Str(ci, "text");
                            yield return new MessageCompleted(id, s.LastAgentMessage);
                            break;
                        case "reasoning":
                            if (ci.TryGetProperty("summary", out var sum) && sum.ValueKind == JsonValueKind.Array)
                            {
                                var text = string.Join("\n", sum.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String ? x.GetString() : Str(x, "text")).Where(x => !string.IsNullOrEmpty(x)));
                                if (text.Length > 0) yield return new ReasoningSummary(text);
                            }
                            break;
                        case "commandExecution":
                            {
                                var status = Str(ci, "status");
                                var exit = ci.TryGetProperty("exitCode", out var ec) && ec.ValueKind == JsonValueKind.Number ? ec.GetInt32() : (int?)null;
                                var output = Str(ci, "aggregatedOutput");
                                yield return new ToolCallCompleted(id, "shell", status == "declined" ? "(declined)" : output + (exit is { } e and not 0 ? $"\n(exit code {e})" : ""), status != "completed" || exit is not (null or 0));
                                break;
                            }
                        case "fileChange":
                            {
                                var status = Str(ci, "status");
                                yield return new ToolCallCompleted(id, "apply_patch", status, status != "completed");
                                if (status == "completed" && ci.TryGetProperty("changes", out var ch) && ch.ValueKind == JsonValueKind.Array)
                                    foreach (var c in ch.EnumerateArray())
                                        yield return new FileOperationObserved(Str(c, "path"), c.TryGetProperty("kind", out var k) ? Str(k, "type") : "update");
                                break;
                            }
                        case "mcpToolCall":
                            yield return new ToolCallCompleted(id, $"mcp:{Str(ci, "server")}/{Str(ci, "tool")}", ci.TryGetProperty("result", out var r) && r.ValueKind != JsonValueKind.Null ? r.GetRawText() : ci.TryGetProperty("error", out var er) ? er.GetRawText() : "", Str(ci, "status") != "completed");
                            break;
                    }
                }
                break;
            case "thread/tokenUsage/updated":
                if (p.TryGetProperty("tokenUsage", out var tu) && tu.TryGetProperty("last", out var last))
                    yield return new UsageReported(Long(last, "inputTokens"), Long(last, "outputTokens"), Long(last, "cachedInputTokens"), null, tu.GetRawText());
                break;
            case "account/rateLimits/updated":
                if (p.TryGetProperty("rateLimits", out var limits) && RateLimitStatus(limits) is { } limitStatus)
                {
                    s.ExhaustedWindowSeen |= limitStatus.Reached;
                    yield return limitStatus;
                }
                break;
            case "error":
                if (p.TryGetProperty("error", out var err))
                {
                    var msg = Str(err, "message");
                    var kind = ClassifyError(err.TryGetProperty("codexErrorInfo", out var info) ? info.GetRawText() : "", msg);
                    var willRetry = p.TryGetProperty("willRetry", out var wr) && wr.ValueKind == JsonValueKind.True;
                    if (willRetry && kind == ProviderErrorKind.UsageLimit) kind = ProviderErrorKind.Other;
                    if (!willRetry) { s.LastError = msg; s.LastErrorKind = kind; }
                    if (LimitStatusFromText(kind, msg, s) is { } fromText) yield return fromText;
                    yield return new ProviderError(kind, willRetry ? msg + " (Codex is retrying)" : msg);
                }
                break;
            case "turn/completed":
                if (p.TryGetProperty("turn", out var turn))
                {
                    var status = Str(turn, "status");
                    var error = turn.TryGetProperty("error", out var te) && te.ValueKind == JsonValueKind.Object ? Str(te, "message") : null;
                    var final = s.LastAgentMessage;
                    if (status == "completed") yield return new TurnCompleted(TurnOutcome.Completed, final, null);
                    else if (status == "interrupted" || s.InterruptRequested) yield return new TurnCompleted(TurnOutcome.Interrupted, final, "Interrupted.");
                    else
                    {
                        if (s.LastError == null && error != null)
                        {
                            var kind = ClassifyError(te.TryGetProperty("codexErrorInfo", out var info) ? info.GetRawText() : "", error);
                            if (LimitStatusFromText(kind, error, s) is { } fromText) yield return fromText;
                            yield return new ProviderError(kind, error);
                        }
                        yield return new TurnCompleted(TurnOutcome.Failed, final, error ?? s.LastError ?? $"Codex turn ended with status '{status}'.");
                    }
                    s.LastAgentMessage = ""; s.LastError = null; s.InterruptRequested = false; s.TurnId = null;
                }
                break;
        }
    }

    private static UsageLimitStatus? RateLimitStatus(JsonElement limits)
    {
        if (limits.ValueKind != JsonValueKind.Object) return null;
        var windows = new[] { "primary", "secondary" }
            .Select(n => limits.TryGetProperty(n, out var w) ? w : default)
            .Where(w => w.ValueKind == JsonValueKind.Object).ToList();
        if (windows.Count == 0) return null;
        // With credits left, requests are still served although a window is used up.
        var onCredits = limits.TryGetProperty("credits", out var credits) && (True(credits, "hasCredits") || True(credits, "unlimited"));
        var exhausted = windows.Where(w => !onCredits && w.TryGetProperty("usedPercent", out var u) && u.ValueKind == JsonValueKind.Number && u.GetDouble() >= 100).ToList();
        var resetsAt = exhausted.Select(w => Long(w, "resetsAt")).DefaultIfEmpty().Max();
        return new UsageLimitStatus(Str(limits, "limitId"), exhausted.Count > 0, resetsAt > 0 ? DateTimeOffset.FromUnixTimeSeconds(resetsAt) : null, limits.GetRawText());
    }

    /// <summary>Fallback for a limit that no window data announced in this session.</summary>
    private static UsageLimitStatus? LimitStatusFromText(ProviderErrorKind kind, string message, CodexMapperState s) =>
        kind == ProviderErrorKind.UsageLimit && !s.ExhaustedWindowSeen
            ? new UsageLimitStatus("", true, ParseRetryTime(message, DateTimeOffset.UtcNow, TimeZoneInfo.Local), "")
            : null;

    /// <summary>The message cuts the reset time to the minute, so a limit hit right at the reset names a time that has just passed, not tomorrow's.</summary>
    private static readonly TimeSpan JustPassed = TimeSpan.FromMinutes(5);

    /// <summary>Next occurrence after <paramref name="now"/> of the local time in "try again at h:mm AM/PM"; null for any other form or a time that has just passed.</summary>
    public static DateTimeOffset? ParseRetryTime(string message, DateTimeOffset now, TimeZoneInfo zone)
    {
        var match = RetryTime().Match(message);
        if (!match.Success || !TimeOnly.TryParseExact($"{match.Groups[1].Value} {match.Groups[2].Value.ToUpperInvariant()}", "h:mm tt", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
            return null;
        DateTimeOffset At(DateTime local) => new(local, zone.GetUtcOffset(local));
        var today = TimeZoneInfo.ConvertTime(now, zone).Date + time.ToTimeSpan();
        var (last, next) = At(today) > now ? (At(today.AddDays(-1)), At(today)) : (At(today), At(today.AddDays(1)));
        return now - last <= JustPassed ? null : next;
    }

    [GeneratedRegex(@"try again at (\d{1,2}:\d{2})\s*([ap]m)\b", RegexOptions.IgnoreCase)]
    private static partial Regex RetryTime();

    public static ProviderErrorKind ClassifyError(string codexErrorInfo, string message)
    {
        var i = codexErrorInfo.ToLowerInvariant(); var m = message.ToLowerInvariant();
        if (i.Contains("usagelimit") || m.Contains("hit your usage limit")) return ProviderErrorKind.UsageLimit;
        if (i.Contains("modelnotfound") || (m.Contains("model") && (m.Contains("not supported") || m.Contains("not found") || m.Contains("does not exist")))) return ProviderErrorKind.ModelUnavailable;
        if (i.Contains("unauthorized") || m.Contains("not logged in") || m.Contains("login") || m.Contains("401") || m.Contains("authentication")) return ProviderErrorKind.AuthenticationRequired;
        return ProviderErrorKind.Other;
    }

    private static string ChangesSummary(JsonElement changes)
    {
        if (changes.ValueKind != JsonValueKind.Array) return "{}";
        return JsonSerializer.Serialize(new { files = changes.EnumerateArray().Select(c => new { path = Str(c, "path"), kind = c.TryGetProperty("kind", out var k) ? Str(k, "type") : "" }) });
    }

    internal static string Str(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
    private static bool True(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
    private static long Long(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var l) ? l : 0;
    private static string Obj(params (string, string)[] kv) => JsonSerializer.Serialize(kv.ToDictionary(x => x.Item1, x => x.Item2));
}
