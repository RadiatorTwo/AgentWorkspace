using System.Text.Json;
using System.Text.RegularExpressions;
using AgentWorkspace.Core.Abstractions;
using AgentWorkspace.Core.Domain;
using AgentWorkspace.Core.Providers;
using AgentWorkspace.Core.Tasks;
using AgentWorkspace.Infrastructure;
using AgentWorkspace.Orchestration;
using AgentWorkspace.Providers.Claude;
using AgentWorkspace.Providers.Codex;
using AgentWorkspace.Providers.OpenCode;

namespace AgentWorkspace.Desktop.Services;

/// <summary>A user-defined OpenAI-compatible endpoint. The ID is fixed at creation; renaming changes only the name.</summary>
/// <remarks>No property is <c>required</c>: one incomplete stored entry would make the whole settings unreadable. <see cref="SettingsService.Sanitize"/> drops it instead.</remarks>
public sealed record CustomEndpointSettings
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    /// <summary>OpenAI base URL including <c>/v1</c>.</summary>
    public string BaseUrl { get; init; } = "";
    /// <summary>Output of <see cref="ISecretProtector.Protect"/>, never the plain key. Empty when the endpoint needs no key.</summary>
    public string ProtectedApiKey { get; init; } = "";
    /// <summary>Model IDs typed by the user. Empty means discovery only.</summary>
    public IReadOnlyList<string> Models { get; init; } = [];
    public bool Enabled { get; init; } = true;
}

public sealed record AppSettings
{
    public string ClaudePath { get; init; } = "claude";
    public string ClaudeSettingSources { get; init; } = "project,local";
    public string CodexPath { get; init; } = "codex";
    public bool CodexDisableUserMcpServers { get; init; } = true;
    public string OpenCodePath { get; init; } = "opencode";
    public IReadOnlyList<CustomEndpointSettings> CustomEndpoints { get; init; } = [];
    public int GlobalConcurrency { get; init; } = 4;
    public int PerProviderConcurrency { get; init; } = 3;
    public int PerProjectConcurrency { get; init; } = 4;
    /// <summary>Limits the user set for single providers, by provider ID. Without an entry, OpenCode and each custom endpoint run one task at a time, every other provider <see cref="PerProviderConcurrency"/>.</summary>
    public IReadOnlyDictionary<string, int> ProviderConcurrency { get; init; } = new Dictionary<string, int>();
    public bool AllowParallelWriters { get; init; }
    /// <summary>A workflow cannot be completed while a completed write task has no later completed review by another agent.</summary>
    public bool RequireIndependentReview { get; init; } = true;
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

/// <summary>Typed application settings stored in SQLite. The only credentials stored are the API keys of custom endpoints, encrypted with DPAPI; all other providers use their own CLI login.</summary>
public sealed class SettingsService(ISettingsStore store, ClaudeProviderOptions claude, CodexProviderOptions codex, OpenCodeProviderOptions openCode, OrchestrationOptions orchestration, LiveSessionManager live,
    NotificationService notifications, ProviderRegistry registry, ISecretProtector protector, ISecretRedactor redactor, AgentWorkspace.Orchestration.TaskScheduler scheduler,
    LineTransportFactory? openCodeTransport = null)
{
    private const string Key = "app.settings";
    private const string EndpointIdPrefix = "custom_";
    /// <summary>OpenCode path and endpoints the registered providers were built from. Null until the first <see cref="Apply"/>.</summary>
    private string? _appliedProviders;
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false, PropertyNameCaseInsensitive = true };
    public AppSettings Current { get; private set; } = new();
    public event Action<AppSettings>? Changed;

