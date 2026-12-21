using System;
using System.Runtime.InteropServices;
using System.Text;

namespace PiP_Tool.Native
{
    public static class NativeMethods
    {

        #region user32.dll

        [DllImport("user32.dll")]
        public static extern int GetWindowRgn(IntPtr hWnd, IntPtr hRgn);

        [DllImport("user32.dll")]
        public static extern short GetKeyState(int nVirtKey);

        /// <summary>
        /// VK_MENU (Alt) virtual-key code
        /// </summary>
        public const int VK_MENU = 0x12;

        /// <summary>
        /// Gets whether the Alt key is physically held down right now. Unlike
        /// WPF's Keyboard.Modifiers, this does not depend on which window has
        /// the keyboard focus, so an Alt press made before this window was
        /// activated is still detected
        /// </summary>
        public static bool IsAltDown => (GetKeyState(VK_MENU) & 0x8000) != 0;

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll")]
        public static extern int GetSystemMetrics(int nIndex);

        /// <summary>
        /// Virtual screen metrics (indices for <see cref="GetSystemMetrics"/>)
        /// </summary>
        public const int SM_XVIRTUALSCREEN = 76;
        public const int SM_YVIRTUALSCREEN = 77;
        public const int SM_CXVIRTUALSCREEN = 78;
        public const int SM_CYVIRTUALSCREEN = 79;

        /// <summary>
        /// WDA_EXCLUDEFROMCAPTURE: the window is excluded from screen capture
        /// APIs (GDI BitBlt, DXGI duplication...), so our own PiP / overlay
        /// windows never appear inside a desktop capture (no feedback loop).
        /// Requires Windows 10 2004 or later; the call simply fails on older
        /// systems and the feature keeps working.
        /// </summary>
        public const uint WDA_EXCLUDEFROMCAPTURE = 0x11;

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetWindowDisplayAffinity(IntPtr hWnd, out uint dwAffinity);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetWindowRect(IntPtr hWnd, out NativeStructs.Rect lpRect);

        /// <summary>
        /// PrintWindow フラグ: DWM コンポジション済みのフルコンテンツを描画（Windows 8.1+）
        /// GPU アクセラレーションされたブラウザや動画も黒画面にならず取得可能
        /// </summary>
        public const uint PW_RENDERFULLCONTENT = 0x00000002;

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool PrintWindow(IntPtr hwnd, IntPtr hDc, uint nFlags);

