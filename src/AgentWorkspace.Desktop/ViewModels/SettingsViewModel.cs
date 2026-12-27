using System.Collections.ObjectModel;
using AgentWorkspace.Core.Domain;
using AgentWorkspace.Core.Permissions;
using AgentWorkspace.Core.Providers;
using AgentWorkspace.Core.Tasks;
using AgentWorkspace.Desktop.Services;
using AgentWorkspace.Infrastructure;
using AgentWorkspace.Orchestration;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AgentWorkspace.Desktop.ViewModels;

public sealed partial class ProviderInfoViewModel(IAgentProvider provider) : ObservableObject
{
    public IAgentProvider Provider => provider;
    public string Name => provider.DisplayName;
    public string Notes => provider.Capabilities.Notes;
    public IReadOnlyList<string> Capabilities { get; } =
    [
        $"Streaming: {provider.Capabilities.Streaming}", $"Session resume: {provider.Capabilities.SessionResume}", $"Interrupt: {provider.Capabilities.Interrupt}",
        $"Host approvals: {provider.Capabilities.HostApprovals}", $"Model discovery: {provider.Capabilities.ModelDiscovery}", $"Effort: {provider.Capabilities.Effort}",
        $"MCP client (coordinator): {provider.Capabilities.McpClient}", $"Usage reporting: {provider.Capabilities.UsageReporting}",
        $"Reasoning summaries: {provider.Capabilities.ReasoningSummaries}", $"OS sandbox: {provider.Capabilities.OsSandbox}",
    ];
    public ObservableCollection<string> Models { get; } = [];
    [ObservableProperty] private string _status = "Not checked yet.";
    [ObservableProperty] private bool _isOk;
    /// <summary>Until when a usage limit or an unreachable endpoint blocks the provider. Empty while it is free.</summary>
    [ObservableProperty] private string _limitText = "";
    public IReadOnlyList<ModelInfo> ModelInfos { get; set; } = [];
    /// <summary>The user's own limit of tasks running at once on this provider. Empty: <see cref="DefaultConcurrency"/> applies.</summary>
    [ObservableProperty] private decimal? _concurrency;
    /// <summary>The limit without a value from the user.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ConcurrencyHint))] private int _defaultConcurrency;
    public string ConcurrencyHint => SettingsService.UsesOpenCode(provider.Id)
        ? $"Empty: {DefaultConcurrency}. Every agent on this provider shares the limit, because they share one inference server."
        : $"Empty: {DefaultConcurrency}, the limit per provider under Orchestration.";
}

/// <summary>One custom endpoint in the editor. The stored key is held only in its encrypted form and is never shown.</summary>
public sealed partial class CustomEndpointRow : ObservableObject
{
    public CustomEndpointRow() { }

    public CustomEndpointRow(CustomEndpointSettings e)
    {
        Id = e.Id; _name = e.Name; _baseUrl = e.BaseUrl; _modelsText = string.Join(Environment.NewLine, e.Models); _enabled = e.Enabled;
        ProtectedApiKey = e.ProtectedApiKey; _hasStoredKey = e.ProtectedApiKey.Length > 0;
    }

    /// <summary>Empty until the row is saved for the first time; fixed from then on.</summary>
    public string Id { get; private set; } = "";
    internal string ProtectedApiKey { get; private set; } = "";
    /// <summary>The key typed by the user, without surrounding blanks.</summary>
    internal string EnteredKey => (NewApiKey ?? "").Trim();

    [ObservableProperty] private string _name = "";
    [ObservableProperty] private string _baseUrl = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(KeyState))] private string _newApiKey = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(KeyState))] private bool _hasStoredKey;
    /// <summary>Model IDs, one per line or separated by commas.</summary>
    [ObservableProperty] private string _modelsText = "";
    [ObservableProperty] private bool _enabled = true;
    [ObservableProperty] private string _problem = "";
    [ObservableProperty] private string _testResult = "";
    [ObservableProperty] private bool _testFailed;
    public string KeyState => EnteredKey.Length > 0 ? "will be replaced on save" : HasStoredKey ? "stored" : "not set";

    partial void OnNameChanged(string value) => Problem = "";
    partial void OnBaseUrlChanged(string value) => ConnectionChanged();
    partial void OnNewApiKeyChanged(string value) => ConnectionChanged();
    partial void OnModelsTextChanged(string value) => TestResult = "";
    private void ConnectionChanged() { Problem = ""; TestResult = ""; }
    internal void ShowTestResult(string text, bool failed) { TestFailed = failed; TestResult = text; }

    /// <summary>What prevents a connection with the entered values; null when nothing does.</summary>
    internal string? ConnectionProblem() => SettingsService.BaseUrlProblem(BaseUrl)
        ?? (EnteredKey.Length is > 0 and < SecretRedactor.MinimumLength ? $"API key too short (minimum {SecretRedactor.MinimumLength} characters)." : null);

    internal bool Validate()
    {
        Problem = string.IsNullOrWhiteSpace(Name) ? "A name is required." : ConnectionProblem() ?? "";
        return Problem.Length == 0;
    }

    internal CustomEndpointSettings ToSettings(string id) => new()
    {
        Id = id, Name = (Name ?? "").Trim(), BaseUrl = BaseUrl.Trim().TrimEnd('/'), ProtectedApiKey = ProtectedApiKey, Enabled = Enabled,
        Models = (ModelsText ?? "").Split(['\r', '\n', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.Ordinal).ToList(),
    };

    internal void Saved(CustomEndpointSettings e)
    {
        Id = e.Id; ProtectedApiKey = e.ProtectedApiKey; HasStoredKey = e.ProtectedApiKey.Length > 0;
        NewApiKey = "";
    }
}

public sealed partial class PermissionRow(PermissionCategory category, PermissionLevel level, Action changed) : ObservableObject
{
    public PermissionCategory Category => category;
    public string Name => category switch { PermissionCategory.ExternalDirectories => "External directories", PermissionCategory.GitCommit => "Git commit", PermissionCategory.GitPush => "Git push", _ => category.ToString() };
    public static IReadOnlyList<PermissionLevel> Levels { get; } = Enum.GetValues<PermissionLevel>();
    [ObservableProperty] private PermissionLevel _level = level;
    /// <summary>What the provider can really enforce for this setting.</summary>
    [ObservableProperty] private string _effective = "";
    [ObservableProperty] private bool _isUnenforceable;
    partial void OnLevelChanged(PermissionLevel value) => changed();
}

