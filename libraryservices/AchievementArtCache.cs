using System;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;

namespace GameBox.Library
{
    /// <summary>
    /// Persistent disk cache for achievement artwork (Xbox 1920x1080 art, Steam/PSN icons).
    /// Images are downloaded once, downscaled to the achievement card size, re-encoded compactly
    /// and stored under <c>%AppData%/GameBox/AchievementArt</c>, so later openings never hit the network
    /// and never decode full-resolution artwork into RAM.
    /// </summary>
    public static class AchievementArtCache
    {
        /// <summary>Achievement card display box (DIP) used for decoding.</summary>
        public const double CardDipWidth = 384;
        public const double CardDipHeight = 82;

        private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };
        private static readonly SemaphoreSlim DownloadGate = new(4);

        private static string CacheDir => Path.Combine(AppConfig.AppDataFolder, "AchievementArt");

        /// <summary>
        /// Returns a frozen, card-sized bitmap for <paramref name="url"/>, reading it from the disk cache
        /// when available or downloading, downscaling and caching it otherwise.
        /// </summary>
        public static async Task<BitmapImage?> GetAsync(string? url, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(url))
                return null;

            string path = Path.Combine(CacheDir, HashFileName(url));

            try
            {
                // 1. Disk hit: already downscaled, decode off the UI thread
                BitmapImage? cached = await TryLoadFromDiskAsync(path, ct);
                if (cached != null)
                    return cached;

                // 2. Download (max 4 concurrent), downscale, persist
                await DownloadGate.WaitAsync(ct);
                try
                {
                    cached = await TryLoadFromDiskAsync(path, ct);
                    if (cached != null)
                        return cached;

                    string safeUrl = url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                        ? "https://" + url.Substring(7)
                        : url;

                    byte[] raw = await Http.GetByteArrayAsync(safeUrl, ct);
                    if (raw.Length == 0)
                        return null;

                    var (bmp, encoded) = await Task.Run(() =>
                    {
                        BitmapImage? small = ImageMemoryHelper.LoadFromBytes(raw, CardDipWidth, CardDipHeight, fill: true);
                        byte[]? enc = small != null ? ImageMemoryHelper.Encode(small) : null;
                        return (small, enc);
                    }, ct);

                    if (encoded != null && encoded.Length > 0)
                    {
                        Directory.CreateDirectory(CacheDir);
                        string tmp = path + ".tmp";
                        await File.WriteAllBytesAsync(tmp, encoded, ct);
                        File.Move(tmp, path, overwrite: true);
                    }

                    return bmp;
                }
                finally
                {
                    DownloadGate.Release();
                }
            }
            catch
            {
                return null;
            }
        }

        private static async Task<BitmapImage?> TryLoadFromDiskAsync(string path, CancellationToken ct)
        {
            if (!File.Exists(path))
                return null;

            try
            {
                byte[] bytes = await File.ReadAllBytesAsync(path, ct);
                return await Task.Run(() => ImageMemoryHelper.LoadFromBytes(bytes, CardDipWidth, CardDipHeight, fill: true), ct);
            }
            catch
            {
                return null;
            }
        }

        private static string HashFileName(string url)
        {
            byte[] hash = SHA1.HashData(Encoding.UTF8.GetBytes(url.Trim()));
            return Convert.ToHexString(hash) + ".img";
        }
    }
}

