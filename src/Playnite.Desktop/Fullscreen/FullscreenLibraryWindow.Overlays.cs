using System.Globalization;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Playnite.Desktop.Shell;
using Playnite.Platform.Sessions;

namespace Playnite.Desktop.Fullscreen;

public sealed partial class FullscreenLibraryWindow
{
    private FullscreenArtwork? gameStatusCover;
    private DispatcherTimer? gameStatusTimer;
    private TimeSpan gameStatusElapsedBase;
    private long gameStatusElapsedStamp;
    private bool gameStatusElapsedCounting;
    private bool gameStatusStopPending;
    private Guid? gameStatusGameId;
    private bool gameStatusIsPlayAction = true;
    private bool gameStatusStopRetry;
    private int gameStatusStopGeneration;
    private Control? gameStatusReturnFocus;
    private Func<Task>? confirmationAction;
    private Control? confirmationReturnFocus;

    private Border GameStatusPanel => Control<Border>("GameStatusOverlay");

    private Border ConfirmationSheet => Control<Border>("ConfirmationOverlay");

    private Button HideOverlayButton => Control<Button>("GameStatusHideButton");

    private Button StopGameButton => Control<Button>("GameStatusStopButton");

    private Button CancelConfirmationButton => Control<Button>("ConfirmationCancelButton");

    private Button ConfirmConfirmationButton => Control<Button>("ConfirmationConfirmButton");

    /// <summary>Gets the pending manual stop requested from the game status overlay.</summary>
    internal Task StopTask { get; private set; } = Task.CompletedTask;

    private Control[] GameStatusFocusOrder() => [HideOverlayButton, StopGameButton];

    private Control[] ConfirmationFocusOrder() => [CancelConfirmationButton, ConfirmConfirmationButton];

    private void ShowGameStatusOverlay(LibraryRow row, bool isPlayAction, bool fromQuickAccess = false)
    {
        if (fullscreenClosed || lifetime.IsCancellationRequested)
        {
            return;
        }

        gameStatusReturnFocus = fromQuickAccess
            ? null
            : FocusManager?.GetFocusedElement() as Control ?? games;
        gameStatusGameId = row.Id;
        gameStatusIsPlayAction = isPlayAction;
        gameStatusStopPending = false;
        gameStatusStopRetry = false;
        SetStopButtonState("Stop game", enabled: true);
        Control<TextBlock>("GameStatusSectionLabel").Text = isPlayAction ? "NOW PLAYING" : "RUNNING ACTION";
        Control<TextBlock>("GameStatusTitle").Text = row.Name;
        AutomationProperties.SetName(Control<TextBlock>("GameStatusTitle"), $"Now running: {row.Name}");
        Control<TextBlock>("GameStatusCoverFallback").Text = row.Name;
        GameStatusPanel.IsVisible = true;
        if (sessions?.CurrentSession is { } active)
        {
            UpdateGameStatus(active);
        }
        else
        {
            SetGameStatusState("Starting…", TimeSpan.Zero);
        }

        UpdateActions();
        UpdateControllerHints();
        if (IsVisible)
        {
            UpdateLayout();
        }

        gameStatusCover ??= new FullscreenArtwork(Control<Image>("GameStatusCover"), ArtworkLoader, ArtworkSlot.Cover, 360);
        _ = gameStatusCover.ShowAsync(row);
        StartGameStatusTimer();
        HideOverlayButton.Focus(NavigationMethod.Directional);
    }

    private bool ReopenGameStatusOverlay(bool fromQuickAccess = false)
    {
        var id = sessions?.CurrentSession is { } current && IsLiveSessionState(current.State)
            ? current.GameId
            : returnGame;
        if (GameStatusPanel.IsVisible
            || ConfirmationSheet.IsVisible
            || id is not Guid gameId
            || model.Rows.FirstOrDefault(row => row.Id == gameId) is not { } row)
        {
            return false;
        }

        var isPlayAction = gameStatusGameId == gameId ? gameStatusIsPlayAction : true;
        ShowGameStatusOverlay(row, isPlayAction, fromQuickAccess: fromQuickAccess);
        return GameStatusPanel.IsVisible;
    }

    private static bool IsLiveSessionState(GameSessionState state) =>
        state is not (GameSessionState.Stopped or GameSessionState.Cancelled or GameSessionState.Failed);

