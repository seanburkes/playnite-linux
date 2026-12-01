using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Playnite.Core.Plugins;
using Playnite.Desktop.Shell;
using Playnite.Platform.Linux;

namespace Playnite.Desktop.Fullscreen;

public sealed partial class FullscreenLibraryWindow
{
    private readonly List<AchievementRowControl> achievementRows = [];
    private readonly List<string?> achievementPageCursors = [null];
    private readonly HashSet<string> skippedAchievementProviders = new(StringComparer.Ordinal);
    private IAchievementProvider? achievementProvider;
    private string achievementProviderName = "Local achievements";
    private Guid? achievementGameId;
    private string? achievementSelectedId;
    private string? achievementNextCursor;
    private string? achievementRevision;
    private bool achievementLoading;
    private int achievementGeneration;
    private string? achievementPendingNotice;
    private int achievementPageIndex;
    private Guid? achievementsAvailableGameId;
    private Control? achievementsReturnFocus;
    private Guid? achievementsReturnGame;
    private AchievementIcon? achievementDetailArtwork;
    private Border? achievementsPanelCache;
    private Button? achievementsActionButtonCache;

    /// <summary>Gets the pending achievements page load so tests and teardown can await it.</summary>
    internal Task AchievementsTask { get; private set; } = Task.CompletedTask;

    /// <summary>Gets how many achievement pages have been rendered for this window.</summary>
    internal int AchievementPageLoadCount { get; private set; }

    /// <summary>Gets the provider revision reported by the last rendered page.</summary>
    internal string? AchievementRevision => achievementRevision;

    private Border AchievementsPanel => achievementsPanelCache ??= Control<Border>("AchievementsOverlay");

    private StackPanel AchievementRowPanel => Control<StackPanel>("AchievementRows");

    private Button PreviousAchievementButton => Control<Button>("AchievementsPreviousButton");

    private Button NextAchievementButton => Control<Button>("AchievementsNextButton");

    private Button RefreshAchievementButton => Control<Button>("AchievementsRefreshButton");

    private Button CloseAchievementsCta => Control<Button>("CloseAchievementsButton");

    private Button AchievementsActionButton =>
        achievementsActionButtonCache ??= Control<Button>("AchievementsButton");

    /// <summary>Hides a stale Achievements action while a different game's details load.</summary>
    private void ResetAchievementsAvailability()
    {
        achievementsAvailableGameId = null;
        AchievementsActionButton.IsVisible = false;
    }

    /// <summary>
    /// Cheaply checks whether any achievement provider can return at least one item for the
    /// game. The check runs off the UI thread and only reveals the action when a result is earned.
    /// </summary>
    private async Task UpdateAchievementsAvailabilityAsync(LibraryRow row)
    {
        if (!HasDedicatedDetails)
        {
            return;
        }

        foreach (var provider in model.Plugins.GetAchievementProviders(activateLazy: true))
        {
            bool available;
            try
            {
                available = await provider.HasAchievementsAsync(row.Id, lifetime.Token);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                Console.Error.WriteLine($"Achievement availability check failed ({exception.GetType().Name}).");
                continue;
            }

            if (!available)
            {
                continue;
            }

            if (lifetime.IsCancellationRequested || !IsShowingDetails(row.Id))
            {
                return;
            }

            achievementsAvailableGameId = row.Id;
            UpdateAchievementsActionVisibility();
            return;
        }
    }

    private void UpdateAchievementsActionVisibility()
    {
        AchievementsActionButton.IsVisible = IsImmersiveDetailsOpen
            && achievementsAvailableGameId is Guid id
            && games.SelectedItem is LibraryRow row
            && row.Id == id;
    }

    private async void OnOpenAchievements(object? sender, RoutedEventArgs args)
    {
        if (!IsImmersiveDetailsOpen
            || AchievementsPanel.IsVisible
            || games.SelectedItem is not LibraryRow row
            || achievementsAvailableGameId != row.Id)
        {
            return;
        }

        await OpenAchievementsAsync(row);
    }

