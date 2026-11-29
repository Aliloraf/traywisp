using System.Globalization;
using TrayWisp.Desktop.Tray;
using Xunit;

namespace TrayWisp.Desktop.Tests;

// The native UI display policy for untrusted text.
public sealed class DisplayTextTests
{
    [Theory]
    [InlineData("a\u202Eb", "a\\u202Eb")]
    [InlineData("a\u200Bb", "a\\u200Bb")]
    [InlineData("a\u2066b\u2069", "a\\u2066b\\u2069")]
    [InlineData("a\nb\rc\td", "a\\u000Ab\\u000Dc\\u0009d")]
    [InlineData("a\u2028b", "a\\u2028b")]
    [InlineData("a\u00A0b", "a\\u00A0b")]
    [InlineData("a\u3164b", "a\\u3164b")]
    [InlineData("a\u2800b", "a\\u2800b")]
    [InlineData("a\uFE0Fb", "a\\uFE0Fb")]
    [InlineData("a\u001B[31mb", "a\\u001B[31mb")]
    [InlineData(" lead.ps1", "\\u0020lead.ps1")]
    [InlineData("trail.ps1 ", "trail.ps1\\u0020")]
    [InlineData("in side.ps1", "in side.ps1")]
    [InlineData(@"dir\u202E.ps1", @"dir\u005Cu202E.ps1")]
    [InlineData(@"C:\plugins\a.ps1", @"C:\plugins\a.ps1")]
    [InlineData("caf\u00E9/\u65E5\u672C.ps1", "caf\u00E9/\u65E5\u672C.ps1")]
    public void IdentitiesMakeInvisibleAndAmbiguousCharactersVisible(string value, string expected) => Assert.Equal(expected, DisplayText.Identity(value));

    [Fact]
    public void SupplementaryInvisibleCharactersAndLoneSurrogatesAreEscaped()
    {
        // A tag character (U+E0041) is a supplementary-plane format character: PluginDiagnosticText.Quote keeps it raw.
        Assert.Equal("a\\uDB40\\uDC41b", DisplayText.Identity("a\U000E0041b"));
        Assert.Equal("a\\uDB40\\uDC41b", DisplayText.Text("a\U000E0041b"));
        Assert.Equal("a\\uDB40\\uDC41b", DisplayText.Label("a\U000E0041b"));
        Assert.Equal("a\\uD800b", DisplayText.Identity("a" + (char)0xD800 + "b"));
        Assert.Equal("a\\uDC00", DisplayText.Label("a" + (char)0xDC00));
        Assert.Equal("\U0001F680", DisplayText.Identity("\U0001F680"));
    }

    [Fact]
    public void LabelsKeepMeaningfulUnicodeAndEmojiButNoControls()
    {
        string family = "\U0001F468\u200D\U0001F469\u200D\U0001F467";
        Assert.Equal(family, DisplayText.Label(family));
        Assert.Equal("\u2764\uFE0F CPU 42\u00A0%", DisplayText.Label("\u2764\uFE0F CPU 42\u00A0%"));
        Assert.Equal("\u0645\u0631\u062D\u0628\u0627", DisplayText.Label("\u0645\u0631\u062D\u0628\u0627"));
        Assert.Equal("a\\u202Eb\\u000Ac", DisplayText.Label("a\u202Eb\nc"));
        Assert.Equal("x\\u200By", DisplayText.Label("x\u200By"));

        // Literal escape-looking text stays as it is in labels (only identities disambiguate it).
        Assert.Equal(@"\u202E", DisplayText.Label(@"\u202E"));
    }

    [Fact]
    public void TruncationNeverSplitsUserPerceivedCharactersOrEscapes()
    {
        string family = "\U0001F468\u200D\U0001F469\u200D\U0001F467";
        string text = string.Concat(Enumerable.Repeat(family, 20));
        string cut = DisplayText.Truncate(text, 30);
        Assert.True(cut.Length <= 30);
        Assert.EndsWith(DisplayText.Ellipsis, cut, StringComparison.Ordinal);
        string kept = cut[..^1];
        Assert.Equal(0, kept.Length % family.Length);
        Assert.Equal(StringInfo.ParseCombiningCharacters(kept).Length, kept.Length / family.Length);

        string escaped = DisplayText.Identity("abc\u202Edef");
        Assert.Equal("abc" + DisplayText.Ellipsis, DisplayText.Truncate(escaped, 6));
        Assert.Equal("abc\\u202E" + DisplayText.Ellipsis, DisplayText.Truncate(escaped, 10));
        Assert.Equal("short", DisplayText.Truncate("short", 5));
    }

    [Fact]
    public void MiddleTruncationKeepsTheEndsOfIdentitiesDistinguishable()
    {
        string prefix = "very/long/directory/structure/for/plugins/";
        string first = DisplayText.TruncateMiddle(DisplayText.Identity(prefix + "first-plugin.1m.ps1"), 40);
        string second = DisplayText.TruncateMiddle(DisplayText.Identity(prefix + "second-plugin.1m.ps1"), 40);
        Assert.True(first.Length <= 40);
        Assert.NotEqual(first, second);
        Assert.EndsWith("first-plugin.1m.ps1", first, StringComparison.Ordinal);
        Assert.StartsWith("very/", first, StringComparison.Ordinal);
        Assert.Contains(DisplayText.Ellipsis, first, StringComparison.Ordinal);
    }

    [Fact]
    public void MenuTextDisablesMnemonics() => Assert.Equal("Save && Exit &&&&", DisplayText.MenuText("Save & Exit &&"));
}
