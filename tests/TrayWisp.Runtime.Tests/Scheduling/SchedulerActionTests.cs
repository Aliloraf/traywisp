using System.Collections.Immutable;
using TrayWisp.Core.Execution;
using TrayWisp.Core.Output;
using TrayWisp.Core.Plugins;
using TrayWisp.Core.Scheduling;
using TrayWisp.Core.Trust;
using TrayWisp.Runtime.Scheduling;
using Xunit;

namespace TrayWisp.Runtime.Tests.Scheduling;

// Output-driven actions through the scheduler: provenance of bindings, atomic refresh requests bound to the approval of
// their output, URL authorization with an authoritative check of that approval, and command actions reserved like runs.
// The fake engine records every command it "launches", so the absence of a launch is observed, not inferred.
public sealed class SchedulerActionTests
{
    internal const string Executable = @"C:\Tools\tool.exe";

    internal const string Output =
        "Title | refresh=true\n"
        + "---\n"
        + "Open | href=https://example.com/a%20b?q=%0A\n"
        + "Run | shell=\"" + Executable + "\" param1=\"\" param2=\"a b\" refresh=true\n"
        + "Quiet | shell=\"" + Executable + "\" terminal=false\n"
        + "Term | shell=\"" + Executable + "\" terminal=true\n"
        + "Bare | shell=tool.exe\n"
        + "Batch | shell=\"C:\\Tools\\tool.bat\"\n"
        + "Reload | refresh=true\n"
        + "Sub\n"
        + "--Nested | refresh=true\n";

    private static PluginId Id(string value) => PluginId.Create(value);

    // Starts the scheduler with approved manual plugins and publishes Output for the first one.
    internal static async Task<SchedulerHarness> PublishedAsync(PluginSchedulerOptions? options = null, string output = Output, SchedulerTestHooks? hooks = null, params string[] others)
    {
        var harness = new SchedulerHarness(options, hooks);
        await harness.StartAsync(["a.ps1", .. others]);
        await PublishAsync(harness, "a.ps1", output);
        return harness;
    }

    internal static async Task PublishAsync(SchedulerHarness harness, string id, string output = Output)
    {
        Assert.Equal(RefreshRequestStatus.Accepted, harness.Refresh(id));
        await harness.AdvanceAsync(PluginSchedulingPolicy.MinimumRelaunchDelay);
        harness.Ops.ActiveRuns.Single(run => run.Id == Id(id)).Succeed(output);
        await harness.SettleAsync();
        Assert.NotNull(harness.Plugin(id).Output);
    }

    internal static MenuItem Item(ScheduledPlugin plugin, string text)
    {
        PluginOutput output = plugin.Output!.Output;
        foreach (OutputTitle title in output.Titles)
        {
            if (title.Item.Text.Trim() == text)
            {
                return title.Item;
            }
        }

        var pending = new Stack<ImmutableArray<MenuNode>>([output.Items]);
        while (pending.Count > 0)
        {
            foreach (MenuItem item in pending.Pop().OfType<MenuItem>())
            {
                if (item.Text.Trim() == text)
                {
                    return item;
                }

                pending.Push(item.Children);
            }
        }

        throw new Xunit.Sdk.XunitException($"No item {text}.");
    }

    internal static OutputActionBinding Bind(SchedulerHarness harness, string text, string id = "a.ps1")
    {
        ScheduledPlugin plugin = harness.Plugin(id);
        return OutputActionBinding.Create(plugin, Item(plugin, text)) ?? throw new Xunit.Sdk.XunitException("Not bindable.");
    }

    // Binding provenance -------------------------------------------------------------------------------------------------

    [Fact]
    public async Task ABindingIdentifiesTheProducingPluginOutputAndItem()
    {
        await using SchedulerHarness harness = await PublishedAsync();
        ScheduledPlugin plugin = harness.Plugin("a.ps1");
        OutputActionBinding binding = Bind(harness, "Open");

        Assert.Equal(Id("a.ps1"), binding.PluginId);
        Assert.Equal(plugin.Output!.Approval, binding.Approval);
        Assert.Equal(plugin.Output.RunId, binding.RunId);
        Assert.Equal(plugin.LifecycleRevision, binding.LifecycleRevision);
        Assert.Same(Item(plugin, "Open"), binding.Item);
        Assert.IsType<UrlAction>(binding.Action);
        Assert.Equal(OutputActionBindingStatus.Current, harness.Scheduler.CheckActionBinding(binding));

        // A header title and a nested item are part of the output; an item without an action is not bindable.
        Assert.IsType<RefreshAction>(Bind(harness, "Title").Action);
        Assert.IsType<RefreshAction>(Bind(harness, "Nested").Action);
        Assert.Null(OutputActionBinding.Create(plugin, Item(plugin, "Sub")));
    }

    [Fact]
    public async Task AnItemOfAnotherOutputCannotBeBound()
    {
        await using SchedulerHarness harness = await PublishedAsync(others: "b.ps1");
        await PublishAsync(harness, "b.ps1");
        MenuItem foreign = Item(harness.Plugin("b.ps1"), "Open");

        Assert.Null(OutputActionBinding.Create(harness.Plugin("a.ps1"), foreign));

        // An item parsed separately, even with identical text, is not an object of the published output.
        MenuItem parsed = PluginOutputParser.Parse(Output).Output.Titles[0].Item;
        Assert.Null(OutputActionBinding.Create(harness.Plugin("a.ps1"), parsed));
    }

    [Fact]
    public async Task APluginWithoutPublishedOutputExposesNoBinding()
    {
        await using var harness = new SchedulerHarness();
        harness.Ops.Add("pending.ps1");
        await harness.StartAsync("a.ps1");
        await PublishAsync(harness, "a.ps1");
        MenuItem item = Item(harness.Plugin("a.ps1"), "Open");

        Assert.Null(harness.Plugin("pending.ps1").Output);
        Assert.Null(OutputActionBinding.Create(harness.Plugin("pending.ps1"), item));
    }