    private async Task OpenAchievementsAsync(LibraryRow row)
    {
        if (fullscreenClosed || lifetime.IsCancellationRequested)
        {
            return;
        }

        achievementsReturnFocus = AchievementsActionButton;
        achievementsReturnGame = row.Id;
        achievementGeneration++;
        achievementGameId = row.Id;
        achievementProvider = null;
        achievementSelectedId = null;
        achievementNextCursor = null;
        achievementRevision = null;
        achievementPageIndex = 0;
        achievementPageCursors.Clear();
        achievementPageCursors.Add(null);
        skippedAchievementProviders.Clear();
        achievementPendingNotice = null;
        ClearAchievementRows();
        ClearAchievementDetail();
        Control<TextBlock>("AchievementsGameText").Text = row.Name;
        Control<TextBlock>("AchievementsProviderText").Text = string.Empty;
        Control<TextBlock>("AchievementsPageText").Text = string.Empty;
        Control<TextBlock>("AchievementsStatusText").Text = "Loading achievements\u2026";
        Control<TextBlock>("AchievementsEmptyText").IsVisible = false;
        AchievementsPanel.IsVisible = true;
        UpdateSheetState();
        UpdateControllerHints();
        UpdateAchievementNav();
        if (IsVisible)
        {
            UpdateLayout();
        }

        // Move focus into the modal before the first page loads so Tab/Enter cannot reach
        // the still-enabled details controls behind the overlay.
        CloseAchievementsCta.Focus(NavigationMethod.Directional);
        AchievementsTask = LoadAchievementPageAsync(resetProvider: true);
        await AchievementsTask;
    }

