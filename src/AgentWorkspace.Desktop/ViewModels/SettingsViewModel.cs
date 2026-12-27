using System.Collections.ObjectModel;
using AgentWorkspace.Core.Domain;
using AgentWorkspace.Core.Permissions;
using AgentWorkspace.Core.Providers;
using AgentWorkspace.Core.Tasks;
using AgentWorkspace.Desktop.Services;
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

    public AgentFallback ToFallback() => new(ProviderId, (Model ?? "").Trim(), (Effort ?? "").Trim());
}

public sealed partial class AgentEditorItem : ObservableObject
{
    private readonly SettingsViewModel _owner;
    public AgentEditorItem(AgentDefinition a, SettingsViewModel owner)
    {
        _owner = owner; Id = a.Id; ProjectId = a.ProjectId; TemplateId = a.TemplateId; ModelPreference = a.ModelPreference;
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
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Display))] private string _name;
    [ObservableProperty] private string _providerId;
    [ObservableProperty] private string _model;
    [ObservableProperty] private string _effort;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsCoordinator))] private AgentRoleType _roleType;
    [ObservableProperty] private string _prompt;
    [ObservableProperty] private decimal? _maxConcurrency;
    [ObservableProperty] private string _validation = "";
    [ObservableProperty] private bool _isValid = true;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Display))] private bool _isDirty;
    [ObservableProperty] private string _scopeText = "Global template";
    public string Display => (IsOverride ? "↳ " : "") + Name + (IsDirty ? " *" : "");

    private void Touch() { IsDirty = true; _owner.Validate(this); }
    partial void OnNameChanged(string value) => Touch();
    partial void OnProviderIdChanged(string value) { _owner.FillOptions(this); Touch(); }
    partial void OnModelChanged(string value) { _owner.FillEfforts(this); Touch(); }
    partial void OnEffortChanged(string value) => Touch();
    partial void OnRoleTypeChanged(AgentRoleType value) => Touch();
    partial void OnPromptChanged(string value) => Touch();
    partial void OnMaxConcurrencyChanged(decimal? value) => Touch();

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

    public SettingsViewModel(AppServices services, MainViewModel main)
    {
        _s = services; _main = main;
        var c = services.Settings.Current;
        _claudePath = c.ClaudePath; _claudeSettingSources = c.ClaudeSettingSources; _codexPath = c.CodexPath; _codexDisableUserMcpServers = c.CodexDisableUserMcpServers;
        _globalConcurrency = c.GlobalConcurrency; _perProviderConcurrency = c.PerProviderConcurrency; _perProjectConcurrency = c.PerProjectConcurrency; _allowParallelWriters = c.AllowParallelWriters;
        _maxTasks = c.Budget.MaxTasks; _maxAttempts = c.Budget.MaxAttemptsPerTask; _maxNonProgress = c.Budget.MaxNonProgressContinuations; _maxIdenticalFailures = c.Budget.MaxIdenticalFailures;
        _taskTimeoutMinutes = c.Budget.TaskTimeoutMinutes; _taskIdleTimeoutMinutes = c.Budget.TaskIdleTimeoutMinutes;
        _theme = c.Theme; _toastsEnabled = c.ToastsEnabled; _toastSeconds = c.ToastSeconds; _toastMinSeverity = c.ToastMinSeverity;
        foreach (var p in services.Providers.All) Providers.Add(new ProviderInfoViewModel(p));
        ProjectName = main.SelectedProject?.Name;
        services.Limits.Changed += OnProviderLimitChanged;
        foreach (var info in Providers) UpdateLimitText(info);
    }

    /// <summary>Releases the subscription to the application-wide limit tracker; called when the settings window closes.</summary>
    public void Dispose() => _s.Limits.Changed -= OnProviderLimitChanged;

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
    public IReadOnlyList<string> ProviderIds => _s.Providers.All.Select(p => p.Id).ToList();
    public static IReadOnlyList<string> Themes { get; } = ["Dark", "Light", "System"];
    public static IReadOnlyList<NotificationSeverity> Severities { get; } = Enum.GetValues<NotificationSeverity>();
    public string? ProjectName { get; }
    public bool HasProject => ProjectName != null;
    public string DataDirectory => AppPaths.DataDirectory();

    [ObservableProperty] private string _claudePath;
    [ObservableProperty] private string _claudeSettingSources;
    [ObservableProperty] private string _codexPath;
    [ObservableProperty] private bool _codexDisableUserMcpServers;
    [ObservableProperty] private decimal? _globalConcurrency;
    [ObservableProperty] private decimal? _perProviderConcurrency;
    [ObservableProperty] private decimal? _perProjectConcurrency;
    [ObservableProperty] private bool _allowParallelWriters;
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
        foreach (var info in Providers)
        {
            string status; bool ok; IReadOnlyList<ModelInfo> models = [];
            try
            {
                var st = await info.Provider.GetStatusAsync(CancellationToken.None);
                ok = st.ExecutableFound && st.Authenticated != false;
                status = !st.ExecutableFound ? "Executable not found. " + st.Error
                    : $"{st.ExecutablePath}\nVersion: {st.Version ?? "unknown"}\nLogin: {(st.Authenticated == true ? st.AuthDescription ?? "authenticated" : st.Authenticated == false ? "NOT logged in — " + st.Error : "not verified")}";
                if (ok) models = await info.Provider.ListModelsAsync(CancellationToken.None);
            }
            catch (Exception ex) { ok = false; status = "Check failed: " + ex.Message; }
            _models[info.Provider.Id] = models;
            _s.Pump.Post(() =>
            {
                info.Status = status; info.IsOk = ok; info.ModelInfos = models;
                info.Models.Clear();
                foreach (var m in models)
                    info.Models.Add($"{m.Id}{(m.IsDefault ? "  (default)" : "")}{(m.ResolvedModel != null && m.ResolvedModel != m.Id ? "  → " + m.ResolvedModel : "")}   effort: {(m.SupportedEfforts.Count == 0 ? "not configurable" : string.Join(", ", m.SupportedEfforts))}");
                if (ok && models.Count == 0) info.Models.Add("The provider reported no models.");
                foreach (var a in Agents) { var dirty = a.IsDirty; FillOptions(a); Validate(a); a.IsDirty = dirty; }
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
        var current = _s.Settings.Current;
        await _s.Settings.SaveAsync(current with
        {
            ClaudePath = ClaudePath, ClaudeSettingSources = ClaudeSettingSources, CodexPath = CodexPath, CodexDisableUserMcpServers = CodexDisableUserMcpServers,
            GlobalConcurrency = (int)(GlobalConcurrency ?? 4), PerProviderConcurrency = (int)(PerProviderConcurrency ?? 3), PerProjectConcurrency = (int)(PerProjectConcurrency ?? 4), AllowParallelWriters = AllowParallelWriters,
            Budget = new WorkflowBudget
            {
                MaxTasks = (int)(MaxTasks ?? 1000), MaxAttemptsPerTask = (int)(MaxAttempts ?? 3), MaxNonProgressContinuations = (int)(MaxNonProgress ?? 3), MaxIdenticalFailures = (int)(MaxIdenticalFailures ?? 3),
                TaskTimeoutMinutes = (int)(TaskTimeoutMinutes ?? 120), TaskIdleTimeoutMinutes = (int)(TaskIdleTimeoutMinutes ?? 20),
            },
            Theme = Theme, ToastsEnabled = ToastsEnabled, ToastSeconds = (int)(ToastSeconds ?? 8), ToastMinSeverity = ToastMinSeverity,
        });
        _s.Pump.Post(() => Message = $"Settings saved {DateTime.Now:HH:mm:ss}. Limits apply to newly dispatched tasks; budgets to new workflows.");
        await RefreshProvidersAsync();
        _ = _main.RefreshProvidersAsync();
    });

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
