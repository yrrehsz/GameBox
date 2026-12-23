using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using GameBox.Library;
using GameBox.Services;

namespace GameBox.Views
{
    public partial class ControllerTabView : UserControl
    {
        private static readonly (string Name, string Uri)[] DualSenseIconOptions =
        {
            ("White",      "pack://application:,,,/assets/icons/controllers/dualsense/white.png"),
            ("Black",      "pack://application:,,,/assets/icons/controllers/dualsense/black.png"),
            ("Red",        "pack://application:,,,/assets/icons/controllers/dualsense/red.png"),
            ("Bordeaux",   "pack://application:,,,/assets/icons/controllers/dualsense/bordeaux.png"),
            ("Pink",       "pack://application:,,,/assets/icons/controllers/dualsense/pink.png"),
            ("Purple",     "pack://application:,,,/assets/icons/controllers/dualsense/purple.png"),
            ("Blue",       "pack://application:,,,/assets/icons/controllers/dualsense/blue.png"),
            ("Light Blue", "pack://application:,,,/assets/icons/controllers/dualsense/lightblue.png"),
            ("Teal",       "pack://application:,,,/assets/icons/controllers/dualsense/teal.png"),
            ("Green",      "pack://application:,,,/assets/icons/controllers/dualsense/green.png"),
            ("Lime",       "pack://application:,,,/assets/icons/controllers/dualsense/lime.png"),
            ("Yellow",     "pack://application:,,,/assets/icons/controllers/dualsense/yellow.png"),
            ("Orange",     "pack://application:,,,/assets/icons/controllers/dualsense/orange.png"),
            ("Brown",      "pack://application:,,,/assets/icons/controllers/dualsense/brown.png"),
        };

        private static readonly (string Name, string Uri)[] XboxIconOptions =
        {
            ("Black",      "pack://application:,,,/assets/icons/controllers/xbox/black.png"),
            ("White",      "pack://application:,,,/assets/icons/controllers/xbox/white.png"),
            ("Red",        "pack://application:,,,/assets/icons/controllers/xbox/red.png"),
            ("Pink",       "pack://application:,,,/assets/icons/controllers/xbox/pink.png"),
            ("Purple",     "pack://application:,,,/assets/icons/controllers/xbox/purple.png"),
            ("Blue",       "pack://application:,,,/assets/icons/controllers/xbox/blue.png"),
            ("Light Blue", "pack://application:,,,/assets/icons/controllers/xbox/lightblue.png"),
            ("Green",      "pack://application:,,,/assets/icons/controllers/xbox/green.png"),
            ("Yellow",     "pack://application:,,,/assets/icons/controllers/xbox/yellow.png"),
            ("Orange",     "pack://application:,,,/assets/icons/controllers/xbox/orange.png"),
        };

        private static readonly (string Name, string Uri)[] ProControllerIconOptions =
        {
            ("Black",           "pack://application:,,,/assets/icons/controllers/procontroller/black.png"),
            ("Grey",            "pack://application:,,,/assets/icons/controllers/procontroller/grey.png"),
            ("White",           "pack://application:,,,/assets/icons/controllers/procontroller/white.png"),
            ("Black & White",   "pack://application:,,,/assets/icons/controllers/procontroller/blackwhite.png"),
            ("Red",             "pack://application:,,,/assets/icons/controllers/procontroller/red.png"),
            ("Light Blue & Red","pack://application:,,,/assets/icons/controllers/procontroller/lightbluered.png"),
            ("Green & Pink",    "pack://application:,,,/assets/icons/controllers/procontroller/greenpink.png"),
            ("Blue & Yellow",   "pack://application:,,,/assets/icons/controllers/procontroller/blueyellow.png"),
            ("Purple & Yellow", "pack://application:,,,/assets/icons/controllers/procontroller/purpleyellow.png"),
        };

        private GameLibraryService? _libraryService;
        private readonly List<RadioButton> _allIconTiles = new();
        private string _selectedCustomizeControllerId = "";
        private string _selectedPrimaryControllerId = "";
        private bool _isLoading;

        public ControllerTabView()
        {
            InitializeComponent();
            BuildIconPickerGrids();
            LocalizationService.LanguageChanged += OnLanguageChanged;
            Unloaded += OnUnloaded;
        }

