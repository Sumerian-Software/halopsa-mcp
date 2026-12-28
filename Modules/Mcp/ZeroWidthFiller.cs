using System.Globalization;
using System.Text;
using ModelContextProtocol.Protocol;

namespace HaloPsaMcp.Modules.Mcp;

/// <summary>
/// Removes the zero-width characters emails use as layout filler, which security gateways block as hidden text.
/// Other invisible characters, such as Unicode tags, are kept so that a gateway can still detect them.
/// </summary>
internal static class ZeroWidthFiller {
    private const char ZeroWidthSpace = '\u200B';
    private const char NonJoiner = '\u200C';
    private const char Joiner = '\u200D';
    private const char WordJoiner = '\u2060';
    private const char ByteOrderMark = '\uFEFF';

    // Scripts that use joiners start at Arabic; before it they are filler.
    private const char FirstJoiningScript = '\u0600';

    internal static void Remove(CallToolResult result) {
        foreach (var block in result.Content.OfType<TextContentBlock>()) {
            block.Text = Remove(block.Text);
        }
    }

    internal static void Remove(ReadResourceResult result) {
        foreach (var contents in result.Contents.OfType<TextResourceContents>()) {
            contents.Text = Remove(contents.Text);
        }
    }

    /// <summary>Handles the characters themselves and their JSON escapes (<c>\u200B</c>).</summary>
    internal static string Remove(string text) {
        if (string.IsNullOrEmpty(text) || !MayContain(text)) {
            return text;
        }
        var kept = new StringBuilder(text.Length);
        var previous = '\0';
        for (var i = 0; i < text.Length;) {
            var (current, length) = Read(text, i);
            var next = i + length < text.Length ? Read(text, i + length).Value : '\0';
            var filler = current is ZeroWidthSpace or WordJoiner or ByteOrderMark
                || (current is NonJoiner or Joiner && !(IsJoined(previous) && IsJoined(next)));
            if (!filler) {
                kept.Append(text, i, length);
            }
            previous = current;
            i += length;
        }
        return kept.ToString();
    }

    private static bool MayContain(string text) =>
        text.AsSpan().IndexOfAny([ZeroWidthSpace, NonJoiner, Joiner, WordJoiner, ByteOrderMark]) >= 0
        || text.Contains(@"\u20", StringComparison.Ordinal)
        || text.Contains(@"\ufeff", StringComparison.OrdinalIgnoreCase);

    private static (char Value, int Length) Read(string text, int index) {
        if (text[index] != '\\' || index + 1 >= text.Length) {
            return (text[index], 1);
        }
        return text[index + 1] == 'u' && index + 6 <= text.Length
            && ushort.TryParse(text.AsSpan(index + 2, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var code)
                ? ((char)code, 6)
                : ('\\', 2);
    }

    private static bool IsJoined(char value) =>
        value >= FirstJoiningScript
        && (char.IsLetter(value) || char.IsSurrogate(value) || char.GetUnicodeCategory(value)
            is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.OtherSymbol);
}
