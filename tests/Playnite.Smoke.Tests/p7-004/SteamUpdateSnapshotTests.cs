using Playnite.Core;
using Playnite.Core.Database;
using Playnite.Core.Models;
using Playnite.Desktop.Shell;
using Playnite.Steam;
using Playnite.Steam.Sync;
using Xunit;

namespace Playnite.Smoke.Tests;

/// <summary>
/// Local-manifest update evidence for p7-004. Every tree is materialised from the checked-in
/// synthetic Steam fixtures under a temporary directory; no test reads a real Steam install or
/// reaches the network.
/// </summary>
public sealed class SteamUpdateSnapshotTests
{
    private static readonly DateTimeOffset InstalledUpdated = DateTimeOffset.FromUnixTimeSeconds(1700000000);

    [Fact]
    public void Typed_manifest_states_map_without_inventing_up_to_date()
    {
        var installed = App(10, SteamAppState.Installed, 4, InstalledUpdated);
        var pending = App(20, SteamAppState.UpdatePending, 6, InstalledUpdated.AddMinutes(1));
        var broken = App(30, SteamAppState.Broken, 4, null);
        var unavailable = App(40, SteamAppState.Unavailable, 0, null);
        var unknown = App(50, SteamAppState.Unknown, 5, null);
        var apps = new[] { installed, pending, broken, unavailable, unknown };

        var snapshot = SteamUpdateSnapshot.FromApps(apps);

        Assert.Equal(5, snapshot.Count);
        Assert.Equal(SteamUpdateDisplayState.UpToDate, snapshot.Find(10)!.DisplayState);
        Assert.Equal(SteamUpdateDisplayState.UpdatePending, snapshot.Find(20)!.DisplayState);
        Assert.Equal(SteamUpdateDisplayState.Unknown, snapshot.Find(30)!.DisplayState);
        Assert.Equal(SteamUpdateDisplayState.Unknown, snapshot.Find(40)!.DisplayState);
        Assert.Equal(SteamUpdateDisplayState.Unknown, snapshot.Find(50)!.DisplayState);
        Assert.Equal(6u, snapshot.Find(20)!.StateFlags);
        Assert.Equal(SteamAppState.UpdatePending, snapshot.Find(20)!.ManifestState);
        Assert.Equal(InstalledUpdated.AddMinutes(1), snapshot.Find(20)!.LastUpdated);
        Assert.Null(snapshot.Find(30)!.LastUpdated);
        Assert.Null(snapshot.Find(99));

        var store = new SteamUpdateSnapshotStore();
        var first = store.BeginSync();
        store.ApplyDiscovery(new SteamSyncDiscovery(apps, [], [], true), first);
        Assert.Equal(SteamUpdateDisplayState.UpdatePending, store.Current.Find(20)!.DisplayState);
        // A discovery that observed nothing is not evidence for the old app set; the previous
        // snapshot must not keep claiming a state for an app it no longer saw.
        var second = store.BeginSync();
        store.ApplyDiscovery(SteamSyncDiscovery.Empty(false), second);
        Assert.Null(store.Current.Find(20));
        var third = store.BeginSync();
        store.ApplyDiscovery(new SteamSyncDiscovery(apps, [], [], true), third);
        store.Clear();
        Assert.Null(store.Current.Find(20));
    }

    [Fact]
    public void A_superseded_sync_cannot_overwrite_newer_evidence()
    {
        var older = SteamSyncDiscovery.Empty(false);
        var newer = new SteamSyncDiscovery(
            [App(20, SteamAppState.UpdatePending, 6, InstalledUpdated)], [], [], true);
        var store = new SteamUpdateSnapshotStore();

        var olderGeneration = store.BeginSync();
        var newerGeneration = store.BeginSync();
        store.ApplyDiscovery(newer, newerGeneration);
        store.ApplyDiscovery(older, olderGeneration);

        Assert.Equal(SteamUpdateDisplayState.UpdatePending, store.Current.Find(20)!.DisplayState);
    }

