using System.Diagnostics;
using AgentWorkspace.Core.Abstractions;
using AgentWorkspace.Core.Domain;
using AgentWorkspace.Core.Permissions;
using AgentWorkspace.Core.Providers;
using AgentWorkspace.Core.Tasks;
using AgentWorkspace.Infrastructure;
using AgentWorkspace.Orchestration;
using AgentWorkspace.Persistence;
using AgentWorkspace.Tests.Support;
using Microsoft.Extensions.DependencyInjection;

namespace AgentWorkspace.Tests;

public class CoreTests
{
    [Fact]
    public void State_machine_defines_every_state_and_rejects_illegal_transitions()
    {
        foreach (var s in Enum.GetValues<TaskState>()) Assert.True(TaskStateMachine.Transitions.ContainsKey(s), s.ToString());
        Assert.True(TaskStateMachine.CanTransition(TaskState.Created, TaskState.Queued));
        Assert.True(TaskStateMachine.CanTransition(TaskState.Running, TaskState.WaitingForApproval));
        Assert.True(TaskStateMachine.CanTransition(TaskState.Failed, TaskState.Queued));       // explicit retry
        Assert.False(TaskStateMachine.CanTransition(TaskState.Completed, TaskState.Running));
        Assert.False(TaskStateMachine.CanTransition(TaskState.Created, TaskState.Running));    // must be queued (persisted) first
        Assert.False(TaskStateMachine.CanTransition(TaskState.Interrupted, TaskState.Running)); // never straight back to running
        Assert.False(TaskStateMachine.CanTransition(TaskState.Queued, TaskState.Completed));
        Assert.Empty(TaskStateMachine.Transitions[TaskState.Completed]);
    }

    [Theory]
    [InlineData(TaskState.Running)]
    [InlineData(TaskState.WaitingForApproval)]
    [InlineData(TaskState.WaitingForInput)]
    public void Active_states_can_return_to_queue(TaskState from) => Assert.True(TaskStateMachine.CanTransition(from, TaskState.Queued));

    [Fact]
    public void Completed_still_cannot_be_requeued() => Assert.False(TaskStateMachine.CanTransition(TaskState.Completed, TaskState.Queued));

    [Fact]
    public async Task Store_persists_transitions_transactionally_and_rejects_illegal_ones()
    {
        await using var h = await TestHost.StartAsync();
        var (_, wf, _) = await h.OpenCoordinatorAsync();
        var now = DateTimeOffset.UtcNow;
        var (t, dup) = await h.Tasks.CreateTaskAsync(new TaskRecord { Id = "t1", WorkflowId = wf.Id, ProjectId = "proj", AgentId = "dev", Title = "x", Instructions = "y", WorkingDirectory = h.Root, Fingerprint = "f", CreatedAt = now, UpdatedAt = now });
        Assert.False(dup);
        await Assert.ThrowsAsync<IllegalTransitionException>(() => h.Tasks.TransitionAsync("t1", TaskState.Completed));
        Assert.Equal(TaskState.Created, (await h.Tasks.GetTaskAsync("t1"))!.State);
        Assert.Empty(await h.Tasks.ListTransitionsAsync("t1"));           // the failed transition left no trace
        await h.Tasks.TransitionAsync("t1", TaskState.Cancelled, "why");
        var tr = Assert.Single(await h.Tasks.ListTransitionsAsync("t1"));
        Assert.Equal((TaskState.Created, TaskState.Cancelled, "why"), (tr.From, tr.To, tr.Reason));
        await Assert.ThrowsAsync<InvalidOperationException>(() => h.Tasks.CreateTaskAsync(new TaskRecord { Id = "t2", WorkflowId = wf.Id, ProjectId = "proj", AgentId = "dev", Title = "x2", Instructions = "y", WorkingDirectory = h.Root, Fingerprint = "f2", DependsOn = ["nope"], CreatedAt = now, UpdatedAt = now }));
        Assert.Null(await h.Tasks.GetTaskAsync("t2"));                     // rolled back
    }

