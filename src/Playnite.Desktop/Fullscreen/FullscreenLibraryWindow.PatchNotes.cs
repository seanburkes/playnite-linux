using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Playnite.Core.Plugins;
using Playnite.Desktop.Plugins;
using Playnite.Desktop.Shell;

namespace Playnite.Desktop.Fullscreen;

public sealed partial class FullscreenLibraryWindow
{
    private int patchNotesGeneration;
    private bool patchNotesLoading;
    private Guid? patchNotesGameId;
    private CancellationTokenSource patchNotesCancellation = new();

    /// <summary>Gets the pending patch-notes load so tests and teardown can await it.</summary>
    internal Task PatchNotesTask { get; private set; } = Task.CompletedTask;

    /// <summary>Gets whether the opt-in online patch-notes setting is currently enabled.</summary>
    internal bool IsOnlinePatchNotesEnabled => SteamPatchNotesProvider.IsEnabled(model.Plugins.SettingsStore);

    private Border PatchNotesPanel => Control<Border>("PatchNotesSection");

    private Button PatchNotesRefresh => Control<Button>("PatchNotesRefreshButton");

    private TextBlock PatchNotesStatus => Control<TextBlock>("PatchNotesStatusText");

    private StackPanel PatchNotesItemsPanel => Control<StackPanel>("PatchNotesItems");

    private void ResetPatchNotes()
    {
        var previous = patchNotesCancellation;
        patchNotesCancellation = new CancellationTokenSource();
        previous.Cancel();
        patchNotesGeneration++;
        patchNotesLoading = false;
        patchNotesGameId = null;
        PatchNotesPanel.IsVisible = false;
        PatchNotesRefresh.IsEnabled = true;
        PatchNotesStatus.Text = string.Empty;
        PatchNotesItemsPanel.Children.Clear();
    }

    private void SetSteamNewsPreference(bool enabled)
    {
        model.Plugins.SettingsStore.Set(
            PluginHost.HostStatePluginId,
            SteamPatchNotesProvider.EnabledSettingKey,
            enabled ? "true" : "false");
        if (!enabled)
        {
            ResetPatchNotes();
        }
    }

    private void OnToggleSteamNews(object? sender, RoutedEventArgs args)
    {
        if (busy)
        {
            return;
        }

        SetSteamNewsPreference(!IsOnlinePatchNotesEnabled);
        UpdateSettingsUi();
    }

    private async void OnRefreshPatchNotes(object? sender, RoutedEventArgs args)
    {
        if (patchNotesLoading
            || !DetailsScroller.IsVisible
            || games.SelectedItem is not LibraryRow row
            || row.Id != patchNotesGameId)
        {
            return;
        }

        PatchNotesTask = UpdatePatchNotesAsync(row, forceRefresh: true);
        await PatchNotesTask;
    }

