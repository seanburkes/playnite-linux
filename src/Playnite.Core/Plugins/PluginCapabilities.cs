using Playnite.Core.Models;

namespace Playnite.Core.Plugins;

/// <summary>Host-facing descriptor of a game source contributed by a plugin.</summary>
public sealed record LibrarySourceInfo(
    Guid SourceId,
    string DisplayName,
    string FilterLabel,
    string? DefaultStatusLabel = null,
    bool SupportsSync = false,
    bool IsCloudStreaming = false);

/// <summary>Marks a plugin capability that contributes a library source identity and labels.</summary>
public interface ILibrarySourceCapability
{
    /// <summary>Gets the library source descriptor.</summary>
    LibrarySourceInfo Source { get; }
}

/// <summary>Host-executed launch mechanism produced by a launch capability.</summary>
public enum PluginLaunchKind
{
    None = 0,
    TrackedProcess = 1,
    UriHandoff = 2,
    BrowserHandoff = 3,
}

/// <summary>
/// Pure launch plan returned by a plugin; the host owns validation and process/URI execution.
/// </summary>
public sealed record PluginLaunchSpec(
    PluginLaunchKind Kind,
    string TargetDisplay,
    string? Executable = null,
    IReadOnlyList<string>? Arguments = null,
    string? WorkingDirectory = null,
    string? Uri = null,
    string? Error = null)
{
    /// <summary>Gets whether the launch specification can be executed by the host.</summary>
    public bool CanLaunch => Kind != PluginLaunchKind.None && Error is null;
}

/// <summary>Resolves launch descriptions and executable/URI plans for games owned by a source.</summary>
public interface ILaunchCapability
{
    /// <summary>Gets the owning source identifier matched against <see cref="Game.PluginId"/>.</summary>
    Guid SourceId { get; }

    /// <summary>Describes the launch target for UI display without spawning processes.</summary>
    PluginLaunchSpec DescribeLaunch(Game game);

    /// <summary>Resolves a concrete host-executable launch plan or diagnostic error.</summary>
    PluginLaunchSpec ResolveLaunch(Game game, Func<string, string?>? toolResolver = null);
}

/// <summary>UI placement for a plugin-contributed command.</summary>
public enum PluginCommandPlacement
{
    MainMenu = 0,
    LibraryToolbar = 1,
    GameContext = 2,
}

/// <summary>Descriptor for a command contributed by a plugin.</summary>
public sealed record PluginCommandDescriptor(
    string Id,
    string PluginId,
    string Label,
    PluginCommandPlacement Placement,
    Guid? SourceId = null);

/// <summary>Invocation context passed to <see cref="ICommandCapability.ExecuteAsync"/>.</summary>
public sealed record PluginCommandContext(
    Guid? GameId,
    IReadOnlyDictionary<string, string>? Arguments = null,
    PluginGameSnapshot? Game = null,
    string? DatabasePath = null);

/// <summary>Outcome of executing a plugin command.</summary>
public sealed record PluginCommandResult(
    bool Succeeded,
    string Message,
    bool RefreshLibrary = false,
    bool RefreshSlots = false);

/// <summary>Provides host-invocable commands.</summary>
public interface ICommandCapability
{
    /// <summary>Gets the commands registered by this capability.</summary>
    IReadOnlyList<PluginCommandDescriptor> Commands { get; }

    /// <summary>Executes one command by identifier.</summary>
    Task<PluginCommandResult> ExecuteAsync(
        string commandId,
        PluginCommandContext context,
        CancellationToken cancellationToken);
}

/// <summary>Canonical host lifecycle event names.</summary>
public static class PluginEvents
{
    public const string AppStarted = "app.started";
    public const string LibrarySynced = "library.synced";
    public const string GameStarting = "game.starting";
    public const string GameStopped = "game.stopped";
}