    [Fact]
    public async Task ANewRunReplacingTheOutputMakesOldBindingsStale()
    {
        await using SchedulerHarness harness = await PublishedAsync();
        OutputActionBinding old = Bind(harness, "Open");

        // The same output text, published again by a new run, is another publication.
        await PublishAsync(harness, "a.ps1");
        Assert.Equal(OutputActionBindingStatus.Stale, harness.Scheduler.CheckActionBinding(old));
        Assert.Equal(OutputActionBindingStatus.Current, harness.Scheduler.CheckActionBinding(Bind(harness, "Open")));
    }

    [Fact]
    public async Task UnrelatedPluginUpdatesDoNotInvalidateABinding()
    {
        await using SchedulerHarness harness = await PublishedAsync(others: "b.ps1");
        OutputActionBinding binding = Bind(harness, "Open");
        long revision = harness.Snapshot.Revision;

        await PublishAsync(harness, "b.ps1");
        harness.Ops.Revoke("b.ps1");
        harness.Scheduler.NotifyTrustChanged(Id("b.ps1"));
        await harness.SettleAsync();
        Assert.True(harness.Snapshot.Revision > revision);

        Assert.Equal(OutputActionBindingStatus.Current, harness.Scheduler.CheckActionBinding(binding));
        var handoff = new RecordingHandoff();
        Assert.Equal(UrlActionStatus.HandedOff, (await harness.Scheduler.HandOffUrlActionAsync(binding, handoff.Invoke, SchedulerHarness.Token)).Status);
        Assert.Single(handoff.Urls);
    }

    [Fact]
    public async Task LifecycleChangesMakeABindingUnusable()
    {
        await using SchedulerHarness harness = await PublishedAsync();
        OutputActionBinding binding = Bind(harness, "Open");

        harness.Scheduler.SetEnabled(Id("a.ps1"), enabled: false);
        Assert.Equal(OutputActionBindingStatus.NotEligible, harness.Scheduler.CheckActionBinding(binding));

        // Enabled again, the old output is gone with the old lifecycle revision.
        harness.Scheduler.SetEnabled(Id("a.ps1"), enabled: true);
        await harness.SettleAsync();
        Assert.Equal(OutputActionBindingStatus.Stale, harness.Scheduler.CheckActionBinding(binding));
    }

    [Fact]
    public async Task RevocationAndReapprovalMakeABindingStaleEvenAfterNewOutput()
    {
        await using SchedulerHarness harness = await PublishedAsync();
        OutputActionBinding binding = Bind(harness, "Open");

        harness.Ops.Revoke("a.ps1");
        harness.Scheduler.NotifyTrustChanged(Id("a.ps1"));
        await harness.SettleAsync();
        Assert.Equal(OutputActionBindingStatus.NotEligible, harness.Scheduler.CheckActionBinding(binding));

        PluginApprovalIdentity second = harness.Ops.Approve("a.ps1");
        harness.Scheduler.NotifyTrustChanged(Id("a.ps1"));
        await harness.SettleAsync();
        await PublishAsync(harness, "a.ps1");
        Assert.Equal(second, harness.Plugin("a.ps1").Output!.Approval);
        Assert.Equal(OutputActionBindingStatus.Stale, harness.Scheduler.CheckActionBinding(binding));
    }

    [Fact]
    public async Task RemovalUncertaintyAndContentChangesMakeABindingUnusable()
    {
        await using SchedulerHarness harness = await PublishedAsync(others: "b.ps1");
        await PublishAsync(harness, "b.ps1");
        OutputActionBinding removed = Bind(harness, "Open");
        OutputActionBinding uncertain = Bind(harness, "Open", "b.ps1");

        harness.Ops.Delete("a.ps1");
        await harness.RescanAsync();
        Assert.Equal(OutputActionBindingStatus.UnknownPlugin, harness.Scheduler.CheckActionBinding(removed));

        // Incomplete scan: b.ps1 is uncertain, its output withheld.
        harness.Ops.ScanComplete = false;
        harness.Ops.Delete("b.ps1");
        harness.Ops.CheckGate = new Gate();
        Assert.True(harness.Scheduler.RequestRescan());
        await harness.Ops.CheckGate.Entered;
        Assert.Equal(OutputActionBindingStatus.NotEligible, harness.Scheduler.CheckActionBinding(uncertain));
        harness.Ops.CheckGate.Release();
        await harness.SettleAsync();
        Assert.NotEqual(OutputActionBindingStatus.Current, harness.Scheduler.CheckActionBinding(uncertain));
    }

    [Fact]
    public async Task ASuspensionMakesBindingsStaleEvenWhenTheSameOutputIsPublishedAgain()
    {
        await using SchedulerHarness harness = await PublishedAsync();
        PublishedPluginOutput published = harness.Plugin("a.ps1").Output!;
        OutputActionBinding binding = Bind(harness, "Open");
        OutputActionBinding reload = Bind(harness, "Reload");

        // The root becomes unavailable (runs cancelled, output withheld, a new lifecycle revision), then returns; the
        // fresh trust check confirms the same approval, so the very same output object is published again.
        harness.Ops.RootProblem = new SchedulerDiagnostic(PluginDiagnosticSeverity.Warning, SchedulerDiagnosticCode.RootUnavailable, "gone");
        await harness.RescanAsync();
        harness.Ops.RootProblem = null;
        await harness.RescanAsync();
        ScheduledPlugin restored = harness.Plugin("a.ps1");
        Assert.Same(published, restored.Output);
        Assert.NotEqual(binding.LifecycleRevision, restored.LifecycleRevision);

        // The binding belongs to the earlier lifecycle: refused everywhere, while a new binding is current.
        Assert.Equal(OutputActionBindingStatus.Stale, harness.Scheduler.CheckActionBinding(binding));
        var handoff = new RecordingHandoff();
        Assert.Equal(UrlActionStatus.Rejected, (await harness.Scheduler.HandOffUrlActionAsync(binding, handoff.Invoke, SchedulerHarness.Token)).Status);
        Assert.Empty(handoff.Urls);
        Assert.Equal(RefreshRequestStatus.Stale, await harness.Scheduler.RequestActionRefreshAsync(reload, SchedulerHarness.Token));
        Assert.Equal(OutputActionBindingStatus.Current, harness.Scheduler.CheckActionBinding(Bind(harness, "Open")));
    }