        /// <summary>Binds the tab to the shared library service and restores saved controller settings.</summary>
        public void Initialize(GameLibraryService libraryService)
        {
            if (_libraryService != null)
                _libraryService.OnKnownControllersUpdated -= OnKnownControllersUpdated;

            _libraryService = libraryService;
            _libraryService.OnKnownControllersUpdated += OnKnownControllersUpdated;
            LoadSettings();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            LocalizationService.LanguageChanged -= OnLanguageChanged;
            if (_libraryService != null)
                _libraryService.OnKnownControllersUpdated -= OnKnownControllersUpdated;
        }

        private void OnLanguageChanged(string _)
        {
            if (Dispatcher.CheckAccess()) RefreshControllerLists();
            else if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(RefreshControllerLists);
        }

        private void OnKnownControllersUpdated()
        {
            if (Dispatcher.CheckAccess()) RefreshControllerLists();
            else if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(RefreshControllerLists);
        }

        private void LoadSettings()
        {
            if (_libraryService is null) return;

            _isLoading = true;
            try
            {
                TglEnableCursorMode.IsChecked = _libraryService.Config.EnableControllerCursorMode;
                TglOnlyPrimaryController.IsChecked = _libraryService.Config.OnlyPrimaryControllerControlsApp;
                RefreshControllerLists();
            }
            finally
            {
                _isLoading = false;
            }
        }

        private void BuildIconPickerGrids()
        {
            _allIconTiles.Clear();
            PopulateIconGrid(PanelDualSenseIcons, DualSenseIconOptions);
            PopulateIconGrid(PanelXboxIcons, XboxIconOptions);
            PopulateIconGrid(PanelProControllerIcons, ProControllerIconOptions);
        }

        private void PopulateIconGrid(WrapPanel panel, (string Name, string Uri)[] options)
        {
            panel.Children.Clear();
            var tileStyle = FindResource("ControllerIconTileRadio") as Style;

            foreach (var (name, uri) in options)
            {
                var img = new Image
                {
                    Source = LoadPackBitmap(uri),
                    Stretch = Stretch.Uniform,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);

                var radio = new RadioButton
                {
                    Style = tileStyle,
                    Content = img,
                    Tag = uri,
                    ToolTip = name
                };
                radio.Checked += IconTile_Checked;

                panel.Children.Add(radio);
                _allIconTiles.Add(radio);
            }
        }

        private static BitmapImage? LoadPackBitmap(string uri)
        {
            try
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.UriSource = new Uri(uri, UriKind.Absolute);
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.EndInit();
                bmp.Freeze();
                return bmp;
            }
            catch
            {
                return null;
            }
        }

        private List<KnownControllerEntry> GetOrderedKnownControllers()
        {
            if (_libraryService is null) return new List<KnownControllerEntry>();

            return (_libraryService.Config.KnownControllers ?? new List<KnownControllerEntry>())
                .OrderByDescending(k => _libraryService.IsControllerCurrentlyConnected(k.Id))
                .ThenByDescending(k => k.LastSeenUtc)
                .ToList();
        }

        private Dictionary<string, int> GetDuplicateNameCounts(List<KnownControllerEntry> known) =>
            known.GroupBy(k => k.EffectiveName, StringComparer.OrdinalIgnoreCase)
                 .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

        private string FormatControllerLabel(KnownControllerEntry entry, Dictionary<string, int> nameCounts, bool includeConnectedSuffix)
        {
            string displayName = entry.EffectiveName;
            string label = displayName;
            if (nameCounts.TryGetValue(displayName, out int count) && count > 1)
            {
                string shortId = entry.Id.Length > 4 ? entry.Id.Substring(entry.Id.Length - 4) : entry.Id;
                label = $"{displayName} ({shortId})";
            }

            if (includeConnectedSuffix && _libraryService != null && _libraryService.IsControllerCurrentlyConnected(entry.Id))
            {
                string connectedSuffix = LocalizationService.Get("Loc_Ctrl_ConnectedSuffix", "Connected");
                label = $"{label} • {connectedSuffix}";
            }

            return label;
        }

