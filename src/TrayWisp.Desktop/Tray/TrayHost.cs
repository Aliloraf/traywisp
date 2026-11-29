using System.Collections.Immutable;
using TrayWisp.Core.Plugins;
using TrayWisp.Core.Scheduling;
using TrayWisp.Desktop.Management;
using TrayWisp.Desktop.StatusBar;
using TrayWisp.Runtime.Scheduling;

namespace TrayWisp.Desktop.Tray;

// The tray host: one long-lived scheduler, its snapshots shown as one host icon and up to MaxPluginIcons plugin icons, the
// menus built from the latest snapshot when they are opened, host commands, output actions, and one coordinated shutdown
// (docs/desktop-tray.md). Every member is called on the UI thread; everything slow (discovery, hashing, trust checks,
// processes, waits) happens in the scheduler or on the thread pool. The host never creates a second scheduler, watcher,
// timer or trust cache, and never treats snapshot data as authorization.
internal sealed class TrayHost : IDisposable
{
    internal const string HostIconKey = "host";

    // How long shutdown waits for the action in progress (and the snapshot observer), measured from the shutdown request.
    internal static readonly TimeSpan ActionShutdownTimeout = TimeSpan.FromSeconds(5);

    // How long it waits at least, after the scheduler's own bounded shutdown: the outcome of a program that has just ended is
    // still being reported on the UI thread.
    internal static readonly TimeSpan ShutdownSettleTime = TimeSpan.FromSeconds(1);

    private readonly PluginScheduler _scheduler;
    private readonly ITrayShell _shell;
    private readonly IHostUi _ui;
    private readonly HostDiagnostics _diagnostics;
    private readonly SnapshotObserver _observer;
    private readonly ActionCoordinator _actions;
    private readonly StatusBarController? _statusBar;
    private readonly ManagementController? _management;
    private readonly TimeProvider _time;
    private readonly TimeSpan _actionTimeout;
    private readonly TimeSpan _settleTime;

    // Each icon with the presentation known to be applied to it: null when the latest update failed, because it may have been
    // applied in part.
    private readonly Dictionary<PluginId, (ITrayIcon Icon, PluginIconView? View)> _icons = [];

    // Icons whose removal failed. Still owned (and counted against the icon budget), and removed again with every snapshot;
    // their plugins get no second icon meanwhile.
    private readonly Dictionary<PluginId, ITrayIcon> _retiring = [];
    private readonly HashSet<PluginId> _iconFailures = [];
    private readonly HashSet<PluginId> _updateFailures = [];
    private HostState _state;
    private ITrayIcon? _hostIcon;
    private (IconVisual, string)? _hostView;
    private PluginSchedulerSnapshot _snapshot;
    private TrayView? _view;
    private long _applied = -1;
    private bool _started;
    private bool _stopping;
    private bool _faultReported;
    private bool _haltReported;
    private bool _rootReported;
    private bool _budgetReported;
    private bool _hostIconFailed;
    private Task<HostShutdownResult>? _shutdown;

    public TrayHost(PluginScheduler scheduler, ITrayShell shell, IUiDispatcher dispatcher, IHostUi ui, IUrlLauncher urls, HostState state, HostDiagnostics diagnostics, TimeProvider? time = null, TimeSpan? actionTimeout = null, TimeSpan? settleTime = null, ManagementSetup? management = null, StatusBarSetup? statusBar = null)
    {
        _time = time ?? TimeProvider.System;
        _actionTimeout = actionTimeout ?? ActionShutdownTimeout;
        _settleTime = settleTime ?? ShutdownSettleTime;
        _scheduler = scheduler;
        _shell = shell;
        _ui = ui;
        _state = state;
        _diagnostics = diagnostics;
        _snapshot = scheduler.Snapshot;
        _observer = new SnapshotObserver(scheduler, dispatcher, Apply, OnObserverFailed);
        _actions = new ActionCoordinator(scheduler, ui, urls, diagnostics, Notify, () => _state);
        _statusBar = statusBar is null ? null : new StatusBarController(statusBar, _snapshot, dispatcher, diagnostics, () => _state, Notify, OnCommand, HostMenu, _time);
        _management = management is null ? null : new ManagementController(scheduler, management, diagnostics, () => _state, Notify) { StatusBar = _statusBar };
        if (_statusBar is not null)
        {
            _statusBar.Changed += OnStatusBarChanged;
            _state = _state with { StatusBar = _statusBar.State };
        }

        _shell.NotificationAreaRestarted += OnNotificationAreaRestarted;
    }

