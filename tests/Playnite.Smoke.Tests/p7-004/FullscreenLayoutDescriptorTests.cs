using Playnite.Core.Themes;
using Playnite.Desktop.Fullscreen;
using Playnite.Platform.Linux;
using Xunit;

namespace Playnite.Smoke.Tests;

public sealed class FullscreenLayoutDescriptorTests
{
    [Fact]
    public void Catalog_contains_three_valid_built_in_descriptors()
    {
        Assert.Equal(3, FullscreenLayoutCatalog.Descriptors.Count);
        Assert.All(FullscreenLayoutCatalog.Descriptors, descriptor =>
            Assert.True(FullscreenLayoutCatalog.TryValidate(descriptor, out var error), error));
    }

    [Fact]
    public void Theme_registry_projects_the_catalog_without_duplicating_it()
    {
        Assert.Equal(3, FullscreenTheme.BuiltIns.Count);
        Assert.Equal(
            FullscreenLayoutCatalog.Descriptors.Select(descriptor => descriptor.Id),
            FullscreenTheme.BuiltIns.Select(theme => theme.Id));
        Assert.Equal(
            FullscreenLayoutCatalog.Descriptors.Select(descriptor => descriptor.Label),
            FullscreenTheme.BuiltIns.Select(theme => theme.Label));
        for (var index = 0; index < FullscreenTheme.BuiltIns.Count; index++)
        {
            Assert.Same(FullscreenLayoutCatalog.Descriptors[index],
                FullscreenTheme.BuiltIns[index].Descriptor);
            Assert.Same(FullscreenTheme.BuiltIns[index],
                FullscreenTheme.FromDescriptor(FullscreenLayoutCatalog.Descriptors[index]));
        }

        Assert.Same(FullscreenLayoutCatalog.Grid, FullscreenTheme.Grid.Descriptor);
        Assert.Same(FullscreenLayoutCatalog.Ps5ish,
            FullscreenTheme.Resolve(FullscreenTheme.Ps5ishId).Descriptor);
        Assert.Same(FullscreenLayoutCatalog.Compact,
            FullscreenTheme.Resolve(FullscreenTheme.CompactId).Descriptor);
    }

    [Fact]
    public void Registry_resolution_and_selection_order_fall_back_to_Grid()
    {
        var expected = new[]
        {
            FullscreenTheme.Grid.Id,
            FullscreenTheme.Ps5ishId,
            FullscreenTheme.CompactId,
        };

        Assert.Same(FullscreenTheme.Grid, FullscreenTheme.Resolve(null));
        Assert.Same(FullscreenTheme.Grid, FullscreenTheme.Resolve(string.Empty));
        Assert.Same(FullscreenTheme.Grid, FullscreenTheme.Resolve("Playnite_builtin_Unknown"));
        Assert.Same(FullscreenTheme.Grid,
            FullscreenTheme.Resolve(FullscreenTheme.Ps5ishId.ToLowerInvariant()));

        var current = FullscreenTheme.Grid;
        var seen = new List<string>();
        for (var index = 0; index < expected.Length + 1; index++)
        {
            seen.Add(current.Id);
            current = FullscreenTheme.Next(current);
        }

        Assert.Equal([.. expected, FullscreenTheme.Grid.Id], seen);
        Assert.Same(FullscreenTheme.Grid,
            FullscreenTheme.Next(FullscreenTheme.Resolve(FullscreenTheme.CompactId)));
        Assert.Same(FullscreenTheme.Resolve(FullscreenTheme.CompactId),
            FullscreenTheme.Next(new FullscreenTheme(FullscreenLayoutCatalog.Ps5ish with
            {
                Label = "Reconstructed PS5ish",
            })));
        Assert.Same(FullscreenTheme.Grid,
            FullscreenTheme.Next(new FullscreenTheme(FullscreenLayoutCatalog.Ps5ish with
            {
                Id = "not-a-built-in",
            })));
    }

