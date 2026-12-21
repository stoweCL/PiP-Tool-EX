using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using PiP_Tool.Native;
using PiP_Tool.Shared;

namespace PiP_Tool.Services
{
    /// <summary>
    /// Windows Graphics Capture (WGC) API を純粋な C# COM / WinRT vtable 呼び出しで利用する
    /// 単一ウィンドウ向け高速キャプチャクラス。
    /// - 対象ウィンドウが仮想デスクトップ 2 などの非アクティブ画面上や他ウィンドウの裏にあっても、
    ///   DWM のコンポジション済み映像を 60fps で低遅延取得できる。
    /// - NuGet パッケージを追加せず、combase.dll / d3d11.dll のみで動作する。
    /// - Windows 10 1809 未満など非対応環境や初期化失敗時は例外を外に漏らさず false を返し、
    ///   呼び出し元で DXGI / PrintWindow / BitBlt へ安全にフォールバックさせる。
    /// </summary>
    internal sealed class WgcWindowCapturer : IDisposable
    {
        // IUnknown / IInspectable 基底スロット
        private const int SlotQueryInterface = 0;
        private const int SlotRelease = 2;

        // ID3D11Device / ID3D11DeviceContext / ID3D11Texture2D スロット
        private const int SlotCreateTexture2D = 5;
        private const int SlotTexture2DGetDesc = 10;
        private const int SlotMap = 14;
        private const int SlotUnmap = 15;
        private const int SlotCopySubresourceRegion = 46;

        // WinRT / WGC インターフェーススロット
        private const int SlotInteropCreateForWindow = 3;          // IGraphicsCaptureItemInterop : IUnknown
        private const int SlotCaptureItemGetSize = 7;              // IGraphicsCaptureItem : IInspectable
        private const int SlotFramePoolStaticsCreateFree = 6;      // IDirect3D11CaptureFramePoolStatics2 : IInspectable
        private const int SlotFramePoolRecreate = 6;               // IDirect3D11CaptureFramePool : IInspectable
        private const int SlotFramePoolTryGetNextFrame = 7;        // IDirect3D11CaptureFramePool : IInspectable
        private const int SlotFramePoolCreateSession = 10;         // IDirect3D11CaptureFramePool : IInspectable
        private const int SlotSessionStartCapture = 6;             // IGraphicsCaptureSession : IInspectable
        private const int SlotSession2PutIsCursorCapture = 7;      // IGraphicsCaptureSession2 : IInspectable
        private const int SlotSession3PutIsBorderRequired = 7;     // IGraphicsCaptureSession3 : IInspectable
        private const int SlotFrameGetSurface = 6;                 // IDirect3D11CaptureFrame : IInspectable
        private const int SlotFrameGetContentSize = 8;             // IDirect3D11CaptureFrame : IInspectable
        private const int SlotDxgiAccessGetInterface = 3;          // IDirect3DDxgiInterfaceAccess : IUnknown
        private const int SlotClosableClose = 6;                   // IClosable : IInspectable

        private const int DriverTypeHardware = 1;
        private const uint D3D11SdkVersion = 7;
        private const uint D3D11CreateDeviceBgraSupport = 0x20;    // D3D11_CREATE_DEVICE_BGRA_SUPPORT
        private const uint UsageStaging = 3;                       // D3D11_USAGE_STAGING
        private const uint CpuAccessRead = 0x00020000;             // D3D11_CPU_ACCESS_READ
        private const uint MapRead = 1;                            // D3D11_MAP_READ
        private const int FmtB8G8R8A8Unorm = 87;                   // DXGI_FORMAT_B8G8R8A8_UNORM
        private const int PoolBufferCount = 2;
        private const int RoInitMultiThreaded = 1;
        private const int RpcEChangedMode = unchecked((int)0x80010106);

        private const string GraphicsCaptureItemClass = "Windows.Graphics.Capture.GraphicsCaptureItem";
        private const string FramePoolClass = "Windows.Graphics.Capture.Direct3D11CaptureFramePool";

