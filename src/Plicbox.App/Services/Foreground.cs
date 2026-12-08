using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Plicbox.App.Services;

/// <summary>
/// Brings a Plicbox window to the front when the user is in another program, such as the browser after a sign-in.
/// Windows only lets the program the user last typed in take the foreground, so this briefly joins that program's
/// input queue first (what Windows itself allows a program to ask for); the window ends up active, not just flashing.
/// </summary>
internal static class Foreground
{
    public static void Bring(Window window)
    {
        if (!window.IsVisible) return;
        if (window.Owner is { WindowState: WindowState.Minimized } owner) owner.WindowState = WindowState.Normal; // an owned window hides with it
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        var hwnd = new WindowInteropHelper(window).Handle;
        var theirs = GetWindowThreadProcessId(GetForegroundWindow(), IntPtr.Zero);
        var ours = GetCurrentThreadId();
        var joined = theirs != 0 && theirs != ours && AttachThreadInput(ours, theirs, true);
        try
        {
            BringWindowToTop(hwnd);
            SetForegroundWindow(hwnd);
        }
        finally
        {
            if (joined) AttachThreadInput(ours, theirs, false);
        }
        window.Activate();
    }

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, IntPtr processId);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool AttachThreadInput(uint attach, uint attachTo, bool join);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool BringWindowToTop(IntPtr hwnd);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetForegroundWindow(IntPtr hwnd);
}
