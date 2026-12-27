using System.Text.Json;
using System.Text.Json.Nodes;
using AgentWorkspace.Core.Abstractions;
using AgentWorkspace.Core.Permissions;
using AgentWorkspace.Core.Providers;
using AgentWorkspace.Infrastructure;

namespace AgentWorkspace.Providers.OpenCode;

public sealed class OpenCodeProviderOptions
{
    public string ExecutablePath { get; set; } = "opencode";
    /// <summary>Holds the generated config file of each running process.</summary>
    public string ConfigDirectory { get; set; } = "";
    /// <summary>How long a custom endpoint's models may take to appear after a session has started.</summary>
    public TimeSpan ModelWait { get; set; } = TimeSpan.FromSeconds(10);
    /// <summary>How long a custom endpoint may take to answer when it is asked why it offers no models.</summary>
    public TimeSpan EndpointTimeout { get; set; } = TimeSpan.FromSeconds(5);
    /// <summary>How long OpenCode may take to end a turn that the adapter cancelled because of a usage limit.</summary>
    public TimeSpan CancelGrace { get; set; } = TurnPump.InterruptGrace;
}

/// <summary>OpenCode adapter using the Agent Client Protocol (<c>opencode acp</c>) over stdio.</summary>
/// <param name="endpoint">Set for a custom endpoint: the provider then offers only that endpoint's models. Null uses the user's own OpenCode configuration.</param>
/// <param name="customIds">IDs of all custom endpoints, whose models the built-in provider leaves out.</param>
public sealed class OpenCodeProvider(OpenCodeProviderOptions options, ISecretRedactor redactor, OpenCodeEndpoint? endpoint = null,
    Func<IReadOnlyCollection<string>>? customIds = null, LineTransportFactory? transportFactory = null) : IAgentProvider
{
    public const string ProviderId = "opencode";
    private readonly LineTransportFactory _factory = transportFactory ?? (o => new ProcessLineTransport(ProcessHost.Start(o)));
    private IReadOnlyList<ModelInfo>? _models;
    private bool _keyRegistered;

    private static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    public string Id => endpoint?.Id ?? ProviderId;
    public string DisplayName => endpoint?.Name ?? "OpenCode";

    public ProviderCapabilities Capabilities { get; } = new()
    {
        // Each "Supported" is proven by a test in RealOpenCodeTests; docs/PROVIDERS.md names them.
        Streaming = Support.Supported, SessionResume = Support.Supported, Interrupt = Support.Supported, HostApprovals = Support.Supported,
        ModelDiscovery = Support.Supported, Effort = Support.NotVerified, McpClient = Support.Supported, UsageReporting = Support.Supported,
        ReasoningSummaries = Support.Supported, OsSandbox = Support.Unsupported,
        Notes = "Verified with OpenCode 2.6.7 (opencode acp) and a fake model on localhost, not with a real model or login. " +
            "The project's own OpenCode configuration is not loaded, because it could override the permissions set here: " +
            "no AGENTS.md or CLAUDE.md, no opencode.json (with its instructions, providers and models) and no .opencode directory, " +
            "and so no commands, agents, skills or MCP servers of the project.",
    };

    public EffectivePolicy DescribeEffectivePolicy(PermissionPolicy policy) => OpenCodePolicy.Describe(policy);

    /// <summary>Starts <c>opencode acp</c> with its own config file. <paramref name="name"/> must be unique per process. The caller deletes the file after disposing the process.</summary>
    private (AcpRpc Rpc, string ConfigPath) StartServer(string cwd, string name, PermissionPolicy? policy)
    {
        var exe = ExecutableResolver.Resolve(options.ExecutablePath)
            ?? throw new ProviderException(ProviderErrorKind.ExecutableNotFound, $"OpenCode executable not found: '{options.ExecutablePath}'. Set the path in Settings > Providers.");
        var configPath = Path.GetFullPath(Path.Combine(options.ConfigDirectory, name + ".json"));
        var env = new Dictionary<string, string?>
        {
            ["OPENCODE_CONFIG"] = configPath,
            // Project configuration is applied after the file above and could replace its rules for the build agent.
            // 2.6.7 reads the first name and falls back to the second, so a value the user set for the first must not win.
            ["OPENCODE_CONFIG_PROJECT_DISABLE"] = "1", ["OPENCODE_DISABLE_PROJECT_CONFIG"] = "1",
            // Applied after the file as well. Null keeps the child from inheriting it.
            ["OPENCODE_CONFIG_CONTENT"] = null,
        };
        if (endpoint != null)
        {
            if (!_keyRegistered) { (redactor as SecretRedactor)?.Register(endpoint.ApiKey); _keyRegistered = true; }
            env[OpenCodeConfig.KeyVariable(endpoint.Id)] = endpoint.ApiKey;
        }
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(configPath)!);
            File.WriteAllText(configPath, OpenCodeConfig.Build(endpoint, policy).ToJsonString());
            return (new AcpRpc(_factory(new ProcessHostOptions { Executable = exe, Arguments = ["acp"], WorkingDirectory = cwd, Environment = env })), configPath);
        }
        catch (Exception ex)
        {
            OpenCodeSession.DeleteConfig(configPath);
            if (ex is IOException or UnauthorizedAccessException) throw new ProviderException(ProviderErrorKind.Other, $"Could not write the OpenCode configuration: {ex.Message}", ex);
            throw;
        }
    }

    public async Task<ProviderStatus> GetStatusAsync(CancellationToken ct)
    {
        var exe = ExecutableResolver.Resolve(options.ExecutablePath);
        if (exe == null) return new ProviderStatus(false, null, null, null, null, $"Executable not found: {options.ExecutablePath}");
        string? version = null;
        try
        {
            var (vc, vo, ve) = await ProcessHost.RunAsync(exe, ["--version"], Home, TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
            if (vc != 0) return new ProviderStatus(true, exe.DisplayPath, null, null, null, "opencode --version failed: " + ve.Trim());
            version = vo.Trim();
            var models = await FetchModelsAsync(ct).ConfigureAwait(false);
            return endpoint != null && models.Count == 0
                ? new ProviderStatus(true, exe.DisplayPath, version, false, "no models", endpoint.NoModels)
                : new ProviderStatus(true, exe.DisplayPath, version, true, $"{models.Count} models", null);
        }
        catch (ProviderException ex) { return new ProviderStatus(true, exe.DisplayPath, version, null, null, ex.Message); }
    }

    public async Task<IReadOnlyList<ModelInfo>> ListModelsAsync(CancellationToken ct) => _models ?? await FetchModelsAsync(ct).ConfigureAwait(false);

    /// <summary>Reads the models from a throwaway session.</summary>
    private async Task<IReadOnlyList<ModelInfo>> FetchModelsAsync(CancellationToken ct)
    {
        var (rpc, configPath) = StartServer(Home, Guid.NewGuid().ToString("N"), null);
        var updates = new OpenCodeOptionUpdates();
        rpc.OnNotification = updates.Add;
        rpc.OnClosed = message => updates.Close(redactor.Redact(message));
        try
        {
            await OpenCodeSession.InitializeAsync(rpc, redactor, ct).ConfigureAwait(false);
            var session = await OpenCodeSession.CallAsync(rpc, "session/new", new JsonObject { ["cwd"] = Home, ["mcpServers"] = new JsonArray() }, redactor, ct).ConfigureAwait(false);
            var configOptions = OpenCodeEventMapper.Prop(session, "configOptions");
            if (endpoint != null) configOptions = await updates.WaitForModelsAsync(configOptions, endpoint, "", options.ModelWait, ct).ConfigureAwait(false);
            var models = ReadModels(configOptions);
            // An empty list is not kept: the endpoint may just be down.
            _models = models.Count > 0 ? models : null;
            try { await OpenCodeSession.CallAsync(rpc, "session/delete", new JsonObject { ["sessionId"] = OpenCodeEventMapper.Str(session, "sessionId") }, redactor, ct).ConfigureAwait(false); }
            catch (ProviderException) { /* an empty session stays in OpenCode's list */ }
            return models;
        }
        finally
        {
            try { await rpc.DisposeAsync().ConfigureAwait(false); }
            finally { OpenCodeSession.DeleteConfig(configPath); }
        }
    }

    private List<ModelInfo> ReadModels(JsonElement configOptions)
    {
        var option = OpenCodeSession.ConfigOption(configOptions, "model");
        var current = OpenCodeEventMapper.Str(option, "currentValue");
        var efforts = OpenCodeSession.OptionValues(OpenCodeSession.ConfigOption(configOptions, "effort")).Select(e => e.Value).Where(e => e is not ("" or "default")).ToList();
        var prefix = endpoint == null ? "" : endpoint.Id + "/";
        var hidden = endpoint == null ? customIds?.Invoke() ?? [] : [];
        return [.. OpenCodeSession.OptionValues(option)
            .Where(m => m.Value.Length > prefix.Length && m.Value.StartsWith(prefix, StringComparison.Ordinal) && !hidden.Contains(m.Value.Split('/')[0]))
            .Select(m => new ModelInfo(m.Value[prefix.Length..], m.Name, null, efforts, null, m.Value == current))];
    }

    public async Task<IAgentSession> StartSessionAsync(SessionOptions o, CancellationToken ct)
    {
        if (!Directory.Exists(o.WorkingDirectory)) throw new ProviderException(ProviderErrorKind.Other, $"Working directory does not exist: {o.WorkingDirectory}");
        if (OpenCodeSession.Orchestrator(o) is { } mcp) (redactor as SecretRedactor)?.Register(mcp.BearerToken);
        var model = endpoint == null || o.Model.Length == 0 ? o.Model : $"{endpoint.Id}/{o.Model}";
        // Processes of one session can overlap (a restart while the old one closes). Each needs its own file: without it OpenCode would not ask for permission.
        var (rpc, configPath) = StartServer(o.WorkingDirectory, $"{o.LocalSessionId}-{Guid.NewGuid():N}", o.Permissions);
        try { return await OpenCodeSession.CreateAsync(rpc, o, model, configPath, endpoint, options, redactor, ct).ConfigureAwait(false); }
        catch
        {
            try { await rpc.DisposeAsync().ConfigureAwait(false); }
            finally { OpenCodeSession.DeleteConfig(configPath); }
            throw;
        }
    }
}
