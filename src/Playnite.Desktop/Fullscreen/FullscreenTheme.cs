using Playnite.Platform.Linux;

namespace Playnite.Desktop.Fullscreen;

/// <summary>How the fullscreen library arranges its game list.</summary>
internal enum FullscreenThemeLayout
{
    Grid,
    Carousel,
    Compact,
}

/// <summary>
/// A host-rendered fullscreen theme projected from a validated
/// <see cref="FullscreenLayoutDescriptor"/>. The public theme ids, labels, tokens, selection
/// order and controller topology stay unchanged.
/// </summary>
internal sealed record FullscreenTheme(FullscreenLayoutDescriptor Descriptor)
{
    internal const string Ps5ishId = "Playnite_builtin_PS5ish";
    internal const string CompactId = "Playnite_builtin_Compact";
    public const int GridColumnCount = 4;
    internal const int CarouselJumpStride = 5;
    internal const int CompactJumpStride = 10;

    internal string Id => Descriptor.Id;

    internal string Label => Descriptor.Label;

    internal string PanelKey => Descriptor.PanelToken;

    internal string TileKey => Descriptor.TileToken;

    internal FullscreenThemeLayout Layout => Descriptor.ListKind switch
    {
        FullscreenListKind.Carousel => FullscreenThemeLayout.Carousel,
        FullscreenListKind.VerticalList => FullscreenThemeLayout.Compact,
        _ => FullscreenThemeLayout.Grid,
    };

    internal int? GridColumns =>
        Descriptor.FindVariant(FullscreenLayoutVariant.Standard) is { Columns: > 0 } standard
            ? standard.Columns
            : null;

    internal string? ShowcasePaletteKey => Descriptor.PaletteToken;

    internal string? DetailsTemplateKey => Descriptor.DetailsTemplateToken;

    internal bool IsCarousel => Descriptor.ListKind == FullscreenListKind.Carousel;

    internal bool IsCompact => Descriptor.ListKind == FullscreenListKind.VerticalList;

    internal int JumpStride =>
        Descriptor.FindVariant(FullscreenLayoutVariant.Standard)?.JumpStride ?? CarouselJumpStride;

    internal bool HasShowcaseChrome => ShowcasePaletteKey is not null;

    internal static IReadOnlyList<FullscreenTheme> BuiltIns { get; } =
        [.. FullscreenLayoutCatalog.Descriptors.Select(descriptor => new FullscreenTheme(descriptor))];

    internal static FullscreenTheme Grid => BuiltIns[0];

    internal static FullscreenTheme Resolve(string? id)
    {
        var descriptor = FullscreenLayoutCatalog.Resolve(id);
        return BuiltIns.FirstOrDefault(theme => ReferenceEquals(theme.Descriptor, descriptor))
            ?? Grid;
    }

    internal static FullscreenTheme Next(FullscreenTheme current) =>
        BuiltIns
            .SkipWhile(theme => !string.Equals(theme.Id, current.Id, StringComparison.Ordinal))
            .Skip(1)
            .FirstOrDefault() ?? Grid;

    internal static FullscreenTheme FromDescriptor(FullscreenLayoutDescriptor descriptor)
    {
        if (!FullscreenLayoutCatalog.TryValidate(descriptor, out _))
        {
            return Grid;
        }

        return BuiltIns.FirstOrDefault(theme => ReferenceEquals(theme.Descriptor, descriptor))
            ?? new FullscreenTheme(descriptor);
    }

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
