using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using TrayWisp.Core.Plugins;
using TrayWisp.Core.Trust;

namespace TrayWisp.Core.Output;

/// <summary>
/// Parses the document of version 1 JSON output into the same model as the text format. Strict: the first problem rejects
/// the whole document, and nothing of it is exposed. The schema and the limits are specified in docs/json-output-protocol.md.
/// </summary>
/// <remarks>
/// Two passes over the document with <see cref="Utf8JsonReader"/>, neither of which builds a document model: the first
/// checks the syntax, the nesting and the escapes of everything; the second, over well-formed JSON, accepts exactly the
/// documented shape. Both are linear. The second recurses once per menu level, at most
/// <see cref="PluginOutputParser.MaxDepth"/> + 1 times. Nothing of the document is kept except the decoded strings and
/// numbers of the model. Messages never repeat anything from the document.
/// </remarks>
internal static class JsonOutputParser
{
    /// <summary>The document starts on the second line of the output, after the marker.</summary>
    private const int FirstLine = 2;

    // The longest property name (showInDropdown) and colour name, and more than any other fixed word.
    private const int MaxWordLength = 32;

    // A UTF-16 code unit takes at most six bytes in a JSON string (\uXXXX).
    private const int MaxBytesPerUnit = 6;

    private const string Rejected = " The output was rejected and nothing is shown.";

    [Flags]
    private enum Property
    {
        None = 0,
        Titles = 1 << 0,
        Items = 1 << 1,
        Type = 1 << 2,
        Text = 1 << 3,
        Format = 1 << 4,
        Disabled = 1 << 5,
        Checked = 1 << 6,
        ShowInDropdown = 1 << 7,
        Action = 1 << 8,
        Visual = 1 << 9,
        Children = 1 << 10,
        Color = 1 << 11,
        Font = 1 << 12,
        Size = 1 << 13,
        Length = 1 << 14,
        Trim = 1 << 15,
        Tooltip = 1 << 16,
        Light = 1 << 17,
        Dark = 1 << 18,
        Url = 1 << 19,
        Executable = 1 << 20,
        Arguments = 1 << 21,
        RefreshAfter = 1 << 22,
        Icon = 1 << 23,
        Progress = 1 << 24,
        Badge = 1 << 25,
        Sparkline = 1 << 26,

        Document = Titles | Items,
        Item = Text | Format | Disabled | Checked | Action,
        Title = Item | ShowInDropdown | Visual,
        Node = Item | Type | Children,
        Formats = Color | Font | Size | Length | Trim | Tooltip,
        Pair = Light | Dark,
        Actions = Type | Url | Executable | Arguments | RefreshAfter,
        VisualValue = Progress | Badge | Sparkline,
        Visuals = Icon | VisualValue,
    }

    /// <summary>Parses everything after the marker line.</summary>
    public static PluginOutputParseResult Parse(ReadOnlySpan<char> document)
    {
        var diagnostics = new OutputDiagnosticBag();
        if (!Utf16Text.IsWellFormed(document))
        {
            // Checked before the conversion, which would replace an unpaired surrogate. The engine's decoder never produces one.
            return Fail(OutputProtocol.Json1, diagnostics, new OutputDiagnostic(PluginDiagnosticSeverity.Error, OutputDiagnosticCode.InvalidUnicode, "The JSON document contains an unpaired UTF-16 surrogate." + Rejected));
        }

        // The only copy of the document: at most three bytes per code unit of the bounded input.
        byte[] bytes = new byte[Encoding.UTF8.GetByteCount(document)];
        Encoding.UTF8.GetBytes(document, bytes);
        var parser = new Parser(bytes, diagnostics);
        return parser.Parse() is { } output
            ? new PluginOutputParseResult(OutputParseStatus.Complete, output, diagnostics.ToImmutable(fatal: null, out bool truncated), truncated, OutputProtocol.Json1)
            : Fail(OutputProtocol.Json1, diagnostics, parser.Fatal!);
    }

    /// <summary>A failed result: no output, the diagnostics so far and the fatal one.</summary>
    internal static PluginOutputParseResult Fail(OutputProtocol protocol, OutputDiagnosticBag diagnostics, OutputDiagnostic fatal) =>
        new(OutputParseStatus.Failed, PluginOutput.Empty, diagnostics.ToImmutable(fatal, out bool truncated), truncated, protocol);

