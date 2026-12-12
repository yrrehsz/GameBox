using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using Wpf.Ui.Controls;
using GameBox.Library;
using GameBox.Services;

namespace GameBox
{
    public partial class ShelvesWindow : FluentWindow
    {
        private sealed class PinnedRowItem
        {
            public int Index { get; init; }
            public ShelfPin Pin { get; init; } = new();
            public string DisplayTitle { get; init; } = "";
            public string TargetLabel { get; init; } = "";
            public BitmapImage? IconImage { get; init; }
        }

        private sealed class LaunchTargetOption
        {
            public ShelfLaunchTarget Target { get; init; }
            public string Label { get; init; } = "";
            public override string ToString() => Label;
        }

        private readonly GameLibraryService _libraryService;
        private readonly List<ShelfConfig> _shelves;
        private List<UnifiedGame> _runnableGames = new();

        public ShelvesWindow(GameLibraryService libraryService)
        {
            InitializeComponent();
            _libraryService = libraryService;

            // Work on a deep-enough copy of the configured shelves so edits persist cleanly through SaveShelves.
            _shelves = (_libraryService.Config.Shelves ?? new List<ShelfConfig>())
                .Take(AppConfig.MaxShelves)
                .Select(s => new ShelfConfig
                {
                    Id = string.IsNullOrEmpty(s.Id) ? Guid.NewGuid().ToString("N") : s.Id,
                    Name = s.Name,
                    Pins = s.Pins.Select(p => new ShelfPin
                    {
                        GameId = p.GameId,
                        LaunchTarget = p.LaunchTarget
                    }).ToList()
                })
                .ToList();

            _libraryService.OnShelvesUpdated += HandleExternalShelvesUpdated;
            LocalizationService.LanguageChanged += OnLanguageChanged;
            Closed += (_, _) =>
            {
                _libraryService.OnShelvesUpdated -= HandleExternalShelvesUpdated;
                LocalizationService.LanguageChanged -= OnLanguageChanged;
            };

            LoadAvailableGames();
            RefreshShelfList(selectIndex: _shelves.Count > 0 ? 0 : -1);
        }

        private void OnLanguageChanged(string _)
        {
            TxtShelfCount.Text = LocalizationService.Format("Loc_Shelves_CountFmt", "Shelves ({0} / {1})", _shelves.Count, AppConfig.MaxShelves);
            UpdateLaunchTargetOptions();
            RefreshPinnedGamesList();
        }

        private void HandleExternalShelvesUpdated()
        {
            // Refresh pin thumbnails once SteamGridDB icons finish downloading in the background.
            if (Dispatcher.CheckAccess())
            {
                RefreshPinnedGamesList();
            }
            else if (!Dispatcher.HasShutdownStarted)
            {
                Dispatcher.BeginInvoke(RefreshPinnedGamesList);
            }
        }

        private void LoadAvailableGames()
        {
            _runnableGames = _libraryService.GetAllGames()
                .Where(g => g.IsRunnable)
                .ToList();

            CmbAvailableGames.ItemsSource = _runnableGames;
            if (_runnableGames.Count > 0)
            {
                CmbAvailableGames.SelectedIndex = 0;
            }
            UpdateLaunchTargetOptions();
        }

        private void RefreshShelfList(int selectIndex)
        {
            LstShelves.ItemsSource = null;
            LstShelves.ItemsSource = _shelves;

            TxtShelfCount.Text = LocalizationService.Format("Loc_Shelves_CountFmt", "Shelves ({0} / {1})", _shelves.Count, AppConfig.MaxShelves);
            BtnNewShelf.IsEnabled = _shelves.Count < AppConfig.MaxShelves;

            if (selectIndex >= 0 && selectIndex < _shelves.Count)
            {
                LstShelves.SelectedIndex = selectIndex;
            }
            else if (_shelves.Count > 0)
            {
                LstShelves.SelectedIndex = 0;
            }
            else
            {
                LstShelves.SelectedIndex = -1;
                UpdateEditorVisibility();
            }
        }

        private bool _isUpdatingShelfName;

        private ShelfConfig? SelectedShelf => LstShelves.SelectedItem as ShelfConfig;

