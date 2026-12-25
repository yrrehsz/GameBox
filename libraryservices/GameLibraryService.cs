using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading.Tasks;

namespace GameBox.Library
{
    /// <summary>
    /// Core service managing the game library: aggregation across platforms, searching,
    /// sorting, background cloud synchronization, and local JSON caching.
    /// </summary>
    public class GameLibraryService
    {
        // =====================================================================
        // State & Events
        // =====================================================================

        private readonly Dictionary<string, UnifiedGame> _library = new();
        private bool _isSyncingCloud = false;
        private string _searchQuery = "";
        private readonly System.Timers.Timer _hourlySyncTimer;

        public AppConfig Config { get; private set; }

        /// <summary>Raised whenever games are loaded, filtered, sorted, or synchronized.</summary>
        public event Action<List<UnifiedGame>>? OnLibraryUpdated;

        /// <summary>Raised whenever shelf definitions or pinned shelf icons are updated.</summary>
        public event Action? OnShelvesUpdated;

        /// <summary>Raised whenever the horizontal arrangement of GameBox windows changes.</summary>
        public event Action? OnWindowLayoutUpdated;

        /// <summary>Raised whenever the user's profile picture or display name is updated.</summary>
        public event Action? OnProfileUpdated;

        /// <summary>Raised whenever footer button visibility toggles are updated.</summary>
        public event Action? OnFooterButtonsUpdated;

        /// <summary>Raised whenever the known-controllers history or active connections change.</summary>
        public event Action? OnKnownControllersUpdated;

        /// <summary>Optional runtime hook invoked by <see cref="UpdateShortcuts"/> to re-register hotkeys immediately. Returns true if keyboard hotkey succeeded.</summary>
        public Func<bool>? ApplyShortcutsHandler { get; set; }

        /// <summary>Optional runtime hook invoked when primary-controller filtering settings change.</summary>
        public Action? ApplyControllerFilterHandler { get; set; }

        /// <summary>Optional runtime hook invoked when a controller's custom icon changes.</summary>
        public Action<string, string?>? ApplyControllerIconHandler { get; set; }

        private HashSet<string> _currentlyConnectedControllerIds = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Returns true if the controller with the given hardware ID is currently connected.</summary>
        public bool IsControllerCurrentlyConnected(string id) =>
            !string.IsNullOrEmpty(id) && _currentlyConnectedControllerIds.Contains(id);

        // =====================================================================
        // Constructor & Timer Setup
        // =====================================================================

        public GameLibraryService()
        {
            Config = AppConfig.Load();
            UnifiedGame.GlobalShowAchievementIcons = Config.ShowAchievementIconsOnCovers;

            // Timer checking every 5 minutes if 60 minutes have elapsed since the last sync
            _hourlySyncTimer = new System.Timers.Timer(TimeSpan.FromMinutes(5).TotalMilliseconds);
            _hourlySyncTimer.Elapsed += async (s, e) =>
            {
                if (Config.SyncFrequency == "Hourly")
                {
                    await SyncCloudIfNeededAsync(force: false);
                }
            };
            _hourlySyncTimer.Start();
        }

        // =====================================================================
        // Search, Filter & Sort Queries
        // =====================================================================

        /// <summary>Updates the active search query filter and triggers a library update.</summary>
        public void SetSearchQuery(string query)
        {
            _searchQuery = query?.Trim() ?? "";
            OnLibraryUpdated?.Invoke(GetSortedGames());
        }

        /// <summary>
        /// Returns the game collection filtered by the search query and active ShowFilter,
        /// and sorted according to the active OrderBy preference with runnable games prioritized.
        /// </summary>
        public List<UnifiedGame> GetSortedGames()
        {
            IEnumerable<UnifiedGame> query = _library.Values;

            // 1. Search bar filter (instant)
            if (!string.IsNullOrWhiteSpace(_searchQuery))
            {
                query = query.Where(g => g.DisplayTitle.Contains(_searchQuery, StringComparison.OrdinalIgnoreCase));
            }

            // 2. Platform / status filter (OR union across comma-separated tokens in ShowFilter)
            if (!string.IsNullOrWhiteSpace(Config.ShowFilter) &&
                !Config.ShowFilter.Equals("All", StringComparison.OrdinalIgnoreCase))
            {
                var activeFilters = Config.ShowFilter
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                if (!activeFilters.Contains("All") && activeFilters.Count > 0)
                {
                    query = query.Where(g =>
                        (activeFilters.Contains("Executable")   && g.IsRunnable) ||
                        (activeFilters.Contains("Steam")        && g.Platforms.ContainsKey("Steam")) ||
                        (activeFilters.Contains("PlayStation")  && g.Platforms.ContainsKey("PlayStation")) ||
                        (activeFilters.Contains("Xbox")         && g.Platforms.ContainsKey("Xbox")) ||
                        (activeFilters.Contains("Completed100") && g.TotalPlatinumsCount > 0));
                }
            }

            // 3. Primary rule: runnable games (executable or with secondary launcher) are sorted first
            var primarySort = query.OrderByDescending(g => g.IsRunnable);

            // 4. Secondary sort (OrderBy preference)
            query = Config.OrderBy switch
            {
                "Alphabetical"  => primarySort.ThenBy(g => g.DisplayTitle),

                "Platinums"     => primarySort.ThenByDescending(g => g.TotalPlatinumsCount)
                                              .ThenByDescending(g => g.MaxCompletionPercentage)
                                              .ThenBy(g => g.DisplayTitle),

                "CompletionPct" => primarySort.ThenByDescending(g => g.MaxCompletionPercentage)
                                              .ThenBy(g => g.DisplayTitle),

                "LastPlayed"    => primarySort.ThenByDescending(g => g.LastPlayedUtc.HasValue)
                                              .ThenByDescending(g => g.LastPlayedUtc ?? DateTime.MinValue)
                                              .ThenBy(g => g.DisplayTitle),

                _               => primarySort.ThenByDescending(g => g.Platforms.Count)
                                              .ThenBy(g => g.DisplayTitle) // "Default"
            };

            return query.ToList();
        }

