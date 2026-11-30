using TrayWisp.Core.Output;
using TrayWisp.Core.Plugins;
using TrayWisp.Core.Scheduling;
using TrayWisp.Core.Trust;
using TrayWisp.Runtime.Scheduling;
using Xunit;
using static TrayWisp.Runtime.Tests.Scheduling.SchedulerActionTests;

namespace TrayWisp.Runtime.Tests.Scheduling;

// Output of the JSON protocol through the scheduler: the same publication, the same retained-output budget and the same
// authoritative action API as text, with the deterministic fakes.
public sealed class SchedulerJsonOutputTests
{
    private const string JsonOutput =
        "TRAYWISP-JSON/1\n"
        + "{\"titles\":[{\"text\":\"Title\",\"visual\":{\"icon\":\"cpu\",\"progress\":24},\"action\":{\"type\":\"refresh\"}}],"
        + "\"items\":["
        + "{\"type\":\"item\",\"text\":\"Open\",\"action\":{\"type\":\"url\",\"url\":\"https://example.com/a%20b?q=%0A\"}},"
        + "{\"type\":\"item\",\"text\":\"Run\",\"action\":{\"type\":\"command\",\"executable\":\"C:\\\\Tools\\\\tool.exe\",\"arguments\":[\"\",\"a b\",\"\\\"q\\\" \\\\\"],\"refreshAfter\":true}},"
        + "{\"type\":\"item\",\"text\":\"Quiet\",\"action\":{\"type\":\"command\",\"executable\":\"C:\\\\Tools\\\\tool.exe\"}},"
        + "{\"type\":\"item\",\"text\":\"Bare\",\"action\":{\"type\":\"command\",\"executable\":\"tool.exe\"}},"
        + "{\"type\":\"item\",\"text\":\"Batch\",\"action\":{\"type\":\"command\",\"executable\":\"C:\\\\Tools\\\\tool.bat\"}},"
        + "{\"type\":\"item\",\"text\":\"Reload\",\"action\":{\"type\":\"refresh\"}},"
        + "{\"type\":\"item\",\"text\":\"Sub\",\"children\":[{\"type\":\"item\",\"text\":\"Nested\",\"action\":{\"type\":\"refresh\"}}]}"
        + "]}\n";

    private static PluginId Id(string value) => PluginId.Create(value);

    private static CancellationToken Token => SchedulerHarness.Token;

    private static Task<SchedulerHarness> JsonAsync(params string[] others) => PublishedAsync(output: JsonOutput, others: others);

    private static Task AgainAsync(SchedulerHarness harness, string output = JsonOutput) => PublishAsync(harness, "a.ps1", output);

    private static string Titled(string visual, string action) => $"TRAYWISP-JSON/1\n{{\"titles\":[{{\"text\":\"Same\",\"visual\":{visual},\"action\":{action}}}]}}\n";

    // Provenance ---------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task ItemsAreBoundByTheirIdentityInTheirPublication()
    {
        await using SchedulerHarness harness = await JsonAsync("b.ps1");
        await PublishAsync(harness, "b.ps1", JsonOutput);
        ScheduledPlugin plugin = harness.Plugin("a.ps1");
        OutputActionBinding binding = Bind(harness, "Open");
        Assert.Equal((Id("a.ps1"), plugin.Output!.Approval, plugin.Output.RunId, plugin.LifecycleRevision), (binding.PluginId, binding.Approval, binding.RunId, binding.LifecycleRevision));
        Assert.Same(Item(plugin, "Open"), binding.Item);
        Assert.Equal(OutputActionBindingStatus.Current, harness.Scheduler.CheckActionBinding(binding));
        Assert.IsType<RefreshAction>(Bind(harness, "Title").Action);
        Assert.IsType<RefreshAction>(Bind(harness, "Nested").Action);
        Assert.Null(OutputActionBinding.Create(plugin, Item(plugin, "Sub")));

        // The same document, of another plugin or parsed again, has other items.
        Assert.Null(OutputActionBinding.Create(plugin, Item(harness.Plugin("b.ps1"), "Open")));
        Assert.Null(OutputActionBinding.Create(plugin, PluginOutputProtocol.Parse(JsonOutput).Output.Titles[0].Item));
    }

