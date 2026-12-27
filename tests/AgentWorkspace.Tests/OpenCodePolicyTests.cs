using System.Text.Json.Nodes;
using AgentWorkspace.Core.Permissions;
using AgentWorkspace.Providers.OpenCode;

namespace AgentWorkspace.Tests;

public class OpenCodePolicyTests
{
    private static OpenCodePolicy.Decision Classify(PermissionPolicy p, string kind, string tool, string command = "", string path = @"C:\work\a.txt", string? mcp = "orchestrator") =>
        OpenCodePolicy.Classify(p, kind, tool, command, [path], [@"C:\work"], mcp);

    private static string?[] Resources(JsonObject config) => [.. config["policies"]!.AsArray().Select(e => (string?)e!["resource"])];

    [Fact]
    public void Key_variable_name() => Assert.Equal("AGENTWORKSPACE_KEY_CUSTOM_MY_BOX", OpenCodeConfig.KeyVariable("custom_my-box"));

    [Fact]
    public void Config_never_contains_the_key()
    {
        var config = OpenCodeConfig.Build(new("custom_m", "Magnitude", "http://h/v1", "sekret-123", ["a"]), PermissionPolicy.Writer);
        Assert.DoesNotContain("sekret-123", config.ToJsonString());
        var provider = config["providers"]!["custom_m"]!;
        Assert.Equal("Magnitude", (string?)provider["name"]);
        Assert.Equal("AGENTWORKSPACE_KEY_CUSTOM_M", (string?)provider["env"]![0]);
        Assert.Equal("@opencode/ai/providers/openai-compatible", (string?)provider["package"]);
        Assert.Equal("http://h/v1", (string?)provider["settings"]!["baseURL"]);
        Assert.Equal("openai", (string?)provider["discovery"]!["format"]);
        Assert.Equal("a", (string?)provider["models"]!["a"]!["name"]);
    }

    [Fact]
    public void Config_without_manual_models_relies_on_discovery()
    {
        var config = OpenCodeConfig.Build(new("custom_m", "Magnitude", "http://h/v1", "k", []), null);
        Assert.False(config["providers"]!["custom_m"]!.AsObject().ContainsKey("models"));
    }

    private static string[] Rules(JsonObject config) => [.. config["agents"]!["build"]!["permissions"]!.AsArray().Select(r => $"{r!["effect"]} {r["action"]} {r["resource"]}")];

    [Fact]
    public void Config_denies_every_tool_but_the_listed_ones_which_ask()
    {
        string[] expected = ["deny * *", "ask read *", "ask glob *", "ask grep *", "ask edit *", "ask shell *", "ask webfetch *", "ask websearch *", "ask skill *", "ask question *", "ask todowrite *", "ask external_directory *"];
        var config = OpenCodeConfig.Build(null, PermissionPolicy.Writer);
        Assert.Equal(expected, Rules(config));
        Assert.Equal("""["-opencode.tools"]""", config["plugins"]!.ToJsonString());
        Assert.Equal([.. expected, "ask orchestrator_* *"], Rules(OpenCodeConfig.Build(null, PermissionPolicy.Coordinator, "orchestrator")));
    }

    [Fact]
    public void Config_denies_what_the_policy_denies()
    {
        var config = OpenCodeConfig.Build(null, PermissionPolicy.ReadOnly);
        Assert.Equal(["edit:*", "shell:*", "webfetch:*", "websearch:*", "subagent:*"], Resources(config));
        Assert.Contains("subagent:*", Resources(OpenCodeConfig.Build(null, PermissionPolicy.Writer)));
        Assert.All(config["policies"]!.AsArray(), e => { Assert.Equal("tool.use", (string?)e!["action"]); Assert.Equal("deny", (string?)e["effect"]); });
        Assert.False(config.ContainsKey("providers"));

        Assert.Empty(OpenCodeConfig.Build(null, null));
    }

    [Fact]
    public void Denied_resources_per_category()
    {
        var all = new PermissionPolicy { Write = PermissionLevel.Allow, Commands = PermissionLevel.Allow, Network = PermissionLevel.Allow, GitCommit = PermissionLevel.Allow, GitPush = PermissionLevel.Allow };
        Assert.Equal(["subagent:*"], OpenCodePolicy.DeniedResources(all));
        Assert.Equal(["read:*", "glob:*", "grep:*", "subagent:*"], OpenCodePolicy.DeniedResources(all with { Read = PermissionLevel.Deny }));
        Assert.Equal(["shell:git push *", "shell:git commit *", "subagent:*"], OpenCodePolicy.DeniedResources(all with { GitPush = PermissionLevel.Deny, GitCommit = PermissionLevel.Deny }));
        Assert.Equal(["shell:*", "subagent:*"], OpenCodePolicy.DeniedResources(all with { Commands = PermissionLevel.Deny, GitPush = PermissionLevel.Deny, GitCommit = PermissionLevel.Deny }));
    }