/// <summary>Event payload dispatched through <see cref="PluginHost.PublishEventAsync"/>.</summary>
public sealed record PluginEvent(
    string Name,
    DateTimeOffset Timestamp,
    Guid? GameId = null,
    Guid? SourceId = null,
    IReadOnlyDictionary<string, string>? Payload = null);

/// <summary>Receives indexed lifecycle events published by the host.</summary>
public interface IEventHookCapability
{
    /// <summary>Gets the exact event names subscribed to by this capability.</summary>
    IReadOnlyList<string> SubscribedEvents { get; }

    /// <summary>Handles a published host event.</summary>
    Task OnEventAsync(PluginEvent pluginEvent, CancellationToken cancellationToken);
}

/// <summary>Declarative setting field types for host-rendered plugin settings.</summary>
public enum PluginSettingType
{
    String = 0,
    Path = 1,
    Boolean = 2,
    Integer = 3,
    Choice = 4,
}

/// <summary>Declarative definition of one plugin configuration field.</summary>
public sealed record PluginSettingField(
    string Key,
    string Label,
    PluginSettingType Type,
    string? DefaultValue = null,
    IReadOnlyList<string>? Choices = null,
    string? Description = null);

/// <summary>Exposes declarative settings metadata for a plugin.</summary>
public interface IPluginSettingsCapability
{
    /// <summary>Gets the ordered setting fields declared by the plugin.</summary>
    IReadOnlyList<PluginSettingField> Fields { get; }
}

/// <summary>Result of validating and persisting host-managed plugin settings.</summary>
public sealed record PluginSettingsSaveResult(
    bool Succeeded,
    string? ErrorMessage = null,
    IReadOnlyDictionary<string, string>? FieldErrors = null);

/// <summary>Structured summary returned by <see cref="ILibrarySyncCapability.SyncAsync"/>.</summary>
public sealed record PluginSyncResult(
    string PluginId,
    bool Succeeded,
    bool Reconciled,
    int Added,
    int Updated,
    int Removed,
    int Unchanged,
    int Skipped,
    string Summary,
    IReadOnlyList<string> Issues,
    int LinkedTitlesUpdated = 0);

/// <summary>Discovers and reconciles one or more store sources into the library database.</summary>
public interface ILibrarySyncCapability
{
    /// <summary>Gets the stable sync provider identifier (typically the owning plugin ID).</summary>
    string PluginId { get; }

    /// <summary>Gets the human-readable name of this sync integration.</summary>
    string DisplayName { get; }

    /// <summary>Synchronizes discovered library records into <paramref name="databasePath"/>.</summary>
    Task<PluginSyncResult> SyncAsync(string databasePath, CancellationToken cancellationToken);
}

/// <summary>Canonical declarative UI extension slot identifiers hosted by Playnite shells.</summary>
public static class PluginUiSlots
{
    public const string CardBadge = "card.badge";
    public const string DetailsBadges = "details.badges";
    public const string DetailsSection = "details.section";
    public const string FullscreenHeroStats = "fullscreen.hero.stats";
}

/// <summary>Semantic visual tone for host-rendered plugin badges.</summary>
public enum PluginBadgeTone
{
    Neutral = 0,
    Accent = 1,
    Positive = 2,
    Warning = 3,
    Danger = 4,
    Muted = 5,
}

/// <summary>Read-only DTO snapshot of a library game passed to plugin capabilities.</summary>
public sealed record PluginGameSnapshot(
    Guid Id,
    string Name,
    string? GameId,
    Guid PluginId,
    bool IsInstalled,
    ulong PlaytimeSeconds = 0,
    int? ReleaseYear = null);

/// <summary>Declarative host-rendered badge contributed to a card or details slot.</summary>
public sealed record PluginUiBadge(
    string Id,
    string Label,
    PluginBadgeTone Tone = PluginBadgeTone.Neutral,
    string? Tooltip = null,
    string? LinkUrl = null);

/// <summary>Single key/value metadata row inside a declarative <see cref="PluginUiSection"/>.</summary>
public sealed record PluginUiSectionField(string Label, string Value);

