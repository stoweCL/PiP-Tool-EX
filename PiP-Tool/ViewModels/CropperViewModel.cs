using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using GalaSoft.MvvmLight;
using GalaSoft.MvvmLight.CommandWpf;
using PiP_Tool.DataModel;
using PiP_Tool.Interfaces;
using PiP_Tool.MachineLearning;
using PiP_Tool.MachineLearning.DataModel;
using PiP_Tool.Native;
using PiP_Tool.Shared;
using PiP_Tool.Views;

namespace PiP_Tool.ViewModels
{
    public class CropperViewModel : ViewModelBase, ICloseable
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

        public ICommand ClosingCommand { get; }
        public ICommand SelectEntireWindowCommand { get; }
        public ICommand SetWholeWindowModeCommand { get; }
        public ICommand SetRangeModeCommand { get; }
        public ICommand ConfirmPipCommand { get; }
        public ICommand CancelCommand { get; }
        public event EventHandler<EventArgs> RequestClose;

        /// <summary>
        /// Gets whether the cropper is in whole-window mode (any click confirms
        /// the entire client area); default is range mode (classic behavior)
        /// </summary>
        public bool IsWholeWindowMode { get; private set; }

        /// <summary>
        /// Gets whether this cropper targets the whole desktop (virtual screen)
        /// instead of a single window: the cropper window then covers the
        /// virtual screen and confirming launches a desktop-region PiP
        /// </summary>
        public bool IsDesktopTarget { get; private set; }

        /// <summary>
        /// Gets whether a desktop-target cropper was opened from the top big
        /// button (single-window routing: the window at the selection centre
        /// is PiP'd through the GPU DWM thumbnail path). false = opened from
        /// the bottom big button (forced screen-composite capture, exactly as
        /// seen on screen, never rerouted)
        /// </summary>
        public bool IsSingleWindowRouting { get; private set; }

        /// <summary>
        /// Gets the visibility of the whole-window / range mode switch buttons
        /// (collapsed for a desktop target where the modes do not apply)
        /// </summary>
        public Visibility ModeButtonsVisibility =>
            IsDesktopTarget ? Visibility.Collapsed : Visibility.Visible;

        /// <summary>
        /// Gets the visibility of the toolbar "select entire screen" button:
        /// VISIBLE for every desktop-target launch - both launcher big
        /// buttons (single-window routing and composite), where the selection
        /// can be expanded to 100% of the virtual screen - and COLLAPSED
        /// only for the single-window target opened from the launcher's
        /// window list (the "range" row button), which is limited to that
        /// one window. Refreshed by <see cref="RaiseModeProperties"/> when
        /// the desktop target initializes (the binding first evaluates while
        /// the window is shown, before InitDesktop runs)
        /// </summary>
        public Visibility SelectEntireButtonVisibility =>
            IsDesktopTarget ? Visibility.Visible : Visibility.Collapsed;

        /// <summary>
        /// Gets the label of the whole-window mode button (check-marked while active)
        /// </summary>
        public string WholeModeButtonText => IsWholeWindowMode
            ? Res("ModeCheckPrefix") + " " + Res("ModeWholeWindow")
            : Res("ModeWholeWindow");

        /// <summary>
        /// Gets the label of the range-mode button (check-marked while active)
        /// </summary>
        public string RangeModeButtonText => IsWholeWindowMode
            ? Res("ModeDragRange")
            : Res("ModeCheckPrefix") + " " + Res("ModeDragRange");

        /// <summary>
        /// Gets the label of the confirm button (depends on the current mode)
        /// </summary>
        public string ConfirmPipButtonText => IsWholeWindowMode ? Res("ConfirmWholeWindow") : Res("ConfirmRange");

        /// <summary>
        /// Gets the label of the cancel button
        /// </summary>
        public string CancelButtonText => Res("CancelOp");

        /// <summary>
        /// Gets the hint text shown at the bottom (depends on the mode)
        /// </summary>
        public string HintText => IsWholeWindowMode ? Res("CropperHintWholeMode") : Res("CropperHint");

        /// <summary>
        /// Gets the opacity of the whole-window mode button (ON = 1.0)
        /// </summary>
        public double WholeModeButtonOpacity => IsWholeWindowMode ? 1.0 : 0.5;

