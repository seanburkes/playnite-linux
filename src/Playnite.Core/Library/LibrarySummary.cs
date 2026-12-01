namespace Playnite.Core.Library;

/// <summary>Period grain for a deliberate Library Summary read.</summary>
public enum LibrarySummaryPeriodKind
{
    Month,
    Year,
}

/// <summary>
/// One explicit summary read: a local calendar period in a caller-supplied timezone. The query
/// never falls back to ambient <see cref="DateTime.Now"/>; the host resolves "now" and its
/// timezone before asking.
/// </summary>
public sealed record LibrarySummaryRequest(
    LibrarySummaryPeriodKind Kind,
    int Year,
    int Month,
    TimeZoneInfo TimeZone,
    int TopGames = LibrarySummaryLimits.MaxTopGames,
    LibraryInsightsPolicy? Policy = null)
{
    public LibraryInsightsPolicy PolicyValue => Policy ?? new LibraryInsightsPolicy();
}

/// <summary>Bounds shared by the query, the presenter cache and the fullscreen view.</summary>
public static class LibrarySummaryLimits
{
    public const int MaxTopGames = 5;
}

/// <summary>Lifetime totals over the visible library.</summary>
public sealed record LibrarySummaryTotals(
    int TotalGames,
    int InstalledGames,
    int FavoriteGames,
    ulong ImportedLifetimeSeconds,
    ulong TrackedSeconds);

/// <summary>One deterministically ordered period leaderboard row.</summary>
public sealed record LibrarySummaryTopGame(
    Guid GameId,
    string Name,
    ulong TrackedSeconds,
    int SessionCount,
    string? CoverImage);

/// <summary>Tracked play inside one local calendar period.</summary>
public sealed record LibrarySummaryPeriod(
    LibrarySummaryPeriodKind Kind,
    int Year,
    int Month,
    DateTime PeriodStartUtc,
    DateTime PeriodEndUtc,
    ulong TrackedSeconds,
    int SessionCount,
    IReadOnlyList<LibrarySummaryTopGame> TopGames);

/// <summary>
/// A coherent summary snapshot. <see cref="EarliestTrackedUtc"/> is null when this installation
/// has never tracked a session, which is what lets the view explain why imported history cannot
/// reconstruct a past period.
/// </summary>
public sealed record LibrarySummarySnapshot(
    LibrarySummaryTotals Totals,
    LibrarySummaryPeriod Period,
    DateTime? EarliestTrackedUtc,
    long LibraryRevision,
    long SessionRevision);
