using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Playnite.Core.Library;
using Playnite.Platform.Linux;
using Playnite.Platform.Sessions;

namespace Playnite.Desktop.Fullscreen;

public sealed partial class FullscreenLibraryWindow
{
    private enum SummaryInvoker
    {
        Home,
        MainMenu,
    }

    private LibrarySummaryPresenter? summaryPresenter;
    private SummaryInvoker summaryInvoker;
    private LibrarySummaryPeriodKind summaryKind = LibrarySummaryPeriodKind.Month;
    private int summaryYear;
    private int summaryMonth;
    private int summaryOpenCount;
    private int summaryLoadGeneration;

    /// <summary>Gets how many times the Summary route was deliberately opened.</summary>
    internal int SummaryOpenCount => summaryOpenCount;

    /// <summary>Gets how many summary snapshots were read from the library.</summary>
    internal int SummaryQueryCount => summaryPresenter?.QueryCount ?? 0;

    /// <summary>Gets the number of retained period snapshots.</summary>
    internal int SummaryCacheEntryCount => summaryPresenter?.CacheEntryCount ?? 0;

    /// <summary>Gets or sets the explicit timezone used for period boundaries.</summary>
    internal TimeZoneInfo SummaryTimeZone { get; set; } = TimeZoneInfo.Local;

    /// <summary>Gets or sets the explicit clock used to pick the initial local period.</summary>
    internal TimeProvider SummaryTimeProvider { get; set; } = TimeProvider.System;

    /// <summary>Gets the pending summary load so tests and teardown can await it.</summary>
    internal Task SummaryTask { get; private set; } = Task.CompletedTask;

    private Border SummaryPanel => Control<Border>("SummaryOverlay");

    private StackPanel SummaryTopGameList => Control<StackPanel>("SummaryTopGames");

    private void AttachSummaryQuery()
    {
        if (model.Database is not { } database)
        {
            return;
        }

        summaryPresenter ??= new LibrarySummaryPresenter(new SqliteLibraryInsightsQuery(database, model.DatabasePath));
    }

    private async void OnHomeSummary(object? sender, RoutedEventArgs args)
    {
        if (!HomePanel.IsVisible || busy)
        {
            return;
        }

        await OpenSummaryAsync(SummaryInvoker.Home);
    }

    private async void OnMainMenuSummary(object? sender, RoutedEventArgs args)
    {
        if (!MainMenuPanel.IsVisible || busy)
        {
            return;
        }

        // Keep the invoking sheet mounted behind the summary so Back returns to the same row
        // without a second sheet-state transition over a large library.
        await OpenSummaryAsync(SummaryInvoker.MainMenu);
    }

    private async Task OpenSummaryAsync(SummaryInvoker invoker)
    {
        if (fullscreenClosed || lifetime.IsCancellationRequested || busy || trackedLaunch || SummaryPanel.IsVisible)
        {
            return;
        }

        AttachSummaryQuery();
        if (summaryPresenter is null)
        {
            SetStatus("Library summary is unavailable.");
            return;
        }

        summaryInvoker = invoker;
        summaryKind = LibrarySummaryPeriodKind.Month;
        var localNow = TimeZoneInfo.ConvertTime(SummaryTimeProvider.GetUtcNow(), SummaryTimeZone);
        summaryYear = localNow.Year;
        summaryMonth = localNow.Month;
        summaryOpenCount++;
        SummaryPanel.IsVisible = true;
        ClearSummaryValues(includeLifetime: true);
        Control<TextBlock>("SummaryStatusText").Text = "Loading library summary\u2026";
        UpdateSummaryPeriodControls();
        UpdateSheetState();
        UpdateControllerHints();
        SummaryTask = LoadSummaryAsync();
        await SummaryTask;
        if (SummaryPanel.IsVisible)
        {
            if (IsVisible)
            {
                UpdateLayout();
            }

            Control<Button>("SummaryMonthButton").Focus(NavigationMethod.Directional);
        }
    }

    private async Task LoadSummaryAsync()
    {
        var generation = ++summaryLoadGeneration;
        if (summaryPresenter is not null)
        {
            var request = new LibrarySummaryRequest(
                summaryKind,
                summaryYear,
                summaryMonth,
                SummaryTimeZone,
                LibrarySummaryLimits.MaxTopGames);
            try
            {
                var snapshot = await summaryPresenter.GetAsync(request, lifetime.Token);
                if (generation != summaryLoadGeneration
                    || fullscreenClosed || lifetime.IsCancellationRequested || !SummaryPanel.IsVisible)
                {
                    return;
                }

                RenderSummary(snapshot);
                return;
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                Console.Error.WriteLine($"Fullscreen Library Summary failed ({exception.GetType().Name}).");
            }
        }

        if (generation == summaryLoadGeneration
            && SummaryPanel.IsVisible && !lifetime.IsCancellationRequested)
        {
            ClearSummaryValues(includeLifetime: true);
            Control<TextBlock>("SummaryStatusText").Text = "The library summary could not be loaded.";
        }
    }

