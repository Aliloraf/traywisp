using TrayWisp.Core.Plugins;
using TrayWisp.Core.Scheduling;
using TrayWisp.Desktop.Tray;
using TrayWisp.Runtime.Scheduling;
using TrayWisp.Runtime.Tests.Scheduling;
using Xunit;

namespace TrayWisp.Desktop.Tests;

// The host's lifecycle and its consumption of scheduler snapshots, with a fake notification area and a manual UI thread.
public sealed class TrayHostTests
{
    private static PluginId Id(string value) => PluginId.Create(value);

    [Fact]
    public async Task StartingShowsTheHostIconAndOneIconPerPlugin()
    {
        await using var harness = new HostHarness();
        harness.Ops.Add("pending.ps1");
        await harness.StartAsync("a.ps1", "b.ps1");

        Assert.Equal(SchedulerLifecycle.Running, harness.Scheduling.Snapshot.Lifecycle);
        Assert.Equal(["host", "plugin:a.ps1", "plugin:b.ps1", "plugin:pending.ps1"], harness.Shell.Live.Select(icon => icon.Key).Order(StringComparer.Ordinal));
        Assert.Equal(IconVisual.Host, harness.Shell.Host.Current.Visual);
        Assert.Equal(IconVisual.Pending, harness.Shell.Plugin("pending.ps1").Current.Visual);

        // Nothing ran: interval-less plugins wait for a refresh, and the pending one is never launched.
        Assert.Empty(harness.Ops.Runs);
    }

    [Fact]
    public async Task SnapshotsAreCoalescedIntoOneQueuedDelivery()
    {
        await using var harness = new HostHarness();
        await harness.StartAsync("a.ps1");
        int posts = harness.Host.Observer.Posts;

        // Many revisions while the UI thread is busy: at most one delivery waits, and it applies the latest snapshot.
        for (int i = 0; i < 20; i++)
        {
            harness.Scheduling.Scheduler.SetEnabled(Id("a.ps1"), enabled: i % 2 == 0);
        }

        await harness.Scheduling.SettleAsync();
        await WaitUntilAsync(() => harness.Dispatcher.Pending > 0);
        await Task.Delay(50, HostHarness.Token);
        Assert.Equal(1, harness.Dispatcher.Pending);
        Assert.True(harness.Host.Observer.Posts - posts <= 2);
        harness.Dispatcher.RunAll();
        await harness.SettleAsync();
        Assert.Equal(harness.Scheduling.Snapshot.Revision, harness.Host.Snapshot.Revision);
        Assert.Equal(IconVisual.Unavailable, harness.Shell.Plugin("a.ps1").Current.Visual);
    }

    [Fact]
    public async Task AStaleDeliveryNeverRestoresRemovedOutputOrIcons()
    {
        await using var harness = new HostHarness();
        await harness.StartAsync("a.ps1", "b.ps1");
        await harness.PublishAsync("a.ps1", OutputText.Menu);
        PluginSchedulerSnapshot old = harness.Host.Snapshot;

        harness.Ops.Delete("b.ps1");
        harness.Ops.Revoke("a.ps1");
        harness.Scheduling.Scheduler.NotifyTrustChanged(Id("a.ps1"));
        await harness.Scheduling.RescanAsync();
        await harness.SettleAsync();
        Assert.DoesNotContain(harness.Shell.Live, icon => icon.Key == "plugin:b.ps1");
        Assert.Null(harness.Host.Snapshot.Find(Id("a.ps1"))!.Output);

        // A late delivery of the older snapshot changes nothing.
        int created = harness.Shell.Created.Count;
        harness.Host.Apply(old);
        Assert.Equal(created, harness.Shell.Created.Count);
        Assert.DoesNotContain(harness.Shell.Live, icon => icon.Key == "plugin:b.ps1");
        Assert.Contains(harness.Shell.Plugin("a.ps1").OpenMenu().Entries, entry => entry.Text == "(No output available.)");
    }

