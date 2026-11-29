using TrayWisp.Core.Output;
using TrayWisp.Core.Plugins;
using TrayWisp.Core.Scheduling;
using TrayWisp.Core.StatusBar;
using TrayWisp.Desktop.StatusBar;
using TrayWisp.Desktop.Tray;
using TrayWisp.Runtime.Scheduling;
using TrayWisp.Runtime.Tests.Scheduling;
using Xunit;

namespace TrayWisp.Desktop.Tests;

// Who owns a bar menu, until when, and which of its commands count: native closing that fails, menus that are created only partly,
// and clicks that are delivered late. The fake window makes no callback inert by itself, so what is refused here is refused by the
// controller; every test also fails when two menus ever exist at once (HostHarness).
public sealed class StatusBarMenuTests
{
    private const string Titles = "Title | refresh=true\n---\nItem | refresh=true\nLink | href=https://example.com/late\n";

    private static readonly HostMenuCommand Settings = new(HostCommandKind.ShowStatusBarSettings);

    private static PluginId Id(string value) => PluginId.Create(value);

    private static async Task<HostHarness> StartAsync(bool two = false)
    {
        var harness = new HostHarness(statusBar: BarConfig.Loaded("a.ps1,b.ps1", two ? StatusBarMonitorSelection.All : null));
        if (two)
        {
            harness.Bars.Monitors.Add(FakeBarPlatform.Monitor("L", -1920, 0, 1920, 1080));
        }

        await harness.StartAsync("a.ps1", "b.ps1");
        await harness.PublishAsync("a.ps1", Titles);
        await harness.PublishAsync("b.ps1", Titles);
        return harness;
    }

    private static async Task SaveAsync(HostHarness harness, StatusBarConfiguration configuration)
    {
        Assert.True(harness.Bar.Save(configuration, harness.Bar.Revision!));
        await harness.Bar.Ended.WaitAsync(TimeSpan.FromSeconds(30), HostHarness.Token);
    }

    private static void Tick(HostHarness harness)
    {
        harness.HostTime.FireNext();
        harness.Dispatcher.RunAll();
    }

    private static StatusBarForeground Fullscreen => new(new StatusBarRect(0, 0, 1920, 1080), IsVisible: true, IsFramedMaximized: false, IsShell: false, IsOwn: false);

    private static MenuCommand Link(FakeBarWindow window) => HostHarness.Find(window.Menu!.Entries, "Link")!.Command!;

    // Commands that would be visible if they were carried out: a host command, a plugin's action, and the overflow menu's own.
    private static async Task AssertInertAsync(HostHarness harness, Action<MenuCommand> late, MenuCommand link)
    {
        int settings = harness.Bars.Settings.Count;
        int confirmations = harness.Ui.Confirmations.Count;
        int stale = harness.Codes.Count(code => code == DesktopDiagnosticCode.ActionStale);
        MenuModel?[] menus = [.. harness.Bars.Windows.Select(window => window.Menu)];
        late(Settings);
        late(link);
        late(new BarWidgetMenuCommand(Id("b.ps1")));
        Assert.Equal(settings, harness.Bars.Settings.Count);
        Assert.Equal(confirmations, harness.Ui.Confirmations.Count);
        await harness.CompleteActionAsync();
        Assert.Equal(confirmations, harness.Ui.Confirmations.Count);
        Assert.Equal(menus, harness.Bars.Windows.Select(window => window.Menu));

        // Refused before the coordinator, not only as stale by it.
        Assert.Equal(stale, harness.Codes.Count(code => code == DesktopDiagnosticCode.ActionStale));
    }

