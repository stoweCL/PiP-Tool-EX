using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using PiP_Tool.Native;
using PiP_Tool.Shared;
using PixelFormat = System.Drawing.Imaging.PixelFormat;
using Size = System.Drawing.Size;

namespace PiP_Tool.Services
{
    /// <summary>
    /// Live capture of a desktop region at the display rate, presented
    /// GPU-direct through a WPF <see cref="D3DImage"/> - on the fast path not
    /// a single pixel ever crosses to the CPU:
    /// - GPU path (preferred, self-healing): the DXGI Desktop Duplication API
    ///   (IDXGIOutputDuplication) grabs the composited desktop straight from
    ///   the GPU. Per frame the crop box is copied GPU-side
    ///   (ID3D11DeviceContext::CopySubresourceRegion) from the desktop
    ///   texture into a D3D9Ex shared render-target surface of exactly the
    ///   selection size (D3DPOOL_DEFAULT; the shared handle is issued by
    ///   CreateTexture and opened on the D3D11 side with
    ///   ID3D11Device::OpenSharedResource), followed by Flush. That surface
    ///   IS the D3DImage back buffer (Lock / SetBackBuffer / AddDirtyRect /
    ///   Unlock on the UI thread), so presenting a frame costs one dirty-rect
    ///   notification and nothing else. The shared surface is recreated only
    ///   when the selection size changes; a completely static desktop (no
    ///   duplication frames arrive) gets its first pixels from a one-shot GDI
    ///   screenshot so the very first presentation is never black. Transient
    ///   acquire errors or a static screen never demote the capture for good:
    ///   the loop keeps re-initializing duplication in the background (GDI
    ///   frames flow meanwhile) and switches back the moment it works again.
    /// - Fallback (only while the GPU path is unavailable, e.g. remote
    ///   desktop): GDI CopyFromScreen into rotating pixel slots and a
    ///   WriteableBitmap on the UI thread.
    /// The source rect is provided by a callback evaluated on every frame, so
    /// crop changes made through the PiP window are picked up automatically.
    /// Coordinates follow the app-wide convention: virtualized screen
    /// coordinates (identical to physical ones on 100%-scaled displays; when
    /// they diverge the containment check simply fails and the GDI path is
    /// used, which stays correct in every configuration).
    /// Thread ownership: the D3D9Ex device, the shared surface generation and
    /// the D3DImage live on the UI thread; the D3D11 device / context, the
    /// duplication object and the opened shared-texture view live on the
    /// capture thread; the shared handle value bridges the two (published
    /// through a volatile field - the value itself is never closed because
    /// its lifetime is tied to the video memory, but every COM reference,
    /// including superseded surface generations, is released exactly once).
    /// Dispose is idempotent, joins the capture thread completely and then
    /// releases the whole stack; the single-instance guard in the constructor
    /// disposes any predecessor, so overlapping captures are impossible.
    /// All COM objects are created and released through raw vtable pointers
    /// (no RCW casting), so reference counts stay exactly under this class'
    /// control.
    /// </summary>
    public class DesktopCaptureSource : IDisposable
    {

        #region public

        /// <summary>
        /// Gets the GPU-fed frame image (a <see cref="D3DImage"/> whose back
        /// buffer is the D3D9Ex shared surface; created on the UI thread and
        /// cleared on <see cref="Dispose"/>). While the GPU path runs this is
        /// what <see cref="DisplaySource"/> returns
        /// </summary>
        public D3DImage Frame { get; private set; }

        /// <summary>
        /// Gets the image source WPF displays: the GPU-fed <see cref="Frame"/>
        /// while the DXGI duplication path runs, the CPU-fed
        /// <see cref="FallbackFrame"/> (WriteableBitmap) while the GDI
        /// fallback carries the frames
        /// </summary>
        public ImageSource DisplaySource
        {
            get { return _dxgiActive ? Frame : (ImageSource)FallbackFrame; }
        }

        /// <summary>
        /// Gets the CPU-fed fallback image (a <see cref="WriteableBitmap"/>
        /// recreated when the captured size changes; only used while the GDI
        /// fallback carries the frames)
        /// </summary>
        private WriteableBitmap FallbackFrame { get; set; }

        /// <summary>
        /// Raised when the displayed source object changes (engine switch or
        /// <see cref="FallbackFrame"/> recreation), so bindings can pick up
        /// the new image object
        /// </summary>
        public event EventHandler FrameUpdated;

        /// <summary>
        /// Constructor: starts the background capture thread immediately
        /// </summary>
        /// <param name="sourceRectProvider">Returns the current desktop region to capture (screen coordinates)</param>
        /// <param name="fps">Capture rate (default 60, ~16 ms per frame)</param>
        public DesktopCaptureSource(Func<NativeStructs.Rect> sourceRectProvider, int fps = 60)
        {
            // single-instance guard: opening a new PiP must never leave an
            // older capture running beside it - a zombie thread holds a DXGI
            // duplication session and stacks up with every reopen (this used
            // to make the 3rd / 4th window progressively heavier)
            var previous = _activeInstance;
            if (previous != null && !ReferenceEquals(previous, this))
                previous.Dispose();
            _activeInstance = this;

            _sourceRectProvider = sourceRectProvider;
            _dispatcher = Dispatcher.CurrentDispatcher;
            _fps = Math.Max(1, fps);
            _running = true;

            // the D3D9Ex device and the shared surface are UI-thread objects
            // and the D3DImage back buffer lives on the UI thread as well:
            // create the device here (before the capture thread starts, so
            // its reads of the cached delegates are safe). If D3D9Ex is
            // unavailable (e.g. remote desktop) the GPU presentation path
            // stays disabled and the loop carries GDI frames only
            try { InitD3D9Ex(); }
            catch (Exception) { _d3d9Device = IntPtr.Zero; }
            Frame = new D3DImage();

            // the very first presentation must never be black: whenever the
            // front buffer becomes available (the window finished its first
            // render pass) the back buffer is re-attached immediately
            Frame.IsFrontBufferAvailableChanged += FrameIsFrontBufferAvailableChanged;

            _thread = new Thread(CaptureLoop)
            {
                IsBackground = true,
                Name = "DesktopCaptureSource"
            };
            _thread.Start();

            // UI-thread frame pump: checks for a newly published frame on a
            // high-frequency timer and performs the minimal hand-off only
            // when a new frame actually arrived (latest-frame-wins; the
            // capture thread never touches the dispatcher, so no push queue
            // can build up and frames never stall)
            _pushTimer = new DispatcherTimer(DispatcherPriority.Render, _dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(PushTimerIntervalMs)
            };
            _pushTimer.Tick += PushTimerTick;
            _pushTimer.Start();
        }

        /// <summary>
        /// Pauses or resumes frame production (UI thread). While paused the
        /// capture thread skips every engine iteration and the duplication
        /// session idles, so no frame of the ACTIVE desktop is published
        /// anymore - used when the PiP window is moved to another virtual
        /// desktop and the video is handed over to DWM thumbnails instead.
        /// Resuming re-enters the normal loop; a duplication session that went
        /// stale while idle is rebuilt by the existing acquire-failure retry
        /// machinery, so no explicit resume handshake is needed
        /// </summary>
        /// <param name="paused">true = stop publishing frames, false = resume</param>
        public void SetPaused(bool paused)
        {
            _paused = paused;
        }

        /// <summary>
        /// Stops the capture completely: the thread is joined AFTER it set its
        /// flag, so every capture-thread COM object (duplication session, D3D11
        /// device / context, opened shared view) is released by its finally
        /// block before this returns, and the UI-thread D3D9Ex stack (shared
        /// surface, device) is released right after. Idempotent - calling it
        /// twice is a no-op the second time
        /// </summary>
        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            if (ReferenceEquals(_activeInstance, this))
                _activeInstance = null;

            _running = false;

