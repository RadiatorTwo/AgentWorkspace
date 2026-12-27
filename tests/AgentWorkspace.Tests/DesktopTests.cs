using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using AgentWorkspace.Core.Abstractions;
using AgentWorkspace.Core.Domain;
using AgentWorkspace.Core.Permissions;
using AgentWorkspace.Core.Providers;
using AgentWorkspace.Core.Tasks;
using AgentWorkspace.Desktop;
using AgentWorkspace.Desktop.Markdown;
using AgentWorkspace.Desktop.Services;
using AgentWorkspace.Desktop.ViewModels;
using AgentWorkspace.Desktop.Views;
using AgentWorkspace.Infrastructure;
using AgentWorkspace.Orchestration;
using AgentWorkspace.Providers.OpenCode;
using AgentWorkspace.Tests.Support;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AgentWorkspace.Tests;

public static class HeadlessEntry
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UseSkia().UseHarfBuzz().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).WithInterFont();
}

/// <summary>One headless Avalonia session shared by all UI tests (real controls, real layout, Skia rendering, no display).</summary>
public sealed class HeadlessFixture : IDisposable
{
    public HeadlessUnitTestSession Session { get; } = HeadlessUnitTestSession.StartNew(typeof(HeadlessEntry));
    /// <summary>The session's dispatcher thread is a background thread; waiting for it at process end can block, so it is given a bounded time.</summary>
    public void Dispose() => Task.Run(Session.Dispose).Wait(TimeSpan.FromSeconds(3));
    /// <summary>Runs a test body on the headless UI thread and awaits it to the end (Dispatch only awaits Func&lt;Task&lt;T&gt;&gt;).</summary>
    public Task Run(Func<Task> test) => Session.Dispatch(async () => { await test(); return true; }, CancellationToken.None);

    public static async Task Until(Func<bool> condition, int timeoutMs = 15000, string what = "condition")
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds > timeoutMs) throw new TimeoutException("Timed out waiting for " + what);
            await Task.Delay(15);
        }
    }

    public static string ShotDir()
    {
        var dir = Environment.GetEnvironmentVariable("AW_SCREENSHOT_DIR");
        if (string.IsNullOrWhiteSpace(dir)) dir = Path.Combine(Path.GetTempPath(), "agentworkspace-shots");
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>Saves a rendered frame for visual review. Returns false when the headless renderer produced no frame.</summary>
    public static bool Shot(Window window, string name)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            Dispatcher.UIThread.RunJobs();
            using var frame = window.CaptureRenderedFrame();
            if (frame == null) continue;
            using var file = File.Create(Path.Combine(ShotDir(), name + ".png"));
#pragma warning disable CS0618 // the PNG default of the older overload is exactly what is wanted here
            frame.Save(file);
#pragma warning restore CS0618
            return true;
        }
        Console.Error.WriteLine($"[shot] no frame rendered for '{name}'");
        return false;
    }
}

[CollectionDefinition("ui", DisableParallelization = true)]
public sealed class UiCollection : ICollectionFixture<HeadlessFixture>;

/// <summary>Desktop shell tests with MOCK providers: they prove the UI and its wiring, not the real CLIs.</summary>
[Collection("ui")]
public class DesktopTests(HeadlessFixture ui)
{
    private sealed class Shell : IAsyncDisposable
    {
        public required ServiceProvider Sp { get; init; }
        public required MainViewModel Vm { get; init; }
        public required MainWindow Window { get; init; }
        public required MockProvider Claude { get; init; }
        public required MockProvider Codex { get; init; }
        public AppServices S => Sp.GetRequiredService<AppServices>();
        public async ValueTask DisposeAsync()
        {
            Window.DataContext = null;
            await Task.Run(() => Vm.ShutdownAsync(null));
            await Sp.DisposeAsync();
        }
    }

    private static Task<Shell> StartAsync(bool show = true, params MockProvider[] extraProviders) => StartAsync(show, _ => { }, extraProviders);

    private static async Task<Shell> StartAsync(bool show, Action<IServiceCollection> configure, params MockProvider[] extraProviders)
    {
        var claude = new MockProvider("claude"); var codex = new MockProvider("codex");
        var sp = AppHost.Build(TestHost.NewDir("desktop-data"), new AvaloniaUiPump(), s =>
        {
            s.RemoveAll<IAgentProvider>();
            s.AddSingleton<ISecretProtector>(new FakeProtector());
            s.AddSingleton<IAgentProvider>(claude); s.AddSingleton<IAgentProvider>(codex);
            foreach (var extra in extraProviders) s.AddSingleton<IAgentProvider>(extra);
            configure(s);
        });
        var vm = sp.GetRequiredService<MainViewModel>();
        var window = new MainWindow { DataContext = vm, Width = 1500, Height = 900 };
        if (show) window.Show();
        await Task.Run(vm.InitializeAsync);
        await HeadlessFixture.Until(() => !vm.IsStarting, what: "startup");
        return new Shell { Sp = sp, Vm = vm, Window = window, Claude = claude, Codex = codex };
    }

    private static JsonObject T(string agent, string title, string intent = "write") => new() { ["agent_id"] = agent, ["title"] = title, ["instructions"] = "do " + title, ["intent"] = intent };

    private sealed class YesDialogs : IDialogService
    {
        public List<string> Asked { get; } = [];
        public Task<string?> PickFolderAsync(string title) => Task.FromResult<string?>(null);
        public Task<string?> PickSaveFileAsync(string title, string suggestedName, string extension) => Task.FromResult<string?>(null);
        public Task<string?> PickOpenFileAsync(string title, string extension) => Task.FromResult<string?>(null);
        public Task<bool> ConfirmAsync(string title, string message, string confirmText = "OK") { Asked.Add(title); return Task.FromResult(true); }
        public Task SetClipboardAsync(string text) => Task.CompletedTask;
    }

    [Fact]
    public Task Sessions_are_swept_by_age_and_deleted_one_by_one() => ui.Run(async () =>
    {
        await using var shell = await StartAsync();
        var vm = shell.Vm;
        var dialogs = new YesDialogs();
        shell.S.Dialogs = dialogs;
        var project = await vm.AddProjectDirectoryAsync(TestHost.NewDir("ui-cleanup"));
        await HeadlessFixture.Until(() => vm.SelectedProject?.Id == project!.Id && vm.TeamAgents.Count == 9, what: "project selection");
        await vm.NewCoordinatorSessionCommand.ExecuteAsync(null);
        await HeadlessFixture.Until(() => vm.SelectedChat is { IsLoaded: true }, what: "chat tab");
        var open = vm.SelectedChat!.SessionId;
        var old = DateTimeOffset.UtcNow.AddDays(-40);
        foreach (var id in new[] { "old-open", "old-closed" })
            await shell.S.Sessions.UpsertSessionAsync(new AgentSessionRecord { Id = id, ProjectId = project!.Id, AgentId = "x", ProviderId = "codex", Kind = SessionKind.Direct, Title = id, CreatedAt = old, UpdatedAt = old });
        await vm.OnRolesChangedAsync();
        await HeadlessFixture.Until(() => vm.Sessions.Count == 3, what: "session list");
        await vm.Sessions.Single(s => s.Id == "old-open").OpenCommand.ExecuteAsync(null);
        await HeadlessFixture.Until(() => vm.Chats.Count == 2, what: "second chat tab");
        vm.LeftTabIndex = 1;
        HeadlessFixture.Shot(shell.Window, "sessions-cleanup");

        await vm.CleanUpSessionsCommand.ExecuteAsync(null);
        await HeadlessFixture.Until(() => vm.Sessions.Count == 2, what: "sweep");
        Assert.Equal(new[] { "old-open", open }.Order(), vm.Sessions.Select(s => s.Id).Order());   // the old one in a tab and the new one stay

        await vm.Sessions.Single(s => s.Id == "old-open").DeleteCommand.ExecuteAsync(null);
        await HeadlessFixture.Until(() => vm.Sessions.Count == 1 && vm.Chats.Count == 1, what: "single delete closes its tab");
        Assert.Equal(open, vm.Chats.Single().SessionId);
        Assert.Equal(open, Assert.Single(await shell.S.Sessions.ListSessionsAsync(project!.Id)).Id);
        Assert.Equal(["Clean up sessions", "Delete session"], dialogs.Asked);
    });

    [Fact]
    public Task The_session_list_shows_workers_below_their_coordinator_with_their_state_and_deletes_a_selection() => ui.Run(async () =>
    {
        await using var shell = await StartAsync();
        var vm = shell.Vm;
        var dialogs = new YesDialogs();
        shell.S.Dialogs = dialogs;
        var project = await vm.AddProjectDirectoryAsync(TestHost.NewDir("ui-session-tree"));
        await HeadlessFixture.Until(() => vm.SelectedProject?.Id == project!.Id && vm.TeamAgents.Count == 9, what: "project selection");
        var day = DateTimeOffset.UtcNow.AddDays(-3);
        AgentSessionRecord Session(string id, SessionKind kind, int hour, string? parent = null) =>
            new() { Id = id, ProjectId = project!.Id, AgentId = "x", ProviderId = "codex", Kind = kind, Title = id, ParentSessionId = parent, CreatedAt = day.AddHours(hour), UpdatedAt = day.AddHours(hour) };
        // "c1" is older than the direct chat, but its second worker was used last.
        foreach (var r in new[] { Session("c1", SessionKind.Coordinator, 0), Session("w1", SessionKind.Worker, 1, "c1"), Session("direct", SessionKind.Direct, 2), Session("w2", SessionKind.Worker, 3, "c1"), Session("c2", SessionKind.Coordinator, -5) })
            await shell.S.Sessions.UpsertSessionAsync(r);
        var workflow = new WorkflowRecord { Id = "wf1", ProjectId = project!.Id, CoordinatorSessionId = "c1", TeamId = "t", State = WorkflowState.WaitingForUser, CreatedAt = day, UpdatedAt = day };
        await shell.S.Tasks.CreateWorkflowAsync(workflow);
        TaskRecord Delegated(string id, string session) => new()
        {
            Id = id, WorkflowId = "wf1", ProjectId = project.Id, AgentId = "x", Title = id, Instructions = "do", WorkingDirectory = project.PrimaryDirectory, Fingerprint = id,
            WorkerSessionId = session, CreatedAt = day, UpdatedAt = day,
        };
        await shell.S.Tasks.CreateTaskAsync(Delegated("t1", "w1"));
        await shell.S.Tasks.CreateTaskAsync(Delegated("t2", "w2"));
        await shell.S.Tasks.TransitionAsync("t1", TaskState.Queued);
        await shell.S.Tasks.TransitionAsync("t1", TaskState.Running);
        await shell.S.Tasks.TransitionAsync("t1", TaskState.Completed);
        await shell.S.Tasks.TransitionAsync("t2", TaskState.Queued);
        await shell.S.Tasks.TransitionAsync("t2", TaskState.Running);
        await shell.S.Tasks.TransitionAsync("t2", TaskState.Failed);
        await vm.OnRolesChangedAsync();
        await HeadlessFixture.Until(() => vm.Sessions.Count == 5, what: "session list");

        Assert.Equal(["c1", "w1", "w2", "direct", "c2"], vm.Sessions.Select(x => x.Id));
        Assert.Equal([false, true, true, false, false], vm.Sessions.Select(x => x.IsChild));
        SessionItemViewModel Item(string id) => vm.Sessions.Single(x => x.Id == id);
        Assert.Equal((SessionMark.Attention, "Waiting for you"), (Item("c1").Mark, Item("c1").StatusText));
        Assert.Equal((SessionMark.Done, "Completed"), (Item("w1").Mark, Item("w1").StatusText));
        Assert.Equal((SessionMark.Failed, "Failed"), (Item("w2").Mark, Item("w2").StatusText));
        Assert.Equal((SessionMark.None, ""), (Item("direct").Mark, Item("direct").StatusText));
        Assert.Contains("Completed", Item("w1").Subtitle);
        Assert.DoesNotContain("Worker", Item("w1").Subtitle);   // the indent says it
        Assert.StartsWith("Coordinator", Item("c1").Subtitle);
        vm.LeftTabIndex = 1;
        await Task.Delay(200);
        // the rendered rows: the dot carries the state, a coordinator session stands out, a worker session is indented
        ListBoxItem Row(string id) => shell.Window.GetVisualDescendants().OfType<ListBoxItem>().Single(i => i.DataContext is SessionItemViewModel x && x.Id == id);
        string DotClasses(string id) => string.Join(" ", Row(id).GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Ellipse>().Single().Classes.Where(c => c != "dot"));
        Assert.Equal(("waiting", "done", "failed", ""), (DotClasses("c1"), DotClasses("w1"), DotClasses("w2"), DotClasses("direct")));
        Assert.Contains(Row("c1").GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "c1" && t.FontWeight == Avalonia.Media.FontWeight.SemiBold);
        Assert.DoesNotContain(Row("w1").GetVisualDescendants().OfType<TextBlock>(), t => t.FontWeight == Avalonia.Media.FontWeight.SemiBold);
        Assert.Contains(Row("w1").GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "└" && t.IsVisible);
        Assert.DoesNotContain(Row("c1").GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "└" && t.IsVisible);
        HeadlessFixture.Shot(shell.Window, "sessions-tree");

        // A turn that runs outranks the last state; a later worker session goes below the last one of its coordinator.
        Item("w1").IsBusy = true;
        Assert.Equal((SessionMark.Running, "Working"), (Item("w1").Mark, Item("w1").StatusText));
        Item("w1").IsBusy = false;

        Assert.False(vm.DeleteSelectedSessionsCommand.CanExecute(null));
        foreach (var id in new[] { "c1", "w1", "direct" }) vm.SelectedSessions.Add(Item(id));
        Assert.True(vm.DeleteSelectedSessionsCommand.CanExecute(null));
        await vm.DeleteSelectedSessionsCommand.ExecuteAsync(null);
        await HeadlessFixture.Until(() => vm.Sessions.Count == 1, what: "selection deleted");
        Assert.Equal("c2", vm.Sessions.Single().Id);   // the unselected worker went with its coordinator
        Assert.Equal("c2", Assert.Single(await shell.S.Sessions.ListSessionsAsync(project.Id)).Id);
        Assert.Equal(["Delete sessions"], dialogs.Asked);
    });

