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
        private const string ExplorerAccentRegPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Accent";
        private const byte AccentAcrylicAlpha = 0x66;
        private static readonly Color DefaultAcrylicTint = Color.FromArgb(0x22, 0x18, 0x18, 0x18);

        private static bool _systemEventsHooked;
        private static string _lastAppliedSignature = string.Empty;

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

            // When following Windows ("System") and "Show accent color on Start and taskbar" is enabled,
            // tint the Acrylic backdrop with Windows' accent color and pick Light/Dark text by luminance.
            bool useWindowsAccent = string.Equals(CurrentPreference, ThemeSystem, StringComparison.OrdinalIgnoreCase)
                && IsWindowsAccentOnStartEnabled()
                && TryGetWindowsStartAccentColor(out Color windowsAccentColor);

            Color? accentOverride = useWindowsAccent
                ? Color.FromArgb(AccentAcrylicAlpha, windowsAccentColor.R, windowsAccentColor.G, windowsAccentColor.B)
                : null;

            string resolved = accentOverride.HasValue
                ? (IsLightColor(windowsAccentColor) ? ThemeLight : ThemeDark)
                : ResolveThemeName(CurrentPreference);

            CurrentThemeName = resolved;
            bool isLight = string.Equals(resolved, ThemeLight, StringComparison.OrdinalIgnoreCase);
            Color uiAccentColor = TryGetWindowsUiAccentColor(isLight, out Color sysUiAccent)
                ? sysUiAccent
                : (isLight ? Color.FromRgb(0x00, 0x67, 0xC0) : Color.FromRgb(0x60, 0xCD, 0xFF));

            _lastAppliedSignature = BuildStateSignature(resolved, accentOverride, uiAccentColor);

            var app = Application.Current;
            if (app == null) return;

            // 1. Update WPF-UI built-in control styles (ComboBox, ToggleSwitch, Primary buttons, Mica)
            //    with Windows' system accent color.
            try
            {
                ApplicationThemeManager.Apply(
                    isLight ? ApplicationTheme.Light : ApplicationTheme.Dark,
                    WindowBackdropType.Mica,
                    updateAccent: true);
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

            nextDict["Theme_WindowsAccentBrush"] = CreateFrozenBrush(uiAccentColor);
            nextDict["Theme_WindowsAccentForegroundBrush"] = CreateFrozenBrush(
                IsLightColor(uiAccentColor) ? Color.FromRgb(0x00, 0x00, 0x00) : Color.FromRgb(0xFF, 0xFF, 0xFF));

            if (accentOverride.HasValue)
            {
                nextDict["Theme_AcrylicTintColor"] = accentOverride.Value;
                ApplyAccentSurfaceOverrides(nextDict, isLight);
            }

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

        private static bool IsWindowsAccentOnStartEnabled()
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(PersonalizeRegPath);
                if (key?.GetValue("ColorPrevalence") is int val)
                    return val != 0;
            }
            catch { }

            return false;
        }

        /// <summary>
        /// Reads Windows 11's Start/taskbar accent color (preferring StartColorMenu,
        /// then AccentDark1 from AccentPalette, AccentColorMenu, and SystemParameters.WindowGlassColor).
        /// </summary>
        private static bool TryGetWindowsStartAccentColor(out Color color)
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(ExplorerAccentRegPath);
                if (key != null)
                {
                    // StartColorMenu is Windows 11's exact Start menu tint stored as 0xAABBGGRR
                    if (key.GetValue("StartColorMenu") is int startAbgr)
                    {
                        byte r = (byte)(startAbgr & 0xFF);
                        byte g = (byte)((startAbgr >> 8) & 0xFF);
                        byte b = (byte)((startAbgr >> 16) & 0xFF);
                        color = Color.FromRgb(r, g, b);
                        return true;
                    }

                    // AccentPalette stores 8 consecutive RGBA 4-byte entries:
                    // [0]=Light3, [1]=Light2, [2]=Light1, [3]=Accent, [4]=Dark1, [5]=Dark2, [6]=Dark3, [7]=Extra
                    if (key.GetValue("AccentPalette") is byte[] palette && palette.Length >= 20)
                    {
                        const int dark1Offset = 4 * 4;
                        color = Color.FromRgb(palette[dark1Offset], palette[dark1Offset + 1], palette[dark1Offset + 2]);
                        return true;
                    }

                    // Fallback: AccentColorMenu is stored as 0xAABBGGRR
                    if (key.GetValue("AccentColorMenu") is int abgr)
                    {
                        byte r = (byte)(abgr & 0xFF);
                        byte g = (byte)((abgr >> 8) & 0xFF);
                        byte b = (byte)((abgr >> 16) & 0xFF);
                        color = Color.FromRgb(r, g, b);
                        return true;
                    }
                }
            }
            catch { }

            try
            {
                Color glass = SystemParameters.WindowGlassColor;
                color = Color.FromRgb(glass.R, glass.G, glass.B);
                return true;
            }
            catch { }

            color = default;
            return false;
        }

        /// <summary>
        /// Reads Windows 11's vivid UI control accent color (AccentLight1 in Dark mode, AccentDark1 in Light mode)
        /// matching Windows Settings radio buttons, switches, and primary buttons.
        /// </summary>
        private static bool TryGetWindowsUiAccentColor(bool isLight, out Color color)
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(ExplorerAccentRegPath);
                if (key != null)
                {
                    // AccentPalette: [0]=Light3, [1]=Light2, [2]=Light1, [3]=Accent, [4]=Dark1, [5]=Dark2, [6]=Dark3
                    if (key.GetValue("AccentPalette") is byte[] palette && palette.Length >= 20)
                    {
                        int offset = isLight ? (4 * 4) : (2 * 4);
                        color = Color.FromRgb(palette[offset], palette[offset + 1], palette[offset + 2]);
                        return true;
                    }

                    if (key.GetValue("AccentColorMenu") is int abgr)
                    {
                        byte r = (byte)(abgr & 0xFF);
                        byte g = (byte)((abgr >> 8) & 0xFF);
                        byte b = (byte)((abgr >> 16) & 0xFF);
                        color = Color.FromRgb(r, g, b);
                        return true;
                    }
                }
            }
            catch { }

            try
            {
                Color glass = SystemParameters.WindowGlassColor;
                color = Color.FromRgb(glass.R, glass.G, glass.B);
                return true;
            }
            catch { }

            color = default;
            return false;
        }

        private static void ApplyAccentSurfaceOverrides(ResourceDictionary dict, bool isLight)
        {
            // Apply a semi-transparent dark filter to the search pill so it simply darkens
            // the underlying Windows accent Acrylic backdrop. Keep search icon and popup untouched.
            byte baseAlpha  = isLight ? (byte)0x28 : (byte)0x48;
            byte hoverAlpha = isLight ? (byte)0x38 : (byte)0x5C;
            byte focusAlpha = isLight ? (byte)0x48 : (byte)0x70;

            dict["Theme_SearchPillBackgroundBrush"]      = CreateFrozenBrush(Color.FromArgb(baseAlpha,  0x00, 0x00, 0x00));
            dict["Theme_SearchPillHoverBackgroundBrush"] = CreateFrozenBrush(Color.FromArgb(hoverAlpha, 0x00, 0x00, 0x00));
            dict["Theme_SearchPillFocusBackgroundBrush"] = CreateFrozenBrush(Color.FromArgb(focusAlpha, 0x00, 0x00, 0x00));
        }

        private static SolidColorBrush CreateFrozenBrush(Color c)
        {
            var brush = new SolidColorBrush(c);
            brush.Freeze();
            return brush;
        }

        private static bool IsLightColor(Color c)
        {
            double luminance = (0.299 * c.R + 0.587 * c.G + 0.114 * c.B) / 255.0;
            return luminance > 0.55;
        }

        private static string BuildStateSignature(string resolvedTheme, Color? accentOverride, Color uiAccent)
        {
            string uiHex = $"{uiAccent.R:X2}{uiAccent.G:X2}{uiAccent.B:X2}";
            return accentOverride.HasValue
                ? $"{resolvedTheme}|{accentOverride.Value.A:X2}{accentOverride.Value.R:X2}{accentOverride.Value.G:X2}{accentOverride.Value.B:X2}|{uiHex}"
                : $"{resolvedTheme}|{uiHex}";
        }

        private static void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
        {
            if (e.Category != UserPreferenceCategory.General && e.Category != UserPreferenceCategory.Color)
                return;

            bool isSystem = string.Equals(CurrentPreference, ThemeSystem, StringComparison.OrdinalIgnoreCase);
            bool useWindowsAccent = isSystem && IsWindowsAccentOnStartEnabled() && TryGetWindowsStartAccentColor(out Color accent);
            Color? accentOverride = useWindowsAccent
                ? Color.FromArgb(AccentAcrylicAlpha, accent.R, accent.G, accent.B)
                : null;
            string nextResolved = accentOverride.HasValue
                ? (IsLightColor(accent) ? ThemeLight : ThemeDark)
                : ResolveThemeName(CurrentPreference);
            bool nextIsLight = string.Equals(nextResolved, ThemeLight, StringComparison.OrdinalIgnoreCase);
            Color nextUiAccent = TryGetWindowsUiAccentColor(nextIsLight, out Color sysUi)
                ? sysUi
                : (nextIsLight ? Color.FromRgb(0x00, 0x67, 0xC0) : Color.FromRgb(0x60, 0xCD, 0xFF));

            string nextSignature = BuildStateSignature(nextResolved, accentOverride, nextUiAccent);
            if (string.Equals(nextSignature, _lastAppliedSignature, StringComparison.Ordinal))
                return;

            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.HasShutdownStarted)
                return;

            string prefToApply = CurrentPreference;
            dispatcher.BeginInvoke(() => ApplyTheme(prefToApply));
        }
    }
}