            // wait for the complete thread exit: the bounded waits inside the
            // loop (20 ms acquire, 500 ms surface hand-off) make this a ~50 ms
            // typical / ~600 ms worst case; a thread still alive after that
            // would be a bug, so it is logged loudly
            try { _thread?.Join(2000); }
            catch (Exception) { /* thread already gone */ }
            if (_thread != null && _thread.IsAlive)
                Logger.Instance.Warn("DesktopCapture: capture thread still alive after Dispose - check for a stuck iteration");

            // bindings read the source on the UI thread: stop the pump,
            // release the shared surface generation and the D3D9Ex device
            // there (the capture thread never touches these objects, so the
            // releases are safe even while the thread is still winding down)
            // and clear the image reference there
            try
            {
                _dispatcher?.BeginInvoke(new Action(() =>
                {
                    if (_pushTimer != null)
                    {
                        _pushTimer.Stop();
                        _pushTimer.Tick -= PushTimerTick;
                        _pushTimer = null;
                    }
                    if (Frame != null)
                        Frame.IsFrontBufferAvailableChanged -= FrameIsFrontBufferAvailableChanged;
                    ReleaseSharedTexture();
                    if (_d3d9Device != IntPtr.Zero)
                    {
                        ReleaseCom(_d3d9Device);
                        _d3d9Device = IntPtr.Zero;
                    }
                    if (_d3d9Ex != IntPtr.Zero)
                    {
                        ReleaseCom(_d3d9Ex);
                        _d3d9Ex = IntPtr.Zero;
                    }
                    Frame = null;
                }));
            }
            catch (Exception)
            {
                // dispatcher already shut down (app exit): the process is
                // going down anyway and the OS reclaims everything
            }
        }

        #endregion

        #region private fields

        // rotating pixel slots (GDI fallback only): the capture thread fills
        // one slot while the UI thread may still be reading another, so the
        // WritePixels blit never races a partially written frame (a slot is
        // reused only two frames later)
        private const int SlotCount = 3;

        private readonly Func<NativeStructs.Rect> _sourceRectProvider;
        private readonly Dispatcher _dispatcher;
        private readonly Thread _thread;
        private readonly int _fps;
        private volatile bool _running;

        // virtual-desktop fallback pause (set from the UI thread): while true
        // the capture thread stops feeding frames to BOTH engines, so the
        // active-desktop DXGI overwrite never reaches the (hidden) capture
        // image while the PiP window lives on another virtual desktop
        private volatile bool _paused;

        // single live instance: the constructor disposes whatever ran before
        // it, so zombie captures can never stack up across window reopens
        private static DesktopCaptureSource _activeInstance;
        private bool _disposed;

        // one-shot initial-fill scratch (capture thread only): GDI screenshot
        // bytes on their way into the staging texture when a freshly created
        // shared surface must be filled without any duplication frame arriving
        private byte[] _initScratch;

        // size of the last frame actually captured (the DXGI path may clip the
        // source rect to the monitor, so it can differ from the provider rect);
        // written by the capture thread with Volatile before publishing, read
        // by the UI thread after it
        private int _lastCapW;
        private int _lastCapH;

        // capture-thread owned GDI state (thread-affine: created / released on
        // the capture thread only)
        private Bitmap _backbuffer;
        private Graphics _graphics;
        private int _bufW;
        private int _bufH;
        private int _nextSlot;

        // the slot array is republished (volatile) whenever the captured size
        // changes; _sharedIndex points at the last fully written slot
        // (accessed exclusively through Volatile.Read / Volatile.Write)
        private byte[][] _slots;
        private int _sharedIndex = -1;

        // UI-thread frame pump: a high-frequency timer picks up newly
        // published frames (latest-frame-wins) so the hand-off runs only when
        // a new frame arrived and never queues up. _lastGdiIndex dedupes the
        // GDI blits; _lastPumpEngine detects engine switches (the displayed
        // source object changes with them)
        private DispatcherTimer _pushTimer;
        private int _lastGdiIndex = -1;
        private bool _lastPumpEngine;

        // UI-thread owned D3D9Ex shared surface generation (created and
        // released on the UI thread only; the capture thread reads the
        // published handle bits through Volatile and re-opens the surface on
        // its D3D11 device when they change. Old generations are never
        // closed - the handle lifetime is tied to the video memory and the
        // capture thread's opened reference extends it)
        private IntPtr _d3d9Ex;
        private IntPtr _d3d9Device;
        private IntPtr _sharedTex9;
        private IntPtr _sharedSurface;
        private long _sharedHandleBits;
        private int _sharedW;
        private int _sharedH;

        // capture-thread owned D3D11 view of the shared surface (re-opened
        // when the published handle changes; released by CleanupDxgi on the
        // capture thread)
        private IntPtr _sharedTex11;
        private long _openedHandleBits;

        // GPU frame hand-off: raised by the capture thread after the flush,
        // consumed by the UI pump on its next tick
        private volatile bool _gpuPublished;
        private volatile bool _dxgiActive;

        // DXGI desktop duplication state (capture-thread owned; every pointer
        // below is Released by CleanupDxgi on that same thread)
        private IntPtr _dxgiFactory;
        private IntPtr _dxgiAdapter;
        private IntPtr _dxgiOutput;
        private IntPtr _dxgiOutput1;
        private IntPtr _dxgiDuplication;
        private IntPtr _dxgiDevice;
        private IntPtr _dxgiContext;
        private IntPtr _frameInfoBuffer;
        private NativeStructs.Rect _dxgiDesktopRect;
        private int _acquireFailures;
        private int _idleIterations;
        private bool _dxgiStateLogged;

        // cached vtable delegates (capture thread only)
        private EnumAdaptersDelegate _fnEnumAdapters;
        private EnumOutputsDelegate _fnEnumOutputs;
        private OutputGetDescDelegate _fnOutputGetDesc;
        private Output1DuplicateOutputDelegate _fnOutput1DuplicateOutput;
        private AcquireNextFrameDelegate _fnAcquireNextFrame;
        private ReleaseFrameDelegate _fnReleaseFrame;
        private CopySubresourceRegionDelegate _fnCopySubresourceRegion;
        private OpenSharedResourceDelegate _fnOpenSharedResource;
        private FlushDelegate _fnFlush;
        private CreateTexture2DDelegate _fnCreateTexture2D;
        private MapDelegate _fnMap;
        private UnmapDelegate _fnUnmap;

        // UI-thread owned D3D9 delegates (initialized before the capture
        // thread starts, so its reads of them are safe)
        private CreateDeviceExDelegate _fnCreateDeviceEx;
        private CreateTexture9Delegate _fnCreateTexture9;
        private GetSurfaceLevelDelegate _fnGetSurfaceLevel;

        #endregion

        #region capture loop

        /// <summary>
        /// Capture loop (background thread): tries the GPU duplication path
        /// first, falls back to background GDI when unavailable, and releases
        /// every thread-affine resource on exit
        /// </summary>
        private void CaptureLoop()
        {
            var watch = Stopwatch.StartNew();
            var intervalMs = 1000 / _fps;
            try
            {
                TryInitDxgi();

                while (_running)
                {
                    // virtual-desktop fallback: stop feeding frames entirely
                    // (both engines) until the PiP window comes back to the
                    // origin desktop. The duplication session stays alive so
                    // the resume is instant
                    if (_paused)
                    {
                        Thread.Sleep(intervalMs);
                        continue;
                    }

                    long start = watch.ElapsedMilliseconds;
                    try
                    {
                        if (_dxgiActive)
                        {
                            DxgiIteration();
                        }
                        else
                        {
                            CaptureFrameGdi();

                            // keep re-trying the GPU path: a transient failure
                            // (or one that was unavailable at startup) must not
                            // cost duplication for good - GDI frames flow
                            // meanwhile and the DXGI path comes back on its own
                            _idleIterations++;
                            if (_idleIterations >= DxgiRetryIterations)
                            {
                                _idleIterations = 0;
                                TryInitDxgi();
                            }
                        }
                    }
                    catch (Exception)
                    {
                        // an unexpected error in one iteration must not kill
                        // the capture thread: drop the GPU state, keep
                        // publishing GDI frames and let the retry counter
                        // re-initialize duplication again
                        if (_dxgiActive)
                        {
                            CleanupDxgi();
                            _idleIterations = 0;
                        }
                    }

                    long due = start + intervalMs;
                    long now = watch.ElapsedMilliseconds;
                    if (_running && now < due)
                        Thread.Sleep((int)(due - now));
                }
            }
            finally
            {
                CleanupDxgi();
                _graphics?.Dispose();
                _graphics = null;
                _backbuffer?.Dispose();
                _backbuffer = null;
                Volatile.Write(ref _slots, null);
            }
        }

