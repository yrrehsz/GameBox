using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using GameBox.Library;
using GameBox.Services;

namespace GameBox.Views
{
    public partial class ControllerTabView : UserControl
    {
        private GameLibraryService? _libraryService;
        private bool _isLoading;

        public ControllerTabView()
        {
            InitializeComponent();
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
            if (Dispatcher.CheckAccess()) PopulatePrimaryControllerDropdown();
            else if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(PopulatePrimaryControllerDropdown);
        }

        private void OnKnownControllersUpdated()
        {
            if (Dispatcher.CheckAccess()) PopulatePrimaryControllerDropdown();
            else if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(PopulatePrimaryControllerDropdown);
        }

        private void LoadSettings()
        {
            if (_libraryService is null) return;

            _isLoading = true;
            try
            {
                TglEnableCursorMode.IsChecked = _libraryService.Config.EnableControllerCursorMode;
                TglOnlyPrimaryController.IsChecked = _libraryService.Config.OnlyPrimaryControllerControlsApp;
                PopulatePrimaryControllerDropdown();
            }
            finally
            {
                _isLoading = false;
            }
        }

        private void PopulatePrimaryControllerDropdown()
        {
            if (_libraryService is null) return;

            bool prevLoading = _isLoading;
            _isLoading = true;
            try
            {
                string savedPrimaryId = _libraryService.Config.PrimaryControllerId ?? "";
                string autoLabel = LocalizationService.Get("Loc_Ctrl_PrimaryAuto", "Automatic (First connected)");
                string connectedSuffix = LocalizationService.Get("Loc_Ctrl_ConnectedSuffix", "Connected");

                CmbPrimaryController.Items.Clear();
                var autoItem = new ComboBoxItem { Content = autoLabel, Tag = "" };
                CmbPrimaryController.Items.Add(autoItem);

                var known = (_libraryService.Config.KnownControllers ?? new List<KnownControllerEntry>())
                    .OrderByDescending(k => _libraryService.IsControllerCurrentlyConnected(k.Id))
                    .ThenByDescending(k => k.LastSeenUtc)
                    .ToList();

                // Count duplicate display names so we append a short hardware ID tag when needed
                var nameCounts = known
                    .GroupBy(k => k.Name, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

                ComboBoxItem? toSelect = autoItem;
                foreach (var entry in known)
                {
                    string label = entry.Name;
                    if (nameCounts.TryGetValue(entry.Name, out int count) && count > 1)
                    {
                        string shortId = entry.Id.Length > 4 ? entry.Id.Substring(entry.Id.Length - 4) : entry.Id;
                        label = $"{entry.Name} ({shortId})";
                    }

                    if (_libraryService.IsControllerCurrentlyConnected(entry.Id))
                    {
                        label = $"{label} • {connectedSuffix}";
                    }

                    var item = new ComboBoxItem
                    {
                        Content = label,
                        Tag = entry.Id,
                        ToolTip = entry.Id
                    };
                    CmbPrimaryController.Items.Add(item);

                    if (!string.IsNullOrEmpty(savedPrimaryId) &&
                        string.Equals(entry.Id, savedPrimaryId, StringComparison.OrdinalIgnoreCase))
                    {
                        toSelect = item;
                    }
                }

                CmbPrimaryController.SelectedItem = toSelect;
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

        private void CmbPrimaryController_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isLoading || _libraryService is null) return;
            SavePrimaryControllerSettings();
        }

        private void SavePrimaryControllerSettings()
        {
            if (_libraryService is null) return;

            bool onlyPrimary = TglOnlyPrimaryController.IsChecked == true;
            string selectedId = (CmbPrimaryController.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "";
            _libraryService.UpdatePrimaryControllerSettings(onlyPrimary, selectedId);
        }
    }
}
