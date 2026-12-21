using System;
using System.IO;
using System.Reflection;
using Newtonsoft.Json;

namespace PiP_Tool.Services
{
    /// <summary>
    /// What the launcher does after a PiP window has been launched
    /// (the "PiP選択後のランチャー" startup setting)
    /// </summary>
    public enum LauncherAfterPip
    {
        /// <summary>Minimize to the taskbar and stay resident</summary>
        Minimize,
        /// <summary>Close the launcher completely</summary>
        Close,
        /// <summary>Keep the launcher visible on screen as it is</summary>
        KeepVisible
    }

    /// <summary>
    /// Launcher settings persisted as JSON next to the executable
    /// (pip-tool.settings.json). Values are saved immediately on every change
    /// and read back on the next start. All IO failures are swallowed so the
    /// app always runs with the in-memory defaults
    /// </summary>
    public class AppSettings
    {

        #region public

        /// <summary>
        /// Gets the singleton instance (created on first access)
        /// </summary>
        public static AppSettings Instance => _instance ?? (_instance = new AppSettings());

        /// <summary>
        /// Gets or sets whether the PiP top menu bar starts pinned (always visible)
        /// </summary>
        public bool PinMenuOnStartup { get; private set; }

        /// <summary>
        /// Gets or sets whether the PiP window starts always-on-top
        /// </summary>
        public bool TopmostOnStartup { get; private set; }

        public const double DefaultLauncherWidth = 560.0;
        public const double DefaultLauncherHeight = 660.0;
        public const double MinLauncherWidth = 460.0;
        public const double MaxLauncherWidth = 1600.0;
        public const double MinLauncherHeight = 460.0;
        public const double MaxLauncherHeight = 1400.0;
        public const int DefaultLauncherScalePercent = 100;
        public const int MinLauncherScalePercent = 75;
        public const int MaxLauncherScalePercent = 150;

        /// <summary>
        /// ランチャー画面を常に最前面に固定表示するか（既定 false）
        /// </summary>
        public bool LauncherTopmost { get; private set; }

        /// <summary>
        /// ランチャー画面の論理幅（100% 表示時換算、既定 560）
        /// </summary>
        public double LauncherWidth { get; private set; }

        /// <summary>
        /// ランチャー画面の論理高さ（100% 表示時換算、既定 660）
        /// </summary>
        public double LauncherHeight { get; private set; }

        /// <summary>
        /// ランチャー画面の表示倍率（%、75〜150、既定 100）
        /// </summary>
        public int LauncherScalePercent { get; private set; }

        /// <summary>
        /// UI 表示言語（"auto" = OS 言語自動 / "ja" = 日本語 / "en" = English、既定 "auto"）
        /// </summary>
        public string UiLanguage { get; private set; }

        /// <summary>
        /// 録画中に PiP ウィンドウの周囲へ赤い枠を表示するか（既定 true）
        /// </summary>
        public bool ShowRecordingBorder { get; private set; }

        /// <summary>
        /// Gets or sets what the launcher does after a PiP has been launched:
        /// minimize to the taskbar (stay resident), close completely, or keep
        /// visible on screen
        /// </summary>
        public LauncherAfterPip LauncherAfterPipMode { get; private set; }

        /// <summary>
        /// スクリーンショットの保存先フォルダ（空の場合は既定の Pictures\PiP-Tool を使用）
        /// </summary>
        public string ScreenshotDirectory { get; private set; }

        /// <summary>
        /// 録画ファイルの保存先フォルダ（空の場合は既定の Videos\PiP-Tool を使用）
        /// </summary>
        public string RecordingDirectory { get; private set; }

        /// <summary>
        /// 録画コンテナ拡張子（mkv / mp4、既定 mp4）
        /// </summary>
        public string RecordingContainer { get; private set; }

        /// <summary>
        /// 優先エンコーダ（auto / av1_nvenc / hevc_nvenc / h264_nvenc / libx264）
        /// </summary>
        public string PreferredEncoder { get; private set; }

        /// <summary>
        /// 録画フレームレート（既定 60fps、1〜120 の範囲）
        /// </summary>
        public int RecordingFps { get; private set; }

