using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using PiP_Tool.Shared;

namespace PiP_Tool.Services
{
    /// <summary>
    /// 録画開始結果
    /// </summary>
    public sealed class RecordingStartResult
    {
        public bool Success { get; set; }
        public string OutputPath { get; set; }
        public string SelectedEncoder { get; set; }
        public string FfmpegPath { get; set; }
        public string ErrorMessage { get; set; }
    }

    /// <summary>
    /// 録画停止結果
    /// </summary>
    public sealed class RecordingStopResult
    {
        public bool Success { get; set; }
        public string OutputPath { get; set; }
        public long FramesWritten { get; set; }
        public long FileSizeBytes { get; set; }
        public string ErrorMessage { get; set; }
    }

    /// <summary>
    /// FFmpeg パイプ連携による MP4 録画サービス（映像のみ・CFR・NVENC / AV1 自動選択対応）。
    /// - FFmpeg の自動探索（カスタムパス → exe 同階層 → 環境変数 PATH）
    /// - 利用可能エンコーダの自動判定と優先フォールバック（av1_nvenc → hevc_nvenc → h264_nvenc → libx264）
    /// - 奇数解像度・極小サイズを安全に吸収する pad ビデオフィルタ
    /// - stderr 非同期読み捨てによるデッドロック防止と、stdin クローズ＋終了待機による安全な moov atom 書き出し
    /// </summary>
    public sealed class VideoRecorderService : IDisposable
    {
        [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
        private static extern uint TimeBeginPeriod(uint uPeriod);

        [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
        private static extern uint TimeEndPeriod(uint uPeriod);

        private static readonly string[] EncoderPriority =
        {
            "av1_nvenc",
            "hevc_nvenc",
            "h264_nvenc",
            "libx264"
        };

        private static readonly object EncoderCacheLock = new object();
        private static string _cachedFfmpegPath;
        private static HashSet<string> _cachedEncoders;
        private static readonly Dictionary<string, bool> _verifiedEncoderCache = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        private readonly object _stateLock = new object();
        private Process _ffmpegProcess;
        private Thread _recordThread;
        private readonly List<AudioPipeRecorder> _audioPipes = new List<AudioPipeRecorder>();
        private volatile bool _isRecording;
        private volatile bool _stopRequested;
        private bool _disposed;

        private string _currentOutputPath;
        private string _currentEncoder;
        private long _framesWritten;
        private readonly Queue<string> _stderrTail = new Queue<string>();
        private readonly object _stderrLock = new object();

        /// <summary>
        /// 録画が現在進行中かどうか
        /// </summary>
        public bool IsRecording => _isRecording;

        /// <summary>
        /// 現在の録画出力ファイルパス
        /// </summary>
        public string CurrentOutputPath => _currentOutputPath;

        /// <summary>
        /// 使用中のエンコーダ名
        /// </summary>
        public string CurrentEncoder => _currentEncoder;

        /// <summary>
        /// 録画中に予期せぬエラーで停止した場合に発火するイベント
        /// </summary>
        public event EventHandler<string> RecordingFailed;

        /// <summary>
        /// FFmpeg 実行ファイルパスを優先順に探索する。
        /// 1. AppSettings.CustomFfmpegPath
        /// 2. 実行ファイルと同じフォルダ内の ffmpeg.exe
        /// 3. 環境変数 PATH 上の ffmpeg.exe
        /// </summary>
        public static string ResolveFfmpegPath(string customPathOverride = null)
        {
            string custom = customPathOverride ?? AppSettings.Instance.CustomFfmpegPath;
            if (!string.IsNullOrWhiteSpace(custom))
            {
                string expanded = Environment.ExpandEnvironmentVariables(custom.Trim().Trim('"'));
                if (File.Exists(expanded))
                    return expanded;
            }

            // 実行ファイル横の ffmpeg.exe
            string exeDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            if (!string.IsNullOrEmpty(exeDir))
            {
                string localFfmpeg = Path.Combine(exeDir, "ffmpeg.exe");
                if (File.Exists(localFfmpeg))
                    return localFfmpeg;
            }

            // 環境変数 PATH（Process / User / Machine すべて）から探索
            // エクスプローラー起動等で古い Process PATH が引き継がれていても確実に検出する
            var pathSources = new[]
            {
                Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Process),
                Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User),
                Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine)
            };
            var visitedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var pathEnv in pathSources)
            {
                if (string.IsNullOrEmpty(pathEnv))
                    continue;
                foreach (var rawEntry in pathEnv.Split(Path.PathSeparator))
                {
                    if (string.IsNullOrWhiteSpace(rawEntry))
                        continue;
                    try
                    {
                        string dir = Environment.ExpandEnvironmentVariables(rawEntry.Trim().Trim('"'));
                        if (!visitedDirs.Add(dir))
                            continue;
                        string candidate = Path.Combine(dir, "ffmpeg.exe");
                        if (File.Exists(candidate))
                            return candidate;
                    }
                    catch (Exception)
                    {
                        // 不正な PATH エントリは無視
                    }
                }
            }