    [Fact]
    public Task Shell_runs_a_delegation_end_to_end_and_shows_it() => ui.Run(async () =>
    {
        await using var shell = await StartAsync();
        var vm = shell.Vm;
        var turn = 0;
        // This run has no review step; the requirement has its own test.
        await shell.S.Settings.SaveAsync(shell.S.Settings.Current with { RequireIndependentReview = false });
        shell.Claude.Handler = Coordinator;
        shell.Codex.Handler = (s, p, ct) => MockSession.Reply("Implemented.", "{\"summary\":\"translated the function\",\"changed_files\":[\"src/lib.rs\"],\"verification\":[{\"name\":\"cargo test\",\"status\":\"passed\",\"detail\":\"12 tests\"}]}");

        var dir = TestHost.NewDir("ui-project");
        var project = await vm.AddProjectDirectoryAsync(dir);
        Assert.NotNull(project);
        await HeadlessFixture.Until(() => vm.SelectedProject?.Id == project!.Id && vm.TeamAgents.Count == 9, what: "project selection");
        Assert.Equal("Static Recompilation Team", vm.TeamName);
        Assert.Equal(dir, project!.PrimaryDirectory, ignoreCase: OperatingSystem.IsWindows());
        Assert.Empty(Directory.EnumerateFileSystemEntries(dir));           // opening the project wrote nothing into it

        await vm.NewCoordinatorSessionCommand.ExecuteAsync(null);
        await HeadlessFixture.Until(() => vm.SelectedChat is { IsLoaded: true }, what: "chat tab");
        var chat = vm.SelectedChat!;
        Assert.True(chat.IsCoordinator);
        chat.Input = "Translate `sub_401000` to Rust and verify it.";
        chat.SendCommand.Execute(null);

        await HeadlessFixture.Until(() => vm.Tasks.Completed == 1 && chat.WorkflowText.StartsWith("Workflow completed") && !chat.IsBusy, what: "workflow completion");
        await Task.Delay(150);
        var messages = chat.Items.OfType<MessageItem>().ToList();
        Assert.Single(messages, m => m.IsUser);
        Assert.Contains(messages, m => m.IsAssistant && m.Text.Contains("delegated") && !m.IsStreaming);
        Assert.Contains(messages, m => m.Role == MessageRole.Orchestrator);                 // the automatic continuation with structured results
        var card = Assert.Single(chat.Items.OfType<TaskCardItem>());
        Assert.Equal(TaskState.Completed, card.State);
        Assert.Contains(chat.Items.OfType<ToolItem>(), t => t.ToolName.Contains("delegate_task") || t.IsFinished);
        Assert.Equal(1, vm.Tasks.Items.Count);
        Assert.Equal(0, vm.ActiveAgents);
        Assert.Contains(vm.Sessions, s => s.Record.Kind == SessionKind.Worker);
        Assert.Contains(vm.Activity.Items, a => a.Source == "scheduler" && a.Text.Contains("Completed"));

        // task details and worker chat tab
        vm.ShowTask(card.TaskId);
        await HeadlessFixture.Until(() => vm.Tasks.HasSelection && vm.Tasks.Detail.Contains("worker claim"), what: "task detail");
        Assert.Contains("translated the function", vm.Tasks.Detail);
        Assert.False(vm.Tasks.CanCancel);
        await vm.OpenWorkerChatAsync(card.TaskId);
        await HeadlessFixture.Until(() => vm.Chats.Count == 2 && vm.SelectedChat is { IsWorker: true, IsLoaded: true }, what: "worker tab");
        Assert.False(vm.SelectedChat!.CanSend);
        vm.SelectedChat = chat;
        await Task.Delay(200);
        HeadlessFixture.Shot(shell.Window, "shell-dark");

        // theme switch re-renders without errors
        ((App)Application.Current!).ApplyTheme("Light");
        await Task.Delay(200);
        HeadlessFixture.Shot(shell.Window, "shell-light");
        ((App)Application.Current!).ApplyTheme("Dark");

        async IAsyncEnumerable<AgentEvent> Coordinator(MockSession s, string prompt, [EnumeratorCancellation] CancellationToken ct)
        {
            if (Interlocked.Increment(ref turn) == 1)
            {
                yield return new ToolCallStarted("c1", "mcp__orchestrator__delegate_task", "{\"agent_id\":\"agent_recomp_developer\"}");
                var agents = await s.CallToolAsync("list_agents", new JsonObject(), ct);
                var dev = agents["agents"]!.AsArray().First(a => a!["provider"]!.GetValue<string>() == "codex")!["agent_id"]!.GetValue<string>();
                var r = await s.CallToolAsync("delegate_task", T(dev, "Translate sub_401000"), ct);
                yield return new ToolCallCompleted("c1", "mcp__orchestrator__delegate_task", r.ToJsonString(), false);
                foreach (var part in new[] { "I **delegated** the translation ", "to the Recomp Developer.\n\n", "```rust\nfn sub_401000(a: u32) -> u32 {\n    a.wrapping_add(1) // placeholder\n}\n```\n", "\n- waiting for the result\n" })
                {
                    yield return new TextDelta("m1", part);
                    await Task.Delay(60, ct);
                }
                yield return new MessageCompleted("m1", "I **delegated** the translation to the Recomp Developer.\n\n```rust\nfn sub_401000(a: u32) -> u32 {\n    a.wrapping_add(1) // placeholder\n}\n```\n\n- waiting for the result\n");
                yield return new TurnCompleted(TurnOutcome.Completed, "delegated", null);
            }
            else
            {
                await s.CallToolAsync("complete_workflow", new JsonObject { ["summary"] = "sub_401000 translated and verified" }, ct);
                yield return new MessageCompleted("m2", "Done. The worker reports `cargo test` passed (**worker claim**, not observed by the backend).");
                yield return new TurnCompleted(TurnOutcome.Completed, "done", null);
            }
        }
    });

    [Fact]
    public Task Ten_thousand_errors_neither_block_the_ui_nor_create_ten_thousand_controls() => ui.Run(async () =>
    {
        await using var shell = await StartAsync();
        var n = shell.S.Notifications;
        n.DismissAll();
        var uiBlocked = TimeSpan.Zero; var maxGap = TimeSpan.Zero;
        // heartbeat on the UI thread: measures the longest stall while producers hammer the sink from background threads
        var last = Stopwatch.GetTimestamp(); var running = true;
        var heartbeat = new DispatcherTimer(TimeSpan.FromMilliseconds(10), DispatcherPriority.Normal, (_, _) =>
        {
            var now = Stopwatch.GetTimestamp(); var gap = Stopwatch.GetElapsedTime(last, now); last = now;
            if (running && gap > maxGap) maxGap = gap;
        });
        heartbeat.Start();
        var sw = Stopwatch.StartNew();
        await Task.WhenAll(Enumerable.Range(0, 8).Select(t => Task.Run(() =>
        {
            for (var i = 0; i < 1250; i++) n.Notify(NotificationSeverity.Error, "Provider crashed", "codex exited with code 1", "codex");       // 10,000 identical
            for (var i = 0; i < 1250; i++) n.Notify(NotificationSeverity.Error, $"Distinct failure {t}-{i}", "detail " + i, "worker");               // 10,000 distinct
        })));
        var produce = sw.Elapsed;
        await HeadlessFixture.Until(() => n.Center.Any(i => i.Count == 10000), what: "merged notification");
        await Task.Delay(300);
        running = false; heartbeat.Stop();

        Assert.Equal(20000, n.Received);
        Assert.True(n.Toasts.Count <= NotificationService.MaxToasts, $"toasts: {n.Toasts.Count}");
        Assert.True(n.Center.Count <= NotificationService.MaxCenterItems, $"center: {n.Center.Count}");
        Assert.Equal(10000, n.Center.Single(i => i.Title == "Provider crashed").Count);
        // real controls: at most three toast visuals, and the virtualised Problems list realises only what is visible
        shell.Vm.ShowProblemsCommand.Execute(null);
        shell.Vm.IsNotificationCenterOpen = true;
        await Task.Delay(300);
        var toastVisuals = shell.Window.GetVisualDescendants().OfType<Border>().Count(b => b.Classes.Contains("toast") && b.DataContext is NotificationItem && b.IsEffectivelyVisible);
        Assert.InRange(toastVisuals, 1, 3);
        var itemVisuals = shell.Window.GetVisualDescendants().OfType<ListBoxItem>().Count(i => i.DataContext is NotificationItem);
        Assert.True(itemVisuals < 200, $"realised notification rows: {itemVisuals}");
        Assert.True(maxGap < TimeSpan.FromMilliseconds(500), $"UI thread stalled for {maxGap.TotalMilliseconds:F0} ms (production took {produce.TotalMilliseconds:F0} ms)");
        HeadlessFixture.Shot(shell.Window, "notification-flood");

        // dismiss-all empties toasts and centre and is persisted
        shell.Vm.DismissAllNotificationsCommand.Execute(null);
        Assert.Empty(n.Toasts); Assert.Empty(n.Center);
        await shell.Sp.GetRequiredService<AgentWorkspace.Persistence.Database>().FlushAsync();
        Assert.DoesNotContain(await shell.Sp.GetRequiredService<INotificationStore>().ListAsync(1000), r => !r.Dismissed);
    });

