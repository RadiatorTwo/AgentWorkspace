using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json;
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

// ====================================================================== tasks

public sealed partial class TaskItemViewModel : ObservableObject
{
    public required string Id { get; init; }
    public TaskRecord Record { get; private set; } = null!;
    [ObservableProperty] private string _title = "";
    [ObservableProperty] private string _agentName = "";
    [ObservableProperty] private string _stateText = "";
    [ObservableProperty] private string _reason = "";
    [ObservableProperty] private string _meta = "";
    /// <summary>What a not yet started task is waiting for, naming the blocker. Empty when nothing is known to block it.</summary>
    [ObservableProperty] private string _waitDetail = "";
    [ObservableProperty] private bool _hasWaitDetail;
    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private bool _isFailed;
    [ObservableProperty] private bool _isDone;
    [ObservableProperty] private bool _isWaiting;
    [ObservableProperty] private bool _needsDecision;

    public void Update(TaskRecord t, string agentName, string? waitLabel = null, string waitDetail = "", string? fallbackProvider = null)
    {
        Record = t; Title = t.Title; AgentName = agentName; Reason = t.StateReason ?? "";
        WaitDetail = waitDetail; HasWaitDetail = waitDetail.Length > 0;
        StateText = t.State switch
        {
            TaskState.Queued when waitLabel != null => waitLabel,
            TaskState.WaitingForDependency => "Waiting for dependency", TaskState.WaitingForApproval => "Waiting for approval", TaskState.WaitingForInput => "Waiting for input",
            TaskState.Paused => "On hold", _ => t.State.ToString(),
        };
        IsRunning = t.State == TaskState.Running;
        IsDone = t.State == TaskState.Completed;
        IsFailed = t.State is TaskState.Failed or TaskState.Cancelled or TaskState.Interrupted;
        NeedsDecision = t.State == TaskState.Interrupted;
        IsWaiting = !IsRunning && !IsDone && !IsFailed;
        Meta = $"{(t.Intent == AccessIntent.Write ? "write" : "read")}{(t.IsReview ? " · review" : "")}{(t.RequiresStableSnapshot ? " · stable snapshot" : "")} · attempt {Math.Max(1, t.AttemptCount)}{(t.DependsOn.Count > 0 ? $" · {t.DependsOn.Count} dependency(ies)" : "")}{(fallbackProvider != null ? $" · on {fallbackProvider}" : "")}";
    }
}

/// <summary>Task monitor for the selected project. Shows real counts; every control maps to one scheduler call.</summary>
public sealed partial class TaskMonitorViewModel(AppServices s, MainViewModel owner) : ObservableObject
{
    public const int MaxItems = 1000;
    private readonly Dictionary<string, TaskItemViewModel> _byId = new();
    private string? _projectId;
    /// <summary>Session ID to the provider it runs on.</summary>
    private readonly Dictionary<string, string> _sessionProviders = new();
    /// <summary>Agent ID to the primary provider it has in the loaded project.</summary>
    private Dictionary<string, string> _primaryProviders = new();
    public ObservableCollection<TaskItemViewModel> Items { get; } = [];

    [ObservableProperty] private int _running;
    [ObservableProperty] private int _queued;
    [ObservableProperty] private int _waiting;
    [ObservableProperty] private int _completed;
    [ObservableProperty] private int _failed;
    [ObservableProperty] private int _needDecision;
    [ObservableProperty] private TaskItemViewModel? _selected;
    [ObservableProperty] private string _detail = "";
    [ObservableProperty] private bool _hasSelection;
    [ObservableProperty] private bool _canCancel;
    [ObservableProperty] private bool _canRetry;
    [ObservableProperty] private bool _canHold;
    [ObservableProperty] private bool _canRelease;
    [ObservableProperty] private bool _canInterrupt;
    [ObservableProperty] private bool _canResolve;
    [ObservableProperty] private bool _hasWorkerSession;