    public async Task LoadAsync()
    {
        try
        {
            var json = await store.GetAsync(Key).ConfigureAwait(false);
            if (json != null) Current = Sanitize(JsonSerializer.Deserialize<AppSettings>(json, Json) ?? new AppSettings());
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
        OpenCodePath = string.IsNullOrWhiteSpace(s.OpenCodePath) ? "opencode" : s.OpenCodePath.Trim(),
        CustomEndpoints = SanitizeEndpoints(s.CustomEndpoints ?? []),
        ClaudeSettingSources = (s.ClaudeSettingSources ?? "").Trim(),
        GlobalConcurrency = Math.Clamp(s.GlobalConcurrency, 1, 32),
        PerProviderConcurrency = Math.Clamp(s.PerProviderConcurrency, 1, 32),
        PerProjectConcurrency = Math.Clamp(s.PerProjectConcurrency, 1, 32),
        ProviderConcurrency = (s.ProviderConcurrency ?? new Dictionary<string, int>()).Where(p => !string.IsNullOrWhiteSpace(p.Key))
            .GroupBy(p => p.Key.Trim(), StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => Math.Clamp(g.Last().Value, 1, 32), StringComparer.OrdinalIgnoreCase),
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

    /// <summary>Drops unusable entries first, so that they cannot shadow a valid entry with the same ID.</summary>
    private static List<CustomEndpointSettings> SanitizeEndpoints(IReadOnlyList<CustomEndpointSettings?> endpoints) => endpoints.OfType<CustomEndpointSettings>()
        .Where(e => (e.Id ?? "").Trim().StartsWith(EndpointIdPrefix, StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(e.Name) && BaseUrlProblem(e.BaseUrl) == null)
        .Select(e => e with
        {
            Id = e.Id.Trim(), Name = e.Name.Trim(), BaseUrl = e.BaseUrl.Trim().TrimEnd('/'), ProtectedApiKey = e.ProtectedApiKey ?? "",
            Models = (e.Models ?? []).Where(m => !string.IsNullOrWhiteSpace(m)).Select(m => m.Trim()).Distinct(StringComparer.Ordinal).ToList(),
        })
        .DistinctBy(e => e.Id, StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>Provider ID for a new custom endpoint; unique among <paramref name="taken"/>, ignoring case.</summary>
    public static string EndpointId(string name, IEnumerable<string> taken)
    {
        var used = taken.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var slug = Regex.Replace(name.ToLowerInvariant(), "[^a-z0-9]+", "_").Trim('_');
        var id = EndpointIdPrefix + (slug.Length == 0 ? "endpoint" : slug);
        var candidate = id;
        for (var n = 2; used.Contains(candidate); n++) candidate = $"{id}_{n}";
        return candidate;
    }

    /// <summary>Null when the URL can be used, otherwise the message for the editor.</summary>
    public static string? BaseUrlProblem(string url)
    {
        if (!Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            return "Enter a full URL that starts with http:// or https://, for example http://localhost:8080/v1.";
        // The URL is stored and shown in plain text, and paths such as /models are appended to it.
        return uri.UserInfo.Length > 0 || uri.OriginalString.AsSpan().IndexOfAny('?', '#') >= 0
            ? "Enter the URL without user name, password, query (?) or fragment (#). The API key has its own field." : null;
    }

    /// <summary>The built-in OpenCode provider or a custom endpoint.</summary>
    public static bool UsesOpenCode(string providerId) => string.Equals(providerId, OpenCodeProvider.ProviderId, StringComparison.OrdinalIgnoreCase) || IsCustomEndpoint(providerId);
    public static bool IsCustomEndpoint(string providerId) => providerId.StartsWith(EndpointIdPrefix, StringComparison.OrdinalIgnoreCase);

    public bool CanStoreKeys => protector.IsSupported;
    public string ProtectKey(string plain) => protector.Protect(plain);

    /// <summary>
    /// A provider outside the registry, to check an endpoint before it is saved. It knows none of the typed models: OpenCode lists those without asking the server.
    /// </summary>
    /// <param name="newKey">Used instead of the stored key unless empty.</param>
    /// <param name="openCodePath">Used instead of the saved path unless blank.</param>
    public IAgentProvider CreateTestProvider(CustomEndpointSettings e, string newKey, string? openCodePath)
    {
        var options = new OpenCodeProviderOptions { ExecutablePath = string.IsNullOrWhiteSpace(openCodePath) ? openCode.ExecutablePath : openCodePath.Trim(), ConfigDirectory = openCode.ConfigDirectory };
        e = e with { Models = [] };
        return newKey.Length == 0 ? CreateProvider(e, options) : CreateProvider(e, options, newKey);
    }

    private void Apply(AppSettings s)
    {
        var providersChanged = claude.ExecutablePath != s.ClaudePath || codex.ExecutablePath != s.CodexPath;
        claude.ExecutablePath = s.ClaudePath; claude.SettingSources = s.ClaudeSettingSources;
        codex.ExecutablePath = s.CodexPath; codex.DisableUserMcpServers = s.CodexDisableUserMcpServers;
        orchestration.GlobalConcurrency = s.GlobalConcurrency; orchestration.PerProviderConcurrency = s.PerProviderConcurrency; orchestration.PerProjectConcurrency = s.PerProjectConcurrency;
        orchestration.AllowParallelWriters = s.AllowParallelWriters; orchestration.DefaultBudget = s.Budget;
        orchestration.RequireIndependentReview = s.RequireIndependentReview;
        orchestration.ProviderConcurrency = EffectiveProviderConcurrency(s);
        notifications.ToastsEnabled = s.ToastsEnabled; notifications.ToastSeconds = s.ToastSeconds; notifications.ToastMinSeverity = s.ToastMinSeverity;
        if (providersChanged) live.InvalidateModelCache();
        ApplyOpenCode(s);
    }

    /// <summary>One task at a time on a local inference server.</summary>
    public const int LocalInferenceConcurrency = 1;

    /// <summary>
    /// The limit of each provider that has one of its own. OpenCode and the custom endpoints each stand for one inference server, which every agent
    /// that uses them shares: without a value from the user they run one task at a time.
    /// </summary>
    public static IReadOnlyDictionary<string, int> EffectiveProviderConcurrency(AppSettings s)
    {
        var limits = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { [OpenCodeProvider.ProviderId] = LocalInferenceConcurrency };
        foreach (var e in s.CustomEndpoints) limits[e.Id] = LocalInferenceConcurrency;
        foreach (var (id, limit) in s.ProviderConcurrency) limits[id] = limit;
        return limits;
    }

    private void ApplyOpenCode(AppSettings s)
    {
        // Compared as JSON: the records hold lists, which compare by reference.
        var providers = s.OpenCodePath + "\n" + JsonSerializer.Serialize(s.CustomEndpoints, Json);
        if (providers == _appliedProviders) return;
        openCode.ExecutablePath = s.OpenCodePath;
        registry.SetDynamic(s.CustomEndpoints.Where(e => e.Enabled).Select(e => CreateProvider(e, openCode)).ToList());
        _appliedProviders = providers;
        live.InvalidateModelCache();
        scheduler.Signal(); // a queued task may be able to run on a new or changed endpoint
    }

    private OpenCodeProvider CreateProvider(CustomEndpointSettings e, OpenCodeProviderOptions options, string key) =>
        new(options, redactor, new OpenCodeEndpoint(e.Id, e.Name, e.BaseUrl, key, e.Models), transportFactory: openCodeTransport);

    private IAgentProvider CreateProvider(CustomEndpointSettings e, OpenCodeProviderOptions options)
    {
        var key = e.ProtectedApiKey.Length == 0 ? "" : protector.Unprotect(e.ProtectedApiKey);
        var problem = key == null ? "Stored key unreadable. Enter it again in Settings."
            : e.ProtectedApiKey.Length > 0 && key.Length < SecretRedactor.MinimumLength
                ? $"API key too short to be protected in logs (minimum {SecretRedactor.MinimumLength} characters). Enter a longer key in Settings." : null;
        // A refused key is not handed on.
        var provider = CreateProvider(e, options, problem == null ? key! : "");
        return problem == null ? provider : new UnusableEndpointProvider(provider, options, problem);
    }
}