    // Failed closing ------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task WhileAMenuCannotBeClosedNoOtherOneOpensOnAnyMonitor()
    {
        await using HostHarness harness = await StartAsync(two: true);
        FakeBarWindow first = harness.Bars.Live.First();
        FakeBarWindow second = harness.Bars.Live.Last();
        first.OpenWidgetMenu("a.ps1");
        Action<MenuCommand> late = first.MenuCommand!;
        MenuCommand link = Link(first);
        MenuModel live = first.Menu!;
        harness.Bars.FailMenuClose = true;
        second.Raise(new BarHostInput());
        second.OpenWidgetMenu("b.ps1");
        first.OpenWidgetMenu("b.ps1");
        second.Raise(new BarOverflowInput([Id("a.ps1")]));
        Assert.Same(live, first.Menu);
        Assert.Null(second.Menu);
        Assert.True(harness.Bar.IsMenuOpen);
        Assert.True(harness.Bar.IsMenuUnresolved);
        Assert.Single(harness.Codes, DesktopDiagnosticCode.StatusBarMenuCloseFailed);
        await AssertInertAsync(harness, late, link);

        // It can be closed again: the next request closes it and opens its own.
        harness.Bars.FailMenuClose = false;
        second.Raise(new BarHostInput());
        Assert.Null(first.Menu);
        Assert.NotNull(second.Menu);
        Assert.False(harness.Bar.IsMenuUnresolved);
        second.ClickMenu(HostHarness.Find(second.Menu!.Entries, "Status bar settings…")!);
        Assert.Single(harness.Bars.Settings);
        await AssertInertAsync(harness, late, link);

        // A later failure is reported again.
        second.Raise(new BarHostInput());
        harness.Bars.FailMenuClose = true;
        first.Raise(new BarHostInput());
        Assert.Equal(2, harness.Codes.Count(code => code == DesktopDiagnosticCode.StatusBarMenuCloseFailed));
    }

    [Fact]
    public async Task AFailedClosingIsTriedAgainByItselfAndThenSucceeds()
    {
        await using HostHarness harness = await StartAsync();
        FakeBarWindow window = harness.Bars.Window;
        window.OpenWidgetMenu("a.ps1");
        harness.Bars.FailMenuClose = true;
        harness.Scheduling.Scheduler.SetEnabled(Id("a.ps1"), enabled: false);
        await harness.SettleAsync();
        Assert.True(harness.Bar.IsMenuUnresolved);
        Assert.Equal(1, window.MenuCloseAttempts);
        Assert.Equal(2, harness.HostTime.ArmedTimers);
        harness.Bars.FailMenuClose = false;
        Tick(harness);
        Tick(harness);
        Assert.Equal(2, window.MenuCloseAttempts);
        Assert.Null(window.Menu);
        Assert.False(harness.Bar.IsMenuOpen);
        Assert.Equal(1, harness.HostTime.ArmedTimers);
        window.OpenWidgetMenu("b.ps1");
        Assert.NotNull(window.Menu);
    }

    [Fact]
    public async Task RetriesAreBoundedAndSnapshotsAreNone()
    {
        await using HostHarness harness = await StartAsync();
        FakeBarWindow window = harness.Bars.Window;
        window.OpenWidgetMenu("a.ps1");
        harness.Bars.FailMenuClose = true;
        harness.Scheduling.Scheduler.SetEnabled(Id("a.ps1"), enabled: false);
        await harness.SettleAsync();
        for (int i = 0; i < 40; i++)
        {
            Tick(harness);
        }

        Assert.Equal(1 + StatusBarController.MaxMenuRetries, window.MenuCloseAttempts);
        Assert.Equal(1, harness.HostTime.ArmedTimers);
        Assert.Single(harness.Codes, DesktopDiagnosticCode.StatusBarMenuCloseFailed);

        // New output asks for nothing; new displays and requests ask once each, and start no new retries.
        for (int i = 0; i < 3; i++)
        {
            await harness.PublishAsync("b.ps1", Titles);
        }

        Assert.Equal(1 + StatusBarController.MaxMenuRetries, window.MenuCloseAttempts);
        harness.Bar.Reconcile();
        window.Raise(new BarHostInput());
        Assert.Equal(3 + StatusBarController.MaxMenuRetries, window.MenuCloseAttempts);
        Assert.Equal(1, harness.HostTime.ArmedTimers);
        harness.Bars.FailMenuClose = false;
        harness.Bar.Reconcile();
        Assert.Null(window.Menu);
        Assert.False(harness.Bar.IsMenuOpen);
    }