        private static readonly Guid IID_IDXGIDevice = new Guid("54EC77FA-1377-44E6-8C32-88FD5F44C84C");
        private static readonly Guid IID_ID3D11Texture2D = new Guid("6F15AAF2-D208-4E89-9AB4-489535D34F9C");
        private static readonly Guid IID_IGraphicsCaptureItemInterop = new Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356");
        private static readonly Guid IID_IGraphicsCaptureItem = new Guid("79C3F95B-31F7-4EC2-A464-632EF5D30760");
        private static readonly Guid IID_IDirect3D11CaptureFramePoolStatics2 = new Guid("589B103F-6BBC-5DF5-A991-02E28B3B66D5");
        private static readonly Guid IID_IDirect3D11CaptureFramePool = new Guid("24EB6D22-1975-422E-82E7-780DBD8DDF24");
        private static readonly Guid IID_IGraphicsCaptureSession = new Guid("814E42A9-F70F-4AD7-939B-FDDCC6EB880D");
        private static readonly Guid IID_IGraphicsCaptureSession2 = new Guid("2C39AE40-7D2E-5044-804E-8B6799D4CF9E");
        private static readonly Guid IID_IGraphicsCaptureSession3 = new Guid("F2CDD966-22AE-5EA1-9596-3A289344C3BE");
        private static readonly Guid IID_IDirect3D11CaptureFrame = new Guid("FA50C623-38DA-4B32-ACF3-FA9734AD800E");
        private static readonly Guid IID_IDirect3DDxgiInterfaceAccess = new Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1");
        private static readonly Guid IID_IClosable = new Guid("30D5A829-7FA4-4026-83BB-D75BAE4EA99E");

        private IntPtr _targetHwnd;
        private IntPtr _d3dDevice;
        private IntPtr _d3dContext;
        private IntPtr _winrtDevice;
        private IntPtr _captureItem;
        private IntPtr _framePool;
        private IntPtr _session;
        private IntPtr _stagingTex;

        private SizeInt32 _poolSize;
        private int _stagingW;
        private int _stagingH;
        private int _lastDstX;
        private int _lastDstY;
        private int _lastCopyW;
        private int _lastCopyH;
        private int _lastOutW;
        private int _lastOutH;
        private bool _hasStagingFrame;
        private bool _sessionFailed;
        private bool _disposed;
        private long _nextRetryTick;

        [ThreadStatic]
        private static bool _threadRoInitialized;

        private CreateTexture2DDelegate _fnCreateTexture2D;
        private CopySubresourceRegionDelegate _fnCopySubresourceRegion;
        private MapDelegate _fnMap;
        private UnmapDelegate _fnUnmap;
        private FramePoolRecreateDelegate _fnRecreate;
        private FramePoolTryGetNextFrameDelegate _fnTryGetNextFrame;

        /// <summary>
        /// 指定ウィンドウの最新フレームを WGC で取得し、cropRegion（GetWindowRect 左上基準の物理ピクセル）を切り抜いて destBuffer へ書き込む。
        /// </summary>
        /// <param name="hwnd">対象ウィンドウハンドル</param>
        /// <param name="cropRegion">ウィンドウ左上基準の切り抜き領域</param>
        /// <param name="destBuffer">出力 BGRA32 トップダウンバッファ</param>
        /// <param name="waitMs">新フレーム到着の最大待機時間（ミリ秒）。0 の場合は非ブロッキング。</param>
        /// <returns>成功時は true、未対応・初期化失敗・初回フレーム未到着時は false</returns>
        public bool TryCapture(IntPtr hwnd, NativeStructs.Rect cropRegion, byte[] destBuffer, int waitMs)
        {
            if (_disposed || hwnd == IntPtr.Zero || destBuffer == null)
                return false;

            int outW = cropRegion.Width;
            int outH = cropRegion.Height;
            if (outW <= 0 || outH <= 0 || destBuffer.Length < outW * outH * 4)
                return false;

            try
            {
                if (_targetHwnd != hwnd || _framePool == IntPtr.Zero || _session == IntPtr.Zero)
                {
                    if (_sessionFailed && _targetHwnd == hwnd && Stopwatch.GetTimestamp() < _nextRetryTick)
                        return false;

                    StopSession();
                    if (!InitializeForWindow(hwnd))
                    {
                        _targetHwnd = hwnd;
                        _sessionFailed = true;
                        _nextRetryTick = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 2;
                        return false;
                    }
                    _sessionFailed = false;
                }

                // 新規フレームを取得（複数溜まっていれば最新のみ採用し、古いフレームは必ず Close + Release）
                IntPtr latestFrame = AcquireLatestFrame(waitMs);

                if (latestFrame != IntPtr.Zero)
                {
                    try
                    {
                        if (!CopyFrameToStaging(hwnd, latestFrame, cropRegion, outW, outH))
                            return false;
                    }
                    finally
                    {
                        CloseAndRelease(ref latestFrame);
                    }
                }
                else
                {
                    // 待機時間内に新フレームが来なかった場合は前回のステージングフレームを再利用（静止画等）
                    if (!_hasStagingFrame || _lastOutW != outW || _lastOutH != outH)
                        return false;
                }

                return ReadStagingToBuffer(destBuffer, outW, outH);
            }
            catch (Exception ex)
            {
                Logger.Instance.Warn("WGC キャプチャで例外が発生しました（フォールバックします）: " + ex.Message);
                StopSession();
                _targetHwnd = hwnd;
                _sessionFailed = true;
                _nextRetryTick = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 2;
                return false;
            }
        }