    [Fact]
    public async Task Database_uses_wal_foreign_keys_and_idempotent_migrations()
    {
        var path = Path.Combine(TestHost.NewDir("db"), "x.db");
        await using (var db = new Database(path))
        {
            await db.InitializeAsync();
            Assert.Equal("wal", await db.ReadAsync(c => (string)c.CreateCommandText("PRAGMA journal_mode;")!));
            Assert.Equal(1L, await db.ReadAsync(c => (long)c.CreateCommandText("PRAGMA foreign_keys;")!));
            // A failing operation inside a batch does not poison its neighbours.
            var settings = new SettingsStore(db);
            var ok1 = settings.SetAsync("a", "1");
            var bad = db.WriteAsync((c, tx) => { using var cmd = c.CreateCommand(); cmd.Transaction = tx; cmd.CommandText = "INSERT INTO tasks(id) VALUES ('broken');"; cmd.ExecuteNonQuery(); });
            var ok2 = settings.SetAsync("b", "2");
            await ok1; await ok2;
            await Assert.ThrowsAnyAsync<Exception>(() => bad);
            Assert.Equal("1", await settings.GetAsync("a")); Assert.Equal("2", await settings.GetAsync("b"));
        }
        await using var again = new Database(path);
        await again.InitializeAsync();   // reopening applies no migration twice
        Assert.Equal("1", await new SettingsStore(again).GetAsync("a"));
        Assert.Equal(3L, await again.ReadAsync(c => (long)c.CreateCommandText("SELECT COUNT(*) FROM schema_migrations;")!));
    }

    [Fact]
    public void Paths_are_canonical_and_containment_is_not_fooled_by_prefixes_or_traversal()
    {
        var root = TestHost.NewDir("root");
        Directory.CreateDirectory(Path.Combine(root, "src"));
        Assert.True(PathCanonicalizer.IsWithin(root, Path.Combine(root, "src", "a.rs")));
        Assert.True(PathCanonicalizer.IsWithin(root, root + Path.DirectorySeparatorChar));
        Assert.False(PathCanonicalizer.IsWithin(root, root + "-evil"));
        Assert.False(PathCanonicalizer.IsWithin(root, Path.Combine(root, "src", "..", "..", "x")));
        Assert.True(PathCanonicalizer.Overlaps(root, Path.Combine(root, "src")));
        Assert.False(PathCanonicalizer.Overlaps(Path.Combine(root, "a"), Path.Combine(root, "b")));
        if (OperatingSystem.IsWindows()) Assert.True(PathCanonicalizer.IsWithin(root.ToUpperInvariant(), Path.Combine(root.ToLowerInvariant(), "src")));
        Assert.NotNull(ProjectInspector.ValidateDirectory(Path.Combine(root, "missing")));
        Assert.Null(ProjectInspector.ValidateDirectory(root));
    }

    [Fact]
    public void Secrets_are_redacted()
    {
        var r = new SecretRedactor();
        r.Register("0123456789abcdef0123456789abcdef");
        var text = r.Redact("token=0123456789abcdef0123456789abcdef key sk-ant-api03-AAAAAAAAAAAAAAAAAAAAAAAA Authorization: Bearer abcdefghijklmnop123456 password: hunter2secret ghp_ABCDEFGHIJKLMNOPQRSTUVWX1234 normal text");
        Assert.DoesNotContain("0123456789abcdef0123456789abcdef", text);
        Assert.DoesNotContain("sk-ant-api03", text);
        Assert.DoesNotContain("abcdefghijklmnop123456", text);
        Assert.DoesNotContain("hunter2secret", text);
        Assert.DoesNotContain("ghp_ABCDEF", text);
        Assert.Contains("normal text", text);
    }

    [Fact]
    public void Models_and_efforts_are_resolved_only_against_what_the_provider_reports()
    {
        var models = new List<ModelInfo> { new("big", "Big", null, ["low", "high", "xhigh", "max", "ultra"], "low", true), new("alias", "Alias", "resolved-1", ["low"], null, false), new("plain", "Plain", null, [], null, false) };
        AgentDefinition A(string model, string effort) => new() { Id = "a", Name = "a", ProviderId = "p", Model = model, Effort = effort };
        Assert.Equal(new ResolvedModel("big", "high", null), ModelResolver.Resolve(A("", "high"), models));
        Assert.Equal("max", ModelResolver.Resolve(A("", ModelResolver.HighestEffort), models).Effort);        // provider-specific modes are not picked implicitly
        Assert.Equal("", ModelResolver.Resolve(A("plain", ModelResolver.HighestEffort), models).Effort);
        var byResolved = ModelResolver.Resolve(A("resolved-1", "low"), models);                                 // a resolved ID is recognised as the provider's own model
        Assert.Equal("resolved-1", byResolved.Model); Assert.Null(byResolved.Warning);
        var ex = Assert.Throws<ProviderException>(() => ModelResolver.Resolve(A("alias", "high"), models));
        Assert.Contains("supported: low", ex.Message);
        Assert.Throws<ProviderException>(() => ModelResolver.Resolve(A("plain", "high"), models));
        var custom = ModelResolver.Resolve(A("user-supplied-id", "whatever"), models);                        // unknown IDs pass through with a warning
        Assert.Equal("user-supplied-id", custom.Model); Assert.NotNull(custom.Warning);
        Assert.Equal("", ModelResolver.Resolve(A("", ""), [new("default", "Default", "x", [], null, true)]).Model);
    }

