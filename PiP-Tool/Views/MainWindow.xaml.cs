using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using PiP_Tool.Interfaces;
using PiP_Tool.Native;
using PiP_Tool.Services;
using PiP_Tool.ViewModels;

namespace PiP_Tool.Views
{
    /// <summary>
    /// Interaction logic for MainWindow.xaml: the launcher. The custom title
    /// bar drags the window (press anywhere on the bar, buttons keep their own
    /// clicks). The launcher is excluded from screen capture so it never feeds
    /// the desktop-region PiP
    /// </summary>
    public partial class MainWindow
    {
        private static readonly int[] ScalePresets = { 75, 85, 90, 100, 110, 125, 150 };
        private const uint MoveWindowPosFlags = 0x0001 | 0x0004 | 0x0010; // SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE
        private const int GWL_STYLE = -16;
        private const int WS_SYSMENU = 0x00080000;
        private const int WS_MINIMIZEBOX = 0x00020000;

        [DllImport("user32.dll", EntryPoint = "GetWindowLong")]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", EntryPoint = "SetWindowLong")]
        private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

        private bool _isTitleBarDragging;
        private IntPtr _windowHandle;
        private NativeStructs.POINT _dragStartCursor;
        private int _dragStartWindowLeft;
        private int _dragStartWindowTop;

        /// <summary>
        /// Constructor
        /// </summary>
        public MainWindow()
        {
            InitializeComponent();
            ApplySavedWindowGeometry(clampToWorkArea: false);

            Loaded += (s, e) =>
            {
                if (DataContext is ICloseable closeable)
                    closeable.RequestClose += (_, __) => Close();

                var handle = new WindowInteropHelper(this).Handle;
                _windowHandle = handle;
                if (handle != IntPtr.Zero)
                    NativeMethods.SetWindowDisplayAffinity(handle, NativeMethods.WDA_EXCLUDEFROMCAPTURE);
            };
        }

        /// <summary>
        /// ウィンドウハンドル生成直後に最小化ボックス・システムメニューのスタイルを付与し、
        /// タスクバーアイコンからの最小化／復元を確実に有効化する（リサイズ枠は付けない）
        /// </summary>
        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            var handle = new WindowInteropHelper(this).Handle;
            if (handle != IntPtr.Zero)
            {
                _windowHandle = handle;
                int style = GetWindowLong(handle, GWL_STYLE);
                SetWindowLong(handle, GWL_STYLE, style | WS_MINIMIZEBOX | WS_SYSMENU);
            }
        }