        /// <summary>
        /// 現在の WGC キャプチャセッションを停止し、GPU リソースと OS 側のキャプチャ枠を即座に解放する。
        /// </summary>
        public void StopSession()
        {
            CloseAndRelease(ref _session);
            CloseAndRelease(ref _framePool);
            SafeRelease(ref _captureItem);
            SafeRelease(ref _stagingTex);
            SafeRelease(ref _winrtDevice);
            SafeRelease(ref _d3dContext);
            SafeRelease(ref _d3dDevice);

            _fnCreateTexture2D = null;
            _fnCopySubresourceRegion = null;
            _fnMap = null;
            _fnUnmap = null;
            _fnRecreate = null;
            _fnTryGetNextFrame = null;

            _targetHwnd = IntPtr.Zero;
            _poolSize = default(SizeInt32);
            _stagingW = 0;
            _stagingH = 0;
            _lastDstX = 0;
            _lastDstY = 0;
            _lastCopyW = 0;
            _lastCopyH = 0;
            _lastOutW = 0;
            _lastOutH = 0;
            _hasStagingFrame = false;
            _sessionFailed = false;
            _nextRetryTick = 0;
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            StopSession();
        }

        private bool InitializeForWindow(IntPtr hwnd)
        {
            // 各スレッドで 1 度だけ WinRT を初期化する（別スレッドで RoUninitialize しないよう ThreadStatic 管理）
            if (!_threadRoInitialized)
            {
                int roHr = RoInitialize(RoInitMultiThreaded);
                if (roHr == 0 || roHr == 1 || roHr == RpcEChangedMode)
                {
                    _threadRoInitialized = true;
                }
                else if (roHr < 0)
                {
                    Logger.Instance.Warn("WGC: RoInitialize に失敗しました (0x" + roHr.ToString("X8") + ")");
                    return false;
                }
            }

            IntPtr d3dDevice = IntPtr.Zero;
            IntPtr d3dContext = IntPtr.Zero;
            IntPtr dxgiDevice = IntPtr.Zero;
            IntPtr winrtDevice = IntPtr.Zero;
            IntPtr itemInterop = IntPtr.Zero;
            IntPtr captureItem = IntPtr.Zero;
            IntPtr poolStatics = IntPtr.Zero;
            IntPtr framePool = IntPtr.Zero;
            IntPtr session = IntPtr.Zero;

            try
            {
                // WGC / Win2D 相互運用に必須の BGRA サポートフラグ付きで D3D11 デバイスを作成
                int featureLevel;
                int hr = D3D11CreateDevice(
                    IntPtr.Zero, DriverTypeHardware, IntPtr.Zero, D3D11CreateDeviceBgraSupport,
                    IntPtr.Zero, 0, D3D11SdkVersion,
                    out d3dDevice, out featureLevel, out d3dContext);
                if (hr != 0 || d3dDevice == IntPtr.Zero || d3dContext == IntPtr.Zero)
                    return false;

                var qiDevice = GetVtableDelegate<QueryInterfaceDelegate>(d3dDevice, SlotQueryInterface);
                Guid dxgiIid = IID_IDXGIDevice;
                if (qiDevice(d3dDevice, ref dxgiIid, out dxgiDevice) != 0 || dxgiDevice == IntPtr.Zero)
                    return false;

                if (CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice, out winrtDevice) != 0 || winrtDevice == IntPtr.Zero)
                    return false;

                // GraphicsCaptureItemInterop::CreateForWindow
                if (!GetActivationFactory(GraphicsCaptureItemClass, IID_IGraphicsCaptureItemInterop, out itemInterop))
                    return false;

                var createForWindow = GetVtableDelegate<CreateForWindowDelegate>(itemInterop, SlotInteropCreateForWindow);
                Guid itemIid = IID_IGraphicsCaptureItem;
                if (createForWindow(itemInterop, hwnd, ref itemIid, out captureItem) != 0 || captureItem == IntPtr.Zero)
                    return false;

                var getSize = GetVtableDelegate<CaptureItemGetSizeDelegate>(captureItem, SlotCaptureItemGetSize);
                SizeInt32 size;
                if (getSize(captureItem, out size) != 0 || size.Width <= 0 || size.Height <= 0)
                    return false;

                // Direct3D11CaptureFramePoolStatics2::CreateFreeThreaded（メッセージループ不要でバックグラウンド動作）
                if (!GetActivationFactory(FramePoolClass, IID_IDirect3D11CaptureFramePoolStatics2, out poolStatics))
                    return false;

                var createFree = GetVtableDelegate<FramePoolCreateFreeThreadedDelegate>(poolStatics, SlotFramePoolStaticsCreateFree);
                if (createFree(poolStatics, winrtDevice, FmtB8G8R8A8Unorm, PoolBufferCount, size, out framePool) != 0 || framePool == IntPtr.Zero)
                    return false;

                var createSession = GetVtableDelegate<FramePoolCreateSessionDelegate>(framePool, SlotFramePoolCreateSession);
                if (createSession(framePool, captureItem, out session) != 0 || session == IntPtr.Zero)
                    return false;

                // カーソル描画は無効化（DXGI / PrintWindow と仕様統一）
                TryConfigureSessionOptional(session);

                var startCapture = GetVtableDelegate<SessionStartCaptureDelegate>(session, SlotSessionStartCapture);
                if (startCapture(session) != 0)
                    return false;

                // フィールドへ移譲
                _d3dDevice = d3dDevice; d3dDevice = IntPtr.Zero;
                _d3dContext = d3dContext; d3dContext = IntPtr.Zero;
                _winrtDevice = winrtDevice; winrtDevice = IntPtr.Zero;
                _captureItem = captureItem; captureItem = IntPtr.Zero;
                _framePool = framePool; framePool = IntPtr.Zero;
                _session = session; session = IntPtr.Zero;
                _targetHwnd = hwnd;
                _poolSize = size;

                _fnCreateTexture2D = GetVtableDelegate<CreateTexture2DDelegate>(_d3dDevice, SlotCreateTexture2D);
                _fnCopySubresourceRegion = GetVtableDelegate<CopySubresourceRegionDelegate>(_d3dContext, SlotCopySubresourceRegion);
                _fnMap = GetVtableDelegate<MapDelegate>(_d3dContext, SlotMap);
                _fnUnmap = GetVtableDelegate<UnmapDelegate>(_d3dContext, SlotUnmap);
                _fnRecreate = GetVtableDelegate<FramePoolRecreateDelegate>(_framePool, SlotFramePoolRecreate);
                _fnTryGetNextFrame = GetVtableDelegate<FramePoolTryGetNextFrameDelegate>(_framePool, SlotFramePoolTryGetNextFrame);

                Logger.Instance.Info("FrameCapture: WGC ウィンドウキャプチャを初期化しました (" + size.Width + "x" + size.Height + ")");
                return true;
            }
            catch (Exception ex)
            {
                Logger.Instance.Warn("WGC 初期化に失敗しました（他方式へフォールバック）: " + ex.Message);
                return false;
            }
            finally
            {
                CloseAndRelease(ref session);
                CloseAndRelease(ref framePool);
                SafeRelease(ref poolStatics);
                SafeRelease(ref captureItem);
                SafeRelease(ref itemInterop);
                SafeRelease(ref winrtDevice);
                SafeRelease(ref dxgiDevice);
                SafeRelease(ref d3dContext);
                SafeRelease(ref d3dDevice);
            }
        }

