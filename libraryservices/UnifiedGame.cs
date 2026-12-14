using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Media.Imaging;
using GameBox.Services;
using Wpf.Ui.Controls;

namespace GameBox.Library
{
    /// <summary>
    /// Represents a unified game entry aggregating metadata, executable paths,
    /// cover artwork, and multi-platform achievement progress (Steam, PlayStation, Xbox).
    /// </summary>
    public class UnifiedGame : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;

        private void OnPropertyChanged(string propertyName) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

        // =====================================================================
        // Core Identification & Execution
        // =====================================================================

        public string NormalizedId { get; set; } = "";
        public string DisplayTitle { get; set; } = "";
        public GameActionType ActionType { get; set; } = GameActionType.DisplayOnly;
        public string? LaunchCommand { get; set; }
        public string? InstallDirectory { get; set; }
        public string? CoverUrl { get; set; }
        public string? LocalCoverPath { get; set; }
        public string? LocalIconPath { get; set; }
        public string? LocalHeroPath { get; set; }
        public DateTime? LastPlayedUtc { get; set; }
        public Dictionary<string, DateTime> LastPlayedByPlatformUtc { get; set; } = new();
        public Dictionary<string, PlatformCompletion> Platforms { get; set; } = new();

        /// <summary>
        /// Records a play timestamp for a specific platform (e.g. "Steam", "PlayStation", "Xbox", "Epic Games"),
        /// keeping the most recent timestamp per platform and updating <see cref="LastPlayedUtc"/>.
        /// </summary>
        public void UpdateLastPlayed(string platformName, DateTime playedUtc)
        {
            if (string.IsNullOrWhiteSpace(platformName) || playedUtc.Year < 2000)
                return;

            LastPlayedByPlatformUtc ??= new Dictionary<string, DateTime>();

            if (!LastPlayedByPlatformUtc.TryGetValue(platformName, out DateTime existing) || playedUtc > existing)
            {
                LastPlayedByPlatformUtc[platformName] = playedUtc;
            }

            if (!LastPlayedUtc.HasValue || playedUtc > LastPlayedUtc.Value)
            {
                LastPlayedUtc = playedUtc;
            }
        }

        /// <summary>True if this game was added or customized by the user, protecting it from sync overrides.</summary>
        public bool IsCustomGame { get; set; } = false;

        /// <summary>If true, synchronization will not overwrite the local cover path.</summary>
        public bool HasCustomCover { get; set; } = false;

        // =====================================================================
        // Secondary / Modded Launcher
        // =====================================================================

        /// <summary>Path to an optional secondary launcher, mod engine, or emulator script.</summary>
        public string? ModLaunchCommand { get; set; }

        /// <summary>Display name for the secondary launcher button tooltip (e.g. "Play Modded", "Launch RPCS3").</summary>
        public string ModDisplayName { get; set; } = "Play Modded";

        [JsonIgnore]
        public Visibility PlayButtonVisibility => ActionType == GameActionType.Executable
            ? Visibility.Visible
            : Visibility.Collapsed;

        [JsonIgnore]
        public Visibility ModButtonVisibility => !string.IsNullOrEmpty(ModLaunchCommand)
            ? Visibility.Visible
            : Visibility.Collapsed;

        [JsonIgnore]
        public bool IsRunnable => ActionType == GameActionType.Executable || !string.IsNullOrEmpty(ModLaunchCommand);

        // =====================================================================
        // Active Process Running State (transient, drives Play/Wrench/Stop UI)
        // =====================================================================

        [JsonIgnore] private bool _isAnyGameRunning;
        [JsonIgnore] private bool _isPrimaryRunning;
        [JsonIgnore] private bool _isSecondaryRunning;

        [JsonIgnore] public bool IsAnyGameRunning => _isAnyGameRunning;
        [JsonIgnore] public bool IsPrimaryRunning => _isPrimaryRunning;
        [JsonIgnore] public bool IsSecondaryRunning => _isSecondaryRunning;

        [JsonIgnore] public bool IsPlayIconDimmed => _isAnyGameRunning && !_isPrimaryRunning;
        [JsonIgnore] public bool IsModIconDimmed => _isAnyGameRunning && !_isSecondaryRunning;