    // Raised (on the UI thread) when the user chooses Exit. The application then calls ShutdownAsync.
    public event Action? ExitRequested;

    public HostState State => _state;

    public HostDiagnostics Diagnostics => _diagnostics;

    public PluginSchedulerSnapshot Snapshot => _snapshot;

    // The plugin icons that exist now (for tests).
    internal IReadOnlyCollection<PluginId> RepresentedPlugins => _icons.Keys;

    internal ActionCoordinator Actions => _actions;

    internal ManagementController? Management => _management;

    internal StatusBarController? StatusBar => _statusBar;

    internal SnapshotObserver Observer => _observer;

    // Shows the host icon, starts following snapshots and starts the scheduler. Completes when the scheduler's initial
    // reconciliation has been applied (or shutdown began first). A failure to create the host icon propagates: the caller
    // shuts down and reports a startup failure.
    public async Task StartAsync()
    {
        if (_started || _stopping)
        {
            return;
        }

        _started = true;
        _hostIcon = _shell.CreateIcon(HostIconKey, HostMenu, OnCommand);
        ApplyHostView();
        _observer.Start();
        _statusBar?.Start();
        try
        {
            await _scheduler.StartAsync().ConfigureAwait(true);
        }
        catch (InvalidOperationException) when (_stopping)
        {
            // Shutdown began before the scheduler started; it can never be started now.
        }
    }

    // Applies the latest snapshot. Older or equal revisions, and anything after shutdown began, are ignored, so a delivery
    // queued before a newer one (or before shutdown) can never restore removed icons or output.
    internal void Apply(PluginSchedulerSnapshot snapshot)
    {
        if (_stopping || snapshot.Revision <= _applied)
        {
            return;
        }

        _applied = snapshot.Revision;
        _snapshot = snapshot;
        TrayView view = TrayPresenter.Present(snapshot, _state);
        _view = view;

        foreach (PluginId id in _retiring.Keys.ToList())
        {
            if (TryDispose(id, _retiring[id]))
            {
                _retiring.Remove(id);
            }
        }

        HashSet<PluginId> wanted = [.. view.Plugins.Select(plugin => plugin.Id)];
        foreach (PluginId removed in _icons.Keys.Where(id => !wanted.Contains(id)).ToList())
        {
            ITrayIcon icon = _icons[removed].Icon;
            _icons.Remove(removed);
            Retire(removed, icon);
        }

        _iconFailures.IntersectWith(wanted);
        _updateFailures.IntersectWith(wanted);
        foreach (PluginIconView plugin in view.Plugins)
        {
            if (_icons.TryGetValue(plugin.Id, out (ITrayIcon Icon, PluginIconView? View) existing))
            {
                if (existing.View != plugin)
                {
                    // Only a successful update counts as applied; a failed one is tried again with the next snapshot.
                    _icons[plugin.Id] = (existing.Icon, Update(existing.Icon, plugin) ? plugin : null);
                }

                continue;
            }

            if (_retiring.ContainsKey(plugin.Id) || _icons.Count + _retiring.Count >= TrayPresenter.MaxPluginIcons)
            {
                // Never a second native icon for a plugin, and never more native icons than the budget.
                continue;
            }

            if (Create(plugin) is { } icon)
            {
                _icons.Add(plugin.Id, (icon, plugin));
            }
        }

        UpdateHostIcon();
        ReportConditions(snapshot, view);
        _management?.Apply(snapshot);
        _statusBar?.Apply(snapshot);
    }

