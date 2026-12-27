using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using AgentWorkspace.Core.Domain;
using AgentWorkspace.Core.Permissions;
using AgentWorkspace.Core.Providers;
using AgentWorkspace.Core.Tasks;
using AgentWorkspace.Desktop.Services;
using AgentWorkspace.Infrastructure;
using AgentWorkspace.Orchestration;
using AgentWorkspace.Providers.OpenCode;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AgentWorkspace.Desktop.ViewModels;

public sealed partial class ProjectItemViewModel(Project project) : ObservableObject
{
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Name), nameof(Path), nameof(GroupName))] private Project _project = project;
    [ObservableProperty] private bool _showGroupHeader;
    public string Id => Project.Id;
    public string Name => Project.Name;
    public string Path => Project.PrimaryDirectory;
    public string GroupName => Project.Group.Length == 0 ? "Ungrouped" : Project.Group;
}

/// <summary>What the dot in front of a session says. Attention: the session waits for the user.</summary>
public enum SessionMark { None, Running, Attention, Done, Failed }

/// <summary>Where the work of a session stands: the task of a worker session, the workflow of a coordinator session. A direct chat has neither.</summary>
public readonly record struct SessionProgress(SessionMark Mark, string Text)
{
    public static SessionProgress Of(TaskRecord t) => t.State switch
    {
        TaskState.Running => new(SessionMark.Running, "Running"),
        TaskState.Completed => new(SessionMark.Done, "Completed"),
        TaskState.Failed => new(SessionMark.Failed, "Failed"),
        TaskState.Cancelled => new(SessionMark.Failed, "Cancelled"),
        TaskState.Interrupted => new(SessionMark.Attention, "Interrupted"),
        TaskState.WaitingForApproval => new(SessionMark.Attention, "Waiting for approval"),
        TaskState.WaitingForInput => new(SessionMark.Attention, "Waiting for input"),
        TaskState.WaitingForDependency => new(SessionMark.None, "Waiting for dependency"),
        TaskState.Paused => new(SessionMark.None, "On hold"),
        _ => new(SessionMark.None, t.State.ToString()),
    };

    public static SessionProgress Of(WorkflowRecord w) => w.State switch
    {
        WorkflowState.WaitingForTasks => new(SessionMark.Running, "Waiting for tasks"),
        WorkflowState.WaitingForUser => new(SessionMark.Attention, "Waiting for you"),
        WorkflowState.Completed => new(SessionMark.Done, "Completed"),
        WorkflowState.Stopped => new(SessionMark.Failed, "Stopped"),
        _ => new(SessionMark.None, "Active"),
    };
}

public sealed partial class SessionItemViewModel(AgentSessionRecord record, string agentName, bool isChild, MainViewModel owner) : ObservableObject
{
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Title), nameof(Subtitle))] private AgentSessionRecord _record = record;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Mark), nameof(StatusText), nameof(Subtitle), nameof(IsRunning), nameof(NeedsAttention), nameof(IsDone), nameof(IsFailed))] private bool _isBusy;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Mark), nameof(StatusText), nameof(Subtitle), nameof(IsRunning), nameof(NeedsAttention), nameof(IsDone), nameof(IsFailed))] private SessionProgress _progress;
    public string Id => Record.Id;
    public string Title => Record.Title;
    /// <summary>A turn that is running right now outranks what the task or workflow last reported.</summary>
    public SessionMark Mark => IsBusy ? SessionMark.Running : Progress.Mark;
    public string StatusText => IsBusy ? "Working" : Progress.Text ?? "";
    public bool IsRunning => Mark == SessionMark.Running;
    public bool NeedsAttention => Mark == SessionMark.Attention;
    public bool IsDone => Mark == SessionMark.Done;
    public bool IsFailed => Mark == SessionMark.Failed;
    public string Subtitle => string.Join(" · ", new[] { IsChild ? "" : Record.Kind.ToString(), agentName, StatusText, $"{Record.UpdatedAt.ToLocalTime():MMM d HH:mm}" }.Where(p => p.Length > 0));
    public bool IsWorker => Record.Kind == SessionKind.Worker;
    /// <summary>A worker session shown below the coordinator session that started it.</summary>
    public bool IsChild => isChild;
    public bool IsCoordinator => Record.Kind == SessionKind.Coordinator;
    [RelayCommand] private Task Open() => owner.OpenSessionAsync(Record);
    [RelayCommand] private Task Delete() => owner.DeleteSessionAsync(Record);
}