    public async Task LoadAsync(string? projectId)
    {
        _projectId = projectId;
        var all = projectId == null ? [] : (await s.Tasks.ListTasksInStatesAsync(Enum.GetValues<TaskState>())).Where(t => t.ProjectId == projectId).OrderByDescending(t => t.CreatedAt).Take(MaxItems).ToList();
        var sessions = projectId == null ? [] : await s.Sessions.ListSessionsAsync(projectId);
        var agents = await s.Agents.ListAgentsAsync();
        var primaries = projectId == null ? [] : agents.Where(a => !AgentOverrides.IsOverride(a)).ToDictionary(a => a.Id, a => AgentOverrides.Effective(a, agents, projectId).ProviderId);
        s.Pump.Post(() =>
        {
            // A change that arrived while the list was read is newer than what was read; without this a task that finished meanwhile stays "Running".
            var shown = _byId.Values.ToDictionary(v => v.Id, v => v.Record);
            Items.Clear(); _byId.Clear(); Selected = null;
            _primaryProviders = primaries;
            foreach (var session in sessions) OnSessionChanged(session);
            foreach (var read in all)
            {
                var t = shown.TryGetValue(read.Id, out var known) && known.UpdatedAt > read.UpdatedAt ? known : read;
                var vm = new TaskItemViewModel { Id = t.Id }; vm.Update(t, owner.AgentName(t.AgentId)); _byId[t.Id] = vm; Items.Add(vm);
            }
            foreach (var vm in Items) Apply(vm, vm.Record); // second pass: wait details name other tasks
            Recount();
        });
    }

    /// <summary>Must see a worker session before the task change that names it.</summary>
    public void OnSessionChanged(AgentSessionRecord session) => _sessionProviders[session.Id] = session.ProviderId;

    public void OnTaskChanged(TaskRecord t)
    {
        if (t.ProjectId != _projectId) return;
        if (!_byId.TryGetValue(t.Id, out var vm))
        {
            vm = new TaskItemViewModel { Id = t.Id }; _byId[t.Id] = vm; Items.Insert(0, vm);
            while (Items.Count > MaxItems) { var last = Items[^1]; Items.RemoveAt(Items.Count - 1); _byId.Remove(last.Id); }
        }
        Apply(vm, t);
        foreach (var d in Items) if (d.Record.State == TaskState.WaitingForDependency && d.Record.DependsOn.Contains(t.Id)) Apply(d, d.Record);
        Recount();
        if (Selected == vm) _ = RefreshDetailAsync();
    }

    /// <summary>Updates a row including what it waits for: the scheduler's reason for queued tasks, the unfinished dependencies otherwise.</summary>
    private void Apply(TaskItemViewModel vm, TaskRecord t)
    {
        string? label = null; var detail = "";
        if (t.State == TaskState.Queued && s.Scheduler.WaitReason(t.Id) is { } w) { label = w.Label; detail = w.Detail; }
        else if (t.State == TaskState.WaitingForDependency)
        {
            var open = t.DependsOn.Select(d => _byId.GetValueOrDefault(d)).Where(d => d is { IsDone: false }).Select(d => $"\"{(d!.Title.Length <= 60 ? d.Title : d.Title[..59] + "…")}\"").ToList();
            if (open.Count > 0) detail = $"Waits for {string.Join(", ", open)} to complete.";
        }
        vm.Update(t, owner.AgentName(t.AgentId), label, detail, FallbackProviderOf(t));
    }

    /// <summary>The provider of the task's current worker session when it is not the agent's primary one, otherwise null.</summary>
    private string? FallbackProviderOf(TaskRecord t) =>
        t.WorkerSessionId != null && _sessionProviders.TryGetValue(t.WorkerSessionId, out var provider) && _primaryProviders.TryGetValue(t.AgentId, out var primary)
            && !string.Equals(provider, primary, StringComparison.OrdinalIgnoreCase) ? provider : null;

    private void Recount()
    {
        int r = 0, q = 0, w = 0, c = 0, f = 0, d = 0;
        foreach (var i in Items)
        {
            switch (i.Record.State)
            {
                case TaskState.Running: r++; break;
                case TaskState.Queued: q++; break;
                case TaskState.Completed: c++; break;
                case TaskState.Failed or TaskState.Cancelled: f++; break;
                case TaskState.Interrupted: d++; break;
                default: w++; break;
            }
        }
        Running = r; Queued = q; Waiting = w; Completed = c; Failed = f; NeedDecision = d;
    }

    public void Select(string taskId) { if (_byId.TryGetValue(taskId, out var vm)) Selected = vm; }

    partial void OnSelectedChanged(TaskItemViewModel? value) => _ = RefreshDetailAsync();

