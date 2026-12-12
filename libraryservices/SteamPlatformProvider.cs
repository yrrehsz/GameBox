using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace GameBox.Library
{
    /// <summary>
    /// Handles local and cloud integration for Steam (installed manifest parsing, owned games, achievements).
    /// </summary>
    public static class SteamPlatformProvider
    {
        private static readonly HttpClient Http = new();

        private static readonly HashSet<string> IgnoredSteamIds = new()
        {
            "228980",  // Steamworks Common Redistributables
            "250820",  // SteamVR
            "431960",  // Wallpaper Engine
            "4099820", // Ubisoft Connect Services
        };

        private static readonly HashSet<string> IgnoredAppNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "Ubisoft Connect",
            "Ubisoft Connect Services",
            "Ubisoft Game Launcher",
            "Uplay",
            "Steamworks Common Redistributables",
            "SteamVR",
            "EA app",
            "Origin",
        };

        internal static bool IsIgnoredApp(string? appId, string? name)
        {
            if (!string.IsNullOrEmpty(appId) && IgnoredSteamIds.Contains(appId))
                return true;

            if (string.IsNullOrWhiteSpace(name))
                return false;

            string trimmed = name.Trim();
            if (IgnoredAppNames.Contains(trimmed))
                return true;

            return trimmed.StartsWith("Proton ", StringComparison.OrdinalIgnoreCase) ||
                   trimmed.StartsWith("Steam Linux Runtime", StringComparison.OrdinalIgnoreCase);
        }

        internal static string? ResolveSteamPath()
        {
            string? path = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string;
            if (!string.IsNullOrEmpty(path) && Directory.Exists(path))
                return path;

            path = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath", null) as string;
            if (!string.IsNullOrEmpty(path) && Directory.Exists(path))
                return path;

            path = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Valve\Steam", "InstallPath", null) as string;
            if (!string.IsNullOrEmpty(path) && Directory.Exists(path))
                return path;

            return null;
        }

        /// <summary>
        /// Fast local scan of Steam installations from Registry and libraryfolders.vdf (~15ms, zero network).
        /// </summary>
        public static HashSet<string> SyncLocal(Dictionary<string, UnifiedGame> library, string? steamId64 = null)
        {
            var installedAppIds = new HashSet<string>();
            if (!OperatingSystem.IsWindows()) return installedAppIds;

            // Purge any previously cached entries that match ignored runtimes/launchers (e.g. Ubisoft Connect Services)
            var keysToRemove = library.Where(kv =>
            {
                var g = kv.Value;
                string? appId = g.Platforms.TryGetValue("Steam", out var sp) ? sp.ExtraInfo : null;
                if (string.IsNullOrEmpty(appId) && g.LaunchCommand != null && g.LaunchCommand.StartsWith("steam://", StringComparison.OrdinalIgnoreCase))
                    appId = g.LaunchCommand.Split('/').LastOrDefault();
                return IsIgnoredApp(appId, g.DisplayTitle);
            }).Select(kv => kv.Key).ToList();

            foreach (string key in keysToRemove)
                library.Remove(key);

            // Reset only games managed by Steam before scanning
            foreach (var g in library.Values.Where(x => x.LaunchCommand != null && x.LaunchCommand.StartsWith("steam://", StringComparison.OrdinalIgnoreCase)))
            {
                g.ActionType = GameActionType.DisplayOnly;
            }

            string? steamPath = ResolveSteamPath();
            if (string.IsNullOrEmpty(steamPath)) return installedAppIds;

            var libraryFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                Path.GetFullPath(Path.Combine(steamPath, "steamapps"))
            };

            string vdfPath = Path.Combine(steamPath, "steamapps", "libraryfolders.vdf");
            if (File.Exists(vdfPath))
            {
                string vdfContent = File.ReadAllText(vdfPath);
                foreach (Match m in Regex.Matches(vdfContent, "\"path\"\\s+\"([^\"]+)\""))
                {
                    string extraPath = Path.GetFullPath(Path.Combine(m.Groups[1].Value.Replace("\\\\", "\\"), "steamapps"));
                    if (Directory.Exists(extraPath)) libraryFolders.Add(extraPath);
                }
            }

            foreach (string folder in libraryFolders)
            {
                if (!Directory.Exists(folder)) continue;

                foreach (string acfFile in Directory.GetFiles(folder, "appmanifest_*.acf"))
                {
                    string content = File.ReadAllText(acfFile);
                    string appId = Regex.Match(content, "\"appid\"\\s+\"(\\d+)\"").Groups[1].Value;
                    string name = Regex.Match(content, "\"name\"\\s+\"([^\"]+)\"").Groups[1].Value;
                    string installDir = Regex.Match(content, "\"installdir\"\\s+\"([^\"]+)\"").Groups[1].Value;
                    string stateFlagsStr = Regex.Match(content, "\"StateFlags\"\\s+\"(\\d+)\"").Groups[1].Value;
                    string lastPlayedStr = Regex.Match(content, "\"LastPlayed\"\\s+\"(\\d+)\"").Groups[1].Value;

                    if (IsIgnoredApp(appId, name)) continue;

                    // StateFlags bit 2 (value 4) = StateFullyInstalled; skip leftover/uninstalled manifests
                    if (int.TryParse(stateFlagsStr, out int stateFlags) && (stateFlags & 4) == 0)
                        continue;

                    // Verify the game directory in steamapps/common actually exists on disk
                    string fullInstallPath = Path.Combine(folder, "common", installDir);
                    if (string.IsNullOrWhiteSpace(installDir) || !Directory.Exists(fullInstallPath))
                        continue;

                    installedAppIds.Add(appId);

                    // When Steam records a placeholder name like "appid_311210" (e.g. Call of Duty: Black Ops III),
                    // resolve the real title from an existing library entry or from the installdir.
                    if (string.IsNullOrWhiteSpace(name) || name.StartsWith("appid_", StringComparison.OrdinalIgnoreCase))
                    {
                        var existingByAppId = library.Values.FirstOrDefault(g =>
                            (g.Platforms.TryGetValue("Steam", out var sp) && sp.ExtraInfo == appId) ||
                            (g.LaunchCommand != null && g.LaunchCommand.EndsWith($"/{appId}")));

                        if (existingByAppId != null && !string.IsNullOrWhiteSpace(existingByAppId.DisplayTitle))
                        {
                            name = existingByAppId.DisplayTitle;
                        }
                        else if (!string.IsNullOrWhiteSpace(installDir))
                        {
                            name = installDir;
                        }
                    }

                    // Remove any stale placeholder entry (e.g. "appid311210")
                    library.Remove($"appid{appId}");

                    var game = PlatformProviders.GetOrCreate(library, name);
                    game.ActionType = GameActionType.Executable;
                    game.LaunchCommand = $"steam://rungameid/{appId}";
                    game.InstallDirectory = fullInstallPath;
                    game.CoverUrl = $"https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/{appId}/library_600x900.jpg";

                    if (long.TryParse(lastPlayedStr, out long lastPlayedUnix) && lastPlayedUnix > 0)
                    {
                        DateTime playedUtc = DateTimeOffset.FromUnixTimeSeconds(lastPlayedUnix).UtcDateTime;
                        game.UpdateLastPlayed("Steam", playedUtc);
                    }

                    if (!game.Platforms.TryGetValue("Steam", out var steamPlat))
                    {
                        steamPlat = new PlatformCompletion
                        {
                            PlatformName = "Steam",
                            SubPlatform = "PC (Installed)",
                            ExtraInfo = appId,
                            PlatformGameId = appId
                        };
                        game.Platforms["Steam"] = steamPlat;
                    }
                    else
                    {
                        steamPlat.SubPlatform = "PC (Installed)";
                        steamPlat.ExtraInfo = appId;
                        steamPlat.PlatformGameId = appId;
                    }

                    // Populate achievements from local Steam stats cache when none are loaded yet
                    if (steamPlat.Total == 0)
                    {
                        var (found, unlocked, total) = SteamLocalStatsReader.TryReadAchievements(steamPath, appId, steamId64);
                        if (found && total > 0)
                        {
                            int pct = (int)Math.Round((double)unlocked / total * 100);
                            steamPlat.Unlocked = unlocked;
                            steamPlat.Total = total;
                            steamPlat.Percentage = pct;
                            steamPlat.IsCompleted100 = unlocked == total;
                        }
                    }
                }
            }

            // Demote SubPlatform label for cached Steam games that are no longer installed locally
            foreach (var g in library.Values)
            {
                if (g.Platforms.TryGetValue("Steam", out var sp) &&
                    !string.IsNullOrEmpty(sp.ExtraInfo) &&
                    !installedAppIds.Contains(sp.ExtraInfo) &&
                    sp.SubPlatform == "PC (Installed)")
                {
                    sp.SubPlatform = "PC (Cloud)";
                }
            }

            return installedAppIds;
        }

        /// <summary>
        /// Queries the Steam Web API for owned games and player achievement stats.
        /// </summary>
        public static async Task SyncCloudAsync(
            Dictionary<string, UnifiedGame> library,
            string apiKey,
            string steamId,
            HashSet<string> installedAppIds)
        {
            if (string.IsNullOrEmpty(apiKey) || string.IsNullOrEmpty(steamId)) return;

            string? steamPath = OperatingSystem.IsWindows() ? ResolveSteamPath() : null;
            var gamesToQuery = new List<(string appId, string name, bool isInstalled, DateTime? lastPlayedUtc)>();
            try
            {
                string ownedUrl = $"https://api.steampowered.com/IPlayerService/GetOwnedGames/v1/?key={apiKey}&steamid={steamId}&include_appinfo=true&include_played_free_games=true";
                using var doc = JsonDocument.Parse(await Http.GetStringAsync(ownedUrl));

                if (doc.RootElement.TryGetProperty("response", out var resp) && resp.TryGetProperty("games", out var gamesArr))
                {
                    foreach (var g in gamesArr.EnumerateArray())
                    {
                        string appId = g.GetProperty("appid").GetInt32().ToString();
                        string name = g.TryGetProperty("name", out var n) ? n.GetString() ?? "" : $"Steam App {appId}";
                        if (IsIgnoredApp(appId, name)) continue;

                        int playtime = g.TryGetProperty("playtime_forever", out var pt) ? pt.GetInt32() : 0;
                        long rtimeLast = g.TryGetProperty("rtime_last_played", out var rt) ? rt.GetInt64() : 0;
                        DateTime? lastPlayed = rtimeLast > 0
                            ? DateTimeOffset.FromUnixTimeSeconds(rtimeLast).UtcDateTime
                            : null;
                        bool isInst = installedAppIds.Contains(appId);

                        if (isInst || playtime > 0)
                            gamesToQuery.Add((appId, name, isInst, lastPlayed));
                    }
                }
            }
            catch { }

            foreach (var g in library.Values.Where(x => x.Platforms.ContainsKey("Steam")))
            {
                string appId = g.Platforms["Steam"].ExtraInfo;
                if (IsIgnoredApp(appId, g.DisplayTitle)) continue;

                if (!string.IsNullOrEmpty(appId) && !gamesToQuery.Any(q => q.appId == appId))
                    gamesToQuery.Add((appId, g.DisplayTitle, installedAppIds.Contains(appId), g.LastPlayedUtc));
            }

            using var semaphore = new SemaphoreSlim(6);
            var tasks = gamesToQuery.Select(async item =>
            {
                await semaphore.WaitAsync();
                try
                {
                    var (hasAch, unlocked, total) = await FetchAchievementsAsync(apiKey, steamId, item.appId);

                    // Fall back to local Steam appcache stats if the Web API failed or returned 0 achievements
                    if ((!hasAch || unlocked == 0) && !string.IsNullOrEmpty(steamPath))
                    {
                        var (localFound, localUnlocked, localTotal) =
                            SteamLocalStatsReader.TryReadAchievements(steamPath, item.appId, steamId);
                        if (localFound && localTotal > 0 && (!hasAch || localUnlocked > unlocked))
                        {
                            hasAch = true;
                            unlocked = localUnlocked;
                            total = localTotal;
                        }
                    }

                    if (!item.isInstalled && unlocked == 0) return;

                    lock (library)
                    {
                        var game = PlatformProviders.GetOrCreate(library, item.name);
                        if (string.IsNullOrEmpty(game.CoverUrl))
                            game.CoverUrl = $"https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/{item.appId}/library_600x900.jpg";

                        if (item.lastPlayedUtc.HasValue)
                        {
                            game.UpdateLastPlayed("Steam", item.lastPlayedUtc.Value);
                        }

                        if (item.isInstalled)
                        {
                            game.ActionType = GameActionType.Executable;
                            if (string.IsNullOrEmpty(game.LaunchCommand))
                                game.LaunchCommand = $"steam://rungameid/{item.appId}";
                        }

                        // Preserve previously cached stats if both Web API and local cache failed
                        if (!hasAch && game.Platforms.TryGetValue("Steam", out var existingSteam) && existingSteam.Total > 0)
                        {
                            existingSteam.SubPlatform = item.isInstalled ? "PC (Installed)" : "PC (Cloud)";
                            existingSteam.ExtraInfo = item.appId;
                            existingSteam.PlatformGameId = item.appId;
                            return;
                        }

                        int pct = total > 0 ? (int)Math.Round((double)unlocked / total * 100) : 0;
                        game.Platforms["Steam"] = new PlatformCompletion
                        {
                            PlatformName = "Steam",
                            SubPlatform = item.isInstalled ? "PC (Installed)" : "PC (Cloud)",
                            Unlocked = unlocked,
                            Total = total,
                            Percentage = pct,
                            IsCompleted100 = total > 0 && unlocked == total,
                            ExtraInfo = item.appId,
                            PlatformGameId = item.appId
                        };
                    }
                }
                finally
                {
                    semaphore.Release();
                }
            });

            await Task.WhenAll(tasks);
        }

        /// <summary>
        /// Resolves the local <c>steamapps/common/&lt;installdir&gt;</c> folder for a Steam AppID
        /// by inspecting <c>appmanifest_&lt;appId&gt;.acf</c> across all configured Steam libraries.
        /// </summary>
        public static string? TryResolveInstallDirectory(string appId)
        {
            if (string.IsNullOrWhiteSpace(appId) || !OperatingSystem.IsWindows())
                return null;

            try
            {
                string? steamPath = ResolveSteamPath();
                if (string.IsNullOrEmpty(steamPath)) return null;

                var libraryFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    Path.GetFullPath(Path.Combine(steamPath, "steamapps"))
                };

                string vdfPath = Path.Combine(steamPath, "steamapps", "libraryfolders.vdf");
                if (File.Exists(vdfPath))
                {
                    string vdfContent = File.ReadAllText(vdfPath);
                    foreach (Match m in Regex.Matches(vdfContent, "\"path\"\\s+\"([^\"]+)\""))
                    {
                        string extraPath = Path.GetFullPath(Path.Combine(m.Groups[1].Value.Replace("\\\\", "\\"), "steamapps"));
                        if (Directory.Exists(extraPath)) libraryFolders.Add(extraPath);
                    }
                }

                foreach (string folder in libraryFolders)
                {
                    string acfPath = Path.Combine(folder, $"appmanifest_{appId}.acf");
                    if (!File.Exists(acfPath)) continue;

                    string content = File.ReadAllText(acfPath);
                    string installDir = Regex.Match(content, "\"installdir\"\\s+\"([^\"]+)\"").Groups[1].Value;
                    if (string.IsNullOrWhiteSpace(installDir)) continue;

                    string fullPath = Path.Combine(folder, "common", installDir);
                    if (Directory.Exists(fullPath))
                        return fullPath;
                }
            }
            catch { }

            return null;
        }

        private static async Task<(bool hasAch, int unlocked, int total)> FetchAchievementsAsync(string apiKey, string steamId, string appId)
        {
            try
            {
                var resp = await Http.GetAsync($"https://api.steampowered.com/ISteamUserStats/GetPlayerAchievements/v1/?key={apiKey}&steamid={steamId}&appid={appId}");
                if (!resp.IsSuccessStatusCode) return (false, 0, 0);

                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
                if (doc.RootElement.TryGetProperty("playerstats", out var stats) && stats.TryGetProperty("achievements", out var achArray))
                {
                    int total = 0, unlocked = 0;
                    foreach (var a in achArray.EnumerateArray())
                    {
                        total++;
                        if (a.TryGetProperty("achieved", out var ach) && ach.GetInt32() == 1) unlocked++;
                    }
                    return (total > 0, unlocked, total);
                }
            }
            catch { }
            return (false, 0, 0);
        }
    }
}
