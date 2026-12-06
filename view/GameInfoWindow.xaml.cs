using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using GameBox.Library;
using GameBox.Services;

namespace GameBox.Views
{
    /// <summary>
    /// Borderless acrylic side panel displaying a game's SteamGridDB hero banner,
    /// last played date, up to 3 platform completion progress bars (Steam, PlayStation, Xbox),
    /// and the full filterable list of unlocked and locked achievements.
    /// </summary>
    public partial class GameInfoWindow : Window
    {
        private const double MenuSlideOffset = 35;
        private const int OpenSlideDurationMs = 200;
        private const int OpenFadeDurationMs = 140;
        private const int CloseSlideDurationMs = 140;
        private const int CloseFadeDurationMs = 120;

        private sealed class PlatformProgressRow
        {
            public string PlatformName { get; init; } = "";
            public string CompactLabel { get; init; } = "";
            public string FullTooltip { get; init; } = "";
            public int Percentage { get; init; }
            public string PercentText => $"{Percentage}%";
            public Brush AccentBrush { get; init; } = Brushes.DeepSkyBlue;
        }

        private sealed class UnlockBookmarkViewModel
        {
            public ImageSource? Icon { get; init; }
            public string Tooltip { get; init; } = "";
        }

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, BitmapImage?> BookmarkIconCache =
            new(StringComparer.OrdinalIgnoreCase);

        private static BitmapImage? GetBookmarkIcon(string platform)
        {
            string? fileName = platform.ToLowerInvariant() switch
            {
                "xbox"        => "xbox_bookmark.png",
                "playstation" => "ps_bookmark.png",
                "steam"       => "steam_bookmark.png",
                _             => null
            };
            if (fileName == null) return null;

            return BookmarkIconCache.GetOrAdd(fileName, name =>
            {
                string path = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "assets", "icons", "achievements", name);
                return ImageMemoryHelper.LoadFromFile(path, 24, 30, fill: false);
            });
        }

        private static List<UnlockBookmarkViewModel> BuildUnlockBookmarks(AchievementItem item)
        {
            var result = new List<UnlockBookmarkViewModel>();
            if (!item.IsUnlocked) return result;

            var unlocked = item.PlatformStatuses
                .Where(s => s.IsUnlocked)
                .OrderBy(s => s.Platform switch
                {
                    "Steam"       => 0,
                    "PlayStation" => 1,
                    "Xbox"        => 2,
                    _             => 3
                })
                .ToList();

            if (unlocked.Count == 0 && !string.IsNullOrWhiteSpace(item.Platform))
            {
                var icon = GetBookmarkIcon(item.Platform);
                if (icon != null)
                {
                    string tip = item.UnlockTimeUtc.HasValue
                        ? $"Unlocked on {item.UnlockTimeUtc.Value.ToLocalTime().ToString("dd/MM/yyyy", CultureInfo.InvariantCulture)}"
                        : $"Unlocked on {item.Platform}";
                    result.Add(new UnlockBookmarkViewModel { Icon = icon, Tooltip = tip });
                }
                return result;
            }

            foreach (var status in unlocked)
            {
                var icon = GetBookmarkIcon(status.Platform);
                if (icon == null) continue;

                string tip = status.UnlockTimeUtc.HasValue
                    ? $"Unlocked on {status.UnlockTimeUtc.Value.ToLocalTime().ToString("dd/MM/yyyy", CultureInfo.InvariantCulture)}"
                    : $"Unlocked on {status.Platform}";

                result.Add(new UnlockBookmarkViewModel { Icon = icon, Tooltip = tip });
            }

            return result;
        }

        private sealed class AchievementRowViewModel : System.ComponentModel.INotifyPropertyChanged
        {
            public string Name { get; init; } = "";
            public string Description { get; init; } = "";
            public string? BackgroundArtUrl { get; init; }
            public bool IsXboxArt { get; init; }
            public bool IsUnlocked { get; init; }
            public string PercentLabel { get; init; } = "";
            public string PercentTooltip { get; init; } = "";
            public List<UnlockBookmarkViewModel> UnlockBookmarks { get; init; } = new();
            public CancellationToken LoadToken { get; init; }

            public Visibility PercentVisibility => string.IsNullOrEmpty(PercentLabel) ? Visibility.Collapsed : Visibility.Visible;
            public Visibility BookmarksVisibility => UnlockBookmarks.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

