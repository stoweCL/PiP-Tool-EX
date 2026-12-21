using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using GalaSoft.MvvmLight;
using GalaSoft.MvvmLight.CommandWpf;
using PiP_Tool.DataModel;
using PiP_Tool.Interfaces;
using PiP_Tool.Native;
using PiP_Tool.Shared;
using PiP_Tool.Views;

namespace PiP_Tool.ViewModels
{
    /// <summary>
    /// View model of the full-screen selection overlay opened from the main
    /// bar ("screen" button). It covers the whole virtual screen and offers
    /// two modes:
    /// - whole window mode: the hovered top-level window frame is highlighted,
    ///   a click (or the confirm button) turns its entire client area into a PiP
    /// - range mode: drag a rectangle; if all four corners fall inside the same
    ///   window the selection becomes a window-region PiP, otherwise it becomes
    ///   a live desktop-region PiP (BitBlt capture)
    /// All coordinates are in the virtualized screen domain (same as
    /// GetWindowRect / GetSystemMetrics), which the overlay window maps 1:1.
    /// </summary>
    public class ScreenCropperViewModel : ViewModelBase, ICloseable
    {

        #region public

        /// <summary>
        /// Minimum width / height (screen pixels) of a range selection
        /// </summary>
        public const int MinSelectionSize = 20;

        public event EventHandler<EventArgs> RequestClose;

        public ICommand SetWholeWindowModeCommand { get; }
        public ICommand SetRangeModeCommand { get; }
        public ICommand ConfirmCommand { get; }
        public ICommand CancelCommand { get; }
        public ICommand ClosingCommand { get; }
        public ICommand RedoSelectionCommand { get; }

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
        /// Gets whether the overlay is in whole-window selection mode
        /// </summary>
        public bool IsWholeWindowMode { get; private set; }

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
        public string ConfirmButtonText => IsWholeWindowMode ? Res("ConfirmWholeWindow") : Res("ConfirmRange");

        /// <summary>
        /// Gets the label of the cancel button
        /// </summary>
        public string CancelButtonText => Res("CancelOp");

        /// <summary>
        /// Gets the hint text shown at the bottom of the overlay (depends on the mode)
        /// </summary>
        public string HintText => IsWholeWindowMode ? Res("HintWholeMode") : Res("HintRangeMode");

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
        public string ModeStatusText => IsWholeWindowMode ? Res("StatusBannerWhole") : Res("StatusBannerRange");

        /// <summary>
        /// Gets the dim mask geometry: the full virtual screen with the pending
        /// selection cut out (spotlight), bound as the dim layer's Data
        /// </summary>
        public Geometry DimMaskGeometry
        {
            get => _dimMaskGeometry;
            private set
            {
                _dimMaskGeometry = value;
                RaisePropertyChanged();
            }
        }

        /// <summary>
        /// Gets or sets the margin of the floating near-selection confirm bar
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
        /// Gets the label of the near bar's confirm button (same action as the toolbar confirm)
        /// </summary>
        public string NearConfirmText => Res("ConfirmRange");

        /// <summary>
        /// Gets the label of the near bar's redo / cancel button
        /// </summary>
        public string NearRedoText => Res("RedoCancel");

        /// <summary>
        /// Gets or sets the margin of the hover highlight rectangle (screen
        /// coordinates mapped into overlay coordinates)
        /// </summary>
        public Thickness HoverMargin
        {
            get => _hoverMargin;
            set
            {
                _hoverMargin = value;
                RaisePropertyChanged();
            }
        }

        /// <summary>
        /// Gets or sets the visibility of the hover highlight rectangle
        /// (raises on change so the binding refreshes)
        /// </summary>
        public Visibility HoverHighlightVisibility
        {
            get => _hoverHighlightVisibility;
            private set
            {
                _hoverHighlightVisibility = value;
                RaisePropertyChanged();
            }
        }

        /// <summary>
        /// Gets or sets the margin of the range selection rectangle (overlay coordinates)
        /// </summary>
        public Thickness SelectionMargin
        {
            get => _selectionMargin;
            set
            {
                _selectionMargin = value;
                RaisePropertyChanged();
            }
        }

