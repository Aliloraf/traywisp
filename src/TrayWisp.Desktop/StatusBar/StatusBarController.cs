using System.Collections.Immutable;
using TrayWisp.Core.Plugins;
using TrayWisp.Core.StatusBar;
using TrayWisp.Desktop.Management;
using TrayWisp.Desktop.Tray;
using TrayWisp.Runtime.Scheduling;
using TrayWisp.Runtime.StatusBar;

namespace TrayWisp.Desktop.StatusBar;

// The status bar (docs/status-bar.md): its settings, one floating window per selected monitor, the one open bar menu, and the one
// settings window. It is a presentation of the snapshots the tray host already receives: it runs, refreshes and authorizes
// nothing, keeps no output of its own, and hands every command to the tray host, whose one action coordinator carries it out.
//
// Every member runs on the UI thread. The store runs on the thread pool, one operation at a time. Windows follow the settings
// and the monitors (Reconcile): a window is owned until it has ended, one that cannot be closed keeps its place and is closed
// by the next reconciliation, and no other one is created for its monitor meanwhile. A window is visible only at the frame it
// was given; one that does not take it stays owned and hidden. A menu is owned until its closing is confirmed, and no other one
// is opened before that. After Stop, nothing is created, placed, shown, saved or opened; a save that had begun reports its
// outcome as a diagnostic.
internal sealed class StatusBarController : IStatusBarEntry, IDisposable
{
    // How long display notifications are collected before monitors are enumerated again.
    internal static readonly TimeSpan CoalescingDelay = TimeSpan.FromMilliseconds(250);

    // How often the foreground window's geometry is looked at while a bar that stays on top exists.
    internal static readonly TimeSpan ForegroundInterval = TimeSpan.FromSeconds(1);

    // Placements of one window at one frame before it stays hidden (until its frame, the displays or the settings change).
    internal const int MaxPlacements = 3;

    // When the closing of a menu that failed is tried again without another reason, and how often.
    internal static readonly TimeSpan MenuRetryDelay = TimeSpan.FromSeconds(1);

    internal const int MaxMenuRetries = 5;

    private readonly IStatusBarStore _store;
    private readonly IBarPlatform _platform;
    private readonly IUiDispatcher _dispatcher;
    private readonly HostDiagnostics _diagnostics;
    private readonly Func<HostState> _host;
    private readonly Action<NotificationKind, string> _notify;
    private readonly Action<MenuCommand> _command;
    private readonly Func<MenuModel> _hostMenu;
    private readonly TimeProvider _time;

    // Windows in use, and windows whose closure failed, by monitor key. Never both for one key; at most MaxBars in total.
    private readonly Dictionary<string, Bar> _bars = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Bar> _retiring = new(StringComparer.Ordinal);

    // Monitors whose window failed since the displays or the settings last changed: not created again before they do.
    private readonly HashSet<string> _failed = new(StringComparer.Ordinal);

    // Conditions already reported, until they end.
    private readonly HashSet<string> _reported = new(StringComparer.Ordinal);
    private PluginSchedulerSnapshot _snapshot;
    private StatusBarConfiguration? _configuration;
    private StatusBarRevision? _revision;
    private StatusBarSelectionResult _selection = new([], StatusBarSelectionProblem.None, 0);
    private BarStyle? _style;
    private ImmutableHashSet<string> _fonts = [];
    private BarMenuSession? _menu;
    private ManagementOperation? _operation;
    private Task _operationTask = Task.CompletedTask;
    private IStatusBarSettingsWindow? _settings;
    private Action? _settingsClosed;
    private StatusBarSettingsViewModel? _view;
    private ITimer? _updateTimer;
    private ITimer? _foregroundTimer;
    private ITimer? _menuTimer;
    private int _foregroundQueued;
    private bool _displaysChanged;
    private bool _geometryChanged;
    private bool _appearanceChanged;
    private bool _notifying;
    private bool _reconciling;
    private bool _started;
    private volatile bool _stopped;

    public StatusBarController(StatusBarSetup setup, PluginSchedulerSnapshot snapshot, IUiDispatcher dispatcher, HostDiagnostics diagnostics, Func<HostState> host, Action<NotificationKind, string> notify, Action<MenuCommand> command, Func<MenuModel> hostMenu, TimeProvider time)
    {
        _store = setup.Store;
        _platform = setup.Platform;
        _snapshot = snapshot;
        _dispatcher = dispatcher;
        _diagnostics = diagnostics;
        _host = host;
        _notify = notify;
        _command = command;
        _hostMenu = hostMenu;
        _time = time;
        Use(setup.Initial);
        _platform.DisplaysChanged += OnDisplaysChanged;
        _platform.AppearanceChanged += OnAppearanceChanged;
    }

    // Raised when Status, Problem or State may have changed.
    public event Action? Changed;

    // The settings in force, or null while they are unknown.
    public StatusBarConfiguration? Configuration => _configuration;

    public StatusBarRevision? Revision => _revision;

    public string? Problem { get; private set; }

    public bool IsBusy => _operation is not null;

    public ManagementOperation? Operation => _operation;

    // Completes when the store operation in progress, if any, has ended. Never faults.
    public Task Ended => _operationTask;

    public PluginSchedulerSnapshot Snapshot => _snapshot;

    public HostState Host => _host();

    public StatusBarMonitorInventory Monitors { get; private set; } = StatusBarMonitorInventory.Empty;

