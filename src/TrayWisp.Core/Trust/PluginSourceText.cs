using System.Globalization;
using System.Text;
using TrayWisp.Core.Output;
using TrayWisp.Core.Plugins;

namespace TrayWisp.Core.Trust;

/// <summary>How a reviewed plugin file is encoded.</summary>
public enum PluginSourceEncoding
{
    /// <summary>UTF-8 without a byte order mark (which includes ASCII).</summary>
    Utf8,

    /// <summary>UTF-8 with a byte order mark.</summary>
    Utf8WithByteOrderMark,

    /// <summary>UTF-16, little-endian, with a byte order mark.</summary>
    Utf16LittleEndian,

    /// <summary>UTF-16, big-endian, with a byte order mark.</summary>
    Utf16BigEndian,
}

/// <summary>Why a plugin file cannot be displayed faithfully for review.</summary>
public enum PluginSourceProblem
{
    /// <summary>The file can be displayed.</summary>
    None,

    /// <summary>The file contains NUL characters, so it is binary data or text in an unmarked multi-byte encoding.</summary>
    Binary,

    /// <summary>The bytes are not valid in the encoding the file has.</summary>
    MalformedEncoding,

    /// <summary>The file has, or declares, an encoding its interpreter does not read as the one it would be displayed in.</summary>
    UnsupportedEncoding,

    /// <summary>Interpreters disagree about the file's encoding, so it could run as other text than the displayed one.</summary>
    AmbiguousEncoding,

    /// <summary>The text has too many lines, too long lines, or grows too long once invisible characters are marked.</summary>
    NotDisplayable,
}

/// <summary>
/// The exact text of a plugin file, prepared for review by a person: decoded strictly (never with replacement characters),
/// with every character that could hide, reorder or imitate something shown as a visible mark. Pure: it executes, parses and
/// loads nothing. See docs/plugin-management.md ("Source review").
/// </summary>
/// <remarks>
/// <para>The display is the source with three changes only: each marked character becomes <c>U+XXXX</c> between
/// U+27E6 and U+27E7 (a literal U+27E6 is marked too, so every U+27E6 starts a mark), CR LF becomes one line break, and a line break follows the
/// mark of a lone CR, U+0085, U+2028 and U+2029, which interpreters may treat as one. Tabs, spaces, letters of every
/// script, combining marks and emoji are kept. Lookalike characters (homoglyphs) are not detected.</para>
/// <para>The encoding rules follow what the interpreters read: Python and Node.js read UTF-8 only (and a Python encoding
/// declaration other than UTF-8 changes what runs), Windows PowerShell 5.1 reads files without a byte order mark in the
/// system's ANSI code page (where UTF-8 bytes can become quotation marks), so such a file must be ASCII.</para>
/// </remarks>
public sealed class PluginSourceText
{
    /// <summary>Most displayed lines: 20,000.</summary>
    public const int MaxLines = 20_000;

    /// <summary>Longest displayed line: 4,096 UTF-16 code units.</summary>
    public const int MaxLineLength = 4096;

    /// <summary>Longest displayed text: 2,097,152 UTF-16 code units.</summary>
    public const int MaxDisplayLength = 2 * 1024 * 1024;

    /// <summary>The character that starts every mark.</summary>
    public const char MarkStart = (char)0x27E6;

    /// <summary>The character that ends every mark.</summary>
    public const char MarkEnd = (char)0x27E7;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private PluginSourceText(PluginSourceProblem problem, PluginSourceEncoding? encoding, string explanation)
    {
        Problem = problem;
        Encoding = encoding;
        Explanation = explanation;
    }

    /// <summary>Why the source cannot be displayed; <see cref="PluginSourceProblem.None"/> when it can.</summary>
    public PluginSourceProblem Problem { get; }

    /// <summary>Whether the complete source is displayed by <see cref="DisplayText"/>.</summary>
    public bool IsDisplayable => Problem == PluginSourceProblem.None;

    /// <summary>The detected encoding, when one was detected.</summary>
    public PluginSourceEncoding? Encoding { get; }

    /// <summary>A fixed English explanation of <see cref="Problem"/>; empty when there is none. Never quotes the source.</summary>
    public string Explanation { get; }

    /// <summary>The complete source as it is shown, lines separated by LF; empty when it is not displayable.</summary>
    public string DisplayText { get; private init; } = string.Empty;

    /// <summary>The number of displayed lines.</summary>
    public int LineCount { get; private init; }

    /// <summary>The length of the longest displayed line.</summary>
    public int LongestLine { get; private init; }

    /// <summary>How many characters are shown as marks instead of themselves.</summary>
    public int MarkedCharacters { get; private init; }

