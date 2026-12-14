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
            PopulateKeyboardKeyOptions();
        }

        private void PopulateKeyboardKeyOptions()
        {
            CmbKbKey.Items.Clear();
            for (char c = 'A'; c <= 'Z'; c++)
            {
                string s = c.ToString();
                CmbKbKey.Items.Add(new ComboBoxItem { Content = s, Tag = s });
            }
            for (int f = 1; f <= 12; f++)
            {
                string s = $"F{f}";
                CmbKbKey.Items.Add(new ComboBoxItem { Content = s, Tag = s });
            }
            CmbKbKey.Items.Add(new ComboBoxItem { Content = "Space", Tag = "Space" });
            CmbKbKey.Items.Add(new ComboBoxItem { Content = "Tab", Tag = "Tab" });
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

                SelectComboByTag(CmbKbModifier, _libraryService.Config.KeyboardShortcutModifier, "LeftAlt");
                SelectComboByTag(CmbKbKey, _libraryService.Config.KeyboardShortcutKey, "G");
                SelectComboByTag(CmbCtrlBtn1, _libraryService.Config.ControllerShortcutButton1, "Start");
                SelectComboByTag(CmbCtrlBtn2, _libraryService.Config.ControllerShortcutButton2, "Back");
                UpdateShortcutDropdownStates();
                TxtKbShortcutConflict.Visibility = Visibility.Collapsed;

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

        private void BtnCloseApp_Click(object sender, RoutedEventArgs e)
        {
            Environment.Exit(0);
        }

        private static void SelectComboByTag(ComboBox combo, string? tag, string fallbackTag)
        {
            string target = string.IsNullOrWhiteSpace(tag) ? fallbackTag : tag.Trim();
            foreach (ComboBoxItem item in combo.Items)
            {
                if (string.Equals(item.Tag?.ToString(), target, StringComparison.OrdinalIgnoreCase))
                {
                    combo.SelectedItem = item;
                    return;
                }
            }

            foreach (ComboBoxItem item in combo.Items)
            {
                if (string.Equals(item.Tag?.ToString(), fallbackTag, StringComparison.OrdinalIgnoreCase))
                {
                    combo.SelectedItem = item;
                    return;
                }
            }

            if (combo.Items.Count > 0)
                combo.SelectedIndex = 0;
        }

        private void UpdateShortcutDropdownStates()
        {
            string kbMod = (CmbKbModifier.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "LeftAlt";
            CmbKbKey.IsEnabled = !string.Equals(kbMod, "Disabled", StringComparison.OrdinalIgnoreCase);

            string ctrl1 = (CmbCtrlBtn1.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Start";
            CmbCtrlBtn2.IsEnabled = !string.Equals(ctrl1, "Disabled", StringComparison.OrdinalIgnoreCase);
        }

        private void CmbShortcuts_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isInitializing || _libraryService is null) return;

            UpdateShortcutDropdownStates();

            string kbMod = (CmbKbModifier.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "LeftAlt";
            string kbKey = (CmbKbKey.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "G";
            string ctrl1 = (CmbCtrlBtn1.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Start";
            string ctrl2 = (CmbCtrlBtn2.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Back";

            bool kbRegistered = _libraryService.UpdateShortcuts(kbMod, kbKey, ctrl1, ctrl2);
            TxtKbShortcutConflict.Visibility = kbRegistered ? Visibility.Collapsed : Visibility.Visible;
        }
    }
}
