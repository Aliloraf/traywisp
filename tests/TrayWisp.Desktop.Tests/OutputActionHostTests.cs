using TrayWisp.Core.Plugins;
using TrayWisp.Core.Scheduling;
using TrayWisp.Desktop.Tray;
using TrayWisp.Runtime.Scheduling;
using TrayWisp.Runtime.Tests.Scheduling;
using Xunit;

namespace TrayWisp.Desktop.Tests;

// Output actions through the host, from the click to the handoff or launch. The fake URL launcher and the fake engine
// record every handoff and every launch, so "nothing happened" is observed directly.
public sealed class OutputActionHostTests
{
    private static PluginId Id(string value) => PluginId.Create(value);

    private static async Task<HostHarness> PublishedAsync(PluginSchedulerOptions? options = null, params string[] others)
    {
        var harness = new HostHarness(options);
        await harness.StartAsync(["a.ps1", .. others]);
        await harness.PublishAsync("a.ps1", OutputText.Menu);
        return harness;
    }

    // Refresh ------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task ARefreshEntryRefreshesTheProducingPluginWithoutAConfirmation()
    {
        await using HostHarness harness = await PublishedAsync(others: "b.ps1");
        await harness.ClickAsync("a.ps1", "Reload");
        await harness.CompleteActionAsync();
        await harness.AdvanceAsync(PluginSchedulingPolicy.MinimumRelaunchDelay);

        Assert.Empty(harness.Ui.Confirmations);
        Assert.Equal(2, harness.Ops.Launches("a.ps1"));
        Assert.Equal(0, harness.Ops.Launches("b.ps1"));
        Assert.Contains(DesktopDiagnosticCode.RefreshRequested, harness.Codes);
    }

    [Fact]
    public async Task AStaleMenuEntryDoesNothing()
    {
        await using HostHarness harness = await PublishedAsync();
        MenuEntry reload = harness.Entry("a.ps1", "Reload");
        MenuEntry open = harness.Entry("a.ps1", "Open");
        MenuEntry run = harness.Entry("a.ps1", "Run");

        // The menu stays open while a new run replaces the output.
        await harness.PublishAsync("a.ps1", OutputText.Menu);
        foreach (MenuEntry entry in new[] { reload, open, run })
        {
            harness.Shell.Plugin("a.ps1").Click(entry.Command!);
            await harness.CompleteActionAsync();
        }

        await harness.AdvanceAsync(TimeSpan.FromMinutes(1));
        Assert.Empty(harness.Ui.Confirmations);
        Assert.Empty(harness.Urls.Opened);
        Assert.Equal(0, harness.Ops.CommandEngineCalls);
        Assert.Equal(2, harness.Ops.Launches("a.ps1"));
        Assert.Equal(3, harness.Codes.Count(code => code == DesktopDiagnosticCode.ActionStale));
    }

    // URL actions --------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task AConfirmedURLIsHandedOffExactlyOnceAndRefreshesThePlugin()
    {
        await using HostHarness harness = await PublishedAsync();
        await harness.ClickAsync("a.ps1", "Open");
        Assert.True(harness.Ui.IsConfirmationOpen);
        Assert.Contains(("URL", "https://example.com/a%20b?q=%0A"), harness.Ui.LastConfirmation.Fields);
        Assert.Empty(harness.Urls.Opened);

        harness.Ui.Answer(true);
        await harness.CompleteActionAsync();
        Assert.Equal(["https://example.com/a%20b?q=%0A"], harness.Urls.Opened);
        Assert.Contains(DesktopDiagnosticCode.UrlHandedOff, harness.Codes);
        await harness.AdvanceAsync(PluginSchedulingPolicy.MinimumRelaunchDelay);
        Assert.Equal(2, harness.Ops.Launches("a.ps1"));
    }

