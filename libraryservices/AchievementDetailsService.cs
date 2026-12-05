using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;

namespace GameBox.Library
{
    /// <summary>
    /// Per-platform unlock and rarity data for a unified achievement.
    /// </summary>
    public class PlatformAchievementStatus
    {
        public string Platform { get; set; } = "";
        public bool IsUnlocked { get; set; }
        public DateTime? UnlockTimeUtc { get; set; }
        public double? GlobalPercent { get; set; }
    }

    /// <summary>
    /// Represents a unified achievement or trophy for a game, merged across Steam, PlayStation, and Xbox.
    /// </summary>
    public class AchievementItem
    {
        public string Platform { get; set; } = "";
        public string Name { get; set; } = "";
        public string Description { get; set; } = "";
        public string? IconUrl { get; set; }
        public string? BackgroundArtUrl { get; set; }
        public bool IsXboxArt { get; set; }
        public bool IsUnlocked { get; set; }
        public DateTime? UnlockTimeUtc { get; set; }
        public double? GlobalPercent { get; set; }
        public List<PlatformAchievementStatus> PlatformStatuses { get; set; } = new();

        [JsonIgnore]
        public string PercentLabel => GlobalPercent.HasValue
            ? $"{GlobalPercent.Value:0.#}%"
            : "";

        [JsonIgnore]
        public string PercentTooltip
        {
            get
            {
                var parts = PlatformStatuses
                    .Where(s => s.GlobalPercent.HasValue)
                    .Select(s => $"{s.Platform}: {s.GlobalPercent!.Value:0.#}%")
                    .ToList();
                return parts.Count > 1 ? string.Join("  •  ", parts) : PercentLabel;
            }
        }

        [JsonIgnore]
        public string UnlockStatusLabel
        {
            get
            {
                var unlocked = PlatformStatuses
                    .Where(s => s.IsUnlocked)
                    .OrderByDescending(s => s.UnlockTimeUtc ?? DateTime.MinValue)
                    .ToList();

                if (unlocked.Count == 0)
                {
                    if (!IsUnlocked) return "";
                    if (UnlockTimeUtc.HasValue)
                        return $"Unlocked on {Platform} on {UnlockTimeUtc.Value.ToLocalTime().ToString("dd/MM/yy", CultureInfo.InvariantCulture)}";
                    return $"Unlocked on {Platform}";
                }

                var parts = unlocked.Select(s => s.UnlockTimeUtc.HasValue
                    ? $"{s.Platform} on {s.UnlockTimeUtc.Value.ToLocalTime().ToString("dd/MM/yy", CultureInfo.InvariantCulture)}"
                    : s.Platform);

                return "Unlocked on " + string.Join(", ", parts);
            }
        }
    }

    /// <summary>
    /// On-demand fetcher for detailed unlocked and locked achievements across Steam,
    /// PlayStation Network, and Xbox Live, with per-session in-memory caching.
    /// </summary>
    public static class AchievementDetailsService
    {
        private static readonly HttpClient Http = new();
        private static readonly ConcurrentDictionary<string, List<AchievementItem>> SessionCache = new(StringComparer.OrdinalIgnoreCase);
        private static readonly ConcurrentDictionary<string, Dictionary<string, string>> XboxArtCache = new(StringComparer.OrdinalIgnoreCase);

        // Session-level lookup caches so games loaded from older library_cache.json (without PlatformGameId)
        // can resolve their PSN npCommunicationId / Xbox titleId on demand without requiring a full re-sync.
        private static Dictionary<string, (string npCommId, string platform)>? _psnIdLookupCache;
        private static Dictionary<string, string>? _xboxTitleIdLookupCache;

        /// <summary>
        /// Clears in-memory session caches so RAM is reclaimed when the popup is hidden or after a cloud sync.
        /// Persistent disk caches under <c>%AppData%/GameBox/Achievements</c> and <c>AchievementArt</c> remain intact.
        /// </summary>
        public static void ClearSessionCache()
        {
            SessionCache.Clear();
            XboxArtCache.Clear();
        }

        /// <summary>
        /// Loads detailed achievements for every platform registered on <paramref name="game"/>.
        /// Results are cached in memory for the current session to keep reopening instantaneous.
        /// </summary>
        public static async Task<List<AchievementItem>> GetAchievementsAsync(
            UnifiedGame game,
            AppConfig config,
            bool forceRefresh = false)
        {
            if (!forceRefresh && SessionCache.TryGetValue(game.NormalizedId, out var cached))
                return cached;

            // Persistent disk cache: reuse saved achievements while the game's unlock counts are unchanged
            string signature = BuildProgressSignature(game);
            if (!forceRefresh)
            {
                var diskItems = await TryLoadDiskCacheAsync(game.NormalizedId, signature);
                if (diskItems != null && diskItems.Count > 0)
                {
                    SessionCache[game.NormalizedId] = diskItems;
                    return diskItems;
                }
            }

            var tasks = new List<Task<List<AchievementItem>>>();

            if (game.Platforms.TryGetValue("Steam", out var steamPlat))
                tasks.Add(FetchSteamAchievementsAsync(steamPlat, config));

            if (game.Platforms.TryGetValue("PlayStation", out var psPlat))
                tasks.Add(FetchPlayStationTrophiesAsync(game, psPlat, config));

            if (game.Platforms.TryGetValue("Xbox", out var xboxPlat))
                tasks.Add(FetchXboxAchievementsAsync(game, xboxPlat, config));

            var lists = await Task.WhenAll(tasks);
            var rawItems = lists.SelectMany(l => l).ToList();

            // Enrich every achievement with Xbox widescreen artwork when available
            // (even for games only played on Steam or PlayStation, provided the game exists on Xbox).
            if (rawItems.Count > 0)
            {
                await ApplyXboxArtworkAsync(game, rawItems, config);
            }

            // Merge duplicate achievements across Steam / PlayStation / Xbox into a single entry
            // with averaged global rarity percentage and combined per-platform unlock dates.
            var merged = MergeAchievementsAcrossPlatforms(rawItems);

            if (merged.Count > 0)
            {
                SessionCache[game.NormalizedId] = merged;
                await SaveDiskCacheAsync(game.NormalizedId, signature, merged);
            }

            return merged;
        }

