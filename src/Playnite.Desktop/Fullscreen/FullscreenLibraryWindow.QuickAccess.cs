using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Playnite.Desktop.Shell;
using Playnite.Platform.Sessions;

namespace Playnite.Desktop.Fullscreen;

/// <summary>Stable host-owned route IDs used by the fullscreen route stack.</summary>
internal static class FullscreenRoutes
{
    public const string Home = "fullscreen.home";
    public const string News = "fullscreen.news";
    public const string NowPlaying = "fullscreen.nowPlaying";
    public const string Notifications = "fullscreen.notifications";
    public const string LibraryActions = "fullscreen.libraryActions";
}

/// <summary>A host-owned Quick Access destination in its presentation order.</summary>
internal sealed record FullscreenQuickAccessDestination(string RouteId, string Label);

public sealed partial class FullscreenLibraryWindow
{
    private static readonly FullscreenQuickAccessDestination[] QuickAccessDestinationOrder =
    [
        new(FullscreenRoutes.Home, "Home"),
        new(FullscreenRoutes.News, "News"),
        new(FullscreenRoutes.NowPlaying, "Now Playing"),
        new(FullscreenRoutes.Notifications, "Notifications"),
        new(FullscreenRoutes.LibraryActions, "Library Actions"),
    ];

    private readonly List<string> quickAccessRoutes = [];
    private Control? quickAccessReturnFocus;
    private Guid? quickAccessReturnGame;
    private string? quickAccessRowSignature;

    private Border QuickAccessPanel => Control<Border>("QuickAccessOverlay");

    private StackPanel QuickAccessDestinationPanel => Control<StackPanel>("QuickAccessDestinations");

    private Button QuickAccessCloseButton => Control<Button>("CloseQuickAccessButton");

    /// <summary>Gets the open host-owned route stack, bottom first.</summary>
    internal IReadOnlyList<string> QuickAccessRouteStack => quickAccessRoutes;

    /// <summary>Gets whether a tracked session that can open Game status is still running.</summary>
    private bool HasQuickAccessNowPlaying =>
        sessions?.CurrentSession is { } session
        && IsLiveSessionState(session.State)
        && model.Rows.Any(row => row.Id == session.GameId);

    private bool IsQuickAccessDestinationAvailable(string routeId) => routeId switch
    {
        FullscreenRoutes.Home => !busy,
        // The News row exists only while the opt-in fixed feed and its provider are available.
        FullscreenRoutes.News => IsOnlineNewsEnabled && HasOnlineNewsProvider,
        FullscreenRoutes.NowPlaying => HasQuickAccessNowPlaying,
        FullscreenRoutes.Notifications => true,
        // The top-bar Library actions entry is disabled while an operation or tracked
        // session owns the operation slot, so do not offer a target that is inert.
        FullscreenRoutes.LibraryActions => !busy,
        _ => false,
    };

    private bool IsQuickAccessTarget(string routeId) =>
        quickAccessRoutes.Count > 0 && quickAccessRoutes[^1] == routeId;

    /// <summary>Gets whether Quick Access may open without disturbing another sheet or operation.</summary>
    private bool CanOpenQuickAccess =>
        !QuickAccessPanel.IsVisible
        && !SearchControls.IsVisible && !LibraryActionsPanel.IsVisible
        && !GameMenuPanel.IsVisible && !ActionSelectionPanel.IsVisible
        && !FilterPanel.IsVisible && !MainMenuPanel.IsVisible && !SettingsPanel.IsVisible
        && !NotificationsPanel.IsVisible && !GameStatusPanel.IsVisible && !ConfirmationSheet.IsVisible
        && !HomePanel.IsVisible && !SummaryPanel.IsVisible && !CapturesPanel.IsVisible
        && !AchievementsPanel.IsVisible && !NewsOverlayControl.IsVisible
        && (!busy || sessions?.HasActiveSession == true);

    private void ToggleQuickAccess()
    {
        if (QuickAccessPanel.IsVisible)
        {
            CloseQuickAccess();
        }
        else
        {
            OpenQuickAccess();
        }
    }

    private void OnOpenQuickAccess(object? sender, RoutedEventArgs args) => OpenQuickAccess();

