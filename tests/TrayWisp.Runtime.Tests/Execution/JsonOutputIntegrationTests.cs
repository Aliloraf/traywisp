using System.Runtime.Versioning;
using System.Text;
using TrayWisp.Core.Execution;
using TrayWisp.Core.Output;
using TrayWisp.Core.Trust;
using TrayWisp.Runtime.Execution;
using TrayWisp.Runtime.Trust;
using Xunit;

namespace TrayWisp.Runtime.Tests.Execution;

// The JSON protocol through the real engine: processes, pipes, decoding and the dispatcher, with the controlled helper as the
// interpreter. Output is published only as a whole, and only for a run whose output would be published as text too.
[SupportedOSPlatform("windows")]
public sealed class JsonOutputIntegrationTests : IDisposable
{
    private const string Marker = "out TRAYWISP-JSON/1";
    private const string Document = "{\"titles\":[{\"text\":\"CPU 24%\",\"visual\":{\"icon\":\"cpu\",\"progress\":24}}],\"items\":[{\"type\":\"item\",\"text\":\"Refresh\",\"action\":{\"type\":\"refresh\"}}]}";

    private readonly ExecutionTestEnvironment _env = ExecutionTestEnvironment.Create();

    public void Dispose() => _env.Dispose();

    private async Task<PluginExecutionResult> RunAsync(params string[] instructions)
    {
        _env.Approved("a.ps1", instructions);
        return await _env.RunAsync(_env.Service(), "a.ps1", TimeSpan.FromSeconds(30));
    }

    private static string Hex(byte[] bytes) => "out-hex " + Convert.ToHexString(bytes);

    private static void AssertNothing(PluginExecutionResult result, PluginExecutionStatus status)
    {
        Assert.Equal(status, result.Status);
        Assert.Null(result.Output);
    }

    private static void AssertPublished(PluginExecutionResult result)
    {
        Assert.True(result.Status == PluginExecutionStatus.Succeeded, string.Join(" | ", result.OutputDiagnostics));
        Assert.Equal(OutputProtocol.Json1, result.OutputProtocol);
        Assert.Empty(result.OutputDiagnostics);
        OutputTitle title = Assert.Single(result.Output!.Titles);
        Assert.Equal(("CPU 24%", OutputIcon.Cpu, 24d), (title.Item.Text, title.Visual!.Icon, title.Visual.Progress));
        Assert.IsType<RefreshAction>(Assert.IsType<MenuItem>(Assert.Single(result.Output.Items)).Action);
        Assert.NotNull(result.Approval);
    }

    [Fact]
    public async Task AMarkedDocumentIsPublished() => AssertPublished(await RunAsync(Marker, "out " + Document));

    [Fact]
    public async Task CrlfAndSplitWritesAreTheSame()
    {
        byte[] bytes = Encoding.UTF8.GetBytes("TRAYWISP-JSON/1\r\n" + Document + "\r\n");
        AssertPublished(await RunAsync(Hex(bytes[..7]), Hex(bytes[7..16]), Hex(bytes[16..40]), Hex(bytes[40..])));
    }

    [Theory]
    [InlineData("EFBBBF", StandardOutputEncoding.Utf8WithBom)]
    [InlineData("FFFE", StandardOutputEncoding.Utf16LittleEndian)]
    [InlineData("FEFF", StandardOutputEncoding.Utf16BigEndian)]
    public async Task EncodingsAreThoseOfText(string mark, StandardOutputEncoding encoding)
    {
        string text = "TRAYWISP-JSON/1\n" + Document;
        byte[] bytes = encoding switch
        {
            StandardOutputEncoding.Utf16LittleEndian => Encoding.Unicode.GetBytes(text),
            StandardOutputEncoding.Utf16BigEndian => Encoding.BigEndianUnicode.GetBytes(text),
            _ => Encoding.UTF8.GetBytes(text),
        };
        PluginExecutionResult result = await RunAsync(Hex([.. Convert.FromHexString(mark), .. bytes]));
        Assert.Equal(encoding, result.StandardOutputEncoding);
        AssertPublished(result);
    }

