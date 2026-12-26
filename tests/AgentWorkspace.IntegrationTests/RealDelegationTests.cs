using AgentWorkspace.Core.Abstractions;
using AgentWorkspace.Core.Domain;
using AgentWorkspace.Core.Permissions;
using AgentWorkspace.Core.Providers;
using AgentWorkspace.Core.Tasks;
using AgentWorkspace.Infrastructure;
using AgentWorkspace.Orchestration;
using AgentWorkspace.Providers.Claude;
using AgentWorkspace.Providers.Codex;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AgentWorkspace.IntegrationTests;

public sealed class CollectingSink : INotificationSink
{
    public List<string> Items { get; } = [];
    public void Notify(NotificationSeverity severity, string title, string detail = "", string source = "") { lock (Items) Items.Add($"{severity}: {title} — {detail}"); }
}

/// <summary>Milestone 5 acceptance: a REAL Claude coordinator delegates a REAL Codex task through the MCP bridge and continues automatically.</summary>
public class RealDelegationTests
{
    [Fact]
    public async Task Claude_coordinator_delegates_to_codex_worker_and_continues_without_manual_prompting()
    {
        Real.Require();
        var dir = Real.TempDir("deleg");
        var sink = new CollectingSink();
        var services = new ServiceCollection();
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Warning));
        services.AddAgentWorkspace(Path.Combine(Real.TempDir("deleg-db"), "aw.db"));
        services.AddSingleton<INotificationSink>(sink);
        services.AddSingleton<IAgentProvider>(sp => new ClaudeProvider(new ClaudeProviderOptions { SettingSources = "" }, sp.GetRequiredService<ISecretRedactor>()));
        services.AddSingleton<IAgentProvider>(sp => new CodexProvider(new CodexProviderOptions(), sp.GetRequiredService<ISecretRedactor>()));
        await using var sp = services.BuildServiceProvider();
        var runtime = sp.GetRequiredService<AppRuntime>();
        await runtime.StartAsync(seedDefaults: false);
        try
        {
            var agents = sp.GetRequiredService<IAgentStore>();
            var codexModels = await sp.GetRequiredService<IProviderRegistry>().Find("codex")!.ListModelsAsync(default);
            var codexModel = codexModels.FirstOrDefault(m => m.Id == Environment.GetEnvironmentVariable("AW_CODEX_MODEL")) ?? codexModels.First(m => m.IsDefault);
            var coordinator = new AgentDefinition { Id = "coord", Name = "Coordinator", ProviderId = "claude", Model = "haiku", Effort = "low", RoleType = AgentRoleType.Coordinator, Permissions = PermissionPolicy.Coordinator, Prompt = "You coordinate. Always delegate file changes to the Developer." };
            var developer = new AgentDefinition { Id = "dev", Name = "Developer", ProviderId = "codex", Model = codexModel.Id, Effort = codexModel.SupportedEfforts.Contains("low") ? "low" : "", RoleType = AgentRoleType.Worker, Permissions = PermissionPolicy.Writer with { Commands = PermissionLevel.Allow }, Prompt = "You implement small changes exactly as instructed." };
            await agents.UpsertAgentAsync(coordinator); await agents.UpsertAgentAsync(developer);
            await agents.UpsertTeamAsync(new TeamDefinition { Id = "team", Name = "Test", CoordinatorAgentId = "coord", MemberAgentIds = ["coord", "dev"] });
            var now = DateTimeOffset.UtcNow;
            var project = new Project { Id = "proj", Name = "Delegation test", PrimaryDirectory = dir, TeamId = "team", CreatedAt = now, LastOpenedAt = now };
            await sp.GetRequiredService<IProjectStore>().UpsertAsync(project);

            var engine = sp.GetRequiredService<WorkflowEngine>();
            var store = sp.GetRequiredService<ITaskStore>();
            var session = await engine.CreateSessionAsync(project, coordinator, SessionKind.Coordinator);
            var userMessages = 0;
            sp.GetRequiredService<OrchestrationEvents>().MessageAppended += m => { if (m.Role == MessageRole.User) Interlocked.Increment(ref userMessages); };

            engine.SendUserMessage(session.Id, "Delegate this to the Developer agent as a write task: create a file named hello.txt containing exactly the text hi in the project directory. Do not wait with a tool; end your turn after delegating. When the result arrives, call complete_workflow with a one-line summary.");

            WorkflowRecord? wf = null;
            var deadline = DateTimeOffset.UtcNow.AddMinutes(6);
            while (DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(1000, TestContext.Current.CancellationToken);
                wf = (await store.ListOpenWorkflowsAsync()).FirstOrDefault(w => w.CoordinatorSessionId == session.Id) ?? wf;
                if (wf != null)
                {
                    var current = await store.GetWorkflowAsync(wf.Id);
                    var busy = sp.GetRequiredService<LiveSessionManager>().IsBusy(session.Id);
                    if (!busy && (current!.State == WorkflowState.Completed || WorkflowEngine.IsHardStop(current))) { wf = current; break; }
                }
            }
            var messages = await sp.GetRequiredService<ISessionStore>().ListMessagesAsync(session.Id);
            var transcript = string.Join("\n", messages.Select(m => $"[{m.Role}/{m.Kind}] {m.Text[..Math.Min(m.Text.Length, 600)]}")) + "\nNOTIFICATIONS:\n" + string.Join("\n", sink.Items);
            Assert.True(wf != null, "no workflow was created\n" + transcript);
            var tasks = await store.ListTasksAsync(wf!.Id);
            var diag = $"workflow={wf.State} reason={wf.StopReason} tasks=[{string.Join(", ", tasks.Select(t => $"{t.Title}:{t.State}:{t.StateReason}"))}]\n{transcript}";

            Assert.True(wf.State == WorkflowState.Completed, diag);
            var task = Assert.Single(tasks);
            Assert.Equal(TaskState.Completed, task.State);
            Assert.Equal("dev", task.AgentId);
            Assert.True(File.Exists(Path.Combine(dir, "hello.txt")), diag);
            Assert.Equal("hi", File.ReadAllText(Path.Combine(dir, "hello.txt")).Trim());
            var deliveries = await store.ListDeliveriesAsync(wf.Id);
            Assert.All(deliveries, d => Assert.Equal(DeliveryState.Delivered, d.State));
            Assert.Equal(1, userMessages); // the user typed exactly once; continuation was automatic
            Assert.Contains(messages, m => m.Role == MessageRole.Orchestrator && m.Kind == "task_results");
            // The worker ran as a separate provider session with its own provider thread id.
            var worker = await sp.GetRequiredService<ISessionStore>().GetSessionAsync(task.WorkerSessionId!);
            Assert.Equal("codex", worker!.ProviderId);
            Assert.False(string.IsNullOrEmpty(worker.ProviderSessionId));
        }
        finally { await runtime.StopAsync(); }
    }
}