        private void UpdateEditorVisibility()
        {
            ShelfConfig? shelf = SelectedShelf;
            bool hasSelection = shelf != null;

            BtnDeleteShelf.IsEnabled = hasSelection;
            EmptyStatePanel.Visibility = hasSelection ? Visibility.Collapsed : Visibility.Visible;
            EditorPanel.Visibility = hasSelection ? Visibility.Visible : Visibility.Collapsed;

            if (shelf != null)
            {
                _isUpdatingShelfName = true;
                TxtShelfName.Text = shelf.Name;
                _isUpdatingShelfName = false;
                UpdateShelfNameCounter(shelf.Name);
                RefreshPinnedGamesList();
            }
        }

        private void RefreshPinnedGamesList()
        {
            ShelfConfig? shelf = SelectedShelf;
            if (shelf == null) return;

            var rows = new List<PinnedRowItem>();
            for (int i = 0; i < shelf.Pins.Count; i++)
            {
                ShelfPin pin = shelf.Pins[i];
                UnifiedGame? game = _libraryService.FindGameById(pin.GameId);
                string title = game?.DisplayTitle ?? pin.GameId;
                string modDefault = LocalizationService.Get("Loc_Card_PlayModdedDefault", "Play Modded");
                string targetLabel = pin.LaunchTarget == ShelfLaunchTarget.Secondary
                    ? LocalizationService.Format("Loc_Shelves_SecondaryLauncherFmt", "Secondary launcher ({0})", string.IsNullOrEmpty(game?.ModDisplayName) ? modDefault : game!.ModDisplayName)
                    : LocalizationService.Get("Loc_Shelves_PrimaryLauncherLabel", "Primary launcher");

                rows.Add(new PinnedRowItem
                {
                    Index = i,
                    Pin = pin,
                    DisplayTitle = title,
                    TargetLabel = targetLabel,
                    IconImage = game?.IconImage
                });
            }

            PinnedGamesList.ItemsSource = null;
            PinnedGamesList.ItemsSource = rows;
            TxtNoPinsHint.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void UpdateLaunchTargetOptions()
        {
            var options = new List<LaunchTargetOption>();
            if (CmbAvailableGames.SelectedItem is UnifiedGame game)
            {
                if (!string.IsNullOrEmpty(game.LaunchCommand))
                {
                    options.Add(new LaunchTargetOption
                    {
                        Target = ShelfLaunchTarget.Primary,
                        Label = LocalizationService.Get("Loc_Shelves_PrimaryOption", "Primary")
                    });
                }

                if (!string.IsNullOrEmpty(game.ModLaunchCommand))
                {
                    options.Add(new LaunchTargetOption
                    {
                        Target = ShelfLaunchTarget.Secondary,
                        Label = LocalizationService.Format("Loc_Shelves_SecondaryOptionFmt", "Secondary ({0})", game.ModDisplayName)
                    });
                }
            }

            CmbLaunchTarget.ItemsSource = options;
            CmbLaunchTarget.IsEnabled = options.Count > 0;
            BtnPinGame.IsEnabled = options.Count > 0;
            if (options.Count > 0)
            {
                CmbLaunchTarget.SelectedIndex = 0;
            }
        }

        private void PersistShelves()
        {
            _libraryService.SaveShelves(_shelves);
        }

        // =====================================================================
        // UI Event Handlers
        // =====================================================================

        private void LstShelves_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            UpdateEditorVisibility();
        }

        private void BtnNewShelf_Click(object sender, RoutedEventArgs e)
        {
            if (_shelves.Count >= AppConfig.MaxShelves) return;

            var shelf = new ShelfConfig
            {
                Name = LocalizationService.Format("Loc_Shelves_DefaultNameFmt", "Shelf {0}", _shelves.Count + 1)
            };
            _shelves.Add(shelf);

            PersistShelves();
            RefreshShelfList(selectIndex: _shelves.Count - 1);
            TxtShelfName.Focus();
            TxtShelfName.SelectAll();
        }

        private void BtnDeleteShelf_Click(object sender, RoutedEventArgs e)
        {
            int idx = LstShelves.SelectedIndex;
            if (idx < 0 || idx >= _shelves.Count) return;

            _shelves.RemoveAt(idx);
            PersistShelves();
            RefreshShelfList(selectIndex: Math.Min(idx, _shelves.Count - 1));
        }

        private void UpdateShelfNameCounter(string? text)
        {
            int len = text?.Length ?? 0;
            TxtShelfNameCounter.Text = $"{len} / {AppConfig.MaxShelfNameLength}";
        }