/// <summary>One entry of an agent's fallback chain in the editor.</summary>
public sealed partial class FallbackRowViewModel : ObservableObject
{
    private readonly SettingsViewModel _owner;
    private readonly Action _changed;
    public FallbackRowViewModel(AgentFallback f, SettingsViewModel owner, Action changed)
    {
        _owner = owner; _changed = changed; _providerId = f.ProviderId; _model = f.Model; _effort = f.Effort;
    }

    public ObservableCollection<string> ModelOptions { get; } = [];
    public ObservableCollection<string> EffortOptions { get; } = [];
    private string _providerId;
    [ObservableProperty] private string _model;
    [ObservableProperty] private string _effort;
    /// <summary>Position in the chain, starting at 1.</summary>
    [ObservableProperty] private int _number;

    /// <summary>A row always names a provider. The empty selection a ComboBox writes back while the list is rebuilt (move, remove), or for a
    /// provider it does not list, is ignored.</summary>
    public string ProviderId
    {
        get => _providerId;
        set
        {
            if (string.IsNullOrEmpty(value) || !SetProperty(ref _providerId, value)) return;
            _owner.FillOptions(this); _owner.DropUnoffered(this); _changed();
        }
    }

    partial void OnModelChanged(string value) { _owner.FillEfforts(this); _changed(); }
    partial void OnEffortChanged(string value) => _changed();

    /// <summary>Lets the ComboBox select the provider again after it came back to the list. A binding skips a value it has already delivered, hence the empty one in between.</summary>
    internal void ShowProvider()
    {
        var id = _providerId;
        _providerId = ""; OnPropertyChanged(nameof(ProviderId));
        _providerId = id; OnPropertyChanged(nameof(ProviderId));
    }

    public AgentFallback ToFallback() => new(ProviderId, (Model ?? "").Trim(), (Effort ?? "").Trim());
}

public sealed partial class AgentEditorItem : ObservableObject
{
    private readonly SettingsViewModel _owner;
    public AgentEditorItem(AgentDefinition a, SettingsViewModel owner)
    {
        _owner = owner; Id = a.Id; ProjectId = a.ProjectId; TemplateId = a.TemplateId; ModelPreference = a.ModelPreference;
        _priority = a.Priority; _background = a.Background; _enabled = a.Enabled;
        _name = a.Name; _providerId = a.ProviderId; _model = a.Model; _effort = a.Effort; _roleType = a.RoleType; _prompt = a.Prompt; _maxConcurrency = a.MaxConcurrency;
        foreach (var c in Enum.GetValues<PermissionCategory>()) Permissions.Add(new PermissionRow(c, a.Permissions.Get(c), Touch));
        foreach (var f in a.Fallbacks) Fallbacks.Add(new FallbackRowViewModel(f, owner, Touch));
        Renumber();
    }

    public string Id { get; }
    public string? ProjectId { get; }
    public string? TemplateId { get; }
    public string ModelPreference { get; }
    public bool IsOverride => ProjectId != null && TemplateId != null;
    public ObservableCollection<PermissionRow> Permissions { get; } = [];
    public ObservableCollection<FallbackRowViewModel> Fallbacks { get; } = [];
    public bool IsCoordinator => RoleType == AgentRoleType.Coordinator;
    public ObservableCollection<string> ModelOptions { get; } = [];
    public ObservableCollection<string> EffortOptions { get; } = [];
    public static IReadOnlyList<AgentRoleType> RoleTypes { get; } = Enum.GetValues<AgentRoleType>();
    public static IReadOnlyList<AgentPriority> Priorities { get; } = Enum.GetValues<AgentPriority>();
    /// <summary>One of the built-in templates, which can be reset to its default configuration.</summary>
    public bool IsBuiltIn => DefaultTeams.Find(Id) != null;
    [ObservableProperty] private AgentPriority _priority;
    [ObservableProperty] private bool _background;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Display))] private bool _enabled;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Display))] private string _name;
    private string _providerId;
    [ObservableProperty] private string _model;
    [ObservableProperty] private string _effort;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsCoordinator))] private AgentRoleType _roleType;
    [ObservableProperty] private string _prompt;
    [ObservableProperty] private decimal? _maxConcurrency;
    [ObservableProperty] private string _validation = "";
    [ObservableProperty] private bool _isValid = true;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Display))] private bool _isDirty;
    [ObservableProperty] private string _scopeText = "Global template";
    public string Display => (IsOverride ? "↳ " : "") + Name + (Enabled ? "" : " (disabled)") + (IsDirty ? " *" : "");

    /// <summary>The empty selection a ComboBox writes back when the provider leaves its list is ignored: the agent keeps its provider until the user picks another.</summary>
    public string ProviderId
    {
        get => _providerId;
        set
        {
            if (string.IsNullOrEmpty(value) || !SetProperty(ref _providerId, value)) return;
            _owner.FillOptions(this); Touch();
        }
    }

    /// <summary>As <see cref="FallbackRowViewModel.ShowProvider"/>.</summary>
    internal void ShowProvider()
    {
        var id = _providerId;
        _providerId = ""; OnPropertyChanged(nameof(ProviderId));
        _providerId = id; OnPropertyChanged(nameof(ProviderId));
    }

    private void Touch() { IsDirty = true; _owner.Validate(this); }
    partial void OnNameChanged(string value) => Touch();
    partial void OnModelChanged(string value) { _owner.FillEfforts(this); Touch(); }
    partial void OnEffortChanged(string value) => Touch();
    partial void OnRoleTypeChanged(AgentRoleType value) => Touch();
    partial void OnPromptChanged(string value) => Touch();
    partial void OnMaxConcurrencyChanged(decimal? value) => Touch();
    partial void OnPriorityChanged(AgentPriority value) => Touch();
    partial void OnBackgroundChanged(bool value) => Touch();
    partial void OnEnabledChanged(bool value) => Touch();

    [RelayCommand]
    private void AddFallback()
    {
        var provider = _owner.ProviderIds.FirstOrDefault(id => id != ProviderId) ?? ProviderId;
        var row = new FallbackRowViewModel(new AgentFallback(provider), _owner, Touch);
        _owner.FillOptions(row);
        Fallbacks.Add(row);
        FallbacksChanged();
    }

    [RelayCommand]
    private void RemoveFallback(FallbackRowViewModel row)
    {
        if (Fallbacks.Remove(row)) FallbacksChanged();
    }

    [RelayCommand]
    private void MoveFallbackUp(FallbackRowViewModel row) => MoveFallback(row, -1);

    [RelayCommand]
    private void MoveFallbackDown(FallbackRowViewModel row) => MoveFallback(row, 1);

    private void MoveFallback(FallbackRowViewModel row, int offset)
    {
        var from = Fallbacks.IndexOf(row);
        var to = from + offset;
        if (from < 0 || to < 0 || to >= Fallbacks.Count) return;
        Fallbacks.Move(from, to);
        FallbacksChanged();
    }

    private void FallbacksChanged() { Renumber(); Touch(); }

    private void Renumber()
    {
        for (var i = 0; i < Fallbacks.Count; i++) Fallbacks[i].Number = i + 1;
    }

    public PermissionPolicy Policy()
    {
        var p = new PermissionPolicy();
        foreach (var r in Permissions) p = p.With(r.Category, r.Level);
        return p;
    }

    public AgentDefinition ToDefinition() => new()
    {
        Id = Id, Name = Name.Trim(), ProviderId = ProviderId, Model = (Model ?? "").Trim(), Effort = (Effort ?? "").Trim(), ModelPreference = ModelPreference, RoleType = RoleType, Prompt = Prompt ?? "",
        Fallbacks = Fallbacks.Select(f => f.ToFallback()).ToList(),
        Permissions = Policy(), MaxConcurrency = (int)Math.Clamp(MaxConcurrency ?? 1, 1, 16), ProjectId = ProjectId, TemplateId = TemplateId,
        Priority = Priority, Background = Background, Enabled = Enabled,
    };
}

