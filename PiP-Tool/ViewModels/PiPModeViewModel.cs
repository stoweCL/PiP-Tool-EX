using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Forms;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using GalaSoft.MvvmLight;
using GalaSoft.MvvmLight.CommandWpf;
using PiP_Tool.DataModel;
using PiP_Tool.Interfaces;
using PiP_Tool.MachineLearning;
using PiP_Tool.Native;
using PiP_Tool.Shared;
using PiP_Tool.Shared.Helpers;
using PiP_Tool.Services;
using PiP_Tool.Views;
using Application = System.Windows.Application;
using Brush = System.Windows.Media.Brush;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using Point = System.Drawing.Point;

namespace PiP_Tool.ViewModels
{
    public class PiPModeViewModel : ViewModelBase, ICloseable, IDisposable
    {

        #region public

        /// <summary>
        /// Gets or sets window title
        /// </summary>
        public string Title
        {
            get => _title;
            set
            {
                _title = value;
                RaisePropertyChanged();
            }
        }

        public const int MinSize = 100;

        /// <summary>
        /// Window minimum size in BOTH dimensions (2026-12-07 tiny-crop fix):
        /// MinWidth / MinHeight (the WPF minimum-tracking size that also
        /// clamps every programmatic SetWindowPos) drop from the ratio-scaled
        /// MinSize derivation to this tiny floor so an extreme crop can
        /// shrink the window down to ~24x24 instead of being clamped at
        /// 100+ px. The clamping mismatch this removed (fields written with
        /// the computed sub-minimum size while the native window stayed at
        /// the minimum) is what made previously cropped regions / margins
        /// bleed over the video. Normal resize drags are unaffected: their
        /// own MinSize-based math keeps the window >= ~100 px anyway
        /// </summary>
        public const int MinWindowSize = 24;
        public const float DefaultSizePercentage = 0.25f;
        public const float DefaultPositionPercentage = 0.1f;
        public const int TopBarHeight = 30;

        public event EventHandler<EventArgs> RequestClose;

        /// <summary>
        /// スクリーンショット撮影成功時の控えめな視覚フィードバック要求イベント
        /// </summary>
        public event EventHandler ScreenshotFlashRequested;

        public ICommand LoadedCommand { get; }
        public ICommand CloseCommand { get; }
        public ICommand ClosingCommand { get; }
        public ICommand ChangeSelectedWindowCommand { get; }
        public ICommand MouseEnterCommand { get; }
        public ICommand MouseLeaveCommand { get; }
        public ICommand DpiChangedCommand { get; }
        public ICommand ResetCropCommand { get; }
        public ICommand ToggleMenuPinCommand { get; }
        public ICommand ToggleMenuHiddenCommand { get; }
        public ICommand SetMenuHoverModeCommand { get; }
        public ICommand SetMenuPinModeCommand { get; }
        public ICommand SetMenuHiddenModeCommand { get; }
        public ICommand ToggleTopmostCommand { get; }
        public ICommand MinimizeCommand { get; }
        public ICommand ToggleMaximizeCommand { get; }
        public ICommand ShowHelpCommand { get; }
        public ICommand TakeScreenshotCommand { get; }
        public ICommand ToggleRecordingCommand { get; }
        public ICommand OpenSaveFolderCommand { get; }
        public ICommand OpenRecordingFolderCommand { get; }
        public ICommand OpenScreenshotFolderCommand { get; }
        public ICommand OpenRecordingSettingsCommand { get; }

        /// <summary>
        /// いずれかの PiP ウィンドウで録画状態が変化した際に発火するイベント（ランチャー画面との同期用）
        /// </summary>
        public static event EventHandler RecordingStateChanged;

        /// <summary>
        /// 録画中の赤い枠線表示設定が変化した際に発火するイベント（複数 PiP 同期用）
        /// </summary>
        public static event EventHandler RecordingBorderSettingChanged;

        /// <summary>
        /// 録画中に赤い枠線を表示する設定が有効か
        /// </summary>
        public bool ShowRecordingBorder => AppSettings.Instance.ShowRecordingBorder;

        /// <summary>
        /// 実際に赤枠を表示すべき状態か（録画中 かつ 赤枠表示 ON）
        /// </summary>
        private bool ShouldShowRecordingBorder => _isRecording && AppSettings.Instance.ShowRecordingBorder;

        /// <summary>
        /// 現在録画中かどうか
        /// </summary>
        public bool IsRecording
        {
            get => _isRecording;
            private set
            {
                if (_isRecording == value)
                    return;
                _isRecording = value;
                RaisePropertyChanged();
                RaisePropertyChanged(nameof(RecordingIndicatorVisibility));
                RaisePropertyChanged(nameof(RecordMenuHeader));

                // 録画中赤枠を DWM サムネイルの周囲 2px に確実に露出させるため再同期する
                if (_isDesktopSource)
                    SyncVdThumbnails();
                else
                    UpdateDwmThumbnail();

                try { RecordingStateChanged?.Invoke(this, EventArgs.Empty); }
                catch (Exception) { }
            }
        }

        /// <summary>
        /// 録画中インジケータ（赤い極細枠線）の表示状態
        /// </summary>
        public Visibility RecordingIndicatorVisibility => ShouldShowRecordingBorder ? Visibility.Visible : Visibility.Collapsed;

        /// <summary>
        /// 右クリックメニューの録画項目ヘッダ（「録画を開始 (Ctrl+R)」／「■ 録画を停止 (Ctrl+R)」）
        /// </summary>
        public string RecordMenuHeader => IsRecording ? Res("MenuStopRecording") : Res("MenuStartRecording");

        /// <summary>
        /// Gets or sets min height property of the window
        /// </summary>
        public int MinHeight
        {
            get => _minHeight;
            set
            {
                _minHeight = value;
                UpdateDwmThumbnail();
                RaisePropertyChanged();
            }
        }
        /// <summary>
        /// Gets or sets min width property of the window
        /// </summary>
        public int MinWidth
        {
            get => _minWidth;
            set
            {
                _minWidth = value;
                UpdateDwmThumbnail();
                RaisePropertyChanged();
            }
        }
        /// <summary>
        /// Gets or sets top property of the window
        /// </summary>
        public int Top
        {
            get => _top;
            set
            {
                if (_dragActive)
                    return; // resize / crop drag owns the geometry - see ApplyResizeDrag
                _top = value;
                UpdateDwmThumbnail();
                RaisePropertyChanged();
            }
        }
        /// <summary>
        /// Gets or sets left property of the window
        /// </summary>
        public int Left
        {
            get => _left;
            set
            {
                if (_dragActive)
                    return; // resize / crop drag owns the geometry - see ApplyResizeDrag
                _left = value;
                UpdateDwmThumbnail();
                RaisePropertyChanged();
            }
        }
        /// <summary>
        /// Gets or sets height property of the window
        /// </summary>
        public int Height
        {
            get => _height;
            set
            {
                if (_dragActive)
                    return; // resize / crop drag owns the geometry - see ApplyResizeDrag
                _height = value;
                UpdateDwmThumbnail();
                RaisePropertyChanged();
                // Task 24.3: the bottom-anchored capture image re-flows with
                // the window height (see VideoAreaHeight)
                RaisePropertyChanged(nameof(VideoAreaHeight));
            }
        }
        /// <summary>
        /// Gets or sets width property of the window
        /// </summary>
        public int Width
        {
            get => _width;
            set
            {
                if (_dragActive)
                    return; // resize / crop drag owns the geometry - see ApplyResizeDrag
                _width = value;
                UpdateDwmThumbnail();
                RaisePropertyChanged();
            }
        }
        /// <summary>
        /// Gets the aspect ratio (width / height) of the displayed region
        /// (initial selected region minus the current crop offsets), so a resize
        /// made after cropping keeps the cropped aspect ratio
        /// </summary>
        public float Ratio => CroppedRegion.Height > 0 ? CroppedRegion.Width / (float)CroppedRegion.Height : 0;

        /// <summary>
        /// Gets the displayed region of the source window: the initially selected
        /// region shrunk by the current crop offsets (physical pixels). Used as the
        /// DWM thumbnail source rectangle, i.e. the clipped / cropped video area
        /// </summary>
        public NativeStructs.Rect CroppedRegion => new NativeStructs.Rect(
            _origRegion.Left + _cropLeft,
            _origRegion.Top + _cropTop,
            _origRegion.Right - _cropRight,
            _origRegion.Bottom - _cropBottom);

        /// <summary>
        /// Gets if the video region is currently cropped
        /// </summary>
        public bool IsCropActive => _cropLeft > 0 || _cropTop > 0 || _cropRight > 0 || _cropBottom > 0;
        /// <summary>
        /// Gets or sets visibility of the topbar
        /// </summary>
        public Visibility TopBarVisibility
        {
            get => _topBarVisibility;
            set
            {
                _topBarVisibility = value;
                UpdateDwmThumbnail();
                RaisePropertyChanged();
                // Task 24.3: the bottom-anchored capture image keeps its
                // height in sync with the bar strip (see VideoAreaHeight)
                RaisePropertyChanged(nameof(VideoAreaHeight));
            }
        }
        /// <summary>
        /// Gets if topbar is visible
        /// </summary>
        public bool TopBarIsVisible => TopBarVisibility == Visibility.Visible;

        /// <summary>
        /// Gets or sets whether the top menu bar stays visible when the mouse
        /// leaves the window (pin toggle). false = hover-only visibility (default)
        /// </summary>
        public bool IsMenuPinned
        {
            get => _isMenuPinned;
            set
            {
                _isMenuPinned = value;
                RaisePropertyChanged();
                RaisePropertyChanged(nameof(PinOpacity));
                RaisePropertyChanged(nameof(PinForeground));
                RaisePropertyChanged(nameof(PinTooltip));
            }
        }
        /// <summary>
        /// Gets or sets whether the top menu bar is permanently hidden: in
        /// this mode the bar never expands, not even on mouse hover (the
        /// window shows video only). Mutually exclusive with
        /// <see cref="IsMenuPinned"/>
        /// </summary>
        public bool IsMenuHidden
        {
            get => _isMenuHidden;
            set
            {
                _isMenuHidden = value;
                RaisePropertyChanged();
            }
        }
        /// <summary>
        /// Gets or sets whether the window is always on top (Topmost toggle).
        /// true by default; setting it to false releases Topmost so other
        /// windows can come to the front
        /// </summary>
        public bool IsTopmostEnabled
        {
            get => _isTopmostEnabled;
            set
            {
                _isTopmostEnabled = value;
                RaisePropertyChanged();
                RaisePropertyChanged(nameof(TopmostOpacity));
                RaisePropertyChanged(nameof(TopmostForeground));
                RaisePropertyChanged(nameof(TopmostTooltip));
            }
        }

        /// <summary>
        /// Gets the pin button opacity: 1.0 when pinned (ON), 0.5 when not (OFF)
        /// </summary>
        public double PinOpacity => _isMenuPinned ? 1.0 : 0.5;
        /// <summary>
        /// Gets the pin button icon color: white when ON, dimmed gray when OFF
        /// </summary>
        public Brush PinForeground => _isMenuPinned ? _activeIconBrush : _inactiveIconBrush;
        /// <summary>
        /// Gets the pin button tooltip, showing the current state
        /// </summary>
        public string PinTooltip => _isMenuPinned ? Res("MenuPinnedTooltipOn") : Res("MenuPinnedTooltipOff");
        /// <summary>
        /// Gets the Topmost button opacity: full when ON, the same calm
        /// brightness as the other caption icons (minimize / maximize) when
        /// OFF. The thumbtack glyph itself never changes between the states
        /// (the filled variant used to morph into a shopping-bag look) -
        /// only the color does
        /// </summary>
        public double TopmostOpacity => _isTopmostEnabled ? 1.0 : 0.75;
        /// <summary>
        /// Gets the Topmost button icon color: the same outline thumbtack
        /// in vivid accent blue when ON, white (rendered as a calm light
        /// gray at 0.75 opacity, like the other caption icons) when OFF
        /// </summary>
        public Brush TopmostForeground => _isTopmostEnabled ? _accentIconBrush : _activeIconBrush;
        /// <summary>
        /// Gets the Topmost button tooltip, showing the current state
        /// </summary>
        public string TopmostTooltip => _isTopmostEnabled ? Res("TopmostOnTooltip") : Res("TopmostOffTooltip");

        /// <summary>
        /// Gets whether the window is currently maximized to its monitor's
        /// work area (toggled by the maximize / restore button)
        /// </summary>
        public bool IsMaximized => _isMaximized;

        /// <summary>
        /// Gets the maximize button glyph (Segoe MDL2 Assets): the restore
        /// icon (overlapping squares) while maximized, the maximize icon
        /// (single square) otherwise - the standard caption order
        /// </summary>
        public string MaximizeGlyph => _isMaximized ? "" : "";

        /// <summary>
        /// Gets the maximize button tooltip: the action it performs next
        /// (maximize / restore to the original size)
        /// </summary>
        public string MaximizeTooltip => _isMaximized ? Res("RestoreTooltip") : Res("MaximizeTooltip");

        /// <summary>
        /// Gets whether this PiP shows a live desktop region (BitBlt capture)
        /// instead of a DWM thumbnail of a target window
        /// </summary>
        public bool IsDesktopSource => _isDesktopSource;

        /// <summary>
        /// Gets the visibility of the desktop base image (visible whenever
        /// the source is a desktop region: it shows the frozen snapshot
        /// base of the creation desktop - base-only since Task 24.10, the
        /// live layer on top of it is the DWM thumbnails DWM composites -
        /// see <see cref="DesktopFrame"/>)
        /// </summary>
        public Visibility DesktopCaptureVisibility => _isDesktopSource ? Visibility.Visible : Visibility.Collapsed;

        /// <summary>
        /// Gets the current BASE video layer. Desktop-region mode (Task
        /// 24.7): ALWAYS the desktop-independent frozen snapshot of the
        /// creation-desktop region (see <see cref="FallbackComposer"/> -
        /// base-only since Task 24.10: the former ~30 fps PrintWindow
        /// overlay loop is gone, the DWM thumbnails are the live layer).
        /// The live video on top of the base is the per-recorded-window DWM
        /// thumbnails DWM composites into the window (SyncVdThumbnails), not
        /// a WPF image. The DXGI duplication path was REMOVED from the
        /// display: it films the LIVE monitor, which Windows switches to
        /// another virtual desktop BEFORE DWMWA_CLOAKED is applied, so no
        /// reactive cloak poll can ever keep a foreign desktop out of it
        /// (the 2026-12-07 logs show the switch moment mapping to
        /// separated=0). Neither the base nor the thumbnails ever read the
        /// live monitor, so not one frame of another desktop can appear.
        /// Window mode returns null (its video is the DWM thumbnail of the
        /// target window, not this image)
        /// </summary>
        public ImageSource DesktopFrame => _isDesktopSource ? _fallbackComposer?.Frame : null;

        /// <summary>
        /// Task 24.7: the former virtual-desktop fallback overlay is
        /// OBSOLETE. The PrintWindow composite it used to show is gone
        /// (Task 24.10: the composer is base-only) - the live video layer
        /// is the DWM thumbnails DWM composites into the window, not an
        /// image. The overlay image therefore stays permanently hidden
        /// </summary>
        public ImageSource FallbackOverlayFrame => null;

        /// <summary>
        /// Task 24.7: the fallback overlay is permanently collapsed (its
        /// content was merged into the primary <see cref="DesktopFrame"/>
        /// composite); the XAML overlay image is kept but never shown
        /// </summary>
        public Visibility FallbackOverlayVisibility => Visibility.Collapsed;

        /// <summary>
        /// Task 24.7: called by the window after its first render pass. The
        /// desktop video is the always-on composite (a WriteableBitmap the
        /// composer refreshes via AddDirtyRect) whose first frame is already
        /// composed synchronously at Start, so there is no DXGI pump to nudge
        /// any more. Re-raising DesktopFrame simply guarantees the base image
        /// is bound to the composite for the very first presentation (never
        /// black)
        /// </summary>
        public void ForceDesktopRefresh()
        {
            RaisePropertyChanged(nameof(DesktopFrame));
        }

        /// <summary>
        /// Gets the video area height: the window height minus the top-bar
        /// strip while the bar is visible (same units as the Height property).
        /// Task 24.3: the capture image is bottom-anchored with this explicit
        /// height instead of a top margin, so toggling the bar never re-flows
        /// the video - the bar strip extends / contracts around a video rect
        /// that stays pixel-identical (the old margin flip re-laid the image
        /// out one frame before SetWindowPos landed, which read as a jerk)
        /// </summary>
        public int VideoAreaHeight => Math.Max(0, _height - (TopBarIsVisible ? TopBarHeight : 0));

        /// <summary>
        /// 2026-12-07 (Build 60): the base Image's (desktop background / icon
        /// layer) stretch mode. During a resize / crop drag the window is
        /// resized natively on every step (SetWindowPos) while WPF re-layouts
        /// asynchronously, and the composer's frame re-blits on its 33 ms
        /// dirty tick: Fill maps the frame onto the LIVE box (stretch width +
        /// per-step VideoAreaHeight raise) so the image covers the whole video
        /// area with ZERO gray margin even while the frame lags the crop by
        /// one tick - Uniform's aspect-fit would letterbox that transient
        /// mismatch as visible gray pillars / bars (the reported "only the
        /// desktop background stays small and shifts to the edge while normal
        /// windows track fine"). Outside a drag - including the post-release
        /// state and maximize - it is Uniform again: the aspect-safe
        /// projection (Task 24.4) that stays pixel-aligned with the
        /// letterboxing DWM thumbnails. Single-window PiPs are unaffected:
        /// their base Image is Collapsed (DesktopCaptureVisibility), so the
        /// binding is a no-op there
        /// </summary>
        public System.Windows.Media.Stretch BaseImageStretch => _dragActive ? System.Windows.Media.Stretch.Fill : System.Windows.Media.Stretch.Uniform;

        /// <summary>
        /// 2026-12-07 (Build 62): the base layer's (desktop background /
        /// icon layer) VIEWBOX source rect - the pure source-rect crop
        /// bound to the base Rectangle's ImageBrush (ViewboxUnits =
        /// RelativeToBoundingBox). It REPLACES Build 61's MatrixTransform
        /// (BaseImageTransform): the old Fill-then-transform pair sampled
        /// the frozen canvas through the small slot box FIRST and magnified
        /// that degraded intermediate afterwards (a double resample whose
        /// width ratio wobbled hardest on left / right crops - the
        /// reported icon distortion). The brush now samples ONLY this rect
        /// of the composer frame directly onto the live box in ONE
        /// resample - the same source-rect -> dest-rect mapping as the DWM
        /// thumbnails' rcSource / rcDestination, so the icons keep their
        /// aspect in every crop direction. Outside a crop drag it is the
        /// full frame (0,0,1,1): the resting / normal-resize state, where
        /// the frame IS the selection and the ratios cannot change
        /// </summary>
        public System.Windows.Rect BaseViewbox => _baseViewbox;

