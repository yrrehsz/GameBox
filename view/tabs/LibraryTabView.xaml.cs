using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using GameBox.Library;
using GameBox.Services;

namespace GameBox.Views
{
    public partial class LibraryTabView : UserControl
    {
        /// <summary>Raised after a game's settings have been saved successfully.</summary>
        public event Action<UnifiedGame>? GameSettingsSaved;

        /// <summary>Raised after a game has been deleted from the library.</summary>
        public event Action? GameDeleted;

        private GameLibraryService? _libraryService;
        private List<UnifiedGame> _games = new();
        private string? _pendingCoverPath;
        private string? _pendingIconPath;
        private string? _pendingHeroPath;
        private bool _suppressStatusClear;

        public LibraryTabView()
        {
            InitializeComponent();
        }

        /// <summary>Binds the tab to the shared library service and populates the game list.</summary>
        public void Initialize(GameLibraryService libraryService)
        {
            _libraryService = libraryService;
            LoadGameList();
        }

        /// <summary>Reloads and optionally re-selects a game by its normalised ID.</summary>
        public void LoadGameList(string? selectNormalizedId = null)
        {
            if (_libraryService is null) return;

            _games = _libraryService.GetSortedGames()
                                    .OrderBy(g => g.DisplayTitle)
                                    .ToList();

            CmbGamesList.ItemsSource = _games;

            if (_games.Count > 0)
            {
                int idx = 0;
                if (!string.IsNullOrEmpty(selectNormalizedId))
                {
                    int found = _games.FindIndex(g => g.NormalizedId == selectNormalizedId);
                    if (found >= 0) idx = found;
                }
                CmbGamesList.SelectedIndex = idx;
            }
            else
            {
                BtnPrevGame.IsEnabled = false;
                BtnNextGame.IsEnabled = false;
                TxtMainExecutable.Text = "";
                TxtModExecutable.Text = "";
                TxtModDisplayName.Text = "";
                ImgLibraryCoverBrush.ImageSource = null;
                ImgLibraryIconBrush.ImageSource = null;
                ImgLibraryHeroBrush.ImageSource = null;
            }
        }

        private void CmbGamesList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (CmbGamesList.SelectedItem is not UnifiedGame game) return;

            _pendingCoverPath = null;
            _pendingIconPath  = null;
            _pendingHeroPath  = null;

            if (!_suppressStatusClear)
            {
                TxtSaveLibraryStatus.Visibility = Visibility.Collapsed;
            }

            int idx = CmbGamesList.SelectedIndex;
            BtnPrevGame.IsEnabled = idx > 0;
            BtnNextGame.IsEnabled = idx < _games.Count - 1;

            TxtMainExecutable.Text = game.LaunchCommand ?? "";
            TxtModExecutable.Text  = game.ModLaunchCommand ?? "";
            TxtModDisplayName.Text = string.IsNullOrEmpty(game.ModDisplayName)
                ? LocalizationService.Get("Loc_Card_PlayModdedDefault", "Play Modded")
                : game.ModDisplayName;

            ImgLibraryCoverBrush.ImageSource = game.CoverImage;
            ImgLibraryIconBrush.ImageSource  = game.IconImage;
            ImgLibraryHeroBrush.ImageSource  = game.HeroImage;
        }

        private void BtnPrevGame_Click(object sender, RoutedEventArgs e)
        {
            if (CmbGamesList.SelectedIndex > 0)
                CmbGamesList.SelectedIndex--;
        }

        private void BtnNextGame_Click(object sender, RoutedEventArgs e)
        {
            if (CmbGamesList.SelectedIndex < _games.Count - 1)
                CmbGamesList.SelectedIndex++;
        }

        private void BtnBrowseMainExe_Click(object sender, RoutedEventArgs e)
        {
            string? file = BrowseExecutable();
            if (!string.IsNullOrEmpty(file)) TxtMainExecutable.Text = file;
        }

        private void BtnBrowseModExe_Click(object sender, RoutedEventArgs e)
        {
            string? file = BrowseExecutable();
            if (!string.IsNullOrEmpty(file)) TxtModExecutable.Text = file;
        }

        private void BtnChangeCover_Click(object sender, RoutedEventArgs e)
        {
            string? img = BrowseImage(LocalizationService.Get("Loc_Lib_BrowseImgTitle", "Select Cover Image (600x900 recommended)"));
            if (!string.IsNullOrEmpty(img))
            {
                _pendingCoverPath = img;
                ImgLibraryCoverBrush.ImageSource = LoadBitmapPreview(img);
            }
        }

