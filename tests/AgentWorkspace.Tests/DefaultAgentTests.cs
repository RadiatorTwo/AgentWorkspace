using System.Text.Json.Nodes;
using AgentWorkspace.Core.Abstractions;
using AgentWorkspace.Core.Domain;
using AgentWorkspace.Core.Permissions;
using AgentWorkspace.Core.Tasks;
using AgentWorkspace.Orchestration;
using AgentWorkspace.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using static AgentWorkspace.Tests.SchedulerTests;

namespace AgentWorkspace.Tests;

/// <summary>The built-in templates: what is seeded and when, and the scheduler and tool rules that the default team relies on.</summary>
public class DefaultAgentTests
{
    private static IAgentStore Agents(TestHost h) => h.Services.GetRequiredService<IAgentStore>();
    private static ISettingsStore Settings(TestHost h) => h.Services.GetRequiredService<ISettingsStore>();
    private static string[] FirstSix => DefaultTeams.RecompAgents.Take(6).Select(a => a.Id).ToArray();
    private static string[] Local => DefaultTeams.RecompAgents.Skip(6).Select(a => a.Id).ToArray();

    [Fact]
    public async Task A_new_installation_gets_the_nine_agents_and_the_team_once()
    {
        await using var h = await TestHost.StartAsync(seed: false);
        await DefaultTeams.SeedAsync(Agents(h), Settings(h));
        await DefaultTeams.SeedAsync(Agents(h), Settings(h));
        var agents = await Agents(h).ListAgentsAsync();
        Assert.Equal(DefaultTeams.RecompAgents.Select(a => a.Id).Order(), agents.Select(a => a.Id).Order());
        var team = Assert.Single(await Agents(h).ListTeamsAsync());
        Assert.Equal("Static Recompilation Team", team.Name);
        Assert.Equal(9, team.MemberAgentIds.Count);
        Assert.Null(team.Validate(agents.ToList()));
        // The scheduling values survive the store.
        var analyst = agents.Single(a => a.Id == "agent_local_function_analyst");
        Assert.Equal((AgentPriority.Low, true, true, "opencode"), (analyst.Priority, analyst.Background, analyst.Enabled, analyst.ProviderId));
        var coordinator = agents.Single(a => a.Id == "agent_recomp_coordinator");
        Assert.Equal((AgentPriority.High, false, true), (coordinator.Priority, coordinator.Background, coordinator.Enabled));
    }

    [Fact]
    public async Task Seeding_again_keeps_what_the_user_changed_and_does_not_bring_back_what_they_deleted()
    {
        await using var h = await TestHost.StartAsync(seed: false);
        await DefaultTeams.SeedAsync(Agents(h), Settings(h));
        var developer = (await Agents(h).GetAgentAsync("agent_recomp_developer"))!;
        await Agents(h).UpsertAgentAsync(developer with { Prompt = "mine", ProviderId = "claude", Enabled = false });
        await Agents(h).DeleteAgentAsync("agent_local_code_auditor");
        var team = (await Agents(h).GetTeamAsync(DefaultTeams.RecompTeamId))!;
        await Agents(h).UpsertTeamAsync(team with { Name = "My team", MemberAgentIds = team.MemberAgentIds.Where(id => id != "agent_local_code_auditor").ToList() });

        await DefaultTeams.SeedAsync(Agents(h), Settings(h));

        developer = (await Agents(h).GetAgentAsync("agent_recomp_developer"))!;
        Assert.Equal(("mine", "claude", false), (developer.Prompt, developer.ProviderId, developer.Enabled));
        Assert.Null(await Agents(h).GetAgentAsync("agent_local_code_auditor"));
        team = (await Agents(h).GetTeamAsync(DefaultTeams.RecompTeamId))!;
        Assert.Equal("My team", team.Name);
        Assert.Equal(8, team.MemberAgentIds.Count);
    }