    private async Task RefreshDetailAsync()
    {
        var sel = Selected;
        if (sel == null) { HasSelection = false; Detail = ""; CanCancel = CanRetry = CanHold = CanRelease = CanInterrupt = CanResolve = HasWorkerSession = false; return; }
        var t = sel.Record;
        var attempts = await s.Tasks.ListAttemptsAsync(t.Id);
        var transitions = await s.Tasks.ListTransitionsAsync(t.Id);
        var result = await s.Tasks.GetLatestResultAsync(t.Id);
        var md = new StringBuilder();
        md.AppendLine($"### {t.Title}").AppendLine();
        md.AppendLine($"**State:** {sel.StateText}{(string.IsNullOrEmpty(t.StateReason) ? "" : " — " + t.StateReason)}  ");
        if (sel.HasWaitDetail) md.AppendLine($"**Waiting for:** {sel.WaitDetail}  ");
        md.AppendLine($"**Agent:** {owner.AgentName(t.AgentId)} · **Intent:** {t.Intent} · **Priority:** {t.Priority}  ");
        md.AppendLine($"**Directory:** `{t.WorkingDirectory}`  ");
        if (t.FileScope.Count > 0) md.AppendLine($"**File scope (advisory):** {string.Join(", ", t.FileScope.Select(f => $"`{f}`"))}  ");
        if (t.DependsOn.Count > 0) md.AppendLine($"**Depends on:** {string.Join(", ", t.DependsOn.Select(d => $"`{d}`"))}  ");
        md.AppendLine($"**Task ID:** `{t.Id}`").AppendLine();
        md.AppendLine("#### Instructions").AppendLine().AppendLine(t.Instructions).AppendLine();
        if (t.CompletionCriteria.Length > 0) md.AppendLine("#### Completion criteria").AppendLine().AppendLine(t.CompletionCriteria).AppendLine();
        if (result != null)
        {
            md.AppendLine($"#### Result ({result.Status})").AppendLine().AppendLine(result.Summary).AppendLine();
            if (result.Evidence.Length > 0) md.AppendLine("**Evidence (worker claim):**").AppendLine().AppendLine(result.Evidence).AppendLine();
            if (result.Verification.Count > 0)
            {
                md.AppendLine("| Check | Status | Source | Detail |").AppendLine("|---|---|---|---|");
                foreach (var v in result.Verification) md.AppendLine($"| {Cell(v.Name)} | {v.Status} | {(v.Observed ? "observed by backend" : "worker claim")} | {Cell(v.Detail)} |");
                md.AppendLine();
            }
            md.AppendLine($"**Changed files observed by the backend:** {(result.ObservedChangedFiles.Count == 0 ? "none observed" : string.Join(", ", result.ObservedChangedFiles.Select(f => $"`{f}`")))}  ");
            md.AppendLine($"**Changed files claimed by the worker:** {(result.ClaimedChangedFiles.Count == 0 ? "none claimed" : string.Join(", ", result.ClaimedChangedFiles.Select(f => $"`{f}`")))}").AppendLine();
            if (result.Limitations.Length > 0) md.AppendLine("**Limitations:** " + result.Limitations).AppendLine();
        }
        if (attempts.Count > 0)
        {
            md.AppendLine("#### Attempts").AppendLine();
            foreach (var a in attempts) md.AppendLine($"- #{a.Number} {(a.UnreachableCut ? "cut off: provider unreachable" : a.LimitCut ? "cut off by usage limit" : a.State.ToString())}{await ProviderAndModelAsync(a)} · started {a.StartedAt.ToLocalTime():HH:mm:ss}{(a.FinishedAt is { } f ? $" · finished {f.ToLocalTime():HH:mm:ss}" : "")}{(a.ProcessId is { } pid ? $" · pid {pid}" : "")}{(a.Error != null ? " · " + a.Error : "")}");
            md.AppendLine();
        }
        md.AppendLine("#### State history").AppendLine();
        foreach (var tr in transitions) md.AppendLine($"- {tr.At.ToLocalTime():HH:mm:ss} {tr.From} → {tr.To}{(string.IsNullOrEmpty(tr.Reason) ? "" : " — " + tr.Reason)}");
        var text = md.ToString();
        s.Pump.Post(() =>
        {
            if (Selected != sel) return;
            Detail = text; HasSelection = true;
            var st = t.State;
            CanCancel = !t.IsTerminal;
            CanRetry = st is TaskState.Failed or TaskState.Cancelled;
            CanResolve = st == TaskState.Interrupted;
            CanHold = st is TaskState.Queued or TaskState.WaitingForDependency;
            CanRelease = st == TaskState.Paused;
            CanInterrupt = st is TaskState.Running or TaskState.WaitingForApproval or TaskState.WaitingForInput;
            HasWorkerSession = t.WorkerSessionId != null;
        });
    }