        /// <summary>
        /// Gets or sets the visibility of the range selection rectangle
        /// (raises on change so the binding refreshes)
        /// </summary>
        public Visibility SelectionVisibility
        {
            get => _selectionVisibility;
            private set
            {
                _selectionVisibility = value;
                RaisePropertyChanged();
            }
        }

        /// <summary>
        /// Gets or sets the status line text (hovered window / selection size / selection kind)
        /// </summary>
        public string StatusText
        {
            get => _statusText;
            set
            {
                _statusText = value;
                RaisePropertyChanged();
            }
        }

        /// <summary>
        /// Gets or sets the visibility of the status line
        /// (raises on change so the binding refreshes)
        /// </summary>
        public Visibility StatusVisibility
        {
            get => _statusVisibility;
            private set
            {
                _statusVisibility = value;
                RaisePropertyChanged();
            }
        }

        /// <summary>
        /// Gets whether the current range selection was classified as a desktop
        /// region (true) instead of a window region (false)
        /// </summary>
        public bool IsDesktopSelection { get; private set; }

        /// <summary>
        /// Gets whether a range selection is currently pending
        /// </summary>
        public bool HasSelection { get; private set; }

        /// <summary>
        /// Gets the pending range selection in screen coordinates, if any
        /// </summary>
        public NativeStructs.Rect? SelectedScreenRect => _selectionScreenRect;

        /// <summary>
        /// Gets the window the pending range selection belongs to (null for desktop selections)
        /// </summary>
        public WindowInfo SelectionWindow => _selectionWindow;

        #endregion

        #region private

        private const double ClickSlop = 4.0;

        private static readonly Brush _activeIconBrush = FrozenBrush("#FFFFFFFF");
        private static readonly Brush _inactiveIconBrush = FrozenBrush("#FF8A8A8A");

        // virtual screen geometry (virtualized screen domain)
        private int _originX;
        private int _originY;
        private int _originW;
        private int _originH;

        private int _windowTop;
        private int _windowLeft;
        private int _windowWidth;
        private int _windowHeight;

        private Thickness _hoverMargin = new Thickness();
        private Thickness _selectionMargin = new Thickness();
        private string _statusText = string.Empty;

        // visibility states (raise on change so bindings refresh)
        private Visibility _hoverHighlightVisibility = Visibility.Collapsed;
        private Visibility _selectionVisibility = Visibility.Collapsed;
        private Visibility _statusVisibility = Visibility.Collapsed;

        // dim mask geometry (full screen minus the pending selection)
        private Geometry _dimMaskGeometry;

        // floating near-selection confirm bar (estimated size for placement)
        private const double NearBarWidth = 360;
        private const double NearBarHeight = 54;
        private const double NearBarGap = 10;
        private const double NearBarEdgeMargin = 8;
        private Thickness _nearBarMargin = new Thickness();
        private Visibility _nearBarVisibility = Visibility.Collapsed;

        // mode button state brushes (accent fill / dark gray)
        private static readonly Brush _modeActiveBrush = FrozenBrush("#FF0078D4");
        private static readonly Brush _modeInactiveBrush = FrozenBrush("#FF3A3A3E");
        private static readonly Brush _modeActiveBorderBrush = FrozenBrush("#FF79C7FF");
        private static readonly Brush _modeInactiveBorderBrush = FrozenBrush("#FF55555A");

        // whole-window mode state
        private WindowInfo _hoverWindow;

        // range mode state (overlay coordinates)
        private bool _dragging;
        private System.Windows.Point _dragStart;
        private System.Windows.Point? _pressOverlay;
        private NativeStructs.Rect? _selRectOverlay;
        private NativeStructs.Rect? _selectionScreenRect;
        private WindowInfo _selectionWindow;

        #endregion

