using System.Collections.Immutable;
using TrayWisp.Core.Plugins;
using TrayWisp.Core.Scheduling;
using TrayWisp.Core.Trust;
using TrayWisp.Desktop.StatusBar;
using TrayWisp.Desktop.Tray;
using TrayWisp.Runtime.Diagnostics;
using TrayWisp.Runtime.Preferences;
using TrayWisp.Runtime.Scheduling;
using TrayWisp.Runtime.Trust;

namespace TrayWisp.Desktop.Management;

// Plugin management (docs/plugin-management.md): the one management window, the one source review kept in memory, and the
// operations the user starts there. At most one operation that can change anything (or its confirmation) and one read-only
// operation at a time; a request while its slot is taken is rejected and reported, never queued. Every operation is bound to
// the identity, and an approval to the review, that started it; whatever is selected when it ends is irrelevant.
//
// Public members and continuations run on the UI thread; the services run on the thread pool. Trust changes go through the
// host's one trust service and are then announced to the scheduler, which applies its own fresh check: nothing here publishes
// a trust state, launches anything or calls the execution engine. After Stop, nothing starts, shows or requests anything; work
// already started reports its actual outcome as a host diagnostic.
internal sealed class ManagementController : IDisposable
{
    // Recent operation reports kept for display, in memory only.
    public const int MaxReports = 16;

    // Disabled plugins whose preference could not be saved, remembered for this session. Further ones stay disabled too, but
    // are not remembered for a reload of the preferences, which is then refused.
    public const int MaxUnsaved = PluginPreferenceStore.MaxRecords;

    private readonly PluginScheduler _scheduler;
    private readonly IManagementServices _services;
    private readonly IManagementUi _ui;
    private readonly HostDiagnostics _diagnostics;
    private readonly Func<HostState> _host;
    private readonly Action<NotificationKind, string> _notify;
    private readonly List<OperationReport> _reports = [];
    private readonly HashSet<PluginId> _unsaved = [];
    private PluginSchedulerSnapshot _snapshot;
    private ManagementOperation? _mutation;
    private ManagementOperation? _read;
    private Task _mutationTask = Task.CompletedTask;
    private Task _readTask = Task.CompletedTask;
    private IManagementWindow? _window;
    private Action? _windowClosed;
    private ManagementViewModel? _view;
    private PluginSourceReview? _review;

    // The plugin, and the scheduler's tracking of it, that the shown review (approvable or not) belongs to.
    private (PluginId Id, long TrackingInstance)? _reviewed;

    // Every plugin was disabled because the session cannot remember further ones individually.
    private bool _allDisabled;
    private volatile bool _stopped;

    public ManagementController(PluginScheduler scheduler, ManagementSetup setup, HostDiagnostics diagnostics, Func<HostState> host, Action<NotificationKind, string> notify)
    {
        _scheduler = scheduler;
        _services = setup.Services;
        _ui = setup.Ui;
        _diagnostics = diagnostics;
        _host = host;
        _notify = notify;
        _snapshot = scheduler.Snapshot;
        PreferencesProblem = Problem(setup.Preferences);
    }

    // Why the preferences are unknown (every plugin is disabled until they are), or null.
    public string? PreferencesProblem { get; private set; }

    public ManagementOperation? Mutation => _mutation;

    public ManagementOperation? Read => _read;

    // The tasks of the operations in progress (for tests and shutdown). Never fault.
    public Task MutationTask => _mutationTask;

    public Task ReadTask => _readTask;

    // Completes when every operation and every delivery of a cancellation has ended. Never faults.
    public Task Ended => Task.WhenAll(_mutationTask, _readTask);

    // What is outstanding, for shutdown: the operation that can change something first.
    public ManagementOperation? Outstanding => _mutation ?? _read;

    public ImmutableArray<OperationReport> Reports => [.. _reports];

    public ImmutableArray<DesktopDiagnostic> HostDiagnostics => _diagnostics.Snapshot();

    public HostState Host => _host();

    public PluginSchedulerSnapshot Snapshot => _snapshot;

    public bool IsUnsaved(PluginId id) => _unsaved.Contains(id);

    // Further plugins than MaxUnsaved were disabled and could not be saved: which ones is not known any more. They stay disabled
    // in this session. Never unset.
    public bool UnsavedOverflow { get; private set; }

    internal int UnsavedCount => _unsaved.Count;

    // The host's status bar, if it has one: its own controller; management only leads to it and shows its state.
    public IStatusBarEntry? StatusBar { get; init; }

    // Conditions of this session that affect more than one plugin.
    public ImmutableArray<string> SessionConditions
    {
        get
        {
            var conditions = ImmutableArray.CreateBuilder<string>();
            if (_allDisabled)
            {
                conditions.Add($"Every plugin was disabled, because TrayWisp cannot remember more than {PluginEnablement.MaxExceptions} plugins disabled one by one in a session. Enable the ones you want, or restart TrayWisp to apply the saved preferences.");
            }

            if (UnsavedOverflow)
            {
                conditions.Add($"More than {MaxUnsaved} plugins were disabled without that being saved. All of them stay disabled in this session, but TrayWisp no longer knows which ones are not saved: they may be enabled again after a restart. Choose Save preference for every plugin that has to stay disabled. Preferences that could not be read cannot be reloaded before a restart.");
            }

            if (StatusBar?.Problem is { } problem)
            {
                conditions.Add(problem);
            }

            return conditions.ToImmutable();
        }
    }

    internal ManagementViewModel? View => _view;

