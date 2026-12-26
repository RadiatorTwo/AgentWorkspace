using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentWorkspace.Mcp;

/// <summary>Authorization scope bound to one bearer token: exactly one agent session in one project.</summary>
public sealed record McpScope(string SessionId, string ProjectId, string AgentId, bool IsCoordinator, IReadOnlySet<string> AllowedTools);

public sealed record McpToolDefinition(string Name, string Description, JsonObject InputSchema, bool CoordinatorOnly = true);

public sealed record McpToolResult(JsonNode Payload, bool IsError)
{
    public static McpToolResult Ok(JsonNode payload) => new(payload, false);
    public static McpToolResult Error(string code, string message, JsonNode? details = null)
    {
        var err = new JsonObject { ["code"] = code, ["message"] = message };
        if (details != null) err["details"] = details;
        return new(new JsonObject { ["error"] = err }, true);
    }
}

public interface IMcpToolHandler
{
    Task<McpToolResult> CallAsync(McpScope scope, string tool, JsonElement arguments, CancellationToken ct);
}

/// <summary>Thrown by handlers for expected, structured failures.</summary>
public sealed class ToolException(string code, string message, JsonNode? details = null) : Exception(message)
{
    public string Code { get; } = code;
    public JsonNode? Details { get; } = details;
}
