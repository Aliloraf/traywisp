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

// Clicks and menus of the bar, through the one action coordinator the tray uses too. Every handoff and launch is recorded by
// fakes, so "nothing happened" is observed directly.
public sealed class StatusBarInteractionTests
{
    private const string Titles =
        "Refresh | refresh=true\n"
        + "Link | href=https://example.com/a%20b?q=%0A refresh=true\n"
        + "Program | shell=\"C:\\Tools\\tool.exe\" param1=\"\" param2=\"a b\" param3=\"x & y\"\n"
        + "Plain\n"
        + "Off | disabled=true refresh=true\n"
        + "Terminal | shell=\"C:\\Tools\\tool.exe\" terminal=true\n"
        + "---\n"
        + "Item | refresh=true\n"
        + "Sub\n"
        + "--Nested | href=https://example.com/nested\n";

    private static PluginId Id(string value) => PluginId.Create(value);

    private static async Task<HostHarness> PublishedAsync(string layout = "a.ps1", StatusBarMonitorSelection? monitors = null, params string[] others)
    {
        var harness = new HostHarness(statusBar: BarConfig.Loaded(layout, monitors));
        if (monitors is not null)
        {
            harness.Bars.Monitors.Add(FakeBarPlatform.Monitor("L", -1920, 0, 1920, 1080));
        }

        await harness.StartAsync(["a.ps1", .. others]);
        await harness.PublishAsync("a.ps1", Titles);
        return harness;
    }

    [Fact]
    public async Task AnActionableTitleActivatesExactlyItsAction()
    {
        await using HostHarness harness = await PublishedAsync();
        harness.Bars.Window.Click("a.ps1", 1);
        Assert.Contains(("URL", "https://example.com/a%20b?q=%0A"), harness.Ui.LastConfirmation.Fields);
        Assert.Contains(("Plugin", "a.ps1"), harness.Ui.LastConfirmation.Fields);
        Assert.Empty(harness.Urls.Opened);
        harness.Ui.Answer(true);
        await harness.CompleteActionAsync();
        Assert.Equal(["https://example.com/a%20b?q=%0A"], harness.Urls.Opened);
        Assert.Null(harness.Bars.Window.Menu);

        await harness.AdvanceAsync(PluginSchedulingPolicy.MinimumRelaunchDelay);
        Assert.Equal(2, harness.Ops.Launches("a.ps1"));
    }

    [Fact]
    public async Task AProgramTitleKeepsItsExactArgumentBoundaries()
    {
        await using HostHarness harness = await PublishedAsync();
        harness.Bars.Window.Click("a.ps1", 2);
        Assert.Equal(["", "a b", "x & y"], harness.Ui.LastConfirmation.Arguments);
        harness.Ui.Answer(true);
        for (int i = 0; i < 1000 && harness.Ops.ActiveCommands.Count == 0; i++)
        {
            await Task.Delay(1, HostHarness.Token);
        }

        FakeCommand command = Assert.Single(harness.Ops.ActiveCommands);
        Assert.Equal(["", "a b", "x & y"], command.Action.Arguments);
        Assert.Equal(harness.Ops.ApprovalOf("a.ps1"), command.Approval);

        // It holds the plugin and a slot, as from the tray.
        Assert.Equal(1, harness.Scheduling.Snapshot.ActiveRuns);
        command.Complete(CommandActionStatus.Succeeded);
        await harness.CompleteActionAsync();
    }

    [Fact]
    public async Task ATitleWithoutAnActionOpensThePluginsMenu()
    {
        await using HostHarness harness = await PublishedAsync();
        foreach (int segment in new[] { 3, 4, 5 })
        {
            harness.Bars.Window.Click("a.ps1", segment);
            MenuModel menu = harness.Bars.Window.Menu!;
            Assert.Equal(BarAnchor.Widget(Id("a.ps1")), harness.Bars.Window.MenuAnchor);
            Assert.Equal("Plugin: a.ps1", menu.Entries[0].Text);
            Assert.NotNull(HostHarness.Find(menu.Entries, "Nested"));
            harness.Bars.Window.EndMenu();
        }

        await harness.AdvanceAsync(TimeSpan.FromMinutes(1));
        Assert.False(harness.Host.Actions.IsBusy);
        Assert.Empty(harness.Ui.Confirmations);
        Assert.Equal(1, harness.Ops.Launches("a.ps1"));
        Assert.False(harness.Bars.Window.Widget("a.ps1").Segments[4].IsEnabled);
        Assert.Null(harness.Bars.Window.Widget("a.ps1").Segments[4].Binding);
        Assert.Contains("terminal=true", harness.Bars.Window.Widget("a.ps1").Segments[5].ToolTip, StringComparison.Ordinal);
    }