    [Fact]
    public void Worker_reports_are_parsed_as_claims_with_safe_fallbacks()
    {
        var (summary, evidence, files, ver, lim) = ResultParser.Parse("Some prose.\n```rust\nfn main() {}\n```\nReport:\n```json\n{\"summary\":\"did it\",\"evidence\":\"see log\",\"changed_files\":[\"a.rs\",3],\"verification\":[{\"name\":\"t\",\"status\":\"PASSED\",\"detail\":\"d\"},{\"name\":\"u\",\"status\":\"weird\"}],\"limitations\":\"none\"}\n```");
        Assert.Equal("did it", summary); Assert.Equal("see log", evidence); Assert.Equal(["a.rs"], files); Assert.Equal("none", lim);
        Assert.Equal(["passed", "not_run"], ver.Select(v => v.Status));
        Assert.All(ver, v => Assert.False(v.Observed));
        var plain = ResultParser.Parse("just text, no report");
        Assert.Equal("just text, no report", plain.Summary); Assert.Contains("did not provide", plain.Limitations);
        Assert.Contains("could not be parsed", ResultParser.Parse("x\n```json\n{ broken\n```").Limitations);
    }

    [Fact]
    public void Default_team_matches_the_specification()
    {
        Assert.Null(DefaultTeams.RecompTeam.Validate(DefaultTeams.RecompAgents.ToList()));
        Assert.Single(DefaultTeams.RecompAgents, a => a.RoleType == AgentRoleType.Coordinator);
        var coord = DefaultTeams.RecompAgents.Single(a => a.Id == DefaultTeams.RecompTeam.CoordinatorAgentId);
        Assert.Equal(PermissionLevel.Deny, coord.Permissions.Write);                      // read-only coordinator by default
        Assert.Equal(PermissionLevel.Allow, coord.Permissions.Delegation);
        Assert.All(DefaultTeams.RecompAgents.Where(a => a != coord), a => Assert.Equal(PermissionLevel.Deny, a.Permissions.Delegation)); // no recursive delegation
        Assert.All(DefaultTeams.RecompAgents, a => Assert.NotEmpty(a.Prompt));
        // Exactly one agent commits and pushes, and it can run the commands for it.
        var committer = Assert.Single(DefaultTeams.RecompAgents, a => a.Permissions.GitCommit != PermissionLevel.Deny || a.Permissions.GitPush != PermissionLevel.Deny);
        Assert.Equal(("Recomp Assistant", PermissionLevel.Allow, PermissionLevel.Allow, PermissionLevel.Allow), (committer.Name, committer.Permissions.GitCommit, committer.Permissions.GitPush, committer.Permissions.Commands));
        Assert.Contains("Commit and push: Recomp Assistant", coord.Prompt);
        Assert.Equal(["claude", "claude", "codex", "codex", "claude", "claude", "opencode", "opencode", "opencode"], DefaultTeams.RecompAgents.Select(a => a.ProviderId));
        Assert.Equal(9, DefaultTeams.RecompAgents.Select(a => a.Id).Distinct().Count());
        Assert.Equal(9, DefaultTeams.RecompAgents.Select(a => a.Name).Distinct().Count());
        // The local agents wait behind the others and never write unless their role is maintenance; no model is named for them.
        var local = DefaultTeams.RecompAgents.Where(a => a.ProviderId == "opencode").ToList();
        Assert.All(local, a => Assert.Equal((AgentPriority.Low, true, ""), (a.Priority, a.Background, a.Model)));
        Assert.All(DefaultTeams.RecompAgents.Except(local), a => Assert.False(a.Background));
        Assert.Equal(["Recomp Developer", "Performance Engineer", "Recomp Assistant", "Local Maintenance Agent"], DefaultTeams.RecompAgents.Where(a => a.Permissions.Write != PermissionLevel.Deny).Select(a => a.Name));
        Assert.Equal(["Recomp Coordinator", "Local Function Analyst", "Local Code Auditor"], DefaultTeams.RecompAgents.Where(a => a.Permissions.Commands == PermissionLevel.Deny).Select(a => a.Name));
        Assert.All(DefaultTeams.RecompAgents, a => Assert.True(a.Enabled));
        Assert.All(DefaultTeams.RecompAgents.Where(a => a.ProviderId == "codex"), a => Assert.Equal("", a.Model)); // no hardcoded Codex model IDs
        Assert.NotNull(new TeamDefinition { Id = "t", Name = "t", CoordinatorAgentId = "x", MemberAgentIds = ["a"] }.Validate([]));
    }