        /// <inheritdoc />
        /// <summary>
        /// Constructor: covers the whole virtual screen, starts in whole-window mode
        /// </summary>
        public ScreenCropperViewModel()
        {
            Logger.Instance.Info("   ====== ScreenCropperWindow ======   ");

            SetWholeWindowModeCommand = new RelayCommand(SetWholeWindowMode);
            SetRangeModeCommand = new RelayCommand(SetRangeMode);
            ConfirmCommand = new RelayCommand(ConfirmExecute);
            CancelCommand = new RelayCommand(CancelExecute);
            ClosingCommand = new RelayCommand(ClosingCommandExecute);
            RedoSelectionCommand = new RelayCommand(RedoSelection);

            _originX = NativeMethods.GetSystemMetrics(NativeMethods.SM_XVIRTUALSCREEN);
            _originY = NativeMethods.GetSystemMetrics(NativeMethods.SM_YVIRTUALSCREEN);
            _originW = NativeMethods.GetSystemMetrics(NativeMethods.SM_CXVIRTUALSCREEN);
            _originH = NativeMethods.GetSystemMetrics(NativeMethods.SM_CYVIRTUALSCREEN);

            WindowTop = _originY;
            WindowLeft = _originX;
            WindowWidth = _originW;
            WindowHeight = _originH;

            IsWholeWindowMode = true;
            HoverHighlightVisibility = Visibility.Collapsed;
            SelectionVisibility = Visibility.Collapsed;
            StatusVisibility = Visibility.Collapsed;
            RaiseDimGeometry();
            RaiseModeProperties();
        }

        #region public mouse / keyboard entry points (called by the view)

        /// <summary>
        /// Left button pressed on the overlay (not on the toolbar)
        /// </summary>
        /// <param name="p">Point in overlay coordinates</param>
        public void OnMouseDown(System.Windows.Point p)
        {
            if (IsWholeWindowMode)
                _pressOverlay = p;
            else
            {
                _dragging = true;
                _dragStart = p;
                _selRectOverlay = null;
                HasSelection = false;
            }
        }

        /// <summary>
        /// Mouse moved on the overlay (not on the toolbar)
        /// </summary>
        /// <param name="p">Point in overlay coordinates</param>
        public void OnMouseMove(System.Windows.Point p)
        {
            if (IsWholeWindowMode)
            {
                UpdateHover(ToScreenX(p), ToScreenY(p));
                return;
            }

            if (!_dragging)
                return;

            int x1 = (int)Math.Round(Math.Min(_dragStart.X, p.X));
            int y1 = (int)Math.Round(Math.Min(_dragStart.Y, p.Y));
            int x2 = (int)Math.Round(Math.Max(_dragStart.X, p.X));
            int y2 = (int)Math.Round(Math.Max(_dragStart.Y, p.Y));
            _selRectOverlay = new NativeStructs.Rect(x1, y1, x2, y2);
            SelectionMargin = new Thickness(x1, y1, Math.Max(0, _originW - x2), Math.Max(0, _originH - y2));

            if (!HasSelection)
            {
                HasSelection = true;
                SelectionVisibility = Visibility.Visible;
            }

            StatusText = (x2 - x1) + " x " + (y2 - y1);
            StatusVisibility = Visibility.Visible;

            RaiseDimGeometry();
            UpdateNearBar();
        }

        /// <summary>
        /// Left button released on the overlay (not on the toolbar)
        /// </summary>
        /// <param name="p">Point in overlay coordinates</param>
        public void OnMouseUp(System.Windows.Point p)
        {
            if (IsWholeWindowMode)
            {
                var press = _pressOverlay;
                _pressOverlay = null;
                if (press == null)
                    return;
                if (Math.Abs(p.X - press.Value.X) > ClickSlop || Math.Abs(p.Y - press.Value.Y) > ClickSlop)
                    return;
                if (_hoverWindow == null)
                    return;
                ConfirmExecute();
                return;
            }

            if (!_dragging)
                return;
            _dragging = false;

            if (_selRectOverlay == null)
                return;

            var r = _selRectOverlay.Value;
            if (r.Width < MinSelectionSize || r.Height < MinSelectionSize)
            {
                ClearSelection();
                return;
            }

            ClassifySelection(r);

            RaiseDimGeometry();
            UpdateNearBar();
        }

