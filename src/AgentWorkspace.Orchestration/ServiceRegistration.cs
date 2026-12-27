using AgentWorkspace.Core.Abstractions;
using AgentWorkspace.Infrastructure;
using AgentWorkspace.Mcp;
using AgentWorkspace.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace AgentWorkspace.Orchestration;

public static class ServiceRegistration
{
    /// <summary>Registers persistence, MCP bridge and orchestration. Providers and INotificationSink are registered by the host.</summary>
    public static IServiceCollection AddAgentWorkspace(this IServiceCollection s, string databasePath)
    {
        s.TryAddSingleton<IClock, SystemClock>();
        s.TryAddSingleton<SecretRedactor>();
        s.TryAddSingleton<ISecretRedactor>(sp => sp.GetRequiredService<SecretRedactor>());
        s.AddSingleton(new Database(databasePath));
        s.AddSingleton<IProjectStore, ProjectStore>();
        s.AddSingleton<IAgentStore, AgentStore>();
        s.AddSingleton<ISessionStore, SessionStore>();
        s.AddSingleton<ITaskStore, TaskStore>();
        s.AddSingleton<IApprovalStore, ApprovalStore>();
        s.AddSingleton<INotificationStore, NotificationStore>();
        s.AddSingleton<ISettingsStore, SettingsStore>();
        s.TryAddSingleton<OrchestrationOptions>();
        s.AddSingleton<OrchestrationEvents>();
        s.AddSingleton<GitReader>();
        s.AddSingleton<ProviderRegistry>();
        s.AddSingleton<IProviderRegistry>(sp => sp.GetRequiredService<ProviderRegistry>());
        s.AddSingleton<ProviderLimitTracker>();
        s.AddSingleton<LiveSessionManager>();
        s.AddSingleton<SessionCleanup>();
        s.AddSingleton<TaskScheduler>();
        s.AddSingleton<WorkflowEngine>();
        s.AddSingleton(sp => new Lazy<WorkflowEngine>(sp.GetRequiredService<WorkflowEngine>));
        s.AddSingleton<OrchestratorToolHandler>();
        s.AddSingleton<IMcpToolHandler>(sp => sp.GetRequiredService<OrchestratorToolHandler>());
        s.AddSingleton(sp => new McpServer(sp.GetRequiredService<IMcpToolHandler>(), sp.GetRequiredService<ILogger<McpServer>>()));
        s.AddSingleton<AppRuntime>();
        return s;
    }
}

/// <summary>Startup/shutdown sequencing shared by the desktop host and the tests.</summary>
public sealed class AppRuntime(Database db, McpServer mcp, TaskScheduler scheduler, WorkflowEngine engine, LiveSessionManager live, IAgentStore agents, IApprovalStore approvals, ISettingsStore settings)
{
    public int RecoveredTasks { get; private set; }

    /// <param name="afterDatabaseReady">Runs once the database is open and before anything is recovered or dispatched (e.g. to apply settings).</param>
    public async Task StartAsync(bool seedDefaults = true, Func<Task>? afterDatabaseReady = null)
    {
        await db.InitializeAsync().ConfigureAwait(false);
        if (afterDatabaseReady != null) await afterDatabaseReady().ConfigureAwait(false);
        if (seedDefaults) await DefaultTeams.SeedAsync(agents, settings).ConfigureAwait(false);
        // Approvals of a previous process can never be answered; they are marked stale, not replayed.
        await approvals.MarkAllPendingStaleAsync().ConfigureAwait(false);
        RecoveredTasks = await scheduler.RecoverAsync().ConfigureAwait(false);
        mcp.Start();
        await scheduler.StartAsync().ConfigureAwait(false);
    }

    public async Task StopAsync()
    {
        await engine.DisposeAsync().ConfigureAwait(false);
        await scheduler.DisposeAsync().ConfigureAwait(false);
        await live.DisposeAsync().ConfigureAwait(false);
        await mcp.DisposeAsync().ConfigureAwait(false);
        await db.DisposeAsync().ConfigureAwait(false);
    }
}
