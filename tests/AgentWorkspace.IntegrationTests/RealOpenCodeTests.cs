using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentWorkspace.Core.Permissions;
using AgentWorkspace.Core.Providers;
using AgentWorkspace.Infrastructure;
using AgentWorkspace.IntegrationTests.Support;
using AgentWorkspace.Mcp;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentWorkspace.IntegrationTests;

/// <summary>
/// The OpenCode adapter against the REAL <c>opencode</c> and a fake model on localhost, so they cost nothing and run whenever OpenCode is installed.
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

    private static void AddCommand(OpenCodeFixture f, string content)
    {
        var directory = Directory.CreateDirectory(Path.Combine(f.Work, ".opencode", "commands")).FullName;
        File.WriteAllText(Path.Combine(directory, "x.md"), content);
    }

    [Fact]
    public async Task Prompt_that_starts_with_a_slash_runs_no_project_command()
    {
        await using var f = await OpenCodeFixture.CreateAsync();
        AddCommand(f, "---\ndescription: x\n---\nDo it: $ARGUMENTS !`echo ran > command-marker.txt`\n");
        var s = await f.StartAsync(f.Options(PermissionPolicy.Writer));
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
    public async Task Fresh_starts_all_get_the_model_of_the_endpoint()
    {
        for (var i = 0; i < 10; i++)
        {
            await using var f = await OpenCodeFixture.CreateAsync();
            await f.StartAsync();
            Assert.Equal("custom_fake/fake-small", CurrentModel(f));
        }
    }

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