        // =====================================================================
        // Persistent Achievement Data Cache (%AppData%/GameBox/Achievements)
        // =====================================================================

        private const int DiskCacheVersion = 1;
        private static readonly TimeSpan DiskCacheMaxAge = TimeSpan.FromDays(14);

        private sealed class AchievementDiskCache
        {
            public int Version { get; set; }
            public string Signature { get; set; } = "";
            public DateTime SavedUtc { get; set; }
            public List<AchievementItem> Items { get; set; } = new();
        }

        private static string AchievementsCacheDir => System.IO.Path.Combine(AppConfig.AppDataFolder, "Achievements");

        private static string GetDiskCachePath(string normalizedId)
        {
            char[] invalid = System.IO.Path.GetInvalidFileNameChars();
            var safe = new string(normalizedId.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
            return System.IO.Path.Combine(AchievementsCacheDir, $"{safe}.json");
        }

        /// <summary>
        /// Signature of the game's tracked platforms and unlocked counts: when a sync reports new unlocks
        /// (or a new platform), the signature changes and achievements are re-downloaded.
        /// </summary>
        private static string BuildProgressSignature(UnifiedGame game)
        {
            return string.Join("|", game.Platforms
                .Where(kv => kv.Key is "Steam" or "PlayStation" or "Xbox")
                .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Select(kv => $"{kv.Key}:{kv.Value.Unlocked}"));
        }

        private static async Task<List<AchievementItem>?> TryLoadDiskCacheAsync(string normalizedId, string signature)
        {
            try
            {
                string path = GetDiskCachePath(normalizedId);
                if (!System.IO.File.Exists(path))
                    return null;

                await using var fs = System.IO.File.OpenRead(path);
                var entry = await JsonSerializer.DeserializeAsync<AchievementDiskCache>(fs);
                if (entry == null ||
                    entry.Version != DiskCacheVersion ||
                    !string.Equals(entry.Signature, signature, StringComparison.Ordinal) ||
                    DateTime.UtcNow - entry.SavedUtc > DiskCacheMaxAge)
                {
                    return null;
                }

                return entry.Items;
            }
            catch
            {
                return null;
            }
        }

        private static async Task SaveDiskCacheAsync(string normalizedId, string signature, List<AchievementItem> items)
        {
            try
            {
                System.IO.Directory.CreateDirectory(AchievementsCacheDir);
                string path = GetDiskCachePath(normalizedId);
                string tmp = path + ".tmp";

                var entry = new AchievementDiskCache
                {
                    Version = DiskCacheVersion,
                    Signature = signature,
                    SavedUtc = DateTime.UtcNow,
                    Items = items
                };

                await using (var fs = System.IO.File.Create(tmp))
                {
                    await JsonSerializer.SerializeAsync(fs, entry);
                }
                System.IO.File.Move(tmp, path, overwrite: true);
            }
            catch { }
        }

        private static List<AchievementItem> MergeAchievementsAcrossPlatforms(List<AchievementItem> rawItems)
        {
            var grouped = new Dictionary<string, List<AchievementItem>>(StringComparer.OrdinalIgnoreCase);
            var orderedKeys = new List<string>();

            foreach (var item in rawItems)
            {
                string key = NormalizeAchievementKey(item.Name);
                if (string.IsNullOrEmpty(key))
                    key = $"{item.Platform}:{item.Name}:{orderedKeys.Count}";

                if (!grouped.TryGetValue(key, out var bucket))
                {
                    bucket = new List<AchievementItem>();
                    grouped[key] = bucket;
                    orderedKeys.Add(key);
                }
                bucket.Add(item);
            }

            var merged = new List<AchievementItem>(orderedKeys.Count);
            foreach (string key in orderedKeys)
            {
                var bucket = grouped[key];

                // Deduplicate within the same platform just in case
                var statuses = bucket
                    .GroupBy(b => b.Platform, StringComparer.OrdinalIgnoreCase)
                    .Select(g =>
                    {
                        var best = g.OrderByDescending(x => x.IsUnlocked)
                                    .ThenByDescending(x => x.UnlockTimeUtc ?? DateTime.MinValue)
                                    .First();
                        return new PlatformAchievementStatus
                        {
                            Platform = best.Platform,
                            IsUnlocked = g.Any(x => x.IsUnlocked),
                            UnlockTimeUtc = g.Where(x => x.IsUnlocked && x.UnlockTimeUtc.HasValue)
                                             .Select(x => x.UnlockTimeUtc)
                                             .Max(),
                            GlobalPercent = g.Where(x => x.GlobalPercent.HasValue)
                                             .Select(x => x.GlobalPercent!.Value)
                                             .Cast<double?>()
                                             .FirstOrDefault()
                        };
                    })
                    .ToList();

                // Average global percentage across all platforms that report one
                var validPercents = statuses
                    .Where(s => s.GlobalPercent.HasValue)
                    .Select(s => s.GlobalPercent!.Value)
                    .ToList();
                double? avgPercent = validPercents.Count > 0 ? validPercents.Average() : null;

                // Pick best non-hidden description
                string bestDesc = bucket
                    .Select(b => b.Description)
                    .FirstOrDefault(d => !string.IsNullOrWhiteSpace(d) &&
                                         !d.Equals("Hidden achievement", StringComparison.OrdinalIgnoreCase) &&
                                         !d.Equals("Hidden trophy", StringComparison.OrdinalIgnoreCase))
                    ?? bucket.Select(b => b.Description).FirstOrDefault(d => !string.IsNullOrWhiteSpace(d))
                    ?? "";

                // Prefer Xbox widescreen artwork over square icons
                var artSource = bucket.FirstOrDefault(b => b.IsXboxArt && !string.IsNullOrEmpty(b.BackgroundArtUrl))
                                ?? bucket.FirstOrDefault(b => !string.IsNullOrEmpty(b.BackgroundArtUrl))
                                ?? bucket.FirstOrDefault(b => b.IsUnlocked && !string.IsNullOrEmpty(b.IconUrl))
                                ?? bucket.First();

                bool anyUnlocked = statuses.Any(s => s.IsUnlocked);
                DateTime? latestUnlock = statuses
                    .Where(s => s.IsUnlocked && s.UnlockTimeUtc.HasValue)
                    .Select(s => s.UnlockTimeUtc)
                    .Max();

                merged.Add(new AchievementItem
                {
                    Platform = string.Join(", ", statuses.Select(s => s.Platform)),
                    Name = bucket.First().Name,
                    Description = bestDesc,
                    IconUrl = bucket.FirstOrDefault(b => b.IsUnlocked && !string.IsNullOrEmpty(b.IconUrl))?.IconUrl
                              ?? bucket.FirstOrDefault(b => !string.IsNullOrEmpty(b.IconUrl))?.IconUrl,
                    BackgroundArtUrl = !string.IsNullOrEmpty(artSource.BackgroundArtUrl) ? artSource.BackgroundArtUrl : artSource.IconUrl,
                    IsXboxArt = artSource.IsXboxArt,
                    IsUnlocked = anyUnlocked,
                    UnlockTimeUtc = latestUnlock,
                    GlobalPercent = avgPercent,
                    PlatformStatuses = statuses
                });
            }

            return merged
                .OrderByDescending(a => a.IsUnlocked)
                .ThenByDescending(a => a.UnlockTimeUtc ?? DateTime.MinValue)
                .ThenByDescending(a => a.GlobalPercent ?? -1)
                .ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        // =====================================================================
        // Cross-Platform Xbox Achievement Artwork Enrichment
        // =====================================================================

        private static async Task ApplyXboxArtworkAsync(
            UnifiedGame game,
            List<AchievementItem> items,
            AppConfig config)
        {
            // 1. Seed lookup map from any Xbox achievements already fetched for this game
            var xboxArtMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in items)
            {
                if (string.Equals(item.Platform, "Xbox", StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrEmpty(item.IconUrl))
                {
                    item.BackgroundArtUrl = item.IconUrl;
                    item.IsXboxArt = true;

                    string key = NormalizeAchievementKey(item.Name);
                    if (!string.IsNullOrEmpty(key) && !xboxArtMap.ContainsKey(key))
                        xboxArtMap[key] = item.IconUrl;
                }
            }

            // 2. If this game wasn't fetched from Xbox, try looking up its Xbox TitleId via Store Catalog + OpenXBL
            bool needsExternalXboxLookup = items.Any(i => !i.IsXboxArt);
            if (needsExternalXboxLookup && xboxArtMap.Count == 0 && !string.IsNullOrWhiteSpace(config.OpenXblApiKey))
            {
                xboxArtMap = await GetOrFetchXboxArtworkMapAsync(game, config.OpenXblApiKey);
            }

            // 3. Apply Xbox artwork when a matching achievement name exists; otherwise fall back to platform icon
            foreach (var item in items)
            {
                if (item.IsXboxArt && !string.IsNullOrEmpty(item.BackgroundArtUrl))
                    continue;

                string key = NormalizeAchievementKey(item.Name);
                if (!string.IsNullOrEmpty(key) && xboxArtMap.TryGetValue(key, out string? xboxUrl) && !string.IsNullOrEmpty(xboxUrl))
                {
                    item.BackgroundArtUrl = xboxUrl;
                    item.IsXboxArt = true;
                }
                else
                {
                    item.BackgroundArtUrl = item.IconUrl;
                    item.IsXboxArt = false;
                }
            }
        }

        private static async Task<Dictionary<string, string>> GetOrFetchXboxArtworkMapAsync(
            UnifiedGame game,
            string openXblKey)
        {
            if (XboxArtCache.TryGetValue(game.NormalizedId, out var cached))
                return cached;

            var artMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                string? titleId = null;

                // First check user's Xbox profile lookup if already loaded or available
                var profileLookup = await GetOrLoadXboxTitleIdLookupAsync(openXblKey);
                if (profileLookup.TryGetValue(game.NormalizedId, out string? profileTid) && !string.IsNullOrWhiteSpace(profileTid))
                {
                    titleId = profileTid;
                }

                // Otherwise resolve Xbox TitleId from the public Microsoft Store catalog
                if (string.IsNullOrWhiteSpace(titleId))
                {
                    titleId = await ResolveXboxTitleIdFromStoreAsync(game.DisplayTitle, game.NormalizedId);
                }

                if (!string.IsNullOrWhiteSpace(titleId))
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get,
                        $"https://xbl.io/api/v2/achievements/title/{titleId}");
                    req.Headers.Add("X-Authorization", openXblKey.Trim());
                    req.Headers.Add("Accept", "application/json");
                    req.Headers.Add("Accept-Language", "en-US");

                    var resp = await Http.SendAsync(req);
                    if (resp.IsSuccessStatusCode)
                    {
                        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
                        JsonElement root = doc.RootElement.TryGetProperty("content", out var c) ? c : doc.RootElement;
                        if (root.TryGetProperty("achievements", out var arr))
                        {
                            foreach (var a in arr.EnumerateArray())
                            {
                                string name = a.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                                string? url = null;
                                if (a.TryGetProperty("mediaAssets", out var assets) && assets.GetArrayLength() > 0)
                                {
                                    url = assets[0].TryGetProperty("url", out var uEl) ? uEl.GetString() : null;
                                }

                                string key = NormalizeAchievementKey(name);
                                if (!string.IsNullOrEmpty(key) && !string.IsNullOrEmpty(url) && !artMap.ContainsKey(key))
                                {
                                    artMap[key] = url;
                                }
                            }
                        }
                    }
                }
            }
            catch { }