    [Fact]
    public async Task TextIsPublishedAsBefore()
    {
        PluginExecutionResult result = await RunAsync("out Title", "out ---", "out {\"titles\":[]}");
        Assert.Equal(OutputProtocol.Text, result.OutputProtocol);
        Assert.Equal("Title", Assert.Single(result.Output!.Titles).Item.Text);
        PluginExecutionResult json = await RunAsync("out " + Document);
        Assert.Equal((PluginExecutionStatus.Succeeded, OutputProtocol.Text), (json.Status, json.OutputProtocol));
        Assert.Equal(Document, Assert.Single(json.Output!.Titles).Item.Text);
        Assert.Equal([OutputDiagnosticCode.JsonNotSupported], json.OutputDiagnostics.Select(d => d.Code));
    }

    [Theory]
    [InlineData("out {\"titles\":[{\"text\":\"x | refresh=true\"}", OutputDiagnosticCode.MalformedJson)]
    [InlineData("out Title", OutputDiagnosticCode.MalformedJson)]
    [InlineData("out {\"titles\":[{\"text\":\"a\"}],\"titles\":[]}", OutputDiagnosticCode.DuplicateProperty)]
    [InlineData("out {\"titles\":[{\"text\":\"a\",\"action\":{\"type\":\"refresh\",\"all\":true}}]}", OutputDiagnosticCode.UnknownProperty)]
    [InlineData("out {} {}", OutputDiagnosticCode.MalformedJson)]
    [InlineData("exit 0", OutputDiagnosticCode.MalformedJson)]
    public async Task ARejectedDocumentIsAFailedRunAndNeverText(string instruction, OutputDiagnosticCode code)
    {
        PluginExecutionResult result = await RunAsync(Marker, instruction);
        AssertNothing(result, PluginExecutionStatus.OutputParsingFailed);
        Assert.Equal(OutputProtocol.Json1, result.OutputProtocol);
        Assert.Equal(code, Assert.Single(result.OutputDiagnostics).Code);
        Assert.Contains(result.Diagnostics, d => d.Code == ExecutionDiagnosticCode.OutputParsingFailed);
    }

    [Fact]
    public async Task AnUnsupportedVersionIsAFailedRun()
    {
        PluginExecutionResult result = await RunAsync("out TRAYWISP-JSON/2", "out " + Document);
        AssertNothing(result, PluginExecutionStatus.OutputParsingFailed);
        Assert.Equal(OutputProtocol.Unsupported, result.OutputProtocol);
        Assert.Equal(OutputDiagnosticCode.UnsupportedProtocolVersion, Assert.Single(result.OutputDiagnostics).Code);
    }

    [Fact]
    public async Task ANonzeroExitAfterAValidDocumentPublishesNothing()
    {
        PluginExecutionResult result = await RunAsync(Marker, "out " + Document, "exit 3");
        AssertNothing(result, PluginExecutionStatus.NonZeroExitCode);
        Assert.True(result.StandardOutputComplete);
    }

    [Fact]
    public async Task ATimeoutAfterAValidDocumentPublishesNothing()
    {
        _env.Approved("a.ps1", Marker, "out " + Document, "sleep 120000");
        PluginExecutionResult result = await _env.RunAsync(_env.Service(), "a.ps1", TimeSpan.FromSeconds(2));
        AssertNothing(result, PluginExecutionStatus.TimedOut);
        Assert.Null(result.OutputProtocol);
        Assert.Equal([OutputDiagnosticCode.OutputTruncated], result.OutputDiagnostics.Select(d => d.Code));
    }

    [Fact]
    public async Task ACancellationAfterAValidDocumentPublishesNothing()
    {
        string marker = _env.MarkerPath("printed");
        _env.Approved("a.ps1", Marker, "out " + Document, $"write-file {marker}|x", "sleep 120000");
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ExecutionTestEnvironment.Token);
        Task<PluginExecutionResult> running = _env.RunAsync(_env.Service(), "a.ps1", PluginExecutionOptions.MaxTimeout, cancellation.Token);
        for (int i = 0; i < 3000 && !File.Exists(marker); i++)
        {
            await Task.Delay(10, ExecutionTestEnvironment.Token);
        }

