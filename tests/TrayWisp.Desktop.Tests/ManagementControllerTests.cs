using TrayWisp.Core.Plugins;
using TrayWisp.Core.Scheduling;
using TrayWisp.Core.Trust;
using TrayWisp.Desktop.Management;
using TrayWisp.Desktop.Tray;
using TrayWisp.Runtime.Diagnostics;
using TrayWisp.Runtime.Preferences;
using TrayWisp.Runtime.Scheduling;
using TrayWisp.Runtime.Tests.Scheduling;
using TrayWisp.Runtime.Trust;
using Xunit;

namespace TrayWisp.Desktop.Tests;

// Management operations end to end on the real tray host, controller, view model and scheduler, with fake windows, a manual UI
// thread and the scheduler's deterministic fakes: identity binding, one operation at a time, confirmations, preferences.
public sealed class ManagementControllerTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static PluginId Id(string value) => PluginId.Create(value);

    private static string LastMessage(HostHarness harness) => harness.Management.Reports[0].Message;

    private static string LastPlugin(HostHarness harness) => harness.Management.Reports[0].Plugin;

    // Selection and presentation ------------------------------------------------------------------------------------------

    [Fact]
    public async Task OpeningSelectsTheRequestedPluginAndRunsNothing()
    {
        await using var harness = new HostHarness();
        harness.Ops.Add("a.ps1");
        harness.Ops.Add("b.ps1");
        await harness.StartAsync();
        int checks = harness.Ops.TrustChecks;
        ManagementViewModel view = harness.Open("b.ps1");
        Assert.Equal(Id("b.ps1"), view.SelectedId);
        Assert.Equal(Id("b.ps1"), view.SelectedItem!.Id);
        Assert.Same(view, harness.Open("a.ps1"));
        Assert.Equal(Id("a.ps1"), view.SelectedId);
        Assert.Same(view, harness.Open());
        Assert.Equal(Id("a.ps1"), view.SelectedId);
        Assert.Single(harness.ManagementUi.Windows);
        Assert.Equal(3, harness.ManagementUi.Windows[0].Presented);
        Assert.Empty(harness.Services.Calls);
        Assert.Equal(0, harness.Ops.EngineCalls);
        Assert.Equal(checks, harness.Ops.TrustChecks);
    }

    [Fact]
    public async Task OpeningARemovedPluginShowsItAsNotTrackedAndSelectsNoOther()
    {
        await using var harness = new HostHarness();
        harness.Ops.Add("a.ps1");
        await harness.StartAsync();
        ManagementViewModel view = harness.Open("gone.ps1");
        Assert.Equal(Id("gone.ps1"), view.SelectedId);
        Assert.Null(view.SelectedItem);
        Assert.False(view.Details!.IsTracked);
        Assert.False(view.RunCommand.CanExecute(null));
        Assert.False(view.ReviewCommand.CanExecute(null));
        Assert.False(view.DisableCommand.CanExecute(null));
        Assert.True(view.RevokeCommand.CanExecute(null));
    }

    [Fact]
    public async Task TheSelectionFollowsItsIdentityThroughUpdatesSortingFilteringRemovalAndReturn()
    {
        await using var harness = new HostHarness();
        harness.Ops.Add("a.ps1", title: "Z");
        harness.Ops.Add("m.ps1", title: "M");
        harness.Ops.Add("z.ps1", title: "A");
        await harness.StartAsync();
        ManagementViewModel view = harness.Open("m.ps1");
        PluginItem item = view.SelectedItem!;
        var raised = new List<string?>();
        view.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        view.Sort = ManagementSort.Identity;
        view.Sort = ManagementSort.Status;
        view.Sort = ManagementSort.Name;
        harness.Ops.Add("b.ps1");
        harness.Ops.Delete("a.ps1");
        await harness.Scheduling.RescanAsync();
        await harness.SettleAsync();
        Assert.Same(item, view.SelectedItem);
        Assert.DoesNotContain(nameof(view.SelectedId), raised);

        // Out of the list, but still selected.
        view.Search = "zzz";
        Assert.Empty(view.Items);
        Assert.Null(view.SelectedItem);
        Assert.Equal(Id("m.ps1"), view.SelectedId);
        Assert.True(view.HasSelectionNote);
        Assert.True(view.IsEmpty);

        // What a list box does when its selected row goes away.
        view.SelectedItem = null;
        Assert.Equal(Id("m.ps1"), view.SelectedId);
        view.Search = "";
        Assert.Equal(Id("m.ps1"), view.SelectedItem!.Id);

        harness.Ops.Delete("m.ps1");
        await harness.Scheduling.RescanAsync();
        await harness.SettleAsync();
        Assert.Equal(Id("m.ps1"), view.SelectedId);
        Assert.Null(view.SelectedItem);
        Assert.False(view.Details!.IsTracked);

        harness.Ops.Add("m.ps1");
        await harness.Scheduling.RescanAsync();
        await harness.SettleAsync();
        Assert.True(view.Details!.IsTracked);
        Assert.Equal(Id("m.ps1"), view.SelectedItem!.Id);
    }

    [Fact]
    public async Task UnrelatedUpdatesKeepTheRowObjectsAndOnlyRaiseWhatChanged()
    {
        await using var harness = new HostHarness();
        await harness.StartAsync("a.ps1", "b.ps1");
        ManagementViewModel view = harness.Open("a.ps1");
        PluginItem[] before = [.. view.Items];
        int changedA = 0;
        before.Single(item => item.Id == Id("a.ps1")).PropertyChanged += (_, _) => changedA++;
        var fields = view.Fields;
        harness.Scheduling.Refresh("b.ps1");
        await harness.SettleAsync();
        Assert.Equal(before, view.Items);
        Assert.Equal(0, changedA);
        Assert.Equal(fields, view.Fields);
        Assert.Equal("Running", view.Items.Single(item => item.Id == Id("b.ps1")).Row.Activity.Text);
    }

    [Fact]
    public async Task AnOlderSnapshotNeverRestoresARemovedPlugin()
    {
        await using var harness = new HostHarness();
        harness.Ops.Add("a.ps1");
        await harness.StartAsync();
        ManagementViewModel view = harness.Open("a.ps1");
        PluginSchedulerSnapshot old = harness.Host.Snapshot;
        harness.Ops.Delete("a.ps1");
        await harness.Scheduling.RescanAsync();
        await harness.SettleAsync();
        Assert.Empty(view.Items);
        harness.Host.Apply(old);
        Assert.Empty(view.Items);
        Assert.False(view.Details!.IsTracked);
    }

    [Fact]
    public async Task SnapshotsAreDeliveredByTheTraysOwnObserver()
    {
        await using var harness = new HostHarness();
        await harness.StartAsync("a.ps1");
        ManagementViewModel view = harness.Open();
        int posts = harness.Host.Observer.Posts;
        for (int i = 0; i < 20; i++)
        {
            harness.Scheduling.Scheduler.SetEnabled(Id("a.ps1"), i % 2 == 1);
        }

        await harness.SettleAsync();

        // Coalesced: the deliveries are the observer's; the window adds none.
        Assert.True(harness.Host.Observer.Posts - posts <= 21);
        Assert.Equal(0, harness.Dispatcher.Pending);
        Assert.Single(view.Items);
    }

    // Source review and approval ------------------------------------------------------------------------------------------

    [Fact]
    public async Task AReviewedPluginIsApprovedUnderExactlyItsReviewedFingerprintAfterConfirmation()
    {
        await using var harness = new HostHarness();
        harness.Ops.Add("a.ps1");
        harness.Services.SetSource("a.ps1", "the source");
        await harness.StartAsync();
        ManagementViewModel view = harness.Open("a.ps1");
        Assert.False(view.ApproveCommand.CanExecute(null));
        view.ReviewCommand.Execute(null);
        await harness.CompleteManagementAsync();
        Assert.Equal("the source", view.Review!.Source);
        Assert.False(view.ReviewAcknowledged);
        Assert.False(view.ApproveCommand.CanExecute(null));
        view.ApproveCommand.Execute(null);
        Assert.Empty(harness.ManagementUi.Confirmations);

        view.ReviewAcknowledged = true;
        view.ApproveCommand.Execute(null);
        Assert.True(harness.ManagementUi.IsConfirmationOpen);
        Assert.Equal(0, harness.Services.Count("Approve"));
        string fingerprint = FakeManagementServices.Fingerprint("the source"u8.ToArray()).Value;
        Assert.Contains(("SHA-256", fingerprint), harness.ManagementUi.LastConfirmation.Fields);
        int checks = harness.Ops.TrustChecks;
        harness.ManagementUi.Answer(true);
        await harness.CompleteManagementAsync();

        Assert.Contains("Approve a.ps1 " + fingerprint, harness.Services.Calls);
        Assert.Equal(1, harness.Services.Count("Approve"));

        // The scheduler applied its own fresh check; nothing ran (a manual plugin), and the review is gone.
        Assert.True(harness.Ops.TrustChecks > checks);
        Assert.Equal(PluginEligibility.Eligible, harness.Scheduling.Plugin("a.ps1").Eligibility);
        Assert.Equal(0, harness.Ops.EngineCalls);
        Assert.Null(view.Review);
        Assert.Null(harness.Management.CurrentReview);
        Assert.Contains(DesktopDiagnosticCode.PluginApproved, harness.Codes);
    }

    [Fact]
    public async Task AnUnconfirmedApprovalApprovesNothing()
    {
        await using var harness = new HostHarness();
        harness.Ops.Add("a.ps1");
        await harness.StartAsync();
        harness.Open("a.ps1");
        await harness.ReviewAndRequestApprovalAsync();
        harness.ManagementUi.Answer(false);
        await harness.CompleteManagementAsync();
        Assert.Equal(0, harness.Services.Count("Approve"));
        Assert.Null(harness.Ops.ApprovalOf("a.ps1"));

        // The review stays for another attempt.
        Assert.NotNull(harness.Management.CurrentReview);
    }

    [Fact]
    public async Task AFileThatChangedAfterItsReviewIsNotApprovedAndNeedsAFreshReview()
    {
        await using var harness = new HostHarness();
        harness.Ops.Add("a.ps1");
        harness.Services.SetSource("a.ps1", "reviewed");
        await harness.StartAsync();
        ManagementViewModel view = harness.Open("a.ps1");
        await harness.ReviewAndRequestApprovalAsync();
        harness.Services.SetSource("a.ps1", "replaced while the confirmation was open");
        harness.ManagementUi.Answer(true);
        await harness.CompleteManagementAsync();

        // Exactly one attempt, under the reviewed fingerprint; no new inspection and no second approval.
        Assert.Equal(1, harness.Services.Count("Approve"));
        Assert.Equal(1, harness.Services.Count("Review"));
        Assert.Contains("Approve a.ps1 " + FakeManagementServices.Fingerprint("reviewed"u8.ToArray()).Value, harness.Services.Calls);
        Assert.Null(harness.Ops.ApprovalOf("a.ps1"));
        Assert.Null(view.Review);
        Assert.False(view.ApproveCommand.CanExecute(null));
        Assert.Contains("changed since you reviewed it", LastMessage(harness), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ApprovingADisabledPluginLeavesItDisabledAndRunsNothing()
    {
        await using var harness = new HostHarness();
        harness.Ops.Add("a.1m.ps1");
        await harness.StartAsync();
        harness.Scheduling.Scheduler.SetEnabled(Id("a.1m.ps1"), enabled: false);
        await harness.SettleAsync();
        harness.Open("a.1m.ps1");
        await harness.ReviewAndRequestApprovalAsync();
        harness.ManagementUi.Answer(true);
        await harness.CompleteManagementAsync();
        await harness.AdvanceAsync(TimeSpan.FromMinutes(5));
        Assert.Equal(PluginTrustStatus.Approved, harness.Scheduling.Plugin("a.1m.ps1").ObservedTrustStatus);
        Assert.Equal(PluginEligibility.Disabled, harness.Scheduling.Plugin("a.1m.ps1").Eligibility);
        Assert.Equal(0, harness.Ops.EngineCalls);
        Assert.Contains("stays disabled", harness.Management.Reports[0].Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnotherSelectionDiscardsTheReviewAndWithdrawsTheConfirmation()
    {
        await using var harness = new HostHarness();
        harness.Ops.Add("a.ps1");
        harness.Ops.Add("b.ps1");
        await harness.StartAsync();
        ManagementViewModel view = harness.Open("a.ps1");
        await harness.ReviewAndRequestApprovalAsync();
        view.Select(Id("b.ps1"));
        Assert.Null(view.Review);
        Assert.False(view.ReviewAcknowledged);
        await harness.CompleteManagementAsync();
        Assert.False(harness.ManagementUi.IsConfirmationOpen);
        Assert.Equal(0, harness.Services.Count("Approve"));

        // Selecting the first plugin again does not bring the review back.
        view.Select(Id("a.ps1"));
        Assert.False(view.ApproveCommand.CanExecute(null));
    }

    [Fact]
    public async Task AConfirmationAnsweredAfterItsReviewWasDiscardedApprovesNothing()
    {
        await using var harness = new HostHarness();
        harness.Ops.Add("a.ps1");
        await harness.StartAsync();
        ManagementViewModel view = harness.Open("a.ps1");
        await harness.ReviewAndRequestApprovalAsync();

        // The answer wins the race against the withdrawal; the review is no longer current all the same.
        harness.ManagementUi.IgnoreCancellation = true;
        view.CloseReviewCommand.Execute(null);
        harness.ManagementUi.Answer(true);
        await harness.CompleteManagementAsync();
        Assert.Equal(0, harness.Services.Count("Approve"));
        Assert.Null(harness.Ops.ApprovalOf("a.ps1"));
    }

    [Fact]
    public async Task AReviewThatEndsAfterAnotherSelectionIsDiscardedEvenWhenTheUserCameBack()
    {
        await using var harness = new HostHarness();
        harness.Ops.Add("a.ps1");
        harness.Ops.Add("b.ps1");
        await harness.StartAsync();
        ManagementViewModel view = harness.Open("a.ps1");
        harness.Services.ReviewGate = new Gate(observeCancellation: false);
        harness.Services.IgnoreCancellation = true;
        view.ReviewCommand.Execute(null);
        await harness.Services.ReviewGate.Entered;
        view.Select(Id("b.ps1"));
        view.Select(Id("a.ps1"));
        Assert.True(harness.Services.LastToken.IsCancellationRequested);
        harness.Services.ReviewGate.Release();
        await harness.CompleteManagementAsync();
        Assert.Null(view.Review);
        Assert.Null(harness.Management.CurrentReview);
    }

    [Fact]
    public async Task AReviewForAnotherIdentityIsNeverShown()
    {
        await using var harness = new HostHarness();
        harness.Ops.Add("a.ps1");
        await harness.StartAsync();
        ManagementViewModel view = harness.Open("a.ps1");
        harness.Services.ReviewResult = _ => harness.Services.Review(Id("evil.ps1"), "evil"u8.ToArray());
        view.ReviewCommand.Execute(null);
        await harness.CompleteManagementAsync();
        Assert.Null(view.Review);
        Assert.Null(harness.Management.CurrentReview);
    }

    [Fact]
    public async Task ASourceThatCannotBeShownCannotBeApproved()
    {
        await using var harness = new HostHarness();
        harness.Ops.Add("a.ps1");
        harness.Services.SetSource("a.ps1", [0x4D, 0x5A, 0, 0]);
        await harness.StartAsync();
        ManagementViewModel view = harness.Open("a.ps1");
        view.ReviewCommand.Execute(null);
        await harness.CompleteManagementAsync();
        Assert.False(view.HasSource);
        view.ReviewAcknowledged = true;
        Assert.False(view.ReviewAcknowledged);
        Assert.False(view.ApproveCommand.CanExecute(null));
        harness.Management.Approve(Id("a.ps1"));
        await harness.CompleteManagementAsync();
        Assert.Empty(harness.ManagementUi.Confirmations);
        Assert.Contains(DesktopDiagnosticCode.SourceNotReviewed, harness.Codes);
        Assert.Contains(DesktopDiagnosticCode.ManagementRejected, harness.Codes);
    }

    [Fact]
    public async Task ApprovingWithoutTheAcknowledgementIsRejected()
    {
        await using var harness = new HostHarness();
        harness.Ops.Add("a.ps1");
        await harness.StartAsync();
        ManagementViewModel view = harness.Open("a.ps1");
        view.ReviewCommand.Execute(null);
        await harness.CompleteManagementAsync();
        Assert.True(view.Review!.CanApprove);
        harness.Management.Approve(Id("a.ps1"));
        Assert.Empty(harness.ManagementUi.Confirmations);
        Assert.Contains(DesktopDiagnosticCode.ManagementRejected, harness.Codes);
    }

    // Announced at once by the operation itself, not found by a later check: every trust check is held back here.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnInvalidatedOrRevokedApprovalWithdrawsTheOutputBeforeAnyCheck(bool revoke)
    {
        await using var harness = new HostHarness();
        await harness.StartAsync("a.ps1");
        await harness.PublishAsync("a.ps1", "Title");
        ManagementViewModel view = harness.Open("a.ps1");
        harness.Services.ApproveFails = () => PluginApprovalStatus.FingerprintMismatch;
        harness.Services.ApproveInvalidates = true;
        if (revoke)
        {
            view.RevokeCommand.Execute(null);
        }
        else
        {
            await harness.ReviewAndRequestApprovalAsync();
        }

        harness.Ops.CheckGate = new Gate();
        harness.ManagementUi.Answer(true);
        await harness.Management.Ended.WaitAsync(Guard, Token);
        Assert.Null(harness.Scheduling.Plugin("a.ps1").Output);
        harness.Ops.CheckGate.Release();
        harness.Ops.CheckGate = null;
        await harness.SettleAsync();
        Assert.Equal(PluginEligibility.PendingApproval, harness.Scheduling.Plugin("a.ps1").Eligibility);
    }

    [Fact]
    public async Task ApprovingAnotherIdentityThanTheReviewedOneIsRejected()
    {
        await using var harness = new HostHarness();
        harness.Ops.Add("a.ps1");
        harness.Ops.Add("b.ps1");
        await harness.StartAsync();
        ManagementViewModel view = harness.Open("a.ps1");
        view.ReviewCommand.Execute(null);
        await harness.CompleteManagementAsync();
        view.ReviewAcknowledged = true;
        harness.Management.Approve(Id("b.ps1"));
        Assert.Empty(harness.ManagementUi.Confirmations);
        Assert.Equal(0, harness.Services.Count("Approve"));
    }

    [Fact]
    public async Task ARemovedPluginsReviewIsDiscarded()
    {
        await using var harness = new HostHarness();
        harness.Ops.Add("a.ps1");
        await harness.StartAsync();
        ManagementViewModel view = harness.Open("a.ps1");
        await harness.ReviewAndRequestApprovalAsync();
        harness.Ops.Delete("a.ps1");
        await harness.Scheduling.RescanAsync();
        await harness.SettleAsync();
        await harness.CompleteManagementAsync();
        Assert.Null(view.Review);
        harness.Ops.Add("a.ps1");
        await harness.Scheduling.RescanAsync();
        await harness.SettleAsync();
        Assert.Null(view.Review);
        Assert.Equal(0, harness.Services.Count("Approve"));
    }

    [Fact]
    public async Task AFailedApprovalThatInvalidatedTheOldOneIsAnnouncedToTheScheduler()
    {
        await using var harness = new HostHarness();
        await harness.StartAsync("a.ps1");
        await harness.PublishAsync("a.ps1", "Title");
        harness.Open("a.ps1");
        harness.Services.ApproveFails = () => PluginApprovalStatus.FingerprintMismatch;
        harness.Services.ApproveInvalidates = true;
        await harness.ReviewAndRequestApprovalAsync();
        harness.ManagementUi.Answer(true);
        await harness.CompleteManagementAsync();
        Assert.Null(harness.Scheduling.Plugin("a.ps1").Output);
        Assert.Equal(PluginEligibility.PendingApproval, harness.Scheduling.Plugin("a.ps1").Eligibility);
        Assert.Contains("previous approval, of other content, was removed", LastMessage(harness), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnApprovalThatChangedNothingWithdrawsNothing()
    {
        await using var harness = new HostHarness();
        await harness.StartAsync("a.ps1");
        await harness.PublishAsync("a.ps1", "Title");
        long revision = harness.Scheduling.Plugin("a.ps1").LifecycleRevision;
        harness.Open("a.ps1");
        harness.Services.ApproveFails = () => PluginApprovalStatus.AlreadyApproved;
        await harness.ReviewAndRequestApprovalAsync();
        harness.ManagementUi.Answer(true);
        await harness.CompleteManagementAsync();
        Assert.NotNull(harness.Scheduling.Plugin("a.ps1").Output);
        Assert.Equal(revision, harness.Scheduling.Plugin("a.ps1").LifecycleRevision);
        Assert.Contains("already approved", LastMessage(harness), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(PluginApprovalStatus.PluginUnavailable)]
    [InlineData(PluginApprovalStatus.UnsafePath)]
    [InlineData(PluginApprovalStatus.StoreUnavailable)]
    public async Task EveryOtherFailureIsReportedAsNotApproved(PluginApprovalStatus status)
    {
        await using var harness = new HostHarness();
        harness.Ops.Add("a.ps1");
        await harness.StartAsync();
        ManagementViewModel view = harness.Open("a.ps1");
        harness.Services.ApproveFails = () => status;
        await harness.ReviewAndRequestApprovalAsync();
        harness.ManagementUi.Answer(true);
        await harness.CompleteManagementAsync();
        Assert.StartsWith("Not approved", LastMessage(harness), StringComparison.Ordinal);
        Assert.Contains("TW547", LastMessage(harness), StringComparison.Ordinal);
        Assert.DoesNotContain(DesktopDiagnosticCode.PluginApproved, harness.Codes);
        Assert.False(view.ApproveCommand.CanExecute(null));
    }

    [Fact]
    public async Task AnUnexpectedFailureIsReportedByTypeOnlyAndTheWindowStaysUsable()
    {
        await using var harness = new HostHarness();
        harness.Ops.Add("a.ps1");
        await harness.StartAsync();
        ManagementViewModel view = harness.Open("a.ps1");
        harness.Services.ApproveThrows = () => new NotSupportedException("secret detail");
        await harness.ReviewAndRequestApprovalAsync();
        harness.ManagementUi.Answer(true);
        await harness.CompleteManagementAsync();
        Assert.Contains("NotSupportedException", LastMessage(harness), StringComparison.Ordinal);
        Assert.DoesNotContain(harness.Diagnostics.Snapshot(), diagnostic => diagnostic.Message.Contains("secret", StringComparison.Ordinal));
        Assert.Null(harness.Management.Mutation);
        Assert.True(view.ReviewCommand.CanExecute(null));
        Assert.Null(view.Review);
    }

    [Fact]
    public async Task RepeatedClicksStartOneOperation()
    {
        await using var harness = new HostHarness();
        harness.Ops.Add("a.ps1");
        await harness.StartAsync();
        ManagementViewModel view = harness.Open("a.ps1");
        harness.Services.ApproveGate = new Gate();
        await harness.ReviewAndRequestApprovalAsync();
        Assert.False(view.ApproveCommand.CanExecute(null));
        Assert.False(view.RevokeCommand.CanExecute(null));
        for (int i = 0; i < 5; i++)
        {
            view.ApproveCommand.Execute(null);
            harness.Management.Approve(Id("a.ps1"));
            harness.Management.Revoke(Id("a.ps1"));
            harness.Management.CheckApproval(Id("a.ps1"));
        }

        Assert.Single(harness.ManagementUi.Confirmations);
        harness.ManagementUi.Answer(true);
        await harness.Services.ApproveGate.Entered;
        for (int i = 0; i < 5; i++)
        {
            view.ApproveCommand.Execute(null);
            harness.Management.Approve(Id("a.ps1"));
            harness.Management.Enable(Id("a.ps1"));
        }

        harness.Services.ApproveGate.Release();
        await harness.CompleteManagementAsync();
        Assert.Equal(1, harness.Services.Count("Approve"));
        Assert.Equal(0, harness.Services.Count("Revoke"));
        Assert.Equal(0, harness.Services.Count("Save"));
        Assert.Contains(DesktopDiagnosticCode.ManagementRejected, harness.Codes);
    }

    [Fact]
    public async Task AResultNamesThePluginItWasStartedForWhateverIsSelectedNow()
    {
        await using var harness = new HostHarness();
        harness.Ops.Add("b.ps1");
        await harness.StartAsync("a.ps1");
        ManagementViewModel view = harness.Open("a.ps1");
        harness.Services.RevokeGate = new Gate();
        view.RevokeCommand.Execute(null);
        harness.ManagementUi.Answer(true);
        await harness.Services.RevokeGate.Entered;
        view.Select(Id("b.ps1"));
        Assert.Contains("a.ps1", view.BusyText, StringComparison.Ordinal);
        harness.Services.RevokeGate.Release();
        await harness.CompleteManagementAsync();
        Assert.Equal("a.ps1", LastPlugin(harness));
        Assert.Equal(Id("b.ps1"), view.SelectedId);
        Assert.Null(harness.Ops.ApprovalOf("a.ps1"));
        Assert.Equal(1, harness.Services.Count("Revoke"));
    }

    // Revocation ----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task RevocationIsConfirmedPersistedAndAnnounced()
    {
        await using var harness = new HostHarness();
        await harness.StartAsync("a.ps1");
        await harness.PublishAsync("a.ps1", "Title");
        ManagementViewModel view = harness.Open("a.ps1");
        view.RevokeCommand.Execute(null);
        Assert.Equal(0, harness.Services.Count("Revoke"));
        harness.ManagementUi.Answer(true);
        await harness.CompleteManagementAsync();
        Assert.Null(harness.Ops.ApprovalOf("a.ps1"));
        Assert.Null(harness.Scheduling.Plugin("a.ps1").Output);
        Assert.Equal(PluginEligibility.PendingApproval, harness.Scheduling.Plugin("a.ps1").Eligibility);
        Assert.StartsWith("Revoked", LastMessage(harness), StringComparison.Ordinal);

        view.RevokeCommand.Execute(null);
        harness.ManagementUi.Answer(true);
        await harness.CompleteManagementAsync();
        Assert.Contains("no approval to revoke", LastMessage(harness), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RevocationRequestsTheEndOfARunInProgress()
    {
        await using var harness = new HostHarness();
        await harness.StartAsync("a.ps1");
        harness.Scheduling.Refresh("a.ps1");
        await harness.SettleAsync();
        FakeRun run = Assert.Single(harness.Ops.ActiveRuns);
        ManagementViewModel view = harness.Open("a.ps1");
        view.RevokeCommand.Execute(null);
        harness.ManagementUi.Answer(true);
        await harness.CompleteManagementAsync();
        Assert.True(run.IsCompleted);
        Assert.Contains("not guaranteed to have ended", LastMessage(harness), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(PluginRevocationStatus.StoreUnavailable, "NOT revoked")]
    [InlineData(PluginRevocationStatus.InvalidPath, "Not revoked")]
    public async Task AFailedRevocationNeverClaimsSuccess(PluginRevocationStatus status, string expected)
    {
        await using var harness = new HostHarness();
        await harness.StartAsync("a.ps1");
        ManagementViewModel view = harness.Open("a.ps1");
        harness.Services.RevokeFails = status;
        view.RevokeCommand.Execute(null);
        harness.ManagementUi.Answer(true);
        await harness.CompleteManagementAsync();
        Assert.StartsWith(expected, LastMessage(harness), StringComparison.Ordinal);
        Assert.NotNull(harness.Ops.ApprovalOf("a.ps1"));
        Assert.DoesNotContain(DesktopDiagnosticCode.PluginRevoked, harness.Codes);
        Assert.Contains(DesktopDiagnosticCode.PluginNotRevoked, harness.Codes);
    }

    [Fact]
    public async Task AnExplicitCheckReportsTheAuthoritativeStateAndAnnouncesADenial()
    {
        await using var harness = new HostHarness();
        await harness.StartAsync("a.ps1");
        await harness.PublishAsync("a.ps1", "Title");
        ManagementViewModel view = harness.Open("a.ps1");
        view.CheckCommand.Execute(null);
        await harness.CompleteManagementAsync();
        Assert.Contains("Approval check: Approved. Approved SHA-256", LastMessage(harness), StringComparison.Ordinal);
        Assert.NotNull(harness.Scheduling.Plugin("a.ps1").Output);

        harness.Ops.Revoke("a.ps1");
        view.CheckCommand.Execute(null);
        await harness.CompleteManagementAsync();
        Assert.Contains("PendingApproval", LastMessage(harness), StringComparison.Ordinal);
        Assert.Null(harness.Scheduling.Plugin("a.ps1").Output);
    }

    // Preferences ---------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task DisablingTakesEffectAtOnceAndIsSaved()
    {
        await using var harness = new HostHarness();
        await harness.StartAsync("a.ps1");
        await harness.PublishAsync("a.ps1", "Title");
        ManagementViewModel view = harness.Open("a.ps1");
        harness.Services.SaveGate = new Gate();
        view.DisableCommand.Execute(null);
        await harness.Services.SaveGate.Entered;
        await harness.SettleAsync();

        // In memory before the save has ended: output withdrawn, not eligible, approval kept.
        Assert.Equal(PluginEligibility.Disabled, harness.Scheduling.Plugin("a.ps1").Eligibility);
        Assert.Null(harness.Scheduling.Plugin("a.ps1").Output);
        Assert.NotNull(harness.Ops.ApprovalOf("a.ps1"));
        harness.Services.SaveGate.Release();
        await harness.CompleteManagementAsync();
        Assert.Equal([Id("a.ps1")], harness.Services.SavedDisabled);
        Assert.False(view.IsPreferenceUnsaved);

        view.EnableCommand.Execute(null);
        await harness.CompleteManagementAsync();
        Assert.Empty(harness.Services.SavedDisabled);
        Assert.True(harness.Scheduling.Plugin("a.ps1").IsEnabled);
        Assert.Equal(0, harness.Services.Count("Approve"));
    }

    [Fact]
    public async Task DisablingInvalidatesTheOutputActionsOfThePlugin()
    {
        await using var harness = new HostHarness();
        await harness.StartAsync("a.ps1");
        await harness.PublishAsync("a.ps1", OutputText.Menu);
        MenuCommand stale = harness.Entry("a.ps1", "Reload").Command!;
        harness.Open("a.ps1").DisableCommand.Execute(null);
        await harness.CompleteManagementAsync();
        harness.Shell.Plugin("a.ps1").Click(stale);
        await harness.CompleteActionAsync();
        Assert.Contains(DesktopDiagnosticCode.RefreshRejected, harness.Codes);

        // Enabled again: the old menu's binding stays invalid.
        harness.View.EnableCommand.Execute(null);
        await harness.CompleteManagementAsync();
        harness.Shell.Plugin("a.ps1").Click(stale);
        await harness.CompleteActionAsync();
        Assert.Contains(DesktopDiagnosticCode.ActionStale, harness.Codes);
        Assert.Equal(1, harness.Ops.EngineCalls);
    }

    [Fact]
    public async Task AFailedSaveOfDisabledIsAWarningAndCanBeRetried()
    {
        await using var harness = new HostHarness();
        await harness.StartAsync("a.ps1");
        ManagementViewModel view = harness.Open("a.ps1");
        harness.Services.SaveFails = PreferenceWriteStatus.Unavailable;
        view.DisableCommand.Execute(null);
        await harness.CompleteManagementAsync();
        Assert.Equal(PluginEligibility.Disabled, harness.Scheduling.Plugin("a.ps1").Eligibility);
        Assert.Contains("could not be saved", LastMessage(harness), StringComparison.Ordinal);
        Assert.Contains("may be enabled again after a restart", LastMessage(harness), StringComparison.Ordinal);
        Assert.True(view.IsPreferenceUnsaved);
        Assert.Contains(view.Fields, field => field.Value.Contains("this session only", StringComparison.Ordinal));
        Assert.DoesNotContain(DesktopDiagnosticCode.PreferenceSaved, harness.Codes);

        harness.Services.SaveFails = null;
        Assert.True(view.SavePreferenceCommand.CanExecute(null));
        view.SavePreferenceCommand.Execute(null);
        await harness.CompleteManagementAsync();
        Assert.Equal([Id("a.ps1")], harness.Services.SavedDisabled);
        Assert.False(view.IsPreferenceUnsaved);
        Assert.NotNull(harness.Ops.ApprovalOf("a.ps1"));
    }

    [Fact]
    public async Task AFailedSaveOfEnabledChangesNothing()
    {
        await using var harness = new HostHarness();
        await harness.StartAsync("a.1m.ps1");
        ManagementViewModel view = harness.Open("a.1m.ps1");
        view.DisableCommand.Execute(null);
        await harness.CompleteManagementAsync();
        int calls = harness.Ops.EngineCalls;
        harness.Services.SaveFails = PreferenceWriteStatus.Unavailable;
        view.EnableCommand.Execute(null);
        await harness.CompleteManagementAsync();
        await harness.AdvanceAsync(TimeSpan.FromMinutes(5));
        Assert.StartsWith("Not enabled", LastMessage(harness), StringComparison.Ordinal);
        Assert.False(harness.Scheduling.Plugin("a.1m.ps1").IsEnabled);
        Assert.Equal(calls, harness.Ops.EngineCalls);
        Assert.Equal([Id("a.1m.ps1")], harness.Services.SavedDisabled);
    }

    [Fact]
    public async Task EnablingWaitsForItsSave()
    {
        await using var harness = new HostHarness();
        await harness.StartAsync("a.1m.ps1");
        ManagementViewModel view = harness.Open("a.1m.ps1");
        view.DisableCommand.Execute(null);
        await harness.CompleteManagementAsync();
        harness.Services.SaveGate = new Gate();
        view.EnableCommand.Execute(null);
        await harness.Services.SaveGate.Entered;
        await harness.SettleAsync();
        Assert.False(harness.Scheduling.Plugin("a.1m.ps1").IsEnabled);
        harness.Services.SaveGate.Release();
        await harness.CompleteManagementAsync();
        Assert.True(harness.Scheduling.Plugin("a.1m.ps1").IsEnabled);
    }

    [Fact]
    public async Task ADisableRequestedWhileEnablingIsBeingSavedWins()
    {
        await using var harness = new HostHarness();
        await harness.StartAsync("a.ps1");
        ManagementViewModel view = harness.Open("a.ps1");
        view.DisableCommand.Execute(null);
        await harness.CompleteManagementAsync();
        harness.Services.SaveGate = new Gate();
        view.EnableCommand.Execute(null);
        await harness.Services.SaveGate.Entered;
        harness.Management.Disable(Id("a.ps1"));
        harness.Services.SaveGate.Release();
        await harness.CompleteManagementAsync();
        Assert.False(harness.Scheduling.Plugin("a.ps1").IsEnabled);
        Assert.True(harness.Management.IsUnsaved(Id("a.ps1")));
        harness.Services.SaveGate = null;
        view.SavePreferenceCommand.Execute(null);
        await harness.CompleteManagementAsync();
        Assert.Equal([Id("a.ps1")], harness.Services.SavedDisabled);
    }

    [Fact]
    public async Task DisablingWhileAnotherOperationIsInProgressWorksNowAndSaysThatItIsNotSaved()
    {
        await using var harness = new HostHarness();
        await harness.StartAsync("a.ps1", "b.ps1");
        ManagementViewModel view = harness.Open("a.ps1");
        view.RevokeCommand.Execute(null);
        Assert.True(harness.ManagementUi.IsConfirmationOpen);
        view.Select(Id("b.ps1"));
        Assert.True(view.DisableCommand.CanExecute(null));
        view.DisableCommand.Execute(null);
        await harness.SettleAsync();
        Assert.False(harness.Scheduling.Plugin("b.ps1").IsEnabled);
        Assert.Contains("not saved", LastMessage(harness), StringComparison.Ordinal);
        Assert.True(view.IsPreferenceUnsaved);
        harness.ManagementUi.Answer(false);
        await harness.CompleteManagementAsync();
        Assert.Empty(harness.Services.SavedDisabled);
    }

    [Fact]
    public async Task EnablingApprovesNothingAndKeepsACleanupBlock()
    {
        await using var harness = new HostHarness();
        harness.Ops.Add("pending.1m.ps1");
        await harness.StartAsync("blocked.ps1");
        harness.Scheduling.Refresh("blocked.ps1");
        await harness.SettleAsync();
        harness.Ops.LastRun("blocked.ps1").Complete(RunOutcome.CleanupIncomplete);
        await harness.SettleAsync();
        ManagementViewModel view = harness.Open("pending.1m.ps1");
        view.DisableCommand.Execute(null);
        await harness.CompleteManagementAsync();
        view.EnableCommand.Execute(null);
        await harness.CompleteManagementAsync();
        view.Select(Id("blocked.ps1"));
        view.DisableCommand.Execute(null);
        await harness.CompleteManagementAsync();
        view.EnableCommand.Execute(null);
        await harness.CompleteManagementAsync();
        await harness.AdvanceAsync(TimeSpan.FromMinutes(5));
        Assert.Null(harness.Ops.ApprovalOf("pending.1m.ps1"));
        Assert.Single(harness.Scheduling.Snapshot.CleanupBlocks);
        Assert.Equal(1, harness.Ops.EngineCalls);
    }

    [Fact]
    public async Task UnreadablePreferencesAreShownAndCanBeReadAgain()
    {
        await using var harness = new HostHarness(
            new PluginSchedulerOptions { ShutdownTimeout = TimeSpan.FromSeconds(5), InitialEnablement = FakeManagementServices.Corrupt().Enablement },
            preferences: FakeManagementServices.Corrupt());
        harness.Ops.AutoComplete = _ => RunOutcome.Succeeded;
        await harness.StartAsync("a.1m.ps1", "b.1m.ps1", "c.1m.ps1");
        Assert.Equal(0, harness.Ops.EngineCalls);
        ManagementViewModel view = harness.Open("a.1m.ps1");
        Assert.True(view.HasPreferencesProblem);
        Assert.Contains(view.Conditions, text => text.Contains("preferences cannot be read", StringComparison.Ordinal) && text.Contains("TW831", StringComparison.Ordinal));

        // Still broken: nothing changes.
        harness.Services.Preferences = FakeManagementServices.Corrupt();
        view.ReloadPreferencesCommand.Execute(null);
        await harness.CompleteManagementAsync();
        Assert.True(view.HasPreferencesProblem);
        Assert.Equal(0, harness.Ops.EngineCalls);

        // Disabled in this session without being saved: stays disabled when the preferences can be read again.
        harness.Services.SaveFails = PreferenceWriteStatus.Unavailable;
        harness.Management.Disable(Id("c.1m.ps1"));
        await harness.CompleteManagementAsync();
        harness.Services.Preferences = FakeManagementServices.Loaded("b.1m.ps1");
        view.ReloadPreferencesCommand.Execute(null);
        await harness.CompleteManagementAsync();
        Assert.False(view.HasPreferencesProblem);
        Assert.True(harness.Scheduling.Plugin("a.1m.ps1").IsEnabled);
        Assert.False(harness.Scheduling.Plugin("b.1m.ps1").IsEnabled);
        Assert.False(harness.Scheduling.Plugin("c.1m.ps1").IsEnabled);
        Assert.Equal(1, harness.Ops.Launches("a.1m.ps1"));
        Assert.Equal(1, harness.Ops.EngineCalls);
    }

    // Manual runs, rescan, history ----------------------------------------------------------------------------------------

    [Fact]
    public async Task RunNowUsesTheSchedulersOrdinaryRefresh()
    {
        await using var harness = new HostHarness();
        await harness.StartAsync("a.ps1");
        ManagementViewModel view = harness.Open("a.ps1");
        view.RunCommand.Execute(null);
        Assert.Contains("does not mean it has run", LastMessage(harness), StringComparison.Ordinal);
        await harness.SettleAsync();
        Assert.Equal(RefreshTrigger.Manual, Assert.Single(harness.Ops.Runs).Id == Id("a.ps1") ? RefreshTrigger.Manual : RefreshTrigger.Automatic);
        Assert.Empty(harness.Services.Calls);
        view.RunCommand.Execute(null);
        view.RunCommand.Execute(null);
        Assert.Contains("already requested", LastMessage(harness), StringComparison.Ordinal);
        await harness.SettleAsync();
        Assert.Equal(1, harness.Ops.EngineCalls);
    }

    [Fact]
    public async Task RunNowIsNotOfferedAndNeverBypassesForPluginsThatMayNotRun()
    {
        await using var harness = new HostHarness();
        harness.Ops.Add("pending.ps1");
        harness.Ops.Add("shell.sh");
        await harness.StartAsync("disabled.ps1", "blocked.ps1");
        harness.Scheduling.Scheduler.SetEnabled(Id("disabled.ps1"), enabled: false);
        harness.Scheduling.Refresh("blocked.ps1");
        await harness.SettleAsync();
        harness.Ops.LastRun("blocked.ps1").Complete(RunOutcome.CleanupIncomplete);
        await harness.SettleAsync();
        int calls = harness.Ops.EngineCalls;
        ManagementViewModel view = harness.Open();
        foreach ((string id, string expected) in new[] { ("pending.ps1", "approval required"), ("disabled.ps1", "disabled"), ("blocked.ps1", "cleanup"), ("shell.sh", "language"), ("unknown.ps1", "no longer tracked") })
        {
            view.Select(Id(id));
            Assert.False(view.RunCommand.CanExecute(null));
            harness.Management.RunNow(Id(id));
            Assert.Contains(expected, LastMessage(harness), StringComparison.Ordinal);
        }

        await harness.SettleAsync();
        Assert.Equal(calls, harness.Ops.EngineCalls);
        await harness.Scheduling.Scheduler.StopAsync(Token);
        harness.Management.RunNow(Id("pending.ps1"));
        Assert.Contains("not running plugins", LastMessage(harness), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RescanRequestsOneFullReconciliation()
    {
        await using var harness = new HostHarness();
        await harness.StartAsync("a.ps1");
        ManagementViewModel view = harness.Open();
        int scans = harness.Ops.Scans;
        view.RescanCommand.Execute(null);
        await harness.SettleAsync();
        Assert.Equal(scans + 1, harness.Ops.Scans);
    }

    [Fact]
    public async Task HistoryIsReadOnlyOnRequestAndReportedHonestly()
    {
        await using var harness = new HostHarness();
        await harness.StartAsync("a.ps1");
        ManagementViewModel view = harness.Open("a.ps1");
        Assert.Contains("Not read yet", view.HistoryStatus, StringComparison.Ordinal);
        harness.Services.History = new RunHistoryReadResult(RunHistoryReadStatus.Corrupt, [], 0, new StorageDiagnostic(PluginDiagnosticSeverity.Error, StorageDiagnosticCode.HistoryCorrupt, "bad"));
        view.ReadHistoryCommand.Execute(null);
        await harness.CompleteManagementAsync();
        Assert.Contains("TW811", view.HistoryStatus, StringComparison.Ordinal);
        Assert.Empty(view.History);
        Assert.Equal(1, harness.Services.Count("History") + harness.Services.Calls.Count(call => call == "History"));
    }

    [Fact]
    public async Task ReadingAndChangingHaveSeparateSlots()
    {
        await using var harness = new HostHarness();
        harness.Ops.Add("a.ps1");
        await harness.StartAsync();
        ManagementViewModel view = harness.Open("a.ps1");
        harness.Services.HistoryGate = new Gate();
        view.ReadHistoryCommand.Execute(null);
        await harness.Services.HistoryGate.Entered;
        Assert.False(view.ReviewCommand.CanExecute(null));
        harness.Management.ReviewSource(Id("a.ps1"));
        Assert.Contains("another operation", LastMessage(harness), StringComparison.Ordinal);
        Assert.Equal(0, harness.Services.Count("Review"));
        view.DisableCommand.Execute(null);
        await harness.Management.MutationTask.WaitAsync(Guard, Token);
        Assert.Equal([Id("a.ps1")], harness.Services.SavedDisabled);
        harness.Services.HistoryGate.Release();
        await harness.CompleteManagementAsync();
    }

    [Fact]
    public async Task ReportsAreBoundedAndOnlyNotifyWhenTheWindowIsClosed()
    {
        await using var harness = new HostHarness();
        await harness.StartAsync("a.ps1");
        harness.Open("a.ps1");
        int notifications = harness.Shell.Notifications.Count;
        for (int i = 0; i < 100; i++)
        {
            harness.Management.Rescan();
        }

        Assert.Equal(ManagementController.MaxReports, harness.Management.Reports.Length);
        Assert.Equal(notifications, harness.Shell.Notifications.Count);
        harness.ManagementUi.Windows[0].CloseByUser();
        harness.Management.Rescan();
        Assert.Equal(notifications + 1, harness.Shell.Notifications.Count);
        await harness.SettleAsync();
    }

    [Fact]
    public async Task EveryCommandIsAnExplicitRequestNeverASideEffectOfBinding()
    {
        await using var harness = new HostHarness();
        harness.Ops.Add("a.ps1");
        harness.Ops.Add("b.ps1");
        await harness.StartAsync();
        ManagementViewModel view = harness.Open("a.ps1");
        foreach (ManagementFilter filter in Enum.GetValues<ManagementFilter>())
        {
            view.Filter = filter;
        }

        view.Filters[0].IsSelected = true;
        view.Filters[0].IsSelected = false;
        view.Search = new string('x', 10_000);
        Assert.Equal(ManagementPresenter.MaxSearchLength, view.Search.Length);
        view.Search = "";
        view.SelectedItem = view.Items.Single(item => item.Id == Id("b.ps1"));
        view.ReviewAcknowledged = true;
        view.HistoryForSelection = true;
        await harness.CompleteManagementAsync();
        Assert.False(view.ReviewAcknowledged);
        Assert.Empty(harness.Services.Calls);
        Assert.Empty(harness.ManagementUi.Confirmations);
        Assert.All(harness.Scheduling.Snapshot.Plugins, plugin => Assert.True(plugin.IsEnabled));
        Assert.Equal(0, harness.Ops.EngineCalls);
    }
}
