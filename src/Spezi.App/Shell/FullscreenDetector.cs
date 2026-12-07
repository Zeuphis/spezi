using System.Runtime.InteropServices;
using System.Text;

namespace Spezi.App;

// Answers "is a fullscreen game or app in front right now?" only when a toast is about to be shown:
// no polling, no hook, a few cheap Win32 calls.
static class FullscreenDetector
{
    public static bool IsFullscreenInFront()
    {
        try
        {
            // 2 = busy (fullscreen app), 3 = Direct3D exclusive fullscreen, 4 = presentation mode.
            if (SHQueryUserNotificationState(out var state) == 0 && state is 2 or 3 or 4)
                return true;
            return ForegroundCoversMonitor();
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    static bool ForegroundCoversMonitor()
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == 0 || !IsWindowVisible(hwnd) || IsIconic(hwnd))
            return false;
        GetWindowThreadProcessId(hwnd, out var processId);
        if (processId == Environment.ProcessId)
            return false;
        var name = new StringBuilder(64);
        GetClassName(hwnd, name, name.Capacity);
        // The desktop and the taskbar cover a monitor without being a fullscreen app.
        if (name.ToString() is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd")
            return false;
        if (!GetWindowRect(hwnd, out var rect))
            return false;
        var monitor = MonitorFromWindow(hwnd, 2);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (monitor == 0 || !GetMonitorInfo(monitor, ref info))
            return false;
        return rect.Left <= info.Monitor.Left && rect.Top <= info.Monitor.Top
            && rect.Right >= info.Monitor.Right && rect.Bottom >= info.Monitor.Bottom;
    }

    [DllImport("shell32.dll")]
    static extern int SHQueryUserNotificationState(out int state);

    [DllImport("user32.dll")]
    static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    static extern bool IsWindowVisible(nint hWnd);

    [DllImport("user32.dll")]
    static extern bool IsIconic(nint hWnd);

    [DllImport("user32.dll")]
    static extern uint GetWindowThreadProcessId(nint hWnd, out uint processId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int GetClassName(nint hWnd, StringBuilder name, int count);

    [DllImport("user32.dll")]
    static extern bool GetWindowRect(nint hWnd, out Rect rect);

    [DllImport("user32.dll")]
    static extern nint MonitorFromWindow(nint hWnd, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);

    struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    struct MonitorInfo
    {
        public int Size;
        public Rect Monitor;
        public Rect Work;
        public uint Flags;
    }
}