        /// <summary>
        /// Gets the foreground brush of the whole-window mode button
        /// </summary>
        public Brush WholeModeButtonForeground => IsWholeWindowMode ? _activeIconBrush : _inactiveIconBrush;

        /// <summary>
        /// Gets the opacity of the range-mode button (ON = 1.0)
        /// </summary>
        public double RangeModeButtonOpacity => IsWholeWindowMode ? 0.5 : 1.0;

        /// <summary>
        /// Gets the foreground brush of the range-mode button
        /// </summary>
        public Brush RangeModeButtonForeground => IsWholeWindowMode ? _inactiveIconBrush : _activeIconBrush;

        /// <summary>
        /// Gets the background brush of the whole-window mode button (accent fill when active)
        /// </summary>
        public Brush WholeModeButtonBackground => IsWholeWindowMode ? _modeActiveBrush : _modeInactiveBrush;

        /// <summary>
        /// Gets the border brush of the whole-window mode button
        /// </summary>
        public Brush WholeModeButtonBorderBrush => IsWholeWindowMode ? _modeActiveBorderBrush : _modeInactiveBorderBrush;

        /// <summary>
        /// Gets the background brush of the range-mode button (accent fill when active)
        /// </summary>
        public Brush RangeModeButtonBackground => IsWholeWindowMode ? _modeInactiveBrush : _modeActiveBrush;

        /// <summary>
        /// Gets the border brush of the range-mode button
        /// </summary>
        public Brush RangeModeButtonBorderBrush => IsWholeWindowMode ? _modeInactiveBorderBrush : _modeActiveBorderBrush;

        /// <summary>
        /// Gets the big mode status banner text (depends on the current mode)
        /// </summary>
        public string ModeStatusText => IsDesktopTarget
            ? (IsSingleWindowRouting ? Res("StatusBannerSingleWindow") : Res("StatusBannerComposite"))
            : (IsWholeWindowMode ? Res("StatusBannerWhole") : Res("StatusBannerRange"));

        /// <summary>
        /// Gets or sets the margin of the floating near-selection confirm bar
        /// (window coordinates; follows the selection while it moves/resizes)
        /// </summary>
        public Thickness NearBarMargin
        {
            get => _nearBarMargin;
            set
            {
                _nearBarMargin = value;
                RaisePropertyChanged();
            }
        }

        /// <summary>
        /// Gets or sets the visibility of the floating near-selection confirm bar
        /// </summary>
        public Visibility NearBarVisibility
        {
            get => _nearBarVisibility;
            set
            {
                _nearBarVisibility = value;
                RaisePropertyChanged();
            }
        }

        /// <summary>
        /// Gets the label of the near bar's confirm button: the whole-window
        /// confirm text while whole-window mode is active, the range confirm
        /// text otherwise
        /// </summary>
        public string NearConfirmText => IsWholeWindowMode ? Res("ConfirmWholeWindow") : Res("ConfirmRange");

        /// <summary>
        /// Gets the visibility of the whole-window highlight outline
        /// </summary>
        public Visibility WholeModeHighlightVisibility => IsWholeWindowMode ? Visibility.Visible : Visibility.Collapsed;

        /// <summary>
        /// Gets the visibility of the range-selection frame UI: the selection
        /// frame (border, the 8 resize thumbs, the drag-move area) plus the
        /// dimming overlays around it. VISIBLE in range mode; COLLAPSED in
        /// whole-window mode, where only the light highlight outline of the
        /// whole target area shows
        /// </summary>
        public Visibility RangeFrameUiVisibility =>
            IsWholeWindowMode ? Visibility.Collapsed : Visibility.Visible;

        /// <summary>
        /// Gets selected region
        /// </summary>
        public NativeStructs.Rect SelectedRegion => new NativeStructs.Rect(Left, Top, Width + Left, Top + Height);

        public const int DefaultPosition = 0;
        public bool RegionHasBeenModified => Top != DefaultPosition || Left != DefaultPosition ||
                                             Height != Constants.MinCropperSize || Width != Constants.MinCropperSize;