    /// <summary>Whether letters written from right to left occur, around which text can be displayed in another order.</summary>
    public bool HasRightToLeftText { get; private init; }

    /// <summary>Prepares the bytes of a plugin file for review.</summary>
    /// <param name="source">The complete file content.</param>
    /// <param name="language">The plugin's language, which decides the encodings its interpreter reads.</param>
    public static PluginSourceText Create(ReadOnlySpan<byte> source, PluginLanguage language)
    {
        PluginSourceEncoding encoding;
        ReadOnlySpan<byte> content = source;
        if (source.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE, 0x00, 0x00]) || source.StartsWith((ReadOnlySpan<byte>)[0x00, 0x00, 0xFE, 0xFF]))
        {
            return Failed(PluginSourceProblem.UnsupportedEncoding, null, "The file is UTF-32, which is not supported.");
        }

        if (source.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
        {
            encoding = PluginSourceEncoding.Utf8WithByteOrderMark;
            content = source[3..];
        }
        else if (source.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE]))
        {
            encoding = PluginSourceEncoding.Utf16LittleEndian;
            content = source[2..];
        }
        else if (source.StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF]))
        {
            encoding = PluginSourceEncoding.Utf16BigEndian;
            content = source[2..];
        }
        else
        {
            encoding = PluginSourceEncoding.Utf8;
        }

        string text;
        try
        {
            text = encoding switch
            {
                PluginSourceEncoding.Utf16LittleEndian => new UnicodeEncoding(bigEndian: false, byteOrderMark: false, throwOnInvalidBytes: true).GetString(content),
                PluginSourceEncoding.Utf16BigEndian => new UnicodeEncoding(bigEndian: true, byteOrderMark: false, throwOnInvalidBytes: true).GetString(content),
                _ => StrictUtf8.GetString(content),
            };
        }
        catch (DecoderFallbackException)
        {
            return Failed(
                content.Contains((byte)0) && encoding is PluginSourceEncoding.Utf8 or PluginSourceEncoding.Utf8WithByteOrderMark ? PluginSourceProblem.Binary : PluginSourceProblem.MalformedEncoding,
                encoding,
                "The file is not valid text in its encoding (UTF-8, or UTF-16 with a byte order mark).");
        }

        if (text.Contains('\0', StringComparison.Ordinal))
        {
            return Failed(PluginSourceProblem.Binary, encoding, "The file contains NUL characters: it is binary data, or text in an encoding without a byte order mark.");
        }

        return CheckLanguage(text, encoding, language) ?? Render(text, encoding);
    }

    // Whether the interpreter reads the same text that would be displayed.
    private static PluginSourceText? CheckLanguage(string text, PluginSourceEncoding encoding, PluginLanguage language)
    {
        bool utf16 = encoding is PluginSourceEncoding.Utf16LittleEndian or PluginSourceEncoding.Utf16BigEndian;
        switch (language)
        {
            case PluginLanguage.PowerShell or PluginLanguage.Batch when encoding == PluginSourceEncoding.Utf8 && !Ascii.IsValid(text):
                return Failed(
                    PluginSourceProblem.AmbiguousEncoding,
                    encoding,
                    "The file has no byte order mark and contains non-ASCII characters. Windows PowerShell 5.1 reads such files in the system's ANSI code page, so it could run as other text than the one shown here. Save it as UTF-8 with a byte order mark.");
            case not PluginLanguage.PowerShell when utf16:
                return Failed(PluginSourceProblem.UnsupportedEncoding, encoding, "The file is UTF-16, which its interpreter does not read. Save it as UTF-8.");
            case PluginLanguage.Python when DeclaresOtherEncoding(text):
                return Failed(
                    PluginSourceProblem.UnsupportedEncoding,
                    encoding,
                    "The file declares an encoding other than UTF-8 in its first two lines, so Python could run other text than the one shown here.");
            default:
                return null;
        }
    }

    // PEP 263: a comment in the first or second line containing "coding" followed by ':' or '=' and a name. Conservative:
    // every occurrence counts, and the second line counts whatever the first one is.
    private static bool DeclaresOtherEncoding(string text)
    {
        int start = 0;
        for (int line = 0; line < 2 && start < text.Length; line++)
        {
            int end = text.AsSpan(start).IndexOfAny('\r', '\n');
            end = end < 0 ? text.Length : start + end;
            ReadOnlySpan<char> content = text.AsSpan(start, end - start).TrimStart(" \t\f");
            if (content.StartsWith('#'))
            {
                int index;
                while ((index = content.IndexOf("coding", StringComparison.Ordinal)) >= 0)
                {
                    content = content[(index + "coding".Length)..];
                    if (content.Length == 0 || content[0] is not (':' or '='))
                    {
                        continue;
                    }

                    ReadOnlySpan<char> name = content[1..].TrimStart(" \t");
                    int length = 0;
                    while (length < name.Length && (char.IsAsciiLetterOrDigit(name[length]) || name[length] is '-' or '_' or '.'))
                    {
                        length++;
                    }

                    if (length > 0 && !IsUtf8Name(name[..length].ToString()))
                    {
                        return true;
                    }
                }
            }

            start = end + (end + 1 < text.Length && text[end] == '\r' && text[end + 1] == '\n' ? 2 : 1);
        }

        return false;
    }

    // As Python normalizes names: "utf-8", "utf8", "utf_8", and "utf-8-" followed by anything (editors add suffixes).
    private static bool IsUtf8Name(string name)
    {
        string normalized = name.Replace('_', '-');
        return normalized.Equals("utf-8", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("utf8", StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith("utf-8-", StringComparison.OrdinalIgnoreCase);
    }

    private static PluginSourceText Render(string text, PluginSourceEncoding encoding)
    {
        var display = new StringBuilder(text.Length + 64);
        int lines = 1;
        int longest = 0;
        int lineStart = 0;
        int marked = 0;
        bool rightToLeft = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c is '\n' || (c is '\r' && i + 1 < text.Length && text[i + 1] == '\n'))
            {
                i += c is '\r' ? 1 : 0;
                Break(display, ref lines, ref longest, ref lineStart);
            }
            else if (c is '\t' or (>= ' ' and <= '~'))
            {
                display.Append(c);
            }
            else
            {
                // Decoded strictly, so every surrogate is part of a pair.
                var rune = char.IsHighSurrogate(c) ? new Rune(c, text[++i]) : new Rune(c);
                rightToLeft |= IsRightToLeft(rune.Value);
                if (IsMarked(rune))
                {
                    marked++;
                    display.Append(MarkStart).Append("U+").Append(rune.Value.ToString("X4", CultureInfo.InvariantCulture)).Append(MarkEnd);
                    if (rune.Value is '\r' or 0x85 or 0x2028 or 0x2029)
                    {
                        Break(display, ref lines, ref longest, ref lineStart);
                    }
                }
                else
                {
                    display.Append(rune.ToString());
                }
            }

            if (display.Length > MaxDisplayLength || lines > MaxLines || display.Length - lineStart > MaxLineLength || longest > MaxLineLength)
            {
                return Failed(
                    PluginSourceProblem.NotDisplayable,
                    encoding,
                    string.Create(CultureInfo.InvariantCulture, $"The file cannot be displayed reliably: it has more than {MaxLines} lines, a line longer than {MaxLineLength} characters, or too many characters that have to be marked."));
            }
        }

        return new PluginSourceText(PluginSourceProblem.None, encoding, string.Empty)
        {
            DisplayText = display.ToString(),
            LineCount = lines,
            LongestLine = Math.Max(longest, display.Length - lineStart),
            MarkedCharacters = marked,
            HasRightToLeftText = rightToLeft,
        };
    }

    private static void Break(StringBuilder display, ref int lines, ref int longest, ref int lineStart)
    {
        longest = Math.Max(longest, display.Length - lineStart);
        display.Append('\n');
        lineStart = display.Length;
        lines++;
    }

    // Characters that are invisible, change the order of other text, look like an ordinary space or line break, or have no
    // agreed appearance; and the mark's own first character.
    private static bool IsMarked(Rune rune) => rune.Value == MarkStart || Rune.GetUnicodeCategory(rune) switch
    {
        UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator
            or UnicodeCategory.Surrogate or UnicodeCategory.OtherNotAssigned or UnicodeCategory.PrivateUse or UnicodeCategory.SpaceSeparator => true,
        _ => UnicodeVisibility.IsDefaultIgnorableOrBlank(rune.Value),
    };

    // The blocks of right-to-left scripts (Hebrew to Arabic Extended-A, presentation forms, and the supplementary ranges).
    private static bool IsRightToLeft(int codePoint) => codePoint is (>= 0x0590 and <= 0x08FF) or (>= 0xFB1D and <= 0xFDFF) or (>= 0xFE70 and <= 0xFEFE) or (>= 0x10800 and <= 0x10FFF) or (>= 0x1E800 and <= 0x1EFFF);

    private static PluginSourceText Failed(PluginSourceProblem problem, PluginSourceEncoding? encoding, string explanation) => new(problem, encoding, explanation);
}
