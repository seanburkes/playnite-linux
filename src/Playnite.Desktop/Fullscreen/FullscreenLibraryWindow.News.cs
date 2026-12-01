using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Playnite.Core.Plugins;
using Playnite.Desktop.Plugins;
using Playnite.Platform.Linux;

namespace Playnite.Desktop.Fullscreen;

public sealed partial class FullscreenLibraryWindow
{
    private const int MaxNewsStatusLength = 240;

    private readonly List<NewsRow> newsRows = [];
    private int newsGeneration;
    private bool newsLoading;
    private CancellationTokenSource newsCancellation = new();
    private Button? newsFocusAfterLoad;

    /// <summary>Gets the pending news load so tests and teardown can await it.</summary>
    internal Task NewsTask { get; private set; } = Task.CompletedTask;

    /// <summary>Gets whether the opt-in online News setting is currently enabled.</summary>
    internal bool IsOnlineNewsEnabled => SteamNewsFeedProvider.IsEnabled(model.Plugins.SettingsStore);

    private Border NewsOverlayControl => Control<Border>("NewsOverlay");

    private StackPanel NewsItemsHost => Control<StackPanel>("NewsItems");

    private TextBlock NewsFeedLabel => Control<TextBlock>("NewsFeedText");

    private TextBlock NewsStatusLabel => Control<TextBlock>("NewsStatusText");

    private TextBlock NewsEmptyLabel => Control<TextBlock>("NewsEmptyText");

    private Button NewsRefreshControl => Control<Button>("NewsRefreshButton");

    private Button CloseNewsControl => Control<Button>("CloseNewsButton");

    private void SetOnlineNewsPreference(bool enabled)
    {
        model.Plugins.SettingsStore.Set(
            PluginHost.HostStatePluginId,
            SteamNewsFeedProvider.EnabledSettingKey,
            enabled ? "true" : "false");
        if (!enabled)
        {
            NewsOverlayControl.IsVisible = false;
            ResetNews();
        }
    }

    private void OnToggleOnlineNews(object? sender, RoutedEventArgs args)
    {
        if (busy)
        {
            return;
        }

        SetOnlineNewsPreference(!IsOnlineNewsEnabled);
        UpdateSettingsUi();
    }

    private void OpenNews()
    {
        if (fullscreenClosed || lifetime.IsCancellationRequested)
        {
            return;
        }

        newsGeneration++;
        ClearNewsRows();
        NewsFeedLabel.Text = string.Empty;
        NewsStatusLabel.Text = "Loading news\u2026";
        NewsEmptyLabel.Text = string.Empty;
        NewsEmptyLabel.IsVisible = false;
        NewsRefreshControl.IsEnabled = false;
        NewsOverlayControl.IsVisible = true;
        UpdateSheetState();
        UpdateControllerHints();
        if (IsVisible)
        {
            UpdateLayout();
        }

        CloseNewsControl.Focus(NavigationMethod.Directional);
        NewsTask = LoadNewsAsync(forceRefresh: false);
    }

    private bool OpenNewsFromQuickAccess()
    {
        if (!IsOnlineNewsEnabled)
        {
            return false;
        }

        OpenNews();
        return NewsOverlayControl.IsVisible;
    }

    private async Task LoadNewsAsync(bool forceRefresh)
    {
        if (!NewsOverlayControl.IsVisible)
        {
            return;
        }

        var generation = ++newsGeneration;
        newsLoading = true;
        NewsRefreshControl.IsEnabled = false;
        NewsStatusLabel.Text = forceRefresh ? "Refreshing news\u2026" : "Loading news\u2026";
        var cancellation = new CancellationTokenSource();
        var previous = newsCancellation;
        newsCancellation = cancellation;
        previous.Cancel();
        previous.Dispose();

        var provider = model.Plugins.GetNewsFeedProviders(activateLazy: true).FirstOrDefault();
        if (provider is null)
        {
            newsLoading = false;
            NewsRefreshControl.IsEnabled = true;
            RenderNewsUnavailable("News is unavailable. No news provider is registered.", "Steam News");
            return;
        }

        NewsFeedSnapshot snapshot;
        try
        {
            snapshot = await provider.GetNewsAsync(new NewsFeedRequest(forceRefresh), cancellation.Token);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            return;
        }
        catch (Exception exception)
        {
            snapshot = NewsFeedSnapshot.Unavailable(
                provider.ProviderId,
                provider.DisplayName,
                DateTimeOffset.UtcNow,
                $"News is unavailable right now ({exception.GetType().Name}).");
        }

        if (snapshot is null)
        {
            snapshot = NewsFeedSnapshot.Unavailable(
                provider.ProviderId,
                provider.DisplayName,
                DateTimeOffset.UtcNow,
                "News is unavailable right now.");
        }

        if (generation != newsGeneration
            || !NewsOverlayControl.IsVisible
            || cancellation.IsCancellationRequested
            || fullscreenClosed)
        {
            return;
        }

        newsLoading = false;
        NewsRefreshControl.IsEnabled = true;
        RenderNews(snapshot);
    }

