using TrayWisp.Core.Output;
using TrayWisp.Core.Plugins;
using Xunit;
using static TrayWisp.Core.Tests.Output.JsonTestHelpers;
using static TrayWisp.Core.Tests.Output.OutputTestHelpers;

namespace TrayWisp.Core.Tests.Output;

// Labels, tooltips and formatting: the text format's conversions and limits.
public sealed class JsonTextTests
{
    [Theory]
    [InlineData("Caf\u00E9")]
    [InlineData("\u65E5\u672C\u8A9E")]
    [InlineData("\u0645\u0631\u062D\u0628\u0627")]
    [InlineData("\uD83D\uDE80")]
    [InlineData("\uD83D\uDC68\u200D\uD83D\uDC69\u200D\uD83D\uDC67")]
    [InlineData("e\u0301")]
    [InlineData("a | b=\"c\" \\ --x")]
    [InlineData("  padded  ")]
    public void VisibleTextIsKeptLiterallyAndEscaped(string text)
    {
        string literal = text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
        string escaped = string.Concat(text.Select(c => $"\\u{(int)c:X4}"));
        Assert.Equal(text, Clean("{\"titles\":[{\"text\":\"" + literal + "\"}]}").Titles[0].Item.Text);
        Assert.Equal(text, Clean("{\"titles\":[{\"text\":\"" + escaped + "\"}]}").Titles[0].Item.Text);
        Assert.Equal(text.Trim(), Clean("{\"titles\":[{\"text\":\"" + literal + "\"}]}").Titles[0].Item.ToDisplayText());
    }

    // The JSON escapes are the only ones: what would be an escape or a parameter of the text format is literal.
    [Fact]
    public void NothingOfTheTextFormatIsInterpreted()
    {
        OutputTitle title = Clean("{\"titles\":[{\"text\":\"a\\\\| b | refresh=true href=https://example.com/\"}]}").Titles[0];
        Assert.Equal("a\\| b | refresh=true href=https://example.com/", title.Item.Text);
        Assert.Null(title.Item.Action);
        Assert.Equal("---", Assert.IsType<MenuItem>(Clean("{\"items\":[{\"type\":\"item\",\"text\":\"---\"}]}").Items[0]).Text);
    }

    [Theory]
    [InlineData("a\\u001Bb", "a\uFFFDb")]
    [InlineData("a\\nb", "a\uFFFDb")]
    [InlineData("a\\rb", "a\uFFFDb")]
    [InlineData("a\\u0000b", "a\uFFFDb")]
    [InlineData("a\\u0085b", "a\uFFFDb")]
    [InlineData("a\\u2028b", "a\uFFFDb")]
    [InlineData("a\u2029b", "a\uFFFDb")]
    [InlineData("a\\u202Eb", "ab")]
    [InlineData("a\u2066b", "ab")]
    public void UnsafeCharactersAreReplacedOrRemovedAndReported(string json, string expected)
    {
        PluginOutputParseResult result = Json("{\"titles\":[{\"text\":\"" + json + "\",\"format\":{\"tooltip\":\"" + json + "\"}}]}");
        Assert.Equal(OutputParseStatus.Complete, result.Status);
        Assert.Equal([OutputDiagnosticCode.UnsafeText, OutputDiagnosticCode.UnsafeText], Codes(result));
        Assert.All(result.Diagnostics, diagnostic => Assert.Equal((PluginDiagnosticSeverity.Warning, 2), (diagnostic.Severity, diagnostic.Line)));
        Assert.Equal(expected, result.Output.Titles[0].Item.Text);
        Assert.Equal(expected, result.Output.Titles[0].Item.Format.Tooltip);
    }

