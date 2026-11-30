using TrayWisp.Core.Output;
using TrayWisp.Core.Plugins;
using Xunit;
using static TrayWisp.Core.Tests.Output.JsonTestHelpers;
using static TrayWisp.Core.Tests.Output.OutputTestHelpers;

namespace TrayWisp.Core.Tests.Output;

// The shape of a version 1 document: exactly the documented properties, types and limits, and nothing repaired.
public sealed class JsonStructureTests
{
    [Theory]
    [InlineData("{}")]
    [InlineData("{\"titles\":[]}")]
    [InlineData("{\"items\":[]}")]
    [InlineData("{\"items\":[],\"titles\":[]}")]
    public void AnEmptyDocumentIsEmptyOutput(string document)
    {
        PluginOutput output = Clean(document);
        Assert.Empty(output.Titles);
        Assert.Empty(output.Items);
    }

    [Fact]
    public void TitlesAndNestedItemsBecomeTheSameModelAsText()
    {
        string document = Lines(
            "{",
            "  \"items\": [",
            "    { \"text\": \"Parent\", \"children\": [",
            "      { \"type\": \"item\", \"text\": \"Child\", \"checked\": true,",
            "        \"children\": [ { \"type\": \"separator\" }, { \"type\": \"item\", \"text\": \"Leaf\", \"action\": { \"type\": \"refresh\" } } ] } ],",
            "      \"type\": \"item\" },",
            "    { \"type\": \"separator\" },",
            "    { \"type\": \"item\", \"text\": \"Last\", \"disabled\": true }",
            "  ],",
            "  \"titles\": [",
            "    { \"text\": \"One\", \"format\": { \"color\": \"red\", \"size\": 12.5, \"tooltip\": \"tip\" } },",
            "    { \"text\": \"Two\", \"showInDropdown\": false, \"action\": { \"type\": \"url\", \"url\": \"https://example.com/\" } }",
            "  ]",
            "}");
        PluginOutput json = Clean(document);
        Assert.Equal(
            Render(ParseComplete("One| color=red size=12.5 tooltip=tip\nTwo| dropdown=false href=https://example.com/\n---\nParent\n--Child| checked=true\n-------\n----Leaf| refresh=true\n---\nLast| disabled=true\n")),
            Render(json));

        // Lines of the whole output; the marker is line 1.
        Assert.Equal([12, 13], json.Titles.Select(title => title.Item.Line));
        Assert.Equal([4, 8, 9], json.Items.Select(node => node.Line));
        var parent = (MenuItem)json.Items[0];
        Assert.Equal(5, Assert.Single(parent.Children).Line);
        Assert.All(((MenuItem)parent.Children[0]).Children, node => Assert.Equal(6, node.Line));
    }

    [Fact]
    public void ANodeHasAnObjectOfItsOwnEvenWhenEverythingIsTheSame()
    {
        PluginOutput output = Clean("{\"titles\":[{\"text\":\"a\"},{\"text\":\"a\"}],\"items\":[{\"type\":\"item\",\"text\":\"a\"},{\"type\":\"item\",\"text\":\"a\"}]}");
        Assert.NotSame(output.Titles[0].Item, output.Titles[1].Item);
        Assert.NotSame(output.Items[0], output.Items[1]);
        Assert.NotSame(Clean("{\"titles\":[{\"text\":\"a\"}]}").Titles[0].Item, output.Titles[0].Item);
        Assert.Throws<NotSupportedException>(() => ((IList<OutputTitle>)output.Titles).Clear());
        Assert.Throws<NotSupportedException>(() => ((IList<MenuNode>)output.Items).Clear());
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("\"x\"")]
    [InlineData("1")]
    [InlineData("true")]
    [InlineData("null")]
    public void TheDocumentMustBeAnObject(string document) => Rejected(document, OutputDiagnosticCode.InvalidJsonStructure);

