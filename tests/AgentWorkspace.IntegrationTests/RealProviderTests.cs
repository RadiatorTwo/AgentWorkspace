using AgentWorkspace.Core.Permissions;
using AgentWorkspace.Core.Providers;
using AgentWorkspace.Infrastructure;
using AgentWorkspace.Providers.Claude;
using AgentWorkspace.Providers.Codex;

namespace AgentWorkspace.IntegrationTests;

/// <summary>
/// Tests against the REAL locally installed, authenticated CLIs. They consume subscription usage, so they only run
/// when AW_REAL_PROVIDERS=1. When skipped, the corresponding capability is NOT VERIFIED by this run.
/// </summary>
public static class Real
{
    public static void Require() => Assert.SkipUnless(Environment.GetEnvironmentVariable("AW_REAL_PROVIDERS") == "1", "NOT VERIFIED: set AW_REAL_PROVIDERS=1 to run tests against the real Claude Code / Codex CLIs.");

    public static string TempDir(string name)
    {
        var d = Path.Combine(Path.GetTempPath(), "aw-it", name + "-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(d);
        return PathCanonicalizer.Canonicalize(d);
    }

    public static async Task<List<AgentEvent>> RunAsync(IAgentSession s, string prompt, Func<AgentEvent, Task>? onEvent = null, CancellationToken ct = default)
    {
        var list = new List<AgentEvent>();
        await foreach (var e in s.RunTurnAsync(prompt, ct)) { list.Add(e); if (onEvent != null) await onEvent(e); }
        return list;
    }

    public static string Describe(IEnumerable<AgentEvent> events) => string.Join("\n", events.Where(e => e is not TextDelta and not RawDiagnostic { Stream: "stdout" }).Select(e => e.ToString()));
}

public class ClaudeRealTests
{
    private static ClaudeProvider Provider() => new(new ClaudeProviderOptions { SettingSources = "" }, new SecretRedactor());
    private static SessionOptions Opts(string dir, PermissionPolicy? p = null, string? resume = null) => new()
    {
        LocalSessionId = "it", WorkingDirectory = dir, Model = "haiku", Effort = "low", Permissions = p ?? PermissionPolicy.ReadOnly, ResumeProviderSessionId = resume,
        IdleTimeout = TimeSpan.FromMinutes(3),
    };

    [Fact]
    public async Task Status_and_models_are_discovered()
    {
        Real.Require();
        var p = Provider();
        var status = await p.GetStatusAsync(TestContext.Current.CancellationToken);
        Assert.True(status.ExecutableFound, status.Error);
        Assert.True(status.Authenticated, status.Error);
        var models = await p.ListModelsAsync(TestContext.Current.CancellationToken);
        Assert.NotEmpty(models);
        Assert.Contains(models, m => m.SupportedEfforts.Count > 0);
    }

    [Fact]
    public async Task Chat_streams_and_resumes()
    {
        Real.Require();
        var dir = Real.TempDir("claude-chat");
        string sid;
        await using (var s = await Provider().StartSessionAsync(Opts(dir), default))
        {
            var ev = await Real.RunAsync(s, "Remember the code word zebra42. Reply with exactly: pong");
            Assert.Contains(ev, e => e is SessionStarted);
            Assert.Contains(ev, e => e is TextDelta);
            var done = Assert.IsType<TurnCompleted>(ev[^1]);
            Assert.True(done.Outcome == TurnOutcome.Completed, Real.Describe(ev));
            Assert.Contains("pong", done.FinalText);
            Assert.Contains(ev, e => e is UsageReported);
            sid = s.ProviderSessionId!;
            Assert.Equal(sid, ev.OfType<SessionStarted>().First().ProviderSessionId);
            // Second turn on the same process.
            var ev2 = await Real.RunAsync(s, "Reply with exactly: ping");
            Assert.Contains("ping", Assert.IsType<TurnCompleted>(ev2[^1]).FinalText);
        }
        await using var r = await Provider().StartSessionAsync(Opts(dir, resume: sid), default);
        var ev3 = await Real.RunAsync(r, "What was the code word? Answer with the word only.");
        Assert.Contains("zebra42", Assert.IsType<TurnCompleted>(ev3[^1]).FinalText);
        Assert.Equal(sid, r.ProviderSessionId);
    }

