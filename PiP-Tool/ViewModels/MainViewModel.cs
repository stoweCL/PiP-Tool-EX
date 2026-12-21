using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using GalaSoft.MvvmLight;
using GalaSoft.MvvmLight.CommandWpf;
using PiP_Tool.DataModel;
using PiP_Tool.Interfaces;
using PiP_Tool.MachineLearning;
using PiP_Tool.Native;
using PiP_Tool.Services;
using PiP_Tool.Shared;
using PiP_Tool.Views;

namespace PiP_Tool.ViewModels
{
    /// <summary>
    /// Launcher window view model: quick actions (desktop-region PiP overlay),
    /// searchable window list with per-row "entire window" / "range" PiP
    /// commands, and the collapsible startup-settings section persisted via
    /// <see cref="AppSettings"/>
    /// </summary>
    public class MainViewModel : ViewModelBase, ICloseable
    {

        #region public

        public event EventHandler<EventArgs> RequestClose;

        public ICommand StartPipCommand { get; }
        public ICommand ScreenCropperCommand { get; }
        public ICommand SingleWindowRangePipCommand { get; }
        public ICommand CompositeRangePipCommand { get; }
        public ICommand QuitCommand { get; }
        public ICommand ClosingCommand { get; }
        public ICommand RefreshWindowsCommand { get; }
        public ICommand EntireWindowPipCommand { get; }
        public ICommand RangePipCommand { get; }
        public ICommand ToggleSettingsSectionCommand { get; }
        public ICommand TogglePinMenuSettingCommand { get; }
        public ICommand ToggleTopmostSettingCommand { get; }
        public ICommand ToggleLauncherTopmostCommand { get; }
        public ICommand ToggleMinimizeSettingCommand { get; }
        public ICommand CycleLanguageSettingCommand { get; }
        public ICommand ToggleActivePipRecordingCommand { get; }
        public ICommand CaptureActivePipScreenshotCommand { get; }
        public ICommand OpenRecordingSettingsCommand { get; }
        public ICommand OpenRecordingFolderCommand { get; }
        public ICommand OpenScreenshotFolderCommand { get; }

        /// <summary>
        /// いずれかの起動中 PiP ウィンドウが現在録画中かどうか
        /// </summary>
        public bool IsAnyPipRecording => GetRecordingPipViewModel() != null;

        /// <summary>
        /// ランチャー画面の録画ボタン表示文字列
        /// </summary>
        public string RecordButtonText => IsAnyPipRecording ? Res("LauncherRecordStop") : Res("LauncherRecordStart");

        /// <summary>
        /// ランチャー画面の録画ボタン背景色（録画中は赤）
        /// </summary>
        public Brush RecordButtonBackground => IsAnyPipRecording ? _recordActiveBgBrush : _recordIdleBgBrush;

        /// <summary>
        /// ランチャー画面の録画ボタン枠線色
        /// </summary>
        public Brush RecordButtonBorder => IsAnyPipRecording ? _recordActiveBorderBrush : _recordIdleBorderBrush;

        /// <summary>
        /// Gets or sets selected window info and call <see cref="ShowCropper"/>
        /// </summary>
        public WindowInfo SelectedWindowInfo
        {
            get => _selectedWindowInfo;
            set
            {
                if (_selectedWindowInfo == value)
                    return;
                _selectedWindowInfo = value;
                ShowCropper();
                RaisePropertyChanged();
            }
        }

        /// <summary>
        /// Gets or sets the raw (unfiltered) windows list maintained by
        /// <see cref="ProcessesService"/> events
        /// </summary>
        public ObservableCollection<WindowInfo> WindowsList
        {
            get => _windowsList;
            set
            {
                _windowsList = value;
                RaisePropertyChanged();
            }
        }

        /// <summary>
        /// Gets the filtered list shown in the launcher (rows with app icon,
        /// name, title and the two PiP commands)
        /// </summary>
        public ObservableCollection<WindowListItem> FilteredWindows { get; } = new ObservableCollection<WindowListItem>();

        /// <summary>
        /// Gets or sets the search text (matches window title or app name,
        /// case-insensitive); rebuilding <see cref="FilteredWindows"/> on change
        /// </summary>
        public string SearchText
        {
            get => _searchText;
            set
            {
                if (_searchText == value)
                    return;
                _searchText = value;
                RebuildFilteredWindows();
                RaisePropertyChanged();
                RaisePropertyChanged(nameof(SearchPlaceholderVisibility));
            }
        }

        /// <summary>
        /// Gets the placeholder visibility (visible while the search box is empty)
        /// </summary>
        public Visibility SearchPlaceholderVisibility =>
            string.IsNullOrEmpty(_searchText) ? Visibility.Visible : Visibility.Collapsed;

        /// <summary>
        /// Gets the empty-list hint visibility (visible when nothing matches)
        /// </summary>
        public Visibility ListEmptyVisibility =>
            FilteredWindows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        /// <summary>
        /// Gets or sets whether the settings section is expanded
        /// </summary>
        public bool IsSettingsExpanded
        {
            get => _isSettingsExpanded;
            private set
            {
                _isSettingsExpanded = value;
                RaisePropertyChanged();
                RaisePropertyChanged(nameof(SettingsSectionVisibility));
                RaisePropertyChanged(nameof(SettingsArrowText));
            }
        }