    public void OnCommand(MenuCommand command)
    {
        if (_stopping)
        {
            return;
        }

        switch (command)
        {
            case OutputActionCommand action:
                _actions.Activate(action.Binding);
                break;
            case HostMenuCommand host:
                OnHostCommand(host);
                break;
        }
    }

    // Releases what the host owns once ShutdownAsync has ended its work; before that it does nothing (the observer and the
    // action in progress still use their cancellation sources). Retries windows and icons whose removal failed.
    public void Dispose()
    {
        _observer.Dispose();
        _actions.Dispose();
        if (_shutdown is { IsCompleted: true })
        {
            Attempt("a window", _ui.CloseAll, failures: null);
            Attempt("the management window", () => _management?.Dispose(), failures: null);
            Attempt("the status bar", () => _statusBar?.Dispose(), failures: null);
            DisposeIcons(failures: null);
        }
    }

    // One coordinated shutdown, shared by every caller. Never blocks the UI thread: every wait is awaited, and every wait is
    // bounded. It reports problems in its result and does not throw.
    public Task<HostShutdownResult> ShutdownAsync()
    {
        if (_shutdown is null)
        {
            // Assigned first: nothing that runs during the shutdown's synchronous part can start a second one.
            var completion = new TaskCompletionSource<HostShutdownResult>();
            _shutdown = completion.Task;
            _ = RunShutdownAsync(completion);
        }

        return _shutdown;
    }

    // For session end or a fatal error, when there is no time to await anything: stops accepting work and signals the
    // scheduler to cancel every run and action at once (its job objects are closed when the process exits).
    public void BeginEmergencyStop() => _ = ShutdownAsync();

    private async Task RunShutdownAsync(TaskCompletionSource<HostShutdownResult> completion)
    {
        HostShutdownResult result;
        try
        {
            result = await ShutdownCoreAsync().ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _diagnostics.Add(DesktopDiagnosticSeverity.Error, DesktopDiagnosticCode.ShutdownFailed, $"Shutdown failed unexpectedly ({exception.GetType().Name}). Processes started by plugins may still be running.");
            result = new HostShutdownResult(stop: null, actionEnded: _actions.Ended.IsCompleted, _actions.Phase, observerEnded: false, ["shutdown"], managementEnded: _management?.Ended.IsCompleted ?? true, statusBarEnded: _statusBar?.Ended.IsCompleted ?? true);
        }

        completion.SetResult(result);
    }