    [Fact]
    public async Task An_installation_with_the_first_six_agents_gets_the_local_ones_added_without_touching_the_rest()
    {
        await using var h = await TestHost.StartAsync(seed: false);
        // As the first version left it: six agents, the team under its first name, no stored template version. The user changed one agent and made a local one by hand.
        foreach (var a in DefaultTeams.RecompAgents.Take(6)) await Agents(h).UpsertAgentAsync(a.Id == "agent_qa_regression" ? a with { Prompt = "my QA prompt" } : a);
        await Agents(h).UpsertTeamAsync(new TeamDefinition { Id = DefaultTeams.RecompTeamId, Name = "Recomp Development", CoordinatorAgentId = "agent_recomp_coordinator", MemberAgentIds = FirstSix });
        var own = new AgentDefinition { Id = "agent_01own", Name = "Local Maintenance Agent", ProviderId = "custom_x", Prompt = "own", RoleType = AgentRoleType.Worker, Permissions = PermissionPolicy.Writer };
        await Agents(h).UpsertAgentAsync(own);

        await DefaultTeams.SeedAsync(Agents(h), Settings(h));
        await DefaultTeams.SeedAsync(Agents(h), Settings(h));

        var agents = await Agents(h).ListAgentsAsync();
        Assert.Equal(9, agents.Count); // six, the user's own, and the two templates whose names were free
        Assert.Equal("my QA prompt", agents.Single(a => a.Id == "agent_qa_regression").Prompt);
        Assert.Equal("own", agents.Single(a => a.Name == "Local Maintenance Agent").Prompt); // the user's agent stands in for the template of that name
        Assert.DoesNotContain(agents, a => a.Id == "agent_local_maintenance");
        var team = (await Agents(h).GetTeamAsync(DefaultTeams.RecompTeamId))!;
        Assert.Equal("Static Recompilation Team", team.Name);
        Assert.Equal([.. FirstSix, "agent_local_function_analyst", "agent_local_code_auditor"], team.MemberAgentIds);
    }

    [Fact]
    public async Task Reset_of_one_agent_writes_its_defaults_back_and_reset_of_all_deletes_everything_and_starts_over()
    {
        await using var h = await TestHost.StartAsync();   // the test host's own agents, team and project stand for what a user made
        await DefaultTeams.SeedAsync(Agents(h), Settings(h));
        foreach (var id in new[] { "agent_recomp_developer", "agent_reverse_engineer" })
            await Agents(h).UpsertAgentAsync((await Agents(h).GetAgentAsync(id))! with { Prompt = "changed", Background = true, ProviderId = "custom_x" });
        await Agents(h).UpsertAgentAsync(new AgentDefinition { Id = "agent_01own", Name = "Local Maintenance Agent", ProviderId = "custom_x", Prompt = "own", RoleType = AgentRoleType.Worker, Permissions = PermissionPolicy.Writer });
        await Agents(h).UpsertAgentAsync(DefaultTeams.Find("agent_qa_regression")! with { Id = "agent_override", ProjectId = h.Project.Id, TemplateId = "agent_qa_regression" });
        await Agents(h).DeleteAgentAsync("agent_local_code_auditor");

        Assert.False(await DefaultTeams.ResetAgentAsync(Agents(h), "agent_01own"));
        Assert.True(await DefaultTeams.ResetAgentAsync(Agents(h), "agent_recomp_developer"));
        var developer = (await Agents(h).GetAgentAsync("agent_recomp_developer"))!;
        Assert.Equal((DefaultTeams.Find("agent_recomp_developer")!.Prompt, "codex", false), (developer.Prompt, developer.ProviderId, developer.Background));
        Assert.Equal("changed", (await Agents(h).GetAgentAsync("agent_reverse_engineer"))!.Prompt); // one agent only

        await DefaultTeams.ResetAllAsync(Agents(h), h.Services.GetRequiredService<IProjectStore>());

        var agents = await Agents(h).ListAgentsAsync();
        Assert.Equal(DefaultTeams.RecompAgents.Select(a => a.Id).Order(), agents.Select(a => a.Id).Order()); // nothing else is left
        Assert.All(DefaultTeams.RecompAgents, d => Assert.Equal((d.Prompt, d.Background, d.ProviderId, d.Model), agents.Where(a => a.Id == d.Id).Select(a => (a.Prompt, a.Background, a.ProviderId, a.Model)).Single()));
        var team = Assert.Single(await Agents(h).ListTeamsAsync());
        Assert.Equal((DefaultTeams.RecompTeamId, DefaultTeams.RecompTeamName, 9), (team.Id, team.Name, team.MemberAgentIds.Count));
        Assert.Equal(DefaultTeams.RecompTeamId, (await h.Services.GetRequiredService<IProjectStore>().GetAsync(h.Project.Id))!.TeamId);
        // The next start adds nothing and brings nothing back.
        await DefaultTeams.SeedAsync(Agents(h), Settings(h));
        Assert.Equal(9, (await Agents(h).ListAgentsAsync()).Count);
    }