        private void TxtShelfName_TextChanged(object sender, TextChangedEventArgs e)
        {
            UpdateShelfNameCounter(TxtShelfName.Text);
            if (_isUpdatingShelfName) return;

            int idx = LstShelves.SelectedIndex;
            if (idx < 0 || idx >= _shelves.Count) return;

            string trimmed = TxtShelfName.Text.Trim();
            if (string.IsNullOrEmpty(trimmed)) return;

            if (trimmed.Length > AppConfig.MaxShelfNameLength)
                trimmed = trimmed.Substring(0, AppConfig.MaxShelfNameLength);

            if (!string.Equals(_shelves[idx].Name, trimmed, StringComparison.Ordinal))
            {
                _shelves[idx].Name = trimmed;
                LstShelves.Items.Refresh();
                PersistShelves();
            }
        }

        private void TxtShelfName_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                CommitShelfRename();
                e.Handled = true;
            }
        }

        private void TxtShelfName_LostFocus(object sender, RoutedEventArgs e)
        {
            CommitShelfRename();
        }

        private void CommitShelfRename()
        {
            if (_isUpdatingShelfName) return;

            int idx = LstShelves.SelectedIndex;
            if (idx < 0 || idx >= _shelves.Count) return;

            string name = TxtShelfName.Text.Trim();
            if (name.Length > AppConfig.MaxShelfNameLength)
                name = name.Substring(0, AppConfig.MaxShelfNameLength);
            if (string.IsNullOrEmpty(name))
                name = LocalizationService.Format("Loc_Shelves_DefaultNameFmt", "Shelf {0}", idx + 1);

            if (TxtShelfName.Text != name)
            {
                _isUpdatingShelfName = true;
                TxtShelfName.Text = name;
                _isUpdatingShelfName = false;
                UpdateShelfNameCounter(name);
            }

            if (!string.Equals(_shelves[idx].Name, name, StringComparison.Ordinal))
            {
                _shelves[idx].Name = name;
                LstShelves.Items.Refresh();
                PersistShelves();
            }
        }

        private void CmbAvailableGames_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            UpdateLaunchTargetOptions();
        }

        private void BtnPinGame_Click(object sender, RoutedEventArgs e)
        {
            ShelfConfig? shelf = SelectedShelf;
            if (shelf == null) return;
            if (CmbAvailableGames.SelectedItem is not UnifiedGame game) return;
            if (CmbLaunchTarget.SelectedItem is not LaunchTargetOption opt) return;

            // Avoid duplicate pin for the same game + launch target on the same shelf.
            bool alreadyPinned = shelf.Pins.Any(p =>
                p.GameId.Equals(game.NormalizedId, StringComparison.OrdinalIgnoreCase) &&
                p.LaunchTarget == opt.Target);

            if (!alreadyPinned)
            {
                shelf.Pins.Add(new ShelfPin
                {
                    GameId = game.NormalizedId,
                    LaunchTarget = opt.Target
                });
                PersistShelves();
                RefreshPinnedGamesList();
            }
        }

        private void BtnMovePinUp_Click(object sender, RoutedEventArgs e)
        {
            ShelfConfig? shelf = SelectedShelf;
            if (shelf == null || sender is not FrameworkElement fe || fe.Tag is not PinnedRowItem row) return;

            int idx = row.Index;
            if (idx <= 0 || idx >= shelf.Pins.Count) return;

            (shelf.Pins[idx - 1], shelf.Pins[idx]) = (shelf.Pins[idx], shelf.Pins[idx - 1]);
            PersistShelves();
            RefreshPinnedGamesList();
        }

        private void BtnMovePinDown_Click(object sender, RoutedEventArgs e)
        {
            ShelfConfig? shelf = SelectedShelf;
            if (shelf == null || sender is not FrameworkElement fe || fe.Tag is not PinnedRowItem row) return;

            int idx = row.Index;
            if (idx < 0 || idx >= shelf.Pins.Count - 1) return;

            (shelf.Pins[idx], shelf.Pins[idx + 1]) = (shelf.Pins[idx + 1], shelf.Pins[idx]);
            PersistShelves();
            RefreshPinnedGamesList();
        }

        private void BtnRemovePin_Click(object sender, RoutedEventArgs e)
        {
            ShelfConfig? shelf = SelectedShelf;
            if (shelf == null || sender is not FrameworkElement fe || fe.Tag is not PinnedRowItem row) return;

            int idx = row.Index;
            if (idx < 0 || idx >= shelf.Pins.Count) return;

            shelf.Pins.RemoveAt(idx);
            PersistShelves();
            RefreshPinnedGamesList();
        }
    }
}