        [DllImport("user32.dll")]
        public static extern IntPtr GetDC(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

        // Task 24.3 (virtual-desktop fallback composite): a minimized window
        // has no renderable content, so the composer skips iconic windows
        [DllImport("user32.dll")]
        public static extern bool IsIconic(IntPtr hWnd);

        public delegate bool EnumWindowsProc(IntPtr hWnd, int lParam);
        [DllImport("user32.dll")]
        public static extern bool EnumWindows(EnumWindowsProc enumFunc, int lParam);

        // Task 24.9 (desktop-PiP Z-order fix): the true top-level Z-order
        // walk. GetTopWindow(NULL) yields the front-most top-level window
        // and GetWindow(hWnd, GW_HWNDNEXT) steps along the sibling chain
        // towards the back. DWM composites several thumbnails on one
        // destination in REGISTRATION order (later = more in front), so
        // SyncVdThumbnails re-registers its stack back-to-front in this
        // order whenever the real desktop stacking changes
        [DllImport("user32.dll")]
        public static extern IntPtr GetTopWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern IntPtr GetWindow(IntPtr hWnd, GetWindowCmd uCmd);

        [DllImport("user32.dll")]
        public static extern int GetWindowTextLength(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern IntPtr GetShellWindow();

        [DllImport("user32.dll", EntryPoint = "GetWindowText", ExactSpelling = false, CharSet = CharSet.Auto, SetLastError = true)]
        public static extern int GetWindowText(IntPtr hWnd, StringBuilder lpWindowText, int nMaxCount);

        [return: MarshalAs(UnmanagedType.Bool)]
        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool GetWindowInfo(IntPtr hwnd, ref NativeStructs.WINDOWINFO pwi);

        [DllImport("user32.dll")]
        public static extern bool GetCursorPos(out NativeStructs.POINT lpPoint);

        [DllImport("user32.dll")]
        public static extern IntPtr SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll", EntryPoint = "ShowWindow", SetLastError = true)]
        public static extern bool ShowWindow(IntPtr hWnd, ShowWindowCommands nCmdShow);

        public delegate void WinEventDelegate(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);
        [DllImport("user32.dll")]
        public static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr hmodWinEventProc, WinEventDelegate lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);

        [DllImport("user32.dll")]
        public static extern bool UnhookWinEvent(IntPtr hWinEventHook);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        public static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr MonitorFromWindow(IntPtr hwnd, MonitorDefaultTo dwFlags);

        #endregion

        #region gdi32.dll

        [DllImport("gdi32.dll")]
        public static extern IntPtr CreateRectRgn(int nLeftRect, int nTopRect, int nRightRect, int nBottomRect);

        [DllImport("gdi32.dll", EntryPoint = "DeleteObject")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool DeleteObject([In] IntPtr hObject);

        [DllImport("gdi32.dll")]
        public static extern int GetDeviceCaps(IntPtr hdc, int nIndex);

        // Task 24.3 (virtual-desktop fallback composite): PrintWindow renders
        // into a memory DC bitmap, which is then read back with GetDIBits
        [DllImport("gdi32.dll")]
        public static extern IntPtr CreateCompatibleDC(IntPtr hdc);

        [DllImport("gdi32.dll")]
        public static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int nWidth, int nHeight);

        [DllImport("gdi32.dll")]
        public static extern IntPtr SelectObject(IntPtr hdc, IntPtr hObject);

        [DllImport("gdi32.dll")]
        public static extern bool DeleteDC(IntPtr hdc);

        public const uint DIB_RGB_COLORS = 0;
        public const uint SRCCOPY = 0x00CC0020;

        [DllImport("gdi32.dll")]
        public static extern IntPtr CreateDIBSection(IntPtr hdc, ref NativeStructs.BITMAPINFO pbmi,
            uint usage, out IntPtr ppvBits, IntPtr hSection, uint offset);

        [DllImport("gdi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool BitBlt(IntPtr hdcDest, int nXDest, int nYDest, int nWidth, int nHeight,
            IntPtr hdcSrc, int nXSrc, int nYSrc, uint dwRop);

        [DllImport("gdi32.dll")]
        public static extern int GetDIBits(IntPtr hdc, IntPtr hBitmap, uint nStartScan, uint nScans,
            [Out] byte[] lpBits, ref NativeStructs.BITMAPINFO lpvInfo, uint wUsage);

        #endregion

        #region dwmapi.dll

        [DllImport("dwmapi.dll")]
        public static extern int DwmGetWindowAttribute(IntPtr hwnd, DWMWINDOWATTRIBUTE dwAttribute, out bool pvAttribute, int cbAttribute);

        // int form (Task 24.2, per spec): DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED (14), out int cloaked, sizeof(int)).
        // BOOL and int are both 4 bytes, so this is ABI-identical to the bool overload above;
        // the int form keeps the raw cloak value visible to the caller
        [DllImport("dwmapi.dll")]
        public static extern int DwmGetWindowAttribute(IntPtr hwnd, DWMWINDOWATTRIBUTE dwAttribute, out int pvAttribute, int cbAttribute);

        [DllImport("dwmapi.dll")]
        public static extern int DwmGetWindowAttribute(IntPtr hwnd, DWMWINDOWATTRIBUTE dwAttribute, out NativeStructs.Rect pvAttribute, int cbAttribute);

        [DllImport("dwmapi.dll")]
        public static extern int DwmRegisterThumbnail(IntPtr dest, IntPtr src, out IntPtr thumb);

        [DllImport("dwmapi.dll")]
        public static extern int DwmUnregisterThumbnail(IntPtr thumb);

        [DllImport("dwmapi.dll")]
        public static extern int DwmQueryThumbnailSourceSize(IntPtr thumb, out NativeStructs.Psize size);

        [DllImport("dwmapi.dll")]
        public static extern int DwmUpdateThumbnailProperties(IntPtr hThumb, ref NativeStructs.DwmThumbnailProperties props);

        // 2026-12-07 crop drag same-frame composition (restored the same
        // day, throttled): blocks the calling thread until DWM has composed
        // the pending updates. Called exactly once per APPLIED crop drag
        // step - right after the SetWindowPos (x / y / cx / cy) +
        // DwmUpdateThumbnailProperties (rcSource / rcDestination) pair has
        // been queued - so the moving window edge and the re-aimed video
        // are composed in the SAME frame (no intermediate frame, no
        // 1-frame mismatch between them - the vibration on the left / top /
        // bottom edge crops whose position AND source move together). The
        // 7 ms coalescing throttle in UpdateResizeDrag gates how often a
        // step reaches here, so even a 1000 Hz mouse flushes at most ~143
        // times per second and the mouse-event pump never congests
        [DllImport("dwmapi.dll")]
        public static extern int DwmFlush();

        #endregion

        #region SHCore.dll

        [DllImport("SHCore.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
        public static extern void GetDpiForMonitor(IntPtr hmonitor, MONITOR_DPI_TYPE dpiType, out int dpiX, out int dpiY);

        #endregion
    }
}