/// <summary>Declarative host-rendered details section contributed by a plugin.</summary>
public sealed record PluginUiSection(
    string Id,
    string Title,
    string? Summary = null,
    IReadOnlyList<PluginUiSectionField>? Fields = null,
    string? LinkLabel = null,
    string? LinkUrl = null);

/// <summary>Sanitized UI slot contribution produced by an <see cref="IUiSlotCapability"/>.</summary>
public sealed record PluginUiSlotContribution(
    string PluginId,
    string SlotId,
    IReadOnlyList<PluginUiBadge>? Badges = null,
    IReadOnlyList<PluginUiSection>? Sections = null);

/// <summary>DTO-only metadata enrichment returned by an <see cref="IMetadataCapability"/>.</summary>
public sealed record PluginGameMetadata(
    string PluginId,
    string? Summary = null,
    int? CommunityScore = null,
    IReadOnlyDictionary<string, string>? Attributes = null);

/// <summary>Contributes declarative badges or sections into named host UI slots.</summary>
public interface IUiSlotCapability
{
    /// <summary>Gets the slot identifiers from <see cref="PluginUiSlots"/> subscribed to by this capability.</summary>
    IReadOnlyList<string> SubscribedSlots { get; }

    /// <summary>Resolves declarative badges and sections for one game and slot.</summary>
    Task<PluginUiSlotContribution?> ResolveSlotAsync(
        string slotId,
        PluginGameSnapshot game,
        CancellationToken cancellationToken);
}

/// <summary>Provides bounded metadata enrichment for library games.</summary>
public interface IMetadataCapability
{
    /// <summary>Gets the stable metadata provider identifier.</summary>
    string ProviderId { get; }

    /// <summary>Gets the human-readable metadata provider name.</summary>
    string DisplayName { get; }

    /// <summary>Fetches optional metadata attributes for <paramref name="game"/>.</summary>
    Task<PluginGameMetadata?> FetchMetadataAsync(
        PluginGameSnapshot game,
        CancellationToken cancellationToken);
}

/// <summary>One bounded Home shelf item with a short host-rendered reason line.</summary>
public sealed record FullscreenHomeItem(
    Guid GameId,
    string Name,
    string Reason,
    string? StoreGameId = null,
    Guid SourcePluginId = default,
    string? CoverImage = null,
    string? BackgroundImage = null);

/// <summary>One named Home shelf, already bounded by the contributor.</summary>
public sealed record FullscreenHomeShelf(
    string Id,
    string Title,
    IReadOnlyList<FullscreenHomeItem> Items);

/// <summary>Deterministic Home shelves produced for one deliberate route open.</summary>
public sealed record FullscreenHomeSnapshot(
    IReadOnlyList<FullscreenHomeShelf> Shelves,
    long LibraryRevision);

/// <summary>Explicit, local-only Home read request.</summary>
public sealed record FullscreenHomeRequest(
    string DatabasePath,
    bool IncludeHidden = false,
    int ContinueLimit = 6,
    int DiscoverLimit = 6);

/// <summary>Contributes the host-rendered fullscreen Home shelves from local library data.</summary>
public interface IFullscreenHomeCapability
{
    /// <summary>Builds the bounded shelves for one route open; no network or per-item reads.</summary>
    Task<FullscreenHomeSnapshot> GetHomeAsync(
        FullscreenHomeRequest request,
        CancellationToken cancellationToken);
}

/// <summary>Hard bounds shared by capture providers and host galleries.</summary>
public static class CapturePageLimits
{
    /// <summary>Largest page a provider may return for one request.</summary>
    public const int MaxPageSize = 24;

    /// <summary>Page size used by the fullscreen captures gallery.</summary>
    public const int DefaultPageSize = 12;
}

/// <summary>One bounded page request for a game's captures, newest first.</summary>
public sealed record CapturePageRequest(
    Guid GameId,
    string? Cursor = null,
    int PageSize = CapturePageLimits.DefaultPageSize);