    [Fact]
    public Task Large_history_is_virtualised_and_bounded() => ui.Run(async () =>
    {
        await using var shell = await StartAsync();
        var vm = shell.Vm; var s = shell.S;
        var project = (await vm.AddProjectDirectoryAsync(TestHost.NewDir("ui-history")))!;
        await HeadlessFixture.Until(() => vm.SelectedProject?.Id == project.Id && vm.TeamAgents.Count > 0);
        var agent = vm.TeamAgents.First(a => !a.IsCoordinator).Agent;
        var session = await s.Engine.CreateSessionAsync(project, agent, SessionKind.Direct, "Large history");
        var start = DateTimeOffset.UtcNow.AddHours(-1);
        var writes = new List<Task>();
        for (var i = 0; i < 6000; i++)
            writes.Add(s.Sessions.AppendMessageAsync(new ChatMessage { Id = Ids.New("msg"), SessionId = session.Id, Role = i % 2 == 0 ? MessageRole.User : MessageRole.Assistant, Kind = "message", CreatedAt = start.AddSeconds(i),
                Text = i % 2 == 0 ? $"Question {i}" : $"## Answer {i}\n\nSome **markdown** with `code` and a list:\n\n- one\n- two\n\n```rust\nfn f{i}() -> u32 {{ {i} }}\n```" }));
        await Task.WhenAll(writes);
        var sw = Stopwatch.StartNew();
        await vm.OpenSessionAsync(session);
        await HeadlessFixture.Until(() => vm.SelectedChat is { IsLoaded: true }, what: "chat load");
        await Task.Delay(400);
        var chat = vm.SelectedChat!;
        Assert.InRange(chat.Items.Count, 1000, ChatViewModel.MaxItems);      // the newest part of the history; the rest stays in the database
        var view = shell.Window.GetVisualDescendants().OfType<ChatView>().Single();
        var rendered = view.GetVisualDescendants().OfType<MarkdownView>().Count();
        Assert.True(rendered < 120, $"markdown views realised: {rendered} for {chat.Items.Count} items");
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"opening took {sw.Elapsed.TotalSeconds:F1}s");
        // the view starts at the end of the conversation
        var scroll = view.GetVisualDescendants().OfType<ScrollViewer>().First(x => x.Name == "Scroll");
        Assert.True(scroll.Extent.Height > scroll.Viewport.Height * 5);
        Assert.True(scroll.Offset.Y > scroll.Extent.Height - scroll.Viewport.Height - 200, $"offset {scroll.Offset.Y} of {scroll.Extent.Height}");

        // output panel: 100,000 lines keep a bounded tail
        var lines = Enumerable.Range(0, 100_000).Select(i => new OutputLine("12:00:00", "worker", "line " + i, false)).ToList();
        vm.Output.AddRange(lines);
        Assert.Equal(OutputViewModel.MaxLines, vm.Output.Lines.Count);
        Assert.Equal("line 99999", vm.Output.Lines[^1].Text);
        Assert.Equal(100_000 - OutputViewModel.MaxLines, vm.Output.DroppedLines);
        for (var i = 0; i < 2000; i++) vm.Activity.Add(DateTimeOffset.UtcNow, "x", "event " + i);
        Assert.Equal(ActivityViewModel.MaxItems, vm.Activity.Items.Count);
    });

    [Fact]
    public Task Chat_with_very_different_row_heights_scrolls_steadily_to_its_end() => ui.Run(async () =>
    {
        await using var shell = await StartAsync();
        var vm = shell.Vm; var s = shell.S;
        var project = (await vm.AddProjectDirectoryAsync(TestHost.NewDir("ui-uneven")))!;
        await HeadlessFixture.Until(() => vm.SelectedProject?.Id == project.Id && vm.TeamAgents.Count > 0);
        var agent = vm.TeamAgents.First(a => !a.IsCoordinator).Agent;
        var session = await s.Engine.CreateSessionAsync(project, agent, SessionKind.Direct, "Uneven rows");
        var start = DateTimeOffset.UtcNow.AddHours(-1);
        var random = new Random(7);
        for (var i = 0; i < 400; i++)
        {
            // long runs of folded one-line rows between answers that are several screens high
            var tall = i % 25 is 0 or 1 || i > 394;
            await s.Sessions.AppendMessageAsync(new ChatMessage { Id = Ids.New("msg"), SessionId = session.Id, Role = MessageRole.Assistant, Kind = tall ? "message" : "reasoning", CreatedAt = start.AddSeconds(i),
                Text = tall ? string.Join("\n\n", Enumerable.Range(0, random.Next(10, 90)).Select(n => $"Paragraph {n} of answer {i}.")) : $"Thought {i}" });
        }
        await vm.OpenSessionAsync(session);
        await HeadlessFixture.Until(() => vm.SelectedChat is { IsLoaded: true }, what: "chat load");
        await Task.Delay(400);
        var view = shell.Window.GetVisualDescendants().OfType<ChatView>().Single();
        var scroll = view.GetVisualDescendants().OfType<ScrollViewer>().First(x => x.Name == "Scroll");
        var last = vm.SelectedChat!.Items[^1];
        var log = new System.Text.StringBuilder();
        void Trace(string what) => log.AppendLine(FormattableString.Invariant($"{what}: offset {scroll.Offset.Y:F0} extent {scroll.Extent.Height:F0} thumb {ThumbMid():F0} end-visible {EndVisible()}"));
        bool EndVisible() => view.GetVisualDescendants().OfType<ContentPresenter>().Any(c => c.DataContext == last && c.IsEffectivelyVisible && c.TranslatePoint(new Point(0, c.Bounds.Height), scroll) is { } b && b.Y > 0 && b.Y <= scroll.Viewport.Height + 20);
        var bar = scroll.GetVisualDescendants().OfType<ScrollBar>().Single(b => b.Orientation == Avalonia.Layout.Orientation.Vertical && b.TemplatedParent == scroll);
        var thumb = bar.GetVisualDescendants().OfType<Thumb>().Single();
        Point At(double y) => bar.TranslatePoint(new Point(bar.Bounds.Width / 2, y), shell.Window)!.Value;
        double ThumbMid() => thumb.TranslatePoint(new Point(0, thumb.Bounds.Height / 2), bar)!.Value.Y;
        // the row at the top of the viewport and where it is, to tell real movement from a mere change of the numbers
        (int Index, double Y) TopRow() => view.GetVisualDescendants().OfType<ContentPresenter>().Where(c => c.DataContext is ChatItem && c.GetVisualParent() is VirtualizingPanel)
            .Select(c => (vm.SelectedChat.Items.IndexOf((ChatItem)c.DataContext!), c.TranslatePoint(default, scroll)!.Value.Y, c.Bounds.Height)).Where(r => r.Y + r.Height > 0).Select(r => (r.Item1, r.Y)).Min();
        Trace("open");
        Assert.True(EndVisible(), log.ToString());

        // up with the wheel through rows whose height is not known yet: the content moves by the wheel step, never more
        var middle = scroll.TranslatePoint(new Point(scroll.Bounds.Width / 2, scroll.Bounds.Height / 2), shell.Window)!.Value;
        for (var i = 0; i < 150; i++)
        {
            var before = TopRow();
            shell.Window.MouseWheel(middle, new Vector(0, 3)); await Task.Delay(5);
            var after = TopRow();
            Trace($"up {i} row {after}");
            Assert.True(after.Index <= before.Index, log.ToString());
            if (after.Index == before.Index) Assert.True(Math.Abs(after.Y - before.Y - 150) < 2, log.ToString());
        }

        // pulling the scroll bar down: it stays under the pointer and arrives at the end
        scroll.ScrollToHome(); await Task.Delay(100); Trace("home");
        var y = ThumbMid();
        shell.Window.MouseMove(At(y)); shell.Window.MouseDown(At(y), MouseButton.Left);
        while (y < bar.Bounds.Height + 40)
        {
            y += 8; shell.Window.MouseMove(At(y)); await Task.Delay(15);
            Trace(FormattableString.Invariant($"pointer {y:F0}"));
            if (y < bar.Bounds.Height - 40) Assert.True(Math.Abs(ThumbMid() - y) < 40, log.ToString());
        }
        shell.Window.MouseUp(At(y), MouseButton.Left); await Task.Delay(100); Trace("released");
        Assert.True(EndVisible(), log.ToString());

        // one jump from the top to the end
        scroll.ScrollToHome(); await Task.Delay(100); scroll.ScrollToEnd(); await Task.Delay(100); Trace("end");
        Assert.True(EndVisible(), log.ToString());

        // while older messages are read, trimming the start and appending at the end leaves them where they are
        scroll.Offset = new Vector(0, scroll.Extent.Height / 2); await Task.Delay(100);
        var items = vm.SelectedChat.Items; var reading = TopRow(); Trace("reading");
        for (var i = 0; i < 40; i++) items.RemoveAt(0);
        for (var i = 0; i < 5; i++) items.Insert(items.Count - 1, new MessageItem { Author = "x", Role = MessageRole.Assistant, Kind = "message", Text = "New message" });
        await Task.Delay(100); Trace("trimmed");
        Assert.Equal(reading.Index - 40, TopRow().Index); Assert.Equal(reading.Y, TopRow().Y, 1.0);

        // down with the wheel: the scroll bar never moves back up
        for (var i = 0; i < 1000 && !EndVisible(); i++)
        {
            var before = ThumbMid();
            shell.Window.MouseWheel(middle, new Vector(0, -3)); await Task.Delay(3); Trace("down " + i);
            Assert.True(ThumbMid() > before - 3, log.ToString());
        }
        Assert.True(EndVisible(), log.ToString());
    });

    [Fact]
    public Task Approvals_wait_in_their_own_panel_and_a_denial_reaches_the_agent() => ui.Run(async () =>
    {
        await using var shell = await StartAsync();
        var vm = shell.Vm;
        ApprovalDecision? seen = null;
        shell.Claude.Handler = Ask;
        var project = (await vm.AddProjectDirectoryAsync(TestHost.NewDir("ui-approval")))!;
        await HeadlessFixture.Until(() => vm.SelectedProject?.Id == project.Id && vm.TeamAgents.Count > 0);
        var assistant = vm.TeamAgents.First(a => a.Agent.ProviderId == "claude" && !a.IsCoordinator);
        await assistant.StartChatCommand.ExecuteAsync(null);
        await HeadlessFixture.Until(() => vm.SelectedChat is { IsLoaded: true });
        var chat = vm.SelectedChat!;
        chat.Input = "write a file"; chat.SendCommand.Execute(null);
        await HeadlessFixture.Until(() => vm.Approvals.Pending.Count == 1, what: "approval request");
        Assert.True(vm.ShowBottom); Assert.Equal(3, vm.BottomTabIndex);                      // the dedicated panel comes forward, non-modally
        Assert.DoesNotContain(vm.Notifications.Toasts, t => t.Title.Contains("pproval")); // approvals are never toasts
        Assert.True(chat.IsBusy);
        HeadlessFixture.Shot(shell.Window, "approval-pending");
        await vm.Approvals.Pending[0].DenyCommand.ExecuteAsync(null);
        await HeadlessFixture.Until(() => seen != null && !chat.IsBusy, what: "denial delivery");
        Assert.Equal(ApprovalDecision.Deny, seen);
        Assert.Empty(vm.Approvals.Pending);
        Assert.Equal("Denied", vm.Approvals.History[0].StateText);

        async IAsyncEnumerable<AgentEvent> Ask(MockSession s, string prompt, [EnumeratorCancellation] CancellationToken ct)
        {
            var tcs = s.Approvals["req-1"] = new TaskCompletionSource<ApprovalDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
            yield return new ApprovalRequested("req-1", PermissionCategory.Write, "Write", "write notes.txt", "{\"file_path\":\"notes.txt\"}");
            seen = await tcs.Task.WaitAsync(ct);
            yield return new MessageCompleted("m", "I could not write the file because the request was denied.");
            yield return new TurnCompleted(TurnOutcome.Completed, "denied", null);
        }
    });

    [Fact]
    public Task Settings_validate_roles_and_round_trip_import_export() => ui.Run(async () =>
    {
        await using var shell = await StartAsync();
        var vm = shell.Vm; var s = shell.S;
        var project = (await vm.AddProjectDirectoryAsync(TestHost.NewDir("ui-settings")))!;
        await HeadlessFixture.Until(() => vm.SelectedProject?.Id == project.Id && vm.TeamAgents.Count > 0);
        var settings = new SettingsViewModel(s, vm);
        var window = new SettingsWindow { DataContext = settings };
        window.Show();
        await settings.LoadAsync();
        await HeadlessFixture.Until(() => settings.Agents.Count == 9 && settings.Providers.All(p => p.Models.Count > 0), what: "settings load");
        Assert.All(settings.Providers, p => Assert.True(p.IsOk));
        HeadlessFixture.Shot(window, "settings");

        // unsupported effort for a reported model is rejected before it can be saved
        var dev = settings.Agents.First(a => a.ProviderId == "codex");
        settings.SelectedAgent = dev;
        dev.Model = "mock-default"; dev.Effort = "ultra";
        Assert.False(dev.IsValid); Assert.Contains("not supported", dev.Validation);
        await settings.SaveAgentCommand.ExecuteAsync(null);
        Assert.NotEqual("ultra", (await s.Agents.GetAgentAsync(dev.Id))!.Effort);
        dev.Effort = "high";
        Assert.True(dev.IsValid, dev.Validation);
        Assert.Contains(ModelResolver.HighestEffort, dev.EffortOptions);

        // project override changes the effective agent for this project only
        var template = settings.Agents.First(a => a.Name == "Recomp Assistant");
        settings.SelectedAgent = template;
        settings.CreateOverrideCommand.Execute(null);
        var ov = settings.SelectedAgent!;
        Assert.True(ov.IsOverride);
        ov.Name = "Recomp Assistant (strict)"; ov.Permissions.First(p => p.Category == PermissionCategory.Network).Level = PermissionLevel.Deny;
        await settings.SaveAgentCommand.ExecuteAsync(null);
        await HeadlessFixture.Until(() => vm.TeamAgents.Any(a => a.IsOverridden && a.Name == "Recomp Assistant (strict)"), what: "override in team panel");
        var effective = await AgentOverrides.GetEffectiveAsync(s.Agents, template.Id, project.Id);
        Assert.Equal("Recomp Assistant (strict)", effective!.Name); Assert.Equal(template.Id, effective.Id);
        Assert.Equal("Recomp Assistant", (await AgentOverrides.GetEffectiveAsync(s.Agents, template.Id, "another-project"))!.Name);

        // a team needs exactly one coordinator that is a member and may delegate
        var team = settings.Teams.Single();
        settings.SelectedTeam = team;
        team.Coordinator = team.Candidates.First(c => c.Name == "QA & Regression");
        await settings.SaveTeamCommand.ExecuteAsync(null);
        Assert.Contains("Delegation", team.Validation);
        Assert.Equal("agent_recomp_coordinator", (await s.Agents.GetTeamAsync(team.Id))!.CoordinatorAgentId);

        // export -> import creates independent copies and rejects garbage
        var json = RolesExchange.Export(await s.Agents.ListAgentsAsync(), await s.Agents.ListTeamsAsync());
        Assert.DoesNotContain("(strict)", json);                                         // project overrides are not exported
        var imported = RolesExchange.Import(json, ["claude", "codex", "opencode"], keepIds: false);
        Assert.Empty(imported.Errors); Assert.Equal(9, imported.Agents.Count);
        var importedTeam = Assert.Single(imported.Teams);
        Assert.Null(importedTeam.Validate(imported.Agents));
        Assert.DoesNotContain(imported.Agents, a => a.Id.StartsWith("agent_recomp"));
        Assert.NotEmpty(RolesExchange.Import("{\"format\":\"something else\"}", ["claude"], false).Errors);
        Assert.NotEmpty(RolesExchange.Import("not json", ["claude"], false).Errors);
        var unknownProvider = RolesExchange.Import(json, ["claude"], false);
        Assert.NotEmpty(unknownProvider.Errors); Assert.Empty(unknownProvider.Teams);

        // settings are persisted and applied to the live options
        settings.GlobalConcurrency = 2; settings.MaxAttempts = 5; settings.Theme = "Light"; settings.ToastSeconds = 4;
        await settings.SaveSettingsCommand.ExecuteAsync(null);
        var options = shell.Sp.GetRequiredService<OrchestrationOptions>();
        Assert.Equal(2, options.GlobalConcurrency); Assert.Equal(5, options.DefaultBudget.MaxAttemptsPerTask);
        Assert.Equal("Light", s.Settings.Current.Theme);
        Assert.DoesNotContain("token", (await shell.Sp.GetRequiredService<ISettingsStore>().GetAsync("app.settings"))!.ToLowerInvariant());   // no credentials in settings
        window.Close();
    });
    /// <summary>Stores a worker agent with the given fallback chain and opens the settings with it selected.</summary>
    private static async Task<(SettingsViewModel Settings, AgentEditorItem Agent)> OpenAgentEditorAsync(Shell shell, params AgentFallback[] fallbacks)
    {
        await shell.S.Agents.UpsertAgentAsync(new AgentDefinition { Id = "agent_fb", Name = "Chain", ProviderId = "claude", RoleType = AgentRoleType.Worker, Prompt = "work", Fallbacks = fallbacks });
        var settings = new SettingsViewModel(shell.S, shell.Vm);
        await settings.LoadAsync();
        await HeadlessFixture.Until(() => settings.Agents.Any(a => a.Id == "agent_fb") && settings.Providers.All(p => p.Models.Count > 0), what: "settings load");
        var agent = settings.Agents.First(a => a.Id == "agent_fb");
        settings.SelectedAgent = agent;
        return (settings, agent);
    }

    [Fact]
    public Task Agent_editor_loads_and_saves_fallbacks_in_order() => ui.Run(async () =>
    {
        await using var shell = await StartAsync(show: false);
        AgentFallback a = new("codex", "mock-default", "high"), b = new("claude", "", "low");
        var (settings, agent) = await OpenAgentEditorAsync(shell, a, b);
        Assert.Equal([a, b], agent.Fallbacks.Select(r => r.ToFallback()));
        Assert.Equal([1, 2], agent.Fallbacks.Select(r => r.Number));
        Assert.False(agent.IsDirty);

        agent.MoveFallbackUpCommand.Execute(agent.Fallbacks[1]);
        Assert.Equal([b, a], agent.ToDefinition().Fallbacks);
        Assert.Equal([1, 2], agent.Fallbacks.Select(r => r.Number));
        Assert.True(agent.IsDirty);
        agent.MoveFallbackDownCommand.Execute(agent.Fallbacks[0]);
        Assert.Equal([a, b], agent.ToDefinition().Fallbacks);
        agent.MoveFallbackUpCommand.Execute(agent.Fallbacks[0]);       // already first
        agent.MoveFallbackDownCommand.Execute(agent.Fallbacks[1]);     // already last
        Assert.Equal([a, b], agent.ToDefinition().Fallbacks);

        agent.MoveFallbackUpCommand.Execute(agent.Fallbacks[1]);
        await settings.SaveAgentCommand.ExecuteAsync(null);
        Assert.Equal([b, a], (await shell.S.Agents.GetAgentAsync("agent_fb"))!.Fallbacks);
    });

    [Fact]
    public Task Duplicating_and_overriding_an_agent_keeps_its_fallbacks() => ui.Run(async () =>
    {
        await using var shell = await StartAsync(show: false);
        var project = (await shell.Vm.AddProjectDirectoryAsync(TestHost.NewDir("ui-fallbacks")))!;
        await HeadlessFixture.Until(() => shell.Vm.SelectedProject?.Id == project.Id, what: "project selection");
        AgentFallback a = new("codex", "mock-default", "high"), b = new("claude");
        var (settings, agent) = await OpenAgentEditorAsync(shell, a, b);

        settings.DuplicateAgentCommand.Execute(null);
        var copyId = settings.SelectedAgent!.Id;
        Assert.NotEqual(agent.Id, copyId);
        await settings.SaveAgentCommand.ExecuteAsync(null);
        Assert.Equal([a, b], (await shell.S.Agents.GetAgentAsync(copyId))!.Fallbacks);

        await HeadlessFixture.Until(() => settings.Agents.Any(x => x.Id == copyId && !x.IsDirty), what: "reload");
        settings.SelectedAgent = settings.Agents.First(x => x.Id == agent.Id);
        settings.CreateOverrideCommand.Execute(null);
        Assert.True(settings.SelectedAgent!.IsOverride);
        var overrideId = settings.SelectedAgent.Id;
        await settings.SaveAgentCommand.ExecuteAsync(null);
        Assert.Equal([a, b], (await shell.S.Agents.GetAgentAsync(overrideId))!.Fallbacks);
    });

    [Fact]
    public Task Adding_and_removing_a_fallback_marks_the_agent_dirty() => ui.Run(async () =>
    {
        await using var shell = await StartAsync(show: false);
        var (_, agent) = await OpenAgentEditorAsync(shell);
        Assert.False(agent.IsDirty);
        agent.AddFallbackCommand.Execute(null);
        var row = Assert.Single(agent.Fallbacks);
        Assert.Equal(new AgentFallback("codex"), row.ToFallback());       // first provider that differs from the primary
        Assert.Equal(["mock-default"], row.ModelOptions);
        Assert.True(agent.IsDirty);

        agent.IsDirty = false;
        row.Effort = "high";
        Assert.True(agent.IsDirty);

        agent.IsDirty = false;
        agent.RemoveFallbackCommand.Execute(row);
        Assert.Empty(agent.Fallbacks);
        Assert.True(agent.IsDirty);

        Assert.False(agent.IsCoordinator);
        agent.RoleType = AgentRoleType.Coordinator;
        Assert.True(agent.IsCoordinator);
    });

    [Fact]
    public Task Changing_a_rows_provider_refills_its_model_options() => ui.Run(async () =>
    {
        await using var shell = await StartAsync(show: false);
        shell.Codex.Models.Clear();
        shell.Codex.Models.Add(new ModelInfo("codex-only", "Codex", null, ["medium"], "medium", true));
        var (_, agent) = await OpenAgentEditorAsync(shell, new AgentFallback("claude", "mock-default", "max"));
        var row = agent.Fallbacks[0];
        Assert.Equal(["mock-default"], row.ModelOptions);
        Assert.Equal(["low", "high", "max", ModelResolver.HighestEffort], row.EffortOptions);

        row.ProviderId = "codex";
        Assert.Equal(["codex-only"], row.ModelOptions);
        Assert.Equal(["medium", ModelResolver.HighestEffort], row.EffortOptions);
        Assert.Equal(new AgentFallback("codex"), row.ToFallback());

        // values the new provider also offers are kept
        row.Effort = ModelResolver.HighestEffort;
        row.ProviderId = "claude";
        Assert.Equal(new AgentFallback("claude", "", ModelResolver.HighestEffort), row.ToFallback());
    });

    [Fact]
    public Task Unusable_fallback_is_a_warning_and_does_not_block_saving() => ui.Run(async () =>
    {
        await using var shell = await StartAsync(show: false);
        shell.Codex.Unenforceable.Add(new EffectivePermission(PermissionCategory.Network, PermissionLevel.Deny, PermissionLevel.Allow, EnforcementKind.Unenforceable, "none"));
        AgentFallback unknown = new("nope"), effort = new("claude", "mock-default", "ultra"), policy = new("codex");
        var (settings, agent) = await OpenAgentEditorAsync(shell, unknown, effort, policy);
        Assert.True(agent.IsValid, agent.Validation);
        Assert.Contains("Fallback 1: Unknown provider 'nope'.", agent.Validation);
        Assert.Contains("Fallback 2: Effort 'ultra' is not supported", agent.Validation);
        Assert.Contains("Fallback 3: Mock codex cannot enforce: Network=Deny", agent.Validation);

        agent.Name = "Chain renamed";
        await settings.SaveAgentCommand.ExecuteAsync(null);
        var saved = (await shell.S.Agents.GetAgentAsync("agent_fb"))!;
        Assert.Equal("Chain renamed", saved.Name);
        Assert.Equal([unknown, effort, policy], saved.Fallbacks);
    });

    [Fact]
    public Task Agent_editor_renders_the_fallback_rows_without_changing_them() => ui.Run(async () =>
    {
        await using var shell = await StartAsync(show: false);
        AgentFallback a = new("codex", "", "high"), b = new("nope", "some-model", "low");
        var (settings, agent) = await OpenAgentEditorAsync(shell, a, b);
        agent.RoleType = AgentRoleType.Coordinator;
        agent.IsDirty = false;
        var window = new SettingsWindow { DataContext = settings };
        window.Show();
        window.GetVisualDescendants().OfType<TabControl>().First().SelectedIndex = 1;
        Dispatcher.UIThread.RunJobs();
        var texts = window.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text).ToList();
        Assert.Contains("Used for worker tasks when a provider is at its usage limit or unreachable.", texts);
        Assert.Contains("Fallbacks currently apply to worker tasks only.", texts);
        Assert.Equal(2, window.GetVisualDescendants().OfType<Button>().Count(x => x.Content as string == "✕"));
        Assert.Equal([a, b], agent.ToDefinition().Fallbacks);
        Assert.False(agent.IsDirty);

        // reordering through the rendered button keeps every row's values
        var down = window.GetVisualDescendants().OfType<Button>().First(x => x.Content as string == "↓");
        down.Command!.Execute(down.CommandParameter);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal([b, a], agent.ToDefinition().Fallbacks);
        window.GetVisualDescendants().OfType<Button>().First(x => x.Content as string == "✕").BringIntoView();
        HeadlessFixture.Shot(window, "settings-fallbacks");
        window.Close();
    });

    /// <summary>A project with a coordinator session (claude) and a worker agent on codex with the extra provider mockw2 as fallback.</summary>
    private static async Task<Func<string, Task<TaskItemViewModel>>> StartFallbackTeamAsync(Shell shell, bool fallback = true)
    {
        var dev = (await shell.S.Agents.ListAgentsAsync()).First(a => a.ProviderId == "codex" && a.RoleType == AgentRoleType.Worker);
        await shell.S.Agents.UpsertAgentAsync(dev with { Model = "", Effort = "", Fallbacks = fallback ? [new("mockw2")] : [] });
        await shell.Vm.OnRolesChangedAsync();
        var project = (await shell.Vm.AddProjectDirectoryAsync(TestHost.NewDir("ui-provider")))!;
        await HeadlessFixture.Until(() => shell.Vm.SelectedProject?.Id == project.Id && shell.Vm.TeamAgents.Count == 9, what: "project selection");
        var titles = new ConcurrentQueue<string>();
        shell.Claude.Handler = Coordinator;
        await shell.Vm.NewCoordinatorSessionCommand.ExecuteAsync(null);
        await HeadlessFixture.Until(() => shell.Vm.SelectedChat is { IsLoaded: true }, what: "chat tab");
        var chat = shell.Vm.SelectedChat!;

        return async title =>
        {
            titles.Enqueue(title);
            chat.Input = "go";
            chat.SendCommand.Execute(null);
            await HeadlessFixture.Until(() => shell.Vm.Tasks.Items.Any(i => i.Title == title && i.IsDone), what: "completion of " + title);
            return shell.Vm.Tasks.Items.First(i => i.Title == title);
        };

        async IAsyncEnumerable<AgentEvent> Coordinator(MockSession s, string prompt, [EnumeratorCancellation] CancellationToken ct)
        {
            if (titles.TryDequeue(out var title)) await s.CallToolAsync("delegate_task", T(dev.Id, title, "read"), ct);
            yield return new MessageCompleted("m", "ok");
            yield return new TurnCompleted(TurnOutcome.Completed, "ok", null);
        }
    }

    private static void Block(Shell shell, string providerId, bool reached, DateTimeOffset? until = null) =>
        shell.Sp.GetRequiredService<ProviderLimitTracker>().Report(providerId, new UsageLimitStatus("t", reached, until, ""));

    [Fact]
    public Task Task_row_names_the_provider_when_it_is_not_the_primary() => ui.Run(async () =>
    {
        await using var shell = await StartAsync(show: false, new MockProvider("mockw2"));
        var run = await StartFallbackTeamAsync(shell);
        var onPrimary = await run("A");
        Assert.DoesNotContain(" on ", onPrimary.Meta);

        Block(shell, "codex", true, DateTimeOffset.UtcNow.AddHours(1));
        var onFallback = await run("B");
        Assert.EndsWith(" · on mockw2", onFallback.Meta);

        // the same after the list is loaded from the store
        await shell.Vm.Tasks.LoadAsync(shell.Vm.SelectedProject!.Id);
        await HeadlessFixture.Until(() => shell.Vm.Tasks.Items.Count == 2 && !shell.Vm.Tasks.Items.Contains(onFallback), what: "reload");
        Assert.EndsWith(" · on mockw2", shell.Vm.Tasks.Items.First(i => i.Title == "B").Meta);
        Assert.DoesNotContain(" on ", shell.Vm.Tasks.Items.First(i => i.Title == "A").Meta);
    });

    [Fact]
    public Task Saving_a_fallback_starts_a_task_that_waits_for_its_provider() => ui.Run(async () =>
    {
        await using var shell = await StartAsync(show: false, new MockProvider("mockw2"));
        var run = await StartFallbackTeamAsync(shell, fallback: false);
        Block(shell, "codex", true, DateTimeOffset.UtcNow.AddHours(1));
        var finished = run("A");
        var scheduler = shell.Sp.GetRequiredService<AgentWorkspace.Orchestration.TaskScheduler>();
        await HeadlessFixture.Until(() => shell.Vm.Tasks.Items.Any(i => i.Title == "A" && scheduler.WaitReason(i.Id) != null) && !shell.Vm.SelectedChat!.IsBusy, what: "waiting task");
        var taskId = shell.Vm.Tasks.Items.First(i => i.Title == "A").Id;
        var dev = (await shell.Sp.GetRequiredService<ITaskStore>().GetTaskAsync(taskId))!.AgentId;

        using var settings = new SettingsViewModel(shell.S, shell.Vm);
        await settings.LoadAsync();
        await HeadlessFixture.Until(() => settings.Agents.Any(a => a.Id == dev) && settings.Providers.All(p => p.Models.Count > 0), what: "settings load");
        var agent = settings.SelectedAgent = settings.Agents.First(a => a.Id == dev);
        agent.AddFallbackCommand.Execute(null);
        agent.Fallbacks[0].ProviderId = "mockw2";
        await settings.SaveAgentCommand.ExecuteAsync(null);

        Assert.EndsWith(" · on mockw2", (await finished).Meta);
    });

    [Fact]
    public Task Attempt_history_marks_limit_cut_attempts_and_shows_their_provider() => ui.Run(async () =>
    {
        await using var shell = await StartAsync(show: false, new MockProvider("mockw2"));
        shell.Codex.Handler = (_, _, _) => CutByLimit();
        var run = await StartFallbackTeamAsync(shell);
        var item = await run("A");
        shell.Vm.ShowTask(item.Id);
        await HeadlessFixture.Until(() => shell.Vm.Tasks.HasSelection && shell.Vm.Tasks.Detail.Contains("#2"), what: "task detail");
        var lines = shell.Vm.Tasks.Detail.ReplaceLineEndings("\n").Split('\n');
        var cut = Assert.Single(lines, l => l.StartsWith("- #1 "));
        Assert.StartsWith("- #1 cut off by usage limit · codex · mock-default · started ", cut);
        Assert.Contains(" · usage limit reached on codex", cut);
        Assert.StartsWith("- #2 Completed · mockw2 · mock-default · started ", Assert.Single(lines, l => l.StartsWith("- #2 ")));

        static async IAsyncEnumerable<AgentEvent> CutByLimit()
        {
            await Task.Yield();
            yield return new ProviderError(ProviderErrorKind.UsageLimit, "limit");
            yield return new TurnCompleted(TurnOutcome.Failed, "", "limit");
        }
    });

    [Fact]
    public Task Attempt_history_still_names_an_unreachable_provider_after_its_block_ended() => ui.Run(async () =>
    {
        await using var shell = await StartAsync(show: false, new MockProvider("mockw2"));
        shell.Codex.Handler = (_, _, _) => CutByUnreachableProvider();
        var run = await StartFallbackTeamAsync(shell);
        var item = await run("A");
        shell.Sp.GetRequiredService<ProviderLimitTracker>().ReportReachable("codex");
        shell.Vm.ShowTask(item.Id);
        await HeadlessFixture.Until(() => shell.Vm.Tasks.HasSelection && shell.Vm.Tasks.Detail.Contains("#2"), what: "task detail");
        Assert.Contains("- #1 cut off: provider unreachable · codex · mock-default · started ", shell.Vm.Tasks.Detail);

        static async IAsyncEnumerable<AgentEvent> CutByUnreachableProvider()
        {
            await Task.Yield();
            yield return new ProviderError(ProviderErrorKind.Unreachable, "ECONNREFUSED");
            yield return new TurnCompleted(TurnOutcome.Failed, "", "ECONNREFUSED");
        }
    });

    [Fact]
    public Task Provider_info_shows_an_unreachable_provider() => ui.Run(async () =>
    {
        await using var shell = await StartAsync(show: false);
        using var settings = new SettingsViewModel(shell.S, shell.Vm);
        var codex = settings.Providers.First(p => p.Provider.Id == "codex");
        var limits = shell.Sp.GetRequiredService<ProviderLimitTracker>();
        limits.ReportUnreachable("codex");
        await HeadlessFixture.Until(() => codex.LimitText.Length > 0, what: "unreachable text");
        Assert.Matches(@"^Unreachable until (\w{3} )?\d\d:\d\d$", codex.LimitText);
        limits.ReportReachable("codex");
        await HeadlessFixture.Until(() => codex.LimitText == "", what: "cleared text");
    });

    [Fact]
    public Task Provider_info_shows_and_clears_the_limit_text() => ui.Run(async () =>
    {
        await using var shell = await StartAsync(show: false);
        Block(shell, "claude", true, DateTimeOffset.UtcNow.AddHours(1));
        using var settings = new SettingsViewModel(shell.S, shell.Vm);
        ProviderInfoViewModel claude = settings.Providers.First(p => p.Provider.Id == "claude"), codex = settings.Providers.First(p => p.Provider.Id == "codex");
        Assert.StartsWith("At usage limit until ", claude.LimitText);       // already blocked when the settings open
        Assert.Equal("", codex.LimitText);

        Block(shell, "codex", true, DateTimeOffset.UtcNow.AddHours(1));
        await HeadlessFixture.Until(() => codex.LimitText.StartsWith("At usage limit until "), what: "limit text");
        var window = new SettingsWindow { DataContext = settings };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), t => t.IsEffectivelyVisible && t.Text == codex.LimitText);

        Block(shell, "codex", false);
        await HeadlessFixture.Until(() => codex.LimitText == "", what: "cleared limit text");
        window.Close();

        settings.Dispose();
        Block(shell, "codex", true, DateTimeOffset.UtcNow.AddHours(1));
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("", codex.LimitText);
    });

    [Fact]
    public Task Provider_limit_text_includes_the_day_for_a_later_day() => ui.Run(async () =>
    {
        await using var shell = await StartAsync(show: false);
        using var settings = new SettingsViewModel(shell.S, shell.Vm);
        var codex = settings.Providers.First(p => p.Provider.Id == "codex");
        var until = DateTimeOffset.UtcNow.AddDays(3);
        Block(shell, "codex", true, until);
        await HeadlessFixture.Until(() => codex.LimitText.Length > 0, what: "limit text");
        Assert.Equal("At usage limit until " + until.ToLocalTime().ToString("ddd HH:mm", CultureInfo.InvariantCulture), codex.LimitText);
    });

    [Fact]
    public Task Changing_to_a_provider_without_a_model_list_keeps_model_and_effort() => ui.Run(async () =>
    {
        await using var shell = await StartAsync(show: false);
        shell.Codex.Models.Clear();
        var (_, agent) = await OpenAgentEditorAsync(shell, new AgentFallback("claude", "mock-default", "max"));
        var row = agent.Fallbacks[0];
        row.ProviderId = "codex";
        Assert.Equal(new AgentFallback("codex", "mock-default", "max"), row.ToFallback());
    });

    // ---------------------------------------------------------------- custom endpoints

    private sealed class FakeProtector(bool supported = true) : ISecretProtector
    {
        public bool IsSupported => supported;
        public string Protect(string plain) => "enc:" + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(plain));
        public string? Unprotect(string stored) => System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(stored[4..]));
    }

    /// <summary>The OpenCode path names no executable, so that no test starts a real OpenCode.</summary>
    [Fact]
    public Task Settings_edit_scheduling_reset_built_in_agents_and_keep_the_shared_prompt_apart() => ui.Run(async () =>
    {
        await using var shell = await StartAsync(show: false, new MockProvider("opencode"));
        var dialogs = new YesDialogs(); shell.S.Dialogs = dialogs;
        var agents = shell.S.Agents;
        var settings = new SettingsViewModel(shell.S, shell.Vm);
        var window = new SettingsWindow { DataContext = settings };
        window.Show();
        await settings.LoadAsync();
        await HeadlessFixture.Until(() => settings.Agents.Count == 9 && settings.Providers.Count == 3 && settings.SharedPrompt.Length > 0 && !settings.IsLoadingProviders, what: "settings load");

        // Priority, execution and availability belong to the agent and survive a save.
        var auditor = settings.Agents.Single(a => a.Id == "agent_local_code_auditor");
        Assert.Equal((AgentPriority.Low, true, true, true), (auditor.Priority, auditor.Background, auditor.Enabled, auditor.IsBuiltIn));
        settings.SelectedAgent = auditor;
        auditor.Priority = AgentPriority.High; auditor.Background = false; auditor.Enabled = false; auditor.Prompt = "mine";
        Assert.True(auditor.IsDirty);
        Assert.Contains("(disabled)", auditor.Display);
        await settings.SaveAgentCommand.ExecuteAsync(null);
        var stored = (await agents.GetAgentAsync(auditor.Id))!;
        Assert.Equal((AgentPriority.High, false, false, "mine"), (stored.Priority, stored.Background, stored.Enabled, stored.Prompt));

        // Only a built-in agent can be reset, and only after the question.
        await HeadlessFixture.Until(() => settings.SelectedAgent?.Id == auditor.Id, what: "selection after save");
        await settings.ResetAgentCommand.ExecuteAsync(null);
        Assert.Equal(["Reset agent"], dialogs.Asked);
        var template = DefaultTeams.Find(auditor.Id)!;
        stored = (await agents.GetAgentAsync(auditor.Id))!;
        Assert.Equal((template.Priority, template.Background, template.Enabled, template.Prompt), (stored.Priority, stored.Background, stored.Enabled, stored.Prompt));
        await HeadlessFixture.Until(() => settings.SelectedAgent is { Id: "agent_local_code_auditor", Enabled: true, Background: true }, what: "reset agent shown");
        settings.NewAgentCommand.Execute(null);
        Assert.False(settings.SelectedAgent!.IsBuiltIn);
        await settings.ResetAgentCommand.ExecuteAsync(null);
        Assert.Single(dialogs.Asked);

        // A copy of a team shares the agents.
        settings.SelectedTeam = settings.Teams.Single();
        await settings.DuplicateTeamCommand.ExecuteAsync(null);
        Assert.Equal("Static Recompilation Team (copy)", settings.SelectedTeam!.Name);
        await settings.SaveTeamCommand.ExecuteAsync(null);
        var teams = await agents.ListTeamsAsync();
        Assert.Equal(2, teams.Count);
        var copy = teams.Single(t => t.Id != DefaultTeams.RecompTeamId);
        Assert.Equal((9, "agent_recomp_coordinator"), (copy.MemberAgentIds.Count, copy.CoordinatorAgentId));

        // Reset of everything: the copy and the user's own agent are gone, the nine and their team are back.
        await agents.UpsertAgentAsync(new AgentDefinition { Id = "agent_mine", Name = "Mine", ProviderId = "claude", Prompt = "x" });
        await agents.DeleteAgentAsync("agent_local_maintenance");
        await settings.ResetAllAgentsCommand.ExecuteAsync(null);
        Assert.Equal("Reset all agents", dialogs.Asked[^1]);
        Assert.Equal(DefaultTeams.RecompTeamId, Assert.Single(await agents.ListTeamsAsync()).Id);
        Assert.Equal(DefaultTeams.RecompAgents.Select(a => a.Id).Order(), (await agents.ListAgentsAsync()).Select(a => a.Id).Order());
        await HeadlessFixture.Until(() => settings.Agents.Count == 9 && settings.Teams.Count == 1, what: "lists after reset");

        // The shared prompt is one stored value, not part of any agent.
        Assert.Equal(DefaultTeams.SharedPrompt, settings.SharedPrompt);
        settings.SharedPrompt = "Rule one.";
        await settings.SaveSharedPromptCommand.ExecuteAsync(null);
        Assert.Equal("Rule one.", await DefaultTeams.GetSharedPromptAsync(shell.S.SettingsStore));
        settings.ResetSharedPromptCommand.Execute(null);
        Assert.Equal(DefaultTeams.SharedPrompt, settings.SharedPrompt);
        Assert.Equal("Rule one.", await DefaultTeams.GetSharedPromptAsync(shell.S.SettingsStore)); // shown, not yet saved

        // A provider is one inference resource: OpenCode runs one task at a time unless the user says otherwise.
        var options = shell.Sp.GetRequiredService<OrchestrationOptions>();
        Assert.Equal((1, 3, true), (options.ProviderLimit("opencode"), options.ProviderLimit("claude"), options.RequireIndependentReview));
        var openCode = settings.Providers.Single(p => p.Provider.Id == "opencode");
        Assert.Equal((1, 3), (openCode.DefaultConcurrency, settings.Providers.Single(p => p.Provider.Id == "claude").DefaultConcurrency));
        Assert.Null(openCode.Concurrency);
        openCode.Concurrency = 2; settings.Providers.Single(p => p.Provider.Id == "claude").Concurrency = 1;
        settings.RequireIndependentReview = false;
        HeadlessFixture.Shot(window, "settings-provider-limit");
        await settings.SaveSettingsCommand.ExecuteAsync(null);
        Assert.Equal((2, 1, 3, false), (options.ProviderLimit("opencode"), options.ProviderLimit("claude"), options.ProviderLimit("codex"), options.RequireIndependentReview));
        using var reopened = await OpenSettingsAsync(shell);
        Assert.Equal(2, reopened.Providers.Single(p => p.Provider.Id == "opencode").Concurrency);
        Assert.Null(reopened.Providers.Single(p => p.Provider.Id == "codex").Concurrency);
        window.Close();
        settings.Dispose();
    });

    private static async Task<SettingsViewModel> OpenSettingsAsync(Shell shell)
    {
        var settings = new SettingsViewModel(shell.S, shell.Vm);
        await settings.LoadAsync();
        await HeadlessFixture.Until(() => settings.Agents.Count > 0 && !settings.IsLoadingProviders, what: "settings load");
        settings.OpenCodePath = "no-such-opencode";
        return settings;
    }

    private static CustomEndpointRow AddEndpoint(SettingsViewModel settings, string name = "Magnitude", string url = "http://127.0.0.1:1/v1", string key = "sekret-123")
    {
        settings.AddEndpointCommand.Execute(null);
        var row = settings.Endpoints[^1];
        row.Name = name; row.BaseUrl = url; row.NewApiKey = key;
        return row;
    }

    [Fact]
    public Task Endpoint_added_in_settings_becomes_a_provider() => ui.Run(async () =>
    {
        await using var shell = await StartAsync(show: false);
        using var settings = await OpenSettingsAsync(shell);
        var row = AddEndpoint(settings);
        row.ModelsText = "model-a, model-b\nmodel-c";
        Assert.Equal("will be replaced on save", row.KeyState);
        await settings.SaveSettingsCommand.ExecuteAsync(null);

        var stored = Assert.Single(shell.S.Settings.Current.CustomEndpoints);
        Assert.Equal("custom_magnitude", stored.Id);
        Assert.Equal(["model-a", "model-b", "model-c"], stored.Models);
        Assert.NotEmpty(stored.ProtectedApiKey); Assert.NotEqual("sekret-123", stored.ProtectedApiKey);
        Assert.Equal("no-such-opencode", shell.S.Settings.Current.OpenCodePath);
        Assert.Contains("custom_magnitude", settings.ProviderIds);
        var card = Assert.Single(settings.Providers, p => p.Name == "Magnitude");
        await HeadlessFixture.Until(() => card.Status.Contains("no-such-opencode"), what: "status of the new provider");
        Assert.True(row.HasStoredKey); Assert.Equal("", row.NewApiKey); Assert.Equal("stored", row.KeyState); Assert.Equal("custom_magnitude", row.Id);
        // the main window follows the registry
        await HeadlessFixture.Until(() => shell.Vm.ProviderStatus.Contains("Magnitude"), what: "provider status in the main window");
    });

    [Fact]
    public Task Saving_without_a_new_key_keeps_the_stored_one() => ui.Run(async () =>
    {
        await using var shell = await StartAsync(show: false);
        using (var first = await OpenSettingsAsync(shell)) { AddEndpoint(first); await first.SaveSettingsCommand.ExecuteAsync(null); }
        var before = shell.S.Settings.Current.CustomEndpoints[0];

        using var settings = await OpenSettingsAsync(shell);
        var row = Assert.Single(settings.Endpoints);
        Assert.Equal(("Magnitude", "http://127.0.0.1:1/v1", "", true), (row.Name, row.BaseUrl, row.NewApiKey, row.HasStoredKey));
        row.Name = "Renamed";
        await settings.SaveSettingsCommand.ExecuteAsync(null);
        var after = Assert.Single(shell.S.Settings.Current.CustomEndpoints);
        Assert.Equal(("custom_magnitude", "Renamed", before.ProtectedApiKey), (after.Id, after.Name, after.ProtectedApiKey));
        Assert.Single(settings.Providers, p => p.Name == "Renamed");
        Assert.DoesNotContain(settings.Providers, p => p.Name == "Magnitude");

        row.NewApiKey = "another-key";
        await settings.SaveSettingsCommand.ExecuteAsync(null);
        Assert.NotEqual(before.ProtectedApiKey, shell.S.Settings.Current.CustomEndpoints[0].ProtectedApiKey);
    });

    [Fact]
    public Task Invalid_url_blocks_saving_and_marks_the_row() => ui.Run(async () =>
    {
        await using var shell = await StartAsync(show: false);
        using var settings = await OpenSettingsAsync(shell);
        var row = AddEndpoint(settings, url: "127.0.0.1:1/v1");
        await Refused(SettingsService.BaseUrlProblem("127.0.0.1:1/v1")!);
        row.BaseUrl = "http://127.0.0.1:1/v1"; row.Name = " ";
        await Refused("A name is required.");
        row.Name = "Magnitude"; row.NewApiKey = "short";
        await Refused("API key too short (minimum 8 characters).");
        row.NewApiKey = "";
        await settings.SaveSettingsCommand.ExecuteAsync(null);
        Assert.Equal("", row.Problem);
        Assert.Equal("", Assert.Single(shell.S.Settings.Current.CustomEndpoints).ProtectedApiKey);
        Assert.Equal("not set", row.KeyState);

        async Task Refused(string problem)
        {
            settings.Message = "";
            await settings.SaveSettingsCommand.ExecuteAsync(null);
            Assert.Equal(problem, row.Problem);
            Assert.Contains(problem, settings.Message);
            Assert.Empty(shell.S.Settings.Current.CustomEndpoints);
            Assert.Equal("opencode", shell.S.Settings.Current.OpenCodePath);
        }
    });

    [Fact]
    public Task Key_is_refused_where_it_cannot_be_encrypted() => ui.Run(async () =>
    {
        await using var shell = await StartAsync(show: false, s => s.AddSingleton<ISecretProtector>(new FakeProtector(supported: false)));
        using var settings = await OpenSettingsAsync(shell);
        AddEndpoint(settings);
        await settings.SaveSettingsCommand.ExecuteAsync(null);
        Assert.Equal("API keys can only be stored on Windows.", settings.Message);
        Assert.Empty(shell.S.Settings.Current.CustomEndpoints);

        var (enabled, explained) = RenderKeyBox(settings);
        Assert.False(enabled);
        Assert.True(explained);
    });

    [Fact]
    public Task Key_box_is_enabled_where_keys_can_be_encrypted() => ui.Run(async () =>
    {
        await using var shell = await StartAsync(show: false);
        using var settings = await OpenSettingsAsync(shell);
        AddEndpoint(settings);
        var (enabled, explained) = RenderKeyBox(settings);
        Assert.True(enabled);
        Assert.False(explained);
    });

    /// <summary>Whether the key box of the only endpoint is enabled in a rendered window, and whether the explanation for a disabled box is visible in the card.</summary>
    private static (bool Enabled, bool Explained) RenderKeyBox(SettingsViewModel settings)
    {
        var window = new SettingsWindow { DataContext = settings };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        var enabled = Assert.Single(window.GetVisualDescendants().OfType<TextBox>(), b => b.PasswordChar != default).IsEffectivelyEnabled;
        var explained = window.GetVisualDescendants().OfType<TextBlock>().Any(t => t is not SelectableTextBlock && t.IsEffectivelyVisible && t.Text == "API keys can only be stored on Windows.");
        HeadlessFixture.Shot(window, "settings-key-" + (enabled ? "enabled" : "disabled"));
        window.Close();
        return (enabled, explained);
    }

    [Fact]
    public Task Replacing_an_endpoint_by_one_of_the_same_name_keeps_the_provider_list_exact() => ui.Run(async () =>
    {
        await using var shell = await StartAsync(show: false);
        var (settings, agent) = await OpenAgentEditorAsync(shell, new AgentFallback("codex"));
        settings.OpenCodePath = "no-such-opencode";
        AddEndpoint(settings, "A"); AddEndpoint(settings, "B");
        await settings.SaveSettingsCommand.ExecuteAsync(null);
        var window = new SettingsWindow { DataContext = settings };
        window.Show();
        window.GetVisualDescendants().OfType<TabControl>().First().SelectedIndex = 1;
        Dispatcher.UIThread.RunJobs();
        agent.ProviderId = "custom_b"; agent.Fallbacks[0].ProviderId = "custom_a";
        agent.IsDirty = false;
        Dispatcher.UIThread.RunJobs();

        await settings.RemoveEndpointCommand.ExecuteAsync(settings.Endpoints[0]);
        AddEndpoint(settings, "A");
        await settings.SaveSettingsCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(["claude", "codex", "custom_b", "custom_a"], shell.S.Providers.All.Select(p => p.Id));
        Assert.Equal(shell.S.Providers.All.Select(p => p.Id), settings.ProviderIds);
        Assert.Equal(shell.S.Providers.All, settings.Providers.Select(p => p.Provider));
        Assert.Equal(("custom_b", "custom_a"), (agent.ProviderId, agent.Fallbacks[0].ProviderId));
        var selected = window.GetVisualDescendants().OfType<ComboBox>().Where(c => c.IsEffectivelyVisible).Select(c => c.SelectedItem as string).ToList();
        Assert.Contains("custom_b", selected); Assert.Contains("custom_a", selected);
        Assert.False(agent.IsDirty);
        window.Close();
    });

    /// <summary>An OpenCode whose session offers the given models, whatever the config says. Keeps the config each process was started with.</summary>
    private sealed class FakeOpenCode(params string[] models)
    {
        public List<string> Configs { get; } = [];

        public ILineTransport Start(ProcessHostOptions o)
        {
            Configs.Add(File.ReadAllText(o.Environment["OPENCODE_CONFIG"]!));
            return new FakeTransport
            {
                OnWrite = (line, t) =>
                {
                    var m = JsonNode.Parse(line)!;
                    if (m["id"] == null) return;
                    var options = new JsonArray([.. models.Select(v => new JsonObject { ["value"] = v, ["name"] = v })]);
                    var result = m["method"]!.GetValue<string>() == "session/new"
                        ? new JsonObject { ["sessionId"] = "ses_1", ["configOptions"] = new JsonArray(new JsonObject { ["id"] = "model", ["type"] = "select", ["currentValue"] = models.FirstOrDefault() ?? "", ["options"] = options }) }
                        : new JsonObject { ["agentInfo"] = new JsonObject { ["version"] = "2.6.7" } };
                    t.Out(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = m["id"]!.DeepClone(), ["result"] = result }.ToJsonString());
                },
            };
        }
    }

    [Theory]
    [InlineData(true, "typed-1, typed-2", "2 models", false)]
    [InlineData(false, "", "No models from http://127.0.0.1:1/v1. Check the URL and the API key.", true)]
    [InlineData(false, "typed-1, typed-2, typed-3", "Server did not list models: No models from http://127.0.0.1:1/v1. Check the URL and the API key. The 3 typed models are used unverified.", true)]
    public Task Test_asks_the_server_and_not_the_typed_models(bool listed, string typed, string result, bool failed) => ui.Run(async () =>
    {
        var openCode = listed ? new FakeOpenCode("custom_magnitude/a", "custom_magnitude/b", "ollama/c") : new FakeOpenCode("ollama/c");
        await using var shell = await StartAsync(show: false, s => s.AddSingleton<LineTransportFactory>(openCode.Start));
        using var settings = await OpenSettingsAsync(shell);
        settings.OpenCodePath = "dotnet";                                  // on every PATH; only its --version is really run
        var row = AddEndpoint(settings);
        row.ModelsText = typed;
        await settings.TestEndpointCommand.ExecuteAsync(row);

        Assert.Equal((result, failed), (row.TestResult, row.TestFailed));
        var endpoint = JsonNode.Parse(Assert.Single(openCode.Configs))!["providers"]!["custom_magnitude"]!.AsObject();
        Assert.Equal("http://127.0.0.1:1/v1", endpoint["settings"]!["baseURL"]!.GetValue<string>());
        Assert.False(endpoint.ContainsKey("models"));
        Assert.Equal(typed, row.ModelsText);

        var window = new SettingsWindow { DataContext = settings };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        var shown = Assert.Single(window.GetVisualDescendants().OfType<SelectableTextBlock>(), t => t.Text == result);
        Assert.Equal(failed, shown.Classes.Contains("error"));
        var problemColor = window.GetVisualDescendants().OfType<TextBlock>().First(t => t is not SelectableTextBlock && t.Classes.Contains("error")).Foreground;
        Assert.Equal(failed, Equals(problemColor, shown.Foreground));
        window.Close();
    });

    [Theory]
    [InlineData("crash", "OpenCode exited")]
    [InlineData("old", "OpenCode reports version '2.6.6'")]
    [InlineData("config", "Could not write the OpenCode configuration")]
    [InlineData("version", "opencode --version failed")]
    public Task Test_reports_a_failure_of_opencode_itself_although_models_are_typed(string failure, string reason) => ui.Run(async () =>
    {
        Assert.SkipWhen(failure == "version" && !OperatingSystem.IsWindows(), "Uses a batch file as the OpenCode executable.");
        ILineTransport Start(ProcessHostOptions _)
        {
            return new FakeTransport
            {
                OnWrite = (line, t) =>
                {
                    if (failure == "crash") t.Exit(1);
                    else t.Out("""{"jsonrpc":"2.0","id":ID,"result":{"agentInfo":{"version":"2.6.6"}}}""".Replace("ID", JsonNode.Parse(line)!["id"]!.ToJsonString()));
                },
            };
        }
        await using var shell = await StartAsync(show: false, s => s.AddSingleton<LineTransportFactory>(Start));
        using var settings = await OpenSettingsAsync(shell);
        settings.OpenCodePath = "dotnet";
        var options = shell.Sp.GetRequiredService<OpenCodeProviderOptions>();
        var directory = TestHost.NewDir("opencode-failure");
        if (failure == "config") { options.ConfigDirectory = Path.Combine(directory, "file"); await File.WriteAllTextAsync(options.ConfigDirectory, "a file where the directory belongs"); }
        if (failure == "version") { settings.OpenCodePath = Path.Combine(directory, "opencode.cmd"); await File.WriteAllTextAsync(settings.OpenCodePath, "@exit /b 1\r\n"); }
        var row = AddEndpoint(settings);
        row.ModelsText = "typed-1, typed-2";
        await settings.TestEndpointCommand.ExecuteAsync(row);

        Assert.StartsWith(reason, row.TestResult);
        Assert.DoesNotContain("Server did not list models", row.TestResult);
        Assert.True(row.TestFailed);
    });

    [Fact]
    public Task Test_uses_the_entered_opencode_path() => ui.Run(async () =>
    {
        await using var shell = await StartAsync(show: false);
        using var settings = await OpenSettingsAsync(shell);
        var row = AddEndpoint(settings);
        row.ModelsText = "typed";
        await settings.SaveSettingsCommand.ExecuteAsync(null);

        settings.OpenCodePath = "entered-opencode";
        await settings.TestEndpointCommand.ExecuteAsync(row);
        Assert.Equal("Executable not found: entered-opencode", row.TestResult); // the server was not asked, so nothing is said about it
        Assert.True(row.TestFailed);
        settings.OpenCodePath = " ";
        Assert.Equal("", row.TestResult);
        await settings.TestEndpointCommand.ExecuteAsync(row);
        Assert.Equal("Executable not found: no-such-opencode", row.TestResult);
        Assert.Equal("no-such-opencode", shell.S.Settings.Current.OpenCodePath);
    });

    [Fact]
    public Task Provider_card_of_a_custom_endpoint_has_no_login_line() => ui.Run(async () =>
    {
        MockProvider box = new("custom_box");
        await using var shell = await StartAsync(show: false, box);
        using var settings = await OpenSettingsAsync(shell);
        var card = settings.Providers.First(p => p.Provider.Id == "custom_box");
        Assert.Equal("mock\nVersion: 1.0", card.Status);
        Assert.True(card.IsOk);
        Assert.Contains("Login: ", settings.Providers.First(p => p.Provider.Id == "codex").Status);

        foreach (bool? authenticated in new bool?[] { false, null })
        {
            box.Status = new(true, "x", "1.0", authenticated, null, "No models from http://box/v1.");
            await settings.RefreshProvidersAsync();
            await HeadlessFixture.Until(() => !settings.IsLoadingProviders, what: "refresh");
            Assert.Equal("x\nVersion: 1.0\nNot available — No models from http://box/v1.", card.Status);
            Assert.False(card.IsOk);
        }
    });

    [Fact]
    public Task Built_in_opencode_that_cannot_be_used_shows_the_reason() => ui.Run(async () =>
    {
        const string Reason = "OpenCode reports version '2.6.6'.";
        MockProvider openCode = new("opencode") { Status = new(true, "x", "2.6.6", null, null, Reason) };
        await using var shell = await StartAsync(show: false, openCode);
        using var settings = await OpenSettingsAsync(shell);
        var card = settings.Providers.First(p => p.Provider.Id == "opencode");
        Assert.Equal("x\nVersion: 2.6.6\nNot available — " + Reason, card.Status);
        Assert.False(card.IsOk);

        await shell.S.Agents.UpsertAgentAsync(new AgentDefinition { Id = "agent_oc", Name = "Uses it", ProviderId = "opencode" });
        await shell.Vm.RefreshProvidersAsync();
        await HeadlessFixture.Until(() => shell.S.Notifications.Center.Any(n => n.Source == "opencode" && n.Detail == Reason), what: "warning");
        Assert.Contains("Mock opencode: not available", shell.Vm.ProviderStatus);

        // Without a problem the card is that of a provider with a login, as before.
        openCode.Status = new(true, "x", "2.6.7", true, "3 models", null);
        await settings.RefreshProvidersAsync();
        await HeadlessFixture.Until(() => !settings.IsLoadingProviders, what: "refresh");
        Assert.Equal("x\nVersion: 2.6.7\nLogin: 3 models", card.Status);
        Assert.True(card.IsOk);
    });

    [Fact]
    public Task Removing_a_used_endpoint_names_the_agents_first() => ui.Run(async () =>
    {
        await using var shell = await StartAsync(show: false);
        using var settings = await OpenSettingsAsync(shell);
        AddEndpoint(settings); AddEndpoint(settings, "Unused");
        await settings.SaveSettingsCommand.ExecuteAsync(null);
        await shell.S.Agents.UpsertAgentAsync(new AgentDefinition { Id = "agent_1", Name = "Primary user", ProviderId = "custom_magnitude" });
        await shell.S.Agents.UpsertAgentAsync(new AgentDefinition { Id = "agent_2", Name = "Fallback user", ProviderId = "claude", Fallbacks = [new("custom_magnitude")] });

        await settings.RemoveEndpointCommand.ExecuteAsync(settings.Endpoints[1]);
        var row = Assert.Single(settings.Endpoints);
        await settings.RemoveEndpointCommand.ExecuteAsync(row);
        Assert.Single(settings.Endpoints);
        Assert.StartsWith("Still used by: ", settings.Message);
        Assert.Contains("Primary user", settings.Message); Assert.Contains("Fallback user", settings.Message);
        Assert.EndsWith(". They will have no provider until you change them.", settings.Message);
        await settings.RemoveEndpointCommand.ExecuteAsync(row);
        Assert.Empty(settings.Endpoints);

        await settings.SaveSettingsCommand.ExecuteAsync(null);
        Assert.Empty(shell.S.Settings.Current.CustomEndpoints);
        Assert.Equal(["claude", "codex"], settings.ProviderIds);
    });

    [Fact]
    public Task Testing_an_endpoint_saves_nothing_and_leaves_no_key_behind() => ui.Run(async () =>
    {
        await using var shell = await StartAsync(show: false);
        using var settings = await OpenSettingsAsync(shell);
        var row = AddEndpoint(settings);
        await settings.SaveSettingsCommand.ExecuteAsync(null);
        var saved = shell.S.Settings.Current;

        row.BaseUrl = "http://127.0.0.1:2/v1";
        await settings.TestEndpointCommand.ExecuteAsync(row);
        Assert.Contains("no-such-opencode", row.TestResult);
        Assert.Same(saved, shell.S.Settings.Current);
        Assert.Equal("http://127.0.0.1:1/v1", saved.CustomEndpoints[0].BaseUrl);
        Assert.All(typeof(CustomEndpointRow).GetProperties(), p => Assert.DoesNotContain("sekret-123", p.GetValue(row)?.ToString() ?? ""));
        Assert.Equal(3, settings.Providers.Count);

        row.BaseUrl = "nonsense";
        Assert.Equal("", row.TestResult);                                  // a result never describes other input
        await settings.TestEndpointCommand.ExecuteAsync(row);
        Assert.Equal(SettingsService.BaseUrlProblem("nonsense"), row.TestResult);
    });

    [Fact]
    public Task Endpoint_editor_renders_and_a_registry_change_keeps_the_selected_provider() => ui.Run(async () =>
    {
        await using var shell = await StartAsync(show: false);
        var (settings, agent) = await OpenAgentEditorAsync(shell, new AgentFallback("codex"));
        settings.OpenCodePath = "no-such-opencode";
        var row = AddEndpoint(settings);
        var window = new SettingsWindow { DataContext = settings };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        var keyBox = Assert.Single(window.GetVisualDescendants().OfType<TextBox>(), b => b.Text == "sekret-123");
        Assert.NotEqual(default, keyBox.PasswordChar);
        await settings.SaveSettingsCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();
        Assert.True(string.IsNullOrEmpty(keyBox.Text));
        HeadlessFixture.Shot(window, "settings-endpoints");

        window.GetVisualDescendants().OfType<TabControl>().First().SelectedIndex = 1;
        Dispatcher.UIThread.RunJobs();
        agent.ProviderId = "custom_magnitude"; agent.Fallbacks[0].ProviderId = "custom_magnitude";
        agent.IsDirty = false;
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(2, Selected("custom_magnitude"));

        // renaming replaces the provider; the agent stays on it
        row.Name = "Renamed";
        await settings.SaveSettingsCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(2, Selected("custom_magnitude"));

        // a disabled endpoint is unknown, but the agent's choice is kept and shown again once it is back
        row.Enabled = false;
        await settings.SaveSettingsCommand.ExecuteAsync(null);
        await HeadlessFixture.Until(() => agent.Validation.Contains("Unknown provider 'custom_magnitude'."), what: "validation");
        Assert.Equal(("custom_magnitude", "custom_magnitude"), (agent.ProviderId, agent.Fallbacks[0].ProviderId));
        row.Enabled = true;
        await settings.SaveSettingsCommand.ExecuteAsync(null);
        await HeadlessFixture.Until(() => Selected("custom_magnitude") == 2, what: "selection");
        Assert.DoesNotContain("Unknown provider", agent.Validation);
        Assert.False(agent.IsDirty);
        window.Close();

        settings.Dispose();
        shell.Sp.GetRequiredService<ProviderRegistry>().SetDynamic([]);
        await Task.Delay(100);
        Assert.Contains("custom_magnitude", settings.ProviderIds);

        int Selected(string id) => window.GetVisualDescendants().OfType<ComboBox>().Count(c => c.IsEffectivelyVisible && c.SelectedItem as string == id);
    });

    [Fact]
    public Task Provider_warnings_fit_custom_endpoints_and_an_unused_opencode() => ui.Run(async () =>
    {
        MockProvider endpoint = new("custom_box") { Status = new(true, "x", null, false, null, "No models from http://box/v1.") };
        MockProvider crashed = new("custom_crashed") { Status = new(true, "x", null, null, null, "OpenCode did not answer 'session/new' within 60s.") };
        MockProvider openCode = new("opencode") { Status = new(false, null, null, null, null, "Executable not found: opencode") };
        await using var shell = await StartAsync(show: false, endpoint, crashed, openCode);
        await HeadlessFixture.Until(() => shell.Vm.ProviderStatus.Contains("Mock opencode: not found"), what: "provider check");
        // The three built-in local agents use OpenCode, so its absence is reported until they are disabled.
        await HeadlessFixture.Until(() => Notes("opencode").Count == 1, what: "warning for the local agents");
        foreach (var a in DefaultTeams.RecompAgents.Where(a => a.ProviderId == "opencode")) await shell.S.Agents.UpsertAgentAsync(a with { Enabled = false });
        Dispatcher.UIThread.RunJobs();
        var before = shell.S.Notifications.Received;
        await shell.Vm.RefreshProvidersAsync();
        Assert.Contains("Mock opencode: not found", shell.Vm.ProviderStatus);
        Assert.Contains("Mock custom_box: not available", shell.Vm.ProviderStatus);
        Assert.Contains("Mock custom_crashed: not available", shell.Vm.ProviderStatus);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(before, shell.S.Notifications.Received);              // no endpoint is configured and no enabled agent uses one

        shell.Codex.Status = new(true, "x", "1", false, null, "No login.");
        await shell.S.Agents.UpsertAgentAsync(new AgentDefinition { Id = "agent_oc", Name = "Uses it", ProviderId = "claude", Fallbacks = [new("opencode")] });
        await shell.Vm.RefreshProvidersAsync();
        await HeadlessFixture.Until(() => Notes("opencode").Count == 1 && Notes("codex").Count == 1 && Notes("custom_box").Count == 1 && Notes("custom_crashed").Count == 1, what: "warnings");
        Assert.Equal("No models from http://box/v1.", Notes("custom_box")[0].Detail);
        Assert.Equal("OpenCode did not answer 'session/new' within 60s.", Notes("custom_crashed")[0].Detail);
        Assert.Equal("No login. Log in with the provider's own CLI.", Notes("codex")[0].Detail);

        List<NotificationItem> Notes(string source) => shell.S.Notifications.Center.Where(n => n.Source == source).ToList();
    });

    [Fact]
    public Task A_missing_opencode_is_reported_once_an_endpoint_is_configured() => ui.Run(async () =>
    {
        await using var shell = await StartAsync(show: false);
        using var settings = await OpenSettingsAsync(shell);
        AddEndpoint(settings);
        await settings.SaveSettingsCommand.ExecuteAsync(null);
        await HeadlessFixture.Until(() => shell.S.Notifications.Center.Any(n => n.Source == "custom_magnitude" && n.Title == "Magnitude is not available"), what: "warning");
    });
}

