using TrayWisp.Core.Plugins;
using TrayWisp.Core.Scheduling;
using TrayWisp.Desktop.Management;
using TrayWisp.Desktop.Tray;
using TrayWisp.Runtime.Preferences;
using TrayWisp.Runtime.Scheduling;
using TrayWisp.Runtime.Tests.Scheduling;
using Xunit;

namespace TrayWisp.Desktop.Tests;

// Preferences where what was requested, what was committed and what holds in this session differ: the policy's capacity, a
// newer request while an older one is being saved, the capacity of the unsaved list, cancelled saves, unknown preferences.
// Launches are counted at the fake engine, saves at the fake store.
public sealed class ManagementPreferenceTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static PluginId Id(string value) => PluginId.Create(value);

    private static string LastMessage(HostHarness harness) => harness.Management.Reports[0].Message;

    private static PluginSchedulerOptions Options(PluginEnablement enablement) =>
        new() { ShutdownTimeout = TimeSpan.FromSeconds(5), InitialEnablement = enablement };

    private static IEnumerable<PluginId> Others(int count) => Enumerable.Range(0, count).Select(i => Id($"other{i}.ps1"));

    private static HostHarness UnknownPreferences(PluginSchedulerOptions? options = null) =>
        new(options ?? Options(FakeManagementServices.Corrupt().Enablement), preferences: FakeManagementServices.Corrupt());

    private static bool Says(HostHarness harness, string text) => harness.View.Conditions.Any(condition => condition.Contains(text, StringComparison.Ordinal));

    // Disables a (saved), then starts enabling it and holds the save.
    private static async Task<ManagementViewModel> StartEnablingAsync(HostHarness harness, string id)
    {
        ManagementViewModel view = harness.Open(id);
        view.DisableCommand.Execute(null);
        await harness.CompleteManagementAsync();
        Assert.Equal([Id(id)], harness.Services.SavedDisabled);
        harness.Services.SaveGate = new Gate();
        view.EnableCommand.Execute(null);
        await harness.Services.SaveGate.Entered;
        return view;
    }

    // While another operation holds the slot: nothing can be saved, so each is remembered as not saved.
    private static void FillUnsaved(HostHarness harness)
    {
        Assert.NotNull(harness.Management.Mutation);
        foreach (PluginId id in Others(ManagementController.MaxUnsaved))
        {
            harness.Management.Disable(id);
        }

        Assert.Equal(ManagementController.MaxUnsaved, harness.Management.UnsavedCount);
        Assert.False(harness.Management.UnsavedOverflow);
    }

    // The policy's capacity -----------------------------------------------------------------------------------------------

    [Fact]
    public async Task DisablingBeyondTheCapacityIsReportedAsDisablingEverything()
    {
        await using var harness = new HostHarness(Options(PluginEnablement.Except(Others(PluginEnablement.MaxExceptions))));
        await harness.StartAsync("a.1m.ps1", "b.1m.ps1");
        FakeRun other = harness.Ops.LastRun("b.1m.ps1");
        ManagementViewModel view = harness.Open("a.1m.ps1");
        view.DisableCommand.Execute(null);
        await harness.CompleteManagementAsync();

        // The requested preference was saved, and only that one; every plugin is disabled in this session, and that is said.
        Assert.Equal([Id("a.1m.ps1")], harness.Services.SavedDisabled);
        Assert.Contains(harness.Management.Reports, report => report.Message.StartsWith("EVERY plugin was disabled", StringComparison.Ordinal) && report.Tone == StatusTone.Bad);
        Assert.Contains(DesktopDiagnosticCode.EnablementLimitReached, harness.Codes);
        Assert.True(Says(harness, "Every plugin was disabled"));
        Assert.True(other.IsCompleted);
        Assert.False(harness.Scheduling.Plugin("b.1m.ps1").IsEnabled);
        await harness.AdvanceAsync(TimeSpan.FromMinutes(5));
        Assert.Equal(2, harness.Ops.EngineCalls);

        // Enabling the other one again is an explicit request for it alone.
        view.Select(Id("b.1m.ps1"));
        view.EnableCommand.Execute(null);
        await harness.CompleteManagementAsync();
        Assert.StartsWith("Enabled.", LastMessage(harness), StringComparison.Ordinal);
        Assert.True(harness.Scheduling.Plugin("b.1m.ps1").IsEnabled);
        Assert.False(harness.Scheduling.Plugin("a.1m.ps1").IsEnabled);
        await harness.SettleAsync();
        Assert.Equal(2, harness.Ops.Launches("b.1m.ps1"));
    }

    [Fact]
    public async Task AnEnableThatWasSavedButRefusedInMemoryIsReportedAsExactlyThat()
    {
        PluginEnablement full = Others(PluginEnablement.MaxExceptions).Aggregate(PluginEnablement.AllDisabled, static (current, id) => current.With(id, enabled: true));
        await using var harness = new HostHarness(Options(full));
        harness.Ops.AutoComplete = _ => RunOutcome.Succeeded;
        await harness.StartAsync("a.1m.ps1");
        ManagementViewModel view = harness.Open("a.1m.ps1");
        view.EnableCommand.Execute(null);
        await harness.CompleteManagementAsync();
        Assert.Contains("Save a.1m.ps1 True", harness.Services.Calls);
        Assert.StartsWith("The preference was saved as enabled, but the plugin was NOT enabled", LastMessage(harness), StringComparison.Ordinal);
        Assert.Contains("restart", LastMessage(harness), StringComparison.Ordinal);
        Assert.Equal(StatusTone.Attention, harness.Management.Reports[0].Tone);
        Assert.DoesNotContain(harness.Management.Reports, report => report.Message.StartsWith("Enabled.", StringComparison.Ordinal));
        await harness.AdvanceAsync(TimeSpan.FromMinutes(5));
        Assert.False(harness.Scheduling.Plugin("a.1m.ps1").IsEnabled);
        Assert.False(view.RunCommand.CanExecute(null));
        Assert.Equal(0, harness.Ops.EngineCalls);
    }

    [Fact]
    public async Task PreferencesThatBecomeTooManyWhenReloadedDisableEverythingAndSaySo()
    {
        await using HostHarness harness = UnknownPreferences();
        harness.Ops.AutoComplete = _ => RunOutcome.Succeeded;
        await harness.StartAsync("a.1m.ps1", "b.1m.ps1");
        harness.Open("a.1m.ps1");
        harness.Services.SaveFails = PreferenceWriteStatus.Unavailable;
        harness.Management.Disable(Id("b.1m.ps1"));
        await harness.CompleteManagementAsync();
        harness.Services.Preferences = new PreferenceReadResult(PreferenceReadStatus.Loaded, PluginEnablement.Except(Others(PluginEnablement.MaxExceptions)), diagnostic: null);
        harness.View.ReloadPreferencesCommand.Execute(null);
        await harness.CompleteManagementAsync();
        Assert.Contains("EVERY plugin stays disabled", LastMessage(harness), StringComparison.Ordinal);
        Assert.DoesNotContain(DesktopDiagnosticCode.PreferencesReloaded, harness.Codes);
        Assert.True(Says(harness, "Every plugin was disabled"));
        await harness.AdvanceAsync(TimeSpan.FromMinutes(5));
        Assert.Equal(0, harness.Ops.EngineCalls);
    }

    // A newer disable while an enable is being saved ----------------------------------------------------------------------

    [Theory]
    [InlineData(true, "a.1m.ps1")]
    [InlineData(true, "A.1M.PS1")]
    [InlineData(false, "a.1m.ps1")]
    public async Task ANewerDisableWinsOverAPendingEnableAlsoWhenItCannotBeRemembered(bool full, string requested)
    {
        await using var harness = new HostHarness(Options(PluginEnablement.AllEnabled));
        harness.Ops.AutoComplete = _ => RunOutcome.Succeeded;
        await harness.StartAsync("a.1m.ps1");
        ManagementViewModel view = await StartEnablingAsync(harness, "a.1m.ps1");
        if (full)
        {
            FillUnsaved(harness);
        }

        int calls = harness.Ops.EngineCalls;
        harness.Management.Disable(Id(requested));
        Assert.Equal(full, harness.Management.UnsavedOverflow);
        Assert.Equal(!full, harness.Management.IsUnsaved(Id("a.1m.ps1")));
        Assert.Equal(full, Says(harness, "no longer knows which ones are not saved"));
        Assert.Equal(full, LastMessage(harness).Contains("does not remember", StringComparison.Ordinal));
        harness.Services.SaveGate!.Release();
        await harness.CompleteManagementAsync();

        // Committed as enabled, disabled in this session, and both are said, with what a restart does.
        Assert.Empty(harness.Services.SavedDisabled);
        Assert.Contains("saved as enabled", LastMessage(harness), StringComparison.Ordinal);
        Assert.Contains("not enabled in this session", LastMessage(harness), StringComparison.Ordinal);
        Assert.Contains("it is enabled after a restart", LastMessage(harness), StringComparison.Ordinal);
        Assert.Equal(StatusTone.Attention, harness.Management.Reports[0].Tone);
        Assert.DoesNotContain(harness.Management.Reports, report => report.Message.StartsWith("Enabled.", StringComparison.Ordinal));
        await harness.AdvanceAsync(TimeSpan.FromMinutes(5));
        Assert.False(harness.Scheduling.Plugin("a.1m.ps1").IsEnabled);
        Assert.Equal(calls, harness.Ops.EngineCalls);

        // The disabled state can be saved, and only then is said to be.
        harness.Services.SaveGate = null;
        Assert.True(view.IsPreferenceUnsaved);
        Assert.True(view.SavePreferenceCommand.CanExecute(null));
        Assert.Contains(view.Fields, field => field.Value.Contains(full ? "whether this is saved is not known" : "this session only", StringComparison.Ordinal));
        view.SavePreferenceCommand.Execute(null);
        await harness.CompleteManagementAsync();
        Assert.Equal([Id("a.1m.ps1")], harness.Services.SavedDisabled);
        Assert.StartsWith("Disabled, also after a restart.", LastMessage(harness), StringComparison.Ordinal);

        // A later, unopposed enable is not affected by the earlier contradiction.
        view.EnableCommand.Execute(null);
        await harness.CompleteManagementAsync();
        Assert.StartsWith("Enabled.", LastMessage(harness), StringComparison.Ordinal);
        Assert.True(harness.Scheduling.Plugin("a.1m.ps1").IsEnabled);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ANewerDisableAlsoHoldsWhenSavingTheEnableFails(bool full)
    {
        await using var harness = new HostHarness(Options(PluginEnablement.AllEnabled));
        harness.Ops.AutoComplete = _ => RunOutcome.Succeeded;
        await harness.StartAsync("a.1m.ps1");
        ManagementViewModel view = await StartEnablingAsync(harness, "a.1m.ps1");
        harness.Services.SaveFails = PreferenceWriteStatus.Unavailable;
        if (full)
        {
            FillUnsaved(harness);
        }

        int calls = harness.Ops.EngineCalls;
        harness.Management.Disable(Id("a.1m.ps1"));
        harness.Services.SaveGate!.Release();
        await harness.CompleteManagementAsync();
        await harness.AdvanceAsync(TimeSpan.FromMinutes(5));
        Assert.StartsWith("Not enabled: the preference could not be saved (Unavailable)", LastMessage(harness), StringComparison.Ordinal);
        Assert.Contains("stays disabled in this session, and that was not saved", LastMessage(harness), StringComparison.Ordinal);
        Assert.DoesNotContain(harness.Management.Reports, report => report.Message.Contains("saved as enabled", StringComparison.Ordinal));
        Assert.Equal([Id("a.1m.ps1")], harness.Services.SavedDisabled);
        Assert.False(harness.Scheduling.Plugin("a.1m.ps1").IsEnabled);
        Assert.Equal(calls, harness.Ops.EngineCalls);
        Assert.True(view.IsPreferenceUnsaved);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnUnrelatedDisableDoesNotSupersedeAPendingEnable(bool full)
    {
        await using var harness = new HostHarness(Options(PluginEnablement.AllEnabled));
        harness.Ops.AutoComplete = _ => RunOutcome.Succeeded;
        await harness.StartAsync("a.1m.ps1", "b.1m.ps1");
        ManagementViewModel view = await StartEnablingAsync(harness, "a.1m.ps1");
        if (full)
        {
            FillUnsaved(harness);
        }

        int launches = harness.Ops.Launches("a.1m.ps1");
        harness.Management.Disable(Id("b.1m.ps1"));
        harness.Services.SaveGate!.Release();
        await harness.CompleteManagementAsync();
        await harness.AdvanceAsync(TimeSpan.FromSeconds(1));
        Assert.True(harness.Scheduling.Plugin("a.1m.ps1").IsEnabled);
        Assert.False(harness.Scheduling.Plugin("b.1m.ps1").IsEnabled);
        Assert.Equal(launches + 1, harness.Ops.Launches("a.1m.ps1"));
        Assert.StartsWith("Enabled.", LastMessage(harness), StringComparison.Ordinal);
        Assert.False(view.IsPreferenceUnsaved);
    }

    // Enabling a plugin whose disabled state was never saved: it stays remembered as such until the enabling is committed.
    [Fact]
    public async Task APendingEnableKeepsItsPluginRememberedAsUnsaved()
    {
        await using var harness = new HostHarness(Options(PluginEnablement.AllEnabled));
        await harness.StartAsync("a.ps1");
        ManagementViewModel view = harness.Open("a.ps1");
        harness.Services.SaveFails = PreferenceWriteStatus.Unavailable;
        view.DisableCommand.Execute(null);
        await harness.CompleteManagementAsync();
        harness.Services.SaveGate = new Gate();
        view.EnableCommand.Execute(null);
        await harness.Services.SaveGate.Entered;
        foreach (PluginId id in Others(ManagementController.MaxUnsaved))
        {
            harness.Management.Disable(id);
        }

        // The last one found no room; the plugin being enabled kept its place.
        Assert.Equal(ManagementController.MaxUnsaved, harness.Management.UnsavedCount);
        Assert.True(harness.Management.UnsavedOverflow);
        Assert.True(harness.Management.IsUnsaved(Id("a.ps1")));
        harness.Services.SaveGate.Release();
        await harness.CompleteManagementAsync();
        Assert.True(harness.Management.IsUnsaved(Id("a.ps1")));
        harness.Services.SaveFails = null;
        view.EnableCommand.Execute(null);
        await harness.CompleteManagementAsync();
        Assert.False(harness.Management.IsUnsaved(Id("a.ps1")));
        Assert.True(harness.Scheduling.Plugin("a.ps1").IsEnabled);
    }

    // The unsaved list's capacity -----------------------------------------------------------------------------------------

    [Fact]
    public async Task RepeatedRequestsAtTheCapacityStayBounded()
    {
        await using var harness = new HostHarness(Options(PluginEnablement.AllEnabled));
        await harness.StartAsync("a.1m.ps1");
        await StartEnablingAsync(harness, "a.1m.ps1");
        FillUnsaved(harness);
        ManagementOperation? pending = harness.Management.Mutation;
        for (int i = 0; i < 500; i++)
        {
            harness.Management.Disable(Id("a.1m.ps1"));
            harness.Management.Disable(Id($"more{i}.ps1"));
            harness.Management.Enable(Id("a.1m.ps1"));
        }

        Assert.Same(pending, harness.Management.Mutation);
        Assert.Equal(ManagementController.MaxUnsaved, harness.Management.UnsavedCount);
        Assert.Equal(ManagementController.MaxReports, harness.Management.Reports.Length);
        Assert.Single(harness.Management.SessionConditions);
        harness.Services.SaveGate!.Release();
        await harness.CompleteManagementAsync();
        Assert.False(harness.Scheduling.Plugin("a.1m.ps1").IsEnabled);
        Assert.Equal(1, harness.Services.Calls.Count(call => call == "Save a.1m.ps1 True"));
    }

    // A disable that is saved needs no room in the list, so a full list alone loses nothing and reports nothing.
    [Fact]
    public async Task AFullListOverflowsOnlyWhenADisableIsReallyNotSaved()
    {
        await using var harness = new HostHarness(Options(PluginEnablement.AllEnabled));
        await harness.StartAsync("a.ps1", "b.ps1", "c.ps1");
        await StartEnablingAsync(harness, "c.ps1");
        FillUnsaved(harness);
        harness.Services.SaveGate!.Release();
        await harness.CompleteManagementAsync();
        harness.Services.SaveGate = null;

        ManagementViewModel view = harness.Open("a.ps1");
        view.DisableCommand.Execute(null);
        await harness.CompleteManagementAsync();
        Assert.Equal([Id("a.ps1")], harness.Services.SavedDisabled);
        Assert.False(harness.Management.UnsavedOverflow);
        Assert.False(view.IsPreferenceUnsaved);

        // Asked for twice while it is being saved: the same request, saved once, not an unsaved one.
        harness.Services.SaveGate = new Gate();
        harness.Management.Disable(Id("b.ps1"));
        await harness.Services.SaveGate.Entered;
        harness.Management.Disable(Id("B.ps1"));
        harness.Services.SaveGate.Release();
        await harness.CompleteManagementAsync();
        harness.Services.SaveGate = null;
        Assert.False(harness.Management.UnsavedOverflow);
        Assert.Equal([Id("a.ps1"), Id("b.ps1")], harness.Services.SavedDisabled);

        // Not saved: now it is an overflow, shown, and said where it happened.
        harness.Services.SaveFails = PreferenceWriteStatus.Rejected;
        harness.Management.Disable(Id("c.ps1"));
        await harness.CompleteManagementAsync();
        Assert.True(harness.Management.UnsavedOverflow);
        Assert.False(harness.Scheduling.Plugin("c.ps1").IsEnabled);
        Assert.Contains("could not be saved (Rejected)", LastMessage(harness), StringComparison.Ordinal);
        Assert.Contains("does not remember", LastMessage(harness), StringComparison.Ordinal);
        Assert.True(Says(harness, "Choose Save preference for every plugin that has to stay disabled"));
    }

    [Fact]
    public async Task AnOverflowStillPreventsAReloadAndNothingIsEnabledByIt()
    {
        await using HostHarness harness = UnknownPreferences();
        harness.Ops.AutoComplete = _ => RunOutcome.Succeeded;
        await harness.StartAsync("a.1m.ps1");
        ManagementViewModel view = harness.Open("a.1m.ps1");
        harness.Services.SaveGate = new Gate();
        harness.Management.SaveDisable(Id("first.ps1"));
        await harness.Services.SaveGate.Entered;
        FillUnsaved(harness);
        harness.Management.Disable(Id("a.1m.ps1"));
        Assert.True(harness.Management.UnsavedOverflow);
        harness.Services.SaveGate.Release();
        await harness.CompleteManagementAsync();
        harness.Services.SaveGate = null;

        harness.Services.Preferences = FakeManagementServices.Loaded();
        view.ReloadPreferencesCommand.Execute(null);
        await harness.CompleteManagementAsync();
        Assert.Contains("too many plugins were disabled without being saved", LastMessage(harness), StringComparison.Ordinal);
        Assert.True(view.HasPreferencesProblem);
        Assert.False(view.EnableCommand.CanExecute(null));
        harness.Management.Enable(Id("a.1m.ps1"));
        await harness.CompleteManagementAsync();
        await harness.AdvanceAsync(TimeSpan.FromMinutes(5));
        Assert.False(harness.Scheduling.Plugin("a.1m.ps1").IsEnabled);
        Assert.Equal(0, harness.Ops.EngineCalls);

        // The plugin can be saved as disabled before the restart that applies the preferences.
        Assert.True(view.SavePreferenceCommand.CanExecute(null));
        view.SavePreferenceCommand.Execute(null);
        await harness.CompleteManagementAsync();
        Assert.Contains(Id("a.1m.ps1"), harness.Services.SavedDisabled);
    }

    // Saves that were cancelled or failed ---------------------------------------------------------------------------------

    [Fact]
    public async Task ACancelledDisableSaysThatItIsInForceButNotSaved()
    {
        await using var harness = new HostHarness(Options(PluginEnablement.AllEnabled));
        await harness.StartAsync("a.ps1");
        harness.Services.SaveGate = new Gate();
        harness.Open("a.ps1").DisableCommand.Execute(null);
        await harness.Services.SaveGate.Entered;
        await harness.Host.ShutdownAsync().WaitAsync(Guard, Token);
        await harness.Management.Ended.WaitAsync(Guard, Token);
        DesktopDiagnostic report = Assert.Single(harness.Diagnostics.Snapshot(), diagnostic => diagnostic.Code == DesktopDiagnosticCode.ManagementRejected);
        Assert.Contains("cancelled before it was saved. The stored preference was not changed. The plugin stays disabled in this session", report.Message, StringComparison.Ordinal);
        Assert.Empty(harness.Services.SavedDisabled);
        Assert.True(harness.Management.IsUnsaved(Id("a.ps1")));
        Assert.DoesNotContain(DesktopDiagnosticCode.PreferenceSaved, harness.Codes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACancelledEnableSaysThatNothingWasSavedOrEnabled(bool superseded)
    {
        await using var harness = new HostHarness(Options(PluginEnablement.AllEnabled));
        await harness.StartAsync("a.ps1");
        await StartEnablingAsync(harness, "a.ps1");
        if (superseded)
        {
            harness.Management.Disable(Id("a.ps1"));
        }

        await harness.Host.ShutdownAsync().WaitAsync(Guard, Token);
        await harness.Management.Ended.WaitAsync(Guard, Token);
        DesktopDiagnostic report = Assert.Single(harness.Diagnostics.Snapshot(), diagnostic => diagnostic.Code == DesktopDiagnosticCode.ManagementRejected);
        Assert.Contains("The stored preference was not changed. The plugin was not enabled in this session", report.Message, StringComparison.Ordinal);
        Assert.Equal(superseded, report.Message.Contains("you disabled it meanwhile, which is not saved either", StringComparison.Ordinal));
        Assert.Equal([Id("a.ps1")], harness.Services.SavedDisabled);
        Assert.False(harness.Scheduling.Plugin("a.ps1").IsEnabled);
    }

    // Committed although the shutdown asked for its end: reported as committed, with what holds in the session.
    [Fact]
    public async Task ASupersededEnableCommittedDuringShutdownIsReportedAsCommitted()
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
        harness.Management.Disable(Id("a.1m.ps1"));
        await harness.Host.ShutdownAsync().WaitAsync(Guard, Token);
        harness.Services.SaveGate.Release();
        await harness.Management.Ended.WaitAsync(Guard, Token);
        Assert.Empty(harness.Services.SavedDisabled);
        Assert.Contains(harness.Diagnostics.Snapshot(), diagnostic => diagnostic.Code == DesktopDiagnosticCode.PreferenceSaved && diagnostic.Message.Contains("saved as enabled, but the plugin was not enabled in this session, because you disabled it", StringComparison.Ordinal));
        Assert.False(harness.Scheduling.Plugin("a.1m.ps1").IsEnabled);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnUnexpectedFailureSaysWhatIsKnownAndWhatIsNot(bool enable)
    {
        await using var harness = new HostHarness(Options(PluginEnablement.AllEnabled));
        await harness.StartAsync("a.ps1");
        ManagementViewModel view = harness.Open("a.ps1");
        if (enable)
        {
            view.DisableCommand.Execute(null);
            await harness.CompleteManagementAsync();
        }

        harness.Services.SaveThrows = () => new InvalidOperationException("secret text");
        (enable ? view.EnableCommand : view.DisableCommand).Execute(null);
        await harness.CompleteManagementAsync();
        Assert.Contains("failed unexpectedly (InvalidOperationException)", LastMessage(harness), StringComparison.Ordinal);
        Assert.Contains("Whether the preference was saved is not known", LastMessage(harness), StringComparison.Ordinal);
        Assert.Contains(enable ? "was not enabled in this session" : "stays disabled in this session", LastMessage(harness), StringComparison.Ordinal);
        Assert.DoesNotContain("secret", LastMessage(harness), StringComparison.Ordinal);
        Assert.False(harness.Scheduling.Plugin("a.ps1").IsEnabled);
        Assert.Equal(!enable, view.IsPreferenceUnsaved);
    }

    // Unknown preferences -------------------------------------------------------------------------------------------------

    [Fact]
    public async Task NothingIsEnabledBeforeUnknownPreferencesHaveBeenReadAgain()
    {
        await using HostHarness harness = UnknownPreferences();
        harness.Ops.AutoComplete = _ => RunOutcome.Succeeded;
        await harness.StartAsync("a.1m.ps1", "b.1m.ps1");
        ManagementViewModel view = harness.Open("a.1m.ps1");
        Assert.False(view.EnableCommand.CanExecute(null));
        Assert.True(view.ReloadPreferencesCommand.CanExecute(null));

        // The file has been repaired by the user meanwhile, so a save would succeed: refused all the same, by the window and by
        // the controller, without touching the file.
        harness.Services.Preferences = FakeManagementServices.Loaded("b.1m.ps1");
        view.EnableCommand.Execute(null);
        harness.Management.Enable(Id("a.1m.ps1"));
        harness.Management.Enable(Id("untracked.ps1"));
        await harness.CompleteManagementAsync();
        Assert.Empty(harness.Services.Calls);
        Assert.StartsWith("Not enabled, and nothing was saved", LastMessage(harness), StringComparison.Ordinal);
        Assert.Contains("Reload preferences", LastMessage(harness), StringComparison.Ordinal);
        await harness.AdvanceAsync(TimeSpan.FromMinutes(5));
        Assert.Equal(0, harness.Ops.EngineCalls);
        Assert.All(harness.Scheduling.Snapshot.Plugins, plugin => Assert.False(plugin.IsEnabled));

        // A manual run is no way around it.
        Assert.False(view.RunCommand.CanExecute(null));
        harness.Management.RunNow(Id("a.1m.ps1"));
        Assert.Equal("Not run: the plugin is disabled.", LastMessage(harness));

        // A failed reload changes nothing, and what it says is true.
        harness.Services.Preferences = FakeManagementServices.Corrupt();
        view.ReloadPreferencesCommand.Execute(null);
        await harness.CompleteManagementAsync();
        Assert.Contains("Every plugin stays disabled", LastMessage(harness), StringComparison.Ordinal);
        Assert.False(view.EnableCommand.CanExecute(null));
        await harness.AdvanceAsync(TimeSpan.FromMinutes(5));
        Assert.Equal(0, harness.Ops.EngineCalls);
        Assert.All(harness.Scheduling.Snapshot.Plugins, plugin => Assert.False(plugin.IsEnabled));

        // A successful one applies the stored preferences, and enabling is possible again.
        harness.Services.Preferences = FakeManagementServices.Loaded("b.1m.ps1");
        view.ReloadPreferencesCommand.Execute(null);
        await harness.CompleteManagementAsync();
        Assert.False(view.HasPreferencesProblem);
        Assert.Equal(1, harness.Ops.Launches("a.1m.ps1"));
        Assert.Equal(0, harness.Ops.Launches("b.1m.ps1"));
        view.Select(Id("b.1m.ps1"));
        Assert.True(view.EnableCommand.CanExecute(null));
        view.EnableCommand.Execute(null);
        await harness.CompleteManagementAsync();
        Assert.Equal(1, harness.Ops.Launches("b.1m.ps1"));
        Assert.DoesNotContain(harness.Services.Calls, call => call.StartsWith("Save a.1m.ps1", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ApprovingRevokingCheckingAndDisablingDoNotDependOnThePreferences()
    {
        await using HostHarness harness = UnknownPreferences();
        harness.Ops.AutoComplete = _ => RunOutcome.Succeeded;
        harness.Ops.Add("a.1m.ps1");
        await harness.StartAsync();
        ManagementViewModel view = harness.Open("a.1m.ps1");
        await harness.ReviewAndRequestApprovalAsync();
        harness.ManagementUi.Answer(true);
        await harness.CompleteManagementAsync();
        Assert.NotNull(harness.Ops.ApprovalOf("a.1m.ps1"));
        Assert.Contains("The plugin stays disabled", LastMessage(harness), StringComparison.Ordinal);

        // Approved, and still disabled: nothing runs, by itself or on request.
        await harness.AdvanceAsync(TimeSpan.FromMinutes(5));
        Assert.False(view.RunCommand.CanExecute(null));
        Assert.Equal(RefreshRequestStatus.Disabled, harness.Scheduling.Refresh("a.1m.ps1"));
        Assert.Equal(0, harness.Ops.EngineCalls);
        Assert.True(view.CheckCommand.CanExecute(null));
        view.CheckCommand.Execute(null);
        await harness.CompleteManagementAsync();
        Assert.Contains("Approved", LastMessage(harness), StringComparison.Ordinal);

        // A reload enables it; the scheduler's own check is what runs it.
        harness.Services.Preferences = FakeManagementServices.Loaded();
        view.ReloadPreferencesCommand.Execute(null);
        await harness.CompleteManagementAsync();
        Assert.Equal(1, harness.Ops.Launches("a.1m.ps1"));
        view.RevokeCommand.Execute(null);
        harness.ManagementUi.Answer(true);
        await harness.CompleteManagementAsync();
        Assert.Null(harness.Ops.ApprovalOf("a.1m.ps1"));
    }

    [Fact]
    public async Task APluginThatIsNotApprovedStillDoesNotRunAfterTheRecovery()
    {
        await using HostHarness harness = UnknownPreferences();
        harness.Ops.Add("pending.1m.ps1");
        await harness.StartAsync();
        ManagementViewModel view = harness.Open("pending.1m.ps1");
        harness.Services.Preferences = FakeManagementServices.Loaded();
        view.ReloadPreferencesCommand.Execute(null);
        await harness.CompleteManagementAsync();
        Assert.True(harness.Scheduling.Plugin("pending.1m.ps1").IsEnabled);
        Assert.False(view.RunCommand.CanExecute(null));
        await harness.AdvanceAsync(TimeSpan.FromMinutes(5));
        Assert.Equal(0, harness.Ops.EngineCalls);
    }

    // Also one requested while the preferences are being read.
    [Fact]
    public async Task SessionOnlyDisablesSurviveTheRecovery()
    {
        await using HostHarness harness = UnknownPreferences();
        harness.Ops.AutoComplete = _ => RunOutcome.Succeeded;
        await harness.StartAsync("a.1m.ps1", "b.1m.ps1", "c.1m.ps1");
        ManagementViewModel view = harness.Open("a.1m.ps1");
        harness.Services.SaveFails = PreferenceWriteStatus.Unavailable;
        harness.Management.Disable(Id("a.1m.ps1"));
        await harness.CompleteManagementAsync();
        harness.Services.Preferences = FakeManagementServices.Loaded();
        harness.Services.SaveGate = new Gate();
        view.ReloadPreferencesCommand.Execute(null);
        await harness.Services.SaveGate.Entered;
        harness.Management.Disable(Id("b.1m.ps1"));
        harness.Services.SaveGate.Release();
        await harness.CompleteManagementAsync();
        await harness.AdvanceAsync(TimeSpan.FromMinutes(5));
        Assert.Equal(0, harness.Ops.Launches("a.1m.ps1"));
        Assert.Equal(0, harness.Ops.Launches("b.1m.ps1"));
        Assert.True(harness.Ops.Launches("c.1m.ps1") > 0);
        Assert.True(view.IsPreferenceUnsaved);
    }

    [Fact]
    public async Task PreferencesThatCouldNotBeAppliedAreNotReportedAsApplied()
    {
        await using HostHarness harness = UnknownPreferences();
        await harness.StartAsync("a.1m.ps1");
        ManagementViewModel view = harness.Open("a.1m.ps1");
        harness.Services.Preferences = FakeManagementServices.Loaded();
        await harness.Scheduling.Scheduler.StopAsync(Token);
        harness.Management.ReloadPreferences();
        await harness.Management.Ended.WaitAsync(Guard, Token);
        Assert.Contains("they were not applied", LastMessage(harness), StringComparison.Ordinal);
        Assert.True(view.HasPreferencesProblem);
        Assert.DoesNotContain(DesktopDiagnosticCode.PreferencesReloaded, harness.Codes);
        Assert.Equal(0, harness.Ops.EngineCalls);
    }

    // While the preferences are known, plugins may be enabled, so a failed reload could not say that all stay disabled.
    [Fact]
    public async Task KnownPreferencesAreNotReloaded()
    {
        await using var harness = new HostHarness(Options(PluginEnablement.AllEnabled));
        await harness.StartAsync("a.ps1");
        ManagementViewModel view = harness.Open("a.ps1");
        Assert.False(view.ReloadPreferencesCommand.CanExecute(null));
        harness.Services.Preferences = FakeManagementServices.Corrupt();
        harness.Management.ReloadPreferences();
        await harness.CompleteManagementAsync();
        Assert.Empty(harness.Services.Calls);
        Assert.False(view.HasPreferencesProblem);
        Assert.True(harness.Scheduling.Plugin("a.ps1").IsEnabled);
        Assert.Contains(DesktopDiagnosticCode.ManagementRejected, harness.Codes);
    }
}
