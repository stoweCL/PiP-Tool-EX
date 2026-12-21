using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using PiP_Tool.Native;
using PiP_Tool.Shared;

namespace PiP_Tool.Services
{
    /// <summary>
    /// Desktop-region PiP BASE renderer (Task 24.3 as a virtual-desktop
    /// fallback, Task 24.7 promoted to the primary video source, Task 24.10
    /// stripped to base-only).
    ///
    /// Task 24.7 root cause: the former DXGI duplication path films the LIVE
    /// monitor, and Windows switches the monitor to another virtual desktop
    /// BEFORE DWM applies DWMWA_CLOAKED - so no reactive cloak poll can ever
    /// cut the foreign desktop in time (the 2026-12-07 logs prove it: the
    /// both-cloaked switch moment maps to separated=0, i.e. no fallback, and
    /// the DXGI frame is already overwritten). The only structurally safe
    /// design is one whose pixels NEVER depend on the active desktop: this
    /// class produces the frozen snapshot BASE of the creation-desktop
    /// region - an immediate best-effort read plus, Task 24.8, ONE deferred
    /// clean read once the selection cropper has closed and the origin
    /// desktop is re-confirmed active (the immediate read runs under the
    /// open cropper and can hand back black or fail; without the clean
    /// retry that made the whole PiP black). The base never reads the live
    /// monitor during the PiP's life, so not one frame of a foreign desktop
    /// can reach the video - at the switch moment, in Task View, or after
    /// moving to another desktop alike.
    ///
    /// Task 24.9 made the DWM thumbnails of the recorded windows the LIVE
    /// video layer: DWM composites their live surfaces into the PiP window,
    /// it works for GPU-composited content and is desktop-independent by
    /// construction. Task 24.10 therefore stripped this class to BASE-ONLY:
    /// the former ~30 fps PrintWindow overlay loop (per-window PrintWindow +
    /// GetDIBits readback + full-frame WritePixels / AddDirtyRect on the UI
    /// thread EVERY tick) was redundant with the thumbnails and was the
    /// dominant background load - and its per-tick full-frame publish
    /// dirtied the bound Image every 33 ms, forcing a re-render of the
    /// transparent window that fought window-drag moves for the UI thread
    /// (the reported desktop-PiP drag stutter). Compose is now dirty-driven:
    /// pixel work happens ONLY when the base was replaced (clean-capture
    /// success) or the selection changed SIZE (crop / reset); every other
    /// tick is two integer comparisons.
    ///
    /// The frame is still published as an OPAQUE Bgr32 WriteableBitmap: the
    /// frozen snapshot base fills every pixel no live thumbnail covers, so
    /// the origin desktop (wallpaper, taskbar, non-recorded content) stays
    /// visible instead of black bands or the foreign desktop.
    /// </summary>
    public sealed class FallbackComposer : IDisposable
    {
        private readonly DispatcherTimer _timer;

        private Func<NativeStructs.Rect> _selectionProvider;
        private WriteableBitmap _frame;
        private byte[] _pixels;

        // Task 24.7: creation-desktop BASE snapshot - the frozen backdrop
        // layer of the desktop PiP (Task 24.10: base-only; the live video
        // layer on top of it is the recorded-window DWM thumbnails DWM
        // composites into the window, so the former PrintWindow overlay is
        // gone). Every frame is this snapshot of the origin region - mapped
        // onto the current, possibly cropped selection - and it (frozen at
        // creation) never reads the LIVE monitor during the PiP's life, so
        // not one frame of a foreign virtual desktop can ever reach the
        // video.
        // Task 24.8 refinement: the snapshot is captured at creation in two
        // gated steps - an immediate best-effort read and, once the
        // cropper has closed and the origin desktop is re-confirmed, one
        // deferred CLEAN read that replaces the base (see the fields below).
        // After that the base is frozen again: no re-capture ever happens
        // while the PiP lives, which is exactly the overwrite Task 24.7
        // eliminated
        private NativeStructs.Rect _origRect;
        private byte[] _basePixels;
        private int _baseW, _baseH;
        // Task 24.10: set when a capture replaced the base pixels, so the
        // dirty-driven Compose re-publishes even though the selection size
        // did not change (consumed after a successful publish, re-armed on a
        // failed one - see Compose)
        private bool _baseDirty;
        // 2026-12-07 (Build 61): crop-drag base-canvas freeze - while set,
        // the 33 ms tick skips Compose (the frame stays the frozen canvas
        // the view model crops with its per-step Viewbox source rect -
        // Build 62); managed by PrepareFrameForDrag / PauseForDrag /
        // ResumeForDrag around a desktop-source crop drag
        private bool _dragPaused;