    [Fact]
    public void Built_in_theme_data_and_tokens_are_unchanged()
    {
        AssertTheme(
            FullscreenTheme.Grid,
            ThemePackDefaults.DefaultFullscreenThemeId,
            "Grid",
            FullscreenThemeLayout.Grid,
            "FullscreenGridPanel",
            "FullscreenGridTile",
            gridColumns: 4,
            palette: null,
            detailsTemplate: null,
            jumpStride: 8,
            showcase: false);

        AssertTheme(
            FullscreenTheme.Resolve(FullscreenTheme.Ps5ishId),
            FullscreenTheme.Ps5ishId,
            "PS5ish",
            FullscreenThemeLayout.Carousel,
            "FullscreenCarouselPanel",
            "FullscreenCarouselTile",
            gridColumns: null,
            palette: "Ps5ishPalette",
            detailsTemplate: "Ps5ishDetailsTemplate",
            jumpStride: 5,
            showcase: true);

        AssertTheme(
            FullscreenTheme.Resolve(FullscreenTheme.CompactId),
            FullscreenTheme.CompactId,
            "Compact",
            FullscreenThemeLayout.Compact,
            "FullscreenCompactPanel",
            "FullscreenCompactTile",
            gridColumns: null,
            palette: "CompactPalette",
            detailsTemplate: "CompactDetailsTemplate",
            jumpStride: 10,
            showcase: true);
    }

    [Fact]
    public void Built_in_navigation_topology_is_unchanged()
    {
        AssertNavigation(FullscreenTheme.Grid,
            left: 5, right: 7, up: 2, down: 10,
            leftAtStart: -1, rightAtRowEnd: -1, upAtTop: -2, downAtBottom: 22,
            jumpLeft: 0, jumpRight: 14);

        AssertNavigation(FullscreenTheme.Resolve(FullscreenTheme.Ps5ishId),
            left: 5, right: 7, up: -1, down: -1,
            leftAtStart: -1, rightAtRowEnd: 4, upAtTop: -1, downAtBottom: -1,
            jumpLeft: 1, jumpRight: 11);

        AssertNavigation(FullscreenTheme.Resolve(FullscreenTheme.CompactId),
            left: -1, right: -1, up: 5, down: 7,
            leftAtStart: -1, rightAtRowEnd: -1, upAtTop: 1, downAtBottom: 19,
            jumpLeft: 0, jumpRight: 16);

        var compact = FullscreenTheme.Resolve(FullscreenTheme.CompactId);
        Assert.Equal(-1, compact.Move(0, 20, GamepadButton.Up));
        Assert.Equal(-1, compact.Move(19, 20, GamepadButton.Down));
    }

    [Fact]
    public void Unknown_list_kind_fails_closed_to_the_Grid_descriptor()
    {
        var invalid = FullscreenLayoutCatalog.Grid with
        {
            ListKind = (FullscreenListKind)99,
        };

        Assert.False(FullscreenLayoutCatalog.TryValidate(invalid, out var error));
        Assert.Contains("list kind", error);
        Assert.Same(FullscreenTheme.Grid, FullscreenTheme.FromDescriptor(invalid));
    }

    [Fact]
    public void Unknown_details_kind_fails_closed()
    {
        var invalid = FullscreenLayoutCatalog.Grid with
        {
            DetailsKind = (FullscreenDetailsKind)99,
        };

        Assert.False(FullscreenLayoutCatalog.TryValidate(invalid, out var error));
        Assert.Contains("details kind", error);
        Assert.Same(FullscreenTheme.Grid, FullscreenTheme.FromDescriptor(invalid));
    }

    [Fact]
    public void Unknown_variant_fails_closed()
    {
        var invalid = FullscreenLayoutCatalog.Grid with
        {
            Variants =
            [
                FullscreenLayoutCatalog.Grid.Variants[0] with
                {
                    Variant = (FullscreenLayoutVariant)99,
                },
            ],
        };

        Assert.False(FullscreenLayoutCatalog.TryValidate(invalid, out var error));
        Assert.Contains("variant", error);
        Assert.Same(FullscreenTheme.Grid, FullscreenTheme.FromDescriptor(invalid));
    }

    [Theory]
    [InlineData("FullscreenUnknownPanel", "FullscreenGridTile", null, null)]
    [InlineData("FullscreenGridPanel", "FullscreenUnknownTile", null, null)]
    [InlineData("FullscreenGridPanel", "FullscreenGridTile", "UnknownPalette", null)]
    [InlineData("FullscreenGridPanel", "FullscreenGridTile", null, "UnknownDetails")]
    public void Unknown_tokens_fail_closed(
        string panelToken, string tileToken, string? paletteToken, string? detailsTemplate)
    {
        var invalid = FullscreenLayoutCatalog.Grid with
        {
            PanelToken = panelToken,
            TileToken = tileToken,
            PaletteToken = paletteToken,
            DetailsTemplateToken = detailsTemplate,
            DetailsKind = detailsTemplate is null
                ? FullscreenDetailsKind.Inline
                : FullscreenDetailsKind.Immersive,
        };

        Assert.False(FullscreenLayoutCatalog.TryValidate(invalid, out _));
        Assert.Same(FullscreenTheme.Grid, FullscreenTheme.FromDescriptor(invalid));
    }

