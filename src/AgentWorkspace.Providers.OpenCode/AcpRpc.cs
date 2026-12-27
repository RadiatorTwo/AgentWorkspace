using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentWorkspace.Core.Providers;
using AgentWorkspace.Infrastructure;

namespace AgentWorkspace.Providers.OpenCode;

/// <summary>A JSON-RPC error with OpenCode's details from <c>error.data</c>. ErrorName is "" when OpenCode sent none.</summary>
public sealed record AcpError(int Code, string Message, string ErrorName, int? Status, long? RetryAfterMs);

public sealed class AcpRpcException(AcpError error) : Exception(error.Message)
{
    public AcpError Error { get; } = error;
}

/// <summary>Minimal JSON-RPC 2.0 client for <c>opencode acp</c> over stdio (newline-delimited JSON).</summary>
public sealed class AcpRpc : IAsyncDisposable
{
    private readonly ILineTransport _transport;
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly Lock _closing = new();
    private readonly Task _reader;
    private long _id;
    private readonly List<string> _recentStderr = [];

    /// <summary>Server notification: (method, params).</summary>
    public Action<string, JsonElement>? OnNotification { get; set; }
    /// <summary>Server request: (id raw JSON, method, params).</summary>
    public Action<string, string, JsonElement>? OnServerRequest { get; set; }
    /// <summary>Result of one of our requests. Runs in the order of the messages, before the request's caller goes on. Must not throw.</summary>
    public Action<JsonElement>? OnResult { get; set; }
    public Action<string, string>? OnDiagnostic { get; set; }
    public Action<string>? OnClosed { get; set; }
    public ILineTransport Transport => _transport;
    public bool IsClosed { get; private set; }

    public AcpRpc(ILineTransport transport)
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
                                if (root.TryGetProperty("error", out var err)) tcs.TrySetException(new AcpRpcException(ParseError(err)));
                                else
                                {
                                    var result = root.TryGetProperty("result", out var res) ? res.Clone() : default;
                                    OnResult?.Invoke(result);
                                    tcs.TrySetResult(result);
                                }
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
            lock (_closing) IsClosed = true;
            var msg = $"OpenCode exited (exit code {_transport.ExitCode?.ToString() ?? "unknown"})." + (StderrTail() is { Length: > 0 } t ? " stderr: " + t : "");
            foreach (var kv in _pending) if (_pending.TryRemove(kv.Key, out var tcs)) tcs.TrySetException(new ProviderException(ProviderErrorKind.ProcessExited, msg));
            OnClosed?.Invoke(msg);
        }
    }

    /// <summary>
    /// Never throws: the request is already taken off the pending list, so a throw here would leave its caller waiting.
    /// A name or string that is not valid Unicode (an unpaired surrogate) counts as missing.
    /// </summary>
    private static AcpError ParseError(JsonElement err)
    {
        static JsonElement? Get(JsonElement? e, string name)
        {
            try { return e is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty(name, out var v) ? v : null; }
            catch (InvalidOperationException) { return null; }
        }
        static string? Str(JsonElement? e)
        {
            try { return e is { ValueKind: JsonValueKind.String } s ? s.GetString() : null; }
            catch (InvalidOperationException) { return null; }
        }
        static int? Int(JsonElement? e) => e is { ValueKind: JsonValueKind.Number } n && n.TryGetInt32(out var i) ? i : null;
        var data = Get(err, "data");
        return new AcpError(Int(Get(err, "code")) ?? 0, Str(Get(err, "message")) ?? err.GetRawText(), Str(Get(data, "errorName")) ?? "", Int(Get(data, "status")),
            Get(data, "retryAfterMs") is { ValueKind: JsonValueKind.Number } r && r.TryGetInt64(out var ms) ? ms : null);
    }

    /// <param name="timeout">Null waits until the answer or the process exit, for <c>session/prompt</c>.</param>
    /// <exception cref="AcpRpcException">OpenCode answered with an error.</exception>
    public async Task<JsonElement> RequestAsync(string method, JsonNode? @params, TimeSpan? timeout, CancellationToken ct = default)
    {
        var id = Interlocked.Increment(ref _id);
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        // Under the lock, so a request is either refused here or seen by the read loop's cleanup. Without a timeout, one that slipped between would wait forever.
        lock (_closing)
        {
            if (IsClosed) throw new ProviderException(ProviderErrorKind.ProcessExited, "OpenCode is not running.");
            _pending[id] = tcs;
        }
        var msg = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method };
        if (@params != null) msg["params"] = @params;
        try
        {
            await _transport.WriteLineAsync(msg.ToJsonString(), ct).ConfigureAwait(false);
            return await tcs.Task.WaitAsync(timeout ?? Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
        }
        catch (TimeoutException) { throw new ProviderException(ProviderErrorKind.Timeout, $"OpenCode did not answer '{method}' within {timeout?.TotalSeconds:0}s."); }
        finally { _pending.TryRemove(id, out _); }
    }

    public Task NotifyAsync(string method, JsonNode? @params = null)
    {
        var msg = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method };
        if (@params != null) msg["params"] = @params;
        return _transport.WriteLineAsync(msg.ToJsonString());
    }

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