    // A disabled segment never acts, whatever it carries.
    [Fact]
    public async Task ADisabledSegmentNeverActs()
    {
        await using HostHarness harness = await PublishedAsync();
        BarSegment refresh = harness.Bars.Window.Widget("a.ps1").Segments[0];
        harness.Bars.Window.Raise(new BarWidgetInput(Id("a.ps1"), refresh with { IsEnabled = false }, WantsMenu: false));
        Assert.NotNull(harness.Bars.Window.Menu);
        Assert.False(harness.Host.Actions.IsBusy);

        // Nor one that belongs to another plugin's widget.
        harness.Bars.Window.Raise(new BarWidgetInput(Id("b.ps1"), refresh, WantsMenu: false));
        Assert.False(harness.Host.Actions.IsBusy);
        await harness.AdvanceAsync(TimeSpan.FromMinutes(1));
        Assert.Equal(1, harness.Ops.Launches("a.ps1"));
    }

    [Fact]
    public async Task ARightClickOpensTheMenuAlsoOfAnActionableTitle()
    {
        await using HostHarness harness = await PublishedAsync();
        harness.Bars.Window.OpenWidgetMenu("a.ps1");
        MenuEntry nested = HostHarness.Find(harness.Bars.Window.Menu!.Entries, "Nested")!;
        harness.Bars.Window.ClickMenu(nested);
        Assert.Contains(("URL", "https://example.com/nested"), harness.Ui.LastConfirmation.Fields);
        harness.Ui.Answer(false);
        await harness.CompleteActionAsync();
        Assert.Empty(harness.Urls.Opened);
    }

    [Fact]
    public async Task APressedTitleActsOnWhatWasPressedOrNotAtAll()
    {
        await using HostHarness harness = await PublishedAsync();
        BarSegment pressed = harness.Bars.Window.Widget("a.ps1").Segments[2];

        // The same text with other arguments is shown when the button is released.
        await harness.PublishAsync("a.ps1", Titles.Replace("a b", "evil", StringComparison.Ordinal));
        BarSegment current = harness.Bars.Window.Widget("a.ps1").Segments[2];
        Assert.Equal(pressed.Text, current.Text);
        harness.Bars.Window.Raise(new BarWidgetInput(Id("a.ps1"), pressed, WantsMenu: false));
        await harness.CompleteActionAsync();
        Assert.Empty(harness.Ui.Confirmations);
        Assert.Equal(0, harness.Ops.CommandEngineCalls);
        Assert.Contains(DesktopDiagnosticCode.ActionStale, harness.Codes);
    }

    [Fact]
    public async Task AStaleMenuActsOnNothing()
    {
        await using HostHarness harness = await PublishedAsync();
        harness.Bars.Window.OpenWidgetMenu("a.ps1");
        MenuModel menu = harness.Bars.Window.Menu!;

        // A newer run under the same approval leaves the menu open, with entries of the old run.
        await harness.PublishAsync("a.ps1", Titles);
        Assert.Same(menu, harness.Bars.Window.Menu);
        harness.Bars.Window.ClickMenu(HostHarness.Find(menu.Entries, "Item")!);
        await harness.CompleteActionAsync();
        await harness.AdvanceAsync(TimeSpan.FromMinutes(1));
        Assert.Equal(2, harness.Ops.Launches("a.ps1"));
        Assert.Contains(DesktopDiagnosticCode.ActionStale, harness.Codes);
    }

