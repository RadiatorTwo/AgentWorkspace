using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using AgentWorkspace.Core.Abstractions;
using AgentWorkspace.Core.Domain;
using AgentWorkspace.Core.Permissions;
using AgentWorkspace.Core.Providers;
using AgentWorkspace.Core.Tasks;
using AgentWorkspace.Infrastructure;
using AgentWorkspace.Mcp;
using AgentWorkspace.Orchestration;
using AgentWorkspace.Persistence;
using AgentWorkspace.Tests.Support;
using Microsoft.Extensions.DependencyInjection;

namespace AgentWorkspace.Tests;

public class RecoveryTests
{
    private static JsonObject T(string agent, string title, string intent = "read") => new() { ["agent_id"] = agent, ["title"] = title, ["instructions"] = "do " + title, ["intent"] = intent };

    private static async IAsyncEnumerable<AgentEvent> Forever(MockSession s, string prompt, [EnumeratorCancellation] CancellationToken ct)
    {
        await Task.Delay(Timeout.Infinite, ct);
        yield break;
    }

    /// <summary>Simulates a hard crash: the database files are copied while the task is running, as if the process had been killed.</summary>
    private static async Task<string> SnapshotAsync(TestHost h)
    {
        await h.Services.GetRequiredService<Database>().FlushAsync();
        var dir = TestHost.NewDir("crash-db");
        foreach (var f in Directory.GetFiles(Path.GetDirectoryName(h.DbPath)!)) File.Copy(f, Path.Combine(dir, Path.GetFileName(f)));
        return Path.Combine(dir, Path.GetFileName(h.DbPath));
    }

    [Fact]
    public async Task Crash_during_a_write_task_preserves_records_and_never_reruns_silently()
    {
        string crashedDb, taskId, wfId, sessionId, root;
        await using (var h = await TestHost.StartAsync())
        {
            h.Worker.Handler = Forever;
            var (session, wf, token) = await h.OpenCoordinatorAsync();
            taskId = (await h.CallAsync(token, "delegate_task", T("dev", "big refactor", "write")))["task_id"]!.GetValue<string>();
            await h.WaitForStateAsync(taskId, TaskState.Running);
            await TestHost.EventuallyAsync(async () => await h.Tasks.ListUnfinishedAttemptsAsync(), a => a.Any(x => x.State == AttemptState.Running));
            crashedDb = await SnapshotAsync(h); wfId = wf.Id; sessionId = session.Id; root = h.Root;
        }

        // "Restart" on the crashed database.
        await using var r = await TestHost.StartAsync(dbPath: crashedDb, root: root, seed: false);
        r.Worker.Handler = (s, p, ct) => MockSession.Reply("done after recovery");
        var task = (await r.Tasks.GetTaskAsync(taskId))!;
        Assert.Equal(TaskState.Interrupted, task.State);
        Assert.Contains("partially applied", task.StateReason);
        Assert.Empty(await r.Tasks.ListUnfinishedAttemptsAsync());
        Assert.Equal(AttemptState.Interrupted, Assert.Single(await r.Tasks.ListAttemptsAsync(taskId)).State);
        Assert.Contains(r.Sink.Items, i => i.Title.Contains("Recovered"));
        await Task.Delay(500);
        Assert.Equal(0, r.Worker.TurnCount);   // nothing was rerun automatically
        Assert.Equal("interrupted", (await r.Tasks.GetLatestResultAsync(taskId))!.Status);
        Assert.Contains(await r.Tasks.ListDeliveriesAsync(wfId), d => d.TaskId == taskId && d.State == DeliveryState.Pending);

        // The coordinator cannot retry an interrupted write task on its own.
        var token2 = r.Mcp.RegisterScope(new McpScope(sessionId, "proj", "coord", true, OrchestratorTools.CoordinatorToolNames));
        var retry = await r.CallAsync(token2, "retry_task", new JsonObject { ["task_id"] = taskId });
        Assert.Equal("recovery_decision_required", retry["error"]!["code"]!.GetValue<string>());
        var complete = await r.CallAsync(token2, "complete_workflow", new JsonObject { ["summary"] = "x" });
        Assert.Contains(complete["error"]!["details"]!.AsArray(), d => d!["kind"]!.GetValue<string>() == "interrupted_task_needs_decision");
        Assert.Equal(0, r.Worker.TurnCount);

        // Only the user's explicit decision reruns it, exactly once, as a new attempt.
        await r.Scheduler.ResolveInterruptedAsync(taskId, RecoveryDecision.Retry);
        await r.WaitForStateAsync(taskId, TaskState.Completed);
        Assert.Equal(1, r.Worker.TurnCount);
        Assert.Equal(2, (await r.Tasks.ListAttemptsAsync(taskId)).Count);
        Assert.Contains("interrupted and may have left partial changes", r.Worker.Sessions.Single().Prompts.Single());
    }

