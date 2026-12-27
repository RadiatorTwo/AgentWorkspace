using AgentWorkspace.Core.Permissions;
using AgentWorkspace.Core.Providers;
using AgentWorkspace.Infrastructure;
using AgentWorkspace.Providers.OpenCode;

namespace AgentWorkspace.Desktop.Services;

/// <summary>Stands in for a custom endpoint whose stored key cannot be used. It stays visible with the reason, but never starts a process.</summary>
internal sealed class UnusableEndpointProvider(OpenCodeProvider provider, OpenCodeProviderOptions options, string problem) : IAgentProvider
{
    public string Id => provider.Id;
    public string DisplayName => provider.DisplayName;
    public ProviderCapabilities Capabilities => provider.Capabilities;
    public EffectivePolicy DescribeEffectivePolicy(PermissionPolicy policy) => provider.DescribeEffectivePolicy(policy);

    /// <summary>The executable counts as found even if it is not: the status views would otherwise report that instead of the key.</summary>
    public Task<ProviderStatus> GetStatusAsync(CancellationToken ct)
        => Task.FromResult(new ProviderStatus(true, ExecutableResolver.Resolve(options.ExecutablePath)?.DisplayPath ?? $"Executable not found: {options.ExecutablePath}", null, false, null, problem));

    public Task<IReadOnlyList<ModelInfo>> ListModelsAsync(CancellationToken ct) => Task.FromException<IReadOnlyList<ModelInfo>>(Unusable());
    public Task<IAgentSession> StartSessionAsync(SessionOptions options, CancellationToken ct) => Task.FromException<IAgentSession>(Unusable());

    private ProviderException Unusable() => new(ProviderErrorKind.AuthenticationRequired, problem);
}