    // What is in force, not only what is saved.
    public string Status
    {
        get
        {
            if (_configuration is not { } configuration)
            {
                return "unavailable: its settings cannot be read";
            }

            if (!configuration.IsEnabled)
            {
                return _retiring.Count > 0 ? "off, but a window could not be closed" : "off";
            }

            int shown = _bars.Values.Count(bar => bar.IsShown);
            int hidden = _bars.Values.Count(bar => bar is { IsShown: false, IsPlaced: true, IsHiddenByFullscreen: true });
            int unplaced = _bars.Values.Count(bar => bar is { IsShown: false, IsPlaced: false });
            string text = shown + hidden == 0 ? "on, but not shown" : $"shown on {shown} monitor(s)" + (hidden > 0 ? $", hidden on {hidden} while an application is fullscreen there" : string.Empty);
            text += _selection.Problem switch
            {
                StatusBarSelectionProblem.Unavailable => ": the selected monitor is not connected",
                StatusBarSelectionProblem.Ambiguous => ": several monitors have the selected identity",
                StatusBarSelectionProblem.NoMonitor => ": no monitor is available",
                StatusBarSelectionProblem.Limited => $"; {_selection.Omitted} more monitor(s) are beyond the limit of {StatusBarMonitorPolicy.MaxBars} bars",
                _ => string.Empty,
            };
            text += unplaced > 0 ? $"; {unplaced} window(s) kept hidden because their position could not be established" : string.Empty;
            int failed = _selection.Targets.Count(target => !_bars.ContainsKey(target.Key));
            return failed > 0 ? text + $"; {failed} window(s) not shown" : text;
        }
    }

    // Whether what is saved is also what is there: every selected monitor has its bar, at its place (or hidden there by a
    // fullscreen application).
    private bool IsEffective => _configuration is { IsEnabled: true }
        ? _selection.Problem is StatusBarSelectionProblem.None && _selection.Targets.All(target => _bars.GetValueOrDefault(target.Key) is { IsPlaced: true } bar && (bar.IsShown || bar.IsHiddenByFullscreen))
        : _bars.Count == 0 && _retiring.Count == 0;

    public StatusBarState State => new(Status, _configuration?.IsEnabled ?? false, _configuration is not null && !IsBusy && !_stopped);

    // For tests.
    internal IReadOnlyCollection<string> ShownKeys => _bars.Keys;

    internal IReadOnlyCollection<string> RetiringKeys => _retiring.Keys;

    internal StatusBarSettingsViewModel? View => _view;

    internal bool HasSettingsWindow => _settings is not null;

    // A menu is open, or may still be because closing it failed.
    internal bool IsMenuOpen => _menu is { HasEnded: false };

    internal bool IsMenuUnresolved => _menu is { IsUnresolved: true };

    internal bool IsObservingForeground => _foregroundTimer is not null;

    // Lifecycle -----------------------------------------------------------------------------------------------------------

    // Shows the bar, if it is enabled. With a disabled bar, nothing native is created and nothing is observed.
    public void Start()
    {
        if (_started || _stopped)
        {
            return;
        }

        _started = true;
        if (Problem is { } problem)
        {
            _diagnostics.Add(DesktopDiagnosticSeverity.Error, DesktopDiagnosticCode.StatusBarSettingsUnavailable, problem);
        }

        Reconcile();
    }

    // Applies a newer snapshot (the tray host has already dropped older ones and those delivered after shutdown began).
    public void Apply(PluginSchedulerSnapshot snapshot)
    {
        if (_stopped)
        {
            return;
        }

        _snapshot = snapshot;
        CloseObsoleteMenu();
        Present();
        _view?.Apply(snapshot);
    }

    // Explorer announced a new taskbar: work areas may have changed. Windows are kept.
    public void OnShellRestarted() => OnDisplaysChanged();

    // Accepts nothing more and cancels the store operation. Never blocks and never throws.
    public void Stop()
    {
        if (_stopped)
        {
            return;
        }

        _stopped = true;
        _operation?.Cancel();
        StopTimers();
        _view?.Deactivate();
        CloseMenu();
        foreach (Bar bar in Windows)
        {
            // Nothing of a plugin stays visible or clickable, also when the window cannot be closed.
            try
            {
                bar.Window.Deactivate();
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // Closing it is reported by CloseWindows.
            }
        }
    }

    public void StopNotifications()
    {
        _platform.DisplaysChanged -= OnDisplaysChanged;
        _platform.AppearanceChanged -= OnAppearanceChanged;
        _platform.StopNotifications();
        _notifying = false;
    }

    // Closes every bar window, each independently of the others; the first failure is thrown after all were attempted, and
    // what could not be closed stays owned for another call.
    public void CloseWindows()
    {
        Exception? failure = null;
        foreach (string key in _bars.Keys.ToList())
        {
            Bar bar = _bars[key];
            _bars.Remove(key);
            _retiring[key] = bar;
        }

        foreach (Bar bar in _retiring.Values.ToList())
        {
            try
            {
                Close(bar);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                failure ??= exception;
            }
        }

        if (failure is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
        }
    }

    // Confirms that no menu is left; throws while one may still exist (inert, and owned for another call).
    public void ReleaseMenu()
    {
        if (!CloseMenu())
        {
            throw new InvalidOperationException("A status bar menu could not be closed.");
        }
    }

    public void CloseSettings()
    {
        if (_settings is { } window)
        {
            window.Close();
            SettingsEnded(window);
        }
    }

    // Tries again to close and release what could not be, after Stop.
    public void Dispose()
    {
        Stop();
        Exception? failure = null;
        foreach (Action step in new Action[] { StopNotifications, CloseWindows, ReleaseMenu, CloseSettings })
        {
            try
            {
                step();
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                failure ??= exception;
            }
        }

        if (failure is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
        }
    }

    // Windows -------------------------------------------------------------------------------------------------------------

    private IEnumerable<Bar> Windows => _bars.Values.Concat(_retiring.Values);