    // Closing a menu is no condition for a title's own action.
    [Fact]
    public async Task ATitleStillActsWhileAMenuCannotBeClosed()
    {
        await using HostHarness harness = await StartAsync();
        FakeBarWindow window = harness.Bars.Window;
        window.Raise(new BarHostInput());
        harness.Bars.FailMenuClose = true;
        window.Click("a.ps1");
        Assert.True(harness.Bar.IsMenuUnresolved);
        await harness.CompleteActionAsync();
        await harness.AdvanceAsync(PluginSchedulingPolicy.MinimumRelaunchDelay);
        Assert.Equal(2, harness.Ops.Launches("a.ps1"));
    }

    [Fact]
    public async Task AMenuOfAWindowThatIsGoneStaysOwnedUntilItHasEnded()
    {
        await using HostHarness harness = await StartAsync(two: true);
        FakeBarWindow first = harness.Bars.Live.First();
        FakeBarWindow second = harness.Bars.Live.Last();
        second.OpenWidgetMenu("a.ps1");
        Action<MenuCommand> late = second.MenuCommand!;
        MenuCommand link = Link(second);
        harness.Bars.FailMenuClose = true;
        harness.Bars.Monitors.RemoveAt(1);
        harness.Bar.Reconcile();
        Assert.True(second.IsClosed);
        Assert.Empty(harness.Bar.RetiringKeys);
        Assert.True(harness.Bar.IsMenuUnresolved);
        first.Raise(new BarHostInput());
        Assert.Null(first.Menu);
        await AssertInertAsync(harness, late, link);
        harness.Bars.FailMenuClose = false;
        first.Raise(new BarHostInput());
        Assert.NotNull(first.Menu);
        Assert.Null(second.Menu);
    }

    // A window that something else closes takes its menu with it, or leaves it owned; stopping closes it before any window.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AWindowThatEndsByItselfDoesNotLeaveItsMenuOpen(bool cannotClose)
    {
        await using HostHarness harness = await StartAsync(two: true);
        FakeBarWindow first = harness.Bars.Live.First();
        FakeBarWindow second = harness.Bars.Live.Last();
        first.OpenWidgetMenu("a.ps1");
        Action<MenuCommand> late = first.MenuCommand!;
        MenuCommand link = Link(first);
        harness.Bars.FailMenuClose = cannotClose;
        first.CloseItself();
        Assert.Equal(cannotClose, first.Menu is not null);
        Assert.Equal(cannotClose, harness.Bar.IsMenuUnresolved);
        Assert.Equal(cannotClose, harness.Bar.IsMenuOpen);
        await AssertInertAsync(harness, late, link);
        harness.Bars.FailMenuClose = false;
        Tick(harness);
        Tick(harness);
        Assert.Null(first.Menu);
        Assert.False(harness.Bar.IsMenuOpen);
        second.OpenWidgetMenu("a.ps1");
        harness.Bar.Stop();
        Assert.Null(second.Menu);
        Assert.False(second.IsClosed);
        Assert.False(harness.Bar.IsMenuOpen);
    }

    // Partial creation ----------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AMenuThatFailedWhileOpeningIsClosedOrStaysOwnedAndInert(bool cannotClose)
    {
        await using HostHarness harness = await StartAsync(two: true);
        FakeBarWindow first = harness.Bars.Live.First();
        FakeBarWindow second = harness.Bars.Live.Last();
        harness.Bars.FailMenu = harness.Bars.FailMenuPartly = true;
        harness.Bars.FailMenuClose = cannotClose;
        first.OpenWidgetMenu("a.ps1");
        harness.Bars.FailMenu = false;
        Action<MenuCommand> late = first.MenuCommand!;
        Assert.Contains(DesktopDiagnosticCode.StatusBarMenuFailed, harness.Codes);
        Assert.Equal(cannotClose, first.Menu is not null);
        Assert.Equal(cannotClose, harness.Bar.IsMenuOpen);
        Assert.Equal(cannotClose, harness.Codes.Contains(DesktopDiagnosticCode.StatusBarMenuCloseFailed));
        late(Settings);
        Assert.Empty(harness.Bars.Settings);

        second.Raise(new BarHostInput());
        Assert.Equal(cannotClose, second.Menu is null);
        harness.Bars.FailMenuClose = false;
        second.Raise(new BarHostInput());
        Assert.NotNull(second.Menu);
        Assert.Null(first.Menu);
        late(Settings);
        Assert.Empty(harness.Bars.Settings);
    }

