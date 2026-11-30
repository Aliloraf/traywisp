using System.Windows.Interop;
using Xunit;

[assembly: AssemblyFixture(typeof(TrayWisp.Desktop.Tests.WpfDpiTable))]

namespace TrayWisp.Desktop.Tests;

// WPF keeps the DPI values of a process in one table, and elements keep indexes into it. The first native window of the process
// inserts the system's DPI at its start, which gives every element that already exists another DPI. An application creates its
// window first; tests run in parallel, and some of them create none. So it happens here, before all of them: a message-only
// window, which is never visible.
public sealed class WpfDpiTable
{
    private const int MessageOnly = -3;

    public WpfDpiTable() => ManagementWindowTests.OnSta(static () =>
    {
        using var source = new HwndSource(new HwndSourceParameters("TrayWisp.Desktop.Tests", 0, 0) { ParentWindow = MessageOnly, WindowStyle = 0 });
    });
}
