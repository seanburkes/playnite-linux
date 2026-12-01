using Dapper;
using Playnite.Core.Database;
using Playnite.Core.Library;
using Playnite.Core.Models;
using Playnite.Core.Tests.Database;
using Xunit;

namespace Playnite.Core.Tests.Library;

public sealed class SessionHistoryTests
{
    private static readonly DateTime BaseUtc = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task Versioned_history_upgrade_is_additive_idempotent_and_preserves_existing_games()
    {
        using var files = new DatabaseTestDirectory();
        var token = TestContext.Current.CancellationToken;
        var gameId = Id(1);
        using (var old = DatabaseTestDirectory.Connect(files.PathFor()))
        {
            await SchemaMigrator.ApplyAsync(old, 4, token);
            await using var transaction = old.BeginTransaction();
            var session = new LibrarySession(old, transaction, token);
            await session.Games.AddAsync(new StoredGame(new Game(gameId, "legacy", "Legacy") { Playtime = 1234 }));
            await transaction.CommitAsync(token);
        }

        var database = await LibraryDatabase.OpenAsync(files.PathFor(), token);
        var preserved = await database.ReadAsync(s => s.Games.GetAsync(gameId), token);
        Assert.Equal(1234UL, preserved!.Value.Playtime);
        Assert.Equal(0, await database.ReadAsync(s => s.SessionHistory.CountAsync(), token));
        database = await LibraryDatabase.OpenAsync(files.PathFor(), token);
        var reOpened = await database.ReadAsync(s => s.Games.GetAsync(gameId), token);
        Assert.Equal("Legacy", reOpened!.Value.Name);
        using var connection = DatabaseTestDirectory.Connect(files.PathFor());
        Assert.Equal(new[] { 1, 2, 3, 4, 5 },
            (await connection.QueryAsync<int>("SELECT version FROM schema_version ORDER BY version;")).ToArray());
        Assert.Equal(1, await connection.QuerySingleAsync<int>("SELECT COUNT(*) FROM session_history_state;"));
        Assert.Empty(await connection.QueryAsync("PRAGMA foreign_key_check;"));
    }

    [Fact]
    public async Task Recording_the_same_confirmed_session_twice_keeps_one_row_and_one_aggregate_update()
    {
        using var files = new DatabaseTestDirectory();
        var token = TestContext.Current.CancellationToken;
        var gameId = Id(1);
        var database = await SeedAsync(files, token, new Game(gameId, "one", "One") { Playtime = 100 });
        var entry = Session(gameId, BaseUtc, BaseUtc.AddMinutes(1), 60, TrackedSessionTerminalState.Completed);

        var first = await database.WriteAsync(s => s.SessionHistory.RecordAsync(entry, BaseUtc.AddMinutes(1)), token);
        var second = await database.WriteAsync(s => s.SessionHistory.RecordAsync(entry, BaseUtc.AddMinutes(1)), token);

        Assert.True(first);
        Assert.False(second);
        var stored = await database.ReadAsync(s => s.Games.GetAsync(gameId), token);
        Assert.Equal(160UL, stored!.Value.Playtime);
        Assert.Equal(1UL, stored.Value.PlayCount);
        Assert.Equal(1, await database.ReadAsync(s => s.SessionHistory.CountAsync(), token));
    }

    [Fact]
    public async Task Aggregate_and_history_roll_back_together_with_the_callers_transaction()
    {
        using var files = new DatabaseTestDirectory();
        var token = TestContext.Current.CancellationToken;
        var gameId = Id(1);
        var database = await SeedAsync(files, token, new Game(gameId, "one", "One") { Playtime = 100 });
        var entry = Session(gameId, BaseUtc, BaseUtc.AddMinutes(1), 60, TrackedSessionTerminalState.Completed);

        await Assert.ThrowsAsync<InvalidOperationException>(() => database.WriteAsync<bool>(async s =>
        {
            await s.SessionHistory.RecordAsync(entry, BaseUtc.AddMinutes(1));
            throw new InvalidOperationException("rollback probe");
        }, token));

        var stored = await database.ReadAsync(s => s.Games.GetAsync(gameId), token);
        Assert.Equal(100UL, stored!.Value.Playtime);
        Assert.Equal(0UL, stored.Value.PlayCount);
        Assert.Equal(0, await database.ReadAsync(s => s.SessionHistory.CountAsync(), token));
    }

