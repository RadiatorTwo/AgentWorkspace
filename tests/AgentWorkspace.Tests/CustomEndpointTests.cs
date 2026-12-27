using System.Text.Json.Nodes;
using AgentWorkspace.Core.Abstractions;
using AgentWorkspace.Core.Domain;
using AgentWorkspace.Core.Providers;
using AgentWorkspace.Core.Tasks;
using AgentWorkspace.Desktop.Services;
using AgentWorkspace.Infrastructure;
using AgentWorkspace.Orchestration;
using AgentWorkspace.Providers.Claude;
using AgentWorkspace.Providers.Codex;
using AgentWorkspace.Providers.OpenCode;
using AgentWorkspace.Tests.Support;
using Microsoft.Extensions.DependencyInjection;

namespace AgentWorkspace.Tests;

public class CustomEndpointTests
{
    private static CustomEndpointSettings Endpoint(string id, string name = "Box", string url = "http://h/v1") => new() { Id = id, Name = name, BaseUrl = url };

    private static SettingsService NewSettings(TestHost h, ISecretProtector? protector = null) => new(h.Services.GetRequiredService<ISettingsStore>(), new ClaudeProviderOptions(), new CodexProviderOptions(),
        new OpenCodeProviderOptions { ConfigDirectory = Path.Combine(h.Root, "opencode") }, h.Options, h.Live, new NotificationService(new ManualUiPump(), h.Services.GetRequiredService<IClock>()),
        h.Services.GetRequiredService<ProviderRegistry>(), protector ?? new FakeProtector(), h.Services.GetRequiredService<ISecretRedactor>(), h.Scheduler);

    /// <summary>Stores "enc:" plus the key; anything else cannot be decrypted.</summary>
    private sealed class FakeProtector : ISecretProtector
    {
        public bool IsSupported => true;
        public string Protect(string plain) => "enc:" + plain;
        public string? Unprotect(string stored) => stored.StartsWith("enc:", StringComparison.Ordinal) ? stored[4..] : null;
    }

    [Theory]
    [InlineData("Magnitude", "custom_magnitude")]
    [InlineData("My LAN box #2", "custom_my_lan_box_2")]
    [InlineData("!!!", "custom_endpoint")]
    public void Endpoint_id_from_name(string name, string id) => Assert.Equal(id, SettingsService.EndpointId(name, []));

    [Fact]
    public void Endpoint_id_is_unique()
    {
        Assert.Equal("custom_magnitude_2", SettingsService.EndpointId("Magnitude", ["custom_magnitude"]));
        Assert.Equal("custom_magnitude_3", SettingsService.EndpointId("Magnitude", ["Custom_Magnitude", "custom_magnitude_2"]));
    }

    [Theory]
    [InlineData("http://192.168.1.107:10100/inference/v1", true)]
    [InlineData("https://x.example/v1/", true)]
    [InlineData("192.168.1.107:10100/v1", false)]
    [InlineData("ftp://x/v1", false)]
    [InlineData("", false)]
    [InlineData("http://user:pw@h/v1", false)]
    [InlineData("http://h/v1?x=1", false)]
    [InlineData("http://h/v1#f", false)]
    public void Base_url_validation(string url, bool ok) => Assert.Equal(ok, SettingsService.BaseUrlProblem(url) == null);

    [Fact]
    public void Sanitize_cleans_endpoints()
    {
        var s = SettingsService.Sanitize(new AppSettings
        {
            OpenCodePath = "  ",
            CustomEndpoints =
            [
                Endpoint("custom_magnitude", " Magnitude ", "http://h/v1/") with { Models = [" a ", "", "a", "b"], ProtectedApiKey = "blob", Enabled = false },
                Endpoint("custom_bad_url", url: "h/v1"),
                Endpoint("custom_blank_name", name: "  "),
                Endpoint(" "),
                Endpoint("Custom_Magnitude", "Second"),
                Endpoint("custom_other", "Other"),
            ],
        });

        Assert.Equal("opencode", s.OpenCodePath);
        Assert.Equal(["custom_magnitude", "custom_other"], s.CustomEndpoints.Select(e => e.Id));
        var first = s.CustomEndpoints[0];
        Assert.Equal("Magnitude", first.Name); Assert.Equal("http://h/v1", first.BaseUrl); Assert.Equal(["a", "b"], first.Models);
        Assert.Equal("blob", first.ProtectedApiKey); Assert.False(first.Enabled);
    }

    [Fact]
    public void Sanitize_drops_an_invalid_entry_before_it_can_shadow_a_valid_one_with_the_same_id()
        => Assert.Equal("Valid", Assert.Single(SettingsService.Sanitize(new AppSettings { CustomEndpoints = [Endpoint("custom_x", "Broken", "nope"), Endpoint("custom_x", "Valid")] }).CustomEndpoints).Name);

