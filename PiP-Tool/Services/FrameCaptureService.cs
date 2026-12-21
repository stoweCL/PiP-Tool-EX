using System;
using System.Runtime.InteropServices;
using PiP_Tool.Native;
using PiP_Tool.Shared;

namespace PiP_Tool.Services
{
    /// <summary>
    /// 取得した 1 フレーム分の生ピクセルデータ（BGRA32 トップダウン形式）
    /// </summary>
    public sealed class CapturedFrame
    {
        public byte[] Buffer { get; }
        public int Width { get; }
        public int Height { get; }
        public int Stride => Width * 4;

        public CapturedFrame(byte[] buffer, int width, int height)
        {
            Buffer = buffer;
            Width = width;
            Height = height;
        }
    }

    /// <summary>
    /// 録画・スクリーンショット共通のフレーム取得サービス（BGRA32 トップダウン形式）。
    /// - 単一ウィンドウ PiP: PrintWindow(PW_RENDERFULLCONTENT) により DWM コンポジション済み映像を取得し、
    ///   CroppedRegion を原寸切り出し（失敗・完全黒時は画面 BitBlt へフォールバック）。
    /// - デスクトップ領域 PiP: 作成元仮想デスクトップがアクティブな場合のみ画面 BitBlt で原寸取得
    ///   （PiP 自身は WDA_EXCLUDEFROMCAPTURE により映り込まない）。
    /// DIBSection を再利用することで、60fps 録画時の GC 負荷と GDI 確保コストを抑える。
    /// </summary>
    public sealed class FrameCaptureService : IDisposable
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int X; public int Y; }

        [DllImport("user32.dll")]
        private static extern IntPtr WindowFromPoint(POINT pt);

        [DllImport("user32.dll")]
        private static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        private const uint GA_ROOT = 2;
        private static readonly uint CurrentProcessId = (uint)System.Diagnostics.Process.GetCurrentProcess().Id;

        private readonly object _sync = new object();
        private readonly DxgiRegionCapturer _dxgiCapturer = new DxgiRegionCapturer();
        private readonly WgcWindowCapturer _wgcCapturer = new WgcWindowCapturer();

        // 再利用可能な 32bpp トップダウン DIBSection キャッシュ
        private IntPtr _memDc;
        private IntPtr _hBitmap;
        private IntPtr _oldBitmap;
        private IntPtr _bitsPtr;
        private int _surfaceW;
        private int _surfaceH;

        // ログの連続スパム防止フラグ
        private bool _vdGateBlockedLogged;
        private bool _windowIconicLogged;
        private bool _recordingBackendLogged;
        private bool _disposed;

        /// <summary>
        /// 録画セッション開始を通知し、初回使用バックエンドのログ記録フラグをリセットする。
        /// </summary>
        public void BeginRecordingSession()
        {
            lock (_sync)
            {
                _recordingBackendLogged = false;
            }
        }

        /// <summary>
        /// 録画セッション終了を通知し、WGC キャプチャセッションと OS 側の枠表示を解放する。
        /// </summary>
        public void EndRecordingSession()
        {
            lock (_sync)
            {
                _recordingBackendLogged = false;
                _wgcCapturer.StopSession();
            }
        }

        /// <summary>
        /// 単一ウィンドウ PiP 用のフレームを取得し、CroppedRegion（対象ウィンドウ左上基準の物理ピクセル）を切り抜く。
        /// </summary>
        /// <param name="hwnd">対象ウィンドウハンドル</param>
        /// <param name="cropRegion">切り抜き領域（ウィンドウ左上基準の物理ピクセル）</param>
        /// <param name="reusableBuffer">再利用バッファ（サイズが一致すればそのまま書き込む）</param>
        /// <param name="isRecordingLoop">録画ループ中であれば true（WGC 優先＋短時間フレーム到着待機を有効化）</param>
        /// <returns>取得成功時は CapturedFrame、失敗時は null</returns>
        public CapturedFrame CaptureWindowRegion(IntPtr hwnd, NativeStructs.Rect cropRegion, byte[] reusableBuffer = null, bool isRecordingLoop = false)
        {
            if (hwnd == IntPtr.Zero || cropRegion.Width <= 0 || cropRegion.Height <= 0)
                return null;

            lock (_sync)
            {
                if (_disposed)
                    return null;

                if (NativeMethods.IsIconic(hwnd))
                {
                    if (!_windowIconicLogged)
                    {
                        _windowIconicLogged = true;
                        Logger.Instance.Warn("フレーム取得: 対象ウィンドウが最小化されているためキャプチャできません。");
                    }
                    return null;
                }
                _windowIconicLogged = false;

                if (!NativeMethods.GetWindowRect(hwnd, out var winRect))
                    return null;

                int winW = winRect.Width;
                int winH = winRect.Height;
                if (winW <= 0 || winH <= 0)
                    return null;

                int outW = cropRegion.Width;
                int outH = cropRegion.Height;
                int outBytes = outW * outH * 4;
                var buffer = (reusableBuffer != null && reusableBuffer.Length == outBytes)
                    ? reusableBuffer
                    : new byte[outBytes];

                bool captured = false;
                string backendUsed = null;
                var screenRect = new NativeStructs.Rect(
                    winRect.Left + cropRegion.Left,
                    winRect.Top + cropRegion.Top,
                    winRect.Left + cropRegion.Left + outW,
                    winRect.Top + cropRegion.Top + outH);

                // 録画ループ中は WGC を最優先（デスクトップ 2・裏ウィンドウ・横スクロール文字でも 60fps 低遅延取得）
                if (isRecordingLoop && _wgcCapturer.TryCapture(hwnd, cropRegion, buffer, waitMs: 8))
                {
                    captured = true;
                    backendUsed = "WGC";
                }

                // 第2パス（静止画または WGC 未対応/未到着時）: 対象ウィンドウが他アプリに隠れていなければ DXGI GPU 直接キャプチャを使用
                // 最大化ウィンドウの不可視枠が外側にはみ出す場合を考慮し、ExtendedFrameBounds に収まる領域で遮蔽判定する
                if (!captured && NativeMethods.IsWindowVisible(hwnd))
                {
                    var visibilityCheckRect = GetExtendedVisibilityRect(hwnd, screenRect);
                    if (visibilityCheckRect.Width > 0 && visibilityCheckRect.Height > 0
                        && IsWindowRegionUnobscured(hwnd, visibilityCheckRect))
                    {
                        uint timeoutMs = isRecordingLoop ? 6u : 0u;
                        if (_dxgiCapturer.TryCapture(screenRect, buffer, timeoutMs))
                        {
                            captured = true;
                            backendUsed = "DXGI";
                        }
                    }
                }

                // 第3手段（裏に隠れている場合等）: PrintWindow(PW_RENDERFULLCONTENT)
                if (!captured && EnsureSurface(winW, winH))
                {
                    if (NativeMethods.PrintWindow(hwnd, _memDc, NativeMethods.PW_RENDERFULLCONTENT))
                    {
                        CopyCroppedFromSurface(winW, winH, cropRegion, buffer, outW, outH);
                        // ウィンドウが可視かつ完全黒でなければ採用
                        if (!LooksAllBlack(buffer))
                        {
                            captured = true;
                            backendUsed = "PrintWindow";
                        }
                    }
                }

                // フォールバック: PrintWindow が失敗または完全黒だった場合、画面上の該当領域を BitBlt で取得
                if (!captured && NativeMethods.IsWindowVisible(hwnd))
                {
                    if (CaptureScreenBitBltCore(screenRect, buffer))
                    {
                        captured = true;
                        backendUsed = "BitBlt";
                    }
                }

                if (captured && isRecordingLoop && !_recordingBackendLogged && backendUsed != null)
                {
                    _recordingBackendLogged = true;
                    Logger.Instance.Info("FrameCapture: 単一ウィンドウ録画バックエンド = " + backendUsed);
                }

                return captured ? new CapturedFrame(buffer, outW, outH) : null;
            }
        }

        /// <summary>
        /// 遮蔽判定用に、対象スクリーン矩形を DWMWA_EXTENDED_FRAME_BOUNDS の可視範囲と交差させて返す。
        /// 最大化ウィンドウの不可視ボーダー（-8px 等）が WindowFromPoint で別領域判定されるのを防ぐ。
        /// </summary>
        private static NativeStructs.Rect GetExtendedVisibilityRect(IntPtr hwnd, NativeStructs.Rect screenRect)
        {
            if (NativeMethods.DwmGetWindowAttribute(
                hwnd, DWMWINDOWATTRIBUTE.ExtendedFrameBounds, out NativeStructs.Rect extRect,
                Marshal.SizeOf(typeof(NativeStructs.Rect))) == 0)
            {
                int left = Math.Max(screenRect.Left, extRect.Left);
                int top = Math.Max(screenRect.Top, extRect.Top);
                int right = Math.Min(screenRect.Right, extRect.Right);
                int bottom = Math.Min(screenRect.Bottom, extRect.Bottom);
                if (right > left && bottom > top)
                {
                    return new NativeStructs.Rect(left, top, right, bottom);
                }
            }
            return screenRect;
        }

        /// <summary>
        /// 指定したウィンドウのクロップ領域が他アプリのウィンドウに覆われていないか 5 点サンプリングで高速判定する
        /// </summary>
        private static bool IsWindowRegionUnobscured(IntPtr targetHwnd, NativeStructs.Rect screenRect)
        {
            IntPtr targetRoot = GetAncestor(targetHwnd, GA_ROOT);
            if (targetRoot == IntPtr.Zero)
                targetRoot = targetHwnd;

            int marginX = Math.Max(2, Math.Min(16, screenRect.Width / 8));
            int marginY = Math.Max(2, Math.Min(16, screenRect.Height / 8));
            int cx = screenRect.Left + screenRect.Width / 2;
            int cy = screenRect.Top + screenRect.Height / 2;

            POINT[] pts =
            {
                new POINT { X = cx, Y = cy },
                new POINT { X = screenRect.Left + marginX, Y = screenRect.Top + marginY },
                new POINT { X = screenRect.Right - marginX, Y = screenRect.Top + marginY },
                new POINT { X = screenRect.Left + marginX, Y = screenRect.Bottom - marginY },
                new POINT { X = screenRect.Right - marginX, Y = screenRect.Bottom - marginY }
            };

            for (int i = 0; i < pts.Length; i++)
            {
                IntPtr hit = WindowFromPoint(pts[i]);
                if (hit == IntPtr.Zero)
                    return false;

                IntPtr hitRoot = GetAncestor(hit, GA_ROOT);
                if (hitRoot == IntPtr.Zero)
                    hitRoot = hit;

                if (hitRoot == targetRoot)
                    continue;

                // PiP-Tool 自身のウィンドウ（WDA_EXCLUDEFROMCAPTURE 付き）は DXGI で透過されるため覆い扱いしない
                uint pid;
                GetWindowThreadProcessId(hitRoot, out pid);
                if (pid == CurrentProcessId)
                    continue;

                return false;
            }

            return true;
        }

        /// <summary>
        /// デスクトップ領域 PiP 用のフレームを画面上の CroppedRegion（スクリーン座標）から原寸取得する。
        /// 作成元仮想デスクトップが非アクティブな場合は警告ログを出力し null を返す。
        /// </summary>
        /// <param name="screenRegion">キャプチャするスクリーン座標領域</param>
        /// <param name="originDesktopGate">作成元仮想デスクトップがアクティブか判定するゲート</param>
        /// <param name="reusableBuffer">再利用バッファ</param>
        /// <param name="isRecordingLoop">録画ループ中であれば true（DXGI のフレーム到着を短時間待機）</param>
        /// <returns>取得成功時は CapturedFrame、非アクティブまたは失敗時は null</returns>
        public CapturedFrame CaptureDesktopRegion(NativeStructs.Rect screenRegion, Func<bool> originDesktopGate, byte[] reusableBuffer = null, bool isRecordingLoop = false)
        {
            if (screenRegion.Width <= 0 || screenRegion.Height <= 0)
                return null;

            lock (_sync)
            {
                if (_disposed)
                    return null;

                // 別仮想デスクトップにいる間など作成元デスクトップが非アクティブな場合は安全にスキップ
                if (originDesktopGate != null && !originDesktopGate())
                {
                    if (!_vdGateBlockedLogged)
                    {
                        _vdGateBlockedLogged = true;
                        Logger.Instance.Warn("フレーム取得: 作成元の仮想デスクトップが非アクティブのため、画面キャプチャを一時スキップします。");
                    }
                    return null;
                }
                _vdGateBlockedLogged = false;

                int outW = screenRegion.Width;
                int outH = screenRegion.Height;
                int outBytes = outW * outH * 4;
                var buffer = (reusableBuffer != null && reusableBuffer.Length == outBytes)
                    ? reusableBuffer
                    : new byte[outBytes];

                // 最速パス: DXGI GPU 直接キャプチャ（失敗時のみ GDI BitBlt へフォールバック）
                uint timeoutMs = isRecordingLoop ? 6u : 0u;
                if (_dxgiCapturer.TryCapture(screenRegion, buffer, timeoutMs))
                    return new CapturedFrame(buffer, outW, outH);

                if (!CaptureScreenBitBltCore(screenRegion, buffer))
                    return null;

                return new CapturedFrame(buffer, outW, outH);
            }
        }

        /// <summary>
        /// 画面 DC から指定矩形を GDI BitBlt でトップダウン BGRA32 バッファへ直接転送する
        /// </summary>
        private bool CaptureScreenBitBltCore(NativeStructs.Rect screenRegion, byte[] destBuffer)
        {
            int w = screenRegion.Width;
            int h = screenRegion.Height;
            if (w <= 0 || h <= 0)
                return false;

            if (!EnsureSurface(w, h))
                return false;

            IntPtr screenDc = NativeMethods.GetDC(IntPtr.Zero);
            if (screenDc == IntPtr.Zero)
                return false;

            try
            {
                if (!NativeMethods.BitBlt(_memDc, 0, 0, w, h, screenDc, screenRegion.Left, screenRegion.Top, NativeMethods.SRCCOPY))
                    return false;

                Marshal.Copy(_bitsPtr, destBuffer, 0, w * h * 4);
                return true;
            }
            catch (Exception ex)
            {
                Logger.Instance.Warn("フレーム取得(BitBlt)で例外が発生しました: " + ex.Message);
                return false;
            }
            finally
            {
                NativeMethods.ReleaseDC(IntPtr.Zero, screenDc);
            }
        }

        /// <summary>
        /// サーフェス（トップダウン BGRA32）から指定のクロップ領域を destBuffer へ切り出しコピーする。
        /// ウィンドウ縮小等で範囲外になる領域は黒で埋める。
        /// </summary>
        private void CopyCroppedFromSurface(int surfaceW, int surfaceH, NativeStructs.Rect crop, byte[] destBuffer, int outW, int outH)
        {
            int srcStride = surfaceW * 4;
            int dstStride = outW * 4;

            // 範囲外が混じる可能性がある場合のみ先に黒でクリア
            if (crop.Left < 0 || crop.Top < 0 || crop.Left + outW > surfaceW || crop.Top + outH > surfaceH)
            {
                Array.Clear(destBuffer, 0, destBuffer.Length);
            }

            int copyLeft = Math.Max(0, crop.Left);
            int copyTop = Math.Max(0, crop.Top);
            int copyRight = Math.Min(surfaceW, crop.Left + outW);
            int copyBottom = Math.Min(surfaceH, crop.Top + outH);

            int copyW = copyRight - copyLeft;
            int copyH = copyBottom - copyTop;
            if (copyW <= 0 || copyH <= 0)
                return;

            int dstXOffset = (copyLeft - crop.Left) * 4;
            int copyRowBytes = copyW * 4;

            // 全幅一致かつオフセット0なら一括コピーで高速化
            if (copyLeft == 0 && copyW == surfaceW && copyW == outW && dstXOffset == 0)
            {
                int dstYStart = (copyTop - crop.Top) * dstStride;
                IntPtr srcPtr = IntPtr.Add(_bitsPtr, copyTop * srcStride);
                Marshal.Copy(srcPtr, destBuffer, dstYStart, copyH * copyRowBytes);
                return;
            }

            for (int y = 0; y < copyH; y++)
            {
                int srcRow = copyTop + y;
                int dstRow = (copyTop - crop.Top) + y;
                IntPtr srcPtr = IntPtr.Add(_bitsPtr, srcRow * srcStride + copyLeft * 4);
                int dstOffset = dstRow * dstStride + dstXOffset;
                Marshal.Copy(srcPtr, destBuffer, dstOffset, copyRowBytes);
            }
        }

        /// <summary>
        /// 指定サイズの 32bpp トップダウン DIBSection を確保（サイズが同じなら再利用）
        /// </summary>
        private bool EnsureSurface(int width, int height)
        {
            if (_memDc != IntPtr.Zero && _hBitmap != IntPtr.Zero && _bitsPtr != IntPtr.Zero
                && _surfaceW == width && _surfaceH == height)
            {
                return true;
            }

            ReleaseSurface();

            IntPtr screenDc = NativeMethods.GetDC(IntPtr.Zero);
            if (screenDc == IntPtr.Zero)
                return false;

            try
            {
                _memDc = NativeMethods.CreateCompatibleDC(screenDc);
                if (_memDc == IntPtr.Zero)
                    return false;

                var bmi = new NativeStructs.BITMAPINFO
                {
                    biSize = Marshal.SizeOf(typeof(NativeStructs.BITMAPINFO)),
                    biWidth = width,
                    biHeight = -height, // 負数指定でトップダウン DIB
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0, // BI_RGB
                    biSizeImage = width * height * 4
                };

                _hBitmap = NativeMethods.CreateDIBSection(_memDc, ref bmi, NativeMethods.DIB_RGB_COLORS,
                    out _bitsPtr, IntPtr.Zero, 0);
                if (_hBitmap == IntPtr.Zero || _bitsPtr == IntPtr.Zero)
                {
                    ReleaseSurface();
                    return false;
                }

                _oldBitmap = NativeMethods.SelectObject(_memDc, _hBitmap);
                _surfaceW = width;
                _surfaceH = height;
                return true;
            }
            finally
            {
                NativeMethods.ReleaseDC(IntPtr.Zero, screenDc);
            }
        }

        /// <summary>
        /// 確保済みの GDI リソースを解放する
        /// </summary>
        private void ReleaseSurface()
        {
            if (_memDc != IntPtr.Zero && _oldBitmap != IntPtr.Zero)
            {
                NativeMethods.SelectObject(_memDc, _oldBitmap);
                _oldBitmap = IntPtr.Zero;
            }
            if (_hBitmap != IntPtr.Zero)
            {
                NativeMethods.DeleteObject(_hBitmap);
                _hBitmap = IntPtr.Zero;
            }
            if (_memDc != IntPtr.Zero)
            {
                NativeMethods.DeleteDC(_memDc);
                _memDc = IntPtr.Zero;
            }
            _bitsPtr = IntPtr.Zero;
            _surfaceW = 0;
            _surfaceH = 0;
        }

        /// <summary>
        /// バッファ全体を均等サンプリングし、RGB が完全に真っ黒かどうかを判定する
        /// </summary>
        private static bool LooksAllBlack(byte[] bgra)
        {
            if (bgra == null || bgra.Length < 4)
                return true;

            int pixelCount = bgra.Length / 4;
            int step = Math.Max(1, pixelCount / 1024);
            for (int i = 0; i < pixelCount; i += step)
            {
                int o = i * 4;
                if (bgra[o] != 0 || bgra[o + 1] != 0 || bgra[o + 2] != 0)
                    return false;
            }
            return true;
        }

        /// <inheritdoc />
        public void Dispose()
        {
            lock (_sync)
            {
                if (_disposed)
                    return;
                _disposed = true;
                _wgcCapturer.Dispose();
                _dxgiCapturer.Dispose();
                ReleaseSurface();
            }
        }
    }
}
