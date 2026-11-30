using System.Globalization;

namespace Playnite.Core.Plugins;

/// <summary>Clock display format for the fullscreen shell.</summary>
public enum FullscreenClockFormat
{
    /// <summary>Use the operating system's short time format.</summary>
    System,

    /// <summary>Force a 12-hour clock such as <c>9:41 PM</c>.</summary>
    TwelveHour,

    /// <summary>Force a 24-hour clock such as <c>21:41</c>.</summary>
    TwentyFourHour,
}

/// <summary>
/// Immutable fullscreen shell preferences persisted in host state. Missing or malformed
/// stored values resolve to these defaults instead of failing the fullscreen window.
/// </summary>
public sealed record FullscreenPreferences
{
    /// <summary>Gets the preference set used when nothing valid has been persisted.</summary>
    public static FullscreenPreferences Default { get; } = new();

    /// <summary>Gets whether the PS5ish clock is shown.</summary>
    public bool ShowClock { get; init; } = true;

    /// <summary>Gets the clock display format.</summary>
    public FullscreenClockFormat ClockFormat { get; init; } = FullscreenClockFormat.System;

    /// <summary>Gets whether the controller hint bar is shown.</summary>
    public bool ShowControllerHints { get; init; } = true;

    /// <summary>Gets whether the hero quick-stats card is shown.</summary>
    public bool ShowQuickStats { get; init; } = true;

    /// <summary>Gets whether selected-game artwork contributes an optional accent palette.</summary>
    public bool ArtworkAccentsEnabled { get; init; }

    public bool UiSoundsEnabled { get; init; }

    public bool AmbientAudioEnabled { get; init; }

    private double volume = 0.5;

    public double Volume
    {
        get => volume;
        init => volume = double.IsFinite(value) ? Math.Clamp(value, 0, 1) : 0.5;
    }

    internal static double ParseVolume(string? raw) =>
        double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var volume)
            ? volume : Default.Volume;

    /// <summary>Converts a clock format to its persisted form.</summary>
    public static string ToStorageValue(FullscreenClockFormat format) => format switch
    {
        FullscreenClockFormat.System => "system",
        FullscreenClockFormat.TwelveHour => "12h",
        FullscreenClockFormat.TwentyFourHour => "24h",
        _ => "system",
    };

    /// <summary>Parses a persisted clock format, falling back to <see cref="FullscreenClockFormat.System"/>.</summary>
    public static FullscreenClockFormat ParseClockFormat(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        "12h" => FullscreenClockFormat.TwelveHour,
        "24h" => FullscreenClockFormat.TwentyFourHour,
        _ => FullscreenClockFormat.System,
    };

    /// <summary>Parses a persisted boolean, falling back to <paramref name="fallback"/>.</summary>
    public static bool ParseBoolean(string? raw, bool fallback) => raw?.Trim().ToLowerInvariant() switch
    {
        "true" => true,
        "false" => false,
        _ => fallback,
    };
}
