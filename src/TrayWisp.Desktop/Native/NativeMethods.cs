using System.Runtime.InteropServices;

namespace TrayWisp.Desktop.Native;

// The native calls of the tray and the windows; the status bar's are in NativeMethods.StatusBar.cs. Everything else uses Windows
// Forms and WPF.
internal static partial class NativeMethods
{
    // Releases an icon handle created by Bitmap.GetHicon (Icon.FromHandle does not own it).
    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool DestroyIcon(IntPtr icon);

    // The "TaskbarCreated" message Explorer broadcasts to top-level windows when it recreates the notification area.
    [LibraryImport("user32.dll", EntryPoint = "RegisterWindowMessageW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial uint RegisterWindowMessage(string name);

    // Asks the desktop window manager to draw a window's native title bar dark. Best effort: the result is informational.
    [LibraryImport("dwmapi.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    public static partial int DwmSetWindowAttribute(IntPtr window, int attribute, in int value, int size);
}
