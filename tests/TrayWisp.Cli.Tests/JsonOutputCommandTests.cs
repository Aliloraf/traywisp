using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using TrayWisp.Cli.Commands;
using TrayWisp.Core.Output;
using Xunit;

namespace TrayWisp.Cli.Tests;

// The JSON output protocol in validate-output and run: the engine's dispatcher, inert reports, and a machine-readable report
// whose schema version has nothing to do with the protocol's.
[SupportedOSPlatform("windows")]
public sealed class JsonOutputCommandTests : IDisposable
{
    private const string Rich =
        "TRAYWISP-JSON/1\n"
        + "{\"titles\":["
        + "{\"text\":\"CPU 24%\",\"format\":{\"color\":{\"light\":\"#123456\",\"dark\":\"red\"},\"font\":\"Mono\",\"size\":12.5,\"length\":9,\"trim\":false,\"tooltip\":\"Tip\"},\"visual\":{\"icon\":\"cpu\",\"progress\":24.5}},"
        + "{\"text\":\"Mail\",\"visual\":{\"badge\":\"3\"},\"showInDropdown\":false},"
        + "{\"text\":\"Load\",\"visual\":{\"sparkline\":[1,2.5,100]}}],"
        + "\"items\":["
        + "{\"type\":\"item\",\"text\":\"Parent\",\"children\":[{\"type\":\"item\",\"text\":\"Child\",\"action\":{\"type\":\"refresh\"}}]},"
        + "{\"type\":\"separator\"},"
        + "{\"type\":\"item\",\"text\":\"Open\",\"action\":{\"type\":\"url\",\"url\":\"https://example.com/a%20b\",\"refreshAfter\":true}},"
        + "{\"type\":\"item\",\"text\":\"Run\",\"action\":{\"type\":\"command\",\"executable\":\"C:\\\\a b.exe\",\"arguments\":[\"\",\"x y\",\"\\\"q\\\"\"]}}]}\n";

    private readonly CliTestEnvironment _env = CliTestEnvironment.Create();

    public void Dispose() => _env.Dispose();

    private async Task<CliRun> ValidateAsync(string input, params string[] extra) => await ValidateAsync(Encoding.UTF8.GetBytes(input), extra);

    private async Task<CliRun> ValidateAsync(byte[] input, params string[] extra)
    {
        _env.Input = input;
        return await _env.RunAsync(["validate-output", .. extra]);
    }

    private static string[] Properties(JsonElement element) => [.. element.EnumerateObject().Select(property => property.Name)];

    [Fact]
    public async Task ARichDocumentIsReportedAsData()
    {
        CliRun run = await ValidateAsync(Rich, "--json");
        Assert.Equal(0, run.ExitCode);
        Assert.Empty(run.Codes);
        Assert.Equal(1, run.Json.GetProperty("schemaVersion").GetInt32());
        JsonElement result = run.Json.GetProperty("result");
        Assert.Equal(("Complete", "Json1"), (result.GetProperty("parseStatus").GetString(), result.GetProperty("protocol").GetString()));
        JsonElement output = result.GetProperty("output");
        JsonElement cpu = output.GetProperty("titles")[0];
        JsonElement visual = cpu.GetProperty("visual");
        Assert.Equal(["icon", "progress", "description"], Properties(visual));
        Assert.Equal(("cpu", 24.5, "icon cpu, progress 24.5%"), (visual.GetProperty("icon").GetString(), visual.GetProperty("progress").GetDouble(), visual.GetProperty("description").GetString()));
        JsonElement format = cpu.GetProperty("format");
        Assert.Equal(("#123456", "#FF0000"), (format.GetProperty("color").GetProperty("light").GetString(), format.GetProperty("color").GetProperty("dark").GetString()));
        Assert.Equal(("Mono", 12.5, 9, false), (format.GetProperty("font").GetString(), format.GetProperty("size").GetDouble(), format.GetProperty("length").GetInt32(), format.GetProperty("trim").GetBoolean()));
        Assert.Equal("Tip", cpu.GetProperty("tooltip").GetString());
        Assert.Equal("3", output.GetProperty("titles")[1].GetProperty("visual").GetProperty("badge").GetString());
        Assert.False(output.GetProperty("titles")[1].GetProperty("showInDropdown").GetBoolean());
        Assert.Equal([1, 2.5, 100], output.GetProperty("titles")[2].GetProperty("visual").GetProperty("sparkline").EnumerateArray().Select(sample => sample.GetDouble()));
        JsonElement items = output.GetProperty("items");
        Assert.Equal("refresh", items[0].GetProperty("children")[0].GetProperty("action").GetProperty("type").GetString());
        Assert.Equal("separator", items[1].GetProperty("type").GetString());
        Assert.Equal(2, items[1].GetProperty("line").GetInt32());
        Assert.Equal("https://example.com/a%20b", items[2].GetProperty("action").GetProperty("url").GetString());
        Assert.Equal(["", "x y", "\"q\""], items[3].GetProperty("action").GetProperty("arguments").EnumerateArray().Select(argument => argument.GetString()));
        Assert.Equal(JsonValueKind.Null, items[3].GetProperty("action").GetProperty("terminal").ValueKind);
        Assert.All(items.EnumerateArray(), item => Assert.DoesNotContain("visual", Properties(item)));

        CliRun human = await ValidateAsync(Rich);
        Assert.Equal(0, human.ExitCode);
        foreach (string line in new[]
        {
            "Protocol: JSON, version 1", "Result: valid", "Titles: 3", "[1] CPU 24%", "visual: icon cpu, progress 24.5%", "color: #123456 (light), #FF0000 (dark)", "font: Mono", "size: 12.5", "length: 9", "trim: false",
            "tooltip: Tip", "visual: badge \"3\"", "visual: sparkline of 3 values (0 to 100): latest 100, lowest 1, highest 100", "----- (separator)", "- Child",
            "action: refresh this plugin (inert, not run)", "action: URL (inert, not opened): \"https://example.com/a%20b\"", "action: command (inert, not run)", "executable: \"C:\\\\a b.exe\"",
            "argument[0]: \"\"", "argument[1]: \"x y\"", "argument[2]: \"\\\"q\\\"\"",
        })
        {
            Assert.Contains(line, human.Output, StringComparison.Ordinal);
        }

        Assert.Contains(human.Output.Split('\n'), line => line.Trim() == "- Parent");
    }