        // Task 24.8: DEFERRED CLEAN BASE CAPTURE. The one-shot immediate
        // snapshot runs inside InitDesktopPip - while the selection cropper
        // is STILL OPEN (the cropper closes only after the PiP window is
        // shown) and before the PiP window itself exists on screen. That is
        // an untested screen-read context: if the copy fails or hands back
        // black content, the old code had no retry and no logging, and the
        // one-shot base stayed black forever (the completely black desktop
        // PiP of the 2026-12-07 11:59 logs). A clean capture therefore runs
        // a few hundred milliseconds later - after the cropper has closed
        // (logs: +78..129 ms after init) and after the PiP window is shown
        // and excluded from screen capture (WDA_EXCLUDEFROMCAPTURE, applied
        // from Loaded) - GATED on the creation desktop being confirmed
        // active (the view model's gate callback), retried until a deadline,
        // and it REPLACES the base only when it captured real content. The
        // zero-foreign-frames guarantee is untouched: the clean capture
        // happens at creation time (origin desktop confirmed) and the base
        // is frozen again afterwards - no live monitor read during the PiP's
        // life
        private Func<bool> _captureGate;
        private DateTime _cleanCaptureNotBefore;
        private DateTime _cleanCaptureDeadline;
        private int _cleanCaptureAttempts;
        private bool _cleanCaptureDone;
        private bool _cleanCaptureWaitingLogged;

        // Task 24.8: one-shot diagnostics - a failure must be logged ONCE,
        // never repeated (logs.txt must stay readable): the next
        // real-machine run has to be self-explanatory
        private bool _composeErrorLogged;
        private bool _firstFrameLogged;

        public FallbackComposer()
        {
            _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
            _timer.Tick += (s, e) => { MaybeCleanCapture(); if (!_dragPaused) Compose(); };
        }

        /// <summary>
        /// Gets the current composite frame (null before the first Start)
        /// </summary>
        public ImageSource Frame => _frame;

        /// <summary>
        /// Task 24.7: raised when the composite bitmap OBJECT is replaced
        /// because the selection changed size (a crop or reset). The frame is
        /// otherwise a stable WriteableBitmap refreshed in place via
        /// WritePixels + AddDirtyRect (which the bound Image tracks on its
        /// own), so this event only matters on those size changes - the view
        /// model re-raises its DesktopFrame binding to pick up the new object
        /// </summary>
        public event EventHandler FrameRecreated;

        /// <summary>
        /// Starts the base renderer: an immediate best-effort base snapshot
        /// is captured here (the cropper may still be open - its selection
        /// hole is transparent, but the context is untested, so a failed or
        /// black immediate capture is only marked as such), the first frame
        /// is composed synchronously (so the PiP never flashes an empty
        /// window) and the timer then drives the DEFERRED clean capture
        /// until Stop / Dispose. Task 24.8: once the cropper has closed and
        /// the view model's gate confirms the creation desktop is active,
        /// the base is re-captured and REPLACED with the clean content
        /// (bounded retries, black results never replace a base). Task
        /// 24.10: Compose is dirty-driven - the selection is still read
        /// through the provider every tick, so a crop / reset size change
        /// is picked up immediately, while an unchanged tick does no pixel
        /// work at all
        /// </summary>
        /// <param name="selectionProvider">Returns the current selection (screen coordinates)</param>
        /// <param name="origRect">The ORIGINAL selected desktop region (screen coordinates): the snapshot is captured from it and every later (cropped) selection is mapped back onto it</param>
        /// <param name="captureGate">Task 24.8: returns true only while the creation desktop is confirmed active (view-model state); the deferred clean capture never runs when this returns false</param>
        public void Start(Func<NativeStructs.Rect> selectionProvider, NativeStructs.Rect origRect, Func<bool> captureGate)
        {
            _selectionProvider = selectionProvider;
            _origRect = origRect;
            _captureGate = captureGate;

            // Task 24.8: deferred clean-capture window. The cropper closes
            // ~80-130 ms after init (2026-12-07 logs) and the PiP window is
            // shown + capture-excluded right after init, so the first clean
            // attempt may happen 450 ms in; it keeps retrying every tick
            // until a real capture succeeds or the 15 s deadline passes
            _cleanCaptureNotBefore = DateTime.UtcNow.AddMilliseconds(450);
            _cleanCaptureDeadline = DateTime.UtcNow.AddSeconds(15);
            _cleanCaptureAttempts = 0;
            _cleanCaptureDone = false;
            _cleanCaptureWaitingLogged = false;
            _composeErrorLogged = false;
            _firstFrameLogged = false;
            _baseDirty = false;

            // immediate best-effort base: real content becomes the base at
            // once, a failed / black result leaves the base null (the frame
            // composes black until the clean capture replaces it) and is
            // logged with the exact reason
            string error;
            byte[] pixels;
            int w, h;
            if (TryCaptureScreen(origRect, out pixels, out w, out h, out error))
            {
                _basePixels = pixels;
                _baseW = w;
                _baseH = h;
                Logger.Instance.Info("VD snapshot: immediate base capture ok " + w + "x" + h);
            }
            else
            {
                _basePixels = null;
                _baseW = 0;
                _baseH = 0;
                Logger.Instance.Warn("VD snapshot: immediate base capture unusable (" + error
                    + ") - clean capture will retry after the cropper closes");
            }

            Compose();
            _timer.Start();
        }

