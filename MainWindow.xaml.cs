using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using GameBox.Library;
using GameBox.Services;
using GameBox.Views;

namespace GameBox
{
    /// <summary>
    /// Popup shell window hosting the header, game library grid, and controller/settings footer.
    /// Uses a plain WPF <see cref="Window"/> rather than FluentWindow so DWM acrylic blur stays crisp.
    /// </summary>
    public partial class MainWindow : Window
    {
        #region Constants & State

        private const double MenuSlideOffset = 35;
        private static double ShelfGap => DisplayScaleService.ShelfGap;
        private const int OpenSlideDurationMs = 200;
        private const int OpenFadeDurationMs = 140;
        private const int CloseSlideDurationMs = 140;
        private const int CloseFadeDurationMs = 120;
        private const int IpcToggleDebounceMs = 350;
        private const int OutsideClickPollIntervalMs = 50;
        private const int SyncSpinDurationMs = 850;
        private const int StopHoldDurationMs = 1000;

        private readonly GameLibraryService _libraryService = new();
        private readonly ActiveGameTrackerService _gameTracker = new();
        private readonly ControllerDetector _controllerDetector;
        private readonly IpcSignalListener _ipcListener;
        private readonly GlobalHotkeyService _hotkeyService;
        private readonly List<ShelfWindow> _shelfWindows = new();

        private DispatcherTimer? _outsideClickTimer;
        private DispatcherTimer? _stopHoldTimer;
        private ControllerButton? _activeStopHoldButton;
        private ShelfWindow? _activeStopHoldShelf;
        private SettingsWindow? _settingsWindow;
        private GameInfoWindow? _gameInfoWindow;
        private bool _isMenuOpen;
        private bool _isInitializing = true;
        private int _activeShelfIndex = -1;
        private bool _isFooterFocused;
        private int _lastGridIndexBeforeFooter = -1;
        private Point _lastInteractiveMousePos = new(-1, -1);
        private DateTime _lastDeactivatedTime = DateTime.MinValue;
        private double _anchorXPx = double.NaN;
        private double _anchorYPx = double.NaN;
        private IntPtr _lastMonitorHandle = IntPtr.Zero;
        private MonitorPlacementInfo _activeMonitor;

        #endregion

        #region Constructor & Initialization

        public MainWindow()
        {
            InitializeComponent();

            _controllerDetector = new ControllerDetector(_libraryService.Config.ControllerIcons);
            _ipcListener = new IpcSignalListener(
                onToggleRequested: () => Application.Current?.Dispatcher.Invoke(HandleIpcToggle),
                onQuitRequested: () => Environment.Exit(0));

            _ipcListener.Start();

            _hotkeyService = new GlobalHotkeyService(() => Application.Current?.Dispatcher.BeginInvoke(() => ToggleMenu(fromController: false)));
            _hotkeyService.Start(
                _libraryService.Config.KeyboardShortcutModifier,
                _libraryService.Config.KeyboardShortcutKey);

            _libraryService.ApplyShortcutsHandler = ApplyShortcutsRuntime;
            _libraryService.ApplyControllerFilterHandler = ApplyControllerFilterRuntime;
            _libraryService.ApplyControllerIconHandler = (id, uri) => _controllerDetector.UpdateControllerIcon(id, uri);

            _gameTracker.ActiveGameChanged += OnActiveGameChanged;

            InitializeControllerDetection();
            InitializeLibraryState();
            InitializeStartupArtifacts();
            BindChildViewEvents();

            _isInitializing = false;

            _ = _libraryService.SyncCloudIfNeededAsync(force: false, isStartup: true);
            _ = UpdateService.CheckForUpdatesAsync(_libraryService.Config.IncludeBetaUpdates);
        }

        private void InitializeStartupArtifacts()
        {
            try
            {
                WindowsStartupService.SetStartupEnabled(_libraryService.Config.LaunchAtStartup);
            }
            catch
            {
                // Non-fatal if registry access is restricted on the host policy.
            }

            _ = Task.Run(TaskbarLauncherService.TryEnsureLauncherBuilt);
        }

        private void InitializeControllerDetection()
        {
            ControllerButtonGlyphService.ApplyControllerFamily(ControllerType.Xbox);
            _controllerDetector.OnActiveControllerTypeChanged += ControllerButtonGlyphService.ApplyControllerFamily;
            _controllerDetector.OnControllersChanged += UpdateControllersUi;
            _controllerDetector.OnToggleMenuShortcutPressed += () =>
            {
                Application.Current?.Dispatcher.BeginInvoke(() => ToggleMenu(fromController: true));
            };
            _controllerDetector.OnButtonPressed += button =>
            {
                Application.Current?.Dispatcher.BeginInvoke(() => HandleControllerButton(button));
            };
            _controllerDetector.OnButtonReleased += button =>
            {
                Application.Current?.Dispatcher.BeginInvoke(() => HandleControllerButtonReleased(button));
            };
            _controllerDetector.OnCursorModeChanged += active =>
            {
                Application.Current?.Dispatcher.BeginInvoke(() =>
                {
                    FooterView.SetCursorModeActive(active);
                    if (active)
                    {
                        FooterView.SetControllerInputActive(false);
                        ClearAllSelections();
                    }
                });
            };
            _controllerDetector.UpdateToggleShortcut(
                _libraryService.Config.ControllerShortcutButton1,
                _libraryService.Config.ControllerShortcutButton2);
            _controllerDetector.UpdatePrimaryControllerFilter(
                _libraryService.Config.OnlyPrimaryControllerControlsApp,
                _libraryService.Config.PrimaryControllerId);
            _controllerDetector.Start();
        }

        private void ApplyControllerFilterRuntime()
        {
            var cfg = _libraryService.Config;
            _controllerDetector.UpdatePrimaryControllerFilter(
                cfg.OnlyPrimaryControllerControlsApp,
                cfg.PrimaryControllerId);
        }

        private bool ApplyShortcutsRuntime()
        {
            var cfg = _libraryService.Config;
            _controllerDetector.UpdateToggleShortcut(cfg.ControllerShortcutButton1, cfg.ControllerShortcutButton2);

            if (Dispatcher.CheckAccess())
                return _hotkeyService.UpdateShortcut(cfg.KeyboardShortcutModifier, cfg.KeyboardShortcutKey);

            return Dispatcher.Invoke(() => _hotkeyService.UpdateShortcut(cfg.KeyboardShortcutModifier, cfg.KeyboardShortcutKey));
        }

        private void InitializeLibraryState()
        {
            _libraryService.OnLibraryUpdated += UpdateGamesGrid;
            _libraryService.OnShelvesUpdated += HandleShelvesUpdated;
            _libraryService.OnWindowLayoutUpdated += HandleWindowLayoutUpdated;
            _libraryService.OnProfileUpdated += UpdateProfileUi;
            _libraryService.OnFooterButtonsUpdated += UpdateFooterButtonsUi;
            _libraryService.LoadCacheAndLocalGames();

            UpdateProfileUi();
            UpdateFooterButtonsUi();
            RebuildShelfWindows();
            _ = _libraryService.EnsureShelfIconsCachedAsync(notifyOnUpdate: true);
        }

