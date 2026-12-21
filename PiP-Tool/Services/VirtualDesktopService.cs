using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using PiP_Tool.DataModel;
using PiP_Tool.Native;
using PiP_Tool.Shared;

namespace PiP_Tool.Services
{
    /// <summary>
    /// Virtual desktop tracking for desktop-region PiP windows (Task 24.2).
    ///
    /// A desktop PiP captures the ACTIVE desktop through DXGI duplication: when
    /// the user switches to another virtual desktop (or moves the PiP window
    /// there) the duplication keeps filming the foreign desktop and overwrites
    /// the PiP video. The view model therefore records the visible windows of
    /// the CREATION desktop inside the selected region the moment the selection
    /// is confirmed (InitDesktopPip), and while the PiP lives a cheap poll
    /// checks the DWM cloak state of those recorded windows:
    ///   - the creation desktop moved to the back => DWM cloaks every window
    ///     on it (DWMWA_CLOAKED != 0) => the view model pauses the DXGI
    ///     overwrite and shows the recorded windows through DWM thumbnails,
    ///   - the creation desktop became current again => the cloaked flags
    ///     clear => the view model resumes the plain DXGI path.
    ///
    /// Task 24.2 removed ALL COM interop from this service. The hand-rolled
    /// IVirtualDesktopManager vtable calls (CoCreateInstance + raw slot-4
    /// binding) caused the startup hitch and made the desktop-move detection
    /// unreliable. The only native call left is the zero-load in-process
    /// attribute query specified for this task:
    ///   DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED (14), out int cloaked, sizeof(int))
    /// It cannot block the UI thread, cannot fault, and needs no
    /// apartment/threading setup - so the service is now completely
    /// freeze-free on every call path.
    /// </summary>
    public static class VirtualDesktopService
    {
        // Task 24.6: the entry point MUST be named explicitly. Without it the
        // P/Invoke resolves the MANAGED method name ("IsWindowUser32"), which
        // user32.dll does not export - the real export is "IsWindow". The
        // failed resolution throws EntryPointNotFoundException, which the
        // IsWindowAlive catch swallowed into "false", so EVERY recorded window
        // counted as DEAD on every poll (the 2026-12-07 logs prove it: the
        // live Chrome window 0x630974 reported dead=1). With alive stuck at 0
        // the separation detection behind the alive==0 early return never ran,
        // the virtual-desktop protection was silently disabled (the DXGI path
        // kept filming the destination desktop) and the frozen-hold fired on
        // every own-window cloak (Task View), freezing the video on the
        // Task-View transition frame
        [DllImport("user32.dll", EntryPoint = "IsWindow")]
        private static extern bool IsWindowUser32(IntPtr hWnd);

