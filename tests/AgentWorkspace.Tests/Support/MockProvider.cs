using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentWorkspace.Core.Permissions;
using AgentWorkspace.Core.Providers;

namespace AgentWorkspace.Tests.Support;

/// <summary>Deterministic scripted provider. A MOCK: it proves orchestration logic, never real provider integration.</summary>
public sealed class MockProvider(string id) : IAgentProvider
{
    public delegate IAsyncEnumerable<AgentEvent> TurnHandler(MockSession session, string prompt, CancellationToken ct);

    public string Id => id;
    public string DisplayName => "Mock " + id;
    public ProviderCapabilities Capabilities { get; } = new() { Streaming = AgentWorkspace.Core.Providers.Support.Supported, SessionResume = AgentWorkspace.Core.Providers.Support.Supported, Interrupt = AgentWorkspace.Core.Providers.Support.Supported, HostApprovals = AgentWorkspace.Core.Providers.Support.Supported };
    public TurnHandler Handler { get; set; } = (s, p, ct) => MockSession.Reply("ok");
    public Func<SessionOptions, Exception?>? StartFailure { get; set; }
    /// <summary>Awaited before the session emits its first event; lets a test hold a turn before any provider acknowledgement.</summary>
    public Func<CancellationToken, Task>? BeforeTurn { get; set; }
    /// <summary>Awaited while a session is being disposed; stands for the time a real provider process needs to end.</summary>
    public Func<Task>? BeforeDispose { get; set; }
    public ConcurrentQueue<MockSession> Sessions { get; } = new();
    public int TurnCount;
    public List<ModelInfo> Models { get; } = [new("mock-default", "Mock", null, ["low", "high", "max"], "low", true)];

    /// <summary>Returned by <see cref="DescribeEffectivePolicy"/>; an item with <see cref="EnforcementKind.Unenforceable"/> makes the provider unusable for the agent.</summary>
    public List<EffectivePermission> Unenforceable { get; } = [];

    public ProviderStatus Status { get; set; } = new(true, "mock", "1.0", true, "mock", null);
    public Task<ProviderStatus> GetStatusAsync(CancellationToken ct) => Task.FromResult(Status);
    public Task<IReadOnlyList<ModelInfo>> ListModelsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<ModelInfo>>(Models);
    public EffectivePolicy DescribeEffectivePolicy(PermissionPolicy policy) => new([.. Unenforceable]);

    public Task<IAgentSession> StartSessionAsync(SessionOptions options, CancellationToken ct)
    {
        if (StartFailure?.Invoke(options) is { } ex) throw ex;
        var s = new MockSession(this, options);
        Sessions.Enqueue(s);
        return Task.FromResult<IAgentSession>(s);
    }
}

public sealed class MockSession(MockProvider provider, SessionOptions options) : IAgentSession
{
    private int _active;
    private CancellationTokenSource? _interrupt;
    public SessionOptions Options => options;
    public string LocalSessionId => options.LocalSessionId;
    public string? ProviderSessionId { get; } = options.ResumeProviderSessionId ?? "mock-" + Guid.NewGuid().ToString("N")[..8];
    public OwnedProcessIdentity? Process => null;
    public bool IsTurnActive => _active != 0;
    public bool Disposed { get; private set; }
    public List<string> Prompts { get; } = [];
    public ConcurrentDictionary<string, TaskCompletionSource<ApprovalDecision>> Approvals { get; } = new();
    public static int MaxConcurrentTurns; private static int _concurrent;

    public static async IAsyncEnumerable<AgentEvent> Reply(string text, string? report = null)
    {
        await Task.Yield();
        var final = report == null ? text : text + "\n```json\n" + report + "\n```";
        yield return new MessageCompleted("m", final);
        yield return new TurnCompleted(TurnOutcome.Completed, final, null);
    }

    public async IAsyncEnumerable<AgentEvent> RunTurnAsync(string prompt, [EnumeratorCancellation] CancellationToken ct)
    {
        if (Interlocked.CompareExchange(ref _active, 1, 0) != 0) throw new InvalidOperationException("concurrent turn on one session");
        Interlocked.Increment(ref provider.TurnCount);
        Prompts.Add(prompt);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _interrupt = cts;
        var c = Interlocked.Increment(ref _concurrent);
        InterlockedMax(ref MaxConcurrentTurns, c);
        try
        {
            var held = false;
            if (provider.BeforeTurn is { } before) { try { await before(cts.Token); } catch (OperationCanceledException) { held = true; } }
            if (held) { yield return new TurnCompleted(TurnOutcome.Interrupted, "", "Interrupted."); yield break; }
            yield return new SessionStarted(ProviderSessionId!, options.Model);
            var completed = false;
            await using var e = provider.Handler(this, prompt, cts.Token).GetAsyncEnumerator(cts.Token);
            while (true)
            {
                AgentEvent? ev = null; var interrupted = false;
                try { if (!await e.MoveNextAsync()) break; ev = e.Current; }
                catch (OperationCanceledException) { interrupted = true; }
                if (interrupted) { yield return new TurnCompleted(TurnOutcome.Interrupted, "", "Interrupted."); completed = true; break; }
                yield return ev!;
                if (ev is TurnCompleted) { completed = true; break; }
            }
            if (!completed) yield return new TurnCompleted(TurnOutcome.Completed, "", null);
        }
        finally { Interlocked.Decrement(ref _concurrent); _interrupt = null; Volatile.Write(ref _active, 0); }
    }

    private static void InterlockedMax(ref int target, int value) { int cur; while (value > (cur = Volatile.Read(ref target)) && Interlocked.CompareExchange(ref target, value, cur) != cur) { } }

    public Task InterruptAsync() { try { _interrupt?.Cancel(); } catch (ObjectDisposedException) { } return Task.CompletedTask; }

    public Task<bool> RespondToApprovalAsync(string providerRequestId, ApprovalDecision decision, string? reason = null)
    {
        if (!Approvals.TryRemove(providerRequestId, out var tcs)) return Task.FromResult(false);
        tcs.TrySetResult(decision);
        return Task.FromResult(true);
    }

    public async ValueTask DisposeAsync()
    {
        if (provider.BeforeDispose is { } before) await before();
        Disposed = true;
    }

    // ---- real HTTP MCP client, as a coordinator CLI would use it ----
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(120) };

    public async Task<JsonObject> CallToolAsync(string tool, JsonObject args, CancellationToken ct = default)
    {
        var mcp = options.OrchestratorMcp ?? throw new InvalidOperationException("no orchestrator MCP attached");
        return await McpCallAsync(mcp.Url, mcp.BearerToken, tool, args, ct);
    }

    public static async Task<JsonObject> McpCallAsync(string url, string token, string tool, JsonObject args, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Content = new StringContent(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/call", ["params"] = new JsonObject { ["name"] = tool, ["arguments"] = args } }.ToJsonString(), Encoding.UTF8, "application/json");
        using var resp = await Http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
        var body = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct))!.AsObject();
        var result = body["result"]!.AsObject();
        var payload = result["structuredContent"]!.DeepClone().AsObject();
        payload["__isError"] = result["isError"]!.GetValue<bool>();
        return payload;
    }

    public static async Task<(int Status, string Body)> RawPostAsync(string url, string? token, string body)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, url);
        if (token != null) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Content = new StringContent(body, Encoding.UTF8, "application/json");
        using var resp = await Http.SendAsync(req);
        return ((int)resp.StatusCode, await resp.Content.ReadAsStringAsync());
    }
}
