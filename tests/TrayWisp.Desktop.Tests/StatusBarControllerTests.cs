using System.Collections.Immutable;
using TrayWisp.Core.Plugins;
using TrayWisp.Core.StatusBar;
using TrayWisp.Desktop.StatusBar;
using TrayWisp.Desktop.Tray;
using TrayWisp.Runtime.Scheduling;
using TrayWisp.Runtime.StatusBar;
using TrayWisp.Runtime.Tests.Scheduling;
using Xunit;

namespace TrayWisp.Desktop.Tests;

// The bar's windows: monitors, frames, ownership, fullscreen, and settings applied only once they are stored. Every native part
// is a fake; no real window, monitor or foreground window is involved.
public sealed class StatusBarControllerTests
{
    private static readonly StatusBarMonitor Left = FakeBarPlatform.Monitor("L", -2560, -200, 2560, 1440, dpi: 120);
    private static readonly StatusBarMonitor Above = FakeBarPlatform.Monitor("U", 0, -1440, 2560, 1440, dpi: 144);
    private static readonly StatusBarMonitor Portrait = FakeBarPlatform.Monitor("P", 1920, 0, 1080, 1920, dpi: 192);

    private static async Task<HostHarness> StartAsync(string layout = "a.ps1", StatusBarMonitorSelection? monitors = null, Action<FakeBarPlatform>? platform = null, StatusBarReadResult? stored = null)
    {
        var harness = new HostHarness(statusBar: stored ?? BarConfig.Loaded(layout, monitors));
        platform?.Invoke(harness.Bars);
        await harness.StartAsync();
        return harness;
    }

    // What the coalescing timer does.
    private static void ElapseCoalescing(HostHarness harness)
    {
        harness.HostTime.SetNow(harness.HostTime.GetTimestamp() + StatusBarController.CoalescingDelay.Ticks - 1);
        harness.HostTime.FireNext();
        harness.Dispatcher.RunAll();
    }

    private static void Tick(HostHarness harness)
    {
        harness.HostTime.FireNext();
        harness.Dispatcher.RunAll();
    }

    private static StatusBarForeground Covering(StatusBarRect rect) => new(rect, IsVisible: true, IsFramedMaximized: false, IsShell: false, IsOwn: false);

    private static async Task SaveAsync(HostHarness harness, StatusBarConfiguration configuration)
    {
        Assert.True(harness.Bar.Save(configuration, harness.Bar.Revision!));
        await harness.Bar.Ended.WaitAsync(TimeSpan.FromSeconds(30), HostHarness.Token);
    }

    // Startup -------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task WithoutSettingsNothingNativeHappens()
    {
        await using HostHarness harness = await StartAsync(stored: FakeStatusBarStore.Missing());
        Assert.Empty(harness.Bars.Windows);
        Assert.Equal(0, harness.Bars.MonitorReads);
        Assert.Equal(0, harness.Bars.ForegroundReads);
        Assert.Equal(0, harness.Bars.Starts);
        Assert.False(harness.Bar.IsObservingForeground);
        Assert.Equal(0, harness.HostTime.ArmedTimers);
        Assert.Equal("off", harness.Bar.Status);
        Assert.Equal(0, harness.BarStore.Saves);
        Assert.Empty(harness.Codes);
    }

    [Fact]
    public async Task UnknownSettingsShowNoBarAndAreNotReplaced()
    {
        await using HostHarness harness = await StartAsync(stored: FakeStatusBarStore.Failed());
        Assert.Empty(harness.Bars.Windows);
        Assert.Contains(DesktopDiagnosticCode.StatusBarSettingsUnavailable, harness.Codes);
        Assert.NotNull(harness.Bar.Problem);
        harness.Host.OnCommand(new HostMenuCommand(HostCommandKind.ToggleStatusBar));
        await harness.Bar.Ended;
        Assert.Equal(0, harness.BarStore.Saves);
        Assert.Contains(DesktopDiagnosticCode.StatusBarRejected, harness.Codes);

        // Plugins and the tray are not affected.
        harness.Ops.Add("a.ps1");
        harness.Ops.Approve("a.ps1");
        await harness.Scheduling.RescanAsync();
        await harness.PublishAsync("a.ps1", "x\n");

        // Corrected elsewhere, and read again on request.
        harness.BarStore.Stored = BarConfig.With("a.ps1");
        harness.Bar.Reload();
        await harness.Bar.Ended;
        Assert.Null(harness.Bar.Problem);
        Assert.Equal("x", harness.Bars.Window.Widget("a.ps1").Segments[0].Text);
        Assert.Contains(DesktopDiagnosticCode.StatusBarReloaded, harness.Codes);

        // Unknown again: no bar any more.
        harness.BarStore.ReadFails = StatusBarReadStatus.UnsupportedVersion;
        harness.Bar.Reload();
        await harness.Bar.Ended;
        Assert.Empty(harness.Bars.Live);
        Assert.Null(harness.Bar.Configuration);
    }

    [Fact]
    public async Task AnEnabledBarIsPlacedFilledAndShownOnceWithoutActivation()
    {
        await using HostHarness harness = await StartAsync();
        FakeBarWindow window = harness.Bars.Window;
        Assert.Equal(new StatusBarRect(6, 1080 - 40 - 6 - 36, 1914, 1034), Assert.Single(window.Placed));
        Assert.True(window.IsShown);
        Assert.Equal(1, window.Shows);
        Assert.True(window.OnTop);
        Assert.Equal("shown on 1 monitor(s)", harness.Bar.Status);
        Assert.Equal(3, window.Handlers);
        Assert.True(harness.Bars.Notifying);
    }

    // Monitors ------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task AllMonitorsGetOneBarEachAtTheirOwnScaleAndCoordinates()
    {
        await using HostHarness harness = await StartAsync(monitors: StatusBarMonitorSelection.All, platform: bars => bars.Monitors = [Portrait, Above, Left, FakeBarPlatform.Primary()]);
        Assert.Equal(
            [
                new StatusBarRect(6, 998, 1914, 1034),
                new StatusBarRect(-2552, 1192 - 45 - 0, -8, 1192),
                new StatusBarRect(9, -40 - 9 - 54, 2551, -49),
                new StatusBarRect(1932, 1880 - 12 - 72, 2988, 1868),
            ],
            harness.Bars.Live.Select(window => window.Placed.Single()));
        Assert.All(harness.Bars.Live, window => Assert.True(window.IsShown));
        Assert.Single(harness.Bars.Live.Select(window => window.Style).Distinct());
    }

    [Fact]
    public async Task MonitorsThatComeAndGoAreReconciledWithoutTouchingTheOthers()
    {
        await using HostHarness harness = await StartAsync(monitors: StatusBarMonitorSelection.All);
        FakeBarWindow first = harness.Bars.Window;
        harness.Bars.Monitors.Add(Left);
        harness.Bars.RaiseDisplays();
        Assert.Single(harness.Bars.Live);
        ElapseCoalescing(harness);
        Assert.Equal(2, harness.Bars.Live.Count());
        Assert.Single(first.Placed);
        Assert.Equal(1, first.Shows);

        FakeBarWindow second = harness.Bars.Live.Last();
        harness.Bars.Monitors.Remove(Left);
        harness.Bars.RaiseDisplays();
        ElapseCoalescing(harness);
        Assert.True(second.IsClosed);
        Assert.True(second.IsDeactivated);
        Assert.Equal(0, second.Handlers);
        Assert.Same(first, harness.Bars.Window);

        // It returns: a new window, at the same place.
        harness.Bars.Monitors.Add(Left);
        harness.Bars.RaiseDisplays();
        ElapseCoalescing(harness);
        Assert.Equal(2, harness.Bars.Live.Count());
        Assert.Equal(second.Placed, harness.Bars.Live.Last().Placed);
        Assert.Equal(3, harness.Bars.Windows.Count);
    }

