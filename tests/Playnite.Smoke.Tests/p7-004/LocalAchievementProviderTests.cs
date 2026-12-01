using System.Diagnostics;
using System.Text.Json.Nodes;
using Playnite.Core.Plugins;
using Playnite.Desktop.Plugins;
using Xunit;

namespace Playnite.Smoke.Tests;

public sealed class LocalAchievementProviderTests : IDisposable
{
    private static readonly byte[] OnePixelPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    private static readonly byte[] MinimalJpeg = Convert.FromBase64String(
        "/9j/4AAQSkZJRgABAQEAYABgAAD/2wBDAAgGBgcGBQgHBwcJCQgKDBQNDAsLDBkSEw8UHRofHh0aHBwgJC4nICIsIxwcKDcpLDAxNDQ0Hyc5PTgyPC4zNDL/wAALCAABAAEBAREA/8QAFAABAAAAAAAAAAAAAAAAAAAACf/EABQQAQAAAAAAAAAAAAAAAAAAAAD/2gAIAQEAAD8AKp//2Q==");

    private readonly DirectoryInfo library = Directory.CreateTempSubdirectory("playnite-achievements-");
    private readonly Guid gameId = Guid.Parse("18d7f8cb-4bb8-4cc4-a4de-c6b13d72f048");

    private LocalAchievementProvider Provider => new(library.FullName);

    private string AchievementsDirectory =>
        Directory.CreateDirectory(Path.Combine(library.FullName, "achievements")).FullName;

    private string DocumentPath => Path.Combine(AchievementsDirectory, gameId.ToString("D") + ".json");

    public void Dispose() => library.Delete(recursive: true);

    [Fact]
    public async Task Orders_unlocked_newest_first_then_locked_by_progress_and_name()
    {
        var token = TestContext.Current.CancellationToken;
        var now = DateTimeOffset.UtcNow;
        WriteDocument(new JsonArray(
            Record("unlock-old", "Zeta", unlocked: true, now.AddHours(-1)),
            Record("unlock-new", "Beta", unlocked: true, now),
            Record("unlock-mid", "Alpha", unlocked: true, now.AddMinutes(-30)),
            Locked("locked-nine", "Delta", 9, 10),
            Locked("locked-full", "Charlie", 10, 10),
            Locked("locked-half", "Bravo", 1, 2),
            Record("locked-none", "Aardvark", unlocked: false)));

        var page = await Provider.GetAchievementsAsync(new AchievementPageRequest(gameId), token);

        Assert.True(page.Succeeded);
        Assert.Equal(7, page.TotalCount);
        Assert.Equal("Test provider", page.ProviderName);
        Assert.Equal(
            ["unlock-new", "unlock-mid", "unlock-old",
             "locked-full", "locked-nine", "locked-half", "locked-none"],
            page.Items.Select(item => item.AchievementId).ToArray());
        Assert.All(page.Items.Take(3), item => Assert.True(item.Unlocked));
        Assert.All(page.Items.Skip(3), item => Assert.False(item.Unlocked));
        Assert.Equal(now, page.Items[0].UnlockedAt);
        Assert.Equal((9, 10), (page.Items[4].CurrentProgress, page.Items[4].TotalProgress));
        Assert.Equal("Delta", page.Items[4].Name);
    }

