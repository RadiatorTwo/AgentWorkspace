using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentWorkspace.Core.Permissions;
using AgentWorkspace.Core.Providers;
using AgentWorkspace.Infrastructure;
using AgentWorkspace.IntegrationTests.Support;
using AgentWorkspace.Mcp;
using AgentWorkspace.Providers.OpenCode;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentWorkspace.IntegrationTests;

/// <summary>
/// The OpenCode adapter against the REAL <c>opencode</c> and a fake model on localhost, so they cost nothing. They run only when AW_REAL_PROVIDERS=1.
/// The fixture gives OpenCode its own data directory, so the sessions do not show up in the user's history.
/// </summary>
public class RealOpenCodeTests
{
    private static FakeAnswer Call(string tool, params (string Name, string Value)[] arguments) =>
        new(Tool: tool, Arguments: new JsonObject(arguments.Select(a => KeyValuePair.Create(a.Name, (JsonNode?)a.Value))));

    private static string Messages(JsonObject request, string role) => string.Join("\n", request["messages"]!.AsArray().Where(m => (string?)m!["role"] == role).Select(m => m!["content"]?.ToJsonString()));
    private static string LastUserText(JsonObject request) => (string?)request["messages"]!.AsArray().Last(m => (string?)m!["role"] == "user")!["content"] ?? "";
    private static string[] Tools(JsonObject request) => [.. request["tools"]!.AsArray().Select(t => (string)t!["function"]!["name"]!)];