        /// <summary>
        /// 2026-12-07 (Build 61) crop-drag base-canvas freeze support.
        /// CONVERGE: at drag start the frame is brought to the drag-start
        /// selection ONCE - a synchronous re-blit from the EXISTING
        /// snapshot base (no screen read, no capture; free in the common
        /// case where the 33 ms tick already converged, one publish when it
        /// had not). Returns false when no usable frame exists afterwards
        /// (the view model then keeps the unfrozen Fill behavior).
        /// PAUSE / RESUME: while paused the 33 ms tick skips Compose, so
        /// the frame stays the frozen canvas the view model crops with its
        /// per-step Viewbox source rect - Build 62 (zero pixel work, zero
        /// WritePixels / lock contention mid-drag); the release resumes
        /// with ONE synchronous final compose, so the first post-drag frame
        /// is the exact final selection at zero lag
        /// </summary>
        public bool PrepareFrameForDrag(NativeStructs.Rect sel)
        {
            if (_frame == null || _frame.PixelWidth != sel.Width || _frame.PixelHeight != sel.Height)
                Compose();
            return _frame != null && _frame.PixelWidth == sel.Width && _frame.PixelHeight == sel.Height;
        }

        /// <summary>
        /// 2026-12-07 (Build 61): pauses the per-tick composition for the
        /// duration of a crop drag (see PrepareFrameForDrag / ResumeForDrag)
        /// </summary>
        public void PauseForDrag()
        {
            _dragPaused = true;
        }

        /// <summary>
        /// 2026-12-07 (Build 61): resumes the per-tick composition and
        /// publishes the final frame synchronously (drag release)
        /// </summary>
        public void ResumeForDrag()
        {
            _dragPaused = false;
            Compose();
        }

