using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Threading;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Styling;
using Playnite.Core.Database;
using Playnite.Core.Hosting;
using Playnite.Core.Models;
using Playnite.Core.Plugins;
using Playnite.Core.Queries;
using Playnite.Desktop.Integration;
using Playnite.Desktop.Shell;
using Playnite.Platform.Linux;
using Playnite.Platform.Linux.Integration;
using Playnite.Platform.Sessions;
using Playnite.SDK;
using Playnite.Steam;

namespace Playnite.Desktop.Fullscreen;

public sealed partial class FullscreenLibraryWindow : Window
{
    private const int MaxProfileNameLength = 40;
    private const string ProfileNameKey = "fullscreen.profile.name";

    private static readonly (SortOrder Value, string Label)[] SortChoices =
    [
        (SortOrder.Name, "Name"),
        (SortOrder.LastActivity, "Last Activity"),
        (SortOrder.RecentActivity, "Recent Activity"),
        (SortOrder.ReleaseDate, "Release Date"),
        (SortOrder.Playtime, "Playtime"),
        (SortOrder.UserScore, "User Score"),
    ];

    private readonly LibraryViewModel model;
    private readonly SteamPlayRequest steamPlay;
    private readonly CancellationTokenSource lifetime = new();
    private readonly ListBox games;
    private readonly DesktopGameSessionManager? sessions;
    private readonly HeroicPlayRequest heroicPlay;
    private readonly LunaPlayRequest lunaPlay;
    private readonly Dictionary<Image, FullscreenArtwork> carouselCovers = [];
    private FullscreenTheme theme = FullscreenTheme.Grid;
    private ResourceDictionary? showcasePalette;
    private LibraryArtworkLoader? artworkLoader;
    private FullscreenArtwork? showcaseBackground;
    private static readonly IBrush FallbackAccentBrush =
        new ImmutableSolidColorBrush(Color.FromRgb(0xD4, 0xE4, 0xFF));

    private static readonly IBrush FallbackOnAccentBrush =
        new ImmutableSolidColorBrush(Color.FromRgb(0x11, 0x1B, 0x30));

    private FullscreenPaletteService? paletteService;
    private IBrush themeAccentBrush = FallbackAccentBrush;
    private IBrush themeOnAccentBrush = FallbackOnAccentBrush;
    private FullscreenPalette? appliedPalette;
    private LibraryRow? paletteRow;
    private CancellationTokenSource? paletteDwellRequest;
    private CancellationTokenSource? paletteWarmDwellRequest;
    private CancellationTokenSource? paletteRequest;
    private CancellationTokenSource? paletteWarmRequest;
    private int paletteGeneration;
    private int paletteApplications;
    private int paletteWarmups;
    private TimeSpan paletteDwell = TimeSpan.FromMilliseconds(200);
    private TimeSpan paletteWarmupDelay = TimeSpan.FromMilliseconds(600);
    private Task paletteWork = Task.CompletedTask;
    private SdlGamepad? controller;
    private DispatcherTimer? controllerTimer;
    private DispatcherTimer? clockTimer;
    private bool actionSelectionReturnToGameMenu;
    private LibraryRow? actionSelectionRow;
    private Game? actionSelectionGame;
    private Guid? returnGame;
    private bool trackedLaunch;
    private bool launchPending;
    private bool handedOffFocus;
    private bool waitForFocusReturn;
    private bool busy;
    private FullscreenPreferences preferences = FullscreenPreferences.Default;
    private string profileName = "";
    private Control? sheetReturnFocus;
    private bool exitApplicationRequested;
    private (bool Compact, FullscreenCompactBand Band)? appliedCompactLayout;
    private int compactLayoutApplications;

    public FullscreenLibraryWindow() : this(
        new LibraryViewModel(Path.Combine(XdgDirectories.Resolve(new LinuxEnvironment()).Data, "library.sqlite")),
        new SteamPlayRequest(new SteamPlayRequest.DesktopOpener()))
    {
    }

    internal FullscreenLibraryWindow(LibraryViewModel model, SteamPlayRequest steamPlay,
        DesktopGameSessionManager? sessions = null, HeroicPlayRequest? heroicPlay = null, LunaPlayRequest? lunaPlay = null,
        INotificationsAPI? notifications = null, IFullscreenAudioPlayer? audio = null, ISteamUriOpener? trailerOpener = null)
    {
        this.model = model;
        this.model.UseContinuousListing();
        this.model.UseInitialFilter(LibraryFilterMode.Installed);
        this.steamPlay = steamPlay;
        media = new FullscreenMediaLocator(Path.GetDirectoryName(Path.GetFullPath(model.DatabasePath))!);
        this.audio = audio ?? new SdlAudioPlayer();
        this.trailerOpener = trailerOpener ?? new SteamPlayRequest.DesktopOpener();
        this.lunaPlay = lunaPlay ?? LunaPlayRequest.CreateDefault();
        this.sessions = sessions;
        this.notifications = notifications ?? new NotificationsApi(new FullscreenNotificationHost());
        pluginDiagnosticsRead = model.Plugins.Diagnostics.Count;
        this.heroicPlay = heroicPlay ?? new HeroicPlayRequest(new SteamPlayRequest.DesktopOpener());
        AvaloniaXamlLoader.Load(this);
        games = this.FindControl<ListBox>("GameList")!;
        SearchTextEntry.Title = "SEARCH";
        SearchTextEntry.Placeholder = "Search games";
        SearchTextEntry.ApplyLabel = "Apply search";
        SearchTextEntry.CancelLabel = "Cancel";
        SearchTextEntry.Submitted += OnSearchSubmitted;
        SearchTextEntry.Cancelled += OnSearchCancelled;
        AutomationProperties.SetName(SearchTextEntry.Input, "Search games");
        ProfileTextEntry.Title = "PROFILE NAME";
        ProfileTextEntry.Placeholder = "Display name";
        ProfileTextEntry.ApplyLabel = "Apply name";
        ProfileTextEntry.CancelLabel = "Cancel";
        ProfileTextEntry.MaxLength = 0;
        ProfileTextEntry.CharacterPolicy = IsAllowedProfileElement;
        ProfileTextEntry.FocusInputOnOpen = true;
        ProfileTextEntry.Submitted += OnProfileNameSubmitted;
        ProfileTextEntry.Cancelled += OnProfileNameCancelled;
        AutomationProperties.SetName(ProfileTextEntry.Input, "Profile display name");
        profileName = LoadProfileName();
        BuildThemeChoices();
        SizeChanged += (_, _) => UpdateCompactLayout();
        ScalingChanged += (_, _) => UpdateCompactLayout();
        games.SelectionChanged += (_, _) =>
        {
            if (!launchPending && returnGame is Guid id && games.SelectedItem is LibraryRow row
                && row.Id != id && model.Rows.Any(item => item.Id == id && item.LunaPlayUrl is not null))
            {
                returnGame = null;
            }

            if (QuickAccessPanel.IsVisible)
            {
                // A programmatic page refresh must not tear the sheet out from under focus.
                RefreshQuickAccessRows();
            }
            else
            {
                DismissMenus();
            }

            SetDetailsVisible(false);
            UpdateLibraryCount();
            UpdateShowcase();
        };
        Closed += (_, _) =>
        {
            fullscreenClosed = true;
            this.notifications.Changed -= OnNotificationsChanged;
            if (sessions is not null)
            {
                sessions.SessionUpdated -= OnSessionUpdated;
                sessions.SessionCompleted -= OnMediaSessionCompleted;
            }
            HideGameStatusOverlay(restoreFocus: false, returnToQuickAccess: false);
            ClearQuickAccessState();
            ClearCapturesState();
            ClearAchievementsState();
            ClearNewsState();
            ResetPatchNotes();
            ResetPlayerCount();
            DisposeHomeArtwork();
            CancelHeroStats();
            StopController();
            StopClock();
            DisposePalette();
            DisposeArtwork();
            mediaWaves.Clear();
            this.audio.Dispose();
        };
        Activated += (_, _) =>
        {
            _ = UpdateAmbientAudioAsync();
            RestoreGameFocus();
        };
        Deactivated += (_, _) =>
        {
            _ = UpdateAmbientAudioAsync();
            handedOffFocus |= returnGame.HasValue;
        };
        AddHandler(GotFocusEvent, OnMediaFocus, RoutingStrategies.Bubble);
        AddHandler(Button.ClickEvent, OnMediaButtonClick, RoutingStrategies.Bubble, handledEventsToo: true);
        games.AddHandler(KeyDownEvent, OnGridKeyDown, RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);
        Opened += OnOpened;
        preferences = model.Plugins.GetFullscreenPreferences();
        this.audio.SetVolume(preferences.Volume);
        UpdateClock();
        UpdateFilterUi();
        UpdateControllerHints();
        ApplyTheme(FullscreenTheme.Resolve(model.Plugins.GetActiveFullscreenThemeId()));
        this.notifications.Changed += OnNotificationsChanged;
        UpdateNotifications(announce: false);
    }

    /// <summary>Gets or sets the injectable random index source used by Select random game.</summary>
    internal Func<int, int>? RandomIndexProvider { get; set; }

    /// <summary>Gets whether the user asked to exit the whole application from the Main Menu.</summary>
    internal bool ExitApplicationRequested => exitApplicationRequested;

    /// <summary>Gets the Compact presentation band currently applied to the window.</summary>
    internal FullscreenCompactBand CompactBand =>
        appliedCompactLayout is { Compact: true, Band: var band } ? band : FullscreenCompactBand.Standard;

    /// <summary>Gets how many times a band or preset change actually re-applied Compact layout.</summary>
    internal int CompactLayoutApplications => compactLayoutApplications;

    /// <summary>Gets whether a game-specific accent is currently applied to the window.</summary>
    internal bool ArtworkAccentActive => appliedPalette is not null;

    /// <summary>Gets how many times a game-specific palette was committed to window resources.</summary>
    internal int PaletteApplications => paletteApplications;

    /// <summary>Gets how many adjacent-card palette warm-ups were started.</summary>
    internal int PaletteWarmups => paletteWarmups;

    /// <summary>Gets the accent colour currently published, if any.</summary>
    internal Color? AppliedAccentColor => appliedPalette?.Accent;

    /// <summary>Gets the palette service, creating it lazily on the artwork loader.</summary>
    internal FullscreenPaletteService PaletteService => paletteService ??= new FullscreenPaletteService(ArtworkLoader);

    /// <summary>Gets or sets the dwell before a settled selection asks for a palette.</summary>
    internal TimeSpan PaletteDwell
    {
        get => paletteDwell;
        set => paletteDwell = value < TimeSpan.Zero ? TimeSpan.Zero : value;
    }

    /// <summary>Gets or sets the idle delay before one adjacent-card warm-up request.</summary>
    internal TimeSpan PaletteWarmupDelay
    {
        get => paletteWarmupDelay;
        set => paletteWarmupDelay = value < TimeSpan.Zero ? TimeSpan.Zero : value;
    }

    /// <summary>Gets or sets a test seam that replaces the palette source for a window.</summary>
    internal Func<LibraryRow, CancellationToken, Task<FullscreenPalette?>>? PaletteLoaderOverride { get; set; }

    internal Task OperationTask { get; private set; } = Task.CompletedTask;

    internal Task BackdropTask { get; private set; } = Task.CompletedTask;

    internal bool PluginLibraryChanged { get; private set; }

    internal bool PluginSlotsChanged { get; private set; }

    internal async Task RunAsync(Window owner)
    {
        if (sessions is not null)
        {
            sessions.SessionUpdated += OnSessionUpdated;
            sessions.SessionCompleted += OnMediaSessionCompleted;
        }

        try
        {
            await ShowDialog(owner);
        }
        finally
        {
            if (sessions is not null)
            {
                sessions.SessionUpdated -= OnSessionUpdated;
                sessions.SessionCompleted -= OnMediaSessionCompleted;
            }

            StopController();
            StopClock();
            await lifetime.CancelAsync();
            await OperationTask;
            await DrainPaletteWorkAsync();
            model.Dispose();
            lifetime.Dispose();
        }
    }

    private async void OnOpened(object? sender, EventArgs args)
    {
        StartController();
        StartClock();
        await LoadPageAsync(() => model.LoadAsync(lifetime.Token));
        AttachHomeQuery();
        AttachSummaryQuery();
        if (!lifetime.IsCancellationRequested)
        {
            games.Focus();
        }
    }

    private void OnExit(object? sender, RoutedEventArgs args) => Back();

    private void OnWindowKeyDown(object? sender, KeyEventArgs args)
    {
        if (args.KeyModifiers != KeyModifiers.None)
        {
            return;
        }

        if (args.Key == Key.F1)
        {
            args.Handled = true;
            if (QuickAccessPanel.IsVisible)
            {
                return;
            }

            if (trackedLaunch && !GameStatusPanel.IsVisible && !ConfirmationSheet.IsVisible
                && !CapturesPanel.IsVisible && !AchievementsPanel.IsVisible && !NewsOverlayControl.IsVisible)
            {
                ReopenGameStatusOverlay();
            }
            else
            {
                ToggleMainMenu();
            }

            return;
        }

        if (args.Key == Key.Q && (CanOpenQuickAccess || QuickAccessPanel.IsVisible))
        {
            args.Handled = true;
            ToggleQuickAccess();
            return;
        }

        if (args.Key == Key.Escape)
        {
            args.Handled = true;
            Back();
        }
        else if (MainMenuPanel.IsVisible || SettingsPanel.IsVisible || NotificationsPanel.IsVisible
            || ConfirmationSheet.IsVisible || GameStatusPanel.IsVisible || QuickAccessPanel.IsVisible
            || HomePanel.IsVisible || SummaryPanel.IsVisible || CapturesPanel.IsVisible
            || AchievementsPanel.IsVisible || NewsOverlayControl.IsVisible)
        {
            if (ProfileTextEntry.IsOpen
                && ReferenceEquals(FocusManager?.GetFocusedElement(), ProfileTextEntry.Input))
            {
                // Let the native text box keep caret, selection and IME arrow handling.
                return;
            }

            var button = args.Key switch
            {
                Key.Enter when !ProfileTextEntry.IsOpen => GamepadButton.Accept,
                Key.Up => GamepadButton.Up,
                Key.Down => GamepadButton.Down,
                Key.Left => GamepadButton.Left,
                Key.Right => GamepadButton.Right,
                _ => (GamepadButton?)null,
            };
            if (button is { } input)
            {
                args.Handled = true;
                HandleController(input);
            }
        }
        else if (FilterPanel.IsVisible)
        {
            var button = args.Key switch
            {
                Key.Enter => GamepadButton.Accept,
                Key.Up => GamepadButton.Up,
                Key.Down => GamepadButton.Down,
                Key.Left => GamepadButton.Left,
                Key.Right => GamepadButton.Right,
                _ => (GamepadButton?)null,
            };
            if (button is { } input)
            {
                args.Handled = true;
                HandleController(input);
            }
        }
        else if (args.Key == Key.N && IsBrowseMode)
        {
            args.Handled = true;
            OpenNotifications(fromMainMenu: false, returnFocus: games);
        }
        else if (args.Key is Key.M or Key.Apps
            && !busy
            && !SearchControls.IsVisible
            && !LibraryActionsPanel.IsVisible
            && !GameMenuPanel.IsVisible
            && !ActionSelectionPanel.IsVisible
            && !DetailsScroller.IsVisible
            && games.SelectedIndex >= 0)
        {
            args.Handled = true;
            OnGameMenu(null, new RoutedEventArgs());
        }
    }

