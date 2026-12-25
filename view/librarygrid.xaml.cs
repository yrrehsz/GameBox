using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using GameBox.Library;

namespace GameBox.Views
{
    public enum NavDirection
    {
        Left,
        Right,
        Up,
        Down
    }

    public enum CardAction
    {
        Play,
        PlayModded,
        Info
    }

    public partial class LibraryGridView : UserControl
    {
        private const double RowToleranceY = 40.0;

        public static readonly DependencyProperty IsControllerConnectedProperty =
            DependencyProperty.Register(
                nameof(IsControllerConnected),
                typeof(bool),
                typeof(LibraryGridView),
                new PropertyMetadata(false));

        public event Action<UnifiedGame>? OnPlayGameRequested;
        public event Action<UnifiedGame>? OnPlayModdedRequested;
        public event Action<UnifiedGame>? OnGameInfoRequested;
        public event Action<UnifiedGame>? OnStopGameRequested;
        public event Action? OnMouseActivity;

        private int _selectedIndex = -1;
        private string? _pendingRestoreGameId;
        private Point _lastMousePosition = new(-1, -1);

        public int SelectedIndex => _selectedIndex;

        /// <summary>
        /// Returns true if moving Up from the currently selected card would target an item on an upper row.
        /// Returns false if the current selection is already on the top row.
        /// </summary>
        public bool CanMoveUp()
        {
            if (_selectedIndex < 0) return false;
            return FindVerticalTargetIndex(_selectedIndex, movingDown: false) >= 0;
        }

        /// <summary>
        /// Returns true if there is another item to the left of the currently selected card on the same visual row.
        /// </summary>
        public bool CanMoveLeftOnRow()
        {
            if (_selectedIndex <= 0) return false;

            WrapPanel? panel = FindVisualDescendant<WrapPanel>(GamesGridControl);
            if (panel == null) return false;

            if (!TryGetItemCenter(_selectedIndex, panel, out Point currentCenter) ||
                !TryGetItemCenter(_selectedIndex - 1, panel, out Point prevCenter))
            {
                return false;
            }

            return Math.Abs(prevCenter.Y - currentCenter.Y) <= RowToleranceY;
        }

        /// <summary>
        /// Returns true if there is another item to the right of the currently selected card on the same visual row.
        /// </summary>
        public bool CanMoveRightOnRow()
        {
            int count = GamesGridControl.Items.Count;
            if (_selectedIndex < 0 || _selectedIndex + 1 >= count) return false;

            WrapPanel? panel = FindVisualDescendant<WrapPanel>(GamesGridControl);
            if (panel == null) return _selectedIndex + 1 < count;

            if (!TryGetItemCenter(_selectedIndex, panel, out Point currentCenter) ||
                !TryGetItemCenter(_selectedIndex + 1, panel, out Point nextCenter))
            {
                return _selectedIndex + 1 < count;
            }

            return Math.Abs(nextCenter.Y - currentCenter.Y) <= RowToleranceY;
        }

        /// <summary>
        /// Returns the 0-based visual row index of the currently selected card (or 0 if none is selected).
        /// </summary>
        public int GetCurrentRowIndex()
        {
            if (_selectedIndex < 0) return 0;

            WrapPanel? panel = FindVisualDescendant<WrapPanel>(GamesGridControl);
            if (panel == null || !TryGetItemCenter(_selectedIndex, panel, out Point currentCenter))
                return 0;

            var rowYs = new List<double>();
            int count = GamesGridControl.Items.Count;
            for (int i = 0; i < count; i++)
            {
                if (!TryGetItemCenter(i, panel, out Point center)) continue;
                if (!rowYs.Any(y => Math.Abs(y - center.Y) <= RowToleranceY))
                {
                    rowYs.Add(center.Y);
                }
            }

            rowYs.Sort();
            for (int r = 0; r < rowYs.Count; r++)
            {
                if (Math.Abs(rowYs[r] - currentCenter.Y) <= RowToleranceY)
                    return r;
            }

            return 0;
        }

        /// <summary>
        /// Selects the leftmost card on the requested 0-based visual row (clamped to available rows),
        /// used when navigating right from a left-side shelf back into the main grid.
        /// </summary>
        public void SelectLeftmostInRow(int targetRow, bool fromController = false)
        {
            SelectEdgeInRow(targetRow, rightmost: false, fromController);
        }

