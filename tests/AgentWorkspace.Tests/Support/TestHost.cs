using AgentWorkspace.Core.Abstractions;
using AgentWorkspace.Core.Domain;
using AgentWorkspace.Core.Permissions;
using AgentWorkspace.Core.Providers;
using AgentWorkspace.Core.Tasks;
using AgentWorkspace.Infrastructure;
using AgentWorkspace.Mcp;
using AgentWorkspace.Orchestration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AgentWorkspace.Tests.Support;

public sealed class CollectingSink : INotificationSink
{
    public List<(NotificationSeverity Severity, string Title, string Detail)> Items { get; } = [];
    public void Notify(NotificationSeverity severity, string title, string detail = "", string source = "") { lock (Items) Items.Add((severity, title, detail)); }
}

/// <summary>Full orchestration stack (real SQLite, real loopback MCP server, real scheduler) with mock providers.</summary>
public sealed class TestHost : IAsyncDisposable
{
    public ServiceProvider Services { get; }
    public MockProvider Coordinator { get; } = new("mockc");
    public MockProvider Worker { get; } = new("mockw");
    /// <summary>Second worker provider, for fallback chains. No seeded agent uses it.</summary>
    public MockProvider Worker2 { get; } = new("mockw2");
    public CollectingSink Sink { get; } = new();
    public string DbPath { get; }
    public string Root { get; }
    public Project Project { get; private set; } = null!;
    public AgentDefinition CoordinatorAgent { get; private set; } = null!;

    public ITaskStore Tasks => Services.GetRequiredService<ITaskStore>();
    public WorkflowEngine Engine => Services.GetRequiredService<WorkflowEngine>();
    public AgentWorkspace.Orchestration.TaskScheduler Scheduler => Services.GetRequiredService<AgentWorkspace.Orchestration.TaskScheduler>();
    public McpServer Mcp => Services.GetRequiredService<McpServer>();
    public OrchestrationOptions Options => Services.GetRequiredService<OrchestrationOptions>();
    public LiveSessionManager Live => Services.GetRequiredService<LiveSessionManager>();
    public ISessionStore Sessions => Services.GetRequiredService<ISessionStore>();

    private TestHost(string? dbPath, string? root, Action<OrchestrationOptions>? configure, MockProvider? coordinator, MockProvider? worker, Action<IServiceCollection>? services)
    {
        Root = root ?? NewDir("proj");
        DbPath = dbPath ?? Path.Combine(NewDir("db"), "aw.db");
        if (coordinator != null) Coordinator = coordinator;
        if (worker != null) Worker = worker;
        var options = new OrchestrationOptions();
        configure?.Invoke(options);
        var s = new ServiceCollection();
        s.AddLogging(b => b.SetMinimumLevel(LogLevel.Error));
        s.AddSingleton(options);
        s.AddAgentWorkspace(DbPath);
        s.AddSingleton<INotificationSink>(Sink);
        s.AddSingleton<IAgentProvider>(Coordinator);
        s.AddSingleton<IAgentProvider>(Worker);
        s.AddSingleton<IAgentProvider>(Worker2);
        services?.Invoke(s);
        Services = s.BuildServiceProvider();
    }

    public static string NewDir(string name)
    {
        var d = Path.Combine(Path.GetTempPath(), "aw-tests", name + "-" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(d);
        return PathCanonicalizer.Canonicalize(d);
    }

    public static async Task<TestHost> StartAsync(Action<OrchestrationOptions>? configure = null, string? dbPath = null, string? root = null, MockProvider? coordinator = null, MockProvider? worker = null, bool seed = true, Action<IServiceCollection>? services = null)
    {
        var h = new TestHost(dbPath, root, configure, coordinator, worker, services);
        await h.Services.GetRequiredService<AppRuntime>().StartAsync(seedDefaults: false);
        if (seed) await h.SeedAsync(); else await h.LoadAsync();
        return h;
    }

    public AgentDefinition Agent(string id, PermissionPolicy? p = null, int maxConcurrency = 4, string provider = "mockw") =>
        new() { Id = id, Name = id, ProviderId = provider, RoleType = AgentRoleType.Worker, Permissions = p ?? PermissionPolicy.Writer with { Commands = PermissionLevel.Allow }, MaxConcurrency = maxConcurrency };

    private async Task SeedAsync()
    {
        var agents = Services.GetRequiredService<IAgentStore>();
        CoordinatorAgent = new AgentDefinition { Id = "coord", Name = "coord", ProviderId = "mockc", RoleType = AgentRoleType.Coordinator, Permissions = PermissionPolicy.Coordinator };
        await agents.UpsertAgentAsync(CoordinatorAgent);
        foreach (var id in new[] { "dev", "dev2", "qa" }) await agents.UpsertAgentAsync(Agent(id, id == "qa" ? PermissionPolicy.Verifier : null));
        await agents.UpsertTeamAsync(new TeamDefinition { Id = "team", Name = "team", CoordinatorAgentId = "coord", MemberAgentIds = ["coord", "dev", "dev2", "qa"] });
        Project = await AddProjectAsync("proj", Root);
    }

    private async Task LoadAsync()
    {
        CoordinatorAgent = (await Services.GetRequiredService<IAgentStore>().GetAgentAsync("coord"))!;
        Project = (await Services.GetRequiredService<IProjectStore>().GetAsync("proj"))!;
    }

    public async Task<Project> AddProjectAsync(string id, string dir, params string[] additional)
    {
        var now = DateTimeOffset.UtcNow;
        var p = new Project { Id = id, Name = id, PrimaryDirectory = dir, AdditionalDirectories = additional, TeamId = "team", CreatedAt = now, LastOpenedAt = now };
        await Services.GetRequiredService<IProjectStore>().UpsertAsync(p);
        return p;
    }

    /// <summary>Creates a coordinator session plus workflow and an MCP token scoped to it (as the engine does for a live coordinator).</summary>
    public async Task<(AgentSessionRecord Session, WorkflowRecord Workflow, string Token)> OpenCoordinatorAsync(Project? project = null)
    {
        project ??= Project;
        var session = await Engine.CreateSessionAsync(project, CoordinatorAgent, SessionKind.Coordinator);
        var wf = await Engine.GetOrCreateWorkflowAsync(session);
        var token = Mcp.RegisterScope(new McpScope(session.Id, project.Id, CoordinatorAgent.Id, true, OrchestratorTools.CoordinatorToolNames));
        return (session, wf, token);
    }

    public Task<System.Text.Json.Nodes.JsonObject> CallAsync(string token, string tool, System.Text.Json.Nodes.JsonObject args) => MockSession.McpCallAsync(Mcp.Url, token, tool, args);

    public static async Task<T> EventuallyAsync<T>(Func<Task<T>> probe, Func<T, bool> ok, int timeoutMs = 15000, string? what = null)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        T last = default!;
        while (DateTime.UtcNow < deadline)
        {
            last = await probe();
            if (ok(last)) return last;
            await Task.Delay(20);
        }
        Assert.Fail($"Timed out waiting for {what ?? "condition"}; last value: {last}");
        return last;
    }

    public Task<TaskRecord> WaitForStateAsync(string taskId, params TaskState[] states) =>
        EventuallyAsync(async () => (await Tasks.GetTaskAsync(taskId))!, t => states.Contains(t.State), what: $"task {taskId} in [{string.Join(",", states)}]");

    public async ValueTask DisposeAsync()
    {
        await Services.GetRequiredService<AppRuntime>().StopAsync();
        await Services.DisposeAsync();
    }
}
