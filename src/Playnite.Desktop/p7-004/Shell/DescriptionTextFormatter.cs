using System.Net;
using System.Text;

namespace Playnite.Desktop.Shell;

/// <summary>
/// Pure formatter that turns stored HTML or plain-text game descriptions into bounded plain text
/// without a WebView or raw HTML rendering.
/// </summary>
public static class DescriptionTextFormatter
{
    public const int DefaultMaxLength = 2000;
    private const int TextChunkSize = 4096;

    /// <summary>Converts HTML or plain text into clean, length-bounded plain text.</summary>
    public static string Format(string? html, int maxLength = DefaultMaxLength)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxLength);
        if (maxLength == 0 || string.IsNullOrWhiteSpace(html))
        {
            return string.Empty;
        }

        var source = html.AsSpan();
        var hasBlockMarkup = ContainsBlockMarkup(source);
        var output = new StringBuilder(Math.Min(source.Length, maxLength + 16));
        var pendingNewlines = 0;
        var pendingSpace = false;
        var pendingBullet = false;
        var inListItem = false;
        var hasContent = false;
        var inPreDepth = 0;
        var truncated = false;
        var textStart = 0;
        var index = 0;

        while (index < source.Length && !truncated)
        {
            if (source[index] != '<')
            {
                index++;
                continue;
            }

            if (IsCommentStart(source, index))
            {
                FlushText(source[textStart..index]);
                if (truncated)
                {
                    break;
                }

                var commentEnd = IndexOfCommentEnd(source, index + 4);
                index = commentEnd >= 0 ? commentEnd + 3 : source.Length;
                textStart = index;
                continue;
            }

            if (IsProcessingInstructionStart(source, index))
            {
                FlushText(source[textStart..index]);
                if (truncated)
                {
                    break;
                }

                var piEnd = IndexOfProcessingInstructionEnd(source, index + 2);
                index = piEnd >= 0 ? piEnd + 2 : source.Length;
                textStart = index;
                continue;
            }

            if (!TryReadTag(source, index, out var tagEnd, out var isClosing, out var isSelfClosing, out var tagName, out var isUnclosedTag))
            {
                if (isUnclosedTag)
                {
                    // Drop unclosed trailing markup instead of leaking raw tag fragments.
                    FlushText(source[textStart..index]);
                    index = source.Length;
                    textStart = index;
                    break;
                }

                index++;
                continue;
            }

            FlushText(source[textStart..index]);
            if (truncated)
            {
                break;
            }

            index = tagEnd + 1;

            if (!isClosing && !isSelfClosing && IsIgnoredContentTag(tagName))
            {
                index = SkipIgnoredElement(source, index, tagName);
                textStart = index;
                continue;
            }

            ApplyTagBreak(tagName, isClosing, isSelfClosing, ref pendingNewlines, ref pendingSpace, ref pendingBullet, ref inListItem, ref inPreDepth);
            textStart = index;
        }

        if (!truncated && textStart < source.Length)
        {
            FlushText(source[textStart..]);
        }

        var result = output.ToString();
        if (result.Length == 0)
        {
            return string.Empty;
        }

        return truncated || result.Length > maxLength
            ? Truncate(result, maxLength)
            : result;

        void FlushText(ReadOnlySpan<char> raw)
        {
            if (raw.IsEmpty || truncated)
            {
                return;
            }

            var offset = 0;
            while (offset < raw.Length && !truncated)
            {
                var length = Math.Min(TextChunkSize, raw.Length - offset);
                if (offset + length < raw.Length)
                {
                    // Avoid splitting an HTML entity (&...;) or surrogate pair across chunks.
                    var chunkSpan = raw.Slice(offset, length);
                    var lastAmp = chunkSpan.LastIndexOf('&');
                    if (lastAmp >= 0 && lastAmp >= length - 16 && chunkSpan[lastAmp..].IndexOf(';') < 0 && lastAmp > 0)
                    {
                        length = lastAmp;
                    }
                    else if (length > 1 && char.IsHighSurrogate(raw[offset + length - 1]))
                    {
                        length--;
                    }
                }

                var chunk = raw.Slice(offset, length);
                offset += length;

                var text = chunk.Contains('&') ? WebUtility.HtmlDecode(chunk.ToString()) : chunk.ToString();
                for (var i = 0; i < text.Length; i++)
                {
                    var ch = text[i];
                    if (ch is '\r' or '\n')
                    {
                        if (ch == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                        {
                            i++;
                        }

                        if (!hasBlockMarkup || inPreDepth > 0)
                        {
                            pendingNewlines = Math.Min(2, pendingNewlines + 1);
                            pendingSpace = false;
                        }
                        else
                        {
                            pendingSpace = true;
                        }

                        continue;
                    }

                    if (ch == '\u00A0' || ch == '\t' || char.IsWhiteSpace(ch))
                    {
                        pendingSpace = true;
                        continue;
                    }

                    if (char.IsControl(ch))
                    {
                        continue;
                    }

                    if (hasContent && pendingNewlines > 0)
                    {
                        for (var n = 0; n < pendingNewlines; n++)
                        {
                            output.Append('\n');
                        }

                        pendingNewlines = 0;
                        pendingSpace = false;
                    }
                    else
                    {
                        pendingNewlines = 0;
                    }

                    if (pendingBullet)
                    {
                        output.Append("• ");
                        pendingBullet = false;
                        pendingSpace = false;
                    }
                    else if (pendingSpace && hasContent)
                    {
                        output.Append(' ');
                        pendingSpace = false;
                    }
                    else
                    {
                        pendingSpace = false;
                    }

                    output.Append(ch);
                    if (char.IsHighSurrogate(ch) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                    {
                        output.Append(text[++i]);
                    }

                    hasContent = true;
                    if (output.Length > maxLength)
                    {
                        truncated = true;
                        return;
                    }
                }
            }
        }
    }

    private static bool ContainsBlockMarkup(ReadOnlySpan<char> source)
    {
        for (var i = 0; i < source.Length; i++)
        {
            if (source[i] != '<')
            {
                continue;
            }

            if (IsCommentStart(source, i))
            {
                var end = IndexOfCommentEnd(source, i + 4);
                if (end < 0)
                {
                    return false;
                }

                i = end + 2;
                continue;
            }

            if (IsProcessingInstructionStart(source, i))
            {
                var end = IndexOfProcessingInstructionEnd(source, i + 2);
                if (end < 0)
                {
                    return false;
                }

                i = end + 1;
                continue;
            }

            if (TryReadTag(source, i, out var tagEnd, out var isClosing, out var isSelfClosing, out var tagName, out var isUnclosedTag))
            {
                if (!isClosing && !isSelfClosing && IsIgnoredContentTag(tagName))
                {
                    i = SkipIgnoredElement(source, tagEnd + 1, tagName) - 1;
                    continue;
                }

                if (IsBlockOrBreakTag(tagName))
                {
                    return true;
                }

                i = tagEnd;
            }
            else if (isUnclosedTag)
            {
                // No closing '>' exists in the remaining input; stop in O(N).
                return false;
            }
        }

        return false;
    }

    private static bool IsCommentStart(ReadOnlySpan<char> source, int index) =>
        index + 3 < source.Length
        && source[index] == '<'
        && source[index + 1] == '!'
        && source[index + 2] == '-'
        && source[index + 3] == '-';

    private static int IndexOfCommentEnd(ReadOnlySpan<char> source, int start)
    {
        var relative = source[start..].IndexOf("-->", StringComparison.Ordinal);
        return relative >= 0 ? start + relative : -1;
    }

    private static bool IsProcessingInstructionStart(ReadOnlySpan<char> source, int index) =>
        index + 1 < source.Length
        && source[index] == '<'
        && source[index + 1] == '?';

    private static int IndexOfProcessingInstructionEnd(ReadOnlySpan<char> source, int start)
    {
        var relative = source[start..].IndexOf("?>", StringComparison.Ordinal);
        return relative >= 0 ? start + relative : -1;
    }

    private static bool LooksLikeTagStart(ReadOnlySpan<char> source, int index)
    {
        if (index + 1 >= source.Length || source[index] != '<')
        {
            return false;
        }

        var next = source[index + 1];
        if (char.IsAsciiLetter(next))
        {
            return true;
        }

        return (next == '/' || next == '!')
            && index + 2 < source.Length
            && char.IsAsciiLetter(source[index + 2]);
    }

    private static bool TryReadTag(
        ReadOnlySpan<char> source,
        int start,
        out int tagEnd,
        out bool isClosing,
        out bool isSelfClosing,
        out ReadOnlySpan<char> tagName,
        out bool isUnclosedTag)
    {
        tagEnd = -1;
        isClosing = false;
        isSelfClosing = false;
        tagName = default;
        isUnclosedTag = false;

        if (!LooksLikeTagStart(source, start))
        {
            return false;
        }

        var pos = start + 1;
        if (source[pos] == '/')
        {
            isClosing = true;
            pos++;
        }
        else if (source[pos] == '!')
        {
            pos++;
        }

        var nameStart = pos;
        while (pos < source.Length)
        {
            var ch = source[pos];
            if (char.IsAsciiLetterOrDigit(ch) || ch == '-')
            {
                pos++;
                continue;
            }

            // Allow XML namespace prefixes like <o:p>, but reject URLs like <http://...>.
            if (ch == ':' && pos + 1 < source.Length && char.IsAsciiLetter(source[pos + 1]))
            {
                pos++;
                continue;
            }

            break;
        }

        if (pos == nameStart)
        {
            return false;
        }

        // Reject non-tag tokens like "<a+b>" where the tag name is immediately followed by punctuation
        // other than whitespace, '/', or '>'.
        if (pos < source.Length && !char.IsWhiteSpace(source[pos]) && source[pos] != '/' && source[pos] != '>')
        {
            return false;
        }

        tagName = source[nameStart..pos];
        var quote = '\0';
        var firstGt = -1;
        for (var i = pos; i < source.Length; i++)
        {
            var ch = source[i];
            if (quote != '\0')
            {
                if (ch == '>' && firstGt < 0)
                {
                    firstGt = i;
                }
                else if (ch == quote)
                {
                    quote = '\0';
                }

                continue;
            }

            if (ch is '"' or '\'')
            {
                quote = ch;
                continue;
            }

            if (ch == '>')
            {
                tagEnd = i;
                isSelfClosing = ComputeIsSelfClosing(source, start, i, isClosing);
                return true;
            }
        }

        // An unclosed attribute quote should not swallow the rest of the description if a '>' existed.
        if (firstGt >= 0)
        {
            tagEnd = firstGt;
            isSelfClosing = ComputeIsSelfClosing(source, start, firstGt, isClosing);
            return true;
        }

        isUnclosedTag = true;
        return false;
    }

    private static bool ComputeIsSelfClosing(ReadOnlySpan<char> source, int start, int gtIndex, bool isClosing)
    {
        if (isClosing)
        {
            return false;
        }

        var prev = gtIndex - 1;
        while (prev > start && char.IsWhiteSpace(source[prev]))
        {
            prev--;
        }

        return prev > start && source[prev] == '/';
    }

    private static int SkipIgnoredElement(ReadOnlySpan<char> source, int start, ReadOnlySpan<char> tagName)
    {
        var i = start;
        while (i < source.Length)
        {
            if (source[i] == '<' && i + 1 < source.Length && source[i + 1] == '/')
            {
                if (TryReadTag(source, i, out var end, out var closing, out _, out var candidate, out var isUnclosed))
                {
                    if (closing && candidate.Equals(tagName, StringComparison.OrdinalIgnoreCase))
                    {
                        return end + 1;
                    }

                    i = end + 1;
                    continue;
                }

                if (isUnclosed)
                {
                    return source.Length;
                }
            }

            i++;
        }

        return source.Length;
    }

    private static bool IsIgnoredContentTag(ReadOnlySpan<char> tagName) =>
        tagName.Equals("script", StringComparison.OrdinalIgnoreCase)
        || tagName.Equals("style", StringComparison.OrdinalIgnoreCase)
        || tagName.Equals("head", StringComparison.OrdinalIgnoreCase)
        || tagName.Equals("noscript", StringComparison.OrdinalIgnoreCase);

    private static bool IsBlockOrBreakTag(ReadOnlySpan<char> tagName) =>
        IsParagraphTag(tagName)
        || IsLineBlockTag(tagName)
        || tagName.Equals("br", StringComparison.OrdinalIgnoreCase)
        || tagName.Equals("li", StringComparison.OrdinalIgnoreCase)
        || tagName.Equals("pre", StringComparison.OrdinalIgnoreCase);

    private static bool IsParagraphTag(ReadOnlySpan<char> tagName) =>
        tagName.Equals("p", StringComparison.OrdinalIgnoreCase)
        || tagName.Equals("h1", StringComparison.OrdinalIgnoreCase)
        || tagName.Equals("h2", StringComparison.OrdinalIgnoreCase)
        || tagName.Equals("h3", StringComparison.OrdinalIgnoreCase)
        || tagName.Equals("h4", StringComparison.OrdinalIgnoreCase)
        || tagName.Equals("h5", StringComparison.OrdinalIgnoreCase)
        || tagName.Equals("h6", StringComparison.OrdinalIgnoreCase)
        || tagName.Equals("ul", StringComparison.OrdinalIgnoreCase)
        || tagName.Equals("ol", StringComparison.OrdinalIgnoreCase)
        || tagName.Equals("blockquote", StringComparison.OrdinalIgnoreCase)
        || tagName.Equals("hr", StringComparison.OrdinalIgnoreCase)
        || tagName.Equals("section", StringComparison.OrdinalIgnoreCase)
        || tagName.Equals("article", StringComparison.OrdinalIgnoreCase)
        || tagName.Equals("dl", StringComparison.OrdinalIgnoreCase);

    private static bool IsLineBlockTag(ReadOnlySpan<char> tagName) =>
        tagName.Equals("div", StringComparison.OrdinalIgnoreCase)
        || tagName.Equals("tr", StringComparison.OrdinalIgnoreCase)
        || tagName.Equals("dt", StringComparison.OrdinalIgnoreCase)
        || tagName.Equals("dd", StringComparison.OrdinalIgnoreCase)
        || tagName.Equals("header", StringComparison.OrdinalIgnoreCase)
        || tagName.Equals("footer", StringComparison.OrdinalIgnoreCase)
        || tagName.Equals("table", StringComparison.OrdinalIgnoreCase);

    private static void ApplyTagBreak(
        ReadOnlySpan<char> tagName,
        bool isClosing,
        bool isSelfClosing,
        ref int pendingNewlines,
        ref bool pendingSpace,
        ref bool pendingBullet,
        ref bool inListItem,
        ref int inPreDepth)
    {
        if (tagName.Equals("br", StringComparison.OrdinalIgnoreCase))
        {
            pendingNewlines = Math.Min(2, pendingNewlines + 1);
            pendingSpace = false;
            return;
        }

        if (tagName.Equals("li", StringComparison.OrdinalIgnoreCase))
        {
            pendingNewlines = Math.Max(pendingNewlines, 1);
            pendingSpace = false;
            inListItem = !isClosing;
            pendingBullet = !isClosing;
            return;
        }

        if (tagName.Equals("ul", StringComparison.OrdinalIgnoreCase)
            || tagName.Equals("ol", StringComparison.OrdinalIgnoreCase))
        {
            inListItem = false;
            pendingBullet = false;
            pendingNewlines = 2;
            pendingSpace = false;
            return;
        }

        if (tagName.Equals("pre", StringComparison.OrdinalIgnoreCase))
        {
            if (isClosing)
            {
                if (inPreDepth > 0)
                {
                    inPreDepth--;
                }
            }
            else if (!isSelfClosing)
            {
                inPreDepth++;
            }

            if (!inListItem)
            {
                pendingBullet = false;
            }
            pendingNewlines = inListItem ? Math.Max(pendingNewlines, 1) : 2;
            pendingSpace = false;
            return;
        }

        if (IsParagraphTag(tagName))
        {
            if (inListItem)
            {
                pendingNewlines = Math.Max(pendingNewlines, 1);
            }
            else
            {
                pendingBullet = false;
                pendingNewlines = 2;
            }
            pendingSpace = false;
            return;
        }

        if (IsLineBlockTag(tagName))
        {
            if (!inListItem)
            {
                pendingBullet = false;
            }
            pendingNewlines = Math.Max(pendingNewlines, 1);
            pendingSpace = false;
            return;
        }

        if (tagName.Equals("td", StringComparison.OrdinalIgnoreCase)
            || tagName.Equals("th", StringComparison.OrdinalIgnoreCase))
        {
            pendingSpace = true;
        }
    }

    private static string Truncate(string text, int maxLength)
    {
        if (maxLength <= 1)
        {
            return "…";
        }

        var limit = Math.Min(text.Length, maxLength - 1);
        if (limit > 0 && char.IsHighSurrogate(text[limit - 1]))
        {
            limit--;
        }

        var cut = limit;
        if (limit < text.Length && !char.IsWhiteSpace(text[limit]))
        {
            var floor = limit / 2;
            for (var i = limit - 1; i >= floor; i--)
            {
                if (char.IsWhiteSpace(text[i]))
                {
                    cut = i;
                    break;
                }
            }
        }

        var trimmed = text[..cut].TrimEnd();
        if (trimmed.EndsWith("\n•", StringComparison.Ordinal))
        {
            trimmed = trimmed[..^2].TrimEnd();
        }
        else if (trimmed == "•")
        {
            trimmed = string.Empty;
        }

        return trimmed.Length == 0 ? "…" : trimmed + "…";
    }
}