public sealed partial class AgentItemViewModel(AgentDefinition agent, bool isCoordinator, bool isOverridden, MainViewModel owner) : ObservableObject
{
    public AgentDefinition Agent => agent;
    public string Name => agent.Name;
    public bool IsCoordinator => isCoordinator;
    public bool IsOverridden => isOverridden;
    public string Role => isCoordinator ? "Coordinator" : agent.RoleType.ToString();
    /// <summary>The provider is not registered: not installed, a removed or disabled endpoint, or an unknown ID.</summary>
    public bool ProviderMissing => owner.Services.Providers.Find(agent.ProviderId) == null;
    public bool CanChat => agent.Enabled && !ProviderMissing;
    public string ProviderText => string.Join(" · ", new[]
    {
        agent.Enabled ? "" : "disabled", agent.ProviderId + (ProviderMissing ? " (not configured)" : ""), agent.Model.Length > 0 ? agent.Model : "provider default",
        agent.Effort == ModelResolver.HighestEffort ? "highest effort" : agent.Effort, agent.Background ? "background" : "",
    }.Where(x => x.Length > 0));
    public string PermissionText => string.Join(" · ", Enum.GetValues<PermissionCategory>().Where(c => agent.Permissions.Get(c) != PermissionLevel.Deny).Select(c => $"{c}: {agent.Permissions.Get(c)}"));
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ActiveText), nameof(IsActive))] private int _activeTasks;
    public bool IsActive => ActiveTasks > 0;
    public string ActiveText => ActiveTasks > 0 ? $"{ActiveTasks} running" : "";
    [RelayCommand] private Task StartChat() => owner.NewDirectSessionAsync(agent);
}

/// <summary>Shell view model: navigation, panels and status. It forwards user intent to backend services and mirrors their events.</summary>
public sealed partial class MainViewModel : ObservableObject
{
    private sealed record Busy(string SessionId, bool IsBusy);
    private sealed record Paused(bool IsPaused);

    private readonly AppServices _s;
    private readonly CoalescingBuffer<object> _events;
    private readonly CoalescingBuffer<OutputLine> _outputBuffer;
    private readonly ConcurrentDictionary<string, ChatViewModel> _chatsBySession = new();
    private readonly ConcurrentDictionary<string, string> _sessionLabels = new();
    private readonly HashSet<string> _busy = [];
    /// <summary>Progress per session, with the creation and change time of the task or workflow it comes from: the newest one counts, in its latest state.</summary>
    private readonly Dictionary<string, (DateTimeOffset From, DateTimeOffset Changed, SessionProgress Progress)> _progress = [];
    private Dictionary<string, string> _agentNames = new();
    private bool _hooked;
    private volatile bool _stopped;
    /// <summary>Number of the latest provider check; an older one that is still running stops.</summary>
    private int _providerCheck;

    public MainViewModel(AppServices services)
    {
        _s = services;
        Tasks = new TaskMonitorViewModel(services, this);
        Git = new GitViewModel(services);
        Approvals = new ApprovalsViewModel(services);
        _events = new CoalescingBuffer<object>(services.Pump, OnBatch, maxPending: 50000);
        _outputBuffer = new CoalescingBuffer<OutputLine>(services.Pump, Output.AddRange, maxPending: 20000, minInterval: TimeSpan.FromMilliseconds(100));
        SelectedSessions.CollectionChanged += (_, _) => DeleteSelectedSessionsCommand.NotifyCanExecuteChanged();
    }

    public AppServices Services => _s;
    public NotificationService Notifications => _s.Notifications;
    public TaskMonitorViewModel Tasks { get; }
    public ActivityViewModel Activity { get; } = new();
    public OutputViewModel Output { get; } = new();
    public GitViewModel Git { get; }
    public ApprovalsViewModel Approvals { get; }
    public ObservableCollection<ProjectItemViewModel> Projects { get; } = [];
    public ObservableCollection<SessionItemViewModel> Sessions { get; } = [];
    /// <summary>The sessions marked in the list; the list writes to it.</summary>
    public ObservableCollection<SessionItemViewModel> SelectedSessions { get; } = [];
    public ObservableCollection<AgentItemViewModel> TeamAgents { get; } = [];
    public ObservableCollection<ChatViewModel> Chats { get; } = [];
    public ObservableCollection<TeamDefinition> Teams { get; } = [];
    public ObservableCollection<string> EditDirectories { get; } = [];
    public ObservableCollection<InstructionFile> InstructionFiles { get; } = [];
    public event Action? SettingsRequested;