    private async void OnGridKeyDown(object? sender, KeyEventArgs args)
    {
        if (busy || args.KeyModifiers != KeyModifiers.None || games.SelectedIndex < 0)
        {
            return;
        }

        if (args.Key == Key.Enter)
        {
            args.Handled = true;
            _ = PlayUiCueAsync(FullscreenAudioCue.Activation);
            await PlayAsync();
            return;
        }

        if (args.Key is Key.PageUp or Key.PageDown)
        {
            args.Handled = true;
            JumpInGrid(args.Key == Key.PageUp ? GamepadButton.LeftShoulder : GamepadButton.RightShoulder);
            return;
        }

        if (args.Key is Key.Home or Key.End)
        {
            args.Handled = true;
            SelectInGrid(args.Key == Key.Home ? 0 : games.ItemCount - 1);
            return;
        }

        var direction = args.Key switch
        {
            Key.Left => GamepadButton.Left,
            Key.Right => GamepadButton.Right,
            Key.Up => GamepadButton.Up,
            Key.Down => GamepadButton.Down,
            _ => (GamepadButton?)null,
        };
        if (direction is { } button)
        {
            args.Handled = true;
            if (theme.IsCompact && button is GamepadButton.Left or GamepadButton.Right)
            {
                MoveFocus(BrowseFocusOrder(), games, button);
            }
            else
            {
                MoveInGrid(button);
            }
        }
    }

    private bool MoveInGrid(GamepadButton button)
    {
        var index = games.SelectedIndex;
        if (index < 0)
        {
            return false;
        }

        if (theme.IsCompact && button is GamepadButton.Up or GamepadButton.Down
            && (button == GamepadButton.Up ? index == 0 : index == games.ItemCount - 1))
        {
            // Keep compact Up/Down inside the vertical list at its edges.
            return true;
        }

        return SelectInGrid(theme.Move(index, games.ItemCount, button));
    }

    private bool JumpInGrid(GamepadButton button) =>
        SelectInGrid(theme.Jump(games.SelectedIndex, games.ItemCount, button));

    private bool SelectInGrid(int next)
    {
        if (next < 0 || next >= games.ItemCount)
        {
            return false;
        }

        if (games.SelectedIndex != next)
        {
            games.SelectedIndex = next;
            _ = PlayUiCueAsync(FullscreenAudioCue.Navigation);
        }

        games.ScrollIntoView(next);
        if (!ReferenceEquals(FocusManager?.GetFocusedElement(), games))
        {
            games.Focus();
        }
        return true;
    }

    private async void OnPlay(object? sender, RoutedEventArgs args) => await PlayAsync();

    private Task LoadPageAsync(Func<Task> load, Guid? selectedId = null) => StartOperation(async () =>
    {
        SetStatus("Loading library…");
        await load();
        if (lifetime.IsCancellationRequested)
        {
            return;
        }

        ShowPage(selectedId);
        SetStatus(model.Rows.Count == 0 ? "No games in the library." : "");
    });

    private void ShowPage(Guid? selectedId = null)
    {
        var selected = selectedId is null ? null : model.Rows.FirstOrDefault(row => row.Id == selectedId);
        games.ItemsSource = model.Rows;
        games.SelectedItem = selected ?? model.Rows.FirstOrDefault();
        if (games.SelectedIndex >= 0)
        {
            games.ScrollIntoView(games.SelectedIndex);
        }
        UpdateLibraryCount();
    }

    private void UpdateLibraryCount()
    {
        var total = games.ItemCount;
        Control<TextBlock>("LibraryCountText").Text = total switch
        {
            0 => "0 games",
            1 when games.SelectedIndex >= 0 => "1 of 1 game",
            1 => "1 game",
            _ when games.SelectedIndex >= 0 => $"{games.SelectedIndex + 1} of {total} games",
            _ => $"{total} games",
        };
    }

    private Task PlayAsync()
    {
        if (games.SelectedItem is not LibraryRow { CanPlay: true } game)
        {
            return Task.CompletedTask;
        }

        IReadOnlyList<GameAction>? deferredActions = null;
        Game? deferredGame = null;
        return StartOperation(async () =>
        {
            if (game.HasTrackedPlayAction && !game.HasEmulatorPlayAction && sessions is not null)
            {
                var stored = await model.GetStoredGameAsync(game.Id, lifetime.Token);
                if (stored is null)
                {
                    SetLaunchStatus(game, $"Could not load {game.Name}.", failed: true);
                    return;
                }

                var playFileActions = GameLaunchPlanner.FindExecutableFileActions(stored.Value)
                    .Where(action => action.IsPlayAction)
                    .ToList();
                if (playFileActions.Count > 1)
                {
                    deferredGame = stored.Value;
                    deferredActions = playFileActions;
                    SetStatus(string.Empty);
                    return;
                }

                await ExecuteTrackedLaunchAsync(game, stored.Value, explicitAction: null);
                return;
            }

            returnGame = game.Id;
            launchPending = true;
            handedOffFocus = false;
            waitForFocusReturn = !game.HasTrackedPlayAction || sessions is null;
            SetStatus($"Starting {game.Name}…");
            try
            {
                var returnToDetails = false;
                bool failed;
                string result;
                if (game.HasTrackedPlayAction && sessions is not null)
                {
                    (result, failed, returnToDetails) = await TrackAsync(game);
                }
                else
                {
                    var handoff = game switch
                    {
                        { LunaPlayUrl: { } url } => await RequestLunaPlayAsync(url, game.Name),
                        { PluginPlayUri: { } pluginUri } => await steamPlay.RequestExternalUriAsync(
                            pluginUri,
                            game.LaunchKind == PluginLaunchKind.BrowserHandoff,
                            game.Name,
                            lifetime.Token),
                        { SteamPlayAppId: uint appId } => await steamPlay.RequestAsync(appId, game.Name, lifetime.Token),
                        { HeroicPlayUri: not null } => await heroicPlay.RequestAsync(game.PluginId, game.GameId, game.Name, lifetime.Token),
                        _ => new LaunchHandoff(false, $"No launch handler is available for {game.Name}."),
                    };
                    result = handoff.Status;
                    failed = !handoff.Requested;
                }
                SetLaunchStatus(game, result, failed);
                if (!lifetime.IsCancellationRequested)
                {
                    if (returnToDetails && model.Rows.FirstOrDefault(row => row.Id == game.Id) is { } updated)
                    {
                        games.SelectedItem = updated;
                        SetDetailsVisible(true, updated);
                        await LoadDetailsAsync(updated);
                    }
                }
            }
            finally
            {
                launchPending = false;
            }
        }, () =>
        {
            if (deferredActions is not null && deferredGame is not null
                && !lifetime.IsCancellationRequested
                && games.SelectedItem is LibraryRow current
                && current.Id == game.Id)
            {
                OpenActionSelection(current, deferredGame, deferredActions, returnToGameMenu: false);
                return;
            }

            RestoreGameFocus(requireActive: waitForFocusReturn);
        }, onFailure: () => SetLaunchStatus(game, $"Could not launch {game.Name}.", failed: true));
    }

    private Task PlayFileActionAsync(LibraryRow game, Game storedGame, GameAction action)
    {
        if (sessions is null)
        {
            return Task.CompletedTask;
        }

        return StartOperation(
            () => ExecuteTrackedLaunchAsync(game, storedGame, action),
            () => RestoreGameFocus(requireActive: false),
            onFailure: () => SetLaunchStatus(game, $"Could not launch {game.Name}.", failed: true));
    }

    private async Task ExecuteTrackedLaunchAsync(LibraryRow game, Game storedGame, GameAction? explicitAction)
    {
        returnGame = game.Id;
        launchPending = true;
        handedOffFocus = false;
        waitForFocusReturn = false;
        SetStatus($"Starting {game.Name}…");
        try
        {
            var plan = explicitAction is null
                ? GameLaunchPlanner.TryBuildLaunchRequest(storedGame, null, model.Plugins)
                : GameLaunchPlanner.TryBuildFileActionRequest(storedGame, explicitAction, model.Plugins);
            var (result, failed, returnToDetails) =
                await TrackPlanAsync(game, plan, explicitAction is null || explicitAction.IsPlayAction);
            SetLaunchStatus(game, result, failed);
            if (!lifetime.IsCancellationRequested)
            {
                if (returnToDetails && model.Rows.FirstOrDefault(row => row.Id == game.Id) is { } updated)
                {
                    games.SelectedItem = updated;
                    SetDetailsVisible(true, updated);
                    await LoadDetailsAsync(updated);
                }
            }
        }
        finally
        {
            launchPending = false;
        }
    }

    private void SetLaunchStatus(LibraryRow game, string status, bool failed)
    {
        if (!fullscreenClosed)
        {
            SetStatus(status);
        }

        if (failed)
        {
            PublishNotification($"launch:{game.Id}", status, NotificationType.Error);
        }
    }

    private async Task<LaunchHandoff> RequestLunaPlayAsync(string url, string name)
    {
        var result = await lunaPlay.SendAsync(url, name, lifetime.Token);
        if (!result.Requested)
        {
            waitForFocusReturn = false;
        }

        return new LaunchHandoff(result.Requested, result.Status);
    }

    private async Task<(string Status, bool Failed, bool ReturnToDetails)> TrackAsync(LibraryRow game)
    {
        var stored = await model.GetStoredGameAsync(game.Id, lifetime.Token);
        if (stored is null)
        {
            return ($"Could not load {game.Name}.", true, false);
        }

        var plan = GameLaunchPlanner.TryBuildLaunchRequest(stored.Value, null, model.Plugins);
        return await TrackPlanAsync(game, plan);
    }

    private async Task<(string Status, bool Failed, bool ReturnToDetails)> TrackPlanAsync(
        LibraryRow game, LaunchPlanResult plan, bool isPlayAction = true)
    {
        if (plan.Request is null)
        {
            return (plan.Error ?? $"Could not launch {game.Name}.", true, false);
        }

        trackedLaunch = true;
        _ = UpdateAmbientAudioAsync();
        try
        {
            ShowGameStatusOverlay(game, isPlayAction);
            await model.TryPublishSessionEventAsync(
                PluginEvents.GameStarting,
                game.Id,
                game.PluginId,
                lifetime.Token);

            GameSessionCompleted completed;
            try
            {
                completed = await sessions!.RunSessionAsync(model.DatabasePath, game.Id, game.Name, plan.Request, lifetime.Token);
            }
            finally
            {
                await model.TryPublishSessionEventAsync(
                    PluginEvents.GameStopped,
                    game.Id,
                    game.PluginId,
                    CancellationToken.None);
            }

            await model.ReloadCurrentPageAsync(lifetime.Token);
            var keepDetailsOpen = IsShowingDetails(game.Id);
            ShowPage(game.Id);
            UpdateShowcase();
            return (completed.StatusMessage, completed.TerminalState == GameSessionState.Failed, keepDetailsOpen);
        }
        finally
        {
            trackedLaunch = false;
            _ = UpdateAmbientAudioAsync();
            HideGameStatusOverlay(restoreFocus: false, returnToQuickAccess: false);
        }
    }

    private void OnSessionUpdated(ActiveGameSession session) => Dispatcher.Post(() =>
    {
        if (fullscreenClosed || lifetime.IsCancellationRequested)
        {
            return;
        }

        _ = UpdateAmbientAudioAsync();
        UpdateActions();
        if (QuickAccessPanel.IsVisible)
        {
            RefreshQuickAccessRows();
        }

        if (returnGame != session.GameId
            && !(GameStatusPanel.IsVisible && gameStatusGameId == session.GameId))
        {
            return;
        }

        if (GameStatusPanel.IsVisible)
        {
            UpdateGameStatus(session);
        }

        if (session.State is GameSessionState.Stopped or GameSessionState.Cancelled or GameSessionState.Failed)
        {
            HideGameStatusOverlay(restoreFocus: true, returnToQuickAccess: false);
        }

        if (trackedLaunch && IsVisible)
        {
            SetStatus(session.StatusMessage);
        }
    });

    private void RestoreGameFocus(bool requireActive = true)
    {
        if ((requireActive && !IsActive)
            || FilterPanel.IsVisible
            || MainMenuPanel.IsVisible
            || SettingsPanel.IsVisible
            || NotificationsPanel.IsVisible
            || QuickAccessPanel.IsVisible
            || HomePanel.IsVisible
            || quickAccessRoutes.Count > 0
            || GameStatusPanel.IsVisible
            || ConfirmationSheet.IsVisible
            || LibraryActionsPanel.IsVisible
            || GameMenuPanel.IsVisible
            || ActionSelectionPanel.IsVisible
            || CapturesPanel.IsVisible
            || AchievementsPanel.IsVisible
            || NewsOverlayControl.IsVisible
            || launchPending
            || returnGame is not Guid id)
        {
            return;
        }

        if (!waitForFocusReturn || handedOffFocus)
        {
            returnGame = null;
        }

        var index = Array.FindIndex(model.Rows.ToArray(), row => row.Id == id);
        if (index >= 0)
        {
            if (games.SelectedIndex != index)
            {
                games.SelectedIndex = index;
            }
            games.ScrollIntoView(index);
            if (IsImmersiveDetailsOpen && IsShowingDetails(id))
            {
                FocusDetailsEntry();
            }
            else
            {
                games.Focus();
            }
        }
    }

