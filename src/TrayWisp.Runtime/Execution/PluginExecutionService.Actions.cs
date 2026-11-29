using System.Collections.Immutable;
using System.Diagnostics;
using System.Runtime.Versioning;
using TrayWisp.Core.Execution;
using TrayWisp.Core.Output;
using TrayWisp.Core.Plugins;
using TrayWisp.Core.Trust;
using TrayWisp.Runtime.Scheduling;
using TrayWisp.Runtime.Trust;

namespace TrayWisp.Runtime.Execution;

// What happened to one command action in the engine. Internal: the scheduler turns it into a CommandActionResult.
internal sealed class CommandActionOutcome
{
    public CommandActionStatus Status { get; init; }

    public PluginTrustStatus? TrustStatus { get; init; }

    public ImmutableArray<TrustDiagnostic> TrustDiagnostics { get; init; } = [];

    public ImmutableArray<ExecutionDiagnostic> Diagnostics { get; init; } = [];

    public string? ExecutablePath { get; init; }

    public int? ExitCode { get; init; }

    public PluginProcessCleanup Cleanup { get; init; } = PluginProcessCleanup.NotStarted;

    public TimeSpan Elapsed { get; init; }

    public string? Problem { get; init; }
}

// Command actions (docs/output-actions.md): the engine's own process supervision (PluginProcessRun: job object, closed
// standard input, bounded captures, timeout, cancellation, confirmed cleanup) for a program named by a plugin's published
// output, under the same authorization rule as plugin runs. The runner is reached only with the lease of an approved
// launch-time check of the producing plugin, made with the approval its output was published under, immediately before
// the launch; the lease (the plugin file and its directories held open, the store not locked) is held until the program
// has ended. There is no public entry point: the scheduler calls this for a current binding it has reserved.
public sealed partial class PluginExecutionService
{
    internal async Task<CommandActionOutcome> RunCommandActionAsync(string rootPath, PluginId pluginId, PluginApprovalIdentity expectedApproval, CommandAction action, TimeSpan timeout, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rootPath);
        ArgumentNullException.ThrowIfNull(pluginId);
        ArgumentNullException.ThrowIfNull(expectedApproval);
        ArgumentNullException.ThrowIfNull(action);
        ValidateTimeout(timeout, nameof(timeout));