    [Fact]
    public async Task ThePrimaryMonitorIsFollowed()
    {
        await using HostHarness harness = await StartAsync(platform: bars => bars.Monitors = [FakeBarPlatform.Primary(), Left]);
        FakeBarWindow first = harness.Bars.Window;
        harness.Bars.Monitors = [FakeBarPlatform.Primary() with { IsPrimary = false }, Left with { IsPrimary = true }];
        harness.Bars.RaiseDisplays();
        ElapseCoalescing(harness);
        Assert.True(first.IsClosed);
        Assert.Equal(new StatusBarRect(-2552, 1147, -8, 1192), harness.Bars.Window.Placed.Single());
    }

    [Fact]
    public async Task ASelectedMonitorThatDisappearsIsNotReplacedByAnother()
    {
        await using HostHarness harness = await StartAsync(monitors: StatusBarMonitorSelection.Selected(Left.Id), platform: bars => bars.Monitors = [FakeBarPlatform.Primary(), Left]);
        Assert.Equal(Left.WorkArea.Left + 8, harness.Bars.Window.Placed.Single().Left);
        harness.Bars.Monitors.Remove(Left);
        for (int i = 0; i < 3; i++)
        {
            harness.Bars.RaiseDisplays();
            ElapseCoalescing(harness);
        }

        Assert.Empty(harness.Bars.Live);
        Assert.Contains("not connected", harness.Bar.Status, StringComparison.Ordinal);
        Assert.Single(harness.Codes, DesktopDiagnosticCode.StatusBarMonitorUnavailable);
        Assert.Equal(StatusBarMonitorSelection.Selected(Left.Id), harness.Bar.Configuration!.Monitors);
        Assert.Equal(0, harness.BarStore.Saves);

        harness.Bars.Monitors.Add(Left);
        harness.Bars.RaiseDisplays();
        ElapseCoalescing(harness);
        Assert.Equal(Left.WorkArea.Left + 8, harness.Bars.Window.Placed.Single().Left);
        Assert.Equal("shown on 1 monitor(s)", harness.Bar.Status);
    }

    [Fact]
    public async Task MonitorsThatReportOneIdentityAreNotGuessed()
    {
        StatusBarMonitor twin = FakeBarPlatform.Primary() with { DeviceName = @"\\.\OTHER", IsPrimary = false, Bounds = new StatusBarRect(1920, 0, 3840, 1080), WorkArea = new StatusBarRect(1920, 0, 3840, 1080) };
        await using HostHarness harness = await StartAsync(monitors: StatusBarMonitorSelection.Selected(twin.Id), platform: bars => bars.Monitors = [FakeBarPlatform.Primary(), twin]);
        Assert.Empty(harness.Bars.Windows);
        Assert.Contains("several monitors", harness.Bar.Status, StringComparison.Ordinal);
        await SaveAsync(harness, harness.Bar.Configuration! with { Monitors = StatusBarMonitorSelection.All });
        Assert.Equal(2, harness.Bars.Live.Count());
    }

    [Fact]
    public async Task BarsAreLimitedAndTheLimitIsReported()
    {
        await using HostHarness harness = await StartAsync(monitors: StatusBarMonitorSelection.All, platform: bars => bars.Monitors = [.. Enumerable.Range(0, 11).Select(i => FakeBarPlatform.Monitor($"M{i:00}", i * 1920, 0, 1920, 1080, primary: i == 0))]);
        Assert.Equal(StatusBarMonitorPolicy.MaxBars, harness.Bars.Live.Count());
        Assert.Equal(Enumerable.Range(0, 8).Select(i => (i * 1920) + 6), harness.Bars.Live.Select(window => window.Placed.Single().Left));
        Assert.Contains("3 more monitor(s)", harness.Bar.Status, StringComparison.Ordinal);
        Assert.Contains(DesktopDiagnosticCode.StatusBarMonitorLimit, harness.Codes);
    }

    [Fact]
    public async Task ChangesOfResolutionScaleOrientationAndTaskbarMoveTheSameWindow()
    {
        await using HostHarness harness = await StartAsync();
        FakeBarWindow window = harness.Bars.Window;
        StatusBarMonitor primary = FakeBarPlatform.Primary();
        foreach ((StatusBarMonitor monitor, StatusBarRect expected) in new[]
        {
            (primary with { Bounds = new(0, 0, 2560, 1440), WorkArea = new(0, 0, 2560, 1400) }, new StatusBarRect(6, 1358, 2554, 1394)),
            (primary with { Bounds = new(0, 0, 2560, 1440), WorkArea = new(0, 0, 2560, 1380), Dpi = 144 }, new StatusBarRect(9, 1317, 2551, 1371)),
            (primary with { Bounds = new(0, 0, 1080, 1920), WorkArea = new(0, 0, 1080, 1880) }, new StatusBarRect(6, 1838, 1074, 1874)),
            (primary with { WorkArea = new(0, 40, 1920, 1080) }, new StatusBarRect(6, 1038, 1914, 1074)),
            (primary with { WorkArea = new(62, 0, 1920, 1080) }, new StatusBarRect(68, 1038, 1914, 1074)),
        })
        {
            harness.Bars.Monitors = [monitor];
            harness.Bars.RaiseDisplays();
            ElapseCoalescing(harness);
            Assert.Equal(expected, window.Placed[^1]);
        }

        Assert.Equal(6, window.Placed.Count);
        Assert.Single(harness.Bars.Windows);
        Assert.Equal(1, window.Shows);
    }

    [Fact]
    public async Task NotificationsAreCoalescedIntoOneEnumeration()
    {
        await using HostHarness harness = await StartAsync();
        int reads = harness.Bars.MonitorReads;
        for (int i = 0; i < 1000; i++)
        {
            harness.Bars.RaiseDisplays();
        }

        Assert.Equal(reads, harness.Bars.MonitorReads);
        Assert.Equal(2, harness.HostTime.ArmedTimers);
        ElapseCoalescing(harness);
        Assert.Equal(reads + 1, harness.Bars.MonitorReads);
        Assert.Equal(1, harness.HostTime.ArmedTimers);

        // Nothing changed: nothing was moved.
        Assert.Single(harness.Bars.Window.Placed);
    }