            return null;
        }

        /// <summary>
        /// 指定した ffmpeg.exe で利用可能なエンコーダ集合を検出する（パス単位でキャッシュ）
        /// </summary>
        public static HashSet<string> DetectAvailableEncoders(string ffmpegPath, bool forceRefresh = false)
        {
            if (string.IsNullOrWhiteSpace(ffmpegPath) || !File.Exists(ffmpegPath))
                return new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            lock (EncoderCacheLock)
            {
                if (!forceRefresh && _cachedEncoders != null
                    && string.Equals(_cachedFfmpegPath, ffmpegPath, StringComparison.OrdinalIgnoreCase))
                {
                    return new HashSet<string>(_cachedEncoders, StringComparer.OrdinalIgnoreCase);
                }
            }

            var detected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = ffmpegPath,
                    Arguments = "-hide_banner -encoders",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8
                };

                using (var proc = Process.Start(psi))
                {
                    if (proc != null)
                    {
                        // stderr は非同期読み捨てしてデッドロックを防止
                        proc.ErrorDataReceived += (s, e) => { };
                        proc.BeginErrorReadLine();

                        string stdout = proc.StandardOutput.ReadToEnd();
                        proc.WaitForExit(5000);

                        // 例: " V....D av1_nvenc            NVIDIA NVENC av1 encoder (codec av1)"
                        var regex = new Regex(@"^\s*V[A-Z\.]{5}\s+([a-zA-Z0-9_]+)\s+", RegexOptions.Multiline);
                        foreach (Match m in regex.Matches(stdout))
                        {
                            detected.Add(m.Groups[1].Value);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Instance.Warn("FFmpeg エンコーダ一覧の取得に失敗しました: " + ex.Message);
            }

            lock (EncoderCacheLock)
            {
                _cachedFfmpegPath = ffmpegPath;
                _cachedEncoders = detected;
            }

            return new HashSet<string>(detected, StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 設定と利用可能エンコーダ一覧から実際に使用するエンコーダを決定する
        /// </summary>
        public static string SelectEncoder(HashSet<string> availableEncoders, string preferredSetting = null)
        {
            string pref = string.IsNullOrWhiteSpace(preferredSetting)
                ? AppSettings.Instance.PreferredEncoder
                : preferredSetting.Trim().ToLowerInvariant();

            if (!string.Equals(pref, "auto", StringComparison.OrdinalIgnoreCase))
            {
                if (availableEncoders != null && availableEncoders.Contains(pref))
                    return pref;

                Logger.Instance.Warn("指定されたエンコーダ '" + pref + "' は利用できないため、自動フォールバックします。");
            }

            if (availableEncoders != null)
            {
                foreach (var enc in EncoderPriority)
                {
                    if (availableEncoders.Contains(enc))
                        return enc;
                }
            }

            return "libx264";
        }

        /// <summary>
        /// 奇数解像度・NVENC 最小解像度制約の吸収と、文字滲みを抑える高品質 BT.709 変換フィルタを構築する
        /// </summary>
        public static string BuildVideoFilter(string encoder, int inputWidth, int inputHeight)
        {
            bool isNvenc = encoder != null && encoder.EndsWith("_nvenc", StringComparison.OrdinalIgnoreCase);
            // NVENC（特に AV1/HEVC）は最小解像度制約があるため、極小サイズ時は安全下限まで黒パディングする
            // 通常サイズ（256x128 以上の偶数）では余白は一切追加されない
            int minW = isNvenc ? 256 : 16;
            int minH = isNvenc ? 128 : 16;

            int targetW = Math.Max(((inputWidth + 1) / 2) * 2, minW);
            int targetH = Math.Max(((inputHeight + 1) / 2) * 2, minH);

            // BGRA → YUV420 変換時に BT.709 + Lanczos 補間を使い、流れる文字のエッジ滲みや色ズレを防ぐ
            string colorFilter = "scale=out_color_matrix=bt709:out_range=tv:flags=lanczos";
            if (targetW == inputWidth && targetH == inputHeight)
                return colorFilter;

            return string.Format(CultureInfo.InvariantCulture, "pad={0}:{1}:0:0:black,{2}", targetW, targetH, colorFilter);
        }

        /// <summary>
        /// FFmpeg コマンドライン引数を構築する（AppSettings の OBS 風エンコーダ設定・コンテナ設定・音声設定を反映）
        /// </summary>
        public static string BuildFfmpegArguments(
            int width,
            int height,
            int fps,
            string encoder,
            string outputPath,
            bool isFallbackEncoder = false,
            IList<string> audioPipePaths = null,
            IList<string> audioTrackTitles = null)
        {
            var settings = AppSettings.Instance;
            var sb = new StringBuilder();
            sb.Append("-y -hide_banner -loglevel warning ");
            sb.AppendFormat(CultureInfo.InvariantCulture,
                "-thread_queue_size 512 -f rawvideo -pix_fmt bgra -s {0}x{1} -r {2} -i pipe:0 ",
                width, height, fps);

            int audioCount = audioPipePaths != null ? audioPipePaths.Count : 0;
            for (int i = 0; i < audioCount; i++)
            {
                sb.AppendFormat(CultureInfo.InvariantCulture,
                    "-probesize 32 -analyzeduration 0 -thread_queue_size 1024 -f s16le -ar {0} -ac {1} -i \"{2}\" ",
                    AudioPipeRecorder.TargetSampleRate,
                    AudioPipeRecorder.TargetChannels,
                    audioPipePaths[i]);
            }

            // 複数音声を 1 トラックへミックスする場合
            bool mixTwoAudioTracks = audioCount == 2 &&
                string.Equals(settings.AudioTrackMode, "mix", StringComparison.OrdinalIgnoreCase);

            if (mixTwoAudioTracks)
            {
                sb.Append("-filter_complex \"[1:a][2:a]amix=inputs=2:duration=longest:dropout_transition=0:normalize=0[aout]\" ");
                sb.Append("-map 0:v:0 -map \"[aout]\" ");
            }
            else if (audioCount > 0)
            {
                sb.Append("-map 0:v:0 ");
                for (int i = 0; i < audioCount; i++)
                {
                    sb.AppendFormat(CultureInfo.InvariantCulture, "-map {0}:a:0 ", i + 1);
                }
            }

            string vf = BuildVideoFilter(encoder, width, height);
            if (!string.IsNullOrEmpty(vf))
            {
                sb.AppendFormat(CultureInfo.InvariantCulture, "-vf \"{0}\" ", vf);
            }

            string enc = string.IsNullOrWhiteSpace(encoder) ? "libx264" : encoder.Trim().ToLowerInvariant();
            bool isNvenc = enc.EndsWith("_nvenc", StringComparison.OrdinalIgnoreCase);
            string rateControl = settings.RateControl;
            int cqp = settings.CqpValue;
            int bitrateK = settings.VideoBitrateKbps;
            int maxBitrateK = settings.MaxBitrateKbps;
            int keyframeSec = settings.KeyframeIntervalSec;
            string preset = settings.EncoderPreset;
            int bFrames = settings.NvencBFrames;

            if (isNvenc)
            {
                sb.AppendFormat(CultureInfo.InvariantCulture,
                    "-c:v {0} -preset {1} -tune {2} ",
                    enc, preset, settings.NvencTuning);

                switch (rateControl)
                {
                    case "cbr":
                        sb.AppendFormat(CultureInfo.InvariantCulture,
                            "-rc cbr -b:v {0}k -maxrate {0}k -bufsize {1}k ",
                            bitrateK, bitrateK * 2);
                        sb.AppendFormat(CultureInfo.InvariantCulture, "-multipass {0} ", settings.NvencMultipass);
                        break;

                    case "vbr":
                        sb.AppendFormat(CultureInfo.InvariantCulture, "-rc vbr -b:v {0}k ", bitrateK);
                        if (maxBitrateK > 0)
                        {
                            int effectiveMax = Math.Max(maxBitrateK, bitrateK);
                            sb.AppendFormat(CultureInfo.InvariantCulture,
                                "-maxrate {0}k -bufsize {1}k ",
                                effectiveMax, effectiveMax * 2);
                        }
                        sb.AppendFormat(CultureInfo.InvariantCulture, "-multipass {0} ", settings.NvencMultipass);
                        break;

                    case "cq":
                        {
                            // av1_nvenc の -cq は 0〜63 スケール（HEVC/H.264 は 0〜51）のため比率補正
                            int effectiveCq = enc == "av1_nvenc"
                                ? Math.Min(63, Math.Max(1, (int)Math.Round(cqp * 63.0 / 51.0)))
                                : cqp;
                            sb.AppendFormat(CultureInfo.InvariantCulture, "-rc vbr -cq {0} -b:v 0 ", effectiveCq);
                            sb.AppendFormat(CultureInfo.InvariantCulture, "-multipass {0} ", settings.NvencMultipass);
                            break;
                        }

                    case "cqp":
                    default:
                        {
                            // av1_nvenc の -qp は 0〜255 スケール（HEVC/H.264 の 0〜51 の 5 倍）のため適切にスケーリングする
                            int effectiveQp = enc == "av1_nvenc"
                                ? Math.Min(255, Math.Max(0, (int)Math.Round(cqp * 255.0 / 51.0)))
                                : cqp;
                            sb.AppendFormat(CultureInfo.InvariantCulture, "-rc constqp -qp {0} ", effectiveQp);
                            break;
                        }
                }

                // プロファイル（av1_nvenc には -profile:v オプションがないため対応コーデックのみ指定）
                string profile = settings.NvencProfile;
                if (!string.Equals(profile, "auto", StringComparison.OrdinalIgnoreCase))
                {
                    if (enc == "h264_nvenc" && (profile == "main" || profile == "high"))
                    {
                        sb.AppendFormat(CultureInfo.InvariantCulture, "-profile:v {0} ", profile);
                    }
                    else if (enc == "hevc_nvenc" && (profile == "main" || profile == "main10"))
                    {
                        sb.AppendFormat(CultureInfo.InvariantCulture, "-profile:v {0} ", profile);
                    }
                }

                if (settings.NvencLookahead)
                {
                    sb.Append("-rc-lookahead 20 ");
                }

                if (settings.NvencAdaptiveQuantization)
                {
                    sb.Append("-spatial-aq 1 -temporal-aq 1 ");
                }

                sb.AppendFormat(CultureInfo.InvariantCulture, "-bf {0} ", bFrames);
            }
            else
            {
                // libx264 ソフトウェアフォールバック（NVENC 専用オプションを混ぜない）
                string x264Preset = MapNvencPresetToX264(preset);
                sb.AppendFormat(CultureInfo.InvariantCulture, "-c:v libx264 -preset {0} ", x264Preset);

                switch (rateControl)
                {
                    case "cbr":
                        sb.AppendFormat(CultureInfo.InvariantCulture,
                            "-b:v {0}k -minrate {0}k -maxrate {0}k -bufsize {1}k ",
                            bitrateK, bitrateK * 2);
                        break;

                    case "vbr":
                        sb.AppendFormat(CultureInfo.InvariantCulture, "-b:v {0}k ", bitrateK);
                        if (maxBitrateK > 0)
                        {
                            int effectiveMax = Math.Max(maxBitrateK, bitrateK);
                            sb.AppendFormat(CultureInfo.InvariantCulture,
                                "-maxrate {0}k -bufsize {1}k ",
                                effectiveMax, effectiveMax * 2);
                        }
                        break;

                    case "cq":
                    case "cqp":
                    default:
                        sb.AppendFormat(CultureInfo.InvariantCulture, "-crf {0} ", cqp);
                        break;
                }

                string profile = settings.NvencProfile;
                if (profile == "main" || profile == "high")
                {
                    sb.AppendFormat(CultureInfo.InvariantCulture, "-profile:v {0} ", profile);
                }

                sb.AppendFormat(CultureInfo.InvariantCulture, "-bf {0} ", bFrames);
            }

            if (keyframeSec > 0)
            {
                int gop = Math.Max(1, fps * keyframeSec);
                sb.AppendFormat(CultureInfo.InvariantCulture, "-g {0} ", gop);
            }

            sb.Append("-pix_fmt yuv420p -colorspace bt709 -color_primaries bt709 -color_trc bt709 ");

            // カスタムエンコーダオプション（フォールバック先の libx264 に NVENC 専用引数が渡って失敗するのを防ぐ）
            if (!isFallbackEncoder && !string.IsNullOrWhiteSpace(settings.CustomEncoderOptions))
            {
                sb.Append(settings.CustomEncoderOptions.Trim());
                sb.Append(' ');
            }

            // 音声エンコード設定（音声パイプが 1 本以上ある場合）
            if (audioCount > 0)
            {
                string codec = string.Equals(settings.AudioCodec, "opus", StringComparison.OrdinalIgnoreCase)
                    ? "libopus"
                    : "aac";
                sb.AppendFormat(CultureInfo.InvariantCulture,
                    "-c:a {0} -b:a {1}k ",
                    codec, settings.AudioBitrateKbps);

                if (!mixTwoAudioTracks && audioTrackTitles != null)
                {
                    for (int i = 0; i < audioTrackTitles.Count && i < audioCount; i++)
                    {
                        if (!string.IsNullOrWhiteSpace(audioTrackTitles[i]))
                        {
                            sb.AppendFormat(CultureInfo.InvariantCulture,
                                "-metadata:s:a:{0} title=\"{1}\" ",
                                i, audioTrackTitles[i]);
                        }
                    }
                }
            }

            // MP4 のみ faststart を付与（MKV には不要）
            if (outputPath != null && outputPath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
            {
                sb.Append("-movflags +faststart ");
            }

            sb.AppendFormat(CultureInfo.InvariantCulture, "\"{0}\"", outputPath);
            return sb.ToString();
        }

        private static string MapNvencPresetToX264(string nvencPreset)
        {
            switch ((nvencPreset ?? "p5").ToLowerInvariant())
            {
                case "p1": return "ultrafast";
                case "p2": return "superfast";
                case "p3": return "veryfast";
                case "p4": return "faster";
                case "p5": return "fast";
                case "p6": return "medium";
                case "p7": return "slow";
                default: return "veryfast";
            }
        }

        /// <summary>
        /// 録画を開始する。
        /// </summary>
        /// <param name="width">録画する入力フレーム幅（物理ピクセル・録画中固定）</param>
        /// <param name="height">録画する入力フレーム高さ（物理ピクセル・録画中固定）</param>
        /// <param name="frameProvider">最新フレームを取得するコールバック（引数は再利用バッファ）</param>
        /// <param name="initialFrame">初回フレーム（任意：渡すと即座に基準フレームとして保持）</param>
        /// <param name="outputDirectory">出力先フォルダ（省略時は AppSettings の設定値）</param>
        /// <param name="targetProcessId">単一ウィンドウ PiP の対象 PID（Process Loopback 用、デスクトップ領域時は 0）</param>
        public RecordingStartResult StartRecording(
            int width,
            int height,
            Func<byte[], CapturedFrame> frameProvider,
            CapturedFrame initialFrame = null,
            string outputDirectory = null,
            uint targetProcessId = 0)
        {
            lock (_stateLock)
            {
                if (_disposed)
                    return new RecordingStartResult { Success = false, ErrorMessage = LocalizationService.Get("ErrRecDisposed") };
                if (_isRecording)
                    return new RecordingStartResult { Success = false, ErrorMessage = LocalizationService.Get("ErrRecAlreadyRunning") };
                if (width <= 0 || height <= 0 || frameProvider == null)
                    return new RecordingStartResult { Success = false, ErrorMessage = LocalizationService.Get("ErrRecInvalidRegion") };

                string ffmpegPath = ResolveFfmpegPath();
                if (string.IsNullOrEmpty(ffmpegPath))
                {
                    Logger.Instance.Warn("録画開始失敗: ffmpeg.exe が見つかりませんでした。");
                    return new RecordingStartResult
                    {
                        Success = false,
                        ErrorMessage = LocalizationService.Get("ErrorFfmpegNotFound")
                    };
                }

                var encoders = DetectAvailableEncoders(ffmpegPath);
                var candidates = BuildEncoderFallbackOrder(encoders, AppSettings.Instance.PreferredEncoder);
                int fps = AppSettings.Instance.RecordingFps;

                string dir = string.IsNullOrWhiteSpace(outputDirectory)
                    ? AppSettings.Instance.GetEffectiveRecordingDirectory()
                    : outputDirectory;

                try
                {
                    Directory.CreateDirectory(dir);
                }
                catch (Exception ex)
                {
                    return new RecordingStartResult
                    {
                        Success = false,
                        ErrorMessage = LocalizationService.Format("ErrRecCreateDirFailed", ex.Message)
                    };
                }

                string container = string.Equals(AppSettings.Instance.RecordingContainer, "mkv", StringComparison.OrdinalIgnoreCase)
                    ? "mkv"
                    : "mp4";
                string fileName = "PiP_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + "." + container;
                string outputPath = Path.Combine(dir, fileName);

                int frameBytes = width * height * 4;
                byte[] seedFrame = (initialFrame != null && initialFrame.Buffer != null && initialFrame.Buffer.Length == frameBytes)
                    ? (byte[])initialFrame.Buffer.Clone()
                    : new byte[frameBytes];

                string lastError = LocalizationService.Get("ErrRecFfmpegStartFailed");

                // 優先順にエンコーダを事前検証（初回のみ約 70ms・結果はセッション中キャッシュ）し、
                // 録画開始直後の 220ms ブロッキング待機による冒頭カクつきをなくす
                for (int candidateIndex = 0; candidateIndex < candidates.Count; candidateIndex++)
                {
                    string candidateEncoder = candidates[candidateIndex];
                    if (candidateEncoder.EndsWith("_nvenc", StringComparison.OrdinalIgnoreCase)
                        && !CanEncoderInitialize(ffmpegPath, candidateEncoder))
                    {
                        lastError = LocalizationService.Format("ErrRecEncoderInitFailed", candidateEncoder);
                        Logger.Instance.Warn(lastError + " -> 次のエンコーダ候補へフォールバックします。");
                        continue;
                    }

                    var attemptAudioPipes = new List<AudioPipeRecorder>();
                    var audioPipePaths = new List<string>();
                    var audioTrackTitles = new List<string>();

                    if (AppSettings.Instance.RecordAudio)
                    {
                        StartAudioPipesForAttempt(targetProcessId, attemptAudioPipes, audioPipePaths, audioTrackTitles);
                    }

                    string arguments = BuildFfmpegArguments(
                        width, height, fps, candidateEncoder, outputPath,
                        candidateIndex > 0, audioPipePaths, audioTrackTitles);
                    lock (_stderrLock)
                    {
                        _stderrTail.Clear();
                    }

                    Process proc = null;
                    try
                    {
                        var psi = new ProcessStartInfo
                        {
                            FileName = ffmpegPath,
                            Arguments = arguments,
                            UseShellExecute = false,
                            CreateNoWindow = true,
                            RedirectStandardInput = true,
                            RedirectStandardError = true,
                            RedirectStandardOutput = false,
                            StandardErrorEncoding = Encoding.UTF8
                        };

                        proc = Process.Start(psi);
                        if (proc == null)
                        {
                            lastError = LocalizationService.Format("ErrRecFfmpegStartWithEnc", candidateEncoder);
                            DisposeAudioPipes(attemptAudioPipes);
                            continue;
                        }

                        // stderr を非同期で読み捨て＆末尾ログ保持（バッファ詰まりデッドロック防止）
                        proc.ErrorDataReceived += OnFfmpegErrorDataReceived;
                        proc.BeginErrorReadLine();

                        // 起動成功：220ms の待機を入れず、即座に映像・音声共通の t=0 時計を開始してライブ録画ループへ入る
                        var recordingClock = Stopwatch.StartNew();
                        foreach (var ap in attemptAudioPipes)
                        {
                            ap.AnchorToClock(recordingClock);
                        }

                        _ffmpegProcess = proc;
                        _audioPipes.Clear();
                        _audioPipes.AddRange(attemptAudioPipes);
                        _currentOutputPath = outputPath;
                        _currentEncoder = candidateEncoder;
                        _framesWritten = 0;
                        _stopRequested = false;
                        _isRecording = true;

                        Logger.Instance.Info("録画を開始しました: " + outputPath
                            + " (" + width + "x" + height + " @" + fps + "fps, encoder=" + candidateEncoder
                            + ", audioTracks=" + _audioPipes.Count
                            + ", ffmpeg=" + ffmpegPath + ")");

                        _recordThread = new Thread(() => RecordingLoop(width, height, fps, frameProvider, seedFrame, recordingClock))
                        {
                            IsBackground = true,
                            Name = "PiPRecordingThread"
                        };
                        _recordThread.Start();

                        return new RecordingStartResult
                        {
                            Success = true,
                            OutputPath = outputPath,
                            SelectedEncoder = candidateEncoder,
                            FfmpegPath = ffmpegPath
                        };
                    }
                    catch (Exception ex)
                    {
                        lastError = LocalizationService.Format("ErrRecFfmpegLaunchEx", candidateEncoder, ex.Message);
                        Logger.Instance.Warn(lastError);
                        DisposeAudioPipes(attemptAudioPipes);
                        if (proc != null)
                        {
                            try { proc.Kill(); } catch (Exception) { }
                            try { proc.Dispose(); } catch (Exception) { }
                        }
                    }
                }

                CleanupProcessUnsafe();
                Logger.Instance.Error("すべてのエンコーダ候補で録画開始に失敗しました: " + lastError);
                return new RecordingStartResult
                {
                    Success = false,
                    ErrorMessage = lastError
                };
            }
        }

        private static void StartAudioPipesForAttempt(
            uint targetProcessId,
            List<AudioPipeRecorder> pipes,
            List<string> pipePaths,
            List<string> trackTitles)
        {
            var settings = AppSettings.Instance;

            // 1. システム音声 / 対象アプリ音声
            string sysSource = settings.AudioSystemSource;
            if (!string.Equals(sysSource, "none", StringComparison.OrdinalIgnoreCase))
            {
                AudioCaptureMode mode = (string.Equals(sysSource, "app", StringComparison.OrdinalIgnoreCase) && targetProcessId != 0)
                    ? AudioCaptureMode.ProcessLoopback
                    : AudioCaptureMode.OutputDeviceLoopback;

                var sysPipe = new AudioPipeRecorder(mode, settings.AudioOutputDeviceId, targetProcessId, "PiPTool_Sys");
                if (sysPipe.Start())
                {
                    pipes.Add(sysPipe);
                    pipePaths.Add(sysPipe.PipeFullPath);
                    trackTitles.Add(sysPipe.ActualMode == AudioCaptureMode.ProcessLoopback ? "App Audio" : "System Audio");
                }
                else
                {
                    Logger.Instance.Warn("システム音声キャプチャを開始できませんでした（映像のみ、またはマイクのみで続行）: " + sysPipe.InitError);
                    sysPipe.Dispose();
                }
            }

            // 2. マイク音声（有効時のみ）
            if (settings.RecordMicrophone)
            {
                var micPipe = new AudioPipeRecorder(AudioCaptureMode.MicrophoneCapture, settings.AudioMicDeviceId, 0, "PiPTool_Mic");
                if (micPipe.Start())
                {
                    pipes.Add(micPipe);
                    pipePaths.Add(micPipe.PipeFullPath);
                    trackTitles.Add("Microphone");
                }
                else
                {
                    Logger.Instance.Warn("マイク音声キャプチャを開始できませんでした: " + micPipe.InitError);
                    micPipe.Dispose();
                }
            }
        }

        private static void DisposeAudioPipes(List<AudioPipeRecorder> pipes)
        {
            if (pipes == null)
                return;
            foreach (var p in pipes)
            {
                try { p?.Dispose(); } catch (Exception) { }
            }
            pipes.Clear();
        }

        /// <summary>
        /// 設定と利用可能エンコーダ一覧から、フォールバック試行順リストを構築する
        /// </summary>
        private static List<string> BuildEncoderFallbackOrder(HashSet<string> availableEncoders, string preferredSetting)
        {
            var list = new List<string>();
            string primary = SelectEncoder(availableEncoders, preferredSetting);
            list.Add(primary);

            foreach (var enc in EncoderPriority)
            {
                if (!list.Contains(enc) && (availableEncoders == null || availableEncoders.Count == 0 || availableEncoders.Contains(enc)))
                {
                    list.Add(enc);
                }
            }

            if (!list.Contains("libx264"))
                list.Add("libx264");

            return list;
        }

        /// <summary>
        /// 録画を正常停止し、FFmpeg が moov atom を書き終えて終了するのを待機する
        /// </summary>
        public RecordingStopResult StopRecording()
        {
            Thread threadToJoin;
            Process procToClose;
            List<AudioPipeRecorder> audioPipesToClose;
            string outputPath;

            lock (_stateLock)
            {
                if (!_isRecording && _ffmpegProcess == null && _recordThread == null && _audioPipes.Count == 0)
                {
                    return new RecordingStopResult { Success = true, OutputPath = _currentOutputPath };
                }

                _stopRequested = true;
                _isRecording = false;
                threadToJoin = _recordThread;
                procToClose = _ffmpegProcess;
                audioPipesToClose = new List<AudioPipeRecorder>(_audioPipes);
                _audioPipes.Clear();
                outputPath = _currentOutputPath;
            }

            // 録画スレッドの終了を待機（自分自身のスレッドから呼ばれた場合は Join しない）
            if (threadToJoin != null && threadToJoin != Thread.CurrentThread)
            {
                try { threadToJoin.Join(3000); }
                catch (Exception) { /* 無視 */ }
            }

            bool exitedCleanly = false;
            int exitCode = -1;

            if (procToClose != null)
            {
                try
                {
                    // 映像 stdin と音声名前付きパイプの両方を閉じて FFmpeg に EOF を通知し、正常終了させる
                    try
                    {
                        procToClose.StandardInput.BaseStream.Flush();
                        procToClose.StandardInput.Close();
                    }
                    catch (Exception)
                    {
                        // 既に閉じている・終了済みの場合
                    }

                    DisposeAudioPipes(audioPipesToClose);

                    exitedCleanly = procToClose.WaitForExit(10000);
                    if (!exitedCleanly)
                    {
                        Logger.Instance.Warn("FFmpeg がタイムアウト内に終了しなかったため強制終了します。");
                        try { procToClose.Kill(); } catch (Exception) { }
                        procToClose.WaitForExit(2000);
                    }
                    else
                    {
                        exitCode = procToClose.ExitCode;
                    }
                }
                catch (Exception ex)
                {
                    Logger.Instance.Warn("FFmpeg 停止待機中に例外が発生しました: " + ex.Message);
                }
                finally
                {
                    try { procToClose.Dispose(); } catch (Exception) { }
                }
            }
            else
            {
                DisposeAudioPipes(audioPipesToClose);
            }

            lock (_stateLock)
            {
                _ffmpegProcess = null;
                _recordThread = null;
            }

            long fileSize = 0;
            bool fileOk = false;
            if (!string.IsNullOrEmpty(outputPath) && File.Exists(outputPath))
            {
                try
                {
                    fileSize = new FileInfo(outputPath).Length;
                    fileOk = fileSize > 0;
                }
                catch (Exception) { }
            }

            string stderrSummary = GetStderrSummary();
            if (!string.IsNullOrEmpty(stderrSummary))
            {
                Logger.Instance.Info("FFmpeg stderr 出力:\n" + stderrSummary);
            }

            Logger.Instance.Info("録画を停止しました: " + outputPath
                + " (frames=" + _framesWritten + ", size=" + fileSize + " bytes, exitCode=" + exitCode + ")");

            return new RecordingStopResult
            {
                Success = fileOk && (exitedCleanly && exitCode == 0),
                OutputPath = outputPath,
                FramesWritten = _framesWritten,
                FileSizeBytes = fileSize,
                ErrorMessage = (!fileOk || exitCode != 0)
                    ? (LocalizationService.Format("ErrRecFfmpegExitCode", exitCode) + (string.IsNullOrEmpty(stderrSummary) ? "" : "\n" + stderrSummary))
                    : null
            };
        }

        /// <summary>
        /// 指定 NVENC エンコーダがこの GPU / ドライバ環境で実際に初期化できるか 1 フレームだけ事前検証する（結果をキャッシュ）
        /// </summary>
        private static bool CanEncoderInitialize(string ffmpegPath, string encoder)
        {
            string cacheKey = (ffmpegPath ?? string.Empty) + "|" + (encoder ?? string.Empty);
            lock (EncoderCacheLock)
            {
                bool cached;
                if (_verifiedEncoderCache.TryGetValue(cacheKey, out cached))
                    return cached;
            }

            bool ok = false;
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = ffmpegPath,
                    Arguments = string.Format(
                        CultureInfo.InvariantCulture,
                        "-hide_banner -loglevel error -f lavfi -i color=c=black:s=256x128:d=0.04 -frames:v 1 -c:v {0} -pix_fmt yuv420p -f null -",
                        encoder),
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardError = true,
                    RedirectStandardOutput = false,
                    StandardErrorEncoding = Encoding.UTF8
                };

                using (var p = Process.Start(psi))
                {
                    if (p != null)
                    {
                        p.ErrorDataReceived += (s, e) => { };
                        p.BeginErrorReadLine();
                        if (p.WaitForExit(3000))
                        {
                            ok = p.ExitCode == 0;
                        }
                        else
                        {
                            try { p.Kill(); } catch (Exception) { }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Instance.Warn("エンコーダ事前検証で例外が発生しました (" + encoder + "): " + ex.Message);
                ok = false;
            }

            lock (EncoderCacheLock)
            {
                _verifiedEncoderCache[cacheKey] = ok;
            }
            return ok;
        }

        private struct FrameWriteItem
        {
            public byte[] Buffer;
            public int RepeatCount;
        }

        /// <summary>
        /// キャプチャと FFmpeg パイプ書き込みを 2 スレッドに分離し、ゼロコピーで実時間 CFR 録画を行うループ。
        /// - キャプチャスレッドが stdin.Write や Buffer.BlockCopy で待たされないため、60Hz VSync 相当で滑らかに取得できる。
        /// - 取得がフレーム間隔を超過した場合のみ直前フレームを補完し、映像尺と音声尺の完全同期を維持する。
        /// </summary>
        private void RecordingLoop(int width, int height, int fps, Func<byte[], CapturedFrame> frameProvider, byte[] seedFrame, Stopwatch recordingClock)
        {
            int frameBytes = width * height * 4;
            int safeFps = Math.Max(1, fps);
            double frameIntervalMs = 1000.0 / safeFps;
            var sw = recordingClock ?? Stopwatch.StartNew();
            long framesQueued = 0;
            int maxCatchupPerIteration = Math.Max(safeFps / 2, 15);
            bool timerBoosted = false;

            // ゼロコピー受け渡し用のバッファプール（最大 5 枚を循環再利用し、録画中の GC 負荷をゼロに抑える）
            var freePool = new ConcurrentBag<byte[]>();
            for (int i = 0; i < 5; i++)
            {
                freePool.Add(new byte[frameBytes]);
            }

            var writeQueue = new BlockingCollection<FrameWriteItem>(4);
            var writerCts = new CancellationTokenSource();
            Exception writerException = null;
            Thread writerThread = null;

            try
            {
                // Windows のタイマー精度を 1ms に引き上げ、60fps ペーシングと WASAPI ポーリング精度を安定化
                if (TimeBeginPeriod(1) == 0)
                {
                    timerBoosted = true;
                }

                var proc = _ffmpegProcess;
                if (proc == null)
                    return;

                Stream stdinStream = proc.StandardInput.BaseStream;

                // 専用パイプ書き込みスレッドを起動（キャプチャと完全並列で FFmpeg へ送出）
                writerThread = new Thread(() =>
                {
                    byte[] lastWrittenBuf = seedFrame ?? new byte[frameBytes];
                    try
                    {
                        foreach (var item in writeQueue.GetConsumingEnumerable())
                        {
                            if (item.Buffer != null)
                            {
                                if (lastWrittenBuf != null && lastWrittenBuf != seedFrame)
                                {
                                    freePool.Add(lastWrittenBuf);
                                }
                                lastWrittenBuf = item.Buffer;
                            }

                            for (int i = 0; i < item.RepeatCount; i++)
                            {
                                stdinStream.Write(lastWrittenBuf, 0, frameBytes);
                                Interlocked.Increment(ref _framesWritten);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        writerException = ex;
                        try { writerCts.Cancel(); } catch (Exception) { }
                    }
                })
                {
                    IsBackground = true,
                    Name = "PiPPipeWriterThread"
                };
                writerThread.Start();

                while (!_stopRequested && !_disposed && !writerCts.IsCancellationRequested)
                {
                    if (proc.HasExited)
                    {
                        string err = LocalizationService.Format("ErrRecFfmpegUnexpectedExit", proc.ExitCode);
                        string detail = GetStderrSummary();
                        if (!string.IsNullOrEmpty(detail))
                            err += "\n" + detail;
                        Logger.Instance.Error(err);
                        _isRecording = false;
                        RaiseRecordingFailed(err);
                        return;
                    }

                    // ヒステリシス付きペーシング（待機側）: 少し先のフレームを取り過ぎている場合のみ待機
                    double expectedFrames = sw.Elapsed.TotalSeconds * safeFps;
                    if (framesQueued > expectedFrames + 0.15)
                    {
                        double nextTargetMs = Math.Max(0.0, (framesQueued - 0.15) * frameIntervalMs);
                        double remainMs = nextTargetMs - sw.Elapsed.TotalMilliseconds;
                        if (remainMs > 2.0)
                        {
                            Thread.Sleep((int)(remainMs - 1.0));
                        }
                        while (!_stopRequested && !writerCts.IsCancellationRequested && sw.Elapsed.TotalMilliseconds < nextTargetMs)
                        {
                            Thread.SpinWait(50);
                        }
                        continue;
                    }

                    byte[] workBuf;
                    if (!freePool.TryTake(out workBuf))
                    {
                        workBuf = new byte[frameBytes];
                    }

                    byte[] capturedBuf = null;
                    try
                    {
                        var captured = frameProvider(workBuf);
                        if (captured != null && captured.Buffer != null && captured.Buffer.Length == frameBytes)
                        {
                            capturedBuf = captured.Buffer;
                        }
                    }
                    catch (Exception ex)
                    {
                        Logger.Instance.Warn("録画中のフレーム取得で例外が発生しました: " + ex.Message);
                    }

                    // 取得失敗時は workBuf をプールへ戻し、ライター側の直前フレームを再利用させる
                    if (capturedBuf == null)
                    {
                        freePool.Add(workBuf);
                    }
                    else if (!ReferenceEquals(capturedBuf, workBuf))
                    {
                        freePool.Add(workBuf);
                    }

                    // ヒステリシス付きペーシング（追いつき側）:
                    // 数 ms の取得揺らぎで複製＋スキップを起こさないよう、通常は 1 フレームずつ素直に出力し、
                    // 実際に遅延が蓄積した（lag >= 1.75）場合のみ複製して実時間 CFR へ追従させる
                    expectedFrames = sw.Elapsed.TotalSeconds * safeFps;
                    double lag = expectedFrames - framesQueued;
                    int framesToEmit = 1;
                    if (lag >= 1.75)
                    {
                        framesToEmit = (int)Math.Min(maxCatchupPerIteration, 1 + Math.Floor(lag - 0.75));
                    }

                    try
                    {
                        writeQueue.Add(new FrameWriteItem { Buffer = capturedBuf, RepeatCount = framesToEmit }, writerCts.Token);
                        framesQueued += framesToEmit;
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                if (!_stopRequested)
                {
                    string err = LocalizationService.Format("ErrRecLoopUnexpected", ex.Message);
                    Logger.Instance.Error(err);
                    _isRecording = false;
                    RaiseRecordingFailed(err);
                }
            }
            finally
            {
                try { writeQueue.CompleteAdding(); } catch (Exception) { }
                if (writerThread != null)
                {
                    try { writerThread.Join(2000); } catch (Exception) { }
                }

                if (writerException != null && !_stopRequested)
                {
                    string err = LocalizationService.Format("ErrRecPipeWriteFailed", writerException.Message);
                    string detail = GetStderrSummary();
                    if (!string.IsNullOrEmpty(detail))
                        err += "\n" + detail;
                    Logger.Instance.Error(err);
                    _isRecording = false;
                    RaiseRecordingFailed(err);
                }

                try { writerCts.Dispose(); } catch (Exception) { }
                try { writeQueue.Dispose(); } catch (Exception) { }

                if (timerBoosted)
                {
                    try { TimeEndPeriod(1); } catch (Exception) { }
                }
            }
        }

        private void OnFfmpegErrorDataReceived(object sender, DataReceivedEventArgs e)
        {
            if (string.IsNullOrEmpty(e.Data))
                return;

            lock (_stderrLock)
            {
                _stderrTail.Enqueue(e.Data);
                while (_stderrTail.Count > 30)
                    _stderrTail.Dequeue();
            }
        }

        private string GetStderrSummary()
        {
            lock (_stderrLock)
            {
                return _stderrTail.Count == 0 ? string.Empty : string.Join("\n", _stderrTail);
            }
        }

        private void RaiseRecordingFailed(string message)
        {
            try { RecordingFailed?.Invoke(this, message); }
            catch (Exception) { }
        }

        private void CleanupProcessUnsafe()
        {
            DisposeAudioPipes(_audioPipes);
            if (_ffmpegProcess != null)
            {
                try { _ffmpegProcess.Kill(); } catch (Exception) { }
                try { _ffmpegProcess.Dispose(); } catch (Exception) { }
                _ffmpegProcess = null;
            }
            _isRecording = false;
        }

        /// <inheritdoc />
        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            StopRecording();
        }
    }
}