    [Fact]
    public async Task Periods_split_a_session_across_month_and_year_boundaries()
    {
        using var files = new DatabaseTestDirectory();
        var token = TestContext.Current.CancellationToken;
        var gameId = Id(1);
        var database = await SeedAsync(files, token, new Game(gameId, "one", "One"));
        // 2026-12-31 23:30Z to 2027-01-01 00:30Z.
        var started = new DateTime(2026, 12, 31, 23, 30, 0, DateTimeKind.Utc);
        var ended = new DateTime(2027, 1, 1, 0, 30, 0, DateTimeKind.Utc);
        await RecordAsync(database, Session(gameId, started, ended, 3600, TrackedSessionTerminalState.Completed), token);
        var query = new SqliteLibraryInsightsQuery(database, files.PathFor());

        var december = await query.GetSummaryAsync(Request(LibrarySummaryPeriodKind.Month, 2026, 12), token);
        var january = await query.GetSummaryAsync(Request(LibrarySummaryPeriodKind.Month, 2027, 1), token);
        var year2026 = await query.GetSummaryAsync(Request(LibrarySummaryPeriodKind.Year, 2026, 1), token);
        var year2027 = await query.GetSummaryAsync(Request(LibrarySummaryPeriodKind.Year, 2027, 1), token);

        Assert.Equal(1800UL, december.Period.TrackedSeconds);
        Assert.Equal(1800UL, january.Period.TrackedSeconds);
        Assert.Equal(1800UL, year2026.Period.TrackedSeconds);
        Assert.Equal(1800UL, year2027.Period.TrackedSeconds);
        Assert.Equal(1, december.Period.SessionCount);
        Assert.Equal(1, january.Period.SessionCount);
        Assert.Equal(3600UL, (await query.GetSummaryAsync(Request(LibrarySummaryPeriodKind.Year, 2026, 1), token)).Totals.TrackedSeconds);
    }

    [Fact]
    public async Task Explicit_timezone_changes_period_membership_and_local_midnight_is_respected()
    {
        using var files = new DatabaseTestDirectory();
        var token = TestContext.Current.CancellationToken;
        var gameId = Id(1);
        var database = await SeedAsync(files, token, new Game(gameId, "one", "One"));
        // 2026-11-01 05:00Z is 2026-10-31 22:00 in Los Angeles.
        var started = new DateTime(2026, 11, 1, 5, 0, 0, DateTimeKind.Utc);
        var ended = started.AddHours(1);
        await RecordAsync(database, Session(gameId, started, ended, 3600, TrackedSessionTerminalState.Completed), token);
        var query = new SqliteLibraryInsightsQuery(database, files.PathFor());
        var losAngeles = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");

        var utcNovember = await query.GetSummaryAsync(Request(LibrarySummaryPeriodKind.Month, 2026, 11), token);
        var localOctober = await query.GetSummaryAsync(
            Request(LibrarySummaryPeriodKind.Month, 2026, 10, losAngeles), token);
        var localNovember = await query.GetSummaryAsync(
            Request(LibrarySummaryPeriodKind.Month, 2026, 11, losAngeles), token);

        Assert.Equal(3600UL, utcNovember.Period.TrackedSeconds);
        Assert.Equal(3600UL, localOctober.Period.TrackedSeconds);
        Assert.Equal(0UL, localNovember.Period.TrackedSeconds);
        Assert.Equal(0, localNovember.Period.SessionCount);
    }

    [Fact]
    public async Task Dst_transitions_keep_real_elapsed_seconds_honest()
    {
        using var files = new DatabaseTestDirectory();
        var token = TestContext.Current.CancellationToken;
        var gameId = Id(1);
        var database = await SeedAsync(files, token, new Game(gameId, "one", "One"));
        var newYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        // Spring forward: 01:30 EST to 03:30 EDT is one real hour.
        var springStart = new DateTime(2026, 3, 8, 6, 30, 0, DateTimeKind.Utc);
        // Fall back: 00:30 EDT to 02:30 EST is three real hours.
        var fallStart = new DateTime(2026, 11, 1, 4, 30, 0, DateTimeKind.Utc);
        await RecordAsync(database, Session(gameId, springStart, springStart.AddHours(1), 3600,
            TrackedSessionTerminalState.Completed), token);
        await RecordAsync(database, Session(gameId, fallStart, fallStart.AddHours(3), 10800,
            TrackedSessionTerminalState.Completed), token);
        var query = new SqliteLibraryInsightsQuery(database, files.PathFor());

        var march = await query.GetSummaryAsync(Request(LibrarySummaryPeriodKind.Month, 2026, 3, newYork), token);
        var november = await query.GetSummaryAsync(Request(LibrarySummaryPeriodKind.Month, 2026, 11, newYork), token);

        Assert.Equal(3600UL, march.Period.TrackedSeconds);
        Assert.Equal(10800UL, november.Period.TrackedSeconds);
        Assert.Equal(new DateTime(2026, 3, 1, 5, 0, 0, DateTimeKind.Utc), march.Period.PeriodStartUtc);
        Assert.Equal(new DateTime(2026, 4, 1, 4, 0, 0, DateTimeKind.Utc), march.Period.PeriodEndUtc);
    }

