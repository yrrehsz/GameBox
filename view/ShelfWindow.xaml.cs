using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using Wpf.Ui.Controls;
using GameBox.Library;
using GameBox.Services;

namespace GameBox.Views
{
    /// <summary>
    /// View model for a single 100x100 square pinned game tile inside a <see cref="ShelfWindow"/>.
    /// </summary>
    public class ShelfTileItem : INotifyPropertyChanged
    {
        private bool _isSelected;
        private bool _isAnyGameRunning;
        private bool _isThisTileRunning;

        public UnifiedGame Game { get; }
        public ShelfLaunchTarget LaunchTarget { get; }

        public string DisplayTitle => Game.DisplayTitle;
        public BitmapImage? IconImage => Game.IconImage;
        public bool IsPlatinumed => Game.IsPlatinumed;
        public bool IsCelesteEasterEgg => Game.IsCelesteEasterEgg;

        public bool IsAnyGameRunning => _isAnyGameRunning;
        public bool IsThisTileRunning => _isThisTileRunning;
        public bool IsIconDimmed => _isAnyGameRunning && !_isThisTileRunning;

        public SymbolRegular ActionSymbol =>
            _isThisTileRunning
                ? SymbolRegular.Stop24
                : (LaunchTarget == ShelfLaunchTarget.Secondary ? SymbolRegular.Wrench24 : SymbolRegular.Play24);

        public string? LaunchCommand => LaunchTarget == ShelfLaunchTarget.Secondary
            ? Game.ModLaunchCommand
            : Game.LaunchCommand;

        public string TooltipText => _isThisTileRunning
            ? LocalizationService.Format("Loc_Card_StopTooltipFmt", "Stop {0}", Game.DisplayTitle)
            : (LaunchTarget == ShelfLaunchTarget.Secondary
                ? $"{Game.DisplayTitle} ({Game.ModDisplayName})"
                : Game.DisplayTitle);