    private async Task<string> ProviderAndModelAsync(TaskAttempt a)
    {
        if (a.LocalSessionId == null || await s.Sessions.GetSessionAsync(a.LocalSessionId) is not { } session) return "";
        return $" · {session.ProviderId}{(string.IsNullOrEmpty(session.Model) ? "" : " · " + session.Model)}";
    }

    private static string Cell(string v) => v.Replace("|", "\\|").ReplaceLineEndings(" ");

    private Task Do(string what, Func<string, Task> action) => Selected is { } sel ? s.RunAsync(what, () => action(sel.Id)) : Task.CompletedTask;

    [RelayCommand] private Task Cancel() => Do("Cancel task", id => s.Scheduler.CancelAsync(id, "cancelled by the user"));
    /// <summary>A retry from here is an explicit user decision and is the only way to exceed the attempt budget.</summary>
    [RelayCommand] private Task Retry() => Do("Retry task", id => s.Scheduler.RetryAsync(id, null, userDecision: true));
    [RelayCommand] private Task Hold() => Do("Hold task", id => s.Scheduler.HoldAsync(id));
    [RelayCommand] private Task Release() => Do("Release task", id => s.Scheduler.ReleaseAsync(id));
    [RelayCommand] private Task Interrupt() => Do("Interrupt task", id => s.Scheduler.InterruptAsync(id));
    [RelayCommand] private Task ResolveRetry() => Do("Retry interrupted task", id => s.Scheduler.ResolveInterruptedAsync(id, RecoveryDecision.Retry));
    [RelayCommand] private Task ResolveFailed() => Do("Mark task failed", id => s.Scheduler.ResolveInterruptedAsync(id, RecoveryDecision.MarkFailed));
    [RelayCommand] private Task ResolveCompleted() => Do("Mark task completed", id => s.Scheduler.ResolveInterruptedAsync(id, RecoveryDecision.MarkCompleted));
    [RelayCommand] private Task ResolveCancel() => Do("Cancel interrupted task", id => s.Scheduler.ResolveInterruptedAsync(id, RecoveryDecision.Cancel));
    [RelayCommand] private Task OpenWorker() => Selected is { } sel ? owner.OpenWorkerChatAsync(sel.Id) : Task.CompletedTask;
}

// ====================================================================== activity / output

public sealed record ActivityItem(DateTimeOffset At, string Source, string Text, bool IsError)
{
    public string TimeText => At.ToLocalTime().ToString("HH:mm:ss");
}

/// <summary>Live activity feed. Only what providers actually report is shown; nothing is inferred.</summary>
public sealed class ActivityViewModel
{
    public const int MaxItems = 500;
    public ObservableCollection<ActivityItem> Items { get; } = [];

    public void Add(DateTimeOffset at, string source, string text, bool isError = false)
    {
        // Oldest first, like the output log: the view follows the end while the user is there.
        Items.Add(new ActivityItem(at, source, text.Length > 300 ? text[..300] + "…" : text, isError));
        while (Items.Count > MaxItems) Items.RemoveAt(0);
    }

    public void Clear() => Items.Clear();
}

/// <summary>One readable line for a tool call: the tool and what it acts on, instead of the raw input JSON.</summary>
public static partial class ToolSummary
{
    private static readonly string[] Primary = ["command", "cmd", "file_path", "notebook_path", "pattern", "path", "url", "query", "description", "prompt"];

    public static string Of(string toolName, string inputJson)
    {
        var detail = Detail(inputJson);
        return detail.Length == 0 ? toolName : $"{toolName}: {detail}";
    }