        /// <summary>Updates filter and sorting preferences on the fly, persists them, and refreshes UI.</summary>
        public void UpdateViewSettings(string showFilter, string orderBy)
        {
            Config.ShowFilter = showFilter;
            Config.OrderBy = orderBy;
            Config.Save();
            OnLibraryUpdated?.Invoke(GetSortedGames());
        }

        // =====================================================================
        // Fast Startup & Local Scanning
        // =====================================================================

        /// <summary>
        /// Fast startup routine: reads the on-disk cache then scans local Steam and Xbox installs (~20ms, no network).
        /// Heals custom games with configured local executables.
        /// </summary>
        public void LoadCacheAndLocalGames()
        {
            try
            {
                if (File.Exists(AppConfig.CacheFilePath))
                {
                    var cachedList = JsonSerializer.Deserialize<List<UnifiedGame>>(File.ReadAllText(AppConfig.CacheFilePath));
                    if (cachedList != null)
                    {
                        _library.Clear();
                        foreach (var g in cachedList)
                        {
                            if (System.Text.RegularExpressions.Regex.IsMatch(g.NormalizedId, @"^appid\d+$"))
                                continue;

                            _library[g.NormalizedId] = g;
                        }
                    }
                }
            }
            catch { }

            // Rebind cached artwork paths if the user moved Covers/Heroes/Icons into C:\ProgramData\GameBox
            foreach (var g in _library.Values)
            {
                g.LocalCoverPath = RelocateArtworkToSharedIfMoved(g.LocalCoverPath, "Covers", g.NormalizedId, ".jpg");
                g.LocalHeroPath  = RelocateArtworkToSharedIfMoved(g.LocalHeroPath,  "Heroes", g.NormalizedId, ".jpg");
                g.LocalIconPath  = RelocateArtworkToSharedIfMoved(g.LocalIconPath,  "Icons",  g.NormalizedId, ".png");
            }

            // Restore ActionType for any game that has a local launch command configured.
            // Provider-managed URIs and Xbox PC package paths must keep IsCustomGame = false
            // so uninstall cleanup always demotes or removes uninstalled titles.
            foreach (var g in _library.Values)
            {
                if (!string.IsNullOrEmpty(g.LaunchCommand))
                {
                    if (IsProviderManagedCommand(g.LaunchCommand))
                    {
                        g.IsCustomGame = false;
                    }
                    else if (g.IsCustomGame)
                    {
                        g.ActionType = GameActionType.Executable;
                    }
                }
                else if (g.IsCustomGame)
                {
                    g.ActionType = GameActionType.DisplayOnly;
                }
            }

            var installedSteamIds = PlatformProviders.SyncSteamLocal(_library, Config.SteamId64);
            var installedXboxIds = PlatformProviders.SyncXboxLocal(_library);
            PlatformProviders.CleanupUninstalledGames(_library, installedSteamIds, installedXboxIds);

            SyncThirdPartyLocal();
            PruneUninstalledEmptyEntries();

            PurgeHiddenGames();
            SaveCache();
            OnLibraryUpdated?.Invoke(GetSortedGames());
        }

        internal static bool IsProviderManagedCommand(string launchCommand) =>
            launchCommand.StartsWith("steam://", StringComparison.OrdinalIgnoreCase) ||
            launchCommand.StartsWith("com.epicgames.launcher://", StringComparison.OrdinalIgnoreCase) ||
            launchCommand.StartsWith("uplay://", StringComparison.OrdinalIgnoreCase) ||
            launchCommand.StartsWith("battlenet://", StringComparison.OrdinalIgnoreCase) ||
            IsXboxManagedPath(launchCommand);

        private static string RelocateArtworkToSharedIfMoved(string? currentPath, string subFolder, string normalizedId, string defaultExt)
        {
            if (!string.IsNullOrWhiteSpace(currentPath) && File.Exists(currentPath))
                return currentPath;

            try
            {
                string sharedDir = AppConfig.GetSharedMediaSubfolder(subFolder);
                if (!string.IsNullOrWhiteSpace(currentPath))
                {
                    string byFileName = Path.Combine(sharedDir, Path.GetFileName(currentPath));
                    if (File.Exists(byFileName))
                        return byFileName;
                }

                string byId = Path.Combine(sharedDir, $"{normalizedId}{defaultExt}");
                if (File.Exists(byId))
                    return byId;
            }
            catch { }

            return currentPath ?? "";
        }