        public void ApplyRunningState(string? activeGameId, ShelfLaunchTarget activeTarget)
        {
            bool any = !string.IsNullOrEmpty(activeGameId);
            bool isThis = any &&
                          string.Equals(Game.NormalizedId, activeGameId, StringComparison.OrdinalIgnoreCase) &&
                          LaunchTarget == activeTarget;

            if (_isAnyGameRunning == any && _isThisTileRunning == isThis)
                return;

            _isAnyGameRunning = any;
            _isThisTileRunning = isThis;

            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsAnyGameRunning)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsThisTileRunning)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsIconDimmed)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ActionSymbol)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TooltipText)));
        }

        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected != value)
                {
                    _isSelected = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
                }
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        public ShelfTileItem(UnifiedGame game, ShelfLaunchTarget launchTarget)
        {
            Game = game;
            LaunchTarget = launchTarget;
        }
    }

    /// <summary>
    /// Borderless acrylic side panel styled after the Windows 11 Start Menu companion pane,
    /// floating to the right of <see cref="MainWindow"/> and hosting vertically stacked 100x100
    /// direct-launch game tiles.
    /// </summary>
    public partial class ShelfWindow : Window
    {
        public const double DefaultWidth = 136;
        private const double MenuSlideOffset = 35;
        private const int OpenSlideDurationMs = 200;
        private const int OpenFadeDurationMs = 140;
        private const int CloseSlideDurationMs = 140;
        private const int CloseFadeDurationMs = 120;

        public static readonly DependencyProperty SelectedTileStopHoldProgressProperty =
            DependencyProperty.Register(
                nameof(SelectedTileStopHoldProgress),
                typeof(double),
                typeof(ShelfWindow),
                new PropertyMetadata(0.0));

        public double SelectedTileStopHoldProgress
        {
            get => (double)GetValue(SelectedTileStopHoldProgressProperty);
            set => SetValue(SelectedTileStopHoldProgressProperty, value);
        }

        private readonly List<ShelfTileItem> _items = new();
        private int _selectedIndex = -1;
        private Point _lastMousePosition = new(-1, -1);
        private string? _activeGameId;
        private ShelfLaunchTarget _activeTarget = ShelfLaunchTarget.Primary;

        public event Action<ShelfTileItem>? OnItemLaunchRequested;
        public event Action<ShelfTileItem>? OnItemStopRequested;
        public event Action<KeyEventArgs>? OnKeyForwarded;
        public event Action? OnMouseActivity;

        public string ShelfId { get; private set; } = "";
        public int ItemCount => _items.Count;
        public int SelectedIndex => _selectedIndex;
        public bool IsSelectedTileRunning =>
            _selectedIndex >= 0 && _selectedIndex < _items.Count && _items[_selectedIndex].IsThisTileRunning;

        public bool TryBeginStopHold(int durationMs)
        {
            if (!IsSelectedTileRunning) return false;

            BeginAnimation(SelectedTileStopHoldProgressProperty, new DoubleAnimation
            {
                From = 0.0,
                To = 1.0,
                Duration = TimeSpan.FromMilliseconds(durationMs),
                FillBehavior = FillBehavior.HoldEnd
            });
            return true;
        }

        public void CancelStopHold(bool instant = false)
        {
            if (instant || SelectedTileStopHoldProgress <= 0.001)
            {
                BeginAnimation(SelectedTileStopHoldProgressProperty, null);
                SelectedTileStopHoldProgress = 0.0;
                return;
            }

            BeginAnimation(SelectedTileStopHoldProgressProperty, new DoubleAnimation
            {
                To = 0.0,
                Duration = TimeSpan.FromMilliseconds(130),
                FillBehavior = FillBehavior.Stop
            });
            SelectedTileStopHoldProgress = 0.0;
        }

        public ShelfWindow()
        {
            InitializeComponent();
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            Win32WindowHelper.EnableAcrylicBlur(this);
        }

        /// <summary>
        /// Synchronizes the shelf header height with the main window's header bar.
        /// </summary>
        public void SetHeaderHeight(double height)
        {
            if (height > 0)
            {
                ShelfHeaderBorder.Height = height;
            }
        }

        /// <summary>
        /// Binds the shelf title and resolves all pinned games from the library service.
        /// </summary>
        public void LoadShelf(ShelfConfig config, GameLibraryService libraryService)
        {
            ShelfId = config.Id ?? "";
            TxtShelfTitle.Text = string.IsNullOrWhiteSpace(config.Name)
                ? LocalizationService.Get("Loc_Shelf_DefaultTitle", "Shelf")
                : config.Name.Trim();

            ClearSelection();
            _items.Clear();

            if (config.Pins != null)
            {
                foreach (var pin in config.Pins)
                {
                    UnifiedGame? game = libraryService.FindGameById(pin.GameId);
                    if (game == null) continue;

                    // Ensure the requested launch target actually has a command; fall back gracefully if needed.
                    ShelfLaunchTarget target = pin.LaunchTarget;
                    if (target == ShelfLaunchTarget.Secondary && string.IsNullOrEmpty(game.ModLaunchCommand))
                    {
                        if (string.IsNullOrEmpty(game.LaunchCommand)) continue;
                        target = ShelfLaunchTarget.Primary;
                    }
                    else if (target == ShelfLaunchTarget.Primary && string.IsNullOrEmpty(game.LaunchCommand))
                    {
                        if (string.IsNullOrEmpty(game.ModLaunchCommand)) continue;
                        target = ShelfLaunchTarget.Secondary;
                    }

                    var tile = new ShelfTileItem(game, target);
                    tile.ApplyRunningState(_activeGameId, _activeTarget);
                    _items.Add(tile);
                }
            }

            PinnedItemsControl.ItemsSource = null;
            PinnedItemsControl.ItemsSource = _items;
            TxtEmptyHint.Visibility = _items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        /// <summary>Updates Stop / dimmed icon state across all tiles in this shelf.</summary>
        public void ApplyRunningState(string? activeGameId, ShelfLaunchTarget activeTarget)
        {
            _activeGameId = activeGameId;
            _activeTarget = activeTarget;
            foreach (ShelfTileItem item in _items)
            {
                item.ApplyRunningState(activeGameId, activeTarget);
            }
        }

        /// <summary>
        /// Slides and fades the shelf panel in unison with <see cref="MainWindow"/> from the active taskbar edge.
        /// </summary>
        internal void AnimateTransition(bool isOpening, TaskbarEdge edge = TaskbarEdge.Bottom, Action? onCompleted = null)
        {
            Win32WindowHelper.BeginTaskbarSlideAnimation(
                SlideTransform,
                ShelfContentGrid,
                edge,
                isOpening,
                MenuSlideOffset,
                isOpening ? OpenSlideDurationMs : CloseSlideDurationMs,
                isOpening ? OpenFadeDurationMs : CloseFadeDurationMs,
                onCompleted);
        }

        /// <summary>
        /// Selects a pinned tile by index (clamped to valid range) and scrolls it into view.
        /// </summary>
        public bool SelectIndex(int index)
        {
            if (_items.Count == 0) return false;

            int clamped = Math.Max(0, Math.Min(index, _items.Count - 1));
            ClearSelection();

            _selectedIndex = clamped;
            _items[_selectedIndex].IsSelected = true;

            if (PinnedItemsControl.ItemContainerGenerator.ContainerFromIndex(_selectedIndex) is FrameworkElement container)
            {
                container.BringIntoView();
            }

            return true;
        }

        /// <summary>
        /// Moves vertical selection up or down within this shelf.
        /// </summary>
        public void NavigateVertical(bool movingDown)
        {
            if (_items.Count == 0) return;

            if (_selectedIndex < 0)
            {
                SelectIndex(0);
                return;
            }

            int next = movingDown
                ? Math.Min(_selectedIndex + 1, _items.Count - 1)
                : Math.Max(_selectedIndex - 1, 0);

            if (next != _selectedIndex)
            {
                SelectIndex(next);
            }
        }

        /// <summary>
        /// Clears any active controller or keyboard selection ring in this shelf.
        /// </summary>
        public void ClearSelection()
        {
            CancelStopHold(instant: true);
            if (_selectedIndex >= 0 && _selectedIndex < _items.Count)
            {
                _items[_selectedIndex].IsSelected = false;
            }
            _selectedIndex = -1;
        }

        /// <summary>
        /// Launches the currently selected pinned item directly (blocked while another game is running).
        /// </summary>
        public void ExecuteSelected()
        {
            if (_selectedIndex >= 0 && _selectedIndex < _items.Count)
            {
                ShelfTileItem item = _items[_selectedIndex];
                if (!item.IsAnyGameRunning)
                {
                    OnItemLaunchRequested?.Invoke(item);
                }
            }
        }

        private void ShelfTile_Click(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement fe && fe.Tag is ShelfTileItem item)
            {
                if (item.IsThisTileRunning)
                    OnItemStopRequested?.Invoke(item);
                else if (!item.IsAnyGameRunning)
                    OnItemLaunchRequested?.Invoke(item);
            }
        }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            OnKeyForwarded?.Invoke(e);
        }

        private void Window_MouseMove(object sender, MouseEventArgs e)
        {
            Point pos = e.GetPosition(this);
            if (_lastMousePosition.X < 0)
            {
                _lastMousePosition = pos;
                return;
            }

            if (Math.Abs(pos.X - _lastMousePosition.X) > 2 ||
                Math.Abs(pos.Y - _lastMousePosition.Y) > 2)
            {
                _lastMousePosition = pos;
                OnMouseActivity?.Invoke();
            }
        }
    }
}