    [Fact]
    public async Task ACancelledConfirmationOpensNothing()
    {
        await using HostHarness harness = await PublishedAsync();
        await harness.ClickAsync("a.ps1", "Open");
        harness.Ui.Answer(false);
        await harness.CompleteActionAsync();
        await harness.AdvanceAsync(TimeSpan.FromMinutes(1));
        Assert.Empty(harness.Urls.Opened);
        Assert.Equal(1, harness.Ops.Launches("a.ps1"));
        Assert.Contains(DesktopDiagnosticCode.ActionCancelledByUser, harness.Codes);

        // Nothing is remembered: the next click asks again.
        await harness.ClickAsync("a.ps1", "Open");
        Assert.Equal(2, harness.Ui.Confirmations.Count);
        harness.Ui.Answer(false);
        await harness.CompleteActionAsync();
    }

    [Fact]
    public async Task ARevocationWhileTheConfirmationIsOpenPreventsTheHandoff()
    {
        await using HostHarness harness = await PublishedAsync();
        await harness.ClickAsync("a.ps1", "Open");

        // Revoked through the command line; the scheduler has not reconciled yet.
        harness.Ops.Revoke("a.ps1");
        harness.Ui.Answer(true);
        await harness.CompleteActionAsync();
        Assert.Empty(harness.Urls.Opened);
        Assert.Contains(DesktopDiagnosticCode.ActionTrustDenied, harness.Codes);
        Assert.Null(harness.Host.Snapshot.Find(Id("a.ps1"))!.Output);
        await harness.AdvanceAsync(TimeSpan.FromMinutes(1));
        Assert.Equal(1, harness.Ops.Launches("a.ps1"));
    }

    [Fact]
    public async Task AReapprovalWhileTheConfirmationIsOpenPreventsTheHandoff()
    {
        await using HostHarness harness = await PublishedAsync();
        await harness.ClickAsync("a.ps1", "Open");
        harness.Ops.Revoke("a.ps1");
        harness.Ops.Approve("a.ps1");
        harness.Ui.Answer(true);
        await harness.CompleteActionAsync();
        Assert.Empty(harness.Urls.Opened);
        Assert.Contains(DesktopDiagnosticCode.ActionTrustDenied, harness.Codes);
    }

    [Fact]
    public async Task AContentChangeWhileTheConfirmationIsOpenPreventsTheHandoff()
    {
        await using HostHarness harness = await PublishedAsync();
        await harness.ClickAsync("a.ps1", "Open");
        harness.Ops.ModifyContentOnly("a.ps1");
        harness.Ui.Answer(true);
        await harness.CompleteActionAsync();
        Assert.Empty(harness.Urls.Opened);
        Assert.Contains(DesktopDiagnosticCode.ActionTrustDenied, harness.Codes);
    }

    [Fact]
    public async Task NewOutputRemovalOrDisablingWhileTheConfirmationIsOpenPreventTheHandoff()
    {
        await using HostHarness harness = await PublishedAsync(others: "b.ps1");
        await harness.PublishAsync("b.ps1", OutputText.Menu);

        // New output of a.
        await harness.ClickAsync("a.ps1", "Open");
        await harness.PublishAsync("a.ps1", OutputText.Menu);
        harness.Ui.Answer(true);
        await harness.CompleteActionAsync();

        // Disabled b.
        await harness.ClickAsync("b.ps1", "Open");
        harness.Scheduling.Scheduler.SetEnabled(Id("b.ps1"), enabled: false);
        harness.Ui.Answer(true);
        await harness.CompleteActionAsync();

        // Removed a.
        await harness.ClickAsync("a.ps1", "Open");
        harness.Ops.Delete("a.ps1");
        await harness.Scheduling.RescanAsync();
        harness.Ui.Answer(true);
        await harness.CompleteActionAsync();

        Assert.Empty(harness.Urls.Opened);
        Assert.Equal(3, harness.Ui.Confirmations.Count);
        Assert.Equal(2, harness.Codes.Count(code => code == DesktopDiagnosticCode.ActionStale));
        Assert.Single(harness.Codes, code => code == DesktopDiagnosticCode.ActionRejected);
    }

