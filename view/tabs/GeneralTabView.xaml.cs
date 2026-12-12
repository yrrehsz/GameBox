using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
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
                SelectLanguageByTag(LocalizationService.NormalizePreference(_libraryService.Config.Language));

                string savedName = string.IsNullOrWhiteSpace(_libraryService.Config.UserName)
                    ? AppConfig.DefaultUserName
                    : _libraryService.Config.UserName;
                TxtUserName.Text = savedName;
                TxtProfileHeaderName.Text = savedName;
                UpdateUserNameCounter(savedName);
                RefreshProfileAvatarPreview();
            }
            finally
            {
                _isInitializing = false;
            }
        }

        private void RefreshProfileAvatarPreview()
        {
            if (_libraryService is null) return;

            string? customPath = _libraryService.Config.UserProfileImagePath;
            bool hasCustom = !string.IsNullOrWhiteSpace(customPath) && File.Exists(customPath);
            BtnResetProfileImage.Visibility = hasCustom ? Visibility.Visible : Visibility.Collapsed;

            string? resolved = GameLibraryService.ResolveUserProfileImagePath(customPath);
            ProfilePreviewBrush.ImageSource = resolved != null
                ? ImageMemoryHelper.LoadFromFile(resolved, 96, 96, fill: true)
                : null;
        }

        private void UpdateUserNameCounter(string? text)
        {
            int len = text?.Length ?? 0;
            TxtProfileNameCounter.Text = $"{len} / {AppConfig.MaxUserNameLength}";
        }

        private void CommitUserName()
        {
            if (_isInitializing || _libraryService is null) return;

            _libraryService.UpdateUserName(TxtUserName.Text);
            string effective = _libraryService.Config.UserName;

            if (TxtUserName.Text != effective)
            {
                _isInitializing = true;
                TxtUserName.Text = effective;
                _isInitializing = false;
            }
            TxtProfileHeaderName.Text = effective;
            UpdateUserNameCounter(effective);
        }

        private void BtnBrowseProfileImage_Click(object sender, RoutedEventArgs e)
        {
            if (_libraryService is null) return;

            var dlg = new OpenFileDialog
            {
                Title = LocalizationService.Get("Loc_Gen_ProfileBrowseTitle", "Select Profile Picture"),
                Filter = LocalizationService.Get("Loc_Gen_ProfileBrowseFilter", "Image Files (*.png;*.jpg;*.jpeg;*.webp;*.bmp)|*.png;*.jpg;*.jpeg;*.webp;*.bmp")
            };

            if (dlg.ShowDialog() != true) return;

            try
            {
                _libraryService.UpdateUserProfileImage(dlg.FileName);
                RefreshProfileAvatarPreview();
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    $"{LocalizationService.Get("Loc_Gen_ProfileImageError", "Unable to update profile picture:")}\n\n{ex.Message}",
                    LocalizationService.Get("Loc_Common_AppErrorTitle", "GameBox Error"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }

        private void BtnResetProfileImage_Click(object sender, RoutedEventArgs e)
        {
            if (_libraryService is null) return;
            _libraryService.ResetUserProfileImage();
            RefreshProfileAvatarPreview();
        }

        private void TxtUserName_TextChanged(object sender, TextChangedEventArgs e)
        {
            UpdateUserNameCounter(TxtUserName.Text);
            if (_isInitializing || _libraryService is null) return;

            string trimmed = TxtUserName.Text.Trim();
            if (string.IsNullOrEmpty(trimmed)) return;

            _libraryService.UpdateUserName(trimmed);
            TxtProfileHeaderName.Text = _libraryService.Config.UserName;
        }

        private void TxtUserName_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                CommitUserName();
                e.Handled = true;
            }
        }

        private void TxtUserName_LostFocus(object sender, RoutedEventArgs e)
        {
            CommitUserName();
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
