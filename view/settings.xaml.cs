using System.Windows;
using Wpf.Ui.Controls;
using GameBox.Library;

namespace GameBox
{
    public partial class SettingsWindow : FluentWindow
    {
        // ----------------------------------------------------------------
        // State
        // ----------------------------------------------------------------

        private readonly GameLibraryService _libraryService;

        // ----------------------------------------------------------------
        // Constructor
        // ----------------------------------------------------------------

        public SettingsWindow(GameLibraryService libraryService)
        {
            InitializeComponent();
            _libraryService = libraryService;

            // Wire up tab-level events
            PageLibrary.GameSettingsSaved += _ => PageShelves.RefreshLibraryData();
            PageLibrary.GameDeleted       += () => PageShelves.RefreshLibraryData();

            PageAddGame.GameAdded += normalizedId =>
            {
                // After a game is added, refresh the Library and Shelves tabs
                PageLibrary.LoadGameList(normalizedId);
                PageShelves.RefreshLibraryData();
            };

            PageSync.SyncCompleted += () =>
            {
                // After a sync, refresh the Library and Shelves tabs so new data is reflected
                PageLibrary.LoadGameList();
                PageShelves.RefreshLibraryData();
            };

            // Inject the service into each tab
            PageLibrary.Initialize(_libraryService);
            PageAddGame.Initialize(_libraryService);
            PageShelves.Initialize(_libraryService);
            PageAppearance.Initialize(_libraryService);
            PageSync.Initialize(_libraryService);
            PageGeneral.Initialize(_libraryService);
            // PageController has no service dependency yet
        }

        /// <summary>Switches the active Settings tab directly to the Shelves page.</summary>
        public void SelectShelvesTab()
        {
            NavShelves.IsChecked = true;
        }

        // ----------------------------------------------------------------
        // Navigation: show the tab whose radio button was just checked
        // ----------------------------------------------------------------

        private void NavTab_Checked(object sender, RoutedEventArgs e)
        {
            if (PageLibrary is null || PageAddGame is null || PageShelves is null || PageController is null || PageSync is null || PageAppearance is null || PageGeneral is null)
                return;

            PageLibrary.Visibility    = NavLibrary.IsChecked    == true ? Visibility.Visible : Visibility.Collapsed;
            PageAddGame.Visibility    = NavAddGame.IsChecked    == true ? Visibility.Visible : Visibility.Collapsed;
            PageShelves.Visibility    = NavShelves.IsChecked    == true ? Visibility.Visible : Visibility.Collapsed;
            PageController.Visibility = NavController.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            PageSync.Visibility       = NavSync.IsChecked       == true ? Visibility.Visible : Visibility.Collapsed;
            PageAppearance.Visibility = NavAppearance.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            PageGeneral.Visibility    = NavGeneral.IsChecked    == true ? Visibility.Visible : Visibility.Collapsed;
        }
    }
}
