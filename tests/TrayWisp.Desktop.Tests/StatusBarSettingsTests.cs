using TrayWisp.Core.Output;
using TrayWisp.Core.Plugins;
using TrayWisp.Core.StatusBar;
using TrayWisp.Desktop.Management;
using TrayWisp.Desktop.StatusBar;
using TrayWisp.Desktop.Tray;
using TrayWisp.Runtime.StatusBar;
using TrayWisp.Runtime.Tests.Scheduling;
using Xunit;

namespace TrayWisp.Desktop.Tests;

// The settings window's draft: edited in memory, stored and applied only by Save.
public sealed class StatusBarSettingsTests
{
    private static PluginId Id(string value) => PluginId.Create(value);

    private static async Task<(HostHarness Harness, StatusBarSettingsViewModel View)> OpenAsync(StatusBarReadResult? stored = null, params string[] plugins)
    {
        var harness = new HostHarness(statusBar: stored ?? BarConfig.Loaded("a.ps1,b.ps1||c.ps1"));
        harness.Ops.Add("a.ps1", title: "Alpha");
        harness.Ops.Add("b.ps1");
        harness.Ops.Add("d.1m.py", title: "Delta");
        foreach (string plugin in plugins)
        {
            harness.Ops.Add(plugin);
        }

        await harness.StartAsync();
        harness.Host.OnCommand(new HostMenuCommand(HostCommandKind.ShowStatusBarSettings));
        return (harness, harness.Bar.View!);
    }

    private static async Task SaveAsync(HostHarness harness)
    {
        Assert.True(harness.Bar.View!.SaveCommand.CanExecute(null));
        harness.Bar.View!.SaveCommand.Execute(null);
        await harness.Bar.Ended.WaitAsync(TimeSpan.FromSeconds(30), HostHarness.Token);
    }

    private static BarWidgetItem Item(IEnumerable<BarWidgetItem> list, string id) => list.Single(item => item.Id == Id(id));

    [Fact]
    public async Task TheWindowShowsTheStoredSettingsAndTheTrackedPlugins()
    {
        (HostHarness harness, StatusBarSettingsViewModel view) = await OpenAsync();
        await using (harness)
        {
            Assert.True(view.IsEnabled);
            Assert.False(view.IsDirty);
            Assert.False(view.HasProblems);
            Assert.False(view.SaveCommand.CanExecute(null));
            Assert.False(view.CancelCommand.CanExecute(null));
            Assert.Equal(["d.1m.py"], view.Available.Select(item => item.Identity));
            Assert.Equal(["a.ps1", "b.ps1"], view.Left.Select(item => item.Identity));
            Assert.Equal("Alpha", view.Left[0].Title);
            Assert.Equal("Approval required", view.Left[0].Status);
            Assert.Empty(view.Center);
            Assert.Equal("Not found in the plugin folder now", Assert.Single(view.Right).Status);
            Assert.Equal("36", view.Height);
            Assert.Equal("3 of at most 64 widgets", view.CountText);
            Assert.True(view.Edges[1].IsSelected);
            Assert.True(view.Themes[0].IsSelected);
            Assert.True(view.Monitors[0].IsSelected);
            Assert.Equal(["Consolas", "Segoe UI"], view.Fonts);
        }
    }