    [ObservableProperty] private ProjectItemViewModel? _selectedProject;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasChat))] private ChatViewModel? _selectedChat;
    [ObservableProperty] private bool _isStarting = true;
    [ObservableProperty] private string _startupText = "Starting…";
    [ObservableProperty] private bool _showLeft = true;
    [ObservableProperty] private bool _showRight = true;
    [ObservableProperty] private bool _showBottom = true;
    [ObservableProperty] private bool _isNotificationCenterOpen;
    [ObservableProperty] private int _bottomTabIndex;
    [ObservableProperty] private int _rightTabIndex;
    [ObservableProperty] private int _leftTabIndex;
    [ObservableProperty] private bool _schedulerPaused;
    [ObservableProperty] private int _activeAgents;
    [ObservableProperty] private string _statusProject = "No project";
    [ObservableProperty] private string _providerStatus = "Checking providers…";
    [ObservableProperty] private bool _hasProject;
    [ObservableProperty] private string _teamName = "";
    [ObservableProperty] private bool _showWorkerSessions = true;
    /// <summary>Age limit of the session clean-up, in days since the last use.</summary>
    [ObservableProperty] private decimal? _cleanupDays = 30;
    // project editor
    [ObservableProperty] private string _editName = "";
    [ObservableProperty] private string _editGroup = "";
    [ObservableProperty] private string _editInstructions = "";
    [ObservableProperty] private TeamDefinition? _editTeam;
    public bool HasChat => SelectedChat != null;

    public string AgentName(string agentId) => _agentNames.GetValueOrDefault(agentId, agentId);

    // ------------------------------------------------------------ startup / shutdown

    public async Task InitializeAsync()
    {
        try
        {
            StartupText = "Opening database and recovering state…";
            await _s.Runtime.StartAsync(seedDefaults: true, afterDatabaseReady: _s.Settings.LoadAsync);
            Hook();
            await _s.Notifications.LoadAsync();
            await ReloadAgentsAsync();
            await Approvals.LoadAsync();
            var projects = await _s.Projects.ListAsync();
            var settings = _s.Settings.Current;
            _s.Pump.Post(() =>
            {
                ShowLeft = settings.ShowLeft; ShowRight = settings.ShowRight; ShowBottom = settings.ShowBottom;
                SchedulerPaused = _s.Scheduler.Paused;
                SetProjects(projects);
                SelectedProject = Projects.FirstOrDefault(p => p.Id == settings.LastProjectId) ?? Projects.FirstOrDefault();
                IsStarting = false;
            });
            _ = RefreshProvidersAsync();
        }
        catch (Exception ex)
        {
            _s.Log.Write("error", "Startup failed: " + ex);
            _s.Pump.Post(() => StartupText = "Startup failed: " + ex.Message);
            _s.Notifications.Notify(NotificationSeverity.Error, "Startup failed", ex.Message, "app");
        }
    }

    public async Task ShutdownAsync(AppSettings? layout)
    {
        _stopped = true;
        _s.Providers.Changed -= OnProvidersChanged;
        try
        {
            if (layout != null) await _s.Settings.SaveAsync(layout with { LastProjectId = SelectedProject?.Id, ShowLeft = ShowLeft, ShowRight = ShowRight, ShowBottom = ShowBottom });
        }
        catch (Exception ex) { _s.Log.Write("error", "Saving layout failed: " + ex.Message); }
        await _s.Runtime.StopAsync();
    }

    private void Hook()
    {
        if (_hooked) return;
        _hooked = true;
        var e = _s.Events;
        e.SessionEvent += OnSessionEventOffThread;
        e.TaskChanged += t => _events.Add(t);
        e.WorkflowChanged += w => _events.Add(w);
        e.ApprovalChanged += a => _events.Add(a);
        e.UserInputChanged += q => _events.Add(q);
        e.SessionChanged += s => _events.Add(s);
        e.MessageAppended += m => _events.Add(m);
        e.SessionBusyChanged += (id, busy) => _events.Add(new Busy(id, busy));
        _s.Scheduler.PausedChanged += p => _events.Add(new Paused(p));
        _s.Providers.Changed += OnProvidersChanged;
        _s.Log.Line += l => _outputBuffer.Add(new OutputLine("", "app", l, l.Contains("[error]") || l.Contains("[critical]")));
    }

    /// <summary>Raised on the thread that saved the settings.</summary>
    private void OnProvidersChanged() => _s.Pump.Post(() => { if (!_stopped) _ = RefreshProvidersAsync(); });

    /// <summary>Runs on provider threads. High-frequency events are only buffered here; nothing touches the UI.</summary>
    private void OnSessionEventOffThread(SessionEventArgs e)
    {
        switch (e.Event)
        {
            case TextDelta d:
                if (_chatsBySession.TryGetValue(e.SessionId, out var chat)) chat.BufferDelta(d.MessageId, d.Text);
                return;
            case CommandOutput c:
                foreach (var line in OutputViewModel.Split(c.At, Label(e.SessionId), c.Text, false)) _outputBuffer.Add(line);
                return;
            case RawDiagnostic r:
                foreach (var line in OutputViewModel.Split(r.At, Label(e.SessionId) + " " + r.Stream, r.Line, r.Stream != "stdout")) _outputBuffer.Add(line);
                return;
        }
        _events.Add(e);
    }

    private string Label(string sessionId) => _sessionLabels.GetValueOrDefault(sessionId, "session");

    // ------------------------------------------------------------ batched event handling (UI thread)

    private void OnBatch(List<object> batch)
    {
        var teamCountsDirty = false;
        foreach (var o in batch)
        {
            switch (o)
            {
                case SessionEventArgs e:
                    _chatsBySession.GetValueOrDefault(e.SessionId)?.OnSessionEvent(e.Event);
                    AddActivity(e);
                    break;
                case ChatMessage m:
                    _chatsBySession.GetValueOrDefault(m.SessionId)?.OnMessageAppended(m);
                    break;
                case TaskRecord t:
                    Tasks.OnTaskChanged(t);
                    foreach (var chat in Chats) chat.OnTaskChanged(t);
                    Activity.Add(t.UpdatedAt, "scheduler", $"{t.Title} → {t.State}{(string.IsNullOrEmpty(t.StateReason) ? "" : " (" + t.StateReason + ")")}", t.State is TaskState.Failed or TaskState.Interrupted);
                    if (t.IsTerminal && t.ProjectId == SelectedProject?.Id) Git.RequestRefresh();
                    if (t.WorkerSessionId != null) SetProgress(t.WorkerSessionId, t.CreatedAt, t.UpdatedAt, SessionProgress.Of(t));
                    teamCountsDirty = true;
                    break;
                case WorkflowRecord w:
                    foreach (var chat in Chats) chat.OnWorkflowChanged(w);
                    SetProgress(w.CoordinatorSessionId, w.CreatedAt, w.UpdatedAt, SessionProgress.Of(w));
                    break;
                case ApprovalRequest a:
                    Approvals.OnApprovalChanged(a);
                    if (a.State == ApprovalState.Pending) { ShowBottom = true; BottomTabIndex = 3; }
                    break;
                case UserInputRequest q:
                    Approvals.OnUserInputChanged(q);
                    foreach (var chat in Chats) chat.OnUserInputChanged(q);
                    break;
                case AgentSessionRecord s:
                    _sessionLabels[s.Id] = AgentName(s.AgentId);
                    Tasks.OnSessionChanged(s);
                    _chatsBySession.GetValueOrDefault(s.Id)?.OnSessionChanged(s);
                    if (s.ProjectId == SelectedProject?.Id) UpsertSession(s);
                    break;
                case Busy b:
                    if (b.IsBusy) _busy.Add(b.SessionId); else _busy.Remove(b.SessionId);
                    if (_chatsBySession.TryGetValue(b.SessionId, out var c)) c.IsBusy = b.IsBusy;
                    var item = Sessions.FirstOrDefault(x => x.Id == b.SessionId);
                    if (item != null) item.IsBusy = b.IsBusy;
                    ActiveAgents = _busy.Count;
                    break;
                case Paused p:
                    SchedulerPaused = p.IsPaused;
                    break;
            }
        }
        if (teamCountsDirty) UpdateTeamCounts();
    }

    private void AddActivity(SessionEventArgs e)
    {
        var who = Label(e.SessionId);
        switch (e.Event)
        {
            case TurnStarted: Activity.Add(e.Event.At, who, "turn started"); break;
            case TurnCompleted t: Activity.Add(t.At, who, $"turn {t.Outcome.ToString().ToLowerInvariant()}{(string.IsNullOrEmpty(t.Error) ? "" : ": " + t.Error)}", t.Outcome == TurnOutcome.Failed); break;
            case ToolCallStarted t: Activity.Add(t.At, who, ToolSummary.Of(t.ToolName, t.InputJson)); break;
            case ToolCallCompleted { IsError: true } t: Activity.Add(t.At, who, $"tool {t.ToolName} failed", true); break;
            case FileOperationObserved f: Activity.Add(f.At, who, $"{f.Operation} {f.Path}"); break;
            case ApprovalRequested a: Activity.Add(a.At, who, $"approval requested: {a.ToolName} — {a.Summary}"); break;
            case ApprovalAutoResolved a: Activity.Add(a.At, who, $"{a.Decision.ToString().ToLowerInvariant()} by policy: {a.ToolName} ({a.Reason})", a.Decision == ApprovalDecision.Deny); break;
            case ProviderError p: Activity.Add(p.At, who, $"{p.Kind}: {p.Message}", true); break;
            case ReasoningSummary: Activity.Add(e.Event.At, who, "reasoning summary received"); break;
        }
    }

    // ------------------------------------------------------------ projects

    private void SetProjects(IReadOnlyList<Project> projects)
    {
        var selected = SelectedProject?.Id;
        Projects.Clear();
        string? group = null;
        foreach (var p in projects.OrderBy(p => p.Group.Length == 0 ? 1 : 0).ThenBy(p => p.Group, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase))
        {
            var vm = new ProjectItemViewModel(p) { ShowGroupHeader = group != p.Group };
            group = p.Group;
            Projects.Add(vm);
        }
        if (selected != null) SelectedProject = Projects.FirstOrDefault(p => p.Id == selected);
    }

    partial void OnSelectedProjectChanged(ProjectItemViewModel? value) => _ = LoadProjectAsync(value?.Project);

    private async Task LoadProjectAsync(Project? project)
    {
        try
        {
            var sessions = project == null ? [] : await _s.Sessions.ListSessionsAsync(project.Id);
            var workflows = project == null ? [] : await _s.Tasks.ListWorkflowsAsync(project.Id);
            var tasks = project == null ? [] : (await _s.Tasks.ListTasksInStatesAsync(Enum.GetValues<TaskState>())).Where(t => t.ProjectId == project.Id && t.WorkerSessionId != null).ToList();
            var teams = await _s.Agents.ListTeamsAsync();
            var agents = await _s.Agents.ListAgentsAsync();
            var files = project == null ? [] : await Task.Run(() => ProjectInspector.DiscoverInstructions(project.AllDirectories));
            if (project != null) await _s.Projects.UpsertAsync(project with { LastOpenedAt = DateTimeOffset.UtcNow });
            await Tasks.LoadAsync(project?.Id);
            _s.Pump.Post(() =>
            {
                if (SelectedProject?.Project.Id != project?.Id) return;
                HasProject = project != null;
                StatusProject = project?.Name ?? "No project";
                Teams.Clear(); foreach (var t in teams) Teams.Add(t);
                Sessions.Clear();
                foreach (var w in workflows) SetProgress(w.CoordinatorSessionId, w.CreatedAt, w.UpdatedAt, SessionProgress.Of(w));
                foreach (var t in tasks) SetProgress(t.WorkerSessionId!, t.CreatedAt, t.UpdatedAt, SessionProgress.Of(t));
                foreach (var (s, child) in InTreeOrder(sessions))
                {
                    _sessionLabels[s.Id] = AgentName(s.AgentId);
                    Sessions.Add(NewSessionItem(s, child));
                }
                TeamAgents.Clear();
                var team = teams.FirstOrDefault(t => t.Id == project?.TeamId);
                TeamName = team?.Name ?? (project == null ? "" : "No team assigned");
                if (team != null && project != null)
                    foreach (var id in team.MemberAgentIds)
                    {
                        var template = agents.FirstOrDefault(a => a.Id == id);
                        if (template == null) continue;
                        var effective = AgentOverrides.Effective(template, agents, project.Id);
                        TeamAgents.Add(new AgentItemViewModel(effective, id == team.CoordinatorAgentId, !ReferenceEquals(effective, template), this));
                    }
                EditName = project?.Name ?? ""; EditGroup = project?.Group ?? ""; EditInstructions = project?.Instructions ?? "";
                EditTeam = team;
                EditDirectories.Clear(); if (project != null) foreach (var d in project.AdditionalDirectories) EditDirectories.Add(d);
                InstructionFiles.Clear(); foreach (var f in files) InstructionFiles.Add(f);
                Git.SetProject(project);
                UpdateTeamCounts();
            });
        }
        catch (Exception ex) { _s.Notifications.Notify(NotificationSeverity.Error, "Loading the project failed", ex.Message, "app"); }
    }

    private void UpdateTeamCounts()
    {
        foreach (var a in TeamAgents) a.ActiveTasks = Tasks.Items.Count(t => t.IsRunning && t.Record.AgentId == a.Agent.Id);
    }

    private void UpsertSession(AgentSessionRecord s)
    {
        var existing = Sessions.FirstOrDefault(x => x.Id == s.Id);
        if (existing != null) { existing.Record = s; return; }
        // A new worker session goes below the last one of its coordinator session; anything else to the top.
        var parent = s.ParentSessionId == null ? -1 : Sessions.ToList().FindIndex(x => x.Id == s.ParentSessionId);
        if (parent < 0) { Sessions.Insert(0, NewSessionItem(s, false)); return; }
        var at = parent + 1;
        while (at < Sessions.Count && Sessions[at].IsChild) at++;
        Sessions.Insert(at, NewSessionItem(s, true));
    }

    private SessionItemViewModel NewSessionItem(AgentSessionRecord s, bool child) =>
        new(s, AgentName(s.AgentId), child, this) { IsBusy = _busy.Contains(s.Id), Progress = _progress.GetValueOrDefault(s.Id).Progress };

    /// <summary>Coordinator and direct sessions by the last use of anything in them, newest first; below each coordinator its worker sessions in the order they were started.</summary>
    internal static IEnumerable<(AgentSessionRecord Session, bool Child)> InTreeOrder(IReadOnlyList<AgentSessionRecord> sessions)
    {
        var ids = sessions.Select(s => s.Id).ToHashSet();
        var children = sessions.Where(s => s.ParentSessionId != null && ids.Contains(s.ParentSessionId)).ToLookup(s => s.ParentSessionId!);
        foreach (var root in sessions.Where(s => s.ParentSessionId == null || !ids.Contains(s.ParentSessionId)).OrderByDescending(r => children[r.Id].Select(c => c.UpdatedAt).Append(r.UpdatedAt).Max()))
        {
            yield return (root, false);
            foreach (var child in children[root.Id].OrderBy(c => c.CreatedAt)) yield return (child, true);
        }
    }

    private void SetProgress(string sessionId, DateTimeOffset from, DateTimeOffset changed, SessionProgress progress)
    {
        // A list read from the store can be older than a change that has already arrived.
        if (_progress.TryGetValue(sessionId, out var known) && (known.From > from || known.From == from && known.Changed > changed)) return;
        _progress[sessionId] = (from, changed, progress);
        var item = Sessions.FirstOrDefault(x => x.Id == sessionId);
        if (item != null) item.Progress = progress;
    }

    public async Task ReloadAgentsAsync()
    {
        var agents = await _s.Agents.ListAgentsAsync();
        _agentNames = agents.Where(a => !AgentOverrides.IsOverride(a)).ToDictionary(a => a.Id, a => a.Name);
    }

    /// <summary>Called after roles or teams were edited: refreshes names and the team panel.</summary>
    public async Task OnRolesChangedAsync()
    {
        _s.Scheduler.Signal(); // a queued task may be able to run with the changed agent
        await ReloadAgentsAsync();
        await LoadProjectAsync(SelectedProject?.Project);
    }

    /// <summary>Registers an existing directory as a project. Nothing is copied, no branch or worktree is created, no file is written.</summary>
    [RelayCommand]
    private Task AddProject() => _s.RunAsync("Open project", async () =>
    {
        var dir = await _s.Dialogs.PickFolderAsync("Open an existing project directory");
        if (dir != null) await AddProjectDirectoryAsync(dir);
    });

    public async Task<Project?> AddProjectDirectoryAsync(string directory)
    {
        if (ProjectInspector.ValidateDirectory(directory) is { } problem) { _s.Notifications.Notify(NotificationSeverity.Error, "Cannot open the directory", problem, "projects"); return null; }
        var canonical = PathCanonicalizer.Canonicalize(directory);
        var existing = (await _s.Projects.ListAsync()).FirstOrDefault(p => string.Equals(PathCanonicalizer.Canonicalize(p.PrimaryDirectory), canonical, PathCanonicalizer.Comparison));
        var now = DateTimeOffset.UtcNow;
        var project = existing ?? new Project { Id = Ids.New("prj"), Name = Path.GetFileName(PathCanonicalizer.TrimSeparator(canonical)) is { Length: > 0 } n ? n : canonical, PrimaryDirectory = canonical, TeamId = DefaultTeams.RecompTeamId, CreatedAt = now, LastOpenedAt = now };
        if (existing == null) await _s.Projects.UpsertAsync(project);
        var all = await _s.Projects.ListAsync();
        _s.Pump.Post(() => { SetProjects(all); SelectedProject = Projects.FirstOrDefault(p => p.Id == project.Id); });
        return project;
    }

    [RelayCommand]
    private Task SaveProject() => _s.RunAsync("Save project", async () =>
    {
        if (SelectedProject is not { } sel) return;
        if (string.IsNullOrWhiteSpace(EditName)) { _s.Notifications.Notify(NotificationSeverity.Warning, "The project needs a name", "", "projects"); return; }
        var updated = sel.Project with { Name = EditName.Trim(), Group = EditGroup.Trim(), Instructions = EditInstructions, TeamId = EditTeam?.Id, AdditionalDirectories = EditDirectories.ToList() };
        await _s.Projects.UpsertAsync(updated);
        var all = await _s.Projects.ListAsync();
        _s.Pump.Post(() => { SetProjects(all); SelectedProject = Projects.FirstOrDefault(p => p.Id == updated.Id); });
    });

    [RelayCommand]
    private Task AddDirectory() => _s.RunAsync("Add directory", async () =>
    {
        var dir = await _s.Dialogs.PickFolderAsync("Add an additional working directory (for example a shared recomp_kit)");
        if (dir == null) return;
        if (ProjectInspector.ValidateDirectory(dir) is { } problem) { _s.Notifications.Notify(NotificationSeverity.Error, "Cannot add the directory", problem, "projects"); return; }
        var canonical = PathCanonicalizer.Canonicalize(dir);
        if (!EditDirectories.Contains(canonical, PathCanonicalizer.Comparer) && !string.Equals(canonical, SelectedProject?.Path, PathCanonicalizer.Comparison)) EditDirectories.Add(canonical);
    });

    [RelayCommand] private void RemoveDirectory(string? directory) { if (directory != null) EditDirectories.Remove(directory); }

    /// <summary>Removes the project from the application only. The directory and its contents are never touched.</summary>
    [RelayCommand]
    private Task RemoveProject() => _s.RunAsync("Remove project", async () =>
    {
        if (SelectedProject is not { } sel) return;
        if (Tasks.Running > 0) { _s.Notifications.Notify(NotificationSeverity.Warning, "Tasks are still running in this project", "Cancel or finish them before removing the project.", "projects"); return; }
        if (!await _s.Dialogs.ConfirmAsync("Remove project", $"Remove '{sel.Name}' from Agent Workspace?\n\nOnly the entry and its session history in this application are removed. The directory\n{sel.Path}\nis not modified.", "Remove")) return;
        foreach (var chat in Chats.Where(c => c.Session.ProjectId == sel.Id).ToList()) CloseChat(chat);
        await _s.Projects.DeleteAsync(sel.Id);
        var all = await _s.Projects.ListAsync();
        _s.Pump.Post(() => { SetProjects(all); SelectedProject = Projects.FirstOrDefault(); });
    });

    // ------------------------------------------------------------ sessions / chats

    [RelayCommand]
    private Task NewCoordinatorSession() => _s.RunAsync("New session", async () =>
    {
        if (SelectedProject is not { } sel) { _s.Notifications.Notify(NotificationSeverity.Info, "Open a project first", "", "sessions"); return; }
        var team = sel.Project.TeamId == null ? null : await _s.Agents.GetTeamAsync(sel.Project.TeamId);
        var coordinator = team == null ? null : await _s.Agents.GetAgentAsync(team.CoordinatorAgentId);
        if (team == null || coordinator == null) { _s.Notifications.Notify(NotificationSeverity.Warning, "This project has no team with a coordinator", "Assign a team in the project settings.", "sessions"); return; }
        var session = await _s.Engine.CreateSessionAsync(sel.Project, coordinator, SessionKind.Coordinator);
        await OpenSessionAsync(session);
    });

    public Task NewDirectSessionAsync(AgentDefinition agent) => _s.RunAsync("New session", async () =>
    {
        if (SelectedProject is not { } sel) return;
        var session = await _s.Engine.CreateSessionAsync(sel.Project, agent, SessionKind.Direct);
        await OpenSessionAsync(session);
    });

    public async Task OpenSessionAsync(AgentSessionRecord session)
    {
        if (_chatsBySession.TryGetValue(session.Id, out var existing)) { _s.Pump.Post(() => SelectedChat = existing); return; }
        _sessionLabels[session.Id] = AgentName(session.AgentId);
        var chat = new ChatViewModel(session, AgentName(session.AgentId), _s, this);
        if (!_chatsBySession.TryAdd(session.Id, chat)) return;
        _s.Pump.Post(() => { Chats.Add(chat); SelectedChat = chat; });
        await chat.LoadAsync();
    }

    public Task OpenWorkerChatAsync(string taskId) => _s.RunAsync("Open worker session", async () =>
    {
        var task = await _s.Tasks.GetTaskAsync(taskId);
        var session = task?.WorkerSessionId == null ? null : await _s.Sessions.GetSessionAsync(task.WorkerSessionId);
        if (session == null) { _s.Notifications.Notify(NotificationSeverity.Info, "This task has no worker session yet", "", "tasks"); return; }
        await OpenSessionAsync(session);
    });

    private const string DeleteScope = "The history is removed from Agent Workspace and cannot be restored. Files in the project and the provider's own session files are not modified.";

    public Task DeleteSessionAsync(AgentSessionRecord session) => _s.RunAsync("Delete session", async () =>
    {
        var workers = (await _s.Sessions.ListSessionTreeAsync(session.Id)).Count(x => x.Id != session.Id);
        var withIt = session.Kind == SessionKind.Coordinator ? $"Its workflow, the tasks of that workflow and {workers} worker session(s) are deleted with it. " : "";
        if (!await _s.Dialogs.ConfirmAsync("Delete session", $"Delete '{(session.Title.Length > 0 ? session.Title : session.Id)}'?\n\n{withIt}{DeleteScope}", "Delete")) return;
        var result = await _s.SessionCleanup.DeleteAsync(session.Id);
        switch (result.Outcome)
        {
            case SessionDeleteOutcome.Busy:
                _s.Notifications.Notify(NotificationSeverity.Warning, "The session is still working", "Interrupt it or wait for the turn to finish, then delete it.", "sessions"); return;
            case SessionDeleteOutcome.UnfinishedTasks:
                _s.Notifications.Notify(NotificationSeverity.Warning, "The session has unfinished tasks", "Cancel the tasks or wait for them to finish, then delete it.", "sessions"); return;
        }
        // NotFound: already gone from the database, so it only has to leave the list.
        await ForgetSessionsAsync(result.Outcome == SessionDeleteOutcome.Deleted ? result.DeletedIds : [session.Id]);
    });

    private bool HasSelectedSessions => SelectedSessions.Count > 0;

    /// <summary>Deletes the marked sessions after one question. Sessions that are working or have unfinished tasks stay.</summary>
    [RelayCommand(CanExecute = nameof(HasSelectedSessions))]
    private Task DeleteSelectedSessions()
    {
        var picked = SelectedSessions.Select(x => x.Record).ToList();
        if (picked.Count == 1) return DeleteSessionAsync(picked[0]);
        return _s.RunAsync("Delete sessions", async () =>
        {
            // A worker session goes with its coordinator session.
            var ids = picked.Select(p => p.Id).ToHashSet();
            var roots = picked.Where(p => p.ParentSessionId == null || !ids.Contains(p.ParentSessionId)).ToList();
            if (roots.Count == 0) return;
            var withThem = roots.Any(r => r.Kind == SessionKind.Coordinator) ? "A coordinator session is deleted with its workflow, the tasks of that workflow and its worker sessions. " : "";
            if (!await _s.Dialogs.ConfirmAsync("Delete sessions", $"Delete the {picked.Count} selected sessions?\n\n{withThem}{DeleteScope}", "Delete")) return;
            var deleted = new List<string>();
            var kept = 0;
            foreach (var root in roots)
            {
                var result = await _s.SessionCleanup.DeleteAsync(root.Id);
                if (result.Outcome == SessionDeleteOutcome.Deleted) deleted.AddRange(result.DeletedIds);
                else if (result.Outcome == SessionDeleteOutcome.NotFound) deleted.Add(root.Id);
                else kept++;
            }
            await ForgetSessionsAsync(deleted);
            if (kept > 0)
                _s.Notifications.Notify(NotificationSeverity.Warning, $"{kept} session(s) were kept", "They are still working or have unfinished tasks. Interrupt them or cancel the tasks, then delete them.", "sessions");
        });
    }

    [RelayCommand]
    private Task CleanUpSessions() => _s.RunAsync("Clean up sessions", async () =>
    {
        if (SelectedProject is not { } sel) return;
        var days = (int)Math.Clamp(CleanupDays ?? 30, 0, 3650);
        if (!await _s.Dialogs.ConfirmAsync("Clean up sessions", $"Delete all sessions of '{sel.Name}' that were last used more than {days} day(s) ago?\n\n"
            + "Kept: running sessions, sessions open in a tab, and sessions with unfinished tasks. A coordinator session is deleted with its workflow, the tasks of that workflow and its worker sessions, "
            + $"and only if all of them are that old.\n\n{DeleteScope}", "Delete")) return;
        var open = _chatsBySession.Keys.ToHashSet();
        var result = await _s.SessionCleanup.DeleteOlderThanAsync(sel.Id, DateTimeOffset.UtcNow.AddDays(-days), open.Contains);
        await ForgetSessionsAsync(result.DeletedIds);
        _s.Notifications.Notify(NotificationSeverity.Info, result.DeletedIds.Count == 0 ? "No session was deleted" : $"Deleted {result.DeletedIds.Count} session(s)",
            result.Kept > 0 ? $"{result.Kept} older session(s) were kept: running, open in a tab, used more recently by a worker, or with unfinished tasks." : "", "sessions");
    });

    private async Task ForgetSessionsAsync(IReadOnlyCollection<string> ids)
    {
        if (ids.Count == 0) return;
        await Tasks.LoadAsync(SelectedProject?.Project.Id); // tasks of a deleted workflow are gone
        _s.Pump.Post(() =>
        {
            foreach (var chat in Chats.Where(c => ids.Contains(c.SessionId)).ToList()) CloseChat(chat);
            foreach (var item in Sessions.Where(x => ids.Contains(x.Id)).ToList()) Sessions.Remove(item);
            foreach (var id in ids) { _sessionLabels.TryRemove(id, out _); _busy.Remove(id); _progress.Remove(id); }
        });
    }

    public void ShowTask(string taskId) { ShowRight = true; RightTabIndex = 1; Tasks.Select(taskId); }

    public void CloseChat(ChatViewModel chat)
    {
        _chatsBySession.TryRemove(chat.SessionId, out _);
        var index = Chats.IndexOf(chat);
        Chats.Remove(chat);
        if (SelectedChat == null || SelectedChat == chat) SelectedChat = Chats.Count == 0 ? null : Chats[Math.Clamp(index, 0, Chats.Count - 1)];
    }

    [RelayCommand] private void CloseCurrentChat() { if (SelectedChat is { } c) CloseChat(c); }
    [RelayCommand] private void InterruptCurrent() => SelectedChat?.InterruptCommand.Execute(null);

    // ------------------------------------------------------------ shell

    [RelayCommand] private void ToggleLeft() => ShowLeft = !ShowLeft;
    [RelayCommand] private void ToggleRight() => ShowRight = !ShowRight;
    [RelayCommand] private void ToggleBottom() => ShowBottom = !ShowBottom;
    [RelayCommand] private void ToggleNotificationCenter() => IsNotificationCenterOpen = !IsNotificationCenterOpen;
    [RelayCommand] private void DismissAllNotifications() => Notifications.DismissAll();
    [RelayCommand] private void DismissNotification(NotificationItem? item) { if (item != null) Notifications.Dismiss(item); }
    [RelayCommand] private void DismissToast(NotificationItem? item) { if (item != null) Notifications.DismissToast(item); }
    [RelayCommand] private void OpenSettings() => SettingsRequested?.Invoke();
    [RelayCommand] private void ClearActivity() => Activity.Clear();
    [RelayCommand] private void ShowApprovals() { ShowBottom = true; BottomTabIndex = 3; }
    [RelayCommand] private void ShowProblems() { ShowBottom = true; BottomTabIndex = 1; }

    /// <summary>Pause stops dispatching queued work. Running provider turns are not suspended.</summary>
    [RelayCommand] private Task TogglePause() => _s.RunAsync("Pause", () => _s.Scheduler.SetPausedAsync(!_s.Scheduler.Paused));

    [RelayCommand]
    public async Task RefreshProvidersAsync()
    {
        var check = Interlocked.Increment(ref _providerCheck);
        var parts = new List<string>();
        foreach (var p in _s.Providers.All)
        {
            try
            {
                var st = await p.GetStatusAsync(CancellationToken.None);
                if (check != Volatile.Read(ref _providerCheck)) return;
                // The status of OpenCode and of a custom endpoint says nothing about a login: whatever it reports means that the provider cannot be used.
                if (!st.ExecutableFound || SettingsService.UsesOpenCode(p.Id) && st.Error != null)
                {
                    parts.Add($"{p.DisplayName}: {(st.ExecutableFound ? "not available" : "not found")}");
                    if (await IsNeededAsync(p.Id)) _s.Notifications.Notify(NotificationSeverity.Warning, $"{p.DisplayName} is not available", st.Error ?? "The executable was not found. Set its path in Settings → Providers.", p.Id);
                }
                else if (st.Authenticated == false) { parts.Add($"{p.DisplayName}: not logged in"); _s.Notifications.Notify(NotificationSeverity.Warning, $"{p.DisplayName} is not logged in", (st.Error ?? "") + " Log in with the provider's own CLI.", p.Id); }
                else parts.Add($"{p.DisplayName} {st.Version}".Trim() + (st.Authenticated == true ? " ✓" : " (login not verified)"));
            }
            catch (Exception ex) { parts.Add($"{p.DisplayName}: error"); _s.Notifications.Notify(NotificationSeverity.Warning, $"{p.DisplayName} status check failed", ex.Message, p.Id); }
        }
        _s.Pump.Post(() => { if (check == Volatile.Read(ref _providerCheck)) ProviderStatus = string.Join("   ", parts); });
    }

    /// <summary>OpenCode is optional: a problem with it matters only once an endpoint is configured or an enabled agent uses it. The built-in local agents do.</summary>
    private async Task<bool> IsNeededAsync(string providerId)
    {
        if (!SettingsService.UsesOpenCode(providerId) || _s.Settings.Current.CustomEndpoints.Count > 0) return true;
        return (await _s.Agents.ListAgentsAsync()).Any(a => a.Enabled && (SettingsService.UsesOpenCode(a.ProviderId) || a.Fallbacks.Any(f => SettingsService.UsesOpenCode(f.ProviderId))));
    }
}