    [Fact]
    public void Immersive_layout_requires_a_known_details_template()
    {
        var missing = FullscreenLayoutCatalog.Ps5ish with { DetailsTemplateToken = null };
        var unknown = FullscreenLayoutCatalog.Ps5ish with { DetailsTemplateToken = "Unknown" };
        var inlineWithTemplate = FullscreenLayoutCatalog.Grid with
        {
            DetailsTemplateToken = "Ps5ishDetailsTemplate",
        };

        Assert.False(FullscreenLayoutCatalog.TryValidate(missing, out _));
        Assert.False(FullscreenLayoutCatalog.TryValidate(unknown, out _));
        Assert.False(FullscreenLayoutCatalog.TryValidate(inlineWithTemplate, out _));
    }

    [Theory]
    [InlineData(double.NaN, 0, 0, 0)]
    [InlineData(-1, 0, 0, 0)]
    [InlineData(0, double.PositiveInfinity, 0, 0)]
    [InlineData(0, 0, -0.5, 0)]
    [InlineData(0, 0, 0, -0.5)]
    public void Invalid_variant_bounds_fail_closed(
        double minWidth, double minHeight, double holdWidth, double holdAspect)
    {
        var standard = FullscreenLayoutCatalog.Grid.Variants[0] with
        {
            MinWidth = minWidth,
            MinHeight = minHeight,
            HoldWidth = holdWidth,
            HoldAspectRatio = holdAspect,
        };
        var invalid = FullscreenLayoutCatalog.Grid with { Variants = [standard] };

        Assert.False(FullscreenLayoutCatalog.TryValidate(invalid, out var error));
        Assert.Contains("bounds", error);
        Assert.Same(FullscreenTheme.Grid, FullscreenTheme.FromDescriptor(invalid));
    }

    [Fact]
    public void Invalid_content_width_columns_and_stride_fail_closed()
    {
        var standard = FullscreenLayoutCatalog.Grid.Variants[0];
        var invalidWidth = FullscreenLayoutCatalog.Grid with
        {
            Variants = [standard with { MaxContentWidth = 0 }],
        };
        var negativeColumns = FullscreenLayoutCatalog.Grid with
        {
            Variants = [standard with { Columns = -1 }],
        };
        var zeroStride = FullscreenLayoutCatalog.Grid with
        {
            Variants = [standard with { JumpStride = 0 }],
        };

        Assert.False(FullscreenLayoutCatalog.TryValidate(invalidWidth, out _));
        Assert.False(FullscreenLayoutCatalog.TryValidate(negativeColumns, out _));
        Assert.False(FullscreenLayoutCatalog.TryValidate(zeroStride, out _));
    }

    [Fact]
    public void Variant_set_requires_one_standard_and_no_duplicates()
    {
        var compact = FullscreenLayoutCatalog.Compact.Variants
            .First(variant => variant.Variant == FullscreenLayoutVariant.Compact);
        var wide = FullscreenLayoutCatalog.Compact.Variants
            .First(variant => variant.Variant == FullscreenLayoutVariant.Wide);
        var noStandard = FullscreenLayoutCatalog.Compact with { Variants = [compact, wide] };
        var duplicate = FullscreenLayoutCatalog.Grid with
        {
            Variants = [FullscreenLayoutCatalog.Grid.Variants[0], FullscreenLayoutCatalog.Grid.Variants[0]],
        };
        var empty = FullscreenLayoutCatalog.Grid with { Variants = [] };

        Assert.False(FullscreenLayoutCatalog.TryValidate(noStandard, out _));
        Assert.False(FullscreenLayoutCatalog.TryValidate(duplicate, out _));
        Assert.False(FullscreenLayoutCatalog.TryValidate(empty, out _));
    }

    [Fact]
    public void Columns_are_only_valid_on_a_grid_layout()
    {
        var gridWithoutColumns = FullscreenLayoutCatalog.Grid with
        {
            Variants = [FullscreenLayoutCatalog.Grid.Variants[0] with { Columns = 0 }],
        };
        var carouselWithColumns = FullscreenLayoutCatalog.Ps5ish with
        {
            Variants = [FullscreenLayoutCatalog.Ps5ish.Variants[0] with { Columns = 3 }],
        };

        Assert.False(FullscreenLayoutCatalog.TryValidate(gridWithoutColumns, out _));
        Assert.False(FullscreenLayoutCatalog.TryValidate(carouselWithColumns, out _));
    }