    [Theory]
    [InlineData("{\"titles\":[{}]}")]
    [InlineData("{\"titles\":[{\"disabled\":true}]}")]
    [InlineData("{\"items\":[{\"text\":\"x\"}]}")]
    [InlineData("{\"items\":[{\"type\":\"item\"}]}")]
    [InlineData("{\"items\":[{}]}")]
    [InlineData("{\"titles\":[{\"text\":\"x\",\"action\":{}}]}")]
    [InlineData("{\"titles\":[{\"text\":\"x\",\"action\":{\"url\":\"https://example.com/\"}}]}")]
    [InlineData("{\"titles\":[{\"text\":\"x\",\"action\":{\"type\":\"url\"}}]}")]
    [InlineData("{\"titles\":[{\"text\":\"x\",\"action\":{\"type\":\"command\",\"arguments\":[]}}]}")]
    [InlineData("{\"titles\":[{\"text\":\"x\",\"format\":{\"color\":{\"light\":\"red\"}}}]}")]
    [InlineData("{\"titles\":[{\"text\":\"x\",\"format\":{\"color\":{\"dark\":\"red\"}}}]}")]
    [InlineData("{\"titles\":[{\"text\":\"x\",\"format\":{\"color\":{}}}]}")]
    public void MissingRequiredPropertiesAreRejected(string document) => Rejected(document, OutputDiagnosticCode.MissingProperty);

    [Theory]
    [InlineData("{\"version\":1}")]
    [InlineData("{\"Titles\":[]}")]
    [InlineData("{\"TITLES\":[]}")]
    [InlineData("{\"titles \":[]}")]
    [InlineData("{\"\":[]}")]
    [InlineData("{\"$schema\":\"x\"}")]
    [InlineData("{\"text\":\"x\"}")]
    [InlineData("{\"titles\":[{\"text\":\"x\",\"Disabled\":true}]}")]
    [InlineData("{\"titles\":[{\"text\":\"x\",\"children\":[]}]}")]
    [InlineData("{\"titles\":[{\"text\":\"x\",\"type\":\"item\"}]}")]
    [InlineData("{\"titles\":[{\"text\":\"x\",\"dropdown\":false}]}")]
    [InlineData("{\"titles\":[{\"text\":\"x\",\"color\":\"red\"}]}")]
    [InlineData("{\"titles\":[{\"text\":\"x\",\"href\":\"https://example.com/\"}]}")]
    [InlineData("{\"titles\":[{\"text\":\"x\",\"image\":\"AAAA\"}]}")]
    [InlineData("{\"titles\":[{\"text\":\"x\",\"visual\":{\"image\":\"data:image/png;base64,AA==\"}}]}")]
    [InlineData("{\"titles\":[{\"text\":\"x\",\"visual\":{\"svg\":\"<svg/>\"}}]}")]
    [InlineData("{\"titles\":[{\"text\":\"x\",\"visual\":{\"icon\":\"cpu\",\"action\":{\"type\":\"refresh\"}}}]}")]
    [InlineData("{\"titles\":[{\"text\":\"x\",\"format\":{\"markdown\":true}}]}")]
    [InlineData("{\"titles\":[{\"text\":\"x\",\"format\":{\"color\":{\"light\":\"red\",\"dark\":\"red\",\"alpha\":1}}}]}")]
    [InlineData("{\"titles\":[{\"text\":\"x\",\"action\":{\"type\":\"refresh\",\"all\":true}}]}")]
    [InlineData("{\"titles\":[{\"text\":\"x\",\"action\":{\"type\":\"refresh\",\"plugin\":\"b.ps1\"}}]}")]
    [InlineData("{\"titles\":[{\"text\":\"x\",\"action\":{\"type\":\"command\",\"executable\":\"a\",\"shell\":true}}]}")]
    [InlineData("{\"titles\":[{\"text\":\"x\",\"action\":{\"type\":\"command\",\"executable\":\"a\",\"terminal\":true}}]}")]
    [InlineData("{\"titles\":[{\"text\":\"x\",\"action\":{\"type\":\"command\",\"executable\":\"a\",\"environment\":{}}}]}")]
    [InlineData("{\"items\":[{\"type\":\"item\",\"text\":\"x\",\"visual\":{\"icon\":\"cpu\"}}]}")]
    [InlineData("{\"items\":[{\"type\":\"item\",\"text\":\"x\",\"showInDropdown\":true}]}")]
    [InlineData("{\"items\":[{\"type\":\"separator\",\"text\":\"x\"}]}")]
    [InlineData("{\"items\":[{\"type\":\"separator\",\"children\":[]}]}")]
    [InlineData("{\"items\":[{\"disabled\":false,\"type\":\"separator\"}]}")]
    [InlineData("{\"items\":[{\"type\":\"separator\",\"action\":{\"type\":\"refresh\"}}]}")]
    [InlineData("{\"items\":[{\"action\":{\"type\":\"refresh\"},\"type\":\"separator\"}]}")]
    [InlineData("{\"items\":[{\"type\":\"separator\",\"visual\":{\"icon\":\"cpu\"}}]}")]
    public void UnknownAndMisplacedPropertiesAreRejected(string document) => Rejected(document, OutputDiagnosticCode.UnknownProperty);

