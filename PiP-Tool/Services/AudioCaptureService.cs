using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Threading;
using PiP_Tool.Shared;

namespace PiP_Tool.Services
{
    /// <summary>
    /// オーディオ入出力デバイスの表示用情報
    /// </summary>
    public sealed class AudioDeviceInfo
    {
        public string Id { get; set; }
        public string FriendlyName { get; set; }
        public bool IsDefault { get; set; }

        public override string ToString() => FriendlyName ?? Id ?? string.Empty;
    }

    /// <summary>
    /// 音声キャプチャの取得方式
    /// </summary>
    public enum AudioCaptureMode
    {
        /// <summary>指定した出力デバイス（または既定出力デバイス）の WASAPI Loopback</summary>
        OutputDeviceLoopback,
        /// <summary>対象プロセス（ツリー含む）のみの Process Loopback（Windows 10 2004+）</summary>
        ProcessLoopback,
        /// <summary>指定したマイク（または既定録音デバイス）の WASAPI Capture</summary>
        MicrophoneCapture
    }

    /// <summary>
    /// Windows WASAPI を使ったオーディオデバイス列挙およびウィンドウ PID 取得ヘルパー
    /// </summary>
    public static class AudioDeviceHelper
    {
        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        /// <summary>
        /// ウィンドウハンドルから所有プロセス ID を取得する（無効時は 0）
        /// </summary>
        public static uint GetProcessIdFromWindow(IntPtr hWnd)
        {
            if (hWnd == IntPtr.Zero)
                return 0;
            uint pid;
            GetWindowThreadProcessId(hWnd, out pid);
            return pid;
        }

        /// <summary>
        /// 現在有効なオーディオ出力（再生）デバイス一覧を取得する
        /// </summary>
        public static List<AudioDeviceInfo> GetPlaybackDevices()
        {
            return EnumerateDevices(WasapiInterop.EDataFlow.eRender);
        }

        /// <summary>
        /// 現在有効なオーディオ入力（マイク／録音）デバイス一覧を取得する
        /// </summary>
        public static List<AudioDeviceInfo> GetCaptureDevices()
        {
            return EnumerateDevices(WasapiInterop.EDataFlow.eCapture);
        }

