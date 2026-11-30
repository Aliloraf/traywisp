using System.Collections.Immutable;
using TrayWisp.Core.Output;
using TrayWisp.Core.Plugins;
using Xunit;
using static TrayWisp.Core.Tests.Output.JsonTestHelpers;
using static TrayWisp.Core.Tests.Output.OutputTestHelpers;

namespace TrayWisp.Core.Tests.Output;

// How the first line selects the protocol: explicitly, exactly, and without any way back to text once it is marked.
public sealed class JsonFramingTests
{
    private const string Document = "{\"titles\":[{\"text\":\"Hello\"}]}";

    [Theory]
    [InlineData("TRAYWISP-JSON/1\n" + Document)]
    [InlineData("TRAYWISP-JSON/1\r\n" + Document)]
    [InlineData("\uFEFFTRAYWISP-JSON/1\n" + Document)]
    [InlineData("\uFEFFTRAYWISP-JSON/1\r\n" + Document + "\r\n")]
    [InlineData("TRAYWISP-JSON/1\n\n \t\r\n" + Document + " \t\r\n\n")]
    public void AMarkedDocumentIsParsedAsJson(string text)
    {
        PluginOutputParseResult result = Dispatch(text);
        Assert.Equal(OutputParseStatus.Complete, result.Status);
        Assert.Empty(result.Diagnostics);
        Assert.Equal(OutputProtocol.Json1, result.Protocol);
        Assert.Equal("Hello", Assert.Single(result.Output.Titles).Item.Text);
        Assert.Equal(OutputProtocol.Json1, PluginOutputProtocol.Detect(text));
    }

    public static TheoryData<string> Unmarked { get; } = new(
        "",
        "Title",
        "Title\n---\nItem | refresh=true\n",
        "{\"titles\":[{\"text\":\"Hello\"}]}",
        "{",
        " {\"a\":1}\nSecond",
        "[1]",
        "\uFEFFTitle",
        "\uFEFF{\"a\": 1}",
        "traywisp-json/1\n{}",
        "TrayWisp-JSON/1\n{}",
        " TRAYWISP-JSON/1\n{}",
        "\nTRAYWISP-JSON/1\n{}",
        "\tTRAYWISP-JSON/1\n{}",
        "\uFEFF\uFEFFTRAYWISP-JSON/1\n{}",
        "\u200BTRAYWISP-JSON/1\n{}",
        "TRAYWISP-JSON\n{}",
        "TRAYWISP-JSON 1\n{}",
        "TRAYWISP_JSON/1\n{}",
        "TRAYWISP-JSONX/1",
        "log line\nTRAYWISP-JSON/1\n{\"titles\":[{\"text\":\"Hello\"}]}",
        "---\nTRAYWISP-JSON/1",
        "Title\n---\nItem TRAYWISP-JSON/1",
        "A\n~~~\nB");

    // Output without the marker at its very start is text, exactly as the text parser has always parsed it.
    [Theory]
    [MemberData(nameof(Unmarked))]
    public void UnmarkedOutputIsParsedExactlyAsBefore(string text)
    {
        PluginOutputParseResult result = Dispatch(text);
        Assert.Equal(OutputProtocol.Text, result.Protocol);
        Assert.Equal(RenderAll(Parse(text)), RenderAll(result));
        Assert.All(result.Output.Titles, title => Assert.Null(title.Visual));
        Assert.Equal(RenderAll(Parse(text, isTruncated: true)), RenderAll(Dispatch(text, isTruncated: true)));
    }

    [Fact]
    public void JsonLookingTextKeepsItsWarningAndItsMeaning()
    {
        PluginOutputParseResult result = Dispatch("{\"text\": \"Title\"}\n---\nItem | refresh=true\n");
        Assert.Equal(OutputParseStatus.Complete, result.Status);
        Assert.Equal([OutputDiagnosticCode.JsonNotSupported], Codes(result));
        Assert.Equal(417, (int)OutputDiagnosticCode.JsonNotSupported);
        Assert.Equal("{\"text\": \"Title\"}", Assert.Single(result.Output.Titles).Item.Text);
        Assert.IsType<RefreshAction>(Assert.IsType<MenuItem>(Assert.Single(result.Output.Items)).Action);
    }

