using Playnite.Core.Themes;
using Playnite.Platform.Linux;

namespace Playnite.Desktop.Fullscreen;

internal sealed record FullscreenTheme(
    string Id, string Label, string PanelKey, string TileKey, int? GridColumns,
    string? ShowcasePaletteKey = null, string? DetailsTemplateKey = null)
{
    internal const string Ps5ishId = "Playnite_builtin_PS5ish";
    public const int GridColumnCount = 4;
    internal const int CarouselJumpStride = 5;

    internal int JumpStride => GridColumns is int columns ? columns * 2 : CarouselJumpStride;

    internal bool HasShowcaseChrome => ShowcasePaletteKey is not null;

    internal static FullscreenTheme Grid { get; } =
        new(ThemePackDefaults.DefaultFullscreenThemeId, "Grid", "FullscreenGridPanel", "FullscreenGridTile", GridColumnCount);

    internal static IReadOnlyList<FullscreenTheme> BuiltIns { get; } =
    [
        Grid,
        new(Ps5ishId, "PS5ish", "FullscreenCarouselPanel", "FullscreenCarouselTile", null, "Ps5ishPalette", "Ps5ishDetailsTemplate"),
    ];

    internal static FullscreenTheme Resolve(string? id) =>
        BuiltIns.FirstOrDefault(theme => string.Equals(theme.Id, id, StringComparison.Ordinal)) ?? Grid;

    internal static FullscreenTheme Next(FullscreenTheme current) =>
        BuiltIns.SkipWhile(theme => theme != current).Skip(1).FirstOrDefault() ?? Grid;

    internal int Move(int index, GamepadButton direction) => direction switch
    {
        GamepadButton.Left when GridColumns is not int columns || index % columns > 0 => index - 1,
        GamepadButton.Right when GridColumns is not int columns || index % columns < columns - 1 => index + 1,
        GamepadButton.Up when GridColumns is int columns => index - columns,
        GamepadButton.Down when GridColumns is int columns => index + columns,
        _ => -1,
    };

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
