using System;
using System.Windows;
using System.Windows.Controls;
using GameBox.Library;
using GameBox.Services;

namespace GameBox.Views
{
    public partial class GeneralTabView : UserControl
    {
        private GameLibraryService? _libraryService;
        private bool _isInitializing;

        public GeneralTabView()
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

            _isInitializing = true;
            try
            {
                TglLaunchAtStartup.IsChecked = _libraryService.Config.LaunchAtStartup;
                TxtLauncherPath.Text = TaskbarLauncherService.LauncherExePath;
                SelectLanguageByTag(LocalizationService.NormalizePreference(_libraryService.Config.Language));
            }
            finally
            {
                _isInitializing = false;
            }
        }

        private void SelectLanguageByTag(string tag)
        {
            foreach (ComboBoxItem item in CmbLanguage.Items)
            {
                if (string.Equals(item.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
                {
                    CmbLanguage.SelectedItem = item;
                    return;
                }
            }

            if (CmbLanguage.Items.Count > 0)
            {
                CmbLanguage.SelectedIndex = 0;
            }
        }

        private void CmbLanguage_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isInitializing || _libraryService is null) return;
            if (CmbLanguage.SelectedItem is not ComboBoxItem item) return;

            string preference = LocalizationService.NormalizePreference(item.Tag?.ToString());
            _libraryService.Config.Language = preference;
            _libraryService.Config.Save();

            LocalizationService.ApplyLanguage(preference);
        }

        private void TglLaunchAtStartup_Click(object sender, RoutedEventArgs e)
        {
            if (_isInitializing || _libraryService is null) return;

            bool enabled = TglLaunchAtStartup.IsChecked == true;
            try
            {
                WindowsStartupService.SetStartupEnabled(enabled);
                _libraryService.UpdateLaunchAtStartupSetting(enabled);
            }
            catch (Exception ex)
            {
                _isInitializing = true;
                TglLaunchAtStartup.IsChecked = !enabled;
                _isInitializing = false;

                MessageBox.Show(
                    $"{LocalizationService.Get("Loc_Gen_StartupError", "Unable to update Windows startup setting:")}\n\n{ex.Message}",
                    LocalizationService.Get("Loc_Common_AppErrorTitle", "GameBox Error"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }

        private void BtnRevealLauncher_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                TaskbarLauncherService.CreateAndRevealLauncher();
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    $"{LocalizationService.Get("Loc_Gen_LauncherError", "Error creating taskbar launcher:")}\n\n{ex.Message}",
                    LocalizationService.Get("Loc_Common_AppErrorTitle", "GameBox Error"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }
    }
}
