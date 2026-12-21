using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using PiP_Tool.Services;
using Forms = System.Windows.Forms;

namespace PiP_Tool.Views
{
    /// <summary>
    /// 録画・音声・エンコーダ設定ダイアログ（OBS 風のレート制御・CQP/ビットレート・拡張子・音声デバイス設定）
    /// </summary>
    public partial class RecordingSettingsWindow : Window
    {
        public RecordingSettingsWindow()
        {
            InitializeComponent();
            PopulateAudioDeviceCombos(AppSettings.Instance.AudioOutputDeviceId, AppSettings.Instance.AudioMicDeviceId);
            LoadCurrentSettings();
            RefreshFfmpegDetection(false);
        }

        private void PopulateAudioDeviceCombos(string selectedOutputId, string selectedMicId)
        {
            AudioOutputDeviceComboBox.Items.Clear();
            AudioOutputDeviceComboBox.Items.Add(new ComboBoxItem
            {
                Tag = string.Empty,
                Content = LocalizationService.Get("RecSetDefaultOutputDev")
            });

            foreach (var dev in AudioDeviceHelper.GetPlaybackDevices())
            {
                string label = dev.IsDefault ? dev.FriendlyName + LocalizationService.Get("RecSetDefaultSuffix") : dev.FriendlyName;
                AudioOutputDeviceComboBox.Items.Add(new ComboBoxItem
                {
                    Tag = dev.Id,
                    Content = label
                });
            }
            SelectComboByTag(AudioOutputDeviceComboBox, selectedOutputId ?? string.Empty, string.Empty);

            AudioMicDeviceComboBox.Items.Clear();
            AudioMicDeviceComboBox.Items.Add(new ComboBoxItem
            {
                Tag = string.Empty,
                Content = LocalizationService.Get("RecSetDefaultMicDev")
            });

            foreach (var dev in AudioDeviceHelper.GetCaptureDevices())
            {
                string label = dev.IsDefault ? dev.FriendlyName + LocalizationService.Get("RecSetDefaultSuffix") : dev.FriendlyName;
                AudioMicDeviceComboBox.Items.Add(new ComboBoxItem
                {
                    Tag = dev.Id,
                    Content = label
                });
            }
            SelectComboByTag(AudioMicDeviceComboBox, selectedMicId ?? string.Empty, string.Empty);
        }

        private void LoadCurrentSettings()
        {
            var settings = AppSettings.Instance;

            RecordingDirTextBox.Text = settings.RecordingDirectory ?? string.Empty;
            ScreenshotDirTextBox.Text = settings.ScreenshotDirectory ?? string.Empty;
            FfmpegPathTextBox.Text = settings.CustomFfmpegPath ?? string.Empty;

            SelectComboByTag(ContainerComboBox, settings.RecordingContainer, "mp4");
            SelectComboByTag(EncoderComboBox, settings.PreferredEncoder, "auto");
            SelectComboByTag(FpsComboBox, settings.RecordingFps.ToString(), "60");

            RecordAudioCheckBox.IsChecked = settings.RecordAudio;
            SelectComboByTag(AudioSystemSourceComboBox, settings.AudioSystemSource, "app");
            SelectComboByTag(AudioOutputDeviceComboBox, settings.AudioOutputDeviceId ?? string.Empty, string.Empty);
            RecordMicCheckBox.IsChecked = settings.RecordMicrophone;
            SelectComboByTag(AudioMicDeviceComboBox, settings.AudioMicDeviceId ?? string.Empty, string.Empty);
            SelectComboByTag(AudioTrackModeComboBox, settings.AudioTrackMode, "separate");
            SelectComboByTag(AudioCodecComboBox, settings.AudioCodec, "aac");
            SelectComboByTag(AudioBitrateComboBox, settings.AudioBitrateKbps.ToString(), "192");

            SelectComboByTag(RateControlComboBox, settings.RateControl, "cqp");
            CqpTextBox.Text = settings.CqpValue.ToString();
            BitrateTextBox.Text = settings.VideoBitrateKbps.ToString();
            MaxBitrateTextBox.Text = settings.MaxBitrateKbps.ToString();
            KeyframeTextBox.Text = settings.KeyframeIntervalSec.ToString();
            SelectComboByTag(PresetComboBox, settings.EncoderPreset, "p5");
            SelectComboByTag(TuningComboBox, settings.NvencTuning, "hq");
            SelectComboByTag(MultipassComboBox, settings.NvencMultipass, "qres");
            SelectComboByTag(ProfileComboBox, settings.NvencProfile, "main");
            LookaheadCheckBox.IsChecked = settings.NvencLookahead;
            AqCheckBox.IsChecked = settings.NvencAdaptiveQuantization;
            BFramesTextBox.Text = settings.NvencBFrames.ToString();
            CustomOptionsTextBox.Text = settings.CustomEncoderOptions ?? string.Empty;

            UpdateRateControlVisibility();
            UpdateAudioControlStates();
        }

