using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentWorkspace.Core.Providers;
using AgentWorkspace.Infrastructure;

namespace AgentWorkspace.Providers.Codex;

/// <summary>Minimal JSON-RPC 2.0 client over the Codex app-server stdio transport (newline-delimited JSON).</summary>
public sealed class CodexRpc : IAsyncDisposable
{
    private readonly ILineTransport _transport;
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly Task _reader;
    private long _id;
    private readonly List<string> _recentStderr = [];

    /// <summary>Server notification: (method, params).</summary>
    public Action<string, JsonElement>? OnNotification { get; set; }
    /// <summary>Server request: (id raw JSON, method, params).</summary>
    public Action<string, string, JsonElement>? OnServerRequest { get; set; }
    public Action<string, string>? OnDiagnostic { get; set; }
    public Action<string>? OnClosed { get; set; }
    public ILineTransport Transport => _transport;
    public bool IsClosed { get; private set; }

    public CodexRpc(ILineTransport transport)
    {
        _transport = transport;
        _reader = Task.Run(ReadLoopAsync);
    }

    public string StderrTail() { lock (_recentStderr) return string.Join(" | ", _recentStderr.TakeLast(5)); }

    private async Task ReadLoopAsync()
    {
        try
        {
            await foreach (var line in _transport.Lines.ReadAllAsync().ConfigureAwait(false))
            {
                if (line.IsStdErr)
                {
                    lock (_recentStderr) { _recentStderr.Add(line.Text); if (_recentStderr.Count > 20) _recentStderr.RemoveAt(0); }
                    OnDiagnostic?.Invoke("stderr", line.Text);
                    continue;
                }
                if (string.IsNullOrWhiteSpace(line.Text)) continue;
                JsonDocument doc;
                try { doc = JsonDocument.Parse(line.Text); }
                catch (JsonException) { OnDiagnostic?.Invoke("malformed", line.Text); continue; }
                using (doc)
                {
                    var root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object) { OnDiagnostic?.Invoke("malformed", line.Text); continue; }
                    var hasId = root.TryGetProperty("id", out var idEl);
                    var hasMethod = root.TryGetProperty("method", out var methodEl) && methodEl.ValueKind == JsonValueKind.String;
                    var ps = root.TryGetProperty("params", out var p) ? p.Clone() : default;
                    try
                    {
                        if (hasId && !hasMethod)
                        {
                            if (idEl.ValueKind == JsonValueKind.Number && _pending.TryRemove(idEl.GetInt64(), out var tcs))
                            {
                                if (root.TryGetProperty("error", out var err))
                                {
                                    var message = err.TryGetProperty("message", out var em) ? em.GetString() ?? "" : err.GetRawText();
                                    var kind = CodexEventMapper.ClassifyError("", message) == ProviderErrorKind.UsageLimit ? ProviderErrorKind.UsageLimit : ProviderErrorKind.Protocol;
                                    tcs.TrySetException(new ProviderException(kind, "Codex: " + message));
                                }
                                else tcs.TrySetResult(root.TryGetProperty("result", out var res) ? res.Clone() : default);
                            }
                        }
                        else if (hasId && hasMethod) OnServerRequest?.Invoke(idEl.GetRawText(), methodEl.GetString()!, ps);
                        else if (hasMethod) OnNotification?.Invoke(methodEl.GetString()!, ps);
                        else OnDiagnostic?.Invoke("malformed", line.Text);
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException or FormatException)
                    {
                        OnDiagnostic?.Invoke("malformed", line.Text);
                    }
                }
            }
        }
        finally
        {
            IsClosed = true;
            var msg = $"Codex app-server exited (exit code {_transport.ExitCode?.ToString() ?? "unknown"})." + (StderrTail() is { Length: > 0 } t ? " stderr: " + t : "");
            foreach (var kv in _pending) if (_pending.TryRemove(kv.Key, out var tcs)) tcs.TrySetException(new ProviderException(ProviderErrorKind.ProcessExited, msg));
            OnClosed?.Invoke(msg);
        }
    }

    public async Task<JsonElement> RequestAsync(string method, JsonNode? @params, TimeSpan timeout, CancellationToken ct = default)
    {
        if (IsClosed) throw new ProviderException(ProviderErrorKind.ProcessExited, "Codex app-server is not running.");
        var id = Interlocked.Increment(ref _id);
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        var msg = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method };
        if (@params != null) msg["params"] = @params;
        await _transport.WriteLineAsync(msg.ToJsonString(), ct).ConfigureAwait(false);
        try { return await tcs.Task.WaitAsync(timeout, ct).ConfigureAwait(false); }
        catch (TimeoutException) { _pending.TryRemove(id, out _); throw new ProviderException(ProviderErrorKind.Timeout, $"Codex did not answer '{method}' within {timeout.TotalSeconds:0}s."); }
    }

    public Task NotifyAsync(string method) => _transport.WriteLineAsync(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method }.ToJsonString());

    public Task RespondAsync(string idRawJson, JsonNode result) =>
        _transport.WriteLineAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = JsonNode.Parse(idRawJson), ["result"] = result }.ToJsonString());

    public Task RespondErrorAsync(string idRawJson, int code, string message) =>
        _transport.WriteLineAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = JsonNode.Parse(idRawJson), ["error"] = new JsonObject { ["code"] = code, ["message"] = message } }.ToJsonString());

    public async ValueTask DisposeAsync()
    {
        await _transport.DisposeAsync().ConfigureAwait(false);
        try { await _reader.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); } catch (TimeoutException) { }
    }
}