        /// <summary>
        /// Gets or sets top property of the window
        /// </summary>
        public int WindowTop
        {
            get => _windowTop;
            set
            {
                _windowTop = value;
                RaisePropertyChanged();
            }
        }
        /// <summary>
        /// Gets or sets left property of the window
        /// </summary>
        public int WindowLeft
        {
            get => _windowLeft;
            set
            {
                _windowLeft = value;
                RaisePropertyChanged();
            }
        }
        /// <summary>
        /// Gets or sets width property of the window
        /// </summary>
        public int WindowWidth
        {
            get => _windowWidth;
            set
            {
                _windowWidth = value;
                RaisePropertyChanged();
            }
        }
        /// <summary>
        /// Gets or sets height property of the window
        /// </summary>
        public int WindowHeight
        {
            get => _windowHeight;
            set
            {
                _windowHeight = value;
                RaisePropertyChanged();
            }
        }
        /// <summary>
        /// Gets or sets canvas margin (border of the window to crop)
        /// </summary>
        public Thickness CanvasMargin
        {
            get => _canvasMargin;
            set
            {
                _canvasMargin = value;
                RaisePropertyChanged();
            }
        }

        /// <summary>
        /// Gets or sets max height property of the region to crop
        /// </summary>
        public int MaxHeight
        {
            get => _maxHeight;
            set
            {
                _maxHeight = value;
                UpdateBottom();
                RaisePropertyChanged();
            }
        }
        /// <summary>
        /// Gets or sets max width property of the region to crop
        /// </summary>
        public int MaxWidth
        {
            get => _maxWidth;
            set
            {
                _maxWidth = value;
                UpdateRight();
                RaisePropertyChanged();
            }
        }
        /// <summary>
        /// Gets or sets min height property of the region to crop
        /// </summary>
        public int MinHeight
        {
            get => _minHeight;
            set
            {
                _minHeight = value;
                RaisePropertyChanged();
            }
        }
        /// <summary>
        /// Gets or sets min width property of the region to crop
        /// </summary>
        public int MinWidth
        {
            get => _minWidth;
            set
            {
                _minWidth = value;
                RaisePropertyChanged();
            }
        }

        /// <summary>
        /// Gets or sets height property of the region to crop
        /// </summary>
        public int Height
        {
            get => _height;
            set
            {
                _height = value;
                UpdateBottom();
                RaisePropertyChanged();
            }
        }
        /// <summary>
        /// Gets or sets width property of the region to crop
        /// </summary>
        public int Width
        {
            get => _width;
            set
            {
                _width = value;
                UpdateRight();
                RaisePropertyChanged();
            }
        }
        /// <summary>
        /// Gets or sets top property of the region to crop
        /// </summary>
        public int Top
        {
            get => _top;
            set
            {
                _top = value;
                UpdateBottom();
                RaisePropertyChanged();
            }
        }
        /// <summary>
        /// Gets or sets left property of the region to crop
        /// </summary>
        public int Left
        {
            get => _left;
            set
            {
                _left = value;
                UpdateRight();
                RaisePropertyChanged();
            }
        }
        /// <summary>
        /// Gets or sets bottom property of the region to crop
        /// Updated by <see cref="UpdateBottom"/>
        /// </summary>
        public int Bottom
        {
            get => _bottom;
            set
            {
                _bottom = value;
                RaisePropertyChanged();
            }
        }
        /// <summary>
        /// Gets or sets right property of the region to crop
        /// Updated by <see cref="UpdateRight"/>
        /// </summary>
        public int Right
        {
            get => _right;
            set
            {
                _right = value;
                RaisePropertyChanged();
            }
        }

        #endregion

        #region private

        private string _title;

        private int _windowTop;
        private int _windowLeft;
        private int _windowWidth;
        private int _windowHeight;
        private Thickness _canvasMargin;

        private int _maxHeight;
        private int _maxWidth;
        private int _minHeight;
        private int _minWidth;

        private int _height;
        private int _width;
        private int _top;
        private int _left;
        private int _bottom;
        private int _right;

        private NativeStructs.Rect _sizeRestriction;
        private WindowInfo _windowInfo;

        // desktop target (whole virtual screen) geometry
        private int _originX;
        private int _originY;
        private int _originW;
        private int _originH;

