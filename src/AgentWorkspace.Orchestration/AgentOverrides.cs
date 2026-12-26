using AgentWorkspace.Core.Abstractions;
using AgentWorkspace.Core.Domain;

namespace AgentWorkspace.Orchestration;

/// <summary>
/// Project-level overrides of global agent templates. An override is a stored agent with ProjectId and TemplateId set;
/// it replaces the template's settings inside that project while tasks and sessions keep addressing the template's ID.
/// </summary>
public static class AgentOverrides
{
    public static bool IsOverride(AgentDefinition a) => a.ProjectId != null && a.TemplateId != null;

    public static AgentDefinition Effective(AgentDefinition template, IEnumerable<AgentDefinition> all, string projectId)
    {
        if (IsOverride(template)) return template;
        var o = all.FirstOrDefault(a => a.ProjectId == projectId && a.TemplateId == template.Id);
        return o == null ? template : o with { Id = template.Id };
    }

    public static async Task<AgentDefinition?> GetEffectiveAsync(IAgentStore store, string agentId, string projectId)
    {
        var all = await store.ListAgentsAsync().ConfigureAwait(false);
        var template = all.FirstOrDefault(a => a.Id == agentId);
        return template == null ? null : Effective(template, all, projectId);
    }
}