    private async Task<HostShutdownResult> ShutdownCoreAsync()
    {
        long started = _time.GetTimestamp();
        var failures = new List<string>();

        // 1. Accept nothing new: menus, clicks, snapshots and notifications are ignored from now on.
        _stopping = true;
        _state = _state with { IsStopping = true, IsRunning = false };

        // 2. Cancel, before anything native that could fail: the action in progress (a pending confirmation starts nothing, no
        // URL handoff can begin any more), then the scheduler, whose synchronous part withdraws all output and signals the
        // cancellation of every run and action, so even an emergency stop (session end) requests it at once; then the
        // observer (a delivery already queued applies nothing).
        Attempt("the cancellation of the action in progress", _actions.Stop, failures);
        Attempt("the cancellation of management", () => _management?.Stop(), failures);
        Attempt("the status bar", () => _statusBar?.Stop(), failures);
        Task<SchedulerStopResult> stopping;
        try
        {
            stopping = _scheduler.StopAsync();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            stopping = Task.FromException<SchedulerStopResult>(exception);
        }

        Task observer = _observer.StopAsync();

        // 3. Close menus and windows, each on its own: a failure stops none of the others and nothing of the above.
        foreach ((ITrayIcon icon, _) in _icons.Values)
        {
            Attempt("a menu", icon.Deactivate, failures);
        }

        foreach (ITrayIcon icon in _retiring.Values)
        {
            Attempt("a menu", icon.Deactivate, failures);
        }

        if (_hostIcon is not null)
        {
            Attempt("a menu", _hostIcon.Deactivate, failures);
            Attempt("the TrayWisp icon", ApplyHostView, failures);
        }

        Attempt("a window", _ui.CloseAll, failures);
        Attempt("the management window", () => _management?.CloseWindows(), failures);
        Attempt("the display notifications", () => _statusBar?.StopNotifications(), failures);
        Attempt("a status bar window", () => _statusBar?.CloseWindows(), failures);
        Attempt("a status bar menu", () => _statusBar?.ReleaseMenu(), failures);
        Attempt("the status bar settings window", () => _statusBar?.CloseSettings(), failures);

        // 4. Wait for the scheduler's bounded shutdown: every run and action cancelled and awaited.
        SchedulerStopResult? stop = null;
        try
        {
            stop = await stopping.ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Not expected: StopAsync reports outstanding work instead of throwing. Reported as an incomplete shutdown.
            _diagnostics.Add(DesktopDiagnosticSeverity.Error, DesktopDiagnosticCode.ShutdownFailed, $"Stopping the scheduler failed ({exception.GetType().Name}). Processes started by plugins may still be running.");
        }

        // 5. Wait, within the host's own deadline, for what the scheduler does not own: a URL's authorization or handoff, a
        // confirmation, the reporting of an outcome, the delivery of the cancellation, the observer, management work (a
        // review, an approval or a preference being saved), and status bar settings being saved. A handoff that has
        // begun cannot be cancelled and may never return.
        TimeSpan remaining = _actionTimeout - _time.GetElapsedTime(started);
        Task ended = _actions.Ended;
        Task management = _management?.Ended ?? Task.CompletedTask;
        Task statusBar = _statusBar?.Ended ?? Task.CompletedTask;
        await EndsWithinAsync(Task.WhenAll(ended, observer, management, statusBar), remaining > _settleTime ? remaining : _settleTime).ConfigureAwait(true);
        bool actionEnded = ended.IsCompleted;
        HostActionPhase phase = actionEnded ? HostActionPhase.None : _actions.Phase;
        if (actionEnded)
        {
            Attempt("the action in progress", _actions.Dispose, failures);
        }
        else
        {
            // Still in use: released if and when the work ends. Nothing it does later can notify, show or request anything.
            _actions.DisposeWhenEnded();
        }

        if (_actions.CancellationFailed)
        {
            failures.Add("the cancellation of the action in progress");
        }

        if (observer.IsFaulted)
        {
            failures.Add("the snapshot observer");
        }

        // 6. Nothing can publish any more: release every icon and menu. What fails stays owned, for Dispose and the shell.
        if (_statusBar is not null)
        {
            _statusBar.Changed -= OnStatusBarChanged;
        }

        DisposeIcons(failures);
        Attempt("the notification area", () => _shell.NotificationAreaRestarted -= OnNotificationAreaRestarted, failures);

        var result = new HostShutdownResult(stop, actionEnded, phase, observer.IsCompleted, [.. failures], management.IsCompleted, management.IsCompleted ? null : _management?.Outstanding?.Kind, statusBar.IsCompleted);
        Report(result);
        return result;
    }