    internal bool HasWindow => _window is not null;

    internal PluginSourceReview? CurrentReview => _review;

    // The window ----------------------------------------------------------------------------------------------------------

    // Shows the one management window, creating it if there is none, and selects the plugin (also one that is no longer
    // tracked, which is then shown as such; never another one in its place).
    public void Open(PluginId? select)
    {
        if (_stopped)
        {
            return;
        }

        try
        {
            if (_window is null)
            {
                var view = new ManagementViewModel(this);
                view.Apply(_snapshot);
                IManagementWindow window = _ui.CreateWindow(view);
                _view = view;
                _window = window;
                _windowClosed = () => WindowEnded(window);
                window.Closed += _windowClosed;
            }

            if (select is not null)
            {
                _view!.Select(select);
            }

            _view!.Apply(_snapshot);
            _window.Present();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // A window that cannot be shown is closed, and the next request creates another one. If it cannot be closed
            // either, it stays owned and is reused.
            Report(StatusTone.Bad, DesktopDiagnosticSeverity.Error, DesktopDiagnosticCode.ManagementWindowFailed, null, $"The management window could not be shown ({exception.GetType().Name}).");
            try
            {
                CloseWindow();
            }
            catch (Exception closing) when (closing is not OutOfMemoryException)
            {
                _diagnostics.Add(DesktopDiagnosticSeverity.Error, DesktopDiagnosticCode.WindowCloseFailed, $"The management window could not be closed ({closing.GetType().Name}). Closing it is tried again later.");
            }
        }
    }

    // Applies a newer snapshot (the tray host has already dropped older ones and those delivered after shutdown began).
    public void Apply(PluginSchedulerSnapshot snapshot)
    {
        if (_stopped)
        {
            return;
        }

        _snapshot = snapshot;

        // What was reviewed, or is being read, is gone; a plugin that reappears under the identity (perhaps in this very
        // snapshot: deliveries are coalesced) is another one, and is reviewed again.
        if (_reviewed is { } reviewed && Tracking(snapshot, reviewed.Id) != reviewed.TrackingInstance)
        {
            DiscardReview();
        }

        PluginId? obsolete = null;
        if (_read is { Kind: ManagementOperationKind.ReviewSource, IsCancelled: false, Plugin: { } reading } read && Tracking(snapshot, reading) != read.TrackingInstance)
        {
            read.Cancel();
            obsolete = reading;
        }

        _view?.Apply(snapshot);
        if (obsolete is not null)
        {
            ReviewObsolete(obsolete);
        }
    }

    private static long? Tracking(PluginSchedulerSnapshot snapshot, PluginId id) => snapshot.Find(id)?.TrackingInstance;

    // Whether the scheduler still tracks the plugin as when the operation began: in the snapshot that is shown, and in the
    // scheduler's latest one, which may not have been delivered yet.
    private bool IsTrackedAs(PluginId id, long? trackingInstance) =>
        trackingInstance is not null && Tracking(_snapshot, id) == trackingInstance && Tracking(_scheduler.Snapshot, id) == trackingInstance;

    private void ReviewObsolete(PluginId id) =>
        Report(StatusTone.Attention, DesktopDiagnosticSeverity.Warning, DesktopDiagnosticCode.SourceNotReviewed, id, "The source that was being read is not shown: the plugin was removed, or removed and added again, meanwhile. Review it again if it is listed.");

    // The status bar's state changed.
    public void StatusBarChanged()
    {
        if (!_stopped)
        {
            _view?.Refresh();
        }
    }

    public void OpenStatusBar()
    {
        if (!_stopped)
        {
            StatusBar?.OpenSettings();
        }
    }

    // The user selected another identity: the previous selection's review (kept or being read) and an approval waiting for
    // its confirmation end. Nothing is inspected, approved or run by selecting.
    public void SelectionChanged()
    {
        if (_read is { Kind: ManagementOperationKind.ReviewSource } read)
        {
            read.Cancel();
        }

        DiscardReview();
    }

    public void DiscardReview()
    {
        ForgetReview();
        if (_mutation is { Kind: ManagementOperationKind.Approve, Phase: ManagementPhase.Confirming } approval)
        {
            approval.Cancel();
        }

        _view?.ShowReview(null);
    }

    private void ForgetReview()
    {
        _review = null;
        _reviewed = null;
    }

    // Closes the confirmation and the window, each independently of the other; the first failure is thrown afterwards, and what
    // could not be closed stays owned for another call.
    public void CloseWindows()
    {
        Exception? failure = null;
        try
        {
            _ui.CloseConfirmation();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            failure = exception;
        }

        CloseWindow();
        if (failure is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
        }
    }

    private void CloseWindow()
    {
        if (_window is { } window)
        {
            window.Close();
            WindowEnded(window);
        }
    }

    // By its Closed event, or after Close returned; never before the window has ended.
    private void WindowEnded(IManagementWindow window)
    {
        if (!ReferenceEquals(_window, window))
        {
            return;
        }

        window.Closed -= _windowClosed;
        _window = null;
        _windowClosed = null;
        _view = null;
        _read?.Cancel();
        ForgetReview();
        if (_mutation is { Phase: ManagementPhase.Confirming } confirming)
        {
            // The confirmation belongs to the window. A change being saved continues and reports its outcome.
            confirming.Cancel();
        }
    }

    // Scheduler requests (no file system, no waiting) ---------------------------------------------------------------------