        #endregion

        #region private

        private string _title;

        private float _dpiX = 1;
        private float _dpiY = 1;
        private int _heightOffset;
        private Visibility _topBarVisibility;
        private bool _renderSizeEventDisabled;
        // reentrancy guard for the atomic geometry updates: the RaisePropertyChanged
        // calls inside the atomic core bounce into the TwoWay bindings, and their
        // native window updates can bounce back into a geometry / bar path - a
        // nested entry must never re-run the atomic update (Task 24.1: suspected
        // startup loop / freeze when the desktop PiP window opened)
        private bool _isApplyingGeometry;
        private int _minHeight;
        private int _minWidth;
        private int _top;
        private int _left;
        private int _height;
        private int _width;
        private IntPtr _targetHandle, _thumbHandle;
        private SelectedWindow _selectedWindow;

        // crop state (physical pixels, offsets inside the initially selected region)
        private NativeStructs.Rect _origRegion;
        private int _cropLeft;
        private int _cropTop;
        private int _cropRight;
        private int _cropBottom;
        private NativeStructs.Rect _preCropRect;
        private bool _hasPreCropRect;
        private bool _preCropBarVisible;

        // top bar pin / hidden / always-on-top toggles + help window
        private bool _isMenuPinned;
        private bool _isMenuHidden;
        private bool _isTopmostEnabled = true;
        private Window _helpWindow;

        // maximize / restore state: the window rect captured right before
        // maximizing, restored by the next toggle click
        private bool _isMaximized;
        private NativeStructs.Rect _restoreRect;
        private static readonly Brush _activeIconBrush = FrozenBrush("#FFFFFFFF");
        private static readonly Brush _inactiveIconBrush = FrozenBrush("#FF8A8A8A");
        private static readonly Brush _accentIconBrush = FrozenBrush("#FF3B9EFF");

        // desktop source mode (Task 24.7: the video is the frozen snapshot
        // BASE plus the DWM-thumbnail live layer on top of it - Task 24.10:
        // the composer is base-only, the former PrintWindow overlay loop is
        // gone. The former DXGI DesktopCaptureSource field was REMOVED: that
        // path films the live monitor, which Windows switches to another
        // virtual desktop before DWMWA_CLOAKED is applied, so it can never
        // keep a foreign desktop out of the video)
        private bool _isDesktopSource;
        private bool _disposed;

        // desktop-source video + virtual-desktop watch (Task 24.7). The base
        // is the ALWAYS-ON desktop-independent FallbackComposer snapshot
        // (frozen creation-desktop region), started in InitDesktopPip; the
        // live layer is the recorded-window DWM thumbnails (SyncVdThumbnails,
        // driven by this poll + the geometry funnel). Neither ever reads the
        // live monitor, so no virtual-desktop state can overwrite the video.
        // The source windows are recorded the moment the selection is
        // confirmed (pure Win32, no COM). The cloaked-state poll below is
        // DIAGNOSTIC ONLY: it still watches the recorded windows and logs
        // their cloak state (and the _vdFallbackActive separation flag,
        // consumed by the DWM-thumbnail guard), but it no longer pauses any
        // capture or swaps any layer - there is nothing left to protect,
        // because the base + thumbnails are intrinsically safe on every
        // desktop
        private bool _vdTrackingActive;
        private bool _vdFallbackActive;
        private readonly List<WindowInfo> _vdWindows = new List<WindowInfo>();
        private FallbackComposer _fallbackComposer;
        private DispatcherTimer _vdPollTimer;
        private int _vdDiscoveryTickCounter;

        // Task 24.9: DWM thumbnails of the RECORDED windows - the live video
        // layer of the desktop PiP. PrintWindow cannot capture GPU-composited
        // windows (the recorded Chrome returns a black DIB - proven by the
        // 2026-12-07 12:14 logs), so liveness comes from per-window DWM
        // thumbnails instead: DWM composites the source window's live surface
        // into the PiP window, works for GPU content, never reads the live
        // monitor and is desktop-independent (a cloaked source is HIDDEN via
        // fVisible, so the frozen snapshot base shows through - a foreign
        // desktop can never appear). Kept strictly separate from the
        // single-window _thumbHandle (that protected feature is untouched):
        // recorded window handle -> its DWM thumbnail handle
        private readonly Dictionary<IntPtr, IntPtr> _vdThumbHandles = new Dictionary<IntPtr, IntPtr>();
        // Task 24.9 (Z-order fix): the handle sequence of the LAST thumbnail
        // registration round, BACK-most first. DWM composites several
        // thumbnails on one destination in registration order (later = more
        // in front), so comparing this list against the current desktop
        // stacking (BuildVdThumbZOrder) decides whether the registrations
        // must be rebuilt - an unchanged order keeps every existing
        // registration and the sync stays pure property updates (no
        // re-registration churn on the live 60 fps path)
        private readonly List<IntPtr> _vdThumbZOrder = new List<IntPtr>();
        // Task 24.10 (drag smoothness): the geometry signature of the LAST
        // UpdateDwmThumbnail-funnel-driven SyncVdThumbnails. The recorded-
        // window thumbnail mapping only reads the window SIZE, the crop
        // offsets and the DPI - never the window POSITION (the destination
        // rects are client-area relative, the source rects source-window
        // relative), so a pure drag move must not re-run the full sync on
        // every mouse step (the TwoWay Top / Left bindings fire the setters
        // per step - that per-move storm was the desktop-PiP drag stutter).
        // The DPI sentinels start at -1 (no real DPI is negative), so the
        // first funnel call always passes the gate even before the sizes
        // are initialized
        private int _vdThumbSyncW, _vdThumbSyncH;
        private int _vdThumbSyncCropLeft, _vdThumbSyncCropTop;
        private int _vdThumbSyncCropRight, _vdThumbSyncCropBottom;
        private float _vdThumbSyncDpiX = -1, _vdThumbSyncDpiY = -1;
        // last LOGGED cloak state (transition logging only, Task 24.4: the
        // -1 sentinels force the first log line of every session)
        private bool _vdLoggedOwnCloaked;
        private int _vdLoggedAlive = -1;
        private int _vdLoggedCloakedCount = -1;
        // debounce for the hover-collapse of the top bar: the bar only folds
        // away after the cursor has been outside for the full interval, so a
        // single boundary crossing can no longer flap it open / closed
        private DispatcherTimer _barCollapseTimer;

        // resize / crop drag state
        private bool _dragActive;
        private bool _dragIsCrop;
        private ResizeDirection _dragDirection;
        private NativeStructs.Rect _dragStartRect;
        // cursor Y at drag start: the TopRight corner resize sizes itself
        // from the absolute cursor movement relative to this point
        private int _dragStartCursorY;
        private int _dragStartCropLeft;
        private int _dragStartCropTop;
        private int _dragStartCropRight;
        private int _dragStartCropBottom;
        private int _dragStartVideoH;
        private int _dragStartCropH;
        // 2026-12-07 desktop crop fix: the drag-start source width
        // (_origRegion.Width - _dragStartCropLeft - _dragStartCropRight).
        // The desktop-mode width anchor cx = round(W0 * srcW / cropW0)
        // needs the WIDTH-axis crop basis next to the height one, because
        // the legacy chain derived cx from the VERTICAL magnification
        // (H0d / cropH0 * srcW) which only matches W0 * srcW / cropW0 when
        // the window aspect equals the selection aspect
        private int _dragStartCropW;
        private double _dragAccumX;
        private double _dragAccumY;
        // 2026-12-07 crop drag throttle state: a high-resolution monotonic
        // stopwatch (shared clock) + the ms timestamp of the last APPLIED
        // crop step. Steps arriving sooner than CropDragMinApplyIntervalMs
        // only accumulate into _dragAccumX/Y - no geometry is applied for
        // them (see UpdateResizeDrag / EndResizeDrag)
        private static readonly System.Diagnostics.Stopwatch DragStopwatch = System.Diagnostics.Stopwatch.StartNew();
        private long _lastCropApplyMs;
        // 2026-12-07 (Build 62) desktop crop-drag base-canvas freeze state:
        // the Viewbox source rect bound to the base Rectangle's ImageBrush
        // (the Build 61 MatrixTransform is gone - it double-resampled
        // through the small Fill slot and distorted the icons on left /
        // right crops) + the active flag (set by BeginDesktopCropBaseDrag,
        // cleared by EndDesktopCropBaseDrag). Full frame (0,0,1,1) outside
        // crop drags = the whole composer frame is the visible source
        private System.Windows.Rect _baseViewbox = new System.Windows.Rect(0, 0, 1, 1);
        private bool _baseDragActive;

        private enum Position { TopLeft, TopRight, BottomLeft, BottomRight }

        private CancellationTokenSource _mlSource;
        private CancellationToken _mlToken;

        // スクリーンショット・録画用の共通フレーム取得サービスおよび録画サービス
        private readonly FrameCaptureService _frameCaptureService = new FrameCaptureService();
        private readonly VideoRecorderService _videoRecorder = new VideoRecorderService();
        private bool _isRecording;
        private NativeStructs.Rect _recordingRegion;
        private string _lastSavedDirectory;

        #endregion

        /// <inheritdoc />
        /// <summary>
        /// Constructor
        /// </summary>
        public PiPModeViewModel()
        {
            Logger.Instance.Info("   ====== PiPModeWindow ======   ");

            LoadedCommand = new RelayCommand(LoadedCommandExecute);
            RecordingBorderSettingChanged += OnRecordingBorderSettingChanged;
            CloseCommand = new RelayCommand(CloseCommandExecute);
            ClosingCommand = new RelayCommand(ClosingCommandExecute);
            ChangeSelectedWindowCommand = new RelayCommand(ChangeSelectedWindowCommandExecute);
            MouseEnterCommand = new RelayCommand<MouseEventArgs>(MouseEnterCommandExecute);
            MouseLeaveCommand = new RelayCommand<MouseEventArgs>(MouseLeaveCommandExecute);
            DpiChangedCommand = new RelayCommand(DpiChangedCommandExecute);
            ResetCropCommand = new RelayCommand(ResetCrop);
            ToggleMenuPinCommand = new RelayCommand(ToggleMenuPin);
            ToggleMenuHiddenCommand = new RelayCommand(ToggleMenuHidden);
            SetMenuHoverModeCommand = new RelayCommand(SetMenuHoverMode);
            SetMenuPinModeCommand = new RelayCommand(SetMenuPinMode);
            SetMenuHiddenModeCommand = new RelayCommand(SetMenuHiddenMode);
            ToggleTopmostCommand = new RelayCommand(ToggleTopmost);
            MinimizeCommand = new RelayCommand(Minimize);
            ToggleMaximizeCommand = new RelayCommand(ToggleMaximize);
            ShowHelpCommand = new RelayCommand(ShowHelp);
            TakeScreenshotCommand = new RelayCommand(TakeScreenshot);
            ToggleRecordingCommand = new RelayCommand(ToggleRecording);
            OpenSaveFolderCommand = new RelayCommand(OpenSaveFolder);
            OpenRecordingFolderCommand = new RelayCommand(OpenRecordingFolder);
            OpenScreenshotFolderCommand = new RelayCommand(OpenScreenshotFolder);
            OpenRecordingSettingsCommand = new RelayCommand(OpenRecordingSettings);
            _videoRecorder.RecordingFailed += OnVideoRecordingFailed;

            // launcher startup settings (pip-tool.settings.json next to the exe)
            _isTopmostEnabled = AppSettings.Instance.TopmostOnStartup;

            MessengerInstance.Register<SelectedWindow>(this, InitSelectedWindow);

            // 2026-12-07 tiny-crop fix: the window minimum starts at the
            // tiny floor (both dimensions); InitSelectedWindow /
            // InitDesktopPip used to overwrite one dimension with a
            // ratio-scaled MinSize multiple
            MinHeight = MinWindowSize;
            MinWidth = MinWindowSize;
        }

        /// <summary>
        /// Set selected region' data. Set position and size of this window
        /// </summary>
        /// <param name="selectedWindow">Selected window to use in pip mode</param>
        private void InitSelectedWindow(SelectedWindow selectedWindow)
        {
            if (selectedWindow == null || selectedWindow.WindowInfo == null)
            {
                Logger.Instance.Error("Can't init PiP mode");
                return;
            }

            Logger.Instance.Info("Init PiP mode : " + selectedWindow.WindowInfo.Title);

            MessengerInstance.Unregister<SelectedWindow>(this);

            Title = selectedWindow.WindowInfo.Title + Res("TitleSuffixPipMode");

            _selectedWindow = selectedWindow;
            _renderSizeEventDisabled = true;
            TopBarVisibility = Visibility.Hidden;
            _heightOffset = 0;
            _origRegion = _selectedWindow.SelectedRegion;
            _cropLeft = _cropTop = _cropRight = _cropBottom = 0;
            _hasPreCropRect = false;

            DpiChangedCommandExecute();
            Height = (int)(_selectedWindow.SelectedRegion.Height / _dpiY);
            Width = (int)(_selectedWindow.SelectedRegion.Width / _dpiX);
            Top = 200;
            Left = 200;

            Train();

            // set Min size (2026-12-07 tiny-crop fix: BOTH dimensions go to
            // the tiny floor - the old ratio-scaled derivation could set
            // MinWidth / MinHeight far above the crop math's own floor
            // (e.g. MinWidth = 100 x (int)Ratio >= 200 for a 21:9 source),
            // so an extreme crop computed a smaller window than the WPF
            // minimum-tracking size, the native SetWindowPos got clamped
            // and the field/native mismatch made previously cropped
            // regions / margins bleed over the video)
            MinWidth = MinWindowSize;
            MinHeight = MinWindowSize;

            _renderSizeEventDisabled = false;

            SetSize(DefaultSizePercentage);
            SetPosition(Position.BottomLeft);

            InitDwmThumbnail();

            // launcher setting: keep the top menu bar pinned from the start
            if (AppSettings.Instance.PinMenuOnStartup && !IsMenuPinned)
                ToggleMenuPin();
        }

        /// <summary>
        /// Set this PiP to show a live desktop region instead of a window:
        /// the region (screen coordinates, same domain as GetWindowRect) is
        /// captured with GDI BitBlt and displayed through the capture image.
        /// Resize / crop / reset / top bar behave exactly as in window mode
        /// because they all work on <see cref="CroppedRegion"/> and the window
        /// rect only
        /// </summary>
        /// <param name="desktopRect">Desktop region to capture (screen coordinates)</param>
        public void InitDesktopPip(NativeStructs.Rect desktopRect)
        {
            if (desktopRect.Width <= 0 || desktopRect.Height <= 0)
            {
                Logger.Instance.Error("Can't init desktop PiP mode");
                return;
            }

            Logger.Instance.Info("Init desktop PiP mode : " + desktopRect);

            // a desktop PiP must never be hijacked by a later window selection
            MessengerInstance.Unregister<SelectedWindow>(this);

            _isDesktopSource = true;
            _renderSizeEventDisabled = true;
            TopBarVisibility = Visibility.Hidden;
            _heightOffset = 0;
            _origRegion = desktopRect;
            _cropLeft = _cropTop = _cropRight = _cropBottom = 0;
            _hasPreCropRect = false;

            DpiChangedCommandExecute();
            Height = (int)(desktopRect.Height / _dpiY);
            Width = (int)(desktopRect.Width / _dpiX);
            Top = 200;
            Left = 200;

            // set Min size (mirror of InitSelectedWindow; a desktop region
            // has no WindowInfo). 2026-12-07 tiny-crop fix: BOTH dimensions
            // go to the tiny floor - the old desktop derivation could even
            // compute MinHeight = MinSize x (int)(1/Ratio) = 0 (integer
            // truncation for Ratio > 1), and MinWidth = 100 clamped the
            // magnification < 1 crop window (desktop PiPs start at 25% of
            // the screen) below the computed size -> native clamp +
            // field/native mismatch -> the reported tiny-crop bleed
            MinWidth = MinWindowSize;
            MinHeight = MinWindowSize;

            _renderSizeEventDisabled = false;

            SetSize(DefaultSizePercentage);
            SetPosition(Position.BottomLeft);

            Title = Res("DesktopPipTitle") + Res("TitleSuffixPipMode");

            // Task 24.7: the DXGI desktop-duplication path is NO LONGER
            // created for the desktop PiP. It films the LIVE monitor, which
            // Windows switches to another virtual desktop BEFORE DWMWA_CLOAKED
            // is applied, so a reactive cloak poll can never keep a foreign
            // desktop out of it. The video is now served by the desktop-
            // independent base + the DWM-thumbnail live layer (Task 24.10:
            // base-only composer), started further down once the window
            // stack is recorded

            RaisePropertyChanged(nameof(IsDesktopSource));
            RaisePropertyChanged(nameof(DesktopCaptureVisibility));
            RaisePropertyChanged(nameof(DesktopFrame));

            ApplyCaptureExclusion();

            // Task 24.2: record the creation-desktop window stack the moment
            // the selection is confirmed (before the PiP window is shown).
            // Recording is pure Win32 (EnumWindows + DWMWA_CLOAKED filter,
            // well under a millisecond) with no COM involved, so it never
            // freezes the startup; the cloaked poll (started from Loaded)
            // then only watches these recorded windows. _targetHandle is
            // still zero here (the window is not shown yet), which is
            // harmless: Task 24.5 excludes EVERY window of this process by
            // process id (WPF windows, native cropper-flow helpers and
            // transient windows alike) plus every other PiP-Tool instance
            _vdWindows.Clear();
            _vdWindows.AddRange(VirtualDesktopService.RecordWindows(_targetHandle, CroppedRegion));
            Logger.Instance.Info("Desktop source windows recorded: " + _vdWindows.Count
                + " window(s) in the selected region");
            // Task 24.5 diagnostics: the exact identity of every recorded
            // window. The 2026-12-07 logs could only prove that the single
            // recorded window was DEAD by the first poll (the phantom of the
            // old WPF-only skip set); the identity log plus the service's
            // skip log make the next run self-explanatory. Capped for
            // readability
            int logged = Math.Min(_vdWindows.Count, 8);
            for (int i = 0; i < logged; i++)
            {
                var rec = _vdWindows[i];
                Logger.Instance.Info("VD record[" + i + "]: hwnd=0x" + rec.Handle.ToInt64().ToString("X")
                    + " proc=" + (rec.Program ?? "?") + " title='" + (rec.Title ?? "") + "'"
                    + " rect=" + rec.Rect);
            }
            if (_vdWindows.Count == 0)
                Logger.Instance.Warn("Desktop source recording empty: no eligible window intersects the selection");

            // Task 24.7: start the desktop-independent base renderer.
            // Start() captures an immediate best-effort base snapshot HERE
            // and composes the first frame synchronously. Task 24.8: this
            // method runs while the selection cropper is STILL OPEN (the
            // cropper closes only after the PiP window is shown) - an
            // untested screen-read context, and the one-shot capture had no
            // retry: a failed or black immediate snapshot made the whole PiP
            // permanently black (the 2026-12-07 11:59 runs). The composer
            // therefore schedules a DEFERRED clean capture (~450 ms in, by
            // which time the cropper has closed and the PiP window is shown
            // and capture-excluded), gated on the creation desktop being
            // confirmed active via OriginDesktopCaptureGate. Task 24.10:
            // the composer is now BASE-ONLY and dirty-driven - the former
            // ~30 fps PrintWindow overlay loop is GONE (the DWM thumbnails
            // are the live video layer, so the overlay was redundant
            // UI-thread load, and its per-tick full-frame publish dirtied
            // the bound Image every 33 ms). The base never reads the live
            // monitor, so a desktop switch, Task View or a move to another
            // desktop can never overwrite the video with the destination
            // desktop
            if (_fallbackComposer == null)
            {
                _fallbackComposer = new FallbackComposer();
                // Task 24.7: a crop / reset replaces the composite bitmap
                // OBJECT - re-raise the DesktopFrame binding so the base Image
                // picks up the new object (in-place refreshes need no raise)
                _fallbackComposer.FrameRecreated += (s, e) => RaisePropertyChanged(nameof(DesktopFrame));
            }
            _fallbackComposer.Start(() => CroppedRegion, _origRegion, OriginDesktopCaptureGate);
            RaisePropertyChanged(nameof(DesktopFrame));

            // launcher setting: keep the top menu bar pinned from the start
            if (AppSettings.Instance.PinMenuOnStartup && !IsMenuPinned)
                ToggleMenuPin();
        }

