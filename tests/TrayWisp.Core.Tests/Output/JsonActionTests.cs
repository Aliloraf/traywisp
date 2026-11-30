using System.Collections.Immutable;
using System.Text.Json;
using TrayWisp.Core.Output;
using Xunit;
using static TrayWisp.Core.Tests.Output.JsonTestHelpers;

namespace TrayWisp.Core.Tests.Output;

// Structured actions: the text format's three types and its rules, with exact values and no partial action.
public sealed class JsonActionTests
{
    private static string Action(string action) => "\"action\":{" + action + "}";

    private static string Url(string url) => Action("\"type\":\"url\",\"url\":" + JsonSerializer.Serialize(url));

    private static string Command(string executable, params string[] arguments) =>
        Action("\"type\":\"command\",\"executable\":" + JsonSerializer.Serialize(executable) + ",\"arguments\":" + JsonSerializer.Serialize(arguments));

    [Fact]
    public void RefreshIsTheSharedAction()
    {
        OutputAction? shared = OutputTestHelpers.ParseItem("I | refresh=true").Action;
        Assert.IsType<RefreshAction>(shared);
        Assert.Same(shared, CleanItem(Action("\"type\":\"refresh\"")).Action);
        Assert.Same(shared, CleanTitle(Action("\"type\":\"refresh\"")).Item.Action);
    }

    [Theory]
    [InlineData("https://example.com/")]
    [InlineData("https://example.com:8443/a?q=%20%0a%0D#f")]
    [InlineData("http://127.0.0.1:8080/")]
    [InlineData("http://[::1]:8080/")]
    [InlineData("https://xn--bcher-kva.example/%C3%BC")]
    [InlineData("https://example.com/a%7Cb")]
    public void UrlsAreKeptExactly(string url)
    {
        UrlAction action = Assert.IsType<UrlAction>(CleanItem(Url(url)).Action);
        Assert.Equal(url, action.Url.OriginalString);
        Assert.False(action.RefreshesPlugin);
        Assert.True(Assert.IsType<UrlAction>(CleanTitle(Action("\"refreshAfter\":true,\"url\":" + JsonSerializer.Serialize(url) + ",\"type\":\"url\"")).Item.Action).RefreshesPlugin);
    }

    public static TheoryData<string> BadUrls { get; } = new(
        "",
        " https://example.com/",
        "https://example.com/ ",
        "example.com",
        "//example.com/",
        "/relative",
        "https:example.com",
        "https:///x",
        "https://",
        "file:///C:/Windows/System32/calc.exe",
        "javascript:alert(1)",
        "data:text/html,x",
        "mailto:a@example.com",
        "ms-settings:",
        "ftp://example.com/",
        "https://user@example.com/",
        "https://user:pw@example.com/",
        "https://example.com@evil.example/",
        "https://example.com/%zz",
        "https://example.com/%2",
        "https://example.com/a b",
        "https://example.com/a\tb",
        "https://example.com/a\nb",
        "https://example.com/a|b",
        "https://example.com/a\\b",
        "https://example.com/{a}",
        "https://example.com/\u00E9",
        "https://b\u00FCcher.example/",
        "https://example.com/\u202Ex",
        "http://2130706433/",
        "http://127.1/",
        "http://0x7f.0.0.1/",
        "https://exa%6Dple.com/",
        "http://[fe80::1%25eth0]/",
        "https://example.com/##");

    [Theory]
    [MemberData(nameof(BadUrls))]
    public void UnacceptableUrlsAreRejected(string url) => Rejected(Item(Url(url)), OutputDiagnosticCode.InvalidUrl);

    [Fact]
    public void CommandsKeepTheirExecutableAndEveryArgumentExactly()
    {
        string[] arguments = ["", "a b", "\"quoted\"", "back\\slash\\", "\\\"", " lead", "trail ", "'", "%PATH%", "$(x)", "`x`", "a;b&c|d>e", "*.txt", "--x=y", "\u65E5\uD83D\uDE80", ""];
        MenuItem item = CleanItem(Command("C:\\Program Files\\A b\\x.exe", arguments));
        CommandAction action = Assert.IsType<CommandAction>(item.Action);
        Assert.Equal("C:\\Program Files\\A b\\x.exe", action.Executable);
        Assert.Equal(arguments, action.Arguments);
        Assert.Null(action.RunInTerminal);
        Assert.False(action.RefreshesPlugin);

        // Never split, joined, expanded or resolved.
        Assert.Equal("notepad.exe C:\\notes.txt", Assert.IsType<CommandAction>(CleanItem(Command("notepad.exe C:\\notes.txt")).Action).Executable);
        CommandAction bare = Assert.IsType<CommandAction>(CleanItem(Action("\"type\":\"command\",\"executable\":\"%ComSpec%\",\"refreshAfter\":true")).Action);
        Assert.Equal(("%ComSpec%", 0, true), (bare.Executable, bare.Arguments.Length, bare.RefreshesPlugin));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(" a.exe")]
    [InlineData("a.exe ")]
    [InlineData("a.exe\u00A0")]
    [InlineData("a\tb.exe")]
    [InlineData("a\u0000.exe")]
    [InlineData("a\u001B.exe")]
    [InlineData("a\u2028.exe")]
    [InlineData("a\u202Eexe.txt")]
    [InlineData("a\u200E.exe")]
    public void InvalidExecutablesAreRejected(string executable) => Rejected(Item(Command(executable)), OutputDiagnosticCode.InvalidCommand);