    private void RenderNews(NewsFeedSnapshot snapshot)
    {
        ClearNewsRows();
        var now = DateTimeOffset.UtcNow;
        var providerName = NormalizeNewsText(snapshot.ProviderName, 48, "News");
        if (snapshot.State == NewsFeedState.Unavailable)
        {
            RenderNewsUnavailable(snapshot.Error, providerName);
            return;
        }

        var items = snapshot.Items.Take(NewsFeedLimits.MaxItems).ToArray();
        NewsFeedLabel.Text = snapshot.Stale
            ? $"{providerName} \u00b7 last known update {FormatAge(snapshot.ObservedAt, now)}"
            : $"{providerName} \u00b7 updated {FormatAge(snapshot.ObservedAt, now)}";
        NewsStatusLabel.Text = snapshot.Stale
            ? "Offline \u2014 showing last known news. Refresh to try again."
            : string.Empty;

        if (items.Length == 0)
        {
            NewsEmptyLabel.Text = snapshot.State == NewsFeedState.Empty
                ? "No news items are available right now."
                : "No news items are available right now. Refresh to try again.";
            NewsEmptyLabel.IsVisible = true;
            FocusNewsAfterLoad(CloseNewsControl);
            return;
        }

        foreach (var item in items)
        {
            var row = CreateNewsRow(item, providerName, now);
            newsRows.Add(row);
            NewsItemsHost.Children.Add(row.Button);
        }

        var restore = newsRows.FirstOrDefault(row =>
                ReferenceEquals(row.Button, newsFocusAfterLoad))
            ?? newsRows[0];
        FocusNewsAfterLoad(restore.Button);
    }

    private void RenderNewsUnavailable(string? error, string providerName)
    {
        ClearNewsRows();
        NewsFeedLabel.Text = providerName;
        NewsStatusLabel.Text = string.IsNullOrWhiteSpace(error)
            ? "News is offline or unavailable. Refresh to try again."
            : NormalizeNewsText(error, MaxNewsStatusLength, "News is offline or unavailable. Refresh to try again.");
        NewsEmptyLabel.Text = "News is offline or unavailable. Use Refresh to try again.";
        NewsEmptyLabel.IsVisible = true;
        FocusNewsAfterLoad(CloseNewsControl);
    }

