using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using PiP_Tool.Interfaces;
using PiP_Tool.Native;
using PiP_Tool.ViewModels;

namespace PiP_Tool.Views
{
    /// <summary>
    /// Logique d'interaction pour CropperWindow.xaml
    /// </summary>
    public partial class CropperWindow
    {

        /// <summary>
        /// Maximum movement (in DIP) between the left-button press and release
        /// for the gesture to still count as a single click
        /// </summary>
        private const double ClickSlop = 4.0;

        /// <summary>
        /// Canvas coordinates of the last left-button press, if any
        /// </summary>
        private Point? _canvasPressPosition;

        /// <summary>
        /// Constructor
        /// </summary>
        public CropperWindow()
        {
            InitializeComponent();

            Loaded += (s, e) =>
            {
                if (DataContext is ICloseable closeable)
                    closeable.RequestClose += (_, __) => Close();

                // the floating confirm bar is auto-sized: report its real laid
                // out size to the view model so the placement math hugs the
                // content exactly (no dead space from a guessed width)
                NearConfirmPanel.SizeChanged += NearConfirmPanel_SizeChanged;
                PushNearBarPanelSize();

                // never let the dimming overlay feed a desktop-region capture
                var handle = new WindowInteropHelper(this).Handle;
                if (handle != IntPtr.Zero)
                    NativeMethods.SetWindowDisplayAffinity(handle, NativeMethods.WDA_EXCLUDEFROMCAPTURE);
            };
        }

        /// <summary>
        /// Gets the view model bound to this window
        /// </summary>
        private CropperViewModel ViewModel => DataContext as CropperViewModel;

        /// <summary>
        /// Forwards the near bar's real size to the view model (placement)
        /// </summary>
        private void NearConfirmPanel_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            PushNearBarPanelSize();
        }

        /// <summary>
        /// Pushes the near bar's measured size into the view model; skipped
        /// while the bar is collapsed (no layout size yet)
        /// </summary>
        private void PushNearBarPanelSize()
        {
            var vm = ViewModel;
            if (vm == null)
                return;
            if (NearConfirmPanel.ActualWidth > 0 && NearConfirmPanel.ActualHeight > 0)
                vm.SetNearBarPanelSize(NearConfirmPanel.ActualWidth, NearConfirmPanel.ActualHeight);
        }

        /// <summary>
        /// Records where the left button was pressed (canvas coordinates).
        /// The selection itself is never replaced by a drag: moving and
        /// resizing are owned exclusively by the thumbs inside the selection
        /// template (wide 24 px grab strips), and press-outside gestures do
        /// nothing at all in range mode
        /// </summary>
        /// <param name="sender">The canvas</param>
        /// <param name="e">Event arguments</param>
        private void LayoutRoot_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            _canvasPressPosition = e.GetPosition(LayoutRoot);
        }

        /// <summary>
        /// Whole-window mode only: a single click (press and release without
        /// moving) anywhere confirms the entire client area. In range mode a
        /// click - inside, outside or on the frame - is a complete no-op as
        /// far as this handler is concerned: the click-outside-selects-entire
        /// behavior is retired (stray clicks must never wipe the selection;
        /// the toolbar "画面全体を選択" button is the explicit way to expand),
        /// and clicks inside the selection are owned by the move / resize thumbs
        /// </summary>
        /// <param name="sender">The canvas</param>
        /// <param name="e">Event arguments</param>
        private void LayoutRoot_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            var press = _canvasPressPosition;
            _canvasPressPosition = null;

            if (press == null)
                return;

            var release = e.GetPosition(LayoutRoot);
            bool moved = Math.Abs(release.X - press.Value.X) > ClickSlop ||
                         Math.Abs(release.Y - press.Value.Y) > ClickSlop;

            // drags never touch the selection from the canvas side anymore
            if (moved)
                return;

            var vm = ViewModel;
            if (vm == null)
                return;

            // whole-window mode: any click confirms the entire client area
            if (vm.IsWholeWindowMode)
            {
                vm.SelectEntireWindow();
                vm.ConfirmPip();
            }

            // range mode: nothing happens here - the current selection frame
            // is kept exactly as it is, wherever the click landed
        }

        /// <summary>
        /// Escape cancels the selection and closes the cropper; Enter confirms
        /// the current selection (same as the toolbar confirm button)
        /// </summary>
        /// <param name="sender">The window</param>
        /// <param name="e">Event arguments</param>
        private void Window_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
                ViewModel?.CancelCommand?.Execute(null);
            else if (e.Key == Key.Enter)
                ViewModel?.ConfirmPipCommand?.Execute(null);
        }

    }
}