    public void Rescan()
    {
        if (_stopped)
        {
            return;
        }

        if (_scheduler.RequestReconciliation())
        {
            Report(StatusTone.Neutral, DesktopDiagnosticSeverity.Info, DesktopDiagnosticCode.RefreshRequested, null, "A scan and an approval check of every plugin were requested.");
        }
        else
        {
            Report(StatusTone.Attention, DesktopDiagnosticSeverity.Warning, DesktopDiagnosticCode.RefreshRejected, null, "TrayWisp is not running plugins; nothing was scanned.");
        }
    }

    // The scheduler's ordinary manual refresh: it decides, checks and launches. Accepted means queued, not completed.
    public void RunNow(PluginId id)
    {
        if (_stopped)
        {
            return;
        }

        RefreshRequestStatus status = _scheduler.RequestRefresh(id);
        bool requested = status is RefreshRequestStatus.Accepted or RefreshRequestStatus.Coalesced;
        Report(
            requested ? StatusTone.Active : StatusTone.Attention,
            requested ? DesktopDiagnosticSeverity.Info : DesktopDiagnosticSeverity.Warning,
            requested ? DesktopDiagnosticCode.RefreshRequested : DesktopDiagnosticCode.RefreshRejected,
            id,
            status switch
            {
                RefreshRequestStatus.Accepted => "A run was requested. The scheduler queues it and checks the approval again before it starts; this does not mean it has run.",
                RefreshRequestStatus.Coalesced => "A run was already requested and is still pending; nothing was added.",
                RefreshRequestStatus.NotApproved => "Not run: approval required.",
                RefreshRequestStatus.Disabled => "Not run: the plugin is disabled.",
                RefreshRequestStatus.CleanupBlocked => "Not run: the process cleanup of an earlier run could not be confirmed.",
                RefreshRequestStatus.NotRunning => "Not run: TrayWisp is not running plugins.",
                RefreshRequestStatus.ExecutionHalted => "Not run: TrayWisp launches nothing more. Restart it after checking for leftover processes.",
                RefreshRequestStatus.UnknownPlugin => "Not run: the plugin is no longer tracked.",
                RefreshRequestStatus.UnsupportedLanguage => "Not run: this version does not run this language.",
                _ => $"Not run: the plugin is unavailable ({status}).",
            });
    }

    // Read-only operations ------------------------------------------------------------------------------------------------

    public void ReviewSource(PluginId id)
    {
        if (_stopped)
        {
            return;
        }

        // Bound to the plugin as it is tracked now, not only to its identity.
        if (Tracking(_snapshot, id) is not { } trackingInstance)
        {
            Reject(id, "Nothing to review: the plugin is not tracked.");
            return;
        }

        if (TryBegin(ref _read, ManagementOperationKind.ReviewSource, id, ManagementPhase.Working, trackingInstance) is { } operation)
        {
            DiscardReview();
            _readTask = RunAsync(operation, () => ReviewAsync(operation, id));
        }
    }

    public void ReadHistory()
    {
        if (TryBegin(ref _read, ManagementOperationKind.ReadHistory, null, ManagementPhase.Working) is { } operation)
        {
            _readTask = RunAsync(operation, () => ReadHistoryAsync(operation));
        }
    }

    private async Task ReviewAsync(ManagementOperation operation, PluginId id)
    {
        PluginSourceReview review = await Dispatch(() => _services.ReviewSource(id, operation.Token)).ConfigureAwait(true);
        if (_stopped || operation.IsCancelled || _view is not { } view || view.SelectedId != id || (review.Key is { } key && key.Id != id))
        {
            // Another selection (also one that has come back to this plugin since), the end of the plugin's tracking, a closed
            // window, or shutdown: discarded.
            return;
        }

        if (!IsTrackedAs(id, operation.TrackingInstance))
        {
            // The plugin was removed (and perhaps added again), and the snapshot saying so has not been delivered yet.
            ReviewObsolete(id);
            return;
        }

        // Only a complete, displayable source is kept (at most one), for an approval of exactly its fingerprint.
        _reviewed = (id, operation.TrackingInstance!.Value);
        _review = review.Status == PluginSourceReviewStatus.Reviewable ? review : null;
        view.ShowReview(ManagementPresenter.Review(id, review, _host()));
        if (review.Status != PluginSourceReviewStatus.Reviewable)
        {
            string code = review.Diagnostics.IsEmpty ? string.Empty : $" TW{(int)review.Diagnostics[0].Code}.";
            Report(StatusTone.Attention, DesktopDiagnosticSeverity.Warning, DesktopDiagnosticCode.SourceNotReviewed, id, $"The source cannot be shown for review ({review.Status}).{code}");
        }
    }

    private async Task ReadHistoryAsync(ManagementOperation operation)
    {
        RunHistoryReadResult result = await Dispatch(() => _services.ReadHistory(operation.Token)).ConfigureAwait(true);
        if (!_stopped && !operation.IsCancelled)
        {
            _view?.ShowHistory(result);
        }
    }

    // Approval and revocation ---------------------------------------------------------------------------------------------

