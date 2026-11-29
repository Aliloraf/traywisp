using System.Diagnostics.CodeAnalysis;
using System.Windows;
using System.Windows.Threading;
using TrayWisp.Desktop.Hosting;

namespace TrayWisp.Desktop;

// A tray application: no window at startup, and it stays alive until Exit (ShutdownMode is OnExplicitShutdown).
[SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "The host is disposed in OnExit, the end of the WPF application's lifetime, on the UI thread that owns it.")]
public partial class App : Application
{
    private DesktopApplication? _host;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        _host = new DesktopApplication(this);
        DispatcherUnhandledException += OnUnhandledException;
        _ = _host.StartAsync(e.Args);
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        _host?.OnSessionEnding();
        base.OnSessionEnding(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _host?.Dispose();
        base.OnExit(e);
    }

    // A programming error: cancel everything that runs (the process then ends and its job objects close) and let the
    // default handling end the process; nothing is hidden.
    private void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e) => _host?.OnSessionEnding();
}
