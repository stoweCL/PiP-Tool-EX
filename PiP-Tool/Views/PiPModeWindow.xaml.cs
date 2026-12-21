using System;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Media3D;
using PiP_Tool.Interfaces;
using PiP_Tool.Native;
using PiP_Tool.ViewModels;

namespace PiP_Tool.Views
{
    /// <inheritdoc cref="PiPModeWindow" />
    /// <summary>
    /// Logique d'interaction pour PiPModeWindow.xaml
    /// </summary>
    public partial class PiPModeWindow
    {

        /// <summary>
        /// Constructor
        /// </summary>
        public PiPModeWindow()
        {
            InitializeComponent();

            Loaded += (s, e) =>
            {
                if (DataContext is ICloseable closeable)
                    closeable.RequestClose += (_, __) => Close();
                if (ViewModel != null)
                    ViewModel.ScreenshotFlashRequested += (_, __) => PlayScreenshotFlash();
            };

            // first render pass done: force the D3DImage back-buffer
            // connection + dirty-rect refresh once, so the desktop capture
            // shows an image from the very first launch (before this point
            // the front buffer is not available yet and the pump would keep
            // dropping frames)
            ContentRendered += (s, e) => ViewModel?.ForceDesktopRefresh();

            foreach (var thumb in new[]
                     {
                         ThumbTop, ThumbBottom, ThumbLeft, ThumbRight,
                         ThumbTopLeft, ThumbTopRight, ThumbBottomLeft, ThumbBottomRight
                     })
            {
                thumb.DragStarted += ResizeThumb_DragStarted;
                thumb.DragDelta += ResizeThumb_DragDelta;
                thumb.DragCompleted += ResizeThumb_DragCompleted;
            }

        }

        /// <summary>
        /// Gets the PiP mode view model bound to this window
        /// </summary>
        private PiPModeViewModel ViewModel => DataContext as PiPModeViewModel;

        /// <summary>
        /// Syncs the dynamic parts of the right-click menu from the view
        /// model: the topmost checkmark and the maximize / restore header.
        /// (Task 24.9 bar removal: the hover / pin / hidden checkmarks used
        /// to be synced here too - those three menu items are gone with the
        /// bar.) The context menu lives in its own popup namescope, so XAML
        /// bindings across that boundary do not resolve reliably (the header
        /// used to come up blank); assigning the values from code right
        /// before the menu opens is rock solid instead
        /// </summary>
        private void SyncContextMenuState()
        {
            var vm = ViewModel;
            if (vm == null)
                return;

            MenuTopmostItem.IsChecked = vm.IsTopmostEnabled;
            MenuMaximizeItem.Header = vm.MaximizeTooltip;
            MenuRecordItem.Header = vm.RecordMenuHeader;
            MenuShowRecordingBorderItem.IsChecked = vm.ShowRecordingBorder;
            MenuResetCropItem.IsEnabled = !vm.IsRecording;
        }

        /// <summary>
        /// Right button pressed: syncs the context menu state from the code
        /// side just before Windows opens the menu (WM_CONTEXTMENU follows
        /// the button release), so the checkmarks and the maximize header are
        /// always accurate when the menu appears
        /// </summary>
        /// <param name="e">Event arguments</param>
        protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
        {
            base.OnMouseRightButtonDown(e);
            SyncContextMenuState();
        }

        /// <summary>
        /// Walks up the visual / logical tree from <paramref name="source"/> and
        /// returns the drag direction of the resize thumb containing it,
        /// or <see cref="ResizeDirection.None"/> when the source is not in a thumb
        /// </summary>
        /// <param name="source">Original source of the mouse event</param>
        private static ResizeDirection GetDragDirection(DependencyObject source)
        {
            while (source != null)
            {
                var thumb = source as Thumb;
                if (thumb != null)
                {
                    ResizeDirection direction;
                    return Enum.TryParse(thumb.Tag?.ToString(), out direction) ? direction : ResizeDirection.None;
                }
                source = source is Visual || source is Visual3D
                    ? VisualTreeHelper.GetParent(source)
                    : LogicalTreeHelper.GetParent(source);
            }
            return ResizeDirection.None;
        }

