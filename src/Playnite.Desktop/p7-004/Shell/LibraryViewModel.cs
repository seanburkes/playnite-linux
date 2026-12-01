using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Globalization;
using Playnite.Core.Database;
using Playnite.Core.Library;
using Playnite.Core.Models;
using Playnite.Core.Plugins;
using Playnite.Core.Queries;
using Playnite.Desktop.Plugins;
using Playnite.Steam;
using Playnite.Steam.Sync;

namespace Playnite.Desktop.Shell;

/// <summary>One displayed library row, detached from the database session.</summary>
public sealed record LibraryRow(Guid Id, string Name, string GameId)
{
    public Guid PluginId { get; init; }

    internal uint? SteamPlayAppId { get; init; }

    internal string? HeroicPlayUri { get; init; }

    internal string? LunaPlayUrl { get; init; }

    internal string? PluginPlayUri { get; init; }

    public bool IsInstalled { get; init; }

    public bool Favorite { get; init; }

    public bool OverrideInstallState { get; init; }

    internal string? MetadataSources { get; init; }

    public bool Hidden { get; init; }

    public bool IsSteam { get; init; }

    internal SteamUpdateDisplayState UpdateState { get; init; }

    internal bool HasUpdateEvidence { get; init; }

    public DateTimeOffset? SteamLastUpdated { get; init; }

    /// <summary>
    /// An installed Steam game always has an update answer (unknown until a sync, then pending or
    /// up to date). An uninstalled game only carries one when a manifest was actually observed, so
    /// an imported or removed row does not invent an update state it never had.
    /// </summary>
    public bool HasUpdateStatus => IsSteam && (IsInstalled || HasUpdateEvidence);

    public string UpdateStatusDisplay => HasUpdateStatus
        ? SteamUpdateStatusText.Label(UpdateState)
        : string.Empty;

    /// <summary>
    /// The display value plus the manifest timestamp only when the state is a positive claim.
    /// Timestamps are evidence from the last local sync, not a live update check.
    /// </summary>
    public string UpdateStatusDetail
    {
        get
        {
            if (!HasUpdateStatus)
            {
                return string.Empty;
            }

            var label = UpdateStatusDisplay;
            return UpdateState != SteamUpdateDisplayState.Unknown && SteamLastUpdated is { } updated
                ? string.Create(CultureInfo.InvariantCulture, $"{label} · last updated {updated.UtcDateTime:yyyy-MM-dd}")
                : label;
        }
    }

    public string UpdateStatusAutomationName => HasUpdateStatus
        ? $"Steam update status: {UpdateStatusDisplay}"
        : string.Empty;

    public ulong PlaytimeSeconds { get; init; }

    public ulong PlayCount { get; init; }

    public bool HasFilePlayAction { get; init; }

    internal bool HasEmulatorPlayAction { get; init; }

    internal bool CanBrowseFileActions { get; init; }

    internal PluginLaunchKind LaunchKind { get; init; }

    internal string? PluginSourceDisplay { get; init; }

    internal string? PluginStatusLabel { get; init; }

    internal bool HasTrackedPlayAction => HasFilePlayAction || HasEmulatorPlayAction;

    public string LaunchTargetDisplay { get; init; } = "Not configured";

    public bool CanPlay =>
        SteamPlayAppId is not null
        || HasTrackedPlayAction
        || HeroicPlayUri is not null
        || LunaPlayUrl is not null
        || !string.IsNullOrEmpty(PluginPlayUri);

    public string PlayCountDisplay => PlayCount switch
    {
        0 => "0",
        1 => "1 play",
        _ => string.Create(CultureInfo.InvariantCulture, $"{PlayCount} plays"),
    };

    internal const int HeroMaxPlatforms = 1;
    internal const int HeroMaxGenres = 2;
    internal const int HeroMaxSeries = 1;
    internal const int DetailsMaxListItems = 4;
    internal const int DetailsMaxTags = 8;

    public ReleaseDate? ReleaseDate { get; init; }

    public int? ReleaseYear { get; init; }

    public int? UserScore { get; init; }

    public int? CriticScore { get; init; }

    public int? CommunityScore { get; init; }

    public IReadOnlyList<string> Genres { get; init; } = [];

    public IReadOnlyList<string> Publishers { get; init; } = [];

    public IReadOnlyList<string> Developers { get; init; } = [];

    public IReadOnlyList<string> Platforms { get; init; } = [];

    public IReadOnlyList<string> Tags { get; init; } = [];

    public IReadOnlyList<string> Series { get; init; } = [];

    public string? CompletionStatus { get; init; }

    public DateTime? LastActivity { get; init; }

    public string? CoverImage { get; init; }

    public string? BackgroundImage { get; init; }

    public string? Icon { get; init; }

    public string? Description { get; init; }

    public string FormattedDescription => DescriptionTextFormatter.Format(Description);

    public string? Version { get; init; }

    public string? InstallDirectory { get; init; }

    public string? GroupLabel { get; init; }

    internal PluginGameSnapshot ToPluginSnapshot() =>
        new(Id, Name, GameId, PluginId, IsInstalled, PlaytimeSeconds, ReleaseYear);

    internal bool MatchesPluginCommand(PluginCommandDescriptor command) =>
        command.SourceId is null || command.SourceId == Guid.Empty || command.SourceId == PluginId;

    public string Initials => ComputeInitials(Name);

    public string StatusLabel => PluginStatusLabel ?? (IsInstalled ? "Installed" : "Not installed");

    public string SourceDisplay => PluginSourceDisplay ?? (PluginId != Guid.Empty
        ? StoreCatalog.GetDisplayName(PluginId)
        : IsSteam ? "Steam" : "Library");

    public string ReleaseYearDisplay => ReleaseYear is int year
        ? year.ToString(CultureInfo.InvariantCulture)
        : "Unknown";

    public string ReleaseDateDisplay
    {
        get
        {
            if (ReleaseDate is { Year: > 0 } date)
            {
                if (date.Month is int month && date.Day is int day)
                {
                    return string.Create(CultureInfo.InvariantCulture, $"{date.Year:D4}-{month:D2}-{day:D2}");
                }

                if (date.Month is int onlyMonth)
                {
                    return string.Create(CultureInfo.InvariantCulture, $"{date.Year:D4}-{onlyMonth:D2}");
                }

                return string.Create(CultureInfo.InvariantCulture, $"{date.Year:D4}");
            }

            return ReleaseYear is int year && year > 0
                ? string.Create(CultureInfo.InvariantCulture, $"{year:D4}")
                : string.Empty;
        }
    }

    public string PublishersDisplay => FormatBoundedList(Publishers, DetailsMaxListItems, includeOverflowSuffix: true);

    public string DevelopersDisplay => FormatBoundedList(Developers, DetailsMaxListItems, includeOverflowSuffix: true);

    public string PlatformsDisplay => FormatBoundedList(Platforms, DetailsMaxListItems, includeOverflowSuffix: true);

    public string GenresDisplay => FormatBoundedList(Genres, DetailsMaxListItems, includeOverflowSuffix: true);

    public string SeriesDisplay => FormatBoundedList(Series, DetailsMaxListItems, includeOverflowSuffix: true);

    public string TagsDisplay => FormatBoundedList(Tags, DetailsMaxTags, includeOverflowSuffix: true);

    public string CompletionStatusDisplay => string.IsNullOrWhiteSpace(CompletionStatus) ? string.Empty : CompletionStatus.Trim();

    public string ScoresDisplay
    {
        get
        {
            var parts = new List<string>(3);
            if (CriticScore is int critic)
            {
                parts.Add(string.Create(CultureInfo.InvariantCulture, $"Critic {critic}/100"));
            }

            if (CommunityScore is int community)
            {
                parts.Add(string.Create(CultureInfo.InvariantCulture, $"Community {community}/100"));
            }

            if (UserScore is int user)
            {
                parts.Add(string.Create(CultureInfo.InvariantCulture, $"User {user}/100"));
            }

            return parts.Count == 0 ? string.Empty : string.Join(" · ", parts);
        }
    }

    public bool HasPublishers => PublishersDisplay.Length > 0;

    public bool HasDevelopers => DevelopersDisplay.Length > 0;

    public bool HasReleaseDate => ReleaseDateDisplay.Length > 0;

    public bool HasPlatforms => PlatformsDisplay.Length > 0;

    public bool HasGenres => GenresDisplay.Length > 0;

    public bool HasSeries => SeriesDisplay.Length > 0;