        // floating near-selection confirm bar: the XAML panel is auto-sized,
        // so the view reports its real laid out size (SetNearBarPanelSize);
        // the defaults below are only used before the first layout pass
        private int _nearBarWidth = 360;
        private int _nearBarHeight = 54;
        private const int NearBarGap = 10;
        private const int NearBarEdgeMargin = 8;

        /// <summary>
        /// Bottom edge of the top toolbar band in the cropper window (8px top
        /// margin + 40px buttons + 12px border padding + 6px slack): the
        /// whole-window confirm bar is kept clear of it
        /// </summary>
        private const int TopToolbarBandBottom = 66;

        // initial selection: a small centered frame instead of the full area
        private const double InitialCropPercent = 0.375;
        private const int InitialCropMinWidth = 240;
        private const int InitialCropMinHeight = 160;

        private Thickness _nearBarMargin;
        private Visibility _nearBarVisibility = Visibility.Collapsed;

        private static readonly Brush _activeIconBrush = FrozenBrush("#FFFFFFFF");
        private static readonly Brush _inactiveIconBrush = FrozenBrush("#FF8A8A8A");

        // mode button state brushes (accent fill / dark gray)
        private static readonly Brush _modeActiveBrush = FrozenBrush("#FF0078D4");
        private static readonly Brush _modeInactiveBrush = FrozenBrush("#FF3A3A3E");
        private static readonly Brush _modeActiveBorderBrush = FrozenBrush("#FF79C7FF");
        private static readonly Brush _modeInactiveBorderBrush = FrozenBrush("#FF55555A");

        private CancellationTokenSource _mlSource;
        private CancellationToken _mlToken;

        #endregion

        /// <inheritdoc />
        /// <summary>
        /// Constructor
        /// </summary>
        public CropperViewModel()
        {
            Logger.Instance.Info("   ====== CropperWindow ======   ");

            ClosingCommand = new RelayCommand(ClosingCommandExecute);
            SelectEntireWindowCommand = new RelayCommand(SelectEntireWindow);
            SetWholeWindowModeCommand = new RelayCommand(SetWholeWindowMode);
            SetRangeModeCommand = new RelayCommand(SetRangeMode);
            ConfirmPipCommand = new RelayCommand(ConfirmPip);
            CancelCommand = new RelayCommand(CancelExecute);
            MessengerInstance.Register<WindowInfo>(this, Init);
            MessengerInstance.Register<Action<NativeStructs.Rect>>(this, StartPip);
        }

        /// <summary>
        /// Initializes the cropper for a desktop target: the cropper window
        /// covers the whole virtual screen (multi-monitor aware).
        /// singleWindowRouting selects the confirm behavior told by the big
        /// button that opened this screen: true (top button) PiPs only the
        /// single window at the selection centre through the GPU DWM
        /// thumbnail path; false (bottom button) always captures the screen
        /// composite exactly as seen (multi-window / overlap included)
        /// </summary>
        /// <param name="singleWindowRouting">true = single-window button, false = composite button</param>
        public void InitDesktop(bool singleWindowRouting)
        {
            MessengerInstance.Unregister<WindowInfo>(this);
            MessengerInstance.Unregister<Action<NativeStructs.Rect>>(this);
            _windowInfo = null;
            IsDesktopTarget = true;
            IsSingleWindowRouting = singleWindowRouting;

            _originX = NativeMethods.GetSystemMetrics(NativeMethods.SM_XVIRTUALSCREEN);
            _originY = NativeMethods.GetSystemMetrics(NativeMethods.SM_YVIRTUALSCREEN);
            _originW = NativeMethods.GetSystemMetrics(NativeMethods.SM_CXVIRTUALSCREEN);
            _originH = NativeMethods.GetSystemMetrics(NativeMethods.SM_CYVIRTUALSCREEN);

            Title = Res("DesktopPipTitle") + Res("TitleSuffixCropper");

            WindowTop = _originY;
            WindowLeft = _originX;
            WindowWidth = _originW;
            WindowHeight = _originH;
            CanvasMargin = new Thickness(0);

            MaxHeight = _originH;
            MaxWidth = _originW;
            MinHeight = Constants.MinCropperSize;
            MinWidth = Constants.MinCropperSize;

            InitCenteredSelection();

            SetAsForegroundWindow();
            RaiseModeProperties();
        }