    // --json selects the report. It neither selects nor changes the protocol of the input.
    [Theory]
    [InlineData("Title\n---\nItem\n", "Text")]
    [InlineData("{\"titles\":[{\"text\":\"Title\"}]}\n", "Text")]
    [InlineData("TRAYWISP-JSON/1\n{\"titles\":[{\"text\":\"Title\"}]}\n", "Json1")]
    public async Task TheReportFormatDoesNotSelectTheProtocol(string input, string protocol)
    {
        CliRun json = await ValidateAsync(input, "--json");
        Assert.Equal((0, protocol), (json.ExitCode, json.Json.GetProperty("result").GetProperty("protocol").GetString()));
        CliRun human = await ValidateAsync(input);
        Assert.Equal(0, human.ExitCode);
        Assert.Contains(protocol == "Json1" ? "Protocol: JSON, version 1" : "Protocol: text", human.Output, StringComparison.Ordinal);
    }

    // A text report has the fields it always had, and one more: the protocol.
    [Fact]
    public async Task TextReportsKeepTheirContract()
    {
        CliRun run = await ValidateAsync("Title | href=https://example.com/\n---\nItem | tooltip=t\n---\n", "--json");
        JsonElement result = run.Json.GetProperty("result");
        Assert.Equal(["schemaVersion", "command", "success", "exitCode", "result", "diagnostics"], Properties(run.Json));
        Assert.Equal(["input", "parseStatus", "protocol", "diagnosticsTruncated", "output"], Properties(result));
        Assert.Equal(["text", "displayText", "tooltip", "disabled", "checked", "action", "showInDropdown"], Properties(result.GetProperty("output").GetProperty("titles")[0]));
        Assert.Equal(["type", "line", "text", "displayText", "tooltip", "disabled", "checked", "action", "children"], Properties(result.GetProperty("output").GetProperty("items")[0]));
        Assert.Equal(["type", "line"], Properties(result.GetProperty("output").GetProperty("items")[1]));
    }

