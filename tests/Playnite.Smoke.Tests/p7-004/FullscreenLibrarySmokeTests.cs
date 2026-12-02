using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Reflection;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Playnite.Core.Database;
using Playnite.Core.Hosting;
using Playnite.Core.Library;
using Playnite.Core.Models;
using Playnite.Core.Plugins;
using Playnite.Core.Queries;
using Playnite.Core.Themes;
using Playnite.Desktop.Fullscreen;
using Playnite.Desktop.Integration;
using Playnite.Desktop.Plugins;
using Playnite.Desktop.Shell;
using Playnite.Platform.DesktopIntegration;
using Playnite.Platform.Linux;
using Playnite.Platform.Sessions;
using Playnite.SDK;
using Playnite.Steam;
using Playnite.Steam.Sync;
using Xunit;

namespace Playnite.Smoke.Tests;

[Collection("HeadlessScreens")]
public sealed class FullscreenLibrarySmokeTests
{
    [Fact]
    public async Task Snes_folder_scan_keeps_one_entry_per_rom_and_switches_emulator_profiles()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-snes-");
        var dbPath = Path.Combine(directory.FullName, "library.sqlite");
        var model = new LibraryViewModel(dbPath);
        try
        {
            var folder = directory.CreateSubdirectory("ROM Collection");
            var nested = folder.CreateSubdirectory("SNES");
            var rom = Path.Combine(nested.FullName, "Example 'SNES'.SFC");
            var second = Path.Combine(folder.FullName, "Another.smc");
            var core = Path.Combine(directory.FullName, "snes9x_libretro.so");
            await File.WriteAllBytesAsync(rom, [], token);
            await File.WriteAllBytesAsync(second, [], token);
            await File.WriteAllBytesAsync(core, [], token);
            await File.WriteAllTextAsync(Path.Combine(folder.FullName, "README.txt"), "Ignored", token);
            Directory.CreateSymbolicLink(Path.Combine(nested.FullName, "cycle"), folder.FullName);

            await model.LoadAsync(token);
            Assert.Equal((2, 0), await model.ImportSnesFolderAsync(folder.FullName, SnesRomProfile.Standalone, null, token));
            Assert.Equal((0, 0), await model.ImportSnesFolderAsync(folder.FullName, SnesRomProfile.Standalone, null, token));
            Assert.Equal(2, model.Rows.Count);
            Assert.All(model.Rows, row => Assert.True(row.CanPlay));

            var row = Assert.Single(model.Rows, item => item.GameId == rom);
            var database = await LibraryDatabase.OpenAsync(dbPath, token);
            async Task<Game> ReadAsync() => (await database.ReadAsync(session => session.Games.GetAsync(row.Id), token))!.Value;
            var game = await ReadAsync();
            Assert.Equal(rom, Assert.Single(game.Roms).Path);
            await database.WriteAsync(async session =>
            {
                var stored = (await session.Games.GetAsync(row.Id))!;
                stored.Value.Name = "My SNES game";
                stored.Value.Favorite = true;
                await session.Games.UpdateAsync(stored);
                return true;
            }, token);
            var standalone = GameLaunchPlanner.TryBuildLaunchRequest(game,
                name => name == "snes9x-gtk" ? "/opt/snes9x-gtk" : null);
            Assert.Null(standalone.Error);
            Assert.Equal("/opt/snes9x-gtk", standalone.Request!.Executable);
            Assert.Equal([rom], standalone.Request.Arguments);

            Assert.Equal((0, 2), await model.ImportSnesFolderAsync(folder.FullName, SnesRomProfile.RetroArch, core, token));
            game = await ReadAsync();
            Assert.Equal("My SNES game", game.Name);
            Assert.True(game.Favorite);
            Assert.Single(game.GameActions);
            var retroArch = GameLaunchPlanner.TryBuildLaunchRequest(game, name => name == "retroarch" ? "/opt/retroarch" : null);
            Assert.Null(retroArch.Error);
            Assert.Equal("/opt/retroarch", retroArch.Request!.Executable);
            Assert.Equal(["-L", core, rom], retroArch.Request.Arguments);

            File.Delete(rom);
            var missing = GameLaunchPlanner.TryBuildLaunchRequest(game);
            Assert.Null(missing.Request);
            Assert.Contains("ROM file could not be found", missing.Error);
        }
        finally
        {
            model.Dispose();
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Controller_refreshes_ProtonDb_details_and_returns_to_the_same_game()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-fullscreen-plugins-");
        try
        {
            var path = Path.Combine(directory.FullName, "library.sqlite");
            var database = await LibraryDatabase.OpenAsync(path, token);
            var steamGame = new Game(Guid.NewGuid(), "220", "Half-Life 2")
            {
                PluginId = StoreCatalog.SteamPluginId,
                IsInstalled = true,
            };
            await database.WriteAsync(async session =>
            {
                await session.Games.AddAsync(new StoredGame(steamGame));
                await session.Games.AddAsync(new StoredGame(new Game(Guid.NewGuid(), "local", "Local game") { IsInstalled = true }));
                return true;
            }, token);

            var handler = new ProtonDbHandler();
            using var client = new HttpClient(handler);
            using var host = new PluginHost(PluginSurface.Desktop | PluginSurface.Fullscreen);
            Assert.True(host.RegisterBuiltIn(new SteamPlugin()));
            Assert.True(host.RegisterBuiltIn(new ProtonDbPlugin(client)));
            host.SettingsStore.Set(ProtonDbPlugin.PluginId, ProtonDbPlugin.OnlineLookupSettingKey, "true");
            var desktopOnlyActivations = 0;
            host.RegisterLazy(
                new PluginDescriptor("smoke.desktop-only", Guid.Empty, "Desktop only", new Version(1, 0),
                    PluginLoadKind.ExternalAssembly, PluginSurface.Desktop,
                    PluginCapabilityKind.UiSlots | PluginCapabilityKind.Commands, new PluginEntryPoints(Desktop: "desktop.dll")),
                () =>
                {
                    desktopOnlyActivations++;
                    throw new InvalidOperationException("Fullscreen tried to activate a desktop-only plugin.");
                });

            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                var opener = new Opener();
                var owner = new Window { Width = 1280, Height = 720 };
                var fullscreen = new FullscreenLibraryWindow(
                    new LibraryViewModel(path, host, ownsPlugins: false), new SteamPlayRequest(opener));
                owner.Show();
                var closed = fullscreen.RunAsync(owner);
                try
                {
                    await fullscreen.OperationTask;
                    var games = fullscreen.FindControl<ListBox>("GameList")!;
                    var details = fullscreen.FindControl<ScrollViewer>("DetailsPanel")!;
                    var actions = fullscreen.FindControl<WrapPanel>("DetailsPluginActions")!;
                    var badges = fullscreen.FindControl<WrapPanel>("DetailsPluginBadges")!;
                    var sections = fullscreen.FindControl<StackPanel>("DetailsPluginSections")!;
                    var status = fullscreen.FindControl<TextBlock>("StatusText")!;

                    fullscreen.HandleController(GamepadButton.Up);
                    fullscreen.HandleController(GamepadButton.Left);
                    fullscreen.HandleController(GamepadButton.Accept);
                    await fullscreen.OperationTask;
                    Assert.True(details.IsVisible);
                    Assert.Equal("ProtonDB: Gold", Assert.IsType<TextBlock>(Assert.IsType<Button>(Assert.Single(badges.Children)).Content).Text);
                    Assert.Contains(sections.GetLogicalDescendants().OfType<TextBlock>(), text => text.Text == "Tier: Gold");
                    Assert.Equal(1, handler.RequestCount);
                    Assert.Equal(0, desktopOnlyActivations);

                    fullscreen.HandleController(GamepadButton.Right);
                    var refresh = Assert.IsType<Button>(Assert.Single(actions.Children));
                    Assert.Equal("Refresh ProtonDB Rating", refresh.Content);
                    Assert.Same(refresh, fullscreen.FocusManager!.GetFocusedElement());
                    fullscreen.HandleController(GamepadButton.Accept);
                    await fullscreen.OperationTask;

                    Assert.Equal("ProtonDB rating refreshed: Platinum.", status.Text);
                    Assert.Equal("ProtonDB: Platinum", Assert.IsType<TextBlock>(Assert.IsType<Button>(Assert.Single(badges.Children)).Content).Text);
                    Assert.Contains(sections.GetLogicalDescendants().OfType<TextBlock>(), text => text.Text == "Tier: Platinum");
                    Assert.Equal(2, handler.RequestCount);
                    Assert.Same(refresh, fullscreen.FocusManager.GetFocusedElement());

                    fullscreen.HandleController(GamepadButton.Right);
                    fullscreen.HandleController(GamepadButton.Accept);
                    await fullscreen.OperationTask;
                    Assert.Equal(["https://www.protondb.com/app/220"], Assert.Single(opener.Requests).Arguments);

                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(details.IsVisible);
                    Assert.Equal(steamGame.Id, Assert.IsType<LibraryRow>(games.SelectedItem).Id);
                    Assert.Same(games, fullscreen.FocusManager.GetFocusedElement());

                    fullscreen.HandleController(GamepadButton.Right);
                    fullscreen.HandleController(GamepadButton.Up);
                    fullscreen.HandleController(GamepadButton.Left);
                    fullscreen.HandleController(GamepadButton.Accept);
                    await fullscreen.OperationTask;
                    Assert.Contains("Local game", fullscreen.FindControl<TextBlock>("DetailsText")!.Text);
                    Assert.Empty(actions.Children);
                    Assert.Empty(badges.Children);
                    Assert.Empty(sections.Children);
                    Assert.Equal(2, handler.RequestCount);

                    fullscreen.HandleController(GamepadButton.Back);
                    fullscreen.HandleController(GamepadButton.Left);
                    fullscreen.HandleController(GamepadButton.Up);
                    fullscreen.HandleController(GamepadButton.Left);
                    fullscreen.HandleController(GamepadButton.Accept);
                    await fullscreen.OperationTask;
                    fullscreen.HandleController(GamepadButton.Right);
                    fullscreen.HandleController(GamepadButton.Accept);
                    Assert.Equal(3, handler.RequestCount);
                    Assert.False(fullscreen.OperationTask.IsCompleted);
                    fullscreen.Close();
                    await closed;
                    Assert.True(handler.RefreshCancelled);
                    Assert.False(host.IsDisposed);
                }
                finally
                {
                    fullscreen.Close();
                    await closed;
                    owner.Close();
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Fullscreen_browses_and_plays_without_changing_the_desktop_selection()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-fullscreen-");
        try
        {
            var path = Path.Combine(directory.FullName, "library.sqlite");
            var database = await LibraryDatabase.OpenAsync(path, token);
            await database.WriteAsync(async session =>
            {
                for (var index = 0; index <= LibraryViewModel.PageSize; index++)
                {
                    var game = new Game(Guid.NewGuid(), (220 + index).ToString(), $"Game {index:D2}");
                    if (index == 4)
                    {
                        game.PluginId = new Guid(SteamLibrarySyncService.SteamPluginId);
                        game.IsInstalled = true;
                    }
                    if (index == 8)
                    {
                        game.IsInstalled = true;
                        game.GameActions =
                        [
                            new GameAction
                            {
                                Type = GameActionType.File,
                                IsPlayAction = true,
                                Path = "/usr/bin/sleep",
                                Arguments = "1",
                            },
                        ];
                    }
                    await session.Games.AddAsync(new StoredGame(game));
                }
                return true;
            }, token);

            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                var opener = new Opener();
                var model = new LibraryViewModel(path);
                var desktop = new LibraryGridView(new SteamPlayRequest(opener), fullscreenPreview: true);
                var owner = new Window { Width = 1280, Height = 720, Content = desktop };
                try
                {
                    await model.LoadAsync(token);
                    owner.Show();
                    desktop.Apply(model);
                    var desktopGames = desktop.FindControl<ListBox>("GameList")!;
                    desktopGames.SelectedIndex = 2;
                    await desktop.SelectionTask;
                    var entry = desktop.FindControl<Button>("FullscreenButton")!;
                    Click(entry);

                    var fullscreen = Assert.IsType<FullscreenLibraryWindow>(Assert.Single(owner.OwnedWindows));
                    await fullscreen.OperationTask;
                    Assert.Equal(WindowState.FullScreen, fullscreen.WindowState);
                    var games = fullscreen.FindControl<ListBox>("GameList")!;
                    var filter = fullscreen.FindControl<Button>("FilterButton")!;
                    Assert.Equal("Filter: Installed", filter.Content);
                    Assert.Equal(["Game 04", "Game 08"], games.Items.Cast<LibraryRow>().Select(row => row.Name));
                    await ChooseQuickFilterAsync(fullscreen, LibraryFilterMode.All);
                    Assert.Equal("Filter: All", filter.Content);
                    var play = fullscreen.FindControl<Button>("PlayButton")!;
                    Assert.Equal(4, games.SelectedIndex);
                    fullscreen.KeyPress(Key.Home, RawInputModifiers.None, PhysicalKey.Home, "");
                    Assert.Equal(0, games.SelectedIndex);
                    Assert.False(play.IsEnabled);

                    fullscreen.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, "");
                    Assert.Equal(4, games.SelectedIndex);
                    Assert.True(play.IsEnabled);
                    fullscreen.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r");
                    await fullscreen.OperationTask;
                    Assert.Equal(["steam://rungameid/224"], Assert.Single(opener.Requests).Arguments);

                    Assert.Null(fullscreen.FindControl<Button>("NextButton"));
                    Assert.Null(fullscreen.FindControl<Button>("PreviousButton"));
                    Assert.Null(fullscreen.FindControl<TextBlock>("PageText"));
                    var countText = fullscreen.FindControl<TextBlock>("LibraryCountText")!;
                    Assert.Equal(LibraryViewModel.PageSize + 1, games.ItemCount);
                    Assert.Equal("5 of 51 games", countText.Text);

                    for (var step = 0; step < 6; step++)
                    {
                        fullscreen.HandleController(GamepadButton.RightShoulder);
                    }
                    Assert.Equal("Game 50", Assert.IsType<LibraryRow>(games.SelectedItem).Name);
                    Assert.Equal("51 of 51 games", countText.Text);

                    for (var step = 0; step < 7; step++)
                    {
                        fullscreen.HandleController(GamepadButton.LeftShoulder);
                    }
                    Assert.Equal("Game 00", Assert.IsType<LibraryRow>(games.SelectedItem).Name);
                    Assert.Equal("1 of 51 games", countText.Text);
                    Assert.Same(games, fullscreen.FocusManager!.GetFocusedElement());

                    fullscreen.HandleController(GamepadButton.Down);
                    Assert.Equal("Game 04", Assert.IsType<LibraryRow>(games.SelectedItem).Name);
                    fullscreen.HandleController(GamepadButton.Accept);
                    await fullscreen.OperationTask;
                    Assert.Equal(2, opener.Requests.Count);
                    Assert.Equal("Game 04", Assert.IsType<LibraryRow>(games.SelectedItem).Name);

                    fullscreen.HandleController(GamepadButton.Down);
                    fullscreen.HandleController(GamepadButton.Accept);
                    await fullscreen.OperationTask;
                    var returned = Assert.IsType<LibraryRow>(games.SelectedItem);
                    Assert.Equal("Game 08", returned.Name);
                    Assert.Equal(1UL, returned.PlayCount);
                    Assert.Same(games, fullscreen.FocusManager!.GetFocusedElement());

                    fullscreen.FindControl<Button>("SearchButton")!.Focus();
                    fullscreen.HandleController(GamepadButton.Accept);
                    Assert.True(fullscreen.FindControl<Border>("SearchPanel")!.IsVisible);
                    fullscreen.HandleController(GamepadButton.Right);
                    fullscreen.HandleController(GamepadButton.Accept);
                    Assert.Equal("b", fullscreen.SearchTextEntry.Input!.Text);
                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(fullscreen.FindControl<Border>("SearchPanel")!.IsVisible);

                    // Open the sheet from Search and select Installed with the controller.
                    fullscreen.HandleController(GamepadButton.Right);
                    Assert.Same(filter, fullscreen.FocusManager!.GetFocusedElement());
                    fullscreen.HandleController(GamepadButton.Accept);
                    fullscreen.HandleController(GamepadButton.Down);
                    fullscreen.HandleController(GamepadButton.Accept);
                    await fullscreen.OperationTask;
                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.Equal("Filter: Installed", filter.Content);
                    Assert.Equal(["Game 04", "Game 08"], games.Items.Cast<LibraryRow>().Select(row => row.Name));
                    fullscreen.KeyPress(Key.Home, RawInputModifiers.None, PhysicalKey.Home, "");
                    fullscreen.FindControl<Button>("DetailsButton")!.Focus();
                    fullscreen.HandleController(GamepadButton.Accept);
                    await fullscreen.OperationTask;
                    Assert.Contains("Game 04", fullscreen.FindControl<TextBlock>("DetailsText")!.Text);
                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(fullscreen.FindControl<ScrollViewer>("DetailsPanel")!.IsVisible);

                    fullscreen.FindControl<Button>("SearchButton")!.Focus();
                    fullscreen.HandleController(GamepadButton.Accept);
                    for (var step = 0; step < 4; step++)
                    {
                        fullscreen.HandleController(GamepadButton.Down);
                    }
                    // The keyboard footer ends in Cancel. Move left to Apply after entering a query.
                    var search = fullscreen.SearchTextEntry.Input!;
                    search.Text = "08";
                    fullscreen.HandleController(GamepadButton.Left);
                    fullscreen.HandleController(GamepadButton.Accept);
                    await fullscreen.OperationTask;
                    Assert.Equal("Game 08", Assert.IsType<LibraryRow>(Assert.Single(games.Items)).Name);

                    fullscreen.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "");
                    Assert.False(fullscreen.IsVisible);
                    Assert.Equal(2, desktopGames.SelectedIndex);
                    Assert.Equal("Game 02", model.Selected!.Name);
                }
                finally
                {
                    foreach (var window in owner.OwnedWindows.ToArray())
                    {
                        window.Close();
                    }
                    owner.Close();
                    model.Dispose();
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Luna_link_saved_in_desktop_opens_in_Chrome_from_desktop_and_controller()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-luna-");
        try
        {
            var path = Path.Combine(directory.FullName, "library.sqlite");
            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                var opener = new Opener();
                var browserRequests = new List<LaunchRequest>();
                var luna = new LunaPlayRequest(name => name == "google-chrome" ? "/opt/Google Chrome/chrome" : null,
                    browserRequests.Add);
                var model = new LibraryViewModel(path);
                var view = new LibraryGridView(new SteamPlayRequest(opener), fullscreenPreview: true,
                    new LibrarySteamSyncRunner(), null, null, lunaPlay: luna);
                var owner = new Window { Width = 1250, Height = 720, Content = view };
                try
                {
                    await model.LoadAsync(token);
                    owner.Show();
                    view.Apply(model);
                    owner.UpdateLayout();
                    var listButton = view.FindControl<Button>("ListViewButton")!;
                    var addButton = view.FindControl<Button>("AddGameButton")!;
                    var listBounds = new Rect(listButton.TranslatePoint(default, view)!.Value, listButton.Bounds.Size);
                    var addBounds = new Rect(addButton.TranslatePoint(default, view)!.Value, addButton.Bounds.Size);
                    Assert.False(listBounds.Intersects(addBounds));
                    view.LunaEditorDialogRunner = (dialog, parent) =>
                    {
                        dialog.Opened += (_, _) =>
                        {
                            Assert.Equal("Fortnite", dialog.FindControl<TextBox>("GameNameBox")!.Text);
                            var url = dialog.FindControl<TextBox>("GameUrlBox")!;
                            Assert.Equal(LunaPlayRequest.FortniteUrl, url.Text);
                            url.Text = "https://luna.amazon.com.example.org/game/fortnite";
                            Click(dialog.FindControl<Button>("SaveButton")!);
                            Assert.True(dialog.FindControl<TextBlock>("ValidationErrorText")!.IsVisible);
                            url.Text = LunaPlayRequest.FortniteUrl;
                            Click(dialog.FindControl<Button>("SaveButton")!);
                        };
                        return dialog.ShowDialog<LunaGameInput?>(parent);
                    };
                    Click(view.FindControl<Button>("AddLunaGameButton")!);
                    await view.EditorTask;

                    var selected = Assert.IsType<LibraryRow>(model.Selected);
                    Assert.Equal("Amazon Luna", selected.SourceDisplay);
                    Assert.True(selected.CanPlay);
                    Assert.False(selected.IsInstalled);
                    Assert.False(view.FindControl<Button>("GameTitleButton")!.IsVisible);
                    Assert.Equal("Amazon Luna (Google Chrome)", selected.LaunchTargetDisplay);
                    Click(view.FindControl<Button>("PlayButton")!);
                    await view.PlayTask;
                    Assert.Equal([LunaPlayRequest.FortniteUrl], Assert.Single(browserRequests).Arguments);
                    Assert.Equal("/opt/Google Chrome/chrome", browserRequests[0].Executable);
                    Assert.Contains("Requested Chrome", view.FindControl<TextBlock>("PlayStatus")!.Text);

                    const string festivalUrl = "https://luna.amazon.com/game/fortnite-festival/B0CLKBMYPV";
                    view.LunaEditorDialogRunner = (dialog, parent) =>
                    {
                        dialog.Opened += (_, _) =>
                        {
                            dialog.FindControl<TextBox>("GameNameBox")!.Text = "Fortnite Festival";
                            dialog.FindControl<TextBox>("GameUrlBox")!.Text = festivalUrl;
                            Click(dialog.FindControl<Button>("SaveButton")!);
                        };
                        return dialog.ShowDialog<LunaGameInput?>(parent);
                    };
                    Click(view.FindControl<Button>("ConfigureLaunchButton")!);
                    await view.EditorTask;

                    Click(view.FindControl<Button>("FullscreenButton")!);
                    var fullscreen = Assert.IsType<FullscreenLibraryWindow>(Assert.Single(owner.OwnedWindows));
                    try
                    {
                        await fullscreen.OperationTask;
                        var games = fullscreen.FindControl<ListBox>("GameList")!;
                        var filter = fullscreen.FindControl<Button>("FilterButton")!;
                        Assert.Equal("Filter: Installed", filter.Content);
                        Assert.Empty(games.Items);
                        await ChooseQuickFilterAsync(fullscreen, LibraryFilterMode.All);
                        Assert.Equal("Filter: All", filter.Content);
                        fullscreen.HandleController(GamepadButton.Accept);
                        await fullscreen.OperationTask;
                        var returned = Assert.IsType<LibraryRow>(games.SelectedItem);
                        Assert.Equal(selected.Id, returned.Id);
                        Assert.Equal("Fortnite Festival", returned.Name);
                        Assert.Equal(2, browserRequests.Count);
                        Assert.Equal([festivalUrl], browserRequests[1].Arguments);
                        Assert.Same(fullscreen.FindControl<ListBox>("GameList"), fullscreen.FocusManager!.GetFocusedElement());
                    }
                    finally
                    {
                        fullscreen.Close();
                    }

                    var stored = (await model.GetStoredGameAsync(selected.Id, token))!.Value;
                    Assert.Equal("/game/fortnite-festival/B0CLKBMYPV", stored.GameId);
                    Assert.Equal(GameActionType.URL, Assert.Single(stored.GameActions!).Type);
                    Assert.Equal(0UL, stored.PlayCount);
                    Assert.Equal(0UL, stored.Playtime);
                    Assert.Empty(opener.Requests);
                }
                finally
                {
                    owner.Close();
                    model.Dispose();
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("http://luna.amazon.com/game/fortnite")]
    [InlineData("https://luna.amazon.com:444/game/fortnite")]
    [InlineData("https://user@luna.amazon.com/game/fortnite")]
    [InlineData("https://luna.amazon.com/account")]
    [InlineData("https://luna.amazon.com/game/../account")]
    [InlineData("https://luna.amazon.com/game/")]
    [InlineData("https://luna.amazon.com/game//")]
    [InlineData("https://luna.amazon.com/game/%2F")]
    [InlineData("https://luna.amazon.com/game/%00")]
    public async Task Invalid_Luna_link_is_rejected_before_browser_lookup(string url)
    {
        var luna = new LunaPlayRequest(_ => throw new InvalidOperationException("Chrome lookup for invalid link"));
        var status = await luna.SendAsync(url, "Fortnite", TestContext.Current.CancellationToken);
        Assert.False(status.Requested);
        Assert.Equal(LunaPlayRequest.InvalidUrlMessage, status.Status);
    }

    [Fact]
    public async Task Luna_reports_missing_Chrome_and_honors_cancellation()
    {
        var luna = new LunaPlayRequest(_ => null);
        var status = await luna.SendAsync(LunaPlayRequest.FortniteUrl, "Fortnite", TestContext.Current.CancellationToken);
        Assert.False(status.Requested);
        Assert.Contains("Chrome was not found", status.Status);
        Assert.Throws<OperationCanceledException>(() =>
        {
            _ = luna.SendAsync(LunaPlayRequest.FortniteUrl, "Fortnite", new CancellationToken(canceled: true));
        });
    }

    [Fact]
    public async Task Luna_reports_when_Chrome_cannot_start()
    {
        var directory = Directory.CreateTempSubdirectory("playnite-luna-chrome-");
        try
        {
            var executable = Path.Combine(directory.FullName, "chrome");
            await File.WriteAllTextAsync(executable, string.Empty, TestContext.Current.CancellationToken);
            var luna = new LunaPlayRequest(configuredExecutable: executable);
            var result = await luna.SendAsync(LunaPlayRequest.FortniteUrl, "Fortnite", TestContext.Current.CancellationToken);
            Assert.False(result.Requested);
            Assert.Contains("Could not open Google Chrome", result.Status);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Fullscreen_plugin_library_change_refreshes_desktop_and_preserves_its_selection()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-fullscreen-refresh-");
        try
        {
            var path = Path.Combine(directory.FullName, "library.sqlite");
            var database = await LibraryDatabase.OpenAsync(path, token);
            var removed = new Game(Guid.NewGuid(), "remove", "A Remove") { IsInstalled = true };
            var kept = new Game(Guid.NewGuid(), "keep", "C Keep") { IsInstalled = true };
            await database.WriteAsync(async session =>
            {
                await session.Games.AddAsync(new StoredGame(removed));
                await session.Games.AddAsync(new StoredGame(new Game(Guid.NewGuid(), "other", "B Other") { IsInstalled = true }));
                await session.Games.AddAsync(new StoredGame(kept));
                return true;
            }, token);

            using var host = new PluginHost(PluginSurface.Desktop | PluginSurface.Fullscreen);
            Assert.True(host.RegisterBuiltIn(new RemoveGamePlugin(database)));
            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                var model = new LibraryViewModel(path, host, ownsPlugins: false);
                var desktop = new LibraryGridView(new SteamPlayRequest(new Opener()), fullscreenPreview: true);
                var owner = new Window { Width = 1280, Height = 720, Content = desktop };
                try
                {
                    await model.LoadAsync(token);
                    owner.Show();
                    desktop.Apply(model);
                    desktop.FindControl<ListBox>("GameList")!.SelectedIndex = 2;
                    await desktop.SelectionTask;
                    Assert.Equal(kept.Id, model.Selected?.Id);
                    Click(desktop.FindControl<Button>("FullscreenButton")!);
                    var fullscreen = Assert.IsType<FullscreenLibraryWindow>(Assert.Single(owner.OwnedWindows));
                    await fullscreen.OperationTask;
                    fullscreen.HandleController(GamepadButton.Up);
                    fullscreen.HandleController(GamepadButton.Left);
                    fullscreen.HandleController(GamepadButton.Accept);
                    await fullscreen.OperationTask;
                    fullscreen.HandleController(GamepadButton.Right);
                    fullscreen.HandleController(GamepadButton.Accept);
                    await fullscreen.OperationTask;

                    var games = fullscreen.FindControl<ListBox>("GameList")!;
                    Assert.False(fullscreen.FindControl<ScrollViewer>("DetailsPanel")!.IsVisible);
                    Assert.Same(games, fullscreen.FocusManager!.GetFocusedElement());
                    Assert.Equal("B Other", Assert.IsType<LibraryRow>(games.SelectedItem).Name);
                    fullscreen.Close();
                    await desktop.FullscreenTask;

                    Assert.Equal(["B Other", "C Keep"], model.Rows.Select(row => row.Name));
                    Assert.Equal(kept.Id, model.Selected?.Id);
                }
                finally
                {
                    foreach (var window in owner.OwnedWindows.ToArray())
                    {
                        window.Close();
                    }
                    await desktop.FullscreenTask;
                    owner.Close();
                    model.Dispose();
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Controller_syncs_Steam_from_library_actions_and_keeps_the_filtered_grid_selection()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-fullscreen-steam-sync-");
        try
        {
            var steam = Path.Combine(directory.FullName, "steam");
            var steamApps = Path.Combine(steam, "steamapps");
            Directory.CreateDirectory(Path.Combine(steamApps, "common", "Half-Life 2"));
            await File.WriteAllTextAsync(Path.Combine(steamApps, "libraryfolders.vdf"),
                $$""" "libraryfolders" { "0" { "path" "{{steam}}" "apps" { "220" "123456789" } } } """, token);
            File.Copy(Path.Combine(RepositoryRoot(), "tests", "fixtures", "steam", "basic", "steamapps", "appmanifest_220.acf"),
                Path.Combine(steamApps, "appmanifest_220.acf"));

            var path = Path.Combine(directory.FullName, "library.sqlite");
            var database = await LibraryDatabase.OpenAsync(path, token);
            var selected = new Game(Guid.NewGuid(), "selected", "Selected game") { IsInstalled = true };
            await database.WriteAsync(async session =>
            {
                await session.Games.AddAsync(new StoredGame(selected));
                await session.Games.AddAsync(new StoredGame(new Game(Guid.NewGuid(), "offline", "Offline game")));
                return true;
            }, token);

            var releaseSync = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var host = new PluginHost(PluginSurface.Fullscreen);
            Assert.True(host.RegisterBuiltIn(new SteamPlugin(onSyncCompleted: (_, _) => releaseSync.Task)));
            Assert.True(host.RegisterBuiltIn(new HeroicPlugin()));
            Assert.True(host.RegisterBuiltIn(new ProtonDbPlugin()));
            host.SettingsStore.Set(SteamPlugin.PluginId, "steamRootOverride", steam);

            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                var owner = new Window { Width = 1280, Height = 720 };
                var notifications = new NotificationsApi(new FullscreenNotificationHost(osHost: null));
                var fullscreen = new FullscreenLibraryWindow(
                    new LibraryViewModel(path, host, ownsPlugins: false), new SteamPlayRequest(new Opener()),
                    notifications: notifications);
                owner.Show();
                var closed = fullscreen.RunAsync(owner);
                try
                {
                    await fullscreen.OperationTask;
                    var games = fullscreen.FindControl<ListBox>("GameList")!;
                    var filter = fullscreen.FindControl<Button>("FilterButton")!;
                    Assert.Equal("Filter: Installed", filter.Content);
                    Assert.Equal(selected.Id, Assert.IsType<LibraryRow>(Assert.Single(games.Items)).Id);

                    fullscreen.HandleController(GamepadButton.Up);
                    for (var step = 0; step < 4; step++)
                    {
                        fullscreen.HandleController(GamepadButton.Left);
                    }
                    fullscreen.HandleController(GamepadButton.Accept);

                    var menu = fullscreen.FindControl<Border>("LibraryActionsMenu")!;
                    Assert.True(menu.IsVisible);
                    var actions = fullscreen.FindControl<StackPanel>("LibraryPluginActions")!.Children.OfType<Button>().ToArray();
                    Assert.Equal([ProtonDbPlugin.ClearCacheCommandId, HeroicPlugin.SyncCommandId, SteamPlugin.SyncCommandId],
                        actions.Select(button => Assert.IsType<string>(button.Tag)));
                    Assert.Same(actions[0], fullscreen.FocusManager!.GetFocusedElement());
                    fullscreen.HandleController(GamepadButton.Down);
                    fullscreen.HandleController(GamepadButton.Down);
                    Assert.Same(actions[2], fullscreen.FocusManager.GetFocusedElement());
                    fullscreen.HandleController(GamepadButton.Accept);

                    var status = fullscreen.FindControl<TextBlock>("StatusText")!;
                    Assert.False(menu.IsVisible);
                    Assert.Equal("Running Sync Steam Library…", status.Text);
                    var libraryActions = fullscreen.FindControl<Button>("LibraryActionsButton")!;
                    Assert.False(libraryActions.IsEnabled);
                    releaseSync.SetResult();
                    await fullscreen.OperationTask;
                    Assert.Contains("Steam sync complete: 1 added", status.Text);
                    var summary = Assert.Single(notifications.Messages);
                    Assert.Equal(NotificationType.Info, summary.Type);
                    Assert.Equal(status.Text, summary.Text);
                    Assert.Equal(["Half-Life 2", "Selected game"], games.Items.Cast<LibraryRow>().Select(row => row.Name));
                    Assert.Equal(selected.Id, Assert.IsType<LibraryRow>(games.SelectedItem).Id);
                    Assert.Equal("Filter: Installed", filter.Content);
                    Assert.Same(games, fullscreen.FocusManager.GetFocusedElement());

                    Click(libraryActions);
                    Assert.True(menu.IsVisible);
                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(menu.IsVisible);
                    Assert.Same(games, fullscreen.FocusManager.GetFocusedElement());
                }
                finally
                {
                    releaseSync.TrySetResult();
                    fullscreen.Close();
                    await closed;
                    owner.Close();
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(ThemePackDefaults.DefaultFullscreenThemeId)]
    [InlineData(FullscreenTheme.Ps5ishId)]
    [InlineData(FullscreenTheme.CompactId)]
    public async Task Steam_update_state_appears_in_hero_and_details_for_every_theme_without_network(string themeId)
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-fullscreen-steam-updates-");
        try
        {
            var steam = Path.Combine(directory.FullName, "steam");
            var steamApps = Path.Combine(steam, "steamapps");
            Directory.CreateDirectory(Path.Combine(steamApps, "common", "Half-Life 2"));
            Directory.CreateDirectory(Path.Combine(steamApps, "common", "dota 2 beta"));
            File.Copy(Path.Combine(RepositoryRoot(), "tests", "fixtures", "steam", "basic", "steamapps",
                "appmanifest_220.acf"), Path.Combine(steamApps, "appmanifest_220.acf"));
            var pending = File.ReadAllText(Path.Combine(RepositoryRoot(), "tests", "fixtures", "steam", "basic",
                    "steamapps", "appmanifest_570.acf"))
                .Replace("\"StateFlags\"\t\t\"4\"", "\"StateFlags\"\t\t\"6\"", StringComparison.Ordinal);
            await File.WriteAllTextAsync(Path.Combine(steamApps, "appmanifest_570.acf"), pending, token);
            await File.WriteAllTextAsync(Path.Combine(steamApps, "libraryfolders.vdf"),
                $$"""
                "libraryfolders"
                {
                    "0"
                    {
                        "path"    "{{steam}}"
                        "apps"
                        {
                            "220"    "123456"
                            "570"    "654321"
                        }
                    }
                }
                """, token);

            var path = Path.Combine(directory.FullName, "library.sqlite");
            var database = await LibraryDatabase.OpenAsync(path, token);
            await database.WriteAsync(async session =>
            {
                await session.Games.AddAsync(new StoredGame(new Game(Guid.NewGuid(), "400", "Unsynced Steam game")
                {
                    PluginId = StoreCatalog.SteamPluginId,
                    IsInstalled = true,
                }));
                return 0;
            }, token);

            var handler = new ProtonDbHandler();
            using var client = new HttpClient(handler);
            using var host = new PluginHost(PluginSurface.Desktop | PluginSurface.Fullscreen);
            Assert.True(host.RegisterBuiltIn(new SteamPlugin()));
            Assert.True(host.RegisterBuiltIn(new ProtonDbPlugin(client)));
            host.SettingsStore.Set(SteamPlugin.PluginId, "steamRootOverride", steam);
            Assert.True(host.SetActiveFullscreenThemeId(themeId));

            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                // Before any sync the local evidence is absent: every Steam row is honestly unknown.
                var before = new LibraryViewModel(path, host, ownsPlugins: false);
                var owner = new Window { Width = 1280, Height = 720 };
                var fullscreen = new FullscreenLibraryWindow(before, new SteamPlayRequest(new Opener()));
                owner.Show();
                var closed = fullscreen.RunAsync(owner);
                try
                {
                    await fullscreen.OperationTask;
                    var games = fullscreen.FindControl<ListBox>("GameList")!;
                    var details = fullscreen.FindControl<ScrollViewer>("DetailsPanel")!;
                    SelectGame(before, games, "Unsynced Steam game");
                    await AssertSteamUpdateAsync(fullscreen, details, themeId, "Unknown");
                }
                finally
                {
                    fullscreen.Close();
                    await closed;
                    owner.Close();
                }

                var result = await host.RunSyncAsync(SteamPlugin.PluginId, path, token);
                Assert.True(result.Succeeded, result.Summary);

                var after = new LibraryViewModel(path, host, ownsPlugins: false);
                var syncedOwner = new Window { Width = 1280, Height = 720 };
                var synced = new FullscreenLibraryWindow(after, new SteamPlayRequest(new Opener()));
                syncedOwner.Show();
                var syncedClosed = synced.RunAsync(syncedOwner);
                try
                {
                    await synced.OperationTask;
                    var games = synced.FindControl<ListBox>("GameList")!;
                    var details = synced.FindControl<ScrollViewer>("DetailsPanel")!;

                    SelectGame(after, games, "Dota 2");
                    await AssertSteamUpdateAsync(synced, details, themeId, "Update pending");
                    Assert.True(games.SelectedItem is LibraryRow { IsInstalled: true },
                        "A pending update is still an installed, playable game.");

                    SelectGame(after, games, "Half-Life 2");
                    await AssertSteamUpdateAsync(synced, details, themeId, "Up to date");
                    Assert.Equal(0, handler.RequestCount);
                }
                finally
                {
                    synced.Close();
                    await syncedClosed;
                    syncedOwner.Close();
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static async Task AssertSteamUpdateAsync(
        FullscreenLibraryWindow fullscreen,
        ScrollViewer details,
        string themeId,
        string expected)
    {
        if (themeId != ThemePackDefaults.DefaultFullscreenThemeId)
        {
            var subtitle = fullscreen.FindControl<TextBlock>("ShowcaseSubtitle")!;
            Assert.Contains(expected, subtitle.Text, StringComparison.Ordinal);
        }

        Click(fullscreen.FindControl<Button>("DetailsButton")!);
        await fullscreen.OperationTask;
        fullscreen.UpdateLayout();
        Assert.True(details.IsVisible);

        if (themeId == ThemePackDefaults.DefaultFullscreenThemeId)
        {
            Assert.Contains(expected, fullscreen.FindControl<TextBlock>("DetailsText")!.Text, StringComparison.Ordinal);
        }
        else
        {
            details.UpdateLayout();
            var name = themeId == FullscreenTheme.CompactId ? "CompactDetailsUpdate" : "ShowcaseDetailsUpdate";
            var update = Assert.Single(details.GetVisualDescendants().OfType<TextBlock>(), text => text.Name == name);
            Assert.True(update.IsVisible);
            Assert.Contains(expected, update.Text, StringComparison.Ordinal);
            Assert.Contains($"Steam update status: {expected}", AutomationProperties.GetName(update), StringComparison.Ordinal);
        }

        fullscreen.HandleController(GamepadButton.Back);
        Assert.False(details.IsVisible);
    }

    [Fact]
    public async Task Ps5ish_switches_to_an_artwork_carousel_and_restores_the_saved_fullscreen_theme()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-ps5ish-");
        try
        {
            var artFixture = Path.Combine(RepositoryRoot(), "tests", "fixtures", "v10-assets", "files",
                "10000000-0000-0000-0000-000000000001");
            File.Copy(Path.Combine(artFixture, "discord.png"), Path.Combine(directory.FullName, "hero.png"));
            File.Copy(Path.Combine(artFixture, "reddit.png"), Path.Combine(directory.FullName, "cover.png"));
            var path = Path.Combine(directory.FullName, "library.sqlite");
            var database = await LibraryDatabase.OpenAsync(path, token);
            var featured = new Game(Guid.NewGuid(), "220", "B Featured")
            {
                PluginId = StoreCatalog.SteamPluginId,
                IsInstalled = true,
                CoverImage = "cover.png",
                BackgroundImage = "hero.png",
            };
            await database.WriteAsync(async session =>
            {
                for (var index = 0; index < 12; index++)
                {
                    await session.Games.AddAsync(new StoredGame(new Game(Guid.NewGuid(), $"other-{index}", $"0 Game {index:D2}") { IsInstalled = true }));
                }
                await session.Games.AddAsync(new StoredGame(new Game(Guid.NewGuid(), "local", "A No artwork") { IsInstalled = true }));
                await session.Games.AddAsync(new StoredGame(featured));
                return true;
            }, token);

            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                var opener = new Opener();
                var owner = new Window { Width = 1280, Height = 720 };
                owner.Show();
                try
                {
                    using (var host = DesktopPluginHostFactory.CreateForLibrary(path))
                    {
                        Assert.True(host.SetActiveThemeId(ThemePackDefaults.LightThemeId));
                        var fullscreen = new FullscreenLibraryWindow(
                            new LibraryViewModel(path, host, ownsPlugins: false), new SteamPlayRequest(opener));
                        var closed = fullscreen.RunAsync(owner);
                        try
                        {
                            await fullscreen.OperationTask;
                            var games = fullscreen.FindControl<ListBox>("GameList")!;
                            var theme = fullscreen.FindControl<Button>("ThemeButton")!;
                            Assert.Equal("Theme: Grid", theme.Content);
                            games.SelectedIndex = games.ItemCount - 1;
                            Assert.Equal(featured.Id, Assert.IsType<LibraryRow>(games.SelectedItem).Id);
                            Click(theme);

                            Assert.Equal("Theme: PS5ish", theme.Content);
                            Assert.Equal(featured.Id, Assert.IsType<LibraryRow>(games.SelectedItem).Id);
                            Assert.Same(games, fullscreen.FocusManager!.GetFocusedElement());
                            Assert.Equal(FullscreenTheme.Ps5ishId, host.GetActiveFullscreenThemeId());
                            Assert.Equal(ThemePackDefaults.LightThemeId, host.GetActiveThemeId());
                            fullscreen.UpdateLayout();
                            Assert.Contains(games.GetVisualDescendants().OfType<VirtualizingStackPanel>(),
                                panel => panel.Orientation == Avalonia.Layout.Orientation.Horizontal);
                            await fullscreen.BackdropTask;
                            var backdrop = fullscreen.FindControl<Image>("ShowcaseBackgroundImage")!;
                            Assert.IsType<Bitmap>(backdrop.Source);
                            Assert.Equal("B Featured", fullscreen.FindControl<TextBlock>("ShowcaseTitle")!.Text);
                            var tile = Assert.Single(games.GetVisualDescendants().OfType<ListBoxItem>(), item => item.IsSelected);
                            var cover = Assert.Single(tile.GetVisualDescendants().OfType<Image>());
                            await WaitForArtworkAsync(cover, token);
                            Assert.IsType<Bitmap>(cover.Source);
                            var fallback = Assert.Single(tile.GetVisualDescendants().OfType<TextBlock>(),
                                title => title.Name == "CarouselFallbackTitle");
                            Assert.False(fallback.IsVisible);

                            fullscreen.KeyPress(Key.Left, RawInputModifiers.None, PhysicalKey.ArrowLeft, "");
                            await fullscreen.BackdropTask;
                            Assert.Null(backdrop.Source);
                            Assert.Equal("A No artwork", fullscreen.FindControl<TextBlock>("ShowcaseTitle")!.Text);
                            fullscreen.UpdateLayout();
                            var unillustrated = Assert.Single(games.GetVisualDescendants().OfType<ListBoxItem>(), item => item.IsSelected);
                            var unillustratedTitle = Assert.Single(unillustrated.GetVisualDescendants().OfType<TextBlock>(),
                                title => title.Name == "CarouselFallbackTitle");
                            Assert.True(unillustratedTitle.IsVisible);
                            fullscreen.HandleController(GamepadButton.Right);
                            fullscreen.HandleController(GamepadButton.Accept);
                            await fullscreen.OperationTask;
                            Assert.Equal(["steam://rungameid/220"], Assert.Single(opener.Requests).Arguments);

                            Click(theme);
                            Assert.Equal("Theme: Compact", theme.Content);
                            fullscreen.UpdateLayout();
                            Assert.Contains(games.GetVisualDescendants().OfType<VirtualizingStackPanel>(),
                                panel => panel.Orientation == Avalonia.Layout.Orientation.Vertical);
                            Assert.Contains("compact-list", games.Classes);
                            Click(theme);
                            Assert.Equal("Theme: Grid", theme.Content);
                            Assert.Null(backdrop.Source);
                            Click(theme);
                            await fullscreen.BackdropTask;
                            Assert.IsType<Bitmap>(backdrop.Source);
                            Assert.Equal(featured.Id, Assert.IsType<LibraryRow>(games.SelectedItem).Id);
                        }
                        finally
                        {
                            fullscreen.Close();
                            await closed;
                        }
                    }

                    using var restartedHost = DesktopPluginHostFactory.CreateForLibrary(path);
                    var reopened = new FullscreenLibraryWindow(
                        new LibraryViewModel(path, restartedHost, ownsPlugins: false), new SteamPlayRequest(opener));
                    var reopenedClosed = reopened.RunAsync(owner);
                    try
                    {
                        await reopened.OperationTask;
                        var theme = reopened.FindControl<Button>("ThemeButton")!;
                        Assert.Equal("Theme: PS5ish", theme.Content);
                        Click(theme);
                        Assert.Equal("Theme: Compact", theme.Content);
                        Click(theme);
                        Assert.Equal("Theme: Grid", theme.Content);
                        Assert.Null(restartedHost.GetActiveFullscreenThemeId());
                        Assert.Equal(ThemePackDefaults.LightThemeId, restartedHost.GetActiveThemeId());
                    }
                    finally
                    {
                        reopened.Close();
                        await reopenedClosed;
                    }
                }
                finally
                {
                    owner.Close();
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Ps5ish_opens_dedicated_game_details_over_artwork_with_Play_plugin_commands_and_controller_focus()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-ps5ish-details-");
        try
        {
            var artFixture = Path.Combine(RepositoryRoot(), "tests", "fixtures", "v10-assets", "files",
                "10000000-0000-0000-0000-000000000001");
            File.Copy(Path.Combine(artFixture, "discord.png"), Path.Combine(directory.FullName, "hero.png"));
            File.Copy(Path.Combine(artFixture, "reddit.png"), Path.Combine(directory.FullName, "cover.png"));
            var path = Path.Combine(directory.FullName, "library.sqlite");
            var database = await LibraryDatabase.OpenAsync(path, token);
            var steamGame = new Game(Guid.NewGuid(), "220", "Half-Life 2")
            {
                PluginId = StoreCatalog.SteamPluginId,
                IsInstalled = true,
                ReleaseDate = new ReleaseDate(2004, 11, 16),
                Playtime = 7200,
                LastActivity = new DateTime(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc),
                Description = "Gordon Freeman returns.",
                CoverImage = "cover.png",
                BackgroundImage = "hero.png",
            };
            var localGame = new Game(Guid.NewGuid(), "local", "Unplayable Local") { IsInstalled = true };
            await database.WriteAsync(async session =>
            {
                await session.Games.AddAsync(new StoredGame(steamGame));
                await session.Games.AddAsync(new StoredGame(localGame));
                return true;
            }, token);

            var handler = new ProtonDbHandler();
            using var client = new HttpClient(handler);
            using var host = new PluginHost(PluginSurface.Desktop | PluginSurface.Fullscreen);
            Assert.True(host.RegisterBuiltIn(new SteamPlugin()));
            Assert.True(host.RegisterBuiltIn(new ProtonDbPlugin(client)));
            host.SettingsStore.Set(ProtonDbPlugin.PluginId, ProtonDbPlugin.OnlineLookupSettingKey, "true");
            Assert.True(host.SetActiveFullscreenThemeId(FullscreenTheme.Ps5ishId));

            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                var opener = new Opener();
                var owner = new Window { Width = 1280, Height = 720 };
                var fullscreen = new FullscreenLibraryWindow(
                    new LibraryViewModel(path, host, ownsPlugins: false), new SteamPlayRequest(opener));
                owner.Show();
                var closed = fullscreen.RunAsync(owner);
                try
                {
                    await fullscreen.OperationTask;
                    await fullscreen.BackdropTask;

                    var games = fullscreen.FindControl<ListBox>("GameList")!;
                    var details = fullscreen.FindControl<ScrollViewer>("DetailsPanel")!;
                    var detailsText = fullscreen.FindControl<TextBlock>("DetailsText")!;
                    var detailsPlay = fullscreen.FindControl<Button>("DetailsPlayButton")!;
                    var detailsBack = fullscreen.FindControl<Button>("DetailsBackButton")!;
                    var detailsStatus = fullscreen.FindControl<TextBlock>("DetailsStatusText")!;
                    var detailsDescription = fullscreen.FindControl<TextBlock>("DetailsDescription")!;
                    var actions = fullscreen.FindControl<WrapPanel>("DetailsPluginActions")!;
                    var badges = fullscreen.FindControl<WrapPanel>("DetailsPluginBadges")!;
                    var sections = fullscreen.FindControl<StackPanel>("DetailsPluginSections")!;
                    var backdrop = fullscreen.FindControl<Image>("ShowcaseBackgroundImage")!;
                    var backdropContainer = fullscreen.FindControl<Grid>("ShowcaseBackdrop")!;
                    var themeButton = fullscreen.FindControl<Button>("ThemeButton")!;

                    Assert.Equal(steamGame.Id, Assert.IsType<LibraryRow>(games.SelectedItem).Id);
                    Assert.True(games.IsEffectivelyVisible);

                    fullscreen.HandleController(GamepadButton.Up);
                    fullscreen.HandleController(GamepadButton.Left);
                    fullscreen.HandleController(GamepadButton.Accept);
                    await fullscreen.OperationTask;

                    Assert.True(details.IsVisible);
                    Assert.Contains("immersive-details", fullscreen.Classes);
                    Assert.Contains("immersive", details.Classes);
                    Assert.False(games.IsEffectivelyVisible);
                    Assert.False(themeButton.IsEffectivelyVisible);
                    Assert.True(backdropContainer.IsVisible);
                    Assert.IsType<Bitmap>(backdrop.Source);

                    fullscreen.UpdateLayout();
                    var title = Assert.Single(details.GetVisualDescendants().OfType<TextBlock>(), tb => tb.Name == "ShowcaseDetailsTitle");
                    var releaseYear = Assert.Single(details.GetVisualDescendants().OfType<TextBlock>(), tb => tb.Name == "ShowcaseDetailsReleaseYear");
                    var playtime = Assert.Single(details.GetVisualDescendants().OfType<TextBlock>(), tb => tb.Name == "ShowcaseDetailsPlaytime");
                    var lastPlayed = Assert.Single(details.GetVisualDescendants().OfType<TextBlock>(), tb => tb.Name == "ShowcaseDetailsLastPlayed");
                    Assert.Equal("Half-Life 2", title.Text);
                    Assert.Equal("2004", releaseYear.Text);
                    Assert.Equal("2h", playtime.Text);
                    Assert.Equal("2026-11-20", lastPlayed.Text);

                    Assert.False(detailsText.IsVisible);
                    Assert.True(detailsPlay.IsVisible);
                    Assert.True(detailsPlay.IsEnabled);
                    Assert.True(detailsBack.IsVisible);
                    Assert.Same(detailsPlay, fullscreen.FocusManager!.GetFocusedElement());
                    Assert.True(detailsDescription.IsVisible);
                    Assert.Equal("Gordon Freeman returns.", detailsDescription.Text);
                    Assert.Equal("ProtonDB: Gold", Assert.IsType<TextBlock>(Assert.IsType<Button>(Assert.Single(badges.Children)).Content).Text);
                    Assert.Contains(sections.GetLogicalDescendants().OfType<TextBlock>(), text => text.Text == "Tier: Gold");

                    // Controller Accept on DetailsPlayButton launches Steam and keeps focus in dedicated details.
                    fullscreen.HandleController(GamepadButton.Accept);
                    await fullscreen.OperationTask;
                    Assert.Equal(["steam://rungameid/220"], Assert.Single(opener.Requests).Arguments);
                    Assert.True(detailsStatus.IsVisible);
                    Assert.Contains("Half-Life 2", detailsStatus.Text);
                    Assert.Same(detailsPlay, fullscreen.FocusManager.GetFocusedElement());

                    // Directly test plugin command navigation next: Right -> Refresh ProtonDB Rating -> Accept.
                    fullscreen.HandleController(GamepadButton.Right);
                    var refresh = Assert.IsType<Button>(Assert.Single(actions.Children));
                    Assert.Equal("Refresh ProtonDB Rating", refresh.Content);
                    Assert.Same(refresh, fullscreen.FocusManager.GetFocusedElement());
                    fullscreen.HandleController(GamepadButton.Accept);
                    await fullscreen.OperationTask;

                    Assert.Equal("ProtonDB rating refreshed: Platinum.", detailsStatus.Text);
                    Assert.True(detailsStatus.IsVisible);
                    Assert.Equal("ProtonDB: Platinum", Assert.IsType<TextBlock>(Assert.IsType<Button>(Assert.Single(badges.Children)).Content).Text);
                    Assert.Same(refresh, fullscreen.FocusManager.GetFocusedElement());

                    // Navigate past badge and section links to DetailsBackButton and activate to return to the carousel.
                    fullscreen.HandleController(GamepadButton.Right);
                    Assert.NotSame(refresh, fullscreen.FocusManager.GetFocusedElement());
                    fullscreen.HandleController(GamepadButton.Right);
                    Assert.Equal("View on ProtonDB", Assert.IsType<TextBlock>(Assert.IsType<Button>(fullscreen.FocusManager.GetFocusedElement()).Content).Text);
                    fullscreen.HandleController(GamepadButton.Right);
                    Assert.Same(detailsBack, fullscreen.FocusManager.GetFocusedElement());
                    fullscreen.HandleController(GamepadButton.Accept);

                    Assert.False(details.IsVisible);
                    Assert.DoesNotContain("immersive-details", fullscreen.Classes);
                    Assert.True(games.IsEffectivelyVisible);
                    Assert.Equal(steamGame.Id, Assert.IsType<LibraryRow>(games.SelectedItem).Id);
                    Assert.Same(games, fullscreen.FocusManager.GetFocusedElement());

                    // Unplayable game without artwork disables Play, skips focus to Back to library, and shows defaults.
                    fullscreen.HandleController(GamepadButton.Right);
                    await fullscreen.BackdropTask;
                    Assert.Equal(localGame.Id, Assert.IsType<LibraryRow>(games.SelectedItem).Id);
                    Assert.Null(backdrop.Source);

                    // Opening dedicated details while Search is open dismisses Search so Escape/controller work cleanly.
                    Click(fullscreen.FindControl<Button>("SearchButton")!);
                    Assert.True(fullscreen.FindControl<Border>("SearchPanel")!.IsVisible);
                    Click(fullscreen.FindControl<Button>("DetailsButton")!);
                    await fullscreen.OperationTask;
                    Assert.False(fullscreen.FindControl<Border>("SearchPanel")!.IsVisible);
                    Assert.True(details.IsVisible);
                    Assert.False(detailsPlay.IsEnabled);
                    Assert.True(detailsPlay.IsVisible);
                    Assert.False(detailsStatus.IsVisible);
                    Assert.Equal(string.Empty, detailsStatus.Text);
                    Assert.Same(detailsBack, fullscreen.FocusManager.GetFocusedElement());
                    fullscreen.UpdateLayout();
                    Assert.Equal("Unknown", Assert.Single(details.GetVisualDescendants().OfType<TextBlock>(), tb => tb.Name == "ShowcaseDetailsReleaseYear").Text);
                    Assert.Equal("Never played", Assert.Single(details.GetVisualDescendants().OfType<TextBlock>(), tb => tb.Name == "ShowcaseDetailsPlaytime").Text);
                    Assert.Equal("Never", Assert.Single(details.GetVisualDescendants().OfType<TextBlock>(), tb => tb.Name == "ShowcaseDetailsLastPlayed").Text);

                    // Left from DetailsBackButton when Play is disabled stays on DetailsBackButton.
                    fullscreen.HandleController(GamepadButton.Left);
                    Assert.Same(detailsBack, fullscreen.FocusManager.GetFocusedElement());

                    fullscreen.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "");
                    Assert.False(details.IsVisible);
                    Assert.True(games.IsEffectivelyVisible);
                    Assert.Same(games, fullscreen.FocusManager.GetFocusedElement());

                    // Switch back to Grid theme and verify inline details still renders cleanly.
                    Click(themeButton);
                    Assert.Equal("Theme: Compact", themeButton.Content);
                    Click(themeButton);
                    Assert.Equal("Theme: Grid", themeButton.Content);
                    fullscreen.HandleController(GamepadButton.Left);
                    Assert.Equal(steamGame.Id, Assert.IsType<LibraryRow>(games.SelectedItem).Id);
                    Click(fullscreen.FindControl<Button>("DetailsButton")!);
                    await fullscreen.OperationTask;
                    Assert.True(details.IsVisible);
                    Assert.DoesNotContain("immersive-details", fullscreen.Classes);
                    Assert.DoesNotContain("immersive", details.Classes);
                    Assert.True(games.IsEffectivelyVisible);
                    Assert.True(detailsText.IsVisible);
                    Assert.False(detailsPlay.IsVisible);
                    Assert.False(detailsBack.IsVisible);
                    Assert.Same(fullscreen.FindControl<Button>("DetailsButton"), fullscreen.FocusManager.GetFocusedElement());
                }
                finally
                {
                    fullscreen.Close();
                    await closed;
                    owner.Close();
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Ps5ish_dedicated_game_details_handles_tracked_launch_and_plugin_game_removal()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-ps5ish-tracked-");
        try
        {
            var path = Path.Combine(directory.FullName, "library.sqlite");
            var database = await LibraryDatabase.OpenAsync(path, token);
            var trackedGame = new Game(Guid.NewGuid(), "tracked", "A Tracked Game")
            {
                IsInstalled = true,
                GameActions =
                [
                    new GameAction
                    {
                        Type = GameActionType.File,
                        IsPlayAction = true,
                        Path = "/usr/bin/sleep",
                        Arguments = "1",
                    },
                ],
            };
            var keptGame = new Game(Guid.NewGuid(), "kept", "B Kept Game") { IsInstalled = true };
            await database.WriteAsync(async session =>
            {
                await session.Games.AddAsync(new StoredGame(trackedGame));
                await session.Games.AddAsync(new StoredGame(keptGame));
                return true;
            }, token);

            using var host = new PluginHost(PluginSurface.Desktop | PluginSurface.Fullscreen);
            Assert.True(host.RegisterBuiltIn(new RemoveGamePlugin(database)));
            Assert.True(host.SetActiveFullscreenThemeId(FullscreenTheme.Ps5ishId));

            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                await using var sessions = new DesktopGameSessionManager();
                var owner = new Window { Width = 1280, Height = 720 };
                var fullscreen = new FullscreenLibraryWindow(
                    new LibraryViewModel(path, host, ownsPlugins: false),
                    new SteamPlayRequest(new Opener()),
                    sessions);
                owner.Show();
                var closed = fullscreen.RunAsync(owner);
                try
                {
                    await fullscreen.OperationTask;
                    var games = fullscreen.FindControl<ListBox>("GameList")!;
                    var details = fullscreen.FindControl<ScrollViewer>("DetailsPanel")!;
                    var detailsPlay = fullscreen.FindControl<Button>("DetailsPlayButton")!;
                    var detailsStatus = fullscreen.FindControl<TextBlock>("DetailsStatusText")!;
                    var actions = fullscreen.FindControl<WrapPanel>("DetailsPluginActions")!;

                    Assert.Equal(trackedGame.Id, Assert.IsType<LibraryRow>(games.SelectedItem).Id);
                    Click(fullscreen.FindControl<Button>("DetailsButton")!);
                    await fullscreen.OperationTask;
                    Assert.True(details.IsVisible);
                    Assert.Same(detailsPlay, fullscreen.FocusManager!.GetFocusedElement());

                    // Tracked launch from dedicated details updates playtime and keeps dedicated details focused.
                    fullscreen.HandleController(GamepadButton.Accept);
                    await fullscreen.OperationTask;

                    Assert.True(details.IsVisible);
                    Assert.Contains("immersive-details", fullscreen.Classes);
                    Assert.Equal(trackedGame.Id, Assert.IsType<LibraryRow>(games.SelectedItem).Id);
                    Assert.True(detailsStatus.IsVisible);
                    Assert.False(string.IsNullOrWhiteSpace(detailsStatus.Text));
                    Assert.Same(detailsPlay, fullscreen.FocusManager.GetFocusedElement());
                    fullscreen.UpdateLayout();
                    var playtime = Assert.Single(details.GetVisualDescendants().OfType<TextBlock>(), tb => tb.Name == "ShowcaseDetailsPlaytime");
                    var lastPlayed = Assert.Single(details.GetVisualDescendants().OfType<TextBlock>(), tb => tb.Name == "ShowcaseDetailsLastPlayed");
                    Assert.NotEqual("Never played", playtime.Text);
                    Assert.NotEqual("Never", lastPlayed.Text);

                    // Removing the current game via a plugin command closes dedicated details and focuses the carousel.
                    fullscreen.HandleController(GamepadButton.Right);
                    var removeButton = Assert.IsType<Button>(Assert.Single(actions.Children));
                    Assert.Equal("Remove game", removeButton.Content);
                    Assert.Same(removeButton, fullscreen.FocusManager.GetFocusedElement());
                    fullscreen.HandleController(GamepadButton.Accept);
                    await fullscreen.OperationTask;

                    Assert.False(details.IsVisible);
                    Assert.DoesNotContain("immersive-details", fullscreen.Classes);
                    Assert.True(games.IsEffectivelyVisible);
                    Assert.Equal(keptGame.Id, Assert.IsType<LibraryRow>(games.SelectedItem).Id);
                    Assert.Same(games, fullscreen.FocusManager.GetFocusedElement());
                }
                finally
                {
                    fullscreen.Close();
                    await closed;
                    owner.Close();
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Ps5ish_scrolls_continuously_past_desktop_page_size_without_pagination()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-ps5ish-scroll-");
        try
        {
            var artFixture = Path.Combine(RepositoryRoot(), "tests", "fixtures", "v10-assets", "files",
                "10000000-0000-0000-0000-000000000001");
            File.Copy(Path.Combine(artFixture, "discord.png"), Path.Combine(directory.FullName, "hero.png"));
            File.Copy(Path.Combine(artFixture, "reddit.png"), Path.Combine(directory.FullName, "cover.png"));
            var path = Path.Combine(directory.FullName, "library.sqlite");
            var database = await LibraryDatabase.OpenAsync(path, token);

            var totalGames = 65;
            var featuredId = Guid.Empty;
            await database.WriteAsync(async session =>
            {
                for (var index = 0; index < totalGames; index++)
                {
                    var game = new Game(Guid.NewGuid(), index == 55 ? "220" : $"local-{index}", $"Game {index:D2}");
                    if (index == 55)
                    {
                        game.PluginId = StoreCatalog.SteamPluginId;
                        game.IsInstalled = true;
                        game.CoverImage = "cover.png";
                        game.BackgroundImage = "hero.png";
                        featuredId = game.Id;
                    }
                    await session.Games.AddAsync(new StoredGame(game));
                }
                return true;
            }, token);

            using var host = new PluginHost(PluginSurface.Desktop | PluginSurface.Fullscreen);
            Assert.True(host.RegisterBuiltIn(new SteamPlugin()));
            Assert.True(host.SetActiveFullscreenThemeId(FullscreenTheme.Ps5ishId));

            // Desktop model retains bounded 50-item paging while fullscreen switches to continuous scrolling.
            var desktopModel = new LibraryViewModel(path, host, ownsPlugins: false);
            try
            {
                await desktopModel.LoadAsync(token);
                Assert.Equal(LibraryViewModel.PageSize, desktopModel.Rows.Count);
                Assert.Equal(totalGames, desktopModel.TotalCount);
                Assert.True(desktopModel.CanGoNext);
            }
            finally
            {
                desktopModel.Dispose();
            }

            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                var opener = new Opener();
                var owner = new Window { Width = 1280, Height = 720 };
                var fullscreen = new FullscreenLibraryWindow(
                    new LibraryViewModel(path, host, ownsPlugins: false), new SteamPlayRequest(opener));
                owner.Show();
                var closed = fullscreen.RunAsync(owner);
                try
                {
                    await fullscreen.OperationTask;
                    var games = fullscreen.FindControl<ListBox>("GameList")!;
                    var countText = fullscreen.FindControl<TextBlock>("LibraryCountText")!;
                    var backdrop = fullscreen.FindControl<Image>("ShowcaseBackgroundImage")!;
                    var filter = fullscreen.FindControl<Button>("FilterButton")!;

                    Assert.Equal("Filter: Installed", filter.Content);
                    Assert.Equal(1, games.ItemCount);
                    Assert.Equal(featuredId, Assert.IsType<LibraryRow>(games.SelectedItem).Id);
                    Assert.Equal("1 of 1 game", countText.Text);

                    await ChooseQuickFilterAsync(fullscreen, LibraryFilterMode.All);
                    Assert.Equal("Filter: All", filter.Content);

                    Assert.Null(fullscreen.FindControl<Button>("PreviousButton"));
                    Assert.Null(fullscreen.FindControl<Button>("NextButton"));
                    Assert.Null(fullscreen.FindControl<TextBlock>("PageText"));
                    Assert.Equal(totalGames, games.ItemCount);
                    Assert.Equal(featuredId, Assert.IsType<LibraryRow>(games.SelectedItem).Id);
                    fullscreen.KeyPress(Key.Home, RawInputModifiers.None, PhysicalKey.Home, "");
                    Assert.Equal(0, games.SelectedIndex);
                    Assert.Equal("1 of 65 games", countText.Text);

                    fullscreen.UpdateLayout();
                    Assert.InRange(games.GetVisualDescendants().OfType<ListBoxItem>().Count(), 1, totalGames - 1);

                    // Jump continuously past index 50 via RB (carousel stride = 5) to Game 55.
                    for (var step = 0; step < 11; step++)
                    {
                        fullscreen.HandleController(GamepadButton.RightShoulder);
                    }
                    Assert.Equal(55, games.SelectedIndex);
                    Assert.Equal(featuredId, Assert.IsType<LibraryRow>(games.SelectedItem).Id);
                    Assert.Equal("56 of 65 games", countText.Text);
                    await fullscreen.BackdropTask;
                    Assert.IsType<Bitmap>(backdrop.Source);

                    // Arrow keys cross the old 50-item page boundary continuously without page flips.
                    for (var step = 0; step < 6; step++)
                    {
                        fullscreen.KeyPress(Key.Left, RawInputModifiers.None, PhysicalKey.ArrowLeft, "");
                    }
                    Assert.Equal(49, games.SelectedIndex);
                    Assert.Equal("Game 49", Assert.IsType<LibraryRow>(games.SelectedItem).Name);
                    fullscreen.KeyPress(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, "");
                    Assert.Equal(50, games.SelectedIndex);
                    Assert.Equal("Game 50", Assert.IsType<LibraryRow>(games.SelectedItem).Name);
                    fullscreen.KeyPress(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, "");
                    Assert.Equal(51, games.SelectedIndex);
                    Assert.Equal("Game 51", Assert.IsType<LibraryRow>(games.SelectedItem).Name);

                    // End/Home and PageDown/PageUp navigate the full continuous list.
                    fullscreen.KeyPress(Key.End, RawInputModifiers.None, PhysicalKey.End, "");
                    Assert.Equal(totalGames - 1, games.SelectedIndex);
                    Assert.Equal("65 of 65 games", countText.Text);
                    fullscreen.KeyPress(Key.Home, RawInputModifiers.None, PhysicalKey.Home, "");
                    Assert.Equal(0, games.SelectedIndex);
                    Assert.Equal("1 of 65 games", countText.Text);
                    for (var step = 0; step < 11; step++)
                    {
                        fullscreen.KeyPress(Key.PageDown, RawInputModifiers.None, PhysicalKey.PageDown, "");
                    }
                    Assert.Equal(55, games.SelectedIndex);
                    fullscreen.KeyPress(Key.PageUp, RawInputModifiers.None, PhysicalKey.PageUp, "");
                    Assert.Equal(50, games.SelectedIndex);
                    fullscreen.KeyPress(Key.PageDown, RawInputModifiers.None, PhysicalKey.PageDown, "");
                    Assert.Equal(55, games.SelectedIndex);
                    await fullscreen.BackdropTask;

                    // Open dedicated Game Details on Game 55, launch Steam, and return to the same selection.
                    Click(fullscreen.FindControl<Button>("DetailsButton")!);
                    await fullscreen.OperationTask;
                    var detailsPlay = fullscreen.FindControl<Button>("DetailsPlayButton")!;
                    Assert.Same(detailsPlay, fullscreen.FocusManager!.GetFocusedElement());
                    fullscreen.HandleController(GamepadButton.Accept);
                    await fullscreen.OperationTask;
                    Assert.Equal(["steam://rungameid/220"], Assert.Single(opener.Requests).Arguments);
                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.Equal(featuredId, Assert.IsType<LibraryRow>(games.SelectedItem).Id);
                    Assert.Same(games, fullscreen.FocusManager.GetFocusedElement());

                    // Switch to Grid while on Game 55: selection and full continuous list stay intact.
                    Click(fullscreen.FindControl<Button>("ThemeButton")!);
                    Assert.Equal("Theme: Compact", fullscreen.FindControl<Button>("ThemeButton")!.Content);
                    Click(fullscreen.FindControl<Button>("ThemeButton")!);
                    Assert.Equal("Theme: Grid", fullscreen.FindControl<Button>("ThemeButton")!.Content);
                    Assert.Equal(totalGames, games.ItemCount);
                    Assert.Equal(55, games.SelectedIndex);
                    Assert.Equal("56 of 65 games", countText.Text);

                    // Unmatched search shows "0 games", single match shows "1 of 1 game", and clearing restores all 65 games.
                    Click(fullscreen.FindControl<Button>("SearchButton")!);
                    fullscreen.SearchTextEntry.Input!.Text = "zzz-nomatch";
                    Click(fullscreen.SearchTextEntry.ApplyKey!);
                    await fullscreen.OperationTask;
                    Assert.Equal(0, games.ItemCount);
                    Assert.Equal("0 games", countText.Text);

                    Click(fullscreen.FindControl<Button>("SearchButton")!);
                    fullscreen.SearchTextEntry.Input!.Text = "55";
                    Click(fullscreen.SearchTextEntry.ApplyKey!);
                    await fullscreen.OperationTask;
                    Assert.Equal(1, games.ItemCount);
                    Assert.Equal("1 of 1 game", countText.Text);

                    Click(fullscreen.FindControl<Button>("SearchButton")!);
                    Click(fullscreen.SearchTextEntry.ClearKey!);
                    Click(fullscreen.SearchTextEntry.ApplyKey!);
                    await fullscreen.OperationTask;
                    Assert.Equal(totalGames, games.ItemCount);
                    Assert.Equal("1 of 65 games", countText.Text);
                }
                finally
                {
                    fullscreen.Close();
                    await closed;
                    owner.Close();
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Ps5ish_home_chrome_shows_filter_presets_clock_quick_stats_hero_details_and_controller_hints()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-ps5ish-chrome-");
        try
        {
            var path = Path.Combine(directory.FullName, "library.sqlite");
            var database = await LibraryDatabase.OpenAsync(path, token);
            var hl2 = new Game(Guid.NewGuid(), "220", "Half-Life 2")
            {
                PluginId = StoreCatalog.SteamPluginId,
                IsInstalled = true,
                Favorite = true,
                ReleaseDate = new ReleaseDate(2004, 11, 16),
                Playtime = 7200,
                LastActivity = new DateTime(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc),
            };
            var installedLocal = new Game(Guid.NewGuid(), "local-1", "Local Installed")
            {
                IsInstalled = true,
            };
            var uninstalledFavorite = new Game(Guid.NewGuid(), "local-2", "Uninstalled Favorite")
            {
                IsInstalled = false,
                Favorite = true,
            };
            await database.WriteAsync(async session =>
            {
                await session.Games.AddAsync(new StoredGame(hl2));
                await session.Games.AddAsync(new StoredGame(installedLocal));
                await session.Games.AddAsync(new StoredGame(uninstalledFavorite));
                return true;
            }, token);

            using var host = new PluginHost(PluginSurface.Desktop | PluginSurface.Fullscreen);
            Assert.True(host.RegisterBuiltIn(new SteamPlugin()));
            Assert.True(host.SetActiveFullscreenThemeId(FullscreenTheme.Ps5ishId));

            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                var opener = new Opener();
                var owner = new Window { Width = 1280, Height = 720 };
                var fullscreen = new FullscreenLibraryWindow(
                    new LibraryViewModel(path, host, ownsPlugins: false), new SteamPlayRequest(opener));
                owner.Show();
                var closed = fullscreen.RunAsync(owner);
                try
                {
                    await fullscreen.OperationTask;

                    var games = fullscreen.FindControl<ListBox>("GameList")!;
                    var presets = fullscreen.FindControl<StackPanel>("FilterPresetStrip")!;
                    var installedPreset = fullscreen.FindControl<Button>("InstalledPresetButton")!;
                    var allPreset = fullscreen.FindControl<Button>("AllPresetButton")!;
                    var favoritesPreset = fullscreen.FindControl<Button>("FavoritesPresetButton")!;
                    var clock = fullscreen.FindControl<TextBlock>("ClockText")!;
                    var quickStats = fullscreen.FindControl<Border>("ShowcaseQuickStats")!;
                    var playtime = fullscreen.FindControl<TextBlock>("ShowcasePlaytime")!;
                    var lastPlayed = fullscreen.FindControl<TextBlock>("ShowcaseLastPlayed")!;
                    var releaseYear = fullscreen.FindControl<TextBlock>("ShowcaseReleaseYear")!;
                    var showcaseDetails = fullscreen.FindControl<Button>("ShowcaseDetailsButton")!;
                    var playButton = fullscreen.FindControl<Button>("PlayButton")!;
                    var details = fullscreen.FindControl<ScrollViewer>("DetailsPanel")!;
                    var detailsPlay = fullscreen.FindControl<Button>("DetailsPlayButton")!;
                    var hintsBar = fullscreen.FindControl<Border>("ControllerHintsBar")!;
                    var hintText = fullscreen.FindControl<TextBlock>("ControllerHintText")!;
                    var filter = fullscreen.FindControl<Button>("FilterButton")!;
                    var themeButton = fullscreen.FindControl<Button>("ThemeButton")!;
                    var exitButton = fullscreen.FindControl<Button>("ExitButton")!;

                    Assert.Contains("showcase-theme", fullscreen.Classes);
                    Assert.True(presets.IsVisible);
                    Assert.True(clock.IsVisible);
                    Assert.False(string.IsNullOrWhiteSpace(clock.Text));
                    Assert.True(quickStats.IsVisible);
                    Assert.True(showcaseDetails.IsVisible);
                    Assert.True(hintsBar.IsVisible);
                    Assert.Contains("Browse", hintText.Text);
                    Assert.Contains("LB / RB", hintText.Text);

                    // Installed preset is initially active and displays installed games + HL2 quick stats.
                    Assert.True(installedPreset.Classes.Contains("active"));
                    Assert.False(allPreset.Classes.Contains("active"));
                    Assert.False(favoritesPreset.Classes.Contains("active"));
                    Assert.Equal("Filter: Installed", filter.Content);
                    Assert.Equal(["Half-Life 2", "Local Installed"], games.Items.Cast<LibraryRow>().Select(r => r.Name));
                    Assert.Equal("2h", playtime.Text);
                    Assert.Equal("2026-11-20", lastPlayed.Text);
                    Assert.Equal("2004", releaseYear.Text);

                    // Moving selection to local unplayable game updates hero quick stats to defaults,
                    // and Down skips disabled PlayButton directly to ShowcaseDetailsButton.
                    fullscreen.HandleController(GamepadButton.Right);
                    Assert.Equal("Never played", playtime.Text);
                    Assert.Equal("Never", lastPlayed.Text);
                    Assert.Equal("Unknown", releaseYear.Text);
                    Assert.False(playButton.IsEnabled);
                    fullscreen.HandleController(GamepadButton.Down);
                    Assert.Same(showcaseDetails, fullscreen.FocusManager!.GetFocusedElement());
                    games.Focus();
                    fullscreen.HandleController(GamepadButton.Left);
                    Assert.Equal(hl2.Id, Assert.IsType<LibraryRow>(games.SelectedItem).Id);

                    // Preset tabs switch filters and stay synchronized with FilterButton.
                    Click(allPreset);
                    await fullscreen.OperationTask;
                    Assert.Equal("Filter: All", filter.Content);
                    Assert.False(installedPreset.Classes.Contains("active"));
                    Assert.True(allPreset.Classes.Contains("active"));
                    Assert.Equal(3, games.ItemCount);

                    Click(favoritesPreset);
                    await fullscreen.OperationTask;
                    Assert.Equal("Filter: Favorite", filter.Content);
                    Assert.True(favoritesPreset.Classes.Contains("active"));
                    Assert.Equal(["Half-Life 2", "Uninstalled Favorite"], games.Items.Cast<LibraryRow>().Select(r => r.Name));

                    await ChooseQuickFilterAsync(fullscreen, LibraryFilterMode.Installed);
                    Assert.Equal("Filter: Installed", filter.Content);
                    Assert.True(installedPreset.Classes.Contains("active"));
                    Assert.False(favoritesPreset.Classes.Contains("active"));

                    // Controller navigation reaches preset strip (Left from ThemeButton), ExitButton, PlayButton, and ShowcaseDetailsButton.
                    games.Focus();
                    fullscreen.HandleController(GamepadButton.Up);
                    Assert.Same(exitButton, fullscreen.FocusManager!.GetFocusedElement());
                    games.Focus();
                    themeButton.Focus();
                    fullscreen.HandleController(GamepadButton.Left);
                    Assert.Same(favoritesPreset, fullscreen.FocusManager.GetFocusedElement());
                    fullscreen.HandleController(GamepadButton.Left);
                    Assert.Same(allPreset, fullscreen.FocusManager.GetFocusedElement());
                    fullscreen.HandleController(GamepadButton.Left);
                    Assert.Same(installedPreset, fullscreen.FocusManager.GetFocusedElement());

                    games.Focus();
                    fullscreen.HandleController(GamepadButton.Down);
                    Assert.Same(playButton, fullscreen.FocusManager.GetFocusedElement());
                    fullscreen.HandleController(GamepadButton.Right);
                    Assert.Same(showcaseDetails, fullscreen.FocusManager.GetFocusedElement());

                    // Activating ShowcaseDetailsButton opens immersive Game Details, hides home chrome, and updates hints.
                    fullscreen.HandleController(GamepadButton.Accept);
                    await fullscreen.OperationTask;
                    Assert.True(details.IsVisible);
                    Assert.Same(detailsPlay, fullscreen.FocusManager.GetFocusedElement());
                    Assert.False(presets.IsEffectivelyVisible);
                    Assert.False(clock.IsEffectivelyVisible);
                    Assert.False(quickStats.IsEffectivelyVisible);
                    Assert.False(hintsBar.IsEffectivelyVisible);
                    Assert.Contains("Scroll", hintText.Text);

                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(details.IsVisible);
                    Assert.True(hintsBar.IsEffectivelyVisible);
                    Assert.Contains("Browse", hintText.Text);
                    Assert.Same(games, fullscreen.FocusManager.GetFocusedElement());

                    // Search and Library Actions update controller hints and clear back to Browse hints.
                    Click(fullscreen.FindControl<Button>("SearchButton")!);
                    Assert.Contains("Type", hintText.Text);
                    fullscreen.SearchTextEntry.Input!.Text = "zzz-empty";
                    Click(fullscreen.SearchTextEntry.ApplyKey!);
                    await fullscreen.OperationTask;
                    Assert.Equal(0, games.ItemCount);
                    Assert.False(quickStats.IsVisible);
                    Assert.False(showcaseDetails.IsVisible);
                    Assert.Contains("Browse", hintText.Text);

                    Click(fullscreen.FindControl<Button>("SearchButton")!);
                    Click(fullscreen.SearchTextEntry.ClearKey!);
                    Click(fullscreen.SearchTextEntry.ApplyKey!);
                    await fullscreen.OperationTask;
                    Assert.True(quickStats.IsVisible);
                    Assert.True(showcaseDetails.IsVisible);

                    Click(fullscreen.FindControl<Button>("LibraryActionsButton")!);
                    Assert.Contains("Choose action", hintText.Text);
                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.Contains("Browse", hintText.Text);

                    // Switching theme dismisses open SearchPanel and hides PS5ish showcase chrome cleanly.
                    Click(fullscreen.FindControl<Button>("SearchButton")!);
                    Assert.True(fullscreen.FindControl<Border>("SearchPanel")!.IsVisible);
                    Click(themeButton);
                    Assert.Equal("Theme: Compact", themeButton.Content);
                    Assert.False(fullscreen.FindControl<Border>("SearchPanel")!.IsVisible);
                    Click(themeButton);
                    Assert.Equal("Theme: Grid", themeButton.Content);
                    Assert.DoesNotContain("showcase-theme", fullscreen.Classes);
                    Assert.False(presets.IsVisible);
                    Assert.False(clock.IsVisible);
                    Assert.False(quickStats.IsVisible);
                    Assert.False(showcaseDetails.IsVisible);
                    Assert.False(hintsBar.IsVisible);
                }
                finally
                {
                    fullscreen.Close();
                    await closed;
                    owner.Close();
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Fullscreen_filter_sheet_applies_live_choices_and_keeps_focus_in_both_themes(bool ps5ish)
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-fullscreen-filters-");
        try
        {
            var path = Path.Combine(directory.FullName, "library.sqlite");
            var database = await LibraryDatabase.OpenAsync(path, token);
            var collectionId = Guid.NewGuid();
            var date = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var arcade = new Game(Guid.NewGuid(), "220", "Arcade")
            {
                PluginId = StoreCatalog.SteamPluginId, IsInstalled = true, Favorite = true,
                LastActivity = date.AddDays(3), Added = date.AddDays(6),
                ReleaseDate = new ReleaseDate(2019), Playtime = 30, UserScore = 60,
            };
            var bridge = new Game(Guid.NewGuid(), "440", "Bridge")
            {
                PluginId = StoreCatalog.SteamPluginId, CategoryIds = [collectionId],
                LastActivity = date.AddDays(1), Added = date.AddDays(5),
                ReleaseDate = new ReleaseDate(2021), Playtime = 10, UserScore = 90,
            };
            var circuit = new Game(Guid.NewGuid(), "local", "Circuit")
            {
                IsInstalled = true, CategoryIds = [collectionId],
                LastActivity = date.AddDays(2), Added = date.AddDays(4),
                ReleaseDate = new ReleaseDate(2020), Playtime = 20, UserScore = 30,
            };
            await database.WriteAsync(async session =>
            {
                await session.Metadata<Category>().AddAsync(new StoredMetadata<Category>(
                    new Category(collectionId) { Name = "Weekend games" }));
                await session.Games.AddAsync(new StoredGame(arcade));
                await session.Games.AddAsync(new StoredGame(bridge));
                await session.Games.AddAsync(new StoredGame(circuit));
                await session.Games.AddAsync(new StoredGame(new Game(Guid.NewGuid(), "hidden", "Hidden game")
                {
                    Hidden = true, IsInstalled = true, LastActivity = date.AddDays(7), Added = date.AddDays(7),
                    ReleaseDate = new ReleaseDate(2022), Playtime = 40, UserScore = 100,
                }));
                return true;
            }, token);

            using var host = new PluginHost(PluginSurface.Desktop | PluginSurface.Fullscreen);
            Assert.True(host.RegisterBuiltIn(new SteamPlugin()));
            if (ps5ish)
            {
                Assert.True(host.SetActiveFullscreenThemeId(FullscreenTheme.Ps5ishId));
            }

            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                var model = new LibraryViewModel(path, host, ownsPlugins: false);
                var owner = new Window { Width = 1280, Height = 720 };
                var fullscreen = new FullscreenLibraryWindow(model, new SteamPlayRequest(new Opener()));
                owner.Show();
                var closed = fullscreen.RunAsync(owner);
                try
                {
                    await fullscreen.OperationTask;
                    var games = fullscreen.FindControl<ListBox>("GameList")!;
                    var filter = fullscreen.FindControl<Button>("FilterButton")!;
                    var overlay = fullscreen.FindControl<Border>("FilterOverlay")!;
                    var close = fullscreen.FindControl<Button>("CloseFilterButton")!;
                    Assert.False(overlay.IsVisible);
                    Assert.Equal(ps5ish, fullscreen.FindControl<StackPanel>("FilterPresetStrip")!.IsVisible);
                    AssertResults("Arcade", "Circuit");
                    games.SelectedIndex = 1;

                    filter.Focus();
                    fullscreen.HandleController(GamepadButton.Accept);
                    Assert.True(overlay.IsVisible);
                    Assert.Equal("Filter and sort", AutomationProperties.GetName(overlay));
                    Assert.Contains("Choose filter or sort", fullscreen.FindControl<TextBlock>("ControllerHintText")!.Text);
                    Assert.False(games.IsEffectivelyEnabled);
                    Assert.Same(Active("QuickFilterChoices", "Installed"), fullscreen.FocusManager!.GetFocusedElement());
                    fullscreen.KeyPress(Key.M, RawInputModifiers.None, PhysicalKey.M, "m");
                    Assert.False(fullscreen.FindControl<Border>("GameMenuOverlay")!.IsVisible);
                    fullscreen.HandleController(GamepadButton.RightShoulder);
                    Assert.Equal(circuit.Id, Assert.IsType<LibraryRow>(games.SelectedItem).Id);

                    // Keyboard Tab visits the same controls as the controller and wraps inside the sheet.
                    var buttons = overlay.GetLogicalDescendants().OfType<Button>().ToArray();
                    Assert.All(buttons, button => Assert.False(string.IsNullOrWhiteSpace(AutomationProperties.GetName(button))));
                    close.Focus();
                    fullscreen.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, "\t");
                    Assert.Same(buttons[0], fullscreen.FocusManager.GetFocusedElement());
                    for (var i = 1; i < buttons.Length; i++)
                    {
                        fullscreen.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, "\t");
                        Assert.Same(buttons[i], fullscreen.FocusManager.GetFocusedElement());
                    }
                    fullscreen.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, "\t");
                    fullscreen.KeyPress(Key.Tab, RawInputModifiers.Shift, PhysicalKey.Tab, "\t");
                    Assert.Same(close, fullscreen.FocusManager.GetFocusedElement());

                    buttons[0].Focus();
                    foreach (var button in buttons.Skip(1))
                    {
                        fullscreen.HandleController(GamepadButton.Down);
                        Assert.Same(button, fullscreen.FocusManager.GetFocusedElement());
                    }

                    Choice("QuickFilterChoices", "Installed").Focus();
                    fullscreen.HandleController(GamepadButton.Up);
                    Assert.Same(Choice("QuickFilterChoices", "All"), fullscreen.FocusManager.GetFocusedElement());
                    fullscreen.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r");
                    await fullscreen.OperationTask;
                    AssertMode("All", "Arcade", "Bridge", "Circuit", "Hidden game");
                    Assert.Equal(circuit.Id, Assert.IsType<LibraryRow>(games.SelectedItem).Id);
                    Assert.Same(Choice("QuickFilterChoices", "All"), fullscreen.FocusManager.GetFocusedElement());
                    fullscreen.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "");
                    AssertClosed(circuit.Id);

                    Click(filter);
                    foreach (var (mode, expected) in new (string, string[])[]
                    {
                        ("Uninstalled", ["Bridge"]),
                        ("Hidden", ["Hidden game"]),
                        ("Favorite", ["Arcade"]),
                        ("Installed", ["Arcade", "Circuit"]),
                        ("All", ["Arcade", "Bridge", "Circuit", "Hidden game"]),
                    })
                    {
                        await ChooseAsync("QuickFilterChoices", mode);
                        AssertMode(mode, expected);
                    }

                    await ChooseAsync("SourceFilterChoices", "Steam");
                    AssertResults("Arcade", "Bridge");
                    await ChooseAsync("CollectionFilterChoices", "Weekend games");
                    AssertResults("Bridge");
                    Assert.Equal(StoreCatalog.SteamPluginId, model.SourcePluginFilterId);
                    Assert.Equal(collectionId, model.CollectionId);
                    await ChooseAsync("QuickFilterChoices", "Uninstalled");
                    await ChooseAsync("SortKeyChoices", "User Score");
                    await ChooseAsync("SortDirectionChoices", "Descending");
                    Click(fullscreen.FindControl<Button>("ResetFiltersButton")!);
                    await fullscreen.OperationTask;
                    AssertMode("All", "Hidden game", "Bridge", "Arcade", "Circuit");
                    Active("SourceFilterChoices", model.SourceFilterOptions[0].Label);
                    Active("CollectionFilterChoices", "All collections");
                    Active("SortKeyChoices", "User Score");
                    Active("SortDirectionChoices", "Descending");
                    Assert.Null(model.SourcePluginFilterId);
                    Assert.Null(model.CollectionId);

                    await ChooseAsync("SortDirectionChoices", "Ascending");
                    AssertResults("Circuit", "Arcade", "Bridge", "Hidden game");
                    Assert.Equal(
                        ["Name", "Last Activity", "Recent Activity", "Release Date", "Playtime", "User Score"],
                        fullscreen.FindControl<StackPanel>("SortKeyChoices")!.Children.Cast<Button>().Select(button => (string)button.Content!));
                    foreach (var (key, label, expected) in new (SortOrder, string, string[])[]
                    {
                        (SortOrder.Name, "Name", ["Arcade", "Bridge", "Circuit", "Hidden game"]),
                        (SortOrder.LastActivity, "Last Activity", ["Bridge", "Circuit", "Arcade", "Hidden game"]),
                        (SortOrder.RecentActivity, "Recent Activity", ["Circuit", "Bridge", "Arcade", "Hidden game"]),
                        (SortOrder.ReleaseDate, "Release Date", ["Arcade", "Circuit", "Bridge", "Hidden game"]),
                        (SortOrder.Playtime, "Playtime", ["Bridge", "Circuit", "Arcade", "Hidden game"]),
                        (SortOrder.UserScore, "User Score", ["Circuit", "Arcade", "Bridge", "Hidden game"]),
                    })
                    {
                        await ChooseAsync("SortKeyChoices", label);
                        Assert.Equal(key, model.SortBy);
                        AssertResults(expected);
                    }

                    // Back leaves the current query running and its eventual result keeps the selected game.
                    var releaseQuery = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var service = new LibraryService(database);
                    model.QueryExecutor = async (query, queryToken) =>
                    {
                        await releaseQuery.Task.WaitAsync(queryToken);
                        return await service.ListAsync(query, queryToken);
                    };
                    var descending = Choice("SortDirectionChoices", "Descending");
                    Click(descending);
                    var pending = fullscreen.OperationTask;
                    try
                    {
                        Assert.False(pending.IsCompleted);
                        fullscreen.HandleController(GamepadButton.Back);
                        AssertClosed(bridge.Id);
                        // A stale event from a now-hidden button cannot change the active query.
                        Click(Choice("QuickFilterChoices", "Favorite"));
                        Assert.Same(pending, fullscreen.OperationTask);
                    }
                    finally
                    {
                        releaseQuery.SetResult();
                    }
                    await pending;
                    AssertModeWithoutSheet("All");
                    AssertResults("Hidden game", "Bridge", "Arcade", "Circuit");
                    AssertClosed(bridge.Id);
                    Click(Choice("QuickFilterChoices", "Favorite"));
                    Assert.Same(pending, fullscreen.OperationTask);

                    Click(filter);
                    Active("QuickFilterChoices", "All");
                    Active("SortDirectionChoices", "Descending");
                    Click(close);
                    AssertClosed(bridge.Id);

                    Button Choice(string panel, string label) => FilterChoice(fullscreen, panel, label);

                    Button Active(string panel, string label)
                    {
                        var items = fullscreen.FindControl<StackPanel>(panel)!.Children.Cast<Button>();
                        var active = Assert.Single(items, button => button.Classes.Contains("active"));
                        Assert.Equal(label, active.Content);
                        Assert.Equal("Selected", AutomationProperties.GetItemStatus(active));
                        return active;
                    }

                    async Task ChooseAsync(string panel, string label)
                    {
                        Click(Choice(panel, label));
                        await fullscreen.OperationTask;
                        Assert.True(overlay.IsVisible);
                        Active(panel, label);
                    }

                    void AssertResults(params string[] expected) =>
                        Assert.Equal(expected, games.Items.Cast<LibraryRow>().Select(row => row.Name));

                    void AssertModeWithoutSheet(string mode)
                    {
                        Assert.Equal($"Filter: {mode}", filter.Content);
                        Assert.Equal(mode, model.FilterMode.ToString());
                        foreach (var preset in new[] { "Installed", "All", "Favorite" })
                        {
                            var name = preset == "Favorite" ? "Favorites" : preset;
                            Assert.Equal(mode == preset, fullscreen.FindControl<Button>($"{name}PresetButton")!.Classes.Contains("active"));
                        }
                    }

                    void AssertMode(string mode, params string[] expected)
                    {
                        AssertModeWithoutSheet(mode);
                        Active("QuickFilterChoices", mode);
                        AssertResults(expected);
                    }

                    void AssertClosed(Guid selection)
                    {
                        Assert.False(overlay.IsVisible);
                        Assert.True(games.IsEffectivelyEnabled);
                        Assert.Same(games, fullscreen.FocusManager.GetFocusedElement());
                        Assert.Equal(selection, Assert.IsType<LibraryRow>(games.SelectedItem).Id);
                    }
                }
                finally
                {
                    fullscreen.Close();
                    await closed;
                    owner.Close();
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Fullscreen_main_menu_and_settings_apply_live_persist_and_restore_focus(bool ps5ish)
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-fullscreen-main-menu-");
        try
        {
            var path = Path.Combine(directory.FullName, "library.sqlite");
            var settingsRoot = Path.Combine(directory.FullName, "plugin-settings");
            var database = await LibraryDatabase.OpenAsync(path, token);
            var alpha = new Game(Guid.NewGuid(), "alpha", "Alpha") { IsInstalled = true, Playtime = 60 };
            var bravo = new Game(Guid.NewGuid(), "bravo", "Bravo") { IsInstalled = true };
            var charlie = new Game(Guid.NewGuid(), "charlie", "Charlie") { IsInstalled = true };
            await database.WriteAsync(async session =>
            {
                await session.Games.AddAsync(new StoredGame(alpha));
                await session.Games.AddAsync(new StoredGame(bravo));
                await session.Games.AddAsync(new StoredGame(charlie));
                return true;
            }, token);

            using var host = new PluginHost(
                PluginSurface.Desktop | PluginSurface.Fullscreen,
                settingsStore: new FilePluginSettingsStore(settingsRoot));
            if (ps5ish)
            {
                Assert.True(host.SetActiveFullscreenThemeId(FullscreenTheme.Ps5ishId));
            }

            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                var model = new LibraryViewModel(path, host, ownsPlugins: false);
                var owner = new Window { Width = 1280, Height = 720 };
                var fullscreen = new FullscreenLibraryWindow(model, new SteamPlayRequest(new Opener()));
                owner.Show();
                var closed = fullscreen.RunAsync(owner);
                try
                {
                    await fullscreen.OperationTask;
                    var games = fullscreen.FindControl<ListBox>("GameList")!;
                    var menuButton = fullscreen.FindControl<Button>("MainMenuButton")!;
                    var menu = fullscreen.FindControl<Border>("MainMenuOverlay")!;
                    var menuActions = fullscreen.FindControl<StackPanel>("MainMenuActions")!;
                    var settings = fullscreen.FindControl<Border>("SettingsOverlay")!;
                    var random = fullscreen.FindControl<Button>("SelectRandomGameButton")!;
                    var settingsButton = fullscreen.FindControl<Button>("MainMenuSettingsButton")!;
                    var closeSettings = fullscreen.FindControl<Button>("CloseSettingsButton")!;
                    var themeGrid = ThemeChoice(fullscreen, FullscreenTheme.Grid.Id);
                    var themePs5ish = ThemeChoice(fullscreen, FullscreenTheme.Ps5ishId);
                    var themeCompact = ThemeChoice(fullscreen, FullscreenTheme.CompactId);
                    var showClock = fullscreen.FindControl<Button>("ShowClockToggle")!;
                    var showHints = fullscreen.FindControl<Button>("ShowHintsToggle")!;
                    var showQuickStats = fullscreen.FindControl<Button>("ShowQuickStatsToggle")!;
                    var clockFormat24 = fullscreen.FindControl<Button>("ClockFormat24Button")!;
                    var reset = fullscreen.FindControl<Button>("ResetSettingsButton")!;
                    var clock = fullscreen.FindControl<TextBlock>("ClockText")!;
                    var hintsBar = fullscreen.FindControl<Border>("ControllerHintsBar")!;
                    var quickStats = fullscreen.FindControl<Border>("ShowcaseQuickStats")!;
                    var hintText = fullscreen.FindControl<TextBlock>("ControllerHintText")!;
                    var themeButton = fullscreen.FindControl<Button>("ThemeButton")!;
                    var status = fullscreen.FindControl<TextBlock>("StatusText")!;

                    // The top-bar Menu button opens a right-docked sheet with chrome disabled and the first action focused.
                    Assert.False(menu.IsVisible);
                    menuButton.Focus();
                    Click(menuButton);
                    Assert.True(menu.IsVisible);
                    Assert.Equal("Main menu", AutomationProperties.GetName(menu));
                    Assert.False(games.IsEffectivelyEnabled);
                    Assert.Contains("Choose option", hintText.Text);
                    Assert.Equal(
                        ["Home", "Library summary", "Select random game", "Library actions", "Settings", "Notifications", "Switch to desktop", "Exit Playnite"],
                        menuActions.Children.Cast<Button>().Select(button => (string)button.Content!));
                    Assert.All(menuActions.Children.Cast<Button>(),
                        button => Assert.False(string.IsNullOrWhiteSpace(AutomationProperties.GetName(button))));
                    Assert.Same(menuActions.Children[0], fullscreen.FocusManager!.GetFocusedElement());

                    // Tab stays inside the sheet; Escape closes it and restores the invoking game list focus.
                    var menuButtons = menuActions.Children.Cast<Button>().ToArray();
                    fullscreen.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, "\t");
                    Assert.Same(menuButtons[1], fullscreen.FocusManager.GetFocusedElement());
                    fullscreen.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "");
                    Assert.False(menu.IsVisible);
                    Assert.True(games.IsEffectivelyEnabled);
                    Assert.Same(menuButton, fullscreen.FocusManager.GetFocusedElement());
                    fullscreen.HandleController(GamepadButton.Down);
                    Assert.Same(games, fullscreen.FocusManager.GetFocusedElement());

                    // F1 and controller Start open the same sheet.
                    games.Focus();
                    fullscreen.KeyPress(Key.F1, RawInputModifiers.None, PhysicalKey.F1, "");
                    Assert.True(menu.IsVisible);
                    fullscreen.HandleController(GamepadButton.Start);
                    Assert.False(menu.IsVisible);
                    Assert.Same(games, fullscreen.FocusManager.GetFocusedElement());
                    fullscreen.HandleController(GamepadButton.Start);
                    Assert.True(menu.IsVisible);
                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(menu.IsVisible);

                    // An empty filtered list disables random selection instead of failing.
                    Click(fullscreen.FindControl<Button>("SearchButton")!);
                    fullscreen.SearchTextEntry.Input!.Text = "no-such-game";
                    Click(fullscreen.SearchTextEntry.ApplyKey!);
                    await fullscreen.OperationTask;
                    Assert.Equal(0, games.ItemCount);
                    fullscreen.HandleController(GamepadButton.Start);
                    Assert.True(menu.IsVisible);
                    Assert.False(random.IsEnabled);
                    fullscreen.HandleController(GamepadButton.Back);
                    Click(fullscreen.FindControl<Button>("SearchButton")!);
                    Click(fullscreen.SearchTextEntry.ClearKey!);
                    Click(fullscreen.SearchTextEntry.ApplyKey!);
                    await fullscreen.OperationTask;
                    Assert.Equal(3, games.ItemCount);

                    // Random selection is deterministic through the injectable source and closes the menu.
                    fullscreen.RandomIndexProvider = _ => 2;
                    fullscreen.HandleController(GamepadButton.Start);
                    Click(random);
                    Assert.False(menu.IsVisible);
                    Assert.Equal("Charlie", Assert.IsType<LibraryRow>(games.SelectedItem).Name);
                    Assert.Contains("Charlie", status.Text);
                    Assert.Same(games, fullscreen.FocusManager.GetFocusedElement());

                    // Library actions hands off to the existing sheet and returns to the library.
                    fullscreen.HandleController(GamepadButton.Start);
                    Click(fullscreen.FindControl<Button>("MainMenuLibraryActionsButton")!);
                    var libraryActions = fullscreen.FindControl<Border>("LibraryActionsMenu")!;
                    Assert.True(libraryActions.IsVisible);
                    Assert.False(menu.IsVisible);
                    Assert.Contains("Choose action", hintText.Text);
                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(libraryActions.IsVisible);
                    Assert.Same(games, fullscreen.FocusManager.GetFocusedElement());

                    // Settings stays open while each control applies live.
                    fullscreen.HandleController(GamepadButton.Start);
                    Click(settingsButton);
                    Assert.False(menu.IsVisible);
                    Assert.True(settings.IsVisible);
                    Assert.Equal("Fullscreen settings", AutomationProperties.GetName(settings));
                    Assert.False(games.IsEffectivelyEnabled);
                    Assert.Same(ps5ish ? themePs5ish : themeGrid, fullscreen.FocusManager.GetFocusedElement());
                    Assert.Equal("Selected", AutomationProperties.GetItemStatus(ps5ish ? themePs5ish : themeGrid));
                    Assert.True((ps5ish ? themePs5ish : themeGrid).Classes.Contains("active"));
                    Assert.True((ps5ish ? themePs5ish : themeGrid).Classes.Contains("secondary-cta"));

                    // Switching theme keeps the sheet open and applies the opposite layout immediately.
                    Assert.Equal(
                        ["Grid", "PS5ish", "Compact"],
                        fullscreen.FindControl<StackPanel>("SettingsThemeChoices")!.Children.Cast<Button>()
                            .Select(button => (string)button.Content!));
                    Assert.All(fullscreen.FindControl<StackPanel>("SettingsThemeChoices")!.Children.Cast<Button>(),
                        button => Assert.StartsWith("Theme: ", AutomationProperties.GetName(button)));
                    Click(ps5ish ? themeGrid : themePs5ish);
                    Assert.True(settings.IsVisible);
                    Assert.Equal(ps5ish ? "Theme: Grid" : "Theme: PS5ish", themeButton.Content);
                    Click(themeCompact);
                    Assert.True(settings.IsVisible);
                    Assert.Equal("Theme: Compact", themeButton.Content);
                    Assert.Contains("compact-list", games.Classes);
                    Assert.True(clock.IsVisible);
                    Assert.True(hintsBar.IsVisible);
                    Assert.True(quickStats.IsVisible);
                    Assert.Same(themeCompact, fullscreen.FocusManager.GetFocusedElement());
                    Click(themePs5ish);
                    Assert.True(settings.IsVisible);
                    Assert.Contains("showcase-theme", fullscreen.Classes);
                    Assert.True(clock.IsVisible);
                    Assert.True(hintsBar.IsVisible);
                    Assert.True(quickStats.IsVisible);
                    Assert.Same(themePs5ish, fullscreen.FocusManager.GetFocusedElement());

                    Click(showClock);
                    Assert.False(clock.IsVisible);
                    Assert.Equal("Show clock: Off", showClock.Content);
                    Assert.Equal("Show clock: Off", AutomationProperties.GetName(showClock));
                    Click(clockFormat24);
                    Assert.Equal("Clock format: 24-hour", AutomationProperties.GetName(clockFormat24));
                    Assert.Equal("Selected", AutomationProperties.GetItemStatus(clockFormat24));
                    Assert.Contains("active", clockFormat24.Classes);
                    Assert.Contains("secondary-cta", clockFormat24.Classes);
                    Click(showClock);
                    Assert.True(clock.IsVisible);
                    Assert.Matches(@"^\d{2}:\d{2}$", clock.Text);
                    Click(showClock);
                    Assert.False(clock.IsVisible);
                    Click(showHints);
                    Assert.False(hintsBar.IsVisible);
                    Assert.Equal("Show controller hints: Off", showHints.Content);
                    Click(showQuickStats);
                    Assert.False(quickStats.IsVisible);
                    Assert.Equal("Show quick stats: Off", showQuickStats.Content);
                    Assert.Equal(FullscreenClockFormat.TwentyFourHour, host.GetFullscreenPreferences().ClockFormat);

                    // Preferences survive switching themes inside Settings without being reset.
                    Click(themeGrid);
                    Assert.False(clock.IsVisible);
                    Assert.False(hintsBar.IsVisible);
                    Assert.False(quickStats.IsVisible);
                    Click(themePs5ish);
                    Assert.False(clock.IsVisible);
                    Assert.False(hintsBar.IsVisible);
                    Assert.False(quickStats.IsVisible);
                    Assert.Equal("Show clock: Off", showClock.Content);
                    Assert.Equal("Selected", AutomationProperties.GetItemStatus(clockFormat24));

                    // Every Settings control is named and Tab remains inside the sheet.
                    var settingsButtons = settings.GetLogicalDescendants().OfType<Button>()
                        .Where(button => button.IsEffectivelyVisible).ToArray();
                    Assert.All(settingsButtons,
                        button => Assert.False(string.IsNullOrWhiteSpace(AutomationProperties.GetName(button))));
                    closeSettings.Focus();
                    fullscreen.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, "\t");
                    Assert.Same(settingsButtons[0], fullscreen.FocusManager.GetFocusedElement());

                    // Back walks Settings -> Main Menu -> GameList and restores focus each time.
                    fullscreen.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "");
                    Assert.False(settings.IsVisible);
                    Assert.True(menu.IsVisible);
                    Assert.Same(settingsButton, fullscreen.FocusManager.GetFocusedElement());
                    fullscreen.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "");
                    Assert.False(menu.IsVisible);
                    Assert.True(games.IsEffectivelyEnabled);
                    Assert.Same(games, fullscreen.FocusManager.GetFocusedElement());
                }
                finally
                {
                    fullscreen.Close();
                    await closed;
                    owner.Close();
                }

                // A fresh host and window read the same persisted keys and apply them without a restart.
                using var restartedHost = new PluginHost(
                    PluginSurface.Desktop | PluginSurface.Fullscreen,
                    settingsStore: new FilePluginSettingsStore(settingsRoot));
                var persisted = restartedHost.GetFullscreenPreferences();
                Assert.False(persisted.ShowClock);
                Assert.Equal(FullscreenClockFormat.TwentyFourHour, persisted.ClockFormat);
                Assert.False(persisted.ShowControllerHints);
                Assert.False(persisted.ShowQuickStats);
                Assert.Equal(FullscreenTheme.Ps5ishId, restartedHost.GetActiveFullscreenThemeId());

                var restartedOwner = new Window { Width = 1280, Height = 720 };
                var restarted = new FullscreenLibraryWindow(
                    new LibraryViewModel(path, restartedHost, ownsPlugins: false), new SteamPlayRequest(new Opener()));
                restartedOwner.Show();
                var restartedClosed = restarted.RunAsync(restartedOwner);
                try
                {
                    await restarted.OperationTask;
                    var restartedSettings = restarted.FindControl<Border>("SettingsOverlay")!;
                    var restartedShowClock = restarted.FindControl<Button>("ShowClockToggle")!;
                    var restartedFormat24 = restarted.FindControl<Button>("ClockFormat24Button")!;
                    var restartedReset = restarted.FindControl<Button>("ResetSettingsButton")!;
                    var restartedClock = restarted.FindControl<TextBlock>("ClockText")!;
                    var restartedHints = restarted.FindControl<Border>("ControllerHintsBar")!;
                    var restartedQuickStats = restarted.FindControl<Border>("ShowcaseQuickStats")!;
                    var restartedStatus = restarted.FindControl<TextBlock>("StatusText")!;
                    var restartedPs5ish = ThemeChoice(restarted, FullscreenTheme.Ps5ishId);

                    Assert.Contains("showcase-theme", restarted.Classes);
                    Assert.False(restartedClock.IsVisible);
                    Assert.False(restartedHints.IsVisible);
                    Assert.False(restartedQuickStats.IsVisible);

                    restarted.HandleController(GamepadButton.Start);
                    Click(restarted.FindControl<Button>("MainMenuSettingsButton")!);
                    Assert.True(restartedSettings.IsVisible);
                    Assert.Equal("Show clock: Off", restartedShowClock.Content);
                    Assert.Equal("Selected", AutomationProperties.GetItemStatus(restartedFormat24));

                    // Reset asks for confirmation before returning every preference and theme to defaults.
                    Click(restartedReset);
                    var restartedConfirmation = restarted.FindControl<Border>("ConfirmationOverlay")!;
                    Assert.True(restartedConfirmation.IsVisible);
                    Assert.Equal("Reset fullscreen settings", AutomationProperties.GetName(restartedConfirmation));
                    Assert.Same(restarted.FindControl<Button>("ConfirmationCancelButton"),
                        restarted.FocusManager!.GetFocusedElement());
                    Click(restarted.FindControl<Button>("ConfirmationCancelButton")!);
                    Assert.False(restartedConfirmation.IsVisible);
                    Assert.True(restartedSettings.IsVisible);
                    Assert.Contains("showcase-theme", restarted.Classes);
                    Assert.Equal(FullscreenClockFormat.TwentyFourHour, restartedHost.GetFullscreenPreferences().ClockFormat);

                    Click(restartedReset);
                    Click(restarted.FindControl<Button>("ConfirmationConfirmButton")!);
                    Assert.True(restartedSettings.IsVisible);
                    Assert.DoesNotContain("showcase-theme", restarted.Classes);
                    Assert.Equal(FullscreenPreferences.Default, restartedHost.GetFullscreenPreferences());
                    Assert.Null(restartedHost.GetActiveFullscreenThemeId());
                    Assert.Equal("Show clock: On", restartedShowClock.Content);
                    Assert.Contains("reset to defaults", restartedStatus.Text);

                    Click(restartedPs5ish);
                    Assert.Contains("showcase-theme", restarted.Classes);
                    Assert.True(restartedClock.IsVisible);
                    Assert.True(restartedHints.IsVisible);
                    Assert.True(restartedQuickStats.IsVisible);
                }
                finally
                {
                    restarted.Close();
                    await restartedClosed;
                    restartedOwner.Close();
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(FullscreenTheme.Ps5ishId)]
    [InlineData(FullscreenTheme.CompactId)]
    public async Task Fullscreen_artwork_accents_apply_live_on_showcase_themes_and_persist(string themeId)
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-fullscreen-accents-");
        try
        {
            var path = Path.Combine(directory.FullName, "library.sqlite");
            var settingsRoot = Path.Combine(directory.FullName, "plugin-settings");
            var art = Directory.CreateDirectory(Path.Combine(directory.FullName, "files"));
            await SeedFullscreenGamesAsync(path, token,
                new Game(Guid.NewGuid(), "alpha", "Alpha") { IsInstalled = true, BackgroundImage = "files/alpha.png" },
                new Game(Guid.NewGuid(), "bravo", "Bravo") { IsInstalled = true, CoverImage = "files/bravo.png" },
                new Game(Guid.NewGuid(), "charlie", "Charlie") { IsInstalled = true });

            using var host = new PluginHost(
                PluginSurface.Desktop | PluginSurface.Fullscreen,
                settingsStore: new FilePluginSettingsStore(settingsRoot));
            Assert.True(host.SetActiveFullscreenThemeId(themeId));

            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                WriteSolidPng(Path.Combine(art.FullName, "alpha.png"), Color.FromRgb(220, 40, 40));
                WriteSolidPng(Path.Combine(art.FullName, "bravo.png"), Color.FromRgb(40, 60, 220));

                var model = new LibraryViewModel(path, host, ownsPlugins: false);
                var owner = new Window { Width = 1280, Height = 720 };
                var fullscreen = new FullscreenLibraryWindow(model, new SteamPlayRequest(new Opener()))
                {
                    PaletteDwell = TimeSpan.FromMilliseconds(5),
                    PaletteWarmupDelay = TimeSpan.FromMilliseconds(20),
                };
                owner.Show();
                var closed = fullscreen.RunAsync(owner);
                try
                {
                    await fullscreen.OperationTask;
                    var games = fullscreen.FindControl<ListBox>("GameList")!;
                    SelectGame(model, games, "Alpha");
                    Assert.False(fullscreen.ArtworkAccentActive);
                    var themeAccent = AccentColor(fullscreen);
                    Assert.Equal(
                        themeId == FullscreenTheme.CompactId
                            ? Color.FromRgb(0xA8, 0xF0, 0xC8)
                            : Color.FromRgb(0xD4, 0xE4, 0xFF),
                        themeAccent);

                    OpenSettings(fullscreen);
                    var toggle = fullscreen.FindControl<Button>("AccentArtworkToggle")!;
                    Assert.Equal("Artwork accents: Off", toggle.Content);
                    Click(toggle);
                    Assert.Equal("Artwork accents: On", toggle.Content);
                    Assert.True(host.GetFullscreenPreferences().ArtworkAccentsEnabled);
                    fullscreen.HandleController(GamepadButton.Back);
                    fullscreen.HandleController(GamepadButton.Back);

                    PumpUntil(() => fullscreen.AppliedAccentColor is { } color && color.R > color.G * 2, token);
                    Assert.True(fullscreen.ArtworkAccentActive);
                    Assert.Contains("artwork-accent", fullscreen.Classes);
                    Assert.NotEqual(themeAccent, AccentColor(fullscreen));
                    Assert.Equal(fullscreen.AppliedAccentColor, AccentColor(fullscreen));
                    var foreground = AccentColor(fullscreen, "FullscreenGameAccentForegroundBrush");
                    Assert.True(FullscreenPaletteService.ContrastRatio(foreground, AccentColor(fullscreen))
                        >= FullscreenPaletteService.MinimumContrastOnAccent);
                    var scrim = AccentColor(fullscreen, "FullscreenGameAccentScrimBrush");
                    Assert.InRange(scrim.A, 0, FullscreenPaletteService.MaxScrimAlpha);
                    Assert.Equal(AccentColor(fullscreen).R, scrim.R);
                    Assert.True(fullscreen.PaletteApplications >= 1);
                    var activePreset = fullscreen.FindControl<Button>("InstalledPresetButton")!;
                    Assert.Equal(AccentColor(fullscreen),
                        Assert.IsAssignableFrom<ISolidColorBrush>(activePreset.Background).Color);
                    Assert.Equal(foreground,
                        Assert.IsAssignableFrom<ISolidColorBrush>(activePreset.Foreground).Color);
                    fullscreen.UpdateLayout();
                    PumpUntil(() => games.ContainerFromIndex(games.SelectedIndex) is not null, token);
                    var tileClass = themeId == FullscreenTheme.CompactId ? "compact-tile" : "carousel-tile";
                    var selectedContainer = games.ContainerFromIndex(games.SelectedIndex);
                    var accentTile = selectedContainer!.GetVisualDescendants().OfType<Border>()
                        .FirstOrDefault(border => border.Classes.Contains(tileClass));
                    Assert.NotNull(accentTile);
                    Assert.Equal(AccentColor(fullscreen),
                        Assert.IsAssignableFrom<ISolidColorBrush>(accentTile!.BorderBrush).Color);
                    Assert.True(accentTile.BorderThickness.Left > 0);
                    var paletteMilliseconds = fullscreen.PaletteService.LastRequestMilliseconds;
                    Assert.InRange(paletteMilliseconds, 0, 2000);
                    Console.WriteLine($"artwork accent request {paletteMilliseconds} ms on {themeId}");

                    // Exactly one adjacent card is warmed; selecting it reuses the cached palette.
                    PumpUntil(() => fullscreen.PaletteWarmups == 1, token);
                    PumpUntil(() => fullscreen.PaletteService.ComputationCount >= 2, token);
                    fullscreen.PaletteWarmupDelay = TimeSpan.FromSeconds(30);
                    var computationsAfterWarmup = fullscreen.PaletteService.ComputationCount;
                    Assert.Equal(1, fullscreen.PaletteApplications);

                    // Rapid movement never publishes a stale colour; the last settled game wins.
                    games.SelectedIndex = IndexOf(model, "Bravo");
                    PumpUntil(() => fullscreen.AppliedAccentColor is { } blue
                        && blue.B > blue.R * 2, token);
                    Assert.Equal(computationsAfterWarmup, fullscreen.PaletteService.ComputationCount);
                    games.SelectedIndex = IndexOf(model, "Alpha");
                    PumpUntil(() => fullscreen.AppliedAccentColor is { } red
                        && red.R > red.G * 2, token);
                    var applications = fullscreen.PaletteApplications;
                    Thread.Sleep(50);
                    Dispatcher.UIThread.RunJobs();
                    Assert.Equal(applications, fullscreen.PaletteApplications);
                    Assert.True(fullscreen.AppliedAccentColor is { } settled
                        && settled.R > settled.G * 2);

                    // Disabling restores the static theme resources in the same dispatcher turn.
                    OpenSettings(fullscreen);
                    toggle = fullscreen.FindControl<Button>("AccentArtworkToggle")!;
                    Click(toggle);
                    Assert.False(fullscreen.ArtworkAccentActive);
                    Assert.DoesNotContain("artwork-accent", fullscreen.Classes);
                    Assert.Equal(themeAccent, AccentColor(fullscreen));
                    Assert.False(host.GetFullscreenPreferences().ArtworkAccentsEnabled);
                    fullscreen.HandleController(GamepadButton.Back);
                    fullscreen.HandleController(GamepadButton.Back);
                    Thread.Sleep(50);
                    Dispatcher.UIThread.RunJobs();
                    Assert.False(fullscreen.ArtworkAccentActive);

                    // Re-enable so the restart sees the persisted preference and re-applies.
                    OpenSettings(fullscreen);
                    Click(fullscreen.FindControl<Button>("AccentArtworkToggle")!);
                    fullscreen.HandleController(GamepadButton.Back);
                    fullscreen.HandleController(GamepadButton.Back);
                    PumpUntil(() => fullscreen.AppliedAccentColor is not null, token);
                }
                finally
                {
                    fullscreen.Close();
                    await closed;
                    owner.Close();
                }

                using var restartedHost = new PluginHost(
                    PluginSurface.Desktop | PluginSurface.Fullscreen,
                    settingsStore: new FilePluginSettingsStore(settingsRoot));
                Assert.True(restartedHost.GetFullscreenPreferences().ArtworkAccentsEnabled);

                var restartedOwner = new Window { Width = 1280, Height = 720 };
                var restartedModel = new LibraryViewModel(path, restartedHost, ownsPlugins: false);
                var restarted = new FullscreenLibraryWindow(
                    restartedModel, new SteamPlayRequest(new Opener()))
                {
                    PaletteDwell = TimeSpan.FromMilliseconds(5),
                    PaletteWarmupDelay = TimeSpan.FromSeconds(30),
                };
                restartedOwner.Show();
                var restartedClosed = restarted.RunAsync(restartedOwner);
                try
                {
                    await restarted.OperationTask;
                    var restartedGames = restarted.FindControl<ListBox>("GameList")!;
                    SelectGame(restartedModel, restartedGames, "Alpha");
                    PumpUntil(() => restarted.AppliedAccentColor is { } color && color.R > color.G * 2, token);
                    Assert.True(restarted.ArtworkAccentActive);
                    Assert.Contains("artwork-accent", restarted.Classes);
                }
                finally
                {
                    restarted.Close();
                    await restartedClosed;
                    restartedOwner.Close();
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Fullscreen_artwork_accents_restore_theme_defaults_for_missing_or_malformed_art()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-fullscreen-accent-fallback-");
        try
        {
            var path = Path.Combine(directory.FullName, "library.sqlite");
            var settingsRoot = Path.Combine(directory.FullName, "plugin-settings");
            var art = Directory.CreateDirectory(Path.Combine(directory.FullName, "files"));
            await SeedFullscreenGamesAsync(path, token,
                new Game(Guid.NewGuid(), "alpha", "Alpha") { IsInstalled = true, CoverImage = "files/alpha.png" },
                new Game(Guid.NewGuid(), "missing", "Missing") { IsInstalled = true, CoverImage = "files/missing.png" },
                new Game(Guid.NewGuid(), "broken", "Broken") { IsInstalled = true, CoverImage = "files/broken.png" });

            using var host = new PluginHost(
                PluginSurface.Desktop | PluginSurface.Fullscreen,
                settingsStore: new FilePluginSettingsStore(settingsRoot));
            Assert.True(host.SetActiveFullscreenThemeId(FullscreenTheme.Ps5ishId));

            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                WriteSolidPng(Path.Combine(art.FullName, "alpha.png"), Color.FromRgb(220, 40, 40));
                await File.WriteAllTextAsync(Path.Combine(art.FullName, "broken.png"), "not an image", token);
                var model = new LibraryViewModel(path, host, ownsPlugins: false);
                var owner = new Window { Width = 1280, Height = 720 };
                var fullscreen = new FullscreenLibraryWindow(model, new SteamPlayRequest(new Opener()))
                {
                    PaletteDwell = TimeSpan.FromMilliseconds(5),
                    PaletteWarmupDelay = TimeSpan.FromSeconds(30),
                };
                owner.Show();
                var closed = fullscreen.RunAsync(owner);
                try
                {
                    await fullscreen.OperationTask;
                    var themeAccent = AccentColor(fullscreen);
                    var foreground = AccentColor(fullscreen, "FullscreenGameAccentForegroundBrush");
                    var games = fullscreen.FindControl<ListBox>("GameList")!;
                    OpenSettings(fullscreen);
                    Click(fullscreen.FindControl<Button>("AccentArtworkToggle")!);
                    fullscreen.HandleController(GamepadButton.Back);
                    fullscreen.HandleController(GamepadButton.Back);

                    SelectGame(model, games, "Alpha");
                    PumpUntil(() => fullscreen.AppliedAccentColor is not null, token);
                    Assert.True(fullscreen.ArtworkAccentActive);

                    SelectGame(model, games, "Missing");
                    PumpUntil(() => !fullscreen.ArtworkAccentActive, token);
                    Assert.Equal(themeAccent, AccentColor(fullscreen));
                    Assert.Equal(foreground, AccentColor(fullscreen, "FullscreenGameAccentForegroundBrush"));
                    Assert.DoesNotContain("artwork-accent", fullscreen.Classes);

                    SelectGame(model, games, "Alpha");
                    PumpUntil(() => fullscreen.AppliedAccentColor is not null, token);
                    SelectGame(model, games, "Broken");
                    PumpUntil(() => !fullscreen.ArtworkAccentActive, token);
                    Assert.Equal(themeAccent, AccentColor(fullscreen));
                    Assert.DoesNotContain("artwork-accent", fullscreen.Classes);
                }
                finally
                {
                    fullscreen.Close();
                    await closed;
                    owner.Close();
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Fullscreen_artwork_accents_leave_grid_static()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-fullscreen-accent-grid-");
        try
        {
            var path = Path.Combine(directory.FullName, "library.sqlite");
            var settingsRoot = Path.Combine(directory.FullName, "plugin-settings");
            var art = Directory.CreateDirectory(Path.Combine(directory.FullName, "files"));
            await SeedFullscreenGamesAsync(path, token,
                new Game(Guid.NewGuid(), "alpha", "Alpha") { IsInstalled = true, CoverImage = "files/alpha.png" });
            using var host = new PluginHost(
                PluginSurface.Desktop | PluginSurface.Fullscreen,
                settingsStore: new FilePluginSettingsStore(settingsRoot));

            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                WriteSolidPng(Path.Combine(art.FullName, "alpha.png"), Color.FromRgb(220, 40, 40));
                var model = new LibraryViewModel(path, host, ownsPlugins: false);
                var owner = new Window { Width = 1280, Height = 720 };
                var fullscreen = new FullscreenLibraryWindow(model, new SteamPlayRequest(new Opener()))
                {
                    PaletteDwell = TimeSpan.FromMilliseconds(5),
                };
                owner.Show();
                var closed = fullscreen.RunAsync(owner);
                try
                {
                    await fullscreen.OperationTask;
                    var games = fullscreen.FindControl<ListBox>("GameList")!;
                    SelectGame(model, games, "Alpha");
                    var themeAccent = AccentColor(fullscreen);
                    var foreground = AccentColor(fullscreen, "FullscreenGameAccentForegroundBrush");
                    Assert.Equal(Color.FromRgb(0xD4, 0xE4, 0xFF), themeAccent);
                    Assert.Equal(Color.FromRgb(0x11, 0x1B, 0x30), foreground);
                    OpenSettings(fullscreen);
                    Click(fullscreen.FindControl<Button>("AccentArtworkToggle")!);
                    fullscreen.HandleController(GamepadButton.Back);
                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.True(host.GetFullscreenPreferences().ArtworkAccentsEnabled);

                    Thread.Sleep(80);
                    Dispatcher.UIThread.RunJobs();
                    Assert.False(fullscreen.ArtworkAccentActive);
                    Assert.Equal(0, fullscreen.PaletteApplications);
                    Assert.DoesNotContain("artwork-accent", fullscreen.Classes);
                    Assert.Equal(themeAccent, AccentColor(fullscreen));
                    Assert.Equal(foreground, AccentColor(fullscreen, "FullscreenGameAccentForegroundBrush"));
                }
                finally
                {
                    fullscreen.Close();
                    await closed;
                    owner.Close();
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Fullscreen_artwork_accents_do_not_publish_stale_or_block_the_selection_handler()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-fullscreen-accent-stale-");
        try
        {
            var path = Path.Combine(directory.FullName, "library.sqlite");
            var settingsRoot = Path.Combine(directory.FullName, "plugin-settings");
            var art = Directory.CreateDirectory(Path.Combine(directory.FullName, "files"));
            await SeedFullscreenGamesAsync(path, token,
                new Game(Guid.NewGuid(), "alpha", "Alpha") { IsInstalled = true, CoverImage = "files/alpha.png" },
                new Game(Guid.NewGuid(), "bravo", "Bravo") { IsInstalled = true, CoverImage = "files/bravo.png" },
                new Game(Guid.NewGuid(), "charlie", "Charlie") { IsInstalled = true, CoverImage = "files/charlie.png" });
            using var host = new PluginHost(
                PluginSurface.Desktop | PluginSurface.Fullscreen,
                settingsStore: new FilePluginSettingsStore(settingsRoot));
            Assert.True(host.SetActiveFullscreenThemeId(FullscreenTheme.Ps5ishId));

            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                WriteSolidPng(Path.Combine(art.FullName, "alpha.png"), Color.FromRgb(220, 40, 40));
                WriteSolidPng(Path.Combine(art.FullName, "bravo.png"), Color.FromRgb(40, 60, 220));
                WriteSolidPng(Path.Combine(art.FullName, "charlie.png"), Color.FromRgb(40, 220, 80));
                var red = new FullscreenPalette(Color.FromRgb(220, 40, 40), Colors.White, Color.FromArgb(0x40, 220, 40, 40));
                var blue = new FullscreenPalette(Color.FromRgb(40, 60, 220), Colors.White, Color.FromArgb(0x40, 40, 60, 220));
                var green = new FullscreenPalette(Color.FromRgb(40, 220, 80), Colors.Black, Color.FromArgb(0x40, 40, 220, 80));
                var alphaStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var alphaRelease = new TaskCompletionSource<FullscreenPalette?>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                var charlieStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var charlieRelease = new TaskCompletionSource<FullscreenPalette?>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                var calls = 0;
                var model = new LibraryViewModel(path, host, ownsPlugins: false);
                var owner = new Window { Width = 1280, Height = 720 };
                var fullscreen = new FullscreenLibraryWindow(model, new SteamPlayRequest(new Opener()))
                {
                    PaletteDwell = TimeSpan.FromMilliseconds(1),
                    PaletteWarmupDelay = TimeSpan.FromSeconds(30),
                    PaletteLoaderOverride = async (row, _) =>
                    {
                        Interlocked.Increment(ref calls);
                        if (row.Name == "Alpha")
                        {
                            alphaStarted.TrySetResult();
                            return await alphaRelease.Task;
                        }

                        if (row.Name == "Charlie")
                        {
                            charlieStarted.TrySetResult();
                            return await charlieRelease.Task;
                        }

                        return row.Name == "Bravo" ? blue : null;
                    },
                };
                owner.Show();
                var closed = fullscreen.RunAsync(owner);
                try
                {
                    await fullscreen.OperationTask;
                    var games = fullscreen.FindControl<ListBox>("GameList")!;
                    OpenSettings(fullscreen);
                    Click(fullscreen.FindControl<Button>("AccentArtworkToggle")!);
                    fullscreen.HandleController(GamepadButton.Back);
                    fullscreen.HandleController(GamepadButton.Back);

                    SelectGame(model, games, "Alpha");
                    await alphaStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
                    Assert.Equal(0, fullscreen.PaletteApplications);

                    SelectGame(model, games, "Bravo");
                    PumpUntil(() => fullscreen.AppliedAccentColor == blue.Accent, token);
                    var applications = fullscreen.PaletteApplications;

                    // The superseded Alpha request now returns late; its generation is gone.
                    alphaRelease.TrySetResult(red);
                    Thread.Sleep(80);
                    Dispatcher.UIThread.RunJobs();
                    Assert.Equal(applications, fullscreen.PaletteApplications);
                    Assert.Equal(blue.Accent, fullscreen.AppliedAccentColor);

                    // A long dwell proves no palette or artwork source work runs in the handler.
                    fullscreen.PaletteDwell = TimeSpan.FromSeconds(30);
                    var callsBeforeChanges = Volatile.Read(ref calls);
                    var worst = 0d;
                    for (var index = 0; index < 30; index++)
                    {
                        var stopwatch = Stopwatch.StartNew();
                        games.SelectedIndex = index % 3;
                        stopwatch.Stop();
                        worst = Math.Max(worst, stopwatch.Elapsed.TotalMilliseconds);
                        Assert.Equal(callsBeforeChanges, Volatile.Read(ref calls));
                    }

                    Assert.True(worst < 33, $"Selection handler took {worst:F2} ms.");
                    Console.WriteLine($"artwork accent selection handler max {worst:F2} ms");

                    // Disabling while a request is in flight must win over its late result.
                    fullscreen.PaletteDwell = TimeSpan.FromMilliseconds(1);
                    SelectGame(model, games, "Bravo");
                    SelectGame(model, games, "Charlie");
                    await charlieStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
                    var applicationsBeforeDisable = fullscreen.PaletteApplications;
                    OpenSettings(fullscreen);
                    Click(fullscreen.FindControl<Button>("AccentArtworkToggle")!);
                    Assert.False(fullscreen.ArtworkAccentActive);
                    Assert.DoesNotContain("artwork-accent", fullscreen.Classes);
                    Assert.False(host.GetFullscreenPreferences().ArtworkAccentsEnabled);
                    fullscreen.HandleController(GamepadButton.Back);
                    fullscreen.HandleController(GamepadButton.Back);

                    charlieRelease.TrySetResult(green);
                    Thread.Sleep(80);
                    Dispatcher.UIThread.RunJobs();
                    Assert.Equal(applicationsBeforeDisable, fullscreen.PaletteApplications);
                    Assert.False(fullscreen.ArtworkAccentActive);
                    Assert.DoesNotContain("artwork-accent", fullscreen.Classes);
                }
                finally
                {
                    fullscreen.Close();
                    await closed;
                    owner.Close();
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static void SelectGame(LibraryViewModel model, ListBox games, string name) =>
        games.SelectedIndex = IndexOf(model, name);

    private static int IndexOf(LibraryViewModel model, string name)
    {
        for (var index = 0; index < model.Rows.Count; index++)
        {
            if (model.Rows[index].Name == name)
            {
                return index;
            }
        }

        throw new InvalidOperationException($"Game '{name}' was not found.");
    }

    private static Color AccentColor(FullscreenLibraryWindow fullscreen, string key = "FullscreenGameAccentBrush") =>
        Assert.IsAssignableFrom<ISolidColorBrush>(fullscreen.Resources[key]).Color;

    private static void OpenSettings(FullscreenLibraryWindow fullscreen)
    {
        fullscreen.HandleController(GamepadButton.Start);
        Click(fullscreen.FindControl<Button>("MainMenuSettingsButton")!);
        Assert.True(fullscreen.FindControl<Border>("SettingsOverlay")!.IsVisible);
    }

    private static void WriteSolidPng(string path, Color color, int size = 64)
    {
        using var bitmap = new RenderTargetBitmap(new PixelSize(size, size));
        using (var drawing = bitmap.CreateDrawingContext())
        {
            drawing.FillRectangle(new SolidColorBrush(color), new Rect(0, 0, size, size));
        }

        bitmap.Save(path, PngBitmapEncoderOptions.Default);
    }

    private static void WriteAchievementDocument(
        string libraryDirectory,
        Guid gameId,
        params JsonObject[] achievements)
    {
        var folder = Directory.CreateDirectory(Path.Combine(libraryDirectory, "achievements"));
        var array = new JsonArray();
        foreach (var achievement in achievements)
        {
            // Deep-clone so a test can rewrite the same record objects into a new document.
            array.Add(achievement.DeepClone());
        }

        File.WriteAllText(
            Path.Combine(folder.FullName, gameId.ToString("D") + ".json"),
            new JsonObject
            {
                ["version"] = 1,
                ["provider"] = "Test achievements",
                ["achievements"] = array,
            }.ToJsonString());
    }

    private static JsonObject AchievementRecord(
        string id,
        string name,
        bool unlocked,
        DateTimeOffset? unlockedAt = null,
        string? description = null,
        string? icon = null,
        int? current = null,
        int? total = null)
    {
        var record = new JsonObject
        {
            ["id"] = id,
            ["name"] = name,
            ["unlocked"] = unlocked,
        };
        if (unlocked)
        {
            record["unlockedAt"] = (unlockedAt ?? DateTimeOffset.UtcNow).ToString("O");
        }

        if (description is not null)
        {
            record["description"] = description;
        }

        if (icon is not null)
        {
            record["icon"] = icon;
        }

        if (current is not null && total is not null)
        {
            record["progress"] = new JsonObject { ["current"] = current, ["total"] = total };
        }

        return record;
    }

    private static Button[] Achievements(FullscreenLibraryWindow fullscreen) =>
        fullscreen.FindControl<StackPanel>("AchievementRows")!.Children.OfType<Button>().ToArray();

    private static string[] AchievementTexts(Button row) =>
        row.GetLogicalDescendants().OfType<TextBlock>()
            .Select(text => text.Text ?? string.Empty)
            .ToArray();

    [Theory]
    [InlineData(ThemePackDefaults.DefaultFullscreenThemeId)]
    [InlineData(FullscreenTheme.Ps5ishId)]
    [InlineData(FullscreenTheme.CompactId)]
    public async Task Captures_action_requires_items_and_gallery_restores_the_same_game(string themeId)
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-captures-gallery-");
        try
        {
            var path = Path.Combine(directory.FullName, "library.sqlite");
            var captureGameId = Guid.NewGuid();
            var emptyGameId = Guid.NewGuid();
            await SeedFullscreenGamesAsync(path, token,
                new Game(captureGameId, "local-capture", "Alpha Capture") { IsInstalled = true },
                new Game(emptyGameId, "local-empty", "Zulu Empty") { IsInstalled = true });

            var network = new CountingHandler();
            using var client = new HttpClient(network);
            using var host = new PluginHost(PluginSurface.Desktop | PluginSurface.Fullscreen);
            var provider = new LocalCaptureProvider(directory.FullName);
            Assert.True(host.RegisterBuiltIn(provider));
            Assert.True(host.RegisterBuiltIn(new ProtonDbPlugin(client)));
            Assert.True(host.SetActiveFullscreenThemeId(themeId));

            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                var captureDirectory = Directory.CreateDirectory(Path.Combine(
                    directory.FullName, "captures", captureGameId.ToString("D")));
                for (var index = 0; index < 14; index++)
                {
                    var file = Path.Combine(captureDirectory.FullName, $"capture-{index:D2}.png");
                    WriteSolidPng(file, Colors.DarkSlateBlue, 48);
                    File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(-index));
                }

                var owner = new Window { Width = 1600, Height = 900 };
                var fullscreen = new FullscreenLibraryWindow(
                    new LibraryViewModel(path, host, ownsPlugins: false), new SteamPlayRequest(new Opener()));
                owner.Show();
                var closed = fullscreen.RunAsync(owner);
                try
                {
                    await fullscreen.OperationTask;
                    Assert.Equal(0, provider.ScanCount);
                    var games = fullscreen.FindControl<ListBox>("GameList")!;
                    Assert.Equal("Alpha Capture", Assert.IsType<LibraryRow>(games.SelectedItem).Name);

                    await OpenGameDetailsAsync(fullscreen);
                    var details = fullscreen.FindControl<ScrollViewer>("DetailsPanel")!;
                    Assert.True(details.IsVisible);
                    var captures = fullscreen.FindControl<Button>("CapturesButton")!;
                    if (themeId == ThemePackDefaults.DefaultFullscreenThemeId)
                    {
                        // Grid has no dedicated Game Details view, so the action stays absent.
                        Assert.False(captures.IsVisible);
                        fullscreen.HandleController(GamepadButton.Back);
                        games.SelectedIndex = 1;
                        await OpenGameDetailsAsync(fullscreen);
                        Assert.False(fullscreen.FindControl<Button>("CapturesButton")!.IsVisible);
                        fullscreen.HandleController(GamepadButton.Back);
                        return;
                    }

                    Assert.True(captures.IsVisible);
                    Click(captures);
                    await fullscreen.CapturesTask;
                    var overlay = fullscreen.FindControl<Border>("CapturesOverlay")!;
                    Assert.True(overlay.IsVisible);
                    var cards = Captures(fullscreen);
                    Assert.Equal(CapturePageLimits.DefaultPageSize, cards.Length);
                    Assert.Contains("Page 1 of 2", fullscreen.FindControl<TextBlock>("CapturesPageText")!.Text);
                    Assert.Equal(1, fullscreen.CapturePageLoadCount);
                    var firstImage = cards[0].GetLogicalDescendants().OfType<Image>().Single();
                    await WaitForArtworkAsync(firstImage, token);
                    Assert.NotNull(firstImage.Source);

                    var next = fullscreen.FindControl<Button>("CapturesNextButton")!;
                    var previous = fullscreen.FindControl<Button>("CapturesPreviousButton")!;
                    Assert.True(next.IsEnabled);
                    Assert.False(previous.IsEnabled);

                    // A file added before the cursor anchor changes the revision; Next
                    // rewinds to the first page instead of mislabelling a restart.
                    var addedCapture = Path.Combine(captureDirectory.FullName, "capture-new.png");
                    WriteSolidPng(addedCapture, Colors.SeaGreen, 48);
                    File.SetLastWriteTimeUtc(addedCapture, DateTime.UtcNow.AddMinutes(1));
                    Click(next);
                    await fullscreen.CapturesTask;
                    Assert.Equal(2, fullscreen.CapturePageLoadCount);
                    Assert.Contains("Page 1 of 2", fullscreen.FindControl<TextBlock>("CapturesPageText")!.Text);
                    Assert.Contains("Captures changed", fullscreen.FindControl<TextBlock>("CapturesStatusText")!.Text);
                    Assert.Equal(CapturePageLimits.DefaultPageSize, Captures(fullscreen).Length);

                    Click(next);
                    await fullscreen.CapturesTask;
                    cards = Captures(fullscreen);
                    Assert.Equal(3, cards.Length);
                    Assert.Contains("Page 2 of 2", fullscreen.FindControl<TextBlock>("CapturesPageText")!.Text);
                    Assert.False(next.IsEnabled);
                    Assert.True(previous.IsEnabled);
                    Click(previous);
                    await fullscreen.CapturesTask;
                    cards = Captures(fullscreen);
                    Assert.Equal(CapturePageLimits.DefaultPageSize, cards.Length);

                    // Down from the last card reaches the enabled navigation row and Up
                    // returns to the cards instead of trapping focus on a button.
                    cards[^1].Focus();
                    fullscreen.HandleController(GamepadButton.Down);
                    Assert.Same(next, fullscreen.FocusManager!.GetFocusedElement());
                    fullscreen.HandleController(GamepadButton.Up);
                    Assert.Contains(fullscreen.FocusManager.GetFocusedElement(), cards.Cast<Control>());

                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(overlay.IsVisible);
                    Assert.True(details.IsVisible);
                    Assert.Equal(captureGameId, Assert.IsType<LibraryRow>(games.SelectedItem).Id);
                    Assert.Same(captures, fullscreen.FocusManager!.GetFocusedElement());
                    Assert.Equal(0, network.RequestCount);

                    fullscreen.HandleController(GamepadButton.Back);
                    games.SelectedIndex = 1;
                    await OpenGameDetailsAsync(fullscreen);
                    Assert.False(fullscreen.FindControl<Button>("CapturesButton")!.IsVisible);
                }
                finally
                {
                    fullscreen.Close();
                    await closed;
                    owner.Close();
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Captures_gallery_refreshes_by_revision_and_shows_an_honest_empty_state()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-captures-refresh-");
        try
        {
            var path = Path.Combine(directory.FullName, "library.sqlite");
            var gameId = Guid.NewGuid();
            await SeedFullscreenGamesAsync(path, token,
                new Game(gameId, "local-capture", "Alpha Capture") { IsInstalled = true });
            using var host = new PluginHost(PluginSurface.Desktop | PluginSurface.Fullscreen);
            Assert.True(host.RegisterBuiltIn(new LocalCaptureProvider(directory.FullName)));
            Assert.True(host.SetActiveFullscreenThemeId(FullscreenTheme.Ps5ishId));

            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                var captureDirectory = Directory.CreateDirectory(Path.Combine(
                    directory.FullName, "captures", gameId.ToString("D")));
                for (var index = 0; index < 2; index++)
                {
                    var file = Path.Combine(captureDirectory.FullName, $"capture-{index:D2}.png");
                    WriteSolidPng(file, Colors.DarkSlateBlue, 48);
                    File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(-index));
                }

                var owner = new Window { Width = 1600, Height = 900 };
                var fullscreen = new FullscreenLibraryWindow(
                    new LibraryViewModel(path, host, ownsPlugins: false), new SteamPlayRequest(new Opener()));
                owner.Show();
                var closed = fullscreen.RunAsync(owner);
                try
                {
                    await fullscreen.OperationTask;
                    await OpenGameDetailsAsync(fullscreen);
                    Click(fullscreen.FindControl<Button>("CapturesButton")!);
                    await fullscreen.CapturesTask;
                    var next = fullscreen.FindControl<Button>("CapturesNextButton")!;
                    var previous = fullscreen.FindControl<Button>("CapturesPreviousButton")!;
                    Assert.Equal(2, Captures(fullscreen).Length);
                    Assert.Contains("Page 1 of 1", fullscreen.FindControl<TextBlock>("CapturesPageText")!.Text);
                    Assert.False(next.IsEnabled);
                    Assert.False(previous.IsEnabled);
                    var firstRevision = fullscreen.CaptureRevision;
                    Assert.False(string.IsNullOrWhiteSpace(firstRevision));

                    var added = Path.Combine(captureDirectory.FullName, "capture-02.png");
                    WriteSolidPng(added, Colors.SeaGreen, 48);
                    Click(fullscreen.FindControl<Button>("CapturesRefreshButton")!);
                    await fullscreen.CapturesTask;
                    Assert.Equal(3, Captures(fullscreen).Length);
                    Assert.NotEqual(firstRevision, fullscreen.CaptureRevision);

                    foreach (var file in Directory.EnumerateFiles(captureDirectory.FullName))
                    {
                        File.Delete(file);
                    }

                    Click(fullscreen.FindControl<Button>("CapturesRefreshButton")!);
                    await fullscreen.CapturesTask;
                    Assert.Empty(Captures(fullscreen));
                    var empty = fullscreen.FindControl<TextBlock>("CapturesEmptyText")!;
                    Assert.True(empty.IsVisible);
                    Assert.Contains("No captures for this game yet", empty.Text);
                    Assert.False(next.IsEnabled);
                    Assert.False(previous.IsEnabled);

                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(fullscreen.FindControl<Border>("CapturesOverlay")!.IsVisible);
                }
                finally
                {
                    fullscreen.Close();
                    await closed;
                    owner.Close();
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Captures_provider_failure_is_isolated_and_back_restores_the_game()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-captures-broken-");
        try
        {
            var path = Path.Combine(directory.FullName, "library.sqlite");
            var gameId = Guid.NewGuid();
            await SeedFullscreenGamesAsync(path, token,
                new Game(gameId, "local-capture", "Alpha Capture") { IsInstalled = true });
            using var host = new PluginHost(PluginSurface.Desktop | PluginSurface.Fullscreen);
            Assert.True(host.RegisterBuiltIn(new BrokenCaptureProvider()));
            Assert.True(host.SetActiveFullscreenThemeId(FullscreenTheme.Ps5ishId));

            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                var owner = new Window { Width = 1600, Height = 900 };
                var fullscreen = new FullscreenLibraryWindow(
                    new LibraryViewModel(path, host, ownsPlugins: false), new SteamPlayRequest(new Opener()));
                owner.Show();
                var closed = fullscreen.RunAsync(owner);
                try
                {
                    await fullscreen.OperationTask;
                    await OpenGameDetailsAsync(fullscreen);
                    var games = fullscreen.FindControl<ListBox>("GameList")!;
                    var details = fullscreen.FindControl<ScrollViewer>("DetailsPanel")!;
                    var captures = fullscreen.FindControl<Button>("CapturesButton")!;
                    Assert.True(captures.IsVisible);
                    Click(captures);
                    await fullscreen.CapturesTask;
                    var overlay = fullscreen.FindControl<Border>("CapturesOverlay")!;
                    Assert.True(overlay.IsVisible);
                    Assert.Empty(Captures(fullscreen));
                    Assert.Contains("could not be loaded", fullscreen.FindControl<TextBlock>("CapturesEmptyText")!.Text);
                    Assert.Same(fullscreen.FindControl<Button>("CloseCapturesButton"),
                        fullscreen.FocusManager!.GetFocusedElement());

                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(overlay.IsVisible);
                    Assert.True(details.IsVisible);
                    Assert.Equal(gameId, Assert.IsType<LibraryRow>(games.SelectedItem).Id);
                    Assert.Same(captures, fullscreen.FocusManager.GetFocusedElement());
                }
                finally
                {
                    fullscreen.Close();
                    await closed;
                    owner.Close();
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(ThemePackDefaults.DefaultFullscreenThemeId)]
    [InlineData(FullscreenTheme.Ps5ishId)]
    [InlineData(FullscreenTheme.CompactId)]
    public async Task Achievements_action_requires_items_and_view_restores_the_same_game(string themeId)
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-achievements-gallery-");
        try
        {
            var path = Path.Combine(directory.FullName, "library.sqlite");
            var achievementGameId = Guid.NewGuid();
            var emptyGameId = Guid.NewGuid();
            await SeedFullscreenGamesAsync(path, token,
                new Game(achievementGameId, "local-achievement", "Alpha Achievements") { IsInstalled = true },
                new Game(emptyGameId, "local-empty", "Zulu Empty") { IsInstalled = true });

            var network = new CountingHandler();
            using var client = new HttpClient(network);
            using var host = new PluginHost(PluginSurface.Desktop | PluginSurface.Fullscreen);
            var provider = new LocalAchievementProvider(directory.FullName);
            Assert.True(host.RegisterBuiltIn(provider));
            Assert.True(host.RegisterBuiltIn(new ProtonDbPlugin(client)));
            Assert.True(host.SetActiveFullscreenThemeId(themeId));

            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                var achievementsDirectory = Directory.CreateDirectory(Path.Combine(
                    directory.FullName, "achievements"));
                foreach (var icon in new[] { "icon-new.png", "icon-mid.png", "icon-old.png" })
                {
                    WriteSolidPng(Path.Combine(achievementsDirectory.FullName, icon), Colors.Goldenrod, 32);
                }

                var now = DateTimeOffset.UtcNow;
                var records = new List<JsonObject>
                {
                    AchievementRecord("unlock-new", "Newest unlocked", unlocked: true, now,
                        description: "Newest achievement.", icon: "icon-new.png"),
                    AchievementRecord("unlock-mid", "Middle unlocked", unlocked: true, now.AddHours(-1),
                        icon: "icon-mid.png"),
                    AchievementRecord("unlock-old", "First unlocked", unlocked: true, now.AddHours(-2),
                        icon: "icon-old.png"),
                    AchievementRecord("locked-near", "Nearly done", unlocked: false,
                        description: "Almost there.", current: 8, total: 10),
                    AchievementRecord("locked-half", "Half done", unlocked: false, current: 5, total: 10),
                };
                for (var index = 0; index < 20; index++)
                {
                    records.Add(AchievementRecord($"locked-{index:D2}", $"Locked {index:D2}", unlocked: false));
                }

                WriteAchievementDocument(directory.FullName, achievementGameId, records.ToArray());

                var owner = new Window { Width = 1600, Height = 900 };
                var fullscreen = new FullscreenLibraryWindow(
                    new LibraryViewModel(path, host, ownsPlugins: false), new SteamPlayRequest(new Opener()));
                owner.Show();
                var closed = fullscreen.RunAsync(owner);
                try
                {
                    await fullscreen.OperationTask;
                    Assert.Equal(0, provider.ScanCount);
                    var games = fullscreen.FindControl<ListBox>("GameList")!;
                    Assert.Equal("Alpha Achievements", Assert.IsType<LibraryRow>(games.SelectedItem).Name);

                    await OpenGameDetailsAsync(fullscreen);
                    var details = fullscreen.FindControl<ScrollViewer>("DetailsPanel")!;
                    Assert.True(details.IsVisible);
                    var achievements = fullscreen.FindControl<Button>("AchievementsButton")!;
                    if (themeId == ThemePackDefaults.DefaultFullscreenThemeId)
                    {
                        // Grid has no dedicated Game Details view, so the action stays absent.
                        Assert.False(achievements.IsVisible);
                        fullscreen.HandleController(GamepadButton.Back);
                        games.SelectedIndex = 1;
                        await OpenGameDetailsAsync(fullscreen);
                        Assert.False(fullscreen.FindControl<Button>("AchievementsButton")!.IsVisible);
                        fullscreen.HandleController(GamepadButton.Back);
                        return;
                    }

                    Assert.True(achievements.IsVisible);
                    Click(achievements);
                    await fullscreen.AchievementsTask;
                    var overlay = fullscreen.FindControl<Border>("AchievementsOverlay")!;
                    Assert.True(overlay.IsVisible);
                    var rows = Achievements(fullscreen);
                    Assert.Equal(AchievementPageLimits.DefaultPageSize, rows.Length);
                    Assert.Contains("Page 1 of 2", fullscreen.FindControl<TextBlock>("AchievementsPageText")!.Text);
                    Assert.Contains("Test achievements",
                        fullscreen.FindControl<TextBlock>("AchievementsProviderText")!.Text);
                    Assert.Equal(1, fullscreen.AchievementPageLoadCount);

                    var newest = AchievementTexts(rows[0]);
                    Assert.Contains("Newest unlocked", newest);
                    Assert.Contains(newest, text => text.StartsWith("Unlocked", StringComparison.Ordinal));
                    Assert.Contains("Newest achievement.", newest);
                    var nearly = AchievementTexts(rows[3]);
                    Assert.Contains("Nearly done", nearly);
                    Assert.Contains("8 / 10 \u00b7 80%", nearly);
                    var half = AchievementTexts(rows[4]);
                    Assert.Contains("Half done", half);
                    Assert.Contains("5 / 10 \u00b7 50%", half);

                    var firstImage = rows[0].GetLogicalDescendants().OfType<Image>().Single();
                    await WaitForArtworkAsync(firstImage, token);
                    Assert.NotNull(firstImage.Source);
                    Assert.Equal("Newest unlocked",
                        fullscreen.FindControl<TextBlock>("AchievementDetailTitle")!.Text);
                    Assert.Contains("Newest achievement.",
                        fullscreen.FindControl<TextBlock>("AchievementDetailText")!.Text);
                    var detailImage = fullscreen.FindControl<Image>("AchievementDetailImage")!;
                    await WaitForArtworkAsync(detailImage, token);
                    Assert.NotNull(detailImage.Source);

                    var next = fullscreen.FindControl<Button>("AchievementsNextButton")!;
                    var previous = fullscreen.FindControl<Button>("AchievementsPreviousButton")!;
                    Assert.True(next.IsEnabled);
                    Assert.False(previous.IsEnabled);
                    Click(next);
                    await fullscreen.AchievementsTask;
                    rows = Achievements(fullscreen);
                    Assert.Equal(5, rows.Length);
                    Assert.Contains("Page 2 of 2", fullscreen.FindControl<TextBlock>("AchievementsPageText")!.Text);
                    Assert.False(next.IsEnabled);
                    Assert.True(previous.IsEnabled);
                    Click(previous);
                    await fullscreen.AchievementsTask;
                    rows = Achievements(fullscreen);
                    Assert.Equal(AchievementPageLimits.DefaultPageSize, rows.Length);

                    // A document change before the cursor anchor must rewind to page one
                    // instead of relabelling a stale slice.
                    records.Add(AchievementRecord("unlock-added", "Newest added", unlocked: true,
                        now.AddMinutes(5), icon: "icon-new.png"));
                    WriteAchievementDocument(directory.FullName, achievementGameId, records.ToArray());
                    Click(next);
                    await fullscreen.AchievementsTask;
                    Assert.Equal(4, fullscreen.AchievementPageLoadCount);
                    Assert.Contains("Achievements changed",
                        fullscreen.FindControl<TextBlock>("AchievementsStatusText")!.Text);
                    Assert.Contains("Page 1 of 2",
                        fullscreen.FindControl<TextBlock>("AchievementsPageText")!.Text);
                    rows = Achievements(fullscreen);
                    Assert.Equal(AchievementPageLimits.DefaultPageSize, rows.Length);
                    Assert.Contains("Newest added", AchievementTexts(rows[0]));

                    rows[^1].Focus();
                    fullscreen.HandleController(GamepadButton.Down);
                    Assert.Same(next, fullscreen.FocusManager!.GetFocusedElement());
                    fullscreen.HandleController(GamepadButton.Up);
                    Assert.Same(rows[^1], fullscreen.FocusManager.GetFocusedElement());

                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(overlay.IsVisible);
                    Assert.True(details.IsVisible);
                    Assert.Equal(achievementGameId, Assert.IsType<LibraryRow>(games.SelectedItem).Id);
                    Assert.Same(achievements, fullscreen.FocusManager!.GetFocusedElement());
                    Assert.Equal(0, network.RequestCount);

                    fullscreen.HandleController(GamepadButton.Back);
                    games.SelectedIndex = 1;
                    await OpenGameDetailsAsync(fullscreen);
                    Assert.False(fullscreen.FindControl<Button>("AchievementsButton")!.IsVisible);
                }
                finally
                {
                    fullscreen.Close();
                    await closed;
                    owner.Close();
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Achievements_view_refreshes_by_revision_and_shows_an_honest_empty_state()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-achievements-refresh-");
        try
        {
            var path = Path.Combine(directory.FullName, "library.sqlite");
            var gameId = Guid.NewGuid();
            await SeedFullscreenGamesAsync(path, token,
                new Game(gameId, "local-achievement", "Alpha Achievements") { IsInstalled = true });
            using var host = new PluginHost(PluginSurface.Desktop | PluginSurface.Fullscreen);
            Assert.True(host.RegisterBuiltIn(new LocalAchievementProvider(directory.FullName)));
            Assert.True(host.SetActiveFullscreenThemeId(FullscreenTheme.Ps5ishId));

            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                WriteAchievementDocument(directory.FullName, gameId,
                    AchievementRecord("first", "First", unlocked: false),
                    AchievementRecord("second", "Second", unlocked: false));

                var owner = new Window { Width = 1600, Height = 900 };
                var fullscreen = new FullscreenLibraryWindow(
                    new LibraryViewModel(path, host, ownsPlugins: false), new SteamPlayRequest(new Opener()));
                owner.Show();
                var closed = fullscreen.RunAsync(owner);
                try
                {
                    await fullscreen.OperationTask;
                    await OpenGameDetailsAsync(fullscreen);
                    Click(fullscreen.FindControl<Button>("AchievementsButton")!);
                    await fullscreen.AchievementsTask;
                    var next = fullscreen.FindControl<Button>("AchievementsNextButton")!;
                    var previous = fullscreen.FindControl<Button>("AchievementsPreviousButton")!;
                    Assert.Equal(2, Achievements(fullscreen).Length);
                    Assert.Contains("Page 1 of 1", fullscreen.FindControl<TextBlock>("AchievementsPageText")!.Text);
                    Assert.False(next.IsEnabled);
                    Assert.False(previous.IsEnabled);
                    var firstRevision = fullscreen.AchievementRevision;
                    Assert.False(string.IsNullOrWhiteSpace(firstRevision));

                    WriteAchievementDocument(directory.FullName, gameId,
                        AchievementRecord("first", "First", unlocked: false),
                        AchievementRecord("second", "Second", unlocked: false),
                        AchievementRecord("third", "Third", unlocked: false));
                    Click(fullscreen.FindControl<Button>("AchievementsRefreshButton")!);
                    await fullscreen.AchievementsTask;
                    Assert.Equal(3, Achievements(fullscreen).Length);
                    Assert.NotEqual(firstRevision, fullscreen.AchievementRevision);

                    WriteAchievementDocument(directory.FullName, gameId);
                    Click(fullscreen.FindControl<Button>("AchievementsRefreshButton")!);
                    await fullscreen.AchievementsTask;
                    Assert.Empty(Achievements(fullscreen));
                    var empty = fullscreen.FindControl<TextBlock>("AchievementsEmptyText")!;
                    Assert.True(empty.IsVisible);
                    Assert.Contains("No achievements for this game yet", empty.Text);
                    Assert.False(next.IsEnabled);
                    Assert.False(previous.IsEnabled);

                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(fullscreen.FindControl<Border>("AchievementsOverlay")!.IsVisible);
                }
                finally
                {
                    fullscreen.Close();
                    await closed;
                    owner.Close();
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Achievements_provider_failure_is_isolated_and_back_restores_the_game()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-achievements-broken-");
        try
        {
            var path = Path.Combine(directory.FullName, "library.sqlite");
            var gameId = Guid.NewGuid();
            await SeedFullscreenGamesAsync(path, token,
                new Game(gameId, "local-achievement", "Alpha Achievements") { IsInstalled = true });
            using var host = new PluginHost(PluginSurface.Desktop | PluginSurface.Fullscreen);
            Assert.True(host.RegisterBuiltIn(new BrokenAchievementProvider()));
            Assert.True(host.SetActiveFullscreenThemeId(FullscreenTheme.Ps5ishId));

            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                var owner = new Window { Width = 1600, Height = 900 };
                var fullscreen = new FullscreenLibraryWindow(
                    new LibraryViewModel(path, host, ownsPlugins: false), new SteamPlayRequest(new Opener()));
                owner.Show();
                var closed = fullscreen.RunAsync(owner);
                try
                {
                    await fullscreen.OperationTask;
                    await OpenGameDetailsAsync(fullscreen);
                    var games = fullscreen.FindControl<ListBox>("GameList")!;
                    var details = fullscreen.FindControl<ScrollViewer>("DetailsPanel")!;
                    var achievements = fullscreen.FindControl<Button>("AchievementsButton")!;
                    Assert.True(achievements.IsVisible);
                    Click(achievements);
                    await fullscreen.AchievementsTask;
                    var overlay = fullscreen.FindControl<Border>("AchievementsOverlay")!;
                    Assert.True(overlay.IsVisible);
                    Assert.Empty(Achievements(fullscreen));
                    Assert.Contains("could not be loaded",
                        fullscreen.FindControl<TextBlock>("AchievementsEmptyText")!.Text);
                    Assert.Same(fullscreen.FindControl<Button>("CloseAchievementsButton"),
                        fullscreen.FocusManager!.GetFocusedElement());

                    // Refresh is the advertised retry path and must not turn the failure into
                    // a false "no achievements" claim while the provider is still failing.
                    Click(fullscreen.FindControl<Button>("AchievementsRefreshButton")!);
                    await fullscreen.AchievementsTask;
                    var empty = fullscreen.FindControl<TextBlock>("AchievementsEmptyText")!;
                    Assert.Contains("could not be loaded", empty.Text);
                    Assert.DoesNotContain("No achievements", empty.Text);

                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(overlay.IsVisible);
                    Assert.True(details.IsVisible);
                    Assert.Equal(gameId, Assert.IsType<LibraryRow>(games.SelectedItem).Id);
                    Assert.Same(achievements, fullscreen.FocusManager.GetFocusedElement());
                }
                finally
                {
                    fullscreen.Close();
                    await closed;
                    owner.Close();
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(ThemePackDefaults.DefaultFullscreenThemeId)]
    [InlineData(FullscreenTheme.Ps5ishId)]
    [InlineData(FullscreenTheme.CompactId)]
    public async Task Patch_notes_section_is_off_by_default_and_loads_only_on_explicit_details(string themeId)
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-patch-notes-");
        try
        {
            var path = Path.Combine(directory.FullName, "library.sqlite");
            var steamGameId = Guid.NewGuid();
            await SeedFullscreenGamesAsync(path, token,
                new Game(steamGameId, "220", "Alpha Steam Game")
                {
                    PluginId = StoreCatalog.SteamPluginId,
                    IsInstalled = true,
                },
                new Game(Guid.NewGuid(), "local", "Zulu Local Game") { IsInstalled = true });

            var settings = new InMemoryPluginSettingsStore();
            var handler = new SteamNewsHandler();
            using var client = new HttpClient(handler);
            using var host = new PluginHost(PluginSurface.Desktop | PluginSurface.Fullscreen, null, settings);
            Assert.True(host.RegisterBuiltIn(new SteamPatchNotesProvider(client, settings)));
            Assert.True(host.SetActiveFullscreenThemeId(themeId));

            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                var owner = new Window { Width = 1600, Height = 900 };
                var fullscreen = new FullscreenLibraryWindow(
                    new LibraryViewModel(path, host, ownsPlugins: false), new SteamPlayRequest(new Opener()));
                owner.Show();
                var closed = fullscreen.RunAsync(owner);
                try
                {
                    await fullscreen.OperationTask;
                    var games = fullscreen.FindControl<ListBox>("GameList")!;
                    var details = fullscreen.FindControl<ScrollViewer>("DetailsPanel")!;
                    var section = fullscreen.FindControl<Border>("PatchNotesSection")!;
                    Assert.Equal(0, handler.RequestCount);

                    // Off by default: opening details makes no request and shows no section.
                    await OpenGameDetailsAsync(fullscreen);
                    await fullscreen.PatchNotesTask;
                    Assert.True(details.IsVisible);
                    Assert.False(section.IsVisible);
                    Assert.Equal(0, handler.RequestCount);
                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(details.IsVisible);

                    Click(fullscreen.FindControl<Button>("MainMenuButton")!);
                    Click(fullscreen.FindControl<Button>("MainMenuSettingsButton")!);
                    var toggle = fullscreen.FindControl<Button>("SteamNewsToggle")!;
                    Assert.Equal("Online patch notes: Off", toggle.Content);
                    Click(toggle);
                    Assert.Equal("Online patch notes: On", toggle.Content);
                    Assert.Equal("true",
                        settings.Get(PluginHost.HostStatePluginId, SteamPatchNotesProvider.EnabledSettingKey));
                    fullscreen.HandleController(GamepadButton.Back);
                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(fullscreen.FindControl<Border>("MainMenuOverlay")!.IsVisible);
                    Assert.Equal(0, handler.RequestCount);

                    // Selection, tiles, hero and search never trigger a request.
                    games.SelectedIndex = 1;
                    await fullscreen.OperationTask;
                    games.SelectedIndex = 0;
                    await fullscreen.OperationTask;
                    Click(fullscreen.FindControl<Button>("SearchButton")!);
                    fullscreen.SearchTextEntry.Input!.Text = "Alpha";
                    Click(fullscreen.SearchTextEntry.ApplyKey!);
                    await fullscreen.OperationTask;
                    Assert.Equal(0, handler.RequestCount);
                    Click(fullscreen.FindControl<Button>("SearchButton")!);
                    Click(fullscreen.SearchTextEntry.ClearKey!);
                    Click(fullscreen.SearchTextEntry.ApplyKey!);
                    await fullscreen.OperationTask;
                    Assert.Equal(0, handler.RequestCount);
                    Assert.Equal(steamGameId, Assert.IsType<LibraryRow>(games.SelectedItem).Id);

                    games.SelectedIndex = 1;
                    await OpenGameDetailsAsync(fullscreen);
                    await fullscreen.PatchNotesTask;
                    Assert.True(details.IsVisible);
                    Assert.False(section.IsVisible);
                    Assert.Equal(0, handler.RequestCount);
                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(details.IsVisible);
                    games.SelectedIndex = 0;

                    await OpenGameDetailsAsync(fullscreen);
                    await fullscreen.PatchNotesTask;
                    Assert.True(details.IsVisible);
                    Assert.True(section.IsVisible);
                    Assert.Equal(1, handler.RequestCount);
                    var rows = PatchNotes(fullscreen);
                    Assert.Equal(GameSupplementLimits.DisplayedItems, rows.Length);
                    Assert.Contains("Steam patch 1", rows[0]);
                    Assert.Contains("Steam", rows[0]);
                    Assert.DoesNotContain("<script>", string.Join(" ", rows), StringComparison.OrdinalIgnoreCase);
                    Assert.Contains("Steam",
                        fullscreen.FindControl<TextBlock>("PatchNotesStatusText")!.Text);

                    handler.TitlePrefix = "Refreshed";
                    Click(fullscreen.FindControl<Button>("PatchNotesRefreshButton")!);
                    await fullscreen.PatchNotesTask;
                    Assert.Equal(2, handler.RequestCount);
                    Assert.Contains("Refreshed patch", PatchNotes(fullscreen)[0]);

                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(details.IsVisible);
                    Assert.False(section.IsVisible);
                    Assert.Same(games, fullscreen.FocusManager!.GetFocusedElement());
                }
                finally
                {
                    fullscreen.Close();
                    await closed;
                    owner.Close();
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Patch_notes_refresh_keeps_last_known_with_age_then_reports_unavailable()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-patch-notes-stale-");
        try
        {
            var path = Path.Combine(directory.FullName, "library.sqlite");
            await SeedFullscreenGamesAsync(path, token,
                new Game(Guid.NewGuid(), "220", "Alpha Steam Game")
                {
                    PluginId = StoreCatalog.SteamPluginId,
                    IsInstalled = true,
                },
                new Game(Guid.NewGuid(), "999", "Beta Steam Game")
                {
                    PluginId = StoreCatalog.SteamPluginId,
                    IsInstalled = true,
                });

            var settings = new InMemoryPluginSettingsStore();
            settings.Set(PluginHost.HostStatePluginId, SteamPatchNotesProvider.EnabledSettingKey, "true");
            var handler = new SteamNewsHandler();
            using var client = new HttpClient(handler);
            using var host = new PluginHost(PluginSurface.Desktop | PluginSurface.Fullscreen, null, settings);
            Assert.True(host.RegisterBuiltIn(new SteamPatchNotesProvider(client, settings)));
            Assert.True(host.SetActiveFullscreenThemeId(FullscreenTheme.Ps5ishId));

            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                var owner = new Window { Width = 1600, Height = 900 };
                var fullscreen = new FullscreenLibraryWindow(
                    new LibraryViewModel(path, host, ownsPlugins: false), new SteamPlayRequest(new Opener()));
                owner.Show();
                var closed = fullscreen.RunAsync(owner);
                try
                {
                    await fullscreen.OperationTask;
                    var games = fullscreen.FindControl<ListBox>("GameList")!;
                    var details = fullscreen.FindControl<ScrollViewer>("DetailsPanel")!;
                    await OpenGameDetailsAsync(fullscreen);
                    await fullscreen.PatchNotesTask;

                    var play = fullscreen.FindControl<Button>("DetailsPlayButton")!;
                    var refresh = fullscreen.FindControl<Button>("PatchNotesRefreshButton")!;
                    Assert.True(play.IsEffectivelyVisible);
                    for (var press = 0;
                         press < 4 && !ReferenceEquals(fullscreen.FocusManager!.GetFocusedElement(), refresh);
                         press++)
                    {
                        fullscreen.HandleController(GamepadButton.Right);
                    }

                    Assert.Same(refresh, fullscreen.FocusManager!.GetFocusedElement());
                    Assert.Equal(1, handler.RequestCount);
                    Assert.Equal(GameSupplementLimits.DisplayedItems, PatchNotes(fullscreen).Length);

                    handler.Fail = true;
                    fullscreen.HandleController(GamepadButton.Accept);
                    await fullscreen.PatchNotesTask;
                    Assert.Equal(2, handler.RequestCount);
                    var status = fullscreen.FindControl<TextBlock>("PatchNotesStatusText")!.Text ?? string.Empty;
                    Assert.Contains("last known", status, StringComparison.OrdinalIgnoreCase);
                    Assert.True(status.Contains("ago", StringComparison.OrdinalIgnoreCase)
                        || status.Contains("just now", StringComparison.OrdinalIgnoreCase));
                    Assert.Equal(GameSupplementLimits.DisplayedItems, PatchNotes(fullscreen).Length);

                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(details.IsVisible);
                    games.SelectedIndex = 1;
                    await OpenGameDetailsAsync(fullscreen);
                    await fullscreen.PatchNotesTask;
                    var section = fullscreen.FindControl<Border>("PatchNotesSection")!;
                    Assert.True(section.IsVisible);
                    Assert.Empty(PatchNotes(fullscreen));
                    status = fullscreen.FindControl<TextBlock>("PatchNotesStatusText")!.Text ?? string.Empty;
                    Assert.Contains("unavailable", status, StringComparison.OrdinalIgnoreCase);
                    Assert.DoesNotContain("No patch notes", status);

                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(details.IsVisible);
                    Assert.Same(games, fullscreen.FocusManager!.GetFocusedElement());
                }
                finally
                {
                    fullscreen.Close();
                    await closed;
                    owner.Close();
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(ThemePackDefaults.DefaultFullscreenThemeId)]
    [InlineData(FullscreenTheme.Ps5ishId)]
    [InlineData(FullscreenTheme.CompactId)]
    public async Task Player_count_line_is_off_by_default_and_loads_only_on_explicit_details(string themeId)
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-player-counts-");
        try
        {
            var path = Path.Combine(directory.FullName, "library.sqlite");
            var steamGameId = Guid.NewGuid();
            await SeedFullscreenGamesAsync(path, token,
                new Game(steamGameId, "220", "Alpha Steam Game")
                {
                    PluginId = StoreCatalog.SteamPluginId,
                    IsInstalled = true,
                },
                new Game(Guid.NewGuid(), "local", "Zulu Local Game") { IsInstalled = true });

            var settings = new InMemoryPluginSettingsStore();
            var handler = new SteamPlayerCountHandler();
            using var client = new HttpClient(handler);
            using var host = new PluginHost(PluginSurface.Desktop | PluginSurface.Fullscreen, null, settings);
            Assert.True(host.RegisterBuiltIn(new SteamPlayerCountProvider(client, settings)));
            Assert.True(host.SetActiveFullscreenThemeId(themeId));

            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                var owner = new Window { Width = 1600, Height = 900 };
                var fullscreen = new FullscreenLibraryWindow(
                    new LibraryViewModel(path, host, ownsPlugins: false), new SteamPlayRequest(new Opener()));
                owner.Show();
                var closed = fullscreen.RunAsync(owner);
                try
                {
                    await fullscreen.OperationTask;
                    var games = fullscreen.FindControl<ListBox>("GameList")!;
                    var details = fullscreen.FindControl<ScrollViewer>("DetailsPanel")!;
                    var section = fullscreen.FindControl<Grid>("PlayerCountSection")!;
                    Assert.Equal(0, handler.RequestCount);

                    // Off by default: opening details makes no request and shows no line.
                    await OpenGameDetailsAsync(fullscreen);
                    await fullscreen.PlayerCountTask;
                    Assert.True(details.IsVisible);
                    Assert.False(section.IsVisible);
                    Assert.Equal(0, handler.RequestCount);
                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(details.IsVisible);

                    Click(fullscreen.FindControl<Button>("MainMenuButton")!);
                    Click(fullscreen.FindControl<Button>("MainMenuSettingsButton")!);
                    var toggle = fullscreen.FindControl<Button>("SteamPlayerCountToggle")!;
                    Assert.Equal("Online player counts: Off", toggle.Content);
                    Click(toggle);
                    Assert.Equal("Online player counts: On", toggle.Content);
                    Assert.Equal("true",
                        settings.Get(PluginHost.HostStatePluginId, SteamPlayerCountProvider.EnabledSettingKey));
                    fullscreen.HandleController(GamepadButton.Back);
                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(fullscreen.FindControl<Border>("MainMenuOverlay")!.IsVisible);
                    Assert.Equal(0, handler.RequestCount);

                    // Selection, tiles, hero and search never trigger a request.
                    games.SelectedIndex = 1;
                    await fullscreen.OperationTask;
                    games.SelectedIndex = 0;
                    await fullscreen.OperationTask;
                    Click(fullscreen.FindControl<Button>("SearchButton")!);
                    fullscreen.SearchTextEntry.Input!.Text = "Alpha";
                    Click(fullscreen.SearchTextEntry.ApplyKey!);
                    await fullscreen.OperationTask;
                    Assert.Equal(0, handler.RequestCount);
                    Click(fullscreen.FindControl<Button>("SearchButton")!);
                    Click(fullscreen.SearchTextEntry.ClearKey!);
                    Click(fullscreen.SearchTextEntry.ApplyKey!);
                    await fullscreen.OperationTask;
                    Assert.Equal(0, handler.RequestCount);
                    Assert.Equal(steamGameId, Assert.IsType<LibraryRow>(games.SelectedItem).Id);

                    games.SelectedIndex = 1;
                    await OpenGameDetailsAsync(fullscreen);
                    await fullscreen.PlayerCountTask;
                    Assert.True(details.IsVisible);
                    Assert.False(section.IsVisible);
                    Assert.Equal(0, handler.RequestCount);
                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(details.IsVisible);
                    games.SelectedIndex = 0;

                    await OpenGameDetailsAsync(fullscreen);
                    await fullscreen.PlayerCountTask;
                    Assert.True(details.IsVisible);
                    Assert.True(section.IsVisible);
                    Assert.Equal(1, handler.RequestCount);
                    Assert.Contains("appid=220", handler.LastUri!.Query);
                    var text = fullscreen.FindControl<TextBlock>("PlayerCountText")!;
                    Assert.Contains("1,234 playing now", text.Text);
                    Assert.True(text.Text!.Contains("updated", StringComparison.OrdinalIgnoreCase)
                        || text.Text.Contains("just now", StringComparison.OrdinalIgnoreCase));

                    var refresh = fullscreen.FindControl<Button>("PlayerCountRefreshButton")!;
                    for (var press = 0;
                         press < 8 && !ReferenceEquals(fullscreen.FocusManager!.GetFocusedElement(), refresh);
                         press++)
                    {
                        fullscreen.HandleController(GamepadButton.Right);
                    }

                    Assert.Same(refresh, fullscreen.FocusManager!.GetFocusedElement());
                    handler.PlayerCount = 4321;
                    fullscreen.HandleController(GamepadButton.Accept);
                    await fullscreen.PlayerCountTask;
                    Assert.Equal(2, handler.RequestCount);
                    Assert.Contains("4,321 playing now", text.Text);

                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(details.IsVisible);
                    Assert.False(section.IsVisible);
                    Assert.Same(games, fullscreen.FocusManager!.GetFocusedElement());
                }
                finally
                {
                    fullscreen.Close();
                    await closed;
                    owner.Close();
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Player_count_refresh_keeps_last_known_with_age_then_reports_unavailable()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-player-counts-stale-");
        try
        {
            var path = Path.Combine(directory.FullName, "library.sqlite");
            await SeedFullscreenGamesAsync(path, token,
                new Game(Guid.NewGuid(), "220", "Alpha Steam Game")
                {
                    PluginId = StoreCatalog.SteamPluginId,
                    IsInstalled = true,
                },
                new Game(Guid.NewGuid(), "999", "Beta Steam Game")
                {
                    PluginId = StoreCatalog.SteamPluginId,
                    IsInstalled = true,
                });

            var settings = new InMemoryPluginSettingsStore();
            settings.Set(PluginHost.HostStatePluginId, SteamPlayerCountProvider.EnabledSettingKey, "true");
            var handler = new SteamPlayerCountHandler { PlayerCount = 777 };
            using var client = new HttpClient(handler);
            using var host = new PluginHost(PluginSurface.Desktop | PluginSurface.Fullscreen, null, settings);
            Assert.True(host.RegisterBuiltIn(new SteamPlayerCountProvider(client, settings)));
            Assert.True(host.SetActiveFullscreenThemeId(FullscreenTheme.Ps5ishId));

            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                var owner = new Window { Width = 1600, Height = 900 };
                var fullscreen = new FullscreenLibraryWindow(
                    new LibraryViewModel(path, host, ownsPlugins: false), new SteamPlayRequest(new Opener()));
                owner.Show();
                var closed = fullscreen.RunAsync(owner);
                try
                {
                    await fullscreen.OperationTask;
                    var games = fullscreen.FindControl<ListBox>("GameList")!;
                    var details = fullscreen.FindControl<ScrollViewer>("DetailsPanel")!;
                    var text = fullscreen.FindControl<TextBlock>("PlayerCountText")!;
                    await OpenGameDetailsAsync(fullscreen);
                    await fullscreen.PlayerCountTask;

                    var refresh = fullscreen.FindControl<Button>("PlayerCountRefreshButton")!;
                    Assert.Equal(1, handler.RequestCount);
                    Assert.Contains("777 playing now", text.Text);
                    for (var press = 0;
                         press < 8 && !ReferenceEquals(fullscreen.FocusManager!.GetFocusedElement(), refresh);
                         press++)
                    {
                        fullscreen.HandleController(GamepadButton.Right);
                    }

                    Assert.Same(refresh, fullscreen.FocusManager!.GetFocusedElement());
                    handler.Fail = true;
                    fullscreen.HandleController(GamepadButton.Accept);
                    await fullscreen.PlayerCountTask;
                    Assert.Equal(2, handler.RequestCount);
                    var stale = text.Text ?? string.Empty;
                    Assert.Contains("777 playing now", stale);
                    Assert.Contains("last known", stale, StringComparison.OrdinalIgnoreCase);
                    Assert.True(stale.Contains("ago", StringComparison.OrdinalIgnoreCase)
                        || stale.Contains("just now", StringComparison.OrdinalIgnoreCase));

                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(details.IsVisible);
                    games.SelectedIndex = 1;
                    await OpenGameDetailsAsync(fullscreen);
                    await fullscreen.PlayerCountTask;
                    Assert.True(fullscreen.FindControl<Grid>("PlayerCountSection")!.IsVisible);
                    Assert.Contains("appid=999", handler.LastUri!.Query);
                    var unavailable = text.Text ?? string.Empty;
                    Assert.Contains("Unavailable", unavailable, StringComparison.OrdinalIgnoreCase);
                    Assert.DoesNotContain("0 playing now", unavailable);
                    Assert.DoesNotContain("playing now", unavailable);

                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(details.IsVisible);
                    Assert.Same(games, fullscreen.FocusManager!.GetFocusedElement());
                }
                finally
                {
                    fullscreen.Close();
                    await closed;
                    owner.Close();
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Player_count_zero_displays_as_zero_and_a_details_reload_hides_the_line_without_a_request()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-player-counts-reload-");
        try
        {
            var path = Path.Combine(directory.FullName, "library.sqlite");
            await SeedFullscreenGamesAsync(path, token,
                new Game(Guid.NewGuid(), "220", "Alpha Steam Game")
                {
                    PluginId = StoreCatalog.SteamPluginId,
                    IsInstalled = true,
                });

            var settings = new InMemoryPluginSettingsStore();
            settings.Set(PluginHost.HostStatePluginId, SteamPlayerCountProvider.EnabledSettingKey, "true");
            var handler = new SteamPlayerCountHandler { PlayerCount = 0 };
            using var client = new HttpClient(handler);
            using var host = new PluginHost(PluginSurface.Desktop | PluginSurface.Fullscreen, null, settings);
            Assert.True(host.RegisterBuiltIn(new SteamPlayerCountProvider(client, settings)));
            Assert.True(host.RegisterBuiltIn(new RefreshDetailsPlugin()));
            Assert.True(host.SetActiveFullscreenThemeId(FullscreenTheme.Ps5ishId));

            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                var owner = new Window { Width = 1600, Height = 900 };
                var fullscreen = new FullscreenLibraryWindow(
                    new LibraryViewModel(path, host, ownsPlugins: false), new SteamPlayRequest(new Opener()));
                owner.Show();
                var closed = fullscreen.RunAsync(owner);
                try
                {
                    await fullscreen.OperationTask;
                    var games = fullscreen.FindControl<ListBox>("GameList")!;
                    var details = fullscreen.FindControl<ScrollViewer>("DetailsPanel")!;
                    var section = fullscreen.FindControl<Grid>("PlayerCountSection")!;
                    var text = fullscreen.FindControl<TextBlock>("PlayerCountText")!;
                    await OpenGameDetailsAsync(fullscreen);
                    await fullscreen.PlayerCountTask;

                    Assert.True(section.IsVisible);
                    Assert.Equal(1, handler.RequestCount);
                    Assert.Contains("appid=220", handler.LastUri!.Query);
                    Assert.Contains("0 playing now", text.Text);

                    var refreshAction = Assert.IsType<Button>(
                        Assert.Single(fullscreen.FindControl<WrapPanel>("DetailsPluginActions")!.Children));
                    for (var press = 0;
                         press < 10 && !ReferenceEquals(fullscreen.FocusManager!.GetFocusedElement(), refreshAction);
                         press++)
                    {
                        fullscreen.HandleController(GamepadButton.Right);
                    }

                    Assert.Same(refreshAction, fullscreen.FocusManager!.GetFocusedElement());
                    fullscreen.HandleController(GamepadButton.Accept);
                    await fullscreen.OperationTask;

                    // The plugin RefreshLibrary reload is not an explicit details open: it must not
                    // fetch again and must not leave a frozen-age line on screen.
                    Assert.True(details.IsVisible);
                    Assert.False(section.IsVisible);
                    Assert.Equal(1, handler.RequestCount);
                    Assert.True(string.IsNullOrEmpty(text.Text));

                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(details.IsVisible);
                    Assert.Same(games, fullscreen.FocusManager!.GetFocusedElement());
                }
                finally
                {
                    fullscreen.Close();
                    await closed;
                    owner.Close();
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Fullscreen_main_menu_switches_to_desktop_and_exit_request_closes_the_owner()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-fullscreen-exit-");
        try
        {
            var path = Path.Combine(directory.FullName, "library.sqlite");
            var database = await LibraryDatabase.OpenAsync(path, token);
            await database.WriteAsync(async session =>
            {
                await session.Games.AddAsync(new StoredGame(
                    new Game(Guid.NewGuid(), "local", "Local game") { IsInstalled = true }));
                return true;
            }, token);

            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                var model = new LibraryViewModel(path);
                var desktop = new LibraryGridView(new SteamPlayRequest(new Opener()), fullscreenPreview: true);
                var owner = new Window { Width = 1280, Height = 720, Content = desktop };
                try
                {
                    await model.LoadAsync(token);
                    owner.Show();
                    desktop.Apply(model);

                    Click(desktop.FindControl<Button>("FullscreenButton")!);
                    var switching = Assert.IsType<FullscreenLibraryWindow>(Assert.Single(owner.OwnedWindows));
                    await switching.OperationTask;
                    switching.HandleController(GamepadButton.Start);
                    Click(switching.FindControl<Button>("SwitchToDesktopButton")!);
                    await desktop.FullscreenTask;
                    Assert.False(switching.IsVisible);
                    Assert.False(switching.ExitApplicationRequested);
                    Assert.True(owner.IsVisible);

                    Click(desktop.FindControl<Button>("FullscreenButton")!);
                    var exiting = Assert.IsType<FullscreenLibraryWindow>(Assert.Single(owner.OwnedWindows));
                    await exiting.OperationTask;
                    exiting.HandleController(GamepadButton.Start);
                    Click(exiting.FindControl<Button>("ExitPlayniteButton")!);
                    Assert.True(exiting.ExitApplicationRequested);
                    await desktop.FullscreenTask;
                    Assert.False(owner.IsVisible);
                    Assert.Empty(owner.OwnedWindows);
                }
                finally
                {
                    foreach (var window in owner.OwnedWindows.ToArray())
                    {
                        window.Close();
                    }

                    owner.Close();
                    model.Dispose();
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Ps5ish_game_menu_supports_favorite_hide_details_and_plugin_commands()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-ps5ish-game-menu-");
        try
        {
            var path = Path.Combine(directory.FullName, "library.sqlite");
            var database = await LibraryDatabase.OpenAsync(path, token);
            var steamGame = new Game(Guid.NewGuid(), "220", "Half-Life 2")
            {
                PluginId = StoreCatalog.SteamPluginId,
                IsInstalled = true,
                Favorite = false,
                Hidden = false,
            };
            var localGame = new Game(Guid.NewGuid(), "local-alpha", "Local Alpha")
            {
                IsInstalled = true,
                Favorite = false,
                Hidden = false,
            };
            await database.WriteAsync(async session =>
            {
                await session.Games.AddAsync(new StoredGame(steamGame));
                await session.Games.AddAsync(new StoredGame(localGame));
                return true;
            }, token);

            var handler = new ProtonDbHandler();
            using var client = new HttpClient(handler);
            using var host = new PluginHost(PluginSurface.Desktop | PluginSurface.Fullscreen);
            Assert.True(host.RegisterBuiltIn(new SteamPlugin()));
            Assert.True(host.RegisterBuiltIn(new ProtonDbPlugin(client)));
            host.SettingsStore.Set(ProtonDbPlugin.PluginId, ProtonDbPlugin.OnlineLookupSettingKey, "true");
            Assert.True(host.SetActiveFullscreenThemeId(FullscreenTheme.Ps5ishId));

            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                var owner = new Window { Width = 1280, Height = 720 };
                var fullscreen = new FullscreenLibraryWindow(
                    new LibraryViewModel(path, host, ownsPlugins: false), new SteamPlayRequest(new Opener()));
                owner.Show();
                var closed = fullscreen.RunAsync(owner);
                try
                {
                    await fullscreen.OperationTask;
                    await fullscreen.BackdropTask;

                    var games = fullscreen.FindControl<ListBox>("GameList")!;
                    var playButton = fullscreen.FindControl<Button>("PlayButton")!;
                    var showcaseDetails = fullscreen.FindControl<Button>("ShowcaseDetailsButton")!;
                    var gameMenuButton = fullscreen.FindControl<Button>("GameMenuButton")!;
                    var gameMenuOverlay = fullscreen.FindControl<Border>("GameMenuOverlay")!;
                    var gameMenuTitle = fullscreen.FindControl<TextBlock>("GameMenuTitle")!;
                    var gameMenuSubtitle = fullscreen.FindControl<TextBlock>("GameMenuSubtitle")!;
                    var gameMenuActions = fullscreen.FindControl<StackPanel>("GameMenuActions")!;
                    var closeGameMenu = fullscreen.FindControl<Button>("CloseGameMenuButton")!;
                    var statusText = fullscreen.FindControl<TextBlock>("StatusText")!;
                    var hintText = fullscreen.FindControl<TextBlock>("ControllerHintText")!;
                    var details = fullscreen.FindControl<ScrollViewer>("DetailsPanel")!;
                    var installedPreset = fullscreen.FindControl<Button>("InstalledPresetButton")!;
                    var favoritesPreset = fullscreen.FindControl<Button>("FavoritesPresetButton")!;
                    var filterButton = fullscreen.FindControl<Button>("FilterButton")!;
                    var themeButton = fullscreen.FindControl<Button>("ThemeButton")!;

                    Assert.Equal(steamGame.Id, Assert.IsType<LibraryRow>(games.SelectedItem).Id);
                    Assert.True(gameMenuButton.IsVisible);
                    Assert.True(gameMenuButton.IsEnabled);

                    // Controller reaches GameMenuButton after ShowcaseDetailsButton and opens Game Menu.
                    games.Focus();
                    fullscreen.HandleController(GamepadButton.Down);
                    Assert.Same(playButton, fullscreen.FocusManager!.GetFocusedElement());
                    fullscreen.HandleController(GamepadButton.Right);
                    Assert.Same(showcaseDetails, fullscreen.FocusManager.GetFocusedElement());
                    fullscreen.HandleController(GamepadButton.Right);
                    Assert.Same(gameMenuButton, fullscreen.FocusManager.GetFocusedElement());
                    fullscreen.HandleController(GamepadButton.Accept);
                    await fullscreen.OperationTask;

                    Assert.True(gameMenuOverlay.IsVisible);
                    Assert.Equal("Half-Life 2", gameMenuTitle.Text);
                    Assert.Contains("Steam", gameMenuSubtitle.Text);
                    Assert.Contains("Installed", gameMenuSubtitle.Text);
                    Assert.Contains("Choose option", hintText.Text);
                    Assert.Equal(
                        ["Play", "Game details", "Add to favorites", "Hide game", "Refresh ProtonDB Rating"],
                        gameMenuActions.Children.OfType<Button>().Select(b => Assert.IsType<string>(b.Content)));
                    Assert.Same(gameMenuActions.Children[0], fullscreen.FocusManager.GetFocusedElement());

                    // Back dismisses Game Menu and restores controller hints and focus to GameList.
                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(gameMenuOverlay.IsVisible);
                    Assert.Contains("Browse", hintText.Text);
                    Assert.Same(games, fullscreen.FocusManager.GetFocusedElement());

                    // Keyboard M opens Game Menu; Escape closes it cleanly.
                    fullscreen.KeyPress(Key.M, RawInputModifiers.None, PhysicalKey.M, "m");
                    await fullscreen.OperationTask;
                    Assert.True(gameMenuOverlay.IsVisible);
                    fullscreen.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "");
                    Assert.False(gameMenuOverlay.IsVisible);
                    Assert.Same(games, fullscreen.FocusManager.GetFocusedElement());

                    // Add to favorites via controller D-pad persists to SQLite, marks desktop dirty, and filters under Favorites.
                    Click(gameMenuButton);
                    await fullscreen.OperationTask;
                    fullscreen.HandleController(GamepadButton.Down);
                    fullscreen.HandleController(GamepadButton.Down);
                    Assert.Equal("Add to favorites", Assert.IsType<Button>(fullscreen.FocusManager.GetFocusedElement()).Content);
                    fullscreen.HandleController(GamepadButton.Accept);
                    await fullscreen.OperationTask;

                    Assert.False(gameMenuOverlay.IsVisible);
                    Assert.True(fullscreen.PluginLibraryChanged);
                    Assert.Equal("Added Half-Life 2 to favorites.", statusText.Text);
                    Assert.Same(games, fullscreen.FocusManager.GetFocusedElement());
                    var storedHl2 = (await database.ReadAsync(db => db.Games.GetAsync(steamGame.Id), token))!.Value;
                    Assert.True(storedHl2.Favorite);

                    Click(favoritesPreset);
                    await fullscreen.OperationTask;
                    Assert.Equal(steamGame.Id, Assert.IsType<LibraryRow>(Assert.Single(games.Items)).Id);

                    Click(gameMenuButton);
                    await fullscreen.OperationTask;
                    var unfavoriteBtn = Assert.Single(gameMenuActions.Children.OfType<Button>(), b => Equals(b.Tag, "game-menu.favorite"));
                    Assert.Equal("Remove from favorites", unfavoriteBtn.Content);
                    Click(unfavoriteBtn);
                    await fullscreen.OperationTask;
                    Assert.Equal("Removed Half-Life 2 from favorites.", statusText.Text);
                    Assert.Empty(games.Items);
                    storedHl2 = (await database.ReadAsync(db => db.Games.GetAsync(steamGame.Id), token))!.Value;
                    Assert.False(storedHl2.Favorite);

                    // Hiding Local Alpha removes it from Installed, surfaces it under Hidden, and unhiding restores it.
                    Click(installedPreset);
                    await fullscreen.OperationTask;
                    games.Focus();
                    fullscreen.HandleController(GamepadButton.Right);
                    Assert.Equal(localGame.Id, Assert.IsType<LibraryRow>(games.SelectedItem).Id);

                    Click(gameMenuButton);
                    await fullscreen.OperationTask;
                    var hideBtn = Assert.Single(gameMenuActions.Children.OfType<Button>(), b => Equals(b.Tag, "game-menu.hidden"));
                    Assert.Equal("Hide game", hideBtn.Content);
                    Click(hideBtn);
                    await fullscreen.OperationTask;
                    Assert.Equal("Hid Local Alpha.", statusText.Text);
                    Assert.Equal(steamGame.Id, Assert.IsType<LibraryRow>(Assert.Single(games.Items)).Id);
                    var storedLocal = (await database.ReadAsync(db => db.Games.GetAsync(localGame.Id), token))!.Value;
                    Assert.True(storedLocal.Hidden);

                    await ChooseQuickFilterAsync(fullscreen, LibraryFilterMode.Hidden);
                    Assert.Equal("Filter: Hidden", filterButton.Content);
                    Assert.Equal(localGame.Id, Assert.IsType<LibraryRow>(Assert.Single(games.Items)).Id);

                    Click(gameMenuButton);
                    await fullscreen.OperationTask;
                    var unhideBtn = Assert.Single(gameMenuActions.Children.OfType<Button>(), b => Equals(b.Tag, "game-menu.hidden"));
                    Assert.Equal("Unhide game", unhideBtn.Content);
                    Click(unhideBtn);
                    await fullscreen.OperationTask;
                    Assert.Equal("Unhid Local Alpha.", statusText.Text);
                    Assert.Empty(games.Items);
                    storedLocal = (await database.ReadAsync(db => db.Games.GetAsync(localGame.Id), token))!.Value;
                    Assert.False(storedLocal.Hidden);

                    await ChooseQuickFilterAsync(fullscreen, LibraryFilterMode.Installed);
                    Assert.Equal("Filter: Installed", filterButton.Content);
                    Assert.Equal(2, games.ItemCount);
                    Assert.Equal(steamGame.Id, Assert.IsType<LibraryRow>(games.SelectedItem).Id);

                    // Run game-scoped plugin command directly from Game Menu without opening Game Details.
                    Click(gameMenuButton);
                    await fullscreen.OperationTask;
                    var refreshBtn = Assert.Single(gameMenuActions.Children.OfType<Button>(), b => Equals(b.Content, "Refresh ProtonDB Rating"));
                    Click(refreshBtn);
                    await fullscreen.OperationTask;
                    Assert.False(gameMenuOverlay.IsVisible);
                    Assert.Equal("ProtonDB rating refreshed: Gold.", statusText.Text);
                    Assert.Same(games, fullscreen.FocusManager.GetFocusedElement());

                    // Open dedicated Game Details from Game Menu.
                    Click(gameMenuButton);
                    await fullscreen.OperationTask;
                    var detailsBtn = Assert.Single(gameMenuActions.Children.OfType<Button>(), b => Equals(b.Tag, "game-menu.details"));
                    Click(detailsBtn);
                    await fullscreen.OperationTask;
                    Assert.False(gameMenuOverlay.IsVisible);
                    Assert.True(details.IsVisible);
                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(details.IsVisible);

                    // Grid theme also exposes GameMenuButton and closes via CloseGameMenuButton.
                    Click(themeButton);
                    Assert.Equal("Theme: Compact", themeButton.Content);
                    Click(themeButton);
                    Assert.Equal("Theme: Grid", themeButton.Content);
                    Assert.True(gameMenuButton.IsVisible);
                    Click(gameMenuButton);
                    await fullscreen.OperationTask;
                    Assert.True(gameMenuOverlay.IsVisible);
                    Click(closeGameMenu);
                    Assert.False(gameMenuOverlay.IsVisible);
                    Assert.Same(games, fullscreen.FocusManager.GetFocusedElement());
                }
                finally
                {
                    fullscreen.Close();
                    await closed;
                    owner.Close();
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Fullscreen_action_selection_picks_among_multiple_play_actions_and_runs_custom_actions()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-action-selection-");
        try
        {
            var path = Path.Combine(directory.FullName, "library.sqlite");
            var database = await LibraryDatabase.OpenAsync(path, token);
            var multiActionGame = new Game(Guid.NewGuid(), "multi-action", "Multi Action Game")
            {
                IsInstalled = true,
                GameActions =
                [
                    new GameAction
                    {
                        Name = "Standard",
                        Type = GameActionType.File,
                        IsPlayAction = true,
                        Path = "/usr/bin/sleep",
                        Arguments = "1 --standard",
                    },
                    new GameAction
                    {
                        Name = "Vulkan",
                        Type = GameActionType.File,
                        IsPlayAction = true,
                        Path = "/usr/bin/sleep",
                        Arguments = "1 --vulkan",
                    },
                    new GameAction
                    {
                        Name = "Configure",
                        Type = GameActionType.File,
                        IsPlayAction = false,
                        Path = "/usr/bin/sleep",
                        Arguments = "1 --configure",
                    },
                    new GameAction
                    {
                        Name = "Homepage",
                        Type = GameActionType.URL,
                        IsPlayAction = false,
                        Path = "https://example.com",
                    },
                ],
            };
            Assert.Equal(["Standard", "Vulkan", "Configure"], GameLaunchPlanner.FindExecutableFileActions(multiActionGame).Select(a => a.Name));

            var lunaCloudGame = new Game(Guid.NewGuid(), "luna-cloud", "Cloud Game")
            {
                PluginId = StoreCatalog.LunaPluginId,
                IsInstalled = false,
                GameActions =
                [
                    new GameAction
                    {
                        Name = "Bogus Local",
                        Type = GameActionType.File,
                        IsPlayAction = true,
                        Path = "/usr/bin/sleep",
                        Arguments = "1",
                    },
                ],
            };
            var cloudPlan = GameLaunchPlanner.TryBuildFileActionRequest(lunaCloudGame, lunaCloudGame.GameActions[0]);
            Assert.Null(cloudPlan.Request);
            Assert.Contains("cloud streaming", cloudPlan.Error, StringComparison.OrdinalIgnoreCase);

            var shellPlan = GameLaunchPlanner.TryBuildFileActionRequest(
                multiActionGame,
                new GameAction { Name = "Shell", Type = GameActionType.File, Path = "/bin/sh", Arguments = "-c true" });
            Assert.Null(shellPlan.Request);

            await database.WriteAsync(async session =>
            {
                await session.Games.AddAsync(new StoredGame(multiActionGame));
                return true;
            }, token);

            using var host = new PluginHost(PluginSurface.Desktop | PluginSurface.Fullscreen);
            Assert.True(host.SetActiveFullscreenThemeId(FullscreenTheme.Ps5ishId));

            var sessionRig = new CapturingActionSessionRig(new ProcessIdentity(99001, 100001, 99001));
            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                await using var sleepInhibition = new SessionSleepInhibition(new NoopSleepInhibition());
                await using var sessions = new DesktopGameSessionManager(
                    sessionRig,
                    sessionRig,
                    sessionDelay: null,
                    TimeProvider.System,
                    sleepInhibition,
                    new SessionOptions { PollInterval = TimeSpan.FromMilliseconds(10), ExitConfirmationSamples = 1 });
                var owner = new Window { Width = 1280, Height = 720 };
                var fullscreen = new FullscreenLibraryWindow(
                    new LibraryViewModel(path, host, ownsPlugins: false),
                    new SteamPlayRequest(new Opener()),
                    sessions);
                owner.Show();
                var closed = fullscreen.RunAsync(owner);
                try
                {
                    await fullscreen.OperationTask;

                    var games = fullscreen.FindControl<ListBox>("GameList")!;
                    var playButton = fullscreen.FindControl<Button>("PlayButton")!;
                    var details = fullscreen.FindControl<ScrollViewer>("DetailsPanel")!;
                    var detailsPlay = fullscreen.FindControl<Button>("DetailsPlayButton")!;
                    var gameMenuButton = fullscreen.FindControl<Button>("GameMenuButton")!;
                    var gameMenuOverlay = fullscreen.FindControl<Border>("GameMenuOverlay")!;
                    var gameMenuActions = fullscreen.FindControl<StackPanel>("GameMenuActions")!;
                    var actionOverlay = fullscreen.FindControl<Border>("ActionSelectionOverlay")!;
                    var actionTitle = fullscreen.FindControl<TextBlock>("ActionSelectionGameName")!;
                    var actionButtons = fullscreen.FindControl<StackPanel>("ActionSelectionButtons")!;
                    var hintText = fullscreen.FindControl<TextBlock>("ControllerHintText")!;

                    // Game Menu shows Play… (multi-play) and custom non-play File action Configure (URL omitted).
                    Click(gameMenuButton);
                    await fullscreen.OperationTask;
                    Assert.True(gameMenuOverlay.IsVisible);
                    Assert.Equal(
                        ["Play…", "Configure", "Game details", "Add to favorites", "Hide game"],
                        gameMenuActions.Children.OfType<Button>().Select(b => Assert.IsType<string>(b.Content)));

                    // Play… opens ActionSelectionOverlay; Back returns to GameMenuOverlay.
                    fullscreen.HandleController(GamepadButton.Accept);
                    Assert.False(gameMenuOverlay.IsVisible);
                    Assert.True(actionOverlay.IsVisible);
                    Assert.Equal("Multi Action Game", actionTitle.Text);
                    Assert.Contains("Choose play action", hintText.Text);
                    Assert.Equal(["Standard", "Vulkan"], actionButtons.Children.OfType<Button>().Select(b => Assert.IsType<string>(b.Content)));
                    Assert.Same(actionButtons.Children[0], fullscreen.FocusManager!.GetFocusedElement());

                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(actionOverlay.IsVisible);
                    Assert.True(gameMenuOverlay.IsVisible);
                    Assert.Same(gameMenuActions.Children[0], fullscreen.FocusManager.GetFocusedElement());

                    // Reopen Play…, choose Vulkan via D-pad Down + Accept, and verify Vulkan specifically launched.
                    fullscreen.HandleController(GamepadButton.Accept);
                    Assert.True(actionOverlay.IsVisible);
                    fullscreen.HandleController(GamepadButton.Down);
                    Assert.Same(actionButtons.Children[1], fullscreen.FocusManager.GetFocusedElement());
                    fullscreen.HandleController(GamepadButton.Accept);
                    await fullscreen.OperationTask;

                    Assert.False(actionOverlay.IsVisible);
                    Assert.Single(sessionRig.Launched);
                    Assert.Equal(["1", "--vulkan"], sessionRig.Launched[0].Arguments);
                    Assert.Equal(1UL, Assert.IsType<LibraryRow>(games.SelectedItem).PlayCount);
                    Assert.Same(games, fullscreen.FocusManager.GetFocusedElement());

                    // Direct Play on a multi-action game opens ActionSelectionOverlay directly; Back returns straight to GameList.
                    Click(playButton);
                    await fullscreen.OperationTask;
                    Assert.True(actionOverlay.IsVisible);
                    Assert.False(gameMenuOverlay.IsVisible);
                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(actionOverlay.IsVisible);
                    Assert.False(gameMenuOverlay.IsVisible);
                    Assert.Same(games, fullscreen.FocusManager.GetFocusedElement());

                    // Play from dedicated Game Details opens ActionSelectionOverlay; Back restores Details focus without losing immersive mode.
                    Click(fullscreen.FindControl<Button>("ShowcaseDetailsButton")!);
                    await fullscreen.OperationTask;
                    Assert.True(details.IsVisible);
                    Assert.Same(detailsPlay, fullscreen.FocusManager.GetFocusedElement());
                    fullscreen.HandleController(GamepadButton.Accept);
                    await fullscreen.OperationTask;
                    Assert.True(actionOverlay.IsVisible);
                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(actionOverlay.IsVisible);
                    Assert.True(details.IsVisible);
                    Assert.Same(detailsPlay, fullscreen.FocusManager.GetFocusedElement());
                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(details.IsVisible);

                    // M opens Game Menu even when PlayButton (rather than GameList) is focused; run Configure custom action.
                    playButton.Focus();
                    fullscreen.KeyPress(Key.M, RawInputModifiers.None, PhysicalKey.M, "m");
                    await fullscreen.OperationTask;
                    Assert.True(gameMenuOverlay.IsVisible);
                    var configureBtn = Assert.Single(gameMenuActions.Children.OfType<Button>(), b => Equals(b.Content, "Configure"));
                    Click(configureBtn);
                    await fullscreen.OperationTask;

                    Assert.False(gameMenuOverlay.IsVisible);
                    Assert.Equal(2, sessionRig.Launched.Count);
                    Assert.Equal(["1", "--configure"], sessionRig.Launched[1].Arguments);
                    Assert.Equal(2UL, Assert.IsType<LibraryRow>(games.SelectedItem).PlayCount);
                    Assert.Same(games, fullscreen.FocusManager.GetFocusedElement());
                }
                finally
                {
                    fullscreen.Close();
                    await closed;
                    owner.Close();
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Fullscreen_rich_metadata_displays_hero_and_details_collapses_empty_rows_formats_html_and_preserves_focus_order()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-fullscreen-rich-metadata-");
        try
        {
            var path = Path.Combine(directory.FullName, "library.sqlite");
            var database = await LibraryDatabase.OpenAsync(path, token);

            var actionGenre = new Genre(Guid.NewGuid()) { Name = "Action" };
            var rpgGenre = new Genre(Guid.NewGuid()) { Name = "RPG" };
            var adventureGenre = new Genre(Guid.NewGuid()) { Name = "Adventure" };
            var publisher = new Company(Guid.NewGuid()) { Name = "Bandai Namco" };
            var developer = new Company(Guid.NewGuid()) { Name = "FromSoftware" };
            var pcPlatform = new Playnite.Core.Models.Platform(Guid.NewGuid()) { Name = "PC" };
            var linuxPlatform = new Playnite.Core.Models.Platform(Guid.NewGuid()) { Name = "Linux" };
            var soulsSeries = new Series(Guid.NewGuid()) { Name = "Souls" };
            var darkFantasySeries = new Series(Guid.NewGuid()) { Name = "Dark Fantasy" };
            var playingStatus = new CompletionStatus(Guid.NewGuid()) { Name = "Playing" };
            var completedStatus = new CompletionStatus(Guid.NewGuid()) { Name = "Completed" };
            var tags = Enumerable.Range(1, 10)
                .Select(index => new Tag(Guid.NewGuid()) { Name = $"Tag {index:D2}" })
                .ToArray();

            var richGame = new Game(Guid.NewGuid(), "220", "A Elden Ring")
            {
                PluginId = StoreCatalog.SteamPluginId,
                IsInstalled = true,
                Playtime = 10800,
                LastActivity = new DateTime(2026, 11, 25, 10, 0, 0, DateTimeKind.Utc),
                ReleaseDate = new ReleaseDate(2022, 2, 25),
                GenreIds = [actionGenre.Id, rpgGenre.Id, adventureGenre.Id],
                PublisherIds = [publisher.Id],
                DeveloperIds = [developer.Id],
                PlatformIds = [pcPlatform.Id, linuxPlatform.Id],
                SeriesIds = [soulsSeries.Id, darkFantasySeries.Id],
                TagIds = tags.Select(tag => tag.Id).ToList(),
                CompletionStatusId = playingStatus.Id,
                CriticScore = 96,
                CommunityScore = 94,
                UserScore = 95,
                Description = "<p>Rise, <strong>Tarnished</strong> &amp; explore.</p><ul><li>Open world</li><li>Boss battles</li></ul><script>alert('x')</script>",
            };
            var partialGame = new Game(Guid.NewGuid(), "partial", "B Partial Game")
            {
                IsInstalled = true,
                ReleaseDate = new ReleaseDate(2023, 5),
                GenreIds = [rpgGenre.Id],
                Description = "<p>Line one<br/>Line two</p>",
            };
            var sparseGame = new Game(Guid.NewGuid(), "sparse", "C Sparse Game")
            {
                IsInstalled = true,
                Description = "<p>   </p><br/>",
            };

            await database.WriteAsync(async session =>
            {
                foreach (var genre in new[] { actionGenre, rpgGenre, adventureGenre })
                {
                    await session.Metadata<Genre>().AddAsync(new StoredMetadata<Genre>(genre));
                }
                foreach (var company in new[] { publisher, developer })
                {
                    await session.Metadata<Company>().AddAsync(new StoredMetadata<Company>(company));
                }
                foreach (var platform in new[] { pcPlatform, linuxPlatform })
                {
                    await session.Metadata<Playnite.Core.Models.Platform>().AddAsync(new StoredMetadata<Playnite.Core.Models.Platform>(platform));
                }
                foreach (var series in new[] { soulsSeries, darkFantasySeries })
                {
                    await session.Metadata<Series>().AddAsync(new StoredMetadata<Series>(series));
                }
                foreach (var status in new[] { playingStatus, completedStatus })
                {
                    await session.Metadata<CompletionStatus>().AddAsync(new StoredMetadata<CompletionStatus>(status));
                }
                foreach (var tag in tags)
                {
                    await session.Metadata<Tag>().AddAsync(new StoredMetadata<Tag>(tag));
                }
                await session.Games.AddAsync(new StoredGame(richGame));
                await session.Games.AddAsync(new StoredGame(partialGame));
                await session.Games.AddAsync(new StoredGame(sparseGame));
                return true;
            }, token);

            var handler = new ProtonDbHandler();
            using var client = new HttpClient(handler);
            using var host = new PluginHost(PluginSurface.Desktop | PluginSurface.Fullscreen);
            Assert.True(host.RegisterBuiltIn(new SteamPlugin()));
            Assert.True(host.RegisterBuiltIn(new ProtonDbPlugin(client)));
            host.SettingsStore.Set(ProtonDbPlugin.PluginId, ProtonDbPlugin.OnlineLookupSettingKey, "true");
            Assert.True(host.SetActiveFullscreenThemeId(FullscreenTheme.Ps5ishId));

            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                var owner = new Window { Width = 1280, Height = 720 };
                var model = new LibraryViewModel(path, host, ownsPlugins: false);
                var fullscreen = new FullscreenLibraryWindow(model, new SteamPlayRequest(new Opener()));
                owner.Show();
                var closed = fullscreen.RunAsync(owner);
                try
                {
                    await fullscreen.OperationTask;
                    var games = fullscreen.FindControl<ListBox>("GameList")!;
                    var subtitle = fullscreen.FindControl<TextBlock>("ShowcaseSubtitle")!;
                    var playtime = fullscreen.FindControl<TextBlock>("ShowcasePlaytime")!;
                    var lastPlayed = fullscreen.FindControl<TextBlock>("ShowcaseLastPlayed")!;
                    var releaseYear = fullscreen.FindControl<TextBlock>("ShowcaseReleaseYear")!;
                    var playButton = fullscreen.FindControl<Button>("PlayButton")!;
                    var showcaseDetails = fullscreen.FindControl<Button>("ShowcaseDetailsButton")!;
                    var gameMenuButton = fullscreen.FindControl<Button>("GameMenuButton")!;
                    var details = fullscreen.FindControl<ScrollViewer>("DetailsPanel")!;
                    var detailsPlay = fullscreen.FindControl<Button>("DetailsPlayButton")!;
                    var detailsBack = fullscreen.FindControl<Button>("DetailsBackButton")!;
                    var detailsDescription = fullscreen.FindControl<TextBlock>("DetailsDescription")!;
                    var detailsActions = fullscreen.FindControl<WrapPanel>("DetailsPluginActions")!;
                    var detailsBadges = fullscreen.FindControl<WrapPanel>("DetailsPluginBadges")!;
                    var detailsSections = fullscreen.FindControl<StackPanel>("DetailsPluginSections")!;
                    var themeButton = fullscreen.FindControl<Button>("ThemeButton")!;

                    // 1. PS5ish hero shows concise bounded metadata line with quick stats and actions intact.
                    Assert.Equal(1, model.MetadataLookupReadCount);
                    Assert.Equal(richGame.Id, Assert.IsType<LibraryRow>(games.SelectedItem).Id);
                    Assert.Equal("Steam · Installed · Unknown · PC · Action, RPG · Souls", subtitle.Text);
                    Assert.Equal("Game metadata: Steam · Installed · Unknown · PC · Action, RPG · Souls", AutomationProperties.GetName(subtitle));
                    Assert.Equal("3h", playtime.Text);
                    Assert.Equal("2026-11-25", lastPlayed.Text);
                    Assert.Equal("2022", releaseYear.Text);

                    // PS5ish home focus order is unchanged (metadata is read-only).
                    games.Focus();
                    fullscreen.HandleController(GamepadButton.Down);
                    Assert.Same(playButton, fullscreen.FocusManager!.GetFocusedElement());
                    fullscreen.HandleController(GamepadButton.Right);
                    Assert.Same(showcaseDetails, fullscreen.FocusManager.GetFocusedElement());
                    fullscreen.HandleController(GamepadButton.Right);
                    Assert.Same(gameMenuButton, fullscreen.FocusManager.GetFocusedElement());

                    // 2. PS5ish dedicated Game Details shows all 9 metadata rows, tags cap (+2 more), formatted HTML description, and plugin slots.
                    Click(showcaseDetails);
                    await fullscreen.OperationTask;
                    Assert.True(details.IsVisible);
                    fullscreen.UpdateLayout();

                    var metadataCard = Assert.Single(details.GetVisualDescendants().OfType<Border>(), border => border.Name == "ShowcaseDetailsMetadataCard");
                    Assert.True(metadataCard.IsVisible);
                    Assert.Equal("Game metadata", AutomationProperties.GetName(metadataCard));

                    var expectedRows = new (string RowName, string ValueName, string ExpectedText, string ExpectedAutomation)[]
                    {
                        ("ShowcaseDetailsPublishersRow", "ShowcaseDetailsPublishers", "Bandai Namco", "Publishers: Bandai Namco"),
                        ("ShowcaseDetailsDevelopersRow", "ShowcaseDetailsDevelopers", "FromSoftware", "Developers: FromSoftware"),
                        ("ShowcaseDetailsReleaseDateRow", "ShowcaseDetailsReleaseDate", "2022-02-25", "Release date: 2022-02-25"),
                        ("ShowcaseDetailsPlatformsRow", "ShowcaseDetailsPlatforms", "PC, Linux", "Platforms: PC, Linux"),
                        ("ShowcaseDetailsGenresRow", "ShowcaseDetailsGenres", "Action, RPG, Adventure", "Genres: Action, RPG, Adventure"),
                        ("ShowcaseDetailsSeriesRow", "ShowcaseDetailsSeries", "Souls, Dark Fantasy", "Series: Souls, Dark Fantasy"),
                        ("ShowcaseDetailsTagsRow", "ShowcaseDetailsTags", "Tag 01, Tag 02, Tag 03, Tag 04, Tag 05, Tag 06, Tag 07, Tag 08, +2 more",
                            "Tags: Tag 01, Tag 02, Tag 03, Tag 04, Tag 05, Tag 06, Tag 07, Tag 08, +2 more"),
                        ("ShowcaseDetailsCompletionStatusRow", "ShowcaseDetailsCompletionStatus", "Playing", "Completion status: Playing"),
                        ("ShowcaseDetailsScoresRow", "ShowcaseDetailsScores", "Critic 96/100 · Community 94/100 · User 95/100",
                            "Scores: Critic 96/100 · Community 94/100 · User 95/100"),
                    };

                    foreach (var (rowName, valueName, expectedText, expectedAutomation) in expectedRows)
                    {
                        var rowGrid = Assert.Single(details.GetVisualDescendants().OfType<Grid>(), grid => grid.Name == rowName);
                        Assert.True(rowGrid.IsVisible, $"Expected {rowName} to be visible for populated game.");
                        var valueText = Assert.Single(details.GetVisualDescendants().OfType<TextBlock>(), tb => tb.Name == valueName);
                        Assert.Equal(expectedText, valueText.Text);
                        Assert.Equal(expectedAutomation, AutomationProperties.GetName(valueText));
                    }

                    Assert.True(detailsDescription.IsVisible);
                    Assert.Equal("Rise, Tarnished & explore.\n\n• Open world\n• Boss battles", detailsDescription.Text);
                    Assert.DoesNotContain("<", detailsDescription.Text, StringComparison.Ordinal);
                    Assert.Null(AutomationProperties.GetName(detailsDescription));
                    Assert.Equal("Game description", AutomationProperties.GetHelpText(detailsDescription));
                    Assert.Equal(1, model.MetadataLookupReadCount);
                    Assert.Equal("ProtonDB: Gold", Assert.IsType<TextBlock>(Assert.IsType<Button>(Assert.Single(detailsBadges.Children)).Content).Text);
                    Assert.Contains(detailsSections.GetLogicalDescendants().OfType<TextBlock>(), text => text.Text == "Tier: Gold");

                    // PS5ish Details focus order is unchanged: Play -> Refresh ProtonDB -> badge link -> section link -> Back to library.
                    Assert.Same(detailsPlay, fullscreen.FocusManager.GetFocusedElement());
                    fullscreen.HandleController(GamepadButton.Right);
                    Assert.Same(Assert.Single(detailsActions.Children), fullscreen.FocusManager.GetFocusedElement());
                    fullscreen.HandleController(GamepadButton.Right);
                    Assert.Same(Assert.Single(detailsBadges.Children), fullscreen.FocusManager.GetFocusedElement());
                    fullscreen.HandleController(GamepadButton.Right);
                    Assert.Equal("View on ProtonDB", Assert.IsType<TextBlock>(Assert.IsType<Button>(fullscreen.FocusManager.GetFocusedElement()).Content).Text);
                    fullscreen.HandleController(GamepadButton.Right);
                    Assert.Same(detailsBack, fullscreen.FocusManager.GetFocusedElement());
                    fullscreen.HandleController(GamepadButton.Accept);
                    Assert.False(details.IsVisible);
                    Assert.Same(games, fullscreen.FocusManager.GetFocusedElement());

                    // 3. Moving carousel selection updates hero immediately with zero SQLite metadata reads and collapses empty parts.
                    var lastOperation = fullscreen.OperationTask;
                    fullscreen.HandleController(GamepadButton.Right);
                    Assert.Same(lastOperation, fullscreen.OperationTask);
                    Assert.Equal(1, model.MetadataLookupReadCount);
                    Assert.Equal(partialGame.Id, Assert.IsType<LibraryRow>(games.SelectedItem).Id);
                    Assert.Equal("Library · Installed · RPG", subtitle.Text);
                    Assert.Equal("Game metadata: Library · Installed · RPG", AutomationProperties.GetName(subtitle));

                    // Partial game shows only its populated Details rows (Release Date and Genres) and collapses all 7 empty rows.
                    Click(showcaseDetails);
                    await fullscreen.OperationTask;
                    Assert.Equal(1, model.MetadataLookupReadCount);
                    fullscreen.UpdateLayout();
                    Assert.True(Assert.Single(details.GetVisualDescendants().OfType<Border>(), b => b.Name == "ShowcaseDetailsMetadataCard").IsVisible);
                    Assert.True(Assert.Single(details.GetVisualDescendants().OfType<Grid>(), g => g.Name == "ShowcaseDetailsReleaseDateRow").IsVisible);
                    Assert.True(Assert.Single(details.GetVisualDescendants().OfType<Grid>(), g => g.Name == "ShowcaseDetailsGenresRow").IsVisible);
                    Assert.Equal("2023-05", Assert.Single(details.GetVisualDescendants().OfType<TextBlock>(), tb => tb.Name == "ShowcaseDetailsReleaseDate").Text);
                    Assert.Equal("RPG", Assert.Single(details.GetVisualDescendants().OfType<TextBlock>(), tb => tb.Name == "ShowcaseDetailsGenres").Text);
                    foreach (var emptyRowName in new[]
                    {
                        "ShowcaseDetailsPublishersRow", "ShowcaseDetailsDevelopersRow", "ShowcaseDetailsPlatformsRow",
                        "ShowcaseDetailsSeriesRow", "ShowcaseDetailsTagsRow", "ShowcaseDetailsCompletionStatusRow", "ShowcaseDetailsScoresRow",
                    })
                    {
                        Assert.False(Assert.Single(details.GetVisualDescendants().OfType<Grid>(), g => g.Name == emptyRowName).IsVisible,
                            $"Expected {emptyRowName} to be collapsed for partial game.");
                    }
                    Assert.True(detailsDescription.IsVisible);
                    Assert.Equal("Line one\nLine two", detailsDescription.Text);
                    fullscreen.HandleController(GamepadButton.Back);

                    // 4. Sparse game omits empty hero parts, collapses the whole metadata card and every row, and hides markup-only description.
                    lastOperation = fullscreen.OperationTask;
                    fullscreen.HandleController(GamepadButton.Right);
                    Assert.Same(lastOperation, fullscreen.OperationTask);
                    Assert.Equal(sparseGame.Id, Assert.IsType<LibraryRow>(games.SelectedItem).Id);
                    Assert.Equal("Library · Installed", subtitle.Text);

                    Click(showcaseDetails);
                    await fullscreen.OperationTask;
                    fullscreen.UpdateLayout();
                    Assert.False(Assert.Single(details.GetVisualDescendants().OfType<Border>(), b => b.Name == "ShowcaseDetailsMetadataCard").IsVisible);
                    foreach (var (rowName, _, _, _) in expectedRows)
                    {
                        Assert.False(Assert.Single(details.GetVisualDescendants().OfType<Grid>(), g => g.Name == rowName).IsVisible,
                            $"Expected {rowName} to be collapsed for sparse game.");
                    }
                    Assert.False(detailsDescription.IsVisible);
                    Assert.Equal(string.Empty, detailsDescription.Text);
                    Assert.Equal(1, model.MetadataLookupReadCount);
                    Assert.Same(detailsBack, fullscreen.FocusManager.GetFocusedElement());
                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.Same(games, fullscreen.FocusManager.GetFocusedElement());

                    // 5. Updating metadata in SQLite (new genre + renamed status) and reloading updates both hero and Details without stale metadata.
                    var newGenre = new Genre(Guid.NewGuid()) { Name = "Soulslike" };
                    await database.WriteAsync(async dbSession =>
                    {
                        await dbSession.Metadata<Genre>().AddAsync(new StoredMetadata<Genre>(newGenre));
                        completedStatus.Name = "Finished";
                        await dbSession.Metadata<CompletionStatus>().UpdateAsync(new StoredMetadata<CompletionStatus>(completedStatus));
                        var stored = (await dbSession.Games.GetAsync(sparseGame.Id))!;
                        stored.Value.GenreIds = [newGenre.Id];
                        stored.Value.CompletionStatusId = completedStatus.Id;
                        await dbSession.Games.UpdateAsync(stored);
                        return true;
                    }, token);
                    Click(showcaseDetails);
                    await fullscreen.OperationTask;
                    fullscreen.UpdateLayout();
                    Assert.True(Assert.Single(details.GetVisualDescendants().OfType<Border>(), b => b.Name == "ShowcaseDetailsMetadataCard").IsVisible);
                    Assert.Equal("Soulslike", Assert.Single(details.GetVisualDescendants().OfType<TextBlock>(), tb => tb.Name == "ShowcaseDetailsGenres").Text);
                    Assert.Equal("Finished", Assert.Single(details.GetVisualDescendants().OfType<TextBlock>(), tb => tb.Name == "ShowcaseDetailsCompletionStatus").Text);
                    fullscreen.HandleController(GamepadButton.Back);

                    // Reloading the page refreshes cached Rows so the PS5ish hero also reflects the updated genre.
                    await model.ReloadCurrentPageAsync(token);
                    Assert.Equal("Library · Installed · Soulslike", Assert.Single(model.Rows, row => row.Id == sparseGame.Id).HeroMetadataDisplay);

                    // 6. Switch PS5ish -> Grid -> PS5ish while Details is open, then verify Grid inline Details and focus order.
                    fullscreen.KeyPress(Key.Home, RawInputModifiers.None, PhysicalKey.Home, "");
                    Assert.Equal(richGame.Id, Assert.IsType<LibraryRow>(games.SelectedItem).Id);
                    Click(showcaseDetails);
                    await fullscreen.OperationTask;
                    Assert.True(details.IsVisible);
                    Click(themeButton);
                    Assert.Equal("Theme: Compact", themeButton.Content);
                    Assert.True(details.IsVisible);
                    Click(themeButton);
                    Assert.Equal("Theme: Grid", themeButton.Content);
                    Assert.True(details.IsVisible);
                    Assert.True(fullscreen.FindControl<TextBlock>("DetailsText")!.IsVisible);
                    Assert.Empty(details.GetVisualDescendants().OfType<Border>().Where(b => b.Name == "ShowcaseDetailsMetadataCard"));
                    Assert.Equal("Rise, Tarnished & explore.\n\n• Open world\n• Boss battles", detailsDescription.Text);
                    Click(themeButton);
                    Assert.Equal("Theme: PS5ish", themeButton.Content);
                    Assert.True(details.IsVisible);
                    fullscreen.UpdateLayout();
                    Assert.True(Assert.Single(details.GetVisualDescendants().OfType<Border>(), b => b.Name == "ShowcaseDetailsMetadataCard").IsVisible);
                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(details.IsVisible);

                    Click(themeButton);
                    Assert.Equal("Theme: Compact", themeButton.Content);
                    Click(themeButton);
                    Assert.Equal("Theme: Grid", themeButton.Content);
                    Assert.False(fullscreen.FindControl<StackPanel>("ShowcaseSummary")!.IsVisible);

                    games.Focus();
                    fullscreen.HandleController(GamepadButton.Down);
                    Assert.Same(playButton, fullscreen.FocusManager.GetFocusedElement());
                    fullscreen.HandleController(GamepadButton.Right);
                    Assert.Same(gameMenuButton, fullscreen.FocusManager.GetFocusedElement());

                    var detailsButton = fullscreen.FindControl<Button>("DetailsButton")!;
                    Click(detailsButton);
                    await fullscreen.OperationTask;
                    fullscreen.UpdateLayout();
                    Assert.True(details.IsVisible);
                    Assert.True(fullscreen.FindControl<TextBlock>("DetailsText")!.IsVisible);
                    Assert.Empty(details.GetVisualDescendants().OfType<Border>().Where(b => b.Name == "ShowcaseDetailsMetadataCard"));
                    Assert.True(detailsDescription.IsVisible);
                    Assert.Equal("Rise, Tarnished & explore.\n\n• Open world\n• Boss battles", detailsDescription.Text);
                    Assert.Same(detailsButton, fullscreen.FocusManager.GetFocusedElement());
                    fullscreen.HandleController(GamepadButton.Right);
                    Assert.Same(Assert.Single(detailsActions.Children), fullscreen.FocusManager.GetFocusedElement());
                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(details.IsVisible);
                    Assert.Same(games, fullscreen.FocusManager.GetFocusedElement());

                    // Grid inline Details on sparse game clears previous description cleanly.
                    fullscreen.KeyPress(Key.End, RawInputModifiers.None, PhysicalKey.End, "");
                    Assert.Equal(sparseGame.Id, Assert.IsType<LibraryRow>(games.SelectedItem).Id);
                    Click(detailsButton);
                    await fullscreen.OperationTask;
                    Assert.False(detailsDescription.IsVisible);
                    Assert.Equal(string.Empty, detailsDescription.Text);
                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.Same(games, fullscreen.FocusManager.GetFocusedElement());
                }
                finally
                {
                    fullscreen.Close();
                    await closed;
                    owner.Close();
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Fullscreen_notifications_drawer_tracks_unread_messages_and_restores_focus(bool ps5ish)
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-notifications-");
        try
        {
            var path = Path.Combine(directory.FullName, "library.sqlite");
            var game = new Game(Guid.NewGuid(), "test", "Test Game") { IsInstalled = true };
            await SeedFullscreenGamesAsync(path, token, game);
            using var host = new PluginHost(PluginSurface.Desktop | PluginSurface.Fullscreen);
            if (ps5ish)
            {
                Assert.True(host.SetActiveFullscreenThemeId(FullscreenTheme.Ps5ishId));
            }

            var notifications = new NotificationsApi(new FullscreenNotificationHost(osHost: null));
            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                var model = new LibraryViewModel(path, host, ownsPlugins: false);
                var desktop = new LibraryGridView(new SteamPlayRequest(new Opener()), fullscreenPreview: true,
                    steamSync: null, artworkLoaderFactory: null, sessionManager: null, notifications: notifications);
                var owner = new Window { Width = 1280, Height = 720, Content = desktop };
                try
                {
                    await model.LoadAsync(token);
                    owner.Show();
                    desktop.Apply(model);
                    var fullscreenButton = desktop.FindControl<Button>("FullscreenButton")!;
                    Click(fullscreenButton);
                    var fullscreen = Assert.IsType<FullscreenLibraryWindow>(Assert.Single(owner.OwnedWindows));
                    await fullscreen.OperationTask;

                    var games = fullscreen.FindControl<ListBox>("GameList")!;
                    var indicator = fullscreen.FindControl<Button>("NotificationsButton")!;
                    var badge = fullscreen.FindControl<Avalonia.Controls.Shapes.Ellipse>("NotificationsBadgeDot")!;
                    var count = fullscreen.FindControl<TextBlock>("NotificationsCountText")!;
                    var drawer = fullscreen.FindControl<Border>("NotificationsOverlay")!;
                    var dismissAll = fullscreen.FindControl<Button>("DismissAllNotificationsButton")!;
                    var close = fullscreen.FindControl<Button>("CloseNotificationsButton")!;
                    var rows = fullscreen.FindControl<StackPanel>("NotificationsList")!;
                    var empty = fullscreen.FindControl<TextBlock>("NoNotificationsText")!;
                    var status = fullscreen.FindControl<TextBlock>("StatusText")!;
                    Assert.Equal("Notifications", AutomationProperties.GetName(indicator));
                    Assert.False(badge.IsEffectivelyVisible);
                    Assert.Equal(AutomationLiveSetting.Polite, AutomationProperties.GetLiveSetting(status));

                    await notifications.PublishAsync(new NotificationMessage("sync", "Library synced."), token);
                    await Task.Run(() => notifications.PublishAsync(
                        new NotificationMessage("launch", "Launch failed.", NotificationType.Error), token), token);
                    await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                    Assert.True(badge.IsEffectivelyVisible);
                    Assert.Equal("2", count.Text);
                    Assert.Equal("Notifications, 2 unread", AutomationProperties.GetName(indicator));
                    Assert.Equal("Launch failed.", status.Text);

                    indicator.Focus();
                    Click(indicator);
                    Assert.True(drawer.IsVisible);
                    Assert.Equal("Notifications", AutomationProperties.GetName(drawer));
                    Assert.False(games.IsEffectivelyEnabled);
                    Assert.False(empty.IsVisible);
                    Assert.Equal(["Info: Library synced.", "Error: Launch failed."],
                        rows.Children.Cast<Button>().Select(row => row.Content));
                    Assert.Same(dismissAll, fullscreen.FocusManager!.GetFocusedElement());
                    fullscreen.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, "\t");
                    Assert.Same(rows.Children[0], fullscreen.FocusManager.GetFocusedElement());
                    Assert.Equal("Dismiss Info: Library synced.", AutomationProperties.GetName(rows.Children[0]));
                    fullscreen.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "");
                    Assert.Same(Assert.Single(rows.Children), fullscreen.FocusManager.GetFocusedElement());
                    Assert.Equal("1", count.Text);
                    fullscreen.HandleController(GamepadButton.Down);
                    Assert.Same(close, fullscreen.FocusManager.GetFocusedElement());
                    fullscreen.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, "\t");
                    Assert.Same(dismissAll, fullscreen.FocusManager.GetFocusedElement());
                    fullscreen.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "");
                    Assert.False(drawer.IsVisible);
                    Assert.True(games.IsEffectivelyEnabled);
                    Assert.Same(indicator, fullscreen.FocusManager.GetFocusedElement());

                    games.Focus();
                    fullscreen.HandleController(GamepadButton.Start);
                    var menu = fullscreen.FindControl<Border>("MainMenuOverlay")!;
                    var menuNotifications = fullscreen.FindControl<Button>("MainMenuNotificationsButton")!;
                    Click(menuNotifications);
                    Assert.True(drawer.IsVisible);
                    Assert.False(menu.IsVisible);
                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.True(menu.IsVisible);
                    Assert.Same(menuNotifications, fullscreen.FocusManager.GetFocusedElement());
                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.Same(games, fullscreen.FocusManager.GetFocusedElement());

                    Click(fullscreen.FindControl<Button>("SearchButton")!);
                    fullscreen.KeyPress(Key.N, RawInputModifiers.None, PhysicalKey.N, "n");
                    Assert.False(drawer.IsVisible);
                    fullscreen.HandleController(GamepadButton.Back);
                    fullscreen.KeyPress(Key.N, RawInputModifiers.None, PhysicalKey.N, "n");
                    Assert.True(drawer.IsVisible);
                    fullscreen.HandleController(GamepadButton.Accept);
                    Assert.Empty(rows.Children);
                    Assert.True(empty.IsVisible);
                    Assert.Equal("No notifications.", empty.Text);
                    Assert.False(dismissAll.IsVisible);
                    Assert.False(badge.IsEffectivelyVisible);
                    Assert.Same(close, fullscreen.FocusManager.GetFocusedElement());
                    Click(close);
                    Assert.False(drawer.IsVisible);
                    Assert.Same(games, fullscreen.FocusManager.GetFocusedElement());

                    await notifications.PublishAsync(new NotificationMessage("library", "Still in the session."), token);
                    var closedStatus = status.Text;
                    fullscreen.Close();
                    await desktop.FullscreenTask;
                    await Task.Run(() => notifications.PublishAsync(new NotificationMessage("after-close", "Another update."), token), token);
                    await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                    Assert.Equal(closedStatus, status.Text);

                    Click(fullscreenButton);
                    var reopened = Assert.IsType<FullscreenLibraryWindow>(Assert.Single(owner.OwnedWindows));
                    await reopened.OperationTask;
                    Assert.Equal("2", reopened.FindControl<TextBlock>("NotificationsCountText")!.Text);
                    Click(reopened.FindControl<Button>("NotificationsButton")!);
                    Assert.Equal(["Info: Still in the session.", "Info: Another update."],
                        reopened.FindControl<StackPanel>("NotificationsList")!.Children.Cast<Button>().Select(row => row.Content));
                }
                finally
                {
                    foreach (var window in owner.OwnedWindows.ToArray())
                    {
                        window.Close();
                    }

                    await desktop.FullscreenTask;
                    owner.Close();
                    model.Dispose();
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Fullscreen_sync_and_launch_failures_publish_once_until_dismissed(bool ps5ish)
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-failure-notifications-");
        try
        {
            var path = Path.Combine(directory.FullName, "library.sqlite");
            await SeedFullscreenGamesAsync(path, token, new Game(Guid.NewGuid(), "220", "Half-Life 2")
            {
                IsInstalled = true,
                PluginId = StoreCatalog.SteamPluginId,
            });
            using var host = new PluginHost(PluginSurface.Fullscreen);
            var sync = new FailingSteamSync();
            Assert.True(host.RegisterBuiltIn(new SteamPlugin(sync)));
            if (ps5ish)
            {
                Assert.True(host.SetActiveFullscreenThemeId(FullscreenTheme.Ps5ishId));
            }

            var notifications = new NotificationsApi(new FullscreenNotificationHost(osHost: null));
            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                var owner = new Window { Width = 1280, Height = 720 };
                var opener = new Opener(exitCode: 1);
                var fullscreen = new FullscreenLibraryWindow(
                    new LibraryViewModel(path, host, ownsPlugins: false), new SteamPlayRequest(opener),
                    notifications: notifications);
                owner.Show();
                var closed = fullscreen.RunAsync(owner);
                try
                {
                    await fullscreen.OperationTask;
                    var libraryActions = fullscreen.FindControl<Button>("LibraryActionsButton")!;
                    var play = fullscreen.FindControl<Button>("PlayButton")!;
                    for (var retry = 0; retry < 2; retry++)
                    {
                        Click(libraryActions);
                        Click(Assert.IsType<Button>(Assert.Single(fullscreen.FindControl<StackPanel>("LibraryPluginActions")!.Children)));
                        await fullscreen.OperationTask;
                        Click(play);
                        await fullscreen.OperationTask;
                    }

                    Assert.Equal(2, sync.Calls);
                    Assert.Equal(2, opener.Requests.Count);
                    Click(fullscreen.FindControl<Button>("NotificationsButton")!);
                    var messages = notifications.Messages;
                    Assert.Collection(messages,
                        result =>
                        {
                            Assert.Equal(NotificationType.Error, result.Type);
                            Assert.Contains("Steam sync failed: Sync attempt 1", result.Text);
                        },
                        result =>
                        {
                            Assert.Equal(NotificationType.Error, result.Type);
                            Assert.Contains("did not accept", result.Text);
                        });
                    Assert.Equal(messages.Select(item => $"Error: {item.Text}"),
                        fullscreen.FindControl<StackPanel>("NotificationsList")!.Children.Cast<Button>().Select(row => row.Content));

                    Click(fullscreen.FindControl<Button>("DismissAllNotificationsButton")!);
                    Click(fullscreen.FindControl<Button>("CloseNotificationsButton")!);
                    Click(libraryActions);
                    Click(Assert.IsType<Button>(Assert.Single(fullscreen.FindControl<StackPanel>("LibraryPluginActions")!.Children)));
                    await fullscreen.OperationTask;
                    Assert.Contains("Sync attempt 3", Assert.Single(notifications.Messages).Text);
                }
                finally
                {
                    fullscreen.Close();
                    await closed;
                    owner.Close();
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Ps5ish_hero_stats_without_a_provider_have_no_fallback_rows()
    {
        var token = TestContext.Current.CancellationToken;
        using var host = new PluginHost(PluginSurface.Desktop | PluginSurface.Fullscreen);
        var desktopOnly = new HeroStatsPlugin("desktop.stats", (_, _) => throw new InvalidOperationException(),
            PluginSurface.Desktop);
        Assert.True(host.RegisterBuiltIn(desktopOnly));
        Assert.True(host.SetActiveFullscreenThemeId(FullscreenTheme.Ps5ishId));
        await InFullscreenWithHeroAsync(host, async fullscreen =>
        {
            await fullscreen.HeroStatsTask;
            Assert.True(fullscreen.FindControl<Border>("ShowcaseQuickStats")!.IsVisible);
            var stats = fullscreen.FindControl<StackPanel>("ShowcaseHeroPluginStats")!;
            Assert.False(stats.IsVisible);
            Assert.Empty(stats.Children);
            Assert.Same(Task.CompletedTask, fullscreen.HeroStatsTask);
            Assert.Empty(host.Diagnostics);
        }, token);
    }

    [Fact]
    public async Task Ps5ish_hero_stats_render_bounded_plugin_fields_and_isolate_provider_faults()
    {
        var token = TestContext.Current.CancellationToken;
        using var host = new PluginHost(PluginSurface.Fullscreen);
        var bad = new HeroStatsPlugin("failed.stats", (_, _) => throw new InvalidOperationException("Trophy service offline."));
        var good = new HeroStatsPlugin("trophies", (_, _) => Task.FromResult<PluginUiSectionField[]>(
            [new("Trophies", "18 / 43"), new("Completion", "42%"), new("Gold", "2"), new("Silver", "6"), new("Bronze", "10")]));
        Assert.True(host.RegisterBuiltIn(bad));
        Assert.True(host.RegisterBuiltIn(good));

        await InFullscreenWithHeroAsync(host, async fullscreen =>
        {
            var quickStats = fullscreen.FindControl<Border>("ShowcaseQuickStats")!;
            var stats = fullscreen.FindControl<StackPanel>("ShowcaseHeroPluginStats")!;
            Assert.False(quickStats.IsVisible);
            Assert.Same(Task.CompletedTask, fullscreen.HeroStatsTask);
            Assert.Empty(host.Diagnostics);

            Click(fullscreen.FindControl<Button>("ThemeButton")!);
            await fullscreen.HeroStatsTask;
            Assert.True(stats.IsEffectivelyVisible);
            Assert.Equal(["Trophies: 18 / 43", "Completion: 42%", "Gold: 2", "Silver: 6"],
                stats.Children.Cast<TextBlock>().Select(field => field.Text));
            Assert.Contains(host.Diagnostics, diagnostic => diagnostic.PluginId == bad.Descriptor.Id && diagnostic.Code == "ui-slot-failed");

            Click(fullscreen.FindControl<Button>("NotificationsButton")!);
            var diagnostic = Assert.IsType<Button>(Assert.Single(fullscreen.FindControl<StackPanel>("NotificationsList")!.Children));
            Assert.Contains("Trophy service offline.", Assert.IsType<string>(diagnostic.Content));
            fullscreen.HandleController(GamepadButton.Back);

            Click(fullscreen.FindControl<Button>("ShowcaseDetailsButton")!);
            await fullscreen.OperationTask;
            var sections = fullscreen.FindControl<StackPanel>("DetailsPluginSections")!;
            var section = Assert.IsType<StackPanel>(Assert.Single(sections.Children));
            Assert.Contains(section.Children.OfType<TextBlock>(), field => field.Text == "Trophies: 18 / 43");
            fullscreen.HandleController(GamepadButton.Back);

            fullscreen.HandleController(GamepadButton.Start);
            Click(fullscreen.FindControl<Button>("MainMenuSettingsButton")!);
            Click(fullscreen.FindControl<Button>("ShowQuickStatsToggle")!);
            Assert.False(quickStats.IsVisible);
            Assert.Empty(stats.Children);
            Assert.Same(Task.CompletedTask, fullscreen.HeroStatsTask);
            Click(fullscreen.FindControl<Button>("ShowQuickStatsToggle")!);
            await fullscreen.HeroStatsTask;
            Assert.True(stats.IsEffectivelyVisible);
            Assert.Equal("Trophies: 18 / 43", Assert.IsType<TextBlock>(stats.Children[0]).Text);
        }, token);
    }

    [Fact]
    public async Task Ps5ish_rapid_navigation_cancels_hero_stats_and_disregards_late_results()
    {
        var token = TestContext.Current.CancellationToken;
        using var host = new PluginHost(PluginSurface.Fullscreen);
        Assert.True(host.SetActiveFullscreenThemeId(FullscreenTheme.Ps5ishId));
        var started = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishSlow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var plugin = new HeroStatsPlugin("trophies", async (game, selectionToken) =>
        {
            if (game.Name == "Alpha")
            {
                using var registration = selectionToken.Register(() => cancelled.TrySetResult());
                started.TrySetResult(Environment.CurrentManagedThreadId);
                await finishSlow.Task;
            }

            return [new("Trophies", game.Name == "Alpha" ? "1 / 10" : "7 / 10")];
        });
        Assert.True(host.RegisterBuiltIn(plugin));
        await InFullscreenWithHeroAsync(host, async fullscreen =>
        {
            var slow = fullscreen.HeroStatsTask;
            try
            {
                Assert.NotEqual(Environment.CurrentManagedThreadId, await started.Task.WaitAsync(TimeSpan.FromSeconds(10), token));
                var games = fullscreen.FindControl<ListBox>("GameList")!;
                games.Focus();
                fullscreen.HandleController(GamepadButton.Right);
                Assert.Equal("Bravo", Assert.IsType<LibraryRow>(games.SelectedItem).Name);
                await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
                await slow.WaitAsync(TimeSpan.FromSeconds(10), token);

                var stats = fullscreen.FindControl<StackPanel>("ShowcaseHeroPluginStats")!;
                await fullscreen.HeroStatsTask.WaitAsync(TimeSpan.FromSeconds(10), token);
                Assert.Equal("Trophies: 7 / 10", Assert.IsType<TextBlock>(Assert.Single(stats.Children)).Text);
                finishSlow.SetResult();
                Assert.Equal("Trophies: 7 / 10", Assert.IsType<TextBlock>(Assert.Single(stats.Children)).Text);
            }
            finally
            {
                finishSlow.TrySetResult();
            }
        }, token);
    }

    [Fact]
    public async Task Audio_cues_require_opt_in_and_settings_survive_a_new_window_and_host()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-media-settings-");
        try
        {
            var path = Path.Combine(directory.FullName, "library.sqlite");
            var settings = Path.Combine(directory.FullName, "plugin-settings");
            WriteFullscreenAudio(directory);
            await SeedFullscreenGamesAsync(path, token,
                new Game(Guid.NewGuid(), "alpha", "Alpha") { IsInstalled = true },
                new Game(Guid.NewGuid(), "bravo", "Bravo") { IsInstalled = true });

            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                using var host = new PluginHost(PluginSurface.Fullscreen, settingsStore: new FilePluginSettingsStore(settings));
                var audio = new RecordingAudio();
                var owner = new Window { Width = 1280, Height = 720 };
                var fullscreen = new FullscreenLibraryWindow(new LibraryViewModel(path, host, ownsPlugins: false),
                    new SteamPlayRequest(new Opener()), audio: audio);
                owner.Show();
                var closed = fullscreen.RunAsync(owner);
                try
                {
                    await fullscreen.OperationTask;
                    var games = fullscreen.FindControl<ListBox>("GameList")!;
                    var uiSounds = fullscreen.FindControl<Button>("UiSoundsToggle")!;
                    var ambient = fullscreen.FindControl<Button>("AmbientAudioToggle")!;
                    var volume = fullscreen.FindControl<Slider>("FullscreenVolumeSlider")!;
                    var menu = fullscreen.FindControl<Button>("MainMenuButton")!;

                    games.Focus();
                    fullscreen.HandleController(GamepadButton.Right);
                    Assert.Equal(1, games.SelectedIndex);
                    Click(menu);
                    Click(fullscreen.FindControl<Button>("MainMenuSettingsButton")!);
                    Assert.Empty(audio.Played);
                    Assert.Equal(0.5, volume.Value);
                    Assert.Equal("UI sounds: Off", uiSounds.Content);
                    Assert.Equal("Ambient audio: Off", ambient.Content);

                    Click(uiSounds);
                    Click(ambient);
                    volume.Value = 0.7;
                    volume.Focus();
                    fullscreen.HandleController(GamepadButton.Right);
                    Assert.Equal(0.75, volume.Value, 8);
                    Assert.Equal(volume.Value, audio.Volume);
                    PumpUntil(() => audio.Played.Contains(FullscreenAudioCue.Activation), token);

                    Click(fullscreen.FindControl<Button>("CloseSettingsButton")!);
                    fullscreen.HandleController(GamepadButton.Back);
                    games.Focus();
                    var navigationCount = audio.Played.Count(cue => cue == FullscreenAudioCue.Navigation);
                    fullscreen.KeyPress(Key.Left, RawInputModifiers.None, PhysicalKey.ArrowLeft, "");
                    Assert.Equal(0, games.SelectedIndex);
                    PumpUntil(() => audio.Played.Count(cue => cue == FullscreenAudioCue.Navigation) > navigationCount, token);

                    var activationCount = audio.Played.Count(cue => cue == FullscreenAudioCue.Activation);
                    menu.Focus();
                    fullscreen.HandleController(GamepadButton.Accept);
                    PumpUntil(() => audio.Played.Count(cue => cue == FullscreenAudioCue.Activation) > activationCount, token);

                    var values = host.SettingsStore.GetAll(PluginHost.HostStatePluginId);
                    Assert.Equal("true", values["fullscreen.audio.ui.enabled"]);
                    Assert.Equal("true", values["fullscreen.audio.ambient.enabled"]);
                    Assert.Equal("0.75", values["fullscreen.audio.volume"]);
                }
                finally
                {
                    fullscreen.Close();
                    await closed;
                    owner.Close();
                }
                Assert.True(audio.Disposed);
            }, token);

            await DispatchAsync(session, async () =>
            {
                using var host = new PluginHost(PluginSurface.Fullscreen, settingsStore: new FilePluginSettingsStore(settings));
                var audio = new RecordingAudio();
                var owner = new Window { Width = 1280, Height = 720 };
                var fullscreen = new FullscreenLibraryWindow(new LibraryViewModel(path, host, ownsPlugins: false),
                    new SteamPlayRequest(new Opener()), audio: audio);
                owner.Show();
                var closed = fullscreen.RunAsync(owner);
                try
                {
                    await fullscreen.OperationTask;
                    Click(fullscreen.FindControl<Button>("MainMenuButton")!);
                    Click(fullscreen.FindControl<Button>("MainMenuSettingsButton")!);
                    Assert.Equal("UI sounds: On", fullscreen.FindControl<Button>("UiSoundsToggle")!.Content);
                    Assert.Equal("Ambient audio: On", fullscreen.FindControl<Button>("AmbientAudioToggle")!.Content);
                    Assert.Equal(0.75, fullscreen.FindControl<Slider>("FullscreenVolumeSlider")!.Value);
                    Assert.Equal(0.75, audio.Volume);

                    Click(fullscreen.FindControl<Button>("ResetSettingsButton")!);
                    Click(fullscreen.FindControl<Button>("ConfirmationConfirmButton")!);
                    Assert.Equal(FullscreenPreferences.Default, host.GetFullscreenPreferences());
                    Assert.Equal(0.5, audio.Volume);
                }
                finally
                {
                    fullscreen.Close();
                    await closed;
                    owner.Close();
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("NaN", 0.5)]
    [InlineData("Infinity", 0.5)]
    [InlineData("bad volume", 0.5)]
    [InlineData("-1.5", 0)]
    [InlineData("1.5", 1)]
    public void Fullscreen_audio_preferences_fall_back_or_clamp_persisted_values(string volume, double expected)
    {
        using var host = new PluginHost(PluginSurface.Fullscreen);
        host.SettingsStore.SetMany(PluginHost.HostStatePluginId, new Dictionary<string, string?>
        {
            ["fullscreen.audio.ui.enabled"] = "yes",
            ["fullscreen.audio.ambient.enabled"] = "nope",
            ["fullscreen.audio.volume"] = volume,
        });

        Assert.Equal(FullscreenPreferences.Default with { Volume = expected }, host.GetFullscreenPreferences());
        Assert.True(host.SetFullscreenPreferences(FullscreenPreferences.Default with { Volume = 10 }));
        Assert.Equal("1", host.SettingsStore.GetAll(PluginHost.HostStatePluginId)["fullscreen.audio.volume"]);
    }

    [Fact]
    public async Task Ambient_audio_pauses_for_focus_loss_and_tracked_games_and_resumes_after_both_clear()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-media-ambient-");
        try
        {
            var path = Path.Combine(directory.FullName, "library.sqlite");
            WriteFullscreenAudio(directory);
            var game = new Game(Guid.NewGuid(), "tracked", "Tracked game")
            {
                IsInstalled = true,
                GameActions = [new GameAction { Type = GameActionType.File, IsPlayAction = true, Path = "/usr/bin/true" }],
            };
            await SeedFullscreenGamesAsync(path, token, game);
            using var host = new PluginHost(PluginSurface.Fullscreen);
            Assert.True(host.SetFullscreenPreferences(FullscreenPreferences.Default with { AmbientAudioEnabled = true }));
            var rig = new StatusSessionRig(new ProcessIdentity(99103, 100103, 99103));
            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                await using var inhibition = new SessionSleepInhibition(new NoopSleepInhibition());
                await using var sessions = new DesktopGameSessionManager(rig, rig, rig.Delay, TimeProvider.System,
                    inhibition, new SessionOptions { PollInterval = TimeSpan.FromMilliseconds(10), ExitConfirmationSamples = 1 });
                var audio = new RecordingAudio();
                var owner = new Window { Width = 1280, Height = 720 };
                var fullscreen = new FullscreenLibraryWindow(new LibraryViewModel(path, host, ownsPlugins: false),
                    new SteamPlayRequest(new Opener()), sessions, audio: audio);
                owner.Show();
                var closed = fullscreen.RunAsync(owner);
                try
                {
                    await fullscreen.OperationTask;
                    SetHeadlessWindowActivation(fullscreen, true);
                    PumpUntil(() => audio.AmbientPlaying, token);
                    Assert.Equal(FullscreenAudioCue.Ambient, Assert.Single(audio.Played));

                    SetHeadlessWindowActivation(fullscreen, false);
                    Assert.False(audio.AmbientPlaying);
                    SetHeadlessWindowActivation(fullscreen, true);
                    Assert.True(audio.AmbientPlaying);

                    Click(fullscreen.FindControl<Button>("PlayButton")!);
                    await rig.Delay.WaitForEnterAsync(token);
                    Assert.True(sessions.HasActiveSession);
                    Assert.False(audio.AmbientPlaying);
                    SetHeadlessWindowActivation(fullscreen, false);
                    SetHeadlessWindowActivation(fullscreen, true);
                    Assert.False(audio.AmbientPlaying);
                    SetHeadlessWindowActivation(fullscreen, false);
                    rig.IsProcessPresent = false;
                    rig.Delay.ReleaseOnce();
                    await fullscreen.OperationTask;
                    Assert.False(sessions.HasActiveSession);
                    Assert.False(audio.AmbientPlaying);

                    SetHeadlessWindowActivation(fullscreen, true);
                    Assert.True(audio.AmbientPlaying);
                    Assert.Single(audio.Played);
                }
                finally
                {
                    fullscreen.Close();
                    await closed;
                    owner.Close();
                }
                Assert.True(audio.Disposed);
                Assert.False(audio.AmbientPlaying);
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Only_dedicated_details_with_a_valid_local_trailer_offer_the_desktop_handoff()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite trailer's files ");
        try
        {
            var path = Path.Combine(directory.FullName, "library.sqlite");
            var valid = new Game(Guid.NewGuid(), "../../outside", "Alpha with trailer") { IsInstalled = true };
            var missing = new Game(Guid.NewGuid(), "missing", "Bravo without trailer") { IsInstalled = true };
            await SeedFullscreenGamesAsync(path, token, valid, missing);
            var folder = directory.CreateSubdirectory(Path.Combine("fullscreen-media", "games", valid.Id.ToString("D")));
            var trailer = Path.Combine(folder.FullName, "trailer.mp4");
            File.WriteAllBytes(trailer, FullscreenMediaLocatorTests.TrailerHeader("mp4"));
            var opener = new Opener();

            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                using var host = new PluginHost(PluginSurface.Fullscreen);
                Assert.True(host.SetActiveFullscreenThemeId(FullscreenTheme.Ps5ishId));
                var owner = new Window { Width = 1280, Height = 720 };
                var fullscreen = new FullscreenLibraryWindow(new LibraryViewModel(path, host, ownsPlugins: false),
                    new SteamPlayRequest(new Opener()), audio: new RecordingAudio(), trailerOpener: opener);
                owner.Show();
                var closed = fullscreen.RunAsync(owner);
                try
                {
                    await fullscreen.OperationTask;
                    var games = fullscreen.FindControl<ListBox>("GameList")!;
                    var details = fullscreen.FindControl<Button>("DetailsButton")!;
                    var back = fullscreen.FindControl<Button>("DetailsBackButton")!;
                    var action = fullscreen.FindControl<Button>("PlayTrailerButton")!;
                    Assert.Equal(valid.Id, Assert.IsType<LibraryRow>(games.SelectedItem).Id);
                    Assert.False(action.IsVisible);

                    Click(details);
                    await fullscreen.OperationTask;
                    Assert.True(action.IsEffectivelyVisible);
                    back.Focus();
                    Assert.Same(back, fullscreen.FocusManager!.GetFocusedElement());
                    fullscreen.HandleController(GamepadButton.Left);
                    Assert.Same(action, fullscreen.FocusManager!.GetFocusedElement());
                    fullscreen.HandleController(GamepadButton.Accept);
                    var request = Assert.Single(opener.Requests);
                    Assert.Equal("/usr/bin/xdg-open", request.Executable);
                    Assert.Equal(trailer, Assert.Single(request.Arguments));

                    var replacement = Path.Combine(directory.FullName, "outside.mp4");
                    File.Move(trailer, replacement);
                    File.CreateSymbolicLink(trailer, replacement);
                    Click(action);
                    Assert.False(action.IsVisible);
                    Assert.Single(opener.Requests);
                    fullscreen.HandleController(GamepadButton.Back);
                    Click(details);
                    await fullscreen.OperationTask;
                    Assert.False(action.IsVisible);

                    fullscreen.HandleController(GamepadButton.Back);
                    games.SelectedIndex = 1;
                    Assert.Equal(missing.Id, Assert.IsType<LibraryRow>(games.SelectedItem).Id);
                    Click(details);
                    await fullscreen.OperationTask;
                    Assert.False(action.IsVisible);

                    fullscreen.HandleController(GamepadButton.Back);
                    File.Delete(trailer);
                    File.Move(replacement, trailer);
                    Click(fullscreen.FindControl<Button>("ThemeButton")!);
                    Click(fullscreen.FindControl<Button>("ThemeButton")!);
                    games.SelectedIndex = 0;
                    Click(details);
                    await fullscreen.OperationTask;
                    Assert.False(action.IsVisible);
                    Assert.Single(opener.Requests);
                }
                finally
                {
                    fullscreen.Close();
                    await closed;
                    owner.Close();
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(1920, 1080, 1.0, 13, (int)FullscreenCompactBand.Standard)]
    [InlineData(1280, 800, 1.0, 13, (int)FullscreenCompactBand.Compact)]
    [InlineData(2560, 1080, 1.0, 13, (int)FullscreenCompactBand.UltraWide)]
    [InlineData(3000, 1080, 1.0, 13, (int)FullscreenCompactBand.UltraWide)]
    [InlineData(1920, 1080, 1.0, 20, (int)FullscreenCompactBand.Compact)]
    [InlineData(2560, 1080, 1.0, 20, (int)FullscreenCompactBand.UltraWide)]
    [InlineData(2560, 1080, 1.0, 24, (int)FullscreenCompactBand.Compact)]
    [InlineData(1920, 720, 1.0, 13, (int)FullscreenCompactBand.Compact)]
    [InlineData(1920, 1080, 0.75, 13, (int)FullscreenCompactBand.Compact)]
    [InlineData(1920, 1080, 1.5, 13, (int)FullscreenCompactBand.Standard)]
    public void Compact_layout_resolves_bands_from_logical_size_scale_and_text(
        double width, double height, double scale, double fontSize, int expected)
    {
        Assert.Equal((FullscreenCompactBand)expected,
            FullscreenCompactLayout.Resolve(width, height, scale, fontSize));
    }

    [Fact]
    public void Compact_layout_rejects_unusable_size_measurements()
    {
        Assert.Equal(FullscreenCompactBand.Standard,
            FullscreenCompactLayout.Resolve(double.NaN, 1080, 1, 13));
        Assert.Equal(FullscreenCompactBand.Standard,
            FullscreenCompactLayout.Resolve(1920, double.PositiveInfinity, 1, 13));
        Assert.Equal(FullscreenCompactBand.Standard,
            FullscreenCompactLayout.Resolve(0, 0, double.NaN, double.NaN));
    }

    [Fact]
    public void Compact_layout_hysteresis_holds_a_band_across_its_boundary()
    {
        // 1520x800 is inside the dead zone: a cold resolve is Standard, but a Compact window holds.
        Assert.Equal(FullscreenCompactBand.Standard,
            FullscreenCompactLayout.Resolve(1520, 800, 1, 13));
        Assert.Equal(FullscreenCompactBand.Compact,
            FullscreenCompactLayout.Resolve(1520, 800, 1, 13, FullscreenCompactBand.Compact));

        // 2220x1080 is below the ultrawide entry aspect but inside the ultrawide hold zone.
        Assert.Equal(FullscreenCompactBand.UltraWide,
            FullscreenCompactLayout.Resolve(2220, 1080, 1, 13, FullscreenCompactBand.UltraWide));
        Assert.Equal(FullscreenCompactBand.Standard,
            FullscreenCompactLayout.Resolve(2220, 1080, 1, 13));
    }

    [Fact]
    public async Task Compact_theme_cycles_persists_and_unknown_ids_fall_back_to_Grid()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-compact-theme-");
        try
        {
            var path = Path.Combine(directory.FullName, "library.sqlite");
            var settingsRoot = Path.Combine(directory.FullName, "plugin-settings");
            await SeedFullscreenGamesAsync(path, token,
                new Game(Guid.NewGuid(), "alpha", "Alpha") { IsInstalled = true },
                new Game(Guid.NewGuid(), "bravo", "Bravo") { IsInstalled = true },
                new Game(Guid.NewGuid(), "charlie", "Charlie") { IsInstalled = true });

            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                var owner = new Window { Width = 1280, Height = 800 };
                using (var host = new PluginHost(
                    PluginSurface.Desktop | PluginSurface.Fullscreen,
                    settingsStore: new FilePluginSettingsStore(settingsRoot)))
                {
                    var fullscreen = new FullscreenLibraryWindow(
                        new LibraryViewModel(path, host, ownsPlugins: false), new SteamPlayRequest(new Opener()));
                    owner.Show();
                    var closed = fullscreen.RunAsync(owner);
                    try
                    {
                        await fullscreen.OperationTask;
                        var games = fullscreen.FindControl<ListBox>("GameList")!;
                        var theme = fullscreen.FindControl<Button>("ThemeButton")!;
                        var selected = Assert.IsType<LibraryRow>(games.SelectedItem);
                        Assert.Equal("Theme: Grid", theme.Content);
                        Assert.Equal(FullscreenCompactBand.Standard, fullscreen.CompactBand);

                        Click(theme);
                        Assert.Equal("Theme: PS5ish", theme.Content);
                        Click(theme);
                        Assert.Equal("Theme: Compact", theme.Content);
                        Assert.Equal(FullscreenTheme.CompactId, host.GetActiveFullscreenThemeId());
                        Assert.Equal(selected.Id, Assert.IsType<LibraryRow>(games.SelectedItem).Id);
                        Assert.Contains("compact-list", games.Classes);
                        Assert.Equal(FullscreenCompactBand.Compact, fullscreen.CompactBand);
                        fullscreen.UpdateLayout();
                        Assert.Contains(games.GetVisualDescendants().OfType<VirtualizingStackPanel>(),
                            panel => panel.Orientation == Avalonia.Layout.Orientation.Vertical);

                        fullscreen.HandleController(GamepadButton.Start);
                        Click(fullscreen.FindControl<Button>("MainMenuSettingsButton")!);
                        Assert.Equal(
                            ["Grid", "PS5ish", "Compact"],
                            fullscreen.FindControl<StackPanel>("SettingsThemeChoices")!.Children.Cast<Button>()
                                .Select(button => (string)button.Content!));
                        fullscreen.HandleController(GamepadButton.Back);
                        fullscreen.HandleController(GamepadButton.Back);
                    }
                    finally
                    {
                        fullscreen.Close();
                        await closed;
                    }
                }

                using (var restartedHost = new PluginHost(
                    PluginSurface.Desktop | PluginSurface.Fullscreen,
                    settingsStore: new FilePluginSettingsStore(settingsRoot)))
                {
                    Assert.Equal(FullscreenTheme.CompactId, restartedHost.GetActiveFullscreenThemeId());
                    var reopened = new FullscreenLibraryWindow(
                        new LibraryViewModel(path, restartedHost, ownsPlugins: false), new SteamPlayRequest(new Opener()));
                    var reopenedClosed = reopened.RunAsync(owner);
                    try
                    {
                        await reopened.OperationTask;
                        Assert.Equal("Theme: Compact", reopened.FindControl<Button>("ThemeButton")!.Content);
                        Assert.DoesNotContain("carousel", reopened.FindControl<ListBox>("GameList")!.Classes);

                        Assert.True(restartedHost.SetActiveFullscreenThemeId("Playnite_builtin_UnknownCompact"));
                    }
                    finally
                    {
                        reopened.Close();
                        await reopenedClosed;
                    }

                    var fallback = new FullscreenLibraryWindow(
                        new LibraryViewModel(path, restartedHost, ownsPlugins: false), new SteamPlayRequest(new Opener()));
                    var fallbackClosed = fallback.RunAsync(owner);
                    try
                    {
                        await fallback.OperationTask;
                        Assert.Equal("Theme: Grid", fallback.FindControl<Button>("ThemeButton")!.Content);
                        Assert.DoesNotContain("compact-list", fallback.FindControl<ListBox>("GameList")!.Classes);
                        Assert.Equal("Playnite_builtin_UnknownCompact",
                            restartedHost.GetActiveFullscreenThemeId());
                    }
                    finally
                    {
                        fallback.Close();
                        await fallbackClosed;
                    }
                }

                owner.Close();
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Compact_preserves_the_selected_game_and_scrolls_it_into_view_across_all_presets()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-compact-selection-");
        try
        {
            var path = Path.Combine(directory.FullName, "library.sqlite");
            var games = Enumerable.Range(0, 65)
                .Select(index => new Game(Guid.NewGuid(), $"local-{index}", $"Game {index:D2}") { IsInstalled = true })
                .ToArray();
            await SeedFullscreenGamesAsync(path, token, games);
            var expected = games[55];

            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                using var host = new PluginHost(PluginSurface.Fullscreen);
                var owner = new Window { Width = 1280, Height = 800 };
                var fullscreen = new FullscreenLibraryWindow(
                    new LibraryViewModel(path, host, ownsPlugins: false), new SteamPlayRequest(new Opener()));
                owner.Show();
                var closed = fullscreen.RunAsync(owner);
                try
                {
                    await fullscreen.OperationTask;
                    var list = fullscreen.FindControl<ListBox>("GameList")!;
                    var theme = fullscreen.FindControl<Button>("ThemeButton")!;
                    list.SelectedIndex = 55;
                    fullscreen.UpdateLayout();
                    Assert.Equal(expected.Id, Assert.IsType<LibraryRow>(list.SelectedItem).Id);

                    foreach (var label in new[] { "PS5ish", "Compact", "Grid" })
                    {
                        Click(theme);
                        Assert.Equal($"Theme: {label}", theme.Content);
                        Assert.Equal(expected.Id, Assert.IsType<LibraryRow>(list.SelectedItem).Id);
                        fullscreen.UpdateLayout();
                        PumpUntil(() =>
                        {
                            fullscreen.UpdateLayout();
                            return list.ContainerFromIndex(55) is not null;
                        }, token);
                        Assert.NotNull(list.ContainerFromIndex(55));
                    }

                    Assert.Equal("Theme: Grid", theme.Content);
                }
                finally
                {
                    fullscreen.Close();
                    await closed;
                    owner.Close();
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Compact_controller_and_keyboard_navigation_stay_in_the_vertical_list_and_jump_by_stride()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-compact-nav-");
        try
        {
            var path = Path.Combine(directory.FullName, "library.sqlite");
            await SeedFullscreenGamesAsync(path, token,
                Enumerable.Range(0, 40)
                    .Select(index => new Game(Guid.NewGuid(), $"local-{index}", $"Game {index:D2}")
                    {
                        IsInstalled = true,
                        GameActions =
                        [
                            new GameAction { Type = GameActionType.File, IsPlayAction = true, Path = "/usr/bin/true" },
                        ],
                    })
                    .ToArray());

            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                using var host = new PluginHost(PluginSurface.Fullscreen);
                Assert.True(host.SetActiveFullscreenThemeId(FullscreenTheme.CompactId));
                var owner = new Window { Width = 1280, Height = 800 };
                var fullscreen = new FullscreenLibraryWindow(
                    new LibraryViewModel(path, host, ownsPlugins: false), new SteamPlayRequest(new Opener()));
                owner.Show();
                var closed = fullscreen.RunAsync(owner);
                try
                {
                    await fullscreen.OperationTask;
                    var games = fullscreen.FindControl<ListBox>("GameList")!;
                    Assert.Equal(0, games.SelectedIndex);
                    Assert.Same(games, fullscreen.FocusManager!.GetFocusedElement());

                    fullscreen.HandleController(GamepadButton.Down);
                    Assert.Equal(1, games.SelectedIndex);
                    fullscreen.HandleController(GamepadButton.Up);
                    Assert.Equal(0, games.SelectedIndex);
                    fullscreen.HandleController(GamepadButton.Up);
                    Assert.Equal(0, games.SelectedIndex);

                    fullscreen.HandleController(GamepadButton.RightShoulder);
                    Assert.Equal(FullscreenTheme.CompactJumpStride, games.SelectedIndex);
                    fullscreen.HandleController(GamepadButton.RightShoulder);
                    Assert.Equal(FullscreenTheme.CompactJumpStride * 2, games.SelectedIndex);
                    fullscreen.HandleController(GamepadButton.LeftShoulder);
                    Assert.Equal(FullscreenTheme.CompactJumpStride, games.SelectedIndex);

                    fullscreen.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, "");
                    Assert.Equal(FullscreenTheme.CompactJumpStride + 1, games.SelectedIndex);
                    fullscreen.KeyPress(Key.Up, RawInputModifiers.None, PhysicalKey.ArrowUp, "");
                    Assert.Equal(FullscreenTheme.CompactJumpStride, games.SelectedIndex);
                    fullscreen.KeyPress(Key.PageDown, RawInputModifiers.None, PhysicalKey.PageDown, "");
                    Assert.Equal(FullscreenTheme.CompactJumpStride * 2, games.SelectedIndex);
                    fullscreen.KeyPress(Key.PageUp, RawInputModifiers.None, PhysicalKey.PageUp, "");
                    Assert.Equal(FullscreenTheme.CompactJumpStride, games.SelectedIndex);

                    // Left reaches the host details action; Right returns to the list.
                    fullscreen.HandleController(GamepadButton.Left);
                    Assert.Same(fullscreen.FindControl<Button>("DetailsButton"),
                        fullscreen.FocusManager.GetFocusedElement());
                    fullscreen.HandleController(GamepadButton.Right);
                    Assert.Same(games, fullscreen.FocusManager.GetFocusedElement());
                    Assert.True(fullscreen.FindControl<Button>("PlayButton")!.IsEffectivelyVisible);
                    fullscreen.HandleController(GamepadButton.Right);
                    Assert.Same(fullscreen.FindControl<Button>("ShowcaseDetailsButton"),
                        fullscreen.FocusManager.GetFocusedElement());
                }
                finally
                {
                    fullscreen.Close();
                    await closed;
                    owner.Close();
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Compact_opens_details_filters_search_main_menu_and_notifications_and_restores_focus()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-compact-overlays-");
        try
        {
            var path = Path.Combine(directory.FullName, "library.sqlite");
            await SeedFullscreenGamesAsync(path, token,
                new Game(Guid.NewGuid(), "alpha", "Alpha") { IsInstalled = true },
                new Game(Guid.NewGuid(), "bravo", "Bravo") { IsInstalled = true },
                new Game(Guid.NewGuid(), "charlie", "Charlie") { IsInstalled = true });

            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                using var host = new PluginHost(PluginSurface.Fullscreen);
                Assert.True(host.SetActiveFullscreenThemeId(FullscreenTheme.CompactId));
                var owner = new Window { Width = 1280, Height = 800 };
                var fullscreen = new FullscreenLibraryWindow(
                    new LibraryViewModel(path, host, ownsPlugins: false), new SteamPlayRequest(new Opener()));
                owner.Show();
                var closed = fullscreen.RunAsync(owner);
                try
                {
                    await fullscreen.OperationTask;
                    var games = fullscreen.FindControl<ListBox>("GameList")!;
                    var details = fullscreen.FindControl<ScrollViewer>("DetailsPanel")!;
                    var detailsButton = fullscreen.FindControl<Button>("DetailsButton")!;
                    Click(detailsButton);
                    await fullscreen.OperationTask;
                    Assert.True(details.IsVisible);
                    Assert.Contains("immersive", details.Classes);
                    fullscreen.UpdateLayout();
                    var compactTitle = Assert.Single(details.GetVisualDescendants().OfType<TextBlock>(),
                        text => text.Name == "CompactDetailsTitle");
                    Assert.Equal("Alpha", compactTitle.Text);
                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(details.IsVisible);
                    Assert.Same(games, fullscreen.FocusManager!.GetFocusedElement());

                    var filter = fullscreen.FindControl<Button>("FilterButton")!;
                    Click(filter);
                    Assert.True(fullscreen.FindControl<Border>("FilterOverlay")!.IsVisible);
                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(fullscreen.FindControl<Border>("FilterOverlay")!.IsVisible);
                    Assert.Same(games, fullscreen.FocusManager.GetFocusedElement());

                    var search = fullscreen.FindControl<Button>("SearchButton")!;
                    search.Focus();
                    Click(search);
                    Assert.True(fullscreen.FindControl<Border>("SearchPanel")!.IsVisible);
                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(fullscreen.FindControl<Border>("SearchPanel")!.IsVisible);
                    Assert.Same(search, fullscreen.FocusManager.GetFocusedElement());

                    var menu = fullscreen.FindControl<Button>("MainMenuButton")!;
                    menu.Focus();
                    Click(menu);
                    Assert.True(fullscreen.FindControl<Border>("MainMenuOverlay")!.IsVisible);
                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(fullscreen.FindControl<Border>("MainMenuOverlay")!.IsVisible);
                    Assert.Same(menu, fullscreen.FocusManager.GetFocusedElement());

                    var notifications = fullscreen.FindControl<Button>("NotificationsButton")!;
                    notifications.Focus();
                    Click(notifications);
                    Assert.True(fullscreen.FindControl<Border>("NotificationsOverlay")!.IsVisible);
                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(fullscreen.FindControl<Border>("NotificationsOverlay")!.IsVisible);
                    Assert.Same(notifications, fullscreen.FocusManager.GetFocusedElement());
                }
                finally
                {
                    fullscreen.Close();
                    await closed;
                    owner.Close();
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Compact_game_status_overlay_hides_and_restores_the_list_focus()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-compact-status-");
        try
        {
            var path = Path.Combine(directory.FullName, "library.sqlite");
            var tracked = new Game(Guid.NewGuid(), "tracked", "A Tracked Game")
            {
                IsInstalled = true,
                GameActions =
                [
                    new GameAction { Type = GameActionType.File, IsPlayAction = true, Path = "/usr/bin/true" },
                ],
            };
            await SeedFullscreenGamesAsync(path, token, tracked);

            using var host = new PluginHost(PluginSurface.Desktop | PluginSurface.Fullscreen);
            Assert.True(host.SetActiveFullscreenThemeId(FullscreenTheme.CompactId));
            var rig = new StatusSessionRig(new ProcessIdentity(99113, 100113, 99113));
            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                await using var inhibition = new SessionSleepInhibition(new NoopSleepInhibition());
                await using var sessions = new DesktopGameSessionManager(
                    rig, rig, rig.Delay, TimeProvider.System, inhibition,
                    new SessionOptions { PollInterval = TimeSpan.FromMilliseconds(10), ExitConfirmationSamples = 1 });
                var owner = new Window { Width = 1280, Height = 800 };
                var fullscreen = new FullscreenLibraryWindow(
                    new LibraryViewModel(path, host, ownsPlugins: false), new SteamPlayRequest(new Opener()), sessions);
                owner.Show();
                var closed = fullscreen.RunAsync(owner);
                try
                {
                    await fullscreen.OperationTask;
                    var games = fullscreen.FindControl<ListBox>("GameList")!;
                    var overlay = fullscreen.FindControl<Border>("GameStatusOverlay")!;
                    Click(fullscreen.FindControl<Button>("PlayButton")!);
                    await rig.Delay.WaitForEnterAsync(token);
                    PumpUntil(() => overlay.IsVisible, token);
                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(overlay.IsVisible);
                    Assert.Same(games, fullscreen.FocusManager!.GetFocusedElement());

                    fullscreen.HandleController(GamepadButton.Start);
                    Assert.True(overlay.IsVisible);
                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(overlay.IsVisible);

                    rig.IsProcessPresent = false;
                    rig.Delay.ReleaseOnce();
                    await fullscreen.OperationTask;
                    Dispatcher.UIThread.RunJobs();
                    Assert.False(sessions.HasActiveSession);
                    Assert.False(overlay.IsVisible);
                    Assert.Same(games, fullscreen.FocusManager.GetFocusedElement());
                }
                finally
                {
                    fullscreen.Close();
                    await closed;
                    owner.Close();
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(1920, 1080, 13, (int)FullscreenCompactBand.Standard)]
    [InlineData(1280, 800, 13, (int)FullscreenCompactBand.Compact)]
    [InlineData(2560, 1080, 13, (int)FullscreenCompactBand.UltraWide)]
    [InlineData(1920, 1080, 20, (int)FullscreenCompactBand.Compact)]
    public async Task Compact_keeps_selection_action_and_hints_readable_at_each_target_size(
        double width, double height, double fontSize, int expectedBandValue)
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-compact-size-");
        try
        {
            var path = Path.Combine(directory.FullName, "library.sqlite");
            const string longTitle = "Contrôle parental — これは非常に長い翻訳済みのゲームタイトルです";
            var game = new Game(Guid.NewGuid(), "long", longTitle) { IsInstalled = true };
            await SeedFullscreenGamesAsync(path, token,
                game,
                new Game(Guid.NewGuid(), "missing", "Missing artwork") { IsInstalled = true });

            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                using var host = new PluginHost(PluginSurface.Fullscreen);
                Assert.True(host.SetActiveFullscreenThemeId(FullscreenTheme.CompactId));
                var owner = new Window { Width = (int)width, Height = (int)height };
                var fullscreen = new FullscreenLibraryWindow(
                    new LibraryViewModel(path, host, ownsPlugins: false), new SteamPlayRequest(new Opener()))
                {
                    WindowState = WindowState.Normal,
                    Width = width,
                    Height = height,
                    FontSize = fontSize,
                };
                owner.Show();
                var closed = fullscreen.RunAsync(owner);
                try
                {
                    await fullscreen.OperationTask;
                    fullscreen.UpdateLayout();
                    var expectedBand = (FullscreenCompactBand)expectedBandValue;
                    Assert.Equal(expectedBand, fullscreen.CompactBand);
                    Assert.True(fullscreen.Classes.Contains("compact-layout"));
                    Assert.Equal(expectedBand == FullscreenCompactBand.Compact,
                        fullscreen.Classes.Contains("compact-band-compact"));
                    Assert.Equal(expectedBand == FullscreenCompactBand.UltraWide,
                        fullscreen.Classes.Contains("compact-band-ultrawide"));

                    var games = fullscreen.FindControl<ListBox>("GameList")!;
                    Assert.Contains("compact-list", games.Classes);
                    fullscreen.UpdateLayout();
                    Assert.Contains(games.GetVisualDescendants().OfType<VirtualizingStackPanel>(),
                        panel => panel.Orientation == Avalonia.Layout.Orientation.Vertical);

                    var title = fullscreen.FindControl<TextBlock>("ShowcaseTitle")!;
                    Assert.True(title.IsEffectivelyVisible);
                    Assert.Equal(longTitle, title.Text);
                    Assert.True(fullscreen.FindControl<Button>("PlayButton")!.IsEffectivelyVisible);
                    var hints = fullscreen.FindControl<TextBlock>("ControllerHintText")!;
                    Assert.True(fullscreen.FindControl<Border>("ControllerHintsBar")!.IsEffectivelyVisible);
                    Assert.Contains("Up/Down Browse", hints.Text);
                    Assert.Contains("B / Esc", hints.Text);
                    Assert.Contains("Left/Right Actions", hints.Text);

                    var selected = Assert.Single(games.GetVisualDescendants().OfType<ListBoxItem>(),
                        item => item.IsSelected);
                    fullscreen.UpdateLayout();
                    Assert.NotEmpty(selected.GetVisualDescendants().OfType<TextBlock>()
                        .Where(text => text.Text == longTitle && text.IsEffectivelyVisible));
                    var fallback = selected.GetVisualDescendants().OfType<TextBlock>()
                        .FirstOrDefault(text => text.Name == "CompactFallbackTitle");
                    Assert.NotNull(fallback);
                    Assert.True(fallback.IsVisible);

                    Click(fullscreen.FindControl<Button>("DetailsButton")!);
                    await fullscreen.OperationTask;
                    fullscreen.UpdateLayout();
                    var detailTitle = Assert.Single(
                        fullscreen.FindControl<ScrollViewer>("DetailsPanel")!.GetVisualDescendants().OfType<TextBlock>(),
                        text => text.Name == "CompactDetailsTitle");
                    Assert.True(detailTitle.IsEffectivelyVisible);
                    Assert.Equal(longTitle, detailTitle.Text);
                    Assert.True(detailTitle.Bounds.Height > 0);
                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(fullscreen.FindControl<ScrollViewer>("DetailsPanel")!.IsVisible);
                }
                finally
                {
                    fullscreen.Close();
                    await closed;
                    owner.Close();
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Compact_virtualizes_ten_thousand_games_and_band_changes_do_no_reload_or_artwork_decode()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-compact-10000-");
        try
        {
            var path = Path.Combine(directory.FullName, "library.sqlite");
            var malformed = Path.Combine(directory.FullName, "cover.png");
            await File.WriteAllTextAsync(malformed, "this is not an image", token);
            var seeded = Enumerable.Range(0, 10_000)
                .Select(index => new Game(Guid.NewGuid(), $"local-{index}", $"Game {index:D5}")
                {
                    IsInstalled = true,
                    CoverImage = index is >= 4995 and <= 5010 ? "cover.png"
                        : index < 7 ? "valid.png"
                        : null,
                })
                .ToArray();
            await SeedFullscreenGamesAsync(path, token, seeded);

            var lazyActivations = 0;
            using var host = new PluginHost(PluginSurface.Fullscreen);
            Assert.True(host.SetActiveFullscreenThemeId(FullscreenTheme.CompactId));
            host.RegisterLazy(
                new PluginDescriptor("smoke.compact-unused", Guid.Empty, "Unused compact plugin", new Version(1, 0),
                    PluginLoadKind.ExternalAssembly, PluginSurface.Fullscreen,
                    PluginCapabilityKind.Commands, new PluginEntryPoints(Fullscreen: "unused.dll")),
                () =>
                {
                    lazyActivations++;
                    throw new InvalidOperationException("A band change activated a plugin.");
                });

            var opener = new Opener();
            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                using (var artwork = new RenderTargetBitmap(new PixelSize(1600, 1600)))
                {
                    using (var drawing = artwork.CreateDrawingContext())
                    {
                        drawing.FillRectangle(Brushes.DarkSlateBlue, new Rect(0, 0, 1600, 1600));
                    }

                    artwork.Save(Path.Combine(directory.FullName, "valid.png"), PngBitmapEncoderOptions.Default);
                }

                var model = new LibraryViewModel(path, host, ownsPlugins: false);
                var owner = new Window { Width = 1920, Height = 1080 };
                var fullscreen = new FullscreenLibraryWindow(model, new SteamPlayRequest(opener))
                {
                    WindowState = WindowState.Normal,
                    Width = 1920,
                    Height = 1080,
                };
                owner.Show();
                var closed = fullscreen.RunAsync(owner);
                try
                {
                    await fullscreen.OperationTask;
                    fullscreen.UpdateLayout();
                    var games = fullscreen.FindControl<ListBox>("GameList")!;
                    Assert.Equal(10_000, games.ItemCount);
                    Assert.Equal(FullscreenCompactBand.Standard, fullscreen.CompactBand);

                    // The loader schedules file IO and decode off the calling thread; the smoke
                    // controller loop below must not wait for either.
                    using (var loader = new LibraryArtworkLoader(path))
                    {
                        var decode = loader.LoadBitmapAsync(model.Rows[1], ArtworkSlot.Cover, 288, token);
                        Assert.False(decode.IsCompleted);
                        Assert.NotNull(await decode);
                    }

                    games.SelectedIndex = 5000;
                    fullscreen.UpdateLayout();
                    PumpUntil(() =>
                    {
                        fullscreen.UpdateLayout();
                        return games.ContainerFromIndex(5000) is not null;
                    }, token);

                    var realized = games.GetVisualDescendants().OfType<ListBoxItem>().Count();
                    Assert.InRange(realized, 4, 32);

                    var selected = Assert.IsType<LibraryRow>(games.SelectedItem);
                    var source = games.ItemsSource;
                    var applications = fullscreen.CompactLayoutApplications;
                    var diagnostics = host.Diagnostics.Count;

                    // A band change keeps the same page, selection, plugin state and network/launch work.
                    fullscreen.Width = 2560;
                    fullscreen.Height = 1080;
                    fullscreen.UpdateLayout();
                    PumpUntil(() => fullscreen.CompactBand == FullscreenCompactBand.UltraWide, token);
                    Assert.Equal(applications + 1, fullscreen.CompactLayoutApplications);
                    Assert.Same(source, games.ItemsSource);
                    Assert.Equal(10_000, games.ItemCount);
                    Assert.Equal(selected.Id, Assert.IsType<LibraryRow>(games.SelectedItem).Id);
                    PumpUntil(() =>
                    {
                        fullscreen.UpdateLayout();
                        return games.ContainerFromIndex(games.SelectedIndex) is not null;
                    }, token);
                    Assert.Equal(0, lazyActivations);
                    Assert.Equal(diagnostics, host.Diagnostics.Count);
                    Assert.Empty(opener.Requests);

                    // A resize inside the same band does not re-apply the variant.
                    fullscreen.Width = 2570;
                    fullscreen.UpdateLayout();
                    PumpUntil(() => Math.Abs(fullscreen.Bounds.Width - 2570) < 2, token);
                    Assert.Equal(applications + 1, fullscreen.CompactLayoutApplications);

                    // Crossing back to the handheld band re-applies once and keeps the selection.
                    fullscreen.Width = 1280;
                    fullscreen.Height = 800;
                    fullscreen.UpdateLayout();
                    PumpUntil(() => fullscreen.CompactBand == FullscreenCompactBand.Compact, token);
                    Assert.Equal(applications + 2, fullscreen.CompactLayoutApplications);
                    Assert.Equal(selected.Id, Assert.IsType<LibraryRow>(games.SelectedItem).Id);
                    PumpUntil(() =>
                    {
                        fullscreen.UpdateLayout();
                        return games.ContainerFromIndex(games.SelectedIndex) is not null;
                    }, token);
                    Assert.InRange(games.GetVisualDescendants().OfType<ListBoxItem>().Count(), 4, 32);
                    Assert.Equal(0, lazyActivations);
                    Assert.Empty(opener.Requests);

                    // Controller movement over rows with real (large) artwork starts decode work
                    // asynchronously; the handler itself must stay under a frame.
                    fullscreen.KeyPress(Key.Home, RawInputModifiers.None, PhysicalKey.Home, "");
                    Assert.Equal(0, games.SelectedIndex);
                    var timings = new List<double>();
                    for (var step = 0; step < 6; step++)
                    {
                        var watch = System.Diagnostics.Stopwatch.StartNew();
                        fullscreen.HandleController(GamepadButton.Down);
                        watch.Stop();
                        timings.Add(watch.Elapsed.TotalMilliseconds);
                    }

                    var max = timings.Max();
                    Console.WriteLine($"Compact navigation timings (ms): {string.Join(", ", timings.Select(ms => ms.ToString("F2")))}");
                    Assert.Equal(6, games.SelectedIndex);
                    Assert.True(max < 33,
                        $"Compact navigation added a frame above 33 ms: max {max:F2} ms, samples {string.Join(", ", timings.Select(ms => ms.ToString("F2")))}.");

                    // The valid artwork path still decodes asynchronously.
                    fullscreen.UpdateLayout();
                    var artworkTile = Assert.Single(games.GetVisualDescendants().OfType<ListBoxItem>(),
                        item => item.IsSelected);
                    var artworkCover = Assert.Single(artworkTile.GetVisualDescendants().OfType<Image>());
                    await WaitForArtworkAsync(artworkCover, token);
                    Assert.IsType<Bitmap>(artworkCover.Source);

                    // Malformed art never blocks the handler and falls back to readable text.
                    games.SelectedIndex = 5006;
                    games.ScrollIntoView(5006);
                    fullscreen.UpdateLayout();
                    PumpUntil(() =>
                    {
                        fullscreen.UpdateLayout();
                        var selected = games.GetVisualDescendants().OfType<ListBoxItem>().FirstOrDefault(item => item.IsSelected);
                        return selected?.GetVisualDescendants().OfType<TextBlock>()
                            .FirstOrDefault(text => text.Name == "CompactFallbackTitle")?.IsVisible == true;
                    }, token);
                    var selectedTile = Assert.Single(games.GetVisualDescendants().OfType<ListBoxItem>(),
                        item => item.IsSelected);
                    var fallback = selectedTile.GetVisualDescendants().OfType<TextBlock>()
                        .FirstOrDefault(text => text.Name == "CompactFallbackTitle");
                    Assert.NotNull(fallback);
                    Assert.True(fallback.IsVisible);
                    Assert.Equal(Assert.IsType<LibraryRow>(games.SelectedItem).Name, fallback.Text);

                    // A layout switch is measured separately from navigation.
                    var switchWatch = System.Diagnostics.Stopwatch.StartNew();
                    Click(fullscreen.FindControl<Button>("ThemeButton")!);
                    switchWatch.Stop();
                    Console.WriteLine($"Compact layout switch (ms): {switchWatch.Elapsed.TotalMilliseconds:F2}");
                    Assert.Equal("Theme: Grid", fullscreen.FindControl<Button>("ThemeButton")!.Content);
                    Assert.True(switchWatch.Elapsed.TotalMilliseconds < 33,
                        $"Compact layout switch added a frame above 33 ms: {switchWatch.Elapsed.TotalMilliseconds:F2} ms.");
                    Click(fullscreen.FindControl<Button>("ThemeButton")!);
                    Assert.Equal("Theme: PS5ish", fullscreen.FindControl<Button>("ThemeButton")!.Content);
                    Click(fullscreen.FindControl<Button>("ThemeButton")!);
                    Assert.Equal("Theme: Compact", fullscreen.FindControl<Button>("ThemeButton")!.Content);
                    Assert.Equal(10_000, games.ItemCount);
                    Assert.Equal(0, lazyActivations);
                    Assert.Empty(opener.Requests);
                }
                finally
                {
                    fullscreen.Close();
                    await closed;
                    owner.Close();
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static void WriteFullscreenAudio(DirectoryInfo library)
    {
        var folder = library.CreateSubdirectory(Path.Combine("fullscreen-media", "audio"));
        var wave = FullscreenMediaLocatorTests.MakeWave();
        foreach (var file in new[] { "navigation.wav", "activation.wav", "background.wav" })
        {
            File.WriteAllBytes(Path.Combine(folder.FullName, file), wave);
        }
    }

    private static void SetHeadlessWindowActivation(Window window, bool active)
    {
        // The headless backend has no window manager to deliver activation changes.
        var method = active ? "HandleActivated" : "HandleDeactivated";
        typeof(WindowBase).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, null);
    }

    private sealed class RecordingAudio : IFullscreenAudioPlayer
    {
        public List<FullscreenAudioCue> Played { get; } = [];
        public bool AmbientPlaying { get; private set; }
        public double Volume { get; private set; }
        public bool Disposed { get; private set; }

        public void Play(FullscreenAudioCue cue, byte[] wave)
        {
            Assert.False(Disposed);
            Assert.Equal(FullscreenMediaLocatorTests.MakeWave(), wave);
            Played.Add(cue);
            AmbientPlaying |= cue == FullscreenAudioCue.Ambient;
        }

        public void SetVolume(double volume) => Volume = volume;

        public void SetAmbientPaused(bool paused) => AmbientPlaying = !paused;

        public void Stop(FullscreenAudioCue cue)
        {
            if (cue == FullscreenAudioCue.Ambient)
            {
                AmbientPlaying = false;
            }
        }

        public void Dispose()
        {
            Disposed = true;
            AmbientPlaying = false;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Game_status_overlay_tracks_a_session_hides_without_stopping_and_restores_focus(bool ps5ish)
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-game-status-hide-");
        try
        {
            var artFixture = Path.Combine(RepositoryRoot(), "tests", "fixtures", "v10-assets", "files",
                "10000000-0000-0000-0000-000000000001");
            File.Copy(Path.Combine(artFixture, "reddit.png"), Path.Combine(directory.FullName, "cover.png"));
            var path = Path.Combine(directory.FullName, "library.sqlite");
            var tracked = new Game(Guid.NewGuid(), "tracked", "A Tracked Game")
            {
                IsInstalled = true,
                CoverImage = "cover.png",
                GameActions =
                [
                    new GameAction { Type = GameActionType.File, IsPlayAction = true, Path = "/usr/bin/true" },
                ],
            };
            var other = new Game(Guid.NewGuid(), "other", "B Other Game") { IsInstalled = true };
            await SeedFullscreenGamesAsync(path, token, tracked, other);

            using var host = new PluginHost(PluginSurface.Desktop | PluginSurface.Fullscreen);
            if (ps5ish)
            {
                Assert.True(host.SetActiveFullscreenThemeId(FullscreenTheme.Ps5ishId));
            }

            var rig = new StatusSessionRig(new ProcessIdentity(99101, 100101, 99101));
            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                await using var sleepInhibition = new SessionSleepInhibition(new NoopSleepInhibition());
                await using var sessions = new DesktopGameSessionManager(
                    rig, rig, rig.Delay, TimeProvider.System, sleepInhibition,
                    new SessionOptions { PollInterval = TimeSpan.FromMilliseconds(10), ExitConfirmationSamples = 1 });
                var owner = new Window { Width = 1280, Height = 720 };
                var fullscreen = new FullscreenLibraryWindow(
                    new LibraryViewModel(path, host, ownsPlugins: false), new SteamPlayRequest(new Opener()), sessions);
                owner.Show();
                var closed = fullscreen.RunAsync(owner);
                try
                {
                    await fullscreen.OperationTask;
                    var games = fullscreen.FindControl<ListBox>("GameList")!;
                    var playButton = fullscreen.FindControl<Button>("PlayButton")!;
                    var overlay = fullscreen.FindControl<Border>("GameStatusOverlay")!;
                    var title = fullscreen.FindControl<TextBlock>("GameStatusTitle")!;
                    var state = fullscreen.FindControl<TextBlock>("GameStatusState")!;
                    var elapsed = fullscreen.FindControl<TextBlock>("GameStatusElapsed")!;
                    var cover = fullscreen.FindControl<Image>("GameStatusCover")!;
                    var hide = fullscreen.FindControl<Button>("GameStatusHideButton")!;

                    Assert.Equal(tracked.Id, Assert.IsType<LibraryRow>(games.SelectedItem).Id);
                    games.Focus();
                    Click(playButton);

                    await rig.Delay.WaitForEnterAsync(token);
                    PumpUntil(() => overlay.IsVisible && state.Text == "Running…", token);

                    Assert.Equal("Game status", AutomationProperties.GetName(overlay));
                    Assert.Equal("NOW PLAYING", fullscreen.FindControl<TextBlock>("GameStatusSectionLabel")!.Text);
                    Assert.Equal("Now running: A Tracked Game", AutomationProperties.GetName(title));
                    Assert.Equal("Game status: Running…", AutomationProperties.GetName(state));
                    Assert.Equal(AutomationLiveSetting.Polite, AutomationProperties.GetLiveSetting(state));
                    Assert.StartsWith("Played ", elapsed.Text);
                    await WaitForArtworkAsync(cover, token);
                    Assert.IsType<Bitmap>(cover.Source);

                    // Safe default: Hide overlay owns focus, so an accidental accept never stops a running game.
                    Assert.Same(hide, fullscreen.FocusManager!.GetFocusedElement());
                    fullscreen.HandleController(GamepadButton.Accept);

                    Assert.False(overlay.IsVisible);
                    Assert.True(sessions.HasActiveSession);
                    Assert.Equal(0, rig.StopCalls);
                    Assert.Null(cover.Source);
                    Assert.Same(games, fullscreen.FocusManager.GetFocusedElement());

                    // Controller Start reopens the overlay while the session runs, so Stop stays reachable.
                    fullscreen.HandleController(GamepadButton.Start);
                    PumpUntil(() => overlay.IsVisible && state.Text == "Running…", token);
                    Assert.Same(hide, fullscreen.FocusManager!.GetFocusedElement());
                    Assert.StartsWith("Played ", elapsed.Text);
                    await WaitForArtworkAsync(cover, token);
                    Assert.IsType<Bitmap>(cover.Source);

                    // B / Escape hides it again without stopping the session.
                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(overlay.IsVisible);
                    Assert.True(sessions.HasActiveSession);
                    Assert.Equal(0, rig.StopCalls);

                    // Hiding leaves the session running; the overlay stays dismissed until the game exits.
                    rig.Delay.ReleaseOnce();
                    await rig.Delay.WaitForEnterAsync(token);
                    Assert.False(overlay.IsVisible);
                    rig.IsProcessPresent = false;
                    rig.Delay.ReleaseOnce();
                    await fullscreen.OperationTask;
                    Dispatcher.UIThread.RunJobs();

                    Assert.False(sessions.HasActiveSession);
                    Assert.False(overlay.IsVisible);
                    Assert.Equal(tracked.Id, Assert.IsType<LibraryRow>(games.SelectedItem).Id);
                    Assert.Same(games, fullscreen.FocusManager.GetFocusedElement());
                    Assert.Contains("exited", fullscreen.FindControl<TextBlock>("StatusText")!.Text);
                }
                finally
                {
                    fullscreen.Close();
                    await closed;
                    owner.Close();
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Game_status_overlay_stop_reaches_the_session_manager_once_and_ignores_double_activation(bool ps5ish)
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-game-status-stop-");
        try
        {
            var path = Path.Combine(directory.FullName, "library.sqlite");
            var tracked = new Game(Guid.NewGuid(), "tracked", "A Tracked Game")
            {
                IsInstalled = true,
                GameActions =
                [
                    new GameAction { Type = GameActionType.File, IsPlayAction = true, Path = "/usr/bin/true" },
                ],
            };
            await SeedFullscreenGamesAsync(path, token, tracked);

            using var host = new PluginHost(PluginSurface.Desktop | PluginSurface.Fullscreen);
            if (ps5ish)
            {
                Assert.True(host.SetActiveFullscreenThemeId(FullscreenTheme.Ps5ishId));
            }

            var rig = new StatusSessionRig(new ProcessIdentity(99103, 100103, 99103));
            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                await using var sleepInhibition = new SessionSleepInhibition(new NoopSleepInhibition());
                await using var sessions = new DesktopGameSessionManager(
                    rig, rig, rig.Delay, TimeProvider.System, sleepInhibition,
                    new SessionOptions { PollInterval = TimeSpan.FromMilliseconds(10), ExitConfirmationSamples = 1 });
                var owner = new Window { Width = 1280, Height = 720 };
                var fullscreen = new FullscreenLibraryWindow(
                    new LibraryViewModel(path, host, ownsPlugins: false), new SteamPlayRequest(new Opener()), sessions);
                owner.Show();
                var closed = fullscreen.RunAsync(owner);
                try
                {
                    await fullscreen.OperationTask;
                    var games = fullscreen.FindControl<ListBox>("GameList")!;
                    var overlay = fullscreen.FindControl<Border>("GameStatusOverlay")!;
                    var state = fullscreen.FindControl<TextBlock>("GameStatusState")!;
                    var hide = fullscreen.FindControl<Button>("GameStatusHideButton")!;
                    var stop = fullscreen.FindControl<Button>("GameStatusStopButton")!;

                    Click(fullscreen.FindControl<Button>("PlayButton")!);
                    await rig.Delay.WaitForEnterAsync(token);
                    PumpUntil(() => overlay.IsVisible && state.Text == "Running…", token);
                    Assert.Same(hide, fullscreen.FocusManager!.GetFocusedElement());

                    // Right moves to Stop; accept starts a manual stop that the launcher holds open.
                    fullscreen.HandleController(GamepadButton.Right);
                    Assert.Same(stop, fullscreen.FocusManager.GetFocusedElement());
                    rig.HoldStop();
                    fullscreen.HandleController(GamepadButton.Accept);

                    Assert.False(stop.IsEnabled);
                    Assert.Equal("Stopping…", stop.Content);
                    Assert.Equal("Game status: Stopping…", AutomationProperties.GetName(state));
                    Assert.Equal(1, rig.StopCalls);
                    var pendingStop = fullscreen.StopTask;

                    // A second activation while stopping is ignored and never reaches the manager again.
                    stop.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    fullscreen.HandleController(GamepadButton.Accept);
                    Assert.Same(pendingStop, fullscreen.StopTask);
                    Assert.Equal(1, rig.StopCalls);

                    rig.ReleaseStop();
                    await fullscreen.StopTask;
                    rig.Delay.ReleaseOnce();
                    await fullscreen.OperationTask;
                    Dispatcher.UIThread.RunJobs();

                    Assert.Equal(1, rig.StopCalls);
                    Assert.False(sessions.HasActiveSession);
                    Assert.False(overlay.IsVisible);
                    Assert.Equal(tracked.Id, Assert.IsType<LibraryRow>(games.SelectedItem).Id);
                    Assert.Same(games, fullscreen.FocusManager.GetFocusedElement());
                }
                finally
                {
                    fullscreen.Close();
                    await closed;
                    owner.Close();
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Game_status_overlay_retries_stop_requested_before_the_process_is_tracked(bool ps5ish)
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-game-status-early-stop-");
        try
        {
            var path = Path.Combine(directory.FullName, "library.sqlite");
            var tracked = new Game(Guid.NewGuid(), "tracked", "A Tracked Game")
            {
                IsInstalled = true,
                GameActions =
                [
                    new GameAction { Type = GameActionType.File, IsPlayAction = true, Path = "/usr/bin/true" },
                ],
            };
            await SeedFullscreenGamesAsync(path, token, tracked);

            using var host = new PluginHost(PluginSurface.Desktop | PluginSurface.Fullscreen);
            if (ps5ish)
            {
                Assert.True(host.SetActiveFullscreenThemeId(FullscreenTheme.Ps5ishId));
            }

            var rig = new StatusSessionRig(new ProcessIdentity(99107, 100107, 99107));
            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                await using var sleepInhibition = new SessionSleepInhibition(new NoopSleepInhibition());
                await using var sessions = new DesktopGameSessionManager(
                    rig, rig, rig.Delay, TimeProvider.System, sleepInhibition,
                    new SessionOptions { PollInterval = TimeSpan.FromMilliseconds(10), ExitConfirmationSamples = 1 });
                var owner = new Window { Width = 1280, Height = 720 };
                var fullscreen = new FullscreenLibraryWindow(
                    new LibraryViewModel(path, host, ownsPlugins: false), new SteamPlayRequest(new Opener()), sessions);
                owner.Show();
                var closed = fullscreen.RunAsync(owner);
                try
                {
                    await fullscreen.OperationTask;
                    var games = fullscreen.FindControl<ListBox>("GameList")!;
                    var overlay = fullscreen.FindControl<Border>("GameStatusOverlay")!;
                    var state = fullscreen.FindControl<TextBlock>("GameStatusState")!;
                    var hide = fullscreen.FindControl<Button>("GameStatusHideButton")!;
                    var stop = fullscreen.FindControl<Button>("GameStatusStopButton")!;

                    // The process spawn is held open, so the session is still Starting when Stop is pressed.
                    rig.HoldStart();
                    Click(fullscreen.FindControl<Button>("PlayButton")!);
                    PumpUntil(() => overlay.IsVisible && state.Text == "Starting…", token);
                    Assert.Same(hide, fullscreen.FocusManager!.GetFocusedElement());
                    fullscreen.HandleController(GamepadButton.Right);
                    fullscreen.HandleController(GamepadButton.Accept);

                    // The manager has no tracker yet; the request stays pending instead of hiding the overlay.
                    Assert.True(overlay.IsVisible);
                    Assert.False(stop.IsEnabled);
                    Assert.Equal("Game status: Stopping…", AutomationProperties.GetName(state));
                    Assert.Equal(0, rig.StopCalls);
                    Assert.True(sessions.HasActiveSession);

                    // Once the process is tracked and Running, the pending request stops it exactly once.
                    rig.ReleaseStart();
                    PumpUntil(() => rig.StopCalls == 1, token);
                    rig.Delay.ReleaseOnce();
                    await fullscreen.StopTask;
                    await fullscreen.OperationTask;
                    Dispatcher.UIThread.RunJobs();

                    Assert.Equal(1, rig.StopCalls);
                    Assert.False(sessions.HasActiveSession);
                    Assert.False(overlay.IsVisible);
                    Assert.Equal(tracked.Id, Assert.IsType<LibraryRow>(games.SelectedItem).Id);
                    Assert.Same(games, fullscreen.FocusManager.GetFocusedElement());
                }
                finally
                {
                    rig.ReleaseStart();
                    fullscreen.Close();
                    await closed;
                    owner.Close();
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(ThemePackDefaults.DefaultFullscreenThemeId)]
    [InlineData(FullscreenTheme.Ps5ishId)]
    [InlineData(FullscreenTheme.CompactId)]
    public async Task Quick_access_lists_host_destinations_and_nests_back_with_focus(string themeId)
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-quick-access-");
        try
        {
            var path = Path.Combine(directory.FullName, "library.sqlite");
            var alpha = new Game(Guid.NewGuid(), "alpha", "Alpha") { IsInstalled = true };
            var bravo = new Game(Guid.NewGuid(), "bravo", "Bravo") { IsInstalled = true };
            var charlie = new Game(Guid.NewGuid(), "charlie", "Charlie") { IsInstalled = true };
            await SeedFullscreenGamesAsync(path, token, alpha, bravo, charlie);

            using var host = new PluginHost(PluginSurface.Desktop | PluginSurface.Fullscreen);
            Assert.True(host.SetActiveFullscreenThemeId(themeId));
            var notifications = new NotificationsApi(new FullscreenNotificationHost(osHost: null));
            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                var model = new LibraryViewModel(path, host, ownsPlugins: false);
                var owner = new Window { Width = 1280, Height = 720 };
                var fullscreen = new FullscreenLibraryWindow(
                    model, new SteamPlayRequest(new Opener()), notifications: notifications);
                owner.Show();
                var closed = fullscreen.RunAsync(owner);
                try
                {
                    await fullscreen.OperationTask;
                    var games = fullscreen.FindControl<ListBox>("GameList")!;
                    var quickAccessButton = fullscreen.FindControl<Button>("QuickAccessButton")!;
                    var quickAccess = fullscreen.FindControl<Border>("QuickAccessOverlay")!;
                    var destinations = fullscreen.FindControl<StackPanel>("QuickAccessDestinations")!;
                    var closeQuickAccess = fullscreen.FindControl<Button>("CloseQuickAccessButton")!;
                    var drawer = fullscreen.FindControl<Border>("NotificationsOverlay")!;
                    var notificationRows = fullscreen.FindControl<StackPanel>("NotificationsList")!;
                    var libraryActions = fullscreen.FindControl<Border>("LibraryActionsMenu")!;
                    var hintText = fullscreen.FindControl<TextBlock>("ControllerHintText")!;

                    string[] Labels() => destinations.Children.Cast<Button>()
                        .Select(button => (string)button.Content!).ToArray();

                    SelectGame(model, games, "Bravo");
                    Assert.Equal("Bravo", Assert.IsType<LibraryRow>(games.SelectedItem).Name);
                    Assert.True(quickAccessButton.IsEffectivelyVisible);
                    Assert.Equal("Quick access", AutomationProperties.GetName(quickAccessButton));

                    // The chrome button opens a host-owned sheet with no Now Playing row
                    // until this window has a tracked session.
                    quickAccessButton.Focus();
                    Click(quickAccessButton);
                    Assert.True(quickAccess.IsVisible);
                    Assert.Equal("Quick access", AutomationProperties.GetName(quickAccess));
                    Assert.False(games.IsEffectivelyEnabled);
                    Assert.Contains("Choose destination", hintText.Text);
                    Assert.Equal(["Home", "Notifications", "Library Actions"], Labels());
                    Assert.All(destinations.Children.Cast<Button>(),
                        button => Assert.False(string.IsNullOrWhiteSpace(AutomationProperties.GetName(button))));
                    Assert.Same(destinations.Children[0], fullscreen.FocusManager!.GetFocusedElement());

                    // Tab is trapped inside the sheet and cycles through every destination.
                    fullscreen.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, "\t");
                    Assert.Same(destinations.Children[1], fullscreen.FocusManager.GetFocusedElement());
                    fullscreen.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, "\t");
                    Assert.Same(destinations.Children[2], fullscreen.FocusManager.GetFocusedElement());
                    fullscreen.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, "\t");
                    Assert.Same(closeQuickAccess, fullscreen.FocusManager.GetFocusedElement());
                    fullscreen.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, "\t");
                    Assert.Same(destinations.Children[0], fullscreen.FocusManager.GetFocusedElement());

                    // Escape returns to the library with the same selection and invoking focus.
                    fullscreen.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "");
                    Assert.False(quickAccess.IsVisible);
                    Assert.True(games.IsEffectivelyEnabled);
                    Assert.Equal("Bravo", Assert.IsType<LibraryRow>(games.SelectedItem).Name);
                    Assert.Same(quickAccessButton, fullscreen.FocusManager.GetFocusedElement());

                    // The controller binding opens it; the notification row carries the unread count.
                    games.Focus();
                    fullscreen.HandleController(GamepadButton.QuickAccess);
                    Assert.True(quickAccess.IsVisible);
                    await notifications.PublishAsync(new NotificationMessage("sync", "Library synced."), token);
                    await notifications.PublishAsync(
                        new NotificationMessage("launch", "Launch failed.", NotificationType.Error), token);
                    await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                    Assert.Equal(["Home", "Notifications, 2 unread", "Library Actions"], Labels());
                    Assert.Contains("2 unread", AutomationProperties.GetName(destinations.Children[1]));

                    // Opening Notifications closes Quick Access and hands off to the existing drawer.
                    fullscreen.HandleController(GamepadButton.Down);
                    Assert.Same(destinations.Children[1], fullscreen.FocusManager.GetFocusedElement());
                    fullscreen.HandleController(GamepadButton.Accept);
                    Assert.True(drawer.IsVisible);
                    Assert.False(quickAccess.IsVisible);
                    Assert.False(games.IsEffectivelyEnabled);
                    Assert.Equal(["Info: Library synced.", "Error: Launch failed."],
                        notificationRows.Children.Cast<Button>().Select(row => row.Content));
                    fullscreen.HandleController(GamepadButton.Down);
                    Assert.Same(notificationRows.Children[0], fullscreen.FocusManager.GetFocusedElement());
                    Click((Button)notificationRows.Children[0]);
                    PumpUntil(() => notificationRows.Children.Count == 1, token);

                    // Back from a destination returns to Quick Access on the row that opened it.
                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.True(quickAccess.IsVisible);
                    Assert.False(drawer.IsVisible);
                    Assert.Equal(["Home", "Notifications, 1 unread", "Library Actions"], Labels());
                    Assert.Same(destinations.Children[1], fullscreen.FocusManager.GetFocusedElement());

                    // Library Actions hands off to the same sheet and Back nests again.
                    fullscreen.HandleController(GamepadButton.Down);
                    Assert.Same(destinations.Children[2], fullscreen.FocusManager.GetFocusedElement());
                    fullscreen.HandleController(GamepadButton.Accept);
                    Assert.True(libraryActions.IsVisible);
                    Assert.False(quickAccess.IsVisible);
                    Assert.Contains("Choose action", hintText.Text);
                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.True(quickAccess.IsVisible);
                    Assert.False(libraryActions.IsVisible);
                    Assert.Same(destinations.Children[2], fullscreen.FocusManager.GetFocusedElement());

                    // The final Back restores the library selection, focus and enabled entry.
                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(quickAccess.IsVisible);
                    Assert.Equal("Bravo", Assert.IsType<LibraryRow>(games.SelectedItem).Name);
                    Assert.Same(games, fullscreen.FocusManager.GetFocusedElement());
                    Assert.True(quickAccessButton.IsEnabled);
                    Assert.True(quickAccessButton.IsEnabled);
                }
                finally
                {
                    fullscreen.Close();
                    await closed;
                    owner.Close();
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Quick_access_shows_now_playing_and_leaves_no_route_when_the_session_ends()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-quick-access-session-");
        try
        {
            var path = Path.Combine(directory.FullName, "library.sqlite");
            var tracked = new Game(Guid.NewGuid(), "tracked", "A Tracked Game")
            {
                IsInstalled = true,
                GameActions =
                [
                    new GameAction { Type = GameActionType.File, IsPlayAction = true, Path = "/usr/bin/true" },
                ],
            };
            var other = new Game(Guid.NewGuid(), "other", "B Other Game") { IsInstalled = true };
            await SeedFullscreenGamesAsync(path, token, tracked, other);

            using var host = new PluginHost(PluginSurface.Desktop | PluginSurface.Fullscreen);
            var rig = new StatusSessionRig(new ProcessIdentity(99201, 100201, 99201));
            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                await using var sleepInhibition = new SessionSleepInhibition(new NoopSleepInhibition());
                await using var sessions = new DesktopGameSessionManager(
                    rig, rig, rig.Delay, TimeProvider.System, sleepInhibition,
                    new SessionOptions { PollInterval = TimeSpan.FromMilliseconds(10), ExitConfirmationSamples = 1 });
                var owner = new Window { Width = 1280, Height = 720 };
                var fullscreen = new FullscreenLibraryWindow(
                    new LibraryViewModel(path, host, ownsPlugins: false), new SteamPlayRequest(new Opener()), sessions);
                owner.Show();
                var closed = fullscreen.RunAsync(owner);
                try
                {
                    await fullscreen.OperationTask;
                    var games = fullscreen.FindControl<ListBox>("GameList")!;
                    var playButton = fullscreen.FindControl<Button>("PlayButton")!;
                    var overlay = fullscreen.FindControl<Border>("GameStatusOverlay")!;
                    var state = fullscreen.FindControl<TextBlock>("GameStatusState")!;
                    var quickAccess = fullscreen.FindControl<Border>("QuickAccessOverlay")!;
                    var quickAccessButton = fullscreen.FindControl<Button>("QuickAccessButton")!;
                    var destinations = fullscreen.FindControl<StackPanel>("QuickAccessDestinations")!;

                    string[] Labels() => destinations.Children.Cast<Button>()
                        .Select(button => (string)button.Content!).ToArray();

                    Assert.Equal(tracked.Id, Assert.IsType<LibraryRow>(games.SelectedItem).Id);
                    games.Focus();
                    Click(playButton);
                    await rig.Delay.WaitForEnterAsync(token);
                    PumpUntil(() => overlay.IsVisible && state.Text == "Running…", token);
                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(overlay.IsVisible);
                    Assert.True(sessions.HasActiveSession);
                    Assert.True(quickAccessButton.IsEnabled);

                    // Now Playing is present only while the tracked session is active, and
                    // Library Actions stays out while its sheet cannot run commands.
                    fullscreen.KeyPress(Key.Q, RawInputModifiers.None, PhysicalKey.Q, "q");
                    Assert.True(quickAccess.IsVisible);
                    Assert.Equal(["Now Playing", "Notifications"], Labels());
                    Assert.Same(destinations.Children[0], fullscreen.FocusManager!.GetFocusedElement());
                    Assert.Empty(fullscreen.QuickAccessRouteStack);

                    // F1 must not open the tracked-session overlay over the open sheet.
                    fullscreen.KeyPress(Key.F1, RawInputModifiers.None, PhysicalKey.F1, "");
                    Assert.True(quickAccess.IsVisible);
                    Assert.False(overlay.IsVisible);
                    Assert.Empty(fullscreen.QuickAccessRouteStack);

                    // The row opens the existing game-status overlay and Back nests to Quick Access.
                    fullscreen.HandleController(GamepadButton.Accept);
                    PumpUntil(() => overlay.IsVisible && state.Text == "Running…", token);
                    Assert.False(quickAccess.IsVisible);
                    Assert.Equal(new[] { FullscreenRoutes.NowPlaying }, fullscreen.QuickAccessRouteStack);
                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(overlay.IsVisible);
                    Assert.True(quickAccess.IsVisible);
                    Assert.Empty(fullscreen.QuickAccessRouteStack);
                    Assert.Same(destinations.Children[0], fullscreen.FocusManager.GetFocusedElement());

                    // A target that disappears under the stack drops its route and never traps focus.
                    fullscreen.HandleController(GamepadButton.Accept);
                    PumpUntil(() => overlay.IsVisible && state.Text == "Running…", token);
                    rig.IsProcessPresent = false;
                    rig.Delay.ReleaseOnce();
                    await fullscreen.OperationTask;
                    Dispatcher.UIThread.RunJobs();
                    PumpUntil(() => !overlay.IsVisible && !quickAccess.IsVisible
                        && fullscreen.QuickAccessRouteStack.Count == 0, token);

                    Assert.False(sessions.HasActiveSession);
                    Assert.Empty(fullscreen.QuickAccessRouteStack);
                    Assert.False(quickAccess.IsVisible);
                    Assert.Equal(tracked.Id, Assert.IsType<LibraryRow>(games.SelectedItem).Id);
                    Assert.Same(games, fullscreen.FocusManager.GetFocusedElement());
                }
                finally
                {
                    fullscreen.Close();
                    await closed;
                    owner.Close();
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Quick_access_drops_now_playing_when_the_session_ends_while_the_sheet_is_open()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-quick-access-open-session-");
        try
        {
            var path = Path.Combine(directory.FullName, "library.sqlite");
            var tracked = new Game(Guid.NewGuid(), "tracked", "A Tracked Game")
            {
                IsInstalled = true,
                GameActions =
                [
                    new GameAction { Type = GameActionType.File, IsPlayAction = true, Path = "/usr/bin/true" },
                ],
            };
            await SeedFullscreenGamesAsync(path, token, tracked);
            using var host = new PluginHost(PluginSurface.Desktop | PluginSurface.Fullscreen);
            var rig = new StatusSessionRig(new ProcessIdentity(99301, 100301, 99301));
            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                await using var sleepInhibition = new SessionSleepInhibition(new NoopSleepInhibition());
                await using var sessions = new DesktopGameSessionManager(
                    rig, rig, rig.Delay, TimeProvider.System, sleepInhibition,
                    new SessionOptions { PollInterval = TimeSpan.FromMilliseconds(10), ExitConfirmationSamples = 1 });
                var owner = new Window { Width = 1280, Height = 720 };
                var fullscreen = new FullscreenLibraryWindow(
                    new LibraryViewModel(path, host, ownsPlugins: false), new SteamPlayRequest(new Opener()), sessions);
                owner.Show();
                var closed = fullscreen.RunAsync(owner);
                try
                {
                    await fullscreen.OperationTask;
                    var games = fullscreen.FindControl<ListBox>("GameList")!;
                    var overlay = fullscreen.FindControl<Border>("GameStatusOverlay")!;
                    var state = fullscreen.FindControl<TextBlock>("GameStatusState")!;
                    var quickAccess = fullscreen.FindControl<Border>("QuickAccessOverlay")!;
                    var destinations = fullscreen.FindControl<StackPanel>("QuickAccessDestinations")!;
                    var closeQuickAccess = fullscreen.FindControl<Button>("CloseQuickAccessButton")!;

                    string[] Labels() => destinations.Children.Cast<Button>()
                        .Select(button => (string)button.Content!).ToArray();

                    games.Focus();
                    Click(fullscreen.FindControl<Button>("PlayButton")!);
                    await rig.Delay.WaitForEnterAsync(token);
                    PumpUntil(() => overlay.IsVisible && state.Text == "Running…", token);
                    fullscreen.HandleController(GamepadButton.Back);
                    fullscreen.KeyPress(Key.Q, RawInputModifiers.None, PhysicalKey.Q, "q");
                    Assert.True(quickAccess.IsVisible);
                    Assert.Equal(["Now Playing", "Notifications"], Labels());

                    // The sheet stays open while the row's target disappears.
                    rig.IsProcessPresent = false;
                    rig.Delay.ReleaseOnce();
                    await fullscreen.OperationTask;
                    Dispatcher.UIThread.RunJobs();
                    PumpUntil(() => !overlay.IsVisible
                        && fullscreen.QuickAccessRouteStack.Count == 0
                        && quickAccess.IsVisible
                        && Labels().SequenceEqual(["Home", "Notifications", "Library Actions"]), token);

                    Assert.False(sessions.HasActiveSession);
                    Assert.Empty(fullscreen.QuickAccessRouteStack);
                    var focused = fullscreen.FocusManager!.GetFocusedElement();
                    Assert.IsAssignableFrom<Control>(focused);
                    Assert.True(((Control)focused!).IsEffectivelyVisible);
                    if (quickAccess.IsVisible)
                    {
                        Assert.Equal(["Home", "Notifications", "Library Actions"], Labels());
                        Assert.True(ReferenceEquals(focused, closeQuickAccess)
                            || destinations.Children.Contains(focused));
                    }
                    else
                    {
                        Assert.Same(games, focused);
                    }
                }
                finally
                {
                    fullscreen.Close();
                    await closed;
                    owner.Close();
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Quick_access_shortcuts_do_not_collide_with_existing_fullscreen_actions()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-quick-access-keys-");
        try
        {
            var path = Path.Combine(directory.FullName, "library.sqlite");
            var game = new Game(Guid.NewGuid(), "test", "Test Game") { IsInstalled = true };
            await SeedFullscreenGamesAsync(path, token, game);
            using var host = new PluginHost(PluginSurface.Desktop | PluginSurface.Fullscreen);
            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                var model = new LibraryViewModel(path, host, ownsPlugins: false);
                var owner = new Window { Width = 1280, Height = 720 };
                var fullscreen = new FullscreenLibraryWindow(model, new SteamPlayRequest(new Opener()));
                owner.Show();
                var closed = fullscreen.RunAsync(owner);
                try
                {
                    await fullscreen.OperationTask;
                    var games = fullscreen.FindControl<ListBox>("GameList")!;
                    var quickAccess = fullscreen.FindControl<Border>("QuickAccessOverlay")!;
                    var quickAccessButton = fullscreen.FindControl<Button>("QuickAccessButton")!;
                    var mainMenu = fullscreen.FindControl<Border>("MainMenuOverlay")!;
                    var gameMenu = fullscreen.FindControl<Border>("GameMenuOverlay")!;
                    var drawer = fullscreen.FindControl<Border>("NotificationsOverlay")!;
                    Assert.Equal(5, (int)GamepadButton.QuickAccess);

                    // Q is the only keyboard opener for Quick Access.
                    games.Focus();
                    fullscreen.KeyPress(Key.Q, RawInputModifiers.None, PhysicalKey.Q, "q");
                    Assert.True(quickAccess.IsVisible);
                    Assert.False(mainMenu.IsVisible);
                    Assert.False(gameMenu.IsVisible);
                    Assert.False(drawer.IsVisible);
                    fullscreen.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "");
                    Assert.False(quickAccess.IsVisible);

                    // Start, M, N and F1 keep their existing destinations.
                    fullscreen.HandleController(GamepadButton.Start);
                    Assert.True(mainMenu.IsVisible);
                    Assert.False(quickAccess.IsVisible);
                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(mainMenu.IsVisible);

                    // Q is ignored while a sheet or the search keyboard owns input.
                    fullscreen.HandleController(GamepadButton.Start);
                    Assert.True(mainMenu.IsVisible);
                    fullscreen.KeyPress(Key.Q, RawInputModifiers.None, PhysicalKey.Q, "q");
                    Assert.False(quickAccess.IsVisible);
                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(mainMenu.IsVisible);

                    games.Focus();
                    Click(fullscreen.FindControl<Button>("SearchButton")!);
                    var search = fullscreen.FindControl<Border>("SearchPanel")!;
                    Assert.False(quickAccessButton.IsEnabled);
                    fullscreen.KeyPress(Key.Q, RawInputModifiers.None, PhysicalKey.Q, "q");
                    Assert.True(search.IsVisible);
                    Assert.False(quickAccess.IsVisible);
                    fullscreen.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "");
                    Assert.False(search.IsVisible);
                    Assert.True(quickAccessButton.IsEnabled);

                    // Details no longer blocks the entry; opening Quick Access closes it.
                    Click(fullscreen.FindControl<Button>("DetailsButton")!);
                    await fullscreen.OperationTask;
                    Assert.True(fullscreen.FindControl<ScrollViewer>("DetailsPanel")!.IsVisible);
                    Assert.True(quickAccessButton.IsEnabled);
                    games.Focus();
                    fullscreen.KeyPress(Key.Q, RawInputModifiers.None, PhysicalKey.Q, "q");
                    Assert.True(quickAccess.IsVisible);
                    Assert.False(fullscreen.FindControl<ScrollViewer>("DetailsPanel")!.IsVisible);
                    fullscreen.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "");
                    Assert.False(quickAccess.IsVisible);

                    games.Focus();
                    fullscreen.KeyPress(Key.M, RawInputModifiers.None, PhysicalKey.M, "m");
                    Assert.True(gameMenu.IsVisible);
                    Assert.False(quickAccess.IsVisible);
                    fullscreen.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "");
                    Assert.False(gameMenu.IsVisible);

                    games.Focus();
                    fullscreen.KeyPress(Key.N, RawInputModifiers.None, PhysicalKey.N, "n");
                    Assert.True(drawer.IsVisible);
                    Assert.False(quickAccess.IsVisible);
                    fullscreen.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "");
                    Assert.False(drawer.IsVisible);

                    games.Focus();
                    fullscreen.KeyPress(Key.F1, RawInputModifiers.None, PhysicalKey.F1, "");
                    Assert.True(mainMenu.IsVisible);
                    Assert.False(quickAccess.IsVisible);
                    fullscreen.KeyPress(Key.F1, RawInputModifiers.None, PhysicalKey.F1, "");
                    Assert.False(mainMenu.IsVisible);

                    // Confirm and Back stay inside the open sheet and controller Start ignores it.
                    fullscreen.HandleController(GamepadButton.QuickAccess);
                    Assert.True(quickAccess.IsVisible);
                    fullscreen.HandleController(GamepadButton.Start);
                    Assert.True(quickAccess.IsVisible);
                    Assert.False(mainMenu.IsVisible);
                    fullscreen.HandleController(GamepadButton.Down);
                    fullscreen.HandleController(GamepadButton.Accept);
                    Assert.True(drawer.IsVisible);
                    Assert.False(quickAccess.IsVisible);
                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.True(quickAccess.IsVisible);
                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(quickAccess.IsVisible);
                    Assert.True(games.IsEffectivelyEnabled);
                    Assert.Same(games, fullscreen.FocusManager!.GetFocusedElement());
                }
                finally
                {
                    fullscreen.Close();
                    await closed;
                    owner.Close();
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Confirmation_guards_resetting_fullscreen_settings_to_defaults(bool ps5ish)
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-confirm-reset-");
        try
        {
            var path = Path.Combine(directory.FullName, "library.sqlite");
            await SeedFullscreenGamesAsync(path, token, new Game(Guid.NewGuid(), "alpha", "Alpha") { IsInstalled = true });

            var custom = FullscreenPreferences.Default with
            {
                ShowClock = false,
                ClockFormat = FullscreenClockFormat.TwentyFourHour,
            };
            using var host = new PluginHost(PluginSurface.Desktop | PluginSurface.Fullscreen);
            Assert.True(host.SetFullscreenPreferences(custom));
            Assert.True(host.SetActiveFullscreenThemeId(FullscreenTheme.Ps5ishId));

            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                var owner = new Window { Width = 1280, Height = 720 };
                var fullscreen = new FullscreenLibraryWindow(
                    new LibraryViewModel(path, host, ownsPlugins: false), new SteamPlayRequest(new Opener()));
                owner.Show();
                var closed = fullscreen.RunAsync(owner);
                try
                {
                    await fullscreen.OperationTask;
                    var menu = fullscreen.FindControl<Border>("MainMenuOverlay")!;
                    var settings = fullscreen.FindControl<Border>("SettingsOverlay")!;
                    var reset = fullscreen.FindControl<Button>("ResetSettingsButton")!;
                    var confirmation = fullscreen.FindControl<Border>("ConfirmationOverlay")!;
                    var cancel = fullscreen.FindControl<Button>("ConfirmationCancelButton")!;
                    var confirm = fullscreen.FindControl<Button>("ConfirmationConfirmButton")!;
                    var status = fullscreen.FindControl<TextBlock>("StatusText")!;

                    fullscreen.HandleController(GamepadButton.Start);
                    Click(fullscreen.FindControl<Button>("MainMenuSettingsButton")!);
                    Assert.True(settings.IsVisible);

                    // Reset asks first, defaults to Cancel and names both buttons semantically.
                    reset.Focus();
                    Click(reset);
                    Assert.True(confirmation.IsVisible);
                    Assert.Equal("Reset fullscreen settings", AutomationProperties.GetName(confirmation));
                    Assert.Equal("Reset defaults", AutomationProperties.GetName(confirm));
                    Assert.Equal("Cancel", AutomationProperties.GetName(cancel));
                    Assert.True(settings.IsVisible);
                    Assert.Same(cancel, fullscreen.FocusManager!.GetFocusedElement());

                    // B / Escape cancels: nothing changes and focus returns to the triggering control.
                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(confirmation.IsVisible);
                    Assert.True(settings.IsVisible);
                    Assert.Same(reset, fullscreen.FocusManager.GetFocusedElement());
                    Assert.Equal(custom, host.GetFullscreenPreferences());
                    Assert.Equal(FullscreenTheme.Ps5ishId, host.GetActiveFullscreenThemeId());
                    Assert.Contains("showcase-theme", fullscreen.Classes);

                    // Keyboard Escape cancels too, and confirm only runs from the Confirm button.
                    Click(reset);
                    fullscreen.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "");
                    Assert.False(confirmation.IsVisible);
                    Assert.Equal(custom, host.GetFullscreenPreferences());

                    Click(reset);
                    fullscreen.HandleController(GamepadButton.Right);
                    Assert.Same(confirm, fullscreen.FocusManager.GetFocusedElement());
                    fullscreen.HandleController(GamepadButton.Accept);

                    Assert.False(confirmation.IsVisible);
                    Assert.True(settings.IsVisible);
                    Assert.Equal(FullscreenPreferences.Default, host.GetFullscreenPreferences());
                    Assert.Null(host.GetActiveFullscreenThemeId());
                    Assert.DoesNotContain("showcase-theme", fullscreen.Classes);
                    Assert.Contains("reset to defaults", status.Text);
                }
                finally
                {
                    fullscreen.Close();
                    await closed;
                    owner.Close();
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Confirmation_guards_exiting_playnite_while_a_session_is_active(bool ps5ish)
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-confirm-exit-");
        try
        {
            var path = Path.Combine(directory.FullName, "library.sqlite");
            var running = new Game(Guid.NewGuid(), "running", "A Running Game") { IsInstalled = true };
            await SeedFullscreenGamesAsync(path, token, running);

            using var host = new PluginHost(PluginSurface.Desktop | PluginSurface.Fullscreen);
            if (ps5ish)
            {
                Assert.True(host.SetActiveFullscreenThemeId(FullscreenTheme.Ps5ishId));
            }

            var rig = new StatusSessionRig(new ProcessIdentity(99105, 100105, 99105));
            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                await using var sleepInhibition = new SessionSleepInhibition(new NoopSleepInhibition());
                await using var sessions = new DesktopGameSessionManager(
                    rig, rig, rig.Delay, TimeProvider.System, sleepInhibition,
                    new SessionOptions { PollInterval = TimeSpan.FromMilliseconds(10), ExitConfirmationSamples = 1 });
                var owner = new Window { Width = 1280, Height = 720 };
                var fullscreen = new FullscreenLibraryWindow(
                    new LibraryViewModel(path, host, ownsPlugins: false), new SteamPlayRequest(new Opener()), sessions);
                owner.Show();
                var closed = fullscreen.RunAsync(owner);
                var runningSession = sessions.RunSessionAsync(path, running.Id, running.Name,
                    new LaunchRequest("/usr/bin/true", []), token);
                try
                {
                    await rig.Delay.WaitForEnterAsync(token);
                    PumpUntil(() => sessions.CurrentSession?.State == GameSessionState.Running, token);
                    await fullscreen.OperationTask;

                    var menu = fullscreen.FindControl<Border>("MainMenuOverlay")!;
                    var exit = fullscreen.FindControl<Button>("ExitPlayniteButton")!;
                    var confirmation = fullscreen.FindControl<Border>("ConfirmationOverlay")!;
                    var cancel = fullscreen.FindControl<Button>("ConfirmationCancelButton")!;
                    var confirm = fullscreen.FindControl<Button>("ConfirmationConfirmButton")!;

                    fullscreen.HandleController(GamepadButton.Start);
                    Assert.True(menu.IsVisible);
                    exit.Focus();
                    Click(exit);

                    Assert.True(confirmation.IsVisible);
                    Assert.Equal("Exit Playnite", AutomationProperties.GetName(confirmation));
                    Assert.Equal("Exit Playnite", AutomationProperties.GetName(confirm));
                    Assert.Same(cancel, fullscreen.FocusManager!.GetFocusedElement());
                    Assert.False(fullscreen.ExitApplicationRequested);

                    // Cancel changes nothing: the menu stays, the window stays and the session keeps running.
                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(confirmation.IsVisible);
                    Assert.True(menu.IsVisible);
                    Assert.Same(exit, fullscreen.FocusManager.GetFocusedElement());
                    Assert.False(fullscreen.ExitApplicationRequested);
                    Assert.True(fullscreen.IsVisible);
                    Assert.True(sessions.HasActiveSession);

                    // Confirm asks the owner to close the application.
                    exit.Focus();
                    Click(exit);
                    fullscreen.HandleController(GamepadButton.Right);
                    Assert.Same(confirm, fullscreen.FocusManager.GetFocusedElement());
                    Click(confirm);
                    PumpUntil(() => fullscreen.ExitApplicationRequested, token);
                    Dispatcher.UIThread.RunJobs();

                    Assert.False(confirmation.IsVisible);
                    Assert.True(fullscreen.ExitApplicationRequested);
                    await closed;
                    Assert.False(fullscreen.IsVisible);
                    Assert.False(sessions.HasActiveSession);
                }
                finally
                {
                    rig.ReleaseStop();
                    await sessions.CancelAndWaitActiveSessionAsync();
                    if (fullscreen.IsVisible)
                    {
                        fullscreen.Close();
                        await closed;
                    }

                    owner.Close();
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Search_keyboard_caps_toggle_and_punctuation_type_a_query_from_the_controller(bool ps5ish)
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-search-caps-");
        try
        {
            var path = Path.Combine(directory.FullName, "library.sqlite");
            await SeedFullscreenGamesAsync(path, token,
                new Game(Guid.NewGuid(), "bravo", "Bravo") { IsInstalled = true },
                new Game(Guid.NewGuid(), "zulu", "Zulu") { IsInstalled = true });

            using var host = new PluginHost(PluginSurface.Desktop | PluginSurface.Fullscreen);
            if (ps5ish)
            {
                Assert.True(host.SetActiveFullscreenThemeId(FullscreenTheme.Ps5ishId));
            }

            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                var owner = new Window { Width = 1280, Height = 720 };
                var fullscreen = new FullscreenLibraryWindow(
                    new LibraryViewModel(path, host, ownsPlugins: false), new SteamPlayRequest(new Opener()));
                owner.Show();
                var closed = fullscreen.RunAsync(owner);
                try
                {
                    await fullscreen.OperationTask;
                    var games = fullscreen.FindControl<ListBox>("GameList")!;
                    var panel = fullscreen.FindControl<Border>("SearchPanel")!;
                    var input = fullscreen.SearchTextEntry.Input!;
                    var caps = fullscreen.SearchTextEntry.CapsKey!;
                    var keys = fullscreen.SearchTextEntry.Keys!;

                    Click(fullscreen.FindControl<Button>("SearchButton")!);
                    Assert.True(panel.IsVisible);
                    Assert.Equal("Search keyboard", AutomationProperties.GetName(panel));
                    Assert.Same(keys.Children[0], fullscreen.FocusManager!.GetFocusedElement());
                    Assert.Equal(["a", "b", "c"], keys.Children.OfType<Button>().Take(3).Select(b => (string)b.Content!));

                    // Caps visibly switches the letter keys and the typed text.
                    Click(caps);
                    Assert.Equal("Caps: On", caps.Content);
                    Assert.Equal("Caps: On", AutomationProperties.GetName(caps));
                    Assert.Equal(["A", "B", "C"], keys.Children.OfType<Button>().Take(3).Select(b => (string)b.Content!));

                    keys.Children[0].Focus(NavigationMethod.Directional);
                    fullscreen.HandleController(GamepadButton.Right);
                    fullscreen.HandleController(GamepadButton.Accept);
                    Assert.Equal("B", input.Text);

                    // Punctuation keys append their literal character.
                    Click(fullscreen.SearchTextEntry.DashKey!);
                    Click(fullscreen.SearchTextEntry.ApostropheKey!);
                    Click(fullscreen.SearchTextEntry.ColonKey!);
                    Assert.Equal("B-':", input.Text);

                    // Caps off returns the keys to lowercase and the next letter is lowercase again.
                    Click(caps);
                    Assert.Equal("Caps: Off", caps.Content);
                    Assert.Equal(["a", "b", "c"], keys.Children.OfType<Button>().Take(3).Select(b => (string)b.Content!));

                    input.Text = "";
                    keys.Children[0].Focus(NavigationMethod.Directional);
                    fullscreen.HandleController(GamepadButton.Right);
                    fullscreen.HandleController(GamepadButton.Accept);
                    Assert.Equal("b", input.Text);

                    // Down from the action row reaches the Caps/punctuation row and Up returns.
                    fullscreen.SearchTextEntry.ApplyKey!.Focus(NavigationMethod.Directional);
                    fullscreen.HandleController(GamepadButton.Down);
                    Assert.Same(fullscreen.SearchTextEntry.ColonKey, fullscreen.FocusManager.GetFocusedElement());
                    fullscreen.HandleController(GamepadButton.Up);
                    Assert.Same(fullscreen.SearchTextEntry.ApplyKey, fullscreen.FocusManager.GetFocusedElement());

                    // Apply with the controller still filters the library.
                    input.Text = "Bra";
                    keys.Children[0].Focus(NavigationMethod.Directional);
                    fullscreen.HandleController(GamepadButton.Down);
                    for (var step = 0; step < 3; step++)
                    {
                        fullscreen.HandleController(GamepadButton.Down);
                    }

                    fullscreen.HandleController(GamepadButton.Left);
                    Assert.Same(fullscreen.SearchTextEntry.ApplyKey, fullscreen.FocusManager.GetFocusedElement());
                    fullscreen.HandleController(GamepadButton.Accept);
                    await fullscreen.OperationTask;

                    Assert.False(panel.IsVisible);
                    Assert.Equal("Bravo", Assert.IsType<LibraryRow>(Assert.Single(games.Items)).Name);
                    Assert.Same(games, fullscreen.FocusManager.GetFocusedElement());
                }
                finally
                {
                    fullscreen.Close();
                    await closed;
                    owner.Close();
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Fullscreen_text_entry_round_trips_keyboard_controller_and_unicode()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-text-entry-");
        try
        {
            var path = Path.Combine(directory.FullName, "library.sqlite");
            await SeedFullscreenGamesAsync(path, token,
                new Game(Guid.NewGuid(), "cafe", "Café 🎮") { IsInstalled = true },
                new Game(Guid.NewGuid(), "zulu", "Zulu") { IsInstalled = true });
            using var host = new PluginHost(PluginSurface.Desktop | PluginSurface.Fullscreen);
            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                var model = new LibraryViewModel(path, host, ownsPlugins: false);
                var owner = new Window { Width = 1280, Height = 720 };
                var fullscreen = new FullscreenLibraryWindow(model, new SteamPlayRequest(new Opener()));
                owner.Show();
                var closed = fullscreen.RunAsync(owner);
                try
                {
                    await fullscreen.OperationTask;
                    var games = fullscreen.FindControl<ListBox>("GameList")!;
                    var panel = fullscreen.FindControl<Border>("SearchPanel")!;
                    var searchButton = fullscreen.FindControl<Button>("SearchButton")!;
                    var entry = fullscreen.SearchTextEntry;

                    Click(searchButton);
                    Assert.True(entry.IsOpen);
                    Assert.True(panel.IsVisible);
                    Assert.Same(entry.Keys.Children[0], fullscreen.FocusManager!.GetFocusedElement());

                    // The controller keyboard still types and edits.
                    fullscreen.HandleController(GamepadButton.Right);
                    fullscreen.HandleController(GamepadButton.Accept);
                    Assert.Equal("b", entry.Value);
                    Click(entry.BackspaceKey);
                    Assert.Equal("", entry.Value);

                    // Up from the top key row reaches the native field; Down returns.
                    entry.Keys.Children[0].Focus(NavigationMethod.Directional);
                    fullscreen.HandleController(GamepadButton.Up);
                    Assert.Same(entry.Input, fullscreen.FocusManager!.GetFocusedElement());
                    fullscreen.HandleController(GamepadButton.Down);
                    Assert.Same(entry.Keys.Children[0], fullscreen.FocusManager!.GetFocusedElement());
                    fullscreen.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
                    Assert.DoesNotContain(" ", entry.Value);
                    // A text input event reaches the field even while a controller key has focus.
                    fullscreen.KeyTextInput("x");
                    Assert.EndsWith("x", entry.Value);
                    Assert.DoesNotContain(" ", entry.Value);
                    Click(entry.ClearKey);

                    // The native text box keeps the physical keyboard and IME path.
                    entry.Input.Focus(NavigationMethod.Directional);
                    fullscreen.KeyTextInput("Café ");
                    fullscreen.KeyTextInput("🎮");
                    Assert.Equal("Café 🎮", entry.Value);
                    Click(entry.BackspaceKey);
                    Assert.Equal("Café ", entry.Value);
                    fullscreen.KeyTextInput("🎮");

                    entry.ApplyKey.Focus(NavigationMethod.Directional);
                    fullscreen.HandleController(GamepadButton.Accept);
                    await fullscreen.OperationTask;

                    Assert.False(entry.IsOpen);
                    Assert.False(panel.IsVisible);
                    Assert.Equal("Café 🎮", model.SearchTerm);
                    Assert.Equal("Café 🎮", Assert.IsType<LibraryRow>(Assert.Single(games.Items)).Name);
                    Assert.Same(games, fullscreen.FocusManager!.GetFocusedElement());

                    // Reopening seeds the stored query, and cancelling keeps it unchanged.
                    Click(searchButton);
                    Assert.Equal("Café 🎮", entry.Value);
                    entry.Value = "Zulu";
                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(entry.IsOpen);
                    Assert.False(panel.IsVisible);
                    Assert.Equal("Café 🎮", model.SearchTerm);
                    Assert.Equal("Café 🎮", entry.Value);
                    Assert.Equal("Café 🎮", Assert.IsType<LibraryRow>(Assert.Single(games.Items)).Name);
                    Assert.Same(searchButton, fullscreen.FocusManager!.GetFocusedElement());

                    // Controller Accept applies while the native field owns focus.
                    Click(searchButton);
                    entry.Input.Focus(NavigationMethod.Directional);
                    fullscreen.HandleController(GamepadButton.Accept);
                    await fullscreen.OperationTask;
                    Assert.False(entry.IsOpen);
                    Assert.False(panel.IsVisible);
                    Assert.Equal("Café 🎮", model.SearchTerm);
                    Assert.Same(games, fullscreen.FocusManager!.GetFocusedElement());

                    // Caps state resets when the keyboard reopens, matching the old search panel.
                    Click(searchButton);
                    Click(entry.CapsKey);
                    Assert.Equal("Caps: On", entry.CapsKey.Content);
                    fullscreen.HandleController(GamepadButton.Back);
                    Click(searchButton);
                    Assert.Equal("Caps: Off", entry.CapsKey.Content);
                    Assert.Equal(["a", "b", "c"],
                        entry.Keys.Children.OfType<Button>().Take(3).Select(button => (string)button.Content!));
                    fullscreen.HandleController(GamepadButton.Back);
                }
                finally
                {
                    fullscreen.Close();
                    await closed;
                    owner.Close();
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Fullscreen_text_entry_preserves_graphemes_and_bounds_overlength_input()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-text-entry-unicode-");
        try
        {
            var path = Path.Combine(directory.FullName, "library.sqlite");
            await SeedFullscreenGamesAsync(path, token, new Game(Guid.NewGuid(), "zulu", "Zulu") { IsInstalled = true });
            using var host = new PluginHost(PluginSurface.Desktop | PluginSurface.Fullscreen);
            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                var model = new LibraryViewModel(path, host, ownsPlugins: false);
                var owner = new Window { Width = 1280, Height = 720 };
                var fullscreen = new FullscreenLibraryWindow(model, new SteamPlayRequest(new Opener()));
                owner.Show();
                var closed = fullscreen.RunAsync(owner);
                try
                {
                    await fullscreen.OperationTask;
                    Click(fullscreen.FindControl<Button>("SearchButton")!);
                    var entry = fullscreen.SearchTextEntry;
                    entry.Input.Focus(NavigationMethod.Directional);

                    // Intermediate Unicode editing keeps the combining sequence intact.
                    fullscreen.KeyTextInput("e");
                    fullscreen.KeyTextInput("\u0301");
                    Assert.Equal("e\u0301", entry.Value);
                    Assert.Single(StringInfo.ParseCombiningCharacters(entry.Value ?? ""));
                    Click(entry.BackspaceKey);
                    Assert.Equal("", entry.Value);

                    // A surrogate pair is removed as one visible character.
                    fullscreen.KeyTextInput("🎮🎮");
                    Assert.Equal(4, entry.Value!.Length);
                    Click(entry.BackspaceKey);
                    Assert.Equal("🎮", entry.Value);

                    // Typing past an explicit bound truncates on complete text elements only.
                    entry.MaxLength = 40;
                    fullscreen.KeyTextInput(string.Concat(Enumerable.Repeat("🎮", 85)));
                    var bounded = entry.Value;
                    Assert.Equal(40, StringInfo.ParseCombiningCharacters(bounded).Length);
                    Assert.Equal(80, bounded.Length);
                    AssertWellFormedUtf16(bounded);

                    // Direct external assignment is bounded the same way and keeps pairs intact.
                    entry.Value = string.Concat(Enumerable.Repeat("🎮", 100));
                    Assert.Equal(40, StringInfo.ParseCombiningCharacters(entry.Value ?? "").Length);
                    Assert.Equal(80, entry.Value!.Length);
                    AssertWellFormedUtf16(entry.Value!);
                }
                finally
                {
                    fullscreen.Close();
                    await closed;
                    owner.Close();
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Fullscreen_profile_name_applies_persists_and_cancels_without_mutation()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-profile-name-");
        try
        {
            var path = Path.Combine(directory.FullName, "library.sqlite");
            var settingsRoot = Path.Combine(directory.FullName, "plugin-settings");
            await SeedFullscreenGamesAsync(path, token, new Game(Guid.NewGuid(), "zulu", "Zulu") { IsInstalled = true });
            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                using (var host = new PluginHost(PluginSurface.Desktop | PluginSurface.Fullscreen,
                           settingsStore: new FilePluginSettingsStore(settingsRoot)))
                {
                    var model = new LibraryViewModel(path, host, ownsPlugins: false);
                    var owner = new Window { Width = 1280, Height = 720 };
                    var fullscreen = new FullscreenLibraryWindow(model, new SteamPlayRequest(new Opener()));
                    owner.Show();
                    var closed = fullscreen.RunAsync(owner);
                    try
                    {
                        await fullscreen.OperationTask;
                        OpenSettings(fullscreen);
                        var profileButton = fullscreen.FindControl<Button>("ProfileNameButton")!;
                        var overlay = fullscreen.FindControl<Border>("ProfileNameOverlay")!;
                        var entry = fullscreen.ProfileEntry;

                        Click(profileButton);
                        Assert.True(overlay.IsVisible);
                        Assert.True(entry.IsOpen);
                        Assert.Same(entry.Input, fullscreen.FocusManager!.GetFocusedElement());
                        entry.Value = "Ada";
                        fullscreen.KeyTextInput(" ");
                        Assert.Equal("Ada ", entry.Value);
                        fullscreen.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, "\t");
                        var tabbed = Assert.IsAssignableFrom<Control>(fullscreen.FocusManager!.GetFocusedElement());
                        Assert.Contains(tabbed, entry.GetVisualDescendants().OfType<Control>());

                        entry.Value = " " + new string('n', 40) + " ";
                        entry.ApplyKey.Focus(NavigationMethod.Directional);
                        fullscreen.HandleController(GamepadButton.Accept);
                        Assert.Equal(new string('n', 40), fullscreen.ProfileName);
                        Assert.Equal(new string('n', 40),
                            host.SettingsStore.Get(PluginHost.HostStatePluginId, "fullscreen.profile.name"));

                        Click(profileButton);
                        entry.Value = "  Ada Lovelace  ";
                        entry.ApplyKey.Focus(NavigationMethod.Directional);
                        fullscreen.HandleController(GamepadButton.Accept);

                        Assert.False(overlay.IsVisible);
                        Assert.False(entry.IsOpen);
                        Assert.Equal("Ada Lovelace", fullscreen.ProfileName);
                        Assert.Equal("Ada Lovelace",
                            host.SettingsStore.Get(PluginHost.HostStatePluginId, "fullscreen.profile.name"));
                        var homeName = fullscreen.FindControl<TextBlock>("HomeProfileNameText")!;
                        Assert.True(homeName.IsVisible);
                        Assert.Equal("Playing as Ada Lovelace", homeName.Text);
                        Assert.Same(profileButton, fullscreen.FocusManager!.GetFocusedElement());

                        // Cancel discards the edit and leaves persisted state untouched.
                        Click(profileButton);
                        entry.Value = "Grace Hopper";
                        fullscreen.HandleController(GamepadButton.Back);
                        Assert.False(overlay.IsVisible);
                        Assert.False(entry.IsOpen);
                        Assert.Equal("Ada Lovelace", fullscreen.ProfileName);
                        Assert.Equal("Ada Lovelace", entry.Value);
                        Assert.Equal("Ada Lovelace",
                            host.SettingsStore.Get(PluginHost.HostStatePluginId, "fullscreen.profile.name"));
                        Assert.Equal("Playing as Ada Lovelace", homeName.Text);
                        Assert.Same(profileButton, fullscreen.FocusManager!.GetFocusedElement());

                        // Physical arrows stay in the native field, and native Enter submits it.
                        Click(profileButton);
                        entry.Input.Focus(NavigationMethod.Directional);
                        entry.Input.CaretIndex = 4;
                        fullscreen.KeyPress(Key.Left, RawInputModifiers.None, PhysicalKey.ArrowLeft, "");
                        Assert.Equal(3, entry.Input.CaretIndex);
                        fullscreen.KeyPress(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, "");
                        Assert.Equal(4, entry.Input.CaretIndex);
                        Assert.Same(entry.Input, fullscreen.FocusManager!.GetFocusedElement());
                        fullscreen.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r");
                        Assert.False(entry.IsOpen);
                        Assert.Equal("Ada Lovelace", fullscreen.ProfileName);
                        Assert.Same(profileButton, fullscreen.FocusManager!.GetFocusedElement());

                        // Enter on Cancel cancels instead of applying the edit.
                        Click(profileButton);
                        entry.Value = "Grace Hopper";
                        entry.CancelKey.Focus(NavigationMethod.Directional);
                        fullscreen.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r");
                        Assert.False(entry.IsOpen);
                        Assert.Equal("Ada Lovelace", fullscreen.ProfileName);
                        Assert.Equal("Ada Lovelace", entry.Value);
                        Assert.Same(profileButton, fullscreen.FocusManager!.GetFocusedElement());

                        // Empty is allowed and clears the host chrome.
                        Click(profileButton);
                        entry.Value = "";
                        entry.ApplyKey.Focus(NavigationMethod.Directional);
                        fullscreen.HandleController(GamepadButton.Accept);
                        Assert.Equal("", fullscreen.ProfileName);
                        Assert.Equal("", host.SettingsStore.Get(PluginHost.HostStatePluginId, "fullscreen.profile.name"));
                        Assert.False(homeName.IsVisible);
                        Assert.Equal("No display name set.",
                            fullscreen.FindControl<TextBlock>("SettingsProfileNameText")!.Text);

                        // Restore the name before the restart check.
                        Click(profileButton);
                        entry.Value = "Ada Lovelace";
                        entry.ApplyKey.Focus(NavigationMethod.Directional);
                        fullscreen.HandleController(GamepadButton.Accept);
                        Assert.Equal("Ada Lovelace", fullscreen.ProfileName);
                    }
                    finally
                    {
                        fullscreen.Close();
                        await closed;
                        owner.Close();
                    }
                }

                using (var restartedHost = new PluginHost(PluginSurface.Desktop | PluginSurface.Fullscreen,
                           settingsStore: new FilePluginSettingsStore(settingsRoot)))
                {
                    var model = new LibraryViewModel(path, restartedHost, ownsPlugins: false);
                    var owner = new Window { Width = 1280, Height = 720 };
                    var fullscreen = new FullscreenLibraryWindow(model, new SteamPlayRequest(new Opener()));
                    owner.Show();
                    var closed = fullscreen.RunAsync(owner);
                    try
                    {
                        await fullscreen.OperationTask;
                        Assert.Equal("Ada Lovelace", fullscreen.ProfileName);
                        var homeName = fullscreen.FindControl<TextBlock>("HomeProfileNameText")!;
                        Assert.True(homeName.IsVisible);
                        Assert.Equal("Playing as Ada Lovelace", homeName.Text);

                        OpenSettings(fullscreen);
                        var restartedProfileButton = fullscreen.FindControl<Button>("ProfileNameButton")!;
                        Assert.Contains(restartedProfileButton.GetVisualDescendants().OfType<TextBlock>(),
                            text => text.Text == "Display name: Ada Lovelace");
                        Assert.Equal("Display name: Ada Lovelace",
                            fullscreen.FindControl<TextBlock>("ProfileNameButtonText")!.Text);
                    }
                    finally
                    {
                        fullscreen.Close();
                        await closed;
                        owner.Close();
                    }
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(ThemePackDefaults.DefaultFullscreenThemeId)]
    [InlineData(FullscreenTheme.Ps5ishId)]
    [InlineData(FullscreenTheme.CompactId)]
    public async Task Fullscreen_text_entry_restores_focus_and_ignores_input_when_closed(string themeId)
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-text-entry-focus-");
        try
        {
            var path = Path.Combine(directory.FullName, "library.sqlite");
            await SeedFullscreenGamesAsync(path, token,
                new Game(Guid.NewGuid(), "zulu", "Zulu") { IsInstalled = true },
                new Game(Guid.NewGuid(), "yankee", "Yankee") { IsInstalled = true });
            using var host = new PluginHost(PluginSurface.Desktop | PluginSurface.Fullscreen);
            Assert.True(host.SetActiveFullscreenThemeId(themeId));
            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                var model = new LibraryViewModel(path, host, ownsPlugins: false);
                var owner = new Window { Width = 1280, Height = 720 };
                var fullscreen = new FullscreenLibraryWindow(model, new SteamPlayRequest(new Opener()));
                owner.Show();
                var closed = fullscreen.RunAsync(owner);
                try
                {
                    await fullscreen.OperationTask;
                    var games = fullscreen.FindControl<ListBox>("GameList")!;
                    var panel = fullscreen.FindControl<Border>("SearchPanel")!;
                    var searchButton = fullscreen.FindControl<Button>("SearchButton")!;
                    var entry = fullscreen.SearchTextEntry;

                    // Cancel restores the invoker and never applies the edit.
                    searchButton.Focus(NavigationMethod.Directional);
                    fullscreen.HandleController(GamepadButton.Accept);
                    Assert.True(entry.IsOpen);
                    Assert.Same(entry.Keys.Children[0], fullscreen.FocusManager!.GetFocusedElement());
                    entry.Value = "Zulu";
                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(entry.IsOpen);
                    Assert.False(panel.IsVisible);
                    Assert.Equal("", model.SearchTerm);
                    Assert.Equal("", entry.Value);
                    Assert.Equal(2, games.ItemCount);
                    Assert.Same(searchButton, fullscreen.FocusManager!.GetFocusedElement());

                    // Repeated open/cancel cycles keep the same clean state and focus.
                    for (var attempt = 0; attempt < 3; attempt++)
                    {
                        Click(searchButton);
                        Assert.True(entry.IsOpen);
                        fullscreen.HandleController(GamepadButton.Back);
                        Assert.False(entry.IsOpen);
                        Assert.False(panel.IsVisible);
                        Assert.Same(searchButton, fullscreen.FocusManager!.GetFocusedElement());
                    }

                    // Apply closes the entry and hands focus back to the library grid.
                    searchButton.Focus(NavigationMethod.Directional);
                    fullscreen.HandleController(GamepadButton.Accept);
                    entry.Value = "Zulu";
                    entry.ApplyKey.Focus(NavigationMethod.Directional);
                    fullscreen.HandleController(GamepadButton.Accept);
                    await fullscreen.OperationTask;
                    Assert.False(entry.IsOpen);
                    Assert.False(panel.IsVisible);
                    Assert.Equal("Zulu", model.SearchTerm);
                    Assert.Equal("Zulu", Assert.IsType<LibraryRow>(Assert.Single(games.Items)).Name);
                    Assert.Same(games, fullscreen.FocusManager!.GetFocusedElement());

                    // A closed entry takes no keyboard or controller input.
                    var storedTerm = model.SearchTerm;
                    var storedText = entry.Value;
                    games.Focus(NavigationMethod.Directional);
                    fullscreen.KeyTextInput("leak");
                    fullscreen.KeyPress(Key.L, RawInputModifiers.None, PhysicalKey.L, "l");
                    entry.Navigate(GamepadButton.Accept);
                    Assert.False(entry.IsOpen);
                    Assert.False(panel.IsVisible);
                    Assert.Equal(storedText, entry.Value);
                    Assert.Equal(storedTerm, model.SearchTerm);
                    Assert.Same(games, fullscreen.FocusManager!.GetFocusedElement());

                    // The same focus contract holds for the second host field.
                    OpenSettings(fullscreen);
                    var profileButton = fullscreen.FindControl<Button>("ProfileNameButton")!;
                    Click(profileButton);
                    Assert.True(fullscreen.ProfileEntry.IsOpen);
                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(fullscreen.ProfileEntry.IsOpen);
                    Assert.Same(profileButton, fullscreen.FocusManager!.GetFocusedElement());
                }
                finally
                {
                    fullscreen.Close();
                    await closed;
                    owner.Close();
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static void AssertWellFormedUtf16(string text)
    {
        for (var index = 0; index < text.Length; index++)
        {
            if (char.IsHighSurrogate(text[index]))
            {
                Assert.True(index + 1 < text.Length && char.IsLowSurrogate(text[index + 1]),
                    "A high surrogate was left without its pair.");
                index++;
            }
            else
            {
                Assert.False(char.IsLowSurrogate(text[index]), "A low surrogate was left without its pair.");
            }
        }
    }


    [Fact]
    public async Task Home_queries_only_on_route_open_stays_bounded_and_invalidates_after_a_local_edit()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-home-10000-");
        try
        {
            var path = Path.Combine(directory.FullName, "library.sqlite");
            var seeded = Enumerable.Range(0, 10_000)
                .Select(index => new Game(Guid.NewGuid(), $"local-{index}", $"Game {index:D5}")
                {
                    IsInstalled = true,
                })
                .ToArray();
            await SeedFullscreenGamesAsync(path, token, seeded);

            using var host = new PluginHost(PluginSurface.Desktop | PluginSurface.Fullscreen);
            var plugin = new CouchLibraryPlugin();
            Assert.True(host.RegisterBuiltIn(plugin));
            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                var model = new LibraryViewModel(path, host, ownsPlugins: false);
                var owner = new Window { Width = 1920, Height = 1080 };
                var fullscreen = new FullscreenLibraryWindow(model, new SteamPlayRequest(new Opener()))
                {
                    WindowState = WindowState.Normal,
                    Width = 1920,
                    Height = 1080,
                };
                owner.Show();
                var closed = fullscreen.RunAsync(owner);
                try
                {
                    await fullscreen.OperationTask;
                    var home = fullscreen.FindControl<Border>("HomeOverlay")!;
                    var continueShelf = fullscreen.FindControl<ListBox>("HomeContinueList")!;
                    var discoverShelf = fullscreen.FindControl<ListBox>("HomeDiscoverList")!;
                    var quickAccessButton = fullscreen.FindControl<Button>("QuickAccessButton")!;

                    // Library load never touches Home data.
                    Assert.False(home.IsVisible);
                    Assert.Equal(0, plugin.QueryCount);

                    Click(quickAccessButton);
                    var first = System.Diagnostics.Stopwatch.StartNew();
                    Click(fullscreen.FindControl<StackPanel>("QuickAccessDestinations")!.Children
                        .OfType<Button>().Single(button => Equals(button.Content, "Home")));
                    await fullscreen.HomeTask;
                    first.Stop();
                    Console.WriteLine($"Home first open (ms): {first.Elapsed.TotalMilliseconds:F2}");
                    Assert.True(home.IsVisible);
                    Assert.Equal(1, plugin.QueryCount);
                    Assert.InRange(discoverShelf.ItemCount, 1, CouchLibraryPlugin.MaxShelfItems);
                    Assert.Equal(0, continueShelf.ItemCount);
                    Assert.InRange(discoverShelf.ItemCount + continueShelf.ItemCount,
                        1, CouchLibraryPlugin.MaxShelfItems * 2);
                    Assert.InRange(fullscreen.HomeArtworkLoads, 0, CouchLibraryPlugin.MaxShelfItems);

                    // Reopening with the same revision and policy reuses the snapshot and stays
                    // inside the existing one-frame navigation budget.
                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(home.IsVisible);
                    Click(quickAccessButton);
                    var warm = System.Diagnostics.Stopwatch.StartNew();
                    Click(fullscreen.FindControl<StackPanel>("QuickAccessDestinations")!.Children
                        .OfType<Button>().Single(button => Equals(button.Content, "Home")));
                    await fullscreen.HomeTask;
                    warm.Stop();
                    Console.WriteLine($"Home warm open (ms): {warm.Elapsed.TotalMilliseconds:F2}");
                    Assert.Equal(1, plugin.QueryCount);
                    Assert.True(warm.Elapsed.TotalMilliseconds < 33,
                        $"Home warm open took {warm.Elapsed.TotalMilliseconds:F2} ms.");
                    fullscreen.HandleController(GamepadButton.Back);

                    // A committed local edit advances the revision and the next open reloads.
                    var database = await LibraryDatabase.OpenAsync(path, token);
                    var fresh = new Game(Guid.NewGuid(), "fresh", "Fresh Play")
                    {
                        IsInstalled = true,
                        LastActivity = DateTime.UtcNow,
                        PlayCount = 1,
                    };
                    var hiddenFresh = new Game(Guid.NewGuid(), "hidden-fresh", "Hidden Fresh")
                    {
                        IsInstalled = true,
                        Favorite = true,
                        Hidden = true,
                        LastActivity = DateTime.UtcNow.AddMinutes(1),
                        PlayCount = 1,
                    };
                    await database.WriteAsync(async write =>
                    {
                        await write.Games.AddAsync(new StoredGame(fresh));
                        await write.Games.AddAsync(new StoredGame(hiddenFresh));
                        return true;
                    }, token);

                    Click(quickAccessButton);
                    Click(fullscreen.FindControl<StackPanel>("QuickAccessDestinations")!.Children
                        .OfType<Button>().Single(button => Equals(button.Content, "Home")));
                    await fullscreen.HomeTask;
                    Assert.Equal(2, plugin.QueryCount);
                    var continueCards = Assert.IsAssignableFrom<IReadOnlyList<FullscreenHomeCard>>(
                        continueShelf.ItemsSource).ToArray();
                    Assert.Equal("Fresh Play", Assert.Single(continueCards).Name);
                    Assert.DoesNotContain(continueCards,
                        card => card.Name == "Hidden Fresh");
                    Assert.InRange(discoverShelf.ItemCount, 1, CouchLibraryPlugin.MaxShelfItems);

                    fullscreen.HandleController(GamepadButton.Back);
                }
                finally
                {
                    fullscreen.Close();
                    await closed;
                    owner.Close();
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }


    [Theory]
    [InlineData(ThemePackDefaults.DefaultFullscreenThemeId)]
    [InlineData(FullscreenTheme.Ps5ishId)]
    [InlineData(FullscreenTheme.CompactId)]
    public async Task Home_route_lists_bounded_shelves_from_quick_access_and_main_menu(string themeId)
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-home-");
        try
        {
            var path = Path.Combine(directory.FullName, "library.sqlite");
            await SeedFullscreenGamesAsync(path, token,
                new Game(Guid.NewGuid(), "alpha", "Alpha")
                {
                    IsInstalled = true,
                    LastActivity = DateTime.UtcNow.AddDays(-1),
                    PlayCount = 2,
                    CoverImage = "cover.png",
                },
                new Game(Guid.NewGuid(), "bravo", "Bravo")
                {
                    IsInstalled = true,
                    LastActivity = DateTime.UtcNow.AddDays(-3),
                    PlayCount = 1,
                },
                new Game(Guid.NewGuid(), "charlie", "Charlie") { IsInstalled = true },
                new Game(Guid.NewGuid(), "delta", "Delta") { Favorite = true },
                new Game(Guid.NewGuid(), "echo", "Hidden Echo") { Favorite = true, Hidden = true });

            using var host = new PluginHost(PluginSurface.Desktop | PluginSurface.Fullscreen);
            var plugin = new CouchLibraryPlugin();
            Assert.True(host.RegisterBuiltIn(plugin));
            Assert.True(host.SetActiveFullscreenThemeId(themeId));
            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                WriteSolidPng(Path.Combine(directory.FullName, "cover.png"), Colors.DarkSlateBlue);
                var model = new LibraryViewModel(path, host, ownsPlugins: false);
                var owner = new Window { Width = 1280, Height = 720 };
                var fullscreen = new FullscreenLibraryWindow(model, new SteamPlayRequest(new Opener()));
                owner.Show();
                var closed = fullscreen.RunAsync(owner);
                try
                {
                    await fullscreen.OperationTask;
                    var games = fullscreen.FindControl<ListBox>("GameList")!;
                    var home = fullscreen.FindControl<Border>("HomeOverlay")!;
                    var continueShelf = fullscreen.FindControl<ListBox>("HomeContinueList")!;
                    var discoverShelf = fullscreen.FindControl<ListBox>("HomeDiscoverList")!;
                    var quickAccess = fullscreen.FindControl<Border>("QuickAccessOverlay")!;
                    var destinations = fullscreen.FindControl<StackPanel>("QuickAccessDestinations")!;
                    var menu = fullscreen.FindControl<Border>("MainMenuOverlay")!;

                    SelectGame(model, games, "Bravo");
                    Assert.False(home.IsVisible);
                    Assert.Equal(0, plugin.QueryCount);

                    // Home is a deliberate Quick Access destination, never a startup surface.
                    var quickAccessButton = fullscreen.FindControl<Button>("QuickAccessButton")!;
                    quickAccessButton.Focus();
                    Click(quickAccessButton);
                    Assert.True(quickAccess.IsVisible);
                    var homeRow = Assert.Single(destinations.Children.OfType<Button>(),
                        button => Equals(button.Content, "Home"));
                    Assert.Contains("Open Home", AutomationProperties.GetName(homeRow));
                    Click(homeRow);
                    await fullscreen.HomeTask;
                    Assert.True(home.IsVisible);
                    Assert.False(quickAccess.IsVisible);
                    Assert.False(games.IsEffectivelyEnabled);
                    Assert.Equal(1, plugin.QueryCount);
                    Assert.Equal(1, fullscreen.HomeOpenCount);

                    var continueCards = Assert.IsAssignableFrom<IReadOnlyList<FullscreenHomeCard>>(
                        continueShelf.ItemsSource).ToArray();
                    var discoverCards = Assert.IsAssignableFrom<IReadOnlyList<FullscreenHomeCard>>(
                        discoverShelf.ItemsSource).ToArray();
                    Assert.InRange(continueCards.Length, 1, CouchLibraryPlugin.MaxShelfItems);
                    Assert.InRange(discoverCards.Length, 1, CouchLibraryPlugin.MaxShelfItems);
                    Assert.All(continueCards.Concat(discoverCards),
                        card => Assert.False(string.IsNullOrWhiteSpace(card.Reason)));
                    Assert.Equal(["Alpha", "Bravo"], continueCards.Select(card => card.Name));
                    Assert.DoesNotContain(continueCards.Concat(discoverCards), card => card.Name == "Hidden Echo");
                    Assert.Contains(discoverCards, card => card.Name == "Charlie");
                    Assert.Contains(discoverCards, card => card.Name == "Delta");
                    Assert.Contains("played", continueCards[0].Reason, StringComparison.OrdinalIgnoreCase);
                    fullscreen.UpdateLayout();
                    PumpUntil(() => fullscreen.HomeArtworkLoads > 0, token);
                    Assert.InRange(fullscreen.HomeArtworkLoads, 1, CouchLibraryPlugin.MaxShelfItems * 2);
                    var homeCover = continueShelf.GetVisualDescendants().OfType<Image>().First();
                    await WaitForArtworkAsync(homeCover, token);
                    Assert.NotNull(homeCover.Source);

                    // Back returns to the library with the same selection and invoking focus.
                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(home.IsVisible);
                    Assert.Equal("Bravo", Assert.IsType<LibraryRow>(games.SelectedItem).Name);
                    Assert.Same(quickAccessButton, fullscreen.FocusManager!.GetFocusedElement());

                    // The Main Menu offers the same host-owned route.
                    fullscreen.HandleController(GamepadButton.Start);
                    Assert.True(menu.IsVisible);
                    Click(fullscreen.FindControl<Button>("MainMenuHomeButton")!);
                    await fullscreen.HomeTask;
                    Assert.True(home.IsVisible);
                    Assert.False(menu.IsVisible);
                    Assert.Equal(2, fullscreen.HomeOpenCount);
                    Assert.Equal("Bravo", Assert.IsType<LibraryRow>(games.SelectedItem).Name);

                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(home.IsVisible);
                    Assert.Equal("Bravo", Assert.IsType<LibraryRow>(games.SelectedItem).Name);
                    Assert.Same(games, fullscreen.FocusManager.GetFocusedElement());
                    Assert.True(games.IsEffectivelyEnabled);
                }
                finally
                {
                    fullscreen.Close();
                    await closed;
                    owner.Close();
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Home_card_opens_the_existing_details_path_and_play_uses_the_existing_launcher()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-home-play-");
        try
        {
            var path = Path.Combine(directory.FullName, "library.sqlite");
            var steam = new Game(Guid.NewGuid(), "220", "Half-Life 2")
            {
                PluginId = StoreCatalog.SteamPluginId,
                IsInstalled = true,
                LastActivity = DateTime.UtcNow.AddHours(-2),
                PlayCount = 3,
            };
            await SeedFullscreenGamesAsync(path, token, steam, new Game(Guid.NewGuid(), "other", "Other") { IsInstalled = true });

            using var host = new PluginHost(PluginSurface.Desktop | PluginSurface.Fullscreen);
            Assert.True(host.RegisterBuiltIn(new SteamPlugin()));
            Assert.True(host.RegisterBuiltIn(new CouchLibraryPlugin()));
            var opener = new Opener();
            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                var model = new LibraryViewModel(path, host, ownsPlugins: false);
                var owner = new Window { Width = 1280, Height = 720 };
                var fullscreen = new FullscreenLibraryWindow(model, new SteamPlayRequest(opener));
                owner.Show();
                var closed = fullscreen.RunAsync(owner);
                try
                {
                    await fullscreen.OperationTask;
                    var games = fullscreen.FindControl<ListBox>("GameList")!;
                    var details = fullscreen.FindControl<ScrollViewer>("DetailsPanel")!;

                    // A search filter excludes the Home card; activating it must clear filters
                    // and still use the existing details path.
                    Click(fullscreen.FindControl<Button>("SearchButton")!);
                    fullscreen.SearchTextEntry.Input!.Text = "no-such-game";
                    Click(fullscreen.SearchTextEntry.ApplyKey!);
                    await fullscreen.OperationTask;
                    Assert.Equal(0, games.ItemCount);

                    Click(fullscreen.FindControl<Button>("QuickAccessButton")!);
                    var homeRow = fullscreen.FindControl<StackPanel>("QuickAccessDestinations")!.Children
                        .OfType<Button>().Single(button => Equals(button.Content, "Home"));
                    Click(homeRow);
                    await fullscreen.HomeTask;
                    var continueShelf = fullscreen.FindControl<ListBox>("HomeContinueList")!;
                    Assert.Equal("Half-Life 2", Assert.IsType<FullscreenHomeCard>(continueShelf.SelectedItem).Name);
                    // Accept opens the existing details/selection path for the chosen game.
                    fullscreen.HandleController(GamepadButton.Accept);
                    PumpUntil(() => details.IsVisible
                        && games.SelectedItem is LibraryRow row && row.Id == steam.Id, token);
                    await fullscreen.OperationTask;
                    Assert.False(fullscreen.FindControl<Border>("HomeOverlay")!.IsVisible);
                    Assert.True(details.IsVisible);
                    Assert.Equal(steam.Id, Assert.IsType<LibraryRow>(games.SelectedItem).Id);

                    // Play still hands off through SteamPlayRequest.
                    Click(fullscreen.FindControl<Button>("PlayButton")!);
                    await fullscreen.OperationTask;
                    Assert.Contains(opener.Requests, request => request.Arguments.Any(argument => argument.Contains("220")));

                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(details.IsVisible);
                    Assert.Equal(steam.Id, Assert.IsType<LibraryRow>(games.SelectedItem).Id);
                }
                finally
                {
                    fullscreen.Close();
                    await closed;
                    owner.Close();
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Home_is_empty_without_games_and_restores_the_library()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-home-empty-");
        try
        {
            var path = Path.Combine(directory.FullName, "library.sqlite");
            using var host = new PluginHost(PluginSurface.Desktop | PluginSurface.Fullscreen);
            Assert.True(host.RegisterBuiltIn(new CouchLibraryPlugin()));
            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                var model = new LibraryViewModel(path, host, ownsPlugins: false);
                var owner = new Window { Width = 1280, Height = 720 };
                var fullscreen = new FullscreenLibraryWindow(model, new SteamPlayRequest(new Opener()));
                owner.Show();
                var closed = fullscreen.RunAsync(owner);
                try
                {
                    await fullscreen.OperationTask;
                    var games = fullscreen.FindControl<ListBox>("GameList")!;
                    Click(fullscreen.FindControl<Button>("QuickAccessButton")!);
                    var homeRow = fullscreen.FindControl<StackPanel>("QuickAccessDestinations")!.Children
                        .OfType<Button>().Single(button => Equals(button.Content, "Home"));
                    Click(homeRow);
                    await fullscreen.HomeTask;

                    var home = fullscreen.FindControl<Border>("HomeOverlay")!;
                    Assert.True(home.IsVisible);
                    Assert.Equal(0, fullscreen.FindControl<ListBox>("HomeContinueList")!.ItemCount);
                    Assert.Equal(0, fullscreen.FindControl<ListBox>("HomeDiscoverList")!.ItemCount);
                    Assert.True(fullscreen.FindControl<TextBlock>("HomeEmptyText")!.IsVisible);
                    Assert.Same(fullscreen.FindControl<Button>("CloseHomeButton"),
                        fullscreen.FocusManager!.GetFocusedElement());

                    // With both shelves empty the Summary action is still on the D-pad path.
                    fullscreen.HandleController(GamepadButton.Up);
                    Assert.Same(fullscreen.FindControl<Button>("HomeSummaryButton"),
                        fullscreen.FocusManager.GetFocusedElement());
                    fullscreen.HandleController(GamepadButton.Accept);
                    await fullscreen.SummaryTask;
                    Assert.True(fullscreen.FindControl<Border>("SummaryOverlay")!.IsVisible);
                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.True(home.IsVisible);
                    Assert.Same(fullscreen.FindControl<Button>("HomeSummaryButton"),
                        fullscreen.FocusManager.GetFocusedElement());

                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(home.IsVisible);
                    Assert.Same(games, fullscreen.FocusManager.GetFocusedElement());
                }
                finally
                {
                    fullscreen.Close();
                    await closed;
                    owner.Close();
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }


    [Theory]
    [InlineData(ThemePackDefaults.DefaultFullscreenThemeId)]
    [InlineData(FullscreenTheme.Ps5ishId)]
    [InlineData(FullscreenTheme.CompactId)]
    public async Task Summary_opens_from_home_and_main_menu_with_lifetime_and_period_history(string themeId)
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-summary-");
        try
        {
            var path = Path.Combine(directory.FullName, "library.sqlite");
            var alphaId = Guid.NewGuid();
            var bravoId = Guid.NewGuid();
            var charlieId = Guid.NewGuid();
            await SeedFullscreenGamesAsync(path, token,
                new Game(alphaId, "alpha", "Alpha") { IsInstalled = true, Favorite = true, Playtime = 7200 },
                new Game(bravoId, "bravo", "Bravo") { IsInstalled = true },
                new Game(charlieId, "charlie", "Charlie"));
            var june = new DateTime(2026, 6, 10, 12, 0, 0, DateTimeKind.Utc);
            await RecordSummarySessionAsync(path, alphaId, june, 3600, token);
            await RecordSummarySessionAsync(path, bravoId, june.AddDays(10), 1800, token);

            using var host = new PluginHost(PluginSurface.Desktop | PluginSurface.Fullscreen);
            Assert.True(host.RegisterBuiltIn(new CouchLibraryPlugin()));
            Assert.True(host.SetActiveFullscreenThemeId(themeId));
            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                var model = new LibraryViewModel(path, host, ownsPlugins: false);
                var owner = new Window { Width = 1920, Height = 1080 };
                var fullscreen = new FullscreenLibraryWindow(model, new SteamPlayRequest(new Opener()))
                {
                    SummaryTimeZone = TimeZoneInfo.Utc,
                    SummaryTimeProvider = new FixedTimeProvider(new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero)),
                    WindowState = WindowState.Normal,
                    Width = 1920,
                    Height = 1080,
                };
                owner.Show();
                var closed = fullscreen.RunAsync(owner);
                try
                {
                    await fullscreen.OperationTask;
                    var games = fullscreen.FindControl<ListBox>("GameList")!;
                    var home = fullscreen.FindControl<Border>("HomeOverlay")!;
                    var summary = fullscreen.FindControl<Border>("SummaryOverlay")!;
                    var monthButton = fullscreen.FindControl<Button>("SummaryMonthButton")!;
                    var yearButton = fullscreen.FindControl<Button>("SummaryYearButton")!;
                    var previousButton = fullscreen.FindControl<Button>("SummaryPreviousButton")!;
                    var nextButton = fullscreen.FindControl<Button>("SummaryNextButton")!;
                    var periodText = fullscreen.FindControl<TextBlock>("SummaryPeriodText")!;
                    var trackedText = fullscreen.FindControl<TextBlock>("SummaryTrackedText")!;
                    var sessionText = fullscreen.FindControl<TextBlock>("SummarySessionText")!;
                    var topGames = fullscreen.FindControl<StackPanel>("SummaryTopGames")!;

                    SelectGame(model, games, "Bravo");
                    Assert.False(summary.IsVisible);
                    Assert.Equal(0, fullscreen.SummaryQueryCount);

                    // Home carries a deliberate Summary action.
                    Click(fullscreen.FindControl<Button>("QuickAccessButton")!);
                    var homeRow = fullscreen.FindControl<StackPanel>("QuickAccessDestinations")!.Children
                        .OfType<Button>().Single(button => Equals(button.Content, "Home"));
                    Click(homeRow);
                    await fullscreen.HomeTask;
                    Assert.True(home.IsVisible);
                    Click(fullscreen.FindControl<Button>("HomeSummaryButton")!);
                    await fullscreen.SummaryTask;

                    Assert.True(summary.IsVisible);
                    Assert.True(home.IsVisible);
                    Assert.False(games.IsEffectivelyEnabled);
                    Assert.Equal(1, fullscreen.SummaryOpenCount);
                    Assert.Equal(1, fullscreen.SummaryQueryCount);
                    Assert.Equal(SummaryNumber(3), fullscreen.FindControl<TextBlock>("SummaryTotalGamesText")!.Text);
                    Assert.Equal(SummaryNumber(2), fullscreen.FindControl<TextBlock>("SummaryInstalledText")!.Text);
                    Assert.Equal(SummaryNumber(1), fullscreen.FindControl<TextBlock>("SummaryFavoritesText")!.Text);
                    Assert.Equal(SummaryDuration(7200), fullscreen.FindControl<TextBlock>("SummaryImportedText")!.Text);
                    Assert.Equal(SummaryDuration(5400), fullscreen.FindControl<TextBlock>("SummaryTrackedTotalText")!.Text);
                    Assert.Equal(SummaryMonth(2026, 6), periodText.Text);
                    Assert.Equal($"Tracked playtime: {SummaryDuration(5400)}", trackedText.Text);
                    Assert.Equal("2 sessions", sessionText.Text);
                    var topNames = topGames.Children.OfType<Border>()
                        .Select(row => (AutomationProperties.GetName(row) ?? string.Empty).Split(':')[0]).ToArray();
                    Assert.Equal(["Alpha", "Bravo"], topNames);
                    Assert.Same(monthButton, fullscreen.FocusManager!.GetFocusedElement());

                    // A neighbouring month has no tracked play and the empty state explains it.
                    Click(previousButton);
                    await fullscreen.SummaryTask;
                    Assert.Equal(SummaryMonth(2026, 5), periodText.Text);
                    Assert.True(fullscreen.FindControl<TextBlock>("SummaryEmptyText")!.IsVisible);
                    Assert.Contains("0 sessions", sessionText.Text, StringComparison.Ordinal);
                    // Returning to the cached month does not re-query.
                    Click(nextButton);
                    await fullscreen.SummaryTask;
                    Assert.Equal(SummaryMonth(2026, 6), periodText.Text);
                    Assert.Equal(2, fullscreen.SummaryQueryCount);

                    // Year mode uses the same explicit timezone.
                    Click(yearButton);
                    await fullscreen.SummaryTask;
                    Assert.Equal(SummaryNumber(2026), periodText.Text);
                    Assert.True(yearButton.Classes.Contains("active"));
                    Assert.Equal($"Tracked playtime: {SummaryDuration(5400)}", trackedText.Text);
                    Assert.Equal(3, fullscreen.SummaryQueryCount);

                    // Back returns to Home and its invoking action.
                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(summary.IsVisible);
                    Assert.True(home.IsVisible);
                    Assert.Same(fullscreen.FindControl<Button>("HomeSummaryButton"),
                        fullscreen.FocusManager.GetFocusedElement());
                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(home.IsVisible);
                    Assert.Equal("Bravo", Assert.IsType<LibraryRow>(games.SelectedItem).Name);

                    // The Main Menu offers the same host-owned view and restores its own row.
                    fullscreen.HandleController(GamepadButton.Start);
                    Assert.True(fullscreen.FindControl<Border>("MainMenuOverlay")!.IsVisible);
                    Click(fullscreen.FindControl<Button>("MainMenuSummaryButton")!);
                    await fullscreen.SummaryTask;
                    Assert.True(summary.IsVisible);
                    // Default month returns to June and reuses the cached snapshot.
                    Assert.Equal(SummaryMonth(2026, 6), periodText.Text);
                    Assert.Equal(3, fullscreen.SummaryQueryCount);
                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(summary.IsVisible);
                    Assert.True(fullscreen.FindControl<Border>("MainMenuOverlay")!.IsVisible);
                    Assert.Same(fullscreen.FindControl<Button>("MainMenuSummaryButton"),
                        fullscreen.FocusManager.GetFocusedElement());

                    // A committed tracked session advances the revisions; the next open reloads.
                    await RecordSummarySessionAsync(path, bravoId, june.AddDays(15), 600, token);
                    Click(fullscreen.FindControl<Button>("MainMenuSummaryButton")!);
                    await fullscreen.SummaryTask;
                    Assert.Equal(4, fullscreen.SummaryQueryCount);
                    Assert.Equal($"Tracked playtime: {SummaryDuration(6000)}", trackedText.Text);

                    fullscreen.HandleController(GamepadButton.Back);
                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(fullscreen.FindControl<Border>("MainMenuOverlay")!.IsVisible);
                    Assert.Equal("Bravo", Assert.IsType<LibraryRow>(games.SelectedItem).Name);
                }
                finally
                {
                    fullscreen.Close();
                    await closed;
                    owner.Close();
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Summary_is_controller_navigable_from_the_main_menu_and_owns_input_over_it()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-summary-pad-");
        try
        {
            var path = Path.Combine(directory.FullName, "library.sqlite");
            using var host = new PluginHost(PluginSurface.Desktop | PluginSurface.Fullscreen);
            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                var model = new LibraryViewModel(path, host, ownsPlugins: false);
                var owner = new Window { Width = 1280, Height = 720 };
                var fullscreen = new FullscreenLibraryWindow(model, new SteamPlayRequest(new Opener()))
                {
                    SummaryTimeZone = TimeZoneInfo.Utc,
                    SummaryTimeProvider = new FixedTimeProvider(new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero)),
                };
                owner.Show();
                var closed = fullscreen.RunAsync(owner);
                try
                {
                    await fullscreen.OperationTask;
                    var menu = fullscreen.FindControl<Border>("MainMenuOverlay")!;
                    var summary = fullscreen.FindControl<Border>("SummaryOverlay")!;
                    var yearButton = fullscreen.FindControl<Button>("SummaryYearButton")!;
                    var summaryRow = fullscreen.FindControl<Button>("MainMenuSummaryButton")!;

                    fullscreen.HandleController(GamepadButton.Start);
                    Assert.True(menu.IsVisible);
                    fullscreen.HandleController(GamepadButton.Down);
                    Assert.Same(summaryRow, fullscreen.FocusManager!.GetFocusedElement());
                    fullscreen.HandleController(GamepadButton.Accept);
                    await fullscreen.SummaryTask;
                    Assert.True(summary.IsVisible);
                    Assert.True(menu.IsVisible);
                    Assert.Same(fullscreen.FindControl<Button>("SummaryMonthButton"),
                        fullscreen.FocusManager.GetFocusedElement());

                    // Menu is behind the summary but must not steal D-pad input.
                    fullscreen.HandleController(GamepadButton.Right);
                    Assert.Same(yearButton, fullscreen.FocusManager.GetFocusedElement());
                    fullscreen.HandleController(GamepadButton.Accept);
                    await fullscreen.SummaryTask;
                    Assert.True(yearButton.Classes.Contains("active"));

                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(summary.IsVisible);
                    Assert.True(menu.IsVisible);
                    Assert.Same(summaryRow, fullscreen.FocusManager.GetFocusedElement());
                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(menu.IsVisible);
                }
                finally
                {
                    fullscreen.Close();
                    await closed;
                    owner.Close();
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Summary_empty_state_and_large_fixture_stay_bounded_and_within_the_navigation_budget()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-summary-large-");
        try
        {
            var emptyPath = Path.Combine(directory.FullName, "empty.sqlite");
            await using (var emptySession = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication)))
            {
                await DispatchAsync(emptySession, async () =>
                {
                    using var host = new PluginHost(PluginSurface.Desktop | PluginSurface.Fullscreen);
                    var model = new LibraryViewModel(emptyPath, host, ownsPlugins: false);
                    var owner = new Window { Width = 1280, Height = 720 };
                    var fullscreen = new FullscreenLibraryWindow(model, new SteamPlayRequest(new Opener()))
                    {
                        SummaryTimeZone = TimeZoneInfo.Utc,
                        SummaryTimeProvider = new FixedTimeProvider(new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero)),
                    };
                    owner.Show();
                    var closed = fullscreen.RunAsync(owner);
                    try
                    {
                        await fullscreen.OperationTask;
                        fullscreen.HandleController(GamepadButton.Start);
                        Click(fullscreen.FindControl<Button>("MainMenuSummaryButton")!);
                        await fullscreen.SummaryTask;
                        Assert.True(fullscreen.FindControl<Border>("SummaryOverlay")!.IsVisible);
                        Assert.Equal(SummaryNumber(0), fullscreen.FindControl<TextBlock>("SummaryTotalGamesText")!.Text);
                        Assert.True(fullscreen.FindControl<TextBlock>("SummaryEmptyText")!.IsVisible);
                        Assert.Contains("No playtime has been tracked",
                            fullscreen.FindControl<TextBlock>("SummaryHonestyText")!.Text, StringComparison.Ordinal);
                        Assert.Empty(fullscreen.FindControl<StackPanel>("SummaryTopGames")!.Children);
                        fullscreen.HandleController(GamepadButton.Back);
                        Assert.True(fullscreen.FindControl<Border>("MainMenuOverlay")!.IsVisible);
                    }
                    finally
                    {
                        fullscreen.Close();
                        await closed;
                        owner.Close();
                    }
                }, token);
            }

            var path = Path.Combine(directory.FullName, "library.sqlite");
            var seeded = Enumerable.Range(0, 10_000)
                .Select(index => new Game(Guid.NewGuid(), $"local-{index}", $"Game {index:D5}") { IsInstalled = true })
                .ToArray();
            await SeedFullscreenGamesAsync(path, token, seeded);
            for (var index = 0; index < 8; index++)
            {
                await RecordSummarySessionAsync(path, seeded[index].Id,
                    new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc).AddHours(index), 60 + (ulong)index * 10, token);
            }

            await using var largeSession = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(largeSession, async () =>
            {
                using var host = new PluginHost(PluginSurface.Desktop | PluginSurface.Fullscreen);
                var model = new LibraryViewModel(path, host, ownsPlugins: false);
                var owner = new Window { Width = 1920, Height = 1080 };
                var fullscreen = new FullscreenLibraryWindow(model, new SteamPlayRequest(new Opener()))
                {
                    SummaryTimeZone = TimeZoneInfo.Utc,
                    SummaryTimeProvider = new FixedTimeProvider(new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero)),
                };
                owner.Show();
                var closed = fullscreen.RunAsync(owner);
                try
                {
                    await fullscreen.OperationTask;
                    Assert.Equal(0, fullscreen.SummaryQueryCount);
                    fullscreen.HandleController(GamepadButton.Start);
                    var summaryButton = fullscreen.FindControl<Button>("MainMenuSummaryButton")!;
                    var first = Stopwatch.StartNew();
                    Click(summaryButton);
                    await fullscreen.SummaryTask;
                    first.Stop();
                    Console.WriteLine($"Summary first open (ms): {first.Elapsed.TotalMilliseconds:F2}");
                    Assert.True(first.Elapsed.TotalMilliseconds < 100,
                        $"Summary first open took {first.Elapsed.TotalMilliseconds:F2} ms.");
                    Assert.True(fullscreen.FindControl<Border>("SummaryOverlay")!.IsVisible);
                    Assert.Equal(SummaryNumber(10000), fullscreen.FindControl<TextBlock>("SummaryTotalGamesText")!.Text);
                    var topGames = fullscreen.FindControl<StackPanel>("SummaryTopGames")!;
                    Assert.InRange(topGames.Children.Count, 1, LibrarySummaryLimits.MaxTopGames);
                    Assert.True(fullscreen.SummaryCacheEntryCount <= 8);

                    // Back to the menu and reopen the same cached period inside one navigation frame.
                    fullscreen.HandleController(GamepadButton.Back);
                    var warm = Stopwatch.StartNew();
                    Click(fullscreen.FindControl<Button>("MainMenuSummaryButton")!);
                    await fullscreen.SummaryTask;
                    warm.Stop();
                    Console.WriteLine($"Summary warm open (ms): {warm.Elapsed.TotalMilliseconds:F2}");
                    Assert.True(warm.Elapsed.TotalMilliseconds < 33,
                        $"Summary warm open took {warm.Elapsed.TotalMilliseconds:F2} ms.");
                    Assert.Equal(LibrarySummaryLimits.MaxTopGames, topGames.Children.Count);
                }
                finally
                {
                    fullscreen.Close();
                    await closed;
                    owner.Close();
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(ThemePackDefaults.DefaultFullscreenThemeId)]
    [InlineData(FullscreenTheme.Ps5ishId)]
    [InlineData(FullscreenTheme.CompactId)]
    public async Task News_row_is_absent_while_off_and_opens_a_bounded_feed_when_enabled(string themeId)
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-news-");
        try
        {
            var path = Path.Combine(directory.FullName, "library.sqlite");
            var steamId = Guid.NewGuid();
            await SeedFullscreenGamesAsync(path, token,
                new Game(steamId, "220", "Alpha Steam Game") { IsInstalled = true },
                new Game(Guid.NewGuid(), "local", "Zulu Local Game") { IsInstalled = true });

            var settings = new InMemoryPluginSettingsStore();
            var provider = new FakeNewsFeedProvider
            {
                Snapshot = NewsSnapshot(3, DateTimeOffset.UtcNow),
            };
            using var host = new PluginHost(PluginSurface.Desktop | PluginSurface.Fullscreen, null, settings);
            Assert.True(host.RegisterBuiltIn(new FakeNewsFeedPlugin(provider)));
            Assert.True(host.SetActiveFullscreenThemeId(themeId));

            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                var owner = new Window { Width = 1600, Height = 900 };
                var opener = new Opener();
                var fullscreen = new FullscreenLibraryWindow(
                    new LibraryViewModel(path, host, ownsPlugins: false), new SteamPlayRequest(opener));
                owner.Show();
                var closed = fullscreen.RunAsync(owner);
                try
                {
                    await fullscreen.OperationTask;
                    var games = fullscreen.FindControl<ListBox>("GameList")!;
                    var quickAccess = fullscreen.FindControl<Border>("QuickAccessOverlay")!;
                    var destinations = fullscreen.FindControl<StackPanel>("QuickAccessDestinations")!;
                    var news = fullscreen.FindControl<Border>("NewsOverlay")!;
                    var newsItems = fullscreen.FindControl<StackPanel>("NewsItems")!;

                    string[] Labels() => destinations.Children.Cast<Button>()
                        .Select(button => (string)button.Content!).ToArray();

                    Button Destination(string label) => destinations.Children.OfType<Button>()
                        .Single(button => Equals(button.Content, label));

                    // Off by default: no row, no request, and no startup/selection/search fetch.
                    Assert.Equal(0, provider.RequestCount);
                    Click(fullscreen.FindControl<Button>("QuickAccessButton")!);
                    Assert.True(quickAccess.IsVisible);
                    Assert.DoesNotContain("News", Labels());
                    Assert.Equal(0, provider.RequestCount);
                    fullscreen.HandleController(GamepadButton.Back);

                    games.SelectedIndex = 1;
                    await fullscreen.OperationTask;
                    games.SelectedIndex = 0;
                    await fullscreen.OperationTask;
                    Click(fullscreen.FindControl<Button>("SearchButton")!);
                    fullscreen.SearchTextEntry.Input!.Text = "Alpha";
                    Click(fullscreen.SearchTextEntry.ApplyKey!);
                    await fullscreen.OperationTask;
                    Click(fullscreen.FindControl<Button>("SearchButton")!);
                    Click(fullscreen.SearchTextEntry.ClearKey!);
                    Click(fullscreen.SearchTextEntry.ApplyKey!);
                    await fullscreen.OperationTask;
                    Assert.Equal(0, provider.RequestCount);

                    Click(fullscreen.FindControl<Button>("MainMenuButton")!);
                    Click(fullscreen.FindControl<Button>("MainMenuSettingsButton")!);
                    var toggle = fullscreen.FindControl<Button>("OnlineNewsToggle")!;
                    Assert.Equal("Gaming news: Off", toggle.Content);
                    Click(toggle);
                    Assert.Equal("Gaming news: On", toggle.Content);
                    Assert.Equal("true",
                        settings.Get(PluginHost.HostStatePluginId, SteamNewsFeedProvider.EnabledSettingKey));
                    Assert.Equal(0, provider.RequestCount);
                    fullscreen.HandleController(GamepadButton.Back);
                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(fullscreen.FindControl<Border>("MainMenuOverlay")!.IsVisible);

                    // The enabled provider adds one Quick Access row and fetches only on open.
                    Click(fullscreen.FindControl<Button>("QuickAccessButton")!);
                    Assert.True(quickAccess.IsVisible);
                    Assert.Contains("News", Labels());
                    var newsRow = Destination("News");
                    Assert.Equal("News. Open gaming news", AutomationProperties.GetName(newsRow));
                    Assert.Equal(0, provider.RequestCount);

                    Click(newsRow);
                    await fullscreen.NewsTask;
                    Assert.True(news.IsVisible);
                    Assert.False(quickAccess.IsVisible);
                    Assert.Equal(1, provider.RequestCount);
                    Assert.Equal(3, newsItems.Children.Count);
                    var first = Assert.IsType<Button>(newsItems.Children[0]);
                    var firstText = string.Join(" ", first.GetLogicalDescendants().OfType<TextBlock>()
                        .Select(text => text.Text));
                    Assert.Contains("Test story 3", firstText);
                    Assert.Contains("2 hours ago", firstText);
                    Assert.Contains("Test Source", firstText);
                    Assert.DoesNotContain("<", firstText);
                    Assert.Contains("updated", fullscreen.FindControl<TextBlock>("NewsFeedText")!.Text);
                    Assert.Same(first, fullscreen.FocusManager!.GetFocusedElement());

                    // D-pad moves, A/Enter hands the validated HTTPS link to the browser.
                    fullscreen.HandleController(GamepadButton.Down);
                    var second = Assert.IsType<Button>(newsItems.Children[1]);
                    Assert.Same(second, fullscreen.FocusManager.GetFocusedElement());
                    fullscreen.HandleController(GamepadButton.Up);
                    Assert.Same(first, fullscreen.FocusManager.GetFocusedElement());
                    fullscreen.HandleController(GamepadButton.Accept);
                    PumpUntil(() => opener.Requests.Count > 0, token);
                    var open = Assert.Single(opener.Requests);
                    Assert.Contains("https://example.com/news/3", open.Arguments);

                    // Refresh is the only other fetch and keeps the focused story.
                    provider.Snapshot = NewsSnapshot(2, DateTimeOffset.UtcNow, titlePrefix: "Refreshed");
                    Click(fullscreen.FindControl<Button>("NewsRefreshButton")!);
                    await fullscreen.NewsTask;
                    Assert.Equal(2, provider.RequestCount);
                    Assert.Equal(2, newsItems.Children.Count);
                    Assert.Contains("Refreshed 2",
                        string.Join(" ", newsItems.Children[0].GetLogicalDescendants().OfType<TextBlock>()
                            .Select(text => text.Text)));
                    Assert.False(fullscreen.FindControl<TextBlock>("NewsEmptyText")!.IsVisible);

                    // Back returns to the invoking Quick Access row, then to the library.
                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(news.IsVisible);
                    Assert.True(quickAccess.IsVisible);
                    Assert.Same(Destination("News"), fullscreen.FocusManager.GetFocusedElement());
                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(quickAccess.IsVisible);
                    Assert.Same(games, fullscreen.FocusManager.GetFocusedElement());
                    Assert.Equal(steamId, Assert.IsType<LibraryRow>(games.SelectedItem).Id);
                    Assert.Equal(2, provider.RequestCount);

                    // Turning the opt-in back off removes the row again.
                    Click(fullscreen.FindControl<Button>("MainMenuButton")!);
                    Click(fullscreen.FindControl<Button>("MainMenuSettingsButton")!);
                    Click(fullscreen.FindControl<Button>("OnlineNewsToggle")!);
                    Assert.Equal("Gaming news: Off", fullscreen.FindControl<Button>("OnlineNewsToggle")!.Content);
                    fullscreen.HandleController(GamepadButton.Back);
                    fullscreen.HandleController(GamepadButton.Back);
                    Click(fullscreen.FindControl<Button>("QuickAccessButton")!);
                    Assert.DoesNotContain("News", Labels());
                    fullscreen.HandleController(GamepadButton.Back);
                }
                finally
                {
                    fullscreen.Close();
                    await closed;
                    owner.Close();
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task News_shows_honest_offline_empty_and_stale_states_with_controller_navigation()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-news-states-");
        try
        {
            var path = Path.Combine(directory.FullName, "library.sqlite");
            await SeedFullscreenGamesAsync(path, token,
                new Game(Guid.NewGuid(), "local", "Alpha Local Game") { IsInstalled = true });

            var settings = new InMemoryPluginSettingsStore();
            settings.Set(PluginHost.HostStatePluginId, SteamNewsFeedProvider.EnabledSettingKey, "true");
            var provider = new FakeNewsFeedProvider
            {
                Snapshot = NewsFeedSnapshot.Unavailable(
                    "test.news", "Test News", DateTimeOffset.UtcNow, "News is offline or unavailable."),
            };
            using var host = new PluginHost(PluginSurface.Desktop | PluginSurface.Fullscreen, null, settings);
            Assert.True(host.RegisterBuiltIn(new FakeNewsFeedPlugin(provider)));
            Assert.True(host.SetActiveFullscreenThemeId(FullscreenTheme.Ps5ishId));

            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                var owner = new Window { Width = 1600, Height = 900 };
                var fullscreen = new FullscreenLibraryWindow(
                    new LibraryViewModel(path, host, ownsPlugins: false), new SteamPlayRequest(new Opener()));
                owner.Show();
                var closed = fullscreen.RunAsync(owner);
                try
                {
                    await fullscreen.OperationTask;
                    Click(fullscreen.FindControl<Button>("QuickAccessButton")!);
                    var destinations = fullscreen.FindControl<StackPanel>("QuickAccessDestinations")!;
                    var newsRow = destinations.Children.OfType<Button>()
                        .Single(button => Equals(button.Content, "News"));
                    Click(newsRow);
                    await fullscreen.NewsTask;

                    var news = fullscreen.FindControl<Border>("NewsOverlay")!;
                    var empty = fullscreen.FindControl<TextBlock>("NewsEmptyText")!;
                    var status = fullscreen.FindControl<TextBlock>("NewsStatusText")!;
                    var refresh = fullscreen.FindControl<Button>("NewsRefreshButton")!;
                    var close = fullscreen.FindControl<Button>("CloseNewsButton")!;
                    Assert.True(news.IsVisible);
                    Assert.True(empty.IsVisible);
                    Assert.Contains("offline", status.Text, StringComparison.OrdinalIgnoreCase);
                    Assert.Contains("offline", empty.Text, StringComparison.OrdinalIgnoreCase);
                    Assert.Empty(fullscreen.FindControl<StackPanel>("NewsItems")!.Children);
                    Assert.Same(close, fullscreen.FocusManager!.GetFocusedElement());

                    // Empty success is distinct from an offline failure.
                    provider.Snapshot = new NewsFeedSnapshot(
                        "test.news", "Test News", [], DateTimeOffset.UtcNow, NewsFeedState.Empty, Stale: false);
                    fullscreen.HandleController(GamepadButton.Up);
                    Assert.Same(refresh, fullscreen.FocusManager.GetFocusedElement());
                    fullscreen.HandleController(GamepadButton.Accept);
                    await fullscreen.NewsTask;
                    Assert.Equal(2, provider.RequestCount);
                    Assert.Empty(fullscreen.FindControl<StackPanel>("NewsItems")!.Children);
                    Assert.Contains("No news items", empty.Text);
                    Assert.Equal(string.Empty, status.Text);

                    // Stale last-known items carry an honest Offline label and their age.
                    provider.Snapshot = NewsSnapshot(2, DateTimeOffset.UtcNow.AddMinutes(-45), stale: true);
                    fullscreen.HandleController(GamepadButton.Up);
                    fullscreen.HandleController(GamepadButton.Accept);
                    await fullscreen.NewsTask;
                    Assert.Equal(3, provider.RequestCount);
                    var items = fullscreen.FindControl<StackPanel>("NewsItems")!;
                    Assert.Equal(2, items.Children.Count);
                    Assert.False(empty.IsVisible);
                    Assert.Contains("Offline", status.Text);
                    Assert.Contains("last known update", fullscreen.FindControl<TextBlock>("NewsFeedText")!.Text);
                    var row = Assert.IsType<Button>(items.Children[0]);
                    Assert.Same(row, fullscreen.FocusManager.GetFocusedElement());
                    fullscreen.HandleController(GamepadButton.Down);
                    Assert.Same(items.Children[1], fullscreen.FocusManager.GetFocusedElement());
                    fullscreen.HandleController(GamepadButton.Down);
                    Assert.Same(refresh, fullscreen.FocusManager.GetFocusedElement());
                    fullscreen.HandleController(GamepadButton.Right);
                    Assert.Same(close, fullscreen.FocusManager.GetFocusedElement());

                    fullscreen.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, "");
                    Assert.False(news.IsVisible);
                    Assert.True(fullscreen.FindControl<Border>("QuickAccessOverlay")!.IsVisible);
                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.Equal(3, provider.RequestCount);
                }
                finally
                {
                    fullscreen.Close();
                    await closed;
                    owner.Close();
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task News_close_while_loading_discards_the_late_result_and_restores_focus()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-news-race-");
        try
        {
            var path = Path.Combine(directory.FullName, "library.sqlite");
            await SeedFullscreenGamesAsync(path, token,
                new Game(Guid.NewGuid(), "local", "Alpha Local Game") { IsInstalled = true });

            var settings = new InMemoryPluginSettingsStore();
            settings.Set(PluginHost.HostStatePluginId, SteamNewsFeedProvider.EnabledSettingKey, "true");
            var provider = new ControlledNewsFeedProvider
            {
                Result = NewsSnapshot(2, DateTimeOffset.UtcNow),
            };
            using var host = new PluginHost(PluginSurface.Desktop | PluginSurface.Fullscreen, null, settings);
            Assert.True(host.RegisterBuiltIn(new FakeNewsFeedPlugin(provider)));

            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                var owner = new Window { Width = 1600, Height = 900 };
                var fullscreen = new FullscreenLibraryWindow(
                    new LibraryViewModel(path, host, ownsPlugins: false), new SteamPlayRequest(new Opener()));
                owner.Show();
                var closed = fullscreen.RunAsync(owner);
                try
                {
                    await fullscreen.OperationTask;
                    Click(fullscreen.FindControl<Button>("QuickAccessButton")!);
                    var newsRow = fullscreen.FindControl<StackPanel>("QuickAccessDestinations")!.Children
                        .OfType<Button>().Single(button => Equals(button.Content, "News"));
                    Click(newsRow);
                    var news = fullscreen.FindControl<Border>("NewsOverlay")!;
                    var empty = fullscreen.FindControl<TextBlock>("NewsEmptyText")!;
                    var status = fullscreen.FindControl<TextBlock>("NewsStatusText")!;
                    var feed = fullscreen.FindControl<TextBlock>("NewsFeedText")!;
                    Assert.True(news.IsVisible);
                    await provider.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
                    Assert.Equal(1, provider.RequestCount);

                    // Back while the shared fetch is still pending returns to the invoking row.
                    fullscreen.HandleController(GamepadButton.Back);
                    Assert.False(news.IsVisible);
                    Assert.True(fullscreen.FindControl<Border>("QuickAccessOverlay")!.IsVisible);
                    var restoredRow = fullscreen.FindControl<StackPanel>("QuickAccessDestinations")!.Children
                        .OfType<Button>().Single(button => Equals(button.Content, "News"));
                    Assert.Same(restoredRow, fullscreen.FocusManager!.GetFocusedElement());
                    Assert.Empty(fullscreen.FindControl<StackPanel>("NewsItems")!.Children);
                    Assert.Equal(string.Empty, status.Text);
                    Assert.Equal(string.Empty, feed.Text);
                    Assert.False(empty.IsVisible);

                    // The late result is discarded instead of repopulating a closed view.
                    provider.Complete();
                    await fullscreen.NewsTask;
                    Assert.False(news.IsVisible);
                    Assert.Empty(fullscreen.FindControl<StackPanel>("NewsItems")!.Children);
                    Assert.Equal(string.Empty, status.Text);
                    Assert.Equal(string.Empty, feed.Text);
                    Assert.Equal(1, provider.RequestCount);
                    fullscreen.HandleController(GamepadButton.Back);
                }
                finally
                {
                    fullscreen.Close();
                    await closed;
                    owner.Close();
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private sealed class ControlledNewsFeedProvider : INewsFeedProvider
    {
        private readonly TaskCompletionSource<NewsFeedSnapshot> completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int requestCount;

        public int RequestCount => Volatile.Read(ref requestCount);

        public TaskCompletionSource Entered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public NewsFeedSnapshot Result { get; set; } = NewsFeedSnapshot.Unavailable(
            "test.news", "Test News", DateTimeOffset.UtcNow, "News is offline or unavailable.");

        public string ProviderId => SteamNewsFeedProvider.ProviderIdentifier;

        public string DisplayName => "Test News";

        public async Task<NewsFeedSnapshot> GetNewsAsync(
            NewsFeedRequest request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref requestCount);
            Entered.TrySetResult();
            return await completion.Task;
        }

        public void Complete() => completion.TrySetResult(Result);
    }

    [Fact]
    public async Task News_row_is_absent_when_the_setting_is_on_but_no_provider_is_registered()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-news-no-provider-");
        try
        {
            var path = Path.Combine(directory.FullName, "library.sqlite");
            await SeedFullscreenGamesAsync(path, token,
                new Game(Guid.NewGuid(), "local", "Alpha Local Game") { IsInstalled = true });

            var settings = new InMemoryPluginSettingsStore();
            settings.Set(PluginHost.HostStatePluginId, SteamNewsFeedProvider.EnabledSettingKey, "true");
            using var host = new PluginHost(PluginSurface.Desktop | PluginSurface.Fullscreen, null, settings);

            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                var owner = new Window { Width = 1600, Height = 900 };
                var fullscreen = new FullscreenLibraryWindow(
                    new LibraryViewModel(path, host, ownsPlugins: false), new SteamPlayRequest(new Opener()));
                owner.Show();
                var closed = fullscreen.RunAsync(owner);
                try
                {
                    await fullscreen.OperationTask;
                    Click(fullscreen.FindControl<Button>("QuickAccessButton")!);
                    var labels = fullscreen.FindControl<StackPanel>("QuickAccessDestinations")!.Children
                        .OfType<Button>().Select(button => (string)button.Content!).ToArray();
                    Assert.DoesNotContain("News", labels);
                    Assert.False(fullscreen.FindControl<Border>("NewsOverlay")!.IsVisible);
                }
                finally
                {
                    fullscreen.Close();
                    await closed;
                    owner.Close();
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task News_render_caps_rows_and_never_opens_a_non_https_link()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("playnite-news-bounds-");
        try
        {
            var path = Path.Combine(directory.FullName, "library.sqlite");
            await SeedFullscreenGamesAsync(path, token,
                new Game(Guid.NewGuid(), "local", "Alpha Local Game") { IsInstalled = true });

            var settings = new InMemoryPluginSettingsStore();
            settings.Set(PluginHost.HostStatePluginId, SteamNewsFeedProvider.EnabledSettingKey, "true");
            var now = DateTimeOffset.UtcNow;
            var items = Enumerable.Range(1, 25)
                .Select(index => new NewsFeedItem(
                    $"n{index}",
                    $"Story {index}",
                    "Test Source",
                    now.AddMinutes(-index),
                    $"Summary {index}",
                    index == 1 ? null : index == 2 ? "http://example.com/insecure" : $"https://example.com/{index}"))
                .ToArray();
            var provider = new FakeNewsFeedProvider
            {
                Snapshot = new NewsFeedSnapshot(
                    "test.news", "Test News", items, now, NewsFeedState.Available, Stale: false),
            };
            using var host = new PluginHost(PluginSurface.Desktop | PluginSurface.Fullscreen, null, settings);
            Assert.True(host.RegisterBuiltIn(new FakeNewsFeedPlugin(provider)));

            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                var owner = new Window { Width = 1600, Height = 900 };
                var opener = new Opener(exitCode: 1);
                var fullscreen = new FullscreenLibraryWindow(
                    new LibraryViewModel(path, host, ownsPlugins: false), new SteamPlayRequest(opener));
                owner.Show();
                var closed = fullscreen.RunAsync(owner);
                try
                {
                    await fullscreen.OperationTask;
                    Click(fullscreen.FindControl<Button>("QuickAccessButton")!);
                    Click(fullscreen.FindControl<StackPanel>("QuickAccessDestinations")!.Children
                        .OfType<Button>().Single(button => Equals(button.Content, "News")));
                    await fullscreen.NewsTask;

                    var rows = fullscreen.FindControl<StackPanel>("NewsItems")!.Children
                        .OfType<Button>().ToArray();
                    Assert.Equal(NewsFeedLimits.MaxItems, rows.Length);
                    Assert.DoesNotContain(rows, row => Equals(row.Tag, "n1"));
                    var http = rows.Single(row => Equals(row.Tag, "n2"));
                    var status = fullscreen.FindControl<TextBlock>("NewsStatusText")!;
                    Click(http);
                    PumpUntil(() => status.Text?.Contains("not permitted", StringComparison.OrdinalIgnoreCase) == true,
                        token);
                    Assert.Empty(opener.Requests);

                    provider.Snapshot = new NewsFeedSnapshot(
                        "test.news", "Test News",
                        [new NewsFeedItem("safe", "Safe story", "Test Source", now, "Summary",
                            "https://example.com/safe")],
                        now, NewsFeedState.Available, Stale: false);
                    Click(fullscreen.FindControl<Button>("NewsRefreshButton")!);
                    await fullscreen.NewsTask;
                    Click(Assert.Single(fullscreen.FindControl<StackPanel>("NewsItems")!.Children
                        .OfType<Button>()));
                    PumpUntil(() => opener.Requests.Count == 1, token);
                    Assert.EndsWith("/safe", Assert.Single(opener.Requests).Arguments[^1]);
                    PumpUntil(() => status.Text?.Contains("did not accept", StringComparison.OrdinalIgnoreCase) == true,
                        token);
                }
                finally
                {
                    fullscreen.Close();
                    await closed;
                    owner.Close();
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static NewsFeedSnapshot NewsSnapshot(
        int count, DateTimeOffset observedAt, bool stale = false, string titlePrefix = "Test story")
    {
        var items = Enumerable.Range(1, count)
            .Select(index => new NewsFeedItem(
                $"news-{index}",
                $"{titlePrefix} {index}",
                "Test Source",
                observedAt.AddHours(-2),
                $"Summary for <b>story</b> {index}<script>alert(1)</script>",
                $"https://example.com/news/{index}"))
            .Reverse()
            .ToArray();
        return new NewsFeedSnapshot(
            "test.news",
            "Test News",
            items,
            observedAt,
            NewsFeedState.Available,
            stale);
    }

    private sealed class FakeNewsFeedProvider : INewsFeedProvider
    {
        private int requestCount;

        public int RequestCount => Volatile.Read(ref requestCount);

        public NewsFeedSnapshot Snapshot { get; set; } = NewsFeedSnapshot.Unavailable(
            "test.news", "Test News", DateTimeOffset.UtcNow, "News is offline or unavailable.");

        public string ProviderId => SteamNewsFeedProvider.ProviderIdentifier;

        public string DisplayName => "Test News";

        public Task<NewsFeedSnapshot> GetNewsAsync(
            NewsFeedRequest request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref requestCount);
            return Task.FromResult(Snapshot);
        }
    }

    private sealed class FakeNewsFeedPlugin(INewsFeedProvider provider) : IPlaynitePlugin
    {
        public PluginDescriptor Descriptor { get; } = new(
            "test.news", Guid.Empty, "Test News", new Version(1, 0),
            PluginLoadKind.BuiltIn, PluginSurface.Fullscreen, PluginCapabilityKind.NewsFeeds,
            new PluginEntryPoints());

        public PluginRegistration Setup(PluginContext context) => new()
        {
            NewsFeedProviders = [provider],
        };
    }

    private static async Task RecordSummarySessionAsync(
        string path, Guid gameId, DateTime startedUtc, ulong seconds, CancellationToken token)
    {
        var database = await LibraryDatabase.OpenAsync(path, token);
        await database.WriteAsync(
            session => session.SessionHistory.RecordAsync(
                new TrackedSessionHistory(
                    Guid.NewGuid(), gameId, startedUtc, startedUtc.AddSeconds(seconds), seconds,
                    TrackedSessionTerminalState.Completed, TrackedSessionHistory.LocalProcessSource),
                startedUtc.AddSeconds(seconds)),
            token);
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private static string SummaryNumber(int value) => value.ToString(CultureInfo.CurrentCulture);

    private static string SummaryMonth(int year, int month) =>
        new DateTime(year, month, 1).ToString("MMMM yyyy", CultureInfo.CurrentCulture);

    private static string SummaryDuration(ulong seconds)
    {
        if (seconds < 60)
        {
            return SummaryPlural(seconds, "second");
        }

        var minutes = seconds / 60;
        if (minutes < 60)
        {
            return SummaryPlural(minutes, "minute");
        }

        var hours = minutes / 60;
        return minutes % 60 == 0
            ? SummaryPlural(hours, "hour")
            : $"{SummaryPlural(hours, "hour")} {SummaryPlural(minutes % 60, "minute")}";
    }

    private static string SummaryPlural(ulong value, string unit) =>
        $"{value.ToString(CultureInfo.CurrentCulture)} {unit}{(value == 1 ? string.Empty : "s")}";

    private static async Task InFullscreenWithHeroAsync(
        PluginHost host, Func<FullscreenLibraryWindow, Task> action, CancellationToken token)
    {
        var directory = Directory.CreateTempSubdirectory("playnite-hero-stats-");
        try
        {
            var path = Path.Combine(directory.FullName, "library.sqlite");
            await SeedFullscreenGamesAsync(path, token,
                new Game(Guid.NewGuid(), "alpha", "Alpha") { IsInstalled = true },
                new Game(Guid.NewGuid(), "bravo", "Bravo") { IsInstalled = true });
            await using var session = HeadlessUnitTestSession.StartNew(typeof(HeadlessScreenApplication));
            await DispatchAsync(session, async () =>
            {
                var owner = new Window { Width = 1280, Height = 720 };
                var notifications = new NotificationsApi(new FullscreenNotificationHost(osHost: null));
                var fullscreen = new FullscreenLibraryWindow(
                    new LibraryViewModel(path, host, ownsPlugins: false), new SteamPlayRequest(new Opener()),
                    notifications: notifications);
                owner.Show();
                var closed = fullscreen.RunAsync(owner);
                try
                {
                    await fullscreen.OperationTask;
                    await action(fullscreen);
                }
                finally
                {
                    fullscreen.Close();
                    await closed;
                    owner.Close();
                }
            }, token);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static async Task SeedFullscreenGamesAsync(string path, CancellationToken token, params Game[] games)
    {
        var database = await LibraryDatabase.OpenAsync(path, token);
        await database.WriteAsync(async session =>
        {
            foreach (var game in games)
            {
                await session.Games.AddAsync(new StoredGame(game));
            }

            return true;
        }, token);
    }

    private static Task DispatchAsync(HeadlessUnitTestSession session, Func<Task> action, CancellationToken token) =>
        session.Dispatch(async () =>
        {
            await action();
            return true;
        }, token);

    private static Button FilterChoice(FullscreenLibraryWindow fullscreen, string panel, string label) =>
        Assert.Single(fullscreen.FindControl<StackPanel>(panel)!.Children.OfType<Button>(), button => Equals(button.Content, label));

    private static Button ThemeChoice(FullscreenLibraryWindow fullscreen, string id) =>
        Assert.Single(fullscreen.FindControl<StackPanel>("SettingsThemeChoices")!.Children.OfType<Button>(),
            button => Equals(button.Tag, id));

    private static async Task ChooseQuickFilterAsync(FullscreenLibraryWindow fullscreen, LibraryFilterMode mode)
    {
        Click(fullscreen.FindControl<Button>("FilterButton")!);
        Click(FilterChoice(fullscreen, "QuickFilterChoices", mode.ToString()));
        await fullscreen.OperationTask;
        fullscreen.HandleController(GamepadButton.Back);
    }

    private static string RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Playnite.slnx")))
            {
                return directory.FullName;
            }
        }
        throw new InvalidOperationException("Cannot locate Playnite.slnx.");
    }

    private static async Task WaitForArtworkAsync(Image image, CancellationToken token)
    {
        if (image.Source is not null)
        {
            return;
        }

        var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Observe(object? sender, AvaloniaPropertyChangedEventArgs args)
        {
            if (args.Property == Image.SourceProperty && image.Source is not null)
            {
                loaded.TrySetResult();
            }
        }

        image.PropertyChanged += Observe;
        try
        {
            await loaded.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
        }
        finally
        {
            image.PropertyChanged -= Observe;
        }
    }

    private static void PumpUntil(Func<bool> condition, CancellationToken token)
    {
        for (var attempt = 0; attempt < 300; attempt++)
        {
            token.ThrowIfCancellationRequested();
            Dispatcher.UIThread.RunJobs();
            if (condition())
            {
                return;
            }

            Thread.Sleep(10);
        }

        Assert.True(condition(), "Timed out waiting for the fullscreen UI to settle.");
    }

    private static async Task OpenGameDetailsAsync(FullscreenLibraryWindow fullscreen)
    {
        Click(fullscreen.FindControl<Button>("DetailsButton")!);
        await fullscreen.OperationTask;
    }

    private static Button[] Captures(FullscreenLibraryWindow fullscreen) =>
        fullscreen.FindControl<WrapPanel>("CaptureCards")!.Children.OfType<Button>().ToArray();

    private static string[] PatchNotes(FullscreenLibraryWindow fullscreen) =>
        fullscreen.FindControl<StackPanel>("PatchNotesItems")!.Children
            .OfType<StackPanel>()
            .Select(row => string.Join(" ", row.GetLogicalDescendants().OfType<TextBlock>()
                .Select(text => text.Text)))
            .ToArray();

    private static void Click(Button button)
    {
        Assert.True(button.IsEnabled);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    private sealed class RemoveGamePlugin(LibraryDatabase database) : IPlaynitePlugin, ICommandCapability
    {
        public PluginDescriptor Descriptor { get; } = new("smoke.remove-game", Guid.Empty, "Remove game", new Version(1, 0),
            PluginLoadKind.BuiltIn, PluginSurface.Fullscreen, PluginCapabilityKind.Commands, new PluginEntryPoints());

        public IReadOnlyList<PluginCommandDescriptor> Commands =>
            [new("smoke.remove", Descriptor.Id, "Remove game", PluginCommandPlacement.GameContext)];

        public PluginRegistration Setup(PluginContext context) => new() { CommandProviders = [this] };

        public async Task<PluginCommandResult> ExecuteAsync(
            string commandId, PluginCommandContext context, CancellationToken cancellationToken)
        {
            var removed = await database.WriteAsync(session => session.Games.DeleteAsync(context.GameId!.Value), cancellationToken);
            return new PluginCommandResult(removed, "Game removed.", RefreshLibrary: removed);
        }
    }

    private sealed class RefreshDetailsPlugin : IPlaynitePlugin, ICommandCapability
    {
        public PluginDescriptor Descriptor { get; } = new("smoke.refresh-details", Guid.Empty, "Refresh details",
            new Version(1, 0), PluginLoadKind.BuiltIn, PluginSurface.Fullscreen,
            PluginCapabilityKind.Commands, new PluginEntryPoints());

        public IReadOnlyList<PluginCommandDescriptor> Commands =>
            [new("smoke.refresh-details.run", Descriptor.Id, "Refresh details", PluginCommandPlacement.GameContext)];

        public PluginRegistration Setup(PluginContext context) => new() { CommandProviders = [this] };

        public Task<PluginCommandResult> ExecuteAsync(
            string commandId, PluginCommandContext context, CancellationToken cancellationToken) =>
            Task.FromResult(new PluginCommandResult(true, "Refreshed details.", RefreshLibrary: true));
    }

    private sealed class HeroStatsPlugin(
        string id, Func<PluginGameSnapshot, CancellationToken, Task<PluginUiSectionField[]>> resolve,
        PluginSurface surface = PluginSurface.Fullscreen) : IPlaynitePlugin, IUiSlotCapability
    {
        public PluginDescriptor Descriptor { get; } = new(id, Guid.NewGuid(), id, new Version(1, 0),
            PluginLoadKind.BuiltIn, surface, PluginCapabilityKind.UiSlots, new PluginEntryPoints());

        public IReadOnlyList<string> SubscribedSlots { get; } = [PluginUiSlots.FullscreenHeroStats, PluginUiSlots.DetailsSection];

        public PluginRegistration Setup(PluginContext context) => new() { UiSlotProviders = [this] };

        public async Task<PluginUiSlotContribution?> ResolveSlotAsync(
            string slotId, PluginGameSnapshot game, CancellationToken cancellationToken)
        {
            var fields = await resolve(game, cancellationToken);
            return new PluginUiSlotContribution(Descriptor.Id, slotId,
                Sections: [new PluginUiSection("achievements", "Achievements", Fields: fields)]);
        }
    }

    private sealed class FailingSteamSync : ILibrarySteamSync
    {
        public int Calls { get; private set; }

        public Task<SteamSyncResult> SyncAsync(string databasePath, CancellationToken cancellationToken) =>
            throw new IOException($"Sync attempt {++Calls}");
    }

    private sealed class Opener(int exitCode = 0) : ISteamUriOpener
    {
        public List<LaunchRequest> Requests { get; } = [];

        public Task<int> OpenAsync(LaunchRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(exitCode);
        }
    }

    private sealed class CountingHandler : HttpMessageHandler
    {
        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            return Task.FromResult(new HttpResponseMessage());
        }
    }

    private sealed class SteamNewsHandler : HttpMessageHandler
    {
        private int requestCount;

        public int RequestCount => Volatile.Read(ref requestCount);

        public bool Fail { get; set; }

        public string TitlePrefix { get; set; } = "Steam";

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref requestCount);
            if (Fail)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(BuildFeed(TitlePrefix)),
            });
        }

        private static string BuildFeed(string prefix)
        {
            var now = DateTimeOffset.UtcNow;
            var items = new JsonArray();
            for (var index = 0; index < 4; index++)
            {
                items.Add(new JsonObject
                {
                    ["gid"] = $"gid-{index}",
                    ["title"] = $"{prefix} patch {index + 1}",
                    ["url"] = $"https://store.steampowered.com/news/app/220/view/{index}",
                    ["contents"] = index == 0
                        ? "<p>Fixed a crash.</p><script>alert(1)</script>"
                        : $"<p>Notes for patch {index + 1}.</p>",
                    ["date"] = now.AddHours(-index).ToUnixTimeSeconds(),
                });
            }

            return new JsonObject
            {
                ["appnews"] = new JsonObject
                {
                    ["appid"] = 220,
                    ["newsitems"] = items,
                },
            }.ToJsonString();
        }
    }

    private sealed class SteamPlayerCountHandler : HttpMessageHandler
    {
        private int requestCount;

        public int RequestCount => Volatile.Read(ref requestCount);

        public Uri? LastUri { get; private set; }

        public bool Fail { get; set; }

        public int PlayerCount { get; set; } = 1234;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref requestCount);
            LastUri = request.RequestUri;
            if (Fail)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(new JsonObject
                {
                    ["response"] = new JsonObject
                    {
                        ["result"] = 1,
                        ["player_count"] = PlayerCount,
                    },
                }.ToJsonString()),
            });
        }
    }

    private sealed class BrokenCaptureProvider : IPlaynitePlugin, ICaptureProvider
    {
        public PluginDescriptor Descriptor { get; } = new(
            "smoke.broken-captures", Guid.Empty, "Broken captures", new Version(1, 0),
            PluginLoadKind.BuiltIn, PluginSurface.Fullscreen, PluginCapabilityKind.CaptureProviders,
            new PluginEntryPoints());

        public string ProviderId => Descriptor.Id;

        public string DisplayName => "Broken captures";

        public Task<bool> HasCapturesAsync(Guid gameId, CancellationToken cancellationToken) =>
            Task.FromResult(true);

        public Task<CapturePage> GetCapturesAsync(
            CapturePageRequest request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("broken capture provider");

        public PluginRegistration Setup(PluginContext context) =>
            new() { CaptureProviders = [this] };
    }

    private sealed class BrokenAchievementProvider : IPlaynitePlugin, IAchievementProvider
    {
        public PluginDescriptor Descriptor { get; } = new(
            "smoke.broken-achievements", Guid.Empty, "Broken achievements", new Version(1, 0),
            PluginLoadKind.BuiltIn, PluginSurface.Fullscreen, PluginCapabilityKind.Achievements,
            new PluginEntryPoints());

        public string ProviderId => Descriptor.Id;

        public string DisplayName => "Broken achievements";

        public Task<bool> HasAchievementsAsync(Guid gameId, CancellationToken cancellationToken) =>
            Task.FromResult(true);

        public Task<AchievementPage> GetAchievementsAsync(
            AchievementPageRequest request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("broken achievement provider");

        public PluginRegistration Setup(PluginContext context) =>
            new() { AchievementProviders = [this] };
    }

    private sealed class ProtonDbHandler : HttpMessageHandler
    {
        public int RequestCount { get; private set; }
        public bool RefreshCancelled { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("https://www.protondb.com/api/v1/reports/summaries/220.json", request.RequestUri?.AbsoluteUri);
            RequestCount++;
            if (RequestCount == 3)
            {
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }
                finally
                {
                    RefreshCancelled = cancellationToken.IsCancellationRequested;
                }
            }

            var body = RequestCount == 1
                ? """{"tier":"gold","confidence":"strong","total":12}"""
                : """{"tier":"platinum","confidence":"strong","total":13}""";
            return new HttpResponseMessage { Content = new StringContent(body) };
        }
    }

    private sealed class CapturingActionSessionRig(ProcessIdentity identity) : IProcessLauncher, IProcessObserver
    {
        private int snapshotStep;

        public List<LaunchRequest> Launched { get; } = [];

        public Task<IGameProcess> StartAsync(LaunchRequest request, CancellationToken cancellationToken)
        {
            Launched.Add(request);
            Interlocked.Exchange(ref snapshotStep, 0);
            return Task.FromResult<IGameProcess>(new FakeGameProcess(identity, DateTimeOffset.UtcNow));
        }

        public Task<bool> IsRunningAsync(IGameProcess process, CancellationToken cancellationToken) => Task.FromResult(false);

        public Task StopAsync(IGameProcess process, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(
            IGameProcess process, IReadOnlyCollection<ProcessIdentity> trackedProcesses, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public Task<ProcessSnapshot> SnapshotAsync(CancellationToken cancellationToken)
        {
            var step = Interlocked.Increment(ref snapshotStep);
            return Task.FromResult(step == 1
                ? new ProcessSnapshot([new ProcessEntry(identity, 1, true)], IsComplete: true)
                : new ProcessSnapshot([], IsComplete: true));
        }

        private sealed class FakeGameProcess(ProcessIdentity identity, DateTimeOffset startedAt) : IGameProcess
        {
            public ProcessIdentity Identity { get; } = identity;
            public DateTimeOffset StartedAt { get; } = startedAt;
        }
    }

    private sealed class StatusSessionRig(ProcessIdentity identity) : IProcessLauncher, IProcessObserver
    {
        private int processPresent = 1;
        private TaskCompletionSource stopGate = CompletedGate();
        private TaskCompletionSource? startGate;

        public GateSessionDelay Delay { get; } = new();

        public int StopCalls;

        public bool IsProcessPresent
        {
            get => Volatile.Read(ref processPresent) != 0;
            set => Volatile.Write(ref processPresent, value ? 1 : 0);
        }

        public async Task<IGameProcess> StartAsync(LaunchRequest request, CancellationToken cancellationToken)
        {
            if (startGate is { } gate)
            {
                await gate.Task.WaitAsync(cancellationToken);
            }

            return new FakeGameProcess(identity, DateTimeOffset.UtcNow);
        }

        public void HoldStart() =>
            startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        public void ReleaseStart()
        {
            startGate?.TrySetResult();
            startGate = null;
        }

        public Task<bool> IsRunningAsync(IGameProcess process, CancellationToken cancellationToken) =>
            Task.FromResult(IsProcessPresent);

        public void HoldStop() =>
            stopGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        public void ReleaseStop() => stopGate.TrySetResult();

        public Task StopAsync(IGameProcess process, CancellationToken cancellationToken) =>
            StopAsync(process, [], cancellationToken);

        public Task StopAsync(
            IGameProcess process, IReadOnlyCollection<ProcessIdentity> trackedProcesses, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref StopCalls);
            return stopGate.Task.WaitAsync(cancellationToken);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public Task<ProcessSnapshot> SnapshotAsync(CancellationToken cancellationToken) =>
            Task.FromResult(IsProcessPresent
                ? new ProcessSnapshot([new ProcessEntry(identity, 1, true)], IsComplete: true)
                : new ProcessSnapshot([], IsComplete: true));

        private static TaskCompletionSource CompletedGate()
        {
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            gate.SetResult();
            return gate;
        }

        private sealed class FakeGameProcess(ProcessIdentity identity, DateTimeOffset startedAt) : IGameProcess
        {
            public ProcessIdentity Identity { get; } = identity;
            public DateTimeOffset StartedAt { get; } = startedAt;
        }
    }

    private sealed class GateSessionDelay : ISessionDelay
    {
        private readonly object gate = new();
        private TaskCompletionSource? entered;
        private TaskCompletionSource? release;

        public Task DelayAsync(TimeSpan duration, CancellationToken cancellationToken)
        {
            TaskCompletionSource currentRelease;
            lock (gate)
            {
                currentRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                release = currentRelease;
                entered?.TrySetResult();
            }

            return currentRelease.Task.WaitAsync(cancellationToken);
        }

        public async Task WaitForEnterAsync(CancellationToken cancellationToken)
        {
            TaskCompletionSource waiter;
            lock (gate)
            {
                if (release is not null)
                {
                    return;
                }

                entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                waiter = entered;
            }

            await waiter.Task.WaitAsync(cancellationToken);
        }

        public void ReleaseOnce()
        {
            lock (gate)
            {
                var current = release;
                release = null;
                entered = null;
                current?.TrySetResult();
            }
        }
    }

    private sealed class NoopSleepInhibition : ISleepInhibitionService
    {
        public Task<SleepInhibitionLease> InhibitAsync(SleepInhibitionRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(SleepInhibitionLease.Held(
                DesktopCapability.Available(DesktopFacility.SleepInhibition, "noop-inhibit", "test lease"),
                new FakeHandle()));

        private sealed class FakeHandle : ISleepInhibitorHandle
        {
            public string Mechanism => "noop-inhibit";
            public bool IsHeld => false;
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
