using System;
using System.Windows;
using System.Windows.Controls;
using GameBox.Library;
using GameBox.Services;

namespace GameBox.Views
{
    public partial class AppearanceTabView : UserControl
    {
        private GameLibraryService? _libraryService;
        private bool _isLoading;

        public AppearanceTabView()
        {
            InitializeComponent();
        }

        /// <summary>Binds the tab to the shared library service and restores saved settings.</summary>
        public void Initialize(GameLibraryService libraryService)
        {
            _libraryService = libraryService;
            LoadSettings();
        }

        private void LoadSettings()
        {
            if (_libraryService is null) return;

            _isLoading = true;
            try
            {
                TglShowAchievementIcons.IsChecked = _libraryService.Config.ShowAchievementIconsOnCovers;
                TglShowSyncButton.IsChecked = _libraryService.Config.ShowSyncButtonOnFooter;
                TglShowShelvesButton.IsChecked = _libraryService.Config.ShowShelvesButtonOnFooter;
                TglShowCloseButton.IsChecked = _libraryService.Config.ShowCloseButtonOnFooter;
                SelectThemeByTag(ThemeService.NormalizePreference(_libraryService.Config.Theme));
            }
            finally
            {
                _isLoading = false;
            }
        }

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
                showSync: TglShowSyncButton.IsChecked == true,
                showShelves: TglShowShelvesButton.IsChecked == true,
                showClose: TglShowCloseButton.IsChecked == true);
        }
    }
}
