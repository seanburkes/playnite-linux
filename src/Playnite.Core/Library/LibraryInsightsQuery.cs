using Dapper;
using Playnite.Core.Database;

namespace Playnite.Core.Library;

/// <summary>Visibility policy that participates in a Home snapshot cache key.</summary>
public sealed record LibraryInsightsPolicy(bool IncludeHidden = false);

/// <summary>Narrow detached library projection used by Home shelves.</summary>
public sealed record LibraryInsightGame(
    Guid Id,
    string Name,
    string? StoreGameId,
    Guid PluginId,
    bool IsInstalled,
    bool Favorite,
    bool Hidden,
    ulong PlaytimeSeconds,
    ulong PlayCount,
    DateTime? LastActivity,
    DateTime? Added,
    string? CoverImage,
    string? BackgroundImage);

/// <summary>Two bounded, deterministically ordered Home shelves in one library snapshot.</summary>
public sealed record LibraryInsightsSnapshot(
    IReadOnlyList<LibraryInsightGame> Continue,
    IReadOnlyList<LibraryInsightGame> Discover,
    long LibraryRevision);

/// <summary>
/// Read-only projections for a deliberate Home route. Implementations must not add library
/// state, scan every title, or perform network work.
/// </summary>
public interface ILibraryInsightsQuery
{
    /// <summary>Returns recent/continue and discover candidates in stable order.</summary>
    Task<LibraryInsightsSnapshot> GetHomeAsync(
        LibraryInsightsPolicy? policy = null,
        int continueLimit = 6,
        int discoverLimit = 6,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns lifetime totals and one bounded local calendar period. Imported lifetime playtime
    /// is reported separately and never contributes to period-tracked seconds.
    /// </summary>
    Task<LibrarySummarySnapshot> GetSummaryAsync(
        LibrarySummaryRequest request,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Indexed SQLite projections over the existing library schema. Continue reads the
/// last-activity index; Discover reads installed-but-unplayed or favorite rows. Linked titles are
/// collapsed with the existing <c>game_title_link</c> identity before either limit is applied.
/// </summary>
public sealed partial class SqliteLibraryInsightsQuery : ILibraryInsightsQuery
{
    private const string ZeroPlayCount = "00000000000000000000";

    private const string ContinueSql = """
        SELECT Id, Name, GameId, PluginId, CoverImage, BackgroundImage, IsInstalled, Favorite, Hidden,
               Playtime, PlayCount, LastActivity, Added
        FROM game
        WHERE (@IncludeHidden = 1 OR Hidden = 0)
          AND LastActivity IS NOT NULL AND LastActivity <> ''
        ORDER BY LastActivity DESC, Id ASC
        LIMIT @Limit;
        """;

    // Two key-order scans keep Discover bounded on a large library: the game table's primary
    // key supplies a deterministic candidate window without sorting every installed title.
    private const string DiscoverUnplayedSql = """
        SELECT Id, Name, GameId, PluginId, CoverImage, BackgroundImage, IsInstalled, Favorite, Hidden,
               Playtime, PlayCount, LastActivity, Added
        FROM game
        WHERE (@IncludeHidden = 1 OR Hidden = 0)
          AND IsInstalled = 1 AND PlayCount = @Zero
        ORDER BY Id ASC
        LIMIT @Limit;
        """;

    private const string DiscoverFavoriteSql = """
        SELECT Id, Name, GameId, PluginId, CoverImage, BackgroundImage, IsInstalled, Favorite, Hidden,
               Playtime, PlayCount, LastActivity, Added
        FROM game
        WHERE (@IncludeHidden = 1 OR Hidden = 0)
          AND Favorite = 1
        ORDER BY Id ASC
        LIMIT @Limit;
        """;

    private const string LinkSql = """
        SELECT GameId, SourceGameId FROM game_title_link
        WHERE GameId IN @Ids OR SourceGameId IN @Ids;
        """;

    private readonly LibraryDatabase database;
    private readonly string databasePath;

    /// <summary>Reads insights from an already-open destination.</summary>
    public SqliteLibraryInsightsQuery(LibraryDatabase database, string databasePath)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        this.database = database;
        this.databasePath = Path.GetFullPath(databasePath);
    }

    /// <summary>Opens a destination once for repeated deliberate Home reads.</summary>
    public static async Task<SqliteLibraryInsightsQuery> OpenAsync(
        string databasePath, CancellationToken cancellationToken = default) =>
        new(await LibraryDatabase.OpenAsync(databasePath, cancellationToken).ConfigureAwait(false), databasePath);

    /// <summary>Gets the destination's committed storage revision for cache keying.</summary>
    public long LibraryRevision => LibraryStorageRevision.For(databasePath);

    /// <inheritdoc/>
    public Task<LibraryInsightsSnapshot> GetHomeAsync(
        LibraryInsightsPolicy? policy = null,
        int continueLimit = 6,
        int discoverLimit = 6,
        CancellationToken cancellationToken = default)
    {
        policy ??= new LibraryInsightsPolicy();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(continueLimit);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(discoverLimit);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(continueLimit, LibraryQuery.MaxLimit);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(discoverLimit, LibraryQuery.MaxLimit);
        cancellationToken.ThrowIfCancellationRequested();
        var revision = LibraryRevision;
        return database.ReadAsync(
            session => ReadAsync(session, policy, continueLimit, discoverLimit, revision, cancellationToken),
            cancellationToken);
    }

    private static async Task<LibraryInsightsSnapshot> ReadAsync(
        LibrarySession session,
        LibraryInsightsPolicy policy,
        int continueLimit,
        int discoverLimit,
        long revision,
        CancellationToken cancellationToken)
    {
        // Fetch a bounded overscan. A dense group of linked titles may still leave the shelf
        // shorter than the requested limit; shelves are deliberately "up to" six items.
        var parameters = new
        {
            IncludeHidden = policy.IncludeHidden ? 1 : 0,
            Zero = ZeroPlayCount,
        };
        var continueRows = (await session.QueryAsync<InsightRow>(ContinueSql, new
        {
            parameters.IncludeHidden,
            Limit = Math.Min(continueLimit * 4, LibraryQuery.MaxLimit),
        }).ConfigureAwait(false)).ToArray();
        var candidateLimit = Math.Min(discoverLimit * 8, LibraryQuery.MaxLimit);
        var unplayedRows = await session.QueryAsync<InsightRow>(DiscoverUnplayedSql, new
        {
            parameters.IncludeHidden,
            parameters.Zero,
            Limit = candidateLimit,
        }).ConfigureAwait(false);
        var favoriteRows = await session.QueryAsync<InsightRow>(DiscoverFavoriteSql, new
        {
            parameters.IncludeHidden,
            Limit = candidateLimit,
        }).ConfigureAwait(false);
        var discoverRows = unplayedRows
            .Concat(favoriteRows)
            .DistinctBy(row => row.Id, StringComparer.Ordinal)
            .Select(row => row.ToGame())
            .OrderBy(game => game.IsInstalled && game.PlayCount == 0 ? 0 : 1)
            .ThenByDescending(game => game.Favorite)
            .ThenBy(game => game.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(game => game.Id)
            .ToArray();
        cancellationToken.ThrowIfCancellationRequested();

        var ids = continueRows.Select(row => row.Id)
            .Concat(discoverRows.Select(row => row.Id.ToString("D")))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var groups = ids.Length == 0
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : await ReadLinkGroupsAsync(session, ids, cancellationToken).ConfigureAwait(false);

        var continueGames = new List<LibraryInsightGame>(continueLimit);
        var claimedRoots = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in continueRows.Select(row => row.ToGame()).OrderByDescending(game => game.LastActivity).ThenBy(game => game.Id))
        {
            var root = Find(groups, row.Id.ToString("D"));
            if (!claimedRoots.Add(root))
            {
                continue;
            }

            continueGames.Add(row);
            if (continueGames.Count == continueLimit)
            {
                break;
            }
        }

        var discoverGames = new List<LibraryInsightGame>(discoverLimit);
        var seenDiscoverRoots = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in discoverRows)
        {
            var root = Find(groups, row.Id.ToString("D"));
            if (claimedRoots.Contains(root) || !seenDiscoverRoots.Add(root))
            {
                continue;
            }

            discoverGames.Add(row);
            if (discoverGames.Count == discoverLimit)
            {
                break;
            }
        }

        return new LibraryInsightsSnapshot(continueGames, discoverGames, revision);
    }

    private static async Task<Dictionary<string, string>> ReadLinkGroupsAsync(
        LibrarySession session, IReadOnlyList<string> ids, CancellationToken cancellationToken)
    {
        var groups = ids.ToDictionary(id => id, id => id, StringComparer.Ordinal);
        var links = await session.QueryAsync<LinkRow>(LinkSql, new { Ids = ids }).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        foreach (var link in links)
        {
            Union(groups, link.GameId, link.SourceGameId);
        }

        return groups;
    }

    private static string Find(Dictionary<string, string> groups, string id)
    {
        if (!groups.TryGetValue(id, out var parent))
        {
            return id;
        }

        while (!string.Equals(parent, id, StringComparison.Ordinal))
        {
            id = parent;
            parent = groups.TryGetValue(id, out var next) ? next : id;
        }

        return parent;
    }

    private static void Union(Dictionary<string, string> groups, string left, string right)
    {
        var leftRoot = Find(groups, left);
        var rightRoot = Find(groups, right);
        if (string.Equals(leftRoot, rightRoot, StringComparison.Ordinal))
        {
            return;
        }

        // The lexically smaller identity is the deterministic group root.
        if (string.CompareOrdinal(leftRoot, rightRoot) < 0)
        {
            groups[rightRoot] = leftRoot;
        }
        else
        {
            groups[leftRoot] = rightRoot;
        }
    }

    private sealed class InsightRow
    {
        public string Id { get; set; } = "";
        public string? Name { get; set; }
        public string? GameId { get; set; }
        public string PluginId { get; set; } = "";
        public string? CoverImage { get; set; }
        public string? BackgroundImage { get; set; }
        public bool IsInstalled { get; set; }
        public bool Favorite { get; set; }
        public bool Hidden { get; set; }
        public string Playtime { get; set; } = ZeroPlayCount;
        public string PlayCount { get; set; } = ZeroPlayCount;
        public string? LastActivity { get; set; }
        public string? Added { get; set; }

        public LibraryInsightGame ToGame() => new(
            Guid.Parse(Id),
            string.IsNullOrWhiteSpace(Name) ? "(unnamed)" : Name,
            GameId,
            Guid.Parse(PluginId),
            IsInstalled,
            Favorite,
            Hidden,
            ulong.Parse(Playtime, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture),
            ulong.Parse(PlayCount, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture),
            ParseTimestamp(LastActivity),
            ParseTimestamp(Added),
            CoverImage,
            BackgroundImage);

        private static DateTime? ParseTimestamp(string? value) =>
            string.IsNullOrWhiteSpace(value)
                ? null
                : DateTimeOffset.ParseExact(value, "O", System.Globalization.CultureInfo.InvariantCulture).UtcDateTime;
    }

    private sealed class LinkRow
    {
        public string GameId { get; set; } = "";
        public string SourceGameId { get; set; } = "";
    }
}