    [Fact]
    public async Task Ambiguous_delivery_after_a_crash_is_redelivered_explicitly_marked()
    {
        string crashedDb, wfId, sessionId, root, taskId;
        await using (var h = await TestHost.StartAsync())
        {
            h.Worker.Handler = (s, p, ct) => MockSession.Reply("done", "{\"summary\":\"result text\"}");
            var (session, wf, token) = await h.OpenCoordinatorAsync();
            taskId = (await h.CallAsync(token, "delegate_task", T("dev", "t")))["task_id"]!.GetValue<string>();
            // The crash happens after the update was claimed for sending but before the provider acknowledged anything.
            h.Coordinator.BeforeTurn = ct => Task.Delay(Timeout.Infinite, ct);
            await h.WaitForStateAsync(taskId, TaskState.Completed);
            await TestHost.EventuallyAsync(async () => await h.Tasks.ListDeliveriesAsync(wf.Id, DeliveryState.Delivering), l => l.Count == 1, what: "delivery in flight");
            crashedDb = await SnapshotAsync(h); wfId = wf.Id; sessionId = session.Id; root = h.Root;
        }
        await using var r = await TestHost.StartAsync(dbPath: crashedDb, root: root, seed: false);
        Assert.Equal(DeliveryState.Ambiguous, Assert.Single(await r.Tasks.ListDeliveriesAsync(wfId)).State);
        await Task.Delay(300);
        Assert.Equal(0, r.Coordinator.TurnCount);   // no automatic provider turn at startup
        r.Coordinator.Handler = Complete;
        r.Engine.ResumeWorkflow(sessionId);
        await TestHost.EventuallyAsync(async () => (await r.Tasks.GetWorkflowAsync(wfId))!, w => w.State == WorkflowState.Completed);
        var prompt = r.Coordinator.Sessions.Single().Prompts[0];
        Assert.Contains("\"redelivery\": true", prompt);
        Assert.Contains("do not act on them twice", prompt);
        Assert.Equal(DeliveryState.Delivered, Assert.Single(await r.Tasks.ListDeliveriesAsync(wfId)).State);

        static async IAsyncEnumerable<AgentEvent> Complete(MockSession s, string prompt, [EnumeratorCancellation] CancellationToken ct)
        {
            var c = await s.CallToolAsync("complete_workflow", new JsonObject { ["summary"] = "ok" }, ct);
            Assert.False(c["__isError"]!.GetValue<bool>(), c.ToJsonString());
            yield return new TurnCompleted(TurnOutcome.Completed, "ok", null);
        }
    }