        /// <summary>
        /// Task 24.8: gate for the composer's deferred CLEAN base capture.
        /// The clean capture is the one remaining live screen read of the
        /// desktop-PiP life, so it may only run while the creation desktop
        /// is CONFIRMED active - reading the screen at any other moment
        /// could freeze a foreign desktop into the base, which is exactly
        /// the contamination Task 24.7 eliminated. Conditions (all cheap,
        /// pure in-process DWM attribute queries):
        ///   - the PiP window must be shown already (handle exists => the
        ///     Loaded event ran => WDA_EXCLUDEFROMCAPTURE is applied, so the
        ///     capture excludes the PiP window itself),
        ///   - our own window must not be cloaked (cloaked = the user is
        ///     looking at another desktop / Task View),
        ///   - among the recorded sources: if any is still alive, at least
        ///     one must be uncloaked (all cloaked = the creation desktop is
        ///     away). When every recorded source was closed meanwhile,
        ///     nothing contradicts "still on the creation desktop" and the
        ///     gate passes on the own-window check alone
        /// The gate is re-evaluated on every loop tick until the clean
        /// capture succeeds or the composer's deadline bounds the wait
        /// </summary>
        private bool OriginDesktopCaptureGate()
        {
            if (_targetHandle == IntPtr.Zero)
                return false; // not shown yet: cropper may still be open
            if (VirtualDesktopService.IsCloaked(_targetHandle))
                return false; // we are away from the creation desktop
            bool anyAlive = false;
            foreach (var w in _vdWindows)
            {
                if (w == null || !VirtualDesktopService.IsWindowAlive(w.Handle))
                    continue;
                anyAlive = true;
                if (!VirtualDesktopService.IsCloaked(w.Handle))
                    return true; // a creation-desktop source is visible: origin active
            }
            return !anyAlive; // no live source left: nothing contradicts "origin active"
        }

        /// <summary>
        /// Excludes this window from screen capture APIs (WDA_EXCLUDEFROMCAPTURE)
        /// when it shows a desktop capture, so the PiP window never feeds itself.
        /// No-op outside desktop source mode; silently fails before Windows 10 2004
        /// </summary>
        private void ApplyCaptureExclusion()
        {
            if (_isDesktopSource && _targetHandle != IntPtr.Zero)
                NativeMethods.SetWindowDisplayAffinity(_targetHandle, NativeMethods.WDA_EXCLUDEFROMCAPTURE);
        }

        #region virtual desktop fallback

        /// <summary>
        /// Starts the virtual-desktop watch for a desktop-source PiP (called
        /// from the window's Loaded event, right after the window is shown and
        /// the capture pump is running). Task 24.2: the creation-desktop
        /// window stack was already recorded synchronously in InitDesktopPip
        /// (pure Win32, no COM), so this only creates a lightweight
        /// DispatcherTimer that polls the DWMWA_CLOAKED state of the recorded
        /// windows - an in-process attribute query that can neither block nor
        /// fault the UI thread
        /// </summary>
        private void StartVirtualDesktopPolling()
        {
            if (_disposed || !_isDesktopSource || _vdTrackingActive)
                return;

            // Task 24.5: the poll runs even with ZERO recorded windows (the old
            // "no record => no tracking" skip once silenced the whole watcher).
            // Since Task 24.7 the poll is diagnostic-only - the always-on
            // composite is safe on every desktop regardless of the record - so
            // an empty record simply means the composite shows just the frozen
            // snapshot base (no recorded window to overlay)
            _vdTrackingActive = true;

            // 50ms (20Hz) で範囲内ウィンドウの移動・リサイズを滑らかに追従する（デスクトップ PiP 専用）
            _vdPollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
            _vdPollTimer.Tick += VirtualDesktopPollTick;
            _vdPollTimer.Start();

            Logger.Instance.Info("Virtual desktop cloaked polling started: "
                + _vdWindows.Count + " recorded window(s) watched");
        }

        /// <summary>
        /// Poll tick (UI thread, ~4 Hz): DIAGNOSTIC ONLY since Task 24.7. The
        /// desktop PiP video is the frozen snapshot BASE plus the DWM-
        /// thumbnail live layer, so NO cloak state can overwrite it and there
        /// is nothing left to pause or swap - the tick therefore only watches
        /// the recorded windows, keeps the separation flag (_vdFallbackActive,
        /// consumed by the DWM-thumbnail guard) and logs the state transitions
        /// so the log still proves the watcher is alive:
        ///   - separated = the PiP window and the recorded sources sit on
        ///     different virtual desktops (ownHwnd cloaked while no source is,
        ///     or ownHwnd current while ALL alive sources are cloaked) => set
        ///     the diagnostic flag,
        ///   - consistent = both sides on one desktop => clear the flag,
        ///   - zero LIVE sources => the flag follows the own-window cloak
        ///     state (the old frozen-frame hold rules no longer gate any
        ///     capture - the composite is safe on every desktop).
        /// Dead recorded windows are excluded from the counts; the
        /// ownCloaked / sourceCloaked / dead state transitions are logged on
        /// change. This poll is the thumbnail sync's steady heartbeat: it
        /// re-reads every window geometry and the desktop Z-order on each
        /// tick (the geometry funnel in UpdateDwmThumbnail only fires when
        /// the geometry the sync reads actually changed - Task 24.10), while
        /// the base composer is dirty-driven and needs no per-tick work.
        /// Every poll check is an in-process attribute query: no COM, no
        /// blocking, no faults
        /// </summary>
        /// <param name="sender">Timer</param>
        /// <param name="e">Tick event args</param>
        private void VirtualDesktopPollTick(object sender, EventArgs e)
        {
            if (_disposed || !_vdTrackingActive || _targetHandle == IntPtr.Zero)
                return;

            // containment: nothing in the poll path may ever take the process
            // down - an unexpected error restores the plain DXGI rendering and
            // disables the poll for good
            try
            {
                // the PiP window's OWN cloak state (ownHwnd = _targetHandle)
                bool ownCloaked = VirtualDesktopService.IsCloaked(_targetHandle);

                int alive = 0;
                int cloaked = 0;
                for (int i = 0; i < _vdWindows.Count; i++)
                {
                    var handle = _vdWindows[i].Handle;
                    if (!VirtualDesktopService.IsWindowAlive(handle))
                        continue; // closed since recording: excluded from the check
                    alive++;
                    if (VirtualDesktopService.IsCloaked(handle))
                        cloaked++;
                }

                LogCloakedTransition(ownCloaked, alive, cloaked, _vdWindows.Count);

                // Task 24.9: drive the recorded-window thumbnails from this
                // poll - cloak / alive / geometry changes are picked up here
                // (~4 Hz) in addition to the UpdateDwmThumbnail funnels.
                // Runs BEFORE the alive==0 early return so dead windows are
                // unregistered too. Cheap in-process DWM calls only
                //
                // 2026-12-07 crop drag poll gate: while an Alt crop drag
                // runs, the poll must NOT re-sync the recorded-window
                // thumbnails. The drag tail's own per-step sync (through
                // UpdateDwmThumbnail's signature gate) is the fresh-state
                // source during the drag - an interleaved poll rebuild can
                // re-aim rcSource / rcDestination from a state that does not
                // match the window geometry the drag just landed (the
                // reported Explorer-edge remnant after a fast crop). The
                // rest of the poll (alive / cloak tracking, logging,
                // fallback decisions) keeps running untouched, and
                // EndResizeDrag force-syncs ONCE on release, so the final
                // crop state is applied the moment the mouse comes up
                if (!(_dragActive && _dragIsCrop))
                    SyncVdThumbnails();

                if (alive == 0)
                {
                    // Task 24.5: zero LIVE source windows. Resuming the DXGI
                    // path here would film the ACTIVE desktop - exactly the
                    // overwrite the fallback exists to prevent - so the
                    // frozen creation-desktop frame is held instead whenever
                    // a separation signal exists:
                    //   - own window cloaked (the PiP sits on another
                    //     desktop, or the user switched away from it) =>
                    //     enter the frozen hold: DXGI pauses (the paused
                    //     D3DImage keeps the last creation-desktop frame as
                    //     the base layer) and the composite has nothing to
                    //     draw on top
                    //   - the fallback is already active => stay frozen:
                    //     with zero live sources the cloak states cannot
                    //     prove the user is back on the creation desktop,
                    //     and resuming could only risk the overwrite
                    //   - otherwise (own window current, fallback not yet
                    //     entered) the user sits on the creation desktop
                    //     with the PiP there: plain DXGI continues, there
                    //     is nothing to protect
                    if (ownCloaked && !_vdFallbackActive)
                        EnterVirtualDesktopFallback("frozen hold: 0 live source windows, own window cloaked");
                    return;
                }

                bool allCloaked = cloaked == alive;
                bool anyCloaked = cloaked > 0;

                // separation: the PiP window and the recorded source windows
                // sit on different virtual desktops (Task 24.4)
                bool separated = (ownCloaked && !anyCloaked) || (!ownCloaked && allCloaked);

                if (separated)
                {
                    if (!_vdFallbackActive)
                        EnterVirtualDesktopFallback("PiP window and source windows on different virtual desktops");
                    // while away the DWM-thumbnail layer keeps compositing
                    // the frozen source surfaces (this poll re-reads every
                    // window geometry and the Z-order on each tick) - there
                    // is nothing to re-aim here
                }
                else if (_vdFallbackActive)
                {
                    // both sides back on one desktop (both uncloaked, or both
                    // cloaked together): the DXGI path is trustworthy again
                    ExitVirtualDesktopFallback();
                }
            }
            catch (Exception)
            {
                try
                {
                    // leave a possibly half-entered fallback cleanly first:
                    // the capture must never stay paused without thumbnails
                    if (_vdFallbackActive)
                        ExitVirtualDesktopFallback();
                }
                catch (Exception)
                {
                    // best effort only
                }

                _vdTrackingActive = false;
                if (_vdPollTimer != null)
                {
                    _vdPollTimer.Stop();
                    _vdPollTimer.Tick -= VirtualDesktopPollTick;
                    _vdPollTimer = null;
                }
                Logger.Instance.Warn("Virtual desktop tracking disabled after an unexpected poll error (DXGI-only mode continues)");
            }
        }

        /// <summary>
        /// Logs the ownCloaked / sourceCloaked state TRANSITIONS only (the
        /// poll runs at ~4 Hz - logging every tick would flood the file):
        /// one line per change, with the raw counts and the current mode
        /// (Task 24.4 diagnostic requirement)
        /// </summary>
        /// <param name="ownCloaked">PiP window (ownHwnd) cloak state</param>
        /// <param name="alive">Recorded source windows still alive</param>
        /// <param name="cloaked">Alive source windows that are cloaked</param>
        /// <param name="recorded">Total recorded source windows (alive + dead)</param>
        private void LogCloakedTransition(bool ownCloaked, int alive, int cloaked, int recorded)
        {
            if (ownCloaked == _vdLoggedOwnCloaked && alive == _vdLoggedAlive && cloaked == _vdLoggedCloakedCount)
                return; // unchanged since the last logged transition
            _vdLoggedOwnCloaked = ownCloaked;
            _vdLoggedAlive = alive;
            _vdLoggedCloakedCount = cloaked;

            bool anyCloaked = cloaked > 0;
            bool allCloaked = alive > 0 && cloaked == alive;
            bool separated = alive > 0 && ((ownCloaked && !anyCloaked) || (!ownCloaked && allCloaked));
            Logger.Instance.Info("VD cloaked state: ownCloaked=" + (ownCloaked ? 1 : 0)
                + ", sourceCloaked=" + cloaked + "/" + alive
                + ", dead=" + (recorded - alive)
                + ", separated=" + (separated ? 1 : 0)
                + ", fallback=" + (_vdFallbackActive ? 1 : 0));
        }

        /// <summary>
        /// Task 24.7: the virtual-desktop separation flag is now DIAGNOSTIC
        /// ONLY. The desktop PiP video is the always-on desktop-independent
        /// base + DWM-thumbnail layer (frozen snapshot base started in
        /// InitDesktopPip, Task 24.10 base-only composer), so a detected
        /// separation no longer pauses any capture nor swaps any overlay - no
        /// frame of a foreign desktop can reach the video regardless of the
        /// cloak state. This method only records the flag (consumed by the
        /// cloaked-state log and the DWM-thumbnail guard) and logs the
        /// detection, so the log still proves the watcher is alive
        /// </summary>
        /// <param name="reason">Why the separation was detected (log only)</param>
        private void EnterVirtualDesktopFallback(string reason)
        {
            _vdFallbackActive = true;
            Logger.Instance.Info("VD separation detected (DIAGNOSTIC only - the video is the always-on "
                + "desktop-independent composite, so nothing is paused): "
                + _vdWindows.Count + " recorded window(s); " + reason);
        }

        /// <summary>
        /// Task 24.7: clears the diagnostic separation flag (see
        /// <see cref="EnterVirtualDesktopFallback"/>). The always-on composite
        /// is deliberately untouched - there is no capture to resume and no
        /// overlay to hide any more
        /// </summary>
        private void ExitVirtualDesktopFallback()
        {
            _vdFallbackActive = false;
            Logger.Instance.Info("VD separation cleared (DIAGNOSTIC only - video unchanged, always-on composite)");
        }

        #endregion

        /// <summary>
        /// Register dwm thumbnail properties
        /// </summary>
        private void InitDwmThumbnail()
        {
            if (_selectedWindow == null || _selectedWindow.WindowInfo.Handle == IntPtr.Zero || _targetHandle == IntPtr.Zero)
                return;

            if (_thumbHandle != IntPtr.Zero)
                NativeMethods.DwmUnregisterThumbnail(_thumbHandle);

            if (NativeMethods.DwmRegisterThumbnail(_targetHandle, _selectedWindow.WindowInfo.Handle, out _thumbHandle) == 0)
                UpdateDwmThumbnail();
        }

        /// <summary>
        /// Update dwm thumbnail properties
        /// </summary>
        private void UpdateDwmThumbnail()
        {
            // Task 24.9: desktop-source PiP - EVERY size / position / crop /
            // top-bar change funnels through this method, so in desktop mode
            // it delegates to the recorded-window thumbnail sync there. The
            // single-window thumbnail logic below is untouched (window PiPs
            // never reach this branch: _isDesktopSource is false there)
            //
            // Task 24.10 (drag smoothness): SIGNATURE GATE. SyncVdThumbnails
            // only reads the window SIZE, the crop offsets and the DPI -
            // never the window POSITION. During a drag move the TwoWay Top /
            // Left bindings fire the setters per mouse step, and every one
            // of them used to run the FULL sync (Z-order chain walk + N-
            // window DWM property updates + list allocations) - at mouse-
            // move rate that storm monopolised the UI thread and was the
            // desktop-PiP drag stutter (a single-window PiP pays only one
            // cheap DwmUpdateThumbnailProperties per step, which is why it
            // stayed smooth). The gate compares everything the sync reads
            // against the last synced signature: a pure translation matches
            // and returns without a single DWM call, while any size / crop /
            // DPI change (resize drag - which also deduplicates the setters'
            // own funnel calls -, crop drag, reset, maximize / restore, DPI
            // change) syncs exactly as before. The 4 Hz VD poll calls
            // SyncVdThumbnails directly, so Z-order / cloak / geometry
            // tracking keeps running during a drag, untouched
            if (_isDesktopSource)
            {
                if (_vdThumbSyncW == _width && _vdThumbSyncH == _height
                    && _vdThumbSyncCropLeft == _cropLeft && _vdThumbSyncCropTop == _cropTop
                    && _vdThumbSyncCropRight == _cropRight && _vdThumbSyncCropBottom == _cropBottom
                    && _vdThumbSyncDpiX == _dpiX && _vdThumbSyncDpiY == _dpiY)
                    return; // pure position change (or nothing changed): nothing the sync reads moved

                _vdThumbSyncW = _width;
                _vdThumbSyncH = _height;
                _vdThumbSyncCropLeft = _cropLeft;
                _vdThumbSyncCropTop = _cropTop;
                _vdThumbSyncCropRight = _cropRight;
                _vdThumbSyncCropBottom = _cropBottom;
                _vdThumbSyncDpiX = _dpiX;
                _vdThumbSyncDpiY = _dpiY;
                SyncVdThumbnails();
                return;
            }

            if (_vdFallbackActive)
            {
                // virtual-desktop fallback (Task 24.3): the PrintWindow
                // composite re-reads every window geometry on its own ~30 fps
                // tick - there is no thumbnail to re-aim while away
                return;
            }

            if (_thumbHandle == IntPtr.Zero)
                return;

            // Task 24.6 / 24.9 fix (symptom 3): rcDestination must be the
            // VIDEO AREA exactly - from below the top-bar strip down to the
            // window bottom. Rect is (Left, Top, Right, Bottom): Top =
            // _heightOffset (the bar strip), Bottom = the FULL window height
            // (_height * _dpiY), so the height is exactly the video area
            // (_height * _dpiY - _heightOffset). The previous Bottom
            // (_height * _dpiY - _heightOffset) subtracted the offset TWICE -
            // once as the Top and again off the Bottom - so while the bar was
            // visible the video stopped _heightOffset px short of the window
            // bottom, exposing a bar-tall strip of bare window background
            // along the bottom edge (the "extra bottom bar" reported on
            // 2026-12-07). With the bar hidden (_heightOffset == 0) the value
            // is unchanged. Desktop mode never reaches here (it delegates to
            // SyncVdThumbnails above), so this is single-window only
            // 録画中のみ周囲 2px を空け、DWM サムネイルの奥に隠れず赤い録画枠が確実に表示されるようにする
            int destW = (int)(_width * _dpiX);
            int destH = (int)(_height * _dpiY);
            int inset = ShouldShowRecordingBorder ? 2 : 0;
            int left = inset;
            int top = _heightOffset + inset;
            int right = Math.Max(left + 1, destW - inset);
            int bottom = Math.Max(top + 1, destH - inset);
            var dest = new NativeStructs.Rect(left, top, right, bottom);

            var props = new NativeStructs.DwmThumbnailProperties
            {
                fVisible = true,
                dwFlags = (int)(DWM_TNP.DWM_TNP_VISIBLE | DWM_TNP.DWM_TNP_RECTDESTINATION | DWM_TNP.DWM_TNP_OPACITY | DWM_TNP.DWM_TNP_RECTSOURCE),
                opacity = 255,
                rcDestination = dest,
                rcSource = CroppedRegion
            };

            NativeMethods.DwmUpdateThumbnailProperties(_thumbHandle, ref props);
        }