    [Fact]
    public async Task AFailedEnumerationKeepsTheBarsAndIsReportedOnce()
    {
        await using HostHarness harness = await StartAsync(monitors: StatusBarMonitorSelection.All, platform: bars => bars.Monitors.Add(Left));
        harness.Bars.MonitorsThrow = new System.ComponentModel.Win32Exception(5);
        for (int i = 0; i < 3; i++)
        {
            harness.Bars.RaiseDisplays();
            ElapseCoalescing(harness);
        }

        Assert.Equal(2, harness.Bars.Live.Count(window => window.IsShown));
        Assert.Single(harness.Codes, DesktopDiagnosticCode.StatusBarDisplayFailed);
        harness.Bars.MonitorsThrow = null;
        harness.Bars.Monitors.Remove(Left);
        harness.Bars.RaiseDisplays();
        ElapseCoalescing(harness);
        Assert.Single(harness.Bars.Live);
    }

    // Geometry ------------------------------------------------------------------------------------------------------------

    private const string Unplaced = "kept hidden because their position could not be established";

    [Fact]
    public async Task AWindowResizedByAChangeOfScaleIsPlacedAgainButNeverEndlessly()
    {
        // One placement that fails, then one that does not: shown, at its frame.
        await using HostHarness harness = await StartAsync(platform: bars => bars.Resists = 1);
        Assert.Equal(2, harness.Bars.Window.Placed.Count);
        Assert.Equal(harness.Bars.Window.Placed[0], harness.Bars.Window.Bounds);
        Assert.True(harness.Bars.Window.IsShown);
        Assert.Equal([harness.Bars.Window.Placed[0]], harness.Bars.Window.ShownAt);
        Assert.DoesNotContain(DesktopDiagnosticCode.StatusBarPlacementFailed, harness.Codes);

        // None that succeeds: owned, hidden and inert, and not placed, shown or created again, however often its DPI changes.
        await using HostHarness stubborn = await StartAsync(platform: bars => bars.Resists = int.MaxValue);
        FakeBarWindow window = stubborn.Bars.Window;
        Assert.Equal(StatusBarController.MaxPlacements, window.Placed.Count);
        for (int i = 0; i < 20; i++)
        {
            window.ChangeDpi(new StatusBarRect(0, i, 10, 20));
            ElapseCoalescing(stubborn);
            Assert.False(window.IsShown);
        }

        Assert.Equal(StatusBarController.MaxPlacements, window.Placed.Count);
        Assert.Equal(0, window.Shows);
        Assert.Single(stubborn.Bars.Windows);
        Assert.Single(stubborn.Codes, DesktopDiagnosticCode.StatusBarPlacementFailed);
        Assert.Equal("on, but not shown; 1 window(s) " + Unplaced, stubborn.Bar.Status);
        window.RaiseLate(new BarHostInput());
        window.RaiseLate(new BarWidgetInput(PluginId.Create("a.ps1"), null, WantsMenu: true));
        Assert.Null(window.Menu);

        // A change of the displays is a new reason to try, up to the same bound.
        stubborn.Bars.RaiseDisplays();
        ElapseCoalescing(stubborn);
        Assert.Equal(2 * StatusBarController.MaxPlacements, window.Placed.Count);
        Assert.Equal(0, window.Shows);

        // And when it works then, the same window is shown, at its frame.
        window.Resists = 0;
        stubborn.Bars.RaiseDisplays();
        ElapseCoalescing(stubborn);
        Assert.Same(window, stubborn.Bars.Window);
        Assert.True(window.IsShown);
        Assert.Equal([new StatusBarRect(6, 998, 1914, 1034)], window.ShownAt);
        Assert.Equal("shown on 1 monitor(s)", stubborn.Bar.Status);

        // Reported again when it happens again.
        window.Resists = int.MaxValue;
        stubborn.Bars.Monitors = [FakeBarPlatform.Primary() with { WorkArea = new StatusBarRect(0, 0, 1920, 1000) }];
        stubborn.Bars.RaiseDisplays();
        ElapseCoalescing(stubborn);
        Assert.False(window.IsShown);
        Assert.Equal(2, stubborn.Codes.Count(code => code == DesktopDiagnosticCode.StatusBarPlacementFailed));
    }

    // A bar that was shown and is then moved or resized: input is refused at once, and it is hidden unless it can be put back.
    [Fact]
    public async Task AShownBarThatLosesItsFrameForGoodIsHiddenAndTheOthersStay()
    {
        await using HostHarness harness = await StartAsync(monitors: StatusBarMonitorSelection.All, platform: bars => bars.Monitors.Add(Left));
        FakeBarWindow primary = harness.Bars.Live.First();
        FakeBarWindow left = harness.Bars.Live.Last();
        StatusBarRect frame = primary.Bounds!.Value;

        // Put back.
        primary.OpenWidgetMenu("a.ps1");
        MenuModel menu = primary.Menu!;
        primary.ChangeDpi(new StatusBarRect(0, 0, 99, 99));
        primary.Raise(new BarHostInput());
        Assert.Same(menu, primary.Menu);
        ElapseCoalescing(harness);
        Assert.Equal(frame, primary.Bounds);
        Assert.True(primary.IsShown);
        Assert.Equal(1, primary.Shows);
        Assert.Same(menu, primary.Menu);
        Action<MenuCommand> late = primary.MenuCommand!;

        // Not any more.
        primary.Resists = int.MaxValue;
        primary.ChangeDpi(new StatusBarRect(0, 0, 99, 99));
        ElapseCoalescing(harness);
        Assert.False(primary.IsShown);
        Assert.Null(primary.Menu);
        Assert.True(left.IsShown);
        Assert.Equal("shown on 1 monitor(s); 1 window(s) " + Unplaced, harness.Bar.Status);
        Assert.Equal(StatusBarController.MaxPlacements, primary.Placed.Count);
        late(new HostMenuCommand(HostCommandKind.ShowStatusBarSettings));
        primary.RaiseLate(new BarHostInput());
        Assert.Empty(harness.Bars.Settings);
        Assert.Null(primary.Menu);

        // Its own notifications, and those of the healthy bar, cause nothing more.
        for (int i = 0; i < 20; i++)
        {
            primary.ChangeDpi(new StatusBarRect(0, i, 99, 99));
            left.ChangeDpi(left.Bounds!.Value);
            ElapseCoalescing(harness);
        }

        Assert.Equal(StatusBarController.MaxPlacements, primary.Placed.Count);
        Assert.Single(left.Placed);
        Assert.Equal(2, harness.Bars.Windows.Count);
        left.Raise(new BarHostInput());
        Assert.NotNull(left.Menu);

        // Settings are a genuine reason, too; the frame is right before the bar is shown.
        primary.Resists = 1;
        await SaveAsync(harness, harness.Bar.Configuration! with { Edge = StatusBarEdge.Top });
        Assert.Equal(new StatusBarRect(6, 6, 1914, 42), primary.ShownAt[^1]);
        Assert.True(primary.IsShown);
        Assert.Equal("shown on 2 monitor(s)", harness.Bar.Status);
    }

    [Fact]
    public async Task AWindowWhoseBoundsAreUnavailableIsNotShown()
    {
        await using HostHarness harness = await StartAsync(platform: bars => bars.NoBounds = true);
        FakeBarWindow window = harness.Bars.Window;
        Assert.Equal(0, window.Shows);
        Assert.Equal(StatusBarController.MaxPlacements, window.Placed.Count);
        Assert.Single(harness.Codes, DesktopDiagnosticCode.StatusBarPlacementFailed);
        Assert.Contains(Unplaced, harness.Bar.Status, StringComparison.Ordinal);
        harness.Bars.NoBounds = false;
        harness.Bars.RaiseDisplays();
        ElapseCoalescing(harness);
        Assert.True(window.IsShown);

        // Lost while it is shown.
        harness.Bars.NoBounds = true;
        harness.Bars.RaiseDisplays();
        ElapseCoalescing(harness);
        Assert.False(window.IsShown);
        Assert.False(window.IsClosed);
    }