    [Fact]
    public async Task Pages_up_to_fifty_with_a_stable_cursor_and_clamps_the_page_size()
    {
        var token = TestContext.Current.CancellationToken;
        var records = new JsonArray();
        for (var index = 0; index < 60; index++)
        {
            records.Add(Record($"achievement-{index:D2}", $"Achievement {index:D2}", unlocked: false));
        }

        WriteDocument(records);
        var provider = Provider;
        var first = await provider.GetAchievementsAsync(new AchievementPageRequest(gameId, null, 50), token);
        Assert.True(first.Succeeded);
        Assert.Equal(60, first.TotalCount);
        Assert.Equal(50, first.Items.Count);
        Assert.Equal("achievement-00", first.Items[0].AchievementId);
        Assert.Equal("achievement-49", first.Items[^1].AchievementId);
        Assert.NotNull(first.NextCursor);
        Assert.StartsWith("v1:", first.Revision, StringComparison.Ordinal);

        var second = await provider.GetAchievementsAsync(
            new AchievementPageRequest(gameId, first.NextCursor, 50), token);
        Assert.Equal(10, second.Items.Count);
        Assert.Equal("achievement-50", second.Items[0].AchievementId);
        Assert.Equal("achievement-59", second.Items[^1].AchievementId);
        Assert.Null(second.NextCursor);
        Assert.Equal(first.Revision, second.Revision);

        var repeated = await provider.GetAchievementsAsync(
            new AchievementPageRequest(gameId, first.NextCursor, 50), token);
        Assert.Equal(
            second.Items.Select(item => item.AchievementId),
            repeated.Items.Select(item => item.AchievementId));

        var clampedHigh = await provider.GetAchievementsAsync(
            new AchievementPageRequest(gameId, null, 500), token);
        Assert.Equal(AchievementPageLimits.MaxPageSize, clampedHigh.Items.Count);
        var clampedLow = await provider.GetAchievementsAsync(
            new AchievementPageRequest(gameId, null, 0), token);
        Assert.Single(clampedLow.Items);

        var bogusCursor = await provider.GetAchievementsAsync(
            new AchievementPageRequest(gameId, "not-a-cursor", 20), token);
        Assert.Equal("achievement-00", bogusCursor.Items[0].AchievementId);
    }

    [Fact]
    public async Task Cursor_keys_stay_unambiguous_when_names_and_ids_contain_colons()
    {
        var token = TestContext.Current.CancellationToken;
        WriteDocument(new JsonArray(
            Locked("3:4", "a", 1, 10),
            Locked("4", "a:3", 1, 10),
            Locked("z", "z", 1, 10)));

        var provider = Provider;
        var first = await provider.GetAchievementsAsync(new AchievementPageRequest(gameId, null, 2), token);
        Assert.True(first.Succeeded, first.Error);
        Assert.Equal(["3:4", "4"], first.Items.Select(item => item.AchievementId).ToArray());
        Assert.NotNull(first.NextCursor);

        var second = await provider.GetAchievementsAsync(
            new AchievementPageRequest(gameId, first.NextCursor, 2), token);
        Assert.True(second.Succeeded, second.Error);
        Assert.Equal(["z"], second.Items.Select(item => item.AchievementId).ToArray());
    }

    [Fact]
    public async Task A_rejected_record_does_not_claim_its_id()
    {
        var token = TestContext.Current.CancellationToken;
        WriteDocument(new JsonArray(
            Record("same-id", "Rejected first", unlocked: true, unlockedAt: null, includeUnlockedAt: false),
            Record("same-id", "Accepted second", unlocked: false)));

        var page = await Provider.GetAchievementsAsync(new AchievementPageRequest(gameId), token);

        Assert.True(page.Succeeded, page.Error);
        var item = Assert.Single(page.Items);
        Assert.Equal("same-id", item.AchievementId);
        Assert.Equal("Accepted second", item.Name);
    }

    [Fact]
    public async Task Rejects_malformed_oversized_and_unknown_documents()
    {
        var token = TestContext.Current.CancellationToken;
        var provider = Provider;

        File.WriteAllText(DocumentPath, "{ not json");
        var malformed = await provider.GetAchievementsAsync(new AchievementPageRequest(gameId), token);
        Assert.False(malformed.Succeeded);
        Assert.Contains("not valid JSON", malformed.Error);
        Assert.False(await provider.HasAchievementsAsync(gameId, token));

        File.WriteAllText(DocumentPath, "[1,2,3]");
        Assert.False((await provider.GetAchievementsAsync(new AchievementPageRequest(gameId), token)).Succeeded);

        WriteDocument(new JsonArray(Record("id-1", "Name", unlocked: false)), version: 2);
        Assert.False((await provider.GetAchievementsAsync(new AchievementPageRequest(gameId), token)).Succeeded);

        File.WriteAllText(DocumentPath,
            $$"""{"version":1,"provider":"Test","achievements":[],"command":"/bin/sh"}""");
        var unknownRoot = await provider.GetAchievementsAsync(new AchievementPageRequest(gameId), token);
        Assert.False(unknownRoot.Succeeded);
        Assert.Contains("unknown field", unknownRoot.Error);

        var oversized = new byte[LocalAchievementProvider.MaxDocumentBytes + 1];
        Array.Fill(oversized, (byte)' ');
        oversized[0] = (byte)'{';
        oversized[^1] = (byte)'}';
        File.WriteAllBytes(DocumentPath, oversized);
        var tooLarge = await provider.GetAchievementsAsync(new AchievementPageRequest(gameId), token);
        Assert.False(tooLarge.Succeeded);
        Assert.Contains("byte limit", tooLarge.Error);

        var many = new JsonArray();
        for (var index = 0; index <= LocalAchievementProvider.MaxAchievements; index++)
        {
            many.Add(Record($"id-{index}", $"Name {index}", unlocked: false));
        }

        WriteDocument(many);
        var tooMany = await provider.GetAchievementsAsync(new AchievementPageRequest(gameId), token);
        Assert.False(tooMany.Succeeded);
        Assert.Contains("more than", tooMany.Error);
    }