    // Approves exactly the review that is shown for the selected plugin, after a confirmation naming its file and fingerprint.
    public void Approve(PluginId id)
    {
        if (_stopped)
        {
            return;
        }

        if (_review is not { Status: PluginSourceReviewStatus.Reviewable, Plugin: { } reviewed } review
            || reviewed.Key.Id != id
            || _view is not { Review: { CanApprove: true } shown, ReviewAcknowledged: true } view
            || view.SelectedId != id
            || shown.Fingerprint != reviewed.Fingerprint)
        {
            Reject(id, "Nothing was approved: review the plugin's source, and confirm that you have read it, first.");
            return;
        }

        if (_reviewed is not { } owner || owner.Id != id || !IsTrackedAs(id, owner.TrackingInstance))
        {
            DiscardReview();
            Reject(id, "Nothing was approved: the plugin was removed, or removed and added again, since its source was read. Review it again if it is listed.");
            return;
        }

        if (TryBegin(ref _mutation, ManagementOperationKind.Approve, id, ManagementPhase.Confirming, owner.TrackingInstance) is { } operation)
        {
            _mutationTask = RunAsync(operation, () => ApproveAsync(operation, id, review));
        }
    }

    // Removes whatever approval the identity has when the user confirms, as the CLI does. Also for an identity that is no
    // longer tracked.
    public void Revoke(PluginId id)
    {
        if (TryBegin(ref _mutation, ManagementOperationKind.Revoke, id, ManagementPhase.Confirming) is { } operation)
        {
            _mutationTask = RunAsync(operation, () => RevokeAsync(operation, id));
        }
    }

    // An explicit authoritative check. It can invalidate an approval of changed content, as every check does.
    public void CheckApproval(PluginId id)
    {
        if (TryBegin(ref _mutation, ManagementOperationKind.CheckApproval, id, ManagementPhase.Working) is { } operation)
        {
            _mutationTask = RunAsync(operation, () => CheckAsync(operation, id));
        }
    }

    private async Task ApproveAsync(ManagementOperation operation, PluginId id, PluginSourceReview review)
    {
        ConfirmationContent content = ManagementPresenter.ApprovalConfirmation(review, _snapshot.Find(id), _host());
        if (!await _ui.ConfirmAsync(content, operation.Token).ConfigureAwait(true))
        {
            NotConfirmed(operation, id, "Nothing was approved.");
            return;
        }

        if (_stopped || operation.IsCancelled || !ReferenceEquals(_review, review) || !IsTrackedAs(id, operation.TrackingInstance))
        {
            // Also when the plugin was removed (and perhaps added again) and the snapshot saying so is still on its way.
            if (ReferenceEquals(_review, review))
            {
                ForgetReview();
                _view?.ShowReview(null);
            }

            NotConfirmed(operation, id, "Nothing was approved: the review is no longer current.");
            return;
        }

        Enter(operation, ManagementPhase.Working);
        ContentFingerprint fingerprint = review.Plugin!.Fingerprint;
        PluginApprovalResult result;
        try
        {
            result = await Dispatch(() => ApproveAndNotify(id, fingerprint, operation.Token)).ConfigureAwait(true);
        }
        finally
        {
            // Whatever the outcome: another attempt needs a fresh review.
            if (ReferenceEquals(_review, review))
            {
                ForgetReview();
                _view?.ShowReview(null);
            }
        }

        string codes = Codes(result.Diagnostics);
        string invalidated = result.ApprovalInvalidated && !result.Succeeded ? " The previous approval, of other content, was removed." : string.Empty;
        switch (result.Status)
        {
            case PluginApprovalStatus.Approved:
                Report(
                    StatusTone.Good,
                    DesktopDiagnosticSeverity.Info,
                    DesktopDiagnosticCode.PluginApproved,
                    id,
                    "Approved. The scheduler now makes its own check before anything runs." + (_snapshot.Find(id) is { IsEnabled: false } ? " The plugin stays disabled." : string.Empty));
                break;
            case PluginApprovalStatus.AlreadyApproved:
                Report(StatusTone.Good, DesktopDiagnosticSeverity.Info, DesktopDiagnosticCode.PluginApproved, id, "Exactly this content was already approved; the approval was kept.");
                break;
            case PluginApprovalStatus.FingerprintMismatch:
                Report(StatusTone.Bad, DesktopDiagnosticSeverity.Warning, DesktopDiagnosticCode.PluginNotApproved, id, $"Not approved: the file has changed since you reviewed it. Review it again.{invalidated}{codes}");
                break;
            case PluginApprovalStatus.PluginUnavailable:
                Report(StatusTone.Bad, DesktopDiagnosticSeverity.Warning, DesktopDiagnosticCode.PluginNotApproved, id, $"Not approved: the file cannot be examined now.{invalidated}{codes}");
                break;
            case PluginApprovalStatus.UnsafePath:
                Report(StatusTone.Bad, DesktopDiagnosticSeverity.Warning, DesktopDiagnosticCode.PluginNotApproved, id, $"Not approved: the plugin's path is not safe.{invalidated}{codes}");
                break;
            default:
                Report(StatusTone.Bad, DesktopDiagnosticSeverity.Error, DesktopDiagnosticCode.PluginNotApproved, id, $"Not approved: the approval store could not be used. Nothing was approved.{codes}");
                break;
        }
    }

    // On the thread pool. The scheduler is told at once when the stored approval may have changed (also by a failed attempt,
    // which can invalidate an obsolete approval) and then makes its own check; it ignores this when it no longer runs.
    private PluginApprovalResult ApproveAndNotify(PluginId id, ContentFingerprint fingerprint, CancellationToken cancellationToken)
    {
        PluginApprovalResult? result = null;
        try
        {
            result = _services.Approve(id, fingerprint, cancellationToken);
            return result;
        }
        finally
        {
            Announce(id, changed: result is null or { ApprovalInvalidated: true } or { Status: PluginApprovalStatus.Approved or PluginApprovalStatus.FingerprintMismatch or PluginApprovalStatus.StoreUnavailable });
        }
    }

