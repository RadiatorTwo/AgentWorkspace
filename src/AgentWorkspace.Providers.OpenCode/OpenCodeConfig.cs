using System.Text.Json.Nodes;
using AgentWorkspace.Core.Permissions;

namespace AgentWorkspace.Providers.OpenCode;

/// <summary>An OpenAI-compatible endpoint with its decrypted key. The key only ever goes into the child process environment.</summary>
public sealed record OpenCodeEndpoint(string Id, string Name, string BaseUrl, string ApiKey, IReadOnlyList<string> Models)
{
    /// <summary>Whether a value of OpenCode's <c>model</c> option (<c>provider/model</c>) belongs to this endpoint.</summary>
    internal bool Owns(string modelValue) => modelValue.StartsWith(Id + "/", StringComparison.Ordinal);
    internal string NoModels => $"No models from {BaseUrl}. Check the URL and the API key.";
}

/// <summary>Generates the per-session config file named in OPENCODE_CONFIG. It holds no secret.</summary>
public static class OpenCodeConfig
{
    /// <summary>The permission actions a managed session may use at all; each one asks the host. "edit" covers the write and patch tools, "orchestrator_*" the tools of the host's MCP server.</summary>
    private static readonly string[] AskedActions = ["read", "glob", "grep", "edit", "shell", "webfetch", "websearch", "skill", "question", "todowrite", "external_directory", "orchestrator_*"];

    /// <summary>Environment variable that carries the endpoint's key.</summary>
    public static string KeyVariable(string endpointId) =>
        "AGENTWORKSPACE_KEY_" + string.Concat(endpointId.ToUpperInvariant().Select(c => char.IsAsciiLetterUpper(c) || char.IsAsciiDigit(c) ? c : '_'));

    /// <param name="endpoint">Null for the built-in provider, which uses the user's own OpenCode configuration.</param>
    /// <param name="policy">Null for status checks and model listing, which run no tools.</param>
    public static JsonObject Build(OpenCodeEndpoint? endpoint, PermissionPolicy? policy)
    {
        var config = new JsonObject();
        if (policy != null)
        {
            // Set on the build agent: agent rules are applied after top-level ones. The provider turns project configuration off, whose agent rules would come later still.
            // Everything else is denied, above all "execute" (Code Mode): its scripts can start sessions under agents that do not ask. Without it OpenCode offers MCP tools under their own names.
            config["agents"] = new JsonObject { ["build"] = new JsonObject { ["permissions"] = new JsonArray([Rule("*", "*", "deny"), .. AskedActions.Select(a => Rule(a, "*", "ask"))]) } };
            config["policies"] = new JsonArray([.. OpenCodePolicy.DeniedResources(policy).Select(r => Rule("tool.use", r, "deny"))]);
        }
        if (endpoint != null)
        {
            var provider = new JsonObject
            {
                ["name"] = endpoint.Name,
                ["env"] = new JsonArray(KeyVariable(endpoint.Id)),
                ["package"] = "@opencode/ai/providers/openai-compatible",
                ["settings"] = new JsonObject { ["baseURL"] = endpoint.BaseUrl },
                ["discovery"] = new JsonObject { ["format"] = "openai" },
            };
            if (endpoint.Models.Count > 0)
            {
                var models = new JsonObject();
                foreach (var id in endpoint.Models) models[id] = new JsonObject { ["name"] = id };
                provider["models"] = models;
            }
            config["providers"] = new JsonObject { [endpoint.Id] = provider };
        }
        return config;
    }

    private static JsonObject Rule(string action, string resource, string effect) => new() { ["action"] = action, ["resource"] = resource, ["effect"] = effect };
}
