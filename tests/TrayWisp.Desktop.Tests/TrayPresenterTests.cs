using System.Collections.Immutable;
using TrayWisp.Core.Plugins;
using TrayWisp.Core.Scheduling;
using TrayWisp.Desktop.Tray;
using TrayWisp.Runtime.Scheduling;
using TrayWisp.Runtime.Tests.Scheduling;
using Xunit;

namespace TrayWisp.Desktop.Tests;

// Pure presentation: what icons, tooltips and menus show for scheduler states. Snapshots come from a real scheduler on
// its deterministic fakes.
public sealed class TrayPresenterTests
{
    private static readonly HostState State = HostHarness.State;

    private static IEnumerable<MenuEntry> All(IEnumerable<MenuEntry> entries) => entries.SelectMany(entry => new[] { entry }.Concat(All(entry.Children)));

    private static async Task<HostHarness> PublishedAsync(string output = OutputText.Menu, params string[] others)
    {
        var harness = new HostHarness();
        await harness.StartAsync(["a.ps1", .. others]);
        await harness.PublishAsync("a.ps1", output);
        return harness;
    }

    [Fact]
    public async Task WithoutPluginsOnlyTheHostIconAndItsControlsExist()
    {
        await using var harness = new HostHarness();
        await harness.StartAsync();
        TrayView view = TrayPresenter.Present(harness.Scheduling.Snapshot, State);
        Assert.Empty(view.Plugins);
        Assert.Empty(view.Overflow);
        Assert.Equal(IconVisual.Host, view.HostVisual);
        Assert.Contains("Running", view.HostToolTip, StringComparison.Ordinal);

        MenuModel menu = TrayPresenter.HostMenu(harness.Scheduling.Snapshot, State, view);
        Assert.All(menu.Entries, entry => Assert.Equal(MenuOrigin.Host, entry.Origin));
        Assert.Contains(menu.Entries, entry => entry.Command is HostMenuCommand { Kind: HostCommandKind.Exit });
        Assert.Contains(menu.Entries, entry => entry.Command is HostMenuCommand { Kind: HostCommandKind.Reconcile });
        Assert.Contains(menu.Entries, entry => entry.Text.StartsWith("Plugins: 0", StringComparison.Ordinal));
        Assert.Single(harness.Shell.Live);
    }

    [Fact]
    public async Task APendingPluginHasAPendingIconNoOutputAndApprovalHelp()
    {
        await using var harness = new HostHarness();
        harness.Ops.Add("pending.ps1", title: "Pending title");
        await harness.StartAsync();
        ScheduledPlugin plugin = harness.Scheduling.Plugin("pending.ps1");

        Assert.Equal(IconVisual.Pending, TrayPresenter.Visual(plugin));
        Assert.Equal("Pending title\nApproval required\npending.ps1", TrayPresenter.ToolTip(plugin));
        MenuModel menu = TrayPresenter.PluginMenu(plugin.Id, plugin);
        Assert.DoesNotContain(All(menu.Entries), entry => entry.Origin == MenuOrigin.Plugin);
        Assert.DoesNotContain(All(menu.Entries), entry => entry.Command is OutputActionCommand);
        Assert.Contains(menu.Entries, entry => entry.Text == "(No output available.)");
        Assert.Contains(menu.Entries, entry => entry.Command is HostMenuCommand { Kind: HostCommandKind.ShowApprovalHelp });
        Assert.False(Assert.Single(menu.Entries, entry => entry.Text == "Refresh now").IsEnabled);
    }

    [Fact]
    public async Task SuccessfulOutputIsRenderedInParserOrderAndNesting()
    {
        await using HostHarness harness = await PublishedAsync();
        ScheduledPlugin plugin = harness.Scheduling.Plugin("a.ps1");
        Assert.Equal(IconVisual.Normal, TrayPresenter.Visual(plugin));
        Assert.StartsWith("Clock\nUp to date\na.ps1", TrayPresenter.ToolTip(plugin), StringComparison.Ordinal);

        ImmutableArray<MenuEntry> output = TrayPresenter.OutputEntries(plugin, plugin.Output!.Output);
        string[] texts = [.. output.Select(entry => entry.IsSeparator ? "---" : entry.Text.Trim())];

        // The visible title, a separator between titles and menu, then the menu in order. dropdown=false is not repeated.
        Assert.Equal(["Clock", "---", "Open", "Run", "Term", "Bare", "Reload", "Plain", "Off", "On", "---", "Sub"], texts);
        Assert.All(output, entry => Assert.Equal(MenuOrigin.Plugin, entry.Origin));
        MenuEntry sub = output[^1];
        Assert.Equal("Nested", Assert.Single(sub.Children).Text.Trim());
        Assert.Null(sub.Children[0].Command);
        Assert.Equal("Deeper", Assert.Single(sub.Children[0].Children).Text.Trim());
        Assert.Null(sub.Command);

        MenuEntry off = output.Single(entry => entry.Text.Trim() == "Off");
        Assert.False(off.IsEnabled);
        MenuEntry on = output.Single(entry => entry.Text.Trim() == "On");
        Assert.True(on.IsChecked);
        Assert.Equal("Tip & more", on.ToolTip);
        Assert.True(output.Single(entry => entry.Text.Trim() == "Plain").IsEnabled);
        Assert.Null(output.Single(entry => entry.Text.Trim() == "Plain").Command);
    }