    private void OpenQuickAccess()
    {
        if (!CanOpenQuickAccess)
        {
            return;
        }

        var returnFocus = FocusManager?.GetFocusedElement() as Control;
        DismissMenus();
        SetDetailsVisible(false);
        quickAccessReturnFocus = returnFocus ?? games;
        quickAccessReturnGame = (games.SelectedItem as LibraryRow)?.Id;
        quickAccessRoutes.Clear();
        ShowQuickAccessPanel(focusRouteId: null);
    }

    private void OnCloseQuickAccess(object? sender, RoutedEventArgs args) => CloseQuickAccess();

    private void CloseQuickAccess()
    {
        if (!QuickAccessPanel.IsVisible && quickAccessRoutes.Count == 0)
        {
            return;
        }

        QuickAccessPanel.IsVisible = false;
        QuickAccessDestinationPanel.Children.Clear();
        quickAccessRoutes.Clear();
        quickAccessRowSignature = null;
        UpdateSheetState();
        UpdateControllerHints();
        RestoreLibrarySelection(quickAccessReturnGame);
        var target = quickAccessReturnFocus;
        quickAccessReturnFocus = null;
        quickAccessReturnGame = null;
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

        UpdateActions();
    }

    private void ShowQuickAccessPanel(string? focusRouteId)
    {
        if (fullscreenClosed || lifetime.IsCancellationRequested)
        {
            return;
        }

        RefreshQuickAccessRows(focusRouteId);
        QuickAccessPanel.IsVisible = true;
        UpdateSheetState();
        UpdateControllerHints();
        if (IsVisible)
        {
            UpdateLayout();
        }

        var rows = QuickAccessDestinationPanel.Children.OfType<Button>().ToArray();
        var target = rows.FirstOrDefault(button => Equals(button.Tag, focusRouteId))
            ?? rows.FirstOrDefault(button => button.IsEnabled)
            ?? QuickAccessCloseButton;
        target.Focus(NavigationMethod.Directional);
        target.BringIntoView();
    }

    private void RefreshQuickAccessRows(string? focusRouteId = null)
    {
        var focusedId = focusRouteId ?? (FocusManager?.GetFocusedElement() as Button)?.Tag as string;
        var rows = QuickAccessDestinationOrder
            .Where(destination => IsQuickAccessDestinationAvailable(destination.RouteId))
            .Select(destination => (destination.RouteId, Label: QuickAccessRowLabel(destination.RouteId)))
            .ToArray();
        var signature = string.Join('\n', rows.Select(row => $"{row.RouteId}\t{row.Label}"));
        if (string.Equals(signature, quickAccessRowSignature, StringComparison.Ordinal))
        {
            return;
        }

        quickAccessRowSignature = signature;
        QuickAccessDestinationPanel.Children.Clear();
        foreach (var (routeId, label) in rows)
        {
            var button = new Button
            {
                Content = label,
                Tag = routeId,
                Classes = { "secondary-cta", "overlay-menu-item" },
            };
            AutomationProperties.SetName(button, QuickAccessRowAutomationName(routeId, label));
            button.Click += (_, _) => OpenQuickAccessDestination(routeId);
            QuickAccessDestinationPanel.Children.Add(button);
        }

        if (!QuickAccessPanel.IsVisible || focusedId is null)
        {
            return;
        }

        var restored = QuickAccessDestinationPanel.Children.OfType<Button>()
            .FirstOrDefault(button => Equals(button.Tag, focusedId))
            ?? QuickAccessDestinationPanel.Children.OfType<Button>().FirstOrDefault(button => button.IsEnabled);
        if (restored is not null)
        {
            restored.Focus(NavigationMethod.Directional);
            restored.BringIntoView();
        }
    }

    private string QuickAccessRowLabel(string routeId) => routeId switch
    {
        FullscreenRoutes.Notifications => notifications.Messages.Count == 0
            ? "Notifications"
            : $"Notifications, {notifications.Messages.Count} unread",
        _ => QuickAccessDestinationOrder.First(destination => destination.RouteId == routeId).Label,
    };

    private string QuickAccessRowAutomationName(string routeId, string label) => routeId switch
    {
        FullscreenRoutes.Home => $"{label}. Open Home",
        FullscreenRoutes.News => $"{label}. Open gaming news",
        FullscreenRoutes.NowPlaying => $"{label}. Open game status",
        FullscreenRoutes.Notifications => $"{label}. Open notifications",
        FullscreenRoutes.LibraryActions => $"{label}. Open library actions",
        _ => label,
    };