    [Fact]
    public async Task Year_mode_is_the_calendar_year_even_when_another_month_was_selected()
    {
        using var files = new DatabaseTestDirectory();
        var token = TestContext.Current.CancellationToken;
        var gameId = Id(1);
        var database = await SeedAsync(files, token, new Game(gameId, "one", "One"));
        var march = new DateTime(2026, 3, 15, 12, 0, 0, DateTimeKind.Utc);
        await RecordAsync(database, Session(gameId, march, march.AddHours(1), 3600,
            TrackedSessionTerminalState.Completed), token);
        var query = new SqliteLibraryInsightsQuery(database, files.PathFor());

        var year = await query.GetSummaryAsync(Request(LibrarySummaryPeriodKind.Year, 2026, 6), token);

        Assert.Equal(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), year.Period.PeriodStartUtc);
        Assert.Equal(new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc), year.Period.PeriodEndUtc);
        Assert.Equal(3600UL, year.Period.TrackedSeconds);
    }

    [Fact]
    public async Task Boundary_shares_add_back_to_the_session_total_without_dropping_seconds()
    {
        using var files = new DatabaseTestDirectory();
        var token = TestContext.Current.CancellationToken;
        var gameId = Id(1);
        var database = await SeedAsync(files, token, new Game(gameId, "one", "One"));
        // One confirmed second over a two-second wall interval straddles the year boundary.
        var started = new DateTime(2026, 12, 31, 23, 59, 59, DateTimeKind.Utc);
        await RecordAsync(database, Session(gameId, started, started.AddSeconds(2), 1,
            TrackedSessionTerminalState.Completed), token);
        var query = new SqliteLibraryInsightsQuery(database, files.PathFor());

        var december = await query.GetSummaryAsync(Request(LibrarySummaryPeriodKind.Month, 2026, 12), token);
        var january = await query.GetSummaryAsync(Request(LibrarySummaryPeriodKind.Month, 2027, 1), token);

        Assert.Equal(december.Period.TrackedSeconds + january.Period.TrackedSeconds, december.Totals.TrackedSeconds);
        Assert.Equal(1UL, december.Totals.TrackedSeconds);
    }

    [Fact]
    public void Invalid_and_ambiguous_local_midnights_are_resolved_explicitly()
    {
        // Chile skips 2026-09-06 00:00; the first valid instant is 01:00 CLST.
        var santiago = TimeZoneInfo.FindSystemTimeZoneById("America/Santiago");
        Assert.Equal(
            new DateTime(2026, 9, 6, 4, 0, 0, DateTimeKind.Utc),
            LibrarySummaryPeriods.ToUtc(new DateTime(2026, 9, 6, 0, 0, 0, DateTimeKind.Unspecified), santiago));

        // New York repeats 2026-11-01 01:30; the earlier UTC instant uses the larger offset.
        var newYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        Assert.Equal(
            new DateTime(2026, 11, 1, 5, 30, 0, DateTimeKind.Utc),
            LibrarySummaryPeriods.ToUtc(new DateTime(2026, 11, 1, 1, 30, 0, DateTimeKind.Unspecified), newYork));
    }

    [Fact]
    public async Task Imported_lifetime_playtime_never_leaks_into_period_or_tracked_totals()
    {
        using var files = new DatabaseTestDirectory();
        var token = TestContext.Current.CancellationToken;
        var gameId = Id(1);
        var database = await SeedAsync(files, token, new Game(gameId, "one", "One") { Playtime = 10_000 });
        await RecordAsync(database, Session(gameId, BaseUtc, BaseUtc.AddSeconds(100), 100,
            TrackedSessionTerminalState.Completed), token);
        var query = new SqliteLibraryInsightsQuery(database, files.PathFor());

        var january = await query.GetSummaryAsync(Request(LibrarySummaryPeriodKind.Month, 2026, 1), token);
        var february = await query.GetSummaryAsync(Request(LibrarySummaryPeriodKind.Month, 2026, 2), token);
        var year = await query.GetSummaryAsync(Request(LibrarySummaryPeriodKind.Year, 2026, 1), token);

        // The aggregate playtime already grew by the tracked 100 seconds, so the imported part
        // stays exactly the 10,000 seconds that predated this installation's tracking.
        Assert.Equal(10_100UL, january.Totals.ImportedLifetimeSeconds + january.Totals.TrackedSeconds);
        Assert.Equal(10_000UL, january.Totals.ImportedLifetimeSeconds);
        Assert.Equal(100UL, january.Totals.TrackedSeconds);
        Assert.Equal(100UL, january.Period.TrackedSeconds);
        Assert.Equal(0UL, february.Period.TrackedSeconds);
        Assert.Equal(10_000UL, february.Totals.ImportedLifetimeSeconds);
        Assert.Equal(100UL, year.Period.TrackedSeconds);
        Assert.Equal(BaseUtc, january.EarliestTrackedUtc);
    }

    [Fact]
    public async Task Top_games_are_bounded_deterministic_and_only_include_tracked_play()
    {
        using var files = new DatabaseTestDirectory();
        var token = TestContext.Current.CancellationToken;
        var database = await SeedAsync(files, token,
            new Game(Id(1), "a", "Alpha"),
            new Game(Id(2), "b", "Beta"),
            new Game(Id(3), "c", "Charlie"),
            new Game(Id(4), "d", "Delta"));
        await RecordAsync(database, Session(Id(1), BaseUtc, BaseUtc.AddSeconds(20), 20,
            TrackedSessionTerminalState.Completed), token);
        await RecordAsync(database, Session(Id(2), BaseUtc.AddMinutes(1), BaseUtc.AddMinutes(1).AddSeconds(20), 20,
            TrackedSessionTerminalState.Completed), token);
        await RecordAsync(database, Session(Id(3), BaseUtc.AddMinutes(2), BaseUtc.AddMinutes(2).AddSeconds(10), 10,
            TrackedSessionTerminalState.Completed), token);
        await RecordAsync(database, Session(Id(4), BaseUtc.AddMinutes(3), BaseUtc.AddMinutes(3), 0,
            TrackedSessionTerminalState.Degraded), token);
        var query = new SqliteLibraryInsightsQuery(database, files.PathFor());

        var bounded = await query.GetSummaryAsync(
            new LibrarySummaryRequest(LibrarySummaryPeriodKind.Month, 2026, 1, TimeZoneInfo.Utc, TopGames: 2), token);
        var all = await query.GetSummaryAsync(
            new LibrarySummaryRequest(LibrarySummaryPeriodKind.Month, 2026, 1, TimeZoneInfo.Utc, TopGames: 5), token);

        Assert.Equal(["Alpha", "Beta"], bounded.Period.TopGames.Select(game => game.Name));
        Assert.Equal(["Alpha", "Beta", "Charlie"], all.Period.TopGames.Select(game => game.Name));
        Assert.Equal(4, all.Period.SessionCount);
        Assert.Equal(50UL, all.Period.TrackedSeconds);
    }

    [Fact]
    public async Task Terminal_states_zero_seconds_and_game_deletion_stay_consistent()
    {
        using var files = new DatabaseTestDirectory();
        var token = TestContext.Current.CancellationToken;
        var database = await SeedAsync(files, token,
            new Game(Id(1), "a", "Alpha") { Playtime = 100 },
            new Game(Id(2), "b", "Beta") { Playtime = 50 });
        await RecordAsync(database, Session(Id(1), BaseUtc, BaseUtc.AddSeconds(10), 10,
            TrackedSessionTerminalState.Crashed), token);
        await RecordAsync(database, Session(Id(1), BaseUtc.AddMinutes(1), BaseUtc.AddMinutes(1), 0,
            TrackedSessionTerminalState.Degraded), token);
        await RecordAsync(database, Session(Id(2), BaseUtc.AddMinutes(2), BaseUtc.AddMinutes(2).AddSeconds(20), 20,
            TrackedSessionTerminalState.Stopped), token);
        // Zero-duration session exactly on the period boundary is still counted by that period.
        await RecordAsync(database, Session(Id(1), BaseUtc, BaseUtc, 0,
            TrackedSessionTerminalState.Completed), token);
        using (var connection = DatabaseTestDirectory.Connect(files.PathFor()))
        {
            var states = (await connection.QueryAsync<string>(
                "SELECT TerminalState FROM session_history ORDER BY StartedUtc, Id;")).ToArray();
            Assert.Equal(4, states.Length);
            Assert.Contains("completed", states);
            Assert.Contains("crashed", states);
            Assert.Contains("degraded", states);
            Assert.Contains("stopped", states);
        }

        var query = new SqliteLibraryInsightsQuery(database, files.PathFor());
        var before = await query.GetSummaryAsync(Request(LibrarySummaryPeriodKind.Month, 2026, 1), token);
        Assert.Equal(30UL, before.Totals.TrackedSeconds);
        Assert.Equal(4, before.Period.SessionCount);
        Assert.Equal(2, before.Totals.TotalGames);

        await database.WriteAsync(s => s.Games.DeleteAsync(Id(2)), token);
        var after = await query.GetSummaryAsync(Request(LibrarySummaryPeriodKind.Month, 2026, 1), token);
        Assert.Equal(1, after.Totals.TotalGames);
        Assert.Equal(10UL, after.Totals.TrackedSeconds);
        Assert.Equal(3, after.Period.SessionCount);
        Assert.Equal([Id(1)], after.Period.TopGames.Select(game => game.GameId));
        Assert.Equal(3, await database.ReadAsync(s => s.SessionHistory.CountAsync(), token));
    }

    [Fact]
    public async Task Saturated_playtime_totals_do_not_overflow_the_summary()
    {
        using var files = new DatabaseTestDirectory();
        var token = TestContext.Current.CancellationToken;
        var database = await SeedAsync(files, token,
            new Game(Id(1), "a", "Alpha") { Playtime = ulong.MaxValue },
            new Game(Id(2), "b", "Beta") { Playtime = ulong.MaxValue });
        var query = new SqliteLibraryInsightsQuery(database, files.PathFor());

        var summary = await query.GetSummaryAsync(Request(LibrarySummaryPeriodKind.Month, 2026, 1), token);

        Assert.Equal(2, summary.Totals.TotalGames);
        Assert.Equal(ulong.MaxValue, summary.Totals.ImportedLifetimeSeconds);
    }

    [Fact]
    public async Task Hidden_games_follow_the_home_visibility_policy()
    {
        using var files = new DatabaseTestDirectory();
        var token = TestContext.Current.CancellationToken;
        var database = await SeedAsync(files, token,
            new Game(Id(1), "a", "Visible"),
            new Game(Id(2), "b", "Hidden") { Hidden = true });
        await RecordAsync(database, Session(Id(1), BaseUtc, BaseUtc.AddSeconds(10), 10,
            TrackedSessionTerminalState.Completed), token);
        await RecordAsync(database, Session(Id(2), BaseUtc, BaseUtc.AddSeconds(20), 20,
            TrackedSessionTerminalState.Completed), token);
        var query = new SqliteLibraryInsightsQuery(database, files.PathFor());

        var visible = await query.GetSummaryAsync(Request(LibrarySummaryPeriodKind.Month, 2026, 1), token);
        var includingHidden = await query.GetSummaryAsync(
            Request(LibrarySummaryPeriodKind.Month, 2026, 1) with { Policy = new LibraryInsightsPolicy(true) }, token);

        Assert.Equal(1, visible.Totals.TotalGames);
        Assert.Equal(10UL, visible.Totals.TrackedSeconds);
        Assert.Equal(["Visible"], visible.Period.TopGames.Select(game => game.Name));
        Assert.Equal(2, includingHidden.Totals.TotalGames);
        Assert.Equal(30UL, includingHidden.Totals.TrackedSeconds);
    }

    private static LibrarySummaryRequest Request(
        LibrarySummaryPeriodKind kind, int year, int month, TimeZoneInfo? timeZone = null) =>
        new(kind, year, month, timeZone ?? TimeZoneInfo.Utc);

    private static TrackedSessionHistory Session(
        Guid gameId, DateTime started, DateTime ended, ulong seconds, TrackedSessionTerminalState state) =>
        new(Guid.NewGuid(), gameId, started, ended, seconds, state, TrackedSessionHistory.LocalProcessSource);

    private static Task<bool> RecordAsync(
        LibraryDatabase database, TrackedSessionHistory entry, CancellationToken token) =>
        database.WriteAsync(s => s.SessionHistory.RecordAsync(entry, entry.EndedUtc), token);

    private static Guid Id(int id) => Guid.Parse($"00000000-0000-0000-0000-{id:x12}");

    private static async Task<LibraryDatabase> SeedAsync(
        DatabaseTestDirectory files, CancellationToken cancellationToken, params Game[] games)
    {
        var database = await LibraryDatabase.OpenAsync(files.PathFor(), cancellationToken);
        await database.WriteAsync(async session =>
        {
            foreach (var game in games)
            {
                await session.Games.AddAsync(new StoredGame(game));
            }

            return true;
        }, cancellationToken);
        return database;
    }
}