        private void BtnChangeIcon_Click(object sender, RoutedEventArgs e)
        {
            string? img = BrowseImage(LocalizationService.Get("Loc_Lib_BrowseIconTitle", "Select Square Icon Image"));
            if (!string.IsNullOrEmpty(img))
            {
                _pendingIconPath = img;
                ImgLibraryIconBrush.ImageSource = LoadBitmapPreview(img);
            }
        }

        private void BtnChangeHero_Click(object sender, RoutedEventArgs e)
        {
            string? img = BrowseImage(LocalizationService.Get("Loc_Lib_BrowseHeroTitle", "Select Wide Hero Banner Image"));
            if (!string.IsNullOrEmpty(img))
            {
                _pendingHeroPath = img;
                ImgLibraryHeroBrush.ImageSource = LoadBitmapPreview(img);
            }
        }

        private void BtnSaveGameChanges_Click(object sender, RoutedEventArgs e)
        {
            if (_libraryService is null) return;
            if (CmbGamesList.SelectedItem is not UnifiedGame game) return;

            _libraryService.UpdateGameSettings(
                game,
                TxtMainExecutable.Text,
                TxtModExecutable.Text,
                TxtModDisplayName.Text,
                _pendingCoverPath,
                _pendingIconPath,
                _pendingHeroPath);

            _pendingCoverPath = null;
            _pendingIconPath  = null;
            _pendingHeroPath  = null;
            ImgLibraryCoverBrush.ImageSource = game.CoverImage;
            ImgLibraryIconBrush.ImageSource  = game.IconImage;
            ImgLibraryHeroBrush.ImageSource  = game.HeroImage;

            TxtSaveLibraryStatus.Text = LocalizationService.Get("Loc_Lib_SavedStatus", "Saved successfully!");
            TxtSaveLibraryStatus.Visibility = Visibility.Visible;

            GameSettingsSaved?.Invoke(game);
        }

        private void BtnDeleteGame_Click(object sender, RoutedEventArgs e)
        {
            if (_libraryService is null) return;
            if (CmbGamesList.SelectedItem is not UnifiedGame game) return;

            string deletedTitle = game.DisplayTitle;
            var result = MessageBox.Show(
                LocalizationService.Format("Loc_Lib_DeleteConfirmFmt", "Are you sure you want to remove '{0}' from your library?", deletedTitle),
                LocalizationService.Get("Loc_Lib_DeleteGame", "Delete Game"),
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (result == MessageBoxResult.Yes)
            {
                _suppressStatusClear = true;
                try
                {
                    _libraryService.DeleteGame(game);
                    LoadGameList();
                }
                finally
                {
                    _suppressStatusClear = false;
                }

                TxtSaveLibraryStatus.Text = LocalizationService.Format("Loc_Lib_DeletedStatusFmt", "'{0}' removed from library.", deletedTitle);
                TxtSaveLibraryStatus.Visibility = Visibility.Visible;
                GameDeleted?.Invoke();
            }
        }

        private static string? BrowseExecutable()
        {
            var dlg = new OpenFileDialog
            {
                Title  = LocalizationService.Get("Loc_Lib_BrowseExeTitle", "Select Game Executable or Launcher Script"),
                Filter = LocalizationService.Get("Loc_Lib_BrowseExeFilter", "Executables & Scripts (*.exe;*.bat;*.cmd;*.lnk;*.url)|*.exe;*.bat;*.cmd;*.lnk;*.url|All files (*.*)|*.*")
            };
            return dlg.ShowDialog() == true ? dlg.FileName : null;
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

        internal static BitmapImage? LoadBitmapPreview(string? filePath)
        {
            if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath))
                return null;

            try
            {
                byte[] bytes = File.ReadAllBytes(filePath);
                using var ms = new MemoryStream(bytes);

                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption  = BitmapCacheOption.OnLoad;
                bmp.StreamSource = ms;
                bmp.EndInit();
                bmp.Freeze();

                return bmp;
            }
            catch
            {
                return null;
            }
        }

        internal static void LoadImagePreview(System.Windows.Controls.Image target, string? filePath)
        {
            target.Source = LoadBitmapPreview(filePath);
        }
    }
}