        /// <summary>
        /// Task 24.8: the deferred clean base capture, driven by the loop
        /// tick. Runs only after the not-before time (cropper closed, PiP
        /// shown and capture-excluded), only while the view model's gate
        /// confirms the creation desktop is active, and only until a real
        /// (non-black) capture succeeds or the deadline passes. A successful
        /// clean capture REPLACES the base - the frozen snapshot the whole
        /// PiP life is composed from is from now on this clean creation-
        /// desktop content; afterwards no live monitor read ever happens
        /// again, so the zero-foreign-frames guarantee holds exactly as in
        /// Task 24.7
        /// </summary>
        private void MaybeCleanCapture()
        {
            if (_cleanCaptureDone)
                return;

            var now = DateTime.UtcNow;
            if (now < _cleanCaptureNotBefore)
                return;

            if (now > _cleanCaptureDeadline)
            {
                _cleanCaptureDone = true;
                Logger.Instance.Warn("VD snapshot: clean capture gave up at the deadline after "
                    + _cleanCaptureAttempts + " attempt(s) - keeping the immediate base");
                return;
            }

            if (_captureGate != null && !_captureGate())
            {
                // creation desktop not confirmed active (PiP not shown yet,
                // our window cloaked, or the recorded sources all cloaked):
                // capturing now could read a FOREIGN desktop - never do it.
                // Wait for a later tick (the deadline bounds the wait)
                if (!_cleanCaptureWaitingLogged)
                {
                    _cleanCaptureWaitingLogged = true;
                    Logger.Instance.Info("VD snapshot: clean capture waiting - creation desktop not confirmed active yet");
                }
                return;
            }

            _cleanCaptureAttempts++;
            string error;
            byte[] pixels;
            int w, h;
            if (TryCaptureScreen(_origRect, out pixels, out w, out h, out error))
            {
                _basePixels = pixels;
                _baseW = w;
                _baseH = h;
                _cleanCaptureDone = true;
                // Task 24.10: dirty-driven compose - the replacement base
                // must be re-published even though the selection size is
                // unchanged
                _baseDirty = true;
                Logger.Instance.Info("VD snapshot: clean base capture ok " + w + "x" + h
                    + " (attempt " + _cleanCaptureAttempts + ") - base replaced, video frozen on it");
            }
            else
            {
                Logger.Instance.Warn("VD snapshot: clean capture attempt " + _cleanCaptureAttempts
                    + " unusable (" + error + ") - retrying next tick");
            }
        }

        /// <summary>
        /// Stops the loop (the last frame stays readable until the next
        /// Start. Task 24.10: the GDI caches are gone with the PrintWindow
        /// overlay - there is nothing left to release beyond the timer)
        /// </summary>
        public void Stop()
        {
            _timer.Stop();
            _selectionProvider = null;
        }

        /// <inheritdoc />
        public void Dispose()
        {
            Stop();
            _frame = null;
            _pixels = null;
            _basePixels = null;
            _baseW = 0;
            _baseH = 0;
        }