    [Fact]
    public async Task TheSameDocumentOfANewRunIsAnotherPublication()
    {
        await using SchedulerHarness harness = await JsonAsync();
        OutputActionBinding open = Bind(harness, "Open");
        OutputActionBinding run = Bind(harness, "Run");
        OutputActionBinding reload = Bind(harness, "Title");
        await AgainAsync(harness);
        Assert.All(new[] { open, run, reload }, binding => Assert.Equal(OutputActionBindingStatus.Stale, harness.Scheduler.CheckActionBinding(binding)));
        var handoff = new RecordingHandoff();
        Assert.Equal(UrlActionStatus.Rejected, (await harness.Scheduler.HandOffUrlActionAsync(open, handoff.Invoke, Token)).Status);
        Assert.Empty(handoff.Urls);
        Assert.Equal((CommandActionStatus.Rejected, OutputActionBindingStatus.Stale), await CommandAsync(run));
        Assert.Equal(RefreshRequestStatus.Stale, await harness.Scheduler.RequestActionRefreshAsync(reload, Token));
        Assert.Equal(0, harness.Ops.CommandEngineCalls);
        Assert.Equal(OutputActionBindingStatus.Current, harness.Scheduler.CheckActionBinding(Bind(harness, "Open")));

        async Task<(CommandActionStatus, OutputActionBindingStatus)> CommandAsync(OutputActionBinding binding)
        {
            CommandActionResult result = await harness.Scheduler.RunCommandActionAsync(binding, cancellationToken: Token);
            return (result.Status, result.BindingStatus);
        }
    }

    // The label and the visual are the same; the action behind them is not.
    [Fact]
    public async Task ATitleThatLooksTheSameCanHaveAnotherAction()
    {
        const string Visual = "{\"icon\":\"cpu\",\"progress\":24}";
        await using SchedulerHarness harness = await PublishedAsync(output: Titled(Visual, "{\"type\":\"url\",\"url\":\"https://a.example/\"}"));
        OutputActionBinding first = Bind(harness, "Same");
        OutputVisual before = harness.Plugin("a.ps1").Output!.Output.Titles[0].Visual!;
        await AgainAsync(harness, Titled(Visual, "{\"type\":\"url\",\"url\":\"https://b.example/\"}"));
        OutputActionBinding second = Bind(harness, "Same");
        Assert.True(OutputVisual.LookSame(before, harness.Plugin("a.ps1").Output!.Output.Titles[0].Visual));
        var handoff = new RecordingHandoff();
        Assert.Equal(UrlActionStatus.Rejected, (await harness.Scheduler.HandOffUrlActionAsync(first, handoff.Invoke, Token)).Status);
        Assert.Equal(UrlActionStatus.HandedOff, (await harness.Scheduler.HandOffUrlActionAsync(second, handoff.Invoke, Token)).Status);
        Assert.Equal(["https://b.example/"], handoff.Urls);
    }

    [Fact]
    public async Task AnotherVisualWithTheSameActionIsANewPublicationToo()
    {
        const string Action = "{\"type\":\"refresh\"}";
        await using SchedulerHarness harness = await PublishedAsync(output: Titled("{\"progress\":24}", Action));
        OutputActionBinding first = Bind(harness, "Same");
        await AgainAsync(harness, Titled("{\"progress\":25}", Action));
        Assert.Equal(RefreshRequestStatus.Stale, await harness.Scheduler.RequestActionRefreshAsync(first, Token));
        Assert.Equal(RefreshRequestStatus.Accepted, await harness.Scheduler.RequestActionRefreshAsync(Bind(harness, "Same"), Token));
    }