    private void ClearSummaryValues(bool includeLifetime)
    {
        SummaryTopGameList.Children.Clear();
        Control<TextBlock>("SummaryPeriodText").Text = string.Empty;
        Control<TextBlock>("SummaryTrackedText").Text = string.Empty;
        Control<TextBlock>("SummarySessionText").Text = string.Empty;
        Control<TextBlock>("SummaryEmptyText").IsVisible = false;
        Control<TextBlock>("SummaryHonestyText").Text = string.Empty;
        if (!includeLifetime)
        {
            return;
        }

        Control<TextBlock>("SummaryTotalGamesText").Text = string.Empty;
        Control<TextBlock>("SummaryInstalledText").Text = string.Empty;
        Control<TextBlock>("SummaryFavoritesText").Text = string.Empty;
        Control<TextBlock>("SummaryImportedText").Text = string.Empty;
        Control<TextBlock>("SummaryTrackedTotalText").Text = string.Empty;
    }

    private void RenderSummary(LibrarySummarySnapshot snapshot)
    {
        Control<TextBlock>("SummaryTotalGamesText").Text =
            snapshot.Totals.TotalGames.ToString(CultureInfo.CurrentCulture);
        Control<TextBlock>("SummaryInstalledText").Text =
            snapshot.Totals.InstalledGames.ToString(CultureInfo.CurrentCulture);
        Control<TextBlock>("SummaryFavoritesText").Text =
            snapshot.Totals.FavoriteGames.ToString(CultureInfo.CurrentCulture);
        Control<TextBlock>("SummaryImportedText").Text =
            FormatDuration(snapshot.Totals.ImportedLifetimeSeconds);
        Control<TextBlock>("SummaryTrackedTotalText").Text =
            FormatDuration(snapshot.Totals.TrackedSeconds);
        Control<TextBlock>("SummaryPeriodText").Text = PeriodLabel(snapshot.Period);
        Control<TextBlock>("SummaryTrackedText").Text =
            $"Tracked playtime: {FormatDuration(snapshot.Period.TrackedSeconds)}";
        Control<TextBlock>("SummarySessionText").Text = snapshot.Period.SessionCount == 1
            ? "1 session"
            : $"{snapshot.Period.SessionCount.ToString(CultureInfo.CurrentCulture)} sessions";

        SummaryTopGameList.Children.Clear();
        foreach (var game in snapshot.Period.TopGames)
        {
            SummaryTopGameList.Children.Add(BuildTopGameRow(game));
        }

        Control<TextBlock>("SummaryEmptyText").IsVisible = snapshot.Period.TopGames.Count == 0;
        Control<TextBlock>("SummaryHonestyText").Text = Honesty(snapshot);
        Control<TextBlock>("SummaryStatusText").Text = string.Empty;
    }

