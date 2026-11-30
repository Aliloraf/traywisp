using TrayWisp.Core.Plugins;

namespace TrayWisp.Core.Output;

/// <summary>Which output protocol a plugin's standard output selects with its first line.</summary>
public enum OutputProtocol
{
    /// <summary>Output without a protocol marker: the SwiftBar/xbar-style text format (docs/output-protocol.md).</summary>
    Text,

    /// <summary>Output that starts with <see cref="PluginOutputProtocol.JsonVersion1Marker"/> (docs/json-output-protocol.md).</summary>
    Json1,

    /// <summary>Output that starts with the reserved marker prefix, but not with a supported marker. It is always rejected.</summary>
    Unsupported,
}

/// <summary>
/// The one entry point for decoded plugin output: selects the protocol by the first line and applies exactly one parser.
/// A pure function that never throws for any input. A marked output is never parsed as text, whatever is wrong with it,
/// and an unmarked output is never parsed as JSON, whatever it looks like. See docs/json-output-protocol.md.
/// </summary>
public static class PluginOutputProtocol
{
    /// <summary>
    /// The reserved start of a protocol marker. Output whose first line starts with it (after an optional byte order mark)
    /// is never text.
    /// </summary>
    public const string MarkerPrefix = "TRAYWISP-JSON/";

    /// <summary>The first line of version 1 JSON output, exactly. The rest of the output is one JSON document.</summary>
    public const string JsonVersion1Marker = MarkerPrefix + "1";

    /// <summary>
    /// Deepest nesting of objects and arrays in a JSON document, the top-level object included. The deepest valid document,
    /// a menu of <see cref="PluginOutputParser.MaxDepth"/> levels with a command, has 21.
    /// </summary>
    public const int MaxJsonDepth = 32;

    /// <summary>Longest label and tooltip of a JSON document, in UTF-16 code units after decoding.</summary>
    public const int MaxJsonTextLength = PluginOutputParser.MaxValueLength;

    /// <summary>Longest URL, executable and argument of a JSON document, in UTF-16 code units after decoding.</summary>
    public const int MaxJsonActionValueLength = PluginOutputParser.MaxValueLength;

    /// <summary>Longest font name of a JSON document, in UTF-16 code units after decoding.</summary>
    public const int MaxJsonFontNameLength = OutputLineParser.MaxFontNameLength;

    /// <summary>Longest number of a JSON document, in characters.</summary>
    public const int MaxJsonNumberLength = 32;

    /// <summary>
    /// The protocol that <paramref name="text"/> selects. Only its first physical line counts, after one optional leading
    /// byte order mark, and it must be the marker exactly: no white space before or after it, in exactly this case, ended by
    /// LF, CRLF or the end of the output.
    /// </summary>
    public static OutputProtocol Detect(ReadOnlySpan<char> text) => Detect(text, out _);

    /// <summary>Parses decoded plugin output with the protocol it selects.</summary>
    /// <param name="text">The plugin's complete decoded standard output. Standard error must not be included.</param>
    /// <param name="isTruncated">
    /// <see langword="true"/> if <paramref name="text"/> is only part of what the plugin wrote. It is then rejected
    /// (<see cref="OutputDiagnosticCode.OutputTruncated"/>), whatever it contains; see <see cref="PluginOutputParser.Parse"/>.
    /// </param>
    public static PluginOutputParseResult Parse(ReadOnlySpan<char> text, bool isTruncated = false)
    {
        OutputProtocol protocol = Detect(text, out ReadOnlySpan<char> document);

        // The text parser's own checks of truncation and length, in its order and with its messages, for every protocol.
        if (protocol == OutputProtocol.Text || isTruncated || text.Length > PluginOutputParser.MaxInputLength)
        {
            return PluginOutputParser.Parse(text, isTruncated).With(protocol);
        }

        if (protocol == OutputProtocol.Unsupported)
        {
            return JsonOutputParser.Fail(
                protocol,
                new OutputDiagnosticBag(),
                new OutputDiagnostic(
                    PluginDiagnosticSeverity.Error,
                    OutputDiagnosticCode.UnsupportedProtocolVersion,
                    $"The first line starts with the reserved protocol marker '{MarkerPrefix}', but it is not exactly '{JsonVersion1Marker}', the only supported version; the output was rejected and nothing is shown.")
                {
                    Line = 1,
                });
        }

        return JsonOutputParser.Parse(document);
    }

    // For Json1, document is everything after the marker line; otherwise empty.
    private static OutputProtocol Detect(ReadOnlySpan<char> text, out ReadOnlySpan<char> document)
    {
        document = [];
        if (text.StartsWith('\uFEFF'))
        {
            text = text[1..];
        }

        if (!text.StartsWith(MarkerPrefix, StringComparison.Ordinal))
        {
            return OutputProtocol.Text;
        }

        int end = text.IndexOf('\n');
        ReadOnlySpan<char> line = end < 0 ? text : text[..end];
        if (end >= 0 && line.EndsWith('\r'))
        {
            line = line[..^1];
        }

        if (!line.SequenceEqual(JsonVersion1Marker))
        {
            return OutputProtocol.Unsupported;
        }

        document = end < 0 ? [] : text[(end + 1)..];
        return OutputProtocol.Json1;
    }
}