    [Theory]
    [InlineData("{\"titles\":[],\"titles\":[]}")]
    [InlineData("{\"titles\":[],\"\\u0074itles\":[]}")]
    [InlineData("{\"\\u0074\\u0069\\u0074\\u006C\\u0065\\u0073\":[],\"titles\":[]}")]
    [InlineData("{\"titles\":[{\"text\":\"a\",\"text\":\"a\"}]}")]
    [InlineData("{\"titles\":[{\"text\":\"a\",\"te\\u0078t\":\"b\"}]}")]
    [InlineData("{\"titles\":[{\"text\":\"a\",\"action\":{\"type\":\"refresh\"},\"action\":{\"type\":\"refresh\"}}]}")]
    [InlineData("{\"titles\":[{\"text\":\"a\",\"action\":{\"type\":\"refresh\",\"type\":\"refresh\"}}]}")]
    [InlineData("{\"titles\":[{\"text\":\"a\",\"action\":{\"type\":\"url\",\"url\":\"https://a.example/\",\"\\u0075rl\":\"https://b.example/\"}}]}")]
    [InlineData("{\"titles\":[{\"text\":\"a\",\"visual\":{\"icon\":\"cpu\",\"icon\":\"cpu\"}}]}")]
    [InlineData("{\"titles\":[{\"text\":\"a\",\"format\":{\"trim\":true,\"trim\":true}}]}")]
    [InlineData("{\"titles\":[{\"text\":\"a\",\"format\":{\"color\":{\"light\":\"red\",\"light\":\"red\",\"dark\":\"red\"}}}]}")]
    [InlineData("{\"items\":[{\"type\":\"item\",\"text\":\"a\",\"type\":\"separator\"}]}")]
    [InlineData("{\"items\":[{\"type\":\"item\",\"text\":\"a\",\"children\":[],\"children\":[]}]}")]
    public void DuplicatePropertiesAreRejectedInEverySpelling(string document) => Rejected(document, OutputDiagnosticCode.DuplicateProperty);

    [Fact]
    public void AnEscapedSpellingIsTheProperty() =>
        Assert.Equal("a", Assert.Single(Clean("{\"\\u0074itles\":[{\"te\\u0078t\":\"a\"}]}").Titles).Item.Text);

    public static TheoryData<string> WrongTypes { get; } = WrongTypeCases();

    private static TheoryData<string> WrongTypeCases()
    {
        (string Template, string Valid)[] places =
        [
            ("{\"titles\":#}", "["),
            ("{\"items\":#}", "["),
            ("{\"titles\":[#]}", "{"),
            ("{\"items\":[#]}", "{"),
            ("{\"titles\":[{\"text\":#}]}", "\""),
            ("{\"items\":[{\"text\":\"x\",\"type\":#}]}", "\""),
            ("{\"items\":[{\"type\":\"item\",\"text\":\"x\",\"children\":#}]}", "["),
            (Title("\"format\":#"), "{"),
            (Title("\"disabled\":#"), "t"),
            (Title("\"checked\":#"), "t"),
            (Title("\"showInDropdown\":#"), "t"),
            (Title("\"action\":#"), "{"),
            (Title("\"visual\":#"), "{"),
            (Title("\"format\":{\"color\":#}"), "\"{"),
            (Title("\"format\":{\"color\":{\"light\":#,\"dark\":\"red\"}}"), "\""),
            (Title("\"format\":{\"font\":#}"), "\""),
            (Title("\"format\":{\"size\":#}"), "1"),
            (Title("\"format\":{\"length\":#}"), "1"),
            (Title("\"format\":{\"trim\":#}"), "t"),
            (Title("\"format\":{\"tooltip\":#}"), "\""),
            (Title("\"action\":{\"type\":#}"), "\""),
            (Title("\"action\":{\"type\":\"url\",\"url\":#}"), "\""),
            (Title("\"action\":{\"type\":\"url\",\"url\":\"https://example.com/\",\"refreshAfter\":#}"), "t"),
            (Title("\"action\":{\"type\":\"command\",\"executable\":#}"), "\""),
            (Title("\"action\":{\"type\":\"command\",\"executable\":\"a\",\"arguments\":#}"), "["),
            (Title("\"action\":{\"type\":\"command\",\"executable\":\"a\",\"arguments\":[#]}"), "\""),
            (Title("\"visual\":{\"icon\":#}"), "\""),
            (Title("\"visual\":{\"progress\":#}"), "1"),
            (Title("\"visual\":{\"badge\":#}"), "\""),
            (Title("\"visual\":{\"sparkline\":#}"), "["),
            (Title("\"visual\":{\"sparkline\":[1,#]}"), "1"),
        ];
        var cases = new TheoryData<string>();
        foreach ((string template, string valid) in places)
        {
            foreach (string value in new[] { "null", "true", "1", "\"1\"", "\"true\"", "[]", "[1]", "{}" })
            {
                if (!valid.Contains(value[0]) && !(valid == "t" && value == "true"))
                {
                    cases.Add(template.Replace("#", value, StringComparison.Ordinal));
                }
            }
        }

        return cases;
    }