    [Fact]
    public async Task EditingChangesTheDraftOnly()
    {
        (HostHarness harness, StatusBarSettingsViewModel view) = await OpenAsync();
        await using (harness)
        {
            int windows = harness.Bars.Windows.Count;
            int placed = harness.Bars.Window.Placed.Count;
            view.Edges[0].IsSelected = true;
            view.Themes[1].IsSelected = true;
            view.Height = "48";
            view.FontSize = "16";
            view.FontFamily = "Consolas";
            view.UseColors = true;
            view.BackgroundColor = "#000000";
            view.ForegroundColor = "#ffffff";
            view.Opacity = "75";
            view.ShowSeparators = false;
            view.AlwaysOnTop = false;
            view.Monitors[1].IsSelected = true;
            Assert.True(view.IsDirty);
            Assert.Empty(view.Problems);
            Assert.Equal(
                (StatusBarEdge.Top, StatusBarTheme.Light, 48, 16, "Consolas", 75, false, false, StatusBarMonitorMode.All),
                (view.Draft.Edge, view.Draft.Appearance.Theme, view.Draft.Appearance.Height, view.Draft.Appearance.FontSize, view.Draft.Appearance.FontFamily, view.Draft.Appearance.BackgroundOpacityPercent, view.Draft.Appearance.ShowSeparators, view.Draft.AlwaysOnTop, view.Draft.Monitors.Mode));
            Assert.Equal(new OutputColor(255, 255, 255), view.Draft.Appearance.Foreground);

            // The preview follows; the bar, the file and the plugins do not.
            Assert.Equal(48, view.PreviewStyle!.Height);
            Assert.Equal(0, harness.BarStore.Saves);
            Assert.Equal(windows, harness.Bars.Windows.Count);
            Assert.Equal(placed, harness.Bars.Window.Placed.Count);
            Assert.Equal(StatusBarEdge.Bottom, harness.Bar.Configuration!.Edge);
            Assert.Equal(0, harness.Ops.EngineCalls);

            await SaveAsync(harness);
            Assert.Equal(view.Draft, harness.BarStore.Stored);
            Assert.False(view.IsDirty);
            Assert.Equal(48, harness.Bars.Window.Bounds!.Value.Height);
            Assert.Equal(StatusTone.Good, view.Report!.Tone);
        }
    }

    [Fact]
    public async Task WidgetsAreAddedOrderedMovedAndRemovedWithoutTouchingTheirPlugins()
    {
        (HostHarness harness, StatusBarSettingsViewModel view) = await OpenAsync();
        await using (harness)
        {
            Assert.False(view.AddCenterCommand.CanExecute(null));
            view.SelectedAvailable = Item(view.Available, "d.1m.py");
            view.AddCenterCommand.Execute(null);
            Assert.Empty(view.Available);
            Assert.Equal("Delta", Assert.Single(view.Center).Title);

            // The new widget is the selected one.
            Assert.Equal(Id("d.1m.py"), view.SelectedCenter!.Id);
            view.ToLeftCommand.Execute(null);
            Assert.Equal(["a.ps1", "b.ps1", "d.1m.py"], view.Left.Select(item => item.Identity));
            Assert.False(view.MoveDownCommand.CanExecute(null));
            view.MoveUpCommand.Execute(null);
            view.MoveUpCommand.Execute(null);
            Assert.Equal(["d.1m.py", "a.ps1", "b.ps1"], view.Left.Select(item => item.Identity));
            Assert.False(view.MoveUpCommand.CanExecute(null));
            view.MoveDownCommand.Execute(null);
            Assert.Equal(["a.ps1", "d.1m.py", "b.ps1"], view.Left.Select(item => item.Identity));
            Assert.False(view.ToLeftCommand.CanExecute(null));
            view.ToRightCommand.Execute(null);
            Assert.Equal(["c.ps1", "d.1m.py"], view.Right.Select(item => item.Identity));
            view.ToCenterCommand.Execute(null);

            // A missing plugin's widget can be removed, and is removed only then.
            view.SelectedRight = Item(view.Right, "c.ps1");
            Assert.Null(view.SelectedCenter);
            view.RemoveCommand.Execute(null);
            Assert.Empty(view.Right);
            Assert.False(view.RemoveCommand.CanExecute(null));
            view.SelectedLeft = Item(view.Left, "a.ps1");
            view.RemoveCommand.Execute(null);
            Assert.Equal(["a.ps1"], view.Available.Select(item => item.Identity));

            await SaveAsync(harness);
            Assert.Equal(new StatusBarLayout([Id("b.ps1")], [Id("d.1m.py")], []), harness.BarStore.Stored!.Layout);
            Assert.Empty(harness.Services.Calls);
            Assert.All(harness.Scheduling.Snapshot.Plugins, plugin => Assert.True(plugin.IsEnabled));
            Assert.Equal(3, harness.Scheduling.Snapshot.Plugins.Length);
        }
    }