        private void UpdateAudioControlStates()
        {
            if (AudioSystemSourceComboBox == null || AudioOutputDeviceComboBox == null)
                return;

            bool audioOn = RecordAudioCheckBox.IsChecked == true;
            string sysSource = GetSelectedTag(AudioSystemSourceComboBox, "app");
            bool hasSys = sysSource != "none";
            bool micOn = RecordMicCheckBox.IsChecked == true;

            AudioSystemSourceComboBox.IsEnabled = audioOn;
            AudioOutputDeviceComboBox.IsEnabled = audioOn && hasSys;
            RecordMicCheckBox.IsEnabled = audioOn;
            AudioMicDeviceComboBox.IsEnabled = audioOn && micOn;
            AudioTrackModeComboBox.IsEnabled = audioOn && hasSys && micOn;
            AudioCodecComboBox.IsEnabled = audioOn && (hasSys || micOn);
            AudioBitrateComboBox.IsEnabled = audioOn && (hasSys || micOn);

            if (AudioOutputHintText != null)
            {
                AudioOutputHintText.Text = sysSource == "app"
                    ? LocalizationService.Get("RecSetAudioHintApp")
                    : LocalizationService.Get("RecSetAudioHintDevice");
            }
        }

        private void AudioOption_Changed(object sender, RoutedEventArgs e)
        {
            UpdateAudioControlStates();
        }

        private void AudioSelection_Changed(object sender, SelectionChangedEventArgs e)
        {
            UpdateAudioControlStates();
        }

        private void RefreshAudioDevicesButton_Click(object sender, RoutedEventArgs e)
        {
            string curOut = GetSelectedTag(AudioOutputDeviceComboBox, string.Empty);
            string curMic = GetSelectedTag(AudioMicDeviceComboBox, string.Empty);
            PopulateAudioDeviceCombos(curOut, curMic);
            UpdateAudioControlStates();
        }

        private void UpdateRateControlVisibility()
        {
            if (CqpInputPanel == null || BitrateInputPanel == null || MaxBitrateInputPanel == null)
                return;

            string rc = GetSelectedTag(RateControlComboBox, "cqp");
            bool isQualityMode = rc == "cqp" || rc == "cq";
            bool isBitrateMode = rc == "cbr" || rc == "vbr";
            bool isVbr = rc == "vbr";

            CqpLabel.Text = rc == "cq"
                ? LocalizationService.Get("RecSetLblCq")
                : LocalizationService.Get("RecSetRcCqp");
            CqpLabel.Visibility = isQualityMode ? Visibility.Visible : Visibility.Collapsed;
            CqpInputPanel.Visibility = isQualityMode ? Visibility.Visible : Visibility.Collapsed;

            BitrateLabel.Visibility = isBitrateMode ? Visibility.Visible : Visibility.Collapsed;
            BitrateInputPanel.Visibility = isBitrateMode ? Visibility.Visible : Visibility.Collapsed;

            MaxBitrateLabel.Visibility = isVbr ? Visibility.Visible : Visibility.Collapsed;
            MaxBitrateInputPanel.Visibility = isVbr ? Visibility.Visible : Visibility.Collapsed;

            // CQP（constqp）時はマルチパス無効のため視覚的に分かりやすくする
            if (MultipassComboBox != null)
                MultipassComboBox.IsEnabled = rc != "cqp";
        }

        private void RateControlComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            UpdateRateControlVisibility();
        }

        private static string GetSelectedTag(ComboBox combo, string fallback)
        {
            var item = combo?.SelectedItem as ComboBoxItem;
            return (item?.Tag as string) ?? fallback;
        }

