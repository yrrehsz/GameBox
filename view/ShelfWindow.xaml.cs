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

        public UnifiedGame Game { get; }
        public ShelfLaunchTarget LaunchTarget { get; }

        public string DisplayTitle => Game.DisplayTitle;
        public BitmapImage? IconImage => Game.IconImage;

        public SymbolRegular ActionSymbol =>
            LaunchTarget == ShelfLaunchTarget.Secondary ? SymbolRegular.Wrench24 : SymbolRegular.Play24;

        public string? LaunchCommand => LaunchTarget == ShelfLaunchTarget.Secondary
            ? Game.ModLaunchCommand
            : Game.LaunchCommand;

        public string TooltipText => LaunchTarget == ShelfLaunchTarget.Secondary
            ? $"{Game.DisplayTitle} ({Game.ModDisplayName})"
            : Game.DisplayTitle;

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

        private readonly List<ShelfTileItem> _items = new();
        private int _selectedIndex = -1;
        private Point _lastMousePosition = new(-1, -1);

        public event Action<ShelfTileItem>? OnItemLaunchRequested;
        public event Action<KeyEventArgs>? OnKeyForwarded;
        public event Action? OnMouseActivity;

        public int ItemCount => _items.Count;
        public int SelectedIndex => _selectedIndex;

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

                    _items.Add(new ShelfTileItem(game, target));
                }
            }

            PinnedItemsControl.ItemsSource = null;
            PinnedItemsControl.ItemsSource = _items;
            TxtEmptyHint.Visibility = _items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        /// <summary>
        /// Slides and fades the shelf panel in unison with <see cref="MainWindow"/>.
        /// </summary>
        public void AnimateTransition(bool isOpening, Action? onCompleted = null)
        {
            var slideAnimation = new DoubleAnimation
            {
                From = isOpening ? MenuSlideOffset : 0,
                To = isOpening ? 0 : MenuSlideOffset,
                Duration = TimeSpan.FromMilliseconds(isOpening ? OpenSlideDurationMs : CloseSlideDurationMs),
                EasingFunction = new CubicEase { EasingMode = isOpening ? EasingMode.EaseOut : EasingMode.EaseIn }
            };

            var fadeAnimation = new DoubleAnimation
            {
                From = isOpening ? 0 : 1,
                To = isOpening ? 1 : 0,
                Duration = TimeSpan.FromMilliseconds(isOpening ? OpenFadeDurationMs : CloseFadeDurationMs)
            };

            if (onCompleted != null)
            {
                fadeAnimation.Completed += (_, _) => onCompleted();
            }

            SlideTransform.BeginAnimation(TranslateTransform.YProperty, slideAnimation);
            ShelfContentGrid.BeginAnimation(OpacityProperty, fadeAnimation);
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
            if (_selectedIndex >= 0 && _selectedIndex < _items.Count)
            {
                _items[_selectedIndex].IsSelected = false;
            }
            _selectedIndex = -1;
        }

        /// <summary>
        /// Launches the currently selected pinned item directly.
        /// </summary>
        public void ExecuteSelected()
        {
            if (_selectedIndex >= 0 && _selectedIndex < _items.Count)
            {
                OnItemLaunchRequested?.Invoke(_items[_selectedIndex]);
            }
        }

        private void ShelfTile_Click(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement fe && fe.Tag is ShelfTileItem item)
            {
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