/// <summary>One validated capture file with its stable identifier and optional dimensions.</summary>
public sealed record PluginCaptureItem(
    string CaptureId,
    Guid GameId,
    DateTimeOffset CapturedAt,
    string MediaPath,
    string? ThumbnailPath = null,
    int? Width = null,
    int? Height = null);

/// <summary>
/// Result of one capture page request. Failures return an empty page with
/// <see cref="Succeeded"/> false instead of throwing across the capability boundary.
/// </summary>
public sealed record CapturePage(
    string ProviderId,
    Guid GameId,
    IReadOnlyList<PluginCaptureItem> Items,
    int TotalCount,
    string? NextCursor,
    string Revision,
    bool Succeeded = true,
    string? Error = null)
{
    /// <summary>Creates an isolated failure page for one provider.</summary>
    public static CapturePage Failed(string providerId, Guid gameId, string error) =>
        new(providerId, gameId, [], 0, null, string.Empty, Succeeded: false, Error: error);
}

/// <summary>Provides bounded, paged read-only captures for one game at a time.</summary>
public interface ICaptureProvider
{
    /// <summary>Gets the stable provider identifier used for diagnostics and captions.</summary>
    string ProviderId { get; }

    /// <summary>Gets the human-readable provider name shown in the gallery.</summary>
    string DisplayName { get; }

    /// <summary>Cheaply reports whether the provider can return at least one capture for a game.</summary>
    Task<bool> HasCapturesAsync(Guid gameId, CancellationToken cancellationToken);

    /// <summary>Returns one page of validated captures, newest first, or an isolated failure page.</summary>
    Task<CapturePage> GetCapturesAsync(CapturePageRequest request, CancellationToken cancellationToken);
}

/// <summary>Hard bounds shared by achievement providers and host views.</summary>
public static class AchievementPageLimits
{
    /// <summary>Largest page a provider may return for one request.</summary>
    public const int MaxPageSize = 50;

    /// <summary>Page size used by the fullscreen achievements view.</summary>
    public const int DefaultPageSize = 20;
}

/// <summary>One bounded page request for a game's achievements.</summary>
public sealed record AchievementPageRequest(
    Guid GameId,
    string? Cursor = null,
    int PageSize = AchievementPageLimits.DefaultPageSize);

/// <summary>One validated achievement with its display fields and stable ordering key.</summary>
public sealed record PluginAchievementItem(
    Guid GameId,
    string ProviderId,
    string AchievementId,
    string Name,
    string? Description,
    string? IconPath,
    bool Unlocked,
    DateTimeOffset? UnlockedAt,
    int? CurrentProgress,
    int? TotalProgress,
    string SortKey);

/// <summary>
/// Result of one achievement page request. Failures return an empty page with
/// <see cref="Succeeded"/> false instead of throwing across the capability boundary.
/// </summary>
public sealed record AchievementPage(
    string ProviderId,
    string ProviderName,
    Guid GameId,
    IReadOnlyList<PluginAchievementItem> Items,
    int TotalCount,
    string? NextCursor,
    string Revision,
    bool Succeeded = true,
    string? Error = null)
{
    /// <summary>Creates an isolated failure page for one provider.</summary>
    public static AchievementPage Failed(string providerId, Guid gameId, string error) =>
        new(providerId, string.Empty, gameId, [], 0, null, string.Empty, Succeeded: false, Error: error);
}

/// <summary>Provides bounded, paged read-only achievements for one game at a time.</summary>
public interface IAchievementProvider
{
    /// <summary>Gets the stable provider identifier used for diagnostics and captions.</summary>
    string ProviderId { get; }

    /// <summary>Gets the human-readable provider name shown in the view.</summary>
    string DisplayName { get; }

    /// <summary>Cheaply reports whether the provider can return at least one achievement for a game.</summary>
    Task<bool> HasAchievementsAsync(Guid gameId, CancellationToken cancellationToken);

