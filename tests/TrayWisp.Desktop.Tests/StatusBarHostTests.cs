using TrayWisp.Core.Plugins;
using TrayWisp.Core.StatusBar;
using TrayWisp.Desktop.Hosting;
using TrayWisp.Desktop.Management;
using TrayWisp.Desktop.StatusBar;
using TrayWisp.Desktop.Tray;
using TrayWisp.Runtime.Plugins;
using TrayWisp.Runtime.Scheduling;
using TrayWisp.Runtime.StatusBar;
using TrayWisp.Runtime.Tests.Plugins;
using TrayWisp.Runtime.Tests.Scheduling;
using Xunit;

namespace TrayWisp.Desktop.Tests;

// The status bar as part of the host: the tray menu, the management window, startup configuration and the coordinated shutdown.
public sealed class StatusBarHostTests
{
    private static async Task<HostHarness> StartAsync(StatusBarReadResult? stored = null, StatusBarMonitorSelection? monitors = null, params string[] approved)
    {
        var harness = new HostHarness(statusBar: stored ?? BarConfig.Loaded("a.ps1", monitors));
        if (monitors is not null)
        {
            harness.Bars.Monitors.Add(FakeBarPlatform.Monitor("L", -1920, 0, 1920, 1080));
        }

        await harness.StartAsync(approved);
        return harness;
    }

    private static MenuEntry? HostEntry(HostHarness harness, string text) => HostHarness.Find(harness.Shell.Host.OpenMenu().Entries, text);