    [Fact]
    public async Task RemovalDisposesAnIconAndReappearanceCreatesANewOne()
    {
        await using var harness = new HostHarness();
        await harness.StartAsync("a.ps1");
        FakeTrayIcon first = harness.Shell.Plugin("a.ps1");

        harness.Ops.Delete("a.ps1");
        await harness.Scheduling.RescanAsync();
        await harness.SettleAsync();
        Assert.True(first.Disposed);
        Assert.Single(harness.Shell.Live);

        harness.Ops.Add("a.ps1");
        await harness.Scheduling.RescanAsync();
        await harness.SettleAsync();
        FakeTrayIcon second = harness.Shell.Plugin("a.ps1");
        Assert.NotSame(first, second);
        Assert.Equal(1, harness.Shell.Created.Count(icon => icon.Key == "plugin:a.ps1" && !icon.Disposed));
    }

    [Fact]
    public async Task UnchangedPluginsAreNotUpdatedAgain()
    {
        await using var harness = new HostHarness();
        await harness.StartAsync("a.ps1", "b.ps1");
        int updates = harness.Shell.Plugin("b.ps1").Updates.Count;
        await harness.PublishAsync("a.ps1", "A\n");
        Assert.Equal(updates, harness.Shell.Plugin("b.ps1").Updates.Count);
        Assert.StartsWith("A\n", harness.Shell.Plugin("a.ps1").Current.ToolTip, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ASchedulerFaultFailsClosedAndIsReportedOnce()
    {
        await using var harness = new HostHarness();
        await harness.StartAsync("a.ps1");
        await harness.PublishAsync("a.ps1", OutputText.Menu);
        MenuEntry reload = harness.Entry("a.ps1", "Reload");

        harness.Ops.RunThrows = _ => new InvalidOperationException("engine bug");
        harness.Scheduling.Refresh("a.ps1");
        await harness.AdvanceAsync(PluginSchedulingPolicy.MinimumRelaunchDelay);
        Assert.Equal(SchedulerLifecycle.Faulted, harness.Host.Snapshot.Lifecycle);
        Assert.Equal(IconVisual.HostWarning, harness.Shell.Host.Current.Visual);
        Assert.Single(harness.Codes, code => code == DesktopDiagnosticCode.SchedulerFaulted);
        Assert.Single(harness.Shell.Notifications, notification => notification.Kind == NotificationKind.Error);

        // No new scheduler, and a stale action does nothing.
        int runs = harness.Ops.Runs.Count;
        harness.Shell.Plugin("a.ps1").Click(reload.Command!);
        await harness.CompleteActionAsync();
        Assert.Equal(runs, harness.Ops.Runs.Count);
        Assert.Contains(DesktopDiagnosticCode.RefreshRejected, harness.Codes);
        await harness.SettleAsync();
        Assert.Single(harness.Codes, code => code == DesktopDiagnosticCode.SchedulerFaulted);
    }

    [Fact]
    public async Task IconCreationFailuresAreReportedOnceAndRetried()
    {
        await using var harness = new HostHarness();
        harness.Shell.FailCreate = key => key == "plugin:a.ps1";
        await harness.StartAsync("a.ps1", "b.ps1");
        Assert.DoesNotContain(harness.Shell.Live, icon => icon.Key == "plugin:a.ps1");
        Assert.Contains(harness.Shell.Live, icon => icon.Key == "plugin:b.ps1");
        Assert.Single(harness.Codes, code => code == DesktopDiagnosticCode.IconCreationFailed);

        harness.Scheduling.Scheduler.SetEnabled(Id("b.ps1"), enabled: false);
        await harness.SettleAsync();
        Assert.Single(harness.Codes, code => code == DesktopDiagnosticCode.IconCreationFailed);

        harness.Shell.FailCreate = null;
        harness.Scheduling.Scheduler.SetEnabled(Id("b.ps1"), enabled: true);
        await harness.SettleAsync();
        Assert.Single(harness.Shell.Live, icon => icon.Key == "plugin:a.ps1");
    }

    [Fact]
    public async Task AFailureToCreateTheHostIconFailsStartupWithoutStartingTheScheduler()
    {
        await using var harness = new HostHarness();
        harness.Shell.FailCreate = key => key == TrayHost.HostIconKey;
        await Assert.ThrowsAsync<System.ComponentModel.Win32Exception>(() => harness.Host.StartAsync());
        Assert.Equal(SchedulerLifecycle.NotStarted, harness.Scheduling.Snapshot.Lifecycle);
        HostShutdownResult result = await harness.Host.ShutdownAsync();
        Assert.True(result.IsComplete);
        Assert.Equal(SchedulerLifecycle.Stopped, harness.Scheduling.Snapshot.Lifecycle);
        Assert.Empty(harness.Shell.Live);
    }

    [Fact]
    public async Task ARestartOfTheNotificationAreaRunsAndRecreatesNothing()
    {
        await using var harness = new HostHarness();
        await harness.StartAsync("a.ps1", "b.ps1");
        int created = harness.Shell.Created.Count;
        long revision = harness.Scheduling.Snapshot.Revision;

        harness.Shell.RaiseRestart();
        harness.Shell.RaiseRestart();
        await harness.SettleAsync();
        Assert.Equal(created, harness.Shell.Created.Count);
        Assert.Equal(3, harness.Shell.Live.Count());
        Assert.Empty(harness.Ops.Runs);
        Assert.Equal(0, harness.Ops.CommandEngineCalls);
        Assert.Equal(revision, harness.Scheduling.Snapshot.Revision);
        Assert.Equal(2, harness.Codes.Count(code => code == DesktopDiagnosticCode.NotificationAreaRestarted));
    }

    [Fact]
    public async Task ExitBeforeStartupCompletesStartsNothing()
    {
        await using var harness = new HostHarness();
        harness.Ops.Add("a.ps1");
        harness.Ops.Approve("a.ps1");
        harness.Ops.DiscoverGate = new Gate();
        Task starting = harness.Host.StartAsync();
        await harness.Ops.DiscoverGate.Entered.WaitAsync(TimeSpan.FromSeconds(30), HostHarness.Token);

        Task<HostShutdownResult> shutdown = harness.Host.ShutdownAsync();
        harness.Ops.DiscoverGate.Release();
        HostShutdownResult result = await shutdown;
        await starting.WaitAsync(TimeSpan.FromSeconds(30), HostHarness.Token);
        Assert.True(result.IsComplete);
        Assert.Empty(harness.Shell.Live);
        Assert.DoesNotContain(harness.Shell.Created, icon => icon.Key.StartsWith("plugin:", StringComparison.Ordinal));
        Assert.Empty(harness.Ops.Runs);

        // Never started at all.
        await using var never = new HostHarness();
        Assert.True((await never.Host.ShutdownAsync()).IsComplete);
        await never.Host.StartAsync();
        Assert.Empty(never.Shell.Created);
    }

    [Fact]
    public async Task RepeatedAndConcurrentShutdownsShareOneShutdown()
    {
        await using var harness = new HostHarness();
        await harness.StartAsync("a.ps1");
        Task<HostShutdownResult> first = harness.Host.ShutdownAsync();
        Task<HostShutdownResult> second = harness.Host.ShutdownAsync();
        harness.Host.BeginEmergencyStop();
        Assert.Same(first, second);
        Assert.True((await first).IsComplete);
        Assert.All(harness.Shell.Created, icon => Assert.True(icon.Disposed));
        Assert.Equal(1, harness.Ui.Closed);
    }

    [Fact]
    public async Task ShutdownCancelsAnActiveRunAndPublishesNothingLate()
    {
        await using var harness = new HostHarness();
        await harness.StartAsync("a.ps1");
        harness.Scheduling.Refresh("a.ps1");
        await harness.SettleAsync();
        FakeRun run = Assert.Single(harness.Ops.ActiveRuns);

        HostShutdownResult result = await harness.Host.ShutdownAsync();
        Assert.True(run.CancellationRequested);
        Assert.True(result.IsComplete);
        Assert.Equal(SchedulerLifecycle.Stopped, harness.Scheduling.Snapshot.Lifecycle);

        // Deliveries after shutdown change nothing, and menus no longer act.
        int created = harness.Shell.Created.Count;
        harness.Dispatcher.RunAll();
        harness.Host.Apply(harness.Scheduling.Snapshot);
        Assert.Equal(created, harness.Shell.Created.Count);
        Assert.All(harness.Shell.Created, icon => Assert.True(icon.Disposed && icon.Deactivated));
        harness.Shell.Created[0].LateClick(new HostMenuCommand(HostCommandKind.RefreshPlugin, Id("a.ps1")));
        Assert.Single(harness.Ops.Runs);
    }

    [Fact]
    public async Task AnIncompleteShutdownIsReportedHonestly()
    {
        await using var harness = new HostHarness(new PluginSchedulerOptions { ShutdownTimeout = TimeSpan.Zero });
        harness.Ops.RunsHonorCancellation = false;
        await harness.StartAsync("a.ps1");
        harness.Scheduling.Refresh("a.ps1");
        await harness.SettleAsync();

        HostShutdownResult result = await harness.Host.ShutdownAsync();
        Assert.False(result.IsComplete);
        Assert.Equal([Id("a.ps1")], result.OutstandingRuns);
        Assert.Contains(DesktopDiagnosticCode.ShutdownIncomplete, harness.Codes);
        Assert.All(harness.Shell.Created, icon => Assert.True(icon.Disposed));
    }

    [Fact]
    public async Task UnresolvedCleanupMakesShutdownIncomplete()
    {
        await using var harness = new HostHarness();
        await harness.StartAsync("a.ps1");
        harness.Scheduling.Refresh("a.ps1");
        await harness.SettleAsync();
        await harness.Scheduling.CompleteAsync("a.ps1", RunOutcome.CleanupIncomplete);

        HostShutdownResult result = await harness.Host.ShutdownAsync();
        Assert.False(result.IsComplete);
        Assert.Equal(1, result.Stop!.UnresolvedCleanupIncidents);
        Assert.Empty(result.OutstandingRuns);
    }

    [Fact]
    public async Task HostCommandsUseTheOrdinarySchedulerPaths()
    {
        await using var harness = new HostHarness();
        await harness.StartAsync("a.ps1");
        FakeTrayIcon icon = harness.Shell.Plugin("a.ps1");
        MenuEntry refresh = HostHarness.Find(icon.OpenMenu().Entries, "Refresh now")!;
        Assert.Equal(MenuOrigin.Host, refresh.Origin);
        icon.Click(refresh.Command!);
        await harness.SettleAsync();
        Assert.Single(harness.Ops.Runs);

        int scans = harness.Ops.Scans;
        int checks = harness.Ops.TrustChecks;
        harness.Shell.Host.Click(new HostMenuCommand(HostCommandKind.Reconcile));
        await harness.SettleAsync();
        Assert.True(harness.Ops.Scans > scans);
        Assert.True(harness.Ops.TrustChecks > checks);

        harness.Shell.Host.Click(new HostMenuCommand(HostCommandKind.ShowStatus));
        harness.Shell.Host.Click(new HostMenuCommand(HostCommandKind.ShowApprovalHelp));
        icon.Click(HostHarness.Find(icon.OpenMenu().Entries, "Plugin information\u2026")!.Command!);
        Assert.Equal([InformationKind.Status, InformationKind.ApprovalHelp, InformationKind.Plugin], harness.Ui.Information.Select(window => window.Kind));

        bool exit = false;
        harness.Host.ExitRequested += () => exit = true;
        harness.Shell.Host.Click(HostHarness.Find(harness.Shell.Host.OpenMenu().Entries, "Exit TrayWisp")!.Command!);
        Assert.True(exit);
    }

    [Fact]
    public async Task ApprovalChangesThroughTheCommandLineAreReflectedAfterReconciliation()
    {
        await using var harness = new HostHarness();
        harness.Ops.Add("a.ps1");
        await harness.StartAsync();
        Assert.Equal(IconVisual.Pending, harness.Shell.Plugin("a.ps1").Current.Visual);

        // Approved by another process (traywisp approve), then Reconcile now.
        harness.Ops.Approve("a.ps1");
        harness.Shell.Host.Click(new HostMenuCommand(HostCommandKind.Reconcile));
        await harness.SettleAsync();
        Assert.Equal(IconVisual.Normal, harness.Shell.Plugin("a.ps1").Current.Visual);
        await harness.PublishAsync("a.ps1", "A\n");

        // Revoked by another process: Reconcile now withdraws the output.
        harness.Ops.Revoke("a.ps1");
        harness.Shell.Host.Click(new HostMenuCommand(HostCommandKind.Reconcile));
        await harness.SettleAsync();
        Assert.Equal(IconVisual.Pending, harness.Shell.Plugin("a.ps1").Current.Visual);
        Assert.Null(harness.Host.Snapshot.Find(Id("a.ps1"))!.Output);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(HostHarness.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        while (!condition())
        {
            await Task.Delay(1, timeout.Token);
        }
    }
}
