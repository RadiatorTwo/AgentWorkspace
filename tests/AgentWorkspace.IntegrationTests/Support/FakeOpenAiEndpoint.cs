using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace AgentWorkspace.IntegrationTests.Support;

/// <summary>One scripted answer of the fake model: text, or one tool call, optionally after a delay.</summary>
public sealed record FakeAnswer(string Text = "", string Tool = "", JsonObject? Arguments = null, string Reasoning = "", TimeSpan Delay = default);

/// <summary>
/// An OpenAI-compatible endpoint on localhost: <c>GET /v1/models</c> and streamed <c>POST /v1/chat/completions</c>. Both require the key.
/// Requests that offer tools take the next queued answer; without one the answer is "done". Requests without tools (OpenCode's session titles) are answered with a title.
/// </summary>
public sealed class FakeOpenAiEndpoint : IAsyncDisposable
{
    public const string Key = "test-key-0123456789";
    /// <summary>The cached tokens are part of the prompt tokens.</summary>
    public const int PromptTokens = 123, CachedTokens = 23, CompletionTokens = 45;
    public static readonly string[] Models = ["fake-small", "fake-large"];

    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentQueue<FakeAnswer> _answers = new();
    private readonly ConcurrentQueue<JsonObject> _requests = new();
    private readonly ConcurrentBag<Task> _handlers = [];
    private readonly HttpListener _listener;
    private readonly Task _loop;

    public string BaseUrl { get; }
    /// <summary>When set, every chat completion is refused with this status.</summary>
    public int? FailStatus { get; set; }
    /// <summary>Sent as <c>retry-after</c> with <see cref="FailStatus"/>.</summary>
    public int? RetryAfterSeconds { get; set; }
    /// <summary>Message of the refusal. OpenCode tells an exhausted quota from a short rate limit by this text.</summary>
    public string FailMessage { get; set; } = "refused";

    /// <summary>How long the model list takes, for a session that starts before OpenCode knows the models.</summary>
    public TimeSpan ModelsDelay { get; set; }

    /// <summary>Asked first for each request that offers tools; null falls back to the queue. For tests where several sessions send requests at once.</summary>
    public Func<JsonObject, FakeAnswer?>? Script { get; set; }

