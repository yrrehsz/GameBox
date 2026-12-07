using System.Windows.Controls;
using GameBox.Library;

namespace GameBox.Views
{
    public partial class FooterView : UserControl
    {
        public FooterView()
        {
            InitializeComponent();
        }

        /// <summary>
        /// Updates the circular profile avatar and display name shown on the left side of the footer.
        /// </summary>
        public void UpdateProfile(string? displayName, string? customImagePath)
        {
            string name = string.IsNullOrWhiteSpace(displayName)
                ? AppConfig.DefaultUserName
                : displayName.Trim();

            if (name.Length > AppConfig.MaxUserNameLength)
                name = name.Substring(0, AppConfig.MaxUserNameLength);

            TxtProfileName.Text = name;
            TxtProfileName.ToolTip = name;

            string? resolvedPath = GameLibraryService.ResolveUserProfileImagePath(customImagePath);
            ProfileAvatarBrush.ImageSource = resolvedPath != null
                ? ImageMemoryHelper.LoadFromFile(resolvedPath, 48, 48, fill: true)
                : null;
        }
    }
}
