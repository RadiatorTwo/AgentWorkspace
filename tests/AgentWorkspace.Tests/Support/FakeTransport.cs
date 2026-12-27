using System.Threading.Channels;
using AgentWorkspace.Core.Providers;
using AgentWorkspace.Infrastructure;

namespace AgentWorkspace.Tests.Support;

/// <summary>Scripted stand-in for a provider process. Lets adapters be tested against recorded protocol fixtures.</summary>
public sealed class FakeTransport : ILineTransport
{
    private readonly Channel<ProcessLine> _lines = Channel.CreateUnbounded<ProcessLine>();
    public List<string> Written { get; } = [];
    /// <summary>Invoked for every line the adapter writes; may push responses.</summary>
    public Action<string, FakeTransport>? OnWrite { get; set; }
    public ChannelReader<ProcessLine> Lines => _lines.Reader;
    public OwnedProcessIdentity? Identity => new(4242, DateTimeOffset.UtcNow, "fake");
    public bool HasExited { get; private set; }
    public int? ExitCode { get; private set; }
    public bool Killed { get; private set; }
    /// <summary>The process goes on after <see cref="Kill"/>, like one that takes a moment to end.</summary>
    public bool SurvivesKill { get; set; }

    public void Out(string line) => _lines.Writer.TryWrite(new ProcessLine(false, line));
    public void Err(string line) => _lines.Writer.TryWrite(new ProcessLine(true, line));
    public void Exit(int code) { ExitCode = code; HasExited = true; _lines.Writer.TryComplete(); }

    public Task WriteLineAsync(string line, CancellationToken ct = default)
    {
        if (HasExited) throw new ProviderException(ProviderErrorKind.ProcessExited, "exited");
        lock (Written) Written.Add(line);
        OnWrite?.Invoke(line, this);
        return Task.CompletedTask;
    }

    public void Kill() { Killed = true; if (!SurvivesKill) Exit(-9); }
    public ValueTask DisposeAsync() { if (!HasExited) Exit(0); return ValueTask.CompletedTask; }
    public static string[] Fixture(string name) => File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "fixtures", name));
}