        [JsonIgnore]
        public SymbolRegular PlayActionSymbol => _isPrimaryRunning ? SymbolRegular.Stop24 : SymbolRegular.Play24;

        [JsonIgnore]
        public SymbolRegular ModActionSymbol => _isSecondaryRunning ? SymbolRegular.Stop24 : SymbolRegular.Wrench24;

        [JsonIgnore]
        public string PlayButtonTooltip => _isPrimaryRunning
            ? LocalizationService.Format("Loc_Card_StopTooltipFmt", "Stop {0}", DisplayTitle)
            : LocalizationService.Get("Loc_Card_PlayTooltip", "Play");

        [JsonIgnore]
        public string ModButtonTooltip => _isSecondaryRunning
            ? LocalizationService.Format("Loc_Card_StopTooltipFmt", "Stop {0}", DisplayTitle)
            : ModDisplayName;

        /// <summary>
        /// Updates transient running-game flags and raises property notifications only when state changes.
        /// </summary>
        public void ApplyRunningState(string? activeGameId, ShelfLaunchTarget activeTarget)
        {
            bool any = !string.IsNullOrEmpty(activeGameId);
            bool isThisGame = any && string.Equals(NormalizedId, activeGameId, StringComparison.OrdinalIgnoreCase);
            bool primary = isThisGame && activeTarget == ShelfLaunchTarget.Primary;
            bool secondary = isThisGame && activeTarget == ShelfLaunchTarget.Secondary;

            if (_isAnyGameRunning == any && _isPrimaryRunning == primary && _isSecondaryRunning == secondary)
                return;

            _isAnyGameRunning = any;
            _isPrimaryRunning = primary;
            _isSecondaryRunning = secondary;

            OnPropertyChanged(nameof(IsAnyGameRunning));
            OnPropertyChanged(nameof(IsPrimaryRunning));
            OnPropertyChanged(nameof(IsSecondaryRunning));
            OnPropertyChanged(nameof(IsPlayIconDimmed));
            OnPropertyChanged(nameof(IsModIconDimmed));
            OnPropertyChanged(nameof(PlayActionSymbol));
            OnPropertyChanged(nameof(ModActionSymbol));
            OnPropertyChanged(nameof(PlayButtonTooltip));
            OnPropertyChanged(nameof(ModButtonTooltip));
        }

        // =====================================================================
        // Cover Art & Image Cache
        // =====================================================================

        [JsonIgnore]
        private BitmapImage? _coverImageCache;

        [JsonIgnore]
        private BitmapImage? _iconImageCache;

        [JsonIgnore]
        private BitmapImage? _heroImageCache;

        /// <summary>Clears the cached BitmapImage so that changes on disk are loaded immediately.</summary>
        public void ReloadCoverImage()
        {
            _coverImageCache = null;
        }

        /// <summary>Clears the cached square icon BitmapImage so changes on disk are loaded immediately.</summary>
        public void ReloadIconImage()
        {
            _iconImageCache = null;
        }

        /// <summary>Clears the cached hero banner BitmapImage so changes on disk are loaded immediately.</summary>
        public void ReloadHeroImage()
        {
            _heroImageCache = null;
        }

        /// <summary>
        /// Wide hero banner image (fetched from SteamGridDB heroes API) used in the Game Info panel,
        /// falling back to <see cref="CoverImage"/> when no dedicated hero is cached.
        /// </summary>
        [JsonIgnore]
        public BitmapImage? HeroImage
        {
            get
            {
                if (_heroImageCache != null)
                    return _heroImageCache;

                if (string.IsNullOrEmpty(LocalHeroPath) || !File.Exists(LocalHeroPath))
                    return CoverImage;

                // Decoded at panel size (384 DIP wide header, UniformToFill) instead of full 1920x620
                var bmp = ImageMemoryHelper.LoadFromFile(LocalHeroPath, HeroDipWidth, HeroDipHeight, fill: true);
                if (bmp == null)
                    return CoverImage;

                _heroImageCache = bmp;
                return _heroImageCache;
            }
        }