public sealed partial class TeamMemberToggle(string agentId, string name, bool isMember, Action changed) : ObservableObject
{
    public string AgentId => agentId;
    public string Name => name;
    [ObservableProperty] private bool _isMember = isMember;
    partial void OnIsMemberChanged(bool value) => changed();
}

public sealed partial class TeamEditorItem : ObservableObject
{
    public TeamEditorItem(TeamDefinition t, IEnumerable<AgentDefinition> agents)
    {
        Id = t.Id; _name = t.Name;
        foreach (var a in agents.Where(a => !AgentOverrides.IsOverride(a))) Members.Add(new TeamMemberToggle(a.Id, a.Name, t.MemberAgentIds.Contains(a.Id), RefreshCandidates));
        RefreshCandidates();
        _coordinator = Members.FirstOrDefault(m => m.AgentId == t.CoordinatorAgentId);
    }
    public string Id { get; }
    public ObservableCollection<TeamMemberToggle> Members { get; } = [];
    public ObservableCollection<TeamMemberToggle> Candidates { get; } = [];
    [ObservableProperty] private string _name;
    [ObservableProperty] private TeamMemberToggle? _coordinator;
    [ObservableProperty] private string _validation = "";

    private void RefreshCandidates()
    {
        var current = Coordinator;
        Candidates.Clear();
        foreach (var m in Members.Where(m => m.IsMember)) Candidates.Add(m);
        Coordinator = current != null && current.IsMember ? current : null;
    }

    public TeamDefinition ToDefinition() => new() { Id = Id, Name = Name.Trim(), CoordinatorAgentId = Coordinator?.AgentId ?? "", MemberAgentIds = Members.Where(m => m.IsMember).Select(m => m.AgentId).ToList() };
}

/// <summary>Settings, provider information and the role/team editors.</summary>
public sealed partial class SettingsViewModel : ObservableObject, IDisposable
{
    private readonly AppServices _s; private readonly MainViewModel _main;
    private readonly Dictionary<string, IReadOnlyList<ModelInfo>> _models = new();
    private readonly CancellationTokenSource _closed = new();
    /// <summary>The endpoint whose users were just named; removing it again goes through.</summary>
    private CustomEndpointRow? _removalWarned;

    public SettingsViewModel(AppServices services, MainViewModel main)
    {
        _s = services; _main = main;
        var c = services.Settings.Current;
        _claudePath = c.ClaudePath; _claudeSettingSources = c.ClaudeSettingSources; _codexPath = c.CodexPath; _codexDisableUserMcpServers = c.CodexDisableUserMcpServers;
        _openCodePath = c.OpenCodePath;
        foreach (var e in c.CustomEndpoints) Endpoints.Add(new CustomEndpointRow(e));
        _globalConcurrency = c.GlobalConcurrency; _perProviderConcurrency = c.PerProviderConcurrency; _perProjectConcurrency = c.PerProjectConcurrency; _allowParallelWriters = c.AllowParallelWriters;
        _requireIndependentReview = c.RequireIndependentReview;
        _maxTasks = c.Budget.MaxTasks; _maxAttempts = c.Budget.MaxAttemptsPerTask; _maxNonProgress = c.Budget.MaxNonProgressContinuations; _maxIdenticalFailures = c.Budget.MaxIdenticalFailures;
        _taskTimeoutMinutes = c.Budget.TaskTimeoutMinutes; _taskIdleTimeoutMinutes = c.Budget.TaskIdleTimeoutMinutes;
        _theme = c.Theme; _toastsEnabled = c.ToastsEnabled; _toastSeconds = c.ToastSeconds; _toastMinSeverity = c.ToastMinSeverity;
        ProjectName = main.SelectedProject?.Name;
        services.Limits.Changed += OnProviderLimitChanged;
        services.Providers.Changed += OnProvidersChanged;
        SyncProviders();
    }

    /// <summary>Releases the subscriptions to application-wide services and ends a running endpoint test; called when the settings window closes.</summary>
    public void Dispose()
    {
        _s.Limits.Changed -= OnProviderLimitChanged;
        _s.Providers.Changed -= OnProvidersChanged;
        _closed.Cancel();
    }

    /// <summary>Raised on the thread that saved the settings.</summary>
    private void OnProvidersChanged() => _s.Pump.Post(() => { if (!_closed.IsCancellationRequested) SyncProviders(); });