    private static Control BuildTopGameRow(LibrarySummaryTopGame game)
    {
        var duration = FormatDuration(game.TrackedSeconds);
        var sessions = game.SessionCount == 1
            ? "1 session"
            : $"{game.SessionCount.ToString(CultureInfo.CurrentCulture)} sessions";
        var name = new TextBlock
        {
            Text = game.Name,
            FontWeight = Avalonia.Media.FontWeight.SemiBold,
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
        };
        var played = new TextBlock
        {
            Text = duration,
            Margin = new Thickness(16, 0, 16, 0),
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
        };
        var playedSessions = new TextBlock
        {
            Text = sessions,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
        };
        playedSessions.Classes.Add("muted");
        Grid.SetColumn(played, 1);
        Grid.SetColumn(playedSessions, 2);
        var row = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 8),
            Child = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"),
                Children = { name, played, playedSessions },
            },
        };
        AutomationProperties.SetName(row, $"{game.Name}: {duration}, {sessions}");
        return row;
    }

    private static string Honesty(LibrarySummarySnapshot snapshot)
    {
        var earliest = snapshot.EarliestTrackedUtc;
        var predates = earliest is DateTime first && snapshot.Period.PeriodEndUtc <= first;
        if (snapshot.Totals.ImportedLifetimeSeconds > 0)
        {
            var text = "Imported lifetime playtime is included in the lifetime total, but it cannot be split into months or years. Period figures count only playtime tracked by this installation.";
            return predates
                ? text + " This period predates the first session tracked here, so imported history cannot reconstruct it."
                : text;
        }

        if (earliest is null)
        {
            return "No playtime has been tracked by this installation yet.";
        }

        return predates
            ? "This period predates the first session tracked here, so earlier history cannot be reconstructed."
            : "Period figures count only playtime tracked by this installation.";
    }

    private string PeriodLabel(LibrarySummaryPeriod period) => period.Kind == LibrarySummaryPeriodKind.Month
        ? new DateTime(period.Year, period.Month, 1).ToString("MMMM yyyy", CultureInfo.CurrentCulture)
        : period.Year.ToString(CultureInfo.CurrentCulture);

    private static string FormatDuration(ulong seconds)
    {
        if (seconds < 60)
        {
            return Plural(seconds, "second");
        }

        var minutes = seconds / 60;
        if (minutes < 60)
        {
            return Plural(minutes, "minute");
        }

        var hours = minutes / 60;
        return minutes % 60 == 0
            ? Plural(hours, "hour")
            : $"{Plural(hours, "hour")} {Plural(minutes % 60, "minute")}";
    }

    private static string Plural(ulong value, string unit) =>
        $"{value.ToString(CultureInfo.CurrentCulture)} {unit}{(value == 1 ? string.Empty : "s")}";

    private async void OnSummaryMonth(object? sender, RoutedEventArgs args)
    {
        if (summaryKind == LibrarySummaryPeriodKind.Month)
        {
            return;
        }

        summaryKind = LibrarySummaryPeriodKind.Month;
        await ReloadSummaryAsync();
    }

    private async void OnSummaryYear(object? sender, RoutedEventArgs args)
    {
        if (summaryKind == LibrarySummaryPeriodKind.Year)
        {
            return;
        }

        summaryKind = LibrarySummaryPeriodKind.Year;
        await ReloadSummaryAsync();
    }

    private async void OnSummaryPrevious(object? sender, RoutedEventArgs args) => await ShiftSummaryPeriodAsync(-1);

    private async void OnSummaryNext(object? sender, RoutedEventArgs args) => await ShiftSummaryPeriodAsync(1);

    private async Task ShiftSummaryPeriodAsync(int offset)
    {
        if (!SummaryPanel.IsVisible)
        {
            return;
        }

        DateTime next;
        try
        {
            next = summaryKind == LibrarySummaryPeriodKind.Month
                ? new DateTime(summaryYear, summaryMonth, 1).AddMonths(offset)
                : new DateTime(summaryYear, 1, 1).AddYears(offset);
        }
        catch (ArgumentOutOfRangeException)
        {
            return;
        }

        if (next.Year is < 1 or > 9999)
        {
            return;
        }

        summaryYear = next.Year;
        summaryMonth = next.Month;
        await ReloadSummaryAsync();
    }

    private async Task ReloadSummaryAsync()
    {
        ClearSummaryValues(includeLifetime: false);
        UpdateSummaryPeriodControls();
        Control<TextBlock>("SummaryStatusText").Text = "Loading library summary\u2026";
        SummaryTask = LoadSummaryAsync();
        await SummaryTask;
    }

    private void UpdateSummaryPeriodControls()
    {
        SetFilterChoiceActive(Control<Button>("SummaryMonthButton"), summaryKind == LibrarySummaryPeriodKind.Month);
        SetFilterChoiceActive(Control<Button>("SummaryYearButton"), summaryKind == LibrarySummaryPeriodKind.Year);
        Control<TextBlock>("SummaryPeriodText").Text = summaryKind == LibrarySummaryPeriodKind.Month
            ? new DateTime(summaryYear, summaryMonth, 1).ToString("MMMM yyyy", CultureInfo.CurrentCulture)
            : summaryYear.ToString(CultureInfo.CurrentCulture);
    }

    private void OnCloseSummary(object? sender, RoutedEventArgs args) => CloseSummary();

    private void CloseSummary()
    {
        if (!SummaryPanel.IsVisible)
        {
            return;
        }

        SummaryPanel.IsVisible = false;
        SummaryTopGameList.Children.Clear();
        Control<TextBlock>("SummaryEmptyText").IsVisible = false;
        Control<TextBlock>("SummaryHonestyText").Text = string.Empty;
        Control<TextBlock>("SummaryStatusText").Text = string.Empty;
        UpdateSheetState();
        UpdateControllerHints();
        if (fullscreenClosed || lifetime.IsCancellationRequested)
        {
            return;
        }

        if (summaryInvoker == SummaryInvoker.Home && HomePanel.IsVisible)
        {
            Control<Button>("HomeSummaryButton").Focus(NavigationMethod.Directional);
            return;
        }

        if (summaryInvoker == SummaryInvoker.MainMenu)
        {
            MainMenuPanel.IsVisible = true;
            UpdateMainMenuUi();
            UpdateSheetState();
            UpdateControllerHints();
            if (IsVisible)
            {
                UpdateLayout();
            }

            Control<Button>("MainMenuSummaryButton").Focus(NavigationMethod.Directional);
            return;
        }

        games.Focus(NavigationMethod.Directional);
    }

    private void NavigateSummary(GamepadButton button, IInputElement? focused)
    {
        Control[] order =
        [
            Control<Button>("SummaryMonthButton"),
            Control<Button>("SummaryYearButton"),
            Control<Button>("SummaryPreviousButton"),
            Control<Button>("SummaryNextButton"),
            Control<Button>("SummaryBackButton"),
        ];
        if (button == GamepadButton.Accept && focused is Button target && order.Contains(target))
        {
            ClickControllerButton(target);
            return;
        }

        MoveFocus(order, focused, button);
        if (FocusManager?.GetFocusedElement() is Control next && order.Contains(next))
        {
            next.BringIntoView();
        }
    }
}
