using Playnite.Core.Database;
using Playnite.Core.Library;
using Playnite.Core.Models;
using Playnite.Core.Tests.Database;
using Xunit;

namespace Playnite.Core.Tests.Library;

public sealed class LibraryInsightsQueryTests
{
    [Fact]
    public async Task Continue_orders_recent_play_history_and_honours_the_limit()
    {
        using var files = new DatabaseTestDirectory();
        var token = TestContext.Current.CancellationToken;
        var database = await SeedAsync(files, token,
            Played(1, "Oldest", Utc(2026, 11, 10)),
            Played(2, "Newest", Utc(2026, 11, 25)),
            Played(3, "Middle", Utc(2026, 11, 20)));
        var query = new SqliteLibraryInsightsQuery(database, files.PathFor());

        var snapshot = await query.GetHomeAsync(continueLimit: 2, discoverLimit: 2, cancellationToken: token);

        Assert.Equal(["Newest", "Middle"], snapshot.Continue.Select(game => game.Name));
        Assert.Empty(snapshot.Discover);
    }

    [Fact]
    public async Task Discover_prefers_installed_unplayed_then_favorites_and_honours_the_limit()
    {
        using var files = new DatabaseTestDirectory();
        var token = TestContext.Current.CancellationToken;
        var database = await SeedAsync(files, token,
            new Game(Id(1), "1") { Name = "Favorite Unplayed", Favorite = true },
            new Game(Id(2), "2") { Name = "Installed Unplayed", IsInstalled = true },
            new Game(Id(3), "3") { Name = "Favorite Installed", IsInstalled = true, Favorite = true },
            new Game(Id(4), "4") { Name = "Played Favorite", IsInstalled = true, Favorite = true, PlayCount = 1 },
            new Game(Id(5), "5") { Name = "Played Only", IsInstalled = true, PlayCount = 1 });
        var query = new SqliteLibraryInsightsQuery(database, files.PathFor());

        var snapshot = await query.GetHomeAsync(continueLimit: 6, discoverLimit: 3, cancellationToken: token);

        // Installed-unplayed rows sort ahead of favorites that were already played.
        Assert.Equal(
            ["Favorite Installed", "Installed Unplayed", "Favorite Unplayed"],
            snapshot.Discover.Select(game => game.Name));
        Assert.DoesNotContain(snapshot.Discover, game => game.Name == "Played Only");
    }

    [Fact]
    public async Task Hidden_games_are_excluded_unless_the_policy_includes_them()
    {
        using var files = new DatabaseTestDirectory();
        var token = TestContext.Current.CancellationToken;
        var database = await SeedAsync(files, token,
            Played(1, "Visible", Utc(2026, 11, 25)),
            Played(2, "Hidden Recent", Utc(2026, 11, 26), hidden: true),
            new Game(Id(3), "3") { Name = "Hidden Favorite", Favorite = true, Hidden = true },
            new Game(Id(4), "4") { Name = "Visible Unplayed", IsInstalled = true });
        var query = new SqliteLibraryInsightsQuery(database, files.PathFor());

        var visible = await query.GetHomeAsync(cancellationToken: token);
        var includingHidden = await query.GetHomeAsync(new LibraryInsightsPolicy(IncludeHidden: true), cancellationToken: token);

        Assert.Equal(["Visible"], visible.Continue.Select(game => game.Name));
        Assert.Equal(["Visible Unplayed"], visible.Discover.Select(game => game.Name));
        Assert.Equal(["Hidden Recent", "Visible"], includingHidden.Continue.Select(game => game.Name));
        Assert.Contains(includingHidden.Discover, game => game.Name == "Hidden Favorite");
    }

    [Fact]
    public async Task Linked_titles_collapse_to_one_deterministic_entry_per_title()
    {
        using var files = new DatabaseTestDirectory();
        var token = TestContext.Current.CancellationToken;
        var database = await SeedAsync(files, token,
            Played(10, "Continue Preferred", Utc(2026, 11, 25)),
            Played(11, "Continue Linked", Utc(2026, 11, 20)),
            new Game(Id(20), "20") { Name = "Discover Alpha", IsInstalled = true },
            new Game(Id(21), "21") { Name = "Discover Beta", IsInstalled = true });
        await database.WriteAsync(async session =>
        {
            await session.ExecuteAsync("""
                INSERT INTO game_title_link(GameId, SourceGameId, TargetProviderId, TargetStoreGameId, ProviderId, StoreGameId)
                VALUES (@GameId, @SourceGameId, @TargetProviderId, @TargetStoreGameId, @ProviderId, @StoreGameId);
                """, Link(Id(10), Id(11)));
            await session.ExecuteAsync("""
                INSERT INTO game_title_link(GameId, SourceGameId, TargetProviderId, TargetStoreGameId, ProviderId, StoreGameId)
                VALUES (@GameId, @SourceGameId, @TargetProviderId, @TargetStoreGameId, @ProviderId, @StoreGameId);
                """, Link(Id(20), Id(21)));
            return true;
        }, token);
        var query = new SqliteLibraryInsightsQuery(database, files.PathFor());

        var first = await query.GetHomeAsync(cancellationToken: token);
        var second = await query.GetHomeAsync(cancellationToken: token);

        Assert.Equal(["Continue Preferred"], first.Continue.Select(game => game.Name));
        Assert.Equal(["Discover Alpha"], first.Discover.Select(game => game.Name));
        Assert.Equal(first.Continue.Select(game => game.Id), second.Continue.Select(game => game.Id));
        Assert.Equal(first.Discover.Select(game => game.Id), second.Discover.Select(game => game.Id));
    }