    private static string Detail(string inputJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(inputJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return OneLine(root.ValueKind == JsonValueKind.String ? root.GetString() ?? "" : root.GetRawText());
            foreach (var name in Primary)
            {
                if (!root.TryGetProperty(name, out var v)) continue;
                var text = Text(v);
                if (text.Length == 0) continue;
                if (name is "command" or "cmd") text = Unwrap(text);
                else if (name == "pattern" && root.TryGetProperty("path", out var p) && Text(p) is { Length: > 0 } dir) text += " in " + dir;
                return OneLine(text);
            }
            // No well-known field: list the simple arguments.
            return OneLine(string.Join(", ", root.EnumerateObject().Where(p => p.Value.ValueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False).Select(p => $"{p.Name}={Text(p.Value)}")));
        }
        catch (JsonException) { return OneLine(inputJson); }   // clipped or non-JSON input is shown as it is
    }

    private static string Text(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.String => v.GetString() ?? "",
        JsonValueKind.Array => string.Join(" ", v.EnumerateArray().Select(Text)),
        JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => v.GetRawText(),
        _ => "",
    };

    /// <summary>Drops a leading shell launcher ("…\pwsh.exe" -Command '…', bash -lc "…") so the actual command is visible.</summary>
    private static string Unwrap(string command)
    {
        var m = ShellWrapper().Match(command);
        if (!m.Success) return command;
        var inner = m.Groups[1].Value.Trim();
        if (inner.Length >= 2 && inner[0] is '\'' or '"' && inner[^1] == inner[0]) inner = inner[1..^1];
        return inner.Length > 0 ? inner : command;
    }

    private static string OneLine(string s) => Whitespace().Replace(s, " ").Trim();

    [System.Text.RegularExpressions.GeneratedRegex(@"^\s*(?:""[^""]*""|'[^']*'|\S+)(?<=\b(?:pwsh|powershell|bash|zsh|sh|cmd)(?:\.exe)?[""']?)(?:\s+-(?:NoProfile|NoLogo|NonInteractive))*\s+(?:-Command|-c|-lc|/c)\s+(.+)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Singleline)]
    private static partial System.Text.RegularExpressions.Regex ShellWrapper();
    [System.Text.RegularExpressions.GeneratedRegex(@"\s+")] private static partial System.Text.RegularExpressions.Regex Whitespace();
}

public sealed record OutputLine(string Time, string Source, string Text, bool IsError);

/// <summary>Command output, provider diagnostics and the application log, in one bounded buffer.</summary>
public sealed partial class OutputViewModel : ObservableObject
{
    public const int MaxLines = 5000;
    public ObservableCollection<OutputLine> Lines { get; } = [];
    [ObservableProperty] private long _droppedLines;
    public event Action? Appended;

    public void AddRange(IReadOnlyList<OutputLine> lines)
    {
        // A burst larger than the buffer only keeps its tail.
        var start = Math.Max(0, lines.Count - MaxLines);
        DroppedLines += start;
        for (var i = start; i < lines.Count; i++) Lines.Add(lines[i]);
        var excess = Lines.Count - MaxLines;
        if (excess > 0) { for (var i = 0; i < excess; i++) Lines.RemoveAt(0); DroppedLines += excess; }
        Appended?.Invoke();
    }

    [RelayCommand] private void Clear() { Lines.Clear(); DroppedLines = 0; }

    public static IEnumerable<OutputLine> Split(DateTimeOffset at, string source, string text, bool isError)
    {
        var time = at.ToLocalTime().ToString("HH:mm:ss");
        foreach (var line in text.ReplaceLineEndings("\n").Split('\n'))
        {
            if (line.Length == 0) continue;
            yield return new OutputLine(time, source, line.Length > 2000 ? line[..2000] + "…" : line, isError);
        }
    }
}

// ====================================================================== git

public sealed record DiffLine(string Text, bool IsAdded, bool IsRemoved, bool IsHeader);

public sealed partial class GitViewModel(AppServices s) : ObservableObject
{
    public const int MaxDiffLines = 5000;
    private bool _refreshQueued;
    public ObservableCollection<string> Directories { get; } = [];
    public ObservableCollection<GitFileChange> Changes { get; } = [];
    public ObservableCollection<DiffLine> Diff { get; } = [];
    [ObservableProperty] private string? _directory;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(BranchText))] private string _branch = "";
    public string BranchText => Branch.Length > 0 ? "branch: " + Branch : "no Git branch";
    [ObservableProperty] private string _status = "No project selected.";
    [ObservableProperty] private GitFileChange? _selected;
    [ObservableProperty] private int _changeCount;