        /// <summary>
        /// Key pressed while the overlay has focus: Escape cancels, Enter confirms
        /// </summary>
        /// <param name="key">Pressed key</param>
        public void OnKeyDown(Key key)
        {
            if (key == Key.Escape)
                CancelExecute();
            else if (key == Key.Enter)
                ConfirmExecute();
        }

        #endregion

        #region private

        /// <summary>
        /// Raises every property that depends on the current mode
        /// </summary>
        private void RaiseModeProperties()
        {
            RaisePropertyChanged(nameof(WholeModeButtonText));
            RaisePropertyChanged(nameof(RangeModeButtonText));
            RaisePropertyChanged(nameof(ConfirmButtonText));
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
        }

        /// <summary>
        /// Switches to whole-window mode (clears hover and selection state)
        /// </summary>
        private void SetWholeWindowMode()
        {
            if (IsWholeWindowMode)
                return;
            IsWholeWindowMode = true;
            _hoverWindow = null;
            ClearSelection();
            HoverHighlightVisibility = Visibility.Collapsed;
            StatusVisibility = Visibility.Collapsed;
            StatusText = string.Empty;
            RaiseModeProperties();
        }

        /// <summary>
        /// Switches to range mode (clears hover and selection state)
        /// </summary>
        private void SetRangeMode()
        {
            if (!IsWholeWindowMode)
                return;
            IsWholeWindowMode = false;
            _hoverWindow = null;
            HoverHighlightVisibility = Visibility.Collapsed;
            StatusVisibility = Visibility.Collapsed;
            StatusText = string.Empty;
            RaiseModeProperties();
            UpdateNearBar();
        }

        /// <summary>
        /// Clears any pending range selection
        /// </summary>
        private void ClearSelection()
        {
            _dragging = false;
            _selRectOverlay = null;
            _selectionScreenRect = null;
            _selectionWindow = null;
            HasSelection = false;
            SelectionVisibility = Visibility.Collapsed;
            RaiseDimGeometry();
            UpdateNearBar();
        }

        /// <summary>
        /// Redo / cancel on the near-selection bar: clears the pending
        /// selection so a fresh drag can be made (full cancel stays on the
        /// toolbar button / Escape)
        /// </summary>
        private void RedoSelection()
        {
            Logger.Instance.Info("Screen cropper: selection redo requested");
            ClearSelection();
            StatusText = string.Empty;
            StatusVisibility = Visibility.Collapsed;
        }

        /// <summary>
        /// Shows / positions the floating confirm bar right next to the
        /// selection rectangle (below its bottom-right corner, above it when
        /// close to the screen bottom edge); hidden while dragging, in
        /// whole-window mode, or without a valid selection
        /// </summary>
        private void UpdateNearBar()
        {
            var sel = _selRectOverlay;
            if (IsWholeWindowMode || _dragging || sel == null ||
                sel.Value.Width < MinSelectionSize || sel.Value.Height < MinSelectionSize)
            {
                NearBarVisibility = Visibility.Collapsed;
                return;
            }

            double x = sel.Value.Left + sel.Value.Width - NearBarWidth;
            double y = sel.Value.Top + sel.Value.Height + NearBarGap;
            if (y + NearBarHeight > _originH - NearBarEdgeMargin)
                y = sel.Value.Top - NearBarHeight - NearBarGap;

            x = Clamp((int)Math.Round(x), (int)NearBarEdgeMargin,
                (int)Math.Max(NearBarEdgeMargin, _originW - NearBarWidth - NearBarEdgeMargin));
            y = Clamp((int)Math.Round(y), (int)NearBarEdgeMargin,
                (int)Math.Max(NearBarEdgeMargin, _originH - NearBarHeight - NearBarEdgeMargin));

            NearBarMargin = new Thickness(x, y, 0, 0);
            NearBarVisibility = Visibility.Visible;
        }

