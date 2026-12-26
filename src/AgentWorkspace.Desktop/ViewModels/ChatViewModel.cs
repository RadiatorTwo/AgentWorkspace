using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json;
using AgentWorkspace.Core.Domain;
using AgentWorkspace.Core.Providers;
using AgentWorkspace.Core.Tasks;
using AgentWorkspace.Desktop.Services;
using AgentWorkspace.Orchestration;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AgentWorkspace.Desktop.ViewModels;

public abstract partial class ChatItem : ObservableObject
{
    public DateTimeOffset At { get; init; }
    public string TimeText => At.ToLocalTime().ToString("HH:mm:ss");
}

public sealed partial class MessageItem : ChatItem
{
    public required MessageRole Role { get; init; }
    public required string Kind { get; init; }
    public required string Author { get; init; }
    public string? StreamId { get; init; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(MarkdownText), nameof(PlainText), nameof(FoldedText))] private string _text = "";
    [ObservableProperty] private bool _isStreaming;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(FoldedText))] private bool _isExpanded;
    /// <summary>Agent output is rendered as Markdown; user input and errors are shown verbatim; folded content is only rendered when opened.</summary>
    public string MarkdownText => IsMarkdown ? Text : "";
    public string PlainText => IsVerbatim ? Text : "";
    public string FoldedText => IsFolded && IsExpanded ? Text : "";
    public bool IsVerbatim => !IsFolded && (IsUser || IsError);
    public bool IsMarkdown => !IsFolded && !IsVerbatim;
    public bool IsUser => Role == MessageRole.User;
    public bool IsAssistant => Role == MessageRole.Assistant && Kind == "message";
    public bool IsError => Kind == "error";
    /// <summary>Orchestrator updates and reasoning summaries are folded by default; they are available, not in the way.</summary>
    public bool IsFolded => Role == MessageRole.Orchestrator || Kind == "reasoning";
    public bool IsPlain => !IsFolded;
    public string FoldTitle => Kind == "reasoning" ? "Reasoning summary (as reported by the provider)" : "Orchestrator → " + Author;
}

public sealed partial class ToolItem : ChatItem
{
    public required string CallId { get; init; }
    public required string ToolName { get; init; }
    public string Input { get; init; } = "";
    public const int MaxOutputChars = 20000;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Status))] private string? _output;
    partial void OnOutputChanged(string? value) { if (value is { Length: > MaxOutputChars }) Output = value[..MaxOutputChars] + "\n… (truncated in this view)"; }
    public bool HasInput => Input.Length > 0;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Status))] private bool _isError;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Status))] private bool _isFinished;
    public string Status => !IsFinished ? "running" : IsError ? "failed" : "done";
    public string Summary => Input.Length > 140 ? Input[..140].ReplaceLineEndings(" ") + "…" : Input.ReplaceLineEndings(" ");
}

public sealed partial class TaskCardItem : ChatItem
{
    public required string TaskId { get; init; }
    public required MainViewModel Owner { get; init; }
    [ObservableProperty] private string _title = "";
    [ObservableProperty] private string _agentName = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsRunning), nameof(IsFailed), nameof(IsDone), nameof(IsWaiting))] private TaskState _state;
    [ObservableProperty] private string _detail = "";
    public bool IsRunning => State == TaskState.Running;
    public bool IsFailed => State is TaskState.Failed or TaskState.Interrupted or TaskState.Cancelled;
    public bool IsDone => State == TaskState.Completed;
    public bool IsWaiting => State is TaskState.Queued or TaskState.WaitingForDependency or TaskState.WaitingForApproval or TaskState.WaitingForInput or TaskState.Paused or TaskState.Created or TaskState.Review;
    [RelayCommand] private void Show() => Owner.ShowTask(TaskId);
    [RelayCommand] private Task OpenWorker() => Owner.OpenWorkerChatAsync(TaskId);
    public void Update(TaskRecord t, string agentName)
    {
        Title = t.Title; AgentName = agentName; State = t.State;
        Detail = t.StateReason ?? (t.Intent == AccessIntent.Write ? "write" : "read-only");
    }
}

/// <summary>One open chat tab. Displays persisted history and live events; all orchestration happens in the backend.</summary>
public sealed partial class ChatViewModel : ObservableObject
{
    public const int MaxItems = 4000;
    private readonly AppServices _s; private readonly MainViewModel _owner;
    private readonly object _deltaGate = new();
    private readonly Dictionary<string, StringBuilder> _pendingDeltas = new();
    private readonly List<string> _deltaOrder = [];
    private readonly HashSet<string> _completedStreams = [];
    private bool _deltaFlushScheduled;
    private readonly Dictionary<string, MessageItem> _streams = new();
    private readonly Dictionary<string, ToolItem> _tools = new();
    private readonly Dictionary<string, TaskCardItem> _cards = new();
    private WorkflowRecord? _workflow;
    private UserInputRequest? _question;