        #endregion

        #region GDI fallback

        /// <summary>
        /// GDI fallback frame: BitBlt the current source rect into the
        /// backbuffer on this thread, copy the pixels into the next free slot
        /// and request one UI-thread push. Frames are skipped silently when
        /// the source rect is empty or the screen DC is momentarily unavailable
        /// </summary>
        private void CaptureFrameGdi()
        {
            NativeStructs.Rect r;
            try { r = _sourceRectProvider(); }
            catch (Exception) { return; }

            int w = r.Width;
            int h = r.Height;
            if (w <= 0 || h <= 0)
                return;

            if (_backbuffer == null || w != _bufW || h != _bufH)
            {
                _graphics?.Dispose();
                _backbuffer?.Dispose();
                _backbuffer = new Bitmap(w, h, PixelFormat.Format32bppArgb);
                _graphics = Graphics.FromImage(_backbuffer);
                _bufW = w;
                _bufH = h;
            }

            try
            {
                _graphics.CopyFromScreen(r.Left, r.Top, 0, 0, new Size(w, h), CopyPixelOperation.SourceCopy);
            }
            catch (Exception)
            {
                // screen DC temporarily unavailable - skip this frame
                return;
            }

            BitmapData data;
            try
            {
                data = _backbuffer.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
            }
            catch (Exception)
            {
                return;
            }

            int idx;
            try
            {
                EnsureSlots(w, h);
                var slots = Volatile.Read(ref _slots);
                if (slots == null)
                    return;
                idx = _nextSlot;
                byte[] buffer = slots[idx];
                if (buffer == null || buffer.Length != w * h * 4)
                    return;
                Marshal.Copy(data.Scan0, buffer, 0, buffer.Length);
            }
            catch (Exception)
            {
                return;
            }
            finally
            {
                _backbuffer.UnlockBits(data);
            }

            PublishFrame(idx, w, h);
        }

        #endregion

        #region D3D9Ex shared surface (UI thread)

        /// <summary>
        /// Creates the D3D9Ex device used for the shared surface generation.
        /// Runs on the UI thread from the constructor. Any failure leaves the
        /// device null: the GPU presentation path then stays disabled (the
        /// duplication core early-returns without it) and the GDI fallback
        /// carries the frames - the minimal degradation for environments
        /// without a working D3D9Ex (e.g. remote desktop)
        /// </summary>
        private void InitD3D9Ex()
        {
            IntPtr d3d9ex;
            if (Direct3DCreate9Ex(D3D9SdkVersionEx, out d3d9ex) != 0 || d3d9ex == IntPtr.Zero)
            {
                Logger.Instance.Warn("DesktopCapture: Direct3DCreate9Ex failed - GPU presentation path disabled, GDI frames only");
                return;
            }
            _d3d9Ex = d3d9ex;
            _fnCreateDeviceEx = GetVtableDelegate<CreateDeviceExDelegate>(d3d9ex, SlotCreateDeviceEx);

            // the device never presents anything (it only creates and shares
            // textures): 1x1 backbuffer, unknown format, windowed, discard
            var parameters = new D3DPresentParameters
            {
                BackBufferWidth = 1,
                BackBufferHeight = 1,
                BackBufferFormat = 0, // D3DFMT_UNKNOWN
                SwapEffect = D3DSwapEffectDiscard,
                Windowed = 1
            };

            // hardware first, software vertex processing as the retry: on
            // hardware without a usable HAL path the device still has to hand
            // out shareable surfaces. No focus window (nothing is presented),
            // no returned adapter (the default one is used)
            IntPtr device = IntPtr.Zero;
            int hr = _fnCreateDeviceEx(d3d9ex, 0, D3DDevTypeHal, IntPtr.Zero,
                D3DCreateHwVertexProcessing | D3DCreateMultithreaded | D3DCreateFpuPreserve,
                ref parameters, IntPtr.Zero, out device);
            if (hr != 0 || device == IntPtr.Zero)
            {
                hr = _fnCreateDeviceEx(d3d9ex, 0, D3DDevTypeHal, IntPtr.Zero,
                    D3DCreateSwVertexProcessing | D3DCreateMultithreaded | D3DCreateFpuPreserve,
                    ref parameters, IntPtr.Zero, out device);
            }
            if (hr != 0 || device == IntPtr.Zero)
            {
                Logger.Instance.Warn("DesktopCapture: CreateDeviceEx failed - GPU presentation path disabled, GDI frames only");
                ReleaseCom(d3d9ex);
                _d3d9Ex = IntPtr.Zero;
                return;
            }

            _d3d9Device = device;
            _fnCreateTexture9 = GetVtableDelegate<CreateTexture9Delegate>(device, SlotCreateTexture9);
        }

        /// <summary>
        /// (Re)creates the shared render-target surface of exactly the given
        /// size and re-points the D3DImage back buffer at it (UI thread; only
        /// called when the selection size changes). The new generation is
        /// published BEFORE the old references are released: the capture
        /// thread may still hold an opened D3D11 reference to the old
        /// surface, which keeps its memory alive until it re-opens. Shared
        /// handles are never closed - their lifetime is tied to the video
        /// memory, and the capture thread detects the generation change
        /// through the published handle bits and re-opens by itself
        /// </summary>
        private void RecreateSharedTextureOnUi(int w, int h)
        {
            if (_d3d9Device == IntPtr.Zero || _fnCreateTexture9 == null)
                return;

            try
            {
                // a non-lockable render target: D3DPOOL_DEFAULT + shared
                // handle issued by CreateTexture itself (passing a pointer to
                // a NULL HANDLE makes the API generate one). A8R8G8B8 maps to
                // DXGI_FORMAT_B8G8R8A8_UNORM - exactly the pixel format of
                // the duplication desktop texture (and of the GDI
                // screenshots), so every copy into the surface is
                // format-identical and the alpha channel stays well-defined
                IntPtr tex9;
                IntPtr handle = IntPtr.Zero;
                if (_fnCreateTexture9(_d3d9Device, (uint)w, (uint)h, 1,
                        D3DUsageRenderTarget, D3DFmtA8R8G8B8, D3DPoolDefault,
                        out tex9, ref handle) != 0 || tex9 == IntPtr.Zero)
                    return;

                if (_fnGetSurfaceLevel == null)
                    _fnGetSurfaceLevel = GetVtableDelegate<GetSurfaceLevelDelegate>(tex9, SlotGetSurfaceLevel);

                IntPtr surface;
                if (_fnGetSurfaceLevel(tex9, 0, out surface) != 0 || surface == IntPtr.Zero)
                {
                    ReleaseCom(tex9);
                    return;
                }

                IntPtr oldTex9 = _sharedTex9;
                IntPtr oldSurface = _sharedSurface;

                // publish the new generation first: the capture thread picks
                // the handle bits up on its next frame and re-opens the
                // surface on its D3D11 device
                _sharedTex9 = tex9;
                _sharedSurface = surface;
                Volatile.Write(ref _sharedW, w);
                Volatile.Write(ref _sharedH, h);
                Volatile.Write(ref _sharedHandleBits, handle.ToInt64());

                if (Frame != null && Frame.IsFrontBufferAvailable)
                {
                    Frame.Lock();
                    try
                    {
                        Frame.SetBackBuffer(D3DResourceType.IDirect3DSurface9, surface);
                    }
                    finally
                    {
                        Frame.Unlock();
                    }
                }

                ReleaseCom(oldSurface);
                ReleaseCom(oldTex9);
            }
            catch (Exception)
            {
                // creation failed (e.g. out of memory): no generation is
                // published, EnsureSharedTexture reports the failure and the
                // loop's retry cycle re-initializes the GPU path
            }
        }