    [Fact]
    public async Task StoppedAndFaultedSchedulersRejectEveryBinding()
    {
        SchedulerHarness harness = await PublishedAsync();
        OutputActionBinding binding = Bind(harness, "Reload");
        OutputActionBinding command = Bind(harness, "Run");
        await harness.Scheduler.StopAsync(SchedulerHarness.Token);
        Assert.Equal(OutputActionBindingStatus.NotRunning, harness.Scheduler.CheckActionBinding(binding));
        Assert.Equal(RefreshRequestStatus.NotRunning, await harness.Scheduler.RequestActionRefreshAsync(binding, SchedulerHarness.Token));
        Assert.Equal(CommandActionStatus.Rejected, (await harness.Scheduler.RunCommandActionAsync(command, cancellationToken: SchedulerHarness.Token)).Status);
        await harness.DisposeAsync();
        Assert.Equal(0, harness.Ops.CommandEngineCalls);

        await using SchedulerHarness faulted = await PublishedAsync(new PluginSchedulerOptions { ShutdownTimeout = TimeSpan.FromSeconds(5) });
        OutputActionBinding run = Bind(faulted, "Run");
        OutputActionBinding open = Bind(faulted, "Open");
        faulted.Ops.RunThrows = _ => new InvalidOperationException("engine bug");
        faulted.Refresh("a.ps1");
        await faulted.AdvanceAsync(PluginSchedulingPolicy.MinimumRelaunchDelay);
        Assert.True(faulted.Snapshot.ExecutionHalted);
        CommandActionResult result = await faulted.Scheduler.RunCommandActionAsync(run, cancellationToken: SchedulerHarness.Token);
        Assert.Equal((CommandActionStatus.Rejected, OutputActionBindingStatus.ExecutionHalted), (result.Status, result.BindingStatus));
        var handoff = new RecordingHandoff();
        Assert.Equal(UrlActionStatus.Rejected, (await faulted.Scheduler.HandOffUrlActionAsync(open, handoff.Invoke, SchedulerHarness.Token)).Status);
        Assert.Empty(handoff.Urls);
        Assert.Equal(0, faulted.Ops.CommandEngineCalls);
    }

    // Refresh actions --------------------------------------------------------------------------------------------------

    [Fact]
    public async Task ARefreshActionRefreshesOnlyTheProducingPluginUnderItsApproval()
    {
        await using SchedulerHarness harness = await PublishedAsync(others: "b.ps1");
        PluginApprovalIdentity approval = harness.Plugin("a.ps1").Output!.Approval;
        int others = harness.Ops.Launches("b.ps1");

        Assert.Equal(RefreshRequestStatus.Accepted, await harness.Scheduler.RequestActionRefreshAsync(Bind(harness, "Reload"), SchedulerHarness.Token));
        await harness.AdvanceAsync(PluginSchedulingPolicy.MinimumRelaunchDelay);
        Assert.Equal(2, harness.Ops.Launches("a.ps1"));
        Assert.Equal(approval, harness.Ops.LastRun("a.ps1").Approval);
        Assert.Equal(others, harness.Ops.Launches("b.ps1"));
    }

    [Fact]
    public async Task RepeatedRefreshActionsAreCoalescedAndStaleOnesRejected()
    {
        await using SchedulerHarness harness = await PublishedAsync();
        OutputActionBinding binding = Bind(harness, "Reload");

        Assert.Equal(RefreshRequestStatus.Accepted, await harness.Scheduler.RequestActionRefreshAsync(binding, SchedulerHarness.Token));
        Assert.Equal(RefreshRequestStatus.Coalesced, await harness.Scheduler.RequestActionRefreshAsync(binding, SchedulerHarness.Token));
        Assert.Equal(RefreshRequestStatus.Coalesced, await harness.Scheduler.RequestActionRefreshAsync(Bind(harness, "Nested"), SchedulerHarness.Token));
        await harness.AdvanceAsync(PluginSchedulingPolicy.MinimumRelaunchDelay);
        Assert.Equal(2, harness.Ops.Launches("a.ps1"));

        harness.Ops.LastRun("a.ps1").Succeed(Output);
        await harness.SettleAsync();
        Assert.Equal(RefreshRequestStatus.Stale, await harness.Scheduler.RequestActionRefreshAsync(binding, SchedulerHarness.Token));
        await harness.AdvanceAsync(TimeSpan.FromMinutes(1));
        Assert.Equal(2, harness.Ops.Launches("a.ps1"));
    }

    [Fact]
    public async Task AnActionWithoutARefreshRequestCannotRequestOne()
    {
        await using SchedulerHarness harness = await PublishedAsync();
        await Assert.ThrowsAsync<ArgumentException>(() => harness.Scheduler.RequestActionRefreshAsync(Bind(harness, "Quiet"), SchedulerHarness.Token));
    }

    [Fact]
    public async Task AQueuedActionRefreshDoesNotSurviveAReapproval()
    {
        // One slot, held by b's run: a's action refresh waits in the queue.
        await using SchedulerHarness harness = await PublishedAsync(new PluginSchedulerOptions { MaxConcurrency = 1, ShutdownTimeout = TimeSpan.FromSeconds(5) }, others: "b.ps1");
        Assert.Equal(RefreshRequestStatus.Accepted, harness.Refresh("b.ps1"));
        await harness.SettleAsync();
        Assert.Equal(RefreshRequestStatus.Accepted, await harness.Scheduler.RequestActionRefreshAsync(Bind(harness, "Reload"), SchedulerHarness.Token));
        await harness.SettleAsync();
        Assert.True(harness.Plugin("a.ps1").ManualRefreshPending);

        // Revoked and approved again; the scheduler applies the new generation.
        harness.Ops.Revoke("a.ps1");
        harness.Ops.Approve("a.ps1");
        harness.Scheduler.NotifyTrustChanged(Id("a.ps1"));
        await harness.SettleAsync();
        Assert.False(harness.Plugin("a.ps1").ManualRefreshPending);

        await harness.CompleteAsync("b.ps1");
        await harness.AdvanceAsync(TimeSpan.FromMinutes(1));
        Assert.Equal(1, harness.Ops.Launches("a.ps1"));
    }