    [Fact]
    public async Task Provider_session_reference_survives_a_restart_and_is_resumed_for_follow_ups()
    {
        string db, sessionId, root, taskId, providerSession;
        await using (var h = await TestHost.StartAsync())
        {
            var (session, _, token) = await h.OpenCoordinatorAsync();
            taskId = (await h.CallAsync(token, "delegate_task", T("dev", "first")))["task_id"]!.GetValue<string>();
            var t = await h.WaitForStateAsync(taskId, TaskState.Completed);
            providerSession = (await h.Sessions.GetSessionAsync(t.WorkerSessionId!))!.ProviderSessionId!;
            Assert.True(h.Worker.Sessions.Single().Disposed);   // the worker process is released after the task
            db = h.DbPath; sessionId = session.Id; root = h.Root;
        }
        await using var r = await TestHost.StartAsync(dbPath: db, root: root, seed: false);
        var token2 = r.Mcp.RegisterScope(new McpScope(sessionId, "proj", "coord", true, OrchestratorTools.CoordinatorToolNames));
        var follow = await r.CallAsync(token2, "send_agent_message", new JsonObject { ["task_id"] = taskId, ["message"] = "also do this" });
        Assert.False(follow["__isError"]!.GetValue<bool>(), follow.ToJsonString());
        await r.WaitForStateAsync(follow["task_id"]!.GetValue<string>(), TaskState.Completed);
        var resumed = r.Worker.Sessions.Single();
        Assert.Equal(providerSession, resumed.Options.ResumeProviderSessionId);   // same provider conversation, new process
    }

    [Fact]
    public async Task Stale_approvals_are_never_replayed()
    {
        string db, root, approvalId;
        await using (var h = await TestHost.StartAsync())
        {
            h.Worker.Handler = AskThenWait;
            var (_, _, token) = await h.OpenCoordinatorAsync();
            var id = (await h.CallAsync(token, "delegate_task", T("dev", "needs approval", "write")))["task_id"]!.GetValue<string>();
            await h.WaitForStateAsync(id, TaskState.WaitingForApproval);
            var approvals = h.Services.GetRequiredService<IApprovalStore>();
            approvalId = (await TestHost.EventuallyAsync(async () => await approvals.ListAsync(true), l => l.Count == 1))[0].Id;
            await h.Services.GetRequiredService<Database>().FlushAsync();
            var dir = TestHost.NewDir("crash-db");
            foreach (var f in Directory.GetFiles(Path.GetDirectoryName(h.DbPath)!)) File.Copy(f, Path.Combine(dir, Path.GetFileName(f)));
            db = Path.Combine(dir, Path.GetFileName(h.DbPath)); root = h.Root;
        }
        await using var r = await TestHost.StartAsync(dbPath: db, root: root, seed: false);
        var store = r.Services.GetRequiredService<IApprovalStore>();
        Assert.Empty(await store.ListAsync(pendingOnly: true));
        Assert.Equal(ApprovalState.Stale, (await store.ListAsync(false)).Single(a => a.Id == approvalId).State);
        Assert.False(await r.Live.ResolveApprovalAsync(approvalId, ApprovalDecision.Allow));   // approving it now does nothing
        Assert.Equal(ApprovalState.Stale, (await store.ListAsync(false)).Single(a => a.Id == approvalId).State);
        Assert.Equal(0, r.Worker.TurnCount);

        static async IAsyncEnumerable<AgentEvent> AskThenWait(MockSession s, string prompt, [EnumeratorCancellation] CancellationToken ct)
        {
            s.Approvals["req-1"] = new TaskCompletionSource<ApprovalDecision>();
            yield return new ApprovalRequested("req-1", PermissionCategory.Write, "Write", "write x", "{}");
            await Task.Delay(Timeout.Infinite, ct);
        }
    }

