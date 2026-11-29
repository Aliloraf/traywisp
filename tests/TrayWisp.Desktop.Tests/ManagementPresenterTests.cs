using System.Collections.Immutable;
using TrayWisp.Core.Execution;
using TrayWisp.Core.Plugins;
using TrayWisp.Core.Scheduling;
using TrayWisp.Core.Trust;
using TrayWisp.Desktop.Management;
using TrayWisp.Desktop.Tray;
using TrayWisp.Runtime.Diagnostics;
using TrayWisp.Runtime.Execution;
using TrayWisp.Runtime.Scheduling;
using TrayWisp.Runtime.Tests.Scheduling;
using Xunit;

namespace TrayWisp.Desktop.Tests;

// What the management window shows for a snapshot: pure presentation, on the real scheduler with its deterministic fakes.
public sealed class ManagementPresenterTests
{
    private static HostState State => HostHarness.State;

    private static PluginId Id(string value) => PluginId.Create(value);

    private static ImmutableArray<PluginRow> Rows(HostHarness harness, ManagementFilter filter = ManagementFilter.All, string search = "", ManagementSort sort = ManagementSort.Identity) =>
        ManagementPresenter.Rows(harness.Scheduling.Snapshot, filter, search, sort);

    private static string[] Ids(HostHarness harness, ManagementFilter filter = ManagementFilter.All, string search = "", ManagementSort sort = ManagementSort.Identity) =>
        [.. Rows(harness, filter, search, sort).Select(row => row.Id.Value)];

    private static PluginRow Row(HostHarness harness, string id) => Rows(harness).Single(row => row.Id == Id(id));

    private static string Figure(HostHarness harness, string label) => ManagementPresenter.Summary(harness.Scheduling.Snapshot).Single(figure => figure.Label == label).Value;

    [Fact]
    public async Task AnEmptyAndAMissingFolderAreExplained()
    {
        await using var harness = new HostHarness();
        await harness.StartAsync();
        PluginSchedulerSnapshot snapshot = harness.Scheduling.Snapshot;
        Assert.Empty(Rows(harness));
        Assert.Contains("holds no plugins", ManagementPresenter.EmptyText(snapshot, ManagementFilter.All, "", 0), StringComparison.Ordinal);
        Assert.Empty(ManagementPresenter.Conditions(snapshot, State, null));

        harness.Ops.RootProblem = new SchedulerDiagnostic(PluginDiagnosticSeverity.Warning, SchedulerDiagnosticCode.RootUnavailable, "missing");
        await harness.Scheduling.RescanAsync();
        snapshot = harness.Scheduling.Snapshot;
        Assert.Contains(ManagementPresenter.Conditions(snapshot, State, null), text => text.Contains("missing or cannot be used", StringComparison.Ordinal) && text.Contains(@"C:\plugins", StringComparison.Ordinal));
        Assert.Contains("not available", ManagementPresenter.EmptyText(snapshot, ManagementFilter.All, "", 0), StringComparison.Ordinal);
    }

    [Fact]
    public async Task EnabledApprovalActivityAndLastRunAreIndependent()
    {
        await using var harness = new HostHarness();
        harness.Ops.Add("pending.ps1");
        await harness.StartAsync("approved.ps1", "disabled.ps1");
        harness.Scheduling.Scheduler.SetEnabled(Id("disabled.ps1"), enabled: false);
        harness.Scheduling.Scheduler.SetEnabled(Id("pending.ps1"), enabled: true);
        await harness.SettleAsync();

        PluginRow pending = Row(harness, "pending.ps1");
        Assert.Equal(("Enabled", "Approval required"), (pending.Enabled.Text, pending.Approval.Text));
        PluginRow disabled = Row(harness, "disabled.ps1");
        Assert.Equal(("Disabled", "Approved"), (disabled.Enabled.Text, disabled.Approval.Text));
        PluginRow approved = Row(harness, "approved.ps1");
        Assert.Equal(("Enabled", "Approved", "Not running", "No run yet"), (approved.Enabled.Text, approved.Approval.Text, approved.Activity.Text, approved.LastRun.Text));

        Assert.Equal("3", Figure(harness, "Tracked plugins"));
        Assert.Equal("2", Figure(harness, "Approved"));
        Assert.Equal("1", Figure(harness, "Not approved"));
    }