        /// <summary>
        /// Makes sure the shared surface matches the requested crop size
        /// (capture thread): when the size changed, asks the UI thread
        /// (which owns the D3D9Ex device and the D3DImage) to recreate it and
        /// waits for the new generation handle to be published. Returns false
        /// when the surface is unusable (no device, UI thread stalled, ...)
        /// </summary>
        private bool EnsureSharedTexture(int w, int h)
        {
            if (_d3d9Device == IntPtr.Zero || _fnCreateTexture9 == null)
                return false;

            if (Volatile.Read(ref _sharedW) == w && Volatile.Read(ref _sharedH) == h
                && Volatile.Read(ref _sharedHandleBits) != 0)
                return true;

            // size change: recreate on the UI thread and wait for the handle
            var done = new ManualResetEventSlim(false);
            try
            {
                _dispatcher.BeginInvoke(new Action(() =>
                {
                    try { RecreateSharedTextureOnUi(w, h); }
                    finally { done.Set(); }
                }));
            }
            catch (Exception)
            {
                return false; // dispatcher shutting down
            }

            if (!done.Wait(SharedTextureWaitMs))
                return false;

            return Volatile.Read(ref _sharedHandleBits) != 0
                && Volatile.Read(ref _sharedW) == w
                && Volatile.Read(ref _sharedH) == h;
        }

        /// <summary>
        /// Releases the shared surface generation owned by the UI thread
        /// (Dispose only). The capture thread's opened D3D11 reference keeps
        /// the underlying memory alive until the loop exits; the handles are
        /// never closed
        /// </summary>
        private void ReleaseSharedTexture()
        {
            Volatile.Write(ref _sharedHandleBits, 0);
            Volatile.Write(ref _sharedW, 0);
            Volatile.Write(ref _sharedH, 0);
            ReleaseCom(_sharedSurface);
            _sharedSurface = IntPtr.Zero;
            ReleaseCom(_sharedTex9);
            _sharedTex9 = IntPtr.Zero;
        }