    // The first showing can move a window to another DPI, and so change its frame.
    [Fact]
    public async Task AFrameChangedByShowingIsCorrectedOrTheWindowHiddenAgain()
    {
        await using HostHarness harness = await StartAsync(platform: bars => bars.ResistsShow = 1);
        FakeBarWindow window = harness.Bars.Window;
        Assert.True(window.IsShown);
        Assert.Equal(1, window.Shows);
        Assert.Equal(2, window.Placed.Count);
        Assert.Equal(window.Placed[0], window.Bounds);

        await using HostHarness stubborn = await StartAsync(monitors: StatusBarMonitorSelection.All, platform: bars => bars.Monitors.Add(Left));
        FakeBarWindow other = stubborn.Bars.Live.Last();
        window = stubborn.Bars.Live.First();
        await SaveAsync(stubborn, stubborn.Bar.Configuration! with { Monitors = StatusBarMonitorSelection.Selected(Left.Id) });
        Assert.True(window.IsClosed);
        stubborn.Bars.ResistsShow = 1;
        stubborn.Bars.Resists = 0;
        await SaveAsync(stubborn, stubborn.Bar.Configuration! with { Monitors = StatusBarMonitorSelection.All });
        window = stubborn.Bars.Live.Last();
        Assert.True(window.IsShown && other.IsShown);

        // It can no longer be corrected: hidden within the bound, and not shown again by a tick or a notification.
        stubborn.Bars.Foreground = Covering(new StatusBarRect(0, 0, 1920, 1080));
        Tick(stubborn);
        Assert.False(window.IsShown);
        int placed = window.Placed.Count;
        int shows = window.Shows;
        window.ResistsShow = int.MaxValue;
        window.Resists = int.MaxValue;
        stubborn.Bars.Foreground = Covering(new StatusBarRect(10, 10, 20, 20));
        Tick(stubborn);
        Assert.Equal(shows + 1, window.Shows);
        Assert.False(window.IsShown);
        Assert.Equal(placed + StatusBarController.MaxPlacements, window.Placed.Count);
        for (int i = 0; i < 10; i++)
        {
            stubborn.Bars.Foreground = Covering(i % 2 == 0 ? new StatusBarRect(0, 0, 1920, 1080) : new StatusBarRect(10, 10, 20, 20));
            Tick(stubborn);
            window.ChangeDpi(new StatusBarRect(0, i, 99, 99));
            ElapseCoalescing(stubborn);
        }

        Assert.Equal(shows + 1, window.Shows);
        Assert.Equal(placed + StatusBarController.MaxPlacements, window.Placed.Count);
        Assert.True(other.IsShown);
        Assert.Contains("1 window(s) " + Unplaced, stubborn.Bar.Status, StringComparison.Ordinal);
    }

    // Hidden for an application in between: fullscreen detection goes on, and shows nothing that is not at its place.
    [Fact]
    public async Task AFullscreenApplicationThatLeavesShowsNoBarWithoutAPlace()
    {
        await using HostHarness harness = await StartAsync();
        FakeBarWindow window = harness.Bars.Window;
        harness.Bars.Foreground = Covering(new StatusBarRect(0, 0, 1920, 1080));
        Tick(harness);
        Assert.Equal("shown on 0 monitor(s), hidden on 1 while an application is fullscreen there", harness.Bar.Status);
        window.Resists = int.MaxValue;
        window.ChangeDpi(new StatusBarRect(0, 0, 99, 99));
        ElapseCoalescing(harness);
        Assert.Contains(Unplaced, harness.Bar.Status, StringComparison.Ordinal);
        harness.Bars.Foreground = Covering(new StatusBarRect(10, 10, 20, 20));
        Tick(harness);
        Assert.Equal(1, window.Shows);
        Assert.False(window.IsShown);

        // It stays hidden, also when it finds its place, while the application is there.
        harness.Bars.Foreground = Covering(new StatusBarRect(0, 0, 1920, 1080));
        Tick(harness);
        window.Resists = 0;
        harness.Bars.RaiseDisplays();
        ElapseCoalescing(harness);
        Assert.False(window.IsShown);
        harness.Bars.Foreground = Covering(new StatusBarRect(10, 10, 20, 20));
        Tick(harness);
        Assert.True(window.IsShown);

        // Moved while it was hidden, and not noticed: put back before it is shown (a violation otherwise).
        harness.Bars.Foreground = Covering(new StatusBarRect(0, 0, 1920, 1080));
        Tick(harness);
        window.Bounds = new StatusBarRect(1, 2, 3, 4);
        harness.Bars.Foreground = Covering(new StatusBarRect(10, 10, 20, 20));
        Tick(harness);
        Assert.Equal(window.Placed[^1], window.ShownAt[^1]);
    }

    // A fullscreen application that comes and goes does not use up the placements of a bar that can be put back each time.
    [Fact]
    public async Task ABarThatCanBePutBackReturnsEveryTime()
    {
        await using HostHarness harness = await StartAsync(platform: bars => bars.ResistsShow = int.MaxValue);
        FakeBarWindow window = harness.Bars.Window;
        for (int i = 0; i < 10; i++)
        {
            Assert.True(window.IsShown);
            harness.Bars.Foreground = Covering(new StatusBarRect(0, 0, 1920, 1080));
            Tick(harness);
            Assert.False(window.IsShown);
            harness.Bars.Foreground = Covering(new StatusBarRect(10, 10, 20, 20));
            Tick(harness);
        }

        Assert.Equal(11, window.Shows);
        Assert.DoesNotContain(DesktopDiagnosticCode.StatusBarPlacementFailed, harness.Codes);
    }

    [Fact]
    public async Task AFailedPlacementIsReportedWithTheSavedSettingsAndInTheStatus()
    {
        await using HostHarness harness = await StartAsync(stored: FakeStatusBarStore.Missing(), platform: bars => bars.Resists = int.MaxValue);
        harness.Host.OnCommand(new HostMenuCommand(HostCommandKind.ShowStatusBarSettings));
        await SaveAsync(harness, BarConfig.With("a.ps1"));
        DesktopDiagnostic saved = harness.Diagnostics.Snapshot().Last(diagnostic => diagnostic.Code == DesktopDiagnosticCode.StatusBarSaved);
        Assert.Equal(DesktopDiagnosticSeverity.Warning, saved.Severity);
        Assert.Contains(Unplaced, saved.Message, StringComparison.Ordinal);
        Assert.Contains(Unplaced, harness.Bar.View!.Report!.Message, StringComparison.Ordinal);
        Assert.Contains(Unplaced, harness.Host.State.StatusBar!.Text, StringComparison.Ordinal);
        Assert.True(harness.BarStore.Stored!.IsEnabled);

        // Reading them again does not make it shown either, and a placement that then succeeds is said, too.
        harness.Bar.Reload();
        await harness.Bar.Ended;
        Assert.Equal(DesktopDiagnosticSeverity.Warning, harness.Diagnostics.Snapshot().Last(diagnostic => diagnostic.Code == DesktopDiagnosticCode.StatusBarReloaded).Severity);
        harness.Bars.Window.Resists = 0;
        await SaveAsync(harness, BarConfig.With("b.ps1"));
        Assert.Equal(DesktopDiagnosticSeverity.Info, harness.Diagnostics.Snapshot().Last(diagnostic => diagnostic.Code == DesktopDiagnosticCode.StatusBarSaved).Severity);
        Assert.Equal("shown on 1 monitor(s)", harness.Bar.Status);

        // Hidden by a fullscreen application is in force all the same.
        harness.Bars.Foreground = Covering(new StatusBarRect(0, 0, 1920, 1080));
        Tick(harness);
        await SaveAsync(harness, BarConfig.With("a.ps1"));
        Assert.Equal(DesktopDiagnosticSeverity.Info, harness.Diagnostics.Snapshot().Last(diagnostic => diagnostic.Code == DesktopDiagnosticCode.StatusBarSaved).Severity);
    }