    /// <summary>Returns one page of validated achievements, or an isolated failure page.</summary>
    Task<AchievementPage> GetAchievementsAsync(
        AchievementPageRequest request,
        CancellationToken cancellationToken);
}

/// <summary>Hard bounds shared by supplement providers and host views.</summary>
public static class GameSupplementLimits
{
    /// <summary>Largest number of items a provider may return for one request.</summary>
    public const int MaxItems = 20;

    /// <summary>Number of recent items the Game Details section surfaces.</summary>
    public const int DisplayedItems = 3;

    /// <summary>Maximum characters in a sanitized item title.</summary>
    public const int MaxTitleLength = 200;

    /// <summary>Maximum characters in a sanitized plain-text item summary.</summary>
    public const int MaxSummaryLength = 400;
}

/// <summary>One explicit request for supplemental material about a library game.</summary>
public sealed record GameSupplementRequest(
    Guid GameId,
    Guid SourcePluginId,
    string? StoreGameId,
    string Locale = "english",
    bool ForceRefresh = false);

/// <summary>Honest outcome of one supplement request.</summary>
public enum GameSupplementState
{
    /// <summary>At least one validated item is available.</summary>
    Available = 0,

    /// <summary>The provider answered successfully but has no items for this game.</summary>
    Empty = 1,

    /// <summary>The provider could not answer and has no usable last-known data.</summary>
    Unavailable = 2,
}

/// <summary>One sanitized supplemental item with its publication time and optional source.</summary>
public sealed record PluginSupplementItem(
    string Id,
    string Title,
    string Summary,
    DateTimeOffset PublishedAt,
    string? SourceUrl);

/// <summary>
/// Result of one supplement request. Items are already bounded and sanitized; a stale result
/// carries last-known items with the time they were observed so the host can show their age.
/// </summary>
public sealed record GameSupplementResult(
    string ProviderId,
    string ProviderName,
    Guid GameId,
    IReadOnlyList<PluginSupplementItem> Items,
    DateTimeOffset ObservedAt,
    GameSupplementState State,
    bool Stale,
    string? SourceUrl = null,
    string? Error = null)
{
    /// <summary>Creates an isolated unavailable result without any items.</summary>
    public static GameSupplementResult Unavailable(
        string providerId,
        string providerName,
        Guid gameId,
        DateTimeOffset observedAt,
        string error) =>
        new(providerId, providerName, gameId, [], observedAt, GameSupplementState.Unavailable, false, null, error);
}

/// <summary>Provides bounded, sanitized supplemental material for one game at a time.</summary>
public interface IGameSupplementProvider
{
    /// <summary>Gets the stable provider identifier used for diagnostics and cache keys.</summary>
    string ProviderId { get; }

    /// <summary>Gets the human-readable provider name shown in the details section.</summary>
    string DisplayName { get; }

    /// <summary>Returns one bounded, sanitized supplement result or an honest unavailable result.</summary>
    Task<GameSupplementResult> GetSupplementAsync(
        GameSupplementRequest request,
        CancellationToken cancellationToken);
}

/// <summary>One explicit request for the live player count of a library game.</summary>
public sealed record GamePlayerCountRequest(
    Guid GameId,
    Guid SourcePluginId,
    string? StoreGameId,
    bool ForceRefresh = false);

/// <summary>Honest outcome of one player-count request.</summary>
public enum GamePlayerCountState
{
    /// <summary>The provider answered successfully; <see cref="GamePlayerCountResult.PlayerCount"/> is authoritative, including zero.</summary>
    Available = 0,

    /// <summary>The provider could not answer and has no usable last-known count.</summary>
    Unavailable = 1,
}

