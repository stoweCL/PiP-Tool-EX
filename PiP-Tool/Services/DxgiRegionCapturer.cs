using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using PiP_Tool.Native;
using PiP_Tool.Shared;

namespace PiP_Tool.Services
{
    /// <summary>
    /// Direct3D 11 + DXGI Desktop Duplication (IDXGIOutputDuplication) による
    /// GPU 直接クロップ・超低遅延（1〜3ms/フレーム）の画面領域キャプチャクラス。
    /// GDI BitBlt / PrintWindow の 16〜30ms ボトルネックを解消し、60fps の滑らかな録画を実現する。
    /// </summary>
    internal sealed class DxgiRegionCapturer : IDisposable
    {
        // DXGI / D3D11 vtable スロット（dxgi.h / dxgi1_2.h / d3d11.h 準拠）
        private const int SlotQueryInterface = 0;
        private const int SlotRelease = 2;
        private const int SlotEnumAdapters = 7;
        private const int SlotEnumOutputs = 7;
        private const int SlotOutputGetDesc = 7;
        private const int SlotDuplicateOutput = 22;
        private const int SlotAcquireNextFrame = 8;
        private const int SlotReleaseFrame = 14;
        private const int SlotCreateTexture2D = 5;
        private const int SlotMap = 14;
        private const int SlotUnmap = 15;
        private const int SlotCopySubresourceRegion = 46;

        private const int DriverTypeHardware = 1;
        private const int DriverTypeUnknown = 0;
        private const int D3D11SdkVersion = 7;
        private const uint UsageStaging = 3;            // D3D11_USAGE_STAGING
        private const uint CpuAccessRead = 0x00020000;  // D3D11_CPU_ACCESS_READ
        private const uint MapRead = 1;                 // D3D11_MAP_READ
        private const uint FmtB8G8R8A8Unorm = 87;       // DXGI_FORMAT_B8G8R8A8_UNORM
        private const int DxgiErrorWaitTimeout = unchecked((int)0x887A0027);
        private const int FrameInfoBufferSize = 128;

        private static readonly Guid IID_IDXGIFactory = new Guid("7B7166EC-21C7-44AE-B21A-C9AE321AE369");
        private static readonly Guid IID_IDXGIOutput1 = new Guid("00CDDEA8-939B-4B83-A340-A685226666CC");
        private static readonly Guid IID_ID3D11Texture2D = new Guid("6F15AAF2-D208-4E89-9AB4-489535D34F9C");

        private IntPtr _device;
        private IntPtr _context;
        private IntPtr _duplication;
        private IntPtr _stagingTex;
        private IntPtr _frameInfoBuffer;

        private NativeStructs.Rect _monitorRect;
        private int _stagingW;
        private int _stagingH;
        private int _lastDstX;
        private int _lastDstY;
        private int _lastCopyW;
        private int _lastCopyH;
        private int _lastOutW;
        private int _lastOutH;
        private bool _hasStagingFrame;
        private bool _disposed;
        private long _nextRetryTick;

        private AcquireNextFrameDelegate _fnAcquireNextFrame;
        private ReleaseFrameDelegate _fnReleaseFrame;
        private CreateTexture2DDelegate _fnCreateTexture2D;
        private CopySubresourceRegionDelegate _fnCopySubresourceRegion;
        private MapDelegate _fnMap;
        private UnmapDelegate _fnUnmap;

        public DxgiRegionCapturer()
        {
            _frameInfoBuffer = Marshal.AllocHGlobal(FrameInfoBufferSize);
        }