/// <summary>UI-free tests of the desktop services.</summary>
public class DesktopServiceTests
{
    private sealed class FixedClock : IClock { public DateTimeOffset UtcNow { get; set; } = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero); }

    [Fact]
    public void Notification_flood_costs_one_ui_callback_and_is_deduplicated_with_counts()
    {
        var pump = new ManualUiPump(); var clock = new FixedClock();
        var n = new NotificationService(pump, clock);
        for (var i = 0; i < 10000; i++) n.Notify(NotificationSeverity.Error, "Worker crashed", "exit code 1", "codex");
        Assert.Equal(1, pump.Posted);                   // 10,000 producers calls -> a single queued UI action
        Assert.Empty(n.Center);                         // nothing touched UI collections on the producer side
        pump.Flush();
        var item = Assert.Single(n.Center);
        Assert.Equal(10000, item.Count); Assert.Equal("×10,000", item.CountText);
        Assert.Single(n.Toasts);
        // more of the same while the toast is visible only updates the count
        n.Notify(NotificationSeverity.Error, "Worker crashed", "exit code 1", "codex"); pump.Flush();
        Assert.Equal(10001, Assert.Single(n.Center).Count); Assert.Single(n.Toasts);

        for (var i = 0; i < 10; i++) n.Notify(NotificationSeverity.Warning, "Warning " + i);
        n.Notify(NotificationSeverity.Info, "FYI");
        pump.Flush();
        Assert.Equal(NotificationService.MaxToasts, n.Toasts.Count);      // never more than three
        Assert.DoesNotContain(n.Toasts, t => t.IsInfo);                   // below the toast threshold: centre only
        Assert.Equal(12, n.Center.Count);
        Assert.Equal(1, n.ErrorCount); Assert.Equal(10, n.WarningCount);

        // a storm of distinct notifications is bounded too
        for (var i = 0; i < 5000; i++) n.Notify(NotificationSeverity.Error, "Distinct " + i);
        pump.Flush();
        Assert.True(n.Center.Count <= NotificationService.MaxCenterItems);
        Assert.Contains(n.Center, i => i.Title == "More notifications were suppressed" && i.Count >= 4500);
        // a notification that is already listed keeps merging into its own entry even during a storm of new ones
        for (var i = 0; i < 2000; i++) { n.Notify(NotificationSeverity.Error, "Other " + i); if (i % 100 == 0) n.Notify(NotificationSeverity.Error, "Worker crashed", "exit code 1", "codex"); }
        pump.Flush();
        Assert.Equal(10021, n.Center.Single(i => i.Title == "Worker crashed").Count);
        Assert.Equal(NotificationService.MaxToasts, n.Toasts.Count);

        // toasts are dismissible one by one and expire; the centre keeps the entries
        var first = n.Toasts[0];
        n.DismissToast(first);
        Assert.DoesNotContain(first, n.Toasts); Assert.Contains(first, n.Center);
        clock.UtcNow = clock.UtcNow.AddMinutes(10);
        n.ExpireToasts();
        Assert.Empty(n.Toasts); Assert.NotEmpty(n.Center);
        n.DismissAll();
        Assert.Empty(n.Center); Assert.Equal(0, n.TotalCount);
    }

    [Fact]
    public void Coalescing_buffer_batches_and_bounds_pending_items()
    {
        var pump = new ManualUiPump(); var batches = new List<int>();
        var buffer = new CoalescingBuffer<int>(pump, b => batches.Add(b.Count), maxPending: 1000);
        Parallel.For(0, 800, i => buffer.Add(i));
        Assert.Equal(1, pump.Posted);
        pump.Flush();
        Assert.Equal([800], batches);
        for (var i = 0; i < 5000; i++) buffer.Add(i);
        pump.Flush();
        Assert.True(batches[1] <= 1000);
        Assert.Equal(5000 - batches[1], buffer.Dropped);
    }

    [Fact]
    public void Code_highlighter_classifies_tokens_and_preserves_the_text()
    {
        const string rust = "// entry\nfn main() {\n    let s: String = \"a \\\"q\\\" b\".to_string(); // c\n    let n = 0x1F + 42; let c = 'x'; let r: &'static str = \"z\";\n    /* block\n comment */ Vec::new()\n}";
        var tokens = CodeHighlighter.Tokenize(rust, "rust");
        Assert.Equal(rust, string.Concat(tokens.Select(t => t.Text)));     // lossless
        Assert.Contains(tokens, t => t is { Kind: TokenKind.Comment, Text: "// entry" });
        Assert.Contains(tokens, t => t is { Kind: TokenKind.Keyword, Text: "fn" });
        Assert.Contains(tokens, t => t is { Kind: TokenKind.String, Text: "\"a \\\"q\\\" b\"" });
        Assert.Contains(tokens, t => t is { Kind: TokenKind.Number, Text: "0x1F" });
        Assert.Contains(tokens, t => t is { Kind: TokenKind.String, Text: "'x'" });
        Assert.DoesNotContain(tokens, t => t.Kind == TokenKind.String && t.Text.StartsWith("'static"));   // lifetimes are not strings
        Assert.Contains(tokens, t => t is { Kind: TokenKind.Type, Text: "Vec" });
        Assert.Contains(tokens, t => t.Kind == TokenKind.Comment && t.Text.StartsWith("/* block"));
        Assert.Single(CodeHighlighter.Tokenize("anything <at> all", "klingon"));
        Assert.Empty(CodeHighlighter.Tokenize("", "rust"));
        const string py = "def f(x):\n    '''doc'''\n    return x # c";
        Assert.Equal(py, string.Concat(CodeHighlighter.Tokenize(py, "python").Select(t => t.Text)));
        const string unterminated = "let s = \"never closed\nlet t = 1; /* open";
        Assert.Equal(unterminated, string.Concat(CodeHighlighter.Tokenize(unterminated, "rust").Select(t => t.Text)));
    }

    [Fact]
    public void Settings_are_sanitised()
    {
        var s = SettingsService.Sanitize(new AppSettings { ClaudePath = "  ", GlobalConcurrency = 0, PerProviderConcurrency = 999, Theme = "Neon", ToastSeconds = 0, Budget = new WorkflowBudget { MaxAttemptsPerTask = 0, TaskTimeoutMinutes = -5 } });
        Assert.Equal("claude", s.ClaudePath); Assert.Equal(1, s.GlobalConcurrency); Assert.Equal(32, s.PerProviderConcurrency); Assert.Equal("Dark", s.Theme);
        Assert.Equal(2, s.ToastSeconds); Assert.Equal(1, s.Budget.MaxAttemptsPerTask); Assert.Equal(1, s.Budget.TaskTimeoutMinutes);
    }

    [Fact]
    public void Session_export_contains_the_conversation()
    {
        var session = new AgentSessionRecord { Id = "s", ProjectId = "p", AgentId = "a", ProviderId = "claude", Kind = SessionKind.Coordinator, Title = "Port level loader", Model = "opus", Effort = "high", CreatedAt = DateTimeOffset.UnixEpoch };
        var messages = new[] { new ChatMessage { Id = "1", SessionId = "s", Role = MessageRole.User, Text = "hello" }, new ChatMessage { Id = "2", SessionId = "s", Role = MessageRole.Assistant, Text = "**hi**" }, new ChatMessage { Id = "3", SessionId = "s", Role = MessageRole.Tool, Kind = "tool_call", Text = "Read" } };
        var md = SessionExporter.ToMarkdown(session, "Coordinator", "Game", messages);
        Assert.Contains("# Port level loader", md); Assert.Contains("## User", md); Assert.Contains("**hi**", md); Assert.Contains("(tool_call)", md); Assert.Contains("claude, opus, effort high", md);
        var json = JsonNode.Parse(SessionExporter.ToJson(session, messages))!;
        Assert.Equal("agentworkspace.session/v1", json["format"]!.GetValue<string>()); Assert.Equal(3, json["messages"]!.AsArray().Count);
    }
}