    /// <summary>Brings the cards and IDs in line with the registry. What is still there keeps its item.</summary>
    private void SyncProviders()
    {
        var all = _s.Providers.All;
        if (Providers.Select(i => i.Provider).SequenceEqual(all)) return;
        Sync(Providers, all, i => i.Provider, p =>
        {
            var info = new ProviderInfoViewModel(p);
            if (_s.Settings.Current.ProviderConcurrency.FirstOrDefault(x => string.Equals(x.Key, p.Id, StringComparison.OrdinalIgnoreCase)) is { Key: not null, Value: var limit }) info.Concurrency = limit;
            UpdateLimitText(info);
            return info;
        });
        ShowDefaultConcurrency();
        var before = ProviderIds.ToList();
        Sync(ProviderIds, all.Select(p => p.Id).ToList(), id => id, id => id);
        foreach (var gone in _models.Keys.Except(ProviderIds).ToList()) _models.Remove(gone);
        RefreshAgentOptions();
        if (before.SequenceEqual(ProviderIds)) return;
        // A ComboBox loses its selection when the selected ID was added again or moved.
        foreach (var a in Agents)
        {
            a.ShowProvider();
            foreach (var f in a.Fallbacks) f.ShowProvider();
        }
    }

    /// <summary>Makes <paramref name="items"/> match <paramref name="sources"/> one to one, in the same order.</summary>
    private static void Sync<TItem, TSource>(ObservableCollection<TItem> items, IReadOnlyList<TSource> sources, Func<TItem, TSource> sourceOf, Func<TSource, TItem> create)
    {
        for (var i = items.Count - 1; i >= 0; i--)
            if (!sources.Contains(sourceOf(items[i]))) items.RemoveAt(i);
        for (var i = 0; i < sources.Count; i++)
        {
            var from = i;
            while (from < items.Count && !EqualityComparer<TSource>.Default.Equals(sourceOf(items[from]), sources[i])) from++;
            if (from == items.Count) items.Insert(i, create(sources[i]));
            else if (from != i) items.Move(from, i);
        }
        while (items.Count > sources.Count) items.RemoveAt(items.Count - 1);
    }

    private void ShowDefaultConcurrency()
    {
        var current = _s.Settings.Current;
        foreach (var info in Providers)
            info.DefaultConcurrency = SettingsService.UsesOpenCode(info.Provider.Id) ? SettingsService.LocalInferenceConcurrency : current.PerProviderConcurrency;
    }

    private void RefreshAgentOptions()
    {
        foreach (var a in Agents) { var dirty = a.IsDirty; FillOptions(a); Validate(a); a.IsDirty = dirty; }
    }

    /// <summary>Raised on any thread; the block is read on the UI thread so that the latest state wins.</summary>
    private void OnProviderLimitChanged(string providerId) => _s.Pump.Post(() =>
    {
        foreach (var info in Providers.Where(p => string.Equals(p.Provider.Id, providerId, StringComparison.OrdinalIgnoreCase))) UpdateLimitText(info);
    });

    private void UpdateLimitText(ProviderInfoViewModel info) => info.LimitText = _s.Limits.BlockedUntil(info.Provider.Id) is { } until
        ? $"{(_s.Limits.BlockKind(info.Provider.Id) == ProviderBlockKind.Unreachable ? "Unreachable" : "At usage limit")} until {FallbackSelector.FormatUntil(until, DateTimeOffset.UtcNow)}" : "";

    public ObservableCollection<ProviderInfoViewModel> Providers { get; } = [];
    public ObservableCollection<AgentEditorItem> Agents { get; } = [];
    public ObservableCollection<TeamEditorItem> Teams { get; } = [];
    public ObservableCollection<string> ProviderIds { get; } = [];
    public ObservableCollection<CustomEndpointRow> Endpoints { get; } = [];
    public const string KeysNotSupported = "API keys can only be stored on Windows.";
    public bool CanStoreKeys => _s.Settings.CanStoreKeys;
    public static IReadOnlyList<string> Themes { get; } = ["Dark", "Light", "System"];
    public static IReadOnlyList<NotificationSeverity> Severities { get; } = Enum.GetValues<NotificationSeverity>();
    public string? ProjectName { get; }
    public bool HasProject => ProjectName != null;
    public string DataDirectory => AppPaths.DataDirectory();

    [ObservableProperty] private string _claudePath;
    [ObservableProperty] private string _claudeSettingSources;
    [ObservableProperty] private string _codexPath;
    [ObservableProperty] private bool _codexDisableUserMcpServers;
    [ObservableProperty] private string _openCodePath;
    [ObservableProperty] private decimal? _globalConcurrency;
    [ObservableProperty] private decimal? _perProviderConcurrency;
    [ObservableProperty] private decimal? _perProjectConcurrency;
    [ObservableProperty] private bool _allowParallelWriters;
    [ObservableProperty] private bool _requireIndependentReview;
    /// <summary>The rules every agent gets in front of its own prompt.</summary>
    [ObservableProperty] private string _sharedPrompt = "";
    [ObservableProperty] private decimal? _maxTasks;
    [ObservableProperty] private decimal? _maxAttempts;
    [ObservableProperty] private decimal? _maxNonProgress;
    [ObservableProperty] private decimal? _maxIdenticalFailures;
    [ObservableProperty] private decimal? _taskTimeoutMinutes;
    [ObservableProperty] private decimal? _taskIdleTimeoutMinutes;
    [ObservableProperty] private string _theme;
    [ObservableProperty] private bool _toastsEnabled;
    [ObservableProperty] private decimal? _toastSeconds;
    [ObservableProperty] private NotificationSeverity _toastMinSeverity;
    [ObservableProperty] private string _message = "";
    [ObservableProperty] private AgentEditorItem? _selectedAgent;
    [ObservableProperty] private TeamEditorItem? _selectedTeam;
    [ObservableProperty] private bool _isLoadingProviders;

    public async Task LoadAsync()
    {
        var shared = await DefaultTeams.GetSharedPromptAsync(_s.SettingsStore);
        _s.Pump.Post(() => SharedPrompt = shared);
        await ReloadRolesAsync();
        await RefreshProvidersAsync();
    }