        /// <summary>
        /// Executed when a resize thumb drag starts. Latches the direction and the
        /// Alt state (Alt held = crop mode) in the view model
        /// </summary>
        /// <param name="sender">The thumb being dragged</param>
        /// <param name="e">Event arguments</param>
        private void ResizeThumb_DragStarted(object sender, DragStartedEventArgs e)
        {
            ViewModel?.BeginResizeDrag(GetDragDirection(sender as DependencyObject));
        }

        /// <summary>
        /// Executed on each move during a resize thumb drag.
        /// Normal drag = resize keeping the aspect ratio, Alt + drag = crop
        /// </summary>
        /// <param name="sender">The thumb being dragged</param>
        /// <param name="e">Event arguments</param>
        private void ResizeThumb_DragDelta(object sender, DragDeltaEventArgs e)
        {
            ViewModel?.UpdateResizeDrag(e.HorizontalChange, e.VerticalChange);
            e.Handled = true;
        }

        /// <summary>
        /// Executed when a resize / crop thumb drag ends (mouse release, also
        /// on Esc / capture loss). Notifies the view model to close the
        /// drag-scoped geometry suppression (setters paused, aspect hook
        /// state untouched) and to normalize the bindings + thumbnail once
        /// with the final geometry
        /// </summary>
        /// <param name="sender">The thumb that was dragged</param>
        /// <param name="e">Event arguments</param>
        private void ResizeThumb_DragCompleted(object sender, DragCompletedEventArgs e)
        {
            ViewModel?.EndResizeDrag();
        }

        /// <summary>
        /// スクリーンショット撮影成功時に控えめな白枠フラッシュを一瞬だけ再生する
        /// </summary>
        private void PlayScreenshotFlash()
        {
            if (ScreenshotFlashBorder == null)
                return;

            var anim = new DoubleAnimation
            {
                From = 0.9,
                To = 0.0,
                Duration = TimeSpan.FromMilliseconds(180),
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
            };
            ScreenshotFlashBorder.BeginAnimation(OpacityProperty, anim);
        }

        /// <summary>
        /// ショートカットキー（Ctrl+S: スクリーンショット、Ctrl+R: 録画開始／停止）を処理する
        /// </summary>
        protected override void OnPreviewKeyDown(KeyEventArgs e)
        {
            base.OnPreviewKeyDown(e);

            if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
            {
                if (e.Key == Key.S)
                {
                    ViewModel?.TakeScreenshotCommand?.Execute(null);
                    e.Handled = true;
                }
                else if (e.Key == Key.R)
                {
                    ViewModel?.ToggleRecordingCommand?.Execute(null);
                    e.Handled = true;
                }
            }
        }

        /// <summary>
        /// Executed on click on the "take screenshot" context menu item
        /// </summary>
        private void MenuScreenshotItem_Click(object sender, RoutedEventArgs e)
        {
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background,
                new Action(() => ViewModel?.TakeScreenshot()));
        }