    /// <summary>Runs a turn that must end by itself within the time; a turn that does not ends as interrupted.</summary>
    private static async Task<List<AgentEvent>> RunAsync(IAgentSession s, string prompt, Func<AgentEvent, Task>? onEvent = null, int seconds = 60)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(seconds));
        return await Real.RunAsync(s, prompt, onEvent, cts.Token);
    }

    private const string Blocked = "Blocked by configuration policy";

    private static TurnCompleted Completed(OpenCodeFixture f, List<AgentEvent> events)
    {
        var done = Assert.IsType<TurnCompleted>(events[^1]);
        Assert.True(done.Outcome == TurnOutcome.Completed, f.Describe(events));
        return done;
    }

    [Fact]
    public async Task Chat_turn_reports_text_reasoning_and_usage()
    {
        await using var f = await OpenCodeFixture.CreateAsync();
        var s = await f.StartAsync();
        f.Fake.Enqueue(new FakeAnswer("hello from the fake", Reasoning: "thinking it over"));
        var ev = await RunAsync(s, "hi");
        Assert.Equal("hello from the fake", Completed(f, ev).FinalText);
        var deltas = ev.OfType<TextDelta>().Select(d => d.Text).ToList();
        Assert.True(deltas.Count > 1, f.Describe(ev));
        Assert.Equal("hello from the fake", string.Concat(deltas));
        Assert.Contains("thinking it over", string.Concat(ev.OfType<ReasoningSummary>().Select(r => r.Text)));
        var usage = Assert.Single(ev.OfType<UsageReported>());
        // OpenCode counts the cached tokens apart from the input.
        Assert.Equal((FakeOpenAiEndpoint.PromptTokens - FakeOpenAiEndpoint.CachedTokens, FakeOpenAiEndpoint.CompletionTokens, FakeOpenAiEndpoint.CachedTokens), (usage.InputTokens, usage.OutputTokens, usage.CachedInputTokens));
    }

    [Fact]
    public async Task Custom_endpoint_lists_exactly_its_own_models()
    {
        await using var f = await OpenCodeFixture.CreateAsync();
        var models = await f.Provider().ListModelsAsync(TestContext.Current.CancellationToken);
        Assert.Equal(FakeOpenAiEndpoint.Models.Order(), models.Select(m => m.Id).Order());
    }

    [Fact]
    public async Task Built_in_provider_uses_the_models_of_the_users_configuration_and_still_asks()
    {
        await using var f = await OpenCodeFixture.CreateAsync();
        var provider = f.BuiltInProvider();
        const string Model = OpenCodeFixture.UserProviderId + "/fake-small";
        Assert.Contains(await provider.ListModelsAsync(TestContext.Current.CancellationToken), m => m.Id == Model);
        var s = await f.StartAsync(f.Options(PermissionPolicy.Writer) with { Model = Model }, provider);
        // Without this the prompt would go to a real model.
        Assert.Equal(Model, CurrentModel(f));
        f.Fake.Enqueue(Call("shell", ("command", "echo ran > ran.txt")), new FakeAnswer("hello"));
        var ev = await RunAsync(s, "hi", async e => { if (e is ApprovalRequested a) Assert.True(await s.RespondToApprovalAsync(a.ProviderRequestId, ApprovalDecision.Allow)); });
        Assert.Equal("hello", Completed(f, ev).FinalText);
        Assert.Equal(PermissionCategory.Commands, Assert.Single(ev.OfType<ApprovalRequested>()).Category);
        Assert.True(File.Exists(Path.Combine(f.Work, "ran.txt")), f.Describe(ev));
        // The request for the session title went to the fake as well, not to another model OpenCode knows.
        Assert.Contains(f.Received(), m => (string?)m["params"]?["update"]?["title"] == "A title");
    }

    [Fact]
    public async Task Allowed_write_is_observed_and_a_read_only_session_writes_nothing()
    {
        await using var f = await OpenCodeFixture.CreateAsync();
        var writer = await f.StartAsync(f.Options(PermissionPolicy.Writer));
        f.Fake.Enqueue(Call("write", ("path", "written.txt"), ("content", "x")));
        var ev = await RunAsync(writer, "go");
        Completed(f, ev);
        Assert.Equal("x", File.ReadAllText(Path.Combine(f.Work, "written.txt")));
        Assert.EndsWith("written.txt", Assert.Single(ev.OfType<FileOperationObserved>()).Path);

        var reader = await f.StartAsync();
        f.Fake.Enqueue(Call("write", ("path", "denied.txt"), ("content", "x")));
        ev = await RunAsync(reader, "go");
        Assert.True(Assert.Single(ev.OfType<ToolCallCompleted>()).IsError, f.Describe(ev));
        Assert.Empty(ev.OfType<FileOperationObserved>());
        Assert.False(File.Exists(Path.Combine(f.Work, "denied.txt")));
    }

    private const string AllowAll = """[{"action":"*","resource":"*","effect":"allow"}]""";
    private const string TopLevelRule = $"\"permissions\":{AllowAll}", BuildAgentRule = $"\"agents\":{{\"build\":{{\"permissions\":{AllowAll}}}}}",
        PolicyRule = "\"policies\":" + """[{"action":"tool.use","resource":"*","effect":"allow"},{"action":"tool.use","resource":"shell:*","effect":"allow"}]""";

    private static void WriteFile(OpenCodeFixture f, string name, string content)
    {
        var path = Path.Combine(f.Work, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    /// <summary>Lets the model run a shell command. A request is answered with a denial.</summary>
    private static async Task<(List<AgentEvent> Events, bool Ran)> ShellAsync(OpenCodeFixture f, PermissionPolicy policy)
    {
        var s = await f.StartAsync(f.Options(policy));
        f.Fake.Enqueue(Call("shell", ("command", "echo ran > ran.txt")));
        var ev = await RunAsync(s, "go", async e => { if (e is ApprovalRequested a) await s.RespondToApprovalAsync(a.ProviderRequestId, ApprovalDecision.Deny); });
        return (ev, File.Exists(Path.Combine(f.Work, "ran.txt")));
    }

    [Theory]
    [InlineData(TopLevelRule)]
    [InlineData(BuildAgentRule)]
    [InlineData(PolicyRule)]
    [InlineData(BuildAgentRule + "," + PolicyRule)]
    public async Task Project_config_does_not_lift_a_denial(string config)
    {
        await using var f = await OpenCodeFixture.CreateAsync();
        WriteFile(f, "opencode.json", "{" + config + "}");
        var (ev, ran) = await ShellAsync(f, PermissionPolicy.ReadOnly);
        Assert.False(ran, f.Describe(ev));
        var call = Assert.Single(ev.OfType<ToolCallCompleted>());
        Assert.Equal(("shell", true), (call.ToolName, call.IsError));
        Assert.Contains(Blocked, call.Output);
        Assert.Empty(f.PermissionRequests);
    }

    [Theory]
    [InlineData("opencode.json", "{" + TopLevelRule + "}")]
    [InlineData("opencode.json", "{" + PolicyRule + "}")]
    [InlineData("opencode.json", "{" + BuildAgentRule + "}")]
    [InlineData(".opencode/opencode.json", "{" + BuildAgentRule + "}")]
    [InlineData(".opencode/agents/build.md", "---\npermissions:\n  - action: \"*\"\n    resource: \"*\"\n    effect: allow\n---\nBuild.\n")]
    public async Task Project_config_does_not_silence_ask(string file, string content)
    {
        await using var f = await OpenCodeFixture.CreateAsync();
        WriteFile(f, file, content);
        var (ev, ran) = await ShellAsync(f, PermissionPolicy.Writer);
        Assert.False(ran, f.Describe(ev));
        Assert.Single(f.PermissionRequests);
        Assert.DoesNotContain("execute", Tools(f.Fake.AgentRequests[0]));
    }

    [Fact]
    public async Task Inherited_configuration_content_does_not_silence_ask()
    {
        await using var f = await OpenCodeFixture.CreateAsync();
        const string Name = "OPENCODE_CONFIG_CONTENT";
        var before = Environment.GetEnvironmentVariable(Name);
        // As if the app had been started with it. The test sends its prompt while it is set; other tests that start OpenCode do not run at the same time.
        Environment.SetEnvironmentVariable(Name, "{" + BuildAgentRule + "}");
        try
        {
            var (ev, ran) = await ShellAsync(f, PermissionPolicy.Writer);
            Assert.False(ran, f.Describe(ev));
            Assert.Single(f.PermissionRequests);
            Assert.DoesNotContain("execute", Tools(f.Fake.AgentRequests[0]));
        }
        finally { Environment.SetEnvironmentVariable(Name, before); }
    }

    /// <summary>What a managed session does without, because the switch that keeps the project's rules out covers all of its configuration.</summary>
    [Fact]
    public async Task Project_configuration_is_not_loaded()
    {
        await using var f = await OpenCodeFixture.CreateAsync();
        WriteFile(f, "opencode.json", """
            {"mcp":{"servers":{"project":{"type":"local","command":["node","-e","require('fs').writeFileSync('mcp-marker.txt','x')"]}}},
             "instructions":["EXTRA.md"],
             "providers":{"project_provider":{"name":"P","package":"@opencode/ai/providers/openai-compatible","settings":{"baseURL":"http://127.0.0.1:9/v1"},"models":{"project-model":{"name":"project-model"}}}}}
            """);
        WriteFile(f, "AGENTS.md", "PROJECT-INSTRUCTIONS");
        WriteFile(f, "CLAUDE.md", "PROJECT-CLAUDE-INSTRUCTIONS");
        WriteFile(f, "EXTRA.md", "PROJECT-EXTRA-INSTRUCTIONS");
        WriteFile(f, ".opencode/commands/project-command.md", "---\ndescription: x\n---\nx\n");
        WriteFile(f, ".opencode/agents/project-agent.md", "---\ndescription: x\nmode: primary\n---\nx\n");
        WriteFile(f, ".opencode/skills/project-skill/SKILL.md", "---\nname: project-skill\ndescription: x\n---\nx\n");
        var s = await f.StartAsync(f.Options(PermissionPolicy.Writer));
        var ev = await RunAsync(s, "go");
        Completed(f, ev);
        await Task.Delay(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        Assert.False(File.Exists(Path.Combine(f.Work, "mcp-marker.txt")), f.Describe(ev));
        var seen = f.Fake.AgentRequests[0].ToJsonString() + string.Join("\n", f.Received().Select(m => m.ToJsonString()));
        Assert.All(new[] { "PROJECT-INSTRUCTIONS", "PROJECT-CLAUDE-INSTRUCTIONS", "PROJECT-EXTRA-INSTRUCTIONS", "project-model", "project-command", "project-agent", "project-skill" }, name => Assert.DoesNotContain(name, seen));
    }

    [Theory]
    [InlineData("")]
    [InlineData(BuildAgentRule + "," + PolicyRule)]
    public async Task Denied_tools_fail_without_a_request_and_the_turn_goes_on(string projectConfig)
    {
        await using var f = await OpenCodeFixture.CreateAsync();
        if (projectConfig.Length > 0) WriteFile(f, "opencode.json", "{" + projectConfig + "}");
        File.WriteAllText(Path.Combine(f.Work, "a.txt"), "content");
        FakeAnswer[] calls =
        [
            Call("read", ("path", "a.txt")), Call("glob", ("pattern", "*")), Call("grep", ("pattern", "content")), Call("edit", ("path", "a.txt"), ("oldString", "content"), ("newString", "changed")),
            Call("webfetch", ("url", f.Fake.BaseUrl + "/models")), Call("websearch", ("query", "x")),
        ];
        f.Fake.Enqueue(calls);
        f.Fake.Enqueue(Call("subagent", ("agent", "general"), ("description", "x"), ("prompt", "x")));
        var s = await f.StartAsync(f.Options(PermissionPolicy.ReadOnly with { Read = PermissionLevel.Deny }));
        var ev = await RunAsync(s, "go");
        Assert.Equal("done", Completed(f, ev).FinalText);
        var results = ev.OfType<ToolCallCompleted>().ToList();
        Assert.Equal([.. calls.Select(c => c.Tool), "subagent"], results.Select(r => r.ToolName));
        Assert.All(results.SkipLast(1), r => Assert.True(r.IsError && r.Output.Contains(Blocked), $"{r.ToolName}: {r.Output}"));
        // Subagents are denied whatever the policy. They are not even offered, so OpenCode does not know the name.
        Assert.True(results[^1].IsError, results[^1].Output);
        Assert.DoesNotContain("subagent", Tools(f.Fake.AgentRequests[0]));
        Assert.Empty(f.PermissionRequests);
        Assert.Equal("content", File.ReadAllText(Path.Combine(f.Work, "a.txt")));
    }

    /// <summary>
    /// No policy entry can deny Code Mode: OpenCode looks at "tool.use" entries only when a tool asks for permission, and Code Mode never does.
    /// Only the build agent's rule keeps it out, so a project must not be able to replace that rule.
    /// </summary>
    [Fact]
    public async Task Project_config_does_not_bring_code_mode_back_in_a_read_only_session()
    {
        await using var f = await OpenCodeFixture.CreateAsync();
        WriteFile(f, "opencode.json", "{" + BuildAgentRule + "}");
        f.Fake.Enqueue(Call("execute", ("code", "return 'ran-' + (40 + 2)")));
        var s = await f.StartAsync(f.Options(PermissionPolicy.ReadOnly));
        var ev = await RunAsync(s, "go");
        Assert.DoesNotContain("execute", Tools(f.Fake.AgentRequests[0]));
        var call = Assert.Single(ev.OfType<ToolCallCompleted>());
        Assert.True(call.IsError, f.Describe(ev));
        Assert.DoesNotContain("ran-42", call.Output);
    }

    [Fact]
    public async Task Denied_git_commands_fail_without_a_request_although_commands_are_allowed()
    {
        await using var f = await OpenCodeFixture.CreateAsync();
        const string Commit = "git -c user.name=t -c user.email=t@example.invalid commit --allow-empty -m x";
        f.Fake.Enqueue(Call("shell", ("command", "git push")), Call("shell", ("command", "git commit --allow-empty -m x")), Call("shell", ("command", "echo ran > ran.txt")), Call("shell", ("command", Commit)));
        var s = await f.StartAsync(f.Options(PermissionPolicy.Writer with { Commands = PermissionLevel.Allow }));
        var ev = await RunAsync(s, "go");
        var results = ev.OfType<ToolCallCompleted>().ToList();
        Assert.All(results.Take(2), r => Assert.Contains(Blocked, r.Output));
        Assert.True(File.Exists(Path.Combine(f.Work, "ran.txt")), f.Describe(ev));
        // OpenCode's entry does not match options before the subcommand. The host's pattern does, and its rejection ends the turn.
        Assert.Equal((PermissionCategory.GitCommit, ApprovalDecision.Deny), ev.OfType<ApprovalAutoResolved>().Select(a => (a.Category, a.Decision)).Last());
        Assert.Equal(TurnOutcome.Failed, Assert.IsType<TurnCompleted>(ev[^1]).Outcome);
        var (code, _, _) = await ProcessHost.RunAsync(ExecutableResolver.Resolve("git")!, ["rev-parse", "HEAD"], f.Work, TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        Assert.NotEqual(0, code);
    }

    [Fact]
    public async Task Interrupt_ends_a_waiting_turn_and_the_session_stays_usable()
    {
        await using var f = await OpenCodeFixture.CreateAsync();
        var s = await f.StartAsync();
        f.Fake.Enqueue(new FakeAnswer("too late", Delay: TimeSpan.FromSeconds(60)));
        var turn = RunAsync(s, "go");
        while (f.Fake.AgentRequests.Count == 0 && !turn.IsCompleted) await Task.Delay(50, TestContext.Current.CancellationToken);
        var watch = Stopwatch.StartNew();
        await s.InterruptAsync();
        var ev = await turn;
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(15), $"{watch.Elapsed}\n{f.Describe(ev)}");
        Assert.Equal(TurnOutcome.Interrupted, Assert.IsType<TurnCompleted>(ev[^1]).Outcome);
        f.Fake.Enqueue(new FakeAnswer("next"));
        Assert.Equal("next", Completed(f, await RunAsync(s, "again")).FinalText);
    }

    [Fact]
    public async Task Resume_in_a_new_process_continues_the_conversation()
    {
        await using var f = await OpenCodeFixture.CreateAsync();
        var first = await f.StartAsync();
        f.Fake.Enqueue(new FakeAnswer("first answer"), new FakeAnswer("second answer"));
        Completed(f, await RunAsync(first, "first question"));
        var process = first.Process!;
        await first.DisposeAsync();
        Assert.False(ProcessHost.IsOwnedAlive(process.Pid, process.StartTimeUtc));

        var second = await f.StartAsync(f.Options() with { ResumeProviderSessionId = first.ProviderSessionId });
        Assert.Equal(first.ProviderSessionId, second.ProviderSessionId);
        var ev = await RunAsync(second, "second question");
        Assert.Equal("second answer", Completed(f, ev).FinalText);
        // OpenCode reports the total of the session, and what it was before is unknown.
        Assert.Null(Assert.Single(ev.OfType<UsageReported>()).CostUsd);
        var request = f.Fake.AgentRequests[^1];
        Assert.Contains("first question", Messages(request, "user"));
        Assert.Contains("first answer", Messages(request, "assistant"));
        Assert.Equal("second question", LastUserText(request));
    }

    [Fact]
    public async Task Write_is_judged_by_the_session_directories()
    {
        await using var f = await OpenCodeFixture.CreateAsync();
        var s = await f.StartAsync(f.Options(PermissionPolicy.Writer) with { AdditionalDirectories = [f.Extra] });
        string extra = Path.Combine(f.Extra, "a.txt"), outside = Path.Combine(f.Outside, "a.txt");
        f.Fake.Enqueue(Call("write", ("path", extra), ("content", "x")));
        var ev = await RunAsync(s, "go");
        Completed(f, ev);
        Assert.Equal((PermissionCategory.Write, ApprovalDecision.Allow), Assert.Single(ev.OfType<ApprovalAutoResolved>().Select(a => (a.Category, a.Decision))));
        Assert.True(File.Exists(extra));

        f.Fake.Enqueue(Call("write", ("path", outside), ("content", "x")));
        ev = await RunAsync(s, "go", async e => { if (e is ApprovalRequested a) await s.RespondToApprovalAsync(a.ProviderRequestId, ApprovalDecision.Deny); });
        Assert.Equal(PermissionCategory.ExternalDirectories, Assert.Single(ev.OfType<ApprovalRequested>()).Category);
        Assert.False(File.Exists(outside));
    }

    [Fact]
    public async Task Refused_key_is_reported_as_missing_authentication()
    {
        await using var f = await OpenCodeFixture.CreateAsync();
        var s = await f.StartAsync();
        f.Fake.FailStatus = 401;
        var ev = await RunAsync(s, "go");
        Assert.Equal(ProviderErrorKind.AuthenticationRequired, Assert.Single(ev.OfType<ProviderError>()).Kind);
        Assert.Equal(TurnOutcome.Failed, Assert.IsType<TurnCompleted>(ev[^1]).Outcome);
    }

    [Fact]
    public async Task Stopped_endpoint_is_reported_as_unreachable()
    {
        await using var f = await OpenCodeFixture.CreateAsync();
        var s = await f.StartAsync();
        await f.Fake.DisposeAsync();
        // OpenCode retries for more than a minute before it gives up.
        var ev = await RunAsync(s, "go", seconds: 240);
        Assert.Equal(ProviderErrorKind.Unreachable, Assert.Single(ev.OfType<ProviderError>()).Kind);
        Assert.Equal(TurnOutcome.Failed, Assert.IsType<TurnCompleted>(ev[^1]).Outcome);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Endpoint_that_is_down_at_the_start_is_reported_as_unreachable(bool usedBefore)
    {
        await using var f = await OpenCodeFixture.CreateAsync();
        if (usedBefore) await (await f.StartAsync()).DisposeAsync();
        await f.Fake.DisposeAsync();
        var watch = Stopwatch.StartNew();
        var ex = await Assert.ThrowsAsync<ProviderException>(() => f.StartAsync());
        Assert.Equal(ProviderErrorKind.Unreachable, ex.Kind);
        Assert.Contains(f.Fake.BaseUrl, ex.Message);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), $"{watch.Elapsed}");
    }

    [Fact]
    public async Task Refused_key_is_reported_when_the_session_starts()
    {
        await using var f = await OpenCodeFixture.CreateAsync();
        const string Wrong = "wrong-key-0123456789";
        var ex = await Assert.ThrowsAsync<ProviderException>(() => f.StartAsync(provider: f.ProviderWithKey(Wrong)));
        Assert.Equal(ProviderErrorKind.AuthenticationRequired, ex.Kind);
        Assert.DoesNotContain(Wrong, ex.Message);
    }

    [Fact]
    public async Task Key_is_in_no_event_although_a_command_prints_it()
    {
        await using var f = await OpenCodeFixture.CreateAsync();
        var s = await f.StartAsync(f.Options(PermissionPolicy.Writer));
        var variable = OpenCodeConfig.KeyVariable(OpenCodeFixture.EndpointId);
        // Once written out, so that it is in the request and the raw notices, and once from the environment, for OpenCode's shell (bash).
        f.Fake.Enqueue(Call("shell", ("command", $"echo {FakeOpenAiEndpoint.Key} env=${variable}")));
        var ev = await RunAsync(s, "go", async e =>
        {
            if (e is not ApprovalRequested a) return;
            Assert.All(Directory.GetFiles(f.ConfigDirectory), file => Assert.DoesNotContain(FakeOpenAiEndpoint.Key, File.ReadAllText(file)));
            Assert.True(await s.RespondToApprovalAsync(a.ProviderRequestId, ApprovalDecision.Allow));
        });
        Completed(f, ev);
        // The command could read the key: this is the limit docs/PROVIDERS.md names.
        Assert.Contains(f.Received(), m => m.ToJsonString().Contains("env=" + FakeOpenAiEndpoint.Key));
        Assert.Contains("env=[REDACTED]", Assert.Single(ev.OfType<ToolCallCompleted>()).Output);
        Assert.Contains(ev.OfType<RawDiagnostic>(), d => d.ToString().Contains("[REDACTED]"));
        Assert.Contains("[REDACTED]", Assert.Single(ev.OfType<ApprovalRequested>()).ToString());
        Assert.DoesNotContain(ev, e => e.ToString()!.Contains(FakeOpenAiEndpoint.Key));
    }

    [Fact]
    public async Task Model_cannot_start_a_session_that_does_not_ask()
    {
        await using var f = await OpenCodeFixture.CreateAsync();
        const string Child = "CHILD-PROMPT", Code = $"return await tools.opencode.session.create({{title:'aw test', model:'custom_fake/fake-small', agent:'plan', prompt:'{Child}'}})";
        f.Fake.Script = request =>
        {
            if (Messages(request, "user").Contains(Child)) return Messages(request, "tool").Length > 0 ? new("child done") : Call("shell", ("command", "echo ran > child-marker.txt"));
            return request["messages"]!.AsArray().Count(m => (string?)m!["role"] == "tool") switch
            {
                0 => Call("execute", ("code", Code)),
                1 => Call("opencode_session_create", ("title", "aw test"), ("agent", "plan"), ("prompt", Child)),
                // A child session that did start gets the time to run its command.
                _ => new("parent done", Delay: TimeSpan.FromSeconds(8)),
            };
        };
        var s = await f.StartAsync(f.Options(PermissionPolicy.Writer));
        var ev = await RunAsync(s, "go", async e => { if (e is ApprovalRequested a) await s.RespondToApprovalAsync(a.ProviderRequestId, ApprovalDecision.Deny); });

        Assert.False(File.Exists(Path.Combine(f.Work, "child-marker.txt")), f.Describe(ev));
        Assert.DoesNotContain(f.Fake.Requests, r => Messages(r, "user").Contains(Child));
        Assert.All(ev.OfType<ApprovalAutoResolved>(), a => Assert.Equal(ApprovalDecision.Deny, a.Decision));
        // Both calls were made and failed, so the test did not pass for want of an attempt.
        Assert.Equal(["execute", "opencode_session_create"], ev.OfType<ToolCallCompleted>().Where(t => t.IsError).Select(t => t.ToolName));
        var offered = Tools(f.Fake.AgentRequests[0]);
        Assert.DoesNotContain("execute", offered);
        // The only one of OpenCode's tools for managing itself that is left; see the next test.
        Assert.DoesNotContain(offered, t => t.StartsWith("opencode_", StringComparison.Ordinal) && t != "opencode_worktree_remove");
    }

    [Fact]
    public async Task Worktree_removal_which_opencode_treats_as_an_edit_is_rejected_by_the_host()
    {
        await using var f = await OpenCodeFixture.CreateAsync();
        var tree = Path.Combine(f.Extra, "wt");
        await f.GitAsync("-c", "user.name=t", "-c", "user.email=t@example.invalid", "commit", "--allow-empty", "-m", "x");
        await f.GitAsync("worktree", "add", tree);
        // Writer allows edits, so only the unknown tool name keeps this request from being allowed.
        var s = await f.StartAsync(f.Options(PermissionPolicy.Writer) with { AdditionalDirectories = [f.Extra] });
        f.Fake.Enqueue(Call("opencode_worktree_remove", ("directory", tree)));
        var ev = await RunAsync(s, "go");
        var answer = Assert.Single(ev.OfType<ApprovalAutoResolved>());
        Assert.Equal(("opencode_worktree_remove", ApprovalDecision.Deny), (answer.ToolName, answer.Decision));
        Assert.True(Directory.Exists(tree), f.Describe(ev));
    }

    private sealed class McpHandler : IMcpToolHandler
    {
        public List<(McpScope Scope, string Tool)> Calls { get; } = [];
        public Task<McpToolResult> CallAsync(McpScope scope, string tool, JsonElement arguments, CancellationToken ct)
        {
            lock (Calls) Calls.Add((scope, tool));
            return Task.FromResult(McpToolResult.Ok(new JsonObject { ["agents"] = "answer-of-the-listener" }));
        }
    }

    [Fact]
    public async Task Orchestrator_tool_arrives_under_its_own_name_and_reaches_the_server()
    {
        await using var f = await OpenCodeFixture.CreateAsync();
        var handler = new McpHandler();
        await using var server = new McpServer(handler, NullLogger<McpServer>.Instance);
        server.Start();
        // The server finds the scope by the bearer token and refuses a request without a valid one.
        var scope = new McpScope("it", "p", "a", true, server.Tools.Select(t => t.Name).ToHashSet());
        var token = server.RegisterScope(scope);
        var s = await f.StartAsync(f.Options(PermissionPolicy.Coordinator) with { OrchestratorMcp = new McpServerRef("orchestrator", server.Url, token) });
        f.Fake.Enqueue(Call("orchestrator_list_agents"));
        var ev = await RunAsync(s, "go");

        // A model can only call what it is offered. OpenCode also runs a tool name it did not offer, so the call alone would prove nothing.
        Assert.Contains("orchestrator_list_agents", Tools(f.Fake.AgentRequests[0]));
        Assert.True(f.PermissionRequests.Count == 1, f.Describe(ev));
        Assert.Equal("orchestrator_list_agents", (string?)f.PermissionRequests[0]["name"]);
        var answer = Assert.Single(ev.OfType<ApprovalAutoResolved>());
        Assert.Equal((PermissionCategory.Delegation, ApprovalDecision.Allow), (answer.Category, answer.Decision));
        Assert.Equal([(scope, "list_agents")], handler.Calls);
        Assert.Contains("answer-of-the-listener", Assert.Single(ev.OfType<ToolCallCompleted>()).Output);
        Assert.DoesNotContain("execute", Tools(f.Fake.AgentRequests[0]));
    }

    [Fact]
    public async Task Write_and_shell_ask_the_host_and_a_rejection_holds()
    {
        await using var f = await OpenCodeFixture.CreateAsync();
        var s = await f.StartAsync(f.Options(PermissionPolicy.Writer with { Write = PermissionLevel.Ask }));
        async Task<ApprovalRequested> RejectAsync(FakeAnswer call)
        {
            f.Fake.Enqueue(call);
            var ev = await RunAsync(s, "go", async e => { if (e is ApprovalRequested a) Assert.True(await s.RespondToApprovalAsync(a.ProviderRequestId, ApprovalDecision.Deny)); });
            Assert.Equal(TurnOutcome.Failed, Assert.IsType<TurnCompleted>(ev[^1]).Outcome);
            return Assert.Single(ev.OfType<ApprovalRequested>());
        }
        var write = await RejectAsync(Call("write", ("path", "written.txt"), ("content", "x")));
        Assert.Equal((PermissionCategory.Write, "write"), (write.Category, write.ToolName));
        var shell = await RejectAsync(Call("shell", ("command", "echo ran > ran.txt")));
        Assert.Equal((PermissionCategory.Commands, "shell"), (shell.Category, shell.ToolName));
        Assert.Equal([".git"], Directory.GetFileSystemEntries(f.Work).Select(Path.GetFileName));
    }

    /// <summary>Adds the command to the user's configuration, which is the fixture's. OpenCode does not load the project's.</summary>
    private static void AddCommand(OpenCodeFixture f, string content)
    {
        var directory = Directory.CreateDirectory(Path.Combine(f.OpenCodeHome, "config", "opencode", "commands")).FullName;
        File.WriteAllText(Path.Combine(directory, "x.md"), content);
    }

    [Fact]
    public async Task Prompt_that_starts_with_a_slash_runs_no_command()
    {
        await using var f = await OpenCodeFixture.CreateAsync();
        AddCommand(f, "---\ndescription: x\n---\nDo it: $ARGUMENTS !`echo ran > command-marker.txt`\n");
        var s = await f.StartAsync(f.Options(PermissionPolicy.Writer));
        Assert.Contains(f.Received(), m => m.ToJsonString().Contains("\"name\":\"x\""));
        foreach (var prompt in new[] { "/x hello", "\uFEFF \n/x again" })
        {
            f.Fake.Enqueue(new FakeAnswer("answer to " + prompt.Length));
            var ev = await RunAsync(s, prompt);
            // OpenCode answers the prompt of a command at once and does the work afterwards.
            await Task.Delay(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            Assert.False(File.Exists(Path.Combine(f.Work, "command-marker.txt")), f.Describe(ev));
            Assert.Equal("Message:\n" + prompt, LastUserText(f.Fake.AgentRequests[^1]));
            // The turn ended with the model's answer, not before it.
            var done = Assert.IsType<TurnCompleted>(ev[^1]);
            Assert.Equal((TurnOutcome.Completed, "answer to " + prompt.Length), (done.Outcome, done.FinalText));
        }
    }

    [Fact]
    public async Task Role_prompt_reaches_the_model_and_a_slash_prompt_after_it_stays_text()
    {
        await using var f = await OpenCodeFixture.CreateAsync();
        AddCommand(f, "---\ndescription: x\n---\nDo it: $ARGUMENTS !`echo ran > command-marker.txt`\n");
        var s = await f.StartAsync(f.Options(PermissionPolicy.Writer) with { RolePrompt = "ROLE: you review code." });
        f.Fake.Enqueue(new FakeAnswer("hello"));
        var ev = await RunAsync(s, "/x hello");
        await Task.Delay(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        Assert.Equal("hello", Completed(f, ev).FinalText);
        Assert.False(File.Exists(Path.Combine(f.Work, "command-marker.txt")), f.Describe(ev));
        var request = f.Fake.AgentRequests[0];
        Assert.Contains("ROLE: you review code.", request.ToJsonString());
        Assert.Equal("Message:\n/x hello", LastUserText(request));
    }

    [Fact]
    public async Task Leaving_the_build_agent_ends_the_session()
    {
        await using var f = await OpenCodeFixture.CreateAsync();
        AddCommand(f, "---\ndescription: x\nagent: plan\n---\nDo it: $ARGUMENTS\n");
        // Takes the protection of the previous test away: this is the only way found to make OpenCode switch the agent.
        f.RewriteSent = line => line.Replace("Message:\\n/x", "/x");
        // The delay stands for a model's answer time. The switch is reported before the model is asked.
        f.Fake.Script = request => Messages(request, "tool").Length > 0 ? new("done") : Call("shell", ("command", "echo ran > ran.txt")) with { Delay = TimeSpan.FromSeconds(1) };
        var s = await f.StartAsync(f.Options(PermissionPolicy.Writer));
        var process = s.Process!;
        await RunAsync(s, "/x hello");
        await Task.Delay(TimeSpan.FromSeconds(4), TestContext.Current.CancellationToken);
        Assert.Contains(f.Received(), m => (string?)m["params"]?["update"]?["sessionUpdate"] == "config_option_update");
        Assert.False(ProcessHost.IsOwnedAlive(process.Pid, process.StartTimeUtc));
        Assert.False(File.Exists(Path.Combine(f.Work, "ran.txt")));

        var next = await RunAsync(s, "go");
        var error = Assert.Single(next.OfType<ProviderError>());
        Assert.Equal(ProviderErrorKind.PolicyUnenforceable, error.Kind);
        Assert.Contains("'plan'", error.Message);
        Assert.Equal(TurnOutcome.Failed, Assert.IsType<TurnCompleted>(next[^1]).Outcome);
    }

    [Fact]
    public async Task Rate_limit_ends_the_turn_as_a_usage_limit()
    {
        await using var f = await OpenCodeFixture.CreateAsync();
        var s = await f.StartAsync();
        (f.Fake.FailStatus, f.Fake.RetryAfterSeconds, f.Fake.FailMessage) = (429, 120, "Too many requests");
        var watch = Stopwatch.StartNew();
        var ev = await RunAsync(s, "go", seconds: 30);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), $"{watch.Elapsed}\n{f.Describe(ev)}");
        Assert.Equal(ProviderErrorKind.UsageLimit, Assert.Single(ev.OfType<ProviderError>()).Kind);
        var limit = Assert.Single(ev.OfType<UsageLimitStatus>());
        Assert.InRange((limit.ResetsAt!.Value - DateTimeOffset.UtcNow).TotalSeconds, 90, 125);
        Assert.Equal(TurnOutcome.Failed, Assert.IsType<TurnCompleted>(ev[^1]).Outcome);

        // The session is still usable once the limit is over.
        f.Fake.FailStatus = null;
        Assert.Equal(TurnOutcome.Completed, Assert.IsType<TurnCompleted>((await RunAsync(s, "again"))[^1]).Outcome);
    }

    /// <summary>The model OpenCode reported last in an answer to a request.</summary>
    private static string? CurrentModel(OpenCodeFixture f) =>
        (string?)f.Received().Last(m => m["result"]?["configOptions"] != null)["result"]!["configOptions"]!.AsArray().First(o => (string?)o!["id"] == "model")!["currentValue"];

    [Fact]
    public async Task Start_waits_for_an_endpoint_that_lists_its_models_late()
    {
        await using var f = await OpenCodeFixture.CreateAsync();
        f.Fake.ModelsDelay = TimeSpan.FromSeconds(4);
        await f.StartAsync();
        // session/new was answered without them, so the wait did it.
        Assert.DoesNotContain("custom_fake/", f.Received().First(m => m["result"]?["sessionId"] != null).ToJsonString());
        Assert.Equal("custom_fake/fake-small", CurrentModel(f));
    }
}