    private async Task ReloadRolesAsync(string? selectAgentId = null, string? selectTeamId = null)
    {
        var agents = await _s.Agents.ListAgentsAsync();
        var teams = await _s.Agents.ListTeamsAsync();
        var projects = await _s.Projects.ListAsync();
        _s.Pump.Post(() =>
        {
            selectAgentId ??= SelectedAgent?.Id; selectTeamId ??= SelectedTeam?.Id;
            Agents.Clear();
            // templates first, each followed by its project overrides
            foreach (var a in agents.Where(a => !AgentOverrides.IsOverride(a)))
            {
                Agents.Add(Item(a, projects));
                foreach (var o in agents.Where(o => o.TemplateId == a.Id && o.ProjectId != null)) Agents.Add(Item(o, projects));
            }
            Teams.Clear();
            foreach (var t in teams) Teams.Add(new TeamEditorItem(t, agents));
            SelectedAgent = Agents.FirstOrDefault(a => a.Id == selectAgentId) ?? Agents.FirstOrDefault();
            SelectedTeam = Teams.FirstOrDefault(t => t.Id == selectTeamId) ?? Teams.FirstOrDefault();
        });
    }

    private AgentEditorItem Item(AgentDefinition a, IReadOnlyList<Project> projects)
    {
        var item = new AgentEditorItem(a, this);
        item.ScopeText = item.IsOverride ? $"Override for project '{projects.FirstOrDefault(p => p.Id == a.ProjectId)?.Name ?? a.ProjectId}'" : "Global template";
        FillOptions(item);
        Validate(item);
        item.IsDirty = false;
        return item;
    }

    [RelayCommand]
    public async Task RefreshProvidersAsync()
    {
        IsLoadingProviders = true;
        _s.Live.InvalidateModelCache();
        SyncProviders();
        foreach (var info in Providers.ToList())
        {
            string status; bool ok; IReadOnlyList<ModelInfo> models = [];
            try
            {
                var st = await info.Provider.GetStatusAsync(CancellationToken.None);
                var custom = SettingsService.IsCustomEndpoint(info.Provider.Id);
                var unusable = SettingsService.UsesOpenCode(info.Provider.Id) && st.Error != null;
                ok = st.ExecutableFound && st.Authenticated != false && !unusable;
                status = !st.ExecutableFound ? "Executable not found. " + st.Error
                    : custom || unusable ? $"{st.ExecutablePath}\nVersion: {st.Version ?? "unknown"}{(ok ? "" : "\nNot available — " + st.Error)}"
                    : $"{st.ExecutablePath}\nVersion: {st.Version ?? "unknown"}\nLogin: {(st.Authenticated == true ? st.AuthDescription ?? "authenticated" : st.Authenticated == false ? "NOT logged in — " + st.Error : "not verified")}";
                if (ok) models = await info.Provider.ListModelsAsync(CancellationToken.None);
            }
            catch (Exception ex) { ok = false; status = "Check failed: " + ex.Message; }
            if (!Providers.Contains(info)) continue; // replaced while it was being checked
            _models[info.Provider.Id] = models;
            _s.Pump.Post(() =>
            {
                info.Status = status; info.IsOk = ok; info.ModelInfos = models;
                info.Models.Clear();
                foreach (var m in models)
                    info.Models.Add($"{m.Id}{(m.IsDefault ? "  (default)" : "")}{(m.ResolvedModel != null && m.ResolvedModel != m.Id ? "  → " + m.ResolvedModel : "")}   effort: {(m.SupportedEfforts.Count == 0 ? "not configurable" : string.Join(", ", m.SupportedEfforts))}");
                if (ok && models.Count == 0) info.Models.Add("The provider reported no models.");
                RefreshAgentOptions();
            });
        }
        _s.Pump.Post(() => IsLoadingProviders = false);
    }

    internal void FillOptions(AgentEditorItem a)
    {
        FillModels(a.ModelOptions, a.ProviderId);
        FillEfforts(a);
        foreach (var row in a.Fallbacks) FillOptions(row);
    }

    internal void FillOptions(FallbackRowViewModel row)
    {
        FillModels(row.ModelOptions, row.ProviderId);
        FillEfforts(row);
    }

    internal void FillEfforts(AgentEditorItem a) => FillEfforts(a.EffortOptions, a.ProviderId, a.Model);
    internal void FillEfforts(FallbackRowViewModel row) => FillEfforts(row.EffortOptions, row.ProviderId, row.Model);

    /// <summary>After a row changed its provider: model and effort of the old provider are cleared unless the new one offers them too.</summary>
    internal void DropUnoffered(FallbackRowViewModel row)
    {
        // Without a model list (still loading, or the check failed) nothing shows that the provider lacks the value.
        if (ModelsOf(row.ProviderId).Count == 0) return;
        if (!string.IsNullOrWhiteSpace(row.Model) && FindModel(row.ProviderId, row.Model) == null) row.Model = "";
        if (!string.IsNullOrWhiteSpace(row.Effort) && !row.EffortOptions.Contains(row.Effort.Trim())) row.Effort = "";
    }

    private IReadOnlyList<ModelInfo> ModelsOf(string? providerId) => _models.GetValueOrDefault(providerId ?? "", []);

    /// <summary>The named model as the provider reports it; its default model when no name is given.</summary>
    private ModelInfo? FindModel(string? providerId, string? model) => string.IsNullOrWhiteSpace(model)
        ? ModelsOf(providerId).FirstOrDefault(m => m.IsDefault)
        : ModelsOf(providerId).FirstOrDefault(m => string.Equals(m.Id, model.Trim(), StringComparison.OrdinalIgnoreCase) || string.Equals(m.ResolvedModel, model.Trim(), StringComparison.OrdinalIgnoreCase));

    private void FillModels(ObservableCollection<string> options, string? providerId)
    {
        options.Clear();
        foreach (var m in ModelsOf(providerId)) options.Add(m.Id);
    }

    private void FillEfforts(ObservableCollection<string> options, string? providerId, string? model)
    {
        options.Clear();
        foreach (var e in FindModel(providerId, model)?.SupportedEfforts ?? []) options.Add(e);
        if (options.Count > 0) options.Add(ModelResolver.HighestEffort);
    }