        /// <summary>
        /// Gets the settings section visibility
        /// </summary>
        public Visibility SettingsSectionVisibility =>
            _isSettingsExpanded ? Visibility.Visible : Visibility.Collapsed;

        /// <summary>
        /// Gets the collapse / expand arrow of the settings header
        /// </summary>
        public string SettingsArrowText => _isSettingsExpanded ? "▾" : "▸";

        // settings section state visuals (bright when ON, dim gray when OFF)

        /// <summary>Gets the pin-menu setting state text</summary>
        public string PinMenuStateText => AppSettings.Instance.PinMenuOnStartup ? Res("StatePinOn") : Res("StatePinOff");

        /// <summary>Gets the pin-menu setting state opacity</summary>
        public double PinMenuStateOpacity => AppSettings.Instance.PinMenuOnStartup ? 1.0 : 0.5;

        /// <summary>Gets the pin-menu setting state foreground</summary>
        public Brush PinMenuStateForeground => AppSettings.Instance.PinMenuOnStartup ? _activeBrush : _inactiveBrush;

        /// <summary>Gets the topmost setting state text</summary>
        public string TopmostStateText => AppSettings.Instance.TopmostOnStartup ? Res("StateTopmostOn") : Res("StateTopmostOff");

        /// <summary>Gets the topmost setting state opacity</summary>
        public double TopmostStateOpacity => AppSettings.Instance.TopmostOnStartup ? 1.0 : 0.5;

        /// <summary>Gets the topmost setting state foreground</summary>
        public Brush TopmostStateForeground => AppSettings.Instance.TopmostOnStartup ? _activeBrush : _inactiveBrush;

        /// <summary>ランチャー画面を常に最前面に固定表示しているか</summary>
        public bool IsLauncherTopmost => AppSettings.Instance.LauncherTopmost;

        /// <summary>ランチャー最前面固定ボタンのアイコン（Segoe MDL2 Assets：Pinned / Pin）</summary>
        public string LauncherPinGlyph => IsLauncherTopmost ? "\uE840" : "\uE718";

        /// <summary>ランチャー最前面固定ボタンの背景色</summary>
        public Brush LauncherPinBackground => IsLauncherTopmost ? _pinActiveBgBrush : Brushes.Transparent;

        /// <summary>ランチャー最前面固定ボタンの枠線色</summary>
        public Brush LauncherPinBorderBrush => IsLauncherTopmost ? _pinActiveBorderBrush : _pinIdleBorderBrush;

        /// <summary>ランチャー最前面固定ボタンの不透明度</summary>
        public double LauncherPinOpacity => IsLauncherTopmost ? 1.0 : 0.75;

        /// <summary>ランチャー最前面固定ボタンのツールチップ</summary>
        public string LauncherPinToolTip => IsLauncherTopmost ? Res("LauncherTopmostOnTooltip") : Res("LauncherTopmostOffTooltip");

        /// <summary>ランチャー画面の表示倍率（%）</summary>
        public int LauncherScalePercent => AppSettings.Instance.LauncherScalePercent;

        /// <summary>ランチャー画面の表示倍率係数（0.75〜1.50）</summary>
        public double LauncherScaleFactor => AppSettings.Instance.LauncherScalePercent / 100.0;

        /// <summary>ランチャー画面の表示倍率ボタン表記</summary>
        public string LauncherScaleText => AppSettings.Instance.LauncherScalePercent + "% ▾";

        /// <summary>
        /// ランチャー画面の表示倍率（%）を変更して通知・保存する
        /// </summary>
        public void SetLauncherScalePercent(int percent)
        {
            AppSettings.Instance.SetLauncherScalePercent(percent);
            RaiseLauncherScaleProperties();
        }

        /// <summary>
        /// ランチャー画面のサイズと表示倍率をデフォルトに戻して通知・保存する
        /// </summary>
        public void ResetLauncherLayout()
        {
            AppSettings.Instance.ResetLauncherLayout();
            RaiseLauncherScaleProperties();
        }

        /// <summary>Gets the launcher-after-PiP setting state text (minimize / close / keep visible)</summary>
        public string MinimizeStateText
        {
            get
            {
                switch (AppSettings.Instance.LauncherAfterPipMode)
                {
                    case LauncherAfterPip.Close:
                        return Res("StateMinimizeOff");
                    case LauncherAfterPip.KeepVisible:
                        return Res("StateKeepLauncher");
                    default:
                        return Res("StateMinimizeOn");
                }
            }
        }

        /// <summary>Gets the launcher-after-PiP setting state opacity (every state is an active choice)</summary>
        public double MinimizeStateOpacity => 1.0;

        /// <summary>Gets the launcher-after-PiP setting state foreground</summary>
        public Brush MinimizeStateForeground => _activeBrush;

        /// <summary>表示言語設定ボタンのテキスト</summary>
        public string LanguageStateText
        {
            get
            {
                string lang = AppSettings.Instance.UiLanguage;
                if (string.Equals(lang, "ja", StringComparison.OrdinalIgnoreCase))
                    return Res("StateLangJa");
                if (string.Equals(lang, "en", StringComparison.OrdinalIgnoreCase))
                    return Res("StateLangEn");
                return Res("StateLangAuto");
            }
        }

