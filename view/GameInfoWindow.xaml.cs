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
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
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
            public ImageSource? PlatformIcon { get; init; }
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

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, BitmapImage?> PlatformFilterIconCache =
            new(StringComparer.OrdinalIgnoreCase);

        private static BitmapImage? GetPlatformFilterIcon(string platform)
        {
            string? fileName = platform.ToLowerInvariant() switch
            {
                "xbox"              => "xbox.png",
                "playstation"       => "playstation.png",
                "steam"             => "steam.png",
                "retroachievements" => "retroachievements.png",
                _                   => null
            };
            if (fileName == null) return null;

            return PlatformFilterIconCache.GetOrAdd(fileName, name =>
            {
                string path = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "assets", "icons", "platforms", name);
                return ImageMemoryHelper.LoadFromFile(path, 16, 16, fill: false);
            });
        }

        private static BitmapImage? GetBookmarkIcon(string platform)
        {
            string? fileName = platform.ToLowerInvariant() switch
            {
                "xbox"              => "xbox_bookmark.png",
                "playstation"       => "ps_bookmark.png",
                "steam"             => "steam_bookmark.png",
                "retroachievements" => "steam_bookmark.png", // Placeholder until dedicated RA bookmark is added
                _                   => null
            };
            if (fileName == null) return null;

            return BookmarkIconCache.GetOrAdd(fileName, name =>
            {
                string path = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "assets", "icons", "achievements", "bookmarks", name);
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
                    "Steam"             => 0,
                    "PlayStation"       => 1,
                    "Xbox"              => 2,
                    "RetroAchievements" => 3,
                    _                   => 4
                })
                .ToList();

            if (unlocked.Count == 0 && !string.IsNullOrWhiteSpace(item.Platform))
            {
                var icon = GetBookmarkIcon(item.Platform);
                if (icon != null)
                {
                    string tip = item.UnlockTimeUtc.HasValue
                        ? LocalizationService.Format("Loc_Info_UnlockedOnDateFmt", "Unlocked on {0}", item.UnlockTimeUtc.Value.ToLocalTime().ToString("dd/MM/yyyy", CultureInfo.InvariantCulture))
                        : LocalizationService.Format("Loc_Info_UnlockedOnPlatformFmt", "Unlocked on {0}", item.Platform);
                    result.Add(new UnlockBookmarkViewModel { Icon = icon, Tooltip = tip });
                }
                return result;
            }

            foreach (var status in unlocked)
            {
                var icon = GetBookmarkIcon(status.Platform);
                if (icon == null) continue;

                string tip = status.UnlockTimeUtc.HasValue
                    ? LocalizationService.Format("Loc_Info_UnlockedOnDateFmt", "Unlocked on {0}", status.UnlockTimeUtc.Value.ToLocalTime().ToString("dd/MM/yyyy", CultureInfo.InvariantCulture))
                    : LocalizationService.Format("Loc_Info_UnlockedOnPlatformFmt", "Unlocked on {0}", status.Platform);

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
                double logicalWidth = Math.Max(DisplayScaleService.GameInfoBaseWidth, HeroHeaderBorder.ActualWidth);
                HeroHeaderClip.Rect = new Rect(0, 0, logicalWidth, height + 16);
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

            bool canTryRaCatalog = game.IsCustomGame &&
                                   game.Platforms.Count == 0 &&
                                   !string.IsNullOrWhiteSpace(libraryService.Config.RetroAchievementsUsername) &&
                                   !string.IsNullOrWhiteSpace(libraryService.Config.RetroAchievementsApiKey);

            // Reset achievements view while loading
            _allAchievements = new List<AchievementItem>();
            PlatformBarsHost.Width = double.NaN;
            AchievementsListControl.ItemsSource = null;
            AchievementsListControl.Visibility = Visibility.Collapsed;
            TxtAchievementsStatus.Visibility = Visibility.Visible;
            TxtAchievementsStatus.Text = (game.Platforms.Count > 0 || canTryRaCatalog)
                ? LocalizationService.Get("Loc_Info_LoadingAchievements", "Loading achievements...")
                : LocalizationService.Get("Loc_Info_NoAchievementsAvailable", "No achievements available for this game.");

            // Kick off hero download concurrently
            var heroTask = libraryService.EnsureHeroCachedAsync(game);

            try
            {
                // If this custom game has 0 platforms yet, try resolving it in the cached RetroAchievements catalog on demand
                if (canTryRaCatalog)
                {
                    bool attached = await RetroAchievementsPlatformProvider.TryAttachFromCatalogAsync(
                        game,
                        libraryService.Config.RetroAchievementsUsername,
                        libraryService.Config.RetroAchievementsApiKey);
                    if (ct.IsCancellationRequested) return;

                    if (attached)
                    {
                        BuildPlatformBars(game);
                    }
                }

                var achTask = game.Platforms.Count > 0
                    ? AchievementDetailsService.GetAchievementsAsync(game, libraryService.Config)
                    : System.Threading.Tasks.Task.FromResult(new List<AchievementItem>());

                bool heroDownloaded = await heroTask;
                if (!ct.IsCancellationRequested && heroDownloaded)
                {
                    ImgHero.Source = game.HeroImage;
                }

                var items = await achTask;
                if (ct.IsCancellationRequested) return;

                _allAchievements = items;

                if (game.Platforms.Count == 0)
                {
                    TxtAchievementsStatus.Text = LocalizationService.Get("Loc_Info_NoAchievementsAvailable", "No achievements available for this game.");
                    TxtAchievementsStatus.Visibility = Visibility.Visible;
                    AchievementsListControl.Visibility = Visibility.Collapsed;
                    return;
                }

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
                    TxtAchievementsStatus.Text = LocalizationService.Get("Loc_Info_UnableToLoadAchievements", "Unable to load achievement details.");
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
            PlatformBarsHost.Width = double.NaN;
            AchievementsListControl.ItemsSource = null;
            AchievementsListControl.Visibility = Visibility.Collapsed;
            PlatformSummaryControl.ItemsSource = null;
            PlatformBarsControl.ItemsSource = null;
            ImgHero.Source = null;
            TxtLastPlayed.Inlines.Clear();
        }

        private void PopulateLastPlayedInlines(UnifiedGame game)
        {
            string label = LocalizationService.Get("Loc_Info_LastPlayedLabel", "Last Played:");
            string onWord = LocalizationService.Get("Loc_Info_OnPlatformWord", "on");
            string neverWord = LocalizationService.Get("Loc_Common_Never", "Never");

            TxtLastPlayed.Inlines.Clear();
            TxtLastPlayed.ToolTip = null;
            TxtLastPlayed.Inlines.Add(new Run(label + " ") { FontWeight = FontWeights.Regular });

            if (game.LastPlayedByPlatformUtc != null && game.LastPlayedByPlatformUtc.Count > 0)
            {
                var ordered = game.LastPlayedByPlatformUtc.OrderByDescending(kv => kv.Value).ToList();
                for (int i = 0; i < ordered.Count; i++)
                {
                    if (i > 0)
                        TxtLastPlayed.Inlines.Add(new Run(", ") { FontWeight = FontWeights.Regular });

                    string dateStr = ordered[i].Value.ToLocalTime().ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
                    TxtLastPlayed.Inlines.Add(new Run(dateStr) { FontWeight = FontWeights.SemiBold });
                    TxtLastPlayed.Inlines.Add(new Run($" {onWord} {ordered[i].Key}") { FontWeight = FontWeights.Regular });
                }
                return;
            }

            if (game.LastPlayedUtc.HasValue)
            {
                string dateStr = game.LastPlayedUtc.Value.ToLocalTime().ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
                TxtLastPlayed.Inlines.Add(new Run(dateStr) { FontWeight = FontWeights.SemiBold });
                return;
            }

            TxtLastPlayed.Inlines.Add(new Run(neverWord) { FontWeight = FontWeights.Regular });
        }

        private void BuildPlatformBars(UnifiedGame game)
        {
            string[] platformOrder = { "Steam", "PlayStation", "Xbox", "RetroAchievements" };
            var rows = new List<PlatformProgressRow>();

            foreach (string platName in platformOrder)
            {
                if (rows.Count >= 4) break;
                if (!game.Platforms.TryGetValue(platName, out var p)) continue;

                string countPart = p.Total > 0 ? $"{p.Unlocked}/{p.Total}" : $"{p.Unlocked}";
                string fullTooltip = (platName == "Xbox" || platName == "RetroAchievements") && !string.IsNullOrEmpty(p.ExtraInfo)
                    ? $"{platName}: {countPart} ({p.ExtraInfo}) — {p.Percentage}%"
                    : $"{platName}: {countPart} — {p.Percentage}%";

                int clampedPct = Math.Max(0, Math.Min(100, p.Percentage));

                rows.Add(new PlatformProgressRow
                {
                    PlatformName = platName,
                    PlatformIcon = GetPlatformFilterIcon(platName),
                    CompactLabel = countPart,
                    FullTooltip = fullTooltip,
                    Percentage = clampedPct,
                    AccentBrush = CreateProgressBarBrush(platName, clampedPct)
                });
            }

            PlatformSummaryControl.ItemsSource = rows;
            PlatformBarsControl.ItemsSource = rows;
            PlatformBarsHost.Visibility = rows.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            TxtNoPlatformsHint.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private static Brush CreateProgressBarBrush(string platform, int percentage)
        {
            Brush baseBrush = GetPlatformAccentBrush(platform);
            if (percentage >= 100 || baseBrush is not SolidColorBrush solid)
                return baseBrush;

            Color c = solid.Color;
            var gradient = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(1, 0)
            };
            gradient.GradientStops.Add(new GradientStop(c, 0.0));
            gradient.GradientStops.Add(new GradientStop(c, 0.85));
            gradient.GradientStops.Add(new GradientStop(Color.FromArgb(0, c.R, c.G, c.B), 1.0));
            gradient.Freeze();
            return gradient;
        }

        private static Brush GetPlatformAccentBrush(string platform) => platform switch
        {
            "Steam"             => ThemeService.GetBrush("Theme_PlatformSteamBrush", Color.FromRgb(102, 192, 244)),
            "PlayStation"       => ThemeService.GetBrush("Theme_PlatformPlayStationBrush", Color.FromRgb(0, 112, 209)),
            "Xbox"              => ThemeService.GetBrush("Theme_PlatformXboxProgressBrush", Color.FromRgb(46, 204, 113)),
            "RetroAchievements" => ThemeService.GetBrush("Theme_PlatformRetroAchievementsBrush", Color.FromRgb(242, 183, 5)),
            _                   => ThemeService.GetBrush("Theme_AccentBrush", Color.FromRgb(96, 205, 255))
        };

        private void PopulateAchievementsList()
        {
            if (_allAchievements.Count == 0)
            {
                TxtAchievementsStatus.Text = LocalizationService.Get("Loc_Info_NoDetailedAchievements", "No detailed achievements found for this game.");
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
        /// Slides and fades the info panel in unison with <see cref="MainWindow"/> from the active taskbar edge.
        /// </summary>
        internal void AnimateTransition(bool isOpening, TaskbarEdge edge = TaskbarEdge.Bottom, Action? onCompleted = null)
        {
            Win32WindowHelper.BeginTaskbarSlideAnimation(
                SlideTransform,
                InfoContentGrid,
                edge,
                isOpening,
                MenuSlideOffset,
                isOpening ? OpenSlideDurationMs : CloseSlideDurationMs,
                isOpening ? OpenFadeDurationMs : CloseFadeDurationMs,
                onCompleted);
        }

        private static readonly CubicEase HoverEaseOut = CreateFrozenEaseOut();
        private const double HoverBlurRadius = 12.0;
        private const double DescriptionMaxHeight = 44.0;
        private const int HoverDelayMs = 80;
        private const int HoverInDurationMs = 230;
        private const int HoverOutDurationMs = 170;

        private static CubicEase CreateFrozenEaseOut()
        {
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            ease.Freeze();
            return ease;
        }

        private void AchievementCard_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (sender is Border border && e.NewSize.Width > 0 && e.NewSize.Height > 0)
            {
                // Clip strictly to the inner content rect (excluding BorderThickness) so hover BlurEffect never bleeds outside
                double left = border.BorderThickness.Left;
                double top = border.BorderThickness.Top;
                double innerW = Math.Max(0, e.NewSize.Width - left - border.BorderThickness.Right);
                double innerH = Math.Max(0, e.NewSize.Height - top - border.BorderThickness.Bottom);
                border.Clip = new RectangleGeometry(new Rect(left, top, innerW, innerH), 8, 8);

                // Keep stacked platform summary & progress bars pixel-aligned with the achievement cards (accounting for the scrollbar)
                if (innerW > 0 && (double.IsNaN(PlatformBarsHost.Width) || Math.Abs(PlatformBarsHost.Width - innerW) > 0.5))
                {
                    PlatformBarsHost.Width = innerW;
                }
            }
        }

        private void AchievementCard_MouseEnter(object sender, MouseEventArgs e)
        {
            if (sender is not Border card) return;
            AnimateAchievementCardHover(card, isHovered: true);
        }

        private void AchievementCard_MouseLeave(object sender, MouseEventArgs e)
        {
            if (sender is not Border card) return;
            AnimateAchievementCardHover(card, isHovered: false);
        }

        private void AchievementCard_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            // Reset recycled virtualized containers immediately so a scrolled-in card never keeps stale hover state
            if (sender is not Border card) return;

            if (FindVisualChildByName<Grid>(card, "ArtworkLayer") is { } artworkLayer)
            {
                artworkLayer.Effect = null;
            }
            if (FindVisualChildByName<Rectangle>(card, "HoverVeil") is { } hoverVeil)
            {
                hoverVeil.BeginAnimation(OpacityProperty, null);
                hoverVeil.Opacity = 0;
                hoverVeil.Visibility = Visibility.Collapsed;
            }
            if (FindVisualChildByName<TextBlock>(card, "TxtDescription") is { } descBlock)
            {
                descBlock.BeginAnimation(OpacityProperty, null);
                descBlock.BeginAnimation(MaxHeightProperty, null);
                descBlock.Opacity = 0;
                descBlock.MaxHeight = 0;
                descBlock.Visibility = Visibility.Collapsed;
            }
        }

        private static void AnimateAchievementCardHover(Border card, bool isHovered)
        {
            var artworkLayer = FindVisualChildByName<Grid>(card, "ArtworkLayer");
            var hoverVeil = FindVisualChildByName<Rectangle>(card, "HoverVeil");
            var descBlock = FindVisualChildByName<TextBlock>(card, "TxtDescription");

            if (isHovered)
            {
                TimeSpan delay = TimeSpan.FromMilliseconds(HoverDelayMs);
                Duration duration = TimeSpan.FromMilliseconds(HoverInDurationMs);

                if (artworkLayer != null)
                {
                    if (artworkLayer.Effect is not BlurEffect blur)
                    {
                        blur = new BlurEffect { Radius = 0, KernelType = KernelType.Gaussian };
                        artworkLayer.Effect = blur;
                    }

                    blur.BeginAnimation(BlurEffect.RadiusProperty, new DoubleAnimation
                    {
                        To = HoverBlurRadius,
                        BeginTime = delay,
                        Duration = duration,
                        EasingFunction = HoverEaseOut
                    });
                }

                if (hoverVeil != null)
                {
                    hoverVeil.Visibility = Visibility.Visible;
                    hoverVeil.BeginAnimation(OpacityProperty, new DoubleAnimation
                    {
                        To = 1.0,
                        BeginTime = delay,
                        Duration = duration,
                        EasingFunction = HoverEaseOut
                    });
                }

                if (descBlock != null && !string.IsNullOrWhiteSpace(descBlock.Text))
                {
                    descBlock.Visibility = Visibility.Visible;
                    descBlock.BeginAnimation(MaxHeightProperty, new DoubleAnimation
                    {
                        To = DescriptionMaxHeight,
                        BeginTime = delay,
                        Duration = duration,
                        EasingFunction = HoverEaseOut
                    });
                    descBlock.BeginAnimation(OpacityProperty, new DoubleAnimation
                    {
                        To = 1.0,
                        BeginTime = delay,
                        Duration = duration,
                        EasingFunction = HoverEaseOut
                    });
                }
            }
            else
            {
                Duration duration = TimeSpan.FromMilliseconds(HoverOutDurationMs);

                if (artworkLayer?.Effect is BlurEffect blur)
                {
                    var blurOut = new DoubleAnimation
                    {
                        To = 0,
                        Duration = duration,
                        EasingFunction = HoverEaseOut
                    };
                    blurOut.Completed += (_, _) =>
                    {
                        if (!card.IsMouseOver)
                        {
                            artworkLayer.Effect = null;
                        }
                    };
                    blur.BeginAnimation(BlurEffect.RadiusProperty, blurOut);
                }

                if (hoverVeil != null)
                {
                    var veilOut = new DoubleAnimation
                    {
                        To = 0,
                        Duration = duration,
                        EasingFunction = HoverEaseOut
                    };
                    veilOut.Completed += (_, _) =>
                    {
                        if (!card.IsMouseOver)
                        {
                            hoverVeil.Visibility = Visibility.Collapsed;
                        }
                    };
                    hoverVeil.BeginAnimation(OpacityProperty, veilOut);
                }

                if (descBlock != null)
                {
                    descBlock.BeginAnimation(MaxHeightProperty, new DoubleAnimation
                    {
                        To = 0,
                        Duration = duration,
                        EasingFunction = HoverEaseOut
                    });
                    var descOut = new DoubleAnimation
                    {
                        To = 0,
                        Duration = duration,
                        EasingFunction = HoverEaseOut
                    };
                    descOut.Completed += (_, _) =>
                    {
                        if (!card.IsMouseOver)
                        {
                            descBlock.Visibility = Visibility.Collapsed;
                        }
                    };
                    descBlock.BeginAnimation(OpacityProperty, descOut);
                }
            }
        }

        private static T? FindVisualChildByName<T>(DependencyObject parent, string name) where T : FrameworkElement
        {
            int count = VisualTreeHelper.GetChildrenCount(parent);
            for (int i = 0; i < count; i++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(parent, i);
                if (child is T fe && fe.Name == name)
                    return fe;

                T? nested = FindVisualChildByName<T>(child, name);
                if (nested != null)
                    return nested;
            }
            return null;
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
