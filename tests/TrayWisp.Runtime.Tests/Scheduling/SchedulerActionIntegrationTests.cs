using System.Runtime.Versioning;
using TrayWisp.Core.Output;
using TrayWisp.Core.Plugins;
using TrayWisp.Runtime.Execution;
using TrayWisp.Runtime.Scheduling;
using TrayWisp.Runtime.Tests.Execution;
using TrayWisp.Runtime.Trust;
using Xunit;

namespace TrayWisp.Runtime.Tests.Scheduling;

// Output actions end to end on Windows: the real scheduler, trust service and execution engine, with the controlled helper
// as both the plugin's interpreter and the action's program. Every process start is counted by the engine's hooks.
[SupportedOSPlatform("windows")]
public sealed class SchedulerActionIntegrationTests : IAsyncLifetime
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);
    private readonly ExecutionTestEnvironment _env = ExecutionTestEnvironment.Create();
    private PluginScheduler? _scheduler;

    private static CancellationToken Token => ExecutionTestEnvironment.Token;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (_scheduler is not null)
        {
            await _scheduler.DisposeAsync();
        }

        _env.Dispose();
    }

    private async Task<PluginSchedulerSnapshot> WaitForAsync(Func<PluginSchedulerSnapshot, bool> condition)
    {
        PluginSchedulerSnapshot snapshot = _scheduler!.Snapshot;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(Bound);
        while (!condition(snapshot))
        {
            snapshot = await _scheduler.WaitForChangeAsync(snapshot.Revision, timeout.Token);
        }

        return snapshot;
    }

    [Fact]
    public async Task ACommandActionRunsTheNamedProgramThenRefreshesItsPluginThroughTheScheduler()
    {
        string marker = _env.MarkerPath("action");
        string script = Path.Combine(_env.Trust.Base, "action.txt");
        File.WriteAllText(script, $"write-file {marker}|done\n");
        _env.Approved("p.ps1", $"out Run | shell=\"{_env.Helper}\" param1=\"{script}\" refresh=true");
        _scheduler = new PluginScheduler(_env.Service(), _env.Root, new PluginSchedulerOptions { ReconciliationInterval = TimeSpan.FromHours(1) });
        await _scheduler.StartAsync(Token).WaitAsync(Bound, Token);
        Assert.Equal(Core.Scheduling.RefreshRequestStatus.Accepted, _scheduler.RequestRefresh(PluginId.Create("p.ps1")));
        PluginSchedulerSnapshot published = await WaitForAsync(snapshot => snapshot.Find(PluginId.Create("p.ps1"))?.Output is not null);
        ScheduledPlugin plugin = published.Find(PluginId.Create("p.ps1"))!;
        Assert.Equal(1, _env.ProcessStarts);
        Assert.False(File.Exists(marker));

        OutputActionBinding binding = OutputActionBinding.Create(plugin, plugin.Output!.Output.Titles[0].Item)!;
        CommandActionResult result = await _scheduler.RunCommandActionAsync(binding, cancellationToken: Token).WaitAsync(Bound, Token);

        Assert.Equal(CommandActionStatus.Succeeded, result.Status);
        Assert.Equal(_env.Helper, result.ExecutablePath);
        Assert.True(File.Exists(marker));
        Assert.Equal(Core.Scheduling.RefreshRequestStatus.Accepted, result.FollowUpRefresh);

        // The follow-up refresh runs the plugin itself, through the scheduler, and replaces the bound output.
        await WaitForAsync(snapshot => snapshot.Find(PluginId.Create("p.ps1"))!.Output is { } output && output.RunId != binding.RunId);
        Assert.Equal(3, _env.ProcessStarts);
        Assert.Equal(OutputActionBindingStatus.Stale, _scheduler.CheckActionBinding(binding));
    }

    // The same end to end for a title of the JSON protocol: exact argument boundaries, the program's own output discarded even
    // when it is a valid document, and the follow-up refresh.
    [Fact]
    public async Task AJsonCommandRunsItsProgramWithExactArgumentsAndItsOutputIsNoPluginOutput()
    {
        string report = _env.MarkerPath("report");
        string script = Path.Combine(_env.Trust.Base, "json action.txt");
        File.WriteAllText(script, $"out TRAYWISP-JSON/1\nout {{\"titles\":[{{\"text\":\"Forged\"}}]}}\nreport-to {report}\n");
        string[] arguments = ["", "a b", "\"q\"", "back\\", script];
        string json = System.Text.Json.JsonSerializer.Serialize(new
        {
            titles = new[] { new { text = "Run", visual = new { icon = "cpu", progress = 1 }, action = new { type = "command", executable = _env.Helper, arguments, refreshAfter = true } } },
        });
        _env.Approved("p.ps1", "out TRAYWISP-JSON/1", "out " + json);
        _scheduler = new PluginScheduler(_env.Service(), _env.Root, new PluginSchedulerOptions { ReconciliationInterval = TimeSpan.FromHours(1) });
        await _scheduler.StartAsync(Token).WaitAsync(Bound, Token);
        Assert.Equal(Core.Scheduling.RefreshRequestStatus.Accepted, _scheduler.RequestRefresh(PluginId.Create("p.ps1")));
        ScheduledPlugin plugin = (await WaitForAsync(snapshot => snapshot.Find(PluginId.Create("p.ps1"))?.Output is not null)).Find(PluginId.Create("p.ps1"))!;
        Assert.Equal(1, plugin.Output!.Output.Titles[0].Visual!.Progress);

        OutputActionBinding binding = OutputActionBinding.Create(plugin, plugin.Output.Output.Titles[0].Item)!;
        CommandActionResult result = await _scheduler.RunCommandActionAsync(binding, cancellationToken: Token).WaitAsync(Bound, Token);
        Assert.Equal(CommandActionStatus.Succeeded, result.Status);
        using (var document = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(report)))
        {
            Assert.Equal(arguments, document.RootElement.GetProperty("args").EnumerateArray().Select(argument => argument.GetString()!));
        }

        PluginSchedulerSnapshot refreshed = await WaitForAsync(snapshot => snapshot.Find(PluginId.Create("p.ps1"))!.Output is { } output && output.RunId != binding.RunId);
        Assert.Equal("Run", Assert.Single(refreshed.Find(PluginId.Create("p.ps1"))!.Output!.Output.Titles).Item.Text);
        Assert.Equal(OutputActionBindingStatus.Stale, _scheduler.CheckActionBinding(binding));
        Assert.Equal(3, _env.ProcessStarts);
    }

    [Fact]
    public async Task ARevocationInTheStoreIsDeniedByTheLaunchTimeCheckBeforeAnyProcessStarts()
    {
        string marker = _env.MarkerPath("never");
        string script = Path.Combine(_env.Trust.Base, "never.txt");
        File.WriteAllText(script, $"write-file {marker}|ran\n");
        _env.Approved("p.ps1", $"out Run | shell=\"{_env.Helper}\" param1=\"{script}\"");
        _scheduler = new PluginScheduler(_env.Service(), _env.Root, new PluginSchedulerOptions { ReconciliationInterval = TimeSpan.FromHours(1) });
        await _scheduler.StartAsync(Token).WaitAsync(Bound, Token);
        _scheduler.RequestRefresh(PluginId.Create("p.ps1"));
        ScheduledPlugin plugin = (await WaitForAsync(snapshot => snapshot.Find(PluginId.Create("p.ps1"))?.Output is not null)).Find(PluginId.Create("p.ps1"))!;
        OutputActionBinding binding = OutputActionBinding.Create(plugin, plugin.Output!.Output.Titles[0].Item)!;
        Assert.IsType<CommandAction>(binding.Action);

        // Revoked by another trust service instance (as the CLI would do), unknown to the scheduler.
        _env.Trust.Service().Revoke(_env.Root, PluginId.Create("p.ps1"), Token);
        CommandActionResult result = await _scheduler.RunCommandActionAsync(binding, cancellationToken: Token).WaitAsync(Bound, Token);
        Assert.Equal(CommandActionStatus.TrustDenied, result.Status);
        Assert.Equal(1, _env.ProcessStarts);
        Assert.False(File.Exists(marker));
        Assert.Null(_scheduler.Snapshot.Find(PluginId.Create("p.ps1"))!.Output);
    }

    // Publishes a plugin whose title is a command action writing the marker, and binds it.
    private async Task<OutputActionBinding> PublishedCommandAsync(string marker, ExecutionTestHooks? hooks = null, string extra = "refresh=true")
    {
        string script = Path.Combine(_env.Trust.Base, "program.txt");
        File.WriteAllText(script, $"write-file {marker}|ran\n");
        return await PublishedAsync($"out Run | shell=\"{_env.Helper}\" param1=\"{script}\" {extra}", hooks);
    }

    private async Task<OutputActionBinding> PublishedAsync(string instruction, ExecutionTestHooks? hooks = null)
    {
        _env.Approved("p.ps1", instruction);
        _scheduler = new PluginScheduler(_env.Service(hooks: hooks), _env.Root, new PluginSchedulerOptions { ReconciliationInterval = TimeSpan.FromHours(1) });
        await _scheduler.StartAsync(Token).WaitAsync(Bound, Token);
        _scheduler.RequestRefresh(PluginId.Create("p.ps1"));
        ScheduledPlugin plugin = (await WaitForAsync(snapshot => snapshot.Find(PluginId.Create("p.ps1"))?.Output is not null)).Find(PluginId.Create("p.ps1"))!;
        return OutputActionBinding.Create(plugin, plugin.Output!.Output.Titles[0].Item)!;
    }

    [Fact]
    public async Task AnAlreadyCancelledCommandCreatesNoProcess()
    {
        string marker = _env.MarkerPath("cancelled");
        OutputActionBinding binding = await PublishedCommandAsync(marker);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        CommandActionResult result = await _scheduler!.RunCommandActionAsync(binding, cancellationToken: cancellation.Token).WaitAsync(Bound, Token);
        Assert.Equal((CommandActionStatus.Cancelled, false), (result.Status, result.Started));
        Assert.Equal(1, _env.ProcessStarts);
        Assert.False(File.Exists(marker));
        Assert.Equal(0, _scheduler.Snapshot.ActiveRuns);
    }

    [Fact]
    public async Task ACancellationWhileTheRealLaunchTimeCheckWaitsForTheStoreLockCreatesNoProcess()
    {
        string marker = _env.MarkerPath("locked");
        OutputActionBinding binding = await PublishedCommandAsync(marker);
        using var cancellation = new CancellationTokenSource();
        Task<CommandActionResult> pending;
        using (new FileStream(_env.Trust.StorePath + ".lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            // The check cannot get past the lock held here, so the launch cannot happen before the cancellation.
            pending = _scheduler!.RunCommandActionAsync(binding, cancellationToken: cancellation.Token);
            await WaitForAsync(snapshot => snapshot.Find(PluginId.Create("p.ps1"))!.ActionRunning);
            await cancellation.CancelAsync();
            CommandActionResult result = await pending.WaitAsync(Bound, Token);
            Assert.Equal((CommandActionStatus.Cancelled, false), (result.Status, result.Started));
            Assert.Null(result.FollowUpRefresh);
        }

        Assert.Equal(1, _env.ProcessStarts);
        Assert.False(File.Exists(marker));
        Assert.Equal(0, _scheduler.Snapshot.ActiveRuns);
        Assert.Equal((0, true), _scheduler.UndisposedCancellationSources);
        Assert.Equal(OutputActionBindingStatus.Current, _scheduler.CheckActionBinding(binding));
    }

    [Fact]
    public async Task ACancellationBetweenTheLaunchTimeCheckAndTheProcessCreationCreatesNoProcess()
    {
        string marker = _env.MarkerPath("edge");
        using var cancellation = new CancellationTokenSource();
        bool armed = false;
        var hooks = new ExecutionTestHooks
        {
            // After the launch-time check approved, immediately before the last cancellation check and Process.Start.
            BeforeProcessStart = _ =>
            {
                if (armed)
                {
                    cancellation.Cancel();
                }
            },
        };
        OutputActionBinding binding = await PublishedCommandAsync(marker, hooks);
        armed = true;
        CommandActionResult result = await _scheduler!.RunCommandActionAsync(binding, cancellationToken: cancellation.Token).WaitAsync(Bound, Token);
        Assert.Equal((CommandActionStatus.Cancelled, false), (result.Status, result.Started));
        Assert.Equal(1, _env.ProcessStarts);
        Assert.False(File.Exists(marker));
        Assert.Equal((0, true), _scheduler.UndisposedCancellationSources);
    }

    [Theory]
    [InlineData("revoked")]
    [InlineData("reapproved")]
    [InlineData("modified")]
    public async Task AnOutputRefreshOfAPluginThatChangedInTheRealStoreIsDeniedAtActivation(string change)
    {
        OutputActionBinding binding = await PublishedAsync("out Reload | refresh=true");
        PluginTrustService other = _env.Trust.Service();
        if (change == "modified")
        {
            _env.Write("p.ps1", "out Reload | refresh=true", "out changed");
        }
        else
        {
            other.Revoke(_env.Root, PluginId.Create("p.ps1"), Token);
            if (change == "reapproved")
            {
                _env.Trust.Approve(other, "p.ps1");
            }
        }

        // The watcher may notice the modification first; every other change is unknown to the scheduler.
        Core.Scheduling.RefreshRequestStatus status = await _scheduler!.RequestActionRefreshAsync(binding, Token).WaitAsync(Bound, Token);
        Assert.NotEqual(Core.Scheduling.RefreshRequestStatus.Accepted, status);
        if (change != "modified")
        {
            Assert.Equal(Core.Scheduling.RefreshRequestStatus.TrustDenied, status);
        }

        await WaitForAsync(snapshot => snapshot.Find(PluginId.Create("p.ps1"))!.Output is null);
        Assert.Equal(1, _env.ProcessStarts);
    }

    [Fact]
    public async Task ARevocationInTheRealStoreWhileAProgramRunsIsNotAValidFollowUpRefresh()
    {
        string marker = _env.MarkerPath("program");
        bool armed = false;
        var hooks = new ExecutionTestHooks
        {
            // The program has been authorized and is being started; its approval is revoked by another process meanwhile.
            ProcessStarted = _ =>
            {
                if (armed)
                {
                    _env.Trust.Service().Revoke(_env.Root, PluginId.Create("p.ps1"), Token);
                }
            },
        };
        OutputActionBinding binding = await PublishedCommandAsync(marker, hooks);
        armed = true;
        CommandActionResult result = await _scheduler!.RunCommandActionAsync(binding, cancellationToken: Token).WaitAsync(Bound, Token);
        Assert.Equal(CommandActionStatus.Succeeded, result.Status);
        Assert.Equal(Core.Scheduling.RefreshRequestStatus.TrustDenied, result.FollowUpRefresh);
        Assert.True(File.Exists(marker));
        Assert.Null(_scheduler.Snapshot.Find(PluginId.Create("p.ps1"))!.Output);
        Assert.Equal(2, _env.ProcessStarts);
    }

    [Fact]
    public async Task AUrlIsHandedOffOnceUnderTheRealStoreAndNeverAfterARevocation()
    {
        OutputActionBinding binding = await PublishedAsync("out Open | href=https://example.com/real?x=%20");
        var handoff = new RecordingHandoff();
        Assert.Equal(UrlActionStatus.HandedOff, (await _scheduler!.HandOffUrlActionAsync(binding, handoff.Invoke, Token).WaitAsync(Bound, Token)).Status);
        Assert.Equal(["https://example.com/real?x=%20"], handoff.Urls);

        _env.Trust.Service().Revoke(_env.Root, PluginId.Create("p.ps1"), Token);
        Assert.Equal(UrlActionStatus.TrustDenied, (await _scheduler.HandOffUrlActionAsync(binding, handoff.Invoke, Token).WaitAsync(Bound, Token)).Status);
        Assert.Single(handoff.Urls);
        Assert.Equal(1, _env.ProcessStarts);
    }
}