        /// <summary>
        /// UI 表示言語（"auto" / "ja" / "en"）を変更して保存・即時適用する
        /// </summary>
        public void SetLanguageSetting(string language)
        {
            AppSettings.Instance.SetUiLanguage(language);
            LocalizationService.ApplyLanguage(language);
        }

        #endregion

        #region private

        private ObservableCollection<WindowInfo> _windowsList;
        private CropperWindow _cropperWindow;
        private ScreenCropperWindow _screenCropperWindow;
        private WindowInfo _selectedWindowInfo;
        private bool _launcherHidden;
        private string _searchText = string.Empty;
        private bool _isSettingsExpanded;
        private readonly Dictionary<IntPtr, WindowListItem> _itemCache = new Dictionary<IntPtr, WindowListItem>();

        private static readonly Brush _activeBrush = FrozenBrush("#FFFFFFFF");
        private static readonly Brush _inactiveBrush = FrozenBrush("#FF8A8A8A");
        private static readonly Brush _recordIdleBgBrush = FrozenBrush("#FF3E3E42");
        private static readonly Brush _recordIdleBorderBrush = FrozenBrush("#FF5A5A60");
        private static readonly Brush _recordActiveBgBrush = FrozenBrush("#FFC42B1C");
        private static readonly Brush _recordActiveBorderBrush = FrozenBrush("#FFFF5C5C");
        private static readonly Brush _pinActiveBgBrush = FrozenBrush("#FF0078D4");
        private static readonly Brush _pinActiveBorderBrush = FrozenBrush("#FF3B9EFF");
        private static readonly Brush _pinIdleBorderBrush = FrozenBrush("#FF55555A");
        private RecordingSettingsWindow _recordingSettingsWindow;

        #endregion

        /// <inheritdoc />
        /// <summary>
        /// Constructor
        /// </summary>
        public MainViewModel()
        {
            Logger.Instance.Info("   ====== Launcher ======   ");

            StartPipCommand = new RelayCommand(StartPipCommandExecute);
            ScreenCropperCommand = new RelayCommand(() => ScreenCropperCommandExecute(true));
            SingleWindowRangePipCommand = new RelayCommand(() => ScreenCropperCommandExecute(true));
            CompositeRangePipCommand = new RelayCommand(() => ScreenCropperCommandExecute(false));
            QuitCommand = new RelayCommand(QuitCommandExecute);
            ClosingCommand = new RelayCommand(ClosingCommandExecute);
            RefreshWindowsCommand = new RelayCommand(RefreshWindowsCommandExecute);
            EntireWindowPipCommand = new RelayCommand<WindowListItem>(EntireWindowPipCommandExecute);
            RangePipCommand = new RelayCommand<WindowListItem>(RangePipCommandExecute);
            ToggleSettingsSectionCommand = new RelayCommand(ToggleSettingsSectionExecute);
            TogglePinMenuSettingCommand = new RelayCommand(TogglePinMenuSettingExecute);
            ToggleTopmostSettingCommand = new RelayCommand(ToggleTopmostSettingExecute);
            ToggleLauncherTopmostCommand = new RelayCommand(ToggleLauncherTopmostExecute);
            ToggleMinimizeSettingCommand = new RelayCommand(ToggleMinimizeSettingExecute);
            CycleLanguageSettingCommand = new RelayCommand(CycleLanguageSettingExecute);
            ToggleActivePipRecordingCommand = new RelayCommand(ToggleActivePipRecordingExecute);
            CaptureActivePipScreenshotCommand = new RelayCommand(CaptureActivePipScreenshotExecute);
            OpenRecordingSettingsCommand = new RelayCommand(OpenRecordingSettingsExecute);
            OpenRecordingFolderCommand = new RelayCommand(OpenRecordingFolderExecute);
            OpenScreenshotFolderCommand = new RelayCommand(OpenScreenshotFolderExecute);

            PiPModeViewModel.RecordingStateChanged += OnPipRecordingStateChanged;
            LocalizationService.LanguageChanged += OnLanguageChanged;

            WindowsList = new ObservableCollection<WindowInfo>();

            MessengerInstance.Register<PipLaunched>(this, OnPipLaunched);

            MachineLearningService.Instance.Init();

            ProcessesService.Instance.OpenWindowsChanged += OpenWindowsChanged;
            ProcessesService.Instance.ForegroundWindowChanged += ForegroundWindowChanged;
            UpdateWindowsList();
        }

        /// <summary>
        /// Update <see cref="WindowsList"/> with <see cref="ProcessesService.OpenWindows"/>
        /// and refresh the filtered launcher list
        /// </summary>
        private void UpdateWindowsList()
        {
            Logger.Instance.Info("Windows list updated");
            var openWindows = ProcessesService.Instance.OpenWindows;

            var toAdd = openWindows.Where(x => WindowsList.All(y => x != y));
            var toRemove = WindowsList.Where(x => openWindows.All(y => x != y)).ToList();

            foreach (var e in toAdd)
            {
                WindowsList.Add(e);
            }
            for (var index = 0; index < toRemove.Count; index++)
            {
                WindowsList.Remove(toRemove[index]);
            }

            RebuildFilteredWindows();
        }

