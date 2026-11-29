using TrayWisp.Core.Output;
using TrayWisp.Core.Scheduling;
using TrayWisp.Runtime.Scheduling;

namespace TrayWisp.Desktop.Tray;

// What the action in progress is doing.
internal enum HostActionPhase
{
    None,

    // A confirmation is open, or the action is being checked before one.
    Confirming,

    // A refresh request is being checked and enqueued.
    RequestingRefresh,

    // A URL is being authorized. The operating system has not been called.
    AuthorizingUrl,

    // The operating system's URL handoff has been called and has not returned. It cannot be cancelled.
    HandingOffUrl,

    // A program is reserved, starting or running in the scheduler.
    RunningProgram,
}

// Carries out output actions after an explicit click (docs/output-actions.md). One external action at a time per host:
// a click while another action (or its confirmation) is in progress is rejected and reported, never queued. Every step
// re-checks the binding against the scheduler: before the confirmation, after it (the authoritative trust check of the
// bound approval runs then, for URLs in HandOffUrlActionAsync and for programs at launch in RunCommandActionAsync), and
// with an authoritative check of its own for any refresh request. A confirmation is never remembered.
//
// Activate, Stop and the continuations of RunAsync run on the UI thread; trust checks, the URL handoff and process work run
// on the thread pool inside the scheduler's operations.
internal sealed class ActionCoordinator(PluginScheduler scheduler, IHostUi ui, IUrlLauncher urls, HostDiagnostics diagnostics, Action<NotificationKind, string> notify, Func<HostState> host) : IDisposable
{
    // Guards _stopped, _phase and _disposed: the begin of a URL handoff (on the thread pool) and Stop exclude each other.
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _stopping = new();
    private Task _current = Task.CompletedTask;
    private Task _delivery = Task.CompletedTask;
    private HostActionPhase _phase;
    private bool _busy;
    private volatile bool _stopped;
    private bool _commandsHalted;
    private bool _disposed;

    public bool IsBusy => _busy;

    // Completes when the action in progress (if any) has ended.
    public Task Current => _current;

    // Completes when the action in progress and, after Stop, the delivery of its cancellation have ended. Never faults.
    public Task Ended => Task.WhenAll(_current, _delivery);

    // Delivering the cancellation failed (a callback threw). Set before Ended completes.
    public bool CancellationFailed { get; private set; }

    public HostActionPhase Phase
    {
        get
        {
            lock (_gate)
            {
                return _phase;
            }
        }
    }

    public void Activate(OutputActionBinding binding)
    {
        if (_stopped)
        {
            Report(DesktopDiagnosticSeverity.Warning, DesktopDiagnosticCode.ActionHostStopping, "TrayWisp is exiting; the menu entry was not carried out.", binding);
            return;
        }

        if (_busy)
        {
            Report(DesktopDiagnosticSeverity.Warning, DesktopDiagnosticCode.ActionBusy, "Another action is in progress; this menu entry was not carried out. Try again when it has finished.", binding);
            return;
        }

        _busy = true;
        _current = RunAsync(binding);
    }

    // Stops accepting actions and cancels the action in progress. Never blocks and never throws: the token is cancelled when
    // this returns, and its callbacks (windows, the scheduler, the trust store's lock wait) run on the thread pool, so one
    // that blocks or throws cannot hold the UI thread. From here on no URL handoff can begin; one that had begun before is
    // reported by Phase and cannot be cancelled.
    public void Stop()
    {
        lock (_gate)
        {
            if (_stopped)
            {
                return;
            }

            _stopped = true;
            _delivery = DeliverCancellationAsync();
        }
    }