    [Fact]
    public async Task ListsFollowThePluginsAndKeepTheSelection()
    {
        (HostHarness harness, StatusBarSettingsViewModel view) = await OpenAsync();
        await using (harness)
        {
            view.SelectedAvailable = Item(view.Available, "d.1m.py");
            view.SelectedLeft = Item(view.Left, "b.ps1");
            harness.Ops.Add("c.ps1", title: "Returned");
            harness.Ops.Add("0.ps1");
            harness.Ops.Delete("b.ps1");
            await harness.Scheduling.RescanAsync();
            await harness.SettleAsync();
            Assert.Equal(["0.ps1", "d.1m.py"], view.Available.Select(item => item.Identity));
            Assert.Equal("Returned", view.Right[0].Title);
            Assert.Equal("Not found in the plugin folder now", view.Left[1].Status);
            Assert.Equal(Id("d.1m.py"), view.SelectedAvailable!.Id);
            Assert.Equal(Id("b.ps1"), view.SelectedLeft!.Id);

            // Lists that lose their selection (as WPF lists do) change nothing.
            view.SelectedAvailable = null;
            view.SelectedLeft = null;
            view.FontFamily = null;
            Assert.Equal(Id("b.ps1"), view.SelectedLeft!.Id);
            Assert.False(view.IsDirty);
        }
    }

    [Theory]
    [InlineData("Height", "abc", "The height must be a whole number.")]
    [InlineData("Height", "", "The height must be a whole number.")]
    [InlineData("Height", "-40", "The height must be a whole number.")]
    [InlineData("Height", "40.5", "The height must be a whole number.")]
    [InlineData("Height", "1e2", "The height must be a whole number.")]
    [InlineData("Height", "NaN", "The height must be a whole number.")]
    [InlineData("Height", "99999999999", "The height must be a whole number.")]
    [InlineData("Height", "81", "The height must be a whole number from 24 to 80.")]
    [InlineData("FontSize", "25", "The font size must be a whole number from 10 to 24.")]
    [InlineData("Opacity", "49", "The background opacity (percent) must be a whole number from 50 to 100.")]
    [InlineData("Margin", "33", "The distance from the edge must be a whole number from 0 to 32.")]
    [InlineData("CornerRadius", "19", "The corner radius must be at most half of the height.")]
    public async Task InvalidValuesAreExplainedAndCannotBeSaved(string field, string value, string problem)
    {
        (HostHarness harness, StatusBarSettingsViewModel view) = await OpenAsync();
        await using (harness)
        {
            BarStyle preview = view.PreviewStyle!;
            typeof(StatusBarSettingsViewModel).GetProperty(field)!.SetValue(view, value);
            Assert.Contains(problem, view.Problems);
            Assert.False(view.SaveCommand.CanExecute(null));
            view.SaveCommand.Execute(null);
            Assert.Equal(0, harness.BarStore.Saves);
            Assert.Same(preview, view.PreviewStyle);

            // Discarded.
            Assert.True(view.CancelCommand.CanExecute(null));
            view.CancelCommand.Execute(null);
            Assert.Empty(view.Problems);
            Assert.False(view.IsDirty);
            Assert.Equal("36", view.Height);
        }
    }

    [Fact]
    public async Task ColoursMustBeWrittenExactlyAndBeReadable()
    {
        (HostHarness harness, StatusBarSettingsViewModel view) = await OpenAsync();
        await using (harness)
        {
            view.UseColors = true;
            Assert.Equal(("#202329", "#E5E7EB"), (view.BackgroundColor, view.ForegroundColor));
            Assert.Empty(view.Problems);
            view.BackgroundColor = "red";
            Assert.Contains("The colours must be written as #RRGGBB.", view.Problems);
            view.BackgroundColor = "#E0E0E0";
            Assert.Contains("contrast", Assert.Single(view.Problems), StringComparison.Ordinal);

            // Enough for large text only.
            view.BackgroundColor = "#FFFFFF";
            view.ForegroundColor = "#808080";
            Assert.Contains("4.5:1", Assert.Single(view.Problems), StringComparison.Ordinal);
            view.ForegroundColor = "#767676";
            Assert.Empty(view.Problems);
            view.UseColors = false;
            Assert.Empty(view.Problems);
            Assert.Null(view.Draft.Appearance.Background);
            view.BackgroundColor = new string('#', 500);
            Assert.Equal(StatusBarSettingsViewModel.MaxFieldLength, view.BackgroundColor.Length);
        }
    }

