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
        private static string? _xboxXuidCache;
        private static DateTime _openXblRateLimitedUntilUtc = DateTime.MinValue;
        private static bool IsOpenXblRateLimited() => DateTime.UtcNow < _openXblRateLimitedUntilUtc;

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

            if (game.Platforms.TryGetValue("RetroAchievements", out var raPlat))
                tasks.Add(FetchRetroAchievementsAsync(raPlat, config));

            var lists = await Task.WhenAll(tasks);
            var rawItems = lists.SelectMany(l => l).ToList();

            // Enrich achievements with Xbox widescreen artwork when available
            // (skip external OpenXBL lookup for RetroAchievements-only titles).
            bool wasRateLimitedBefore = IsOpenXblRateLimited();
            if (rawItems.Count > 0)
            {
                bool hasNonRaPlatform = rawItems.Any(i => !string.Equals(i.Platform, "RetroAchievements", StringComparison.OrdinalIgnoreCase));
                if (hasNonRaPlatform)
                {
                    await ApplyXboxArtworkAsync(game, rawItems, config);
                }
                else
                {
                    foreach (var item in rawItems)
                    {
                        item.BackgroundArtUrl = item.IconUrl;
                        item.IsXboxArt = false;
                    }
                }
            }
            bool hitRateLimit = IsOpenXblRateLimited() || (!wasRateLimitedBefore && IsOpenXblRateLimited());

            // Merge duplicate achievements across Steam / PlayStation / Xbox into a single entry
            // with averaged global rarity percentage and combined per-platform unlock dates.
            var merged = MergeAchievementsAcrossPlatforms(rawItems);

            // Avoid caching incomplete results if OpenXBL rate-limited us during fetch/art enrichment
            if (merged.Count > 0 && !hitRateLimit)
            {
                SessionCache[game.NormalizedId] = merged;
                await SaveDiskCacheAsync(game.NormalizedId, signature, merged);
            }

            return merged;
        }

        // =====================================================================
        // Persistent Achievement Data Cache (%AppData%/GameBox/Achievements)
        // =====================================================================

        private const int DiskCacheVersion = 4;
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
                .Where(kv => kv.Key is "Steam" or "PlayStation" or "Xbox" or "RetroAchievements")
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
            if (IsOpenXblRateLimited())
                return artMap;

            var debugTrace = new List<string>();
            try
            {
                var candidateTitleIds = new List<string>();

                // 1. Check already-cached Xbox profile lookup if loaded in memory (0 extra OpenXBL requests)
                if (_xboxTitleIdLookupCache != null &&
                    _xboxTitleIdLookupCache.TryGetValue(game.NormalizedId, out string? profileTid) &&
                    !string.IsNullOrWhiteSpace(profileTid))
                {
                    candidateTitleIds.Add(profileTid);
                }

                // 2. Resolve candidate Xbox TitleIds from public Microsoft Store catalog (0 OpenXBL quota used)
                var storeTitleIds = await ResolveXboxTitleIdsFromStoreAsync(game.DisplayTitle, game.NormalizedId, debugTrace);
                foreach (string tid in storeTitleIds)
                {
                    if (!candidateTitleIds.Contains(tid, StringComparer.OrdinalIgnoreCase))
                        candidateTitleIds.Add(tid);
                }

                if (candidateTitleIds.Count == 0)
                {
                    debugTrace.Add($"STORE-NO-TITLEID for '{game.DisplayTitle}' (norm={game.NormalizedId})");
                }

                string apiKey = openXblKey.Trim();

                // 3. Try at most 2 candidate TitleIds on OpenXBL (aborting immediately on rate limit)
                foreach (string titleId in candidateTitleIds.Take(2))
                {
                    if (IsOpenXblRateLimited()) break;

                    var items = await FetchAndParseXboxEndpointAsync(
                        $"https://xbl.io/api/v2/achievements/title/{titleId}", apiKey, titleId, debugTrace: debugTrace);

                    foreach (var a in items)
                    {
                        string key = NormalizeAchievementKey(a.Name);
                        if (!string.IsNullOrEmpty(key) && !string.IsNullOrEmpty(a.IconUrl) && !artMap.ContainsKey(key))
                        {
                            artMap[key] = a.IconUrl;
                        }
                    }

                    if (artMap.Count > 0)
                        break;
                }
            }
            catch { }

            if (artMap.Count == 0 && debugTrace.Count > 0)
            {
                LogXboxDebug($"[ART:{game.DisplayTitle}]\n  " + string.Join("\n  ", debugTrace));
            }

            // Only cache empty results when not rate-limited so we retry once quota resets
            if (!IsOpenXblRateLimited())
            {
                XboxArtCache[game.NormalizedId] = artMap;
            }
            return artMap;
        }

        private static async Task<List<string>> ResolveXboxTitleIdsFromStoreAsync(
            string displayTitle,
            string normalizedId,
            List<string>? debugTrace = null)
        {
            var results = new List<string>();
            if (string.IsNullOrWhiteSpace(displayTitle))
                return results;

            try
            {
                string query = Uri.EscapeDataString(displayTitle.Trim());
                string[] suggestUrls =
                {
                    $"https://www.microsoft.com/msstoreapiprod/api/autosuggest?market=en-us&clientId=7F27B536-CF6B-4C65-8638-A0F8CBDFCA65&sources=DCatAll-Products,Iris-Products&filter=+ClientType:StoreWeb&counts=10,10&query={query}",
                    $"https://storeedgefd.dsx.mp.microsoft.com/v9.0/autosuggest?market=US&languages=en-US&clientId=7F27B536-CF6B-4C65-8638-A0F8CBDFCA65&query={query}"
                };

                var exactIds = new List<string>();
                var fuzzyIds = new List<string>();

                foreach (string suggestUrl in suggestUrls)
                {
                    try
                    {
                        using var req = new HttpRequestMessage(HttpMethod.Get, suggestUrl);
                        req.Headers.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
                        req.Headers.Add("Accept", "application/json");

                        var suggestResp = await Http.SendAsync(req);
                        string body = await suggestResp.Content.ReadAsStringAsync();

                        if (!suggestResp.IsSuccessStatusCode)
                        {
                            debugTrace?.Add($"SUGGEST-HTTP-{(int)suggestResp.StatusCode} {suggestUrl}");
                            continue;
                        }

                        using var doc = JsonDocument.Parse(body);
                        CollectBigIdsFromSuggestJson(doc.RootElement, normalizedId, exactIds, fuzzyIds);

                        if (exactIds.Count > 0 || fuzzyIds.Count > 0)
                            break;

                        string snippet = body.Length > 200 ? body.Substring(0, 200) : body;
                        debugTrace?.Add($"SUGGEST-0-MATCHES => {snippet}");
                    }
                    catch (Exception ex)
                    {
                        debugTrace?.Add($"SUGGEST-ERR => {ex.Message}");
                    }
                }

                var candidateIds = exactIds.Concat(fuzzyIds).Take(10).ToList();
                if (candidateIds.Count == 0)
                    return results;

                debugTrace?.Add($"BIGIDS={string.Join(",", candidateIds)}");

                var exactTids = new List<string>();
                var fuzzyTids = new List<string>();
                var bundledBigIds = new List<string>();

                await QueryDisplayCatalogForTitleIdsAsync(candidateIds, normalizedId, exactTids, fuzzyTids, bundledBigIds, debugTrace);

                // If top hits were bundles/editions without a direct XboxTitleId, resolve their bundled base game BigIds
                if (exactTids.Count == 0 && bundledBigIds.Count > 0)
                {
                    var extraIds = bundledBigIds
                        .Where(id => !candidateIds.Contains(id, StringComparer.OrdinalIgnoreCase))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .Take(10)
                        .ToList();
                    if (extraIds.Count > 0)
                    {
                        debugTrace?.Add($"BUNDLED-BIGIDS={string.Join(",", extraIds)}");
                        await QueryDisplayCatalogForTitleIdsAsync(extraIds, normalizedId, exactTids, fuzzyTids, null, debugTrace);
                    }
                }

                foreach (string tid in exactTids.Concat(fuzzyTids))
                {
                    if (!results.Contains(tid, StringComparer.OrdinalIgnoreCase))
                        results.Add(tid);
                }
            }
            catch (Exception ex)
            {
                debugTrace?.Add($"STORE-ERR => {ex.Message}");
            }

            return results;
        }

        private static void CollectBigIdsFromSuggestJson(
            JsonElement root,
            string normalizedId,
            List<string> exactIds,
            List<string> fuzzyIds)
        {
            // Shape A: msstoreapiprod => { ResultSets: [ { Suggests: [ { Title, Url, Metas: [...] } ] } ] }
            if (root.TryGetProperty("ResultSets", out var sets) && sets.ValueKind == JsonValueKind.Array)
            {
                foreach (var set in sets.EnumerateArray())
                {
                    if (!set.TryGetProperty("Suggests", out var suggests) || suggests.ValueKind != JsonValueKind.Array)
                        continue;

                    foreach (var s in suggests.EnumerateArray())
                    {
                        string title = s.TryGetProperty("Title", out var tEl) ? tEl.GetString() ?? "" : "";
                        string pid = ExtractStoreBigId(s);
                        ClassifyStoreCandidate(title, pid, normalizedId, exactIds, fuzzyIds);
                    }
                }
            }

            // Shape B: storeedgefd => { Payload: { Results / Products } } or { Results: [ { Title, ProductId } ] }
            if (root.TryGetProperty("Results", out var resArr) && resArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var r in resArr.EnumerateArray())
                {
                    string title = r.TryGetProperty("Title", out var tEl) ? tEl.GetString() ?? "" : "";
                    string pid = ExtractStoreBigId(r);
                    ClassifyStoreCandidate(title, pid, normalizedId, exactIds, fuzzyIds);
                }
            }
        }

        private static void ClassifyStoreCandidate(
            string title,
            string pid,
            string normalizedId,
            List<string> exactIds,
            List<string> fuzzyIds)
        {
            if (string.IsNullOrWhiteSpace(pid) || string.IsNullOrWhiteSpace(title))
                return;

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

        private static string ExtractStoreBigId(JsonElement suggest)
        {
            if (suggest.TryGetProperty("ProductId", out var pEl))
            {
                string pid = pEl.GetString() ?? "";
                if (!string.IsNullOrWhiteSpace(pid)) return pid;
            }

            if (suggest.TryGetProperty("Metas", out var metas) && metas.ValueKind == JsonValueKind.Array)
            {
                foreach (var m in metas.EnumerateArray())
                {
                    if (m.TryGetProperty("Key", out var kEl) &&
                        string.Equals(kEl.GetString(), "BigCatalogId", StringComparison.OrdinalIgnoreCase) &&
                        m.TryGetProperty("Value", out var vEl))
                    {
                        string val = vEl.GetString() ?? "";
                        if (!string.IsNullOrWhiteSpace(val)) return val;
                    }
                }
            }

            // Fallback: extract 12-char BigId from URL (e.g. //www.microsoft.com/en-us/p/celeste/bwmql2vxzzhd)
            if (suggest.TryGetProperty("Url", out var urlEl))
            {
                string url = urlEl.GetString() ?? "";
                int qIdx = url.IndexOf('?');
                if (qIdx >= 0) url = url.Substring(0, qIdx);
                string lastSeg = url.TrimEnd('/').Split('/').LastOrDefault() ?? "";
                if (lastSeg.Length == 12 && lastSeg.All(char.IsLetterOrDigit))
                    return lastSeg.ToUpperInvariant();
            }

            return "";
        }

        private static async Task QueryDisplayCatalogForTitleIdsAsync(
            List<string> bigIds,
            string normalizedId,
            List<string> exactTids,
            List<string> fuzzyTids,
            List<string>? bundledBigIds,
            List<string>? debugTrace = null)
        {
            string catalogUrl = $"https://displaycatalog.mp.microsoft.com/v7.0/products?bigIds={string.Join(",", bigIds)}&market=US&languages=en-US";
            var catalogResp = await Http.GetAsync(catalogUrl);
            if (!catalogResp.IsSuccessStatusCode)
            {
                debugTrace?.Add($"CATALOG-HTTP-{(int)catalogResp.StatusCode}");
                return;
            }

            using var catDoc = JsonDocument.Parse(await catalogResp.Content.ReadAsStringAsync());
            if (!catDoc.RootElement.TryGetProperty("Products", out var products))
            {
                debugTrace?.Add("CATALOG-NO-PRODUCTS");
                return;
            }

            foreach (var prod in products.EnumerateArray())
            {
                string? foundXboxTid = ExtractXboxTitleIdFromProduct(prod);

                // Always collect bundled child BigIds in case the main product is a bundle/edition
                if (bundledBigIds != null &&
                    prod.TryGetProperty("DisplaySkuAvailabilities", out var skus) &&
                    skus.ValueKind == JsonValueKind.Array)
                {
                    foreach (var skuAvail in skus.EnumerateArray())
                    {
                        if (skuAvail.TryGetProperty("Sku", out var sku) &&
                            sku.TryGetProperty("Properties", out var skuProps) &&
                            skuProps.TryGetProperty("BundledSkus", out var bundled) &&
                            bundled.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var b in bundled.EnumerateArray())
                            {
                                if (b.TryGetProperty("BigId", out var bIdEl))
                                {
                                    string bId = bIdEl.GetString() ?? "";
                                    if (!string.IsNullOrWhiteSpace(bId))
                                        bundledBigIds.Add(bId);
                                }
                            }
                        }
                    }
                }

                if (string.IsNullOrWhiteSpace(foundXboxTid))
                    continue;

                string prodTitle = "";
                if (prod.TryGetProperty("LocalizedProperties", out var locs) && locs.GetArrayLength() > 0 &&
                    locs[0].TryGetProperty("ProductTitle", out var ptEl))
                {
                    prodTitle = ptEl.GetString() ?? "";
                }

                var (prodKey, _) = TitleNormalizer.Normalize(prodTitle);
                if (string.Equals(prodKey, normalizedId, StringComparison.OrdinalIgnoreCase))
                {
                    if (!exactTids.Contains(foundXboxTid, StringComparer.OrdinalIgnoreCase))
                        exactTids.Add(foundXboxTid);
                }
                else
                {
                    if (!fuzzyTids.Contains(foundXboxTid, StringComparer.OrdinalIgnoreCase))
                        fuzzyTids.Add(foundXboxTid);
                }
            }
        }

        private static string? ExtractXboxTitleIdFromProduct(JsonElement prod)
        {
            // 1. Direct Properties.XboxTitleId
            if (prod.TryGetProperty("Properties", out var props) &&
                props.ValueKind == JsonValueKind.Object &&
                props.TryGetProperty("XboxTitleId", out var propTid))
            {
                string tid = propTid.ValueKind == JsonValueKind.String ? (propTid.GetString() ?? "") : propTid.ToString();
                if (!string.IsNullOrWhiteSpace(tid) && tid != "0")
                    return tid;
            }

            // 2. AlternateIds[] with IdType == "XboxTitleId"
            if (prod.TryGetProperty("AlternateIds", out var altIds) && altIds.ValueKind == JsonValueKind.Array)
            {
                foreach (var alt in altIds.EnumerateArray())
                {
                    if (alt.TryGetProperty("IdType", out var idType) &&
                        string.Equals(idType.GetString(), "XboxTitleId", StringComparison.OrdinalIgnoreCase) &&
                        alt.TryGetProperty("Value", out var valEl))
                    {
                        string tid = valEl.ValueKind == JsonValueKind.String ? (valEl.GetString() ?? "") : valEl.ToString();
                        if (!string.IsNullOrWhiteSpace(tid) && tid != "0")
                            return tid;
                    }
                }
            }

            // 3. Fallback: deep scan for any nested XboxTitleId property inside SKU/Package metadata
            return FindNestedXboxTitleId(prod, depth: 0);
        }

        private static string? FindNestedXboxTitleId(JsonElement el, int depth)
        {
            if (depth > 6) return null;

            if (el.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in el.EnumerateObject())
                {
                    if (prop.Name.Equals("XboxTitleId", StringComparison.OrdinalIgnoreCase))
                    {
                        string tid = prop.Value.ValueKind == JsonValueKind.String
                            ? (prop.Value.GetString() ?? "")
                            : prop.Value.ToString();
                        if (!string.IsNullOrWhiteSpace(tid) && tid != "0" && tid != "null")
                            return tid;
                    }
                    else if (prop.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                    {
                        string? nested = FindNestedXboxTitleId(prop.Value, depth + 1);
                        if (!string.IsNullOrWhiteSpace(nested))
                            return nested;
                    }
                }
            }
            else if (el.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in el.EnumerateArray())
                {
                    if (item.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                    {
                        string? nested = FindNestedXboxTitleId(item, depth + 1);
                        if (!string.IsNullOrWhiteSpace(nested))
                            return nested;
                    }
                }
            }

            return null;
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
                {
                    LogXboxDebug($"[{game.DisplayTitle}] Missing Xbox titleId (NormalizedId={game.NormalizedId})");
                    return results;
                }

                string apiKey = config.OpenXblApiKey.Trim();
                var debugTrace = new List<string>();

                if (IsOpenXblRateLimited())
                {
                    debugTrace.Add("SKIPPED: OpenXBL rate limit cooldown active");
                    LogXboxDebug($"[{game.DisplayTitle}] titleId={titleId}\n  " + string.Join("\n  ", debugTrace));
                    return results;
                }

                bool isKnown360 = string.Equals(xboxPlat.SubPlatform, "Xbox 360", StringComparison.OrdinalIgnoreCase);

                if (isKnown360)
                {
                    // Go straight to the Xbox 360 endpoint (1 request instead of 2)
                    string? xuid = await GetOrLoadXboxXuidAsync(apiKey, debugTrace);
                    if (!string.IsNullOrWhiteSpace(xuid) && !IsOpenXblRateLimited())
                    {
                        results = await FetchAndParseXboxEndpointAsync(
                            $"https://xbl.io/api/v2/achievements/x360/{xuid}/title/{titleId}", apiKey, titleId, debugTrace: debugTrace);
                    }
                }
                else
                {
                    // 1. Modern Xbox One / Series X|S / PC endpoint
                    results = await FetchAndParseXboxEndpointAsync(
                        $"https://xbl.io/api/v2/achievements/title/{titleId}", apiKey, titleId, debugTrace: debugTrace);

                    // 2. Single clean fallback to the valid Xbox 360 endpoint if modern returned empty
                    if (results.Count == 0 && !IsOpenXblRateLimited())
                    {
                        string? xuid = await GetOrLoadXboxXuidAsync(apiKey, debugTrace);
                        if (!string.IsNullOrWhiteSpace(xuid) && !IsOpenXblRateLimited())
                        {
                            results = await FetchAndParseXboxEndpointAsync(
                                $"https://xbl.io/api/v2/achievements/x360/{xuid}/title/{titleId}", apiKey, titleId, debugTrace: debugTrace);
                        }
                    }
                }

                if (results.Count == 0 && debugTrace.Count > 0)
                {
                    LogXboxDebug($"[{game.DisplayTitle}] titleId={titleId}\n  " + string.Join("\n  ", debugTrace));
                }
            }
            catch { }

            return results;
        }

        private static async Task<List<AchievementItem>> FetchAndParseXboxEndpointAsync(
            string url,
            string apiKey,
            string titleId,
            string? contractVersion = null,
            List<string>? debugTrace = null)
        {
            if (IsOpenXblRateLimited())
                return new List<AchievementItem>();

            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.Add("X-Authorization", apiKey);
                req.Headers.Add("Accept", "application/json");
                req.Headers.Add("Accept-Language", "en-US");
                if (!string.IsNullOrEmpty(contractVersion))
                    req.Headers.Add("x-xbl-contract-version", contractVersion);

                var resp = await Http.SendAsync(req);
                string json = await resp.Content.ReadAsStringAsync();

                if ((int)resp.StatusCode == 429 ||
                    json.Contains("\"limitType\":\"Rate\"", StringComparison.OrdinalIgnoreCase) ||
                    json.Contains("\"code\":429", StringComparison.OrdinalIgnoreCase))
                {
                    _openXblRateLimitedUntilUtc = DateTime.UtcNow.AddSeconds(30);
                    string snippet = json.Length > 200 ? json.Substring(0, 200) : json;
                    debugTrace?.Add($"RATE-LIMIT {url} => {snippet}");
                    return new List<AchievementItem>();
                }

                if (!resp.IsSuccessStatusCode)
                {
                    string snippet = json.Length > 200 ? json.Substring(0, 200) : json;
                    debugTrace?.Add($"{(int)resp.StatusCode} {url} => {snippet}");
                    return new List<AchievementItem>();
                }

                var parsed = ParseXboxAchievementsJson(json, titleId);
                if (parsed.Count == 0)
                {
                    string snippet = json.Length > 250 ? json.Substring(0, 250) : json;
                    debugTrace?.Add($"200-EMPTY {url} => {snippet}");
                }
                return parsed;
            }
            catch (Exception ex)
            {
                debugTrace?.Add($"ERR {url} => {ex.Message}");
                return new List<AchievementItem>();
            }
        }

        private static void LogXboxDebug(string message)
        {
            try
            {
                string logPath = System.IO.Path.Combine(AppConfig.AppDataFolder, "xbox360_debug.log");
                System.IO.Directory.CreateDirectory(AppConfig.AppDataFolder);
                System.IO.File.AppendAllText(logPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}\n\n");
            }
            catch { }
        }

        private static List<AchievementItem> ParseXboxAchievementsJson(string json, string titleId)
        {
            var results = new List<AchievementItem>();
            if (string.IsNullOrWhiteSpace(json))
                return results;

            try
            {
                using var doc = JsonDocument.Parse(json);
                JsonElement root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("content", out var c))
                    root = c;

                JsonElement arr;
                if (root.ValueKind == JsonValueKind.Array)
                {
                    arr = root;
                }
                else if (root.ValueKind == JsonValueKind.Object &&
                         root.TryGetProperty("achievements", out var aEl) &&
                         aEl.ValueKind == JsonValueKind.Array)
                {
                    arr = aEl;
                }
                else
                {
                    return results;
                }

                string titleHex = uint.TryParse(titleId, out uint tidVal) ? tidVal.ToString("x8") : "";

                foreach (var a in arr.EnumerateArray())
                {
                    string name = a.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                    if (string.IsNullOrWhiteSpace(name))
                        continue;

                    // Modern Xbox uses progressState == "Achieved"; Xbox 360 uses boolean unlocked / unlockedOnline
                    bool unlocked = false;
                    if (a.TryGetProperty("progressState", out var psEl) && psEl.ValueKind == JsonValueKind.String)
                    {
                        unlocked = string.Equals(psEl.GetString(), "Achieved", StringComparison.OrdinalIgnoreCase);
                    }
                    else
                    {
                        if (a.TryGetProperty("unlocked", out var uEl) && uEl.ValueKind == JsonValueKind.True)
                            unlocked = true;
                        else if (a.TryGetProperty("unlockedOnline", out var uoEl) && uoEl.ValueKind == JsonValueKind.True)
                            unlocked = true;
                    }

                    string desc = unlocked
                        ? (a.TryGetProperty("description", out var dEl) ? dEl.GetString() ?? "" : "")
                        : (a.TryGetProperty("lockedDescription", out var ldEl) ? ldEl.GetString() ?? "" : "");

                    if (string.IsNullOrWhiteSpace(desc) && a.TryGetProperty("description", out var fb))
                        desc = fb.GetString() ?? "";

                    // Modern Xbox uses progression.timeUnlocked; Xbox 360 uses top-level timeUnlocked
                    DateTime? unlockUtc = null;
                    if (unlocked)
                    {
                        string? rawTime = null;
                        if (a.TryGetProperty("progression", out var prog) &&
                            prog.ValueKind == JsonValueKind.Object &&
                            prog.TryGetProperty("timeUnlocked", out var tu))
                        {
                            rawTime = tu.GetString();
                        }
                        else if (a.TryGetProperty("timeUnlocked", out var topTu) &&
                                 topTu.ValueKind == JsonValueKind.String)
                        {
                            rawTime = topTu.GetString();
                        }

                        if (!string.IsNullOrWhiteSpace(rawTime) &&
                            DateTime.TryParse(rawTime, null, DateTimeStyles.AdjustToUniversal, out DateTime parsedDt) &&
                            parsedDt.Year > 2000)
                        {
                            unlockUtc = parsedDt;
                        }
                    }

                    double? rarity = null;
                    if (a.TryGetProperty("rarity", out var rar) &&
                        rar.ValueKind == JsonValueKind.Object &&
                        rar.TryGetProperty("currentPercentage", out var cp))
                    {
                        if (cp.ValueKind == JsonValueKind.Number && cp.TryGetDouble(out double rVal))
                            rarity = rVal;
                        else if (cp.ValueKind == JsonValueKind.String &&
                                 double.TryParse(cp.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out double rsVal))
                            rarity = rsVal;
                    }

                    // Modern Xbox uses mediaAssets[0].url; Xbox 360 uses imageUnlocked / imageLocked or numeric imageId
                    string? iconUrl = null;
                    if (a.TryGetProperty("mediaAssets", out var assets) &&
                        assets.ValueKind == JsonValueKind.Array &&
                        assets.GetArrayLength() > 0)
                    {
                        iconUrl = assets[0].TryGetProperty("url", out var uEl) ? uEl.GetString() : null;
                    }
                    else if (unlocked && a.TryGetProperty("imageUnlocked", out var imgUnl) && imgUnl.ValueKind == JsonValueKind.String)
                    {
                        iconUrl = imgUnl.GetString();
                    }
                    else if (!unlocked && a.TryGetProperty("imageLocked", out var imgLock) && imgLock.ValueKind == JsonValueKind.String)
                    {
                        iconUrl = imgLock.GetString();
                    }
                    else if (a.TryGetProperty("imageUnlocked", out var imgAny) && imgAny.ValueKind == JsonValueKind.String)
                    {
                        iconUrl = imgAny.GetString();
                    }

                    if (string.IsNullOrWhiteSpace(iconUrl) &&
                        !string.IsNullOrEmpty(titleHex) &&
                        a.TryGetProperty("imageId", out var imgIdEl))
                    {
                        ulong imgId = 0;
                        bool parsedImg = imgIdEl.ValueKind == JsonValueKind.Number
                            ? imgIdEl.TryGetUInt64(out imgId)
                            : ulong.TryParse(imgIdEl.GetString(), out imgId);

                        if (parsedImg && imgId > 0)
                        {
                            iconUrl = $"https://image-ssl.xboxlive.com/global/t.{titleHex}/ach/0/{imgId:x}";
                        }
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

        private static string XboxXuidCachePath => System.IO.Path.Combine(AppConfig.AppDataFolder, "xbox_xuid.txt");

        private static async Task<string?> GetOrLoadXboxXuidAsync(string openXblKey, List<string>? debugTrace = null)
        {
            if (!string.IsNullOrWhiteSpace(_xboxXuidCache))
                return _xboxXuidCache;

            // Reuse persisted XUID on disk so we never have to call /account again across restarts
            try
            {
                if (System.IO.File.Exists(XboxXuidCachePath))
                {
                    string saved = (await System.IO.File.ReadAllTextAsync(XboxXuidCachePath)).Trim();
                    if (!string.IsNullOrWhiteSpace(saved) && saved.All(char.IsDigit))
                    {
                        _xboxXuidCache = saved;
                        return _xboxXuidCache;
                    }
                }
            }
            catch { }

            if (IsOpenXblRateLimited())
                return null;

            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, "https://xbl.io/api/v2/account");
                req.Headers.Add("X-Authorization", openXblKey);
                req.Headers.Add("Accept", "application/json");

                var resp = await Http.SendAsync(req);
                string body = await resp.Content.ReadAsStringAsync();

                if ((int)resp.StatusCode == 429 ||
                    body.Contains("\"limitType\":\"Rate\"", StringComparison.OrdinalIgnoreCase) ||
                    body.Contains("\"code\":429", StringComparison.OrdinalIgnoreCase))
                {
                    _openXblRateLimitedUntilUtc = DateTime.UtcNow.AddSeconds(30);
                    debugTrace?.Add($"XUID-RATE-LIMIT /account => {(body.Length > 200 ? body.Substring(0, 200) : body)}");
                    return null;
                }

                if (!resp.IsSuccessStatusCode)
                {
                    debugTrace?.Add($"XUID {(int)resp.StatusCode} /account => {(body.Length > 200 ? body.Substring(0, 200) : body)}");
                    return null;
                }

                using var doc = JsonDocument.Parse(body);
                JsonElement root = doc.RootElement.TryGetProperty("content", out var c) ? c : doc.RootElement;

                if (root.TryGetProperty("profileUsers", out var users) &&
                    users.ValueKind == JsonValueKind.Array &&
                    users.GetArrayLength() > 0)
                {
                    if (users[0].TryGetProperty("id", out var idEl))
                        _xboxXuidCache = idEl.ValueKind == JsonValueKind.String ? idEl.GetString() : idEl.ToString();
                    else if (users[0].TryGetProperty("hostId", out var hEl))
                        _xboxXuidCache = hEl.ValueKind == JsonValueKind.String ? hEl.GetString() : hEl.ToString();
                }
                else if (root.TryGetProperty("xuid", out var xEl))
                {
                    _xboxXuidCache = xEl.ValueKind == JsonValueKind.String ? xEl.GetString() : xEl.ToString();
                }

                if (!string.IsNullOrWhiteSpace(_xboxXuidCache))
                {
                    try
                    {
                        System.IO.Directory.CreateDirectory(AppConfig.AppDataFolder);
                        await System.IO.File.WriteAllTextAsync(XboxXuidCachePath, _xboxXuidCache.Trim());
                    }
                    catch { }
                }
                else
                {
                    debugTrace?.Add($"XUID-NOT-FOUND /account => {(body.Length > 200 ? body.Substring(0, 200) : body)}");
                }
            }
            catch (Exception ex)
            {
                debugTrace?.Add($"XUID-ERR => {ex.Message}");
            }

            return _xboxXuidCache;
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

        // =====================================================================
        // RetroAchievements (Hardcore-only)
        // =====================================================================

        private static async Task<List<AchievementItem>> FetchRetroAchievementsAsync(
            PlatformCompletion raPlat,
            AppConfig config)
        {
            var results = new List<AchievementItem>();
            if (string.IsNullOrWhiteSpace(config.RetroAchievementsUsername) ||
                string.IsNullOrWhiteSpace(config.RetroAchievementsApiKey) ||
                string.IsNullOrWhiteSpace(raPlat.PlatformGameId))
            {
                return results;
            }

            try
            {
                string user = config.RetroAchievementsUsername.Trim();
                string key = config.RetroAchievementsApiKey.Trim();
                string url =
                    $"https://retroachievements.org/API/API_GetGameInfoAndUserProgress.php" +
                    $"?z={Uri.EscapeDataString(user)}" +
                    $"&y={Uri.EscapeDataString(key)}" +
                    $"&u={Uri.EscapeDataString(user)}" +
                    $"&g={Uri.EscapeDataString(raPlat.PlatformGameId.Trim())}";

                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.UserAgent.ParseAdd("GameBox/1.0");

                using HttpResponseMessage resp = await Http.SendAsync(req);
                if (!resp.IsSuccessStatusCode)
                    return results;

                string body = await resp.Content.ReadAsStringAsync();
                if (string.IsNullOrWhiteSpace(body))
                    return results;

                using JsonDocument doc = JsonDocument.Parse(body);
                JsonElement root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                    return results;

                RetroAchievementsPlatformProvider.TryGetIntIgnoreCase(root, "NumDistinctPlayersHardcore", out int totalPlayersHc);

                if (!RetroAchievementsPlatformProvider.TryGetPropertyIgnoreCase(root, "Achievements", out JsonElement achEl))
                    return results;

                IEnumerable<JsonElement> achNodes = achEl.ValueKind switch
                {
                    JsonValueKind.Object => achEl.EnumerateObject().Select(p => p.Value),
                    JsonValueKind.Array => achEl.EnumerateArray(),
                    _ => Array.Empty<JsonElement>()
                };

                foreach (JsonElement ach in achNodes)
                {
                    if (ach.ValueKind != JsonValueKind.Object)
                        continue;

                    string title = RetroAchievementsPlatformProvider.GetStringIgnoreCase(ach, "Title");
                    if (string.IsNullOrWhiteSpace(title))
                        continue;

                    string desc = RetroAchievementsPlatformProvider.GetStringIgnoreCase(ach, "Description");
                    string badgeName = RetroAchievementsPlatformProvider.GetStringIgnoreCase(ach, "BadgeName");
                    string dateEarnedHcRaw = RetroAchievementsPlatformProvider.GetStringIgnoreCase(ach, "DateEarnedHardcore");

                    // Hardcore-only: an achievement counts as unlocked only when earned in Hardcore mode.
                    bool unlocked = !string.IsNullOrWhiteSpace(dateEarnedHcRaw);
                    DateTime? unlockUtc = null;
                    if (unlocked &&
                        DateTime.TryParse(
                            dateEarnedHcRaw,
                            CultureInfo.InvariantCulture,
                            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                            out DateTime parsedUtc) &&
                        parsedUtc.Year > 2000)
                    {
                        unlockUtc = parsedUtc;
                    }

                    double? rarity = null;
                    if (totalPlayersHc > 0 &&
                        RetroAchievementsPlatformProvider.TryGetIntIgnoreCase(ach, "NumAwardedHardcore", out int numAwardedHc))
                    {
                        double pct = Math.Clamp((double)numAwardedHc / totalPlayersHc * 100.0, 0.0, 100.0);
                        rarity = Math.Round(pct, 1);
                    }

                    string? iconUrl = !string.IsNullOrWhiteSpace(badgeName)
                        ? (unlocked
                            ? $"https://media.retroachievements.org/Badge/{badgeName}.png"
                            : $"https://media.retroachievements.org/Badge/{badgeName}_lock.png")
                        : null;

                    results.Add(new AchievementItem
                    {
                        Platform = "RetroAchievements",
                        Name = title,
                        Description = desc,
                        IconUrl = iconUrl,
                        IsUnlocked = unlocked,
                        UnlockTimeUtc = unlockUtc,
                        GlobalPercent = rarity
                    });
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[RetroAchievements Details Error] {ex.Message}");
            }

            return results;
        }
    }
}
