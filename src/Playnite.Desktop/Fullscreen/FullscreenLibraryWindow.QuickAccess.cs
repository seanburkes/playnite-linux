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

    /// <summary>Gets whether the tracked session this window launched is still running.</summary>
    private bool HasQuickAccessNowPlaying =>
        sessions?.CurrentSession is { } session
        && session.State is not GameSessionState.Stopped
            and not GameSessionState.Cancelled
            and not GameSessionState.Failed
        && returnGame == session.GameId
        && model.Rows.Any(row => row.Id == session.GameId);

    private bool IsQuickAccessDestinationAvailable(string routeId) => routeId switch
    {
        FullscreenRoutes.NowPlaying => HasQuickAccessNowPlaying,
        FullscreenRoutes.Notifications => true,
        FullscreenRoutes.LibraryActions => true,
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
        && !DetailsScroller.IsVisible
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
        FullscreenRoutes.Notifications => $"Notifications, {notifications.Messages.Count} unread",
        _ => QuickAccessDestinationOrder.First(destination => destination.RouteId == routeId).Label,
    };

    private string QuickAccessRowAutomationName(string routeId, string label) => routeId switch
    {
        FullscreenRoutes.NowPlaying => $"{label}. Open game status",
        FullscreenRoutes.Notifications => $"{label}. Open notifications",
        FullscreenRoutes.LibraryActions => $"{label}. Open library actions",
        _ => label,
    };

    private void OpenQuickAccessDestination(string routeId)
    {
        if (!QuickAccessPanel.IsVisible || quickAccessRoutes.Contains(routeId)
            || !IsQuickAccessDestinationAvailable(routeId))
        {
            return;
        }

        quickAccessRoutes.Add(routeId);
        QuickAccessPanel.IsVisible = false;
        switch (routeId)
        {
            case FullscreenRoutes.NowPlaying:
                if (!ReopenGameStatusOverlay(fromQuickAccess: true))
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

    private void AbandonQuickAccessRoute(string routeId)
    {
        quickAccessRoutes.Remove(routeId);
        ShowQuickAccessPanel(routeId);
    }

    /// <summary>Reopens Quick Access after its target closed, restoring the invoking row.</summary>
    private void ReturnToQuickAccess(string routeId)
    {
        // This slice has no nested targets; drop the whole route so the stack never goes stale.
        quickAccessRoutes.Clear();
        ShowQuickAccessPanel(routeId);
    }

    private void ClearQuickAccessState()
    {
        QuickAccessPanel.IsVisible = false;
        QuickAccessDestinationPanel.Children.Clear();
        quickAccessRoutes.Clear();
        quickAccessRowSignature = null;
        quickAccessReturnFocus = null;
        quickAccessReturnGame = null;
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