        // Leave the caller's thread before any blocking work (validation and the trust check are synchronous).
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        var diagnostics = new ExecutionDiagnosticBag();
        var holder = new LeaseHolder();
        try
        {
            if (!OperatingSystem.IsWindows())
            {
                return new CommandActionOutcome { Status = CommandActionStatus.UnsupportedPlatform, Problem = "Command actions are only supported on Windows." };
            }

            return await RunCommandOnWindowsAsync(rootPath, pluginId, expectedApproval, action, timeout, holder, diagnostics, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Only thrown before a process exists: validation, the trust check or the last check before the launch.
            return new CommandActionOutcome { Status = CommandActionStatus.Cancelled, Diagnostics = diagnostics.ToImmutable() };
        }
        finally
        {
            // A lease exists only on Windows; it never outlives its action.
            if (OperatingSystem.IsWindows())
            {
                holder.Lease?.Dispose();
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private async Task<CommandActionOutcome> RunCommandOnWindowsAsync(string rootPath, PluginId pluginId, PluginApprovalIdentity expectedApproval, CommandAction action, TimeSpan timeout, LeaseHolder holder, ExecutionDiagnosticBag diagnostics, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // 1. The request itself: no terminal, and an explicitly fully qualified .exe path (no PATH lookup, no expansion).
        if (action.RunInTerminal == true)
        {
            return new CommandActionOutcome { Status = CommandActionStatus.UnsupportedTerminal, Problem = "Running a command action in a terminal (terminal=true) is not supported." };
        }

        if (!OutputActionPolicy.IsSupportedExecutablePath(action.Executable, out string? syntaxProblem) || !ConfiguredExecutable.TryParse(action.Executable, out ConfiguredExecutable? executable))
        {
            return new CommandActionOutcome { Status = CommandActionStatus.UnsupportedTarget, Problem = syntaxProblem };
        }

        // 2. The executable, validated like a configured interpreter (drive type, directory chain, short names, the file,
        // its final path and its portable executable header), outside the plugin root. Nothing is run to validate it.
        PluginRoot.TryCreate(rootPath, out PluginRoot? root);
        if (root is null)
        {
            return new CommandActionOutcome { Status = CommandActionStatus.Rejected, Problem = "The plugin root is not a supported path." };
        }

        var resolver = new InterpreterResolver(new InterpreterSearchLocations(null, null, null), root, diagnostics, cancellationToken);
        if (!resolver.TryValidateExecutable(executable, out string? executablePath, out string? problem))
        {
            return new CommandActionOutcome
            {
                Status = CommandActionStatus.UnsupportedTarget,
                Problem = $"The program {TrustPaths.Quote(action.Executable)} cannot be used: {problem}.",
                Diagnostics = diagnostics.ToImmutable(),
            };
        }

        string workingDirectory = Path.GetDirectoryName(executablePath)!;
        ProcessStartInfo startInfo = InterpreterCommand.PrepareAction(executablePath, action.Arguments, workingDirectory, _hooks?.BaseEnvironment);
        cancellationToken.ThrowIfCancellationRequested();

        // 3. The authoritative trust check of the producing plugin, immediately before the launch, requiring exactly the
        // approval its output was published under. Its lease is held until the program has ended.
        PluginTrustDecision decision = _trust.CheckTrustForExecution(rootPath, pluginId, expectedApproval, cancellationToken, out PluginExecutionLease? lease);
        holder.Lease = lease;
        if (lease is null)
        {
            diagnostics.Add(
                PluginDiagnosticSeverity.Error,
                ExecutionDiagnosticCode.TrustDenied,
                $"The output action of {TrustPaths.Quote(pluginId.Value)} was not started: the trust check returned {decision.Status}. Only an action of the current output of an approved, unchanged plugin can run.");
            return new CommandActionOutcome
            {
                Status = CommandActionStatus.TrustDenied,
                TrustStatus = decision.Status,
                TrustDiagnostics = decision.Diagnostics,
                Diagnostics = diagnostics.ToImmutable(),
                ExecutablePath = executablePath,
            };
        }

        if (!PluginRoot.TryCreate(workingDirectory, out PluginRoot? executableDirectory) || decision.Key!.Root.Contains(executableDirectory))
        {
            // Validation already refuses the root; this guards against a root spelled differently by the caller.
            return new CommandActionOutcome
            {
                Status = CommandActionStatus.UnsupportedTarget,
                TrustStatus = decision.Status,
                Problem = $"The program {TrustPaths.Quote(executablePath)} is inside the plugin root, and plugins must not provide their own programs.",
                ExecutablePath = executablePath,
            };
        }

        // 4. Launch and supervise, exactly as a plugin run. Standard output and standard error are captured with the
        // engine's limits only so that the pipes are drained; they are discarded, never parsed or kept.
        var run = new PluginProcessRun(_time, _hooks, diagnostics);
        ProcessRunOutcome outcome = await run.RunAsync(lease, startInfo, timeout, _hooks?.CleanupGracePeriod ?? CleanupGracePeriod, cancellationToken).ConfigureAwait(false);
        CommandActionStatus status = !outcome.Started ? CommandActionStatus.StartFailed
            : outcome.Cleanup.Status == ProcessCleanupStatus.Incomplete ? CommandActionStatus.CleanupIncomplete
            : outcome.TerminationReason switch
            {
                ExecutionTerminationReason.Timeout => CommandActionStatus.TimedOut,
                ExecutionTerminationReason.Cancellation => CommandActionStatus.Cancelled,
                ExecutionTerminationReason.None => outcome.ExitCode == 0 ? CommandActionStatus.Succeeded : CommandActionStatus.NonZeroExitCode,
                _ => CommandActionStatus.Failed,
            };
        return new CommandActionOutcome
        {
            Status = status,
            TrustStatus = decision.Status,
            TrustDiagnostics = decision.Diagnostics,
            Diagnostics = diagnostics.ToImmutable(),
            ExecutablePath = executablePath,
            ExitCode = outcome.ExitCode,
            Cleanup = outcome.Cleanup,
            Elapsed = outcome.Elapsed,
        };
    }

    // Owns the lease of one action from the trust check until the action has ended, on every path.
    private sealed class LeaseHolder
    {
        public PluginExecutionLease? Lease { get; set; }
    }
}