        /// <summary>
        /// Task 24.9: syncs the DWM thumbnails of the RECORDED windows - the
        /// live video layer of the desktop PiP. PrintWindow cannot capture
        /// GPU-composited windows (the recorded Chrome hands back a black DIB
        /// - proven by the 2026-12-07 12:14 logs), so the liveness the
        /// composer never had for such windows comes from DWM thumbnails:
        /// DWM composites each source window's LIVE surface into the PiP
        /// window. No screen read, no UI-thread pixel work (DWM does the
        /// compositing), and desktop-independent by construction: a
        /// thumbnail mirrors the SOURCE WINDOW's surface only, so not one
        /// frame of a foreign desktop can ever appear - the Task 24.7
        /// zero-foreign-frames guarantee holds even though cloaked sources
        /// stay visible (Task 24.9 symptom-2 fix: hiding them froze the
        /// video onto the snapshot base after a desktop move).
        ///
        /// Task 24.9 (Z-order fix): DWM composites several thumbnails on one
        /// destination in REGISTRATION order (later registration = more in
        /// front), so every sync derives the desired stacking from the
        /// CURRENT desktop Z-order (<see cref="BuildVdThumbZOrder"/>) and
        /// rebuilds the registrations back-to-front only when that order
        /// changed - the composite always overlaps like the real desktop,
        /// while a steady order keeps every registration (pure property
        /// updates, no re-registration churn).
        ///
        /// Per recorded window:
        ///   - dead since recording => dropped from the desired order, the
        ///     rebuild unregisters its thumbnail,
        ///   - alive => registered once per order change (cheap DWM call,
        ///     no pixel work),
        ///   - rcSource = the window's intersection with the current
        ///     selection converted into the SOURCE WINDOW'S OWN coordinate
        ///     space (Task 24.9 symptom-1 fix - DWM reads rcSource as
        ///     window-relative physical px, not screen coordinates),
        ///   - rcDestination = that intersection mapped onto the video area.
        ///     The desktop PiP window is sized to the selection's aspect
        ///     ratio (SetSize keeps Ratio) and the base image is
        ///     Uniform/bottom-anchored, so the mapping is one uniform scale
        ///     with bottom anchoring (letterbox-correct even after a
        ///     maximize): thumbnail and frozen base stay pixel-aligned,
        ///   - fVisible = hidden only while the source is minimized (iconic
        ///     - its thumbnail is blank) or fully outside the selection; a
        ///     cloaked source (another virtual desktop) stays visible on
        ///     the frozen base (Task 24.9 symptom-2 fix - and the top bar,
        ///     the only other former hide reason, is abolished).
        ///
        /// Called from Loaded (initial registration), the VD poll (~4 Hz:
        /// cloak / alive / geometry / Z-order changes) and every
        /// UpdateDwmThumbnail funnel (size / crop changes). Every statement
        /// is an in-process DWM or user32 query or thumbnail property
        /// update - nothing here can block or fault; the whole body is
        /// additionally guarded so a sync failure never takes the UI down
        /// (the frozen base simply stays visible)
        /// </summary>
        private void SyncVdThumbnails()
        {
            try
            {
                if (_disposed || !_isDesktopSource || _targetHandle == IntPtr.Zero)
                    return;

                var sel = CroppedRegion;
                int selW = sel.Width;
                int selH = sel.Height;
                if (selW <= 0 || selH <= 0)
                    return;

                // the video area in physical pixels: the base Image is
                // bottom-anchored with Height = VideoAreaHeight, i.e. the
                // window width by (window height - top-bar strip). With the
                // bar hidden (the normal desktop-PiP state) that is the
                // whole client area; the area's top edge is the strip the
                // bar occupies (_heightOffset stays 0 in desktop mode, so the
                // offset is derived from VideoAreaHeight instead)
                int winW = (int)(_width * _dpiX);
                int videoAreaH = VideoAreaHeight;
                int winH = (int)(videoAreaH * _dpiY);
                int winTop = (int)((_height - videoAreaH) * _dpiY);
                if (winW <= 0 || winH <= 0)
                    return;

                // 録画中のみ周囲 2px を空け、DWM サムネイルの奥に隠れず赤い録画枠が確実に表示されるようにする
                int recInset = ShouldShowRecordingBorder ? 2 : 0;
                int effW = Math.Max(1, winW - recInset * 2);
                int effH = Math.Max(1, winH - recInset * 2);
                int effTop = winTop + recInset;

                // Uniform scale + bottom anchoring (same projection the base
                // Image applies): aspect-matched content fills the area
                // exactly (offsets 0), letterboxed content (e.g. after a
                // maximize) is centred horizontally / anchored bottom
                double scale = Math.Min((double)effW / selW, (double)effH / selH);
                double offX = recInset + (effW - selW * scale) / 2.0;
                double offY = effTop + (effH - selH * scale);

                // 2026-12-07 crop-drag fast path (mid-drag garble fix): while
                // an Alt crop drag runs, this sync is called from the
                // ApplyResizeDrag pipeline on EVERY applied step (up to ~143
                // Hz through the 7 ms throttle) - the heavy parts of the full
                // path must not run at that rate. The Z-chain walk
                // (BuildVdThumbZOrder) plus a possible unregister-all /
                // re-register-all rebuild mid-drag was exactly the reported
                // "desktop icons and window videos move garbled" garble: a
                // re-registered thumbnail briefly shows its DEFAULT state
                // before the property update lands, every step. Fast path:
                // update ONLY the already-registered thumbnails - visibility
                // (hide / show) + rcSource / rcDestination from the CURRENT
                // selection, through the same PushVdThumbProperties
                // derivation as the full path. New windows, dead windows and
                // Z-order bookkeeping are left to the EndResizeDrag
                // completion syncs (forced + deferred Render-priority) and
                // the resumed 4 Hz poll - the drag never re-enumerates.
                // The dictionary is snapshotted: the hide-failure fallback
                // inside PushVdThumbProperties removes entries
                if (_dragActive && _dragIsCrop)
                {
                    foreach (var kv in _vdThumbHandles.ToArray())
                    {
                        WindowInfo wi = null;
                        foreach (var cand in _vdWindows)
                        {
                            if (cand != null && cand.Handle == kv.Key)
                            {
                                wi = cand;
                                break;
                            }
                        }
                        if (wi == null)
                            continue; // died mid-drag: the completion sync's rebuild drops the registration
                        PushVdThumbProperties(kv.Key, wi, kv.Value, sel, scale, offX, offY, winW, winTop, winH);
                    }
                    return;
                }

                // Task 24.9 (Z-order fix): DWM composites several thumbnails
                // on one destination in REGISTRATION order - the later a
                // thumbnail is registered, the more in front it lands. The
                // old code registered the recorded windows in their
                // creation-time order and never revisited it, so any later
                // stacking change on the real desktop (a click bringing
                // Chrome in front of Notepad, ...) left the PiP composite
                // with the wrong overlap - the reported bug. Fix: derive the
                // desired stacking from the CURRENT desktop Z-order every
                // sync and rebuild the registrations (unregister all +
                // re-register back-to-front) only when that order differs
                // from the last round. The rebuild runs inside this one
                // synchronous pass, so DWM never composites an intermediate
                // state; a steady desktop keeps every registration and this
                // path stays pure property updates (the live 60 fps
                // compositing is untouched). Dead windows need no separate
                // sweep any more - a death changes the desired order and the
                // rebuild drops the stale registration
                // デスクトップ PiP 専用: 作成元の仮想デスクトップにいる間だけ、
                // あとから選択範囲内に入ってきた別ウィンドウを自動検出して _vdWindows に追加する（約 200ms 間隔）
                _vdDiscoveryTickCounter++;
                if (_vdDiscoveryTickCounter >= 4)
                {
                    _vdDiscoveryTickCounter = 0;
                    if (OriginDesktopCaptureGate())
                    {
                        // 既に閉じられたウィンドウを整理
                        for (int i = _vdWindows.Count - 1; i >= 0; i--)
                        {
                            var existing = _vdWindows[i];
                            if (existing == null || !VirtualDesktopService.IsWindowAlive(existing.Handle))
                            {
                                _vdWindows.RemoveAt(i);
                            }
                        }

                        var currentInRegion = VirtualDesktopService.RecordWindows(_targetHandle, sel);
                        for (int i = 0; i < currentInRegion.Count; i++)
                        {
                            var candidate = currentInRegion[i];
                            if (candidate == null || candidate.Handle == IntPtr.Zero)
                                continue;

                            bool alreadyTracked = false;
                            for (int j = 0; j < _vdWindows.Count; j++)
                            {
                                if (_vdWindows[j] != null && _vdWindows[j].Handle == candidate.Handle)
                                {
                                    alreadyTracked = true;
                                    break;
                                }
                            }

                            if (!alreadyTracked)
                            {
                                _vdWindows.Add(candidate);
                            }
                        }
                    }
                }

                List<IntPtr> desired = BuildVdThumbZOrder();

                bool orderChanged = desired.Count != _vdThumbZOrder.Count;
                if (!orderChanged)
                {
                    for (int i = 0; i < desired.Count; i++)
                    {
                        if (desired[i] != _vdThumbZOrder[i])
                        {
                            orderChanged = true;
                            break;
                        }
                    }
                }

                if (orderChanged)
                {
                    foreach (var kv in _vdThumbHandles)
                    {
                        try { NativeMethods.DwmUnregisterThumbnail(kv.Value); }
                        catch (Exception) { /* teardown must never throw */ }
                    }
                    _vdThumbHandles.Clear();
                    _vdThumbZOrder.Clear();
                    _vdThumbZOrder.AddRange(desired);
                }

                // register missing / update every alive recorded window - in
                // the desired (back-to-front) order, so a freshly registered
                // thumbnail lands at the right depth; the geometry / iconic
                // property updates run for every window on every tick
                foreach (IntPtr handle in desired)
                {
                    WindowInfo wi = null;
                    foreach (var cand in _vdWindows)
                    {
                        if (cand != null && cand.Handle == handle)
                        {
                            wi = cand;
                            break;
                        }
                    }
                    if (wi == null)
                        continue; // died between the order build and here: the next sync's rebuild drops it

                    IntPtr thumb;
                    if (!_vdThumbHandles.TryGetValue(handle, out thumb))
                    {
                        if (NativeMethods.DwmRegisterThumbnail(_targetHandle, handle, out thumb) != 0)
                            continue; // registration failed: this window stays on the frozen base
                        _vdThumbHandles[handle] = thumb;
                    }

                    // geometry + visibility + property push: the shared
                    // derivation - identical for the full path and the
                    // crop-drag fast path, so the two can never drift
                    PushVdThumbProperties(handle, wi, thumb, sel, scale, offX, offY, winW, winTop, winH);
                }
            }
            catch (Exception)
            {
                // the sync must never take the UI down: the last published
                // state simply stays on screen (frozen base / previous
                // thumbnail configuration)
            }
        }

        /// <summary>
        /// 2026-12-07 (crop-drag garble fix): pushes ONE recorded window's
        /// thumbnail properties - the visibility decision (hide / show) and
        /// the rcSource / rcDestination mapped from the CURRENT selection
        /// intersection. Extracted verbatim from the full sync body so the
        /// crop-drag fast path (registered thumbnails only - no Z-chain walk,
        /// no registration, no rebuild) and the full path derive IDENTICAL
        /// geometry: the derivation and the Build 54 hide hardening live
        /// here exactly once.
        /// </summary>
        /// <param name="handle">Source window handle</param>
        /// <param name="wi">Recorded window info (its Rect is the source rect)</param>
        /// <param name="thumb">Registered DWM thumbnail handle</param>
        /// <param name="sel">Current desktop selection (CroppedRegion, screen domain)</param>
        /// <param name="scale">Uniform selection-to-video-area scale</param>
        /// <param name="offX">Horizontal centering offset of the selection in the video area</param>
        /// <param name="offY">Bottom-anchored vertical offset of the selection in the video area</param>
        /// <param name="winW">Video area width in physical pixels</param>
        /// <param name="winTop">Video area top offset in physical pixels</param>
        /// <param name="winH">Video area height in physical pixels</param>
        private void PushVdThumbProperties(IntPtr handle, WindowInfo wi, IntPtr thumb,
            NativeStructs.Rect sel, double scale, double offX, double offY,
            int winW, int winTop, int winH)
        {
            // デスクトップ PiP 専用: 作成時の固定座標（wi.Rect）ではなく、
            // 現在の実ウィンドウ座標（GetWindowRect）を取得して移動・リサイズを PiP へ即座に反映する
            bool iconic = NativeMethods.IsIconic(handle);
            NativeStructs.Rect wr = wi.Rect;
            if (!iconic)
            {
                NativeStructs.Rect liveRect;
                if (NativeMethods.GetWindowRect(handle, out liveRect) && liveRect.Width > 0 && liveRect.Height > 0)
                {
                    wr = liveRect;
                }
            }

            int l = Math.Max(wr.Left, sel.Left);
            int t = Math.Max(wr.Top, sel.Top);
            int r = Math.Min(wr.Right, sel.Right);
            int b = Math.Min(wr.Bottom, sel.Bottom);

            // Task 24.9 fix (symptom 2): do NOT hide the thumbnail
            // while the source window is CLOAKED (sitting on another
            // virtual desktop). A DWM thumbnail mirrors the SOURCE
            // WINDOW'S surface only - it can never show the foreign
            // desktop - so the Task 24.7 zero-foreign-frames guarantee
            // does NOT require hiding it. Hiding it here is exactly
            // what froze the video back onto the snapshot base once
            // the PiP window was moved to another desktop (the source
            // then reads cloaked). Only a MINIMIZED (iconic) source is
            // hidden - its thumbnail is blank - plus the
            // outside-the-selection case. (Task 24.9 bar abolition:
            // the former "!barShowing" gate is GONE - with the top
            // bar removed there is no bar-showing state left to hide
            // thumbnails for, so the desktop PiP stays 60fps live
            // from start to finish, hover included.)
            bool inSelection = r > l && b > t;
            bool visible = !iconic && inSelection;

            // 2026-12-07 remnant hardening (desktop crop remnant):
            // the property push is split into a visible / hidden path.
            //
            // VISIBLE path - unchanged derivation: rcDestination is
            // the intersection mapped through the CURRENT selection
            // (sel = live CroppedRegion) and the CURRENT window size
            // (winW / winH from _width / _height), and rcSource is the
            // same intersection in the SOURCE WINDOW'S OWN coordinate
            // space (outer-window relative, physical px) - the exact
            // convention the single-window thumbnail uses (its rcSource
            // is CroppedRegion, a window-relative rect). DWM does NOT
            // read rcSource as screen coordinates: handing it the
            // screen-domain intersection (l,t,r,b) made DWM sample the
            // window at (l,t) relative to the WINDOW's top-left
            // instead of the screen's, shifting the live video right
            // and down by the window's screen position (Chrome at
            // 175,20 in the 2026-12-07 logs) while the frozen base (a
            // screen capture of the same selection) stayed put.
            // Subtracting the window's own top-left converts the
            // screen-domain intersection into the window-local rect
            // DWM expects, so the thumbnail shows the very same
            // screen region the base crops - pixel-aligned
            //
            // HIDDEN path (outside the cropped selection, or iconic):
            // the push that MUST land carries fVisible = false with
            // NORMALIZED zero-area rects - a degenerate negative-width
            // rcDestination / rcSource is never handed to DWM, so no
            // stale remnant configuration can survive a crop step -
            // and the HRESULT is checked: if even the hide push
            // fails, the thumbnail is unregistered and dropped from
            // both books (handles + Z-order list), so a stale
            // rcDestination / rcSource can never keep compositing a
            // live strip of the window at the crop edge (the reported
            // Explorer remnant that kept mirroring its latest
            // content). The Z-order removal makes the next sync
            // rebuild back-to-front, so the re-registered thumbnail
            // lands at the correct depth again
            NativeStructs.DwmThumbnailProperties props;
            if (visible)
            {
                // 2026-12-07 (Build 61) ratio-locked destination: the
                // destination SIZE is derived from the source slice size ×
                // the same uniform scale (one round each), so rcSource and
                // rcDestination keep the exact magnification ratio by
                // construction. The old code rounded every destination EDGE
                // independently (round(off + r*s) - round(off + l*s)); for
                // thin intersection slivers - a framed window edge (Chrome's
                // shadow-inclusive rect) being cropped / restored near the
                // selection boundary - that could land ±1 px wider than
                // round((r-l)*s), and DWM then stretched the source slice's
                // edge pixels sideways to fill the oversized destination
                // (the reported Chrome video stretching left over the
                // wallpaper while restoring the left edge). A slice thinner
                // than half a pixel now collapses to a zero-area destination
                // instead of a stretched smear
                int srcW = r - l;
                int srcH = b - t;
                int destLeft = (int)Math.Round(offX + (l - sel.Left) * scale);
                int destTop = (int)Math.Round(offY + (t - sel.Top) * scale);
                int destW = (int)Math.Round(srcW * scale);
                int destH = (int)Math.Round(srcH * scale);
                var dest = new NativeStructs.Rect(destLeft, destTop, destLeft + destW, destTop + destH);

                props = new NativeStructs.DwmThumbnailProperties
                {
                    fVisible = true,
                    dwFlags = (int)(DWM_TNP.DWM_TNP_VISIBLE | DWM_TNP.DWM_TNP_RECTDESTINATION | DWM_TNP.DWM_TNP_OPACITY | DWM_TNP.DWM_TNP_RECTSOURCE),
                    opacity = 255,
                    rcDestination = dest,
                    rcSource = new NativeStructs.Rect(
                        l - wr.Left, t - wr.Top,
                        r - wr.Left, b - wr.Top)
                };
            }
            else
            {
                // zero-area destination clamped inside the video area
                // + zero-area rcSource: valid empty rects, the hide
                // flag alone carries it, nothing stale can linger
                int hx = (int)Math.Round(offX + (l - sel.Left) * scale);
                int hy = (int)Math.Round(offY + (t - sel.Top) * scale);
                if (hx < 0) hx = 0;
                else if (hx > winW) hx = winW;
                if (hy < winTop) hy = winTop;
                else if (hy > winTop + winH) hy = winTop + winH;

                props = new NativeStructs.DwmThumbnailProperties
                {
                    fVisible = false,
                    dwFlags = (int)(DWM_TNP.DWM_TNP_VISIBLE | DWM_TNP.DWM_TNP_RECTDESTINATION | DWM_TNP.DWM_TNP_OPACITY | DWM_TNP.DWM_TNP_RECTSOURCE),
                    opacity = 255,
                    rcDestination = new NativeStructs.Rect(hx, hy, hx, hy),
                    rcSource = new NativeStructs.Rect(0, 0, 0, 0)
                };
            }

            int hrSync = NativeMethods.DwmUpdateThumbnailProperties(thumb, ref props);
            if (hrSync != 0 && !visible)
            {
                // the hide push failed: destroy the thumbnail so no
                // stale configuration can keep drawing it - the next
                // sync re-registers cleanly (the Z-order removal
                // forces the back-to-front rebuild)
                try { NativeMethods.DwmUnregisterThumbnail(thumb); }
                catch (Exception) { /* teardown must never throw */ }
                _vdThumbHandles.Remove(handle);
                _vdThumbZOrder.Remove(handle);
            }
        }

