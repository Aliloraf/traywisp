using System.Globalization;
using System.Numerics;
using TrayWisp.Core.Output;
using Xunit;
using static TrayWisp.Core.Tests.Output.JsonTestHelpers;

namespace TrayWisp.Core.Tests.Output;

// Ranges are exact: they are checked on the decimal number as it is written, before it is rounded to a double.
public sealed class JsonNumberTests
{
    private const int Longest = PluginOutputProtocol.MaxJsonNumberLength;

    private static readonly string[] Percentages = ["progress", "first sample", "last sample"];

    private static string Nines(int count) => new('9', count);

    private static string Zeros(int count) => new('0', count);

    private static string Document(string consumer, string number) => consumer switch
    {
        "progress" => Title("\"visual\":{\"progress\":" + number + "}"),
        "first sample" => Title("\"visual\":{\"sparkline\":[" + number + ",50]}"),
        "last sample" => Title("\"visual\":{\"icon\":\"cpu\",\"sparkline\":[50,1," + number + "]}"),
        "title size" => Title("\"format\":{\"size\":" + number + "}"),
        "item size" => Item("\"format\":{\"size\":" + number + "}"),
        _ => throw new ArgumentOutOfRangeException(nameof(consumer)),
    };

    private static string[] Consumers(int min) => min == 0 ? Percentages : ["title size", "item size"];

    private static (int Min, int Max) Range(string consumer) => Percentages.Contains(consumer) ? (0, 100) : (PluginOutputParser.MinFontSize, PluginOutputParser.MaxFontSize);

    private static double Value(string consumer, string number)
    {
        PluginOutput output = Clean(Document(consumer, number));
        return consumer switch
        {
            "progress" => output.Titles[0].Visual!.Progress!.Value,
            "first sample" => output.Titles[0].Visual!.Sparkline[0],
            "last sample" => output.Titles[0].Visual!.Sparkline[^1],
            "title size" => output.Titles[0].Item.Format.Size!.Value,
            _ => ((MenuItem)output.Items[0]).Format.Size!.Value,
        };
    }

    private static void AssertAccepted(int min, string number, double expected)
    {
        foreach (string consumer in Consumers(min))
        {
            double value = Value(consumer, number);
            Assert.True(expected.Equals(value), $"{consumer} {number}: {value:R} instead of {expected:R}");
            Assert.False(double.IsNegative(value));
        }
    }

    private static void AssertRejected(int min, string number)
    {
        foreach (string consumer in Consumers(min))
        {
            (int low, int high) = Range(consumer);
            OutputDiagnostic fatal = Rejected(Document(consumer, number), min == 0 ? OutputDiagnosticCode.InvalidVisual : OutputDiagnosticCode.InvalidPropertyValue);
            Assert.Contains($"outside of {low} to {high}.", fatal.Message, StringComparison.Ordinal);
        }
    }

    // What a parser that converts first would accept: each of these is outside of the range, and the double nearest to it is inside.
    public static TheoryData<int, string> RoundedIntoTheRange { get; } = new()
    {
        { 0, "100.000000000000001" },
        { 0, "100.0000000000000000000000000001" },
        { 0, "1.00000000000000001e2" },
        { 0, "1.00000000000000001E+2" },
        { 0, "0.100000000000000001e3" },
        { 0, "100000000000000000001e-18" },
        { 0, "0.00000001000000000000000001e10" },
        { 0, "-1e-400" },
        { 0, "-1E-0400" },
        { 0, "-0.00001e-330" },
        { 0, "-9.99e-999999999" },
        { 1, "256.000000000000001" },
        { 1, "2.56000000000000000001e2" },
        { 1, "2560000000000000000001e-19" },
        { 1, "0.99999999999999999" },
        { 1, "9.9999999999999999999e-1" },
        { 1, "99999999999999999999e-20" },
        { 1, "0.00099999999999999999999e3" },
    };

    [Theory]
    [MemberData(nameof(RoundedIntoTheRange))]
    public void ANumberThatWouldBeRoundedIntoTheRangeIsRejected(int min, string number)
    {
        (int low, int high) = Range(Consumers(min)[0]);
        double converted = double.Parse(number, NumberStyles.Float, CultureInfo.InvariantCulture);
        Assert.True(converted >= low && converted <= high, $"{number} does not show the problem: {converted:R}");
        AssertRejected(min, number);
    }