    public bool HasTags => TagsDisplay.Length > 0;

    public bool HasCompletionStatus => CompletionStatusDisplay.Length > 0;

    public bool HasScores => ScoresDisplay.Length > 0;

    public bool HasRichMetadata =>
        HasPublishers || HasDevelopers || HasReleaseDate || HasPlatforms || HasGenres
        || HasSeries || HasTags || HasCompletionStatus || HasScores;

    public string PublishersAutomationName => FormatAutomationValue("Publishers", PublishersDisplay);

    public string DevelopersAutomationName => FormatAutomationValue("Developers", DevelopersDisplay);

    public string ReleaseDateAutomationName => FormatAutomationValue("Release date", ReleaseDateDisplay);

    public string PlatformsAutomationName => FormatAutomationValue("Platforms", PlatformsDisplay);

    public string GenresAutomationName => FormatAutomationValue("Genres", GenresDisplay);

    public string SeriesAutomationName => FormatAutomationValue("Series", SeriesDisplay);

    public string TagsAutomationName => FormatAutomationValue("Tags", TagsDisplay);

    public string CompletionStatusAutomationName => FormatAutomationValue("Completion status", CompletionStatusDisplay);

    public string ScoresAutomationName => FormatAutomationValue("Scores", ScoresDisplay);

    public string HeroMetadataDisplay
    {
        get
        {
            var parts = new List<string>(6);
            AddPart(parts, SourceDisplay);
            AddPart(parts, StatusLabel);
            AddPart(parts, UpdateStatusDisplay);
            AddPart(parts, FormatBoundedList(Platforms, HeroMaxPlatforms, includeOverflowSuffix: false));
            AddPart(parts, FormatBoundedList(Genres, HeroMaxGenres, includeOverflowSuffix: false));
            AddPart(parts, FormatBoundedList(Series, HeroMaxSeries, includeOverflowSuffix: false));
            return string.Join(" · ", parts);
        }
    }

    public string UserScoreDisplay => UserScore is int score
        ? string.Create(CultureInfo.InvariantCulture, $"{score}/100")
        : "Unrated";

    public string LastPlayedDisplay => LastActivity is DateTime dt && dt > DateTime.MinValue
        ? dt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
        : "Never";

    public string PlaytimeDisplay
    {
        get
        {
            if (PlaytimeSeconds == 0)
            {
                return "Never played";
            }

            if (PlaytimeSeconds < 3600)
            {
                var minutes = Math.Max(1UL, PlaytimeSeconds / 60);
                return string.Create(CultureInfo.InvariantCulture, $"{minutes}m");
            }

            var hours = PlaytimeSeconds / 3600;
            var remMinutes = (PlaytimeSeconds % 3600) / 60;
            return remMinutes > 0
                ? string.Create(CultureInfo.InvariantCulture, $"{hours}h {remMinutes}m")
                : string.Create(CultureInfo.InvariantCulture, $"{hours}h");
        }
    }

    public string CardSubtitle
    {
        get
        {
            var yearText = ReleaseYear is int year ? year.ToString(CultureInfo.InvariantCulture) : null;
            var playtimeText = PlaytimeSeconds > 0 ? PlaytimeDisplay : StatusLabel;
            return yearText is not null ? $"{yearText} · {playtimeText}" : playtimeText;
        }
    }

    private static string ComputeInitials(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "?";
        }

        var parts = name.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length >= 2)
        {
            return string.Concat(char.ToUpperInvariant(parts[0][0]), char.ToUpperInvariant(parts[1][0]));
        }

        var single = parts[0];
        return single.Length >= 2
            ? string.Concat(char.ToUpperInvariant(single[0]), char.ToUpperInvariant(single[1]))
            : char.ToUpperInvariant(single[0]).ToString();
    }

    private static void AddPart(List<string> parts, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            parts.Add(value.Trim());
        }
    }

    private static string FormatAutomationValue(string label, string value) =>
        value.Length > 0 ? $"{label}: {value}" : label;

    internal static string FormatBoundedList(IReadOnlyList<string>? items, int maxItems, bool includeOverflowSuffix)
    {
        if (items is null || items.Count == 0 || maxItems <= 0)
        {
            return string.Empty;
        }

        var valid = new List<string>(items.Count);
        foreach (var item in items)
        {
            if (!string.IsNullOrWhiteSpace(item))
            {
                valid.Add(item.Trim());
            }
        }

        if (valid.Count == 0)
        {
            return string.Empty;
        }

        if (valid.Count <= maxItems)
        {
            return string.Join(", ", valid);
        }

        var head = string.Join(", ", valid.Take(maxItems));
        return includeOverflowSuffix
            ? string.Create(CultureInfo.InvariantCulture, $"{head}, +{valid.Count - maxItems} more")
            : head;
    }
}

/// <summary>One dynamic source filter option surfaced in the library source selector.</summary>
internal sealed record LibrarySourceFilterOption(Guid? PluginId, string Label, LibrarySourceFilter? LegacyFilter)
{
    public override string ToString() => Label;
}

/// <summary>The bounded quick-filter selection owned by the p7-004 library query bar.</summary>
internal sealed record LibraryCollection(Guid? Id, string Name)
{
    public override string ToString() => Name;
}

public enum LibraryFilterMode
{
    All,
    Installed,
    Uninstalled,
    Hidden,
    Favorite,
}

internal readonly record struct GameFlagToggleResult(bool Found, bool NewValue);

/// <summary>
/// Instance-owned library state for the ContentHost pilot. The database destination is the new
/// app-owned XDG data file; the frozen v10 fixture is only ever read by tests, never opened here.
/// Bounded p6-012 windows come from <see cref="LibraryService.ListAsync"/> in the selected order;
/// p7-004 adds the search term, quick filter, sort, grouping, artwork metadata, and on-demand
/// Steam sync reload while preserving the p7-003 selection, details and paging behaviour.
/// </summary>
public sealed class LibraryViewModel
{
    public const int PageSize = 50;
    private static readonly Guid SteamPluginId = new(SteamLibrarySyncService.SteamPluginId);

    private readonly string databasePath;
    private readonly PluginHost plugins;
    private readonly bool ownsPlugins;
    private LibraryDatabase? database;
    private LibraryService? service;
    private volatile MetadataNameLookup metadataLookup = MetadataNameLookup.Empty;
    private int metadataLookupReadCount;
    private int pageOffset;
    private int? pageLimit = PageSize;
    private CancellationToken lifetimeToken;
    private CancellationTokenSource? lifetimeCts;
    private CancellationToken currentQueryToken;
    private CancellationTokenSource? queryCts;
    private long generation;

    /// <summary>
    /// Test-only seam: when set, the query pipeline is replaced so a test can hold one query in
    /// flight while a superseding query completes. Production always uses the p6-001 service.
    /// </summary>
    internal Func<LibraryQuery, CancellationToken, Task<LibraryPage>>? QueryExecutor { get; set; }

    /// <summary>The token of the most recently started query, for targeted supersession handling.</summary>
    internal CancellationToken QueryToken => currentQueryToken;

    internal CancellationToken LifetimeToken => lifetimeCts?.Token ?? lifetimeToken;

    internal int MetadataLookupReadCount => Volatile.Read(ref metadataLookupReadCount);

    internal string DatabasePath => databasePath;

    internal LibraryDatabase? Database => database;

    internal PluginHost Plugins => plugins;

    internal async Task TryPublishSessionEventAsync(
        string eventName,
        Guid gameId,
        Guid pluginId,
        CancellationToken cancellationToken)
    {
        try
        {
            await plugins.PublishEventAsync(
                new PluginEvent(eventName, TimeProvider.System.GetUtcNow(), gameId, pluginId),
                cancellationToken).ConfigureAwait(false);
        }
        catch (ObjectDisposedException exception)
        {
            Console.Error.WriteLine($"Skipping plugin event '{eventName}' after shutdown ({exception.GetType().Name}).");
        }
    }

    internal LibraryViewModel CreateIndependentView() => new(databasePath, plugins, ownsPlugins: false);

    public LibraryViewModel(string databasePath)
        : this(databasePath, pluginHost: null, ownsPlugins: true)
    {
    }

    internal LibraryViewModel(string databasePath, PluginHost? pluginHost, bool ownsPlugins = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        this.databasePath = databasePath;
        if (pluginHost is null)
        {
            plugins = DesktopPluginHostFactory.CreateForLibrary(databasePath);
            this.ownsPlugins = true;
        }
        else
        {
            plugins = pluginHost;
            this.ownsPlugins = ownsPlugins;
        }

        SteamUpdates = ResolveSteamUpdates(plugins);
        SourceFilterOptions = BuildSourceFilterOptions(plugins);
    }