    /// <summary>Validates against what the provider reports. Unsupported model/effort combinations are rejected here, not at run time.</summary>
    internal void Validate(AgentEditorItem a)
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(a.Name)) problems.Add("A name is required.");
        var provider = _s.Providers.Find(a.ProviderId);
        if (provider == null) problems.Add($"Unknown provider '{a.ProviderId}'.");
        else
        {
            var policy = a.Policy();
            var effective = provider.DescribeEffectivePolicy(policy);
            foreach (var row in a.Permissions)
            {
                var e = effective.Items.FirstOrDefault(i => i.Category == row.Category);
                row.Effective = e == null ? "" : $"{e.Enforcement}: {e.Mechanism}";
                row.IsUnenforceable = e is { Enforcement: EnforcementKind.Unenforceable } && e.Requested != PermissionLevel.Allow;
            }
            if (UnenforceableProblem(provider, effective) is { } unenforceable) problems.Add(unenforceable);
            if (a.RoleType == AgentRoleType.Coordinator && provider.Capabilities.McpClient != Support.Supported) problems.Add($"{provider.DisplayName} is not verified as a coordinator (orchestrator MCP attachment: {provider.Capabilities.McpClient}).");
            if (a.RoleType == AgentRoleType.Coordinator && policy.Delegation == PermissionLevel.Deny) problems.Add("A coordinator needs the Delegation permission.");
            if (ModelProblem(a.ToDefinition()) is { } model) problems.Add(model);
        }
        a.IsValid = !problems.Any(p => !p.Contains("passed through"));
        // Problems of a fallback are only warnings: the entry is skipped at run time, so they never block saving.
        foreach (var row in a.Fallbacks) problems.AddRange(FallbackProblems(a, row).Select(p => $"Fallback {row.Number}: {p}"));
        a.Validation = string.Join("\n", problems);
    }

    private IEnumerable<string> FallbackProblems(AgentEditorItem a, FallbackRowViewModel row)
    {
        var provider = _s.Providers.Find(row.ProviderId);
        if (provider == null) { yield return $"Unknown provider '{row.ProviderId}'."; yield break; }
        if (UnenforceableProblem(provider, provider.DescribeEffectivePolicy(a.Policy())) is { } unenforceable) yield return unenforceable;
        var f = row.ToFallback();
        if (ModelProblem(a.ToDefinition() with { ProviderId = f.ProviderId, Model = f.Model, Effort = f.Effort }) is { } model) yield return model;
    }

    private static string? UnenforceableProblem(IAgentProvider provider, EffectivePolicy effective) => effective.Unenforceable.Any()
        ? $"{provider.DisplayName} cannot enforce: {string.Join(", ", effective.Unenforceable.Select(u => $"{u.Category}={u.Requested}"))}. Sessions with this policy are refused (fail closed)."
        : null;

    /// <summary>What the provider's model list says against the definition's model and effort; null when nothing or no list is known.</summary>
    private string? ModelProblem(AgentDefinition definition)
    {
        var models = ModelsOf(definition.ProviderId);
        if (models.Count == 0) return null;
        try { return ModelResolver.Resolve(definition, models).Warning; }
        catch (ProviderException ex) { return ex.Message; }
    }

    // ------------------------------------------------------------ general settings

    [RelayCommand]
    private Task SaveSettings() => _s.RunAsync("Save settings", async () =>
    {
        if (EndpointsProblem() is { } problem) { Message = problem; return; }
        var endpoints = CollectEndpoints();
        var providers = _s.Providers.All;
        var current = _s.Settings.Current;
        await _s.Settings.SaveAsync(current with
        {
            OpenCodePath = OpenCodePath, CustomEndpoints = endpoints.Select(e => e.Settings).ToList(),
            ClaudePath = ClaudePath, ClaudeSettingSources = ClaudeSettingSources, CodexPath = CodexPath, CodexDisableUserMcpServers = CodexDisableUserMcpServers,
            GlobalConcurrency = (int)(GlobalConcurrency ?? 4), PerProviderConcurrency = (int)(PerProviderConcurrency ?? 3), PerProjectConcurrency = (int)(PerProjectConcurrency ?? 4), AllowParallelWriters = AllowParallelWriters,
            RequireIndependentReview = RequireIndependentReview,
            ProviderConcurrency = Providers.Where(p => p.Concurrency != null).ToDictionary(p => p.Provider.Id, p => (int)p.Concurrency!.Value, StringComparer.OrdinalIgnoreCase),
            Budget = new WorkflowBudget
            {
                MaxTasks = (int)(MaxTasks ?? 1000), MaxAttemptsPerTask = (int)(MaxAttempts ?? 3), MaxNonProgressContinuations = (int)(MaxNonProgress ?? 3), MaxIdenticalFailures = (int)(MaxIdenticalFailures ?? 3),
                TaskTimeoutMinutes = (int)(TaskTimeoutMinutes ?? 120), TaskIdleTimeoutMinutes = (int)(TaskIdleTimeoutMinutes ?? 20),
            },
            Theme = Theme, ToastsEnabled = ToastsEnabled, ToastSeconds = (int)(ToastSeconds ?? 8), ToastMinSeverity = ToastMinSeverity,
        });
        foreach (var (row, saved) in endpoints) row.Saved(saved);
        _removalWarned = null;
        _s.Pump.Post(ShowDefaultConcurrency);
        _s.Pump.Post(() => Message = $"Settings saved {DateTime.Now:HH:mm:ss}. Limits apply to newly dispatched tasks; budgets to new workflows.");
        await RefreshProvidersAsync();
        // The registry replaces its list on a change, and the main window has then checked the providers by itself.
        if (ReferenceEquals(providers, _s.Providers.All)) _ = _main.RefreshProvidersAsync();
    });

    // ------------------------------------------------------------ custom endpoints

    /// <summary>Marks the rows that cannot be saved. The settings service would drop them silently.</summary>
    private string? EndpointsProblem()
    {
        var invalid = Endpoints.Where(e => !e.Validate()).ToList();
        if (invalid.Count > 0) return "Not saved: " + string.Join("\n", invalid.Select(e => $"{(string.IsNullOrWhiteSpace(e.Name) ? "Custom endpoint" : e.Name.Trim())}: {e.Problem}"));
        return !CanStoreKeys && Endpoints.Any(e => e.EnteredKey.Length > 0) ? KeysNotSupported : null;
    }

    private List<(CustomEndpointRow Row, CustomEndpointSettings Settings)> CollectEndpoints()
    {
        var taken = Endpoints.Where(e => e.Id.Length > 0).Select(e => e.Id).ToList();
        var result = new List<(CustomEndpointRow, CustomEndpointSettings)>();
        foreach (var row in Endpoints)
        {
            var id = row.Id;
            if (id.Length == 0) taken.Add(id = SettingsService.EndpointId(row.Name, taken));
            var settings = row.ToSettings(id);
            result.Add((row, row.EnteredKey.Length == 0 ? settings : settings with { ProtectedApiKey = _s.Settings.ProtectKey(row.EnteredKey) }));
        }
        return result;
    }

    [RelayCommand]
    private void AddEndpoint() => Endpoints.Add(new CustomEndpointRow());

    /// <summary>Takes effect on save. For an endpoint in use the first call only names its users.</summary>
    [RelayCommand]
    private Task RemoveEndpoint(CustomEndpointRow row) => _s.RunAsync("Remove endpoint", async () =>
    {
        if (row.Id.Length > 0 && _removalWarned != row)
        {
            var users = (await _s.Agents.ListAgentsAsync()).Where(a => Uses(a.ProviderId) || a.Fallbacks.Any(f => Uses(f.ProviderId))).Select(a => a.Name).Distinct().ToList();
            if (users.Count > 0)
            {
                _removalWarned = row;
                Message = $"Still used by: {string.Join(", ", users)}. They will have no provider until you change them.";
                return;
            }
        }
        Endpoints.Remove(row);

        bool Uses(string providerId) => string.Equals(providerId, row.Id, StringComparison.OrdinalIgnoreCase);
    });

    /// <summary>A result describes only the path it was made with.</summary>
    partial void OnOpenCodePathChanged(string value) { foreach (var e in Endpoints) e.TestResult = ""; }

    /// <summary>Checks the entered values without saving them. The provider and its decrypted key live only in this method.</summary>
    [RelayCommand]
    private async Task TestEndpoint(CustomEndpointRow row)
    {
        if (row.ConnectionProblem() is { } problem) { row.ShowTestResult(problem, failed: true); return; }
        row.ShowTestResult("Testing…", failed: false);
        string result; bool failed;
        try
        {
            var id = row.Id.Length > 0 ? row.Id : SettingsService.EndpointId(row.Name ?? "", Endpoints.Select(e => e.Id));
            var endpoint = row.ToSettings(id);
            var provider = _s.Settings.CreateTestProvider(endpoint, row.EnteredKey, OpenCodePath);
            var status = await provider.GetStatusAsync(_closed.Token);
            failed = status.Error != null;
            result = status.Error ?? status.AuthDescription ?? "";
            // Only OpenCode's answer without models is about the server ("not authenticated"). Without a readable key, or when OpenCode itself fails, the typed models cannot be used either.
            if (failed && endpoint.Models.Count > 0 && status is { ExecutableFound: true, Authenticated: false } && provider is not UnusableEndpointProvider)
                result = $"Server did not list models: {result.TrimEnd('.')}. The {endpoint.Models.Count} typed models are used unverified.";
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) { result = ex.Message; failed = true; }
        // Edited in the meantime: the result would describe other values.
        if (row.TestResult == "Testing…") row.ShowTestResult(result, failed);
    }

    // ------------------------------------------------------------ agents

    [RelayCommand]
    private void NewAgent()
    {
        var a = new AgentEditorItem(new AgentDefinition { Id = Ids.New("agent"), Name = "New agent", ProviderId = ProviderIds.FirstOrDefault() ?? "claude", RoleType = AgentRoleType.Worker, Prompt = "Describe this agent's responsibility." }, this);
        FillOptions(a); Validate(a); a.IsDirty = true;
        Agents.Add(a); SelectedAgent = a;
    }

    [RelayCommand]
    private void DuplicateAgent()
    {
        if (SelectedAgent is not { } src) return;
        var copy = new AgentEditorItem(src.ToDefinition() with { Id = Ids.New("agent"), Name = src.Name + " (copy)", ProjectId = null, TemplateId = null }, this);
        FillOptions(copy); Validate(copy); copy.IsDirty = true;
        Agents.Add(copy); SelectedAgent = copy;
    }

    /// <summary>Creates a project-specific variant of the selected template for the currently selected project.</summary>
    [RelayCommand]
    private void CreateOverride()
    {
        if (SelectedAgent is not { IsOverride: false } src || _main.SelectedProject is not { } project) return;
        if (Agents.Any(a => a.TemplateId == src.Id && a.ProjectId == project.Id)) { Message = "This project already has an override for the selected agent."; return; }
        var o = new AgentEditorItem(src.ToDefinition() with { Id = Ids.New("agent"), ProjectId = project.Id, TemplateId = src.Id }, this) { ScopeText = $"Override for project '{project.Name}'" };
        FillOptions(o); Validate(o); o.IsDirty = true;
        Agents.Insert(Agents.IndexOf(src) + 1, o); SelectedAgent = o;
    }

    [RelayCommand]
    private Task SaveAgent() => _s.RunAsync("Save agent", async () =>
    {
        if (SelectedAgent is not { } a) return;
        Validate(a);
        if (!a.IsValid) { Message = "Not saved: " + a.Validation; return; }
        await _s.Agents.UpsertAgentAsync(a.ToDefinition());
        Message = $"Agent '{a.Name}' saved. Running sessions keep their settings; new sessions use the new ones.";
        await ReloadRolesAsync(a.Id);
        await _main.OnRolesChangedAsync();
    });

    /// <summary>Writes the built-in configuration back over the selected agent, if it is one of the nine built-in ones.</summary>
    [RelayCommand]
    private Task ResetAgent() => _s.RunAsync("Reset agent", async () =>
    {
        if (SelectedAgent is not { IsBuiltIn: true } a) { Message = "This is not one of the built-in agents, so it has no default. 'Reset all agents…' deletes everything and creates the nine built-in agents again."; return; }
        if (!await _s.Dialogs.ConfirmAsync("Reset agent", $"Reset '{a.Name}' to its default configuration? Everything you changed in it is replaced.", "Reset")) return;
        await DefaultTeams.ResetAgentAsync(_s.Agents, a.Id);
        Message = $"'{DefaultTeams.Find(a.Id)!.Name}' is back at its default configuration.";
        await ReloadRolesAsync(a.Id);
        await _main.OnRolesChangedAsync();
    });

    /// <summary>Deletes every agent and team and creates the built-in ones again.</summary>
    [RelayCommand]
    private Task ResetAllAgents() => _s.RunAsync("Reset all agents", async () =>
    {
        if (!await _s.Dialogs.ConfirmAsync("Reset all agents", "Delete ALL agents and teams and create the built-in ones again?\n\n"
            + $"Every agent is deleted, including the ones you created yourself and all project overrides. Every team is deleted. Then the {DefaultTeams.RecompAgents.Count} built-in agents and the team "
            + $"'{DefaultTeams.RecompTeamName}' are created as in a new installation, and every project uses that team.\n\nThis cannot be undone. Export your agents first if you want to keep them.", "Delete and reset")) return;
        await DefaultTeams.ResetAllAsync(_s.Agents, _s.Projects);
        Message = $"All agents and teams were deleted. The {DefaultTeams.RecompAgents.Count} built-in agents and '{DefaultTeams.RecompTeamName}' were created again.";
        await ReloadRolesAsync(null, DefaultTeams.RecompTeamId);
        await _main.OnRolesChangedAsync();
    });

    [RelayCommand]
    private Task DeleteAgent() => _s.RunAsync("Delete agent", async () =>
    {
        if (SelectedAgent is not { } a) return;
        var teams = await _s.Agents.ListTeamsAsync();
        if (!a.IsOverride && teams.FirstOrDefault(t => t.MemberAgentIds.Contains(a.Id)) is { } used) { Message = $"'{a.Name}' is a member of team '{used.Name}'. Remove it from the team first."; return; }
        if (!await _s.Dialogs.ConfirmAsync("Delete agent", $"Delete '{a.Name}'?", "Delete")) return;
        await _s.Agents.DeleteAgentAsync(a.Id);
        await ReloadRolesAsync();
        await _main.OnRolesChangedAsync();
    });

    // ------------------------------------------------------------ teams

    [RelayCommand]
    private async Task NewTeam()
    {
        var agents = await _s.Agents.ListAgentsAsync();
        var t = new TeamEditorItem(new TeamDefinition { Id = Ids.New("team"), Name = "New team", CoordinatorAgentId = "" }, agents);
        Teams.Add(t); SelectedTeam = t;
    }

    /// <summary>A copy of the selected team with the same members and coordinator. The agents themselves are shared, not copied.</summary>
    [RelayCommand]
    private async Task DuplicateTeam()
    {
        if (SelectedTeam is not { } src) return;
        var agents = await _s.Agents.ListAgentsAsync();
        var copy = new TeamEditorItem(src.ToDefinition() with { Id = Ids.New("team"), Name = src.Name.Trim() + " (copy)" }, agents);
        Teams.Add(copy); SelectedTeam = copy;
        Message = "The copy is saved with 'Save team'.";
    }

    [RelayCommand]
    private Task SaveSharedPrompt() => _s.RunAsync("Save shared prompt", async () =>
    {
        await _s.SettingsStore.SetAsync(DefaultTeams.SharedPromptKey, (SharedPrompt ?? "").Trim());
        Message = "Shared prompt saved. Running sessions keep theirs; new sessions use the new one.";
    });

    [RelayCommand]
    private void ResetSharedPrompt()
    {
        SharedPrompt = DefaultTeams.SharedPrompt;
        Message = "The built-in shared prompt is shown. It is saved with 'Save shared prompt'.";
    }

    [RelayCommand]
    private Task SaveTeam() => _s.RunAsync("Save team", async () =>
    {
        if (SelectedTeam is not { } t) return;
        var def = t.ToDefinition();
        var agents = await _s.Agents.ListAgentsAsync();
        var problem = def.Name.Length == 0 ? "A name is required." : def.CoordinatorAgentId.Length == 0 ? "A team needs exactly one coordinator. Select one of its members." : def.Validate(agents);
        var coordinator = agents.FirstOrDefault(a => a.Id == def.CoordinatorAgentId);
        if (problem == null && coordinator != null && coordinator.Permissions.Delegation == PermissionLevel.Deny) problem = $"'{coordinator.Name}' cannot coordinate: its Delegation permission is Deny.";
        if (problem == null && coordinator != null && _s.Providers.Find(coordinator.ProviderId)?.Capabilities.McpClient != Support.Supported) problem = $"'{coordinator.Name}' uses a provider that is not verified as a coordinator.";
        t.Validation = problem ?? "";
        if (problem != null) return;
        await _s.Agents.UpsertTeamAsync(def);
        Message = $"Team '{def.Name}' saved.";
        await ReloadRolesAsync(null, def.Id);
        await _main.OnRolesChangedAsync();
    });

    [RelayCommand]
    private Task DeleteTeam() => _s.RunAsync("Delete team", async () =>
    {
        if (SelectedTeam is not { } t) return;
        var used = (await _s.Projects.ListAsync()).FirstOrDefault(p => p.TeamId == t.Id);
        if (used != null) { Message = $"Team '{t.Name}' is assigned to project '{used.Name}'. Assign another team there first."; return; }
        if (!await _s.Dialogs.ConfirmAsync("Delete team", $"Delete team '{t.Name}'? Its agents are kept.", "Delete")) return;
        await _s.Agents.DeleteTeamAsync(t.Id);
        await ReloadRolesAsync();
        await _main.OnRolesChangedAsync();
    });

    // ------------------------------------------------------------ import / export

    [RelayCommand]
    private Task ExportRoles() => _s.RunAsync("Export roles", async () =>
    {
        var path = await _s.Dialogs.PickSaveFileAsync("Export roles and teams", "agentworkspace-roles.json", "json");
        if (path == null) return;
        await File.WriteAllTextAsync(path, RolesExchange.Export(await _s.Agents.ListAgentsAsync(), await _s.Agents.ListTeamsAsync()));
        Message = "Exported to " + path;
    });

    [RelayCommand]
    private Task ImportRoles() => _s.RunAsync("Import roles", async () =>
    {
        var path = await _s.Dialogs.PickOpenFileAsync("Import roles and teams", "json");
        if (path == null) return;
        var info = new FileInfo(path);
        if (info.Length > 4 * 1024 * 1024) { Message = "The file is too large to be a roles document."; return; }
        // Imported definitions always get new IDs: an import never overwrites existing roles or teams.
        var result = RolesExchange.Import(await File.ReadAllTextAsync(path), ProviderIds.ToList(), keepIds: false);
        foreach (var a in result.Agents) await _s.Agents.UpsertAgentAsync(a);
        foreach (var t in result.Teams) await _s.Agents.UpsertTeamAsync(t);
        Message = $"Imported {result.Agents.Count} agent(s) and {result.Teams.Count} team(s)." + (result.Errors.Count > 0 ? "\n" + string.Join("\n", result.Errors) : "");
        await ReloadRolesAsync();
        await _main.OnRolesChangedAsync();
    });
}
