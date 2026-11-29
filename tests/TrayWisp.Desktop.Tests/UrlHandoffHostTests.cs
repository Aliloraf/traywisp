using TrayWisp.Core.Plugins;
using TrayWisp.Core.Scheduling;
using TrayWisp.Desktop.Hosting;
using TrayWisp.Desktop.Tray;
using TrayWisp.Runtime.Scheduling;
using TrayWisp.Runtime.Tests.Scheduling;
using Xunit;

namespace TrayWisp.Desktop.Tests;

// URL handoffs between the confirmation and the operating system, and the host's bounded shutdown around them. The fake
// launcher records every handoff (and can hang like a shell); no browser is ever involved.
public sealed class UrlHandoffHostTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);

    private static CancellationToken Token => HostHarness.Token;

    private static PluginId Id(string value) => PluginId.Create(value);

    private static async Task<HostHarness> PublishedAsync(SchedulerTestHooks? hooks = null, params string[] others)
    {
        var harness = new HostHarness(hooks: hooks);
        await harness.StartAsync(["a.ps1", .. others]);
        await harness.PublishAsync("a.ps1", OutputText.Menu);
        return harness;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(Guard);
        while (!condition())
        {
            await Task.Delay(1, timeout.Token);
        }
    }

    // Clicks and confirms the link, with the authorization's result held back.
    private static async Task<Gate> ConfirmWithDelayedCheckAsync(HostHarness harness)
    {
        var gate = new Gate(observeCancellation: false);
        harness.Ops.ApprovalResultGate = gate;
        await harness.ClickAsync("a.ps1", "Open");
        harness.Ui.Answer(true);
        await gate.Entered.WaitAsync(Guard, Token);
        harness.Ops.ApprovalResultGate = null;
        return gate;
    }

    // Clicks and confirms the link, with the launcher hanging.
    private static async Task<Gate> ConfirmWithHangingLauncherAsync(HostHarness harness)
    {
        var gate = new Gate(observeCancellation: false);
        harness.Urls.Gate = gate;
        await harness.ClickAsync("a.ps1", "Open");
        harness.Ui.Answer(true);
        await gate.Entered.WaitAsync(Guard, Token);
        Assert.Equal(HostActionPhase.HandingOffUrl, harness.Host.Actions.Phase);
        return gate;
    }

    // Lets the host's shutdown bound elapse.
    private static async Task<HostShutdownResult> ElapseAsync(HostHarness harness, Task<HostShutdownResult> shutdown)
    {
        await WaitUntilAsync(() => harness.HostTime.ArmedTimers > 0 || shutdown.IsCompleted);
        harness.HostTime.FireNext();
        return await shutdown.WaitAsync(Guard, Token);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARevocationOrReapprovalBeforeTheBackgroundHandoffPreventsIt(bool reapprove)
    {
        await using HostHarness harness = await PublishedAsync();
        var gate = new Gate(observeCancellation: false);
        harness.Ops.ApprovalCheckGate = gate;
        await harness.ClickAsync("a.ps1", "Open");
        harness.Ui.Answer(true);
        await gate.Entered.WaitAsync(Guard, Token);
        harness.Ops.Revoke("a.ps1");
        if (reapprove)
        {
            harness.Ops.Approve("a.ps1");
        }

        gate.Release();
        await harness.CompleteActionAsync();
        Assert.Empty(harness.Urls.Opened);
        Assert.Contains(DesktopDiagnosticCode.ActionTrustDenied, harness.Codes);
    }

    [Theory]
    [InlineData("replaced")]
    [InlineData("removed")]
    [InlineData("unrelated")]
    public async Task ProvenanceIsCheckedAfterTheFinalTrustCheck(string change)
    {
        await using HostHarness harness = await PublishedAsync(others: "b.ps1");
        Gate gate = await ConfirmWithDelayedCheckAsync(harness);
        switch (change)
        {
            case "replaced":
                await harness.PublishAsync("a.ps1", OutputText.Menu);
                break;
            case "removed":
                harness.Ops.Delete("a.ps1");
                await harness.Scheduling.RescanAsync();
                break;
            default:
                await harness.PublishAsync("b.ps1", OutputText.Menu);
                break;
        }

        gate.Release();
        await harness.CompleteActionAsync();
        Assert.Equal(change == "unrelated" ? 1 : 0, harness.Urls.Opened.Length);
        Assert.Equal(change == "unrelated", !harness.Codes.Contains(DesktopDiagnosticCode.ActionStale));
    }

    [Fact]
    public async Task AQueuedHandoffNeverBeginsAfterShutdown()
    {
        await using HostHarness harness = await PublishedAsync();
        Gate gate = await ConfirmWithDelayedCheckAsync(harness);
        Assert.Equal(HostActionPhase.AuthorizingUrl, harness.Host.Actions.Phase);
        int notifications = harness.Shell.Notifications.Count;

        Task<HostShutdownResult> shutdown = harness.Host.ShutdownAsync();
        Assert.False(shutdown.IsCompleted);
        gate.Release();

        HostShutdownResult result = await shutdown.WaitAsync(Guard, Token);
        Assert.True(result.IsComplete);
        Assert.Empty(harness.Urls.Opened);
        Assert.Equal(notifications, harness.Shell.Notifications.Count);
        Assert.True(harness.Host.Actions.IsDisposed);
    }

    [Fact]
    public async Task AStopAfterTheFinalCheckAndBeforeTheHandoffStillPreventsIt()
    {
        // The last instant: every check has passed, and the next step is the launcher.
        TrayHost? host = null;
        await using HostHarness harness = await PublishedAsync(new SchedulerTestHooks { HandoffStarting = _ => host!.Actions.Stop() });
        host = harness.Host;
        await harness.ClickAsync("a.ps1", "Open");
        harness.Ui.Answer(true);
        await harness.CompleteActionAsync();
        Assert.Empty(harness.Urls.Opened);
        Assert.Contains(DesktopDiagnosticCode.ActionHostStopping, harness.Codes);
        Assert.DoesNotContain(DesktopDiagnosticCode.UrlHandoffFailed, harness.Codes);
    }

    [Fact]
    public async Task AnAuthorizationThatDoesNotEndIsReportedAndNeverHandsOff()
    {
        await using HostHarness harness = await PublishedAsync();
        Gate gate = await ConfirmWithDelayedCheckAsync(harness);
        HostShutdownResult result = await ElapseAsync(harness, harness.Host.ShutdownAsync());
        Assert.False(result.IsComplete);
        Assert.Equal((false, HostActionPhase.AuthorizingUrl), (result.ActionEnded, result.OutstandingAction));
        Assert.True(result.Stop!.IsComplete);
        Assert.Null(DesktopApplication.ExitMessage(result));

        gate.Release();
        await harness.Host.Actions.Ended.WaitAsync(Guard, Token);
        Assert.Empty(harness.Urls.Opened);
        await WaitUntilAsync(() => harness.Host.Actions.IsDisposed);
    }

    [Fact]
    public async Task AHangingHandoffCannotHoldShutdownAndItsLateCompletionDoesNothing()
    {
        await using HostHarness harness = await PublishedAsync();
        Gate gate = await ConfirmWithHangingLauncherAsync(harness);
        int notifications = harness.Shell.Notifications.Count;
        int confirmations = harness.Ui.Confirmations.Count;

        // Returns at once to the UI thread; repeated requests share it.
        Task<HostShutdownResult> shutdown = harness.Host.ShutdownAsync();
        harness.Host.BeginEmergencyStop();
        Assert.Same(shutdown, harness.Host.ShutdownAsync());
        HostShutdownResult result = await ElapseAsync(harness, shutdown);
        Assert.Equal(TrayHost.ActionShutdownTimeout, harness.HostTime.Elapsed);

        // Honest: the scheduler ended completely, the handoff did not, and nothing claims that it was cancelled.
        Assert.False(result.IsComplete);
        Assert.Equal((false, HostActionPhase.HandingOffUrl), (result.ActionEnded, result.OutstandingAction));
        Assert.True(result.Stop!.IsComplete);
        Assert.False(result.MayLeaveProcesses);
        Assert.Contains(DesktopDiagnosticCode.UrlHandoffOutstanding, harness.Codes);
        Assert.Contains(DesktopDiagnosticCode.ShutdownIncomplete, harness.Codes);
        string message = DesktopApplication.ExitMessage(result)!;
        Assert.Contains("may still open", message, StringComparison.Ordinal);
        Assert.DoesNotContain("Task Manager", message, StringComparison.Ordinal);
        Assert.Same(shutdown, harness.Host.ShutdownAsync());
        Assert.All(harness.Shell.Created, icon => Assert.True(icon.Disposed));

        // Still in use: kept.
        harness.Host.Dispose();
        Assert.False(harness.Host.Actions.IsDisposed);
        Assert.True(harness.Host.Actions.StoppingToken.IsCancellationRequested);

        // The late completion notifies nobody, opens nothing, refreshes nothing (the link asks for refresh=true), and the
        // cancellation source is then released.
        int checks = harness.Ops.ApprovalChecks;
        gate.Release();
        await harness.Host.Actions.Ended.WaitAsync(Guard, Token);
        await WaitUntilAsync(() => harness.Host.Actions.IsDisposed);
        harness.Dispatcher.RunAll();
        Assert.Single(harness.Urls.Opened);
        Assert.Equal(notifications, harness.Shell.Notifications.Count);
        Assert.Equal(confirmations, harness.Ui.Confirmations.Count);
        Assert.Empty(harness.Ui.Information);
        Assert.Equal(checks, harness.Ops.ApprovalChecks);
        Assert.Equal(1, harness.Ops.Launches("a.ps1"));
        Assert.DoesNotContain(DesktopDiagnosticCode.RefreshRequested, harness.Codes);
        Assert.DoesNotContain(DesktopDiagnosticCode.RefreshRejected, harness.Codes);

        // Not even asked for: a request would have been reported as cancelled.
        Assert.DoesNotContain(DesktopDiagnosticCode.ActionHostStopping, harness.Codes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALateFailureOfAHandoffIsObservedAndNotShown(bool throws)
    {
        await using HostHarness harness = await PublishedAsync();
        harness.Urls.Throw = throws ? new NotSupportedException("late") : null;
        Gate gate = await ConfirmWithHangingLauncherAsync(harness);
        harness.Urls.Fail = !throws;
        int notifications = harness.Shell.Notifications.Count;
        HostShutdownResult result = await ElapseAsync(harness, harness.Host.ShutdownAsync());
        Assert.Equal(HostActionPhase.HandingOffUrl, result.OutstandingAction);

        gate.Release();
        Task ended = harness.Host.Actions.Ended;
        await ended.WaitAsync(Guard, Token);
        Assert.True(ended.IsCompletedSuccessfully);
        await WaitUntilAsync(() => harness.Host.Actions.IsDisposed);
        Assert.Equal(notifications, harness.Shell.Notifications.Count);

        // Recorded by type only.
        Assert.Contains(throws ? DesktopDiagnosticCode.ActionRejected : DesktopDiagnosticCode.UrlHandoffFailed, harness.Codes);
        Assert.DoesNotContain(harness.Diagnostics.Snapshot(), diagnostic => diagnostic.Message.Contains("late", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AHandoffThatReturnsWithinTheBoundMakesShutdownComplete()
    {
        await using HostHarness harness = await PublishedAsync();
        Gate gate = await ConfirmWithHangingLauncherAsync(harness);
        Task<HostShutdownResult> shutdown = harness.Host.ShutdownAsync();
        await WaitUntilAsync(() => harness.HostTime.ArmedTimers > 0);
        gate.Release();
        HostShutdownResult result = await shutdown.WaitAsync(Guard, Token);
        Assert.True(result.IsComplete);
        Assert.True(harness.Host.Actions.IsDisposed);
        Assert.DoesNotContain(DesktopDiagnosticCode.UrlHandoffOutstanding, harness.Codes);
    }

    [Fact]
    public async Task AHangingHandoffAndAStuckRunAreReportedSeparately()
    {
        await using var harness = new HostHarness(new PluginSchedulerOptions { ShutdownTimeout = TimeSpan.Zero });
        await harness.StartAsync("a.ps1", "b.ps1");
        await harness.PublishAsync("a.ps1", OutputText.Menu);
        harness.Ops.RunsHonorCancellation = false;
        harness.Scheduling.Refresh("b.ps1");
        await harness.SettleAsync();
        await ConfirmWithHangingLauncherAsync(harness);

        HostShutdownResult result = await harness.Host.ShutdownAsync().WaitAsync(Guard, Token);
        Assert.Equal([Id("b.ps1")], result.OutstandingRuns);
        Assert.Equal(HostActionPhase.HandingOffUrl, result.OutstandingAction);
        Assert.True(result.MayLeaveProcesses);
        string message = DesktopApplication.ExitMessage(result)!;
        Assert.Contains("b.ps1", message, StringComparison.Ordinal);
        Assert.Contains("may still open", message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ABlockingCancellationCallbackHoldsNeitherTheUiThreadNorShutdown()
    {
        await using HostHarness harness = await PublishedAsync();
        var callback = new Gate(observeCancellation: false);
        harness.Ui.ConfirmationCancelled = () => callback.Wait(CancellationToken.None);
        await harness.ClickAsync("a.ps1", "Open");

        Task<HostShutdownResult> shutdown = harness.Host.ShutdownAsync();
        await callback.Entered.WaitAsync(Guard, Token);
        HostShutdownResult result = await ElapseAsync(harness, shutdown);
        Assert.False(result.ActionEnded);
        Assert.True(harness.Host.Actions.Current.IsCompleted);
        Assert.Equal(SchedulerLifecycle.Stopped, harness.Scheduling.Snapshot.Lifecycle);

        // The delivery still uses the source: nothing releases it, not even the application's own disposal.
        harness.Host.Dispose();
        harness.Host.Actions.Dispose();
        Assert.False(harness.Host.Actions.IsDisposed);
        callback.Release();
        await WaitUntilAsync(() => harness.Host.Actions.IsDisposed);
        Assert.Empty(harness.Urls.Opened);
    }

    [Fact]
    public async Task AThrowingCancellationCallbackIsReportedAndStopsNothingElse()
    {
        await using HostHarness harness = await PublishedAsync();
        harness.Ui.ConfirmationCancelled = () => throw new InvalidOperationException("callback");
        harness.Ops.Add("b.ps1");
        await harness.ClickAsync("a.ps1", "Open");

        HostShutdownResult result = await harness.Host.ShutdownAsync().WaitAsync(Guard, Token);
        Assert.True(result.ActionEnded);
        Assert.False(result.IsComplete);
        Assert.Contains("the cancellation of the action in progress", result.Failures);
        Assert.True(result.Stop!.IsComplete);
        Assert.Contains(DesktopDiagnosticCode.ShutdownFailed, harness.Codes);
        Assert.True(harness.Host.Actions.IsDisposed);
        Assert.Empty(harness.Urls.Opened);
    }

    // Refreshes through the host ----------------------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARefreshEntryOfAPluginRevokedElsewhereIsDeniedAtActivation(bool reapprove)
    {
        await using HostHarness harness = await PublishedAsync(others: "b.ps1");
        await harness.PublishAsync("b.ps1", "B\n");
        PublishedPluginOutput other = harness.Host.Snapshot.Find(Id("b.ps1"))!.Output!;
        harness.Ops.Revoke("a.ps1");
        if (reapprove)
        {
            harness.Ops.Approve("a.ps1");
        }

        await harness.ClickAsync("a.ps1", "Reload");
        await harness.CompleteActionAsync();
        Assert.Contains(DesktopDiagnosticCode.ActionTrustDenied, harness.Codes);
        Assert.DoesNotContain(DesktopDiagnosticCode.RefreshRequested, harness.Codes);
        Assert.Null(harness.Host.Snapshot.Find(Id("a.ps1"))!.Output);
        await harness.AdvanceAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, harness.Ops.Launches("a.ps1"));
        Assert.Same(other, harness.Host.Snapshot.Find(Id("b.ps1"))!.Output);
    }

    [Fact]
    public async Task ARefreshCheckRunsOffTheUiThreadAndHoldsTheOneActionPlace()
    {
        await using HostHarness harness = await PublishedAsync();
        var gate = new Gate(observeCancellation: false);
        harness.Ops.ApprovalCheckGate = gate;

        // The click returns although the check is blocked.
        harness.Shell.Plugin("a.ps1").Click(harness.Entry("a.ps1", "Reload").Command!);
        await gate.Entered.WaitAsync(Guard, Token);
        Assert.Equal(HostActionPhase.RequestingRefresh, harness.Host.Actions.Phase);
        harness.Shell.Plugin("a.ps1").Click(harness.Entry("a.ps1", "Open").Command!);
        Assert.Contains(DesktopDiagnosticCode.ActionBusy, harness.Codes);
        gate.Release();
        await harness.CompleteActionAsync();
        Assert.Contains(DesktopDiagnosticCode.RefreshRequested, harness.Codes);
        await harness.AdvanceAsync(PluginSchedulingPolicy.MinimumRelaunchDelay);
        Assert.Equal(2, harness.Ops.Launches("a.ps1"));
    }

    [Fact]
    public async Task AnApprovalRevokedDuringAHandoffIsNotAValidFollowUpRefresh()
    {
        await using HostHarness harness = await PublishedAsync();
        Gate gate = await ConfirmWithHangingLauncherAsync(harness);
        harness.Ops.Revoke("a.ps1");
        gate.Release();
        await harness.CompleteActionAsync();
        Assert.Contains(DesktopDiagnosticCode.UrlHandedOff, harness.Codes);
        Assert.Contains(DesktopDiagnosticCode.ActionTrustDenied, harness.Codes);
        Assert.DoesNotContain(DesktopDiagnosticCode.RefreshRequested, harness.Codes);
        Assert.Null(harness.Host.Snapshot.Find(Id("a.ps1"))!.Output);
        await harness.AdvanceAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, harness.Ops.Launches("a.ps1"));
        Assert.Single(harness.Urls.Opened);
    }
}