        /// <summary>
        /// Rebuilds <see cref="FilteredWindows"/> from <see cref="WindowsList"/>
        /// applying <see cref="SearchText"/> (title or app name, case-insensitive).
        /// Row items are cached per window handle (icon extracted once); cached
        /// geometry is refreshed in place
        /// </summary>
        private void RebuildFilteredWindows()
        {
            var query = _searchText ?? string.Empty;
            FilteredWindows.Clear();

            var liveHandles = new HashSet<IntPtr>();
            foreach (var info in WindowsList)
            {
                liveHandles.Add(info.Handle);
                try
                {
                    info.RefreshInfo();
                }
                catch (Exception)
                {
                    // window vanished mid-refresh: keep the cached values
                }

                var item = GetOrCreateItem(info);
                if (query.Length > 0 &&
                    item.Title.IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0 &&
                    item.AppName.IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0)
                    continue;

                FilteredWindows.Add(item);
            }

            // prune cached rows of closed windows
            var stale = _itemCache.Keys.Where(h => !liveHandles.Contains(h)).ToList();
            foreach (var handle in stale)
                _itemCache.Remove(handle);

            RaisePropertyChanged(nameof(ListEmptyVisibility));
        }

        /// <summary>
        /// Gets the cached row item for a window (creating it on first use)
        /// </summary>
        /// <param name="info">Window info</param>
        /// <returns>Row item</returns>
        private WindowListItem GetOrCreateItem(WindowInfo info)
        {
            WindowListItem item;
            if (!_itemCache.TryGetValue(info.Handle, out item))
            {
                item = new WindowListItem(info);
                _itemCache[info.Handle] = item;
            }
            return item;
        }

        /// <summary>
        /// Singleton guard: closes every selection screen still open (classic
        /// window cropper, desktop cropper and the retired full-screen
        /// overlay) so a new one can be opened — or a PiP launched — without
        /// stacking selection screens on top of each other
        /// </summary>
        private void CloseExistingCropper()
        {
            if (_cropperWindow != null)
            {
                var window = _cropperWindow;
                _cropperWindow = null;
                try { window.Close(); }
                catch (Exception) { /* already closing or gone */ }
            }

            if (_screenCropperWindow != null)
            {
                var window = _screenCropperWindow;
                _screenCropperWindow = null;
                try { window.Close(); }
                catch (Exception) { /* already closing or gone */ }
            }
        }

        /// <summary>
        /// Close old cropper if exist, and open new with <see cref="SelectedWindowInfo"/>
        /// </summary>
        private void ShowCropper()
        {
            // strict singleton: whatever selection screen is open (window
            // cropper, desktop cropper, retired overlay) is closed first, then
            // exactly one new cropper is opened for the new target
            CloseExistingCropper();

            _cropperWindow = new CropperWindow();
            MessengerInstance.Send(SelectedWindowInfo);
            _cropperWindow.Show();
        }