    /// <summary>
    /// Whether every escaped UTF-16 surrogate in the raw text of a (syntactically valid) JSON string is part of a pair of
    /// escapes. Anything else could only be decoded by replacing it.
    /// </summary>
    private static bool HasPairedEscapes(ReadOnlySpan<byte> raw)
    {
        bool high = false;
        for (int i = 0; i < raw.Length;)
        {
            int unit = -1;
            int length = 1;
            if (raw[i] == '\\')
            {
                length = 2;
                if (i + 1 < raw.Length && raw[i + 1] == 'u' && i + 6 <= raw.Length)
                {
                    length = 6;
                    unit = 0;
                    foreach (byte digit in raw.Slice(i + 2, 4))
                    {
                        // The syntax is checked: these are hexadecimal digits.
                        unit = (unit << 4) | (char.IsAsciiDigit((char)digit) ? digit - '0' : (digit | 0x20) - 'a' + 10);
                    }
                }
            }

            bool low = unit is >= 0xDC00 and <= 0xDFFF;
            if (low != high)
            {
                return false;
            }

            high = unit is >= 0xD800 and <= 0xDBFF;
            i += length;
        }

        return !high;
    }

    private readonly record struct Position(int Line, int Column);

    private ref struct Parser(byte[] bytes, OutputDiagnosticBag diagnostics)
    {
        private readonly byte[] _bytes = bytes;
        private Utf8JsonReader _reader = new(bytes, Options);
        private int _nodeCount;

        // Where _offset is. It only moves forward, except for the position of an error.
        private int _offset;
        private Position _position = new(FirstLine, 1);

        // One more than allowed, so that the first level that is too deep is seen rather than thrown.
        private static JsonReaderOptions Options => new() { MaxDepth = PluginOutputProtocol.MaxJsonDepth + 1, CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false, AllowMultipleValues = false };

        /// <summary>The problem that rejected the document.</summary>
        public OutputDiagnostic? Fatal { get; private set; }

        /// <summary>The output, or <see langword="null"/> when the document was rejected.</summary>
        public PluginOutput? Parse() => CheckSyntax() ? ReadDocument() : null;

        // Pass 1 ------------------------------------------------------------------------------------------------------------

        private bool CheckSyntax()
        {
            if (_bytes.AsSpan().IndexOfAnyExcept(" \t\r\n"u8) < 0)
            {
                return Fail(OutputDiagnosticCode.MalformedJson, "The protocol marker is not followed by a JSON document.", new Position(1, 1));
            }

            var reader = new Utf8JsonReader(_bytes, Options);
            try
            {
                while (reader.Read())
                {
                    switch (reader.TokenType)
                    {
                        case JsonTokenType.StartObject or JsonTokenType.StartArray when reader.CurrentDepth >= PluginOutputProtocol.MaxJsonDepth:
                            return Fail(OutputDiagnosticCode.JsonDepthExceeded, $"The JSON document is nested deeper than {PluginOutputProtocol.MaxJsonDepth} levels.", Locate(reader.TokenStartIndex));
                        case JsonTokenType.PropertyName or JsonTokenType.String when reader.ValueIsEscaped && !HasPairedEscapes(reader.ValueSpan):
                            return Fail(OutputDiagnosticCode.InvalidUnicode, "A JSON string contains an escaped unpaired UTF-16 surrogate.", Locate(reader.TokenStartIndex));
                        case JsonTokenType.Number when reader.ValueSpan.Length > PluginOutputProtocol.MaxJsonNumberLength:
                            return Fail(OutputDiagnosticCode.InvalidPropertyValue, $"A number is longer than {PluginOutputProtocol.MaxJsonNumberLength} characters.", Locate(reader.TokenStartIndex));
                    }
                }

                return true;
            }
            catch (JsonException exception)
            {
                // Its message can contain characters of the document, so it is not used.
                return Fail(
                    OutputDiagnosticCode.MalformedJson,
                    "The output is marked as JSON but is not one well-formed JSON document (no comments, trailing commas or text after it are allowed).",
                    Locate(Offset(exception.LineNumber ?? 0, exception.BytePositionInLine ?? 0)));
            }
        }

        private readonly long Offset(long line, long position)
        {
            int start = 0;
            for (; line > 0; line--)
            {
                int end = _bytes.AsSpan(start).IndexOf((byte)'\n');
                if (end < 0)
                {
                    break;
                }

                start += end + 1;
            }

            return Math.Min(start + Math.Max(0, position), _bytes.Length);
        }

        // Pass 2: the JSON is well-formed, so the reader throws nothing and every string can be decoded --------------------------

        private PluginOutput? ReadDocument()
        {
            _reader.Read();
            if (_reader.TokenType != JsonTokenType.StartObject)
            {
                Fail(OutputDiagnosticCode.InvalidJsonStructure, "The JSON document must be one object.", Here());
                return null;
            }

            var titles = ImmutableArray.CreateBuilder<OutputTitle>();
            var items = ImmutableArray.CreateBuilder<MenuNode>();
            Property seen = Property.None;
            while (NextProperty(Property.Document, "the document", ref seen, out Property property))
            {
                _ = property == Property.Titles ? ReadTitles(titles) : ReadNodes("items", depth: 0, items);
            }

            return Fatal is null ? new PluginOutput(titles.ToImmutable(), items.ToImmutable()) : null;
        }

        private bool ReadTitles(ImmutableArray<OutputTitle>.Builder titles)
        {
            if (!IsType(JsonTokenType.StartArray, "titles", "an array"))
            {
                return false;
            }

            while (_reader.Read() && _reader.TokenType != JsonTokenType.EndArray)
            {
                if (titles.Count == PluginOutputParser.MaxTitles)
                {
                    return Fail(OutputDiagnosticCode.TooManyTitles, $"The output has more than {PluginOutputParser.MaxTitles} titles.", Here());
                }

                if (ReadTitle() is not { } title)
                {
                    return false;
                }

                titles.Add(title);
            }

            return true;
        }

        private OutputTitle? ReadTitle()
        {
            Position start = Here();
            if (!IsType(JsonTokenType.StartObject, "a title", "an object"))
            {
                return null;
            }

            var fields = new Fields();
            Property seen = Property.None;
            while (NextProperty(Property.Title, "a title", ref seen, out Property property))
            {
                _ = property switch
                {
                    Property.ShowInDropdown => ReadBoolean("showInDropdown", out fields.ShowInDropdown),
                    Property.Visual => ReadVisual(out fields.Visual),
                    _ => ReadItemProperty(property, ref fields),
                };
            }

            return IsComplete(seen, Property.Text, "text", "a title", start) && IsActivatable(fields, children: 0, start)
                ? new OutputTitle(new MenuItem(start.Line, fields.Text!, fields.Format, fields.Action, fields.IsDisabled, fields.IsChecked, []), fields.ShowInDropdown, fields.Visual)
                : null;
        }

        private bool ReadNodes(string name, int depth, ImmutableArray<MenuNode>.Builder nodes)
        {
            if (!IsType(JsonTokenType.StartArray, name, "an array"))
            {
                return false;
            }

            while (_reader.Read() && _reader.TokenType != JsonTokenType.EndArray)
            {
                if (depth > PluginOutputParser.MaxDepth)
                {
                    return Fail(OutputDiagnosticCode.MenuDepthExceeded, $"A menu entry is nested deeper than {PluginOutputParser.MaxDepth} submenu levels.", Here());
                }

                if (++_nodeCount > PluginOutputParser.MaxMenuNodes)
                {
                    return Fail(OutputDiagnosticCode.TooManyMenuNodes, $"The menu has more than {PluginOutputParser.MaxMenuNodes} items and separators.", Here());
                }

                if (ReadNode(depth) is not { } node)
                {
                    return false;
                }

                nodes.Add(node);
            }

            return true;
        }

        private MenuNode? ReadNode(int depth)
        {
            Position start = Here();
            if (!IsType(JsonTokenType.StartObject, "a menu entry", "an object"))
            {
                return null;
            }

            var fields = new Fields();
            var children = ImmutableArray.CreateBuilder<MenuNode>();
            bool isSeparator = false;
            Property seen = Property.None;
            while (NextProperty(Property.Node, "a menu entry", ref seen, out Property property))
            {
                _ = property switch
                {
                    Property.Type => ReadNodeType(out isSeparator),
                    Property.Children => ReadNodes("children", depth + 1, children),
                    _ => ReadItemProperty(property, ref fields),
                };
            }

            if (!IsComplete(seen, Property.Type, "type", "a menu entry", start))
            {
                return null;
            }

            if (isSeparator)
            {
                if (seen != Property.Type)
                {
                    Fail(OutputDiagnosticCode.UnknownProperty, "A separator has no property other than 'type'.", start);
                    return null;
                }

                return new MenuSeparator(start.Line);
            }

            return IsComplete(seen, Property.Text, "text", "a menu item", start) && IsActivatable(fields, children.Count, start)
                ? new MenuItem(start.Line, fields.Text!, fields.Format, fields.Action, fields.IsDisabled, fields.IsChecked, children.ToImmutable())
                : null;
        }

        private bool ReadNodeType(out bool isSeparator)
        {
            isSeparator = false;
            if (!ReadWord("type", out string type))
            {
                return false;
            }

            isSeparator = type == "separator";
            return isSeparator || type == "item" || Fail(OutputDiagnosticCode.InvalidPropertyValue, "The 'type' of a menu entry must be 'item' or 'separator'.", Here());
        }

        private bool ReadItemProperty(Property property, ref Fields fields) => property switch
        {
            Property.Text => ReadLabel(out fields.Text),
            Property.Format => ReadFormat(out fields.Format),
            Property.Disabled => ReadBoolean("disabled", out fields.IsDisabled),
            Property.Checked => ReadBoolean("checked", out fields.IsChecked),
            _ => ReadAction(out fields.Action),
        };

        // The combinations the model does not allow. Unlike in the text format, nothing is removed to make them valid.
        private bool IsActivatable(Fields fields, int children, Position start)
        {
            if (fields.Action is null)
            {
                return true;
            }

            return fields.IsDisabled ? Fail(OutputDiagnosticCode.InvalidStructuredAction, "A disabled item cannot have an action.", start)
                : children == 0 || Fail(OutputDiagnosticCode.InvalidStructuredAction, "An item with children cannot have an action.", start);
        }

        // Texts ----------------------------------------------------------------------------------------------------------------

        private bool ReadLabel(out string? text)
        {
            text = null;
            if (!ReadDisplayText("text", out string display))
            {
                return false;
            }

            if (OutputText.IsInvisible(display))
            {
                return Fail(OutputDiagnosticCode.EmptyLabel, "A label ('text') is empty or shows nothing.", Here());
            }

            text = display;
            return true;
        }

        // The text format's conversion, without its escapes: those of JSON are decoded already.
        private bool ReadDisplayText(string name, out string display)
        {
            if (!ReadString(name, PluginOutputProtocol.MaxJsonTextLength, out display))
            {
                return false;
            }

            display = OutputText.ToDisplayText(display, unescapePipes: false, out int firstUnsafe);
            if (firstUnsafe >= 0)
            {
                Position position = Here();
                diagnostics.Add(
                    PluginDiagnosticSeverity.Warning,
                    OutputDiagnosticCode.UnsafeText,
                    $"The value of '{name}' contains control characters, line separators or directional formatting characters; they were replaced with U+FFFD or removed.",
                    position.Line,
                    position.Column);
            }

            return true;
        }

        // Formatting -----------------------------------------------------------------------------------------------------------

        private bool ReadFormat(out TextFormat format)
        {
            format = TextFormat.Default;
            if (!IsType(JsonTokenType.StartObject, "format", "an object"))
            {
                return false;
            }

            TextColor? color = null;
            string? font = null;
            double? size = null;
            int? length = null;
            bool trim = true;
            string? tooltip = null;
            Property seen = Property.None;
            while (NextProperty(Property.Formats, "'format'", ref seen, out Property property))
            {
                _ = property switch
                {
                    Property.Color => ReadTextColor(out color),
                    Property.Font => ReadFont(out font),
                    Property.Size => ReadSize(out size),
                    Property.Length => ReadLength(out length),
                    Property.Trim => ReadBoolean("trim", out trim),
                    _ => ReadTooltip(out tooltip),
                };
            }

            if (Fatal is not null)
            {
                return false;
            }

            if (color is not null || font is not null || size is not null || length is not null || tooltip is not null || !trim)
            {
                format = new TextFormat { Color = color, Font = font, Size = size, Length = length, Trim = trim, Tooltip = tooltip };
            }

            return true;
        }

        // A colour for both appearances, or an object with one for each.
        private bool ReadTextColor(out TextColor? color)
        {
            color = null;
            if (_reader.TokenType == JsonTokenType.String)
            {
                if (!ReadColor("color", out OutputColor both))
                {
                    return false;
                }

                color = new TextColor(both, both);
                return true;
            }

            Position start = Here();
            if (!IsType(JsonTokenType.StartObject, "color", "a string or an object"))
            {
                return false;
            }

            OutputColor light = default;
            OutputColor dark = default;
            Property seen = Property.None;
            while (NextProperty(Property.Pair, "'color'", ref seen, out Property property))
            {
                _ = property == Property.Light ? ReadColor("light", out light) : ReadColor("dark", out dark);
            }

            if (!IsComplete(seen, Property.Light, "light", "'color'", start) || !IsComplete(seen, Property.Dark, "dark", "'color'", start))
            {
                return false;
            }

            color = new TextColor(light, dark);
            return true;
        }

        private bool ReadColor(string name, out OutputColor color)
        {
            color = default;
            return ReadWord(name, out string text)
                && (OutputColor.TryParse(text, out color) || Fail(OutputDiagnosticCode.InvalidPropertyValue, $"'{name}' must be a CSS colour name, #RGB or #RRGGBB.", Here()));
        }

        private bool ReadFont(out string? font)
        {
            font = null;
            if (!ReadString("font", PluginOutputProtocol.MaxJsonFontNameLength, out string text))
            {
                return false;
            }

            if (!OutputLineParser.IsValidFontName(text))
            {
                return Fail(OutputDiagnosticCode.InvalidPropertyValue, "'font' must be a non-empty font name without control or bidirectional characters.", Here());
            }

            font = text;
            return true;
        }

        private bool ReadSize(out double? size)
        {
            size = null;
            if (!ReadNumber("size", PluginOutputParser.MinFontSize, PluginOutputParser.MaxFontSize, OutputDiagnosticCode.InvalidPropertyValue, out double value))
            {
                return false;
            }

            size = value;
            return true;
        }

        private bool ReadLength(out int? length)
        {
            length = null;
            if (!IsType(JsonTokenType.Number, "length", "a number"))
            {
                return false;
            }

            if (!_reader.TryGetInt32(out int value) || value is < 1 or > PluginOutputParser.MaxDisplayLength)
            {
                return Fail(OutputDiagnosticCode.InvalidPropertyValue, $"'length' must be a whole number from 1 to {PluginOutputParser.MaxDisplayLength}, without a fraction or an exponent.", Here());
            }

            length = value;
            return true;
        }

        private bool ReadTooltip(out string? tooltip)
        {
            tooltip = null;
            if (!ReadDisplayText("tooltip", out string text))
            {
                return false;
            }

            tooltip = OutputText.IsInvisible(text) ? null : text;
            return true;
        }

        // Visuals --------------------------------------------------------------------------------------------------------------

        private bool ReadVisual(out OutputVisual? visual)
        {
            visual = null;
            Position start = Here();
            if (!IsType(JsonTokenType.StartObject, "visual", "an object"))
            {
                return false;
            }

            OutputIcon? icon = null;
            double? progress = null;
            string? badge = null;
            ImmutableArray<double> sparkline = [];
            Property seen = Property.None;
            while (NextProperty(Property.Visuals, "'visual'", ref seen, out Property property))
            {
                _ = property switch
                {
                    Property.Icon => ReadIcon(out icon),
                    Property.Progress => ReadProgress(out progress),
                    Property.Badge => ReadBadge(out badge),
                    _ => ReadSparkline(out sparkline),
                };
            }

            if (Fatal is not null)
            {
                return false;
            }

            if (seen == Property.None)
            {
                return Fail(OutputDiagnosticCode.InvalidVisual, "'visual' must have an icon, a progress, a badge or a sparkline.", start);
            }

            if (System.Numerics.BitOperations.PopCount((uint)(seen & Property.VisualValue)) > 1)
            {
                return Fail(OutputDiagnosticCode.InvalidVisual, "'visual' can have only one of 'progress', 'badge' and 'sparkline'.", start);
            }

            visual = new OutputVisual(icon, progress, badge, sparkline);
            return true;
        }

        private bool ReadIcon(out OutputIcon? icon)
        {
            icon = null;
            if (!ReadWord("icon", out string name))
            {
                return false;
            }

            if (!OutputIcons.TryParse(name, out OutputIcon known))
            {
                return Fail(OutputDiagnosticCode.UnsupportedIcon, "'icon' must be the name of a built-in icon (see docs/json-output-protocol.md).", Here());
            }

            icon = known;
            return true;
        }

        private bool ReadProgress(out double? progress)
        {
            progress = null;
            if (!ReadNumber("progress", (int)OutputVisual.MinValue, (int)OutputVisual.MaxValue, OutputDiagnosticCode.InvalidVisual, out double value))
            {
                return false;
            }

            progress = value;
            return true;
        }

        private bool ReadBadge(out string? badge)
        {
            badge = null;
            if (!IsType(JsonTokenType.String, "badge", "a string"))
            {
                return false;
            }

            string text = _reader.ValueSpan.Length > OutputVisual.MaxBadgeLength * MaxBytesPerUnit ? string.Empty : _reader.GetString()!;
            if (!OutputVisual.IsValidBadge(text))
            {
                return Fail(OutputDiagnosticCode.InvalidVisual, $"'badge' must be a visible text of at most {OutputVisual.MaxBadgeLength} characters without control or bidirectional characters.", Here());
            }

            badge = text;
            return true;
        }

        private bool ReadSparkline(out ImmutableArray<double> sparkline)
        {
            sparkline = [];
            Position start = Here();
            if (!IsType(JsonTokenType.StartArray, "sparkline", "an array"))
            {
                return false;
            }

            var samples = ImmutableArray.CreateBuilder<double>();
            while (_reader.Read() && _reader.TokenType != JsonTokenType.EndArray)
            {
                if (samples.Count == OutputVisual.MaxSparklineSamples)
                {
                    return Fail(OutputDiagnosticCode.InvalidVisual, $"'sparkline' has more than {OutputVisual.MaxSparklineSamples} values.", Here());
                }

                if (!ReadNumber("sparkline", (int)OutputVisual.MinValue, (int)OutputVisual.MaxValue, OutputDiagnosticCode.InvalidVisual, out double value))
                {
                    return false;
                }

                samples.Add(value);
            }

            if (samples.Count < OutputVisual.MinSparklineSamples)
            {
                return Fail(OutputDiagnosticCode.InvalidVisual, $"'sparkline' has fewer than {OutputVisual.MinSparklineSamples} values.", start);
            }

            // The exact size: the array is kept.
            sparkline = samples.ToImmutable();
            return true;
        }

        // Actions: the text format's types and rules -------------------------------------------------------------------------------

        private bool ReadAction(out OutputAction? action)
        {
            action = null;
            Position start = Here();
            if (!IsType(JsonTokenType.StartObject, "action", "an object"))
            {
                return false;
            }

            string type = string.Empty;
            Uri? url = null;
            string? executable = null;
            ImmutableArray<string> arguments = [];
            bool refreshAfter = false;
            Property seen = Property.None;
            while (NextProperty(Property.Actions, "'action'", ref seen, out Property property))
            {
                _ = property switch
                {
                    Property.Type => ReadWord("type", out type),
                    Property.Url => ReadUrl(out url),
                    Property.Executable => ReadExecutable(out executable),
                    Property.Arguments => ReadArguments(out arguments),
                    _ => ReadBoolean("refreshAfter", out refreshAfter),
                };
            }

            if (!IsComplete(seen, Property.Type, "type", "'action'", start))
            {
                return false;
            }

            // Exactly the properties of the one type: a property of another one could mean a second target.
            Property allowed;
            switch (type)
            {
                case "refresh":
                    allowed = Property.Type;
                    break;
                case "url":
                    allowed = Property.Type | Property.Url | Property.RefreshAfter;
                    if (!IsComplete(seen, Property.Url, "url", "a 'url' action", start))
                    {
                        return false;
                    }

                    break;
                case "command":
                    allowed = Property.Type | Property.Executable | Property.Arguments | Property.RefreshAfter;
                    if (!IsComplete(seen, Property.Executable, "executable", "a 'command' action", start))
                    {
                        return false;
                    }

                    break;
                default:
                    return Fail(OutputDiagnosticCode.InvalidStructuredAction, "The 'type' of an action must be 'refresh', 'url' or 'command'.", start);
            }

            if ((seen & ~allowed) != Property.None)
            {
                return Fail(OutputDiagnosticCode.InvalidStructuredAction, $"The action has a property that does not belong to its type, '{type}'.", start);
            }

            action = type switch
            {
                "refresh" => RefreshAction.Instance,
                "url" => new UrlAction(url!, refreshAfter),
                _ => new CommandAction(executable!, arguments, runInTerminal: null, refreshAfter),
            };
            return true;
        }

        private bool ReadUrl(out Uri? url)
        {
            url = null;
            return ReadString("url", PluginOutputProtocol.MaxJsonActionValueLength, out string text)
                && (OutputLineParser.TryCreateUrl(text, out url)
                    || Fail(OutputDiagnosticCode.InvalidUrl, "'url' must be a well-formed absolute http:// or https:// URL with a host and without user information, using only characters allowed in URLs (others must be percent-encoded).", Here()));
        }

        private bool ReadExecutable(out string? executable)
        {
            executable = null;
            if (!ReadString("executable", PluginOutputProtocol.MaxJsonActionValueLength, out string text))
            {
                return false;
            }

            if (!OutputLineParser.IsValidExecutable(text))
            {
                return Fail(OutputDiagnosticCode.InvalidCommand, "'executable' must name an executable: not empty, without surrounding white space, control characters or bidirectional controls.", Here());
            }

            executable = text;
            return true;
        }

        private bool ReadArguments(out ImmutableArray<string> arguments)
        {
            arguments = [];
            if (!IsType(JsonTokenType.StartArray, "arguments", "an array"))
            {
                return false;
            }

            var values = ImmutableArray.CreateBuilder<string>();
            while (_reader.Read() && _reader.TokenType != JsonTokenType.EndArray)
            {
                if (values.Count == PluginOutputParser.MaxCommandArguments)
                {
                    return Fail(OutputDiagnosticCode.InvalidCommandArguments, $"'arguments' has more than {PluginOutputParser.MaxCommandArguments} values.", Here());
                }

                if (!ReadString("arguments", PluginOutputProtocol.MaxJsonActionValueLength, out string value))
                {
                    return false;
                }

                if (!OutputText.IsSafeValue(value))
                {
                    return Fail(OutputDiagnosticCode.InvalidCommandArguments, "An argument contains control characters, line separators or bidirectional controls.", Here());
                }

                values.Add(value);
            }

            arguments = values.ToImmutable();
            return true;
        }

        // Tokens ---------------------------------------------------------------------------------------------------------------

        // Moves to the value of the object's next property. False at the object's end, and when the document is rejected.
        private bool NextProperty(Property allowed, string where, ref Property seen, out Property property)
        {
            property = Property.None;
            if (Fatal is not null || !_reader.Read() || _reader.TokenType == JsonTokenType.EndObject)
            {
                return false;
            }

            property = Name();
            if ((property & allowed) == Property.None)
            {
                return Fail(OutputDiagnosticCode.UnknownProperty, $"A property is not allowed in {where} (names are case-sensitive).", Here());
            }

            if ((seen & property) != Property.None)
            {
                return Fail(OutputDiagnosticCode.DuplicateProperty, $"A property occurs more than once in {where}.", Here());
            }

            seen |= property;
            return _reader.Read();
        }

        // The decoded name, so that an escaped spelling is the same property.
        private readonly Property Name() => _reader.ValueSpan.Length > MaxWordLength * MaxBytesPerUnit ? Property.None : _reader.GetString() switch
        {
            "titles" => Property.Titles,
            "items" => Property.Items,
            "type" => Property.Type,
            "text" => Property.Text,
            "format" => Property.Format,
            "disabled" => Property.Disabled,
            "checked" => Property.Checked,
            "showInDropdown" => Property.ShowInDropdown,
            "action" => Property.Action,
            "visual" => Property.Visual,
            "children" => Property.Children,
            "color" => Property.Color,
            "font" => Property.Font,
            "size" => Property.Size,
            "length" => Property.Length,
            "trim" => Property.Trim,
            "tooltip" => Property.Tooltip,
            "light" => Property.Light,
            "dark" => Property.Dark,
            "url" => Property.Url,
            "executable" => Property.Executable,
            "arguments" => Property.Arguments,
            "refreshAfter" => Property.RefreshAfter,
            "icon" => Property.Icon,
            "progress" => Property.Progress,
            "badge" => Property.Badge,
            "sparkline" => Property.Sparkline,
            _ => Property.None,
        };

        private bool IsType(JsonTokenType expected, string name, string description) =>
            _reader.TokenType == expected || Fail(OutputDiagnosticCode.InvalidPropertyType, $"{(name.StartsWith("a ", StringComparison.Ordinal) ? "A" + name[1..] : $"'{name}'")} must be {description} (null is not accepted).", Here());

        private bool IsComplete(Property seen, Property required, string name, string where, Position start) =>
            Fatal is null && ((seen & required) != Property.None || Fail(OutputDiagnosticCode.MissingProperty, $"The required property '{name}' is missing in {where}.", start));

        private bool ReadBoolean(string name, out bool value)
        {
            value = _reader.TokenType == JsonTokenType.True;
            return value || IsType(JsonTokenType.False, name, "true or false");
        }

        // A number in an exact range: see JsonNumber.
        private bool ReadNumber(string name, int min, int max, OutputDiagnosticCode code, out double value)
        {
            value = 0;
            if (!IsType(JsonTokenType.Number, name, name == "sparkline" ? "an array of numbers" : "a number"))
            {
                return false;
            }

            // The buffer is one array, so the token is one span.
            return JsonNumber.TryRead(_reader.ValueSpan, min, max, out value)
                || Fail(code, $"A number in '{name}' is outside of {min} to {max}.", Here());
        }

        private bool ReadString(string name, int maxLength, out string value)
        {
            value = string.Empty;
            if (!IsType(JsonTokenType.String, name, name == "arguments" ? "an array of strings" : "a string"))
            {
                return false;
            }

            // Decided from the raw length where possible, so that a string that is far too long is not even decoded.
            if (_reader.ValueSpan.Length <= (long)maxLength * MaxBytesPerUnit)
            {
                value = _reader.GetString()!;
                if (value.Length <= maxLength)
                {
                    return true;
                }

                value = string.Empty;
            }

            return Fail(OutputDiagnosticCode.InvalidPropertyValue, $"A string in '{name}' is longer than {maxLength} characters.", Here());
        }

        // One of a few fixed words; anything longer is none of them.
        private bool ReadWord(string name, out string word)
        {
            word = string.Empty;
            if (!IsType(JsonTokenType.String, name, "a string"))
            {
                return false;
            }

            if (_reader.ValueSpan.Length <= MaxWordLength * MaxBytesPerUnit)
            {
                word = _reader.GetString()!;
            }

            return true;
        }

        // Positions are lines and columns of the whole output, as for the text format: the marker is line 1.
        private Position Here() => Locate(_reader.TokenStartIndex);

        private Position Locate(long offset)
        {
            if (offset < _offset)
            {
                _offset = 0;
                _position = new Position(FirstLine, 1);
            }

            (int line, int column) = _position;
            for (; _offset < offset; _offset++)
            {
                byte value = _bytes[_offset];
                if (value == '\n')
                {
                    line++;
                    column = 1;
                }
                else if ((value & 0xC0) != 0x80)
                {
                    // Four bytes are a surrogate pair: two code units.
                    column += value >= 0xF0 ? 2 : 1;
                }
            }

            _position = new Position(line, column);
            return _position;
        }

        private bool Fail(OutputDiagnosticCode code, string message, Position position)
        {
            Fatal ??= new OutputDiagnostic(PluginDiagnosticSeverity.Error, code, message + Rejected) { Line = position.Line, Column = position.Column };
            return false;
        }
    }

    // What a title and a menu item have in common, and a title's own.
    private struct Fields()
    {
        public string? Text = null;
        public TextFormat Format = TextFormat.Default;
        public OutputAction? Action = null;
        public bool IsDisabled = false;
        public bool IsChecked = false;
        public bool ShowInDropdown = true;
        public OutputVisual? Visual = null;
    }
}
