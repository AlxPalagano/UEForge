using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace UELauncher.Helpers;

public static class NativeWindowTheme
{
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_CAPTION_COLOR = 35;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    private const int SW_RESTORE = 9;

    /// <summary>
    /// Brings any visible top-level window (including modal startup dialogs) belonging to <paramref name="pid"/>
    /// to the foreground. Returns true if a window was found and activated.
    /// </summary>
    public static bool TryBringProcessWindowToFront(int pid)
    {
        IntPtr targetHwnd = IntPtr.Zero;
        EnumWindows((hWnd, _) =>
        {
            if (!IsWindowVisible(hWnd)) return true;
            GetWindowThreadProcessId(hWnd, out uint windowPid);
            if (windowPid == (uint)pid)
            {
                targetHwnd = hWnd;
                return false;
            }
            return true;
        }, IntPtr.Zero);

        if (targetHwnd == IntPtr.Zero) return false;
        if (IsIconic(targetHwnd)) ShowWindow(targetHwnd, SW_RESTORE);
        SetForegroundWindow(targetHwnd);
        return true;
    }

    public static void ApplyDarkTitleBar(Window window)
    {
        window.SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;

            int dark = 1;
            DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));

            // COLORREF is 0x00BBGGRR for #0E1117 -> R=0E, G=11, B=17 -> 0x0017110E
            int captionColor = 0x0017110E;
            DwmSetWindowAttribute(hwnd, DWMWA_CAPTION_COLOR, ref captionColor, sizeof(int));
        };
    }
}