    private void Report(HostShutdownResult result)
    {
        if (!result.Failures.IsEmpty)
        {
            // Names only, bounded: one entry per kind of step.
            _diagnostics.Add(
                DesktopDiagnosticSeverity.Error,
                DesktopDiagnosticCode.ShutdownStepFailed,
                $"{result.Failures.Length} shutdown step(s) failed ({string.Join(", ", result.Failures.Distinct().Take(8))}). Every other step was still carried out.");
        }

        if (result.OutstandingAction is HostActionPhase.HandingOffUrl)
        {
            _diagnostics.Add(
                DesktopDiagnosticSeverity.Error,
                DesktopDiagnosticCode.UrlHandoffOutstanding,
                "A link had already been passed to Windows and the call has not returned. TrayWisp neither cancelled it nor ended any browser, and does not know whether the link was opened.");
        }

        if (!result.ManagementEnded)
        {
            _diagnostics.Add(
                DesktopDiagnosticSeverity.Error,
                DesktopDiagnosticCode.ManagementOutstanding,
                $"A management operation ({result.OutstandingManagement?.ToString() ?? "unknown"}) had not ended when the shutdown deadline elapsed. Whether its change was saved is not known.");
        }

        if (!result.StatusBarEnded)
        {
            _diagnostics.Add(
                DesktopDiagnosticSeverity.Error,
                DesktopDiagnosticCode.StatusBarOutstanding,
                "Saving or reading the status bar settings had not ended when the shutdown deadline elapsed. Whether a change was saved is not known.");
        }

        if (!result.IsComplete)
        {
            _diagnostics.Add(
                DesktopDiagnosticSeverity.Error,
                DesktopDiagnosticCode.ShutdownIncomplete,
                $"Shutdown did not finish cleanly: {result.Stop?.OutstandingRuns.Length ?? 0} run(s) or action(s) still outstanding, {result.Stop?.UnresolvedCleanupIncidents ?? 0} unconfirmed cleanup(s), "
                + $"host action: {(result.ActionEnded ? "none" : result.OutstandingAction)}, snapshot observer: {(result.ObserverEnded ? "ended" : "outstanding")}, management: {(result.ManagementEnded ? "ended" : "outstanding")}, status bar: {(result.StatusBarEnded ? "ended" : "outstanding")}."
                + (result.MayLeaveProcesses ? " Processes started by plugins may still be running." : string.Empty));
        }
    }

    // Waits until the task has ended, however it ended, for at most the bound.
    private async Task EndsWithinAsync(Task task, TimeSpan bound)
    {
        if (task.IsCompleted || bound <= TimeSpan.Zero)
        {
            return;
        }

        try
        {
            await task.WaitAsync(bound, _time).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The bound elapsed, or the task's own failure, which the caller reads from the task.
        }
    }

    // One independent shutdown step. A failure (type only) is recorded and stops nothing else.
    private static void Attempt(string what, Action step, List<string>? failures)
    {
        try
        {
            step();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            failures?.Add(what);
        }
    }

    private void DisposeIcons(List<string>? failures)
    {
        foreach (PluginId id in _icons.Keys.ToList())
        {
            Attempt(
                "an icon",
                () =>
                {
                    _icons[id].Icon.Dispose();
                    _icons.Remove(id);
                },
                failures);
        }

        foreach (PluginId id in _retiring.Keys.ToList())
        {
            Attempt(
                "an icon",
                () =>
                {
                    _retiring[id].Dispose();
                    _retiring.Remove(id);
                },
                failures);
        }

        if (_hostIcon is { } hostIcon)
        {
            Attempt(
                "the TrayWisp icon",
                () =>
                {
                    hostIcon.Dispose();
                    _hostIcon = null;
                },
                failures);
        }
    }