        /// <summary>
        /// Task 24.9 (Z-order fix): builds the desired thumbnail registration
        /// order - the recorded, still-alive windows sorted by their CURRENT
        /// desktop stacking, BACK-most first. DWM composites several
        /// thumbnails on one destination in registration order (later = more
        /// in front), so registering back-to-front makes the PiP composite
        /// overlap exactly like the real desktop. The stacking source is
        /// VirtualDesktopService.GetTopLevelWindowsFrontToBack (GetTopWindow
        /// + the GW_HWNDNEXT sibling chain, EnumWindows fallback); when no
        /// source is available the recorded order is kept - the pre-fix
        /// behaviour, so a failed walk can never reorder or wipe anything.
        /// Windows missing from the chain (defensive: it normally covers
        /// every top-level window) append at the back-most end in a stable
        /// order, and chain indices are unique per handle, so the sort is
        /// deterministic and cannot flap between polls (a flap would
        /// re-register every tick)
        /// </summary>
        private List<IntPtr> BuildVdThumbZOrder()
        {
            var alive = new List<IntPtr>();
            foreach (var wi in _vdWindows)
            {
                if (wi != null && VirtualDesktopService.IsWindowAlive(wi.Handle))
                    alive.Add(wi.Handle);
            }

            var chain = VirtualDesktopService.GetTopLevelWindowsFrontToBack();
            if (chain.Count == 0)
                return alive; // no stacking source: keep the recorded order

            var frontIndex = new Dictionary<IntPtr, int>();
            for (int i = 0; i < chain.Count; i++)
            {
                if (!frontIndex.ContainsKey(chain[i]))
                    frontIndex[chain[i]] = i;
            }

            var ordered = new List<IntPtr>();
            var missing = new List<IntPtr>();
            foreach (IntPtr h in alive)
            {
                if (frontIndex.ContainsKey(h))
                    ordered.Add(h);
                else
                    missing.Add(h);
            }

            // back-to-front: the front-most window (chain index 0) must end
            // up LAST in the registration order
            ordered.Sort((a, b) => frontIndex[b].CompareTo(frontIndex[a]));
            ordered.AddRange(missing);
            return ordered;
        }

        /// <summary>
        /// Set size of this window
        /// </summary>
        private void SetSize(float sizePercentage)
        {
            _renderSizeEventDisabled = true;
            var resolution = Screen.PrimaryScreen.Bounds;
            if (Height > resolution.Height * sizePercentage)
            {
                Height = (int)(resolution.Height * sizePercentage);
                Width = Convert.ToInt32(Height * Ratio);
            }
            if (Width > resolution.Width * sizePercentage)
            {
                Width = (int)(resolution.Width * sizePercentage);
                // desktop source mode has no SelectedWindow: derive the height
                // ratio from the current region ratio instead
                float ratioHeightByWidth = _selectedWindow != null
                    ? _selectedWindow.RatioHeightByWidth
                    : (Ratio > 0 ? 1f / Ratio : 1f);
                Height = Convert.ToInt32(Width * ratioHeightByWidth);
            }
            _renderSizeEventDisabled = false;
        }

        /// <summary>
        /// Set position of this window
        /// </summary>
        private void SetPosition(Position position)
        {
            _renderSizeEventDisabled = true;
            var resolution = Screen.PrimaryScreen.Bounds;
            resolution.Width = (int)(resolution.Width / _dpiX);
            resolution.Height = (int)(resolution.Height / _dpiY);
            var top = 0;
            var left = 0;
            switch (position)
            {
                case Position.TopLeft:
                    top = (int)(resolution.Height * DefaultPositionPercentage);
                    left = (int)(resolution.Width * DefaultPositionPercentage);
                    break;
                case Position.TopRight:
                    top = (int)(resolution.Height * DefaultPositionPercentage);
                    left = resolution.Width - Width - (int)(resolution.Width * DefaultPositionPercentage);
                    break;
                case Position.BottomLeft:
                    top = resolution.Height - Height - (int)(resolution.Height * DefaultPositionPercentage);
                    left = (int)(resolution.Width * DefaultPositionPercentage);
                    break;
                case Position.BottomRight:
                    top = resolution.Height - Height - (int)(resolution.Height * DefaultPositionPercentage);
                    left = resolution.Width - Width - (int)(resolution.Width * DefaultPositionPercentage);
                    break;
            }
            Top = top;
            Left = left;
            _renderSizeEventDisabled = false;
        }

        /// <summary>
        /// Gets this window
        /// </summary>
        /// <returns>This window</returns>
        private Window ThisWindow()
        {
            var windowsList = Application.Current.Windows.Cast<Window>();
            return windowsList.FirstOrDefault(window => window.DataContext == this);
        }

        /// <summary>
        /// Add Selected region to data (machine learning) and update the model
        /// </summary>
        private void Train()
        {
            var windowNoBorder = _selectedWindow.WindowInfo.RectNoBorder;
            var regionNoBorder = _selectedWindow.SelectedRegionNoBorder;

            var region =
                    $"{regionNoBorder.Top} " +
                    $"{regionNoBorder.Left} " +
                    $"{regionNoBorder.Height} " +
                    $"{regionNoBorder.Width}";

            _mlSource = new CancellationTokenSource();
            _mlToken = _mlSource.Token;
            Task.Run(() =>
            {
                MachineLearningService.Instance.AddData(
                    region,
                    _selectedWindow.WindowInfo.Program,
                    _selectedWindow.WindowInfo.Title,
                    windowNoBorder.Y,
                    windowNoBorder.X,
                    windowNoBorder.Height,
                    windowNoBorder.Width);

                MachineLearningService.Instance.TrainAsync().ContinueWith(obj => { Console.WriteLine("Trained"); }, _mlToken);
            }, _mlToken);
        }

        /// <summary>
        /// Keep aspect ratio on window resize
        /// https://stackoverflow.com/questions/2471867/resize-a-wpf-window-but-maintain-proportions
        /// </summary>
        /// <param name="hwnd">The window handle.</param>
        /// <param name="msg">The message ID.</param>
        /// <param name="wParam">The message's wParam value.</param>
        /// <param name="lParam">The message's lParam value.</param>
        /// <param name="handeled">A value that indicates whether the message was handled. Set the value to true if the message was handled; otherwise, false.</param>
        /// <returns>The appropriate return value depends on the particular message. See the message documentation details for the Win32 message being handled.</returns>
        private IntPtr DragHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handeled)
        {
            // Alt-based crop drag: swallow the system-menu activation commands
            // (SC_KEYMENU = 0xF100: Alt tap / Alt+key, SC_MOUSEMENU = 0xF090: Alt+click).
            // Otherwise the OS menu loop would steal focus and mouse capture right
            // after an Alt operation and the drag would stick. The WM_SYSKEYDOWN /
            // WM_SYSKEYUP messages themselves are left untouched so WPF keeps
            // tracking the Alt state for Keyboard.Modifiers.
            if ((WM)msg == WM.SYSCOMMAND)
            {
                int command = (int)(wParam.ToInt64() & 0xFFF0);
                if (command == 0xF100 || command == 0xF090)
                {
                    handeled = true;
                    return (IntPtr)1;
                }
                return IntPtr.Zero;
            }

            if ((WM)msg != WM.WINDOWPOSCHANGING)
                return IntPtr.Zero;

            if (_renderSizeEventDisabled)
                return IntPtr.Zero;

            var position = (NativeStructs.WINDOWPOS)Marshal.PtrToStructure(lParam, typeof(NativeStructs.WINDOWPOS));
            if ((position.flags & (int)SWP.NOMOVE) != 0 ||
                HwndSource.FromHwnd(hwnd)?.RootVisual == null) return IntPtr.Zero;

            var topBarHeight = 0;
            if (TopBarIsVisible)
                topBarHeight = TopBarHeight;

            position.cx = (int)((position.cy - topBarHeight) * Ratio);

            Marshal.StructureToPtr(position, lParam, true);
            handeled = true;

            return IntPtr.Zero;
        }

        #region resize / crop drag

        /// <summary>
        /// Flags used for programmatic window updates: keep Z-order, do not activate,
        /// do not reposition. Position and size are always applied in a single
        /// SetWindowPos call so the window never jitters between the two
        /// </summary>
        private const uint SetWindowPosFlags = 0x0004 | 0x0010 | 0x0200; // NOZORDER | NOACTIVATE | NOREPOSITION

        /// <summary>
        /// SetWindowPos flags for the atomic maximize / restore geometry
        /// update: keep Z-order, do not activate - position and size land in
        /// ONE call so no intermediate frame is ever rendered
        /// </summary>
        private const uint MaximizeSetWindowPosFlags = 0x0004 | 0x0010; // NOZORDER | NOACTIVATE

        /// <summary>
        /// SetWindowPos flags for the Alt crop drag steps (2026-12-07):
        /// SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOCOPYBITS - the default
        /// SetWindowPos behaviour copies the stale client-area bitmap into
        /// the new rect while the window shrinks / moves, which left an
        /// afterimage of the old video along the cropped edge; NOCOPYBITS
        /// blocks that copy. Normal resize keeps the plain SetWindowPosFlags
        /// (protected behavior, untouched)
        /// </summary>
        private const uint CropDragSetWindowPosFlags = 0x0004 | 0x0010 | 0x0100; // NOZORDER | NOACTIVATE | NOCOPYBITS

        /// <summary>
        /// Crop drag throttle (2026-12-07): minimum milliseconds between two
        /// APPLIED drag steps. A high-polling-rate mouse (e.g. 1000 Hz)
        /// fires DragDelta many times per frame; applying every intermediate
        /// step starved the UI thread (and with it the mouse-event pump).
        /// Steps arriving sooner than this only accumulate their deltas -
        /// the next allowed step applies the full accumulated (latest)
        /// coordinates, and EndResizeDrag always applies the final ones
        /// </summary>
        private const long CropDragMinApplyIntervalMs = 7;

        /// <summary>
        /// Called when a resize thumb drag starts. Latches the drag direction and the
        /// Alt state (Alt = crop mode; checked through WPF modifiers and the physical
        /// key state, so an Alt press made before the window got focus still counts),
        /// and snapshots the current window rect,
        /// crop offsets and top bar state as the drag basis. An Alt (crop) drag
        /// started while the window is in the MAXIMIZED state is blocked entirely
        /// (2026-12-07 guard - see the early return below); a NORMAL resize drag
        /// started while maximized lifts the maximized state immediately (same
        /// date - see the release block below), and non-maximized crop drags are
        /// unaffected
        /// </summary>
        /// <param name="direction">Window edge / corner being dragged</param>
        public void BeginResizeDrag(ResizeDirection direction)
        {
            if (direction == ResizeDirection.None)
                return;
            if (_targetHandle == IntPtr.Zero || _origRegion.Width <= 0 || _origRegion.Height <= 0)
                return;

            _dragDirection = direction;
            _dragIsCrop = (Keyboard.Modifiers & ModifierKeys.Alt) != 0 || NativeMethods.IsAltDown;

            // 録画中は出力解像度を固定するため、Alt+ドラッグによるクロップ変更をロックする
            if (_dragIsCrop && IsRecording)
            {
                _dragIsCrop = false;
                return;
            }

            // 2026-12-07 maximized-state crop guard: an Alt (crop) thumb drag
            // started while the window is in the MAXIMIZED state does nothing
            // at all - it early-returns here, BEFORE the drag basis is
            // snapshotted and BEFORE _dragActive is set, so UpdateResizeDrag /
            // ApplyResizeDrag can never run for it (both are gated on
            // _dragActive) and the DragCompleted -> EndResizeDrag pair no-ops
            // on its own !_dragActive guard. The condition covers BOTH the
            // app-level maximize flag (_isMaximized - the atomic work-area-fit
            // toggle) and a real WPF maximize (WindowState.Maximized),
            // whichever is set. Normal (non-Alt) resize drags while maximized
            // are NOT affected - they proceed exactly as before - and the
            // non-maximized crop path is untouched: Build 45's double-precision
            // math + real-time following run unchanged (the per-step
            // DwmFlush now runs behind the UpdateResizeDrag coalescing
            // throttle, together with SWP_NOCOPYBITS). The
            // stale _dragIsCrop from a previous crop session is cleared so no
            // stray reader can see it
            if (_dragIsCrop && (_isMaximized || ThisWindow()?.WindowState == WindowState.Maximized))
            {
                _dragIsCrop = false;
                return;
            }

            // 2026-12-07 manual-resize maximize release (issue 2): a NORMAL
            // (non-Alt) resize drag started while the window is in the
            // maximized state lifts that state IMMEDIATELY - the window is
            // treated as a plain window from this moment on, so the
            // maximize -> manual resize -> Alt crop / crop reset sequence
            // works (before this the flag stayed set: the Build 49 guard
            // above kept blocking every later Alt crop, ResetCrop had no
            // crop target to reset and a double-click snapped back to the
            // stale pre-maximize _restoreRect). Actions: flag off + the
            // toggle / menu display-state notifications (the right-click
            // menu header re-syncs via SyncContextMenuState on the next
            // right button press). _restoreRect needs no explicit clear -
            // ToggleMaximize's maximize branch always overwrites it with
            // the current rect before maximizing, so the stale restore
            // target can never be applied again. GEOMETRY is untouched:
            // the window stays at the maximized rect, which becomes its
            // normal rect (the fields already match the native window -
            // the atomic maximize path direct-wrote them), so the release
            // causes no visual jump and the resize drag continues on the
            // same basis. The Alt path above stays blocked while
            // maximized, per the intended sequence (resize first, then
            // crop)
            if (!_dragIsCrop && (_isMaximized || ThisWindow()?.WindowState == WindowState.Maximized))
            {
                _isMaximized = false;
                RaisePropertyChanged(nameof(IsMaximized));
                RaisePropertyChanged(nameof(MaximizeGlyph));
                RaisePropertyChanged(nameof(MaximizeTooltip));
            }

            _dragAccumX = 0;
            _dragAccumY = 0;
            // 2026-12-07 crop drag throttle: 0 = "epoch old" so the FIRST
            // step of every drag always applies immediately (the elapsed-
            // time check passes once), then the interval gate takes over
            _lastCropApplyMs = 0;
            NativeMethods.GetWindowRect(_targetHandle, out _dragStartRect);
            NativeMethods.GetCursorPos(out var dragStartCursor);
            _dragStartCursorY = (int)dragStartCursor.Y;
            _dragStartCropLeft = _cropLeft;
            _dragStartCropTop = _cropTop;
            _dragStartCropRight = _cropRight;
            _dragStartCropBottom = _cropBottom;
            _dragStartVideoH = _dragStartRect.Height - (TopBarIsVisible ? TopBarHeight : 0);
            _dragStartCropH = _origRegion.Height - _dragStartCropTop - _dragStartCropBottom;
            // 2026-12-07 desktop crop fix: width-axis crop basis for the
            // desktop-mode anchor cx = round(W0 * srcW / cropW0) (see the
            // crop branch of ApplyResizeDrag)
            _dragStartCropW = _origRegion.Width - _dragStartCropLeft - _dragStartCropRight;

            // first crop of this session: remember the window state to restore on reset
            if (_dragIsCrop && !IsCropActive)
            {
                _preCropRect = _dragStartRect;
                _preCropBarVisible = TopBarIsVisible;
                _hasPreCropRect = true;
            }

            _dragActive = true;

            // 2026-12-07 (Build 60): switch the base Image to Fill for the
            // whole drag - see BaseImageStretch and the ApplyResizeDrag tail
            RaisePropertyChanged(nameof(BaseImageStretch));

            // 2026-12-07 (Build 61): desktop-source crop drag - freeze the
            // base canvas to the drag-start selection and take over its
            // mapping with the per-step matrix (the mid-drag slide fix -
            // see BeginDesktopCropBaseDrag)
            if (_dragIsCrop && _isDesktopSource)
                BeginDesktopCropBaseDrag();
        }

        /// <summary>
        /// Called on each thumb DragDelta during a resize / crop drag.
        /// Deltas are accumulated (WPF units) then applied atomically
        /// </summary>
        /// <param name="horizontalChange">Horizontal delta since last event (WPF units)</param>
        /// <param name="verticalChange">Vertical delta since last event (WPF units)</param>
        public void UpdateResizeDrag(double horizontalChange, double verticalChange)
        {
            if (!_dragActive)
                return;

            _dragAccumX += horizontalChange;
            _dragAccumY += verticalChange;

            // 2026-12-07 crop drag throttle (latest-coordinate coalescing):
            // a high-polling-rate mouse (e.g. 1000 Hz) fires DragDelta many
            // times per frame - applying every intermediate step monopolised
            // the UI thread and starved the mouse-event pump (the reported
            // edge stutter / lag during crop). A crop step arriving sooner
            // than CropDragMinApplyIntervalMs after the last APPLIED step
            // only accumulates its delta: nothing is applied for it, and the
            // next allowed step applies the FULL accumulated delta from the
            // drag-start basis (ApplyResizeDrag is absolute, never
            // incremental), so the applied geometry is always the latest
            // coordinates - intermediate steps are simply coalesced away.
            // EndResizeDrag applies the final coordinates unconditionally,
            // and normal (non-crop) resize drags are never throttled
            if (_dragIsCrop)
            {
                long nowMs = DragStopwatch.ElapsedMilliseconds;
                if (nowMs - _lastCropApplyMs < CropDragMinApplyIntervalMs)
                    return;
                _lastCropApplyMs = nowMs;
            }

            ApplyResizeDrag();
        }