    // Makes the windows match the settings and the monitors. Windows that stay are kept, moved only when their frame changed.
    // changed: the displays or the settings (may) have changed, so whatever failed is attempted again, up to its bound. A
    // window's own change of DPI or frame alone is no such reason.
    internal void Reconcile(bool changed = true)
    {
        if (_stopped || !_started || _reconciling)
        {
            return;
        }

        _reconciling = true;
        try
        {
            StatusBarConfiguration? configuration = _configuration is { IsEnabled: true } enabled ? enabled : null;
            if (configuration is not null)
            {
                StartNotifications();
            }

            ImmutableArray<StatusBarMonitor> before = Monitors.Monitors;
            ReadMonitors(configuration is not null || _view is not null);
            if (changed || !before.SequenceEqual(Monitors.Monitors))
            {
                _failed.Clear();
                foreach (Bar bar in _bars.Values)
                {
                    bar.Placements = 0;
                }
            }

            if (IsMenuUnresolved)
            {
                CloseMenu();
            }

            _selection = configuration is null ? new StatusBarSelectionResult([], StatusBarSelectionProblem.None, 0) : StatusBarMonitorPolicy.Select(Monitors, configuration.Monitors);
            ReportSelection();

            var wanted = _selection.Targets.ToDictionary(target => target.Key, StringComparer.Ordinal);
            foreach (string key in _bars.Keys.Where(key => !wanted.ContainsKey(key)).ToList())
            {
                Retire(key);
            }

            foreach (Bar bar in _retiring.Values.ToList())
            {
                TryClose(bar);
            }

            if (configuration is not null)
            {
                ReadStyle(configuration);
                BarView view = Content(configuration);
                bool? conclusive = ReadForeground(out StatusBarForeground foreground);
                foreach (StatusBarTarget target in _selection.Targets)
                {
                    Bring(target, configuration, view, conclusive, foreground);
                }
            }

            if (_bars.Count == 0 && configuration is null)
            {
                StopNotificationsIfIdle();
            }

            ObserveForeground(configuration is { AlwaysOnTop: true } && _bars.Count > 0);
        }
        finally
        {
            _reconciling = false;
        }

        _view?.MonitorsChanged();
        Changed?.Invoke();
    }

    // One monitor's window: created if there is none, placed if its frame changed, and shown if it is there, unless an application
    // is fullscreen on the monitor. A window that fails on the way is closed (or stays owned until it can be).
    private void Bring(StatusBarTarget target, StatusBarConfiguration configuration, BarView view, bool? conclusive, StatusBarForeground foreground)
    {
        if (_retiring.ContainsKey(target.Key))
        {
            // Never a second window while the first one still exists.
            return;
        }

        string condition = "window:" + target.Key;
        StatusBarMonitor monitor = target.Monitor;
        StatusBarRect? placed = StatusBarGeometry.Place(monitor.WorkArea, monitor.Dpi, configuration.Edge, configuration.Appearance.Height, configuration.Appearance.Margin);
        Report("fit:" + target.Key, placed is null, DesktopDiagnosticSeverity.Warning, DesktopDiagnosticCode.StatusBarPlacementFailed, "A monitor's work area is too small for the status bar and its own control, so it is not shown there. The TrayWisp icon's menu is not affected.");
        if (placed is not { } frame)
        {
            Retire(target.Key);
            return;
        }

        Bar? bar = _bars.GetValueOrDefault(target.Key);
        try
        {
            if (bar is null)
            {
                if (_bars.Count + _retiring.Count >= StatusBarMonitorPolicy.MaxBars || _failed.Contains(target.Key))
                {
                    return;
                }

                bar = new Bar(target, _platform.CreateWindow());
                Bar created = bar;
                bar.OnClosed = () => WindowEnded(created);
                bar.OnGeometryChanged = () => OnGeometryChanged(created);
                bar.OnInput = input => OnInput(created, input);
                bar.Window.Closed += bar.OnClosed;
                bar.Window.GeometryChanged += bar.OnGeometryChanged;
                bar.Window.Input += bar.OnInput;
                _bars.Add(target.Key, bar);
            }

            bar.Target = target;
            if (bar.Frame != frame)
            {
                bar.Frame = frame;
                bar.Placements = 0;
            }

            Place(bar);
            bar.Window.Apply(view, _style!, configuration.AlwaysOnTop);
            if (!configuration.AlwaysOnTop)
            {
                SetHiddenByFullscreen(bar, hidden: false);
            }
            else if (conclusive == true)
            {
                SetHiddenByFullscreen(bar, StatusBarFullscreenPolicy.Covers(foreground, target.Monitor.Bounds));
            }

            ShowOrHide(bar);
            _reported.Remove(condition);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ReportOnce(condition, DesktopDiagnosticSeverity.Error, DesktopDiagnosticCode.StatusBarWindowFailed, $"The status bar of a monitor could not be shown ({exception.GetType().Name}). It is tried again when the displays or the settings change.");
            _failed.Add(target.Key);
            if (bar is not null)
            {
                Retire(target.Key);
            }
        }
    }

    // Moves the window to its frame unless it is there, and says whether it is: only then may it be visible.
    private bool Place(Bar bar)
    {
        StatusBarRect frame = bar.Frame!.Value;

        // A change of DPI while the window moves can make Windows resize it: placed again, but never endlessly. Unknown bounds are
        // not the frame either.
        while (bar.Window.Bounds != frame && bar.Placements < MaxPlacements)
        {
            bar.Placements++;
            bar.Window.Place(frame);
        }

        bar.IsPlaced = bar.Window.Bounds == frame;
        Report("place:" + bar.Key, !bar.IsPlaced, DesktopDiagnosticSeverity.Warning, DesktopDiagnosticCode.StatusBarPlacementFailed, "A status bar window did not take the position it was given and is kept hidden. It is tried again when the displays or the settings change.");
        return bar.IsPlaced;
    }

    // A window that worked gets its placements back when it returns: showing it may move it again.
    private static void SetHiddenByFullscreen(Bar bar, bool hidden)
    {
        if (bar.IsHiddenByFullscreen && !hidden && bar.IsPlaced)
        {
            bar.Placements = 0;
        }

        bar.IsHiddenByFullscreen = hidden;
    }

    // Visible only at its frame, which is checked before it is shown and, because showing a window can change its DPI and with it
    // its frame, again afterwards.
    private void ShowOrHide(Bar bar)
    {
        bool show = bar.IsPlaced && !bar.IsHiddenByFullscreen;
        if (show && !bar.IsShown && Place(bar))
        {
            bar.Window.Show();
            bar.IsShown = true;
            show = Place(bar);
        }

        if (!show && bar.IsShown)
        {
            if (_menu?.Bar == bar)
            {
                CloseMenu();
            }

            bar.Window.Hide();
            bar.IsShown = false;
        }
    }