    private void OnHostCommand(HostMenuCommand command)
    {
        switch (command.Kind)
        {
            case HostCommandKind.Exit:
                ExitRequested?.Invoke();
                break;
            case HostCommandKind.Reconcile:
                if (!_scheduler.RequestReconciliation())
                {
                    Notify(NotificationKind.Warning, "TrayWisp is not running plugins; nothing to reconcile.");
                }

                break;
            case HostCommandKind.RefreshPlugin when command.Plugin is { } id:
                RefreshRequestStatus status = _scheduler.RequestRefresh(id);
                if (status is not (RefreshRequestStatus.Accepted or RefreshRequestStatus.Coalesced))
                {
                    _diagnostics.Add(DesktopDiagnosticSeverity.Warning, DesktopDiagnosticCode.RefreshRejected, $"Refresh of {Identity(id)} was not requested ({status}).", id);
                    Notify(NotificationKind.Warning, $"The refresh was not requested ({status}).");
                }

                break;
            case HostCommandKind.ShowPluginInfo when command.Plugin is { } id:
                _ui.ShowInformation(InformationKind.Plugin, TrayPresenter.PluginInformation(id, _snapshot, _state));
                break;
            case HostCommandKind.ShowManagement:
                _management?.Open(command.Plugin);
                break;
            case HostCommandKind.ShowStatusBarSettings:
                _statusBar?.OpenSettings();
                break;
            case HostCommandKind.ToggleStatusBar:
                _statusBar?.Toggle();
                break;
            case HostCommandKind.ShowApprovalHelp:
                _ui.ShowInformation(InformationKind.ApprovalHelp, TrayPresenter.ApprovalHelp(command.Plugin, _state));
                break;
            case HostCommandKind.ShowStatus:
                _ui.ShowInformation(InformationKind.Status, TrayPresenter.HostStatusInformation(_snapshot, _state, _diagnostics.Snapshot()));
                break;
        }
    }

    private MenuModel HostMenu() => TrayPresenter.HostMenu(_snapshot, _state, _view ?? TrayPresenter.Present(_snapshot, _state));

    // Presentation only: what the menus and windows say about the status bar.
    private void OnStatusBarChanged()
    {
        if (!_stopping)
        {
            _state = _state with { StatusBar = _statusBar!.State };
            _management?.StatusBarChanged();
        }
    }

    private ITrayIcon? Create(PluginIconView plugin)
    {
        PluginId id = plugin.Id;
        ITrayIcon? icon = null;
        try
        {
            icon = _shell.CreateIcon("plugin:" + id.Value, () => TrayPresenter.PluginMenu(id, _snapshot.Find(id)), OnCommand);
            icon.Update(plugin.Visual, plugin.ToolTip);
            _iconFailures.Remove(id);
            return icon;
        }
        catch (Exception exception) when (IsNativeFailure(exception))
        {
            if (icon is not null)
            {
                Retire(id, icon);
            }

            if (_iconFailures.Add(id))
            {
                // Retried with the next snapshot; reported once until it succeeds.
                _diagnostics.Add(DesktopDiagnosticSeverity.Error, DesktopDiagnosticCode.IconCreationFailed, $"The icon of {Identity(id)} could not be created ({exception.GetType().Name}). Its status is in the TrayWisp menu.", id);
            }

            return null;
        }
    }

    // Removes an icon. One whose native removal fails stays owned and inert, and is removed again with later snapshots.
    private void Retire(PluginId id, ITrayIcon icon)
    {
        if (!TryDispose(id, icon))
        {
            _retiring[id] = icon;
        }
    }

    private bool TryDispose(PluginId id, ITrayIcon icon)
    {
        try
        {
            icon.Dispose();
            return true;
        }
        catch (Exception exception) when (IsNativeFailure(exception))
        {
            if (!_retiring.ContainsKey(id))
            {
                // Reported once until it succeeds.
                _diagnostics.Add(DesktopDiagnosticSeverity.Warning, DesktopDiagnosticCode.IconRemovalFailed, $"The icon of {Identity(id)} could not be removed ({exception.GetType().Name}).", id);
                Attempt("a menu", icon.Deactivate, failures: null);
            }

            return false;
        }
    }

