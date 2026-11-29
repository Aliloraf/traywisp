using TrayWisp.Core.Plugins;
using TrayWisp.Core.Scheduling;
using TrayWisp.Desktop.Tray;
using TrayWisp.Runtime.Scheduling;
using TrayWisp.Runtime.Tests.Scheduling;
using Xunit;

namespace TrayWisp.Desktop.Tests;

// Native failures while the host runs and while it stops: what is recorded as applied, what is retried, and that no failed
// native step ever prevents a cancellation.
public sealed class NativeFailureTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);

    private const string A = "plugin:a.ps1";

    private static CancellationToken Token => HostHarness.Token;

    private static PluginId Id(string value) => PluginId.Create(value);

    private static int Count(HostHarness harness, DesktopDiagnosticCode code) => harness.Codes.Count(candidate => candidate == code);

    // Any snapshot change that does not concern a.ps1.
    private static async Task ChangeOtherAsync(HostHarness harness, int round)
    {
        harness.Scheduling.Scheduler.SetEnabled(Id("b.ps1"), enabled: round % 2 != 0);
        await harness.SettleAsync();
    }

    [Fact]
    public async Task AFailedUpdateIsNotRecordedAsAppliedAndIsRetriedWithLaterSnapshots()
    {
        await using var harness = new HostHarness();
        await harness.StartAsync("a.ps1", "b.ps1");
        FakeTrayIcon icon = harness.Shell.Plugin("a.ps1");
        harness.Shell.FailUpdate = key => key == A;
        await harness.PublishAsync("a.ps1", "New title\n");
        (IconVisual Visual, string ToolTip) old = icon.Current;
        Assert.DoesNotContain("New title", old.ToolTip, StringComparison.Ordinal);

        // Later snapshots in which a.ps1 is exactly the same try again, and the failure is reported once.
        int attempts = icon.UpdateAttempts;
        for (int round = 0; round < 10; round++)
        {
            await ChangeOtherAsync(harness, round);
        }

        Assert.True(icon.UpdateAttempts > attempts);
        Assert.Equal(1, Count(harness, DesktopDiagnosticCode.IconUpdateFailed));
        Assert.Equal(old, icon.Current);

        harness.Shell.FailUpdate = null;
        await ChangeOtherAsync(harness, 10);
        Assert.StartsWith("New title", icon.Current.ToolTip, StringComparison.Ordinal);

        // Applied now: an unrelated change does not update it again, and a new failure is reported again.
        attempts = icon.UpdateAttempts;
        await ChangeOtherAsync(harness, 11);
        Assert.Equal(attempts, icon.UpdateAttempts);
        harness.Shell.FailUpdate = key => key == A;
        await harness.PublishAsync("a.ps1", "Newer title\n");
        Assert.Equal(2, Count(harness, DesktopDiagnosticCode.IconUpdateFailed));
        Assert.Single(harness.Shell.Created, created => created.Key == A);
    }

    [Fact]
    public async Task AfterAFailedUpdateThePreviousPresentationIsAppliedAgain()
    {
        await using var harness = new HostHarness();
        await harness.StartAsync("a.ps1", "b.ps1");
        FakeTrayIcon icon = harness.Shell.Plugin("a.ps1");
        (IconVisual Visual, string ToolTip) before = icon.Current;
        int updates = icon.Updates.Count;

        // The update may have been applied in part, so returning to the old presentation is a change too.
        harness.Shell.FailUpdate = key => key == A;
        harness.Scheduling.Scheduler.SetEnabled(Id("a.ps1"), enabled: false);
        await harness.SettleAsync();
        harness.Shell.FailUpdate = null;
        harness.Scheduling.Scheduler.SetEnabled(Id("a.ps1"), enabled: true);
        await harness.SettleAsync();
        Assert.True(icon.Updates.Count > updates);
        Assert.Equal(before, icon.Current);
    }

    [Fact]
    public async Task AHostIconUpdateFailureIsReportedOnceAndRetried()
    {
        await using var harness = new HostHarness();
        await harness.StartAsync("a.ps1", "b.ps1");
        FakeTrayIcon host = harness.Shell.Host;
        harness.Shell.FailUpdate = key => key == TrayHost.HostIconKey;
        harness.Ops.RootProblem = new SchedulerDiagnostic(PluginDiagnosticSeverity.Warning, SchedulerDiagnosticCode.RootUnavailable, "gone");
        for (int i = 0; i < 5; i++)
        {
            await harness.Scheduling.RescanAsync();
            await harness.SettleAsync();
        }

        // The plugins are presented all the same.
        Assert.Equal(1, Count(harness, DesktopDiagnosticCode.IconUpdateFailed));
        Assert.Equal(IconVisual.Host, host.Current.Visual);
        Assert.Equal(IconVisual.Unavailable, harness.Shell.Plugin("a.ps1").Current.Visual);

        harness.Shell.FailUpdate = null;
        await harness.Scheduling.RescanAsync();
        await harness.SettleAsync();
        Assert.Equal(IconVisual.HostWarning, host.Current.Visual);
    }

    [Fact]
    public async Task AfterAFailedHostIconUpdateThePreviousPresentationIsAppliedAgain()
    {
        await using var harness = new HostHarness();
        await harness.StartAsync("a.ps1");
        FakeTrayIcon host = harness.Shell.Host;
        (IconVisual Visual, string ToolTip) before = host.Current;
        harness.Shell.FailUpdate = key => key == TrayHost.HostIconKey;
        harness.Ops.RootProblem = new SchedulerDiagnostic(PluginDiagnosticSeverity.Warning, SchedulerDiagnosticCode.RootUnavailable, "gone");
        await harness.Scheduling.RescanAsync();
        await harness.SettleAsync();
        Assert.Equal(1, Count(harness, DesktopDiagnosticCode.IconUpdateFailed));
        int updates = host.Updates.Count;

        // The failed update may have been applied in part, so the old presentation is applied, not assumed.
        harness.Shell.FailUpdate = null;
        harness.Ops.RootProblem = null;
        await harness.Scheduling.RescanAsync();
        await harness.SettleAsync();
        Assert.True(host.Updates.Count > updates);
        Assert.Equal(before, host.Current);
    }

    [Fact]
    public async Task AnIconThatCannotBeRemovedStaysOwnedAndIsNeverDuplicated()
    {
        await using var harness = new HostHarness();
        await harness.StartAsync("a.ps1", "b.ps1");
        FakeTrayIcon first = harness.Shell.Plugin("a.ps1");
        harness.Shell.FailDispose = key => key == A;
        harness.Ops.Delete("a.ps1");
        await harness.Scheduling.RescanAsync();
        await harness.SettleAsync();
        Assert.False(first.Disposed);
        Assert.True(first.Deactivated);

        // The plugin reappears: still the old native icon, so no second one; the failure is reported once.
        harness.Ops.Add("a.ps1");
        for (int i = 0; i < 5; i++)
        {
            await harness.Scheduling.RescanAsync();
            await harness.SettleAsync();
            await ChangeOtherAsync(harness, i);
        }

        Assert.Single(harness.Shell.Created, icon => icon.Key == A);
        Assert.Equal(1, Count(harness, DesktopDiagnosticCode.IconRemovalFailed));

        harness.Shell.FailDispose = null;
        await ChangeOtherAsync(harness, 5);
        Assert.True(first.Disposed);
        Assert.Single(harness.Shell.Live, icon => icon.Key == A);
        Assert.Equal(2, harness.Shell.Created.Count(icon => icon.Key == A));
    }

    [Fact]
    public async Task IconsThatCannotBeRemovedStayWithinTheIconBudget()
    {
        await using var harness = new HostHarness();
        string[] first = [.. Enumerable.Range(0, TrayPresenter.MaxPluginIcons).Select(i => $"a{i:000}.ps1")];
        await harness.StartAsync(first);
        harness.Shell.FailDispose = key => key.StartsWith("plugin:a", StringComparison.Ordinal);
        for (int round = 0; round < 3; round++)
        {
            foreach (string id in round == 0 ? first : Enumerable.Range(0, 10).Select(i => $"r{round - 1}x{i}.ps1"))
            {
                harness.Ops.Delete(id);
            }

            foreach (string id in Enumerable.Range(0, 10).Select(i => $"r{round}x{i}.ps1"))
            {
                harness.Ops.Add(id);
            }

            await harness.Scheduling.RescanAsync();
            await harness.SettleAsync();
            Assert.True(harness.Shell.Live.Count() <= TrayPresenter.MaxPluginIcons + 1);
        }

        harness.Shell.FailDispose = null;
        await ChangeAsync(harness);
        Assert.Equal(10 + 1, harness.Shell.Live.Count());

        static async Task ChangeAsync(HostHarness harness)
        {
            harness.Scheduling.Scheduler.SetEnabled(PluginId.Create("r2x0.ps1"), enabled: false);
            await harness.SettleAsync();
        }
    }

    [Fact]
    public async Task ARestartOfTheNotificationAreaIsRecordedWithoutClaimingThatItSucceeded()
    {
        await using var harness = new HostHarness();
        await harness.StartAsync("a.ps1");
        harness.Shell.RaiseRestart();
        DesktopDiagnostic diagnostic = Assert.Single(harness.Diagnostics.Snapshot(), candidate => candidate.Code == DesktopDiagnosticCode.NotificationAreaRestarted);
        Assert.Contains("cannot confirm", diagnostic.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("restored", diagnostic.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("deactivate")]
    [InlineData("windows")]
    [InlineData("host-icon")]
    [InlineData("dispose")]
    [InlineData("all")]
    public async Task NativeTeardownFailuresNeverPreventTheCancellationOfRunsAndPrograms(string failing)
    {
        await using var harness = new HostHarness();
        await harness.StartAsync("a.ps1", "b.ps1");
        await harness.PublishAsync("a.ps1", OutputText.Menu);
        harness.Scheduling.Refresh("b.ps1");
        await harness.SettleAsync();
        await harness.ClickAsync("a.ps1", "Run");
        harness.Ui.Answer(true);
        await harness.Scheduling.SettleAsync();
        FakeRun run = Assert.Single(harness.Ops.ActiveRuns);
        FakeCommand command = Assert.Single(harness.Ops.ActiveCommands);

        // Every native step observes that the cancellations had been signalled before it.
        var observed = new List<bool>();
        bool Observe(bool fail)
        {
            observed.Add(run.CancellationRequested && command.Token.IsCancellationRequested);
            return fail;
        }

        bool Fails(string kind) => failing == kind || failing == "all";
        harness.Shell.FailDeactivate = _ => Observe(Fails("deactivate"));
        harness.Shell.FailUpdate = key => Observe(key == TrayHost.HostIconKey && Fails("host-icon"));
        harness.Shell.FailDispose = _ => Observe(Fails("dispose"));
        harness.Ui.FailCloseAll = Fails("windows");

        HostShutdownResult result = await harness.Host.ShutdownAsync().WaitAsync(Guard, Token);

        Assert.NotEmpty(observed);
        Assert.All(observed, Assert.True);
        Assert.True(run.CancellationRequested);
        Assert.True(result.Stop!.IsComplete);
        Assert.Equal(SchedulerLifecycle.Stopped, harness.Scheduling.Snapshot.Lifecycle);
        Assert.True(result.ActionEnded);
        Assert.False(result.MayLeaveProcesses);

        // The result reflects the failures, every step was attempted, and nothing acts any more.
        Assert.NotEmpty(result.Failures);
        Assert.False(result.IsComplete);
        Assert.Contains(DesktopDiagnosticCode.ShutdownStepFailed, harness.Codes);
        Assert.All(harness.Shell.Created, icon => Assert.True(icon.Deactivated));
        Assert.Equal(1, harness.Ui.Closed);
        int confirmations = harness.Ui.Confirmations.Count;
        harness.Shell.Created[0].LateClick(new HostMenuCommand(HostCommandKind.RefreshPlugin, Id("b.ps1")));
        harness.Dispatcher.RunAll();
        Assert.Equal(confirmations, harness.Ui.Confirmations.Count);
        Assert.Empty(harness.Ops.ActiveRuns);

        // What could not be removed is still owned and is removed by the next attempt.
        Assert.Equal(Fails("dispose"), harness.Shell.Live.Any());
        harness.Shell.FailDispose = null;
        harness.Ui.FailCloseAll = false;
        harness.Host.Dispose();
        Assert.Empty(harness.Shell.Live);
        Assert.Equal(2, harness.Ui.Closed);
    }

    [Fact]
    public async Task AnEmergencyStopSignalsEveryCancellationBeforeItReturnsEvenWhenNativeStepsFail()
    {
        await using var harness = new HostHarness();
        await harness.StartAsync("a.ps1");
        harness.Scheduling.Refresh("a.ps1");
        await harness.SettleAsync();
        FakeRun run = Assert.Single(harness.Ops.ActiveRuns);
        harness.Shell.FailDeactivate = _ => true;
        harness.Shell.FailUpdates = true;
        harness.Ui.FailCloseAll = true;
        harness.Host.BeginEmergencyStop();
        Assert.True(run.CancellationRequested);
        Assert.False((await harness.Host.ShutdownAsync().WaitAsync(Guard, Token)).IsComplete);
    }

    [Fact]
    public async Task AShutdownRequestedDuringAShutdownStepSharesIt()
    {
        await using var harness = new HostHarness();
        await harness.StartAsync("a.ps1");
        Task<HostShutdownResult>? nested = null;
        harness.Shell.FailDeactivate = _ =>
        {
            nested = harness.Host.ShutdownAsync();
            return false;
        };
        Task<HostShutdownResult> outer = harness.Host.ShutdownAsync();
        Assert.Same(outer, nested);
        Assert.True((await outer).IsComplete);
        Assert.Equal(1, harness.Ui.Closed);
    }
}