        /// <summary>
        /// 指定したスクリーン座標矩形を GPU から直接クロップ取得し、BGRA32 トップダウンで destBuffer に書き込む。
        /// 最大化ウィンドウの不可視リサイズ枠（最大 16px）がモニタ境界外にはみ出している場合も有効領域を切り抜いて対応する。
        /// 取得不可（複数モニタ跨ぎ・DXGI 非対応・初回静止画等）の場合は false を返す（呼び出し元で GDI フォールバック）。
        /// </summary>
        public bool TryCapture(NativeStructs.Rect screenRegion, byte[] destBuffer, uint acquireTimeoutMs = 0)
        {
            if (_disposed || destBuffer == null)
                return false;

            int outW = screenRegion.Width;
            int outH = screenRegion.Height;
            if (outW <= 0 || outH <= 0 || destBuffer.Length < outW * outH * 4)
                return false;

            // 一時的な初期化失敗直後は 1 秒間クールダウンして GDI 側へ任せる
            if (_duplication == IntPtr.Zero)
            {
                if (Stopwatch.GetTimestamp() < _nextRetryTick)
                    return false;

                if (!InitializeForRegion(screenRegion))
                {
                    _nextRetryTick = Stopwatch.GetTimestamp() + Stopwatch.Frequency;
                    return false;
                }
            }
            else if (!ContainsWithSmallOverhang(_monitorRect, screenRegion))
            {
                // 別モニタへ移動した場合は対象モニタで再初期化
                ReleaseDxgi();
                if (!InitializeForRegion(screenRegion))
                {
                    _nextRetryTick = Stopwatch.GetTimestamp() + Stopwatch.Frequency;
                    return false;
                }
            }

            // モニタ境界と交差する有効矩形を算出（最大化ウィンドウの不可視枠 -8px 等を吸収）
            int overlapLeft = Math.Max(_monitorRect.Left, screenRegion.Left);
            int overlapTop = Math.Max(_monitorRect.Top, screenRegion.Top);
            int overlapRight = Math.Min(_monitorRect.Right, screenRegion.Right);
            int overlapBottom = Math.Min(_monitorRect.Bottom, screenRegion.Bottom);
            int copyW = overlapRight - overlapLeft;
            int copyH = overlapBottom - overlapTop;
            if (copyW <= 0 || copyH <= 0)
                return false;

            int dstX = overlapLeft - screenRegion.Left;
            int dstY = overlapTop - screenRegion.Top;

            if (!EnsureStagingTexture(copyW, copyH))
                return false;

            IntPtr desktopResource;
            int hr = _fnAcquireNextFrame(_duplication, acquireTimeoutMs, _frameInfoBuffer, out desktopResource);

            if (hr == 0 && desktopResource != IntPtr.Zero)
            {
                IntPtr desktopTex = IntPtr.Zero;
                try
                {
                    var qi = GetVtableDelegate<QueryInterfaceDelegate>(desktopResource, SlotQueryInterface);
                    Guid texIid = IID_ID3D11Texture2D;
                    if (qi(desktopResource, ref texIid, out desktopTex) != 0 || desktopTex == IntPtr.Zero)
                    {
                        return false;
                    }

                    var box = new D3D11Box
                    {
                        Left = (uint)(overlapLeft - _monitorRect.Left),
                        Top = (uint)(overlapTop - _monitorRect.Top),
                        Front = 0,
                        Right = (uint)(overlapRight - _monitorRect.Left),
                        Bottom = (uint)(overlapBottom - _monitorRect.Top),
                        Back = 1
                    };

                    _fnCopySubresourceRegion(_context, _stagingTex, 0, 0, 0, 0, desktopTex, 0, ref box);
                    _lastDstX = dstX;
                    _lastDstY = dstY;
                    _lastCopyW = copyW;
                    _lastCopyH = copyH;
                    _lastOutW = outW;
                    _lastOutH = outH;
                    _hasStagingFrame = true;
                }
                finally
                {
                    SafeRelease(ref desktopTex);
                    SafeRelease(ref desktopResource);
                    try { _fnReleaseFrame(_duplication); } catch (Exception) { }
                }
            }
            else if (hr == DxgiErrorWaitTimeout)
            {
                // 画面に変化がない場合は前回のステージングテクスチャ内容をそのまま使う
                if (!_hasStagingFrame || _lastOutW != outW || _lastOutH != outH || _lastCopyW != copyW || _lastCopyH != copyH || _lastDstX != dstX || _lastDstY != dstY)
                    return false;
            }
            else
            {
                // ACCESS_LOST（UAC・解像度変更・フルスクリーン切替等）→ 次フレームで自動再初期化
                ReleaseDxgi();
                return false;
            }

            // はみ出し領域がある場合は黒で埋めてから有効領域を書き込む
            if (_lastDstX > 0 || _lastDstY > 0 || _lastCopyW < outW || _lastCopyH < outH)
            {
                Array.Clear(destBuffer, 0, outW * outH * 4);
            }

            // ステージングテクスチャから CPU バッファへ高速コピー
            D3D11MappedSubresource mapped;
            int mapHr = _fnMap(_context, _stagingTex, 0, MapRead, 0, out mapped);
            if (mapHr != 0 || mapped.Data == IntPtr.Zero)
            {
                ReleaseDxgi();
                return false;
            }

            try
            {
                int dstStride = outW * 4;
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
                _fnUnmap(_context, _stagingTex, 0);
            }
        }

