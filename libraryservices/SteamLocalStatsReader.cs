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
