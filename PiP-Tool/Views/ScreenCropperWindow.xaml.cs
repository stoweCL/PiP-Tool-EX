using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using PiP_Tool.Interfaces;
using PiP_Tool.Native;
using PiP_Tool.ViewModels;

namespace PiP_Tool.Views
{
    /// <summary>
    /// Interaction logic for ScreenCropperWindow.xaml: full-screen selection
    /// overlay. Forwards mouse / keyboard events to the view model, except on
    /// the floating toolbar panel (button clicks must not start a selection).
    /// The window is excluded from screen capture so it never feeds the
    /// desktop-region PiP
    /// </summary>
    public partial class ScreenCropperWindow
    {

        /// <summary>
        /// Whether the last left-button press started on the overlay itself
        /// (not on the toolbar); drives mouse capture forwarding
        /// </summary>
        private bool _overlayPress;

        /// <summary>
        /// Constructor
        /// </summary>
        public ScreenCropperWindow()
        {
            InitializeComponent();

            Loaded += (s, e) =>
            {
                if (DataContext is ICloseable closeable)
                    closeable.RequestClose += (_, __) => Close();

                var handle = new WindowInteropHelper(this).Handle;
                if (handle != IntPtr.Zero)
                    NativeMethods.SetWindowDisplayAffinity(handle, NativeMethods.WDA_EXCLUDEFROMCAPTURE);

                Activate();
                Focus();
            };
        }

        /// <summary>
        /// Gets the view model bound to this window
        /// </summary>
        private ScreenCropperViewModel ViewModel => DataContext as ScreenCropperViewModel;

        /// <summary>
        /// Walks up the visual / logical tree to check whether an event source
        /// belongs to a floating UI panel (the top toolbar or the near-selection
        /// confirm bar); those clicks must not start a selection
        /// </summary>
        /// <param name="source">Original event source (may be null)</param>
        /// <returns>True when inside a floating panel</returns>
        private bool IsInsideToolbar(DependencyObject source)
        {
            var current = source;
            while (current != null)
            {
                if (current == ToolbarPanel || current == NearConfirmPanel)
                    return true;
                current = current is Visual
                    ? VisualTreeHelper.GetParent(current)
                    : LogicalTreeHelper.GetParent(current);
            }
            return false;
        }

        /// <summary>
        /// Left button pressed: toolbar clicks are left to the buttons, any
        /// other press starts hover-confirm / range-drag handling with capture
        /// </summary>
        /// <param name="sender">The root grid</param>
        /// <param name="e">Event arguments</param>
        private void RootGrid_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (IsInsideToolbar(e.OriginalSource as DependencyObject))
                return;
            _overlayPress = true;
            RootGrid.CaptureMouse();
            ViewModel?.OnMouseDown(e.GetPosition(RootGrid));
        }

        /// <summary>
        /// Left button released: forwarded whenever the press started on the
        /// overlay (even if the pointer ended over the toolbar)
        /// </summary>
        /// <param name="sender">The root grid</param>
        /// <param name="e">Event arguments</param>
        private void RootGrid_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (RootGrid.IsMouseCaptured)
                RootGrid.ReleaseMouseCapture();

            if (!_overlayPress)
                return;
            _overlayPress = false;
            ViewModel?.OnMouseUp(e.GetPosition(RootGrid));
        }

        /// <summary>
        /// Mouse moved: forwarded during a drag or when outside the toolbar
        /// </summary>
        /// <param name="sender">The root grid</param>
        /// <param name="e">Event arguments</param>
        private void RootGrid_PreviewMouseMove(object sender, MouseEventArgs e)
        {
            if (!_overlayPress && IsInsideToolbar(e.OriginalSource as DependencyObject))
                return;
            ViewModel?.OnMouseMove(e.GetPosition(RootGrid));
        }

        /// <summary>
        /// Escape cancels the overlay, Enter confirms the current selection
        /// </summary>
        /// <param name="sender">The window</param>
        /// <param name="e">Event arguments</param>
        private void Root_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape || e.Key == Key.Enter)
            {
                ViewModel?.OnKeyDown(e.Key);
                e.Handled = true;
            }
        }

    }
}