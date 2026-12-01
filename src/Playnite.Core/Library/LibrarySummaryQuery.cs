using Playnite.Core.Database;

namespace Playnite.Core.Library;

public sealed partial class SqliteLibraryInsightsQuery
{
    private const string SummaryCountsSql = """
        SELECT COUNT(*) AS TotalGames,
               COALESCE(SUM(g.IsInstalled), 0) AS InstalledGames,
               COALESCE(SUM(g.Favorite), 0) AS FavoriteGames,
               COALESCE(TOTAL(MAX(0, CAST(g.Playtime AS INTEGER) - COALESCE(t.Tracked, 0))), 0) AS ImportedLifetimeSeconds
        FROM game g
        LEFT JOIN (
            SELECT GameId, SUM(CAST(TrackedSeconds AS INTEGER)) AS Tracked
            FROM session_history
            GROUP BY GameId
        ) t ON t.GameId = g.Id
        WHERE (@IncludeHidden = 1 OR g.Hidden = 0);
        """;

    private const string SummaryLifetimeSql = """
        SELECT COALESCE(TOTAL(CAST(s.TrackedSeconds AS INTEGER)), 0) AS TrackedSeconds,
               MIN(s.StartedUtc) AS EarliestTrackedUtc
        FROM session_history s
        JOIN game g ON g.Id = s.GameId
        WHERE (@IncludeHidden = 1 OR g.Hidden = 0);
        """;

    private const string SummaryPeriodSql = """
        SELECT s.Id, s.GameId, s.StartedUtc, s.EndedUtc, s.TrackedSeconds, g.Name, g.CoverImage
        FROM session_history s
        JOIN game g ON g.Id = s.GameId
        WHERE (@IncludeHidden = 1 OR g.Hidden = 0)
          AND s.StartedUtc < @EndUtc AND s.EndedUtc >= @StartUtc
        ORDER BY s.StartedUtc ASC, s.Id ASC;
        """;

