using System.Text;
using TrayWisp.Core.Output;
using TrayWisp.Core.Plugins;
using Xunit;
using static TrayWisp.Core.Tests.Output.JsonTestHelpers;
using static TrayWisp.Core.Tests.Output.OutputTestHelpers;

namespace TrayWisp.Core.Tests.Output;

// Adversarial and random input: reproducible (fixed seeds) and bounded. The parser never throws, and a rejected document
// never exposes anything.
public sealed class JsonRobustnessTests
{
    private static readonly string[] Corpus =
    [
        "{}",
        "{\"titles\":[{\"text\":\"CPU 24%\",\"format\":{\"color\":{\"light\":\"red\",\"dark\":\"#86EFAC\"},\"tooltip\":\"Tip\",\"size\":12.5,\"length\":10,\"trim\":false,\"font\":\"Mono\"},\"visual\":{\"icon\":\"cpu\",\"progress\":24},\"showInDropdown\":true}]}",
        "{\"titles\":[{\"text\":\"a\",\"visual\":{\"sparkline\":[0,1.5,100]}},{\"text\":\"b\",\"visual\":{\"badge\":\"\\u65E5\"}}],\"items\":[{\"type\":\"separator\"}]}",
        "{\"items\":[{\"type\":\"item\",\"text\":\"P\",\"children\":[{\"type\":\"item\",\"text\":\"C\",\"checked\":true,\"action\":{\"type\":\"url\",\"url\":\"https://example.com/%20\",\"refreshAfter\":true}},{\"type\":\"separator\"}]},{\"type\":\"item\",\"text\":\"R\",\"action\":{\"type\":\"command\",\"executable\":\"C:\\\\a.exe\",\"arguments\":[\"\",\"\\uD83D\\uDE80\",\"b c\"]}}]}",
    ];

    private static void AssertInvariants(string text)
    {
        PluginOutputParseResult result = Dispatch(text);
        Assert.Equal(RenderAll(result), RenderAll(Dispatch(text)));
        Assert.InRange(result.Diagnostics.Length, 0, PluginOutputParser.MaxDiagnostics);
        Assert.All(result.Diagnostics, diagnostic =>
        {
            Assert.True(diagnostic.Message.Length < 600);
            Assert.True(diagnostic.Line is null or >= 1 && diagnostic.Column is null or >= 1, diagnostic.ToString());
            Assert.DoesNotContain(diagnostic.Message, char.IsControl);
        });
        if (result.Status == OutputParseStatus.Failed)
        {
            Assert.Same(PluginOutput.Empty, result.Output);
            Assert.Equal(PluginDiagnosticSeverity.Error, result.Diagnostics.Last(diagnostic => diagnostic.Code != OutputDiagnosticCode.DiagnosticLimitReached).Severity);
            return;
        }

        if (result.Protocol == OutputProtocol.Json1)
        {
            // Accepted means accepted whole: only converted display text is ever reported.
            Assert.All(result.Diagnostics, diagnostic => Assert.Contains(diagnostic.Code, new[] { OutputDiagnosticCode.UnsafeText, OutputDiagnosticCode.DiagnosticLimitReached }));
        }

        Assert.InRange(result.Output.Titles.Length, 0, PluginOutputParser.MaxTitles);
        int nodes = 0;
        Check(result.Output.Titles.Select(title => title.Item), 0);
        nodes = 0;
        Check(result.Output.Items, 0);

        void Check(IEnumerable<MenuNode> level, int depth)
        {
            Assert.InRange(depth, 0, PluginOutputParser.MaxDepth + 1);
            foreach (MenuNode node in level)
            {
                Assert.InRange(++nodes, 1, PluginOutputParser.MaxMenuNodes);
                if (node is not MenuItem item)
                {
                    continue;
                }

                Assert.False(UnpairedSurrogate(item.Text));
                Assert.NotEqual(string.Empty, item.Text.Trim());
                if (item.Action is CommandAction command)
                {
                    Assert.InRange(command.Arguments.Length, 0, PluginOutputParser.MaxCommandArguments);
                    Assert.All(command.Arguments, argument => Assert.False(UnpairedSurrogate(argument)));
                }

                Check(item.Children, depth + 1);
            }
        }
    }