    [Fact]
    public async Task Approval_denial_reaches_the_live_worker_and_cannot_be_answered_twice()
    {
        await using var h = await TestHost.StartAsync();
        ApprovalDecision? seen = null;
        h.Worker.Handler = Ask;
        var (_, _, token) = await h.OpenCoordinatorAsync();
        var id = (await h.CallAsync(token, "delegate_task", T("dev", "needs approval", "write")))["task_id"]!.GetValue<string>();
        await h.WaitForStateAsync(id, TaskState.WaitingForApproval);
        var approvals = h.Services.GetRequiredService<IApprovalStore>();
        var a = (await TestHost.EventuallyAsync(async () => await approvals.ListAsync(true), l => l.Count == 1))[0];
        Assert.Equal(id, a.TaskId);
        Assert.True(await h.Live.ResolveApprovalAsync(a.Id, ApprovalDecision.Deny));
        Assert.False(await h.Live.ResolveApprovalAsync(a.Id, ApprovalDecision.Allow));
        await h.WaitForStateAsync(id, TaskState.Completed);
        Assert.Equal(ApprovalDecision.Deny, seen);
        Assert.Equal(ApprovalState.Denied, (await approvals.ListAsync(false)).Single().State);
        var states = (await h.Tasks.ListTransitionsAsync(id)).Select(t => t.To).ToList();
        Assert.Equal([TaskState.Queued, TaskState.Running, TaskState.WaitingForApproval, TaskState.Running, TaskState.Completed], states);

        async IAsyncEnumerable<AgentEvent> Ask(MockSession s, string prompt, [EnumeratorCancellation] CancellationToken ct)
        {
            var tcs = s.Approvals["req-1"] = new TaskCompletionSource<ApprovalDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
            yield return new ApprovalRequested("req-1", PermissionCategory.Write, "Write", "write x", "{}");
            seen = await tcs.Task.WaitAsync(ct);
            yield return new TurnCompleted(TurnOutcome.Completed, "could not write: denied", null);
        }
    }

    [Fact]
    public void Owned_process_is_only_killed_when_pid_and_start_time_both_match()
    {
        var psi = OperatingSystem.IsWindows() ? new ProcessStartInfo("ping", "-n 60 127.0.0.1") : new ProcessStartInfo("sleep", "60");
        psi.CreateNoWindow = true; psi.UseShellExecute = false; psi.RedirectStandardOutput = true;
        using var p = Process.Start(psi)!;
        try
        {
            var start = (DateTimeOffset)p.StartTime.ToUniversalTime();
            Assert.False(ProcessHost.TryKillOwned(p.Id, start.AddMinutes(-5)));   // a reused PID with another start time is not ours
            Assert.False(p.HasExited);
            Assert.True(ProcessHost.IsOwnedAlive(p.Id, start));
            Assert.True(ProcessHost.TryKillOwned(p.Id, start));
            Assert.True(p.WaitForExit(5000));
        }
        finally { try { if (!p.HasExited) p.Kill(); } catch (InvalidOperationException) { } }
    }