    /// <summary>
    /// Loads patch notes only for an explicit details open or refresh. Callers must be inside
    /// the dedicated details flow; nothing here runs for selection, startup, search or tiles.
    /// </summary>
    private async Task UpdatePatchNotesAsync(LibraryRow row, bool forceRefresh = false)
    {
        var generation = ++patchNotesGeneration;
        patchNotesGameId = row.Id;
        patchNotesLoading = false;
        PatchNotesItemsPanel.Children.Clear();
        PatchNotesStatus.Text = string.Empty;
        PatchNotesPanel.IsVisible = false;
        PatchNotesRefresh.IsEnabled = true;

        if (!IsOnlinePatchNotesEnabled
            || !DetailsScroller.IsVisible
            || row.PluginId != StoreCatalog.SteamPluginId)
        {
            return;
        }

        var provider = model.Plugins.GetGameSupplementProviders(activateLazy: true)
            .FirstOrDefault(candidate => string.Equals(
                candidate.ProviderId,
                SteamPatchNotesProvider.ProviderIdentifier,
                StringComparison.Ordinal));
        if (provider is null)
        {
            PatchNotesPanel.IsVisible = true;
            PatchNotesStatus.Text = "Online patch notes are unavailable.";
            return;
        }

        PatchNotesPanel.IsVisible = true;
        patchNotesLoading = true;
        PatchNotesRefresh.IsEnabled = false;
        PatchNotesStatus.Text = forceRefresh ? "Refreshing patch notes\u2026" : "Loading patch notes\u2026";

        var request = new GameSupplementRequest(
            row.Id,
            row.PluginId,
            row.GameId,
            CultureInfo.CurrentUICulture.TwoLetterISOLanguageName,
            forceRefresh);
        var cancellationToken = patchNotesCancellation.Token;
        GameSupplementResult result;
        try
        {
            result = await provider.GetSupplementAsync(request, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception exception)
        {
            result = GameSupplementResult.Unavailable(
                provider.ProviderId,
                provider.DisplayName,
                row.Id,
                DateTimeOffset.UtcNow,
                $"Patch notes are unavailable right now ({exception.GetType().Name}).");
        }

        if (generation != patchNotesGeneration || !IsShowingDetails(row.Id))
        {
            return;
        }

        patchNotesLoading = false;
        PatchNotesRefresh.IsEnabled = true;
        RenderPatchNotes(result);
    }

    private void RenderPatchNotes(GameSupplementResult result)
    {
        PatchNotesItemsPanel.Children.Clear();
        var now = DateTimeOffset.UtcNow;
        if (result.Stale && result.Items.Count > 0)
        {
            PatchNotesStatus.Text =
                $"Showing last known patch notes \u00b7 updated {FormatAge(result.ObservedAt, now)} \u00b7 Refresh to try again";
        }
        else if (result.Stale || result.State == GameSupplementState.Unavailable)
        {
            PatchNotesStatus.Text = "Patch notes are unavailable right now. Refresh to try again.";
        }
        else if (result.State == GameSupplementState.Empty)
        {
            PatchNotesStatus.Text = "No patch notes for this game yet.";
        }
        else
        {
            PatchNotesStatus.Text = $"{result.ProviderName} \u00b7 updated {FormatAge(result.ObservedAt, now)}";
        }

        foreach (var item in result.Items.Take(GameSupplementLimits.DisplayedItems))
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

            var meta = new TextBlock
            {
                Text = $"{result.ProviderName} \u00b7 {FormatAge(item.PublishedAt, now)}",
                TextWrapping = TextWrapping.Wrap,
            };
            meta.Classes.Add("muted");

            var row = new StackPanel { Spacing = 2 };
            row.Children.Add(title);
            row.Children.Add(meta);
            if (!string.IsNullOrWhiteSpace(item.Summary))
            {
                row.Children.Add(new TextBlock
                {
                    Text = item.Summary,
                    TextWrapping = TextWrapping.Wrap,
                    MaxLines = 4,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                });
            }

            PatchNotesItemsPanel.Children.Add(row);
        }
    }

    internal static string FormatAge(DateTimeOffset observedAt, DateTimeOffset now)
    {
        var age = now - observedAt;
        if (age < TimeSpan.Zero)
        {
            age = TimeSpan.Zero;
        }

        if (age < TimeSpan.FromMinutes(1))
        {
            return "just now";
        }

        if (age < TimeSpan.FromHours(1))
        {
            var minutes = (int)age.TotalMinutes;
            return $"{minutes.ToString(CultureInfo.InvariantCulture)} minute{(minutes == 1 ? string.Empty : "s")} ago";
        }

        if (age < TimeSpan.FromDays(1))
        {
            var hours = (int)age.TotalHours;
            return $"{hours.ToString(CultureInfo.InvariantCulture)} hour{(hours == 1 ? string.Empty : "s")} ago";
        }

        var days = (int)age.TotalDays;
        return $"{days.ToString(CultureInfo.InvariantCulture)} day{(days == 1 ? string.Empty : "s")} ago";
    }
}