        /// <summary>
        /// Places the initial selection as a small centered frame inside the
        /// target area (about <see cref="InitialCropPercent"/> of it, never
        /// below <see cref="InitialCropMinWidth"/> x <see cref="InitialCropMinHeight"/>
        /// and never larger than the target itself)
        /// </summary>
        private void InitCenteredSelection()
        {
            int w = (int)(MaxWidth * InitialCropPercent);
            int h = (int)(MaxHeight * InitialCropPercent);
            w = Math.Max(w, Math.Min(InitialCropMinWidth, MaxWidth));
            h = Math.Max(h, Math.Min(InitialCropMinHeight, MaxHeight));
            w = Math.Max(w, MinWidth);
            h = Math.Max(h, MinHeight);
            w = Math.Min(w, MaxWidth);
            h = Math.Min(h, MaxHeight);

            Left = (MaxWidth - w) / 2;
            Top = (MaxHeight - h) / 2;
            Width = w;
            Height = h;
        }

        /// <summary>
        /// Called from <see cref="MainViewModel"/> to init window to crop
        /// </summary>
        /// <param name="windowInfo">data of the window to crop</param>
        private void Init(WindowInfo windowInfo)
        {
            MessengerInstance.Unregister<WindowInfo>(this);
            _windowInfo = windowInfo;
            if (windowInfo == null)
            {
                Logger.Instance.Error("Can't Init cropper");
                ClosingCommandExecute();
                RequestClose?.Invoke(this, EventArgs.Empty);
                return;
            }

            Logger.Instance.Info("Init cropper : " + windowInfo.Title);

            Title = windowInfo.Title + Res("TitleSuffixCropper");

            _windowInfo.SetAsForegroundWindow();
            _sizeRestriction = _windowInfo.Rect - _windowInfo.Border;

            WindowTop = _windowInfo.Position.Y;
            WindowLeft = _windowInfo.Position.X;
            WindowWidth = _windowInfo.Rect.Width;
            WindowHeight = _windowInfo.Rect.Height;
            CanvasMargin = new Thickness(_windowInfo.Border.Left, _windowInfo.Border.Top, _windowInfo.Border.Right, _windowInfo.Border.Bottom);

            MaxHeight = _sizeRestriction.Height;
            MaxWidth = _sizeRestriction.Width;
            MinHeight = Constants.MinCropperSize;
            MinWidth = Constants.MinCropperSize;

            InitCenteredSelection();

            SetAsForegroundWindow();

            _mlSource = new CancellationTokenSource();
            _mlToken = _mlSource.Token;
            Task.Run(() =>
            {
                MachineLearningService.Instance.PredictAsync(
                    _windowInfo.Program,
                    _windowInfo.Title,
                    _windowInfo.RectNoBorder.Y,
                    _windowInfo.RectNoBorder.X,
                    _windowInfo.RectNoBorder.Height,
                    _windowInfo.RectNoBorder.Width).ContinueWith(SetRegion, _mlToken);
            }, _mlToken);
        }

