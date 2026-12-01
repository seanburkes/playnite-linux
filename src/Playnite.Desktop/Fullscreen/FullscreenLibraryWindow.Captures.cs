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
    private const int CaptureFallbackColumns = 4;

    private readonly List<CaptureCard> captureCards = [];
    private readonly List<string?> capturePageCursors = [null];
    private readonly HashSet<string> skippedCaptureProviders = new(StringComparer.Ordinal);
    private ICaptureProvider? captureProvider;
    private string captureProviderName = "Local captures";
    private Guid? captureGameId;
    private string? captureSelectedId;
    private string? captureNextCursor;
    private string? captureRevision;
    private bool captureLoading;
    private int captureGeneration;
    private string? capturePendingNotice;
    private int capturePageIndex;
    private Guid? capturesAvailableGameId;
    private Control? capturesReturnFocus;
    private Guid? capturesReturnGame;
    private CaptureArtwork? capturePreviewArtwork;
    private Border? capturesPanelCache;
    private Button? capturesActionButtonCache;

    /// <summary>Gets the pending captures page load so tests and teardown can await it.</summary>
    internal Task CapturesTask { get; private set; } = Task.CompletedTask;

    /// <summary>Gets how many capture pages have been rendered for this window.</summary>
    internal int CapturePageLoadCount { get; private set; }

    /// <summary>Gets the provider revision reported by the last rendered page.</summary>
    internal string? CaptureRevision => captureRevision;

    private Border CapturesPanel => capturesPanelCache ??= Control<Border>("CapturesOverlay");

    private WrapPanel CaptureCardPanel => Control<WrapPanel>("CaptureCards");

    private Button PreviousCaptureButton => Control<Button>("CapturesPreviousButton");

    private Button NextCaptureButton => Control<Button>("CapturesNextButton");

    private Button RefreshCaptureButton => Control<Button>("CapturesRefreshButton");

    private Button CloseCapturesCta => Control<Button>("CloseCapturesButton");

    private Button CapturesActionButton => capturesActionButtonCache ??= Control<Button>("CapturesButton");

    /// <summary>Hides a stale Captures action while a different game's details load.</summary>
    private void ResetCapturesAvailability()
    {
        capturesAvailableGameId = null;
        CapturesActionButton.IsVisible = false;
    }

    /// <summary>
    /// Cheaply checks whether any capture provider can return at least one item for the game.
    /// The check runs off the UI thread and only reveals the action when a result is earned.
    /// </summary>
    private async Task UpdateCapturesAvailabilityAsync(LibraryRow row)
    {
        if (!HasDedicatedDetails)
        {
            return;
        }

        foreach (var provider in model.Plugins.GetCaptureProviders(activateLazy: true))
        {
            bool available;
            try
            {
                available = await provider.HasCapturesAsync(row.Id, lifetime.Token);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                Console.Error.WriteLine($"Capture availability check failed ({exception.GetType().Name}).");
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

            capturesAvailableGameId = row.Id;
            UpdateCapturesActionVisibility();
            return;
        }
    }

    private void UpdateCapturesActionVisibility()
    {
        CapturesActionButton.IsVisible = IsImmersiveDetailsOpen
            && capturesAvailableGameId is Guid id
            && games.SelectedItem is LibraryRow row
            && row.Id == id;
    }

    private async void OnOpenCaptures(object? sender, RoutedEventArgs args)
    {
        if (!IsImmersiveDetailsOpen
            || CapturesPanel.IsVisible
            || games.SelectedItem is not LibraryRow row
            || capturesAvailableGameId != row.Id)
        {
            return;
        }

        await OpenCapturesAsync(row);
    }

    private async Task OpenCapturesAsync(LibraryRow row)
    {
        if (fullscreenClosed || lifetime.IsCancellationRequested)
        {
            return;
        }

        capturesReturnFocus = CapturesActionButton;
        capturesReturnGame = row.Id;
        captureGeneration++;
        captureGameId = row.Id;
        captureProvider = null;
        captureSelectedId = null;
        captureNextCursor = null;
        captureRevision = null;
        capturePageIndex = 0;
        capturePageCursors.Clear();
        capturePageCursors.Add(null);
        skippedCaptureProviders.Clear();
        capturePendingNotice = null;
        ClearCaptureCards();
        ClearCapturePreview();
        Control<TextBlock>("CapturesGameText").Text = row.Name;
        Control<TextBlock>("CapturesPageText").Text = string.Empty;
        Control<TextBlock>("CapturesStatusText").Text = "Loading captures\u2026";
        Control<TextBlock>("CapturesEmptyText").IsVisible = false;
        CapturesPanel.IsVisible = true;
        UpdateSheetState();
        UpdateControllerHints();
        UpdateCaptureNav();
        if (IsVisible)
        {
            UpdateLayout();
        }

        CapturesTask = LoadCapturePageAsync(resetProvider: true);
        await CapturesTask;
    }

    private async Task LoadCapturePageAsync(bool resetProvider)
    {
        if (captureGameId is not Guid gameId || !CapturesPanel.IsVisible)
        {
            return;
        }

        var generation = captureGeneration;
        captureLoading = true;
        UpdateCaptureNav();
        var token = lifetime.Token;
        try
        {
            if (resetProvider)
            {
                captureProvider = await ResolveCaptureProviderAsync(gameId, token);
            }

            if (generation != captureGeneration)
            {
                return;
            }

            if (captureProvider is null)
            {
                ShowCapturesEmptyState();
                return;
            }

            captureProviderName = NormalizeProviderName(captureProvider.DisplayName);
            var cursor = capturePageCursors[capturePageIndex];
            for (var attempt = 0; attempt < 8; attempt++)
            {
                if (captureProvider is not { } provider)
                {
                    ShowCapturesEmptyState();
                    return;
                }

                CapturePage page;
                try
                {
                    page = await provider.GetCapturesAsync(
                        new CapturePageRequest(gameId, cursor, CapturePageLimits.DefaultPageSize),
                        token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    Console.Error.WriteLine($"Capture provider failed ({exception.GetType().Name}).");
                    if (await SkipCaptureProviderAsync(gameId, token))
                    {
                        cursor = null;
                        continue;
                    }

                    ShowCapturesFailure("Could not load captures.");
                    return;
                }

                if (token.IsCancellationRequested
                    || generation != captureGeneration
                    || !CapturesPanel.IsVisible
                    || captureGameId != gameId)
                {
                    return;
                }

                // A changed revision means the cursor belongs to different content. Rewind
                // to the first page instead of showing an unknown slice under a stale label.
                if (!resetProvider
                    && capturePageIndex > 0
                    && captureRevision is not null
                    && !string.Equals(captureRevision, page.Revision, StringComparison.Ordinal))
                {
                    capturePageIndex = 0;
                    capturePageCursors.Clear();
                    capturePageCursors.Add(null);
                    captureNextCursor = null;
                    cursor = null;
                    capturePendingNotice = "Captures changed; showing the first page.";
                    continue;
                }

                captureRevision = page.Revision;
                if (!page.Succeeded)
                {
                    var message = string.IsNullOrWhiteSpace(page.Error)
                        ? "Could not load captures."
                        : page.Error;
                    if (await SkipCaptureProviderAsync(gameId, token))
                    {
                        cursor = null;
                        continue;
                    }

                    ShowCapturesFailure(message);
                    return;
                }

                RenderCapturePage(page);
                return;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"Capture page load failed ({exception.GetType().Name}).");
            ShowCapturesFailure("Could not load captures.");
        }
        finally
        {
            if (generation == captureGeneration)
            {
                captureLoading = false;
                UpdateCaptureNav();
            }
        }
    }

    private async Task<bool> SkipCaptureProviderAsync(Guid gameId, CancellationToken token)
    {
        if (captureProvider is { } failed)
        {
            skippedCaptureProviders.Add(failed.ProviderId);
        }

        captureProvider = null;
        captureRevision = null;
        captureNextCursor = null;
        capturePageIndex = 0;
        capturePageCursors.Clear();
        capturePageCursors.Add(null);
        captureProvider = await ResolveCaptureProviderAsync(gameId, token);
        if (captureProvider is null)
        {
            return false;
        }

        captureProviderName = NormalizeProviderName(captureProvider.DisplayName);
        return true;
    }

    private async Task<ICaptureProvider?> ResolveCaptureProviderAsync(Guid gameId, CancellationToken token)
    {
        foreach (var provider in model.Plugins.GetCaptureProviders(activateLazy: true))
        {
            if (skippedCaptureProviders.Contains(provider.ProviderId))
            {
                continue;
            }

            try
            {
                if (await provider.HasCapturesAsync(gameId, token))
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
                Console.Error.WriteLine($"Capture provider probe failed ({exception.GetType().Name}).");
            }
        }

        return null;
    }

    private void RenderCapturePage(CapturePage page)
    {
        ClearCaptureCards();
        Control<TextBlock>("CapturesStatusText").Text = capturePendingNotice ?? string.Empty;
        capturePendingNotice = null;
        var empty = Control<TextBlock>("CapturesEmptyText");
        empty.IsVisible = page.Items.Count == 0;
        empty.Text = page.TotalCount == 0
            ? "No captures for this game yet."
            : "No more captures on this page.";
        captureNextCursor = page.NextCursor;
        foreach (var item in page.Items)
        {
            var card = CreateCaptureCard(item);
            captureCards.Add(card);
            CaptureCardPanel.Children.Add(card.Button);
        }

        var pages = Math.Max(1,
            (page.TotalCount + CapturePageLimits.DefaultPageSize - 1) / CapturePageLimits.DefaultPageSize);
        Control<TextBlock>("CapturesPageText").Text = string.Create(
            CultureInfo.CurrentCulture,
            $"Page {capturePageIndex + 1} of {pages} \u00b7 {page.TotalCount} captures");
        CapturePageLoadCount++;
        UpdateCaptureNav();

        var selected = captureCards.FirstOrDefault(card =>
                string.Equals(card.Item.CaptureId, captureSelectedId, StringComparison.Ordinal))
            ?? captureCards.FirstOrDefault();
        if (selected is not null)
        {
            SelectCapture(selected, focus: true);
        }
        else
        {
            ClearCapturePreview();
            Control<Button>("CloseCapturesButton").Focus(NavigationMethod.Directional);
        }
    }

    private CaptureCard CreateCaptureCard(PluginCaptureItem item)
    {
        var fallback = new TextBlock
        {
            Text = item.CapturedAt.ToLocalTime().ToString("g", CultureInfo.CurrentCulture),
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            Margin = new Thickness(8),
        };
        var image = new Image { Stretch = Stretch.UniformToFill };
        var frame = new Border
        {
            Height = 120,
            CornerRadius = new CornerRadius(6),
            ClipToBounds = true,
            Background = this.TryFindResource("PlayniteInputBackgroundBrush", out var background)
                && background is IBrush backgroundBrush
                ? backgroundBrush
                : Brushes.Transparent,
            Child = new Grid { Children = { fallback, image } },
        };
        var caption = new TextBlock
        {
            Text = $"{item.CapturedAt.ToLocalTime().ToString("d", CultureInfo.CurrentCulture)} \u00b7 {captureProviderName}",
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 2,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Classes = { "muted" },
        };
        var button = new Button
        {
            Content = new StackPanel { Spacing = 6, Children = { frame, caption } },
            Tag = item.CaptureId,
            Classes = { "capture-card" },
        };
        AutomationProperties.SetName(button,
            $"Capture {item.CapturedAt.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)} from {captureProviderName}");
        var artwork = new CaptureArtwork(image, fallback, ArtworkLoader, 320, failureText: null);
        var card = new CaptureCard(button, artwork, item);
        button.Click += (_, _) => SelectCapture(card, focus: false);
        _ = artwork.ShowAsync(item.ThumbnailPath ?? item.MediaPath);
        return card;
    }

    private void SelectCapture(CaptureCard card, bool focus)
    {
        captureSelectedId = card.Item.CaptureId;
        foreach (var other in captureCards)
        {
            other.Button.Classes.Set("active", ReferenceEquals(other, card));
        }

        var dimensions = card.Item is { Width: int width, Height: int height }
            ? $" \u00b7 {width}\u00d7{height}"
            : string.Empty;
        Control<TextBlock>("CapturePreviewFallback").Text = "Loading capture\u2026";
        Control<TextBlock>("CapturePreviewCaption").Text =
            $"{card.Item.CapturedAt.ToLocalTime().ToString("f", CultureInfo.CurrentCulture)} \u00b7 {captureProviderName}{dimensions}";
        capturePreviewArtwork ??= new CaptureArtwork(
            Control<Image>("CapturePreviewImage"),
            Control<TextBlock>("CapturePreviewFallback"),
            ArtworkLoader,
            960,
            failureText: "Preview unavailable");
        _ = capturePreviewArtwork.ShowAsync(card.Item.MediaPath);
        if (focus)
        {
            card.Button.Focus(NavigationMethod.Directional);
        }
    }

    private void ShowCapturesEmptyState()
    {
        ClearCaptureCards();
        ClearCapturePreview();
        captureNextCursor = null;
        Control<TextBlock>("CapturesStatusText").Text = string.Empty;
        Control<TextBlock>("CapturesPageText").Text = string.Empty;
        var empty = Control<TextBlock>("CapturesEmptyText");
        empty.Text = "No captures for this game yet.";
        empty.IsVisible = true;
        UpdateCaptureNav();
        if (!fullscreenClosed && !lifetime.IsCancellationRequested)
        {
            CloseCapturesCta.Focus(NavigationMethod.Directional);
        }
    }

    private void ShowCapturesFailure(string message)
    {
        ClearCaptureCards();
        ClearCapturePreview();
        captureNextCursor = null;
        Control<TextBlock>("CapturesStatusText").Text = message;
        Control<TextBlock>("CapturesPageText").Text = string.Empty;
        var empty = Control<TextBlock>("CapturesEmptyText");
        empty.Text = "Captures could not be loaded. Use Refresh to try again.";
        empty.IsVisible = true;
        UpdateCaptureNav();
        if (!fullscreenClosed && !lifetime.IsCancellationRequested)
        {
            CloseCapturesCta.Focus(NavigationMethod.Directional);
        }
    }

    private void UpdateCaptureNav()
    {
        PreviousCaptureButton.IsEnabled = !captureLoading && capturePageIndex > 0;
        NextCaptureButton.IsEnabled = !captureLoading && captureNextCursor is not null;
        RefreshCaptureButton.IsEnabled = !captureLoading;
    }

    private async void OnCapturesNext(object? sender, RoutedEventArgs args)
    {
        if (captureLoading || captureNextCursor is null || !CapturesPanel.IsVisible)
        {
            return;
        }

        capturePageIndex++;
        if (capturePageCursors.Count <= capturePageIndex)
        {
            capturePageCursors.Add(captureNextCursor);
        }

        CapturesTask = LoadCapturePageAsync(resetProvider: false);
        await CapturesTask;
    }

    private async void OnCapturesPrevious(object? sender, RoutedEventArgs args)
    {
        if (captureLoading || capturePageIndex == 0 || !CapturesPanel.IsVisible)
        {
            return;
        }

        capturePageIndex--;
        CapturesTask = LoadCapturePageAsync(resetProvider: false);
        await CapturesTask;
    }

    private async void OnCapturesRefresh(object? sender, RoutedEventArgs args)
    {
        if (captureLoading || !CapturesPanel.IsVisible)
        {
            return;
        }

        capturePageIndex = 0;
        capturePageCursors.Clear();
        capturePageCursors.Add(null);
        captureNextCursor = null;
        Control<TextBlock>("CapturesStatusText").Text = "Refreshing captures\u2026";
        CapturesTask = LoadCapturePageAsync(resetProvider: true);
        await CapturesTask;
    }

    private void OnCloseCaptures(object? sender, RoutedEventArgs args) => CloseCaptures();

    private void CloseCaptures()
    {
        if (!CapturesPanel.IsVisible)
        {
            return;
        }

        CapturesPanel.IsVisible = false;
        captureGeneration++;
        ClearCaptureCards();
        ClearCapturePreview();
        captureGameId = null;
        captureProvider = null;
        captureSelectedId = null;
        captureNextCursor = null;
        captureRevision = null;
        capturePageIndex = 0;
        capturePageCursors.Clear();
        capturePageCursors.Add(null);
        UpdateSheetState();
        UpdateControllerHints();
        var gameId = capturesReturnGame;
        var target = capturesReturnFocus;
        capturesReturnGame = null;
        capturesReturnFocus = null;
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

        UpdateCapturesActionVisibility();
    }

    private void ClearCapturesState()
    {
        CapturesPanel.IsVisible = false;
        captureGeneration++;
        ClearCaptureCards();
        ClearCapturePreview();
        captureGameId = null;
        captureProvider = null;
        captureSelectedId = null;
        captureNextCursor = null;
        captureRevision = null;
        capturePageIndex = 0;
        capturePageCursors.Clear();
        capturePageCursors.Add(null);
        skippedCaptureProviders.Clear();
        capturesAvailableGameId = null;
        capturesReturnFocus = null;
        capturesReturnGame = null;
    }

    private void ClearCaptureCards()
    {
        foreach (var card in captureCards)
        {
            card.Dispose();
        }

        captureCards.Clear();
        CaptureCardPanel.Children.Clear();
    }

    private void ClearCapturePreview()
    {
        capturePreviewArtwork?.Dispose();
        capturePreviewArtwork = null;
        Control<Image>("CapturePreviewImage").Source = null;
        var fallback = Control<TextBlock>("CapturePreviewFallback");
        fallback.Text = "Select a capture to preview it.";
        fallback.IsVisible = true;
        Control<TextBlock>("CapturePreviewCaption").Text = string.Empty;
    }

    private void NavigateCaptures(GamepadButton button)
    {
        var focused = FocusManager?.GetFocusedElement();
        var cards = captureCards.Select(card => (Control)card.Button).ToArray();
        Control[] nav = [PreviousCaptureButton, NextCaptureButton, RefreshCaptureButton, CloseCapturesCta];
        if (button == GamepadButton.Accept)
        {
            if (focused is Button buttonControl)
            {
                var card = captureCards.FirstOrDefault(item => ReferenceEquals(item.Button, buttonControl));
                if (card is not null)
                {
                    SelectCapture(card, focus: true);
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
            MoveFocus([.. cards, .. nav], focused, button);
            return;
        }

        if (button is GamepadButton.Up or GamepadButton.Down)
        {
            var index = Array.FindIndex(cards, card => ReferenceEquals(card, focused));
            if (index >= 0)
            {
                var columns = CaptureColumns(cards.Length);
                var next = button == GamepadButton.Up
                    ? index - columns
                    : index + columns;
                if (next >= 0 && next < cards.Length)
                {
                    cards[next].Focus(NavigationMethod.Directional);
                    cards[next].BringIntoView();
                }
                else if (button == GamepadButton.Down)
                {
                    (nav.FirstOrDefault(item => item.IsEnabled) ?? CloseCapturesCta)
                        .Focus(NavigationMethod.Directional);
                }
            }
            else if (button == GamepadButton.Up
                && focused is Control control
                && nav.Contains(control))
            {
                cards[^1].Focus(NavigationMethod.Directional);
                cards[^1].BringIntoView();
            }
            else
            {
                MoveFocus(nav, focused, button);
            }
        }
    }

    private int CaptureColumns(int cardCount)
    {
        if (cardCount <= 1)
        {
            return 1;
        }

        var available = CaptureCardPanel.Bounds.Width;
        if (available <= 0)
        {
            return Math.Min(CaptureFallbackColumns, cardCount);
        }

        var cardWidth = captureCards[0].Button.Bounds.Width;
        if (cardWidth <= 0)
        {
            cardWidth = 200;
        }

        var spacing = CaptureCardPanel.ItemSpacing;
        var columns = (int)Math.Floor((available + spacing) / (cardWidth + spacing));
        return Math.Clamp(columns, 1, cardCount);
    }

    private static string NormalizeProviderName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "Captures";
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

        return builder.Length == 0 ? "Captures" : builder.ToString();
    }

    private sealed class CaptureCard(Button button, CaptureArtwork artwork, PluginCaptureItem item) : IDisposable
    {
        public Button Button { get; } = button;

        public PluginCaptureItem Item { get; } = item;

        public void Dispose() => artwork.Dispose();
    }

    private sealed class CaptureArtwork(
        Image image,
        TextBlock fallback,
        LibraryArtworkLoader loader,
        int decodeWidth,
        string? failureText) : IDisposable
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

        public void Dispose() => Clear();

        private void Clear()
        {
            pending?.Cancel();
            pending = null;
            image.Source = null;
            fallback.IsVisible = true;
            bitmap?.Dispose();
            bitmap = null;
        }

        private async Task LoadAsync(string path, CancellationTokenSource request)
        {
            Bitmap? decoded = null;
            try
            {
                decoded = await loader.LoadBitmapFromPathAsync(path, decodeWidth, request.Token);
                request.Token.ThrowIfCancellationRequested();
                if (decoded is null)
                {
                    ShowFailure();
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
                Console.Error.WriteLine($"Capture artwork load failed ({exception.GetType().Name}).");
                ShowFailure();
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

        private void ShowFailure()
        {
            if (string.IsNullOrEmpty(failureText))
            {
                return;
            }

            fallback.Text = failureText;
            fallback.IsVisible = true;
        }
    }
}