[Collection("ui")]
public class MarkdownViewTests(HeadlessFixture ui)
{
    [Fact]
    public Task Markdown_is_rendered_with_native_controls_and_updates_incrementally() => ui.Run(async () =>
    {
        var view = new MarkdownView();
        var window = new Window { Width = 700, Height = 600, Content = new ScrollViewer { Content = view, Padding = new Thickness(12) } };
        window.Show();
        const string part1 = "# Title\n\nA paragraph with **bold**, *italic*, `code`, ~~gone~~ and a [link](https://example.com).\n\n- one\n- [x] done\n\n> quoted\n\n| A | B |\n|---|---|\n| 1 | 2 |\n\n";
        view.Text = part1 + "```rust\nfn main() {";
        await Task.Delay(50);
        Assert.Equal(6, view.Children.Count);
        Assert.IsType<SelectableTextBlock>(view.Children[0]);
        var paragraph = Assert.IsType<SelectableTextBlock>(view.Children[1]);
        Assert.Equal("A paragraph with bold, italic, code, gone and a link.", string.Concat(paragraph.Inlines!.OfType<Avalonia.Controls.Documents.Run>().Select(r => r.Text)));
        Assert.Contains(paragraph.Inlines!.OfType<Avalonia.Controls.Documents.Run>(), r => r.Text == "bold" && r.FontWeight == Avalonia.Media.FontWeight.SemiBold);
        Assert.Contains(paragraph.Inlines!.OfType<Avalonia.Controls.Documents.Run>(), r => r.Text == "code" && r.FontFamily == MarkdownView.Mono);
        Assert.IsType<Grid>(view.Children[2]);                                   // list
        Assert.IsType<ScrollViewer>(view.Children[4]);                           // table
        Assert.Equal("code", Assert.IsType<Border>(view.Children[5]).Tag);        // open code fence while streaming
        Assert.DoesNotContain(view.GetVisualDescendants(), v => v.GetType().Name.Contains("Web") || v.GetType().Name.Contains("Html"));
        var built = view.BuiltBlocks;
        var firstBlock = view.Children[0];
        view.Text = part1 + "```rust\nfn main() {\n    println!(\"hi\");\n}\n```\n";
        await Task.Delay(50);
        Assert.Equal(built + 1, view.BuiltBlocks);
        Assert.Same(firstBlock, view.Children[0]);
        var code = view.Children[5].GetVisualDescendants().OfType<SelectableTextBlock>().Single();
        Assert.Contains(code.Inlines!.OfType<Avalonia.Controls.Documents.Run>(), r => r.Text == "fn" && r.Foreground != null);
        HeadlessFixture.Shot(window, "markdown");

        // hostile / odd input renders as text and never throws
        view.Text = "<script>alert(1)</script>\n\n<b>raw html</b> &amp; entity\n\n![img](http://example.com/x.png)\n\n" + new string('*', 5000) + "\n\n```\nunterminated";
        await Task.Delay(50);
        Assert.NotEmpty(view.Children);
        view.Text = "";
        Assert.Empty(view.Children);
        window.Close();
    });
}