        internal static bool IsXboxManagedPath(string launchCommand) =>
            launchCommand.Contains(@"\XboxGames\", StringComparison.OrdinalIgnoreCase) ||
            launchCommand.Contains(@"\ModifiableWindowsApps\", StringComparison.OrdinalIgnoreCase) ||
            launchCommand.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase) ||
            Path.GetFileName(launchCommand).Equals("gamelaunchhelper.exe", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Removes non-custom entries that are no longer runnable and hold zero unlocked achievements
        /// across all platforms (e.g. uninstalled Steam demos or uninstalled Epic/Ubisoft/Battle.net titles).
        /// </summary>
        private void PruneUninstalledEmptyEntries()
        {
            var deadIds = _library
                .Where(kv =>
                {
                    UnifiedGame g = kv.Value;
                    if (g.IsCustomGame || g.IsRunnable)
                        return false;

                    return g.Platforms.Count == 0 || g.Platforms.Values.All(p => p.Unlocked == 0);
                })
                .Select(kv => kv.Key)
                .ToList();

            foreach (string id in deadIds)
            {
                _library.Remove(id);
            }
        }

        /// <summary>
        /// Scans Epic Games, Ubisoft Connect, and Battle.net for locally installed games
        /// and merges them into the library without overwriting existing entries.
        /// </summary>
        private void SyncThirdPartyLocal()
        {
            MergeGames(EpicGamesPlatformProvider.GetInstalledGames());
            MergeGames(UbisoftPlatformProvider.GetInstalledGames());
            MergeGames(BattleNetPlatformProvider.GetInstalledGames());
        }

        /// <summary>
        /// Adds detected games to the library. Existing entries are updated only when
        /// their ActionType was DisplayOnly (i.e. the game was previously uninstalled).
        /// </summary>
        private void MergeGames(List<UnifiedGame> detected)
        {
            foreach (UnifiedGame game in detected)
            {
                if (Config.HiddenGames.Contains(game.NormalizedId))
                    continue;

                if (_library.TryGetValue(game.NormalizedId, out UnifiedGame? existing))
                {
                    // Re-enable launch if the game was previously uninstalled.
                    if (existing.ActionType == GameActionType.DisplayOnly)
                    {
                        existing.ActionType = GameActionType.Executable;
                        existing.LaunchCommand = game.LaunchCommand;
                    }
                    else if (!existing.IsCustomGame &&
                             !string.IsNullOrEmpty(existing.LaunchCommand) &&
                             existing.LaunchCommand.StartsWith("com.epicgames.launcher://", StringComparison.OrdinalIgnoreCase) &&
                             !string.IsNullOrEmpty(game.LaunchCommand) &&
                             !string.Equals(existing.LaunchCommand, game.LaunchCommand, StringComparison.OrdinalIgnoreCase))
                    {
                        // Upgrade legacy short Epic URIs (apps/{AppName}) to full CatalogNamespace:CatalogItemId:AppName URIs.
                        existing.LaunchCommand = game.LaunchCommand;
                    }

                    if (!string.IsNullOrEmpty(game.InstallDirectory) &&
                        (string.IsNullOrEmpty(existing.InstallDirectory) || !existing.IsCustomGame))
                    {
                        existing.InstallDirectory = game.InstallDirectory;
                    }
                }
                else
                {
                    _library[game.NormalizedId] = game;
                }
            }
        }

        private void PurgeHiddenGames()
        {
            if (Config.HiddenGames == null || Config.HiddenGames.Count == 0) return;
            foreach (var hiddenId in Config.HiddenGames)
            {
                _library.Remove(hiddenId);
            }
        }

        // =====================================================================
        // Cloud Synchronization
        // =====================================================================

        /// <summary>
        /// Synchronizes cloud platforms (Steam, PlayStation, Xbox) if the configured interval has elapsed,
        /// or immediately if forced by user action.
        /// </summary>
        public async Task SyncCloudIfNeededAsync(bool force = false, bool isStartup = false)
        {
            if (_isSyncingCloud) return;

            if (!force)
            {
                if (Config.SyncFrequency == "Manual")
                    return;

                if (Config.SyncFrequency == "Hourly")
                {
                    bool isExpired = (DateTime.UtcNow - Config.LastCloudSyncUtc).TotalMinutes >= 60;
                    if (!isExpired && _library.Count > 0)
                        return;
                }
                else if (Config.SyncFrequency == "Startup" && !isStartup)
                {
                    return;
                }
            }

            _isSyncingCloud = true;
            try
            {
                var installedSteamIds = PlatformProviders.SyncSteamLocal(_library, Config.SteamId64);
                var installedXboxIds = PlatformProviders.SyncXboxLocal(_library);
                PlatformProviders.CleanupUninstalledGames(_library, installedSteamIds, installedXboxIds);

                SyncThirdPartyLocal();
                PruneUninstalledEmptyEntries();
                PurgeHiddenGames();

                await Task.WhenAll(
                    PlatformProviders.SyncSteamCloudAsync(_library, Config.SteamApiKey, Config.SteamId64, installedSteamIds),
                    PlatformProviders.SyncPlayStationAsync(_library, Config.PsnNpsso),
                    PlatformProviders.SyncXboxAsync(_library, Config.OpenXblApiKey),
                    PlatformProviders.SyncRetroAchievementsAsync(_library, Config.RetroAchievementsUsername, Config.RetroAchievementsApiKey)
                );

                PruneUninstalledEmptyEntries();
                PurgeHiddenGames();

                foreach (var game in _library.Values)
                {
                    if (game.HasCustomCover && !string.IsNullOrEmpty(game.LocalCoverPath) && File.Exists(game.LocalCoverPath))
                        continue;

                    await CoverCacheHelper.EnsureCoverCachedAsync(game, Config.SteamGridDbApiKey);
                }

                await EnsureShelfIconsCachedAsync(notifyOnUpdate: false);

                Config.LastCloudSyncUtc = DateTime.UtcNow;
                Config.Save();
                SaveCache();
                AchievementDetailsService.ClearSessionCache();

                OnLibraryUpdated?.Invoke(GetSortedGames());
                OnShelvesUpdated?.Invoke();
            }
            finally
            {
                _isSyncingCloud = false;
            }
        }

        // =====================================================================
        // Cache Persistence
        // =====================================================================

        private void SaveCache()
        {
            Directory.CreateDirectory(AppConfig.AppDataFolder);
            var options = new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            };
            // Serialize the entire library so active filters never drop temporarily hidden items
            File.WriteAllText(AppConfig.CacheFilePath,
                JsonSerializer.Serialize(_library.Values.ToList(), options));
        }

        // =====================================================================
        // Custom Games & Cover Management
        // =====================================================================

        /// <summary>Adds a custom game pointing to a local executable or URL.</summary>
        public async Task AddCustomGameAsync(string title, string exePathOrUrl)
        {
            var (key, cleanTitle) = TitleNormalizer.Normalize(title);
            if (!_library.TryGetValue(key, out var game))
            {
                game = new UnifiedGame { NormalizedId = key, DisplayTitle = cleanTitle };
                _library[key] = game;
            }

            game.IsCustomGame = true;
            game.ActionType = GameActionType.Executable;
            game.LaunchCommand = exePathOrUrl;

            await CoverCacheHelper.EnsureCoverCachedAsync(game, Config.SteamGridDbApiKey);
            await Task.WhenAll(
                CoverCacheHelper.EnsureHeroCachedAsync(game, Config.SteamGridDbApiKey),
                CoverCacheHelper.EnsureIconCachedAsync(game, Config.SteamGridDbApiKey));

            SaveCache();
            OnLibraryUpdated?.Invoke(GetSortedGames());
        }

        /// <summary>
        /// Adds a custom game with options for automatic cover downloading or custom local artwork files (cover, icon, hero).
        /// </summary>
        public async Task<UnifiedGame> AddCustomGameWithOptionsAsync(
            string title,
            string exePathOrUrl,
            bool autoDownloadCover,
            string? customCoverPath,
            string? customIconPath = null,
            string? customHeroPath = null)
        {
            var (key, cleanTitle) = TitleNormalizer.Normalize(title);
            if (!_library.TryGetValue(key, out var game))
            {
                game = new UnifiedGame { NormalizedId = key, DisplayTitle = cleanTitle };
                _library[key] = game;
            }

            game.IsCustomGame = true;
            game.ActionType = GameActionType.Executable;
            game.LaunchCommand = exePathOrUrl;

            bool hasCustomIcon = !string.IsNullOrEmpty(customIconPath) && File.Exists(customIconPath);
            bool hasCustomHero = !string.IsNullOrEmpty(customHeroPath) && File.Exists(customHeroPath);

            if (!string.IsNullOrEmpty(customCoverPath) && File.Exists(customCoverPath))
            {
                SetCustomCover(game, customCoverPath);
            }
            else if (autoDownloadCover)
            {
                await CoverCacheHelper.EnsureCoverCachedAsync(game, Config.SteamGridDbApiKey);
                game.ReloadCoverImage();
            }

            if (hasCustomIcon)
            {
                SetCustomArtwork(
                    "Icons",
                    game.NormalizedId,
                    game.LocalIconPath,
                    customIconPath!,
                    ".png",
                    path => game.LocalIconPath = path,
                    game.ReloadIconImage);
            }

            if (hasCustomHero)
            {
                SetCustomArtwork(
                    "Heroes",
                    game.NormalizedId,
                    game.LocalHeroPath,
                    customHeroPath!,
                    ".jpg",
                    path => game.LocalHeroPath = path,
                    game.ReloadHeroImage);
            }

            if (autoDownloadCover)
            {
                var extraDownloads = new List<Task>();
                if (!hasCustomHero)
                    extraDownloads.Add(CoverCacheHelper.EnsureHeroCachedAsync(game, Config.SteamGridDbApiKey));
                if (!hasCustomIcon)
                    extraDownloads.Add(CoverCacheHelper.EnsureIconCachedAsync(game, Config.SteamGridDbApiKey));

                if (extraDownloads.Count > 0)
                    await Task.WhenAll(extraDownloads);
            }

            Config.HiddenGames.Remove(key);
            Config.Save();

            SaveCache();
            OnLibraryUpdated?.Invoke(GetSortedGames());
            return game;
        }

        /// <summary>Updates launch commands, secondary launcher settings, and artwork (cover, icon, hero) for an existing game.</summary>
        public void UpdateGameSettings(
            UnifiedGame game,
            string? launchCmd,
            string? modLaunchCmd,
            string? modDisplayName,
            string? newCoverFilePath = null,
            string? newIconFilePath = null,
            string? newHeroFilePath = null)
        {
            game.LaunchCommand = string.IsNullOrWhiteSpace(launchCmd) ? null : launchCmd.Trim();
            game.ModLaunchCommand = string.IsNullOrWhiteSpace(modLaunchCmd) ? null : modLaunchCmd.Trim();
            game.ModDisplayName = string.IsNullOrWhiteSpace(modDisplayName) ? "Play Modded" : modDisplayName.Trim();

            game.ActionType = !string.IsNullOrEmpty(game.LaunchCommand)
                ? GameActionType.Executable
                : GameActionType.DisplayOnly;

            if (!string.IsNullOrEmpty(newCoverFilePath))
            {
                SetCustomCover(game, newCoverFilePath);
            }

            bool iconChanged = false;
            if (!string.IsNullOrEmpty(newIconFilePath))
            {
                iconChanged = SetCustomArtwork(
                    "Icons",
                    game.NormalizedId,
                    game.LocalIconPath,
                    newIconFilePath,
                    ".png",
                    path => game.LocalIconPath = path,
                    game.ReloadIconImage);
            }

            if (!string.IsNullOrEmpty(newHeroFilePath))
            {
                SetCustomArtwork(
                    "Heroes",
                    game.NormalizedId,
                    game.LocalHeroPath,
                    newHeroFilePath,
                    ".jpg",
                    path => game.LocalHeroPath = path,
                    game.ReloadHeroImage);
            }

            SaveCache();
            OnLibraryUpdated?.Invoke(GetSortedGames());
            if (iconChanged)
            {
                OnShelvesUpdated?.Invoke();
            }
        }

        private void SetCustomCover(UnifiedGame game, string sourceImagePath)
        {
            if (SetCustomArtwork(
                "covers",
                game.NormalizedId,
                game.LocalCoverPath,
                sourceImagePath,
                ".jpg",
                path =>
                {
                    game.LocalCoverPath = path;
                    game.HasCustomCover = true;
                },
                game.ReloadCoverImage))
            {
                // Handled inside SetCustomArtwork
            }
        }

        private static bool SetCustomArtwork(
            string subFolder,
            string normalizedId,
            string? currentPath,
            string sourceImagePath,
            string defaultExt,
            Action<string> applyPath,
            Action reloadCache)
        {
            if (string.IsNullOrEmpty(sourceImagePath) || !File.Exists(sourceImagePath))
                return false;

            try
            {
                string targetDir = Path.Combine(AppConfig.AppDataFolder, subFolder);
                Directory.CreateDirectory(targetDir);

                string ext = Path.GetExtension(sourceImagePath).ToLowerInvariant();
                if (string.IsNullOrEmpty(ext)) ext = defaultExt;
                string destPath = Path.Combine(targetDir, $"{normalizedId}{ext}");

                reloadCache();

                if (!string.Equals(Path.GetFullPath(sourceImagePath), Path.GetFullPath(destPath), StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.IsNullOrEmpty(currentPath) &&
                        AppConfig.IsInsideUserAppData(currentPath) &&
                        File.Exists(currentPath) &&
                        !string.Equals(Path.GetFullPath(currentPath), Path.GetFullPath(destPath), StringComparison.OrdinalIgnoreCase))
                    {
                        try { File.Delete(currentPath); } catch { }
                    }

                    byte[] bytes = File.ReadAllBytes(sourceImagePath);
                    File.WriteAllBytes(destPath, bytes);
                }

                applyPath(destPath);
                reloadCache();
                return true;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[{subFolder} Update Error] {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Permanently removes a game from memory, deletes its cached cover file, and adds it
        /// to HiddenGames so cloud sync will not resurrect it.
        /// </summary>
        public void DeleteGame(UnifiedGame game)
        {
            if (game == null) return;

            _library.Remove(game.NormalizedId);

            if (!game.IsCustomGame || game.Platforms.Count > 0)
            {
                Config.HiddenGames.Add(game.NormalizedId);
                Config.Save();
            }

            if (!string.IsNullOrEmpty(game.LocalCoverPath) &&
                AppConfig.IsInsideUserAppData(game.LocalCoverPath) &&
                File.Exists(game.LocalCoverPath))
            {
                try { File.Delete(game.LocalCoverPath); } catch { }
            }

            SaveCache();
            OnLibraryUpdated?.Invoke(GetSortedGames());
        }

        // =====================================================================
        // Settings & Appearance Configuration
        // =====================================================================

        /// <summary>Saves all cloud API keys and sync frequency to settings.json.</summary>
        public void SaveSyncSettings(
            string syncFrequency,
            string steamApiKey,
            string steamId64,
            string psnNpsso,
            string openXblKey,
            string retroAchievementsUsername,
            string retroAchievementsApiKey,
            string steamGridDbKey)
        {
            Config.SyncFrequency = syncFrequency;
            Config.SteamApiKey = steamApiKey.Trim();
            Config.SteamId64 = steamId64.Trim();
            Config.PsnNpsso = psnNpsso.Trim();
            Config.OpenXblApiKey = openXblKey.Trim();
            Config.RetroAchievementsUsername = retroAchievementsUsername.Trim();
            Config.RetroAchievementsApiKey = retroAchievementsApiKey.Trim();
            Config.SteamGridDbApiKey = steamGridDbKey.Trim();
            Config.Save();
        }

        /// <summary>Updates whether achievement rank icons appear under covers, saves configuration, and refreshes UI.</summary>
        public void UpdateShowAchievementIconsSetting(bool show)
        {
            Config.ShowAchievementIconsOnCovers = show;
            UnifiedGame.GlobalShowAchievementIcons = show;
            Config.Save();
            OnLibraryUpdated?.Invoke(GetSortedGames());
        }

        /// <summary>Persists whether GameBox should launch automatically at Windows sign-in.</summary>
        public void UpdateLaunchAtStartupSetting(bool enabled)
        {
            Config.LaunchAtStartup = enabled;
            Config.Save();
        }

        // =====================================================================
        // Shelves Management
        // =====================================================================

        /// <summary>Updates a game's per-platform LastPlayed timestamp when launched from GameBox and persists cache.</summary>
        public void RecordGameLaunched(UnifiedGame? game, string? launchCommand = null)
        {
            if (game == null) return;

            string platform = InferLaunchPlatform(launchCommand ?? game.LaunchCommand);
            game.UpdateLastPlayed(platform, DateTime.UtcNow);
            SaveCache();

            if (string.Equals(Config.OrderBy, "LastPlayed", StringComparison.OrdinalIgnoreCase))
            {
                OnLibraryUpdated?.Invoke(GetSortedGames());
            }
        }

        private static string InferLaunchPlatform(string? launchCommand)
        {
            if (string.IsNullOrWhiteSpace(launchCommand)) return "PC";
            if (launchCommand.StartsWith("steam://", StringComparison.OrdinalIgnoreCase)) return "Steam";
            if (launchCommand.StartsWith("com.epicgames.launcher://", StringComparison.OrdinalIgnoreCase)) return "Epic Games";
            if (launchCommand.StartsWith("uplay://", StringComparison.OrdinalIgnoreCase)) return "Ubisoft Connect";
            if (launchCommand.StartsWith("battlenet://", StringComparison.OrdinalIgnoreCase)) return "Battle.net";
            if (IsXboxManagedPath(launchCommand)) return "Xbox";
            return "PC";
        }

        /// <summary>Downloads and caches the SteamGridDB hero banner for a game if not already cached.</summary>
        public async Task<bool> EnsureHeroCachedAsync(UnifiedGame game)
        {
            bool hadHero = !string.IsNullOrEmpty(game.LocalHeroPath) && File.Exists(game.LocalHeroPath);
            bool ok = await CoverCacheHelper.EnsureHeroCachedAsync(game, Config.SteamGridDbApiKey);
            if (ok && !hadHero)
            {
                SaveCache();
            }
            return ok;
        }

        /// <summary>Looks up a game in the full library by its normalized ID.</summary>
        public UnifiedGame? FindGameById(string normalizedId) =>
            !string.IsNullOrEmpty(normalizedId) && _library.TryGetValue(normalizedId, out var game)
                ? game
                : null;

        /// <summary>Returns all games in the library (unfiltered), sorted alphabetically.</summary>
        public List<UnifiedGame> GetAllGames() =>
            _library.Values.OrderBy(g => g.DisplayTitle, StringComparer.OrdinalIgnoreCase).ToList();

        /// <summary>
        /// Saves the user's shelf configurations (clamped to <see cref="AppConfig.MaxShelves"/>),
        /// notifies listeners, and downloads SteamGridDB square icons for newly pinned games.
        /// </summary>
        public void SaveShelves(List<ShelfConfig> shelves)
        {
            Config.Shelves = shelves.Take(AppConfig.MaxShelves).ToList();
            Config.Save();
            OnShelvesUpdated?.Invoke();
            _ = EnsureShelfIconsCachedAsync(notifyOnUpdate: true);
        }

        /// <summary>
        /// Downloads and caches SteamGridDB square icons for every game pinned to any shelf.
        /// </summary>
        public async Task EnsureShelfIconsCachedAsync(bool notifyOnUpdate = true)
        {
            if (Config.Shelves == null || Config.Shelves.Count == 0)
                return;

            var pinnedIds = Config.Shelves
                .SelectMany(s => s.Pins)
                .Select(p => p.GameId)
                .Where(id => !string.IsNullOrEmpty(id))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            bool anyDownloaded = false;
            foreach (string gameId in pinnedIds)
            {
                if (_library.TryGetValue(gameId, out var game))
                {
                    bool hadIcon = !string.IsNullOrEmpty(game.LocalIconPath) && File.Exists(game.LocalIconPath);
                    if (await CoverCacheHelper.EnsureIconCachedAsync(game, Config.SteamGridDbApiKey) && !hadIcon)
                    {
                        anyDownloaded = true;
                    }
                }
            }

            if (anyDownloaded)
            {
                SaveCache();
                if (notifyOnUpdate)
                {
                    OnShelvesUpdated?.Invoke();
                }
            }
        }

        /// <summary>
        /// Updates the persisted footer display name (clamped to <see cref="AppConfig.MaxUserNameLength"/>)
        /// and notifies listeners immediately.
        /// </summary>
        public void UpdateUserName(string? displayName)
        {
            string cleaned = (displayName ?? "").Trim();
            if (cleaned.Length > AppConfig.MaxUserNameLength)
                cleaned = cleaned.Substring(0, AppConfig.MaxUserNameLength);

            Config.UserName = string.IsNullOrEmpty(cleaned) ? AppConfig.DefaultUserName : cleaned;
            Config.Save();
            OnProfileUpdated?.Invoke();
        }

        /// <summary>
        /// Copies a user-selected image into AppData so it never breaks if the original file is moved,
        /// updates <see cref="AppConfig.UserProfileImagePath"/>, and notifies listeners immediately.
        /// </summary>
        public void UpdateUserProfileImage(string sourceImagePath)
        {
            if (string.IsNullOrWhiteSpace(sourceImagePath) || !File.Exists(sourceImagePath))
                return;

            string appData = AppConfig.AppDataFolder;
            Directory.CreateDirectory(appData);

            // Remove any previous copied avatar files with another extension
            foreach (string oldFile in Directory.GetFiles(appData, "user_avatar.*"))
            {
                try { File.Delete(oldFile); } catch { }
            }

            string ext = Path.GetExtension(sourceImagePath);
            if (string.IsNullOrWhiteSpace(ext)) ext = ".png";

            string destPath = Path.Combine(appData, "user_avatar" + ext.ToLowerInvariant());
            File.Copy(sourceImagePath, destPath, overwrite: true);

            Config.UserProfileImagePath = destPath;
            Config.Save();
            OnProfileUpdated?.Invoke();
        }

        /// <summary>
        /// Clears any custom profile picture and reverts to the bundled default image.
        /// </summary>
        public void ResetUserProfileImage()
        {
            try
            {
                foreach (string oldFile in Directory.GetFiles(AppConfig.AppDataFolder, "user_avatar.*"))
                {
                    try { File.Delete(oldFile); } catch { }
                }
            }
            catch { }

            Config.UserProfileImagePath = "";
            Config.Save();
            OnProfileUpdated?.Invoke();
        }

        /// <summary>
        /// Persists keyboard and controller toggle shortcuts and re-registers them immediately.
        /// Returns <c>true</c> if the keyboard hotkey registered cleanly (or is disabled), <c>false</c> on conflict.
        /// </summary>
        public bool UpdateShortcuts(string kbModifier, string kbKey, string ctrlBtn1, string ctrlBtn2)
        {
            Config.KeyboardShortcutModifier = string.IsNullOrWhiteSpace(kbModifier) ? "LeftAlt" : kbModifier.Trim();
            Config.KeyboardShortcutKey = string.IsNullOrWhiteSpace(kbKey) ? "G" : kbKey.Trim();
            Config.ControllerShortcutButton1 = string.IsNullOrWhiteSpace(ctrlBtn1) ? "Start" : ctrlBtn1.Trim();
            Config.ControllerShortcutButton2 = string.IsNullOrWhiteSpace(ctrlBtn2) ? "Back" : ctrlBtn2.Trim();
            Config.Save();

            return ApplyShortcutsHandler?.Invoke() ?? true;
        }

        public const string WindowTokenMain = "Main";
        public const string WindowTokenAchievements = "Achievements";
        public const string WindowTokenShelfPrefix = "Shelf:";

        public static string GetShelfWindowToken(string shelfId) => WindowTokenShelfPrefix + (shelfId ?? "");

        /// <summary>
        /// Returns the normalized horizontal window order containing Main, Achievements, and every configured shelf.
        /// Preserves saved ordering, removes deleted shelves, and appends any newly added shelves at the end.
        /// </summary>
        public List<string> GetNormalizedWindowLayoutOrder()
        {
            var validTokens = new List<string> { WindowTokenMain, WindowTokenAchievements };
            var shelves = (Config.Shelves ?? new List<ShelfConfig>()).Take(AppConfig.MaxShelves).ToList();
            foreach (var shelf in shelves)
            {
                if (!string.IsNullOrWhiteSpace(shelf.Id))
                    validTokens.Add(GetShelfWindowToken(shelf.Id));
            }

            var validSet = new HashSet<string>(validTokens, StringComparer.OrdinalIgnoreCase);
            var result = new List<string>();
            var added = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (Config.WindowLayoutOrder != null)
            {
                foreach (string token in Config.WindowLayoutOrder)
                {
                    if (validSet.Contains(token) && added.Add(token))
                    {
                        // Canonicalize casing from validTokens
                        string canonical = validTokens.First(v => string.Equals(v, token, StringComparison.OrdinalIgnoreCase));
                        result.Add(canonical);
                    }
                }
            }

            foreach (string token in validTokens)
            {
                if (added.Add(token))
                    result.Add(token);
            }

            return result;
        }

        /// <summary>
        /// Persists a new horizontal window layout order and notifies open windows to reposition immediately.
        /// </summary>
        public void UpdateWindowLayoutOrder(List<string> newOrder)
        {
            Config.WindowLayoutOrder = newOrder != null ? new List<string>(newOrder) : new List<string>();
            Config.WindowLayoutOrder = GetNormalizedWindowLayoutOrder();
            Config.Save();
            OnWindowLayoutUpdated?.Invoke();
        }

        /// <summary>
        /// Toggles visibility of all floating side shelves, persists the setting, and notifies listeners immediately.
        /// </summary>
        public void UpdateShowShelvesSetting(bool showShelves)
        {
            Config.ShowShelves = showShelves;
            Config.Save();
            OnShelvesUpdated?.Invoke();
        }

        /// <summary>
        /// Updates footer element visibility preferences, persists them, and notifies listeners immediately.
        /// </summary>
        public void UpdateFooterButtonsVisibility(bool showControllers, bool showSync, bool showShelves, bool showClose)
        {
            Config.ShowControllersOnFooter = showControllers;
            Config.ShowSyncButtonOnFooter = showSync;
            Config.ShowShelvesButtonOnFooter = showShelves;
            Config.ShowCloseButtonOnFooter = showClose;
            Config.Save();
            OnFooterButtonsUpdated?.Invoke();
        }

        /// <summary>
        /// Enables or disables controller Cursor Mode (showing or hiding its footer toggle button).
        /// </summary>
        public void UpdateEnableControllerCursorMode(bool enabled)
        {
            Config.EnableControllerCursorMode = enabled;
            Config.Save();
            OnFooterButtonsUpdated?.Invoke();
        }

        /// <summary>
        /// Updates whether secondary controllers are ignored and which controller is designated as primary.
        /// </summary>
        public void UpdatePrimaryControllerSettings(bool onlyPrimary, string? primaryControllerId)
        {
            Config.OnlyPrimaryControllerControlsApp = onlyPrimary;
            Config.PrimaryControllerId = (primaryControllerId ?? "").Trim();
            Config.Save();
            ApplyControllerFilterHandler?.Invoke();
        }

        /// <summary>
        /// Returns the effective pack URI for a known controller (saved custom icon or platform default).
        /// </summary>
        public string GetEffectiveControllerIconUri(KnownControllerEntry entry)
        {
            if (entry != null && !string.IsNullOrWhiteSpace(entry.Id) && Config.ControllerIcons != null)
            {
                foreach (var kv in Config.ControllerIcons)
                {
                    if (string.Equals(kv.Key, entry.Id, StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrWhiteSpace(kv.Value))
                    {
                        if (string.Equals(kv.Value, "pack://application:,,,/assets/icons/controllers/procontroller.png", StringComparison.OrdinalIgnoreCase))
                            return ControllerDetector.DefaultProControllerIconUri;
                        if (string.Equals(kv.Value, "pack://application:,,,/assets/icons/controllers/xbox.png", StringComparison.OrdinalIgnoreCase))
                            return ControllerDetector.DefaultXboxIconUri;
                        return kv.Value;
                    }
                }
            }

            return ControllerDetector.GetDefaultIconUri(entry?.Type);
        }

        /// <summary>
        /// Persists a custom icon URI for a physical controller ID and updates the live footer immediately.
        /// </summary>
        public void UpdateControllerIcon(string controllerId, string iconUri)
        {
            if (string.IsNullOrWhiteSpace(controllerId)) return;

            Config.ControllerIcons ??= new Dictionary<string, string>();

            // Remove any differently-cased existing key for this controller ID
            var existingKey = Config.ControllerIcons.Keys.FirstOrDefault(
                k => string.Equals(k, controllerId, StringComparison.OrdinalIgnoreCase));
            if (existingKey != null && existingKey != controllerId)
                Config.ControllerIcons.Remove(existingKey);

            string trimmedUri = (iconUri ?? "").Trim();
            if (string.IsNullOrEmpty(trimmedUri))
                Config.ControllerIcons.Remove(controllerId);
            else
                Config.ControllerIcons[controllerId] = trimmedUri;

            Config.Save();
            ApplyControllerIconHandler?.Invoke(controllerId, string.IsNullOrEmpty(trimmedUri) ? null : trimmedUri);
        }

        /// <summary>
        /// Updates and persists the user-defined custom display name for a specific controller hardware ID.
        /// Pass an empty string to revert to the hardware model name.
        /// </summary>
        public void UpdateControllerCustomName(string controllerId, string? customName)
        {
            if (string.IsNullOrWhiteSpace(controllerId) || Config.KnownControllers == null) return;

            var entry = Config.KnownControllers.FirstOrDefault(
                k => string.Equals(k.Id, controllerId, StringComparison.OrdinalIgnoreCase));
            if (entry == null) return;

            string cleaned = (customName ?? "").Trim();
            if (cleaned.Length > AppConfig.MaxControllerNameLength)
                cleaned = cleaned.Substring(0, AppConfig.MaxControllerNameLength);

            if (string.Equals(entry.CustomName, cleaned, StringComparison.Ordinal))
                return;

            entry.CustomName = cleaned;
            Config.Save();
        }

        /// <summary>
        /// Records currently connected physical controllers into the persistent history (<see cref="AppConfig.KnownControllers"/>).
        /// </summary>
        public void RegisterDetectedControllers(List<ControllerInfo> controllers)
        {
            var connectedIds = new HashSet<string>(
                controllers.Where(c => !string.IsNullOrWhiteSpace(c.UniqueId)).Select(c => c.UniqueId),
                StringComparer.OrdinalIgnoreCase);

            bool connectionSetChanged = !_currentlyConnectedControllerIds.SetEquals(connectedIds);
            _currentlyConnectedControllerIds = connectedIds;

            Config.KnownControllers ??= new List<KnownControllerEntry>();
            bool configDirty = false;

            foreach (var ctrl in controllers)
            {
                if (string.IsNullOrWhiteSpace(ctrl.UniqueId)) continue;

                var existing = Config.KnownControllers.FirstOrDefault(
                    k => string.Equals(k.Id, ctrl.UniqueId, StringComparison.OrdinalIgnoreCase));

                if (existing == null)
                {
                    Config.KnownControllers.Add(new KnownControllerEntry
                    {
                        Id = ctrl.UniqueId,
                        Name = ctrl.Name,
                        Type = ctrl.Type.ToString(),
                        LastSeenUtc = DateTime.UtcNow
                    });
                    configDirty = true;
                }
                else
                {
                    if (!string.Equals(existing.Name, ctrl.Name, StringComparison.Ordinal) ||
                        !string.Equals(existing.Type, ctrl.Type.ToString(), StringComparison.Ordinal))
                    {
                        existing.Name = ctrl.Name;
                        existing.Type = ctrl.Type.ToString();
                        configDirty = true;
                    }
                    existing.LastSeenUtc = DateTime.UtcNow;
                }
            }

            if (configDirty)
            {
                Config.Save();
            }

            if (configDirty || connectionSetChanged)
            {
                OnKnownControllersUpdated?.Invoke();
            }
        }

        /// <summary>
        /// Returns the effective path/URI to the user's profile picture: custom image file on disk if present,
        /// otherwise the embedded default avatar resource (<c>pack://application:,,,/assets/icons/user/user.png</c>).
        /// </summary>
        public static string? ResolveUserProfileImagePath(string? customPath)
        {
            if (!string.IsNullOrWhiteSpace(customPath) && File.Exists(customPath))
                return customPath;

            return "pack://application:,,,/assets/icons/user/user.png";
        }

        /// <summary>
        /// Releases transient hero bitmaps and in-memory achievement session caches when the UI is hidden.
        /// All data remains cached on disk for fast reopening.
        /// </summary>
        public void ReleaseIdleMemory()
        {
            foreach (var game in _library.Values)
            {
                game.ReloadHeroImage();
            }
            AchievementDetailsService.ClearSessionCache();
        }
    }
}
