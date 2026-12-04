using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using System.Text.Json;
using TrayWisp.Core.Execution;
using TrayWisp.Core.Plugins;
using TrayWisp.Core.Trust;
using TrayWisp.Runtime.Execution;
using TrayWisp.Runtime.Tests.Plugins;
using TrayWisp.Runtime.Tests.Trust;
using TrayWisp.Runtime.Trust;
using Xunit;
using Xunit.Sdk;

namespace TrayWisp.Runtime.Tests.Execution;

// Every launch is authorized by a fresh authoritative trust check, and nothing that is denied starts a process.
// Denials are verified through the process-start hook and a marker file the plugin would create, not only through
// the returned status.
[SupportedOSPlatform("windows")]
public sealed class ExecutionAuthorizationTests : IDisposable
{
    // From the call of RunAsync until the controlled helper shows that it is running. Everything before the helper's first
    // instruction counts (scheduling of the run, interpreter resolution, the trust check, process creation), on a machine
    // that may be running several test processes at once.
    private static readonly TimeSpan StartupDeadline = TimeSpan.FromSeconds(60);

    // How long the helper waits to be released, counted from its own start, and therefore independent of the startup
    // deadline. It covers noticing the startup and the assertions made meanwhile.
    private const int HelperWaitMilliseconds = 60_000;

    // Counted from the process start. Longer than the helper's own wait, so a helper that is never released reports it
    // (exit 98) instead of being terminated as timed out.
    private static readonly TimeSpan HelperRunTimeout = TimeSpan.FromSeconds(90);

    private readonly ExecutionTestEnvironment _env = ExecutionTestEnvironment.Create();

    public void Dispose() => _env.Dispose();

    private string[] MarkerScript(string name) => [$"write-file {_env.MarkerPath(name)}|ran", "out ok"];

    private void AssertNotStarted(PluginExecutionResult result, string marker, PluginExecutionStatus status = PluginExecutionStatus.TrustDenied, bool authorized = false)
    {
        Assert.Equal(status, result.Status);
        Assert.Equal(0, _env.ProcessStarts);
        Assert.False(File.Exists(_env.MarkerPath(marker)));
        Assert.Null(result.Output);
        Assert.Equal(authorized, result.Approval is not null);
        Assert.Equal(authorized, result.ValidatedFilePath is not null);
        Assert.Null(result.StartedAtUtc);
        Assert.Null(result.ExitCode);
        Assert.Equal(ProcessCleanupStatus.NotStarted, result.Cleanup.Status);
        Assert.Equal(TimeSpan.Zero, result.Elapsed);
    }

    [Fact]
    public async Task APendingPluginDoesNotRun()
    {
        _env.Write("a.ps1", MarkerScript("a"));

        PluginExecutionResult result = await _env.RunAsync(_env.Service(), "a.ps1");

        AssertNotStarted(result, "a");
        Assert.Equal(PluginTrustStatus.PendingApproval, result.TrustStatus);
        Assert.Contains(result.TrustDiagnostics, d => d.Code == TrustDiagnosticCode.ApprovalPending);
        Assert.Contains(result.Diagnostics, d => d.Code == ExecutionDiagnosticCode.TrustDenied);
    }

    [Fact]
    public async Task AnApprovedPluginRunsUnderItsApprovalIdentity()
    {
        PluginApproval approval = _env.Approved("a.ps1", MarkerScript("a"));

        PluginExecutionResult result = await _env.RunAsync(_env.Service(), "a.ps1");

        Assert.Equal(PluginExecutionStatus.Succeeded, result.Status);
        Assert.Equal(1, _env.ProcessStarts);
        Assert.True(File.Exists(_env.MarkerPath("a")));
        Assert.Equal(approval.Identity, result.Approval);
        Assert.Equal(PluginTrustStatus.Approved, result.TrustStatus);
        Assert.Empty(result.TrustDiagnostics);
        Assert.Equal("ok", Assert.Single(result.Output!.Titles).Item.Text);
        Assert.Equal(_env.Trust.PluginPath("a.ps1"), result.ValidatedFilePath);
    }