    private void OpenQuickAccessDestination(string routeId)
    {
        if (!QuickAccessPanel.IsVisible || quickAccessRoutes.Contains(routeId))
        {
            return;
        }

        if (!IsQuickAccessDestinationAvailable(routeId))
        {
            // The target vanished after the row was rendered; rebuild and keep focus on
            // a destination that still exists instead of activating a dead row.
            RefreshQuickAccessRows();
            return;
        }

        quickAccessRoutes.Add(routeId);
        QuickAccessPanel.IsVisible = false;
        switch (routeId)
        {
            case FullscreenRoutes.Home:
                _ = OpenHomeFromQuickAccessAsync();
                break;
            case FullscreenRoutes.News:
                if (!OpenNewsFromQuickAccess())
                {
                    AbandonQuickAccessRoute(routeId);
                    return;
                }

                break;
            case FullscreenRoutes.NowPlaying:
                if (!OpenNowPlayingFromQuickAccess())
                {
                    AbandonQuickAccessRoute(routeId);
                    return;
                }

                break;
            case FullscreenRoutes.Notifications:
                OpenNotifications(fromMainMenu: false, returnFocus: null, fromQuickAccess: true);
                break;
            case FullscreenRoutes.LibraryActions:
                OpenLibraryActionsPanel();
                if (!LibraryActionsPanel.IsVisible)
                {
                    AbandonQuickAccessRoute(routeId);
                    return;
                }

                break;
            default:
                AbandonQuickAccessRoute(routeId);
                return;
        }

        UpdateSheetState();
        UpdateControllerHints();
    }

    private bool OpenNowPlayingFromQuickAccess()
    {
        if (sessions?.CurrentSession is not { } session
            || !IsLiveSessionState(session.State)
            || model.Rows.FirstOrDefault(row => row.Id == session.GameId) is not { } row
            || GameStatusPanel.IsVisible
            || ConfirmationSheet.IsVisible)
        {
            return false;
        }

        var isPlayAction = gameStatusGameId == session.GameId ? gameStatusIsPlayAction : true;
        ShowGameStatusOverlay(row, isPlayAction, fromQuickAccess: true);
        return GameStatusPanel.IsVisible;
    }

    private void AbandonQuickAccessRoute(string routeId)
    {
        quickAccessRoutes.Remove(routeId);
        ShowQuickAccessPanel(routeId);
    }

    /// <summary>Reopens Quick Access after its target closed, restoring the invoking row.</summary>
    private void ReturnToQuickAccess(string routeId)
    {
        // This slice has no nested targets, so one pop empties the stack.
        if (quickAccessRoutes.Count > 0 && quickAccessRoutes[^1] == routeId)
        {
            quickAccessRoutes.RemoveAt(quickAccessRoutes.Count - 1);
        }
        else
        {
            quickAccessRoutes.Clear();
        }

        ShowQuickAccessPanel(routeId);
    }

    private void ClearQuickAccessState()
    {
        var focused = FocusManager?.GetFocusedElement();
        var restoreLibraryFocus = QuickAccessPanel.IsVisible
            && focused is Control control
            && (ReferenceEquals(control, QuickAccessCloseButton)
                || QuickAccessDestinationPanel.Children.Contains(control));
        var returnGame = quickAccessReturnGame;
        QuickAccessPanel.IsVisible = false;
        QuickAccessDestinationPanel.Children.Clear();
        quickAccessRoutes.Clear();
        quickAccessRowSignature = null;
        quickAccessReturnFocus = null;
        quickAccessReturnGame = null;
        if (restoreLibraryFocus && !fullscreenClosed && !lifetime.IsCancellationRequested)
        {
            RestoreLibrarySelection(returnGame);
            UpdateSheetState();
            games.Focus(NavigationMethod.Directional);
        }
    }

    private void RestoreLibrarySelection(Guid? gameId)
    {
        if (gameId is not Guid id)
        {
            return;
        }

        var index = -1;
        for (var i = 0; i < model.Rows.Count; i++)
        {
            if (model.Rows[i].Id == id)
            {
                index = i;
                break;
            }
        }

        if (index < 0)
        {
            return;
        }

        games.SelectedIndex = index;
        games.ScrollIntoView(index);
        UpdateLibraryCount();
        UpdateShowcase();
    }

    private void RefreshQuickAccessAfterNotificationChange()
    {
        if (QuickAccessPanel.IsVisible)
        {
            RefreshQuickAccessRows();
        }
    }
}