    // Thread-safe. A change is announced for the plugin alone; when there is none to announce, or the scheduler does not track
    // the plugin, it looks at everything once, because what it shows may be older than the trust store.
    private void Announce(PluginId id, bool changed)
    {
        if (!changed || _scheduler.NotifyTrustChanged(id) != PluginCommandStatus.Applied)
        {
            _scheduler.RequestReconciliation();
        }
    }

    private async Task RevokeAsync(ManagementOperation operation, PluginId id)
    {
        if (!await _ui.ConfirmAsync(ManagementPresenter.RevocationConfirmation(id, _host()), operation.Token).ConfigureAwait(true) || _stopped || operation.IsCancelled)
        {
            NotConfirmed(operation, id, "Nothing was revoked.");
            return;
        }

        Enter(operation, ManagementPhase.Working);
        PluginRevocationResult result = await Dispatch(() => RevokeAndNotify(id, operation.Token)).ConfigureAwait(true);
        string codes = Codes(result.Diagnostics);
        switch (result.Status)
        {
            case PluginRevocationStatus.Revoked:
                Report(StatusTone.Good, DesktopDiagnosticSeverity.Info, DesktopDiagnosticCode.PluginRevoked, id, "Revoked. Its output is withdrawn and work in progress was asked to stop. Processes already started are not guaranteed to have ended.");
                break;
            case PluginRevocationStatus.NotApproved:
                Report(StatusTone.Neutral, DesktopDiagnosticSeverity.Info, DesktopDiagnosticCode.PluginRevoked, id, "There was no approval to revoke.");
                break;
            case PluginRevocationStatus.InvalidPath:
                Report(StatusTone.Bad, DesktopDiagnosticSeverity.Warning, DesktopDiagnosticCode.PluginNotRevoked, id, $"Not revoked: the plugin identity or folder is not valid.{codes}");
                break;
            default:
                Report(StatusTone.Bad, DesktopDiagnosticSeverity.Error, DesktopDiagnosticCode.PluginNotRevoked, id, $"NOT revoked: the approval store could not be used, so the approval, if any, remains. Disable the plugin, and try again.{codes}");
                break;
        }
    }

    private PluginRevocationResult RevokeAndNotify(PluginId id, CancellationToken cancellationToken)
    {
        PluginRevocationResult? result = null;
        try
        {
            result = _services.Revoke(id, cancellationToken);
            return result;
        }
        finally
        {
            Announce(id, changed: result is null or { Succeeded: true });
        }
    }

    private async Task CheckAsync(ManagementOperation operation, PluginId id)
    {
        PluginTrustDecision decision = await Dispatch(() => CheckAndNotify(id, operation.Token)).ConfigureAwait(true);
        string detail = decision.Approval is { } approval ? $" Approved SHA-256 {approval.Fingerprint.Value}, generation {approval.Generation.Value}." : string.Empty;
        Report(
            decision.IsApproved ? StatusTone.Good : StatusTone.Attention,
            DesktopDiagnosticSeverity.Info,
            DesktopDiagnosticCode.ApprovalChecked,
            id,
            $"Approval check: {decision.Status}.{detail}{(decision.ApprovalInvalidated ? " The approval of the earlier content was removed." : string.Empty)}{Codes(decision.Diagnostics)}");
    }

    private PluginTrustDecision CheckAndNotify(PluginId id, CancellationToken cancellationToken)
    {
        PluginTrustDecision? decision = null;
        try
        {
            decision = _services.CheckTrust(id, cancellationToken);
            return decision;
        }
        finally
        {
            Announce(id, changed: decision is { IsApproved: false });
        }
    }

    // Preferences ---------------------------------------------------------------------------------------------------------

    // Disabling takes effect in memory at once and is then saved; enabling is saved first and takes effect only when that
    // succeeded.
    public void Disable(PluginId id)
    {
        if (_stopped)
        {
            return;
        }

        if (_mutation is { Kind: ManagementOperationKind.EnablePlugin, Plugin: { } enabling } enable && enabling == id)
        {
            // The newer request wins, whatever becomes of the save in progress and whether or not this one can be remembered.
            enable.IsSuperseded = true;
        }

        PluginCommandStatus status = _scheduler.SetEnabled(id, enabled: false);
        if (status == PluginCommandStatus.NotRunning)
        {
            Report(StatusTone.Attention, DesktopDiagnosticSeverity.Warning, DesktopDiagnosticCode.PreferenceNotSaved, id, "Not disabled: TrayWisp is not running plugins.");
            return;
        }

        if (status == PluginCommandStatus.AllDisabled)
        {
            _allDisabled = true;
            Report(StatusTone.Bad, DesktopDiagnosticSeverity.Warning, DesktopDiagnosticCode.EnablementLimitReached, id, $"EVERY plugin was disabled, not only this one: TrayWisp cannot remember more than {PluginEnablement.MaxExceptions} plugins disabled one by one in a session. Enable the ones you want, or restart TrayWisp to apply the saved preferences.");
        }

        if (_mutation is { Kind: ManagementOperationKind.DisablePlugin, Plugin: { } saving } && saving == id)
        {
            // Exactly this is being saved; that operation reports whether it was.
            Report(StatusTone.Neutral, DesktopDiagnosticSeverity.Info, DesktopDiagnosticCode.ManagementRejected, id, "Disabled; that is already being saved.");
            return;
        }

        if (_mutation is not null)
        {
            Unsaved(id);
            Report(
                StatusTone.Attention,
                DesktopDiagnosticSeverity.Warning,
                DesktopDiagnosticCode.PreferenceNotSaved,
                id,
                "Disabled now, but not saved, because another operation is in progress: it may be enabled again after a restart. Choose Save preference when that operation has ended." + Forgotten(id));
            _view?.Refresh();
            return;
        }

        // Remembered as not saved until it is; that there is no room for it matters only if saving fails.
        TryRemember(id);
        SaveDisable(id);
    }