    private static Task<HostShutdownResult> ShutdownAsync(HostHarness harness) => harness.Host.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(30), HostHarness.Token);

    // Tray and management -------------------------------------------------------------------------------------------------

    [Fact]
    public async Task TheTrayMenuShowsAndHidesTheBarAsASavedSetting()
    {
        await using HostHarness harness = await StartAsync();
        Assert.Equal("shown on 1 monitor(s)", HostEntry(harness, "Hide status bar")!.ToolTip);
        harness.Shell.Host.Click(HostEntry(harness, "Hide status bar")!.Command!);
        await harness.Bar.Ended;
        Assert.Empty(harness.Bars.Live);
        Assert.False(harness.BarStore.Stored!.IsEnabled);
        Assert.Null(HostEntry(harness, "Hide status bar"));

        // The scheduler goes on; nothing was revoked or disabled.
        Assert.Equal(Core.Scheduling.SchedulerLifecycle.Running, harness.Scheduling.Snapshot.Lifecycle);
        harness.Shell.Host.Click(HostEntry(harness, "Show status bar")!.Command!);
        await harness.Bar.Ended;
        Assert.True(harness.Bars.Window.IsShown);
        Assert.False(harness.Bar.HasSettingsWindow);
    }

    [Fact]
    public async Task ShowingABarWithoutWidgetsForTheFirstTimeOpensItsSettings()
    {
        await using HostHarness harness = await StartAsync(FakeStatusBarStore.Missing());

        // The save ends after the click, as on the UI thread (here, its continuation runs on another one).
        harness.BarStore.SaveGate = new Gate();
        harness.Shell.Host.Click(HostEntry(harness, "Show status bar")!.Command!);
        harness.BarStore.SaveGate.Release();
        await harness.Bar.Ended;
        Assert.True(harness.Bars.Window.IsShown);
        Assert.Empty(harness.Bars.Window.View.All);
        Assert.Equal(1, Assert.Single(harness.Bars.Settings).Presented);
        Assert.True(harness.Bar.View!.IsEnabled);
        Assert.False(harness.Bar.View.IsDirty);
        Assert.True(harness.Bar.View.CanEdit);
    }

    [Fact]
    public async Task WithUnknownSettingsTheMenuOffersOnlyTheSettingsWindow()
    {
        await using HostHarness harness = await StartAsync(FakeStatusBarStore.Failed());
        Assert.False(HostEntry(harness, "Show status bar")!.IsEnabled);
        Assert.True(HostEntry(harness, "Status bar settings\u2026")!.IsEnabled);
        harness.Open();
        Assert.Contains(harness.View.Conditions, condition => condition.Contains("status bar settings cannot be read", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AHostWithoutAStatusBarOffersNone()
    {
        await using var harness = new HostHarness();
        await harness.StartAsync();
        Assert.Null(HostEntry(harness, "Status bar settings\u2026"));
        harness.Host.OnCommand(new HostMenuCommand(HostCommandKind.ShowStatusBarSettings));
        harness.Host.OnCommand(new HostMenuCommand(HostCommandKind.ToggleStatusBar));
        Assert.False(harness.Open().HasStatusBar);
        Assert.False(harness.View.StatusBarCommand.CanExecute(null));
    }

    [Fact]
    public async Task TheManagementWindowLeadsToTheSettingsAndShowsTheState()
    {
        await using HostHarness harness = await StartAsync();
        ManagementViewModel view = harness.Open();
        Assert.True(view.HasStatusBar);
        Assert.Equal("Status bar: shown on 1 monitor(s)", view.StatusBarText);
        view.StatusBarCommand.Execute(null);
        Assert.True(harness.Bar.HasSettingsWindow);
        harness.Host.OnCommand(new HostMenuCommand(HostCommandKind.ToggleStatusBar));
        await harness.Bar.Ended;
        Assert.Equal("Status bar: off", view.StatusBarText);
        Assert.Contains(view.HostDiagnostics, line => line.Code == "TW1001");
        harness.Host.OnCommand(new HostMenuCommand(HostCommandKind.ShowStatus));
        Assert.Contains(("Status bar", "off"), harness.Ui.Information[^1].Content.Fields);
    }

    [Fact]
    public void CodesAreUniqueAndInTheirRanges()
    {
        int[] codes = [.. Enum.GetValues<DesktopDiagnosticCode>().Select(code => (int)code)];
        Assert.Equal(codes.Length, codes.Distinct().Count());
        Assert.All(codes, code => Assert.InRange(code, 900, 1049));
        Assert.All(Enum.GetValues<DesktopDiagnosticCode>().Where(code => code.ToString().StartsWith("StatusBar", StringComparison.Ordinal)), code => Assert.InRange((int)code, 1000, 1049));
        Assert.Equal(999, (int)DesktopDiagnosticCode.DiagnosticLimitReached);
    }

    // Configuration -------------------------------------------------------------------------------------------------------

    [Fact]
    public void StartupReadsTheSettingsOfThePluginRootAndCreatesNothing()
    {
        using var directory = new TemporaryDirectory();
        string root = Directory.CreateDirectory(Path.Combine(directory.Path, "plugins")).FullName;
        string data = Path.Combine(directory.Path, "data");
        DesktopOptions options = DesktopOptions.Parse(["--root", root, "--data-dir", data], out _)!;
        HostConfiguration first = HostConfiguration.Create(options, () => null, out string? error)!;
        Assert.Null(error);
        Assert.Equal(StatusBarReadStatus.Missing, first.StatusBar.Status);
        Assert.False(first.StatusBar.Configuration!.IsEnabled);
        Assert.False(Directory.Exists(Path.Combine(data, "settings")));
        Assert.Equal(Path.Combine(data, "settings", "status-bar.json"), first.State.StatusBarPath);

        StatusBarConfiguration saved = BarConfig.With("a.ps1");
        Assert.Equal(StatusBarWriteStatus.Saved, first.StatusBarStore.Save(saved, first.StatusBar.Revision!, HostHarness.Token).Status);
        Assert.Equal(saved, HostConfiguration.Create(options, () => null, out _)!.StatusBar.Configuration);

        // Invalid settings do not prevent the start, and stay as they are.
        File.WriteAllText(first.State.StatusBarPath, "{}");
        HostConfiguration corrupt = HostConfiguration.Create(options, () => null, out error)!;
        Assert.Null(error);
        Assert.Null(corrupt.StatusBar.Configuration);
        Assert.True(corrupt.Preferences.Succeeded);
        Assert.Equal("{}", File.ReadAllText(first.State.StatusBarPath));
    }

    // Shutdown ------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task ShutdownClosesEverythingAndLeavesNoHandlersOrTimers()
    {
        HostHarness harness = await StartAsync(monitors: StatusBarMonitorSelection.All, approved: "a.ps1");
        await using (harness)
        {
            await harness.PublishAsync("a.ps1", "14:05 | refresh=true\n");
            harness.Host.OnCommand(new HostMenuCommand(HostCommandKind.ShowStatusBarSettings));
            FakeBarWindow window = harness.Bars.Live.First();
            window.OpenWidgetMenu("a.ps1");
            Action<MenuCommand> late = window.MenuCommand!;
            BarWidgetInput click = new(PluginId.Create("a.ps1"), window.Widget("a.ps1").Segments[0], WantsMenu: false);
            harness.Bars.RaiseDisplays();

            HostShutdownResult result = await ShutdownAsync(harness);
            Assert.True(result.IsComplete);
            Assert.All(harness.Bars.Windows, item => Assert.True(item.IsClosed && item.IsDeactivated));
            Assert.All(harness.Bars.Windows, item => Assert.Equal(0, item.Handlers));
            Assert.True(harness.Bars.Settings[0].IsClosed);
            Assert.False(harness.Bars.Notifying);
            Assert.Equal(0, harness.Bars.DisplayHandlers);
            await harness.WaitForNoTimersAsync();

            // Late callbacks of every kind.
            int windows = harness.Bars.Windows.Count;
            int runs = harness.Ops.EngineCalls;
            harness.Dispatcher.RunAll();
            window.RaiseLate(click);
            late(new HostMenuCommand(HostCommandKind.ShowStatusBarSettings));
            late(new BarWidgetMenuCommand(PluginId.Create("a.ps1")));
            harness.Bars.RaiseDisplays();
            harness.Bars.RaiseAppearance();
            harness.Shell.RaiseRestart();
            harness.Bar.Reconcile();
            harness.Bar.CheckForeground();
            harness.Bar.Apply(harness.Scheduling.Snapshot);
            harness.Bar.OpenSettings();
            harness.Bar.Toggle();
            harness.Bar.Reload();
            Assert.False(harness.Bar.Save(BarConfig.With("b.ps1"), harness.Bar.Revision!));
            Assert.Equal(windows, harness.Bars.Windows.Count);
            Assert.Single(harness.Bars.Settings);
            Assert.Equal(runs, harness.Ops.EngineCalls);
            Assert.Equal(0, harness.BarStore.Saves);
            Assert.Equal(0, harness.HostTime.ArmedTimers);
        }
    }

    [Fact]
    public async Task APendingReconciliationAndATickDoNothingAfterShutdownBegan()
    {
        HostHarness harness = await StartAsync();
        await using (harness)
        {
            // Fired, and queued on the UI thread, before shutdown.
            harness.Bars.RaiseDisplays();
            harness.HostTime.FireNext();
            harness.HostTime.FireNext();
            Assert.True(harness.Dispatcher.Pending >= 1);
            harness.Bars.Monitors = [FakeBarPlatform.Monitor("N", 0, 0, 1920, 1080, primary: true)];
            int reads = harness.Bars.MonitorReads;
            int foreground = harness.Bars.ForegroundReads;
            await ShutdownAsync(harness);
            harness.Dispatcher.RunAll();
            Assert.Equal(reads, harness.Bars.MonitorReads);
            Assert.Equal(foreground, harness.Bars.ForegroundReads);
            Assert.Single(harness.Bars.Windows);
        }
    }

    [Fact]
    public async Task EveryCleanupStepIsAttemptedWhateverElseFails()
    {
        HostHarness harness = await StartAsync(monitors: StatusBarMonitorSelection.All, approved: "a.ps1");
        await using (harness)
        {
            harness.Host.OnCommand(new HostMenuCommand(HostCommandKind.ShowStatusBarSettings));
            harness.Scheduling.Refresh("a.ps1");
            await harness.AdvanceAsync(TimeSpan.FromSeconds(5));
            Assert.Single(harness.Ops.ActiveRuns);
            harness.Bars.FailDeactivate = harness.Bars.FailClose = harness.Bars.FailStop = harness.Bars.FailSettingsClose = true;
            HostShutdownResult result = await ShutdownAsync(harness);
            Assert.False(result.IsComplete);
            Assert.Equal(["a status bar window", "the display notifications", "the status bar settings window"], result.Failures.Where(failure => failure.Contains("bar", StringComparison.Ordinal) || failure.Contains("display", StringComparison.Ordinal)).Distinct().Order());
            Assert.True(result.Stop!.IsComplete);
            Assert.Empty(harness.Ops.ActiveRuns);
            Assert.Empty(harness.Shell.Live);
            Assert.Equal(2, harness.Bar.RetiringKeys.Count);
            Assert.All(harness.Bars.Windows, window => Assert.True(window.IsDeactivated));
            Assert.All(harness.Bars.Windows, window => Assert.Equal(1, window.CloseAttempts));

            // What could not be closed is still owned, and closed by the next attempt.
            harness.Bars.ClearFailures();
            harness.Host.Dispose();
            Assert.Empty(harness.Bars.Live);
            Assert.Empty(harness.Bar.RetiringKeys);
            Assert.False(harness.Bars.Notifying);
            Assert.True(harness.Bars.Settings[0].IsClosed);
        }
    }

    [Fact]
    public async Task ASaveThatIsCancelledByShutdownWritesNothingAndIsReported()
    {
        HostHarness harness = await StartAsync();
        await using (harness)
        {
            harness.BarStore.SaveGate = new Gate();
            harness.Bar.Save(BarConfig.With("b.ps1"), harness.Bar.Revision!);
            await harness.BarStore.SaveGate.Entered;
            HostShutdownResult result = await ShutdownAsync(harness);
            Assert.True(result.StatusBarEnded);
            Assert.True(result.IsComplete);
            Assert.Equal(0, harness.BarStore.Saves);
            Assert.Contains(DesktopDiagnosticCode.StatusBarNotSaved, harness.Codes);
            Assert.True(harness.Bar.Operation is null);
        }
    }

    [Fact]
    public async Task ASaveThatOutlivesTheDeadlineIsReportedAndAppliesNothingLater()
    {
        var harness = new HostHarness(new PluginSchedulerOptions { ShutdownTimeout = TimeSpan.Zero }, statusBar: BarConfig.Loaded("a.ps1"));
        await using (harness)
        {
            await harness.StartAsync();
            harness.BarStore.SaveGate = new Gate(observeCancellation: false);
            harness.BarStore.IgnoreCancellation = true;
            harness.Bar.Save(BarConfig.With("b.ps1"), harness.Bar.Revision!);
            await harness.BarStore.SaveGate.Entered;
            ManagementOperation operation = harness.Bar.Operation!;
            HostShutdownResult result = await ShutdownAsync(harness);
            Assert.False(result.StatusBarEnded);
            Assert.False(result.IsComplete);
            Assert.Contains(DesktopDiagnosticCode.StatusBarOutstanding, harness.Codes);
            Assert.Contains("status bar", DesktopApplication.ExitMessage(result), StringComparison.OrdinalIgnoreCase);
            Assert.False(operation.IsReleased);

            harness.BarStore.SaveGate.Release();
            await harness.Bar.Ended.WaitAsync(TimeSpan.FromSeconds(30), HostHarness.Token);

            // Committed and said so; nothing was shown.
            Assert.Equal(BarConfig.With("b.ps1"), harness.BarStore.Stored);
            Assert.Contains(DesktopDiagnosticCode.StatusBarSaved, harness.Codes);
            Assert.Equal([PluginId.Create("a.ps1")], harness.Bar.Configuration!.Layout.Left);
            Assert.Empty(harness.Bars.Live);
            Assert.True(operation.IsReleased);
        }
    }

    [Fact]
    public async Task ShutdownBeforeTheStartCreatesNoBar()
    {
        var harness = new HostHarness(statusBar: BarConfig.Loaded("a.ps1"));
        await using (harness)
        {
            await ShutdownAsync(harness);
            await harness.Host.StartAsync();
            harness.Bar.Start();
            Assert.Empty(harness.Bars.Windows);
        }
    }

    [Fact]
    public async Task AnEmergencyStopMakesTheBarsInertAtOnce()
    {
        HostHarness harness = await StartAsync(approved: "a.ps1");
        await using (harness)
        {
            await harness.PublishAsync("a.ps1", "14:05 | refresh=true\n");
            FakeBarWindow window = harness.Bars.Window;
            BarWidgetInput click = new(PluginId.Create("a.ps1"), window.Widget("a.ps1").Segments[0], WantsMenu: false);
            harness.Host.BeginEmergencyStop();
            Assert.True(window.IsDeactivated);
            Assert.True(window.IsClosed);
            window.RaiseLate(click);
            Assert.False(harness.Host.Actions.IsBusy);
        }
    }

    // Before the scheduler is stopped, and before any window is closed.
    [Fact]
    public async Task StoppingMakesEveryBarInertBeforeAnythingIsClosed()
    {
        await using HostHarness harness = await StartAsync(monitors: StatusBarMonitorSelection.All);
        harness.Bars.FailDeactivate = true;
        harness.Bar.Stop();
        Assert.All(harness.Bars.Windows, window => Assert.True(window.IsDeactivated && !window.IsClosed));
        Assert.Equal(Core.Scheduling.SchedulerLifecycle.Running, harness.Scheduling.Snapshot.Lifecycle);
        harness.Bars.FailDeactivate = false;
    }

    [Fact]
    public void AnOutstandingSaveAloneMakesTheShutdownIncomplete()
    {
        var stop = new SchedulerStopResult(Core.Scheduling.SchedulerLifecycle.Stopped, [], false, false, 0);
        Assert.True(new HostShutdownResult(stop, true, HostActionPhase.None, true, []).IsComplete);
        Assert.False(new HostShutdownResult(stop, true, HostActionPhase.None, true, [], statusBarEnded: false).IsComplete);
    }

    [Fact]
    public async Task ClosingABarNeverEndsTrayWisp()
    {
        await using HostHarness harness = await StartAsync();
        bool exit = false;
        harness.Host.ExitRequested += () => exit = true;
        harness.Bars.Window.CloseItself();
        Assert.False(exit);
        Assert.False(harness.Host.State.IsStopping);
        Assert.Equal("on, but not shown; 1 window(s) not shown", harness.Bar.Status);
        Assert.NotNull(HostEntry(harness, "Exit TrayWisp"));
    }
}