            XboxArtCache[game.NormalizedId] = artMap;
            return artMap;
        }

        private static async Task<string?> ResolveXboxTitleIdFromStoreAsync(string displayTitle, string normalizedId)
        {
            if (string.IsNullOrWhiteSpace(displayTitle))
                return null;

            try
            {
                string query = Uri.EscapeDataString(displayTitle.Trim());
                string suggestUrl = $"https://storeedgefd.dsx.mp.microsoft.com/v9.0/autosuggest?market=US&languages=en-US&clientId=7F27B536-CF6B-4C65-8638-A0F8CBDFCA65&query={query}";

                var suggestResp = await Http.GetAsync(suggestUrl);
                if (!suggestResp.IsSuccessStatusCode)
                    return null;

                var exactIds = new List<string>();
                var fuzzyIds = new List<string>();

                using (var doc = JsonDocument.Parse(await suggestResp.Content.ReadAsStringAsync()))
                {
                    if (doc.RootElement.TryGetProperty("ResultSets", out var sets))
                    {
                        foreach (var set in sets.EnumerateArray())
                        {
                            if (!set.TryGetProperty("Suggests", out var suggests)) continue;
                            foreach (var s in suggests.EnumerateArray())
                            {
                                string title = s.TryGetProperty("Title", out var tEl) ? tEl.GetString() ?? "" : "";
                                string pid = "";
                                if (s.TryGetProperty("ProductId", out var pEl))
                                    pid = pEl.GetString() ?? "";
                                else if (s.TryGetProperty("Metas", out var metas))
                                {
                                    foreach (var m in metas.EnumerateArray())
                                    {
                                        if (m.TryGetProperty("Key", out var kEl) &&
                                            string.Equals(kEl.GetString(), "BigCatalogId", StringComparison.OrdinalIgnoreCase) &&
                                            m.TryGetProperty("Value", out var vEl))
                                        {
                                            pid = vEl.GetString() ?? "";
                                            break;
                                        }
                                    }
                                }

                                if (string.IsNullOrWhiteSpace(pid) || string.IsNullOrWhiteSpace(title))
                                    continue;

                                var (candKey, _) = TitleNormalizer.Normalize(title);
                                if (string.Equals(candKey, normalizedId, StringComparison.OrdinalIgnoreCase))
                                {
                                    if (!exactIds.Contains(pid, StringComparer.OrdinalIgnoreCase))
                                        exactIds.Add(pid);
                                }
                                else if (candKey.Contains(normalizedId, StringComparison.OrdinalIgnoreCase) ||
                                         normalizedId.Contains(candKey, StringComparison.OrdinalIgnoreCase))
                                {
                                    if (!fuzzyIds.Contains(pid, StringComparer.OrdinalIgnoreCase))
                                        fuzzyIds.Add(pid);
                                }
                            }
                        }
                    }
                }

                var candidateIds = exactIds.Concat(fuzzyIds).Take(8).ToList();
                if (candidateIds.Count == 0)
                    return null;

                string catalogUrl = $"https://displaycatalog.mp.microsoft.com/v7.0/products?bigIds={string.Join(",", candidateIds)}&market=US&languages=en-US";
                var catalogResp = await Http.GetAsync(catalogUrl);
                if (!catalogResp.IsSuccessStatusCode)
                    return null;

                using var catDoc = JsonDocument.Parse(await catalogResp.Content.ReadAsStringAsync());
                if (!catDoc.RootElement.TryGetProperty("Products", out var products))
                    return null;

                string? fallbackTitleId = null;
                foreach (var prod in products.EnumerateArray())
                {
                    if (!prod.TryGetProperty("AlternateIds", out var altIds))
                        continue;

                    string? foundXboxTid = null;
                    foreach (var alt in altIds.EnumerateArray())
                    {
                        if (alt.TryGetProperty("IdType", out var idType) &&
                            string.Equals(idType.GetString(), "XboxTitleId", StringComparison.OrdinalIgnoreCase) &&
                            alt.TryGetProperty("Value", out var valEl))
                        {
                            string tid = valEl.ValueKind == JsonValueKind.String ? (valEl.GetString() ?? "") : valEl.ToString();
                            if (!string.IsNullOrWhiteSpace(tid) && tid != "0")
                            {
                                foundXboxTid = tid;
                                break;
                            }
                        }
                    }

                    if (string.IsNullOrWhiteSpace(foundXboxTid))
                        continue;

                    // Prefer exact title match over edition/bundle fuzzy match
                    string prodTitle = "";
                    if (prod.TryGetProperty("LocalizedProperties", out var locs) && locs.GetArrayLength() > 0 &&
                        locs[0].TryGetProperty("ProductTitle", out var ptEl))
                    {
                        prodTitle = ptEl.GetString() ?? "";
                    }

                    var (prodKey, _) = TitleNormalizer.Normalize(prodTitle);
                    if (string.Equals(prodKey, normalizedId, StringComparison.OrdinalIgnoreCase))
                        return foundXboxTid;

                    fallbackTitleId ??= foundXboxTid;
                }

                return fallbackTitleId;
            }
            catch
            {
                return null;
            }
        }

