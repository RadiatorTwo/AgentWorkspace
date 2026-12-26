using System.Text.Json;
using System.Text.Json.Nodes;
using AgentWorkspace.Core.Abstractions;
using AgentWorkspace.Core.Permissions;
using AgentWorkspace.Core.Providers;
using AgentWorkspace.Infrastructure;

namespace AgentWorkspace.Providers.Codex;

public sealed class CodexProviderOptions
{
    public string ExecutablePath { get; set; } = "codex";
    /// <summary>User-configured MCP servers run outside the Codex sandbox. Disabled per session unless the user opts in.</summary>
    public bool DisableUserMcpServers { get; set; } = true;
}

/// <summary>Codex adapter using the app-server JSON-RPC (v2) protocol over stdio and the existing Codex login.</summary>
public sealed class CodexProvider(CodexProviderOptions options, ISecretRedactor redactor, LineTransportFactory? transportFactory = null) : IAgentProvider
{
    public const string ProviderId = "codex";
    private readonly LineTransportFactory _factory = transportFactory ?? (o => new ProcessLineTransport(ProcessHost.Start(o)));
    private IReadOnlyList<ModelInfo>? _models;
    private static readonly TimeSpan RpcTimeout = TimeSpan.FromSeconds(45);

    public string Id => ProviderId;
    public string DisplayName => "Codex";

    public ProviderCapabilities Capabilities { get; } = new()
    {
        Streaming = Support.Supported, SessionResume = Support.Supported, Interrupt = Support.Supported, HostApprovals = Support.Supported,
        ModelDiscovery = Support.Supported, Effort = Support.Supported, McpClient = Support.NotVerified, UsageReporting = Support.Supported,
        ReasoningSummaries = Support.NotVerified, OsSandbox = Support.Supported,
        Notes = "Verified with codex-cli 0.179.0 app-server (experimental upstream) on Windows. Attaching the orchestrator MCP server to Codex (Codex as coordinator) is not verified and not offered.",
    };

    public EffectivePolicy DescribeEffectivePolicy(PermissionPolicy policy) => CodexPolicy.Describe(policy);

    private ResolvedExecutable ResolveOrThrow() => ExecutableResolver.Resolve(options.ExecutablePath)
        ?? throw new ProviderException(ProviderErrorKind.ExecutableNotFound, $"Codex executable not found: '{options.ExecutablePath}'. Set the path in Settings > Providers.");

    private CodexRpc StartServer(string cwd) => new(_factory(new ProcessHostOptions { Executable = ResolveOrThrow(), Arguments = ["app-server"], WorkingDirectory = cwd }));

    private static async Task InitializeAsync(CodexRpc rpc, CancellationToken ct)
    {
        await rpc.RequestAsync("initialize", new JsonObject { ["clientInfo"] = new JsonObject { ["name"] = "agentworkspace", ["title"] = "Agent Workspace", ["version"] = "0.1.0" } }, RpcTimeout, ct).ConfigureAwait(false);
        await rpc.NotifyAsync("initialized").ConfigureAwait(false);
    }

    public async Task<ProviderStatus> GetStatusAsync(CancellationToken ct)
    {
        var exe = ExecutableResolver.Resolve(options.ExecutablePath);
        if (exe == null) return new ProviderStatus(false, null, null, null, null, $"Executable not found: {options.ExecutablePath}");
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        try
        {
            var (vc, vo, ve) = await ProcessHost.RunAsync(exe, ["--version"], home, TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
            if (vc != 0) return new ProviderStatus(true, exe.DisplayPath, null, null, null, "codex --version failed: " + ve.Trim());
            await using var rpc = StartServer(home);
            await InitializeAsync(rpc, ct).ConfigureAwait(false);
            var acct = await rpc.RequestAsync("account/read", new JsonObject(), RpcTimeout, ct).ConfigureAwait(false);
            if (acct.TryGetProperty("account", out var a) && a.ValueKind == JsonValueKind.Object)
                return new ProviderStatus(true, exe.DisplayPath, vo.Trim(), true, $"{CodexEventMapper.Str(a, "type")} {CodexEventMapper.Str(a, "planType")}".Trim(), null);
            return new ProviderStatus(true, exe.DisplayPath, vo.Trim(), false, "not logged in", "Not logged in. Run `codex login` in a terminal.");
        }
        catch (ProviderException ex) { return new ProviderStatus(true, exe.DisplayPath, null, null, null, ex.Message); }
    }

    public async Task<IReadOnlyList<ModelInfo>> ListModelsAsync(CancellationToken ct)
    {
        if (_models != null) return _models;
        await using var rpc = StartServer(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        await InitializeAsync(rpc, ct).ConfigureAwait(false);
        var list = new List<ModelInfo>();
        string? cursor = null;
        for (var page = 0; page < 20; page++)
        {
            var p = new JsonObject();
            if (cursor != null) p["cursor"] = cursor;
            var r = await rpc.RequestAsync("model/list", p, RpcTimeout, ct).ConfigureAwait(false);
            if (r.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
                foreach (var m in data.EnumerateArray())
                {
                    if (m.TryGetProperty("hidden", out var h) && h.ValueKind == JsonValueKind.True) continue;
                    var efforts = m.TryGetProperty("supportedReasoningEfforts", out var se) && se.ValueKind == JsonValueKind.Array
                        ? se.EnumerateArray().Select(x => CodexEventMapper.Str(x, "reasoningEffort")).Where(x => x.Length > 0).ToList() : [];
                    var id = CodexEventMapper.Str(m, "model") is { Length: > 0 } mid ? mid : CodexEventMapper.Str(m, "id");
                    list.Add(new ModelInfo(id, CodexEventMapper.Str(m, "displayName"), null, efforts, CodexEventMapper.Str(m, "defaultReasoningEffort") is { Length: > 0 } de ? de : null,
                        m.TryGetProperty("isDefault", out var d) && d.ValueKind == JsonValueKind.True, CodexEventMapper.Str(m, "description")));
                }
            cursor = CodexEventMapper.Str(r, "nextCursor");
            if (string.IsNullOrEmpty(cursor)) break;
        }
        return _models = list;
    }

    public async Task<IAgentSession> StartSessionAsync(SessionOptions o, CancellationToken ct)
    {
        if (o.Permissions.Read == PermissionLevel.Deny)
            throw new ProviderException(ProviderErrorKind.PolicyUnenforceable, "Codex cannot enforce a read denial; the session was not started.");
        if (o.OrchestratorMcp != null && o.Permissions.Delegation != PermissionLevel.Deny)
            throw new ProviderException(ProviderErrorKind.Unsupported, "Codex as coordinator is not supported: attaching the orchestrator tools to Codex has not been verified.");
        if (!Directory.Exists(o.WorkingDirectory)) throw new ProviderException(ProviderErrorKind.Other, $"Working directory does not exist: {o.WorkingDirectory}");
        var rpc = StartServer(o.WorkingDirectory);
        try { return await CodexSession.CreateAsync(rpc, o, redactor, options.DisableUserMcpServers, ct).ConfigureAwait(false); }
        catch { await rpc.DisposeAsync().ConfigureAwait(false); throw; }
    }
}