        /// <summary>
        /// Callback in <see cref="StartPipCommandExecute"/>. Show <see cref="PiPModeWindow"/> and send selected window
        /// </summary>
        /// <param name="selectedRegion"></param>
        private void StartPip(NativeStructs.Rect selectedRegion)
        {
            var pip = new PiPModeWindow();
            MessengerInstance.Send(new SelectedWindow(SelectedWindowInfo, selectedRegion));
            pip.Show();

            // the desktop-cropper smart routing keeps the launcher hidden while
            // its selection screen is open: undo that before closing, so the
            // cropper's Closed handler does not resurrect / activate it behind
            // the new PiP window
            if (_launcherHidden)
            {
                _launcherHidden = false;
                var launcher = ThisWindow();
                if (launcher != null && !launcher.IsVisible)
                    launcher.Show();
            }

            // the selection screen that produced this region is done: close it
            // the instant the PiP window is up (confirm button, Enter key and
            // whole-window click all funnel through this chain)
            CloseExistingCropper();

            // launcher reacts to the setting: minimize (stay resident), close,
            // or stay visible on screen (KeepVisible: nothing to do here, the
            // re-show above already put the launcher back on screen)
            MessengerInstance.Send(new PipLaunched());
            if (AppSettings.Instance.LauncherAfterPipMode == LauncherAfterPip.Close)
                RequestClose?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>
        /// Called when the foreground window changed: only refreshes the list
        /// (the launcher no longer auto-opens the cropper)
        /// </summary>
        /// <param name="sender">The source of the event</param>
        /// <param name="e">Event arguments</param>
        private void ForegroundWindowChanged(object sender, EventArgs e)
        {
            UpdateWindowsList();
            Logger.Instance.Info("Foreground window changed; window list refreshed");
        }

        /// <summary>
        /// Called when open windows changed
        /// </summary>
        /// <param name="sender">The source of the event</param>
        /// <param name="e">Event arguments</param>
        private void OpenWindowsChanged(object sender, EventArgs e) => UpdateWindowsList();

        /// <summary>
        /// Reacts to a launched PiP: minimizes the launcher when the setting is
        /// "minimize" (the close / keep-visible settings leave the launcher
        /// exactly as it is; the callers handle the close case themselves)
        /// </summary>
        /// <param name="message">The marker message</param>
        private void OnPipLaunched(PipLaunched message)
        {
            if (AppSettings.Instance.LauncherAfterPipMode != LauncherAfterPip.Minimize)
                return;

            var window = ThisWindow();
            if (window == null)
                return;

            Logger.Instance.Info("PiP launched; launcher minimized (setting)");
            window.WindowState = WindowState.Minimized;
        }

        /// <summary>
        /// Gets this window (the launcher)
        /// </summary>
        /// <returns>This window</returns>
        private Window ThisWindow()
        {
            var windowsList = Application.Current.Windows.Cast<Window>();
            return windowsList.FirstOrDefault(window => window.DataContext == this);
        }

        #region commands

        /// <summary>
        /// Executed on click on change selected window button. Send message with <see cref="StartPip"/> callback
        /// </summary>
        private void StartPipCommandExecute()
        {
            MessengerInstance.Send<Action<NativeStructs.Rect>>(StartPip);
        }

        /// <summary>
        /// Executed on click on the refresh button: re-enumerates open windows
        /// </summary>
        private void RefreshWindowsCommandExecute()
        {
            Logger.Instance.Info("Window list refresh requested");
            UpdateWindowsList();
        }

        /// <summary>
        /// Executed on click on a row's "entire window PIP" button: opens the
        /// whole client area as a PiP immediately (no selection screen in between)
        /// </summary>
        /// <param name="item">The clicked row</param>
        private void EntireWindowPipCommandExecute(WindowListItem item)
        {
            if (item?.Info == null)
                return;

            var wi = item.Info;
            var region = EntireClientRegion(wi);
            if (region.Width <= 0 || region.Height <= 0)
            {
                Logger.Instance.Warn("Entire window PiP skipped (empty client area): " + wi.Title);
                return;
            }

            Logger.Instance.Info("Launcher: entire window PiP : " + wi.Title + " " + region);
            var pip = new PiPModeWindow();
            MessengerInstance.Send(new SelectedWindow(wi, region));
            pip.Show();
            MessengerInstance.Send(new PipLaunched());
        }

        /// <summary>
        /// Executed on click on a row's "range PIP" button: opens the classic
        /// selection screen for that window (works again for the same row)
        /// </summary>
        /// <param name="item">The clicked row</param>
        private void RangePipCommandExecute(WindowListItem item)
        {
            if (item?.Info == null)
                return;

            Logger.Instance.Info("Launcher: range PiP requested : " + item.Info.Title);

            // direct field set: the property setter ignores same-value writes,
            // but re-clicking a row must re-open its selection screen
            _selectedWindowInfo = item.Info;
            RaisePropertyChanged(nameof(SelectedWindowInfo));
            ShowCropper();
        }

        /// <summary>
        /// Executed on click on one of the two big desktop-region buttons:
        /// opens the classic selection screen (the exact same CropperWindow
        /// mechanism as the per-row "range PiP") but targeting the whole
        /// desktop virtual screen. singleWindowRouting selects which of the
        /// two confirm behaviors the cropper applies: true = the top button
        /// (single window at the selection centre via the GPU DWM path),
        /// false = the bottom button (forced screen-composite capture)
        /// </summary>
        /// <param name="singleWindowRouting">true for the single-window button, false for the composite button</param>
        private void ScreenCropperCommandExecute(bool singleWindowRouting)
        {
            Logger.Instance.Info("Desktop range cropper requested (classic cropper mechanism, " +
                (singleWindowRouting ? "single-window routing" : "composite capture") + ")");

            // strict singleton: close any selection screen still open (window
            // cropper, desktop cropper, retired full-screen overlay) before
            // showing the desktop one, so croppers never stack
            CloseExistingCropper();

            var cropper = new CropperWindow();
            _cropperWindow = cropper;

            // the desktop cropper covers the whole virtual screen: hide the
            // topmost launcher while it is open and restore it on close
            var thisWindow = ThisWindow();
            thisWindow?.Hide();
            _launcherHidden = true;
            cropper.Closed += (s, e) =>
            {
                if (!_launcherHidden)
                    return;
                _launcherHidden = false;
                try
                {
                    var w = ThisWindow();
                    if (w != null)
                    {
                        w.Show();
                        w.Activate();
                    }
                }
                catch (Exception)
                {
                    // launcher already gone: nothing to restore
                }
            };

            cropper.Show();
            (cropper.DataContext as CropperViewModel)?.InitDesktop(singleWindowRouting);
        }

        /// <summary>
        /// Launcher reaction after a desktop-region PiP launched from the
        /// desktop cropper: minimize (stay resident), close, or keep visible
        /// on screen, per the setting
        /// </summary>
        public void OnDesktopPipLaunched()
        {
            // the launcher fate is decided by the setting now: the cropper's
            // Closed handler must not resurrect it afterwards
            _launcherHidden = false;

            var mode = AppSettings.Instance.LauncherAfterPipMode;
            if (mode != LauncherAfterPip.Close)
            {
                // a hidden window cannot be minimized to the taskbar, and
                // "keep visible" needs it back on screen anyway: undo the
                // Hide() that ran while the desktop cropper was open
                // (OnPipLaunched minimizes it within the same dispatcher tick
                // when the setting says minimize; KeepVisible simply stays)
                var window = ThisWindow();
                if (window != null && !window.IsVisible)
                    window.Show();
            }

            MessengerInstance.Send(new PipLaunched());
            if (mode == LauncherAfterPip.Close)
                RequestClose?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>
        /// Finds the frontmost window of the launcher list whose client area
        /// contains the given screen point (geometry refreshed first). Returns
        /// null when the point lies over the desktop / taskbar only (no
        /// window beneath).
        ///
        /// 2026-12-07 fix (single-window selection picked the window BEHIND
        /// the target): "frontmost" used to mean "first entry of WindowsList"
        /// under the assumption that the list follows the EnumWindows z-order
        /// (topmost first). That assumption is false after the first build:
        /// UpdateWindowsList maintains the collection INCREMENTALLY (new
        /// handles are appended at the tail, closed ones removed, existing
        /// entries keep their position - nothing ever reorders), so the list
        /// order is a stale snapshot of the enumeration taken at launcher
        /// start. A window the user brings to the front afterwards - or one
        /// created after startup and appended behind older entries - keeps
        /// its old position there, and the first-hit scan then resolved the
        /// selection to a window BEHIND the one under the cursor (the report:
        /// selecting over the front-most Chrome picked the Notepad behind
        /// it).
        ///
        /// The order now comes from the REAL z-order instead: the same
        /// freeze-free sibling walk SyncVdThumbnails uses
        /// (VirtualDesktopService.GetTopLevelWindowsFrontToBack:
        /// GetTopWindow(NULL) + GW_HWNDNEXT, front-most first). WindowsList
        /// still supplies the valid-target set (visible / titled /
        /// not-own-process entries; the cropper overlay itself is excluded by
        /// ProcessesService, so it can never be picked) and every per-window
        /// runtime check is unchanged - the walk only decides WHICH of the
        /// candidates containing the point is front-most. If the walk yields
        /// nothing usable the former list-order scan is kept as a fallback,
        /// so a failed walk can never break single-window routing
        /// </summary>
        /// <param name="point">Point in screen coordinates</param>
        /// <returns>The front-most containing window, or null</returns>
        public WindowInfo FindFrontmostWindowAtScreenPoint(Point point)
        {
            var frontToBack = VirtualDesktopService.GetTopLevelWindowsFrontToBack();
            if (frontToBack.Count > 0)
            {
                // handle -> list entry: the walk visits EVERY top-level window
                // (invisible / own-process / cloaked ones included); only the
                // handles that made it into WindowsList are valid PiP targets
                var byHandle = new Dictionary<IntPtr, WindowInfo>();
                foreach (var info in WindowsList)
                {
                    if (info != null && info.Handle != IntPtr.Zero && !byHandle.ContainsKey(info.Handle))
                        byHandle.Add(info.Handle, info);
                }

                foreach (var hwnd in frontToBack)
                {
                    if (!byHandle.TryGetValue(hwnd, out var info))
                        continue;
                    if (IsSelectableWindowAtPoint(info, point))
                        return info; // first hit front-to-back = the front-most one
                }

                return null;
            }

            // fallback: z-order walk unavailable - the former list-order scan
            foreach (var info in WindowsList)
            {
                if (IsSelectableWindowAtPoint(info, point))
                    return info;
            }

            return null;
        }

        /// <summary>
        /// Validity + containment check shared by
        /// <see cref="FindFrontmostWindowAtScreenPoint"/>: skips null /
        /// dead-handle / minimised entries, refreshes the geometry first (a
        /// window that vanished mid-check is skipped, never throws) and
        /// reports whether the refreshed client rect contains the point
        /// </summary>
        /// <param name="info">Candidate window</param>
        /// <param name="point">Point in screen coordinates</param>
        /// <returns>true when the window is a valid target containing the point</returns>
        private static bool IsSelectableWindowAtPoint(WindowInfo info, Point point)
        {
            if (info == null || info.Handle == IntPtr.Zero || info.IsMinimized)
                return false;

            try { info.RefreshInfo(); }
            catch (Exception) { return false; }

            var client = info.RectNoBorder;
            if (client.Width <= 0 || client.Height <= 0)
                return false;

            return point.X >= client.Left && point.X < client.Right &&
                   point.Y >= client.Top && point.Y < client.Bottom;
        }

        /// <summary>
        /// Launches a window-source PiP (GPU DWM thumbnail path, same as the
        /// window-list flow) for a region expressed in client coordinates of
        /// the given window. Used when the desktop cropper's selection turns
        /// out to fit entirely inside a single window
        /// </summary>
        /// <param name="windowInfo">Target window</param>
        /// <param name="clientRegion">Selected region relative to the window's client area</param>
        public void StartWindowPip(WindowInfo windowInfo, NativeStructs.Rect clientRegion)
        {
            if (windowInfo == null)
                return;

            _selectedWindowInfo = windowInfo;
            RaisePropertyChanged(nameof(SelectedWindowInfo));
            StartPip(clientRegion);
        }

        /// <summary>
        /// Executed on click on quit button
        /// </summary>
        private void QuitCommandExecute()
        {
            var windowsList = Application.Current.Windows.Cast<Window>().ToList();
            foreach (var window in windowsList)
            {
                if (window != null && window.DataContext != this)
                {
                    try { window.Close(); } catch (Exception) { }
                }
            }
            RequestClose?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>
        /// Executed when the window is closing. Dispose <see cref="ProcessesService"/>. Close <see cref="CropperWindow"/>
        /// </summary>
        private void ClosingCommandExecute()
        {
            Logger.Instance.Info("   |||||| Close Launcher ||||||   ");
            _launcherHidden = false;
            PiPModeViewModel.RecordingStateChanged -= OnPipRecordingStateChanged;
            LocalizationService.LanguageChanged -= OnLanguageChanged;
            ProcessesService.Instance.OpenWindowsChanged -= OpenWindowsChanged;
            ProcessesService.Instance.ForegroundWindowChanged -= ForegroundWindowChanged;
            ProcessesService.Instance.Dispose();
            _cropperWindow?.Close();
            _screenCropperWindow?.Close();
            _recordingSettingsWindow?.Close();
        }

        /// <summary>
        /// 現在開いているすべての PiP ウィンドウの ViewModel 一覧を返す
        /// </summary>
        private static List<PiPModeViewModel> GetOpenPipViewModels()
        {
            var windows = Application.Current?.Windows;
            if (windows == null)
                return new List<PiPModeViewModel>();

            return windows.OfType<PiPModeWindow>()
                .Select(w => w.DataContext as PiPModeViewModel)
                .Where(vm => vm != null)
                .ToList();
        }

        /// <summary>
        /// 起動中の PiP ウィンドウ（録画中のものがあれば優先、なければ最後に開いたもの）を取得する
        /// </summary>
        private static PiPModeViewModel GetActivePipViewModel()
        {
            var recording = GetRecordingPipViewModel();
            if (recording != null)
                return recording;

            return GetOpenPipViewModels().LastOrDefault();
        }

        /// <summary>
        /// 現在録画中の PiP ウィンドウ ViewModel を返す
        /// </summary>
        private static PiPModeViewModel GetRecordingPipViewModel()
        {
            return GetOpenPipViewModels().FirstOrDefault(vm => vm.IsRecording);
        }

        /// <summary>
        /// 対象の PiP ウィンドウを決定する（1つなら即返却、2つ以上開いている場合は選択ダイアログを表示）
        /// </summary>
        private PiPModeViewModel ResolveTargetPipViewModel(PipTargetPickerMode mode)
        {
            var openPips = GetOpenPipViewModels();
            if (openPips.Count == 0)
            {
                MessageBox.Show(
                    Res("InfoNoActivePipForRecord"),
                    Res("ErrorDialogTitle"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return null;
            }

            if (openPips.Count == 1)
                return openPips[0];

            var picker = new PipTargetPickerWindow(openPips, mode)
            {
                Owner = ThisWindow()
            };
            return picker.ShowDialog() == true ? picker.SelectedViewModel : null;
        }

        /// <summary>
        /// PiP 側の録画状態変化を受け取り、ランチャーの録画ボタン表示を同期する
        /// </summary>
        private void OnPipRecordingStateChanged(object sender, EventArgs e)
        {
            Application.Current?.Dispatcher?.BeginInvoke(new Action(() =>
            {
                RaisePropertyChanged(nameof(IsAnyPipRecording));
                RaisePropertyChanged(nameof(RecordButtonText));
                RaisePropertyChanged(nameof(RecordButtonBackground));
                RaisePropertyChanged(nameof(RecordButtonBorder));
            }));
        }

        /// <summary>
        /// 起動中の PiP ウィンドウに対して録画を開始／停止する（複数開いている場合は対象を選択）
        /// </summary>
        private void ToggleActivePipRecordingExecute()
        {
            var pipVm = ResolveTargetPipViewModel(PipTargetPickerMode.Record);
            if (pipVm == null)
                return;

            pipVm.ToggleRecording();
        }

        /// <summary>
        /// 起動中の PiP ウィンドウのスクリーンショットを撮影する（複数開いている場合は対象を選択）
        /// </summary>
        private void CaptureActivePipScreenshotExecute()
        {
            var pipVm = ResolveTargetPipViewModel(PipTargetPickerMode.Screenshot);
            if (pipVm == null)
                return;

            pipVm.TakeScreenshot();
        }

        /// <summary>
        /// 録画・キャプチャ設定ダイアログを開く（既に開いていれば前面化）
        /// </summary>
        private void OpenRecordingSettingsExecute()
        {
            if (_recordingSettingsWindow != null)
            {
                _recordingSettingsWindow.Activate();
                return;
            }

            _recordingSettingsWindow = new RecordingSettingsWindow { Owner = ThisWindow() };
            _recordingSettingsWindow.Closed += (_, __) => _recordingSettingsWindow = null;
            _recordingSettingsWindow.Show();
        }

        /// <summary>
        /// 録画保存先フォルダをエクスプローラーで開く
        /// </summary>
        private void OpenRecordingFolderExecute()
        {
            OpenFolderInExplorer(AppSettings.Instance.GetEffectiveRecordingDirectory(), "録画保存先フォルダ");
        }

        /// <summary>
        /// スクリーンショット保存先フォルダをエクスプローラーで開く
        /// </summary>
        private void OpenScreenshotFolderExecute()
        {
            OpenFolderInExplorer(AppSettings.Instance.GetEffectiveScreenshotDirectory(), "スクリーンショット保存先フォルダ");
        }

        private static void OpenFolderInExplorer(string dir, string label)
        {
            try
            {
                System.IO.Directory.CreateDirectory(dir);
                System.Diagnostics.Process.Start("explorer.exe", "\"" + dir + "\"");
            }
            catch (Exception ex)
            {
                Logger.Instance.Warn(label + "を開けませんでした: " + ex.Message);
            }
        }

        /// <summary>
        /// Executed on click on the settings header: collapses / expands the section
        /// </summary>
        private void ToggleSettingsSectionExecute()
        {
            IsSettingsExpanded = !IsSettingsExpanded;
        }

        /// <summary>
        /// Executed on click on the pin-menu setting pill: flips and persists
        /// </summary>
        private void TogglePinMenuSettingExecute()
        {
            AppSettings.Instance.SetPinMenuOnStartup(!AppSettings.Instance.PinMenuOnStartup);
            RaiseSettingProperties();
        }

        /// <summary>
        /// Executed on click on the topmost setting pill: flips and persists
        /// </summary>
        private void ToggleTopmostSettingExecute()
        {
            AppSettings.Instance.SetTopmostOnStartup(!AppSettings.Instance.TopmostOnStartup);
            RaiseSettingProperties();
        }

        /// <summary>
        /// ランチャー画面の常に最前面表示（ピン留め）を切り替え、設定へ保存する
        /// </summary>
        private void ToggleLauncherTopmostExecute()
        {
            AppSettings.Instance.SetLauncherTopmost(!AppSettings.Instance.LauncherTopmost);
            RaisePropertyChanged(nameof(IsLauncherTopmost));
            RaisePropertyChanged(nameof(LauncherPinGlyph));
            RaisePropertyChanged(nameof(LauncherPinBackground));
            RaisePropertyChanged(nameof(LauncherPinBorderBrush));
            RaisePropertyChanged(nameof(LauncherPinOpacity));
            RaisePropertyChanged(nameof(LauncherPinToolTip));
        }

        private void RaiseLauncherScaleProperties()
        {
            RaisePropertyChanged(nameof(LauncherScalePercent));
            RaisePropertyChanged(nameof(LauncherScaleFactor));
            RaisePropertyChanged(nameof(LauncherScaleText));
        }

        /// <summary>
        /// 初期設定ボタン：自動 (OS) → 日本語 → English → 自動 (OS) の順に切り替える
        /// </summary>
        private void CycleLanguageSettingExecute()
        {
            string current = AppSettings.Instance.UiLanguage ?? "auto";
            string next = string.Equals(current, "auto", StringComparison.OrdinalIgnoreCase)
                ? "ja"
                : string.Equals(current, "ja", StringComparison.OrdinalIgnoreCase)
                    ? "en"
                    : "auto";
            SetLanguageSetting(next);
        }

        private void OnLanguageChanged(object sender, EventArgs e)
        {
            RaisePropertyChanged(nameof(RecordButtonText));
            RaisePropertyChanged(nameof(LauncherPinToolTip));
            RaisePropertyChanged(nameof(PinMenuStateText));
            RaisePropertyChanged(nameof(TopmostStateText));
            RaisePropertyChanged(nameof(MinimizeStateText));
            RaisePropertyChanged(nameof(LanguageStateText));
        }

        /// <summary>
        /// Executed on click on the launcher-after-PiP setting pill: cycles
        /// minimize -> close -> keep visible -> minimize, and persists
        /// </summary>
        private void ToggleMinimizeSettingExecute()
        {
            var current = AppSettings.Instance.LauncherAfterPipMode;
            var next = current == LauncherAfterPip.Minimize
                ? LauncherAfterPip.Close
                : current == LauncherAfterPip.Close
                    ? LauncherAfterPip.KeepVisible
                    : LauncherAfterPip.Minimize;
            AppSettings.Instance.SetLauncherAfterPipMode(next);
            RaiseSettingProperties();
        }

        /// <summary>
        /// Raises all nine settings state properties
        /// </summary>
        private void RaiseSettingProperties()
        {
            RaisePropertyChanged(nameof(PinMenuStateText));
            RaisePropertyChanged(nameof(PinMenuStateOpacity));
            RaisePropertyChanged(nameof(PinMenuStateForeground));
            RaisePropertyChanged(nameof(TopmostStateText));
            RaisePropertyChanged(nameof(TopmostStateOpacity));
            RaisePropertyChanged(nameof(TopmostStateForeground));
            RaisePropertyChanged(nameof(MinimizeStateText));
            RaisePropertyChanged(nameof(MinimizeStateOpacity));
            RaisePropertyChanged(nameof(MinimizeStateForeground));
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

        private static Brush FrozenBrush(string color)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
            brush.Freeze();
            return brush;
        }

        private static string Res(string key)
        {
            var value = Application.Current?.TryFindResource(key);
            return value as string ?? key;
        }

        #endregion

    }
}