    private NewsRow CreateNewsRow(NewsFeedItem item, string providerName, DateTimeOffset now)
    {
        var title = new TextBlock
        {
            Text = item.Title,
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 2,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        AutomationProperties.SetName(title, item.Title);

        var source = string.IsNullOrWhiteSpace(item.Source) ? providerName : item.Source;
        var meta = new TextBlock
        {
            Text = $"{source} \u00b7 {FormatAge(item.PublishedAt, now)}",
            TextWrapping = TextWrapping.Wrap,
            Classes = { "muted" },
        };
        var row = new StackPanel { Spacing = 3, Children = { title, meta } };
        if (!string.IsNullOrWhiteSpace(item.Summary))
        {
            row.Children.Add(new TextBlock
            {
                Text = item.Summary,
                TextWrapping = TextWrapping.Wrap,
                MaxLines = 3,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
        }

        var button = new Button
        {
            Content = row,
            Tag = item.Id,
            Classes = { "news-row" },
        };
        AutomationProperties.SetName(button,
            $"Open news: {item.Title}, {source}, {FormatAge(item.PublishedAt, now)}");
        var newsRow = new NewsRow(button, item);
        button.Click += (_, _) => _ = OpenNewsLinkAsync(newsRow);
        button.GotFocus += (_, _) => button.Classes.Set("active", true);
        button.LostFocus += (_, _) => button.Classes.Set("active", false);
        return newsRow;
    }

    private void FocusNewsAfterLoad(Button target)
    {
        newsFocusAfterLoad = null;
        if (fullscreenClosed || lifetime.IsCancellationRequested)
        {
            return;
        }

        UpdateLayout();
        target.Focus(NavigationMethod.Directional);
        target.BringIntoView();
    }

    private async Task OpenNewsLinkAsync(NewsRow row)
    {
        if (fullscreenClosed
            || lifetime.IsCancellationRequested
            || !NewsOverlayControl.IsVisible
            || string.IsNullOrWhiteSpace(row.Item.LinkUrl))
        {
            return;
        }

        var status = await steamPlay.OpenExternalUriAsync(
            row.Item.LinkUrl,
            httpsOnly: true,
            row.Item.Title,
            lifetime.Token);
        if (!fullscreenClosed && !lifetime.IsCancellationRequested && NewsOverlayControl.IsVisible)
        {
            NewsStatusLabel.Text = NormalizeNewsText(status, MaxNewsStatusLength, string.Empty);
        }
    }

    private async void OnNewsRefresh(object? sender, RoutedEventArgs args)
    {
        if (newsLoading || !NewsOverlayControl.IsVisible)
        {
            return;
        }

        newsFocusAfterLoad = FocusManager?.GetFocusedElement() as Button;
        NewsTask = LoadNewsAsync(forceRefresh: true);
        await NewsTask;
    }

    private void OnCloseNews(object? sender, RoutedEventArgs args) => CloseNews();

    private void CloseNews()
    {
        if (!NewsOverlayControl.IsVisible)
        {
            return;
        }

        var fromQuickAccess = IsQuickAccessTarget(FullscreenRoutes.News);
        NewsOverlayControl.IsVisible = false;
        ResetNews();
        if (fromQuickAccess)
        {
            ReturnToQuickAccess(FullscreenRoutes.News);
            return;
        }

        UpdateSheetState();
        UpdateControllerHints();
        if (!fullscreenClosed && !lifetime.IsCancellationRequested)
        {
            games.Focus(NavigationMethod.Directional);
        }
    }

    private void ResetNews()
    {
        var previous = newsCancellation;
        newsCancellation = new CancellationTokenSource();
        previous.Cancel();
        previous.Dispose();
        newsGeneration++;
        newsLoading = false;
        newsFocusAfterLoad = null;
        ClearNewsRows();
        NewsFeedLabel.Text = string.Empty;
        NewsStatusLabel.Text = string.Empty;
        NewsEmptyLabel.Text = string.Empty;
        NewsEmptyLabel.IsVisible = false;
        NewsRefreshControl.IsEnabled = true;
    }

    private void ClearNewsState()
    {
        NewsOverlayControl.IsVisible = false;
        ResetNews();
    }

    private void ClearNewsRows()
    {
        newsRows.Clear();
        NewsItemsHost.Children.Clear();
    }

    private void NavigateNews(GamepadButton button)
    {
        var focused = FocusManager?.GetFocusedElement();
        var rows = newsRows.Select(row => (Control)row.Button).ToArray();
        Control[] actions = [NewsRefreshControl, CloseNewsControl];
        if (button == GamepadButton.Accept)
        {
            if (focused is Button target)
            {
                var row = newsRows.FirstOrDefault(candidate => ReferenceEquals(candidate.Button, target));
                if (row is not null)
                {
                    _ = OpenNewsLinkAsync(row);
                }
                else
                {
                    ClickControllerButton(target);
                }
            }

            return;
        }

        if (button is GamepadButton.Left or GamepadButton.Right)
        {
            MoveFocus([.. rows, .. actions], focused, button);
            return;
        }

        if (button is not (GamepadButton.Up or GamepadButton.Down))
        {
            return;
        }

        var index = Array.FindIndex(rows, target => ReferenceEquals(target, focused));
        if (index >= 0)
        {
            if (button == GamepadButton.Up)
            {
                (index > 0 ? rows[index - 1] : actions[0]).Focus(NavigationMethod.Directional);
            }
            else
            {
                var next = index + 1 < rows.Length ? rows[index + 1] : actions[0];
                next.Focus(NavigationMethod.Directional);
                next.BringIntoView();
            }

            return;
        }

        if (focused is Control action && actions.Contains(action))
        {
            if (button == GamepadButton.Up && rows.Length > 0)
            {
                rows[^1].Focus(NavigationMethod.Directional);
                rows[^1].BringIntoView();
                return;
            }

            MoveFocus(actions, focused, button);
            return;
        }

        (rows.FirstOrDefault() ?? actions[0]).Focus(NavigationMethod.Directional);
    }

    private static string NormalizeNewsText(string? raw, int maxLength, string fallback)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return fallback;
        }

        var builder = new System.Text.StringBuilder(Math.Min(raw.Length, maxLength));
        foreach (var character in raw)
        {
            if (char.IsControl(character))
            {
                continue;
            }

            if (builder.Length == maxLength)
            {
                break;
            }

            builder.Append(character);
        }

        return builder.Length == 0 ? fallback : builder.ToString().Trim();
    }

    private sealed record NewsRow(Button Button, NewsFeedItem Item);
}