        /// <summary>
        /// 保存されている論理サイズ・表示倍率をウィンドウ実サイズへ適用する
        /// </summary>
        private void ApplySavedWindowGeometry(bool clampToWorkArea)
        {
            var settings = AppSettings.Instance;
            double scale = settings.LauncherScalePercent / 100.0;
            double maxScreenW = Math.Max(AppSettings.MinLauncherWidth * scale, SystemParameters.VirtualScreenWidth - 20);
            double maxScreenH = Math.Max(AppSettings.MinLauncherHeight * scale, SystemParameters.VirtualScreenHeight - 20);

            double minW = AppSettings.MinLauncherWidth * scale;
            double minH = AppSettings.MinLauncherHeight * scale;
            double targetW = Clamp(settings.LauncherWidth * scale, minW, Math.Min(AppSettings.MaxLauncherWidth * scale, maxScreenW));
            double targetH = Clamp(settings.LauncherHeight * scale, minH, Math.Min(AppSettings.MaxLauncherHeight * scale, maxScreenH));

            // 拡大・縮小どちらでも WPF が MinWidth/MinHeight で意図せず押し上げないよう一旦解除してから適用
            MinWidth = 0;
            MinHeight = 0;
            Width = targetW;
            Height = targetH;
            MinWidth = minW;
            MinHeight = minH;

            if (clampToWorkArea)
            {
                double vLeft = SystemParameters.VirtualScreenLeft;
                double vTop = SystemParameters.VirtualScreenTop;
                double vRight = vLeft + SystemParameters.VirtualScreenWidth;
                double vBottom = vTop + SystemParameters.VirtualScreenHeight;

                if (Left + Width > vRight)
                    Left = Math.Max(vLeft, vRight - Width);
                if (Top + Height > vBottom)
                    Top = Math.Max(vTop, vBottom - Height);
                if (Left < vLeft)
                    Left = vLeft;
                if (Top < vTop)
                    Top = vTop;
            }

            if (IsLoaded)
            {
                RefreshLauncherLayout();
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(RefreshLauncherLayout));
            }
        }

        private void RefreshLauncherLayout()
        {
            RootCardBorder?.InvalidateMeasure();
            WindowListBox?.InvalidateMeasure();
            UpdateLayout();
        }

        /// <summary>
        /// タイトルバー押下時：Windows の DragMove を使わず物理座標ベースの即応ドラッグを開始する
        /// </summary>
        private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState != MouseButtonState.Pressed || e.ClickCount != 1)
                return;

            if (IsSourceInButton(e.OriginalSource as DependencyObject))
                return;

            if (_windowHandle == IntPtr.Zero)
                _windowHandle = new WindowInteropHelper(this).Handle;
            if (_windowHandle == IntPtr.Zero)
                return;

            if (!NativeMethods.GetCursorPos(out _dragStartCursor) ||
                !NativeMethods.GetWindowRect(_windowHandle, out var rect))
                return;

            _dragStartWindowLeft = rect.Left;
            _dragStartWindowTop = rect.Top;

            var element = sender as UIElement;
            if (element != null && element.CaptureMouse())
            {
                _isTitleBarDragging = true;
                e.Handled = true;
            }
        }

        /// <summary>
        /// タイトルバードラッグ中：SetWindowPos でウィンドウ位置を 1px 単位で即時更新する
        /// </summary>
        private void TitleBar_MouseMove(object sender, MouseEventArgs e)
        {
            if (!_isTitleBarDragging)
                return;

            if (e.LeftButton != MouseButtonState.Pressed)
            {
                EndTitleBarDrag(sender as UIElement);
                return;
            }

            if (_windowHandle == IntPtr.Zero || !NativeMethods.GetCursorPos(out var cur))
                return;

            int newX = _dragStartWindowLeft + (cur.X - _dragStartCursor.X);
            int newY = _dragStartWindowTop + (cur.Y - _dragStartCursor.Y);
            NativeMethods.SetWindowPos(_windowHandle, IntPtr.Zero, newX, newY, 0, 0, MoveWindowPosFlags);
        }

        /// <summary>
        /// タイトルバードラッグ終了
        /// </summary>
        private void TitleBar_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (_isTitleBarDragging)
            {
                EndTitleBarDrag(sender as UIElement);
                e.Handled = true;
            }
        }

        /// <summary>
        /// マウスキャプチャ喪失時にドラッグ状態を解除する
        /// </summary>
        private void TitleBar_LostMouseCapture(object sender, MouseEventArgs e)
        {
            EndTitleBarDrag(sender as UIElement);
        }

        private void EndTitleBarDrag(UIElement element)
        {
            _isTitleBarDragging = false;
            if (element != null && element.IsMouseCaptured)
                element.ReleaseMouseCapture();
        }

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

        /// <summary>
        /// ランチャー上部バーの右クリックメニューを開く直前に、現在の最前面固定状態と表示倍率チェック状態を同期する
        /// </summary>
        private void TitleBarContextMenu_Opened(object sender, RoutedEventArgs e)
        {
            var vm = DataContext as MainViewModel;
            if (vm != null && TitleBarTopmostMenuItem != null)
                TitleBarTopmostMenuItem.IsChecked = vm.IsLauncherTopmost;

            SyncScaleMenuChecks(TitleBarScaleSubMenu?.Items);
            SyncLanguageMenuChecks(TitleBarLanguageSubMenu?.Items);
        }

        /// <summary>
        /// 言語メニュー項目一覧の中から現在の言語設定（Tag）に一致するものだけチェックを付ける
        /// </summary>
        private static void SyncLanguageMenuChecks(ItemCollection items)
        {
            if (items == null)
                return;

            string current = AppSettings.Instance.UiLanguage ?? "auto";
            foreach (object obj in items)
            {
                if (obj is MenuItem item && item.Tag is string tag)
                {
                    item.IsChecked = string.Equals(tag, current, StringComparison.OrdinalIgnoreCase);
                }
            }
        }

        /// <summary>
        /// 表示言語メニュー項目クリック：選択した言語を保存しアプリ全体へ即時適用する
        /// </summary>
        private void LanguageMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (sender is MenuItem item && item.Tag is string lang)
            {
                var vm = DataContext as MainViewModel;
                if (vm != null)
                {
                    vm.SetLanguageSetting(lang);
                }
                else
                {
                    AppSettings.Instance.SetUiLanguage(lang);
                    LocalizationService.ApplyLanguage(lang);
                }
            }
        }

        /// <summary>
        /// ランチャー上部バーの右クリックメニュー：「最前面に固定表示する」の切り替え
        /// </summary>
        private void TitleBarTopmostMenuItem_Click(object sender, RoutedEventArgs e)
        {
            var vm = DataContext as MainViewModel;
            vm?.ToggleLauncherTopmostCommand?.Execute(null);
        }

        /// <summary>
        /// タイトルバーの表示倍率ボタンクリックで倍率選択メニューをボタン直下へ開く
        /// </summary>
        private void ScaleMenuButton_Click(object sender, RoutedEventArgs e)
        {
            var btn = sender as Button;
            if (btn?.ContextMenu == null)
                return;

            btn.ContextMenu.PlacementTarget = btn;
            btn.ContextMenu.Placement = PlacementMode.Bottom;
            btn.ContextMenu.IsOpen = true;
        }

        /// <summary>
        /// 表示倍率メニューを開く直前に、現在の倍率と一致する項目へチェックを同期する
        /// </summary>
        private void ScaleContextMenu_Opened(object sender, RoutedEventArgs e)
        {
            SyncScaleMenuChecks(ScaleButtonContextMenu?.Items);
        }

        /// <summary>
        /// メニュー項目一覧の中から現在の表示倍率（Tag）に一致するものだけチェックを付ける
        /// </summary>
        private static void SyncScaleMenuChecks(ItemCollection items)
        {
            if (items == null)
                return;

            int current = AppSettings.Instance.LauncherScalePercent;
            foreach (object obj in items)
            {
                if (obj is MenuItem item && item.Tag is string tag && int.TryParse(tag, out int percent))
                {
                    item.IsChecked = (percent == current);
                }
            }
        }

        /// <summary>
        /// 表示倍率メニュー項目クリック：選択した倍率を適用し、論理サイズを維持したままリサイズする
        /// </summary>
        private void ScaleMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (sender is MenuItem item && item.Tag is string tag && int.TryParse(tag, out int percent))
            {
                ApplyScalePercent(percent);
            }
        }

        /// <summary>
        /// 「デフォルトのサイズに戻す」メニュー項目クリック
        /// </summary>
        private void ResetSizeMenuItem_Click(object sender, RoutedEventArgs e)
        {
            ResetLauncherLayout();
        }

        /// <summary>
        /// Ctrl + マウスホイールで表示倍率を 1 段階ずつ拡大・縮小する
        /// </summary>
        private void Window_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            if ((Keyboard.Modifiers & ModifierKeys.Control) == 0)
                return;

            int current = AppSettings.Instance.LauncherScalePercent;
            int idx = FindNearestPresetIndex(current);
            int nextIdx = e.Delta > 0
                ? Math.Min(ScalePresets.Length - 1, idx + 1)
                : Math.Max(0, idx - 1);

            if (ScalePresets[nextIdx] != current)
                ApplyScalePercent(ScalePresets[nextIdx]);

            e.Handled = true;
        }

        /// <summary>
        /// Ctrl + 0 でデフォルトサイズ・100% に戻す
        /// </summary>
        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if ((Keyboard.Modifiers & ModifierKeys.Control) != 0 &&
                (e.Key == Key.D0 || e.Key == Key.NumPad0))
            {
                ResetLauncherLayout();
                e.Handled = true;
            }
        }

        private void ApplyScalePercent(int percent)
        {
            var vm = DataContext as MainViewModel;
            if (vm != null)
                vm.SetLauncherScalePercent(percent);
            else
                AppSettings.Instance.SetLauncherScalePercent(percent);

            ApplySavedWindowGeometry(clampToWorkArea: true);
        }

        private void ResetLauncherLayout()
        {
            var vm = DataContext as MainViewModel;
            if (vm != null)
                vm.ResetLauncherLayout();
            else
                AppSettings.Instance.ResetLauncherLayout();

            ApplySavedWindowGeometry(clampToWorkArea: true);
        }

        /// <summary>
        /// 8方向リサイズハンドル（ScaleTransform 外側）のドラッグ処理
        /// </summary>
        private void ResizeThumb_DragDelta(object sender, DragDeltaEventArgs e)
        {
            if (!(sender is Thumb thumb) || !(thumb.Tag is string direction))
                return;

            double scale = AppSettings.Instance.LauncherScalePercent / 100.0;
            double minW = AppSettings.MinLauncherWidth * scale;
            double maxW = Math.Min(AppSettings.MaxLauncherWidth * scale, SystemParameters.VirtualScreenWidth);
            double minH = AppSettings.MinLauncherHeight * scale;
            double maxH = Math.Min(AppSettings.MaxLauncherHeight * scale, SystemParameters.VirtualScreenHeight);

            if (direction.Contains("Right"))
            {
                Width = Clamp(Width + e.HorizontalChange, minW, maxW);
            }
            else if (direction.Contains("Left"))
            {
                double newW = Clamp(Width - e.HorizontalChange, minW, maxW);
                double appliedDx = Width - newW;
                Left += appliedDx;
                Width = newW;
            }

            if (direction.Contains("Bottom"))
            {
                Height = Clamp(Height + e.VerticalChange, minH, maxH);
            }
            else if (direction.Contains("Top"))
            {
                double newH = Clamp(Height - e.VerticalChange, minH, maxH);
                double appliedDy = Height - newH;
                Top += appliedDy;
                Height = newH;
            }
        }

        /// <summary>
        /// リサイズ完了時に実サイズから論理サイズを逆算して保存する
        /// </summary>
        private void ResizeThumb_DragCompleted(object sender, DragCompletedEventArgs e)
        {
            double scale = AppSettings.Instance.LauncherScalePercent / 100.0;
            if (scale <= 0)
                return;

            AppSettings.Instance.SetLauncherSize(Width / scale, Height / scale);
        }

        private static int FindNearestPresetIndex(int percent)
        {
            int bestIndex = 0;
            int bestDiff = int.MaxValue;
            for (int i = 0; i < ScalePresets.Length; i++)
            {
                int diff = Math.Abs(ScalePresets[i] - percent);
                if (diff < bestDiff)
                {
                    bestDiff = diff;
                    bestIndex = i;
                }
            }
            return bestIndex;
        }

        private static double Clamp(double value, double min, double max)
        {
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }

        /// <summary>
        /// Minimize button: minimizes the launcher (it stays resident per the
        /// "minimize after PIP" setting)
        /// </summary>
        /// <param name="sender">The button</param>
        /// <param name="e">Event arguments</param>
        private void MinimizeButton_Click(object sender, RoutedEventArgs e)
        {
            WindowState = WindowState.Minimized;
        }

        /// <summary>
        /// 「保存先 ▾」ボタンクリック時に録画・スクリーンショット保存先の選択メニューをボタン直下へ表示する
        /// </summary>
        private void OpenFolderMenuButton_Click(object sender, RoutedEventArgs e)
        {
            var btn = sender as Button;
            if (btn?.ContextMenu == null)
                return;

            btn.ContextMenu.PlacementTarget = btn;
            btn.ContextMenu.Placement = PlacementMode.Bottom;
            btn.ContextMenu.IsOpen = true;
        }

        /// <summary>
        /// ランチャー保存先メニュー：録画データの保存先フォルダを開く
        /// </summary>
        private void OpenRecordingFolderMenuItem_Click(object sender, RoutedEventArgs e)
        {
            var vm = DataContext as MainViewModel;
            vm?.OpenRecordingFolderCommand?.Execute(null);
        }

        /// <summary>
        /// ランチャー保存先メニュー：スクリーンショットの保存先フォルダを開く
        /// </summary>
        private void OpenScreenshotFolderMenuItem_Click(object sender, RoutedEventArgs e)
        {
            var vm = DataContext as MainViewModel;
            vm?.OpenScreenshotFolderCommand?.Execute(null);
        }

    }
}
