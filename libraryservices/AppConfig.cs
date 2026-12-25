using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace GameBox.Library
{
    /// <summary>
    /// Persistent history record of a physical controller connected to GameBox.
    /// </summary>
    public class KnownControllerEntry
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string CustomName { get; set; } = "";
        public string Type { get; set; } = "";
        public DateTime LastSeenUtc { get; set; } = DateTime.UtcNow;

        /// <summary>Returns the user-defined custom name if set, otherwise the detected hardware model name.</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public string EffectiveName => !string.IsNullOrWhiteSpace(CustomName) ? CustomName.Trim() : Name;
    }

    /// <summary>
    /// Application settings and cloud credentials, persisted in %AppData%\GameBox\settings.json.
    /// </summary>
    public class AppConfig
    {
        // =====================================================================
        // Cloud API Credentials
        // =====================================================================

        public string SteamApiKey { get; set; } = "";
        public string SteamId64 { get; set; } = "";
        public string PsnNpsso { get; set; } = "";
        public string OpenXblApiKey { get; set; } = "";
        public string RetroAchievementsUsername { get; set; } = "";
        public string RetroAchievementsApiKey { get; set; } = "";
        public string SteamGridDbApiKey { get; set; } = "";
        public DateTime LastCloudSyncUtc { get; set; } = DateTime.MinValue;

        // =====================================================================
        // View & Sorting Preferences
        // =====================================================================

        /// <summary>
        /// Active library filter(s) as a comma-separated list (OR union).
        /// Supported tokens: "All", "Executable", "Steam", "PlayStation", "Xbox", "Completed100".
        /// </summary>
        public string ShowFilter { get; set; } = "All";

        /// <summary>
        /// Library sort order. Supported values: "Default" (Executable first), "Alphabetical", "LastPlayed", "Platinums", "CompletionPct".
        /// </summary>
        public string OrderBy { get; set; } = "Default";

        /// <summary>
        /// When true, platform achievement rank icons are shown beneath each game cover in the main library grid.
        /// Defaults to false for a cleaner, more compact cover grid.
        /// </summary>
        public bool ShowAchievementIconsOnCovers { get; set; } = false;

        /// <summary>Shows or hides the connected controllers / No Controller Connected area in the main footer (default: true).</summary>
        public bool ShowControllersOnFooter { get; set; } = true;

        /// <summary>Shows or hides the Sync button in the main footer (default: true).</summary>
        public bool ShowSyncButtonOnFooter { get; set; } = true;

        /// <summary>Shows or hides the Shelves button in the main footer (default: false).</summary>
        public bool ShowShelvesButtonOnFooter { get; set; } = false;

        /// <summary>Shows or hides the Close App button in the main footer (default: true).</summary>
        public bool ShowCloseButtonOnFooter { get; set; } = true;

        /// <summary>Enables controller Cursor Mode and shows its toggle button in the footer (default: true).</summary>
        public bool EnableControllerCursorMode { get; set; } = true;

        /// <summary>When true, only the selected primary controller can control GameBox; all secondary controllers are ignored.</summary>
        public bool OnlyPrimaryControllerControlsApp { get; set; } = false;

        /// <summary>Unique hardware ID of the designated primary controller (empty = automatic / first connected).</summary>
        public string PrimaryControllerId { get; set; } = "";

        /// <summary>Maximum custom controller nickname length (32 characters).</summary>
        public const int MaxControllerNameLength = 32;

        /// <summary>Persistent history of physical controllers that have been connected to GameBox.</summary>
        public List<KnownControllerEntry> KnownControllers { get; set; } = new();

        /// <summary>Schema version for KnownControllers to auto-prune stale entries from older builds.</summary>
        public int KnownControllersSchemaVersion { get; set; } = 0;

        public const int CurrentKnownControllersSchemaVersion = 5;

        /// <summary>
        /// Active UI theme preference: "System" (follow Windows Dark/Light setting), "Dark", or "Light".
        /// </summary>
        public string Theme { get; set; } = "System";

        /// <summary>
        /// Active UI language preference: "Auto" (follow Windows UI culture), "en", or "it".
        /// </summary>
        public string Language { get; set; } = "Auto";

        // =====================================================================
        // User Profile (Footer)
        // =====================================================================

        /// <summary>
        /// Maximum username length: 32 characters (longest allowed across Steam [32], PlayStation [16], and Xbox [15]).
        /// </summary>
        public const int MaxUserNameLength = 32;

        /// <summary>Default display name shown in the footer when none is configured.</summary>
        public const string DefaultUserName = "player";

        /// <summary>Display name shown beside the profile picture in the footer.</summary>
        public string UserName { get; set; } = DefaultUserName;

        /// <summary>Optional path to a custom profile picture (empty = default avatar from assets/icons/user/).</summary>
        public string UserProfileImagePath { get; set; } = "";

        // =====================================================================
        // Synchronization & Hidden Items
        // =====================================================================

        /// <summary>
        /// Sync schedule mode: "Hourly" (every 60 minutes), "Startup" (on launch only), "Manual" (user-triggered only).
        /// </summary>
        public string SyncFrequency { get; set; } = "Hourly";

        /// <summary>
        /// Set of normalized IDs explicitly removed by the user to prevent cloud sync from re-adding them.
        /// </summary>
        public HashSet<string> HiddenGames { get; set; } = new();

        /// <summary>
        /// Controller icon customizations mapped by platform or device key.
        /// </summary>
        public Dictionary<string, string> ControllerIcons { get; set; } = new();

        /// <summary>
        /// Maximum number of floating side shelves a user can create.
        /// </summary>
        public const int MaxShelves = 3;

        /// <summary>
        /// Maximum number of characters allowed for a shelf header name (fits cleanly on up to 2 wrapped lines).
        /// </summary>
        public const int MaxShelfNameLength = 24;

        /// <summary>
        /// When true, configured floating side shelves are displayed alongside the main window.
        /// </summary>
        public bool ShowShelves { get; set; } = true;

        /// <summary>
        /// User-configured floating side shelves pinned alongside the main menu.
        /// </summary>
        public List<ShelfConfig> Shelves { get; set; } = new();

        /// <summary>
        /// Custom horizontal ordering of GameBox windows: "Main", "Achievements", and "Shelf:&lt;id&gt;".
        /// Empty defaults to Main, Achievements, then Shelves in order.
        /// </summary>
        public List<string> WindowLayoutOrder { get; set; } = new();

        // =====================================================================
        // Startup & System
        // =====================================================================

        /// <summary>
        /// Automatically starts GameBox in the background on Windows sign-in.
        /// </summary>
        public bool LaunchAtStartup { get; set; } = true;

        /// <summary>
        /// When true, the built-in updater also checks GitHub beta pre-releases.
        /// </summary>
        public bool IncludeBetaUpdates { get; set; } = false;

        // =====================================================================
        // Shortcuts (Keyboard & Controller)
        // =====================================================================

        /// <summary>Keyboard toggle shortcut modifier: "LeftAlt" (default), "Alt", "Ctrl", "CtrlAlt", "CtrlShift", "AltShift", "WinAlt", or "Disabled".</summary>
        public string KeyboardShortcutModifier { get; set; } = "LeftAlt";

        /// <summary>Keyboard toggle shortcut key: "A"-"Z" (default "G"), "F1"-"F12", "Space", or "Tab".</summary>
        public string KeyboardShortcutKey { get; set; } = "G";

        /// <summary>First controller toggle shortcut button: "Start" (default), "Back", "Guide", "LB", "RB", "L3", "R3", or "Disabled".</summary>
        public string ControllerShortcutButton1 { get; set; } = "Start";

        /// <summary>Second controller toggle shortcut button: "Back" (default), "Start", "LB", "RB", "L3", "R3", "A", "B", "X", "Y", or "None".</summary>
        public string ControllerShortcutButton2 { get; set; } = "Back";

        // =====================================================================
        // Storage Paths
        // =====================================================================

        public static string AppDataFolder
        {
            get
            {
                MigrateLegacyAppDataFolderIfNeeded();
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "GameBox");
            }
        }

        private static string? _resolvedSharedMediaFolder;

        /// <summary>
        /// Machine-wide shared folder (<c>C:\ProgramData\GameBox</c>) used to cache downloaded
        /// game artwork (<c>Covers</c>, <c>Heroes</c>, <c>Icons</c>, <c>AchievementArt</c>) across
        /// all Windows users on the same PC. Falls back to <see cref="AppDataFolder"/> if unwritable.
        /// </summary>
        public static string SharedMediaFolder
        {
            get
            {
                if (_resolvedSharedMediaFolder != null)
                    return _resolvedSharedMediaFolder;

                string commonDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                    "GameBox");

                try
                {
                    Directory.CreateDirectory(commonDir);
                    _resolvedSharedMediaFolder = commonDir;
                }
                catch
                {
                    _resolvedSharedMediaFolder = AppDataFolder;
                }

                return _resolvedSharedMediaFolder;
            }
        }

        /// <summary>
        /// Returns and ensures the shared media subfolder (e.g. <c>C:\ProgramData\GameBox\Covers</c>),
        /// falling back to <see cref="AppDataFolder"/> if the shared path cannot be created.
        /// </summary>
        public static string GetSharedMediaSubfolder(string subFolder)
        {
            string sharedPath = Path.Combine(SharedMediaFolder, subFolder);
            try
            {
                Directory.CreateDirectory(sharedPath);
                return sharedPath;
            }
            catch
            {
                string fallback = Path.Combine(AppDataFolder, subFolder);
                Directory.CreateDirectory(fallback);
                return fallback;
            }
        }

        /// <summary>
        /// Returns true if <paramref name="filePath"/> resides inside the current user's <see cref="AppDataFolder"/>.
        /// Used to ensure per-user overrides and deletions never remove shared files in <see cref="SharedMediaFolder"/>.
        /// </summary>
        public static bool IsInsideUserAppData(string? filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath)) return false;
            try
            {
                string fullFile = Path.GetFullPath(filePath);
                string fullAppData = Path.GetFullPath(AppDataFolder)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    + Path.DirectorySeparatorChar;
                return fullFile.StartsWith(fullAppData, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private static bool _migrated = false;
        private static void MigrateLegacyAppDataFolderIfNeeded()
        {
            if (_migrated) return;
            _migrated = true;
            try
            {
                string newFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "GameBox");
                string oldFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "GameStartMenu");

                if (!Directory.Exists(newFolder) && Directory.Exists(oldFolder))
                {
                    Directory.CreateDirectory(newFolder);
                    foreach (string file in Directory.GetFiles(oldFolder))
                    {
                        string dest = Path.Combine(newFolder, Path.GetFileName(file));
                        if (!File.Exists(dest)) File.Copy(file, dest, true);
                    }
                    string oldCovers = Path.Combine(oldFolder, "covers");
                    string newCovers = Path.Combine(newFolder, "covers");
                    if (Directory.Exists(oldCovers) && !Directory.Exists(newCovers))
                    {
                        Directory.CreateDirectory(newCovers);
                        foreach (string file in Directory.GetFiles(oldCovers))
                        {
                            string dest = Path.Combine(newCovers, Path.GetFileName(file));
                            if (!File.Exists(dest)) File.Copy(file, dest, true);
                        }
                    }
                }
            }
            catch { }
        }

        public static string ConfigFilePath => Path.Combine(AppDataFolder, "settings.json");
        public static string CacheFilePath => Path.Combine(AppDataFolder, "library_cache.json");

        // =====================================================================
        // Persistence
        // =====================================================================

        /// <summary>
        /// Loads settings from disk, or creates and returns a default instance if the file is missing or invalid.
        /// </summary>
        public static AppConfig Load()
        {
            try
            {
                if (File.Exists(ConfigFilePath))
                {
                    string json = File.ReadAllText(ConfigFilePath);
                    var loaded = JsonSerializer.Deserialize<AppConfig>(json) ?? new AppConfig();
                    if (loaded.KnownControllersSchemaVersion < CurrentKnownControllersSchemaVersion)
                    {
                        if (loaded.KnownControllersSchemaVersion < 4)
                        {
                            loaded.KnownControllers.Clear();
                            loaded.PrimaryControllerId = "";
                        }
                        else
                        {
                            // v4 -> v5: prune legacy non-MAC USB DualSense fallback entries (PS5_*) without resetting other saved controllers
                            loaded.KnownControllers.RemoveAll(c =>
                                c.Id.StartsWith("PS5_", StringComparison.OrdinalIgnoreCase));
                            if (loaded.PrimaryControllerId.StartsWith("PS5_", StringComparison.OrdinalIgnoreCase))
                                loaded.PrimaryControllerId = "";
                        }
                        loaded.KnownControllersSchemaVersion = CurrentKnownControllersSchemaVersion;
                        loaded.Save();
                    }
                    return loaded;
                }
            }
            catch { }

            var defaultConfig = new AppConfig
            {
                KnownControllersSchemaVersion = CurrentKnownControllersSchemaVersion
            };
            defaultConfig.Save();
            return defaultConfig;
        }

        /// <summary>
        /// Persists current settings to %AppData%\GameBox\settings.json with indented formatting.
        /// </summary>
        public void Save()
        {
            Directory.CreateDirectory(AppDataFolder);
            var options = new JsonSerializerOptions { WriteIndented = true };
            File.WriteAllText(ConfigFilePath, JsonSerializer.Serialize(this, options));
        }
    }
}
