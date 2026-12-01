using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Playnite.Core.Plugins;
using Playnite.Desktop.Plugins;
using Playnite.Desktop.Shell;
using Playnite.Platform.Linux;
using Playnite.Platform.Sessions;

namespace Playnite.Desktop.Fullscreen;

public sealed partial class FullscreenLibraryWindow
{
    private const int HomeShelfLimit = 6;

    private readonly Dictionary<Image, FullscreenArtwork> homeCovers = [];
    private Control? homeReturnFocus;
    private Guid? homeReturnGame;
    private int homeOpenCount;
    private int homeArtworkLoads;

    /// <summary>Gets whether the host-owned Home route is showing.</summary>
    internal bool IsHomeOpen => HomePanel.IsVisible;

    /// <summary>Gets how many times Home was deliberately opened.</summary>
    internal int HomeOpenCount => homeOpenCount;

    /// <summary>Gets how many realized Home cards requested artwork.</summary>
    internal int HomeArtworkLoads => homeArtworkLoads;

    /// <summary>Gets the pending route-open task so tests and teardown can await it.</summary>
    internal Task HomeTask { get; private set; } = Task.CompletedTask;

    private void AttachHomeQuery()
    {
        if (model.Database is not { } database)
        {
            return;
        }

        foreach (var provider in model.Plugins.GetFullscreenHomeProviders(activateLazy: false))
        {
            if (provider is CouchLibraryPlugin couch)
            {
                couch.AttachDatabase(model.DatabasePath, database);
            }
        }
    }

    private Border HomePanel => Control<Border>("HomeOverlay");

    private ListBox HomeContinueShelf => Control<ListBox>("HomeContinueList");

    private ListBox HomeDiscoverShelf => Control<ListBox>("HomeDiscoverList");

    private void OnCloseHome(object? sender, RoutedEventArgs args) => CloseHome();

    private async void OnMainMenuHome(object? sender, RoutedEventArgs args)
    {
        if (busy || trackedLaunch || HomePanel.IsVisible)
        {
            return;
        }

        homeReturnFocus = games;
        homeReturnGame = (games.SelectedItem as LibraryRow)?.Id;
        CloseMainMenu(restoreFocus: false);
        HomeTask = OpenHomePanelAsync();
        await HomeTask;
    }

    private async Task OpenHomeFromQuickAccessAsync()
    {
        homeReturnFocus = quickAccessReturnFocus;
        homeReturnGame = quickAccessReturnGame ?? (games.SelectedItem as LibraryRow)?.Id;
        QuickAccessPanel.IsVisible = false;
        HomeTask = OpenHomePanelAsync();
        await HomeTask;
    }