        private static List<AudioDeviceInfo> EnumerateDevices(WasapiInterop.EDataFlow flow)
        {
            var list = new List<AudioDeviceInfo>();
            WasapiInterop.IMMDeviceEnumerator enumerator = null;
            WasapiInterop.IMMDeviceCollection collection = null;
            WasapiInterop.IMMDevice defaultDevice = null;

            try
            {
                enumerator = (WasapiInterop.IMMDeviceEnumerator)new WasapiInterop.MMDeviceEnumeratorComObject();
                string defaultId = null;

                try
                {
                    if (enumerator.GetDefaultAudioEndpoint(flow, WasapiInterop.ERole.eConsole, out defaultDevice) == 0 && defaultDevice != null)
                    {
                        defaultDevice.GetId(out defaultId);
                    }
                }
                catch (Exception)
                {
                    // 既定デバイスが存在しない環境でも続行
                }

                int hr = enumerator.EnumAudioEndpoints(flow, WasapiInterop.DEVICE_STATE_ACTIVE, out collection);
                if (hr != 0 || collection == null)
                    return list;

                uint count;
                if (collection.GetCount(out count) != 0)
                    return list;

                for (uint i = 0; i < count; i++)
                {
                    WasapiInterop.IMMDevice dev = null;
                    WasapiInterop.IPropertyStore store = null;
                    try
                    {
                        if (collection.Item(i, out dev) != 0 || dev == null)
                            continue;

                        string id;
                        if (dev.GetId(out id) != 0 || string.IsNullOrEmpty(id))
                            continue;

                        string name = id;
                        if (dev.OpenPropertyStore(WasapiInterop.STGM_READ, out store) == 0 && store != null)
                        {
                            var key = WasapiInterop.PKEY_Device_FriendlyName;
                            WasapiInterop.PROPVARIANT pv;
                            if (store.GetValue(ref key, out pv) == 0)
                            {
                                try
                                {
                                    string str = pv.GetStringValue();
                                    if (!string.IsNullOrWhiteSpace(str))
                                        name = str;
                                }
                                finally
                                {
                                    WasapiInterop.PropVariantClear(ref pv);
                                }
                            }
                        }

                        list.Add(new AudioDeviceInfo
                        {
                            Id = id,
                            FriendlyName = name,
                            IsDefault = string.Equals(id, defaultId, StringComparison.OrdinalIgnoreCase)
                        });
                    }
                    catch (Exception)
                    {
                        // 個別デバイスの読み取り失敗はスキップ
                    }
                    finally
                    {
                        if (store != null) Marshal.ReleaseComObject(store);
                        if (dev != null) Marshal.ReleaseComObject(dev);
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Instance.Warn("オーディオデバイス列挙に失敗しました: " + ex.Message);
            }
            finally
            {
                if (defaultDevice != null) Marshal.ReleaseComObject(defaultDevice);
                if (collection != null) Marshal.ReleaseComObject(collection);
                if (enumerator != null) Marshal.ReleaseComObject(enumerator);
            }

            return list;
        }
    }

    /// <summary>
    /// WASAPI キャプチャ音声を 48kHz / 16bit / Stereo (s16le) へ統一し、
    /// 無音パディング付きで一定ペースのまま Windows 名前付きパイプへ流し込むレコーダー。
    /// </summary>
    public sealed class AudioPipeRecorder : IDisposable
    {
        public const int TargetSampleRate = 48000;
        public const int TargetChannels = 2;
        public const int TargetBitsPerSample = 16;
        public const int TargetBlockAlign = TargetChannels * (TargetBitsPerSample / 8); // 4 bytes/frame
        public const int TargetBytesPerSecond = TargetSampleRate * TargetBlockAlign;    // 192,000 bytes/sec

        private readonly AudioCaptureMode _requestedMode;
        private readonly string _deviceId;
        private readonly uint _targetProcessId;
        private readonly string _pipeName;

        private NamedPipeServerStream _pipeServer;
        private CancellationTokenSource _stopCts;
        private Thread _captureThread;
        private Thread _writerThread;
        private volatile bool _stopRequested;
        private volatile bool _disposed;

        // キャプチャスレッド → パイプ書き込みスレッド間のリングバッファ（最大 2 秒分）
        private readonly object _ringLock = new object();
        private readonly byte[] _ringBuffer = new byte[TargetBytesPerSecond * 2];
        private int _ringHead;
        private int _ringCount;

        // 映像と共通の時計（t=0 を一致させる）と、WASAPI 実パケット受信時刻の追跡
        private readonly Stopwatch _uptimeClock = Stopwatch.StartNew();
        private long _lastPacketTickMs = -10000;
        private readonly ManualResetEventSlim _originReady = new ManualResetEventSlim(false);
        private volatile Stopwatch _syncClock;

        // 起動結果の通知用
        private readonly ManualResetEventSlim _initDone = new ManualResetEventSlim(false);
        private bool _initSucceeded;
        private string _initError;

        /// <summary>FFmpeg に渡す名前付きパイプパス（\\.\pipe\...）</summary>
        public string PipeFullPath => @"\\.\pipe\" + _pipeName;

        /// <summary>実際に採用されたキャプチャモード（Process Loopback 失敗時は OutputDeviceLoopback へフォールバック）</summary>
        public AudioCaptureMode ActualMode { get; private set; }

        /// <summary>初期起動が成功したか</summary>
        public bool IsInitialized => _initSucceeded;

        /// <summary>初期化失敗時のエラーメッセージ</summary>
        public string InitError => _initError;

        public AudioPipeRecorder(AudioCaptureMode mode, string deviceId, uint targetProcessId, string pipePrefix)
        {
            _requestedMode = mode;
            _deviceId = deviceId ?? string.Empty;
            _targetProcessId = targetProcessId;
            _pipeName = (pipePrefix ?? "PiPTool_Audio") + "_" + Guid.NewGuid().ToString("N").Substring(0, 12);
            ActualMode = mode;
        }

        /// <summary>
        /// 名前付きパイプと WASAPI キャプチャを開始する（初期化完了まで最大 2 秒待機）
        /// </summary>
        public bool Start()
        {
            if (_disposed)
                return false;

            try
            {
                _pipeServer = new NamedPipeServerStream(
                    _pipeName,
                    PipeDirection.Out,
                    1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous,
                    262144,
                    262144);
            }
            catch (Exception ex)
            {
                _initError = LocalizationService.Format("ErrAudioPipeCreate", ex.Message);
                return false;
            }

            _stopRequested = false;
            _stopCts = new CancellationTokenSource();

            _captureThread = new Thread(CaptureThreadMain)
            {
                IsBackground = true,
                Name = "PiPAudioCapture_" + _requestedMode
            };
            // ActivateAudioInterfaceAsync を含む WASAPI 初期化には MTA スレッドが必須
            _captureThread.SetApartmentState(ApartmentState.MTA);
            _captureThread.Start();

            if (!_initDone.Wait(2500))
            {
                _initError = LocalizationService.Get("ErrAudioInitTimeout");
                Stop();
                return false;
            }

            if (!_initSucceeded)
            {
                Stop();
                return false;
            }

            _writerThread = new Thread(PipeWriterThreadMain)
            {
                IsBackground = true,
                Name = "PiPAudioWriter_" + _requestedMode
            };
            _writerThread.Start();

            return true;
        }

        /// <summary>
        /// 映像側の録画時計（t=0）に同期させる。呼び出し以前のバッファを捨てて映像フレーム 0 と開始点を一致させる。
        /// </summary>
        public void AnchorToClock(Stopwatch syncClock)
        {
            _syncClock = syncClock;
            lock (_ringLock)
            {
                _ringHead = 0;
                _ringCount = 0;
            }
            _originReady.Set();
        }

        /// <summary>
        /// 音声キャプチャとパイプ書き込みを安全に停止し、名前付きパイプを閉じて FFmpeg へ EOF を送る
        /// </summary>
        public void Stop()
        {
            _stopRequested = true;
            _originReady.Set();

            var cts = _stopCts;
            if (cts != null)
            {
                try { cts.Cancel(); } catch (Exception) { }
            }

            // まずライタースレッドが自力で WriteAsync / WaitForConnectionAsync から抜けてパイプを閉じるのを待つ
            if (_writerThread != null && _writerThread != Thread.CurrentThread)
            {
                try { _writerThread.Join(1000); } catch (Exception) { }
                _writerThread = null;
            }

            // 万一ライタースレッド終了後にパイプが残っていた場合のみフォールバック解放
            var pipe = Interlocked.Exchange(ref _pipeServer, null);
            if (pipe != null)
            {
                try { pipe.Dispose(); } catch (Exception) { }
            }

            if (_captureThread != null && _captureThread != Thread.CurrentThread)
            {
                try { _captureThread.Join(1200); } catch (Exception) { }
                _captureThread = null;
            }

            if (cts != null)
            {
                _stopCts = null;
                try { cts.Dispose(); } catch (Exception) { }
            }
        }

        private void CaptureThreadMain()
        {
            WasapiInterop.IAudioClient audioClient = null;
            WasapiInterop.IAudioCaptureClient captureClient = null;
            bool started = false;

            try
            {
                // 48kHz / 16bit / Stereo の出力フォーマットを WASAPI 側に要求（Windows 標準リサンプラで自動変換）
                var targetFormat = WasapiInterop.WAVEFORMATEX.CreatePcm16(TargetSampleRate, TargetChannels);
                bool isLoopback = false;

                if (_requestedMode == AudioCaptureMode.ProcessLoopback && _targetProcessId != 0)
                {
                    audioClient = TryActivateProcessLoopbackClient(_targetProcessId);
                    if (audioClient != null)
                    {
                        ActualMode = AudioCaptureMode.ProcessLoopback;
                        isLoopback = true;
                    }
                    else
                    {
                        Logger.Instance.Warn("Process Loopback の初期化に失敗したため、出力デバイス Loopback へフォールバックします (PID=" + _targetProcessId + ")");
                    }
                }

                if (audioClient == null)
                {
                    if (_requestedMode == AudioCaptureMode.MicrophoneCapture)
                    {
                        ActualMode = AudioCaptureMode.MicrophoneCapture;
                        isLoopback = false;
                        audioClient = ActivateEndpointClient(WasapiInterop.EDataFlow.eCapture, _deviceId);
                    }
                    else
                    {
                        ActualMode = AudioCaptureMode.OutputDeviceLoopback;
                        isLoopback = true;
                        audioClient = ActivateEndpointClient(WasapiInterop.EDataFlow.eRender, _deviceId);
                    }
                }

                if (audioClient == null)
                {
                    _initError = LocalizationService.Get("ErrAudioClientInitNull");
                    _initSucceeded = false;
                    _initDone.Set();
                    return;
                }

                uint flags = WasapiInterop.AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM |
                             WasapiInterop.AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;
                if (isLoopback)
                    flags |= WasapiInterop.AUDCLNT_STREAMFLAGS_LOOPBACK;

                // バッファ長 100ms（1,000,000 * 100ns）
                long bufferDuration = 1000000;
                IntPtr fmtPtr = Marshal.AllocCoTaskMem(Marshal.SizeOf(typeof(WasapiInterop.WAVEFORMATEX)));
                int hr;
                try
                {
                    Marshal.StructureToPtr(targetFormat, fmtPtr, false);
                    hr = audioClient.Initialize(
                        WasapiInterop.AUDCLNT_SHAREMODE_SHARED,
                        flags,
                        bufferDuration,
                        0,
                        fmtPtr,
                        IntPtr.Zero);
                }
                finally
                {
                    Marshal.FreeCoTaskMem(fmtPtr);
                }

                if (hr != 0)
                {
                    _initError = LocalizationService.Format("ErrAudioClientInitHr", hr);
                    _initSucceeded = false;
                    _initDone.Set();
                    return;
                }

                Guid captureClientIid = typeof(WasapiInterop.IAudioCaptureClient).GUID;
                object captureObj;
                hr = audioClient.GetService(ref captureClientIid, out captureObj);
                if (hr != 0 || captureObj == null)
                {
                    _initError = LocalizationService.Format("ErrAudioCaptureClientHr", hr);
                    _initSucceeded = false;
                    _initDone.Set();
                    return;
                }

                captureClient = (WasapiInterop.IAudioCaptureClient)captureObj;
                hr = audioClient.Start();
                if (hr != 0)
                {
                    _initError = LocalizationService.Format("ErrAudioClientStartHr", hr);
                    _initSucceeded = false;
                    _initDone.Set();
                    return;
                }

                started = true;
                _initSucceeded = true;
                _initDone.Set();

                byte[] tempBuf = new byte[TargetBytesPerSecond / 5]; // 200ms 分の作業バッファ

                while (!_stopRequested)
                {
                    uint packetFrames;
                    int nextHr = captureClient.GetNextPacketSize(out packetFrames);
                    if (nextHr != 0)
                        break;

                    if (packetFrames == 0)
                    {
                        Thread.Sleep(2);
                        continue;
                    }

                    while (packetFrames > 0 && !_stopRequested)
                    {
                        IntPtr dataPtr;
                        uint numFrames;
                        uint bufFlags;
                        ulong devPos;
                        ulong qpcPos;

                        int getHr = captureClient.GetBuffer(out dataPtr, out numFrames, out bufFlags, out devPos, out qpcPos);
                        if (getHr != 0)
                            break;

                        try
                        {
                            int byteCount = (int)numFrames * TargetBlockAlign;
                            if (byteCount > 0)
                            {
                                if (byteCount > tempBuf.Length)
                                    tempBuf = new byte[byteCount];

                                bool isSilent = (bufFlags & WasapiInterop.AUDCLNT_BUFFERFLAGS_SILENT) != 0 || dataPtr == IntPtr.Zero;
                                if (isSilent)
                                {
                                    Array.Clear(tempBuf, 0, byteCount);
                                }
                                else
                                {
                                    Marshal.Copy(dataPtr, tempBuf, 0, byteCount);
                                }

                                Interlocked.Exchange(ref _lastPacketTickMs, _uptimeClock.ElapsedMilliseconds);
                                EnqueueAudioBytes(tempBuf, byteCount);
                            }
                        }
                        finally
                        {
                            captureClient.ReleaseBuffer(numFrames);
                        }

                        if (captureClient.GetNextPacketSize(out packetFrames) != 0)
                            break;
                    }
                }
            }
            catch (Exception ex)
            {
                if (!_initDone.IsSet)
                {
                    _initError = LocalizationService.Format("ErrAudioStartEx", ex.Message);
                    _initSucceeded = false;
                    _initDone.Set();
                }
                else
                {
                    Logger.Instance.Warn("音声キャプチャ中にエラーが発生しました: " + ex.Message);
                }
            }
            finally
            {
                if (started && audioClient != null)
                {
                    try { audioClient.Stop(); } catch (Exception) { }
                }
                if (captureClient != null)
                {
                    try { Marshal.ReleaseComObject(captureClient); } catch (Exception) { }
                }
                if (audioClient != null)
                {
                    try { Marshal.ReleaseComObject(audioClient); } catch (Exception) { }
                }
            }
        }

        /// <summary>
        /// 指定したエンドポイント（または既定デバイス）から IAudioClient を生成する
        /// </summary>
        private static WasapiInterop.IAudioClient ActivateEndpointClient(WasapiInterop.EDataFlow flow, string deviceId)
        {
            WasapiInterop.IMMDeviceEnumerator enumerator = null;
            WasapiInterop.IMMDevice device = null;
            try
            {
                enumerator = (WasapiInterop.IMMDeviceEnumerator)new WasapiInterop.MMDeviceEnumeratorComObject();

                if (!string.IsNullOrWhiteSpace(deviceId))
                {
                    if (enumerator.GetDevice(deviceId, out device) != 0 || device == null)
                    {
                        Logger.Instance.Warn("指定オーディオデバイスが見つからないため既定デバイスへフォールバックします: " + deviceId);
                        device = null;
                    }
                }

                if (device == null)
                {
                    int defHr = enumerator.GetDefaultAudioEndpoint(flow, WasapiInterop.ERole.eConsole, out device);
                    if (defHr != 0 || device == null)
                        return null;
                }

                Guid audioClientIid = typeof(WasapiInterop.IAudioClient).GUID;
                object clientObj;
                int actHr = device.Activate(ref audioClientIid, WasapiInterop.CLSCTX_ALL, IntPtr.Zero, out clientObj);
                if (actHr != 0 || clientObj == null)
                    return null;

                return (WasapiInterop.IAudioClient)clientObj;
            }
            finally
            {
                if (device != null) Marshal.ReleaseComObject(device);
                if (enumerator != null) Marshal.ReleaseComObject(enumerator);
            }
        }

        /// <summary>
        /// Windows 10 2004+ の ActivateAudioInterfaceAsync を使って対象プロセスツリー限定の IAudioClient を生成する
        /// </summary>
        private static WasapiInterop.IAudioClient TryActivateProcessLoopbackClient(uint processId)
        {
            IntPtr paramsPtr = IntPtr.Zero;
            IntPtr propVarPtr = IntPtr.Zero;
            try
            {
                var activationParams = new WasapiInterop.AUDIOCLIENT_ACTIVATION_PARAMS
                {
                    ActivationType = WasapiInterop.AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK,
                    TargetProcessId = processId,
                    ProcessLoopbackMode = WasapiInterop.PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE
                };

                int paramsSize = Marshal.SizeOf(typeof(WasapiInterop.AUDIOCLIENT_ACTIVATION_PARAMS));
                paramsPtr = Marshal.AllocCoTaskMem(paramsSize);
                Marshal.StructureToPtr(activationParams, paramsPtr, false);

                var pv = new WasapiInterop.PROPVARIANT
                {
                    vt = WasapiInterop.VT_BLOB,
                    blobSize = (uint)paramsSize,
                    blobData = paramsPtr
                };

                propVarPtr = Marshal.AllocCoTaskMem(Marshal.SizeOf(typeof(WasapiInterop.PROPVARIANT)));
                Marshal.StructureToPtr(pv, propVarPtr, false);

                var handler = new WasapiInterop.AudioInterfaceCompletionHandler();
                Guid iid = typeof(WasapiInterop.IAudioClient).GUID;
                WasapiInterop.IActivateAudioInterfaceAsyncOperation asyncOp;
                int hr = WasapiInterop.ActivateAudioInterfaceAsync(
                    WasapiInterop.VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK,
                    ref iid,
                    propVarPtr,
                    handler,
                    out asyncOp);

                if (hr != 0)
                    return null;

                var client = handler.WaitForClient(2000);
                if (asyncOp != null) Marshal.ReleaseComObject(asyncOp);
                return client;
            }
            catch (Exception)
            {
                return null;
            }
            finally
            {
                if (propVarPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(propVarPtr);
                if (paramsPtr != IntPtr.Zero) Marshal.FreeCoTaskMem(paramsPtr);
            }
        }

        private void EnqueueAudioBytes(byte[] data, int count)
        {
            lock (_ringLock)
            {
                int cap = _ringBuffer.Length;
                if (count >= cap)
                {
                    // バッファより大きい場合は末尾 1 秒分のみ保持
                    Buffer.BlockCopy(data, count - cap, _ringBuffer, 0, cap);
                    _ringHead = 0;
                    _ringCount = cap;
                    return;
                }

                // 遅延が 1 秒を超えて溜まった場合のみ古いデータを捨てて破綻を防止（通常時は一切捨てない）
                int maxBuffered = TargetBytesPerSecond;
                int overflow = (_ringCount + count) - maxBuffered;
                if (overflow > 0)
                {
                    overflow = (overflow / TargetBlockAlign) * TargetBlockAlign;
                    if (overflow > _ringCount) overflow = _ringCount;
                    _ringHead = (_ringHead + overflow) % cap;
                    _ringCount -= overflow;
                }

                int writePos = (_ringHead + _ringCount) % cap;
                int firstPart = Math.Min(count, cap - writePos);
                Buffer.BlockCopy(data, 0, _ringBuffer, writePos, firstPart);
                if (count > firstPart)
                {
                    Buffer.BlockCopy(data, firstPart, _ringBuffer, 0, count - firstPart);
                }
                _ringCount += count;
            }
        }

        private int GetBufferedByteCount()
        {
            lock (_ringLock)
            {
                return _ringCount;
            }
        }

        private int DequeueAudioBytes(byte[] dest, int requestedBytes)
        {
            lock (_ringLock)
            {
                int toRead = Math.Min(requestedBytes, _ringCount);
                toRead = (toRead / TargetBlockAlign) * TargetBlockAlign;
                if (toRead <= 0)
                    return 0;

                int cap = _ringBuffer.Length;
                int firstPart = Math.Min(toRead, cap - _ringHead);
                Buffer.BlockCopy(_ringBuffer, _ringHead, dest, 0, firstPart);
                if (toRead > firstPart)
                {
                    Buffer.BlockCopy(_ringBuffer, 0, dest, firstPart, toRead - firstPart);
                }
                _ringHead = (_ringHead + toRead) % cap;
                _ringCount -= toRead;
                return toRead;
            }
        }

        /// <summary>
        /// FFmpeg が名前付きパイプへ接続した後、実音声パケットを一切ゼロ分割せずに連続送信するループ。
        /// WASAPI からのパケット供給が完全に途絶えた無音区間のみ、映像時計に合わせて無音フレームを補完する。
        /// </summary>
        private void PipeWriterThreadMain()
        {
            var pipe = _pipeServer;
            var cts = _stopCts;
            if (pipe == null || cts == null)
                return;

            var token = cts.Token;
            try
            {
                try
                {
                    pipe.WaitForConnectionAsync(token).GetAwaiter().GetResult();
                }
                catch (Exception)
                {
                    return;
                }

                // 映像側の t=0 基準時計がセットされるのを最大 500ms 待機（通常は接続前に完了済み）
                try
                {
                    _originReady.Wait(500, token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                var syncClock = _syncClock ?? Stopwatch.StartNew();
                long totalBytesSent = 0;
                const int chunkBytes = (TargetSampleRate / 50) * TargetBlockAlign;          // 20ms = 3,840 bytes
                const int silenceCushionBytes = (TargetSampleRate / 50) * TargetBlockAlign; // 20ms クッション
                const long silenceThresholdMs = 120;                                        // 120ms 以上パケット無しで無音区間と判定
                byte[] writeBuf = new byte[chunkBytes * 4];                                 // 最大 80ms まとめて書き出し

                while (!_stopRequested && !token.IsCancellationRequested)
                {
                    int available = GetBufferedByteCount();

                    if (available >= chunkBytes)
                    {
                        // 実音声が 20ms 分以上ある場合は、ゼロ埋めを一切混ぜず実音声のみをそのまま送る
                        int read = DequeueAudioBytes(writeBuf, Math.Min(available, writeBuf.Length));
                        if (read > 0)
                        {
                            if (!WritePipeChunk(pipe, writeBuf, read, token))
                                break;
                            totalBytesSent += read;
                        }
                        continue;
                    }

                    long msSinceLastPacket = _uptimeClock.ElapsedMilliseconds - Interlocked.Read(ref _lastPacketTickMs);
                    if (msSinceLastPacket >= silenceThresholdMs)
                    {
                        // 無音区間へ移行：端数の実音声が残っていれば先に吐き出す
                        if (available >= TargetBlockAlign)
                        {
                            int read = DequeueAudioBytes(writeBuf, available);
                            if (read > 0)
                            {
                                if (!WritePipeChunk(pipe, writeBuf, read, token))
                                    break;
                                totalBytesSent += read;
                            }
                            continue;
                        }

                        // 映像側の共通時計（syncClock）に追従する分だけ無音フレームを送出
                        long expectedBytes = (long)(syncClock.Elapsed.TotalSeconds * TargetSampleRate) * TargetBlockAlign - silenceCushionBytes;
                        long missing = expectedBytes - totalBytesSent;
                        if (missing >= chunkBytes)
                        {
                            int silBytes = (int)Math.Min(missing, writeBuf.Length);
                            silBytes = (silBytes / TargetBlockAlign) * TargetBlockAlign;
                            if (silBytes > 0)
                            {
                                Array.Clear(writeBuf, 0, silBytes);
                                if (!WritePipeChunk(pipe, writeBuf, silBytes, token))
                                    break;
                                totalBytesSent += silBytes;
                            }
                        }
                        else
                        {
                            Thread.Sleep(4);
                        }
                    }
                    else
                    {
                        // 音声再生中のパケット到着待ち：絶対にゼロ埋めせず次の実パケットを待つ
                        Thread.Sleep(2);
                    }
                }
            }
            catch (Exception ex)
            {
                if (!_stopRequested)
                {
                    Logger.Instance.Warn("音声パイプ書き込みスレッドで予期せぬ例外が発生しました: " + ex.Message);
                }
            }
            finally
            {
                // ライタースレッド自身がパイプを安全に閉じて FFmpeg へ EOF を通知する
                var toDispose = Interlocked.Exchange(ref _pipeServer, null);
                if (toDispose != null)
                {
                    try { toDispose.Dispose(); } catch (Exception) { }
                }
            }
        }

        private static bool WritePipeChunk(NamedPipeServerStream pipe, byte[] buffer, int count, CancellationToken token)
        {
            try
            {
                pipe.WriteAsync(buffer, 0, count, token).GetAwaiter().GetResult();
                return true;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (IOException)
            {
                return false;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            Stop();
            _originReady.Dispose();
            _initDone.Dispose();
        }
    }

    /// <summary>
    /// WASAPI / MMDevice / Process Loopback 用 COM Interop 定義（外部 NuGet 依存なし）
    /// </summary>
    internal static class WasapiInterop
    {
        public const uint DEVICE_STATE_ACTIVE = 0x00000001;
        public const uint STGM_READ = 0x00000000;
        public const uint CLSCTX_ALL = 0x17;
        public const int AUDCLNT_SHAREMODE_SHARED = 0;
        public const uint AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000;
        public const uint AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM = 0x80000000;
        public const uint AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY = 0x08000000;
        public const uint AUDCLNT_BUFFERFLAGS_SILENT = 0x2;

        public const string VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK = "VAD\\Process_Loopback";
        public const int AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK = 1;
        public const int PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE = 0;
        public const ushort VT_LPWSTR = 31;
        public const ushort VT_BLOB = 65;

        public static readonly PROPERTYKEY PKEY_Device_FriendlyName = new PROPERTYKEY
        {
            fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"),
            pid = 14
        };

        public enum EDataFlow
        {
            eRender = 0,
            eCapture = 1,
            eAll = 2
        }

        public enum ERole
        {
            eConsole = 0,
            eMultimedia = 1,
            eCommunications = 2
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct PROPERTYKEY
        {
            public Guid fmtid;
            public uint pid;
        }

        [StructLayout(LayoutKind.Explicit, Size = 24)]
        public struct PROPVARIANT
        {
            [FieldOffset(0)] public ushort vt;
            [FieldOffset(8)] public IntPtr pointerValue;
            [FieldOffset(8)] public uint blobSize;
            [FieldOffset(16)] public IntPtr blobData;

            public string GetStringValue()
            {
                if (vt == VT_LPWSTR && pointerValue != IntPtr.Zero)
                    return Marshal.PtrToStringUni(pointerValue);
                return null;
            }
        }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        public struct WAVEFORMATEX
        {
            public ushort wFormatTag;
            public ushort nChannels;
            public uint nSamplesPerSec;
            public uint nAvgBytesPerSec;
            public ushort nBlockAlign;
            public ushort wBitsPerSample;
            public ushort cbSize;

            public static WAVEFORMATEX CreatePcm16(int sampleRate, int channels)
            {
                ushort blockAlign = (ushort)(channels * 2);
                return new WAVEFORMATEX
                {
                    wFormatTag = 1, // WAVE_FORMAT_PCM
                    nChannels = (ushort)channels,
                    nSamplesPerSec = (uint)sampleRate,
                    nBlockAlign = blockAlign,
                    nAvgBytesPerSec = (uint)(sampleRate * blockAlign),
                    wBitsPerSample = 16,
                    cbSize = 0
                };
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct AUDIOCLIENT_ACTIVATION_PARAMS
        {
            public int ActivationType;
            public uint TargetProcessId;
            public int ProcessLoopbackMode;
        }

        [DllImport("ole32.dll")]
        public static extern int PropVariantClear(ref PROPVARIANT pvar);

        [DllImport("mmdevapi.dll", ExactSpelling = true, PreserveSig = true)]
        public static extern int ActivateAudioInterfaceAsync(
            [MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath,
            ref Guid riid,
            IntPtr activationParams,
            IActivateAudioInterfaceCompletionHandler completionHandler,
            out IActivateAudioInterfaceAsyncOperation activationOperation);

        [ComImport]
        [Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
        public class MMDeviceEnumeratorComObject
        {
        }

        [ComImport]
        [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IMMDeviceEnumerator
        {
            [PreserveSig]
            int EnumAudioEndpoints(EDataFlow dataFlow, uint dwStateMask, out IMMDeviceCollection ppDevices);

            [PreserveSig]
            int GetDefaultAudioEndpoint(EDataFlow dataFlow, ERole role, out IMMDevice ppEndpoint);

            [PreserveSig]
            int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string pwstrId, out IMMDevice ppDevice);
        }

        [ComImport]
        [Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IMMDeviceCollection
        {
            [PreserveSig]
            int GetCount(out uint pcDevices);

            [PreserveSig]
            int Item(uint nDevice, out IMMDevice ppDevice);
        }

        [ComImport]
        [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IMMDevice
        {
            [PreserveSig]
            int Activate(ref Guid iid, uint dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);

            [PreserveSig]
            int OpenPropertyStore(uint stgmAccess, out IPropertyStore ppProperties);

            [PreserveSig]
            int GetId([MarshalAs(UnmanagedType.LPWStr)] out string ppstrId);
        }

        [ComImport]
        [Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IPropertyStore
        {
            [PreserveSig]
            int GetCount(out uint cProps);

            [PreserveSig]
            int GetAt(uint iProp, out PROPERTYKEY pkey);

            [PreserveSig]
            int GetValue(ref PROPERTYKEY key, out PROPVARIANT pv);
        }

        [ComImport]
        [Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IAudioClient
        {
            [PreserveSig]
            int Initialize(int ShareMode, uint StreamFlags, long hnsBufferDuration, long hnsPeriodicity, IntPtr pFormat, IntPtr AudioSessionGuid);

            [PreserveSig]
            int GetBufferSize(out uint pNumBufferFrames);

            [PreserveSig]
            int GetStreamLatency(out long phnsLatency);

            [PreserveSig]
            int GetCurrentPadding(out uint pNumPaddingFrames);

            [PreserveSig]
            int IsFormatSupported(int ShareMode, IntPtr pFormat, out IntPtr ppClosestMatch);

            [PreserveSig]
            int GetMixFormat(out IntPtr ppDeviceFormat);

            [PreserveSig]
            int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);

            [PreserveSig]
            int Start();

            [PreserveSig]
            int Stop();

            [PreserveSig]
            int Reset();

            [PreserveSig]
            int SetEventHandle(IntPtr eventHandle);

            [PreserveSig]
            int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
        }

        [ComImport]
        [Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IAudioCaptureClient
        {
            [PreserveSig]
            int GetBuffer(out IntPtr ppData, out uint pNumFramesToRead, out uint pdwFlags, out ulong pu64DevicePosition, out ulong pu64QPCPosition);

            [PreserveSig]
            int ReleaseBuffer(uint NumFramesRead);

            [PreserveSig]
            int GetNextPacketSize(out uint pNumFramesInNextPacket);
        }

        [ComImport]
        [Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IActivateAudioInterfaceAsyncOperation
        {
            [PreserveSig]
            int GetActivateResult(out int activateResult, [MarshalAs(UnmanagedType.IUnknown)] out object activatedInterface);
        }

        [ComImport]
        [Guid("94EA2B94-E9CC-49E0-C0FF-EE64CA8F5B90")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IAgileObject
        {
        }

        [ComImport]
        [Guid("41D949AB-9862-444A-80F6-C261334DA5EB")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IActivateAudioInterfaceCompletionHandler
        {
            [PreserveSig]
            int ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation);
        }

        [ComVisible(true)]
        [ClassInterface(ClassInterfaceType.None)]
        public sealed class AudioInterfaceCompletionHandler : IActivateAudioInterfaceCompletionHandler, IAgileObject
        {
            private readonly ManualResetEventSlim _completed = new ManualResetEventSlim(false);
            private IAudioClient _client;

            public int ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation)
            {
                try
                {
                    int hr;
                    object obj;
                    if (activateOperation.GetActivateResult(out hr, out obj) == 0 && hr == 0 && obj != null)
                    {
                        _client = obj as IAudioClient;
                    }
                }
                catch (Exception)
                {
                    _client = null;
                }
                finally
                {
                    _completed.Set();
                }
                return 0;
            }

            public IAudioClient WaitForClient(int timeoutMs)
            {
                _completed.Wait(timeoutMs);
                return _client;
            }
        }
    }
}