    [Fact]
    public async Task AnUnrelatedUpdateWhileTheConfirmationIsOpenDoesNotInvalidateTheAction()
    {
        await using HostHarness harness = await PublishedAsync(others: "b.ps1");
        await harness.ClickAsync("a.ps1", "Open");
        await harness.PublishAsync("b.ps1", "B\n");
        harness.Ops.Revoke("b.ps1");
        harness.Shell.Host.Click(new HostMenuCommand(HostCommandKind.Reconcile));
        await harness.SettleAsync();
        harness.Ui.Answer(true);
        await harness.CompleteActionAsync();
        Assert.Single(harness.Urls.Opened);
    }

    [Fact]
    public async Task ShutdownWhileTheConfirmationIsOpenOpensNothing()
    {
        await using HostHarness harness = await PublishedAsync();
        await harness.ClickAsync("a.ps1", "Open");
        Task<HostShutdownResult> shutdown = harness.Host.ShutdownAsync();
        Assert.False(harness.Ui.IsConfirmationOpen);
        harness.Ui.Answer(true);
        Assert.True((await shutdown).IsComplete);
        Assert.Empty(harness.Urls.Opened);
    }

    [Fact]
    public async Task AFailedHandoffIsReportedAndRequestsNoRefresh()
    {
        await using HostHarness harness = await PublishedAsync();
        harness.Urls.Fail = true;
        await harness.ClickAsync("a.ps1", "Open");
        harness.Ui.Answer(true);
        await harness.CompleteActionAsync();
        Assert.Contains(DesktopDiagnosticCode.UrlHandoffFailed, harness.Codes);
        Assert.Contains(harness.Shell.Notifications, notification => notification.Text.Contains("TW951", StringComparison.Ordinal));
        await harness.AdvanceAsync(TimeSpan.FromMinutes(1));
        Assert.Equal(1, harness.Ops.Launches("a.ps1"));
    }

    [Fact]
    public async Task AnUnapprovedPluginExposesNoActivatableAction()
    {
        await using var harness = new HostHarness();
        harness.Ops.Add("pending.ps1");
        await harness.StartAsync();
        Assert.DoesNotContain(harness.Shell.Plugin("pending.ps1").OpenMenu().Entries, entry => entry.Command is OutputActionCommand);
    }

    // Command actions ----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task AConfirmedProgramIsRunOnceWithItsExactArguments()
    {
        await using HostHarness harness = await PublishedAsync();
        await harness.ClickAsync("a.ps1", "Run");
        ConfirmationContent confirmation = harness.Ui.LastConfirmation;
        Assert.Equal(["", "a b", "x & y | z"], confirmation.Arguments);
        Assert.Equal(0, harness.Ops.CommandEngineCalls);

        harness.Ui.Answer(true);
        await harness.Scheduling.SettleAsync();
        FakeCommand command = Assert.Single(harness.Ops.ActiveCommands);
        Assert.Equal(OutputText.Executable, command.Action.Executable);
        Assert.Equal(["", "a b", "x & y | z"], command.Action.Arguments);
        Assert.Equal(OutputActionPolicy.DefaultCommandTimeout, command.Timeout);

        command.Complete(CommandActionStatus.Succeeded);
        await harness.CompleteActionAsync();
        Assert.Contains(DesktopDiagnosticCode.CommandSucceeded, harness.Codes);
        await harness.AdvanceAsync(PluginSchedulingPolicy.MinimumRelaunchDelay);
        Assert.Equal(2, harness.Ops.Launches("a.ps1"));
    }

    [Fact]
    public async Task ARevocationWhileTheConfirmationIsOpenPreventsTheLaunch()
    {
        await using HostHarness harness = await PublishedAsync();
        await harness.ClickAsync("a.ps1", "Run");
        harness.Ops.Revoke("a.ps1");
        harness.Ui.Answer(true);
        await harness.CompleteActionAsync();
        Assert.Empty(harness.Ops.Commands);
        Assert.Equal(1, harness.Ops.DeniedCommands);
        Assert.Contains(DesktopDiagnosticCode.ActionTrustDenied, harness.Codes);
    }