    private void Retire(string key)
    {
        if (_bars.Remove(key, out Bar? bar))
        {
            _retiring[key] = bar;
            TryClose(bar);
        }
    }

    private void TryClose(Bar bar)
    {
        string condition = "close:" + bar.Key;
        try
        {
            Close(bar);
            _reported.Remove(condition);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ReportOnce(condition, DesktopDiagnosticSeverity.Error, DesktopDiagnosticCode.StatusBarCloseFailed, $"A status bar window could not be closed ({exception.GetType().Name}). It stays inert and owned; closing it is tried again later.");
        }
    }

    // Inert first, then closed. Forgotten only when it has ended. A menu of it that cannot be closed stays owned on its own.
    private void Close(Bar bar)
    {
        if (_menu?.Bar == bar)
        {
            CloseMenu();
        }

        try
        {
            bar.Window.Deactivate();
        }
        finally
        {
            bar.Window.Close();
        }

        WindowEnded(bar);
    }

    // By its Closed event, or after Close returned; never before the window has ended. A window that something else closed is not
    // replaced until the next reconciliation.
    private void WindowEnded(Bar bar)
    {
        bar.Window.Closed -= bar.OnClosed;
        bar.Window.GeometryChanged -= bar.OnGeometryChanged;
        bar.Window.Input -= bar.OnInput;
        bar.IsShown = false;
        if (_menu?.Bar == bar)
        {
            CloseMenu();
        }

        if (_bars.GetValueOrDefault(bar.Key) == bar)
        {
            _bars.Remove(bar.Key);
        }

        if (_retiring.GetValueOrDefault(bar.Key) == bar)
        {
            _retiring.Remove(bar.Key);
        }

        if (!_stopped && !_reconciling)
        {
            if (_bars.Count == 0)
            {
                ObserveForeground(false);
            }

            Changed?.Invoke();
        }
    }

    // Content -------------------------------------------------------------------------------------------------------------

    private BarView Content(StatusBarConfiguration configuration)
    {
        BarView view = BarPresenter.Present(_snapshot, _host(), configuration, _style!, IsFontInstalled);
        Report("titles", view.OmittedTitles > 0, DesktopDiagnosticSeverity.Info, DesktopDiagnosticCode.StatusBarTitlesOmitted, $"Some plugin titles are not shown in the status bar (limits: {BarPresenter.MaxTitlesPerWidget} per widget, {BarPresenter.MaxTitles} per bar). The plugins' menus are not affected.");
        Report("formats", view.IgnoredFormats > 0, DesktopDiagnosticSeverity.Info, DesktopDiagnosticCode.StatusBarFormatIgnored, "Some formatting of plugin titles is not applied in the status bar (fonts that are not installed, or colours that are not readable on it).");
        return view;
    }

    // Updates the windows in place. A window that cannot be updated could show withdrawn output: it is closed.
    private void Present()
    {
        if (_configuration is not { IsEnabled: true } configuration || _style is null || _bars.Count == 0)
        {
            return;
        }

        BarView view = Content(configuration);
        foreach (Bar bar in _bars.Values.ToList())
        {
            try
            {
                bar.Window.Apply(view, _style, configuration.AlwaysOnTop);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                ReportOnce("window:" + bar.Key, DesktopDiagnosticSeverity.Error, DesktopDiagnosticCode.StatusBarWindowFailed, $"A status bar window could not be updated ({exception.GetType().Name}) and was closed. It is created again when the displays or the settings change.");
                _failed.Add(bar.Key);
                Retire(bar.Key);
                Changed?.Invoke();
            }
        }
    }

    private void ReadStyle(StatusBarConfiguration configuration)
    {
        _fonts = [.. _platform.GetFonts().Select(name => name.ToUpperInvariant())];
        _style = BarStyle.Resolve(configuration, _platform.GetTheme(), IsFontInstalled);
    }

    public bool IsFontInstalled(string name) => _fonts.Contains(name.ToUpperInvariant());

    // For the settings window's preview.
    public BarStyle StyleOf(StatusBarConfiguration configuration) => BarStyle.Resolve(configuration, _platform.GetTheme(), name => _platform.GetFonts().Contains(name, StringComparer.OrdinalIgnoreCase));

    public ImmutableArray<string> Fonts => _platform.GetFonts();

    // Displays ------------------------------------------------------------------------------------------------------------

    // At most one enumeration of the monitors per CoalescingDelay, however many notifications arrive.
    private void OnDisplaysChanged()
    {
        _displaysChanged = true;
        ScheduleUpdate();
    }

    // A window that is known to be elsewhere takes no input until it is back at its frame.
    private void OnGeometryChanged(Bar bar)
    {
        if (!_reconciling && _bars.GetValueOrDefault(bar.Key) == bar)
        {
            if (bar.Window.Bounds != bar.Frame)
            {
                bar.IsPlaced = false;
            }

            _geometryChanged = true;
            ScheduleUpdate();
        }
    }

    private void OnAppearanceChanged()
    {
        _appearanceChanged = true;
        ScheduleUpdate();
    }

    private void ScheduleUpdate()
    {
        if (_stopped || !_started || _updateTimer is not null)
        {
            return;
        }

        _updateTimer = _time.CreateTimer(static state => ((StatusBarController)state!).PostUpdate(), this, CoalescingDelay, Timeout.InfiniteTimeSpan);
    }

    // On a timer thread.
    private void PostUpdate() => _dispatcher.Post(Update);

    private void Update()
    {
        _updateTimer?.Dispose();
        _updateTimer = null;
        if (_stopped)
        {
            return;
        }

        bool displays = _displaysChanged;
        bool geometry = _geometryChanged;
        bool appearance = _appearanceChanged;
        _displaysChanged = false;
        _geometryChanged = false;
        _appearanceChanged = false;
        if (displays || geometry)
        {
            // Also reads the appearance.
            Reconcile(displays);
        }
        else if (appearance && _configuration is { IsEnabled: true } configuration && _bars.Count > 0)
        {
            ReadStyle(configuration);
            Present();
        }

        if (appearance)
        {
            _view?.AppearanceChanged();
        }
    }

