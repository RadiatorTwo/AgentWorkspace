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
    /// <summary>The permission actions a managed session may use at all; each one asks the host. "edit" covers the write and patch tools.</summary>
    private static readonly string[] AskedActions = ["read", "glob", "grep", "edit", "shell", "webfetch", "websearch", "skill", "question", "todowrite", "external_directory"];

    /// <summary>Environment variable that carries the endpoint's key.</summary>
    public static string KeyVariable(string endpointId) =>
        "AGENTWORKSPACE_KEY_" + string.Concat(endpointId.ToUpperInvariant().Select(c => char.IsAsciiLetterUpper(c) || char.IsAsciiDigit(c) ? c : '_'));

    /// <param name="endpoint">Null for the built-in provider, which uses the user's own OpenCode configuration.</param>
    /// <param name="policy">Null for status checks and model listing, which run no tools.</param>
    /// <param name="orchestratorMcpName">Name of the attached orchestrator MCP server; null when the session has none.</param>
    public static JsonObject Build(OpenCodeEndpoint? endpoint, PermissionPolicy? policy, string? orchestratorMcpName = null)
    {
        var config = new JsonObject();
        if (policy != null)
        {
            // Set on the build agent: agent rules are applied last, so an allow-all rule in the project's opencode.json does not win.
            // Everything else is denied, above all "execute" (Code Mode): its scripts can start sessions under agents that do not ask. Without it OpenCode offers MCP tools under their own names.
            IEnumerable<string> asked = orchestratorMcpName == null ? AskedActions : [.. AskedActions, orchestratorMcpName + "_*"];
            config["agents"] = new JsonObject { ["build"] = new JsonObject { ["permissions"] = new JsonArray([Rule("*", "*", "deny"), .. asked.Select(a => Rule(a, "*", "ask"))]) } };
            // OpenCode's tools for managing itself. Its worktree_remove checks the "edit" action, so no permission or policy entry can deny it without denying edits.
            config["plugins"] = new JsonArray("-opencode.tools");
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
