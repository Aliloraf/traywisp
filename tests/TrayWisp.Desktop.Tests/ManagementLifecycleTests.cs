using System.Windows.Threading;
using TrayWisp.Core.Plugins;
using TrayWisp.Core.Scheduling;
using TrayWisp.Desktop.Hosting;
using TrayWisp.Desktop.Management;
using TrayWisp.Desktop.Tray;
using TrayWisp.Runtime.Preferences;
using TrayWisp.Runtime.Scheduling;
using TrayWisp.Runtime.Tests.Scheduling;
using Xunit;

namespace TrayWisp.Desktop.Tests;

// Ownership of the management window, its operations and their cancellation, and shutdown while they are in progress.
public sealed class ManagementLifecycleTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static PluginId Id(string value) => PluginId.Create(value);

    // The window ----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task TheWindowIsReusedAndReopenedWithoutAccumulatingAnything()
    {
        await using var harness = new HostHarness();
        await harness.StartAsync("a.ps1");
        for (int i = 0; i < 50; i++)
        {
            harness.Open("a.ps1");
            harness.Open("a.ps1");
            FakeManagementWindow window = harness.ManagementUi.Windows[^1];
            Assert.Equal(1, window.Handlers);
            window.CloseByUser();
            Assert.Equal(0, window.Handlers);
            Assert.Null(harness.Management.View);
        }

        Assert.Equal(50, harness.ManagementUi.Windows.Count);
        Assert.Empty(harness.ManagementUi.Live);

        // Closing the window neither stops nor restarts anything.
        Assert.Equal(SchedulerLifecycle.Running, harness.Scheduling.Snapshot.Lifecycle);
        Assert.Equal(1, harness.Ops.Scans);
        Assert.False(harness.Host.State.IsStopping);
    }

    [Fact]
    public async Task AClosedWindowsViewModelIsNoLongerUpdated()
    {
        await using var harness = new HostHarness();
        await harness.StartAsync("a.ps1");
        ManagementViewModel view = harness.Open("a.ps1");
        harness.ManagementUi.Windows[0].CloseByUser();
        harness.Ops.Add("b.ps1");
        await harness.Scheduling.RescanAsync();
        await harness.SettleAsync();
        Assert.Single(view.Items);
        Assert.Equal(2, harness.Open().Items.Count);
    }

    [Fact]
    public async Task ClosingTheWindowDiscardsTheReviewAndWithdrawsAConfirmation()
    {
        await using var harness = new HostHarness();
        harness.Ops.Add("a.ps1");
        await harness.StartAsync();
        harness.Open("a.ps1");
        await harness.ReviewAndRequestApprovalAsync();
        harness.ManagementUi.Windows[0].CloseByUser();
        await harness.CompleteManagementAsync();
        Assert.False(harness.ManagementUi.IsConfirmationOpen);
        Assert.Null(harness.Management.CurrentReview);
        Assert.Equal(0, harness.Services.Count("Approve"));
        ManagementViewModel reopened = harness.Open("a.ps1");
        Assert.Null(reopened.Review);
        Assert.False(reopened.ApproveCommand.CanExecute(null));
    }

    [Fact]
    public async Task AReviewThatEndsAfterTheWindowClosedIsDiscarded()
    {
        await using var harness = new HostHarness();
        harness.Ops.Add("a.ps1");
        await harness.StartAsync();
        ManagementViewModel view = harness.Open("a.ps1");
        harness.Services.ReviewGate = new Gate(observeCancellation: false);
        harness.Services.IgnoreCancellation = true;
        view.ReviewCommand.Execute(null);
        await harness.Services.ReviewGate.Entered;
        harness.ManagementUi.Windows[0].CloseByUser();
        ManagementViewModel reopened = harness.Open("a.ps1");
        harness.Services.ReviewGate.Release();
        await harness.CompleteManagementAsync();
        Assert.Null(reopened.Review);
        Assert.Null(view.Review);
        Assert.Null(harness.Management.CurrentReview);
    }

    [Fact]
    public async Task AChangeBeingSavedSurvivesTheWindowAndReportsItsOutcome()
    {
        await using var harness = new HostHarness();
        await harness.StartAsync("a.ps1");
        ManagementViewModel view = harness.Open("a.ps1");
        harness.Services.RevokeGate = new Gate();
        view.RevokeCommand.Execute(null);
        harness.ManagementUi.Answer(true);
        await harness.Services.RevokeGate.Entered;
        harness.ManagementUi.Windows[0].CloseByUser();
        harness.Services.RevokeGate.Release();
        await harness.CompleteManagementAsync();
        Assert.Null(harness.Ops.ApprovalOf("a.ps1"));
        Assert.Contains(harness.Shell.Notifications, notification => notification.Text.Contains("Revoked", StringComparison.Ordinal) && notification.Text.Contains("a.ps1", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AWindowThatCannotBeCreatedOrShownIsReportedAndLeavesNothingBehind()
    {
        await using var harness = new HostHarness();
        await harness.StartAsync("a.ps1");
        harness.ManagementUi.FailCreate = true;
        harness.Host.OnCommand(new HostMenuCommand(HostCommandKind.ShowManagement));
        Assert.Null(harness.Management.View);
        harness.ManagementUi.FailCreate = false;
        harness.ManagementUi.FailPresent = true;
        harness.Host.OnCommand(new HostMenuCommand(HostCommandKind.ShowManagement));
        Assert.Null(harness.Management.View);
        Assert.Empty(harness.ManagementUi.Live);
        Assert.Equal(2, harness.Codes.Count(code => code == DesktopDiagnosticCode.ManagementWindowFailed));
        harness.ManagementUi.FailPresent = false;
        Assert.NotNull(harness.Open("a.ps1"));
    }

    [Fact]
    public async Task AWindowThatCannotBeClosedStaysOwnedAndIsReused()
    {
        await using var harness = new HostHarness();
        await harness.StartAsync("a.ps1");
        harness.ManagementUi.FailPresent = true;
        harness.ManagementUi.FailClose = true;
        for (int i = 0; i < 5; i++)
        {
            harness.Host.OnCommand(new HostMenuCommand(HostCommandKind.ShowManagement));
        }

        // Never a second one, and never forgotten.
        Assert.Single(harness.ManagementUi.Windows);
        Assert.True(harness.Management.HasWindow);
        Assert.Contains(DesktopDiagnosticCode.WindowCloseFailed, harness.Codes);
        harness.ManagementUi.FailPresent = false;
        harness.Open("a.ps1");
        Assert.Single(harness.ManagementUi.Windows);
        Assert.Equal(1, harness.ManagementUi.Windows[0].Handlers);

        HostShutdownResult result = await harness.Host.ShutdownAsync().WaitAsync(Guard, Token);
        Assert.False(result.IsComplete);
        Assert.Contains("the management window", result.Failures);
        Assert.True(harness.Management.HasWindow);
        Assert.True(harness.ManagementUi.Windows[0].ViewModel.IsStopping);

        // Tried again by Dispose.
        harness.ManagementUi.FailClose = false;
        harness.Host.Dispose();
        Assert.False(harness.Management.HasWindow);
        Assert.True(harness.ManagementUi.Windows[0].IsClosed);
    }

    // Operations ----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task EveryOperationReleasesItsCancellationSource()
    {
        await using var harness = new HostHarness();
        await harness.StartAsync("a.ps1");
        ManagementViewModel view = harness.Open("a.ps1");
        var operations = new List<ManagementOperation>();
        view.ReviewCommand.Execute(null);
        Assert.NotNull(harness.Management.Read);
        operations.Add(harness.Management.Read);
        await harness.CompleteManagementAsync();
        view.RevokeCommand.Execute(null);
        operations.Add(harness.Management.Mutation!);
        harness.ManagementUi.Answer(false);
        await harness.CompleteManagementAsync();
        harness.Services.HistoryGate = new Gate();
        view.ReadHistoryCommand.Execute(null);
        operations.Add(harness.Management.Read!);
        await harness.Services.HistoryGate.Entered;
        harness.ManagementUi.Windows[0].CloseByUser();
        await harness.CompleteManagementAsync();
        Assert.True(operations[2].IsCancelled);
        Assert.All(operations, operation => Assert.True(operation.IsReleased));
        Assert.Null(harness.Management.Mutation);
        Assert.Null(harness.Management.Read);
    }

    [Fact]
    public async Task AnOperationsSourceIsReleasedOnlyWhenNothingUsesIt()
    {
        var operation = new ManagementOperation(ManagementOperationKind.Approve, Id("a.ps1"), ManagementPhase.Working);
        WaitHandle handle = operation.Token.WaitHandle;
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        operation.Token.Register(() =>
        {
            entered.Set();
            release.Wait(Guard, CancellationToken.None);
        });
        operation.Cancel();
        Assert.True(operation.Token.IsCancellationRequested);
        Assert.True(entered.Wait(Guard, Token));
        operation.End();
        Assert.False(operation.IsReleased);
        release.Set();
        await operation.Delivery.WaitAsync(Guard, Token);
        Assert.True(operation.IsReleased);
        Assert.True(handle.SafeWaitHandle.IsClosed);

        // Later requests touch nothing.
        operation.Cancel();
        operation.End();
        var ended = new ManagementOperation(ManagementOperationKind.Revoke, null, ManagementPhase.Working);
        ended.End();
        Assert.True(ended.IsReleased);
        ended.Cancel();
        Assert.False(ended.IsCancelled);
    }

    [Fact]
    public async Task AThrowingCancellationCallbackIsReportedAndHoldsNothing()
    {
        await using var harness = new HostHarness();
        await harness.StartAsync("a.ps1");
        ManagementViewModel view = harness.Open("a.ps1");
        harness.ManagementUi.ConfirmationCancelled = () => throw new InvalidOperationException("callback");
        view.RevokeCommand.Execute(null);
        ManagementOperation operation = harness.Management.Mutation!;
        harness.ManagementUi.Windows[0].CloseByUser();
        await harness.CompleteManagementAsync();
        Assert.True(operation.IsReleased);
        Assert.Contains(DesktopDiagnosticCode.ManagementFailed, harness.Codes);
        Assert.Null(harness.Management.Mutation);
    }

    [Fact]
    public async Task CancellationBeforeTheWorkStartsChangesNothing()
    {
        await using var harness = new HostHarness();
        await harness.StartAsync("a.ps1");
        ManagementViewModel view = harness.Open("a.ps1");
        harness.Services.RevokeGate = new Gate();
        view.RevokeCommand.Execute(null);
        harness.ManagementUi.Answer(true);
        await harness.Services.RevokeGate.Entered;
        Task shutdown = harness.Host.ShutdownAsync();
        Assert.True(harness.Services.LastToken.IsCancellationRequested);
        await harness.Management.Ended.WaitAsync(Guard, Token);
        Assert.NotNull(harness.Ops.ApprovalOf("a.ps1"));
        Assert.Contains(harness.Diagnostics.Snapshot(), diagnostic => diagnostic.Code == DesktopDiagnosticCode.ManagementRejected && diagnostic.Message.Contains("cancelled before it was saved", StringComparison.Ordinal));
        await shutdown.WaitAsync(Guard, Token);
    }

    // Blocking work never runs on the UI thread, and every result is applied on it: a real WPF dispatcher, no window.
    [Fact]
    public async Task ServicesRunOffTheUiThreadAndResultsAreAppliedOnIt()
    {
        await using var harness = new HostHarness();
        harness.Ops.Add("a.ps1");
        await harness.StartAsync();
        int uiThread = 0;
        var applied = new List<int>();
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            uiThread = Environment.CurrentManagedThreadId;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            _ = Dispatcher.CurrentDispatcher.BeginInvoke(async () =>
            {
                try
                {
                    ManagementViewModel view = harness.Open("a.ps1");
                    view.PropertyChanged += (_, _) => applied.Add(Environment.CurrentManagedThreadId);
                    view.ReviewCommand.Execute(null);
                    await harness.Management.Ended;
                    view.ReviewAcknowledged = true;
                    view.ApproveCommand.Execute(null);
                    harness.ManagementUi.Answer(true);
                    await harness.Management.Ended;
                    view.DisableCommand.Execute(null);
                    await harness.Management.Ended;
                    harness.Management.Enable(Id("a.ps1"));
                    await harness.Management.Ended;
                    view.ReadHistoryCommand.Execute(null);
                    await harness.Management.Ended;
                }
                catch (Exception exception)
                {
                    failure = exception;
                }

                Dispatcher.CurrentDispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
            });
            Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(Guard));
        Assert.Null(failure);
        Assert.DoesNotContain(uiThread, harness.Services.Threads);
        Assert.Equal(5, harness.Services.Calls.Length);
        Assert.NotEmpty(applied);
        Assert.All(applied, id => Assert.Equal(uiThread, id));
    }

    // Shutdown ------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task ShutdownClosesTheWindowAndAcceptsNothingMore()
    {
        await using var harness = new HostHarness();
        await harness.StartAsync("a.ps1");
        ManagementViewModel view = harness.Open("a.ps1");
        HostShutdownResult result = await harness.Host.ShutdownAsync().WaitAsync(Guard, Token);
        Assert.True(result.IsComplete);
        Assert.True(result.ManagementEnded);
        Assert.Empty(harness.ManagementUi.Live);
        Assert.True(view.IsStopping);
        int created = harness.ManagementUi.Windows.Count;
        int calls = harness.Services.Calls.Length;

        harness.Host.OnCommand(new HostMenuCommand(HostCommandKind.ShowManagement, Id("a.ps1")));
        harness.Management.Open(Id("a.ps1"));
        harness.Management.ReviewSource(Id("a.ps1"));
        harness.Management.Approve(Id("a.ps1"));
        harness.Management.Revoke(Id("a.ps1"));
        harness.Management.CheckApproval(Id("a.ps1"));
        harness.Management.Enable(Id("a.ps1"));
        harness.Management.Disable(Id("a.ps1"));
        harness.Management.SaveDisable(Id("a.ps1"));
        harness.Management.ReloadPreferences();
        harness.Management.ReadHistory();
        harness.Management.RunNow(Id("a.ps1"));
        harness.Management.Rescan();
        Assert.All(new[] { view.RescanCommand, view.RunCommand, view.DisableCommand, view.RevokeCommand, view.ReviewCommand }, command => Assert.False(command.CanExecute(null)));
        Assert.Equal(created, harness.ManagementUi.Windows.Count);
        Assert.Equal(calls, harness.Services.Calls.Length);
        Assert.Empty(harness.ManagementUi.Confirmations);
    }

    [Fact]
    public async Task ShutdownWithdrawsAConfirmationAndApprovesNothing()
    {
        await using var harness = new HostHarness();
        harness.Ops.Add("a.ps1");
        await harness.StartAsync();
        harness.Open("a.ps1");
        await harness.ReviewAndRequestApprovalAsync();
        HostShutdownResult result = await harness.Host.ShutdownAsync().WaitAsync(Guard, Token);
        Assert.True(result.IsComplete);
        Assert.False(harness.ManagementUi.IsConfirmationOpen);
        Assert.True(harness.ManagementUi.ConfirmationCloses > 0);

        // A late press confirms nothing.
        harness.ManagementUi.Answer(true);
        await harness.Management.Ended.WaitAsync(Guard, Token);
        Assert.Equal(0, harness.Services.Count("Approve"));
        Assert.Null(harness.Ops.ApprovalOf("a.ps1"));
    }

    [Fact]
    public async Task ShutdownDuringAReviewCancelsItAndShowsNothing()
    {
        await using var harness = new HostHarness();
        harness.Ops.Add("a.ps1");
        await harness.StartAsync();
        ManagementViewModel view = harness.Open("a.ps1");
        harness.Services.ReviewGate = new Gate();
        view.ReviewCommand.Execute(null);
        await harness.Services.ReviewGate.Entered;
        HostShutdownResult result = await harness.Host.ShutdownAsync().WaitAsync(Guard, Token);
        Assert.True(result.IsComplete);
        Assert.Null(view.Review);
    }

    [Fact]
    public async Task AWorkerThatIgnoresCancellationIsReportedAndItsLateResultDoesNothing()
    {
        await using var harness = new HostHarness(new PluginSchedulerOptions { ShutdownTimeout = TimeSpan.Zero });
        harness.Ops.Add("a.ps1");
        await harness.StartAsync();
        ManagementViewModel view = harness.Open("a.ps1");
        harness.Services.ReviewGate = new Gate(observeCancellation: false);
        harness.Services.IgnoreCancellation = true;
        view.ReviewCommand.Execute(null);
        await harness.Services.ReviewGate.Entered;
        ManagementOperation operation = harness.Management.Read!;
        HostShutdownResult result = await harness.Host.ShutdownAsync().WaitAsync(Guard, Token);
        Assert.False(result.ManagementEnded);
        Assert.Equal(ManagementOperationKind.ReviewSource, result.OutstandingManagement);
        Assert.False(result.IsComplete);
        Assert.Contains(DesktopDiagnosticCode.ManagementOutstanding, harness.Codes);
        Assert.False(operation.IsReleased);

        int created = harness.ManagementUi.Windows.Count;
        harness.Services.ReviewGate.Release();
        await harness.Management.Ended.WaitAsync(Guard, Token);
        Assert.Null(view.Review);
        Assert.True(operation.IsReleased);
        Assert.Equal(created, harness.ManagementUi.Windows.Count);
        Assert.Empty(harness.Shell.Notifications);
    }

    [Fact]
    public async Task ACommitThatOutlivesTheDeadlineReportsItsActualOutcomeAndRestoresNothing()
    {
        await using var harness = new HostHarness(new PluginSchedulerOptions { ShutdownTimeout = TimeSpan.Zero });
        harness.Ops.Add("a.1m.ps1");
        await harness.StartAsync();
        harness.Open("a.1m.ps1");
        harness.Services.ApproveResultGate = new Gate(observeCancellation: false);
        await harness.ReviewAndRequestApprovalAsync();
        harness.ManagementUi.Answer(true);
        await harness.Services.ApproveResultGate.Entered;
        HostShutdownResult result = await harness.Host.ShutdownAsync().WaitAsync(Guard, Token);
        Assert.False(result.ManagementEnded);
        Assert.Equal(ManagementOperationKind.Approve, result.OutstandingManagement);
        Assert.Contains("Whether it was saved is not known", DesktopApplication.ExitMessage(result), StringComparison.Ordinal);
        int notifications = harness.Shell.Notifications.Count;
        int engineCalls = harness.Ops.EngineCalls;

        harness.Services.ApproveResultGate.Release();
        await harness.Management.Ended.WaitAsync(Guard, Token);

        // It had been committed, and is reported so; nothing is shown, run or published any more.
        Assert.NotNull(harness.Ops.ApprovalOf("a.1m.ps1"));
        Assert.Contains(DesktopDiagnosticCode.PluginApproved, harness.Codes);
        Assert.Equal(notifications, harness.Shell.Notifications.Count);
        Assert.Equal(engineCalls, harness.Ops.EngineCalls);
        Assert.Null(harness.Scheduling.Plugin("a.1m.ps1").Output);
        Assert.Empty(harness.ManagementUi.Live);
    }

    [Fact]
    public async Task AnEnableSavedDuringShutdownIsNotAppliedAnyMore()
    {
        await using var harness = new HostHarness(new PluginSchedulerOptions { ShutdownTimeout = TimeSpan.Zero });
        await harness.StartAsync("a.1m.ps1");
        ManagementViewModel view = harness.Open("a.1m.ps1");
        view.DisableCommand.Execute(null);
        await harness.CompleteManagementAsync();
        harness.Services.SaveGate = new Gate(observeCancellation: false);
        harness.Services.IgnoreCancellation = true;
        view.EnableCommand.Execute(null);
        await harness.Services.SaveGate.Entered;
        int calls = harness.Ops.EngineCalls;
        await harness.Host.ShutdownAsync().WaitAsync(Guard, Token);
        harness.Services.SaveGate.Release();
        await harness.Management.Ended.WaitAsync(Guard, Token);
        Assert.False(harness.Scheduling.Plugin("a.1m.ps1").IsEnabled);
        Assert.Equal(calls, harness.Ops.EngineCalls);

        // It was saved, and is reported as exactly that.
        Assert.Empty(harness.Services.SavedDisabled);
        Assert.Contains(harness.Diagnostics.Snapshot(), diagnostic => diagnostic.Code == DesktopDiagnosticCode.PreferenceSaved && diagnostic.Message.Contains("was not enabled in this session", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AFailingWindowStopsNeitherTheSchedulersCancellationNorTheOtherSteps()
    {
        await using var harness = new HostHarness();
        await harness.StartAsync("a.ps1");
        harness.Scheduling.Refresh("a.ps1");
        await harness.SettleAsync();
        FakeRun run = Assert.Single(harness.Ops.ActiveRuns);
        harness.Open("a.ps1");
        harness.ManagementUi.FailClose = true;
        harness.ManagementUi.FailCloseConfirmation = true;
        HostShutdownResult result = await harness.Host.ShutdownAsync().WaitAsync(Guard, Token);
        Assert.True(run.IsCompleted);
        Assert.True(result.Stop!.IsComplete);
        Assert.Equal(["the management window"], result.Failures);
        Assert.Empty(harness.Shell.Live);

        // The window itself was attempted although closing the confirmation failed.
        Assert.True(harness.ManagementUi.Windows[0].CloseAttempts > 0);
        harness.ManagementUi.FailClose = false;
        harness.ManagementUi.FailCloseConfirmation = false;
    }

    [Fact]
    public async Task AManagementConfirmationAndAnActionsConfirmationAreIndependent()
    {
        await using var harness = new HostHarness();
        await harness.StartAsync("a.ps1");
        await harness.PublishAsync("a.ps1", OutputText.Menu);
        await harness.ClickAsync("a.ps1", "Open");
        Assert.True(harness.Ui.IsConfirmationOpen);
        harness.Open("a.ps1").RevokeCommand.Execute(null);
        Assert.True(harness.ManagementUi.IsConfirmationOpen);
        Assert.True(harness.Ui.IsConfirmationOpen);

        // Revoked while the link's confirmation is open: confirming it afterwards opens nothing.
        harness.ManagementUi.Answer(true);
        await harness.CompleteManagementAsync();
        harness.Ui.Answer(true);
        await harness.CompleteActionAsync();
        Assert.Empty(harness.Urls.Opened);
    }

    // The host ------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task TheMenusOfferManagementAsHostCommands()
    {
        await using var harness = new HostHarness();
        await harness.StartAsync("a.ps1");
        Assert.Contains(harness.Shell.Host.OpenMenu().Entries, entry => entry.Origin == MenuOrigin.Host && entry.Command is HostMenuCommand { Kind: HostCommandKind.ShowManagement, Plugin: null });
        MenuEntry plugin = Assert.Single(harness.Shell.Plugin("a.ps1").OpenMenu().Entries, entry => entry.Command is HostMenuCommand { Kind: HostCommandKind.ShowManagement });
        harness.Shell.Plugin("a.ps1").Click(plugin.Command!);
        Assert.Equal(Id("a.ps1"), harness.View.SelectedId);
    }

    [Fact]
    public void ManagementUsesTheSchedulersOwnTrustServiceAndItsPreferences()
    {
        using var directory = new Runtime.Tests.Plugins.TemporaryDirectory();
        string root = directory.CreateDirectory("plugins");
        string data = directory.CreateDirectory("data");
        Assert.Equal(PreferenceWriteStatus.Saved, new PluginPreferenceStore(Path.Combine(data, "settings")).SetEnabled(root, Id("off.1m.ps1"), enabled: false, Token).Status);
        var options = new DesktopOptions { Root = Core.Trust.PluginRoot.Create(root), DataDirectory = Core.Trust.PluginRoot.Create(data) };
        HostConfiguration configuration = HostConfiguration.Create(options, () => null, out string? error)!;
        Assert.Null(error);
        Assert.Same(configuration.Management.Trust, configuration.Scheduler.TrustService);
        Assert.Equal(PreferenceReadStatus.Loaded, configuration.Preferences.Status);
        Assert.False(configuration.Preferences.Enablement.IsEnabled(Id("OFF.1m.ps1")));
        Assert.Equal(Path.Combine(data, "settings", "plugins.json"), configuration.State.PreferencesPath);

        // The preferences never live where plugins do.
        var overlapping = new DesktopOptions { Root = Core.Trust.PluginRoot.Create(Path.Combine(data, "settings", "plugins")), DataDirectory = options.DataDirectory };
        Assert.Null(HostConfiguration.Create(overlapping, () => null, out error));
        Assert.Contains("settings folder", error, StringComparison.Ordinal);

        // Corrupt preferences do not stop TrayWisp; they disable everything.
        File.WriteAllText(configuration.State.PreferencesPath, "{");
        configuration = HostConfiguration.Create(options, () => null, out error)!;
        Assert.Null(error);
        Assert.False(configuration.Preferences.Succeeded);
        Assert.False(configuration.Preferences.Enablement.IsEnabled(Id("any.1m.ps1")));
        Assert.Equal("{", File.ReadAllText(configuration.State.PreferencesPath));
    }

    // The production configuration end to end: a disabled approved interval plugin is discovered, checked and never queued.
    [Fact]
    public async Task ADisabledPreferenceIsInForceBeforeTheProductionSchedulerStarts()
    {
        using var directory = new Runtime.Tests.Plugins.TemporaryDirectory();
        string root = directory.CreateDirectory("plugins");
        string data = directory.CreateDirectory("data");
        directory.WriteFile("plugins/off.1m.ps1", "exit 0");
        var options = new DesktopOptions { Root = Core.Trust.PluginRoot.Create(root), DataDirectory = Core.Trust.PluginRoot.Create(data) };
        new PluginPreferenceStore(Path.Combine(data, "settings")).SetEnabled(root, Id("off.1m.ps1"), enabled: false, Token);
        HostConfiguration configuration = HostConfiguration.Create(options, () => null, out _)!;
        Runtime.Trust.PluginSourceReview review = configuration.Management.ReviewSource(Id("off.1m.ps1"), Token);
        Assert.Equal("exit 0", review.Text!.DisplayText);
        Assert.True(configuration.Management.Approve(Id("off.1m.ps1"), review.Plugin!.Fingerprint, Token).Succeeded);
        try
        {
            await configuration.Scheduler.StartAsync(Token).WaitAsync(Guard, Token);
            ScheduledPlugin plugin = configuration.Scheduler.Snapshot.Find(Id("off.1m.ps1"))!;
            Assert.Equal(Core.Trust.PluginTrustStatus.Approved, plugin.ObservedTrustStatus);
            Assert.Equal(PluginEligibility.Disabled, plugin.Eligibility);
            Assert.Null(plugin.LastRun);
            Assert.Equal(0, configuration.Scheduler.Snapshot.ActiveRuns);
            Assert.Equal(RefreshRequestStatus.Disabled, configuration.Scheduler.RequestRefresh(Id("off.1m.ps1")));
        }
        finally
        {
            await configuration.Scheduler.StopAsync(Token);
        }
    }
}
