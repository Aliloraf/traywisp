using Microsoft.Win32.SafeHandles;
using TrayWisp.Core.Plugins;
using TrayWisp.Core.Scheduling;
using TrayWisp.Runtime.Scheduling;
using Xunit;

namespace TrayWisp.Runtime.Tests.Scheduling;

// The caller's cancellation of a command action at every point between the request and its end. The fake engine records
// every call and every "launch", so the absence of a process is observed, not inferred from a status.
public sealed class ActionCancellationTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);

    private static CancellationToken Token => SchedulerHarness.Token;

    private static OutputActionBinding Run(SchedulerHarness harness) => SchedulerActionTests.Bind(harness, "Run");

    // The slot is free, no source is kept, nothing is pending, and the plugin can act again.
    private static async Task AssertReleasedAsync(SchedulerHarness harness)
    {
        await harness.SettleAsync();
        Assert.Equal(0, harness.Snapshot.ActiveRuns);
        Assert.Equal(harness.Snapshot.MaxConcurrency, harness.Snapshot.AvailableSlots);
        Assert.Empty(harness.Snapshot.CleanupBlocks);
        Assert.False(harness.Plugin("a.ps1").ManualRefreshPending);
        Assert.Equal((0, true), harness.Scheduler.UndisposedCancellationSources);
        Assert.DoesNotContain(harness.Snapshot.Diagnostics, diagnostic => diagnostic.Code == SchedulerDiagnosticCode.SchedulerFaulted);

        harness.Ops.CommandCheckGate = null;
        harness.Ops.AutoCompleteCommand = _ => CommandActionStatus.Succeeded;
        CommandActionResult next = await harness.Scheduler.RunCommandActionAsync(SchedulerActionTests.Bind(harness, "Quiet"), cancellationToken: Token).WaitAsync(Guard, Token);
        Assert.Equal(CommandActionStatus.Succeeded, next.Status);
    }

    private static void AssertNothingRan(SchedulerHarness harness, CommandActionResult result)
    {
        Assert.Equal(CommandActionStatus.Cancelled, result.Status);
        Assert.False(result.Started);
        Assert.Null(result.FollowUpRefresh);
        Assert.Empty(harness.Ops.Commands);
        Assert.Equal(1, harness.Ops.Launches("a.ps1"));
    }

    [Fact]
    public async Task AnAlreadyCancelledTokenReservesNothing()
    {
        bool reserving = false;
        await using SchedulerHarness harness = await SchedulerActionTests.PublishedAsync(hooks: new SchedulerTestHooks { ActionReserving = _ => reserving = true });
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        long revision = harness.Snapshot.Revision;

        CommandActionResult result = await harness.Scheduler.RunCommandActionAsync(Run(harness), cancellationToken: cancellation.Token);

        AssertNothingRan(harness, result);
        Assert.False(reserving);
        Assert.Equal(0, harness.Ops.CommandEngineCalls);
        Assert.Equal(revision, harness.Snapshot.Revision);
        await AssertReleasedAsync(harness);
    }

    [Fact]
    public async Task ACancellationJustBeforeTheReservationReservesNothing()
    {
        using var cancellation = new CancellationTokenSource();
        await using SchedulerHarness harness = await SchedulerActionTests.PublishedAsync(hooks: new SchedulerTestHooks { ActionReserving = _ => cancellation.Cancel() });
        long revision = harness.Snapshot.Revision;

        CommandActionResult result = await harness.Scheduler.RunCommandActionAsync(Run(harness), cancellationToken: cancellation.Token);

        AssertNothingRan(harness, result);
        Assert.Equal(0, harness.Ops.CommandEngineCalls);
        Assert.Equal(revision, harness.Snapshot.Revision);
    }

    [Fact]
    public async Task ACancellationAfterTheReservationNeverReachesTheEngine()
    {
        using var cancellation = new CancellationTokenSource();
        var worker = new Gate(observeCancellation: false);
        bool armed = false;
        await using SchedulerHarness harness = await SchedulerActionTests.PublishedAsync(hooks: new SchedulerTestHooks
        {
            AttemptStarting = _ =>
            {
                if (armed)
                {
                    worker.Wait(CancellationToken.None);
                }
            },
        });
        armed = true;

        Task<CommandActionResult> pending = harness.Scheduler.RunCommandActionAsync(Run(harness), cancellationToken: cancellation.Token);
        await worker.Entered.WaitAsync(Guard, Token);
        Assert.Equal(1, harness.Snapshot.ActiveRuns);
        await cancellation.CancelAsync();
        Assert.Equal(PluginActivity.Cancelling, harness.Plugin("a.ps1").Activity);
        armed = false;
        worker.Release();

        AssertNothingRan(harness, await pending.WaitAsync(Guard, Token));
        Assert.Equal(0, harness.Ops.CommandEngineCalls);
        await AssertReleasedAsync(harness);
    }

    [Fact]
    public async Task ACancelledTokenWhoseCallbackIsDelayedNeverReachesTheEngine()
    {
        using var cancellation = new CancellationTokenSource();
        var worker = new Gate(observeCancellation: false);
        var callback = new Gate(observeCancellation: false);
        bool armed = false;
        await using SchedulerHarness harness = await SchedulerActionTests.PublishedAsync(hooks: new SchedulerTestHooks
        {
            AttemptStarting = _ =>
            {
                if (armed)
                {
                    worker.Wait(CancellationToken.None);
                }
            },
        });
        armed = true;
        Task<CommandActionResult> pending = harness.Scheduler.RunCommandActionAsync(Run(harness), cancellationToken: cancellation.Token);
        await worker.Entered.WaitAsync(Guard, Token);

        // Callbacks run in reverse order of registration: this one holds back the scheduler's.
        cancellation.Token.Register(() => callback.Wait(CancellationToken.None));
        Task cancelling = cancellation.CancelAsync();
        await callback.Entered.WaitAsync(Guard, Token);
        armed = false;
        worker.Release();

        AssertNothingRan(harness, await pending.WaitAsync(Guard, Token));
        Assert.Equal(0, harness.Ops.CommandEngineCalls);

        // The held callback arrives after the attempt has ended and its source was released: it does nothing.
        callback.Release();
        await cancelling.WaitAsync(Guard, Token);
        await AssertReleasedAsync(harness);
    }

    [Fact]
    public async Task ACancellationBeforeTheEngineCallStartsNothing()
    {
        using var cancellation = new CancellationTokenSource();
        bool armed = false;
        await using SchedulerHarness harness = await SchedulerActionTests.PublishedAsync(hooks: new SchedulerTestHooks
        {
            EngineCalling = _ =>
            {
                if (armed)
                {
                    cancellation.Cancel();
                }
            },
        });
        armed = true;
        bool? cancelledAtEntry = null;
        harness.Ops.TokenObserved = (operation, token) => cancelledAtEntry = operation == "command" ? token.IsCancellationRequested : cancelledAtEntry;

        CommandActionResult result = await harness.Scheduler.RunCommandActionAsync(Run(harness), cancellationToken: cancellation.Token).WaitAsync(Guard, Token);

        // After the decision to start: the engine is called with a token that is already cancelled, and starts nothing.
        AssertNothingRan(harness, result);
        Assert.Equal(1, harness.Ops.CommandEngineCalls);
        Assert.True(cancelledAtEntry);
        armed = false;
        harness.Ops.TokenObserved = null;
        await AssertReleasedAsync(harness);
    }

    [Fact]
    public async Task ACancellationWhileTheLaunchTimeCheckIsBlockedStartsNothing()
    {
        await using SchedulerHarness harness = await SchedulerActionTests.PublishedAsync();
        using var cancellation = new CancellationTokenSource();
        harness.Ops.CommandCheckGate = new Gate();
        Task<CommandActionResult> pending = harness.Scheduler.RunCommandActionAsync(Run(harness), cancellationToken: cancellation.Token);
        await harness.Ops.CommandCheckGate.Entered.WaitAsync(Guard, Token);

        await cancellation.CancelAsync();

        AssertNothingRan(harness, await pending.WaitAsync(Guard, Token));
        Assert.Equal(1, harness.Ops.CommandEngineCalls);
        await AssertReleasedAsync(harness);
    }

    [Fact]
    public async Task ACancellationDuringExecutionEndsTheProgramAndReleasesTheSource()
    {
        await using SchedulerHarness harness = await SchedulerActionTests.PublishedAsync();
        using var cancellation = new CancellationTokenSource();
        SafeWaitHandle? handle = null;
        harness.Ops.TokenObserved = (operation, token) => handle = operation == "command" ? token.WaitHandle.SafeWaitHandle : handle;
        OutputActionBinding binding = Run(harness);
        Task<CommandActionResult> pending = harness.Scheduler.RunCommandActionAsync(binding, cancellationToken: cancellation.Token);
        await harness.SettleAsync();
        FakeCommand command = Assert.Single(harness.Ops.ActiveCommands);
        Assert.Equal(binding.Approval, command.Approval);
        Assert.False(handle!.IsClosed);

        await cancellation.CancelAsync();

        CommandActionResult result = await pending.WaitAsync(Guard, Token);
        Assert.Equal((CommandActionStatus.Cancelled, (RefreshRequestStatus?)null), (result.Status, result.FollowUpRefresh));
        Assert.True(result.Started);
        await harness.SettleAsync();
        Assert.True(handle.IsClosed);
        harness.Ops.TokenObserved = null;
        await AssertReleasedAsync(harness);
        await harness.AdvanceAsync(TimeSpan.FromMinutes(1));
        Assert.Equal(1, harness.Ops.Launches("a.ps1"));
    }

    [Fact]
    public async Task ABlockingEngineCallbackHoldsNeitherTheCallerNorTheLock()
    {
        await using SchedulerHarness harness = await SchedulerActionTests.PublishedAsync();
        using var cancellation = new CancellationTokenSource();
        harness.Ops.RunsHonorCancellation = false;
        Task<CommandActionResult> pending = harness.Scheduler.RunCommandActionAsync(Run(harness), cancellationToken: cancellation.Token);
        await harness.SettleAsync();
        FakeCommand command = Assert.Single(harness.Ops.ActiveCommands);
        var callback = new Gate(observeCancellation: false);
        command.Token.Register(() => callback.Wait(CancellationToken.None));

        // Synchronously on this thread: the engine's callback runs elsewhere, and the scheduler stays usable meanwhile.
        cancellation.Cancel();
        await callback.Entered.WaitAsync(Guard, Token);
        Assert.Equal(PluginActivity.Cancelling, harness.Plugin("a.ps1").Activity);

        // The program ends while the callback still runs: the result is returned, the source is kept until it returns.
        command.Complete(CommandActionStatus.Cancelled);
        Assert.Equal(CommandActionStatus.Cancelled, (await pending.WaitAsync(Guard, Token)).Status);
        Assert.Equal(1, harness.Scheduler.UndisposedCancellationSources.Attempts);
        callback.Release();
        await AssertReleasedAsync(harness);
    }

    [Fact]
    public async Task ACancellationRacingASuccessRequestsNoFollowUpRefresh()
    {
        await using SchedulerHarness harness = await SchedulerActionTests.PublishedAsync();
        using var cancellation = new CancellationTokenSource();
        harness.Ops.RunsHonorCancellation = false;
        int checks = harness.Ops.ApprovalChecks;
        Task<CommandActionResult> pending = harness.Scheduler.RunCommandActionAsync(Run(harness), cancellationToken: cancellation.Token);
        await harness.SettleAsync();

        // The program exits normally although its cancellation was requested: reported as what it is, without a refresh.
        await cancellation.CancelAsync();
        Assert.Single(harness.Ops.ActiveCommands).Complete(CommandActionStatus.Succeeded);
        CommandActionResult result = await pending.WaitAsync(Guard, Token);
        Assert.Equal((CommandActionStatus.Succeeded, (RefreshRequestStatus?)null), (result.Status, result.FollowUpRefresh));
        Assert.Equal(checks, harness.Ops.ApprovalChecks);
        await AssertReleasedAsync(harness);
        await harness.AdvanceAsync(TimeSpan.FromMinutes(1));
        Assert.Equal(1, harness.Ops.Launches("a.ps1"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACancellationDuringTheFollowUpCheckRequestsNoRefresh(bool beforeDecision)
    {
        await using SchedulerHarness harness = await SchedulerActionTests.PublishedAsync();
        using var cancellation = new CancellationTokenSource();
        var check = new Gate(observeCancellation: beforeDecision);
        if (beforeDecision)
        {
            harness.Ops.ApprovalCheckGate = check;
        }
        else
        {
            harness.Ops.ApprovalResultGate = check;
        }

        Task<CommandActionResult> pending = harness.Scheduler.RunCommandActionAsync(Run(harness), cancellationToken: cancellation.Token);
        await harness.SettleAsync();
        Assert.Single(harness.Ops.ActiveCommands).Complete(CommandActionStatus.Succeeded);
        await check.Entered.WaitAsync(Guard, Token);

        // The program has ended and its approval is being checked; the action still holds its slot.
        Assert.Equal(1, harness.Snapshot.ActiveRuns);
        await cancellation.CancelAsync();
        check.Release();

        CommandActionResult result = await pending.WaitAsync(Guard, Token);
        Assert.Equal((CommandActionStatus.Succeeded, (RefreshRequestStatus?)null), (result.Status, result.FollowUpRefresh));
        await AssertReleasedAsync(harness);
        await harness.AdvanceAsync(TimeSpan.FromMinutes(1));
        Assert.Equal(1, harness.Ops.Launches("a.ps1"));
    }

    [Fact]
    public async Task ACancelledProgramWithUnconfirmedCleanupKeepsItsSlotAndBlocksThePlugin()
    {
        await using SchedulerHarness harness = await SchedulerActionTests.PublishedAsync();
        using var cancellation = new CancellationTokenSource();
        harness.Ops.RunsHonorCancellation = false;
        Task<CommandActionResult> pending = harness.Scheduler.RunCommandActionAsync(Run(harness), cancellationToken: cancellation.Token);
        await harness.SettleAsync();
        await cancellation.CancelAsync();
        Assert.Single(harness.Ops.ActiveCommands).Complete(CommandActionStatus.CleanupIncomplete);

        CommandActionResult result = await pending.WaitAsync(Guard, Token);
        Assert.Equal((CommandActionStatus.CleanupIncomplete, (RefreshRequestStatus?)null), (result.Status, result.FollowUpRefresh));
        await harness.SettleAsync();
        Assert.Equal(PluginId.Create("a.ps1"), Assert.Single(harness.Snapshot.CleanupBlocks).Id);
        Assert.Equal(harness.Snapshot.MaxConcurrency - 1, harness.Snapshot.AvailableSlots);
        Assert.Equal((0, true), harness.Scheduler.UndisposedCancellationSources);
    }

    [Fact]
    public async Task CancellationsRacingTheReservationAndTheEndNeverLeakASlotOrASource()
    {
        await using SchedulerHarness harness = await SchedulerActionTests.PublishedAsync();
        OutputActionBinding binding = SchedulerActionTests.Bind(harness, "Quiet");
        for (int i = 0; i < 200; i++)
        {
            using var cancellation = new CancellationTokenSource();
            int early = i % 3;
            harness.Ops.AutoCompleteCommand = early == 0 ? null : _ => CommandActionStatus.Succeeded;
            Task cancelling = Task.Run(cancellation.Cancel, Token);
            CommandActionResult result = await harness.Scheduler.RunCommandActionAsync(binding, cancellationToken: cancellation.Token).WaitAsync(Guard, Token);
            await cancelling.WaitAsync(Guard, Token);
            Assert.Contains(result.Status, early == 0 ? [CommandActionStatus.Cancelled] : new[] { CommandActionStatus.Cancelled, CommandActionStatus.Succeeded });
            await harness.SettleAsync();
            Assert.Equal(0, harness.Snapshot.ActiveRuns);
            Assert.Equal((0, true), harness.Scheduler.UndisposedCancellationSources);
        }
    }
}