    public ChatViewModel(AgentSessionRecord session, string agentName, AppServices services, MainViewModel owner)
    {
        Session = session; AgentName = agentName; _s = services; _owner = owner;
        _title = session.Title;
    }

    public AgentSessionRecord Session { get; private set; }
    public string SessionId => Session.Id;
    public string AgentName { get; }
    public bool IsCoordinator => Session.Kind == SessionKind.Coordinator;
    public bool IsWorker => Session.Kind == SessionKind.Worker;
    /// <summary>Worker sessions are driven by the scheduler only; typing into them would bypass writer exclusion.</summary>
    public bool CanSend => !IsWorker;
    public string KindText => Session.Kind switch { SessionKind.Coordinator => "Coordinator", SessionKind.Worker => "Worker", _ => "Direct" };
    public string ModelText => string.Join(" · ", new[] { Session.ProviderId, Session.Model, Session.Effort }.Where(x => !string.IsNullOrEmpty(x)));
    public ObservableCollection<ChatItem> Items { get; } = [];
    public ObservableCollection<string> QuestionOptions { get; } = [];
    /// <summary>Raised on the UI thread after content was appended, so the view can keep the scroll position pinned to the end.</summary>
    public event Action? ContentGrew;

    [ObservableProperty] private string _title;
    [ObservableProperty] private string _input = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(BusyText))] private bool _isBusy;
    [ObservableProperty] private string _workflowText = "";
    [ObservableProperty] private bool _hasWorkflow;
    [ObservableProperty] private string _stopReason = "";
    [ObservableProperty] private bool _isStopped;
    [ObservableProperty] private bool _hasQuestion;
    [ObservableProperty] private string _questionText = "";
    [ObservableProperty] private string _answer = "";
    [ObservableProperty] private bool _isLoaded;
    [ObservableProperty] private int _droppedItems;
    public string BusyText => IsBusy ? "working…" : "idle";

    public async Task LoadAsync()
    {
        var messages = await _s.Sessions.ListMessagesAsync(Session.Id, 2000);
        var events = await _s.Sessions.ListEventsAsync(Session.Id, 5000);
        var outputs = new Dictionary<string, (string Output, bool Error)>();
        foreach (var (_, type, payload) in events)
        {
            if (type != nameof(ToolCallCompleted)) continue;
            try
            {
                using var doc = JsonDocument.Parse(payload);
                var id = doc.RootElement.TryGetProperty("call_id", out var c) ? c.GetString() : null;
                if (id != null) outputs[id] = (doc.RootElement.TryGetProperty("output", out var o) ? o.GetString() ?? "" : "", doc.RootElement.TryGetProperty("is_error", out var e) && e.ValueKind == JsonValueKind.True);
            }
            catch (JsonException) { }
        }
        _workflow = IsCoordinator ? await _s.Tasks.GetActiveWorkflowForSessionAsync(Session.Id) : null;
        var tasks = _workflow == null ? [] : await _s.Tasks.ListTasksAsync(_workflow.Id);
        var pending = _workflow == null ? null : (await _s.Tasks.ListUserInputsAsync(_workflow.Id)).LastOrDefault(q => q.State == UserInputState.Pending);
        var busy = _s.Live.IsBusy(Session.Id);
        _s.Pump.Post(() =>
        {
            var merged = new List<ChatItem>(messages.Count + tasks.Count);
            foreach (var m in messages)
            {
                var item = ToItem(m);
                if (item is ToolItem t && outputs.TryGetValue(t.CallId, out var o)) { t.Output = o.Output; t.IsError = o.Error; t.IsFinished = true; }
                else if (item is ToolItem unfinished && !busy) unfinished.IsFinished = true;
                merged.Add(item);
            }
            foreach (var t in tasks) merged.Add(Card(t));
            foreach (var i in merged.OrderBy(i => i.At)) Items.Add(i);
            ApplyWorkflow(_workflow);
            ApplyQuestion(pending);
            IsBusy = busy;
            IsLoaded = true;
            ContentGrew?.Invoke();
        });
    }

    private ChatItem ToItem(ChatMessage m)
    {
        if (m.Kind == "tool_call")
        {
            string callId = m.Id, input = "";
            if (m.MetadataJson != null)
            {
                try
                {
                    using var doc = JsonDocument.Parse(m.MetadataJson);
                    callId = doc.RootElement.TryGetProperty("call_id", out var c) ? c.GetString() ?? m.Id : m.Id;
                    input = doc.RootElement.TryGetProperty("input", out var i) ? i.GetString() ?? "" : "";
                }
                catch (JsonException) { }
            }
            var tool = new ToolItem { At = m.CreatedAt, CallId = callId, ToolName = m.Text, Input = input };
            _tools[callId] = tool;
            return tool;
        }
        return new MessageItem
        {
            At = m.CreatedAt, Role = m.Role, Kind = m.Kind, Text = m.Text,
            Author = m.Role switch { MessageRole.User => "You", MessageRole.Assistant => AgentName, MessageRole.Orchestrator => AgentName, MessageRole.Tool => "Tool", _ => "System" },
        };
    }

    private TaskCardItem Card(TaskRecord t)
    {
        if (!_cards.TryGetValue(t.Id, out var card)) _cards[t.Id] = card = new TaskCardItem { TaskId = t.Id, Owner = _owner, At = t.CreatedAt };
        card.Update(t, _owner.AgentName(t.AgentId));
        return card;
    }

    private void Append(ChatItem item)
    {
        Items.Add(item);
        if (Items.Count > MaxItems)
        {
            // Bounded in memory; the full history stays in the database and can be exported.
            var remove = MaxItems / 10;
            for (var i = 0; i < remove; i++) Items.RemoveAt(0);
            DroppedItems += remove;
        }
        ContentGrew?.Invoke();
    }

    // ------------------------------------------------------------ live events (UI thread unless noted)

    /// <summary>Called on provider threads for every streamed fragment. Only buffers; the UI is updated at most ~20 times per second.</summary>
    public void BufferDelta(string streamId, string text)
    {
        bool schedule;
        lock (_deltaGate)
        {
            if (_completedStreams.Contains(streamId)) return;
            if (!_pendingDeltas.TryGetValue(streamId, out var sb)) { _pendingDeltas[streamId] = sb = new StringBuilder(); _deltaOrder.Add(streamId); }
            sb.Append(text);
            schedule = !_deltaFlushScheduled;
            _deltaFlushScheduled = true;
        }
        if (schedule) _s.Pump.PostDelayed(FlushDeltas, TimeSpan.FromMilliseconds(45));
    }

    private void FlushDeltas()
    {
        List<(string Id, string Text)> batch = [];
        lock (_deltaGate)
        {
            foreach (var id in _deltaOrder) batch.Add((id, _pendingDeltas[id].ToString()));
            _pendingDeltas.Clear(); _deltaOrder.Clear(); _deltaFlushScheduled = false;
        }
        foreach (var (id, text) in batch)
        {
            if (!_streams.TryGetValue(id, out var item))
            {
                _streams[id] = item = new MessageItem { At = DateTimeOffset.UtcNow, Role = MessageRole.Assistant, Kind = "message", Author = AgentName, StreamId = id, IsStreaming = true };
                Append(item);
            }
            item.Text += text;
        }
        if (batch.Count > 0) ContentGrew?.Invoke();
    }

    public void OnSessionEvent(AgentEvent e)
    {
        switch (e)
        {
            case MessageCompleted m:
                lock (_deltaGate) { _completedStreams.Add(m.MessageId); if (_pendingDeltas.Remove(m.MessageId)) _deltaOrder.Remove(m.MessageId); }
                if (_streams.Remove(m.MessageId, out var stream)) { stream.Text = m.Text; stream.IsStreaming = false; ContentGrew?.Invoke(); }
                else if (m.Text.Length > 0) Append(new MessageItem { At = m.At, Role = MessageRole.Assistant, Kind = "message", Author = AgentName, Text = m.Text });
                break;
            case ToolCallCompleted t:
                if (_tools.TryGetValue(t.CallId, out var tool)) { tool.Output = t.Output; tool.IsError = t.IsError; tool.IsFinished = true; }
                break;
            case TurnCompleted:
                foreach (var s in _streams.Values) s.IsStreaming = false;
                _streams.Clear();
                lock (_deltaGate) _completedStreams.Clear();
                foreach (var t in _tools.Values) if (!t.IsFinished) t.IsFinished = true;
                break;
        }
    }

    public void OnMessageAppended(ChatMessage m)
    {
        // Assistant text arrives through the streaming path (MessageCompleted); everything else is appended here.
        if (m.Role == MessageRole.Assistant && m.Kind == "message") return;
        Append(ToItem(m));
    }

    public void OnTaskChanged(TaskRecord t)
    {
        if (_workflow == null || t.WorkflowId != _workflow.Id) return;
        var isNew = !_cards.ContainsKey(t.Id);
        var card = Card(t);
        if (isNew) Append(card);
    }

    public void OnWorkflowChanged(WorkflowRecord wf)
    {
        if (wf.CoordinatorSessionId != Session.Id) return;
        ApplyWorkflow(wf);
    }

    public void OnUserInputChanged(UserInputRequest q)
    {
        if (_workflow == null || q.WorkflowId != _workflow.Id) return;
        ApplyQuestion(q.State == UserInputState.Pending ? q : _question?.Id == q.Id ? null : _question);
    }

    public void OnSessionChanged(AgentSessionRecord s) { Session = s; Title = s.Title; OnPropertyChanged(nameof(ModelText)); }

    private void ApplyWorkflow(WorkflowRecord? wf)
    {
        _workflow = wf;
        HasWorkflow = wf != null;
        if (wf == null) { WorkflowText = ""; IsStopped = false; StopReason = ""; return; }
        var hard = WorkflowEngine.IsHardStop(wf);
        IsStopped = hard || (wf.State == WorkflowState.WaitingForUser && wf.StopReason == WorkflowEngine.WaitingForRecovery);
        StopReason = IsStopped ? wf.StopReason ?? "" : "";
        WorkflowText = wf.State switch
        {
            WorkflowState.Active => "Workflow active",
            WorkflowState.WaitingForTasks => "Waiting for delegated tasks",
            WorkflowState.WaitingForUser => hard ? "Stopped — needs your decision" : wf.StopReason == WorkflowEngine.WaitingForAnswer ? "Waiting for your answer" : "Waiting for you",
            WorkflowState.Completed => "Workflow completed" + (string.IsNullOrEmpty(wf.CompletionSummary) ? "" : ": " + wf.CompletionSummary),
            _ => "Workflow stopped",
        } + $"  ·  continuations {wf.ContinuationCount}";
    }

    private void ApplyQuestion(UserInputRequest? q)
    {
        _question = q;
        HasQuestion = q != null;
        QuestionText = q?.Question ?? "";
        QuestionOptions.Clear();
        if (q != null) foreach (var o in q.Options) QuestionOptions.Add(o);
    }

    // ------------------------------------------------------------ commands

    [RelayCommand]
    private void Send()
    {
        var text = Input.Trim();
        if (text.Length == 0 || !CanSend) return;
        Input = "";
        _s.Engine.SendUserMessage(Session.Id, text);
    }

    [RelayCommand] private Task Interrupt() => _s.RunAsync("Interrupt", () => _s.Engine.InterruptAsync(Session.Id));

    /// <summary>Deliberate continuation after a stop (loop/budget detection, failure, restart).</summary>
    [RelayCommand]
    private Task Resume() => _s.RunAsync("Resume", async () =>
    {
        if (_workflow != null && WorkflowEngine.IsHardStop(_workflow)) await _s.Engine.AllowContinuationAsync(_workflow.Id);
        else _s.Engine.ResumeWorkflow(Session.Id);
    });

    [RelayCommand]
    private Task SubmitAnswer(string? option) => _s.RunAsync("Answer", async () =>
    {
        var text = string.IsNullOrWhiteSpace(option) ? Answer.Trim() : option;
        if (_question == null || text.Length == 0) return;
        Answer = "";
        await _s.Engine.AnswerUserInputAsync(_question.Id, text);
    });

    [RelayCommand]
    private Task DismissQuestion() => _s.RunAsync("Dismiss question", async () => { if (_question != null) await _s.Engine.CancelUserInputAsync(_question.Id); });

    [RelayCommand]
    private Task Export() => _s.RunAsync("Export session", async () =>
    {
        var path = await _s.Dialogs.PickSaveFileAsync("Export session history", Sanitize(Title) + ".md", "md");
        if (path == null) return;
        var messages = await _s.Sessions.ListMessagesAsync(Session.Id, 100000);
        var content = path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? SessionExporter.ToJson(Session, messages) : SessionExporter.ToMarkdown(Session, AgentName, _owner.SelectedProject?.Name ?? Session.ProjectId, messages);
        await File.WriteAllTextAsync(path, content);
        _s.Notifications.Notify(NotificationSeverity.Info, "Session exported", path, "app");
    });

    [RelayCommand] private void Close() => _owner.CloseChat(this);

    private static string Sanitize(string name) => string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
}
