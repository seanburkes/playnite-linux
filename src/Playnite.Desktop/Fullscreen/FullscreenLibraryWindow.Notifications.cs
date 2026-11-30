using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Playnite.SDK;

namespace Playnite.Desktop.Fullscreen;

public sealed partial class FullscreenLibraryWindow
{
    private readonly INotificationsAPI notifications;
    private HashSet<NotificationMessage> displayedNotifications = new(ReferenceEqualityComparer.Instance);
    private int pluginDiagnosticsRead;
    private bool notificationsFromMainMenu;
    private bool fullscreenClosed;

    private Border NotificationsPanel => Control<Border>("NotificationsOverlay");
    private StackPanel NotificationRows => Control<StackPanel>("NotificationsList");
    private Button DismissAllButton => Control<Button>("DismissAllNotificationsButton");
    private Button NotificationsCloseButton => Control<Button>("CloseNotificationsButton");

    private void OnNotificationsChanged(object? sender, EventArgs args)
    {
        if (Dispatcher.CheckAccess())
        {
            UpdateNotifications();
        }
        else
        {
            Dispatcher.Post(() => UpdateNotifications());
        }
    }

    private void UpdateNotifications(bool announce = true)
    {
        if (fullscreenClosed)
        {
            return;
        }

        var messages = notifications.Messages;
        var count = messages.Count;
        Control<StackPanel>("NotificationsBadge").IsVisible = count > 0;
        Control<TextBlock>("NotificationsCountText").Text = count.ToString();
        AutomationProperties.SetName(Control<Button>("NotificationsButton"),
            count == 0 ? "Notifications" : $"Notifications, {count} unread");

        if (announce)
        {
            foreach (var message in messages)
            {
                if (!displayedNotifications.Contains(message))
                {
                    SetStatus(message.Text);
                }
            }
        }

        displayedNotifications = new HashSet<NotificationMessage>(messages, ReferenceEqualityComparer.Instance);
        if (NotificationsPanel.IsVisible)
        {
            UpdateNotificationRows(messages);
        }

        RefreshQuickAccessAfterNotificationChange();
    }

    private void UpdateNotificationRows(IReadOnlyList<NotificationMessage> messages)
    {
        var focused = FocusManager?.GetFocusedElement();
        var focusedIndex = focused is Control control ? NotificationRows.Children.IndexOf(control) : -1;
        var focusedId = (focused as Button)?.Tag as string;
        NotificationRows.Children.Clear();
        foreach (var message in messages)
        {
            var text = $"{message.Type}: {message.Text}";
            var button = new Button { Tag = message.Id, Content = text };
            button.Classes.Add("overlay-menu-item");
            AutomationProperties.SetName(button, $"Dismiss {text}");
            button.Click += OnDismissNotification;
            NotificationRows.Children.Add(button);
        }

        var hasMessages = messages.Count > 0;
        DismissAllButton.IsVisible = hasMessages;
        Control<TextBlock>("NoNotificationsText").IsVisible = !hasMessages;
        if (focusedIndex >= 0 || (ReferenceEquals(focused, DismissAllButton) && !hasMessages))
        {
            var next = hasMessages
                ? NotificationRows.Children.OfType<Button>().FirstOrDefault(row => Equals(row.Tag, focusedId))
                    ?? NotificationRows.Children[Math.Min(focusedIndex, messages.Count - 1)]
                : NotificationsCloseButton;
            UpdateLayout();
            next.Focus(NavigationMethod.Directional);
            next.BringIntoView();
        }
    }

    private void OnOpenNotifications(object? sender, RoutedEventArgs args)
    {
        if (IsBrowseMode)
        {
            OpenNotifications(fromMainMenu: false);
        }
    }

    private void OnMainMenuNotifications(object? sender, RoutedEventArgs args)
    {
        if (MainMenuPanel.IsVisible)
        {
            OpenNotifications(fromMainMenu: true);
        }
    }

    private void OpenNotifications(bool fromMainMenu, Control? returnFocus = null, bool fromQuickAccess = false)
    {
        notificationsFromMainMenu = fromMainMenu;
        if (fromMainMenu)
        {
            MainMenuPanel.IsVisible = false;
        }
        else if (!fromQuickAccess)
        {
            sheetReturnFocus = returnFocus ?? FocusManager?.GetFocusedElement() as Control;
        }

        NotificationsPanel.IsVisible = true;
        UpdateSheetState();
        UpdateControllerHints();
        UpdateNotifications();
        Control<ScrollViewer>("NotificationsScroller").Offset = default;
        UpdateLayout();
        (DismissAllButton.IsVisible ? DismissAllButton : NotificationsCloseButton)
            .Focus(NavigationMethod.Directional);
    }

    private void OnCloseNotifications(object? sender, RoutedEventArgs args) => CloseNotifications();

    private void CloseNotifications()
    {
        var fromQuickAccess = IsQuickAccessTarget(FullscreenRoutes.Notifications);
        NotificationsPanel.IsVisible = false;
        NotificationRows.Children.Clear();
        var returnToMenu = notificationsFromMainMenu;
        notificationsFromMainMenu = false;
        if (fromQuickAccess)
        {
            ReturnToQuickAccess(FullscreenRoutes.Notifications);
            return;
        }

        MainMenuPanel.IsVisible = returnToMenu;
        UpdateSheetState();
        UpdateControllerHints();
        if (returnToMenu)
        {
            UpdateLayout();
            Control<Button>("MainMenuNotificationsButton").Focus(NavigationMethod.Directional);
        }
        else
        {
            RestoreSheetFocus();
        }
    }

    private async void OnDismissNotification(object? sender, RoutedEventArgs args)
    {
        if (sender is Button { Tag: string id })
        {
            await notifications.DismissAsync(id);
        }
    }

    private async void OnDismissAllNotifications(object? sender, RoutedEventArgs args) =>
        await notifications.DismissAllAsync();

    private Control[] NotificationFocusOrder() => DismissAllButton.IsVisible
        ? [DismissAllButton, .. NotificationRows.Children, NotificationsCloseButton]
        : [NotificationsCloseButton];

    private void PublishNotification(string id, string message, NotificationType type) =>
        _ = PublishNotificationAsync(notifications, id, message, type);

    private static async Task PublishNotificationAsync(
        INotificationsAPI target, string id, string message, NotificationType type)
    {
        try
        {
            await target.PublishAsync(id, message, type).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"Could not publish fullscreen notification ({exception.GetType().Name}).");
        }
    }

    private void PublishPluginDiagnostics()
    {
        var diagnostics = model.Plugins.Diagnostics;
        var unread = diagnostics.Skip(pluginDiagnosticsRead);
        pluginDiagnosticsRead = diagnostics.Count;
        foreach (var diagnostic in unread)
        {
            var source = string.IsNullOrWhiteSpace(diagnostic.PluginId) ? "Plugins" : diagnostic.PluginId;
            PublishNotification(
                $"plugin:{diagnostic.PluginId}:{diagnostic.Code}:{diagnostic.Message}",
                $"{source}: {diagnostic.Message}", NotificationType.Error);
        }

    }
}
