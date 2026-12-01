using Playnite.Core.Library;

namespace Playnite.Desktop.Fullscreen;

/// <summary>
/// Host-owned summary cache. A miss is keyed by both committed revisions and the explicit
/// timezone, so a tracked-session commit, a local edit, a sync or a timezone change invalidates
/// the retained periods. Only a deliberate Summary open reaches this type.
/// </summary>
internal sealed class LibrarySummaryPresenter
{
    private const int MaxCachedPeriods = 8;

    private readonly SqliteLibraryInsightsQuery query;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Dictionary<SummaryCacheKey, LibrarySummarySnapshot> cache = [];

    internal LibrarySummaryPresenter(SqliteLibraryInsightsQuery query)
    {
        this.query = query ?? throw new ArgumentNullException(nameof(query));
    }

    /// <summary>Gets how many summary snapshots were actually read from the library.</summary>
    internal int QueryCount { get; private set; }

    /// <summary>Gets the number of retained period snapshots.</summary>
    internal int CacheEntryCount
    {
        get
        {
            lock (cache)
            {
                return cache.Count;
            }
        }
    }

    internal async Task<LibrarySummarySnapshot> GetAsync(
        LibrarySummaryRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                var libraryRevision = query.LibraryRevision;
                var sessionRevision = await query.GetSessionRevisionAsync(cancellationToken).ConfigureAwait(false);
                var key = SummaryCacheKey.From(request, libraryRevision, sessionRevision);
                lock (cache)
                {
                    if (cache.TryGetValue(key, out var cached))
                    {
                        return cached;
                    }
                }

                var snapshot = await query.GetSummaryAsync(request, cancellationToken).ConfigureAwait(false);
                if (attempt < 2
                    && (snapshot.LibraryRevision != libraryRevision || snapshot.SessionRevision != sessionRevision))
                {
                    // A commit landed between the revision sample and the read; retry so the
                    // cache never stores a snapshot under newer revisions.
                    continue;
                }

                lock (cache)
                {
                    if (cache.Count >= MaxCachedPeriods)
                    {
                        cache.Clear();
                    }

                    cache[SummaryCacheKey.From(request, snapshot.LibraryRevision, snapshot.SessionRevision)] = snapshot;
                }

                QueryCount++;
                return snapshot;
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private readonly record struct SummaryCacheKey(
        long LibraryRevision,
        long SessionRevision,
        string TimeZoneId,
        LibrarySummaryPeriodKind Kind,
        int Year,
        int Month,
        int TopGames,
        bool IncludeHidden)
    {
        internal static SummaryCacheKey From(
            LibrarySummaryRequest request, long libraryRevision, long sessionRevision) =>
            new(
                libraryRevision,
                sessionRevision,
                request.TimeZone.Id,
                request.Kind,
                request.Year,
                request.Month,
                request.TopGames,
                request.PolicyValue.IncludeHidden);
    }
}