    [Fact]
    public async Task The_shared_prompt_is_stored_apart_from_the_role_prompts_and_joined_when_a_session_starts()
    {
        Assert.All(DefaultTeams.RecompAgents, a => Assert.DoesNotContain("Preserve original game behavior", a.Prompt));
        await using var h = await TestHost.StartAsync();
        var gate = new Gate { AutoRelease = true }; h.Worker.Handler = gate.Handler;
        var (_, _, token) = await h.OpenCoordinatorAsync();
        var first = (await h.CallAsync(token, "delegate_task", T("dev", "A")))["task_id"]!.GetValue<string>();
        await h.WaitForStateAsync(first, TaskState.Completed);
        var seen = h.Worker.Sessions.Last().Options.RolePrompt;
        Assert.Contains("## Rules for every agent", seen);
        Assert.Contains("Fix generators rather than manually patching generated output.", seen);

        await Settings(h).SetAsync(DefaultTeams.SharedPromptKey, "Only my rule.");
        var second = (await h.CallAsync(token, "delegate_task", T("dev2", "B")))["task_id"]!.GetValue<string>();
        await h.WaitForStateAsync(second, TaskState.Completed);
        seen = h.Worker.Sessions.Last().Options.RolePrompt;
        Assert.Contains("Only my rule.", seen);
        Assert.DoesNotContain("Fix generators", seen);
    }

    /// <summary>Two background agents on one provider with a limit of 1, as the local agents on one inference server.</summary>
    private static async Task AddLocalAgentsAsync(TestHost h)
    {
        foreach (var id in new[] { "loc1", "loc2" })
            await Agents(h).UpsertAgentAsync(h.Agent(id, PermissionPolicy.ReadOnly, provider: "mockw2") with { Background = true, Priority = AgentPriority.Low });
        await Agents(h).UpsertTeamAsync(new TeamDefinition { Id = "team", Name = "team", CoordinatorAgentId = "coord", MemberAgentIds = ["coord", "dev", "dev2", "qa", "loc1", "loc2"] });
    }

    [Fact]
    public async Task Agents_on_one_provider_share_its_limit_and_background_tasks_take_no_foreground_slot()
    {
        await using var h = await TestHost.StartAsync(o => { o.GlobalConcurrency = 1; o.PerProviderConcurrency = 4; o.ProviderConcurrency = new Dictionary<string, int> { ["mockw2"] = 1 }; });
        await AddLocalAgentsAsync(h);
        var gate = new Gate(); h.Worker.Handler = gate.Handler; h.Worker2.Handler = gate.Handler;
        var (_, _, token) = await h.OpenCoordinatorAsync();
        var batch = await h.CallAsync(token, "delegate_batch", new JsonObject { ["tasks"] = new JsonArray(T("loc1", "L1"), T("loc2", "L2"), T("dev", "D1"), T("dev2", "D2")) });
        Assert.False(batch["__isError"]!.GetValue<bool>(), batch.ToJsonString());
        var ids = batch["tasks"]!.AsArray().Select(x => x!["task_id"]!.GetValue<string>()).ToArray();

        // One local task and one foreground task run: the local one took none of the single global slot.
        await gate.Started("L1"); await gate.Started("D1");
        var local = await TestHost.EventuallyAsync(() => Task.FromResult(h.Scheduler.WaitReason(ids[1])), x => x != null, what: "wait reason of L2");
        Assert.Contains("Provider mockw2 already runs 1 task(s), its limit.", local!.Detail);
        var foreground = await TestHost.EventuallyAsync(() => Task.FromResult(h.Scheduler.WaitReason(ids[3])), x => x != null, what: "wait reason of D2");
        Assert.Contains("global task slots", foreground!.Detail);
        Assert.Equal(2, gate.Concurrent);

        gate.Release("L1");
        await gate.Started("L2"); // the second local agent follows on the shared resource
        Assert.DoesNotContain("start:D2", gate.Log);
        gate.Release("D1"); gate.Release("L2"); gate.Release("D2");
        foreach (var id in ids) await h.WaitForStateAsync(id, TaskState.Completed);
        Assert.Equal(2, gate.MaxConcurrent);
    }