    private static bool UnpairedSurrogate(string text)
    {
        try
        {
            new UnicodeEncoding(false, false, throwOnInvalidBytes: true).GetByteCount(text);
            return false;
        }
        catch (EncoderFallbackException)
        {
            return true;
        }
    }

    [Fact]
    public void TheCorpusIsValid() => Assert.All(Corpus, document => Clean(document));

    [Theory]
    [InlineData(1)]
    [InlineData(20261129)]
    [InlineData(777)]
    public void RandomlyDamagedDocumentsNeverThrowAndNeverExposeAPart(int seed)
    {
        var random = new Random(seed);
        const string Alphabet = "{}[]\",:\\u0123456789abcdefDEF.-+eE trueflsn/*\n\r\t\0\u202E\uFEFF\uD83D\uDE80\u00E9|";
        for (int i = 0; i < 3000; i++)
        {
            var text = new StringBuilder(Marker + Corpus[random.Next(Corpus.Length)]);
            for (int edits = random.Next(1, 5); edits > 0; edits--)
            {
                // Also in the marker sometimes, but mostly in the document.
                int at = random.Next(random.Next(10) == 0 ? 0 : Marker.Length, text.Length);
                switch (random.Next(4))
                {
                    case 0:
                        text.Remove(at, Math.Min(random.Next(1, 6), text.Length - at));
                        break;
                    case 1:
                        text.Insert(at, Alphabet[random.Next(Alphabet.Length)]);
                        break;
                    case 2:
                        text[at] = Alphabet[random.Next(Alphabet.Length)];
                        break;
                    default:
                        // A part of the document again, elsewhere: duplicates, misplaced properties, second documents.
                        int start = random.Next(text.Length);
                        text.Insert(at, text.ToString(start, Math.Min(random.Next(1, 40), text.Length - start)));
                        break;
                }

                if (text.Length <= Marker.Length)
                {
                    break;
                }
            }

            AssertInvariants(text.ToString());
        }
    }

    [Theory]
    [InlineData(2)]
    [InlineData(31337)]
    public void RandomTokensNeverThrow(int seed)
    {
        var random = new Random(seed);
        string[] tokens =
        [
            "{", "}", "[", "]", ",", ":", "\"titles\"", "\"items\"", "\"type\"", "\"item\"", "\"separator\"", "\"text\"", "\"x\"", "\"children\"", "\"action\"", "\"refresh\"", "\"url\"",
            "\"visual\"", "\"icon\"", "\"cpu\"", "\"progress\"", "\"sparkline\"", "1", "100", "-1", "1e400", "true", "null", " ", "\n", "\"\\uD800\"", "\"\\u0000\"", "\"\"",
        ];
        for (int i = 0; i < 3000; i++)
        {
            AssertInvariants(Marker + string.Concat(Enumerable.Range(0, random.Next(1, 60)).Select(_ => tokens[random.Next(tokens.Length)])));
        }
    }

    // Structurally valid documents with random contents: what is accepted is exactly what was written.
    [Theory]
    [InlineData(3)]
    [InlineData(4242)]
    public void RandomValidDocumentsAreAcceptedWhole(int seed)
    {
        var random = new Random(seed);
        for (int i = 0; i < 300; i++)
        {
            int nodes = 0;
            string Nodes(int depth) => string.Join(",", Enumerable.Range(0, random.Next(0, 5)).Select(_ => Node(depth)));
            string Node(int depth)
            {
                nodes++;
                if (random.Next(5) == 0)
                {
                    return "{\"type\":\"separator\"}";
                }

                string children = depth < PluginOutputParser.MaxDepth && random.Next(2) == 0 ? Nodes(depth + 1) : string.Empty;
                string action = children.Length == 0 && random.Next(2) == 0 ? ",\"action\":{\"type\":\"refresh\"}" : string.Empty;
                return "{\"text\":\"n\",\"type\":\"item\",\"children\":[" + children + "]" + action + "}";
            }

            string document = "{\"items\":[" + Nodes(0) + "]}";
            PluginOutput output = Clean(document);
            Assert.Equal(nodes, Count(output.Items));
        }

        static int Count(IEnumerable<MenuNode> level) => level.Sum(node => 1 + (node is MenuItem item ? Count(item.Children) : 0));
    }