    /// <summary>Gets the committed session-history revision used to invalidate summary caches.</summary>
    public Task<long> GetSessionRevisionAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return database.ReadAsync(
            session => session.QuerySingleOrDefaultAsync<long>(
                "SELECT Revision FROM session_history_state WHERE Id = 1;"),
            cancellationToken);
    }

    /// <inheritdoc/>
    public Task<LibrarySummarySnapshot> GetSummaryAsync(
        LibrarySummaryRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Year is < 1 or > 9999)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "The summary year is outside the calendar domain.");
        }

        if (request.Month is < 1 or > 12)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "The summary month is outside the calendar domain.");
        }

        if (request.TopGames is < 1 or > LibrarySummaryLimits.MaxTopGames)
        {
            throw new ArgumentOutOfRangeException(nameof(request),
                $"A summary asks for between 1 and {LibrarySummaryLimits.MaxTopGames} top games.");
        }

        var (startUtc, endUtc) = LibrarySummaryPeriods.Range(request.Kind, request.Year, request.Month, request.TimeZone);
        var revision = LibraryRevision;
        cancellationToken.ThrowIfCancellationRequested();
        return database.ReadAsync(
            session => ReadSummaryAsync(session, request, startUtc, endUtc, revision, cancellationToken),
            cancellationToken);
    }

    private static async Task<LibrarySummarySnapshot> ReadSummaryAsync(
        LibrarySession session,
        LibrarySummaryRequest request,
        DateTime startUtc,
        DateTime endUtc,
        long libraryRevision,
        CancellationToken cancellationToken)
    {
        var includeHidden = request.PolicyValue.IncludeHidden ? 1 : 0;
        var counts = await session.QuerySingleOrDefaultAsync<SummaryCountRow>(
            SummaryCountsSql, new { IncludeHidden = includeHidden }).ConfigureAwait(false)
            ?? new SummaryCountRow();
        var lifetime = await session.QuerySingleOrDefaultAsync<SummaryLifetimeRow>(
            SummaryLifetimeSql, new { IncludeHidden = includeHidden }).ConfigureAwait(false)
            ?? new SummaryLifetimeRow();
        var periodRows = (await session.QueryAsync<SummarySessionRow>(SummaryPeriodSql, new
        {
            IncludeHidden = includeHidden,
            StartUtc = StorageValues.Timestamp(startUtc),
            EndUtc = StorageValues.Timestamp(endUtc),
        }).ConfigureAwait(false)).ToArray();
        var sessionRevision = await session.QuerySingleOrDefaultAsync<long>(
            "SELECT Revision FROM session_history_state WHERE Id = 1;").ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        var trackedSeconds = ToUnsigned(lifetime.TrackedSeconds);
        var earliestTracked = StorageValues.Timestamp(lifetime.EarliestTrackedUtc);
        var topTracker = new Dictionary<Guid, PeriodGameAccumulator>();
        var periodSessionCount = 0;
        foreach (var row in periodRows)
        {
            var started = StorageValues.Timestamp(row.StartedUtc)!.Value;
            var ended = StorageValues.Timestamp(row.EndedUtc)!.Value;
            var overlapStart = started > startUtc ? started : startUtc;
            var overlapEnd = ended < endUtc ? ended : endUtc;
            if (overlapEnd <= overlapStart)
            {
                // A confirmed zero-duration session still counts when it landed inside the
                // period. If it carries confirmed seconds, they belong to that instant's period.
                if (started == ended && started >= startUtc && started < endUtc)
                {
                    periodSessionCount++;
                    Accumulate(topTracker, row, StorageValues.Unsigned(row.TrackedSeconds));
                }

                continue;
            }

            periodSessionCount++;
            Accumulate(topTracker, row, AllocateSeconds(
                StorageValues.Unsigned(row.TrackedSeconds), started, ended, overlapStart, overlapEnd));
        }

        var topGames = topTracker.Values
            .OrderByDescending(game => game.Seconds)
            .ThenBy(game => game.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(game => game.GameId)
            .Take(request.TopGames)
            .Select(game => new LibrarySummaryTopGame(
                game.GameId, game.Name, game.Seconds, game.SessionCount, game.CoverImage))
            .ToArray();
        var totals = new LibrarySummaryTotals(
            counts.TotalGames,
            counts.InstalledGames,
            counts.FavoriteGames,
            ToUnsigned(counts.ImportedLifetimeSeconds),
            trackedSeconds);
        var period = new LibrarySummaryPeriod(
            request.Kind,
            request.Year,
            request.Month,
            startUtc,
            endUtc,
            topTracker.Values.Aggregate(0UL, (sum, game) => sum + game.Seconds),
            periodSessionCount,
            topGames);
        return new LibrarySummarySnapshot(totals, period, earliestTracked, libraryRevision, sessionRevision);
    }

    private static ulong ToUnsigned(double value) => value <= 0
        ? 0
        : value >= ulong.MaxValue ? ulong.MaxValue : (ulong)value;

    private static void Accumulate(
        Dictionary<Guid, PeriodGameAccumulator> topTracker, SummarySessionRow row, ulong allocated)
    {
        if (allocated == 0)
        {
            return;
        }

        var gameId = Guid.Parse(row.GameId);
        if (!topTracker.TryGetValue(gameId, out var accumulator))
        {
            accumulator = new PeriodGameAccumulator(gameId, row.Name ?? "(unnamed)", row.CoverImage);
            topTracker[gameId] = accumulator;
        }

        accumulator.Seconds += allocated;
        accumulator.SessionCount++;
    }

    // A tracked interval is normally the full wall-clock duration. When the tracker skipped a
    // stretch, distribute its confirmed seconds by exact UTC position. Allocating from a single
    // cumulative function makes every requested period's shares add back to the session total,
    // so a second that straddles midnight, a month or a year is never silently dropped.
    internal static ulong AllocateSeconds(
        ulong trackedSeconds, DateTime started, DateTime ended, DateTime overlapStart, DateTime overlapEnd)
    {
        if (trackedSeconds == 0 || overlapEnd <= overlapStart)
        {
            return 0;
        }

        var durationTicks = (ended - started).Ticks;
        if (durationTicks <= 0)
        {
            return overlapStart <= started && started < overlapEnd ? trackedSeconds : 0;
        }

        var startOffset = Math.Clamp((overlapStart - started).Ticks, 0L, durationTicks);
        var endOffset = Math.Clamp((overlapEnd - started).Ticks, 0L, durationTicks);
        return AllocatedAt(trackedSeconds, endOffset, durationTicks)
            - AllocatedAt(trackedSeconds, startOffset, durationTicks);
    }

    private static ulong AllocatedAt(ulong trackedSeconds, long offsetTicks, long durationTicks)
    {
        if (offsetTicks <= 0)
        {
            return 0;
        }

        if (offsetTicks >= durationTicks)
        {
            return trackedSeconds;
        }

        return (ulong)((UInt128)trackedSeconds * (ulong)offsetTicks / (ulong)durationTicks);
    }

    private sealed class SummaryCountRow
    {
        public int TotalGames { get; set; }
        public int InstalledGames { get; set; }
        public int FavoriteGames { get; set; }
        public double ImportedLifetimeSeconds { get; set; }
    }

    private sealed class SummaryLifetimeRow
    {
        public double TrackedSeconds { get; set; }
        public string? EarliestTrackedUtc { get; set; }
    }

    private sealed class SummarySessionRow
    {
        public string Id { get; set; } = "";
        public string GameId { get; set; } = "";
        public string? Name { get; set; }
        public string? CoverImage { get; set; }
        public string StartedUtc { get; set; } = "";
        public string EndedUtc { get; set; } = "";
        public string TrackedSeconds { get; set; } = "00000000000000000000";
    }

    private sealed class PeriodGameAccumulator(Guid gameId, string name, string? coverImage)
    {
        public Guid GameId { get; } = gameId;
        public string Name { get; } = name;
        public string? CoverImage { get; } = coverImage;
        public ulong Seconds { get; set; }
        public int SessionCount { get; set; }
    }
}