    [Fact]
    public async Task ACancelledOrStaleProgramConfirmationStartsNothing()
    {
        await using HostHarness harness = await PublishedAsync();
        await harness.ClickAsync("a.ps1", "Run");
        harness.Ui.Answer(false);
        await harness.CompleteActionAsync();

        await harness.ClickAsync("a.ps1", "Run");
        await harness.PublishAsync("a.ps1", OutputText.Menu);
        harness.Ui.Answer(true);
        await harness.CompleteActionAsync();

        Assert.Equal(0, harness.Ops.CommandEngineCalls);
        Assert.Contains(DesktopDiagnosticCode.ActionCancelledByUser, harness.Codes);
        Assert.Contains(DesktopDiagnosticCode.ActionStale, harness.Codes);
    }

    [Fact]
    public async Task OnlyOneActionIsInProgressPerHost()
    {
        await using HostHarness harness = await PublishedAsync();
        await harness.ClickAsync("a.ps1", "Open");
        MenuEntry run = harness.Entry("a.ps1", "Run");
        harness.Shell.Plugin("a.ps1").Click(run.Command!);
        Assert.Single(harness.Ui.Confirmations);
        Assert.Contains(DesktopDiagnosticCode.ActionBusy, harness.Codes);
        harness.Ui.Answer(false);
        await harness.CompleteActionAsync();
        Assert.False(harness.Host.Actions.IsBusy);
    }

    [Fact]
    public async Task AnUnconfirmedCleanupDisablesFurtherProgramsForTheHost()
    {
        await using HostHarness harness = await PublishedAsync(others: "b.ps1");
        await harness.PublishAsync("b.ps1", OutputText.Menu);
        harness.Ops.AutoCompleteCommand = _ => CommandActionStatus.CleanupIncomplete;
        await harness.ClickAsync("a.ps1", "Run");
        harness.Ui.Answer(true);
        await harness.CompleteActionAsync();
        Assert.Contains(DesktopDiagnosticCode.CommandCleanupIncomplete, harness.Codes);
        Assert.Equal(PluginEligibility.CleanupBlocked, harness.Host.Snapshot.Find(Id("a.ps1"))!.Eligibility);

        // Another plugin's program is refused without a confirmation.
        await harness.ClickAsync("b.ps1", "Run");
        await harness.CompleteActionAsync();
        Assert.Single(harness.Ui.Confirmations);
        Assert.Equal(1, harness.Ops.CommandEngineCalls);
    }

    [Fact]
    public async Task ShutdownCancelsARunningProgram()
    {
        await using HostHarness harness = await PublishedAsync();
        await harness.ClickAsync("a.ps1", "Run");
        harness.Ui.Answer(true);
        await harness.Scheduling.SettleAsync();
        FakeCommand command = Assert.Single(harness.Ops.ActiveCommands);

        HostShutdownResult result = await harness.Host.ShutdownAsync();
        Assert.True(command.Token.IsCancellationRequested);
        Assert.True(result.IsComplete);
        Assert.True(harness.Host.Actions.Current.IsCompleted);
    }

    [Fact]
    public async Task AProgramThatDoesNotEndMakesShutdownIncomplete()
    {
        await using HostHarness harness = await PublishedAsync(new PluginSchedulerOptions { ShutdownTimeout = TimeSpan.Zero });
        harness.Ops.RunsHonorCancellation = false;
        await harness.ClickAsync("a.ps1", "Run");
        harness.Ui.Answer(true);
        await harness.Scheduling.SettleAsync();

        HostShutdownResult result = await harness.Host.ShutdownAsync();
        Assert.False(result.IsComplete);
        Assert.False(result.ActionEnded);
        Assert.Equal([Id("a.ps1")], result.OutstandingRuns);
        Assert.Contains(DesktopDiagnosticCode.ShutdownIncomplete, harness.Codes);
    }
}