        /// <summary>
        /// カスタム ffmpeg.exe のフルパス（空の場合は自動探索）
        /// </summary>
        public string CustomFfmpegPath { get; private set; }

        /// <summary>
        /// レート制御（cqp / cq / cbr / vbr、既定 cqp）
        /// </summary>
        public string RateControl { get; private set; }

        /// <summary>
        /// 定数QP (CQP) / 品質値（0〜51、小さいほど高画質、既定 20）
        /// </summary>
        public int CqpValue { get; private set; }

        /// <summary>
        /// ビットレート kbps（CBR / VBR 時に使用、500〜200000、既定 8000）
        /// </summary>
        public int VideoBitrateKbps { get; private set; }

        /// <summary>
        /// 最大ビットレート kbps（VBR 時に使用、0 = 自動/無制限、既定 0）
        /// </summary>
        public int MaxBitrateKbps { get; private set; }

        /// <summary>
        /// キーフレーム間隔（秒、0 = 自動、0〜60、既定 0）
        /// </summary>
        public int KeyframeIntervalSec { get; private set; }

        /// <summary>
        /// エンコーダプリセット（p1〜p7、既定 p5）
        /// </summary>
        public string EncoderPreset { get; private set; }

        /// <summary>
        /// NVENC チューニング（hq / ll / ull、既定 hq）
        /// </summary>
        public string NvencTuning { get; private set; }

        /// <summary>
        /// NVENC マルチパスモード（disabled / qres / fullres、既定 qres）
        /// </summary>
        public string NvencMultipass { get; private set; }

        /// <summary>
        /// プロファイル（auto / main / high / main10、既定 main）
        /// </summary>
        public string NvencProfile { get; private set; }

        /// <summary>
        /// Look-ahead を有効にするか（既定 false）
        /// </summary>
        public bool NvencLookahead { get; private set; }

        /// <summary>
        /// 適応量子化 (Spatial AQ) を有効にするか（既定 true）
        /// </summary>
        public bool NvencAdaptiveQuantization { get; private set; }

        /// <summary>
        /// Bフレーム数（0〜4、既定 2）
        /// </summary>
        public int NvencBFrames { get; private set; }

        /// <summary>
        /// カスタムエンコーダオプション（FFmpeg 追加引数、既定 空）
        /// </summary>
        public string CustomEncoderOptions { get; private set; }

        /// <summary>
        /// 音声を録音するか（既定 true）
        /// </summary>
        public bool RecordAudio { get; private set; }

        /// <summary>
        /// システム音声ソース（app = 対象アプリのみ / device = 出力デバイスを指定 / none = なし、既定 app）
        /// </summary>
        public string AudioSystemSource { get; private set; }

        /// <summary>
        /// 出力デバイス ID（空欄 = Windows 既定の出力デバイス）
        /// </summary>
        public string AudioOutputDeviceId { get; private set; }

        /// <summary>
        /// マイク音声も録音するか（既定 false）
        /// </summary>
        public bool RecordMicrophone { get; private set; }

        /// <summary>
        /// マイクデバイス ID（空欄 = Windows 既定のマイク）
        /// </summary>
        public string AudioMicDeviceId { get; private set; }

        /// <summary>
        /// マルチトラック構成（separate = 2トラック分離 / mix = 1トラックにミックス、既定 separate）
        /// </summary>
        public string AudioTrackMode { get; private set; }

        /// <summary>
        /// 音声コーデック（aac / opus、既定 aac）
        /// </summary>
        public string AudioCodec { get; private set; }

        /// <summary>
        /// 音声ビットレート kbps（64〜512、既定 192）
        /// </summary>
        public int AudioBitrateKbps { get; private set; }

        /// <summary>
        /// 既定のスクリーンショット保存先（%USERPROFILE%\Pictures\PiP-Tool）
        /// </summary>
        public static string DefaultScreenshotDirectory =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "PiP-Tool");