public class ToolSummaryTests
{
    [Fact]
    public void Tool_calls_are_summarized_by_what_they_act_on_instead_of_raw_json()
    {
        var S = AgentWorkspace.Desktop.ViewModels.ToolSummary.Of;
        // The shape reported in the activity feed: escaped JSON around a PowerShell launcher.
        Assert.Equal("shell: Get-Date; Get-Process -Name x",
            S("shell", "{\"command\":\"\\u0022C:\\\\Users\\\\me\\\\AppData\\\\Local\\\\Microsoft\\\\WindowsApps\\\\Microsoft.PowerShell_8wekyb3d8bbwe\\\\pwsh.exe\\u0022 -Command \\u0027Get-Date;\\n Get-Process -Name x\\u0027\"}"));
        Assert.Equal("shell: cargo test", S("shell", "{\"command\":[\"bash\",\"-lc\",\"cargo test\"]}"));
        Assert.Equal("Bash: git status", S("Bash", "{\"command\":\"git status\",\"description\":\"Show status\"}"));   // not a launcher: unchanged
        Assert.Equal("Read: C:\\src\\a.cs", S("Read", "{\"file_path\":\"C:\\\\src\\\\a.cs\",\"limit\":20}"));
        Assert.Equal("Grep: TODO in src", S("Grep", "{\"pattern\":\"TODO\",\"path\":\"src\"}"));
        Assert.Equal("mcp__x__do: id=7, force=true", S("mcp__x__do", "{\"id\":7,\"force\":true,\"nested\":{}}"));
        Assert.Equal("Tool", S("Tool", "{}"));
        Assert.Equal("Tool: {\"command\":\"cut off", S("Tool", "{\"command\":\"cut off"));   // clipped input is not valid JSON
    }
}
