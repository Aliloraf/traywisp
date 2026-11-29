using System.Globalization;
using System.Text;
using TrayWisp.Core.Output;

namespace TrayWisp.Desktop.Tray;

// The display policy for untrusted text in native UI: tooltips, menus, notifications and windows (docs/desktop-tray.md,
// "Untrusted text"). Every value that comes from plugin files, metadata, plugin output, the file system or diagnostics goes
// through one of these before it reaches a native control. The result is always plain text for a plain-text property:
// nothing here is ever interpreted as XAML, HTML, a format string or a mnemonic (MenuText escapes '&' for menus).
//
// - Identity: plugin identities, roots, program paths, arguments and URLs, which must be unambiguous. Control characters,
//   format characters (bidirectional controls, zero-width characters, tag characters), line and paragraph separators, lone
//   surrogates, unassigned code points, default-ignorable code points and U+2800 (UnicodeVisibility) and every space other
//   than U+0020 become \uXXXX escapes, one per UTF-16 code unit. A backslash followed by 'u' becomes the escape of a backslash (005C), so every "\u"
//   starts an escape, and a space at either end becomes the escape of a space (0020). Never shortened here.
// - Text: TrayWisp's own messages and diagnostics, which may quote untrusted values: the same escapes, without the
//   backslash and edge-space disambiguation. (PluginDiagnosticText.Quote alone keeps supplementary-plane format characters
//   such as tag characters raw; this policy escapes them.)
// - Label: plugin labels, titles and tooltips, already sanitized by the parser: control characters, separators and lone
//   surrogates escaped, format characters escaped except U+200D ZERO WIDTH JOINER (emoji sequences), other characters
//   (letters of every script, emoji, variation selectors, spaces) kept.
//
// Lookalike characters (homoglyphs) are not detected by any policy.
internal static class DisplayText
{
    public const string Ellipsis = "\u2026";

    public enum Kind
    {
        Identity,
        Text,
        Label,
    }

    public static string Identity(string? value) => Escape(value, Kind.Identity);

    public static string Text(string? value) => Escape(value, Kind.Text);

    public static string Label(string? value) => Escape(value, Kind.Label);

    public static string Escape(string? value, Kind kind)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(value.Length + 8);
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (char.IsHighSurrogate(c) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
            {
                var rune = new Rune(c, value[i + 1]);
                if (IsUnsafe(Rune.GetUnicodeCategory(rune), rune.Value, kind))
                {
                    AppendEscape(builder, c);
                    AppendEscape(builder, value[i + 1]);
                }
                else
                {
                    builder.Append(c).Append(value[i + 1]);
                }

                i++;
                continue;
            }

            if (char.IsSurrogate(c) || IsUnsafe(CharUnicodeInfo.GetUnicodeCategory(c), c, kind) || (kind == Kind.Identity && IsAmbiguous(value, i)))
            {
                AppendEscape(builder, c);
            }
            else
            {
                builder.Append(c);
            }
        }

        return builder.ToString();
    }

    // Shortens already escaped text to at most maxLength UTF-16 code units, including the ellipsis, without splitting a
    // user-perceived character (an extended grapheme cluster, so never a surrogate pair or an emoji sequence) or an
    // escape sequence.
    public static string Truncate(string text, int maxLength)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxLength, 1);
        if (text.Length <= maxLength)
        {
            return text;
        }

        int budget = maxLength - Ellipsis.Length;
        int end = 0;
        while (end < text.Length)
        {
            int next = end + ElementLength(text, end);
            if (next > budget)
            {
                break;
            }

            end = next;
        }

        return string.Concat(text.AsSpan(0, end), Ellipsis);
    }

    // Shortens escaped text in the middle, keeping its start and its end (for identities, whose file name is at the end), so
    // that two long identities that differ only near their end stay distinguishable. The full value is always available in
    // the plugin information window.
    public static string TruncateMiddle(string text, int maxLength)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxLength, 3);
        if (text.Length <= maxLength)
        {
            return text;
        }

        List<(int Start, int Length)> elements = Elements(text);
        int budget = maxLength - Ellipsis.Length;
        int headBudget = budget / 3;
        int head = 0;
        int headLength = 0;
        while (head < elements.Count && headLength + elements[head].Length <= headBudget)
        {
            headLength += elements[head].Length;
            head++;
        }

        int tail = elements.Count;
        int tailLength = 0;
        while (tail > head && headLength + tailLength + elements[tail - 1].Length <= budget)
        {
            tail--;
            tailLength += elements[tail].Length;
        }

        return string.Concat(text.AsSpan(0, headLength), Ellipsis, text.AsSpan(text.Length - tailLength));
    }

    // Text for a Windows Forms menu item: '&' would start a keyboard mnemonic, so it is doubled.
    public static string MenuText(string text) => text.Replace("&", "&&", StringComparison.Ordinal);

    // The length of the user-perceived character (or escape sequence) starting at index.
    private static int ElementLength(string text, int index)
    {
        if (text[index] == '\\' && index + 6 <= text.Length && text[index + 1] == 'u' && IsHex(text.AsSpan(index + 2, 4)))
        {
            return 6;
        }

        return StringInfo.GetNextTextElementLength(text.AsSpan(index));
    }

    private static List<(int Start, int Length)> Elements(string text)
    {
        var elements = new List<(int, int)>();
        for (int index = 0; index < text.Length;)
        {
            int length = ElementLength(text, index);
            elements.Add((index, length));
            index += length;
        }

        return elements;
    }

    private static bool IsHex(ReadOnlySpan<char> digits)
    {
        foreach (char digit in digits)
        {
            if (!char.IsAsciiHexDigit(digit))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsUnsafe(UnicodeCategory category, int codePoint, Kind kind) => category switch
    {
        UnicodeCategory.Control or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator
            or UnicodeCategory.Surrogate or UnicodeCategory.OtherNotAssigned => true,
        UnicodeCategory.Format => !(kind == Kind.Label && codePoint == 0x200D),
        _ when kind == Kind.Label => false,
        UnicodeCategory.SpaceSeparator => codePoint != ' ',
        _ => UnicodeVisibility.IsDefaultIgnorableOrBlank(codePoint),
    };

    private static bool IsAmbiguous(string value, int index) => value[index] switch
    {
        '\\' => index + 1 < value.Length && value[index + 1] == 'u',
        ' ' => index == 0 || index == value.Length - 1,
        _ => false,
    };

    private static void AppendEscape(StringBuilder builder, char c) => builder.Append(CultureInfo.InvariantCulture, $"\\u{(int)c:X4}");
}