    [Theory]
    [InlineData("TRAYWISP-JSON/")]
    [InlineData("TRAYWISP-JSON/\n{}")]
    [InlineData("TRAYWISP-JSON/0\n{}")]
    [InlineData("TRAYWISP-JSON/2\n{}")]
    [InlineData("TRAYWISP-JSON/2\r\n{}")]
    [InlineData("\uFEFFTRAYWISP-JSON/2\n{}")]
    [InlineData("TRAYWISP-JSON/10\n{}")]
    [InlineData("TRAYWISP-JSON/01\n{}")]
    [InlineData("TRAYWISP-JSON/1.0\n{}")]
    [InlineData("TRAYWISP-JSON/-1\n{}")]
    [InlineData("TRAYWISP-JSON/v1\n{}")]
    [InlineData("TRAYWISP-JSON/1 \n{}")]
    [InlineData("TRAYWISP-JSON/1\t\n{}")]
    [InlineData("TRAYWISP-JSON/1 {}")]
    [InlineData("TRAYWISP-JSON/1{}")]
    [InlineData("TRAYWISP-JSON/1\r{}")]
    [InlineData("TRAYWISP-JSON/1\r\r\n{}")]
    [InlineData("TRAYWISP-JSON/1\r")]
    [InlineData("TRAYWISP-JSON/1\u2028{}")]
    [InlineData("TRAYWISP-JSON/1\0\n{}")]
    [InlineData("TRAYWISP-JSON/\u0661\n{}")]
    [InlineData("TRAYWISP-JSON/1 | color=red\n---\nItem | refresh=true")]
    [InlineData("TRAYWISP-JSON/99999999999999999999\n---\nItem | refresh=true")]
    public void AReservedMarkerOfAnotherFormIsRejectedAndNeverText(string text)
    {
        PluginOutputParseResult result = Dispatch(text);
        Assert.Equal(OutputProtocol.Unsupported, result.Protocol);
        AssertFailed(result, OutputDiagnosticCode.UnsupportedProtocolVersion, line: 1);
        Assert.Single(result.Diagnostics);
        Assert.Equal(OutputProtocol.Unsupported, PluginOutputProtocol.Detect(text));
    }

    [Theory]
    [InlineData("")]
    [InlineData("\n")]
    [InlineData("\r\n")]
    [InlineData("\n \t\r\n")]
    public void AMarkerWithoutADocumentIsRejected(string rest)
    {
        PluginOutputParseResult result = Dispatch("TRAYWISP-JSON/1" + rest);
        Assert.Equal(OutputProtocol.Json1, result.Protocol);
        AssertFailed(result, OutputDiagnosticCode.MalformedJson, line: 1);
    }

    [Theory]
    [InlineData("{} {}")]
    [InlineData("{}{}")]
    [InlineData("{}\n{}\n")]
    [InlineData("{},")]
    [InlineData("{} x")]
    [InlineData("{}\n---\nItem | refresh=true")]
    [InlineData("{}\nTRAYWISP-JSON/1\n{}")]
    [InlineData("{}\n~~~\n{}")]
    [InlineData("{}\0")]
    [InlineData("{}\u00A0")]
    [InlineData("\uFEFF{}")]
    [InlineData("log line\n{}")]
    [InlineData("Title\n---\nItem | refresh=true")]
    [InlineData("---")]
    [InlineData("~~~")]
    [InlineData("{\"titles\":[{\"text\":\"Title\"}")]
    [InlineData("{\"titles\":[{\"text\":\"Title\"}]")]
    [InlineData("{\"titles\":[{\"text\":\"Ti")]
    [InlineData("{")]
    public void MarkedOutputThatIsNotOneDocumentIsRejectedAndNeverText(string document) => Rejected(document, OutputDiagnosticCode.MalformedJson);