    // Late commands -------------------------------------------------------------------------------------------------------

    // WPF delivers a click before or after it tells that the menu has closed.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AClickOnAMenuTheUserClosedCountsOnceInEitherOrder(bool commandFirst)
    {
        await using HostHarness harness = await StartAsync();
        FakeBarWindow window = harness.Bars.Window;
        window.Raise(new BarHostInput());
        Action<MenuCommand> late = window.MenuCommand!;
        Action closed = window.MenuClosed!;
        window.ClickMenu(HostHarness.Find(window.Menu!.Entries, "Status bar settings…")!, commandFirst);
        Assert.Equal(1, Assert.Single(harness.Bars.Settings).Presented);

        // Not a second time, and its end is told once.
        late(Settings);
        closed();
        Assert.Equal(1, harness.Bars.Settings[0].Presented);
        window.OpenWidgetMenu("a.ps1");
        MenuEntry item = HostHarness.Find(window.Menu!.Entries, "Link")!;
        window.ClickMenu(item, commandFirst);
        Assert.Contains(("URL", "https://example.com/late"), harness.Ui.LastConfirmation.Fields);
        harness.Ui.Answer(true);
        await harness.CompleteActionAsync();
        Assert.Equal(["https://example.com/late"], harness.Urls.Opened);
    }

    // The menu does not have to be open any more, however long the click takes, as long as nothing happened to it.
    [Fact]
    public async Task AClickDeliveredLateAfterTheUserClosedTheMenuStillCounts()
    {
        await using HostHarness harness = await StartAsync();
        FakeBarWindow window = harness.Bars.Window;
        window.OpenWidgetMenu("a.ps1");
        Action<MenuCommand> late = window.MenuCommand!;
        MenuCommand link = Link(window);
        window.EndMenu();
        Assert.False(harness.Bar.IsMenuOpen);
        await harness.PublishAsync("b.ps1", Titles);
        Tick(harness);
        harness.Bar.Reconcile();
        late(link);
        Assert.Contains(("URL", "https://example.com/late"), harness.Ui.LastConfirmation.Fields);

        // Its action is the one the menu was opened with: output that replaced it makes it stale, and is never taken instead.
        harness.Ui.Answer(false);
        await harness.CompleteActionAsync();
        window.OpenWidgetMenu("a.ps1");
        late = window.MenuCommand!;
        link = Link(window);
        window.EndMenu();
        await harness.PublishAsync("a.ps1", Titles.Replace("example.com/late", "example.com/new", StringComparison.Ordinal));
        int confirmations = harness.Ui.Confirmations.Count;
        late(link);
        await harness.CompleteActionAsync();
        Assert.Equal(confirmations, harness.Ui.Confirmations.Count);
        Assert.Contains(DesktopDiagnosticCode.ActionStale, harness.Codes);
        Assert.Empty(harness.Urls.Opened);
    }

