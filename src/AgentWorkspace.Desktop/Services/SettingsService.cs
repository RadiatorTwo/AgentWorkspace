using System.Text.Json;
using AgentWorkspace.Core.Abstractions;
using AgentWorkspace.Core.Domain;
using AgentWorkspace.Core.Tasks;
using AgentWorkspace.Orchestration;
using AgentWorkspace.Providers.Claude;
using AgentWorkspace.Providers.Codex;

namespace AgentWorkspace.Desktop.Services;

public sealed record AppSettings
{
    public string ClaudePath { get; init; } = "claude";
    public string ClaudeSettingSources { get; init; } = "project,local";
    public string CodexPath { get; init; } = "codex";
    public bool CodexDisableUserMcpServers { get; init; } = true;
    public int GlobalConcurrency { get; init; } = 4;
    public int PerProviderConcurrency { get; init; } = 3;
    public int PerProjectConcurrency { get; init; } = 4;
    public bool AllowParallelWriters { get; init; }
    public WorkflowBudget Budget { get; init; } = new();
    public string Theme { get; init; } = "Dark";
    public bool ToastsEnabled { get; init; } = true;
    public int ToastSeconds { get; init; } = 8;
    public NotificationSeverity ToastMinSeverity { get; init; } = NotificationSeverity.Warning;
    public double LeftWidth { get; init; } = 290;
    public double RightWidth { get; init; } = 380;
    public double BottomHeight { get; init; } = 230;
    public bool ShowLeft { get; init; } = true;
    public bool ShowRight { get; init; } = true;
    public bool ShowBottom { get; init; } = true;
    public double WindowWidth { get; init; } = 1560;
    public double WindowHeight { get; init; } = 940;
    public bool WindowMaximized { get; init; }
    public string? LastProjectId { get; init; }
}

/// <summary>Typed application settings stored in SQLite. No credentials are ever stored: providers use their own CLI login.</summary>
public sealed class SettingsService(ISettingsStore store, ClaudeProviderOptions claude, CodexProviderOptions codex, OrchestrationOptions orchestration, LiveSessionManager live, NotificationService notifications)
{
    private const string Key = "app.settings";
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false, PropertyNameCaseInsensitive = true };
    public AppSettings Current { get; private set; } = new();
    public event Action<AppSettings>? Changed;

    public async Task LoadAsync()
    {
        try
        {
            var json = await store.GetAsync(Key).ConfigureAwait(false);
            if (json != null) Current = JsonSerializer.Deserialize<AppSettings>(json, Json) ?? new AppSettings();
        }
        catch (JsonException) { Current = new AppSettings(); }
        Apply(Current);
    }

    public async Task SaveAsync(AppSettings settings)
    {
        Current = Sanitize(settings);
        Apply(Current);
        await store.SetAsync(Key, JsonSerializer.Serialize(Current, Json)).ConfigureAwait(false);
        Changed?.Invoke(Current);
    }

    public static AppSettings Sanitize(AppSettings s) => s with
    {
        ClaudePath = string.IsNullOrWhiteSpace(s.ClaudePath) ? "claude" : s.ClaudePath.Trim(),
        CodexPath = string.IsNullOrWhiteSpace(s.CodexPath) ? "codex" : s.CodexPath.Trim(),
        ClaudeSettingSources = (s.ClaudeSettingSources ?? "").Trim(),
        GlobalConcurrency = Math.Clamp(s.GlobalConcurrency, 1, 32),
        PerProviderConcurrency = Math.Clamp(s.PerProviderConcurrency, 1, 32),
        PerProjectConcurrency = Math.Clamp(s.PerProjectConcurrency, 1, 32),
        ToastSeconds = Math.Clamp(s.ToastSeconds, 2, 120),
        Theme = s.Theme is "Light" or "Dark" or "System" ? s.Theme : "Dark",
        Budget = (s.Budget ?? new WorkflowBudget()) with
        {
            MaxTasks = Math.Clamp((s.Budget ?? new()).MaxTasks, 1, 100000),
            MaxAttemptsPerTask = Math.Clamp((s.Budget ?? new()).MaxAttemptsPerTask, 1, 50),
            MaxNonProgressContinuations = Math.Clamp((s.Budget ?? new()).MaxNonProgressContinuations, 1, 50),
            MaxIdenticalFailures = Math.Clamp((s.Budget ?? new()).MaxIdenticalFailures, 1, 50),
            TaskTimeoutMinutes = Math.Clamp((s.Budget ?? new()).TaskTimeoutMinutes, 1, 24 * 60),
            TaskIdleTimeoutMinutes = Math.Clamp((s.Budget ?? new()).TaskIdleTimeoutMinutes, 1, 24 * 60),
        },
    };

    private void Apply(AppSettings s)
    {
        var providersChanged = claude.ExecutablePath != s.ClaudePath || codex.ExecutablePath != s.CodexPath;
        claude.ExecutablePath = s.ClaudePath; claude.SettingSources = s.ClaudeSettingSources;
        codex.ExecutablePath = s.CodexPath; codex.DisableUserMcpServers = s.CodexDisableUserMcpServers;
        orchestration.GlobalConcurrency = s.GlobalConcurrency; orchestration.PerProviderConcurrency = s.PerProviderConcurrency; orchestration.PerProjectConcurrency = s.PerProjectConcurrency;
        orchestration.AllowParallelWriters = s.AllowParallelWriters; orchestration.DefaultBudget = s.Budget;
        notifications.ToastsEnabled = s.ToastsEnabled; notifications.ToastSeconds = s.ToastSeconds; notifications.ToastMinSeverity = s.ToastMinSeverity;
        if (providersChanged) live.InvalidateModelCache();
    }
}
