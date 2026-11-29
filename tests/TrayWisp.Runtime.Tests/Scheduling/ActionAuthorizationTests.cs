using TrayWisp.Core.Output;
using TrayWisp.Core.Plugins;
using TrayWisp.Core.Scheduling;
using TrayWisp.Core.Trust;
using TrayWisp.Runtime.Scheduling;
using Xunit;

namespace TrayWisp.Runtime.Tests.Scheduling;

// The authoritative checks at activation: output-defined refreshes, follow-up refreshes, and the final authorization of a
// URL handoff. "External" changes are made to the fake trust store only, so the scheduler's cached state is out of date.
public sealed class ActionAuthorizationTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);

    private static CancellationToken Token => SchedulerHarness.Token;

    private static PluginId Id(string value) => PluginId.Create(value);

    public enum ExternalChange
    {
        Revoked,
        Reapproved,
        Modified,
        StoreUnavailable,
    }

    private static void Apply(SchedulerHarness harness, ExternalChange change)
    {
        switch (change)
        {
            case ExternalChange.Revoked:
                harness.Ops.Revoke("a.ps1");
                break;
            case ExternalChange.Reapproved:
                harness.Ops.Revoke("a.ps1");
                harness.Ops.Approve("a.ps1");
                break;
            case ExternalChange.Modified:
                harness.Ops.ModifyContentOnly("a.ps1");
                break;
            default:
                harness.Ops.StoreUnavailable = true;
                break;
        }
    }

    private static async Task<SchedulerHarness> WithOtherAsync(PluginSchedulerOptions? options = null, SchedulerTestHooks? hooks = null)
    {
        SchedulerHarness harness = await SchedulerActionTests.PublishedAsync(options, hooks: hooks, others: "b.ps1");
        await SchedulerActionTests.PublishAsync(harness, "b.ps1");
        return harness;
    }

    // Output-defined refreshes ----------------------------------------------------------------------------------------

    [Theory]
    [InlineData(ExternalChange.Revoked, PluginEligibility.PendingApproval)]
    [InlineData(ExternalChange.Reapproved, PluginEligibility.Eligible)]
    [InlineData(ExternalChange.Modified, PluginEligibility.PendingApproval)]
    [InlineData(ExternalChange.StoreUnavailable, PluginEligibility.Unavailable)]
    public async Task ARefreshUnderAnApprovalThatChangedExternallyIsDeniedAtActivation(ExternalChange change, PluginEligibility expected)
    {
        await using SchedulerHarness harness = await WithOtherAsync();
        OutputActionBinding binding = SchedulerActionTests.Bind(harness, "Reload");
        ScheduledPlugin other = harness.Plugin("b.ps1");
        Apply(harness, change);

        // The cached state has not caught up.
        Assert.Equal(OutputActionBindingStatus.Current, harness.Scheduler.CheckActionBinding(binding));
        Assert.Equal(RefreshRequestStatus.TrustDenied, await harness.Scheduler.RequestActionRefreshAsync(binding, Token));

        // Withdrawn at once, before any reconciliation result.
        Assert.Null(harness.Plugin("a.ps1").Output);
        Assert.False(harness.Plugin("a.ps1").ManualRefreshPending);
        await harness.SettleAsync();
        Assert.Equal(expected, harness.Plugin("a.ps1").Eligibility);
        await harness.AdvanceAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, harness.Ops.Launches("a.ps1"));
        Assert.Equal(0, harness.Ops.DeniedRuns);
        Assert.NotEqual(OutputActionBindingStatus.Current, harness.Scheduler.CheckActionBinding(binding));

        // A denial by an unavailable store is not a revocation: the next check that reads the store finds the approval again.
        if (change == ExternalChange.StoreUnavailable)
        {
            harness.Ops.StoreUnavailable = false;
            Assert.True(harness.Scheduler.RequestReconciliation());
            await harness.SettleAsync();
            Assert.Equal(PluginEligibility.Eligible, harness.Plugin("a.ps1").Eligibility);
            Assert.Equal(1, harness.Ops.Launches("a.ps1"));
        }

        // The other plugin is untouched.
        Assert.Same(other.Output, harness.Plugin("b.ps1").Output);
        Assert.Equal(other.LifecycleRevision, harness.Plugin("b.ps1").LifecycleRevision);
        Assert.Equal(1, harness.Ops.Launches("b.ps1"));
    }

    [Fact]
    public async Task TheActivationCheckIsMadeOnceForTheBoundApprovalOffTheCallersThreadAndOutsideTheLock()
    {
        await using SchedulerHarness harness = await SchedulerActionTests.PublishedAsync();
        OutputActionBinding binding = SchedulerActionTests.Bind(harness, "Reload");
        var approvals = new List<PluginApprovalIdentity>();
        bool lockFree = false;
        bool poolThread = false;
        var check = new Gate(observeCancellation: false);
        harness.Ops.ApprovalCheckGate = check;
        harness.Ops.BeforeApprovalCheck = approval =>
        {
            approvals.Add(approval);
            poolThread = Thread.CurrentThread.IsThreadPoolThread;
            lockFree = Task.Run(() => harness.Scheduler.CheckActionBinding(binding), Token).Wait(Guard, Token);
        };

        // The call returns to its caller while the check is blocked: the caller's thread never waits for it.
        Task<RefreshRequestStatus> pending = harness.Scheduler.RequestActionRefreshAsync(binding, Token);
        await check.Entered.WaitAsync(Guard, Token);
        Assert.False(pending.IsCompleted);
        Assert.False(harness.Plugin("a.ps1").ManualRefreshPending);
        check.Release();

        Assert.Equal(RefreshRequestStatus.Accepted, await pending.WaitAsync(Guard, Token));
        Assert.Equal([binding.Approval], approvals);
        Assert.True(poolThread);
        Assert.True(lockFree);
    }

    [Fact]
    public async Task AStaleBindingIsRejectedWithoutATrustCheck()
    {
        await using SchedulerHarness harness = await SchedulerActionTests.PublishedAsync();
        OutputActionBinding binding = SchedulerActionTests.Bind(harness, "Reload");
        await SchedulerActionTests.PublishAsync(harness, "a.ps1");
        int checks = harness.Ops.ApprovalChecks;
        Assert.Equal(RefreshRequestStatus.Stale, await harness.Scheduler.RequestActionRefreshAsync(binding, Token));
        Assert.Equal(checks, harness.Ops.ApprovalChecks);
    }

    [Theory]
    [InlineData("disabled", RefreshRequestStatus.Disabled)]
    [InlineData("removed", RefreshRequestStatus.UnknownPlugin)]
    [InlineData("replaced", RefreshRequestStatus.Stale)]
    [InlineData("invalidated", RefreshRequestStatus.Stale)]
    [InlineData("stopped", RefreshRequestStatus.NotRunning)]
    public async Task AChangeDuringTheActivationCheckEnqueuesNothing(string change, RefreshRequestStatus expected)
    {
        await using SchedulerHarness harness = await SchedulerActionTests.PublishedAsync();
        OutputActionBinding binding = SchedulerActionTests.Bind(harness, "Reload");
        var check = new Gate(observeCancellation: false);
        harness.Ops.ApprovalResultGate = check;
        Task<RefreshRequestStatus> pending = harness.Scheduler.RequestActionRefreshAsync(binding, Token);
        await check.Entered.WaitAsync(Guard, Token);

        // The check approved; its result is delayed while the plugin changes.
        harness.Ops.ApprovalResultGate = null;
        Gate? trust = null;
        switch (change)
        {
            case "disabled":
                harness.Scheduler.SetEnabled(Id("a.ps1"), enabled: false);
                break;
            case "removed":
                harness.Ops.Delete("a.ps1");
                await harness.RescanAsync();
                break;
            case "replaced":
                await SchedulerActionTests.PublishAsync(harness, "a.ps1");
                break;
            case "invalidated":
                trust = harness.Ops.CheckGate = new Gate();
                harness.Scheduler.NotifyTrustChanged(Id("a.ps1"));
                break;
            default:
                await harness.Scheduler.StopAsync(Token);
                break;
        }

        int launches = harness.Ops.Launches("a.ps1");
        check.Release();
        RefreshRequestStatus status = await pending.WaitAsync(Guard, Token);
        trust?.Release();
        Assert.Equal(expected, status);
        if (change != "stopped")
        {
            await harness.AdvanceAsync(TimeSpan.FromSeconds(10));
        }

        Assert.Equal(launches, harness.Ops.Launches("a.ps1"));
    }

    [Fact]
    public async Task ADenialOfAnOldGenerationDoesNotTouchANewerOne()
    {
        await using SchedulerHarness harness = await SchedulerActionTests.PublishedAsync();
        OutputActionBinding binding = SchedulerActionTests.Bind(harness, "Reload");
        harness.Ops.Revoke("a.ps1");
        var result = new Gate(observeCancellation: false);
        harness.Ops.ApprovalResultGate = result;
        Task<RefreshRequestStatus> pending = harness.Scheduler.RequestActionRefreshAsync(binding, Token);
        await result.Entered.WaitAsync(Guard, Token);

        // While the denial is delayed, the plugin is approved again, observed, run and published under the new generation.
        harness.Ops.ApprovalResultGate = null;
        PluginApprovalIdentity second = harness.Ops.Approve("a.ps1");
        harness.Scheduler.NotifyTrustChanged(Id("a.ps1"));
        await harness.SettleAsync();
        await SchedulerActionTests.PublishAsync(harness, "a.ps1");
        ScheduledPlugin newer = harness.Plugin("a.ps1");
        Assert.Equal(second, newer.Output!.Approval);

        result.Release();
        Assert.Equal(RefreshRequestStatus.TrustDenied, await pending.WaitAsync(Guard, Token));
        await harness.SettleAsync();
        Assert.Same(newer.Output, harness.Plugin("a.ps1").Output);
        Assert.Equal(newer.LifecycleRevision, harness.Plugin("a.ps1").LifecycleRevision);
        Assert.Equal(PluginTrustStatus.Approved, harness.Plugin("a.ps1").ObservedTrustStatus);
        Assert.Equal(PluginEligibility.Eligible, harness.Plugin("a.ps1").Eligibility);
    }

    // Removes the plugin by a complete scan and adds it again (identical content, so an approval that still exists is valid).
    private static async Task RecreateAsync(SchedulerHarness harness)
    {
        harness.Ops.Delete("a.ps1");
        await harness.RescanAsync();
        Assert.Null(harness.Snapshot.Find(Id("a.ps1")));
        harness.Ops.Add("a.ps1");
        await harness.RescanAsync();
    }

    private static async Task<FakeRun> StartRunAsync(SchedulerHarness harness)
    {
        Assert.Equal(RefreshRequestStatus.Accepted, harness.Refresh("a.ps1"));
        await harness.AdvanceAsync(PluginSchedulingPolicy.MinimumRelaunchDelay);
        return Assert.Single(harness.Ops.ActiveRuns);
    }

    // Starts a bound refresh or URL action on its worker. The task's result is whether it was denied.
    private static async Task<bool> IsDeniedAsync(SchedulerHarness harness, OutputActionBinding binding)
    {
        if (binding.Action is not UrlAction)
        {
            return await harness.Scheduler.RequestActionRefreshAsync(binding, Token) == RefreshRequestStatus.TrustDenied;
        }

        var handoff = new RecordingHandoff();
        UrlActionResult result = await harness.Scheduler.HandOffUrlActionAsync(binding, handoff.Invoke, Token);
        Assert.Empty(handoff.Urls);
        return result.Status == UrlActionStatus.TrustDenied;
    }

    private static void AssertUndisturbed(SchedulerHarness harness, ScheduledPlugin expected, FakeRun run)
    {
        ScheduledPlugin actual = harness.Plugin("a.ps1");
        Assert.NotNull(expected.Output);
        Assert.Same(expected.Output, actual.Output);
        Assert.Equal(expected.LifecycleRevision, actual.LifecycleRevision);
        Assert.Equal(PluginTrustStatus.Approved, actual.ObservedTrustStatus);
        Assert.Equal(PluginEligibility.Eligible, actual.Eligibility);
        Assert.Equal(PluginActivity.Running, actual.Activity);
        Assert.False(run.CancellationRequested);
        Assert.False(run.IsCompleted);
    }

    [Theory]
    [InlineData("Reload", false)]
    [InlineData("Reload", true)]
    [InlineData("Open", false)]
    [InlineData("Open", true)]
    public async Task ADelayedDenialDoesNotTouchARecreatedPluginWithTheSameRevision(string item, bool laterRevision)
    {
        await using SchedulerHarness harness = await SchedulerActionTests.PublishedAsync();
        if (laterRevision)
        {
            harness.Scheduler.NotifyTrustChanged(Id("a.ps1"));
            await harness.SettleAsync();
            await SchedulerActionTests.PublishAsync(harness, "a.ps1");
        }

        // Approval A: published, bound, revoked, and denied by the action's check, whose result is delayed.
        OutputActionBinding binding = SchedulerActionTests.Bind(harness, item);
        harness.Ops.Revoke("a.ps1");
        var denial = new Gate(observeCancellation: false);
        harness.Ops.ApprovalResultGate = denial;
        Task<bool> pending = IsDeniedAsync(harness, binding);
        await denial.Entered.WaitAsync(Guard, Token);
        harness.Ops.ApprovalResultGate = null;

        // Approval B: the same identity, removed and recreated, approved anew, published, and running again.
        await RecreateAsync(harness);
        Assert.Equal(PluginEligibility.PendingApproval, harness.Plugin("a.ps1").Eligibility);
        PluginApprovalIdentity second = harness.Ops.Approve("a.ps1");
        if (laterRevision)
        {
            harness.Scheduler.NotifyTrustChanged(Id("a.ps1"));
        }
        else
        {
            Assert.True(harness.Scheduler.RequestReconciliation());
        }

        await harness.SettleAsync();
        await SchedulerActionTests.PublishAsync(harness, "a.ps1");
        FakeRun run = await StartRunAsync(harness);
        ScheduledPlugin replacement = harness.Plugin("a.ps1");
        Assert.Equal(second, replacement.Output!.Approval);
        Assert.NotEqual(binding.Approval, second);

        // The counters of the two entries are equal: the revision does not tell them apart.
        Assert.Equal(laterRevision ? 1 : 0, binding.LifecycleRevision);
        Assert.Equal(binding.LifecycleRevision, replacement.LifecycleRevision);
        OutputActionBinding newer = SchedulerActionTests.Bind(harness, item);
        int checks = harness.Ops.TrustChecks;

        denial.Release();
        Assert.True(await pending.WaitAsync(Guard, Token));
        AssertUndisturbed(harness, replacement, run);
        await harness.SettleAsync();
        AssertUndisturbed(harness, replacement, run);

        // It says nothing about the newer approval, so not even a check is made; the old binding is stale, the new one current.
        Assert.Equal(checks, harness.Ops.TrustChecks);
        Assert.Equal(OutputActionBindingStatus.Stale, harness.Scheduler.CheckActionBinding(binding));
        Assert.Equal(OutputActionBindingStatus.Current, harness.Scheduler.CheckActionBinding(newer));
        run.Succeed(SchedulerActionTests.Output);
        await harness.SettleAsync();
        Assert.Equal(PluginRunDisposition.Published, harness.Plugin("a.ps1").LastRun!.Disposition);
        Assert.Equal(second, harness.Plugin("a.ps1").Output!.Approval);
    }

    [Fact]
    public async Task ADelayedFollowUpDenialDoesNotTouchARecreatedPluginWithTheSameRevision()
    {
        await using SchedulerHarness harness = await SchedulerActionTests.PublishedAsync();
        OutputActionBinding binding = SchedulerActionTests.Bind(harness, "Run");
        Task<CommandActionResult> pending = harness.Scheduler.RunCommandActionAsync(binding, cancellationToken: Token);
        await harness.SettleAsync();
        harness.Ops.Revoke("a.ps1");
        var denial = new Gate(observeCancellation: false);
        harness.Ops.ApprovalResultGate = denial;
        Assert.Single(harness.Ops.ActiveCommands).Complete(CommandActionStatus.Succeeded);
        await denial.Entered.WaitAsync(Guard, Token);
        harness.Ops.ApprovalResultGate = null;

        // The replacement cannot run while the action holds the identity, so its refresh request is still pending.
        harness.Ops.Delete("a.ps1");
        Assert.True(harness.Scheduler.RequestRescan());
        await harness.WaitForAsync(snapshot => snapshot.Find(Id("a.ps1")) is null);
        harness.Ops.Add("a.ps1");
        PluginApprovalIdentity second = harness.Ops.Approve("a.ps1");
        Assert.True(harness.Scheduler.RequestRescan());
        await harness.WaitForAsync(snapshot => snapshot.Find(Id("a.ps1"))?.Eligibility == PluginEligibility.Eligible);
        Assert.Equal(binding.LifecycleRevision, harness.Plugin("a.ps1").LifecycleRevision);
        Assert.Equal(RefreshRequestStatus.Accepted, harness.Refresh("a.ps1"));
        int checks = harness.Ops.TrustChecks;

        denial.Release();
        CommandActionResult result = await pending.WaitAsync(Guard, Token);
        Assert.Equal((CommandActionStatus.Succeeded, (RefreshRequestStatus?)RefreshRequestStatus.TrustDenied), (result.Status, result.FollowUpRefresh));
        Assert.Equal(PluginEligibility.Eligible, harness.Plugin("a.ps1").Eligibility);
        Assert.Equal(binding.LifecycleRevision, harness.Plugin("a.ps1").LifecycleRevision);
        await harness.AdvanceAsync(PluginSchedulingPolicy.MinimumRelaunchDelay);
        Assert.Equal(checks, harness.Ops.TrustChecks);
        Assert.Equal(second, Assert.Single(harness.Ops.ActiveRuns).Approval);
        await harness.CompleteAsync("a.ps1");
        Assert.Equal(second, harness.Plugin("a.ps1").Output!.Approval);
        Assert.Equal(1, harness.Ops.MaxConcurrentPerKey);
    }

    [Theory]
    [InlineData("Reload")]
    [InlineData("Open")]
    public async Task AStaleDenialOfTheSameApprovalAfterRecreationOnlyRequestsAFreshCheck(string item)
    {
        await using SchedulerHarness harness = await SchedulerActionTests.PublishedAsync();
        OutputActionBinding binding = SchedulerActionTests.Bind(harness, item);

        // Denied because the file was missing at that moment, not because the approval ended.
        harness.Ops.Delete("a.ps1");
        var denial = new Gate(observeCancellation: false);
        harness.Ops.ApprovalResultGate = denial;
        Task<bool> pending = IsDeniedAsync(harness, binding);
        await denial.Entered.WaitAsync(Guard, Token);
        harness.Ops.ApprovalResultGate = null;

        await RecreateAsync(harness);
        await SchedulerActionTests.PublishAsync(harness, "a.ps1");
        FakeRun run = await StartRunAsync(harness);
        ScheduledPlugin replacement = harness.Plugin("a.ps1");
        Assert.Equal(binding.Approval, replacement.Output!.Approval);
        Assert.Equal(binding.LifecycleRevision, replacement.LifecycleRevision);
        int checks = harness.Ops.TrustChecks;

        denial.Release();
        Assert.True(await pending.WaitAsync(Guard, Token));
        AssertUndisturbed(harness, replacement, run);
        await harness.SettleAsync();
        AssertUndisturbed(harness, replacement, run);
        Assert.Equal(checks + 1, harness.Ops.TrustChecks);
    }

    [Theory]
    [InlineData("Reload", true)]
    [InlineData("Open", true)]
    [InlineData("Reload", false)]
    [InlineData("Open", false)]
    public async Task AGenuineDenialOfTheApprovalANewerLifecycleHoldsIsFoundByTheFreshCheck(string item, bool recreated)
    {
        await using SchedulerHarness harness = await SchedulerActionTests.PublishedAsync();
        OutputActionBinding binding = SchedulerActionTests.Bind(harness, item);
        var check = new Gate(observeCancellation: false);
        harness.Ops.ApprovalCheckGate = check;
        Task<bool> pending = IsDeniedAsync(harness, binding);
        await check.Entered.WaitAsync(Guard, Token);
        harness.Ops.ApprovalCheckGate = null;

        // A newer lifecycle publishes and runs under the same approval, which is revoked only then; the scheduler does not know.
        if (recreated)
        {
            await RecreateAsync(harness);
        }
        else
        {
            harness.Scheduler.SetEnabled(Id("a.ps1"), enabled: false);
            harness.Scheduler.SetEnabled(Id("a.ps1"), enabled: true);
            await harness.SettleAsync();
        }

        await SchedulerActionTests.PublishAsync(harness, "a.ps1");
        FakeRun run = await StartRunAsync(harness);
        Assert.Equal(binding.Approval, harness.Plugin("a.ps1").Output!.Approval);
        Assert.Equal(recreated, binding.LifecycleRevision == harness.Plugin("a.ps1").LifecycleRevision);
        harness.Ops.Revoke("a.ps1");

        check.Release();
        Assert.True(await pending.WaitAsync(Guard, Token));
        await harness.SettleAsync();
        Assert.Null(harness.Plugin("a.ps1").Output);
        Assert.Equal(PluginEligibility.PendingApproval, harness.Plugin("a.ps1").Eligibility);
        Assert.True(run.CancellationRequested);
    }

    [Fact]
    public async Task ADenialDropsAPendingActionRefreshButNotAHostRefresh()
    {
        var options = new PluginSchedulerOptions { MaxConcurrency = 1, ShutdownTimeout = TimeSpan.FromSeconds(5) };
        await using SchedulerHarness harness = await SchedulerActionTests.PublishedAsync(options, others: "b.ps1");
        Assert.Equal(RefreshRequestStatus.Accepted, harness.Refresh("b.ps1"));
        await harness.SettleAsync();
        Assert.Equal(RefreshRequestStatus.Accepted, await harness.Scheduler.RequestActionRefreshAsync(SchedulerActionTests.Bind(harness, "Reload"), Token));
        Assert.True(harness.Plugin("a.ps1").ManualRefreshPending);
        OutputActionBinding nested = SchedulerActionTests.Bind(harness, "Nested");

        harness.Ops.Revoke("a.ps1");
        Assert.Equal(RefreshRequestStatus.TrustDenied, await harness.Scheduler.RequestActionRefreshAsync(nested, Token));
        Assert.False(harness.Plugin("a.ps1").ManualRefreshPending);
        harness.Ops.Approve("a.ps1");
        harness.Scheduler.NotifyTrustChanged(Id("a.ps1"));
        await harness.SettleAsync();
        await harness.CompleteAsync("b.ps1");
        await harness.AdvanceAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, harness.Ops.Launches("a.ps1"));

        // A host refresh that is pending keeps its own semantics through the same denial.
        await SchedulerActionTests.PublishAsync(harness, "a.ps1");
        OutputActionBinding reload = SchedulerActionTests.Bind(harness, "Reload");
        await harness.AdvanceAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(RefreshRequestStatus.Accepted, harness.Refresh("b.ps1"));
        await harness.SettleAsync();
        Assert.Equal(RefreshRequestStatus.Accepted, harness.Refresh("a.ps1"));
        harness.Ops.Revoke("a.ps1");
        PluginApprovalIdentity third = harness.Ops.Approve("a.ps1");
        Assert.Equal(RefreshRequestStatus.TrustDenied, await harness.Scheduler.RequestActionRefreshAsync(reload, Token));
        await harness.SettleAsync();
        await harness.CompleteAsync("b.ps1");
        await harness.AdvanceAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(3, harness.Ops.Launches("a.ps1"));
        Assert.Equal(third, harness.Ops.LastRun("a.ps1").Approval);
    }

    [Fact]
    public async Task ACancelledRefreshRequestEnqueuesNothing()
    {
        await using SchedulerHarness harness = await SchedulerActionTests.PublishedAsync();
        OutputActionBinding binding = SchedulerActionTests.Bind(harness, "Reload");
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        int checks = harness.Ops.ApprovalChecks;
        Assert.Equal(RefreshRequestStatus.Cancelled, await harness.Scheduler.RequestActionRefreshAsync(binding, cancelled.Token));
        Assert.Equal(checks, harness.Ops.ApprovalChecks);

        // While the check is blocked, and after it approved.
        foreach (bool beforeDecision in new[] { true, false })
        {
            using var cancellation = new CancellationTokenSource();
            var check = new Gate(observeCancellation: beforeDecision);
            harness.Ops.ApprovalCheckGate = beforeDecision ? check : null;
            harness.Ops.ApprovalResultGate = beforeDecision ? null : check;
            Task<RefreshRequestStatus> pending = harness.Scheduler.RequestActionRefreshAsync(binding, cancellation.Token);
            await check.Entered.WaitAsync(Guard, Token);
            await cancellation.CancelAsync();
            check.Release();
            Assert.Equal(RefreshRequestStatus.Cancelled, await pending.WaitAsync(Guard, Token));
        }

        // A cancelled check says nothing about the approval: the output stays.
        Assert.Equal(OutputActionBindingStatus.Current, harness.Scheduler.CheckActionBinding(binding));
        await harness.AdvanceAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, harness.Ops.Launches("a.ps1"));
    }

    // Follow-up refreshes ------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(ExternalChange.Revoked)]
    [InlineData(ExternalChange.Reapproved)]
    [InlineData(ExternalChange.Modified)]
    public async Task AnApprovalThatChangesWhileAProgramRunsIsNotAValidFollowUpRefresh(ExternalChange change)
    {
        await using SchedulerHarness harness = await WithOtherAsync();
        ScheduledPlugin other = harness.Plugin("b.ps1");
        Task<CommandActionResult> pending = harness.Scheduler.RunCommandActionAsync(SchedulerActionTests.Bind(harness, "Run"), cancellationToken: Token);
        await harness.SettleAsync();
        Apply(harness, change);
        Assert.Single(harness.Ops.ActiveCommands).Complete(CommandActionStatus.Succeeded);

        CommandActionResult result = await pending.WaitAsync(Guard, Token);
        Assert.Equal((CommandActionStatus.Succeeded, (RefreshRequestStatus?)RefreshRequestStatus.TrustDenied), (result.Status, result.FollowUpRefresh));
        Assert.Null(harness.Plugin("a.ps1").Output);
        Assert.False(harness.Plugin("a.ps1").ManualRefreshPending);
        await harness.AdvanceAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, harness.Ops.Launches("a.ps1"));
        Assert.Equal(0, harness.Ops.DeniedRuns);
        Assert.Equal(0, harness.Snapshot.ActiveRuns);
        Assert.Equal((0, true), harness.Scheduler.UndisposedCancellationSources);
        Assert.Same(other.Output, harness.Plugin("b.ps1").Output);
    }

    [Fact]
    public async Task AFollowUpRefreshIsEnqueuedOnlyAfterAnAuthoritativeCheckOfTheBoundApproval()
    {
        await using SchedulerHarness harness = await SchedulerActionTests.PublishedAsync();
        OutputActionBinding binding = SchedulerActionTests.Bind(harness, "Run");
        var approvals = new List<PluginApprovalIdentity>();
        harness.Ops.BeforeApprovalCheck = approvals.Add;
        harness.Ops.AutoCompleteCommand = _ => CommandActionStatus.Succeeded;

        CommandActionResult result = await harness.Scheduler.RunCommandActionAsync(binding, cancellationToken: Token);
        Assert.Equal(RefreshRequestStatus.Accepted, result.FollowUpRefresh);
        Assert.Equal([binding.Approval], approvals);

        // Without refresh=true nothing is checked after the program.
        await harness.AdvanceAsync(PluginSchedulingPolicy.MinimumRelaunchDelay);
        harness.Ops.LastRun("a.ps1").Succeed(SchedulerActionTests.Output);
        await harness.SettleAsync();
        approvals.Clear();
        Assert.Null((await harness.Scheduler.RunCommandActionAsync(SchedulerActionTests.Bind(harness, "Quiet"), cancellationToken: Token)).FollowUpRefresh);
        Assert.Empty(approvals);
    }

    [Fact]
    public async Task ShutdownDuringTheFollowUpCheckCancelsItAndStaysBounded()
    {
        SchedulerHarness harness = await SchedulerActionTests.PublishedAsync();
        var check = new Gate();
        harness.Ops.ApprovalCheckGate = check;
        Task<CommandActionResult> pending = harness.Scheduler.RunCommandActionAsync(SchedulerActionTests.Bind(harness, "Run"), cancellationToken: Token);
        await harness.SettleAsync();
        Assert.Single(harness.Ops.ActiveCommands).Complete(CommandActionStatus.Succeeded);
        await check.Entered.WaitAsync(Guard, Token);

        SchedulerStopResult stop = await harness.Scheduler.StopAsync(Token).WaitAsync(Guard, Token);
        Assert.True(stop.IsComplete);
        CommandActionResult result = await pending.WaitAsync(Guard, Token);
        Assert.Equal((CommandActionStatus.Succeeded, (RefreshRequestStatus?)RefreshRequestStatus.NotRunning), (result.Status, result.FollowUpRefresh));
        Assert.Equal((0, false), harness.Scheduler.UndisposedCancellationSources);
        await harness.DisposeAsync();
    }

    [Fact]
    public async Task AnUnexpectedFailureOfTheFollowUpCheckFailsClosed()
    {
        await using SchedulerHarness harness = await SchedulerActionTests.PublishedAsync();
        harness.Ops.AutoCompleteCommand = _ => CommandActionStatus.Succeeded;
        harness.Ops.BeforeApprovalCheck = _ => throw new InvalidOperationException("bug");
        CommandActionResult result = await harness.Scheduler.RunCommandActionAsync(SchedulerActionTests.Bind(harness, "Run"), cancellationToken: Token);
        Assert.Equal((CommandActionStatus.Succeeded, (RefreshRequestStatus?)null), (result.Status, result.FollowUpRefresh));
        Assert.True(harness.Snapshot.ExecutionHalted);
        Assert.Equal(1, harness.Ops.Launches("a.ps1"));
    }

    // URL handoffs -------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(ExternalChange.Revoked)]
    [InlineData(ExternalChange.Reapproved)]
    [InlineData(ExternalChange.Modified)]
    public async Task AnExternalChangeBeforeTheFinalCheckPreventsTheHandoff(ExternalChange change)
    {
        await using SchedulerHarness harness = await WithOtherAsync();
        ScheduledPlugin other = harness.Plugin("b.ps1");
        var handoff = new RecordingHandoff();
        var check = new Gate(observeCancellation: false);
        harness.Ops.ApprovalCheckGate = check;
        Task<UrlActionResult> pending = harness.Scheduler.HandOffUrlActionAsync(SchedulerActionTests.Bind(harness, "Open"), handoff.Invoke, Token);
        await check.Entered.WaitAsync(Guard, Token);
        Apply(harness, change);
        check.Release();

        Assert.Equal(UrlActionStatus.TrustDenied, (await pending.WaitAsync(Guard, Token)).Status);
        Assert.Empty(handoff.Urls);
        Assert.Null(harness.Plugin("a.ps1").Output);
        Assert.Same(other.Output, harness.Plugin("b.ps1").Output);
    }

    [Theory]
    [InlineData("replaced", OutputActionBindingStatus.Stale)]
    [InlineData("removed", OutputActionBindingStatus.UnknownPlugin)]
    [InlineData("disabled", OutputActionBindingStatus.NotEligible)]
    [InlineData("stopped", OutputActionBindingStatus.NotRunning)]
    public async Task AProvenanceChangeAfterTheFinalTrustCheckPreventsTheHandoff(string change, OutputActionBindingStatus expected)
    {
        await using SchedulerHarness harness = await SchedulerActionTests.PublishedAsync();
        var handoff = new RecordingHandoff();
        var result = new Gate(observeCancellation: false);
        harness.Ops.ApprovalResultGate = result;
        Task<UrlActionResult> pending = harness.Scheduler.HandOffUrlActionAsync(SchedulerActionTests.Bind(harness, "Open"), handoff.Invoke, Token);
        await result.Entered.WaitAsync(Guard, Token);
        harness.Ops.ApprovalResultGate = null;
        switch (change)
        {
            case "replaced":
                await SchedulerActionTests.PublishAsync(harness, "a.ps1");
                break;
            case "removed":
                harness.Ops.Delete("a.ps1");
                await harness.RescanAsync();
                break;
            case "disabled":
                harness.Scheduler.SetEnabled(Id("a.ps1"), enabled: false);
                break;
            default:
                await harness.Scheduler.StopAsync(Token);
                break;
        }

        result.Release();
        UrlActionResult url = await pending.WaitAsync(Guard, Token);
        Assert.Equal((UrlActionStatus.Rejected, expected), (url.Status, url.BindingStatus));
        Assert.Empty(handoff.Urls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACancellationBeforeTheHandoffPreventsIt(bool beforeDecision)
    {
        await using SchedulerHarness harness = await SchedulerActionTests.PublishedAsync();
        using var cancellation = new CancellationTokenSource();
        var handoff = new RecordingHandoff();
        var check = new Gate(observeCancellation: beforeDecision);
        if (beforeDecision)
        {
            harness.Ops.ApprovalCheckGate = check;
        }
        else
        {
            harness.Ops.ApprovalResultGate = check;
        }

        OutputActionBinding binding = SchedulerActionTests.Bind(harness, "Open");
        Task<UrlActionResult> pending = harness.Scheduler.HandOffUrlActionAsync(binding, handoff.Invoke, cancellation.Token);
        await check.Entered.WaitAsync(Guard, Token);
        await cancellation.CancelAsync();
        check.Release();

        Assert.Equal(UrlActionStatus.Cancelled, (await pending.WaitAsync(Guard, Token)).Status);
        Assert.Empty(handoff.Urls);
        Assert.Equal(OutputActionBindingStatus.Current, harness.Scheduler.CheckActionBinding(binding));
    }

    [Fact]
    public async Task AnUnrelatedUpdateDuringTheCheckDoesNotPreventTheOneHandoff()
    {
        await using SchedulerHarness harness = await WithOtherAsync();
        var handoff = new RecordingHandoff();
        var result = new Gate(observeCancellation: false);
        harness.Ops.ApprovalResultGate = result;
        Task<UrlActionResult> pending = harness.Scheduler.HandOffUrlActionAsync(SchedulerActionTests.Bind(harness, "Open"), handoff.Invoke, Token);
        await result.Entered.WaitAsync(Guard, Token);
        harness.Ops.ApprovalResultGate = null;
        await SchedulerActionTests.PublishAsync(harness, "b.ps1");
        harness.Ops.Revoke("b.ps1");
        harness.Scheduler.NotifyTrustChanged(Id("b.ps1"));
        await harness.SettleAsync();
        result.Release();

        Assert.Equal(UrlActionStatus.HandedOff, (await pending.WaitAsync(Guard, Token)).Status);
        Assert.Equal(["https://example.com/a%20b?q=%0A"], handoff.Urls);
    }

    [Fact]
    public async Task TheFinalCheckAndTheHandoffAreOneBackgroundOperationOutsideTheLock()
    {
        int hookThread = 0;
        await using SchedulerHarness harness = await SchedulerActionTests.PublishedAsync(hooks: new SchedulerTestHooks { HandoffStarting = _ => hookThread = Environment.CurrentManagedThreadId });
        OutputActionBinding binding = SchedulerActionTests.Bind(harness, "Open");
        int checkThread = 0;
        bool lockFree = false;
        int handoffThread = 0;
        bool pool = false;
        harness.Ops.BeforeApprovalCheck = _ => checkThread = Environment.CurrentManagedThreadId;
        var handoff = new RecordingHandoff
        {
            Called = () =>
            {
                handoffThread = Environment.CurrentManagedThreadId;
                pool = Thread.CurrentThread.IsThreadPoolThread;
                lockFree = Task.Run(() => harness.Scheduler.CheckActionBinding(binding), Token).Wait(Guard, Token);
            },
        };

        Assert.Equal(UrlActionStatus.HandedOff, (await harness.Scheduler.HandOffUrlActionAsync(binding, handoff.Invoke, Token)).Status);
        Assert.NotEqual(0, checkThread);
        Assert.Equal((checkThread, checkThread), (hookThread, handoffThread));
        Assert.True(pool);
        Assert.True(lockFree);
        Assert.Single(handoff.Urls);
    }

    [Fact]
    public async Task ABlockedHandoffHoldsNoSlotAndDoesNotHoldTheSchedulersShutdown()
    {
        SchedulerHarness harness = await WithOtherAsync(new PluginSchedulerOptions { MaxConcurrency = 1, ShutdownTimeout = TimeSpan.FromSeconds(5) });
        var handoff = new RecordingHandoff { Gate = new Gate(observeCancellation: false) };
        using var cancellation = new CancellationTokenSource();
        Task<UrlActionResult> pending = harness.Scheduler.HandOffUrlActionAsync(SchedulerActionTests.Bind(harness, "Open"), handoff.Invoke, cancellation.Token);
        await handoff.Gate.Entered.WaitAsync(Guard, Token);

        Assert.Equal(1, harness.Snapshot.AvailableSlots);
        Assert.Equal(RefreshRequestStatus.Accepted, harness.Refresh("b.ps1"));
        await harness.AdvanceAsync(PluginSchedulingPolicy.MinimumRelaunchDelay);
        Assert.Equal(2, harness.Ops.Launches("b.ps1"));

        // Once begun, it cannot be taken back, and its outcome is still reported when it returns.
        await cancellation.CancelAsync();
        Assert.True((await harness.Scheduler.StopAsync(Token).WaitAsync(Guard, Token)).IsComplete);
        Assert.False(pending.IsCompleted);
        handoff.Gate.Release();
        Assert.Equal(UrlActionStatus.HandedOff, (await pending.WaitAsync(Guard, Token)).Status);
        Assert.Single(handoff.Urls);
        await harness.DisposeAsync();
    }

    [Fact]
    public async Task AFailedOrThrowingHandoffIsReportedWithoutFaultingTheScheduler()
    {
        await using SchedulerHarness harness = await SchedulerActionTests.PublishedAsync();
        OutputActionBinding binding = SchedulerActionTests.Bind(harness, "Open");
        UrlActionResult failed = await harness.Scheduler.HandOffUrlActionAsync(binding, new RecordingHandoff { Problem = "no handler" }.Invoke, Token);
        Assert.Equal((UrlActionStatus.HandoffFailed, "no handler"), (failed.Status, failed.Problem));
        var throwing = new RecordingHandoff { Called = () => throw new NotSupportedException() };
        await Assert.ThrowsAsync<NotSupportedException>(() => harness.Scheduler.HandOffUrlActionAsync(binding, throwing.Invoke, Token));
        Assert.Equal(SchedulerLifecycle.Running, harness.Snapshot.Lifecycle);
        Assert.Equal(OutputActionBindingStatus.Current, harness.Scheduler.CheckActionBinding(binding));
    }
}