    private void UpdateGameStatus(ActiveGameSession session)
    {
        if (!GameStatusPanel.IsVisible)
        {
            return;
        }

        var terminal = session.State is GameSessionState.Stopped or GameSessionState.Cancelled or GameSessionState.Failed;
        SetGameStatusState(gameStatusStopPending && !terminal
            ? "Stopping…"
            : session.State switch
            {
                GameSessionState.Starting => "Starting…",
                GameSessionState.Running when session.IsDegraded => "Running (degraded)",
                GameSessionState.Running => "Running…",
                GameSessionState.Stopping => "Stopping…",
                GameSessionState.Stopped => "Stopped",
                GameSessionState.Cancelled => "Stopped",
                GameSessionState.Failed => "Session failed",
                _ => session.State.ToString(),
            },
            session.ElapsedPlaytime,
            countElapsed: !gameStatusStopPending && session.State == GameSessionState.Running);

        if (gameStatusStopRetry && session.State == GameSessionState.Running)
        {
            gameStatusStopRetry = false;
            StopTask = StopGameSessionAsync(gameStatusStopGeneration);
        }
    }

    private void SetGameStatusState(string state, TimeSpan elapsed, bool countElapsed = false)
    {
        var stateText = Control<TextBlock>("GameStatusState");
        stateText.Text = state;
        AutomationProperties.SetName(stateText, $"Game status: {state}");
        gameStatusElapsedBase = elapsed;
        gameStatusElapsedStamp = Environment.TickCount64;
        gameStatusElapsedCounting = countElapsed;
        Control<TextBlock>("GameStatusElapsed").Text = $"Played {FormatElapsed(elapsed)}";
    }

    private static string FormatElapsed(TimeSpan elapsed)
    {
        var bounded = elapsed < TimeSpan.Zero ? TimeSpan.Zero : elapsed;
        return bounded >= TimeSpan.FromHours(1)
            ? string.Create(CultureInfo.InvariantCulture, $"{(long)bounded.TotalHours}:{bounded.Minutes:D2}:{bounded.Seconds:D2}")
            : string.Create(CultureInfo.InvariantCulture, $"{bounded.Minutes}:{bounded.Seconds:D2}");
    }