    // The click is queued, the menu closed by the user; then TrayWisp withdraws it, for each of the reasons it has.
    [Theory]
    [InlineData("revoke")]
    [InlineData("disable")]
    [InlineData("remove")]
    [InlineData("save")]
    [InlineData("reload")]
    [InlineData("disabled bar")]
    [InlineData("fullscreen")]
    [InlineData("misplaced")]
    [InlineData("monitor")]
    [InlineData("closed window")]
    [InlineData("stop")]
    [InlineData("next menu")]
    [InlineData("title")]
    public async Task AQueuedClickIsDroppedWhenTheMenuIsInvalidatedBeforeItsDelivery(string reason)
    {
        await using HostHarness harness = await StartAsync();
        FakeBarWindow window = harness.Bars.Window;
        window.OpenWidgetMenu("a.ps1");
        Action<MenuCommand> late = window.MenuCommand!;
        MenuCommand link = Link(window);
        window.EndMenu();
        switch (reason)
        {
            case "revoke":
                harness.Ops.Revoke("a.ps1");
                harness.Scheduling.Scheduler.RequestReconciliation();
                break;
            case "disable":
                harness.Scheduling.Scheduler.SetEnabled(Id("a.ps1"), enabled: false);
                break;
            case "remove":
                harness.Ops.Delete("a.ps1");
                harness.Scheduling.Scheduler.RequestRescan();
                break;
            case "save":
                await SaveAsync(harness, harness.Bar.Configuration! with { Edge = StatusBarEdge.Top });
                break;
            case "reload":
                harness.Bar.Reload();
                await harness.Bar.Ended;
                break;
            case "disabled bar":
                await SaveAsync(harness, harness.Bar.Configuration! with { IsEnabled = false });
                break;
            case "fullscreen":
                harness.Bars.Foreground = Fullscreen;
                Tick(harness);
                Assert.False(window.IsShown);

                // Also when it is visible again by then.
                harness.Bars.Foreground = Fullscreen with { Bounds = default };
                Tick(harness);
                Assert.True(window.IsShown);
                break;
            case "misplaced":
                window.Resists = int.MaxValue;
                window.ChangeDpi(new StatusBarRect(1, 2, 3, 4));
                break;
            case "monitor":
                harness.Bars.Monitors = [FakeBarPlatform.Monitor("N", 0, 0, 1920, 1080, primary: true)];
                harness.Bar.Reconcile();
                Assert.True(window.IsClosed);
                break;
            case "closed window":
                window.CloseItself();
                break;
            case "stop":
                harness.Bar.Stop();
                break;
            case "next menu":
                window.OpenWidgetMenu("b.ps1");
                break;
            default:
                window.Click("b.ps1");
                await harness.CompleteActionAsync();
                break;
        }

        await harness.SettleAsync();
        await AssertInertAsync(harness, late, link);
    }

    // A menu on another bar of the same plugin, opened after the first bar went: the old callback belongs to the old one.
    [Fact]
    public async Task ADelayedHostCommandOfARetiredOrRetiringBarDoesNothing()
    {
        await using HostHarness harness = await StartAsync();
        FakeBarWindow window = harness.Bars.Window;
        window.Raise(new BarHostInput());
        Action<MenuCommand> late = window.MenuCommand!;
        harness.Bars.FailClose = true;
        await SaveAsync(harness, harness.Bar.Configuration! with { IsEnabled = false });
        Assert.Single(harness.Bar.RetiringKeys);
        late(Settings);
        harness.Bars.FailClose = false;
        await SaveAsync(harness, harness.Bar.Configuration! with { IsEnabled = true });
        Assert.NotSame(window, harness.Bars.Window);
        late(Settings);
        harness.Bars.Window.Raise(new BarHostInput());
        late(Settings);
        Assert.Empty(harness.Bars.Settings);
        Assert.NotNull(harness.Bars.Window.Menu);
    }

    [Fact]
    public async Task CallbacksOfAnOldMenuNeitherActNorTouchANewerOne()
    {
        await using HostHarness harness = await StartAsync(two: true);
        FakeBarWindow first = harness.Bars.Live.First();
        FakeBarWindow second = harness.Bars.Live.Last();
        first.OpenWidgetMenu("a.ps1");
        Action<MenuCommand> late = first.MenuCommand!;
        Action lateClosed = first.MenuClosed!;
        MenuCommand link = Link(first);
        second.OpenWidgetMenu("a.ps1");
        MenuModel newer = second.Menu!;
        Assert.NotEqual(first.MenuCommand, second.MenuCommand);
        await AssertInertAsync(harness, late, link);
        lateClosed();
        Assert.True(harness.Bar.IsMenuOpen);
        Assert.Same(newer, second.Menu);

        // The newer one is neither forgotten nor stopped by them, and is still the one that is closed.
        second.ClickMenu(HostHarness.Find(newer.Entries, "Link")!, commandFirst: true);
        Assert.Contains(("URL", "https://example.com/late"), harness.Ui.LastConfirmation.Fields);
        harness.Ui.Answer(false);
        await harness.CompleteActionAsync();
        Assert.False(harness.Bar.IsMenuOpen);

        // On the same window, too: a replaced menu's callbacks and those of a menu whose closing had failed.
        first.OpenWidgetMenu("a.ps1");
        late = first.MenuCommand!;
        lateClosed = first.MenuClosed!;
        harness.Bars.FailMenuClose = true;
        first.OpenWidgetMenu("b.ps1");
        harness.Bars.FailMenuClose = false;
        first.OpenWidgetMenu("b.ps1");
        newer = first.Menu!;
        await AssertInertAsync(harness, late, link);
        lateClosed();
        Assert.True(harness.Bar.IsMenuOpen);
        Assert.Same(newer, first.Menu);
    }

