using System.Collections.Immutable;
using TrayWisp.Core.Output;
using TrayWisp.Core.Plugins;
using TrayWisp.Core.Scheduling;
using TrayWisp.Core.StatusBar;
using TrayWisp.Desktop.StatusBar;
using TrayWisp.Desktop.Tray;
using TrayWisp.Desktop.Ui;
using TrayWisp.Runtime.Scheduling;
using TrayWisp.Runtime.Tests.Scheduling;
using Xunit;

namespace TrayWisp.Desktop.Tests;

// Output of the JSON protocol in the tray, the menus and the bars: the same publication, bindings, confirmations and coordinator
// as text, and a plain-text equivalent of visuals wherever none can be drawn.
public sealed class JsonOutputHostTests
{
    private const string Action = "{\"type\":\"command\",\"executable\":\"C:\\\\Tools\\\\tool.exe\",\"arguments\":[\"\",\"a b\",\"x & y\"]}";

    private static PluginId Id(string value) => PluginId.Create(value);

    private static string Titles(params string[] titles) => JsonOutput.Document("{\"titles\":[" + string.Join(",", titles) + "],\"items\":[{\"type\":\"item\",\"text\":\"Reload\",\"action\":{\"type\":\"refresh\"}}]}");

    private static string Title(string text, string visual, string? action = null) =>
        $"{{\"text\":\"{text}\",\"visual\":{visual}{(action is null ? string.Empty : ",\"action\":" + action)}}}";

    private static async Task<HostHarness> PublishedAsync(string output, string layout = "a.ps1", params string[] others)
    {
        var harness = new HostHarness(statusBar: BarConfig.Loaded(layout));
        await harness.StartAsync(["a.ps1", .. others]);
        await harness.PublishAsync("a.ps1", output);
        return harness;
    }

    private static BarSegment Segment(HostHarness harness, int index = 0) => harness.Bars.Window.Widget("a.ps1").Segments[index];

    // Bars -------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task ATitleCarriesItsVisualInDrawingAndInWords()
    {
        await using HostHarness harness = await PublishedAsync(Titles(
            "{\"text\":\"CPU\",\"visual\":{\"icon\":\"cpu\",\"progress\":24},\"format\":{\"tooltip\":\"Tip\"}}",
            Title("Mail", "{\"badge\":\"a\\u200Bb\"}"),
            Title("Icon", "{\"icon\":\"check\"}"),
            "{\"text\":\"Plain\"}"));
        OutputTitle[] titles = [.. harness.Scheduling.Plugin("a.ps1").Output!.Output.Titles];
        Assert.Same(titles[0].Visual, Segment(harness).Visual);
        Assert.Equal("icon cpu, progress 24%", Segment(harness).VisualText);
        Assert.Equal("a.ps1\n\u2014\nprogress 24%\nTip", Segment(harness).ToolTip);
        Assert.Equal("badge \"a\\u200Bb\"", Segment(harness, 1).VisualText);
        Assert.Equal("a.ps1\n\u2014\nbadge \"a\\u200Bb\"", Segment(harness, 1).ToolTip);
        Assert.Equal("a.ps1", Segment(harness, 2).ToolTip);
        Assert.Equal((null, "", "a.ps1"), (Segment(harness, 3).Visual, Segment(harness, 3).VisualText, Segment(harness, 3).ToolTip));
        Assert.Equal(["CPU", "Mail", "Icon", "Plain"], harness.Bars.Window.Widget("a.ps1").Segments.Select(segment => segment.Text));
    }

    [Fact]
    public async Task TheBarsLimitsAreThoseOfText()
    {
        string many = Titles([.. Enumerable.Range(0, PluginOutputParser.MaxTitles).Select(i => Title($"t{i}", "{\"sparkline\":[1,2,3]}"))]);
        string[] ids = [.. Enumerable.Range(0, 10).Select(i => $"p{i}.ps1")];
        await using var harness = new HostHarness(statusBar: BarConfig.Loaded(string.Join(",", ids)));
        await harness.StartAsync(ids);
        foreach (string id in ids)
        {
            await harness.PublishAsync(id, many);
        }

        BarView view = harness.Bars.Window.View;
        Assert.All(view.All, widget => Assert.True(widget.Segments.Length <= BarPresenter.MaxTitlesPerWidget));
        Assert.Equal(BarPresenter.MaxTitles, view.All.Sum(widget => widget.Segments.Length));
        Assert.Equal((10 * PluginOutputParser.MaxTitles) - BarPresenter.MaxTitles, view.OmittedTitles);
        Assert.Single(harness.Codes, DesktopDiagnosticCode.StatusBarTitlesOmitted);
    }

    // A new run with exactly the same title and visual, and with another visual: a new binding each time.
    [Fact]
    public async Task EveryPublicationHasNewBindingsWhateverItLooksLike()
    {
        await using HostHarness harness = await PublishedAsync(Titles(Title("Run", "{\"progress\":24}", Action)));
        OutputActionBinding first = Segment(harness).Binding!;
        await harness.PublishAsync("a.ps1", Titles(Title("Run", "{\"progress\":24}", Action)));
        OutputActionBinding second = Segment(harness).Binding!;
        await harness.PublishAsync("a.ps1", Titles(Title("Run", "{\"progress\":25}", Action)));
        OutputActionBinding third = Segment(harness).Binding!;
        Assert.Equal(3, new[] { first.RunId, second.RunId, third.RunId }.Distinct().Count());
        Assert.Equal(OutputActionBindingStatus.Stale, harness.Scheduling.Scheduler.CheckActionBinding(first));
        Assert.Equal(OutputActionBindingStatus.Stale, harness.Scheduling.Scheduler.CheckActionBinding(second));
        Assert.Equal(OutputActionBindingStatus.Current, harness.Scheduling.Scheduler.CheckActionBinding(third));
        Assert.Same(harness.Scheduling.Plugin("a.ps1").Output!.Output.Titles[0].Item, third.Item);
    }

    [Fact]
    public async Task APressedTitleOfAnOlderPublicationDoesNothing()
    {
        await using HostHarness harness = await PublishedAsync(Titles(Title("Run", "{\"progress\":24}", Action)));
        BarSegment pressed = Segment(harness);
        await harness.PublishAsync("a.ps1", Titles(Title("Run", "{\"progress\":24}", "{\"type\":\"url\",\"url\":\"https://other.example/\"}")));
        harness.Bars.Window.Raise(new BarWidgetInput(Id("a.ps1"), pressed, WantsMenu: false));
        await harness.CompleteActionAsync();
        Assert.Empty(harness.Ui.Confirmations);
        Assert.Equal(0, harness.Ops.CommandEngineCalls);
        Assert.Contains(DesktopDiagnosticCode.ActionStale, harness.Codes);

        // The current one is the link.
        harness.Bars.Window.Click("a.ps1");
        Assert.Contains(("URL", "https://other.example/"), harness.Ui.LastConfirmation.Fields);
        harness.Ui.Answer(false);
        await harness.CompleteActionAsync();
        Assert.Empty(harness.Urls.Opened);
    }

    [Fact]
    public async Task AProgramIsConfirmedWithEveryArgumentAndRunsOnce()
    {
        await using HostHarness harness = await PublishedAsync(Titles(Title("Run", "{\"icon\":\"cpu\",\"badge\":\"fake\"}", Action)));
        harness.Bars.Window.Click("a.ps1");
        Assert.Contains(("Program", @"C:\Tools\tool.exe"), harness.Ui.LastConfirmation.Fields);
        Assert.Equal(["", "a b", "x & y"], harness.Ui.LastConfirmation.Arguments);
        Assert.Equal(0, harness.Ops.CommandEngineCalls);
        harness.Ui.Answer(true);
        for (int i = 0; i < 1000 && harness.Ops.ActiveCommands.Count == 0; i++)
        {
            await Task.Delay(1, HostHarness.Token);
        }

        FakeCommand command = Assert.Single(harness.Ops.ActiveCommands);
        Assert.Equal(["", "a b", "x & y"], command.Action.Arguments);

        // One action at a time, over the bar and the tray.
        harness.Bars.Window.Click("a.ps1");
        await harness.ClickAsync("a.ps1", "Reload");
        Assert.Equal(1, harness.Ops.CommandEngineCalls);
        command.Complete(CommandActionStatus.Succeeded);
        await harness.CompleteActionAsync();
        Assert.Single(harness.Ui.Confirmations);
    }

    [Theory]
    [InlineData("revoke")]
    [InlineData("disable")]
    [InlineData("delete")]
    [InlineData("modify")]
    [InlineData("fail")]
    public async Task WithdrawnOutputLeavesNoVisualAndNoAction(string change)
    {
        await using HostHarness harness = await PublishedAsync(Titles(Title("Run", "{\"icon\":\"cpu\",\"badge\":\"secret\"}", Action)));
        BarSegment shown = Segment(harness);
        switch (change)
        {
            case "revoke":
                harness.Ops.Revoke("a.ps1");
                harness.Scheduling.Scheduler.RequestReconciliation();
                break;
            case "disable":
                harness.Scheduling.Scheduler.SetEnabled(Id("a.ps1"), enabled: false);
                break;
            case "delete":
                harness.Ops.Delete("a.ps1");
                await harness.Scheduling.RescanAsync();
                break;
            case "modify":
                harness.Ops.Modify("a.ps1");
                harness.Scheduling.Scheduler.RequestReconciliation();
                break;
            default:
                harness.Scheduling.Refresh("a.ps1");
                await harness.AdvanceAsync(PluginSchedulingPolicy.MinimumRelaunchDelay);
                await harness.Scheduling.CompleteAsync("a.ps1", RunOutcome.Failed);
                break;
        }

        await harness.SettleAsync();
        BarWidgetView widget = harness.Bars.Window.Widget("a.ps1");
        Assert.Empty(widget.Segments);
        Assert.DoesNotContain("secret", widget.Placeholder + widget.ToolTip + widget.AutomationName, StringComparison.Ordinal);
        harness.Bars.Window.Raise(new BarWidgetInput(Id("a.ps1"), shown, WantsMenu: false));
        await harness.CompleteActionAsync();
        Assert.Empty(harness.Ui.Confirmations);
        Assert.Equal(0, harness.Ops.CommandEngineCalls);
        Assert.Equal(0, harness.Scheduling.Snapshot.RetainedOutputCost);
    }

    [Fact]
    public async Task EveryMonitorShowsTheOnePublication()
    {
        await using var harness = new HostHarness(statusBar: BarConfig.Loaded("a.ps1", StatusBarMonitorSelection.All));
        harness.Bars.Monitors.Add(FakeBarPlatform.Monitor("L", -1920, 0, 1920, 1080));
        await harness.StartAsync("a.ps1");
        await harness.PublishAsync("a.ps1", Titles(Title("Run", "{\"progress\":24}", Action)));
        FakeBarWindow[] windows = [.. harness.Bars.Live];
        Assert.Equal(2, windows.Length);
        Assert.Same(windows[0].View, windows[1].View);
        Assert.Equal(1, harness.Ops.Launches("a.ps1"));
        windows[0].Click("a.ps1");
        windows[1].Click("a.ps1");
        Assert.Single(harness.Ui.Confirmations);
        harness.Ui.Answer(false);
        await harness.CompleteActionAsync();
    }

    // A menu of the old publication, closed by TrayWisp or impossible to close: its entries and the old title do nothing.
    [Fact]
    public async Task AMenuThatCannotBeClosedIsInertAfterItsOutputChanged()
    {
        await using HostHarness harness = await PublishedAsync(Titles(Title("Run", "{\"progress\":24}", Action)));
        FakeBarWindow window = harness.Bars.Window;
        window.OpenWidgetMenu("a.ps1");
        MenuEntry run = HostHarness.Find(window.Menu!.Entries, "Run")!;
        Assert.IsType<OutputActionCommand>(run.Command);
        Assert.Equal("progress 24%", run.ToolTip);
        harness.Bars.FailMenuClose = true;
        harness.Scheduling.Scheduler.SetEnabled(Id("a.ps1"), enabled: false);
        await harness.SettleAsync();
        Assert.True(harness.Bar.IsMenuUnresolved);
        window.MenuCommand!(run.Command!);
        await harness.CompleteActionAsync();
        Assert.Empty(harness.Ui.Confirmations);
        Assert.Equal(0, harness.Ops.CommandEngineCalls);
        harness.Bars.FailMenuClose = false;
    }

    // A bar that is not at its place is hidden: its titles do nothing, and what it shows later is the publication of then.
    [Fact]
    public async Task AMisplacedBarIsInertAndShowsTheCurrentPublicationWhenItIsBack()
    {
        await using HostHarness harness = await PublishedAsync(Titles(Title("Run", "{\"progress\":24}", Action)));
        FakeBarWindow window = harness.Bars.Window;
        BarSegment first = Segment(harness);
        window.Resists = int.MaxValue;
        window.ChangeDpi(new StatusBarRect(0, 0, 10, 20));
        harness.HostTime.FireNext();
        harness.Dispatcher.RunAll();
        Assert.False(window.IsShown);
        window.RaiseLate(new BarWidgetInput(Id("a.ps1"), first, WantsMenu: false));
        Assert.Empty(harness.Ui.Confirmations);
        await harness.PublishAsync("a.ps1", Titles(Title("Run", "{\"progress\":25}", Action)));
        window.RaiseLate(new BarWidgetInput(Id("a.ps1"), Segment(harness), WantsMenu: false));
        Assert.Empty(harness.Ui.Confirmations);

        window.Resists = 0;
        harness.Bars.RaiseDisplays();
        harness.HostTime.FireNext();
        harness.Dispatcher.RunAll();
        Assert.True(window.IsShown);
        Assert.Equal(25, Segment(harness).Visual!.Progress);
        window.Click("a.ps1");
        Assert.Single(harness.Ui.Confirmations);
        harness.Ui.Answer(false);
        await harness.CompleteActionAsync();
    }

    [Fact]
    public async Task ShutdownEndsARichBar()
    {
        HostHarness harness = await PublishedAsync(Titles(Title("Run", "{\"progress\":24}", Action)));
        FakeBarWindow window = harness.Bars.Window;
        BarSegment shown = Segment(harness);
        await harness.Host.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(30), HostHarness.Token);
        Assert.True(window.IsClosed && window.IsDeactivated);
        window.RaiseLate(new BarWidgetInput(Id("a.ps1"), shown, WantsMenu: false));
        Assert.Empty(harness.Ui.Confirmations);
        Assert.Equal(0, harness.Ops.CommandEngineCalls);
        await harness.DisposeAsync();
    }

    // Tray and menus -----------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("CPU", "{\"icon\":\"cpu\",\"progress\":24}", "CPU (24%)\nUp to date\na.ps1")]
    [InlineData("CPU 24%", "{\"icon\":\"cpu\",\"progress\":24}", "CPU 24%\nUp to date\na.ps1")]
    [InlineData("CPU 124%", "{\"progress\":24}", "CPU 124% (24%)\nUp to date\na.ps1")]
    [InlineData("Mail", "{\"badge\":\"3\"}", "Mail (3)\nUp to date\na.ps1")]
    [InlineData("Mail 13", "{\"badge\":\"3\"}", "Mail 13 (3)\nUp to date\na.ps1")]
    [InlineData("3 mails", "{\"badge\":\"3\"}", "3 mails\nUp to date\na.ps1")]
    [InlineData("Load", "{\"sparkline\":[1,2,42.5]}", "Load (latest 42.5)\nUp to date\na.ps1")]
    [InlineData("Icon", "{\"icon\":\"check\"}", "Icon\nUp to date\na.ps1")]
    public async Task TheTooltipSaysTheValueThatTheIconCannotShow(string text, string visual, string toolTip)
    {
        await using HostHarness harness = await PublishedAsync(Titles(Title(text, visual)));
        Assert.Equal(toolTip, TrayPresenter.ToolTip(harness.Scheduling.Plugin("a.ps1")));
        Assert.Equal(IconVisual.Normal, TrayPresenter.Visual(harness.Scheduling.Plugin("a.ps1")));
        Assert.Equal(2, harness.Shell.Live.Count());
    }

    [Fact]
    public async Task TheTooltipStaysBoundedAndKeepsStatusAndIdentity()
    {
        await using HostHarness harness = await PublishedAsync(Titles(Title(new string('W', 500), "{\"badge\":\"WWWWWWWWWWWWWWWWWWWWWWWW\"}")));
        string toolTip = TrayPresenter.ToolTip(harness.Scheduling.Plugin("a.ps1"));
        Assert.True(toolTip.Length <= TrayPresenter.MaxToolTipLength);
        Assert.EndsWith("\nUp to date\na.ps1", toolTip, StringComparison.Ordinal);
        string hidden = Titles(Title("x", "{\"badge\":\"a\\u200Bb\"}"));
        await harness.PublishAsync("a.ps1", hidden);
        Assert.StartsWith("x (a\\u200Bb)\n", TrayPresenter.ToolTip(harness.Scheduling.Plugin("a.ps1")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task MenusAreThoseOfTextWithTheVisualInTheTooltip()
    {
        string json = JsonOutput.Document(
            "{\"titles\":[{\"text\":\"CPU\",\"visual\":{\"icon\":\"cpu\",\"progress\":24},\"format\":{\"tooltip\":\"Tip\"},\"action\":{\"type\":\"refresh\"}},{\"text\":\"Hidden\",\"showInDropdown\":false,\"visual\":{\"progress\":1}},{\"text\":\"Icon\",\"visual\":{\"icon\":\"check\"}}],"
            + "\"items\":[{\"type\":\"item\",\"text\":\"On\",\"checked\":true,\"format\":{\"tooltip\":\"T\"}},{\"type\":\"separator\"},{\"type\":\"item\",\"text\":\"Off\",\"disabled\":true},"
            + "{\"type\":\"item\",\"text\":\"Sub\",\"children\":[{\"type\":\"item\",\"text\":\"Nested\",\"action\":{\"type\":\"url\",\"url\":\"https://example.com/\"}}]},"
            + "{\"type\":\"item\",\"text\":\"Bare\",\"action\":{\"type\":\"command\",\"executable\":\"tool.exe\"}}]}");
        await using HostHarness harness = await PublishedAsync(json);
        ScheduledPlugin plugin = harness.Scheduling.Plugin("a.ps1");
        ImmutableArray<MenuEntry> entries = TrayPresenter.OutputEntries(plugin, plugin.Output!.Output);
        Assert.Equal(["CPU", "Icon", "-", "On", "-", "Off", "Sub", "Bare"], entries.Select(entry => entry.IsSeparator ? "-" : entry.Text));
        Assert.All(entries, entry => Assert.Equal(MenuOrigin.Plugin, entry.Origin));
        Assert.Equal("progress 24%\nTip", entries[0].ToolTip);
        Assert.Same(plugin.Output.Output.Titles[0].Item, Assert.IsType<OutputActionCommand>(entries[0].Command).Binding.Item);
        Assert.Null(entries[1].ToolTip);
        Assert.Equal(("T", true), (entries[3].ToolTip, entries[3].IsChecked));
        Assert.False(entries[5].IsEnabled);
        Assert.IsType<OutputActionCommand>(Assert.Single(entries[6].Children).Command);

        // A program that can never run is shown, and cannot be clicked.
        Assert.Equal((false, null), (entries[7].IsEnabled, entries[7].Command));
        await harness.ClickAsync("a.ps1", "Nested");
        Assert.Contains(("URL", "https://example.com/"), harness.Ui.LastConfirmation.Fields);
        harness.Ui.Answer(true);
        await harness.CompleteActionAsync();
        Assert.Equal(["https://example.com/"], harness.Urls.Opened);
    }

    [Fact]
    public async Task TheMenuBudgetCountsTitlesWithVisuals()
    {
        string many = JsonOutput.Document("{\"titles\":[" + string.Join(",", Enumerable.Range(0, 64).Select(i => Title($"t{i}", "{\"progress\":1}"))) + "],\"items\":["
            + string.Join(",", Enumerable.Range(0, 200).Select(i => $"{{\"type\":\"item\",\"text\":\"i{i}\"}}")) + "]}");
        await using HostHarness harness = await PublishedAsync(many);
        ScheduledPlugin plugin = harness.Scheduling.Plugin("a.ps1");
        ImmutableArray<MenuEntry> entries = TrayPresenter.OutputEntries(plugin, plugin.Output!.Output);
        Assert.Equal(TrayPresenter.MaxEntriesPerLevel + 1, entries.Length);
        Assert.Equal("progress 1%", entries[63].ToolTip);
        Assert.True(entries[64].IsSeparator);
        Assert.Null(entries[65].ToolTip);
        Assert.Equal(MenuOrigin.Host, entries[^1].Origin);
    }

    [Fact]
    public async Task StaleTrayEntriesDoNothing()
    {
        await using HostHarness harness = await PublishedAsync(Titles(Title("Run", "{\"progress\":24}", Action)));
        MenuEntry run = harness.Entry("a.ps1", "Run");
        await harness.PublishAsync("a.ps1", Titles(Title("Run", "{\"progress\":24}", Action)));
        harness.Shell.Plugin("a.ps1").Click(run.Command!);
        await harness.CompleteActionAsync();
        Assert.Empty(harness.Ui.Confirmations);
        Assert.Contains(DesktopDiagnosticCode.ActionStale, harness.Codes);
    }
}