    private async Task LoadAchievementPageAsync(bool resetProvider)
    {
        if (achievementGameId is not Guid gameId || !AchievementsPanel.IsVisible)
        {
            return;
        }

        var generation = achievementGeneration;
        achievementLoading = true;
        UpdateAchievementNav();
        var token = lifetime.Token;
        try
        {
            if (resetProvider)
            {
                achievementProvider = await ResolveAchievementProviderAsync(gameId, token);
            }

            if (generation != achievementGeneration)
            {
                return;
            }

            if (achievementProvider is null)
            {
                ShowAchievementsEmptyState();
                return;
            }

            achievementProviderName = NormalizeAchievementProviderName(achievementProvider.DisplayName);
            var cursor = achievementPageCursors[achievementPageIndex];
            for (var attempt = 0; attempt < 8; attempt++)
            {
                if (achievementProvider is not { } provider)
                {
                    ShowAchievementsEmptyState();
                    return;
                }

                AchievementPage page;
                try
                {
                    page = await provider.GetAchievementsAsync(
                        new AchievementPageRequest(gameId, cursor, AchievementPageLimits.DefaultPageSize),
                        token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    Console.Error.WriteLine($"Achievement provider failed ({exception.GetType().Name}).");
                    if (await SkipAchievementProviderAsync(gameId, token))
                    {
                        cursor = null;
                        continue;
                    }

                    ShowAchievementsFailure("Could not load achievements.");
                    return;
                }

                if (token.IsCancellationRequested
                    || generation != achievementGeneration
                    || !AchievementsPanel.IsVisible
                    || achievementGameId != gameId)
                {
                    return;
                }

                // A changed revision means the cursor belongs to different content. Rewind
                // to the first page instead of showing an unknown slice under a stale label.
                if (!resetProvider
                    && achievementPageIndex > 0
                    && achievementRevision is not null
                    && !string.Equals(achievementRevision, page.Revision, StringComparison.Ordinal))
                {
                    achievementPageIndex = 0;
                    achievementPageCursors.Clear();
                    achievementPageCursors.Add(null);
                    achievementNextCursor = null;
                    cursor = null;
                    achievementPendingNotice = "Achievements changed; showing the first page.";
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(page.ProviderName))
                {
                    achievementProviderName = NormalizeAchievementProviderName(page.ProviderName);
                }

                if (!page.Succeeded)
                {
                    var message = NormalizeAchievementMessage(
                        page.Error, "Could not load achievements.");
                    if (await SkipAchievementProviderAsync(gameId, token))
                    {
                        cursor = null;
                        continue;
                    }

                    ShowAchievementsFailure(message);
                    return;
                }

                achievementRevision = page.Revision;
                RenderAchievementPage(page);
                return;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"Achievement page load failed ({exception.GetType().Name}).");
            ShowAchievementsFailure("Could not load achievements.");
        }
        finally
        {
            if (generation == achievementGeneration)
            {
                achievementLoading = false;
                UpdateAchievementNav();
            }
        }
    }

    private async Task<bool> SkipAchievementProviderAsync(Guid gameId, CancellationToken token)
    {
        if (achievementProvider is { } failed)
        {
            skippedAchievementProviders.Add(failed.ProviderId);
        }

        achievementProvider = null;
        achievementRevision = null;
        achievementNextCursor = null;
        achievementPageIndex = 0;
        achievementPageCursors.Clear();
        achievementPageCursors.Add(null);
        achievementProvider = await ResolveAchievementProviderAsync(gameId, token);
        if (achievementProvider is null)
        {
            return false;
        }

        achievementProviderName = NormalizeAchievementProviderName(achievementProvider.DisplayName);
        return true;
    }

    private async Task<IAchievementProvider?> ResolveAchievementProviderAsync(Guid gameId, CancellationToken token)
    {
        foreach (var provider in model.Plugins.GetAchievementProviders(activateLazy: true))
        {
            if (skippedAchievementProviders.Contains(provider.ProviderId))
            {
                continue;
            }

            try
            {
                if (await provider.HasAchievementsAsync(gameId, token))
                {
                    return provider;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                Console.Error.WriteLine($"Achievement provider probe failed ({exception.GetType().Name}).");
            }
        }

        return null;
    }

    private void RenderAchievementPage(AchievementPage page)
    {
        ClearAchievementRows();
        Control<TextBlock>("AchievementsStatusText").Text = achievementPendingNotice ?? string.Empty;
        achievementPendingNotice = null;
        Control<TextBlock>("AchievementsProviderText").Text = achievementProviderName;
        var empty = Control<TextBlock>("AchievementsEmptyText");
        empty.IsVisible = page.Items.Count == 0;
        empty.Text = page.TotalCount == 0
            ? "No achievements for this game yet."
            : "No more achievements on this page.";
        achievementNextCursor = page.NextCursor;
        foreach (var item in page.Items)
        {
            var row = CreateAchievementRow(item);
            achievementRows.Add(row);
            AchievementRowPanel.Children.Add(row.Button);
        }

        var pages = Math.Max(1,
            (page.TotalCount + AchievementPageLimits.DefaultPageSize - 1) / AchievementPageLimits.DefaultPageSize);
        Control<TextBlock>("AchievementsPageText").Text = string.Create(
            CultureInfo.CurrentCulture,
            $"Page {achievementPageIndex + 1} of {pages} \u00b7 {page.TotalCount} achievements");
        AchievementPageLoadCount++;
        UpdateAchievementNav();

        var selected = achievementRows.FirstOrDefault(row =>
                string.Equals(row.Item.AchievementId, achievementSelectedId, StringComparison.Ordinal))
            ?? achievementRows.FirstOrDefault();
        if (selected is not null)
        {
            SelectAchievement(selected, focus: true);
        }
        else
        {
            ClearAchievementDetail();
            Control<Button>("CloseAchievementsButton").Focus(NavigationMethod.Directional);
        }
    }

    private AchievementRowControl CreateAchievementRow(PluginAchievementItem item)
    {
        var iconFallback = new TextBlock
        {
            Text = item.Unlocked ? "\u2713" : "\u2022",
            FontSize = 20,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
        };
        var image = new Image { Stretch = Stretch.Uniform };
        var iconFrame = new Border
        {
            Width = 48,
            Height = 48,
            CornerRadius = new CornerRadius(6),
            ClipToBounds = true,
            Background = this.TryFindResource("PlayniteInputBackgroundBrush", out var background)
                && background is IBrush backgroundBrush
                ? backgroundBrush
                : Brushes.Transparent,
            Child = new Grid { Children = { iconFallback, image } },
        };
        var name = new TextBlock
        {
            Text = item.Name,
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 2,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        var state = new TextBlock
        {
            Text = AchievementStateText(item),
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 2,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Classes = { "muted" },
        };
        var text = new StackPanel { Spacing = 2, Children = { name, state } };
        if (!string.IsNullOrWhiteSpace(item.Description))
        {
            text.Children.Add(new TextBlock
            {
                Text = item.Description,
                TextWrapping = TextWrapping.Wrap,
                MaxLines = 2,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Classes = { "muted" },
            });
        }

        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("48,*"),
            ColumnSpacing = 10,
            Children = { iconFrame },
        };
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);
        var button = new Button
        {
            Content = grid,
            Classes = { "achievement-row" },
        };
        button.Classes.Add(item.Unlocked ? "unlocked" : "locked");
        AutomationProperties.SetName(button,
            $"{item.Name}, {(item.Unlocked ? "unlocked" : "locked")}. {AchievementStateText(item)}");
        AchievementIcon? artwork = null;
        if (item.IconPath is { } iconPath)
        {
            artwork = new AchievementIcon(image, iconFallback, ArtworkLoader, 96);
            _ = artwork.ShowAsync(iconPath);
        }

        var row = new AchievementRowControl(button, artwork, item);
        button.Click += (_, _) => SelectAchievement(row, focus: false);
        return row;
    }

    private void SelectAchievement(AchievementRowControl row, bool focus)
    {
        achievementSelectedId = row.Item.AchievementId;
        foreach (var other in achievementRows)
        {
            other.Button.Classes.Set("active", ReferenceEquals(other, row));
        }

        Control<TextBlock>("AchievementDetailTitle").Text = row.Item.Name;
        Control<TextBlock>("AchievementDetailState").Text =
            $"{AchievementStateText(row.Item)} \u00b7 {achievementProviderName}";
        Control<TextBlock>("AchievementDetailText").Text =
            string.IsNullOrWhiteSpace(row.Item.Description)
                ? "No description provided."
                : row.Item.Description;
        achievementDetailArtwork ??= new AchievementIcon(
            Control<Image>("AchievementDetailImage"),
            Control<TextBlock>("AchievementDetailFallback"),
            ArtworkLoader,
            192);
        if (row.Item.IconPath is { } iconPath)
        {
            _ = achievementDetailArtwork.ShowAsync(iconPath);
        }
        else
        {
            achievementDetailArtwork.Clear();
            Control<TextBlock>("AchievementDetailFallback").Text = row.Item.Unlocked ? "\u2713" : "\u2022";
        }

        if (focus)
        {
            row.Button.Focus(NavigationMethod.Directional);
        }
    }

    private static string AchievementStateText(PluginAchievementItem item)
    {
        if (item.Unlocked)
        {
            return item.UnlockedAt is { } unlockedAt
                ? $"Unlocked {unlockedAt.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)}"
                : "Unlocked";
        }

        if (item.CurrentProgress is { } current && item.TotalProgress is { } total && total > 0)
        {
            var percent = (int)Math.Round(current * 100.0 / total);
            return $"{current} / {total} \u00b7 {percent}%";
        }

        return "Locked";
    }

    private void ShowAchievementsEmptyState()
    {
        ClearAchievementRows();
        ClearAchievementDetail();
        achievementNextCursor = null;
        achievementPendingNotice = null;
        Control<TextBlock>("AchievementsProviderText").Text = achievementProvider is null
            ? string.Empty
            : achievementProviderName;
        Control<TextBlock>("AchievementsStatusText").Text = string.Empty;
        Control<TextBlock>("AchievementsPageText").Text = string.Empty;
        var empty = Control<TextBlock>("AchievementsEmptyText");
        empty.Text = "No achievements for this game yet.";
        empty.IsVisible = true;
        UpdateAchievementNav();
        if (!fullscreenClosed && !lifetime.IsCancellationRequested)
        {
            CloseAchievementsCta.Focus(NavigationMethod.Directional);
        }
    }

    private void ShowAchievementsFailure(string message)
    {
        ClearAchievementRows();
        ClearAchievementDetail();
        achievementNextCursor = null;
        achievementPendingNotice = null;
        Control<TextBlock>("AchievementsProviderText").Text = achievementProvider is null
            ? string.Empty
            : achievementProviderName;
        Control<TextBlock>("AchievementsStatusText").Text = message;
        Control<TextBlock>("AchievementsPageText").Text = string.Empty;
        var empty = Control<TextBlock>("AchievementsEmptyText");
        empty.Text = "Achievements could not be loaded. Use Refresh to try again.";
        empty.IsVisible = true;
        UpdateAchievementNav();
        if (!fullscreenClosed && !lifetime.IsCancellationRequested)
        {
            CloseAchievementsCta.Focus(NavigationMethod.Directional);
        }
    }

    private void UpdateAchievementNav()
    {
        PreviousAchievementButton.IsEnabled = !achievementLoading && achievementPageIndex > 0;
        NextAchievementButton.IsEnabled = !achievementLoading && achievementNextCursor is not null;
        RefreshAchievementButton.IsEnabled = !achievementLoading;
    }

    private async void OnAchievementsNext(object? sender, RoutedEventArgs args)
    {
        if (achievementLoading || achievementNextCursor is null || !AchievementsPanel.IsVisible)
        {
            return;
        }

        achievementPageIndex++;
        if (achievementPageCursors.Count <= achievementPageIndex)
        {
            achievementPageCursors.Add(achievementNextCursor);
        }

        AchievementsTask = LoadAchievementPageAsync(resetProvider: false);
        await AchievementsTask;
    }

    private async void OnAchievementsPrevious(object? sender, RoutedEventArgs args)
    {
        if (achievementLoading || achievementPageIndex == 0 || !AchievementsPanel.IsVisible)
        {
            return;
        }

        achievementPageIndex--;
        AchievementsTask = LoadAchievementPageAsync(resetProvider: false);
        await AchievementsTask;
    }

    private async void OnAchievementsRefresh(object? sender, RoutedEventArgs args)
    {
        if (achievementLoading || !AchievementsPanel.IsVisible)
        {
            return;
        }

        // Refresh is the advertised recovery path for a failed provider, so retry every
        // provider instead of keeping the failure exclusion from the previous attempt.
        skippedAchievementProviders.Clear();
        achievementPageIndex = 0;
        achievementPageCursors.Clear();
        achievementPageCursors.Add(null);
        achievementNextCursor = null;
        Control<TextBlock>("AchievementsStatusText").Text = "Refreshing achievements\u2026";
        AchievementsTask = LoadAchievementPageAsync(resetProvider: true);
        await AchievementsTask;
    }

    private void OnCloseAchievements(object? sender, RoutedEventArgs args) => CloseAchievements();

    private void CloseAchievements()
    {
        if (!AchievementsPanel.IsVisible)
        {
            return;
        }

        AchievementsPanel.IsVisible = false;
        achievementGeneration++;
        ClearAchievementRows();
        ClearAchievementDetail();
        achievementGameId = null;
        achievementProvider = null;
        achievementSelectedId = null;
        achievementNextCursor = null;
        achievementRevision = null;
        achievementPageIndex = 0;
        achievementLoading = false;
        achievementPageCursors.Clear();
        achievementPageCursors.Add(null);
        UpdateSheetState();
        UpdateControllerHints();
        var gameId = achievementsReturnGame;
        var target = achievementsReturnFocus;
        achievementsReturnGame = null;
        achievementsReturnFocus = null;
        if (fullscreenClosed || lifetime.IsCancellationRequested)
        {
            return;
        }

        RestoreLibrarySelection(gameId);
        if (DetailsScroller.IsVisible && target is { IsEffectivelyVisible: true, IsEnabled: true })
        {
            target.Focus(NavigationMethod.Directional);
        }
        else
        {
            games.Focus(NavigationMethod.Directional);
        }

        UpdateAchievementsActionVisibility();
    }

    private void ClearAchievementsState()
    {
        AchievementsPanel.IsVisible = false;
        achievementGeneration++;
        ClearAchievementRows();
        ClearAchievementDetail();
        achievementGameId = null;
        achievementProvider = null;
        achievementSelectedId = null;
        achievementNextCursor = null;
        achievementRevision = null;
        achievementPageIndex = 0;
        achievementLoading = false;
        achievementPageCursors.Clear();
        achievementPageCursors.Add(null);
        skippedAchievementProviders.Clear();
        achievementsAvailableGameId = null;
        achievementsReturnFocus = null;
        achievementsReturnGame = null;
    }

    private void ClearAchievementRows()
    {
        foreach (var row in achievementRows)
        {
            row.Dispose();
        }

        achievementRows.Clear();
        AchievementRowPanel.Children.Clear();
    }

    private void ClearAchievementDetail()
    {
        achievementDetailArtwork?.Dispose();
        achievementDetailArtwork = null;
        Control<Image>("AchievementDetailImage").Source = null;
        var fallback = Control<TextBlock>("AchievementDetailFallback");
        fallback.Text = "?";
        Control<TextBlock>("AchievementDetailTitle").Text = string.Empty;
        Control<TextBlock>("AchievementDetailState").Text = string.Empty;
        Control<TextBlock>("AchievementDetailText").Text = "Select an achievement to read its details.";
    }

    private void NavigateAchievements(GamepadButton button)
    {
        var focused = FocusManager?.GetFocusedElement();
        var rows = achievementRows.Select(row => (Control)row.Button).ToArray();
        Control[] nav =
        [
            PreviousAchievementButton,
            NextAchievementButton,
            RefreshAchievementButton,
            CloseAchievementsCta,
        ];
        if (button == GamepadButton.Accept)
        {
            if (focused is Button buttonControl
                && (rows.Contains(buttonControl) || nav.Contains(buttonControl)))
            {
                var row = achievementRows.FirstOrDefault(item => ReferenceEquals(item.Button, buttonControl));
                if (row is not null)
                {
                    SelectAchievement(row, focus: true);
                }
                else
                {
                    ClickControllerButton(buttonControl);
                }
            }

            return;
        }

        if (button is GamepadButton.Left or GamepadButton.Right)
        {
            MoveFocus([.. rows, .. nav], focused, button);
            return;
        }

        if (button is GamepadButton.Up or GamepadButton.Down)
        {
            var index = Array.FindIndex(rows, row => ReferenceEquals(row, focused));
            if (index >= 0)
            {
                var next = button == GamepadButton.Up ? index - 1 : index + 1;
                if (next >= 0 && next < rows.Length)
                {
                    rows[next].Focus(NavigationMethod.Directional);
                    rows[next].BringIntoView();
                }
                else
                {
                    (nav.FirstOrDefault(item => item.IsEnabled) ?? CloseAchievementsCta)
                        .Focus(NavigationMethod.Directional);
                }
            }
            else if (button == GamepadButton.Up
                && focused is Control control
                && nav.Contains(control)
                && rows.Length > 0)
            {
                rows[^1].Focus(NavigationMethod.Directional);
                rows[^1].BringIntoView();
            }
            else
            {
                MoveFocus(nav, focused, button);
            }
        }
    }

    private static string NormalizeAchievementMessage(string? message, string fallback)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return fallback;
        }