        private void BindChildViewEvents()
        {
            // Header
            HeaderView.SetActiveFilters(_libraryService.Config.ShowFilter);
            SelectComboBoxItemByTag(HeaderView.CmbOrderBy, _libraryService.Config.OrderBy);
            HeaderView.SearchBox.TextChanged += SearchBox_TextChanged;
            HeaderView.SearchBox.GotKeyboardFocus += (_, _) =>
            {
                FooterView.SetControllerInputActive(false);
                ClearAllSelections();
            };
            HeaderView.FilterChanged += _ => ApplyViewSettings();
            HeaderView.CmbOrderBy.SelectionChanged += SortOrder_SelectionChanged;
            HeaderView.SizeChanged += (_, _) => SyncShelfHeaderHeights();

            // Library
            LibraryView.OnPlayGameRequested += game => LaunchGameCommand(game.LaunchCommand, LocalizationService.Format("Loc_Main_UnableToLaunchFmt", "Unable to launch {0}", game.DisplayTitle), game, ShelfLaunchTarget.Primary);
            LibraryView.OnPlayModdedRequested += game => LaunchGameCommand(game.ModLaunchCommand, LocalizationService.Format("Loc_Main_UnableToLaunchModdedFmt", "Unable to launch the modded version of {0}", game.DisplayTitle), game, ShelfLaunchTarget.Secondary);
            LibraryView.OnStopGameRequested += _ => HandleStopActiveGame();
            LibraryView.OnGameInfoRequested += HandleGameInfoRequested;
            LibraryView.OnMouseActivity += () =>
            {
                FooterView.SetControllerInputActive(false);
                ClearShelfSelections();
            };

            // Hide controller shoulder hint when moving/clicking the mouse over any interactive control
            PreviewMouseMove += MainWindow_PreviewMouseMove;
            PreviewMouseDown += MainWindow_PreviewMouseDown;

            // Footer
            FooterView.BtnSync.Click += BtnSync_Click;
            FooterView.BtnShelves.Click += BtnShelves_Click;
            FooterView.BtnSettings.Click += BtnSettings_Click;
            FooterView.BtnClose.Click += BtnClose_Click;
            FooterView.CursorModeToggleRequested += active => _controllerDetector.SetCursorMode(active);
        }

        #endregion

        #region Window Lifecycle & Acrylic Blur

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            Win32WindowHelper.EnableAcrylicBlur(this);
        }

        protected override void OnClosed(EventArgs e)
        {
            _outsideClickTimer?.Stop();
            _controllerDetector.SetCursorMode(false);
            _controllerDetector.Dispose();
            _gameTracker.ActiveGameChanged -= OnActiveGameChanged;
            _gameTracker.Dispose();
            _hotkeyService.Dispose();
            _ipcListener.Dispose();
            CloseAllShelfWindows();
            try { _gameInfoWindow?.Close(); } catch { }
            base.OnClosed(e);
        }

        private bool _isPrewarming;

