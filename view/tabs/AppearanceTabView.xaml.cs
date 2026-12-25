using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using GameBox.Library;
using GameBox.Services;

namespace GameBox.Views
{
    public partial class AppearanceTabView : UserControl
    {
        private const double TileBaseHeight = 104.0;
        private const double TileGap = 6.0;
        private const double CanvasSidePadding = 24.0;

        private GameLibraryService? _libraryService;
        private bool _isLoading;

        // Window arrangement state
        private List<string> _savedLayoutOrder = new();
        private List<string> _pendingLayoutOrder = new();
        private readonly Dictionary<string, Border> _layoutTiles = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, double> _tileBaseWidths = new(StringComparer.OrdinalIgnoreCase);
        private string _selectedLayoutToken = GameLibraryService.WindowTokenMain;

        // Active drag state
        private string? _draggingToken;
        private Border? _draggingTile;
        private double _dragStartPointerX;
        private double _dragStartTileLeft;

        public AppearanceTabView()
        {
            InitializeComponent();
            LocalizationService.LanguageChanged += OnLanguageChanged;
            Unloaded += OnUnloaded;
        }

        /// <summary>Binds the tab to the shared library service and restores saved settings.</summary>
        public void Initialize(GameLibraryService libraryService)
        {
            if (_libraryService != null)
                _libraryService.OnShelvesUpdated -= OnShelvesUpdated;

            _libraryService = libraryService;
            _libraryService.OnShelvesUpdated += OnShelvesUpdated;
            LoadSettings();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            LocalizationService.LanguageChanged -= OnLanguageChanged;
            if (_libraryService != null)
                _libraryService.OnShelvesUpdated -= OnShelvesUpdated;
        }

        private void OnLanguageChanged(string _)
        {
            if (Dispatcher.CheckAccess()) RebuildWindowLayoutCanvas(resetPending: false);
            else if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(() => RebuildWindowLayoutCanvas(resetPending: false));
        }

        private void OnShelvesUpdated()
        {
            if (Dispatcher.CheckAccess()) RebuildWindowLayoutCanvas(resetPending: true);
            else if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(() => RebuildWindowLayoutCanvas(resetPending: true));
        }

        private void LoadSettings()
        {
            if (_libraryService is null) return;

            _isLoading = true;
            try
            {
                TglShowAchievementIcons.IsChecked = _libraryService.Config.ShowAchievementIconsOnCovers;
                TglShowControllersOnFooter.IsChecked = _libraryService.Config.ShowControllersOnFooter;
                TglShowSyncButton.IsChecked = _libraryService.Config.ShowSyncButtonOnFooter;
                TglShowShelvesButton.IsChecked = _libraryService.Config.ShowShelvesButtonOnFooter;
                TglShowCloseButton.IsChecked = _libraryService.Config.ShowCloseButtonOnFooter;
                SelectThemeByTag(ThemeService.NormalizePreference(_libraryService.Config.Theme));
                RebuildWindowLayoutCanvas(resetPending: true);
            }
            finally
            {
                _isLoading = false;
            }
        }

        // =====================================================================
        // Windows 11-style Horizontal Window Arrangement Canvas
        // =====================================================================