    [Theory]
    [InlineData("a\tb")]
    [InlineData("a\nb")]
    [InlineData("\u0000")]
    [InlineData("\u007F")]
    [InlineData("\u0085")]
    [InlineData("\u2029")]
    [InlineData("\u202E")]
    [InlineData("\u061C")]
    [InlineData("\u200F")]
    public void InvalidArgumentsRejectTheWholeDocument(string argument) => Rejected(Item(Command("a.exe", "ok", argument, "ok")), OutputDiagnosticCode.InvalidCommandArguments);

    [Fact]
    public void ActionValuesAreLimited()
    {
        string longest = new('x', PluginOutputProtocol.MaxJsonActionValueLength);
        Assert.Equal(longest, Assert.IsType<CommandAction>(CleanItem(Command(longest, longest)).Action).Arguments[0]);
        Rejected(Item(Command(longest + "x")), OutputDiagnosticCode.InvalidPropertyValue);
        Rejected(Item(Command("a", longest + "x")), OutputDiagnosticCode.InvalidPropertyValue);
        string url = "https://example.com/".PadRight(PluginOutputProtocol.MaxJsonActionValueLength, 'x');
        Assert.Equal(url, Assert.IsType<UrlAction>(CleanItem(Url(url)).Action).Url.OriginalString);
        Rejected(Item(Url(url + "x")), OutputDiagnosticCode.InvalidPropertyValue);
        string[] most = [.. Enumerable.Range(0, PluginOutputParser.MaxCommandArguments).Select(i => i.ToString(System.Globalization.CultureInfo.InvariantCulture))];
        Assert.Equal(most, Assert.IsType<CommandAction>(CleanItem(Command("a", most)).Action).Arguments);
        Rejected(Item(Command("a", [.. most, "x"])), OutputDiagnosticCode.InvalidCommandArguments);
    }

    [Theory]
    [InlineData("\"type\":\"Refresh\"")]
    [InlineData("\"type\":\"\"")]
    [InlineData("\"type\":\"refreshAll\"")]
    [InlineData("\"type\":\"shell\"")]
    [InlineData("\"type\":\"clipboard\"")]
    [InlineData("\"type\":\"refresh\",\"refreshAfter\":true")]
    [InlineData("\"type\":\"refresh\",\"refreshAfter\":false")]
    [InlineData("\"type\":\"refresh\",\"url\":\"https://example.com/\"")]
    [InlineData("\"type\":\"refresh\",\"executable\":\"a.exe\"")]
    [InlineData("\"type\":\"url\",\"url\":\"https://example.com/\",\"executable\":\"a.exe\"")]
    [InlineData("\"type\":\"url\",\"url\":\"https://example.com/\",\"arguments\":[]")]
    [InlineData("\"type\":\"command\",\"executable\":\"a.exe\",\"url\":\"https://example.com/\"")]
    [InlineData("\"url\":\"https://example.com/\",\"type\":\"command\",\"executable\":\"a.exe\"")]
    public void UnknownTypesAndSeveralTargetsAreRejected(string action)
    {
        Rejected(Item(Action(action)), OutputDiagnosticCode.InvalidStructuredAction);
        Rejected(Title(Action(action)), OutputDiagnosticCode.InvalidStructuredAction);
    }

    [Fact]
    public void ChainedActionsAreRejected() => Rejected(Item("\"action\":[{\"type\":\"refresh\"},{\"type\":\"refresh\"}]"), OutputDiagnosticCode.InvalidPropertyType);

    // Nothing is removed to make a combination valid, in whatever order it is written.
    [Theory]
    [InlineData("\"disabled\":true,#")]
    [InlineData("#,\"disabled\":true")]
    [InlineData("#,\"children\":[{\"type\":\"separator\"}]")]
    [InlineData("\"children\":[{\"type\":\"item\",\"text\":\"x\"}],#")]
    public void DisabledItemsAndParentsCannotHaveAnAction(string properties)
    {
        foreach (string action in new[] { Action("\"type\":\"refresh\""), Url("https://example.com/"), Command("a.exe") })
        {
            string with = properties.Replace("#", action, StringComparison.Ordinal);
            Rejected(Item(with), OutputDiagnosticCode.InvalidStructuredAction);
            if (!with.Contains("children", StringComparison.Ordinal))
            {
                Rejected(Title(with), OutputDiagnosticCode.InvalidStructuredAction);
            }
        }
    }