        /// <summary>
        /// Silently realizes the window off-screen once at background startup (HWND, Acrylic, XAML templates,
        /// layout, image decoding, JIT, UI Automation) so the first shortcut press opens instantly.
        /// </summary>
        public void PrewarmHidden()
        {
            if (_isMenuOpen || _isPrewarming) return;
            _isPrewarming = true;

            try
            {
                var monitor = Win32WindowHelper.GetMonitorUnderCursor();
                _ = Task.Run(() => Win32WindowHelper.WarmUpTaskbarLookup(monitor.Handle));

                bool prevShowActivated = ShowActivated;
                var prevStartup = WindowStartupLocation;
                ShowActivated = false;
                WindowStartupLocation = WindowStartupLocation.Manual;
                Left = -32000;
                Top = -32000;
                MainContentGrid.Opacity = 0;

                Show();
                UpdateLayout();

                Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
                {
                    Hide();
                    ShowActivated = prevShowActivated;
                    WindowStartupLocation = prevStartup;
                    _isPrewarming = false;
                });
            }
            catch
            {
                _isPrewarming = false;
            }
        }

        private void Window_Loaded(object sender, RoutedEventArgs e)
        {
            if (_isPrewarming) return;

            if (!_isMenuOpen)
            {
                OpenMenu(selectFirstCard: false, fromTaskbarClick: true);
            }
        }

        private void Window_Deactivated(object sender, EventArgs e)
        {
            if (_isPrewarming || !_isMenuOpen) return;

            // Defer check so clicking a companion ShelfWindow or GameInfoWindow does not dismiss the menu.
            Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
            {
                if (!_isMenuOpen) return;
                if (IsActive || GetAllCompanionWindows().Any(w => w.IsActive)) return;

                _lastDeactivatedTime = DateTime.Now;
                CloseMenu();
            });
        }

        #endregion

        #region Menu Open / Close & Outside-Click Handling

        /// <summary>
        /// Shows the menu popup anchored above the taskbar icon and steals foreground focus cleanly.
        /// Positions and opens all configured floating side shelves to the right of the main window.
        /// </summary>
        public void OpenMenu(bool selectFirstCard = false, bool fromTaskbarClick = false)
        {
            // One-shot check on open: detect Steam / local PC games started externally (zero idle CPU when closed)
            _gameTracker.RefreshExternalRunningGame(_libraryService.GetAllGames());
            ApplyActiveGameStateToUi(_gameTracker.CurrentActiveGame);

            _activeMonitor = Win32WindowHelper.GetMonitorUnderCursor();
            DisplayScaleService.Refresh(workAreaDipSize: _activeMonitor.WorkAreaDipSize);
            Win32WindowHelper.TryRevealAutoHideTaskbar(_activeMonitor);

            _isMenuOpen = true;
            MainContentGrid.Opacity = 0;
            Show();
            WindowState = WindowState.Normal;

            var (extraLeftWidth, extraRightWidth) = GetCompanionSideWidths();
            Win32WindowHelper.PositionNearTaskbar(
                this,
                _activeMonitor,
                ref _anchorXPx,
                ref _anchorYPx,
                ref _lastMonitorHandle,
                extraRightWidth,
                allowCursorAnchorUpdate: fromTaskbarClick,
                allowTaskbarIconLookup: true,
                extraLeftWidthDip: extraLeftWidth);
            ShowAndPositionShelfWindows(animateOpen: true);

            Win32WindowHelper.ForceForegroundFocus(this);
            EnsureOutsideClickMonitorRunning();
            Focus();

            _activeShelfIndex = -1;
            _lastInteractiveMousePos = new Point(-1, -1);
            FooterView.SetControllerInputActive(selectFirstCard);
            if (selectFirstCard)
            {
                LibraryView.SelectFirstItem(fromController: true);
            }

            AnimateMenuTransition(isOpening: true);
        }

        private void MainWindow_PreviewMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
        {
            if (!_isMenuOpen || !IsVisible) return;

            Point pos = e.GetPosition(this);
            if (_lastInteractiveMousePos.X < 0)
            {
                _lastInteractiveMousePos = pos;
                return;
            }

            if (Math.Abs(pos.X - _lastInteractiveMousePos.X) <= 2 &&
                Math.Abs(pos.Y - _lastInteractiveMousePos.Y) <= 2)
            {
                return;
            }

            _lastInteractiveMousePos = pos;
            if (IsInteractiveSource(e.OriginalSource as DependencyObject))
            {
                FooterView.SetControllerInputActive(false);
            }
        }

        private void MainWindow_PreviewMouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (!_isMenuOpen || !IsVisible) return;

            if (IsInteractiveSource(e.OriginalSource as DependencyObject))
            {
                FooterView.SetControllerInputActive(false);
            }
        }

        private static bool IsInteractiveSource(DependencyObject? source)
        {
            while (source != null)
            {
                if (source is System.Windows.Controls.Primitives.ButtonBase ||
                    source is System.Windows.Controls.Primitives.TextBoxBase ||
                    source is System.Windows.Controls.ComboBox ||
                    source is System.Windows.Controls.ComboBoxItem ||
                    source is GameCardView)
                {
                    return true;
                }

                source = source is Visual || source is System.Windows.Media.Media3D.Visual3D
                    ? VisualTreeHelper.GetParent(source)
                    : LogicalTreeHelper.GetParent(source);
            }
            return false;
        }

        /// <summary>
        /// Handles keyboard navigation across the game library grid and floating side shelves:
        /// - Ctrl + F: focus search box immediately
        /// - Arrow keys (Up, Down, Left, Right): navigate the 2D grid and jump seamlessly across shelves
        /// - Enter: launch primary executable (or pinned shelf target)
        /// - Shift + Enter / Ctrl + Enter: launch secondary / modded executable (in main grid)
        /// - I: open game info and achievements (in main grid)
        /// - Escape: close/hide menu (or clear active search text)
        /// </summary>
        private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (!_isMenuOpen || !IsVisible) return;

            FooterView.SetControllerInputActive(false);

            // 1. Ctrl + F: move focus directly to the search box from anywhere
            if ((System.Windows.Input.Keyboard.Modifiers & System.Windows.Input.ModifierKeys.Control) == System.Windows.Input.ModifierKeys.Control &&
                e.Key == System.Windows.Input.Key.F)
            {
                HeaderView.SearchBox.Focus();
                System.Windows.Input.Keyboard.Focus(HeaderView.SearchBox);
                HeaderView.SearchBox.SelectAll();
                ClearAllSelections();
                e.Handled = true;
                return;
            }

            // 2. Active Shelf Navigation
            if (_activeShelfIndex >= 0 && _activeShelfIndex < _shelfWindows.Count)
            {
                switch (e.Key)
                {
                    case System.Windows.Input.Key.Left:
                        NavigateContainers(NavDirection.Left, fromController: false);
                        e.Handled = true;
                        return;

                    case System.Windows.Input.Key.Right:
                        NavigateContainers(NavDirection.Right, fromController: false);
                        e.Handled = true;
                        return;

                    case System.Windows.Input.Key.Up:
                        NavigateContainers(NavDirection.Up, fromController: false);
                        e.Handled = true;
                        return;

                    case System.Windows.Input.Key.Down:
                        NavigateContainers(NavDirection.Down, fromController: false);
                        e.Handled = true;
                        return;

                    case System.Windows.Input.Key.Enter:
                        _shelfWindows[_activeShelfIndex].ExecuteSelected();
                        e.Handled = true;
                        return;

                    case System.Windows.Input.Key.Escape:
                        CloseMenu();
                        e.Handled = true;
                        return;
                }
            }

            // 3. Active Grid Navigation: if a game card is currently highlighted, arrow keys and actions belong to the grid
            if (LibraryView.SelectedIndex >= 0)
            {
                switch (e.Key)
                {
                    case System.Windows.Input.Key.Left:
                        NavigateContainers(NavDirection.Left, fromController: false);
                        e.Handled = true;
                        return;

                    case System.Windows.Input.Key.Right:
                        NavigateContainers(NavDirection.Right, fromController: false);
                        e.Handled = true;
                        return;

                    case System.Windows.Input.Key.Up:
                        if (!LibraryView.CanMoveUp())
                        {
                            // Reached the top row: return focus smoothly to search bar
                            HeaderView.SearchBox.Focus();
                            System.Windows.Input.Keyboard.Focus(HeaderView.SearchBox);
                            HeaderView.SearchBox.SelectAll();
                            ClearAllSelections();
                        }
                        else
                        {
                            LibraryView.Navigate(NavDirection.Up, fromController: false);
                        }
                        e.Handled = true;
                        return;

                    case System.Windows.Input.Key.Down:
                        LibraryView.Navigate(NavDirection.Down, fromController: false);
                        e.Handled = true;
                        return;

                    case System.Windows.Input.Key.Enter:
                        if (System.Windows.Input.Keyboard.Modifiers.HasFlag(System.Windows.Input.ModifierKeys.Shift) ||
                            System.Windows.Input.Keyboard.Modifiers.HasFlag(System.Windows.Input.ModifierKeys.Control))
                        {
                            LibraryView.ExecuteAction(CardAction.PlayModded);
                        }
                        else
                        {
                            LibraryView.ExecuteAction(CardAction.Play);
                        }
                        e.Handled = true;
                        return;

                    case System.Windows.Input.Key.I:
                        LibraryView.ExecuteAction(CardAction.Info);
                        e.Handled = true;
                        return;

                    case System.Windows.Input.Key.Escape:
                        CloseMenu();
                        e.Handled = true;
                        return;
                }
            }

            // 4. SearchBox Typing Mode: cursor is active inside the text box and no card is currently selected
            bool isSearchFocused = HeaderView.SearchBox.IsKeyboardFocusWithin;

            if (isSearchFocused)
            {
                if (e.Key == System.Windows.Input.Key.Down)
                {
                    if (LibraryView.GamesGridControl.Items.Count > 0)
                    {
                        LibraryView.SelectFirstItem(fromController: false);
                        LibraryView.Focus();
                        System.Windows.Input.Keyboard.Focus(LibraryView);
                    }
                    e.Handled = true;
                    return;
                }
                else if (e.Key == System.Windows.Input.Key.Enter)
                {
                    if (LibraryView.GamesGridControl.Items.Count > 0)
                    {
                        LibraryView.SelectFirstItem(fromController: false);
                        LibraryView.Focus();
                        System.Windows.Input.Keyboard.Focus(LibraryView);
                        LibraryView.ExecuteAction(CardAction.Play);
                    }
                    e.Handled = true;
                    return;
                }
                else if (e.Key == System.Windows.Input.Key.Escape)
                {
                    if (!string.IsNullOrEmpty(HeaderView.SearchBox.Text))
                    {
                        HeaderView.SearchBox.Text = string.Empty;
                        e.Handled = true;
                    }
                    else
                    {
                        CloseMenu();
                        e.Handled = true;
                    }
                    return;
                }

                // Normal typing / cursor movement continues inside the SearchBox
                return;
            }

            // 5. Default window navigation (neither search box nor card/shelf was focused)
            switch (e.Key)
            {
                case System.Windows.Input.Key.Left:
                case System.Windows.Input.Key.Right:
                case System.Windows.Input.Key.Up:
                case System.Windows.Input.Key.Down:
                    LibraryView.SelectFirstItem(fromController: false);
                    LibraryView.Focus();
                    System.Windows.Input.Keyboard.Focus(LibraryView);
                    e.Handled = true;
                    break;

                case System.Windows.Input.Key.Escape:
                    CloseMenu();
                    e.Handled = true;
                    break;
            }
        }

        /// <summary>
        /// Slides out and hides the menu popup and all companion shelf windows if currently open.
        /// </summary>
        public void CloseMenu()
        {
            if (!_isMenuOpen) return;

            _isMenuOpen = false;
            _outsideClickTimer?.Stop();
            CancelStopHold(instant: true);
            FooterView.SetControllerInputActive(false);
            ClearAllSelections();

            foreach (ShelfWindow shelf in _shelfWindows)
            {
                if (!shelf.IsVisible) continue;
                ShelfWindow targetShelf = shelf;
                targetShelf.AnimateTransition(isOpening: false, _activeMonitor.TaskbarEdge, onCompleted: () =>
                {
                    if (!_isMenuOpen)
                    {
                        targetShelf.Hide();
                    }
                });
            }

            if (_gameInfoWindow != null && _gameInfoWindow.IsVisible)
            {
                GameInfoWindow infoWin = _gameInfoWindow;
                infoWin.AnimateTransition(isOpening: false, _activeMonitor.TaskbarEdge, onCompleted: () =>
                {
                    if (!_isMenuOpen)
                    {
                        infoWin.Hide();
                        infoWin.ReleaseResources();
                    }
                });
            }

            AnimateMenuTransition(isOpening: false, onCompleted: () =>
            {
                if (!_isMenuOpen)
                {
                    Hide();
                    ScheduleIdleMemoryTrim();
                }
            });
        }

        private async void ScheduleIdleMemoryTrim()
        {
            await System.Threading.Tasks.Task.Delay(300);
            if (_isMenuOpen || IsVisible) return;

            _gameInfoWindow?.ReleaseResources();
            _libraryService.ReleaseIdleMemory();
            await System.Threading.Tasks.Task.Run(Win32WindowHelper.TrimWorkingSet);
        }

        private void ToggleMenu(bool fromController = false)
        {
            if (_isMenuOpen)
            {
                CloseMenu();
            }
            else
            {
                OpenMenu(selectFirstCard: fromController);
            }
        }

        private void HandleControllerButton(ControllerButton button)
        {
            if (!_isMenuOpen || !IsVisible) return;

            FooterView.SetControllerInputActive(true);

            switch (button)
            {
                case ControllerButton.DPadUp:
                    CancelStopHold(instant: true);
                    NavigateContainers(NavDirection.Up, fromController: true);
                    break;

                case ControllerButton.DPadDown:
                    CancelStopHold(instant: true);
                    NavigateContainers(NavDirection.Down, fromController: true);
                    break;

                case ControllerButton.DPadLeft:
                    CancelStopHold(instant: true);
                    NavigateContainers(NavDirection.Left, fromController: true);
                    break;

                case ControllerButton.DPadRight:
                    CancelStopHold(instant: true);
                    NavigateContainers(NavDirection.Right, fromController: true);
                    break;

                case ControllerButton.A:
                    if (_isFooterFocused)
                    {
                        FooterView.ActivateFocusedItem();
                    }
                    else if (_activeShelfIndex >= 0 && _activeShelfIndex < _shelfWindows.Count)
                    {
                        ShelfWindow shelf = _shelfWindows[_activeShelfIndex];
                        if (shelf.TryBeginStopHold(StopHoldDurationMs))
                            StartStopHoldTimer(ControllerButton.A, shelf);
                        else
                            shelf.ExecuteSelected();
                    }
                    else
                    {
                        if (LibraryView.TryBeginStopHold(isSecondary: false, StopHoldDurationMs))
                            StartStopHoldTimer(ControllerButton.A, shelf: null);
                        else
                            LibraryView.ExecuteAction(CardAction.Play);
                    }
                    break;

                case ControllerButton.X:
                    if (!_isFooterFocused && _activeShelfIndex < 0)
                    {
                        if (LibraryView.TryBeginStopHold(isSecondary: true, StopHoldDurationMs))
                            StartStopHoldTimer(ControllerButton.X, shelf: null);
                        else
                            LibraryView.ExecuteAction(CardAction.PlayModded);
                    }
                    break;

                case ControllerButton.Y:
                    CancelStopHold(instant: false);
                    if (!_isFooterFocused && _activeShelfIndex < 0)
                        LibraryView.ExecuteAction(CardAction.Info);
                    break;

                case ControllerButton.B:
                    CancelStopHold(instant: true);
                    CloseMenu();
                    break;

                case ControllerButton.LB:
                case ControllerButton.RB:
                    CancelStopHold(instant: true);
                    if (_isFooterFocused)
                    {
                        _isFooterFocused = false;
                        FooterView.ClearFocus();
                        if (_lastGridIndexBeforeFooter >= 0)
                            LibraryView.SelectIndex(_lastGridIndexBeforeFooter, fromController: true);
                        else
                            LibraryView.SelectFirstItem(fromController: true);
                    }
                    else
                    {
                        if (LibraryView.SelectedIndex >= 0)
                            _lastGridIndexBeforeFooter = LibraryView.SelectedIndex;
                        LibraryView.ClearSelection();
                        ClearShelfSelections();
                        if (FooterView.EnterFocusFromAbove())
                            _isFooterFocused = true;
                    }
                    break;
            }
        }

        private void HandleControllerButtonReleased(ControllerButton button)
        {
            if (_activeStopHoldButton == button)
            {
                CancelStopHold(instant: false);
            }
        }

        private void StartStopHoldTimer(ControllerButton button, ShelfWindow? shelf)
        {
            CancelStopHold(instant: true);

            _activeStopHoldButton = button;
            _activeStopHoldShelf = shelf;

            // Re-start visual fill after CancelStopHold cleared any previous hold
            if (shelf != null)
            {
                shelf.TryBeginStopHold(StopHoldDurationMs);
            }
            else
            {
                LibraryView.TryBeginStopHold(isSecondary: button == ControllerButton.X, StopHoldDurationMs);
            }

            if (_stopHoldTimer == null)
            {
                _stopHoldTimer = new DispatcherTimer
                {
                    Interval = TimeSpan.FromMilliseconds(StopHoldDurationMs)
                };
                _stopHoldTimer.Tick += StopHoldTimer_Tick;
            }

            _stopHoldTimer.Stop();
            _stopHoldTimer.Start();
        }

        private void StopHoldTimer_Tick(object? sender, EventArgs e)
        {
            _stopHoldTimer?.Stop();

            bool canStop = _isMenuOpen &&
                           IsVisible &&
                           _activeStopHoldButton != null &&
                           _gameTracker.CurrentActiveGame != null;

            CancelStopHold(instant: true);

            if (canStop)
            {
                HandleStopActiveGame();
            }
        }

        private void CancelStopHold(bool instant)
        {
            _stopHoldTimer?.Stop();

            if (_activeStopHoldShelf != null)
            {
                _activeStopHoldShelf.CancelStopHold(instant);
                _activeStopHoldShelf = null;
            }
            else if (_activeStopHoldButton != null)
            {
                LibraryView.CancelStopHold(instant);
            }

            _activeStopHoldButton = null;
        }

        /// <summary>
        /// Moves selection across the main game grid and any floating side shelves to its right.
        /// </summary>
        private void NavigateContainers(NavDirection direction, bool fromController)
        {
            // Currently inside the footer bar (controller navigation)
            if (_isFooterFocused)
            {
                switch (direction)
                {
                    case NavDirection.Left:
                        FooterView.NavigateHorizontal(movingRight: false);
                        return;

                    case NavDirection.Right:
                        FooterView.NavigateHorizontal(movingRight: true);
                        return;

                    case NavDirection.Up:
                        _isFooterFocused = false;
                        FooterView.ClearFocus();
                        if (_lastGridIndexBeforeFooter >= 0)
                            LibraryView.SelectIndex(_lastGridIndexBeforeFooter, fromController);
                        else
                            LibraryView.SelectFirstItem(fromController);
                        return;
                }
                return;
            }

            // Build horizontal navigation sequence: [left non-empty shelves..., Main (-1), right non-empty shelves...]
            List<int> navSequence = GetHorizontalNavSequence();

            // Currently inside a floating side shelf
            if (_activeShelfIndex >= 0 && _activeShelfIndex < _shelfWindows.Count)
            {
                ShelfWindow currentShelf = _shelfWindows[_activeShelfIndex];
                switch (direction)
                {
                    case NavDirection.Up:
                        currentShelf.NavigateVertical(movingDown: false);
                        return;

                    case NavDirection.Down:
                        currentShelf.NavigateVertical(movingDown: true);
                        return;

                    case NavDirection.Right:
                    case NavDirection.Left:
                    {
                        int pos = navSequence.IndexOf(_activeShelfIndex);
                        int nextPos = direction == NavDirection.Right ? pos + 1 : pos - 1;
                        if (pos >= 0 && nextPos >= 0 && nextPos < navSequence.Count)
                        {
                            int row = Math.Max(0, currentShelf.SelectedIndex);
                            currentShelf.ClearSelection();
                            int target = navSequence[nextPos];
                            if (target == -1)
                            {
                                _activeShelfIndex = -1;
                                if (direction == NavDirection.Right)
                                    LibraryView.SelectLeftmostInRow(row, fromController);
                                else
                                    LibraryView.SelectRightmostInRow(row, fromController);
                            }
                            else
                            {
                                _activeShelfIndex = target;
                                _shelfWindows[target].SelectIndex(row);
                            }
                        }
                        return;
                    }
                }
                return;
            }

            // Currently inside the main LibraryGridView
            if (direction == NavDirection.Right &&
                LibraryView.SelectedIndex >= 0 &&
                !LibraryView.CanMoveRightOnRow())
            {
                int mainPos = navSequence.IndexOf(-1);
                if (mainPos >= 0 && mainPos + 1 < navSequence.Count)
                {
                    int targetShelf = navSequence[mainPos + 1];
                    int row = LibraryView.GetCurrentRowIndex();
                    LibraryView.ClearSelection();
                    _activeShelfIndex = targetShelf;
                    _shelfWindows[targetShelf].SelectIndex(row);
                    return;
                }
            }

            if (direction == NavDirection.Left &&
                LibraryView.SelectedIndex >= 0 &&
                !LibraryView.CanMoveLeftOnRow())
            {
                int mainPos = navSequence.IndexOf(-1);
                if (mainPos > 0)
                {
                    int targetShelf = navSequence[mainPos - 1];
                    int row = LibraryView.GetCurrentRowIndex();
                    LibraryView.ClearSelection();
                    _activeShelfIndex = targetShelf;
                    _shelfWindows[targetShelf].SelectIndex(row);
                    return;
                }
            }

            // Moving Down past the bottom row of the main grid enters the footer bar (controller only)
            if (direction == NavDirection.Down &&
                fromController &&
                LibraryView.SelectedIndex >= 0 &&
                !LibraryView.CanMoveDownOnGrid())
            {
                if (FooterView.EnterFocusFromAbove())
                {
                    _lastGridIndexBeforeFooter = LibraryView.SelectedIndex;
                    LibraryView.ClearSelection();
                    _isFooterFocused = true;
                    return;
                }
            }

            LibraryView.Navigate(direction, fromController);
        }

        private int FindNextNonEmptyShelf(int afterIndex)
        {
            for (int i = afterIndex + 1; i < _shelfWindows.Count; i++)
            {
                if (_shelfWindows[i].ItemCount > 0)
                    return i;
            }
            return -1;
        }

        private int FindPreviousNonEmptyShelf(int beforeIndex)
        {
            for (int i = beforeIndex - 1; i >= 0; i--)
            {
                if (_shelfWindows[i].ItemCount > 0)
                    return i;
            }
            return -1;
        }

        private void ClearShelfSelections()
        {
            foreach (ShelfWindow shelf in _shelfWindows)
            {
                shelf.ClearSelection();
            }
            _activeShelfIndex = -1;
        }

        private void ClearAllSelections()
        {
            CancelStopHold(instant: true);
            _isFooterFocused = false;
            FooterView.ClearFocus();
            LibraryView.ClearSelection();
            ClearShelfSelections();
        }

        private void HandleIpcToggle()
        {
            if (_isMenuOpen)
            {
                CloseMenu();
            }
            else if ((DateTime.Now - _lastDeactivatedTime).TotalMilliseconds > IpcToggleDebounceMs)
            {
                OpenMenu(selectFirstCard: false, fromTaskbarClick: true);
            }
        }

        private void AnimateMenuTransition(bool isOpening, Action? onCompleted = null)
        {
            Win32WindowHelper.BeginTaskbarSlideAnimation(
                SlideTransform,
                MainContentGrid,
                _activeMonitor.TaskbarEdge,
                isOpening,
                MenuSlideOffset,
                isOpening ? OpenSlideDurationMs : CloseSlideDurationMs,
                isOpening ? OpenFadeDurationMs : CloseFadeDurationMs,
                onCompleted);
        }

        private void EnsureOutsideClickMonitorRunning()
        {
            if (_outsideClickTimer == null)
            {
                _outsideClickTimer = new DispatcherTimer
                {
                    Interval = TimeSpan.FromMilliseconds(OutsideClickPollIntervalMs)
                };
                _outsideClickTimer.Tick += OutsideClickTimer_Tick;
            }

            _outsideClickTimer.Start();
        }

        private void OutsideClickTimer_Tick(object? sender, EventArgs e)
        {
            if (!_isMenuOpen || !Win32WindowHelper.IsMouseButtonDown()) return;

            if (Win32WindowHelper.IsCursorOutsideAllWindows(this, GetAllCompanionWindows()))
            {
                _lastDeactivatedTime = DateTime.Now;
                CloseMenu();
            }
        }

        private IEnumerable<Window> GetAllCompanionWindows()
        {
            if (_gameInfoWindow != null && _gameInfoWindow.IsVisible)
                yield return _gameInfoWindow;

            foreach (ShelfWindow shelf in _shelfWindows)
                yield return shelf;
        }

        #endregion

        #region Floating Side Shelves

        private void HandleWindowLayoutUpdated()
        {
            void Apply()
            {
                if (_isMenuOpen && IsVisible)
                {
                    _activeMonitor = Win32WindowHelper.GetMonitorInfoByHandle(_activeMonitor.Handle);
                    var (extraLeftWidth, extraRightWidth) = GetCompanionSideWidths();
                    Win32WindowHelper.PositionNearTaskbar(
                        this,
                        _activeMonitor,
                        ref _anchorXPx,
                        ref _anchorYPx,
                        ref _lastMonitorHandle,
                        extraRightWidth,
                        extraLeftWidthDip: extraLeftWidth);
                    ShowAndPositionShelfWindows(animateOpen: false);
                }
            }

            if (Dispatcher.CheckAccess()) Apply();
            else if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(Apply);
        }

        private List<int> GetHorizontalNavSequence()
        {
            var seq = new List<int>();
            var order = _libraryService.GetNormalizedWindowLayoutOrder();
            var addedShelves = new HashSet<int>();
            bool addedMain = false;

            foreach (string token in order)
            {
                if (string.Equals(token, GameLibraryService.WindowTokenMain, StringComparison.OrdinalIgnoreCase))
                {
                    seq.Add(-1);
                    addedMain = true;
                }
                else if (token.StartsWith(GameLibraryService.WindowTokenShelfPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    string shelfId = token.Substring(GameLibraryService.WindowTokenShelfPrefix.Length);
                    int idx = _shelfWindows.FindIndex(s => string.Equals(s.ShelfId, shelfId, StringComparison.OrdinalIgnoreCase));
                    if (idx >= 0 && _shelfWindows[idx].ItemCount > 0 && addedShelves.Add(idx))
                    {
                        seq.Add(idx);
                    }
                }
            }

            if (!addedMain) seq.Insert(0, -1);
            return seq;
        }

        private (List<Window> LeftOfMain, List<Window> RightOfMain) GetOrderedCompanionWindows()
        {
            var left = new List<Window>();
            var right = new List<Window>();
            bool seenMain = false;
            var order = _libraryService.GetNormalizedWindowLayoutOrder();

            foreach (string token in order)
            {
                if (string.Equals(token, GameLibraryService.WindowTokenMain, StringComparison.OrdinalIgnoreCase))
                {
                    seenMain = true;
                    continue;
                }

                Window? target = null;
                if (string.Equals(token, GameLibraryService.WindowTokenAchievements, StringComparison.OrdinalIgnoreCase))
                {
                    if (_gameInfoWindow != null && _gameInfoWindow.IsVisible)
                        target = _gameInfoWindow;
                }
                else if (token.StartsWith(GameLibraryService.WindowTokenShelfPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    string shelfId = token.Substring(GameLibraryService.WindowTokenShelfPrefix.Length);
                    target = _shelfWindows.FirstOrDefault(s => string.Equals(s.ShelfId, shelfId, StringComparison.OrdinalIgnoreCase));
                }

                if (target != null)
                {
                    if (seenMain) right.Add(target);
                    else left.Add(target);
                }
            }

            return (left, right);
        }

        private (double LeftWidthDip, double RightWidthDip) GetCompanionSideWidths()
        {
            var (left, right) = GetOrderedCompanionWindows();
            double leftTotal = 0;
            foreach (Window w in left) leftTotal += w.Width + ShelfGap;

            double rightTotal = 0;
            foreach (Window w in right) rightTotal += w.Width + ShelfGap;

            return (leftTotal, rightTotal);
        }

        private void HandleShelvesUpdated()
        {
            if (Dispatcher.CheckAccess()) RebuildShelfWindows();
            else if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(RebuildShelfWindows);
        }

        private void RebuildShelfWindows()
        {
            CloseAllShelfWindows();

            if (_libraryService.Config.ShowShelves)
            {
                List<ShelfConfig> configs = (_libraryService.Config.Shelves ?? new List<ShelfConfig>())
                    .Take(AppConfig.MaxShelves)
                    .ToList();

                foreach (ShelfConfig cfg in configs)
                {
                    var shelfWin = new ShelfWindow
                    {
                        Height = this.Height
                    };
                    shelfWin.LoadShelf(cfg, _libraryService);
                    ActiveGameState? running = _gameTracker.CurrentActiveGame;
                    shelfWin.ApplyRunningState(running?.GameId, running?.Target ?? ShelfLaunchTarget.Primary);
                    shelfWin.OnItemLaunchRequested += item =>
                        LaunchGameCommand(item.LaunchCommand, LocalizationService.Format("Loc_Main_UnableToLaunchFmt", "Unable to launch {0}", item.DisplayTitle), item.Game, item.LaunchTarget);
                    shelfWin.OnItemStopRequested += _ => HandleStopActiveGame();
                    shelfWin.OnKeyForwarded += e => Window_PreviewKeyDown(this, e);
                    shelfWin.OnMouseActivity += () =>
                    {
                        FooterView.SetControllerInputActive(false);
                        ClearAllSelections();
                    };

                    _shelfWindows.Add(shelfWin);
                }
            }

            if (_isMenuOpen && IsVisible)
            {
                _activeMonitor = Win32WindowHelper.GetMonitorInfoByHandle(_activeMonitor.Handle);
                var (extraLeftWidth, extraRightWidth) = GetCompanionSideWidths();
                Win32WindowHelper.PositionNearTaskbar(
                    this,
                    _activeMonitor,
                    ref _anchorXPx,
                    ref _anchorYPx,
                    ref _lastMonitorHandle,
                    extraRightWidth,
                    extraLeftWidthDip: extraLeftWidth);
                ShowAndPositionShelfWindows(animateOpen: false);
            }
        }

        private void SyncShelfHeaderHeights()
        {
            if (HeaderView.ActualHeight <= 0) return;

            _gameInfoWindow?.SetHeaderHeight(HeaderView.ActualHeight);

            foreach (ShelfWindow shelf in _shelfWindows)
            {
                shelf.SetHeaderHeight(HeaderView.ActualHeight);
            }
        }

        private void ShowAndPositionShelfWindows(bool animateOpen)
        {
            Rect mainRectPx = Win32WindowHelper.GetWindowPhysicalRect(this, _activeMonitor);
            double scaleX = _activeMonitor.DpiX / 96.0;
            double topPx = mainRectPx.Top;

            var (leftWindows, rightWindows) = GetOrderedCompanionWindows();

            void PrepareAndPlace(List<Window> list, double startLeftPx)
            {
                double cursorLeftPx = startLeftPx;
                foreach (Window companion in list)
                {
                    companion.Height = this.Height;

                    if (companion is GameInfoWindow infoWin)
                    {
                        infoWin.SetHeaderHeight(HeaderView.ActualHeight);
                        cursorLeftPx = Win32WindowHelper.PositionCompanionRightOf(infoWin, cursorLeftPx, topPx, _activeMonitor, ShelfGap);
                    }
                    else if (companion is ShelfWindow shelf)
                    {
                        shelf.SetHeaderHeight(HeaderView.ActualHeight);

                        if (!shelf.IsVisible)
                        {
                            if (animateOpen)
                            {
                                shelf.ShelfContentGrid.Opacity = 0;
                            }
                            shelf.Show();
                        }

                        cursorLeftPx = Win32WindowHelper.PositionCompanionRightOf(shelf, cursorLeftPx, topPx, _activeMonitor, ShelfGap);

                        if (animateOpen)
                        {
                            shelf.AnimateTransition(isOpening: true, _activeMonitor.TaskbarEdge);
                        }
                        else
                        {
                            shelf.ShelfContentGrid.BeginAnimation(OpacityProperty, null);
                            shelf.ShelfContentGrid.Opacity = 1;
                            shelf.SlideTransform.BeginAnimation(TranslateTransform.XProperty, null);
                            shelf.SlideTransform.BeginAnimation(TranslateTransform.YProperty, null);
                            shelf.SlideTransform.X = 0;
                            shelf.SlideTransform.Y = 0;
                        }
                    }
                }
            }

            if (leftWindows.Count > 0)
            {
                double leftWidthDip = 0;
                foreach (Window w in leftWindows) leftWidthDip += w.Width + ShelfGap;
                PrepareAndPlace(leftWindows, mainRectPx.Left - (leftWidthDip * scaleX));
            }

            if (rightWindows.Count > 0)
            {
                PrepareAndPlace(rightWindows, mainRectPx.Right + (ShelfGap * scaleX));
            }
        }

        private void CloseAllShelfWindows()
        {
            _activeShelfIndex = -1;
            foreach (ShelfWindow shelf in _shelfWindows)
            {
                try { shelf.Close(); } catch { }
            }
            _shelfWindows.Clear();
        }

        private void BtnShelves_Click(object sender, RoutedEventArgs e)
        {
            CloseMenu();

            try
            {
                if (_settingsWindow == null || !_settingsWindow.IsLoaded)
                {
                    _settingsWindow = new SettingsWindow(_libraryService);
                    _settingsWindow.SelectShelvesTab();
                    _settingsWindow.Show();
                }
                else
                {
                    _settingsWindow.SelectShelvesTab();
                    _settingsWindow.Activate();
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    $"{LocalizationService.Get("Loc_Main_ErrorOpeningShelves", "Error opening Shelves:")}\n\n{ex.Message}\n\n{ex.StackTrace}",
                    LocalizationService.Get("Loc_Common_AppErrorTitle", "GameBox Error"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }

        #endregion

        #region Library, Filter & Controller Updates

        private void UpdateControllersUi(List<ControllerInfo> controllers)
        {
            void Apply()
            {
                var displayedControllers = controllers.Take(4).ToList();
                _libraryService.RegisterDetectedControllers(displayedControllers);

                bool hasControllers = displayedControllers.Count > 0;
                LibraryView.IsControllerConnected = hasControllers;
                if (!hasControllers)
                {
                    LibraryView.ClearSelection();
                }

                FooterView.ControllersList.ItemsSource = null;
                FooterView.ControllersList.ItemsSource = hasControllers ? displayedControllers : null;
                FooterView.SetHasControllers(hasControllers);
            }

            if (Dispatcher.CheckAccess()) Apply();
            else if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(Apply);
        }

        private void UpdateGamesGrid(List<UnifiedGame> games)
        {
            void Apply()
            {
                ActiveGameState? active = _gameTracker.CurrentActiveGame;
                foreach (var g in games)
                {
                    g.ApplyRunningState(active?.GameId, active?.Target ?? ShelfLaunchTarget.Primary);
                }
                LibraryView.UpdateGames(games);
            }

            if (Dispatcher.CheckAccess()) Apply();
            else if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(Apply);
        }

        private void OnActiveGameChanged(ActiveGameState? state)
        {
            if (Dispatcher.CheckAccess()) ApplyActiveGameStateToUi(state);
            else if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(() => ApplyActiveGameStateToUi(state));
        }

        private void ApplyActiveGameStateToUi(ActiveGameState? state)
        {
            CancelStopHold(instant: true);
            string? activeId = state?.GameId;
            ShelfLaunchTarget activeTarget = state?.Target ?? ShelfLaunchTarget.Primary;

            foreach (UnifiedGame game in _libraryService.GetAllGames())
            {
                game.ApplyRunningState(activeId, activeTarget);
            }

            foreach (ShelfWindow shelf in _shelfWindows)
            {
                shelf.ApplyRunningState(activeId, activeTarget);
            }
        }

        private async void HandleStopActiveGame()
        {
            await _gameTracker.StopActiveGameAsync();
        }

        private void UpdateProfileUi()
        {
            void Apply() => FooterView.UpdateProfile(_libraryService.Config.UserName, _libraryService.Config.UserProfileImagePath);

            if (Dispatcher.CheckAccess()) Apply();
            else if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(Apply);
        }

        private void UpdateFooterButtonsUi()
        {
            void Apply()
            {
                bool cursorEnabled = _libraryService.Config.EnableControllerCursorMode;
                if (!cursorEnabled && _controllerDetector.IsCursorModeActive)
                {
                    _controllerDetector.SetCursorMode(false);
                }

                FooterView.UpdateButtonsVisibility(
                    _libraryService.Config.ShowControllersOnFooter,
                    cursorEnabled,
                    _libraryService.Config.ShowSyncButtonOnFooter,
                    _libraryService.Config.ShowShelvesButtonOnFooter,
                    _libraryService.Config.ShowCloseButtonOnFooter);
            }

            if (Dispatcher.CheckAccess()) Apply();
            else if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(Apply);
        }

        private void HandleGameInfoRequested(UnifiedGame game)
        {
            if (!_isMenuOpen || !IsVisible) return;

            // Toggle closed if clicking Info on the game that is already open
            if (_gameInfoWindow != null &&
                _gameInfoWindow.IsVisible &&
                string.Equals(_gameInfoWindow.CurrentGameId, game.NormalizedId, StringComparison.OrdinalIgnoreCase))
            {
                CloseGameInfoPanel();
                return;
            }

            bool wasVisible = _gameInfoWindow != null && _gameInfoWindow.IsVisible;

            if (_gameInfoWindow == null || !_gameInfoWindow.IsLoaded)
            {
                _gameInfoWindow = new GameInfoWindow
                {
                    Height = this.Height
                };
                _gameInfoWindow.OnCloseRequested += CloseGameInfoPanel;
                _gameInfoWindow.OnKeyForwarded += e => Window_PreviewKeyDown(this, e);
            }

            _gameInfoWindow.LoadGame(game, _libraryService);

            if (!wasVisible)
            {
                _gameInfoWindow.Height = this.Height;
                _gameInfoWindow.SetHeaderHeight(HeaderView.ActualHeight);
                _gameInfoWindow.InfoContentGrid.Opacity = 0;
                _gameInfoWindow.Show();

                _activeMonitor = Win32WindowHelper.GetMonitorInfoByHandle(_activeMonitor.Handle);
                var (extraLeftWidth, extraRightWidth) = GetCompanionSideWidths();
                Win32WindowHelper.PositionNearTaskbar(
                    this,
                    _activeMonitor,
                    ref _anchorXPx,
                    ref _anchorYPx,
                    ref _lastMonitorHandle,
                    extraRightWidth,
                    extraLeftWidthDip: extraLeftWidth);
                ShowAndPositionShelfWindows(animateOpen: false);
                _gameInfoWindow.AnimateTransition(isOpening: true, _activeMonitor.TaskbarEdge);
            }
        }

        private void CloseGameInfoPanel()
        {
            if (_gameInfoWindow == null || !_gameInfoWindow.IsVisible) return;

            GameInfoWindow infoWin = _gameInfoWindow;
            infoWin.AnimateTransition(isOpening: false, _activeMonitor.TaskbarEdge, onCompleted: () =>
            {
                infoWin.Hide();
                infoWin.ReleaseResources();
                if (_isMenuOpen && IsVisible)
                {
                    _activeMonitor = Win32WindowHelper.GetMonitorInfoByHandle(_activeMonitor.Handle);
                    var (extraLeftWidth, extraRightWidth) = GetCompanionSideWidths();
                    Win32WindowHelper.PositionNearTaskbar(
                        this,
                        _activeMonitor,
                        ref _anchorXPx,
                        ref _anchorYPx,
                        ref _lastMonitorHandle,
                        extraRightWidth,
                        extraLeftWidthDip: extraLeftWidth);
                    ShowAndPositionShelfWindows(animateOpen: false);
                }
            });
        }

        private static void SelectComboBoxItemByTag(ComboBox combo, string targetTag)
        {
            foreach (ComboBoxItem item in combo.Items)
            {
                if (item.Tag?.ToString() == targetTag)
                {
                    combo.SelectedItem = item;
                    return;
                }
            }

            if (combo.Items.Count > 0)
            {
                combo.SelectedIndex = 0;
            }
        }

        private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_isInitializing) return;
            _libraryService.SetSearchQuery(HeaderView.SearchBox.Text);
        }

        private void SortOrder_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            ApplyViewSettings();
        }

        private void ApplyViewSettings()
        {
            if (_isInitializing || HeaderView?.CmbOrderBy == null) return;

            string showFilterCsv = HeaderView.GetActiveFilterCsv();
            string orderTag = (HeaderView.CmbOrderBy.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Default";

            _libraryService.UpdateViewSettings(showFilterCsv, orderTag);
        }

        #endregion

        #region Game Launch & Footer Actions

        private void LaunchGameCommand(
            string? command,
            string errorPrefix,
            UnifiedGame? launchedGame = null,
            ShelfLaunchTarget target = ShelfLaunchTarget.Primary)
        {
            if (string.IsNullOrEmpty(command)) return;

            // Prevent accidentally launching another game while one is confirmed running
            if (_gameTracker.CurrentActiveGame != null) return;

            try
            {
                Process? proc = Process.Start(new ProcessStartInfo
                {
                    FileName = command,
                    UseShellExecute = true
                });
                _libraryService.RecordGameLaunched(launchedGame, command);
                _gameTracker.TrackLaunchedGame(launchedGame, target, command, proc);
                CloseMenu();
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    $"{errorPrefix}: {ex.Message}",
                    LocalizationService.Get("Loc_Common_LaunchErrorTitle", "Launch Error"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }

        private async void BtnSync_Click(object sender, RoutedEventArgs e)
        {
            FooterView.BtnSync.IsEnabled = false;

            var spinAnimation = new DoubleAnimation
            {
                From = 0,
                To = 360,
                Duration = TimeSpan.FromMilliseconds(SyncSpinDurationMs),
                RepeatBehavior = RepeatBehavior.Forever
            };
            FooterView.SyncRotateTransform.BeginAnimation(RotateTransform.AngleProperty, spinAnimation);

            try
            {
                _libraryService.LoadCacheAndLocalGames();
                await _libraryService.SyncCloudIfNeededAsync(force: true);
            }
            finally
            {
                FooterView.SyncRotateTransform.BeginAnimation(RotateTransform.AngleProperty, null);
                FooterView.SyncRotateTransform.Angle = 0;
                FooterView.BtnSync.IsEnabled = true;
            }
        }

        private void BtnSettings_Click(object sender, RoutedEventArgs e)
        {
            // Close the start menu popup while working in Settings.
            CloseMenu();

            try
            {
                if (_settingsWindow == null || !_settingsWindow.IsLoaded)
                {
                    _settingsWindow = new SettingsWindow(_libraryService);
                    _settingsWindow.Show();
                }
                else
                {
                    _settingsWindow.Activate();
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    $"{LocalizationService.Get("Loc_Main_ErrorOpeningSettings", "Error opening Settings:")}\n\n{ex.Message}\n\n{ex.StackTrace}",
                    LocalizationService.Get("Loc_Common_AppErrorTitle", "GameBox Error"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }

        private void BtnClose_Click(object sender, RoutedEventArgs e)
        {
            Environment.Exit(0);
        }

        #endregion
    }
}
