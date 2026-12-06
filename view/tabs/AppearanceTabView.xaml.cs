using System.Windows;
using System.Windows.Controls;
using GameBox.Library;

namespace GameBox.Views
{
    public partial class AppearanceTabView : UserControl
    {
        private GameLibraryService? _libraryService;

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
            TglShowAchievementIcons.IsChecked = _libraryService.Config.ShowAchievementIconsOnCovers;
        }

        private void TglShowAchievementIcons_Click(object sender, RoutedEventArgs e)
        {
            bool show = TglShowAchievementIcons.IsChecked == true;
            _libraryService?.UpdateShowAchievementIconsSetting(show);
        }
    }
}