        /// <summary>
        /// Rebuilds the dim mask: the full virtual screen with the pending
        /// selection cut out (spotlight), so the selected area stays at
        /// original brightness
        /// </summary>
        private void RaiseDimGeometry()
        {
            var outer = new RectangleGeometry(new Rect(0, 0, _originW, _originH));
            var sel = _selRectOverlay;
            if (sel == null || !HasSelection || sel.Value.Width <= 0 || sel.Value.Height <= 0)
                DimMaskGeometry = outer;
            else
                DimMaskGeometry = new CombinedGeometry(GeometryCombineMode.Exclude, outer,
                    new RectangleGeometry(new Rect(sel.Value.Left, sel.Value.Top, sel.Value.Width, sel.Value.Height)));
        }

        /// <summary>
        /// Re-hit-tests the window under a screen point and refreshes the
        /// highlight / status when it changed
        /// </summary>
        /// <param name="x">Screen X (virtualized domain)</param>
        /// <param name="y">Screen Y (virtualized domain)</param>
        private void UpdateHover(int x, int y)
        {
            var hit = HitTestWindow(x, y);
            var newHandle = hit?.Handle ?? IntPtr.Zero;
            var oldHandle = _hoverWindow?.Handle ?? IntPtr.Zero;
            if (newHandle == oldHandle)
                return;

            _hoverWindow = hit;

            if (hit == null)
            {
                HoverHighlightVisibility = Visibility.Collapsed;
                StatusText = string.Empty;
                StatusVisibility = Visibility.Collapsed;
                return;
            }

            NativeMethods.GetWindowRect(hit.Handle, out var r);
            HoverMargin = new Thickness(
                Math.Max(0, r.Left - _originX),
                Math.Max(0, r.Top - _originY),
                Math.Max(0, (_originX + _originW) - r.Right),
                Math.Max(0, (_originY + _originH) - r.Bottom));
            HoverHighlightVisibility = Visibility.Visible;
            StatusText = Res("StatusHoverPrefix") + " " + hit.Title;
            StatusVisibility = Visibility.Visible;
        }

        /// <summary>
        /// Classifies the dragged rectangle: window region when all four corners
        /// hit the same top-level window, desktop region otherwise
        /// </summary>
        /// <param name="overlayRect">Selection rectangle in overlay coordinates</param>
        private void ClassifySelection(NativeStructs.Rect overlayRect)
        {
            var sr = ToScreenRect(overlayRect);
            _selectionScreenRect = sr;

            var w1 = HitTestWindow(sr.Left, sr.Top);
            var w2 = HitTestWindow(sr.Right - 1, sr.Top);
            var w3 = HitTestWindow(sr.Left, sr.Bottom - 1);
            var w4 = HitTestWindow(sr.Right - 1, sr.Bottom - 1);

            if (w1 != null && w1.Equals(w2) && w2.Equals(w3) && w3.Equals(w4))
            {
                _selectionWindow = w1;
                IsDesktopSelection = false;
                StatusText = Res("KindWindowRegion") + " : " + w1.Title;
            }
            else
            {
                _selectionWindow = null;
                IsDesktopSelection = true;
                StatusText = Res("KindDesktopRegion") + "  " + sr.Width + " x " + sr.Height;
            }
            StatusVisibility = Visibility.Visible;
        }

        /// <summary>
        /// Confirms the current mode: whole window under hover, window region or
        /// desktop region of the pending selection. Closes the overlay first,
        /// then opens the PiP window
        /// </summary>
        private void ConfirmExecute()
        {
            if (IsWholeWindowMode)
            {
                if (_hoverWindow == null)
                    return;
                var wi = _hoverWindow;
                var region = EntireClientRegion(wi);
                if (region.Width <= 0 || region.Height <= 0)
                    return;
                CloseOverlay();
                LaunchWindowPip(wi, region);
                return;
            }

            if (_selectionScreenRect == null)
                return;

            var sr = _selectionScreenRect.Value;
            if (!IsDesktopSelection && _selectionWindow != null)
            {
                var wi = _selectionWindow;
                var region = RegionForWindow(wi, sr);
                if (region != null)
                {
                    CloseOverlay();
                    LaunchWindowPip(wi, region.Value);
                    return;
                }
            }

            CloseOverlay();
            LaunchDesktopPip(sr);
        }