        var builder = new System.Text.StringBuilder(Math.Min(message.Length, 200));
        foreach (var character in message)
        {
            if (char.IsControl(character) && character is not ('\r' or '\n' or '\t'))
            {
                continue;
            }

            if (builder.Length == 200)
            {
                break;
            }

            builder.Append(character);
        }

        return builder.Length == 0 ? fallback : builder.ToString();
    }

    private static string NormalizeAchievementProviderName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "Achievements";
        }

        var builder = new System.Text.StringBuilder(Math.Min(name.Length, 48));
        foreach (var character in name)
        {
            if (char.IsControl(character))
            {
                continue;
            }

            if (builder.Length == 48)
            {
                break;
            }

            builder.Append(character);
        }

        return builder.Length == 0 ? "Achievements" : builder.ToString();
    }

    private sealed class AchievementRowControl(
        Button button,
        AchievementIcon? artwork,
        PluginAchievementItem item) : IDisposable
    {
        public Button Button { get; } = button;

        public PluginAchievementItem Item { get; } = item;

        public void Dispose() => artwork?.Dispose();
    }

    private sealed class AchievementIcon(
        Image image,
        TextBlock fallback,
        LibraryArtworkLoader loader,
        int decodeWidth) : IDisposable
    {
        private CancellationTokenSource? pending;
        private Bitmap? bitmap;

        public Task ShowAsync(string path)
        {
            Clear();
            var request = new CancellationTokenSource();
            pending = request;
            return LoadAsync(path, request);
        }

        public void Clear()
        {
            pending?.Cancel();
            pending = null;
            image.Source = null;
            fallback.IsVisible = true;
            bitmap?.Dispose();
            bitmap = null;
        }

        public void Dispose() => Clear();

        private async Task LoadAsync(string path, CancellationTokenSource request)
        {
            Bitmap? decoded = null;
            try
            {
                decoded = await loader.LoadBitmapFromPathAsync(path, decodeWidth, request.Token);
                request.Token.ThrowIfCancellationRequested();
                if (decoded is null)
                {
                    return;
                }

                image.Source = bitmap = decoded;
                decoded = null;
                fallback.IsVisible = false;
            }
            catch (OperationCanceledException) when (request.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                Console.Error.WriteLine($"Achievement icon load failed ({exception.GetType().Name}).");
            }
            finally
            {
                decoded?.Dispose();
                if (ReferenceEquals(pending, request))
                {
                    pending = null;
                }

                request.Dispose();
            }
        }
    }
}