        private static void TryConfigureSessionOptional(IntPtr session)
        {
            var qi = GetVtableDelegate<QueryInterfaceDelegate>(session, SlotQueryInterface);

            // IGraphicsCaptureSession2: カーソル非表示
            IntPtr session2 = IntPtr.Zero;
            try
            {
                Guid iid2 = IID_IGraphicsCaptureSession2;
                if (qi(session, ref iid2, out session2) == 0 && session2 != IntPtr.Zero)
                {
                    var putCursor = GetVtableDelegate<SessionPutBoolDelegate>(session2, SlotSession2PutIsCursorCapture);
                    putCursor(session2, false);
                }
            }
            catch (Exception) { }
            finally
            {
                SafeRelease(ref session2);
            }

            // IGraphicsCaptureSession3: キャプチャ枠（黄色ボーダー）非表示を試行（非対応 OS では無視）
            IntPtr session3 = IntPtr.Zero;
            try
            {
                Guid iid3 = IID_IGraphicsCaptureSession3;
                if (qi(session, ref iid3, out session3) == 0 && session3 != IntPtr.Zero)
                {
                    var putBorder = GetVtableDelegate<SessionPutBoolDelegate>(session3, SlotSession3PutIsBorderRequired);
                    int borderHr = putBorder(session3, false);
                    if (borderHr != 0)
                    {
                        Logger.Instance.Info("WGC: IsBorderRequired(false) が非ゼロ HRESULT を返しました (0x" + borderHr.ToString("X8") + ")");
                    }
                }
            }
            catch (Exception) { }
            finally
            {
                SafeRelease(ref session3);
            }
        }