    // Saves the preference of a plugin that is disabled for this session only.
    public void SaveDisable(PluginId id)
    {
        if (TryBegin(ref _mutation, ManagementOperationKind.DisablePlugin, id, ManagementPhase.Working) is { } operation)
        {
            _mutationTask = RunAsync(operation, () => SaveDisableAsync(operation, id));
        }
    }

    // Not before the preferences are known: the stored ones decide which plugins are disabled, and reading them again applies
    // them to every plugin at once. Nothing is saved, and the file is not touched.
    public void Enable(PluginId id)
    {
        if (_stopped)
        {
            return;
        }

        if (PreferencesProblem is not null)
        {
            Reject(id, "Not enabled, and nothing was saved: the plugin preferences could not be read, so TrayWisp does not know which plugins you disabled. Choose Reload preferences first.");
            return;
        }

        if (TryBegin(ref _mutation, ManagementOperationKind.EnablePlugin, id, ManagementPhase.Working) is { } operation)
        {
            _mutationTask = RunAsync(operation, () => EnableAsync(operation, id));
        }
    }

    // Reads the preferences again after they could not be read (while every plugin is disabled, and none can be enabled).
    public void ReloadPreferences()
    {
        if (_stopped)
        {
            return;
        }

        if (PreferencesProblem is null)
        {
            Reject(null, "Not reloaded: the preferences are known.");
            return;
        }

        if (TryBegin(ref _mutation, ManagementOperationKind.ReloadPreferences, null, ManagementPhase.Working) is { } operation)
        {
            _mutationTask = RunAsync(operation, () => ReloadAsync(operation));
        }
    }

    private async Task SaveDisableAsync(ManagementOperation operation, PluginId id)
    {
        bool saved = false;
        PreferenceWriteResult result;
        try
        {
            result = await Dispatch(() => _services.SavePreference(id, enabled: false, operation.Token)).ConfigureAwait(true);
            saved = result.Succeeded;
        }
        finally
        {
            if (!saved)
            {
                // Also when it was cancelled or failed unexpectedly.
                Unsaved(id);
            }
        }

        if (saved)
        {
            _unsaved.Remove(id);
            Report(StatusTone.Good, DesktopDiagnosticSeverity.Info, DesktopDiagnosticCode.PreferenceSaved, id, "Disabled, also after a restart. Its approval, if any, is kept.");
        }
        else
        {
            Report(StatusTone.Bad, DesktopDiagnosticSeverity.Warning, DesktopDiagnosticCode.PreferenceNotSaved, id, $"Disabled now, but the preference could not be saved ({result.Status}): it may be enabled again after a restart.{Forgotten(id)}{Codes(result.Diagnostics)}");
        }
    }

    private async Task EnableAsync(ManagementOperation operation, PluginId id)
    {
        // Until the preference is saved, a plugin disabled without being saved stays remembered as such.
        PreferenceWriteResult result = await Dispatch(() => _services.SavePreference(id, enabled: true, operation.Token)).ConfigureAwait(true);
        if (!result.Succeeded)
        {
            string newer = operation.IsSuperseded ? " You disabled the plugin meanwhile: it stays disabled in this session, and that was not saved; choose Save preference to save it." : string.Empty;
            Report(StatusTone.Bad, DesktopDiagnosticSeverity.Warning, DesktopDiagnosticCode.PreferenceNotSaved, id, $"Not enabled: the preference could not be saved ({result.Status}). Nothing was changed.{newer}{Codes(result.Diagnostics)}");
            return;
        }

        if (operation.IsSuperseded)
        {
            // What was committed and what is in force now differ: both are said.
            Report(
                StatusTone.Attention,
                DesktopDiagnosticSeverity.Warning,
                DesktopDiagnosticCode.PreferenceSaved,
                id,
                "The preference was saved as enabled, but the plugin was not enabled in this session, because you disabled it meanwhile. It stays disabled in this session only: that is not saved, so it is enabled after a restart unless you choose Save preference before." + Forgotten(id));
            return;
        }

        _unsaved.Remove(id);
        if (_stopped)
        {
            Report(StatusTone.Attention, DesktopDiagnosticSeverity.Info, DesktopDiagnosticCode.PreferenceSaved, id, "The preference was saved as enabled, but the plugin was not enabled in this session.");
            return;
        }

        // What the scheduler did, not what was requested.
        PluginCommandStatus status = _scheduler.SetEnabled(id, enabled: true);
        (StatusTone tone, DesktopDiagnosticSeverity severity, DesktopDiagnosticCode code, string message) = status switch
        {
            PluginCommandStatus.Applied or PluginCommandStatus.Unchanged => (StatusTone.Good, DesktopDiagnosticSeverity.Info, DesktopDiagnosticCode.PreferenceSaved, "Enabled. This approves nothing: the plugin runs only while its exact content is approved."),
            PluginCommandStatus.UnknownPlugin => (StatusTone.Good, DesktopDiagnosticSeverity.Info, DesktopDiagnosticCode.PreferenceSaved, "The preference was saved as enabled; it applies when the plugin is tracked."),
            PluginCommandStatus.EnableRefused => (StatusTone.Attention, DesktopDiagnosticSeverity.Warning, DesktopDiagnosticCode.EnablementLimitReached, $"The preference was saved as enabled, but the plugin was NOT enabled in this session: TrayWisp cannot remember more than {PluginEnablement.MaxExceptions} plugins enabled one by one while every other is disabled. It stays disabled until you restart TrayWisp, which applies the saved preferences."),
            _ => (StatusTone.Attention, DesktopDiagnosticSeverity.Warning, DesktopDiagnosticCode.PreferenceSaved, $"The preference was saved as enabled, but the plugin was not enabled in this session ({status})."),
        };
        Report(tone, severity, code, id, message);
    }

