using System.Text.Json;
using System.Text.Json.Nodes;
using AgentWorkspace.Core.Abstractions;
using AgentWorkspace.Core.Permissions;
using AgentWorkspace.Core.Providers;
using AgentWorkspace.Infrastructure;

namespace AgentWorkspace.Providers.Claude;

public sealed class ClaudeProviderOptions
{
    public string ExecutablePath { get; set; } = "claude";
    /// <summary>Value for --setting-sources. Default excludes user-level settings so globally installed plugins/hooks do not alter orchestrated sessions; project instructions still load.</summary>
    public string SettingSources { get; set; } = "project,local";
}

/// <summary>Claude Code adapter using the documented non-interactive stream-json interface and the existing CLI login.</summary>
public sealed class ClaudeProvider(ClaudeProviderOptions options, ISecretRedactor redactor, LineTransportFactory? transportFactory = null) : IAgentProvider
{
    public const string ProviderId = "claude";
    private const string TokenEnvVar = "AGENTWORKSPACE_MCP_TOKEN";
    private readonly LineTransportFactory _factory = transportFactory ?? (o => new ProcessLineTransport(ProcessHost.Start(o)));
    private IReadOnlyList<ModelInfo>? _models;

    public string Id => ProviderId;
    public string DisplayName => "Claude Code";

    public ProviderCapabilities Capabilities { get; } = new()
    {
        Streaming = Support.Supported, SessionResume = Support.Supported, Interrupt = Support.Supported, HostApprovals = Support.Supported,
        ModelDiscovery = Support.Supported, Effort = Support.Supported, McpClient = Support.Supported, UsageReporting = Support.Supported,
        ReasoningSummaries = Support.NotVerified, OsSandbox = Support.NotVerified,
        Notes = "Verified with Claude Code 2.1.358 on Windows. Thinking blocks arrived with empty text in tests, so reasoning summaries are shown only when the CLI returns text.",
    };

    public EffectivePolicy DescribeEffectivePolicy(PermissionPolicy policy) => ClaudePolicy.Describe(policy);

    private ResolvedExecutable ResolveOrThrow() => ExecutableResolver.Resolve(options.ExecutablePath)
        ?? throw new ProviderException(ProviderErrorKind.ExecutableNotFound, $"Claude Code executable not found: '{options.ExecutablePath}'. Set the path in Settings > Providers.");