        private void RefreshControllerLists()
        {
            if (_libraryService is null) return;

            bool prevLoading = _isLoading;
            _isLoading = true;
            try
            {
                var known = GetOrderedKnownControllers();
                var nameCounts = GetDuplicateNameCounts(known);

                PopulateCustomizeControllerSelector(known, nameCounts);
                PopulatePrimaryControllerOptions(known, nameCounts);
            }
            finally
            {
                _isLoading = prevLoading;
            }
        }

        private void PopulateCustomizeControllerSelector(List<KnownControllerEntry> known, Dictionary<string, int> nameCounts)
        {
            if (_libraryService is null) return;

            CmbCustomizeController.Items.Clear();

            if (known.Count == 0)
            {
                _selectedCustomizeControllerId = "";
                CmbCustomizeController.IsEnabled = false;
                BtnPrevController.IsEnabled = false;
                BtnNextController.IsEnabled = false;
                UpdateSelectedControllerPreview(null, nameCounts);
                return;
            }

            CmbCustomizeController.IsEnabled = true;
            BtnPrevController.IsEnabled = known.Count > 1;
            BtnNextController.IsEnabled = known.Count > 1;

            ComboBoxItem? toSelect = null;
            foreach (var entry in known)
            {
                var item = new ComboBoxItem
                {
                    Content = FormatControllerLabel(entry, nameCounts, includeConnectedSuffix: true),
                    Tag = entry,
                    ToolTip = entry.Id
                };
                CmbCustomizeController.Items.Add(item);

                if (!string.IsNullOrEmpty(_selectedCustomizeControllerId) &&
                    string.Equals(entry.Id, _selectedCustomizeControllerId, StringComparison.OrdinalIgnoreCase))
                {
                    toSelect = item;
                }
            }

            // Default selection: currently connected primary controller, else first connected, else most recent
            if (toSelect == null)
            {
                string savedPrimaryId = _libraryService.Config.PrimaryControllerId ?? "";
                if (!string.IsNullOrEmpty(savedPrimaryId) && _libraryService.IsControllerCurrentlyConnected(savedPrimaryId))
                {
                    toSelect = CmbCustomizeController.Items.OfType<ComboBoxItem>()
                        .FirstOrDefault(i => i.Tag is KnownControllerEntry e &&
                            string.Equals(e.Id, savedPrimaryId, StringComparison.OrdinalIgnoreCase));
                }

                toSelect ??= CmbCustomizeController.Items[0] as ComboBoxItem;
            }

            CmbCustomizeController.SelectedItem = toSelect;
            var selectedEntry = toSelect?.Tag as KnownControllerEntry;
            _selectedCustomizeControllerId = selectedEntry?.Id ?? "";
            UpdateSelectedControllerPreview(selectedEntry, nameCounts);
        }

        private void UpdateSelectedControllerPreview(KnownControllerEntry? entry, Dictionary<string, int>? nameCounts = null)
        {
            bool prevLoading = _isLoading;
            _isLoading = true;
            try
            {
                if (entry == null || _libraryService == null)
                {
                    TxtSelectedControllerName.Text = LocalizationService.Get("Loc_Ctrl_NoControllerSelected", "No controller detected");
                    TxtSelectedControllerModel.Text = "";
                    TxtSelectedControllerModel.Visibility = Visibility.Collapsed;
                    TxtControllerCustomName.Text = "";
                    TxtControllerCustomName.PlaceholderText = "";
                    TxtControllerCustomName.IsEnabled = false;
                    TxtControllerNameCounter.Text = $"0 / {AppConfig.MaxControllerNameLength}";
                    ImgSelectedControllerIcon.Source = LoadPackBitmap(ControllerDetector.DefaultGenericIconUri);
                    ImgSelectedControllerIcon.Opacity = 0.45;
                    foreach (var tile in _allIconTiles)
                    {
                        tile.IsChecked = false;
                        tile.IsEnabled = false;
                    }
                    return;
                }

                nameCounts ??= GetDuplicateNameCounts(GetOrderedKnownControllers());
                UpdateHeaderNameAndModel(entry, nameCounts);

                TxtControllerCustomName.IsEnabled = true;
                TxtControllerCustomName.PlaceholderText = entry.Name;
                if (TxtControllerCustomName.Text != (entry.CustomName ?? ""))
                {
                    TxtControllerCustomName.Text = entry.CustomName ?? "";
                }
                TxtControllerNameCounter.Text = $"{TxtControllerCustomName.Text.Length} / {AppConfig.MaxControllerNameLength}";

                string iconUri = _libraryService.GetEffectiveControllerIconUri(entry);
                ImgSelectedControllerIcon.Source = LoadPackBitmap(iconUri);
                ImgSelectedControllerIcon.Opacity = 1.0;

                foreach (var tile in _allIconTiles)
                {
                    tile.IsEnabled = true;
                    string tileUri = tile.Tag?.ToString() ?? "";
                    tile.IsChecked = string.Equals(tileUri, iconUri, StringComparison.OrdinalIgnoreCase);
                }
            }
            finally
            {
                _isLoading = prevLoading;
            }
        }