            public double BgArtOpacity => IsUnlocked ? 1.0 : 0.28;
            public Visibility LockedVeilVisibility => IsUnlocked ? Visibility.Collapsed : Visibility.Visible;
            public double CardOpacity => IsUnlocked ? 1.0 : 0.62;

            public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

            private ImageSource? _artImage;
            private bool _artRequested;
            private bool _isWideArt;

            /// <summary>
            /// Card-sized artwork, loaded lazily the first time a (virtualized) card is realized on screen,
            /// from the persistent disk cache or downloaded and downscaled once.
            /// </summary>
            public ImageSource? ArtImage
            {
                get
                {
                    if (!_artRequested)
                    {
                        _artRequested = true;
                        _ = LoadArtAsync();
                    }
                    return _artImage;
                }
            }

            // Widescreen (16:9 Xbox) art fills the card; square icons are centered over a 3x blurred backdrop
            public Stretch ArtStretch => _isWideArt ? Stretch.UniformToFill : Stretch.Uniform;
            public Visibility BlurBackdropVisibility =>
                _artImage != null && !_isWideArt ? Visibility.Visible : Visibility.Collapsed;

            private async System.Threading.Tasks.Task LoadArtAsync()
            {
                if (string.IsNullOrEmpty(BackgroundArtUrl)) return;

                var bmp = await AchievementArtCache.GetAsync(BackgroundArtUrl, LoadToken);
                if (bmp == null || LoadToken.IsCancellationRequested) return;

                _isWideArt = bmp.PixelHeight > 0 && (double)bmp.PixelWidth / bmp.PixelHeight > 1.25;
                _artImage = bmp;

                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(ArtStretch)));
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(BlurBackdropVisibility)));
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(ArtImage)));
            }
        }

        private List<AchievementItem> _allAchievements = new();
        private CancellationTokenSource? _loadCts;

        public string? CurrentGameId { get; private set; }

        public event Action? OnCloseRequested;
        public event Action<KeyEventArgs>? OnKeyForwarded;

        public GameInfoWindow()
        {
            InitializeComponent();
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            Win32WindowHelper.EnableAcrylicBlur(this);
        }

        /// <summary>
        /// Synchronizes the hero header height with the main window's header bar
        /// while keeping the top corners rounded and the bottom edge flat.
        /// </summary>
        public void SetHeaderHeight(double height)
        {
            if (height > 0)
            {
                HeroHeaderBorder.Height = height;
                HeroHeaderClip.Rect = new Rect(0, 0, Width, height + 16);
            }
        }

        /// <summary>
        /// Loads hero artwork, last played date, platform progress bars, and detailed achievements
        /// asynchronously for <paramref name="game"/>.
        /// </summary>
        public async void LoadGame(UnifiedGame game, GameLibraryService libraryService)
        {
            _loadCts?.Cancel();
            _loadCts = new CancellationTokenSource();
            CancellationToken ct = _loadCts.Token;

            CurrentGameId = game.NormalizedId;

            TxtGameTitle.Text = game.DisplayTitle;
            PopulateLastPlayedInlines(game);

            // Show cached hero (or cover fallback) immediately, then fetch SteamGridDB hero if missing
            ImgHero.Source = game.HeroImage;

            // Populate up to 3 platform progress bars (Steam, PlayStation, Xbox)
            BuildPlatformBars(game);

            // Reset achievements view while loading
            _allAchievements = new List<AchievementItem>();
            AchievementsListControl.ItemsSource = null;
            AchievementsListControl.Visibility = Visibility.Collapsed;
            TxtAchievementsStatus.Visibility = Visibility.Visible;
            TxtAchievementsStatus.Text = game.Platforms.Count > 0
                ? "Loading achievements..."
                : "No achievements available for this game.";

            // Kick off hero download + achievement details concurrently
            var heroTask = libraryService.EnsureHeroCachedAsync(game);
            var achTask = game.Platforms.Count > 0
                ? AchievementDetailsService.GetAchievementsAsync(game, libraryService.Config)
                : System.Threading.Tasks.Task.FromResult(new List<AchievementItem>());

            try
            {
                bool heroDownloaded = await heroTask;
                if (!ct.IsCancellationRequested && heroDownloaded)
                {
                    ImgHero.Source = game.HeroImage;
                }

                var items = await achTask;
                if (ct.IsCancellationRequested) return;

                _allAchievements = items;

                // Backfill missing Total counts (e.g. Xbox OpenXBL summary returns totalAchievements=0)
                bool updatedPlatformTotals = false;
                var statusesByPlatform = _allAchievements
                    .SelectMany(a => a.PlatformStatuses)
                    .GroupBy(s => s.Platform, StringComparer.OrdinalIgnoreCase);

                foreach (var group in statusesByPlatform)
                {
                    if (game.Platforms.TryGetValue(group.Key, out var plat) && plat.Total == 0)
                    {
                        int count = group.Count();
                        if (count > 0)
                        {
                            plat.Total = count;
                            plat.Unlocked = group.Count(s => s.IsUnlocked);
                            updatedPlatformTotals = true;
                        }
                    }
                }
                if (updatedPlatformTotals)
                {
                    BuildPlatformBars(game);
                }

                PopulateAchievementsList();
            }
            catch
            {
                if (!ct.IsCancellationRequested)
                {
                    TxtAchievementsStatus.Text = "Unable to load achievement details.";
                    TxtAchievementsStatus.Visibility = Visibility.Visible;
                    AchievementsListControl.Visibility = Visibility.Collapsed;
                }
            }
        }

        /// <summary>
        /// Drops every bitmap and achievement row held by the panel (hero, achievement artwork, view models)
        /// so the memory can be reclaimed while the panel is hidden. Data stays cached on disk.
        /// </summary>
        public void ReleaseResources()
        {
            _loadCts?.Cancel();
            _loadCts = null;
            CurrentGameId = null;

            _allAchievements = new List<AchievementItem>();
            AchievementsListControl.ItemsSource = null;
            AchievementsListControl.Visibility = Visibility.Collapsed;
            PlatformBarsControl.ItemsSource = null;
            ImgHero.Source = null;
            TxtLastPlayed.Inlines.Clear();
        }

        private void PopulateLastPlayedInlines(UnifiedGame game)
        {
            TxtLastPlayed.Inlines.Clear();
            TxtLastPlayed.Inlines.Add(new Run("Last Played: ") { FontWeight = FontWeights.Regular });

            if (game.LastPlayedByPlatformUtc != null && game.LastPlayedByPlatformUtc.Count > 0)
            {
                var ordered = game.LastPlayedByPlatformUtc.OrderByDescending(kv => kv.Value).ToList();
                var tooltipParts = new List<string>(ordered.Count);
                for (int i = 0; i < ordered.Count; i++)
                {
                    if (i > 0)
                        TxtLastPlayed.Inlines.Add(new Run(", ") { FontWeight = FontWeights.Regular });

                    string dateStr = ordered[i].Value.ToLocalTime().ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
                    TxtLastPlayed.Inlines.Add(new Run(dateStr) { FontWeight = FontWeights.Bold });
                    TxtLastPlayed.Inlines.Add(new Run($" on {ordered[i].Key}") { FontWeight = FontWeights.Regular });
                    tooltipParts.Add($"{dateStr} on {ordered[i].Key}");
                }
                TxtLastPlayed.ToolTip = "Last Played: " + string.Join(", ", tooltipParts);
                return;
            }

            if (game.LastPlayedUtc.HasValue)
            {
                string dateStr = game.LastPlayedUtc.Value.ToLocalTime().ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
                TxtLastPlayed.Inlines.Add(new Run(dateStr) { FontWeight = FontWeights.Bold });
                TxtLastPlayed.ToolTip = $"Last Played: {dateStr}";
                return;
            }

            TxtLastPlayed.Inlines.Add(new Run("Never") { FontWeight = FontWeights.Regular });
            TxtLastPlayed.ToolTip = "Last Played: Never";
        }

        private void BuildPlatformBars(UnifiedGame game)
        {
            string[] platformOrder = { "Steam", "PlayStation", "Xbox" };
            var rows = new List<PlatformProgressRow>();

            foreach (string platName in platformOrder)
            {
                if (rows.Count >= 3) break;
                if (!game.Platforms.TryGetValue(platName, out var p)) continue;

                string countPart = p.Total > 0 ? $"{p.Unlocked}/{p.Total}" : $"{p.Unlocked}";
                string fullTooltip = platName == "Xbox" && !string.IsNullOrEmpty(p.ExtraInfo)
                    ? $"{platName}: {countPart} ({p.ExtraInfo}) — {p.Percentage}%"
                    : $"{platName}: {countPart} — {p.Percentage}%";

                rows.Add(new PlatformProgressRow
                {
                    PlatformName = platName,
                    CompactLabel = countPart,
                    FullTooltip = fullTooltip,
                    Percentage = Math.Max(0, Math.Min(100, p.Percentage)),
                    AccentBrush = GetPlatformAccentBrush(platName)
                });
            }

            PlatformBarsControl.ItemsSource = rows;
            TxtNoPlatformsHint.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private static Brush GetPlatformAccentBrush(string platform) => platform switch
        {
            "Steam"       => new SolidColorBrush(Color.FromRgb(102, 192, 244)),
            "PlayStation" => new SolidColorBrush(Color.FromRgb(0, 112, 209)),
            "Xbox"        => new SolidColorBrush(Color.FromRgb(46, 204, 113)),
            _             => new SolidColorBrush(Color.FromRgb(96, 205, 255))
        };

        private void PopulateAchievementsList()
        {
            if (_allAchievements.Count == 0)
            {
                TxtAchievementsStatus.Text = "No detailed achievements found for this game.";
                TxtAchievementsStatus.Visibility = Visibility.Visible;
                AchievementsListControl.Visibility = Visibility.Collapsed;
                return;
            }

            CancellationToken token = _loadCts?.Token ?? CancellationToken.None;
            var viewModels = _allAchievements.Select(a => new AchievementRowViewModel
            {
                Name = a.Name,
                Description = a.Description,
                BackgroundArtUrl = !string.IsNullOrEmpty(a.BackgroundArtUrl) ? a.BackgroundArtUrl : a.IconUrl,
                IsXboxArt = a.IsXboxArt,
                IsUnlocked = a.IsUnlocked,
                PercentLabel = a.PercentLabel,
                PercentTooltip = a.PercentTooltip,
                UnlockBookmarks = BuildUnlockBookmarks(a),
                LoadToken = token
            }).ToList();

            AchievementsListControl.ItemsSource = viewModels;
            TxtAchievementsStatus.Visibility = Visibility.Collapsed;
            AchievementsListControl.Visibility = Visibility.Visible;

            AchievementsListControl.ApplyTemplate();
            if (AchievementsListControl.Template?.FindName("PART_AchievementsScroll", AchievementsListControl) is ScrollViewer sv)
            {
                sv.ScrollToTop();
            }
        }

        /// <summary>
        /// Slides and fades the info panel in unison with <see cref="MainWindow"/>.
        /// </summary>
        public void AnimateTransition(bool isOpening, Action? onCompleted = null)
        {
            var slideAnimation = new DoubleAnimation
            {
                From = isOpening ? MenuSlideOffset : 0,
                To = isOpening ? 0 : MenuSlideOffset,
                Duration = TimeSpan.FromMilliseconds(isOpening ? OpenSlideDurationMs : CloseSlideDurationMs),
                EasingFunction = new CubicEase { EasingMode = isOpening ? EasingMode.EaseOut : EasingMode.EaseIn }
            };

            var fadeAnimation = new DoubleAnimation
            {
                From = isOpening ? 0 : 1,
                To = isOpening ? 1 : 0,
                Duration = TimeSpan.FromMilliseconds(isOpening ? OpenFadeDurationMs : CloseFadeDurationMs)
            };

            if (onCompleted != null)
            {
                fadeAnimation.Completed += (_, _) => onCompleted();
            }

            SlideTransform.BeginAnimation(TranslateTransform.YProperty, slideAnimation);
            InfoContentGrid.BeginAnimation(OpacityProperty, fadeAnimation);
        }

        private void AchievementCard_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (sender is Border border && e.NewSize.Width > 0 && e.NewSize.Height > 0)
            {
                // Explicit rounded clip ensures inner BlurEffect respects all four 8px rounded corners
                border.Clip = new RectangleGeometry(new Rect(0, 0, e.NewSize.Width, e.NewSize.Height), 8, 8);
            }
        }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                OnCloseRequested?.Invoke();
                e.Handled = true;
                return;
            }
            OnKeyForwarded?.Invoke(e);
        }
    }
}