    [Fact]
    public async Task Worker_failures_are_visible_and_leave_the_scheduler_usable()
    {
        await using var h = await TestHost.StartAsync();
        var mode = "throw";
        h.Worker.Handler = Run;
        var (_, wf, token) = await h.OpenCoordinatorAsync();
        var crash = (await h.CallAsync(token, "delegate_task", T("dev", "crash")))["task_id"]!.GetValue<string>();
        var t1 = await h.WaitForStateAsync(crash, TaskState.Failed);
        Assert.Contains("internal error", t1.StateReason);
        // Provider cannot start (missing executable).
        mode = "ok";
        h.Worker.StartFailure = _ => new ProviderException(ProviderErrorKind.ExecutableNotFound, "Codex executable not found: 'codex'.");
        var missing = (await h.CallAsync(token, "delegate_task", T("dev", "missing exe")))["task_id"]!.GetValue<string>();
        var t2 = await h.WaitForStateAsync(missing, TaskState.Failed);
        Assert.Contains("executable not found", t2.StateReason);
        Assert.Contains(h.Sink.Items, i => i.Severity == NotificationSeverity.Error && i.Detail.Contains("executable not found"));
        Assert.Equal("failed", (await h.Tasks.GetLatestResultAsync(missing))!.Status);
        // Auth failure reported by the provider.
        h.Worker.StartFailure = null; mode = "auth";
        var auth = (await h.CallAsync(token, "delegate_task", T("dev", "auth")))["task_id"]!.GetValue<string>();
        Assert.Contains("login", (await h.WaitForStateAsync(auth, TaskState.Failed)).StateReason);
        // Task timeout budget.
        mode = "ok";
        var ok = (await h.CallAsync(token, "delegate_task", T("dev", "fine")))["task_id"]!.GetValue<string>();
        await h.WaitForStateAsync(ok, TaskState.Completed);
        Assert.Equal(0, h.Scheduler.RunningCount);
        Assert.Equal(4, (await h.Tasks.ListDeliveriesAsync(wf.Id)).Count);   // every failure was recorded for the coordinator

        async IAsyncEnumerable<AgentEvent> Run(MockSession s, string prompt, [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            if (mode == "throw") throw new InvalidOperationException("worker blew up");
            if (mode == "auth")
            {
                yield return new ProviderError(ProviderErrorKind.AuthenticationRequired, "Not logged in. Please run codex login.");
                yield return new TurnCompleted(TurnOutcome.Failed, "", "Not logged in. Please run codex login.");
                yield break;
            }
            yield return new TurnCompleted(TurnOutcome.Completed, "ok", null);
        }
    }

    [Fact]
    public async Task User_interrupt_stops_the_turn_and_leaves_the_task_interrupted_for_a_decision()
    {
        await using var h = await TestHost.StartAsync();
        h.Worker.Handler = Forever;
        var (session, wf, token) = await h.OpenCoordinatorAsync();
        var id = (await h.CallAsync(token, "delegate_task", T("dev", "hangs")))["task_id"]!.GetValue<string>();
        await h.WaitForStateAsync(id, TaskState.Running);
        await h.Scheduler.InterruptAsync(id);
        var t = await h.WaitForStateAsync(id, TaskState.Interrupted);
        Assert.Contains("interrupted by the user", t.StateReason);
        Assert.Equal(0, h.Scheduler.RunningCount);
    }
}

public class AuthorizationTests
{
    private static JsonObject T(string agent, string title, string intent = "read") => new() { ["agent_id"] = agent, ["title"] = title, ["instructions"] = "do " + title, ["intent"] = intent };
    private const string ListCall = "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\"}";

    [Fact]
    public async Task Requests_without_a_valid_token_are_rejected()
    {
        await using var h = await TestHost.StartAsync();
        Assert.StartsWith("http://127.0.0.1:", h.Mcp.Url);   // loopback only
        Assert.Equal(401, (await MockSession.RawPostAsync(h.Mcp.Url, null, ListCall)).Status);
        Assert.Equal(401, (await MockSession.RawPostAsync(h.Mcp.Url, "deadbeef", ListCall)).Status);
        var (_, _, token) = await h.OpenCoordinatorAsync();
        var ok = await MockSession.RawPostAsync(h.Mcp.Url, token, ListCall);
        Assert.Equal(200, ok.Status);
        Assert.Contains("delegate_task", ok.Body);
        h.Mcp.RevokeScope(token);
        Assert.Equal(401, (await MockSession.RawPostAsync(h.Mcp.Url, token, ListCall)).Status);

        using var http = new HttpClient();
        using var req = new HttpRequestMessage(HttpMethod.Post, h.Mcp.Url) { Content = new StringContent(ListCall) };
        var (_, _, token2) = await h.OpenCoordinatorAsync();
        req.Headers.Authorization = new("Bearer", token2);
        req.Headers.Add("Origin", "https://evil.example");
        Assert.Equal(403, (int)(await http.SendAsync(req)).StatusCode);          // browser-originated (DNS rebinding) requests
        using var get = new HttpRequestMessage(HttpMethod.Get, h.Mcp.Url);
        get.Headers.Authorization = new("Bearer", token2);
        Assert.Equal(405, (int)(await http.SendAsync(get)).StatusCode);
    }

