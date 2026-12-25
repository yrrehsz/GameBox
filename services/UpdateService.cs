using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace GameBox.Services
{
    public sealed class UpdateCheckResult
    {
        public bool Succeeded { get; init; }
        public bool IsUpdateAvailable { get; init; }
        public string CurrentVersion { get; init; } = "";
        public string LatestVersion { get; init; } = "";
        public string ReleaseName { get; init; } = "";
        public string ReleaseUrl { get; init; } = "";
        public string? InstallerDownloadUrl { get; init; }
        public string? InstallerFileName { get; init; }
        public bool IsPreRelease { get; init; }
        public string? ErrorMessage { get; init; }
    }

    /// <summary>
    /// Checks GitHub Releases (<c>yrrehsz/GameBox</c>) for newer stable or beta versions,
    /// downloads the Inno Setup installer, and launches a silent upgrade.
    /// </summary>
    public static class UpdateService
    {
        public const string GitHubOwner = "yrrehsz";
        public const string GitHubRepo = "GameBox";
        public const string ReleasesApiUrl = $"https://api.github.com/repos/{GitHubOwner}/{GitHubRepo}/releases?per_page=15";
        public const string ReleasesPageUrl = $"https://github.com/{GitHubOwner}/{GitHubRepo}/releases";

        /// <summary>
        /// Returns the clean semantic version string of the running GameBox binary (e.g. "1.1.0" or "1.1.0-beta.1").
        /// </summary>
        public static string CurrentVersionString { get; } = ResolveCurrentVersion();

        private static readonly HttpClient Http = CreateHttpClient();

        public static UpdateCheckResult? LatestResult { get; private set; }

        private static HttpClient CreateHttpClient()
        {
            var client = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            client.DefaultRequestHeaders.UserAgent.TryParseAdd($"GameBox/{CurrentVersionString}");
            client.DefaultRequestHeaders.Accept.TryParseAdd("application/vnd.github+json");
            return client;
        }

        private static string ResolveCurrentVersion()
        {
            var asm = Assembly.GetExecutingAssembly();
            string? infoVer = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(infoVer))
            {
                int plusIdx = infoVer.IndexOf('+');
                return (plusIdx > 0 ? infoVer.Substring(0, plusIdx) : infoVer).Trim().TrimStart('v', 'V');
            }

            var ver = asm.GetName().Version;
            return ver != null ? $"{ver.Major}.{ver.Minor}.{Math.Max(0, ver.Build)}" : "1.1.0";
        }

        /// <summary>
        /// Queries GitHub Releases and compares the latest eligible release against <see cref="CurrentVersionString"/>.
        /// </summary>
        public static async Task<UpdateCheckResult> CheckForUpdatesAsync(bool includeBeta, CancellationToken ct = default)
        {
            try
            {
                using var response = await Http.GetAsync(ReleasesApiUrl, ct);
                if (!response.IsSuccessStatusCode)
                {
                    return new UpdateCheckResult
                    {
                        Succeeded = false,
                        CurrentVersion = CurrentVersionString,
                        ErrorMessage = $"HTTP {(int)response.StatusCode}"
                    };
                }

                string json = await response.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind != JsonValueKind.Array)
                {
                    return new UpdateCheckResult
                    {
                        Succeeded = false,
                        CurrentVersion = CurrentVersionString,
                        ErrorMessage = "Invalid GitHub API response."
                    };
                }

                UpdateCheckResult? best = null;

                foreach (var rel in doc.RootElement.EnumerateArray())
                {
                    bool isDraft = rel.TryGetProperty("draft", out var dProp) && dProp.GetBoolean();
                    if (isDraft) continue;

                    bool isPre = rel.TryGetProperty("prerelease", out var pProp) && pProp.GetBoolean();
                    if (isPre && !includeBeta) continue;

                    string tag = rel.TryGetProperty("tag_name", out var tProp) ? (tProp.GetString() ?? "").Trim() : "";
                    string cleanVer = tag.TrimStart('v', 'V');
                    if (string.IsNullOrWhiteSpace(cleanVer)) continue;

                    if (best != null && CompareSemVer(cleanVer, best.LatestVersion) <= 0)
                        continue;

                    string relName = rel.TryGetProperty("name", out var nProp) ? (nProp.GetString() ?? tag) : tag;
                    string htmlUrl = rel.TryGetProperty("html_url", out var uProp) ? (uProp.GetString() ?? ReleasesPageUrl) : ReleasesPageUrl;

                    string? installerUrl = null;
                    string? installerName = null;

                    if (rel.TryGetProperty("assets", out var assetsProp) && assetsProp.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var asset in assetsProp.EnumerateArray())
                        {
                            string aName = asset.TryGetProperty("name", out var an) ? (an.GetString() ?? "") : "";
                            string aUrl = asset.TryGetProperty("browser_download_url", out var au) ? (au.GetString() ?? "") : "";
                            if (string.IsNullOrWhiteSpace(aName) || string.IsNullOrWhiteSpace(aUrl))
                                continue;

                            if (aName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                            {
                                bool isSetup = aName.Contains("setup", StringComparison.OrdinalIgnoreCase) ||
                                               aName.Contains("installer", StringComparison.OrdinalIgnoreCase);

                                if (isSetup || installerUrl == null)
                                {
                                    installerUrl = aUrl;
                                    installerName = aName;
                                    if (isSetup) break;
                                }
                            }
                        }
                    }

                    bool isNewer = CompareSemVer(cleanVer, CurrentVersionString) > 0;
                    best = new UpdateCheckResult
                    {
                        Succeeded = true,
                        IsUpdateAvailable = isNewer,
                        CurrentVersion = CurrentVersionString,
                        LatestVersion = cleanVer,
                        ReleaseName = relName,
                        ReleaseUrl = htmlUrl,
                        InstallerDownloadUrl = installerUrl,
                        InstallerFileName = installerName,
                        IsPreRelease = isPre
                    };
                }

                var result = best ?? new UpdateCheckResult
                {
                    Succeeded = true,
                    IsUpdateAvailable = false,
                    CurrentVersion = CurrentVersionString,
                    LatestVersion = CurrentVersionString,
                    ReleaseUrl = ReleasesPageUrl
                };

                LatestResult = result;
                return result;
            }
            catch (Exception ex)
            {
                return new UpdateCheckResult
                {
                    Succeeded = false,
                    CurrentVersion = CurrentVersionString,
                    ErrorMessage = ex.Message
                };
            }
        }

        /// <summary>
        /// Downloads the Inno Setup installer from <paramref name="update"/> to %TEMP% and launches a
        /// silent upgrade that closes and restarts GameBox automatically.
        /// </summary>
        public static async Task<bool> DownloadAndLaunchInstallerAsync(
            UpdateCheckResult update,
            IProgress<int>? progress = null,
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(update.InstallerDownloadUrl))
                return false;

            string safeFileName = string.IsNullOrWhiteSpace(update.InstallerFileName)
                ? $"GameBox-Setup-{update.LatestVersion}.exe"
                : Path.GetFileName(update.InstallerFileName);
            string destPath = Path.Combine(Path.GetTempPath(), safeFileName);

            using (var response = await Http.GetAsync(update.InstallerDownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                response.EnsureSuccessStatusCode();
                long? totalBytes = response.Content.Headers.ContentLength;

                using var src = await response.Content.ReadAsStreamAsync(ct);
                using var dst = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);

                byte[] buffer = new byte[81920];
                long downloaded = 0;
                int lastPct = -1;
                int read;
                while ((read = await src.ReadAsync(buffer, ct)) > 0)
                {
                    await dst.WriteAsync(buffer.AsMemory(0, read), ct);
                    downloaded += read;
                    if (totalBytes.HasValue && totalBytes.Value > 0)
                    {
                        int pct = (int)Math.Clamp((downloaded * 100L) / totalBytes.Value, 0, 100);
                        if (pct != lastPct)
                        {
                            lastPct = pct;
                            progress?.Report(pct);
                        }
                    }
                }
            }

            // Launch Inno Setup silently with UAC elevation if needed; it closes GameBox, updates files, and restarts GameBox.
            Process.Start(new ProcessStartInfo
            {
                FileName = destPath,
                Arguments = "/SILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS /RESTARTAPPLICATIONS",
                UseShellExecute = true
            });

            return true;
        }

        /// <summary>
        /// Compares two semantic version strings (e.g. "1.1.0", "1.2.0-beta.1", "1.2.0").
        /// Returns &gt; 0 if <paramref name="a"/> is newer than <paramref name="b"/>.
        /// </summary>
        public static int CompareSemVer(string a, string b)
        {
            var (aCore, aPre) = SplitSemVer(a);
            var (bCore, bPre) = SplitSemVer(b);

            int cmp = aCore.CompareTo(bCore);
            if (cmp != 0) return cmp;

            bool aHasPre = !string.IsNullOrEmpty(aPre);
            bool bHasPre = !string.IsNullOrEmpty(bPre);

            // Stable release (no pre-release suffix) is always newer than a pre-release of the same core version
            if (!aHasPre && !bHasPre) return 0;
            if (!aHasPre) return 1;
            if (!bHasPre) return -1;

            string[] aParts = aPre.Split('.');
            string[] bParts = bPre.Split('.');
            int max = Math.Max(aParts.Length, bParts.Length);
            for (int i = 0; i < max; i++)
            {
                if (i >= aParts.Length) return -1;
                if (i >= bParts.Length) return 1;

                bool aNum = int.TryParse(aParts[i], out int ai);
                bool bNum = int.TryParse(bParts[i], out int bi);
                if (aNum && bNum)
                {
                    if (ai != bi) return ai.CompareTo(bi);
                }
                else
                {
                    int sc = string.Compare(aParts[i], bParts[i], StringComparison.OrdinalIgnoreCase);
                    if (sc != 0) return sc;
                }
            }

            return 0;
        }

        private static (Version Core, string PreRelease) SplitSemVer(string raw)
        {
            string s = (raw ?? "").Trim().TrimStart('v', 'V');
            int dash = s.IndexOf('-');
            string coreStr = dash >= 0 ? s.Substring(0, dash) : s;
            string pre = dash >= 0 ? s.Substring(dash + 1) : "";

            string[] parts = coreStr.Split('.');
            int major = parts.Length > 0 && int.TryParse(parts[0], out int ma) ? ma : 0;
            int minor = parts.Length > 1 && int.TryParse(parts[1], out int mi) ? mi : 0;
            int patch = parts.Length > 2 && int.TryParse(parts[2], out int pa) ? pa : 0;

            return (new Version(major, minor, patch), pre);
        }
    }
}