        /// <summary>
        /// Square game icon (fetched from SteamGridDB icons API) used by floating shelf tiles,
        /// falling back to <see cref="CoverImage"/> when no dedicated icon is cached.
        /// </summary>
        [JsonIgnore]
        public BitmapImage? IconImage
        {
            get
            {
                if (_iconImageCache != null)
                    return _iconImageCache;

                if (string.IsNullOrEmpty(LocalIconPath) || !File.Exists(LocalIconPath))
                    return CoverImage;

                // Decoded at shelf tile size (85 DIP) instead of full-resolution SteamGridDB icons (up to 1024x1024)
                var bmp = ImageMemoryHelper.LoadFromFile(LocalIconPath, IconDipSize, IconDipSize, fill: true);
                if (bmp == null)
                    return CoverImage;

                _iconImageCache = bmp;
                return _iconImageCache;
            }
        }

        [JsonIgnore]
        public BitmapImage? CoverImage
        {
            get
            {
                if (_coverImageCache != null)
                    return _coverImageCache;

                if (string.IsNullOrEmpty(LocalCoverPath) || !File.Exists(LocalCoverPath))
                    return null;

                // Decoded at card size (140x210 DIP + hover zoom headroom) instead of full 600x900 / 1200x1800
                _coverImageCache = ImageMemoryHelper.LoadFromFile(LocalCoverPath, CoverDipWidth, CoverDipHeight, fill: true);
                return _coverImageCache;
            }
        }

        // Display sizes (DIP) used to decode bitmaps at their real on-screen resolution
        private const double CoverDipWidth = 148;
        private const double CoverDipHeight = 222;
        private const double IconDipSize = 96;
        private const double HeroDipWidth = 384;
        private const double HeroDipHeight = 124;
        private const double RankIconDipSize = 40;

        // Shared, frozen badge bitmaps: decoded once for the whole library instead of once per card
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, BitmapImage?> SharedIconCache =
            new(StringComparer.OrdinalIgnoreCase);

        // =====================================================================
        // Platform Achievement Badge Bar (Below Cover)
        // =====================================================================

        /// <summary>Global setting controlling whether rank icons appear under each cover in the main grid.</summary>
        [JsonIgnore]
        public static bool GlobalShowAchievementIcons { get; set; } = false;

        [JsonIgnore]
        public Visibility AchievementBadgeBarVisibility =>
            GlobalShowAchievementIcons ? Visibility.Visible : Visibility.Collapsed;

        [JsonIgnore]
        public Thickness CardOuterMargin =>
            GlobalShowAchievementIcons ? new Thickness(8, 8, 8, 12) : new Thickness(8, 8, 8, 16);

        [JsonIgnore]
        public double SteamIconSize => 32.0;

        [JsonIgnore]
        public double PsIconSize
        {
            get
            {
                if (!Platforms.TryGetValue("PlayStation", out var p)) return 27.0;
                if (p.IsCompleted100 || p.Percentage >= 100) return 34.0;
                return 27.0;
            }
        }

        [JsonIgnore]
        public double XboxIconSize => 28.0;

        [JsonIgnore]
        public double RetroAchievementsIconSize => 32.0;

        [JsonIgnore]
        public Visibility SteamBadgeVisibility =>
            Platforms.ContainsKey("Steam") ? Visibility.Visible : Visibility.Collapsed;

        [JsonIgnore]
        public Visibility PsBadgeVisibility =>
            Platforms.ContainsKey("PlayStation") ? Visibility.Visible : Visibility.Collapsed;

        [JsonIgnore]
        public Visibility XboxBadgeVisibility =>
            Platforms.ContainsKey("Xbox") ? Visibility.Visible : Visibility.Collapsed;

        [JsonIgnore]
        public Visibility RetroAchievementsBadgeVisibility =>
            Platforms.ContainsKey("RetroAchievements") ? Visibility.Visible : Visibility.Collapsed;

        [JsonIgnore]
        public string SteamTooltip => Platforms.TryGetValue("Steam", out var p)
            ? $"Steam: {p.Percentage}% ({p.Unlocked}/{p.Total})"
            : "";

        [JsonIgnore]
        public string PsTooltip => Platforms.TryGetValue("PlayStation", out var p)
            ? $"PlayStation: {p.Percentage}% ({p.Unlocked}/{p.Total}) {p.ExtraInfo}"
            : "";

