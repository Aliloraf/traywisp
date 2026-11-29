using System.Collections.Immutable;
using TrayWisp.Core.Output;
using TrayWisp.Core.Plugins;
using TrayWisp.Core.Scheduling;
using TrayWisp.Desktop.Management;
using TrayWisp.Desktop.StatusBar;
using TrayWisp.Desktop.Tray;
using TrayWisp.Runtime.Preferences;
using TrayWisp.Runtime.Scheduling;
using TrayWisp.Runtime.StatusBar;
using TrayWisp.Runtime.Tests.Scheduling;
using Xunit;

namespace TrayWisp.Desktop.Tests;

// A tray host on a real scheduler with the scheduler's deterministic fakes (in-memory plugins, trust store and engine,
// manual clock), a fake notification area, a manually pumped UI thread, fake windows and a fake URL handoff.
internal sealed class HostHarness : IAsyncDisposable
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);

    // Shutdown bounds use HostTime, which moves only when a test moves it: a bound elapses when a test says so, except a zero
    // one (used with a zero scheduler bound), which has always elapsed.
    public HostHarness(PluginSchedulerOptions? options = null, SchedulerTestHooks? hooks = null, PreferenceReadResult? preferences = null, StatusBarReadResult? statusBar = null)
    {
        Scheduling = new SchedulerHarness(options, hooks);
        Services = new FakeManagementServices(Scheduling);
        Diagnostics = new HostDiagnostics(TimeProvider.System);
        TimeSpan? bound = options?.ShutdownTimeout == TimeSpan.Zero ? TimeSpan.Zero : null;
        Host = new TrayHost(
            Scheduling.Scheduler, Shell, Dispatcher, Ui, Urls, State, Diagnostics, HostTime, bound, bound,
            new ManagementSetup(Services, ManagementUi, preferences ?? FakeManagementServices.Loaded()),
            statusBar is null ? null : new StatusBarSetup(BarStore, Bars, statusBar));
        BarStore.Stored = statusBar is { Status: StatusBarReadStatus.Loaded } ? statusBar.Configuration : null;
    }

    public ManualTimeProvider HostTime { get; } = new();

    public static HostState State { get; } = new("0.1.0-test", @"C:\plugins", true, @"C:\data", true, @"C:\data\trust\approvals.json", @"C:\data\diagnostics");

    public SchedulerHarness Scheduling { get; }

    public FakeSchedulerOperations Ops => Scheduling.Ops;

    public FakeTrayShell Shell { get; } = new();

    public ManualDispatcher Dispatcher { get; } = new();

    public FakeHostUi Ui { get; } = new();

    public FakeUrlLauncher Urls { get; } = new();

    public FakeManagementServices Services { get; }

    public FakeManagementUi ManagementUi { get; } = new();

    // The status bar's platform, windows and settings store; used only when the host was created with a status bar.
    public FakeBarPlatform Bars { get; } = new();

    public FakeStatusBarStore BarStore { get; } = new();

    public StatusBarController Bar => Host.StatusBar!;

    public ManagementController Management => Host.Management!;

    public ManagementViewModel View => Management.View ?? throw new Xunit.Sdk.XunitException("The management window is not open.");

    public HostDiagnostics Diagnostics { get; }

    public TrayHost Host { get; }

    public static CancellationToken Token => TestContext.Current.CancellationToken;

    public ImmutableArray<DesktopDiagnosticCode> Codes => [.. Diagnostics.Snapshot().Select(diagnostic => diagnostic.Code)];

    public async Task StartAsync(params string[] approved)
    {
        foreach (string id in approved)
        {
            Ops.Add(id);
            Ops.Approve(id);
        }

        await Host.StartAsync().WaitAsync(Guard, Token);
        await SettleAsync();
    }

    // Waits until the scheduler is idle and the host has applied its latest snapshot.
    public async Task SettleAsync()
    {
        await Scheduling.SettleAsync();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(Guard);
        while (Host.Snapshot.Revision != Scheduling.Snapshot.Revision)
        {
            Dispatcher.RunAll();
            if (Host.Snapshot.Revision != Scheduling.Snapshot.Revision)
            {
                await Task.Delay(1, timeout.Token);
            }
        }
    }

    public async Task AdvanceAsync(TimeSpan duration)
    {
        await Scheduling.AdvanceAsync(duration);
        await SettleAsync();
    }

    // Publishes output for an approved manual plugin through a real (fake-engine) run.
    public async Task PublishAsync(string id, string output)
    {
        Assert.Equal(RefreshRequestStatus.Accepted, Scheduling.Refresh(id));
        await Scheduling.AdvanceAsync(PluginSchedulingPolicy.MinimumRelaunchDelay);
        Ops.ActiveRuns.Single(run => run.Id == PluginId.Create(id)).Succeed(output);
        await SettleAsync();
        Assert.NotNull(Scheduling.Plugin(id).Output);
    }

    // The menu entry with this text in the plugin's menu as the user would open it now.
    public MenuEntry Entry(string id, string text) => Find(Shell.Plugin(id).OpenMenu().Entries, text) ?? throw new Xunit.Sdk.XunitException($"No entry {text}.");

    public static MenuEntry? Find(ImmutableArray<MenuEntry> entries, string text)
    {
        foreach (MenuEntry entry in entries)
        {
            if (!entry.IsSeparator && entry.Text.Trim() == text)
            {
                return entry;
            }

            if (Find(entry.Children, text) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    // Clicks a plugin menu entry and waits for the action it started (if any) to reach its first pause or its end.
    public async Task ClickAsync(string id, string text)
    {
        MenuEntry entry = Entry(id, text);
        Shell.Plugin(id).Click(entry.Command ?? throw new Xunit.Sdk.XunitException($"{text} has no command."));
        await Task.Yield();
    }

    // After a shutdown: no timer of the host is left. Task.WaitAsync disposes its timer (the shutdown's deadline) only after it has
    // run the continuations, so this may be running inside of it: the first wait leaves it.
    public async Task WaitForNoTimersAsync()
    {
        await Task.Delay(1, Token);
        for (int i = 0; i < 3000 && HostTime.ArmedTimers > 0; i++)
        {
            await Task.Delay(1, Token);
        }

        Assert.Equal(0, HostTime.ArmedTimers);
    }

    // Opens the management window, optionally on a plugin.
    public ManagementViewModel Open(string? id = null)
    {
        Host.OnCommand(new HostMenuCommand(HostCommandKind.ShowManagement, id is null ? null : PluginId.Create(id)));
        return View;
    }

    // Waits for the management operations in progress, and for what they caused, to end.
    public async Task CompleteManagementAsync()
    {
        await Management.Ended.WaitAsync(Guard, Token);
        await SettleAsync();
    }

    // Reads the selected plugin's source, acknowledges it and presses Approve; the confirmation is then open.
    public async Task ReviewAndRequestApprovalAsync()
    {
        View.ReviewCommand.Execute(null);
        await CompleteManagementAsync();
        View.ReviewAcknowledged = true;
        Assert.True(View.ApproveCommand.CanExecute(null));
        View.ApproveCommand.Execute(null);
        Assert.True(ManagementUi.IsConfirmationOpen);
    }

    public async Task<Task> CompleteActionAsync()
    {
        Task current = Host.Actions.Current;
        await current.WaitAsync(Guard, Token);
        await SettleAsync();
        return current;
    }

    public async ValueTask DisposeAsync()
    {
        Ops.CheckGate?.Release();
        Ops.ApprovalCheckGate?.Release();
        Ops.ApprovalResultGate?.Release();
        Ops.CommandCheckGate?.Release();
        Urls.Gate?.Release();
        Services.ReleaseAll();
        BarStore.Release();
        Bars.ClearFailures();
        foreach (FakeCommand command in Ops.ActiveCommands)
        {
            command.Complete(Runtime.Scheduling.CommandActionStatus.Failed);
        }

        foreach (FakeRun run in Ops.ActiveRuns)
        {
            run.Complete(RunOutcome.Failed);
        }

        await Host.ShutdownAsync().WaitAsync(Guard, Token);
        Host.Dispose();
        await Scheduling.DisposeAsync();
        Assert.Empty(Bars.Violations);
    }
}

internal static class OutputText
{
    public const string Executable = @"C:\Tools\tool.exe";

    public const string Menu =
        "Clock | refresh=true\n"
        + "Hidden title | dropdown=false\n"
        + "---\n"
        + "Open | href=https://example.com/a%20b?q=%0A refresh=true\n"
        + "Run | shell=\"" + Executable + "\" param1=\"\" param2=\"a b\" param3=\"x & y | z\" refresh=true\n"
        + "Term | shell=\"" + Executable + "\" terminal=true\n"
        + "Bare | shell=tool.exe\n"
        + "Reload | refresh=true\n"
        + "Plain\n"
        + "Off | disabled=true\n"
        + "On | checked=true tooltip=\"Tip & more\"\n"
        + "---\n"
        + "Sub\n"
        + "--Nested | refresh=true\n"
        + "----Deeper | href=https://example.com/deep\n";
}
