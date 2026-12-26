using System.Diagnostics;
using System.Text;
using System.Threading.Channels;
using AgentWorkspace.Core.Providers;

namespace AgentWorkspace.Infrastructure;

public sealed record ProcessLine(bool IsStdErr, string Text);

public sealed class ProcessHostOptions
{
    public required ResolvedExecutable Executable { get; init; }
    public IReadOnlyList<string> Arguments { get; init; } = [];
    public required string WorkingDirectory { get; init; }
    public IReadOnlyDictionary<string, string?> Environment { get; init; } = new Dictionary<string, string?>();
    /// <summary>Lines longer than this are truncated to protect memory (bytes of UTF-16).</summary>
    public int MaxLineLength { get; init; } = 32 * 1024 * 1024;
}

/// <summary>
/// Owns one child process. stdout and stderr are drained separately and asynchronously into a single ordered channel.
/// Arguments are passed as a list (no shell interpolation).
/// </summary>
public sealed class ProcessHost : IAsyncDisposable
{
    private readonly Process _process;
    private readonly Channel<ProcessLine> _lines = Channel.CreateUnbounded<ProcessLine>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Task _pump;
    private readonly SemaphoreSlim _stdinGate = new(1, 1);
    private int _disposed;

    public OwnedProcessIdentity Identity { get; }
    public ChannelReader<ProcessLine> Lines => _lines.Reader;
    private int? _exitCode;
    public bool HasExited { get { try { return _disposed != 0 || _process.HasExited; } catch (InvalidOperationException) { return true; } } }
    public int? ExitCode
    {
        get
        {
            if (_exitCode != null) return _exitCode;
            try { if (_disposed == 0 && _process.HasExited) _exitCode = _process.ExitCode; } catch (InvalidOperationException) { }
            return _exitCode;
        }
    }

    private ProcessHost(Process process, OwnedProcessIdentity identity, int maxLine)
    {
        _process = process; Identity = identity;
        var o = PumpAsync(process.StandardOutput, false, maxLine);
        var e = PumpAsync(process.StandardError, true, maxLine);
        _pump = Task.WhenAll(o, e).ContinueWith(_ => _lines.Writer.TryComplete(), TaskScheduler.Default);
    }

    public static ProcessHost Start(ProcessHostOptions options)
    {
        var psi = new ProcessStartInfo
        {
            FileName = options.Executable.FileName,
            WorkingDirectory = options.WorkingDirectory,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            StandardInputEncoding = new UTF8Encoding(false),
        };
        foreach (var a in options.Executable.PrefixArguments) psi.ArgumentList.Add(a);
        foreach (var a in options.Arguments) psi.ArgumentList.Add(a);
        foreach (var (k, v) in options.Environment) { if (v == null) psi.Environment.Remove(k); else psi.Environment[k] = v; }
        Process process;
        try { process = Process.Start(psi) ?? throw new ProviderException(ProviderErrorKind.ExecutableNotFound, $"Could not start {options.Executable.DisplayPath}."); }
        catch (System.ComponentModel.Win32Exception ex) { throw new ProviderException(ProviderErrorKind.ExecutableNotFound, $"Could not start {options.Executable.DisplayPath}: {ex.Message}", ex); }
        DateTimeOffset start;
        try { start = process.StartTime.ToUniversalTime(); } catch (Exception) { start = DateTimeOffset.UtcNow; }
        return new ProcessHost(process, new OwnedProcessIdentity(process.Id, start, options.Executable.DisplayPath), options.MaxLineLength);
    }

    private async Task PumpAsync(StreamReader reader, bool isErr, int maxLine)
    {
        try
        {
            while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                if (line.Length > maxLine) line = line[..maxLine];
                _lines.Writer.TryWrite(new ProcessLine(isErr, line));
            }
        }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
    }

    public async Task WriteLineAsync(string line, CancellationToken ct = default)
    {
        await _stdinGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (HasExited) throw new ProviderException(ProviderErrorKind.ProcessExited, $"Process exited with code {ExitCode}.");
            await _process.StandardInput.WriteLineAsync(line.AsMemory(), ct).ConfigureAwait(false);
            await _process.StandardInput.FlushAsync(ct).ConfigureAwait(false);
        }
        catch (IOException ex) { throw new ProviderException(ProviderErrorKind.ProcessExited, "Process input closed: " + ex.Message, ex); }
        catch (ObjectDisposedException ex) { throw new ProviderException(ProviderErrorKind.ProcessExited, "Process input closed.", ex); }
        catch (InvalidOperationException ex) { throw new ProviderException(ProviderErrorKind.ProcessExited, "Process is not running.", ex); }
        finally { _stdinGate.Release(); }
    }

    public Task WaitForExitAsync(CancellationToken ct = default) => _process.WaitForExitAsync(ct);

    /// <summary>Graceful close of stdin, bounded wait, then termination of the owned process tree only.</summary>
    public async Task StopAsync(TimeSpan grace)
    {
        if (HasExited) return;
        try { _process.StandardInput.Close(); } catch (Exception) { }
        using var cts = new CancellationTokenSource(grace);
        try { await _process.WaitForExitAsync(cts.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { Kill(); }
    }

    public void Kill()
    {
        try { if (_disposed == 0 && !_process.HasExited) _process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed != 0) return;
        await StopAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
        _ = ExitCode;
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { await _pump.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch (TimeoutException) { }
        _lines.Writer.TryComplete();
        _process.Dispose();
    }

    /// <summary>Kills a previously owned process only if PID and start time both match (guards against PID reuse).</summary>
    public static bool TryKillOwned(int pid, DateTimeOffset startTimeUtc)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            if (p.HasExited) return false;
            var actual = (DateTimeOffset)p.StartTime.ToUniversalTime();
            if (Math.Abs((actual - startTimeUtc).TotalSeconds) > 2) return false;
            p.Kill(entireProcessTree: true);
            return true;
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }

    public static bool IsOwnedAlive(int pid, DateTimeOffset startTimeUtc)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited && Math.Abs(((DateTimeOffset)p.StartTime.ToUniversalTime() - startTimeUtc).TotalSeconds) <= 2;
        }
        catch (Exception) { return false; }
    }

    /// <summary>Runs a short command to completion and captures output. Used for version probes and read-only Git queries.</summary>
    public static async Task<(int ExitCode, string StdOut, string StdErr)> RunAsync(ResolvedExecutable exe, IReadOnlyList<string> args, string workingDirectory, TimeSpan timeout, CancellationToken ct = default)
    {
        await using var host = Start(new ProcessHostOptions { Executable = exe, Arguments = args, WorkingDirectory = workingDirectory });
        try { host._process.StandardInput.Close(); } catch (Exception) { }
        var so = new StringBuilder(); var se = new StringBuilder();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            await foreach (var l in host.Lines.ReadAllAsync(cts.Token).ConfigureAwait(false)) (l.IsStdErr ? se : so).AppendLine(l.Text);
            await host.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { host.Kill(); return (-1, so.ToString(), se + "timeout"); }
        return (host.ExitCode ?? -1, so.ToString(), se.ToString());
    }
}
