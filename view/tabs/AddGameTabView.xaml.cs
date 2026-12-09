using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using GameBox.Library;
using GameBox.Services;

namespace GameBox.Views
{
    public partial class AddGameTabView : UserControl
    {
        /// <summary>Raised after a new game has been added; carries the new game's normalised ID.</summary>
        public event Action<string>? GameAdded;

        private GameLibraryService? _libraryService;
        private string? _pendingCoverPath;
        private string? _pendingIconPath;
        private string? _pendingHeroPath;

        public AddGameTabView()
        {
            InitializeComponent();
        }

        /// <summary>Binds the tab to the shared library service.</summary>
        public void Initialize(GameLibraryService libraryService)
        {
            _libraryService = libraryService;
        }

        private void BtnBrowseNewGameExe_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFileDialog
            {
                Title  = LocalizationService.Get("Loc_Lib_BrowseExeTitle", "Select Game Executable or Launcher Script"),
                Filter = LocalizationService.Get("Loc_Lib_BrowseExeFilter", "Executables & Scripts (*.exe;*.bat;*.cmd;*.lnk;*.url)|*.exe;*.bat;*.cmd;*.lnk;*.url|All files (*.*)|*.*")
            };
            if (dlg.ShowDialog() != true) return;

            TxtNewGameExe.Text = dlg.FileName;

            // Auto-suggest the title from the exe filename when the title field is still empty
            if (string.IsNullOrWhiteSpace(TxtNewGameTitle.Text))
                TxtNewGameTitle.Text = Path.GetFileNameWithoutExtension(dlg.FileName);
        }

        private void ChkAutoDownloadCover_Changed(object sender, RoutedEventArgs e)
        {
            if (CustomCoverPanel is null) return;
            CustomCoverPanel.Visibility = ChkAutoDownloadCover.IsChecked == true
                ? Visibility.Collapsed
                : Visibility.Visible;
        }

        private void BtnBrowseNewGameCover_Click(object sender, RoutedEventArgs e)
        {
            string? path = BrowseImage(LocalizationService.Get("Loc_Lib_BrowseImgTitle", "Select Cover Image (600x900 recommended)"));
            if (string.IsNullOrEmpty(path)) return;

            _pendingCoverPath = path;
            ImgNewGameCoverBrush.ImageSource = LibraryTabView.LoadBitmapPreview(path);
        }

        private void BtnBrowseNewGameIcon_Click(object sender, RoutedEventArgs e)
        {
            string? path = BrowseImage(LocalizationService.Get("Loc_Lib_BrowseIconTitle", "Select Square Icon Image"));
            if (string.IsNullOrEmpty(path)) return;

            _pendingIconPath = path;
            ImgNewGameIconBrush.ImageSource = LibraryTabView.LoadBitmapPreview(path);
        }

        private void BtnBrowseNewGameHero_Click(object sender, RoutedEventArgs e)
        {
            string? path = BrowseImage(LocalizationService.Get("Loc_Lib_BrowseHeroTitle", "Select Wide Hero Banner Image"));
            if (string.IsNullOrEmpty(path)) return;

            _pendingHeroPath = path;
            ImgNewGameHeroBrush.ImageSource = LibraryTabView.LoadBitmapPreview(path);
        }

        private static string? BrowseImage(string title)
        {
            var dlg = new OpenFileDialog
            {
                Title  = title,
                Filter = LocalizationService.Get("Loc_Lib_BrowseImgFilter", "Image Files (*.png;*.jpg;*.jpeg;*.webp)|*.png;*.jpg;*.jpeg;*.webp")
            };
            return dlg.ShowDialog() == true ? dlg.FileName : null;
        }

        private async void BtnConfirmAddGame_Click(object sender, RoutedEventArgs e)
        {
            if (_libraryService is null) return;

            string exePath = TxtNewGameExe.Text?.Trim() ?? "";
            string title   = TxtNewGameTitle.Text?.Trim() ?? "";

            if (string.IsNullOrEmpty(exePath) || string.IsNullOrEmpty(title))
            {
                MessageBox.Show(
                    LocalizationService.Get("Loc_Add_MissingInfoMsg", "Please select an executable and enter a game title."),
                    LocalizationService.Get("Loc_Add_MissingInfoTitle", "Missing Info"));
                return;
            }

            BtnConfirmAddGame.IsEnabled = false;
            TxtAddGameStatus.Text = LocalizationService.Get("Loc_Add_AddingStatus", "Adding game...");

            try
            {
                bool autoCover     = ChkAutoDownloadCover.IsChecked == true;
                string? customCov  = autoCover ? null : _pendingCoverPath;
                string? customIcon = autoCover ? null : _pendingIconPath;
                string? customHero = autoCover ? null : _pendingHeroPath;

                var added = await _libraryService.AddCustomGameWithOptionsAsync(
                    title, exePath, autoCover, customCov, customIcon, customHero);

                // Reset the form
                TxtNewGameExe.Text               = "";
                TxtNewGameTitle.Text             = "";
                _pendingCoverPath                = null;
                _pendingIconPath                 = null;
                _pendingHeroPath                 = null;
                ImgNewGameCoverBrush.ImageSource = null;
                ImgNewGameIconBrush.ImageSource  = null;
                ImgNewGameHeroBrush.ImageSource  = null;

                TxtAddGameStatus.Text = LocalizationService.Format("Loc_Add_AddedFmt", "'{0}' added to your library!", added.DisplayTitle);
                GameAdded?.Invoke(added.NormalizedId);
            }
            finally
            {
                BtnConfirmAddGame.IsEnabled = true;
            }
        }
    }
}