        private void UpdateHeaderNameAndModel(KnownControllerEntry entry, Dictionary<string, int> nameCounts)
        {
            bool hasCustomName = !string.IsNullOrWhiteSpace(entry.CustomName);
            TxtSelectedControllerName.Text = FormatControllerLabel(entry, nameCounts, includeConnectedSuffix: false);
            TxtSelectedControllerModel.Text = entry.Name;
            TxtSelectedControllerModel.Visibility = hasCustomName ? Visibility.Visible : Visibility.Collapsed;
        }

        private void TxtControllerCustomName_TextChanged(object sender, TextChangedEventArgs e)
        {
            TxtControllerNameCounter.Text = $"{TxtControllerCustomName.Text.Length} / {AppConfig.MaxControllerNameLength}";

            if (_isLoading || _libraryService is null || string.IsNullOrEmpty(_selectedCustomizeControllerId))
                return;

            _libraryService.UpdateControllerCustomName(_selectedCustomizeControllerId, TxtControllerCustomName.Text);

            var known = GetOrderedKnownControllers();
            var nameCounts = GetDuplicateNameCounts(known);

            var selectedEntry = known.FirstOrDefault(
                k => string.Equals(k.Id, _selectedCustomizeControllerId, StringComparison.OrdinalIgnoreCase));
            if (selectedEntry != null)
            {
                UpdateHeaderNameAndModel(selectedEntry, nameCounts);
            }

            // Refresh displayed labels in customize dropdown & primary radio list without disturbing TextBox focus
            foreach (var item in CmbCustomizeController.Items.OfType<ComboBoxItem>())
            {
                if (item.Tag is KnownControllerEntry entry)
                {
                    item.Content = FormatControllerLabel(entry, nameCounts, includeConnectedSuffix: true);
                }
            }

            bool prevLoading = _isLoading;
            _isLoading = true;
            try
            {
                PopulatePrimaryControllerOptions(known, nameCounts);
            }
            finally
            {
                _isLoading = prevLoading;
            }
        }

        private void PopulatePrimaryControllerOptions(List<KnownControllerEntry> known, Dictionary<string, int> nameCounts)
        {
            if (_libraryService is null) return;

            string savedPrimaryId = _libraryService.Config.PrimaryControllerId ?? "";
            string autoLabel = LocalizationService.Get("Loc_Ctrl_PrimaryAuto", "Automatic (First connected)");
            var radioStyle = FindResource("Win11AccentRadioButton") as Style;

            PanelPrimaryControllerOptions.Children.Clear();

            // 1. Automatic (First connected)
            var autoContent = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            autoContent.Children.Add(new Wpf.Ui.Controls.SymbolIcon
            {
                Symbol = Wpf.Ui.Controls.SymbolRegular.Games24,
                FontSize = 28,
                Width = 40,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 10, 0)
            });
            autoContent.Children.Add(new TextBlock
            {
                Text = autoLabel,
                FontWeight = FontWeights.Regular,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            });

            var autoRadio = new RadioButton
            {
                Style = radioStyle,
                Content = autoContent,
                Tag = ""
            };
            autoRadio.Checked += PrimaryControllerRadio_Checked;
            PanelPrimaryControllerOptions.Children.Add(autoRadio);

            RadioButton selectedRadio = autoRadio;