    public void SetProject(Project? project)
    {
        Directories.Clear(); Changes.Clear(); Diff.Clear(); Branch = ""; ChangeCount = 0;
        if (project == null) { Directory = null; Status = "No project selected."; return; }
        foreach (var d in project.AllDirectories) Directories.Add(d);
        Directory = project.PrimaryDirectory;
    }

    partial void OnDirectoryChanged(string? value) => _ = RefreshAsync();
    partial void OnSelectedChanged(GitFileChange? value) => _ = LoadDiffAsync(value);

    /// <summary>Coalesces refresh requests (for example several tasks finishing together) into one git status call.</summary>
    public void RequestRefresh()
    {
        if (_refreshQueued) return;
        _refreshQueued = true;
        s.Pump.PostDelayed(() => { _refreshQueued = false; _ = RefreshAsync(); }, TimeSpan.FromMilliseconds(800));
    }

    /// <summary>Read-only: runs git status/diff. The application never stages, commits, branches or creates worktrees.</summary>
    [RelayCommand]
    public async Task RefreshAsync()
    {
        var dir = Directory;
        if (dir == null) return;
        GitStatus st;
        try { st = await s.Git.GetStatusAsync(dir); }
        catch (Exception ex) { st = new GitStatus(false, null, [], ex.Message); }
        s.Pump.Post(() =>
        {
            if (dir != Directory) return;
            var previous = Selected?.Path;
            Changes.Clear();
            foreach (var c in st.Changes.Take(2000)) Changes.Add(c);
            ChangeCount = st.Changes.Count;
            Branch = st.Branch ?? "";
            Status = !st.IsRepository ? (st.Error ?? "Not a Git repository.") : st.Changes.Count == 0 ? "Working tree clean." : $"{st.Changes.Count} changed file(s)";
            Selected = Changes.FirstOrDefault(c => c.Path == previous);
            if (Selected == null) Diff.Clear();
        });
    }

    private async Task LoadDiffAsync(GitFileChange? change)
    {
        var dir = Directory;
        if (change == null || dir == null) { Diff.Clear(); return; }
        string text;
        try { text = await s.Git.GetDiffAsync(dir, change.Path); }
        catch (Exception ex) { text = "Could not read the diff: " + ex.Message; }
        var lines = text.ReplaceLineEndings("\n").Split('\n');
        s.Pump.Post(() =>
        {
            if (Selected != change) return;
            Diff.Clear();
            foreach (var l in lines.Take(MaxDiffLines))
                Diff.Add(new DiffLine(l, l.StartsWith('+') && !l.StartsWith("+++"), l.StartsWith('-') && !l.StartsWith("---"), l.StartsWith("@@") || l.StartsWith("diff ") || l.StartsWith("+++") || l.StartsWith("---")));
            if (lines.Length > MaxDiffLines) Diff.Add(new DiffLine($"… {lines.Length - MaxDiffLines:N0} more lines not shown", false, false, true));
            if (lines.Length <= 1 && text.Trim().Length == 0) Diff.Add(new DiffLine(change.Status == "??" ? "Untracked file (no diff against HEAD)." : "No textual diff.", false, false, true));
        });
    }
}

// ====================================================================== approvals & questions

public sealed partial class ApprovalItemViewModel(ApprovalRequest request, ApprovalsViewModel owner) : ObservableObject
{
    public ApprovalRequest Request { get; private set; } = request;
    public string Id => Request.Id;
    public string Agent => Request.AgentName ?? "agent";
    public string Category => Request.Category.ToString();
    public string Tool => Request.ToolName;
    public string Summary => Request.Summary;
    public string TimeText => Request.CreatedAt.ToLocalTime().ToString("HH:mm:ss");
    public string Detail { get; } = Pretty(request.DetailJson);
    [ObservableProperty] private string _stateText = request.State.ToString();
    public void Update(ApprovalRequest r) { Request = r; StateText = r.State.ToString(); }
    [RelayCommand] private Task Allow() => owner.ResolveAsync(this, ApprovalDecision.Allow);
    [RelayCommand] private Task AllowAlways() => owner.ResolveAsync(this, ApprovalDecision.AllowAlways);
    [RelayCommand] private Task Deny() => owner.ResolveAsync(this, ApprovalDecision.Deny);