        /// <summary>
        /// Checks whether a window handle is still alive (windows recorded at
        /// creation time may have been closed while the PiP lived on the origin
        /// desktop; dead ones are excluded from the cloaked poll)
        /// </summary>
        /// <param name="hwnd">Window handle</param>
        /// <returns>true when the handle belongs to a live window</returns>
        public static bool IsWindowAlive(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero)
                return false;
            try
            {
                return IsWindowUser32(hwnd);
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// Queries the DWM cloak state of a window with the exact call shape
        /// specified for Task 24.2:
        /// DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED (14), out int cloaked, sizeof(int))
        /// DWM cloaks every window that is not on the desktop the user is
        /// currently looking at (windows of other virtual desktops), so
        /// cloaked != 0 means "this window is not visible right now". Zero and
        /// dead handles report false without touching the attribute.
        /// </summary>
        /// <param name="hwnd">Window handle</param>
        /// <returns>true when the window is cloaked (off the current desktop)</returns>
        public static bool IsCloaked(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero || !IsWindowAlive(hwnd))
                return false;
            try
            {
                return NativeMethods.DwmGetWindowAttribute(hwnd, DWMWINDOWATTRIBUTE.Cloaked,
                           out int cloaked, Marshal.SizeOf(typeof(int))) == 0 && cloaked != 0;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// Task 24.9 (desktop-PiP Z-order fix): enumerates the top-level
        /// windows in the CURRENT desktop Z-order, FRONT-most first, using
        /// the documented sibling walk: GetTopWindow(NULL) yields the
        /// front-most top-level window and GetWindow(hWnd, GW_HWNDNEXT)
        /// steps along the Z-order chain towards the back. SyncVdThumbnails
        /// reverses this list to re-register its DWM thumbnails
        /// back-to-front whenever the real stacking changes - DWM composites
        /// several thumbnails on one destination in registration order
        /// (later registration = more in front), so registering in reverse
        /// makes the PiP composite overlap exactly like the real desktop.
        /// Pure user32 calls, no COM - the same freeze-free guarantee as the
        /// rest of this service. An EMPTY list means the walk yielded
        /// nothing usable: the caller then falls back to the EnumWindows
        /// order (the same top-most-first assumption RecordWindows already
        /// relies on) and, if that fails too, keeps its previous ordering -
        /// a failed walk must never reorder or wipe anything
        /// </summary>
        public static List<IntPtr> GetTopLevelWindowsFrontToBack()
        {
            var result = new List<IntPtr>();
            try
            {
                IntPtr hwnd = NativeMethods.GetTopWindow(IntPtr.Zero);
                int guard = 0;
                while (hwnd != IntPtr.Zero && guard++ < 16384)
                {
                    result.Add(hwnd);
                    hwnd = NativeMethods.GetWindow(hwnd, GetWindowCmd.GW_HWNDNEXT);
                }
            }
            catch (Exception)
            {
                result.Clear();
            }

            if (result.Count == 0)
            {
                // fallback: the EnumWindows order - empirically top-most
                // first on current Windows and the assumption the record
                // itself already uses. Only reached when the sibling walk
                // yields nothing on this machine; deterministic either way,
                // so the order source cannot flap between ticks
                try
                {
                    var shell = NativeMethods.GetShellWindow();
                    NativeMethods.EnumWindows((hWnd, lParam) =>
                    {
                        if (hWnd != shell)
                            result.Add(hWnd);
                        return true;
                    }, 0);
                }
                catch (Exception)
                {
                    result.Clear();
                }
            }

            return result;
        }

        /// <summary>
        /// Records every eligible window inside <paramref name="selection"/>, in
        /// Z-order (EnumWindows walks top-most first). A window is recorded when
        /// it is visible, is not cloaked, intersects the selection and does NOT
        /// belong to this application: Task 24.5 widened the exclusion from the
        /// WPF Window objects (Application.Current.Windows) to EVERY window of
        /// the current process (native top-level HWNDs of the cropper flow and
        /// other transient same-process windows used to slip through and were
        /// recorded as sources - they died with the flow and silently disabled
        /// the virtual-desktop protection) plus every window of any other
        /// PiP-Tool instance. Task 24.3: the former title filter was
        /// removed so title-less helper windows are recorded as well; UWP apps
        /// (ApplicationFrameWindow shells) pass every remaining filter and are
        /// included, which keeps the recorded stack from ever coming up empty
        /// on a normal desktop.
        ///
        /// "Lives on the creation desktop" is covered by the cloaked filter:
        /// DWM cloaks every window that is not on the current virtual desktop,
        /// and at record time (the moment the selection is confirmed) the user
        /// IS on the creation desktop - so cloaked != 0 here means "window of
        /// another virtual desktop" and is skipped. The whole enumeration is
        /// pure Win32 (no COM), which is why Task 24.2 can run it synchronously
        /// at selection-confirmation time without any startup freeze.
        /// </summary>
        /// <param name="excludeHandle">Handle that must never be recorded (the PiP window itself)</param>
        /// <param name="selection">Selected desktop region (screen coordinates, virtualized domain)</param>
        /// <returns>Recorded windows, Z-order top-most first (empty when unavailable)</returns>
        public static List<WindowInfo> RecordWindows(IntPtr excludeHandle, NativeStructs.Rect selection)
        {
            var result = new List<WindowInfo>();
            if (selection.Width <= 0 || selection.Height <= 0)
                return result;

            try
            {
                var shell = NativeMethods.GetShellWindow();

                // Task 24.5: the own-window exclusion is now PROCESS-WIDE.
                // The former Application.Current.Windows skip set only covered
                // the WPF Window objects - the native top-level HWNDs this
                // process owns besides them (transient cropper-flow / helper
                // windows) slipped through and were recorded as "sources".
                // The 2026-12-07 logs prove the damage: exactly one window was
                // recorded per launch and it was ALREADY DEAD at the first
                // poll 270 ms later (the only windows closing in that window
                // were cropper-flow leftovers) => alive == 0 silently
                // disabled the whole virtual-desktop protection and the DXGI
                // path kept filming the active desktop. Every window of the
                // current process is excluded now, plus every window of ANY
                // other PiP-Tool instance (leaked from a previous run must
                // never become part of the recorded source stack)
                int ownPid = Process.GetCurrentProcess().Id;
                string ownProcessName = null;
                try { ownProcessName = Process.GetCurrentProcess().ProcessName; }
                catch (Exception) { /* the PID check below stands on its own */ }
                var processNames = new Dictionary<int, string>();

                NativeMethods.EnumWindows((hWnd, lParam) =>
                {
                    if (hWnd == shell || hWnd == excludeHandle)
                        return true;
                    if (!NativeMethods.IsWindowVisible(hWnd))
                        return true;
                    if (!NativeMethods.GetWindowRect(hWnd, out var r))
                        return true;
                    if (r.Width <= 0 || r.Height <= 0)
                        return true;

                    // keep only windows that intersect the recorded selection
                    if (r.Left >= selection.Right || r.Right <= selection.Left
                        || r.Top >= selection.Bottom || r.Bottom <= selection.Top)
                        return true;

                    // Task 24.5: own-process exclusion (logged: the skip
                    // diagnostics identify the transient windows the old
                    // WPF-only skip set used to leak into the record)
                    NativeMethods.GetWindowThreadProcessId(hWnd, out uint pid);
                    if (pid != 0)
                    {
                        if ((int)pid == ownPid)
                        {
                            LogSkippedOwnWindow(hWnd, "same process");
                            return true;
                        }
                        string name;
                        if (!processNames.TryGetValue((int)pid, out name))
                        {
                            name = null;
                            try { name = Process.GetProcessById((int)pid).ProcessName; }
                            catch (Exception) { name = ""; } // gone / no access: not "own"
                            processNames[(int)pid] = name;
                        }
                        if (ownProcessName != null
                            && string.Equals(name, ownProcessName, StringComparison.OrdinalIgnoreCase))
                        {
                            LogSkippedOwnWindow(hWnd, "another PiP-Tool instance");
                            return true;
                        }
                    }

                    // Task 24.3: no title filter - every visible top-level
                    // window that intersects the selection is recorded (UWP
                    // ApplicationFrameWindow shells included)
                    // cloaked == not on the current (== creation) virtual desktop
                    // (or hidden system UI): skip (see the method comment above)
                    if (NativeMethods.DwmGetWindowAttribute(hWnd, DWMWINDOWATTRIBUTE.Cloaked,
                            out int cloaked, Marshal.SizeOf(typeof(int))) == 0 && cloaked != 0)
                        return true;

                    try
                    {
                        result.Add(new WindowInfo(hWnd));
                    }
                    catch (Exception)
                    {
                        // a window whose process vanished mid-enumeration: skip it
                    }
                    return true; // keep enumerating: the stack needs ALL intersecting windows
                }, 0);
            }
            catch (Exception)
            {
                // enumeration must never throw into the view model: a partial
                // (or empty) record simply means the fallback shows fewer windows
            }

            return result;
        }

        /// <summary>
        /// Logs an own-application window that intersected the selection but
        /// was excluded from the record (Task 24.5 diagnostics): these are
        /// exactly the transient same-process windows the former WPF-only
        /// skip set used to leak into the recorded stack
        /// </summary>
        /// <param name="hWnd">The skipped window</param>
        /// <param name="reason">Why it was skipped</param>
        private static void LogSkippedOwnWindow(IntPtr hWnd, string reason)
        {
            try
            {
                string title = "";
                int length = NativeMethods.GetWindowTextLength(hWnd);
                if (length > 0)
                {
                    var builder = new StringBuilder(length);
                    NativeMethods.GetWindowText(hWnd, builder, length + 1);
                    title = builder.ToString();
                }
                Logger.Instance.Info("VD record: skipped own window (" + reason + ") hwnd=0x"
                    + hWnd.ToInt64().ToString("X") + " title='" + title + "'");
            }
            catch (Exception)
            {
                // diagnostics must never throw into the enumeration
            }
        }
    }
}