            // 2. All known controllers with their effective icon and custom name
            foreach (var entry in known)
            {
                var rowContent = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

                var iconImg = new Image
                {
                    Source = LoadPackBitmap(_libraryService.GetEffectiveControllerIconUri(entry)),
                    Height = 32,
                    Width = 40,
                    Stretch = Stretch.Uniform,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 10, 0)
                };
                RenderOptions.SetBitmapScalingMode(iconImg, BitmapScalingMode.HighQuality);
                rowContent.Children.Add(iconImg);

                rowContent.Children.Add(new TextBlock
                {
                    Text = FormatControllerLabel(entry, nameCounts, includeConnectedSuffix: true),
                    FontWeight = FontWeights.Regular,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis
                });

                var radio = new RadioButton
                {
                    Style = radioStyle,
                    Content = rowContent,
                    Tag = entry.Id,
                    //ToolTip = entry.Id
                };
                radio.Checked += PrimaryControllerRadio_Checked;
                PanelPrimaryControllerOptions.Children.Add(radio);

                if (!string.IsNullOrEmpty(savedPrimaryId) &&
                    string.Equals(entry.Id, savedPrimaryId, StringComparison.OrdinalIgnoreCase))
                {
                    selectedRadio = radio;
                }
            }

            selectedRadio.IsChecked = true;
            _selectedPrimaryControllerId = selectedRadio.Tag?.ToString() ?? "";
        }

        private void BtnPrevController_Click(object sender, RoutedEventArgs e)
        {
            int count = CmbCustomizeController.Items.Count;
            if (count <= 1) return;

            int idx = CmbCustomizeController.SelectedIndex;
            CmbCustomizeController.SelectedIndex = idx <= 0 ? count - 1 : idx - 1;
        }

        private void BtnNextController_Click(object sender, RoutedEventArgs e)
        {
            int count = CmbCustomizeController.Items.Count;
            if (count <= 1) return;

            int idx = CmbCustomizeController.SelectedIndex;
            CmbCustomizeController.SelectedIndex = idx >= count - 1 ? 0 : idx + 1;
        }

        private void CmbCustomizeController_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isLoading || _libraryService is null) return;

            var entry = (CmbCustomizeController.SelectedItem as ComboBoxItem)?.Tag as KnownControllerEntry;
            _selectedCustomizeControllerId = entry?.Id ?? "";
            UpdateSelectedControllerPreview(entry);
        }

        private void IconTile_Checked(object sender, RoutedEventArgs e)
        {
            if (_isLoading || _libraryService is null || string.IsNullOrEmpty(_selectedCustomizeControllerId))
                return;

            if (sender is not RadioButton radio) return;
            string? iconUri = radio.Tag?.ToString();
            if (string.IsNullOrWhiteSpace(iconUri)) return;

            // Update header preview immediately, persist in config, and update live footer + primary list icons
            ImgSelectedControllerIcon.Source = LoadPackBitmap(iconUri);
            ImgSelectedControllerIcon.Opacity = 1.0;
            _libraryService.UpdateControllerIcon(_selectedCustomizeControllerId, iconUri);

            bool prevLoading = _isLoading;
            _isLoading = true;
            try
            {
                var known = GetOrderedKnownControllers();
                PopulatePrimaryControllerOptions(known, GetDuplicateNameCounts(known));
            }
            finally
            {
                _isLoading = prevLoading;
            }
        }

        private void TglEnableCursorMode_Click(object sender, RoutedEventArgs e)
        {
            if (_isLoading || _libraryService is null) return;
            _libraryService.UpdateEnableControllerCursorMode(TglEnableCursorMode.IsChecked == true);
        }

        private void TglOnlyPrimaryController_Click(object sender, RoutedEventArgs e)
        {
            if (_isLoading || _libraryService is null) return;
            SavePrimaryControllerSettings();
        }

        private void PrimaryControllerRadio_Checked(object sender, RoutedEventArgs e)
        {
            if (_isLoading || _libraryService is null) return;
            if (sender is RadioButton radio)
            {
                _selectedPrimaryControllerId = radio.Tag?.ToString() ?? "";
                SavePrimaryControllerSettings();
            }
        }

        private void SavePrimaryControllerSettings()
        {
            if (_libraryService is null) return;

            bool onlyPrimary = TglOnlyPrimaryController.IsChecked == true;
            _libraryService.UpdatePrimaryControllerSettings(onlyPrimary, _selectedPrimaryControllerId);
        }
    }
}
