using System.Text.Json;
using System.Threading.Channels;
using AgentWorkspace.Core.Providers;

namespace AgentWorkspace.Providers.OpenCode;

/// <summary>
/// The config options OpenCode sends on its own while a session starts. <c>session/new</c> can answer before the models of an endpoint are discovered;
/// they then follow in a <c>config_option_update</c>.
/// </summary>
internal sealed class OpenCodeOptionUpdates
{
    private readonly Channel<JsonElement> _updates = Channel.CreateUnbounded<JsonElement>();

    /// <summary>The options in a <c>config_option_update</c>; undefined for any other notification.</summary>
    public static JsonElement Read(string method, JsonElement p) =>
        method == "session/update" && OpenCodeEventMapper.Prop(p, "update") is var update && OpenCodeEventMapper.Str(update, "sessionUpdate") == "config_option_update"
            ? OpenCodeEventMapper.Prop(update, "configOptions") : default;

    public void Add(string method, JsonElement p)
    {
        if (Read(method, p) is { ValueKind: JsonValueKind.Array } options) _updates.Writer.TryWrite(options);
    }

    /// <summary>Takes no more updates. Someone who still waits gets a <see cref="ProviderException"/> with the message.</summary>
    public void Close(string message) => _updates.Writer.TryComplete(new ProviderException(ProviderErrorKind.ProcessExited, message));

    /// <summary>Waits until the options offer the endpoint's models.</summary>
    /// <param name="modelValue">The model the session needs; empty for any of the endpoint.</param>
    /// <returns>The options that do, or the latest ones when the time is up.</returns>
    public async Task<JsonElement> WaitForModelsAsync(JsonElement options, OpenCodeEndpoint endpoint, string modelValue, TimeSpan wait, CancellationToken ct)
    {
        // Typed models are there from the start, so only without them does another model of the endpoint show that the discovery is done.
        bool Ready() => OpenCodeSession.OptionValues(OpenCodeSession.ConfigOption(options, "model"))
            .Any(m => m.Value == modelValue || (modelValue.Length == 0 || endpoint.Models.Count == 0) && endpoint.Owns(m.Value));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(wait);
        try
        {
            while (!Ready() && await _updates.Reader.WaitToReadAsync(timeout.Token).ConfigureAwait(false))
                while (!Ready() && _updates.Reader.TryRead(out var update)) options = update;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        return options;
    }
}