        private IntPtr AcquireLatestFrame(int waitMs)
        {
            IntPtr latest = DrainToLatestFrame();
            if (latest != IntPtr.Zero || waitMs <= 0)
                return latest;

            long deadline = Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * (waitMs / 1000.0));
            while (Stopwatch.GetTimestamp() < deadline)
            {
                System.Threading.Thread.Sleep(1);
                latest = DrainToLatestFrame();
                if (latest != IntPtr.Zero)
                    return latest;
            }
            return IntPtr.Zero;
        }

        private IntPtr DrainToLatestFrame()
        {
            IntPtr latest = IntPtr.Zero;
            while (true)
            {
                IntPtr next;
                int hr = _fnTryGetNextFrame(_framePool, out next);
                if (hr != 0 || next == IntPtr.Zero)
                    break;

                if (latest != IntPtr.Zero)
                {
                    CloseAndRelease(ref latest);
                }
                latest = next;
            }
            return latest;
        }

        private bool CopyFrameToStaging(IntPtr hwnd, IntPtr frame, NativeStructs.Rect cropRegion, int outW, int outH)
        {
            IntPtr surface = IntPtr.Zero;
            IntPtr dxgiAccess = IntPtr.Zero;
            IntPtr srcTex = IntPtr.Zero;
            try
            {
                var getContentSize = GetVtableDelegate<FrameGetContentSizeDelegate>(frame, SlotFrameGetContentSize);
                SizeInt32 contentSize;
                if (getContentSize(frame, out contentSize) != 0 || contentSize.Width <= 0 || contentSize.Height <= 0)
                    return false;

                var getSurface = GetVtableDelegate<FrameGetSurfaceDelegate>(frame, SlotFrameGetSurface);
                if (getSurface(frame, out surface) != 0 || surface == IntPtr.Zero)
                    return false;

                var qiSurface = GetVtableDelegate<QueryInterfaceDelegate>(surface, SlotQueryInterface);
                Guid accessIid = IID_IDirect3DDxgiInterfaceAccess;
                if (qiSurface(surface, ref accessIid, out dxgiAccess) != 0 || dxgiAccess == IntPtr.Zero)
                    return false;

                var getInterface = GetVtableDelegate<DxgiAccessGetInterfaceDelegate>(dxgiAccess, SlotDxgiAccessGetInterface);
                Guid texIid = IID_ID3D11Texture2D;
                if (getInterface(dxgiAccess, ref texIid, out srcTex) != 0 || srcTex == IntPtr.Zero)
                    return false;

                var getDesc = GetVtableDelegate<Texture2DGetDescDelegate>(srcTex, SlotTexture2DGetDesc);
                D3D11Texture2DDesc srcDesc;
                getDesc(srcTex, out srcDesc);

                int validW = Math.Min((int)srcDesc.Width, contentSize.Width);
                int validH = Math.Min((int)srcDesc.Height, contentSize.Height);
                if (validW <= 0 || validH <= 0)
                    return false;

                // WGC のテクスチャ原点は DWMWA_EXTENDED_FRAME_BOUNDS 左上。
                // cropRegion は GetWindowRect 左上基準なので、不可視リサイズ枠分のオフセットを差し引く。
                int offsetX = 0;
                int offsetY = 0;
                if (NativeMethods.GetWindowRect(hwnd, out var winRect)
                    && NativeMethods.DwmGetWindowAttribute(
                        hwnd, DWMWINDOWATTRIBUTE.ExtendedFrameBounds, out NativeStructs.Rect extRect,
                        Marshal.SizeOf(typeof(NativeStructs.Rect))) == 0)
                {
                    offsetX = extRect.Left - winRect.Left;
                    offsetY = extRect.Top - winRect.Top;
                }

                int srcLeft = cropRegion.Left - offsetX;
                int srcTop = cropRegion.Top - offsetY;
                int srcRight = srcLeft + outW;
                int srcBottom = srcTop + outH;

                int copyLeft = Math.Max(0, srcLeft);
                int copyTop = Math.Max(0, srcTop);
                int copyRight = Math.Min(validW, srcRight);
                int copyBottom = Math.Min(validH, srcBottom);

                int copyW = copyRight - copyLeft;
                int copyH = copyBottom - copyTop;

                if (copyW > 0 && copyH > 0)
                {
                    if (!EnsureStagingTexture(copyW, copyH))
                        return false;

                    var box = new D3D11Box
                    {
                        Left = (uint)copyLeft,
                        Top = (uint)copyTop,
                        Front = 0,
                        Right = (uint)copyRight,
                        Bottom = (uint)copyBottom,
                        Back = 1
                    };

                    _fnCopySubresourceRegion(_d3dContext, _stagingTex, 0, 0, 0, 0, srcTex, 0, ref box);
                    _lastDstX = copyLeft - srcLeft;
                    _lastDstY = copyTop - srcTop;
                    _lastCopyW = copyW;
                    _lastCopyH = copyH;
                }
                else
                {
                    _lastDstX = 0;
                    _lastDstY = 0;
                    _lastCopyW = 0;
                    _lastCopyH = 0;
                }

                _lastOutW = outW;
                _lastOutH = outH;
                _hasStagingFrame = true;

                // 対象ウィンドウがリサイズされた場合はフレームプールを再作成
                if (contentSize.Width != _poolSize.Width || contentSize.Height != _poolSize.Height)
                {
                    try
                    {
                        if (_fnRecreate(_framePool, _winrtDevice, FmtB8G8R8A8Unorm, PoolBufferCount, contentSize) == 0)
                        {
                            _poolSize = contentSize;
                        }
                    }
                    catch (Exception) { }
                }

                return true;
            }
            finally
            {
                SafeRelease(ref srcTex);
                SafeRelease(ref dxgiAccess);
                SafeRelease(ref surface);
            }
        }

        private bool ReadStagingToBuffer(byte[] destBuffer, int outW, int outH)
        {
            int dstStride = outW * 4;

            // 範囲外が混じる場合は先に黒で埋める
            if (_lastDstX > 0 || _lastDstY > 0 || _lastCopyW < outW || _lastCopyH < outH)
            {
                Array.Clear(destBuffer, 0, outW * outH * 4);
            }

            if (_lastCopyW <= 0 || _lastCopyH <= 0 || _stagingTex == IntPtr.Zero)
                return true;

            D3D11MappedSubresource mapped;
            int mapHr = _fnMap(_d3dContext, _stagingTex, 0, MapRead, 0, out mapped);
            if (mapHr != 0 || mapped.Data == IntPtr.Zero)
            {
                StopSession();
                return false;
            }

            try
            {
                int copyRowBytes = _lastCopyW * 4;
                int srcPitch = (int)mapped.RowPitch;

                if (_lastDstX == 0 && _lastDstY == 0 && _lastCopyW == outW && _lastCopyH == outH && srcPitch == dstStride)
                {
                    Marshal.Copy(mapped.Data, destBuffer, 0, dstStride * outH);
                }
                else
                {
                    int dstXOffset = _lastDstX * 4;
                    for (int y = 0; y < _lastCopyH; y++)
                    {
                        IntPtr srcRow = IntPtr.Add(mapped.Data, y * srcPitch);
                        int dstOffset = (_lastDstY + y) * dstStride + dstXOffset;
                        Marshal.Copy(srcRow, destBuffer, dstOffset, copyRowBytes);
                    }
                }
                return true;
            }
            finally
            {
                _fnUnmap(_d3dContext, _stagingTex, 0);
            }
        }

        private bool EnsureStagingTexture(int width, int height)
        {
            if (_stagingTex != IntPtr.Zero && _stagingW == width && _stagingH == height)
                return true;

            SafeRelease(ref _stagingTex);
            _hasStagingFrame = false;
            _stagingW = 0;
            _stagingH = 0;

            var desc = new D3D11Texture2DDesc
            {
                Width = (uint)width,
                Height = (uint)height,
                MipLevels = 1,
                ArraySize = 1,
                Format = FmtB8G8R8A8Unorm,
                SampleCount = 1,
                SampleQuality = 0,
                Usage = UsageStaging,
                BindFlags = 0,
                CPUAccessFlags = CpuAccessRead,
                MiscFlags = 0
            };

            IntPtr tex;
            if (_fnCreateTexture2D(_d3dDevice, ref desc, IntPtr.Zero, out tex) != 0 || tex == IntPtr.Zero)
                return false;

            _stagingTex = tex;
            _stagingW = width;
            _stagingH = height;
            return true;
        }

        private static bool GetActivationFactory(string className, Guid iid, out IntPtr factory)
        {
            factory = IntPtr.Zero;
            IntPtr hstr = IntPtr.Zero;
            try
            {
                if (WindowsCreateString(className, className.Length, out hstr) != 0 || hstr == IntPtr.Zero)
                    return false;
                Guid localIid = iid;
                return RoGetActivationFactory(hstr, ref localIid, out factory) == 0 && factory != IntPtr.Zero;
            }
            finally
            {
                if (hstr != IntPtr.Zero)
                {
                    WindowsDeleteString(hstr);
                }
            }
        }

        private static T GetVtableDelegate<T>(IntPtr comObj, int slot) where T : class
        {
            IntPtr vtable = Marshal.ReadIntPtr(comObj);
            IntPtr fnPtr = Marshal.ReadIntPtr(vtable, slot * IntPtr.Size);
            return Marshal.GetDelegateForFunctionPointer(fnPtr, typeof(T)) as T;
        }

        private static void SafeRelease(ref IntPtr comObj)
        {
            if (comObj == IntPtr.Zero)
                return;
            try
            {
                var rel = GetVtableDelegate<ReleaseDelegate>(comObj, SlotRelease);
                rel(comObj);
            }
            catch (Exception) { }
            comObj = IntPtr.Zero;
        }

        private static void CloseAndRelease(ref IntPtr comObj)
        {
            if (comObj == IntPtr.Zero)
                return;
            IntPtr closable = IntPtr.Zero;
            try
            {
                var qi = GetVtableDelegate<QueryInterfaceDelegate>(comObj, SlotQueryInterface);
                Guid closableIid = IID_IClosable;
                if (qi(comObj, ref closableIid, out closable) == 0 && closable != IntPtr.Zero)
                {
                    var close = GetVtableDelegate<ClosableCloseDelegate>(closable, SlotClosableClose);
                    close(closable);
                }
            }
            catch (Exception) { }
            finally
            {
                SafeRelease(ref closable);
            }
            SafeRelease(ref comObj);
        }

        #region Native Structs & Delegates

        [StructLayout(LayoutKind.Sequential)]
        private struct SizeInt32
        {
            public int Width;
            public int Height;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct D3D11Texture2DDesc
        {
            public uint Width;
            public uint Height;
            public uint MipLevels;
            public uint ArraySize;
            public uint Format;
            public uint SampleCount;
            public uint SampleQuality;
            public uint Usage;
            public uint BindFlags;
            public uint CPUAccessFlags;
            public uint MiscFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct D3D11MappedSubresource
        {
            public IntPtr Data;
            public uint RowPitch;
            public uint DepthPitch;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct D3D11Box
        {
            public uint Left;
            public uint Top;
            public uint Front;
            public uint Right;
            public uint Bottom;
            public uint Back;
        }

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int QueryInterfaceDelegate(IntPtr self, ref Guid iid, out IntPtr result);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate uint ReleaseDelegate(IntPtr self);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int ClosableCloseDelegate(IntPtr self);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int CreateTexture2DDelegate(IntPtr self, ref D3D11Texture2DDesc desc, IntPtr initialData, out IntPtr texture);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void Texture2DGetDescDelegate(IntPtr self, out D3D11Texture2DDesc desc);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int MapDelegate(IntPtr self, IntPtr resource, uint subresource, uint mapType, uint flags, out D3D11MappedSubresource mapped);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void UnmapDelegate(IntPtr self, IntPtr resource, uint subresource);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void CopySubresourceRegionDelegate(IntPtr self, IntPtr dstResource, uint dstSubresource, uint dstX, uint dstY, uint dstZ, IntPtr srcResource, uint srcSubresource, ref D3D11Box srcBox);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int CreateForWindowDelegate(IntPtr self, IntPtr hwnd, ref Guid iid, out IntPtr result);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int CaptureItemGetSizeDelegate(IntPtr self, out SizeInt32 size);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int FramePoolCreateFreeThreadedDelegate(IntPtr self, IntPtr device, int pixelFormat, int numberOfBuffers, SizeInt32 size, out IntPtr result);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int FramePoolRecreateDelegate(IntPtr self, IntPtr device, int pixelFormat, int numberOfBuffers, SizeInt32 size);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int FramePoolTryGetNextFrameDelegate(IntPtr self, out IntPtr frame);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int FramePoolCreateSessionDelegate(IntPtr self, IntPtr item, out IntPtr session);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int SessionStartCaptureDelegate(IntPtr self);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int SessionPutBoolDelegate(IntPtr self, [MarshalAs(UnmanagedType.I1)] bool value);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int FrameGetSurfaceDelegate(IntPtr self, out IntPtr surface);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int FrameGetContentSizeDelegate(IntPtr self, out SizeInt32 size);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int DxgiAccessGetInterfaceDelegate(IntPtr self, ref Guid iid, out IntPtr result);

        [DllImport("d3d11.dll", CallingConvention = CallingConvention.StdCall)]
        private static extern int D3D11CreateDevice(
            IntPtr adapter, int driverType, IntPtr software, uint flags,
            IntPtr featureLevels, uint featureLevelCount, uint sdkVersion,
            out IntPtr device, out int featureLevel, out IntPtr context);

        [DllImport("d3d11.dll", CallingConvention = CallingConvention.StdCall)]
        private static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr graphicsDevice);

        [DllImport("combase.dll", CallingConvention = CallingConvention.StdCall)]
        private static extern int RoInitialize(int initType);

        [DllImport("combase.dll", CallingConvention = CallingConvention.StdCall)]
        private static extern int WindowsCreateString([MarshalAs(UnmanagedType.LPWStr)] string sourceString, int length, out IntPtr hstring);

        [DllImport("combase.dll", CallingConvention = CallingConvention.StdCall)]
        private static extern int WindowsDeleteString(IntPtr hstring);

        [DllImport("combase.dll", CallingConvention = CallingConvention.StdCall)]
        private static extern int RoGetActivationFactory(IntPtr activatableClassId, ref Guid iid, out IntPtr factory);

        #endregion
    }
}