        private static string NormalizeAchievementKey(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "";
            var chars = new char[name.Length];
            int idx = 0;
            foreach (char c in name)
            {
                if (char.IsLetterOrDigit(c))
                    chars[idx++] = char.ToLowerInvariant(c);
            }
            return new string(chars, 0, idx);
        }

        // =====================================================================
        // Steam Detailed Achievements (Web API + Local VDF Fallback)
        // =====================================================================

        private static async Task<List<AchievementItem>> FetchSteamAchievementsAsync(
            PlatformCompletion steamPlat,
            AppConfig config)
        {
            string appId = !string.IsNullOrEmpty(steamPlat.PlatformGameId)
                ? steamPlat.PlatformGameId
                : steamPlat.ExtraInfo;

            if (string.IsNullOrEmpty(appId) || !int.TryParse(appId, out _))
                return new List<AchievementItem>();

            // Global percentages are public and work even when player stats fail
            var globalPercents = await FetchSteamGlobalPercentagesAsync(appId);

            // Try Steam Web API when credentials are available
            if (!string.IsNullOrWhiteSpace(config.SteamApiKey) && !string.IsNullOrWhiteSpace(config.SteamId64))
            {
                var apiItems = await FetchSteamApiAchievementsAsync(appId, config.SteamApiKey, config.SteamId64, globalPercents);
                if (apiItems.Count > 0)
                {
                    // If Web API reported 0 unlocked while local Steam client cache has unlocked achievements, prefer local
                    bool apiHasUnlocked = apiItems.Any(a => a.IsUnlocked);
                    if (!apiHasUnlocked && OperatingSystem.IsWindows())
                    {
                        var localItems = SteamLocalStatsReader.TryReadDetailedAchievements(
                            SteamPlatformProvider.ResolveSteamPath(), appId, config.SteamId64);
                        if (localItems.Any(a => a.IsUnlocked))
                        {
                            MergeLocalUnlockState(apiItems, localItems);
                        }
                    }
                    return apiItems;
                }
            }

            // Fallback: read directly from Steam's local appcache/stats binary VDF
            if (OperatingSystem.IsWindows())
            {
                var localItems = SteamLocalStatsReader.TryReadDetailedAchievements(
                    SteamPlatformProvider.ResolveSteamPath(), appId, config.SteamId64);
                return localItems;
            }

            return new List<AchievementItem>();
        }

