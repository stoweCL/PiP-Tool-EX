using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using PiP_Tool.Native;
using DrawingIcon = System.Drawing.Icon;

namespace PiP_Tool.DataModel
{
    /// <summary>
    /// One row of the launcher window list: the source <see cref="WindowInfo"/>
    /// plus display data (app name, window title, application icon with a
    /// letter fallback). The icon is extracted once per window from the owning
    /// process executable and frozen, so list rebuilds stay cheap
    /// </summary>
    public class WindowListItem
    {

        #region public

        /// <summary>
        /// Gets the underlying window info (handle, rect, title, program name)
        /// </summary>
        public WindowInfo Info { get; }

        /// <summary>
        /// Gets the window title (empty string when unavailable)
        /// </summary>
        public string Title => Info.Title ?? string.Empty;

        /// <summary>
        /// Gets the application / process name (empty string when unavailable)
        /// </summary>
        public string AppName => Info.Program ?? string.Empty;

        /// <summary>
        /// Gets the first character of <see cref="AppName"/> (fallback tile text)
        /// </summary>
        public string Initial { get; }

        /// <summary>
        /// Gets the extracted application icon (null when extraction failed)
        /// </summary>
        public ImageSource Icon { get; }

        /// <summary>
        /// Gets the icon image visibility (collapsed without an icon)
        /// </summary>
        public Visibility IconVisibility => Icon != null ? Visibility.Visible : Visibility.Collapsed;

        /// <summary>
        /// Gets the fallback tile visibility (visible without an icon)
        /// </summary>
        public Visibility IconFallbackVisibility => Icon != null ? Visibility.Collapsed : Visibility.Visible;

        /// <summary>
        /// Constructor: extracts the application icon (best effort)
        /// </summary>
        /// <param name="info">The window this row represents</param>
        public WindowListItem(WindowInfo info)
        {
            Info = info ?? throw new ArgumentNullException(nameof(info));
            var name = AppName;
            Initial = string.IsNullOrEmpty(name) ? "?" : name.Substring(0, 1).ToUpperInvariant();
            Icon = TryGetIcon(info.Handle);
        }

        #endregion

        #region private

        /// <summary>
        /// Best-effort icon extraction: the icon associated with the owning
        /// process executable, converted to a frozen bitmap source. Returns
        /// null on any failure (access denied, exited process, icon-less exe)
        /// so the row falls back to the letter tile
        /// </summary>
        /// <param name="handle">Window handle</param>
        /// <returns>Frozen image source or null</returns>
        private static ImageSource TryGetIcon(IntPtr handle)
        {
            try
            {
                uint processId;
                NativeMethods.GetWindowThreadProcessId(handle, out processId);
                if (processId == 0)
                    return null;

                using (var process = Process.GetProcessById((int)processId))
                {
                    var fileName = process.MainModule?.FileName;
                    if (string.IsNullOrEmpty(fileName))
                        return null;

                    using (var icon = DrawingIcon.ExtractAssociatedIcon(fileName))
                    {
                        if (icon == null)
                            return null;

                        var source = Imaging.CreateBitmapSourceFromHIcon(
                            icon.Handle, Int32Rect.Empty,
                            System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions());
                        source.Freeze();
                        return source;
                    }
                }
            }
            catch (Exception)
            {
                return null;
            }
        }

        #endregion

    }
}