    private void ReadMonitors(bool needed)
    {
        if (!needed)
        {
            return;
        }

        try
        {
            Monitors = _platform.GetMonitors();
            _reported.Remove("monitors");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The previous inventory is kept: windows stay where they are.
            ReportOnce("monitors", DesktopDiagnosticSeverity.Warning, DesktopDiagnosticCode.StatusBarDisplayFailed, $"The monitors could not be enumerated ({exception.GetType().Name}). The status bar stays as it is.");
        }
    }

    private void ReportSelection()
    {
        Report("selected", _selection.Problem is StatusBarSelectionProblem.Unavailable or StatusBarSelectionProblem.Ambiguous or StatusBarSelectionProblem.NoMonitor, DesktopDiagnosticSeverity.Warning, DesktopDiagnosticCode.StatusBarMonitorUnavailable, _selection.Problem switch
        {
            StatusBarSelectionProblem.Ambiguous => "The status bar is not shown: several monitors report the selected identity, and TrayWisp does not guess.",
            StatusBarSelectionProblem.NoMonitor => "The status bar is not shown: no usable monitor was found.",
            _ => "The status bar is not shown: the selected monitor is not connected. Its setting is kept, and no other monitor is used in its place.",
        });
        Report("limit", _selection.Problem == StatusBarSelectionProblem.Limited, DesktopDiagnosticSeverity.Warning, DesktopDiagnosticCode.StatusBarMonitorLimit, $"The status bar is shown on the first {StatusBarMonitorPolicy.MaxBars} monitors only.");
        Report("inventory", Monitors.Omitted > 0, DesktopDiagnosticSeverity.Warning, DesktopDiagnosticCode.StatusBarMonitorLimit, $"More than {StatusBarMonitorPolicy.MaxMonitors} monitors were found; the others cannot be selected.");
        Report("dpi", _selection.Targets.Length > 0 && !_platform.IsPerMonitorAware, DesktopDiagnosticSeverity.Warning, DesktopDiagnosticCode.StatusBarDpiUnaware, "This process is not aware of the DPI of each monitor, so Windows may scale the status bar and shift its position.");
    }

    private void StartNotifications()
    {
        if (_notifying)
        {
            return;
        }

        try
        {
            _platform.StartNotifications();
            _notifying = true;
            _reported.Remove("notifications");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ReportOnce("notifications", DesktopDiagnosticSeverity.Warning, DesktopDiagnosticCode.StatusBarDisplayFailed, $"Display changes cannot be followed ({exception.GetType().Name}). Save the status bar settings again after changing your displays.");
        }
    }

    private void StopNotificationsIfIdle()
    {
        if (!_notifying)
        {
            return;
        }

        try
        {
            _platform.StopNotifications();
            _notifying = false;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ReportOnce("notifications", DesktopDiagnosticSeverity.Warning, DesktopDiagnosticCode.StatusBarDisplayFailed, $"Display notifications could not be stopped ({exception.GetType().Name}). Stopping them is tried again later.");
        }
    }

    // Fullscreen ----------------------------------------------------------------------------------------------------------

    private void ObserveForeground(bool observe)
    {
        if (observe && _foregroundTimer is null && !_stopped)
        {
            _foregroundTimer = _time.CreateTimer(static state => ((StatusBarController)state!).PostForeground(), this, ForegroundInterval, ForegroundInterval);
        }
        else if (!observe)
        {
            _foregroundTimer?.Dispose();
            _foregroundTimer = null;
        }
    }

    // On a timer thread: at most one check is queued.
    private void PostForeground()
    {
        if (Interlocked.Exchange(ref _foregroundQueued, 1) == 0)
        {
            _dispatcher.Post(CheckForeground);
        }
    }

    internal void CheckForeground()
    {
        Interlocked.Exchange(ref _foregroundQueued, 0);
        if (_stopped || _reconciling || _foregroundTimer is null || ReadForeground(out StatusBarForeground foreground) != true)
        {
            return;
        }

        bool changed = false;
        foreach (Bar bar in _bars.Values.ToList())
        {
            bool hidden = StatusBarFullscreenPolicy.Covers(foreground, bar.Target.Monitor.Bounds);
            if (hidden == bar.IsHiddenByFullscreen)
            {
                continue;
            }

            changed = true;
            SetHiddenByFullscreen(bar, hidden);
            try
            {
                ShowOrHide(bar);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                ReportOnce("window:" + bar.Key, DesktopDiagnosticSeverity.Error, DesktopDiagnosticCode.StatusBarWindowFailed, $"A status bar window could not be shown or hidden ({exception.GetType().Name}) and was closed. It is created again when the displays or the settings change.");
                _failed.Add(bar.Key);
                Retire(bar.Key);
            }
        }

        if (changed)
        {
            Changed?.Invoke();
        }
    }

    // True when the observation decides something; otherwise every bar stays as it is.
    private bool? ReadForeground(out StatusBarForeground foreground)
    {
        foreground = default;
        try
        {
            StatusBarForeground? observed = _platform.GetForeground();
            _reported.Remove("foreground");
            if (!StatusBarFullscreenPolicy.IsConclusive(observed))
            {
                return null;
            }

            foreground = observed!.Value;
            return true;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ReportOnce("foreground", DesktopDiagnosticSeverity.Warning, DesktopDiagnosticCode.StatusBarForegroundFailed, $"The foreground window cannot be observed ({exception.GetType().Name}): the status bar may cover fullscreen applications.");
            return null;
        }
    }

    private void StopTimers()
    {
        _updateTimer?.Dispose();
        _updateTimer = null;
        _foregroundTimer?.Dispose();
        _foregroundTimer = null;
        _menuTimer?.Dispose();
        _menuTimer = null;
    }

    // Input and menus -----------------------------------------------------------------------------------------------------

    // Whether what the user does on the window, or on a menu of it, counts: it is in use, and visible at its frame.
    private bool IsActive(Bar bar) => !_stopped && bar is { IsShown: true, IsPlaced: true } && _bars.GetValueOrDefault(bar.Key) == bar;