    // From text to JSON and back: a publication is a publication.
    [Fact]
    public async Task ChangingTheProtocolMakesOldBindingsStale()
    {
        await using SchedulerHarness harness = await PublishedAsync();
        OutputActionBinding text = Bind(harness, "Open");
        await AgainAsync(harness);
        OutputActionBinding json = Bind(harness, "Open");
        Assert.Equal(OutputActionBindingStatus.Stale, harness.Scheduler.CheckActionBinding(text));
        await AgainAsync(harness, Output);
        Assert.Equal(OutputActionBindingStatus.Stale, harness.Scheduler.CheckActionBinding(json));
    }

    [Fact]
    public async Task RevocationReapprovalAndDisablingEndEveryBinding()
    {
        await using SchedulerHarness harness = await JsonAsync();
        OutputActionBinding binding = Bind(harness, "Open");
        harness.Ops.Revoke("a.ps1");
        harness.Scheduler.NotifyTrustChanged(Id("a.ps1"));
        await harness.SettleAsync();
        Assert.Equal(OutputActionBindingStatus.NotEligible, harness.Scheduler.CheckActionBinding(binding));
        Assert.Null(harness.Plugin("a.ps1").Output);
        Assert.Equal(0, harness.Snapshot.RetainedOutputCost);

        PluginApprovalIdentity second = harness.Ops.Approve("a.ps1");
        harness.Scheduler.NotifyTrustChanged(Id("a.ps1"));
        await harness.SettleAsync();
        await AgainAsync(harness);
        Assert.Equal(second, harness.Plugin("a.ps1").Output!.Approval);
        Assert.Equal(OutputActionBindingStatus.Stale, harness.Scheduler.CheckActionBinding(binding));

        OutputActionBinding current = Bind(harness, "Open");
        harness.Scheduler.SetEnabled(Id("a.ps1"), enabled: false);
        Assert.Equal(OutputActionBindingStatus.NotEligible, harness.Scheduler.CheckActionBinding(current));
        Assert.Equal(0, harness.Snapshot.RetainedOutputCost);
        harness.Scheduler.SetEnabled(Id("a.ps1"), enabled: true);
        await harness.SettleAsync();
        Assert.Equal(OutputActionBindingStatus.Stale, harness.Scheduler.CheckActionBinding(current));
    }

    [Fact]
    public async Task AChangedSourceEndsEveryBinding()
    {
        await using SchedulerHarness harness = await JsonAsync();
        OutputActionBinding binding = Bind(harness, "Run");
        harness.Ops.Modify("a.ps1");
        Assert.Equal(CommandActionStatus.TrustDenied, (await harness.Scheduler.RunCommandActionAsync(binding, cancellationToken: Token)).Status);
        Assert.Empty(harness.Ops.Commands);
        Assert.Null(harness.Plugin("a.ps1").Output);
    }

    // Trust that is lost while the plugin runs: its output, however valid, is never published.
    [Fact]
    public async Task OutputOfARunWhoseApprovalEndedIsNotPublished()
    {
        await using var harness = new SchedulerHarness();
        await harness.StartAsync("a.ps1");
        Assert.Equal(RefreshRequestStatus.Accepted, harness.Refresh("a.ps1"));
        await harness.SettleAsync();
        harness.Ops.Revoke("a.ps1");
        harness.Ops.Approve("a.ps1");
        harness.Ops.ActiveRuns.Single().Succeed(JsonOutput);
        await harness.SettleAsync();
        Assert.Null(harness.Plugin("a.ps1").Output);
        Assert.Equal(0, harness.Snapshot.RetainedOutputCost);
    }