    [Fact]
    public async Task ResettingChangesOnlyTheDraftAndKeepsTheWidgets()
    {
        StatusBarConfiguration stored = BarConfig.With("a.ps1||b.ps1", StatusBarMonitorSelection.All) with { Edge = StatusBarEdge.Top, Appearance = new StatusBarAppearance { Height = 50 } };
        (HostHarness harness, StatusBarSettingsViewModel view) = await OpenAsync(FakeStatusBarStore.Loaded(stored));
        await using (harness)
        {
            view.ResetCommand.Execute(null);
            Assert.Equal(new StatusBarConfiguration { IsEnabled = true, Layout = stored.Layout }, view.Draft);
            Assert.Equal("36", view.Height);
            Assert.Equal(stored, harness.BarStore.Stored);
            Assert.Equal(0, harness.BarStore.Saves);
            Assert.Equal(50, harness.Bars.Window.Bounds!.Value.Height);
            view.CancelCommand.Execute(null);
            Assert.Equal(stored, view.Draft);
        }
    }

    [Fact]
    public async Task AFailedSaveKeepsTheDraftAndSaysSo()
    {
        (HostHarness harness, StatusBarSettingsViewModel view) = await OpenAsync();
        await using (harness)
        {
            harness.BarStore.SaveFails = StatusBarWriteStatus.Unavailable;
            view.Height = "50";
            await SaveAsync(harness);
            Assert.Equal(StatusTone.Bad, view.Report!.Tone);
            Assert.True(view.IsDirty);
            Assert.Equal("50", view.Height);
            Assert.Equal(36, harness.Bars.Window.Bounds!.Value.Height);
            harness.BarStore.SaveFails = null;
            await SaveAsync(harness);
            Assert.Equal(50, harness.Bars.Window.Bounds!.Value.Height);
        }
    }

    [Fact]
    public async Task AConflictKeepsTheDraftUntilTheStoredSettingsAreReloaded()
    {
        (HostHarness harness, StatusBarSettingsViewModel view) = await OpenAsync();
        await using (harness)
        {
            StatusBarConfiguration external = BarConfig.With("d.1m.py") with { Appearance = new StatusBarAppearance { Height = 60 } };
            harness.BarStore.Stored = external;
            view.Height = "50";
            await SaveAsync(harness);
            Assert.Contains("changed elsewhere", view.Report!.Message, StringComparison.Ordinal);
            Assert.Equal(external, harness.BarStore.Stored);
            Assert.True(view.IsDirty);

            // Trying again does not overwrite it either.
            await SaveAsync(harness);
            Assert.Equal(external, harness.BarStore.Stored);
            view.ReloadCommand.Execute(null);
            await harness.Bar.Ended;
            Assert.Equal(external, view.Draft);
            Assert.False(view.IsDirty);
            Assert.Equal(["d.1m.py"], view.Left.Select(item => item.Identity));
            Assert.Equal(60, harness.Bars.Window.Bounds!.Value.Height);
            view.Height = "50";
            await SaveAsync(harness);
            Assert.Equal(50, harness.BarStore.Stored!.Appearance.Height);
        }
    }

    [Fact]
    public async Task NothingCanBeEditedWhileSaving()
    {
        (HostHarness harness, StatusBarSettingsViewModel view) = await OpenAsync();
        await using (harness)
        {
            harness.BarStore.SaveGate = new Gate();
            view.Height = "50";
            view.SaveCommand.Execute(null);
            await harness.BarStore.SaveGate.Entered;
            Assert.False(view.CanEdit);
            view.Height = "60";
            view.Edges[0].IsSelected = true;
            view.IsEnabled = false;
            Assert.Equal(("50", StatusBarEdge.Bottom, true), (view.Height, view.Draft.Edge, view.Draft.IsEnabled));
            foreach (ManagementCommand command in new[] { view.SaveCommand, view.CancelCommand, view.ResetCommand, view.ReloadCommand })
            {
                Assert.False(command.CanExecute(null));
            }

            harness.BarStore.SaveGate.Release();
            await harness.Bar.Ended;
            Assert.True(view.CanEdit);
            Assert.False(view.IsDirty);
            Assert.Equal(1, harness.BarStore.Saves);
        }
    }