    [Theory]
    [InlineData(0, "-1e-999999999999999999")]
    [InlineData(0, "-1e-9999999999999999999999999999")]
    [InlineData(0, "-0.0000000000000000000000000001")]
    [InlineData(0, "-1")]
    [InlineData(0, "-100")]
    [InlineData(0, "-1e999999999999999999")]
    [InlineData(0, "1e999999999999999999999999999999")]
    [InlineData(0, "1E+99999999999999999999999999999")]
    [InlineData(0, "0.0000000001e13")]
    [InlineData(0, "1e3")]
    [InlineData(0, "1000")]
    [InlineData(0, "101")]
    [InlineData(0, "99999999999999999999999999999999")]
    [InlineData(0, "2147483748")]
    [InlineData(0, "4294967346")]
    [InlineData(0, "18446744073709551666")]
    [InlineData(0, "1e4294967296")]
    [InlineData(0, "1e4294967297")]
    [InlineData(0, "1e2147483648")]
    [InlineData(1, "0")]
    [InlineData(1, "0e9")]
    [InlineData(1, "-0")]
    [InlineData(1, "-1")]
    [InlineData(1, "-256")]
    [InlineData(1, "-1e-400")]
    [InlineData(1, "1e-400")]
    [InlineData(1, "1e-9999999999999999999999999999")]
    [InlineData(1, "0.1e0")]
    [InlineData(1, "257")]
    [InlineData(1, "256.1")]
    [InlineData(1, "300")]
    [InlineData(1, "1000")]
    [InlineData(1, "2.561e2")]
    [InlineData(1, "1e999999999999999999")]
    public void ANumberOutsideOfTheRangeIsRejectedWhateverItsExponent(int min, string number) => AssertRejected(min, number);

    [Theory]
    [InlineData(0, "0", 0)]
    [InlineData(0, "0.000", 0)]
    [InlineData(0, "-0", 0)]
    [InlineData(0, "-0.00e0", 0)]
    [InlineData(0, "0e999999999999999999", 0)]
    [InlineData(0, "0.0E+9999999999", 0)]
    [InlineData(0, "0e-999999999999999999", 0)]
    [InlineData(0, "-0e-99999999999999999999999999", 0)]
    [InlineData(0, "-0.000e4294967296", 0)]
    [InlineData(0, "100", 100)]
    [InlineData(0, "100.0000000000000000000000000000", 100)]
    [InlineData(0, "1e2", 100)]
    [InlineData(0, "1E+2", 100)]
    [InlineData(0, "1e00000000000000000000000000002", 100)]
    [InlineData(0, "1000000e-4", 100)]
    [InlineData(0, "0.00000000001e13", 100)]
    [InlineData(0, "10.00e1", 100)]
    [InlineData(0, "24.50", 24.5)]
    [InlineData(0, "0.1", 0.1)]
    [InlineData(0, "33.333", 33.333)]
    [InlineData(0, "2450e-2", 24.5)]
    [InlineData(0, "1e-00", 1)]
    [InlineData(1, "1", 1)]
    [InlineData(1, "1.0000", 1)]
    [InlineData(1, "10e-1", 1)]
    [InlineData(1, "0.1e1", 1)]
    [InlineData(1, "0.0000000000000000000000001e25", 1)]
    [InlineData(1, "256", 256)]
    [InlineData(1, "256.0000000000000000000000000000", 256)]
    [InlineData(1, "2.56e2", 256)]
    [InlineData(1, "0.0256E+4", 256)]
    [InlineData(1, "25600000e-5", 256)]
    [InlineData(1, "12.50", 12.5)]
    public void ANumberInTheRangeIsAcceptedInEverySpelling(int min, string number, double expected) => AssertAccepted(min, number, expected);

    // Only afterwards is an accepted number rounded, to the nearest double: the model has no more precision than that.
    [Theory]
    [InlineData(0, "99.999999999999999999999", 100)]
    [InlineData(0, "9.9999999999999999999e1", 100)]
    [InlineData(0, "50.0000000000000000000001", 50)]
    [InlineData(0, "0.1000000000000000000000001", 0.1)]
    [InlineData(1, "1.00000000000000000001", 1)]
    [InlineData(1, "255.99999999999999999999", 256)]
    public void AnAcceptedNumberIsRoundedToTheNearestDouble(int min, string number, double expected) => AssertAccepted(min, number, expected);

    // A positive number too small for a double is in the range, and is rounded like any other: to zero.
    [Theory]
    [InlineData("1e-9", 1e-9)]
    [InlineData("2.2250738585072014e-308", 2.2250738585072014e-308)]
    [InlineData("4.9e-324", double.Epsilon)]
    [InlineData("3e-324", double.Epsilon)]
    [InlineData("2e-324", 0)]
    [InlineData("1e-400", 0)]
    [InlineData("1e-401", 0)]
    [InlineData("99999999999999999999e-345", 0)]
    [InlineData("99999999999999999999e-440", 0)]
    [InlineData("1e-4294967297", 0)]
    [InlineData("1e-9999999999999999999999999999", 0)]
    public void APositiveNumberTooSmallForADoubleIsZero(string number, double expected) => AssertAccepted(0, number, expected);