    [Fact]
    public void AnEnabledItemWithoutChildrenKeepsItsAction()
    {
        Assert.NotNull(CleanItem("\"disabled\":false,\"children\":[]," + Action("\"type\":\"refresh\"")).Action);
        Assert.Null(CleanItem("\"disabled\":true").Action);
        MenuItem parent = CleanItem("\"disabled\":true,\"children\":[{\"type\":\"item\",\"text\":\"x\"," + Action("\"type\":\"refresh\"") + "}]");
        Assert.NotNull(Assert.IsType<MenuItem>(Assert.Single(parent.Children)).Action);
    }

    // A document with many valid actions and one problem anywhere exposes none of them.
    [Fact]
    public void ARejectedDocumentExposesNoAction()
    {
        string valid = "{\"titles\":[{\"text\":\"T\"," + Action("\"type\":\"refresh\"") + "}],\"items\":[{\"type\":\"item\",\"text\":\"I\"," + Command("C:\\a.exe", "x") + "}";
        foreach (string problem in new[]
        {
            ",{\"type\":\"item\",\"text\":\"\"}", ",{\"type\":\"nope\"}", ",null", ",{\"type\":\"item\",\"text\":\"x\",\"unknown\":1}",
            ",{\"type\":\"item\",\"text\":\"x\"," + Url("ftp://x/") + "}", ",{\"type\":\"separator\",\"text\":\"x\"}", "],\"titles\":[", "],\"x\":[1",
        })
        {
            PluginOutputParseResult result = Json(valid + problem + "]}");
            Assert.Equal(OutputParseStatus.Failed, result.Status);
            Assert.Same(PluginOutput.Empty, result.Output);
        }

        Clean(valid + "]}");
    }

    // Both protocols create actions by the same rules: whatever one accepts for a value, the other accepts too, with the same result.
    [Theory]
    [MemberData(nameof(BadUrls))]
    [InlineData("https://example.com/a%20b")]
    [InlineData("http://[2001:db8::1]/")]
    [InlineData("C:\\a b.exe")]
    [InlineData("a'b")]
    [InlineData("%TEMP%\\x.exe")]
    public void TextAndJsonAgreeOnActionValues(string value)
    {
        // Quoted in the text format, where a value with a line break cannot be written at all.
        if (value.Contains('\n'))
        {
            return;
        }

        OutputAction? FromText(string name) => Assert.IsType<MenuItem>(OutputTestHelpers.Parse($"---\nI | {name}=\"{value}\"\n").Output.Items[0]).Action;
        OutputAction? FromJson(string action) => Json(Item(action)).Output.Items.OfType<MenuItem>().FirstOrDefault()?.Action;
        Assert.Equal((FromText("href") as UrlAction)?.Url.OriginalString, (FromJson(Url(value)) as UrlAction)?.Url.OriginalString);
        Assert.Equal((FromText("shell") as CommandAction)?.Executable, (FromJson(Command(value)) as CommandAction)?.Executable);
        CommandAction? text = Assert.IsType<MenuItem>(OutputTestHelpers.Parse($"---\nI | shell=a param1=\"{value}\"\n").Output.Items[0]).Action as CommandAction;
        Assert.Equal(text?.Arguments, (FromJson(Command("a", value)) as CommandAction)?.Arguments ?? default(ImmutableArray<string>?));
    }

    [Fact]
    public void TheModelItselfRefusesInvalidCombinations()
    {
        MenuItem child = CleanItem(string.Empty);
        OutputAction refresh = CleanItem(Action("\"type\":\"refresh\"")).Action!;
        ImmutableArray<MenuNode> children = [child];
        ImmutableArray<MenuNode> none = [];
        Assert.Throws<ArgumentException>(() => Construct<MenuItem>(1, "x", TextFormat.Default, refresh, true, false, none));
        Assert.Throws<ArgumentException>(() => Construct<MenuItem>(1, "x", TextFormat.Default, refresh, false, false, children));
        Assert.Throws<ArgumentException>(() => Construct<OutputTitle>(Construct<MenuItem>(1, "x", TextFormat.Default, null, false, false, children), true, null));
        Assert.NotNull(Construct<OutputTitle>(Construct<MenuItem>(1, "x", TextFormat.Default, refresh, false, false, none), true, null));
    }
}