        [JsonIgnore]
        public string XboxTooltip => Platforms.TryGetValue("Xbox", out var p)
            ? $"Xbox: {p.Percentage}% ({p.ExtraInfo})"
            : "";

        [JsonIgnore]
        public string RetroAchievementsTooltip => Platforms.TryGetValue("RetroAchievements", out var p)
            ? (string.IsNullOrWhiteSpace(p.ExtraInfo)
                ? $"RetroAchievements: {p.Percentage}% ({p.Unlocked}/{p.Total})"
                : $"RetroAchievements ({p.ExtraInfo}): {p.Percentage}% ({p.Unlocked}/{p.Total})")
            : "";

        [JsonIgnore]
        public BitmapImage? SteamRankIcon => Platforms.TryGetValue("Steam", out var p)
            ? LoadIcon("steam", GetSteamIconName(p.Percentage, p.IsCompleted100))
            : null;

        [JsonIgnore]
        public BitmapImage? PsRankIcon => Platforms.TryGetValue("PlayStation", out var p)
            ? LoadIcon("playstation", GetPsIconName(p.Percentage, p.IsCompleted100))
            : null;

        [JsonIgnore]
        public BitmapImage? XboxRankIcon => Platforms.TryGetValue("Xbox", out var p)
            ? LoadIcon("xbox", GetXboxIconName(p.Percentage, p.IsCompleted100))
            : null;

        // Placeholder: reuses Steam rank icons until dedicated RetroAchievements artwork is added
        [JsonIgnore]
        public BitmapImage? RetroAchievementsRankIcon => Platforms.TryGetValue("RetroAchievements", out var p)
            ? LoadIcon("steam", GetSteamIconName(p.Percentage, p.IsCompleted100))
            : null;

        private static string GetPsIconName(int pct, bool is100)
        {
            if (is100 || pct >= 100) return "ps_platinum.png";
            return pct switch
            {
                <= 10 => "ps_locked.png",
                <= 25 => "ps_bronze.png",
                <= 49 => "ps_silver.png",
                _     => "ps_gold.png"
            };
        }

        private static string GetXboxIconName(int pct, bool is100)
        {
            if (is100 || pct >= 100) return "xbox_mythic.png";
            return pct switch
            {
                <= 10 => "xbox_locked.png",
                <= 25 => "xbox_silver.png",
                <= 49 => "xbox_silver.png",
                _     => "xbox_diamond.png"
            };
        }

        private static string GetSteamIconName(int pct, bool is100)
        {
            if (is100 || pct >= 100) return "steam_purple.png";
            return pct switch
            {
                <= 10 => "steam_locked.png",
                <= 25 => "steam_white.png",
                <= 49 => "steam_green.png",
                _     => "steam_red.png"
            };
        }

        private static BitmapImage? LoadIcon(string platformFolder, string fileName)
            => LoadIcon(platformFolder, fileName, RankIconDipSize, RankIconDipSize);

        private static BitmapImage? LoadIcon(string platformFolder, string fileName, double maxDipWidth, double maxDipHeight)
        {
            string cacheKey = $"{platformFolder}/{fileName}";
            return SharedIconCache.GetOrAdd(cacheKey, _ =>
            {
                string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "assets", "icons", "achievements", platformFolder, fileName);
                return ImageMemoryHelper.LoadFromFile(path, maxDipWidth, maxDipHeight, fill: false);
            });
        }

        // =====================================================================
        // Sorting & Filtering Helpers
        // =====================================================================

        [JsonIgnore]
        public int TotalPlatinumsCount => Platforms.Values.Count(p => p.IsCompleted100 || p.Percentage >= 100);

        [JsonIgnore]
        public bool IsPlatinumed => TotalPlatinumsCount > 0;

        [JsonIgnore]
        public bool IsCelesteEasterEgg => IsPlatinumed &&
            (string.Equals(NormalizedId, "celeste", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(DisplayTitle?.Trim(), "Celeste", StringComparison.OrdinalIgnoreCase));

        [JsonIgnore]
        public int MaxCompletionPercentage => Platforms.Values.Any() ? Platforms.Values.Max(p => p.Percentage) : 0;
    }
}
