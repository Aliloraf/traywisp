using System.Collections.Immutable;
using TrayWisp.Core.Execution;
using TrayWisp.Core.Output;
using TrayWisp.Core.Scheduling;
using TrayWisp.Core.Trust;
using TrayWisp.Runtime.Execution;
using TrayWisp.Runtime.Trust;

namespace TrayWisp.Runtime.Scheduling;

// Output-driven actions (docs/output-actions.md). Every activation is checked against the scheduler's current state under
// its lock: the binding must still name the plugin's current published output (same object, so the same run and approval
// identity), at the same lifecycle revision, while the plugin is tracked and eligible. Refreshes and URL actions make an
// authoritative trust check of the bound approval between two such checks, on a background thread: a refresh is enqueued
// atomically with the second check and runs only under the bound approval, and a URL is handed off immediately after it, on
// the same thread. Command actions are reserved like a run (one execution slot, the plugin identity, the cleanup registry,
// shutdown) and launched by the engine under a launch-time check of the bound approval. No file system, trust store or
// process work and no caller code (cancellation callbacks, URL handoffs) runs under the lock.
public sealed partial class PluginScheduler
{
    /// <summary>
    /// Whether <paramref name="binding"/> still describes the producing plugin's current published output, without any
    /// trust check. A point-in-time observation for presentation (for example before showing a confirmation); it authorizes
    /// nothing.
    /// </summary>
    public OutputActionBindingStatus CheckActionBinding(OutputActionBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);
        lock (_gate)
        {
            return CheckBindingLocked(binding, out _);
        }
    }

    /// <summary>
    /// Requests a refresh of the producing plugin for an output action that asks for one (<see cref="RefreshAction"/>, or
    /// <c>refresh=true</c> after a URL handoff). Three steps, on a background thread: the binding is checked
    /// (<see cref="RefreshRequestStatus.Stale"/> and no trust check when it is not current); the authoritative trust check
    /// <see cref="PluginTrustService.CheckTrust(PluginApprovalIdentity, CancellationToken)"/> of exactly the bound approval is
    /// made, outside the lock; and the binding is checked again and the request enqueued in one locked step. A denial reports
    /// <see cref="RefreshRequestStatus.TrustDenied"/>, enqueues nothing and invalidates the plugin's state at once (output
    /// withdrawn, runs cancelled, a fresh trust check requested) unless a newer lifecycle has replaced the bound one. An
    /// accepted refresh then runs like a manual refresh (same slots, no overlap, minimum relaunch delay), but only under
    /// exactly the bound approval: the launch-time check requires it, and any invalidation of the plugin before the launch
    /// drops the request. Merged with a pending host refresh (<see cref="RefreshRequestStatus.Coalesced"/>), which keeps the
    /// host request's semantics.
    /// </summary>
    /// <param name="binding">A binding of an action that requests a refresh.</param>
    /// <param name="cancellationToken">Cancels the request (<see cref="RefreshRequestStatus.Cancelled"/>) until it has been enqueued.</param>
    /// <exception cref="ArgumentException">The bound action does not request a refresh.</exception>
    public async Task<RefreshRequestStatus> RequestActionRefreshAsync(OutputActionBinding binding, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(binding);
        if (!binding.Action.RefreshesPlugin)
        {
            throw new ArgumentException("The bound action does not request a refresh of its plugin.", nameof(binding));
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return RefreshRequestStatus.Cancelled;
        }

        PluginEntry? producer;
        lock (_gate)
        {
            if (RefreshRejectionLocked(binding, out producer) is { } rejection)
            {
                return rejection;
            }
        }

        // Never on the caller's thread (for example a UI thread): the check hashes the plugin file under the store lock.
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        if (CheckBoundApproval(binding, cancellationToken) is not { } decision)
        {
            return RefreshRequestStatus.Cancelled;
        }

        RefreshRequestStatus status;
        lock (_gate)
        {
            if (!Approves(decision, binding))
            {
                WithdrawAfterDenialLocked(binding, producer!);
                status = RefreshRequestStatus.TrustDenied;
            }
            else
            {
                status = cancellationToken.IsCancellationRequested ? RefreshRequestStatus.Cancelled : RequestActionRefreshLocked(binding);
            }

            Commit();
        }

        if (status is RefreshRequestStatus.Accepted or RefreshRequestStatus.TrustDenied)
        {
            RequestPump();
        }

        return status;
    }

    /// <summary>
    /// Carries out one URL action: the final authorization and the handoff are one operation on one background thread, with
    /// nothing queued between them. The URL is checked against <see cref="OutputActionPolicy"/> and the binding for being
    /// current; then the authoritative trust check
    /// <see cref="PluginTrustService.CheckTrust(PluginApprovalIdentity, CancellationToken)"/> of exactly the bound approval is
    /// made; then, in one locked step, the binding (hence the plugin's current output, eligibility and the scheduler's own
    /// state) and <paramref name="cancellationToken"/> are checked again; and only then, immediately and without any lock held,
    /// <paramref name="handoff"/> is called, exactly once. A denial invalidates the plugin's state at once (output withdrawn,
    /// runs cancelled, a fresh trust check requested) unless a newer lifecycle has replaced the bound one. A change after that
    /// last check is not observed: the check cannot be made atomic with an operation of the operating system.
    /// </summary>
    /// <remarks>
    /// The <see cref="ValidatedUrl"/> passed to <paramref name="handoff"/> is for that one call; it is not a permission that can
    /// be kept. The call may block for as long as the handoff does: it holds no execution slot, and the scheduler's shutdown
    /// neither waits for it nor cancels it once it has begun. The host bounds its own wait.
    /// </remarks>
    /// <param name="binding">A binding of a <see cref="UrlAction"/>.</param>
    /// <param name="handoff">Hands the URL to the operating system. Called on a thread-pool thread; its exceptions propagate.</param>
    /// <param name="cancellationToken">Cancels the action until the handoff begins.</param>
    /// <exception cref="ArgumentException">The bound action is not a <see cref="UrlAction"/>.</exception>
    public async Task<UrlActionResult> HandOffUrlActionAsync(OutputActionBinding binding, UrlHandoff handoff, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(binding);
        ArgumentNullException.ThrowIfNull(handoff);
        if (binding.Action is not UrlAction url)
        {
            throw new ArgumentException("The bound action is not a URL action.", nameof(binding));
        }

        if (!OutputActionPolicy.IsSupportedUrl(url, out string? problem))
        {
            return UrlResult(UrlActionStatus.UnsupportedTarget, OutputActionBindingStatus.Current, problem: problem);
        }

        OutputActionBindingStatus status;
        PluginEntry? producer;
        lock (_gate)
        {
            status = CheckBindingLocked(binding, out producer);
        }

        if (status != OutputActionBindingStatus.Current)
        {
            return UrlResult(UrlActionStatus.Rejected, status);
        }

        // Never on the caller's thread (for example a UI thread): neither the check nor the handoff.
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        if (CheckBoundApproval(binding, cancellationToken) is not { } decision)
        {
            return UrlResult(UrlActionStatus.Cancelled, status);
        }

        bool approved = Approves(decision, binding);
        lock (_gate)
        {
            status = CheckBindingLocked(binding, out _);
            if (!approved)
            {
                WithdrawAfterDenialLocked(binding, producer!);
            }

            Commit();
        }

        if (!approved)
        {
            RequestPump();
            return UrlResult(UrlActionStatus.TrustDenied, status, decision);
        }

        if (status != OutputActionBindingStatus.Current)
        {
            return UrlResult(UrlActionStatus.Rejected, status, decision);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return UrlResult(UrlActionStatus.Cancelled, status, decision);
        }

        _hooks?.HandoffStarting?.Invoke(binding.PluginId);
        bool accepted = handoff(new ValidatedUrl(url.Url.OriginalString), out problem);
        return UrlResult(accepted ? UrlActionStatus.HandedOff : UrlActionStatus.HandoffFailed, status, decision, accepted ? null : problem);
    }

    /// <summary>
    /// Runs the command action of <paramref name="binding"/> once. The binding is checked and the plugin reserved
    /// atomically: like a run, the action holds one execution slot and the plugin's identity (no run or other action of the
    /// plugin overlaps it, and <see cref="OutputActionBindingStatus.Busy"/> is returned instead of waiting), it is cancelled
    /// by every invalidation of the plugin and by shutdown, and an unconfirmed cleanup blocks the plugin and keeps the slot
    /// for the scheduler's lifetime. The engine validates the executable (a fully qualified local <c>.exe</c> outside the
    /// plugin root), makes the authoritative launch-time trust check with exactly the bound approval, and launches the
    /// program directly with the action's arguments, closed standard input, discarded bounded output, a timeout and
    /// job-object cleanup. With <c>refresh=true</c>, the producing plugin is refreshed after a
    /// <see cref="CommandActionStatus.Succeeded"/> outcome only, only while the binding is still current, only after an
    /// authoritative trust check of the bound approval made when the program had ended, and never after
    /// <paramref name="cancellationToken"/> was cancelled.
    /// </summary>
    /// <param name="binding">A binding of a <see cref="CommandAction"/>.</param>
    /// <param name="timeout">The program's timeout; <see cref="OutputActionPolicy.DefaultCommandTimeout"/> when <see langword="null"/>.</param>
    /// <param name="cancellationToken">
    /// Cancels the action: already cancelled, nothing is reserved; before the launch, nothing is started; afterwards, the
    /// program is terminated. It is connected to the action before the action's worker can reach the engine.
    /// </param>
    /// <exception cref="ArgumentException">The bound action is not a <see cref="CommandAction"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The timeout is outside the engine's supported range.</exception>
    public async Task<CommandActionResult> RunCommandActionAsync(OutputActionBinding binding, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(binding);
        if (binding.Action is not CommandAction command)
        {
            throw new ArgumentException("The bound action is not a command action.", nameof(binding));
        }

        TimeSpan limit = timeout ?? OutputActionPolicy.DefaultCommandTimeout;
        if (limit < PluginExecutionOptions.MinTimeout || limit > PluginExecutionOptions.MaxTimeout)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), limit, "The timeout must be between PluginExecutionOptions.MinTimeout and PluginExecutionOptions.MaxTimeout.");
        }

        // The request's own form first: nothing is reserved for a target that can never run.
        if (command.RunInTerminal == true)
        {
            return CommandResult(CommandActionStatus.UnsupportedTerminal, OutputActionBindingStatus.Current, problem: "Running a command action in a terminal (terminal=true) is not supported.");
        }

        if (!OutputActionPolicy.IsSupportedExecutablePath(command.Executable, out string? problem))
        {
            return CommandResult(CommandActionStatus.UnsupportedTarget, OutputActionBindingStatus.Current, problem: problem);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return CommandResult(CommandActionStatus.Cancelled, OutputActionBindingStatus.Current);
        }

        // The caller's cancellation is connected before anything is reserved, so it is the attempt's from its first moment:
        // a cancellation before the reservation prevents it, and one after it reaches an attempt whose worker cannot have
        // called the engine uncancelled. Registered outside the lock (an already cancelled token runs the callback at once).
        var request = new ActionRequest(this);
        CancellationTokenRegistration registration = cancellationToken.UnsafeRegister(static state => ((ActionRequest)state!).Cancel(), request);
        try
        {
            _hooks?.ActionReserving?.Invoke(binding.PluginId);
            Task<CommandActionResult> work;
            lock (_gate)
            {
                if (request.Cancelled || cancellationToken.IsCancellationRequested)
                {
                    return CommandResult(CommandActionStatus.Cancelled, OutputActionBindingStatus.Current);
                }

                OutputActionBindingStatus status = CheckBindingLocked(binding, out PluginEntry? entry);
                if (status == OutputActionBindingStatus.Current && (_active.ContainsKey(entry!.Id) || _maxConcurrency - _active.Count - _blocks.Count <= 0))
                {
                    status = OutputActionBindingStatus.Busy;
                }

                if (status != OutputActionBindingStatus.Current)
                {
                    return CommandResult(CommandActionStatus.Rejected, status);
                }

                var attempt = new Attempt(++_attemptSequence, entry!, entry!.Revision, binding.Approval, RefreshTrigger.Manual, Now(), _time.GetUtcNow(), AttemptKind.CommandAction) { CallerToken = cancellationToken };
                request.Attempt = attempt;
                _active.Add(entry.Id, attempt);
                _undisposedAttemptSources++;
                entry.Queued = false;
                MarkChanged(entry);

                // RunActionAttemptAsync yields at once, so nothing of the action executes under the lock.
                work = RunActionAttemptAsync(attempt, binding, command, limit);
                attempt.Task = work;
                ObserveFaults(attempt.Task, "an output action", attempt);
                Commit();
            }

            return await work.ConfigureAwait(false);
        }
        finally
        {
            // Unregister does not wait for a callback that is running: such a callback finds an attempt that has ended and
            // does nothing, so there is nothing to wait for (and nothing a wait could deadlock with).
            registration.Unregister();
        }
    }

    // Connects a caller's cancellation token to the attempt it reserves. Guarded by the scheduler's lock.
    private sealed class ActionRequest(PluginScheduler scheduler)
    {
        public bool Cancelled { get; private set; }

        public Attempt? Attempt { get; set; }

        // The token's callback: only marks memory and signals the attempt's own source with CancelAsync (whose callbacks run
        // on the thread pool), so it neither blocks its caller nor runs anything else under the lock.
        public void Cancel()
        {
            lock (scheduler._gate)
            {
                Cancelled = true;
                if (Attempt is { } attempt && scheduler._active.TryGetValue(attempt.PluginId, out Attempt? active) && ReferenceEquals(active, attempt))
                {
                    scheduler.RequestCancel(attempt);
                    scheduler.Commit();
                }
            }
        }
    }

    private async Task<CommandActionResult> RunActionAttemptAsync(Attempt attempt, OutputActionBinding binding, CommandAction command, TimeSpan timeout)
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        CommandActionOutcome? outcome = null;
        Exception? fault = null;
        PluginTrustDecision? followUpCheck = null;
        bool started = false;
        try
        {
            _hooks?.AttemptStarting?.Invoke(attempt.PluginId);

            // As for runs: an attempt superseded or cancelled since its reservation never reaches the engine, and one
            // superseded or cancelled after this decision reaches it with a token that is already cancelled. The caller's
            // token is read too: its callback may not have run yet.
            lock (_gate)
            {
                if (attempt.CallerToken.IsCancellationRequested)
                {
                    RequestCancel(attempt);
                }

                started = IsCurrent(attempt) && !attempt.CancelRequested;
                Commit();
            }

            if (started)
            {
                _hooks?.EngineCalling?.Invoke(attempt.PluginId);
                Task<CommandActionOutcome> run = _ops.RunCommandActionAsync(Root, attempt.PluginId, attempt.Expected, command, timeout, attempt.Cancellation.Token);
                attempt.RunTask = run;
                attempt.Phase = AttemptPhase.Running;
                Pulse();
                outcome = await run.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
                attempt.Phase = AttemptPhase.Finishing;
                if (ShouldCheckFollowUp(attempt, binding, command, outcome))
                {
                    // The approval may have been revoked while the program ran: the refresh is requested only if it is
                    // still exactly the bound one. Cancelled with the attempt.
                    followUpCheck = _ops.CheckApproval(binding.Approval, attempt.Cancellation.Token);
                }
            }
        }
        catch (OperationCanceledException) when (outcome is not null && attempt.Cancellation.IsCancellationRequested)
        {
            // The follow-up check was cancelled: no refresh is requested. The program's outcome stands.
        }
        catch (Exception exception) when (!IsFatal(exception))
        {
            fault = exception;
        }
        finally
        {
            attempt.Phase = AttemptPhase.Finishing;
        }

        CommandActionResult result = CompleteAction(attempt, binding, command, outcome, followUpCheck, fault, started);
        Pulse();
        return result;
    }

    // Whether a successful program's follow-up refresh is worth an authoritative check: not after a cancellation by the
    // caller, and not for a binding that is no longer current (CompleteAction then reports why, and never enqueues).
    private bool ShouldCheckFollowUp(Attempt attempt, OutputActionBinding binding, CommandAction command, CommandActionOutcome outcome)
    {
        if (outcome.Status != CommandActionStatus.Succeeded || !command.RefreshesPlugin)
        {
            return false;
        }

        lock (_gate)
        {
            return !attempt.CallerToken.IsCancellationRequested && RefreshRejectionLocked(binding, out _) is null;
        }
    }

    private CommandActionResult CompleteAction(Attempt attempt, OutputActionBinding binding, CommandAction command, CommandActionOutcome? outcome, PluginTrustDecision? followUpCheck, Exception? fault, bool started)
    {
        // Without a confirmed cleanup, processes may still run. An engine call that failed unexpectedly may have started
        // one. An attempt that never reached the engine, or an outcome that started nothing, did not.
        bool cleanupUnresolved = started && (outcome is null || outcome.Status == CommandActionStatus.CleanupIncomplete || outcome.Cleanup.Status == ProcessCleanupStatus.Incomplete);
        try
        {
            lock (_gate)
            {
                attempt.WorkerEnded = true;
                _hooks?.FaultPoint?.Invoke(SchedulerFaultPoint.Completion);
                if (cleanupUnresolved)
                {
                    RecordCleanupIncident(attempt, _time.GetUtcNow());
                }

                if (_active.TryGetValue(attempt.PluginId, out Attempt? active) && ReferenceEquals(active, attempt))
                {
                    _active.Remove(attempt.PluginId);
                }

                if (fault is not null)
                {
                    Fault(fault, "an output action");
                }

                bool current = IsCurrent(attempt);
                if (outcome?.Status == CommandActionStatus.TrustDenied && current)
                {
                    // The launch-time check no longer confirms the approval the output was published under.
                    Invalidate(attempt.Entry, requestTrustCheck: attempt.Entry.LanguageSupported);
                }

                RefreshRequestStatus? followUp = null;
                if (outcome?.Status == CommandActionStatus.Succeeded && command.RefreshesPlugin && fault is null && !attempt.CallerToken.IsCancellationRequested)
                {
                    followUp = FollowUpRefreshLocked(attempt, binding, followUpCheck);
                }

                TryReleaseCancellation(attempt);
                _dirty = true;
                TryFinishStop();
                Commit();
                RequestPump();

                CommandActionStatus status = outcome?.Status
                    ?? (cleanupUnresolved ? CommandActionStatus.CleanupIncomplete : CommandActionStatus.Cancelled);
                return new CommandActionResult(
                    status,
                    OutputActionBindingStatus.Current,
                    outcome?.TrustStatus,
                    outcome?.TrustDiagnostics ?? [],
                    outcome?.Diagnostics ?? [],
                    outcome?.ExecutablePath,
                    outcome?.ExitCode,
                    outcome?.Cleanup ?? (started ? new PluginProcessCleanup(ProcessCleanupStatus.Incomplete, rootExitConfirmed: false, jobObjectAssigned: false, remainingJobProcesses: null) : PluginProcessCleanup.NotStarted),
                    outcome?.Elapsed ?? TimeSpan.Zero,
                    outcome?.Problem,
                    followUp);
            }
        }
        catch (Exception exception) when (!IsFatal(exception))
        {
            CompletionFailed(attempt, cleanupUnresolved, exception);
            return CommandResult(cleanupUnresolved ? CommandActionStatus.CleanupIncomplete : CommandActionStatus.Failed, OutputActionBindingStatus.Current);
        }
    }

    // The follow-up refresh of a successful program, atomic with the check that the output is still the bound one, only
    // after an authoritative check made when the program had ended, and never under another approval.
    private RefreshRequestStatus FollowUpRefreshLocked(Attempt attempt, OutputActionBinding binding, PluginTrustDecision? check)
    {
        if (check is null)
        {
            // The binding was not current when the program ended, or the check was cancelled by an invalidation or shutdown.
            return RefreshRejectionLocked(binding, out _) ?? RefreshRequestStatus.Stale;
        }

        if (!Approves(check, binding))
        {
            WithdrawAfterDenialLocked(binding, attempt.Entry);
            return RefreshRequestStatus.TrustDenied;
        }

        return RequestActionRefreshLocked(binding);
    }

    // Enqueues a refresh bound to the binding's approval. Only after an authoritative check confirmed that approval.
    private RefreshRequestStatus RequestActionRefreshLocked(OutputActionBinding binding)
    {
        if (RefreshRejectionLocked(binding, out PluginEntry? entry) is { } rejection)
        {
            return rejection;
        }

        if (entry!.ManualPending)
        {
            // Already pending: a host request keeps its own semantics, an action request is bound to the same approval.
            return RefreshRequestStatus.Coalesced;
        }

        entry.ManualPending = true;
        entry.ManualExpectedApproval = binding.Approval;
        entry.ManualRequestedTimestamp = Now();
        MarkChanged(entry);
        return RefreshRequestStatus.Accepted;
    }

    // Why a refresh of the binding's plugin cannot be requested now, or null when the binding is current.
    private RefreshRequestStatus? RefreshRejectionLocked(OutputActionBinding binding, out PluginEntry? entry) =>
        CheckBindingLocked(binding, out entry) switch
        {
            OutputActionBindingStatus.Current => null,
            OutputActionBindingStatus.NotRunning => RefreshRequestStatus.NotRunning,
            OutputActionBindingStatus.ExecutionHalted => RefreshRequestStatus.ExecutionHalted,
            OutputActionBindingStatus.UnknownPlugin => RefreshRequestStatus.UnknownPlugin,
            OutputActionBindingStatus.CleanupBlocked => RefreshRequestStatus.CleanupBlocked,
            OutputActionBindingStatus.NotEligible => PluginSchedulingPolicy.GetManualRefreshRejection(Eligibility(entry!)) ?? RefreshRequestStatus.Stale,
            _ => RefreshRequestStatus.Stale,
        };

    // The authoritative trust check of exactly the bound approval, on a background thread and never under the lock. Null
    // when it was cancelled.
    private PluginTrustDecision? CheckBoundApproval(OutputActionBinding binding, CancellationToken cancellationToken)
    {
        try
        {
            return _ops.CheckApproval(binding.Approval, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private static bool Approves(PluginTrustDecision decision, OutputActionBinding binding) =>
        decision.IsApproved && decision.Approval == binding.Approval;

    // After an authoritative denial of the bound approval: the state published under it is withdrawn and a fresh check is
    // requested. Only while the plugin is still in the bound lifecycle: the entry is the very one the binding was current for
    // when the action began (revisions are counted per entry, so an entry created after a removal can have the same one), and
    // its revision is the bound one (every newer approval, invalidation or suspension that cancels runs has a newer one). A
    // result about another lifecycle withdraws nothing. If the plugin holds exactly the denied approval again, it is not
    // known which was observed later, the denial or that approval: a fresh check is requested, and it alone decides. A denial
    // never sets a trust status itself, so it cannot overwrite a newer observation.
    private void WithdrawAfterDenialLocked(OutputActionBinding binding, PluginEntry producer)
    {
        if (_lifecycle != SchedulerLifecycle.Running || binding.Approval.Key.Root != Root || !_plugins.TryGetValue(binding.PluginId, out PluginEntry? entry))
        {
            return;
        }

        if (ReferenceEquals(entry, producer) && entry.Revision == binding.LifecycleRevision)
        {
            Invalidate(entry, requestTrustCheck: entry.LanguageSupported);
        }
        else if (entry.Approval == binding.Approval)
        {
            RequestTrustCheck(entry);
        }
    }

    // Under the lock: whether the binding names the plugin's current published output. The entry is returned whenever the
    // plugin is tracked.
    private OutputActionBindingStatus CheckBindingLocked(OutputActionBinding binding, out PluginEntry? entry)
    {
        entry = null;
        if (_lifecycle == SchedulerLifecycle.Faulted || (_lifecycle == SchedulerLifecycle.Running && _executionHalted))
        {
            return OutputActionBindingStatus.ExecutionHalted;
        }

        if (_lifecycle != SchedulerLifecycle.Running)
        {
            return OutputActionBindingStatus.NotRunning;
        }

        if (binding.Approval.Key.Root != Root || !_plugins.TryGetValue(binding.PluginId, out entry))
        {
            return OutputActionBindingStatus.UnknownPlugin;
        }

        if (_blocks.ContainsKey(entry.Id))
        {
            return OutputActionBindingStatus.CleanupBlocked;
        }

        if (Eligibility(entry) != PluginEligibility.Eligible)
        {
            return OutputActionBindingStatus.NotEligible;
        }

        bool current = entry.Revision == binding.LifecycleRevision
            && ReferenceEquals(entry.Output, binding.PublishedOutput)
            && IsPublishable(entry)
            && entry.Approval == binding.Approval;
        return current ? OutputActionBindingStatus.Current : OutputActionBindingStatus.Stale;
    }

    private static UrlActionResult UrlResult(UrlActionStatus status, OutputActionBindingStatus bindingStatus, PluginTrustDecision? decision = null, string? problem = null) =>
        new(status, bindingStatus, decision?.Status, decision?.Diagnostics ?? [], problem);

    private static CommandActionResult CommandResult(CommandActionStatus status, OutputActionBindingStatus bindingStatus, string? problem = null) =>
        new(status, bindingStatus, trustStatus: null, [], [], executablePath: null, exitCode: null, PluginProcessCleanup.NotStarted, TimeSpan.Zero, problem, followUpRefresh: null);
}