    [Fact]
    public async Task A_foreground_task_starts_before_an_older_background_task()
    {
        await using var h = await TestHost.StartAsync(o => o.ProviderConcurrency = new Dictionary<string, int> { ["mockw"] = 1 });
        await Agents(h).UpsertAgentAsync(h.Agent("dev2") with { Background = true });
        var gate = new Gate(); h.Worker.Handler = gate.Handler;
        var (_, _, token) = await h.OpenCoordinatorAsync();
        await h.Scheduler.SetPausedAsync(true);
        var background = (await h.CallAsync(token, "delegate_task", T("dev2", "Old")))["task_id"]!.GetValue<string>();
        await Task.Delay(30);
        var foreground = (await h.CallAsync(token, "delegate_task", T("dev", "New")))["task_id"]!.GetValue<string>();
        await h.Scheduler.SetPausedAsync(false);
        await gate.Started("New");
        Assert.DoesNotContain("start:Old", gate.Log);
        gate.Release("New"); gate.Release("Old");
        await h.WaitForStateAsync(background, TaskState.Completed);
        await h.WaitForStateAsync(foreground, TaskState.Completed);
        Assert.Equal(["start:New", "end:New", "start:Old", "end:Old"], gate.Log.ToArray());
    }

    [Fact]
    public async Task An_exclusive_task_runs_alone()
    {
        await using var h = await TestHost.StartAsync();
        var gate = new Gate(); h.Worker.Handler = gate.Handler;
        var (_, _, token) = await h.OpenCoordinatorAsync();
        var a = (await h.CallAsync(token, "delegate_task", T("dev", "A")))["task_id"]!.GetValue<string>();
        await gate.Started("A");
        var bench = T("dev2", "Bench"); bench["exclusive"] = true;
        var x = (await h.CallAsync(token, "delegate_task", bench))["task_id"]!.GetValue<string>();
        Assert.True((await h.Tasks.GetTaskAsync(x))!.Exclusive);
        var b = (await h.CallAsync(token, "delegate_task", T("qa", "B")))["task_id"]!.GetValue<string>();

        // It waits for the running task, and the task behind it does not slip past.
        var waitX = await TestHost.EventuallyAsync(() => Task.FromResult(h.Scheduler.WaitReason(x)), w => w != null, what: "wait reason of the exclusive task");
        Assert.Equal("Waiting for running tasks", waitX!.Label);
        var waitB = await TestHost.EventuallyAsync(() => Task.FromResult(h.Scheduler.WaitReason(b)), w => w != null, what: "wait reason behind the exclusive task");
        Assert.Equal("Waiting for exclusive task", waitB!.Label);
        await Task.Delay(200);
        Assert.Equal(["start:A"], gate.Log.ToArray());

        gate.Release("A");
        await gate.Started("Bench");
        await Task.Delay(300);
        Assert.DoesNotContain("start:B", gate.Log); // nothing starts beside it
        gate.Release("Bench"); gate.Release("B");
        await h.WaitForStateAsync(b, TaskState.Completed);
        Assert.Equal(1, gate.MaxConcurrent);
        Assert.Equal(["start:A", "end:A", "start:Bench", "end:Bench", "start:B", "end:B"], gate.Log.ToArray());
    }