    [Theory]
    [InlineData("execute", "shell", "git push origin x", PermissionCategory.GitPush, PermissionLevel.Deny)]
    [InlineData("execute", "shell", "git commit -am x", PermissionCategory.GitCommit, PermissionLevel.Deny)]
    [InlineData("execute", "shell", "dotnet test", PermissionCategory.Commands, PermissionLevel.Ask)]
    [InlineData("edit", "write", "", PermissionCategory.Write, PermissionLevel.Allow)]
    [InlineData("read", "read", "", PermissionCategory.Read, PermissionLevel.Allow)]
    [InlineData("search", "grep", "", PermissionCategory.Read, PermissionLevel.Allow)]
    [InlineData("fetch", "webfetch", "", PermissionCategory.Network, PermissionLevel.Deny)]
    [InlineData("other", "websearch", "", PermissionCategory.Network, PermissionLevel.Deny)]
    [InlineData("other", "fastsh_run", "", PermissionCategory.Commands, PermissionLevel.Deny)]
    [InlineData("other", "execute", "", PermissionCategory.Commands, PermissionLevel.Deny)]
    [InlineData("other", "opencode_worktree_remove", "", PermissionCategory.Commands, PermissionLevel.Deny)]
    [InlineData("search", "context7_resolve_library_id", "", PermissionCategory.Commands, PermissionLevel.Deny)]
    [InlineData("read", "files_read", "", PermissionCategory.Commands, PermissionLevel.Deny)]
    [InlineData("execute", "box_shell", "dotnet test", PermissionCategory.Commands, PermissionLevel.Deny)]
    [InlineData("read", "write", "", PermissionCategory.Commands, PermissionLevel.Deny)]
    [InlineData("think", "subagent", "", PermissionCategory.Commands, PermissionLevel.Deny)]
    [InlineData("other", "external_directory", "", PermissionCategory.ExternalDirectories, PermissionLevel.Ask)]
    public void Classify_under_the_writer_policy(string kind, string tool, string command, PermissionCategory c, PermissionLevel l)
    {
        var d = Classify(PermissionPolicy.Writer, kind, tool, command);
        Assert.Equal((c, l), (d.Category, d.Level));
    }

    [Fact]
    public void Classify_external_path_and_delegation()
    {
        var external = Classify(PermissionPolicy.Writer, "edit", "write", path: @"C:\other\a.txt");
        Assert.Equal((PermissionCategory.ExternalDirectories, PermissionLevel.Ask), (external.Category, external.Level));
        // An "always allow" for reading outside must not cover writing outside.
        Assert.NotEqual(external.GrantKey, Classify(PermissionPolicy.Writer, "read", "read", path: @"C:\other\a.txt").GrantKey);
        // The external level never raises what the kind itself would get.
        Assert.Equal(PermissionLevel.Deny, Classify(PermissionPolicy.ReadOnly, "edit", "write", path: @"C:\other\a.txt").Level);

        var inside = Classify(PermissionPolicy.Writer, "read", "read", path: "c:/WORK/sub/a.txt");
        Assert.Equal((PermissionCategory.Read, PermissionLevel.Allow), (inside.Category, inside.Level));

        var delegation = Classify(PermissionPolicy.Coordinator, "other", "orchestrator_create_task");
        Assert.Equal((PermissionCategory.Delegation, PermissionLevel.Allow), (delegation.Category, delegation.Level));
        Assert.Equal(PermissionLevel.Deny, Classify(PermissionPolicy.Coordinator, "other", "orchestrator_create_task", mcp: null).Level);
    }

    [Theory]
    [InlineData(@"C:\work\..\other\a.txt", false)]
    [InlineData(@"C:\workshop\a.txt", false)]
    [InlineData(@"..\other\a.txt", false)]
    [InlineData("", false)]
    [InlineData(@"sub\a.txt", true)]
    [InlineData(@"C:\work", true)]
    public void Classify_recognises_paths_that_leave_the_session_directory(string path, bool inside) =>
        Assert.Equal(inside ? PermissionCategory.Write : PermissionCategory.ExternalDirectories, Classify(PermissionPolicy.Writer, "edit", "write", path: path).Category);