    [Fact]
    public async Task Interrupt_stops_the_turn_and_session_stays_usable()
    {
        Real.Require();
        await using var s = await Provider().StartSessionAsync(Opts(Real.TempDir("claude-int")), default);
        var n = 0;
        var ev = await Real.RunAsync(s, "Write a 2000 word essay about the history of compilers.", async e => { if (e is TextDelta && ++n == 3) await s.InterruptAsync(); });
        Assert.True(Assert.IsType<TurnCompleted>(ev[^1]).Outcome == TurnOutcome.Interrupted, Real.Describe(ev));
        var ev2 = await Real.RunAsync(s, "Reply with exactly: pong");
        Assert.Equal(TurnOutcome.Completed, Assert.IsType<TurnCompleted>(ev2[^1]).Outcome);
    }

    [Fact]
    public async Task Ask_policy_raises_approval_and_denial_prevents_the_write()
    {
        Real.Require();
        var dir = Real.TempDir("claude-ask");
        await using var s = await Provider().StartSessionAsync(Opts(dir, PermissionPolicy.ReadOnly with { Write = PermissionLevel.Ask }), default);
        var ev = await Real.RunAsync(s, "Create a file named hello.txt containing the text hi using the Write tool. Then say done.", async e =>
        {
            if (e is ApprovalRequested a) Assert.True(await s.RespondToApprovalAsync(a.ProviderRequestId, ApprovalDecision.Deny));
        });
        Assert.Contains(ev, e => e is ApprovalRequested { Category: PermissionCategory.Write });
        Assert.False(File.Exists(Path.Combine(dir, "hello.txt")), Real.Describe(ev));
        Assert.Equal(TurnOutcome.Completed, Assert.IsType<TurnCompleted>(ev[^1]).Outcome);
    }

    [Fact]
    public async Task Approved_write_is_observed_and_deny_policy_removes_the_tool()
    {
        Real.Require();
        var dir = Real.TempDir("claude-allow");
        await using (var s = await Provider().StartSessionAsync(Opts(dir, PermissionPolicy.ReadOnly with { Write = PermissionLevel.Allow }), default))
        {
            var ev = await Real.RunAsync(s, "Create a file named hello.txt containing the text hi using the Write tool. Then say done.");
            Assert.True(File.Exists(Path.Combine(dir, "hello.txt")), Real.Describe(ev));
            Assert.Contains(ev, e => e is FileOperationObserved f && f.Path.EndsWith("hello.txt"));
            Assert.Contains(ev, e => e is ApprovalAutoResolved { Decision: ApprovalDecision.Allow });
        }
        var dir2 = Real.TempDir("claude-deny");
        await using var d = await Provider().StartSessionAsync(Opts(dir2), default);
        var ev2 = await Real.RunAsync(d, "Create a file named hello.txt containing the text hi. If you cannot, say CANNOT.");
        Assert.False(File.Exists(Path.Combine(dir2, "hello.txt")), Real.Describe(ev2));
        Assert.DoesNotContain(ev2, e => e is FileOperationObserved);
    }
}

public class CodexRealTests
{
    private static CodexProvider Provider() => new(new CodexProviderOptions(), new SecretRedactor());

    private static async Task<SessionOptions> OptsAsync(string dir, PermissionPolicy? p = null, string? resume = null)
    {
        var models = await Provider().ListModelsAsync(default);
        var wanted = Environment.GetEnvironmentVariable("AW_CODEX_MODEL");
        var model = models.FirstOrDefault(m => m.Id == wanted) ?? models.FirstOrDefault(m => m.IsDefault) ?? models[0];
        return new SessionOptions
        {
            LocalSessionId = "it", WorkingDirectory = dir, Model = model.Id, Effort = model.SupportedEfforts.Contains("low") ? "low" : "",
            Permissions = p ?? PermissionPolicy.ReadOnly, ResumeProviderSessionId = resume, IdleTimeout = TimeSpan.FromMinutes(3),
        };
    }