        /// <summary>
        /// Cancels the overlay (cancel button or Escape)
        /// </summary>
        private void CancelExecute()
        {
            ClosingCommandExecute();
            RequestClose?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>
        /// Asks the view to close this overlay
        /// </summary>
        private void CloseOverlay()
        {
            RequestClose?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>
        /// Opens a window PiP exactly like <see cref="MainViewModel.StartPip"/> does
        /// </summary>
        /// <param name="wi">Target window</param>
        /// <param name="region">Region in old canvas coordinates (consumed by <see cref="SelectedWindow"/>)</param>
        private void LaunchWindowPip(WindowInfo wi, NativeStructs.Rect region)
        {
            Logger.Instance.Info("Screen cropper: window PiP : " + wi.Title + " " + region);
            var pip = new PiPModeWindow();
            MessengerInstance.Send(new SelectedWindow(wi, region));
            pip.Show();

            // let the launcher react (minimize itself per its setting)
            MessengerInstance.Send(new PipLaunched());
        }

        /// <summary>
        /// Opens a desktop-region PiP (live BitBlt capture of <paramref name="screenRect"/>)
        /// </summary>
        /// <param name="screenRect">Region in screen coordinates (virtualized domain)</param>
        private void LaunchDesktopPip(NativeStructs.Rect screenRect)
        {
            Logger.Instance.Info("Screen cropper: desktop PiP : " + screenRect);
            var pip = new PiPModeWindow();
            if (pip.DataContext is PiPModeViewModel vm)
                vm.InitDesktopPip(screenRect);
            pip.Show();

            // let the launcher react (minimize itself per its setting)
            MessengerInstance.Send(new PipLaunched());
        }

        /// <summary>
        /// Entire client area of a window in old canvas coordinates (same values
        /// the classic cropper produces with "select entire window")
        /// </summary>
        /// <param name="wi">Target window</param>
        /// <returns>Client region as (0, 0, clientWidth, clientHeight)</returns>
        private static NativeStructs.Rect EntireClientRegion(WindowInfo wi)
        {
            var size = wi.Rect - wi.Border;
            return new NativeStructs.Rect(0, 0, Math.Max(0, size.Width), Math.Max(0, size.Height));
        }

        /// <summary>
        /// Converts a screen-space selection rectangle into old canvas coordinates
        /// for <see cref="SelectedWindow"/>, clamped to the window client area.
        /// Returns null when the result is too small (caller falls back to a
        /// desktop region PiP)
        /// </summary>
        /// <param name="wi">Target window</param>
        /// <param name="screenRect">Selection in screen coordinates (virtualized domain)</param>
        /// <returns>Canvas region or null</returns>
        private NativeStructs.Rect? RegionForWindow(WindowInfo wi, NativeStructs.Rect screenRect)
        {
            float dx = wi.DpiX > 0 ? wi.DpiX : 1f;
            float dy = wi.DpiY > 0 ? wi.DpiY : 1f;

            // client area origin on screen (virtualized domain)
            int clientLeft = wi.Rect.Left + (int)Math.Round(wi.Border.Left * dx);
            int clientTop = wi.Rect.Top + (int)Math.Round(wi.Border.Top * dy);

            int rLeft = (int)((screenRect.Left - clientLeft) / dx);
            int rTop = (int)((screenRect.Top - clientTop) / dy);
            int rRight = (int)((screenRect.Right - clientLeft) / dx);
            int rBottom = (int)((screenRect.Bottom - clientTop) / dy);

            var client = wi.Rect - wi.Border;
            int clientW = Math.Max(0, client.Width);
            int clientH = Math.Max(0, client.Height);

            rLeft = Clamp(rLeft, 0, clientW);
            rTop = Clamp(rTop, 0, clientH);
            rRight = Clamp(rRight, rLeft, clientW);
            rBottom = Clamp(rBottom, rTop, clientH);

            if (rRight - rLeft < 10 || rBottom - rTop < 10)
                return null;

            return new NativeStructs.Rect(rLeft, rTop, rRight, rBottom);
        }

        /// <summary>
        /// Hit-tests the top-most visible window under a screen point. Skips own
        /// application windows, the shell window, invisible / empty / cloaked /
        /// title-less windows
        /// </summary>
        /// <param name="x">Screen X (virtualized domain)</param>
        /// <param name="y">Screen Y (virtualized domain)</param>
        /// <returns>Hit window or null</returns>
        private WindowInfo HitTestWindow(int x, int y)
        {
            var skip = OwnWindowHandles();
            var shell = NativeMethods.GetShellWindow();
            var result = IntPtr.Zero;

            NativeMethods.EnumWindows((hWnd, lParam) =>
            {
                if (hWnd == shell || skip.Contains(hWnd))
                    return true;
                if (!NativeMethods.IsWindowVisible(hWnd))
                    return true;
                if (!NativeMethods.GetWindowRect(hWnd, out var r))
                    return true;
                if (r.Width <= 0 || r.Height <= 0)
                    return true;
                if (x < r.Left || x >= r.Right || y < r.Top || y >= r.Bottom)
                    return true;
                if (NativeMethods.GetWindowTextLength(hWnd) == 0)
                    return true;
                if (NativeMethods.DwmGetWindowAttribute(hWnd, DWMWINDOWATTRIBUTE.Cloaked, out bool cloaked, Marshal.SizeOf(typeof(bool))) == 0 && cloaked)
                    return true;
                result = hWnd;
                return false; // Z-order top to bottom: first hit is the top-most window
            }, 0);

            if (result == IntPtr.Zero)
                return null;
            try
            {
                return new WindowInfo(result);
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>
        /// Collects the native handles of all windows owned by this application
        /// (they must never be selected by the overlay)
        /// </summary>
        /// <returns>Set of own window handles</returns>
        private static HashSet<IntPtr> OwnWindowHandles()
        {
            var set = new HashSet<IntPtr>();
            var app = Application.Current;
            if (app == null)
                return set;
            foreach (Window w in app.Windows)
            {
                var h = new WindowInteropHelper(w).Handle;
                if (h != IntPtr.Zero)
                    set.Add(h);
            }
            return set;
        }

        /// <summary>
        /// Converts an overlay point X to screen X
        /// </summary>
        /// <param name="p">Point in overlay coordinates</param>
        /// <returns>Screen X (virtualized domain)</returns>
        private int ToScreenX(System.Windows.Point p) => _originX + (int)Math.Round(p.X);

        /// <summary>
        /// Converts an overlay point Y to screen Y
        /// </summary>
        /// <param name="p">Point in overlay coordinates</param>
        /// <returns>Screen Y (virtualized domain)</returns>
        private int ToScreenY(System.Windows.Point p) => _originY + (int)Math.Round(p.Y);

        /// <summary>
        /// Converts a rectangle in overlay coordinates to screen coordinates
        /// </summary>
        /// <param name="r">Rectangle in overlay coordinates</param>
        /// <returns>Rectangle in screen coordinates (virtualized domain)</returns>
        private NativeStructs.Rect ToScreenRect(NativeStructs.Rect r)
        {
            return new NativeStructs.Rect(_originX + r.Left, _originY + r.Top, _originX + r.Right, _originY + r.Bottom);
        }

        /// <summary>
        /// Clamps a value into [min, max]
        /// </summary>
        /// <param name="v">Value</param>
        /// <param name="min">Lower bound</param>
        /// <param name="max">Upper bound</param>
        /// <returns>Clamped value</returns>
        private static int Clamp(int v, int min, int max) => v < min ? min : (v > max ? max : v);

        /// <summary>
        /// Creates a frozen <see cref="SolidColorBrush"/> from a hex color string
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
        /// Executed when the window is closing
        /// </summary>
        private void ClosingCommandExecute()
        {
            Logger.Instance.Info("   |||||| Close ScreenCropperWindow ||||||   ");
        }

        #endregion

    }
}