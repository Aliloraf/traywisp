using TrayWisp.Core.Plugins;
using TrayWisp.Core.Scheduling;
using TrayWisp.Core.Trust;
using TrayWisp.Runtime.Execution;
using TrayWisp.Runtime.Scheduling;
using Xunit;

namespace TrayWisp.Runtime.Tests.Scheduling;

// The host's preferences at their capacity: what the scheduler tracks always is what the resulting preferences say, whatever
// was requested. Runs, actions, launches and cancellations are observed at the fake engine, not read from a status.
public sealed class SchedulerEnablementCapacityTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static PluginId Id(string value) => PluginId.Create(value);

    private static PluginSchedulerOptions Options(PluginEnablement? enablement) =>
        new() { ShutdownTimeout = TimeSpan.FromSeconds(5), InitialEnablement = enablement };

    private static IEnumerable<PluginId> Others(int count) => Enumerable.Range(0, count).Select(i => Id($"other{i}.ps1"));

    // Enabled by default, with room for that many further disabled plugins.
    private static PluginEnablement Disabled(int room = 0) => PluginEnablement.Except(Others(PluginEnablement.MaxExceptions - room));

    // Disabled by default, with as many enabled plugins as can be recorded.
    private static PluginEnablement FullEnabled() =>
        Others(PluginEnablement.MaxExceptions).Aggregate(PluginEnablement.AllDisabled, static (current, id) => current.With(id, enabled: true));

    private static void ForEach(Action<string> check, params string[] ids)
    {
        foreach (string id in ids)
        {
            check(id);
        }
    }

    [Fact]
    public async Task DisablingOneMoreThanCanBeRecordedDisablesEveryPluginAtOnce()
    {
        await using var harness = new SchedulerHarness(Options(Disabled()));
        await harness.StartAsync("a.1m.ps1", "b.ps1", "blocked.ps1", "running.1s.ps1", "c.ps1");
        await SchedulerActionTests.PublishAsync(harness, "b.ps1");
        harness.Refresh("blocked.ps1");
        await harness.SettleAsync();
        await harness.CompleteAsync("blocked.ps1", RunOutcome.CleanupIncomplete);
        Assert.Equal(RefreshRequestStatus.Accepted, harness.Refresh("running.1s.ps1"));
        FakeRun[] active = [.. harness.Ops.ActiveRuns];
        Assert.Equal(2, active.Length);
        int calls = harness.Ops.EngineCalls;
        long revision = harness.Plugin("b.ps1").LifecycleRevision;

        Assert.Equal(PluginCommandStatus.AllDisabled, harness.Scheduler.SetEnabled(Id("c.ps1"), enabled: false));

        // In the same step, before any background work: every entry is disabled, output withdrawn, pending refreshes dropped.
        Assert.All(harness.Snapshot.Plugins, plugin =>
        {
            Assert.False(plugin.IsEnabled);
            Assert.Null(plugin.Output);
            Assert.False(plugin.ManualRefreshPending);
            Assert.Null(plugin.NextRefreshUtc);
            Assert.NotEqual(PluginActivity.Queued, plugin.Activity);
        });
        Assert.True(harness.Plugin("b.ps1").LifecycleRevision > revision);
        Assert.Equal(0, harness.Snapshot.RetainedOutputCost);
        await harness.SettleAsync();
        Assert.All(active, run => Assert.True(run.IsCompleted));
        Assert.Empty(harness.Ops.ActiveRuns);
        ForEach(id => Assert.Equal(RefreshRequestStatus.Disabled, harness.Refresh(id)), "a.1m.ps1", "b.ps1", "running.1s.ps1", "c.ps1");

        // Nothing starts any more, and the cleanup block is kept.
        await harness.AdvanceAsync(TimeSpan.FromMinutes(10));
        Assert.Equal(calls, harness.Ops.EngineCalls);
        Assert.Equal(Id("blocked.ps1"), Assert.Single(harness.Snapshot.CleanupBlocks).Id);
        Assert.Equal(PluginEligibility.CleanupBlocked, harness.Plugin("blocked.ps1").Eligibility);

        // Disabling approves and revokes nothing.
        ForEach(id => Assert.NotNull(harness.Ops.ApprovalOf(id)), "a.1m.ps1", "b.ps1", "c.ps1");
    }

    [Fact]
    public async Task TheTransitionIsOneUpdateForObservers()
    {
        await using var harness = new SchedulerHarness(Options(Disabled()));
        await harness.StartAsync("a.ps1", "b.ps1", "c.ps1");
        long revision = harness.Snapshot.Revision;
        Task<PluginSchedulerSnapshot> next = harness.Scheduler.WaitForChangeAsync(revision, Token);
        harness.Scheduler.SetEnabled(Id("a.ps1"), enabled: false);
        PluginSchedulerSnapshot snapshot = await next.WaitAsync(TimeSpan.FromSeconds(30), Token);
        Assert.Equal(revision + 1, snapshot.Revision);
        Assert.All(snapshot.Plugins, plugin => Assert.False(plugin.IsEnabled));
    }

    [Fact]
    public async Task ACommandActionOfAnotherPluginIsCancelledAndItsMenuInvalid()
    {
        await using SchedulerHarness harness = await SchedulerActionTests.PublishedAsync(Options(Disabled()), others: "b.ps1");
        OutputActionBinding binding = SchedulerActionTests.Bind(harness, "Run");
        Task<CommandActionResult> pending = harness.Scheduler.RunCommandActionAsync(binding, cancellationToken: Token);
        await harness.SettleAsync();
        FakeCommand command = Assert.Single(harness.Ops.ActiveCommands);
        Assert.Equal(PluginCommandStatus.AllDisabled, harness.Scheduler.SetEnabled(Id("b.ps1"), enabled: false));
        Assert.Equal(CommandActionStatus.Cancelled, (await pending.WaitAsync(TimeSpan.FromSeconds(30), Token)).Status);
        Assert.True(command.IsCompleted);
        await harness.SettleAsync();
        Assert.Equal(OutputActionBindingStatus.NotEligible, harness.Scheduler.CheckActionBinding(binding));
        Assert.Equal(1, harness.Ops.CommandEngineCalls);

        // Enabled again, the old menu stays invalid.
        Assert.Equal(PluginCommandStatus.Applied, harness.Scheduler.SetEnabled(Id("a.ps1"), enabled: true));
        Assert.Equal(OutputActionBindingStatus.Stale, harness.Scheduler.CheckActionBinding(binding));
    }

    [Fact]
    public async Task AnUnknownIdentityTriggersTheTransitionToo()
    {
        await using var harness = new SchedulerHarness(Options(Disabled()));
        await harness.StartAsync("a.1s.ps1", "b.1s.ps1");
        FakeRun[] active = [.. harness.Ops.ActiveRuns];
        Assert.Equal(2, active.Length);
        Assert.Equal(PluginCommandStatus.AllDisabled, harness.Scheduler.SetEnabled(Id("not-there.ps1"), enabled: false));
        Assert.All(harness.Snapshot.Plugins, plugin => Assert.False(plugin.IsEnabled));
        await harness.AdvanceAsync(TimeSpan.FromMinutes(1));
        Assert.All(active, run => Assert.True(run.IsCompleted));
        Assert.Equal(2, harness.Ops.EngineCalls);
        Assert.Null(harness.Snapshot.Find(Id("not-there.ps1")));
    }

    [Fact]
    public async Task PluginsDiscoveredAfterTheTransitionAreDisabledToo()
    {
        await using var harness = new SchedulerHarness(Options(Disabled()));
        harness.Ops.AutoComplete = _ => RunOutcome.Succeeded;
        await harness.StartAsync("a.1s.ps1", "b.1s.ps1");
        Assert.Equal(PluginCommandStatus.AllDisabled, harness.Scheduler.SetEnabled(Id("a.1s.ps1"), enabled: false));
        int calls = harness.Ops.EngineCalls;
        harness.Ops.Delete("b.1s.ps1");
        await harness.RescanAsync();
        harness.Ops.Add("B.1s.ps1");
        harness.Ops.Add("new.1s.ps1");
        harness.Ops.Approve("new.1s.ps1");
        harness.Ops.Add("other0.ps1");
        await harness.RescanAsync();
        await harness.AdvanceAsync(TimeSpan.FromMinutes(1));
        Assert.Equal(4, harness.Snapshot.Plugins.Length);
        Assert.All(harness.Snapshot.Plugins, plugin => Assert.False(plugin.IsEnabled));
        Assert.Equal(calls, harness.Ops.EngineCalls);

        // Each can be enabled individually; that concerns no other plugin, and is remembered.
        Assert.Equal(PluginCommandStatus.Applied, harness.Scheduler.SetEnabled(Id("new.1s.ps1"), enabled: true));
        await harness.SettleAsync();
        Assert.Equal(1, harness.Ops.Launches("new.1s.ps1"));
        harness.Ops.Delete("new.1s.ps1");
        await harness.RescanAsync();
        harness.Ops.Add("new.1s.ps1");
        await harness.RescanAsync();
        Assert.True(harness.Plugin("new.1s.ps1").IsEnabled);
        ForEach(id => Assert.False(harness.Plugin(id).IsEnabled), "a.1s.ps1", "b.1s.ps1", "other0.ps1");
        Assert.Equal(calls, harness.Ops.EngineCalls - harness.Ops.Launches("new.1s.ps1"));
    }

    [Fact]
    public async Task EnablingOneMoreThanCanBeRecordedIsRefusedAndChangesNothing()
    {
        await using var harness = new SchedulerHarness(Options(FullEnabled()));
        harness.Ops.AutoComplete = _ => RunOutcome.Succeeded;
        await harness.StartAsync("a.1s.ps1", "other0.ps1");
        Assert.True(harness.Plugin("other0.ps1").IsEnabled);
        ScheduledPlugin before = harness.Plugin("a.1s.ps1");
        Assert.Equal(PluginCommandStatus.EnableRefused, harness.Scheduler.SetEnabled(Id("a.1s.ps1"), enabled: true));
        Assert.Same(before, harness.Plugin("a.1s.ps1"));
        Assert.Equal(PluginCommandStatus.EnableRefused, harness.Scheduler.SetEnabled(Id("not-there.1s.ps1"), enabled: true));
        Assert.Equal(RefreshRequestStatus.Disabled, harness.Refresh("a.1s.ps1"));

        // Nor when it reappears, nor the one that was not tracked.
        harness.Ops.Delete("a.1s.ps1");
        await harness.RescanAsync();
        harness.Ops.Add("a.1s.ps1");
        harness.Ops.Add("not-there.1s.ps1");
        harness.Ops.Approve("not-there.1s.ps1");
        await harness.RescanAsync();
        await harness.AdvanceAsync(TimeSpan.FromMinutes(1));
        Assert.False(harness.Plugin("a.1s.ps1").IsEnabled);
        Assert.False(harness.Plugin("not-there.1s.ps1").IsEnabled);
        Assert.Equal(0, harness.Ops.EngineCalls);

        // Disabling a recorded plugin makes room.
        Assert.Equal(PluginCommandStatus.Applied, harness.Scheduler.SetEnabled(Id("other0.ps1"), enabled: false));
        Assert.Equal(PluginCommandStatus.Applied, harness.Scheduler.SetEnabled(Id("a.1s.ps1"), enabled: true));
        await harness.SettleAsync();
        Assert.Equal(1, harness.Ops.Launches("a.1s.ps1"));
        Assert.False(harness.Plugin("other0.ps1").IsEnabled);
    }

    [Fact]
    public async Task TheLastRecordableChangeConcernsOnlyItsPlugin()
    {
        await using var harness = new SchedulerHarness(Options(Disabled(room: 1)));
        await harness.StartAsync("a.1s.ps1", "b.1s.ps1", "other0.1s.ps1");
        FakeRun other = harness.Ops.LastRun("b.1s.ps1");
        ScheduledPlugin untouched = harness.Plugin("b.1s.ps1");
        Assert.Equal(PluginCommandStatus.Applied, harness.Scheduler.SetEnabled(Id("a.1s.ps1"), enabled: false));
        await harness.SettleAsync();
        Assert.Same(untouched, harness.Plugin("b.1s.ps1"));
        Assert.False(other.IsCompleted);

        // Full now: what is already said, and enabling, still concern nobody else.
        Assert.Equal(PluginCommandStatus.Unchanged, harness.Scheduler.SetEnabled(Id("A.1S.ps1"), enabled: false));
        Assert.Equal(PluginCommandStatus.UnknownPlugin, harness.Scheduler.SetEnabled(Id("other1.ps1"), enabled: false));
        Assert.Equal(PluginCommandStatus.Unchanged, harness.Scheduler.SetEnabled(Id("b.1s.ps1"), enabled: true));
        Assert.Equal(PluginCommandStatus.Applied, harness.Scheduler.SetEnabled(Id("a.1s.ps1"), enabled: true));
        await harness.SettleAsync();
        Assert.Same(untouched, harness.Plugin("b.1s.ps1"));
        Assert.False(other.IsCompleted);
    }

    [Fact]
    public async Task WithoutPreferencesThereIsNoCapacity()
    {
        await using var harness = new SchedulerHarness(Options(null));
        await harness.StartAsync("a.1s.ps1");
        FakeRun run = Assert.Single(harness.Ops.ActiveRuns);
        foreach (PluginId id in Others(PluginEnablement.MaxExceptions + 10))
        {
            Assert.Equal(PluginCommandStatus.UnknownPlugin, harness.Scheduler.SetEnabled(id, enabled: false));
        }

        Assert.True(harness.Plugin("a.1s.ps1").IsEnabled);
        Assert.False(run.IsCompleted);
    }

    // A cleared policy, an enabled one, single changes on both sides of the capacity, removals and returns: after every step,
    // each tracked entry is exactly what the modelled preferences say.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task TrackedEntriesAlwaysFollowTheEffectivePreferences(int seed)
    {
        var random = new Random(seed);
        PluginEnablement model = Disabled(room: 2);
        await using var harness = new SchedulerHarness(Options(model));
        harness.Ops.AutoComplete = _ => RunOutcome.Succeeded;
        string[] ids = [.. Enumerable.Range(0, 8).Select(i => $"p{i}.1s.ps1"), "other0.ps1", "other1.ps1"];
        await harness.StartAsync(ids);
        for (int step = 0; step < 120; step++)
        {
            string id = ids[random.Next(ids.Length)];
            switch (random.Next(10))
            {
                case 0:
                    model = random.Next(3) switch { 0 => Disabled(room: 2), 1 => FullEnabled(), _ => Disabled() };
                    harness.Scheduler.ApplyEnablement(model);
                    break;
                case 1:
                    harness.Ops.Delete(id);
                    await harness.RescanAsync();
                    break;
                case 2:
                    harness.Ops.Add(id);
                    await harness.RescanAsync();
                    break;
                default:
                    bool enabled = random.Next(2) == 0;
                    PluginEnablement next = model.With(Id(id), enabled);
                    bool tracked = harness.Snapshot.Find(Id(id)) is not null;
                    PluginCommandStatus status = harness.Scheduler.SetEnabled(Id(id), enabled);
                    Assert.Equal(next.EnabledByDefault != model.EnabledByDefault, status == PluginCommandStatus.AllDisabled);
                    Assert.Equal(next.IsEnabled(Id(id)) != enabled, status == PluginCommandStatus.EnableRefused);
                    Assert.True(tracked || status is PluginCommandStatus.UnknownPlugin or PluginCommandStatus.AllDisabled or PluginCommandStatus.EnableRefused);
                    model = next;
                    break;
            }

            Assert.All(harness.Snapshot.Plugins, plugin => Assert.Equal(model.IsEnabled(plugin.Id), plugin.IsEnabled));
        }

        // And only those take part.
        await harness.SettleAsync();
        int launched = harness.Ops.Runs.Count;
        await harness.AdvanceAsync(TimeSpan.FromSeconds(20));
        Assert.All(harness.Ops.Runs.Skip(launched), run => Assert.True(model.IsEnabled(run.Id)));
    }

    // The identity of one tracking (used to bind a source review to it), as opposed to the per-entry revision.
    [Fact]
    public async Task ATrackingInstanceLastsUntilTheRemovalAndIsNeverUsedAgain()
    {
        await using var harness = new SchedulerHarness(Options(PluginEnablement.AllEnabled));
        harness.Ops.AutoComplete = _ => RunOutcome.Succeeded;
        harness.Ops.Add("pending.ps1");
        await harness.StartAsync("a.1m.ps1");
        ScheduledPlugin first = harness.Plugin("a.1m.ps1");
        long revision = harness.Plugin("pending.ps1").LifecycleRevision;
        Assert.NotEqual(first.TrackingInstance, harness.Plugin("pending.ps1").TrackingInstance);

        // Runs, trust changes, edits, disabling, uncertainty and a lost root do not end it.
        await harness.AdvanceAsync(TimeSpan.FromMinutes(5));
        harness.Scheduler.NotifyTrustChanged();
        harness.Scheduler.SetEnabled(Id("a.1m.ps1"), enabled: false);
        harness.Scheduler.SetEnabled(Id("a.1m.ps1"), enabled: true);
        harness.Ops.Modify("a.1m.ps1");
        await harness.RescanAsync();
        harness.Ops.ScanComplete = false;
        harness.Ops.Delete("a.1m.ps1");
        await harness.RescanAsync();
        Assert.Equal(PluginPresence.Uncertain, harness.Plugin("a.1m.ps1").Presence);
        harness.Ops.ScanComplete = true;
        harness.Ops.Add("A.1m.ps1");
        harness.Ops.RootProblem = new SchedulerDiagnostic(PluginDiagnosticSeverity.Error, SchedulerDiagnosticCode.DiscoveryFailed, "gone");
        await harness.RescanAsync();
        harness.Ops.RootProblem = null;
        await harness.RescanAsync();
        Assert.Equal(first.TrackingInstance, harness.Plugin("a.1m.ps1").TrackingInstance);

        // A removal does, although the revision can repeat.
        var seen = new HashSet<long> { first.TrackingInstance, harness.Plugin("pending.ps1").TrackingInstance };
        for (int i = 0; i < 5; i++)
        {
            harness.Ops.Delete("pending.ps1");
            await harness.RescanAsync();
            harness.Ops.Add("pending.ps1");
            await harness.RescanAsync();
            Assert.Equal(revision, harness.Plugin("pending.ps1").LifecycleRevision);
            Assert.True(seen.Add(harness.Plugin("pending.ps1").TrackingInstance));
        }
    }
}