        /// <summary>
        /// Set region to crop
        /// </summary>
        /// <param name="obj">Prediction result</param>
        private void SetRegion(Task<RegionPrediction> obj)
        {
            if (RegionHasBeenModified)
                return;

            Top = (int)(obj.Result.Top / _windowInfo.DpiY);
            Left = (int)(obj.Result.Left / _windowInfo.DpiX);
            Height = (int)(obj.Result.Height / _windowInfo.DpiY);
            Width = (int)(obj.Result.Width / _windowInfo.DpiX);

            if (Width + Left > WindowWidth)
                Width = WindowWidth - Left;

            if (Height + Top > WindowHeight)
                Height = WindowHeight - Top;

            if (Height < Constants.MinCropperSize)
                Height = Constants.MinCropperSize;

            if (Width < Constants.MinCropperSize)
                Width = Constants.MinCropperSize;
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
        /// Set this window as foreground window
        /// </summary>
        public void SetAsForegroundWindow()
        {
            var thisWindow = ThisWindow();
            if (thisWindow == null)
                return;
            thisWindow.Show();
            thisWindow.Activate();
            thisWindow.Topmost = true;
            thisWindow.Topmost = false;
            thisWindow.Focus();
            var handle = new WindowInteropHelper(thisWindow).Handle;
            NativeMethods.SetForegroundWindow(handle);
        }

        /// <summary>
        /// Called by <see cref="Height"/> or <see cref="Top"/> to update <see cref="Bottom"/>
        /// </summary>
        private void UpdateBottom()
        {
            Bottom = MaxHeight - (Top + Height);
            UpdateNearBar();
        }

        /// <summary>
        /// Called by <see cref="Width"/> or <see cref="Left"/> to update <see cref="Right"/>
        /// </summary>
        private void UpdateRight()
        {
            Right = MaxWidth - (Left + Width);
            UpdateNearBar();
        }

        /// <summary>
        /// Keeps the floating confirm bar next to the selection: right below
        /// its bottom-right corner, flipped above it near the window bottom,
        /// clamped into the window bounds. In whole-window mode the bar uses
        /// the same "outside the frame first" philosophy as a staged
        /// fallback (below the frame, then above the frame, then inside the
        /// frame's top-right corner clamped clear of the top toolbar band);
        /// its confirm button reads the whole-window confirm text
        /// </summary>
        private void UpdateNearBar()
        {
            if (MaxWidth <= 0 || MaxHeight <= 0)
            {
                NearBarVisibility = Visibility.Collapsed;
                return;
            }

            double x, y;
            if (IsWholeWindowMode)
            {
                // whole-window mode: the target frame is the entire client
                // area and the cropper window covers exactly that area, so
                // positions strictly outside the frame fall outside the
                // window and cannot be painted. The cascade therefore keeps
                // the range-mode "outside the frame first" philosophy but
                // measures each stage against the paintable window area:
                //   1. below the frame, right-aligned - while it still fits
                //      inside the window (e.g. while the window is laid out
                //      or resized around the frame)
                //   2. above the frame, right-aligned - when there is room
                //      above the frame that also clears the top toolbar band
                //   3. inside the frame's top-right corner, clamped clear of
                //      the top toolbar band (the usual outcome here, since
                //      the frame fills the window)
                double frameTop = CanvasMargin.Top;
                double frameBottom = WindowHeight - CanvasMargin.Bottom;
                double frameRight = WindowWidth - CanvasMargin.Right;

                y = frameBottom + NearBarGap; // stage 1: below the frame
                if (y + _nearBarHeight > WindowHeight - NearBarEdgeMargin)
                {
                    y = frameTop - _nearBarHeight - NearBarGap; // stage 2: above the frame
                    if (y < TopToolbarBandBottom)
                        // stage 3: inside the top-right corner, clamped clear
                        // of the top toolbar band
                        y = Math.Max(frameTop + NearBarEdgeMargin, TopToolbarBandBottom + NearBarGap);
                }

                x = frameRight - _nearBarWidth; // right-aligned to the frame
            }
            else
            {
                // canvas coordinates -> window coordinates (the canvas is inset by
                // the window border margin)
                double selRight = CanvasMargin.Left + Left + Width;
                double selBottom = CanvasMargin.Top + Top + Height;

                x = selRight - _nearBarWidth;
                y = selBottom + NearBarGap;
                if (y + _nearBarHeight > WindowHeight - NearBarEdgeMargin)
                    y = CanvasMargin.Top + Top - _nearBarHeight - NearBarGap;
            }

            x = Clamp(x, NearBarEdgeMargin, Math.Max(NearBarEdgeMargin, WindowWidth - _nearBarWidth - NearBarEdgeMargin));
            y = Clamp(y, NearBarEdgeMargin, Math.Max(NearBarEdgeMargin, WindowHeight - _nearBarHeight - NearBarEdgeMargin));

            NearBarMargin = new Thickness(Math.Round(x), Math.Round(y), 0, 0);
            NearBarVisibility = Visibility.Visible;
        }

        /// <summary>
        /// Called by the view when the floating confirm panel has been laid
        /// out (it is auto-sized to its content): recomputes the placement
        /// with the real panel size so the bar hugs the selection's
        /// bottom-right corner exactly, with no dead space
        /// </summary>
        /// <param name="width">The panel's measured width (px)</param>
        /// <param name="height">The panel's measured height (px)</param>
        public void SetNearBarPanelSize(double width, double height)
        {
            int w = (int)Math.Round(width);
            int h = (int)Math.Round(height);
            if (w <= 0 || h <= 0)
                return;
            if (w == _nearBarWidth && h == _nearBarHeight)
                return;
            _nearBarWidth = w;
            _nearBarHeight = h;
            UpdateNearBar();
        }

        /// <summary>
        /// Clamps a value into [min, max]
        /// </summary>
        private static double Clamp(double v, double min, double max)
        {
            return v < min ? min : (v > max ? max : v);
        }

        /// <summary>
        /// Called from <see cref="MainViewModel"/> to get cropped region and start PiP mode
        /// </summary>
        /// <param name="cb">Callback with cropped region</param>
        private void StartPip(Action<NativeStructs.Rect> cb)
        {
            MessengerInstance.Unregister<Action<NativeStructs.Rect>>(this);
            cb(SelectedRegion);
        }

        /// <summary>
        /// Selects the entire target area as the region to crop: the whole
        /// client area of the target window, or the whole virtual screen for a
        /// desktop target. Used by the toolbar "画面全体を選択" button, the
        /// "select entire window" context menu item and the whole-window-mode
        /// confirm
        /// </summary>
        public void SelectEntireWindow()
        {
            if (MaxWidth <= 0 || MaxHeight <= 0)
                return;

            Top = 0;
            Left = 0;
            Height = MaxHeight;
            Width = MaxWidth;
        }

        /// <summary>
        /// Gets whether a point in canvas coordinates (DIP) falls inside the
        /// selection rectangle
        /// </summary>
        /// <param name="point">Point in canvas coordinates</param>
        public bool IsPointInsideSelection(Point point)
        {
            return point.X >= Left && point.X <= Left + Width &&
                   point.Y >= Top && point.Y <= Top + Height;
        }

        /// <summary>
        /// Raises every property that depends on the current mode
        /// </summary>
        private void RaiseModeProperties()
        {
            RaisePropertyChanged(nameof(WholeModeButtonText));
            RaisePropertyChanged(nameof(RangeModeButtonText));
            RaisePropertyChanged(nameof(ConfirmPipButtonText));
            RaisePropertyChanged(nameof(NearConfirmText));
            RaisePropertyChanged(nameof(CancelButtonText));
            RaisePropertyChanged(nameof(HintText));
            RaisePropertyChanged(nameof(WholeModeButtonOpacity));
            RaisePropertyChanged(nameof(WholeModeButtonForeground));
            RaisePropertyChanged(nameof(RangeModeButtonOpacity));
            RaisePropertyChanged(nameof(RangeModeButtonForeground));
            RaisePropertyChanged(nameof(WholeModeButtonBackground));
            RaisePropertyChanged(nameof(WholeModeButtonBorderBrush));
            RaisePropertyChanged(nameof(RangeModeButtonBackground));
            RaisePropertyChanged(nameof(RangeModeButtonBorderBrush));
            RaisePropertyChanged(nameof(ModeStatusText));
            RaisePropertyChanged(nameof(WholeModeHighlightVisibility));
            RaisePropertyChanged(nameof(RangeFrameUiVisibility));
            RaisePropertyChanged(nameof(ModeButtonsVisibility));
            RaisePropertyChanged(nameof(SelectEntireButtonVisibility));
        }

        /// <summary>
        /// Switches the cropper to whole-window mode: any click (and the confirm
        /// button) selects the entire client area and starts PiP mode
        /// </summary>
        private void SetWholeWindowMode()
        {
            if (IsWholeWindowMode)
                return;
            IsWholeWindowMode = true;
            RaiseModeProperties();
            UpdateNearBar();
        }

        /// <summary>
        /// Switches the cropper back to range mode (classic drag behavior)
        /// </summary>
        private void SetRangeMode()
        {
            if (!IsWholeWindowMode)
                return;
            IsWholeWindowMode = false;
            RaiseModeProperties();
            UpdateNearBar();
        }

        /// <summary>
        /// Confirms the current selection and starts PiP mode by reusing the
        /// main bar's start-pip chain (messenger callback with the selected
        /// region). In whole-window mode the entire client area is selected first
        /// </summary>
        public void ConfirmPip()
        {
            if (IsDesktopTarget)
            {
                ConfirmDesktopPip();
                return;
            }

            if (IsWholeWindowMode)
                SelectEntireWindow();

            var mainWindow = Application.Current?.Windows.Cast<Window>()
                .FirstOrDefault(w => w.DataContext is MainViewModel);
            var mainVm = mainWindow?.DataContext as MainViewModel;
            if (mainVm?.StartPipCommand == null)
            {
                Logger.Instance.Warn("ConfirmPip: main window not found");
                return;
            }

            mainVm.StartPipCommand.Execute(null);
        }

        /// <summary>
        /// Desktop-target confirm: launches a PiP over the selected screen
        /// rectangle (virtual-screen origin offset applied), lets the launcher
        /// react to its settings and closes this cropper. Routing depends on
        /// the big button that opened this screen:
        /// - single-window (top): the frontmost window at the selection centre
        ///   is PiP'd through the GPU DWM thumbnail path (only that window's
        ///   content, 60 fps+, even under overlaps); when no window sits at
        ///   the centre the composite capture is used as a fallback
        /// - composite (bottom): the screen composite exactly as seen is
        ///   captured, never rerouted to a single window
        /// </summary>
        private void ConfirmDesktopPip()
        {
            var region = new NativeStructs.Rect(
                _originX + Left, _originY + Top,
                _originX + Left + Width, _originY + Top + Height);
            if (region.Width <= 0 || region.Height <= 0)
                return;

            var mainWindow = Application.Current?.Windows.Cast<Window>()
                .FirstOrDefault(w => w.DataContext is MainViewModel);
            var mainVm = mainWindow?.DataContext as MainViewModel;

            // top button: single-window routing through the DWM thumbnail
            // chain; StartPip closes this cropper the instant the PiP window
            // is up, so no extra closing is needed here
            if (IsSingleWindowRouting && mainVm != null)
            {
                var centre = new Point(
                    (region.Left + region.Right) / 2,
                    (region.Top + region.Bottom) / 2);
                var single = mainVm.FindFrontmostWindowAtScreenPoint(centre);

                if (single != null)
                {
                    // keep only the part of the selection that lies inside
                    // the target window's client area (the DWM source rect
                    // must not leave the window)
                    var client = single.RectNoBorder;
                    int left = Math.Max(region.Left, client.Left);
                    int top = Math.Max(region.Top, client.Top);
                    int right = Math.Min(region.Right, client.Right);
                    int bottom = Math.Min(region.Bottom, client.Bottom);

                    if (right > left && bottom > top)
                    {
                        Logger.Instance.Info("Desktop cropper: single-window PiP (DWM) : " + single.Title);
                        mainVm.StartWindowPip(single, new NativeStructs.Rect(
                            left - client.Left, top - client.Top,
                            right - client.Left, bottom - client.Top));
                        return;
                    }
                }

                Logger.Instance.Warn("ConfirmDesktopPip: no single window at the selection centre; composite fallback");
            }

            // composite capture (bottom button, or single-window fallback):
            // the screen exactly as seen, overlaps included
            Logger.Instance.Info("Desktop cropper: desktop PiP : " + region);
            var pip = new PiPModeWindow();
            if (pip.DataContext is PiPModeViewModel pipVm)
                pipVm.InitDesktopPip(region);
            pip.Show();

            // launcher startup settings: minimize / close exactly like a window PiP
            if (mainVm != null)
                mainVm.OnDesktopPipLaunched();
            else
                Logger.Instance.Warn("ConfirmDesktopPip: main window not found");

            ClosingCommandExecute();
            RequestClose?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>
        /// Cancels the selection (cancel button or Escape) and closes the cropper
        /// </summary>
        private void CancelExecute()
        {
            ClosingCommandExecute();
            RequestClose?.Invoke(this, EventArgs.Empty);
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

        #region commands

        /// <summary>
        /// Executed when the window is closing. Unregister messengers
        /// </summary>
        private void ClosingCommandExecute()
        {
            Logger.Instance.Info("   |||||| Close CropperWindow ||||||   ");
            _mlSource?.Cancel();
            MessengerInstance.Unregister<WindowInfo>(this);
            MessengerInstance.Unregister<Action<NativeStructs.Rect>>(this);
        }

        #endregion

    }
}