    [Fact]
    public async Task AQueuedActionRefreshIsDeniedAtLaunchUnderANewerGenerationInTheStore()
    {
        await using SchedulerHarness harness = await PublishedAsync(new PluginSchedulerOptions { MaxConcurrency = 1, ShutdownTimeout = TimeSpan.FromSeconds(5) }, others: "b.ps1");
        Assert.Equal(RefreshRequestStatus.Accepted, harness.Refresh("b.ps1"));
        await harness.SettleAsync();
        Assert.Equal(RefreshRequestStatus.Accepted, await harness.Scheduler.RequestActionRefreshAsync(Bind(harness, "Reload"), SchedulerHarness.Token));

        // Another process reapproves; the scheduler has not noticed yet.
        harness.Ops.Revoke("a.ps1");
        harness.Ops.Approve("a.ps1");
        await harness.CompleteAsync("b.ps1");
        await harness.AdvanceAsync(PluginSchedulingPolicy.MinimumRelaunchDelay);

        // The launch-time check required the published output's generation: nothing ran under the new one.
        Assert.Equal(1, harness.Ops.DeniedRuns);
        Assert.Equal(1, harness.Ops.Launches("a.ps1"));
    }

    [Fact]
    public async Task AHostRefreshMergedWithAnActionRefreshKeepsHostSemantics()
    {
        await using SchedulerHarness harness = await PublishedAsync(new PluginSchedulerOptions { MaxConcurrency = 1, ShutdownTimeout = TimeSpan.FromSeconds(5) }, others: "b.ps1");
        Assert.Equal(RefreshRequestStatus.Accepted, harness.Refresh("b.ps1"));
        await harness.SettleAsync();
        Assert.Equal(RefreshRequestStatus.Accepted, await harness.Scheduler.RequestActionRefreshAsync(Bind(harness, "Reload"), SchedulerHarness.Token));
        Assert.Equal(RefreshRequestStatus.Coalesced, harness.Refresh("a.ps1"));

        harness.Ops.Revoke("a.ps1");
        PluginApprovalIdentity second = harness.Ops.Approve("a.ps1");
        harness.Scheduler.NotifyTrustChanged(Id("a.ps1"));
        await harness.SettleAsync();
        await harness.CompleteAsync("b.ps1");
        await harness.AdvanceAsync(PluginSchedulingPolicy.MinimumRelaunchDelay);
        Assert.Equal(2, harness.Ops.Launches("a.ps1"));
        Assert.Equal(second, harness.Ops.LastRun("a.ps1").Approval);
    }

    [Fact]
    public async Task RefreshActionsOfIneligiblePluginsAreRejected()
    {
        await using SchedulerHarness harness = await PublishedAsync();
        OutputActionBinding binding = Bind(harness, "Reload");
        harness.Scheduler.SetEnabled(Id("a.ps1"), enabled: false);
        Assert.Equal(RefreshRequestStatus.Disabled, await harness.Scheduler.RequestActionRefreshAsync(binding, SchedulerHarness.Token));

        harness.Scheduler.SetEnabled(Id("a.ps1"), enabled: true);
        Assert.Equal(RefreshRequestStatus.Stale, await harness.Scheduler.RequestActionRefreshAsync(binding, SchedulerHarness.Token));
        await harness.AdvanceAsync(TimeSpan.FromMinutes(1));
        Assert.Equal(1, harness.Ops.Launches("a.ps1"));
    }

    // URL actions ------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task AURLActionIsAuthorizedWithItsOriginalTextAfterAnAuthoritativeCheck()
    {
        await using SchedulerHarness harness = await PublishedAsync();
        int checks = harness.Ops.ApprovalChecks;
        var checkedApprovals = new List<PluginApprovalIdentity>();
        harness.Ops.BeforeApprovalCheck = checkedApprovals.Add;
        OutputActionBinding binding = Bind(harness, "Open");

        var handoff = new RecordingHandoff();
        UrlActionResult result = await harness.Scheduler.HandOffUrlActionAsync(binding, handoff.Invoke, SchedulerHarness.Token);
        Assert.Equal(UrlActionStatus.HandedOff, result.Status);
        Assert.Equal(["https://example.com/a%20b?q=%0A"], handoff.Urls);
        Assert.Equal(((UrlAction)binding.Action).Url.OriginalString, handoff.Urls[0]);
        Assert.Equal(PluginTrustStatus.Approved, result.TrustStatus);
        Assert.Equal(checks + 1, harness.Ops.ApprovalChecks);
        Assert.Equal([binding.Approval], checkedApprovals);
    }

    [Fact]
    public async Task AURLActionOfARevokedPluginIsDeniedAndItsStateInvalidatedAtOnce()
    {
        await using SchedulerHarness harness = await PublishedAsync();
        OutputActionBinding binding = Bind(harness, "Open");

        // Revoked through another process; the scheduler has not reconciled yet.
        harness.Ops.Revoke("a.ps1");
        Assert.Equal(OutputActionBindingStatus.Current, harness.Scheduler.CheckActionBinding(binding));
        var handoff = new RecordingHandoff();
        UrlActionResult result = await harness.Scheduler.HandOffUrlActionAsync(binding, handoff.Invoke, SchedulerHarness.Token);
        Assert.Equal(UrlActionStatus.TrustDenied, result.Status);
        Assert.Empty(handoff.Urls);
        Assert.Equal(PluginTrustStatus.StaleApproval, result.TrustStatus);
        Assert.Null(harness.Plugin("a.ps1").Output);
        await harness.SettleAsync();
        Assert.Equal(PluginEligibility.PendingApproval, harness.Plugin("a.ps1").Eligibility);
    }