    /// <summary>
    /// Session-scoped Steam update evidence. It is owned by the active Steam sync provider so a
    /// sync performed through the plugin host updates the rows the library renders.
    /// </summary>
    internal SteamUpdateSnapshotStore SteamUpdates { get; }

    private static SteamUpdateSnapshotStore ResolveSteamUpdates(PluginHost plugins) =>
        plugins.TryGetSyncProvider(SteamPlugin.PluginId, out var provider)
            && provider is ISteamUpdateSnapshotSource source
            ? source.SteamUpdates
            : new SteamUpdateSnapshotStore();

    public IReadOnlyList<LibraryRow> Rows { get; private set; } = [];

    public LibraryRow? Selected { get; private set; }

    public int TotalCount { get; private set; }

    public string Status { get; private set; } = "unloaded";

    /// <summary>The active v10 name-search term; blank means an unfiltered list.</summary>
    public string SearchTerm { get; private set; } = string.Empty;

    /// <summary>The active bounded quick filter.</summary>
    public LibraryFilterMode FilterMode { get; private set; } = LibraryFilterMode.All;

    /// <summary>The active p6-012 sort key.</summary>
    public SortOrder SortBy { get; private set; } = SortOrder.Name;

    /// <summary>The active sort direction; it applies only to the primary key.</summary>
    public bool Descending { get; private set; }

    /// <summary>The active library grouping key.</summary>
    public LibraryGroupBy GroupBy { get; private set; } = LibraryGroupBy.None;

    /// <summary>The active store source filter.</summary>
    internal IReadOnlyList<LibraryCollection> Collections { get; private set; } = [new(null, "All collections")];

    internal Guid? CollectionId { get; private set; }

    internal string? ActiveCollectionName => Collections.FirstOrDefault(collection => collection.Id == CollectionId && collection.Id.HasValue)?.Name;

    internal Task SetCollectionAsync(Guid? collectionId)
    {
        CollectionId = collectionId;
        return ApplyQueryAsync();
    }

    public LibrarySourceFilter SourceFilter { get; private set; } = LibrarySourceFilter.All;

    internal IReadOnlyList<LibrarySourceFilterOption> SourceFilterOptions { get; private set; } = [];

    internal Guid? SourcePluginFilterId { get; private set; }

    internal string? SourcePluginFilterLabel { get; private set; }

    /// <summary>Groups returned for the active page when <see cref="GroupBy"/> is active.</summary>
    public IReadOnlyList<LibraryGroup> Groups { get; private set; } = [];

    public bool HasActiveFilters =>
        !string.IsNullOrWhiteSpace(SearchTerm)
        || FilterMode != LibraryFilterMode.All
        || GroupBy != LibraryGroupBy.None
        || SourceFilter != LibrarySourceFilter.All
        || SourcePluginFilterId is not null
        || CollectionId is not null;

    /// <summary>A stable, testable summary of the current query state.</summary>
    public string QueryStatus
    {
        get
        {
            var baseStatus = GroupBy == LibraryGroupBy.None
                ? $"Search: {SearchTerm} | Filter: {FilterMode} | Sort: {SortBy} | Direction: {(Descending ? "desc" : "asc")}"
                : $"Search: {SearchTerm} | Filter: {FilterMode} | Sort: {SortBy} | Direction: {(Descending ? "desc" : "asc")} | Group: {GroupBy}";
            if (SourceFilter != LibrarySourceFilter.All)
            {
                baseStatus += $" | Source: {SourceFilter}";
            }
            else if (SourcePluginFilterId is not null && !string.IsNullOrWhiteSpace(SourcePluginFilterLabel))
            {
                baseStatus += $" | Source: {SourcePluginFilterLabel}";
            }
            return ActiveCollectionName is { } name ? $"{baseStatus} | Collection: {name}" : baseStatus;
        }
    }

    internal void UseContinuousListing() => pageLimit = null;

    internal void UseInitialFilter(LibraryFilterMode mode)
    {
        if (!Enum.IsDefined(mode))
        {
            throw new ArgumentOutOfRangeException(nameof(mode));
        }

        FilterMode = mode;
    }

    public int PageCount => pageLimit is int limit ? (TotalCount == 0 ? 1 : (TotalCount + limit - 1) / limit) : 1;

    public int CurrentPage => pageLimit is int limit ? pageOffset / limit + 1 : 1;

    public bool CanGoPrevious => pageLimit is not null && CurrentPage > 1;

    public bool CanGoNext => pageLimit is not null && CurrentPage < PageCount;