/// <summary>
/// Result of one player-count request. A null <see cref="PlayerCount"/> always means unavailable;
/// a successful observation of zero is reported as zero and never as a failure.
/// </summary>
public sealed record GamePlayerCountResult(
    string ProviderId,
    string ProviderName,
    Guid GameId,
    int? PlayerCount,
    DateTimeOffset ObservedAt,
    GamePlayerCountState State,
    bool Stale,
    string? Error = null)
{
    /// <summary>Creates an isolated unavailable result without inventing a count.</summary>
    public static GamePlayerCountResult Unavailable(
        string providerId,
        string providerName,
        Guid gameId,
        DateTimeOffset observedAt,
        string error) =>
        new(providerId, providerName, gameId, null, observedAt, GamePlayerCountState.Unavailable, false, error);
}

/// <summary>Provides a bounded live player count for one game at a time.</summary>
public interface IGamePlayerCountProvider
{
    /// <summary>Gets the stable provider identifier used for diagnostics and cache keys.</summary>
    string ProviderId { get; }

    /// <summary>Gets the human-readable provider name shown in the details line.</summary>
    string DisplayName { get; }

    /// <summary>Returns one bounded observation or an honest unavailable result.</summary>
    Task<GamePlayerCountResult> GetPlayerCountAsync(
        GamePlayerCountRequest request,
        CancellationToken cancellationToken);
}

/// <summary>Hard bounds shared by news-feed providers and the host-owned News view.</summary>
public static class NewsFeedLimits
{
    /// <summary>Largest number of items the News view may render.</summary>
    public const int MaxItems = 20;

    /// <summary>Maximum characters in a sanitized item title.</summary>
    public const int MaxTitleLength = 200;

    /// <summary>Maximum characters in a sanitized plain-text item summary.</summary>
    public const int MaxSummaryLength = 400;

    /// <summary>Maximum characters in a sanitized source/author label.</summary>
    public const int MaxSourceLength = 64;
}

/// <summary>Honest outcome of one fixed-feed news request.</summary>
public enum NewsFeedState
{
    /// <summary>At least one validated item is available.</summary>
    Available = 0,

    /// <summary>The provider answered successfully but the feed has no items.</summary>
    Empty = 1,

    /// <summary>The provider could not answer and has no usable last-known data.</summary>
    Unavailable = 2,
}

/// <summary>One sanitized news item from the fixed host-configured feed.</summary>
public sealed record NewsFeedItem(
    string Id,
    string Title,
    string Source,
    DateTimeOffset PublishedAt,
    string Summary,
    string? LinkUrl);

/// <summary>Explicit request for the fixed feed; the host never accepts a user-supplied URL.</summary>
public sealed record NewsFeedRequest(bool ForceRefresh = false);

/// <summary>
/// Result of one news request. Items are already bounded and sanitized; a stale result carries
/// last-known items with the time they were observed so the host can show their age.
/// </summary>
public sealed record NewsFeedSnapshot(
    string ProviderId,
    string ProviderName,
    IReadOnlyList<NewsFeedItem> Items,
    DateTimeOffset ObservedAt,
    NewsFeedState State,
    bool Stale,
    string? Error = null)
{
    /// <summary>Creates an isolated unavailable snapshot without inventing articles.</summary>
    public static NewsFeedSnapshot Unavailable(
        string providerId,
        string providerName,
        DateTimeOffset observedAt,
        string error) =>
        new(providerId, providerName, [], observedAt, NewsFeedState.Unavailable, false, error);
}

/// <summary>Provides the bounded, sanitized items of the host's fixed gaming-news feed.</summary>
public interface INewsFeedProvider
{
    /// <summary>Gets the stable provider identifier used for diagnostics and cache keys.</summary>
    string ProviderId { get; }

    /// <summary>Gets the human-readable provider name shown in the view.</summary>
    string DisplayName { get; }

    /// <summary>Returns one bounded snapshot or an honest unavailable snapshot.</summary>
    Task<NewsFeedSnapshot> GetNewsAsync(
        NewsFeedRequest request,
        CancellationToken cancellationToken);
}