    [Fact]
    public async Task ASuccessfulRunDoesNotMakeAPluginLookApproved()
    {
        await using var harness = new HostHarness();
        await harness.StartAsync("a.ps1");
        await harness.PublishAsync("a.ps1", "Title");
        Assert.Equal("Last run succeeded", Row(harness, "a.ps1").LastRun.Text);
        harness.Ops.Revoke("a.ps1");
        harness.Scheduling.Scheduler.NotifyTrustChanged(Id("a.ps1"));
        await harness.SettleAsync();
        PluginRow row = Row(harness, "a.ps1");
        Assert.Equal(("Approval required", "Last run succeeded"), (row.Approval.Text, row.LastRun.Text));
        PluginDetails details = ManagementPresenter.Details(Id("a.ps1"), harness.Scheduling.Plugin("a.ps1"), State, unsavedDisable: false);
        Assert.Contains(details.Fields, field => field.Label == "Execution" && field.Value.Contains("approval required", StringComparison.Ordinal));
        Assert.Contains(details.Fields, field => field.Label == "Approval, as last observed" && field.Value.Contains("observed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunningQueuedFailedAndCleanupBlockedPluginsAreShownAsSuch()
    {
        await using var harness = new HostHarness(new PluginSchedulerOptions { MaxConcurrency = 1, ShutdownTimeout = TimeSpan.FromSeconds(5) });
        await harness.StartAsync("a.ps1", "b.ps1");
        harness.Scheduling.Refresh("a.ps1");
        harness.Scheduling.Refresh("b.ps1");
        await harness.SettleAsync();
        Assert.Equal("Running", Row(harness, "a.ps1").Activity.Text);
        Assert.Equal("Queued", Row(harness, "b.ps1").Activity.Text);
        Assert.Equal(["a.ps1", "b.ps1"], Ids(harness, ManagementFilter.Active));
        Assert.Equal("2", Figure(harness, "Running or queued"));

        harness.Ops.LastRun("a.ps1").Complete(RunOutcome.Failed);
        await harness.SettleAsync();
        Assert.Equal("Last run failed (exit code 1)", Row(harness, "a.ps1").LastRun.Text);
        Assert.Equal(StatusTone.Bad, Row(harness, "a.ps1").LastRun.Tone);
        harness.Ops.LastRun("b.ps1").Complete(RunOutcome.CleanupIncomplete);
        await harness.SettleAsync();
        Assert.Equal("Blocked: cleanup unconfirmed", Row(harness, "b.ps1").Activity.Text);
        Assert.Equal("Last run: cleanup unconfirmed", Row(harness, "b.ps1").LastRun.Text);
        Assert.Equal("1", Figure(harness, "Cleanup blocks"));
        Assert.Equal(["a.ps1", "b.ps1"], Ids(harness, ManagementFilter.Problems));
        PluginDetails details = ManagementPresenter.Details(Id("b.ps1"), harness.Scheduling.Plugin("b.ps1"), State, unsavedDisable: false);
        Assert.Contains(details.LastRunFields, field => field.Label == "Process cleanup" && field.Value.Contains("NOT confirmed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UnsupportedUncertainUnsafeAndUncheckablePluginsAreProblems()
    {
        await using var harness = new HostHarness();
        harness.Ops.Add("shell.sh");
        harness.Ops.Add("unsafe.ps1");
        harness.Ops.MarkUnsafe("unsafe.ps1");
        await harness.StartAsync("gone.ps1", "fine.ps1");
        Assert.Equal("Not runnable", Row(harness, "shell.sh").Approval.Text);
        Assert.Equal("Unsafe path", Row(harness, "unsafe.ps1").Approval.Text);
        harness.Ops.Delete("gone.ps1");
        harness.Ops.ScanComplete = false;
        await harness.Scheduling.RescanAsync();
        Assert.Contains("not confirmed", Row(harness, "gone.ps1").Activity.Text, StringComparison.Ordinal);
        Assert.Equal(["gone.ps1", "shell.sh", "unsafe.ps1"], Ids(harness, ManagementFilter.Problems));
        Assert.Contains(ManagementPresenter.Conditions(harness.Scheduling.Snapshot, State, null), text => text.Contains("incomplete", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AFaultedSchedulerAndUnknownPreferencesAreConditions()
    {
        await using var harness = new HostHarness(hooks: new SchedulerTestHooks { FaultPoint = point => Throw(point, SchedulerFaultPoint.Completion) });
        await harness.StartAsync("a.ps1");
        harness.Scheduling.Refresh("a.ps1");
        await harness.SettleAsync();
        harness.Ops.LastRun("a.ps1").Complete(RunOutcome.Succeeded);
        await harness.SettleAsync();
        Assert.Equal(SchedulerLifecycle.Faulted, harness.Scheduling.Snapshot.Lifecycle);
        ImmutableArray<string> conditions = ManagementPresenter.Conditions(harness.Scheduling.Snapshot, State, "preferences unknown");
        Assert.Contains("internal error", conditions[0], StringComparison.Ordinal);
        Assert.Equal("preferences unknown", conditions[1]);
    }

    private static void Throw(string point, string at)
    {
        if (point == at)
        {
            throw new InvalidOperationException("injected");
        }
    }

    [Fact]
    public async Task TrackingOverflowIsNeverHidden()
    {
        await using var harness = new HostHarness(hooks: new SchedulerTestHooks { MaxTrackedPlugins = 2 });
        foreach (string id in new[] { "a.ps1", "b.ps1", "c.ps1", "d.ps1" })
        {
            harness.Ops.Add(id);
        }

        await harness.StartAsync();
        SummaryFigure tracked = ManagementPresenter.Summary(harness.Scheduling.Snapshot)[0];
        Assert.Equal("2", tracked.Value);
        Assert.Equal("2 more not tracked", tracked.Note);
        Assert.Contains(ManagementPresenter.Conditions(harness.Scheduling.Snapshot, State, null), text => text.Contains("at least 2 plugin(s) more", StringComparison.Ordinal));
        Assert.Equal(2, Rows(harness).Length);
    }

    [Fact]
    public async Task EveryFilterIsDefinedAndApprovedAndNotApprovedDivideThePlugins()
    {
        await using var harness = new HostHarness();
        harness.Ops.Add("pending.ps1");
        harness.Ops.Add("shell.sh");
        await harness.StartAsync("approved.ps1", "disabled.ps1", "running.ps1");
        harness.Scheduling.Scheduler.SetEnabled(Id("disabled.ps1"), enabled: false);
        harness.Scheduling.Refresh("running.ps1");
        await harness.SettleAsync();

        Assert.Equal(["approved.ps1", "disabled.ps1", "running.ps1"], Ids(harness, ManagementFilter.Approved));
        Assert.Equal(["pending.ps1", "shell.sh"], Ids(harness, ManagementFilter.NotApproved));
        Assert.Equal(["disabled.ps1"], Ids(harness, ManagementFilter.Disabled));
        Assert.Equal(["running.ps1"], Ids(harness, ManagementFilter.Active));
        Assert.Equal(["shell.sh"], Ids(harness, ManagementFilter.Problems));
        Assert.Equal(5, Ids(harness).Length);
        Assert.Equal(Ids(harness).Order(), Ids(harness, ManagementFilter.Approved).Concat(Ids(harness, ManagementFilter.NotApproved)).Order());
        foreach (FilterFigure figure in ManagementPresenter.Filters(harness.Scheduling.Snapshot))
        {
            Assert.Equal(figure.Count, Ids(harness, figure.Filter).Length);
        }

        // An approval being checked again is not shown as approved.
        harness.Ops.CheckGate = new Gate();
        harness.Scheduling.Scheduler.NotifyTrustChanged(Id("approved.ps1"));
        await harness.Ops.CheckGate.Entered;
        Assert.Equal("Checking approval", Row(harness, "approved.ps1").Approval.Text);
        Assert.DoesNotContain("approved.ps1", Ids(harness, ManagementFilter.Approved));
        harness.Ops.CheckGate.Release();
        await harness.SettleAsync();
    }

    [Theory]
    [InlineData("CLOCK", new[] { "tools/clock.1m.ps1" })]
    [InlineData("tools/", new[] { "tools/clock.1m.ps1" })]
    [InlineData("  python ", new[] { "b.py" })]
    [InlineData("weather", new[] { "b.py" })]
    [InlineData("nothing", new string[0])]
    [InlineData("", new[] { "b.py", "tools/clock.1m.ps1" })]
    public async Task SearchIsCaseInsensitiveOverIdentityTitleAndLanguage(string search, string[] expected)
    {
        await using var harness = new HostHarness();
        harness.Ops.Add("tools/clock.1m.ps1");
        harness.Ops.Add("b.py", title: "The WEATHER");
        await harness.StartAsync();
        Assert.Equal(expected, Ids(harness, search: search));
    }

    [Fact]
    public async Task SearchIsOrdinalAndBounded()
    {
        await using var harness = new HostHarness();
        harness.Ops.Add("title.ps1");
        await harness.StartAsync();
        System.Globalization.CultureInfo previous = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            // The Turkish culture maps i and I differently; identities are compared ordinally whatever the culture.
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("tr-TR");
            Assert.Single(Ids(harness, search: "TITLE"));
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = previous;
        }

        Assert.Equal(ManagementPresenter.MaxSearchLength, ManagementPresenter.NormalizeSearch(new string('x', 5000)).Length);
        Assert.Equal(string.Empty, ManagementPresenter.NormalizeSearch(null));
    }

    [Fact]
    public async Task EveryOrderIsDeterministicWithTheIdentityAsTieBreakerAndDuplicateTitlesStayDistinguishable()
    {
        await using var harness = new HostHarness();
        harness.Ops.Add("z.ps1", title: "Same");
        harness.Ops.Add("a.ps1", title: "Same");
        harness.Ops.Add("m.ps1", title: "Another");
        await harness.StartAsync();
        Assert.Equal(["m.ps1", "a.ps1", "z.ps1"], Ids(harness, sort: ManagementSort.Name));
        Assert.Equal(["a.ps1", "m.ps1", "z.ps1"], Ids(harness, sort: ManagementSort.Identity));
        Assert.Equal(["a.ps1", "m.ps1", "z.ps1"], Ids(harness, sort: ManagementSort.Status));
        PluginRow[] same = [.. Rows(harness).Where(row => row.Title == "Same")];
        Assert.Equal(2, same.Length);
        Assert.NotEqual(same[0].FullIdentity, same[1].FullIdentity);
        Assert.NotEqual(same[0].AutomationName, same[1].AutomationName);
    }

    [Fact]
    public async Task StatusOrderPutsProblemsFirst()
    {
        await using var harness = new HostHarness();
        harness.Ops.Add("a-pending.ps1");
        harness.Ops.Add("z-unsupported.sh");
        await harness.StartAsync("b-fine.ps1");
        Assert.Equal(["z-unsupported.sh", "a-pending.ps1", "b-fine.ps1"], Ids(harness, sort: ManagementSort.Status));
    }

    [Fact]
    public async Task UntrustedTextIsEscapedAndShortenedWithoutLosingTheFullIdentity()
    {
        await using var harness = new HostHarness();
        string hidden = "in" + (char)0x200B + "visible.ps1";
        string longId = string.Join('/', Enumerable.Repeat(new string('d', 100), 3)) + "/end.ps1";
        harness.Ops.Add(hidden, title: "Ti" + (char)0x202E + "tle" + (char)0x1B + new string('x', 500));
        harness.Ops.Add(longId);
        await harness.StartAsync();
        PluginRow row = Row(harness, hidden);
        Assert.Contains("\\u200B", row.Identity, StringComparison.Ordinal);
        Assert.StartsWith("Ti\\u202Etle\\u001B", row.Title, StringComparison.Ordinal);
        Assert.True(row.Title.Length <= ManagementPresenter.MaxTitleLength);
        PluginRow longRow = Row(harness, longId);
        Assert.True(longRow.Identity.Length <= ManagementPresenter.MaxRowIdentityLength);
        Assert.EndsWith("end.ps1", longRow.Identity, StringComparison.Ordinal);
        Assert.Equal(longId, longRow.FullIdentity);
        Assert.Equal(longId, ManagementPresenter.Details(Id(longId), harness.Scheduling.Plugin(longId), State, unsavedDisable: false).Identity);
    }

    [Fact]
    public void ARemovedSelectionIsDescribedAsNotTracked()
    {
        PluginDetails details = ManagementPresenter.Details(Id("gone.ps1"), null, State, unsavedDisable: false);
        Assert.False(details.IsTracked);
        Assert.Equal("gone.ps1", details.Identity);
        Assert.Contains(details.Fields, field => field.Value.Contains("not tracked any more", StringComparison.Ordinal));
        Assert.Empty(ManagementPresenter.PluginDiagnostics(null));
    }

    [Fact]
    public async Task TheApprovalConfirmationNamesTheExactFileAndFingerprintAndTheConsequences()
    {
        await using var harness = new HostHarness();
        harness.Ops.Add("clock.1m.ps1");
        harness.Ops.Add("manual.ps1");
        await harness.StartAsync();
        Runtime.Trust.PluginSourceReview review = harness.Services.Review(Id("clock.1m.ps1"), "source"u8.ToArray());
        ConfirmationContent content = ManagementPresenter.ApprovalConfirmation(review, harness.Scheduling.Plugin("clock.1m.ps1"), State);
        Assert.Contains(("Plugin identity", "clock.1m.ps1"), content.Fields);
        Assert.Contains(("Plugin folder", @"C:\plugins"), content.Fields);
        Assert.Contains(("Exact file", @"C:\plugins\clock.1m.ps1"), content.Fields);
        Assert.Contains(("Size", "6 bytes"), content.Fields);
        Assert.Contains(("SHA-256", FakeManagementServices.Fingerprint("source"u8.ToArray()).Value), content.Fields);
        Assert.Contains(content.Notes, note => note.Contains("Windows permissions", StringComparison.Ordinal) && note.Contains("not a sandbox", StringComparison.Ordinal));
        Assert.Contains(content.Notes, note => note.Contains("by itself", StringComparison.Ordinal) && note.Contains("every 1m", StringComparison.Ordinal));

        harness.Scheduling.Scheduler.SetEnabled(Id("clock.1m.ps1"), enabled: false);
        await harness.SettleAsync();
        Assert.Contains(ManagementPresenter.ApprovalConfirmation(review, harness.Scheduling.Plugin("clock.1m.ps1"), State).Notes, note => note.Contains("stays disabled", StringComparison.Ordinal));
        ConfirmationContent revoke = ManagementPresenter.RevocationConfirmation(Id("clock.1m.ps1"), State);
        Assert.Contains(("Plugin identity", "clock.1m.ps1"), revoke.Fields);
        Assert.Contains(revoke.Notes, note => note.Contains("asked to stop", StringComparison.Ordinal) && note.Contains("not guaranteed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AReviewThatCannotBeShownCannotBeApproved()
    {
        await using var harness = new HostHarness();
        ReviewDisplay good = ManagementPresenter.Review(Id("a.js"), harness.Services.Review(Id("a.js"), "ok"u8.ToArray()), State);
        Assert.True(good.CanApprove);
        Assert.Equal("ok", good.Source);
        ReviewDisplay binary = ManagementPresenter.Review(Id("a.js"), harness.Services.Review(Id("a.js"), [0, 1]), State);
        Assert.False(binary.CanApprove);
        Assert.Empty(binary.Source);
        Assert.Contains(binary.Notes, note => note.Contains("command line", StringComparison.Ordinal));

        // A language this version does not run is shown, but cannot be approved here.
        ReviewDisplay shell = ManagementPresenter.Review(Id("a.sh"), harness.Services.Review(Id("a.sh"), "echo"u8.ToArray()), State);
        Assert.Equal("echo", shell.Source);
        Assert.False(shell.CanApprove);
        ReviewDisplay marked = ManagementPresenter.Review(Id("a.js"), harness.Services.Review(Id("a.js"), [(byte)'x', 0xE2, 0x80, 0xAE]), State);
        Assert.Contains(marked.Notes, note => note.StartsWith("Attention: 1 invisible", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DiagnosticsAreBoundedEscapedAndNewestFirst()
    {
        await using var harness = new HostHarness();
        await harness.StartAsync("a.ps1");
        for (int i = 0; i < 100; i++)
        {
            harness.Diagnostics.Add(DesktopDiagnosticSeverity.Warning, DesktopDiagnosticCode.ActionStale, i + " " + (char)0x202E + new string('m', 2000));
        }

        ImmutableArray<DiagnosticLine> lines = ManagementPresenter.HostDiagnostics(harness.Diagnostics.Snapshot());
        Assert.True(lines.Length <= HostDiagnostics.Capacity + 1);
        Assert.StartsWith("99 \\u202E", lines[0].Message, StringComparison.Ordinal);
        Assert.All(lines, line => Assert.True(line.Message.Length <= ManagementPresenter.MaxMessageLength));
        Assert.All(ManagementPresenter.SchedulerDiagnostics(harness.Scheduling.Snapshot), line => Assert.StartsWith("TW7", line.Code, StringComparison.Ordinal));
    }

    [Fact]
    public void HistoryShowsOnlyThisRootsRecordsNewestFirst()
    {
        PluginRunRecord Record(string root, string id, int minute)
        {
            PluginRoot pluginRoot = PluginRoot.Create(root);
            var result = new PluginExecutionResult(PluginExecutionStatus.NonZeroExitCode, Id(id), new ResultDetails { Key = new PluginTrustKey(pluginRoot, Id(id)) });
            return PluginRunHistory.CreateRecord(pluginRoot, result, RunPublication.NotApplicable, null, DateTimeOffset.UnixEpoch.AddMinutes(minute));
        }

        ImmutableArray<PluginRunRecord> records = [Record(@"C:\plugins", "a.ps1", 1), Record(@"D:\other", "b.ps1", 2), Record(@"c:\PLUGINS", "c.ps1", 3)];
        Assert.Equal(["c.ps1", "a.ps1"], ManagementPresenter.History(records, State, null).Select(line => line.Plugin));
        Assert.Equal(["a.ps1"], ManagementPresenter.History(records, State, Id("A.PS1")).Select(line => line.Plugin));
        Assert.DoesNotContain(ManagementPresenter.History(records, State, null), line => line.Plugin == "b.ps1");
    }

    [Theory]
    [InlineData(RunHistoryReadStatus.NoHistory, "No run history exists")]
    [InlineData(RunHistoryReadStatus.Empty, "empty")]
    [InlineData(RunHistoryReadStatus.Corrupt, "not valid")]
    [InlineData(RunHistoryReadStatus.UnsupportedVersion, "another version")]
    [InlineData(RunHistoryReadStatus.Unavailable, "could not be read")]
    public void EveryHistoryStateIsReportedAccurately(RunHistoryReadStatus status, string expected)
    {
        var diagnostic = new StorageDiagnostic(PluginDiagnosticSeverity.Error, StorageDiagnosticCode.HistoryCorrupt, "message");
        Assert.Contains(expected, ManagementPresenter.HistoryStatus(new RunHistoryReadResult(status, [], 0, diagnostic), 0), StringComparison.Ordinal);
    }

    [Fact]
    public void FileHelpNamesTheExactFileAndPromisesNothing()
    {
        ImmutableArray<string> help = ManagementPresenter.FileHelp(Id("work/a.ps1"), State);
        Assert.Contains(help, line => line.Contains("never creates, changes, renames or deletes", StringComparison.Ordinal));
        Assert.Contains(help, line => line.Contains("work/a.ps1", StringComparison.Ordinal));
        Assert.Contains(help, line => line.Contains("does not undo", StringComparison.Ordinal));
    }
}