    // Whatever is wrong with a marked document, no part of it becomes a title or a menu, also not through the text parser.
    [Fact]
    public void NoPrefixOfADocumentIsAccepted()
    {
        const string Full = "{\"titles\":[{\"text\":\"Run | refresh=true\",\"action\":{\"type\":\"command\",\"executable\":\"C:\\\\a.exe\",\"arguments\":[\"document.txt\"]}}],\"items\":[{\"type\":\"item\",\"text\":\"x | href=https://example.com/\"}]}";
        Clean(Full);
        string marked = Marker + Full;
        for (int length = PluginOutputProtocol.MarkerPrefix.Length; length < marked.Length; length++)
        {
            PluginOutputParseResult result = Dispatch(marked[..length]);
            Assert.Equal(OutputParseStatus.Failed, result.Status);
            Assert.Same(PluginOutput.Empty, result.Output);
            Assert.NotEqual(OutputProtocol.Text, result.Protocol);
        }
    }

    [Fact]
    public void TruncatedOutputIsRejectedWhateverItContains()
    {
        foreach (string text in new[] { Marker + Document, Marker, Marker + "{", "TRAYWISP-JSON/2\n", "TRAYWISP-JSON/1", string.Empty, "Title" })
        {
            PluginOutputParseResult result = Dispatch(text, isTruncated: true);
            AssertFailed(result, OutputDiagnosticCode.OutputTruncated, line: null);
            Assert.Single(result.Diagnostics);
            Assert.Equal(PluginOutputProtocol.Detect(text), result.Protocol);
        }
    }

    [Fact]
    public void TheInputLimitIncludesTheMarkerAndTheByteOrderMark()
    {
        foreach (string start in new[] { Marker, "\uFEFF" + Marker, "TRAYWISP-JSON/2\n", "\uFEFFTRAYWISP-JSON/1\r\n" })
        {
            string atLimit = (start + Document).PadRight(PluginOutputParser.MaxInputLength);
            Assert.NotEqual(OutputDiagnosticCode.OutputTooLong, Dispatch(atLimit).Diagnostics.LastOrDefault()?.Code);
            PluginOutputParseResult tooLong = Dispatch(atLimit + " ");
            AssertFailed(tooLong, OutputDiagnosticCode.OutputTooLong, line: null);
            Assert.NotEqual(OutputProtocol.Text, tooLong.Protocol);
        }

        // The text format's limits on lines are not JSON's: a document may be one long line, or many short ones.
        Assert.Single(Clean("{\"titles\":[{\"text\":\"a\"}" + new string(' ', PluginOutputParser.MaxLineLength + 1) + "]}").Titles);
        Assert.Single(Clean("{\"titles\":[{\"text\":\"a\"}" + new string('\n', PluginOutputParser.MaxLines + 1) + "]}").Titles);
    }

    [Fact]
    public void AFailedResultOfAnyProtocolNeverHasOutput()
    {
        PluginOutput output = Clean(Document);
        Assert.Throws<ArgumentException>(() => Construct<PluginOutputParseResult>(OutputParseStatus.Failed, output, ImmutableArray<OutputDiagnostic>.Empty, false, OutputProtocol.Json1));
    }

    [Fact]
    public void DiagnosticCodesOfTheProtocolAreStable()
    {
        Assert.Equal(
            [450, 451, 452, 453, 454, 455, 456, 457, 458, 459, 460, 461, 462],
            Enum.GetValues<OutputDiagnosticCode>().Select(code => (int)code).Where(code => code >= 450).Order());
        Assert.All(Enum.GetValues<OutputDiagnosticCode>(), code => Assert.InRange((int)code, 400, 499));
    }
}
