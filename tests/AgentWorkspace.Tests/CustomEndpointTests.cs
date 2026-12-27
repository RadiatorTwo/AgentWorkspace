using AgentWorkspace.Core.Abstractions;
using AgentWorkspace.Desktop.Services;
using AgentWorkspace.Providers.Claude;
using AgentWorkspace.Providers.Codex;
using AgentWorkspace.Tests.Support;
using Microsoft.Extensions.DependencyInjection;

namespace AgentWorkspace.Tests;

public class CustomEndpointTests
{
    private static CustomEndpointSettings Endpoint(string id, string name = "Box", string url = "http://h/v1") => new() { Id = id, Name = name, BaseUrl = url };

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
        SettingsService NewService() => new(store, new ClaudeProviderOptions(), new CodexProviderOptions(), h.Options, h.Live, new NotificationService(new AvaloniaUiPump(), h.Services.GetRequiredService<IClock>()));

        await NewService().SaveAsync(new AppSettings { CustomEndpoints = [Endpoint("custom_box") with { ProtectedApiKey = protector.Protect("sekret-123"), Models = ["m"] }] });

        var json = await store.GetAsync("app.settings");
        Assert.Contains("custom_box", json); Assert.DoesNotContain("sekret-123", json);
        var reloaded = NewService();
        await reloaded.LoadAsync();
        var endpoint = Assert.Single(reloaded.Current.CustomEndpoints);
        Assert.Equal("sekret-123", protector.Unprotect(endpoint.ProtectedApiKey)); Assert.Equal(["m"], endpoint.Models);
    }
}