    private async Task OpenHomePanelAsync()
    {
        if (fullscreenClosed || lifetime.IsCancellationRequested)
        {
            return;
        }

        homeOpenCount++;
        if (DetailsScroller.IsVisible)
        {
            SetDetailsVisible(false);
        }

        HomePanel.IsVisible = true;
        HomeContinueShelf.ItemsSource = null;
        HomeDiscoverShelf.ItemsSource = null;
        Control<TextBlock>("HomeEmptyText").IsVisible = false;
        Control<TextBlock>("HomeStatusText").Text = "Loading Home\u2026";
        UpdateSheetState();
        UpdateControllerHints();
        try
        {
            var providers = model.Plugins.GetFullscreenHomeProviders(activateLazy: false);
            if (providers.Count == 0)
            {
                ShowHomeEmpty();
                return;
            }

            var shelves = new Dictionary<string, List<FullscreenHomeItem>>(StringComparer.Ordinal);
            foreach (var provider in providers)
            {
                FullscreenHomeSnapshot snapshot;
                try
                {
                    snapshot = await provider.GetHomeAsync(
                        new FullscreenHomeRequest(model.DatabasePath), lifetime.Token);
                }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception exception)
                {
                    Console.Error.WriteLine($"Fullscreen Home provider failed ({exception.GetType().Name}).");
                    continue;
                }

                foreach (var shelf in snapshot.Shelves)
                {
                    if (!shelves.TryGetValue(shelf.Id, out var items))
                    {
                        items = [];
                        shelves[shelf.Id] = items;
                    }

                    foreach (var item in shelf.Items)
                    {
                        if (items.Count == HomeShelfLimit)
                        {
                            break;
                        }

                        if (!items.Any(existing => existing.GameId == item.GameId))
                        {
                            items.Add(item);
                        }
                    }
                }
            }

            if (fullscreenClosed || lifetime.IsCancellationRequested || !HomePanel.IsVisible)
            {
                return;
            }

            var continueCards = Cards(shelves.GetValueOrDefault("continue", []));
            var discoverCards = Cards(shelves.GetValueOrDefault("discover", []));
            HomeContinueShelf.ItemsSource = continueCards;
            HomeDiscoverShelf.ItemsSource = discoverCards;
            Control<TextBlock>("HomeStatusText").Text = string.Empty;
            var empty = continueCards.Count == 0 && discoverCards.Count == 0;
            Control<TextBlock>("HomeEmptyText").IsVisible = empty;
            UpdateControllerHints();
            FocusHomeShelf();
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            return;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"Fullscreen Home load failed ({exception.GetType().Name}).");
            ShowHomeEmpty();
        }
    }

    private void ShowHomeEmpty()
    {
        Control<TextBlock>("HomeStatusText").Text = string.Empty;
        Control<TextBlock>("HomeEmptyText").IsVisible = true;
        Control<Button>("CloseHomeButton").Focus(NavigationMethod.Directional);
    }

    private static IReadOnlyList<FullscreenHomeCard> Cards(IReadOnlyList<FullscreenHomeItem> items) =>
        items.Take(HomeShelfLimit)
            .Select(item => new FullscreenHomeCard(
                item.GameId,
                item.Name,
                item.Reason,
                BuildArtworkRow(item)))
            .ToArray();

    private static LibraryRow BuildArtworkRow(FullscreenHomeItem item)
    {
        var steamAppId = item.SourcePluginId == StoreCatalog.SteamPluginId
            && uint.TryParse(item.StoreGameId, out var appId) && appId != 0
            ? appId
            : (uint?)null;
        return new LibraryRow(item.GameId, item.Name, item.StoreGameId ?? item.GameId.ToString("D"))
        {
            PluginId = item.SourcePluginId,
            IsSteam = item.SourcePluginId == StoreCatalog.SteamPluginId,
            SteamPlayAppId = steamAppId,
            CoverImage = item.CoverImage,
            BackgroundImage = item.BackgroundImage,
        };
    }

    private void FocusHomeShelf()
    {
        if (HomeContinueShelf.ItemCount > 0)
        {
            HomeContinueShelf.SelectedIndex = 0;
            HomeContinueShelf.Focus(NavigationMethod.Directional);
        }
        else if (HomeDiscoverShelf.ItemCount > 0)
        {
            HomeDiscoverShelf.SelectedIndex = 0;
            HomeDiscoverShelf.Focus(NavigationMethod.Directional);
        }
        else
        {
            Control<Button>("CloseHomeButton").Focus(NavigationMethod.Directional);
        }
    }

    private void NavigateHome(GamepadButton button, IInputElement? focused)
    {
        if (button == GamepadButton.Accept)
        {
            if (focused is Button buttonTarget)
            {
                ClickControllerButton(buttonTarget);
            }
            else if (CurrentHomeCard(focused) is { } card)
            {
                _ = ActivateHomeCardAsync(card);
            }
            else if (HomeContinueShelf.SelectedItem is FullscreenHomeCard continueCard)
            {
                _ = ActivateHomeCardAsync(continueCard);
            }
            else if (HomeDiscoverShelf.SelectedItem is FullscreenHomeCard discoverCard)
            {
                _ = ActivateHomeCardAsync(discoverCard);
            }

            return;
        }

        if (button is GamepadButton.Left or GamepadButton.Right)
        {
            var list = HomeContinueShelf.IsKeyboardFocusWithin ? HomeContinueShelf
                : HomeDiscoverShelf.IsKeyboardFocusWithin ? HomeDiscoverShelf
                : HomeContinueShelf.ItemCount > 0 ? HomeContinueShelf : HomeDiscoverShelf;
            var offset = button == GamepadButton.Left ? -1 : 1;
            if (list.ItemCount == 0)
            {
                return;
            }

            list.SelectedIndex = Math.Clamp(list.SelectedIndex + offset, 0, list.ItemCount - 1);
            list.Focus(NavigationMethod.Directional);
            return;
        }

        if (button is not (GamepadButton.Up or GamepadButton.Down))
        {
            return;
        }

        if (button == GamepadButton.Up)
        {
            if (HomeDiscoverShelf.IsKeyboardFocusWithin && HomeContinueShelf.ItemCount > 0)
            {
                HomeContinueShelf.Focus(NavigationMethod.Directional);
            }
            else if (HomeContinueShelf.IsKeyboardFocusWithin
                || HomeDiscoverShelf.IsKeyboardFocusWithin
                || focused == Control<Button>("CloseHomeButton"))
            {
                // The Summary action is reachable even when both shelves are empty.
                Control<Button>("HomeSummaryButton").Focus(NavigationMethod.Directional);
            }

            return;
        }

        if (focused == Control<Button>("HomeSummaryButton"))
        {
            FocusHomeShelf();
        }
        else if (HomeContinueShelf.IsKeyboardFocusWithin && HomeDiscoverShelf.ItemCount > 0)
        {
            HomeDiscoverShelf.Focus(NavigationMethod.Directional);
        }
        else if (focused != Control<Button>("CloseHomeButton"))
        {
            Control<Button>("CloseHomeButton").Focus(NavigationMethod.Directional);
        }
    }

    private static FullscreenHomeCard? CurrentHomeCard(IInputElement? focused) => focused switch
    {
        ListBox { SelectedItem: FullscreenHomeCard card } => card,
        ListBoxItem { DataContext: FullscreenHomeCard card } => card,
        _ => null,
    };

    private async Task ActivateHomeCardAsync(FullscreenHomeCard card)
    {
        if (busy || lifetime.IsCancellationRequested)
        {
            return;
        }

        var returnGame = homeReturnGame;
        CloseHome(restore: false);
        if (model.Rows.FirstOrDefault(row => row.Id == card.GameId) is null)
        {
            if (await model.GetStoredGameAsync(card.GameId, lifetime.Token) is null)
            {
                RestoreLibrarySelection(returnGame);
                SetStatus($"{card.Name} is no longer in the library.");
                games.Focus(NavigationMethod.Directional);
                return;
            }

            // The current search, source or collection may exclude the chosen title; clear
            // every filter so the existing details path can still open it.
            await LoadPageAsync(() => model.ResetFiltersAsync(lifetime.Token), card.GameId);
        }

        if (lifetime.IsCancellationRequested)
        {
            return;
        }

        var row = model.Rows.FirstOrDefault(item => item.Id == card.GameId);
        if (row is null)
        {
            RestoreLibrarySelection(returnGame);
            SetStatus($"{card.Name} is no longer in the library.");
            games.Focus(NavigationMethod.Directional);
            return;
        }

        var index = -1;
        for (var i = 0; i < model.Rows.Count; i++)
        {
            if (model.Rows[i].Id == card.GameId)
            {
                index = i;
                break;
            }
        }

        if (index >= 0)
        {
            games.SelectedIndex = index;
            games.ScrollIntoView(index);
        }

        await OpenDetailsAsync(row);
    }

    private void CloseHome(bool restore = true)
    {
        if (!HomePanel.IsVisible && quickAccessRoutes.Count == 0)
        {
            return;
        }

        var returnFocus = homeReturnFocus;
        var returnGame = homeReturnGame;
        if (SummaryPanel.IsVisible)
        {
            SummaryPanel.IsVisible = false;
            Control<StackPanel>("SummaryTopGames").Children.Clear();
        }

        HomePanel.IsVisible = false;
        quickAccessRoutes.Clear();
        homeReturnFocus = null;
        homeReturnGame = null;
        ClearHomeCards();
        UpdateSheetState();
        UpdateControllerHints();

        if (!restore || fullscreenClosed || lifetime.IsCancellationRequested)
        {
            return;
        }

        RestoreLibrarySelection(returnGame ?? (games.SelectedItem as LibraryRow)?.Id);
        if (returnFocus is { IsEffectivelyVisible: true, IsEnabled: true })
        {
            returnFocus.Focus(NavigationMethod.Directional);
        }
        else
        {
            games.Focus(NavigationMethod.Directional);
        }

        UpdateActions();
    }

    private void ClearHomeCards()
    {
        HomeContinueShelf.ItemsSource = null;
        HomeDiscoverShelf.ItemsSource = null;
        Control<TextBlock>("HomeEmptyText").IsVisible = false;
        Control<TextBlock>("HomeStatusText").Text = string.Empty;
    }

    private void OnHomeCoverLoaded(object? sender, RoutedEventArgs args)
    {
        if (sender is Image image && !homeCovers.ContainsKey(image))
        {
            homeCovers.Add(image, new FullscreenArtwork(image, ArtworkLoader, ArtworkSlot.Cover, 220));
            image.DataContextChanged += OnHomeCoverChanged;
            OnHomeCoverChanged(image, EventArgs.Empty);
        }
    }

    private void OnHomeCoverChanged(object? sender, EventArgs args)
    {
        if (sender is Image image && homeCovers.TryGetValue(image, out var artwork)
            && image.DataContext is FullscreenHomeCard card)
        {
            homeArtworkLoads++;
            _ = artwork.ShowAsync(card.Row);
        }
    }

    private void OnHomeCoverUnloaded(object? sender, RoutedEventArgs args)
    {
        if (sender is Image image && homeCovers.Remove(image, out var artwork))
        {
            image.DataContextChanged -= OnHomeCoverChanged;
            artwork.Dispose();
        }
    }

    private void DisposeHomeArtwork()
    {
        foreach (var (image, artwork) in homeCovers)
        {
            image.DataContextChanged -= OnHomeCoverChanged;
            artwork.Dispose();
        }

        homeCovers.Clear();
    }
}