        private static void SelectComboByTag(ComboBox combo, string tagValue, string fallbackTag)
        {
            foreach (ComboBoxItem item in combo.Items)
            {
                if (string.Equals(item.Tag as string, tagValue, StringComparison.OrdinalIgnoreCase))
                {
                    combo.SelectedItem = item;
                    return;
                }
            }
            foreach (ComboBoxItem item in combo.Items)
            {
                if (string.Equals(item.Tag as string, fallbackTag, StringComparison.OrdinalIgnoreCase))
                {
                    combo.SelectedItem = item;
                    return;
                }
            }
        }

        /// <summary>
        /// 現在のカスタムパス入力を踏まえて FFmpeg と利用可能エンコーダを検出し画面に表示する
        /// </summary>
        private void RefreshFfmpegDetection(bool forceRefresh)
        {
            string custom = (FfmpegPathTextBox.Text ?? string.Empty).Trim();
            string resolved = VideoRecorderService.ResolveFfmpegPath(custom);

            if (string.IsNullOrEmpty(resolved))
            {
                FfmpegStatusTitle.Text = LocalizationService.Get("RecSetFfmpegNotFound");
                FfmpegStatusTitle.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#FFFF6B6B"));
                if (FfmpegStatusDot != null)
                    FfmpegStatusDot.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#FFF85149"));
                FfmpegPathText.Text = LocalizationService.Get("RecSetFfmpegNotFoundHint");
                EncodersText.Text = string.Empty;
                return;
            }

            var encoders = VideoRecorderService.DetectAvailableEncoders(resolved, forceRefresh);
            var priority = new[] { "av1_nvenc", "hevc_nvenc", "h264_nvenc", "libx264" };
            var found = priority.Where(e => encoders.Contains(e)).ToList();
            string autoSelected = VideoRecorderService.SelectEncoder(encoders, "auto");

            FfmpegStatusTitle.Text = LocalizationService.Format("RecSetFfmpegDetected", autoSelected);
            FfmpegStatusTitle.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#FF58D66C"));
            if (FfmpegStatusDot != null)
                FfmpegStatusDot.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#FF3FB950"));
            FfmpegPathText.Text = LocalizationService.Format("RecSetFfmpegPathPrefix", resolved);
            EncodersText.Text = LocalizationService.Format(
                "RecSetEncodersPrefix",
                found.Count > 0 ? string.Join(", ", found) : LocalizationService.Get("RecSetEncodersNone"));
        }

