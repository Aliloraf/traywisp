using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json;
using TrayWisp.Core.Execution;
using TrayWisp.Core.Output;
using TrayWisp.Core.Plugins;
using TrayWisp.Core.Trust;
using TrayWisp.Runtime.Execution;
using TrayWisp.Runtime.Scheduling;
using Xunit;

namespace TrayWisp.Runtime.Tests.Execution;

// Command actions in the engine, with real processes: the controlled helper program is the action's executable (outside the
// plugin root), and its last argument names an instruction file. Every process start is observed through the execution
// test hooks, so "nothing was started" is verified, not inferred from a status.
[SupportedOSPlatform("windows")]
public sealed class CommandActionExecutionTests : IDisposable
{
    private readonly ExecutionTestEnvironment _env = ExecutionTestEnvironment.Create();

    public void Dispose() => _env.Dispose();

    private static CancellationToken Token => ExecutionTestEnvironment.Token;

    // An approved plugin (its own content is irrelevant here: the action's program is the helper, not the plugin).
    private PluginApproval Approved() => _env.Approved("p.ps1", "out ok");

    private string Script(string name, params string[] instructions)
    {
        string path = Path.Combine(_env.Trust.Base, name + ".txt");
        File.WriteAllText(path, string.Join("\n", instructions) + "\n");
        return path;
    }

