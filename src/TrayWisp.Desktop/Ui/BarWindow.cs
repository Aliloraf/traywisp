using System.Collections.Immutable;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using TrayWisp.Core.StatusBar;
using TrayWisp.Desktop.Native;
using TrayWisp.Desktop.StatusBar;
using TrayWisp.Desktop.Tray;

namespace TrayWisp.Desktop.Ui;

// A floating bar: a borderless window that is never activated, has no taskbar button, is not in Alt+Tab, reserves no screen space,
// and is placed in physical pixels. Only its background is transparent.
internal sealed class BarWindow : Window, IBarWindow
{
    private readonly BarContent _content;
    private HwndSource? _source;
    private BarMenu? _menu;
    private Action? _closed;
    private bool _active = true;
    private bool _placing;
    private bool _ended;

    public BarWindow(Func<string, FontFamily?> fonts)
    {
        Title = "TrayWisp status bar";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        Focusable = false;
        SizeToContent = SizeToContent.Manual;
        WindowStartupLocation = WindowStartupLocation.Manual;
        _content = new BarContent(fonts);
        _content.Input += input =>
        {
            if (_active)
            {
                Input?.Invoke(input);
            }
        };
        Content = _content;
    }

    public event Action? GeometryChanged;

    public event Action<BarInput>? Input;

    event Action? IBarWindow.Closed
    {
        add => _closed += value;
        remove => _closed -= value;
    }

    public StatusBarRect? Bounds =>
        Handle is var handle and not 0 && NativeMethods.GetWindowRect(handle, out NativeMethods.Rect rect) ? DisplayObserver.ToRect(rect) : null;

    internal BarContent Bar => _content;

    internal nint Handle => new WindowInteropHelper(this).Handle;

    // For tests.
    internal Func<MenuModel, Action<MenuCommand>, Action, Func<bool>, BarMenu> CreateMenu { get; set; } =
        static (model, command, closed, active) => new BarMenu(model, command, closed, active);

    public void Place(StatusBarRect frame)
    {
        // Created hidden, so that it is placed before it is ever shown.
        nint handle = new WindowInteropHelper(this).EnsureHandle();
        _placing = true;
        try
        {
            if (!NativeMethods.SetWindowPos(handle, 0, frame.Left, frame.Top, (int)frame.Width, (int)frame.Height, NativeMethods.SwpNoZOrder | NativeMethods.SwpNoActivate | NativeMethods.SwpNoOwnerZOrder))
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            }
        }
        finally
        {
            _placing = false;
        }
    }

    public void Apply(BarView view, BarStyle style, bool alwaysOnTop)
    {
        if (!_active)
        {
            return;
        }

        if (Topmost != alwaysOnTop)
        {
            Topmost = alwaysOnTop;
        }

        _content.Apply(view, style);
    }

    void IBarWindow.Show() => Show();

    void IBarWindow.Hide() => Hide();

    public void OpenMenu(BarAnchor anchor, MenuModel menu, Action<MenuCommand> command, Action closed)
    {
        CloseMenu();
        if (!_active)
        {
            closed();
            return;
        }

        // Owned before it is opened: an opening that fails may leave part of it.
        BarMenu created = CreateMenu(menu, command, closed, () => _active);
        _menu = created;
        try
        {
            created.Open(_content.Anchor(anchor) ?? _content, _content.Look?.Edge ?? StatusBarEdge.Bottom);
        }
        catch
        {
            created.Invalidate();
            throw;
        }
    }

    // Also ends what is left of a menu the user closed: its click, if that is still under way.
    public void CloseMenu()
    {
        if (_menu is { } menu)
        {
            menu.Close();
            _menu = null;
        }
    }

    public void Deactivate()
    {
        // Also makes the menu inert.
        _active = false;
        _content.IsHitTestVisible = false;
        if (_content.Look is { } style)
        {
            _content.Apply(BarView.Empty, style);
        }
    }

    void IBarWindow.Close()
    {
        Close();
        if (!_ended)
        {
            throw new InvalidOperationException("The window did not close.");
        }
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        nint handle = Handle;
        Marshal.SetLastPInvokeError(0);
        long style = NativeMethods.GetWindowLongPtr(handle, NativeMethods.GwlExStyle);
        if (style == 0 && Marshal.GetLastPInvokeError() is var getError and not 0)
        {
            throw new Win32Exception(getError);
        }

        Marshal.SetLastPInvokeError(0);
        if (NativeMethods.SetWindowLongPtr(handle, NativeMethods.GwlExStyle, (nint)(style | NativeMethods.WsExNoActivate | NativeMethods.WsExToolWindow)) == 0
            && Marshal.GetLastPInvokeError() is var setError and not 0)
        {
            throw new Win32Exception(setError);
        }

        _source = HwndSource.FromHwnd(handle);
        _source?.AddHook(OnMessage);
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        GeometryChanged?.Invoke();
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        _active = false;
        _ended = true;
        _source = null;
        try
        {
            CloseMenu();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Inert, and still owned: whoever owns the window calls CloseMenu again.
        }

        _closed?.Invoke();
    }

    private nint OnMessage(nint window, int message, nint wParam, nint lParam, ref bool handled)
    {
        switch (message)
        {
            case NativeMethods.WmMouseActivate:
                // A click works without activating the bar.
                handled = true;
                return NativeMethods.MaNoActivate;
            case NativeMethods.WmMove or NativeMethods.WmSize when !_placing && !NativeMethods.IsIconic(window):
                // Moved or resized by something else, or by being shown; a minimized window tells when it is restored.
                GeometryChanged?.Invoke();
                break;
        }

        return 0;
    }
}