    [Theory]
    [InlineData("edit", "write", PermissionLevel.Ask, PermissionCategory.ExternalDirectories, PermissionLevel.Ask)]
    [InlineData("edit", "edit", PermissionLevel.Ask, PermissionCategory.ExternalDirectories, PermissionLevel.Ask)]
    [InlineData("edit", "patch", PermissionLevel.Ask, PermissionCategory.ExternalDirectories, PermissionLevel.Ask)]
    [InlineData("read", "read", PermissionLevel.Ask, PermissionCategory.ExternalDirectories, PermissionLevel.Ask)]
    [InlineData("edit", "write", PermissionLevel.Deny, PermissionCategory.ExternalDirectories, PermissionLevel.Deny)]
    [InlineData("search", "grep", PermissionLevel.Ask, PermissionCategory.Read, PermissionLevel.Allow)]
    [InlineData("search", "glob", PermissionLevel.Ask, PermissionCategory.Read, PermissionLevel.Allow)]
    public void Classify_file_request_without_a_path_counts_as_outside(string kind, string tool, PermissionLevel external, PermissionCategory c, PermissionLevel l)
    {
        var d = OpenCodePolicy.Classify(PermissionPolicy.Writer with { ExternalDirectories = external }, kind, tool, "", [], [@"C:\work"], "orchestrator");
        Assert.Equal((c, l), (d.Category, d.Level));
    }

    [Fact]
    public void Classify_unrecognised_tool_is_denied_even_when_everything_is_allowed()
    {
        var d = Classify(new() { Write = PermissionLevel.Allow, Commands = PermissionLevel.Allow, Network = PermissionLevel.Allow }, "other", "fastsh_run");
        Assert.Equal((PermissionLevel.Deny, "unrecognised tool fastsh_run"), (d.Level, d.Reason));
    }

    [Theory]
    [InlineData("todowrite")]
    [InlineData("question")]
    [InlineData("skill")]
    public void Classify_harmless_built_in_tools_follow_the_read_level(string tool)
    {
        var d = OpenCodePolicy.Classify(PermissionPolicy.ReadOnly, "other", tool, "", [], [@"C:\work"], null);
        Assert.Equal((PermissionCategory.Read, PermissionLevel.Allow), (d.Category, d.Level));
    }

    [Fact]
    public void Describe_claims_a_policy_entry_only_where_one_exists()
    {
        var items = OpenCodePolicy.Describe(PermissionPolicy.ReadOnly with { ExternalDirectories = PermissionLevel.Deny, Delegation = PermissionLevel.Deny }).Items;
        foreach (var c in new[] { PermissionCategory.ExternalDirectories, PermissionCategory.Delegation })
        {
            var item = items.Single(i => i.Category == c);
            Assert.Equal((PermissionLevel.Deny, EnforcementKind.ApprovalGated), (item.Effective, item.Enforcement));
            Assert.DoesNotContain("policy entry", item.Mechanism);
            Assert.Contains("host rejects the request", item.Mechanism);
        }
        Assert.Contains("policy entry", items.Single(i => i.Category == PermissionCategory.Write).Mechanism);
    }

    [Fact]
    public void Describe_has_no_unenforceable_item()
    {
        foreach (var p in new[] { PermissionPolicy.ReadOnly, PermissionPolicy.Writer, PermissionPolicy.Verifier, PermissionPolicy.Coordinator })
        {
            var policy = OpenCodePolicy.Describe(p);
            Assert.Empty(policy.Unenforceable);
            Assert.Equal(Enum.GetValues<PermissionCategory>(), policy.Items.Select(i => i.Category));
        }
        EffectivePermission Item(PermissionPolicy p, PermissionCategory c) => OpenCodePolicy.Describe(p).Items.Single(i => i.Category == c);
        Assert.Equal(EnforcementKind.Enforced, Item(PermissionPolicy.ReadOnly, PermissionCategory.Write).Enforcement);
        Assert.Equal(EnforcementKind.ApprovalGated, Item(PermissionPolicy.Writer, PermissionCategory.Write).Enforcement);
        Assert.Equal(EnforcementKind.Advisory, Item(PermissionPolicy.Writer, PermissionCategory.GitPush).Enforcement);
        Assert.Equal(EnforcementKind.Enforced, Item(PermissionPolicy.ReadOnly, PermissionCategory.GitPush).Enforcement);
        var push = Item(PermissionPolicy.ReadOnly with { GitPush = PermissionLevel.Allow }, PermissionCategory.GitPush);
        Assert.Equal((PermissionLevel.Allow, PermissionLevel.Deny), (push.Requested, push.Effective));
    }
}
