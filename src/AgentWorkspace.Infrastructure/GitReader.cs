namespace AgentWorkspace.Infrastructure;

public sealed record GitFileChange(string Path, string Status);
public sealed record GitStatus(bool IsRepository, string? Branch, IReadOnlyList<GitFileChange> Changes, string? Error);

/// <summary>Read-only Git queries. This class never runs a mutating Git command.</summary>
public sealed class GitReader
{
    private readonly ResolvedExecutable? _git = ExecutableResolver.Resolve("git");
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    public async Task<GitStatus> GetStatusAsync(string directory, CancellationToken ct = default)
    {
        if (_git == null) return new GitStatus(false, null, [], "git executable not found");
        if (!Directory.Exists(directory)) return new GitStatus(false, null, [], "directory not found");
        // --no-optional-locks: do not touch the index (no background refresh writes) in the user's repository.
        var (code, so, se) = await ProcessHost.RunAsync(_git, ["--no-optional-locks", "status", "--porcelain=v1", "--branch", "-z", "--untracked-files=all"], directory, Timeout, ct).ConfigureAwait(false);
        if (code != 0) return new GitStatus(false, null, [], se.Trim());
        string? branch = null; var changes = new List<GitFileChange>();
        var entries = so.Replace("\r\n", "\n").TrimEnd('\n').Split('\0', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < entries.Length; i++)
        {
            var e = entries[i].TrimStart('\n');
            if (e.StartsWith("## ")) { branch = ParseBranch(e[3..]); continue; }
            if (e.Length < 4) continue;
            var status = e[..2]; var path = e[3..];
            if (status[0] is 'R' or 'C') i++; // skip the original path entry
            changes.Add(new GitFileChange(path, status.Trim()));
        }
        return new GitStatus(true, branch, changes, null);
    }

    private static string ParseBranch(string s)
    {
        if (s.StartsWith("No commits yet on ")) return s["No commits yet on ".Length..];
        if (s.StartsWith("HEAD (no branch)")) return "(detached)";
        var i = s.IndexOf("...", StringComparison.Ordinal);
        return i >= 0 ? s[..i] : s.Trim();
    }

    public async Task<string> GetDiffAsync(string directory, string relativePath, CancellationToken ct = default)
    {
        if (_git == null) return "";
        var (code, so, se) = await ProcessHost.RunAsync(_git, ["--no-optional-locks", "diff", "--no-color", "HEAD", "--", relativePath], directory, Timeout, ct).ConfigureAwait(false);
        if (code == 0 && so.Length > 0) return so;
        var full = Path.Combine(directory, relativePath);
        if (File.Exists(full) && new FileInfo(full).Length < 512 * 1024) return "(untracked file)\n" + await File.ReadAllTextAsync(full, ct).ConfigureAwait(false);
        return code == 0 ? so : se;
    }

    /// <summary>Snapshot used to observe (not infer) which files changed during a task: path -> status + mtime + size.</summary>
    public async Task<Dictionary<string, string>> SnapshotAsync(string directory, CancellationToken ct = default)
    {
        var st = await GetStatusAsync(directory, ct).ConfigureAwait(false);
        var map = new Dictionary<string, string>(PathCanonicalizer.Comparer);
        if (!st.IsRepository) return map;
        foreach (var c in st.Changes)
        {
            var full = Path.Combine(directory, c.Path);
            var stamp = "";
            try { if (File.Exists(full)) { var fi = new FileInfo(full); stamp = $"{fi.LastWriteTimeUtc.Ticks}:{fi.Length}"; } } catch (IOException) { }
            map[c.Path] = c.Status + "|" + stamp;
        }
        return map;
    }

    public static IReadOnlyList<string> DiffSnapshots(Dictionary<string, string> before, Dictionary<string, string> after)
    {
        var changed = new List<string>();
        foreach (var (k, v) in after) if (!before.TryGetValue(k, out var b) || b != v) changed.Add(k);
        foreach (var k in before.Keys) if (!after.ContainsKey(k)) changed.Add(k);
        changed.Sort(StringComparer.Ordinal);
        return changed;
    }
}
