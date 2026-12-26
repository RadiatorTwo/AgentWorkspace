namespace AgentWorkspace.Infrastructure;

/// <summary>Canonical paths with symlink/junction resolution, used for authorization and writer-exclusion decisions.</summary>
public static class PathCanonicalizer
{
    public static StringComparison Comparison => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    public static StringComparer Comparer => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>Full path with every existing link segment resolved. Non-existing tail segments are kept verbatim.</summary>
    public static string Canonicalize(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("Path is empty.", nameof(path));
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full) ?? "";
        var parts = full[root.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        var current = root;
        for (var i = 0; i < parts.Length; i++)
        {
            current = Path.Combine(current, parts[i]);
            try
            {
                FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
                if (!info.Exists) { current = Path.Combine([current, .. parts[(i + 1)..]]); break; }
                if (info.LinkTarget != null)
                {
                    var target = info.ResolveLinkTarget(returnFinalTarget: true);
                    if (target != null) current = Path.GetFullPath(target.FullName);
                }
            }
            catch (IOException) { /* unreadable segment: keep lexical path */ }
            catch (UnauthorizedAccessException) { }
        }
        return TrimSeparator(current);
    }

    public static string TrimSeparator(string p)
    {
        var root = Path.GetPathRoot(p) ?? "";
        return p.Length > root.Length ? p.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) : p;
    }

    /// <summary>True when <paramref name="path"/> equals or lies below <paramref name="root"/>. Both are canonicalized.</summary>
    public static bool IsWithin(string root, string path)
    {
        var r = Canonicalize(root); var p = Canonicalize(path);
        if (string.Equals(r, p, Comparison)) return true;
        var prefix = r.EndsWith(Path.DirectorySeparatorChar) ? r : r + Path.DirectorySeparatorChar;
        return p.StartsWith(prefix, Comparison);
    }

    /// <summary>True when either root contains the other.</summary>
    public static bool Overlaps(string a, string b) => IsWithin(a, b) || IsWithin(b, a);

    public static bool IsWithinAny(IEnumerable<string> roots, string path) => roots.Any(r => IsWithin(r, path));
}