    private void OnInput(Bar bar, BarInput input)
    {
        if (!IsActive(bar))
        {
            return;
        }

        switch (input)
        {
            case BarHostInput:
                Open(bar, BarAnchor.Host, null, _hostMenu());
                break;
            case BarOverflowInput overflow:
                Open(bar, BarAnchor.Overflow, null, BarPresenter.OverflowMenu(overflow.Collapsed, _snapshot));
                break;
            case BarWidgetInput { WantsMenu: false, Segment: { IsEnabled: true, Binding: { } binding } segment } widget when binding.PluginId == widget.Id:
                // Exactly the pressed segment's action. Whether it is still current is checked by the coordinator and the scheduler.
                CloseMenu();
                _command(new OutputActionCommand(segment.Binding!));
                break;
            case BarWidgetInput widget:
                Open(bar, BarAnchor.Widget(widget.Id), widget.Id, TrayPresenter.PluginMenu(widget.Id, _snapshot.Find(widget.Id)));
                break;
        }
    }

    // At most one bar menu exists, over all windows: none is opened before the previous one is known to have ended.
    private void Open(Bar bar, BarAnchor anchor, PluginId? plugin, MenuModel model)
    {
        if (!CloseMenu())
        {
            return;
        }

        ScheduledPlugin? shown = plugin is null ? null : _snapshot.Find(plugin);
        var menu = new BarMenuSession(bar, anchor, plugin, shown?.TrackingInstance, shown?.LifecycleRevision, shown?.Output?.Approval);
        _menu = menu;
        try
        {
            bar.Window.OpenMenu(anchor, model, command => OnMenuCommand(menu, command), () => MenuEnded(menu));
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _diagnostics.Add(DesktopDiagnosticSeverity.Warning, DesktopDiagnosticCode.StatusBarMenuFailed, $"A status bar menu could not be opened ({exception.GetType().Name}). The same entries are in the TrayWisp icon's menu and the plugins' icon menus.");

            // What was created of it is closed, or stays owned until it can be.
            CloseMenu();
        }
    }

    // A command of one menu, delivered before or after that menu ended: WPF does both. It counts once, and only while the menu was
    // not closed by TrayWisp or followed by another one, and its window is still active. Nothing here looks at the entries of
    // another menu or at newer output: a plugin's action is the binding it was created with, checked when it is used.
    private void OnMenuCommand(BarMenuSession menu, MenuCommand command)
    {
        if (!menu.IsValid || _menu != menu || !IsActive(menu.Bar))
        {
            return;
        }

        menu.IsValid = false;
        if (command is BarWidgetMenuCommand widget)
        {
            Open(menu.Bar, menu.Anchor, widget.Plugin, TrayPresenter.PluginMenu(widget.Plugin, _snapshot.Find(widget.Plugin)));
            return;
        }

        _command(command);
    }

    // Closes the menu, if there is one: inert from here on, whatever its native closing does, also for a click that is already
    // under way. Returns whether no menu exists any more; one that could not be closed stays owned.
    private bool CloseMenu()
    {
        if (_menu is not { } menu)
        {
            return true;
        }

        menu.IsValid = false;
        if (!menu.HasEnded)
        {
            try
            {
                menu.Bar.Window.CloseMenu();
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                menu.IsUnresolved = true;
                ReportOnce("menu", DesktopDiagnosticSeverity.Error, DesktopDiagnosticCode.StatusBarMenuCloseFailed, $"A status bar menu could not be closed ({exception.GetType().Name}). It is inert, and no other status bar menu opens until closing it has succeeded, which is tried again. The TrayWisp icon's menu and the plugins' icon menus are not affected.");
                ScheduleMenuRetry(menu);
                return false;
            }
        }

        MenuEnded(menu);
        return true;
    }

    // Told by the window, or after its CloseMenu returned. A menu the user dismissed stays the current one (without being open)
    // until the next: its click may still be under way.
    private void MenuEnded(BarMenuSession menu)
    {
        menu.HasEnded = true;
        if (menu.IsUnresolved)
        {
            menu.IsUnresolved = false;
            _reported.Remove("menu");
            _menuTimer?.Dispose();
            _menuTimer = null;
        }

        if (_menu == menu && !menu.IsValid)
        {
            _menu = null;
        }
    }

    // Closing it is also tried by every reconciliation, by the next menu that is asked for, and at shutdown.
    private void ScheduleMenuRetry(BarMenuSession menu)
    {
        if (_stopped || _menuTimer is not null || menu.Retries >= MaxMenuRetries)
        {
            return;
        }

        menu.Retries++;
        _menuTimer = _time.CreateTimer(static state => ((StatusBarController)state!).PostMenuRetry(), this, MenuRetryDelay, Timeout.InfiniteTimeSpan);
    }

    // On a timer thread.
    private void PostMenuRetry() => _dispatcher.Post(RetryMenu);

    private void RetryMenu()
    {
        if (_stopped || _menuTimer is null)
        {
            return;
        }

        _menuTimer.Dispose();
        _menuTimer = null;
        if (IsMenuUnresolved)
        {
            CloseMenu();
        }
    }

    // A menu whose output was withdrawn, or published under another approval or lifecycle, is closed, or, if the user has closed it
    // already, loses the click that may be under way. Output replaced by a newer run keeps the menu open (a plugin may run every
    // second); its old entries are then refused as stale.
    private void CloseObsoleteMenu()
    {
        if (_menu is not { IsValid: true, Plugin: { } id } menu)
        {
            return;
        }

        ScheduledPlugin? plugin = _snapshot.Find(id);
        if (plugin?.TrackingInstance != menu.TrackingInstance || plugin?.LifecycleRevision != menu.LifecycleRevision || (menu.Approval is not null && plugin?.Output?.Approval != menu.Approval))
        {
            CloseMenu();
        }
    }

    // Settings ------------------------------------------------------------------------------------------------------------