    private async Task ReloadAsync(ManagementOperation operation)
    {
        PreferenceReadResult result = await Dispatch(() => _services.ReadPreferences(operation.Token)).ConfigureAwait(true);
        if (_stopped || operation.IsCancelled)
        {
            return;
        }

        if (!result.Succeeded)
        {
            PreferencesProblem = Problem(result);
            Report(StatusTone.Bad, DesktopDiagnosticSeverity.Warning, DesktopDiagnosticCode.PreferencesUnavailable, null, $"The preferences still cannot be read ({result.Status}). Every plugin stays disabled.{Codes(result.Diagnostics)}");
            return;
        }

        if (UnsavedOverflow)
        {
            Report(StatusTone.Bad, DesktopDiagnosticSeverity.Warning, DesktopDiagnosticCode.PreferencesUnavailable, null, "The preferences can be read again, but too many plugins were disabled without being saved. Nothing was applied, and every plugin stays disabled. Choose Save preference for the plugins that have to stay disabled, then restart TrayWisp to apply the preferences.");
            return;
        }

        // Plugins disabled in this session without being saved stay disabled.
        PluginEnablement enablement = _unsaved.Aggregate(result.Enablement, static (current, id) => current.With(id, enabled: false));
        PluginCommandStatus status = _scheduler.ApplyEnablement(enablement);
        if (status == PluginCommandStatus.NotRunning)
        {
            Report(StatusTone.Attention, DesktopDiagnosticSeverity.Warning, DesktopDiagnosticCode.PreferencesUnavailable, null, "The preferences can be read again, but they were not applied: TrayWisp is not running plugins.");
            return;
        }

        PreferencesProblem = null;
        _allDisabled = !enablement.EnabledByDefault;
        if (_allDisabled)
        {
            Report(StatusTone.Bad, DesktopDiagnosticSeverity.Warning, DesktopDiagnosticCode.EnablementLimitReached, null, $"The preferences were read again ({result.Status}), but too many plugins are disabled to remember each of them: EVERY plugin stays disabled. Enable the ones you want, or restart TrayWisp to apply the saved preferences.");
            return;
        }

        Report(StatusTone.Good, DesktopDiagnosticSeverity.Info, DesktopDiagnosticCode.PreferencesReloaded, null, $"The preferences were read again ({result.Status}, {status}).");
    }

    private bool TryRemember(PluginId id)
    {
        if (_unsaved.Contains(id))
        {
            return true;
        }

        return _unsaved.Count < MaxUnsaved && _unsaved.Add(id);
    }

    // The plugin is disabled, and that is not saved.
    private void Unsaved(PluginId id)
    {
        if (!TryRemember(id))
        {
            UnsavedOverflow = true;
        }
    }

    private string Forgotten(PluginId id) =>
        _unsaved.Contains(id) ? string.Empty : $" More than {MaxUnsaved} plugins are disabled without being saved, so TrayWisp does not remember that this one is among them.";

    // Shutdown ------------------------------------------------------------------------------------------------------------

    // Accepts nothing more and cancels every operation. Never blocks and never throws. A change already being committed
    // completes and reports its outcome as a diagnostic.
    public void Stop()
    {
        if (_stopped)
        {
            return;
        }

        _stopped = true;
        _mutation?.Cancel();
        _read?.Cancel();
        ForgetReview();
        _view?.Deactivate();
    }

    // Tries again to close what could not be closed. Operations release their own cancellation sources when they end.
    public void Dispose()
    {
        _stopped = true;
        CloseWindows();
    }

    // Operations ----------------------------------------------------------------------------------------------------------

    private ManagementOperation? TryBegin(ref ManagementOperation? slot, ManagementOperationKind kind, PluginId? id, ManagementPhase phase, long? trackingInstance = null)
    {
        if (_stopped)
        {
            return null;
        }

        if (slot is not null)
        {
            Reject(id, "Not done: another operation is in progress. Try again when it has ended.");
            return null;
        }

        // Owned before anything is dispatched, so that it can be cancelled from the very beginning.
        slot = new ManagementOperation(kind, id, phase) { TrackingInstance = trackingInstance };
        _view?.OperationsChanged();
        return slot;
    }