    [Fact]
    public async Task AURLActionIsDeniedUnderANewGenerationOrAfterAContentChange()
    {
        await using SchedulerHarness harness = await PublishedAsync(others: "b.ps1");
        await PublishAsync(harness, "b.ps1");
        OutputActionBinding reapproved = Bind(harness, "Open");
        OutputActionBinding changed = Bind(harness, "Open", "b.ps1");

        harness.Ops.Revoke("a.ps1");
        harness.Ops.Approve("a.ps1");
        harness.Ops.ModifyContentOnly("b.ps1");
        var handoff = new RecordingHandoff();
        Assert.Equal(UrlActionStatus.TrustDenied, (await harness.Scheduler.HandOffUrlActionAsync(reapproved, handoff.Invoke, SchedulerHarness.Token)).Status);
        UrlActionResult content = await harness.Scheduler.HandOffUrlActionAsync(changed, handoff.Invoke, SchedulerHarness.Token);
        Assert.Equal((UrlActionStatus.TrustDenied, PluginTrustStatus.ContentChanged), (content.Status, content.TrustStatus));
        Assert.Empty(handoff.Urls);
    }

    [Fact]
    public async Task AChangeDuringTheTrustCheckRejectsTheURLAction()
    {
        await using SchedulerHarness harness = await PublishedAsync();
        OutputActionBinding binding = Bind(harness, "Open");
        harness.Ops.BeforeApprovalCheck = _ => harness.Scheduler.SetEnabled(Id("a.ps1"), enabled: false);

        var handoff = new RecordingHandoff();
        UrlActionResult result = await harness.Scheduler.HandOffUrlActionAsync(binding, handoff.Invoke, SchedulerHarness.Token);
        Assert.Equal((UrlActionStatus.Rejected, OutputActionBindingStatus.NotEligible), (result.Status, result.BindingStatus));
        Assert.Empty(handoff.Urls);
    }

    [Fact]
    public async Task ACancelledURLAuthorizationAuthorizesNothing()
    {
        await using SchedulerHarness harness = await PublishedAsync();
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        var handoff = new RecordingHandoff();
        UrlActionResult result = await harness.Scheduler.HandOffUrlActionAsync(Bind(harness, "Open"), handoff.Invoke, cancellation.Token);
        Assert.Equal(UrlActionStatus.Cancelled, result.Status);
        await Assert.ThrowsAsync<ArgumentException>(() => harness.Scheduler.HandOffUrlActionAsync(Bind(harness, "Run"), handoff.Invoke, SchedulerHarness.Token));
        await Assert.ThrowsAsync<ArgumentNullException>(() => harness.Scheduler.HandOffUrlActionAsync(Bind(harness, "Open"), null!, SchedulerHarness.Token));
        Assert.Empty(handoff.Urls);
    }

    [Theory]
    [InlineData("https://example.com/")]
    [InlineData("http://example.com:8080/path?x=%41#frag")]
    [InlineData("HTTPS://EXAMPLE.COM/")]
    public void TheURLPolicyAcceptsAbsoluteHttpAndHttpsURLs(string url) => Assert.Null(OutputActionPolicy.CheckUrl(url));

    [Theory]
    [InlineData("ftp://example.com/")]
    [InlineData("file:///C:/Windows/notepad.exe")]
    [InlineData("javascript:alert(1)")]
    [InlineData("ms-settings:privacy")]
    [InlineData("https://user:secret@example.com/")]
    [InlineData("https://user@example.com/")]
    [InlineData("https://example.com/a b")]
    [InlineData("https://example.com/\\x")]
    [InlineData("https://example.com/%zz")]
    [InlineData("https://example.com/%4")]
    [InlineData("https://ex\u00E4mple.com/")]
    [InlineData("https://example.com/\u0001")]
    [InlineData("https:///path")]
    [InlineData("//example.com/")]
    [InlineData("example.com")]
    [InlineData("https://example.com/<script>")]
    public void TheURLPolicyRefusesEverythingElse(string url) => Assert.NotNull(OutputActionPolicy.CheckUrl(url));

    // Command actions --------------------------------------------------------------------------------------------------

    [Fact]
    public async Task ACommandActionIsLaunchedUnderTheBoundApprovalAndRefreshesAfterSuccess()
    {
        await using SchedulerHarness harness = await PublishedAsync();
        OutputActionBinding binding = Bind(harness, "Run");
        Task<CommandActionResult> pending = harness.Scheduler.RunCommandActionAsync(binding, cancellationToken: SchedulerHarness.Token);
        await harness.SettleAsync();

        FakeCommand command = Assert.Single(harness.Ops.ActiveCommands);
        Assert.Equal(binding.Approval, command.Approval);
        Assert.Equal(Executable, command.Action.Executable);
        Assert.Equal(["", "a b"], command.Action.Arguments);
        Assert.Equal(OutputActionPolicy.DefaultCommandTimeout, command.Timeout);
        Assert.True(harness.Plugin("a.ps1").ActionRunning);
        Assert.Equal(PluginActivity.Running, harness.Plugin("a.ps1").Activity);
        Assert.Equal(1, harness.Snapshot.ActiveRuns);

        command.Complete(CommandActionStatus.Succeeded);
        CommandActionResult result = await pending;
        Assert.Equal(CommandActionStatus.Succeeded, result.Status);
        Assert.Equal(RefreshRequestStatus.Accepted, result.FollowUpRefresh);
        Assert.Equal(0, result.ExitCode);
        await harness.AdvanceAsync(PluginSchedulingPolicy.MinimumRelaunchDelay);
        Assert.Equal(2, harness.Ops.Launches("a.ps1"));
        Assert.Equal(binding.Approval, harness.Ops.LastRun("a.ps1").Approval);
        Assert.False(harness.Plugin("a.ps1").ActionRunning);
    }