    [Fact]
    public async Task AModifiedPluginDoesNotRunAndLosesItsApproval()
    {
        _env.Approved("a.ps1", MarkerScript("a"));
        _env.Write("a.ps1", [.. MarkerScript("a"), "out changed"]);

        PluginExecutionResult result = await _env.RunAsync(_env.Service(), "a.ps1");

        AssertNotStarted(result, "a");
        Assert.Equal(PluginTrustStatus.ContentChanged, result.TrustStatus);
        Assert.Contains(result.TrustDiagnostics, d => d.Code == TrustDiagnosticCode.ContentChanged);
        Assert.Equal(PluginTrustStatus.PendingApproval, _env.Trust.Check(_env.TrustService, "a.ps1").Status);
    }

    [Fact]
    public async Task ARevokedPluginDoesNotRun()
    {
        _env.Approved("a.ps1", MarkerScript("a"));
        Assert.Equal(PluginRevocationStatus.Revoked, _env.TrustService.Revoke(_env.Root, PluginId.Create("a.ps1"), ExecutionTestEnvironment.Token).Status);

        AssertNotStarted(await _env.RunAsync(_env.Service(), "a.ps1"), "a");
    }

    [Fact]
    public async Task ACorruptTrustStoreDeniesEveryPlugin()
    {
        _env.Approved("a.ps1", MarkerScript("a"));
        File.WriteAllText(_env.Trust.StorePath, "{ not json");

        PluginExecutionResult result = await _env.RunAsync(_env.Service(), "a.ps1");

        AssertNotStarted(result, "a");
        Assert.Equal(PluginTrustStatus.StoreUnavailable, result.TrustStatus);
        Assert.Contains(result.TrustDiagnostics, d => d.Code == TrustDiagnosticCode.StoreInvalid);
    }