    private void StartGameStatusTimer()
    {
        StopGameStatusTimer();
        gameStatusTimer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, Dispatcher);
        gameStatusTimer.Tick += (_, _) => RefreshGameStatusElapsed();
        gameStatusTimer.Start();
    }

    private void StopGameStatusTimer()
    {
        gameStatusTimer?.Stop();
        gameStatusTimer = null;
    }

    private void RefreshGameStatusElapsed()
    {
        if (!GameStatusPanel.IsVisible || !gameStatusElapsedCounting)
        {
            return;
        }

        var sinceUpdate = TimeSpan.FromMilliseconds(Math.Max(0, Environment.TickCount64 - gameStatusElapsedStamp));
        Control<TextBlock>("GameStatusElapsed").Text = $"Played {FormatElapsed(gameStatusElapsedBase + sinceUpdate)}";
    }

    private void HideGameStatusOverlay(bool restoreFocus, bool returnToQuickAccess = true)
    {
        var wasVisible = GameStatusPanel.IsVisible;
        var fromQuickAccess = IsQuickAccessTarget(FullscreenRoutes.NowPlaying);
        GameStatusPanel.IsVisible = false;
        gameStatusStopPending = false;
        gameStatusStopRetry = false;
        gameStatusElapsedCounting = false;
        StopGameStatusTimer();
        gameStatusCover?.Dispose();
        gameStatusCover = null;
        UpdateActions();
        if (!wasVisible && !fromQuickAccess)
        {
            return;
        }

        UpdateControllerHints();
        if (fromQuickAccess)
        {
            gameStatusReturnFocus = null;
            if (!fullscreenClosed && !lifetime.IsCancellationRequested)
            {
                if (returnToQuickAccess)
                {
                    ReturnToQuickAccess(FullscreenRoutes.NowPlaying);
                }
                else
                {
                    // The target disappeared without a Back; drop the route instead of
                    // leaving Quick Access pointed at a session that no longer exists.
                    CloseQuickAccess();
                }
            }

            return;
        }

        if (restoreFocus)
        {
            RestoreGameStatusFocus();
        }
    }

    private void RestoreGameStatusFocus()
    {
        var target = gameStatusReturnFocus;
        gameStatusReturnFocus = null;
        if (fullscreenClosed || lifetime.IsCancellationRequested || ConfirmationSheet.IsVisible)
        {
            return;
        }

        if (target is { IsEffectivelyVisible: true, IsEnabled: true })
        {
            target.Focus(NavigationMethod.Directional);
        }
        else
        {
            games.Focus(NavigationMethod.Directional);
        }
    }

    private void OnHideGameStatus(object? sender, RoutedEventArgs args) => HideGameStatusOverlay(restoreFocus: true);

    private void SetStopButtonState(string label, bool enabled)
    {
        StopGameButton.Content = label;
        StopGameButton.IsEnabled = enabled;
        AutomationProperties.SetName(StopGameButton, label);
    }

    private async void OnStopGame(object? sender, RoutedEventArgs args)
    {
        if (gameStatusStopPending || !GameStatusPanel.IsVisible || sessions is null || fullscreenClosed)
        {
            return;
        }

        gameStatusStopPending = true;
        gameStatusStopRetry = false;
        SetStopButtonState("Stopping…", enabled: false);
        SetGameStatusState("Stopping…", sessions.CurrentSession?.ElapsedPlaytime ?? TimeSpan.Zero);
        var generation = ++gameStatusStopGeneration;
        var task = StopGameSessionAsync(generation);
        StopTask = task;
        await task;
    }

    private async Task StopGameSessionAsync(int generation)
    {
        try
        {
            if (sessions is null)
            {
                HideGameStatusOverlay(restoreFocus: true, returnToQuickAccess: false);
                return;
            }

            if (await sessions.StopActiveSessionAsync(CancellationToken.None))
            {
                return;
            }

            // The manager has no tracker yet while the process is still spawning; keep the request
            // pending and retry once the session reports Running instead of hiding the only stop control.
            if (sessions.HasActiveSession)
            {
                if (generation == gameStatusStopGeneration)
                {
                    gameStatusStopRetry = true;
                }

                return;
            }

            if (generation == gameStatusStopGeneration && !fullscreenClosed)
            {
                SetStatus("The game session already ended.");
                HideGameStatusOverlay(restoreFocus: true, returnToQuickAccess: false);
            }
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"Fullscreen stop failed ({exception.GetType().Name}).");
            if (!fullscreenClosed && generation == gameStatusStopGeneration)
            {
                SetStatus("Could not stop the game.");
                gameStatusStopPending = false;
                gameStatusStopRetry = false;
                SetStopButtonState("Stop game", enabled: true);
            }
        }
    }

    private void ShowConfirmation(string title, string message, string confirmLabel, Func<Task> confirm)
    {
        if (fullscreenClosed || confirmationAction is not null || ConfirmationSheet.IsVisible)
        {
            return;
        }

        confirmationReturnFocus = FocusManager?.GetFocusedElement() as Control;
        confirmationAction = confirm;
        Control<TextBlock>("ConfirmationTitle").Text = title;
        AutomationProperties.SetName(ConfirmationSheet, title);
        Control<TextBlock>("ConfirmationMessage").Text = message;
        ConfirmConfirmationButton.Content = confirmLabel;
        AutomationProperties.SetName(ConfirmConfirmationButton, confirmLabel);
        ConfirmationSheet.IsVisible = true;
        UpdateControllerHints();
        if (IsVisible)
        {
            UpdateLayout();
        }

        CancelConfirmationButton.Focus(NavigationMethod.Directional);
    }

    private void OnCancelConfirmation(object? sender, RoutedEventArgs args) => CloseConfirmation();

    private void CloseConfirmation()
    {
        if (!ConfirmationSheet.IsVisible)
        {
            return;
        }

        ConfirmationSheet.IsVisible = false;
        confirmationAction = null;
        UpdateControllerHints();
        var target = confirmationReturnFocus;
        confirmationReturnFocus = null;
        if (fullscreenClosed || lifetime.IsCancellationRequested)
        {
            return;
        }

        if (target is { IsEffectivelyVisible: true, IsEnabled: true })
        {
            target.Focus(NavigationMethod.Directional);
        }
        else
        {
            games.Focus(NavigationMethod.Directional);
        }
    }

    private async void OnConfirmAction(object? sender, RoutedEventArgs args)
    {
        if (!ConfirmationSheet.IsVisible || confirmationAction is not { } confirm)
        {
            return;
        }

        var returnFocus = confirmationReturnFocus;
        ConfirmationSheet.IsVisible = false;
        confirmationAction = null;
        confirmationReturnFocus = null;
        UpdateControllerHints();
        await confirm();

        // A confirm action that does not move focus itself must not leave it on the hidden dialog.
        if (fullscreenClosed || lifetime.IsCancellationRequested)
        {
            return;
        }

        var focused = FocusManager?.GetFocusedElement();
        if ((focused is null || ReferenceEquals(focused, ConfirmConfirmationButton)
                || ReferenceEquals(focused, CancelConfirmationButton))
            && returnFocus is { IsEffectivelyVisible: true, IsEnabled: true })
        {
            returnFocus.Focus(NavigationMethod.Directional);
        }
    }
}
