namespace AgentWorkspace.Infrastructure;

public sealed record InstructionFile(string Path, string Name, long Length);

public static class ProjectInspector
{
    private static readonly string[] Names = ["AGENTS.md", "CLAUDE.md", "CLAUDE.local.md", ".claude/CLAUDE.md"];

    /// <summary>Discovers instruction files at the root of each directory. Read-only; files are never modified.</summary>
    public static IReadOnlyList<InstructionFile> DiscoverInstructions(IEnumerable<string> directories)
    {
        var list = new List<InstructionFile>();
        foreach (var dir in directories)
            foreach (var name in Names)
            {
                var p = Path.Combine(dir, name);
                try { if (File.Exists(p)) list.Add(new InstructionFile(p, name, new FileInfo(p).Length)); } catch (IOException) { }
            }
        return list;
    }

    /// <summary>Validates that a directory exists and is readable. Returns null when valid, otherwise the reason.</summary>
    public static string? ValidateDirectory(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path)) return "Path is empty.";
            var canonical = PathCanonicalizer.Canonicalize(path);
            if (!Directory.Exists(canonical)) return $"Directory does not exist: {canonical}";
            _ = Directory.EnumerateFileSystemEntries(canonical).Take(1).ToList();
            return null;
        }
        catch (UnauthorizedAccessException) { return "Access denied."; }
        catch (IOException ex) { return ex.Message; }
        catch (ArgumentException ex) { return ex.Message; }
    }
}
