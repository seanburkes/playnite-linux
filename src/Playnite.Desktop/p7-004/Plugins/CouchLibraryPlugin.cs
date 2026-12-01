using System.Globalization;
using Playnite.Core.Database;
using Playnite.Core.Library;
using Playnite.Core.Plugins;

namespace Playnite.Desktop.Plugins;

/// <summary>
/// Built-in, local-only Home data contributor. It projects two bounded shelves from the existing
/// library schema and caches the result by library revision and visibility policy.
/// </summary>
internal sealed class CouchLibraryPlugin : IPlaynitePlugin, IFullscreenHomeCapability
{
    internal const string PluginId = "playnite.builtin.couch-library";
    internal const int MaxShelfItems = 6;

    private static readonly PluginDescriptor DescriptorValue = new(
        PluginId,
        Guid.Empty,
        "Couch Library",
        new Version(1, 0, 0),
        PluginLoadKind.BuiltIn,
        PluginSurface.Core | PluginSurface.Fullscreen,
        PluginCapabilityKind.FullscreenHome,
        new PluginEntryPoints(),
        Description: "Local Continue and Discover shelves for the fullscreen Home route.");

    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Dictionary<HomeCacheKey, FullscreenHomeSnapshot> cache = [];
    private TimeProvider timeProvider = TimeProvider.System;
    private ILibraryInsightsQuery? insights;

    public PluginDescriptor Descriptor => DescriptorValue;

    /// <summary>Gets how many times a revision/policy miss actually queried the library.</summary>
    internal int QueryCount { get; private set; }

    /// <summary>
    /// Reuses the shell's already-open destination so a deliberate Home open does not pay a
    /// second connection and schema check. This attaches no query and reads no game rows.
    /// </summary>
    internal void AttachDatabase(string databasePath, LibraryDatabase database)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        ArgumentNullException.ThrowIfNull(database);
        insights ??= new SqliteLibraryInsightsQuery(database, databasePath);
    }

    /// <summary>Gets the number of cached revision/policy snapshots retained by the contributor.</summary>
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

    public PluginRegistration Setup(PluginContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        timeProvider = context.TimeProvider;
        return new() { FullscreenHomeProviders = [this] };
    }

    /// <inheritdoc/>
    public async Task<FullscreenHomeSnapshot> GetHomeAsync(
        FullscreenHomeRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.DatabasePath);
        cancellationToken.ThrowIfCancellationRequested();
        var query = insights
            ??= await SqliteLibraryInsightsQuery.OpenAsync(request.DatabasePath, cancellationToken).ConfigureAwait(false);
        var continueLimit = Math.Clamp(request.ContinueLimit, 1, MaxShelfItems);
        var discoverLimit = Math.Clamp(request.DiscoverLimit, 1, MaxShelfItems);

        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Sample the storage revision only after the serialization gate. The snapshot is
            // keyed by the revision it sampled before its read, so newer data can never be
            // stored under an older key; a commit that lands mid-read simply causes one retry.
            for (var attempt = 0; ; attempt++)
            {
                var revision = LibraryStorageRevision.For(request.DatabasePath);
                var key = new HomeCacheKey(revision, request.IncludeHidden, continueLimit, discoverLimit);
                lock (cache)
                {
                    if (cache.TryGetValue(key, out var cached))
                    {
                        return cached;
                    }
                }

                var snapshot = await query.GetHomeAsync(
                    new LibraryInsightsPolicy(request.IncludeHidden),
                    continueLimit,
                    discoverLimit,
                    cancellationToken).ConfigureAwait(false);
                if (snapshot.LibraryRevision != revision && attempt < 2)
                {
                    continue;
                }

                var home = new FullscreenHomeSnapshot(BuildShelves(snapshot), snapshot.LibraryRevision);
                lock (cache)
                {
                    // A bounded cache: only the newest revision/policy keys matter for a route open.
                    if (cache.Count >= 4)
                    {
                        cache.Clear();
                    }

                    cache[new HomeCacheKey(snapshot.LibraryRevision, request.IncludeHidden,
                        continueLimit, discoverLimit)] = home;
                }

                QueryCount++;
                return home;
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private FullscreenHomeShelf[] BuildShelves(LibraryInsightsSnapshot snapshot) =>
    [
        new("continue", "Continue", snapshot.Continue.Take(MaxShelfItems)
            .Select(game => Item(game, ContinueReason(game)))
            .ToArray()),
        new("discover", "Discover", snapshot.Discover.Take(MaxShelfItems)
            .Select(game => Item(game, DiscoverReason(game)))
            .ToArray()),
    ];

    private static FullscreenHomeItem Item(LibraryInsightGame game, string reason) =>
        new(game.Id, game.Name, reason, game.StoreGameId, game.PluginId, game.CoverImage, game.BackgroundImage);

    private string ContinueReason(LibraryInsightGame game)
    {
        var recency = RelativeRecency(game.LastActivity);
        return game.PlayCount == 0
            ? $"Recently active {recency}"
            : $"Last played {recency}";
    }

    private static string DiscoverReason(LibraryInsightGame game)
    {
        if (game.Favorite && game.IsInstalled && game.PlayCount == 0)
        {
            return "Favorite \u00b7 Installed \u00b7 Never played";
        }

        if (game.Favorite && game.PlayCount == 0)
        {
            return "Favorite \u00b7 Never played";
        }

        if (game.Favorite)
        {
            return "Favorite";
        }

        return game.IsInstalled && game.PlayCount == 0
            ? "Installed \u00b7 Never played"
            : "Not played recently";
    }

    private string RelativeRecency(DateTime? timestamp)
    {
        if (timestamp is not DateTime value)
        {
            return "recently";
        }

        var days = (timeProvider.GetUtcNow().UtcDateTime.Date - DateTime.SpecifyKind(value, DateTimeKind.Utc).Date).Days;
        return days switch
        {
            <= 0 => "today",
            1 => "yesterday",
            < 7 => $"{days.ToString(CultureInfo.InvariantCulture)} days ago",
            < 30 => $"{Math.Max(1, days / 7).ToString(CultureInfo.InvariantCulture)} weeks ago",
            _ => "over a month ago",
        };
    }

    private readonly record struct HomeCacheKey(long Revision, bool IncludeHidden, int ContinueLimit, int DiscoverLimit);
}