    public async Task<ProviderStatus> GetStatusAsync(CancellationToken ct)
    {
        var exe = ExecutableResolver.Resolve(options.ExecutablePath);
        if (exe == null) return new ProviderStatus(false, null, null, null, null, $"Executable not found: {options.ExecutablePath}");
        try
        {
            var cwd = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var (vc, vo, ve) = await ProcessHost.RunAsync(exe, ["--version"], cwd, TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
            if (vc != 0) return new ProviderStatus(true, exe.DisplayPath, null, null, null, "claude --version failed: " + ve.Trim());
            var (ac, ao, _) = await ProcessHost.RunAsync(exe, ["auth", "status"], cwd, TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
            bool? loggedIn = null; string? desc = null;
            try
            {
                using var doc = JsonDocument.Parse(ao);
                var r = doc.RootElement;
                loggedIn = r.TryGetProperty("loggedIn", out var li) && li.ValueKind == JsonValueKind.True;
                desc = $"{ClaudeEventMapper.Str(r, "authMethod")} {ClaudeEventMapper.Str(r, "subscriptionType")}".Trim();
            }
            catch (JsonException) { desc = ac == 0 ? "auth status output not recognized" : "not logged in"; if (ac != 0) loggedIn = false; }
            return new ProviderStatus(true, exe.DisplayPath, vo.Trim(), loggedIn, desc, loggedIn == false ? "Not logged in. Run `claude auth login` in a terminal." : null);
        }
        catch (ProviderException ex) { return new ProviderStatus(false, exe.DisplayPath, null, null, null, ex.Message); }
    }

    /// <summary>Reads the model list from the CLI's `initialize` control response. No model request is made.</summary>
    public async Task<IReadOnlyList<ModelInfo>> ListModelsAsync(CancellationToken ct)
    {
        if (_models != null) return _models;
        var exe = ResolveOrThrow();
        await using var t = _factory(new ProcessHostOptions
        {
            Executable = exe, WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Arguments = ["-p", "--input-format", "stream-json", "--output-format", "stream-json", "--verbose", "--strict-mcp-config", "--setting-sources", ""],
        });
        await t.WriteLineAsync("""{"type":"control_request","request_id":"models","request":{"subtype":"initialize"}}""", ct).ConfigureAwait(false);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(45));
        try
        {
            await foreach (var line in t.Lines.ReadAllAsync(cts.Token).ConfigureAwait(false))
            {
                if (line.IsStdErr || !line.Text.Contains("control_response")) continue;
                using var doc = JsonDocument.Parse(line.Text);
                if (!doc.RootElement.TryGetProperty("response", out var resp) || !resp.TryGetProperty("response", out var inner) || !inner.TryGetProperty("models", out var models)) continue;
                var list = new List<ModelInfo>();
                foreach (var m in models.EnumerateArray())
                {
                    var efforts = m.TryGetProperty("supportedEffortLevels", out var el) && el.ValueKind == JsonValueKind.Array ? el.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToList() : [];
                    var value = ClaudeEventMapper.Str(m, "value");
                    list.Add(new ModelInfo(value, ClaudeEventMapper.Str(m, "displayName"), ClaudeEventMapper.Str(m, "resolvedModel") is { Length: > 0 } rm ? rm : null, efforts, null, value == "default", ClaudeEventMapper.Str(m, "description")));
                }
                return _models = list;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new ProviderException(ProviderErrorKind.Timeout, "Timed out waiting for Claude Code to report its models."); }
        catch (JsonException ex) { throw new ProviderException(ProviderErrorKind.Protocol, "Unrecognized initialize response from Claude Code.", ex); }
        throw new ProviderException(ProviderErrorKind.Protocol, "Claude Code exited without reporting models.");
    }

    public static IReadOnlyList<string> BuildArguments(SessionOptions o, ClaudeProviderOptions po, string sessionId, bool resume)
    {
        var args = new List<string>
        {
            "-p", "--input-format", "stream-json", "--output-format", "stream-json", "--verbose", "--include-partial-messages",
            "--permission-prompt-tool", "stdio", "--strict-mcp-config", "--setting-sources", po.SettingSources,
        };
        if (resume) { args.Add("--resume"); args.Add(sessionId); } else { args.Add("--session-id"); args.Add(sessionId); }
        if (o.Model.Length > 0) { args.Add("--model"); args.Add(o.Model); }
        if (o.Effort.Length > 0) { args.Add("--effort"); args.Add(o.Effort); }
        if (o.RolePrompt.Length > 0) { args.Add("--append-system-prompt"); args.Add(o.RolePrompt); }
        var disallowed = ClaudePolicy.DisallowedTools(o.Permissions);
        if (disallowed.Count > 0) { args.Add("--disallowedTools"); args.Add(string.Join(",", disallowed)); }
        if (o.OrchestratorMcp is { } mcp && o.Permissions.Delegation != PermissionLevel.Deny)
        {
            // The bearer token is passed through the child's environment and expanded by Claude Code; it never appears in arguments or on disk.
            var config = new JsonObject
            {
                ["mcpServers"] = new JsonObject
                {
                    [mcp.Name] = new JsonObject { ["type"] = "http", ["url"] = mcp.Url, ["headers"] = new JsonObject { ["Authorization"] = "Bearer ${" + TokenEnvVar + "}" } },
                },
            };
            args.Add("--mcp-config"); args.Add(config.ToJsonString());
        }
        foreach (var d in o.AdditionalDirectories) { args.Add("--add-dir"); args.Add(d); }
        return args;
    }

    public Task<IAgentSession> StartSessionAsync(SessionOptions o, CancellationToken ct)
    {
        var exe = ResolveOrThrow();
        if (!Directory.Exists(o.WorkingDirectory)) throw new ProviderException(ProviderErrorKind.Other, $"Working directory does not exist: {o.WorkingDirectory}");
        var resume = !string.IsNullOrEmpty(o.ResumeProviderSessionId);
        var sessionId = resume ? o.ResumeProviderSessionId! : Guid.NewGuid().ToString();
        var env = new Dictionary<string, string?>();
        if (o.OrchestratorMcp is { } mcp) { env[TokenEnvVar] = mcp.BearerToken; (redactor as SecretRedactor)?.Register(mcp.BearerToken); }
        var transport = _factory(new ProcessHostOptions { Executable = exe, Arguments = BuildArguments(o, options, sessionId, resume), WorkingDirectory = o.WorkingDirectory, Environment = env });
        return Task.FromResult<IAgentSession>(new ClaudeSession(transport, o, sessionId, redactor));
    }
}