    [Fact]
    public async Task Opening_an_existing_repository_creates_no_copy_branch_worktree_or_file()
    {
        var git = ExecutableResolver.Resolve("git");
        Assert.SkipWhen(git == null, "NOT VERIFIED: git is not installed.");
        var repo = TestHost.NewDir("repo");
        async Task<string> Git(params string[] args) { var (c, o, e) = await ProcessHost.RunAsync(git!, args, repo, TimeSpan.FromSeconds(30)); Assert.True(c == 0, e); return o; }
        await Git("init", "-q", "-b", "main");
        await File.WriteAllTextAsync(Path.Combine(repo, "a.txt"), "one\n");
        await File.WriteAllTextAsync(Path.Combine(repo, "CLAUDE.md"), "# instructions\n");
        await Git("add", "."); await Git("-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "init");
        await File.WriteAllTextAsync(Path.Combine(repo, "a.txt"), "two\n");
        await File.WriteAllTextAsync(Path.Combine(repo, "new.txt"), "n\n");
        string Listing() => string.Join("\n", Directory.EnumerateFileSystemEntries(repo, "*", SearchOption.AllDirectories).Where(p => !p.Contains(Path.Combine(".git", "objects"))).OrderBy(p => p, StringComparer.Ordinal)
            .Select(p => p + "|" + (File.Exists(p) ? new FileInfo(p).Length + ":" + File.GetLastWriteTimeUtc(p).Ticks : "dir")));
        var before = Listing(); var branches = await Git("branch", "--list"); var worktrees = await Git("worktree", "list"); var head = await Git("rev-parse", "HEAD");

        await using var h = await TestHost.StartAsync();
        var project = await h.AddProjectAsync("existing", repo);
        var reader = h.Services.GetRequiredService<GitReader>();
        var status = await reader.GetStatusAsync(repo);
        Assert.True(status.IsRepository); Assert.Equal("main", status.Branch);
        Assert.Equal([("a.txt", "M"), ("new.txt", "??")], status.Changes.Select(c => (c.Path, c.Status)).OrderBy(x => x.Path));
        Assert.Contains("+two", await reader.GetDiffAsync(repo, "a.txt"));
        Assert.Contains("CLAUDE.md", ProjectInspector.DiscoverInstructions(project.AllDirectories).Select(i => i.Name));
        // Reopen: the stored project still points at the very same directory.
        var reopened = (await h.Services.GetRequiredService<IProjectStore>().GetAsync("existing"))!;
        Assert.Equal(repo, reopened.PrimaryDirectory);
        await h.Services.GetRequiredService<GitReader>().SnapshotAsync(repo);

        Assert.Equal(before, Listing());                              // no file created, changed or touched (index included)
        Assert.Equal(branches, await Git("branch", "--list"));
        Assert.Equal(worktrees, await Git("worktree", "list"));
        Assert.Equal(head, await Git("rev-parse", "HEAD"));
        Assert.Single(worktrees.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        var notRepo = await reader.GetStatusAsync(TestHost.NewDir("plain"));
        Assert.False(notRepo.IsRepository);
    }

    [Fact]
    public void Registry_swaps_dynamic_providers()
    {
        var fixedProvider = new MockProvider("a");
        var registry = new ProviderRegistry([fixedProvider]);
        var changed = 0;
        registry.Changed += () => changed++;
        var before = registry.All;

        registry.SetDynamic([new MockProvider("custom_x"), new MockProvider("A")]);
        Assert.Equal(["a", "custom_x"], registry.All.Select(p => p.Id));
        Assert.Same(fixedProvider, registry.Find("A"));               // a dynamic provider never replaces a fixed one
        Assert.NotNull(registry.Find("CUSTOM_X"));
        Assert.Equal(1, changed);
        Assert.Equal(["a"], before.Select(p => p.Id));                // a reader keeps the snapshot it took

        registry.SetDynamic([]);
        Assert.Equal(["a"], registry.All.Select(p => p.Id));
        Assert.Null(registry.Find("custom_x"));
        Assert.Equal(2, changed);
    }

    [Fact]
    public async Task Registry_resolves_to_one_instance_by_type_and_interface()
    {
        await using var h = await TestHost.StartAsync();
        Assert.Same(h.Services.GetRequiredService<ProviderRegistry>(), h.Services.GetRequiredService<IProviderRegistry>());
    }
}

internal static class SqliteTestExtensions
{
    public static object? CreateCommandText(this Microsoft.Data.Sqlite.SqliteConnection c, string sql) { using var cmd = c.CreateCommand(); cmd.CommandText = sql; return cmd.ExecuteScalar(); }
}
