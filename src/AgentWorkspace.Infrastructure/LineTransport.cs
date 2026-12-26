using System.Threading.Channels;
using AgentWorkspace.Core.Providers;

namespace AgentWorkspace.Infrastructure;

/// <summary>Line-oriented duplex transport to a provider process. Abstracted so adapters can be tested deterministically.</summary>
public interface ILineTransport : IAsyncDisposable
{
    ChannelReader<ProcessLine> Lines { get; }
    OwnedProcessIdentity? Identity { get; }
    bool HasExited { get; }
    int? ExitCode { get; }
    Task WriteLineAsync(string line, CancellationToken ct = default);
    void Kill();
}

public sealed class ProcessLineTransport(ProcessHost host) : ILineTransport
{
    public ChannelReader<ProcessLine> Lines => host.Lines;
    public OwnedProcessIdentity? Identity => host.Identity;
    public bool HasExited => host.HasExited;
    public int? ExitCode => host.ExitCode;
    public Task WriteLineAsync(string line, CancellationToken ct = default) => host.WriteLineAsync(line, ct);
    public void Kill() => host.Kill();
    public ValueTask DisposeAsync() => host.DisposeAsync();
}

public delegate ILineTransport LineTransportFactory(ProcessHostOptions options);
