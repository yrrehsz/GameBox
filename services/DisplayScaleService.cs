using System;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;

namespace GameBox.Services
{
    /// <summary>
    /// Computes a proportional UI scale factor from the active display's work area (resolution + DPI scale)
    /// relative to the baseline 2560x1440 @ 125% (2048x1104 DIP work area) defined in
    /// <c>assets/themes/Layout.Metrics.xaml</c>, and updates live dynamic layout resources.
    /// </summary>
    public static class DisplayScaleService
    {
        // Fallback defaults mirroring assets/themes/Layout.Metrics.xaml
        private const double DefaultReferenceWorkWidth = 2048.0;
        private const double DefaultReferenceWorkHeight = 1104.0;
        private const double DefaultMinScale = 0.55;
        private const double DefaultMaxScale = 1.65;
        private const double UnitSnapTolerance = 0.02;

        private const double DefaultMainWindowBaseWidth = 970.0;
        private const double DefaultMainWindowBaseHeight = 820.0;
        private const double DefaultGameInfoBaseWidth = 384.0;
        private const double DefaultShelfBaseWidth = 116.0;
        private const double DefaultSettingsBaseWidth = 820.0;
        private const double DefaultSettingsBaseHeight = 580.0;
        private const double DefaultShelvesBaseWidth = 860.0;
        private const double DefaultShelvesBaseHeight = 620.0;
        private const double DefaultNativeTitleBarHeight = 46.0;
        private const double DefaultShelfGapBase = 12.0;
        private const double DefaultTaskbarEdgeMarginBase = 12.0;

        private static bool _initialized;
        private static Size _lastWorkAreaSize = Size.Empty;

        /// <summary>Current proportional UI scale factor (1.0 on a 2560x1440 @ 125% display).</summary>
        public static double UiScale { get; private set; } = 1.0;

        /// <summary>Unscaled logical width of GameInfoWindow (used for internal clip geometry).</summary>
        public static double GameInfoBaseWidth { get; private set; } = DefaultGameInfoBaseWidth;

        /// <summary>Scaled gap between MainWindow, GameInfoWindow, and floating side shelves.</summary>
        public static double ShelfGap { get; private set; } = DefaultShelfGapBase;

        /// <summary>Scaled margin between the floating popup and screen/taskbar edges.</summary>
        public static double TaskbarEdgeMargin { get; private set; } = DefaultTaskbarEdgeMarginBase;

        /// <summary>Raised whenever <see cref="UiScale"/> changes (e.g. after resolution or DPI change).</summary>
        public static event Action<double>? ScaleChanged;

        /// <summary>
        /// Initializes display scaling once at app startup and subscribes to Windows display changes.
        /// </summary>
        public static void Initialize()
        {
            Refresh(force: true);

            if (!_initialized)
            {
                _initialized = true;
                SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
            }
        }