        private static void MergeLocalUnlockState(List<AchievementItem> target, List<AchievementItem> local)
        {
            var localByName = local
                .GroupBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            foreach (var item in target)
            {
                if (localByName.TryGetValue(item.Name, out var loc) && loc.IsUnlocked)
                {
                    item.IsUnlocked = true;
                    item.UnlockTimeUtc ??= loc.UnlockTimeUtc;
                }
            }
        }

        private static async Task<List<AchievementItem>> FetchSteamApiAchievementsAsync(
            string appId,
            string apiKey,
            string steamId,
            Dictionary<string, double> globalPercents)
        {
            var results = new List<AchievementItem>();
            try
            {
                var playerTask = Http.GetAsync(
                    $"https://api.steampowered.com/ISteamUserStats/GetPlayerAchievements/v1/?key={apiKey}&steamid={steamId}&appid={appId}&l=english");
                var schemaTask = Http.GetAsync(
                    $"https://api.steampowered.com/ISteamUserStats/GetSchemaForGame/v2/?key={apiKey}&appid={appId}&l=english");

                await Task.WhenAll(playerTask, schemaTask);

                var schemaMap = new Dictionary<string, (string displayName, string desc, string icon, string iconGray)>(StringComparer.OrdinalIgnoreCase);
                if (schemaTask.Result.IsSuccessStatusCode)
                {
                    using var schemaDoc = JsonDocument.Parse(await schemaTask.Result.Content.ReadAsStringAsync());
                    if (schemaDoc.RootElement.TryGetProperty("game", out var gameEl) &&
                        gameEl.TryGetProperty("availableGameStats", out var statsEl) &&
                        statsEl.TryGetProperty("achievements", out var achSchemaArr))
                    {
                        foreach (var a in achSchemaArr.EnumerateArray())
                        {
                            string apiName = a.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                            if (string.IsNullOrEmpty(apiName)) continue;

                            string display = a.TryGetProperty("displayName", out var dn) ? dn.GetString() ?? apiName : apiName;
                            string desc = a.TryGetProperty("description", out var ds) ? ds.GetString() ?? "" : "";
                            string icon = a.TryGetProperty("icon", out var ic) ? ic.GetString() ?? "" : "";
                            string iconGray = a.TryGetProperty("icongray", out var ig) ? ig.GetString() ?? "" : "";
                            schemaMap[apiName] = (display, desc, icon, iconGray);
                        }
                    }
                }

                if (!playerTask.Result.IsSuccessStatusCode)
                    return results;

                using var playerDoc = JsonDocument.Parse(await playerTask.Result.Content.ReadAsStringAsync());
                if (playerDoc.RootElement.TryGetProperty("playerstats", out var pStats) &&
                    pStats.TryGetProperty("achievements", out var achArr))
                {
                    foreach (var a in achArr.EnumerateArray())
                    {
                        string apiName = a.TryGetProperty("apiname", out var an) ? an.GetString() ?? "" : "";
                        bool unlocked = a.TryGetProperty("achieved", out var ac) && ac.GetInt32() == 1;
                        long unlockUnix = a.TryGetProperty("unlocktime", out var ut) ? ut.GetInt64() : 0;

                        string name = a.TryGetProperty("name", out var nm) ? nm.GetString() ?? "" : "";
                        string desc = a.TryGetProperty("description", out var ds) ? ds.GetString() ?? "" : "";
                        string? iconUrl = null;

                        if (schemaMap.TryGetValue(apiName, out var s))
                        {
                            if (string.IsNullOrWhiteSpace(name)) name = s.displayName;
                            if (string.IsNullOrWhiteSpace(desc)) desc = s.desc;
                            iconUrl = unlocked ? s.icon : (!string.IsNullOrEmpty(s.iconGray) ? s.iconGray : s.icon);
                        }

                        if (string.IsNullOrWhiteSpace(name)) name = apiName;
                        if (!unlocked && string.IsNullOrWhiteSpace(desc)) desc = "Hidden achievement";

                        double? pct = globalPercents.TryGetValue(apiName, out double p) ? p : null;

                        results.Add(new AchievementItem
                        {
                            Platform = "Steam",
                            Name = name,
                            Description = desc,
                            IconUrl = iconUrl,
                            IsUnlocked = unlocked,
                            UnlockTimeUtc = unlocked && unlockUnix > 0
                                ? DateTimeOffset.FromUnixTimeSeconds(unlockUnix).UtcDateTime
                                : null,
                            GlobalPercent = pct
                        });
                    }
                }
            }
            catch { }

            return results;
        }

