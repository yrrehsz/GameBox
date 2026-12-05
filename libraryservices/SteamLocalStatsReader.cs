using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace GameBox.Library
{
    /// <summary>
    /// Reads Steam achievement counts directly from the local Steam client cache
    /// (<c>appcache/stats/UserGameStatsSchema_*.bin</c> and <c>UserGameStats_*.bin</c>).
    /// Used at startup for instant offline stats and as a fallback when the Steam Web API
    /// returns no stats for a game.
    /// </summary>
    internal static class SteamLocalStatsReader
    {
        private const ulong SteamId64Base = 76561197960265728UL;

        /// <summary>
        /// Attempts to read unlocked and total Steam achievement counts from local Steam client stat caches.
        /// </summary>
        public static (bool found, int unlocked, int total) TryReadAchievements(
            string? steamPath,
            string appId,
            string? steamId64)
        {
            if (string.IsNullOrEmpty(steamPath) || string.IsNullOrEmpty(appId))
                return (false, 0, 0);

            try
            {
                string statsDir = Path.Combine(steamPath, "appcache", "stats");
                if (!Directory.Exists(statsDir))
                    return (false, 0, 0);

                string schemaPath = Path.Combine(statsDir, $"UserGameStatsSchema_{appId}.bin");
                if (!File.Exists(schemaPath))
                    return (false, 0, 0);

                uint? accountId = ResolveAccountId(steamPath, steamId64);
                if (!accountId.HasValue)
                    return (false, 0, 0);

                string userStatsPath = Path.Combine(statsDir, $"UserGameStats_{accountId.Value}_{appId}.bin");
                if (!File.Exists(userStatsPath))
                    return (false, 0, 0);

                var schemaRoot = ParseBinaryVdf(File.ReadAllBytes(schemaPath));
                var userRoot = ParseBinaryVdf(File.ReadAllBytes(userStatsPath));

                if (!schemaRoot.TryGetValue(appId, out object? appObj) ||
                    appObj is not Dictionary<string, object> appMap)
                    return (false, 0, 0);

                if (!appMap.TryGetValue("stats", out object? statsObj) ||
                    statsObj is not Dictionary<string, object> statsMap)
                    return (false, 0, 0);

                Dictionary<string, object>? cacheMap = null;
                if (userRoot.TryGetValue("cache", out object? cacheObj))
                    cacheMap = cacheObj as Dictionary<string, object>;

                int total = 0;
                int unlocked = 0;

                foreach (var kv in statsMap)
                {
                    if (kv.Value is not Dictionary<string, object> statDef)
                        continue;

                    if (!statDef.TryGetValue("bits", out object? bitsObj) ||
                        bitsObj is not Dictionary<string, object> bitsMap)
                        continue;

                    total += bitsMap.Count;

                    uint bitMask = 0;
                    if (cacheMap != null &&
                        cacheMap.TryGetValue(kv.Key, out object? cachedStatObj) &&
                        cachedStatObj is Dictionary<string, object> cachedStat &&
                        cachedStat.TryGetValue("data", out object? dataObj) &&
                        dataObj is uint mask)
                    {
                        bitMask = mask;
                    }

                    foreach (string bitKey in bitsMap.Keys)
                    {
                        if (int.TryParse(bitKey, out int bitIndex) &&
                            bitIndex >= 0 && bitIndex < 32 &&
                            (bitMask & (1u << bitIndex)) != 0)
                        {
                            unlocked++;
                        }
                    }
                }

                return (total > 0, unlocked, total);
            }
            catch
            {
                return (false, 0, 0);
            }
        }

        /// <summary>
        /// Reads individual achievement definitions and unlock state from local Steam client stat caches.
        /// Used as an offline/API-failure fallback in the Game Info panel.
        /// </summary>
        public static List<AchievementItem> TryReadDetailedAchievements(
            string? steamPath,
            string appId,
            string? steamId64)
        {
            var results = new List<AchievementItem>();
            if (string.IsNullOrEmpty(steamPath) || string.IsNullOrEmpty(appId))
                return results;

            try
            {
                string statsDir = Path.Combine(steamPath, "appcache", "stats");
                string schemaPath = Path.Combine(statsDir, $"UserGameStatsSchema_{appId}.bin");
                if (!File.Exists(schemaPath))
                    return results;

                uint? accountId = ResolveAccountId(steamPath, steamId64);
                string? userStatsPath = accountId.HasValue
                    ? Path.Combine(statsDir, $"UserGameStats_{accountId.Value}_{appId}.bin")
                    : null;

                var schemaRoot = ParseBinaryVdf(File.ReadAllBytes(schemaPath));
                Dictionary<string, object>? cacheMap = null;
                if (!string.IsNullOrEmpty(userStatsPath) && File.Exists(userStatsPath))
                {
                    var userRoot = ParseBinaryVdf(File.ReadAllBytes(userStatsPath));
                    if (userRoot.TryGetValue("cache", out object? cacheObj))
                        cacheMap = cacheObj as Dictionary<string, object>;
                }

                if (!schemaRoot.TryGetValue(appId, out object? appObj) ||
                    appObj is not Dictionary<string, object> appMap)
                    return results;

                if (!appMap.TryGetValue("stats", out object? statsObj) ||
                    statsObj is not Dictionary<string, object> statsMap)
                    return results;

                foreach (var kv in statsMap)
                {
                    if (kv.Value is not Dictionary<string, object> statDef)
                        continue;

                    if (!statDef.TryGetValue("bits", out object? bitsObj) ||
                        bitsObj is not Dictionary<string, object> bitsMap)
                        continue;

                    uint bitMask = 0;
                    Dictionary<string, object>? unlockTimes = null;
                    if (cacheMap != null &&
                        cacheMap.TryGetValue(kv.Key, out object? cachedStatObj) &&
                        cachedStatObj is Dictionary<string, object> cachedStat)
                    {
                        if (cachedStat.TryGetValue("data", out object? dataObj) && dataObj is uint mask)
                            bitMask = mask;
                        if (cachedStat.TryGetValue("AchievementTimes", out object? timesObj))
                            unlockTimes = timesObj as Dictionary<string, object>;
                    }

                    foreach (var bitKv in bitsMap)
                    {
                        if (!int.TryParse(bitKv.Key, out int bitIndex) || bitIndex < 0 || bitIndex >= 32)
                            continue;

                        bool isUnlocked = (bitMask & (1u << bitIndex)) != 0;
                        DateTime? unlockUtc = null;
                        if (isUnlocked && unlockTimes != null &&
                            unlockTimes.TryGetValue(bitKv.Key, out object? tsObj) &&
                            tsObj is uint ts && ts > 0)
                        {
                            unlockUtc = DateTimeOffset.FromUnixTimeSeconds(ts).UtcDateTime;
                        }

                        string apiName = bitKv.Key;
                        string displayName = apiName;
                        string description = "";
                        bool isHidden = false;

                        if (bitKv.Value is Dictionary<string, object> achDef)
                        {
                            if (achDef.TryGetValue("name", out object? nameObj) && nameObj is string rawApi && !string.IsNullOrWhiteSpace(rawApi))
                            {
                                apiName = rawApi;
                                displayName = rawApi;
                            }

                            if (achDef.TryGetValue("display", out object? dispObj) &&
                                dispObj is Dictionary<string, object> displayMap)
                            {
                                if (displayMap.TryGetValue("hidden", out object? hObj))
                                {
                                    isHidden = (hObj is string hs && hs == "1") || (hObj is uint hu && hu != 0);
                                }

                                string? locName = ExtractLocalizedString(displayMap, "name");
                                if (!string.IsNullOrWhiteSpace(locName))
                                    displayName = locName;

                                string? locDesc = ExtractLocalizedString(displayMap, "desc");
                                if (!string.IsNullOrWhiteSpace(locDesc))
                                    description = locDesc;
                            }
                        }

                        if (!isUnlocked && isHidden && string.IsNullOrWhiteSpace(description))
                            description = "Hidden achievement";

                        results.Add(new AchievementItem
                        {
                            Platform = "Steam",
                            Name = displayName,
                            Description = description,
                            IsUnlocked = isUnlocked,
                            UnlockTimeUtc = unlockUtc
                        });
                    }
                }
            }
            catch { }

            return results;
        }

        private static string? ExtractLocalizedString(Dictionary<string, object> displayMap, string field)
        {
            if (!displayMap.TryGetValue(field, out object? obj))
                return null;

            if (obj is string direct)
                return direct;

            if (obj is Dictionary<string, object> langMap)
            {
                if (langMap.TryGetValue("english", out object? en) && en is string enStr && !string.IsNullOrWhiteSpace(enStr))
                    return enStr;
                if (langMap.TryGetValue("italian", out object? it) && it is string itStr && !string.IsNullOrWhiteSpace(itStr))
                    return itStr;

                foreach (var kv in langMap)
                {
                    if (!kv.Key.Equals("token", StringComparison.OrdinalIgnoreCase) &&
                        kv.Value is string s && !string.IsNullOrWhiteSpace(s))
                        return s;
                }
            }

            return null;
        }

        private static uint? ResolveAccountId(string steamPath, string? steamId64)
        {
            if (!string.IsNullOrWhiteSpace(steamId64) &&
                ulong.TryParse(steamId64.Trim(), out ulong id64) &&
                id64 > SteamId64Base)
            {
                return (uint)(id64 - SteamId64Base);
            }

            // Fallback: pick the AutoLogin account from config/loginusers.vdf
            try
            {
                string loginUsersPath = Path.Combine(steamPath, "config", "loginusers.vdf");
                if (!File.Exists(loginUsersPath))
                    return null;

                string vdf = File.ReadAllText(loginUsersPath);
                foreach (Match userMatch in Regex.Matches(vdf, "\"(7656119\\d+)\"\\s*\\{([^}]*)\\}"))
                {
                    string body = userMatch.Groups[2].Value;
                    if (Regex.IsMatch(body, "\"AutoLogin\"\\s+\"1\"") &&
                        ulong.TryParse(userMatch.Groups[1].Value, out ulong autoId64) &&
                        autoId64 > SteamId64Base)
                    {
                        return (uint)(autoId64 - SteamId64Base);
                    }
                }
            }
            catch { }

            return null;
        }

        private static Dictionary<string, object> ParseBinaryVdf(byte[] data)
        {
            int pos = 0;
            return ReadMap(data, ref pos);
        }

        private static string ReadCString(byte[] data, ref int pos)
        {
            int start = pos;
            while (pos < data.Length && data[pos] != 0)
                pos++;

            string value = Encoding.UTF8.GetString(data, start, pos - start);
            if (pos < data.Length)
                pos++; // consume null terminator

            return value;
        }

        private static Dictionary<string, object> ReadMap(byte[] data, ref int pos)
        {
            var map = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);

            while (pos < data.Length)
            {
                byte type = data[pos++];
                if (type == 0x08) // end of map
                    break;

                string key = ReadCString(data, ref pos);
                object val;

                switch (type)
                {
                    case 0x00:
                        val = ReadMap(data, ref pos);
                        break;
                    case 0x01:
                        val = ReadCString(data, ref pos);
                        break;
                    case 0x02:
                        if (pos + 4 > data.Length) return map;
                        val = BitConverter.ToUInt32(data, pos);
                        pos += 4;
                        break;
                    case 0x03:
                        if (pos + 4 > data.Length) return map;
                        val = BitConverter.ToSingle(data, pos);
                        pos += 4;
                        break;
                    case 0x07:
                        if (pos + 8 > data.Length) return map;
                        val = BitConverter.ToUInt64(data, pos);
                        pos += 8;
                        break;
                    default:
                        return map;
                }

                map[key] = val;
            }

            return map;
        }
    }
}
