using Playnite.Core.Themes;
using Playnite.Platform.Linux;

namespace Playnite.Desktop.Fullscreen;

/// <summary>How the fullscreen library arranges its game list.</summary>
internal enum FullscreenThemeLayout
{
    Grid,
    Carousel,
    Compact,
}

internal sealed record FullscreenTheme(
    string Id, string Label, string PanelKey, string TileKey, FullscreenThemeLayout Layout,
    int? GridColumns, string? ShowcasePaletteKey = null, string? DetailsTemplateKey = null)
{
    internal const string Ps5ishId = "Playnite_builtin_PS5ish";
    internal const string CompactId = "Playnite_builtin_Compact";
    public const int GridColumnCount = 4;
    internal const int CarouselJumpStride = 5;
    internal const int CompactJumpStride = 10;

    internal bool IsCarousel => Layout == FullscreenThemeLayout.Carousel;

    internal bool IsCompact => Layout == FullscreenThemeLayout.Compact;

    internal int JumpStride => Layout switch
    {
        FullscreenThemeLayout.Grid => GridColumns is int columns ? columns * 2 : CarouselJumpStride,
        FullscreenThemeLayout.Compact => CompactJumpStride,
        _ => CarouselJumpStride,
    };

    internal bool HasShowcaseChrome => ShowcasePaletteKey is not null;

    internal static FullscreenTheme Grid { get; } =
        new(ThemePackDefaults.DefaultFullscreenThemeId, "Grid", "FullscreenGridPanel", "FullscreenGridTile",
            FullscreenThemeLayout.Grid, GridColumnCount);

    internal static IReadOnlyList<FullscreenTheme> BuiltIns { get; } =
    [
        Grid,
        new(Ps5ishId, "PS5ish", "FullscreenCarouselPanel", "FullscreenCarouselTile",
            FullscreenThemeLayout.Carousel, null, "Ps5ishPalette", "Ps5ishDetailsTemplate"),
        new(CompactId, "Compact", "FullscreenCompactPanel", "FullscreenCompactTile",
            FullscreenThemeLayout.Compact, null, "CompactPalette", "CompactDetailsTemplate"),
    ];

    internal static FullscreenTheme Resolve(string? id) =>
        BuiltIns.FirstOrDefault(theme => string.Equals(theme.Id, id, StringComparison.Ordinal)) ?? Grid;

    internal static FullscreenTheme Next(FullscreenTheme current) =>
        BuiltIns.SkipWhile(theme => theme != current).Skip(1).FirstOrDefault() ?? Grid;

    internal int Move(int index, int count, GamepadButton direction)
    {
        if (count <= 0 || index < 0 || index >= count)
        {
            return -1;
        }

        if (IsCompact)
        {
            return direction switch
            {
                GamepadButton.Up => index > 0 ? index - 1 : -1,
                GamepadButton.Down => index < count - 1 ? index + 1 : -1,
                _ => -1,
            };
        }

        return direction switch
        {
            GamepadButton.Left when GridColumns is not int columns || index % columns > 0 => index - 1,
            GamepadButton.Right when GridColumns is not int columns || index % columns < columns - 1 => index + 1,
            GamepadButton.Up when GridColumns is int columns => index - columns,
            GamepadButton.Down when GridColumns is int columns => index + columns,
            _ => -1,
        };
    }

    internal int Jump(int index, int count, GamepadButton direction)
    {
        if (count <= 0)
        {
            return -1;
        }

        var current = index < 0 ? 0 : index;
        return direction switch
        {
            GamepadButton.LeftShoulder => Math.Max(0, current - JumpStride),
            GamepadButton.RightShoulder => Math.Min(count - 1, current + JumpStride),
            _ => -1,
        };
    }
}
