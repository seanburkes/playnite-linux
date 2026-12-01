using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Playnite.Core.Plugins;
using Playnite.Desktop.Plugins;
using Playnite.Desktop.Shell;
using Playnite.Platform.Linux;

namespace Playnite.Desktop.Fullscreen;

public sealed partial class FullscreenLibraryWindow
{
    private const int MaxNewsStatusLength = 240;

    private readonly List<NewsRow> newsRows = [];
    private int newsGeneration;
    private bool newsLoading;
    private bool newsStale;
    private CancellationTokenSource? newsCancellation;
    private string? newsFocusId;

    /// <summary>Gets the pending news load so tests and teardown can await it.</summary>
    internal Task NewsTask { get; private set; } = Task.CompletedTask;

    /// <summary>Gets whether the opt-in online News setting is currently enabled.</summary>
    internal bool IsOnlineNewsEnabled =>
        !model.Plugins.IsDisposed
        && SteamNewsFeedProvider.IsEnabled(model.Plugins.SettingsStore);

    /// <summary>Gets whether the enabled built-in feed provider is registered and active.</summary>
    private bool HasOnlineNewsProvider =>
        !model.Plugins.IsDisposed
        && model.Plugins
            .GetNewsFeedProviders(activateLazy: false)
            .Any(provider => string.Equals(
                provider.ProviderId,
                SteamNewsFeedProvider.ProviderIdentifier,
                StringComparison.Ordinal));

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