    // Told by the window only after its CloseMenu has thrown.
    [Fact]
    public async Task AMenuThatEndsByItselfAfterAFailureIsResolved()
    {
        await using HostHarness harness = await StartAsync();
        FakeBarWindow window = harness.Bars.Window;
        window.OpenWidgetMenu("a.ps1");
        Action<MenuCommand> late = window.MenuCommand!;
        MenuCommand link = Link(window);
        harness.Bars.FailMenuClose = true;
        await SaveAsync(harness, harness.Bar.Configuration! with { Edge = StatusBarEdge.Top });
        Assert.True(harness.Bar.IsMenuUnresolved);
        window.EndMenu();
        Assert.False(harness.Bar.IsMenuUnresolved);
        Assert.False(harness.Bar.IsMenuOpen);
        Assert.Equal(1, harness.HostTime.ArmedTimers);
        await AssertInertAsync(harness, late, link);
        window.OpenWidgetMenu("a.ps1");
        Assert.NotNull(window.Menu);
    }

    // Overflow ------------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OverflowNavigationOpensTheChosenPluginsMenuInEitherOrder(bool commandFirst)
    {
        await using HostHarness harness = await StartAsync();
        FakeBarWindow window = harness.Bars.Window;
        window.Raise(new BarOverflowInput([Id("a.ps1"), Id("b.ps1")]));
        Action<MenuCommand> late = window.MenuCommand!;
        window.ClickMenu(window.Menu!.Entries[3], commandFirst);
        Assert.Equal("Plugin: b.ps1", window.Menu!.Entries[0].Text);
        Assert.Equal(BarAnchor.Overflow, window.MenuAnchor);
        Assert.True(harness.Bar.IsMenuOpen);

        // The overflow menu is gone with its choice.
        late(new BarWidgetMenuCommand(Id("a.ps1")));
        Assert.Equal("Plugin: b.ps1", window.Menu!.Entries[0].Text);
        window.ClickMenu(HostHarness.Find(window.Menu.Entries, "Link")!, commandFirst);
        Assert.Contains(("URL", "https://example.com/late"), harness.Ui.LastConfirmation.Fields);
        Assert.Contains(("Plugin", "b.ps1"), harness.Ui.LastConfirmation.Fields);
        harness.Ui.Answer(false);
        await harness.CompleteActionAsync();
    }

    [Fact]
    public async Task OverflowNavigationWaitsForTheOverflowMenuToEnd()
    {
        await using HostHarness harness = await StartAsync();
        FakeBarWindow window = harness.Bars.Window;
        window.Raise(new BarOverflowInput([Id("a.ps1"), Id("b.ps1")]));
        MenuModel overflow = window.Menu!;
        harness.Bars.FailMenuClose = true;
        window.MenuCommand!(overflow.Entries[2].Command!);
        Assert.Same(overflow, window.Menu);
        Assert.True(harness.Bar.IsMenuUnresolved);
    }

    // Hiding, configuration, shutdown -------------------------------------------------------------------------------------

    [Fact]
    public async Task AFullscreenApplicationHidesTheBarAlsoWhenItsMenuCannotBeClosed()
    {
        await using HostHarness harness = await StartAsync(two: true);
        FakeBarWindow first = harness.Bars.Live.First();
        FakeBarWindow second = harness.Bars.Live.Last();
        first.OpenWidgetMenu("a.ps1");
        Action<MenuCommand> late = first.MenuCommand!;
        MenuCommand link = Link(first);
        harness.Bars.FailMenuClose = true;
        harness.Bars.Foreground = Fullscreen;
        Tick(harness);
        Assert.False(first.IsShown);
        Assert.False(first.IsClosed);
        Assert.True(harness.Bar.IsMenuUnresolved);
        await AssertInertAsync(harness, late, link);

        // The hidden bar takes no input, not even a late one.
        harness.Bars.FailMenuClose = false;
        first.RaiseLate(new BarHostInput());
        Assert.True(harness.Bar.IsMenuUnresolved);
        first.Click("a.ps1");
        await harness.CompleteActionAsync();
        Assert.Equal(1, harness.Ops.Launches("a.ps1"));

        // A menu on another monitor is not touched by the hiding of this one.
        second.OpenWidgetMenu("a.ps1");
        Assert.Null(first.Menu);
        MenuModel other = second.Menu!;
        harness.Bars.Foreground = Fullscreen with { Bounds = default };
        Tick(harness);
        Assert.True(first.IsShown);
        harness.Bars.Foreground = Fullscreen;
        Tick(harness);
        Assert.Same(other, second.Menu);
        await AssertInertAsync(harness, late, link);
    }