    [Fact]
    public async Task Cross_project_and_cross_session_access_cannot_reach_foreign_tasks()
    {
        await using var h = await TestHost.StartAsync();
        var release = new TaskCompletionSource();
        h.Worker.Handler = Wait;
        var other = await h.AddProjectAsync("other", TestHost.NewDir("other"));
        var (_, wfA, tokenA) = await h.OpenCoordinatorAsync();
        var (_, wfB, tokenB) = await h.OpenCoordinatorAsync(other);
        var (_, wfA2, tokenA2) = await h.OpenCoordinatorAsync();   // same project, different session
        var victim = (await h.CallAsync(tokenA, "delegate_task", T("dev", "victim", "write")))["task_id"]!.GetValue<string>();
        await h.WaitForStateAsync(victim, TaskState.Running);
        foreach (var token in new[] { tokenB, tokenA2 })
        {
            foreach (var tool in new[] { "get_task_status", "get_task_result", "cancel_task", "retry_task", "wait_for_task" })
            {
                var r = await h.CallAsync(token, tool, new JsonObject { ["task_id"] = victim });
                Assert.True(r["__isError"]!.GetValue<bool>(), tool);
                Assert.Equal("not_found", r["error"]!["code"]!.GetValue<string>());
            }
            Assert.Equal("not_found", (await h.CallAsync(token, "request_review", new JsonObject { ["task_id"] = victim, ["reviewer_agent_id"] = "qa" }))["error"]!["code"]!.GetValue<string>());
            Assert.Equal("not_found", (await h.CallAsync(token, "send_agent_message", new JsonObject { ["task_id"] = victim, ["message"] = "x" }))["error"]!["code"]!.GetValue<string>());
            var dep = T("dev2", "dependent"); dep["depends_on"] = new JsonArray(victim);
            Assert.Equal("not_found", (await h.CallAsync(token, "delegate_task", dep))["error"]!["code"]!.GetValue<string>());
            Assert.Empty((await h.CallAsync(token, "list_tasks", new JsonObject()))["tasks"]!.AsArray());
        }
        Assert.Equal(TaskState.Running, (await h.Tasks.GetTaskAsync(victim))!.State);   // untouched
        // A directory of another project is not an authorized working directory.
        var foreign = T("dev", "escape"); foreign["working_directory"] = other.PrimaryDirectory;
        Assert.Equal("unauthorized_directory", (await h.CallAsync(tokenA, "delegate_task", foreign))["error"]!["code"]!.GetValue<string>());
        var traversal = T("dev", "escape2"); traversal["working_directory"] = Path.Combine(h.Root, "..", Path.GetFileName(other.PrimaryDirectory));
        Assert.Equal("unauthorized_directory", (await h.CallAsync(tokenA, "delegate_task", traversal))["error"]!["code"]!.GetValue<string>());
        release.SetResult();
        await h.WaitForStateAsync(victim, TaskState.Completed);

        async IAsyncEnumerable<AgentEvent> Wait(MockSession s, string prompt, [EnumeratorCancellation] CancellationToken ct)
        {
            await release.Task.WaitAsync(ct);
            yield return new TurnCompleted(TurnOutcome.Completed, "ok", null);
        }
    }