    [Fact]
    public void NumbersOfTheGreatestLengthAreCheckedExactly()
    {
        (int Min, string Number, double? Expected)[] cases =
        [
            (0, "100." + Zeros(28), 100),
            (0, "100." + Zeros(27) + "1", null),
            (0, "99." + Nines(29), 100),
            (0, "0." + Zeros(29) + "1", 1e-30),
            (0, "-0." + Zeros(29), 0),
            (0, "-0." + Zeros(28) + "1", null),
            (0, "0e" + Nines(30), 0),
            (0, "-0e-" + Nines(28), 0),
            (0, "1e-" + Nines(29), 0),
            (0, "-1e-" + Nines(28), null),
            (0, "1e" + Nines(30), null),
            (0, "1" + Zeros(27) + "e-26", 10),
            (0, "1" + Zeros(27) + "e-25", 100),
            (0, "1" + Zeros(26) + "1e-25", null),
            (1, "1." + Zeros(30), 1),
            (1, "0." + Nines(30), null),
            (1, "256." + Zeros(28), 256),
            (1, "256." + Zeros(27) + "1", null),
            (1, "255." + Nines(28), 256),
            (1, "256" + Zeros(25) + "e-25", 256),
            (1, "256" + Zeros(24) + "1e-25", null),
        ];
        foreach ((int min, string number, double? expected) in cases)
        {
            Assert.Equal(Longest, number.Length);
            if (expected is { } value)
            {
                AssertAccepted(min, number, value);
            }
            else
            {
                AssertRejected(min, number);
            }

            // One character more is too long, whatever the number is.
            string longer = number.Contains('e', StringComparison.Ordinal) ? number.Replace("e", "E0", StringComparison.Ordinal).Replace("E0-", "e-0", StringComparison.Ordinal) : number + "0";
            Assert.Equal(Longest + 1, longer.Length);
            foreach (string consumer in Consumers(min))
            {
                Assert.Contains($"longer than {Longest} characters", Rejected(Document(consumer, longer), OutputDiagnosticCode.InvalidPropertyValue).Message, StringComparison.Ordinal);
            }
        }
    }

    // The exact value as a fraction, with integers of any size: what the parser must not need.
    private static bool IsInRange(string number, int min, int max)
    {
        string[] parts = number.ToLowerInvariant().Split('e');
        int exponent = parts.Length > 1 ? int.Parse(parts[1], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture) : 0;
        int point = parts[0].IndexOf('.', StringComparison.Ordinal);
        BigInteger numerator = BigInteger.Parse(parts[0].Replace(".", string.Empty, StringComparison.Ordinal), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        exponent -= point < 0 ? 0 : parts[0].Length - point - 1;
        numerator *= BigInteger.Pow(10, Math.Max(0, exponent));
        BigInteger denominator = BigInteger.Pow(10, Math.Max(0, -exponent));
        return numerator >= min * denominator && numerator <= max * denominator;
    }

    private static string Spelling(Random random, string digits, int scale)
    {
        // DIGITS x 10^scale with the point anywhere, and the exponent that makes up for it.
        int point = random.Next(0, digits.Length);
        string whole = digits[..^point];
        string mantissa = point == 0 ? whole : whole + "." + digits[^point..];
        int exponent = scale + point;
        return exponent == 0 && random.Next(2) == 0 ? mantissa : mantissa + (random.Next(2) == 0 ? "e" : "E") + (exponent >= 0 && random.Next(2) == 0 ? "+" : string.Empty) + exponent.ToString(CultureInfo.InvariantCulture);
    }

    [Theory]
    [InlineData(0, 100, 11)]
    [InlineData(1, 256, 12)]
    public void EveryDecisionIsThatOfExactArithmetic(int min, int max, int seed)
    {
        var random = new Random(seed);
        int accepted = 0;
        int rejected = 0;
        int rounded = 0;
        for (int i = 0; i < 6000; i++)
        {
            // Next to a bound, in the last of up to 24 decimals, or anywhere.
            int scale = random.Next(0, 24);
            BigInteger number = random.Next(4) switch
            {
                0 => (min * BigInteger.Pow(10, scale)) + random.Next(-3, 4),
                1 or 2 => (max * BigInteger.Pow(10, scale)) + random.Next(-3, 4),
                _ => random.NextInt64(-1000, 1_000_000),
            };
            string digits = BigInteger.Abs(number).ToString(CultureInfo.InvariantCulture);
            string text = (number.Sign < 0 ? "-" : string.Empty) + Spelling(random, digits, -scale);
            if (text.Length > Longest)
            {
                continue;
            }

            double converted = double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);
            if (IsInRange(text, min, max))
            {
                accepted++;
                string consumer = Consumers(min)[random.Next(Consumers(min).Length)];
                Assert.Equal(converted + 0.0, Value(consumer, text));
            }
            else
            {
                rejected++;
                rounded += converted >= min && converted <= max ? 1 : 0;
                AssertRejected(min, text);
            }
        }

        Assert.True(accepted > 1000 && rejected > 1000 && rounded > 300, $"{accepted} {rejected} {rounded}");
    }