    // True only when the whole update succeeded. A failure is reported once until an update succeeds again.
    private bool Update(ITrayIcon icon, PluginIconView plugin)
    {
        try
        {
            icon.Update(plugin.Visual, plugin.ToolTip);
            _updateFailures.Remove(plugin.Id);
            return true;
        }
        catch (Exception exception) when (IsNativeFailure(exception))
        {
            if (_updateFailures.Add(plugin.Id))
            {
                _diagnostics.Add(DesktopDiagnosticSeverity.Warning, DesktopDiagnosticCode.IconUpdateFailed, $"The icon of {Identity(plugin.Id)} could not be updated ({exception.GetType().Name}). It may show an older state; it is tried again with the next change.", plugin.Id);
            }

            return false;
        }
    }

    // While running: a failed update of the host icon is reported once until one succeeds, and tried again with the next
    // snapshot. At startup the failure propagates instead (StartAsync): without its icon the host cannot be used.
    private void UpdateHostIcon()
    {
        try
        {
            ApplyHostView();
            _hostIconFailed = false;
        }
        catch (Exception exception) when (IsNativeFailure(exception))
        {
            if (!_hostIconFailed)
            {
                _hostIconFailed = true;
                _diagnostics.Add(DesktopDiagnosticSeverity.Warning, DesktopDiagnosticCode.IconUpdateFailed, $"The TrayWisp icon could not be updated ({exception.GetType().Name}). It may show an older state; it is tried again with the next change.");
            }
        }
    }

    private void ApplyHostView()
    {
        if (_hostIcon is null)
        {
            return;
        }

        TrayView view = _view ?? TrayPresenter.Present(_snapshot, _state);
        (IconVisual, string) wanted = _stopping ? (IconVisual.Host, "TrayWisp\nExiting") : (view.HostVisual, view.HostToolTip);
        if (_hostView != wanted)
        {
            // Unknown while it is being applied, so a partly applied update is never taken for the previous state.
            _hostView = null;
            _hostIcon.Update(wanted.Item1, wanted.Item2);
            _hostView = wanted;
        }
    }

    // Fail-closed conditions are reported once each; the scheduler itself already launches and publishes nothing more.
    private void ReportConditions(PluginSchedulerSnapshot snapshot, TrayView view)
    {
        if (snapshot.Lifecycle == SchedulerLifecycle.Faulted && !_faultReported)
        {
            _faultReported = true;
            _state = _state with { IsRunning = false };
            _diagnostics.Add(DesktopDiagnosticSeverity.Error, DesktopDiagnosticCode.SchedulerFaulted, "The scheduler stopped after an internal error. TrayWisp runs no plugin and carries out no action any more; exit and restart it.");
            Notify(NotificationKind.Error, "TrayWisp stopped running plugins after an internal error. Exit and restart TrayWisp.");
        }
        else if (snapshot.ExecutionHalted && !_haltReported && snapshot.Lifecycle != SchedulerLifecycle.Faulted)
        {
            _haltReported = true;
            _diagnostics.Add(DesktopDiagnosticSeverity.Error, DesktopDiagnosticCode.ExecutionHalted, "The scheduler launches nothing more: too many process cleanups could not be confirmed.");
            Notify(NotificationKind.Error, "TrayWisp stopped running plugins: process cleanups could not be confirmed. Check for leftover processes.");
        }

        bool rootDown = snapshot.Discovery.CompletedScans > 0 && !snapshot.Discovery.RootAvailable;
        if (rootDown && !_rootReported)
        {
            _diagnostics.Add(DesktopDiagnosticSeverity.Warning, DesktopDiagnosticCode.PluginRootUnavailable, "The plugin folder is missing or cannot be used. TrayWisp keeps retrying; plugins are suspended meanwhile.");
        }

        _rootReported = rootDown;
        if (!view.Overflow.IsEmpty && !_budgetReported)
        {
            _budgetReported = true;
            _diagnostics.Add(DesktopDiagnosticSeverity.Info, DesktopDiagnosticCode.IconBudgetExceeded, $"{view.Overflow.Length} plugin(s) have no icon (limit {TrayPresenter.MaxPluginIcons}); they keep running and are listed in the TrayWisp menu.");
        }
        else if (view.Overflow.IsEmpty)
        {
            _budgetReported = false;
        }
    }