        /// <summary>
        /// Composes one frame (Task 24.10, dirty-driven): fills it with the
        /// creation-desktop BASE snapshot - mapped from the original region
        /// onto the current, possibly cropped selection - and publishes the
        /// bitmap. Does NOTHING unless the base was replaced (_baseDirty:
        /// clean-capture success) or the selection changed SIZE (crop /
        /// reset): the live video layer is the DWM thumbnails DWM composites
        /// into the window, not pixels of this image, and a per-tick
        /// full-frame WritePixels + AddDirtyRect would dirty the bound Image
        /// every 33 ms - re-rendering the transparent window and fighting a
        /// drag move for the UI thread (the reported desktop-PiP drag
        /// stutter). The result is fully opaque: the snapshot supplies the
        /// desktop (wallpaper, taskbar, non-recorded content) wherever no
        /// live thumbnail covers a pixel, so neither black bands nor the
        /// foreign desktop can ever appear. When no snapshot is available
        /// (the one-shot capture failed) the frame is cleared instead so
        /// stale pixels never leak
        /// </summary>
        private void Compose()
        {
            try
            {
                if (_selectionProvider == null)
                    return;

                var sel = _selectionProvider();
                int w = sel.Width;
                int h = sel.Height;
                if (w <= 0 || h <= 0)
                    return;

                // Task 24.10 dirty-driven gate: rebuild ONLY when the base
                // was replaced (_baseDirty) or the selection changed size.
                // Every other tick returns here after two integer
                // comparisons - no bitmap allocation, no pixel work, no
                // WritePixels, no dirty-rect publish
                bool sizeChanged = _frame == null || _frame.PixelWidth != w || _frame.PixelHeight != h;
                if (!_baseDirty && !sizeChanged)
                    return;

                // (re)allocate the composite when the selection size changed
                if (sizeChanged)
                {
                    _frame = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgr32, null);
                    _pixels = new byte[w * h * 4];
                    // Task 24.7: the bitmap OBJECT changed, so the bound Image
                    // must re-read it - notify the view model (in-place
                    // WritePixels updates below need no notification)
                    try { FrameRecreated?.Invoke(this, EventArgs.Empty); }
                    catch (Exception) { /* a subscriber must never break composition */ }
                }

                // Task 24.7: base layer = the creation-desktop snapshot mapped
                // onto the current selection. At 100% scaling the snapshot is
                // 1:1 with the original region, so the source offset is just
                // the crop offset; the scale factors keep it correct at any DPI
                bool baseBlitted = false;
                if (_basePixels != null && _baseW > 0 && _baseH > 0
                    && _origRect.Width > 0 && _origRect.Height > 0)
                {
                    int srcX0 = (int)Math.Round((sel.Left - _origRect.Left) * (float)_baseW / _origRect.Width);
                    int srcY0 = (int)Math.Round((sel.Top - _origRect.Top) * (float)_baseH / _origRect.Height);
                    if (srcX0 < 0) srcX0 = 0;
                    if (srcY0 < 0) srcY0 = 0;
                    int bw = Math.Min(w, _baseW - srcX0);
                    int bh = Math.Min(h, _baseH - srcY0);
                    if (bw > 0 && bh > 0)
                    {
                        BlitBaseTopDown(_basePixels, _baseW, srcX0, srcY0, _pixels, w, bw, bh);
                        baseBlitted = true;
                    }
                }
                if (!baseBlitted)
                    Array.Clear(_pixels, 0, _pixels.Length);

                // WPF WriteableBitmap: WritePixels copies the composite
                // buffer into the back buffer (there is no Write() - that is
                // the UWP API), then the dirty rect publishes the frame
                _frame.WritePixels(new Int32Rect(0, 0, w, h), _pixels, w * 4, 0);
                _frame.AddDirtyRect(new Int32Rect(0, 0, w, h));
                // Task 24.10: published - the dirty flag is consumed here
                // (AFTER the publish, so a failed compose re-arms it below)
                _baseDirty = false;

                // Task 24.8: the one-shot frame report - this single line
                // makes the next real-machine run self-explanatory: the
                // composite size, whether the snapshot base filled the
                // frame, and the sampled mean luminance (0 = the published
                // frame is black)
                if (!_firstFrameLogged)
                {
                    _firstFrameLogged = true;
                    Logger.Instance.Info("VD compose: first frame published " + w + "x" + h
                        + ", base=" + (baseBlitted ? "snapshot" : "CLEARED (no usable base yet)")
                        + ", meanLuma=" + SampleMeanLuma(_pixels));
                }
            }
            catch (Exception ex)
            {
                // composition must never take the UI thread down: the last
                // published frame simply stays on screen. Task 24.8: the
                // first exception is logged ONCE - a 30 fps repeat must not
                // flood logs.txt, but a failure may never stay silent again
                // (the Task 24.8 black PiP had zero diagnostics)
                if (!_composeErrorLogged)
                {
                    _composeErrorLogged = true;
                    // Task 24.9: log the FULL exception (type + message +
                    // stack) once. The 2026-12-07 12:14 run recorded only
                    // "InvalidOperationException: <image-lock message>" from
                    // the compose loop with no way to tell WHICH call threw
                    // (the publish path - WritePixels / AddDirtyRect - or
                    // elsewhere); the stack makes the next occurrence
                    // self-locating. One-shot, so logs.txt stays readable
                    Logger.Instance.Error("VD compose: composition exception (logged once): " + ex);
                }

                // Task 24.10: re-arm the dirty flag so the next tick retries
                // the publish - a failed compose must not silently drop the
                // replaced base or the just-reallocated frame
                _baseDirty = true;
            }
        }

