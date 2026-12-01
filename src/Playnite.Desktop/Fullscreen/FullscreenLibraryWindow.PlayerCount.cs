using System.Globalization;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Playnite.Core.Plugins;
using Playnite.Desktop.Plugins;
using Playnite.Desktop.Shell;

namespace Playnite.Desktop.Fullscreen;

public sealed partial class FullscreenLibraryWindow
{
    private int playerCountGeneration;
    private bool playerCountLoading;
    private Guid? playerCountGameId;
    private CancellationTokenSource playerCountCancellation = new();

    /// <summary>Gets the pending player-count load so tests and teardown can await it.</summary>
    internal Task PlayerCountTask { get; private set; } = Task.CompletedTask;

    /// <summary>Gets whether the opt-in online current-player-count setting is enabled.</summary>
    internal bool IsOnlinePlayerCountEnabled => SteamPlayerCountProvider.IsEnabled(model.Plugins.SettingsStore);

    private Grid PlayerCountPanel => Control<Grid>("PlayerCountSection");

    private Button PlayerCountRefresh => Control<Button>("PlayerCountRefreshButton");

    private TextBlock PlayerCountStatusText => Control<TextBlock>("PlayerCountText");

    private void ResetPlayerCount()
    {
        var previous = playerCountCancellation;
        playerCountCancellation = new CancellationTokenSource();
        previous.Cancel();
        previous.Dispose();
        playerCountGeneration++;
        playerCountLoading = false;
        playerCountGameId = null;
        PlayerCountPanel.IsVisible = false;
        PlayerCountRefresh.IsEnabled = true;
        PlayerCountStatusText.Text = string.Empty;
    }

    private void SetSteamPlayerCountPreference(bool enabled)
    {
        model.Plugins.SettingsStore.Set(
            PluginHost.HostStatePluginId,
            SteamPlayerCountProvider.EnabledSettingKey,
            enabled ? "true" : "false");
        if (!enabled)
        {
            ResetPlayerCount();
        }
    }

    private void OnToggleSteamPlayerCount(object? sender, RoutedEventArgs args)
    {
        if (busy)
        {
            return;
        }

        SetSteamPlayerCountPreference(!IsOnlinePlayerCountEnabled);
        UpdateSettingsUi();
    }

    private async void OnRefreshPlayerCount(object? sender, RoutedEventArgs args)
    {
        if (playerCountLoading
            || !DetailsScroller.IsVisible
            || games.SelectedItem is not LibraryRow row
            || row.Id != playerCountGameId)
        {
            return;
        }

        PlayerCountTask = UpdatePlayerCountAsync(row, forceRefresh: true);
        await PlayerCountTask;
    }

    /// <summary>
    /// Loads the current player count only for an explicit details open or refresh. Callers must
    /// be inside the dedicated details flow; nothing here runs for selection, startup, search or tiles.
    /// </summary>
    private async Task UpdatePlayerCountAsync(LibraryRow row, bool forceRefresh = false)
    {
        var generation = ++playerCountGeneration;
        playerCountGameId = row.Id;
        playerCountLoading = false;
        PlayerCountStatusText.Text = string.Empty;
        PlayerCountPanel.IsVisible = false;
        PlayerCountRefresh.IsEnabled = true;

        if (!IsOnlinePlayerCountEnabled
            || !DetailsScroller.IsVisible
            || row.PluginId != StoreCatalog.SteamPluginId)
        {
            return;
        }

        var provider = model.Plugins.GetGamePlayerCountProviders(activateLazy: true)
            .FirstOrDefault(candidate => string.Equals(
                candidate.ProviderId,
                SteamPlayerCountProvider.ProviderIdentifier,
                StringComparison.Ordinal));
        if (provider is null)
        {
            PlayerCountPanel.IsVisible = true;
            PlayerCountStatusText.Text = "Unavailable \u00b7 the current player count could not be fetched.";
            return;
        }

        PlayerCountPanel.IsVisible = true;
        playerCountLoading = true;
        PlayerCountRefresh.IsEnabled = false;
        PlayerCountStatusText.Text = forceRefresh
            ? "Refreshing current player count\u2026"
            : "Loading current player count\u2026";

        var request = new GamePlayerCountRequest(
            row.Id,
            row.PluginId,
            row.GameId,
            forceRefresh);
        var cancellationToken = playerCountCancellation.Token;
        GamePlayerCountResult result;
        try
        {
            result = await provider.GetPlayerCountAsync(request, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception exception)
        {
            result = GamePlayerCountResult.Unavailable(
                provider.ProviderId,
                provider.DisplayName,
                row.Id,
                DateTimeOffset.UtcNow,
                $"The current player count is unavailable right now ({exception.GetType().Name}).");
        }

        if (generation != playerCountGeneration || !IsShowingDetails(row.Id))
        {
            return;
        }

        playerCountLoading = false;
        PlayerCountRefresh.IsEnabled = true;
        RenderPlayerCount(result);
    }

    private void RenderPlayerCount(GamePlayerCountResult result)
    {
        var now = DateTimeOffset.UtcNow;
        if (result.State == GamePlayerCountState.Available && result.PlayerCount is int count)
        {
            var value = $"{count.ToString("N0", CultureInfo.InvariantCulture)} playing now";
            PlayerCountStatusText.Text = result.Stale
                ? $"{value} \u00b7 last known {FormatAge(result.ObservedAt, now)} \u00b7 Refresh to try again"
                : $"{value} \u00b7 updated {FormatAge(result.ObservedAt, now)}";
            return;
        }

        PlayerCountStatusText.Text =
            "Unavailable \u00b7 the current player count could not be fetched. Refresh to try again.";
    }
}