    [Theory]
    [InlineData(CommandActionStatus.NonZeroExitCode)]
    [InlineData(CommandActionStatus.TimedOut)]
    [InlineData(CommandActionStatus.Cancelled)]
    [InlineData(CommandActionStatus.StartFailed)]
    [InlineData(CommandActionStatus.Failed)]
    public async Task NoFollowUpRefreshAfterAnythingButSuccess(CommandActionStatus outcome)
    {
        await using SchedulerHarness harness = await PublishedAsync();
        harness.Ops.AutoCompleteCommand = _ => outcome;
        CommandActionResult result = await harness.Scheduler.RunCommandActionAsync(Bind(harness, "Run"), cancellationToken: SchedulerHarness.Token);
        Assert.Equal(outcome, result.Status);
        Assert.Null(result.FollowUpRefresh);
        await harness.AdvanceAsync(TimeSpan.FromMinutes(1));
        Assert.Equal(1, harness.Ops.Launches("a.ps1"));
    }

    [Fact]
    public async Task ACommandWithoutARefreshRequestDoesNotRefresh()
    {
        await using SchedulerHarness harness = await PublishedAsync();
        harness.Ops.AutoCompleteCommand = _ => CommandActionStatus.Succeeded;
        CommandActionResult result = await harness.Scheduler.RunCommandActionAsync(Bind(harness, "Quiet"), cancellationToken: SchedulerHarness.Token);
        Assert.Equal((CommandActionStatus.Succeeded, (RefreshRequestStatus?)null), (result.Status, result.FollowUpRefresh));
        await harness.AdvanceAsync(TimeSpan.FromMinutes(1));
        Assert.Equal(1, harness.Ops.Launches("a.ps1"));
    }

    [Theory]
    [InlineData("Term", CommandActionStatus.UnsupportedTerminal)]
    [InlineData("Bare", CommandActionStatus.UnsupportedTarget)]
    [InlineData("Batch", CommandActionStatus.UnsupportedTarget)]
    public async Task UnsupportedCommandsReachNeitherTheSchedulerNorTheEngine(string item, CommandActionStatus expected)
    {
        await using SchedulerHarness harness = await PublishedAsync();
        long revision = harness.Snapshot.Revision;
        CommandActionResult result = await harness.Scheduler.RunCommandActionAsync(Bind(harness, item), cancellationToken: SchedulerHarness.Token);
        Assert.Equal(expected, result.Status);
        Assert.False(result.Started);
        Assert.NotNull(result.Problem);
        Assert.Equal(0, harness.Ops.CommandEngineCalls);
        Assert.Equal(revision, harness.Snapshot.Revision);
    }

    [Fact]
    public async Task AStaleCommandBindingStartsNothing()
    {
        await using SchedulerHarness harness = await PublishedAsync();
        OutputActionBinding binding = Bind(harness, "Run");
        await PublishAsync(harness, "a.ps1");
        CommandActionResult result = await harness.Scheduler.RunCommandActionAsync(binding, cancellationToken: SchedulerHarness.Token);
        Assert.Equal((CommandActionStatus.Rejected, OutputActionBindingStatus.Stale), (result.Status, result.BindingStatus));
        Assert.Equal(0, harness.Ops.CommandEngineCalls);
    }

    [Fact]
    public async Task ACommandOfARevokedPluginIsDeniedByTheLaunchTimeCheckAndInvalidatesIt()
    {
        await using SchedulerHarness harness = await PublishedAsync();
        OutputActionBinding binding = Bind(harness, "Run");
        harness.Ops.Revoke("a.ps1");
        harness.Ops.Approve("a.ps1");

        CommandActionResult result = await harness.Scheduler.RunCommandActionAsync(binding, cancellationToken: SchedulerHarness.Token);
        Assert.Equal(CommandActionStatus.TrustDenied, result.Status);
        Assert.Equal(PluginTrustStatus.StaleApproval, result.TrustStatus);
        Assert.Equal(1, harness.Ops.DeniedCommands);
        Assert.Empty(harness.Ops.Commands);
        Assert.Null(harness.Plugin("a.ps1").Output);
        Assert.Null(result.FollowUpRefresh);
    }

    [Fact]
    public async Task ACommandHoldsThePluginAndASlotSoNothingOverlapsIt()
    {
        await using SchedulerHarness harness = await PublishedAsync(new PluginSchedulerOptions { MaxConcurrency = 1, ShutdownTimeout = TimeSpan.FromSeconds(5) }, others: "b.ps1");
        Task<CommandActionResult> pending = harness.Scheduler.RunCommandActionAsync(Bind(harness, "Quiet"), cancellationToken: SchedulerHarness.Token);
        await harness.SettleAsync();
        Assert.Equal(0, harness.Snapshot.AvailableSlots);

        // The plugin's own refresh and another plugin's refresh wait for the action; a second action is busy.
        Assert.Equal(RefreshRequestStatus.Accepted, harness.Refresh("a.ps1"));
        Assert.Equal(RefreshRequestStatus.Accepted, harness.Refresh("b.ps1"));
        await harness.AdvanceAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, harness.Ops.Launches("a.ps1"));
        Assert.Equal(0, harness.Ops.Launches("b.ps1"));
        CommandActionResult busy = await harness.Scheduler.RunCommandActionAsync(Bind(harness, "Run"), cancellationToken: SchedulerHarness.Token);
        Assert.Equal((CommandActionStatus.Rejected, OutputActionBindingStatus.Busy), (busy.Status, busy.BindingStatus));