    // Actions ------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task AUrlIsHandedOffExactlyAfterACheckOfItsApproval()
    {
        await using SchedulerHarness harness = await JsonAsync();
        var checkedApprovals = new List<PluginApprovalIdentity>();
        harness.Ops.BeforeApprovalCheck = checkedApprovals.Add;
        OutputActionBinding binding = Bind(harness, "Open");
        var handoff = new RecordingHandoff();
        Assert.Equal(UrlActionStatus.HandedOff, (await harness.Scheduler.HandOffUrlActionAsync(binding, handoff.Invoke, Token)).Status);
        Assert.Equal(["https://example.com/a%20b?q=%0A"], handoff.Urls);
        Assert.Equal([binding.Approval], checkedApprovals);

        // Revoked by another process, which the scheduler does not know yet.
        harness.Ops.Revoke("a.ps1");
        Assert.Equal(UrlActionStatus.TrustDenied, (await harness.Scheduler.HandOffUrlActionAsync(binding, handoff.Invoke, Token)).Status);
        Assert.Single(handoff.Urls);
    }

    [Fact]
    public async Task ACommandKeepsItsArgumentsAndRefreshesAfterSuccess()
    {
        await using SchedulerHarness harness = await JsonAsync();
        OutputActionBinding binding = Bind(harness, "Run");
        Task<CommandActionResult> pending = harness.Scheduler.RunCommandActionAsync(binding, cancellationToken: Token);
        await harness.SettleAsync();
        FakeCommand command = Assert.Single(harness.Ops.ActiveCommands);
        Assert.Equal((binding.Approval, Executable), (command.Approval, command.Action.Executable));
        Assert.Equal(["", "a b", "\"q\" \\"], command.Action.Arguments);

        // It holds the plugin: nothing overlaps it.
        CommandActionResult busy = await harness.Scheduler.RunCommandActionAsync(Bind(harness, "Quiet"), cancellationToken: Token);
        Assert.Equal((CommandActionStatus.Rejected, OutputActionBindingStatus.Busy), (busy.Status, busy.BindingStatus));
        command.Complete(CommandActionStatus.Succeeded);
        Assert.Equal(RefreshRequestStatus.Accepted, (await pending).FollowUpRefresh);
        await harness.AdvanceAsync(PluginSchedulingPolicy.MinimumRelaunchDelay);
        Assert.Equal(2, harness.Ops.Launches("a.ps1"));
        Assert.Equal(binding.Approval, harness.Ops.LastRun("a.ps1").Approval);
    }

    // The parser's acceptance is no promise: the launch rules are the runtime's, and the same as for text.
    [Theory]
    [InlineData("Bare")]
    [InlineData("Batch")]
    public async Task UnsupportedCommandsStartNothing(string item)
    {
        await using SchedulerHarness harness = await JsonAsync();
        CommandActionResult result = await harness.Scheduler.RunCommandActionAsync(Bind(harness, item), cancellationToken: Token);
        Assert.Equal((CommandActionStatus.UnsupportedTarget, false), (result.Status, result.Started));
        Assert.Equal(0, harness.Ops.CommandEngineCalls);
    }

    [Fact]
    public async Task AnUnconfirmedCleanupOfACommandBlocksThePlugin()
    {
        await using SchedulerHarness harness = await JsonAsync();
        harness.Ops.AutoCompleteCommand = _ => CommandActionStatus.CleanupIncomplete;
        OutputActionBinding reload = Bind(harness, "Reload");
        Assert.Equal(CommandActionStatus.CleanupIncomplete, (await harness.Scheduler.RunCommandActionAsync(Bind(harness, "Run"), cancellationToken: Token)).Status);
        Assert.Equal(RefreshRequestStatus.CleanupBlocked, await harness.Scheduler.RequestActionRefreshAsync(reload, Token));
        Assert.Null(harness.Plugin("a.ps1").Output);
        Assert.Equal(0, harness.Snapshot.RetainedOutputCost);
    }

    // Retained output ------------------------------------------------------------------------------------------------------

    private static string Rich(int titles, int samples = OutputVisual.MaxSparklineSamples) =>
        "TRAYWISP-JSON/1\n{\"titles\":[" + string.Join(",", Enumerable.Repeat($"{{\"text\":\"t\",\"visual\":{{\"icon\":\"cpu\",\"sparkline\":[{string.Join(",", Enumerable.Repeat("1", samples))}]}}}}", titles)) + "]}\n";