        /// <summary>
        /// Applies the accumulated drag delta to the window rect / crop offsets.
        /// Normal mode: the vertical delta drives the size for the top / bottom
        /// edges and the corners, the horizontal delta drives it for the pure
        /// left / right edges; the other dimension always follows with the same
        /// aspect ratio and the same formula as <see cref="DragHook"/>
        /// (cx = (cy - topBar) * Ratio), so the aspect ratio behaviour is
        /// preserved; the opposite corner / edge stays anchored.
        /// Alt mode: the delta crops the displayed region (rcSource) on the dragged
        /// side(s) only; the window follows at the same scale, so the video
        /// magnification does not change, only the visible range does
        /// </summary>
        private void ApplyResizeDrag()
        {
            var direction = _dragDirection;
            if (direction == ResizeDirection.None)
                return;

            bool hasTop = direction == ResizeDirection.Top || direction == ResizeDirection.TopLeft || direction == ResizeDirection.TopRight;
            bool hasBottom = direction == ResizeDirection.Bottom || direction == ResizeDirection.BottomLeft || direction == ResizeDirection.BottomRight;
            bool hasLeft = direction == ResizeDirection.Left || direction == ResizeDirection.TopLeft || direction == ResizeDirection.BottomLeft;
            bool hasRight = direction == ResizeDirection.Right || direction == ResizeDirection.TopRight || direction == ResizeDirection.BottomRight;

            int dxPhys = (int)(_dragAccumX * _dpiX);
            int dyPhys = (int)(_dragAccumY * _dpiY);
            int barStrip = TopBarIsVisible ? TopBarHeight : 0;

            int x, y, cx, cy;

            if (_dragIsCrop)
            {
                // 2026-12-07 tiny-crop fix: the source-video floor drops
                // from MinSize (100) to MinWindowSize (24) so an extreme
                // crop can reach a ~24 px window at 1:1 magnification, and
                // the selection can never degenerate to 0 px (the
                // SyncVdThumbnails selW/selH <= 0 early return and the
                // crop math's videoH <= 0 fallback stay unreachable)
                int maxCropW = Math.Max(0, _origRegion.Width - MinWindowSize);
                int maxCropH = Math.Max(0, _origRegion.Height - MinWindowSize);

                int cl = _dragStartCropLeft;
                int cr = _dragStartCropRight;
                int ct = _dragStartCropTop;
                int cb = _dragStartCropBottom;

                if (hasLeft) cl += dxPhys;
                if (hasRight) cr -= dxPhys;
                if (hasTop) ct += dyPhys;
                if (hasBottom) cb -= dyPhys;

                cl = ClampCropOffset(cl, cr, maxCropW);
                cr = ClampCropOffset(cr, cl, maxCropW);
                ct = ClampCropOffset(ct, cb, maxCropH);
                cb = ClampCropOffset(cb, ct, maxCropH);

                _cropLeft = cl;
                _cropRight = cr;
                _cropTop = ct;
                _cropBottom = cb;

                // cropped video source size in physical pixels
                int videoH = _origRegion.Height - ct - cb;

                // 2026-12-07 desktop-mode crop (Build 58): PURE
                // proportional rectangular trimming. The window is a fixed-
                // scale view of the selection, so each axis re-projects
                // through its OWN drag-start scale and nothing else:
                //   scaleX = W0 / cropW0,  scaleY = H0 / cropH0
                //   cx = round(newCropW * scaleX),  cy = round(newCropH * scaleY)
                // A pure left / right drag changes only _cropLeft /
                // _cropRight (videoH == _dragStartCropH) so cy ==
                // _dragStartRect.Height EXACTLY; a pure top / bottom drag
                // changes only _cropTop / _cropBottom (newCropW ==
                // _dragStartCropW) so cx == _dragStartRect.Width EXACTLY;
                // corner drags shrink each axis independently by its own
                // crop ratio. Crop offsets never go negative
                // (ClampCropOffset) so neither dimension can ever expand.
                // The scales are constants of the whole drag and each axis
                // rounds exactly once (the Build 53 single-round
                // discipline) - no magnification chain, no cross-axis
                // coupling. The linked chain in the else is now
                // SINGLE-WINDOW ONLY: its aspect is selection-derived, so
                // the verified Build 53 behavior stays verbatim
                if (_isDesktopSource && _dragStartCropW > 0 && _dragStartCropH > 0)
                {
                    double scaleX = (double)_dragStartRect.Width / _dragStartCropW;
                    double scaleY = (double)_dragStartRect.Height / _dragStartCropH;
                    int newCropW = CroppedRegion.Width;
                    cx = (int)Math.Round(newCropW * scaleX);
                    cy = (int)Math.Round(videoH * scaleY);
                }
                else
                {
                    // 2026-12-07 crop drag jitter fix (a): the whole
                    // magnification-preserving chain now runs in exact double
                    // arithmetic with a SINGLE Math.Round per output. The old
                    // chain multiplied the FLOAT Ratio by the ROUNDED cy and
                    // TRUNCATED the product to int, so even a mathematically
                    // CONSTANT quantity could flip ±1 px per mouse-move step
                    // (the reported severe jitter on the edges that move -
                    // top / bottom / left: for a pure top / bottom crop the true
                    // window width is mathematically constant because videoH
                    // cancels out, yet trunc(cy × Ratio_float) wobbled with every
                    // step). cy and cx are each rounded exactly once from the
                    // unrounded double chain - source and window coordinates stay
                    // strictly consistent and no float ratio / truncation /
                    // rounded-cy feedback can wobble them
                    double newVideoHd = _dragStartCropH > 0
                        ? (double)_dragStartVideoH * videoH / _dragStartCropH
                        : videoH;

                    cy = (int)Math.Round(newVideoHd) + barStrip;
                    int srcW = CroppedRegion.Width;
                    cx = videoH > 0
                        ? (int)Math.Round(newVideoHd * ((double)srcW / videoH))
                        : (int)Math.Round(newVideoHd * Ratio);
                }

                // 2026-12-07 tiny-crop floor clamp: when the drag-start
                // magnification is < 1 (the desktop PiP starts at 25% of
                // the screen, or the user shrank the window first) the
                // computed window can fall below the WPF minimum-tracking
                // size - the native SetWindowPos would clamp there while
                // the fields recorded the computed size, and the
                // field/native mismatch is exactly what made previously
                // cropped regions / stale video bleed over the window.
                // Flooring cy / cx at MinWindowSize keeps fields and
                // native identical by construction (the only drags this
                // touches are the degenerate sub-24 px extremes) and the
                // anchored x / y below stay consistent with the clamped
                // size; the magnification-preserving chain above is
                // untouched for every non-degenerate crop
                if (cy < MinWindowSize + barStrip)
                    cy = MinWindowSize + barStrip;
                if (cx < MinWindowSize)
                    cx = MinWindowSize;

                // 2026-12-07 strict opposite-edge anchoring: the edge that
                // must NOT move (right edge for a left-edge drag, bottom
                // edge for a top-edge drag) is the ABSOLUTE drag-start
                // anchor, and x / y are derived from the FINAL
                // (post-clamp / post-floor) cx / cy through it -
                // anchorRight - cx / anchorBottom - cy - so the fixed
                // opposite edge can never drift ±1 px from a rounded or
                // clamped size, whatever the drag direction / corner
                int anchorRight = _dragStartRect.Right;
                int anchorBottom = _dragStartRect.Bottom;
                x = hasLeft ? anchorRight - cx : _dragStartRect.Left;
                y = hasTop ? anchorBottom - cy : _dragStartRect.Top;
            }
            else
            {
                float ratio = Ratio;
                int minVideoH = MinSize;
                if (ratio > 0 && ratio < 1)
                    minVideoH = (int)Math.Ceiling(MinSize / ratio);

                int videoH;
                if (direction == ResizeDirection.TopRight && NativeMethods.GetCursorPos(out var cursorPos))
                {
                    // Top-right corner drag (the WMSZ_TOPRIGHT case): the
                    // anchor-jitter fix. The drag-start Left / Bottom edges
                    // are the only anchors and stay fully fixed; the height
                    // is derived ONCE from the absolute cursor position
                    // (grab-relative vertical movement drives the height -
                    // the standard rule of this app) instead of the
                    // accumulated thumb deltas, so the anchor math can
                    // never feed back into itself and oscillate. The shared
                    // tail below then sets Right = anchorLeft + width and
                    // Top = anchorBottom - height in a single pass
                    videoH = _dragStartRect.Height - barStrip + (_dragStartCursorY - (int)cursorPos.Y);
                    if (videoH < minVideoH)
                        videoH = minVideoH;
                }
                else if (!hasTop && !hasBottom)
                {
                    // pure left / right edge drag: the horizontal delta drives the
                    // width and the height follows with the same aspect ratio;
                    // the opposite edge and the top edge stay anchored
                    int newVideoW = _dragStartRect.Width + (hasRight ? dxPhys : -dxPhys);
                    if (newVideoW < MinSize)
                        newVideoW = MinSize;
                    videoH = ratio > 0 ? (int)Math.Round(newVideoW / ratio) : newVideoW;
                    if (videoH < minVideoH)
                        videoH = minVideoH;
                }
                else
                {
                    // top / bottom edge and corner drags: the vertical delta drives
                    // the height and the width follows (existing behaviour)
                    videoH = _dragStartRect.Height - barStrip + (hasBottom ? dyPhys : -dyPhys);
                    if (videoH < minVideoH)
                        videoH = minVideoH;
                }

                cy = videoH + barStrip;
                // width through the same formula as DragHook (cx = (cy - topBar) * Ratio)
                // so the window never fights the hook
                cx = (int)(videoH * ratio);
                x = hasLeft ? _dragStartRect.Right - cx : _dragStartRect.Left;
                y = hasTop ? _dragStartRect.Bottom - cy : _dragStartRect.Top;
            }

            // 2026-12-07 crop / resize drag jitter fix: the atomic per-step
            // application. A bare SetWindowPos + UpdateDwmThumbnail tail let
            // three competing updates race every mouse move: (1) the
            // SetWindowPos WM_WINDOWPOSCHANGED pushed the new rect through
            // the TwoWay Left / Top / Width / Height bindings into their
            // setters, and every setter re-pushed DWM thumbnail properties -
            // mixing FRESH crop offsets with STALE _width / _height until
            // the Width / Height bindings landed; those intermediate
            // rcDestination frames were the visible jitter. (2) Every
            // setter's RaisePropertyChanged bounced truncated int values back
            // to the window, and the native re-application re-fired
            // WM_WINDOWPOSCHANGING (double-fire / re-entry; the edges that
            // MOVE - top / left - jittered the most, size-only edges the
            // least). (3) DragHook rewrote cx on every WM_WINDOWPOSCHANGING
            // (redundant with the formula above, one extra native round-trip
            // per step). The fix pattern (identical to the proven
            // ApplyGeometryCore (maximize) path): mute the aspect hook for
            // the duration of the call, land position and size in a single
            // SetWindowPos (SWP_NOZORDER | SWP_NOACTIVATE ... via
            // SetWindowPosFlags), direct-write the geometry fields with the
            // exact same values (authoritative and fresh - no waiting for
            // binding push-back), and push the thumbnail exactly once with
            // final crop + final size in the same UI-thread step:
            // intermediate frames are never composited, anchored edges stay
            // pixel-locked and only the dragged edge closes (curtain motion)
            //
            // 2026-12-07 revision (throttle + restored same-frame flush):
            // the Build 52 per-step DwmFlush() removal fixed the 1000 Hz
            // mouse congestion but let SetWindowPos (x / y / cx / cy) and
            // DwmUpdateThumbnailProperties (rcSource / rcDestination) land
            // on DIFFERENT DWM composition frames again - the 1-frame
            // mismatch vibrated the edges whose position AND source move
            // together (left / top / bottom crops). DwmFlush() now runs at
            // the end of every APPLIED crop step, gated by the 7 ms
            // coalescing throttle in UpdateResizeDrag: at most ~143
            // flushes per second even with a 1000 Hz mouse (no pump
            // congestion, no afterimage backlog), while the window rect
            // and the re-aimed video are composed in the SAME frame.
            // Crop drag steps also carry SWP_NOCOPYBITS: the default
            // SetWindowPos behaviour copies the stale client-area bitmap
            // into the new rect while the window shrinks / moves, leaving
            // an afterimage of the old video along the cropped edge -
            // NOCOPYBITS blocks that copy. Normal resize keeps the plain
            // flags and its exact protected behavior (never throttled,
            // never flushed)
            uint posFlags = _dragIsCrop ? CropDragSetWindowPosFlags : SetWindowPosFlags;

            _renderSizeEventDisabled = true;
            try
            {
                NativeMethods.SetWindowPos(_targetHandle, IntPtr.Zero, x, y, cx, cy, posFlags);
            }
            finally
            {
                _renderSizeEventDisabled = false;
            }

            _left = x;
            _top = y;
            _width = cx;
            _height = cy;

            UpdateDwmThumbnail();

            // 2026-12-07 drag content step (Build 60): the window FRAME
            // (the SetWindowPos above) shrinks / moves / grows on every
            // applied step of BOTH drag kinds, so the desktop-source
            // CONTENT follows through TWO per-step notifications:
            // (1) crop drags re-aim the registered thumbnails through
            // SyncVdThumbnails' fast path (visibility + rcSource /
            // rcDestination from the current selection; no re-enumeration
            // / Z-order rebuild mid-drag - those belong to the
            // EndResizeDrag completion syncs). Normal resizes keep their
            // existing per-step funnel: UpdateDwmThumbnail's signature
            // gate passes on the size change and runs the full sync. The
            // thumbnail mapping reads the LIVE geometry fields directly
            // (winW / winH / winTop recomputed from _width / _height on
            // every sync), so normal windows always tracked the frame in
            // every drag kind.
            // (2) the VideoAreaHeight re-raise keeps the base Image's
            // bottom-anchored box (Height = VideoAreaHeight binding)
            // tracking the window on EVERY applied step of BOTH drag
            // kinds. The base image carries the desktop background / icon
            // layer - Progman itself is NEVER a thumbnail (RecordWindows
            // excludes the shell window), the wallpaper and icons are the
            // composer's still snapshot - and an XAML binding only
            // updates on notification: without this raise the Image box
            // kept the drag-start height while the window grew / shrank
            // natively, so the image stayed small at its anchored edge
            // with the bare window background exposed along the grown
            // margin - the reported "only the desktop background lags
            // behind while normal windows track, snapping clean on
            // release" gray-margin bug (EndResizeDrag's Task 24.3 raise
            // is exactly why the release looked correct). The geometry
            // setters stay drag-guarded, so this raise is the ONLY way the
            // box can follow. Paired with BaseImageStretch = Fill during
            // the drag (see BeginResizeDrag / EndResizeDrag) and, for crop
            // drags, the frozen base canvas + per-step Viewbox source rect
            // (Build 62 - UpdateBaseDragViewbox), the base covers the whole
            // live area with zero gray margin and zero slide
            if (_isDesktopSource)
            {
                if (_dragIsCrop)
                {
                    SyncVdThumbnails();
                    // Build 62: per-step Viewbox source rect (the slide /
                    // distortion fix - frozen sel0 canvas: current
                    // CroppedRegion rect -> Fill onto the live box)
                    UpdateBaseDragViewbox();
                }
                RaisePropertyChanged(nameof(VideoAreaHeight));
            }

            // same-frame composition gate (crop drags only): blocks until
            // DWM has composed the SetWindowPos + thumbnail updates queued
            // above, so the moving edge and the re-aimed video always land
            // on the SAME frame. Reached at most once per 7 ms thanks to
            // the UpdateResizeDrag throttle - the high-rate mouse pump
            // never congests
            if (_dragIsCrop)
                NativeMethods.DwmFlush();
        }

        /// <summary>
        /// Ends a resize / crop thumb drag (wired to the thumbs' DragCompleted
        // in the view): closes the drag-scoped setter suppression (binding
        // push-back to fields, per-setter thumbnail pushes and
        // RaisePropertyChanged bounces are all paused while _dragActive is
        // set - see ApplyResizeDrag) and normalizes once. Both drag kinds
        // already applied their final geometry and thumbnail state in the
        // last drag step (crop drags are REAL-TIME again as of 2026-12-07 -
        // the SetWindowRgn curtain-mask experiment was fully removed), so
        // the fields hold the exact values the last SetWindowPos landed on:
        // the single thumbnail re-push and the binding notifications cannot
        // move the window, they only re-align any truncated binding values
        /// </summary>
        public void EndResizeDrag()
        {
            if (!_dragActive)
                return;

            // 2026-12-07 unconditional final application (DragCompleted /
            // mouse release): the crop throttle may have SKIPPED the last
            // DragDelta step (intermediate-step coalescing), leaving
            // unapplied deltas in _dragAccumX/Y - apply the drag once more
            // while the drag state is still latched, so the release ALWAYS
            // lands on the exact latest mouse coordinates. ApplyResizeDrag
            // computes absolute geometry from the drag-start basis, so for a
            // normal (unthrottled) drag this re-applies the values the last
            // step already applied - a harmless geometry no-op
            ApplyResizeDrag();

            _dragActive = false;

            // 2026-12-07 (Build 60): back to the aspect-safe Uniform
            // projection the moment the drag ends - the completion syncs and
            // the Task 24.3 VideoAreaHeight raise below then publish the
            // final exact mapping
            RaisePropertyChanged(nameof(BaseImageStretch));

            // 2026-12-07 (Build 61): end the crop-drag base-canvas freeze
            // (identity matrix + resumed composer with one synchronous final
            // compose - see EndDesktopCropBaseDrag)
            EndDesktopCropBaseDrag();

            UpdateDwmThumbnail();
            // 2026-12-07 desktop-source crop commit: force ONE full
            // recorded-window sync the moment the drag ends. The
            // UpdateDwmThumbnail above runs through the signature gate,
            // which SKIPS when the last drag step already synced the final
            // state - and the 4 Hz poll was gated off during the drag - so
            // without this direct call the thumbnails could keep a stale
            // configuration (a window that left the cropped selection still
            // visible / mis-aimed: the reported Explorer-edge remnant).
            // SyncVdThumbnails re-derives every rcSource / rcDestination /
            // visibility from the FINAL crop offsets and window geometry,
            // including the Z-order rebuild for dead / departed windows.
            // Single-window PiPs are unaffected (SyncVdThumbnails returns
            // immediately on !_isDesktopSource; their UpdateDwmThumbnail
            // above has no gate and already pushed the final props)
            if (_isDesktopSource)
            {
                SyncVdThumbnails();

                // 2026-12-07 deferred re-sync (crop remnant hardening): the
                // synchronous force above runs the moment the final geometry
                // lands - the TwoWay Left / Top / Width / Height notifications
                // below can still re-flow the window and the bottom-anchored
                // base image afterwards. Schedule ONE more full
                // SyncVdThumbnails at Render priority (dispatcher queue, i.e.
                // after the current operation and the binding / layout pass):
                // a direct call that bypasses the UpdateDwmThumbnail
                // signature gate entirely, so no matter how fast the drag
                // was (throttle-skipped steps, instant release) every
                // thumbnail's visibility and rcSource / rcDestination are
                // re-derived from the FINAL crop rectangle once the geometry
                // has settled. Idempotent and cheap (N in-process DWM
                // property pushes); single-window PiPs skip it (the
                // _isDesktopSource gate - SyncVdThumbnails would return on
                // it anyway)
                Application.Current?.Dispatcher?.BeginInvoke(DispatcherPriority.Render, new Action(() =>
                {
                    if (_disposed)
                        return; // disposed before the queue ran: nothing left to re-sync
                    SyncVdThumbnails();
                }));
            }
            RaisePropertyChanged(nameof(Left));
            RaisePropertyChanged(nameof(Top));
            RaisePropertyChanged(nameof(Width));
            RaisePropertyChanged(nameof(Height));
            // Task 24.3 companion: the bottom-anchored capture image height
            // follows the window height - re-raise it once after the drag so
            // the base image re-flows with the final geometry
            RaisePropertyChanged(nameof(VideoAreaHeight));
        }

