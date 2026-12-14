using System.Windows;
using System.Windows.Controls;
using GameBox.Library;

namespace GameBox.Views
{
    public partial class ControllerTabView : UserControl
    {
        private GameLibraryService? _libraryService;
        private bool _isLoading;

        public ControllerTabView()
        {
            InitializeComponent();
        }

        /// <summary>Binds the tab to the shared library service and restores saved controller settings.</summary>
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
                TglEnableCursorMode.IsChecked = _libraryService.Config.EnableControllerCursorMode;
            }
            finally
            {
                _isLoading = false;
            }
        }

        private void TglEnableCursorMode_Click(object sender, RoutedEventArgs e)
        {
            if (_isLoading || _libraryService is null) return;
            _libraryService.UpdateEnableControllerCursorMode(TglEnableCursorMode.IsChecked == true);
        }
    }
}