    public string PageIndicator => $"Page {CurrentPage} / {PageCount}";

    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var directory = Path.GetDirectoryName(databasePath)
            ?? throw new ArgumentException("The library path must have a parent directory.", nameof(databasePath));
        Directory.CreateDirectory(directory);
        database = await LibraryDatabase.OpenAsync(databasePath, cancellationToken).ConfigureAwait(false);
        service = new LibraryService(database);
        lifetimeCts?.Cancel();
        lifetimeCts?.Dispose();
        lifetimeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lifetimeToken = lifetimeCts.Token;
        await HeroicLibrarySyncRunner.RepairPlaceholderGogTitlesAsync(
            database,
            TimeProvider.System.GetUtcNow().UtcDateTime,
            lifetimeToken).ConfigureAwait(false);
        lifetimeToken.ThrowIfCancellationRequested();
        await LoadPageAsync(0, lifetimeToken).ConfigureAwait(false);
    }

    public Task LoadPageAsync(int offset, CancellationToken cancellationToken = default)
        => LoadPageAsyncCore(offset, cancellationToken, Interlocked.Increment(ref generation));

    private async Task LoadPageAsyncCore(int offset, CancellationToken cancellationToken, long requestGeneration)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        var service = this.service ?? throw new InvalidOperationException("The library has not been opened.");
        cancellationToken.ThrowIfCancellationRequested();
        var (categories, lookup) = await database!.ReadAsync(async session =>
        {
            var storedCategories = await session.Metadata<Category>().GetAllAsync().ConfigureAwait(false);
            var metadata = await ReadMetadataLookupAsync(session, cancellationToken).ConfigureAwait(false);
            return (storedCategories, metadata);
        }, cancellationToken).ConfigureAwait(false);
        var collectionId = categories.Any(category => category.Value.Id == CollectionId) ? CollectionId : null;
        var sourceOptions = BuildSourceFilterOptions(plugins);
        var effectiveSourceFilter = SourceFilter;
        var effectiveSourcePluginId = SourcePluginFilterId;
        var effectiveSourceLabel = SourcePluginFilterLabel;
        if (effectiveSourcePluginId is Guid activeSourceId && !sourceOptions.Any(option => option.PluginId == activeSourceId))
        {
            effectiveSourceFilter = LibrarySourceFilter.All;
            effectiveSourcePluginId = null;
            effectiveSourceLabel = null;
        }

        var effectiveOffset = pageLimit is null ? 0 : offset;
        var query = new LibraryQuery(
            Filter: CreateFilter(collectionId, effectiveSourcePluginId, effectiveSourceFilter),
            SortBy: SortBy,
            Descending: Descending,
            GroupBy: GroupBy,
            Offset: effectiveOffset,
            Limit: pageLimit);

        var page = await QueryPageAsync(service, query, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        var groupLabels = BuildGroupLabels(query.GroupBy, page.Groups);

        // Compute the whole result before publishing it. A superseded request never writes its
        // rows, selection or status over the current query's result.
        var rows = page.Games
            .Select(game => CreateRow(game.Value, lookup, groupLabels.GetValueOrDefault(game.Value.Id)))
            .ToArray();
        var first = rows.Length > 0 ? rows[0] : null;
        var selected = first is null ? null : await LoadDetailsAsync(first, lookup, allowRefresh: false, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (requestGeneration != Volatile.Read(ref generation))
        {
            return;
        }

        metadataLookup = lookup;
        CollectionId = collectionId;
        SourceFilter = effectiveSourceFilter;
        SourcePluginFilterId = effectiveSourcePluginId;
        SourcePluginFilterLabel = effectiveSourceLabel;
        if (!sourceOptions.SequenceEqual(SourceFilterOptions))
        {
            SourceFilterOptions = sourceOptions;
        }

        var collections = new LibraryCollection[] { new(null, "All collections") }
            .Concat(categories.Select(category => new LibraryCollection(category.Value.Id, category.Value.Name ?? "(unnamed)"))
                .OrderBy(category => category.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(category => category.Id))
            .ToArray();
        if (!collections.SequenceEqual(Collections))
        {
            Collections = collections;
        }

        pageOffset = effectiveOffset;
        TotalCount = page.TotalCount;
        Groups = page.Groups;
        Rows = rows;
        Selected = selected;
        Status = TotalCount == 0 ? "empty" : "loaded";
    }

    private async Task<LibraryPage> QueryPageAsync(LibraryService service, LibraryQuery query, CancellationToken cancellationToken)
    {
        if (QueryExecutor is not null)
        {
            return await QueryExecutor(query, cancellationToken).ConfigureAwait(false);
        }

        // A blank term uses the bounded p6-012 list path; a real term goes through the v10 matcher.
        return string.IsNullOrWhiteSpace(SearchTerm)
            ? await service.ListAsync(query, cancellationToken).ConfigureAwait(false)
            : await service.SearchAsync(SearchTerm, query, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Applies a query change: cancels the previous in-flight query and reloads the first bounded
    /// page under the current term, filter, sort and group. Paging is always reset to page 1.
    /// </summary>
    public Task ApplyQueryAsync(CancellationToken cancellationToken = default)
    {
        queryCts?.Cancel();
        queryCts?.Dispose();
        var token = cancellationToken == default ? lifetimeToken : cancellationToken;
        queryCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        currentQueryToken = queryCts.Token;
        return LoadPageAsync(0, currentQueryToken);
    }

    /// <summary>Sets the v10 name-search term (trimmed) and reloads page 1.</summary>
    public Task SetSearchTermAsync(string term, CancellationToken cancellationToken = default)
    {
        SearchTerm = term?.Trim() ?? string.Empty;
        return ApplyQueryAsync(cancellationToken);
    }

    /// <summary>Sets the bounded quick filter and reloads page 1.</summary>
    public Task SetFilterAsync(LibraryFilterMode mode, CancellationToken cancellationToken = default)
    {
        if (!Enum.IsDefined(mode))
        {
            throw new ArgumentOutOfRangeException(nameof(mode));
        }

        FilterMode = mode;
        return ApplyQueryAsync(cancellationToken);
    }

    /// <summary>Sets the sort key and direction and reloads page 1.</summary>
    public Task SetSortAsync(SortOrder sortBy, bool descending, CancellationToken cancellationToken = default)
    {
        if (!Enum.IsDefined(sortBy))
        {
            throw new ArgumentOutOfRangeException(nameof(sortBy));
        }

        SortBy = sortBy;
        Descending = descending;
        return ApplyQueryAsync(cancellationToken);
    }

    /// <summary>Flips the sort direction and reloads page 1.</summary>
    public Task SetDescendingAsync(bool descending, CancellationToken cancellationToken = default)
    {
        Descending = descending;
        return ApplyQueryAsync(cancellationToken);
    }

    /// <summary>Sets the grouping key and reloads page 1.</summary>
    public Task SetGroupByAsync(LibraryGroupBy groupBy, CancellationToken cancellationToken = default)
    {
        if (!Enum.IsDefined(groupBy))
        {
            throw new ArgumentOutOfRangeException(nameof(groupBy));
        }

        GroupBy = groupBy;
        return ApplyQueryAsync(cancellationToken);
    }

    /// <summary>Filters the library to a single store source (or All) and reloads page 1.</summary>
    public Task SetSourceFilterAsync(LibrarySourceFilter sourceFilter, CancellationToken cancellationToken = default)
    {
        if (!Enum.IsDefined(sourceFilter))
        {
            throw new ArgumentOutOfRangeException(nameof(sourceFilter));
        }

        SourceFilter = sourceFilter;
        SourcePluginFilterId = StoreCatalog.TryGetFilterPluginId(sourceFilter, out var id) ? id : null;
        SourcePluginFilterLabel = SourcePluginFilterId is not null ? StoreCatalog.GetFilterLabel(sourceFilter) : null;
        return ApplyQueryAsync(cancellationToken);
    }

    internal Task SetSourceFilterOptionAsync(LibrarySourceFilterOption option, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(option);
        SourceFilter = option.LegacyFilter ?? LibrarySourceFilter.All;
        SourcePluginFilterId = option.PluginId;
        SourcePluginFilterLabel = option.PluginId is not null ? option.Label : null;
        return ApplyQueryAsync(cancellationToken);
    }

    /// <summary>Resets search, filter, store source, and grouping back to defaults and reloads page 1.</summary>
    public Task ResetFiltersAsync(CancellationToken cancellationToken = default)
    {
        SearchTerm = string.Empty;
        FilterMode = LibraryFilterMode.All;
        GroupBy = LibraryGroupBy.None;
        SourceFilter = LibrarySourceFilter.All;
        SourcePluginFilterId = null;
        SourcePluginFilterLabel = null;
        CollectionId = null;
        return ApplyQueryAsync(cancellationToken);
    }

    /// <summary>Reloads the active page after an out-of-band sync or edit, clamping past-end offsets.</summary>
    public async Task ReloadCurrentPageAsync(CancellationToken cancellationToken = default)
    {
        await LoadPageAsync(pageOffset, cancellationToken).ConfigureAwait(false);
        if (pageLimit is int limit && pageOffset > 0 && Rows.Count == 0 && TotalCount > 0)
        {
            var lastValidOffset = ((TotalCount - 1) / limit) * limit;
            await LoadPageAsync(lastValidOffset, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Loads the selected row's details through the service; used by the real row control.</summary>
    public async Task SelectAsync(LibraryRow? row, CancellationToken cancellationToken = default)
    {
        if (row is null)
        {
            Selected = null;
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();
        Selected = await LoadDetailsAsync(row, metadataLookup, allowRefresh: true, cancellationToken).ConfigureAwait(false);
    }

    public async Task NextPageAsync(CancellationToken cancellationToken = default)
    {
        if (!CanGoNext || pageLimit is not int limit)
        {
            return;
        }

        await LoadPageAsync(CurrentPage * limit, cancellationToken).ConfigureAwait(false);
    }

    public async Task PreviousPageAsync(CancellationToken cancellationToken = default)
    {
        if (!CanGoPrevious || pageLimit is not int limit)
        {
            return;
        }

        await LoadPageAsync((CurrentPage - 2) * limit, cancellationToken).ConfigureAwait(false);
    }

    private LibraryFilter? CreateFilter(Guid? collectionId, Guid? sourcePluginId, LibrarySourceFilter sourceFilter)
    {
        Guid pluginId = Guid.Empty;
        var hasStoreFilter = sourcePluginId is Guid explicitId
            ? (pluginId = explicitId) == explicitId
            : StoreCatalog.TryGetFilterPluginId(sourceFilter, out pluginId);
        if (FilterMode == LibraryFilterMode.All && !hasStoreFilter && collectionId is null)
        {
            return null;
        }

        var settings = new FilterSettings();
        switch (FilterMode)
        {
            case LibraryFilterMode.Installed:
                settings.IsInstalled = true;
                break;
            case LibraryFilterMode.Uninstalled:
                settings.IsUnInstalled = true;
                break;
            case LibraryFilterMode.Hidden:
                settings.Hidden = true;
                break;
            case LibraryFilterMode.Favorite:
                settings.Favorite = true;
                break;
        }

        if (hasStoreFilter)
        {
            settings.Library = new IdItemFilterItemProperties { Ids = [pluginId] };
        }

        if (collectionId is Guid categoryId)
        {
            settings.Category = new IdItemFilterItemProperties { Ids = [categoryId] };
        }

        return LibraryFilter.FromSettings(settings);
    }

    private async Task<LibraryRow> LoadDetailsAsync(
        LibraryRow row,
        MetadataNameLookup lookup,
        bool allowRefresh,
        CancellationToken cancellationToken)
    {
        var observedGeneration = Volatile.Read(ref generation);
        var (detail, refreshedLookup) = await database!.ReadAsync(async session =>
        {
            var stored = await session.Games.GetAsync(row.Id).ConfigureAwait(false);
            if (stored is null)
            {
                return (row with
                {
                    SteamPlayAppId = null,
                    HeroicPlayUri = null,
                    LunaPlayUrl = null,
                    PluginPlayUri = null,
                    LaunchKind = PluginLaunchKind.None,
                    HasFilePlayAction = false,
                    HasEmulatorPlayAction = false,
                    LaunchTargetDisplay = "Not configured",
                }, (MetadataNameLookup?)null);
            }

            var game = stored.Value;
            MetadataNameLookup? updatedLookup = null;
            var activeLookup = lookup;
            if (allowRefresh && !activeLookup.ContainsAllReferences(game))
            {
                updatedLookup = (await ReadMetadataLookupAsync(session, cancellationToken).ConfigureAwait(false))
                    .WithKnownMissingReferences(game);
                activeLookup = updatedLookup;
            }

            var origin = await session.StoreMetadata.GetAsync(row.Id).ConfigureAwait(false);
            var source = StoreCatalog.GetDisplayName(game.PluginId, plugins);
            var fields = new List<string>(2);
            if (!string.IsNullOrWhiteSpace(game.Description))
            {
                fields.Add($"Description · {(game.Description == origin?.ImportedDescription ? source : "Library")}");
            }
            if (!string.IsNullOrWhiteSpace(game.CoverImage))
            {
                fields.Add($"Cover · {(game.CoverImage == origin?.ImportedCover ? source : "Library")}");
            }

            return (CreateRow(game, activeLookup, row.GroupLabel) with { MetadataSources = string.Join("  |  ", fields) }, updatedLookup);
        }, cancellationToken).ConfigureAwait(false);

        if (refreshedLookup is not null && observedGeneration == Volatile.Read(ref generation))
        {
            metadataLookup = refreshedLookup;
        }

        return detail;
    }

    internal Task<TitlePreferenceState> ReadTitlePreferencesAsync(Guid? gameId) =>
        database!.ReadAsync(async session =>
        {
            var preference = await session.Titles.GetLibraryPreferenceAsync().ConfigureAwait(false);
            if (gameId is not Guid id)
            {
                return new TitlePreferenceState(preference, null, null, []);
            }

            var game = await session.Games.GetAsync(id).ConfigureAwait(false)
                ?? throw new KeyNotFoundException($"Game {id} was not found.");
            return new TitlePreferenceState(preference, CreateRow(game.Value, metadataLookup),
                await session.Titles.GetAsync(id).ConfigureAwait(false),
                await session.Titles.GetLinkedTitlesAsync(id).ConfigureAwait(false));
        }, LifetimeToken);

    internal Task<IEnumerable<StoreTitleCandidate>> FindLinkCandidatesAsync(Guid gameId, string search) =>
        database!.ReadAsync(session => session.Titles.FindLinkCandidatesAsync(gameId, search), LifetimeToken);

    internal async Task SaveTitlePreferenceAsync(Guid? gameId, TitlePreferenceSelection selection)
    {
        var previousSelection = Selected?.Id;
        await database!.WriteAsync(async session =>
        {
            var now = DateTime.UtcNow;
            if (gameId is Guid id && selection.UnlinkProviderId is Guid unlink)
            {
                await session.Titles.UnlinkAsync(id, unlink, now).ConfigureAwait(false);
            }
            else if (gameId is Guid game)
            {
                await session.Titles.SetGamePreferenceAsync(game, selection.ProviderId, now,
                    selection.PersonalTitle, selection.LinkSourceId).ConfigureAwait(false);
            }
            else
            {
                await session.Titles.SetLibraryPreferenceAsync(selection.ProviderId ?? Guid.Empty, now).ConfigureAwait(false);
            }
            return true;
        }, LifetimeToken).ConfigureAwait(false);
        await ReloadCurrentPageAsync(LifetimeToken).ConfigureAwait(false);
        if ((gameId ?? previousSelection) is Guid selectedId && Rows.Any(row => row.Id == selectedId))
        {
            await SelectByIdAsync(selectedId, LifetimeToken).ConfigureAwait(false);
        }
    }

    internal Task<StoredGame?> GetStoredGameAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var currentService = service ?? throw new InvalidOperationException("The library has not been opened.");
        return currentService.GetAsync(id, cancellationToken);
    }

    internal async Task<bool> SelectByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var match = Rows.FirstOrDefault(row => row.Id == id);
        if (match is not null)
        {
            await SelectAsync(match, cancellationToken).ConfigureAwait(false);
            return true;
        }

        var stored = await GetStoredGameAsync(id, cancellationToken).ConfigureAwait(false);
        if (stored is null)
        {
            return false;
        }

        Selected = CreateRow(stored.Value, metadataLookup);
        return true;
    }

    internal Task<GameFlagToggleResult> ToggleFavoriteAsync(Guid gameId, CancellationToken cancellationToken = default) =>
        ToggleGameFlagAsync(gameId, static game => game.Favorite = !game.Favorite, cancellationToken);

    internal Task<GameFlagToggleResult> ToggleHiddenAsync(Guid gameId, CancellationToken cancellationToken = default) =>
        ToggleGameFlagAsync(gameId, static game => game.Hidden = !game.Hidden, cancellationToken);

    private async Task<GameFlagToggleResult> ToggleGameFlagAsync(
        Guid gameId,
        Func<Game, bool> toggle,
        CancellationToken cancellationToken)
    {
        if (service is null)
        {
            throw new InvalidOperationException("The library has not been opened.");
        }

        var db = database ?? await LibraryDatabase.OpenAsync(databasePath, cancellationToken).ConfigureAwait(false);
        var result = await db.WriteAsync(async session =>
        {
            var existing = await session.Games.GetAsync(gameId).ConfigureAwait(false);
            if (existing is null)
            {
                return new GameFlagToggleResult(false, false);
            }

            var game = existing.Value;
            var newValue = toggle(game);
            game.Modified = TimeProvider.System.GetUtcNow().UtcDateTime;
            await session.Games.UpdateAsync(new StoredGame(game, existing.LegacyJson)).ConfigureAwait(false);
            return new GameFlagToggleResult(true, newValue);
        }, cancellationToken).ConfigureAwait(false);

        if (result.Found)
        {
            await ReloadCurrentPageAsync(cancellationToken).ConfigureAwait(false);
        }

        return result;
    }

    internal async Task<Guid> AddCustomGameAsync(
        GameLaunchEditorResult input,
        Func<string, string?>? toolResolver = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (service is null)
        {
            throw new InvalidOperationException("The library has not been opened.");
        }

        var plan = GameLaunchPlanner.CreatePlayAction(
            input.ExecutablePath,
            input.Arguments,
            input.WorkingDirectory,
            input.UseGameMode,
            input.UseMangoHud,
            toolResolver);
        if (plan.Action is null || !string.IsNullOrWhiteSpace(plan.Error))
        {
            throw new ArgumentException(plan.Error ?? "Invalid launch configuration.", nameof(input));
        }

        var name = input.Name.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("Game name is required.", nameof(input));
        }

        var db = database ?? await LibraryDatabase.OpenAsync(databasePath, cancellationToken).ConfigureAwait(false);
        var id = Guid.NewGuid();
        var workDir = string.IsNullOrWhiteSpace(input.WorkingDirectory)
            ? Path.GetDirectoryName(input.ExecutablePath.Trim()) ?? string.Empty
            : input.WorkingDirectory.Trim();
        var game = new Game(id, "custom-" + id.ToString("N")[..8], name)
        {
            IsInstalled = true,
            Description = string.IsNullOrWhiteSpace(input.Description) ? null : input.Description.Trim(),
            InstallDirectory = string.IsNullOrWhiteSpace(workDir) ? null : workDir,
            GameActions = [plan.Action],
        };

        await db.WriteAsync(async session =>
        {
            await session.Games.AddAsync(new StoredGame(game)).ConfigureAwait(false);
            return true;
        }, cancellationToken).ConfigureAwait(false);

        await ReloadCurrentPageAsync(cancellationToken).ConfigureAwait(false);
        await SelectByIdAsync(id, cancellationToken).ConfigureAwait(false);
        return id;
    }

    internal async Task UpdateLaunchActionAsync(
        Guid gameId,
        GameLaunchEditorResult input,
        Func<string, string?>? toolResolver = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (service is null)
        {
            throw new InvalidOperationException("The library has not been opened.");
        }

        var plan = GameLaunchPlanner.CreatePlayAction(
            input.ExecutablePath,
            input.Arguments,
            input.WorkingDirectory,
            input.UseGameMode,
            input.UseMangoHud,
            toolResolver);
        if (plan.Action is null || !string.IsNullOrWhiteSpace(plan.Error))
        {
            throw new ArgumentException(plan.Error ?? "Invalid launch configuration.", nameof(input));
        }

        var db = database ?? await LibraryDatabase.OpenAsync(databasePath, cancellationToken).ConfigureAwait(false);
        await db.WriteAsync(async session =>
        {
            var existing = await session.Games.GetAsync(gameId).ConfigureAwait(false)
                ?? throw new KeyNotFoundException($"Game {gameId} was not found.");
            var game = existing.Value;
            var newName = input.Name.Trim();
            var renamed = !string.IsNullOrWhiteSpace(newName) && game.Name != newName;
            if (renamed)
            {
                game.Name = newName;
            }

            game.Description = string.IsNullOrWhiteSpace(input.Description) ? null : input.Description.Trim();
            game.IsInstalled = true;
            if (game.PluginId != Guid.Empty)
            {
                game.OverrideInstallState = true;
            }
            var resolvedWorkDir = string.IsNullOrWhiteSpace(input.WorkingDirectory)
                ? Path.GetDirectoryName(input.ExecutablePath.Trim())
                : input.WorkingDirectory.Trim();
            game.InstallDirectory = string.IsNullOrWhiteSpace(resolvedWorkDir) ? null : resolvedWorkDir;

            var existingActions = game.GameActions?.Where(action => action is not null).ToList() ?? [];
            var filePlayIndex = existingActions.FindIndex(action =>
                action.IsPlayAction && action.Type == GameActionType.File);
            if (filePlayIndex >= 0)
            {
                existingActions[filePlayIndex] = plan.Action;
            }
            else
            {
                existingActions.Insert(0, plan.Action);
            }

            game.GameActions = new System.Collections.ObjectModel.ObservableCollection<GameAction>(existingActions);
            await session.Games.UpdateAsync(new StoredGame(game, existing.LegacyJson)).ConfigureAwait(false);
            if (renamed && await session.Titles.GetAsync(gameId).ConfigureAwait(false) is not null)
            {
                await session.Titles.SetGamePreferenceAsync(gameId, Guid.Empty, DateTime.UtcNow, newName).ConfigureAwait(false);
            }
            return true;
        }, cancellationToken).ConfigureAwait(false);

        await ReloadCurrentPageAsync(cancellationToken).ConfigureAwait(false);
        await SelectByIdAsync(gameId, cancellationToken).ConfigureAwait(false);
    }

    internal async Task<Guid> SaveLunaGameAsync(LunaGameInput input, Guid? gameId, CancellationToken cancellationToken)
    {
        var db = database ?? throw new InvalidOperationException("The library has not been opened.");
        var name = input.Name.Trim();
        var url = LunaPlayRequest.ParseGameUrl(input.Url)
            ?? throw new ArgumentException(LunaPlayRequest.InvalidUrlMessage, nameof(input));
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var id = gameId ?? Guid.NewGuid();
        await db.WriteAsync(async session =>
        {
            var existing = gameId is null ? null : await session.Games.GetAsync(id).ConfigureAwait(false)
                ?? throw new KeyNotFoundException($"Game {id} was not found.");
            var game = existing?.Value ?? new Game(id, url.AbsolutePath, name) { PluginId = StoreCatalog.LunaPluginId };
            if (game.PluginId != StoreCatalog.LunaPluginId)
            {
                throw new InvalidOperationException("Only Amazon Luna games can be edited here.");
            }

            game.GameId = url.AbsolutePath;
            var renamed = game.Name != name;
            game.Name = name;
            var action = LunaPlayRequest.FindPlayAction(game);
            if (action is null)
            {
                action = new GameAction { Name = "Play", Type = GameActionType.URL, IsPlayAction = true };
                game.GameActions ??= [];
                game.GameActions.Insert(0, action);
            }

            action.Path = url.AbsoluteUri;
            if (existing is null)
            {
                await session.Games.AddAsync(new StoredGame(game)).ConfigureAwait(false);
            }
            else
            {
                await session.Games.UpdateAsync(new StoredGame(game, existing.LegacyJson)).ConfigureAwait(false);
                if (renamed && await session.Titles.GetAsync(id).ConfigureAwait(false) is not null)
                {
                    await session.Titles.SetGamePreferenceAsync(id, Guid.Empty, DateTime.UtcNow, name).ConfigureAwait(false);
                }
            }

            return true;
        }, cancellationToken).ConfigureAwait(false);

        await ReloadCurrentPageAsync(cancellationToken).ConfigureAwait(false);
        await SelectByIdAsync(id, cancellationToken).ConfigureAwait(false);
        return id;
    }

    internal async Task<(int Added, int Updated)> ImportSnesFolderAsync(
        string folder, SnesRomProfile profile, string? core, CancellationToken cancellationToken)
    {
        var db = database ?? throw new InvalidOperationException("The library has not been opened.");
        var paths = await Task.Run(() => SnesRomProfile.Scan(folder, cancellationToken), cancellationToken)
            .ConfigureAwait(false);
        var counts = await db.WriteAsync(async session =>
        {
            var added = 0;
            var updated = 0;
            foreach (var path in paths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var id = SnesRomProfile.LibraryId(path);
                var existing = await session.Games.GetAsync(id).ConfigureAwait(false);
                if (existing is null)
                {
                    var name = Path.GetFileNameWithoutExtension(path);
                    var game = new Game(id, path, name)
                    {
                        PluginId = SnesRomProfile.SourceId,
                        IsInstalled = true,
                        Roms = new ObservableCollection<GameRom> { new(name, path) },
                        GameActions = [profile.CreateAction(core)],
                    };
                    await session.Games.AddAsync(new StoredGame(game)).ConfigureAwait(false);
                    added++;
                }
                else
                {
                    var game = existing.Value;
                    if (game.PluginId != SnesRomProfile.SourceId || game.GameId != path)
                    {
                        throw new InvalidOperationException("The SNES ROM has a conflicting library identity.");
                    }

                    var action = SnesRomProfile.FindAction(game);
                    if (action?.EmulatorId == profile.Id && action.Path == core)
                    {
                        continue;
                    }

                    game.GameActions ??= [];
                    if (action is not null)
                    {
                        game.GameActions.Remove(action);
                    }

                    game.GameActions.Insert(0, profile.CreateAction(core));
                    await session.Games.UpdateAsync(existing).ConfigureAwait(false);
                    updated++;
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            return (added, updated);
        }, cancellationToken).ConfigureAwait(false);

        await ReloadCurrentPageAsync(cancellationToken).ConfigureAwait(false);
        return counts;
    }

    private async Task<MetadataNameLookup> ReadMetadataLookupAsync(LibrarySession session, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Interlocked.Increment(ref metadataLookupReadCount);
        var genres = await session.Metadata<Genre>().GetAllAsync().ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var companies = await session.Metadata<Company>().GetAllAsync().ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var platforms = await session.Metadata<Playnite.Core.Models.Platform>().GetAllAsync().ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var series = await session.Metadata<Series>().GetAllAsync().ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var tags = await session.Metadata<Tag>().GetAllAsync().ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var completionStatuses = await session.Metadata<CompletionStatus>().GetAllAsync().ConfigureAwait(false);
        return MetadataNameLookup.Create(genres, companies, platforms, series, tags, completionStatuses);
    }

    private LibraryRow CreateRow(Game game, MetadataNameLookup lookup, string? groupLabel = null)
    {
        var isSteam = game.PluginId == SteamPluginId;
        var steamUpdate = isSteam
            && FlatpakSteamLauncher.TryParseAppId(game.GameId, out var updateAppId)
            && SteamUpdates.Current.Find(updateAppId) is { } evidence
            ? evidence
            : null;
        var hasSourceInfo = plugins.TryGetSource(game.PluginId, out var sourceInfo);
        var hasLaunchProvider = plugins.TryGetLaunchProvider(game.PluginId, out var launchProvider);
        PluginLaunchSpec? pluginLaunch = null;
        if (hasLaunchProvider)
        {
            try
            {
                pluginLaunch = launchProvider.DescribeLaunch(game);
            }
            catch (Exception)
            {
                pluginLaunch = new PluginLaunchSpec(PluginLaunchKind.None, "Plugin error", Error: "Plugin failed to describe launch.");
            }
        }

        uint? steamAppId = isSteam && pluginLaunch is { Kind: PluginLaunchKind.UriHandoff, CanLaunch: true }
            && FlatpakSteamLauncher.TryParseAppId(game.GameId, out var appId) && appId != 0
            ? appId
            : null;
        var heroicUri = StoreCatalog.IsHeroicStore(game.PluginId)
            && pluginLaunch is { Kind: PluginLaunchKind.UriHandoff, CanLaunch: true, Uri: { Length: > 0 } hUri }
            ? hUri
            : null;

        var isCloudStreaming = hasSourceInfo && sourceInfo.IsCloudStreaming;
        var lunaUrl = game.PluginId == StoreCatalog.LunaPluginId && pluginLaunch is { Kind: PluginLaunchKind.BrowserHandoff }
            ? pluginLaunch.Uri
            : null;
        var pluginPlayUri = lunaUrl is null
            && steamAppId is null
            && heroicUri is null
            && pluginLaunch is { Kind: PluginLaunchKind.BrowserHandoff or PluginLaunchKind.UriHandoff, CanLaunch: true, Uri: { Length: > 0 } uri }
            ? uri
            : null;
        var hasPluginTracked = pluginLaunch is { Kind: PluginLaunchKind.TrackedProcess, CanLaunch: true };
        var canBrowseFileActions = !isCloudStreaming
            && pluginLaunch is not { Kind: PluginLaunchKind.BrowserHandoff };
        var hasFilePlay = canBrowseFileActions
            && GameLaunchPlanner.FindFilePlayAction(game) is not null;
        var launchTarget = pluginLaunch is not null
            && (pluginLaunch.Kind is PluginLaunchKind.TrackedProcess or PluginLaunchKind.BrowserHandoff || !hasFilePlay)
            && (pluginLaunch.CanLaunch || pluginLaunch.Error is not null)
            ? pluginLaunch.TargetDisplay
            : GameLaunchPlanner.DescribeLaunchTarget(game, game.PluginId, steamAppId, plugins);
        var sourceDisplay = hasSourceInfo
            ? sourceInfo.DisplayName
            : StoreCatalog.GetDisplayName(game.PluginId, plugins);
        var statusLabel = hasSourceInfo && !string.IsNullOrWhiteSpace(sourceInfo.DefaultStatusLabel)
            ? sourceInfo.DefaultStatusLabel
            : game.IsInstalled ? "Installed" : "Not installed";

        return new LibraryRow(game.Id, game.Name ?? "(unnamed)", game.GameId ?? string.Empty)
        {
            PluginId = game.PluginId,
            SteamPlayAppId = steamAppId,
            HeroicPlayUri = heroicUri,
            LunaPlayUrl = lunaUrl,
            PluginPlayUri = pluginPlayUri,
            HasFilePlayAction = hasFilePlay,
            HasEmulatorPlayAction = hasPluginTracked,
            CanBrowseFileActions = canBrowseFileActions,
            LaunchKind = pluginLaunch is { CanLaunch: true } ? pluginLaunch.Kind : PluginLaunchKind.None,
            PluginSourceDisplay = sourceDisplay,
            PluginStatusLabel = statusLabel,
            LaunchTargetDisplay = launchTarget,
            IsInstalled = game.IsInstalled,
            Favorite = game.Favorite,
            OverrideInstallState = game.OverrideInstallState,
            Hidden = game.Hidden,
            IsSteam = isSteam,
            UpdateState = steamUpdate?.DisplayState ?? SteamUpdateDisplayState.Unknown,
            HasUpdateEvidence = steamUpdate is not null,
            SteamLastUpdated = steamUpdate?.LastUpdated,
            PlaytimeSeconds = game.Playtime,
            PlayCount = game.PlayCount,
            ReleaseDate = game.ReleaseDate is { Year: > 0 } releaseDate ? releaseDate : null,
            ReleaseYear = game.ReleaseYear,
            UserScore = game.UserScore,
            CriticScore = game.CriticScore,
            CommunityScore = game.CommunityScore,
            Genres = lookup.ResolveGenres(game.GenreIds),
            Publishers = lookup.ResolveCompanies(game.PublisherIds),
            Developers = lookup.ResolveCompanies(game.DeveloperIds),
            Platforms = lookup.ResolvePlatforms(game.PlatformIds),
            Tags = lookup.ResolveTags(game.TagIds),
            Series = lookup.ResolveSeries(game.SeriesIds),
            CompletionStatus = lookup.ResolveCompletionStatus(game.CompletionStatusId),
            LastActivity = game.LastActivity,
            CoverImage = game.CoverImage,
            BackgroundImage = game.BackgroundImage,
            Icon = game.Icon,
            Description = game.Description,
            Version = game.Version,
            InstallDirectory = game.InstallDirectory,
            GroupLabel = groupLabel,
        };
    }

    private static Dictionary<Guid, string> BuildGroupLabels(LibraryGroupBy groupBy, IReadOnlyList<LibraryGroup> groups)
    {
        var map = new Dictionary<Guid, string>();
        if (groupBy == LibraryGroupBy.None || groups.Count == 0)
        {
            return map;
        }

        foreach (var group in groups)
        {
            var label = FormatGroupKey(groupBy, group.Key);
            foreach (var game in group.Games)
            {
                map[game.Value.Id] = label;
            }
        }

        return map;
    }

    internal static string FormatGroupKey(LibraryGroupBy groupBy, IComparable? key) => groupBy switch
    {
        LibraryGroupBy.InstallationStatus when key is Playnite.SDK.Models.InstallationStatus status =>
            status == Playnite.SDK.Models.InstallationStatus.Installed ? "Installed" : "Not installed",
        LibraryGroupBy.ReleaseYear => key is int year ? year.ToString(CultureInfo.InvariantCulture) : "Unknown year",
        LibraryGroupBy.PlayTime when key is PlaytimeCategory category => category switch
        {
            PlaytimeCategory.NotPlayed => "Never played",
            PlaytimeCategory.LessThenHour => "< 1 hour",
            PlaytimeCategory.O1_10 => "1–10 hours",
            PlaytimeCategory.O10_100 => "10–100 hours",
            PlaytimeCategory.O100_500 => "100–500 hours",
            PlaytimeCategory.O500_1000 => "500–1000 hours",
            PlaytimeCategory.O1000plus => "1000+ hours",
            _ => category.ToString(),
        },
        LibraryGroupBy.UserScore or LibraryGroupBy.CriticScore or LibraryGroupBy.CommunityScore when key is ScoreGroup score => score switch
        {
            ScoreGroup.None => "Unrated",
            ScoreGroup.O0x => "0–9",
            ScoreGroup.O1x => "10–19",
            ScoreGroup.O2x => "20–29",
            ScoreGroup.O3x => "30–39",
            ScoreGroup.O4x => "40–49",
            ScoreGroup.O5x => "50–59",
            ScoreGroup.O6x => "60–69",
            ScoreGroup.O7x => "70–79",
            ScoreGroup.O8x => "80–89",
            ScoreGroup.O9x => "90–100",
            _ => score.ToString(),
        },
        _ => key?.ToString() ?? "None",
    };

    internal static IReadOnlyList<LibrarySourceFilterOption> BuildSourceFilterOptions(PluginHost host)
    {
        var declared = host.GetDeclaredSources();
        var byId = new Dictionary<Guid, LibrarySourceInfo>();
        var additional = new List<LibrarySourceInfo>();
        foreach (var source in declared)
        {
            if (source.SourceId == Guid.Empty || !byId.TryAdd(source.SourceId, source))
            {
                continue;
            }

            if (LegacyFilterForSource(source.SourceId) is null)
            {
                additional.Add(source);
            }
        }

        var options = new List<LibrarySourceFilterOption>(byId.Count + 2)
        {
            new(null, StoreCatalog.GetFilterLabel(LibrarySourceFilter.All), LibrarySourceFilter.All),
        };

        void TryAddBuiltIn(Guid id, LibrarySourceFilter filter)
        {
            if (byId.TryGetValue(id, out var info))
            {
                options.Add(new LibrarySourceFilterOption(info.SourceId, info.FilterLabel, filter));
            }
        }

        // Preserve canonical 0..7 slot order so existing indices stay stable while adding new sources after slot 7.
        TryAddBuiltIn(StoreCatalog.SteamPluginId, LibrarySourceFilter.Steam);
        TryAddBuiltIn(StoreCatalog.EpicPluginId, LibrarySourceFilter.Epic);
        TryAddBuiltIn(StoreCatalog.GogPluginId, LibrarySourceFilter.Gog);
        TryAddBuiltIn(StoreCatalog.AmazonPluginId, LibrarySourceFilter.Amazon);
        options.Add(new LibrarySourceFilterOption(
            Guid.Empty,
            StoreCatalog.GetFilterLabel(LibrarySourceFilter.Custom),
            LibrarySourceFilter.Custom));
        TryAddBuiltIn(StoreCatalog.LunaPluginId, LibrarySourceFilter.Luna);
        TryAddBuiltIn(SnesRomProfile.SourceId, LibrarySourceFilter.Snes);

        foreach (var extra in additional)
        {
            var label = string.IsNullOrWhiteSpace(extra.FilterLabel) ? extra.DisplayName : extra.FilterLabel;
            options.Add(new LibrarySourceFilterOption(extra.SourceId, label, null));
        }

        return options;
    }

    private static LibrarySourceFilter? LegacyFilterForSource(Guid sourceId)
    {
        if (sourceId == StoreCatalog.SteamPluginId)
        {
            return LibrarySourceFilter.Steam;
        }

        if (sourceId == StoreCatalog.EpicPluginId)
        {
            return LibrarySourceFilter.Epic;
        }

        if (sourceId == StoreCatalog.GogPluginId)
        {
            return LibrarySourceFilter.Gog;
        }

        if (sourceId == StoreCatalog.AmazonPluginId)
        {
            return LibrarySourceFilter.Amazon;
        }

        if (sourceId == StoreCatalog.LunaPluginId)
        {
            return LibrarySourceFilter.Luna;
        }

        if (sourceId == SnesRomProfile.SourceId)
        {
            return LibrarySourceFilter.Snes;
        }

        return null;
    }

    /// <summary>Releases the instance-owned references; the host view calls this on unload.</summary>
    public void Dispose()
    {
        Interlocked.Increment(ref generation);
        lifetimeCts?.Cancel();
        lifetimeCts?.Dispose();
        lifetimeCts = null;
        queryCts?.Cancel();
        queryCts?.Dispose();
        queryCts = null;
        currentQueryToken = default;
        Rows = [];
        Groups = [];
        Selected = null;
        metadataLookup = MetadataNameLookup.Empty;
        service = null;
        database = null;
        if (ownsPlugins)
        {
            plugins.Dispose();
        }
        Status = "disposed";
    }

    private sealed class MetadataNameLookup
    {
        public static readonly MetadataNameLookup Empty = new(
            new Dictionary<Guid, string?>(),
            new Dictionary<Guid, string?>(),
            new Dictionary<Guid, string?>(),
            new Dictionary<Guid, string?>(),
            new Dictionary<Guid, string?>(),
            new Dictionary<Guid, string?>(),
            new HashSet<Guid>());

        private readonly Dictionary<Guid, string?> genres;
        private readonly Dictionary<Guid, string?> companies;
        private readonly Dictionary<Guid, string?> platforms;
        private readonly Dictionary<Guid, string?> series;
        private readonly Dictionary<Guid, string?> tags;
        private readonly Dictionary<Guid, string?> completionStatuses;
        private readonly HashSet<Guid> knownMissingIds;

        private MetadataNameLookup(
            Dictionary<Guid, string?> genres,
            Dictionary<Guid, string?> companies,
            Dictionary<Guid, string?> platforms,
            Dictionary<Guid, string?> series,
            Dictionary<Guid, string?> tags,
            Dictionary<Guid, string?> completionStatuses,
            HashSet<Guid> knownMissingIds)
        {
            this.genres = genres;
            this.companies = companies;
            this.platforms = platforms;
            this.series = series;
            this.tags = tags;
            this.completionStatuses = completionStatuses;
            this.knownMissingIds = knownMissingIds;
        }

        public static MetadataNameLookup Create(
            IReadOnlyList<StoredMetadata<Genre>> genres,
            IReadOnlyList<StoredMetadata<Company>> companies,
            IReadOnlyList<StoredMetadata<Playnite.Core.Models.Platform>> platforms,
            IReadOnlyList<StoredMetadata<Series>> series,
            IReadOnlyList<StoredMetadata<Tag>> tags,
            IReadOnlyList<StoredMetadata<CompletionStatus>> completionStatuses) =>
            new(
                BuildMap(genres),
                BuildMap(companies),
                BuildMap(platforms),
                BuildMap(series),
                BuildMap(tags),
                BuildMap(completionStatuses),
                new HashSet<Guid>());

        public MetadataNameLookup WithKnownMissingReferences(Game game)
        {
            HashSet<Guid>? missing = null;
            CollectMissing(genres, game.GenreIds, ref missing);
            CollectMissing(companies, game.PublisherIds, ref missing);
            CollectMissing(companies, game.DeveloperIds, ref missing);
            CollectMissing(platforms, game.PlatformIds, ref missing);
            CollectMissing(series, game.SeriesIds, ref missing);
            CollectMissing(tags, game.TagIds, ref missing);
            if (game.CompletionStatusId != Guid.Empty && !completionStatuses.ContainsKey(game.CompletionStatusId))
            {
                missing ??= new HashSet<Guid>(knownMissingIds);
                missing.Add(game.CompletionStatusId);
            }

            return missing is null
                ? this
                : new MetadataNameLookup(genres, companies, platforms, series, tags, completionStatuses, missing);
        }

        public bool ContainsAllReferences(Game game) =>
            ContainsAll(genres, game.GenreIds)
            && ContainsAll(companies, game.PublisherIds)
            && ContainsAll(companies, game.DeveloperIds)
            && ContainsAll(platforms, game.PlatformIds)
            && ContainsAll(series, game.SeriesIds)
            && ContainsAll(tags, game.TagIds)
            && (game.CompletionStatusId == Guid.Empty
                || completionStatuses.ContainsKey(game.CompletionStatusId)
                || knownMissingIds.Contains(game.CompletionStatusId));

        public IReadOnlyList<string> ResolveGenres(IReadOnlyList<Guid>? ids) => ResolveNames(genres, ids);

        public IReadOnlyList<string> ResolveCompanies(IReadOnlyList<Guid>? ids) => ResolveNames(companies, ids);

        public IReadOnlyList<string> ResolvePlatforms(IReadOnlyList<Guid>? ids) => ResolveNames(platforms, ids);

        public IReadOnlyList<string> ResolveSeries(IReadOnlyList<Guid>? ids) => ResolveNames(series, ids);

        public IReadOnlyList<string> ResolveTags(IReadOnlyList<Guid>? ids) => ResolveNames(tags, ids);

        public string? ResolveCompletionStatus(Guid id) =>
            id != Guid.Empty && completionStatuses.TryGetValue(id, out var name) ? name : null;

        private static Dictionary<Guid, string?> BuildMap<T>(IReadOnlyList<StoredMetadata<T>> items) where T : DatabaseObject
        {
            var map = new Dictionary<Guid, string?>(items.Count);
            foreach (var item in items)
            {
                map[item.Value.Id] = string.IsNullOrWhiteSpace(item.Value.Name) ? null : item.Value.Name.Trim();
            }

            return map;
        }

        private void CollectMissing(Dictionary<Guid, string?> map, IReadOnlyList<Guid>? ids, ref HashSet<Guid>? missing)
        {
            if (ids is null || ids.Count == 0)
            {
                return;
            }

            foreach (var id in ids)
            {
                if (id != Guid.Empty && !map.ContainsKey(id))
                {
                    missing ??= new HashSet<Guid>(knownMissingIds);
                    missing.Add(id);
                }
            }
        }

        private bool ContainsAll(Dictionary<Guid, string?> map, IReadOnlyList<Guid>? ids)
        {
            if (ids is null || ids.Count == 0)
            {
                return true;
            }

            foreach (var id in ids)
            {
                if (id != Guid.Empty && !map.ContainsKey(id) && !knownMissingIds.Contains(id))
                {
                    return false;
                }
            }

            return true;
        }

        private static IReadOnlyList<string> ResolveNames(Dictionary<Guid, string?> map, IReadOnlyList<Guid>? ids)
        {
            if (ids is null || ids.Count == 0 || map.Count == 0)
            {
                return ImmutableArray<string>.Empty;
            }

            var resolved = ImmutableArray.CreateBuilder<string>(ids.Count);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var id in ids)
            {
                if (id != Guid.Empty && map.TryGetValue(id, out var name) && name is not null && seen.Add(name))
                {
                    resolved.Add(name);
                }
            }

            return resolved.Count == 0 ? ImmutableArray<string>.Empty : resolved.ToImmutable();
        }
    }
}