    [Fact]
    public async Task Link_inside_the_project_pointing_outside_is_not_an_authorized_directory()
    {
        await using var h = await TestHost.StartAsync();
        var outside = TestHost.NewDir("outside");
        var link = Path.Combine(h.Root, "link");
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var p = Process.Start(new ProcessStartInfo("cmd.exe") { ArgumentList = { "/c", "mklink", "/J", link, outside }, CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true })!;
                p.WaitForExit();
            }
            else Directory.CreateSymbolicLink(link, outside);
        }
        catch (Exception) { }
        Assert.SkipUnless(Directory.Exists(link), "NOT VERIFIED: could not create a junction/symlink on this machine.");
        Assert.Equal(outside, PathCanonicalizer.Canonicalize(link), ignoreCase: OperatingSystem.IsWindows());
        Assert.False(PathCanonicalizer.IsWithin(h.Root, link));
        var (_, _, token) = await h.OpenCoordinatorAsync();
        var t = T("dev", "via link"); t["working_directory"] = link;
        Assert.Equal("unauthorized_directory", (await h.CallAsync(token, "delegate_task", t))["error"]!["code"]!.GetValue<string>());
        var real = T("dev", "real subdir"); Directory.CreateDirectory(Path.Combine(h.Root, "src")); real["working_directory"] = Path.Combine(h.Root, "src");
        Assert.False((await h.CallAsync(token, "delegate_task", real))["__isError"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Worker_scopes_get_no_coordinator_tools()
    {
        await using var h = await TestHost.StartAsync();
        var (session, _, _) = await h.OpenCoordinatorAsync();
        var workerToken = h.Mcp.RegisterScope(new McpScope(session.Id, "proj", "dev", false, new HashSet<string>()));
        var list = await MockSession.RawPostAsync(h.Mcp.Url, workerToken, ListCall);
        Assert.Contains("\"tools\":[]", list.Body);
        var r = await h.CallAsync(workerToken, "delegate_task", T("dev2", "recursive delegation"));
        Assert.Equal("unauthorized_tool", r["error"]!["code"]!.GetValue<string>());
        // Even a coordinator-flagged token is refused when its agent's policy denies delegation.
        var noDelegation = h.Mcp.RegisterScope(new McpScope(session.Id, "proj", "dev", true, OrchestratorTools.CoordinatorToolNames));
        Assert.Equal("unauthorized", (await h.CallAsync(noDelegation, "list_agents", new JsonObject()))["error"]!["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task Inputs_are_validated_with_structured_errors()
    {
        await using var h = await TestHost.StartAsync();
        var (_, wf, token) = await h.OpenCoordinatorAsync();
        var missing = await h.CallAsync(token, "create_task", new JsonObject { ["agent_id"] = "dev" });
        Assert.Equal("invalid_arguments", missing["error"]!["code"]!.GetValue<string>());
        Assert.Contains(missing["error"]!["details"]!.AsArray(), d => d!.GetValue<string>().Contains("title"));
        var extra = T("dev", "x"); extra["rm_rf"] = true;
        Assert.Equal("invalid_arguments", (await h.CallAsync(token, "delegate_task", extra))["error"]!["code"]!.GetValue<string>());
        var badType = T("dev", "x"); badType["priority"] = "high";
        Assert.Equal("invalid_arguments", (await h.CallAsync(token, "delegate_task", badType))["error"]!["code"]!.GetValue<string>());
        Assert.Equal("unknown_agent", (await h.CallAsync(token, "delegate_task", T("nobody", "x")))["error"]!["code"]!.GetValue<string>());
        Assert.Equal("unknown_agent", (await h.CallAsync(token, "delegate_task", T("coord", "self")))["error"]!["code"]!.GetValue<string>());
        Assert.Equal("agent_cannot_write", (await h.CallAsync(token, "delegate_task", T("qa", "write as qa", "write")))["error"]!["code"]!.GetValue<string>());
        Assert.Equal("unknown_tool", (await h.CallAsync(token, "drop_database", new JsonObject()))["error"]!["code"]!.GetValue<string>());
        Assert.Empty(await h.Tasks.ListTasksAsync(wf.Id));
        // create_task persists without scheduling; delegate_task(task_id) schedules it.
        h.Worker.Handler = (s, p, ct) => MockSession.Reply("ok");
        var created = await h.CallAsync(token, "create_task", T("dev", "later"));
        var id = created["task_id"]!.GetValue<string>();
        Assert.Equal("Created", created["state"]!.GetValue<string>());
        await Task.Delay(200);
        Assert.Equal(0, h.Worker.TurnCount);
        await h.CallAsync(token, "delegate_task", new JsonObject { ["task_id"] = id });
        await h.WaitForStateAsync(id, TaskState.Completed);
        var agents = (await h.CallAsync(token, "list_agents", new JsonObject()))["agents"]!.AsArray();
        Assert.Equal(["dev", "dev2", "qa"], agents.Select(a => a!["agent_id"]!.GetValue<string>()).ToArray());
    }
}