    [Theory]
    [InlineData("100.000000000000001")]
    [InlineData("-1e-400")]
    [InlineData("-1e-999999999999999999")]
    public void ARejectedNumberLeavesNothingOfItsDocument(string number)
    {
        string[] documents =
        [
            "{\"items\":[{\"type\":\"item\",\"text\":\"Open\",\"action\":{\"type\":\"url\",\"url\":\"https://example.com/\"}}],\"titles\":[{\"text\":\"T\",\"action\":{\"type\":\"refresh\"}},{\"text\":\"U\",\"visual\":{\"progress\":#}}]}",
            "{\"titles\":[{\"text\":\"T\",\"action\":{\"type\":\"refresh\"},\"visual\":{\"sparkline\":[1,2,#]}}]}",
            "{\"titles\":[{\"text\":\"T\",\"action\":{\"type\":\"refresh\"}}],\"items\":[{\"type\":\"item\",\"text\":\"I\",\"action\":{\"type\":\"command\",\"executable\":\"C:\\\\a.exe\"}},{\"type\":\"item\",\"text\":\"J\",\"format\":{\"size\":#}}]}",
        ];
        foreach (string document in documents)
        {
            // The same document with an ordinary number has its actions.
            PluginOutput output = Clean(document.Replace("#", "12.5", StringComparison.Ordinal));
            Assert.NotNull(output.Titles[0].Item.Action);

            // Rejected checks that the output is the empty one.
            OutputDiagnosticCode code = document.Contains("size", StringComparison.Ordinal) ? OutputDiagnosticCode.InvalidPropertyValue : OutputDiagnosticCode.InvalidVisual;
            string damaged = document.Replace("#", code == OutputDiagnosticCode.InvalidPropertyValue && number[0] != '-' ? "256.000000000000001" : number, StringComparison.Ordinal);
            OutputDiagnostic fatal = Rejected(damaged, code);
            Assert.Equal((2, damaged.IndexOf(damaged.Contains("256.", StringComparison.Ordinal) ? "256." : number, StringComparison.Ordinal) + 1), (fatal.Line!.Value, fatal.Column!.Value));
            Assert.DoesNotContain("000001", fatal.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void AnExponentCostsNothing()
    {
        string[] numbers = ["1e" + Nines(30), "-1e-" + Nines(28), "1e-" + Nines(29), "0e" + Nines(30), "1e999999999", "1e-999999999", "1e2147483647", "-1e-2147483648"];
        foreach (string number in numbers)
        {
            string document = Document("progress", number);
            Json(document);
            long before = GC.GetAllocatedBytesForCurrentThread();
            Json(document);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.True(allocated < 32 * 1024, $"{number}: {allocated}");
        }
    }

    [Theory]
    [InlineData("de-DE")]
    [InlineData("ar-SA")]
    [InlineData("fa-IR")]
    public void TheCultureChangesNothing(string culture)
    {
        CultureInfo before = CultureInfo.CurrentCulture;
        try
        {
            var other = (CultureInfo)CultureInfo.GetCultureInfo(culture).Clone();
            other.NumberFormat.NegativeSign = "~";
            other.NumberFormat.NumberDecimalSeparator = ";";
            CultureInfo.CurrentCulture = other;
            AssertAccepted(0, "24.5", 24.5);
            AssertAccepted(0, "2.45E+1", 24.5);
            AssertAccepted(1, "256", 256);
            AssertRejected(0, "100.000000000000001");
            AssertRejected(0, "-1e-400");
            AssertRejected(1, "0.99999999999999999");
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }

    // 'length' is a whole number in plain digits, as before.
    [Theory]
    [InlineData("1", true)]
    [InlineData("1024", true)]
    [InlineData("1e0", false)]
    [InlineData("1.0", false)]
    [InlineData("10e-1", false)]
    [InlineData("1025", false)]
    [InlineData("0", false)]
    [InlineData("4294967297", false)]
    public void ALengthIsStillWrittenInPlainDigits(string number, bool accepted)
    {
        string document = Title("\"format\":{\"length\":" + number + "}");
        if (accepted)
        {
            Assert.Equal(int.Parse(number, CultureInfo.InvariantCulture), Clean(document).Titles[0].Item.Format.Length);
        }
        else
        {
            Rejected(document, OutputDiagnosticCode.InvalidPropertyValue);
        }
    }
}
