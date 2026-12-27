namespace AgentWorkspace.Desktop.Services;

/// <summary>
/// The directory for the OpenCode configs of this app instance: <c>run-&lt;guid&gt;</c> with a <c>lock</c> file that stays open while the instance runs.
/// Creating it also removes the directories of instances that ended without cleaning up. Nothing else in the parent is touched:
/// the data directory is configurable, so the parent may be OpenCode's own directory. A <c>run-*</c> directory without a lock file
/// is left alone too: it may be foreign, or belong to an instance that is just creating its lock.
/// </summary>
public sealed class OpenCodeRunDirectory : IDisposable
{
    private const string LockName = "lock";
    private readonly FileStream? _lock;

    public OpenCodeRunDirectory(string parent)
    {
        Path = System.IO.Path.Combine(parent, "run-" + Guid.NewGuid().ToString("N"));
        BestEffort(() =>
        {
            if (!Directory.Exists(parent)) return;
            foreach (var other in Directory.GetDirectories(parent, "run-*")) BestEffort(() => DeleteUnused(other));
        });
        FileStream? held = null;
        // On failure the app still starts; the OpenCode provider reports the error when it writes a config.
        BestEffort(() =>
        {
            Directory.CreateDirectory(Path);
            held = new FileStream(System.IO.Path.Combine(Path, LockName), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        });
        _lock = held;
    }

    public string Path { get; }

    /// <summary>Throws an <see cref="IOException"/> while another instance holds the lock.</summary>
    private static void DeleteUnused(string directory)
    {
        var file = System.IO.Path.Combine(directory, LockName);
        // A link leads to a directory this app did not create.
        if (!File.Exists(file) || File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint)) return;
        // Opened first: outside Windows a file can be deleted although another process holds it. The lock goes last, so that a failed cleanup is tried again at the next start.
        using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            foreach (var config in Directory.GetFiles(directory, "*.json")) File.Delete(config);
        Directory.Delete(directory, recursive: true);
    }

    public void Dispose()
    {
        _lock?.Dispose();
        BestEffort(() => { if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true); });
    }

    private static void BestEffort(Action action)
    {
        try { action(); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
