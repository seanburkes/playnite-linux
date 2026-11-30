using Playnite.Core.Models;
using Playnite.Desktop.Shell;
using Xunit;

namespace Playnite.Smoke.Tests;

public sealed class DescriptionTextFormatterTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   \r\n\t  ")]
    [InlineData("<p>   </p><br/><div class='empty'>&nbsp;</div>")]
    [InlineData("<!-- only a comment -->")]
    public void Blank_or_markup_only_descriptions_format_to_empty(string? input)
    {
        Assert.Equal(string.Empty, DescriptionTextFormatter.Format(input));
    }

    [Fact]
    public void Paragraphs_headings_and_inline_tags_format_to_clean_plain_text()
    {
        const string html = """
            <h2>Overview</h2>
            <p>First <strong>bold</strong>
            and <em>italic</em> paragraph.</p>
            <p>Second <a href="https://example.com" title="1 > 0">linked</a> paragraph.</p>
            """;

        var formatted = DescriptionTextFormatter.Format(html);

        Assert.Equal("Overview\n\nFirst bold and italic paragraph.\n\nSecond linked paragraph.", formatted);
    }

    [Fact]
    public void Line_breaks_preserve_single_and_double_breaks_without_excess_blank_lines()
    {
        const string html = "<p>Line 1<br>Line 2<br />Line 3<br/><br/>Para 2<br><br><br><br>Para 3</p>";

        var formatted = DescriptionTextFormatter.Format(html);

        Assert.Equal("Line 1\nLine 2\nLine 3\n\nPara 2\n\nPara 3", formatted);
    }

    [Fact]
    public void Plain_text_preserves_paragraphs_and_line_breaks()
    {
        const string text = "First line\r\nSecond line\r\n\r\nThird paragraph\n\n\nFourth paragraph";

        var formatted = DescriptionTextFormatter.Format(text);

        Assert.Equal("First line\nSecond line\n\nThird paragraph\n\nFourth paragraph", formatted);
    }

    [Fact]
    public void Lists_render_bullets_and_omit_empty_items()
    {
        const string html = "<p>Features:</p><ul><li>Co-op</li><li>   </li><li>Mod support</li></ul><p>Enjoy.</p>";

        var formatted = DescriptionTextFormatter.Format(html);

        Assert.Equal("Features:\n\n• Co-op\n• Mod support\n\nEnjoy.", formatted);

        const string nestedBlocks = "<p>Highlights:</p><ul><li><p>Open world</p></li><li><div>Boss battles</div></li></ul><p>Done.</p>";
        Assert.Equal("Highlights:\n\n• Open world\n• Boss battles\n\nDone.", DescriptionTextFormatter.Format(nestedBlocks));
    }

    [Fact]
    public void Common_entities_decode_once_without_reparsing_markup()
    {
        const string html = "<p>AT&amp;T &mdash; &ldquo;Ready&rdquo; &#39;ok&#39; &lt;script&gt; &amp;lt; &nbsp; end</p>";

        var formatted = DescriptionTextFormatter.Format(html);

        Assert.Equal("AT&T — “Ready” 'ok' <script> &lt; end", formatted);
    }

    [Fact]
    public void Malformed_markup_comments_and_ignored_elements_never_leak_or_throw()
    {
        const string html = """
            <?xml version="1.0"?>
            <!-- hidden comment -->
            <script>alert("xss")</script>
            <STYLE>body { color: red; }</STYLE>
            <p>5 < 10 &amp; 10 > 5 and a <b+c> d</p>
            <o:p>Word paragraph</o:p>
            <p>Keep this text <div class="unclosed
            """;

        var formatted = DescriptionTextFormatter.Format(html);

        Assert.Equal("5 < 10 & 10 > 5 and a <b+c> d\n\nWord paragraph\n\nKeep this text", formatted);
        Assert.Equal("Visible", DescriptionTextFormatter.Format("Visible<!-- unclosed comment"));
        Assert.Equal("Before", DescriptionTextFormatter.Format("Before<script>unclosed script"));
        Assert.Equal("Play\n\nReal description", DescriptionTextFormatter.Format("<a href=\"https://example.com>Play</a><p>Real description</p>"));
        Assert.Equal("Line 1\nLine 2", DescriptionTextFormatter.Format("<script>var x = \"<p>ignored</p>\";</script>Line 1\nLine 2"));

        // Repeated unclosed tag prefixes stay linear time (no O(N^2) backtracking).
        var adversarial = "Prefix " + string.Concat(Enumerable.Repeat("<a ", 20_000));
        Assert.Equal("Prefix", DescriptionTextFormatter.Format(adversarial));
        var adversarialScript = "Safe<script>" + string.Concat(Enumerable.Repeat("</x ", 20_000));
        Assert.Equal("Safe", DescriptionTextFormatter.Format(adversarialScript));
    }

    [Fact]
    public void Length_cap_bounds_output_at_word_boundaries_and_preserves_surrogate_pairs()
    {
        Assert.Equal(string.Empty, DescriptionTextFormatter.Format("<p>Hello</p>", maxLength: 0));
        Assert.Equal("…", DescriptionTextFormatter.Format("<p>Hello</p>", maxLength: 1));
        Assert.Equal("Hello", DescriptionTextFormatter.Format("<p>Hello</p>", maxLength: 5));
        Assert.Throws<ArgumentOutOfRangeException>(() => DescriptionTextFormatter.Format("Hello", maxLength: -1));

        var bounded = DescriptionTextFormatter.Format("<p>Alpha beta gamma delta epsilon</p>", maxLength: 20);
        Assert.True(bounded.Length <= 20);
        Assert.Equal("Alpha beta gamma…", bounded);

        var singleWord = DescriptionTextFormatter.Format("ABCDEFGHIJKLMNOPQRSTUVWXYZ", maxLength: 10);
        Assert.Equal("ABCDEFGHI…", singleWord);

        var emoji = DescriptionTextFormatter.Format("12345678😀rest", maxLength: 10);
        Assert.True(emoji.Length <= 10);
        Assert.False(char.IsHighSurrogate(emoji[^2]));

        var huge = "<p>" + new string('a', 50_000) + "</p>";
        var capped = DescriptionTextFormatter.Format(huge);
        Assert.Equal(DescriptionTextFormatter.DefaultMaxLength, capped.Length);
        Assert.EndsWith("…", capped, StringComparison.Ordinal);
    }

    [Fact]
    public void LibraryRow_rich_metadata_properties_bound_lists_and_collapse_empty_fields()
    {
        var sparse = new LibraryRow(Guid.NewGuid(), "Sparse", "sparse") { IsInstalled = true };
        Assert.False(sparse.HasRichMetadata);
        Assert.False(sparse.HasPublishers);
        Assert.False(sparse.HasDevelopers);
        Assert.False(sparse.HasReleaseDate);
        Assert.False(sparse.HasPlatforms);
        Assert.False(sparse.HasGenres);
        Assert.False(sparse.HasSeries);
        Assert.False(sparse.HasTags);
        Assert.False(sparse.HasCompletionStatus);
        Assert.False(sparse.HasScores);
        Assert.Equal("Library · Installed", sparse.HeroMetadataDisplay);

        var rich = new LibraryRow(Guid.NewGuid(), "Rich", "rich")
        {
            PluginSourceDisplay = "Steam",
            IsInstalled = true,
            Platforms = ["PC", "Linux", "Steam Deck", "macOS", "Console"],
            Genres = ["Action", "RPG", "Adventure"],
            Series = ["Souls", "Other Series"],
            Tags = ["T1", "T2", "T3", "T4", "T5", "T6", "T7", "T8", "T9", "T10"],
            ReleaseDate = new ReleaseDate(2022, 2, 25),
            CriticScore = 0,
            UserScore = 95,
        };

        Assert.True(rich.HasRichMetadata);
        Assert.Equal("Steam · Installed · PC · Action, RPG · Souls", rich.HeroMetadataDisplay);
        Assert.Equal("PC, Linux, Steam Deck, macOS, +1 more", rich.PlatformsDisplay);
        Assert.Equal("T1, T2, T3, T4, T5, T6, T7, T8, +2 more", rich.TagsDisplay);
        Assert.Equal("2022-02-25", rich.ReleaseDateDisplay);
        Assert.Equal("Critic 0/100 · User 95/100", rich.ScoresDisplay);

        var monthOnly = new LibraryRow(Guid.NewGuid(), "Month", "m") { ReleaseDate = new ReleaseDate(2024, 7) };
        Assert.Equal("2024-07", monthOnly.ReleaseDateDisplay);
        var yearOnly = new LibraryRow(Guid.NewGuid(), "Year", "y") { ReleaseDate = new ReleaseDate(2024) };
        Assert.Equal("2024", yearOnly.ReleaseDateDisplay);
    }
}