    public static TheoryData<string> Adversarial { get; } = new(
        new string('"', 200_000),
        new string('\\', 200_000),
        "\"" + new string('\\', 200_000),
        new string('{', 200_000),
        string.Concat(Enumerable.Repeat("[]", 100_000)),
        "[" + string.Join(",", Enumerable.Repeat("0", 120_000)) + "]",
        "{\"titles\":[" + string.Join(",", Enumerable.Repeat("{}", 80_000)) + "]}",
        "{\"items\":[" + string.Join(",", Enumerable.Repeat("[]", 80_000)) + "]}",
        "{" + string.Join(",", Enumerable.Repeat("\"a\":1", 40_000)) + "}",
        "{\"" + new string('a', 250_000) + "\":1}",
        "{\"titles\":[{\"text\":\"" + string.Concat(Enumerable.Repeat("\\uD83D\\uDE80", 20_000)) + "\"}]}",
        "{\"titles\":[{\"text\":\"" + new string('\u65E5', 250_000) + "\"}]}",
        "{\"items\":[" + string.Join(",", Enumerable.Repeat("{\"type\":\"item\",\"text\":\"a\\u202E\"}", 2048)) + "]}",
        "{\"titles\":[{\"text\":\"x\",\"visual\":{\"sparkline\":[" + string.Join(",", Enumerable.Repeat("1", 120_000)) + "]}}]}",
        "{\"titles\":[{\"text\":\"x\",\"action\":{\"type\":\"command\",\"executable\":\"a\",\"arguments\":[" + string.Join(",", Enumerable.Repeat("\"\"", 80_000)) + "]}}]}",
        new string('\n', 260_000) + "{}",
        new string('\n', 260_000) + "x");

    [Theory]
    [MemberData(nameof(Adversarial))]
    public void AdversarialDocumentsAreHandledInBoundedTimeAndMemory(string document)
    {
        long before = GC.GetAllocatedBytesForCurrentThread();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        PluginOutputParseResult result = Json(document);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"{watch.Elapsed}");

        // Three bytes per code unit for the UTF-8 copy, one copy of the text, and the bounded model.
        Assert.True(allocated < 8 * 1024 * 1024, $"{allocated}");
        Assert.InRange(result.Diagnostics.Length, 0, PluginOutputParser.MaxDiagnostics);
        AssertInvariants(Marker + document);
    }

    [Fact]
    public void ThePairedEscapeCheckMatchesADecoderOnEveryShortSequence()
    {
        string[] parts = ["\\uD83D", "\\uDE80", "\\u0041", "\\n", "\\\\", "x", "\\ud83d", "\\udbff"];
        foreach (string first in parts)
        {
            foreach (string second in parts)
            {
                foreach (string third in parts)
                {
                    string raw = first + second + third;
                    string decoded = raw.Replace("\\\\", "\u0001", StringComparison.Ordinal).Replace("\\n", "\n", StringComparison.Ordinal);
                    foreach ((string escape, char unit) in new[] { ("\\uD83D", '\uD83D'), ("\\uDE80", '\uDE80'), ("\\u0041", 'A'), ("\\ud83d", '\uD83D'), ("\\udbff", '\uDBFF') })
                    {
                        decoded = decoded.Replace(escape, unit.ToString(), StringComparison.Ordinal);
                    }

                    Assert.Equal(!UnpairedSurrogate(decoded), Json("{\"titles\":[{\"text\":\"v" + raw + "\"}]}").Status == OutputParseStatus.Complete);
                }
            }
        }
    }
}
