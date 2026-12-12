using System.Runtime.InteropServices;
using Avalonia.Controls;

namespace LauncherBoard.UI;

/* Force-foreground glue for tray-invoked panel show.
 * Why no official piece: Avalonia 12.1.4 Window.Activate() is a plain
 * SetForegroundWindow with no force mode, and after a tray-icon click the
 * "received last input" right belongs to the shell (Explorer) thread - the
 * foreground lock silently denies our call, so the panel pops up without
 * taking keyboard focus. AttachThreadInput is the canonical tray-app
 * workaround: briefly join the foreground thread's input queue, re-issue the
 * call, detach. Best-effort by design: any miss degrades to the old
 * show-without-focus behavior, never to a crash. */
internal static class Win32Focus
{
    public static void ForceForeground(Window window)
    {
        if (!OperatingSystem.IsWindows()) return;
        var hwnd = window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (hwnd == IntPtr.Zero || hwnd == GetForegroundWindow()) return;
        var foregroundThread = GetWindowThreadProcessId(GetForegroundWindow(), out _);
        var currentThread = GetCurrentThreadId();
        var attached = foregroundThread != 0 && foregroundThread != currentThread
                       && AttachThreadInput(currentThread, foregroundThread, true);
        try { SetForegroundWindow(hwnd); }
        finally { if (attached) AttachThreadInput(currentThread, foregroundThread, false); }
    }

    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hWnd);
}