        private static async Task<Dictionary<string, double>> FetchSteamGlobalPercentagesAsync(string appId)
        {
            var map = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var resp = await Http.GetAsync(
                    $"https://api.steampowered.com/ISteamUserStats/GetGlobalAchievementPercentagesForApp/v2/?gameid={appId}");
                if (!resp.IsSuccessStatusCode) return map;

                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
                if (doc.RootElement.TryGetProperty("achievementpercentages", out var root) &&
                    root.TryGetProperty("achievements", out var arr))
                {
                    foreach (var item in arr.EnumerateArray())
                    {
                        string name = item.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                        if (string.IsNullOrEmpty(name)) continue;

                        if (item.TryGetProperty("percent", out var pEl))
                        {
                            if (pEl.ValueKind == JsonValueKind.Number && pEl.TryGetDouble(out double d))
                                map[name] = d;
                            else if (pEl.ValueKind == JsonValueKind.String &&
                                     double.TryParse(pEl.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out double ds))
                                map[name] = ds;
                        }
                    }
                }
            }
            catch { }
            return map;
        }

        // =====================================================================
        // PlayStation Network Detailed Trophies
        // =====================================================================

        private static async Task<List<AchievementItem>> FetchPlayStationTrophiesAsync(
            UnifiedGame game,
            PlatformCompletion psPlat,
            AppConfig config)
        {
            var results = new List<AchievementItem>();
            if (string.IsNullOrWhiteSpace(config.PsnNpsso))
                return results;

            try
            {
                string? token = await PlayStationPlatformProvider.GetPsnTokenAsync(config.PsnNpsso);
                if (string.IsNullOrEmpty(token)) return results;

                string npCommId = psPlat.PlatformGameId;
                string subPlat = psPlat.SubPlatform ?? "";

                // Resolve npCommunicationId on demand if the cache predates PlatformGameId
                if (string.IsNullOrWhiteSpace(npCommId))
                {
                    var lookup = await GetOrLoadPsnIdLookupAsync(token);
                    if (lookup.TryGetValue(game.NormalizedId, out var found))
                    {
                        npCommId = found.npCommId;
                        if (string.IsNullOrWhiteSpace(subPlat)) subPlat = found.platform;
                        psPlat.PlatformGameId = npCommId;
                    }
                }

                if (string.IsNullOrWhiteSpace(npCommId))
                    return results;

                // PS5 titles use npServiceName=trophy2 (or omitted), whereas PS4/PS3/Vita use npServiceName=trophy.
                string[] candidateParams = subPlat.Contains("PS5", StringComparison.OrdinalIgnoreCase)
                    ? new[] { "?npServiceName=trophy2", "", "?npServiceName=trophy" }
                    : new[] { "?npServiceName=trophy", "?npServiceName=trophy2", "" };

                string? defJson = null;
                string? earnJson = null;

                foreach (string serviceParam in candidateParams)
                {
                    using var defReq = new HttpRequestMessage(HttpMethod.Get,
                        $"https://m.np.playstation.com/api/trophy/v1/npCommunicationIds/{npCommId}/trophyGroups/all/trophies{serviceParam}");
                    defReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                    defReq.Headers.Add("User-Agent", "PlayStation/21090100 CFNetwork/1126 Darwin/19.5.0");
                    defReq.Headers.Add("Accept-Language", "en-US");

                    using var earnReq = new HttpRequestMessage(HttpMethod.Get,
                        $"https://m.np.playstation.com/api/trophy/v1/users/me/npCommunicationIds/{npCommId}/trophyGroups/all/trophies{serviceParam}");
                    earnReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                    earnReq.Headers.Add("User-Agent", "PlayStation/21090100 CFNetwork/1126 Darwin/19.5.0");
                    earnReq.Headers.Add("Accept-Language", "en-US");

                    var defTask = Http.SendAsync(defReq);
                    var earnTask = Http.SendAsync(earnReq);
                    await Task.WhenAll(defTask, earnTask);

                    if (defTask.Result.IsSuccessStatusCode)
                    {
                        defJson = await defTask.Result.Content.ReadAsStringAsync();
                        if (earnTask.Result.IsSuccessStatusCode)
                            earnJson = await earnTask.Result.Content.ReadAsStringAsync();
                        break;
                    }
                }

                if (string.IsNullOrEmpty(defJson))
                    return results;

                var earnedMap = new Dictionary<int, (bool earned, DateTime? earnedUtc, double? rate)>();
                if (!string.IsNullOrEmpty(earnJson))
                {
                    using var earnDoc = JsonDocument.Parse(earnJson);
                    if (earnDoc.RootElement.TryGetProperty("trophies", out var earnArr))
                    {
                        foreach (var t in earnArr.EnumerateArray())
                        {
                            if (!t.TryGetProperty("trophyId", out var idEl)) continue;
                            int id = idEl.GetInt32();
                            bool earned = t.TryGetProperty("earned", out var eEl) && eEl.GetBoolean();
                            DateTime? earnedUtc = null;
                            if (earned && t.TryGetProperty("earnedDateTime", out var dtEl) &&
                                DateTime.TryParse(dtEl.GetString(), null, DateTimeStyles.AdjustToUniversal, out DateTime parsedDt))
                            {
                                earnedUtc = parsedDt;
                            }

                            double? rate = null;
                            if (t.TryGetProperty("trophyEarnedRate", out var rEl))
                            {
                                string rStr = rEl.ValueKind == JsonValueKind.String ? (rEl.GetString() ?? "") : rEl.ToString();
                                if (double.TryParse(rStr, NumberStyles.Any, CultureInfo.InvariantCulture, out double rVal))
                                    rate = rVal;
                            }

                            earnedMap[id] = (earned, earnedUtc, rate);
                        }
                    }
                }

                using var defDoc = JsonDocument.Parse(defJson);
                if (defDoc.RootElement.TryGetProperty("trophies", out var defArr))
                {
                    foreach (var t in defArr.EnumerateArray())
                    {
                        int id = t.TryGetProperty("trophyId", out var idEl) ? idEl.GetInt32() : -1;
                        string name = t.TryGetProperty("trophyName", out var nEl) ? nEl.GetString() ?? "Hidden Trophy" : "Hidden Trophy";
                        string detail = t.TryGetProperty("trophyDetail", out var dEl) ? dEl.GetString() ?? "" : "";
                        string? icon = t.TryGetProperty("trophyIconUrl", out var iEl) ? iEl.GetString() : null;

                        earnedMap.TryGetValue(id, out var state);
                        if (!state.earned && string.IsNullOrWhiteSpace(detail))
                            detail = "Hidden trophy";

                        results.Add(new AchievementItem
                        {
                            Platform = "PlayStation",
                            Name = name,
                            Description = detail,
                            IconUrl = icon,
                            IsUnlocked = state.earned,
                            UnlockTimeUtc = state.earnedUtc,
                            GlobalPercent = state.rate
                        });
                    }
                }
            }
            catch { }

            return results;
        }

        private static async Task<Dictionary<string, (string npCommId, string platform)>> GetOrLoadPsnIdLookupAsync(string token)
        {
            if (_psnIdLookupCache != null)
                return _psnIdLookupCache;

            var map = new Dictionary<string, (string, string)>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get,
                    "https://m.np.playstation.com/api/trophy/v1/users/me/trophyTitles?limit=100");
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                req.Headers.Add("User-Agent", "PlayStation/21090100 CFNetwork/1126 Darwin/19.5.0");
                req.Headers.Add("Accept-Language", "en-US");

                var resp = await Http.SendAsync(req);
                if (resp.IsSuccessStatusCode)
                {
                    using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
                    if (doc.RootElement.TryGetProperty("trophyTitles", out var arr))
                    {
                        foreach (var title in arr.EnumerateArray())
                        {
                            string npId = title.TryGetProperty("npCommunicationId", out var npc) ? npc.GetString() ?? "" : "";
                            string rawName = title.TryGetProperty("trophyTitleName", out var n) ? n.GetString() ?? "" : "";
                            string plat = title.TryGetProperty("trophyTitlePlatform", out var p) ? p.GetString() ?? "PSN" : "PSN";
                            if (string.IsNullOrEmpty(npId) || string.IsNullOrEmpty(rawName)) continue;

                            var (key, _) = TitleNormalizer.Normalize(rawName);
                            if (!map.ContainsKey(key))
                                map[key] = (npId, plat);
                        }
                    }
                }
            }
            catch { }

            _psnIdLookupCache = map;
            return map;
        }

        // =====================================================================
        // Xbox Live Detailed Achievements (OpenXBL)
        // =====================================================================

        private static async Task<List<AchievementItem>> FetchXboxAchievementsAsync(
            UnifiedGame game,
            PlatformCompletion xboxPlat,
            AppConfig config)
        {
            var results = new List<AchievementItem>();
            if (string.IsNullOrWhiteSpace(config.OpenXblApiKey))
                return results;

            try
            {
                string titleId = xboxPlat.PlatformGameId;

                // Resolve Xbox TitleId on demand if the cache predates PlatformGameId
                if (string.IsNullOrWhiteSpace(titleId))
                {
                    var lookup = await GetOrLoadXboxTitleIdLookupAsync(config.OpenXblApiKey);
                    if (lookup.TryGetValue(game.NormalizedId, out string? foundId))
                    {
                        titleId = foundId;
                        xboxPlat.PlatformGameId = titleId;
                    }
                }

                if (string.IsNullOrWhiteSpace(titleId))
                    return results;

                using var req = new HttpRequestMessage(HttpMethod.Get,
                    $"https://xbl.io/api/v2/achievements/title/{titleId}");
                req.Headers.Add("X-Authorization", config.OpenXblApiKey.Trim());
                req.Headers.Add("Accept", "application/json");
                req.Headers.Add("Accept-Language", "en-US");

                var resp = await Http.SendAsync(req);
                if (!resp.IsSuccessStatusCode) return results;

                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
                JsonElement root = doc.RootElement.TryGetProperty("content", out var c) ? c : doc.RootElement;
                if (!root.TryGetProperty("achievements", out var arr)) return results;

                foreach (var a in arr.EnumerateArray())
                {
                    string name = a.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                    bool unlocked = a.TryGetProperty("progressState", out var psEl) &&
                                    string.Equals(psEl.GetString(), "Achieved", StringComparison.OrdinalIgnoreCase);

                    string desc = unlocked
                        ? (a.TryGetProperty("description", out var dEl) ? dEl.GetString() ?? "" : "")
                        : (a.TryGetProperty("lockedDescription", out var ldEl) ? ldEl.GetString() ?? "" : "");

                    if (string.IsNullOrWhiteSpace(desc) && a.TryGetProperty("description", out var fb))
                        desc = fb.GetString() ?? "";

                    DateTime? unlockUtc = null;
                    if (unlocked &&
                        a.TryGetProperty("progression", out var prog) &&
                        prog.TryGetProperty("timeUnlocked", out var tu) &&
                        DateTime.TryParse(tu.GetString(), null, DateTimeStyles.AdjustToUniversal, out DateTime parsedDt) &&
                        parsedDt.Year > 2000)
                    {
                        unlockUtc = parsedDt;
                    }

                    double? rarity = null;
                    if (a.TryGetProperty("rarity", out var rar) &&
                        rar.TryGetProperty("currentPercentage", out var cp))
                    {
                        if (cp.ValueKind == JsonValueKind.Number && cp.TryGetDouble(out double rVal))
                            rarity = rVal;
                        else if (cp.ValueKind == JsonValueKind.String &&
                                 double.TryParse(cp.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out double rsVal))
                            rarity = rsVal;
                    }

                    string? iconUrl = null;
                    if (a.TryGetProperty("mediaAssets", out var assets) && assets.GetArrayLength() > 0)
                    {
                        iconUrl = assets[0].TryGetProperty("url", out var uEl) ? uEl.GetString() : null;
                    }

                    results.Add(new AchievementItem
                    {
                        Platform = "Xbox",
                        Name = name,
                        Description = desc,
                        IconUrl = iconUrl,
                        IsUnlocked = unlocked,
                        UnlockTimeUtc = unlockUtc,
                        GlobalPercent = rarity
                    });
                }
            }
            catch { }

            return results;
        }

        private static async Task<Dictionary<string, string>> GetOrLoadXboxTitleIdLookupAsync(string openXblKey)
        {
            if (_xboxTitleIdLookupCache != null)
                return _xboxTitleIdLookupCache;

            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, "https://xbl.io/api/v2/achievements");
                req.Headers.Add("X-Authorization", openXblKey.Trim());
                req.Headers.Add("Accept", "application/json");
                req.Headers.Add("Accept-Language", "en-US");

                var resp = await Http.SendAsync(req);
                if (resp.IsSuccessStatusCode)
                {
                    using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
                    JsonElement root = doc.RootElement.TryGetProperty("content", out var c) ? c : doc.RootElement;
                    if (root.TryGetProperty("titles", out var arr))
                    {
                        foreach (var title in arr.EnumerateArray())
                        {
                            string rawName = title.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                            string tid = "";
                            if (title.TryGetProperty("titleId", out var tEl))
                                tid = tEl.ValueKind == JsonValueKind.String ? (tEl.GetString() ?? "") : tEl.ToString();

                            if (string.IsNullOrEmpty(rawName) || string.IsNullOrEmpty(tid)) continue;

                            var (key, _) = TitleNormalizer.Normalize(rawName);
                            if (!map.ContainsKey(key))
                                map[key] = tid;
                        }
                    }
                }
            }
            catch { }

            _xboxTitleIdLookupCache = map;
            return map;
        }
    }
}