    [Fact]
    public async Task NewSettingsInvalidateAMenuThatCannotBeClosed()
    {
        await using HostHarness harness = await StartAsync();
        FakeBarWindow window = harness.Bars.Window;
        window.OpenWidgetMenu("a.ps1");
        Action<MenuCommand> late = window.MenuCommand!;
        MenuCommand link = Link(window);
        harness.Bars.FailMenuClose = true;
        await SaveAsync(harness, harness.Bar.Configuration! with { Edge = StatusBarEdge.Top });
        Assert.True(window.IsShown);
        Assert.NotNull(window.Menu);
        await AssertInertAsync(harness, late, link);
        harness.Bars.FailMenuClose = false;
        harness.Bar.Reload();
        await harness.Bar.Ended;
        Assert.Null(window.Menu);
        Assert.False(harness.Bar.IsMenuOpen);
    }

    [Fact]
    public async Task ShutdownAccountsForAMenuThatCannotBeClosed()
    {
        await using HostHarness harness = await StartAsync();
        FakeBarWindow window = harness.Bars.Window;
        window.OpenWidgetMenu("a.ps1");
        Action<MenuCommand> late = window.MenuCommand!;
        Action lateClosed = window.MenuClosed!;
        MenuCommand link = Link(window);
        harness.Bars.FailMenuClose = true;
        HostShutdownResult result = await harness.Host.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(30), HostHarness.Token);
        Assert.False(result.IsComplete);
        Assert.Equal(["a status bar menu"], result.Failures);
        Assert.Contains(harness.Diagnostics.Snapshot(), diagnostic => diagnostic.Code == DesktopDiagnosticCode.ShutdownStepFailed && diagnostic.Message.Contains("a status bar menu", StringComparison.Ordinal));
        Assert.True(window.IsClosed);
        Assert.Empty(harness.Bars.Live);
        Assert.True(harness.Bar.IsMenuUnresolved);
        await harness.WaitForNoTimersAsync();
        late(Settings);
        late(link);
        Assert.Empty(harness.Bars.Settings);

        // Still owned, and closed by the next attempt.
        Assert.Throws<InvalidOperationException>(harness.Bar.ReleaseMenu);
        harness.Bars.FailMenuClose = false;
        harness.Host.Dispose();
        Assert.Null(window.Menu);
        Assert.False(harness.Bar.IsMenuOpen);
        lateClosed();
        late(Settings);
        Assert.False(harness.Bar.IsMenuOpen);
        Assert.Empty(harness.Bars.Settings);
        Assert.Empty(harness.Urls.Opened);
    }

    // An ordinary menu is closed by the shutdown, and a retry that was armed before does nothing after it.
    [Fact]
    public async Task ShutdownClosesAnOpenMenuAndAnArmedRetryDoesNothing()
    {
        await using HostHarness harness = await StartAsync();
        FakeBarWindow window = harness.Bars.Window;
        window.OpenWidgetMenu("a.ps1");
        harness.Bars.FailMenuClose = true;
        await SaveAsync(harness, harness.Bar.Configuration! with { Edge = StatusBarEdge.Top });
        harness.HostTime.FireNext();
        harness.Bars.FailMenuClose = false;
        HostShutdownResult result = await harness.Host.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(30), HostHarness.Token);
        Assert.True(result.IsComplete);
        Assert.Null(window.Menu);
        int attempts = window.MenuCloseAttempts;
        harness.Dispatcher.RunAll();
        Assert.Equal(attempts, window.MenuCloseAttempts);
        await harness.WaitForNoTimersAsync();
    }
}
