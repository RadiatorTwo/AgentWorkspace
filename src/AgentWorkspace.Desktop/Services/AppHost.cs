using System.Collections.Concurrent;
using AgentWorkspace.Core.Abstractions;
using AgentWorkspace.Core.Providers;
using AgentWorkspace.Desktop.ViewModels;
using AgentWorkspace.Infrastructure;
using AgentWorkspace.Orchestration;
using AgentWorkspace.Providers.Claude;
using AgentWorkspace.Providers.Codex;
using AgentWorkspace.Providers.OpenCode;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AgentWorkspace.Desktop.Services;

public interface IDialogService
{
    Task<string?> PickFolderAsync(string title);
    Task<string?> PickSaveFileAsync(string title, string suggestedName, string extension);
    Task<string?> PickOpenFileAsync(string title, string extension);
    Task<bool> ConfirmAsync(string title, string message, string confirmText = "OK");
    Task SetClipboardAsync(string text);
}

public sealed class NullDialogService : IDialogService
{
    public Task<string?> PickFolderAsync(string title) => Task.FromResult<string?>(null);
    public Task<string?> PickSaveFileAsync(string title, string suggestedName, string extension) => Task.FromResult<string?>(null);
    public Task<string?> PickOpenFileAsync(string title, string extension) => Task.FromResult<string?>(null);
    public Task<bool> ConfirmAsync(string title, string message, string confirmText = "OK") => Task.FromResult(false);
    public Task SetClipboardAsync(string text) => Task.CompletedTask;
}

/// <summary>Everything a view model may use. View models orchestrate nothing themselves; they call these services.</summary>
public sealed class AppServices(IProjectStore projects, IAgentStore agents, ISessionStore sessions, ITaskStore tasks, IApprovalStore approvals, WorkflowEngine engine,
    AgentWorkspace.Orchestration.TaskScheduler scheduler, LiveSessionManager live, OrchestrationEvents events, IProviderRegistry providers, GitReader git,
    NotificationService notifications, SettingsService settings, IUiPump pump, AppRuntime runtime, AppLog log, ProviderLimitTracker limits)
{
    public IProjectStore Projects => projects; public IAgentStore Agents => agents; public ISessionStore Sessions => sessions; public ITaskStore Tasks => tasks;
    public IApprovalStore Approvals => approvals; public WorkflowEngine Engine => engine; public AgentWorkspace.Orchestration.TaskScheduler Scheduler => scheduler;
    public LiveSessionManager Live => live; public OrchestrationEvents Events => events; public IProviderRegistry Providers => providers; public GitReader Git => git;
    public NotificationService Notifications => notifications; public SettingsService Settings => settings; public IUiPump Pump => pump; public AppRuntime Runtime => runtime; public AppLog Log => log;
    public ProviderLimitTracker Limits => limits;
    public IDialogService Dialogs { get; set; } = new NullDialogService();

    /// <summary>Runs a user-triggered action; failures become one visible notification instead of an unobserved exception.</summary>
    public async Task RunAsync(string what, Func<Task> action)
    {
        try { await action(); }
        catch (Exception ex) { notifications.Notify(AgentWorkspace.Core.Domain.NotificationSeverity.Error, what + " failed", ex.Message, "app"); log.Write("error", what + " failed: " + ex); }
    }
}

/// <summary>Bounded in-memory application log, mirrored to a redacted log file.</summary>
public sealed class AppLog(ISecretRedactor redactor, string? filePath)
{
    private readonly object _gate = new();
    public event Action<string>? Line;