    [Fact]
    public void Row_copy_claims_only_what_the_manifest_proves()
    {
        var pending = new LibraryRow(Guid.NewGuid(), "Pending", "20")
        {
            IsSteam = true,
            IsInstalled = true,
            UpdateState = SteamUpdateDisplayState.UpdatePending,
            SteamLastUpdated = InstalledUpdated,
        };
        Assert.Equal("Update pending", pending.UpdateStatusDisplay);
        Assert.Equal("Update pending · last updated 2023-11-14", pending.UpdateStatusDetail);
        Assert.Equal("Steam update status: Update pending", pending.UpdateStatusAutomationName);

        var unknown = new LibraryRow(Guid.NewGuid(), "Unknown", "30")
        {
            IsSteam = true,
            IsInstalled = true,
            UpdateState = SteamUpdateDisplayState.Unknown,
            SteamLastUpdated = InstalledUpdated,
        };
        Assert.Equal("Unknown", unknown.UpdateStatusDisplay);
        Assert.Equal("Unknown", unknown.UpdateStatusDetail);

        var removed = new LibraryRow(Guid.NewGuid(), "Removed", "40") { IsSteam = true };
        Assert.False(removed.HasUpdateStatus);
        Assert.Equal(string.Empty, removed.UpdateStatusDisplay);

        var local = new LibraryRow(Guid.NewGuid(), "Local", "local") { IsInstalled = true };
        Assert.False(local.HasUpdateStatus);
        Assert.Equal(string.Empty, local.UpdateStatusDisplay);
        Assert.Equal("Library · Installed", local.HeroMetadataDisplay);
    }