    [Fact]
    public async Task Skips_records_with_missing_ids_unknown_fields_and_oversized_strings()
    {
        var token = TestContext.Current.CancellationToken;
        WriteDocument(new JsonArray(
            Record("good-1", "Good one", unlocked: false),
            new JsonObject { ["name"] = "Missing id", ["unlocked"] = false },
            new JsonObject { ["id"] = "unknown-field", ["name"] = "Unknown", ["unlocked"] = false, ["command"] = "/bin/sh" },
            Record("long-name", new string('n', LocalAchievementProvider.MaxNameLength + 1), unlocked: false),
            Record("long-description", "Long description", unlocked: false,
                description: new string('d', LocalAchievementProvider.MaxDescriptionLength + 1)),
            Record("good-1", "Duplicate id", unlocked: false),
            Record("unlocked-no-time", "No time", unlocked: true, unlockedAt: null, includeUnlockedAt: false),
            Record("bad-progress", "Bad progress", unlocked: false, current: 5, total: 4),
            Record("bad-progress-kind", "Bad progress kind", unlocked: false, current: -1, total: 10),
            new JsonObject
            {
                ["id"] = "unknown-progress",
                ["name"] = "Unknown progress",
                ["unlocked"] = false,
                ["progress"] = new JsonObject { ["current"] = 1, ["total"] = 2, ["unit"] = "stars" },
            },
            Record("bad-time", "Bad time", unlocked: true, rawUnlockedAt: "yesterday"),
            Record("good-2", "Good two", unlocked: false)));

        var page = await Provider.GetAchievementsAsync(new AchievementPageRequest(gameId), token);

        Assert.True(page.Succeeded, page.Error);
        Assert.Equal(["good-1", "good-2"], page.Items.Select(item => item.AchievementId).ToArray());
    }

    [Fact]
    public async Task Rejects_symlinked_traversal_and_non_regular_icon_files()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = AchievementsDirectory;
        var outside = Path.Combine(library.FullName, "outside.png");
        File.WriteAllBytes(outside, OnePixelPng);
        File.WriteAllBytes(Path.Combine(directory, "valid.png"), OnePixelPng);
        File.CreateSymbolicLink(Path.Combine(directory, "linked.png"), outside);

        var fifo = Path.Combine(directory, "pipe.png");
        using (var process = Process.Start(new ProcessStartInfo("/usr/bin/mkfifo")
        {
            UseShellExecute = false,
            ArgumentList = { fifo },
        })!)
        {
            await process.WaitForExitAsync(token);
            Assert.Equal(0, process.ExitCode);
        }

        WriteDocument(new JsonArray(
            Record("valid", "Valid icon", unlocked: false, icon: "valid.png"),
            Record("linked", "Linked icon", unlocked: false, icon: "linked.png"),
            Record("outside", "Traversal icon", unlocked: false, icon: "../outside.png"),
            Record("absolute", "Absolute icon", unlocked: false, icon: outside),
            Record("fifo", "FIFO icon", unlocked: false, icon: "pipe.png"),
            Record("backslash", "Backslash icon", unlocked: false, icon: "..\\outside.png"),
            Record("empty-segment", "Empty segment", unlocked: false, icon: "icons//valid.png")));