        await cancellation.CancelAsync();
        AssertNothing(await running.WaitAsync(TimeSpan.FromSeconds(30), ExecutionTestEnvironment.Token), PluginExecutionStatus.Cancelled);
    }

    [Fact]
    public async Task AnOverflowAfterAValidDocumentPublishesNothing()
    {
        PluginExecutionResult result = await RunAsync(Marker, "out " + Document, $"out-fill {PluginExecutionService.MaxStandardOutputBytes}");
        AssertNothing(result, PluginExecutionStatus.OutputLimitExceeded);
        Assert.True(result.StandardOutputTruncated);
    }

    [Fact]
    public async Task InvalidEncodingInAValidDocumentPublishesNothing()
    {
        byte[] bytes = Encoding.UTF8.GetBytes("TRAYWISP-JSON/1\n{\"titles\":[{\"text\":\"a#b\"}]}");
        bytes[Array.IndexOf(bytes, (byte)'#')] = 0x82;
        PluginExecutionResult result = await RunAsync(Hex(bytes));
        AssertNothing(result, PluginExecutionStatus.OutputDecodingFailed);
        Assert.Null(result.OutputProtocol);
        Assert.Empty(result.OutputDiagnostics);
    }

    [Fact]
    public async Task EscapedUnpairedSurrogatesPublishNothing()
    {
        PluginExecutionResult result = await RunAsync(Marker, "out {\"titles\":[{\"text\":\"a\\uD83D\"}]}");
        AssertNothing(result, PluginExecutionStatus.OutputParsingFailed);
        Assert.Equal(OutputDiagnosticCode.InvalidUnicode, Assert.Single(result.OutputDiagnostics).Code);
    }

    [Fact]
    public async Task StandardErrorIsNoPartOfTheDocument()
    {
        PluginExecutionResult result = await RunAsync("err warning: not JSON", Marker, "err {\"titles\":", "out " + Document, "err trailing");
        AssertPublished(result);
        Assert.Contains("warning: not JSON", result.StandardError, StringComparison.Ordinal);

        // And standard error alone is no output, however valid.
        PluginExecutionResult none = await RunAsync("err TRAYWISP-JSON/1", "err " + Document);
        Assert.Equal((PluginExecutionStatus.Succeeded, OutputProtocol.Text), (none.Status, none.OutputProtocol));
        Assert.Empty(none.Output!.Titles);
    }

    [Fact]
    public async Task AnUnconfirmedCleanupPublishesNothing()
    {
        _env.Approved("a.ps1", Marker, "out " + Document);
        var hooks = new ExecutionTestHooks { StandardOutputRead = _ => throw new IOException("injected"), CleanupGracePeriod = TimeSpan.FromMilliseconds(200) };
        PluginExecutionResult result = await _env.RunAsync(_env.Service(hooks: hooks), "a.ps1", TimeSpan.FromSeconds(30));
        AssertNothing(result, PluginExecutionStatus.CleanupIncomplete);
        Assert.Null(result.OutputProtocol);
    }

    [Fact]
    public async Task WithoutApprovalNothingIsRunOrParsed()
    {
        _env.Trust.Write("a.ps1", Marker + "\nout " + Document + "\n");
        PluginExecutionResult result = await _env.RunAsync(_env.Service(), "a.ps1", TimeSpan.FromSeconds(30));
        AssertNothing(result, PluginExecutionStatus.TrustDenied);
        Assert.Equal(0, _env.ProcessStarts);
        Assert.Null(result.OutputProtocol);

        // Changed after the approval, only in what it prints.
        _env.Approved("b.ps1", Marker, "out " + Document);
        _env.Trust.Write("b.ps1", Marker + "\nout " + Document.Replace("24", "25", StringComparison.Ordinal) + "\n");
        AssertNothing(await _env.RunAsync(_env.Service(), "b.ps1", TimeSpan.FromSeconds(30)), PluginExecutionStatus.TrustDenied);
        Assert.Equal(0, _env.ProcessStarts);
    }

    [Fact]
    public async Task ActionsOfADocumentStayInert()
    {
        string marker = _env.MarkerPath("action");
        string json = System.Text.Json.JsonSerializer.Serialize(new
        {
            titles = new[] { new { text = "Run", action = new { type = "command", executable = _env.Helper, arguments = new[] { "--hold", "1", marker }, refreshAfter = true } } },
        });
        PluginExecutionResult result = await RunAsync(Marker, "out " + json);
        CommandAction command = Assert.IsType<CommandAction>(Assert.Single(result.Output!.Titles).Item.Action);
        Assert.Equal(_env.Helper, command.Executable);
        Assert.Equal(["--hold", "1", marker], command.Arguments);
        Assert.Equal(1, _env.ProcessStarts);
        Assert.False(File.Exists(marker));
    }
}