        /// <summary>
        /// Selects the rightmost card on the requested 0-based visual row (clamped to available rows),
        /// used when navigating left from a right-side shelf back into the main grid.
        /// </summary>
        public void SelectRightmostInRow(int targetRow, bool fromController = false)
        {
            SelectEdgeInRow(targetRow, rightmost: true, fromController);
        }

        private void SelectEdgeInRow(int targetRow, bool rightmost, bool fromController)
        {
            int count = GamesGridControl.Items.Count;
            if (count == 0) return;

            WrapPanel? panel = FindVisualDescendant<WrapPanel>(GamesGridControl);
            if (panel == null)
            {
                SelectIndex(rightmost ? count - 1 : 0, fromController);
                return;
            }

            var itemsWithCenters = new List<(int Index, Point Center)>();
            for (int i = 0; i < count; i++)
            {
                if (TryGetItemCenter(i, panel, out Point center))
                {
                    itemsWithCenters.Add((i, center));
                }
            }

            if (itemsWithCenters.Count == 0)
            {
                SelectIndex(0, fromController);
                return;
            }

            var rowYs = new List<double>();
            foreach (var item in itemsWithCenters)
            {
                if (!rowYs.Any(y => Math.Abs(y - item.Center.Y) <= RowToleranceY))
                {
                    rowYs.Add(item.Center.Y);
                }
            }
            rowYs.Sort();

            int clampedRow = Math.Max(0, Math.Min(targetRow, rowYs.Count - 1));
            double desiredY = rowYs[clampedRow];

            var rowItems = itemsWithCenters.Where(c => Math.Abs(c.Center.Y - desiredY) <= RowToleranceY);
            int bestIndex = (rightmost ? rowItems.MaxBy(c => c.Center.X) : rowItems.MinBy(c => c.Center.X)).Index;

            SelectIndex(bestIndex, fromController);
        }

        public bool IsControllerConnected
        {
            get => (bool)GetValue(IsControllerConnectedProperty);
            set => SetValue(IsControllerConnectedProperty, value);
        }

        public LibraryGridView()
        {
            InitializeComponent();
        }