    // Nothing is converted: not a string into a number or a boolean, not a number into a string, and null is never accepted.
    [Theory]
    [MemberData(nameof(WrongTypes))]
    public void WrongTypesAreRejected(string document) => Rejected(document, OutputDiagnosticCode.InvalidPropertyType);

    [Theory]
    [InlineData("{\"items\":[{\"type\":\"Item\",\"text\":\"x\"}]}")]
    [InlineData("{\"items\":[{\"type\":\"header\",\"text\":\"x\"}]}")]
    [InlineData("{\"items\":[{\"type\":\"\",\"text\":\"x\"}]}")]
    [InlineData("{\"items\":[{\"type\":\"separator \"}]}")]
    [InlineData("{\"items\":[{\"type\":\"a type name that is much longer than any of those that exist aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\"}]}")]
    public void UnknownNodeTypesAreRejected(string document) => Rejected(document, OutputDiagnosticCode.InvalidPropertyValue);

    [Theory]
    [InlineData("{\"titles\":[],}")]
    [InlineData("{\"titles\":[,]}")]
    [InlineData("{\"titles\":[{\"text\":\"a\"},]}")]
    [InlineData("{/* c */}")]
    [InlineData("{} // c")]
    [InlineData("// c\n{}")]
    [InlineData("{titles:[]}")]
    [InlineData("{'titles':[]}")]
    [InlineData("{\"titles\" []}")]
    [InlineData("{\"titles\":[{\"text\":\"a\u0001\"}]}")]
    [InlineData("{\"titles\":[{\"text\":\"a\n\"}]}")]
    [InlineData("{\"titles\":[{\"text\":\"a\tb\"}]}")]
    [InlineData("{\"titles\":[{\"text\":\"\\x41\"}]}")]
    [InlineData("{\"titles\":[{\"text\":\"\\u12\"}]}")]
    [InlineData("{\"titles\":[{\"text\":\"\\uZZZZ\"}]}")]
    [InlineData("{\"titles\":[{\"text\":\"a}]}")]
    [InlineData("{\"titles\":[{\"text\":True}]}")]
    [InlineData("{\"titles\":[{\"text\":nul}]}")]
    [InlineData("{\"titles\":[{\"text\":undefined}]}")]
    [InlineData("{\"titles\":[{\"text\":NaN}]}")]
    [InlineData("{\"titles\":[}")]
    [InlineData("{\"titles\":]}")]
    [InlineData("]")]
    [InlineData("\u0000")]
    public void MalformedJsonIsRejected(string document) => Rejected(document, OutputDiagnosticCode.MalformedJson);

    // Syntax is checked first and everywhere, so a document with both kinds of problems is malformed.
    [Fact]
    public void ASyntaxErrorAfterAnotherProblemIsTheReason()
    {
        Rejected("{\"unknown\":1,\"titles\":[}", OutputDiagnosticCode.MalformedJson);
        Rejected("{\"unknown\":1} x", OutputDiagnosticCode.MalformedJson);
    }

