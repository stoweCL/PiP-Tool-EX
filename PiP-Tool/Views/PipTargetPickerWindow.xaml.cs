using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using PiP_Tool.Services;
using PiP_Tool.ViewModels;

namespace PiP_Tool.Views
{
    /// <summary>
    /// 複数 PiP ウィンドウ選択ダイアログの用途
    /// </summary>
    public enum PipTargetPickerMode
    {
        Record,
        Screenshot
    }

    /// <summary>
    /// 複数の PiP ウィンドウが開いている時に、ランチャーから録画またはスクショの対象を選択するダイアログ
    /// </summary>
    public partial class PipTargetPickerWindow : Window
    {
        private sealed class TargetOption
        {
            public PiPModeViewModel ViewModel { get; set; }
            public string DisplayTitle { get; set; }
            public string SubInfo { get; set; }
            public string ActionBadgeText { get; set; }
            public Brush ActionBadgeBackground { get; set; }
            public Brush ActionBadgeBorder { get; set; }
        }

        private static readonly Brush StartRecordBg = FrozenBrush("#FF1E3A5F");
        private static readonly Brush StartRecordBorder = FrozenBrush("#FF3B9EFF");
        private static readonly Brush StopRecordBg = FrozenBrush("#FFB71C1C");
        private static readonly Brush StopRecordBorder = FrozenBrush("#FFFF5252");
        private static readonly Brush ScreenshotBg = FrozenBrush("#FF243B55");
        private static readonly Brush ScreenshotBorder = FrozenBrush("#FF4DA3FF");

        /// <summary>
        /// ユーザーが選択した PiP ウィンドウの ViewModel（キャンセル時は null）
        /// </summary>
        public PiPModeViewModel SelectedViewModel { get; private set; }

        public PipTargetPickerWindow(IList<PiPModeViewModel> targets, PipTargetPickerMode mode)
        {
            InitializeComponent();

            if (mode == PipTargetPickerMode.Screenshot)
            {
                HeaderTitleText.Text = LocalizationService.Get("PickerHeaderScreenshot");
                HeaderSubtitleText.Text = LocalizationService.Get("PickerSubtitleScreenshot");
            }
            else
            {
                HeaderTitleText.Text = LocalizationService.Get("PickerHeaderRecord");
                HeaderSubtitleText.Text = LocalizationService.Get("PickerSubtitleRecord");
            }

            var items = new List<TargetOption>();
            int index = 1;
            foreach (var vm in targets)
            {
                if (vm == null) continue;
                string cleanTitle = CleanPipTitle(vm.Title, index);
                var rect = vm.CroppedRegion;
                string sourceKind = vm.IsDesktopSource
                    ? LocalizationService.Get("PickerSourceDesktop")
                    : LocalizationService.Get("PickerSourceWindow");
                string recState = vm.IsRecording ? LocalizationService.Get("PickerStateRecording") : string.Empty;
                string subInfo = string.Format("{0}  |  {1} × {2} px{3}", sourceKind, rect.Width, rect.Height, recState);

                string badgeText;
                Brush badgeBg;
                Brush badgeBorder;
                if (mode == PipTargetPickerMode.Screenshot)
                {
                    badgeText = LocalizationService.Get("PickerBadgeCapture");
                    badgeBg = ScreenshotBg;
                    badgeBorder = ScreenshotBorder;
                }
                else if (vm.IsRecording)
                {
                    badgeText = LocalizationService.Get("PickerBadgeStopRec");
                    badgeBg = StopRecordBg;
                    badgeBorder = StopRecordBorder;
                }
                else
                {
                    badgeText = LocalizationService.Get("PickerBadgeStartRec");
                    badgeBg = StartRecordBg;
                    badgeBorder = StartRecordBorder;
                }

                items.Add(new TargetOption
                {
                    ViewModel = vm,
                    DisplayTitle = cleanTitle,
                    SubInfo = subInfo,
                    ActionBadgeText = badgeText,
                    ActionBadgeBackground = badgeBg,
                    ActionBadgeBorder = badgeBorder
                });
                index++;
            }

            TargetsList.ItemsSource = items;
        }

        private static string CleanPipTitle(string rawTitle, int index)
        {
            if (string.IsNullOrWhiteSpace(rawTitle))
                return LocalizationService.Format("PickerDefaultWindowName", index);

            string[] suffixes =
            {
                " - PiPモード - PiP-Tool-EX",
                " - PiP Mode - PiP-Tool-EX",
                " - PiPモード - PiP-Tool",
                " - PiP Mode - PiP-Tool"
            };
            foreach (var suffix in suffixes)
            {
                if (rawTitle.EndsWith(suffix, StringComparison.Ordinal))
                {
                    rawTitle = rawTitle.Substring(0, rawTitle.Length - suffix.Length);
                    break;
                }
            }

            return string.IsNullOrWhiteSpace(rawTitle)
                ? LocalizationService.Format("PickerDefaultWindowName", index)
                : rawTitle.Trim();
        }

        private static Brush FrozenBrush(string hex)
        {
            var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            b.Freeze();
            return b;
        }

        private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton == MouseButton.Left)
                DragMove();
        }

        private void TargetItem_Click(object sender, RoutedEventArgs e)
        {
            var btn = sender as Button;
            var option = btn?.Tag as TargetOption;
            if (option?.ViewModel == null)
                return;

            SelectedViewModel = option.ViewModel;
            DialogResult = true;
            Close();
        }

        private void CancelButton_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
            Close();
        }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                DialogResult = false;
                Close();
                e.Handled = true;
            }
        }
    }
}
