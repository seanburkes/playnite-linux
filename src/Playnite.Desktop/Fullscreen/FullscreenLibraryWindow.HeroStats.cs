using Avalonia.Controls;
using Avalonia.Media;
using Playnite.Core.Plugins;
using Playnite.Desktop.Shell;

namespace Playnite.Desktop.Fullscreen;

public sealed partial class FullscreenLibraryWindow
{
    private const int MaximumHeroStats = 4;
    private (CancellationTokenSource Cancellation, Task Worker)? heroStatsRequest;
    private LibraryRow? heroStatsRow;

    internal Task HeroStatsTask { get; private set; } = Task.CompletedTask;

    private void UpdateHeroStats(LibraryRow? row, bool refresh = false)
    {
        if (ReferenceEquals(heroStatsRow, row) && !refresh)
        {
            return;
        }

        heroStatsRow = row;
        CancelHeroStats();
        var panel = Control<StackPanel>("ShowcaseHeroPluginStats");
        panel.Children.Clear();
        panel.IsVisible = false;
        if (row is null || !model.Plugins.HasUiSlotProviders(PluginUiSlots.FullscreenHeroStats, PluginSurface.Fullscreen))
        {
            return;
        }

        var request = new CancellationTokenSource();
        var token = request.Token;
        var plugins = model.Plugins;
        var worker = Task.Run(() => plugins.ResolveUiSlotAsync(
            PluginUiSlots.FullscreenHeroStats, row.ToPluginSnapshot(), PluginSurface.Fullscreen, token), token);
        heroStatsRequest = (request, worker);
        HeroStatsTask = RenderHeroStatsAsync(worker, panel, token);
    }

    private async Task RenderHeroStatsAsync(
        Task<IReadOnlyList<PluginUiSlotContribution>> worker, StackPanel panel, CancellationToken token)
    {
        try
        {
            var contributions = await worker.WaitAsync(token);
            token.ThrowIfCancellationRequested();
            foreach (var field in contributions.SelectMany(item => item.Sections ?? [])
                .SelectMany(section => section.Fields ?? []).Take(MaximumHeroStats))
            {
                panel.Children.Add(new TextBlock
                {
                    Text = $"{field.Label}: {field.Value}",
                    TextWrapping = TextWrapping.Wrap,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    MaxLines = 1,
                });
            }

            panel.IsVisible = panel.Children.Count > 0;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }
        catch (Exception exception)
        {
            if (!token.IsCancellationRequested)
            {
                Console.Error.WriteLine($"Could not load fullscreen hero stats ({exception.GetType().Name}).");
            }
        }
        finally
        {
            if (!fullscreenClosed)
            {
                PublishPluginDiagnostics();
            }
        }
    }

    private void CancelHeroStats()
    {
        if (heroStatsRequest is { } request)
        {
            _ = RetireHeroStatsAsync(request.Cancellation, request.Worker);
            heroStatsRequest = null;
        }

        HeroStatsTask = Task.CompletedTask;
    }

    private static async Task RetireHeroStatsAsync(CancellationTokenSource request, Task load)
    {
        using (request)
        {
            try
            {
                await request.CancelAsync().ConfigureAwait(false);
            }
            catch (AggregateException exception)
            {
                Console.Error.WriteLine($"Could not cancel fullscreen hero stats ({exception.GetType().Name}).");
            }

            try
            {
                await load.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (request.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                Console.Error.WriteLine($"Retired fullscreen hero stats failed ({exception.GetType().Name}).");
            }
        }
    }
}