        /// <summary>
        /// 2026-12-07 (Build 61, reworked in Build 62) desktop-source
        /// crop-drag base-canvas freeze (the mid-drag slide / distortion
        /// fix): the composer's frame re-blits on its 33 ms dirty tick -
        /// during a fast crop drag that tick lags the live selection by up
        /// to a frame (and the DwmFlush-heavy drag steps stretch it
        /// further), so a plain Fill mapped a STALE frame into the
        /// shrinking window: the wallpaper / icons appeared to slide
        /// instead of being cropped in place (the reported left / right
        /// edge slide). Fix: at drag start the frame is converged to the
        /// drag-start selection ONCE (a synchronous re-blit from the
        /// EXISTING snapshot base - no screen capture, no lag source; the
        /// common case where the 33 ms tick already converged is free),
        /// the composer is then PAUSED for the whole drag (zero pixel
        /// work, zero WritePixels / lock contention mid-drag), and the
        /// base image's ImageBrush carries the mapping as a per-step
        /// Viewbox source rect (see UpdateBaseDragViewbox / BaseViewbox):
        /// only the CURRENT CroppedRegion rect of the frozen sel0 canvas
        /// is sampled onto the live video-area box - the background is
        /// cropped in place, pixel-locked, with no slide, no gray margin
        /// and no aspect distortion. The live DWM thumbnails keep
        /// re-aiming per step as before (Build 55 pipeline), and
        /// EndResizeDrag resumes the composer with one synchronous final
        /// compose (the release frame is exact, and the Stretch flips back
        /// to Uniform per Build 60). If no usable canvas exists the drag
        /// simply keeps the Build 60 behavior. Single-window PiPs never
        /// reach this path (the gate in BeginResizeDrag)
        /// </summary>
        private void BeginDesktopCropBaseDrag()
        {
            try
            {
                var composer = _fallbackComposer;
                if (composer == null)
                    return;

                if (!composer.PrepareFrameForDrag(CroppedRegion))
                    return; // no usable canvas: keep the unfrozen Fill behavior
                composer.PauseForDrag();

                _baseDragActive = true;
                UpdateBaseDragViewbox();
            }
            catch (Exception)
            {
                // the drag must never break: without a valid canvas the
                // Build 60 Fill behavior simply stays in place
                _baseDragActive = false;
            }
        }

        /// <summary>
        /// 2026-12-07 (Build 62): per-step Viewbox source-rect update during
        /// a desktop-source crop drag - the pure source-rect crop that
        /// replaces Build 61's matrix (the Fill-then-transform double
        /// resample distorted the icons on left / right crops). The frozen
        /// canvas covers the drag-start selection (sel0, physical px, 1:1
        /// with its pixels); the CURRENT selection (sel) inside it becomes
        /// a normalized rect of the canvas, bound to the ImageBrush
        /// Viewbox (ViewboxUnits=RelativeToBoundingBox, Stretch=Fill):
        ///   x = (sel.Left - sel0.Left) / sel0W,  y = (sel.Top - sel0.Top) / sel0H
        ///   w = sel.Width / sel0W,               h = sel.Height / sel0H
        /// The brush maps that rect onto the live video-area box in ONE
        /// resample - the exact source-rect -> dest-rect mapping the DWM
        /// thumbnails use (rcSource / rcDestination) - so the background is
        /// cropped in place with no slide and no gray margin. Every value
        /// is a double straight from the int crop fields (no rounding
        /// anywhere); outside the drag the method is a no-op (the flag)
        /// and the rect stays full-frame
        /// </summary>
        private void UpdateBaseDragViewbox()
        {
            if (!_baseDragActive)
                return;

            double sel0W = _dragStartCropW;
            double sel0H = _dragStartCropH;
            double selW = CroppedRegion.Width;
            double selH = CroppedRegion.Height;
            if (sel0W <= 0 || sel0H <= 0 || selW <= 0 || selH <= 0)
                return;

            var box = new System.Windows.Rect(
                (_cropLeft - _dragStartCropLeft) / sel0W,
                (_cropTop - _dragStartCropTop) / sel0H,
                selW / sel0W,
                selH / sel0H);
            if (box != _baseViewbox)
            {
                _baseViewbox = box;
                RaisePropertyChanged(nameof(BaseViewbox));
            }
        }

        /// <summary>
        /// 2026-12-07 (Build 61, reworked in Build 62): ends the crop-drag
        /// base-canvas freeze - resets the Viewbox to the full frame (the
        /// whole source becomes the visible rect again) and resumes the
        /// composer with ONE synchronous final compose, so the release
        /// frame is composed from the FINAL selection at zero lag (the
        /// FrameRecreated re-raise swaps the brush source to it) while the
        /// 33 ms dirty tick + the deferred Render-priority thumbnail syncs
        /// take over from there
        /// </summary>
        private void EndDesktopCropBaseDrag()
        {
            if (!_baseDragActive)
                return;

            _baseDragActive = false;
            _baseViewbox = new System.Windows.Rect(0, 0, 1, 1);
            RaisePropertyChanged(nameof(BaseViewbox));

            try
            {
                _fallbackComposer?.ResumeForDrag();
            }
            catch (Exception)
            {
                // the resume must never break the release: the 33 ms tick
                // re-composes on the next timer fire even if this fails
            }
        }

        /// <summary>
        /// Keeps a crop offset inside [0, maxTotal - otherOffset]
        /// </summary>
        private static int ClampCropOffset(int offset, int otherOffset, int maxTotal)
        {
            if (offset < 0)
                offset = 0;
            int max = maxTotal - otherOffset;
            if (max < 0)
                max = 0;
            return offset > max ? max : offset;
        }

        /// <summary>
        /// Resets the crop to the initial selected region (no crop) and restores
        /// the window rect captured when the first crop of the session started
        /// </summary>
        public void ResetCrop()
        {
            // 録画中は出力解像度を固定するためクロップリセットを無効化
            if (IsRecording)
                return;

            if (!IsCropActive && !_hasPreCropRect)
                return;

            _cropLeft = _cropTop = _cropRight = _cropBottom = 0;

            if (_hasPreCropRect && _targetHandle != IntPtr.Zero)
            {
                int barThen = _preCropBarVisible ? TopBarHeight : 0;
                int barNow = TopBarIsVisible ? TopBarHeight : 0;
                int videoH = _preCropRect.Height - barThen;
                int cy = videoH + barNow;
                int cx = (int)(videoH * Ratio);
                int x = _preCropRect.Left;
                int y = _preCropRect.Top + barThen - barNow;
                NativeMethods.SetWindowPos(_targetHandle, IntPtr.Zero, x, y, cx, cy, SetWindowPosFlags);
            }

            UpdateDwmThumbnail();
        }

        #endregion

        /// <inheritdoc />
        /// <summary>
        /// Tears the window down: removes the DragHook and stops the desktop
        /// capture completely (thread joined, DXGI / D3D stack released).
        /// Idempotent - every close path (X button, Alt+F4, right-click
        /// close, select-new-window) funnels through the window's Closing
        /// event into here
        /// </summary>
        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            _mlSource?.Cancel();

            // 録画中であれば必ず正常停止し、MP4 の moov atom 書き出し完了を待ってから終了する
            _videoRecorder.RecordingFailed -= OnVideoRecordingFailed;
            if (_videoRecorder.IsRecording || IsRecording)
            {
                _videoRecorder.StopRecording();
                _frameCaptureService.EndRecordingSession();
                IsRecording = false;
            }
            _videoRecorder.Dispose();

            // Task 24.7 teardown: stop the diagnostic VD poll timer and
            // dispose the always-on composite renderer (GDI caches and the
            // frozen snapshot released). The separation flag needs no
            // teardown any more - Enter/Exit are diagnostic-only now
            if (_vdPollTimer != null)
            {
                _vdPollTimer.Stop();
                _vdPollTimer.Tick -= VirtualDesktopPollTick;
                _vdPollTimer = null;
            }
            _fallbackComposer?.Dispose();
            _fallbackComposer = null;
            _vdTrackingActive = false;
            // Task 24.9: unregister every recorded-window DWM thumbnail so no
            // thumbnail outlives the PiP window (a stale registration would
            // keep DWM compositing into a destroyed destination). Teardown
            // must never throw
            foreach (var kv in _vdThumbHandles)
            {
                try { NativeMethods.DwmUnregisterThumbnail(kv.Value); }
                catch (Exception) { /* unregistering a dead handle may fail: harmless */ }
            }
            _vdThumbHandles.Clear();
            _vdThumbZOrder.Clear();
            _vdWindows.Clear();

            if (_barCollapseTimer != null)
            {
                _barCollapseTimer.Stop();
                _barCollapseTimer.Tick -= BarCollapseDebounceTick;
                _barCollapseTimer = null;
            }

            _frameCaptureService.Dispose();