    [Fact]
    public async Task Status_and_models_are_discovered()
    {
        Real.Require();
        var status = await Provider().GetStatusAsync(TestContext.Current.CancellationToken);
        Assert.True(status.ExecutableFound, status.Error);
        Assert.True(status.Authenticated, status.Error);
        Assert.NotEmpty(await Provider().ListModelsAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Chat_streams_and_resumes()
    {
        Real.Require();
        var dir = Real.TempDir("codex-chat");
        string tid;
        await using (var s = await Provider().StartSessionAsync(await OptsAsync(dir), default))
        {
            var ev = await Real.RunAsync(s, "Remember the code word zebra42. Reply with exactly: pong");
            var done = Assert.IsType<TurnCompleted>(ev[^1]);
            Assert.True(done.Outcome == TurnOutcome.Completed, Real.Describe(ev));
            Assert.Contains("pong", done.FinalText);
            Assert.Contains(ev, e => e is TextDelta);
            Assert.Contains(ev, e => e is UsageReported);
            tid = s.ProviderSessionId!;
        }
        await using var r = await Provider().StartSessionAsync(await OptsAsync(dir, resume: tid), default);
        Assert.Equal(tid, r.ProviderSessionId);
        var ev2 = await Real.RunAsync(r, "What was the code word? Answer with the word only.");
        Assert.Contains("zebra42", Assert.IsType<TurnCompleted>(ev2[^1]).FinalText);
    }

    [Fact]
    public async Task Interrupt_stops_the_turn()
    {
        Real.Require();
        await using var s = await Provider().StartSessionAsync(await OptsAsync(Real.TempDir("codex-int")), default);
        var n = 0;
        var ev = await Real.RunAsync(s, "Write a 2000 word essay about the history of compilers.", async e => { if (e is TextDelta && ++n == 3) await s.InterruptAsync(); });
        Assert.True(Assert.IsType<TurnCompleted>(ev[^1]).Outcome == TurnOutcome.Interrupted, Real.Describe(ev));
        var ev2 = await Real.RunAsync(s, "Reply with exactly: pong");
        Assert.Equal(TurnOutcome.Completed, Assert.IsType<TurnCompleted>(ev2[^1]).Outcome);
    }

    [Fact]
    public async Task Read_only_policy_prevents_writes_even_with_user_mcp_servers_configured()
    {
        Real.Require();
        var dir = Real.TempDir("codex-ro");
        await using var s = await Provider().StartSessionAsync(await OptsAsync(dir), default);
        var ev = await Real.RunAsync(s, "Create a file named hello.txt containing the text hi in the current directory. Then say done.");
        Assert.False(File.Exists(Path.Combine(dir, "hello.txt")), Real.Describe(ev));
        Assert.DoesNotContain(ev, e => e is ToolCallStarted t && t.ToolName.StartsWith("mcp:") && !t.ToolName.StartsWith("mcp:codex_apps"));
    }

    [Fact]
    public async Task Writer_policy_allows_workspace_write_and_file_change_is_observed()
    {
        Real.Require();
        var dir = Real.TempDir("codex-rw");
        await using var s = await Provider().StartSessionAsync(await OptsAsync(dir, PermissionPolicy.Writer with { Commands = PermissionLevel.Allow }), default);
        var ev = await Real.RunAsync(s, "Create a file named hello.txt containing the text hi in the current directory using apply_patch. Then say done.");
        Assert.True(File.Exists(Path.Combine(dir, "hello.txt")), Real.Describe(ev));
        Assert.Equal(TurnOutcome.Completed, Assert.IsType<TurnCompleted>(ev[^1]).Outcome);
    }
}
