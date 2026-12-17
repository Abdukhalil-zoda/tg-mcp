namespace TgMcp.Server.Http;

/// <summary>
/// Small owner-only state files (tokens, accounts, admin credential): a lock file next to the target serializes writers
/// across processes (daemon and CLI), and every write goes to a temp file that is renamed over the old one, so a reader
/// never sees a half-written file. Files and the lock are created with mode 0600.
/// </summary>
public static class JsonFiles
{
    /// <summary>Mode of every state file (0600).</summary>
    public const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    /// <summary>Runs <paramref name="action"/> while holding the lock for <paramref name="path"/>.</summary>
    public static T Locked<T>(string path, Func<T> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        var dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(dir);
        var lockPath = Path.Combine(dir, "." + Path.GetFileName(path) + ".lock");
        var options = new FileStreamOptions { Mode = FileMode.OpenOrCreate, Access = FileAccess.ReadWrite, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = OwnerOnly;
        FileStream? held = null;
        for (var i = 0; held is null; i++)
        {
            try
            {
                held = new FileStream(lockPath, options);
            }
            catch (IOException) when (i < 50)
            {
                Thread.Sleep(100); // another writer holds the lock
            }
        }
        using (held)
            return action();
    }

    /// <summary>Writes <paramref name="write"/>'s output to a temp file (0600) and renames it over <paramref name="path"/>.</summary>
    public static void WriteAtomic(string path, Action<Stream> write)
    {
        ArgumentNullException.ThrowIfNull(write);
        var full = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(full)!;
        Directory.CreateDirectory(dir);
        var tmp = Path.Combine(dir, "." + Path.GetFileName(full) + "." + Guid.NewGuid().ToString("N") + ".tmp");
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = OwnerOnly;
        try
        {
            using (var stream = new FileStream(tmp, options))
            {
                write(stream);
                stream.Flush(flushToDisk: true);
            }
            File.Move(tmp, full, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    /// <summary>A cheap change stamp (size, write and creation time); null if the file does not exist or cannot be read.</summary>
    public static (long Length, DateTime Write, DateTime Change)? Stamp(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return null;
            // Files are replaced by rename, so a new file means a new creation time as well.
            return (info.Length, info.LastWriteTimeUtc, info.CreationTimeUtc);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
