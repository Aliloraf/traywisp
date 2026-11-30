using System.Collections.Immutable;
using System.Reflection;
using TrayWisp.Core.Output;
using TrayWisp.Core.Scheduling;
using Xunit;
using static TrayWisp.Core.Tests.Output.JsonTestHelpers;

namespace TrayWisp.Core.Tests.Output;

// Visuals: inert, bounded, on titles only, with a fixed set of icons.
public sealed class JsonVisualTests
{
    private static string Visual(string visual) => Title("\"visual\":{" + visual + "}");

    private static OutputVisual Parsed(string visual) => Assert.Single(Clean(Visual(visual)).Titles).Visual!;

    private static string Samples(int count, string value = "1") => "\"sparkline\":[" + string.Join(",", Enumerable.Repeat(value, count)) + "]";

    [Fact]
    public void EveryBuiltInIconIsAcceptedByItsExactName()
    {
        string[] names = ["cpu", "memory", "battery", "charging", "clock", "calendar", "network", "wifi", "disk", "temperature", "activity", "notification", "warning", "check"];
        Assert.Equal(names, OutputIcons.Names);
        foreach (OutputIcon icon in Enum.GetValues<OutputIcon>())
        {
            OutputVisual visual = Parsed($"\"icon\":\"{OutputIcons.GetName(icon)}\"");
            Assert.Equal(icon, visual.Icon);
            Assert.Null(visual.Progress);
            Assert.Null(visual.Badge);
            Assert.Empty(visual.Sparkline);
        }
    }

    [Theory]
    [InlineData("CPU")]
    [InlineData("Cpu")]
    [InlineData("cpu ")]
    [InlineData("0")]
    [InlineData("")]
    [InlineData("host")]
    [InlineData("traywisp")]
    [InlineData("diamond")]
    [InlineData("lock")]
    [InlineData("shield")]
    [InlineData("C:\\\\icons\\\\a.png")]
    [InlineData("https://example.com/a.png")]
    [InlineData("data:image/png;base64,AAAA")]
    [InlineData("M 0,0 L 1,1")]
    [InlineData("\\uE001")]
    public void OtherIconsAreRejected(string name) => Rejected(Visual($"\"icon\":\"{name}\""), OutputDiagnosticCode.UnsupportedIcon);

    [Fact]
    public void AVeryLongIconNameIsRejected() => Rejected(Visual($"\"icon\":\"{new string('c', 100_000)}\""), OutputDiagnosticCode.UnsupportedIcon);

    [Theory]
    [InlineData("0", 0)]
    [InlineData("-0", 0)]
    [InlineData("-0.0", 0)]
    [InlineData("100", 100)]
    [InlineData("100.0", 100)]
    [InlineData("1e2", 100)]
    [InlineData("24.5", 24.5)]
    [InlineData("1e-9", 1e-9)]
    public void ProgressIsAPercentage(string number, double expected)
    {
        double progress = Parsed("\"progress\":" + number).Progress!.Value;
        Assert.Equal(expected, progress);
        Assert.False(double.IsNegative(progress));
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("-0.0001")]
    [InlineData("100.0001")]
    [InlineData("101")]
    [InlineData("1e3")]
    [InlineData("1e999")]
    [InlineData("-1e999")]
    public void ProgressOutOfRangeIsRejected(string number)
    {
        Rejected(Visual("\"progress\":" + number), OutputDiagnosticCode.InvalidVisual);
        Rejected(Visual("\"sparkline\":[1," + number + "]"), OutputDiagnosticCode.InvalidVisual);
    }