    [Fact]
    public void PositionsAreLinesAndColumnsOfTheWholeOutput()
    {
        OutputDiagnostic unknown = Rejected("{\r\n  \"titles\": [\r\n    { \"text\": \"\u00E9\U0001F680\", \"x\": 1 }\r\n  ]\r\n}", OutputDiagnosticCode.UnknownProperty);

        // Line 4: 15 characters up to the opening quote of the label, e with an accent, the rocket's two code units, quote, comma, space.
        Assert.Equal((4, 22), (unknown.Line, unknown.Column));
        OutputDiagnostic malformed = Rejected("{\n  \"titles\": [\n    { \"text\": \"\u00E9\U0001F680\" x }", OutputDiagnosticCode.MalformedJson);
        Assert.Equal((4, 21), (malformed.Line, malformed.Column));
        OutputDiagnostic first = Rejected("[]", OutputDiagnosticCode.InvalidJsonStructure);
        Assert.Equal((2, 1), (first.Line, first.Column));

        // A missing property: where its object starts, also when later positions were looked at before.
        OutputDiagnostic missing = Rejected("{\"items\":[{\"text\":\"x\",\n\"children\":[{\"type\":\"separator\"}]}]}", OutputDiagnosticCode.MissingProperty);
        Assert.Equal((2, 11), (missing.Line, missing.Column));
    }

    [Fact]
    public void TitlesAreLimited()
    {
        string Titles(int count) => "{\"titles\":[" + string.Join(",", Enumerable.Repeat("{\"text\":\"t\"}", count)) + "]}";
        Assert.Equal(PluginOutputParser.MaxTitles, Clean(Titles(PluginOutputParser.MaxTitles)).Titles.Length);
        Rejected(Titles(PluginOutputParser.MaxTitles + 1), OutputDiagnosticCode.TooManyTitles);
    }

    [Fact]
    public void MenuNodesAreLimitedAcrossAllLevels()
    {
        const string Separator = "{\"type\":\"separator\"}";
        string Nodes(int top, int nested) =>
            "{\"items\":[{\"type\":\"item\",\"text\":\"p\",\"children\":[" + string.Join(",", Enumerable.Repeat(Separator, nested)) + "]}" + string.Concat(Enumerable.Repeat("," + Separator, top)) + "]}";
        int half = (PluginOutputParser.MaxMenuNodes - 1) / 2;
        int rest = PluginOutputParser.MaxMenuNodes - 1 - half;
        Assert.Equal(rest + 1, Clean(Nodes(rest, half)).Items.Length);
        Rejected(Nodes(rest + 1, half), OutputDiagnosticCode.TooManyMenuNodes);
        Rejected(Nodes(rest, half + 1), OutputDiagnosticCode.TooManyMenuNodes);
        Rejected(Nodes(0, PluginOutputParser.MaxMenuNodes), OutputDiagnosticCode.TooManyMenuNodes);
    }

    private static string Nested(int depth, string leaf = "{\"type\":\"separator\"}") =>
        "{\"items\":[" + string.Concat(Enumerable.Range(0, depth).Select(i => $"{{\"type\":\"item\",\"text\":\"{i}\",\"children\":[")) + leaf + string.Concat(Enumerable.Repeat("]}", depth)) + "]}";

    [Fact]
    public void MenusAreLimitedToTheSameDepthAsText()
    {
        // The deepest valid menu, with the deepest structure a document can have, is below the structural limit.
        const string Leaf = "{\"type\":\"item\",\"text\":\"x\",\"action\":{\"type\":\"command\",\"executable\":\"a\",\"arguments\":[\"b\"]}}";
        PluginOutput deepest = Clean(Nested(PluginOutputParser.MaxDepth, Leaf));
        MenuNode node = Assert.Single(deepest.Items);
        for (int depth = 0; depth < PluginOutputParser.MaxDepth; depth++)
        {
            node = Assert.Single(Assert.IsType<MenuItem>(node).Children);
        }

        Assert.Equal(["b"], Assert.IsType<CommandAction>(Assert.IsType<MenuItem>(node).Action).Arguments);
        Rejected(Nested(PluginOutputParser.MaxDepth + 1), OutputDiagnosticCode.MenuDepthExceeded);
        Rejected(Nested(PluginOutputParser.MaxDepth + 1, Leaf), OutputDiagnosticCode.MenuDepthExceeded);

        // No entry is too deep in an empty submenu.
        Clean(Nested(PluginOutputParser.MaxDepth, "{\"type\":\"item\",\"text\":\"x\",\"children\":[]}"));
    }