    private static string Plain(int titles) => string.Concat(Enumerable.Repeat("t\n", titles));

    private static long Cost(string output) => PluginSchedulingPolicy.EstimateRetainedOutputCost(PluginOutputProtocol.Parse(output).Output);

    [Fact]
    public async Task VisualsCountAgainstTheOutputBudgetAndAreReleased()
    {
        string rich = Rich(PluginOutputParser.MaxTitles);
        string plain = Plain(PluginOutputParser.MaxTitles);
        long richCost = Cost(rich);
        long plainCost = Cost(plain);
        Assert.True(richCost > plainCost + (64 * 64 * 8), $"{richCost} {plainCost}");

        // Room for one rich and one plain output, not for two rich ones.
        await using var harness = new SchedulerHarness(hooks: new SchedulerTestHooks { MaxRetainedOutputCost = richCost + plainCost });
        await harness.StartAsync("a.1s.ps1", "b.1s.ps1");
        harness.Ops.LastRun("a.1s.ps1").Succeed(rich);
        await harness.SettleAsync();
        Assert.Equal(richCost, harness.Snapshot.RetainedOutputCost);
        harness.Ops.LastRun("b.1s.ps1").Succeed(rich);
        await harness.SettleAsync();
        Assert.Null(harness.Plugin("b.1s.ps1").Output);
        Assert.Equal(PluginRunDisposition.NotPublished, harness.Plugin("b.1s.ps1").LastRun!.Disposition);
        Assert.Contains(harness.Snapshot.Diagnostics, diagnostic => diagnostic.Code == SchedulerDiagnosticCode.OutputBudgetExceeded);
        Assert.Equal(richCost, harness.Snapshot.RetainedOutputCost);

        // Published again and again: one model is kept, not all of them.
        for (int i = 0; i < 20; i++)
        {
            await harness.AdvanceAsync(TimeSpan.FromSeconds(5));
            harness.Ops.LastRun("a.1s.ps1").Succeed(rich);
            await harness.SettleAsync();
            Assert.Equal(richCost, harness.Snapshot.RetainedOutputCost);
        }

        // A plain one fits beside it; a rich one replaced by a plain one releases the difference.
        harness.Ops.LastRun("b.1s.ps1").Succeed(plain);
        await harness.SettleAsync();
        Assert.Equal(richCost + plainCost, harness.Snapshot.RetainedOutputCost);
        await harness.AdvanceAsync(TimeSpan.FromSeconds(5));
        harness.Ops.LastRun("a.1s.ps1").Succeed(plain);
        await harness.SettleAsync();
        Assert.Equal(2 * plainCost, harness.Snapshot.RetainedOutputCost);

        // Removal and revocation release everything.
        harness.Ops.Delete("b.1s.ps1");
        await harness.RescanAsync();
        Assert.Equal(plainCost, harness.Snapshot.RetainedOutputCost);
        harness.Ops.Revoke("a.1s.ps1");
        harness.Scheduler.NotifyTrustChanged(Id("a.1s.ps1"));
        await harness.SettleAsync();
        Assert.Equal(0, harness.Snapshot.RetainedOutputCost);
    }

    [Fact]
    public async Task EverySampleCounts()
    {
        string fits = Rich(1, 32);
        await using var harness = new SchedulerHarness(hooks: new SchedulerTestHooks { MaxRetainedOutputCost = Cost(fits) });
        await harness.StartAsync("a.1s.ps1");
        harness.Ops.LastRun("a.1s.ps1").Succeed(Rich(1, 33));
        await harness.SettleAsync();
        Assert.Null(harness.Plugin("a.1s.ps1").Output);
        await harness.AdvanceAsync(TimeSpan.FromSeconds(5));
        harness.Ops.LastRun("a.1s.ps1").Succeed(fits);
        await harness.SettleAsync();
        Assert.NotNull(harness.Plugin("a.1s.ps1").Output);
    }
}