        Control<ScrollViewer>("NewsScroller").Offset = default;
        CloseNewsControl.Focus(NavigationMethod.Directional);
        NewsTask = LoadNewsAsync(forceRefresh: false);
    }

    private bool OpenNewsFromQuickAccess()
    {
        if (!IsOnlineNewsEnabled || !HasOnlineNewsProvider)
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
        previous?.Cancel();

        var providerName = "News";
        NewsFeedSnapshot snapshot;
        try
        {
            var provider = model.Plugins.GetNewsFeedProviders(activateLazy: true)
                .FirstOrDefault(candidate => string.Equals(
                    candidate.ProviderId,
                    SteamNewsFeedProvider.ProviderIdentifier,
                    StringComparison.Ordinal));
            if (provider is null)
            {
                snapshot = NewsFeedSnapshot.Unavailable(
                    SteamNewsFeedProvider.ProviderIdentifier,
                    providerName,
                    DateTimeOffset.UtcNow,
                    "News is unavailable. No news provider is registered.");
            }
            else
            {
                providerName = NormalizeNewsText(provider.DisplayName, 48, "News");
                snapshot = await provider.GetNewsAsync(new NewsFeedRequest(forceRefresh), cancellation.Token)
                    ?? NewsFeedSnapshot.Unavailable(
                        provider.ProviderId,
                        providerName,
                        DateTimeOffset.UtcNow,
                        "News is unavailable right now.");
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            if (generation == newsGeneration && NewsOverlayControl.IsVisible)
            {
                newsLoading = false;
                NewsRefreshControl.IsEnabled = true;
            }

            return;
        }
        catch (Exception exception)
        {
            snapshot = NewsFeedSnapshot.Unavailable(
                SteamNewsFeedProvider.ProviderIdentifier,
                providerName,
                DateTimeOffset.UtcNow,
                $"News is unavailable right now ({exception.GetType().Name}).");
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
        try
        {
            RenderNews(snapshot);
        }
        catch (Exception exception)
        {
            RenderNewsUnavailable(
                $"News is unavailable right now ({exception.GetType().Name}).",
                providerName);
        }
    }

    private void RenderNews(NewsFeedSnapshot snapshot)
    {
        ClearNewsRows();
        NewsEmptyLabel.Text = string.Empty;
        NewsEmptyLabel.IsVisible = false;
        var now = DateTimeOffset.UtcNow;
        var providerName = NormalizeNewsText(snapshot.ProviderName, 48, "News");
        newsStale = snapshot.Stale;
        if (snapshot.State == NewsFeedState.Unavailable)
        {
            RenderNewsUnavailable(snapshot.Error, providerName);
            return;
        }

        var items = (snapshot.Items ?? [])
            .Where(item => item is not null
                && !string.IsNullOrWhiteSpace(item.Title)
                && !string.IsNullOrWhiteSpace(item.LinkUrl))
            .Take(NewsFeedLimits.MaxItems)
            .ToArray();
        NewsFeedLabel.Text = snapshot.Stale
            ? $"{providerName} \u00b7 last known update {FormatAge(snapshot.ObservedAt, now)}"
            : $"{providerName} \u00b7 updated {FormatAge(snapshot.ObservedAt, now)}";
        NewsStatusLabel.Text = snapshot.Stale
            ? "Offline \u2014 showing last known news. Refresh to try again."
            : string.Empty;

        if (items.Length == 0)
        {
            NewsStatusLabel.Text = snapshot.Stale
                ? "Offline \u2014 the last known feed had no items."
                : string.Empty;
            NewsEmptyLabel.Text = "No news items are available right now.";
            NewsEmptyLabel.IsVisible = true;
            FocusNewsAfterLoad(CloseNewsControl);
            return;
        }

        foreach (var item in items)
        {
            if (CreateNewsRow(item, providerName, now) is not { } row)
            {
                continue;
            }

            newsRows.Add(row);
            NewsItemsHost.Children.Add(row.Button);
        }

        if (newsRows.Count == 0)
        {
            NewsStatusLabel.Text = snapshot.Stale
                ? "Offline \u2014 the last known feed had no usable items."
                : string.Empty;
            NewsEmptyLabel.Text = "No news items are available right now.";
            NewsEmptyLabel.IsVisible = true;
            FocusNewsAfterLoad(CloseNewsControl);
            return;
        }

        var restore = newsFocusId is null
            ? null
            : newsRows.FirstOrDefault(row => string.Equals(row.Item.Id, newsFocusId, StringComparison.Ordinal));
        FocusNewsAfterLoad((restore ?? newsRows[0]).Button);
    }

    private void RenderNewsUnavailable(string? error, string providerName)
    {
        ClearNewsRows();
        newsStale = false;
        NewsFeedLabel.Text = providerName;
        NewsStatusLabel.Text = string.IsNullOrWhiteSpace(error)
            ? "News is offline or unavailable. Refresh to try again."
            : NormalizeNewsText(error, MaxNewsStatusLength, "News is offline or unavailable. Refresh to try again.");
        NewsEmptyLabel.Text = "News is offline or unavailable. Use Refresh to try again.";
        NewsEmptyLabel.IsVisible = true;
        FocusNewsAfterLoad(CloseNewsControl);
    }

    private NewsRow? CreateNewsRow(NewsFeedItem item, string providerName, DateTimeOffset now)
    {
        var titleText = SanitizeNewsText(item.Title, NewsFeedLimits.MaxTitleLength, string.Empty);
        if (titleText.Length == 0)
        {
            return null;
        }

        var title = new TextBlock
        {
            Text = titleText,
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 2,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        AutomationProperties.SetName(title, titleText);

        var source = SanitizeNewsText(item.Source, NewsFeedLimits.MaxSourceLength, providerName);
        var meta = new TextBlock
        {
            Text = $"{source} \u00b7 {FormatAge(item.PublishedAt, now)}",
            TextWrapping = TextWrapping.Wrap,
            Classes = { "muted" },
        };
        var row = new StackPanel { Spacing = 3, Children = { title, meta } };
        var summary = SanitizeNewsText(item.Summary, NewsFeedLimits.MaxSummaryLength, string.Empty);
        if (summary.Length > 0)
        {
            row.Children.Add(new TextBlock
            {
                Text = summary,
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
            $"Open news: {titleText}, {source}, {FormatAge(item.PublishedAt, now)}");
        var newsRow = new NewsRow(button, item);
        button.Click += (_, _) => _ = OpenNewsLinkAsync(newsRow);
        button.GotFocus += (_, _) => button.Classes.Set("active", true);
        button.LostFocus += (_, _) => button.Classes.Set("active", false);
        return newsRow;
    }

    private void FocusNewsAfterLoad(Button target)
    {
        newsFocusId = null;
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

        string status;
        try
        {
            status = await steamPlay.OpenExternalUriAsync(
                row.Item.LinkUrl,
                httpsOnly: true,
                row.Item.Title,
                lifetime.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception exception)
        {
            status = $"Could not open the story in the browser ({exception.GetType().Name}).";
        }

        if (!fullscreenClosed && !lifetime.IsCancellationRequested && NewsOverlayControl.IsVisible)
        {
            var message = NormalizeNewsText(status, MaxNewsStatusLength, string.Empty);
            NewsStatusLabel.Text = newsStale && message.Length > 0
                ? $"Offline \u2014 showing last known news. {message}"
                : message;
        }
    }

    private async void OnNewsRefresh(object? sender, RoutedEventArgs args)
    {
        if (newsLoading || !NewsOverlayControl.IsVisible)
        {
            return;
        }

        newsFocusId = (FocusManager?.GetFocusedElement() as Button)?.Tag as string;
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
        previous?.Cancel();
        newsGeneration++;
        newsLoading = false;
        newsStale = false;
        newsFocusId = null;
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
        newsCancellation = null;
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
            if (focused is Button target && (rows.Contains(target) || actions.Contains(target)))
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
            if (FocusManager?.GetFocusedElement() is Control moved)
            {
                moved.BringIntoView();
            }

            return;
        }

        if (button is not (GamepadButton.Up or GamepadButton.Down))
        {
            return;
        }

        var index = Array.FindIndex(rows, target => ReferenceEquals(target, focused));
        if (index >= 0)
        {
            var next = button == GamepadButton.Up
                ? index > 0 ? rows[index - 1] : actions[0]
                : index + 1 < rows.Length ? rows[index + 1] : actions[0];
            next.Focus(NavigationMethod.Directional);
            next.BringIntoView();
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

    private static string SanitizeNewsText(string? raw, int maxLength, string fallback)
    {
        var text = DescriptionTextFormatter.Format(raw, maxLength).Trim();
        return text.Length == 0 ? fallback : text;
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
