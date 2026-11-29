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

// What the bar shows of the scheduler's snapshots: only what is published now, with the provenance of exactly that publication.
public sealed class StatusBarPublicationTests
{
    private static async Task<HostHarness> StartAsync(string layout, params string[] approved)
    {
        var harness = new HostHarness(statusBar: BarConfig.Loaded(layout));
        await harness.StartAsync(approved);
        return harness;
    }

    private static BarWidgetView Widget(HostHarness harness, string id) => harness.Bars.Window.Widget(id);

    private static void ChangeAppearance(HostHarness harness)
    {
        harness.Bars.RaiseAppearance();
        harness.HostTime.FireNext();
        harness.Dispatcher.RunAll();
    }

    private static void AssertWithdrawn(HostHarness harness, string id, BarWidgetState state)
    {
        BarWidgetView widget = Widget(harness, id);
        Assert.Equal(state, widget.State);
        Assert.Empty(widget.Segments);
        Assert.True(widget.IsPlaceholder);
        Assert.Contains(id, widget.Placeholder, StringComparison.Ordinal);
        Assert.DoesNotContain("14:05", widget.Placeholder + widget.ToolTip + widget.AutomationName, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PublishedTitlesAreShownInOrderWithTheirExactActions()
    {
        await using HostHarness harness = await StartAsync("||a.ps1", "a.ps1");
        AssertWithdrawn(harness, "a.ps1", BarWidgetState.NoOutput);
        await harness.PublishAsync("a.ps1", "14:05 | refresh=true\nSecond\nThird | href=https://example.com/x\n---\nItem\n");
        BarWidgetView widget = Widget(harness, "a.ps1");
        Assert.Equal(BarWidgetState.Output, widget.State);
        Assert.Equal(["14:05", "Second", "Third"], widget.Segments.Select(segment => segment.Text));
        PublishedPluginOutput output = harness.Scheduling.Plugin("a.ps1").Output!;
        for (int i = 0; i < 3; i++)
        {
            OutputActionBinding? binding = widget.Segments[i].Binding;
            if (i == 1)
            {
                Assert.Null(binding);
                continue;
            }

            Assert.Same(output.Output.Titles[i].Item, binding!.Item);
            Assert.Equal(output.RunId, binding.RunId);
            Assert.Equal(output.Approval, binding.Approval);
            Assert.Equal(PluginId.Create("a.ps1"), binding.PluginId);
        }
    }

    [Fact]
    public async Task EveryReasonToWithdrawOutputRemovesTheOldTextAndItsActions()
    {
        // Revoked.
        await using (HostHarness harness = await StartAsync("a.ps1", "a.ps1"))
        {
            await harness.PublishAsync("a.ps1", "14:05 | refresh=true\n");
            harness.Ops.Revoke("a.ps1");
            harness.Scheduling.Scheduler.RequestReconciliation();
            await harness.SettleAsync();
            AssertWithdrawn(harness, "a.ps1", BarWidgetState.PendingApproval);
        }

        // Changed content.
        await using (HostHarness harness = await StartAsync("a.ps1", "a.ps1"))
        {
            await harness.PublishAsync("a.ps1", "14:05\n");
            harness.Ops.Modify("a.ps1");
            harness.Scheduling.Scheduler.RequestReconciliation();
            await harness.SettleAsync();
            AssertWithdrawn(harness, "a.ps1", BarWidgetState.PendingApproval);
        }

        // Disabled.
        await using (HostHarness harness = await StartAsync("a.ps1", "a.ps1"))
        {
            await harness.PublishAsync("a.ps1", "14:05\n");
            harness.Scheduling.Scheduler.SetEnabled(PluginId.Create("a.ps1"), enabled: false);
            await harness.SettleAsync();
            AssertWithdrawn(harness, "a.ps1", BarWidgetState.Disabled);
        }

        // Removed.
        await using (HostHarness harness = await StartAsync("a.ps1", "a.ps1"))
        {
            await harness.PublishAsync("a.ps1", "14:05\n");
            harness.Ops.Delete("a.ps1");
            await harness.Scheduling.RescanAsync();
            await harness.SettleAsync();
            AssertWithdrawn(harness, "a.ps1", BarWidgetState.Missing);
        }

        // Not confirmed by the latest scan.
        await using (HostHarness harness = await StartAsync("a.ps1", "a.ps1"))
        {
            await harness.PublishAsync("a.ps1", "14:05\n");
            harness.Ops.ScanComplete = false;
            harness.Ops.Delete("a.ps1");
            await harness.Scheduling.RescanAsync();
            await harness.SettleAsync();
            AssertWithdrawn(harness, "a.ps1", BarWidgetState.Unavailable);
        }

        // The plugin folder is gone.
        await using (HostHarness harness = await StartAsync("a.ps1", "a.ps1"))
        {
            await harness.PublishAsync("a.ps1", "14:05\n");
            harness.Ops.RootProblem = new SchedulerDiagnostic(PluginDiagnosticSeverity.Error, SchedulerDiagnosticCode.RootUnavailable, "gone", null);
            await harness.Scheduling.RescanAsync();
            await harness.SettleAsync();
            AssertWithdrawn(harness, "a.ps1", BarWidgetState.Unavailable);
        }

        // A failed run.
        await using (HostHarness harness = await StartAsync("a.ps1", "a.ps1"))
        {
            await harness.PublishAsync("a.ps1", "14:05\n");
            harness.Scheduling.Refresh("a.ps1");
            await harness.AdvanceAsync(PluginSchedulingPolicy.MinimumRelaunchDelay);
            await harness.Scheduling.CompleteAsync("a.ps1", RunOutcome.Failed);
            await harness.SettleAsync();
            AssertWithdrawn(harness, "a.ps1", BarWidgetState.Failed);
        }

        // A cleanup that could not be confirmed.
        await using (HostHarness harness = await StartAsync("a.ps1", "a.ps1"))
        {
            await harness.PublishAsync("a.ps1", "14:05\n");
            harness.Scheduling.Refresh("a.ps1");
            await harness.AdvanceAsync(PluginSchedulingPolicy.MinimumRelaunchDelay);
            await harness.Scheduling.CompleteAsync("a.ps1", RunOutcome.CleanupIncomplete);
            await harness.SettleAsync();
            AssertWithdrawn(harness, "a.ps1", BarWidgetState.CleanupBlocked);
        }
    }

    [Fact]
    public async Task StatesThatRunNothingArePlaceholdersAndNotActionable()
    {
        await using HostHarness harness = await StartAsync("pending.ps1,missing.ps1,js.rb|busy.ps1|disabled.ps1", "busy.ps1", "disabled.ps1");
        harness.Ops.Add("pending.ps1");
        harness.Scheduling.Scheduler.SetEnabled(PluginId.Create("disabled.ps1"), enabled: false);
        await harness.Scheduling.RescanAsync();
        harness.Scheduling.Refresh("busy.ps1");
        await harness.AdvanceAsync(PluginSchedulingPolicy.MinimumRelaunchDelay);
        AssertWithdrawn(harness, "pending.ps1", BarWidgetState.PendingApproval);
        AssertWithdrawn(harness, "missing.ps1", BarWidgetState.Missing);
        AssertWithdrawn(harness, "busy.ps1", BarWidgetState.Busy);
        AssertWithdrawn(harness, "disabled.ps1", BarWidgetState.Disabled);

        // Every state has its own words.
        Assert.Equal(Enum.GetValues<BarWidgetState>().Length, Enum.GetValues<BarWidgetState>().Select(BarPresenter.StateText).Distinct().Count());
        foreach (string id in new[] { "pending.ps1", "missing.ps1", "busy.ps1", "disabled.ps1" })
        {
            harness.Bars.Window.Click(id);
            Assert.NotNull(harness.Bars.Window.Menu);
            Assert.False(harness.Host.Actions.IsBusy);
        }
    }

    [Fact]
    public async Task ACheckInProgressShowsNoOutput()
    {
        await using HostHarness harness = await StartAsync("a.ps1", "a.ps1");
        await harness.PublishAsync("a.ps1", "14:05\n");
        harness.Ops.RootProblem = new SchedulerDiagnostic(PluginDiagnosticSeverity.Error, SchedulerDiagnosticCode.RootUnavailable, "gone", null);
        await harness.Scheduling.RescanAsync();
        harness.Ops.RootProblem = null;
        harness.Ops.CheckGate = new Gate();
        harness.Scheduling.Scheduler.RequestRescan();
        await harness.Scheduling.WaitForAsync(snapshot => snapshot.Find(PluginId.Create("a.ps1"))!.Eligibility == PluginEligibility.AwaitingTrustCheck);
        for (int i = 0; i < 500 && Widget(harness, "a.ps1").State != BarWidgetState.AwaitingTrustCheck; i++)
        {
            await Task.Delay(1, HostHarness.Token);
            harness.Dispatcher.RunAll();
        }

        AssertWithdrawn(harness, "a.ps1", BarWidgetState.AwaitingTrustCheck);
        harness.Ops.CheckGate.Release();
        await harness.SettleAsync();
    }

    [Fact]
    public async Task AFaultedAHaltedAndAStoppedSchedulerShowNoOutput()
    {
        await using HostHarness harness = await StartAsync("a.ps1", "a.ps1");
        await harness.PublishAsync("a.ps1", "14:05\n");
        PluginSchedulerSnapshot now = harness.Scheduling.Snapshot;
        ScheduledPlugin plugin = harness.Scheduling.Plugin("a.ps1");
        Assert.NotNull(plugin.Output);
        PluginSchedulerSnapshot With(SchedulerLifecycle lifecycle, bool halted) => new(now.Revision, now.CreatedAtUtc, lifecycle, now.Root, now.Plugins, now.Discovery, [], 4, 0, [], halted, 0, []);

        // Whatever a snapshot still holds then.
        Assert.Equal(BarWidgetState.Output, BarPresenter.State(plugin, With(SchedulerLifecycle.Running, halted: false)));
        Assert.Equal(BarWidgetState.Halted, BarPresenter.State(plugin, With(SchedulerLifecycle.Running, halted: true)));
        Assert.Equal(BarWidgetState.Halted, BarPresenter.State(plugin, With(SchedulerLifecycle.Faulted, halted: true)));
        Assert.Equal(BarWidgetState.Stopped, BarPresenter.State(plugin, With(SchedulerLifecycle.Stopping, halted: false)));
        Assert.Equal(BarWidgetState.Stopped, BarPresenter.State(plugin, With(SchedulerLifecycle.Stopped, halted: false)));
        Assert.Equal(BarWidgetState.Stopped, BarPresenter.State(plugin, With(SchedulerLifecycle.NotStarted, halted: false)));
        BarStyle style = BarStyle.Resolve(BarConfig.With("a.ps1"), harness.Bars.GetTheme(), _ => true);
        BarView view = BarPresenter.Present(With(SchedulerLifecycle.Faulted, halted: true), HostHarness.State, BarConfig.With("a.ps1"), style, _ => true);
        Assert.Empty(Assert.Single(view.Left).Segments);
    }

    [Fact]
    public async Task AReturningPluginPassesTheSchedulersOwnChecks()
    {
        await using HostHarness harness = await StartAsync("a.ps1", "a.ps1");
        await harness.PublishAsync("a.ps1", "14:05 | refresh=true\n");
        OutputActionBinding old = Widget(harness, "a.ps1").Segments[0].Binding!;
        harness.Ops.Delete("a.ps1");
        await harness.Scheduling.RescanAsync();
        await harness.SettleAsync();
        AssertWithdrawn(harness, "a.ps1", BarWidgetState.Missing);
        Assert.Equal([PluginId.Create("a.ps1")], harness.Bar.Configuration!.Layout.Left);

        // Other content under the same identity: not approved, whatever the layout says.
        harness.Ops.Add("a.ps1", content: 2);
        await harness.Scheduling.RescanAsync();
        await harness.SettleAsync();
        AssertWithdrawn(harness, "a.ps1", BarWidgetState.PendingApproval);
        harness.Bars.Window.Raise(new BarWidgetInput(PluginId.Create("a.ps1"), new BarSegment("14:05", "", true, null, null, null, old), WantsMenu: false));
        await harness.CompleteActionAsync();
        await harness.AdvanceAsync(TimeSpan.FromMinutes(1));
        Assert.Equal(1, harness.Ops.Launches("a.ps1"));
    }

    [Fact]
    public async Task TheSameTextWithANewActionOrApprovalIsANewBinding()
    {
        await using HostHarness harness = await StartAsync("a.ps1", "a.ps1");
        await harness.PublishAsync("a.ps1", "Run | shell=\"C:\\Tools\\tool.exe\" param1=one\n");
        OutputActionBinding first = Widget(harness, "a.ps1").Segments[0].Binding!;
        await harness.PublishAsync("a.ps1", "Run | shell=\"C:\\Tools\\tool.exe\" param1=two\n");
        BarWidgetView second = Widget(harness, "a.ps1");
        Assert.Equal("Run", second.Segments[0].Text);
        Assert.Equal("two", Assert.Single(((CommandAction)second.Segments[0].Binding!.Action).Arguments));
        Assert.NotEqual(first.RunId, second.Segments[0].Binding!.RunId);

        // A new approval of the same content: another generation.
        harness.Ops.Revoke("a.ps1");
        harness.Scheduling.Scheduler.RequestReconciliation();
        await harness.SettleAsync();
        harness.Ops.Approve("a.ps1");
        harness.Scheduling.Scheduler.RequestReconciliation();
        await harness.SettleAsync();
        await harness.PublishAsync("a.ps1", "Run | shell=\"C:\\Tools\\tool.exe\" param1=two\n");
        OutputActionBinding third = Widget(harness, "a.ps1").Segments[0].Binding!;
        Assert.NotEqual(second.Segments[0].Binding!.Approval, third.Approval);
        Assert.Equal(OutputActionBindingStatus.Current, harness.Scheduling.Scheduler.CheckActionBinding(third));
        Assert.Equal(OutputActionBindingStatus.Stale, harness.Scheduling.Scheduler.CheckActionBinding(second.Segments[0].Binding!));
    }

    [Fact]
    public async Task OutputWithoutATitleStaysReachable()
    {
        await using HostHarness harness = await StartAsync("a.ps1", "a.ps1");
        await harness.PublishAsync("a.ps1", "---\nItem | refresh=true\n");
        BarWidgetView widget = Widget(harness, "a.ps1");
        Assert.Equal(BarWidgetState.NoTitle, widget.State);
        Assert.Equal("a.ps1: no title", widget.Placeholder);
        harness.Bars.Window.Click("a.ps1");
        Assert.NotNull(HostHarness.Find(harness.Bars.Window.Menu!.Entries, "Item"));
    }

    [Fact]
    public async Task TitlesAreBoundedPerWidgetAndPerBarAndReportedOnce()
    {
        string[] ids = [.. Enumerable.Range(0, 10).Select(i => $"p{i}.ps1")];
        await using HostHarness harness = new(new PluginSchedulerOptions { MaxConcurrency = 8 }, statusBar: BarConfig.Loaded(string.Join(',', ids)));
        await harness.StartAsync(ids);
        string titles = string.Concat(Enumerable.Range(0, 20).Select(i => $"T{i}\n"));
        await harness.PublishAsync(ids[0], titles);
        Assert.Equal(16, Widget(harness, ids[0]).Segments.Length);
        Assert.Contains("4 more title(s) not shown", Widget(harness, ids[0]).Segments[0].ToolTip, StringComparison.Ordinal);
        foreach (string id in ids[1..])
        {
            await harness.PublishAsync(id, titles);
        }

        BarView view = harness.Bars.Window.View;
        Assert.Equal(BarPresenter.MaxTitles, view.All.Sum(widget => widget.Segments.Length));
        Assert.Equal(200 - 128, view.OmittedTitles);
        Assert.Equal(BarWidgetState.NoTitle, view.Left[8].State);
        Assert.Equal(BarWidgetState.NoTitle, view.Left[9].State);
        Assert.Contains("20 more title(s) not shown", view.Left[9].ToolTip, StringComparison.Ordinal);
        Assert.Single(harness.Codes, DesktopDiagnosticCode.StatusBarTitlesOmitted);

        // Ended, and begun again: reported again.
        foreach (string id in ids)
        {
            await harness.PublishAsync(id, "one\n");
        }

        await harness.PublishAsync(ids[0], titles);
        Assert.Equal(2, harness.Codes.Count(code => code == DesktopDiagnosticCode.StatusBarTitlesOmitted));
    }

    [Fact]
    public async Task LabelsAndTooltipsAreBoundedEscapedAndNamedByTheHost()
    {
        await using HostHarness harness = await StartAsync("a.ps1,b.ps1", "a.ps1", "b.ps1");
        await harness.PublishAsync("a.ps1", new string('x', 2000) + " | tooltip=\"" + new string('y', 900) + "\"\n");
        BarSegment segment = Widget(harness, "a.ps1").Segments[0];
        Assert.Equal(200, segment.Text.Length);
        Assert.EndsWith("\u2026", segment.Text, StringComparison.Ordinal);
        Assert.True(segment.ToolTip.Length <= 256);
        Assert.StartsWith("a.ps1\n", segment.ToolTip, StringComparison.Ordinal);

        // Display preferences of the parser, then the host's policy for invisible and reordering characters.
        await harness.PublishAsync("b.ps1", "  \U0001F469\u200D\U0001F469\u200D\U0001F467\u200D\U0001F466\U0001F469\u200D\U0001F469\u200D\U0001F467\u200D\U0001F466 tail | length=1\nA\u200BB\u200F | tooltip=\"t\u200B\"\n");
        Assert.Equal("\U0001F469\u200D\U0001F469\u200D\U0001F467\u200D\U0001F466\u2026", Widget(harness, "b.ps1").Segments[0].Text);
        Assert.Equal("A\\u200BB\\u200F", Widget(harness, "b.ps1").Segments[1].Text);
        Assert.Contains("t\\u200B", Widget(harness, "b.ps1").Segments[1].ToolTip, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FormattingHintsAreAppliedOnlyWithinTheBarsLimits()
    {
        await using HostHarness harness = await StartAsync("a.ps1", "a.ps1");
        await harness.PublishAsync("a.ps1", "Light on dark | color=black,white size=12 font=Consolas\nUnreadable | color=#101010\nTiny | size=1\nHuge | size=200\nEvil | font=\"file:///C:/evil.ttf#Evil\"\nList | font=\"Consolas, Segoe UI\"\nMissing | font=\"No Such Font\"\nPlain\n");
        ImmutableArray<BarSegment> segments = Widget(harness, "a.ps1").Segments;
        Assert.Equal(new OutputColor(255, 255, 255), segments[0].Color);
        Assert.Equal(16, segments[0].FontSize);
        Assert.Equal("Consolas", segments[0].FontFamily);
        Assert.Null(segments[1].Color);
        Assert.Equal(10, segments[2].FontSize);
        Assert.Equal(24, segments[3].FontSize);
        Assert.Null(segments[4].FontFamily);
        Assert.Null(segments[5].FontFamily);
        Assert.Null(segments[6].FontFamily);
        Assert.Equal((null, null, null), (segments[7].Color, segments[7].FontSize, segments[7].FontFamily));
        Assert.Equal(4, harness.Bars.Window.View.IgnoredFormats);
        Assert.Single(harness.Codes, DesktopDiagnosticCode.StatusBarFormatIgnored);

        // The other colour on a light bar, and none in high contrast.
        harness.Bars.Theme = ThemeKind.Light;
        ChangeAppearance(harness);
        Assert.Equal(new OutputColor(0, 0, 0), Widget(harness, "a.ps1").Segments[0].Color);
        harness.Bars.Theme = ThemeKind.HighContrast;
        ChangeAppearance(harness);
        Assert.All(Widget(harness, "a.ps1").Segments, segment => Assert.Null(segment.Color));
        Assert.Equal(1, harness.Bars.Window.Style!.BackgroundOpacity);
        Assert.Equal(new OutputColor(0, 0, 0), harness.Bars.Window.Style.Background);
    }

    [Fact]
    public void HighContrastTakesPrecedenceOverEverythingConfigured()
    {
        StatusBarConfiguration configuration = BarConfig.With(string.Empty) with { Appearance = new StatusBarAppearance { Theme = StatusBarTheme.Light, Background = new OutputColor(1, 2, 3), Foreground = new OutputColor(250, 250, 250), BackgroundOpacityPercent = 50 } };
        var black = new OutputColor(0, 0, 0);
        var white = new OutputColor(255, 255, 255);
        BarStyle contrast = BarStyle.Resolve(configuration, new BarTheme(ThemeKind.HighContrast, black, white, white), _ => true);
        Assert.Equal((black, white, 1d), (contrast.Background, contrast.Foreground, contrast.BackgroundOpacity));
        BarStyle custom = BarStyle.Resolve(configuration, new BarTheme(ThemeKind.Light, black, white, white), _ => true);
        Assert.Equal((new OutputColor(1, 2, 3), 0.5), (custom.Background, custom.BackgroundOpacity));
        Assert.True(custom.IsDark);

        // Every text colour the bar chooses itself is readable on it.
        foreach (ThemeKind kind in Enum.GetValues<ThemeKind>())
        {
            foreach (StatusBarTheme theme in Enum.GetValues<StatusBarTheme>())
            {
                BarStyle style = BarStyle.Resolve(new StatusBarConfiguration { Appearance = new StatusBarAppearance { Theme = theme } }, new BarTheme(kind, black, white, white), _ => true);
                foreach (OutputColor color in new[] { style.Foreground, style.Muted, style.Accent })
                {
                    Assert.True(StatusBarContrast.Ratio(color, style.Background) >= 4.5, $"{kind} {theme} {color} on {style.Background}");
                }
            }
        }

        Assert.Equal("Segoe UI", BarStyle.Resolve(configuration with { Appearance = configuration.Appearance with { FontFamily = "Not Installed" } }, new BarTheme(ThemeKind.Dark, black, white, white), _ => false).FontFamily);
    }

    // Muted and accent text of every acceptable pair of configured colours, also of those that only just are.
    [Fact]
    public void MutedAndAccentTextIsReadableOnEveryAcceptableBackground()
    {
        var theme = new BarTheme(ThemeKind.Dark, new OutputColor(0, 0, 0), new OutputColor(255, 255, 255), new OutputColor(255, 255, 255));
        int checkedPairs = 0;
        int justAcceptable = 0;
        byte[] levels = [0, 60, 100, 118, 140, 200, 255];
        OutputColor[] colors = [.. levels.SelectMany(red => levels.SelectMany(green => levels.Select(blue => new OutputColor(red, green, blue))))];
        foreach (OutputColor background in colors)
        {
            foreach (OutputColor foreground in colors)
            {
                StatusBarConfiguration configuration = new() { Appearance = new StatusBarAppearance { Background = background, Foreground = foreground } };
                double ratio = StatusBarContrast.Ratio(background, foreground);
                Assert.Equal(ratio >= 4.5, configuration.Validate().IsEmpty);
                if (ratio < 4.5)
                {
                    continue;
                }

                checkedPairs++;
                justAcceptable += ratio < 4.8 ? 1 : 0;
                BarStyle style = BarStyle.Resolve(configuration, theme, _ => true);
                Assert.Equal((background, foreground), (style.Background, style.Foreground));
                Assert.True(StatusBarContrast.Ratio(style.Muted, background) >= 4.5 && StatusBarContrast.Ratio(style.Accent, background) >= 4.5, $"{foreground} on {background}");
            }
        }

        Assert.True(checkedPairs > 1000 && justAcceptable > 100);
    }

    // A hint between the former 3:1 and 4.5:1 is not used either; the bar's own colour is.
    [Fact]
    public async Task AColourHintWithoutEnoughContrastFallsBackToTheBarsOwnColour()
    {
        await using HostHarness harness = await StartAsync("a.ps1", "a.ps1");
        await harness.PublishAsync("a.ps1", "Enough | color=#8B8B8B\nTooLittle | color=#6E6E6E\nOff | color=#FFFFFF disabled=true\n");
        ImmutableArray<BarSegment> segments = Widget(harness, "a.ps1").Segments;
        OutputColor background = harness.Bars.Window.Style!.Background;
        Assert.InRange(StatusBarContrast.Ratio(new OutputColor(0x8B, 0x8B, 0x8B), background), 4.5, 4.8);
        Assert.InRange(StatusBarContrast.Ratio(new OutputColor(0x6E, 0x6E, 0x6E), background), 3, 4.49);
        Assert.Equal(new OutputColor(0x8B, 0x8B, 0x8B), segments[0].Color);
        Assert.Null(segments[1].Color);
        Assert.Equal(1, harness.Bars.Window.View.IgnoredFormats);

        // The system's colours in high contrast are used as they are.
        harness.Bars.Theme = ThemeKind.HighContrast;
        ChangeAppearance(harness);
        Assert.Null(Widget(harness, "a.ps1").Segments[0].Color);
        Assert.Equal(new OutputColor(255, 255, 255), harness.Bars.Window.Style!.Muted);
    }

    [Fact]
    public async Task ManyRevisionsAreShownAsTheLatestOneOnly()
    {
        await using HostHarness harness = await StartAsync("a.ps1", "a.ps1");
        await harness.PublishAsync("a.ps1", "first\n");
        int applied = harness.Bars.Window.Views.Count;
        for (int i = 0; i < 20; i++)
        {
            harness.Scheduling.Scheduler.SetEnabled(PluginId.Create("a.ps1"), enabled: i % 2 == 1);
        }

        await harness.Scheduling.SettleAsync();
        harness.Dispatcher.RunAll();
        await harness.SettleAsync();
        Assert.InRange(harness.Bars.Window.Views.Count - applied, 1, 8);
        Assert.Equal(harness.Scheduling.Plugin("a.ps1").Output is null, Widget(harness, "a.ps1").Segments.IsEmpty);

        // An older snapshot never comes back.
        BarView current = harness.Bars.Window.View;
        harness.Host.Apply(harness.Scheduling.Snapshot);
        Assert.Same(current, harness.Bars.Window.View);
    }

    [Fact]
    public async Task NoMonitorAndNoWidgetRunsAnythingByItself()
    {
        var harness = new HostHarness(statusBar: BarConfig.Loaded("a.ps1,b.ps1|c.ps1", StatusBarMonitorSelection.All));
        await using (harness)
        {
            harness.Bars.Monitors = [FakeBarPlatform.Primary(), FakeBarPlatform.Monitor("B", 1920, 0, 1920, 1080), FakeBarPlatform.Monitor("C", -1920, 0, 1920, 1080)];
            await harness.StartAsync("a.ps1", "b.ps1");
            Assert.Equal(3, harness.Bars.Live.Count());
            await harness.PublishAsync("a.ps1", "14:05\n");
            Assert.Equal(1, harness.Ops.EngineCalls);
            Assert.All(harness.Bars.Live, window => Assert.Equal("14:05", window.Widget("a.ps1").Segments[0].Text));

            // One immutable view for all of them.
            Assert.Single(harness.Bars.Live.Select(window => window.View).Distinct());
            await harness.AdvanceAsync(TimeSpan.FromMinutes(5));
            Assert.Equal(1, harness.Ops.EngineCalls);
        }
    }

    [Fact]
    public async Task AddingAWidgetApprovesAndEnablesNothing()
    {
        await using HostHarness harness = await StartAsync("a.ps1");
        harness.Ops.Add("a.ps1");
        await harness.Scheduling.RescanAsync();
        harness.Scheduling.Scheduler.SetEnabled(PluginId.Create("a.ps1"), enabled: false);
        await harness.SettleAsync();
        harness.Bar.Save(harness.Bar.Configuration! with { Layout = StatusBarLayout.Empty }, harness.Bar.Revision!);
        await harness.Bar.Ended;
        harness.Bar.Save(BarConfig.With("a.ps1"), harness.Bar.Revision!);
        await harness.Bar.Ended;
        await harness.SettleAsync();
        Assert.Null(harness.Ops.ApprovalOf("a.ps1"));
        Assert.False(harness.Scheduling.Plugin("a.ps1").IsEnabled);
        Assert.Equal(0, harness.Ops.EngineCalls);
        Assert.Equal(0, harness.Services.Count("Approve"));
    }
}
