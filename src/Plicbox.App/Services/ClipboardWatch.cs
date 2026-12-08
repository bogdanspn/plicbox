using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Plicbox.App.Services;

/// <summary>
/// Hands a window the text whenever something is copied, in any program (Windows' clipboard listener, so no polling).
/// Used where the user copies something from a web page for Plicbox, such as a Google app password.
/// </summary>
internal sealed class ClipboardWatch : IDisposable
{
    private const int WM_CLIPBOARDUPDATE = 0x031D;
    private readonly HwndSource _source;
    private readonly Action<string> _copied;
    private bool _disposed;

    public ClipboardWatch(Window window, Action<string> copied)
    {
        _copied = copied;
        var hwnd = new WindowInteropHelper(window).EnsureHandle();
        _source = HwndSource.FromHwnd(hwnd);
        _source.AddHook(Hook);
        AddClipboardFormatListener(hwnd);
    }

    private IntPtr Hook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_CLIPBOARDUPDATE) ReadSoon();
        return IntPtr.Zero;
    }

    // The copying program may still hold the clipboard for a moment: try again a few times before giving up.
    private async void ReadSoon()
    {
        for (var attempt = 0; attempt < 4 && !_disposed; attempt++)
        {
            await Task.Delay(attempt == 0 ? 50 : 200);
            if (_disposed) return;
            if (TryText(out var text))
            {
                if (text is not null) _copied(text);
                return;
            }
        }
    }

    /// <summary>The clipboard's text (null when it holds none); false when another program has it open just now.</summary>
    private static bool TryText(out string? text)
    {
        text = null;
        try
        {
            if (Clipboard.ContainsText()) text = Clipboard.GetText();
            return true;
        }
        catch (ExternalException)
        {
            return false;
        }
    }

    /// <summary>Empties the clipboard if its text is still what <paramref name="holds"/> looks for (a password just used), so it isn't pasted somewhere by mistake.</summary>
    public static void ClearIf(Func<string, bool> holds)
    {
        try
        {
            if (Clipboard.ContainsText() && holds(Clipboard.GetText())) Clipboard.Clear();
        }
        catch (ExternalException)
        {
            // Another program has it open: leave it.
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        RemoveClipboardFormatListener(_source.Handle);
        _source.RemoveHook(Hook);
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);
}