    [Fact]
    public async Task ALockedTrustStoreDeniesThePlugin()
    {
        _env.Approved("a.ps1", MarkerScript("a"));
        PluginTrustService impatient = _env.Trust.Service(new PluginTrustOptions { LockTimeout = TimeSpan.Zero });
        using var holder = new FileStream(_env.Trust.StorePath + ".lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        PluginExecutionResult result = await _env.RunAsync(_env.Service(trust: impatient), "a.ps1");

        AssertNotStarted(result, "a");
        Assert.Contains(result.TrustDiagnostics, d => d.Code == TrustDiagnosticCode.StoreLockTimeout);
    }

    [Fact]
    public async Task AnUnsavedInvalidationKeepsDenyingEvenAfterTheApprovedBytesReturn()
    {
        string[] original = MarkerScript("a");
        _env.Approved("a.ps1", original);
        _env.Write("a.ps1", [.. original, "out changed"]);
        File.SetAttributes(_env.Trust.StorePath, FileAttributes.ReadOnly);
        _env.Trust.OnDispose(() => File.SetAttributes(_env.Trust.StorePath, FileAttributes.Normal));
        PluginExecutionService service = _env.Service();

        PluginExecutionResult changed = await _env.RunAsync(service, "a.ps1");
        _env.Write("a.ps1", original);
        PluginExecutionResult restored = await _env.RunAsync(service, "a.ps1");

        AssertNotStarted(changed, "a");
        AssertNotStarted(restored, "a");
        Assert.Contains(changed.TrustDiagnostics, d => d.Code == TrustDiagnosticCode.InvalidationNotPersisted);
        Assert.Equal(PluginTrustStatus.ContentChanged, restored.TrustStatus);
    }

    [Fact]
    public async Task OutputIsTiedToTheProducingApprovalAndBecomesStaleAfterReapproval()
    {
        PluginApproval first = _env.Approved("a.ps1", "out menu");
        PluginExecutionService service = _env.Service();
        PluginExecutionResult before = await _env.RunAsync(service, "a.ps1");

        _env.TrustService.Revoke(_env.Root, PluginId.Create("a.ps1"), ExecutionTestEnvironment.Token);
        PluginApproval second = _env.Trust.Approve(_env.TrustService, "a.ps1");
        PluginExecutionResult after = await _env.RunAsync(service, "a.ps1");

        Assert.Equal(first.Identity, before.Approval);
        Assert.Equal(second.Identity, after.Approval);
        Assert.NotEqual(before.Approval, after.Approval);
        Assert.Equal(PluginTrustStatus.StaleApproval, _env.TrustService.CheckTrust(before.Approval!, ExecutionTestEnvironment.Token).Status);
        Assert.Equal(PluginTrustStatus.Approved, _env.TrustService.CheckTrust(after.Approval!, ExecutionTestEnvironment.Token).Status);
    }

    [Theory]
    [InlineData("tool.sh")]
    [InlineData("tool.bat")]
    [InlineData("tool.cmd")]
    public async Task UnsupportedLanguagesNeverStartAnything(string plugin)
    {
        _env.Approved(plugin, MarkerScript("a"));

        PluginExecutionResult result = await _env.RunAsync(_env.Service(), plugin);

        AssertNotStarted(result, "a", PluginExecutionStatus.UnsupportedLanguage);
        Assert.Contains(result.Diagnostics, d => d.Code == ExecutionDiagnosticCode.UnsupportedLanguage);
        Assert.Null(result.Interpreter);
    }

    [Fact]
    public async Task AnInvalidConfiguredInterpreterStartsNothing()
    {
        _env.Approved("a.py", MarkerScript("a"));
        var options = new PluginExecutionOptions { PythonPath = Path.Combine(_env.Trust.Base, "missing", "python.exe") };

        PluginExecutionResult result = await _env.RunAsync(_env.Service(options), "a.py");

        AssertNotStarted(result, "a", PluginExecutionStatus.InterpreterConfigurationInvalid);
        Assert.Null(result.TrustStatus);
    }

    [Fact]
    public async Task AnUnavailableInterpreterStartsNothing()
    {
        _env.Approved("a.js", MarkerScript("a"));
        var hooks = new ExecutionTestHooks { SearchLocations = new InterpreterSearchLocations(PathVariable: string.Empty, ProgramFiles: null, SystemDirectory: null) };

        PluginExecutionResult result = await _env.RunAsync(_env.Service(PluginExecutionOptions.Default, hooks), "a.js");

        AssertNotStarted(result, "a", PluginExecutionStatus.InterpreterUnavailable);
        Assert.Contains(result.Diagnostics, d => d.Code == ExecutionDiagnosticCode.InterpreterNotFound);
    }

    [Fact]
    public async Task AFakeInterpreterInsideThePluginRootIsNeverUsed()
    {
        _env.Approved("a.py", MarkerScript("a"));
        string local = Path.Combine(_env.Root, "python.exe");
        File.Copy(_env.Helper, local);
        var hooks = new ExecutionTestHooks { SearchLocations = new InterpreterSearchLocations(_env.Root, null, null) };

        PluginExecutionResult result = await _env.RunAsync(_env.Service(PluginExecutionOptions.Default, hooks), "a.py");

        AssertNotStarted(result, "a", PluginExecutionStatus.InterpreterUnavailable);
    }

    [Fact]
    public async Task CancellationBeforeTheRunStartsNothing()
    {
        _env.Approved("a.ps1", MarkerScript("a"));
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        PluginExecutionResult result = await _env.RunAsync(_env.Service(), "a.ps1", token: cancelled.Token);

        AssertNotStarted(result, "a", PluginExecutionStatus.Cancelled);
        Assert.True(result.Cancelled);
    }

    [Fact]
    public async Task CancellationDuringTheTrustCheckStartsNothingAndReleasesTheStore()
    {
        _env.Approved("a.ps1", MarkerScript("a"));
        using var cancellation = new CancellationTokenSource();
        PluginTrustService trust = _env.Trust.Service(hooks: new TrustTestHooks { StoreLocked = cancellation.Cancel });

        PluginExecutionResult result = await _env.RunAsync(_env.Service(trust: trust), "a.ps1", token: cancellation.Token);

        AssertNotStarted(result, "a", PluginExecutionStatus.Cancelled);
        _env.Trust.AssertStoreDirectoryReleased();
        AssertFileReleased(_env.Trust.PluginPath("a.ps1"));
    }

    [Fact]
    public async Task CancellationImmediatelyBeforeTheLaunchStartsNothingAndReleasesTheLease()
    {
        _env.Approved("a.ps1", MarkerScript("a"));
        using var cancellation = new CancellationTokenSource();
        var hooks = new ExecutionTestHooks { BeforeProcessStart = _ => cancellation.Cancel() };

        PluginExecutionResult result = await _env.RunAsync(_env.Service(hooks: hooks), "a.ps1", token: cancellation.Token);

        // The run had been authorized, and is reported with that approval, but nothing was started.
        AssertNotStarted(result, "a", PluginExecutionStatus.Cancelled, authorized: true);
        AssertFileReleased(_env.Trust.PluginPath("a.ps1"));
    }

    [Fact]
    public async Task TheLaunchedPathIsTheValidatedOnDiskSpelling()
    {
        _env.Trust.Write(@"Work Dir\Clock.PS1", "report\n");
        _env.Trust.Approve(_env.TrustService, "work dir/clock.ps1");

        PluginExecutionResult result = await _env.RunAsync(_env.Service(), "WORK DIR/CLOCK.ps1");
        JsonElement report = ExecutionTestEnvironment.Report(result);

        string expected = _env.Trust.PluginPath(@"Work Dir\Clock.PS1");
        Assert.Equal(expected, result.ValidatedFilePath);
        Assert.Equal(expected, report.GetProperty("args").EnumerateArray().Last().GetString());
        Assert.Equal(Path.GetDirectoryName(expected), report.GetProperty("cwd").GetString());
    }

    [Fact]
    public async Task AHiddenCaseVariantIsNeverLaunched()
    {
        string directory = Directory.CreateDirectory(Path.Combine(_env.Root, "cs")).FullName;
        Assert.SkipUnless(TemporaryDirectory.TryMakeCaseSensitive(directory), "Case-sensitive directories need the Windows Subsystem for Linux optional component.");
        _env.Write("cs/clock.ps1", "report");
        string hidden = _env.Write("cs/CLOCK.ps1", $"write-file {_env.MarkerPath("hidden")}|ran", "report");
        File.SetAttributes(hidden, FileAttributes.Hidden);
        _env.Trust.Approve(_env.TrustService, "cs/clock.ps1");

        PluginExecutionResult result = await _env.RunAsync(_env.Service(), "cs/CLOCK.ps1");
        JsonElement report = ExecutionTestEnvironment.Report(result);

        Assert.Equal(_env.Trust.PluginPath("cs/clock.ps1"), report.GetProperty("args").EnumerateArray().Last().GetString());
        Assert.False(File.Exists(_env.MarkerPath("hidden")));
    }

    [Fact]
    public async Task ThePluginFileAndItsDirectoriesAreProtectedForTheWholeRunAndReleasedAfterwards()
    {
        string release = _env.MarkerPath("release");
        string started = _env.MarkerPath("started");
        string script = _env.Write("dir/a.ps1", $"write-file {started}|", $"wait-file {release}|{HelperWaitMilliseconds}", "out done");
        _env.Trust.Approve(_env.TrustService, "dir/a.ps1");
        string directory = Path.GetDirectoryName(script)!;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ExecutionTestEnvironment.Token);

        Task<PluginExecutionResult> run = _env.RunAsync(_env.Service(), "dir/a.ps1", HelperRunTimeout, cancellation.Token);
        try
        {
            await WaitForStartAsync(started, run, StartupDeadline, ExecutionTestEnvironment.Token);

            // While the plugin runs: no ordinary write, replacement, deletion or rename of the file or its directory.
            Assert.Throws<IOException>(() => File.WriteAllText(script, "out replaced\n"));
            Assert.Throws<IOException>(() => File.AppendAllText(script, "out appended\n"));
            string replacement = Path.Combine(_env.Trust.Base, "replacement.ps1");
            File.WriteAllText(replacement, "out replaced\n");
            AssertRefused(() => File.Move(replacement, script, overwrite: true));
            AssertRefused(() => File.Delete(script));
            AssertRefused(() => File.Move(script, script + ".moved"));
            AssertRefused(() => Directory.Move(directory, directory + "-moved"));

            // Reading stays possible, for editors and for the interpreter itself.
            Assert.Contains("wait-file", File.ReadAllText(script), StringComparison.Ordinal);

            // The run was still in progress for every assertion above. Only now is the helper released: a helper that
            // ended earlier, or was never released, does not succeed.
            Assert.False(run.IsCompleted, "The run ended before the helper was released.");
            File.WriteAllText(release, string.Empty);
        }
        catch
        {
            await CancelAndDrainAsync(cancellation, run);
            throw;
        }

        PluginExecutionResult result = await run;

        Assert.Equal(PluginExecutionStatus.Succeeded, result.Status);
        AssertFileReleased(script);
        Directory.Move(directory, directory + "-moved");
        Directory.Move(directory + "-moved", directory);
    }

