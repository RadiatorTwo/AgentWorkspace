using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace AgentWorkspace.Mcp;

/// <summary>
/// Loopback-only MCP server (Streamable HTTP, JSON responses). Every request must carry a per-session bearer token;
/// the token determines the scope (session, project, permitted tools). Never bound to a non-loopback interface.
/// </summary>
public sealed class McpServer(IMcpToolHandler handler, ILogger<McpServer> logger) : IAsyncDisposable
{
    private static readonly string[] SupportedProtocols = ["2025-06-18", "2025-03-26", "2024-11-05"];
    private readonly ConcurrentDictionary<string, McpScope> _scopes = new();
    private readonly CancellationTokenSource _cts = new();
    private HttpListener? _listener;
    private Task? _loop;
    public int Port { get; private set; }
    public string Url => $"http://127.0.0.1:{Port}/mcp";
    public IReadOnlyList<McpToolDefinition> Tools { get; init; } = OrchestratorTools.All;

    public void Start()
    {
        for (var attempt = 0; ; attempt++)
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start(); var port = ((IPEndPoint)probe.LocalEndpoint).Port; probe.Stop();
            var l = new HttpListener();
            l.Prefixes.Add($"http://127.0.0.1:{port}/mcp/");
            try { l.Start(); _listener = l; Port = port; break; }
            catch (HttpListenerException) when (attempt < 5) { l.Close(); }
        }
        _loop = Task.Run(AcceptLoopAsync);
    }

    /// <summary>Creates a new random token bound to the scope. Revoke it when the session ends.</summary>
    public string RegisterScope(McpScope scope)
    {
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        _scopes[token] = scope;
        return token;
    }

    public void RevokeScope(string token) => _scopes.TryRemove(token, out _);

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try { ctx = await _listener!.GetContextAsync().ConfigureAwait(false); }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException) { break; }
            _ = Task.Run(() => HandleAsync(ctx));
        }
    }

    private async Task HandleAsync(HttpListenerContext ctx)
    {
        try
        {
            var req = ctx.Request;
            if (!req.IsLocal || !IPAddress.IsLoopback(req.RemoteEndPoint.Address)) { await WriteStatusAsync(ctx, 403).ConfigureAwait(false); return; }
            // DNS-rebinding protection: browsers send Origin; legitimate CLI clients do not need a foreign one.
            var origin = req.Headers["Origin"];
            if (!string.IsNullOrEmpty(origin) && !(Uri.TryCreate(origin, UriKind.Absolute, out var o) && o.IsLoopback)) { await WriteStatusAsync(ctx, 403).ConfigureAwait(false); return; }
            var auth = req.Headers["Authorization"] ?? "";
            if (!auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) || !_scopes.TryGetValue(auth[7..].Trim(), out var scope))
            {
                ctx.Response.AddHeader("WWW-Authenticate", "Bearer");
                await WriteStatusAsync(ctx, 401).ConfigureAwait(false); return;
            }
            if (req.HttpMethod == "DELETE") { await WriteStatusAsync(ctx, 200).ConfigureAwait(false); return; }
            if (req.HttpMethod != "POST") { ctx.Response.AddHeader("Allow", "POST, DELETE"); await WriteStatusAsync(ctx, 405).ConfigureAwait(false); return; }
            if (req.ContentLength64 > 8 * 1024 * 1024) { await WriteStatusAsync(ctx, 413).ConfigureAwait(false); return; }

            string body;
            using (var reader = new StreamReader(req.InputStream, Encoding.UTF8)) body = await reader.ReadToEndAsync().ConfigureAwait(false);
            JsonDocument doc;
            try { doc = JsonDocument.Parse(body); }
            catch (JsonException) { await WriteJsonAsync(ctx, RpcError(null, -32700, "Parse error")).ConfigureAwait(false); return; }
            using (doc)
            {
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    var arr = new JsonArray();
                    foreach (var m in doc.RootElement.EnumerateArray()) if (await DispatchAsync(m, scope).ConfigureAwait(false) is { } r) arr.Add(r);
                    if (arr.Count == 0) await WriteStatusAsync(ctx, 202).ConfigureAwait(false); else await WriteJsonAsync(ctx, arr).ConfigureAwait(false);
                }
                else
                {
                    var r = await DispatchAsync(doc.RootElement, scope).ConfigureAwait(false);
                    if (r == null) await WriteStatusAsync(ctx, 202).ConfigureAwait(false); else await WriteJsonAsync(ctx, r).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex) when (ex is HttpListenerException or IOException or ObjectDisposedException) { /* client went away */ }
        catch (Exception ex)
        {
            logger.LogError(ex, "MCP request failed");
            try { await WriteStatusAsync(ctx, 500).ConfigureAwait(false); } catch (Exception) { }
        }
    }

    private async Task<JsonNode?> DispatchAsync(JsonElement msg, McpScope scope)
    {
        if (msg.ValueKind != JsonValueKind.Object || !msg.TryGetProperty("method", out var methodEl) || methodEl.ValueKind != JsonValueKind.String)
            return msg.ValueKind == JsonValueKind.Object && msg.TryGetProperty("id", out _) && !msg.TryGetProperty("method", out _) ? null : RpcError(null, -32600, "Invalid request");
        var method = methodEl.GetString()!;
        JsonNode? id = msg.TryGetProperty("id", out var idEl) ? JsonNode.Parse(idEl.GetRawText()) : null;
        if (id == null) return null; // notification
        var ps = msg.TryGetProperty("params", out var p) ? p : default;
        switch (method)
        {
            case "initialize":
                {
                    var requested = ps.ValueKind == JsonValueKind.Object && ps.TryGetProperty("protocolVersion", out var pv) ? pv.GetString() : null;
                    var version = requested != null && SupportedProtocols.Contains(requested) ? requested : SupportedProtocols[0];
                    return RpcResult(id, new JsonObject
                    {
                        ["protocolVersion"] = version,
                        ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
                        ["serverInfo"] = new JsonObject { ["name"] = "agentworkspace-orchestrator", ["version"] = "0.1.0" },
                        ["instructions"] = "Orchestration tools. Tasks run in the background; results are delivered to you automatically when you end your turn.",
                    });
                }
            case "ping": return RpcResult(id, new JsonObject());
            case "tools/list":
                return RpcResult(id, new JsonObject
                {
                    ["tools"] = new JsonArray(Tools.Where(t => scope.AllowedTools.Contains(t.Name)).Select(t => (JsonNode)new JsonObject
                    {
                        ["name"] = t.Name, ["description"] = t.Description, ["inputSchema"] = t.InputSchema.DeepClone(),
                    }).ToArray()),
                });
            case "tools/call":
                {
                    var name = ps.ValueKind == JsonValueKind.Object && ps.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                    var args = ps.ValueKind == JsonValueKind.Object && ps.TryGetProperty("arguments", out var a) && a.ValueKind == JsonValueKind.Object ? a : JsonDocument.Parse("{}").RootElement;
                    return RpcResult(id, ToCallResult(await CallToolAsync(scope, name, args).ConfigureAwait(false)));
                }
            default: return RpcError(id, -32601, $"Method not found: {method}");
        }
    }

    /// <summary>Authorization, schema validation and dispatch for one tool call. Public for in-process tests.</summary>
    public async Task<McpToolResult> CallToolAsync(McpScope scope, string name, JsonElement args)
    {
        var def = Tools.FirstOrDefault(t => t.Name == name);
        if (def == null) return McpToolResult.Error("unknown_tool", $"Unknown tool '{name}'.");
        if (!scope.AllowedTools.Contains(name) || (def.CoordinatorOnly && !scope.IsCoordinator))
            return McpToolResult.Error("unauthorized_tool", $"This session is not authorized to call '{name}'.");
        var errors = JsonSchemaLite.Validate(def.InputSchema, args);
        if (errors.Count > 0) return McpToolResult.Error("invalid_arguments", "Arguments do not match the tool schema.", new JsonArray(errors.Select(e => (JsonNode)e).ToArray()));
        try { return await handler.CallAsync(scope, name, args, _cts.Token).ConfigureAwait(false); }
        catch (ToolException ex) { return McpToolResult.Error(ex.Code, ex.Message, ex.Details); }
        catch (OperationCanceledException) { return McpToolResult.Error("cancelled", "The call was cancelled."); }
        catch (Exception ex)
        {
            logger.LogError(ex, "Tool {Tool} failed", name);
            return McpToolResult.Error("internal_error", "The orchestration service failed to process the call: " + ex.Message);
        }
    }

    private static JsonObject ToCallResult(McpToolResult r) => new()
    {
        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = r.Payload.ToJsonString() }),
        ["structuredContent"] = r.Payload.DeepClone(),
        ["isError"] = r.IsError,
    };

    private static JsonObject RpcResult(JsonNode? id, JsonNode result) => new() { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["result"] = result };
    private static JsonObject RpcError(JsonNode? id, int code, string message) => new() { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["error"] = new JsonObject { ["code"] = code, ["message"] = message } };

    private static async Task WriteJsonAsync(HttpListenerContext ctx, JsonNode node)
    {
        var bytes = Encoding.UTF8.GetBytes(node.ToJsonString());
        ctx.Response.StatusCode = 200; ctx.Response.ContentType = "application/json"; ctx.Response.ContentLength64 = bytes.Length;
        await ctx.Response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        ctx.Response.Close();
    }

    private static Task WriteStatusAsync(HttpListenerContext ctx, int status)
    {
        ctx.Response.StatusCode = status; ctx.Response.ContentLength64 = 0; ctx.Response.Close();
        return Task.CompletedTask;
    }

    private int _disposed;
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _cts.Cancel();
        try { _listener?.Stop(); _listener?.Close(); } catch (Exception) { }
        if (_loop != null) try { await _loop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch (Exception) { }
        _cts.Dispose();
    }
}
