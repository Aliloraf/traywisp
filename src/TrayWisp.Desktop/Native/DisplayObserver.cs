using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using TrayWisp.Core.StatusBar;
using Forms = System.Windows.Forms;

namespace TrayWisp.Desktop.Native;

// Reads monitors and the foreground window's geometry. Reads only; nothing is kept.
internal static class DisplayObserver
{
    // Monitor handles collected per enumeration: what is beyond is reported as omitted by the inventory.
    private const int MaxHandles = 4 * StatusBarMonitorPolicy.MaxMonitors;

    // Window classes of the desktop and the taskbars. Compared, never stored.
    private static readonly string[] ShellClasses = ["Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd"];

    // Physical pixels are what Windows reports only to a thread that is aware of each monitor's DPI.
    public static bool IsPerMonitorAware
    {
        get
        {
            nint context = NativeMethods.GetThreadDpiAwarenessContext();
            return NativeMethods.AreDpiAwarenessContextsEqual(context, NativeMethods.PerMonitorAwareV2) || NativeMethods.AreDpiAwarenessContextsEqual(context, NativeMethods.PerMonitorAware);
        }
    }

    public static unsafe StatusBarMonitorInventory GetMonitors()
    {
        var handles = new List<nint>();
        GCHandle list = GCHandle.Alloc(handles);
        try
        {
            if (!NativeMethods.EnumDisplayMonitors(0, 0, &Collect, GCHandle.ToIntPtr(list)) && handles.Count < MaxHandles)
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            }
        }
        finally
        {
            list.Free();
        }

        var monitors = new List<StatusBarMonitor>();
        foreach (nint handle in handles)
        {
            if (Read(handle) is { } monitor)
            {
                monitors.Add(monitor);
            }
        }

        return StatusBarMonitorInventory.Create(monitors);
    }

    public static StatusBarForeground? GetForeground()
    {
        nint window = NativeMethods.GetForegroundWindow();
        if (window == 0 || NativeMethods.GetWindowThreadProcessId(window, out uint process) == 0)
        {
            return null;
        }

        if (process == (uint)Environment.ProcessId)
        {
            return new StatusBarForeground(default, IsVisible: true, IsFramedMaximized: false, IsShell: false, IsOwn: true);
        }

        // The window can go away at any moment: then nothing is known.
        if (!NativeMethods.GetWindowRect(window, out NativeMethods.Rect rect))
        {
            return null;
        }

        bool shell = window == NativeMethods.GetShellWindow() || window == NativeMethods.GetDesktopWindow() || IsShellClass(window);
        bool cloaked = NativeMethods.DwmGetWindowAttribute(window, NativeMethods.DwmwaCloaked, out int value, sizeof(int)) == 0 && value != 0;
        bool visible = NativeMethods.IsWindowVisible(window) && !NativeMethods.IsIconic(window) && !cloaked;
        bool framed = ((long)NativeMethods.GetWindowLongPtr(window, NativeMethods.GwlStyle) & (NativeMethods.WsCaption | NativeMethods.WsThickFrame)) != 0;
        return new StatusBarForeground(ToRect(rect), visible, framed && NativeMethods.IsZoomed(window), shell, IsOwn: false);
    }

    public static StatusBarRect ToRect(NativeMethods.Rect rect) => new(rect.Left, rect.Top, rect.Right, rect.Bottom);

    // No managed exception may leave it.
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe int Collect(nint monitor, nint deviceContext, NativeMethods.Rect* rect, nint data)
    {
        if (GCHandle.FromIntPtr(data).Target is not List<nint> handles || handles.Count >= MaxHandles)
        {
            return 0;
        }

        handles.Add(monitor);
        return handles.Count < MaxHandles ? 1 : 0;
    }

    // Null when the monitor went away meanwhile.
    private static unsafe StatusBarMonitor? Read(nint handle)
    {
        var info = new NativeMethods.MonitorInfo { Size = sizeof(NativeMethods.MonitorInfo) };
        if (!NativeMethods.GetMonitorInfo(handle, ref info) || NativeMethods.GetDpiForMonitor(handle, 0, out uint dpi, out _) != 0)
        {
            return null;
        }

        string device = Text(info.Device, 32);
        (string? id, string? name) = Identify(device);
        return new StatusBarMonitor(
            id ?? device,
            device,
            string.IsNullOrWhiteSpace(name) ? device : name,
            ToRect(info.Monitor),
            ToRect(info.Work),
            (int)Math.Min(dpi, int.MaxValue),
            (info.Flags & NativeMethods.MonitorInfoPrimary) != 0);
    }

    // The device interface name of the display's active monitor: it names the model, the connector and the adapter, and is
    // usually, but not necessarily, the same after a reconnection or a restart.
    private static unsafe (string? Id, string? Name) Identify(string device)
    {
        for (uint index = 0; index < 8; index++)
        {
            var display = new NativeMethods.DisplayDevice { Size = sizeof(NativeMethods.DisplayDevice) };
            if (!NativeMethods.EnumDisplayDevices(device, index, ref display, NativeMethods.EddGetDeviceInterfaceName))
            {
                break;
            }

            if ((display.StateFlags & NativeMethods.DisplayDeviceActive) != 0)
            {
                string id = Text(display.DeviceId, 128);
                return (StatusBarMonitorSelection.IsValidMonitorId(id) ? id : null, Text(display.DeviceString, 128));
            }
        }

        return (null, null);
    }

    private static unsafe bool IsShellClass(nint window)
    {
        const int Capacity = 64;
        char* name = stackalloc char[Capacity];
        int length = NativeMethods.GetClassName(window, name, Capacity);
        return length > 0 && ShellClasses.Contains(new string(name, 0, length), StringComparer.Ordinal);
    }

    private static unsafe string Text(char* text, int capacity)
    {
        var span = new ReadOnlySpan<char>(text, capacity);
        int end = span.IndexOf('\0');
        return new string(end < 0 ? span : span[..end]);
    }
}

// A hidden top-level window (message-only windows do not receive broadcasts) that observes changes of the displays, the work
// areas and the system's appearance. Used on the UI thread.
internal sealed class DisplayListener : Forms.NativeWindow, IDisposable
{
    private readonly Action _displays;
    private readonly Action _appearance;

    public DisplayListener(Action displays, Action appearance)
    {
        _displays = displays;
        _appearance = appearance;
        CreateHandle(new Forms.CreateParams { Caption = "TrayWisp display listener" });
    }

    public void Dispose()
    {
        if (Handle != 0)
        {
            DestroyHandle();
            if (Handle != 0)
            {
                throw new InvalidOperationException("The display listener was not destroyed.");
            }
        }
    }

    // For tests: what a broadcast would deliver.
    internal void Deliver(int message, nint wParam)
    {
        var native = Forms.Message.Create(Handle, message, wParam, 0);
        WndProc(ref native);
    }

    protected override void WndProc(ref Forms.Message m)
    {
        switch (m.Msg)
        {
            case NativeMethods.WmDisplayChange:
                _displays();
                break;
            case NativeMethods.WmSettingChange when m.WParam == NativeMethods.SpiSetWorkArea:
                _displays();
                break;
            case NativeMethods.WmSettingChange when m.WParam == NativeMethods.SpiSetHighContrast || m.WParam == 0:
                // Zero: a policy or the app mode (light or dark), among others.
                _appearance();
                break;
        }

        base.WndProc(ref m);
    }
}