    [Fact]
    public async Task WaitingForAStartEndsWhenTheRunEndsFirst()
    {
        _env.Approved("a.ps1", "exit 3");
        Task<PluginExecutionResult> run = _env.RunAsync(_env.Service(), "a.ps1", HelperRunTimeout);

        FailException failure = await Assert.ThrowsAsync<FailException>(() => WaitForStartAsync(_env.MarkerPath("never"), run, StartupDeadline, ExecutionTestEnvironment.Token));

        Assert.Contains("ended before the plugin was seen running: NonZeroExitCode, exit 3.", failure.Message, StringComparison.Ordinal);
        Assert.Contains("process starts 1, marker absent", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WaitingForAStartFailsWhenTheRunEndsEvenIfTheMarkerExists()
    {
        _env.Approved("a.ps1", MarkerScript("a"));
        Task<PluginExecutionResult> run = _env.RunAsync(_env.Service(), "a.ps1", HelperRunTimeout);
        Assert.Equal(PluginExecutionStatus.Succeeded, (await run).Status);

        FailException failure = await Assert.ThrowsAsync<FailException>(() => WaitForStartAsync(_env.MarkerPath("a"), run, StartupDeadline, ExecutionTestEnvironment.Token));

        Assert.Contains("ended before the plugin was seen running: Succeeded, exit 0.", failure.Message, StringComparison.Ordinal);
        Assert.Contains("marker present", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WaitingForAStartReportsTheExceptionOfAFailedRun()
    {
        Task<PluginExecutionResult> run = Task.FromException<PluginExecutionResult>(new InvalidDataException("broken"));

        await Assert.ThrowsAsync<InvalidDataException>(() => WaitForStartAsync(_env.MarkerPath("never"), run, StartupDeadline, ExecutionTestEnvironment.Token));
    }

    [Fact]
    public async Task WaitingForAStartContinuesUntilADelayedMarkerAppears()
    {
        string gate = _env.MarkerPath("gate");
        string started = _env.MarkerPath("started");
        string release = _env.MarkerPath("release");
        _env.Approved("a.ps1", $"wait-file {gate}|{HelperWaitMilliseconds}", $"write-file {started}|", $"wait-file {release}|{HelperWaitMilliseconds}", "out done");
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ExecutionTestEnvironment.Token);
        var launched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hooks = new ExecutionTestHooks { ProcessStarted = _ => launched.TrySetResult() };

        Task<PluginExecutionResult> run = _env.RunAsync(_env.Service(hooks: hooks), "a.ps1", HelperRunTimeout, cancellation.Token);
        try
        {
            // The marker cannot exist before the gate opens, however long the helper has been running.
            Task waiting = WaitForStartAsync(started, run, StartupDeadline, ExecutionTestEnvironment.Token);
            await launched.Task.WaitAsync(StartupDeadline, ExecutionTestEnvironment.Token);
            Assert.False(waiting.IsCompleted);
            File.WriteAllText(gate, string.Empty);
            await waiting;
            Assert.False(run.IsCompleted);
            File.WriteAllText(release, string.Empty);
        }
        catch
        {
            await CancelAndDrainAsync(cancellation, run);
            throw;
        }

        Assert.Equal(PluginExecutionStatus.Succeeded, (await run).Status);
    }

    [Fact]
    public async Task AStartThatIsNeverSeenFailsAndItsRunIsCancelledAndAwaited()
    {
        _env.Approved("a.ps1", $"wait-file {_env.MarkerPath("release")}|{HelperWaitMilliseconds}");
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ExecutionTestEnvironment.Token);
        var launched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hooks = new ExecutionTestHooks { ProcessStarted = _ => launched.TrySetResult() };
        Task<PluginExecutionResult> run = _env.RunAsync(_env.Service(hooks: hooks), "a.ps1", HelperRunTimeout, cancellation.Token);
        FailException failure;
        try
        {
            await launched.Task.WaitAsync(StartupDeadline, ExecutionTestEnvironment.Token);
            failure = await Assert.ThrowsAsync<FailException>(() => WaitForStartAsync(_env.MarkerPath("never"), run, TimeSpan.Zero, ExecutionTestEnvironment.Token));
        }
        finally
        {
            await CancelAndDrainAsync(cancellation, run);
        }

        Assert.Contains("The plugin did not start.", failure.Message, StringComparison.Ordinal);
        Assert.Contains("process starts 1, marker absent", failure.Message, StringComparison.Ordinal);
        PluginExecutionResult result = await run;
        Assert.Equal(PluginExecutionStatus.Cancelled, result.Status);
        Assert.Equal(ProcessCleanupStatus.Terminated, result.Cleanup.Status);
        AssertFileReleased(_env.Trust.PluginPath("a.ps1"));
    }

    [Fact]
    public async Task WaitingForAStartRespectsCancellation()
    {
        var run = new TaskCompletionSource<PluginExecutionResult>();
        using var cancellation = new CancellationTokenSource();

        Task waiting = WaitForStartAsync(_env.MarkerPath("never"), run.Task, StartupDeadline, cancellation.Token);
        Assert.False(waiting.IsCompleted);
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
    }

    [Fact]
    public async Task TheLeaseIsReleasedAfterAProcessStartFailure()
    {
        _env.Approved("a.py", "out x");
        string copy = Path.Combine(Directory.CreateDirectory(Path.Combine(_env.Trust.Base, "denied")).FullName, "python.exe");
        File.Copy(_env.Helper, copy);
        _env.Trust.DenyExecuting(copy);

        PluginExecutionResult result = await _env.RunAsync(_env.Service(new PluginExecutionOptions { PythonPath = copy }), "a.py");

        Assert.Equal(PluginExecutionStatus.ProcessStartFailed, result.Status);
        Assert.Contains(result.Diagnostics, d => d.Code == ExecutionDiagnosticCode.ProcessStartFailed && d.Message.Contains("error 5", StringComparison.Ordinal));
        Assert.Equal(0, _env.ProcessStarts);
        Assert.NotNull(result.Approval);
        Assert.Null(result.Output);
        Assert.Null(result.StartedAtUtc);
        Assert.Equal(ProcessCleanupStatus.NotStarted, result.Cleanup.Status);
        AssertFileReleased(_env.Trust.PluginPath("a.py"));
    }

    [Fact]
    public async Task ANonProgramConfiguredAsInterpreterIsRejectedBeforeAnyLaunch()
    {
        _env.Approved("a.py", MarkerScript("a"));
        string bogus = Path.Combine(Directory.CreateDirectory(Path.Combine(_env.Trust.Base, "bogus")).FullName, "python.exe");
        File.WriteAllText(bogus, "this is not a program");

        PluginExecutionResult result = await _env.RunAsync(_env.Service(new PluginExecutionOptions { PythonPath = bogus }), "a.py");

        AssertNotStarted(result, "a", PluginExecutionStatus.InterpreterConfigurationInvalid);
        Assert.Contains(result.Diagnostics, d => d.Code == ExecutionDiagnosticCode.ConfiguredInterpreterInvalid && d.Message.Contains("not a Windows program", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheLeaseIsReleasedAfterANonZeroExitAndATimeout()
    {
        _env.Approved("fail.ps1", "out x", "exit 3");
        _env.Approved("slow.ps1", "sleep 60000");
        PluginExecutionService service = _env.Service(hooks: new ExecutionTestHooks { MinTimeout = TimeSpan.FromMilliseconds(200) });

        PluginExecutionResult failed = await _env.RunAsync(service, "fail.ps1");
        PluginExecutionResult slow = await _env.RunAsync(service, "slow.ps1", TimeSpan.FromMilliseconds(300));

        Assert.Equal(PluginExecutionStatus.NonZeroExitCode, failed.Status);
        Assert.Equal(PluginExecutionStatus.TimedOut, slow.Status);
        AssertFileReleased(_env.Trust.PluginPath("fail.ps1"));
        AssertFileReleased(_env.Trust.PluginPath("slow.ps1"));
    }

    [Fact]
    public void ALeaseIsOnlyIssuedForAnApprovedCheck()
    {
        _env.Write("a.ps1", "out x");
        PluginTrustDecision pending = _env.TrustService.CheckTrustForExecution(_env.Root, PluginId.Create("a.ps1"), ExecutionTestEnvironment.Token, out PluginExecutionLease? none);
        Assert.False(pending.IsApproved);
        Assert.Null(none);

        _env.Trust.Approve(_env.TrustService, "a.ps1");
        PluginTrustDecision approved = _env.TrustService.CheckTrustForExecution(_env.Root, PluginId.Create("a.ps1"), ExecutionTestEnvironment.Token, out PluginExecutionLease? lease);
        Assert.True(approved.IsApproved);
        Assert.NotNull(lease);
        Assert.True(lease.HoldsHandles);
        Assert.Equal(approved.ValidatedFilePath, lease.ValidatedFilePath);
        Assert.Equal(approved.Approval, lease.Approval);

        // The store lock is not part of the lease: other trust operations proceed while it is held.
        Assert.Equal(PluginTrustStatus.Approved, _env.Trust.Check(_env.TrustService, "a.ps1").Status);
        _env.Trust.AssertStoreDirectoryReleased();

        lease.Dispose();
        Assert.False(lease.HoldsHandles);
        lease.Dispose();
        AssertFileReleased(_env.Trust.PluginPath("a.ps1"));
    }

    // Windows reports a refused replacement or deletion as a sharing violation or as access denied.
    private static void AssertRefused(Action action)
    {
        Exception exception = Assert.ThrowsAny<Exception>(action);
        Assert.True(exception is IOException or UnauthorizedAccessException, exception.ToString());
    }

    // Opening for writing and deleting (by renaming away and back) succeed only when nothing holds the file.
    private static void AssertFileReleased(string path)
    {
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
        }

        File.Move(path, path + ".released");
        File.Move(path + ".released", path);
    }

    // Waits, without blocking a thread, until the helper has created its startup marker and its run is still in progress.
    // Fails at once when the run ends first, and at the deadline otherwise. A caller that resumes late looks for the
    // marker before it looks at the deadline.
    private async Task WaitForStartAsync(string marker, Task<PluginExecutionResult> run, TimeSpan deadline, CancellationToken token)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (run.IsCompleted)
            {
                // Throws the run's own exception if it has one.
                PluginExecutionResult result = await run;
                Assert.Fail($"The run ended before the plugin was seen running: {result.Status}, exit {result.ExitCode}. {Describe()}");
            }

            if (File.Exists(marker))
            {
                return;
            }

            if (watch.Elapsed >= deadline)
            {
                Assert.Fail($"The plugin did not start. {Describe()}");
            }

            // Never continues on the timer thread.
            await Task.WhenAny(run, Task.Delay(TimeSpan.FromMilliseconds(20), token)).ConfigureAwait(ConfigureAwaitOptions.ForceYielding | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }

        // No process start: the run was still before or in Process.Start (scheduling, resolution, trust check, creation).
        // A process start without a marker: the helper itself was not running yet, or could not write it.
        string Describe() => string.Create(
            CultureInfo.InvariantCulture,
            $"After {watch.Elapsed.TotalSeconds:0.0} s: run {run.Status}, process starts {_env.ProcessStarts}, marker {(File.Exists(marker) ? "present" : "absent")}, thread pool threads {ThreadPool.ThreadCount}, pending work items {ThreadPool.PendingWorkItemCount}, processors {Environment.ProcessorCount}.");
    }

    // After a failure: a run that has not launched anything yet never does, and a running helper is terminated. The run is
    // always awaited, and its outcome never replaces the failure being reported.
    private static async Task CancelAndDrainAsync(CancellationTokenSource cancellation, Task run)
    {
        await cancellation.CancelAsync();
        await run.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
    }
}
