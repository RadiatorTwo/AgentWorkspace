using System.Net;
using AgentWorkspace.Core.Abstractions;
using AgentWorkspace.Core.Providers;

namespace AgentWorkspace.Providers.OpenCode;

/// <summary>
/// Asks a custom endpoint why it offers no models: OpenCode leaves them out without a reason. The answer decides what the scheduler does:
/// it moves on to a fallback only when the endpoint is unreachable, not when the key or the URL is wrong.
/// </summary>
internal static class OpenCodeEndpointCheck
{
    /// <param name="modelValue">The model the session was meant to use; empty for any.</param>
    /// <returns>The error for the start of the session. It never contains the key.</returns>
    public static async Task<ProviderException> WhyNoModelsAsync(OpenCodeEndpoint endpoint, string modelValue, TimeSpan timeout, ISecretRedactor redactor, CancellationToken ct)
    {
        ProviderException Error(ProviderErrorKind kind, string message) => new(kind, redactor.Redact(message));
        var noModels = Error(ProviderErrorKind.ModelUnavailable, (modelValue.Length > 0 ? $"OpenCode does not offer the model '{modelValue}'. " : "") + endpoint.NoModels);
        // A key with other characters fits into no header. Sending it would fail like a broken connection.
        if (endpoint.ApiKey.Any(c => c is < ' ' or > '~') || !Uri.TryCreate(endpoint.BaseUrl.TrimEnd('/') + "/models", UriKind.Absolute, out var uri)) return noModels;

        // A redirect is not followed, so that the key goes to this address only.
        using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = timeout };
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        if (endpoint.ApiKey.Length > 0) request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + endpoint.ApiKey);
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            return response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                ? Error(ProviderErrorKind.AuthenticationRequired, $"{endpoint.BaseUrl} refused the API key (HTTP {(int)response.StatusCode}). Check it in Settings.")
                : noModels;
        }
        catch (HttpRequestException) { return Error(ProviderErrorKind.Unreachable, $"{endpoint.BaseUrl} cannot be reached."); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return Error(ProviderErrorKind.Unreachable, $"{endpoint.BaseUrl} did not answer within {timeout.TotalSeconds:0} s."); }
    }
}