        /// <summary>
        /// Re-evaluates the active monitor's work area (or the monitor under the cursor when <paramref name="workAreaDipSize"/>
        /// is not specified) and updates all <c>Layout_*</c> dynamic resources when dimensions change.
        /// </summary>
        public static void Refresh(bool force = false, Size? workAreaDipSize = null)
        {
            Size currentSize = workAreaDipSize ?? Win32WindowHelper.GetCursorMonitorWorkAreaDipSize();
            if (currentSize.Width <= 0 || currentSize.Height <= 0)
            {
                Rect primary = SystemParameters.WorkArea;
                currentSize = new Size(primary.Width, primary.Height);
            }

            if (currentSize.Width <= 0 || currentSize.Height <= 0)
                return;

            if (!force && Math.Abs(currentSize.Width - _lastWorkAreaSize.Width) < 1.0 && Math.Abs(currentSize.Height - _lastWorkAreaSize.Height) < 1.0)
                return;

            _lastWorkAreaSize = currentSize;

            double refW = ReadMetric("Layout_ReferenceWorkWidth", DefaultReferenceWorkWidth);
            double refH = ReadMetric("Layout_ReferenceWorkHeight", DefaultReferenceWorkHeight);
            double minScale = ReadMetric("Layout_MinScale", DefaultMinScale);
            double maxScale = ReadMetric("Layout_MaxScale", DefaultMaxScale);

            double rawScale = Math.Min(currentSize.Width / refW, currentSize.Height / refH);

            // Snap near-1.0 values (e.g. slight taskbar thickness differences on 2K @ 125%) to exact 1.0
            if (Math.Abs(rawScale - 1.0) <= UnitSnapTolerance)
                rawScale = 1.0;

            double newScale = Math.Round(Math.Clamp(rawScale, minScale, maxScale), 4);
            bool changed = force || Math.Abs(newScale - UiScale) > 0.0005;

            UiScale = newScale;

            double mainBaseW = ReadMetric("Layout_MainWindowBaseWidth", DefaultMainWindowBaseWidth);
            double mainBaseH = ReadMetric("Layout_MainWindowBaseHeight", DefaultMainWindowBaseHeight);
            double infoBaseW = ReadMetric("Layout_GameInfoBaseWidth", DefaultGameInfoBaseWidth);
            double shelfBaseW = ReadMetric("Layout_ShelfBaseWidth", DefaultShelfBaseWidth);
            double settingsBaseW = ReadMetric("Layout_SettingsBaseWidth", DefaultSettingsBaseWidth);
            double settingsBaseH = ReadMetric("Layout_SettingsBaseHeight", DefaultSettingsBaseHeight);
            double shelvesBaseW = ReadMetric("Layout_ShelvesBaseWidth", DefaultShelvesBaseWidth);
            double shelvesBaseH = ReadMetric("Layout_ShelvesBaseHeight", DefaultShelvesBaseHeight);
            double titleBarH = ReadMetric("Layout_NativeTitleBarHeight", DefaultNativeTitleBarHeight);
            double shelfGapBase = ReadMetric("Layout_ShelfGapBase", DefaultShelfGapBase);
            double edgeMarginBase = ReadMetric("Layout_TaskbarEdgeMarginBase", DefaultTaskbarEdgeMarginBase);

            GameInfoBaseWidth = infoBaseW;
            ShelfGap = Math.Max(4.0, Math.Round(shelfGapBase * UiScale));
            TaskbarEdgeMargin = Math.Max(4.0, Math.Round(edgeMarginBase * UiScale));

            var app = Application.Current;
            if (app != null)
            {
                var transform = new ScaleTransform(UiScale, UiScale);
                transform.Freeze();

                app.Resources["Layout_UiScaleTransform"] = transform;
                app.Resources["Layout_MainWindowWidth"] = Math.Round(mainBaseW * UiScale);
                app.Resources["Layout_MainWindowHeight"] = Math.Round(mainBaseH * UiScale);
                app.Resources["Layout_GameInfoWindowWidth"] = Math.Round(infoBaseW * UiScale);
                app.Resources["Layout_ShelfWindowWidth"] = Math.Round(shelfBaseW * UiScale);

                // Keep native FluentWindow TitleBar unscaled while scaling the body proportionally
                app.Resources["Layout_SettingsWindowWidth"] = Math.Round(settingsBaseW * UiScale);
                app.Resources["Layout_SettingsWindowHeight"] = Math.Round((settingsBaseH - titleBarH) * UiScale + titleBarH);
                app.Resources["Layout_ShelvesWindowWidth"] = Math.Round(shelvesBaseW * UiScale);
                app.Resources["Layout_ShelvesWindowHeight"] = Math.Round((shelvesBaseH - titleBarH) * UiScale + titleBarH);
            }

            if (changed)
            {
                ScaleChanged?.Invoke(UiScale);
            }
        }

        private static void OnDisplaySettingsChanged(object? sender, EventArgs e)
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.HasShutdownStarted)
                return;

            dispatcher.BeginInvoke(() => Refresh(force: false));
        }

        private static double ReadMetric(string key, double fallback)
        {
            if (Application.Current?.TryFindResource(key) is double value && value > 0)
                return value;

            return fallback;
        }
    }
}