        /// <summary>
        /// Replaces the displayed game list while preserving controller selection if the previously
        /// highlighted game remains visible after filtering or syncing.
        /// </summary>
        public void UpdateGames(List<UnifiedGame> games)
        {
            string? selectedGameId = (_selectedIndex >= 0 && _selectedIndex < GamesGridControl.Items.Count)
                ? (GamesGridControl.Items[_selectedIndex] as UnifiedGame)?.NormalizedId
                : null;

            SetCardSelected(_selectedIndex, false, false);
            _selectedIndex = -1;
            _pendingRestoreGameId = selectedGameId;

            GamesGridControl.ItemsSource = null;
            GamesGridControl.ItemsSource = games;

            if (selectedGameId == null) return;

            int restoredIndex = games.FindIndex(g => g.NormalizedId == selectedGameId);
            if (restoredIndex < 0)
            {
                _pendingRestoreGameId = null;
                return;
            }

            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                if (_pendingRestoreGameId == selectedGameId)
                {
                    _pendingRestoreGameId = null;
                    SelectIndex(restoredIndex, fromController: false);
                }
            });
        }

        /// <summary>
        /// Highlights the first game card if none is currently selected.
        /// </summary>
        public void SelectFirstItem(bool fromController = false)
        {
            if (GamesGridControl.Items.Count == 0) return;

            if (_selectedIndex < 0 || _selectedIndex >= GamesGridControl.Items.Count)
            {
                SelectIndex(0, fromController);
            }
        }

        /// <summary>
        /// Clears any active controller or keyboard selection highlight.
        /// </summary>
        public void ClearSelection()
        {
            _pendingRestoreGameId = null;
            if (_selectedIndex >= 0)
            {
                SetCardSelected(_selectedIndex, false, false);
                _selectedIndex = -1;
            }
        }

        /// <summary>
        /// Returns true if there is another card below the currently selected card in the grid.
        /// </summary>
        public bool CanMoveDownOnGrid()
        {
            if (_selectedIndex < 0 || _selectedIndex >= GamesGridControl.Items.Count)
                return false;
            return FindVerticalTargetIndex(_selectedIndex, movingDown: true) >= 0;
        }

        /// <summary>
        /// Moves selection in 2D across the wrapped game grid (keyboard or controller).
        /// </summary>
        public void Navigate(NavDirection direction, bool fromController = false)
        {
            int count = GamesGridControl.Items.Count;
            if (count == 0) return;

            if (_selectedIndex < 0 || _selectedIndex >= count)
            {
                SelectIndex(0, fromController);
                return;
            }

            int nextIndex = direction switch
            {
                NavDirection.Left  => _selectedIndex > 0 ? _selectedIndex - 1 : _selectedIndex,
                NavDirection.Right => _selectedIndex + 1 < count ? _selectedIndex + 1 : _selectedIndex,
                NavDirection.Up    => FindVerticalTargetIndex(_selectedIndex, movingDown: false),
                NavDirection.Down  => FindVerticalTargetIndex(_selectedIndex, movingDown: true),
                _ => _selectedIndex
            };

            if (nextIndex >= 0 && nextIndex != _selectedIndex)
            {
                SelectIndex(nextIndex, fromController);
            }
        }

        /// <summary>
        /// Backward-compatible overload for controller D-Pad navigation.
        /// </summary>
        public void Navigate(ControllerButton direction)
        {
            NavDirection? nav = direction switch
            {
                ControllerButton.DPadLeft  => NavDirection.Left,
                ControllerButton.DPadRight => NavDirection.Right,
                ControllerButton.DPadUp    => NavDirection.Up,
                ControllerButton.DPadDown  => NavDirection.Down,
                _ => null
            };
            if (nav.HasValue) Navigate(nav.Value, fromController: true);
        }

        /// <summary>
        /// Begins the hold-to-stop visual fill on the currently selected card if it matches the running target.
        /// </summary>
        public bool TryBeginStopHold(bool isSecondary, int durationMs)
        {
            GameCardView? card = GetCardViewAt(_selectedIndex);
            if (card?.DataContext is not UnifiedGame game) return false;

            bool matchesRunningTarget = isSecondary ? game.IsSecondaryRunning : game.IsPrimaryRunning;
            if (!matchesRunningTarget) return false;

            card.BeginStopHold(isSecondary, durationMs);
            return true;
        }

        /// <summary>
        /// Cancels any active hold-to-stop fill animation on the currently selected card.
        /// </summary>
        public void CancelStopHold(bool instant = false)
        {
            GetCardViewAt(_selectedIndex)?.CancelStopHold(instant);
        }

        /// <summary>
        /// Invokes the primary (Play), secondary (PlayModded), or info (Info) action on the selected game card.
        /// </summary>
        public void ExecuteAction(CardAction action)
        {
            GameCardView? card = GetCardViewAt(_selectedIndex);
            if (card == null) return;

            switch (action)
            {
                case CardAction.Play:
                    card.TriggerPlayGame();
                    break;
                case CardAction.PlayModded:
                    card.TriggerPlayModded();
                    break;
                case CardAction.Info:
                    card.TriggerGameInfo();
                    break;
            }
        }

        /// <summary>
        /// Backward-compatible overload for controller button execution.
        /// </summary>
        public void ExecuteAction(ControllerButton action)
        {
            CardAction? act = action switch
            {
                ControllerButton.A => CardAction.Play,
                ControllerButton.X => CardAction.PlayModded,
                ControllerButton.Y => CardAction.Info,
                _ => null
            };
            if (act.HasValue) ExecuteAction(act.Value);
        }

        public void SelectIndex(int index, bool fromController = false)
        {
            int count = GamesGridControl.Items.Count;
            if (index < 0 || index >= count) return;

            _pendingRestoreGameId = null;
            SetCardSelected(_selectedIndex, false, false);
            _selectedIndex = index;

            if (!TryApplySelectionAndScroll(index, fromController))
            {
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
                {
                    if (_selectedIndex == index)
                    {
                        TryApplySelectionAndScroll(index, fromController);
                    }
                });
            }
        }

        private bool TryApplySelectionAndScroll(int index, bool fromController)
        {
            if (GamesGridControl.ItemContainerGenerator.ContainerFromIndex(index) is not FrameworkElement container)
                return false;

            if (!container.IsLoaded)
            {
                GamesGridControl.UpdateLayout();
            }

            GameCardView? card = FindVisualDescendant<GameCardView>(container);
            if (card == null) return false;

            card.IsControllerSelected = true;
            card.ShowGamepadBadges = fromController;

            if (container.ActualHeight > 0 && container.ActualWidth > 0)
            {
                container.BringIntoView(new Rect(0, -10, container.ActualWidth, container.ActualHeight + 20));
            }
            else
            {
                container.BringIntoView();
            }

            return true;
        }

        private int FindVerticalTargetIndex(int currentIndex, bool movingDown)
        {
            WrapPanel? panel = FindVisualDescendant<WrapPanel>(GamesGridControl);
            if (panel == null) return -1;

            if (!TryGetItemCenter(currentIndex, panel, out Point currentCenter))
                return -1;

            int count = GamesGridControl.Items.Count;
            var candidates = new List<(int Index, Point Center)>();

            for (int i = 0; i < count; i++)
            {
                if (!TryGetItemCenter(i, panel, out Point center)) continue;

                bool isInTargetDirection = movingDown
                    ? center.Y > currentCenter.Y + RowToleranceY
                    : center.Y < currentCenter.Y - RowToleranceY;

                if (isInTargetDirection)
                {
                    candidates.Add((i, center));
                }
            }

            if (candidates.Count == 0) return -1;

            double targetRowY = movingDown
                ? candidates.Min(c => c.Center.Y)
                : candidates.Max(c => c.Center.Y);

            return candidates
                .Where(c => Math.Abs(c.Center.Y - targetRowY) <= RowToleranceY)
                .MinBy(c => Math.Abs(c.Center.X - currentCenter.X))
                .Index;
        }

        private bool TryGetItemCenter(int index, UIElement relativeTo, out Point center)
        {
            center = default;
            if (GamesGridControl.ItemContainerGenerator.ContainerFromIndex(index) is not FrameworkElement container ||
                container.ActualWidth <= 0 ||
                container.ActualHeight <= 0)
            {
                return false;
            }

            center = container.TranslatePoint(new Point(container.ActualWidth / 2, container.ActualHeight / 2), relativeTo);
            return true;
        }

        private void SetCardSelected(int index, bool selected, bool fromController)
        {
            GameCardView? card = GetCardViewAt(index);
            if (card != null)
            {
                card.IsControllerSelected = selected;
                card.ShowGamepadBadges = selected && fromController;
            }
        }

        private GameCardView? GetCardViewAt(int index)
        {
            if (index < 0 || index >= GamesGridControl.Items.Count) return null;

            if (GamesGridControl.ItemContainerGenerator.ContainerFromIndex(index) is not DependencyObject container)
                return null;

            return FindVisualDescendant<GameCardView>(container);
        }

        private static T? FindVisualDescendant<T>(DependencyObject root) where T : DependencyObject
        {
            int count = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(root, i);
                if (child is T typed) return typed;

                T? result = FindVisualDescendant<T>(child);
                if (result != null) return result;
            }
            return null;
        }

        private void Card_MouseMove(object sender, MouseEventArgs e)
        {
            Point pos = e.GetPosition(this);
            if (_lastMousePosition.X < 0)
            {
                _lastMousePosition = pos;
                return;
            }

            bool mouseActuallyMoved = Math.Abs(pos.X - _lastMousePosition.X) > 2 ||
                                      Math.Abs(pos.Y - _lastMousePosition.Y) > 2;

            if (mouseActuallyMoved)
            {
                _lastMousePosition = pos;

                if (_selectedIndex >= 0)
                {
                    ClearSelection();
                }

                OnMouseActivity?.Invoke();
            }
        }

        // Forward routed events from individual GameCardView instances.
        private void Card_PlayGame(object sender, GameRoutedEventArgs e)   => OnPlayGameRequested?.Invoke(e.Game);
        private void Card_PlayModded(object sender, GameRoutedEventArgs e) => OnPlayModdedRequested?.Invoke(e.Game);
        private void Card_GameInfo(object sender, GameRoutedEventArgs e)   => OnGameInfoRequested?.Invoke(e.Game);
        private void Card_StopGame(object sender, GameRoutedEventArgs e)   => OnStopGameRequested?.Invoke(e.Game);
    }
}
