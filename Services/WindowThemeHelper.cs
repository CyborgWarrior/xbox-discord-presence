using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace XboxDiscordPresence.Services
{
    /// <summary>
    /// Native Win32 helpers for Windows 10/11 Immersive Dark Titlebar, seamless caption/border colors,
    /// and reliable foreground window restoration from the system tray.
    /// </summary>
    public static class WindowThemeHelper
    {
        private const int DwmwaUseImmersiveDarkMode = 20;
        private const int DwmwaUseImmersiveDarkModeBefore20H1 = 19;
        private const int DwmwaBorderColor = 34;
        private const int DwmwaCaptionColor = 35;

        private const int SwShow = 5;
        private const int SwRestore = 9;
        private static readonly IntPtr HwndTopmost = new(-1);
        private static readonly IntPtr HwndNoTopmost = new(-2);
        private const uint SwpNoMoveNoSizeShow = 0x0043; // SWP_NOSIZE | SWP_NOMOVE | SWP_SHOWWINDOW

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

        /// <summary>
        /// Call from Window.OnSourceInitialized. Colors use Windows COLORREF format (0x00BBGGRR).
        /// </summary>
        public static void ApplyDarkTitleBar(Window window, int captionColorRef = 0x0014100D, int borderColorRef = 0x00382C24)
        {
            try
            {
                IntPtr hwnd = new WindowInteropHelper(window).Handle;
                if (hwnd == IntPtr.Zero)
                    return;

                int useDark = 1;
                if (DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref useDark, sizeof(int)) != 0)
                {
                    _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkModeBefore20H1, ref useDark, sizeof(int));
                }

                int caption = captionColorRef;
                _ = DwmSetWindowAttribute(hwnd, DwmwaCaptionColor, ref caption, sizeof(int));

                int border = borderColorRef;
                _ = DwmSetWindowAttribute(hwnd, DwmwaBorderColor, ref border, sizeof(int));
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[WindowThemeHelper] Dark titlebar warning: {ex.Message}");
            }
        }

        public static void BringWindowToFront(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero)
                return;

            try
            {
                ShowWindow(hwnd, SwRestore);
                ShowWindow(hwnd, SwShow);
                SetWindowPos(hwnd, HwndTopmost, 0, 0, 0, 0, SwpNoMoveNoSizeShow);
                SetWindowPos(hwnd, HwndNoTopmost, 0, 0, 0, 0, SwpNoMoveNoSizeShow);
                SetForegroundWindow(hwnd);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[WindowThemeHelper] BringWindowToFront warning: {ex.Message}");
            }
        }
    }
}
