using System.Text;
using System.Windows;
using System.Windows.Threading;
using TrayWisp.Desktop.Management;
using TrayWisp.Desktop.Native;
using TrayWisp.Desktop.StatusBar;
using TrayWisp.Desktop.Tray;
using TrayWisp.Desktop.Ui;

namespace TrayWisp.Desktop.Hosting;

// The application's lifecycle (docs/desktop-tray.md, "Lifecycle"): startup validation, single-instance ownership, the tray
// host, and one coordinated exit. Runs on the WPF UI thread; the application stays alive without a window because its
// shutdown mode is explicit (App.xaml), and ends only through Exit, session end or a fatal error.
internal sealed class DesktopApplication(Application application) : IDisposable
{
    // Exit codes of TrayWisp.Desktop.exe.
    public const int ExitOk = 0;
    public const int ExitStartupFailed = 1;
    public const int ExitUsage = 2;
    public const int ExitAlreadyRunning = 3;
    public const int ExitShutdownIncomplete = 9;

    private SingleInstanceLock? _lock;
    private WinFormsTrayShell? _shell;
    private TrayHost? _tray;
    private bool _exiting;

    public async Task StartAsync(string[] args)
    {
        try
        {
            await StartCoreAsync(args).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Never keep running without a tray (and holding the single-instance lock): report and exit.
            if (_tray is not null)
            {
                await ((Task)_tray.ShutdownAsync()).ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
            }

            Fail($"TrayWisp could not start: an unexpected {exception.GetType().Name} occurred.");
        }
    }

    private async Task StartCoreAsync(string[] args)
    {
        DesktopOptions? options = DesktopOptions.Parse(args, out string? usageError);
        if (options is null || options.Help)
        {
            WpfHostUi.ShowMessage(options is null ? $"TrayWisp could not start: {usageError}\n\n{DesktopOptions.Usage}" : DesktopOptions.Usage, error: options is null);
            application.Shutdown(options is null ? ExitUsage : ExitOk);
            return;
        }

        // Ownership first, on this (UI) thread, before any scheduler exists.
        _lock = SingleInstanceLock.TryAcquire(SingleInstanceLock.DefaultName());
        if (_lock is null)
        {
            WpfHostUi.ShowMessage("TrayWisp is already running for your account in this session. Look for its icon in the notification area (it may be in the overflow area).", error: false);
            application.Shutdown(ExitAlreadyRunning);
            return;
        }

        var diagnostics = new HostDiagnostics(TimeProvider.System);
        if (_lock.PreviousOwnerAbandoned)
        {
            diagnostics.Add(DesktopDiagnosticSeverity.Warning, DesktopDiagnosticCode.PreviousInstanceAbandoned, "A previous TrayWisp ended without releasing its single-instance lock (for example it crashed). Processes it started may still be running.");
        }

        string? error = null;
        HostConfiguration? configuration = await Task.Run(() => HostConfiguration.Create(options, LocalApplicationData, out error)).ConfigureAwait(true);
        if (configuration is null)
        {
            Fail($"TrayWisp could not start: {error}");
            return;
        }

        foreach (string warning in configuration.Warnings)
        {
            diagnostics.Add(DesktopDiagnosticSeverity.Warning, DesktopDiagnosticCode.PluginRootUnavailable, warning);
        }

        if (!configuration.Preferences.Succeeded)
        {
            string code = configuration.Preferences.Diagnostics.IsEmpty ? string.Empty : $", TW{(int)configuration.Preferences.Diagnostics[0].Code}";
            diagnostics.Add(DesktopDiagnosticSeverity.Error, DesktopDiagnosticCode.PreferencesUnavailable, $"The plugin preferences cannot be read ({configuration.Preferences.Status}{code}). Every plugin is disabled and nothing runs by itself until they can be read; open Manage plugins.");
        }

        try
        {
            _shell = new WinFormsTrayShell(SynchronizationContext.Current ?? new DispatcherSynchronizationContext(application.Dispatcher));
            var dispatcher = new WpfDispatcher(application.Dispatcher);
            var management = new ManagementSetup(configuration.Management, new WpfManagementUi(dispatcher, diagnostics), configuration.Preferences);
            _tray = new TrayHost(configuration.Scheduler, _shell, dispatcher, new WpfHostUi(dispatcher, diagnostics), new ShellUrlLauncher(), configuration.State, diagnostics, management: management, statusBar: new StatusBarSetup(configuration.StatusBarStore, new WpfBarPlatform(application.Dispatcher), configuration.StatusBar));
            _tray.ExitRequested += () => _ = ExitAsync();
            Task started = _tray.StartAsync();
            if (!configuration.Warnings.IsEmpty)
            {
                _shell.ShowNotification("TrayWisp", configuration.Warnings[0], NotificationKind.Warning);
            }
            else if (!configuration.Preferences.Succeeded)
            {
                _shell.ShowNotification("TrayWisp", "Your plugin preferences cannot be read, so every plugin is disabled. Open Manage plugins in the TrayWisp menu.", NotificationKind.Error);
            }
            else if (!configuration.StatusBar.Succeeded)
            {
                _shell.ShowNotification("TrayWisp", "Your status bar settings cannot be read, so no status bar is shown. Open Status bar settings in the TrayWisp menu.", NotificationKind.Warning);
            }

            await started.ConfigureAwait(true);
        }
        catch (Exception exception) when (TrayHost.IsNativeFailure(exception))
        {
            diagnostics.Add(DesktopDiagnosticSeverity.Error, DesktopDiagnosticCode.StartupFailed, $"The notification area could not be used ({exception.GetType().Name}).");
            if (_tray is not null)
            {
                await _tray.ShutdownAsync().ConfigureAwait(true);
            }

            Fail($"TrayWisp could not start: the notification area could not be used ({exception.GetType().Name}).");
        }
    }