            ((HwndSource)PresentationSource.FromVisual(ThisWindow()))?.RemoveHook(DragHook);
        }

        #region commands

        /// <summary>
        /// Executed when the window is loaded. Get handle of the window and call <see cref="InitDwmThumbnail"/> 
        /// </summary>
        private void LoadedCommandExecute()
        {
            ((HwndSource)PresentationSource.FromVisual(ThisWindow()))?.AddHook(DragHook);
            var windowsList = Application.Current.Windows.Cast<Window>();
            var thisWindow = windowsList.FirstOrDefault(x => x.DataContext == this);
            if (thisWindow != null)
                _targetHandle = new WindowInteropHelper(thisWindow).Handle;
            InitDwmThumbnail();
            ApplyCaptureExclusion();

            // desktop source mode: the creation-desktop window stack was
            // already recorded synchronously in InitDesktopPip (Task 24.2:
            // pure Win32 recording, no COM anywhere in the path). Starting
            // the cloaked watch is just a DispatcherTimer creation here - it
            // cannot block the window's startup or the capture pump
            if (_isDesktopSource)
            {
                StartVirtualDesktopPolling();
                // Task 24.9: register the recorded-window DWM thumbnails now
                // (the window handle exists => DwmRegisterThumbnail can bind
                // them). The poll then keeps cloak / alive / geometry in sync
                SyncVdThumbnails();
            }
        }

        /// <summary>
        /// Executed on click on close button. Close this window
        /// </summary>
        private void CloseCommandExecute()
        {
            MessengerInstance.Unregister<SelectedWindow>(this);
            RequestClose?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>
        /// Executed when the window is closing.
        /// </summary>
        private void ClosingCommandExecute()
        {
            Logger.Instance.Info("   |||||| Close PiPModeWindow ||||||   ");
            RecordingBorderSettingChanged -= OnRecordingBorderSettingChanged;
            Dispose();
        }

        /// <summary>
        /// 録画中の赤い枠線表示を切り替え、設定保存と起動中全 PiP への即時反映を行う
        /// </summary>
        public void ToggleShowRecordingBorder()
        {
            AppSettings.Instance.SetShowRecordingBorder(!AppSettings.Instance.ShowRecordingBorder);
            try { RecordingBorderSettingChanged?.Invoke(null, EventArgs.Empty); }
            catch (Exception) { }
        }

        private void OnRecordingBorderSettingChanged(object sender, EventArgs e)
        {
            RaisePropertyChanged(nameof(ShowRecordingBorder));
            RaisePropertyChanged(nameof(RecordingIndicatorVisibility));
            if (_isRecording)
            {
                if (_isDesktopSource)
                    SyncVdThumbnails();
                else
                    UpdateDwmThumbnail();
            }
        }

        /// <summary>
        /// Executed on click on the change-selected-window button / menu
        /// item: brings the launcher back to the front. An already-open
        /// launcher window is reused (un-minimize + Show + Activate + window
        /// list refresh) - always creating a new MainWindow used to split the
        /// launcher in two when one was still open; a new window is only
        /// created when none exists. Closes this PiP window afterwards
        /// </summary>
        private void ChangeSelectedWindowCommandExecute()
        {
            var mainWindow = Application.Current?.Windows.OfType<MainWindow>().FirstOrDefault();
            if (mainWindow == null)
            {
                mainWindow = new MainWindow();
                mainWindow.Show();
            }
            else
            {
                if (mainWindow.WindowState == WindowState.Minimized)
                    mainWindow.WindowState = WindowState.Normal;
                mainWindow.Show();
                mainWindow.Activate();
            }

            (mainWindow.DataContext as MainViewModel)?.RefreshWindowsCommand?.Execute(null);
            CloseCommandExecute();
        }

        /// <summary>
        /// Executed on click on the pin button. Toggles keeping the top bar
        /// always visible (ON) vs. visible only on mouse hover (OFF). Turning
        /// the pin ON also opens the bar right away when it is hidden and
        /// clears the permanently-hidden mode (the two bar modes are mutually
        /// exclusive)
        /// </summary>
        private void ToggleMenuPin()
        {
            IsMenuPinned = !IsMenuPinned;
            if (IsMenuPinned && IsMenuHidden)
                IsMenuHidden = false;
            if (IsMenuPinned && !TopBarIsVisible)
                ApplyBarVisibility(true);
        }

        /// <summary>
        /// Executed on click on the "always hide the top menu bar" menu item:
        /// toggles the permanently-hidden bar mode. Turning it ON is mutually
        /// exclusive with the pinned mode (unpins it) and collapses the bar
        /// right away when it is showing; turning it OFF goes back to the
        /// classic hover-only visibility
        /// </summary>
        private void ToggleMenuHidden()
        {
            IsMenuHidden = !IsMenuHidden;
            if (!IsMenuHidden)
                return;

            if (IsMenuPinned)
                IsMenuPinned = false;

            if (TopBarIsVisible)
                ApplyBarVisibility(false);
        }

        /// <summary>
        /// Executed on click on the "hover-only (standard)" menu item: SETS
        /// the standard hover-only bar mode (pinned OFF, permanently-hidden
        /// OFF). The three menu items are explicit mode selections, never
        /// toggles; the top-bar pin / hidden buttons keep their toggle
        /// behavior
        /// </summary>
        private void SetMenuHoverMode()
        {
            IsMenuPinned = false;
            IsMenuHidden = false;
        }

        /// <summary>
        /// Executed on click on the "always show the top menu bar" menu
        /// item: SETS the pinned mode (pinned ON, permanently-hidden OFF)
        /// and opens the bar right away when it is not showing
        /// </summary>
        private void SetMenuPinMode()
        {
            if (IsMenuHidden)
                IsMenuHidden = false;

            if (IsMenuPinned)
                return;

            IsMenuPinned = true;
            if (!TopBarIsVisible)
                ApplyBarVisibility(true);
        }

        /// <summary>
        /// Executed on click on the "always hide the top menu bar" menu
        /// item: SETS the permanently-hidden mode (hidden ON, pinned OFF)
        /// and collapses the bar right away when it is showing
        /// </summary>
        private void SetMenuHiddenMode()
        {
            if (IsMenuPinned)
                IsMenuPinned = false;

            if (IsMenuHidden)
                return;

            IsMenuHidden = true;
            if (TopBarIsVisible)
                ApplyBarVisibility(false);
        }

        /// <summary>
        /// Keeps the window top edge inside the work area of its monitor after
        /// an upward expansion shift: a window flush to the top edge (e.g. a
        /// maximized PiP) would otherwise push its top bar off-screen. The
        /// height still grows by the bar strip so the video keeps its aspect
        /// ratio; only the bottom edge dips (at most into the taskbar strip)
        /// </summary>
        private void ClampTopToWorkArea()
        {
            int clamped = ClampTopToWorkAreaValue(Top);
            if (clamped != Top)
                Top = clamped;
        }

        /// <summary>
        /// Clamps a candidate top edge into the work area of the monitor the
        /// window is on (same rule as <see cref="ClampTopToWorkArea"/>, but
        /// pure: the atomic bar path clamps BEFORE the single SetWindowPos
        /// call instead of writing the Top property)
        /// </summary>
        /// <param name="top">Candidate top edge</param>
        /// <returns>The top edge, never above the work area top</returns>
        private int ClampTopToWorkAreaValue(int top)
        {
            int workTop;
            try
            {
                workTop = _targetHandle != IntPtr.Zero
                    ? Screen.FromHandle(_targetHandle).WorkingArea.Top
                    : Screen.PrimaryScreen.WorkingArea.Top;
            }
            catch (Exception)
            {
                workTop = 0;
            }
            return top < workTop ? workTop : top;
        }

        /// <summary>
        /// (Task 24.9 - bar abolition) NO-OP. This method used to open /
        /// collapse the 30px top menu bar strip: it grew / shrunk the window
        /// height by the bar, moved the top edge, flipped _heightOffset and
        /// TopBarVisibility, and re-pushed the DWM thumbnail - all landed
        /// atomically in ONE SetWindowPos. The bar is GONE now (removed from
        /// the XAML; every operation moved to the right-click menu), so there
        /// is no bar strip to show or hide and the window geometry is
        /// permanently fixed at 100% video. Every former caller (hover enter /
        /// leave, the pin / hidden toggles, the three menu mode selections,
        /// the startup pin setting) still routes here and simply returns:
        /// TopBarVisibility stays at its initialization value (Hidden),
        /// TopBarIsVisible stays false and _heightOffset stays 0 - so every
        /// "TopBarIsVisible ? TopBarHeight : 0" expression across the resize /
        /// crop / maximize code keeps evaluating to 0 (the no-bar case) exactly
        /// as it did while the bar was hidden, and the video can never be
        /// squeezed by a bar appearing
        /// </summary>
        /// <param name="show">ignored - the parameter is kept so every existing caller compiles unchanged</param>
        private void ApplyBarVisibility(bool show)
        {
            // (Task 24.9 - bar abolition) intentionally empty: the top menu bar
            // no longer exists, so there is no window geometry change to perform
            // and no bar state (_heightOffset / TopBarVisibility) to flip. The
            // `show` parameter is kept (and ignored) so every existing caller -
            // hover enter / leave, the pin / hidden toggles, the three menu mode
            // selections, the startup pin setting - compiles and runs unchanged;
            // they all simply become inert. See the summary above for why this is
            // safe for the resize / crop / maximize paths (TopBarIsVisible stays
            // false, so their "TopBarIsVisible ? TopBarHeight : 0" terms stay 0)
        }

        /// <summary>
        /// Executed on click on the Topmost button. Toggles the window topmost
        /// state; the window Topmost property is bound to <see cref="IsTopmostEnabled"/>
        /// </summary>
        private void ToggleTopmost()
        {
            IsTopmostEnabled = !IsTopmostEnabled;
        }

        /// <summary>
        /// Executed on click on the minimize button (or menu item): sends the
        /// window to the taskbar; clicking its taskbar button restores it to
        /// the normal state at the same rect
        /// </summary>
        private void Minimize()
        {
            var win = ThisWindow();
            if (win != null)
                win.WindowState = WindowState.Minimized;
        }

        /// <summary>
        /// Applies a window geometry change atomically: ONE SetWindowPos call
        /// (SWP_NOZORDER | SWP_NOACTIVATE) lands position and size in the
        /// same frame, the VM geometry fields are synced to the exact same
        /// values and the DWM thumbnail destination is pushed ONCE with the
        /// final size - so neither an intermediate aspect-broken window frame
        /// nor a stretched thumbnail frame is ever rendered. The caller keeps
        /// _renderSizeEventDisabled set across the call so the aspect hook
        /// does not rewrite the rect in between
        /// </summary>
        /// <param name="x">New window left edge</param>
        /// <param name="y">New window top edge</param>
        /// <param name="cx">New window width</param>
        /// <param name="cy">New window height</param>
        private void ApplyGeometryAtomically(int x, int y, int cx, int cy)
        {
            // reentrancy guard (Task 24.1): the RaisePropertyChanged calls
            // below bounce into the TwoWay bindings and their native window
            // updates can bounce back into a geometry / bar path - a nested
            // entry must never re-run the atomic update (suspected startup
            // loop when the desktop PiP window opened)
            if (_isApplyingGeometry)
                return;
            _isApplyingGeometry = true;
            try
            {
                ApplyGeometryCore(x, y, cx, cy);
            }
            finally
            {
                _isApplyingGeometry = false;
            }
        }

        /// <summary>
        /// The actual atomic geometry update: ONE SetWindowPos + field sync +
        /// ONE thumbnail push + notifications. Guard-free - its only caller
        /// <see cref="ApplyGeometryAtomically"/> holds the reentrancy guard
        /// itself (Task 24.9: ApplyBarVisibility is now a no-op and no longer
        /// participates in any geometry update)
        /// </summary>
        /// <param name="x">New window left edge</param>
        /// <param name="y">New window top edge</param>
        /// <param name="cx">New window width</param>
        /// <param name="cy">New window height</param>
        private void ApplyGeometryCore(int x, int y, int cx, int cy)
        {
            NativeMethods.SetWindowPos(_targetHandle, IntPtr.Zero, x, y, cx, cy, MaximizeSetWindowPosFlags);

            // sync the VM geometry to the final rect (direct field writes:
            // the property setters would push the thumbnail once per
            // property, re-creating the intermediate frames)
            _left = x;
            _top = y;
            _width = cx;
            _height = cy;
            UpdateDwmThumbnail();

            RaisePropertyChanged(nameof(Left));
            RaisePropertyChanged(nameof(Top));
            RaisePropertyChanged(nameof(Width));
            RaisePropertyChanged(nameof(Height));
        }

        /// <summary>
        /// Toggles between the normal window rect and "maximized": the video is
        /// scaled up keeping its aspect ratio to fill the work area of the
        /// monitor the window is on (centered, top bar strip accounted for),
        /// and toggling again restores the exact rect captured before
        /// maximizing. Manual drags / resizes in between are allowed and do
        /// not change the restore target. Both directions apply the geometry
        /// atomically (single SetWindowPos call + thumbnail sync in the same
        /// frame - no intermediate aspect-broken size)
        /// </summary>
        private void ToggleMaximize()
        {
            var win = ThisWindow();
            if (win == null)
                return;

            if (_isMaximized)
            {
                // restore the rect captured before maximizing: position and
                // size land in ONE SetWindowPos call (atomic - no intermediate
                // aspect-broken frame) and the thumbnail is synced to the
                // exact same final geometry in the same frame
                _isMaximized = false;
                _renderSizeEventDisabled = true;
                ApplyGeometryAtomically(_restoreRect.Left, _restoreRect.Top, _restoreRect.Width, _restoreRect.Height);
                _renderSizeEventDisabled = false;
            }
            else
            {
                if (_targetHandle == IntPtr.Zero)
                    return;

                // capture the current rect as the restore target
                _restoreRect = new NativeStructs.Rect(Left, Top, Left + Width, Top + Height);
                _isMaximized = true;

                // the monitor the window is on (work area = screen minus
                // taskbar); the app is DPI-unaware, so the WinForms screen
                // bounds live in the same virtualized coordinate domain as
                // the window Left / Top / Width / Height properties
                Screen screen;
                try { screen = Screen.FromHandle(_targetHandle); }
                catch (Exception) { screen = null; }
                if (screen == null)
                    screen = Screen.PrimaryScreen;
                var work = screen.WorkingArea;

                int barStrip = TopBarIsVisible ? TopBarHeight : 0;
                int maxW = work.Width;
                int maxH = Math.Max(MinSize, work.Height - barStrip);

                // fit the video area into the work area keeping the aspect ratio
                float ratio = Ratio;
                int videoW, videoH;
                if (ratio > 0)
                {
                    videoH = maxH;
                    videoW = (int)(videoH * ratio);
                    if (videoW > maxW)
                    {
                        videoW = maxW;
                        videoH = (int)Math.Round((double)videoW / ratio);
                    }
                }
                else
                {
                    videoW = maxW;
                    videoH = maxH;
                }

                int cy = videoH + barStrip;
                // width through the same formula as DragHook (cx = (cy - topBar) * Ratio)
                // so the window never fights the hook
                int cx = ratio > 0 ? (int)((cy - barStrip) * ratio) : videoW;
                int x = work.Left + (work.Width - cx) / 2;
                int y = work.Top + (work.Height - cy) / 2;

                // ONE atomic SetWindowPos call for position + size (no
                // intermediate frame), thumbnail synced to the final geometry
                _renderSizeEventDisabled = true;
                ApplyGeometryAtomically(x, y, cx, cy);
                _renderSizeEventDisabled = false;
            }

            RaisePropertyChanged(nameof(IsMaximized));
            RaisePropertyChanged(nameof(MaximizeGlyph));
            RaisePropertyChanged(nameof(MaximizeTooltip));
        }

        /// <summary>
        /// Executed on click on the help button. Opens the operations help window
        /// (singleton: activating it again when already open just focuses it)
        /// </summary>
        private void ShowHelp()
        {
            if (_helpWindow != null)
            {
                _helpWindow.Activate();
                return;
            }
            _helpWindow = new HelpWindow { Owner = ThisWindow() };
            _helpWindow.Closed += (_, __) => _helpWindow = null;
            _helpWindow.Show();
        }

        /// <summary>
        /// 現在の PiP ソース（単一ウィンドウ / デスクトップ領域）から CroppedRegion 原寸のフレームを取得する
        /// </summary>
        private CapturedFrame CaptureCurrentFrame(NativeStructs.Rect? fixedRegion = null, byte[] reusableBuffer = null, bool isRecordingLoop = false)
        {
            var region = fixedRegion ?? CroppedRegion;
            if (region.Width <= 0 || region.Height <= 0)
                return null;

            if (_isDesktopSource)
            {
                return _frameCaptureService.CaptureDesktopRegion(region, OriginDesktopCaptureGate, reusableBuffer, isRecordingLoop);
            }

            if (_selectedWindow == null || _selectedWindow.WindowInfo == null || _selectedWindow.WindowInfo.Handle == IntPtr.Zero)
                return null;

            return _frameCaptureService.CaptureWindowRegion(_selectedWindow.WindowInfo.Handle, region, reusableBuffer, isRecordingLoop);
        }

        /// <summary>
        /// スクリーンショットを原寸で PNG 保存し、クリップボードへコピーする（録画中でも撮影可能）
        /// </summary>
        public void TakeScreenshot()
        {
            if (_disposed)
                return;

            var frame = CaptureCurrentFrame();
            if (frame == null)
            {
                Logger.Instance.Warn("スクリーンショット失敗: フレームを取得できませんでした。");
                System.Windows.MessageBox.Show(
                    Res("ErrorScreenshotFailed"),
                    Res("ErrorDialogTitle"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            var result = ScreenshotService.SaveAndCopy(frame);
            if (!result.Success)
            {
                System.Windows.MessageBox.Show(
                    Res("ErrorScreenshotFailed") + "\n" + result.ErrorMessage,
                    Res("ErrorDialogTitle"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            _lastSavedDirectory = System.IO.Path.GetDirectoryName(result.FilePath);
            ScreenshotFlashRequested?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>
        /// 録画の開始／停止をトグルする（Ctrl+R または右クリックメニュー）
        /// </summary>
        public void ToggleRecording()
        {
            if (_disposed)
                return;

            if (IsRecording || _videoRecorder.IsRecording)
            {
                StopRecording();
            }
            else
            {
                StartRecording();
            }
        }

        /// <summary>
        /// 現在の CroppedRegion 解像度で FFmpeg 録画を開始する（録画中はクロップ変更をロック）
        /// </summary>
        private void StartRecording()
        {
            var region = CroppedRegion;
            if (region.Width <= 0 || region.Height <= 0)
            {
                System.Windows.MessageBox.Show(
                    Res("ErrorRecordingStartFailed"),
                    Res("ErrorDialogTitle"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            // 録画開始時点で出力解像度・領域を固定し、WGC/DXGI 録画セッションを開始
            _recordingRegion = region;
            _frameCaptureService.BeginRecordingSession();
            var initialFrame = CaptureCurrentFrame(_recordingRegion);
            uint targetPid = (!IsDesktopSource && _selectedWindow?.WindowInfo != null)
                ? AudioDeviceHelper.GetProcessIdFromWindow(_selectedWindow.WindowInfo.Handle)
                : 0u;

            var result = _videoRecorder.StartRecording(
                _recordingRegion.Width,
                _recordingRegion.Height,
                reuseBuf => CaptureCurrentFrame(_recordingRegion, reuseBuf, isRecordingLoop: true),
                initialFrame,
                null,
                targetPid);

            if (!result.Success)
            {
                _frameCaptureService.EndRecordingSession();
                System.Windows.MessageBox.Show(
                    result.ErrorMessage ?? Res("ErrorRecordingStartFailed"),
                    Res("ErrorDialogTitle"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            _lastSavedDirectory = System.IO.Path.GetDirectoryName(result.OutputPath);
            IsRecording = true;
        }

        /// <summary>
        /// 録画を正常停止し、MP4 の書き出し完了後にクロップロックと赤枠インジケータを解除する
        /// </summary>
        private void StopRecording()
        {
            var result = _videoRecorder.StopRecording();
            _frameCaptureService.EndRecordingSession();
            IsRecording = false;

            if (!string.IsNullOrEmpty(result.OutputPath))
            {
                _lastSavedDirectory = System.IO.Path.GetDirectoryName(result.OutputPath);
            }

            if (!result.Success && !string.IsNullOrEmpty(result.ErrorMessage))
            {
                Logger.Instance.Warn("録画終了時に警告がありました: " + result.ErrorMessage);
            }
        }

        /// <summary>
        /// 録画中に FFmpeg が異常終了した場合のハンドラ
        /// </summary>
        private void OnVideoRecordingFailed(object sender, string errorMessage)
        {
            Application.Current?.Dispatcher?.BeginInvoke(new Action(() =>
            {
                if (_disposed)
                    return;

                _videoRecorder.StopRecording();
                _frameCaptureService.EndRecordingSession();
                IsRecording = false;
                System.Windows.MessageBox.Show(
                    Res("ErrorRecordingStartFailed") + "\n" + errorMessage,
                    Res("ErrorDialogTitle"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }));
        }

        /// <summary>
        /// 保存先フォルダをエクスプローラーで開く（直近の保存先があれば優先、なければスクショ保存先）
        /// </summary>
        public void OpenSaveFolder()
        {
            string dir = !string.IsNullOrWhiteSpace(_lastSavedDirectory)
                ? _lastSavedDirectory
                : AppSettings.Instance.GetEffectiveScreenshotDirectory();
            OpenFolderInExplorer(dir);
        }

        /// <summary>
        /// 録画データの保存先フォルダをエクスプローラーで開く
        /// </summary>
        public void OpenRecordingFolder()
        {
            OpenFolderInExplorer(AppSettings.Instance.GetEffectiveRecordingDirectory());
        }

        /// <summary>
        /// スクリーンショットの保存先フォルダをエクスプローラーで開く
        /// </summary>
        public void OpenScreenshotFolder()
        {
            OpenFolderInExplorer(AppSettings.Instance.GetEffectiveScreenshotDirectory());
        }

        private static void OpenFolderInExplorer(string dir)
        {
            try
            {
                System.IO.Directory.CreateDirectory(dir);
                System.Diagnostics.Process.Start("explorer.exe", "\"" + dir + "\"");
            }
            catch (Exception ex)
            {
                Logger.Instance.Warn("保存先フォルダを開けませんでした: " + ex.Message);
            }
        }

        /// <summary>
        /// 録画・キャプチャ設定ウィンドウを開く（既に開いていれば前面化）
        /// </summary>
        public void OpenRecordingSettings()
        {
            var existing = Application.Current?.Windows.OfType<RecordingSettingsWindow>().FirstOrDefault();
            if (existing != null)
            {
                existing.Activate();
                return;
            }

            var win = new RecordingSettingsWindow { Owner = ThisWindow() };
            win.Show();
        }

        /// <summary>
        /// Creates a frozen <see cref="SolidColorBrush"/> from a hex color string
        /// (frozen brushes are shareable and thread-safe)
        /// </summary>
        /// <param name="hex">Color in #AARRGGBB or #RRGGBB format</param>
        /// <returns>The frozen brush</returns>
        private static Brush FrozenBrush(string hex)
        {
            var brush = (Brush)new BrushConverter().ConvertFromString(hex);
            brush.Freeze();
            return brush;
        }

        /// <summary>
        /// Reads a string resource from the application; falls back to the key
        /// itself when the resource is not found (e.g. in test harnesses)
        /// </summary>
        /// <param name="key">Resource key</param>
        /// <returns>The resource string or the key</returns>
        private static string Res(string key)
        {
            return Application.Current?.TryFindResource(key) as string ?? key;
        }

        /// <summary>
        /// Executed on mouse enter. Opens the top bar right away (never in
        /// the permanently-hidden bar mode) and cancels a pending hover
        /// collapse (Task 24.3 debounce)
        /// </summary>
        /// <param name="e">Event arguments</param>
        private void MouseEnterCommandExecute(MouseEventArgs e)
        {
            // the cursor is back inside: cancel any pending collapse so the
            // bar never folds away while the pointer rests on the window
            if (_barCollapseTimer != null)
                _barCollapseTimer.Stop();

            // permanently-hidden bar mode: the bar never expands on hover
            if (IsMenuHidden)
                return;

            if (TopBarIsVisible)
                return;
            ApplyBarVisibility(true);
            e.Handled = true;
        }

        /// <summary>
        /// Executed on mouse leave. Schedules the top-bar collapse with a
        /// 200 ms debounce (Task 24.3): the bar folds away only if the
        /// cursor is STILL outside after the interval, so a single boundary
        /// crossing can no longer flap the bar open / closed. The old
        /// Thread.Sleep(50) on the UI thread (itself a stutter source) is
        /// gone - the wait happens on the dispatcher timer
        /// </summary>
        /// <param name="e">Event arguments</param>
        private void MouseLeaveCommandExecute(MouseEventArgs e)
        {
            // while the menu is pinned, the top bar stays open on mouse leave
            if (IsMenuPinned)
                return;

            if (_barCollapseTimer == null)
            {
                _barCollapseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
                _barCollapseTimer.Tick += BarCollapseDebounceTick;
            }
            _barCollapseTimer.Stop();
            _barCollapseTimer.Start();
            e.Handled = true;
        }

        /// <summary>
        /// Debounce tick (Task 24.3): fires 200 ms after the mouse left the
        /// window. Collapses the bar only when the cursor really is outside
        /// the window rect at that moment (a popup or the bar strip itself
        /// can produce spurious leave events)
        /// </summary>
        /// <param name="sender">Timer</param>
        /// <param name="e">Tick event args</param>
        private void BarCollapseDebounceTick(object sender, EventArgs e)
        {
            _barCollapseTimer.Stop();

            if (!TopBarIsVisible)
                return;

            NativeMethods.GetCursorPos(out var p);
            var r = new Rectangle(Convert.ToInt32(Left), Convert.ToInt32(Top), Convert.ToInt32(Width), Convert.ToInt32(Height));
            var pa = new Point(Convert.ToInt32(p.X), Convert.ToInt32(p.Y));

            if (r.Contains(pa))
                return; // the cursor came back inside: keep the bar open
            ApplyBarVisibility(false);
        }

        /// <summary>
        /// Executed on DPI change to handle multi-screen with different DPI
        /// </summary>
        private void DpiChangedCommandExecute()
        {
            DpiHelper.GetDpi(_targetHandle, out _dpiX, out _dpiY);
        }

        #endregion

    }

    /// <summary>
    /// Window edge / corner being dragged by a resize thumb.
    /// Used for the aspect ratio resize (normal mode) and the
    /// video region cropping (Alt held)
    /// </summary>
    public enum ResizeDirection
    {
        None,
        Top,
        Bottom,
        Left,
        Right,
        TopLeft,
        TopRight,
        BottomLeft,
        BottomRight
    }
}