    [Fact]
    public void ATabIsASpaceAndAnEscapedControlIsNotALiteralOne()
    {
        Assert.Equal("a b", Clean("{\"titles\":[{\"text\":\"a\\tb\"}]}").Titles[0].Item.Text);
        Rejected("{\"titles\":[{\"text\":\"a\tb\"}]}", OutputDiagnosticCode.MalformedJson);
        Rejected("{\"titles\":[{\"text\":\"a\u001Bb\"}]}", OutputDiagnosticCode.MalformedJson);

        // DEL and C1 controls are literal characters for JSON, and unsafe ones for a label.
        Assert.Equal("a\uFFFDb", Json("{\"titles\":[{\"text\":\"a\u009Bb\"}]}").Output.Titles[0].Item.Text);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" \\t")]
    [InlineData("\\u200B\u200D")]
    [InlineData("\\u3164")]
    [InlineData("\\u2800\\uFE0F")]
    [InlineData("\\u202E\\u202C")]
    public void AnInvisibleLabelIsRejectedAndAnInvisibleTooltipIsAbsent(string json)
    {
        Rejected("{\"titles\":[{\"text\":\"" + json + "\"}]}", OutputDiagnosticCode.EmptyLabel);
        Rejected("{\"items\":[{\"type\":\"item\",\"text\":\"" + json + "\"}]}", OutputDiagnosticCode.EmptyLabel);
        PluginOutputParseResult result = Json(Title("\"format\":{\"tooltip\":\"" + json + "\"}"));
        Assert.Equal(OutputParseStatus.Complete, result.Status);
        Assert.Same(TextFormat.Default, result.Output.Titles[0].Item.Format);
    }

    [Theory]
    [InlineData("\\uD83D")]
    [InlineData("\\uDE80")]
    [InlineData("\\uDE80\\uD83D")]
    [InlineData("\\uD83Dx\\uDE80")]
    [InlineData("\\uD83D\\n")]
    [InlineData("\\uD83D\\\\uDE80")]
    [InlineData("\\uD83D\\uD83D\\uDE80")]
    [InlineData("\\uD83D\\uDE80\\uDE80")]
    [InlineData("\\ud83d\\ud83d")]
    [InlineData("\\uDBFF")]
    [InlineData("\\uDFFF")]
    public void EscapedUnpairedSurrogatesAreRejectedEverywhere(string json)
    {
        Rejected("{\"titles\":[{\"text\":\"a" + json + "\"}]}", OutputDiagnosticCode.InvalidUnicode);
        Rejected("{\"a" + json + "\":1}", OutputDiagnosticCode.InvalidUnicode);
        Rejected("{\"unknown\":[[\"" + json + "\"]]}", OutputDiagnosticCode.InvalidUnicode);
        Rejected(Title("\"action\":{\"type\":\"command\",\"executable\":\"a\",\"arguments\":[\"" + json + "\"]}"), OutputDiagnosticCode.InvalidUnicode);
        Rejected(Title("\"visual\":{\"badge\":\"" + json + "\"}"), OutputDiagnosticCode.InvalidUnicode);
    }

    [Theory]
    [InlineData("\\uD83D\\uDE80", "\uD83D\uDE80")]
    [InlineData("\\ud83d\\ude80", "\uD83D\uDE80")]
    [InlineData("\\\\uD83D", "\\uD83D")]
    [InlineData("\\\\\\uD83D\\uDE80", "\\\uD83D\uDE80")]
    [InlineData("\\uD800\\uDC00\\uDBFF\\uDFFF", "\U00010000\U0010FFFF")]
    public void PairedSurrogatesAndEscapedBackslashesAreKept(string json, string expected)
    {
        MenuItem item = Json("{\"titles\":[{\"text\":\"" + json + "\"}]}").Output.Titles[0].Item;
        Assert.Equal(expected, item.Text);
        Assert.Equal([expected], Assert.IsType<CommandAction>(CleanItem("\"action\":{\"type\":\"command\",\"executable\":\"a\",\"arguments\":[\"" + json + "\"]}").Action).Arguments);
    }

    [Fact]
    public void InvalidUtf16IsRejectedBeforeAnyConversion()
    {
        foreach (string unit in new[] { "\uD83D", "\uDE80", "\uDE80\uD83D" })
        {
            foreach (string document in new[] { "{\"titles\":[{\"text\":\"a" + unit + "\"}]}", "{}" + unit, unit + "{}", "{\"" + unit + "\":1}" })
            {
                Rejected(document, OutputDiagnosticCode.InvalidUnicode);
            }
        }

        // A noncharacter is not a surrogate.
        Assert.Equal("a\uFFFE", Json("{\"titles\":[{\"text\":\"a\uFFFE\"}]}").Output.Titles[0].Item.Text);
    }

    [Fact]
    public void FormattingIsTheTextFormatsOwn()
    {
        TextFormat format = CleanTitle("\"format\":{\"color\":{\"light\":\"#f80\",\"dark\":\"RebeccaPurple\"},\"font\":\"Cascadia Mono\",\"size\":12.5,\"length\":3,\"trim\":false,\"tooltip\":\"Tip \"}").Item.Format;
        Assert.Equal(new TextColor(new OutputColor(0xFF, 0x88, 0), new OutputColor(0x66, 0x33, 0x99)), format.Color);
        Assert.Equal(("Cascadia Mono", 12.5, 3, false, "Tip "), (format.Font, format.Size, format.Length, format.Trim, format.Tooltip));
        Assert.Equal(new TextColor(new OutputColor(0x86, 0xEF, 0xAC), new OutputColor(0x86, 0xEF, 0xAC)), CleanItem("\"format\":{\"color\":\"#86EFAC\"}").Format.Color);
        Assert.Equal(1e1, CleanItem("\"format\":{\"size\":1e1}").Format.Size);
        Assert.Same(TextFormat.Default, CleanItem(string.Empty).Format);
        Assert.Same(TextFormat.Default, CleanItem("\"format\":{}").Format);
        Assert.Same(TextFormat.Default, CleanItem("\"format\":{\"trim\":true}").Format);

        // Grapheme-safe truncation is the shared one.
        MenuItem item = Assert.IsType<MenuItem>(Clean("{\"items\":[{\"type\":\"item\",\"text\":\" \\uD83D\\uDC68\\u200D\\uD83D\\uDC69e\\u0301xy\",\"format\":{\"length\":2}}]}").Items[0]);
        Assert.Equal("\uD83D\uDC68\u200D\uD83D\uDC69e\u0301\u2026", item.ToDisplayText());
        Assert.True(CleanItem("\"checked\":true,\"disabled\":true").IsChecked);
        Assert.True(CleanItem("\"disabled\":true").IsDisabled);
        Assert.False(CleanTitle("\"showInDropdown\":false").ShowInDropdown);
        Assert.True(CleanTitle(string.Empty).ShowInDropdown);
    }

    [Theory]
    [InlineData("\"color\":\"\"")]
    [InlineData("\"color\":\"redd\"")]
    [InlineData("\"color\":\"red,blue\"")]
    [InlineData("\"color\":\"#12\"")]
    [InlineData("\"color\":\"#12345678\"")]
    [InlineData("\"color\":\" red\"")]
    [InlineData("\"color\":\"transparent\"")]
    [InlineData("\"color\":\"rgb(1,2,3)\"")]
    [InlineData("\"color\":{\"light\":\"red\",\"dark\":\"nope\"}")]
    [InlineData("\"font\":\"\"")]
    [InlineData("\"font\":\" \"")]
    [InlineData("\"font\":\"a\\u0007\"")]
    [InlineData("\"font\":\"a\\u200E\"")]
    [InlineData("\"size\":0")]
    [InlineData("\"size\":0.99")]
    [InlineData("\"size\":256.01")]
    [InlineData("\"size\":-1")]
    [InlineData("\"size\":1e999")]
    [InlineData("\"length\":0")]
    [InlineData("\"length\":1025")]
    [InlineData("\"length\":1.5")]
    [InlineData("\"length\":1.0")]
    [InlineData("\"length\":1e1")]
    [InlineData("\"length\":99999999999999999999")]
    [InlineData("\"length\":-1")]
    public void InvalidFormattingRejectsTheDocument(string format) => Rejected(Title("\"format\":{" + format + "}"), OutputDiagnosticCode.InvalidPropertyValue);

    [Fact]
    public void FontNamesAndNumbersAreLimited()
    {
        string longest = new('f', PluginOutputProtocol.MaxJsonFontNameLength);
        Assert.Equal(longest, CleanItem("\"format\":{\"font\":\"" + longest + "\"}").Format.Font);
        Rejected(Item("\"format\":{\"font\":\"" + longest + "f\"}"), OutputDiagnosticCode.InvalidPropertyValue);
        string digits = "1." + new string('0', PluginOutputProtocol.MaxJsonNumberLength - 2);
        Assert.Equal(1, CleanItem("\"format\":{\"size\":" + digits + "}").Format.Size);
        Rejected(Item("\"format\":{\"size\":" + digits + "0}"), OutputDiagnosticCode.InvalidPropertyValue);
        Rejected("{\"unknown\":" + new string('9', 100_000) + "}", OutputDiagnosticCode.InvalidPropertyValue);
    }

    [Fact]
    public void TextConversionDiagnosticsAreBounded()
    {
        string document = "{\"items\":[" + string.Join(",", Enumerable.Repeat("{\"type\":\"item\",\"text\":\"a\\u202Eb\"}", 1000)) + "]}";
        PluginOutputParseResult result = Json(document);
        Assert.Equal(OutputParseStatus.Complete, result.Status);
        Assert.Equal(1000, result.Output.Items.Length);
        Assert.Equal(PluginOutputParser.MaxDiagnostics - 1, result.Diagnostics.Length);
        Assert.True(result.DiagnosticsTruncated);
        Assert.Equal(OutputDiagnosticCode.DiagnosticLimitReached, result.Diagnostics[^1].Code);

        // A fatal error after them still fits.
        PluginOutputParseResult failed = Json(document[..^2] + ",{\"type\":\"x\"}]}");
        Assert.Equal(OutputParseStatus.Failed, failed.Status);
        Assert.Equal(PluginOutputParser.MaxDiagnostics, failed.Diagnostics.Length);
        Assert.Equal(OutputDiagnosticCode.InvalidPropertyValue, failed.Diagnostics[^2].Code);
    }
}
