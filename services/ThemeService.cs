using System;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;
using GameBox.Views;

namespace GameBox.Services
{
    /// <summary>
    /// Manages external XAML theme dictionaries (<c>assets/themes/Theme.*.xaml</c>) and supports
    /// live switching between <c>System</c> (Windows default), <c>Dark</c>, and <c>Light</c>.
    /// </summary>
    public static class ThemeService
    {
        public const string ThemeSystem = "System";
        public const string ThemeDark = "Dark";
        public const string ThemeLight = "Light";

        private const string ThemeDictionaryPrefix = "/assets/themes/Theme.";
        private const string PersonalizeRegPath = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
        private static readonly Color DefaultAcrylicTint = Color.FromArgb(0x22, 0x18, 0x18, 0x18);

        private static bool _systemEventsHooked;

        /// <summary>User preference: "System", "Dark", or "Light".</summary>
        public static string CurrentPreference { get; private set; } = ThemeSystem;

        /// <summary>Resolved active theme dictionary name: "Dark" or "Light".</summary>
        public static string CurrentThemeName { get; private set; } = ThemeDark;

        /// <summary>Raised after the active theme dictionary changes (passes resolved "Dark" or "Light").</summary>
        public static event Action<string>? ThemeChanged;

        /// <summary>
        /// Initializes the theme at startup and listens for Windows Light/Dark mode changes when set to System Default.
        /// </summary>
        public static void Initialize(string? preference)
        {
            ApplyTheme(preference);

            if (!_systemEventsHooked)
            {
                _systemEventsHooked = true;
                SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
            }
        }

        /// <summary>
        /// Applies <paramref name="preference"/> (<c>"System"</c>, <c>"Dark"</c>, or <c>"Light"</c>) live
        /// across all windows, WPF-UI controls, and DWM Acrylic backdrops.
        /// </summary>
        public static void ApplyTheme(string? preference = ThemeSystem)
        {
            CurrentPreference = NormalizePreference(preference);
            string resolved = ResolveThemeName(CurrentPreference);
            CurrentThemeName = resolved;

            var app = Application.Current;
            if (app == null) return;

            bool isLight = string.Equals(resolved, ThemeLight, StringComparison.OrdinalIgnoreCase);

            // 1. Update WPF-UI built-in control styles (ComboBox, ToggleSwitch, TextBox, TitleBar, Mica)
            try
            {
                ApplicationThemeManager.Apply(
                    isLight ? ApplicationTheme.Light : ApplicationTheme.Dark,
                    WindowBackdropType.Mica,
                    updateAccent: false);
            }
            catch { }

            // 2. Swap our external Theme.<Dark|Light>.xaml palette dictionary
            var merged = app.Resources.MergedDictionaries;
            var existing = merged.FirstOrDefault(d =>
                d.Source != null &&
                d.Source.OriginalString.Contains(ThemeDictionaryPrefix, StringComparison.OrdinalIgnoreCase));

            var nextDict = new ResourceDictionary
            {
                Source = new Uri($"/assets/themes/Theme.{resolved}.xaml", UriKind.Relative)
            };

            if (existing != null)
            {
                int idx = merged.IndexOf(existing);
                merged[idx] = nextDict;
            }
            else
            {
                merged.Add(nextDict);
            }

            // 3. Refresh DWM Acrylic tint on any already-created acrylic popup windows
            foreach (Window win in app.Windows)
            {
                if (win is MainWindow or ShelfWindow or GameInfoWindow)
                {
                    Win32WindowHelper.EnableAcrylicBlur(win);
                }
            }

            ThemeChanged?.Invoke(resolved);
        }

        /// <summary>
        /// Normalizes any persisted theme preference string to "System", "Dark", or "Light".
        /// </summary>
        public static string NormalizePreference(string? preference)
        {
            if (string.Equals(preference, ThemeDark, StringComparison.OrdinalIgnoreCase))
                return ThemeDark;
            if (string.Equals(preference, ThemeLight, StringComparison.OrdinalIgnoreCase))
                return ThemeLight;
            return ThemeSystem;
        }

        /// <summary>
        /// Resolves a preference ("System", "Dark", or "Light") into a concrete theme ("Dark" or "Light").
        /// </summary>
        public static string ResolveThemeName(string preference)
        {
            if (string.Equals(preference, ThemeDark, StringComparison.OrdinalIgnoreCase))
                return ThemeDark;
            if (string.Equals(preference, ThemeLight, StringComparison.OrdinalIgnoreCase))
                return ThemeLight;

            return IsWindowsLightThemeEnabled() ? ThemeLight : ThemeDark;
        }

        /// <summary>
        /// Resolves <c>Theme_AcrylicTintColor</c> from the active theme dictionary and converts it
        /// to the <c>AABBGGRR</c> format expected by Win32 <c>ACCENT_POLICY.GradientColor</c>.
        /// </summary>
        public static uint GetAcrylicGradientColor()
        {
            Color tint = Application.Current?.TryFindResource("Theme_AcrylicTintColor") is Color c
                ? c
                : DefaultAcrylicTint;

            // The alpha byte must never be 0x00, otherwise Windows 11 renders a solid grey fallback.
            byte alpha = tint.A == 0 ? (byte)0x22 : tint.A;
            return ((uint)alpha << 24) | ((uint)tint.B << 16) | ((uint)tint.G << 8) | tint.R;
        }

        /// <summary>
        /// Looks up a <see cref="Brush"/> from the active theme dictionary with a safe fallback.
        /// </summary>
        public static Brush GetBrush(string resourceKey, Color fallbackColor)
        {
            if (Application.Current?.TryFindResource(resourceKey) is Brush brush)
                return brush;

            return new SolidColorBrush(fallbackColor);
        }

        private static bool IsWindowsLightThemeEnabled()
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(PersonalizeRegPath);
                if (key?.GetValue("AppsUseLightTheme") is int val)
                    return val != 0;
            }
            catch { }

            return false;
        }

        private static void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
        {
            if (e.Category != UserPreferenceCategory.General && e.Category != UserPreferenceCategory.Color)
                return;

            if (!string.Equals(CurrentPreference, ThemeSystem, StringComparison.OrdinalIgnoreCase))
                return;

            string nextResolved = ResolveThemeName(ThemeSystem);
            if (string.Equals(nextResolved, CurrentThemeName, StringComparison.OrdinalIgnoreCase))
                return;

            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.HasShutdownStarted)
                return;

            dispatcher.BeginInvoke(() => ApplyTheme(ThemeSystem));
        }
    }
}
