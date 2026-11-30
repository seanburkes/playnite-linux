using System.Collections.Concurrent;

namespace Playnite.Core.Database;

/// <summary>
/// Monotonic in-process revision per library destination. Every committed write advances the
/// revision so read caches can tell a stale snapshot from a current one without scanning.
/// </summary>
/// <remarks>
/// The counter is process-local: a destination written by another process is not observed here.
/// Callers that need cross-process freshness must reopen the destination.
/// </remarks>
public static class LibraryRevisions
{
    private static readonly ConcurrentDictionary<string, long> Revisions = new(StringComparer.Ordinal);

    /// <summary>Returns the current committed revision for a canonical destination path.</summary>
    public static long For(string databasePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        return Revisions.TryGetValue(databasePath, out var revision) ? revision : 0;
    }

    internal static void Advance(string databasePath) =>
        Revisions.AddOrUpdate(databasePath, 1, static (_, current) => current == long.MaxValue ? current : current + 1);
}
