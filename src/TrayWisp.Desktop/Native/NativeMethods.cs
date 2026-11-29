using System.Runtime.InteropServices;

namespace TrayWisp.Desktop.Native;

// The only native calls of the desktop host. Everything else uses Windows Forms and WPF.
internal static partial class NativeMethods
{
    // Releases an icon handle created by Bitmap.GetHicon (Icon.FromHandle does not own it).
    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool DestroyIcon(IntPtr icon);

    // The "TaskbarCreated" message Explorer broadcasts to top-level windows when it recreates the notification area.
    [LibraryImport("user32.dll", EntryPoint = "RegisterWindowMessageW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial uint RegisterWindowMessage(string name);
}