        /// <summary>
        /// Task 24.8: captures a screen region with GDI
        /// (Graphics.CopyFromScreen - the same screen-capture primitive the
        /// DXGI service's GDI fallback uses) into a fresh BGRA buffer, and
        /// REFUSES the result when it is uniformly black: a black capture
        /// means the screen read produced no usable content (transient
        /// failure, or a context that renders black to screen-capture APIs),
        /// and publishing it as the base would make the whole PiP black -
        /// exactly the Task 24.8 regression. The buffer is top-down
        /// (LockBits on a CopyFromScreen bitmap); the caller decides whether
        /// the pixels become the base (immediate) or replace it (clean)
        /// </summary>
        /// <param name="rect">The region to capture (screen coordinates)</param>
        /// <param name="pixels">Receives the top-down BGRA buffer when the capture is usable</param>
        /// <param name="width">Receives the buffer width in pixels</param>
        /// <param name="height">Receives the buffer height in pixels</param>
        /// <param name="error">Receives the human-readable failure reason when unusable</param>
        /// <returns>true when real (non-black) content was captured</returns>
        private static bool TryCaptureScreen(NativeStructs.Rect rect, out byte[] pixels, out int width, out int height, out string error)
        {
            pixels = null;
            width = 0;
            height = 0;
            error = null;

            int w = rect.Width;
            int h = rect.Height;
            if (w <= 0 || h <= 0)
            {
                error = "empty region " + w + "x" + h;
                return false;
            }

            try
            {
                using (var bmp = new System.Drawing.Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
                using (var gfx = System.Drawing.Graphics.FromImage(bmp))
                {
                    gfx.CopyFromScreen(rect.Left, rect.Top, 0, 0,
                        new System.Drawing.Size(w, h), System.Drawing.CopyPixelOperation.SourceCopy);
                    var data = bmp.LockBits(new System.Drawing.Rectangle(0, 0, w, h),
                        System.Drawing.Imaging.ImageLockMode.ReadWrite,
                        System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                    try
                    {
                        pixels = new byte[w * h * 4];
                        System.Runtime.InteropServices.Marshal.Copy(data.Scan0, pixels, 0, pixels.Length);
                    }
                    finally
                    {
                        bmp.UnlockBits(data);
                    }
                }
            }
            catch (Exception ex)
            {
                // the screen DC was momentarily unavailable (or GDI+ failed):
                // report the exact reason so logs.txt is self-explanatory
                pixels = null;
                error = "CopyFromScreen threw: " + ex.GetType().Name + ": " + ex.Message;
                return false;
            }

            if (LooksBlack(pixels))
            {
                pixels = null;
                error = "captured content is uniformly BLACK";
                return false;
            }

            width = w;
            height = h;
            return true;
        }

        /// <summary>
        /// Task 24.8: samples ~1024 pixels spread over the buffer and
        /// reports true only when EVERY sampled pixel is pure black
        /// (B = G = R = 0; the alpha byte is ignored). Real desktop content
        /// - wallpaper, windows, video - is never uniformly pure black over
        /// a spread sample, while a failed / unrendered screen read is; the
        /// check is deliberately conservative so a legitimately dark region
        /// (e.g. a night-scene video inside the selection) still passes
        /// </summary>
        private static bool LooksBlack(byte[] pixels)
        {
            if (pixels == null)
                return true;
            int count = pixels.Length / 4;
            if (count == 0)
                return true;
            int step = Math.Max(1, count / 1024);
            for (int i = 0; i < count; i += step)
            {
                int o = i * 4;
                if (pixels[o] != 0 || pixels[o + 1] != 0 || pixels[o + 2] != 0)
                    return false;
            }
            return true;
        }

        /// <summary>
        /// Task 24.8: sampled mean luminance (0-255) of a composite buffer -
        /// the one-shot frame report uses it to state objectively whether
        /// the published frame carries content (0 = black) without dumping
        /// pixel data into logs.txt
        /// </summary>
        private static int SampleMeanLuma(byte[] pixels)
        {
            if (pixels == null)
                return -1;
            int count = pixels.Length / 4;
            if (count == 0)
                return -1;
            int step = Math.Max(1, count / 1024);
            long sum = 0;
            int n = 0;
            for (int i = 0; i < count; i += step)
            {
                int o = i * 4;
                sum += (pixels[o] + pixels[o + 1] + pixels[o + 2]) / 3;
                n++;
            }
            return n == 0 ? -1 : (int)(sum / n);
        }

        /// <summary>
        /// Copies the snapshot sub-rectangle (srcX0, srcY0, w x h, TOP-DOWN -
        /// unlike the bottom-up GetDIBits DIB the CopyFromScreen LockBits
        /// buffer is already top-down) into the composite at (0, 0), one
        /// contiguous memcpy per row. The composite is Bgr32, so the snapshot's
        /// alpha byte is carried along but ignored
        /// </summary>
        private static void BlitBaseTopDown(byte[] src, int srcW, int srcX0, int srcY0,
                                            byte[] dst, int dstW, int w, int h)
        {
            for (int row = 0; row < h; row++)
            {
                int srcOff = ((srcY0 + row) * srcW + srcX0) * 4;
                int dstOff = row * dstW * 4;
                Buffer.BlockCopy(src, srcOff, dst, dstOff, w * 4);
            }
        }
    }
}