    private void OnNotificationAreaRestarted()
    {
        if (_stopping)
        {
            return;
        }

        // The framework re-adds every live icon itself; nothing is run, refreshed or recreated here. Whether it succeeded
        // cannot be observed: NotifyIcon does not report it.
        _diagnostics.Add(DesktopDiagnosticSeverity.Info, DesktopDiagnosticCode.NotificationAreaRestarted, "Windows announced a new notification area (for example after Explorer restarted). Windows Forms re-adds the icons itself; TrayWisp cannot confirm that it succeeded.");
        _statusBar?.OnShellRestarted();
    }

    // On a background thread.
    private void OnObserverFailed(Exception exception) =>
        _diagnostics.Add(DesktopDiagnosticSeverity.Error, DesktopDiagnosticCode.SnapshotObserverFailed, $"TrayWisp no longer follows its scheduler ({exception.GetType().Name}): icons and menus show an old state, and their entries are checked when used. Exit and restart TrayWisp.");

    private void Notify(NotificationKind kind, string text)
    {
        if (_stopping)
        {
            return;
        }

        try
        {
            _shell.ShowNotification("TrayWisp", text, kind);
        }
        catch (Exception exception) when (IsNativeFailure(exception))
        {
            // A notification is best effort; the diagnostic was recorded by the caller.
        }
    }

    private static string Identity(PluginId id) => DisplayText.TruncateMiddle(DisplayText.Identity(id.Value), TrayPresenter.MaxMenuIdentityLength);

    // Failures the notification area or the graphics subsystem report (handles exhausted, shell unavailable).
    internal static bool IsNativeFailure(Exception exception) =>
        exception is System.Runtime.InteropServices.ExternalException or InvalidOperationException;
}

// The outcome of TrayHost.ShutdownAsync.
internal sealed class HostShutdownResult(SchedulerStopResult? stop, bool actionEnded, HostActionPhase outstandingAction, bool observerEnded, ImmutableArray<string> failures, bool managementEnded = true, ManagementOperationKind? outstandingManagement = null, bool statusBarEnded = true)
{
    // The scheduler's own result; null when stopping it failed.
    public SchedulerStopResult? Stop { get; } = stop;

    // The action in progress, if any, had ended when the host's deadline elapsed.
    public bool ActionEnded { get; } = actionEnded;

    // What the action in progress was doing when the deadline elapsed; None when it had ended.
    public HostActionPhase OutstandingAction { get; } = outstandingAction;

    public bool ObserverEnded { get; } = observerEnded;

    // Every management operation had ended when the host's deadline elapsed.
    public bool ManagementEnded { get; } = managementEnded;

    // The management operation in progress when the deadline elapsed, if any.
    public ManagementOperationKind? OutstandingManagement { get; } = outstandingManagement;

    // Every status bar settings operation had ended when the host's deadline elapsed.
    public bool StatusBarEnded { get; } = statusBarEnded;

    // Shutdown steps that failed (fixed names); every other step was still carried out.
    public ImmutableArray<string> Failures { get; } = failures;

    // Nothing the scheduler started may be left: it reported every run, action, reconciliation and teardown ended, and no
    // cleanup is unconfirmed.
    public bool MayLeaveProcesses => Stop is not { IsComplete: true, UnresolvedCleanupIncidents: 0 };

    // Everything ended and every step succeeded.
    public bool IsComplete => !MayLeaveProcesses && ActionEnded && ObserverEnded && ManagementEnded && StatusBarEnded && Failures.IsEmpty;

    public ImmutableArray<PluginId> OutstandingRuns => Stop?.OutstandingRuns ?? [];
}
