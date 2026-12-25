using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using Wpf.Ui.Controls;
using GameBox.Library;
using GameBox.Services;

namespace GameBox.Views
{
    public partial class FooterView : UserControl
    {
        private int _focusedIndex = -1;
        private bool _isCursorModeActive;
        private bool _hasControllers;
        private bool _isControllerInputActive;

        /// <summary>Raised when the user toggles controller Cursor Mode via the footer button.</summary>
        public event Action<bool>? CursorModeToggleRequested;

        public FooterView()
        {
            InitializeComponent();
            BtnCursorMode.IsEnabled = false;
        }

        /// <summary>
        /// Shows or hides the configurable footer elements (Controllers area, Cursor Mode, Sync, Shelves, Close).
        /// </summary>
        public void UpdateButtonsVisibility(bool showControllers, bool showCursorMode, bool showSync, bool showShelves, bool showClose)
        {
            ControllersArea.Visibility = showControllers ? Visibility.Visible : Visibility.Collapsed;
            BtnCursorMode.Visibility = showCursorMode ? Visibility.Visible : Visibility.Collapsed;
            BtnSync.Visibility = showSync ? Visibility.Visible : Visibility.Collapsed;
            BtnShelves.Visibility = showShelves ? Visibility.Visible : Visibility.Collapsed;
            BtnClose.Visibility = showClose ? Visibility.Visible : Visibility.Collapsed;
            ClearFocus();
        }

        /// <summary>
        /// Updates visibility of the connected controllers badge vs list.
        /// </summary>
        public void SetHasControllers(bool hasControllers)
        {
            _hasControllers = hasControllers;
            if (!hasControllers)
                _isControllerInputActive = false;

            ControllersList.Visibility = hasControllers ? Visibility.Visible : Visibility.Collapsed;
            NoControllerBadge.Visibility = hasControllers ? Visibility.Collapsed : Visibility.Visible;
            BtnCursorMode.IsEnabled = hasControllers;
            UpdateShoulderHintVisibility();
        }

        /// <summary>
        /// Shows or hides the LB/RB (L1/R1, L/R) footer shortcut hint based on active controller input.
        /// </summary>
        public void SetControllerInputActive(bool active)
        {
            bool effective = active && _hasControllers;
            if (_isControllerInputActive == effective) return;

            _isControllerInputActive = effective;
            UpdateShoulderHintVisibility();
        }

        private void UpdateShoulderHintVisibility()
        {
            FooterShoulderHint.Visibility = (_hasControllers && _isControllerInputActive)
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        /// <summary>
        /// Swaps the Cursor Mode footer button icon (Cursor when off, Games when on) and updates tooltip.
        /// </summary>
        public void SetCursorModeActive(bool active)
        {
            _isCursorModeActive = active;
            CursorModeIcon.Symbol = active ? SymbolRegular.Games24 : SymbolRegular.Cursor24;
            BtnCursorMode.ToolTip = active
                ? LocalizationService.Get("Loc_Footer_CursorModeActiveTooltip", "Exit Cursor Mode (L3 + R3)")
                : LocalizationService.Get("Loc_Footer_CursorModeTooltip", "Enable Cursor Mode (L3 + R3 to exit)");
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

        // =====================================================================
        // Controller Navigation
        // =====================================================================

        private List<System.Windows.Controls.Button> GetFocusableButtons()
        {
            var buttons = new List<System.Windows.Controls.Button>();
            if (BtnCursorMode.Visibility == Visibility.Visible && BtnCursorMode.IsEnabled)
                buttons.Add(BtnCursorMode);
            if (BtnSync.Visibility == Visibility.Visible)
                buttons.Add(BtnSync);
            if (BtnShelves.Visibility == Visibility.Visible)
                buttons.Add(BtnShelves);
            if (BtnSettings.Visibility == Visibility.Visible)
                buttons.Add(BtnSettings);
            if (BtnClose.Visibility == Visibility.Visible)
                buttons.Add(BtnClose);
            return buttons;
        }

        public bool EnterFocusFromAbove()
        {
            var buttons = GetFocusableButtons();
            if (buttons.Count == 0) return false;

            ClearFocusVisuals();
            _focusedIndex = 0;
            buttons[0].Tag = "ControllerFocused";
            return true;
        }

        public void NavigateHorizontal(bool movingRight)
        {
            var buttons = GetFocusableButtons();
            if (buttons.Count == 0) return;

            if (_focusedIndex < 0 || _focusedIndex >= buttons.Count)
            {
                _focusedIndex = 0;
            }
            else
            {
                int next = movingRight
                    ? Math.Min(_focusedIndex + 1, buttons.Count - 1)
                    : Math.Max(_focusedIndex - 1, 0);
                _focusedIndex = next;
            }

            ClearFocusVisuals();
            buttons[_focusedIndex].Tag = "ControllerFocused";
        }

        public void ClearFocus()
        {
            ClearFocusVisuals();
            _focusedIndex = -1;
        }

        private void ClearFocusVisuals()
        {
            BtnCursorMode.Tag = null;
            BtnSync.Tag = null;
            BtnShelves.Tag = null;
            BtnSettings.Tag = null;
            BtnClose.Tag = null;
        }

        public void ActivateFocusedItem()
        {
            var buttons = GetFocusableButtons();
            if (_focusedIndex < 0 || _focusedIndex >= buttons.Count) return;

            var btn = buttons[_focusedIndex];
            if (btn.IsEnabled)
            {
                btn.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            }
        }

        private void BtnCursorMode_Click(object sender, RoutedEventArgs e)
        {
            CursorModeToggleRequested?.Invoke(!_isCursorModeActive);
        }
    }
}