    [Fact]
    public void Dpapi_round_trip_and_failure()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "DPAPI exists only on Windows.");
        var protector = new DpapiSecretProtector();
        Assert.True(protector.IsSupported);
        var stored = protector.Protect("sekret-123");
        Assert.DoesNotContain("sekret", stored);
        Assert.DoesNotContain("sekret", System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(stored)));
        Assert.Equal("sekret-123", protector.Unprotect(stored));
        Assert.Null(protector.Unprotect("not base64!"));
        Assert.Null(protector.Unprotect(Convert.ToBase64String([1, 2, 3])));
    }

    [Fact]
    public async Task Settings_json_holds_no_plain_key()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "DPAPI exists only on Windows.");
        await using var h = await TestHost.StartAsync();
        var store = h.Services.GetRequiredService<ISettingsStore>();
        var protector = new DpapiSecretProtector();

        await NewSettings(h, protector).SaveAsync(new AppSettings { CustomEndpoints = [Endpoint("custom_box") with { ProtectedApiKey = protector.Protect("sekret-123"), Models = ["m"] }] });

        var json = await store.GetAsync("app.settings");
        Assert.Contains("custom_box", json); Assert.DoesNotContain("sekret-123", json);
        var reloaded = NewSettings(h, protector);
        await reloaded.LoadAsync();
        var endpoint = Assert.Single(reloaded.Current.CustomEndpoints);
        Assert.Equal("sekret-123", protector.Unprotect(endpoint.ProtectedApiKey)); Assert.Equal(["m"], endpoint.Models);
    }

    [Fact]
    public void Sanitize_drops_null_entries_and_ids_without_the_custom_prefix()
        => Assert.Equal("custom_x", Assert.Single(SettingsService.Sanitize(new AppSettings { CustomEndpoints = [null!, Endpoint("claude"), Endpoint("custom_x")] }).CustomEndpoints).Id);

    [Theory]
    [InlineData("""{"CodexPath":"my-codex","CustomEndpoints":[{"Id":"custom_a","Name":"A"},{"Id":"custom_b","Name":"B","BaseUrl":"http://h/v1"}]}""", "custom_b")]
    [InlineData("""{"CodexPath":"my-codex","CustomEndpoints":[null]}""", "")]
    [InlineData("""{"CodexPath":"my-codex","CustomEndpoints":[{"Id":"claude","Name":"C","BaseUrl":"http://h/v1"}]}""", "")]
    public async Task Damaged_endpoints_do_not_reset_the_other_settings(string json, string kept)
    {
        await using var h = await TestHost.StartAsync();
        await h.Services.GetRequiredService<ISettingsStore>().SetAsync("app.settings", json);
        var settings = NewSettings(h);

        await settings.LoadAsync();

        Assert.Equal("my-codex", settings.Current.CodexPath);
        Assert.Equal(kept, string.Join(",", settings.Current.CustomEndpoints.Select(e => e.Id)));
        Assert.Equal(kept, string.Join(",", h.Services.GetRequiredService<ProviderRegistry>().All.Select(p => p.Id).Where(id => !id.StartsWith("mock", StringComparison.Ordinal))));
    }

    [Fact]
    public async Task Saving_endpoints_registers_and_removes_providers()
    {
        await using var sp = AppHost.Build(TestHost.NewDir("endpoints"), new ManualUiPump());
        var runtime = sp.GetRequiredService<AppRuntime>();
        var settings = sp.GetRequiredService<SettingsService>();
        await runtime.StartAsync(seedDefaults: false, settings.LoadAsync);
        try
        {
            var registry = sp.GetRequiredService<ProviderRegistry>();
            string[] builtIn = ["claude", "codex", "opencode"];
            Assert.Equal(builtIn, registry.All.Select(p => p.Id));
            var changes = 0;
            registry.Changed += () => changes++;
            var configured = new AppSettings { CustomEndpoints = [Endpoint("custom_magnitude", "Magnitude"), Endpoint("custom_other", "Other") with { Enabled = false }] };

            await settings.SaveAsync(configured);
            Assert.Equal([.. builtIn, "custom_magnitude"], registry.All.Select(p => p.Id));
            var provider = registry.Find("custom_magnitude")!;
            Assert.Equal("Magnitude", provider.DisplayName);
            Assert.Equal(1, changes);

            // Unrelated settings leave the providers alone.
            await settings.SaveAsync(configured with { Theme = "Light" });
            Assert.Same(provider, registry.Find("custom_magnitude"));
            Assert.Equal(1, changes);

            await settings.SaveAsync(configured with { OpenCodePath = "other-opencode" });
            Assert.Equal("other-opencode", sp.GetRequiredService<OpenCodeProviderOptions>().ExecutablePath);
            Assert.NotSame(provider, registry.Find("custom_magnitude"));
            Assert.Equal(2, changes);

            await settings.SaveAsync(new AppSettings());
            Assert.Equal(builtIn, registry.All.Select(p => p.Id));
            Assert.Equal(3, changes);
        }
        finally { await runtime.StopAsync(); }
    }

    [Fact]
    public async Task Removing_a_referenced_endpoint_leaves_the_agent_unusable_not_broken()
    {
        await using var h = await TestHost.StartAsync();
        var settings = NewSettings(h);
        var agent = h.Agent("dev", provider: "custom_magnitude");
        EntryChoice Choose() => FallbackSelector.Choose(agent, null, false, h.Services.GetRequiredService<IProviderRegistry>(), h.Services.GetRequiredService<ProviderLimitTracker>());

        await settings.SaveAsync(new AppSettings { CustomEndpoints = [Endpoint("custom_magnitude", "Magnitude")] });
        Assert.DoesNotContain("Unknown provider", Choose().PrimaryProblem ?? "");

        await settings.SaveAsync(new AppSettings());
        Assert.Contains("Unknown provider 'custom_magnitude'", Choose().PrimaryProblem);
    }

    [Fact]
    public async Task Unreadable_key_is_reported_not_thrown()
    {
        await using var h = await TestHost.StartAsync();
        await NewSettings(h, new DpapiSecretProtector()).SaveAsync(new AppSettings { CustomEndpoints = [Endpoint("custom_box") with { ProtectedApiKey = "not base64!" }] });

        var provider = h.Services.GetRequiredService<ProviderRegistry>().Find("custom_box")!;
        Assert.Equal("Box", provider.DisplayName);
        var status = await provider.GetStatusAsync(TestContext.Current.CancellationToken);
        Assert.Equal("Stored key unreadable. Enter it again in Settings.", status.Error);
        Assert.False(status.Authenticated);

        // The card starts with the path. Without an executable it says so instead of showing an empty line.
        await NewSettings(h, new DpapiSecretProtector()).SaveAsync(new AppSettings { OpenCodePath = "no-such-opencode", CustomEndpoints = [Endpoint("custom_box") with { ProtectedApiKey = "not base64!" }] });
        status = await h.Services.GetRequiredService<ProviderRegistry>().Find("custom_box")!.GetStatusAsync(TestContext.Current.CancellationToken);
        Assert.Equal(("Executable not found: no-such-opencode", "Stored key unreadable. Enter it again in Settings."), (status.ExecutablePath, status.Error));
    }

    [Theory]
    [InlineData("12345", "API key too short to be protected in logs (minimum 8 characters). Enter a longer key in Settings.")]
    [InlineData("1234567", "API key too short to be protected in logs (minimum 8 characters). Enter a longer key in Settings.")]
    [InlineData("12345678", null)]
    [InlineData(null, null)]
    public async Task No_process_starts_for_a_key_that_is_too_short(string? key, string? problem)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Uses a batch file as the OpenCode executable.");
        var ct = TestContext.Current.CancellationToken;
        await using var h = await TestHost.StartAsync();
        var marker = Path.Combine(h.Root, "started.txt");
        var exe = Path.Combine(h.Root, "opencode.cmd");
        await File.WriteAllTextAsync(exe, "@echo started>>\"%~dp0started.txt\"\r\n@exit /b 1\r\n", ct);
        await NewSettings(h).SaveAsync(new AppSettings { OpenCodePath = exe, CustomEndpoints = [Endpoint("custom_box") with { ProtectedApiKey = key == null ? "" : "enc:" + key }] });
        var provider = h.Services.GetRequiredService<ProviderRegistry>().Find("custom_box")!;

        var status = await provider.GetStatusAsync(ct);
        if (problem == null) { Assert.True(File.Exists(marker)); return; }

        Assert.Equal(problem, status.Error);
        foreach (var start in new Func<Task>[] { () => provider.ListModelsAsync(ct), () => provider.StartSessionAsync(new SessionOptions { LocalSessionId = "s", WorkingDirectory = h.Root }, ct) })
        {
            var ex = await Assert.ThrowsAsync<ProviderException>(start);
            Assert.Equal(ProviderErrorKind.AuthenticationRequired, ex.Kind); Assert.Equal(problem, ex.Message);
        }
        Assert.False(File.Exists(marker));
    }

    [Fact]
    public async Task Saving_an_endpoint_wakes_a_waiting_task()
    {
        await using var h = await TestHost.StartAsync();
        await h.Services.GetRequiredService<IAgentStore>().UpsertAgentAsync(h.Agent("dev") with { Fallbacks = [new("custom_box")] });
        h.Services.GetRequiredService<ProviderLimitTracker>().Report("mockw", new UsageLimitStatus("t", true, DateTimeOffset.UtcNow.AddHours(1), ""));
        var (_, _, token) = await h.OpenCoordinatorAsync();
        var id = (await h.CallAsync(token, "delegate_task", new JsonObject { ["agent_id"] = "dev", ["title"] = "A", ["instructions"] = "do A", ["intent"] = "read" }))["task_id"]!.GetValue<string>();
        await TestHost.EventuallyAsync(() => Task.FromResult(h.Scheduler.WaitReason(id)), x => x != null, what: "wait reason");

        // The key is unreadable, so the task reaches the new provider and fails there without a process.
        await NewSettings(h).SaveAsync(new AppSettings { CustomEndpoints = [Endpoint("custom_box") with { ProtectedApiKey = "damaged" }] });

        await h.WaitForStateAsync(id, TaskState.Failed);
        Assert.Contains("Stored key unreadable", (await h.Tasks.GetLatestResultAsync(id))!.Summary);
    }

    [Fact]
    public async Task Startup_removes_only_config_directories_no_instance_uses()
    {
        var data = TestHost.NewDir("leftover");
        string Write(params string[] path)
        {
            var file = Path.Combine([data, "opencode", .. path]);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, "{}");
            return file;
        }
        var foreign = new[] { Write("opencode.json"), Write("skills", "a.md") };
        var stale = Write("run-old", "s-1.json"); Write("run-old", "lock");
        var unlocked = Write("run-no-lock", "s-1.json");
        var live = Write("run-live", "s-1.json");
        // A link to a directory elsewhere, which has a lock file as well.
        var target = TestHost.NewDir("link-target");
        foreach (var name in new[] { "lock", "s-1.json" }) File.WriteAllText(Path.Combine(target, name), "{}");
        var link = Path.Combine(data, "opencode", "run-link");
        if (OperatingSystem.IsWindows()) Junction(link, target); else Directory.CreateSymbolicLink(link, target);
        using var held = new FileStream(Write("run-live", "lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        await using var sp = AppHost.Build(data, new ManualUiPump());
        var own = ConfigDirectory(sp);

        Assert.All(foreign, f => Assert.True(File.Exists(f), f));
        Assert.True(File.Exists(live));
        Assert.False(Directory.Exists(Path.GetDirectoryName(stale)));
        // It may be foreign, or belong to an instance that is just creating its lock.
        Assert.True(File.Exists(unlocked));
        Assert.True(Directory.Exists(link));
        Assert.Equal(2, Directory.GetFiles(target).Length);
        Assert.True(Directory.Exists(own));
        Assert.Equal(Path.Combine(data, "opencode"), Path.GetDirectoryName(own));
    }

    /// <summary>Unlike a symbolic link, a junction needs no special right on Windows.</summary>
    private static void Junction(string link, string target)
    {
        using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", link, target]) { RedirectStandardOutput = true, UseShellExecute = false })!;
        p.WaitForExit();
        Assert.Equal(0, p.ExitCode);
    }

    [Fact]
    public async Task Each_running_app_has_its_own_config_directory_until_it_closes()
    {
        var data = TestHost.NewDir("instances");
        string first, second;
        await using (var a = AppHost.Build(data, new ManualUiPump()))
        {
            first = ConfigDirectory(a);
            await using (var b = AppHost.Build(data, new ManualUiPump()))
            {
                second = ConfigDirectory(b);
                Assert.NotEqual(first, second);
                Assert.True(Directory.Exists(first)); Assert.True(Directory.Exists(second));
            }
            Assert.False(Directory.Exists(second)); Assert.True(Directory.Exists(first));
        }
        Assert.False(Directory.Exists(first));
    }

    [Fact]
    public async Task Startup_survives_a_config_directory_that_cannot_be_created()
    {
        var data = TestHost.NewDir("blocked");
        await File.WriteAllTextAsync(Path.Combine(data, "opencode"), "a file where the directory belongs", TestContext.Current.CancellationToken);
        await using var sp = AppHost.Build(data, new ManualUiPump());
        Assert.False(Directory.Exists(ConfigDirectory(sp)));
        Assert.NotNull(sp.GetRequiredService<ProviderRegistry>().Find("opencode"));
    }

    private static string ConfigDirectory(IServiceProvider sp) => sp.GetRequiredService<OpenCodeProviderOptions>().ConfigDirectory;
}