    [Fact]
    public async Task A_disabled_agent_is_not_listed_gets_no_new_task_and_starts_no_queued_one()
    {
        await using var h = await TestHost.StartAsync();
        var gate = new Gate(); h.Worker.Handler = gate.Handler;
        var (_, _, token) = await h.OpenCoordinatorAsync();
        await h.Scheduler.SetPausedAsync(true);
        var queued = (await h.CallAsync(token, "delegate_task", T("dev", "A")))["task_id"]!.GetValue<string>();
        await Agents(h).UpsertAgentAsync(h.Agent("dev") with { Enabled = false });

        var listed = await h.CallAsync(token, "list_agents", new JsonObject());
        var rows = listed["agents"]!.AsArray();
        Assert.DoesNotContain(rows, r => r!["agent_id"]!.GetValue<string>() == "dev");
        Assert.All(rows, r => { Assert.Equal("foreground", r!["execution"]!.GetValue<string>()); Assert.Equal("normal", r["priority"]!.GetValue<string>()); Assert.False(r["can_commit"]!.GetValue<bool>()); });
        await Agents(h).UpsertAgentAsync(h.Agent("dev2", PermissionPolicy.Writer with { Commands = PermissionLevel.Allow, GitCommit = PermissionLevel.Allow }));
        var dev2 = (await h.CallAsync(token, "list_agents", new JsonObject()))["agents"]!.AsArray().Single(r => r!["agent_id"]!.GetValue<string>() == "dev2")!;
        Assert.Equal((true, false), (dev2["can_commit"]!.GetValue<bool>(), dev2["can_push"]!.GetValue<bool>()));
        Assert.Equal("unknown_agent", (await h.CallAsync(token, "delegate_task", T("dev", "B")))["error"]!["code"]!.GetValue<string>());

        await h.Scheduler.SetPausedAsync(false);
        var wait = await TestHost.EventuallyAsync(() => Task.FromResult(h.Scheduler.WaitReason(queued)), w => w?.Label == "Agent disabled", what: "the disabled reason");
        Assert.Contains("Enable it", wait!.Detail);
        Assert.Empty(gate.Log);

        await Agents(h).UpsertAgentAsync(h.Agent("dev"));
        h.Scheduler.Signal();
        gate.Release("A");
        await h.WaitForStateAsync(queued, TaskState.Completed);
    }

    [Fact]
    public async Task With_the_review_requirement_a_workflow_is_not_complete_until_another_agent_reviewed_each_write()
    {
        await using var h = await TestHost.StartAsync(o => o.RequireIndependentReview = true);
        var gate = new Gate { AutoRelease = true }; h.Worker.Handler = gate.Handler;
        var (_, _, token) = await h.OpenCoordinatorAsync();
        async Task<bool> UnreviewedAsync()
        {
            var r = await h.CallAsync(token, "complete_workflow", new JsonObject { ["summary"] = "done" });
            return r["__isError"]!.GetValue<bool>() && r["error"]!["details"]!.AsArray().Any(d => d!["kind"]!.GetValue<string>() == "unreviewed_write_task");
        }

        var read = (await h.CallAsync(token, "delegate_task", T("dev", "R")))["task_id"]!.GetValue<string>();
        await h.WaitForStateAsync(read, TaskState.Completed);
        Assert.False(await UnreviewedAsync()); // a read task needs no review

        var write = (await h.CallAsync(token, "delegate_task", T("dev", "W", "write")))["task_id"]!.GetValue<string>();
        await h.WaitForStateAsync(write, TaskState.Completed);
        Assert.True(await UnreviewedAsync());

        var review = (await h.CallAsync(token, "request_review", new JsonObject { ["task_id"] = write, ["reviewer_agent_id"] = "qa" }))["task_id"]!.GetValue<string>();
        await h.WaitForStateAsync(review, TaskState.Completed);
        Assert.False(await UnreviewedAsync());

        // A later write is not covered by the earlier review.
        var again = (await h.CallAsync(token, "delegate_task", T("dev2", "W2", "write")))["task_id"]!.GetValue<string>();
        await h.WaitForStateAsync(again, TaskState.Completed);
        Assert.True(await UnreviewedAsync());
    }
}