    // Shows the one settings window, creating it if there is none.
    public void OpenSettings()
    {
        if (_stopped)
        {
            return;
        }

        try
        {
            if (_settings is null)
            {
                ReadMonitors(needed: true);
                var view = new StatusBarSettingsViewModel(this);
                IStatusBarSettingsWindow window = _platform.CreateSettingsWindow(view);
                _view = view;
                _settings = window;
                _settingsClosed = () => SettingsEnded(window);
                window.Closed += _settingsClosed;
            }

            _settings.Present();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // As for the management window: closed, and created again by the next request; or owned until it can be closed.
            string message = $"The status bar settings window could not be shown ({exception.GetType().Name}).";
            _diagnostics.Add(DesktopDiagnosticSeverity.Error, DesktopDiagnosticCode.StatusBarSettingsWindowFailed, message);
            _notify(NotificationKind.Error, message);
            try
            {
                CloseSettings();
            }
            catch (Exception closing) when (closing is not OutOfMemoryException)
            {
                _diagnostics.Add(DesktopDiagnosticSeverity.Error, DesktopDiagnosticCode.WindowCloseFailed, $"The status bar settings window could not be closed ({closing.GetType().Name}). Closing it is tried again later.");
            }
        }
    }

    // Shows or hides the bar: a saved setting like any other. Showing it without widgets also opens the settings.
    public void Toggle()
    {
        if (_stopped)
        {
            return;
        }

        if (_configuration is not { } configuration || _revision is not { } revision)
        {
            Reject("Not changed: the status bar settings cannot be read. Open the status bar settings.");
            return;
        }

        bool enable = !configuration.IsEnabled;
        if (Save(configuration with { IsEnabled = enable }, revision) && enable && configuration.Layout.Count == 0)
        {
            OpenSettings();
        }
    }

    // Saves the complete settings an edit started from this revision produced, and applies them only once they are saved. False
    // when nothing was started.
    public bool Save(StatusBarConfiguration configuration, StatusBarRevision expected)
    {
        ImmutableArray<StatusBarProblem> problems = configuration.Validate();
        if (!problems.IsEmpty)
        {
            Reject("Not saved: " + problems[0].Message);
            return false;
        }

        if (Begin(ManagementOperationKind.SaveStatusBar) is not { } operation)
        {
            return false;
        }

        _operationTask = RunAsync(operation, () => SaveAsync(operation, configuration, expected));
        return true;
    }

    // Reads the stored settings again (after an external change or correction) and applies them.
    public void Reload()
    {
        if (Begin(ManagementOperationKind.ReloadStatusBar) is { } operation)
        {
            _operationTask = RunAsync(operation, () => ReloadAsync(operation));
        }
    }

    private async Task SaveAsync(ManagementOperation operation, StatusBarConfiguration configuration, StatusBarRevision expected)
    {
        StatusBarWriteResult result = await Dispatch(() => _store.Save(configuration, expected, operation.Token)).ConfigureAwait(true);
        string code = result.Diagnostics.IsEmpty ? string.Empty : $" [TW{(int)result.Diagnostics[0].Code}]";
        if (_stopped)
        {
            // What was committed is said; nothing is applied any more.
            _diagnostics.Add(
                DesktopDiagnosticSeverity.Info,
                result.Succeeded ? DesktopDiagnosticCode.StatusBarSaved : DesktopDiagnosticCode.StatusBarNotSaved,
                result.Succeeded ? "The status bar settings were saved while TrayWisp was exiting; they apply at the next start." : $"The status bar settings were not saved ({result.Status}).{code}");
            return;
        }

        switch (result.Status)
        {
            case StatusBarWriteStatus.Saved or StatusBarWriteStatus.Unchanged:
                _configuration = configuration;
                _revision = result.Revision;
                Problem = null;
                CloseMenu();
                Reconcile();

                // Saved and shown are two things: both are said as they are.
                bool effective = IsEffective;
                _view?.Saved();
                Report(effective ? StatusTone.Good : StatusTone.Attention, effective ? DesktopDiagnosticSeverity.Info : DesktopDiagnosticSeverity.Warning, DesktopDiagnosticCode.StatusBarSaved, $"The status bar settings were saved. Status bar: {Status}.", silent: effective);
                break;
            case StatusBarWriteStatus.Conflict:
                Report(StatusTone.Bad, DesktopDiagnosticSeverity.Warning, DesktopDiagnosticCode.StatusBarConflict, $"Not saved: the stored status bar settings were changed elsewhere since they were read. Nothing was overwritten. Choose Reload to see them (your edits are then discarded).{code}");
                break;
            case StatusBarWriteStatus.Rejected:
                Report(StatusTone.Bad, DesktopDiagnosticSeverity.Warning, DesktopDiagnosticCode.StatusBarNotSaved, $"Not saved: the settings are not acceptable or do not fit into the file.{code}");
                break;
            default:
                Report(StatusTone.Bad, DesktopDiagnosticSeverity.Error, DesktopDiagnosticCode.StatusBarNotSaved, $"Not saved: the status bar settings file cannot be used. It was not changed, and the status bar stays as it is.{code}");
                break;
        }
    }

    private async Task ReloadAsync(ManagementOperation operation)
    {
        StatusBarReadResult result = await Dispatch(() => _store.Read(operation.Token)).ConfigureAwait(true);
        if (_stopped || operation.IsCancelled)
        {
            return;
        }

        Use(result);
        CloseMenu();
        Reconcile();
        _view?.Reloaded();
        if (Problem is { } problem)
        {
            Report(StatusTone.Bad, DesktopDiagnosticSeverity.Error, DesktopDiagnosticCode.StatusBarSettingsUnavailable, problem);
        }
        else
        {
            Report(IsEffective ? StatusTone.Good : StatusTone.Attention, IsEffective ? DesktopDiagnosticSeverity.Info : DesktopDiagnosticSeverity.Warning, DesktopDiagnosticCode.StatusBarReloaded, $"The status bar settings were read again ({result.Status}). Status bar: {Status}.");
        }
    }