        var page = await Provider.GetAchievementsAsync(new AchievementPageRequest(gameId), token);

        Assert.True(page.Succeeded, page.Error);
        var item = Assert.Single(page.Items);
        Assert.Equal("valid", item.AchievementId);
        Assert.Equal(Path.Combine(directory, "valid.png"), item.IconPath);
    }

    [Fact]
    public async Task Validates_icon_type_size_and_dimensions()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = AchievementsDirectory;
        File.WriteAllBytes(Path.Combine(directory, "valid.png"), OnePixelPng);
        File.WriteAllBytes(Path.Combine(directory, "valid.jpg"), MinimalJpeg);
        File.WriteAllText(Path.Combine(directory, "fake.png"), "not an image");
        File.WriteAllBytes(Path.Combine(directory, "mismatch.png"), MinimalJpeg);

        var oversized = Path.Combine(directory, "oversized.png");
        File.WriteAllBytes(oversized, OnePixelPng);
        using (var stream = File.OpenWrite(oversized))
        {
            stream.SetLength(LocalAchievementProvider.MaxIconBytes + 1);
        }

        var huge = (byte[])OnePixelPng.Clone();
        huge[16] = 0;
        huge[17] = 0;
        huge[18] = 0x4E;
        huge[19] = 0x20;
        huge[20] = 0;
        huge[21] = 0;
        huge[22] = 0x4E;
        huge[23] = 0x20;
        File.WriteAllBytes(Path.Combine(directory, "huge.png"), huge);

        WriteDocument(new JsonArray(
            Record("valid-png", "Valid png", unlocked: false, icon: "valid.png"),
            Record("valid-jpeg", "Valid jpeg", unlocked: false, icon: "valid.jpg"),
            Record("fake", "Fake image", unlocked: false, icon: "fake.png"),
            Record("mismatch", "Mismatched signature", unlocked: false, icon: "mismatch.png"),
            Record("oversized", "Oversized image", unlocked: false, icon: "oversized.png"),
            Record("huge", "Huge dimensions", unlocked: false, icon: "huge.png")));

        var page = await Provider.GetAchievementsAsync(new AchievementPageRequest(gameId), token);

        Assert.True(page.Succeeded, page.Error);
        Assert.Equal(
            ["valid-jpeg", "valid-png"],
            page.Items.Select(item => item.AchievementId).ToArray());
    }

    [Fact]
    public async Task Revision_changes_and_missing_or_empty_documents_are_honest_empty_pages()
    {
        var token = TestContext.Current.CancellationToken;
        var provider = Provider;
        Assert.Equal(0, provider.ScanCount);
        Assert.False(await provider.HasAchievementsAsync(gameId, token));
        Assert.Equal(1, provider.ScanCount);

        var missing = await provider.GetAchievementsAsync(new AchievementPageRequest(gameId), token);
        Assert.True(missing.Succeeded);
        Assert.Empty(missing.Items);
        Assert.Equal("empty", missing.Revision);

        WriteDocument(new JsonArray(Record("first", "First", unlocked: false)));
        var first = await provider.GetAchievementsAsync(new AchievementPageRequest(gameId), token);
        Assert.Single(first.Items);
        Assert.StartsWith("v1:", first.Revision, StringComparison.Ordinal);

        WriteDocument(new JsonArray(
            Record("first", "First", unlocked: false),
            Record("second", "Second", unlocked: false)));
        var second = await provider.GetAchievementsAsync(new AchievementPageRequest(gameId), token);
        Assert.Equal(2, second.TotalCount);
        Assert.NotEqual(first.Revision, second.Revision);

        WriteDocument(new JsonArray());
        var empty = await provider.GetAchievementsAsync(new AchievementPageRequest(gameId), token);
        Assert.True(empty.Succeeded);
        Assert.Empty(empty.Items);
        Assert.Equal(0, empty.TotalCount);
        Assert.NotEqual(second.Revision, empty.Revision);
        Assert.False(await provider.HasAchievementsAsync(gameId, token));

        var unconfigured = await new LocalAchievementProvider().GetAchievementsAsync(
            new AchievementPageRequest(gameId), token);
        Assert.True(unconfigured.Succeeded);
        Assert.Empty(unconfigured.Items);
        Assert.Equal("unconfigured", unconfigured.Revision);
    }

    [Fact]
    public async Task Provider_failures_are_isolated_and_empty_games_are_rejected()
    {
        var token = TestContext.Current.CancellationToken;
        var provider = Provider;
        WriteDocument(new JsonArray(Record("first", "First", unlocked: false)));

        var emptyGame = await provider.GetAchievementsAsync(new AchievementPageRequest(Guid.Empty), token);
        Assert.False(emptyGame.Succeeded);
        Assert.Contains("game is required", emptyGame.Error);

        File.WriteAllText(DocumentPath, "{ broken");
        var failed = await provider.GetAchievementsAsync(new AchievementPageRequest(gameId), token);
        Assert.False(failed.Succeeded);
        Assert.Empty(failed.Items);
        Assert.NotNull(failed.Error);

        WriteDocument(new JsonArray(Record("first", "First", unlocked: false)));
        var recovered = await provider.GetAchievementsAsync(new AchievementPageRequest(gameId), token);
        Assert.True(recovered.Succeeded);
        Assert.Single(recovered.Items);
    }

    [Fact]
    public async Task Rejects_symlinked_achievements_folder_and_document()
    {
        var token = TestContext.Current.CancellationToken;
        var outside = Directory.CreateDirectory(Path.Combine(library.FullName, "outside"));
        var outsideDocument = Path.Combine(outside.FullName, gameId.ToString("D") + ".json");
        File.WriteAllText(outsideDocument, Document(new JsonArray(Record("first", "First", unlocked: false))));

        var achievements = Path.Combine(library.FullName, "achievements");
        Directory.CreateSymbolicLink(achievements, outside.FullName);
        var provider = Provider;
        Assert.False(await provider.HasAchievementsAsync(gameId, token));
        Assert.Empty((await provider.GetAchievementsAsync(new AchievementPageRequest(gameId), token)).Items);

        Directory.Delete(achievements);
        var real = Directory.CreateDirectory(achievements).FullName;
        File.CreateSymbolicLink(Path.Combine(real, gameId.ToString("D") + ".json"), outsideDocument);
        Assert.False(await provider.HasAchievementsAsync(gameId, token));
        Assert.Empty((await Provider.GetAchievementsAsync(new AchievementPageRequest(gameId), token)).Items);
    }

    [Fact]
    public async Task Cancellation_before_a_read_does_not_scan()
    {
        var provider = Provider;
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            provider.GetAchievementsAsync(new AchievementPageRequest(gameId), cancellation.Token));
        Assert.Equal(0, provider.ScanCount);
    }

    private void WriteDocument(JsonArray achievements, int version = 1) =>
        File.WriteAllText(DocumentPath, Document(achievements, version));

    private static string Document(JsonArray achievements, int version = 1) =>
        new JsonObject
        {
            ["version"] = version,
            ["provider"] = "Test provider",
            ["achievements"] = achievements,
        }.ToJsonString();

    private static JsonObject Locked(string id, string name, int current, int total) =>
        Record(id, name, unlocked: false, current: current, total: total);

    private static JsonObject Record(
        string id,
        string name,
        bool unlocked,
        DateTimeOffset? unlockedAt = null,
        string? description = null,
        string? icon = null,
        int? current = null,
        int? total = null,
        bool includeUnlockedAt = true,
        string? rawUnlockedAt = null)
    {
        var record = new JsonObject
        {
            ["id"] = id,
            ["name"] = name,
            ["unlocked"] = unlocked,
        };
        if (description is not null)
        {
            record["description"] = description;
        }

        if (icon is not null)
        {
            record["icon"] = icon;
        }

        if (rawUnlockedAt is not null)
        {
            record["unlockedAt"] = rawUnlockedAt;
        }
        else if (includeUnlockedAt && (unlocked || unlockedAt is not null))
        {
            record["unlockedAt"] = (unlockedAt ?? DateTimeOffset.UtcNow).ToString("O");
        }

        if (current is not null && total is not null)
        {
            record["progress"] = new JsonObject { ["current"] = current, ["total"] = total };
        }

        return record;
    }
}