    // Releases the cancellation source once nothing uses it any more: the action and the delivery of its cancellation have
    // ended. Before that it releases nothing and may be called again. A cancelled source's event (if a trust store lock wait
    // allocated one) is closed explicitly, as the scheduler does for its own sources.
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed || !_current.IsCompleted || !_delivery.IsCompleted)
            {
                return;
            }

            _disposed = true;
            _stopped = true;
            if (_stopping.IsCancellationRequested)
            {
                _stopping.Token.WaitHandle.Dispose();
            }

            _stopping.Dispose();
        }
    }

    // For work that outlived its shutdown bound: releases the cancellation source if and when that work ends.
    public void DisposeWhenEnded() =>
        Ended.ContinueWith(static (_, state) => ((ActionCoordinator)state!).Dispose(), this, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);

    // For tests: whether the cancellation source has been released.
    internal bool IsDisposed
    {
        get
        {
            lock (_gate)
            {
                return _disposed;
            }
        }
    }

    internal CancellationToken StoppingToken => _stopping.Token;

    private async Task DeliverCancellationAsync()
    {
        try
        {
            await _stopping.CancelAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            CancellationFailed = true;
            diagnostics.Add(DesktopDiagnosticSeverity.Error, DesktopDiagnosticCode.ShutdownFailed, $"Cancelling the action in progress failed ({exception.GetType().Name}).");
        }
    }

    private async Task RunAsync(OutputActionBinding binding)
    {
        try
        {
            switch (binding.Action)
            {
                case RefreshAction:
                    await RefreshAsync(binding, "refresh").ConfigureAwait(true);
                    break;
                case UrlAction url:
                    await OpenUrlAsync(binding, url).ConfigureAwait(true);
                    break;
                case CommandAction command:
                    await RunCommandAsync(binding, command).ConfigureAwait(true);
                    break;
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // A programming error: reported (type only, never its message) and the host stays usable. Whatever the scheduler
            // reserved has been released or recorded by the scheduler itself.
            Report(DesktopDiagnosticSeverity.Error, DesktopDiagnosticCode.ActionRejected, $"The action failed unexpectedly ({exception.GetType().Name}).", binding);
        }
        finally
        {
            Enter(HostActionPhase.None);
            _busy = false;
        }
    }

    private void Enter(HostActionPhase phase)
    {
        lock (_gate)
        {
            _phase = phase;
        }
    }

    // The boundary between a handoff that never happens and one that cannot be taken back. Exclusive with Stop: after Stop it
    // always refuses, and a handoff that passed it before Stop is visible as HandingOffUrl.
    private bool TryBeginHandoff()
    {
        lock (_gate)
        {
            if (_stopped)
            {
                return false;
            }

            _phase = HostActionPhase.HandingOffUrl;
            return true;
        }
    }

    private async Task OpenUrlAsync(OutputActionBinding binding, UrlAction action)
    {
        if (!OutputActionPolicy.IsSupportedUrl(action, out string? problem))
        {
            Report(DesktopDiagnosticSeverity.Warning, DesktopDiagnosticCode.ActionUnsupportedTarget, "The link was not opened: " + problem, binding);
            return;
        }

        if (!CheckBinding(binding))
        {
            return;
        }

        Enter(HostActionPhase.Confirming);
        if (!await ui.ConfirmAsync(TrayPresenter.UrlConfirmation(binding, action, host()), _stopping.Token).ConfigureAwait(true))
        {
            Cancelled(binding);
            return;
        }

        if (_stopped)
        {
            LinkNotOpened(binding);
            return;
        }

        // The operating system's registered http/https handler; not a process launch by TrayWisp, and only for this URL. The
        // final authorization and the handoff are one operation on one thread-pool thread: nothing passes through the UI
        // thread or is queued between them.
        Enter(HostActionPhase.AuthorizingUrl);
        bool stopped = false;
        bool HandOff(ValidatedUrl url, out string? reason)
        {
            if (!TryBeginHandoff())
            {
                stopped = true;
                reason = null;
                return false;
            }

            return urls.TryOpen(url, out reason);
        }

        Task<UrlActionResult> operation = scheduler.HandOffUrlActionAsync(binding, HandOff, _stopping.Token);
        ObserveFault(operation);
        UrlActionResult result = await operation.ConfigureAwait(true);
        if (stopped)
        {
            LinkNotOpened(binding);
            return;
        }

        switch (result.Status)
        {
            case UrlActionStatus.HandedOff:
                diagnostics.Add(DesktopDiagnosticSeverity.Info, DesktopDiagnosticCode.UrlHandedOff, $"A link of {Identity(binding)} was handed to the default browser (this does not mean the page loaded).", binding.PluginId);
                if (action.RefreshesPlugin && !_stopped)
                {
                    await RefreshAsync(binding, "follow-up refresh").ConfigureAwait(true);
                }

                break;
            case UrlActionStatus.HandoffFailed:
                Report(DesktopDiagnosticSeverity.Error, DesktopDiagnosticCode.UrlHandoffFailed, "The link could not be handed to the default browser: " + (result.Problem ?? "unknown error") + ".", binding);
                break;
            case UrlActionStatus.TrustDenied:
                Report(DesktopDiagnosticSeverity.Warning, DesktopDiagnosticCode.ActionTrustDenied, $"The link was not opened: the plugin's approval is no longer valid ({result.TrustStatus}). Its output was withdrawn.", binding);
                break;
            case UrlActionStatus.UnsupportedTarget:
                Report(DesktopDiagnosticSeverity.Warning, DesktopDiagnosticCode.ActionUnsupportedTarget, "The link was not opened: " + result.Problem, binding);
                break;
            case UrlActionStatus.Cancelled:
                LinkNotOpened(binding);
                break;
            default:
                ReportBinding(binding, result.BindingStatus);
                break;
        }
    }

    private void LinkNotOpened(OutputActionBinding binding) =>
        Report(DesktopDiagnosticSeverity.Info, DesktopDiagnosticCode.ActionHostStopping, "The link was not opened: TrayWisp is exiting.", binding);

    private async Task RunCommandAsync(OutputActionBinding binding, CommandAction action)
    {
        if (_commandsHalted)
        {
            Report(DesktopDiagnosticSeverity.Error, DesktopDiagnosticCode.CommandCleanupIncomplete, "Programs from plugin menus are disabled until TrayWisp restarts, because the cleanup of an earlier one could not be confirmed.", binding);
            return;
        }

        if (action.RunInTerminal == true)
        {
            Report(DesktopDiagnosticSeverity.Warning, DesktopDiagnosticCode.ActionUnsupportedTerminal, "The program was not run: running programs in a terminal (terminal=true) is not supported.", binding);
            return;
        }

        if (!OutputActionPolicy.IsSupportedExecutablePath(action.Executable, out string? problem))
        {
            Report(DesktopDiagnosticSeverity.Warning, DesktopDiagnosticCode.ActionUnsupportedTarget, "The program was not run: " + problem, binding);
            return;
        }

        if (!CheckBinding(binding))
        {
            return;
        }

        TimeSpan timeout = OutputActionPolicy.DefaultCommandTimeout;
        Enter(HostActionPhase.Confirming);
        if (!await ui.ConfirmAsync(TrayPresenter.CommandConfirmation(binding, action, host(), timeout), _stopping.Token).ConfigureAwait(true))
        {
            Cancelled(binding);
            return;
        }

        if (_stopped)
        {
            Report(DesktopDiagnosticSeverity.Warning, DesktopDiagnosticCode.ActionHostStopping, "TrayWisp is exiting; the program was not run.", binding);
            return;
        }

        Enter(HostActionPhase.RunningProgram);
        Task<CommandActionResult> operation = scheduler.RunCommandActionAsync(binding, timeout, _stopping.Token);
        ObserveFault(operation);
        CommandActionResult result = await operation.ConfigureAwait(true);
        switch (result.Status)
        {
            case CommandActionStatus.Succeeded:
                diagnostics.Add(DesktopDiagnosticSeverity.Info, DesktopDiagnosticCode.CommandSucceeded, $"A program of {Identity(binding)} finished successfully.", binding.PluginId);
                if (result.FollowUpRefresh is { } refresh)
                {
                    ReportRefresh(binding, refresh, "follow-up refresh");
                }

                break;
            case CommandActionStatus.NonZeroExitCode:
                Report(DesktopDiagnosticSeverity.Warning, DesktopDiagnosticCode.CommandFailed, $"The program exited with code {result.ExitCode}.", binding);
                break;
            case CommandActionStatus.TimedOut:
                Report(DesktopDiagnosticSeverity.Warning, DesktopDiagnosticCode.CommandTimedOut, $"The program did not finish within {timeout.TotalSeconds:0} seconds and was stopped.", binding);
                break;
            case CommandActionStatus.Cancelled:
                Report(DesktopDiagnosticSeverity.Info, DesktopDiagnosticCode.CommandCancelled, "The program was cancelled (the plugin changed, or TrayWisp is exiting).", binding);
                break;
            case CommandActionStatus.StartFailed:
                Report(DesktopDiagnosticSeverity.Error, DesktopDiagnosticCode.CommandStartFailed, "The program could not be started.", binding);
                break;
            case CommandActionStatus.Failed:
                Report(DesktopDiagnosticSeverity.Error, DesktopDiagnosticCode.CommandFailed, "The program was stopped: its supervision failed or it wrote too much output.", binding);
                break;
            case CommandActionStatus.CleanupIncomplete:
                _commandsHalted = true;
                Report(DesktopDiagnosticSeverity.Error, DesktopDiagnosticCode.CommandCleanupIncomplete, "TrayWisp could not confirm that the program and the processes it started have ended; some may still be running. Check them yourself. Programs from plugin menus are disabled until TrayWisp restarts.", binding);
                break;
            case CommandActionStatus.UnsupportedTarget:
                Report(DesktopDiagnosticSeverity.Warning, DesktopDiagnosticCode.ActionUnsupportedTarget, "The program was not run: " + DisplayText.Text(result.Problem ?? "it is not a supported program."), binding);
                break;
            case CommandActionStatus.UnsupportedTerminal:
                Report(DesktopDiagnosticSeverity.Warning, DesktopDiagnosticCode.ActionUnsupportedTerminal, "The program was not run: terminal=true is not supported.", binding);
                break;
            case CommandActionStatus.TrustDenied:
                Report(DesktopDiagnosticSeverity.Warning, DesktopDiagnosticCode.ActionTrustDenied, $"The program was not run: the plugin's approval is no longer valid ({result.TrustStatus}). Its output was withdrawn.", binding);
                break;
            case CommandActionStatus.Rejected:
                ReportBinding(binding, result.BindingStatus);
                break;
            default:
                Report(DesktopDiagnosticSeverity.Error, DesktopDiagnosticCode.CommandStartFailed, $"The program was not run ({result.Status}).", binding);
                break;
        }
    }

    // The activation-time check of a refresh (and of a refresh that follows a URL handoff) is the scheduler's, on the thread
    // pool: only an approval that is still exactly the bound one is accepted.
    private async Task RefreshAsync(OutputActionBinding binding, string what)
    {
        Enter(HostActionPhase.RequestingRefresh);
        Task<RefreshRequestStatus> operation = scheduler.RequestActionRefreshAsync(binding, _stopping.Token);
        ObserveFault(operation);
        RefreshRequestStatus status = await operation.ConfigureAwait(true);
        ReportRefresh(binding, status, what);
    }

    // A fault is reported where the operation is awaited; this also observes it when that continuation can no longer run
    // (the UI thread's dispatcher has shut down).
    private static void ObserveFault(Task task) =>
        task.ContinueWith(static completed => _ = completed.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    private void ReportRefresh(OutputActionBinding binding, RefreshRequestStatus status, string what)
    {
        switch (status)
        {
            case RefreshRequestStatus.Accepted or RefreshRequestStatus.Coalesced:
                diagnostics.Add(DesktopDiagnosticSeverity.Info, DesktopDiagnosticCode.RefreshRequested, $"A {what} of {Identity(binding)} was requested ({status}).", binding.PluginId);
                break;
            case RefreshRequestStatus.Stale:
                Report(DesktopDiagnosticSeverity.Warning, DesktopDiagnosticCode.ActionStale, $"The {what} was not requested: the plugin's output changed since the menu was opened. Open the menu again.", binding);
                break;
            case RefreshRequestStatus.TrustDenied:
                Report(DesktopDiagnosticSeverity.Warning, DesktopDiagnosticCode.ActionTrustDenied, $"The {what} was not requested: the plugin's approval is no longer valid. Its output was withdrawn.", binding);
                break;
            case RefreshRequestStatus.Cancelled:
                diagnostics.Add(DesktopDiagnosticSeverity.Info, DesktopDiagnosticCode.ActionHostStopping, $"The {what} of {Identity(binding)} was not requested (cancelled).", binding.PluginId);
                break;
            default:
                Report(DesktopDiagnosticSeverity.Warning, DesktopDiagnosticCode.RefreshRejected, $"The {what} was not requested ({status}).", binding);
                break;
        }
    }

    // The binding before any user interaction: a stale menu never gets as far as a confirmation.
    private bool CheckBinding(OutputActionBinding binding)
    {
        OutputActionBindingStatus status = scheduler.CheckActionBinding(binding);
        if (status == OutputActionBindingStatus.Current)
        {
            return true;
        }

        ReportBinding(binding, status);
        return false;
    }

    private void ReportBinding(OutputActionBinding binding, OutputActionBindingStatus status)
    {
        switch (status)
        {
            case OutputActionBindingStatus.Stale or OutputActionBindingStatus.UnknownPlugin:
                Report(DesktopDiagnosticSeverity.Warning, DesktopDiagnosticCode.ActionStale, "Nothing was done: this menu entry belongs to output that has been replaced or withdrawn. Open the menu again.", binding);
                break;
            case OutputActionBindingStatus.Busy:
                Report(DesktopDiagnosticSeverity.Warning, DesktopDiagnosticCode.ActionBusy, "Nothing was done: the plugin is running or no execution slot is free. Try again shortly.", binding);
                break;
            case OutputActionBindingStatus.ExecutionHalted or OutputActionBindingStatus.NotRunning:
                Report(DesktopDiagnosticSeverity.Error, DesktopDiagnosticCode.ActionRejected, $"Nothing was done: TrayWisp is not running plugins ({status}).", binding);
                break;
            default:
                Report(DesktopDiagnosticSeverity.Warning, DesktopDiagnosticCode.ActionRejected, $"Nothing was done: the plugin cannot act now ({status}).", binding);
                break;
        }
    }

    private void Cancelled(OutputActionBinding binding) =>
        diagnostics.Add(DesktopDiagnosticSeverity.Info, DesktopDiagnosticCode.ActionCancelledByUser, $"An action of {Identity(binding)} was not confirmed; nothing was done.", binding.PluginId);

    private void Report(DesktopDiagnosticSeverity severity, DesktopDiagnosticCode code, string message, OutputActionBinding binding)
    {
        DesktopDiagnostic diagnostic = diagnostics.Add(severity, code, $"{message} (plugin {Identity(binding)})", binding.PluginId);
        NotificationKind kind = severity switch
        {
            DesktopDiagnosticSeverity.Error => NotificationKind.Error,
            DesktopDiagnosticSeverity.Warning => NotificationKind.Warning,
            _ => NotificationKind.Information,
        };
        if (!_stopped)
        {
            notify(kind, $"{diagnostic.CodeText}: {message}\nPlugin: {Identity(binding)}");
        }
    }

    private static string Identity(OutputActionBinding binding) => DisplayText.TruncateMiddle(DisplayText.Identity(binding.PluginId.Value), TrayPresenter.MaxMenuIdentityLength);
}
