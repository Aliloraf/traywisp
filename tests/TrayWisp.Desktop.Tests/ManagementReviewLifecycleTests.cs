using System.Text;
using TrayWisp.Core.Plugins;
using TrayWisp.Core.Scheduling;
using TrayWisp.Core.Trust;
using TrayWisp.Desktop.Management;
using TrayWisp.Desktop.Tray;
using TrayWisp.Runtime.Scheduling;
using TrayWisp.Runtime.Tests.Scheduling;
using TrayWisp.Runtime.Trust;
using Xunit;

namespace TrayWisp.Desktop.Tests;

// A source review belongs to one tracking of its plugin: from its discovery to its removal. Whatever comes back later under
// the same identity, with other or the same bytes, is reviewed again, also when the removal was never delivered on its own.
public sealed class ManagementReviewLifecycleTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static PluginId Id(string value) => PluginId.Create(value);

    // How the snapshots of a removal and a return reach the window.
    public enum Delivery
    {
        // The snapshot without the plugin, then the one with its replacement.
        Separate,

        // Only the latest.
        Coalesced,

        // None before the result of the read.
        NotYet,
    }

    private static async Task<ManagementViewModel> StartReadingAsync(HostHarness harness, string id)
    {
        harness.Ops.Add(id);
        harness.Services.SetSource(id, "original source");
        await harness.StartAsync();
        ManagementViewModel view = harness.Open(id);

        // The source has been captured when the gate is entered; its result is late, and no cancellation holds it back.
        harness.Services.ReviewGate = new Gate(observeCancellation: false);
        harness.Services.IgnoreCancellation = true;
        view.ReviewCommand.Execute(null);
        await harness.Services.ReviewGate.Entered;
        return view;
    }

    private static async Task RemoveAsync(HostHarness harness, string id, bool deliver = true)
    {
        harness.Ops.Delete(id);
        await harness.Scheduling.RescanAsync();
        Assert.Null(harness.Scheduling.Snapshot.Find(Id(id)));
        if (deliver)
        {
            await harness.SettleAsync();
        }
    }

    private static async Task ReplaceAsync(HostHarness harness, string id, Delivery delivery, bool sameBytes)
    {
        ScheduledPlugin old = harness.Host.Snapshot.Find(Id(id))!;
        long delivered = harness.Host.Snapshot.Revision;
        await RemoveAsync(harness, id, deliver: delivery == Delivery.Separate);
        if (!sameBytes)
        {
            harness.Services.SetSource(id, "replacement source");
        }

        harness.Ops.Add(id, content: sameBytes ? 1 : 2);
        await harness.Scheduling.RescanAsync();

        // The per-entry revision says nothing: it is the same. The tracking differs.
        ScheduledPlugin replacement = harness.Scheduling.Plugin(id);
        Assert.Equal(old.LifecycleRevision, replacement.LifecycleRevision);
        Assert.NotEqual(old.TrackingInstance, replacement.TrackingInstance);
        if (delivery == Delivery.Separate)
        {
            await harness.SettleAsync();
            return;
        }

        // The removal was not shown on its own.
        Assert.Equal(delivered, harness.Host.Snapshot.Revision);
        if (delivery == Delivery.Coalesced)
        {
            await harness.SettleAsync();
            Assert.True(harness.Host.Snapshot.Revision > delivered + 1);
        }
    }

    // Neither shown, kept nor approvable.
    private static void AssertNothingActionable(HostHarness harness, string id)
    {
        ManagementViewModel view = harness.View;
        Assert.Null(view.Review);
        Assert.Null(harness.Management.CurrentReview);
        view.ReviewAcknowledged = true;
        Assert.False(view.ReviewAcknowledged);
        Assert.False(view.ApproveCommand.CanExecute(null));
        view.ApproveCommand.Execute(null);
        harness.Management.Approve(Id(id));
        Assert.Empty(harness.ManagementUi.Confirmations);
        Assert.Equal(0, harness.Services.Count("Approve"));
        Assert.Null(harness.Ops.ApprovalOf(id));
        Assert.Equal(Id(id), view.SelectedId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AReviewThatEndsAfterItsPluginWasRemovedIsDiscarded(bool delivered)
    {
        await using var harness = new HostHarness();
        ManagementViewModel view = await StartReadingAsync(harness, "a.ps1");
        ManagementOperation read = harness.Management.Read!;
        await RemoveAsync(harness, "a.ps1", delivered);
        Assert.Equal(delivered, read.IsCancelled);

        // Still the one read operation until it has ended, and the selection stays on the identity.
        Assert.Same(read, harness.Management.Read);
        harness.Services.ReviewGate!.Release();
        await harness.Management.Ended.WaitAsync(Guard, Token);
        AssertNothingActionable(harness, "a.ps1");
        Assert.Contains(harness.Management.Reports, report => report.Plugin == "a.ps1" && report.Message.StartsWith("The source that was being read is not shown", StringComparison.Ordinal));
        await harness.SettleAsync();
        Assert.Null(view.SelectedItem);
        Assert.False(view.Details!.IsTracked);
        Assert.Null(harness.Management.Read);
        Assert.True(read.IsReleased);
    }

    [Theory]
    [InlineData(Delivery.Separate, false)]
    [InlineData(Delivery.Separate, true)]
    [InlineData(Delivery.Coalesced, false)]
    [InlineData(Delivery.Coalesced, true)]
    [InlineData(Delivery.NotYet, false)]
    [InlineData(Delivery.NotYet, true)]
    public async Task AReviewOfAnEarlierPluginIsNeverShownForItsReplacement(Delivery delivery, bool sameBytes)
    {
        await using var harness = new HostHarness();
        ManagementViewModel view = await StartReadingAsync(harness, "a.ps1");
        ManagementOperation read = harness.Management.Read!;
        await ReplaceAsync(harness, "a.ps1", delivery, sameBytes);
        Assert.Equal(delivery != Delivery.NotYet, read.IsCancelled);
        harness.Services.ReviewGate!.Release();
        await harness.Management.Ended.WaitAsync(Guard, Token);
        AssertNothingActionable(harness, "a.ps1");
        Assert.Equal(1, harness.Management.Reports.Count(report => report.Message.StartsWith("The source that was being read is not shown", StringComparison.Ordinal)));
        await harness.SettleAsync();
        AssertNothingActionable(harness, "a.ps1");

        // The replacement is reviewed on its own, and approved as exactly what it is.
        Assert.Equal(Id("a.ps1"), view.SelectedItem!.Id);
        await harness.ReviewAndRequestApprovalAsync();
        byte[] expected = Encoding.UTF8.GetBytes(sameBytes ? "original source" : "replacement source");
        Assert.Equal(FakeManagementServices.Fingerprint(expected), view.Review!.Fingerprint);
        harness.ManagementUi.Answer(true);
        await harness.CompleteManagementAsync();
        Assert.Contains($"Approve a.ps1 {FakeManagementServices.Fingerprint(expected).Value}", harness.Services.Calls);
        Assert.NotNull(harness.Ops.ApprovalOf("a.ps1"));
    }

    // The window never accumulates what was removed; only the current plugin's review is bound to anything.
    [Fact]
    public async Task RepeatedReplacementsDuringOneReadStayOneRead()
    {
        await using var harness = new HostHarness();
        ManagementViewModel view = await StartReadingAsync(harness, "a.ps1");
        ManagementOperation read = harness.Management.Read!;
        for (int i = 0; i < 10; i++)
        {
            await ReplaceAsync(harness, "a.ps1", i % 2 == 0 ? Delivery.Separate : Delivery.Coalesced, sameBytes: true);
            view.ReviewCommand.Execute(null);
            harness.Management.ReviewSource(Id("a.ps1"));
        }

        Assert.Same(read, harness.Management.Read);
        Assert.Equal(1, harness.Services.Count("Review"));
        harness.Services.ReviewGate!.Release();
        await harness.Management.Ended.WaitAsync(Guard, Token);
        AssertNothingActionable(harness, "a.ps1");
    }

    [Theory]
    [InlineData(Delivery.Separate)]
    [InlineData(Delivery.Coalesced)]
    public async Task ACompletedReviewAndItsConfirmationEndWithTheirPlugin(Delivery delivery)
    {
        await using var harness = new HostHarness();
        harness.Ops.Add("a.ps1");
        await harness.StartAsync();
        ManagementViewModel view = harness.Open("a.ps1");
        await harness.ReviewAndRequestApprovalAsync();

        // The answer wins the race against the withdrawal.
        harness.ManagementUi.IgnoreCancellation = true;
        ManagementOperation approval = harness.Management.Mutation!;
        await ReplaceAsync(harness, "a.ps1", delivery, sameBytes: true);
        Assert.True(approval.IsCancelled);
        Assert.Null(view.Review);
        harness.ManagementUi.Answer(true);
        await harness.CompleteManagementAsync();
        Assert.Equal(0, harness.Services.Count("Approve"));
        Assert.Null(harness.Ops.ApprovalOf("a.ps1"));
        Assert.Single(harness.ManagementUi.Confirmations);
    }

    // The scheduler already tracks the replacement, and the window does not know it yet.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AReviewOfAnEarlierPluginCannotBeApprovedBeforeItsReplacementIsShown(bool confirming)
    {
        await using var harness = new HostHarness();
        harness.Ops.Add("a.ps1");
        await harness.StartAsync();
        ManagementViewModel view = harness.Open("a.ps1");
        if (confirming)
        {
            await harness.ReviewAndRequestApprovalAsync();
        }
        else
        {
            view.ReviewCommand.Execute(null);
            await harness.CompleteManagementAsync();
            view.ReviewAcknowledged = true;
        }

        await ReplaceAsync(harness, "a.ps1", Delivery.NotYet, sameBytes: true);
        if (confirming)
        {
            harness.ManagementUi.Answer(true);
        }
        else
        {
            view.ApproveCommand.Execute(null);
        }

        await harness.Management.Ended.WaitAsync(Guard, Token);
        Assert.Equal(confirming ? 1 : 0, harness.ManagementUi.Confirmations.Count);
        Assert.Equal(0, harness.Services.Count("Approve"));
        Assert.Null(harness.Ops.ApprovalOf("a.ps1"));
        Assert.Null(view.Review);
        Assert.Null(harness.Management.CurrentReview);
        Assert.Contains("Nothing was approved", harness.Management.Reports[0].Message, StringComparison.Ordinal);
    }

    // Also one that cannot be approved: what is shown is not the replacement's.
    [Fact]
    public async Task ARefusedReviewIsNotShownForTheReplacementEither()
    {
        await using var harness = new HostHarness();
        harness.Ops.Add("a.ps1");
        harness.Services.SetSource("a.ps1", [0x4D, 0x5A, 0, 0]);
        await harness.StartAsync();
        ManagementViewModel view = harness.Open("a.ps1");
        view.ReviewCommand.Execute(null);
        await harness.CompleteManagementAsync();
        Assert.True(view.HasReview);
        await ReplaceAsync(harness, "a.ps1", Delivery.Coalesced, sameBytes: false);
        Assert.False(view.HasReview);
    }

    // Everything else that happens meanwhile, to other plugins or to this one, ends no review.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyTheEndOfItsPluginsTrackingEndsAReview(bool completed)
    {
        await using var harness = new HostHarness();
        harness.Ops.AutoComplete = _ => RunOutcome.Succeeded;
        harness.Ops.Add("gone.ps1");
        await harness.StartAsync("a.1m.ps1", "b.1m.ps1");
        ManagementViewModel view = harness.Open("a.1m.ps1");
        harness.Services.ReviewGate = new Gate();
        view.ReviewCommand.Execute(null);
        await harness.Services.ReviewGate.Entered;
        if (completed)
        {
            harness.Services.ReviewGate.Release();
            await harness.CompleteManagementAsync();
            view.ReviewAcknowledged = true;
        }

        // Others: removed, replaced, added, disabled, run.
        harness.Ops.Delete("gone.ps1");
        await harness.Scheduling.RescanAsync();
        await harness.SettleAsync();
        harness.Ops.Add("gone.ps1");
        harness.Ops.Add("new.ps1");
        harness.Ops.Modify("b.1m.ps1");
        await harness.Scheduling.RescanAsync();
        harness.Scheduling.Scheduler.SetEnabled(Id("b.1m.ps1"), enabled: false);

        // This one: scheduled and manual runs, a trust notification, an incomplete scan without it, a lost folder.
        int launches = harness.Ops.Launches("a.1m.ps1");
        await harness.AdvanceAsync(TimeSpan.FromMinutes(5));
        harness.Scheduling.Refresh("a.1m.ps1");
        await harness.AdvanceAsync(TimeSpan.FromSeconds(2));
        Assert.True(harness.Ops.Launches("a.1m.ps1") >= launches + 5);
        harness.Scheduling.Scheduler.NotifyTrustChanged(Id("a.1m.ps1"));
        await harness.SettleAsync();
        harness.Ops.ScanComplete = false;
        harness.Ops.Delete("a.1m.ps1");
        await harness.Scheduling.RescanAsync();
        await harness.SettleAsync();
        Assert.Equal(PluginPresence.Uncertain, harness.Scheduling.Plugin("a.1m.ps1").Presence);
        harness.Ops.Add("a.1m.ps1");
        harness.Ops.ScanComplete = true;
        await harness.Scheduling.RescanAsync();
        await harness.SettleAsync();

        if (!completed)
        {
            Assert.False(harness.Management.Read!.IsCancelled);
            harness.Services.ReviewGate.Release();
            await harness.CompleteManagementAsync();
            view.ReviewAcknowledged = true;
        }

        Assert.NotNull(harness.Management.CurrentReview);
        Assert.True(view.Review!.CanApprove);
        Assert.True(view.ReviewAcknowledged);
        Assert.True(view.ApproveCommand.CanExecute(null));
    }

    [Fact]
    public async Task APluginThatIsNotTrackedIsNotReviewed()
    {
        await using var harness = new HostHarness();
        await harness.StartAsync();
        harness.Open("gone.ps1");
        harness.Management.ReviewSource(Id("gone.ps1"));
        await harness.CompleteManagementAsync();
        Assert.Empty(harness.Services.Calls);
        Assert.Contains(DesktopDiagnosticCode.ManagementRejected, harness.Codes);
    }
}