        /// <summary>
        /// Executed on click on the "start/stop recording" context menu item
        /// </summary>
        private void MenuRecordItem_Click(object sender, RoutedEventArgs e)
        {
            // コンテキストメニューのポップアップが閉じた直後に録画開始／停止を実行する
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background,
                new Action(() => ViewModel?.ToggleRecording()));
        }

        /// <summary>
        /// Executed on click on the "open recording folder" context menu item
        /// </summary>
        private void MenuOpenRecordingFolderItem_Click(object sender, RoutedEventArgs e)
        {
            ViewModel?.OpenRecordingFolderCommand?.Execute(null);
        }

        /// <summary>
        /// Executed on click on the "open screenshot folder" context menu item
        /// </summary>
        private void MenuOpenScreenshotFolderItem_Click(object sender, RoutedEventArgs e)
        {
            ViewModel?.OpenScreenshotFolderCommand?.Execute(null);
        }

        /// <summary>
        /// Executed on click on the "recording settings" context menu item
        /// </summary>
        private void MenuRecordingSettingsItem_Click(object sender, RoutedEventArgs e)
        {
            ViewModel?.OpenRecordingSettingsCommand?.Execute(null);
        }

        /// <summary>
        /// 右クリックメニュー：「録画中に赤い枠を表示」の ON/OFF 切り替え
        /// </summary>
        private void MenuShowRecordingBorderItem_Click(object sender, RoutedEventArgs e)
        {
            ViewModel?.ToggleShowRecordingBorder();
        }

        /// <summary>
        /// Executed on click on the "reset crop" context menu item
        /// </summary>
        /// <param name="sender">The menu item</param>
        /// <param name="e">Event arguments</param>
        private void ResetCropMenuItem_Click(object sender, RoutedEventArgs e)
        {
            ViewModel?.ResetCrop();
        }

        /// <summary>
        /// Executed on click on the "always on top" menu item
        /// </summary>
        /// <param name="sender">The menu item</param>
        /// <param name="e">Event arguments</param>
        private void MenuTopmostItem_Click(object sender, RoutedEventArgs e)
        {
            ViewModel?.ToggleTopmostCommand?.Execute(null);
        }

        /// <summary>
        /// Executed on click on the maximize / restore menu item
        /// </summary>
        /// <param name="sender">The menu item</param>
        /// <param name="e">Event arguments</param>
        private void MenuMaximizeItem_Click(object sender, RoutedEventArgs e)
        {
            ViewModel?.ToggleMaximizeCommand?.Execute(null);
        }

        /// <summary>
        /// Executed on click on the minimize menu item
        /// </summary>
        /// <param name="sender">The menu item</param>
        /// <param name="e">Event arguments</param>
        private void MenuMinimizeItem_Click(object sender, RoutedEventArgs e)
        {
            ViewModel?.MinimizeCommand?.Execute(null);
        }

        /// <summary>
        /// Executed on click on the "select a new window" menu item
        /// </summary>
        /// <param name="sender">The menu item</param>
        /// <param name="e">Event arguments</param>
        private void MenuSelectNewWindowItem_Click(object sender, RoutedEventArgs e)
        {
            ViewModel?.ChangeSelectedWindowCommand?.Execute(null);
        }

        /// <summary>
        /// Executed on click on the "help" menu item: opens the same
        /// operations guide as the top-bar "?" button (usable even while the
        /// bar is permanently hidden)
        /// </summary>
        /// <param name="sender">The menu item</param>
        /// <param name="e">Event arguments</param>
        private void MenuHelpItem_Click(object sender, RoutedEventArgs e)
        {
            ViewModel?.ShowHelpCommand?.Execute(null);
        }

        /// <summary>
        /// Executed on click on the "close this PiP window" menu item
        /// </summary>
        /// <param name="sender">The menu item</param>
        /// <param name="e">Event arguments</param>
        private void MenuCloseItem_Click(object sender, RoutedEventArgs e)
        {
            ViewModel?.CloseCommand?.Execute(null);
        }

        /// <summary>
        /// Drag this window. Presses starting on a resize thumb are left to the
        /// thumb. Double click: with Alt held it resets the crop (existing
        /// behavior), without Alt it toggles maximize / restore just like the
        /// top-bar button - except when the press started on a button, which
        /// keeps its own clicks only
        /// </summary>
        /// <param name="e">Event arguments</param>
        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonDown(e);

            if (GetDragDirection(e.OriginalSource as DependencyObject) != ResizeDirection.None)
                return;

            if (e.ClickCount == 2)
            {
                if ((Keyboard.Modifiers & ModifierKeys.Alt) != 0 || NativeMethods.IsAltDown)
                    ViewModel?.ResetCrop();
                else if (!IsSourceInButton(e.OriginalSource as DependencyObject))
                    ViewModel?.ToggleMaximizeCommand?.Execute(null);
                return;
            }

            DragMove();
        }

        /// <summary>
        /// Walks up the visual / logical tree from <paramref name="source"/> and
        /// returns true when the press originated on a button (top-bar buttons
        /// keep their own clicks: a double click on one must not also toggle
        /// the maximize state)
        /// </summary>
        /// <param name="source">Original source of the mouse event</param>
        private static bool IsSourceInButton(DependencyObject source)
        {
            while (source != null)
            {
                if (source is ButtonBase)
                    return true;
                source = source is Visual || source is Visual3D
                    ? VisualTreeHelper.GetParent(source)
                    : LogicalTreeHelper.GetParent(source);
            }
            return false;
        }

    }
}