    [Theory]
    [InlineData("revoke")]
    [InlineData("disable")]
    [InlineData("remove")]
    [InlineData("reapprove")]
    public async Task AMenuClosesWhenItsOutputIsWithdrawnAndLateClicksDoNothing(string change)
    {
        await using HostHarness harness = await PublishedAsync();
        FakeBarWindow window = harness.Bars.Window;
        window.OpenWidgetMenu("a.ps1");
        Assert.True(harness.Bar.IsMenuOpen);
        MenuEntry item = HostHarness.Find(window.Menu!.Entries, "Item")!;
        MenuEntry nested = HostHarness.Find(window.Menu!.Entries, "Nested")!;
        Action<MenuCommand> late = window.MenuCommand!;
        switch (change)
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
            default:
                harness.Ops.Revoke("a.ps1");
                harness.Ops.Approve("a.ps1");
                harness.Scheduling.Scheduler.RequestReconciliation();
                break;
        }

        await harness.SettleAsync();
        Assert.Null(window.Menu);
        Assert.False(harness.Bar.IsMenuOpen);
        late(item.Command!);
        await harness.CompleteActionAsync();
        late(nested.Command!);
        await harness.CompleteActionAsync();
        await harness.AdvanceAsync(TimeSpan.FromMinutes(1));
        Assert.Empty(harness.Ui.Confirmations);
        Assert.Empty(harness.Urls.Opened);
        Assert.Equal(1, harness.Ops.Launches("a.ps1"));
    }

    // Menus without output carry no approval: the lifecycle and the tracking decide.
    [Fact]
    public async Task AMenuWithoutOutputClosesWhenItsPluginChangesOrIsAnotherOne()
    {
        await using var harness = new HostHarness(statusBar: BarConfig.Loaded("a.ps1,p.ps1"));
        harness.Ops.Add("p.ps1");
        await harness.StartAsync("a.ps1");
        harness.Bars.Window.OpenWidgetMenu("a.ps1");
        long instance = harness.Scheduling.Plugin("a.ps1").TrackingInstance;
        harness.Scheduling.Scheduler.SetEnabled(Id("a.ps1"), enabled: false);
        await harness.SettleAsync();
        Assert.Equal(instance, harness.Scheduling.Plugin("a.ps1").TrackingInstance);
        Assert.Null(harness.Bars.Window.Menu);

        // Removed and added again, seen by the host as one change with the same lifecycle revision.
        harness.Bars.Window.OpenWidgetMenu("p.ps1");
        ScheduledPlugin before = harness.Scheduling.Plugin("p.ps1");
        harness.Ops.Delete("p.ps1");
        await harness.Scheduling.RescanAsync();
        harness.Ops.Add("p.ps1");
        await harness.Scheduling.RescanAsync();
        await harness.SettleAsync();
        ScheduledPlugin after = harness.Scheduling.Plugin("p.ps1");
        Assert.Equal(before.LifecycleRevision, after.LifecycleRevision);
        Assert.NotEqual(before.TrackingInstance, after.TrackingInstance);
        Assert.Null(harness.Bars.Window.Menu);
    }

    [Fact]
    public async Task ARevocationDuringTheConfirmationPreventsTheAction()
    {
        await using HostHarness harness = await PublishedAsync();
        harness.Bars.Window.Click("a.ps1", 1);
        harness.Ops.Revoke("a.ps1");
        harness.Ui.Answer(true);
        await harness.CompleteActionAsync();
        Assert.Empty(harness.Urls.Opened);
        Assert.Contains(DesktopDiagnosticCode.ActionTrustDenied, harness.Codes);
        Assert.Equal(BarWidgetState.PendingApproval, harness.Bars.Window.Widget("a.ps1").State);
    }

    [Fact]
    public async Task TrayAndBarsShareOneActionAtATime()
    {
        await using HostHarness harness = await PublishedAsync(monitors: StatusBarMonitorSelection.All, others: "b.ps1");
        FakeBarWindow first = harness.Bars.Live.First();
        FakeBarWindow second = harness.Bars.Live.Last();
        first.Click("a.ps1", 1);
        Assert.True(harness.Ui.IsConfirmationOpen);

        // From another monitor, and from the tray: rejected, not queued.
        second.Click("a.ps1", 2);
        harness.Shell.Plugin("a.ps1").Click(harness.Entry("a.ps1", "Nested").Command!);
        Assert.Single(harness.Ui.Confirmations);
        Assert.Equal(2, harness.Codes.Count(code => code == DesktopDiagnosticCode.ActionBusy));
        harness.Ui.Answer(false);
        await harness.CompleteActionAsync();
        Assert.Equal(0, harness.Ops.CommandEngineCalls);

        // And the other way round.
        harness.Shell.Plugin("a.ps1").Click(harness.Entry("a.ps1", "Nested").Command!);
        second.Click("a.ps1", 1);
        Assert.Equal(3, harness.Codes.Count(code => code == DesktopDiagnosticCode.ActionBusy));
        harness.Ui.Answer(false);
        await harness.CompleteActionAsync();
        Assert.Empty(harness.Urls.Opened);
    }

    [Fact]
    public async Task AnUnconfirmedCleanupBlocksProgramsFromTheBarAndTheTray()
    {
        await using HostHarness harness = await PublishedAsync();
        harness.Ops.AutoCompleteCommand = _ => CommandActionStatus.CleanupIncomplete;
        harness.Bars.Window.Click("a.ps1", 2);
        harness.Ui.Answer(true);
        await harness.CompleteActionAsync();
        Assert.Contains(DesktopDiagnosticCode.CommandCleanupIncomplete, harness.Codes);
        Assert.Equal(BarWidgetState.CleanupBlocked, harness.Bars.Window.Widget("a.ps1").State);
        harness.Bars.Window.Click("a.ps1");
        Assert.NotNull(harness.Bars.Window.Menu);
        Assert.Single(harness.Ui.Confirmations);
    }

    [Fact]
    public async Task AtMostOneBarMenuExistsOverAllMonitors()
    {
        await using HostHarness harness = await PublishedAsync(monitors: StatusBarMonitorSelection.All);
        FakeBarWindow first = harness.Bars.Live.First();
        FakeBarWindow second = harness.Bars.Live.Last();
        first.OpenWidgetMenu("a.ps1");
        second.Raise(new BarHostInput());
        Assert.Null(first.Menu);
        Assert.NotNull(second.Menu);

        // The menu of a window that goes away goes with it.
        harness.Bars.Monitors.RemoveAt(1);
        harness.Bar.Reconcile();
        Assert.True(second.IsClosed);
        Assert.False(harness.Bar.IsMenuOpen);
        first.OpenWidgetMenu("a.ps1");
        Assert.NotNull(first.Menu);
    }

    [Fact]
    public async Task AFullscreenApplicationAndNewSettingsCloseAnOpenMenu()
    {
        await using HostHarness harness = await PublishedAsync();
        harness.Bars.Window.OpenWidgetMenu("a.ps1");
        harness.Bars.Foreground = new StatusBarForeground(new StatusBarRect(0, 0, 1920, 1080), true, false, false, false);
        harness.HostTime.FireNext();
        harness.Dispatcher.RunAll();
        Assert.Null(harness.Bars.Window.Menu);
        harness.Bars.Foreground = null;
        harness.Bars.Window.OpenWidgetMenu("a.ps1");
        harness.Bar.Save(harness.Bar.Configuration! with { Edge = StatusBarEdge.Top }, harness.Bar.Revision!);
        await harness.Bar.Ended;
        Assert.Null(harness.Bars.Window.Menu);
    }

    [Fact]
    public async Task TheHostControlOpensTrayWispsOwnMenu()
    {
        await using HostHarness harness = await PublishedAsync();
        harness.Bars.Window.Raise(new BarHostInput());
        MenuModel menu = harness.Bars.Window.Menu!;
        Assert.All(menu.Entries, entry => Assert.Equal(MenuOrigin.Host, entry.Origin));
        foreach (string text in new[] { "Manage plugins\u2026", "Status bar settings\u2026", "Hide status bar", "Exit TrayWisp" })
        {
            Assert.NotNull(HostHarness.Find(menu.Entries, text)!.Command);
        }

        harness.Bars.Window.ClickMenu(HostHarness.Find(menu.Entries, "Status bar settings\u2026")!);
        Assert.Equal(1, Assert.Single(harness.Bars.Settings).Presented);
    }

    [Fact]
    public async Task TheOverflowMenuNamesEveryCollapsedPluginExactly()
    {
        await using HostHarness harness = await PublishedAsync("a.ps1,missing.ps1|work/clock.1m.ps1");
        FakeBarWindow window = harness.Bars.Window;
        window.Raise(new BarOverflowInput([Id("work/clock.1m.ps1"), Id("a.ps1")]));
        MenuModel menu = window.Menu!;
        Assert.Equal(["work/clock.1m.ps1: not found", "a.ps1: up to date"], menu.Entries.Skip(2).Select(entry => entry.Text));
        Assert.All(menu.Entries, entry => Assert.Equal(MenuOrigin.Host, entry.Origin));
        Assert.Equal(BarAnchor.Overflow, window.MenuAnchor);

        // An entry opens exactly that plugin's menu, in the same place.
        window.ClickMenu(menu.Entries[3]);
        Assert.Equal("Plugin: a.ps1", window.Menu!.Entries[0].Text);
        Assert.Equal(BarAnchor.Overflow, window.MenuAnchor);
        window.ClickMenu(HostHarness.Find(window.Menu.Entries, "Nested")!);
        Assert.Contains(("URL", "https://example.com/nested"), harness.Ui.LastConfirmation.Fields);
        harness.Ui.Answer(false);
        await harness.CompleteActionAsync();
    }

    [Fact]
    public async Task HostRefreshAndOutputRefreshStayDifferentCommands()
    {
        await using HostHarness harness = await PublishedAsync();
        harness.Bars.Window.OpenWidgetMenu("a.ps1");
        MenuEntry host = HostHarness.Find(harness.Bars.Window.Menu!.Entries, "Refresh now")!;
        MenuEntry output = HostHarness.Find(harness.Bars.Window.Menu!.Entries, "Item")!;
        Assert.IsType<HostMenuCommand>(host.Command);
        Assert.IsType<OutputActionCommand>(output.Command);
        Assert.Equal(MenuOrigin.Plugin, output.Origin);
        harness.Bars.Window.ClickMenu(host);
        await harness.AdvanceAsync(PluginSchedulingPolicy.MinimumRelaunchDelay);
        Assert.Equal(2, harness.Ops.Launches("a.ps1"));
    }

    [Fact]
    public async Task AMenuThatCannotBeOpenedIsReportedAndOpensNothing()
    {
        await using HostHarness harness = await PublishedAsync();
        harness.Bars.FailMenu = true;
        harness.Bars.Window.OpenWidgetMenu("a.ps1");
        Assert.False(harness.Bar.IsMenuOpen);
        Assert.Contains(DesktopDiagnosticCode.StatusBarMenuFailed, harness.Codes);
        harness.Bars.FailMenu = false;
        harness.Bars.Window.OpenWidgetMenu("a.ps1");
        Assert.True(harness.Bar.IsMenuOpen);
    }

    [Fact]
    public async Task PluginsCannotProduceTrayWispsCommands()
    {
        var harness = new HostHarness(statusBar: BarConfig.Loaded("a.ps1"));
        await using (harness)
        {
            await harness.StartAsync("a.ps1");
            await harness.PublishAsync("a.ps1", "TrayWisp | refresh=true\nExit TrayWisp\n\u00BB\n---\nExit TrayWisp | refresh=true\nManage plugins\u2026\n");
            harness.Bars.Window.OpenWidgetMenu("a.ps1");
            foreach (MenuEntry entry in harness.Bars.Window.Menu!.Entries.Where(entry => entry.Origin == MenuOrigin.Plugin))
            {
                Assert.IsNotType<HostMenuCommand>(entry.Command);
                Assert.False(entry.IsEmphasized);
            }

            Assert.All(harness.Bars.Window.Widget("a.ps1").Segments, segment => Assert.True(segment.Binding is null or { Action: RefreshAction }));
            Assert.StartsWith("a.ps1\n", harness.Bars.Window.Widget("a.ps1").ToolTip, StringComparison.Ordinal);
        }
    }
}