    [Fact]
    public void Compact_breakpoints_come_from_the_descriptor()
    {
        var compact = FullscreenLayoutCatalog.Compact;
        var raised = compact with { Variants = ReplaceStandard(compact, minWidth: 640) };

        Assert.Equal(FullscreenCompactBand.Standard,
            FullscreenCompactLayout.Resolve(raised, 800, 800, 1, 13));
        Assert.Equal(FullscreenCompactBand.Compact,
            FullscreenCompactLayout.Resolve(compact, 800, 800, 1, 13));
        Assert.Equal(FullscreenCompactBand.Compact,
            FullscreenCompactLayout.Resolve(compact, 1280, 800, 1, 13));
        Assert.Equal(FullscreenCompactBand.UltraWide,
            FullscreenCompactLayout.Resolve(compact, 2560, 1080, 1, 13));
        Assert.Equal(FullscreenCompactBand.Standard,
            FullscreenCompactLayout.Resolve(compact, 1920, 1080, 1, 13));
    }

    [Fact]
    public void Compact_variant_widths_project_the_existing_bands()
    {
        var compact = FullscreenLayoutCatalog.Compact;

        Assert.Equal(560, ContentWidth(compact, FullscreenCompactBand.Compact));
        Assert.Equal(720, ContentWidth(compact, FullscreenCompactBand.Standard));
        Assert.Equal(980, ContentWidth(compact, FullscreenCompactBand.UltraWide));

        static double ContentWidth(
            FullscreenLayoutDescriptor descriptor, FullscreenCompactBand band) =>
            Assert.IsType<FullscreenLayoutVariantDescriptor>(
                descriptor.FindVariant(FullscreenCompactLayout.Variant(band))).MaxContentWidth;
    }

    private static IReadOnlyList<FullscreenLayoutVariantDescriptor> ReplaceStandard(
        FullscreenLayoutDescriptor descriptor, double minWidth) =>
        [.. descriptor.Variants.Select(variant => variant.Variant == FullscreenLayoutVariant.Standard
            ? variant with { MinWidth = minWidth }
            : variant)];

    private static void AssertTheme(
        FullscreenTheme theme,
        string id,
        string label,
        FullscreenThemeLayout layout,
        string panelKey,
        string tileKey,
        int? gridColumns,
        string? palette,
        string? detailsTemplate,
        int jumpStride,
        bool showcase)
    {
        Assert.Equal(id, theme.Id);
        Assert.Equal(label, theme.Label);
        Assert.Equal(layout, theme.Layout);
        Assert.Equal(panelKey, theme.PanelKey);
        Assert.Equal(tileKey, theme.TileKey);
        Assert.Equal(gridColumns, theme.GridColumns);
        Assert.Equal(palette, theme.ShowcasePaletteKey);
        Assert.Equal(detailsTemplate, theme.DetailsTemplateKey);
        Assert.Equal(jumpStride, theme.JumpStride);
        Assert.Equal(showcase, theme.HasShowcaseChrome);
        Assert.Equal(layout == FullscreenThemeLayout.Carousel, theme.IsCarousel);
        Assert.Equal(layout == FullscreenThemeLayout.Compact, theme.IsCompact);
    }

    private static void AssertNavigation(
        FullscreenTheme theme,
        int left,
        int right,
        int up,
        int down,
        int leftAtStart,
        int rightAtRowEnd,
        int upAtTop,
        int downAtBottom,
        int jumpLeft,
        int jumpRight)
    {
        const int count = 20;
        const int index = 6;
        Assert.Equal(left, theme.Move(index, count, GamepadButton.Left));
        Assert.Equal(right, theme.Move(index, count, GamepadButton.Right));
        Assert.Equal(up, theme.Move(index, count, GamepadButton.Up));
        Assert.Equal(down, theme.Move(index, count, GamepadButton.Down));
        Assert.Equal(leftAtStart, theme.Move(0, count, GamepadButton.Left));
        Assert.Equal(rightAtRowEnd, theme.Move(3, count, GamepadButton.Right));
        Assert.Equal(upAtTop, theme.Move(2, count, GamepadButton.Up));
        Assert.Equal(downAtBottom, theme.Move(18, count, GamepadButton.Down));
        Assert.Equal(jumpLeft, theme.Jump(index, count, GamepadButton.LeftShoulder));
        Assert.Equal(jumpRight, theme.Jump(index, count, GamepadButton.RightShoulder));
        Assert.Equal(-1, theme.Move(index, 0, GamepadButton.Left));
        Assert.Equal(-1, theme.Jump(index, 0, GamepadButton.RightShoulder));
    }
}
