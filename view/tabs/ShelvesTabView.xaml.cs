using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using GameBox.Library;
using GameBox.Services;

namespace GameBox.Views
{
    public partial class ShelvesTabView : UserControl
    {
        private GameLibraryService? _libraryService;
        private bool _isLoading;
        private List<ShelfConfig> _shelves = new();
        private List<UnifiedGame> _runnableGames = new();
        private readonly ObservableCollection<ShelfEditorViewModel> _shelfViewModels = new();

        public ShelvesTabView()
        {
            InitializeComponent();
            ShelvesList.ItemsSource = _shelfViewModels;
            LocalizationService.LanguageChanged += OnLanguageChanged;
            Unloaded += (_, _) => LocalizationService.LanguageChanged -= OnLanguageChanged;
        }

        /// <summary>Binds the tab to the shared library service and loads all configured shelves.</summary>
        public void Initialize(GameLibraryService libraryService)
        {
            _libraryService = libraryService;
            _isLoading = true;
            TglShowShelves.IsChecked = _libraryService.Config.ShowShelves;
            _isLoading = false;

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
            LoadRunnableGames();
            RebuildShelfViewModels();
        }

        /// <summary>Refreshes available runnable games and pinned row previews after library/sync changes.</summary>
        public void RefreshLibraryData()
        {
            if (_libraryService is null) return;
            LoadRunnableGames();
            foreach (var vm in _shelfViewModels)
            {
                vm.UpdateAvailableGames(_runnableGames);
                vm.RefreshPinnedRows();
            }
        }

        private void TglShowShelves_Click(object sender, RoutedEventArgs e)
        {
            if (_isLoading || _libraryService is null) return;
            _libraryService.UpdateShowShelvesSetting(TglShowShelves.IsChecked == true);
        }

        private void OnLanguageChanged(string _)
        {
            UpdateHeaderState();
            foreach (var vm in _shelfViewModels)
            {
                vm.RefreshLocalizedLabels();
            }
        }

        private void LoadRunnableGames()
        {
            if (_libraryService is null) return;
            _runnableGames = _libraryService.GetAllGames()
                .Where(g => g.IsRunnable)
                .OrderBy(g => g.DisplayTitle, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private void RebuildShelfViewModels(int? expandIndex = null)
        {
            if (_libraryService is null) return;

            var expandedIds = new HashSet<string>(
                _shelfViewModels.Where(vm => vm.IsExpanded).Select(vm => vm.Model.Id),
                StringComparer.OrdinalIgnoreCase);

            _shelfViewModels.Clear();
            for (int i = 0; i < _shelves.Count; i++)
            {
                ShelfConfig shelf = _shelves[i];
                bool shouldExpand = expandIndex.HasValue
                    ? i == expandIndex.Value
                    : expandedIds.Contains(shelf.Id);

                var vm = new ShelfEditorViewModel(
                    shelf,
                    i,
                    _libraryService,
                    _runnableGames,
                    PersistShelves,
                    shouldExpand);
                _shelfViewModels.Add(vm);
            }

            UpdateHeaderState();
        }

        private void UpdateHeaderState()
        {
            TxtShelfCount.Text = LocalizationService.Format(
                "Loc_Shelves_CountFmt",
                "{0} / {1} shelves",
                _shelves.Count,
                AppConfig.MaxShelves);

            BtnNewShelf.IsEnabled = _shelves.Count < AppConfig.MaxShelves;
            EmptyStatePanel.Visibility = _shelves.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void PersistShelves()
        {
            _libraryService?.SaveShelves(_shelves);
        }

        // =====================================================================
        // UI Event Handlers
        // =====================================================================

        private void BtnNewShelf_Click(object sender, RoutedEventArgs e)
        {
            if (_libraryService is null || _shelves.Count >= AppConfig.MaxShelves) return;

            var shelf = new ShelfConfig
            {
                Name = LocalizationService.Format("Loc_Shelves_DefaultNameFmt", "Shelf {0}", _shelves.Count + 1)
            };
            _shelves.Add(shelf);

            PersistShelves();
            RebuildShelfViewModels(expandIndex: _shelves.Count - 1);
        }

        private void BtnDeleteShelf_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not FrameworkElement { Tag: ShelfEditorViewModel vm }) return;

            int idx = _shelves.IndexOf(vm.Model);
            if (idx < 0) return;

            _shelves.RemoveAt(idx);
            PersistShelves();
            RebuildShelfViewModels();
        }

        private void TxtShelfName_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter && sender is FrameworkElement { Tag: ShelfEditorViewModel vm })
            {
                vm.CommitName();
                e.Handled = true;
            }
        }