    // A window that fails is created again when something changed, not for every notification of another bar's window.
    [Theory]
    [InlineData("create")]
    [InlineData("place")]
    [InlineData("show")]
    public async Task NotificationsOfOtherWindowsDoNotRecreateAFailedOne(string step)
    {
        await using HostHarness harness = await StartAsync();
        FakeBarWindow window = harness.Bars.Window;
        harness.Bars.FailCreate = step == "create";
        harness.Bars.FailShow = step == "show";
        harness.Bars.FailPlace = step == "place";
        harness.Bars.Monitors.Add(Left);
        await SaveAsync(harness, harness.Bar.Configuration! with { Monitors = StatusBarMonitorSelection.All });
        int created = harness.Bars.Windows.Count;
        for (int i = 0; i < 20; i++)
        {
            window.ChangeDpi(window.Bounds!.Value);
            ElapseCoalescing(harness);
        }

        Assert.Equal(created, harness.Bars.Windows.Count);
        Assert.Same(window, harness.Bars.Window);
        Assert.True(window.IsShown);

        // Monitors that changed are a reason, also when only a window told.
        harness.Bars.ClearFailures();
        harness.Bars.Monitors[1] = Left with { Dpi = 144 };
        window.ChangeDpi(window.Bounds!.Value);
        ElapseCoalescing(harness);
        Assert.Equal(2, harness.Bars.Live.Count(item => item.IsShown));
    }

    [Fact]
    public async Task AMisplacedWindowThatCannotBeHiddenIsClosedOrStaysOwnedAndInert()
    {
        await using HostHarness harness = await StartAsync();
        FakeBarWindow window = harness.Bars.Window;
        window.Resists = int.MaxValue;
        harness.Bars.FailHide = harness.Bars.FailClose = true;
        window.ChangeDpi(new StatusBarRect(0, 0, 99, 99));
        ElapseCoalescing(harness);
        Assert.True(window.IsDeactivated);
        Assert.Single(harness.Bar.RetiringKeys);
        Assert.Contains(DesktopDiagnosticCode.StatusBarCloseFailed, harness.Codes);
        for (int i = 0; i < 5; i++)
        {
            harness.Bars.RaiseDisplays();
            ElapseCoalescing(harness);
        }

        Assert.Single(harness.Bars.Windows);
        harness.Bars.ClearFailures();
        harness.Bars.RaiseDisplays();
        ElapseCoalescing(harness);
        Assert.True(window.IsClosed);
        Assert.True(harness.Bars.Window.IsShown);
    }

    [Fact]
    public async Task ADpiChangeWhilePlacingDoesNotRecurse()
    {
        await using HostHarness harness = await StartAsync(platform: bars => bars.Resists = 1);

        // The notification raised from inside Place asked for nothing: only the fullscreen timer is armed.
        Assert.Equal(1, harness.HostTime.ArmedTimers);
        FakeBarWindow window = harness.Bars.Window;
        StatusBarRect frame = window.Placed[0];
        window.ChangeDpi(new StatusBarRect(1, 2, 3, 4));
        Assert.Equal(2, harness.HostTime.ArmedTimers);
        ElapseCoalescing(harness);
        Assert.Equal(frame, window.Bounds);
    }

    [Fact]
    public async Task AProcessThatIsNotPerMonitorAwareIsReported()
    {
        await using HostHarness harness = await StartAsync(platform: bars => bars.IsPerMonitorAware = false);
        Assert.Single(harness.Bars.Live);
        Assert.Single(harness.Codes, DesktopDiagnosticCode.StatusBarDpiUnaware);
    }

    // Below 20 x 20 units, TrayWisp's own control has no room: no window, rather than a meaningless one of some pixels.
    [Theory]
    [InlineData(48, 1, 1)]
    [InlineData(96, 19, 1000)]
    [InlineData(96, 1000, 19)]
    [InlineData(192, 39, 1000)]
    [InlineData(192, 1000, 39)]
    public async Task AMonitorTooSmallForAnyBarHasNone(int dpi, int width, int height)
    {
        await using HostHarness harness = await StartAsync(platform: bars => bars.Monitors = [FakeBarPlatform.Primary() with { Dpi = dpi, WorkArea = new StatusBarRect(0, 0, width, height) }]);
        Assert.Empty(harness.Bars.Windows);
        Assert.Equal("on, but not shown; 1 window(s) not shown", harness.Bar.Status);
        Assert.Single(harness.Codes, DesktopDiagnosticCode.StatusBarPlacementFailed);

        // The tray offers everything, also the settings.
        Assert.NotNull(HostHarness.Find(harness.Shell.Host.OpenMenu().Entries, "Status bar settings\u2026")!.Command);
    }

    [Fact]
    public async Task ABarReturnsWhenItsWorkAreaBecomesLargeEnough()
    {
        await using HostHarness harness = await StartAsync();
        FakeBarWindow first = harness.Bars.Window;
        first.Raise(new BarHostInput());
        Action<MenuCommand> late = first.MenuCommand!;
        harness.Bars.Monitors = [FakeBarPlatform.Primary() with { WorkArea = new StatusBarRect(0, 0, 19, 1040) }];
        harness.Bars.RaiseDisplays();
        ElapseCoalescing(harness);
        Assert.True(first.IsClosed);
        Assert.Empty(harness.Bars.Live);
        Assert.False(harness.Bar.IsMenuOpen);
        late(new HostMenuCommand(HostCommandKind.ShowStatusBarSettings));
        Assert.Empty(harness.Bars.Settings);

        // The smallest one, then the ordinary one, in the same window.
        harness.Bars.Monitors = [FakeBarPlatform.Primary() with { WorkArea = new StatusBarRect(0, 0, 20, 20) }];
        harness.Bars.RaiseDisplays();
        ElapseCoalescing(harness);
        Assert.Equal(new StatusBarRect(0, 0, 20, 20), harness.Bars.Window.ShownAt[^1]);
        harness.Bars.Monitors = [FakeBarPlatform.Primary()];
        harness.Bars.RaiseDisplays();
        ElapseCoalescing(harness);
        Assert.Equal(new StatusBarRect(6, 998, 1914, 1034), harness.Bars.Window.Bounds);
        Assert.Equal(2, harness.Bars.Windows.Count);
        Assert.Equal("shown on 1 monitor(s)", harness.Bar.Status);
    }