    private static string Pretty(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var text = JsonSerializer.Serialize(doc.RootElement, new JsonSerializerOptions { WriteIndented = true });
            return text.Length > 6000 ? text[..6000] + "\n…" : text;
        }
        catch (JsonException) { return json.Length > 6000 ? json[..6000] + "…" : json; }
    }
}

public sealed partial class QuestionItemViewModel(UserInputRequest request, AppServices s) : ObservableObject
{
    public string Id => request.Id;
    public string Question => request.Question;
    public IReadOnlyList<string> Options => request.Options;
    [ObservableProperty] private string _answer = "";
    [RelayCommand]
    private Task Submit(string? option) => s.RunAsync("Answer", async () =>
    {
        var text = string.IsNullOrWhiteSpace(option) ? Answer.Trim() : option;
        if (text.Length > 0) await s.Engine.AnswerUserInputAsync(request.Id, text);
    });
    [RelayCommand] private Task Dismiss() => s.RunAsync("Dismiss question", () => s.Engine.CancelUserInputAsync(request.Id));
}

/// <summary>
/// Dedicated, persistent approval panel. Requests stay here until decided; they are never shown as transient toasts
/// and approvals from a previous run are stale and cannot be answered.
/// </summary>
public sealed partial class ApprovalsViewModel(AppServices s) : ObservableObject
{
    public const int MaxHistory = 100;
    public ObservableCollection<ApprovalItemViewModel> Pending { get; } = [];
    public ObservableCollection<ApprovalItemViewModel> History { get; } = [];
    public ObservableCollection<QuestionItemViewModel> Questions { get; } = [];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPending), nameof(Header))] private int _pendingCount;
    public bool HasPending => PendingCount > 0;
    public string Header => PendingCount > 0 ? $"Approvals ({PendingCount})" : "Approvals";

    public async Task LoadAsync()
    {
        var all = await s.Approvals.ListAsync(pendingOnly: false);
        var questions = await s.Tasks.ListPendingUserInputsAsync();
        s.Pump.Post(() =>
        {
            foreach (var a in all.OrderByDescending(a => a.CreatedAt).Take(MaxHistory)) if (a.State != ApprovalState.Pending) History.Add(new ApprovalItemViewModel(a, this));
            foreach (var q in questions) Questions.Add(new QuestionItemViewModel(q, s));
            Count();
        });
    }

    public void OnApprovalChanged(ApprovalRequest a)
    {
        var existing = Pending.FirstOrDefault(p => p.Id == a.Id);
        if (a.State == ApprovalState.Pending)
        {
            if (existing == null) Pending.Add(new ApprovalItemViewModel(a, this));
        }
        else
        {
            if (existing != null) { Pending.Remove(existing); existing.Update(a); }
            var item = existing ?? new ApprovalItemViewModel(a, this);
            if (History.All(h => h.Id != a.Id)) History.Insert(0, item);
            while (History.Count > MaxHistory) History.RemoveAt(History.Count - 1);
        }
        Count();
    }

    public void OnUserInputChanged(UserInputRequest q)
    {
        var existing = Questions.FirstOrDefault(x => x.Id == q.Id);
        if (q.State == UserInputState.Pending) { if (existing == null) Questions.Add(new QuestionItemViewModel(q, s)); }
        else if (existing != null) Questions.Remove(existing);
        Count();
    }

    private void Count() => PendingCount = Pending.Count + Questions.Count;

    public Task ResolveAsync(ApprovalItemViewModel item, ApprovalDecision decision) => s.RunAsync("Approval", async () =>
    {
        var delivered = await s.Live.ResolveApprovalAsync(item.Id, decision);
        if (!delivered) s.Notifications.Notify(NotificationSeverity.Warning, "Approval could not be delivered", "The request is no longer pending (the session ended or it was already answered). Nothing was executed.", "approvals");
    });

    [RelayCommand]
    private async Task DenyAll()
    {
        foreach (var p in Pending.ToList()) await ResolveAsync(p, ApprovalDecision.Deny);
    }
}