    [Theory]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("-Infinity")]
    [InlineData("+1")]
    [InlineData("01")]
    [InlineData(".5")]
    [InlineData("1.")]
    [InlineData("0x10")]
    [InlineData("1e")]
    [InlineData("1,5")]
    [InlineData("--1")]
    public void InvalidNumbersAreMalformed(string number) => Rejected(Visual("\"progress\":" + number), OutputDiagnosticCode.MalformedJson);

    [Theory]
    [InlineData("3")]
    [InlineData("new")]
    [InlineData("99+")]
    [InlineData("\u65E5\u672C")]
    [InlineData("\uD83D\uDE80")]
    [InlineData("123456789012345678901234")]
    public void ABadgeIsAShortText(string badge) => Assert.Equal(badge, Parsed($"\"badge\":\"{badge}\"").Badge);

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("\\u200B")]
    [InlineData("\\u3164")]
    [InlineData("a\\nb")]
    [InlineData("a\\tb")]
    [InlineData("a\\u0000")]
    [InlineData("a\\u001B[31m")]
    [InlineData("a\\u2028")]
    [InlineData("a\\u202Eb")]
    [InlineData("a\u2067b")]
    [InlineData("a\\u200F")]
    [InlineData("1234567890123456789012345")]
    [InlineData("\uD83D\uDE80\uD83D\uDE80\uD83D\uDE80\uD83D\uDE80\uD83D\uDE80\uD83D\uDE80\uD83D\uDE80\uD83D\uDE80\uD83D\uDE80\uD83D\uDE80\uD83D\uDE80\uD83D\uDE80x")]
    public void UnsafeEmptyAndLongBadgesAreRejected(string badge) => Rejected(Visual($"\"badge\":\"{badge}\""), OutputDiagnosticCode.InvalidVisual);

    [Fact]
    public void AVeryLongBadgeIsRejected() => Rejected(Visual($"\"badge\":\"{new string('b', 100_000)}\""), OutputDiagnosticCode.InvalidVisual);

    [Fact]
    public void ASparklineHasTwoToSixtyFourSamples()
    {
        Assert.Equal([0, 100], Parsed("\"sparkline\":[0,100]").Sparkline);
        Assert.Equal([50, 50, 50], Parsed("\"sparkline\":[50,50.0,5e1]").Sparkline);
        Assert.Equal(OutputVisual.MaxSparklineSamples, Parsed(Samples(OutputVisual.MaxSparklineSamples)).Sparkline.Length);
        Rejected(Visual(Samples(0)), OutputDiagnosticCode.InvalidVisual);
        Rejected(Visual(Samples(1)), OutputDiagnosticCode.InvalidVisual);
        Rejected(Visual(Samples(OutputVisual.MaxSparklineSamples + 1)), OutputDiagnosticCode.InvalidVisual);
        Rejected(Visual(Samples(50_000)), OutputDiagnosticCode.InvalidVisual);
    }

    [Theory]
    [InlineData("")]
    [InlineData("\"progress\":1,\"badge\":\"x\"")]
    [InlineData("\"badge\":\"x\",\"sparkline\":[1,2]")]
    [InlineData("\"sparkline\":[1,2],\"icon\":\"cpu\",\"progress\":1")]
    [InlineData("\"progress\":1,\"badge\":\"x\",\"sparkline\":[1,2]")]
    public void AVisualHasAnIconAndAtMostOneValue(string visual) => Rejected(Visual(visual), OutputDiagnosticCode.InvalidVisual);

    [Theory]
    [InlineData("\"icon\":\"cpu\",\"progress\":24", "icon cpu, progress 24%", "progress 24%", "24%")]
    [InlineData("\"progress\":33.333", "progress 33.33%", "progress 33.33%", "33.33%")]
    [InlineData("\"icon\":\"check\"", "icon check", "", "")]
    [InlineData("\"badge\":\"3\",\"icon\":\"notification\"", "icon notification, badge \"3\"", "badge \"3\"", "3")]
    [InlineData("\"sparkline\":[3,61,24]", "sparkline of 3 values (0 to 100): latest 24, lowest 3, highest 61", "sparkline of 3 values (0 to 100): latest 24, lowest 3, highest 61", "latest 24")]
    public void AVisualHasAPlainTextEquivalent(string json, string description, string value, string shortText)
    {
        OutputVisual visual = Parsed(json);
        Assert.Equal((description, value, shortText), (visual.ToDescription(), visual.ToDescription(includeIcon: false), visual.ToShortText()));
        CultureRun(() => Assert.Equal((description, shortText), (visual.ToDescription(), visual.ToShortText())));
    }

    private static void CultureRun(Action action)
    {
        System.Globalization.CultureInfo before = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
            action();
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = before;
        }
    }

    [Fact]
    public void LookingTheSameComparesEverythingShown()
    {
        string[] visuals = ["\"icon\":\"cpu\"", "\"icon\":\"disk\"", "\"progress\":1", "\"progress\":2", "\"progress\":1,\"icon\":\"cpu\"", "\"badge\":\"a\"", "\"badge\":\"A\"", "\"sparkline\":[1,2]", "\"sparkline\":[2,1]", "\"sparkline\":[1,2,2]"];
        for (int i = 0; i < visuals.Length; i++)
        {
            for (int j = 0; j < visuals.Length; j++)
            {
                Assert.Equal(i == j, OutputVisual.LookSame(Parsed(visuals[i]), Parsed(visuals[j])));
            }

            Assert.False(OutputVisual.LookSame(Parsed(visuals[i]), null));
        }

        Assert.True(OutputVisual.LookSame(null, null));
    }

    private static ImmutableArray<double> Samples(params double[] values) => [.. values];

    // No public way to make one, and no invalid one by any way.
    [Fact]
    public void AVisualCannotBeInvalid()
    {
        Assert.Empty(typeof(OutputVisual).GetConstructors());
        Assert.Empty(typeof(OutputTitle).GetConstructors());
        Assert.All(typeof(OutputVisual).GetProperties(), property => Assert.False(property.CanWrite));
        Assert.Throws<ArgumentException>(() => Construct<OutputVisual>(null, null, null, Samples()));
        Assert.Throws<ArgumentException>(() => Construct<OutputVisual>(null, 1, "x", Samples()));
        Assert.Throws<ArgumentException>(() => Construct<OutputVisual>(null, 1, null, Samples(1, 2)));
        Assert.Throws<ArgumentOutOfRangeException>(() => Construct<OutputVisual>((OutputIcon)99, null, null, Samples()));
        Assert.Throws<ArgumentOutOfRangeException>(() => Construct<OutputVisual>(null, double.NaN, null, Samples()));
        Assert.Throws<ArgumentOutOfRangeException>(() => Construct<OutputVisual>(null, 100.1, null, Samples()));
        Assert.Throws<ArgumentException>(() => Construct<OutputVisual>(null, null, "a\u202E", Samples()));
        Assert.Throws<ArgumentException>(() => Construct<OutputVisual>(null, null, null, Samples(1)));
        Assert.Throws<ArgumentException>(() => Construct<OutputVisual>(null, null, null, Samples(1, double.PositiveInfinity)));
        Assert.Throws<ArgumentException>(() => Construct<OutputVisual>(null, null, null, Samples([.. Enumerable.Repeat(1d, 65)])));
    }

    // The model keeps decoded values only: nothing of System.Text.Json and no raw document.
    [Fact]
    public void TheModelKeepsNoJson()
    {
        foreach (Type type in new[] { typeof(PluginOutput), typeof(OutputTitle), typeof(MenuItem), typeof(MenuNode), typeof(OutputVisual), typeof(TextFormat), typeof(UrlAction), typeof(CommandAction), typeof(PluginOutputParseResult) })
        {
            Assert.All(
                type.GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public),
                field =>
                {
                    Assert.DoesNotContain("Json", field.FieldType.FullName!, StringComparison.Ordinal);
                    Assert.NotEqual(typeof(byte[]), field.FieldType);
                    Assert.NotEqual(typeof(object), field.FieldType);
                    Assert.DoesNotContain("Dictionary", field.FieldType.FullName!, StringComparison.Ordinal);
                });
        }
    }

    // Retained cost ------------------------------------------------------------------------------------------------------

    private static long Cost(string document) => PluginSchedulingPolicy.EstimateRetainedOutputCost(Clean(document));

    [Fact]
    public void VisualsAreCountedInTheRetainedCost()
    {
        long plain = Cost(Title(string.Empty));
        Assert.Equal(1024 + 128 + (32 + 2), plain);
        Assert.Equal(PluginSchedulingPolicy.EstimateRetainedOutputCost(PluginOutputParser.Parse("T").Output), plain);
        Assert.Equal(plain + 96, Cost(Visual("\"icon\":\"cpu\"")));
        Assert.Equal(plain + 96, Cost(Visual("\"icon\":\"cpu\",\"progress\":1")));
        Assert.Equal(plain + 96 + (32 + 10), Cost(Visual("\"badge\":\"abcde\"")));
        Assert.Equal(plain + 96 + (32 + 16), Cost(Visual("\"sparkline\":[1,2]")));
        Assert.Equal(plain + 96 + (32 + (64 * 8)), Cost(Visual(Samples(64))));

        // Every title is counted, also when they look the same.
        string two = "{\"titles\":[" + string.Join(",", Enumerable.Repeat("{\"text\":\"T\",\"visual\":{" + Samples(64) + "}}", 2)) + "]}";
        Assert.Equal(1024 + (2 * (plain - 1024 + 96 + 32 + 512)), Cost(two));
    }

    [Fact]
    public void TheLargestVisualsAreBoundedAndCostMoreThanTheirText()
    {
        string most = "{\"titles\":[" + string.Join(",", Enumerable.Repeat("{\"text\":\"T\",\"visual\":{\"icon\":\"cpu\"," + Samples(64) + "}}", PluginOutputParser.MaxTitles)) + "]}";
        long cost = Cost(most);
        Assert.True(cost > 64 * 64 * 8, $"{cost}");
        Assert.True(cost < 64 * 1024, $"{cost}");
    }
}