        private void RebuildWindowLayoutCanvas(bool resetPending)
        {
            if (_libraryService is null) return;

            _savedLayoutOrder = _libraryService.GetNormalizedWindowLayoutOrder();
            if (resetPending || _pendingLayoutOrder.Count == 0)
            {
                _pendingLayoutOrder = new List<string>(_savedLayoutOrder);
            }
            else
            {
                // Keep any valid pending order when refreshing labels (e.g. on language change)
                var validSet = new HashSet<string>(_savedLayoutOrder, StringComparer.OrdinalIgnoreCase);
                _pendingLayoutOrder = _pendingLayoutOrder.Where(t => validSet.Contains(t)).ToList();
                foreach (string token in _savedLayoutOrder)
                {
                    if (!_pendingLayoutOrder.Contains(token, StringComparer.OrdinalIgnoreCase))
                        _pendingLayoutOrder.Add(token);
                }
            }

            if (!_pendingLayoutOrder.Contains(_selectedLayoutToken, StringComparer.OrdinalIgnoreCase))
            {
                _selectedLayoutToken = GameLibraryService.WindowTokenMain;
            }

            WindowLayoutCanvas.Children.Clear();
            _layoutTiles.Clear();
            _tileBaseWidths.Clear();

            foreach (string token in _pendingLayoutOrder)
            {
                var (symbol, iconSize, shelfNumber, tooltip, baseWidth) = DescribeWindowToken(token);
                _tileBaseWidths[token] = baseWidth;

                UIElement content;
                var mainIcon = new Wpf.Ui.Controls.SymbolIcon
                {
                    Symbol = symbol,
                    FontSize = iconSize,
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    IsHitTestVisible = false
                };

                if (!string.IsNullOrEmpty(shelfNumber))
                {
                    var stack = new StackPanel
                    {
                        Orientation = Orientation.Vertical,
                        VerticalAlignment = VerticalAlignment.Center,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        IsHitTestVisible = false
                    };
                    stack.Children.Add(mainIcon);
                    stack.Children.Add(new TextBlock
                    {
                        Text = shelfNumber,
                        FontSize = 12,
                        FontWeight = FontWeights.Regular,
                        Margin = new Thickness(0, 4, 0, 0),
                        HorizontalAlignment = HorizontalAlignment.Center,
                        IsHitTestVisible = false
                    });
                    content = stack;
                }
                else
                {
                    content = mainIcon;
                }

                var tile = new Border
                {
                    CornerRadius = new CornerRadius(6),
                    BorderThickness = new Thickness(1),
                    Child = content,
                    Tag = token,
                    ToolTip = tooltip
                };

                tile.MouseLeftButtonDown += LayoutTile_MouseLeftButtonDown;
                tile.MouseMove += LayoutTile_MouseMove;
                tile.MouseLeftButtonUp += LayoutTile_MouseLeftButtonUp;
                tile.LostMouseCapture += LayoutTile_LostMouseCapture;

                _layoutTiles[token] = tile;
                WindowLayoutCanvas.Children.Add(tile);
            }

            UpdateLayoutTileStyles();
            PositionLayoutTiles();
            UpdateWindowLayoutActionBar();
        }

        private (Wpf.Ui.Controls.SymbolRegular Symbol, double IconSize, string? ShelfNumber, string Tooltip, double BaseWidth) DescribeWindowToken(string token)
        {
            if (string.Equals(token, GameLibraryService.WindowTokenMain, StringComparison.OrdinalIgnoreCase))
            {
                string label = LocalizationService.Get("Loc_App_WindowMain", "GameBox");
                return (Wpf.Ui.Controls.SymbolRegular.Games24, 30.0, null, label, 168.0);
            }

            if (string.Equals(token, GameLibraryService.WindowTokenAchievements, StringComparison.OrdinalIgnoreCase))
            {
                string label = LocalizationService.Get("Loc_App_WindowAchievements", "Achievements");
                return (Wpf.Ui.Controls.SymbolRegular.Trophy24, 24.0, null, label, 96.0);
            }

            if (token.StartsWith(GameLibraryService.WindowTokenShelfPrefix, StringComparison.OrdinalIgnoreCase) && _libraryService != null)
            {
                string shelfId = token.Substring(GameLibraryService.WindowTokenShelfPrefix.Length);
                var shelves = _libraryService.Config.Shelves ?? new List<ShelfConfig>();
                int idx = shelves.FindIndex(s => string.Equals(s.Id, shelfId, StringComparison.OrdinalIgnoreCase));
                int displayNum = idx >= 0 ? idx + 1 : 1;
                string defaultName = LocalizationService.Format("Loc_Shelves_DefaultNameFmt", "Shelf {0}", displayNum);
                string name = idx >= 0 && !string.IsNullOrWhiteSpace(shelves[idx].Name)
                    ? shelves[idx].Name.Trim()
                    : defaultName;

                return (Wpf.Ui.Controls.SymbolRegular.PanelRight24, 22.0, displayNum.ToString(), name, 58.0);
            }

            return (Wpf.Ui.Controls.SymbolRegular.Window24, 22.0, null, token, 72.0);
        }

