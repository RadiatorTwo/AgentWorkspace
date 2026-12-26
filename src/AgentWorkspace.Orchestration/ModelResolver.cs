using AgentWorkspace.Core.Domain;
using AgentWorkspace.Core.Providers;

namespace AgentWorkspace.Orchestration;

public sealed record ResolvedModel(string Model, string Effort, string? Warning);

/// <summary>Resolves an agent's model/effort preference against what the provider actually reports. Nothing is hardcoded.</summary>
public static class ModelResolver
{
    public const string HighestEffort = "@highest";
    // Depth ordering used only to pick "highest"; values not in this list (provider-specific modes) are never chosen implicitly.
    private static readonly string[] DepthOrder = ["minimal", "low", "medium", "high", "xhigh", "max"];

    public static ResolvedModel Resolve(AgentDefinition agent, IReadOnlyList<ModelInfo> models)
    {
        var model = agent.Model.Trim(); string? warning = null;
        ModelInfo? info;
        if (model.Length == 0)
        {
            info = models.FirstOrDefault(m => m.IsDefault);
            // A literal "default" entry is an alias of the CLI default: pass nothing.
            model = info == null || info.Id == "default" ? "" : info.Id;
        }
        else
        {
            info = models.FirstOrDefault(m => string.Equals(m.Id, model, StringComparison.OrdinalIgnoreCase) || string.Equals(m.ResolvedModel, model, StringComparison.OrdinalIgnoreCase));
            if (info == null && models.Count > 0) warning = $"Model '{model}' is not in the list reported by the provider; it is passed through as a user-supplied ID.";
        }
        var effort = agent.Effort.Trim();
        var supported = info?.SupportedEfforts ?? [];
        if (effort == HighestEffort)
            effort = DepthOrder.LastOrDefault(supported.Contains) ?? "";
        else if (effort.Length > 0 && info != null && !supported.Contains(effort))
            throw new ProviderException(ProviderErrorKind.Unsupported,
                supported.Count == 0 ? $"Model '{info.Id}' does not support effort settings, but agent '{agent.Name}' requests '{effort}'."
                                     : $"Effort '{effort}' is not supported by model '{info.Id}' (supported: {string.Join(", ", supported)}). Edit agent '{agent.Name}'.");
        return new ResolvedModel(model, effort, warning);
    }
}