    // Ownership -----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task EnablingAndDisablingRepeatedlyLeavesNothingBehind()
    {
        await using HostHarness harness = await StartAsync(monitors: StatusBarMonitorSelection.All, platform: bars => bars.Monitors.Add(Left));
        for (int i = 0; i < 10; i++)
        {
            await SaveAsync(harness, harness.Bar.Configuration! with { IsEnabled = false });
            Assert.Empty(harness.Bars.Live);
            Assert.Equal(0, harness.HostTime.ArmedTimers);
            Assert.False(harness.Bars.Notifying);
            Assert.False(harness.Bar.IsObservingForeground);
            Assert.Equal("off", harness.Bar.Status);
            await SaveAsync(harness, harness.Bar.Configuration! with { IsEnabled = true });
            Assert.Equal(2, harness.Bars.Live.Count());
            Assert.True(harness.Bars.Notifying);
            Assert.True(harness.Bar.IsObservingForeground);
        }

        Assert.Equal(22, harness.Bars.Windows.Count);
        Assert.All(harness.Bars.Windows.Where(window => window.IsClosed), window => Assert.Equal(0, window.Handlers));
        Assert.Equal(1, harness.Bars.DisplayHandlers);
    }

    [Fact]
    public async Task AWindowThatCannotBeClosedStaysOwnedInertAndUnreplaced()
    {
        await using HostHarness harness = await StartAsync();
        FakeBarWindow window = harness.Bars.Window;
        harness.Bars.FailClose = true;
        await SaveAsync(harness, harness.Bar.Configuration! with { IsEnabled = false });
        Assert.False(window.IsClosed);
        Assert.True(window.IsDeactivated);
        Assert.Single(harness.Bar.RetiringKeys);
        Assert.Empty(harness.Bar.ShownKeys);
        Assert.Contains("could not be closed", harness.Bar.Status, StringComparison.Ordinal);

        // Enabled again while the first one still exists: no second window on its monitor, and the failure is reported once.
        await SaveAsync(harness, harness.Bar.Configuration! with { IsEnabled = true });
        harness.Bars.RaiseDisplays();
        ElapseCoalescing(harness);
        Assert.Single(harness.Bars.Windows);
        Assert.Single(harness.Codes, DesktopDiagnosticCode.StatusBarCloseFailed);
        Assert.Contains("on, but not shown", harness.Bar.Status, StringComparison.Ordinal);
        window.RaiseLate(new BarHostInput());
        Assert.Null(window.Menu);

        harness.Bars.FailClose = false;
        harness.Bars.RaiseDisplays();
        ElapseCoalescing(harness);
        Assert.True(window.IsClosed);
        Assert.Empty(harness.Bar.RetiringKeys);
        Assert.NotSame(window, harness.Bars.Window);
        Assert.True(harness.Bars.Window.IsShown);
    }

    [Fact]
    public async Task WindowsThatCannotBeClosedCountAgainstTheLimit()
    {
        await using HostHarness harness = await StartAsync(monitors: StatusBarMonitorSelection.All, platform: bars => bars.Monitors = [.. Enumerable.Range(0, 8).Select(i => FakeBarPlatform.Monitor($"M{i}", i * 1920, 0, 1920, 1080, primary: i == 0))]);
        harness.Bars.FailClose = true;
        harness.Bars.Monitors = [.. Enumerable.Range(0, 8).Select(i => FakeBarPlatform.Monitor($"N{i}", i * 1920, 0, 1920, 1080, primary: i == 0))];
        harness.Bars.RaiseDisplays();
        ElapseCoalescing(harness);
        Assert.Equal(8, harness.Bars.Windows.Count);
        harness.Bars.FailClose = false;
        harness.Bars.RaiseDisplays();
        ElapseCoalescing(harness);
        Assert.Equal(8, harness.Bars.Live.Count());
        Assert.Equal(16, harness.Bars.Windows.Count);
    }

    public static TheoryData<string> Failures { get; } = ["create", "place", "apply", "show"];

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task APartlyInitializedWindowIsClosedReportedOnceAndTriedAgain(string step)
    {
        await using HostHarness harness = await StartAsync(platform: bars =>
        {
            bars.FailCreate = step == "create";
            bars.FailPlace = step == "place";
            bars.FailApply = step == "apply";
            bars.FailShow = step == "show";
        });
        for (int i = 0; i < 3; i++)
        {
            harness.Bars.RaiseDisplays();
            ElapseCoalescing(harness);
        }

        Assert.Empty(harness.Bars.Live);
        Assert.Empty(harness.Bar.ShownKeys);
        Assert.All(harness.Bars.Windows, window => Assert.Equal(0, window.Handlers));
        Assert.Single(harness.Codes, DesktopDiagnosticCode.StatusBarWindowFailed);
        Assert.Contains("1 window(s) not shown", harness.Bar.Status, StringComparison.Ordinal);
        Assert.False(harness.Bar.IsObservingForeground);

        // Plugins are not affected, and nothing crashed.
        harness.Bars.ClearFailures();
        harness.Bars.RaiseDisplays();
        ElapseCoalescing(harness);
        Assert.True(harness.Bars.Window.IsShown);
    }

    [Fact]
    public async Task APartlyInitializedWindowThatCannotBeClosedEitherIsNotDuplicated()
    {
        await using HostHarness harness = await StartAsync(platform: bars => bars.FailShow = bars.FailClose = true);
        harness.Bars.RaiseDisplays();
        ElapseCoalescing(harness);
        Assert.Single(harness.Bars.Windows);
        Assert.Single(harness.Bar.RetiringKeys);
        Assert.True(harness.Bars.Windows[0].IsDeactivated);
    }

    [Fact]
    public async Task OneMonitorsFailureDoesNotAffectTheOthers()
    {
        await using HostHarness harness = await StartAsync(monitors: StatusBarMonitorSelection.All, platform: bars => bars.Monitors.Add(Left));
        FakeBarWindow[] windows = [.. harness.Bars.Live];
        windows[0].CloseItself();
        Assert.Single(harness.Bar.ShownKeys);
        Assert.True(windows[1].IsShown);

        // Not recreated by a snapshot, but by the next reconciliation.
        await harness.AdvanceAsync(TimeSpan.FromMinutes(1));
        Assert.Single(harness.Bars.Live);
        harness.Bars.RaiseDisplays();
        ElapseCoalescing(harness);
        Assert.Equal(2, harness.Bars.Live.Count());
        Assert.False(harness.Host.State.IsStopping);
    }

    [Fact]
    public async Task AWindowThatCannotBeUpdatedIsClosedRatherThanShowingOldOutput()
    {
        await using HostHarness harness = await StartAsync();
        harness.Ops.Add("a.ps1");
        harness.Ops.Approve("a.ps1");
        await harness.Scheduling.RescanAsync();
        await harness.PublishAsync("a.ps1", "14:05\n");
        FakeBarWindow window = harness.Bars.Window;
        harness.Bars.FailApply = true;
        harness.Scheduling.Scheduler.SetEnabled(PluginId.Create("a.ps1"), enabled: false);
        await harness.SettleAsync();
        Assert.True(window.IsClosed);
        Assert.True(window.IsDeactivated);
        Assert.Contains(DesktopDiagnosticCode.StatusBarWindowFailed, harness.Codes);
    }

