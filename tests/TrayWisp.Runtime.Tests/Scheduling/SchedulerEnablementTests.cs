using System.Runtime.Versioning;
using TrayWisp.Core.Plugins;
using TrayWisp.Core.Scheduling;
using TrayWisp.Core.Trust;
using TrayWisp.Runtime.Execution;
using TrayWisp.Runtime.Preferences;
using TrayWisp.Runtime.Scheduling;
using TrayWisp.Runtime.Tests.Execution;
using Xunit;

namespace TrayWisp.Runtime.Tests.Scheduling;

// The host's enablement preferences in the scheduler: applied before a plugin can become due or eligible, at startup and when
// it reappears, and never an authorization. Launches are counted at the (fake or real) engine, not read from a status.
public sealed class SchedulerEnablementTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static PluginId Id(string value) => PluginId.Create(value);

    private static PluginSchedulerOptions Options(PluginEnablement? enablement) =>
        new() { ShutdownTimeout = TimeSpan.FromSeconds(5), InitialEnablement = enablement };

    private static PluginEnablement Disabled(params string[] ids) => PluginEnablement.Except(ids.Select(Id));

    [Fact]
    public async Task APluginDisabledBeforeTheStartNeverRuns()
    {
        await using var harness = new SchedulerHarness(Options(Disabled("OFF.1s.ps1")));
        harness.Ops.AutoComplete = _ => RunOutcome.Succeeded;
        await harness.StartAsync("off.1s.ps1", "on.1s.ps1");

        // Both are approved interval plugins, due at once; only the enabled one was passed to the engine.
        Assert.Equal(1, harness.Ops.Launches("on.1s.ps1"));
        Assert.Equal(1, harness.Ops.EngineCalls);
        ScheduledPlugin off = harness.Plugin("off.1s.ps1");
        Assert.False(off.IsEnabled);
        Assert.Equal(PluginEligibility.Disabled, off.Eligibility);
        Assert.Null(off.NextRefreshUtc);
        Assert.Equal(PluginTrustStatus.Approved, off.ObservedTrustStatus);

        await harness.AdvanceAsync(TimeSpan.FromMinutes(5));
        Assert.Equal(0, harness.Ops.Launches("off.1s.ps1"));
        Assert.True(harness.Ops.Launches("on.1s.ps1") > 10);
        Assert.Equal(RefreshRequestStatus.Disabled, harness.Refresh("off.1s.ps1"));
    }

    [Fact]
    public async Task WithoutPreferencesEveryNewPluginIsEnabledAsBefore()
    {
        await using var harness = new SchedulerHarness(Options(null));
        harness.Ops.AutoComplete = _ => RunOutcome.Succeeded;
        await harness.StartAsync("a.1s.ps1");
        Assert.Equal(1, harness.Ops.Launches("a.1s.ps1"));
        Assert.Equal(PluginCommandStatus.Applied, harness.Scheduler.SetEnabled(Id("a.1s.ps1"), enabled: false));
        harness.Ops.Delete("a.1s.ps1");
        await harness.RescanAsync();
        harness.Ops.Add("a.1s.ps1");
        await harness.RescanAsync();
        Assert.True(harness.Plugin("a.1s.ps1").IsEnabled);
        Assert.Equal(2, harness.Ops.Launches("a.1s.ps1"));
    }

    [Fact]
    public async Task ADisabledPluginStaysDisabledWhenItReappears()
    {
        await using var harness = new SchedulerHarness(Options(Disabled("off.1s.ps1")));
        harness.Ops.AutoComplete = _ => RunOutcome.Succeeded;
        await harness.StartAsync("off.1s.ps1", "later.1s.ps1");
        Assert.Equal(PluginCommandStatus.Applied, harness.Scheduler.SetEnabled(Id("later.1s.ps1"), enabled: false));
        int launched = harness.Ops.EngineCalls;
        foreach (string id in new[] { "off.1s.ps1", "later.1s.ps1" })
        {
            harness.Ops.Delete(id);
            await harness.RescanAsync();
            Assert.Null(harness.Snapshot.Find(Id(id)));
            harness.Ops.Add(id.ToUpperInvariant());
            await harness.RescanAsync();
            Assert.False(harness.Plugin(id).IsEnabled);
        }

        await harness.AdvanceAsync(TimeSpan.FromMinutes(1));
        Assert.Equal(launched, harness.Ops.EngineCalls);
    }

    [Fact]
    public async Task APreferenceSetWhileAPluginIsNotTrackedIsRemembered()
    {
        await using var harness = new SchedulerHarness(Options(PluginEnablement.AllEnabled));
        harness.Ops.AutoComplete = _ => RunOutcome.Succeeded;
        await harness.StartAsync();
        Assert.Equal(PluginCommandStatus.UnknownPlugin, harness.Scheduler.SetEnabled(Id("new.1s.ps1"), enabled: false));
        harness.Ops.Add("new.1s.ps1");
        harness.Ops.Approve("new.1s.ps1");
        await harness.RescanAsync();
        Assert.False(harness.Plugin("new.1s.ps1").IsEnabled);
        Assert.Equal(0, harness.Ops.EngineCalls);
    }

    [Fact]
    public async Task UnknownPreferencesStartNothingUntilTheyAreKnown()
    {
        await using var harness = new SchedulerHarness(Options(PluginEnablement.AllDisabled));
        harness.Ops.AutoComplete = _ => RunOutcome.Succeeded;
        await harness.StartAsync("a.1s.ps1", "b.1s.ps1");
        await harness.AdvanceAsync(TimeSpan.FromMinutes(1));
        Assert.Equal(0, harness.Ops.EngineCalls);
        Assert.All(harness.Snapshot.Plugins, plugin => Assert.False(plugin.IsEnabled));
        Assert.Equal(RefreshRequestStatus.Disabled, harness.Refresh("a.1s.ps1"));

        Assert.Equal(PluginCommandStatus.Applied, harness.Scheduler.ApplyEnablement(Disabled("b.1s.ps1")));
        await harness.SettleAsync();
        Assert.Equal(1, harness.Ops.Launches("a.1s.ps1"));
        Assert.Equal(0, harness.Ops.Launches("b.1s.ps1"));
        Assert.Equal(PluginCommandStatus.Unchanged, harness.Scheduler.ApplyEnablement(Disabled("b.1s.ps1")));

        // Remembered for plugins that reappear or are new.
        harness.Ops.Delete("b.1s.ps1");
        await harness.RescanAsync();
        harness.Ops.Add("b.1s.ps1");
        harness.Ops.Add("new.ps1");
        await harness.RescanAsync();
        Assert.False(harness.Plugin("b.1s.ps1").IsEnabled);
        Assert.True(harness.Plugin("new.ps1").IsEnabled);
        Assert.Equal(0, harness.Ops.Launches("b.1s.ps1"));
    }

    [Fact]
    public async Task ApplyingPreferencesDisablesRunningPluginsAsSetEnabledDoes()
    {
        await using var harness = new SchedulerHarness(Options(PluginEnablement.AllEnabled));
        await harness.StartAsync("a.1s.ps1");
        FakeRun run = Assert.Single(harness.Ops.ActiveRuns);
        Assert.Equal(PluginCommandStatus.Applied, harness.Scheduler.ApplyEnablement(PluginEnablement.AllDisabled));
        await harness.SettleAsync();
        Assert.True(run.IsCompleted);
        Assert.Null(harness.Plugin("a.1s.ps1").Output);
        Assert.Equal(PluginEligibility.Disabled, harness.Plugin("a.1s.ps1").Eligibility);
    }

    [Fact]
    public async Task EnablingApprovesNothing()
    {
        await using var harness = new SchedulerHarness(Options(Disabled("pending.1s.ps1")));
        harness.Ops.Add("pending.1s.ps1");
        await harness.StartAsync();
        Assert.Equal(PluginCommandStatus.Applied, harness.Scheduler.SetEnabled(Id("pending.1s.ps1"), enabled: true));
        await harness.AdvanceAsync(TimeSpan.FromMinutes(1));
        Assert.Equal(0, harness.Ops.EngineCalls);
        Assert.Null(harness.Ops.ApprovalOf("pending.1s.ps1"));
        Assert.Equal(PluginEligibility.PendingApproval, harness.Plugin("pending.1s.ps1").Eligibility);
    }

    [Fact]
    public async Task EnablingNeverLiftsACleanupBlock()
    {
        await using var harness = new SchedulerHarness(Options(PluginEnablement.AllEnabled));
        await harness.StartAsync("a.1s.ps1");
        await harness.CompleteAsync("a.1s.ps1", RunOutcome.CleanupIncomplete);
        Assert.Single(harness.Snapshot.CleanupBlocks);
        harness.Scheduler.SetEnabled(Id("a.1s.ps1"), enabled: false);
        harness.Scheduler.SetEnabled(Id("a.1s.ps1"), enabled: true);
        harness.Scheduler.ApplyEnablement(PluginEnablement.AllDisabled);
        harness.Scheduler.ApplyEnablement(PluginEnablement.AllEnabled);
        await harness.AdvanceAsync(TimeSpan.FromMinutes(1));
        Assert.Single(harness.Snapshot.CleanupBlocks);
        Assert.Equal(PluginEligibility.CleanupBlocked, harness.Plugin("a.1s.ps1").Eligibility);
        Assert.Equal(1, harness.Ops.EngineCalls);
    }

    [Fact]
    public async Task PreferencesAreNotAppliedBeforeTheStartOrAfterTheStop()
    {
        await using var harness = new SchedulerHarness(Options(PluginEnablement.AllEnabled));
        Assert.Equal(PluginCommandStatus.NotRunning, harness.Scheduler.ApplyEnablement(PluginEnablement.AllDisabled));
        Assert.Equal(PluginCommandStatus.NotRunning, harness.Scheduler.SetEnabled(Id("a.ps1"), enabled: false));
        await harness.StartAsync("a.ps1");
        Assert.True(harness.Plugin("a.ps1").IsEnabled);
        await harness.Scheduler.StopAsync(Token);
        Assert.Equal(PluginCommandStatus.NotRunning, harness.Scheduler.ApplyEnablement(PluginEnablement.AllDisabled));
    }

    // The same with the real store, scheduler, trust service and engine: the helper process is never started.
    [Fact]
    [SupportedOSPlatform("windows")]
    public async Task ARestoredDisabledPreferencePreventsARealLaunch()
    {
        using ExecutionTestEnvironment env = ExecutionTestEnvironment.Create();
        string settings = Path.Combine(env.Trust.Base, "settings");
        string offMarker = env.MarkerPath("off");
        string onMarker = env.MarkerPath("on");
        env.Write("off.1h.ps1", $"write-file {offMarker}|ran", "out Off");
        env.Write("on.1h.ps1", $"write-file {onMarker}|ran", "out On");
        env.Trust.Approve(env.TrustService, "off.1h.ps1");
        env.Trust.Approve(env.TrustService, "on.1h.ps1");
        Assert.Equal(PreferenceWriteStatus.Saved, new PluginPreferenceStore(settings).SetEnabled(env.Root, Id("off.1h.ps1"), enabled: false, Token).Status);

        PluginExecutionService execution = env.Service();
        var options = new PluginSchedulerOptions { ReconciliationInterval = TimeSpan.FromHours(1), InitialEnablement = new PluginPreferenceStore(settings).Read(env.Root, Token).Enablement };
        await using var scheduler = new PluginScheduler(execution, env.Root, options);
        Assert.Same(env.TrustService, scheduler.TrustService);
        await scheduler.StartAsync(Token).WaitAsync(Bound, Token);
        PluginSchedulerSnapshot snapshot = scheduler.Snapshot;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(Bound);
        while (snapshot.Find(Id("on.1h.ps1"))?.Output is null)
        {
            snapshot = await scheduler.WaitForChangeAsync(snapshot.Revision, timeout.Token);
        }

        Assert.Equal(1, env.ProcessStarts);
        Assert.True(File.Exists(onMarker));
        Assert.False(File.Exists(offMarker));
        ScheduledPlugin off = snapshot.Find(Id("off.1h.ps1"))!;
        Assert.Equal(PluginTrustStatus.Approved, off.ObservedTrustStatus);
        Assert.Equal(PluginEligibility.Disabled, off.Eligibility);
        Assert.Null(off.LastRun);
    }
}