    // Unknown settings show no bar; nothing is repaired or overwritten.
    private void Use(StatusBarReadResult result)
    {
        _configuration = result.Configuration;
        _revision = result.Revision;
        Problem = result.Succeeded
            ? null
            : $"The status bar settings cannot be read ({result.Status}{(result.Diagnostics.IsEmpty ? string.Empty : $", TW{(int)result.Diagnostics[0].Code}")}), so no status bar is shown. Repair or remove the file yourself, then choose Reload in the status bar settings. TrayWisp never overwrites it. Plugins and the tray are not affected.";
    }

    private ManagementOperation? Begin(ManagementOperationKind kind)
    {
        if (_stopped)
        {
            return null;
        }

        if (_operation is not null)
        {
            Reject("Not done: the status bar settings are already being saved or read. Try again when that has ended.");
            return null;
        }

        _operation = new ManagementOperation(kind, plugin: null, ManagementPhase.Working);
        _view?.OperationsChanged();
        return _operation;
    }

    private async Task RunAsync(ManagementOperation operation, Func<Task> run)
    {
        try
        {
            await run().ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (operation.IsCancelled)
        {
            _diagnostics.Add(DesktopDiagnosticSeverity.Info, DesktopDiagnosticCode.StatusBarNotSaved, $"{ManagementController.KindText(operation.Kind)} was cancelled before anything was written.");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // A programming error: reported (type only). Never reported as success.
            Report(StatusTone.Bad, DesktopDiagnosticSeverity.Error, DesktopDiagnosticCode.StatusBarSaveFailed, $"{ManagementController.KindText(operation.Kind)} failed unexpectedly ({exception.GetType().Name}). Whether the settings were saved is not known; choose Reload.");
        }
        finally
        {
            await operation.Delivery.ConfigureAwait(true);
            if (operation.CancellationFailed)
            {
                _diagnostics.Add(DesktopDiagnosticSeverity.Error, DesktopDiagnosticCode.StatusBarSaveFailed, "Cancelling a status bar operation failed.");
            }

            operation.End();
            _operation = null;
            if (!_stopped)
            {
                _view?.OperationsChanged();
                Changed?.Invoke();
            }
        }
    }

    private static Task<T> Dispatch<T>(Func<T> work)
    {
        Task<T> task = Task.Run(work);

        // Also observed when the continuation can no longer run because the UI thread's dispatcher has shut down.
        task.ContinueWith(static completed => _ = completed.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return task;
    }

    private void SettingsEnded(IStatusBarSettingsWindow window)
    {
        if (!ReferenceEquals(_settings, window))
        {
            return;
        }

        // The draft goes with the window. A save in progress continues and reports its outcome.
        window.Closed -= _settingsClosed;
        _settings = null;
        _settingsClosed = null;
        _view = null;
    }

    // Reports -------------------------------------------------------------------------------------------------------------

    private void Reject(string message) => Report(StatusTone.Attention, DesktopDiagnosticSeverity.Warning, DesktopDiagnosticCode.StatusBarRejected, message);

    private void Report(StatusTone tone, DesktopDiagnosticSeverity severity, DesktopDiagnosticCode code, string message, bool silent = false)
    {
        DesktopDiagnostic diagnostic = _diagnostics.Add(severity, code, message);
        if (_stopped)
        {
            return;
        }

        if (_view is { } view)
        {
            view.ShowReport(tone, message);
        }
        else if (!silent)
        {
            _notify(tone is StatusTone.Bad ? NotificationKind.Error : tone is StatusTone.Attention ? NotificationKind.Warning : NotificationKind.Information, $"{diagnostic.CodeText}: {message}");
        }
    }

    // A condition is reported when it begins, not with every snapshot.
    private void Report(string condition, bool active, DesktopDiagnosticSeverity severity, DesktopDiagnosticCode code, string message)
    {
        if (active)
        {
            ReportOnce(condition, severity, code, message);
        }
        else
        {
            _reported.Remove(condition);
        }
    }

    private void ReportOnce(string condition, DesktopDiagnosticSeverity severity, DesktopDiagnosticCode code, string message)
    {
        if (!_reported.Add(condition))
        {
            return;
        }

        _diagnostics.Add(severity, code, message);
        if (_reported.Count > 4 * StatusBarMonitorPolicy.MaxMonitors)
        {
            // Monitors come and go: keys of earlier ones are not kept for ever.
            _reported.Clear();
            _reported.Add(condition);
        }
    }

    // One owned window.
    private sealed class Bar(StatusBarTarget target, IBarWindow window)
    {
        public string Key { get; } = target.Key;

        public IBarWindow Window { get; } = window;

        // The monitor as it was last observed.
        public StatusBarTarget Target { get; set; } = target;

        public StatusBarRect? Frame { get; set; }

        public int Placements { get; set; }

        // It was last seen at its frame.
        public bool IsPlaced { get; set; }

        public bool IsShown { get; set; }

        public bool IsHiddenByFullscreen { get; set; }

        public Action? OnClosed { get; set; }

        public Action? OnGeometryChanged { get; set; }

        public Action<BarInput>? OnInput { get; set; }
    }

    // One menu, from its opening until the next one or until TrayWisp closes it. The object itself is the identity its callbacks
    // carry. With what its plugin was when it opened.
    private sealed class BarMenuSession(Bar bar, BarAnchor anchor, PluginId? plugin, long? trackingInstance, long? lifecycleRevision, Core.Trust.PluginApprovalIdentity? approval)
    {
        public Bar Bar { get; } = bar;

        public BarAnchor Anchor { get; } = anchor;

        public PluginId? Plugin { get; } = plugin;

        public long? TrackingInstance { get; } = trackingInstance;

        public long? LifecycleRevision { get; } = lifecycleRevision;

        public Core.Trust.PluginApprovalIdentity? Approval { get; } = approval;

        // A command of it counts. Cleared by the first command and when TrayWisp closes it; never set again.
        public bool IsValid { get; set; } = true;

        // Nothing native of it exists any more.
        public bool HasEnded { get; set; }

        // Closing it failed, so something native of it may still exist.
        public bool IsUnresolved { get; set; }

        public int Retries { get; set; }
    }
}