    public FakeOpenAiEndpoint()
    {
        for (var attempt = 0; ; attempt++)
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start(); var port = ((IPEndPoint)probe.LocalEndpoint).Port; probe.Stop();
            _listener = new HttpListener();
            _listener.Prefixes.Add($"http://127.0.0.1:{port}/v1/");
            BaseUrl = $"http://127.0.0.1:{port}/v1";
            try { _listener.Start(); break; }
            catch (HttpListenerException) when (attempt < 5) { _listener.Close(); }
        }
        _loop = Task.Run(AcceptAsync);
    }

    /// <summary>Bodies of the chat completions that offered tools, oldest first.</summary>
    public IReadOnlyList<JsonObject> AgentRequests => [.. _requests.Where(HasTools)];
    public IReadOnlyList<JsonObject> Requests => [.. _requests];

    public void Enqueue(params FakeAnswer[] answers) { foreach (var a in answers) _answers.Enqueue(a); }

    private static bool HasTools(JsonObject body) => body["tools"] is JsonArray { Count: > 0 };

    private async Task AcceptAsync()
    {
        while (true)
        {
            HttpListenerContext ctx;
            try { ctx = await _listener.GetContextAsync(); }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException) { return; }
            _handlers.Add(Task.Run(() => HandleAsync(ctx)));
        }
    }

    private async Task HandleAsync(HttpListenerContext ctx)
    {
        try
        {
            var path = ctx.Request.Url!.AbsolutePath;
            if (ctx.Request.Headers["Authorization"] != "Bearer " + Key) await WriteErrorAsync(ctx, 401);
            else if (path == "/v1/models")
            {
                await Task.Delay(ModelsDelay, _cts.Token);
                await WriteJsonAsync(ctx, new JsonObject
                {
                    ["object"] = "list",
                    ["data"] = new JsonArray([.. Models.Select(m => new JsonObject { ["id"] = m, ["object"] = "model", ["owned_by"] = "fake" })]),
                });
            }
            else if (path == "/v1/chat/completions") await CompleteAsync(ctx);
            else await WriteErrorAsync(ctx, 404);
        }
        catch (Exception ex) when (ex is HttpListenerException or IOException or ObjectDisposedException or InvalidOperationException or OperationCanceledException) { /* client went away, or the endpoint was stopped */ }
        finally { try { ctx.Response.Close(); } catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException) { } }
    }

    private async Task CompleteAsync(HttpListenerContext ctx)
    {
        using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
        var body = JsonNode.Parse(await reader.ReadToEndAsync(_cts.Token))!.AsObject();
        _requests.Enqueue(body);
        if (FailStatus is { } status)
        {
            if (RetryAfterSeconds is { } s) ctx.Response.AddHeader("retry-after", s.ToString());
            await WriteErrorAsync(ctx, status, FailMessage);
            return;
        }
        var answer = !HasTools(body) ? new FakeAnswer("A title") : Script?.Invoke(body) is { } scripted ? scripted : _answers.TryDequeue(out var next) ? next : new FakeAnswer("done");
        await Task.Delay(answer.Delay, _cts.Token);

        ctx.Response.ContentType = "text/event-stream";
        ctx.Response.SendChunked = true;
        async Task SendAsync(string data)
        {
            await ctx.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes($"data: {data}\n\n"), _cts.Token);
            await ctx.Response.OutputStream.FlushAsync(_cts.Token);
        }
        var model = (string?)body["model"];
        Task DeltaAsync(JsonObject delta, string? finish = null) => SendAsync(new JsonObject
        {
            ["id"] = "chatcmpl-1", ["object"] = "chat.completion.chunk", ["created"] = 1, ["model"] = model,
            ["choices"] = new JsonArray(new JsonObject { ["index"] = 0, ["delta"] = delta, ["finish_reason"] = finish }),
        }.ToJsonString());

        await DeltaAsync(new JsonObject { ["role"] = "assistant" });
        if (answer.Reasoning.Length > 0) await DeltaAsync(new JsonObject { ["reasoning_content"] = answer.Reasoning });
        // In two parts, so that a test sees more than one delta.
        var half = answer.Text.Length / 2;
        foreach (var part in new[] { answer.Text[..half], answer.Text[half..] })
            if (part.Length > 0) await DeltaAsync(new JsonObject { ["content"] = part });
        if (answer.Tool.Length > 0)
            await DeltaAsync(new JsonObject
            {
                ["tool_calls"] = new JsonArray(new JsonObject
                {
                    ["index"] = 0, ["id"] = "call_" + Guid.NewGuid().ToString("N")[..8], ["type"] = "function",
                    ["function"] = new JsonObject { ["name"] = answer.Tool, ["arguments"] = (answer.Arguments ?? []).ToJsonString() },
                }),
            });
        await DeltaAsync([], answer.Tool.Length > 0 ? "tool_calls" : "stop");
        await SendAsync(new JsonObject
        {
            ["id"] = "chatcmpl-1", ["object"] = "chat.completion.chunk", ["created"] = 1, ["model"] = model, ["choices"] = new JsonArray(),
            ["usage"] = new JsonObject { ["prompt_tokens"] = PromptTokens, ["completion_tokens"] = CompletionTokens, ["total_tokens"] = PromptTokens + CompletionTokens, ["prompt_tokens_details"] = new JsonObject { ["cached_tokens"] = CachedTokens } },
        }.ToJsonString());
        await SendAsync("[DONE]");
    }

    private static Task WriteErrorAsync(HttpListenerContext ctx, int status, string message = "refused")
    {
        ctx.Response.StatusCode = status;
        return WriteJsonAsync(ctx, new JsonObject { ["error"] = new JsonObject { ["message"] = message, ["type"] = "fake_error" } });
    }

    private static async Task WriteJsonAsync(HttpListenerContext ctx, JsonObject body)
    {
        ctx.Response.ContentType = "application/json";
        await ctx.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(body.ToJsonString()));
    }

    /// <summary>Stops listening; later connections are refused.</summary>
    public async ValueTask DisposeAsync()
    {
        if (_cts.IsCancellationRequested) return;
        await _cts.CancelAsync();
        // Not Close: that waits for a client that still holds its connection open.
        _listener.Abort();
        await _loop;
        await Task.WhenAll(_handlers).WaitAsync(TimeSpan.FromSeconds(10));
    }
}