    private Task StartOperation(Func<Task> operation, Action? afterUpdate = null, Action? onFailure = null)
    {
        if (busy || lifetime.IsCancellationRequested)
        {
            return Task.CompletedTask;
        }

        return OperationTask = CompleteOperationAsync(operation, afterUpdate, onFailure);
    }

    private async Task CompleteOperationAsync(Func<Task> operation, Action? afterUpdate, Action? onFailure)
    {
        busy = true;
        UpdateActions();
        try
        {
            await operation();
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            return;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"Fullscreen library operation failed ({exception.GetType().Name}).");
            if (onFailure is not null)
            {
                onFailure();
            }
            else if (!fullscreenClosed)
            {
                SetStatus("The fullscreen library operation failed.");
            }
        }
        finally
        {
            busy = false;
            PublishPluginDiagnostics();
            if (!lifetime.IsCancellationRequested)
            {
                UpdateActions();
                if (QuickAccessPanel.IsVisible)
                {
                    RefreshQuickAccessRows();
                }

                UpdateFilterUi();
                afterUpdate?.Invoke();
            }
        }
    }

    private bool CanPlaySelectedGame() =>
        games.SelectedItem is LibraryRow { CanPlay: true } row
        && (!row.HasTrackedPlayAction || sessions is not null || row.SteamPlayAppId is not null || row.HeroicPlayUri is not null || row.PluginPlayUri is not null);

    private void UpdateActions()
    {
        var canPlay = !busy && CanPlaySelectedGame();
        Control<Button>("PlayButton").IsEnabled = canPlay;
        Control<Button>("DetailsPlayButton").IsEnabled = canPlay;
        Control<Button>("ShowcaseDetailsButton").IsEnabled = !busy && games.SelectedIndex >= 0;
        var gameMenuButton = Control<Button>("GameMenuButton");
        gameMenuButton.IsVisible = games.SelectedIndex >= 0;
        gameMenuButton.IsEnabled = !busy && games.SelectedIndex >= 0;
        Control<Button>("InstalledPresetButton").IsEnabled = !busy;
        Control<Button>("AllPresetButton").IsEnabled = !busy;
        Control<Button>("FavoritesPresetButton").IsEnabled = !busy;
        Control<Button>("SearchButton").IsEnabled = !busy;
        SearchTextEntry.ApplyKey.IsEnabled = !busy;
        Control<Button>("ThemeButton").IsEnabled = !busy;
        Control<Button>("FilterButton").IsEnabled = !busy;
        Control<Button>("LibraryActionsButton").IsEnabled = !busy;
        Control<Button>("MainMenuButton").IsEnabled = !busy;
        Control<Button>("QuickAccessButton").IsEnabled = CanOpenQuickAccess;
        Control<Button>("NotificationsButton").IsEnabled = !busy;
        Control<Button>("SelectRandomGameButton").IsEnabled = !busy && games.ItemCount > 0;
        Control<Button>("DetailsButton").IsEnabled = games.SelectedIndex >= 0 && (!busy || DetailsScroller.IsVisible);
    }

    private T Control<T>(string name) where T : Control => this.FindControl<T>(name)!;

    private void OnChangeTheme(object? sender, RoutedEventArgs args)
    {
        var next = FullscreenTheme.Next(theme);
        if (model.Plugins.SetActiveFullscreenThemeId(next.Id))
        {
            ApplyTheme(next);
            if (IsImmersiveDetailsOpen)
            {
                FocusDetailsEntry();
            }
            else
            {
                games.Focus();
            }
        }
        else
        {
            SetStatus("Could not save the fullscreen theme.");
        }
    }

    private void ApplyTheme(FullscreenTheme selected, bool preserveSheets = false)
    {
        var mainMenuOpen = preserveSheets && MainMenuPanel.IsVisible;
        var settingsOpen = preserveSheets && SettingsPanel.IsVisible;
        var sheetFocus = mainMenuOpen || settingsOpen ? sheetReturnFocus : null;
        theme = selected;
        var game = games.SelectedItem;
        if (showcasePalette is not null)
        {
            Resources.MergedDictionaries.Remove(showcasePalette);
        }

        showcasePalette = theme.ShowcasePaletteKey is { } paletteKey ? (ResourceDictionary)Resources[paletteKey]! : null;
        var hasShowcase = showcasePalette is not null;
        if (showcasePalette is not null)
        {
            Resources.MergedDictionaries.Add(showcasePalette);
        }

        CaptureThemeAccentDefaults();
        DismissMenus();

        var detailsLayout = Control<ContentControl>("DetailsLayout");
        if (theme.DetailsTemplateKey is { } detailsTemplateKey)
        {
            detailsLayout.Template = (IControlTemplate)Resources[detailsTemplateKey]!;
        }
        else
        {
            detailsLayout.ClearValue(TemplatedControl.TemplateProperty);
        }

        RequestedThemeVariant = hasShowcase ? ThemeVariant.Dark : null;
        Classes.Set("showcase-theme", theme.HasShowcaseChrome);
        Control<Grid>("ShowcaseBackdrop").IsVisible = hasShowcase;
        Control<StackPanel>("FilterPresetStrip").IsVisible = theme.HasShowcaseChrome;
        Control<TextBlock>("ClockText").IsVisible = theme.HasShowcaseChrome && preferences.ShowClock;
        Control<Border>("ControllerHintsBar").IsVisible = theme.HasShowcaseChrome && preferences.ShowControllerHints;
        Control<Button>("ThemeButton").Content = $"Theme: {theme.Label}";
        games.Classes.Set("carousel", theme.IsCarousel);
        games.Classes.Set("compact-list", theme.IsCompact);
        AutomationProperties.SetName(games, theme.Layout switch
        {
            FullscreenThemeLayout.Carousel => "Fullscreen game carousel",
            FullscreenThemeLayout.Compact => "Fullscreen compact game list",
            _ => "Fullscreen game grid",
        });
        games.ItemsPanel = (ITemplate<Panel?>)Resources[theme.PanelKey]!;
        games.ItemTemplate = (IDataTemplate)Resources[theme.TileKey]!;
        games.SelectedItem = game;
        ScrollSelectionIntoView();

        var activeDetailsRow = DetailsScroller.IsVisible
            ? model.Selected is { } selectedModel && game is LibraryRow selectedRow && selectedModel.Id == selectedRow.Id
                ? selectedModel
                : game as LibraryRow
            : null;
        if (mainMenuOpen)
        {
            MainMenuPanel.IsVisible = true;
        }

        if (settingsOpen)
        {
            SettingsPanel.IsVisible = true;
        }

        sheetReturnFocus = sheetFocus;
        UpdateSheetState();
        UpdateSettingsUi();
        UpdateFilterUi();
        SetDetailsVisible(DetailsScroller.IsVisible, activeDetailsRow);
        UpdateShowcase();
        UpdateControllerHints();
        UpdateCompactLayout(force: true);
    }

    private LibraryArtworkLoader ArtworkLoader => artworkLoader ??= new LibraryArtworkLoader(model.DatabasePath);

    private void BuildThemeChoices()
    {
        var choices = Control<StackPanel>("SettingsThemeChoices");
        choices.Children.Clear();
        foreach (var option in FullscreenTheme.BuiltIns)
        {
            var button = new Button { Content = option.Label, Tag = option.Id, Classes = { "secondary-cta" } };
            AutomationProperties.SetName(button, $"Theme: {option.Label}");
            button.Click += (_, _) => ChooseSettingsTheme(option);
            choices.Children.Add(button);
        }
    }

    private Button? ThemeChoice(string id) =>
        Control<StackPanel>("SettingsThemeChoices").Children.OfType<Button>()
            .FirstOrDefault(button => string.Equals(button.Tag as string, id, StringComparison.Ordinal));

    private void UpdateCompactLayout(bool force = false)
    {
        var compact = theme.IsCompact;
        var previousBand = appliedCompactLayout is { Compact: true, Band: var applied }
            ? applied
            : (FullscreenCompactBand?)null;
        var band = FullscreenCompactLayout.Resolve(Bounds.Width, Bounds.Height, RenderScaling, FontSize, previousBand);
        var signature = (Compact: compact, Band: band);
        if (!force && appliedCompactLayout == signature)
        {
            return;
        }

        appliedCompactLayout = signature;
        compactLayoutApplications++;
        Classes.Set("compact-layout", compact);
        Classes.Set("compact-band-compact", compact && band == FullscreenCompactBand.Compact);
        Classes.Set("compact-band-ultrawide", compact && band == FullscreenCompactBand.UltraWide);
        games.MaxWidth = compact
            ? band switch
            {
                FullscreenCompactBand.Compact => 560,
                FullscreenCompactBand.UltraWide => 980,
                _ => 720,
            }
            : double.PositiveInfinity;
        if (compact && games.SelectedIndex >= 0)
        {
            ScrollSelectionIntoView();
        }
    }

    private void ScrollSelectionIntoView()
    {
        var index = games.SelectedIndex;
        if (index < 0)
        {
            return;
        }

        // The panel template may not have realized containers yet, so retry after the next
        // dispatcher turn when the item is still the selection.
        games.ScrollIntoView(index);
        Dispatcher.Post(() =>
        {
            if (!lifetime.IsCancellationRequested && games.SelectedIndex == index)
            {
                games.ScrollIntoView(index);
            }
        });
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == FontSizeProperty && games is not null)
        {
            UpdateCompactLayout();
        }
    }

    private void UpdateShowcase()
    {
        var row = theme.HasShowcaseChrome ? games.SelectedItem as LibraryRow : null;
        var visible = row is not null;
        Control<StackPanel>("ShowcaseSummary").IsVisible = visible;
        Control<Border>("ShowcaseQuickStats").IsVisible = visible && preferences.ShowQuickStats;
        Control<Button>("ShowcaseDetailsButton").IsVisible = visible;
        Control<TextBlock>("ShowcaseTitle").Text = row?.Name;
        var subtitle = Control<TextBlock>("ShowcaseSubtitle");
        var heroMetadata = row?.HeroMetadataDisplay;
        subtitle.Text = heroMetadata;
        AutomationProperties.SetName(subtitle,
            string.IsNullOrWhiteSpace(heroMetadata) ? "Game metadata" : $"Game metadata: {heroMetadata}");
        AutomationProperties.SetHelpText(subtitle, row is { IsSteam: true }
            ? "Steam update state is local manifest evidence from the last sync this session; not an online update check."
            : null);
        ToolTip.SetTip(subtitle, row is { IsSteam: true }
            ? "Steam update state is local manifest evidence from the last sync this session; not an online update check."
            : null);
        Control<TextBlock>("ShowcasePlaytime").Text = row?.PlaytimeDisplay ?? string.Empty;
        Control<TextBlock>("ShowcaseLastPlayed").Text = row?.LastPlayedDisplay ?? string.Empty;
        Control<TextBlock>("ShowcaseReleaseYear").Text = row?.ReleaseYearDisplay ?? string.Empty;
        UpdateHeroStats(preferences.ShowQuickStats ? row : null);
        if (row is not null)
        {
            showcaseBackground ??= new FullscreenArtwork(Control<Image>("ShowcaseBackgroundImage"), ArtworkLoader, ArtworkSlot.Hero, 1280);
        }

        BackdropTask = showcaseBackground?.ShowAsync(row) ?? Task.CompletedTask;
        ScheduleArtworkAccent(row);
        UpdateActions();
    }

    private void CaptureThemeAccentDefaults()
    {
        themeAccentBrush = ResolveThemeBrush("PlayniteAccentBrush", FallbackAccentBrush);
        themeOnAccentBrush = ResolveThemeBrush("PlayniteTextOnAccentBrush", FallbackOnAccentBrush);
        if (appliedPalette is null)
        {
            ApplyThemeAccentResources(null);
        }
    }

    private IBrush ResolveThemeBrush(string key, IBrush fallback)
    {
        if (showcasePalette is not null
            && showcasePalette.TryGetResource(key, null, out var paletteValue)
            && paletteValue is IBrush paletteBrush)
        {
            return paletteBrush;
        }

        return this.TryFindResource(key, out var value) && value is IBrush brush ? brush : fallback;
    }

    private void ScheduleArtworkAccent(LibraryRow? row)
    {
        if (!preferences.ArtworkAccentsEnabled || !theme.HasShowcaseChrome || row is null)
        {
            CancelPaletteWork();
            paletteRow = null;
            ApplyThemeAccentResources(null);
            return;
        }

        if (ReferenceEquals(paletteRow, row)
            && (paletteDwellRequest is not null || paletteRequest is not null || appliedPalette is not null))
        {
            return;
        }

        CancelPaletteWork();
        paletteRow = row;
        var generation = paletteGeneration;
        var dwell = new CancellationTokenSource();
        paletteDwellRequest = dwell;
        paletteWork = DelayArtworkAccentAsync(row, generation, dwell);
    }

    private async Task DelayArtworkAccentAsync(LibraryRow row, int generation, CancellationTokenSource dwell)
    {
        try
        {
            await Task.Delay(PaletteDwell, dwell.Token).ConfigureAwait(true);
            if (dwell.IsCancellationRequested
                || generation != paletteGeneration
                || !ReferenceEquals(paletteDwellRequest, dwell))
            {
                return;
            }

            paletteDwellRequest = null;
            await LoadArtworkPaletteAsync(row, generation).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        finally
        {
            if (ReferenceEquals(paletteDwellRequest, dwell))
            {
                paletteDwellRequest = null;
            }

            dwell.Dispose();
        }
    }

    private async Task LoadArtworkPaletteAsync(LibraryRow row, int generation)
    {
        if (generation != paletteGeneration)
        {
            return;
        }

        var request = new CancellationTokenSource();
        paletteRequest = request;
        try
        {
            var palette = PaletteLoaderOverride is { } loaderOverride
                ? await loaderOverride(row, request.Token).ConfigureAwait(true)
                : await PaletteService.GetAsync(row, request.Token).ConfigureAwait(true);
            if (request.IsCancellationRequested
                || generation != paletteGeneration
                || lifetime.IsCancellationRequested)
            {
                return;
            }

            if (palette is null)
            {
                ApplyThemeAccentResources(null);
                return;
            }

            ApplyThemeAccentResources(palette);
            ScheduleAdjacentWarmup(generation);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"Fullscreen palette load failed ({exception.GetType().Name}).");
            if (generation == paletteGeneration)
            {
                ApplyThemeAccentResources(null);
            }
        }
        finally
        {
            if (ReferenceEquals(paletteRequest, request))
            {
                paletteRequest = null;
            }

            request.Dispose();
        }
    }

    private void ScheduleAdjacentWarmup(int generation)
    {
        paletteWarmDwellRequest?.Cancel();
        paletteWarmDwellRequest = null;
        paletteWarmRequest?.Cancel();
        paletteWarmRequest = null;
        var index = games.SelectedIndex;
        var adjacent = index >= 0 && index + 1 < model.Rows.Count
            ? model.Rows[index + 1]
            : index > 0 ? model.Rows[index - 1] : null;
        if (adjacent is null || ReferenceEquals(adjacent, paletteRow))
        {
            return;
        }

        var dwell = new CancellationTokenSource();
        paletteWarmDwellRequest = dwell;
        paletteWork = DelayArtworkWarmupAsync(adjacent, generation, dwell);
    }

    private async Task DelayArtworkWarmupAsync(
        LibraryRow adjacent, int generation, CancellationTokenSource dwell)
    {
        try
        {
            await Task.Delay(PaletteWarmupDelay, dwell.Token).ConfigureAwait(true);
            if (dwell.IsCancellationRequested
                || generation != paletteGeneration
                || !ReferenceEquals(paletteWarmDwellRequest, dwell))
            {
                return;
            }

            paletteWarmDwellRequest = null;
            await WarmArtworkPaletteAsync(adjacent).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        finally
        {
            if (ReferenceEquals(paletteWarmDwellRequest, dwell))
            {
                paletteWarmDwellRequest = null;
            }

            dwell.Dispose();
        }
    }

    private async Task WarmArtworkPaletteAsync(LibraryRow row)
    {
        var request = new CancellationTokenSource();
        paletteWarmRequest = request;
        Interlocked.Increment(ref paletteWarmups);
        try
        {
            if (PaletteLoaderOverride is { } loaderOverride)
            {
                await loaderOverride(row, request.Token).ConfigureAwait(true);
            }
            else
            {
                await PaletteService.GetAsync(row, request.Token).ConfigureAwait(true);
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"Fullscreen palette warm-up failed ({exception.GetType().Name}).");
        }
        finally
        {
            if (ReferenceEquals(paletteWarmRequest, request))
            {
                paletteWarmRequest = null;
            }

            request.Dispose();
        }
    }

    private void ApplyThemeAccentResources(FullscreenPalette? palette)
    {
        if (palette is null)
        {
            if (appliedPalette is null
                && ReferenceEquals(Resources["FullscreenGameAccentBrush"], themeAccentBrush)
                && ReferenceEquals(Resources["FullscreenGameAccentForegroundBrush"], themeOnAccentBrush)
                && ReferenceEquals(Resources["FullscreenGameAccentScrimBrush"], Brushes.Transparent))
            {
                Classes.Set("artwork-accent", false);
                return;
            }

            appliedPalette = null;
            Resources["FullscreenGameAccentBrush"] = themeAccentBrush;
            Resources["FullscreenGameAccentForegroundBrush"] = themeOnAccentBrush;
            Resources["FullscreenGameAccentScrimBrush"] = Brushes.Transparent;
            Classes.Set("artwork-accent", false);
            return;
        }

        if (appliedPalette == palette)
        {
            return;
        }

        appliedPalette = palette;
        Resources["FullscreenGameAccentBrush"] = new SolidColorBrush(palette.Accent);
        Resources["FullscreenGameAccentForegroundBrush"] = new SolidColorBrush(palette.OnAccent);
        Resources["FullscreenGameAccentScrimBrush"] = new SolidColorBrush(palette.Scrim);
        Classes.Set("artwork-accent", true);
        paletteApplications++;
    }

    private void CancelPaletteWork()
    {
        paletteGeneration++;
        paletteDwellRequest?.Cancel();
        paletteDwellRequest = null;
        paletteWarmDwellRequest?.Cancel();
        paletteWarmDwellRequest = null;
        paletteRequest?.Cancel();
        paletteRequest = null;
        paletteWarmRequest?.Cancel();
        paletteWarmRequest = null;
    }

    private void DisposePalette()
    {
        CancelPaletteWork();
        paletteService?.Dispose();
        paletteService = null;
        appliedPalette = null;
    }

    private async Task DrainPaletteWorkAsync()
    {
        try
        {
            await paletteWork;
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"Fullscreen palette teardown failed ({exception.GetType().Name}).");
        }
    }

    private void OnCarouselCoverLoaded(object? sender, RoutedEventArgs args)
    {
        if (sender is Image image && !carouselCovers.ContainsKey(image))
        {
            carouselCovers.Add(image, new FullscreenArtwork(image, ArtworkLoader, ArtworkSlot.Cover, 288));
            image.DataContextChanged += OnCarouselCoverChanged;
            OnCarouselCoverChanged(image, EventArgs.Empty);
        }
    }

    private void OnCarouselCoverChanged(object? sender, EventArgs args)
    {
        if (sender is Image image && carouselCovers.TryGetValue(image, out var artwork))
        {
            _ = artwork.ShowAsync(image.DataContext as LibraryRow);
        }
    }

    private void OnCarouselCoverUnloaded(object? sender, RoutedEventArgs args)
    {
        if (sender is Image image && carouselCovers.Remove(image, out var artwork))
        {
            image.DataContextChanged -= OnCarouselCoverChanged;
            artwork.Dispose();
        }
    }

    private void DisposeArtwork()
    {
        foreach (var (image, artwork) in carouselCovers)
        {
            image.DataContextChanged -= OnCarouselCoverChanged;
            artwork.Dispose();
        }

        carouselCovers.Clear();
        showcaseBackground?.Dispose();
        artworkLoader?.Dispose();
    }

    private Border SearchControls => Control<Border>("SearchPanel");

    internal FullscreenTextEntry SearchTextEntry => Control<FullscreenTextEntry>("SearchEntry");

    internal FullscreenTextEntry ProfileEntry => Control<FullscreenTextEntry>("ProfileNameEntry");

    private FullscreenTextEntry ProfileTextEntry => ProfileEntry;

    internal string ProfileName => profileName;

    private void OnSearch(object? sender, RoutedEventArgs args)
    {
        if (SearchTextEntry.IsOpen)
        {
            return;
        }

        SetDetailsVisible(false);
        SearchControls.IsVisible = true;
        SearchControls.UpdateLayout();
        SearchTextEntry.Open(model.SearchTerm, Control<Button>("SearchButton"));
        UpdateActions();
        UpdateControllerHints();
    }

    private async void OnSearchSubmitted(object? sender, FullscreenTextEntrySubmittedEventArgs args)
    {
        if (busy)
        {
            SearchControls.IsVisible = false;
            UpdateActions();
            UpdateControllerHints();
            return;
        }

        DismissMenus();
        UpdateControllerHints();
        await LoadPageAsync(() => model.SetSearchTermAsync(args.Value, lifetime.Token));
        if (!lifetime.IsCancellationRequested)
        {
            games.Focus();
        }
    }

    private void OnSearchCancelled(object? sender, EventArgs args)
    {
        SearchControls.IsVisible = false;
        UpdateActions();
        UpdateControllerHints();
    }

    private void OnFilter(object? sender, RoutedEventArgs args)
    {
        if (busy || FilterPanel.IsVisible)
        {
            return;
        }

        DismissMenus();
        SetDetailsVisible(false);
        FilterPanel.IsVisible = true;
        Classes.Set("filter-open", true);
        UpdateFilterUi();
        UpdateControllerHints();
        UpdateLayout();
        Control<StackPanel>("QuickFilterChoices").Children.OfType<Button>()
            .First(button => button.Classes.Contains("active")).Focus(NavigationMethod.Directional);
    }

    private async void OnFilterPresetClicked(object? sender, RoutedEventArgs args)
    {
        if (!busy && !FilterPanel.IsVisible && sender is Button { Tag: string tag }
            && Enum.TryParse<LibraryFilterMode>(tag, out var mode))
        {
            DismissMenus();
            if (mode != model.FilterMode)
            {
                await LoadPageAsync(() => model.SetFilterAsync(mode, lifetime.Token));
            }

            if (!lifetime.IsCancellationRequested)
            {
                games.Focus();
            }
        }
    }

    private async void OnResetFilters(object? sender, RoutedEventArgs args) =>
        await ApplyFilterChoiceAsync(() => model.ResetFiltersAsync(lifetime.Token));

    private Task ApplyFilterChoiceAsync(Func<Task> apply) =>
        FilterPanel.IsVisible ? LoadPageAsync(apply, (games.SelectedItem as LibraryRow)?.Id) : Task.CompletedTask;

    private void OnCloseFilter(object? sender, RoutedEventArgs args) => CloseFilter();

    private void CloseFilter()
    {
        if (!FilterPanel.IsVisible)
        {
            return;
        }

        FilterPanel.IsVisible = false;
        Classes.Set("filter-open", false);
        UpdateControllerHints();
        games.Focus();
    }

    private void UpdateFilterUi()
    {
        var mode = model.FilterMode;
        Control<Button>("FilterButton").Content = $"Filter: {mode}";
        SetFilterChoiceActive(Control<Button>("InstalledPresetButton"), mode == LibraryFilterMode.Installed);
        SetFilterChoiceActive(Control<Button>("AllPresetButton"), mode == LibraryFilterMode.All);
        SetFilterChoiceActive(Control<Button>("FavoritesPresetButton"), mode == LibraryFilterMode.Favorite);
        if (!FilterPanel.IsVisible)
        {
            return;
        }

        UpdateFilterChoices("QuickFilterChoices", "Quick filter",
            Enum.GetValues<LibraryFilterMode>().Select(value => (value, value.ToString())),
            value => model.FilterMode == value, value => model.SetFilterAsync(value, lifetime.Token));
        UpdateFilterChoices("SourceFilterChoices", "Source",
            model.SourceFilterOptions.Select(option => (option, option.Label)),
            value => value.PluginId == model.SourcePluginFilterId,
            value => model.SetSourceFilterOptionAsync(value, lifetime.Token));
        UpdateFilterChoices("CollectionFilterChoices", "Collection",
            model.Collections.Select(collection => (collection, collection.Name)),
            value => value.Id == model.CollectionId, value => model.SetCollectionAsync(value.Id));
        UpdateFilterChoices("SortKeyChoices", "Sort by", SortChoices, value => value == model.SortBy,
            value => model.SetSortAsync(value, model.Descending, lifetime.Token));
        UpdateFilterChoices("SortDirectionChoices", "Sort direction",
            [(false, "Ascending"), (true, "Descending")], value => value == model.Descending,
            value => model.SetSortAsync(model.SortBy, value, lifetime.Token));
    }

    private void UpdateFilterChoices<T>(string panelName, string category, IEnumerable<(T Value, string Label)> choices,
        Func<T, bool> isActive, Func<T, Task> apply)
    {
        var options = choices.ToArray();
        var items = Control<StackPanel>(panelName).Children;
        if (!items.Cast<Button>().Select(button => (T)button.Tag!).SequenceEqual(options.Select(option => option.Value)))
        {
            var focused = FocusManager?.GetFocusedElement() as Button;
            var restoreFocus = focused is not null && items.Contains(focused);
            items.Clear();
            foreach (var (value, label) in options)
            {
                var button = new Button { Content = label, Tag = value, Classes = { "secondary-cta", "overlay-menu-item" } };
                AutomationProperties.SetName(button, $"{category}: {label}");
                button.Click += async (_, _) =>
                {
                    if (!isActive(value))
                    {
                        await ApplyFilterChoiceAsync(() => apply(value));
                    }
                };
                items.Add(button);
            }

            if (restoreFocus)
            {
                var target = items.Cast<Button>().FirstOrDefault(button => Equals(button.Tag, focused!.Tag))
                    ?? items.Cast<Button>().FirstOrDefault(button => isActive((T)button.Tag!))
                    ?? Control<Button>("CloseFilterButton");
                UpdateLayout();
                target.Focus(NavigationMethod.Directional);
            }
        }

        foreach (var button in items.Cast<Button>())
        {
            SetFilterChoiceActive(button, isActive((T)button.Tag!));
        }
    }

    private static void SetFilterChoiceActive(Button button, bool active)
    {
        button.Classes.Set("active", active);
        AutomationProperties.SetItemStatus(button, active ? "Selected" : string.Empty);
    }

    private Border FilterPanel => Control<Border>("FilterOverlay");

    private Border MainMenuPanel => Control<Border>("MainMenuOverlay");

    private StackPanel MainMenuActionButtons => Control<StackPanel>("MainMenuActions");

    private Border SettingsPanel => Control<Border>("SettingsOverlay");

    private Border ProfileNameSheet => Control<Border>("ProfileNameOverlay");

    private Grid ProfileSettingsBody => Control<Grid>("SettingsSheetBody");

    private void OnEditProfileName(object? sender, RoutedEventArgs args)
    {
        if (busy || !SettingsPanel.IsVisible || ProfileTextEntry.IsOpen)
        {
            return;
        }

        ProfileSettingsBody.IsEnabled = false;
        ProfileNameSheet.IsVisible = true;
        ProfileTextEntry.Open(profileName, Control<Button>("ProfileNameButton"));
        UpdateControllerHints();
    }

    private void CloseProfileNameEntry(bool restoreFocus = false)
    {
        ProfileTextEntry.Close(restoreFocus);
        ProfileNameSheet.IsVisible = false;
        ProfileSettingsBody.IsEnabled = true;
    }

    private void OnProfileNameSubmitted(object? sender, FullscreenTextEntrySubmittedEventArgs args)
    {
        var candidate = NormalizeProfileName(args.Value);
        CloseProfileNameEntry();
        if (!SaveProfileName(candidate))
        {
            SetStatus("Could not save the profile name.");
            UpdateSettingsUi();
            ProfileSettingsBody.IsEnabled = false;
            ProfileNameSheet.IsVisible = true;
            ProfileTextEntry.Open(candidate, Control<Button>("ProfileNameButton"));
            ProfileTextEntry.Message = "Could not save the profile name. Apply to retry.";
            UpdateControllerHints();
            return;
        }

        SetStatus("");
        profileName = candidate;
        UpdateProfileNameUi();
        UpdateSettingsUi();
        UpdateControllerHints();
        Control<Button>("ProfileNameButton").Focus(NavigationMethod.Directional);
    }

    private void OnProfileNameCancelled(object? sender, EventArgs args)
    {
        CloseProfileNameEntry();
        UpdateSettingsUi();
        UpdateControllerHints();
        Control<Button>("ProfileNameButton").Focus(NavigationMethod.Directional);
    }

    private string LoadProfileName()
    {
        try
        {
            return NormalizeProfileName(
                model.Plugins.SettingsStore.Get(PluginHost.HostStatePluginId, ProfileNameKey));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or InvalidOperationException or ArgumentException)
        {
            return "";
        }
    }

    private bool SaveProfileName(string value)
    {
        try
        {
            model.Plugins.SettingsStore.Set(PluginHost.HostStatePluginId, ProfileNameKey, value);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or InvalidOperationException or ArgumentException)
        {
            return false;
        }
    }

    private static bool IsAllowedProfileElement(string element) => !element.Any(char.IsControl);

    private static string NormalizeProfileName(string? value)
    {
        var filtered = new StringBuilder();
        foreach (var element in EnumerateTextElements(value ?? ""))
        {
            if (IsAllowedProfileElement(element))
            {
                filtered.Append(element);
            }
        }

        var trimmed = filtered.ToString().Trim();
        var elements = StringInfo.ParseCombiningCharacters(trimmed);
        return elements.Length <= MaxProfileNameLength
            ? trimmed
            : trimmed[..elements[MaxProfileNameLength]];
    }

    private static IEnumerable<string> EnumerateTextElements(string text)
    {
        var starts = StringInfo.ParseCombiningCharacters(text);
        for (var index = 0; index < starts.Length; index++)
        {
            var start = starts[index];
            var length = (index + 1 < starts.Length ? starts[index + 1] : text.Length) - start;
            yield return text.Substring(start, length);
        }
    }

    private void UpdateProfileNameUi()
    {
        var hasName = profileName.Length > 0;
        var homeText = Control<TextBlock>("HomeProfileNameText");
        homeText.Text = hasName ? $"Playing as {profileName}" : "";
        homeText.IsVisible = hasName;
        Control<TextBlock>("SettingsProfileNameText").Text = hasName
            ? $"Profile: {profileName}"
            : "No display name set.";
        var button = Control<Button>("ProfileNameButton");
        Control<TextBlock>("ProfileNameButtonText").Text = hasName
            ? $"Display name: {profileName}"
            : "Display name: (not set)";
        AutomationProperties.SetName(button, hasName
            ? $"Edit profile display name: {profileName}"
            : "Edit profile display name: not set");
    }

    private void OnOpenMainMenu(object? sender, RoutedEventArgs args) => OpenMainMenu();

    private void ToggleMainMenu()
    {
        if (SettingsPanel.IsVisible || MainMenuPanel.IsVisible)
        {
            Back();
        }
        else
        {
            OpenMainMenu();
        }
    }

    private bool IsBrowseMode =>
        !busy && !SearchControls.IsVisible && !LibraryActionsPanel.IsVisible
        && !GameMenuPanel.IsVisible && !ActionSelectionPanel.IsVisible
        && !FilterPanel.IsVisible && !MainMenuPanel.IsVisible && !SettingsPanel.IsVisible
        && !NotificationsPanel.IsVisible && !GameStatusPanel.IsVisible && !ConfirmationSheet.IsVisible
        && !QuickAccessPanel.IsVisible && !DetailsScroller.IsVisible && !HomePanel.IsVisible
        && !SummaryPanel.IsVisible && !CapturesPanel.IsVisible && !AchievementsPanel.IsVisible
        && !NewsOverlayControl.IsVisible;

    private void OpenMainMenu()
    {
        if (!IsBrowseMode)
        {
            return;
        }

        var returnFocus = FocusManager?.GetFocusedElement() as Control;
        DismissMenus();
        sheetReturnFocus = returnFocus;
        SetDetailsVisible(false);
        UpdateMainMenuUi();
        MainMenuPanel.IsVisible = true;
        UpdateSheetState();
        UpdateControllerHints();
        if (IsVisible)
        {
            UpdateLayout();
        }

        (MainMenuActionButtons.Children.OfType<Button>().FirstOrDefault(button => button.IsEnabled)
            ?? Control<Button>("SelectRandomGameButton")).Focus(NavigationMethod.Directional);
    }

    private void UpdateMainMenuUi()
    {
        Control<Button>("SelectRandomGameButton").IsEnabled = !busy && games.ItemCount > 0;
    }

    private void CloseMainMenu(bool restoreFocus = true)
    {
        if (SettingsPanel.IsVisible)
        {
            CloseProfileNameEntry();
        }

        MainMenuPanel.IsVisible = false;
        SettingsPanel.IsVisible = false;
        UpdateSheetState();
        UpdateControllerHints();
        if (restoreFocus)
        {
            RestoreSheetFocus();
        }
    }

    private void RestoreSheetFocus()
    {
        var target = sheetReturnFocus;
        sheetReturnFocus = null;
        if (lifetime.IsCancellationRequested)
        {
            return;
        }

        if (target is { IsEffectivelyVisible: true, IsEnabled: true })
        {
            target.Focus();
        }
        else
        {
            games.Focus();
        }
    }

    private void OnSelectRandomGame(object? sender, RoutedEventArgs args)
    {
        var count = model.Rows.Count;
        if (count == 0)
        {
            SetStatus("There are no games to choose from.");
            return;
        }

        var index = Math.Clamp(RandomIndexProvider?.Invoke(count) ?? Random.Shared.Next(count), 0, count - 1);
        var row = model.Rows[index];
        CloseMainMenu(restoreFocus: false);
        SelectInGrid(index);
        UpdateShowcase();
        SetStatus($"Selected {row.Name}.");
    }

    private void OnMainMenuLibraryActions(object? sender, RoutedEventArgs args)
    {
        CloseMainMenu(restoreFocus: false);
        OnLibraryActions(null, new RoutedEventArgs());
    }

    private void OnOpenSettings(object? sender, RoutedEventArgs args)
    {
        if (busy || !MainMenuPanel.IsVisible)
        {
            return;
        }

        MainMenuPanel.IsVisible = false;
        SettingsPanel.IsVisible = true;
        UpdateSheetState();
        UpdateSettingsUi();
        UpdateControllerHints();
        if (IsVisible)
        {
            UpdateLayout();
        }

        ActiveThemeButton().Focus(NavigationMethod.Directional);
    }

    private void OnCloseSettings(object? sender, RoutedEventArgs args) => CloseSettings();

    private void CloseSettings()
    {
        if (!SettingsPanel.IsVisible)
        {
            return;
        }

        CloseProfileNameEntry();
        SettingsPanel.IsVisible = false;
        MainMenuPanel.IsVisible = true;
        UpdateSheetState();
        UpdateMainMenuUi();
        UpdateControllerHints();
        if (IsVisible)
        {
            UpdateLayout();
        }

        Control<Button>("MainMenuSettingsButton").Focus(NavigationMethod.Directional);
    }

    private void ChooseSettingsTheme(FullscreenTheme next)
    {
        if (busy || !SettingsPanel.IsVisible)
        {
            return;
        }

        if (!model.Plugins.SetActiveFullscreenThemeId(next.Id))
        {
            SetStatus("Could not save the fullscreen theme.");
            return;
        }

        ApplyTheme(next, preserveSheets: true);
        ActiveThemeButton().Focus(NavigationMethod.Directional);
    }

    private Button ActiveThemeButton() =>
        ThemeChoice(theme.Id) ?? Control<StackPanel>("SettingsThemeChoices").Children.OfType<Button>().First();

    private void OnToggleShowClock(object? sender, RoutedEventArgs args) =>
        ApplyPreferences(preferences with { ShowClock = !preferences.ShowClock });

    private void OnClockFormatSystem(object? sender, RoutedEventArgs args) =>
        ApplyPreferences(preferences with { ClockFormat = FullscreenClockFormat.System });

    private void OnClockFormatTwelveHour(object? sender, RoutedEventArgs args) =>
        ApplyPreferences(preferences with { ClockFormat = FullscreenClockFormat.TwelveHour });

    private void OnClockFormatTwentyFourHour(object? sender, RoutedEventArgs args) =>
        ApplyPreferences(preferences with { ClockFormat = FullscreenClockFormat.TwentyFourHour });

    private void OnToggleShowHints(object? sender, RoutedEventArgs args) =>
        ApplyPreferences(preferences with { ShowControllerHints = !preferences.ShowControllerHints });

    private void OnToggleShowQuickStats(object? sender, RoutedEventArgs args) =>
        ApplyPreferences(preferences with { ShowQuickStats = !preferences.ShowQuickStats });

    private void OnToggleArtworkAccents(object? sender, RoutedEventArgs args) =>
        ApplyPreferences(preferences with { ArtworkAccentsEnabled = !preferences.ArtworkAccentsEnabled });

    private void ApplyPreferences(FullscreenPreferences next, bool persist = true)
    {
        if (busy)
        {
            return;
        }

        if (persist && !model.Plugins.SetFullscreenPreferences(next))
        {
            SetStatus("Could not save fullscreen settings.");
            UpdateSettingsUi();
            return;
        }

        var previous = preferences;
        preferences = next;
        ApplyAudioPreferences(previous);
        ApplyPreferenceVisibility();
        UpdateSettingsUi();
    }

    private void ApplyPreferenceVisibility()
    {
        var hasShowcase = theme.HasShowcaseChrome;
        Control<TextBlock>("ClockText").IsVisible = hasShowcase && preferences.ShowClock;
        Control<Border>("ControllerHintsBar").IsVisible = hasShowcase && preferences.ShowControllerHints;
        UpdateClock();
        UpdateShowcase();
    }

    private void OnResetSettings(object? sender, RoutedEventArgs args)
    {
        if (busy)
        {
            return;
        }

        ShowConfirmation(
            "Reset fullscreen settings",
            "Reset every fullscreen setting and the theme to their defaults?",
            "Reset defaults",
            () =>
            {
                ApplyResetSettings();
                return Task.CompletedTask;
            });
    }

    private void ApplyResetSettings()
    {
        var preferencesSaved = model.Plugins.SetFullscreenPreferences(FullscreenPreferences.Default);
        var themeSaved = model.Plugins.SetActiveFullscreenThemeId(FullscreenTheme.Grid.Id);
        SetSteamNewsPreference(false);
        SetSteamPlayerCountPreference(false);
        SetOnlineNewsPreference(false);
        var previous = preferences;
        preferences = FullscreenPreferences.Default;
        ApplyAudioPreferences(previous);
        ApplyTheme(FullscreenTheme.Grid, preserveSheets: true);
        ApplyPreferenceVisibility();
        UpdateSettingsUi();
        SetStatus(preferencesSaved && themeSaved
            ? "Fullscreen settings reset to defaults."
            : "Could not save fullscreen settings.");
        ActiveThemeButton().Focus(NavigationMethod.Directional);
    }

    private void OnSwitchToDesktop(object? sender, RoutedEventArgs args)
    {
        if (RefuseWhileGameRunning())
        {
            return;
        }

        CloseMainMenu(restoreFocus: false);
        Close();
    }

    private void OnExitPlaynite(object? sender, RoutedEventArgs args)
    {
        if (trackedLaunch || sessions?.HasActiveSession == true)
        {
            ShowConfirmation(
                "Exit Playnite",
                "A game session is still running. Exit Playnite and end the session?",
                "Exit Playnite",
                async () =>
                {
                    if (sessions is not null)
                    {
                        await sessions.CancelAndWaitActiveSessionAsync();
                    }

                    exitApplicationRequested = true;
                    CloseMainMenu(restoreFocus: false);
                    Close();
                });
            return;
        }

        exitApplicationRequested = true;
        CloseMainMenu(restoreFocus: false);
        Close();
    }

    private bool RefuseWhileGameRunning()
    {
        if (!trackedLaunch)
        {
            return false;
        }

        SetStatus("Finish the running game before leaving fullscreen.");
        return true;
    }

    private void UpdateSettingsUi()
    {
        foreach (var button in Control<StackPanel>("SettingsThemeChoices").Children.OfType<Button>())
        {
            var id = button.Tag as string;
            SetFilterChoiceActive(button, string.Equals(id, theme.Id, StringComparison.Ordinal));
            AutomationProperties.SetName(button, $"Theme: {button.Content}");
        }

        SetToggleState("ShowClockToggle", "Show clock", preferences.ShowClock);
        SetToggleState("ShowHintsToggle", "Show controller hints", preferences.ShowControllerHints);
        SetToggleState("ShowQuickStatsToggle", "Show quick stats", preferences.ShowQuickStats);
        SetToggleState("AccentArtworkToggle", "Artwork accents", preferences.ArtworkAccentsEnabled);
        SetToggleState("SteamNewsToggle", "Online patch notes", IsOnlinePatchNotesEnabled);
        SetToggleState("SteamPlayerCountToggle", "Online player counts", IsOnlinePlayerCountEnabled);
        SetToggleState("OnlineNewsToggle", "Gaming news", IsOnlineNewsEnabled);
        UpdateAudioSettingsUi();
        SetClockFormatChoice("ClockFormatSystemButton", "System", FullscreenClockFormat.System);
        SetClockFormatChoice("ClockFormat12Button", "12-hour", FullscreenClockFormat.TwelveHour);
        SetClockFormatChoice("ClockFormat24Button", "24-hour", FullscreenClockFormat.TwentyFourHour);

        AutomationProperties.SetName(Control<Button>("ResetSettingsButton"), "Reset fullscreen settings to defaults");
        AutomationProperties.SetName(Control<Button>("CloseSettingsButton"), "Back to main menu");
        AutomationProperties.SetName(Control<Button>("SelectRandomGameButton"), "Select random game");
        AutomationProperties.SetName(Control<Button>("MainMenuLibraryActionsButton"), "Library actions");
        AutomationProperties.SetName(Control<Button>("MainMenuSettingsButton"), "Settings");
        AutomationProperties.SetName(Control<Button>("SwitchToDesktopButton"), "Switch to desktop");
        AutomationProperties.SetName(Control<Button>("ExitPlayniteButton"), "Exit Playnite");
        UpdateProfileNameUi();
    }

    private void SetToggleState(string controlName, string label, bool value)
    {
        var button = Control<Button>(controlName);
        button.Content = $"{label}: {(value ? "On" : "Off")}";
        AutomationProperties.SetName(button, (string)button.Content);
    }

    private void SetClockFormatChoice(string controlName, string label, FullscreenClockFormat format)
    {
        var button = Control<Button>(controlName);
        button.Content = label;
        AutomationProperties.SetName(button, $"Clock format: {label}");
        SetFilterChoiceActive(button, preferences.ClockFormat == format);
    }

    private ScrollViewer DetailsScroller => Control<ScrollViewer>("DetailsPanel");

    private bool HasDedicatedDetails => theme.DetailsTemplateKey is not null;

    private bool IsImmersiveDetailsOpen => DetailsScroller.IsVisible && HasDedicatedDetails;

    private Border LibraryActionsPanel => Control<Border>("LibraryActionsMenu");

    private StackPanel LibraryActionButtons => Control<StackPanel>("LibraryPluginActions");

    private Border GameMenuPanel => Control<Border>("GameMenuOverlay");

    private StackPanel GameMenuActionButtons => Control<StackPanel>("GameMenuActions");

    private Border ActionSelectionPanel => Control<Border>("ActionSelectionOverlay");

    private StackPanel ActionSelectionActionButtons => Control<StackPanel>("ActionSelectionButtons");

    private void DismissMenus()
    {
        var hadMenu = SearchControls.IsVisible
            || LibraryActionsPanel.IsVisible
            || GameMenuPanel.IsVisible
            || ActionSelectionPanel.IsVisible
            || MainMenuPanel.IsVisible
            || SettingsPanel.IsVisible
            || NotificationsPanel.IsVisible;
        var hadCaptures = CapturesPanel.IsVisible;
        var hadAchievements = AchievementsPanel.IsVisible;
        var hadNews = NewsOverlayControl.IsVisible;
        SearchTextEntry.Close();
        CloseProfileNameEntry();
        SearchControls.IsVisible = false;
        LibraryActionsPanel.IsVisible = false;
        GameMenuPanel.IsVisible = false;
        GameMenuActionButtons.Children.Clear();
        MainMenuPanel.IsVisible = false;
        SettingsPanel.IsVisible = false;
        if (NotificationsPanel.IsVisible)
        {
            NotificationsPanel.IsVisible = false;
            NotificationRows.Children.Clear();
            notificationsFromMainMenu = false;
        }

        if (QuickAccessPanel.IsVisible || quickAccessRoutes.Count > 0)
        {
            ClearQuickAccessState();
        }

        if (CapturesPanel.IsVisible)
        {
            ClearCapturesState();
        }

        if (AchievementsPanel.IsVisible)
        {
            ClearAchievementsState();
        }

        if (NewsOverlayControl.IsVisible)
        {
            ClearNewsState();
        }

        sheetReturnFocus = null;
        UpdateSheetState();
        ClearActionSelectionState();
        if (hadMenu || hadCaptures || hadAchievements || hadNews)
        {
            UpdateControllerHints();
        }

        if ((hadCaptures || hadAchievements || hadNews) && !lifetime.IsCancellationRequested)
        {
            games.Focus(NavigationMethod.Directional);
        }
    }

    private void UpdateSheetState() =>
        Classes.Set("sheet-open", MainMenuPanel.IsVisible || SettingsPanel.IsVisible
            || NotificationsPanel.IsVisible || QuickAccessPanel.IsVisible || HomePanel.IsVisible
            || SummaryPanel.IsVisible || CapturesPanel.IsVisible || AchievementsPanel.IsVisible
            || NewsOverlayControl.IsVisible);

    private void ClearActionSelectionState()
    {
        ActionSelectionPanel.IsVisible = false;
        ActionSelectionActionButtons.Children.Clear();
        actionSelectionReturnToGameMenu = false;
        actionSelectionRow = null;
        actionSelectionGame = null;
    }

    private void SetDetailsVisible(bool visible, LibraryRow? row = null)
    {
        var immersive = visible && HasDedicatedDetails;
        DetailsScroller.IsVisible = visible;
        if (!visible)
        {
            ResetPatchNotes();
            ResetPlayerCount();
        }

        var detail = visible ? row ?? model.Selected ?? games.SelectedItem as LibraryRow : null;
        Control<ContentControl>("DetailsLayout").DataContext = detail;
        Classes.Set("immersive-details", immersive);
        DetailsScroller.Classes.Set("immersive", immersive);
        Control<TextBlock>("DetailsText").IsVisible = !immersive;
        Control<Button>("DetailsPlayButton").IsVisible = immersive;
        Control<Button>("DetailsBackButton").IsVisible = immersive;
        UpdateTrailerAction(immersive, detail);
        var detailsStatus = Control<TextBlock>("DetailsStatusText");
        detailsStatus.IsVisible = immersive && !string.IsNullOrWhiteSpace(detailsStatus.Text);
        UpdateCapturesActionVisibility();
        UpdateAchievementsActionVisibility();
        UpdateActions();
        UpdateControllerHints();
        if (visible && IsVisible)
        {
            UpdateLayout();
        }
    }

    private void OnLibraryActions(object? sender, RoutedEventArgs args)
    {
        if (busy || LibraryActionsPanel.IsVisible)
        {
            return;
        }

        DismissMenus();
        OpenLibraryActionsPanel();
    }

    private void OpenLibraryActionsPanel()
    {
        SetDetailsVisible(false);
        PopulatePluginActions(LibraryActionButtons, PluginCommandPlacement.LibraryToolbar);
        Control<TextBlock>("NoLibraryActionsText").IsVisible = LibraryActionButtons.Children.Count == 0;
        LibraryActionsPanel.IsVisible = true;
        UpdateControllerHints();
        if (IsVisible)
        {
            UpdateLayout();
        }
        (LibraryActionButtons.Children.FirstOrDefault() ?? Control<Button>("CloseLibraryActionsButton")).Focus();
    }

    private void OnCloseLibraryActions(object? sender, RoutedEventArgs args) => CloseLibraryActions();

    private void CloseLibraryActions()
    {
        var fromQuickAccess = IsQuickAccessTarget(FullscreenRoutes.LibraryActions);
        LibraryActionsPanel.IsVisible = false;
        if (fromQuickAccess)
        {
            ReturnToQuickAccess(FullscreenRoutes.LibraryActions);
            return;
        }

        UpdateSheetState();
        UpdateControllerHints();
        if (!lifetime.IsCancellationRequested)
        {
            games.Focus();
        }
    }

    private async void OnGameMenu(object? sender, RoutedEventArgs args)
    {
        if (busy || GameMenuPanel.IsVisible || ActionSelectionPanel.IsVisible || games.SelectedItem is not LibraryRow row)
        {
            return;
        }

        DismissMenus();
        SetDetailsVisible(false);
        StoredGame? stored = null;
        var loaded = false;
        await StartOperation(
            async () =>
            {
                stored = await model.GetStoredGameAsync(row.Id, lifetime.Token);
                loaded = true;
            },
            () =>
            {
                if (loaded
                    && !lifetime.IsCancellationRequested
                    && games.SelectedItem is LibraryRow current
                    && current.Id == row.Id)
                {
                    OpenGameMenu(current, stored?.Value);
                }
            });
    }

    private void OpenGameMenu(LibraryRow row, Game? game)
    {
        Control<TextBlock>("GameMenuTitle").Text = row.Name;
        Control<TextBlock>("GameMenuSubtitle").Text = $"{row.SourceDisplay} · {row.StatusLabel}";
        var actions = GameMenuActionButtons;
        actions.Children.Clear();

        void AddMenuButton(string label, string tag, Func<Task> onClick)
        {
            var button = new Button { Content = label, Tag = tag };
            button.Classes.Add("overlay-menu-item");
            button.Click += async (_, _) =>
            {
                if (busy || !GameMenuPanel.IsVisible)
                {
                    return;
                }

                await onClick();
            };
            actions.Children.Add(button);
        }

        void AddSyncMenuButton(string label, string tag, Action onClick) =>
            AddMenuButton(label, tag, () =>
            {
                onClick();
                return Task.CompletedTask;
            });

        var canBrowseFileActions = game is not null
            && sessions is not null
            && row.CanBrowseFileActions;
        var fileActions = canBrowseFileActions ? GameLaunchPlanner.FindExecutableFileActions(game!) : [];
        var playFileActions = fileActions.Where(action => action.IsPlayAction).ToList();
        var extraFileActions = fileActions.Where(action => !action.IsPlayAction).Take(8).ToList();

        if (CanPlaySelectedGame())
        {
            if (!row.HasEmulatorPlayAction && playFileActions.Count > 1)
            {
                AddSyncMenuButton("Play…", "game-menu.play-select", () =>
                    OpenActionSelection(row, game!, playFileActions, returnToGameMenu: true));
            }
            else
            {
                AddMenuButton("Play", "game-menu.play", async () =>
                {
                    CloseGameMenu(restoreFocus: false);
                    await PlayAsync();
                });
            }
        }

        for (var index = 0; index < extraFileActions.Count; index++)
        {
            var action = extraFileActions[index];
            AddMenuButton(FormatGameActionLabel(action, $"Action {index + 1}"), $"game-menu.action.{index}", async () =>
            {
                CloseGameMenu(restoreFocus: false);
                await PlayFileActionAsync(row, game!, action);
            });
        }

        AddSyncMenuButton("Game details", "game-menu.details", () =>
        {
            CloseGameMenu(restoreFocus: false);
            OnDetails(null, new RoutedEventArgs());
        });

        AddMenuButton(
            row.Favorite ? "Remove from favorites" : "Add to favorites",
            "game-menu.favorite",
            () => ToggleGameFlagAsync(row, favorite: true));

        AddMenuButton(
            row.Hidden ? "Unhide game" : "Hide game",
            "game-menu.hidden",
            () => ToggleGameFlagAsync(row, favorite: false));

        var pluginCommands = model.Plugins.GetCommands(PluginCommandPlacement.GameContext, activateLazy: true, PluginSurface.Fullscreen);
        foreach (var command in pluginCommands.Where(row.MatchesPluginCommand)
            .OrderBy(command => command.Label, StringComparer.OrdinalIgnoreCase)
            .ThenBy(command => command.Id, StringComparer.Ordinal).Take(16))
        {
            AddMenuButton(command.Label, command.Id, () => RunPluginCommandAsync(command, row, fromGameMenu: true));
        }

        GameMenuPanel.IsVisible = true;
        UpdateControllerHints();
        if (IsVisible)
        {
            UpdateLayout();
        }
        (actions.Children.FirstOrDefault() ?? Control<Button>("CloseGameMenuButton")).Focus(NavigationMethod.Directional);
    }

    private void OnCloseGameMenu(object? sender, RoutedEventArgs args) => CloseGameMenu();

    private void CloseGameMenu(bool restoreFocus = true)
    {
        GameMenuPanel.IsVisible = false;
        GameMenuActionButtons.Children.Clear();
        UpdateControllerHints();
        if (restoreFocus && !lifetime.IsCancellationRequested)
        {
            games.Focus();
        }
    }

    private void OpenActionSelection(LibraryRow row, Game game, IReadOnlyList<GameAction> actions, bool returnToGameMenu)
    {
        GameMenuPanel.IsVisible = false;
        GameMenuActionButtons.Children.Clear();
        actionSelectionReturnToGameMenu = returnToGameMenu;
        actionSelectionRow = row;
        actionSelectionGame = game;
        Control<TextBlock>("ActionSelectionGameName").Text = row.Name;
        var container = ActionSelectionActionButtons;
        container.Children.Clear();
        for (var index = 0; index < actions.Count; index++)
        {
            var action = actions[index];
            var button = new Button
            {
                Content = FormatGameActionLabel(action, $"Play action {index + 1}"),
                Tag = index,
            };
            button.Classes.Add("overlay-menu-item");
            button.Click += async (_, _) =>
            {
                if (busy || !ActionSelectionPanel.IsVisible)
                {
                    return;
                }

                CloseActionSelection(restoreFocus: false, returnToMenu: false);
                await PlayFileActionAsync(row, game, action);
            };
            container.Children.Add(button);
        }

        ActionSelectionPanel.IsVisible = true;
        UpdateControllerHints();
        if (IsVisible)
        {
            UpdateLayout();
        }
        (container.Children.FirstOrDefault() ?? Control<Button>("CloseActionSelectionButton")).Focus(NavigationMethod.Directional);
    }

    private void OnCloseActionSelection(object? sender, RoutedEventArgs args) => CloseActionSelection();

    private void CloseActionSelection(bool restoreFocus = true, bool returnToMenu = true)
    {
        var reopenMenu = returnToMenu && actionSelectionReturnToGameMenu;
        var menuRow = actionSelectionRow;
        var menuGame = actionSelectionGame;
        ClearActionSelectionState();
        if (reopenMenu && menuRow is not null)
        {
            OpenGameMenu(menuRow, menuGame);
            return;
        }

        UpdateControllerHints();
        if (restoreFocus && !lifetime.IsCancellationRequested)
        {
            if (DetailsScroller.IsVisible)
            {
                FocusDetailsEntry();
            }
            else
            {
                games.Focus();
            }
        }
    }

    private async Task ToggleGameFlagAsync(LibraryRow row, bool favorite)
    {
        if (busy || !GameMenuPanel.IsVisible)
        {
            return;
        }

        CloseGameMenu(restoreFocus: false);
        await StartOperation(async () =>
        {
            var result = favorite
                ? await model.ToggleFavoriteAsync(row.Id, lifetime.Token)
                : await model.ToggleHiddenAsync(row.Id, lifetime.Token);
            if (lifetime.IsCancellationRequested)
            {
                return;
            }

            if (!result.Found)
            {
                SetStatus($"Could not update {row.Name}.");
                return;
            }

            PluginLibraryChanged = true;
            ShowPage(row.Id);
            UpdateShowcase();
            SetStatus(favorite
                ? result.NewValue ? $"Added {row.Name} to favorites." : $"Removed {row.Name} from favorites."
                : result.NewValue ? $"Hid {row.Name}." : $"Unhid {row.Name}.");
        }, () =>
        {
            if (!lifetime.IsCancellationRequested)
            {
                games.Focus();
            }
        });
    }

    private static string FormatGameActionLabel(GameAction action, string fallback)
    {
        if (!string.IsNullOrWhiteSpace(action.Name))
        {
            return action.Name.Trim();
        }

        var fileName = Path.GetFileName(action.Path?.Trim() ?? string.Empty);
        return string.IsNullOrWhiteSpace(fileName) ? fallback : fileName;
    }

    private async void OnDetails(object? sender, RoutedEventArgs args)
    {
        if (DetailsScroller.IsVisible)
        {
            Back();
            return;
        }

        if (busy || games.SelectedItem is not LibraryRow row)
        {
            return;
        }

        await OpenDetailsAsync(row);
    }

    private async Task OpenDetailsAsync(LibraryRow row)
    {
        DetailsScroller.Offset = default;
        DismissMenus();
        Control<TextBlock>("DetailsText").Text = row.Name;
        Control<TextBlock>("DetailsStatusText").Text = string.Empty;
        var description = Control<TextBlock>("DetailsDescription");
        description.Text = string.Empty;
        description.IsVisible = false;
        var actions = Control<WrapPanel>("DetailsPluginActions");
        actions.Children.Clear();
        actions.IsVisible = false;
        var badges = Control<WrapPanel>("DetailsPluginBadges");
        badges.Children.Clear();
        badges.IsVisible = false;
        var sections = Control<StackPanel>("DetailsPluginSections");
        sections.Children.Clear();
        sections.IsVisible = false;
        SetDetailsVisible(true, row);
        var anchor = FocusDetailsEntry();
        await StartOperation(
            () => LoadDetailsAsync(row, loadOnlineExtras: true),
            () =>
            {
                if (IsImmersiveDetailsOpen && IsShowingDetails(row.Id))
                {
                    var focused = FocusManager?.GetFocusedElement();
                    if (focused is null || ReferenceEquals(focused, anchor))
                    {
                        FocusDetailsEntry();
                    }
                }
            });
    }

    private bool IsShowingDetails(Guid id) =>
        !lifetime.IsCancellationRequested && DetailsScroller.IsVisible
        && games.SelectedItem is LibraryRow row && row.Id == id;

    private async Task LoadDetailsAsync(LibraryRow row, bool loadOnlineExtras = false)
    {
        ResetCapturesAvailability();
        ResetAchievementsAvailability();
        if (loadOnlineExtras)
        {
            ResetPatchNotes();
        }

        // A launch-return or plugin-refresh reload is not an explicit open; never leave a
        // player-count line whose age text would silently freeze.
        ResetPlayerCount();
        await model.SelectAsync(row, lifetime.Token);
        if (!IsShowingDetails(row.Id) || model.Selected is not { } detail)
        {
            return;
        }

        Control<ContentControl>("DetailsLayout").DataContext = detail;
        Control<TextBlock>("DetailsText").Text = detail.HasUpdateStatus
            ? $"{detail.Name} · {(detail.IsInstalled ? "Installed" : "Not installed")} · {detail.UpdateStatusDetail} · {detail.PlayCountDisplay}"
            : $"{detail.Name} · {(detail.IsInstalled ? "Installed" : "Not installed")} · {detail.PlayCountDisplay}";
        var description = Control<TextBlock>("DetailsDescription");
        var formattedDescription = detail.FormattedDescription;
        description.Text = formattedDescription;
        description.IsVisible = !string.IsNullOrWhiteSpace(formattedDescription);
        var actions = Control<WrapPanel>("DetailsPluginActions");
        PopulatePluginActions(actions, PluginCommandPlacement.GameContext, detail);
        actions.IsVisible = actions.Children.Count > 0;

        var availability = UpdateCapturesAvailabilityAsync(row);
        var achievementAvailability = UpdateAchievementsAvailabilityAsync(row);
        await LoadPluginSlotsAsync(detail);
        await availability;
        await achievementAvailability;
        if (loadOnlineExtras)
        {
            PatchNotesTask = UpdatePatchNotesAsync(row);
            PlayerCountTask = UpdatePlayerCountAsync(row);
        }
    }

    private void PopulatePluginActions(Panel actions, PluginCommandPlacement placement, LibraryRow? game = null)
    {
        actions.Children.Clear();
        var commands = model.Plugins.GetCommands(placement, activateLazy: true, PluginSurface.Fullscreen);
        foreach (var command in commands.Where(command => game is null || game.MatchesPluginCommand(command))
            .OrderBy(command => command.Label, StringComparer.OrdinalIgnoreCase)
            .ThenBy(command => command.Id, StringComparer.Ordinal).Take(32))
        {
            var button = new Button { Content = command.Label, Tag = command.Id };
            button.Click += async (_, _) => await RunPluginCommandAsync(command, game);
            actions.Children.Add(button);
        }
    }

    private async Task RunPluginCommandAsync(PluginCommandDescriptor command, LibraryRow? game, bool fromGameMenu = false)
    {
        if (game is null
            ? !LibraryActionsPanel.IsVisible
            : fromGameMenu
                ? !GameMenuPanel.IsVisible
                : !IsShowingDetails(game.Id))
        {
            return;
        }

        var restoreFocus = game is null || fromGameMenu
            ? null
            : Control<WrapPanel>("DetailsPluginActions").Children.OfType<Button>()
                .FirstOrDefault(button => Equals(button.Tag, command.Id));
        await StartOperation(async () =>
        {
            if (game is null)
            {
                CloseLibraryActions();
            }
            else if (fromGameMenu)
            {
                CloseGameMenu(restoreFocus: false);
            }

            SetStatus($"Running {command.Label}…");
            var context = new PluginCommandContext(game?.Id, Game: game?.ToPluginSnapshot(), DatabasePath: model.DatabasePath);
            var result = await model.Plugins.ExecuteCommandAsync(command.Id, context, PluginSurface.Fullscreen, lifetime.Token);
            PluginLibraryChanged |= result.RefreshLibrary;
            PluginSlotsChanged |= result.RefreshSlots;
            if (game is null && !string.IsNullOrWhiteSpace(result.Message))
            {
                var outcome = result.Succeeded ? $"complete:{result.Message}" : "failed";
                PublishNotification($"library:{command.Id}:{outcome}", result.Message,
                    result.Succeeded ? NotificationType.Info : NotificationType.Error);
            }

            lifetime.Token.ThrowIfCancellationRequested();
            SetStatus(result.Message);

            if (result.RefreshLibrary)
            {
                await model.ReloadCurrentPageAsync(lifetime.Token);
                lifetime.Token.ThrowIfCancellationRequested();
                var selectedId = (games.SelectedItem as LibraryRow)?.Id;
                var wasShowingDetails = !fromGameMenu && game is not null && IsShowingDetails(game.Id);
                ShowPage(selectedId);
                UpdateShowcase();
                if (wasShowingDetails && games.SelectedItem is LibraryRow current && current.Id == game?.Id)
                {
                    SetDetailsVisible(true, current);
                    FocusDetailsEntry();
                    await LoadDetailsAsync(current);
                    restoreFocus = IsShowingDetails(current.Id)
                        ? Control<WrapPanel>("DetailsPluginActions").Children.OfType<Button>()
                            .FirstOrDefault(button => Equals(button.Tag, command.Id))
                        : null;
                }
                else if (game is null || fromGameMenu || wasShowingDetails)
                {
                    restoreFocus = null;
                    games.Focus();
                }
            }
            else if (result.RefreshSlots && !fromGameMenu && game is not null && IsShowingDetails(game.Id))
            {
                await LoadPluginSlotsAsync(game);
            }

            if (result.RefreshSlots && !result.RefreshLibrary && heroStatsRow is { } currentHero)
            {
                UpdateHeroStats(currentHero, refresh: true);
            }
        }, () =>
        {
            if (fromGameMenu)
            {
                if (!lifetime.IsCancellationRequested)
                {
                    games.Focus();
                }
                return;
            }

            if (game is null || !IsShowingDetails(game.Id))
            {
                return;
            }

            if (restoreFocus is { IsEnabled: true, IsEffectivelyVisible: true })
            {
                restoreFocus.Focus();
            }
            else if (IsImmersiveDetailsOpen)
            {
                FocusDetailsEntry();
            }
        });
    }

    private async Task LoadPluginSlotsAsync(LibraryRow game)
    {
        var snapshot = game.ToPluginSnapshot();
        var badges = model.Plugins.ResolveUiSlotAsync(PluginUiSlots.DetailsBadges, snapshot, PluginSurface.Fullscreen, lifetime.Token);
        var sections = model.Plugins.ResolveUiSlotAsync(PluginUiSlots.DetailsSection, snapshot, PluginSurface.Fullscreen, lifetime.Token);
        var slots = await Task.WhenAll(badges, sections);
        if (!IsShowingDetails(game.Id))
        {
            return;
        }

        var badgePanel = Control<WrapPanel>("DetailsPluginBadges");
        badgePanel.Children.Clear();
        foreach (var badge in slots[0].SelectMany(contribution => contribution.Badges ?? []).Take(8))
        {
            var styled = new LibraryPluginBadgeItem(badge.Id, badge.Label, badge.Tone, badge.Tooltip, badge.LinkUrl);
            var label = new TextBlock { Text = badge.Label, Foreground = styled.Foreground, TextWrapping = TextWrapping.Wrap };
            Control control = badge.LinkUrl is { } url
                ? CreatePluginLink(game, label, url)
                : new Border { Child = label, Padding = new Thickness(8, 4) };
            if (control is Button button)
            {
                button.Background = styled.Background;
                button.BorderBrush = styled.BorderBrush;
            }
            else if (control is Border border)
            {
                border.Background = styled.Background;
            }
            ToolTip.SetTip(control, badge.Tooltip);
            badgePanel.Children.Add(control);
        }
        badgePanel.IsVisible = badgePanel.Children.Count > 0;

        var sectionPanel = Control<StackPanel>("DetailsPluginSections");
        sectionPanel.Children.Clear();
        foreach (var section in slots[1].SelectMany(contribution => contribution.Sections ?? []).Take(4))
        {
            var body = new StackPanel { Spacing = 4 };
            body.Children.Add(new TextBlock { Text = section.Title, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });
            if (section.Summary is { } summary)
            {
                body.Children.Add(new TextBlock { Text = summary, TextWrapping = TextWrapping.Wrap });
            }
            foreach (var field in section.Fields ?? [])
            {
                body.Children.Add(new TextBlock { Text = $"{field.Label}: {field.Value}", TextWrapping = TextWrapping.Wrap });
            }
            if (section.LinkUrl is { } url && section.LinkLabel is { } label)
            {
                body.Children.Add(CreatePluginLink(game, new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap }, url));
            }
            sectionPanel.Children.Add(body);
        }
        sectionPanel.IsVisible = sectionPanel.Children.Count > 0;
    }

    private Button CreatePluginLink(LibraryRow game, TextBlock label, string url)
    {
        var link = new Button { Content = label };
        AutomationProperties.SetName(link, label.Text);
        link.Click += async (_, _) =>
        {
            if (IsShowingDetails(game.Id))
            {
                await StartOperation(async () =>
                {
                    var status = await steamPlay.OpenExternalUriAsync(url, httpsOnly: true, label.Text ?? game.Name, lifetime.Token);
                    lifetime.Token.ThrowIfCancellationRequested();
                    SetStatus(status);
                });
            }
        };
        return link;
    }

    private void Back()
    {
        if (AchievementsPanel.IsVisible)
        {
            CloseAchievements();
        }
        else if (NewsOverlayControl.IsVisible)
        {
            CloseNews();
        }
        else if (CapturesPanel.IsVisible)
        {
            CloseCaptures();
        }
        else if (ConfirmationSheet.IsVisible)
        {
            CloseConfirmation();
        }
        else if (SummaryPanel.IsVisible)
        {
            CloseSummary();
        }
        else if (HomePanel.IsVisible)
        {
            CloseHome();
        }
        else if (QuickAccessPanel.IsVisible)
        {
            CloseQuickAccess();
        }
        else if (GameStatusPanel.IsVisible)
        {
            HideGameStatusOverlay(restoreFocus: true);
        }
        else if (NotificationsPanel.IsVisible)
        {
            CloseNotifications();
        }
        else if (ProfileTextEntry.IsOpen)
        {
            ProfileTextEntry.Cancel();
        }
        else if (SettingsPanel.IsVisible)
        {
            CloseSettings();
        }
        else if (MainMenuPanel.IsVisible)
        {
            CloseMainMenu();
        }
        else if (FilterPanel.IsVisible)
        {
            CloseFilter();
        }
        else if (ActionSelectionPanel.IsVisible)
        {
            CloseActionSelection();
        }
        else if (GameMenuPanel.IsVisible)
        {
            CloseGameMenu();
        }
        else if (LibraryActionsPanel.IsVisible)
        {
            CloseLibraryActions();
        }
        else if (SearchTextEntry.IsOpen)
        {
            SearchTextEntry.Cancel();
        }
        else if (DetailsScroller.IsVisible)
        {
            SetDetailsVisible(false);
            games.Focus();
        }
        else if (!trackedLaunch)
        {
            Close();
        }
    }

    private void StartController()
    {
        controller = SdlGamepad.TryOpen();
        var status = Control<TextBlock>("ControllerText");
        status.Text = controller is null ? "SDL3 unavailable. Use keyboard and mouse." : "Connect a controller.";
        if (controller is null)
        {
            return;
        }

        controllerTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(16), DispatcherPriority.Input, Dispatcher);
        controllerTimer.Tick += (_, _) =>
        {
            if (controller is not { } input)
            {
                return;
            }

            input.Poll(button =>
            {
                if (IsActive)
                {
                    HandleController(button);
                }
            });
            if (controller is null)
            {
                return;
            }

            status.Text = input.ConnectedCount > 0
                ? ConfirmationSheet.IsVisible || GameStatusPanel.IsVisible
                    || FilterPanel.IsVisible || ActionSelectionPanel.IsVisible || GameMenuPanel.IsVisible || LibraryActionsPanel.IsVisible
                    || MainMenuPanel.IsVisible || SettingsPanel.IsVisible || QuickAccessPanel.IsVisible
                    || HomePanel.IsVisible || SummaryPanel.IsVisible || CapturesPanel.IsVisible
                    || AchievementsPanel.IsVisible || NewsOverlayControl.IsVisible
                    ? "D-pad Navigate · A Select · B Back"
                    : DetailsScroller.IsVisible
                        ? "Up/Down Scroll · Left/Right Choose action · A Select · B Back"
                        : theme.IsCompact
                            ? "Up/Down Browse · Left/Right Actions · A Select · B Back · LB/RB Jump"
                            : "D-pad Navigate · A Select · B Back · LB/RB Jump"
                : "Connect a controller.";
        };
        controllerTimer.Start();
    }

    private void StartClock()
    {
        StopClock();
        UpdateClock();
        clockTimer = new DispatcherTimer(TimeSpan.FromSeconds(30), DispatcherPriority.Background, Dispatcher);
        clockTimer.Tick += (_, _) => UpdateClock();
        clockTimer.Start();
    }

    private void StopClock()
    {
        clockTimer?.Stop();
        clockTimer = null;
    }

    private void UpdateClock()
    {
        var format = preferences.ClockFormat switch
        {
            FullscreenClockFormat.TwelveHour => "h:mm tt",
            FullscreenClockFormat.TwentyFourHour => "HH:mm",
            _ => "t",
        };
        Control<TextBlock>("ClockText").Text = DateTime.Now.ToString(format, CultureInfo.CurrentCulture);
    }

    private void UpdateControllerHints()
    {
        Control<TextBlock>("ControllerHintText").Text = ConfirmationSheet.IsVisible
            ? "Left / Right: Choose · A / Enter: Confirm · B / Esc: Cancel"
            : CapturesPanel.IsVisible
                ? "D-Pad / Tab: Choose capture · A / Enter: Preview · B / Esc: Back"
            : AchievementsPanel.IsVisible
                ? "D-Pad / Tab: Choose achievement · A / Enter: Details · B / Esc: Back"
            : NewsOverlayControl.IsVisible
                ? "D-Pad / Tab: Choose story · A / Enter: Open in browser · B / Esc: Back"
            : SummaryPanel.IsVisible
                ? "D-Pad / Tab: Choose period · A / Enter: Select · B / Esc: Back"
            : HomePanel.IsVisible
                ? "Left / Right: Choose game · Up / Down: Switch shelf · A / Enter: Details · B / Esc: Back"
            : QuickAccessPanel.IsVisible
                ? "D-Pad / Tab: Choose destination · A / Enter: Open · B / Esc: Back"
            : GameStatusPanel.IsVisible
                ? "Left / Right: Hide overlay or stop game · A / Enter: Select · B / Esc: Hide overlay"
            : NotificationsPanel.IsVisible
            ? "D-Pad / Tab: Choose notification · A / Enter: Dismiss · B / Esc: Back"
            : ProfileTextEntry.IsOpen
                ? "D-Pad: Type · A / Enter: Apply · B / Esc: Cancel"
            : SettingsPanel.IsVisible
                ? "D-Pad / Tab: Choose setting · A / Enter: Change · B / Esc: Back"
            : MainMenuPanel.IsVisible
                ? "D-Pad / Tab: Choose option · A / Enter: Select · B / Esc: Back"
                : FilterPanel.IsVisible
                    ? "D-Pad / Tab: Choose filter or sort · A / Enter: Select · B / Esc: Back"
            : ActionSelectionPanel.IsVisible
                ? "D-Pad / Tab: Choose play action · A / Enter: Launch · B / Esc: Back"
                : GameMenuPanel.IsVisible
                    ? "D-Pad / Tab: Choose option · A / Enter: Select · B / Esc: Close"
                    : LibraryActionsPanel.IsVisible
                        ? "D-Pad / Tab: Choose action · A / Enter: Run · B / Esc: Back"
                        : SearchControls.IsVisible
                            ? "D-Pad: Type · A / Enter: Apply · B / Esc: Cancel"
                            : DetailsScroller.IsVisible
                                ? "Left / Right: Choose action · Up / Down: Scroll · A / Enter: Select · B / Esc: Back"
                                : theme.IsCompact
                                    ? "Up/Down Browse · Left/Right Actions · A / Enter: Play · Q / Guide: Quick access · B / Esc: Back · LB/RB: Jump"
                                    : "D-Pad / Arrows: Browse · LB / RB: Jump · A / Enter: Play · M: Game menu · Q / Guide: Quick access · B / Esc: Exit";
    }

    private void StopController()
    {
        controllerTimer?.Stop();
        controller?.Dispose();
        controller = null;
    }

    internal void HandleController(GamepadButton button)
    {
        if (button == GamepadButton.Back)
        {
            Back();
            return;
        }

        if (AchievementsPanel.IsVisible)
        {
            NavigateAchievements(button);
            return;
        }

        if (NewsOverlayControl.IsVisible)
        {
            NavigateNews(button);
            return;
        }

        if (CapturesPanel.IsVisible)
        {
            NavigateCaptures(button);
            return;
        }

        if (button == GamepadButton.QuickAccess)
        {
            if (QuickAccessPanel.IsVisible)
            {
                CloseQuickAccess();
            }
            else if (CanOpenQuickAccess)
            {
                OpenQuickAccess();
            }
            return;
        }

        if (button == GamepadButton.Start)
        {
            if (QuickAccessPanel.IsVisible)
            {
                return;
            }

            if (SettingsPanel.IsVisible || MainMenuPanel.IsVisible)
            {
                Back();
            }
            else if (trackedLaunch && !GameStatusPanel.IsVisible && !ConfirmationSheet.IsVisible)
            {
                ReopenGameStatusOverlay();
            }
            else
            {
                OpenMainMenu();
            }

            return;
        }

        var focused = FocusManager?.GetFocusedElement();
        if (ConfirmationSheet.IsVisible)
        {
            NavigateOverlayMenu(button, focused, ConfirmationFocusOrder());
            return;
        }

        if (GameStatusPanel.IsVisible)
        {
            NavigateOverlayMenu(button, focused, GameStatusFocusOrder());
            return;
        }

        if (NotificationsPanel.IsVisible)
        {
            NavigateOverlayMenu(button, focused, NotificationFocusOrder());
            return;
        }

        if (ProfileTextEntry.IsOpen)
        {
            ProfileTextEntry.Navigate(button);
            return;
        }

        if (SettingsPanel.IsVisible)
        {
            NavigateSettings(button, focused);
            return;
        }

        if (SummaryPanel.IsVisible)
        {
            // Summary may sit over the Main Menu; it owns controller input while it is shown.
            NavigateSummary(button, focused);
            return;
        }

        if (MainMenuPanel.IsVisible)
        {
            NavigateOverlayMenu(button, focused, [.. MainMenuActionButtons.Children.OfType<Button>()]);
            return;
        }

        if (QuickAccessPanel.IsVisible)
        {
            NavigateOverlayMenu(button, focused, QuickAccessDestinationPanel, QuickAccessCloseButton);
            return;
        }

        if (HomePanel.IsVisible)
        {
            NavigateHome(button, focused);
            return;
        }

        if (FilterPanel.IsVisible)
        {
            NavigateOverlayMenu(button, focused, FilterPanel.GetLogicalDescendants().OfType<Button>().ToArray());
            return;
        }

        if (busy)
        {
            return;
        }

        if (ActionSelectionPanel.IsVisible)
        {
            NavigateOverlayMenu(button, focused, ActionSelectionActionButtons, Control<Button>("CloseActionSelectionButton"));
            return;
        }

        if (GameMenuPanel.IsVisible)
        {
            NavigateOverlayMenu(button, focused, GameMenuActionButtons, Control<Button>("CloseGameMenuButton"));
            return;
        }

        if (LibraryActionsPanel.IsVisible)
        {
            NavigateOverlayMenu(button, focused, LibraryActionButtons, Control<Button>("CloseLibraryActionsButton"));
            return;
        }

        if (SearchTextEntry.IsOpen)
        {
            SearchTextEntry.Navigate(button);
            return;
        }

        if (DetailsScroller.IsVisible)
        {
            NavigateDetails(button, focused);
            return;
        }

        if (ReferenceEquals(focused, Control<Button>("MainMenuButton"))
            && button is GamepadButton.Down or GamepadButton.Right)
        {
            games.Focus();
            return;
        }

        var inGrid = focused is ListBox or ListBoxItem;
        if (button == GamepadButton.Accept)
        {
            ClickControllerButton(inGrid ? Control<Button>("PlayButton") : focused as Button);
        }
        else if (button is GamepadButton.LeftShoulder or GamepadButton.RightShoulder)
        {
            JumpInGrid(button);
            games.Focus();
        }
        else if (!inGrid || !MoveInGrid(button))
        {
            if (theme.IsCompact && button is GamepadButton.Left or GamepadButton.Right)
            {
                MoveFocus(BrowseFocusOrder(), inGrid ? games : focused, button);
            }
            else if (!inGrid || button is GamepadButton.Up or GamepadButton.Down)
            {
                MoveFocus(BrowseFocusOrder(), inGrid ? games : focused, button);
            }
        }
    }

    private Control[] BrowseFocusOrder()
    {
        var detailsCta = Control<Button>("ShowcaseDetailsButton");
        var gameMenuCta = Control<Button>("GameMenuButton");
        var detailsButton = Control<Button>("DetailsButton");
        var exitButton = Control<Button>("ExitButton");
        Control[] order = theme.HasShowcaseChrome
            ? [
                Control<Button>("QuickAccessButton"),
                Control<Button>("NotificationsButton"),
                Control<Button>("MainMenuButton"),
                Control<Button>("InstalledPresetButton"),
                Control<Button>("AllPresetButton"),
                Control<Button>("FavoritesPresetButton"),
                Control<Button>("ThemeButton"),
                Control<Button>("LibraryActionsButton"),
                Control<Button>("SearchButton"),
                Control<Button>("FilterButton"),
                detailsButton,
                exitButton,
                games,
                Control<Button>("PlayButton"),
                .. (detailsCta.IsVisible ? [detailsCta] : Array.Empty<Control>()),
                .. (gameMenuCta.IsVisible ? [gameMenuCta] : Array.Empty<Control>()),
            ]
            : [
                Control<Button>("QuickAccessButton"),
                Control<Button>("NotificationsButton"),
                Control<Button>("MainMenuButton"),
                Control<Button>("ThemeButton"),
                Control<Button>("LibraryActionsButton"),
                Control<Button>("SearchButton"),
                Control<Button>("FilterButton"),
                detailsButton,
                exitButton,
                games,
                Control<Button>("PlayButton"),
                .. (gameMenuCta.IsVisible ? [gameMenuCta] : Array.Empty<Control>()),
            ];

        if (theme.IsCompact)
        {
            // Compact puts Details immediately before the list so Left from a row reaches the
            // selected game's details action and Right reaches Play.
            var detailsIndex = Array.IndexOf(order, detailsButton);
            var exitIndex = Array.IndexOf(order, exitButton);
            if (detailsIndex >= 0 && exitIndex > detailsIndex)
            {
                (order[detailsIndex], order[exitIndex]) = (order[exitIndex], order[detailsIndex]);
            }
        }

        return order;
    }

    private void NavigateOverlayMenu(GamepadButton button, IInputElement? focused, StackPanel items, Button closeButton) =>
        NavigateOverlayMenu(button, focused, [.. items.Children, closeButton]);

    private void NavigateOverlayMenu(GamepadButton button, IInputElement? focused, Control[] order)
    {
        if (button == GamepadButton.Accept && focused is Button action && order.Contains(action))
        {
            ClickControllerButton(action);
        }
        else
        {
            MoveFocus(order, focused, button);
            if (FocusManager?.GetFocusedElement() is Control next && order.Contains(next))
            {
                next.BringIntoView();
            }
        }
    }

    private Button[] GetDetailsButtons()
    {
        var actions = DetailsScroller.GetLogicalDescendants().OfType<Button>().Where(action => action.IsEffectivelyVisible);
        return HasDedicatedDetails
            ? [.. actions]
            : [Control<Button>("DetailsButton"), .. actions];
    }

    private Button? FocusDetailsEntry()
    {
        var target = HasDedicatedDetails
            ? GetDetailsButtons().FirstOrDefault(button => button.IsEnabled)
            : Control<Button>("DetailsButton");
        target?.Focus(NavigationMethod.Directional);
        return target;
    }

    private void NavigateDetails(GamepadButton button, IInputElement? focused)
    {
        var panel = DetailsScroller;
        var order = GetDetailsButtons();
        if (button == GamepadButton.Accept && focused is Button action && order.Contains(action))
        {
            ClickControllerButton(action);
        }
        else if (button is GamepadButton.Up or GamepadButton.Down)
        {
            var offset = button == GamepadButton.Up ? -48 : 48;
            panel.Offset = panel.Offset.WithY(Math.Clamp(panel.Offset.Y + offset, 0, Math.Max(0, panel.Extent.Height - panel.Viewport.Height)));
        }
        else if (button is GamepadButton.Left or GamepadButton.Right)
        {
            MoveFocus(order, focused, button);
            if (FocusManager?.GetFocusedElement() is Control next && next != Control<Button>("DetailsButton"))
            {
                next.BringIntoView();
            }
        }
    }

    private static void ClickControllerButton(Button? button)
    {
        if (button is { IsEnabled: true })
        {
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }
    }

    private static void MoveFocus(Control[] order, IInputElement? focused, GamepadButton button, int columns = 1)
    {
        var offset = button switch
        {
            GamepadButton.Left => -1,
            GamepadButton.Right => 1,
            GamepadButton.Up => -columns,
            GamepadButton.Down => columns,
            _ => 0,
        };
        if (offset == 0)
        {
            return;
        }

        var index = Array.IndexOf(order, focused as Control);
        var next = index < 0
            ? Array.FindIndex(order, control => control.IsEnabled)
            : Math.Clamp(index + offset, 0, order.Length - 1);
        if (index < 0 && next < 0)
        {
            return;
        }
        while (next >= 0 && next < order.Length && !order[next].IsEnabled)
        {
            next += Math.Sign(offset);
        }
        if (next >= 0 && next < order.Length)
        {
            order[next].Focus(NavigationMethod.Directional);
        }
    }

    private void SetStatus(string status)
    {
        this.FindControl<TextBlock>("StatusText")!.Text = status;
        var detailsStatus = Control<TextBlock>("DetailsStatusText");
        detailsStatus.Text = status;
        detailsStatus.IsVisible = IsImmersiveDetailsOpen && !string.IsNullOrWhiteSpace(status);
    }
}