    [Fact]
    public async Task Fixture_sync_preserves_pending_installed_and_broken_evidence_with_install_state()
    {
        var directory = Directory.CreateTempSubdirectory("playnite-update-fixtures-");
        try
        {
            var (root, steamApps) = CreateSteamRoot(directory.FullName);
            CopyFixtureManifest(steamApps, "220", 220);
            CopyFixtureManifest(steamApps, "220", 221, flags: 6, installDir: "Half-Life 2 Pending");
            Directory.CreateDirectory(Path.Combine(steamApps, "common", "Half-Life 2"));
            Directory.CreateDirectory(Path.Combine(steamApps, "common", "Half-Life 2 Pending"));
            CopyFixtureManifest(steamApps, "999", 999, folder: "broken", installDir: "does-not-exist");
            WriteLibraryFolders(steamApps, root, ["220", "221", "999"]);

            var databasePath = Path.Combine(directory.FullName, "library.sqlite");
            var runner = new LibrarySteamSyncRunner(new TestEnvironment(directory.FullName));
            var result = await runner.SyncAsync(databasePath, TestContext.Current.CancellationToken);

            Assert.Equal(3, result.Added);
            Assert.True(result.Reconciled);

            var snapshot = runner.Updates.Current;
            Assert.Equal(SteamUpdateDisplayState.UpToDate, snapshot.Find(220)!.DisplayState);
            Assert.Equal(SteamUpdateDisplayState.UpdatePending, snapshot.Find(221)!.DisplayState);
            Assert.Equal(SteamUpdateDisplayState.Unknown, snapshot.Find(999)!.DisplayState);
            Assert.Equal(SteamAppState.Broken, snapshot.Find(999)!.ManifestState);
            Assert.Equal(InstalledUpdated, snapshot.Find(221)!.LastUpdated);

            var games = await ReadGamesAsync(databasePath);
            Assert.True(games[220].IsInstalled);
            Assert.True(games[221].IsInstalled);
            Assert.False(games[999].IsInstalled);
            Assert.Equal(SteamLibrarySyncService.GameIdFor(221), games[221].Id);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Repeated_sync_keeps_evidence_and_removal_drops_stale_state()
    {
        var directory = Directory.CreateTempSubdirectory("playnite-update-repeat-");
        try
        {
            var (root, steamApps) = CreateSteamRoot(directory.FullName);
            CopyFixtureManifest(steamApps, "220", 220);
            CopyFixtureManifest(steamApps, "570", 570);
            Directory.CreateDirectory(Path.Combine(steamApps, "common", "Half-Life 2"));
            Directory.CreateDirectory(Path.Combine(steamApps, "common", "dota 2 beta"));
            WriteLibraryFolders(steamApps, root, ["220", "570"]);

            var databasePath = Path.Combine(directory.FullName, "library.sqlite");
            var runner = new LibrarySteamSyncRunner(new TestEnvironment(directory.FullName));
            var first = await runner.SyncAsync(databasePath, TestContext.Current.CancellationToken);
            Assert.Equal(2, first.Added);
            Assert.Equal(SteamUpdateDisplayState.UpToDate, runner.Updates.Current.Find(220)!.DisplayState);

            var second = await runner.SyncAsync(databasePath, TestContext.Current.CancellationToken);
            Assert.Equal(2, second.Unchanged);
            Assert.Equal(0, second.Changes);
            Assert.Equal(SteamUpdateDisplayState.UpToDate, runner.Updates.Current.Find(220)!.DisplayState);

            // 570 keeps the library a positive, non-empty observation, so 220's absence is proof
            // of removal rather than an incomplete enumeration.
            File.Delete(Path.Combine(steamApps, "appmanifest_220.acf"));
            WriteLibraryFolders(steamApps, root, ["570"]);
            var third = await runner.SyncAsync(databasePath, TestContext.Current.CancellationToken);

            Assert.Equal(1, third.Removed);
            Assert.True(third.Reconciled);
            Assert.Null(runner.Updates.Current.Find(220));
            Assert.Equal(SteamUpdateDisplayState.UpToDate, runner.Updates.Current.Find(570)!.DisplayState);
            var games = await ReadGamesAsync(databasePath);
            Assert.False(games[220].IsInstalled);
            Assert.True(games[570].IsInstalled);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Missing_optional_fields_keep_the_state_without_a_timestamp()
    {
        var directory = Directory.CreateTempSubdirectory("playnite-update-optional-");
        try
        {
            var (root, steamApps) = CreateSteamRoot(directory.FullName);
            CopyFixtureManifest(steamApps, "220", 220, dropFields: ["LastUpdated", "SizeOnDisk"]);
            Directory.CreateDirectory(Path.Combine(steamApps, "common", "Half-Life 2"));
            WriteLibraryFolders(steamApps, root, ["220"]);

            var databasePath = Path.Combine(directory.FullName, "library.sqlite");
            var runner = new LibrarySteamSyncRunner(new TestEnvironment(directory.FullName));
            await runner.SyncAsync(databasePath, TestContext.Current.CancellationToken);

            var evidence = runner.Updates.Current.Find(220)!;
            Assert.Equal(SteamUpdateDisplayState.UpToDate, evidence.DisplayState);
            Assert.Null(evidence.LastUpdated);
            Assert.Equal(4u, evidence.StateFlags);
            Assert.Null((await ReadGamesAsync(databasePath))[220].InstallSize);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Override_install_state_stays_unchanged_while_update_evidence_is_recorded()
    {
        var directory = Directory.CreateTempSubdirectory("playnite-update-override-");
        try
        {
            var (root, steamApps) = CreateSteamRoot(directory.FullName);
            CopyFixtureManifest(steamApps, "220", 220, flags: 6);
            Directory.CreateDirectory(Path.Combine(steamApps, "common", "Half-Life 2"));
            WriteLibraryFolders(steamApps, root, ["220"]);

            var databasePath = Path.Combine(directory.FullName, "library.sqlite");
            var database = await LibraryDatabase.OpenAsync(databasePath, TestContext.Current.CancellationToken);
            var id = SteamLibrarySyncService.GameIdFor(220);
            await database.WriteAsync(async session =>
            {
                await session.Games.AddAsync(new StoredGame(new Game(id, "220", "Half-Life 2")
                {
                    PluginId = new Guid(SteamLibrarySyncService.SteamPluginId),
                    IsInstalled = false,
                    OverrideInstallState = true,
                    InstallDirectory = "/manual/half-life-2",
                }));
                return 0;
            }, TestContext.Current.CancellationToken);

            var runner = new LibrarySteamSyncRunner(new TestEnvironment(directory.FullName));
            await runner.SyncAsync(databasePath, TestContext.Current.CancellationToken);

            Assert.Equal(SteamUpdateDisplayState.UpdatePending, runner.Updates.Current.Find(220)!.DisplayState);
            var game = (await ReadGamesAsync(databasePath))[220];
            Assert.True(game.OverrideInstallState);
            Assert.False(game.IsInstalled);
            Assert.Equal("/manual/half-life-2", game.InstallDirectory);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static SteamApp App(uint appId, SteamAppState state, uint flags, DateTimeOffset? lastUpdated) =>
        new(appId, $"App {appId}", $"app-{appId}", "/tmp/steam", state, false, 100, lastUpdated, flags);

    private static (string Root, string SteamApps) CreateSteamRoot(string home)
    {
        var root = Path.Combine(home, ".local", "share", "Steam");
        var steamApps = Path.Combine(root, "steamapps");
        Directory.CreateDirectory(Path.Combine(steamApps, "common"));
        return (root, steamApps);
    }

    private static void WriteLibraryFolders(string steamApps, string root, IReadOnlyList<string> appIds)
    {
        var apps = string.Join(Environment.NewLine, appIds.Select(appId => $"\t\t\t\"{appId}\"\t\t\"123456\""));
        File.WriteAllText(Path.Combine(steamApps, "libraryfolders.vdf"),
            $$"""
            "libraryfolders"
            {
                "0"
                {
                    "path"    "{{root}}"
                    "apps"
                    {
            {{apps}}
                    }
                }
            }
            """);
    }

    private static void CopyFixtureManifest(
        string steamApps,
        string fixtureAppId,
        uint appId,
        string folder = "basic",
        uint? flags = null,
        string? installDir = null,
        IReadOnlyList<string>? dropFields = null)
    {
        var fixture = Path.Combine(RepositoryRoot(), "tests", "fixtures", "steam", folder, "steamapps",
            $"appmanifest_{fixtureAppId}.acf");
        var lines = new List<string>();
        foreach (var line in File.ReadAllLines(fixture))
        {
            var trimmed = line.TrimStart();
            // Both the tab-separated and space-separated fixture manifests are in scope.
            var parts = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            var key = parts.FirstOrDefault()?.Trim('"');
            if (key is "appid")
            {
                lines.Add($"\t\"appid\"\t\t\"{appId}\"");
            }
            else if (flags is uint value && key is "StateFlags")
            {
                lines.Add($"\t\"StateFlags\"\t\t\"{value}\"");
            }
            else if (installDir is not null && key is "installdir")
            {
                lines.Add($"\t\"installdir\"\t\t\"{installDir}\"");
            }
            else if (dropFields is not null && key is not null
                && dropFields.Any(field => string.Equals(field, key, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }
            else if (key is not null && string.Equals(key, "lastupdated", StringComparison.OrdinalIgnoreCase))
            {
                // The parser reads the lower-case field real manifests use; the basic fixture
                // spells it LastUpdated, so normalise the copied fixture instead of losing the
                // timestamp as an unknown field.
                var updated = parts.Length > 1 ? parts[^1].Trim('"') : string.Empty;
                lines.Add($"\t\"lastupdated\"\t\t\"{updated}\"");
            }
            else
            {
                lines.Add(line);
            }
        }

        File.WriteAllLines(Path.Combine(steamApps, $"appmanifest_{appId}.acf"), lines);
    }

    private static async Task<Dictionary<uint, Game>> ReadGamesAsync(string databasePath)
    {
        var database = await LibraryDatabase.OpenAsync(databasePath, TestContext.Current.CancellationToken);
        var stored = await database.ReadAsync(
            session => session.Games.GetAllAsync(), TestContext.Current.CancellationToken);
        return stored
            .Where(item => item.Value.PluginId == new Guid(SteamLibrarySyncService.SteamPluginId))
            .ToDictionary(item => uint.Parse(item.Value.GameId!, System.Globalization.CultureInfo.InvariantCulture),
                item => item.Value);
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Playnite.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }

    private sealed class TestEnvironment(string home) : IEnvironment
    {
        private readonly string dataHome = Path.Combine(home, ".local", "share");

        public string Home => home;

        public string CurrentDirectory => home;

        public string ProgramDirectory => home;

        public string? GetVariable(string name) => name switch
        {
            "HOME" => home,
            "XDG_DATA_HOME" => dataHome,
            _ => null,
        };
    }
}
