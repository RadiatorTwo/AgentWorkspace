namespace AgentWorkspace.Infrastructure;

/// <summary>A launchable command: the executable plus fixed prefix arguments (never user-controlled).</summary>
public sealed record ResolvedExecutable(string FileName, IReadOnlyList<string> PrefixArguments, string DisplayPath);

public static class ExecutableResolver
{
    /// <summary>Resolves an explicit path or a bare name on PATH. npm .cmd shims are unwrapped to "node script.js" so no shell is involved.</summary>
    public static ResolvedExecutable? Resolve(string nameOrPath)
    {
        var path = FindFile(nameOrPath);
        if (path == null) return null;
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (OperatingSystem.IsWindows() && ext is ".cmd" or ".bat")
        {
            var unwrapped = UnwrapNpmShim(path);
            if (unwrapped != null) return unwrapped;
            // Fixed arguments only are passed through cmd.exe by callers; untrusted data never is.
            var comspec = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
            return new ResolvedExecutable(comspec, ["/d", "/s", "/c", path], path);
        }
        return new ResolvedExecutable(path, [], path);
    }

    private static string? FindFile(string nameOrPath)
    {
        if (string.IsNullOrWhiteSpace(nameOrPath)) return null;
        if (nameOrPath.Contains(Path.DirectorySeparatorChar) || nameOrPath.Contains(Path.AltDirectorySeparatorChar) || Path.IsPathRooted(nameOrPath))
            return File.Exists(nameOrPath) ? Path.GetFullPath(nameOrPath) : null;
        var exts = OperatingSystem.IsWindows() ? new[] { ".exe", ".cmd", ".bat", "" } : [""];
        var dirs = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        foreach (var dir in dirs)
            foreach (var ext in exts)
            {
                try
                {
                    var candidate = Path.Combine(dir.Trim('"'), nameOrPath + ext);
                    if (File.Exists(candidate)) return Path.GetFullPath(candidate);
                }
                catch (ArgumentException) { }
            }
        return null;
    }

    private static ResolvedExecutable? UnwrapNpmShim(string cmdPath)
    {
        try
        {
            var text = File.ReadAllText(cmdPath);
            var m = System.Text.RegularExpressions.Regex.Match(text, @"""%dp0%\\(node_modules\\[^""]+\.js)""");
            if (!m.Success) return null;
            var dir = Path.GetDirectoryName(cmdPath)!;
            var script = Path.Combine(dir, m.Groups[1].Value);
            if (!File.Exists(script)) return null;
            var localNode = Path.Combine(dir, "node.exe");
            var node = File.Exists(localNode) ? localNode : FindFile("node");
            return node == null ? null : new ResolvedExecutable(node, [script], cmdPath);
        }
        catch (IOException) { return null; }
    }
}