    [Fact]
    public async Task AnExplorerRestartKeepsTheWindowsAndChecksTheirFrames()
    {
        await using HostHarness harness = await StartAsync();
        FakeBarWindow window = harness.Bars.Window;
        harness.Bars.Monitors = [FakeBarPlatform.Primary() with { WorkArea = new StatusBarRect(0, 0, 1920, 1032) }];
        harness.Shell.RaiseRestart();
        Assert.Contains(DesktopDiagnosticCode.NotificationAreaRestarted, harness.Codes);
        ElapseCoalescing(harness);
        Assert.Same(window, harness.Bars.Window);
        Assert.Equal(new StatusBarRect(6, 990, 1914, 1026), window.Placed[^1]);
        Assert.Equal(0, harness.Ops.EngineCalls);
        Assert.Equal(1, window.Shows);
    }

    [Fact]
    public async Task NotificationsThatCannotBeFollowedAreReportedAndTriedAgain()
    {
        await using HostHarness harness = await StartAsync(platform: bars => bars.FailStart = true);
        Assert.Single(harness.Bars.Live);
        Assert.Single(harness.Codes, DesktopDiagnosticCode.StatusBarDisplayFailed);
        harness.Bars.FailStart = false;
        await SaveAsync(harness, harness.Bar.Configuration! with { Edge = StatusBarEdge.Top });
        Assert.True(harness.Bars.Notifying);

        // The same the other way round.
        harness.Bars.FailStop = true;
        await SaveAsync(harness, harness.Bar.Configuration! with { IsEnabled = false });
        Assert.True(harness.Bars.Notifying);
        harness.Bars.FailStop = false;
        await SaveAsync(harness, harness.Bar.Configuration! with { Edge = StatusBarEdge.Bottom });
        Assert.False(harness.Bars.Notifying);
        Assert.Equal(1, harness.Bars.Starts);
    }

    // Fullscreen ----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task AFullscreenApplicationHidesOnlyItsMonitorsBarUntilItLeaves()
    {
        await using HostHarness harness = await StartAsync(monitors: StatusBarMonitorSelection.All, platform: bars => bars.Monitors.Add(Left));
        FakeBarWindow primary = harness.Bars.Live.First();
        FakeBarWindow left = harness.Bars.Live.Last();
        harness.Bars.Foreground = Covering(new StatusBarRect(0, 0, 1920, 1080));
        Tick(harness);
        Assert.False(primary.IsShown);
        Assert.True(left.IsShown);
        Assert.Contains("hidden on 1", harness.Bar.Status, StringComparison.Ordinal);

        // Another application on the other monitor, then a window, then nothing.
        harness.Bars.Foreground = Covering(Left.Bounds);
        Tick(harness);
        Assert.True(primary.IsShown);
        Assert.False(left.IsShown);
        harness.Bars.Foreground = Covering(new StatusBarRect(100, 100, 500, 500));
        Tick(harness);
        Assert.True(left.IsShown);
        Assert.Equal((2, 2), (primary.Shows, left.Shows));
        Assert.Equal(2, harness.Bars.Windows.Count);
    }

    [Fact]
    public async Task AnUnknownForegroundAndTrayWispsOwnWindowsChangeNothing()
    {
        await using HostHarness harness = await StartAsync();
        harness.Bars.Foreground = Covering(new StatusBarRect(0, 0, 1920, 1080));
        Tick(harness);
        Assert.False(harness.Bars.Window.IsShown);
        harness.Bars.Foreground = null;
        Tick(harness);
        Assert.False(harness.Bars.Window.IsShown);
        harness.Bars.Foreground = new StatusBarForeground(default, true, false, false, IsOwn: true);
        Tick(harness);
        Assert.False(harness.Bars.Window.IsShown);
        harness.Bars.ForegroundThrows = new InvalidOperationException();
        Tick(harness);
        Tick(harness);
        Assert.False(harness.Bars.Window.IsShown);
        Assert.Single(harness.Codes, DesktopDiagnosticCode.StatusBarForegroundFailed);
        harness.Bars.ForegroundThrows = null;

        // The desktop and an ordinary maximized window are not fullscreen applications.
        harness.Bars.Foreground = Covering(new StatusBarRect(0, 0, 1920, 1080)) with { IsShell = true };
        Tick(harness);
        Assert.True(harness.Bars.Window.IsShown);
        harness.Bars.Foreground = Covering(new StatusBarRect(-8, -8, 1928, 1088)) with { IsFramedMaximized = true };
        Tick(harness);
        Assert.True(harness.Bars.Window.IsShown);
    }

    [Fact]
    public async Task ABarThatAppearsOnAMonitorWithAFullscreenApplicationIsNotShownOverIt()
    {
        await using HostHarness harness = await StartAsync(platform: bars => bars.Foreground = Covering(new StatusBarRect(0, 0, 1920, 1080)));
        Assert.Equal(0, harness.Bars.Window.Shows);

        // The displays change meanwhile: still hidden, at the new frame.
        harness.Bars.Monitors = [FakeBarPlatform.Primary() with { Bounds = new(0, 0, 1280, 720), WorkArea = new(0, 0, 1280, 680) }];
        harness.Bars.Foreground = Covering(new StatusBarRect(0, 0, 1280, 720));
        harness.Bars.RaiseDisplays();
        ElapseCoalescing(harness);
        Assert.Equal(0, harness.Bars.Window.Shows);
        Assert.Equal(new StatusBarRect(6, 638, 1274, 674), harness.Bars.Window.Bounds);
        harness.Bars.Foreground = Covering(new StatusBarRect(10, 10, 50, 50));
        Tick(harness);
        Assert.True(harness.Bars.Window.IsShown);
    }

    [Fact]
    public async Task TheForegroundIsObservedOncePerIntervalAndOnlyForBarsOnTop()
    {
        await using HostHarness harness = await StartAsync();
        int reads = harness.Bars.ForegroundReads;

        // The UI thread is busy: ticks are not queued up.
        for (int i = 0; i < 10; i++)
        {
            harness.HostTime.FireNext();
        }

        Assert.Equal(1, harness.Dispatcher.Pending);
        harness.Dispatcher.RunAll();
        Assert.Equal(reads + 1, harness.Bars.ForegroundReads);

        harness.Bars.Foreground = Covering(new StatusBarRect(0, 0, 1920, 1080));
        Tick(harness);
        Assert.False(harness.Bars.Window.IsShown);
        await SaveAsync(harness, harness.Bar.Configuration! with { AlwaysOnTop = false });
        Assert.True(harness.Bars.Window.IsShown);
        Assert.False(harness.Bars.Window.OnTop);
        Assert.False(harness.Bar.IsObservingForeground);
        Assert.Equal(0, harness.HostTime.ArmedTimers);
    }

    [Fact]
    public async Task AWindowThatCannotBeHiddenIsClosed()
    {
        await using HostHarness harness = await StartAsync();
        harness.Bars.Foreground = Covering(new StatusBarRect(0, 0, 1920, 1080));
        harness.Bars.FailHide = true;
        Tick(harness);
        Assert.Empty(harness.Bars.Live);
        Assert.Contains(DesktopDiagnosticCode.StatusBarWindowFailed, harness.Codes);
    }

