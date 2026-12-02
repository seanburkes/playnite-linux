using Playnite.Core.Themes;

namespace Playnite.Desktop.Fullscreen;

/// <summary>The host-rendered arrangement of the fullscreen game list.</summary>
internal enum FullscreenListKind
{
    Grid,
    Carousel,
    VerticalList,
}

/// <summary>How the host presents Game Details for a layout.</summary>
internal enum FullscreenDetailsKind
{
    Inline,
    Immersive,
}

/// <summary>A supported presentation band for a fullscreen layout.</summary>
internal enum FullscreenLayoutVariant
{
    Standard,
    Compact,
    Wide,
}

/// <summary>
/// The data-only description of one presentation band. The host owns the rendering; these
/// values select an existing host template and bound the list, they never supply markup or
/// executable behaviour.
/// </summary>
internal sealed record FullscreenLayoutVariantDescriptor(
    FullscreenLayoutVariant Variant,
    double MinWidth = 0,
    double MinHeight = 0,
    double MinAspectRatio = 0,
    double HoldWidth = 0,
    double HoldHeight = 0,
    double HoldAspectRatio = 0,
    double MaxContentWidth = double.PositiveInfinity,
    int Columns = 0,
    int JumpStride = 1);

/// <summary>
/// A validated, host-rendered fullscreen layout. Every reference is a named host token; the
/// descriptor carries no XAML, converters, includes, callbacks or user code.
/// </summary>
internal sealed record FullscreenLayoutDescriptor(
    string Id,
    string Label,
    FullscreenListKind ListKind,
    FullscreenDetailsKind DetailsKind,
    string PanelToken,
    string TileToken,
    IReadOnlyList<FullscreenLayoutVariantDescriptor> Variants,
    string? PaletteToken = null,
    string? DetailsTemplateToken = null)
{
    internal FullscreenLayoutVariantDescriptor? FindVariant(FullscreenLayoutVariant variant) =>
        Variants.FirstOrDefault(item => item.Variant == variant);
}

/// <summary>The host tokens a descriptor may reference.</summary>
internal static class FullscreenLayoutTokens
{
    internal static IReadOnlySet<string> Panels { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "FullscreenGridPanel",
        "FullscreenCarouselPanel",
        "FullscreenCompactPanel",
    };

    internal static IReadOnlySet<string> Tiles { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "FullscreenGridTile",
        "FullscreenCarouselTile",
        "FullscreenCompactTile",
    };

    internal static IReadOnlySet<string> Palettes { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "Ps5ishPalette",
        "CompactPalette",
    };

    internal static IReadOnlySet<string> DetailsTemplates { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "Ps5ishDetailsTemplate",
        "CompactDetailsTemplate",
    };
}

/// <summary>
/// The built-in descriptor registry. Resolution accepts only a validated descriptor and fails
/// closed to Grid for an unknown id or any unsupported value.
/// </summary>
internal static class FullscreenLayoutCatalog
{
    internal static FullscreenLayoutDescriptor Grid { get; } = new(
        ThemePackDefaults.DefaultFullscreenThemeId,
        "Grid",
        FullscreenListKind.Grid,
        FullscreenDetailsKind.Inline,
        "FullscreenGridPanel",
        "FullscreenGridTile",
        [new(FullscreenLayoutVariant.Standard,
            Columns: FullscreenTheme.GridColumnCount,
            JumpStride: FullscreenTheme.GridColumnCount * 2)]);

    internal static FullscreenLayoutDescriptor Ps5ish { get; } = new(
        FullscreenTheme.Ps5ishId,
        "PS5ish",
        FullscreenListKind.Carousel,
        FullscreenDetailsKind.Immersive,
        "FullscreenCarouselPanel",
        "FullscreenCarouselTile",
        [new(FullscreenLayoutVariant.Standard, JumpStride: FullscreenTheme.CarouselJumpStride)],
        PaletteToken: "Ps5ishPalette",
        DetailsTemplateToken: "Ps5ishDetailsTemplate");

    internal static FullscreenLayoutDescriptor Compact { get; } = new(
        FullscreenTheme.CompactId,
        "Compact",
        FullscreenListKind.VerticalList,
        FullscreenDetailsKind.Immersive,
        "FullscreenCompactPanel",
        "FullscreenCompactTile",
        [
            new(FullscreenLayoutVariant.Standard, MinWidth: 1500, MinHeight: 760,
                MaxContentWidth: 720, JumpStride: FullscreenTheme.CompactJumpStride),
            new(FullscreenLayoutVariant.Compact, HoldWidth: 40, HoldHeight: 40,
                MaxContentWidth: 560),
            new(FullscreenLayoutVariant.Wide, MinWidth: 2200, MinAspectRatio: 2.1,
                HoldWidth: 40, HoldAspectRatio: 0.05, MaxContentWidth: 980),
        ],
        PaletteToken: "CompactPalette",
        DetailsTemplateToken: "CompactDetailsTemplate");