        private bool InitializeForRegion(NativeStructs.Rect screenRegion)
        {
            ReleaseDxgi();

            IntPtr device = IntPtr.Zero;
            IntPtr context = IntPtr.Zero;
            IntPtr factory = IntPtr.Zero;
            try
            {
                int featureLevel;
                if (D3D11CreateDevice(
                    IntPtr.Zero, DriverTypeHardware, IntPtr.Zero, 0,
                    IntPtr.Zero, 0, D3D11SdkVersion,
                    out device, out featureLevel, out context) != 0
                    || device == IntPtr.Zero || context == IntPtr.Zero)
                {
                    return false;
                }

                Guid factoryIid = IID_IDXGIFactory;
                if (CreateDXGIFactory(ref factoryIid, out factory) != 0 || factory == IntPtr.Zero)
                    return false;

                var enumAdapters = GetVtableDelegate<EnumAdaptersDelegate>(factory, SlotEnumAdapters);
                for (uint ai = 0; ; ai++)
                {
                    IntPtr adapter;
                    if (enumAdapters(factory, ai, out adapter) != 0 || adapter == IntPtr.Zero)
                        break;

                    try
                    {
                        var enumOutputs = GetVtableDelegate<EnumOutputsDelegate>(adapter, SlotEnumOutputs);
                        for (uint oi = 0; ; oi++)
                        {
                            IntPtr output;
                            if (enumOutputs(adapter, oi, out output) != 0 || output == IntPtr.Zero)
                                break;

                            try
                            {
                                var getDesc = GetVtableDelegate<OutputGetDescDelegate>(output, SlotOutputGetDesc);
                                DxgiOutputDesc desc;
                                if (getDesc(output, out desc) != 0)
                                    continue;

                                if (desc.Rotation >= 2)
                                    continue;

                                var monRect = new NativeStructs.Rect(desc.Left, desc.Top, desc.Right, desc.Bottom);
                                if (!ContainsWithSmallOverhang(monRect, screenRegion))
                                    continue;

                                IntPtr output1 = IntPtr.Zero;
                                IntPtr dup = IntPtr.Zero;
                                try
                                {
                                    var qi = GetVtableDelegate<QueryInterfaceDelegate>(output, SlotQueryInterface);
                                    Guid out1Iid = IID_IDXGIOutput1;
                                    if (qi(output, ref out1Iid, out output1) != 0 || output1 == IntPtr.Zero)
                                        continue;

                                    var dupFn = GetVtableDelegate<Output1DuplicateOutputDelegate>(output1, SlotDuplicateOutput);
                                    if (dupFn(output1, device, out dup) != 0 || dup == IntPtr.Zero)
                                        continue;

                                    _device = device;
                                    _context = context;
                                    _duplication = dup;
                                    _monitorRect = monRect;
                                    _hasStagingFrame = false;
                                    device = IntPtr.Zero;
                                    context = IntPtr.Zero;

                                    _fnAcquireNextFrame = GetVtableDelegate<AcquireNextFrameDelegate>(dup, SlotAcquireNextFrame);
                                    _fnReleaseFrame = GetVtableDelegate<ReleaseFrameDelegate>(dup, SlotReleaseFrame);
                                    _fnCreateTexture2D = GetVtableDelegate<CreateTexture2DDelegate>(_device, SlotCreateTexture2D);
                                    _fnCopySubresourceRegion = GetVtableDelegate<CopySubresourceRegionDelegate>(_context, SlotCopySubresourceRegion);
                                    _fnMap = GetVtableDelegate<MapDelegate>(_context, SlotMap);
                                    _fnUnmap = GetVtableDelegate<UnmapDelegate>(_context, SlotUnmap);

                                    Logger.Instance.Info("FrameCapture: DXGI GPU 直接キャプチャを初期化しました (" + monRect.Width + "x" + monRect.Height + ")");
                                    return true;
                                }
                                finally
                                {
                                    SafeRelease(ref output1);
                                }
                            }
                            finally
                            {
                                SafeRelease(ref output);
                            }
                        }
                    }
                    finally
                    {
                        SafeRelease(ref adapter);
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Instance.Warn("DXGI キャプチャ初期化に失敗しました（GDI へフォールバック）: " + ex.Message);
            }
            finally
            {
                SafeRelease(ref factory);
                SafeRelease(ref context);
                SafeRelease(ref device);
            }

            return false;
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
            if (_fnCreateTexture2D(_device, ref desc, IntPtr.Zero, out tex) != 0 || tex == IntPtr.Zero)
                return false;

            _stagingTex = tex;
            _stagingW = width;
            _stagingH = height;
            return true;
        }

        private static bool ContainsWithSmallOverhang(NativeStructs.Rect outer, NativeStructs.Rect inner)
        {
            const int maxOverhang = 16;
            bool withinOverhang = inner.Left >= outer.Left - maxOverhang
                && inner.Top >= outer.Top - maxOverhang
                && inner.Right <= outer.Right + maxOverhang
                && inner.Bottom <= outer.Bottom + maxOverhang;
            if (!withinOverhang)
                return false;

            int overlapW = Math.Min(outer.Right, inner.Right) - Math.Max(outer.Left, inner.Left);
            int overlapH = Math.Min(outer.Bottom, inner.Bottom) - Math.Max(outer.Top, inner.Top);
            return overlapW > 0 && overlapH > 0;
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

        private void ReleaseDxgi()
        {
            SafeRelease(ref _stagingTex);
            SafeRelease(ref _duplication);
            SafeRelease(ref _context);
            SafeRelease(ref _device);
            _stagingW = 0;
            _stagingH = 0;
            _lastDstX = 0;
            _lastDstY = 0;
            _lastCopyW = 0;
            _lastCopyH = 0;
            _lastOutW = 0;
            _lastOutH = 0;
            _hasStagingFrame = false;
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            ReleaseDxgi();
            if (_frameInfoBuffer != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_frameInfoBuffer);
                _frameInfoBuffer = IntPtr.Zero;
            }
        }

        #region Native Structs & Delegates

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DxgiOutputDesc
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string DeviceName;
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
            public int AttachedToDesktop;
            public int Rotation;
            public IntPtr Monitor;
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
        private delegate int EnumAdaptersDelegate(IntPtr self, uint index, out IntPtr adapter);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int EnumOutputsDelegate(IntPtr self, uint index, out IntPtr output);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int OutputGetDescDelegate(IntPtr self, out DxgiOutputDesc desc);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int Output1DuplicateOutputDelegate(IntPtr self, IntPtr device, out IntPtr duplication);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int AcquireNextFrameDelegate(IntPtr self, uint timeoutMs, IntPtr frameInfo, out IntPtr resource);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int ReleaseFrameDelegate(IntPtr self);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int CreateTexture2DDelegate(IntPtr self, ref D3D11Texture2DDesc desc, IntPtr initialData, out IntPtr texture);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int MapDelegate(IntPtr self, IntPtr resource, uint subresource, uint mapType, uint flags, out D3D11MappedSubresource mapped);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void UnmapDelegate(IntPtr self, IntPtr resource, uint subresource);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void CopySubresourceRegionDelegate(IntPtr self, IntPtr dstResource, uint dstSubresource, uint dstX, uint dstY, uint dstZ, IntPtr srcResource, uint srcSubresource, ref D3D11Box srcBox);

        [DllImport("dxgi.dll", CallingConvention = CallingConvention.StdCall)]
        private static extern int CreateDXGIFactory(ref Guid riid, out IntPtr factory);

        [DllImport("d3d11.dll", CallingConvention = CallingConvention.StdCall)]
        private static extern int D3D11CreateDevice(
            IntPtr adapter, int driverType, IntPtr software, uint flags,
            IntPtr featureLevels, uint featureLevelCount, uint sdkVersion,
            out IntPtr device, out int featureLevel, out IntPtr context);

        #endregion
    }
}