        /// <summary>
        /// 既定の録画保存先（%USERPROFILE%\Videos\PiP-Tool）
        /// </summary>
        public static string DefaultRecordingDirectory =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "PiP-Tool");

        /// <summary>
        /// 実際に使用するスクリーンショット保存先フォルダを返す
        /// </summary>
        public string GetEffectiveScreenshotDirectory()
        {
            return string.IsNullOrWhiteSpace(ScreenshotDirectory)
                ? DefaultScreenshotDirectory
                : Environment.ExpandEnvironmentVariables(ScreenshotDirectory.Trim());
        }

        /// <summary>
        /// 実際に使用する録画保存先フォルダを返す
        /// </summary>
        public string GetEffectiveRecordingDirectory()
        {
            return string.IsNullOrWhiteSpace(RecordingDirectory)
                ? DefaultRecordingDirectory
                : Environment.ExpandEnvironmentVariables(RecordingDirectory.Trim());
        }

        /// <summary>
        /// Full path of the settings file (next to the executable)
        /// </summary>
        public static string SettingsPath
        {
            get
            {
                var dir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
                return Path.Combine(dir ?? string.Empty, "pip-tool.settings.json");
            }
        }

        /// <summary>
        /// Changes <see cref="PinMenuOnStartup"/> and saves
        /// </summary>
        /// <param name="value">New value</param>
        public void SetPinMenuOnStartup(bool value)
        {
            PinMenuOnStartup = value;
            Save();
        }

        /// <summary>
        /// Changes <see cref="TopmostOnStartup"/> and saves
        /// </summary>
        /// <param name="value">New value</param>
        public void SetTopmostOnStartup(bool value)
        {
            TopmostOnStartup = value;
            Save();
        }

        /// <summary>
        /// ランチャー画面の常に最前面表示設定を変更して保存する
        /// </summary>
        /// <param name="value">新しい設定値</param>
        public void SetLauncherTopmost(bool value)
        {
            LauncherTopmost = value;
            Save();
        }

        /// <summary>
        /// ランチャー画面の論理サイズ（100% 換算）を変更して保存する
        /// </summary>
        public void SetLauncherSize(double width, double height)
        {
            LauncherWidth = ClampDouble(width, MinLauncherWidth, MaxLauncherWidth, DefaultLauncherWidth);
            LauncherHeight = ClampDouble(height, MinLauncherHeight, MaxLauncherHeight, DefaultLauncherHeight);
            Save();
        }

        /// <summary>
        /// ランチャー画面の表示倍率（%）を変更して保存する
        /// </summary>
        public void SetLauncherScalePercent(int percent)
        {
            LauncherScalePercent = ClampInt(percent, MinLauncherScalePercent, MaxLauncherScalePercent);
            Save();
        }

        /// <summary>
        /// ランチャー画面のサイズと表示倍率をデフォルト（560×660 / 100%）に戻して保存する
        /// </summary>
        public void ResetLauncherLayout()
        {
            LauncherWidth = DefaultLauncherWidth;
            LauncherHeight = DefaultLauncherHeight;
            LauncherScalePercent = DefaultLauncherScalePercent;
            Save();
        }

        /// <summary>
        /// UI 表示言語（"auto" / "ja" / "en"）を変更して保存する
        /// </summary>
        public void SetUiLanguage(string language)
        {
            UiLanguage = NormalizeUiLanguage(language);
            Save();
        }

        /// <summary>
        /// 録画中に PiP ウィンドウ周囲へ赤い枠を表示するかを変更して保存する
        /// </summary>
        public void SetShowRecordingBorder(bool value)
        {
            ShowRecordingBorder = value;
            Save();
        }

        /// <summary>
        /// Changes <see cref="LauncherAfterPipMode"/> and saves
        /// </summary>
        /// <param name="value">New value</param>
        public void SetLauncherAfterPipMode(LauncherAfterPip value)
        {
            // an explicit user choice: from now on the tri-state value is
            // written to (and read back from) the settings file
            _launcherChoiceExplicit = true;
            LauncherAfterPipMode = value;
            Save();
        }

        /// <summary>
        /// スクリーンショット保存先を変更して保存する
        /// </summary>
        public void SetScreenshotDirectory(string path)
        {
            ScreenshotDirectory = path ?? string.Empty;
            Save();
        }

        /// <summary>
        /// 録画保存先を変更して保存する
        /// </summary>
        public void SetRecordingDirectory(string path)
        {
            RecordingDirectory = path ?? string.Empty;
            Save();
        }

        /// <summary>
        /// 録画コンテナ拡張子を変更して保存する（mkv / mp4）
        /// </summary>
        public void SetRecordingContainer(string container)
        {
            RecordingContainer = NormalizeContainer(container);
            Save();
        }

        /// <summary>
        /// 優先エンコーダを変更して保存する
        /// </summary>
        public void SetPreferredEncoder(string encoder)
        {
            PreferredEncoder = NormalizeEncoder(encoder);
            Save();
        }

        /// <summary>
        /// 録画 FPS を変更して保存する
        /// </summary>
        public void SetRecordingFps(int fps)
        {
            RecordingFps = ClampInt(fps, 1, 120);
            Save();
        }

        /// <summary>
        /// カスタム ffmpeg.exe パスを変更して保存する
        /// </summary>
        public void SetCustomFfmpegPath(string path)
        {
            CustomFfmpegPath = path ?? string.Empty;
            Save();
        }

        /// <summary>
        /// 録画・エンコーダ・音声設定を一括更新して 1 回だけディスク保存する
        /// </summary>
        public void UpdateRecordingSettings(
            string recordingDirectory,
            string screenshotDirectory,
            string recordingContainer,
            string preferredEncoder,
            int recordingFps,
            string customFfmpegPath,
            string rateControl,
            int cqpValue,
            int videoBitrateKbps,
            int maxBitrateKbps,
            int keyframeIntervalSec,
            string encoderPreset,
            string nvencTuning,
            string nvencMultipass,
            string nvencProfile,
            bool nvencLookahead,
            bool nvencAdaptiveQuantization,
            int nvencBFrames,
            string customEncoderOptions,
            bool recordAudio = true,
            string audioSystemSource = "app",
            string audioOutputDeviceId = "",
            bool recordMicrophone = false,
            string audioMicDeviceId = "",
            string audioTrackMode = "separate",
            string audioCodec = "aac",
            int audioBitrateKbps = 192)
        {
            RecordingDirectory = recordingDirectory ?? string.Empty;
            ScreenshotDirectory = screenshotDirectory ?? string.Empty;
            RecordingContainer = NormalizeContainer(recordingContainer);
            PreferredEncoder = NormalizeEncoder(preferredEncoder);
            RecordingFps = ClampInt(recordingFps, 1, 120);
            CustomFfmpegPath = customFfmpegPath ?? string.Empty;
            RateControl = NormalizeRateControl(rateControl);
            CqpValue = ClampInt(cqpValue, 0, 51);
            VideoBitrateKbps = ClampInt(videoBitrateKbps, 500, 200000);
            MaxBitrateKbps = ClampInt(maxBitrateKbps, 0, 300000);
            KeyframeIntervalSec = ClampInt(keyframeIntervalSec, 0, 60);
            EncoderPreset = NormalizePreset(encoderPreset);
            NvencTuning = NormalizeTuning(nvencTuning);
            NvencMultipass = NormalizeMultipass(nvencMultipass);
            NvencProfile = NormalizeProfile(nvencProfile);
            NvencLookahead = nvencLookahead;
            NvencAdaptiveQuantization = nvencAdaptiveQuantization;
            NvencBFrames = ClampInt(nvencBFrames, 0, 4);
            CustomEncoderOptions = (customEncoderOptions ?? string.Empty).Trim();
            RecordAudio = recordAudio;
            AudioSystemSource = NormalizeAudioSystemSource(audioSystemSource);
            AudioOutputDeviceId = audioOutputDeviceId ?? string.Empty;
            RecordMicrophone = recordMicrophone;
            AudioMicDeviceId = audioMicDeviceId ?? string.Empty;
            AudioTrackMode = NormalizeAudioTrackMode(audioTrackMode);
            AudioCodec = NormalizeAudioCodec(audioCodec);
            AudioBitrateKbps = ClampInt(audioBitrateKbps, 64, 512);
            Save();
        }

        #endregion

        #region private

        private static AppSettings _instance;

        /// <summary>
        /// Tracks whether the user explicitly picked the launcher-after-PiP
        /// mode; only then is the tri-state value written to the settings
        /// file (and only then is a stored value honored on the next start)
        /// </summary>
        private bool _launcherChoiceExplicit;

        /// <summary>
        /// Constructor: loads the settings file (or writes the defaults)
        /// </summary>
        private AppSettings()
        {
            // defaults
            PinMenuOnStartup = false;
            TopmostOnStartup = true;
            LauncherTopmost = false;
            LauncherWidth = DefaultLauncherWidth;
            LauncherHeight = DefaultLauncherHeight;
            LauncherScalePercent = DefaultLauncherScalePercent;
            UiLanguage = "auto";
            ShowRecordingBorder = true;
            // the launcher stays visible after a PiP launch unless the user
            // explicitly picked a different behavior
            LauncherAfterPipMode = LauncherAfterPip.KeepVisible;
            ScreenshotDirectory = string.Empty;
            RecordingDirectory = string.Empty;
            RecordingContainer = "mp4";
            PreferredEncoder = "auto";
            RecordingFps = 60;
            CustomFfmpegPath = string.Empty;
            RateControl = "cqp";
            CqpValue = 20;
            VideoBitrateKbps = 8000;
            MaxBitrateKbps = 0;
            KeyframeIntervalSec = 0;
            EncoderPreset = "p5";
            NvencTuning = "hq";
            NvencMultipass = "qres";
            NvencProfile = "main";
            NvencLookahead = false;
            NvencAdaptiveQuantization = true;
            NvencBFrames = 2;
            CustomEncoderOptions = string.Empty;
            RecordAudio = true;
            AudioSystemSource = "app";
            AudioOutputDeviceId = string.Empty;
            RecordMicrophone = false;
            AudioMicDeviceId = string.Empty;
            AudioTrackMode = "separate";
            AudioCodec = "aac";
            AudioBitrateKbps = 192;
            Load();
        }

        /// <summary>
        /// Reads the JSON file; on any problem the defaults are kept
        /// </summary>
        private void Load()
        {
            try
            {
                var path = SettingsPath;
                if (!File.Exists(path))
                {
                    Save();
                    return;
                }
                var dto = JsonConvert.DeserializeObject<SettingsDto>(File.ReadAllText(path));
                if (dto == null)
                    return;
                PinMenuOnStartup = dto.PinMenuOnStartup;
                TopmostOnStartup = dto.TopmostOnStartup;
                LauncherTopmost = dto.LauncherTopmost ?? false;
                LauncherWidth = dto.LauncherWidth.HasValue
                    ? ClampDouble(dto.LauncherWidth.Value, MinLauncherWidth, MaxLauncherWidth, DefaultLauncherWidth)
                    : DefaultLauncherWidth;
                LauncherHeight = dto.LauncherHeight.HasValue
                    ? ClampDouble(dto.LauncherHeight.Value, MinLauncherHeight, MaxLauncherHeight, DefaultLauncherHeight)
                    : DefaultLauncherHeight;
                LauncherScalePercent = dto.LauncherScalePercent.HasValue
                    ? ClampInt(dto.LauncherScalePercent.Value, MinLauncherScalePercent, MaxLauncherScalePercent)
                    : DefaultLauncherScalePercent;
                UiLanguage = NormalizeUiLanguage(dto.UiLanguage);
                ShowRecordingBorder = dto.ShowRecordingBorder ?? true;
                // the tri-state launcher mode only counts when the user
                // explicitly picked it (explicit flag set in the file); a
                // file without an explicit choice - first start, default
                // state, or written by an older build - keeps the
                // KeepVisible default
                if (dto.LauncherAfterPipExplicit && dto.LauncherAfterPipMode.HasValue)
                {
                    LauncherAfterPipMode = dto.LauncherAfterPipMode.Value;
                    _launcherChoiceExplicit = true;
                }
                else
                {
                    LauncherAfterPipMode = LauncherAfterPip.KeepVisible;
                }

                // キャプチャ・録画設定（既存 JSON に項目がない場合は既定値を維持）
                ScreenshotDirectory = dto.ScreenshotDirectory ?? string.Empty;
                RecordingDirectory = dto.RecordingDirectory ?? string.Empty;
                RecordingContainer = NormalizeContainer(dto.RecordingContainer);
                PreferredEncoder = NormalizeEncoder(dto.PreferredEncoder);
                RecordingFps = dto.RecordingFps.HasValue ? ClampInt(dto.RecordingFps.Value, 1, 120) : 60;
                CustomFfmpegPath = dto.CustomFfmpegPath ?? string.Empty;
                RateControl = NormalizeRateControl(dto.RateControl);
                CqpValue = dto.CqpValue.HasValue ? ClampInt(dto.CqpValue.Value, 0, 51) : 20;
                VideoBitrateKbps = dto.VideoBitrateKbps.HasValue ? ClampInt(dto.VideoBitrateKbps.Value, 500, 200000) : 8000;
                MaxBitrateKbps = dto.MaxBitrateKbps.HasValue ? ClampInt(dto.MaxBitrateKbps.Value, 0, 300000) : 0;
                KeyframeIntervalSec = dto.KeyframeIntervalSec.HasValue ? ClampInt(dto.KeyframeIntervalSec.Value, 0, 60) : 0;
                EncoderPreset = NormalizePreset(dto.EncoderPreset);
                NvencTuning = NormalizeTuning(dto.NvencTuning);
                NvencMultipass = NormalizeMultipass(dto.NvencMultipass);
                NvencProfile = NormalizeProfile(dto.NvencProfile);
                NvencLookahead = dto.NvencLookahead ?? false;
                NvencAdaptiveQuantization = dto.NvencAdaptiveQuantization ?? true;
                NvencBFrames = dto.NvencBFrames.HasValue ? ClampInt(dto.NvencBFrames.Value, 0, 4) : 2;
                CustomEncoderOptions = (dto.CustomEncoderOptions ?? string.Empty).Trim();
                RecordAudio = dto.RecordAudio ?? true;
                AudioSystemSource = NormalizeAudioSystemSource(dto.AudioSystemSource);
                AudioOutputDeviceId = dto.AudioOutputDeviceId ?? string.Empty;
                RecordMicrophone = dto.RecordMicrophone ?? false;
                AudioMicDeviceId = dto.AudioMicDeviceId ?? string.Empty;
                AudioTrackMode = NormalizeAudioTrackMode(dto.AudioTrackMode);
                AudioCodec = NormalizeAudioCodec(dto.AudioCodec);
                AudioBitrateKbps = dto.AudioBitrateKbps.HasValue ? ClampInt(dto.AudioBitrateKbps.Value, 64, 512) : 192;
            }
            catch (Exception)
            {
                // keep defaults
            }
        }

        /// <summary>
        /// Writes the JSON file; failures are ignored (defaults stay in memory)
        /// </summary>
        private void Save()
        {
            try
            {
                var dto = new SettingsDto
                {
                    PinMenuOnStartup = PinMenuOnStartup,
                    TopmostOnStartup = TopmostOnStartup,
                    LauncherTopmost = LauncherTopmost,
                    LauncherWidth = ClampDouble(LauncherWidth, MinLauncherWidth, MaxLauncherWidth, DefaultLauncherWidth),
                    LauncherHeight = ClampDouble(LauncherHeight, MinLauncherHeight, MaxLauncherHeight, DefaultLauncherHeight),
                    LauncherScalePercent = ClampInt(LauncherScalePercent, MinLauncherScalePercent, MaxLauncherScalePercent),
                    UiLanguage = NormalizeUiLanguage(UiLanguage),
                    ShowRecordingBorder = ShowRecordingBorder,
                    // legacy field kept in sync for older builds reading the file
                    MinimizeLauncherAfterPip = LauncherAfterPipMode == LauncherAfterPip.Minimize,
                    // the tri-state value is only written once the user
                    // explicitly picked it; the default state stays out of
                    // the file (null + no explicit flag)
                    LauncherAfterPipExplicit = _launcherChoiceExplicit,
                    LauncherAfterPipMode = _launcherChoiceExplicit ? LauncherAfterPipMode : (LauncherAfterPip?)null,
                    ScreenshotDirectory = ScreenshotDirectory ?? string.Empty,
                    RecordingDirectory = RecordingDirectory ?? string.Empty,
                    RecordingContainer = NormalizeContainer(RecordingContainer),
                    PreferredEncoder = NormalizeEncoder(PreferredEncoder),
                    RecordingFps = ClampInt(RecordingFps, 1, 120),
                    CustomFfmpegPath = CustomFfmpegPath ?? string.Empty,
                    RateControl = NormalizeRateControl(RateControl),
                    CqpValue = ClampInt(CqpValue, 0, 51),
                    VideoBitrateKbps = ClampInt(VideoBitrateKbps, 500, 200000),
                    MaxBitrateKbps = ClampInt(MaxBitrateKbps, 0, 300000),
                    KeyframeIntervalSec = ClampInt(KeyframeIntervalSec, 0, 60),
                    EncoderPreset = NormalizePreset(EncoderPreset),
                    NvencTuning = NormalizeTuning(NvencTuning),
                    NvencMultipass = NormalizeMultipass(NvencMultipass),
                    NvencProfile = NormalizeProfile(NvencProfile),
                    NvencLookahead = NvencLookahead,
                    NvencAdaptiveQuantization = NvencAdaptiveQuantization,
                    NvencBFrames = ClampInt(NvencBFrames, 0, 4),
                    CustomEncoderOptions = (CustomEncoderOptions ?? string.Empty).Trim(),
                    RecordAudio = RecordAudio,
                    AudioSystemSource = NormalizeAudioSystemSource(AudioSystemSource),
                    AudioOutputDeviceId = AudioOutputDeviceId ?? string.Empty,
                    RecordMicrophone = RecordMicrophone,
                    AudioMicDeviceId = AudioMicDeviceId ?? string.Empty,
                    AudioTrackMode = NormalizeAudioTrackMode(AudioTrackMode),
                    AudioCodec = NormalizeAudioCodec(AudioCodec),
                    AudioBitrateKbps = ClampInt(AudioBitrateKbps, 64, 512)
                };
                File.WriteAllText(SettingsPath, JsonConvert.SerializeObject(dto, Formatting.Indented));
            }
            catch (Exception)
            {
                // ignore: settings simply do not persist
            }
        }

        private static string NormalizeEncoder(string encoder)
        {
            if (string.IsNullOrWhiteSpace(encoder))
                return "auto";
            switch (encoder.Trim().ToLowerInvariant())
            {
                case "auto":
                case "av1_nvenc":
                case "hevc_nvenc":
                case "h264_nvenc":
                case "libx264":
                    return encoder.Trim().ToLowerInvariant();
                default:
                    return "auto";
            }
        }

        private static string NormalizeContainer(string container)
        {
            if (string.IsNullOrWhiteSpace(container))
                return "mp4";
            switch (container.Trim().TrimStart('.').ToLowerInvariant())
            {
                case "mkv":
                    return "mkv";
                case "mp4":
                default:
                    return "mp4";
            }
        }

        private static string NormalizeRateControl(string rateControl)
        {
            if (string.IsNullOrWhiteSpace(rateControl))
                return "cqp";
            switch (rateControl.Trim().ToLowerInvariant())
            {
                case "cqp":
                case "cq":
                case "cbr":
                case "vbr":
                    return rateControl.Trim().ToLowerInvariant();
                default:
                    return "cqp";
            }
        }

        private static string NormalizePreset(string preset)
        {
            if (string.IsNullOrWhiteSpace(preset))
                return "p5";
            switch (preset.Trim().ToLowerInvariant())
            {
                case "p1":
                case "p2":
                case "p3":
                case "p4":
                case "p5":
                case "p6":
                case "p7":
                    return preset.Trim().ToLowerInvariant();
                default:
                    return "p5";
            }
        }

        private static string NormalizeTuning(string tuning)
        {
            if (string.IsNullOrWhiteSpace(tuning))
                return "hq";
            switch (tuning.Trim().ToLowerInvariant())
            {
                case "hq":
                case "ll":
                case "ull":
                    return tuning.Trim().ToLowerInvariant();
                default:
                    return "hq";
            }
        }

        private static string NormalizeMultipass(string multipass)
        {
            if (string.IsNullOrWhiteSpace(multipass))
                return "qres";
            switch (multipass.Trim().ToLowerInvariant())
            {
                case "disabled":
                case "qres":
                case "fullres":
                    return multipass.Trim().ToLowerInvariant();
                default:
                    return "qres";
            }
        }

        private static string NormalizeProfile(string profile)
        {
            if (string.IsNullOrWhiteSpace(profile))
                return "main";
            switch (profile.Trim().ToLowerInvariant())
            {
                case "auto":
                case "main":
                case "high":
                case "main10":
                    return profile.Trim().ToLowerInvariant();
                default:
                    return "main";
            }
        }

        private static string NormalizeAudioSystemSource(string source)
        {
            if (string.IsNullOrWhiteSpace(source))
                return "app";
            switch (source.Trim().ToLowerInvariant())
            {
                case "app":
                case "device":
                case "none":
                    return source.Trim().ToLowerInvariant();
                default:
                    return "app";
            }
        }

        private static string NormalizeAudioTrackMode(string mode)
        {
            if (string.IsNullOrWhiteSpace(mode))
                return "separate";
            switch (mode.Trim().ToLowerInvariant())
            {
                case "mix":
                    return "mix";
                case "separate":
                default:
                    return "separate";
            }
        }

        private static string NormalizeAudioCodec(string codec)
        {
            if (string.IsNullOrWhiteSpace(codec))
                return "aac";
            switch (codec.Trim().ToLowerInvariant())
            {
                case "opus":
                    return "opus";
                case "aac":
                default:
                    return "aac";
            }
        }

        private static string NormalizeUiLanguage(string lang)
        {
            if (string.IsNullOrWhiteSpace(lang))
                return "auto";
            switch (lang.Trim().ToLowerInvariant())
            {
                case "ja":
                    return "ja";
                case "en":
                    return "en";
                case "auto":
                default:
                    return "auto";
            }
        }

        private static int ClampInt(int value, int min, int max)
        {
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }

        private static double ClampDouble(double value, double min, double max, double fallback)
        {
            if (double.IsNaN(value) || double.IsInfinity(value)) return fallback;
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }

        /// <summary>
        /// JSON contract of the settings file
        /// </summary>
        private class SettingsDto
        {
            public bool PinMenuOnStartup { get; set; }
            public bool TopmostOnStartup { get; set; }
            public bool? LauncherTopmost { get; set; }
            public double? LauncherWidth { get; set; }
            public double? LauncherHeight { get; set; }
            public int? LauncherScalePercent { get; set; }
            public string UiLanguage { get; set; }
            public bool? ShowRecordingBorder { get; set; }

            /// <summary>
            /// Legacy two-state field (true = minimize). Still written for
            /// older builds; read only as a migration fallback
            /// </summary>
            public bool MinimizeLauncherAfterPip { get; set; }

            /// <summary>
            /// Tri-state launcher-after-PiP setting; null until the user
            /// explicitly picks a mode (the default state stays out of the
            /// file)
            /// </summary>
            public LauncherAfterPip? LauncherAfterPipMode { get; set; }

            /// <summary>
            /// True once the user explicitly picked a launcher-after-PiP
            /// mode; false or missing (older files) means the KeepVisible
            /// default wins on the next start
            /// </summary>
            public bool LauncherAfterPipExplicit { get; set; }

            public string ScreenshotDirectory { get; set; }
            public string RecordingDirectory { get; set; }
            public string RecordingContainer { get; set; }
            public string PreferredEncoder { get; set; }
            public int? RecordingFps { get; set; }
            public string CustomFfmpegPath { get; set; }
            public string RateControl { get; set; }
            public int? CqpValue { get; set; }
            public int? VideoBitrateKbps { get; set; }
            public int? MaxBitrateKbps { get; set; }
            public int? KeyframeIntervalSec { get; set; }
            public string EncoderPreset { get; set; }
            public string NvencTuning { get; set; }
            public string NvencMultipass { get; set; }
            public string NvencProfile { get; set; }
            public bool? NvencLookahead { get; set; }
            public bool? NvencAdaptiveQuantization { get; set; }
            public int? NvencBFrames { get; set; }
            public string CustomEncoderOptions { get; set; }
            public bool? RecordAudio { get; set; }
            public string AudioSystemSource { get; set; }
            public string AudioOutputDeviceId { get; set; }
            public bool? RecordMicrophone { get; set; }
            public string AudioMicDeviceId { get; set; }
            public string AudioTrackMode { get; set; }
            public string AudioCodec { get; set; }
            public int? AudioBitrateKbps { get; set; }
        }

        #endregion

    }
}