    [Fact]
    public async Task Continue_caps_the_shelf_at_the_requested_limit()
    {
        using var files = new DatabaseTestDirectory();
        var token = TestContext.Current.CancellationToken;
        var database = await SeedAsync(files, token, Enumerable.Range(1, 9)
            .Select(id => Played(id, $"Played {id:D2}", Utc(2026, 11, 10).AddDays(id)))
            .ToArray());
        var query = new SqliteLibraryInsightsQuery(database, files.PathFor());

        var snapshot = await query.GetHomeAsync(continueLimit: 6, cancellationToken: token);

        Assert.Equal(6, snapshot.Continue.Count);
        Assert.Equal(["Played 09", "Played 08", "Played 07", "Played 06", "Played 05", "Played 04"],
            snapshot.Continue.Select(game => game.Name));
    }

    [Fact]
    public async Task Empty_library_returns_two_empty_shelves()
    {
        using var files = new DatabaseTestDirectory();
        var token = TestContext.Current.CancellationToken;
        var database = await LibraryDatabase.OpenAsync(files.PathFor(), token);

        var snapshot = await new SqliteLibraryInsightsQuery(database, files.PathFor()).GetHomeAsync(cancellationToken: token);

        Assert.Empty(snapshot.Continue);
        Assert.Empty(snapshot.Discover);
    }

    [Fact]
    public async Task Recent_activity_without_play_count_still_continues_and_results_are_deterministic()
    {
        using var files = new DatabaseTestDirectory();
        var token = TestContext.Current.CancellationToken;
        var database = await SeedAsync(files, token,
            new Game(Id(1), "1") { Name = "Never Played", IsInstalled = true, LastActivity = Utc(2026, 11, 25) },
            Played(2, "Played", Utc(2026, 11, 24)),
            new Game(Id(3), "3") { Name = "Favorite", Favorite = true });
        var query = new SqliteLibraryInsightsQuery(database, files.PathFor());

        var snapshot = await query.GetHomeAsync(cancellationToken: token);
        var repeated = await query.GetHomeAsync(cancellationToken: token);

        // Last activity without a completed play still counts as "continue" history.
        Assert.Equal(["Never Played", "Played"], snapshot.Continue.Select(game => game.Name));
        Assert.Equal(["Favorite"], snapshot.Discover.Select(game => game.Name));
        Assert.Equal(snapshot.LibraryRevision, repeated.LibraryRevision);
        Assert.Equal(snapshot.Continue.Select(game => game.Id), repeated.Continue.Select(game => game.Id));
        Assert.Equal(snapshot.Discover.Select(game => game.Id), repeated.Discover.Select(game => game.Id));
    }

    [Fact]
    public async Task Committed_writes_advance_the_storage_revision()
    {
        using var files = new DatabaseTestDirectory();
        var token = TestContext.Current.CancellationToken;
        var database = await SeedAsync(files, token, new Game(Id(1), "1") { Name = "First" });
        var before = LibraryStorageRevision.For(files.PathFor());

        await database.WriteAsync(async session =>
        {
            await session.Games.AddAsync(new StoredGame(new Game(Id(2), "2") { Name = "Second" }));
            return true;
        }, token);

        var after = LibraryStorageRevision.For(files.PathFor());
        Assert.NotEqual(before, after);
        Assert.Equal(after, LibraryStorageRevision.For(files.PathFor()));
    }

    private static Game Played(int id, string name, DateTime lastActivity, bool hidden = false) =>
        new(Id(id), id.ToString(System.Globalization.CultureInfo.InvariantCulture))
        {
            Name = name,
            LastActivity = lastActivity,
            PlayCount = 1,
            Hidden = hidden,
        };

    private static object Link(Guid gameId, Guid sourceGameId) => new
    {
        GameId = gameId.ToString("D"),
        SourceGameId = sourceGameId.ToString("D"),
        TargetProviderId = Guid.NewGuid().ToString("D"),
        TargetStoreGameId = "target",
        ProviderId = Guid.NewGuid().ToString("D"),
        StoreGameId = "source",
    };

    private static Guid Id(int id) => Guid.Parse($"00000000-0000-0000-0000-{id:x12}");

    private static DateTime Utc(int year, int month, int day) =>
        new(year, month, day, 0, 0, 0, DateTimeKind.Utc);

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