        Assert.Single(harness.Ops.ActiveCommands).Complete(CommandActionStatus.Succeeded);
        Assert.Equal(CommandActionStatus.Succeeded, (await pending).Status);
        await harness.AdvanceAsync(PluginSchedulingPolicy.MinimumRelaunchDelay);
        Assert.Equal(1, harness.Ops.MaxConcurrentRuns);
        Assert.Equal(1, harness.Ops.MaxConcurrentPerKey);
        Assert.Equal(2, harness.Ops.Launches("a.ps1") + harness.Ops.Launches("b.ps1"));
    }

    [Fact]
    public async Task ACommandIsBusyWhileThePluginRunsOrNoSlotIsFree()
    {
        await using SchedulerHarness harness = await PublishedAsync(new PluginSchedulerOptions { MaxConcurrency = 1, ShutdownTimeout = TimeSpan.FromSeconds(5) }, others: "b.ps1");
        OutputActionBinding binding = Bind(harness, "Quiet");
        Assert.Equal(RefreshRequestStatus.Accepted, harness.Refresh("b.ps1"));
        await harness.SettleAsync();
        Assert.Equal(OutputActionBindingStatus.Busy, (await harness.Scheduler.RunCommandActionAsync(binding, cancellationToken: SchedulerHarness.Token)).BindingStatus);
        await harness.CompleteAsync("b.ps1");

        // A run of the plugin itself: its output would replace the bound one, and runs and actions never overlap.
        Assert.Equal(RefreshRequestStatus.Accepted, harness.Refresh("a.ps1"));
        await harness.AdvanceAsync(PluginSchedulingPolicy.MinimumRelaunchDelay);
        Assert.Equal(PluginActivity.Running, harness.Plugin("a.ps1").Activity);
        Assert.Equal(OutputActionBindingStatus.Busy, (await harness.Scheduler.RunCommandActionAsync(binding, cancellationToken: SchedulerHarness.Token)).BindingStatus);
        Assert.Equal(0, harness.Ops.CommandEngineCalls);
    }

    [Fact]
    public async Task ACommandIsBusyWhileItsOwnPluginRunsEvenWithFreeSlots()
    {
        await using SchedulerHarness harness = await PublishedAsync();
        OutputActionBinding binding = Bind(harness, "Quiet");
        Assert.Equal(RefreshRequestStatus.Accepted, harness.Refresh("a.ps1"));
        await harness.AdvanceAsync(PluginSchedulingPolicy.MinimumRelaunchDelay);
        Assert.Equal(PluginActivity.Running, harness.Plugin("a.ps1").Activity);
        Assert.True(harness.Snapshot.AvailableSlots > 0);

        CommandActionResult result = await harness.Scheduler.RunCommandActionAsync(binding, cancellationToken: SchedulerHarness.Token);
        Assert.Equal((CommandActionStatus.Rejected, OutputActionBindingStatus.Busy), (result.Status, result.BindingStatus));
        Assert.Equal(0, harness.Ops.CommandEngineCalls);
        Assert.Equal(1, harness.Ops.MaxConcurrentPerKey);
    }

    [Fact]
    public async Task RevocationDuringACommandCancelsItWithoutAFollowUpRefresh()
    {
        await using SchedulerHarness harness = await PublishedAsync();
        Task<CommandActionResult> pending = harness.Scheduler.RunCommandActionAsync(Bind(harness, "Run"), cancellationToken: SchedulerHarness.Token);
        await harness.SettleAsync();
        FakeCommand command = Assert.Single(harness.Ops.ActiveCommands);

        harness.Ops.Revoke("a.ps1");
        harness.Scheduler.NotifyTrustChanged(Id("a.ps1"));
        Assert.True(command.Token.IsCancellationRequested);
        CommandActionResult result = await pending;
        Assert.Equal(CommandActionStatus.Cancelled, result.Status);
        Assert.Null(result.FollowUpRefresh);
        await harness.AdvanceAsync(TimeSpan.FromMinutes(1));
        Assert.Equal(1, harness.Ops.Launches("a.ps1"));
    }

    [Fact]
    public async Task ASuccessAfterTheBindingBecameStaleRequestsNoRefresh()
    {
        await using SchedulerHarness harness = await PublishedAsync();
        harness.Ops.RunsHonorCancellation = false;
        Task<CommandActionResult> pending = harness.Scheduler.RunCommandActionAsync(Bind(harness, "Run"), cancellationToken: SchedulerHarness.Token);
        await harness.SettleAsync();

        // Disabled and enabled again while the program ignores its cancellation and then exits normally.
        harness.Scheduler.SetEnabled(Id("a.ps1"), enabled: false);
        harness.Scheduler.SetEnabled(Id("a.ps1"), enabled: true);
        Assert.Single(harness.Ops.ActiveCommands).Complete(CommandActionStatus.Succeeded);
        CommandActionResult result = await pending;
        Assert.Equal(RefreshRequestStatus.Stale, result.FollowUpRefresh);
    }

    [Fact]
    public async Task IncompleteCleanupOfACommandBlocksThePluginAndKeepsItsSlot()
    {
        await using SchedulerHarness harness = await PublishedAsync();
        harness.Ops.AutoCompleteCommand = _ => CommandActionStatus.CleanupIncomplete;
        OutputActionBinding refresh = Bind(harness, "Reload");
        OutputActionBinding quiet = Bind(harness, "Quiet");
        CommandActionResult result = await harness.Scheduler.RunCommandActionAsync(Bind(harness, "Run"), cancellationToken: SchedulerHarness.Token);

        Assert.Equal(CommandActionStatus.CleanupIncomplete, result.Status);
        Assert.Null(result.FollowUpRefresh);
        PluginCleanupBlock block = Assert.Single(harness.Snapshot.CleanupBlocks);
        Assert.Equal(Id("a.ps1"), block.Id);
        Assert.Equal(PluginSchedulerOptions.Default.MaxConcurrency - 1, harness.Snapshot.AvailableSlots);
        Assert.Equal(PluginEligibility.CleanupBlocked, harness.Plugin("a.ps1").Eligibility);
        Assert.Contains(harness.Snapshot.Diagnostics, diagnostic => diagnostic.Code == SchedulerDiagnosticCode.CleanupIncomplete && diagnostic.Message.Contains("output action", StringComparison.Ordinal));

        // No further action, refresh or run of the plugin.
        Assert.Equal(OutputActionBindingStatus.CleanupBlocked, (await harness.Scheduler.RunCommandActionAsync(quiet, cancellationToken: SchedulerHarness.Token)).BindingStatus);
        Assert.Equal(RefreshRequestStatus.CleanupBlocked, await harness.Scheduler.RequestActionRefreshAsync(refresh, SchedulerHarness.Token));
        Assert.Equal(RefreshRequestStatus.CleanupBlocked, harness.Refresh("a.ps1"));
        Assert.Equal(1, harness.Ops.CommandEngineCalls);
        await harness.AdvanceAsync(TimeSpan.FromMinutes(1));
        Assert.Equal(1, harness.Ops.Launches("a.ps1"));
    }

    [Fact]
    public async Task CancellingTheCallerTokenCancelsTheCommand()
    {
        await using SchedulerHarness harness = await PublishedAsync();
        using var cancellation = new CancellationTokenSource();
        Task<CommandActionResult> pending = harness.Scheduler.RunCommandActionAsync(Bind(harness, "Run"), cancellationToken: cancellation.Token);
        await harness.SettleAsync();
        FakeCommand command = Assert.Single(harness.Ops.ActiveCommands);

        await cancellation.CancelAsync();
        Assert.Equal(CommandActionStatus.Cancelled, (await pending).Status);
        Assert.True(command.Token.IsCancellationRequested);
        await harness.SettleAsync();
        Assert.Equal(0, harness.Snapshot.ActiveRuns);
        Assert.Equal((0, true), harness.Scheduler.UndisposedCancellationSources);
    }

    [Fact]
    public async Task ShutdownCancelsAndAwaitsACommand()
    {
        SchedulerHarness harness = await PublishedAsync();
        Task<CommandActionResult> pending = harness.Scheduler.RunCommandActionAsync(Bind(harness, "Run"), cancellationToken: SchedulerHarness.Token);
        await harness.SettleAsync();

        SchedulerStopResult stop = await harness.Scheduler.StopAsync(SchedulerHarness.Token);
        Assert.True(stop.IsComplete);
        Assert.Equal(CommandActionStatus.Cancelled, (await pending).Status);
        Assert.Equal((0, false), harness.Scheduler.UndisposedCancellationSources);
        await harness.DisposeAsync();
    }

    [Fact]
    public async Task ShutdownReportsACommandThatDoesNotEnd()
    {
        SchedulerHarness harness = await PublishedAsync(new PluginSchedulerOptions { ShutdownTimeout = TimeSpan.Zero });
        harness.Ops.RunsHonorCancellation = false;
        Task<CommandActionResult> pending = harness.Scheduler.RunCommandActionAsync(Bind(harness, "Run"), cancellationToken: SchedulerHarness.Token);
        await harness.SettleAsync();

        SchedulerStopResult stop = await harness.Scheduler.StopAsync(SchedulerHarness.Token);
        Assert.False(stop.IsComplete);
        Assert.Equal([Id("a.ps1")], stop.OutstandingRuns);
        Assert.Equal(SchedulerLifecycle.Stopping, stop.Lifecycle);

        Assert.Single(harness.Ops.ActiveCommands).Complete(CommandActionStatus.Succeeded);
        CommandActionResult result = await pending;
        Assert.Equal(RefreshRequestStatus.NotRunning, result.FollowUpRefresh);
        await harness.WaitForAsync(snapshot => snapshot.Lifecycle == SchedulerLifecycle.Stopped);
        Assert.True((await harness.Scheduler.StopAsync(SchedulerHarness.Token)).IsComplete);
        Assert.Equal(1, harness.Ops.Launches("a.ps1"));
        await harness.DisposeAsync();
    }

    [Fact]
    public async Task CommandTimeoutsAreValidated()
    {
        await using SchedulerHarness harness = await PublishedAsync();
        OutputActionBinding binding = Bind(harness, "Run");
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => harness.Scheduler.RunCommandActionAsync(binding, TimeSpan.Zero, SchedulerHarness.Token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => harness.Scheduler.RunCommandActionAsync(binding, TimeSpan.FromMinutes(6), SchedulerHarness.Token));
        await Assert.ThrowsAsync<ArgumentException>(() => harness.Scheduler.RunCommandActionAsync(Bind(harness, "Open"), cancellationToken: SchedulerHarness.Token));

        harness.Ops.AutoCompleteCommand = _ => CommandActionStatus.Succeeded;
        await harness.Scheduler.RunCommandActionAsync(Bind(harness, "Quiet"), TimeSpan.FromSeconds(7), SchedulerHarness.Token);
        Assert.Equal(TimeSpan.FromSeconds(7), Assert.Single(harness.Ops.Commands).Timeout);
    }

    [Theory]
    [InlineData(@"C:\Windows\System32\whoami.exe", true)]
    [InlineData(@"D:\Tools\x y\tool.exe", true)]
    [InlineData("tool.exe", false)]
    [InlineData("whoami", false)]
    [InlineData(@"Tools\tool.exe", false)]
    [InlineData(@"C:tool.exe", false)]
    [InlineData(@"\Tools\tool.exe", false)]
    [InlineData(@"\\server\share\tool.exe", false)]
    [InlineData(@"\\?\C:\Tools\tool.exe", false)]
    [InlineData(@"\\.\C:\Tools\tool.exe", false)]
    [InlineData(@"C:\Tools\..\tool.exe", false)]
    [InlineData(@"C:\Tools\\tool.exe", false)]
    [InlineData(@"C:\Tools\tool.exe:stream", false)]
    [InlineData(@"C:\Tools\tool.bat", false)]
    [InlineData(@"C:\Tools\tool.cmd", false)]
    [InlineData(@"C:\Tools\tool.ps1", false)]
    [InlineData(@"C:\Tools\tool.com", false)]
    [InlineData(@"%SystemRoot%\System32\whoami.exe", false)]
    [InlineData(@"C:\Tools\tool.exe ", false)]
    public void TheExecutablePolicyAcceptsOnlyFullyQualifiedLocalExePaths(string path, bool supported) =>
        Assert.Equal(supported, OutputActionPolicy.IsSupportedExecutablePath(path, out _));
}

// Records every URL handed off and never opens anything. Optionally blocks or fails as the shell might.
internal sealed class RecordingHandoff
{
    private readonly List<string> _urls = [];

    public Gate? Gate { get; set; }

    public string? Problem { get; set; }

    public Action? Called { get; set; }

    public ImmutableArray<string> Urls
    {
        get
        {
            lock (_urls)
            {
                return [.. _urls];
            }
        }
    }

    public bool Invoke(ValidatedUrl url, out string? problem)
    {
        lock (_urls)
        {
            _urls.Add(url.Value);
        }

        Called?.Invoke();
        Gate?.Wait(CancellationToken.None);
        problem = Problem;
        return problem is null;
    }
}