    internal static IReadOnlyList<FullscreenLayoutDescriptor> Descriptors { get; } =
        RequireValid([Grid, Ps5ish, Compact]);

    private static IReadOnlyList<FullscreenLayoutDescriptor> RequireValid(
        IReadOnlyList<FullscreenLayoutDescriptor> descriptors)
    {
        foreach (var descriptor in descriptors)
        {
            if (!TryValidate(descriptor, out var error))
            {
                throw new InvalidOperationException(
                    $"Invalid built-in fullscreen layout {descriptor.Id}: {error}");
            }
        }

        return descriptors;
    }

    internal static FullscreenLayoutDescriptor Resolve(string? id)
    {
        if (!string.IsNullOrWhiteSpace(id))
        {
            foreach (var descriptor in Descriptors)
            {
                if (string.Equals(descriptor.Id, id, StringComparison.Ordinal)
                    && TryValidate(descriptor, out _))
                {
                    return descriptor;
                }
            }
        }

        return Grid;
    }

    internal static bool TryValidate(FullscreenLayoutDescriptor? descriptor, out string error)
    {
        if (descriptor is null)
        {
            error = "descriptor is missing";
            return false;
        }

        if (string.IsNullOrWhiteSpace(descriptor.Id)
            || string.IsNullOrWhiteSpace(descriptor.Label))
        {
            error = "descriptor id and label are required";
            return false;
        }

        if (!Enum.IsDefined(descriptor.ListKind))
        {
            error = $"unknown list kind {descriptor.ListKind}";
            return false;
        }

        if (!Enum.IsDefined(descriptor.DetailsKind))
        {
            error = $"unknown details kind {descriptor.DetailsKind}";
            return false;
        }

        if (!FullscreenLayoutTokens.Panels.Contains(descriptor.PanelToken))
        {
            error = $"unknown panel token {descriptor.PanelToken}";
            return false;
        }

        if (!FullscreenLayoutTokens.Tiles.Contains(descriptor.TileToken))
        {
            error = $"unknown tile token {descriptor.TileToken}";
            return false;
        }

        if (descriptor.PaletteToken is { } palette
            && !FullscreenLayoutTokens.Palettes.Contains(palette))
        {
            error = $"unknown palette token {palette}";
            return false;
        }

        if (descriptor.DetailsKind == FullscreenDetailsKind.Immersive)
        {
            if (descriptor.DetailsTemplateToken is not { } template
                || !FullscreenLayoutTokens.DetailsTemplates.Contains(template))
            {
                error = "an immersive layout needs a known details template token";
                return false;
            }
        }
        else if (descriptor.DetailsTemplateToken is not null)
        {
            error = "an inline layout must not declare a details template";
            return false;
        }

        if (descriptor.Variants is null || descriptor.Variants.Count == 0)
        {
            error = "at least one variant is required";
            return false;
        }

        var seen = new HashSet<FullscreenLayoutVariant>();
        foreach (var variant in descriptor.Variants)
        {
            if (!Enum.IsDefined(variant.Variant) || !seen.Add(variant.Variant))
            {
                error = $"unknown or duplicate variant {variant.Variant}";
                return false;
            }

            if (!IsNonNegativeFinite(variant.MinWidth)
                || !IsNonNegativeFinite(variant.MinHeight)
                || !IsNonNegativeFinite(variant.MinAspectRatio)
                || !IsNonNegativeFinite(variant.HoldWidth)
                || !IsNonNegativeFinite(variant.HoldHeight)
                || !IsNonNegativeFinite(variant.HoldAspectRatio)
                || variant.MaxContentWidth <= 0
                || double.IsNaN(variant.MaxContentWidth)
                || variant.Columns < 0
                || variant.JumpStride < 1)
            {
                error = $"invalid bounds for variant {variant.Variant}";
                return false;
            }
        }

        if (!seen.Contains(FullscreenLayoutVariant.Standard))
        {
            error = "a standard variant is required";
            return false;
        }

        var standardColumns = descriptor.FindVariant(FullscreenLayoutVariant.Standard)!.Columns;
        if (descriptor.ListKind == FullscreenListKind.Grid && standardColumns < 1)
        {
            error = "a grid layout needs a positive column count";
            return false;
        }

        if (descriptor.ListKind != FullscreenListKind.Grid && standardColumns != 0)
        {
            error = "only a grid layout may declare columns";
            return false;
        }

        error = string.Empty;
        return true;
    }

    private static bool IsNonNegativeFinite(double value) =>
        double.IsFinite(value) && value >= 0;
}