// The production platform of the status bar. Created and used on the UI thread; the installed fonts are enumerated once, on the
// thread pool, when they are first needed.
internal sealed class WpfBarPlatform(Dispatcher dispatcher) : IBarPlatform
{
    private DisplayListener? _listener;
    private InstalledFonts? _fonts;
    private Task? _loading;

    public event Action? DisplaysChanged;

    public event Action? AppearanceChanged;

    public bool IsPerMonitorAware => DisplayObserver.IsPerMonitorAware;

    // For tests.
    internal DisplayListener? Listener => _listener;

    internal Task Loading => _loading ?? Task.CompletedTask;

    public void StartNotifications() => _listener ??= new DisplayListener(() => DisplaysChanged?.Invoke(), () => AppearanceChanged?.Invoke());

    public void StopNotifications()
    {
        _listener?.Dispose();
        _listener = null;
    }

    public StatusBarMonitorInventory GetMonitors() => DisplayObserver.GetMonitors();

    public StatusBarForeground? GetForeground() => DisplayObserver.GetForeground();

    public BarTheme GetTheme() => new(
        ManagementTheme.Detect(),
        Color(SystemColors.WindowColor),
        Color(SystemColors.WindowTextColor),
        Color(SystemColors.ControlLightColor));

    public ImmutableArray<string> GetFonts()
    {
        if (_fonts is null)
        {
            _loading ??= LoadFontsAsync();
        }

        return _fonts?.Names ?? [];
    }

    public IBarWindow CreateWindow() => new BarWindow(Find);

    public IStatusBarSettingsWindow CreateSettingsWindow(StatusBarSettingsViewModel viewModel) => new StatusBarSettingsWindow(viewModel, Find);

    private FontFamily? Find(string name) => _fonts?.Find(name);

    private async Task LoadFontsAsync()
    {
        try
        {
            InstalledFonts fonts = await Task.Run(static () => new InstalledFonts()).ConfigureAwait(false);
            await dispatcher.BeginInvoke(DispatcherPriority.Normal, () =>
            {
                _fonts = fonts;
                AppearanceChanged?.Invoke();
            });
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The default font is used.
        }
    }

    private static Core.Output.OutputColor Color(System.Windows.Media.Color color) => new(color.R, color.G, color.B);
}