        private void UpdateLayoutTileStyles()
        {
            foreach (var (token, tile) in _layoutTiles)
            {
                bool isSelected = string.Equals(token, _selectedLayoutToken, StringComparison.OrdinalIgnoreCase);
                string fgKey = isSelected ? "Theme_WindowsAccentForegroundBrush" : "Theme_TextPrimaryBrush";

                if (isSelected)
                {
                    tile.SetResourceReference(Border.BackgroundProperty, "Theme_WindowsAccentBrush");
                    tile.SetResourceReference(Border.BorderBrushProperty, "Theme_WindowsAccentBrush");
                }
                else
                {
                    tile.SetResourceReference(Border.BackgroundProperty, "Theme_ControlActiveBackgroundBrush");
                    tile.SetResourceReference(Border.BorderBrushProperty, "Theme_BorderMediumBrush");
                }

                if (tile.Child is Wpf.Ui.Controls.SymbolIcon singleIcon)
                {
                    singleIcon.SetResourceReference(Control.ForegroundProperty, fgKey);
                }
                else if (tile.Child is StackPanel stack)
                {
                    foreach (var child in stack.Children)
                    {
                        if (child is Wpf.Ui.Controls.SymbolIcon symIcon)
                            symIcon.SetResourceReference(Control.ForegroundProperty, fgKey);
                        else if (child is TextBlock tb)
                            tb.SetResourceReference(TextBlock.ForegroundProperty, fgKey);
                    }
                }
            }
        }

        private double ComputeLayoutScale(double availableWidth)
        {
            if (_pendingLayoutOrder.Count == 0 || availableWidth <= 0)
                return 1.0;

            double totalBase = _pendingLayoutOrder.Sum(t => _tileBaseWidths.TryGetValue(t, out double w) ? w : 72.0)
                             + Math.Max(0, _pendingLayoutOrder.Count - 1) * TileGap;

            double usable = Math.Max(120.0, availableWidth - (CanvasSidePadding * 2.0));
            return totalBase > usable ? usable / totalBase : 1.0;
        }

        private void PositionLayoutTiles(string? skipToken = null)
        {
            double canvasW = WindowLayoutCanvas.ActualWidth;
            double canvasH = WindowLayoutCanvas.ActualHeight;
            if (canvasW <= 0 || canvasH <= 0 || _pendingLayoutOrder.Count == 0)
                return;

            double scale = ComputeLayoutScale(canvasW);
            double tileHeight = Math.Round(TileBaseHeight * scale);
            double gap = TileGap * scale;

            double totalWidth = _pendingLayoutOrder.Sum(t => (_tileBaseWidths.TryGetValue(t, out double w) ? w : 72.0) * scale)
                              + Math.Max(0, _pendingLayoutOrder.Count - 1) * gap;

            double x = Math.Round((canvasW - totalWidth) / 2.0);
            double y = Math.Round((canvasH - tileHeight) / 2.0);

            foreach (string token in _pendingLayoutOrder)
            {
                if (!_layoutTiles.TryGetValue(token, out Border? tile))
                    continue;

                double w = Math.Round((_tileBaseWidths.TryGetValue(token, out double bw) ? bw : 72.0) * scale);
                tile.Width = w;
                tile.Height = tileHeight;

                if (!string.Equals(token, skipToken, StringComparison.OrdinalIgnoreCase))
                {
                    Canvas.SetLeft(tile, x);
                    Canvas.SetTop(tile, y);
                    Panel.SetZIndex(tile, 1);
                }

                x += w + gap;
            }
        }

        private void WindowLayoutCanvas_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            PositionLayoutTiles(skipToken: _draggingToken);
        }

        private void LayoutTile_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (sender is not Border tile || tile.Tag is not string token)
                return;

            _selectedLayoutToken = token;
            UpdateLayoutTileStyles();

            _draggingToken = token;
            _draggingTile = tile;
            _dragStartPointerX = e.GetPosition(WindowLayoutCanvas).X;
            _dragStartTileLeft = Canvas.GetLeft(tile);
            if (double.IsNaN(_dragStartTileLeft)) _dragStartTileLeft = 0;