    [Fact]
    public void StructuralDepthIsLimitedEverywhere()
    {
        int max = PluginOutputProtocol.MaxJsonDepth;
        string Arrays(int count) => "{\"unknown\":" + new string('[', count) + new string(']', count) + "}";
        Rejected(Arrays(max - 1), OutputDiagnosticCode.UnknownProperty);
        Rejected(Arrays(max), OutputDiagnosticCode.JsonDepthExceeded);
        Rejected(Arrays(50_000), OutputDiagnosticCode.JsonDepthExceeded);
        Rejected(new string('[', 200_000), OutputDiagnosticCode.JsonDepthExceeded);
        Rejected(string.Concat(Enumerable.Repeat("{\"a\":", 40_000)), OutputDiagnosticCode.JsonDepthExceeded);
        Rejected(Nested(16), OutputDiagnosticCode.JsonDepthExceeded);
    }

    [Fact]
    public void LongValuesAreLimitedAfterDecoding()
    {
        string longest = new('x', PluginOutputProtocol.MaxJsonTextLength);
        string escaped = string.Concat(Enumerable.Repeat("\\u0078", PluginOutputProtocol.MaxJsonTextLength));
        Assert.Equal(longest, Clean("{\"titles\":[{\"text\":\"" + longest + "\"}]}").Titles[0].Item.Text);
        Assert.Equal(longest, Clean("{\"titles\":[{\"text\":\"" + escaped + "\"}]}").Titles[0].Item.Text);
        Rejected("{\"titles\":[{\"text\":\"" + longest + "x\"}]}", OutputDiagnosticCode.InvalidPropertyValue);
        Rejected("{\"titles\":[{\"text\":\"" + escaped + "\\u0078\"}]}", OutputDiagnosticCode.InvalidPropertyValue);
        Rejected("{\"titles\":[{\"text\":\"" + new string('x', 200_000) + "\"}]}", OutputDiagnosticCode.InvalidPropertyValue);

        // UTF-16 code units, as everywhere: a supplementary character is two.
        string rockets = string.Concat(Enumerable.Repeat("\U0001F680", PluginOutputProtocol.MaxJsonTextLength / 2));
        Assert.Equal(rockets, Clean("{\"titles\":[{\"text\":\"" + rockets + "\"}]}").Titles[0].Item.Text);
        Rejected("{\"titles\":[{\"text\":\"" + rockets + "x\"}]}", OutputDiagnosticCode.InvalidPropertyValue);

        Assert.Equal(longest, CleanTitle("\"format\":{\"tooltip\":\"" + longest + "\"}").Item.Format.Tooltip);
        Rejected(Title("\"format\":{\"tooltip\":\"" + longest + "x\"}"), OutputDiagnosticCode.InvalidPropertyValue);
    }

    [Fact]
    public void DiagnosticsNeverRepeatTheDocument()
    {
        const string Secret = "hunter2-secret";
        foreach (string document in new[]
        {
            $"{{\"{Secret}\":1}}",
            $"{{\"titles\":[{{\"text\":\"{Secret}\",\"{Secret}\":1}}]}}",
            $"{{\"titles\":[{{\"text\":\"{Secret}\\u202E\",\"action\":{{\"type\":\"{Secret}\"}}}}]}}",
            $"{{\"titles\":[{{\"text\":\"x\",\"action\":{{\"type\":\"url\",\"url\":\"ftp://{Secret}/\"}}}}]}}",
            $"{{\"titles\":[{{\"text\":\"x\",\"visual\":{{\"icon\":\"{Secret}\"}}}}]}}",
            $"{{\"titles\":[{{\"text\":\"x\",\"visual\":{{\"badge\":\"{Secret} {Secret}\"}}}}]}}",
            $"{{\"titles\":[{Secret}",
            $"{Secret}",
        })
        {
            PluginOutputParseResult result = Json(document);
            Assert.Equal(OutputParseStatus.Failed, result.Status);
            Assert.All(result.Diagnostics, diagnostic =>
            {
                Assert.DoesNotContain("hunter2", diagnostic.ToString(), StringComparison.Ordinal);
                Assert.True(diagnostic.Message.Length < 400, diagnostic.Message);
            });
        }
    }
}