        /// <summary>
        /// UI thread: the front buffer became available (the window finished
        /// its first render pass) - re-attach the back buffer and mark it
        /// dirty immediately, so a capture that started before the window was
        /// on screen presents as soon as it can
        /// </summary>
        private void FrameIsFrontBufferAvailableChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (Frame != null && Frame.IsFrontBufferAvailable)
                RefreshFrontBuffer();
        }

        /// <summary>
        /// Forces one back-buffer connection + dirty-rect refresh (UI thread;
        /// called by the PiP window when its first render pass is done):
        /// guarantees a visible image from the very first launch even when
        /// the desktop is static and nothing was published since the surface
        /// was attached
        /// </summary>
        public void ForceRefresh()
        {
            RefreshFrontBuffer();
        }

        /// <summary>
        /// UI thread: the minimal presentation hand-off - Lock, SetBackBuffer
        /// (the same pointer again is a documented no-op, which also re-arms
        /// the buffer after the front buffer became unavailable),
        /// AddDirtyRect, Unlock. No pixel data crosses to the CPU
        /// </summary>
        private void RefreshFrontBuffer()
        {
            int w = _sharedW;
            int h = _sharedH;
            if (!_dxgiActive || Frame == null || w <= 0 || h <= 0 || _sharedSurface == IntPtr.Zero)
                return;
            if (!Frame.IsFrontBufferAvailable)
                return;

            Frame.Lock();
            try
            {
                Frame.SetBackBuffer(D3DResourceType.IDirect3DSurface9, _sharedSurface);
                Frame.AddDirtyRect(new Int32Rect(0, 0, w, h));
            }
            finally
            {
                Frame.Unlock();
            }
        }

        #endregion

        #region DXGI desktop duplication

        /// <summary>
        /// Wraps the core initialization: any surprise leaves the flag false,
        /// and whatever COM objects were partially created are released so the
        /// loop stays on the GDI path cleanly. Called again periodically while
        /// the GDI path runs, so duplication is re-established as soon as the
        /// environment allows it (never a permanent demotion)
        /// </summary>
        private void TryInitDxgi()
        {
            try
            {
                InitDxgiCore();
            }
            catch (Exception)
            {
                _dxgiActive = false;
            }

            if (!_dxgiActive)
                CleanupDxgi();

            // state-transition logging: which engine is actually running stays
            // visible in the log without spamming per-frame
            if (_dxgiActive)
            {
                if (!_dxgiStateLogged)
                {
                    _dxgiStateLogged = true;
                    Logger.Instance.Info("DesktopCapture: DXGI desktop duplication ACTIVE (GPU-direct D3DImage path - CopySubresourceRegion + Flush, zero CPU pixel copies)");
                }
            }
            else if (_dxgiStateLogged)
            {
                _dxgiStateLogged = false;
                Logger.Instance.Warn("DesktopCapture: DXGI duplication unavailable - GDI frames meanwhile, automatic re-init scheduled");
            }
        }

        /// <summary>
        /// Creates the D3D11 device + DXGI factory, then walks every adapter /
        /// output and starts duplication on the first output whose desktop
        /// rectangle fully contains the initial source rect (multi-monitor
        /// aware). Early returns mean "duplication unavailable here": the GDI
        /// fallback takes over
        /// </summary>
        private void InitDxgiCore()
        {
            NativeStructs.Rect initial;
            try { initial = _sourceRectProvider(); }
            catch (Exception) { return; }
            if (initial.Width <= 0 || initial.Height <= 0)
                return;

            // the GPU presentation path needs the D3D9Ex shared surface as
            // the WPF back buffer; without the D3D9Ex device duplication
            // could not feed the UI at all, so the GDI path stays in charge
            if (_d3d9Device == IntPtr.Zero)
                return;

            // hardware device on the default adapter; NULL feature levels ask
            // for the highest the GPU supports. Any failure (no GPU, remote
            // desktop, ...) simply keeps the GDI path
            IntPtr device, context;
            if (D3D11CreateDevice(IntPtr.Zero, DriverTypeHardware, IntPtr.Zero, 0,
                    IntPtr.Zero, 0, D3D11SdkVersion, out device, IntPtr.Zero, out context) != 0
                || device == IntPtr.Zero || context == IntPtr.Zero)
                return;
            _dxgiDevice = device;
            _dxgiContext = context;

            _fnOpenSharedResource = GetVtableDelegate<OpenSharedResourceDelegate>(device, SlotOpenSharedResource);
            _fnFlush = GetVtableDelegate<FlushDelegate>(context, SlotFlush);
            _fnCopySubresourceRegion = GetVtableDelegate<CopySubresourceRegionDelegate>(context, SlotCopySubresourceRegion);
            _fnCreateTexture2D = GetVtableDelegate<CreateTexture2DDelegate>(device, SlotCreateTexture2D);
            _fnMap = GetVtableDelegate<MapDelegate>(context, SlotMap);
            _fnUnmap = GetVtableDelegate<UnmapDelegate>(context, SlotUnmap);

            // ref parameter: the static readonly field cannot be passed by ref
            Guid factoryIid = IID_IDXGIFactory;
            IntPtr factory;
            if (CreateDXGIFactory(ref factoryIid, out factory) != 0 || factory == IntPtr.Zero)
                return;
            _dxgiFactory = factory;
            _fnEnumAdapters = GetVtableDelegate<EnumAdaptersDelegate>(factory, SlotEnumAdapters);

            for (uint a = 0; _running; a++)
            {
                IntPtr adapter;
                if (_fnEnumAdapters(factory, a, out adapter) != 0 || adapter == IntPtr.Zero)
                    break;

                _fnEnumOutputs = GetVtableDelegate<EnumOutputsDelegate>(adapter, SlotEnumOutputs);

                for (uint o = 0; ; o++)
                {
                    IntPtr output;
                    if (_fnEnumOutputs(adapter, o, out output) != 0 || output == IntPtr.Zero)
                        break;

                    IntPtr output1 = IntPtr.Zero;
                    IntPtr dup = IntPtr.Zero;
                    NativeStructs.Rect deskRect = default(NativeStructs.Rect);
                    bool candidate = false;

                    try
                    {
                        if (_fnOutputGetDesc == null)
                            _fnOutputGetDesc = GetVtableDelegate<OutputGetDescDelegate>(output, SlotOutputGetDesc);

                        var desc = new DxgiOutputDesc();
                        if (_fnOutputGetDesc(output, out desc) == 0)
                        {
                            // rotated outputs (ROTATE90/180/270 = 2..4) are not
                            // supported: duplication would hand over frames in
                            // panel orientation. 0/1 (unspecified/identity) are
                            // both "not rotated" and accepted
                            if (desc.Rotation < 2)
                            {
                                deskRect = desc.DesktopCoordinates;
                                if (initial.Left >= deskRect.Left && initial.Top >= deskRect.Top &&
                                    initial.Right <= deskRect.Right && initial.Bottom <= deskRect.Bottom)
                                {
                                    output1 = QueryInterfaceSelf(output, IID_IDXGIOutput1);
                                    if (output1 != IntPtr.Zero)
                                    {
                                        if (_fnOutput1DuplicateOutput == null)
                                            _fnOutput1DuplicateOutput = GetVtableDelegate<Output1DuplicateOutputDelegate>(output1, SlotDuplicateOutput);
                                        if (_fnOutput1DuplicateOutput(output1, device, out dup) == 0 && dup != IntPtr.Zero)
                                            candidate = true;
                                    }
                                }
                            }
                        }
                    }
                    catch (Exception)
                    {
                        candidate = false;
                    }

                    if (candidate)
                    {
                        // refs transfer to the owned fields (released by CleanupDxgi)
                        _dxgiAdapter = adapter;
                        _dxgiOutput = output;
                        _dxgiOutput1 = output1;
                        _dxgiDuplication = dup;
                        _dxgiDesktopRect = deskRect;
                        _frameInfoBuffer = Marshal.AllocHGlobal(FrameInfoBufferSize); // over-allocated DXGI_OUTDUPL_FRAME_INFO
                        _fnAcquireNextFrame = GetVtableDelegate<AcquireNextFrameDelegate>(dup, SlotAcquireNextFrame);
                        _fnReleaseFrame = GetVtableDelegate<ReleaseFrameDelegate>(dup, SlotReleaseFrame);
                        _dxgiActive = true;
                        return;
                    }

                    // not usable: drop the refs taken for this probe
                    ReleaseCom(dup);
                    ReleaseCom(output1);
                    ReleaseCom(output);
                }

                ReleaseCom(adapter);
            }
            // no output fully contains the source rect (spanning monitors, DPI
            // virtualization mismatch, ...): the GDI path stays correct
        }

        /// <summary>
        /// One duplication iteration: make sure the shared surface matches the
        /// current crop size, (re)open it on the D3D11 side when the UI thread
        /// published a new generation, then acquire the next desktop frame and
        /// copy ONLY the crop box GPU-side into the shared surface, followed
        /// by a flush - the surface WPF composes from is then up to date and
        /// not a single pixel crosses to the CPU. When the desktop is
        /// completely static (acquire timeout) and the surface was just
        /// created, a one-shot GDI screenshot fills it instead, so the very
        /// first presentation shows real pixels and never stays black. Every
        /// acquired reference is released and the frame is always released
        /// back to the duplication (the pattern production capture stacks use)
        /// </summary>
        private void DxgiIteration()
        {
            // current crop, clipped to the duplicated monitor's desktop rect
            // (the provider is evaluated every frame, so crop changes are
            // picked up immediately)
            NativeStructs.Rect r;
            try { r = _sourceRectProvider(); }
            catch (Exception) { return; }

            int left = Math.Max(r.Left, _dxgiDesktopRect.Left);
            int top = Math.Max(r.Top, _dxgiDesktopRect.Top);
            int right = Math.Min(r.Right, _dxgiDesktopRect.Right);
            int bottom = Math.Min(r.Bottom, _dxgiDesktopRect.Bottom);
            int cw = right - left;
            int ch = bottom - top;
            if (cw <= 0 || ch <= 0)
                return;

            // shared surface of exactly the crop size (recreated on the UI
            // thread only when the selection size changes)
            if (!EnsureSharedTexture(cw, ch))
            {
                // unusable right now (device gone, UI thread stalled, out of
                // memory): let the retry counter re-initialize - never a
                // permanent demotion to GDI
                CleanupDxgi();
                _idleIterations = 0;
                return;
            }

            // D3D11 view of the shared surface: re-opened whenever the UI
            // thread published a new generation handle
            long bits = Volatile.Read(ref _sharedHandleBits);
            if (bits == 0 || _fnOpenSharedResource == null)
                return;
            bool justOpened = false;
            if (_sharedTex11 == IntPtr.Zero || _openedHandleBits != bits)
            {
                if (_sharedTex11 != IntPtr.Zero)
                {
                    ReleaseCom(_sharedTex11);
                    _sharedTex11 = IntPtr.Zero;
                }

                Guid texIid = IID_ID3D11Texture2D;
                IntPtr tex11;
                if (_fnOpenSharedResource(_dxgiDevice, new IntPtr(bits), ref texIid, out tex11) != 0
                    || tex11 == IntPtr.Zero)
                {
                    // the handle cannot be opened on this device (e.g. the
                    // D3D9Ex device landed on another adapter): reset the GPU
                    // path and let the retry cycle fix it
                    CleanupDxgi();
                    _idleIterations = 0;
                    Logger.Instance.Warn("DesktopCapture: OpenSharedResource failed - GPU path reset, GDI frames meanwhile");
                    return;
                }

                _sharedTex11 = tex11;
                _openedHandleBits = bits;
                justOpened = true;
            }

            IntPtr resource;
            int hr = _fnAcquireNextFrame(_dxgiDuplication, AcquireTimeoutMs, _frameInfoBuffer, out resource);
            if (hr != 0 || resource == IntPtr.Zero)
            {
                if (hr == DxgiErrorWaitTimeout && justOpened)
                {
                    // static desktop: no duplication frame arrives to fill
                    // the surface that was just created - one-shot GDI
                    // screenshot so the first presentation is never black
                    CaptureInitialFrameGdi(left, top, cw, ch);
                }
                HandleAcquireFailure(hr);
                return;
            }

            _acquireFailures = 0;

            try
            {
                IntPtr texture = QueryInterfaceSelf(resource, IID_ID3D11Texture2D);
                if (texture == IntPtr.Zero)
                    return;

                try
                {
                    // GPU-side partial copy: only the crop box leaves the
                    // duplication texture and lands directly in the shared
                    // surface WPF composes from - no CPU readback anywhere
                    var box = new D3D11Box
                    {
                        Left = (uint)(left - _dxgiDesktopRect.Left),
                        Top = (uint)(top - _dxgiDesktopRect.Top),
                        Front = 0,
                        Right = (uint)(right - _dxgiDesktopRect.Left),
                        Bottom = (uint)(bottom - _dxgiDesktopRect.Top),
                        Back = 1
                    };
                    _fnCopySubresourceRegion(_dxgiContext, _sharedTex11, 0, 0, 0, 0, texture, 0, ref box);

                    // push the copy to the GPU so the shared surface holds
                    // the fresh pixels when the UI pump hands it over
                    _fnFlush(_dxgiContext);

                    PublishGpuFrame(cw, ch);
                }
                finally
                {
                    ReleaseCom(texture);
                }
            }
            finally
            {
                ReleaseCom(resource);
                if (_dxgiDuplication != IntPtr.Zero)
                    _fnReleaseFrame(_dxgiDuplication);
            }
        }

        /// <summary>
        /// One-shot fill of a freshly created shared surface with a GDI
        /// screenshot of the crop region (capture thread only): a completely
        /// static desktop delivers no duplication frames, and without this
        /// the surface - and with it the very first presentation - would stay
        /// black until the screen moves. The pixels take the CPU route
        /// exactly once per surface creation (screenshot -> staging texture
        /// -> GPU copy into the shared surface -> publish); every per-frame
        /// path stays zero-copy. Skips silently when the screen DC is
        /// unavailable or the staging texture cannot be created - the next
        /// real duplication frame fills the surface then
        /// </summary>
        private void CaptureInitialFrameGdi(int left, int top, int cw, int ch)
        {
            if (_dxgiDevice == IntPtr.Zero || _dxgiContext == IntPtr.Zero
                || _sharedTex11 == IntPtr.Zero || _fnCreateTexture2D == null
                || _fnMap == null || _fnUnmap == null)
                return;

            if (_backbuffer == null || _bufW != cw || _bufH != ch)
            {
                _graphics?.Dispose();
                _backbuffer?.Dispose();
                _backbuffer = new Bitmap(cw, ch, PixelFormat.Format32bppArgb);
                _graphics = Graphics.FromImage(_backbuffer);
                _bufW = cw;
                _bufH = ch;
            }

            try
            {
                _graphics.CopyFromScreen(left, top, 0, 0, new Size(cw, ch), CopyPixelOperation.SourceCopy);
            }
            catch (Exception)
            {
                // screen DC temporarily unavailable - skip this one-shot fill
                return;
            }

            BitmapData data;
            try
            {
                data = _backbuffer.LockBits(new Rectangle(0, 0, cw, ch), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            }
            catch (Exception)
            {
                return;
            }

            IntPtr staging = IntPtr.Zero;
            try
            {
                // staging texture in the desktop duplication pixel format
                // (DXGI_FORMAT_B8G8R8A8_UNORM - the format the shared surface
                // maps to from A8R8G8B8), CPU-writable
                var desc = new D3D11Texture2DDesc
                {
                    Width = (uint)cw,
                    Height = (uint)ch,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = FmtB8G8R8A8Unorm,
                    SampleCount = 1,
                    SampleQuality = 0,
                    Usage = UsageStaging,
                    BindFlags = 0,
                    CPUAccessFlags = CpuAccessWrite,
                    MiscFlags = 0
                };
                if (_fnCreateTexture2D(_dxgiDevice, ref desc, IntPtr.Zero, out staging) != 0 || staging == IntPtr.Zero)
                    return;

                D3D11MappedSubresource mapped;
                if (_fnMap(_dxgiContext, staging, 0, MapWrite, 0, out mapped) != 0 || mapped.Data == IntPtr.Zero)
                    return;

                try
                {
                    // both pitches can be padded: copy row by row through a
                    // reused scratch buffer (one-shot path only)
                    int rowBytes = cw * 4;
                    if (_initScratch == null || _initScratch.Length != rowBytes * ch)
                        _initScratch = new byte[rowBytes * ch];
                    for (int y = 0; y < ch; y++)
                        Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), _initScratch, y * rowBytes, rowBytes);

                    int dstPitch = (int)mapped.RowPitch;
                    for (int y = 0; y < ch; y++)
                        Marshal.Copy(_initScratch, y * rowBytes, IntPtr.Add(mapped.Data, y * dstPitch), rowBytes);
                }
                finally
                {
                    _fnUnmap(_dxgiContext, staging, 0);
                }

                // full-extent box (staging and shared surface are exactly the
                // same size): one GPU-side copy puts the screenshot into the
                // surface WPF composes from
                var fullBox = new D3D11Box
                {
                    Left = 0,
                    Top = 0,
                    Front = 0,
                    Right = (uint)cw,
                    Bottom = (uint)ch,
                    Back = 1
                };
                _fnCopySubresourceRegion(_dxgiContext, _sharedTex11, 0, 0, 0, 0, staging, 0, ref fullBox);
                _fnFlush(_dxgiContext);

                PublishGpuFrame(cw, ch);
            }
            catch (Exception)
            {
                // one-shot best effort: a failure here only delays the first
                // frame until the next real duplication frame arrives
            }
            finally
            {
                _backbuffer.UnlockBits(data);
                ReleaseCom(staging);
            }
        }

        /// <summary>
        /// Classifies an AcquireNextFrame failure: the timeout simply means
        /// nothing changed on screen (perfectly normal for a static desktop),
        /// while any other HRESULT means the duplication broke (access lost on
        /// a secure desktop, device removed, ...). Real errors trigger a
        /// recreation attempt after a short cooldown; when even that fails,
        /// the duplication is handed back and the loop's retry counter
        /// re-initializes it from scratch - the GDI path is only a temporary
        /// carrier, never a permanent demotion
        /// </summary>
        private void HandleAcquireFailure(int hr)
        {
            if (hr == DxgiErrorWaitTimeout)
            {
                // static screen: no new frame arrived - completely normal
                Thread.Sleep(2);
                return;
            }

            _acquireFailures++;
            if (_acquireFailures < RecreateCooldown)
            {
                Thread.Sleep(5);
                return;
            }
            _acquireFailures = 0;

            if (RecreateDuplication())
                return;

            // recreation failed: release everything and let the GDI path
            // carry frames while the loop keeps re-trying a full init
            CleanupDxgi();
            _idleIterations = 0;
            Thread.Sleep(50);
        }

        /// <summary>
        /// Re-creates the duplication object on the same output (the output and
        /// its IDXGIOutput1 stay alive for exactly this purpose)
        /// </summary>
        private bool RecreateDuplication()
        {
            if (_dxgiDuplication == IntPtr.Zero || _dxgiOutput1 == IntPtr.Zero || _dxgiDevice == IntPtr.Zero)
                return false;

            try
            {
                if (_fnOutput1DuplicateOutput == null)
                    return false;

                IntPtr dup;
                if (_fnOutput1DuplicateOutput(_dxgiOutput1, _dxgiDevice, out dup) != 0 || dup == IntPtr.Zero)
                    return false;

                try
                {
                    // build the new delegates BEFORE touching the old state, so
                    // a surprise here leaves the previous duplication intact
                    var acquireFn = GetVtableDelegate<AcquireNextFrameDelegate>(dup, SlotAcquireNextFrame);
                    var releaseFn = GetVtableDelegate<ReleaseFrameDelegate>(dup, SlotReleaseFrame);

                    ReleaseCom(_dxgiDuplication);
                    _dxgiDuplication = dup;
                    _fnAcquireNextFrame = acquireFn;
                    _fnReleaseFrame = releaseFn;
                    _acquireFailures = 0;
                    return true;
                }
                catch (Exception)
                {
                    ReleaseCom(dup);
                    return false;
                }
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// Releases every DXGI / D3D object owned by the capture thread and the
        /// frame-info buffer (capture thread only). The loop carries GDI frames
        /// meanwhile and its retry counter re-initializes duplication, so this
        /// is never a permanent switch-away from the GPU path. The UI-thread
        /// D3D9Ex stack (shared surface generation, device) is NOT touched here
        /// </summary>
        private void CleanupDxgi()
        {
            _dxgiActive = false;
            if (_sharedTex11 != IntPtr.Zero)
            {
                ReleaseCom(_sharedTex11);
                _sharedTex11 = IntPtr.Zero;
            }
            _openedHandleBits = 0;
            ReleaseCom(_dxgiDuplication);
            _dxgiDuplication = IntPtr.Zero;
            ReleaseCom(_dxgiOutput1);
            _dxgiOutput1 = IntPtr.Zero;
            ReleaseCom(_dxgiOutput);
            _dxgiOutput = IntPtr.Zero;
            ReleaseCom(_dxgiAdapter);
            _dxgiAdapter = IntPtr.Zero;
            ReleaseCom(_dxgiContext);
            _dxgiContext = IntPtr.Zero;
            ReleaseCom(_dxgiDevice);
            _dxgiDevice = IntPtr.Zero;
            ReleaseCom(_dxgiFactory);
            _dxgiFactory = IntPtr.Zero;
            if (_frameInfoBuffer != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_frameInfoBuffer);
                _frameInfoBuffer = IntPtr.Zero;
            }
            _acquireFailures = 0;
        }

        #endregion

        #region shared slot / push machinery

        /// <summary>
        /// Makes sure the rotating slot buffers exist for the given captured
        /// size (capture thread only; a size change republishes the array and
        /// invalidates the shared index so the UI thread skips stale frames)
        /// </summary>
        private void EnsureSlots(int w, int h)
        {
            int size = w * h * 4;
            var slots = Volatile.Read(ref _slots);
            if (slots != null && slots.Length == SlotCount && slots[0] != null && slots[0].Length == size)
                return;

            slots = new byte[SlotCount][];
            for (int i = 0; i < SlotCount; i++)
                slots[i] = new byte[size];

            Volatile.Write(ref _slots, slots);
            Volatile.Write(ref _sharedIndex, -1);
            _nextSlot = 0;
        }

        /// <summary>
        /// Publishes a fully written GDI slot (capture thread): records the
        /// captured size and points the shared index at it. The UI-thread
        /// pump timer picks the slot up on its next tick (latest frame wins;
        /// no dispatcher call from the capture thread, so nothing can queue up)
        /// </summary>
        private void PublishFrame(int idx, int w, int h)
        {
            Volatile.Write(ref _lastCapW, w);
            Volatile.Write(ref _lastCapH, h);
            Volatile.Write(ref _sharedIndex, idx);
            _nextSlot = (idx + 1) % SlotCount;
        }

        /// <summary>
        /// Publishes a GPU-copied frame (capture thread): records the captured
        /// size and raises the published flag after the Flush; the UI-thread
        /// pump picks it up on its next tick (latest frame wins; no dispatcher
        /// call from the capture thread, so nothing can queue up)
        /// </summary>
        private void PublishGpuFrame(int w, int h)
        {
            Volatile.Write(ref _lastCapW, w);
            Volatile.Write(ref _lastCapH, h);
            // plain store to the volatile field IS the volatile (release)
            // store: it publishes the sizes written above to the pump
            _gpuPublished = true;
        }

        /// <summary>
        /// UI thread (pump timer tick): performs the minimal frame hand-off
        /// for whichever engine is running (latest-frame-wins: frames
        /// published between two ticks are skipped, so nothing queues up).
        /// - GPU path: the fresh pixels are already in the shared surface
        ///   (GPU copy + flush on the capture thread); the tick only guards
        ///   the front-buffer availability and runs the Lock / SetBackBuffer
        ///   (same pointer is a documented no-op, which also re-arms the
        ///   buffer after the front buffer became unavailable) / AddDirtyRect /
        ///   Unlock sequence - no pixel data crosses to the CPU.
        /// - GDI path: blits the newest published slot into the
        ///   <see cref="FallbackFrame"/> bitmap (recreated when the captured
        ///   size changed).
        /// Raises <see cref="FrameUpdated"/> when the displayed source object
        /// changes (engine switch or bitmap recreation)
        /// </summary>
        private void PushTimerTick(object sender, EventArgs e)
        {
            if (!_running)
                return;

            try
            {
                bool gpu = _dxgiActive;
                if (gpu != _lastPumpEngine)
                {
                    // engine switched: the displayed source object changed
                    _lastPumpEngine = gpu;
                    FrameUpdated?.Invoke(this, EventArgs.Empty);
                }

                if (gpu)
                {
                    // availability first: while the front buffer is not
                    // available yet (window still opening) the published flag
                    // is KEPT for a later tick - dropping it blindly is what
                    // used to leave the very first presentation black; the
                    // availability-changed handler refreshes as soon as the
                    // window can composite
                    if (Frame == null || !Frame.IsFrontBufferAvailable)
                        return;

                    // direct accesses: the field is volatile, so the load
                    // acquires and the clear is an ordinary volatile store
                    if (!_gpuPublished)
                        return;
                    _gpuPublished = false;

                    RefreshFrontBuffer();
                    return;
                }

                // GDI fallback: blit the newest published slot into the
                // WriteableBitmap (recreated when the captured size changed)
                int idx = Volatile.Read(ref _sharedIndex);
                if (idx < 0 || idx >= SlotCount)
                    return;

                int cw = Volatile.Read(ref _lastCapW);
                int ch = Volatile.Read(ref _lastCapH);
                if (cw <= 0 || ch <= 0)
                    return;

                var slots = Volatile.Read(ref _slots);
                if (slots == null || idx >= slots.Length)
                    return;

                byte[] buffer = slots[idx];
                if (buffer == null || buffer.Length != cw * ch * 4)
                    return;

                // a size change republished the slots and may coincide with
                // the previously written index: always process when the
                // bitmap does not match the current captured size
                bool recreated = FallbackFrame == null || FallbackFrame.PixelWidth != cw || FallbackFrame.PixelHeight != ch;
                if (idx == _lastGdiIndex && !recreated)
                    return; // nothing new since the last tick

                if (recreated)
                    FallbackFrame = new WriteableBitmap(cw, ch, 96, 96, PixelFormats.Bgra32, null);

                FallbackFrame.WritePixels(new Int32Rect(0, 0, cw, ch), buffer, cw * 4, 0);
                _lastGdiIndex = idx;

                if (recreated)
                    FrameUpdated?.Invoke(this, EventArgs.Empty);
            }
            catch (Exception)
            {
                // the PiP window may be closing mid-frame: dropping it is harmless
            }
        }

        #endregion

        #region DXGI / D3D9 / D3D11 interop

        // DXGI / D3D11 vtable slots, counted from the official dxgi.h /
        // dxgi1_2.h / d3d11.h declarations: IUnknown occupies 0-2; IDXGIObject
        // adds 4 methods (SetPrivateData, SetPrivateDataInterface,
        // GetPrivateData, GetParent) so interfaces deriving from it start
        // their own methods at 7
        private const int SlotQueryInterface = 0;
        private const int SlotRelease = 2;
        private const int SlotEnumAdapters = 7;        // IDXGIFactory
        private const int SlotEnumOutputs = 7;         // IDXGIAdapter
        private const int SlotOutputGetDesc = 7;       // IDXGIOutput
        private const int SlotDuplicateOutput = 22;    // IDXGIOutput1 (19 base + 3)
        private const int SlotAcquireNextFrame = 8;    // IDXGIOutputDuplication (7 base + 1)
        private const int SlotReleaseFrame = 14;       // IDXGIOutputDuplication (7 base + 7)
        private const int SlotOpenSharedResource = 28; // ID3D11Device
        // d3d11.h declares CopySubresourceRegion immediately before CopyResource (slot 47)
        private const int SlotCopySubresourceRegion = 46;
        private const int SlotFlush = 110;             // ID3D11DeviceContext
        private const int SlotCreateTexture2D = 5;     // ID3D11Device (IUnknown + 2)
        private const int SlotMap = 14;                // ID3D11DeviceContext (ID3D11DeviceChild + 7)
        private const int SlotUnmap = 15;

        // D3D9 vtable slots, counted from the d3d9.h interface declarations:
        // the DECLARE_INTERFACE blocks restate the complete flat vtable, so
        // the index inside the block IS the vtable slot (QueryInterface /
        // AddRef / Release at 0-2). IDirect3D9Ex::CreateDeviceEx = 20
        // (IDirect3D9 14 methods + 3 Ex methods before it),
        // IDirect3DDevice9::CreateTexture = 23 (IDirect3DDevice9Ex restates
        // it at the same slot), IDirect3DTexture9::GetSurfaceLevel = 18
        // (IDirect3DBaseTexture9 chain)
        private const int SlotCreateDeviceEx = 20;
        private const int SlotCreateTexture9 = 23;
        private const int SlotGetSurfaceLevel = 18;

        // D3D_DRIVER_TYPE_HARDWARE / D3D11_SDK_VERSION (ABI-stable values)
        private const int DriverTypeHardware = 1;
        private const int D3D11SdkVersion = 7;

        // one-shot initial-fill staging values (ABI-stable, verified against
        // d3d11.h / dxgiformat.h): usage, CPU write access, map type and the
        // desktop duplication pixel format the shared A8R8G8B8 surface maps to
        private const uint UsageStaging = 3;            // D3D11_USAGE_STAGING
        private const uint CpuAccessWrite = 0x00010000; // D3D11_CPU_ACCESS_WRITE
        private const uint MapWrite = 2;                // D3D11_MAP_WRITE
        private const uint FmtB8G8R8A8Unorm = 87;      // DXGI_FORMAT_B8G8R8A8_UNORM (0x57)

        // D3D9Ex interop values (ABI-stable, verified against d3d9.h /
        // d3d9types.h): SDK version, adapter (default), device type, texture
        // format, pool, usage and the behavior flags of the headless device
        // (nothing is ever presented through it)
        private const int D3D9SdkVersionEx = 32;       // D3D_SDK_VERSION
        private const uint D3DDevTypeHal = 1;          // D3DDEVTYPE_HAL
        private const uint D3DFmtA8R8G8B8 = 21;        // D3DFMT_A8R8G8B8 (maps to DXGI_FORMAT_B8G8R8A8_UNORM)
        private const uint D3DPoolDefault = 0;         // D3DPOOL_DEFAULT
        private const uint D3DUsageRenderTarget = 0x00000001; // D3DUSAGE_RENDERTARGET
        private const uint D3DSwapEffectDiscard = 1;   // D3DSWAPEFFECT_DISCARD
        private const uint D3DCreateFpuPreserve = 0x00000002;
        private const uint D3DCreateMultithreaded = 0x00000004;
        private const uint D3DCreateSwVertexProcessing = 0x00000020;
        private const uint D3DCreateHwVertexProcessing = 0x00000040;

        // DXGI_ERROR_WAIT_TIMEOUT = MAKE_HRESULT(1, 0x887A, 39): returned when
        // no new desktop frame arrived within the timeout (a static screen),
        // which must not be treated as a failure
        private const int DxgiErrorWaitTimeout = unchecked((int)0x887A0027);

        // acquire blocking timeout: waits for the next desktop frame instead of
        // spinning; a timeout simply means the screen did not change
        private const int AcquireTimeoutMs = 20;

        // recovery tuning: how many real acquire errors trigger one recreation
        // attempt; when that fails too, the loop retries a full re-init every
        // DxgiRetryIterations GDI iterations (the GPU path is never given up
        // on permanently)
        private const int RecreateCooldown = 25;
        private const int DxgiRetryIterations = 50;

        // UI-thread pump tick: frequent enough to catch every published frame
        // at 60 fps, cheap enough to idle at essentially zero cost
        private const int PushTimerIntervalMs = 8;

        // how long the capture thread waits for the UI thread to (re)create
        // the shared surface before skipping the frame
        private const int SharedTextureWaitMs = 500;

        // over-allocated stand-in for DXGI_OUTDUPL_FRAME_INFO (the struct is
        // never read; only its size matters to the API)
        private const int FrameInfoBufferSize = 128;

        private static readonly Guid IID_IDXGIFactory = new Guid("7B7166EC-21C7-44AE-B21A-C9AE321AE369");
        private static readonly Guid IID_IDXGIOutput1 = new Guid("00CDDEA8-939B-4B83-A340-A685226666CC");
        private static readonly Guid IID_ID3D11Texture2D = new Guid("6F15AAF2-D208-4E89-9AB4-489535D34F9C");

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DxgiOutputDesc
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string DeviceName;
            public NativeStructs.Rect DesktopCoordinates;
            [MarshalAs(UnmanagedType.Bool)]
            public bool AttachedToDesktop;
            public int Rotation;
            public IntPtr Monitor;
        }

        // D3DPRESENT_PARAMETERS layout verified against d3d9types.h: seven
        // UINT/DWORD fields first, then the HWND (8-byte aligned - the runtime
        // inserts the same 4 bytes of padding C does), then the remaining
        // fields. WINBOOL marshals as int
        [StructLayout(LayoutKind.Sequential)]
        private struct D3DPresentParameters
        {
            public uint BackBufferWidth;
            public uint BackBufferHeight;
            public uint BackBufferFormat;
            public uint BackBufferCount;
            public uint MultiSampleType;
            public uint MultiSampleQuality;
            public uint SwapEffect;
            public IntPtr hDeviceWindow;
            public int Windowed;
            public int EnableAutoDepthStencil;
            public uint AutoDepthStencilFormat;
            public uint Flags;
            public uint FullScreen_RefreshRateInHz;
            public uint PresentationInterval;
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
        private delegate int OpenSharedResourceDelegate(IntPtr self, IntPtr handle, ref Guid iid, out IntPtr resource);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void FlushDelegate(IntPtr self);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate void CopySubresourceRegionDelegate(IntPtr self, IntPtr dstResource, uint dstSubresource, uint dstX, uint dstY, uint dstZ, IntPtr srcResource, uint srcSubresource, ref D3D11Box srcBox);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int CreateDeviceExDelegate(IntPtr self, uint adapter, uint deviceType, IntPtr focusWindow, uint behaviorFlags, ref D3DPresentParameters parameters, IntPtr returnedAdapter, out IntPtr device);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int CreateTexture9Delegate(IntPtr self, uint width, uint height, uint levels, uint usage, uint format, uint pool, out IntPtr texture, ref IntPtr sharedHandle);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int GetSurfaceLevelDelegate(IntPtr self, uint level, out IntPtr surface);

        [DllImport("dxgi.dll", CallingConvention = CallingConvention.StdCall)]
        private static extern int CreateDXGIFactory(ref Guid riid, out IntPtr factory);

        [DllImport("d3d11.dll", CallingConvention = CallingConvention.StdCall)]
        private static extern int D3D11CreateDevice(
            IntPtr adapter, int driverType, IntPtr software, uint flags,
            IntPtr featureLevels, uint featureLevelCount, uint sdkVersion,
            out IntPtr device, IntPtr featureLevel, out IntPtr context);

        [DllImport("d3d9.dll", CallingConvention = CallingConvention.StdCall)]
        private static extern int Direct3DCreate9Ex(uint sdkVersion, out IntPtr d3d9ex);

        /// <summary>
        /// Reads one function pointer out of a COM object's vtable and wraps it
        /// as the given delegate type
        /// </summary>
        private static T GetVtableDelegate<T>(IntPtr com, int slot) where T : Delegate
        {
            var vtable = Marshal.ReadIntPtr(com);
            return (T)Marshal.GetDelegateForFunctionPointer(
                Marshal.ReadIntPtr(vtable, slot * IntPtr.Size), typeof(T));
        }

        /// <summary>
        /// QueryInterface through the object's own vtable (returns a new
        /// reference the caller must release), or IntPtr.Zero on failure
        /// </summary>
        private static IntPtr QueryInterfaceSelf(IntPtr com, Guid iid)
        {
            if (com == IntPtr.Zero)
                return IntPtr.Zero;
            try
            {
                var qi = GetVtableDelegate<QueryInterfaceDelegate>(com, SlotQueryInterface);
                IntPtr result;
                if (qi(com, ref iid, out result) != 0 || result == IntPtr.Zero)
                    return IntPtr.Zero;
                return result;
            }
            catch (Exception)
            {
                return IntPtr.Zero;
            }
        }

        /// <summary>
        /// Releases one COM reference through the object's own vtable (best
        /// effort; every release happens on the thread that owns the object)
        /// </summary>
        private static void ReleaseCom(IntPtr com)
        {
            if (com == IntPtr.Zero)
                return;
            try
            {
                var release = GetVtableDelegate<ReleaseDelegate>(com, SlotRelease);
                release(com);
            }
            catch (Exception)
            {
                // already gone: nothing to do
            }
        }

        #endregion

    }
}