            Panel.SetZIndex(tile, 20);
            tile.Opacity = 0.92;
            tile.CaptureMouse();
            e.Handled = true;
        }

        private void LayoutTile_MouseMove(object sender, MouseEventArgs e)
        {
            if (_draggingTile == null || _draggingToken == null || !ReferenceEquals(sender, _draggingTile))
                return;

            double pointerX = e.GetPosition(WindowLayoutCanvas).X;
            double deltaX = pointerX - _dragStartPointerX;
            double maxLeft = Math.Max(0, WindowLayoutCanvas.ActualWidth - _draggingTile.Width);
            double newLeft = Math.Clamp(_dragStartTileLeft + deltaX, 0, maxLeft);

            Canvas.SetLeft(_draggingTile, newLeft);

            // Check horizontal center against neighboring tiles to reorder live
            double dragCenterX = newLeft + (_draggingTile.Width / 2.0);
            int currentIdx = _pendingLayoutOrder.FindIndex(t => string.Equals(t, _draggingToken, StringComparison.OrdinalIgnoreCase));
            if (currentIdx < 0) return;

            int targetIdx = currentIdx;
            for (int i = 0; i < _pendingLayoutOrder.Count; i++)
            {
                if (i == currentIdx) continue;
                string otherToken = _pendingLayoutOrder[i];
                if (!_layoutTiles.TryGetValue(otherToken, out Border? otherTile)) continue;

                double otherCenterX = Canvas.GetLeft(otherTile) + (otherTile.Width / 2.0);
                if (i < currentIdx && dragCenterX < otherCenterX)
                {
                    targetIdx = i;
                    break;
                }
                if (i > currentIdx && dragCenterX > otherCenterX)
                {
                    targetIdx = i;
                }
            }

            if (targetIdx != currentIdx)
            {
                string moved = _pendingLayoutOrder[currentIdx];
                _pendingLayoutOrder.RemoveAt(currentIdx);
                _pendingLayoutOrder.Insert(targetIdx, moved);
                PositionLayoutTiles(skipToken: _draggingToken);
                UpdateWindowLayoutActionBar();
            }
        }

        private void LayoutTile_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (_draggingTile != null && ReferenceEquals(sender, _draggingTile))
            {
                _draggingTile.ReleaseMouseCapture();
                e.Handled = true;
            }
        }

        private void LayoutTile_LostMouseCapture(object sender, MouseEventArgs e)
        {
            if (_draggingTile != null)
            {
                _draggingTile.Opacity = 1.0;
            }

            _draggingToken = null;
            _draggingTile = null;
            PositionLayoutTiles();
            UpdateWindowLayoutActionBar();
        }

        private bool HasPendingLayoutChanges()
        {
            if (_pendingLayoutOrder.Count != _savedLayoutOrder.Count)
                return true;

            for (int i = 0; i < _pendingLayoutOrder.Count; i++)
            {
                if (!string.Equals(_pendingLayoutOrder[i], _savedLayoutOrder[i], StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        private void UpdateWindowLayoutActionBar()
        {
            WindowLayoutActionBar.Visibility = HasPendingLayoutChanges()
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        private void BtnApplyWindowLayout_Click(object sender, RoutedEventArgs e)
        {
            if (_libraryService is null) return;

            _libraryService.UpdateWindowLayoutOrder(_pendingLayoutOrder);
            _savedLayoutOrder = _libraryService.GetNormalizedWindowLayoutOrder();
            _pendingLayoutOrder = new List<string>(_savedLayoutOrder);
            PositionLayoutTiles();
            UpdateWindowLayoutActionBar();
        }

        private void BtnCancelWindowLayout_Click(object sender, RoutedEventArgs e)
        {
            _pendingLayoutOrder = new List<string>(_savedLayoutOrder);
            PositionLayoutTiles();
            UpdateWindowLayoutActionBar();
        }

        // =====================================================================
        // Theme & Footer Visibility Controls
        // =====================================================================

        private void SelectThemeByTag(string tag)
        {
            foreach (ComboBoxItem item in CmbTheme.Items)
            {
                if (string.Equals(item.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
                {
                    CmbTheme.SelectedItem = item;
                    return;
                }
            }

            if (CmbTheme.Items.Count > 0)
            {
                CmbTheme.SelectedIndex = 0;
            }
        }

        private void CmbTheme_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isLoading || _libraryService is null) return;
            if (CmbTheme.SelectedItem is not ComboBoxItem item) return;

            string preference = ThemeService.NormalizePreference(item.Tag?.ToString());
            _libraryService.Config.Theme = preference;
            _libraryService.Config.Save();

            ThemeService.ApplyTheme(preference);
        }

        private void TglShowAchievementIcons_Click(object sender, RoutedEventArgs e)
        {
            bool show = TglShowAchievementIcons.IsChecked == true;
            _libraryService?.UpdateShowAchievementIconsSetting(show);
        }

        private void TglFooterButtons_Click(object sender, RoutedEventArgs e)
        {
            if (_isLoading || _libraryService is null) return;

            _libraryService.UpdateFooterButtonsVisibility(
                showControllers: TglShowControllersOnFooter.IsChecked == true,
                showSync: TglShowSyncButton.IsChecked == true,
                showShelves: TglShowShelvesButton.IsChecked == true,
                showClose: TglShowCloseButton.IsChecked == true);
        }
    }
}