    [Theory]
    [InlineData("TRAYWISP-JSON/1\n{\"titles\":[}\n", "TW451", "Json1")]
    [InlineData("TRAYWISP-JSON/1\n", "TW451", "Json1")]
    [InlineData("TRAYWISP-JSON/1\nTitle\n---\nItem\n", "TW451", "Json1")]
    [InlineData("TRAYWISP-JSON/1\n{\"titles\":[],\"titles\":[]}\n", "TW454", "Json1")]
    [InlineData("TRAYWISP-JSON/1\n{\"titles\":[{\"text\":\"\\uD800\"}]}\n", "TW461", "Json1")]
    [InlineData("TRAYWISP-JSON/1\n{\"titles\":[{\"text\":\"x\",\"visual\":{\"icon\":\"nope\"}}]}\n", "TW460", "Json1")]
    [InlineData("TRAYWISP-JSON/1\n{\"titles\":[{\"text\":\"x\",\"action\":{\"type\":\"url\",\"url\":\"file:///C:/x\"}}]}\n", "TW440", "Json1")]
    [InlineData("TRAYWISP-JSON/2\n{}\n", "TW450", "Unsupported")]
    public async Task ARejectedDocumentIsInvalidOutput(string input, string code, string protocol)
    {
        CliRun run = await ValidateAsync(input, "--json");
        Assert.Equal(8, run.ExitCode);
        Assert.Equal([code], run.Codes);
        JsonElement result = run.Json.GetProperty("result");
        Assert.Equal(("Failed", protocol), (result.GetProperty("parseStatus").GetString(), result.GetProperty("protocol").GetString()));
        Assert.Equal(JsonValueKind.Null, result.GetProperty("output").ValueKind);
        CliRun human = await ValidateAsync(input);
        Assert.Equal(8, human.ExitCode);
        Assert.Contains("INVALID (rejected as a whole; nothing is shown)", human.Output, StringComparison.Ordinal);
        Assert.Contains(code, human.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TruncatedOverlongAndUndecodableInputIsNotParsedAsJson()
    {
        CliRun truncated = await ValidateAsync(Rich, "--truncated", "--json");
        Assert.Equal(8, truncated.ExitCode);
        Assert.Equal(["TW405"], truncated.Codes);
        Assert.Equal(("Failed", "Json1"), (truncated.Json.GetProperty("result").GetProperty("parseStatus").GetString(), truncated.Json.GetProperty("result").GetProperty("protocol").GetString()));

        CliRun tooLong = await ValidateAsync(Rich.PadRight(ValidateOutputCommand.MaxInputBytes + 1), "--json");
        Assert.Equal((8, "TW860"), (tooLong.ExitCode, Assert.Single(tooLong.Codes)));
        Assert.Equal(JsonValueKind.Null, tooLong.Json.GetProperty("result").GetProperty("protocol").ValueKind);
        CliRun atParserLimit = await ValidateAsync(Rich.PadRight(PluginOutputParser.MaxInputLength + 1), "--json");
        Assert.Equal((8, "TW400"), (atParserLimit.ExitCode, Assert.Single(atParserLimit.Codes)));

        byte[] damaged = Encoding.UTF8.GetBytes(Rich);
        damaged[^4] = 0xC3;
        CliRun undecodable = await ValidateAsync(damaged, "--json");
        Assert.Equal((8, "TW862"), (undecodable.ExitCode, Assert.Single(undecodable.Codes)));
        Assert.Equal(JsonValueKind.Null, undecodable.Json.GetProperty("result").GetProperty("protocol").ValueKind);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EncodingsWithAByteOrderMarkAreAccepted(bool littleEndian)
    {
        Encoding encoding = new UnicodeEncoding(bigEndian: !littleEndian, byteOrderMark: true);
        CliRun run = await ValidateAsync([.. encoding.GetPreamble(), .. encoding.GetBytes(Rich.Replace("\n", "\r\n", StringComparison.Ordinal))], "--json");
        Assert.Equal((0, "Json1"), (run.ExitCode, run.Json.GetProperty("result").GetProperty("protocol").GetString()));
        CliRun utf8 = await ValidateAsync([0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(Rich)], "--json");
        Assert.Equal((0, "Json1"), (utf8.ExitCode, utf8.Json.GetProperty("result").GetProperty("protocol").GetString()));
    }

    // Terminal controls, reordering and invisible characters of a document never reach the terminal.
    [Fact]
    public async Task UntrustedTextIsEscaped()
    {
        const string Evil =
            "TRAYWISP-JSON/1\n{\"titles\":[{\"text\":\"a\\u001B[31m\\u202Eb\\u200Bc\\r\\n[9] fake\",\"format\":{\"font\":\"f\\u00A0\\u3164\",\"tooltip\":\"t\\u0007\"},\"visual\":{\"badge\":\"x\\u200By\"},"
            + "\"action\":{\"type\":\"command\",\"executable\":\"C:\\\\a\\u00A0b.exe\",\"arguments\":[\"\\u3164\",\"line\\u200B\"]}}]}\n";
        CliRun human = await ValidateAsync(Evil);
        Assert.Equal(0, human.ExitCode);
        Assert.DoesNotContain(human.Output, c => c is '\u001B' or '\u202E' or '\u200B' or '\u00A0' or '\u3164' or '\r' or '\u0007');
        Assert.DoesNotContain(human.Output.Split('\n'), line => line.TrimStart().StartsWith("[9]", StringComparison.Ordinal));
        Assert.Contains("badge \"x\\u200By\"", human.Output, StringComparison.Ordinal);
        Assert.Contains("\\u3164", human.Output, StringComparison.Ordinal);
        CliRun json = await ValidateAsync(Evil, "--json");
        Assert.All(json.Output, c => Assert.True(c is '\n' or (>= ' ' and <= '~')));
        Assert.Equal("x\u200By", json.Json.GetProperty("result").GetProperty("output").GetProperty("titles")[0].GetProperty("visual").GetProperty("badge").GetString());
    }

    [Fact]
    public async Task ValidationRunsResolvesAndStoresNothing()
    {
        string marker = _env.MarkerPath("action");
        string[] before = _env.Snapshot();
        string document = JsonSerializer.Serialize(new { titles = new[] { new { text = "Go", action = new { type = "command", executable = _env.Helper, arguments = new[] { "--hold", "1", marker } } } } });
        foreach (string[] extra in new string[][] { [], ["--json"] })
        {
            CliRun run = await ValidateAsync("TRAYWISP-JSON/1\n" + document, extra);
            Assert.Equal(0, run.ExitCode);
        }

        await Task.Delay(300, CliTestEnvironment.Token);
        Assert.False(File.Exists(marker));
        Assert.Equal(before, _env.Snapshot());
        Assert.False(Directory.Exists(_env.Local));
        Assert.Equal(0, _env.ProcessStarts);
    }

    [Fact]
    public async Task TheHelpTellsTheProtocolFromTheReport()
    {
        CliRun help = await _env.RunAsync("validate-output", "--help");
        Assert.Equal(0, help.ExitCode);
        Assert.Contains(PluginOutputProtocol.JsonVersion1Marker, help.Output, StringComparison.Ordinal);
        Assert.Contains("--json selects the format of this report, not of the input.", help.Output, StringComparison.Ordinal);
        Assert.All(help.Output.Split('\n'), line => Assert.True(line.Length <= 132, line));
    }

    // run ------------------------------------------------------------------------------------------------------------------

    private Task<CliRun> RunAsync(string id, params string[] extra) => _env.RunAsync(["run", id, .. _env.Locations, .. _env.Interpreters, .. extra]);

    [Fact]
    public async Task ARunShowsADocumentLikeValidation()
    {
        string[] lines = Rich.TrimEnd().Split('\n');
        _env.Write("rich.ps1", "out " + lines[0], "out " + lines[1]);
        await _env.ApproveAsync("rich.ps1");
        CliRun run = await RunAsync("rich.ps1", "--json");
        Assert.Equal(0, run.ExitCode);
        JsonElement result = run.Json.GetProperty("result");
        Assert.Equal("Json1", result.GetProperty("outputProtocol").GetString());
        Assert.Equal("Published", result.GetProperty("publication").GetProperty("status").GetString());
        JsonElement validated = (await ValidateAsync(Rich, "--json")).Json.GetProperty("result").GetProperty("output");
        Assert.True(JsonElement.DeepEquals(validated, result.GetProperty("output")));
        CliRun human = await RunAsync("rich.ps1");
        Assert.Contains("Protocol: JSON, version 1", human.Output, StringComparison.Ordinal);
        Assert.Contains("visual: icon cpu, progress 24.5%", human.Output, StringComparison.Ordinal);

        // What was recorded is a summary: nothing of the document.
        string history = File.ReadAllText(_env.HistoryPath);
        Assert.DoesNotContain("CPU", history, StringComparison.Ordinal);
        Assert.DoesNotContain("example.com", history, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARejectedDocumentOfARunIsShownAndRecordedAsCodesOnly()
    {
        _env.Write("bad.ps1", "out TRAYWISP-JSON/1", "out {\"secretproperty\":\"secretvalue\"}");
        await _env.ApproveAsync("bad.ps1");
        CliRun run = await RunAsync("bad.ps1", "--json");
        Assert.Equal(8, run.ExitCode);
        Assert.Contains("TW455", run.Codes);
        JsonElement result = run.Json.GetProperty("result");
        Assert.Equal(("OutputParsingFailed", "Json1"), (result.GetProperty("execution").GetProperty("status").GetString(), result.GetProperty("outputProtocol").GetString()));
        Assert.Equal(JsonValueKind.Null, result.GetProperty("output").ValueKind);
        Assert.DoesNotContain("secret", run.Output, StringComparison.Ordinal);
        string history = File.ReadAllText(_env.HistoryPath);
        Assert.Contains("455", history, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", history, StringComparison.Ordinal);

        CliRun text = await RunAsync("bad.ps1");
        Assert.Contains("Output: none", text.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", text.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ATextRunReportsItsProtocolAndAnUnparsedRunReportsNone()
    {
        _env.Write("text.ps1", "out Title");
        await _env.ApproveAsync("text.ps1");
        JsonElement text = (await RunAsync("text.ps1", "--json")).Json.GetProperty("result");
        Assert.Equal("Text", text.GetProperty("outputProtocol").GetString());
        Assert.DoesNotContain("visual", Properties(text.GetProperty("output").GetProperty("titles")[0]));

        _env.Write("pending.ps1", "out TRAYWISP-JSON/1", "out {}");
        JsonElement pending = (await RunAsync("pending.ps1", "--json")).Json.GetProperty("result");
        Assert.Equal(JsonValueKind.Null, pending.GetProperty("outputProtocol").ValueKind);
    }
}