        private void TxtShelfName_LostFocus(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement { Tag: ShelfEditorViewModel vm })
            {
                vm.CommitName();
            }
        }

        private void BtnPinGame_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not FrameworkElement { Tag: ShelfEditorViewModel vm }) return;
            vm.PinSelectedGame();
        }

        private void BtnMovePinUp_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not FrameworkElement { Tag: PinnedRowItem row }) return;
            row.Owner.MovePin(row.Index, -1);
        }

        private void BtnMovePinDown_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not FrameworkElement { Tag: PinnedRowItem row }) return;
            row.Owner.MovePin(row.Index, +1);
        }

        private void BtnRemovePin_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not FrameworkElement { Tag: PinnedRowItem row }) return;
            row.Owner.RemovePin(row.Index);
        }

        // =====================================================================
        // View Models
        // =====================================================================

        internal sealed class LaunchTargetOption
        {
            public ShelfLaunchTarget Target { get; init; }
            public string Label { get; init; } = "";
            public override string ToString() => Label;
        }

        internal sealed class PinnedRowItem
        {
            public required ShelfEditorViewModel Owner { get; init; }
            public int Index { get; init; }
            public string DisplayTitle { get; init; } = "";
            public string TargetLabel { get; init; } = "";
            public BitmapImage? IconImage { get; init; }
        }

        internal sealed class ShelfEditorViewModel : INotifyPropertyChanged
        {
            private readonly GameLibraryService _libraryService;
            private readonly Action _persistAction;
            private readonly int _shelfIndex;

            private bool _isExpanded;
            private string _editableName;
            private bool _suppressNameUpdate;
            private UnifiedGame? _selectedGame;
            private LaunchTargetOption? _selectedLaunchTarget;

            public ShelfConfig Model { get; }
            public ObservableCollection<UnifiedGame> AvailableGames { get; } = new();
            public ObservableCollection<LaunchTargetOption> LaunchTargetOptions { get; } = new();
            public ObservableCollection<PinnedRowItem> PinnedRows { get; } = new();

            public event PropertyChangedEventHandler? PropertyChanged;

            public ShelfEditorViewModel(
                ShelfConfig model,
                int shelfIndex,
                GameLibraryService libraryService,
                List<UnifiedGame> runnableGames,
                Action persistAction,
                bool isExpanded)
            {
                Model = model;
                _shelfIndex = shelfIndex;
                _libraryService = libraryService;
                _persistAction = persistAction;
                _isExpanded = isExpanded;
                _editableName = model.Name;

                UpdateAvailableGames(runnableGames);
                RefreshPinnedRows();
            }

            public bool IsExpanded
            {
                get => _isExpanded;
                set
                {
                    if (_isExpanded == value) return;
                    _isExpanded = value;
                    OnPropertyChanged(nameof(IsExpanded));
                }
            }

            public string HeaderTitle => string.IsNullOrWhiteSpace(Model.Name)
                ? LocalizationService.Format("Loc_Shelves_DefaultNameFmt", "Shelf {0}", _shelfIndex + 1)
                : Model.Name;

            public string NameCounterText => $"{(_editableName?.Length ?? 0)} / {AppConfig.MaxShelfNameLength}";

            public string EditableName
            {
                get => _editableName;
                set
                {
                    string next = value ?? string.Empty;
                    if (next == _editableName) return;

                    _editableName = next;
                    OnPropertyChanged(nameof(EditableName));
                    OnPropertyChanged(nameof(NameCounterText));

                    if (_suppressNameUpdate) return;

                    string trimmed = next.Trim();
                    if (string.IsNullOrEmpty(trimmed)) return;

                    if (trimmed.Length > AppConfig.MaxShelfNameLength)
                        trimmed = trimmed.Substring(0, AppConfig.MaxShelfNameLength);

                    if (!string.Equals(Model.Name, trimmed, StringComparison.Ordinal))
                    {
                        Model.Name = trimmed;
                        OnPropertyChanged(nameof(HeaderTitle));
                        _persistAction();
                    }
                }
            }

            public UnifiedGame? SelectedGame
            {
                get => _selectedGame;
                set
                {
                    if (ReferenceEquals(_selectedGame, value)) return;
                    _selectedGame = value;
                    OnPropertyChanged(nameof(SelectedGame));
                    RebuildLaunchTargetOptions();
                }
            }

            public LaunchTargetOption? SelectedLaunchTarget
            {
                get => _selectedLaunchTarget;
                set
                {
                    if (ReferenceEquals(_selectedLaunchTarget, value)) return;
                    _selectedLaunchTarget = value;
                    OnPropertyChanged(nameof(SelectedLaunchTarget));
                }
            }

            public bool CanPinSelectedGame => LaunchTargetOptions.Count > 0;
            public Visibility NoPinsVisibility => PinnedRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            public void CommitName()
            {
                string name = (_editableName ?? string.Empty).Trim();
                if (name.Length > AppConfig.MaxShelfNameLength)
                    name = name.Substring(0, AppConfig.MaxShelfNameLength);
                if (string.IsNullOrEmpty(name))
                    name = LocalizationService.Format("Loc_Shelves_DefaultNameFmt", "Shelf {0}", _shelfIndex + 1);

                if (_editableName != name)
                {
                    _suppressNameUpdate = true;
                    _editableName = name;
                    _suppressNameUpdate = false;
                    OnPropertyChanged(nameof(EditableName));
                    OnPropertyChanged(nameof(NameCounterText));
                }

                if (!string.Equals(Model.Name, name, StringComparison.Ordinal))
                {
                    Model.Name = name;
                    OnPropertyChanged(nameof(HeaderTitle));
                    _persistAction();
                }
            }

            public void UpdateAvailableGames(List<UnifiedGame> runnableGames)
            {
                string? previousId = _selectedGame?.NormalizedId;
                AvailableGames.Clear();
                foreach (var g in runnableGames)
                    AvailableGames.Add(g);

                UnifiedGame? next = previousId != null
                    ? AvailableGames.FirstOrDefault(g => string.Equals(g.NormalizedId, previousId, StringComparison.OrdinalIgnoreCase))
                    : null;
                SelectedGame = next ?? AvailableGames.FirstOrDefault();
                RebuildLaunchTargetOptions();
            }

            public void RefreshLocalizedLabels()
            {
                OnPropertyChanged(nameof(HeaderTitle));
                RebuildLaunchTargetOptions();
                RefreshPinnedRows();
            }

            public void RefreshPinnedRows()
            {
                PinnedRows.Clear();
                string modDefault = LocalizationService.Get("Loc_Card_PlayModdedDefault", "Play Modded");

                for (int i = 0; i < Model.Pins.Count; i++)
                {
                    ShelfPin pin = Model.Pins[i];
                    UnifiedGame? game = _libraryService.FindGameById(pin.GameId);
                    string title = game?.DisplayTitle ?? pin.GameId;
                    string targetLabel = pin.LaunchTarget == ShelfLaunchTarget.Secondary
                        ? LocalizationService.Format("Loc_Shelves_SecondaryLauncherFmt", "Secondary launcher ({0})", string.IsNullOrEmpty(game?.ModDisplayName) ? modDefault : game!.ModDisplayName)
                        : LocalizationService.Get("Loc_Shelves_PrimaryLauncherLabel", "Primary launcher");

                    PinnedRows.Add(new PinnedRowItem
                    {
                        Owner = this,
                        Index = i,
                        DisplayTitle = title,
                        TargetLabel = targetLabel,
                        IconImage = game?.IconImage
                    });
                }

                OnPropertyChanged(nameof(NoPinsVisibility));
            }

            public void PinSelectedGame()
            {
                if (_selectedGame == null || _selectedLaunchTarget == null) return;

                bool alreadyPinned = Model.Pins.Any(p =>
                    p.GameId.Equals(_selectedGame.NormalizedId, StringComparison.OrdinalIgnoreCase) &&
                    p.LaunchTarget == _selectedLaunchTarget.Target);

                if (alreadyPinned) return;

                Model.Pins.Add(new ShelfPin
                {
                    GameId = _selectedGame.NormalizedId,
                    LaunchTarget = _selectedLaunchTarget.Target
                });

                _persistAction();
                RefreshPinnedRows();
            }

            public void MovePin(int index, int delta)
            {
                int targetIndex = index + delta;
                if (index < 0 || index >= Model.Pins.Count || targetIndex < 0 || targetIndex >= Model.Pins.Count)
                    return;

                (Model.Pins[index], Model.Pins[targetIndex]) = (Model.Pins[targetIndex], Model.Pins[index]);
                _persistAction();
                RefreshPinnedRows();
            }

            public void RemovePin(int index)
            {
                if (index < 0 || index >= Model.Pins.Count) return;

                Model.Pins.RemoveAt(index);
                _persistAction();
                RefreshPinnedRows();
            }

            private void RebuildLaunchTargetOptions()
            {
                ShelfLaunchTarget? previousTarget = _selectedLaunchTarget?.Target;
                LaunchTargetOptions.Clear();

                if (_selectedGame != null)
                {
                    if (!string.IsNullOrEmpty(_selectedGame.LaunchCommand))
                    {
                        LaunchTargetOptions.Add(new LaunchTargetOption
                        {
                            Target = ShelfLaunchTarget.Primary,
                            Label = LocalizationService.Get("Loc_Shelves_PrimaryOption", "Primary")
                        });
                    }

                    if (!string.IsNullOrEmpty(_selectedGame.ModLaunchCommand))
                    {
                        LaunchTargetOptions.Add(new LaunchTargetOption
                        {
                            Target = ShelfLaunchTarget.Secondary,
                            Label = LocalizationService.Format("Loc_Shelves_SecondaryOptionFmt", "Secondary ({0})", _selectedGame.ModDisplayName)
                        });
                    }
                }

                SelectedLaunchTarget = previousTarget.HasValue
                    ? LaunchTargetOptions.FirstOrDefault(o => o.Target == previousTarget.Value) ?? LaunchTargetOptions.FirstOrDefault()
                    : LaunchTargetOptions.FirstOrDefault();

                OnPropertyChanged(nameof(CanPinSelectedGame));
            }

            private void OnPropertyChanged(string propertyName) =>
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }
}