    public void Write(string level, string message)
    {
        var line = $"{DateTime.Now:HH:mm:ss.fff} [{level}] {redactor.Redact(message)}";
        if (filePath != null)
        {
            lock (_gate)
            {
                try
                {
                    var info = new FileInfo(filePath);
                    if (info.Exists && info.Length > 8 * 1024 * 1024) File.Move(filePath, filePath + ".1", overwrite: true);
                    File.AppendAllText(filePath, line + Environment.NewLine);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        Line?.Invoke(line);
    }
}

internal sealed class AppLogProvider(AppLog log) : ILoggerProvider
{
    private readonly ConcurrentDictionary<string, ILogger> _loggers = new();
    public ILogger CreateLogger(string categoryName) => _loggers.GetOrAdd(categoryName, c => new L(log, c));
    public void Dispose() { }
    private sealed class L(AppLog log, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            var cat = category[(category.LastIndexOf('.') + 1)..];
            log.Write(logLevel.ToString().ToLowerInvariant(), $"{cat}: {formatter(state, exception)}{(exception == null ? "" : " | " + exception)}");
        }
    }
}

public static class AppPaths
{
    /// <summary>Per-user data directory. AGENTWORKSPACE_DATA_DIR overrides it (used by tests and portable setups).</summary>
    public static string DataDirectory()
    {
        var dir = Environment.GetEnvironmentVariable("AGENTWORKSPACE_DATA_DIR");
        if (string.IsNullOrWhiteSpace(dir))
            dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create), "AgentWorkspace");
        Directory.CreateDirectory(dir);
        return dir;
    }
}

public static class AppHost
{
    public static ServiceProvider Build(string dataDirectory, IUiPump pump, Action<IServiceCollection>? configure = null)
    {
        var s = new ServiceCollection();
        var redactor = new SecretRedactor();
        var log = new AppLog(redactor, Path.Combine(dataDirectory, "agentworkspace.log"));
        s.AddSingleton(redactor);
        s.AddSingleton<ISecretRedactor>(redactor);
        s.AddSingleton(log);
        s.AddLogging(b => { b.ClearProviders(); b.SetMinimumLevel(LogLevel.Information); b.AddProvider(new AppLogProvider(log)); });
        s.AddSingleton(pump);
        s.AddSingleton(new ClaudeProviderOptions());
        s.AddSingleton(new CodexProviderOptions());
        var openCode = new OpenCodeProviderOptions { ConfigDirectory = Path.Combine(dataDirectory, "opencode") };
        DeleteLeftoverConfigs(openCode.ConfigDirectory);
        s.AddSingleton(openCode);
        s.AddSingleton<ISecretProtector, DpapiSecretProtector>();
        s.AddSingleton<IAgentProvider>(sp => new ClaudeProvider(sp.GetRequiredService<ClaudeProviderOptions>(), sp.GetRequiredService<ISecretRedactor>()));
        s.AddSingleton<IAgentProvider>(sp => new CodexProvider(sp.GetRequiredService<CodexProviderOptions>(), sp.GetRequiredService<ISecretRedactor>()));
        // The settings are resolved on use: SettingsService itself needs the registry that holds this provider.
        s.AddSingleton<IAgentProvider>(sp => new OpenCodeProvider(sp.GetRequiredService<OpenCodeProviderOptions>(), sp.GetRequiredService<ISecretRedactor>(),
            customIds: () => sp.GetRequiredService<SettingsService>().Current.CustomEndpoints.Select(e => e.Id).ToList()));
        s.AddSingleton(new OrchestrationOptions());
        s.AddSingleton(sp => new NotificationService(sp.GetRequiredService<IUiPump>(), sp.GetRequiredService<IClock>(), sp.GetRequiredService<INotificationStore>(), line => sp.GetRequiredService<AppLog>().Write("warning", line)));
        s.AddSingleton<INotificationSink>(sp => sp.GetRequiredService<NotificationService>());
        s.AddAgentWorkspace(Path.Combine(dataDirectory, "agentworkspace.db"));
        s.AddSingleton<SettingsService>();
        s.AddSingleton<AppServices>();
        s.AddSingleton<MainViewModel>();
        configure?.Invoke(s);
        return s.BuildServiceProvider();
    }

    /// <summary>Each OpenCode process deletes its own config file; files of a crashed run stay behind.</summary>
    private static void DeleteLeftoverConfigs(string directory)
    {
        if (!Directory.Exists(directory)) return;
        foreach (var file in Directory.EnumerateFiles(directory))
        {
            try { File.Delete(file); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