    private async Task RunAsync(ManagementOperation operation, Func<Task> run)
    {
        try
        {
            await run().ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (operation.IsCancelled)
        {
            if (operation.Kind is not (ManagementOperationKind.ReviewSource or ManagementOperationKind.ReadHistory))
            {
                Report(StatusTone.Neutral, DesktopDiagnosticSeverity.Info, DesktopDiagnosticCode.ManagementRejected, operation.Plugin, $"{KindText(operation.Kind)} was cancelled before it was saved.{Retained(operation, committed: "The stored preference was not changed")}");
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // A programming error: reported (type only), and the window stays usable. Never reported as success.
            Report(
                StatusTone.Bad,
                DesktopDiagnosticSeverity.Error,
                DesktopDiagnosticCode.ManagementFailed,
                operation.Plugin,
                $"{KindText(operation.Kind)} failed unexpectedly ({exception.GetType().Name}). Check the plugin's state before you rely on it.{Retained(operation, committed: "Whether the preference was saved is not known")}");
        }
        finally
        {
            // Not taken by another operation before the cancellation, if any, has been delivered.
            await operation.Delivery.ConfigureAwait(true);
            if (operation.CancellationFailed)
            {
                _diagnostics.Add(DesktopDiagnosticSeverity.Error, DesktopDiagnosticCode.ManagementFailed, "Cancelling a management operation failed.");
            }

            operation.End();
            if (ReferenceEquals(_mutation, operation))
            {
                _mutation = null;
            }

            if (ReferenceEquals(_read, operation))
            {
                _read = null;
            }

            if (!_stopped)
            {
                _view?.OperationsChanged();
            }
        }
    }

    // What holds in this session and what is stored, for a preference change that did not end as it should.
    private static string Retained(ManagementOperation operation, string committed) => operation.Kind switch
    {
        ManagementOperationKind.DisablePlugin => $" {committed}. The plugin stays disabled in this session; after a restart, the stored preference applies.",
        ManagementOperationKind.EnablePlugin => $" {committed}. The plugin was not enabled in this session{(operation.IsSuperseded ? ", and you disabled it meanwhile, which is not saved either" : string.Empty)}; after a restart, the stored preference applies.",
        _ => string.Empty,
    };

    private void Enter(ManagementOperation operation, ManagementPhase phase)
    {
        operation.Phase = phase;
        _view?.OperationsChanged();
    }

    private static Task<T> Dispatch<T>(Func<T> work)
    {
        Task<T> task = Task.Run(work);

        // Also observed when the continuation can no longer run because the UI thread's dispatcher has shut down.
        task.ContinueWith(static completed => _ = completed.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return task;
    }

    private void NotConfirmed(ManagementOperation operation, PluginId id, string message) =>
        Report(StatusTone.Neutral, DesktopDiagnosticSeverity.Info, DesktopDiagnosticCode.ActionCancelledByUser, id, $"{KindText(operation.Kind)} was not confirmed. {message}");

    private void Reject(PluginId? id, string message) =>
        Report(StatusTone.Attention, DesktopDiagnosticSeverity.Warning, DesktopDiagnosticCode.ManagementRejected, id, message);

    // Every report names the identity the operation was started for.
    private void Report(StatusTone tone, DesktopDiagnosticSeverity severity, DesktopDiagnosticCode code, PluginId? id, string message)
    {
        string identity = id is null ? string.Empty : DisplayText.Identity(id.Value);
        string named = id is null ? message : $"{message} (plugin {DisplayText.TruncateMiddle(identity, TrayPresenter.MaxMenuIdentityLength)})";
        DesktopDiagnostic diagnostic = _diagnostics.Add(severity, code, named, id);
        _reports.Insert(0, new OperationReport(ManagementPresenter.Time(diagnostic.AtUtc), tone, identity, message));
        if (_reports.Count > MaxReports)
        {
            _reports.RemoveAt(_reports.Count - 1);
        }

        if (_stopped)
        {
            return;
        }

        if (_view is { } view)
        {
            view.Refresh();
        }
        else
        {
            _notify(tone is StatusTone.Bad ? NotificationKind.Error : tone is StatusTone.Attention ? NotificationKind.Warning : NotificationKind.Information, $"{diagnostic.CodeText}: {named}");
        }
    }

    public static string KindText(ManagementOperationKind kind) => kind switch
    {
        ManagementOperationKind.ReviewSource => "Reading the source",
        ManagementOperationKind.ReadHistory => "Reading the run history",
        ManagementOperationKind.Approve => "The approval",
        ManagementOperationKind.Revoke => "The revocation",
        ManagementOperationKind.CheckApproval => "The approval check",
        ManagementOperationKind.EnablePlugin => "Enabling",
        ManagementOperationKind.DisablePlugin => "Saving the disabled preference",
        ManagementOperationKind.SaveStatusBar => "Saving the status bar settings",
        ManagementOperationKind.ReloadStatusBar => "Reading the status bar settings",
        _ => "Reading the preferences",
    };

    private static string Codes(ImmutableArray<TrustDiagnostic> diagnostics) => Codes(diagnostics.Select(d => (int)d.Code));

    private static string Codes(ImmutableArray<StorageDiagnostic> diagnostics) => Codes(diagnostics.Select(d => (int)d.Code));

    private static string Codes(IEnumerable<int> codes)
    {
        string text = string.Join(", ", codes.Distinct().Select(code => $"TW{code}"));
        return text.Length == 0 ? string.Empty : $" [{text}]";
    }

    private static string? Problem(PreferenceReadResult result) => result.Succeeded
        ? null
        : $"The plugin preferences cannot be read ({result.Status}{(result.Diagnostics.IsEmpty ? string.Empty : $", TW{(int)result.Diagnostics[0].Code}")}), so TrayWisp does not know which plugins you disabled. Every plugin is disabled, none can be enabled, and nothing runs until they have been read: repair or remove the preference file yourself (see Diagnostics), then choose Reload preferences. TrayWisp never overwrites it.";
}