    [Fact]
    public async Task ShowingOrHidingFromTheTrayKeepsUnsavedEdits()
    {
        (HostHarness harness, StatusBarSettingsViewModel view) = await OpenAsync();
        await using (harness)
        {
            view.Height = "50";
            harness.Host.OnCommand(new HostMenuCommand(HostCommandKind.ToggleStatusBar));
            await harness.Bar.Ended;
            Assert.False(harness.BarStore.Stored!.IsEnabled);
            Assert.Equal(36, harness.BarStore.Stored.Appearance.Height);
            Assert.Empty(harness.Bars.Live);
            Assert.False(view.IsEnabled);
            Assert.Equal("50", view.Height);
            Assert.True(view.IsDirty);

            // The next save starts from what the tray saved: no conflict, and nothing lost.
            await SaveAsync(harness);
            Assert.Equal((false, 50), (harness.BarStore.Stored.IsEnabled, harness.BarStore.Stored.Appearance.Height));
        }
    }

    [Fact]
    public async Task ClosingDiscardsTheDraftAndReopeningStartsAnew()
    {
        (HostHarness harness, StatusBarSettingsViewModel view) = await OpenAsync();
        await using (harness)
        {
            view.Height = "50";
            harness.Host.OnCommand(new HostMenuCommand(HostCommandKind.ShowStatusBarSettings));
            Assert.Equal(2, Assert.Single(harness.Bars.Settings).Presented);
            Assert.Same(view, harness.Bar.View);
            Assert.Equal("50", view.Height);

            harness.Bars.Settings[0].CloseByUser();
            Assert.False(harness.Bar.HasSettingsWindow);
            Assert.Equal(0, harness.Bars.Settings[0].Handlers);
            Assert.Equal(0, harness.BarStore.Saves);
            Assert.True(harness.Bars.Window.IsShown);
            Assert.False(harness.Host.State.IsStopping);
            harness.Host.OnCommand(new HostMenuCommand(HostCommandKind.ShowStatusBarSettings));
            Assert.Equal("36", harness.Bar.View!.Height);
            Assert.Equal(2, harness.Bars.Settings.Count);
        }
    }

    [Fact]
    public async Task ASaveThatEndsAfterTheWindowClosedIsAppliedAndReported()
    {
        (HostHarness harness, StatusBarSettingsViewModel view) = await OpenAsync();
        await using (harness)
        {
            harness.BarStore.ResultGate = new Gate();
            view.Height = "50";
            view.SaveCommand.Execute(null);
            await harness.BarStore.ResultGate.Entered;
            harness.Bars.Settings[0].CloseByUser();
            harness.BarStore.ResultGate.Release();
            await harness.Bar.Ended;
            Assert.Equal(50, harness.Bars.Window.Bounds!.Value.Height);
            Assert.Contains(DesktopDiagnosticCode.StatusBarSaved, harness.Codes);
        }
    }

    [Fact]
    public async Task AWindowThatCannotBeShownIsClosedAndCreatedAgain()
    {
        (HostHarness harness, _) = await OpenAsync();
        await using (harness)
        {
            harness.Bars.Settings[0].CloseByUser();
            harness.Bars.FailSettings = true;
            harness.Host.OnCommand(new HostMenuCommand(HostCommandKind.ShowStatusBarSettings));
            Assert.False(harness.Bar.HasSettingsWindow);
            Assert.Contains(DesktopDiagnosticCode.StatusBarSettingsWindowFailed, harness.Codes);

            // Nor closed: it stays owned, and there is never a second one.
            harness.Bars.FailSettingsClose = true;
            harness.Host.OnCommand(new HostMenuCommand(HostCommandKind.ShowStatusBarSettings));
            Assert.True(harness.Bar.HasSettingsWindow);
            int windows = harness.Bars.Settings.Count;
            harness.Bars.ClearFailures();
            harness.Host.OnCommand(new HostMenuCommand(HostCommandKind.ShowStatusBarSettings));
            Assert.Equal(windows, harness.Bars.Settings.Count);
            Assert.Equal(1, harness.Bars.Settings[^1].Presented);
        }
    }

    [Fact]
    public async Task UnknownSettingsCanOnlyBeReloaded()
    {
        (HostHarness harness, StatusBarSettingsViewModel view) = await OpenAsync(FakeStatusBarStore.Failed());
        await using (harness)
        {
            Assert.True(view.HasProblem);
            Assert.False(view.CanEdit);
            view.Height = "50";
            view.IsEnabled = true;
            Assert.False(view.IsDirty);
            Assert.False(view.SaveCommand.CanExecute(null));
            harness.BarStore.ReadFails = StatusBarReadStatus.Corrupt;
            view.ReloadCommand.Execute(null);
            await harness.Bar.Ended;
            Assert.True(view.HasProblem);
            Assert.Equal(StatusTone.Bad, view.Report!.Tone);
            harness.BarStore.ReadFails = null;
            view.ReloadCommand.Execute(null);
            await harness.Bar.Ended;
            Assert.False(view.HasProblem);
            Assert.True(view.CanEdit);
        }
    }