    // Exit: one coordinated shutdown, awaited without blocking the UI thread; repeated requests share it.
    public async Task ExitAsync()
    {
        if (_exiting || _tray is null)
        {
            return;
        }

        _exiting = true;
        HostShutdownResult? result = null;
        bool clean = false;
        try
        {
            result = await _tray.ShutdownAsync().ConfigureAwait(true);

            // Retries what shutdown could not remove, then the shared native resources.
            _tray.Dispose();
            clean = DisposeShell() && result.IsComplete;
            if (ExitMessage(result) is { } message)
            {
                WpfHostUi.ShowMessage(message, error: true);
            }
        }
        finally
        {
            // Whatever failed above (ShutdownAsync reports problems instead of throwing): the single-instance lock is released
            // on this thread, and the application ends with an honest exit code.
            DisposeShell();
            ReleaseLock();
            application.Shutdown(clean ? ExitOk : ExitShutdownIncomplete);
        }
    }

    // What the user must know about an incomplete shutdown; null when nothing needs their attention.
    internal static string? ExitMessage(HostShutdownResult result)
    {
        var text = new StringBuilder();
        if (result.MayLeaveProcesses || result.OutstandingAction == HostActionPhase.RunningProgram)
        {
            text.Append("TrayWisp exited, but could not confirm that everything it started has ended.");
            if (!result.OutstandingRuns.IsEmpty)
            {
                text.Append(" Still outstanding: ").Append(string.Join(", ", result.OutstandingRuns.Take(8).Select(id => DisplayText.Identity(id.Value)))).Append('.');
            }

            if (result.Stop is { UnresolvedCleanupIncidents: > 0 } stop)
            {
                text.Append(" Unconfirmed process cleanups: ").Append(stop.UnresolvedCleanupIncidents).Append('.');
            }

            text.Append(" Processes started by plugins may still be running; check them yourself (for example in Task Manager).");
        }

        if (result.OutstandingAction == HostActionPhase.HandingOffUrl)
        {
            text.Append(text.Length == 0 ? string.Empty : "\n\n")
                .Append("A link you confirmed had already been passed to Windows, and Windows has not answered. TrayWisp cannot take it back and closed no browser; the link may still open.");
        }

        if (result is { ManagementEnded: false, OutstandingManagement: not (ManagementOperationKind.ReviewSource or ManagementOperationKind.ReadHistory) })
        {
            text.Append(text.Length == 0 ? string.Empty : "\n\n")
                .Append("A change you had requested (an approval, a revocation or a preference) had not ended. Whether it was saved is not known; check it when you start TrayWisp again.");
        }

        if (!result.StatusBarEnded)
        {
            text.Append(text.Length == 0 ? string.Empty : "\n\n")
                .Append("Saving the status bar settings had not ended. Whether they were saved is not known; check them when you start TrayWisp again.");
        }

        return text.Length == 0 ? null : text.ToString();
    }

    // Best effort when Windows ends the session: there is no time to wait, so cancellation of every run and action is
    // signalled at once; the job objects of runs and actions terminate their processes when TrayWisp's process ends.
    public void OnSessionEnding() => _tray?.BeginEmergencyStop();

    // Also the last step of a fatal error. Releases what belongs to the UI thread; the lock is released whatever else fails.
    public void OnExit()
    {
        try
        {
            _tray?.BeginEmergencyStop();
            _tray?.Dispose();
        }
        finally
        {
            DisposeShell();
            ReleaseLock();
        }
    }

    public void Dispose() => OnExit();

    private void Fail(string message)
    {
        WpfHostUi.ShowMessage(message, error: true);
        DisposeShell();
        ReleaseLock();
        application.Shutdown(ExitStartupFailed);
    }

    // Removes the icons and the shared native resources. False when a native step failed; it stays owned and is tried again by
    // the next call. Windows removes whatever is left when the process ends.
    private bool DisposeShell()
    {
        try
        {
            _shell?.Dispose();
            _shell = null;
            return true;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return false;
        }
    }

    private void ReleaseLock()
    {
        _lock?.Dispose();
        _lock = null;
    }

    private static string? LocalApplicationData() =>
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify);
}