    // Settings ------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task SettingsApplyOnlyOnceTheyAreStored()
    {
        await using HostHarness harness = await StartAsync();
        harness.BarStore.ResultGate = new Gate();
        harness.Bar.Save(harness.Bar.Configuration! with { Edge = StatusBarEdge.Top }, harness.Bar.Revision!);
        await harness.BarStore.ResultGate.Entered;
        Assert.Single(harness.Bars.Window.Placed);
        Assert.Equal(StatusBarEdge.Bottom, harness.Bar.Configuration!.Edge);
        Assert.True(harness.Bar.IsBusy);
        Assert.False(harness.Bar.Save(harness.Bar.Configuration!, harness.Bar.Revision!));
        Assert.Contains(DesktopDiagnosticCode.StatusBarRejected, harness.Codes);
        harness.BarStore.ResultGate.Release();
        await harness.Bar.Ended;
        Assert.Equal(new StatusBarRect(6, 6, 1914, 42), harness.Bars.Window.Bounds);
        Assert.Equal(harness.BarStore.Stored, harness.Bar.Configuration);
    }

    [Theory]
    [InlineData(StatusBarWriteStatus.Unavailable, DesktopDiagnosticCode.StatusBarNotSaved)]
    [InlineData(StatusBarWriteStatus.Rejected, DesktopDiagnosticCode.StatusBarNotSaved)]
    public async Task AFailedSaveChangesNothing(StatusBarWriteStatus status, object expected)
    {
        await using HostHarness harness = await StartAsync();
        harness.BarStore.SaveFails = status;
        await SaveAsync(harness, harness.Bar.Configuration! with { Edge = StatusBarEdge.Top });
        Assert.Contains((DesktopDiagnosticCode)expected, harness.Codes);
        Assert.DoesNotContain(DesktopDiagnosticCode.StatusBarSaved, harness.Codes);
        Assert.Equal(StatusBarEdge.Bottom, harness.Bar.Configuration!.Edge);
        Assert.Single(harness.Bars.Window.Placed);
        Assert.Contains(harness.Shell.Notifications, notification => notification.Text.Contains("Not saved", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnExternalChangeIsAConflictAndNotOverwritten()
    {
        await using HostHarness harness = await StartAsync();
        StatusBarConfiguration external = BarConfig.With("b.ps1");
        harness.BarStore.Stored = external;
        await SaveAsync(harness, harness.Bar.Configuration! with { Edge = StatusBarEdge.Top });
        Assert.Contains(DesktopDiagnosticCode.StatusBarConflict, harness.Codes);
        Assert.Equal(external, harness.BarStore.Stored);
        Assert.Equal(StatusBarEdge.Bottom, harness.Bar.Configuration!.Edge);
        harness.Bar.Reload();
        await harness.Bar.Ended;
        Assert.Equal(external, harness.Bar.Configuration);
        Assert.Equal([PluginId.Create("b.ps1")], harness.Bars.Window.View.Left.Select(widget => widget.Id));
    }

    [Fact]
    public async Task AnUnexpectedFailureIsNeverReportedAsSaved()
    {
        await using HostHarness harness = await StartAsync();
        harness.BarStore.SaveThrows = () => new NotSupportedException("secret text");
        await SaveAsync(harness, harness.Bar.Configuration! with { Edge = StatusBarEdge.Top });
        Assert.Contains(DesktopDiagnosticCode.StatusBarSaveFailed, harness.Codes);
        Assert.DoesNotContain(DesktopDiagnosticCode.StatusBarSaved, harness.Codes);
        Assert.DoesNotContain(harness.Diagnostics.Snapshot(), diagnostic => diagnostic.Message.Contains("secret", StringComparison.Ordinal));
        Assert.False(harness.Bar.IsBusy);
    }

    [Fact]
    public async Task UnacceptableSettingsReachNeitherTheStoreNorTheWindows()
    {
        await using HostHarness harness = await StartAsync();
        Assert.False(harness.Bar.Save(harness.Bar.Configuration! with { Appearance = new StatusBarAppearance { Height = 2 } }, harness.Bar.Revision!));
        Assert.Equal(0, harness.BarStore.Saves);
        Assert.Contains(DesktopDiagnosticCode.StatusBarRejected, harness.Codes);
    }

    [Fact]
    public async Task SavedIsNotTheSameAsShown()
    {
        await using HostHarness harness = await StartAsync(stored: FakeStatusBarStore.Missing());
        harness.Bars.FailCreate = true;
        await SaveAsync(harness, BarConfig.With("a.ps1"));
        DesktopDiagnostic saved = harness.Diagnostics.Snapshot().Last(diagnostic => diagnostic.Code == DesktopDiagnosticCode.StatusBarSaved);
        Assert.Equal(DesktopDiagnosticSeverity.Warning, saved.Severity);
        Assert.Contains("not shown", saved.Message, StringComparison.Ordinal);
        Assert.True(harness.BarStore.Stored!.IsEnabled);
        Assert.Contains(harness.Shell.Notifications, notification => notification.Kind == NotificationKind.Warning);

        harness.Bars.FailCreate = false;
        await SaveAsync(harness, BarConfig.With("b.ps1"));
        saved = harness.Diagnostics.Snapshot().Last(diagnostic => diagnostic.Code == DesktopDiagnosticCode.StatusBarSaved);
        Assert.Equal(DesktopDiagnosticSeverity.Info, saved.Severity);
    }

    [Fact]
    public async Task ANewLookOrLayoutChangesTheSameWindows()
    {
        await using HostHarness harness = await StartAsync();
        FakeBarWindow window = harness.Bars.Window;
        await SaveAsync(harness, BarConfig.With("b.ps1||c.ps1") with { Appearance = new StatusBarAppearance { Height = 60, Theme = StatusBarTheme.Light, FontFamily = "Consolas" } });
        Assert.Same(window, harness.Bars.Window);
        Assert.Equal(60, window.Bounds!.Value.Height);
        Assert.Equal(("Consolas", false), (window.Style!.FontFamily, window.Style.IsDark));
        Assert.Equal(["b.ps1", "c.ps1"], window.View.All.Select(widget => widget.Id.Value));
    }

    [Fact]
    public async Task TheAppearanceFollowsTheSystemWithoutReadingMonitors()
    {
        await using HostHarness harness = await StartAsync();
        int reads = harness.Bars.MonitorReads;
        Assert.True(harness.Bars.Window.Style!.IsDark);
        harness.Bars.Theme = Ui.ThemeKind.Light;
        harness.Bars.Fonts = [];
        int applied = harness.Bars.Window.Views.Count;
        for (int i = 0; i < 100; i++)
        {
            harness.Bars.RaiseAppearance();
        }

        Assert.True(harness.Bars.Window.Style!.IsDark);
        ElapseCoalescing(harness);
        Assert.False(harness.Bars.Window.Style!.IsDark);
        Assert.Equal(applied + 1, harness.Bars.Window.Views.Count);
        Assert.Equal(reads, harness.Bars.MonitorReads);
        Assert.Single(harness.Bars.Window.Placed);
    }
}