    // A command action parsed from plugin output, as the scheduler would receive it.
    internal static CommandAction Command(string executable, IEnumerable<string> arguments, string extra = "")
    {
        string parameters = string.Join(' ', arguments.Select((argument, index) => $"param{index + 1}=\"{argument.Replace("\"", "\"\"", StringComparison.Ordinal)}\""));
        PluginOutputParseResult parsed = PluginOutputParser.Parse($"Run | shell=\"{executable}\" {parameters} {extra}\n");
        Assert.Equal(OutputParseStatus.Complete, parsed.Status);
        return Assert.IsType<CommandAction>(Assert.IsType<MenuItem>(parsed.Output.Titles[0].Item).Action);
    }

    private Task<CommandActionOutcome> RunAsync(PluginExecutionService service, PluginApprovalIdentity expected, CommandAction action, TimeSpan? timeout = null, CancellationToken? token = null) =>
        service.RunCommandActionAsync(_env.Root, PluginId.Create("p.ps1"), expected, action, timeout ?? TimeSpan.FromSeconds(30), token ?? Token);

    private void AssertNothingStarted(CommandActionOutcome outcome, CommandActionStatus status)
    {
        Assert.Equal(status, outcome.Status);
        Assert.Equal(ProcessCleanupStatus.NotStarted, outcome.Cleanup.Status);
        Assert.Equal(0, _env.ProcessStarts);
    }

    [Fact]
    public async Task TheValidatedExecutableIsLaunchedDirectlyWithTheExactArguments()
    {
        PluginApproval approval = Approved();
        string report = Path.Combine(_env.Trust.Base, "report.json");
        string script = Script("report", $"report-to {report}");
        string[] arguments = ["", "a b", "say \"hi\"", "& | < > ^ %PATH% !x! $env:USERNAME `n ;", @"C:\trailing\", "--", "-x", script];
        ProcessStartInfo? started = null;
        PluginExecutionService service = _env.Service(hooks: new ExecutionTestHooks { BeforeProcessStart = info => started = info });

        CommandActionOutcome outcome = await RunAsync(service, approval.Identity, Command(_env.Helper, arguments));

        Assert.Equal(CommandActionStatus.Succeeded, outcome.Status);
        Assert.Equal(0, outcome.ExitCode);
        Assert.Equal(ProcessCleanupStatus.Exited, outcome.Cleanup.Status);
        Assert.Equal(1, _env.ProcessStarts);
        Assert.Equal(PluginTrustStatus.Approved, outcome.TrustStatus);
        Assert.Equal(_env.Helper, outcome.ExecutablePath);

        // Exactly the validated path, no shell, every argument separate, closed standard input, no window.
        Assert.NotNull(started);
        Assert.Equal(_env.Helper, started.FileName);
        Assert.False(started.UseShellExecute);
        Assert.Equal(arguments, started.ArgumentList);
        Assert.Empty(started.Arguments);
        Assert.True(started.RedirectStandardInput && started.RedirectStandardOutput && started.RedirectStandardError && started.CreateNoWindow);
        Assert.Equal(Path.GetDirectoryName(_env.Helper), started.WorkingDirectory);

        // What the program received.
        JsonElement received = JsonDocument.Parse(File.ReadAllText(report)).RootElement;
        Assert.Equal(arguments, received.GetProperty("args").EnumerateArray().Select(element => element.GetString()));
        Assert.Equal(0, received.GetProperty("stdin").GetInt64());
        Assert.Equal(Path.GetDirectoryName(_env.Helper), received.GetProperty("cwd").GetString()!.TrimEnd('\\'));
    }

    [Fact]
    public async Task TheChildEnvironmentIsFilteredLikePluginRuns()
    {
        PluginApproval approval = Approved();
        string report = Path.Combine(_env.Trust.Base, "env.json");
        string script = Script("env", $"report-to {report}|PYTHONPATH|NODE_OPTIONS|DOTNET_STARTUP_HOOKS|KEEP_ME|PSExecutionPolicyPreference");
        var environment = new Dictionary<string, string>
        {
            ["SystemRoot"] = Environment.GetEnvironmentVariable("SystemRoot")!,
            ["PYTHONPATH"] = @"C:\evil",
            ["NODE_OPTIONS"] = "--require evil",
            ["DOTNET_STARTUP_HOOKS"] = @"C:\evil.dll",
            ["KEEP_ME"] = "kept",
            ["PSExecutionPolicyPreference"] = "Restricted",
        };

        CommandActionOutcome outcome = await RunAsync(_env.Service(hooks: new ExecutionTestHooks { BaseEnvironment = environment }), approval.Identity, Command(_env.Helper, [script]));

        Assert.Equal(CommandActionStatus.Succeeded, outcome.Status);
        JsonElement env = JsonDocument.Parse(File.ReadAllText(report)).RootElement.GetProperty("env");
        Assert.Equal(JsonValueKind.Null, env.GetProperty("PYTHONPATH").ValueKind);
        Assert.Equal(JsonValueKind.Null, env.GetProperty("NODE_OPTIONS").ValueKind);
        Assert.Equal(JsonValueKind.Null, env.GetProperty("DOTNET_STARTUP_HOOKS").ValueKind);
        Assert.Equal("kept", env.GetProperty("KEEP_ME").GetString());
        Assert.Equal("Restricted", env.GetProperty("PSExecutionPolicyPreference").GetString());
    }

    [Fact]
    public async Task ANonZeroExitIsReported()
    {
        PluginApproval approval = Approved();
        CommandActionOutcome outcome = await RunAsync(_env.Service(), approval.Identity, Command(_env.Helper, [Script("exit", "exit 3")]));
        Assert.Equal((CommandActionStatus.NonZeroExitCode, 3), (outcome.Status, outcome.ExitCode));
        Assert.Equal(ProcessCleanupStatus.Exited, outcome.Cleanup.Status);
    }

    [Fact]
    public async Task ATimeoutTerminatesTheProgram()
    {
        PluginApproval approval = Approved();
        var watch = Stopwatch.StartNew();
        CommandActionOutcome outcome = await RunAsync(_env.Service(), approval.Identity, Command(_env.Helper, [Script("sleep", "sleep 20000")]), TimeSpan.FromSeconds(1));
        Assert.Equal(CommandActionStatus.TimedOut, outcome.Status);
        Assert.Equal(ProcessCleanupStatus.Terminated, outcome.Cleanup.Status);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(15));
        Assert.Contains(outcome.Diagnostics, diagnostic => diagnostic.Code == ExecutionDiagnosticCode.TimedOut);
    }

    [Fact]
    public async Task CancellationTerminatesTheProgramOrPreventsItsStart()
    {
        PluginApproval approval = Approved();
        string marker = _env.MarkerPath("started");
        using var cancellation = new CancellationTokenSource();
        Task<CommandActionOutcome> running = RunAsync(_env.Service(), approval.Identity, Command(_env.Helper, [Script("wait", $"write-file {marker}|x", "sleep 20000")]), token: cancellation.Token);
        var watch = Stopwatch.StartNew();
        while (!File.Exists(marker))
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(15), "The program did not start.");
            await Task.Delay(10, Token);
        }

        await cancellation.CancelAsync();
        CommandActionOutcome outcome = await running;
        Assert.Equal((CommandActionStatus.Cancelled, ProcessCleanupStatus.Terminated), (outcome.Status, outcome.Cleanup.Status));

        CommandActionOutcome before = await RunAsync(_env.Service(), approval.Identity, Command(_env.Helper, [Script("never", "exit 0")]), token: cancellation.Token);
        Assert.Equal((CommandActionStatus.Cancelled, ProcessCleanupStatus.NotStarted), (before.Status, before.Cleanup.Status));
        Assert.Equal(1, _env.ProcessStarts);
    }

    [Fact]
    public async Task DescendantsLeftBehindAreTerminatedAndConfirmed()
    {
        PluginApproval approval = Approved();
        string pid = _env.PidFile("descendant");
        CommandActionOutcome outcome = await RunAsync(_env.Service(), approval.Identity, Command(_env.Helper, [Script("spawn", $"spawn-releaser {pid}|20000", "exit 0")]));
        Assert.Equal(CommandActionStatus.Succeeded, outcome.Status);
        Assert.Equal(ProcessCleanupStatus.DescendantsTerminated, outcome.Cleanup.Status);
        ExecutionTestEnvironment.AssertExited(pid);
    }

    [Fact]
    public async Task AnUnconfirmedCleanupIsReportedAsIncomplete()
    {
        PluginApproval approval = Approved();
        var hooks = new ExecutionTestHooks { SuppressTermination = true, CleanupGracePeriod = TimeSpan.FromMilliseconds(200) };
        CommandActionOutcome outcome = await RunAsync(_env.Service(hooks: hooks), approval.Identity, Command(_env.Helper, [Script("stuck", "sleep 20000")]), TimeSpan.FromSeconds(1));
        Assert.Equal(CommandActionStatus.CleanupIncomplete, outcome.Status);
        Assert.Equal(ProcessCleanupStatus.Incomplete, outcome.Cleanup.Status);
        Assert.Contains(outcome.Diagnostics, diagnostic => diagnostic.Code == ExecutionDiagnosticCode.CleanupIncomplete);
    }

    [Fact]
    public async Task OutputBeyondTheCaptureLimitTerminatesTheProgram()
    {
        PluginApproval approval = Approved();
        CommandActionOutcome outcome = await RunAsync(_env.Service(), approval.Identity, Command(_env.Helper, [Script("flood", $"out-fill {PluginExecutionService.MaxStandardOutputBytes + 1024}", "sleep 20000")]));
        Assert.Equal(CommandActionStatus.Failed, outcome.Status);
        Assert.Equal(ProcessCleanupStatus.Terminated, outcome.Cleanup.Status);
    }

    [Fact]
    public async Task CommandOutputIsNeverParsedOrActedOn()
    {
        PluginApproval approval = Approved();
        string marker = _env.MarkerPath("recursive");
        string inner = Script("inner", $"write-file {marker}|x");
        string outer = Script("outer", $"out Again | shell=\"{_env.Helper}\" param1=\"{inner}\"", $"out Open | href=https://example.com/", "out ---", "out x | refresh=true");
        CommandActionOutcome outcome = await RunAsync(_env.Service(), approval.Identity, Command(_env.Helper, [outer]));
        Assert.Equal(CommandActionStatus.Succeeded, outcome.Status);
        Assert.Equal(1, _env.ProcessStarts);
        Assert.False(File.Exists(marker));
        Assert.DoesNotContain(typeof(CommandActionResult).GetProperties(), property => property.PropertyType == typeof(PluginOutput) || property.Name.Contains("Output", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheLeaseHoldsThePluginFileWhileTheProgramRuns()
    {
        PluginApproval approval = Approved();
        string marker = _env.MarkerPath("holding");
        string plugin = _env.Trust.PluginPath("p.ps1");
        Task<CommandActionOutcome> running = RunAsync(_env.Service(), approval.Identity, Command(_env.Helper, [Script("hold", $"write-file {marker}|x", "sleep 1500")]));
        var watch = Stopwatch.StartNew();
        while (!File.Exists(marker))
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(15), "The program did not start.");
            await Task.Delay(10, Token);
        }

        Assert.Throws<IOException>(() => File.WriteAllText(plugin, "changed"));
        Assert.Equal(CommandActionStatus.Succeeded, (await running).Status);
        using var released = new FileStream(plugin, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    [Fact]
    public async Task UnsupportedExecutablesAreRefusedBeforeAnythingStarts()
    {
        PluginApproval approval = Approved();
        PluginExecutionService service = _env.Service();
        string script = Script("unused", "exit 0");

        string bat = Path.Combine(_env.Trust.Base, "tool.bat");
        File.WriteAllText(bat, "@echo off\r\n");
        string fake = Path.Combine(_env.Trust.Base, "notaprogram.exe");
        File.WriteAllText(fake, "echo this is text\r\n");
        string inRoot = Path.Combine(_env.Root, "tools", "helper.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(inRoot)!);
        File.Copy(_env.Helper, inRoot);
        string missing = Path.Combine(_env.Trust.Base, "missing.exe");

        AssertNothingStarted(await RunAsync(service, approval.Identity, Command("TrayWisp.TestHelper.exe", [script])), CommandActionStatus.UnsupportedTarget);
        AssertNothingStarted(await RunAsync(service, approval.Identity, Command("cmd", ["/c", "exit"])), CommandActionStatus.UnsupportedTarget);
        AssertNothingStarted(await RunAsync(service, approval.Identity, Command(bat, [script])), CommandActionStatus.UnsupportedTarget);
        CommandActionOutcome text = await RunAsync(service, approval.Identity, Command(fake, [script]));
        AssertNothingStarted(text, CommandActionStatus.UnsupportedTarget);
        Assert.Contains("portable executable", text.Problem, StringComparison.Ordinal);
        CommandActionOutcome local = await RunAsync(service, approval.Identity, Command(inRoot, [script]));
        AssertNothingStarted(local, CommandActionStatus.UnsupportedTarget);
        Assert.Contains("inside the plugin root", local.Problem, StringComparison.Ordinal);
        CommandActionOutcome absent = await RunAsync(service, approval.Identity, Command(missing, [script]));
        AssertNothingStarted(absent, CommandActionStatus.UnsupportedTarget);
        Assert.Contains("does not exist", absent.Problem, StringComparison.Ordinal);
        AssertNothingStarted(await RunAsync(service, approval.Identity, Command(_env.Helper, [script], "terminal=true")), CommandActionStatus.UnsupportedTerminal);

        // terminal=false is the background behavior that is implemented.
        Assert.Equal(CommandActionStatus.Succeeded, (await RunAsync(service, approval.Identity, Command(_env.Helper, [script], "terminal=false"))).Status);
    }

    [Fact]
    public async Task NoLaunchAfterTheApprovalWasRevokedReplacedOrInvalidated()
    {
        PluginApproval first = Approved();
        PluginExecutionService service = _env.Service();
        string marker = _env.MarkerPath("never");
        CommandAction action = Command(_env.Helper, [Script("marker", $"write-file {marker}|x")]);

        _env.TrustService.Revoke(_env.Root, PluginId.Create("p.ps1"), Token);
        CommandActionOutcome revoked = await RunAsync(service, first.Identity, action);
        AssertNothingStarted(revoked, CommandActionStatus.TrustDenied);
        Assert.Equal(PluginTrustStatus.StaleApproval, revoked.TrustStatus);

        PluginApproval second = _env.Trust.Approve(_env.TrustService, "p.ps1");
        Assert.NotEqual(first.Identity, second.Identity);
        AssertNothingStarted(await RunAsync(service, first.Identity, action), CommandActionStatus.TrustDenied);

        _env.Write("p.ps1", "out changed");
        CommandActionOutcome changed = await RunAsync(service, second.Identity, action);
        AssertNothingStarted(changed, CommandActionStatus.TrustDenied);
        Assert.Equal(PluginTrustStatus.ContentChanged, changed.TrustStatus);
        Assert.False(File.Exists(marker));
    }
}
