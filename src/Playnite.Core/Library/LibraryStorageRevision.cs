namespace Playnite.Core.Library;

/// <summary>
/// Cheap committed-storage signature for a library destination. Commits append or rewrite the
/// database WAL, so the combined file times and lengths advance for local edits, syncs and
/// committed tracked sessions without opening a query or scanning game rows.
/// </summary>
public static class LibraryStorageRevision
{
    /// <summary>Returns a deterministic signature for the destination and its WAL sidecars.</summary>
    public static long For(string databasePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        var full = Path.GetFullPath(databasePath);
        long signature = 17;
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            var path = full + suffix;
            FileInfo info;
            try
            {
                info = new FileInfo(path);
                if (!info.Exists)
                {
                    continue;
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            signature = unchecked((signature * 31) + info.LastWriteTimeUtc.Ticks);
            signature = unchecked((signature * 31) + info.Length);
        }

        return signature;
    }
}
