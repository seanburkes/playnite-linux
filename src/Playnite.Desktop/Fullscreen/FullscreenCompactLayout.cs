namespace Playnite.Desktop.Fullscreen;

/// <summary>Presentation bands for the Compact fullscreen preset.</summary>
internal enum FullscreenCompactBand
{
    Standard,
    Compact,
    UltraWide,
}

/// <summary>
/// Resolves the Compact preset's presentation band from the logical window size, the
/// display scale and the theme's readable text size.
/// </summary>
/// <remarks>
/// Avalonia reports <see cref="Avalonia.Controls.TopLevel.Bounds"/> in logical pixels, so the
/// raw width and height already describe how much layout space the user sees. Two corrections
/// are applied:
/// <list type="bullet">
/// <item>The resolved window font size is compared with the default theme size. A theme font of
/// 18 or more marks the window as large text, which needs wider rows and more vertical space.</item>
/// <item>A render scale below 1 draws every logical control smaller than its designed physical
/// size, so it tightens the band in the same way as large text. Scales of 1 or more do not change
/// the logical layout and are intentionally ignored.</item>
/// </list>
/// The ultrawide band is checked first so a 21:9 window keeps its side-by-side treatment even
/// with large text. The compact band covers handheld widths, short windows and large text on
/// otherwise standard displays. Every other window keeps the standard band. The breakpoints
/// and hold margins come from the theme descriptor's variants.
/// </remarks>
internal static class FullscreenCompactLayout
{
    internal const double DefaultFontSize = 13;
    internal const double LargeTextFontSize = 18;

    internal static FullscreenCompactBand Resolve(
        double width, double height, double renderScaling, double fontSize,
        FullscreenCompactBand? previousBand = null) =>
        Resolve(FullscreenLayoutCatalog.Compact, width, height, renderScaling, fontSize, previousBand);

    internal static FullscreenCompactBand Resolve(
        FullscreenLayoutDescriptor descriptor, double width, double height,
        double renderScaling, double fontSize, FullscreenCompactBand? previousBand = null)
    {
        if (!IsUsable(width) || !IsUsable(height)
            || !FullscreenLayoutCatalog.TryValidate(descriptor, out _))
        {
            return FullscreenCompactBand.Standard;
        }

        var standard = descriptor.FindVariant(FullscreenLayoutVariant.Standard);
        var compact = descriptor.FindVariant(FullscreenLayoutVariant.Compact);
        var wide = descriptor.FindVariant(FullscreenLayoutVariant.Wide);
        if (standard is null || compact is null || wide is null)
        {
            return FullscreenCompactBand.Standard;
        }

        var textScale = IsLargeText(fontSize)
            ? Math.Min(fontSize / DefaultFontSize, 2.5)
            : 1;
        var scale = IsUsable(renderScaling) && renderScaling < 1 ? Math.Max(renderScaling, 0.25) : 1;
        var effectiveWidth = width * scale / textScale;
        var effectiveHeight = height * scale / textScale;
        var aspect = width / height;
        var ultraWide = width >= wide.MinWidth
            && aspect >= wide.MinAspectRatio
            && effectiveWidth >= standard.MinWidth;

        // Stay in the previous band until the window passes its boundary by a margin. This keeps a
        // drag that hovers on a threshold from alternating covers, widths and scroll requests.
        if (previousBand == FullscreenCompactBand.UltraWide
            && width >= wide.MinWidth - wide.HoldWidth
            && aspect >= wide.MinAspectRatio - wide.HoldAspectRatio
            && effectiveWidth >= standard.MinWidth)
        {
            return FullscreenCompactBand.UltraWide;
        }

        if (previousBand == FullscreenCompactBand.Compact
            && (effectiveWidth < standard.MinWidth + compact.HoldWidth
                || effectiveHeight < standard.MinHeight + compact.HoldHeight))
        {
            return FullscreenCompactBand.Compact;
        }

        if (ultraWide)
        {
            return FullscreenCompactBand.UltraWide;
        }

        return effectiveWidth < standard.MinWidth || effectiveHeight < standard.MinHeight
            ? FullscreenCompactBand.Compact
            : FullscreenCompactBand.Standard;
    }

    internal static FullscreenLayoutVariant Variant(FullscreenCompactBand band) => band switch
    {
        FullscreenCompactBand.Compact => FullscreenLayoutVariant.Compact,
        FullscreenCompactBand.UltraWide => FullscreenLayoutVariant.Wide,
        _ => FullscreenLayoutVariant.Standard,
    };

    internal static bool IsLargeText(double fontSize) =>
        IsUsable(fontSize) && fontSize >= LargeTextFontSize;

    private static bool IsUsable(double value) => double.IsFinite(value) && value > 0;
}
