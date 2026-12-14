using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace GameBox.Library
{
    /// <summary>
    /// Handles cloud integration for RetroAchievements via the official Web API:
    /// 1) API_GetUserCompletionProgress.php — Hardcore-only progress for games with earned achievements.
    /// 2) API_GetUserRecentlyPlayedGames.php — recently played games (even with 0 unlocked achievements).
    /// 3) Locally cached RA catalog (API_GetGameList?f=1 across main consoles, politely throttled
    ///    with HTTP 429 retry) — matches custom games at 0 unlocked so users can browse all achievements.
    /// </summary>
    public static class RetroAchievementsPlatformProvider
    {
        private const int PageSize = 500;
        private const int CatalogVersion = 2; // v2: sequential throttled fetch with 429 retry + Nintendo DS guaranteed
        private const int RequestDelayMs = 350;
        private static readonly TimeSpan CatalogMaxAge = TimeSpan.FromDays(14);
        private static readonly HttpClient Http = CreateHttpClient();
        private static readonly SemaphoreSlim CatalogLock = new(1, 1);

        // Curated major consoles supported by RetroAchievements (Nintendo DS first so handheld/Pokemon sets resolve immediately).
        private static readonly int[] TargetConsoleIds =
        {
            18, // Nintendo DS
            5,  // Game Boy Advance
            6,  // Game Boy Color
            4,  // Game Boy
            16, // GameCube
            19, // Wii
            3,  // SNES / Super Famicom
            2,  // Nintendo 64
            7,  // NES / Famicom
            78, // Nintendo DSi
            12, // PlayStation
            21, // PlayStation 2
            41, // PSP
            1,  // Genesis / Mega Drive
            40, // Dreamcast
            39, // Saturn
            27  // Arcade
        };

        private static List<CatalogEntry>? _memoryCatalog;

        private sealed class CatalogEntry
        {
            public int Id { get; set; }
            public string Title { get; set; } = "";
            public string Console { get; set; } = "";
            public int NumAchievements { get; set; }
        }

        private sealed class CatalogCacheFile
        {
            public int Version { get; set; }
            public DateTime SavedUtc { get; set; }
            public List<int> ConsoleIds { get; set; } = new();
            public List<CatalogEntry> Games { get; set; } = new();
        }

        private static string CatalogCachePath => Path.Combine(AppConfig.AppDataFolder, "ra_catalog.json");

        private static HttpClient CreateHttpClient()
        {
            var client = new HttpClient { Timeout = TimeSpan.FromSeconds(25) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("GameBox/1.0");
            return client;
        }

        /// <summary>
        /// Queries RetroAchievements for the user's Hardcore achievement progress, recently played titles,
        /// and resolves unlinked custom games against the cached RetroAchievements catalog.
        /// </summary>
        public static async Task SyncCloudAsync(
            Dictionary<string, UnifiedGame> library,
            string username,
            string apiKey)
        {
            if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(apiKey))
                return;

            string user = username.Trim();
            string key = apiKey.Trim();
            var logLines = new List<string>();

            try
            {
                // 1. Earned progress (Hardcore-only)
                await SyncCompletionProgressAsync(library, user, key, logLines);

                // 2. Recently played titles (covers games launched on RA with 0 unlocked achievements)
                await SyncRecentlyPlayedAsync(library, user, key, logLines);

                // 3. Match unlinked custom games (with no platforms yet) against the cached RA catalog
                var unlinkedCustomGames = library.Values
                    .Where(g => g.IsCustomGame && g.Platforms.Count == 0)
                    .ToList();

                logLines.Add($"CUSTOM CHECK | unlinkedCustomGames={unlinkedCustomGames.Count}");

                if (unlinkedCustomGames.Count > 0)
                {
                    var catalog = await GetOrBuildCatalogAsync(user, key, logLines);
                    if (catalog.Count > 0)
                    {
                        var lookup = BuildCatalogLookup(catalog);
                        foreach (UnifiedGame customGame in unlinkedCustomGames)
                        {
                            if (TryMatchGameInLookup(customGame, lookup, out CatalogEntry? match) && match != null)
                            {
                                AttachZeroProgressCatalogMatch(customGame, match);
                                logLines.Add($"  CATALOG MATCH | \"{customGame.DisplayTitle}\" -> RA #{match.Id} \"{match.Title}\" ({match.Console}) [0/{match.NumAchievements} HC]");
                            }
                            else
                            {
                                logLines.Add($"  CATALOG MISS  | \"{customGame.DisplayTitle}\"");
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                logLines.Add($"EXCEPTION | {ex.GetType().Name}: {ex.Message}");
                System.Diagnostics.Debug.WriteLine($"[RetroAchievements Sync Error] {ex.Message}");
            }
            finally
            {
                if (logLines.Count > 0)
                    WriteSyncLog(string.Join(Environment.NewLine, logLines));
            }
        }

        /// <summary>
        /// On-demand catalog lookup for a single custom game (used by GameInfoWindow if the game was
        /// added or opened before a cloud sync ran). Returns true if a RetroAchievements set was attached.
        /// </summary>
        public static async Task<bool> TryAttachFromCatalogAsync(
            UnifiedGame game,
            string username,
            string apiKey)
        {
            if (game == null ||
                game.Platforms.ContainsKey("RetroAchievements") ||
                string.IsNullOrWhiteSpace(username) ||
                string.IsNullOrWhiteSpace(apiKey))
            {
                return false;
            }

            try
            {
                var logLines = new List<string>();
                var catalog = await GetOrBuildCatalogAsync(username.Trim(), apiKey.Trim(), logLines);
                if (catalog.Count == 0)
                    return false;

                var lookup = BuildCatalogLookup(catalog);
                if (!TryMatchGameInLookup(game, lookup, out CatalogEntry? match) || match == null)
                    return false;

                AttachZeroProgressCatalogMatch(game, match);
                return true;
            }
            catch
            {
                return false;
            }
        }

        // =====================================================================
        // Tier 1: Earned Completion Progress
        // =====================================================================

        private static async Task SyncCompletionProgressAsync(
            Dictionary<string, UnifiedGame> library,
            string user,
            string key,
            List<string> logLines)
        {
            int offset = 0;
            int total = int.MaxValue;

            while (offset < total)
            {
                string url =
                    $"https://retroachievements.org/API/API_GetUserCompletionProgress.php" +
                    $"?z={Uri.EscapeDataString(user)}&y={Uri.EscapeDataString(key)}&u={Uri.EscapeDataString(user)}&c={PageSize}&o={offset}";

                using HttpResponseMessage resp = await Http.GetAsync(url);
                if (!resp.IsSuccessStatusCode)
                {
                    logLines.Add($"PROGRESS HTTP {(int)resp.StatusCode} ({resp.ReasonPhrase}) for user='{user}'");
                    break;
                }

                string body = await resp.Content.ReadAsStringAsync();
                if (string.IsNullOrWhiteSpace(body))
                    break;

                using JsonDocument doc = JsonDocument.Parse(body);
                JsonElement root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                    break;

                if (TryGetIntIgnoreCase(root, "Total", out int reportedTotal))
                    total = reportedTotal;

                if (!TryGetPropertyIgnoreCase(root, "Results", out JsonElement results) ||
                    results.ValueKind != JsonValueKind.Array)
                {
                    break;
                }

                int pageCount = 0;
                foreach (JsonElement item in results.EnumerateArray())
                {
                    pageCount++;
                    ProcessProgressEntry(library, item, logLines);
                }

                if (offset == 0)
                    logLines.Add($"PROGRESS OK | user='{user}' | total={total} | page0={pageCount}");

                if (pageCount == 0 || pageCount < PageSize)
                    break;

                offset += pageCount;
            }
        }

        // =====================================================================
        // Tier 2: Recently Played Games (includes 0-achievement games)
        // =====================================================================

        private static async Task SyncRecentlyPlayedAsync(
            Dictionary<string, UnifiedGame> library,
            string user,
            string key,
            List<string> logLines)
        {
            try
            {
                string url =
                    $"https://retroachievements.org/API/API_GetUserRecentlyPlayedGames.php" +
                    $"?z={Uri.EscapeDataString(user)}&y={Uri.EscapeDataString(key)}&u={Uri.EscapeDataString(user)}&c=50";

                using HttpResponseMessage resp = await Http.GetAsync(url);
                if (!resp.IsSuccessStatusCode)
                    return;

                string body = await resp.Content.ReadAsStringAsync();
                if (string.IsNullOrWhiteSpace(body))
                    return;

                using JsonDocument doc = JsonDocument.Parse(body);
                if (doc.RootElement.ValueKind != JsonValueKind.Array)
                    return;

                int count = 0;
                foreach (JsonElement item in doc.RootElement.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;

                    string rawTitle = GetStringIgnoreCase(item, "Title");
                    TryGetIntIgnoreCase(item, "GameID", out int gameId);
                    TryGetIntIgnoreCase(item, "NumPossibleAchievements", out int maxPossible);
                    TryGetIntIgnoreCase(item, "NumAchievedHardcore", out int unlockedHc);
                    string consoleName = GetStringIgnoreCase(item, "ConsoleName");
                    string lastPlayedRaw = GetStringIgnoreCase(item, "LastPlayed");

                    if (string.IsNullOrWhiteSpace(rawTitle) || gameId <= 0 || maxPossible <= 0)
                        continue;

                    count++;
                    int pct = Math.Clamp((int)Math.Round((double)Math.Max(0, unlockedHc) / maxPossible * 100.0), 0, 100);
                    bool isMastered = unlockedHc >= maxPossible;

                    // Only attach to existing games if unlockedHc == 0 so we don't flood the library with 0% DisplayOnly entries
                    var matched = FindExistingGames(library, rawTitle);
                    if (matched.Count == 0 && unlockedHc <= 0)
                        continue;

                    if (matched.Count == 0)
                        matched = FindOrCreateGames(library, rawTitle);

                    foreach (UnifiedGame game in matched)
                    {
                        if (game.Platforms.ContainsKey("RetroAchievements"))
                            continue;

                        game.Platforms["RetroAchievements"] = new PlatformCompletion
                        {
                            PlatformName = "RetroAchievements",
                            PlatformGameId = gameId.ToString(CultureInfo.InvariantCulture),
                            Unlocked = Math.Max(0, unlockedHc),
                            Total = maxPossible,
                            Percentage = pct,
                            IsCompleted100 = isMastered,
                            ExtraInfo = consoleName
                        };

                        if (!string.IsNullOrWhiteSpace(lastPlayedRaw) &&
                            DateTime.TryParse(lastPlayedRaw, CultureInfo.InvariantCulture,
                                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                                out DateTime lastUtc) &&
                            lastUtc.Year > 2000)
                        {
                            if (!game.LastPlayedByPlatformUtc.TryGetValue("RetroAchievements", out var prev) || lastUtc > prev)
                                game.LastPlayedByPlatformUtc["RetroAchievements"] = lastUtc;
                            if (!game.LastPlayedUtc.HasValue || lastUtc > game.LastPlayedUtc.Value)
                                game.LastPlayedUtc = lastUtc;
                        }

                        logLines.Add($"  RECENT  | RA #{gameId} \"{rawTitle}\" ({consoleName}) [{unlockedHc}/{maxPossible} HC] -> \"{game.DisplayTitle}\"");
                    }
                }

                if (count > 0)
                    logLines.Add($"RECENT OK | count={count}");
            }
            catch { }
        }

        // =====================================================================
        // Tier 3: Cached RetroAchievements Catalog (for 0-unlocked custom games)
        // =====================================================================

        private static async Task<List<CatalogEntry>> GetOrBuildCatalogAsync(
            string user,
            string key,
            List<string> logLines)
        {
            if (_memoryCatalog != null && _memoryCatalog.Count > 0)
            {
                logLines.Add($"CATALOG MEM   | {_memoryCatalog.Count} games ready");
                return _memoryCatalog;
            }

            await CatalogLock.WaitAsync();
            try
            {
                if (_memoryCatalog != null && _memoryCatalog.Count > 0)
                {
                    logLines.Add($"CATALOG MEM   | {_memoryCatalog.Count} games ready");
                    return _memoryCatalog;
                }

                // 1. Try persistent disk cache (require v2 + all target consoles present)
                try
                {
                    if (File.Exists(CatalogCachePath))
                    {
                        await using var fs = File.OpenRead(CatalogCachePath);
                        var cached = await JsonSerializer.DeserializeAsync<CatalogCacheFile>(fs);
                        if (cached != null &&
                            cached.Version == CatalogVersion &&
                            cached.Games.Count > 0 &&
                            cached.ConsoleIds.Count >= TargetConsoleIds.Length - 2 &&
                            DateTime.UtcNow - cached.SavedUtc <= CatalogMaxAge)
                        {
                            _memoryCatalog = cached.Games;
                            logLines.Add($"CATALOG DISK  | loaded {_memoryCatalog.Count} games ({cached.ConsoleIds.Count} consoles)");
                            return _memoryCatalog;
                        }
                    }
                }
                catch { }

                // 2. Fetch target consoles sequentially with polite delay and HTTP 429 retry backoff
                var allEntries = new List<CatalogEntry>(8192);
                var succeededConsoles = new List<int>();
                int failedConsoles = 0;

                for (int idx = 0; idx < TargetConsoleIds.Length; idx++)
                {
                    int consoleId = TargetConsoleIds[idx];
                    if (idx > 0)
                        await Task.Delay(RequestDelayMs);

                    var (ok, entries) = await FetchConsoleGameListWithRetryAsync(user, key, consoleId);
                    if (ok)
                    {
                        succeededConsoles.Add(consoleId);
                        allEntries.AddRange(entries);
                    }
                    else
                    {
                        failedConsoles++;
                    }
                }

                logLines.Add($"CATALOG FETCH | fetched {allEntries.Count} base games across {succeededConsoles.Count}/{TargetConsoleIds.Length} consoles (failed={failedConsoles})");

                if (allEntries.Count > 0)
                {
                    _memoryCatalog = allEntries;

                    // Only persist to disk when virtually all consoles succeeded (never cache a rate-limited partial set)
                    if (succeededConsoles.Count >= TargetConsoleIds.Length - 2)
                    {
                        try
                        {
                            Directory.CreateDirectory(AppConfig.AppDataFolder);
                            string tmp = CatalogCachePath + ".tmp";
                            var cacheObj = new CatalogCacheFile
                            {
                                Version = CatalogVersion,
                                SavedUtc = DateTime.UtcNow,
                                ConsoleIds = succeededConsoles,
                                Games = allEntries
                            };
                            await using (var fs = File.Create(tmp))
                            {
                                await JsonSerializer.SerializeAsync(fs, cacheObj);
                            }
                            File.Move(tmp, CatalogCachePath, overwrite: true);
                        }
                        catch { }
                    }
                }

                return allEntries;
            }
            finally
            {
                CatalogLock.Release();
            }
        }

        private static async Task<(bool Ok, List<CatalogEntry> Entries)> FetchConsoleGameListWithRetryAsync(
            string user,
            string key,
            int consoleId)
        {
            const int maxAttempts = 3;
            string url =
                $"https://retroachievements.org/API/API_GetGameList.php" +
                $"?z={Uri.EscapeDataString(user)}&y={Uri.EscapeDataString(key)}&i={consoleId}&f=1";

            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                try
                {
                    using HttpResponseMessage resp = await Http.GetAsync(url);

                    if (resp.StatusCode == HttpStatusCode.TooManyRequests)
                    {
                        int delayMs = 2000 * attempt;
                        if (resp.Headers.RetryAfter?.Delta is TimeSpan delta && delta.TotalMilliseconds > 0)
                            delayMs = Math.Clamp((int)delta.TotalMilliseconds + 250, 1000, 10000);

                        await Task.Delay(delayMs);
                        continue;
                    }

                    if (!resp.IsSuccessStatusCode)
                        return (false, new List<CatalogEntry>());

                    string body = await resp.Content.ReadAsStringAsync();
                    if (string.IsNullOrWhiteSpace(body))
                        return (true, new List<CatalogEntry>());

                    using JsonDocument doc = JsonDocument.Parse(body);
                    if (doc.RootElement.ValueKind != JsonValueKind.Array)
                        return (false, new List<CatalogEntry>());

                    var result = new List<CatalogEntry>();
                    foreach (JsonElement item in doc.RootElement.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Object) continue;

                        TryGetIntIgnoreCase(item, "ID", out int id);
                        TryGetIntIgnoreCase(item, "NumAchievements", out int numAch);
                        string title = GetStringIgnoreCase(item, "Title");
                        string console = GetStringIgnoreCase(item, "ConsoleName");

                        if (id <= 0 || numAch <= 0 || string.IsNullOrWhiteSpace(title))
                            continue;

                        // Keep the cached catalog lean by skipping ~Hack~/~Homebrew~/[Subset entries
                        if (IsHackOrSubsetTitle(title))
                            continue;

                        result.Add(new CatalogEntry
                        {
                            Id = id,
                            Title = title,
                            Console = console,
                            NumAchievements = numAch
                        });
                    }

                    return (true, result);
                }
                catch
                {
                    if (attempt < maxAttempts)
                        await Task.Delay(1200 * attempt);
                }
            }

            return (false, new List<CatalogEntry>());
        }

        private static Dictionary<string, List<CatalogEntry>> BuildCatalogLookup(List<CatalogEntry> catalog)
        {
            var map = new Dictionary<string, List<CatalogEntry>>(StringComparer.Ordinal);
            foreach (CatalogEntry entry in catalog)
            {
                var keys = BuildCandidateMatchKeys(entry.Title);
                foreach (string k in keys)
                {
                    if (!map.TryGetValue(k, out var bucket))
                    {
                        bucket = new List<CatalogEntry>();
                        map[k] = bucket;
                    }
                    bucket.Add(entry);
                }
            }
            return map;
        }

        private static bool TryMatchGameInLookup(
            UnifiedGame game,
            Dictionary<string, List<CatalogEntry>> lookup,
            out CatalogEntry? bestMatch)
        {
            bestMatch = null;
            string userTitle = game.DisplayTitle ?? "";
            bool userWantsSpecial = userTitle.TrimStart().StartsWith("~", StringComparison.Ordinal) ||
                                    userTitle.Contains("subset", StringComparison.OrdinalIgnoreCase) ||
                                    userTitle.Contains("hack", StringComparison.OrdinalIgnoreCase);

            string exactFolded = FoldToAsciiAlnum(userTitle);
            string noVersionFolded = StripVersionWord(exactFolded);

            var candidates = new List<CatalogEntry>();
            if (!string.IsNullOrEmpty(exactFolded) && lookup.TryGetValue(exactFolded, out var exactList))
                candidates.AddRange(exactList);
            if (!string.IsNullOrEmpty(noVersionFolded) &&
                noVersionFolded != exactFolded &&
                lookup.TryGetValue(noVersionFolded, out var noVerList))
            {
                candidates.AddRange(noVerList);
            }

            if (candidates.Count == 0)
                return false;

            bestMatch = candidates
                .DistinctBy(c => c.Id)
                .Where(c => userWantsSpecial || !IsHackOrSubsetTitle(c.Title))
                .OrderByDescending(c => string.Equals(FoldToAsciiAlnum(c.Title), exactFolded, StringComparison.Ordinal))
                .ThenByDescending(c => c.NumAchievements)
                .FirstOrDefault();

            return bestMatch != null;
        }

        private static bool IsHackOrSubsetTitle(string title)
        {
            string trimmed = title.TrimStart();
            return trimmed.StartsWith("~", StringComparison.Ordinal) ||
                   title.Contains("[Subset", StringComparison.OrdinalIgnoreCase);
        }

        private static void AttachZeroProgressCatalogMatch(UnifiedGame game, CatalogEntry match)
        {
            game.Platforms["RetroAchievements"] = new PlatformCompletion
            {
                PlatformName = "RetroAchievements",
                PlatformGameId = match.Id.ToString(CultureInfo.InvariantCulture),
                Unlocked = 0,
                Total = match.NumAchievements,
                Percentage = 0,
                IsCompleted100 = false,
                ExtraInfo = match.Console
            };
        }

        // =====================================================================
        // Progress Entry & Title Matching Helpers
        // =====================================================================

        private static void ProcessProgressEntry(Dictionary<string, UnifiedGame> library, JsonElement item, List<string> logLines)
        {
            if (item.ValueKind != JsonValueKind.Object)
                return;

            string rawTitle = GetStringIgnoreCase(item, "Title");
            if (string.IsNullOrWhiteSpace(rawTitle))
                return;

            TryGetIntIgnoreCase(item, "GameID", out int gameId);
            if (gameId <= 0)
                return;

            TryGetIntIgnoreCase(item, "MaxPossible", out int maxPossible);
            if (maxPossible <= 0)
                return;

            // Count Hardcore achievements only.
            TryGetIntIgnoreCase(item, "NumAwardedHardcore", out int unlockedHardcore);
            if (unlockedHardcore < 0) unlockedHardcore = 0;

            string consoleName = GetStringIgnoreCase(item, "ConsoleName");
            string highestAwardKind = GetStringIgnoreCase(item, "HighestAwardKind");
            string mostRecentDateRaw = GetStringIgnoreCase(item, "MostRecentAwardedDate");

            int pct = Math.Clamp((int)Math.Round((double)unlockedHardcore / maxPossible * 100.0), 0, 100);
            bool isMastered = unlockedHardcore >= maxPossible ||
                              string.Equals(highestAwardKind, "mastered", StringComparison.OrdinalIgnoreCase);
            if (isMastered)
                pct = 100;

            var matchedGames = FindOrCreateGames(library, rawTitle);
            logLines.Add($"  RA #{gameId} \"{rawTitle}\" ({consoleName}) [{unlockedHardcore}/{maxPossible} HC] -> {string.Join(", ", matchedGames.ConvertAll(g => $"\"{g.DisplayTitle}\""))}");

            foreach (UnifiedGame game in matchedGames)
            {
                if (game.Platforms.TryGetValue("RetroAchievements", out var existing) &&
                    existing.PlatformGameId != gameId.ToString(CultureInfo.InvariantCulture) &&
                    existing.Unlocked > unlockedHardcore)
                {
                    continue;
                }

                game.Platforms["RetroAchievements"] = new PlatformCompletion
                {
                    PlatformName = "RetroAchievements",
                    PlatformGameId = gameId.ToString(CultureInfo.InvariantCulture),
                    Unlocked = unlockedHardcore,
                    Total = maxPossible,
                    Percentage = pct,
                    IsCompleted100 = isMastered,
                    ExtraInfo = consoleName
                };

                if (unlockedHardcore > 0 &&
                    !string.IsNullOrWhiteSpace(mostRecentDateRaw) &&
                    DateTime.TryParse(mostRecentDateRaw, CultureInfo.InvariantCulture,
                        DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                        out DateTime lastDateUtc) &&
                    lastDateUtc.Year > 2000)
                {
                    if (!game.LastPlayedByPlatformUtc.TryGetValue("RetroAchievements", out var prevPlat) || lastDateUtc > prevPlat)
                        game.LastPlayedByPlatformUtc["RetroAchievements"] = lastDateUtc;

                    if (!game.LastPlayedUtc.HasValue || lastDateUtc > game.LastPlayedUtc.Value)
                        game.LastPlayedUtc = lastDateUtc;
                }
            }
        }

        private static List<UnifiedGame> FindExistingGames(Dictionary<string, UnifiedGame> library, string rawTitle)
        {
            var (key, cleanTitle) = TitleNormalizer.Normalize(rawTitle);

            if (library.TryGetValue(key, out UnifiedGame? exact))
                return new List<UnifiedGame> { exact };

            var candidateKeys = BuildCandidateMatchKeys(cleanTitle);
            var matched = new List<UnifiedGame>();
            var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (UnifiedGame candidate in library.Values)
            {
                string existingFolded = FoldToAsciiAlnum(candidate.DisplayTitle);
                string existingNoVersion = StripVersionWord(existingFolded);

                if (candidateKeys.Contains(existingFolded) ||
                    (!string.IsNullOrEmpty(existingNoVersion) && candidateKeys.Contains(existingNoVersion)))
                {
                    if (seenIds.Add(candidate.NormalizedId))
                        matched.Add(candidate);
                }
            }

            return matched;
        }

        private static List<UnifiedGame> FindOrCreateGames(Dictionary<string, UnifiedGame> library, string rawTitle)
        {
            var existing = FindExistingGames(library, rawTitle);
            if (existing.Count > 0)
                return existing;

            var (key, cleanTitle) = TitleNormalizer.Normalize(rawTitle);
            var created = new UnifiedGame
            {
                NormalizedId = key,
                DisplayTitle = cleanTitle
            };
            library[key] = created;
            return new List<UnifiedGame> { created };
        }

        private static HashSet<string> BuildCandidateMatchKeys(string title)
        {
            var keys = new HashSet<string>(StringComparer.Ordinal);
            void AddVariants(string t)
            {
                string folded = FoldToAsciiAlnum(t);
                if (string.IsNullOrEmpty(folded)) return;
                keys.Add(folded);
                string noVer = StripVersionWord(folded);
                if (!string.IsNullOrEmpty(noVer))
                    keys.Add(noVer);
            }

            AddVariants(title);

            // Handle combined RA titles such as "Pokemon HeartGold | SoulSilver" or "Pokemon Black 2 / White 2"
            if (title.Contains('|') || title.Contains(" / "))
            {
                string[] parts = title.Split(new[] { "|", " / " }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2)
                {
                    string first = parts[0].Trim();
                    AddVariants(first);

                    int firstSpace = first.IndexOf(' ');
                    string prefix = firstSpace > 0 ? first.Substring(0, firstSpace).Trim() : "";

                    for (int i = 1; i < parts.Length; i++)
                    {
                        string part = parts[i].Trim();
                        AddVariants(part);
                        if (!string.IsNullOrEmpty(prefix) &&
                            !part.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                        {
                            AddVariants($"{prefix} {part}");
                        }
                    }
                }
            }

            return keys;
        }

        private static string StripVersionWord(string foldedAlnum)
        {
            // Turns "pokemonheartgoldversion" -> "pokemonheartgold", "pokemonblackversion2" -> "pokemonblack2"
            return foldedAlnum.Replace("version", "", StringComparison.Ordinal);
        }

        private static void WriteSyncLog(string message)
        {
            try
            {
                Directory.CreateDirectory(AppConfig.AppDataFolder);
                string path = Path.Combine(AppConfig.AppDataFolder, "ra_sync.log");
                File.WriteAllText(path, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}");
            }
            catch { }
        }

        internal static string FoldToAsciiAlnum(string? text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return "";

            string decomposed = text.Normalize(NormalizationForm.FormD);
            var sb = new StringBuilder(decomposed.Length);
            foreach (char c in decomposed)
            {
                if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark)
                    continue;

                char lower = char.ToLowerInvariant(c);
                if ((lower >= 'a' && lower <= 'z') || (lower >= '0' && lower <= '9'))
                    sb.Append(lower);
            }
            return sb.ToString();
        }

        internal static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
        {
            if (obj.ValueKind == JsonValueKind.Object)
            {
                if (obj.TryGetProperty(name, out value))
                    return true;

                foreach (JsonProperty prop in obj.EnumerateObject())
                {
                    if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
                    {
                        value = prop.Value;
                        return true;
                    }
                }
            }

            value = default;
            return false;
        }

        internal static string GetStringIgnoreCase(JsonElement obj, string name)
        {
            if (!TryGetPropertyIgnoreCase(obj, name, out JsonElement el))
                return "";

            return el.ValueKind switch
            {
                JsonValueKind.String => el.GetString() ?? "",
                JsonValueKind.Number => el.ToString(),
                _ => ""
            };
        }

        internal static bool TryGetIntIgnoreCase(JsonElement obj, string name, out int result)
        {
            result = 0;
            if (!TryGetPropertyIgnoreCase(obj, name, out JsonElement el))
                return false;

            if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out result))
                return true;

            if (el.ValueKind == JsonValueKind.String &&
                int.TryParse(el.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out result))
            {
                return true;
            }

            return false;
        }
    }
}