        private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton == MouseButton.Left)
                DragMove();
        }

        private void RefreshFfmpegButton_Click(object sender, RoutedEventArgs e)
        {
            RefreshFfmpegDetection(true);
        }

        private void BrowseRecordingDir_Click(object sender, RoutedEventArgs e)
        {
            string selected = BrowseFolder(GetCurrentOrDefaultDir(RecordingDirTextBox.Text, AppSettings.DefaultRecordingDirectory));
            if (selected != null)
                RecordingDirTextBox.Text = selected;
        }

        private void OpenRecordingDir_Click(object sender, RoutedEventArgs e)
        {
            OpenFolderInExplorer(GetCurrentOrDefaultDir(RecordingDirTextBox.Text, AppSettings.DefaultRecordingDirectory));
        }

        private void BrowseScreenshotDir_Click(object sender, RoutedEventArgs e)
        {
            string selected = BrowseFolder(GetCurrentOrDefaultDir(ScreenshotDirTextBox.Text, AppSettings.DefaultScreenshotDirectory));
            if (selected != null)
                ScreenshotDirTextBox.Text = selected;
        }

        private void OpenScreenshotDir_Click(object sender, RoutedEventArgs e)
        {
            OpenFolderInExplorer(GetCurrentOrDefaultDir(ScreenshotDirTextBox.Text, AppSettings.DefaultScreenshotDirectory));
        }

        private void BrowseFfmpegPath_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = LocalizationService.Get("RecSetDlgFfmpegTitle"),
                Filter = LocalizationService.Get("RecSetDlgFfmpegFilter"),
                CheckFileExists = true
            };
            if (dlg.ShowDialog(this) == true)
            {
                FfmpegPathTextBox.Text = dlg.FileName;
                RefreshFfmpegDetection(true);
            }
        }

        private void ClearFfmpegPath_Click(object sender, RoutedEventArgs e)
        {
            FfmpegPathTextBox.Text = string.Empty;
            RefreshFfmpegDetection(true);
        }

        private void SaveButton_Click(object sender, RoutedEventArgs e)
        {
            int fps = ParseIntOrDefault(GetSelectedTag(FpsComboBox, "60"), 60);
            int cqp = ParseIntOrDefault(CqpTextBox.Text, 20);
            int bitrateKbps = ParseIntOrDefault(BitrateTextBox.Text, 8000);
            int maxBitrateKbps = ParseIntOrDefault(MaxBitrateTextBox.Text, 0);
            int keyframeSec = ParseIntOrDefault(KeyframeTextBox.Text, 0);
            int bFrames = ParseIntOrDefault(BFramesTextBox.Text, 2);
            int audioBitrate = ParseIntOrDefault(GetSelectedTag(AudioBitrateComboBox, "192"), 192);

            AppSettings.Instance.UpdateRecordingSettings(
                recordingDirectory: (RecordingDirTextBox.Text ?? string.Empty).Trim(),
                screenshotDirectory: (ScreenshotDirTextBox.Text ?? string.Empty).Trim(),
                recordingContainer: GetSelectedTag(ContainerComboBox, "mp4"),
                preferredEncoder: GetSelectedTag(EncoderComboBox, "auto"),
                recordingFps: fps,
                customFfmpegPath: (FfmpegPathTextBox.Text ?? string.Empty).Trim(),
                rateControl: GetSelectedTag(RateControlComboBox, "cqp"),
                cqpValue: cqp,
                videoBitrateKbps: bitrateKbps,
                maxBitrateKbps: maxBitrateKbps,
                keyframeIntervalSec: keyframeSec,
                encoderPreset: GetSelectedTag(PresetComboBox, "p5"),
                nvencTuning: GetSelectedTag(TuningComboBox, "hq"),
                nvencMultipass: GetSelectedTag(MultipassComboBox, "qres"),
                nvencProfile: GetSelectedTag(ProfileComboBox, "main"),
                nvencLookahead: LookaheadCheckBox.IsChecked == true,
                nvencAdaptiveQuantization: AqCheckBox.IsChecked == true,
                nvencBFrames: bFrames,
                customEncoderOptions: (CustomOptionsTextBox.Text ?? string.Empty).Trim(),
                recordAudio: RecordAudioCheckBox.IsChecked == true,
                audioSystemSource: GetSelectedTag(AudioSystemSourceComboBox, "app"),
                audioOutputDeviceId: GetSelectedTag(AudioOutputDeviceComboBox, string.Empty),
                recordMicrophone: RecordMicCheckBox.IsChecked == true,
                audioMicDeviceId: GetSelectedTag(AudioMicDeviceComboBox, string.Empty),
                audioTrackMode: GetSelectedTag(AudioTrackModeComboBox, "separate"),
                audioCodec: GetSelectedTag(AudioCodecComboBox, "aac"),
                audioBitrateKbps: audioBitrate);

            Close();
        }

        private void CancelButton_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        private static int ParseIntOrDefault(string text, int defaultValue)
        {
            int val;
            return int.TryParse((text ?? string.Empty).Trim(), out val) ? val : defaultValue;
        }

        private static string GetCurrentOrDefaultDir(string input, string defaultDir)
        {
            return string.IsNullOrWhiteSpace(input)
                ? defaultDir
                : Environment.ExpandEnvironmentVariables(input.Trim());
        }

        private static string BrowseFolder(string initialPath)
        {
            using (var dlg = new Forms.FolderBrowserDialog())
            {
                dlg.Description = LocalizationService.Get("RecSetDlgFolderDesc");
                if (!string.IsNullOrWhiteSpace(initialPath) && Directory.Exists(initialPath))
                    dlg.SelectedPath = initialPath;
                return dlg.ShowDialog() == Forms.DialogResult.OK ? dlg.SelectedPath : null;
            }
        }

        private static void OpenFolderInExplorer(string dir)
        {
            try
            {
                Directory.CreateDirectory(dir);
                Process.Start("explorer.exe", "\"" + dir + "\"");
            }
            catch (Exception ex)
            {
                MessageBox.Show(LocalizationService.Format("RecSetErrOpenFolder", ex.Message), LocalizationService.Get("ErrorDialogTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
    }
}
