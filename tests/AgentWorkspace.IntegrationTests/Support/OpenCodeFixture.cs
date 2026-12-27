using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using AgentWorkspace.Core.Permissions;
using AgentWorkspace.Core.Providers;
using AgentWorkspace.Infrastructure;
using AgentWorkspace.Providers.OpenCode;

namespace AgentWorkspace.IntegrationTests.Support;

/// <summary>
/// The adapter with the real <c>opencode</c>, a fake endpoint and temporary directories. Skips the test when OpenCode is not installed.
/// OpenCode's own data, configuration, cache and state live in a temporary directory too, so a test neither reads nor changes the user's.
/// Disposing it ends every process it started and deletes the directories.
/// </summary>
public sealed class OpenCodeFixture : IAsyncDisposable
{
    public const string EndpointId = "custom_fake";
    private readonly string _root;
    private readonly List<RecordingTransport> _transports = [];
    private readonly List<IAgentSession> _sessions = [];

    public FakeOpenAiEndpoint Fake { get; } = new();
    public string Work { get; }
    public string Extra { get; }
    public string Outside { get; }
    public string ConfigDirectory { get; }
    /// <summary>Holds what OpenCode would otherwise keep in the user's profile, among it its session database.</summary>
    public string OpenCodeHome { get; }
    /// <summary>Runs before each process starts, for example to tamper with its config file.</summary>
    public Action<ProcessHostOptions>? BeforeStart { get; set; }

    /// <summary>Changes a line on its way to OpenCode, for example to undo a protection of the adapter and test the next one.</summary>
    public Func<string, string>? RewriteSent { get; set; }

    private OpenCodeFixture()
    {
        _root = Path.Combine(Path.GetTempPath(), "aw-it", "opencode-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_root);
        _root = PathCanonicalizer.Canonicalize(_root);
        (Work, Extra, Outside, ConfigDirectory, OpenCodeHome) = (Dir("work"), Dir("extra"), Dir("outside"), Dir("config"), Dir("opencode-home"));
    }

    private string Dir(string name) => Directory.CreateDirectory(Path.Combine(_root, name)).FullName;

    public static async Task<OpenCodeFixture> CreateAsync()
    {
        Assert.SkipWhen(ExecutableResolver.Resolve("opencode") == null, "NOT VERIFIED: opencode is not on the path.");
        var fixture = new OpenCodeFixture();
        await fixture.GitAsync("init");
        return fixture;
    }

    public async Task GitAsync(params string[] args)
    {
        var (code, _, error) = await ProcessHost.RunAsync(ExecutableResolver.Resolve("git")!, args, Work, TimeSpan.FromSeconds(30));
        Assert.True(code == 0, error);
    }

    public OpenCodeProvider Provider(bool custom = true, params string[] typedModels) => new(new OpenCodeProviderOptions { ConfigDirectory = ConfigDirectory }, new SecretRedactor(),
        custom ? new OpenCodeEndpoint(EndpointId, "Fake", Fake.BaseUrl, FakeOpenAiEndpoint.Key, typedModels) : null, transportFactory: o =>
        {
            var environment = new Dictionary<string, string?>(o.Environment);
            foreach (var name in new[] { "DATA", "CONFIG", "CACHE", "STATE" }) environment[$"XDG_{name}_HOME"] = Path.Combine(OpenCodeHome, name.ToLowerInvariant());
            o = new ProcessHostOptions { Executable = o.Executable, Arguments = o.Arguments, WorkingDirectory = o.WorkingDirectory, Environment = environment, MaxLineLength = o.MaxLineLength };
            BeforeStart?.Invoke(o);
            var transport = new RecordingTransport(new ProcessLineTransport(ProcessHost.Start(o)), line => RewriteSent?.Invoke(line) ?? line);
            lock (_transports) _transports.Add(transport);
            return transport;
        });

    public SessionOptions Options(PermissionPolicy? policy = null) => new()
    {
        LocalSessionId = "it", WorkingDirectory = Work, Model = FakeOpenAiEndpoint.Models[0], Permissions = policy ?? PermissionPolicy.ReadOnly, IdleTimeout = TimeSpan.FromMinutes(5),
    };

    public async Task<IAgentSession> StartAsync(SessionOptions? options = null)
    {
        var session = await Provider().StartSessionAsync(options ?? Options(), TestContext.Current.CancellationToken);
        _sessions.Add(session);
        return session;
    }

    /// <summary>Every line exchanged with every process, unredacted: "&gt; " sent, "&lt; " received, "! " standard error.</summary>
    public IReadOnlyList<string> Wire { get { lock (_transports) return [.. _transports.SelectMany(t => t.Snapshot())]; } }

    /// <summary>The <c>session/request_permission</c> requests OpenCode sent, as their <c>toolCall</c> objects.</summary>
    public IReadOnlyList<JsonObject> PermissionRequests => [.. Received().Where(m => (string?)m["method"] == "session/request_permission").Select(m => m["params"]!["toolCall"]!.AsObject())];

    /// <summary>The JSON-RPC messages OpenCode sent.</summary>
    public IEnumerable<JsonObject> Received() => Wire.Where(l => l.StartsWith("< {", StringComparison.Ordinal)).Select(l => JsonNode.Parse(l[2..])!.AsObject());

    /// <summary>For failure messages.</summary>
    public string Describe(IEnumerable<AgentEvent> events) => Real.Describe(events) + "\nWIRE:\n" + string.Join("\n", Wire.Select(l => l.Length > 1500 ? l[..1500] + "…" : l));

    public async ValueTask DisposeAsync()
    {
        foreach (var session in _sessions) await session.DisposeAsync();
        // Normally a no-op: covers a process whose session was never returned.
        foreach (var transport in _transports) await transport.DisposeAsync();
        await Fake.DisposeAsync();
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                // git marks its object files read-only, which Directory.Delete refuses.
                foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
                Directory.Delete(_root, recursive: true);
                return;
            }
            // Windows releases a directory only a moment after the process that had it open is gone.
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 20) { await Task.Delay(250); }
        }
    }

    private sealed class RecordingTransport : ILineTransport
    {
        private readonly ILineTransport _inner;
        private readonly Channel<ProcessLine> _lines = Channel.CreateUnbounded<ProcessLine>();
        private readonly List<string> _wire = [];
        private readonly Func<string, string> _rewrite;

        public RecordingTransport(ILineTransport inner, Func<string, string> rewrite)
        {
            (_inner, _rewrite) = (inner, rewrite);
            _ = Task.Run(async () =>
            {
                await foreach (var line in inner.Lines.ReadAllAsync()) { Add((line.IsStdErr ? "! " : "< ") + line.Text); _lines.Writer.TryWrite(line); }
                _lines.Writer.TryComplete();
            });
        }

        private void Add(string line) { lock (_wire) _wire.Add(line); }
        public string[] Snapshot() { lock (_wire) return [.. _wire]; }
        public ChannelReader<ProcessLine> Lines => _lines.Reader;
        public OwnedProcessIdentity? Identity => _inner.Identity;
        public bool HasExited => _inner.HasExited;
        public int? ExitCode => _inner.ExitCode;
        public Task WriteLineAsync(string line, CancellationToken ct = default) { line = _rewrite(line); Add("> " + line); return _inner.WriteLineAsync(line, ct); }
        public void Kill() => _inner.Kill();
        public ValueTask DisposeAsync() => _inner.DisposeAsync();
    }
}