    [Fact]
    public async Task EveryActionEntryIsBoundToTheExactPublishedOutput()
    {
        await using HostHarness harness = await PublishedAsync();
        ScheduledPlugin plugin = harness.Scheduling.Plugin("a.ps1");
        ImmutableArray<MenuEntry> output = TrayPresenter.OutputEntries(plugin, plugin.Output!.Output);
        OutputActionBinding[] bindings = [.. All(output).Select(entry => entry.Command).OfType<OutputActionCommand>().Select(command => command.Binding)];

        // Clock (a title), Open, Run, Reload and Deeper. Nested has a submenu, so the parser removed its action.
        Assert.Equal(5, bindings.Length);
        Assert.All(bindings, binding =>
        {
            Assert.Equal(plugin.Id, binding.PluginId);
            Assert.Equal(plugin.Output.RunId, binding.RunId);
            Assert.Equal(plugin.Output.Approval, binding.Approval);
            Assert.Equal(plugin.LifecycleRevision, binding.LifecycleRevision);
            Assert.Equal(OutputActionBindingStatus.Current, harness.Scheduling.Scheduler.CheckActionBinding(binding));
        });
    }

    [Fact]
    public async Task UnsupportedActionsAreShownButCanNeverBeActivated()
    {
        await using HostHarness harness = await PublishedAsync();
        ScheduledPlugin plugin = harness.Scheduling.Plugin("a.ps1");
        ImmutableArray<MenuEntry> output = TrayPresenter.OutputEntries(plugin, plugin.Output!.Output);
        foreach (string text in new[] { "Term", "Bare" })
        {
            MenuEntry entry = output.Single(candidate => candidate.Text.Trim() == text);
            Assert.False(entry.IsEnabled);
            Assert.Null(entry.Command);
            Assert.StartsWith("TrayWisp cannot carry out", entry.ToolTip, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task EmptySuccessfulOutputDiffersFromUnavailableOutput()
    {
        await using HostHarness harness = await PublishedAsync(string.Empty);
        ScheduledPlugin plugin = harness.Scheduling.Plugin("a.ps1");
        Assert.Equal("Up to date (no output)", TrayPresenter.StatusText(plugin));
        Assert.Contains(TrayPresenter.PluginMenu(plugin.Id, plugin).Entries, entry => entry.Text == "(The plugin printed no menu.)");
        Assert.Equal("a.ps1\nUp to date (no output)", TrayPresenter.ToolTip(plugin));

        // Revoked: the output is withdrawn, and the menu says so.
        harness.Ops.Revoke("a.ps1");
        harness.Scheduling.Scheduler.NotifyTrustChanged(PluginId.Create("a.ps1"));
        await harness.SettleAsync();
        plugin = harness.Scheduling.Plugin("a.ps1");
        Assert.Null(plugin.Output);
        Assert.Contains(TrayPresenter.PluginMenu(plugin.Id, plugin).Entries, entry => entry.Text == "(No output available.)");
        Assert.Equal(IconVisual.Pending, TrayPresenter.Visual(plugin));
    }

    [Fact]
    public async Task RunningQueuedFailedDisabledUnsupportedAndBlockedStatesAreDistinct()
    {
        await using var harness = new HostHarness(new PluginSchedulerOptions { MaxConcurrency = 1, ShutdownTimeout = TimeSpan.FromSeconds(5) });
        harness.Ops.Add("script.sh");
        await harness.StartAsync("a.ps1", "b.ps1", "c.ps1", "d.ps1");
        harness.Scheduling.Refresh("a.ps1");
        harness.Scheduling.Refresh("b.ps1");
        await harness.SettleAsync();
        Assert.Equal((IconVisual.Active, "Running"), (TrayPresenter.Visual(harness.Scheduling.Plugin("a.ps1")), TrayPresenter.StatusText(harness.Scheduling.Plugin("a.ps1"))));
        Assert.Equal((IconVisual.Active, "Waiting to run"), (TrayPresenter.Visual(harness.Scheduling.Plugin("b.ps1")), TrayPresenter.StatusText(harness.Scheduling.Plugin("b.ps1"))));

        await harness.Scheduling.CompleteAsync("a.ps1", RunOutcome.Failed);
        Assert.Equal((IconVisual.Failed, "Last run failed"), (TrayPresenter.Visual(harness.Scheduling.Plugin("a.ps1")), TrayPresenter.StatusText(harness.Scheduling.Plugin("a.ps1"))));
        await harness.Scheduling.CompleteAsync("b.ps1", RunOutcome.CleanupIncomplete);
        Assert.Equal((IconVisual.Failed, "Blocked: process cleanup unconfirmed"), (TrayPresenter.Visual(harness.Scheduling.Plugin("b.ps1")), TrayPresenter.StatusText(harness.Scheduling.Plugin("b.ps1"))));

        harness.Scheduling.Scheduler.SetEnabled(PluginId.Create("c.ps1"), enabled: false);
        await harness.SettleAsync();
        Assert.Equal((IconVisual.Unavailable, "Disabled"), (TrayPresenter.Visual(harness.Scheduling.Plugin("c.ps1")), TrayPresenter.StatusText(harness.Scheduling.Plugin("c.ps1"))));
        Assert.Equal((IconVisual.Unavailable, "Not runnable: unsupported language"), (TrayPresenter.Visual(harness.Scheduling.Plugin("script.sh")), TrayPresenter.StatusText(harness.Scheduling.Plugin("script.sh"))));

        harness.Ops.MarkUnsafe("d.ps1");
        harness.Scheduling.Scheduler.NotifyTrustChanged(PluginId.Create("d.ps1"));
        await harness.SettleAsync();
        Assert.Equal((IconVisual.Unavailable, "Unavailable: cannot be verified"), (TrayPresenter.Visual(harness.Scheduling.Plugin("d.ps1")), TrayPresenter.StatusText(harness.Scheduling.Plugin("d.ps1"))));

        string counts = TrayPresenter.Counts(harness.Scheduling.Snapshot);
        Assert.Contains("Plugins: 5", counts, StringComparison.Ordinal);
        Assert.Contains("3 with problems", counts, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnUnavailableRootIsShownOnTheHostIcon()
    {
        await using var harness = new HostHarness();
        await harness.StartAsync("a.ps1");
        harness.Ops.RootProblem = new SchedulerDiagnostic(Core.Plugins.PluginDiagnosticSeverity.Warning, SchedulerDiagnosticCode.RootUnavailable, "gone");
        await harness.Scheduling.RescanAsync();
        await harness.SettleAsync();
        TrayView view = TrayPresenter.Present(harness.Scheduling.Snapshot, State);
        Assert.Equal(IconVisual.HostWarning, view.HostVisual);
        Assert.Contains("Plugin folder unavailable", view.HostToolTip, StringComparison.Ordinal);
        Assert.Equal(IconVisual.Unavailable, view.Plugins[0].Visual);
        Assert.Contains(TrayPresenter.HostMenu(harness.Scheduling.Snapshot, State, view).Entries, entry => entry.Text.Contains("keeps retrying", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheIconBudgetIsDeterministicAndOverflowStaysReachable()
    {
        await using var harness = new HostHarness();
        string[] ids = [.. Enumerable.Range(0, TrayPresenter.MaxPluginIcons + 30).Select(i => $"p{i:D3}.ps1").Reverse()];
        await harness.StartAsync(ids);
        TrayView view = TrayPresenter.Present(harness.Scheduling.Snapshot, State);

        Assert.Equal(TrayPresenter.MaxPluginIcons, view.Plugins.Length);
        Assert.Equal(30, view.Overflow.Length);
        Assert.Equal([.. view.Plugins.Select(plugin => plugin.Id).Order()], view.Plugins.Select(plugin => plugin.Id));
        Assert.Equal(PluginId.Create("p000.ps1"), view.Plugins[0].Id);
        Assert.Equal(PluginId.Create("p064.ps1"), view.Overflow[0]);

        MenuModel menu = TrayPresenter.HostMenu(harness.Scheduling.Snapshot, State, view);
        MenuEntry more = Assert.Single(menu.Entries, entry => entry.Text == "More plugins (30 without an icon)");
        Assert.Equal(["Plugins 65\u201389", "Plugins 90\u201394"], more.Children.Select(page => page.Text));
        MenuEntry first = more.Children[0].Children[0];
        Assert.Equal("p064.ps1", first.Text);
        Assert.Contains(first.Children, entry => entry.Command is HostMenuCommand { Kind: HostCommandKind.RefreshPlugin } command && command.Plugin == PluginId.Create("p064.ps1"));
        Assert.DoesNotContain(All(more.Children), entry => entry.Origin == MenuOrigin.Plugin || entry.Command is OutputActionCommand);

        // The host icon creates one native icon per represented plugin, plus itself.
        Assert.Equal(TrayPresenter.MaxPluginIcons + 1, harness.Shell.Live.Count());
        Assert.Contains(DesktopDiagnosticCode.IconBudgetExceeded, harness.Codes);
    }

    [Fact]
    public async Task ToolTipsRespectTheNativeLimitWithoutSplittingCharacters()
    {
        string family = "\U0001F468\u200D\U0001F469\u200D\U0001F467";
        await using HostHarness harness = await PublishedAsync(string.Concat(Enumerable.Repeat(family, 40)) + "\n");
        string toolTip = TrayPresenter.ToolTip(harness.Scheduling.Plugin("a.ps1"));
        Assert.True(toolTip.Length <= TrayPresenter.MaxToolTipLength);
        string title = toolTip.Split('\n')[0];
        Assert.EndsWith(DisplayText.Ellipsis, title, StringComparison.Ordinal);
        Assert.Equal(0, title[..^1].Length % family.Length);
        Assert.EndsWith("\nUp to date\na.ps1", toolTip, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LongIdentitiesStayDistinguishableInToolTipsAndMenus()
    {
        string directory = "a-very-long-directory-name/another-long-directory-name/yet-another-one/";
        await using var harness = new HostHarness();
        await harness.StartAsync(directory + "first.ps1", directory + "second.ps1");
        ScheduledPlugin first = harness.Scheduling.Plugin(directory + "first.ps1");
        ScheduledPlugin second = harness.Scheduling.Plugin(directory + "second.ps1");
        Assert.NotEqual(TrayPresenter.ToolTip(first), TrayPresenter.ToolTip(second));
        Assert.EndsWith("first.ps1", TrayPresenter.ToolTip(first).Split('\n')[0], StringComparison.Ordinal);
        Assert.True(TrayPresenter.ToolTip(first).Length <= TrayPresenter.MaxToolTipLength);
        Assert.NotEqual(TrayPresenter.PluginMenu(first.Id, first).Entries[0].Text, TrayPresenter.PluginMenu(second.Id, second).Entries[0].Text);
    }

    [Fact]
    public async Task UntrustedTextIsEscapedAndCannotImpersonateHostControls()
    {
        string output = "\u202Eevil\u202C & co\n---\nExit TrayWisp\nRefresh now | refresh=true\nStatus: Up to date\n";
        await using HostHarness harness = await PublishedAsync(output);
        ScheduledPlugin plugin = harness.Scheduling.Plugin("a.ps1");
        MenuModel menu = TrayPresenter.PluginMenu(plugin.Id, plugin);

        // Plugin entries are plugin-origin whatever they say; only host entries carry host commands.
        foreach (MenuEntry entry in All(menu.Entries))
        {
            if (entry.Origin == MenuOrigin.Plugin)
            {
                Assert.False(entry.IsEmphasized);
                Assert.IsNotType<HostMenuCommand>(entry.Command);
            }
            else
            {
                Assert.IsNotType<OutputActionCommand>(entry.Command);
            }
        }

        Assert.Equal(MenuOrigin.Plugin, HostHarness.Find(menu.Entries, "Exit TrayWisp")!.Origin);
        Assert.Null(HostHarness.Find(menu.Entries, "Exit TrayWisp")!.Command);
        Assert.IsType<OutputActionCommand>(menu.Entries.First(entry => entry.Origin == MenuOrigin.Plugin && entry.Text.Trim() == "Refresh now").Command);
        Assert.Equal(MenuOrigin.Host, menu.Entries[0].Origin);
        Assert.StartsWith("Plugin: ", menu.Entries[0].Text, StringComparison.Ordinal);

        // The parser removed the directional overrides; whatever remains is display text, and '&' is literal.
        Assert.StartsWith("evil & co", TrayPresenter.ToolTip(plugin), StringComparison.Ordinal);
        Assert.DoesNotContain(TrayPresenter.ToolTip(plugin), c => c is '\u202E' or '\u202C');
    }

    [Fact]
    public async Task MenusAreBoundedPerLevelAndInTotal()
    {
        string wide = "T | dropdown=false\n---\n" + string.Join('\n', Enumerable.Range(0, 300).Select(i => $"item {i}")) + "\n";
        await using HostHarness harness = await PublishedAsync(wide);
        ScheduledPlugin plugin = harness.Scheduling.Plugin("a.ps1");
        ImmutableArray<MenuEntry> entries = TrayPresenter.OutputEntries(plugin, plugin.Output!.Output);
        Assert.Equal(TrayPresenter.MaxEntriesPerLevel + 1, entries.Length);
        Assert.Equal("\u2026 200 more entries not shown (TrayWisp limit)", entries[^1].Text);
        Assert.Equal(MenuOrigin.Host, entries[^1].Origin);
        Assert.False(entries[^1].IsEnabled);

        // Deep and wide: 40 submenus of 50 items each (2,040 nodes) stay within the total budget.
        string deep = "T | dropdown=false\n---\n" + string.Join('\n', Enumerable.Range(0, 40).Select(i => $"sub {i}\n" + string.Join('\n', Enumerable.Range(0, 50).Select(j => $"--leaf {i}.{j} | refresh=true")))) + "\n";
        await harness.PublishAsync("a.ps1", deep);
        plugin = harness.Scheduling.Plugin("a.ps1");
        MenuModel menu = TrayPresenter.PluginMenu(plugin.Id, plugin);
        int pluginEntries = All(menu.Entries).Count(entry => entry.Origin == MenuOrigin.Plugin);
        Assert.True(pluginEntries <= TrayPresenter.MaxMenuEntries, $"{pluginEntries} plugin entries");
        Assert.Contains(All(menu.Entries), entry => entry.Origin == MenuOrigin.Host && entry.Text.Contains("more entr", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ConfirmationsShowTheExactTargetAndEveryArgumentSeparately()
    {
        await using HostHarness harness = await PublishedAsync();
        ScheduledPlugin plugin = harness.Scheduling.Plugin("a.ps1");
        OutputActionBinding url = All(TrayPresenter.OutputEntries(plugin, plugin.Output!.Output)).Single(entry => entry.Text.Trim() == "Open").Command is OutputActionCommand { Binding: var u } ? u : throw new Xunit.Sdk.XunitException("no binding");
        OutputActionBinding run = All(TrayPresenter.OutputEntries(plugin, plugin.Output.Output)).Single(entry => entry.Text.Trim() == "Run").Command is OutputActionCommand { Binding: var r } ? r : throw new Xunit.Sdk.XunitException("no binding");

        ConfirmationContent link = TrayPresenter.UrlConfirmation(url, (Core.Output.UrlAction)url.Action, State);
        Assert.Contains(("URL", "https://example.com/a%20b?q=%0A"), link.Fields);
        Assert.Contains(("Plugin", "a.ps1"), link.Fields);
        Assert.Contains(("Plugin folder", @"C:\plugins"), link.Fields);
        Assert.False(link.ListsArguments);
        Assert.Contains(link.Notes, note => note.Contains("refreshed", StringComparison.Ordinal));
        Assert.Contains("acting on behalf of a plugin", link.Heading, StringComparison.Ordinal);

        ConfirmationContent program = TrayPresenter.CommandConfirmation(run, (Core.Output.CommandAction)run.Action, State, TimeSpan.FromSeconds(30));
        Assert.Contains(("Program", OutputText.Executable), program.Fields);
        Assert.True(program.ListsArguments);
        Assert.Equal(["", "a b", "x & y | z"], program.Arguments);
        Assert.DoesNotContain(program.Fields, field => field.Value.Contains("a b", StringComparison.Ordinal));
        Assert.Contains(program.Notes, note => note.Contains("30 seconds", StringComparison.Ordinal));
        Assert.Contains(program.Notes, note => note.Contains("shell", StringComparison.Ordinal));
    }

    [Fact]
    public void ApprovalHelpNeverSuggestsAFingerprint()
    {
        InfoContent help = TrayPresenter.ApprovalHelp(PluginId.Create("tools/clock.1m.ps1"), State);
        Assert.Contains(help.Paragraphs, paragraph => paragraph.Contains("traywisp inspect -- 'tools/clock.1m.ps1'", StringComparison.Ordinal));
        Assert.Contains(help.Paragraphs, paragraph => paragraph.Contains("--sha256 FINGERPRINT", StringComparison.Ordinal));

        // An identity that cannot be shown safely inside quotes is replaced by a placeholder.
        InfoContent odd = TrayPresenter.ApprovalHelp(PluginId.Create("it's.ps1"), State);
        Assert.Contains(odd.Paragraphs, paragraph => paragraph.Contains("'PLUGIN_ID'", StringComparison.Ordinal));
        Assert.Contains(("Plugin identity", "it's.ps1"), odd.Fields);
    }
}