    [Fact]
    public async Task ThePreviewIsFictionalInertAndCreatesNothing()
    {
        (HostHarness harness, StatusBarSettingsViewModel view) = await OpenAsync();
        await using (harness)
        {
            harness.Ops.Approve("a.ps1");
            harness.Scheduling.Scheduler.RequestReconciliation();
            await harness.SettleAsync();
            await harness.PublishAsync("a.ps1", "real output | refresh=true\n");
            int windows = harness.Bars.Windows.Count;
            int runs = harness.Ops.EngineCalls;
            view.SelectedAvailable = Item(view.Available, "d.1m.py");
            view.AddRightCommand.Execute(null);
            Assert.Equal(4, view.Preview.All.Count());
            foreach (BarWidgetView widget in view.Preview.All)
            {
                BarSegment segment = Assert.Single(widget.Segments);
                Assert.StartsWith("Sample ", segment.Text, StringComparison.Ordinal);
                Assert.Null(segment.Binding);
                Assert.StartsWith("Sample text for ", segment.ToolTip, StringComparison.Ordinal);
            }

            Assert.Equal(windows, harness.Bars.Windows.Count);
            Assert.Equal(runs, harness.Ops.EngineCalls);
            Assert.Empty(harness.Urls.Opened);
            Assert.Equal(0, harness.Ops.CommandEngineCalls);
        }
    }

    [Fact]
    public async Task MonitorsAreListedWithTheirStateAndASavedOneIsKept()
    {
        StatusBarMonitor left = FakeBarPlatform.Monitor("L", -2560, -200, 2560, 1440, dpi: 144);
        (HostHarness harness, StatusBarSettingsViewModel view) = await OpenAsync(BarConfig.Loaded("a.ps1", StatusBarMonitorSelection.Selected(@"\\?\DISPLAY#GONE")));
        await using (harness)
        {
            Assert.Equal(4, view.Monitors.Length);
            Assert.StartsWith("Saved monitor (not connected)", view.Monitors[3].Label, StringComparison.Ordinal);
            Assert.True(view.Monitors[3].IsSelected);
            Assert.Contains("not connected", view.StatusText, StringComparison.Ordinal);
            harness.Bars.Monitors.Add(left);
            harness.Bar.Reconcile();
            Assert.Equal("Monitor 2: Monitor L, 2560\u00D71440 at -2560,-200, 150%", view.Monitors[3].Label);
            Assert.False(view.IsDirty);
            view.Monitors[3].IsSelected = true;
            Assert.Equal(StatusBarMonitorSelection.Selected(left.Id), view.Draft.Monitors);
            await SaveAsync(harness);
            Assert.Equal(left.WorkArea.Left + 9, harness.Bars.Window.Bounds!.Value.Left);
        }
    }

    [Fact]
    public async Task AFullLayoutAcceptsNoMoreWidgets()
    {
        string[] ids = [.. Enumerable.Range(0, 64).Select(i => $"w{i}.ps1")];
        (HostHarness harness, StatusBarSettingsViewModel view) = await OpenAsync(BarConfig.Loaded(string.Join(',', ids)));
        await using (harness)
        {
            view.SelectedAvailable = Item(view.Available, "a.ps1");
            Assert.False(view.AddLeftCommand.CanExecute(null));
            view.AddLeftCommand.Execute(null);
            Assert.Equal(64, view.Left.Count);
            Assert.Equal(64, harness.Bars.Window.View.Left.Length);
        }
    }

    [Fact]
    public async Task UntrustedTextIsDisplayTextInTheLists()
    {
        (HostHarness harness, StatusBarSettingsViewModel view) = await OpenAsync(null, "e.ps1");
        await using (harness)
        {
            harness.Ops.Add("f.ps1", title: "T\u200B_&<b>");
            await harness.Scheduling.RescanAsync();
            await harness.SettleAsync();
            Assert.Equal("T\\u200B_&<b>", Item(view.Available, "f.ps1").Title);
            Assert.Equal("e.ps1", Item(view.Available, "e.ps1").Title);
        }
    }
}
